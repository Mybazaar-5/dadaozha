using System.Collections.Concurrent;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using BazaarServer.Accounts;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.Storage;

namespace BazaarServer.Endpoints;

/// <summary>
/// 统一双端账号存档备份与跨设备迁移端点（PC BazaarHub / PC 浏览器工作台 / 安卓局内控制台共享）：
/// - <c>GET  /api/account/save-backup/summary</c>：读取当前账号存档摘要（生涯/藏品/活跃对局/自定义方案/自动快照数）；
/// - <c>GET  /api/account/save-backup/export</c> ：导出脱敏可移植 <c>.bazaarsave.zip</c> 备份包（零密钥/零令牌/零私服地址）；
/// - <c>POST /api/account/save-backup/import</c> ：支持原始 ZIP、multipart/form-data 或 JSON <c>zipBase64</c> 上传恢复，
///   内置限流、Zip-Slip/Zip-Bomb/白名单拦截、导入前自动安全快照与单事务原子落盘。
/// </summary>
public static class SaveBackupEndpoints
{
    public const int MaxRequestsPerMinute = 10;
    public const int MaxRequestsPerHour = 40;
    // 对齐 AccountSaveBackupService.MaxBackupZipBytes（Base64 膨胀约 4/3 倍），彻底移除旧 8 MB / 12 MB 人为限制
    private const long MaxJsonBase64BodyBytes = (AccountSaveBackupService.MaxBackupZipBytes / 3L) * 4L + (4L * 1024 * 1024);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class RateWindow
    {
        public readonly object Sync = new();
        public readonly Queue<long> MinuteTicks = new();
        public readonly Queue<long> HourTicks = new();
        public long LastSeenTick;
    }

    private static readonly ConcurrentDictionary<string, RateWindow> RateBuckets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>供单测清理限流桶。</summary>
    public static void ClearRateBucketsForTesting() => RateBuckets.Clear();

    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var db = app.Services.GetRequiredService<Persistence>();
        var accounts = app.Services.GetRequiredService<AccountStore>();
        var rules = app.Services.GetRequiredService<PlayerRuleStore>();
        var plannerSessions = app.Services.GetService<PlannerSessionStore>();
        var sessions = app.Services.GetService<SessionStore>();
        var service = new AccountSaveBackupService(db, accounts, rules);
        string stateDir = Path.GetDirectoryName(db.DbPath) ?? Path.Combine(AppContext.BaseDirectory, "state");

        // 1. GET /api/account/save-backup/summary
        app.MapGet("/api/account/save-backup/summary", (HttpContext ctx) =>
        {
            if (!TryAuthenticateAccount(ctx, accounts, plannerSessions, out var acc, out var errResult))
                return errResult!;

            var summary = service.GetSummary(acc!, stateDir);
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(new { ok = true, summary }, JsonOpts);
        });

