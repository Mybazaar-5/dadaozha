#nullable enable
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarServer.Accounts;
using BazaarServer.Services;
using Microsoft.Net.Http.Headers;

namespace BazaarServer.Endpoints;

/// <summary>
/// 阿里云 OSS 分发配置、跨端加密存档快传与公开云端分享端点：
/// <list type="bullet">
///   <item><c>GET /api/oss/config</c>：公开只读分发配置（绝不透出任何 AccessKey / Secret）</item>
///   <item><c>POST /api/oss/transfer/init</c> / <c>POST /api/oss/transfer/complete</c> / <c>GET /api/oss/transfer/{code}</c>：24h 加密存档快传预签名</item>
///   <item><c>POST /api/oss/shared/upload-init</c> / <c>POST /api/oss/shared/publish</c> / <c>GET /api/oss/shared/list</c> / <c>GET /api/oss/shared/{shortCode}</c>：蓝图/回放/预设存档/Mod 云端分享</item>
///   <item><c>GET /api/oss/cloud-save/status</c> / <c>POST /api/oss/cloud-save/upload-init</c> / <c>POST /api/oss/cloud-save/upload-commit</c> / <c>GET /api/oss/cloud-save/download</c>：银行级强鉴权账号云存档</item>
/// </list>
/// </summary>
public static class OssDistributionEndpoints
{
    public const string TransfersFileName = "oss-transfers.json";
    public const string SharedIndexFileName = "oss-shared-index.json";
    public const string CloudSavesFileName = "oss-cloud-saves.json";

    public const int TransferInitMaxPerMinute = 20;
    public const int TransferGetMaxPerMinute = 30;
    public const int SharedInitMaxPerMinute = 20;
    public const int CloudSaveUploadInitMaxPerMinute = 15;
    public const int CloudSaveDownloadMaxPerMinute = 30;
    public const int CloudSaveMaxHistoryCount = 3;

    public const long SharedUploadMaxBytes = 32L * 1024 * 1024;
    public const int MaxRetainedSharedItems = 500;
    public const int MaxRequestBodyBytes = 32 * 1024;

    private const int MaxPendingUploadsPerAccount = 16;
    private const string TransferContentType = "application/octet-stream";
    private const string CodeAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private static readonly TimeSpan PresignedUrlTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TransferRecordTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan SharedDraftTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan CloudSavePendingUploadTtl = TimeSpan.FromMinutes(10);

    private static readonly HashSet<string> AllowedSharedKinds = new(StringComparer.Ordinal)
    {
        "blueprint",
        "replay",
        "preset_save",
        "mod",
    };

    // 按长度倒序排列，确保优先匹配 .bazaarsave.zip / .bazaarmod.zip 复合扩展名
    private static readonly string[] AllowedSharedExtensions =
    [
        ".bazaarsave.zip",
        ".bazaarmod.zip",
        ".json",
        ".zip",
    ];

    private static readonly JsonSerializerOptions ApiJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null, // 必须为 null，避免 headers 字典中的 "Content-Type" 被改写大小写
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions RequestJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 16,
    };

    private static readonly JsonSerializerOptions StoreJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly ConcurrentBag<WeakReference<OssEndpointContext>> ActiveContexts = new();

    /// <summary>供单元测试清理所有已登记端点实例的内存状态与限流桶。</summary>
    public static void ClearStateForTesting()
    {
        while (ActiveContexts.TryTake(out var weakRef))
        {
            if (weakRef.TryGetTarget(out var ctx))
            {
                ctx.ResetInMemoryState();
            }
        }
    }

    /// <summary>注册全部 <c>/api/oss/*</c> 端点（生产入口：自动按环境变量或 <c>{stateDir}/oss.local.json</c> 加载配置）。</summary>
    public static void Map(WebApplication app, string stateDir)
        => Map(app, stateDir, configOverride: null);

    /// <summary>注册全部 <c>/api/oss/*</c> 端点（支持测试注入独立 <see cref="OssConfig"/> 与临时 <paramref name="stateDir"/>）。</summary>
    public static void Map(WebApplication app, string stateDir, OssConfig? configOverride)
    {
        ArgumentNullException.ThrowIfNull(app);

        string effectiveStateDir = string.IsNullOrWhiteSpace(stateDir)
            ? Path.Combine(AppContext.BaseDirectory, "state")
            : Path.GetFullPath(stateDir);
        Directory.CreateDirectory(effectiveStateDir);

        OssConfig config = configOverride ?? OssConfig.Load(effectiveStateDir);
        var context = new OssEndpointContext(effectiveStateDir, config);
        ActiveContexts.Add(new WeakReference<OssEndpointContext>(context));

        // ── 1. GET /api/oss/config（公开只读，绝不返回 AccessKey / Secret）────────
        app.MapGet("/api/oss/config", (HttpContext ctx) =>
        {
            ctx.Response.Headers[HeaderNames.CacheControl] = "public, max-age=60";
            OssConfig cfg = context.Config;
            return Results.Json(new
            {
                enabled = cfg.Enabled,
                publicBaseUrl = cfg.PublicBaseUrl,
                manifestUrl = cfg.ManifestUrl,
                signatureUrl = cfg.SignatureUrl,
                manifestPublicKeyB64 = cfg.ManifestPublicKeyB64,
                transferEnabled = cfg.TransferEnabled,
                transferMaxBytes = cfg.TransferMaxBytes,
                sharedEnabled = cfg.SharedUploadEnabled,
                cloudSaveEnabled = cfg.TransferEnabled,
                fallbackReleaseUrl = cfg.FallbackReleaseUrl,
            }, ApiJsonOpts);
        });

        // ── 2. POST /api/oss/transfer/init ────────────────────────────────────
        app.MapPost("/api/oss/transfer/init", async (HttpContext ctx) =>
        {
            string clientIp = ResolveSafeClientIpForRateLimit(ctx);
            if (!context.TryConsumeRateLimit("transfer-init:" + clientIp, TransferInitMaxPerMinute))
            {
                return ErrorJson(StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "请求过于频繁，请稍后再试。");
            }

            if (!context.Config.TransferEnabled)
            {
                return ErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云端存档快传功能，请联系服主配置对象存储凭证。");
            }

            var (req, bodyError) = await ReadJsonBodyAsync<TransferInitRequest>(ctx);
            if (bodyError != null)
                return bodyError;

            if (req!.SizeBytes <= 0)
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_SIZE", "文件大小必须大于 0。");
            if (req.SizeBytes > context.Config.TransferMaxBytes)
                return ErrorJson(StatusCodes.Status400BadRequest, "SIZE_EXCEEDED", $"文件体积超出上限（最大 {context.Config.TransferMaxBytes / (1024 * 1024)} MB）。");

            string normalizedSha256 = string.Empty;
            if (!string.IsNullOrWhiteSpace(req.Sha256Hex))
            {
                if (!TryNormalizeSha256Hex(req.Sha256Hex, out normalizedSha256))
                    return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_SHA256", "sha256Hex 必须为 64 位十六进制字符串。");
            }

            string fileName = SanitizeFileName(req.FileName, "save.bazaarsave.enc", 128);
            string sourcePlatform = SanitizeShortLabel(req.SourcePlatform, string.Empty, 32);

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            DateTimeOffset expiresAtUtc = nowUtc.Add(TransferRecordTtl);
            string objectKey = $"private/transfer/{nowUtc:yyyyMMdd}/{Guid.NewGuid():N}.enc";

            TransferRecord record = context.CreateTransferRecord(
                objectKey,
                req.SizeBytes,
                normalizedSha256,
                fileName,
                sourcePlatform,
                nowUtc,
                expiresAtUtc);

            string uploadUrl = context.OssClient.GeneratePresignedPutUrl(
                record.ObjectKey,
                PresignedUrlTtl,
                contentType: TransferContentType,
                nowUtcOverride: nowUtc);

            return Results.Json(new
            {
                ok = true,
                transferCode = record.TransferCode,
                uploadUrl,
                method = "PUT",
                headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Content-Type"] = TransferContentType,
                },
                expiresAtUtc = record.ExpiresAtUtc.ToString("O"),
                maxBytes = context.Config.TransferMaxBytes,
            }, ApiJsonOpts);
        });

        // ── 3. POST /api/oss/transfer/complete ────────────────────────────────
        app.MapPost("/api/oss/transfer/complete", async (HttpContext ctx) =>
        {
            if (!context.Config.TransferEnabled)
            {
                return ErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云端存档快传功能，请联系服主配置对象存储凭证。");
            }

            var (req, bodyError) = await ReadJsonBodyAsync<TransferCompleteRequest>(ctx);
            if (bodyError != null)
                return bodyError;

            string code = NormalizeCode(req!.TransferCode);
            if (code.Length != 6)
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_CODE", "请输入有效的 6 位快传提取码。");

            TransferRecord? completed = context.MarkTransferReady(code, DateTimeOffset.UtcNow);
            if (completed == null)
                return ErrorJson(StatusCodes.Status404NotFound, "TRANSFER_NOT_FOUND", "快传提取码不存在或已过期。");

            return Results.Json(new
            {
                ok = true,
                transferCode = completed.TransferCode,
                expiresAtUtc = completed.ExpiresAtUtc.ToString("O"),
            }, ApiJsonOpts);
        });

        // ── 4. GET /api/oss/transfer/{code} ───────────────────────────────────
        app.MapGet("/api/oss/transfer/{code}", (HttpContext ctx, string code) =>
        {
            string clientIp = ResolveSafeClientIpForRateLimit(ctx);
            if (!context.TryConsumeRateLimit("transfer-get:" + clientIp, TransferGetMaxPerMinute))
            {
                return ErrorJson(StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "查询过于频繁，请稍后再试。");
            }

            if (!context.Config.TransferEnabled)
            {
                return ErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云端存档快传功能，请联系服主配置对象存储凭证。");
            }

            string normalizedCode = NormalizeCode(code);
            if (normalizedCode.Length != 6)
                return ErrorJson(StatusCodes.Status404NotFound, "TRANSFER_NOT_FOUND", "快传提取码不存在或已过期。");

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            TransferRecord? record = context.FindValidTransfer(normalizedCode, nowUtc);
            if (record == null)
                return ErrorJson(StatusCodes.Status404NotFound, "TRANSFER_NOT_FOUND", "快传提取码不存在或已过期。");

            // 严格要求发送端完成 complete 确认，防止拉取到未上传完毕的空对象
            if (!record.Ready)
                return ErrorJson(StatusCodes.Status409Conflict, "TRANSFER_NOT_READY", "发送端尚未完成上传，请稍候片刻再试。");

            string downloadUrl = context.OssClient.GeneratePresignedGetUrl(
                record.ObjectKey,
                PresignedUrlTtl,
                nowUtcOverride: nowUtc);

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(new
            {
                ok = true,
                transferCode = record.TransferCode,
                downloadUrl,
                sizeBytes = record.SizeBytes,
                sha256Hex = record.Sha256Hex,
                fileName = record.FileName,
                sourcePlatform = record.SourcePlatform,
                expiresAtUtc = record.ExpiresAtUtc.ToString("O"),
            }, ApiJsonOpts);
        });

        // ── 5. POST /api/oss/shared/upload-init ───────────────────────────────
        app.MapPost("/api/oss/shared/upload-init", async (HttpContext ctx) =>
        {
            string clientIp = ResolveSafeClientIpForRateLimit(ctx);
            if (!context.TryConsumeRateLimit("shared-init:" + clientIp, SharedInitMaxPerMinute))
            {
                return ErrorJson(StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "上传初始化过于频繁，请稍后再试。");
            }

            if (!context.Config.SharedUploadEnabled)
            {
                return ErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云端分享上传功能，请联系服主配置对象存储凭证。");
            }

            var (req, bodyError) = await ReadJsonBodyAsync<SharedUploadInitRequest>(ctx);
            if (bodyError != null)
                return bodyError;

            string kind = (req!.Kind ?? string.Empty).Trim().ToLowerInvariant();
            if (!AllowedSharedKinds.Contains(kind))
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_KIND", "不支持的分享类型，仅支持 blueprint、replay、preset_save、mod。");

            string title = SanitizeShortLabel(req.Title, string.Empty, 80);
            if (string.IsNullOrEmpty(title))
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_TITLE", "分享标题不能为空。");

            string description = SanitizeMultilineText(req.Description, 500);
            string author = SanitizeShortLabel(req.Author, "匿名玩家", 40);

            if (req.SizeBytes <= 0)
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_SIZE", "文件大小必须大于 0。");
            if (req.SizeBytes > SharedUploadMaxBytes)
                return ErrorJson(StatusCodes.Status400BadRequest, "SIZE_EXCEEDED", $"分享文件体积超出上限（最大 {SharedUploadMaxBytes / (1024 * 1024)} MB）。");

            if (!TryNormalizeSha256Hex(req.Sha256Hex, out string sha256Hex))
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_SHA256", "sha256Hex 必须为 64 位十六进制字符串。");

            if (!TryResolveAllowedSharedExtension(req.FileName, kind, out string ext))
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_EXTENSION", "文件后缀不在允许范围内（仅支持 .json、.zip、.bazaarsave.zip、.bazaarmod.zip）。");

            string contentType = string.Equals(ext, ".json", StringComparison.Ordinal)
                ? "application/json"
                : "application/zip";

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            string objectKey = $"public/shared/{kind}/{nowUtc:yyyyMMdd}/{Guid.NewGuid():N}{ext}";
            string publicUrl = context.OssClient.BuildPublicObjectUrl(objectKey);

            SharedRecord record = context.CreateSharedDraft(
                kind,
                title,
                description,
                author,
                req.SizeBytes,
                sha256Hex,
                objectKey,
                publicUrl,
                nowUtc);

            string uploadUrl = context.OssClient.GeneratePresignedPutUrl(
                record.ObjectKey,
                PresignedUrlTtl,
                contentType: contentType,
                nowUtcOverride: nowUtc);

            return Results.Json(new
            {
                ok = true,
                shortCode = record.ShortCode,
                uploadUrl,
                publicUrl = record.PublicUrl,
                method = "PUT",
                headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Content-Type"] = contentType,
                },
            }, ApiJsonOpts);
        });

        // ── 6. POST /api/oss/shared/publish ───────────────────────────────────
        app.MapPost("/api/oss/shared/publish", async (HttpContext ctx) =>
        {
            if (!context.Config.SharedUploadEnabled)
            {
                return ErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云端分享上传功能，请联系服主配置对象存储凭证。");
            }

            var (req, bodyError) = await ReadJsonBodyAsync<SharedPublishRequest>(ctx);
            if (bodyError != null)
                return bodyError;

            string shortCode = NormalizeCode(req!.ShortCode);
            if (string.IsNullOrEmpty(shortCode))
                return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_CODE", "shortCode 不能为空。");

            SharedRecord? published = context.PublishSharedItem(shortCode, DateTimeOffset.UtcNow);
            if (published == null)
                return ErrorJson(StatusCodes.Status404NotFound, "SHARED_NOT_FOUND", "分享记录不存在或已失效。");

            return Results.Json(new
            {
                ok = true,
                shortCode = published.ShortCode,
                publicUrl = published.PublicUrl,
                publishedAtUtc = published.PublishedAtUtc?.ToString("O"),
            }, ApiJsonOpts);
        });

        // ── 7. GET /api/oss/shared/list?kind=&limit=30 ────────────────────────
        app.MapGet("/api/oss/shared/list", (HttpContext ctx) =>
        {
            string? kindRaw = ctx.Request.Query["kind"].FirstOrDefault();
            string? kindFilter = null;
            if (!string.IsNullOrWhiteSpace(kindRaw))
            {
                string normKind = kindRaw.Trim().ToLowerInvariant();
                if (!AllowedSharedKinds.Contains(normKind))
                    return ErrorJson(StatusCodes.Status400BadRequest, "INVALID_KIND", "不支持的分享筛选类型。");
                kindFilter = normKind;
            }

            int limit = 30;
            string? limitRaw = ctx.Request.Query["limit"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(limitRaw) && int.TryParse(limitRaw.Trim(), out int parsedLimit))
                limit = Math.Clamp(parsedLimit, 1, 100);

            var items = context.ListPublishedShared(kindFilter, limit)
                .Select(ToSharedItemDto)
                .ToList();

            return Results.Json(new
            {
                ok = true,
                items,
            }, ApiJsonOpts);
        });

        // ── 8. GET /api/oss/shared/{shortCode} ────────────────────────────────
        app.MapGet("/api/oss/shared/{shortCode}", (string shortCode) =>
        {
            string normalized = NormalizeCode(shortCode);
            if (string.IsNullOrEmpty(normalized))
                return ErrorJson(StatusCodes.Status404NotFound, "SHARED_NOT_FOUND", "未找到对应的云端分享内容。");

            SharedRecord? record = context.FindPublishedShared(normalized);
            if (record == null)
                return ErrorJson(StatusCodes.Status404NotFound, "SHARED_NOT_FOUND", "未找到对应的云端分享内容。");

            return Results.Json(new
            {
                ok = true,
                item = ToSharedItemDto(record),
            }, ApiJsonOpts);
        });

        // ── 9. GET /api/oss/cloud-save/status（严格 Bearer Token 强鉴权）────────
        app.MapGet("/api/oss/cloud-save/status", (HttpContext ctx) =>
        {
            if (!TryAuthenticateCloudSaveBearer(ctx, out var acc, out var authErr))
                return authErr!;

            string accountIdD = acc!.AccountId.ToString("D");
            var (latest, previous) = context.GetCloudSaveStatus(accountIdD, DateTimeOffset.UtcNow);

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(new
            {
                ok = true,
                enabled = context.Config.TransferEnabled,
                accountId = accountIdD,
                username = acc.Username,
                hasCloudSave = latest != null,
                latest,
                previous,
            }, ApiJsonOpts);
        });

        // ── 10. POST /api/oss/cloud-save/upload-init（严格 Bearer + 乐观并发锁）──
        app.MapPost("/api/oss/cloud-save/upload-init", async (HttpContext ctx) =>
        {
            if (!TryAuthenticateCloudSaveBearer(ctx, out var acc, out var authErr))
                return authErr!;

            string accountIdD = acc!.AccountId.ToString("D");
            string clientIp = ResolveSafeClientIpForRateLimit(ctx);
            if (!context.TryConsumeRateLimit($"cloud-save-upload-init:{accountIdD}:{clientIp}", CloudSaveUploadInitMaxPerMinute))
            {
                return CloudSaveErrorJson(StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "云存档上传初始化过于频繁，请稍后再试。");
            }

            if (!context.Config.TransferEnabled)
            {
                return CloudSaveErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云存档存储服务，请联系服主配置对象存储凭证。");
            }

            var (req, bodyError) = await ReadJsonBodyAsync<CloudSaveUploadInitRequest>(ctx, useCloudSaveErrorFormat: true);
            if (bodyError != null)
                return bodyError;

            if (req!.SizeBytes <= 0)
                return CloudSaveErrorJson(StatusCodes.Status400BadRequest, "INVALID_SIZE", "存档文件大小必须大于 0。");
            if (req.SizeBytes > context.Config.TransferMaxBytes)
                return CloudSaveErrorJson(StatusCodes.Status400BadRequest, "SIZE_EXCEEDED", $"存档文件体积超出上限（最大 {context.Config.TransferMaxBytes / (1024 * 1024)} MB）。");

            string normalizedSha256 = string.Empty;
            if (!string.IsNullOrWhiteSpace(req.Sha256Hex))
            {
                if (!TryNormalizeSha256Hex(req.Sha256Hex, out normalizedSha256))
                    return CloudSaveErrorJson(StatusCodes.Status400BadRequest, "INVALID_SHA256", "sha256Hex 必须为 64 位十六进制字符串。");
            }

            string deviceLabel = SanitizeShortLabel(req.DeviceLabel, string.Empty, 64);
            string sourcePlatform = SanitizeShortLabel(req.SourcePlatform, string.Empty, 32);
            CloudSaveSummaryDto summary = SanitizeCloudSaveSummary(req.Summary);

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            var initResult = context.TryInitCloudSaveUpload(
                accountIdD,
                req.SizeBytes,
                normalizedSha256,
                req.ExpectedBaseRevision,
                req.ForceOverwrite,
                deviceLabel,
                sourcePlatform,
                summary,
                nowUtc);

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            if (initResult.IsConflict)
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "CONFLICT_NEWER_CLOUD",
                    message = "云端已有更新的存档版本，请先确认后再覆盖。",
                    error = "云端已有更新的存档版本，请先确认后再覆盖。",
                    latest = initResult.ConflictLatest,
                }, ApiJsonOpts, statusCode: StatusCodes.Status409Conflict);
            }

            CloudSavePendingUploadRecord pending = initResult.Pending!;
            DateTimeOffset presignExpiresAtUtc = nowUtc.Add(PresignedUrlTtl);
            string uploadUrl = context.OssClient.GeneratePresignedPutUrl(
                pending.ObjectKey,
                PresignedUrlTtl,
                contentType: TransferContentType,
                nowUtcOverride: nowUtc);

            return Results.Json(new
            {
                ok = true,
                uploadToken = pending.UploadToken,
                nextRevision = pending.NextRevision,
                uploadUrl,
                method = "PUT",
                headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Content-Type"] = TransferContentType,
                },
                expiresAtUtc = presignExpiresAtUtc.ToString("O"),
                maxBytes = context.Config.TransferMaxBytes,
            }, ApiJsonOpts);
        });

        // ── 11. POST /api/oss/cloud-save/upload-commit（严格归属校验 + 原子推进）──
        app.MapPost("/api/oss/cloud-save/upload-commit", async (HttpContext ctx) =>
        {
            if (!TryAuthenticateCloudSaveBearer(ctx, out var acc, out var authErr))
                return authErr!;

            if (!context.Config.TransferEnabled)
            {
                return CloudSaveErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云存档存储服务，请联系服主配置对象存储凭证。");
            }

            var (req, bodyError) = await ReadJsonBodyAsync<CloudSaveUploadCommitRequest>(ctx, useCloudSaveErrorFormat: true);
            if (bodyError != null)
                return bodyError;

            string uploadToken = !string.IsNullOrWhiteSpace(req!.UploadToken)
                ? req.UploadToken.Trim()
                : (!string.IsNullOrWhiteSpace(req.UploadId)
                    ? req.UploadId.Trim()
                    : (req.DraftId ?? string.Empty).Trim());
            if (string.IsNullOrEmpty(uploadToken))
                return CloudSaveErrorJson(StatusCodes.Status400BadRequest, "INVALID_UPLOAD_TOKEN", "uploadToken 不能为空。");

            string accountIdD = acc!.AccountId.ToString("D");
            var commitResult = context.TryCommitCloudSaveUpload(accountIdD, uploadToken, DateTimeOffset.UtcNow);

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            if (commitResult.Status == CloudSaveCommitStatus.NotFound)
            {
                return CloudSaveErrorJson(StatusCodes.Status404NotFound, "UPLOAD_TOKEN_NOT_FOUND", "上传凭证不存在、不属于当前账号或已过期，请重新上传。");
            }
            if (commitResult.Status == CloudSaveCommitStatus.Conflict)
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "CONFLICT_NEWER_CLOUD",
                    message = "云端已有更新的存档版本，请先确认后再覆盖。",
                    error = "云端已有更新的存档版本，请先确认后再覆盖。",
                    latest = commitResult.Latest,
                }, ApiJsonOpts, statusCode: StatusCodes.Status409Conflict);
            }

            // 历史超出 3 份时在锁外异步 best-effort 删除最旧 OSS 对象，绝不阻塞主请求
            if (commitResult.EvictedObjectKeys.Count > 0)
            {
                OssConfig cfgSnapshot = context.Config;
                foreach (string staleKey in commitResult.EvictedObjectKeys)
                {
                    string keyToDelete = staleKey;
                    _ = Task.Run(() => AliyunOssClient.TryDeleteObjectBestEffortAsync(cfgSnapshot, keyToDelete));
                }
            }

            return Results.Json(new
            {
                ok = true,
                latest = commitResult.Latest,
                previous = commitResult.Previous,
            }, ApiJsonOpts);
        });

        // ── 12. GET /api/oss/cloud-save/download?slot=latest|previous ───────────
        app.MapGet("/api/oss/cloud-save/download", (HttpContext ctx) =>
        {
            if (!TryAuthenticateCloudSaveBearer(ctx, out var acc, out var authErr))
                return authErr!;

            string accountIdD = acc!.AccountId.ToString("D");
            string clientIp = ResolveSafeClientIpForRateLimit(ctx);
            if (!context.TryConsumeRateLimit($"cloud-save-download:{accountIdD}:{clientIp}", CloudSaveDownloadMaxPerMinute))
            {
                return CloudSaveErrorJson(StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "云存档下载请求过于频繁，请稍后再试。");
            }

            if (!context.Config.TransferEnabled)
            {
                return CloudSaveErrorJson(StatusCodes.Status503ServiceUnavailable, "OSS_NOT_CONFIGURED", "服务端暂未开启云存档存储服务，请联系服主配置对象存储凭证。");
            }

            string rawSlot = ctx.Request.Query["slot"].FirstOrDefault()?.Trim().ToLowerInvariant() ?? string.Empty;
            string slot = string.IsNullOrEmpty(rawSlot) ? "latest" : rawSlot;
            if (!string.Equals(slot, "latest", StringComparison.Ordinal)
                && !string.Equals(slot, "previous", StringComparison.Ordinal))
            {
                return CloudSaveErrorJson(StatusCodes.Status400BadRequest, "INVALID_SLOT", "无效的存档槽位参数，仅支持 latest 或 previous。");
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            CloudSaveSlotDto? metadata = context.GetCloudSaveSlot(accountIdD, slot, nowUtc);
            string expectedPrefix = $"private/cloud-saves/{accountIdD}/";
            if (metadata == null
                || string.IsNullOrWhiteSpace(metadata.ObjectKey)
                || !metadata.ObjectKey.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return CloudSaveErrorJson(StatusCodes.Status404NotFound, "NO_CLOUD_SAVE", "云端还没有该版本的存档记录。");
            }

            DateTimeOffset expiresAtUtc = nowUtc.Add(PresignedUrlTtl);
            string downloadUrl = context.OssClient.GeneratePresignedGetUrl(
                metadata.ObjectKey,
                PresignedUrlTtl,
                nowUtcOverride: nowUtc);

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(new
            {
                ok = true,
                slot,
                metadata,
                downloadUrl,
                expiresAtUtc = expiresAtUtc.ToString("O"),
            }, ApiJsonOpts);
        });
    }

    private static object ToSharedItemDto(SharedRecord r) => new
    {
        shortCode = r.ShortCode,
        kind = r.Kind,
        title = r.Title,
        description = r.Description,
        author = r.Author,
        sizeBytes = r.SizeBytes,
        sha256Hex = r.Sha256Hex,
        downloadUrl = r.PublicUrl,
        createdAtUtc = r.CreatedAtUtc.ToString("O"),
    };

    private static IResult ErrorJson(int statusCode, string code, string error)
        => Results.Json(new { ok = false, code, error }, ApiJsonOpts, statusCode: statusCode);

    private static IResult CloudSaveErrorJson(int statusCode, string code, string message)
        => Results.Json(new { ok = false, code, message, error = message }, ApiJsonOpts, statusCode: statusCode);

    /// <summary>
    /// 云存档银行级强鉴权：仅接受真实有效的 <c>Authorization: Bearer &lt;accessToken&gt;</c>（经现有 <see cref="AccountAuthResolver"/> 与 <see cref="AccountStore"/> 核验）。
    /// 严禁降级到任何用户名/账号 ID 请求头（如 X-Bazaar-Username-Utf8 / X-Username / X-Account-Id / X-Planner-Session），杜绝越权冒充。
    /// </summary>
    private static bool TryAuthenticateCloudSaveBearer(
        HttpContext ctx,
        out AccountStore.Account? account,
        out IResult? errorResult)
    {
        account = null;
        errorResult = null;

        AccountStore? accounts = ctx.RequestServices.GetService<AccountStore>();
        if (accounts == null)
        {
            errorResult = CloudSaveErrorJson(StatusCodes.Status401Unauthorized, "AUTH_REQUIRED", "请先登录账号后再使用云存档。");
            return false;
        }

        string authHeader = ctx.Request.Headers["Authorization"].ToString().Trim();
        if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(authHeader[7..]))
        {
            errorResult = CloudSaveErrorJson(StatusCodes.Status401Unauthorized, "AUTH_REQUIRED", "请先登录账号后再使用云存档。");
            return false;
        }

        var resolution = AccountAuthResolver.Resolve(
            ctx,
            accounts,
            requireAuth: true,
            allowLegacyUsernameFallback: false);
        if (!resolution.IsAuthenticated
            || resolution.Strength != AccountAuthResolver.AuthStrength.BearerToken
            || resolution.Account == null)
        {
            errorResult = CloudSaveErrorJson(StatusCodes.Status401Unauthorized, "AUTH_REQUIRED", "请先登录账号后再使用云存档。");
            return false;
        }

        accounts.TouchActivity(resolution.Account);
        account = resolution.Account;
        return true;
    }

    private static CloudSaveSummaryDto SanitizeCloudSaveSummary(CloudSaveSummaryDto? raw) => new()
    {
        RunsCompleted = Math.Max(0, raw?.RunsCompleted ?? 0),
        Victories = Math.Max(0, raw?.Victories ?? 0),
        RankLabel = SanitizeShortLabel(raw?.RankLabel, string.Empty, 64),
        ActiveRunSummary = SanitizeShortLabel(raw?.ActiveRunSummary, string.Empty, 128),
    };

    private static async Task<(T? Value, IResult? Error)> ReadJsonBodyAsync<T>(
        HttpContext ctx,
        bool useCloudSaveErrorFormat = false) where T : class
    {
        IResult MakeErr(int statusCode, string code, string msg)
            => useCloudSaveErrorFormat ? CloudSaveErrorJson(statusCode, code, msg) : ErrorJson(statusCode, code, msg);

        if (ctx.Request.ContentLength is > MaxRequestBodyBytes)
            return (null, MakeErr(StatusCodes.Status413PayloadTooLarge, "BODY_TOO_LARGE", "请求体过大。"));

        try
        {
            using var ms = new MemoryStream();
            byte[] buffer = new byte[4096];
            int total = 0;
            while (true)
            {
                int read = await ctx.Request.Body.ReadAsync(buffer, 0, buffer.Length, ctx.RequestAborted);
                if (read <= 0)
                    break;
                total += read;
                if (total > MaxRequestBodyBytes)
                    return (null, MakeErr(StatusCodes.Status413PayloadTooLarge, "BODY_TOO_LARGE", "请求体过大。"));
                ms.Write(buffer, 0, read);
            }

            if (total == 0)
                return (null, MakeErr(StatusCodes.Status400BadRequest, "EMPTY_BODY", "请求体不能为空。"));

            T? parsed = JsonSerializer.Deserialize<T>(ms.GetBuffer().AsSpan(0, total), RequestJsonOpts);
            if (parsed == null)
                return (null, MakeErr(StatusCodes.Status400BadRequest, "INVALID_JSON", "请求 JSON 格式无效。"));
            return (parsed, null);
        }
        catch (JsonException)
        {
            return (null, MakeErr(StatusCodes.Status400BadRequest, "INVALID_JSON", "请求 JSON 格式无效。"));
        }
    }

    private static bool TryNormalizeSha256Hex(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();
        if (s.Length != 64)
            return false;

        Span<char> chars = stackalloc char[64];
        for (int i = 0; i < 64; i++)
        {
            char c = s[i];
            if (c is >= '0' and <= '9')
                chars[i] = c;
            else if (c is >= 'a' and <= 'f')
                chars[i] = c;
            else if (c is >= 'A' and <= 'F')
                chars[i] = (char)(c - 'A' + 'a');
            else
                return false;
        }

        normalized = new string(chars);
        return true;
    }

    private static bool TryResolveAllowedSharedExtension(string? fileName, string kind, out string extension)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            extension = kind switch
            {
                "blueprint" or "replay" => ".json",
                "preset_save" => ".bazaarsave.zip",
                "mod" => ".bazaarmod.zip",
                _ => ".json",
            };
            return true;
        }

        string trimmed = fileName.Trim();
        foreach (string allowed in AllowedSharedExtensions)
        {
            if (trimmed.EndsWith(allowed, StringComparison.OrdinalIgnoreCase))
            {
                extension = allowed;
                return true;
            }
        }

        extension = string.Empty;
        return false;
    }

    private static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        return raw.Trim().ToUpperInvariant();
    }

    private static string GenerateUnambiguousCode(int length)
    {
        Span<char> chars = stackalloc char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        }
        return new string(chars);
    }

    private static string SanitizeFileName(string? raw, string fallback, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        string name = raw.Trim().Replace('\\', '/');
        int slashIdx = name.LastIndexOf('/');
        if (slashIdx >= 0)
            name = name[(slashIdx + 1)..];

        var sb = new StringBuilder(Math.Min(name.Length, maxLen));
        foreach (char c in name)
        {
            if (char.IsControl(c) || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                continue;
            sb.Append(c);
            if (sb.Length >= maxLen)
                break;
        }

        string cleaned = sb.ToString().Trim().Trim('.');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private static string SanitizeShortLabel(string? raw, string fallback, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char c in raw.Trim())
        {
            if (char.IsControl(c))
                continue;
            sb.Append(c);
            if (sb.Length >= maxLen)
                break;
        }
        string cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private static string SanitizeMultilineText(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char c in raw.Trim())
        {
            if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
                continue;
            sb.Append(c);
            if (sb.Length >= maxLen)
                break;
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// 仅当直连来源是本机回环（反代）时信任 X-Real-IP / X-Forwarded-For，防公网伪造绕过限频。
    /// </summary>
    private static string ResolveSafeClientIpForRateLimit(HttpContext ctx)
    {
        var remoteIp = ctx.Connection.RemoteIpAddress;
        if (remoteIp != null && IPAddress.IsLoopback(remoteIp))
        {
            string realIp = ctx.Request.Headers["X-Real-IP"].ToString().Trim();
            if (!string.IsNullOrEmpty(realIp) && IPAddress.TryParse(realIp, out var parsedReal))
                return parsedReal.ToString();

            string xff = ctx.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(xff))
            {
                string first = xff.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
                if (IPAddress.TryParse(first, out var parsedXff))
                    return parsedXff.ToString();
            }
        }
        return remoteIp?.ToString() ?? "unknown";
    }

    private sealed class RateWindow
    {
        public readonly object Sync = new();
        public readonly Queue<long> MinuteTicks = new();
        public long LastSeenTick;
    }

    private sealed class TransferInitRequest
    {
        public long SizeBytes { get; set; }
        public string? Sha256Hex { get; set; }
        public string? FileName { get; set; }
        public string? SourcePlatform { get; set; }
    }

    private sealed class TransferCompleteRequest
    {
        public string? TransferCode { get; set; }
    }

    private sealed class SharedUploadInitRequest
    {
        public string? Kind { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Author { get; set; }
        public long SizeBytes { get; set; }
        public string? Sha256Hex { get; set; }
        public string? FileName { get; set; }
    }

    private sealed class SharedPublishRequest
    {
        public string? ShortCode { get; set; }
    }

    private sealed class CloudSaveUploadInitRequest
    {
        public long SizeBytes { get; set; }
        public string? Sha256Hex { get; set; }
        public int? ExpectedBaseRevision { get; set; }
        public bool ForceOverwrite { get; set; }
        public string? DeviceLabel { get; set; }
        public string? SourcePlatform { get; set; }
        public CloudSaveSummaryDto? Summary { get; set; }
    }

    private sealed class CloudSaveUploadCommitRequest
    {
        public string? UploadToken { get; set; }
        /// <summary>向后兼容旧版 PC 端错误发送的 uploadId / draftId 字段名（仍严格走 Bearer 鉴权 + 账号归属 + 过期校验）。</summary>
        public string? UploadId { get; set; }
        public string? DraftId { get; set; }
    }

    private sealed class CloudSavePendingUploadRecord
    {
        public string UploadToken { get; set; } = string.Empty;
        public string AccountId { get; set; } = string.Empty;
        public int NextRevision { get; set; }
        public int? ExpectedBaseRevision { get; set; }
        public bool ForceOverwrite { get; set; }
        public string ObjectKey { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Sha256Hex { get; set; } = string.Empty;
        public string DeviceLabel { get; set; } = string.Empty;
        public string SourcePlatform { get; set; } = string.Empty;
        public CloudSaveSummaryDto Summary { get; set; } = new();
        public DateTime CreatedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }

    private sealed class AccountCloudSaveRecord
    {
        public string AccountId { get; set; } = string.Empty;
        public CloudSaveSlotDto? Latest { get; set; }
        public CloudSaveSlotDto? Previous { get; set; }
        public List<CloudSaveSlotDto> History { get; set; } = new();
        public List<CloudSavePendingUploadRecord> PendingUploads { get; set; } = new();
    }

    private sealed class CloudSaveInitResult
    {
        public bool IsConflict { get; init; }
        public CloudSaveSlotDto? ConflictLatest { get; init; }
        public CloudSavePendingUploadRecord? Pending { get; init; }
    }

    private enum CloudSaveCommitStatus
    {
        Committed = 0,
        NotFound = 1,
        Conflict = 2,
    }

    private sealed class CloudSaveCommitResult
    {
        public CloudSaveCommitStatus Status { get; init; }
        public CloudSaveSlotDto? Latest { get; init; }
        public CloudSaveSlotDto? Previous { get; init; }
        public List<string> EvictedObjectKeys { get; init; } = new();
    }

    private sealed class TransferRecord
    {
        public string TransferCode { get; set; } = string.Empty;
        public string ObjectKey { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Sha256Hex { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string SourcePlatform { get; set; } = string.Empty;
        public bool Ready { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
    }

    private sealed class SharedRecord
    {
        public string ShortCode { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Sha256Hex { get; set; } = string.Empty;
        public string ObjectKey { get; set; } = string.Empty;
        public string PublicUrl { get; set; } = string.Empty;
        public bool Published { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset? PublishedAtUtc { get; set; }
    }

    /// <summary>单实例状态封装：将配置、文件索引、锁与限流桶完全隔离到每个映射上下文，避免测试间串扰。</summary>
    private sealed class OssEndpointContext
    {
        private readonly string _transfersPath;
        private readonly string _sharedIndexPath;
        private readonly string _cloudSavesPath;
        private readonly object _transferLock = new();
        private readonly object _sharedLock = new();
        private readonly object _cloudSaveLock = new();
        private readonly ConcurrentDictionary<string, RateWindow> _rateBuckets = new(StringComparer.OrdinalIgnoreCase);

        private Dictionary<string, TransferRecord> _transfers = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, SharedRecord> _shared = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, AccountCloudSaveRecord> _cloudSaves = new(StringComparer.OrdinalIgnoreCase);
        private bool _transfersLoaded;
        private bool _sharedLoaded;
        private bool _cloudSavesLoaded;

        public OssConfig Config { get; }
        public AliyunOssClient OssClient { get; }

        public OssEndpointContext(string stateDir, OssConfig config)
        {
            Config = config;
            OssClient = new AliyunOssClient(config);
            _transfersPath = Path.Combine(stateDir, TransfersFileName);
            _sharedIndexPath = Path.Combine(stateDir, SharedIndexFileName);
            _cloudSavesPath = Path.Combine(stateDir, CloudSavesFileName);
        }

        public void ResetInMemoryState()
        {
            _rateBuckets.Clear();
            lock (_transferLock)
            {
                _transfers.Clear();
                _transfersLoaded = false;
            }
            lock (_sharedLock)
            {
                _shared.Clear();
                _sharedLoaded = false;
            }
            lock (_cloudSaveLock)
            {
                _cloudSaves.Clear();
                _cloudSavesLoaded = false;
            }
        }

        public bool TryConsumeRateLimit(string bucketKey, int maxPerMinute)
        {
            long now = Environment.TickCount64;
            if (_rateBuckets.Count > 4096)
                PruneStaleBuckets(now);

            var bucket = _rateBuckets.GetOrAdd(bucketKey, _ => new RateWindow());
            lock (bucket.Sync)
            {
                Volatile.Write(ref bucket.LastSeenTick, now);
                while (bucket.MinuteTicks.Count > 0 && now - bucket.MinuteTicks.Peek() >= 60_000L)
                    bucket.MinuteTicks.Dequeue();

                if (bucket.MinuteTicks.Count >= maxPerMinute)
                    return false;

                bucket.MinuteTicks.Enqueue(now);
                return true;
            }
        }

        public TransferRecord CreateTransferRecord(
            string objectKey,
            long sizeBytes,
            string sha256Hex,
            string fileName,
            string sourcePlatform,
            DateTimeOffset nowUtc,
            DateTimeOffset expiresAtUtc)
        {
            lock (_transferLock)
            {
                EnsureTransfersLoadedLocked();
                PruneExpiredTransfersLocked(nowUtc);

                string code = string.Empty;
                for (int attempt = 0; attempt < 32; attempt++)
                {
                    string candidate = GenerateUnambiguousCode(6);
                    if (!_transfers.ContainsKey(candidate))
                    {
                        code = candidate;
                        break;
                    }
                }
                if (string.IsNullOrEmpty(code))
                    code = GenerateUnambiguousCode(6);

                var record = new TransferRecord
                {
                    TransferCode = code,
                    ObjectKey = objectKey,
                    SizeBytes = sizeBytes,
                    Sha256Hex = sha256Hex,
                    FileName = fileName,
                    SourcePlatform = sourcePlatform,
                    Ready = false,
                    CreatedAtUtc = nowUtc,
                    ExpiresAtUtc = expiresAtUtc,
                };
                _transfers[code] = record;
                PersistJsonAtomic(_transfersPath, _transfers.Values.ToList());
                return CloneTransfer(record);
            }
        }

        public TransferRecord? MarkTransferReady(string code, DateTimeOffset nowUtc)
        {
            lock (_transferLock)
            {
                EnsureTransfersLoadedLocked();
                bool pruned = PruneExpiredTransfersLocked(nowUtc);
                if (!_transfers.TryGetValue(code, out var record))
                {
                    if (pruned)
                        PersistJsonAtomic(_transfersPath, _transfers.Values.ToList());
                    return null;
                }

                record.Ready = true;
                record.CompletedAtUtc ??= nowUtc;
                PersistJsonAtomic(_transfersPath, _transfers.Values.ToList());
                return CloneTransfer(record);
            }
        }

        public TransferRecord? FindValidTransfer(string code, DateTimeOffset nowUtc)
        {
            lock (_transferLock)
            {
                EnsureTransfersLoadedLocked();
                bool pruned = PruneExpiredTransfersLocked(nowUtc);
                if (pruned)
                    PersistJsonAtomic(_transfersPath, _transfers.Values.ToList());

                return _transfers.TryGetValue(code, out var record)
                    ? CloneTransfer(record)
                    : null;
            }
        }

        public SharedRecord CreateSharedDraft(
            string kind,
            string title,
            string description,
            string author,
            long sizeBytes,
            string sha256Hex,
            string objectKey,
            string publicUrl,
            DateTimeOffset nowUtc)
        {
            lock (_sharedLock)
            {
                EnsureSharedLoadedLocked();
                PruneSharedLocked(nowUtc);

                string shortCode = string.Empty;
                for (int attempt = 0; attempt < 32; attempt++)
                {
                    string candidate = "SH-" + GenerateUnambiguousCode(6);
                    if (!_shared.ContainsKey(candidate))
                    {
                        shortCode = candidate;
                        break;
                    }
                }
                if (string.IsNullOrEmpty(shortCode))
                    shortCode = "SH-" + GenerateUnambiguousCode(6);

                var record = new SharedRecord
                {
                    ShortCode = shortCode,
                    Kind = kind,
                    Title = title,
                    Description = description,
                    Author = author,
                    SizeBytes = sizeBytes,
                    Sha256Hex = sha256Hex,
                    ObjectKey = objectKey,
                    PublicUrl = publicUrl,
                    Published = false,
                    CreatedAtUtc = nowUtc,
                };
                _shared[shortCode] = record;
                PersistJsonAtomic(_sharedIndexPath, _shared.Values.ToList());
                return CloneShared(record);
            }
        }

        public SharedRecord? PublishSharedItem(string shortCode, DateTimeOffset nowUtc)
        {
            lock (_sharedLock)
            {
                EnsureSharedLoadedLocked();
                if (!_shared.TryGetValue(shortCode, out var record))
                    return null;

                record.Published = true;
                record.PublishedAtUtc ??= nowUtc;
                PruneSharedLocked(nowUtc);
                PersistJsonAtomic(_sharedIndexPath, _shared.Values.ToList());
                return CloneShared(record);
            }
        }

        public List<SharedRecord> ListPublishedShared(string? kindFilter, int limit)
        {
            lock (_sharedLock)
            {
                EnsureSharedLoadedLocked();
                IEnumerable<SharedRecord> query = _shared.Values.Where(r => r.Published);
                if (!string.IsNullOrEmpty(kindFilter))
                    query = query.Where(r => string.Equals(r.Kind, kindFilter, StringComparison.Ordinal));

                return query
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .ThenByDescending(r => r.PublishedAtUtc ?? r.CreatedAtUtc)
                    .Take(limit)
                    .Select(CloneShared)
                    .ToList();
            }
        }

        public SharedRecord? FindPublishedShared(string shortCode)
        {
            lock (_sharedLock)
            {
                EnsureSharedLoadedLocked();
                if (!_shared.TryGetValue(shortCode, out var record) || !record.Published)
                    return null;
                return CloneShared(record);
            }
        }

        public (CloudSaveSlotDto? Latest, CloudSaveSlotDto? Previous) GetCloudSaveStatus(string accountIdD, DateTimeOffset nowUtc)
        {
            lock (_cloudSaveLock)
            {
                EnsureCloudSavesLoadedLocked();
                if (PruneExpiredPendingUploadsLocked(nowUtc.UtcDateTime))
                    PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);

                if (!_cloudSaves.TryGetValue(accountIdD, out var record))
                    return (null, null);

                return (
                    record.Latest != null ? CloneCloudSaveSlot(record.Latest) : null,
                    record.Previous != null ? CloneCloudSaveSlot(record.Previous) : null);
            }
        }

        public CloudSaveSlotDto? GetCloudSaveSlot(string accountIdD, string slot, DateTimeOffset nowUtc)
        {
            lock (_cloudSaveLock)
            {
                EnsureCloudSavesLoadedLocked();
                if (PruneExpiredPendingUploadsLocked(nowUtc.UtcDateTime))
                    PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);

                if (!_cloudSaves.TryGetValue(accountIdD, out var record))
                    return null;

                CloudSaveSlotDto? target = string.Equals(slot, "previous", StringComparison.Ordinal)
                    ? record.Previous
                    : record.Latest;
                return target != null ? CloneCloudSaveSlot(target) : null;
            }
        }

        public CloudSaveInitResult TryInitCloudSaveUpload(
            string accountIdD,
            long sizeBytes,
            string sha256Hex,
            int? expectedBaseRevision,
            bool forceOverwrite,
            string deviceLabel,
            string sourcePlatform,
            CloudSaveSummaryDto summary,
            DateTimeOffset nowUtc)
        {
            lock (_cloudSaveLock)
            {
                EnsureCloudSavesLoadedLocked();
                bool pruned = PruneExpiredPendingUploadsLocked(nowUtc.UtcDateTime);

                if (!_cloudSaves.TryGetValue(accountIdD, out var record))
                {
                    record = new AccountCloudSaveRecord { AccountId = accountIdD };
                    _cloudSaves[accountIdD] = record;
                }

                // 乐观并发防覆盖校验
                if (!forceOverwrite
                    && expectedBaseRevision.HasValue
                    && record.Latest != null
                    && record.Latest.Revision > expectedBaseRevision.Value)
                {
                    if (pruned)
                        PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);

                    return new CloudSaveInitResult
                    {
                        IsConflict = true,
                        ConflictLatest = CloneCloudSaveSlot(record.Latest),
                    };
                }

                int nextRevision = (record.Latest?.Revision ?? 0) + 1;
                string guid8 = Guid.NewGuid().ToString("N")[..8];
                string objectKey = $"private/cloud-saves/{accountIdD}/rev_{nextRevision}_{guid8}.enc";

                string uploadToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                DateTime createdAtUtc = nowUtc.UtcDateTime;
                var pending = new CloudSavePendingUploadRecord
                {
                    UploadToken = uploadToken,
                    AccountId = accountIdD,
                    NextRevision = nextRevision,
                    ExpectedBaseRevision = expectedBaseRevision,
                    ForceOverwrite = forceOverwrite,
                    ObjectKey = objectKey,
                    SizeBytes = sizeBytes,
                    Sha256Hex = sha256Hex,
                    DeviceLabel = deviceLabel,
                    SourcePlatform = sourcePlatform,
                    Summary = CloneCloudSaveSummary(summary),
                    CreatedAtUtc = createdAtUtc,
                    ExpiresAtUtc = createdAtUtc.Add(CloudSavePendingUploadTtl),
                };

                record.PendingUploads.Add(pending);
                if (record.PendingUploads.Count > MaxPendingUploadsPerAccount)
                {
                    int removeCount = record.PendingUploads.Count - MaxPendingUploadsPerAccount;
                    record.PendingUploads.RemoveRange(0, removeCount);
                }

                PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);
                return new CloudSaveInitResult
                {
                    IsConflict = false,
                    Pending = ClonePendingUpload(pending),
                };
            }
        }

        public CloudSaveCommitResult TryCommitCloudSaveUpload(string accountIdD, string uploadToken, DateTimeOffset nowUtc)
        {
            lock (_cloudSaveLock)
            {
                EnsureCloudSavesLoadedLocked();
                DateTime nowDateTimeUtc = nowUtc.UtcDateTime;
                bool pruned = PruneExpiredPendingUploadsLocked(nowDateTimeUtc);

                if (!_cloudSaves.TryGetValue(accountIdD, out var record))
                {
                    if (pruned)
                        PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);
                    return new CloudSaveCommitResult { Status = CloudSaveCommitStatus.NotFound };
                }

                // 严格限定仅在当前账号的 PendingUploads 中匹配，绝不跨账号提交
                int pendingIdx = record.PendingUploads.FindIndex(p =>
                    string.Equals(p.UploadToken, uploadToken, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.AccountId, accountIdD, StringComparison.OrdinalIgnoreCase));
                if (pendingIdx < 0)
                {
                    if (pruned)
                        PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);
                    return new CloudSaveCommitResult { Status = CloudSaveCommitStatus.NotFound };
                }

                CloudSavePendingUploadRecord pending = record.PendingUploads[pendingIdx];
                if (pending.ExpiresAtUtc <= nowDateTimeUtc || nowDateTimeUtc - pending.CreatedAtUtc > CloudSavePendingUploadTtl)
                {
                    record.PendingUploads.RemoveAt(pendingIdx);
                    PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);
                    return new CloudSaveCommitResult { Status = CloudSaveCommitStatus.NotFound };
                }

                // 提交期二次乐观锁核验，防双端并发 upload-init 后绕过防覆盖校验
                if (!pending.ForceOverwrite
                    && pending.ExpectedBaseRevision.HasValue
                    && record.Latest != null
                    && record.Latest.Revision > pending.ExpectedBaseRevision.Value)
                {
                    record.PendingUploads.RemoveAt(pendingIdx);
                    PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);
                    return new CloudSaveCommitResult
                    {
                        Status = CloudSaveCommitStatus.Conflict,
                        Latest = CloneCloudSaveSlot(record.Latest),
                        Previous = record.Previous != null ? CloneCloudSaveSlot(record.Previous) : null,
                    };
                }

                int committedRevision = Math.Max(pending.NextRevision, (record.Latest?.Revision ?? 0) + 1);
                var committedSlot = new CloudSaveSlotDto
                {
                    Revision = committedRevision,
                    ObjectKey = pending.ObjectKey,
                    SizeBytes = pending.SizeBytes,
                    Sha256Hex = pending.Sha256Hex,
                    DeviceLabel = pending.DeviceLabel,
                    SourcePlatform = pending.SourcePlatform,
                    SavedAtUtc = nowDateTimeUtc,
                    Summary = CloneCloudSaveSummary(pending.Summary),
                };

                CloudSaveSlotDto? oldLatest = record.Latest != null ? CloneCloudSaveSlot(record.Latest) : null;
                record.Previous = oldLatest;
                record.Latest = CloneCloudSaveSlot(committedSlot);

                // 推进 History，仅保留最近 CloudSaveMaxHistoryCount (3) 个 revision
                record.History.Insert(0, CloneCloudSaveSlot(committedSlot));
                var evictedObjectKeys = new List<string>();
                if (record.History.Count > CloudSaveMaxHistoryCount)
                {
                    var retainedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(record.Latest.ObjectKey))
                        retainedKeys.Add(record.Latest.ObjectKey);
                    if (record.Previous != null && !string.IsNullOrWhiteSpace(record.Previous.ObjectKey))
                        retainedKeys.Add(record.Previous.ObjectKey);
                    for (int i = 0; i < CloudSaveMaxHistoryCount; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(record.History[i].ObjectKey))
                            retainedKeys.Add(record.History[i].ObjectKey);
                    }

                    for (int i = CloudSaveMaxHistoryCount; i < record.History.Count; i++)
                    {
                        string staleKey = record.History[i].ObjectKey;
                        if (!string.IsNullOrWhiteSpace(staleKey) && !retainedKeys.Contains(staleKey))
                            evictedObjectKeys.Add(staleKey);
                    }
                    record.History.RemoveRange(CloudSaveMaxHistoryCount, record.History.Count - CloudSaveMaxHistoryCount);
                }

                record.PendingUploads.RemoveAt(pendingIdx);
                PersistJsonAtomicObject(_cloudSavesPath, _cloudSaves);

                return new CloudSaveCommitResult
                {
                    Status = CloudSaveCommitStatus.Committed,
                    Latest = CloneCloudSaveSlot(record.Latest),
                    Previous = record.Previous != null ? CloneCloudSaveSlot(record.Previous) : null,
                    EvictedObjectKeys = evictedObjectKeys,
                };
            }
        }

        private void EnsureTransfersLoadedLocked()
        {
            if (_transfersLoaded) return;
            _transfersLoaded = true;
            _transfers = new Dictionary<string, TransferRecord>(StringComparer.OrdinalIgnoreCase);
            var list = TryReadJsonList<TransferRecord>(_transfersPath);
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.TransferCode))
                    _transfers[item.TransferCode] = item;
            }
        }

        private void EnsureSharedLoadedLocked()
        {
            if (_sharedLoaded) return;
            _sharedLoaded = true;
            _shared = new Dictionary<string, SharedRecord>(StringComparer.OrdinalIgnoreCase);
            var list = TryReadJsonList<SharedRecord>(_sharedIndexPath);
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.ShortCode))
                    _shared[item.ShortCode] = item;
            }
        }

        private void EnsureCloudSavesLoadedLocked()
        {
            if (_cloudSavesLoaded) return;
            _cloudSavesLoaded = true;
            _cloudSaves = new Dictionary<string, AccountCloudSaveRecord>(StringComparer.OrdinalIgnoreCase);
            var loaded = TryReadJsonObject<Dictionary<string, AccountCloudSaveRecord>>(_cloudSavesPath);
            if (loaded == null)
                return;

            foreach (var kv in loaded)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null)
                    continue;

                AccountCloudSaveRecord rec = kv.Value;
                rec.AccountId = string.IsNullOrWhiteSpace(rec.AccountId) ? kv.Key.Trim() : rec.AccountId.Trim();
                rec.History = rec.History?.Where(h => h != null).ToList() ?? new List<CloudSaveSlotDto>();
                rec.PendingUploads = rec.PendingUploads?.Where(p => p != null).ToList() ?? new List<CloudSavePendingUploadRecord>();
                if (rec.Latest != null)
                    NormalizeSlotUtcInPlace(rec.Latest);
                if (rec.Previous != null)
                    NormalizeSlotUtcInPlace(rec.Previous);
                foreach (var h in rec.History)
                {
                    NormalizeSlotUtcInPlace(h);
                }
                foreach (var p in rec.PendingUploads)
                {
                    p.CreatedAtUtc = NormalizeDateTimeUtc(p.CreatedAtUtc);
                    p.ExpiresAtUtc = NormalizeDateTimeUtc(p.ExpiresAtUtc);
                    p.Summary ??= new CloudSaveSummaryDto();
                }
                _cloudSaves[kv.Key.Trim()] = rec;
            }
        }

        private bool PruneExpiredPendingUploadsLocked(DateTime nowUtc)
        {
            bool changed = false;
            foreach (var rec in _cloudSaves.Values)
            {
                if (rec.PendingUploads == null || rec.PendingUploads.Count == 0)
                    continue;
                int removed = rec.PendingUploads.RemoveAll(p =>
                    p == null
                    || p.ExpiresAtUtc <= nowUtc
                    || nowUtc - p.CreatedAtUtc > CloudSavePendingUploadTtl);
                if (removed > 0)
                    changed = true;
            }
            return changed;
        }

        private bool PruneExpiredTransfersLocked(DateTimeOffset nowUtc)
        {
            List<string>? toRemove = null;
            foreach (var kv in _transfers)
            {
                if (kv.Value.ExpiresAtUtc <= nowUtc || nowUtc - kv.Value.CreatedAtUtc > TransferRecordTtl)
                {
                    toRemove ??= new List<string>();
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove == null)
                return false;
            foreach (string key in toRemove)
                _transfers.Remove(key);
            return true;
        }

        private void PruneSharedLocked(DateTimeOffset nowUtc)
        {
            // 1. 清理超过 24 小时仍未发布的草稿
            var staleDrafts = _shared.Values
                .Where(r => !r.Published && nowUtc - r.CreatedAtUtc > SharedDraftTtl)
                .Select(r => r.ShortCode)
                .ToList();
            foreach (string key in staleDrafts)
                _shared.Remove(key);

            // 2. 已发布记录按创建时间倒序保留最新 MaxRetainedSharedItems (500) 条
            var publishedOrdered = _shared.Values
                .Where(r => r.Published)
                .OrderByDescending(r => r.CreatedAtUtc)
                .ThenByDescending(r => r.PublishedAtUtc ?? r.CreatedAtUtc)
                .ToList();
            if (publishedOrdered.Count > MaxRetainedSharedItems)
            {
                for (int i = MaxRetainedSharedItems; i < publishedOrdered.Count; i++)
                    _shared.Remove(publishedOrdered[i].ShortCode);
            }
        }

        private void PruneStaleBuckets(long nowTick)
        {
            const long StaleMs = 10L * 60 * 1000;
            foreach (var kv in _rateBuckets)
            {
                if (nowTick - Volatile.Read(ref kv.Value.LastSeenTick) > StaleMs)
                    _rateBuckets.TryRemove(kv.Key, out _);
            }
        }

        private static List<T> TryReadJsonList<T>(string path)
        {
            if (!File.Exists(path))
                return new List<T>();
            try
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length == 0)
                    return new List<T>();
                return JsonSerializer.Deserialize<List<T>>(data, StoreJsonOpts) ?? new List<T>();
            }
            catch
            {
                return new List<T>();
            }
        }

        private static T? TryReadJsonObject<T>(string path) where T : class
        {
            if (!File.Exists(path))
                return null;
            try
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length == 0)
                    return null;
                return JsonSerializer.Deserialize<T>(data, StoreJsonOpts);
            }
            catch
            {
                return null;
            }
        }

        private static void PersistJsonAtomic<T>(string targetPath, List<T> items)
            => PersistJsonAtomicObject(targetPath, items);

        private static void PersistJsonAtomicObject<T>(string targetPath, T payload)
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, StoreJsonOpts);
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, targetPath, overwrite: true);
        }

        private static DateTime NormalizeDateTimeUtc(DateTime dt) => dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
        };

        private static void NormalizeSlotUtcInPlace(CloudSaveSlotDto slot)
        {
            slot.SavedAtUtc = NormalizeDateTimeUtc(slot.SavedAtUtc);
            slot.Summary ??= new CloudSaveSummaryDto();
        }

        private static CloudSaveSummaryDto CloneCloudSaveSummary(CloudSaveSummaryDto? s) => new()
        {
            RunsCompleted = s?.RunsCompleted ?? 0,
            Victories = s?.Victories ?? 0,
            RankLabel = s?.RankLabel ?? string.Empty,
            ActiveRunSummary = s?.ActiveRunSummary ?? string.Empty,
        };

        private static CloudSaveSlotDto CloneCloudSaveSlot(CloudSaveSlotDto s) => new()
        {
            Revision = s.Revision,
            ObjectKey = s.ObjectKey,
            SizeBytes = s.SizeBytes,
            Sha256Hex = s.Sha256Hex,
            DeviceLabel = s.DeviceLabel,
            SourcePlatform = s.SourcePlatform,
            SavedAtUtc = NormalizeDateTimeUtc(s.SavedAtUtc),
            Summary = CloneCloudSaveSummary(s.Summary),
        };

        private static CloudSavePendingUploadRecord ClonePendingUpload(CloudSavePendingUploadRecord p) => new()
        {
            UploadToken = p.UploadToken,
            AccountId = p.AccountId,
            NextRevision = p.NextRevision,
            ExpectedBaseRevision = p.ExpectedBaseRevision,
            ForceOverwrite = p.ForceOverwrite,
            ObjectKey = p.ObjectKey,
            SizeBytes = p.SizeBytes,
            Sha256Hex = p.Sha256Hex,
            DeviceLabel = p.DeviceLabel,
            SourcePlatform = p.SourcePlatform,
            Summary = CloneCloudSaveSummary(p.Summary),
            CreatedAtUtc = NormalizeDateTimeUtc(p.CreatedAtUtc),
            ExpiresAtUtc = NormalizeDateTimeUtc(p.ExpiresAtUtc),
        };

        private static TransferRecord CloneTransfer(TransferRecord r) => new()
        {
            TransferCode = r.TransferCode,
            ObjectKey = r.ObjectKey,
            SizeBytes = r.SizeBytes,
            Sha256Hex = r.Sha256Hex,
            FileName = r.FileName,
            SourcePlatform = r.SourcePlatform,
            Ready = r.Ready,
            CreatedAtUtc = r.CreatedAtUtc,
            ExpiresAtUtc = r.ExpiresAtUtc,
            CompletedAtUtc = r.CompletedAtUtc,
        };

        private static SharedRecord CloneShared(SharedRecord r) => new()
        {
            ShortCode = r.ShortCode,
            Kind = r.Kind,
            Title = r.Title,
            Description = r.Description,
            Author = r.Author,
            SizeBytes = r.SizeBytes,
            Sha256Hex = r.Sha256Hex,
            ObjectKey = r.ObjectKey,
            PublicUrl = r.PublicUrl,
            Published = r.Published,
            CreatedAtUtc = r.CreatedAtUtc,
            PublishedAtUtc = r.PublishedAtUtc,
        };
    }
}