        // 2. GET /api/account/save-backup/export
        app.MapGet("/api/account/save-backup/export", (HttpContext ctx) =>
        {
            if (!TryAuthenticateAccount(ctx, accounts, plannerSessions, out var acc, out var errResult))
                return errResult!;

            string rateKey = BuildRateKey(ctx, acc!.AccountId);
            if (!TryConsumeRateQuota(rateKey))
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "RATE_LIMITED",
                    error = "存档导出/导入操作过于频繁，请稍后再试。",
                }, JsonOpts, statusCode: StatusCodes.Status429TooManyRequests);
            }

            string platform = ctx.Request.Query["platform"].ToString().Trim();
            if (string.IsNullOrEmpty(platform) || platform.Length > 32)
                platform = "server";

            var exported = service.ExportAccountBackupZip(acc, sourcePlatform: platform);
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Save-Backup-Sha256"] = exported.ContentSha256;
            ctx.Response.Headers["X-Save-Backup-Filename"] = exported.SuggestedFileName;

            return Results.File(
                exported.ZipBytes,
                contentType: "application/zip",
                fileDownloadName: exported.SuggestedFileName);
        });

        // 3. POST /api/account/save-backup/import
        app.MapPost("/api/account/save-backup/import", async (HttpContext ctx) =>
        {
            // 显式放开 Kestrel 默认 ~28.6 MB 请求体截断，允许大型单机离线存档包完整上传导入
            var bodySizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySizeFeature is { IsReadOnly: false })
                bodySizeFeature.MaxRequestBodySize = null;

            if (!TryAuthenticateAccount(ctx, accounts, plannerSessions, out var acc, out var errResult))
                return errResult!;

            string rateKey = BuildRateKey(ctx, acc!.AccountId);
            if (!TryConsumeRateQuota(rateKey))
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "RATE_LIMITED",
                    error = "存档导出/导入操作过于频繁，请稍后再试。",
                }, JsonOpts, statusCode: StatusCodes.Status429TooManyRequests);
            }

            var (readOk, tempZipPath, readErrCode, readErrMsg) = await ReadUploadedZipToTempFileAsync(ctx);
            if (!readOk || string.IsNullOrEmpty(tempZipPath))
            {
                int status = string.Equals(readErrCode, "FILE_TOO_LARGE", StringComparison.Ordinal)
                    ? StatusCodes.Status413PayloadTooLarge
                    : StatusCodes.Status400BadRequest;
                return Results.Json(new
                {
                    ok = false,
                    code = readErrCode ?? "INVALID_REQUEST",
                    error = readErrMsg ?? "无法读取上传的存档文件。",
                }, JsonOpts, statusCode: status);
            }

            try
            {
                bool isLoopback = IsDirectLoopbackRequest(ctx);
                bool markTainted = !isLoopback;

                string preferredSourceUser = ctx.Request.Query["sourceUsername"].ToString().Trim();
                var res = service.ImportAccountBackupZipFile(
                    acc,
                    tempZipPath,
                    stateDir: stateDir,
                    markImportedRunTainted: markTainted,
                    sessions: sessions,
                    preferredSourceUsername: string.IsNullOrWhiteSpace(preferredSourceUser) ? null : preferredSourceUser);

                ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
                if (!res.Ok)
                {
                    return Results.Json(new
                    {
                        ok = false,
                        code = res.ErrorCode ?? "IMPORT_FAILED",
                        error = res.Message,
                    }, JsonOpts, statusCode: StatusCodes.Status400BadRequest);
                }

                var updatedSummary = service.GetSummary(acc, stateDir);
                return Results.Json(new
                {
                    ok = true,
                    message = res.Message,
                    restoredUsername = res.RestoredUsername,
                    sourceUsername = res.SourceUsername,
                    importedActiveRun = res.ImportedActiveRun,
                    importedGhostLineups = res.ImportedGhostLineups,
                    importedSeasonTracks = res.ImportedSeasonTracks,
                    importedCollectibles = res.ImportedCollectibles,
                    autoBackupFileName = res.AutoBackupFileName,
                    summary = updatedSummary,
                }, JsonOpts);
            }
            finally
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }
        });
    }

    /// <summary>
    /// 严格身份鉴权解析：
    /// 1. Authorization: Bearer（最高权威，无效直接 401，绝不降级）；
    /// 2. X-Planner-Session（供 PC 浏览器工作台 /planner/ 使用）；
    /// 3. 非严格模式下兼容 UTF-8/Base64/明文用户名头（仅限无口令账号，禁止仅凭 X-Account-Id 冒充）。
    /// </summary>
    public static bool TryAuthenticateAccount(
        HttpContext ctx,
        AccountStore accounts,
        PlannerSessionStore? plannerSessions,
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
            errorResult = BuildAuthError("INVALID_TOKEN", "登录令牌无效或已过期，请重新登录。");
            return false;
        }

        // 2. X-Planner-Session（PC/安卓浏览器 /planner/）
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
            errorResult = BuildAuthError("INVALID_PLANNER_SESSION", "网页工作台登录已过期，请从游戏重新打开或重新登录。");
            return false;
        }

        // 3. 严格模式直接拒绝
        if (AccountAuthResolver.IsStrictAuthEnabled())
        {
            errorResult = BuildAuthError("AUTH_REQUIRED", "当前服务器已开启严格鉴权，请先登录获取有效令牌。");
            return false;
        }

        // 4. 仅凭 X-Account-Id / aid 访问一律拦截（防冒充）
        string claimedAid = ctx.Request.Headers["X-Account-Id"].ToString().Trim();
        if (string.IsNullOrEmpty(claimedAid))
            claimedAid = ctx.Request.Headers["aid"].ToString().Trim();

        string? rawUsername = CustomRuleEndpoints.ResolveUsernameFromHeaders(ctx);
        if (!string.IsNullOrEmpty(claimedAid) && string.IsNullOrEmpty(rawUsername))
        {
            errorResult = BuildAuthError("ACCOUNT_ID_SPOOF_BLOCKED", "禁止仅凭账号 ID 访问存档接口，请先登录获取令牌。");
            return false;
        }

        if (!string.IsNullOrEmpty(rawUsername))
        {
            string cleanName = AccountStore.NormalizeName(rawUsername);
            var existing = accounts.FindByUsername(cleanName);
            if (existing != null && existing.HasSecretProtection)
            {
                errorResult = BuildAuthError("PASSWORD_AUTH_REQUIRED", "该账号已开启口令保护，请使用登录令牌访问存档备份功能。");
                return false;
            }

            var resolved = existing ?? accounts.GetOrCreateByName(cleanName);
            if (!string.IsNullOrEmpty(claimedAid))
            {
                string normClaimed = claimedAid.Replace("-", "").ToLowerInvariant();
                if (!string.Equals(normClaimed, resolved.AccountId.ToString("N"), StringComparison.OrdinalIgnoreCase))
                {
                    errorResult = BuildAuthError("IDENTITY_MISMATCH", "账号标识与用户名不匹配，已拒绝访问。");
                    return false;
                }
            }

            accounts.TouchActivity(resolved);
            account = resolved;
            return true;
        }

        errorResult = BuildAuthError("AUTH_REQUIRED", "请先登录后再导出或导入存档。");
        return false;
    }

    private static async Task<(bool Ok, string? TempZipPath, string? ErrorCode, string? ErrorMsg)> ReadUploadedZipToTempFileAsync(HttpContext ctx)
    {
        string contentType = ctx.Request.ContentType ?? string.Empty;
        string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_upload_save_{Guid.NewGuid():N}.bazaarsave.zip");

        // 模式 A：multipart/form-data（流式落盘，解除 8 MB / 28.6 MB 限制）
        if (contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var form = await ctx.Request.ReadFormAsync(new FormOptions
                {
                    MultipartBodyLengthLimit = AccountSaveBackupService.MaxBackupZipBytes,
                    ValueLengthLimit = int.MaxValue,
                }, ctx.RequestAborted);
                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (file == null || file.Length <= 0)
                    return (false, null, "EMPTY_FILE", "请选择非空的 .bazaarsave.zip 存档文件。");
                if (file.Length > AccountSaveBackupService.MaxBackupZipBytes)
                    return (false, null, "FILE_TOO_LARGE", $"存档文件体积超过上限（最大 {AccountSaveBackupService.MaxBackupZipBytes / (1024 * 1024)} MB）。");

                await using var stream = file.OpenReadStream();
                return await CopyStreamToTempFileWithLimitAsync(stream, tempZipPath, AccountSaveBackupService.MaxBackupZipBytes, ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
                return (false, null, "INVALID_MULTIPART", $"读取上传表单失败：{ex.Message}");
            }
        }

        // 模式 B：JSON { "zipBase64": "..." }（供安卓 WebView JSBridge 等环境安全上传）
        if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            var (bodyOk, bodyBytes, errCode, errMsg) = await ReadStreamWithLimitAsync(
                ctx.Request.Body, MaxJsonBase64BodyBytes, ctx.RequestAborted);
            if (!bodyOk || bodyBytes == null)
                return (false, null, errCode, errMsg);

            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (false, null, "INVALID_JSON", "请求体格式无效。");

                string? b64 = null;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "zipBase64", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        b64 = prop.Value.GetString();
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(b64))
                    return (false, null, "EMPTY_FILE", "缺少 zipBase64 存档数据。");

                string clean = b64.Trim();
                int comma = clean.IndexOf(',');
                if (clean.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
                    clean = clean[(comma + 1)..];

                byte[] decoded = Convert.FromBase64String(clean);
                if (decoded.Length == 0)
                    return (false, null, "EMPTY_FILE", "存档数据解码为空。");
                if (decoded.Length > AccountSaveBackupService.MaxBackupZipBytes)
                    return (false, null, "FILE_TOO_LARGE", $"存档文件体积超过上限（最大 {AccountSaveBackupService.MaxBackupZipBytes / (1024 * 1024)} MB）。");

                await File.WriteAllBytesAsync(tempZipPath, decoded, ctx.RequestAborted);
                return (true, tempZipPath, null, null);
            }
            catch (FormatException)
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
                return (false, null, "INVALID_BASE64", "存档 Base64 数据格式无效。");
            }
            catch (JsonException)
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
                return (false, null, "INVALID_JSON", "请求体不是合法 JSON。");
            }
        }

        // 模式 C：原始二进制 ZIP（application/zip / application/octet-stream，直接流式落盘零内存拷贝）
        if (ctx.Request.ContentLength is long cl && cl > AccountSaveBackupService.MaxBackupZipBytes)
            return (false, null, "FILE_TOO_LARGE", $"存档文件体积超过上限（最大 {AccountSaveBackupService.MaxBackupZipBytes / (1024 * 1024)} MB）。");

        return await CopyStreamToTempFileWithLimitAsync(ctx.Request.Body, tempZipPath, AccountSaveBackupService.MaxBackupZipBytes, ctx.RequestAborted);
    }

    private static async Task<(bool Ok, string? TempFilePath, string? ErrorCode, string? ErrorMsg)> CopyStreamToTempFileWithLimitAsync(
        Stream stream,
        string tempFilePath,
        long maxBytes,
        CancellationToken ct)
    {
        try
        {
            long total = 0;
            byte[] buf = new byte[65536];
            await using (var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                int read;
                while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        fs.Close();
                        try { if (File.Exists(tempFilePath)) File.Delete(tempFilePath); } catch { }
                        return (false, null, "FILE_TOO_LARGE", $"上传内容超过安全上限（最大 {maxBytes / (1024 * 1024)} MB）。");
                    }
                    await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }

            if (total == 0)
            {
                try { if (File.Exists(tempFilePath)) File.Delete(tempFilePath); } catch { }
                return (false, null, "EMPTY_FILE", "上传的存档内容为空。");
            }

            return (true, tempFilePath, null, null);
        }
        catch
        {
            try { if (File.Exists(tempFilePath)) File.Delete(tempFilePath); } catch { }
            throw;
        }
    }

    private static async Task<(bool Ok, byte[]? Bytes, string? ErrorCode, string? ErrorMsg)> ReadStreamWithLimitAsync(
        Stream stream,
        long maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[65536];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return (false, null, "FILE_TOO_LARGE", $"上传内容超过安全上限（最大 {maxBytes / (1024 * 1024)} MB）。");
            ms.Write(buf, 0, read);
        }

        if (total == 0)
            return (false, null, "EMPTY_FILE", "上传的存档内容为空。");

        return (true, ms.ToArray(), null, null);
    }

    private static bool TryConsumeRateQuota(string key)
    {
        long now = Environment.TickCount64;
        var win = RateBuckets.GetOrAdd(key, _ => new RateWindow());
        Volatile.Write(ref win.LastSeenTick, now);

        lock (win.Sync)
        {
            while (win.MinuteTicks.Count > 0 && now - win.MinuteTicks.Peek() > 60_000L)
                win.MinuteTicks.Dequeue();
            while (win.HourTicks.Count > 0 && now - win.HourTicks.Peek() > 3_600_000L)
                win.HourTicks.Dequeue();

            if (win.MinuteTicks.Count >= MaxRequestsPerMinute || win.HourTicks.Count >= MaxRequestsPerHour)
                return false;

            win.MinuteTicks.Enqueue(now);
            win.HourTicks.Enqueue(now);
            return true;
        }
    }

    private static string BuildRateKey(HttpContext ctx, Guid accountId)
    {
        string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "local";
        return $"{ip}:{accountId:N}";
    }

    private static bool IsDirectLoopbackRequest(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("X-Forwarded-For") || ctx.Request.Headers.ContainsKey("X-Real-IP"))
            return false;
        var remoteIp = ctx.Connection.RemoteIpAddress;
        return remoteIp == null || IPAddress.IsLoopback(remoteIp);
    }

    private static IResult BuildAuthError(string code, string messageZh) => Results.Json(new
    {
        ok = false,
        code,
        error = messageZh,
    }, JsonOpts, statusCode: StatusCodes.Status401Unauthorized);
}
