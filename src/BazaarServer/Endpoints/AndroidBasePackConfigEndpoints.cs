#nullable enable
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace BazaarServer.Endpoints;

/// <summary>
/// 安卓轻量化框架 APK 的动态底包下载指引只读配置端点：
/// - GET /api/android/base-pack-config.json ：从运行目录 data/android_base_pack_config.json 读取外置配置，
///   仅透出白名单安全字段并校验链接必须为 https://；文件缺失返回 404，文件损坏或 JSON 非法安全记录警告并返回 503。
/// </summary>
public static class AndroidBasePackConfigEndpoints
{
    public const string RoutePath = "/api/android/base-pack-config.json";
    public const string ConfigFileName = "android_base_pack_config.json";
    public const int MaxConfigFileBytes = 64 * 1024;
    public const string SuccessCacheControl = "public, max-age=300";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonDocumentOptions ParseOpts = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    private static readonly string[] OrderedWhitelistFields =
    [
        "requiredPackVersion",
        "baseGameLabel",
        "expectedFileName",
        "expectedSizeBytes",
        "quarkUrl",
        "quarkCode",
        "mirrorUrl",
        "qqGroup",
        "notice",
        "updatedAt",
    ];

    private static readonly HashSet<string> HttpsUrlFields = new(StringComparer.Ordinal)
    {
        "quarkUrl",
        "mirrorUrl",
    };

    private const string ExpectedSizeBytesField = "expectedSizeBytes";

    private enum LoadStatus
    {
        Ok,
        NotFound,
        Invalid,
    }

    private readonly record struct LoadResult(LoadStatus Status, byte[]? PayloadBytes)
    {
        public static LoadResult Ok(byte[] payloadBytes) => new(LoadStatus.Ok, payloadBytes);
        public static LoadResult NotFound() => new(LoadStatus.NotFound, null);
        public static LoadResult Invalid() => new(LoadStatus.Invalid, null);
    }

    public static void Map(WebApplication app, string dataRoot) => Map(app, dataRoot, configPathOverride: null);

    public static void Map(WebApplication app, string dataRoot, string? configPathOverride)
    {
        ArgumentNullException.ThrowIfNull(app);

        ILogger? logger = app.Services.GetService<ILoggerFactory>()
            ?.CreateLogger(nameof(AndroidBasePackConfigEndpoints));
        string configPath = ResolveConfigFilePath(dataRoot, configPathOverride);

        app.MapGet(RoutePath, (HttpContext ctx) =>
        {
            var result = LoadAndSanitizeConfig(configPath, logger);
            switch (result.Status)
            {
                case LoadStatus.NotFound:
                    ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
                    return Results.Json(
                        new { ok = false, error = "未配置安卓底包下载指引" },
                        JsonOpts,
                        contentType: "application/json; charset=utf-8",
                        statusCode: StatusCodes.Status404NotFound);

                case LoadStatus.Invalid:
                    ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
                    return Results.Json(
                        new { ok = false, error = "安卓底包下载指引配置暂不可用" },
                        JsonOpts,
                        contentType: "application/json; charset=utf-8",
                        statusCode: StatusCodes.Status503ServiceUnavailable);

                default:
                    ctx.Response.Headers[HeaderNames.CacheControl] = SuccessCacheControl;
                    return Results.Bytes(result.PayloadBytes!, "application/json; charset=utf-8");
            }
        });
    }

    /// <summary>
    /// 拦截一切可经静态文件中间件落到外置配置文件 <c>android_base_pack_config.json</c> 的直接访问，
    /// 统一返回 404（<c>Cache-Control: no-store</c>），强制客户端走白名单净化端点 <see cref="RoutePath"/>。
    /// 须在 <c>UseStaticFiles</c> 之前注册。
    /// </summary>
    public static void UseBlockDirectStaticConfigAccess(IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.Use(async (ctx, next) =>
        {
            string? rawTarget = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (IsBlockedStaticConfigPath(ctx.Request.Path.Value)
                || IsBlockedStaticConfigPath(rawTarget))
            {
                ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next();
        });
    }

    /// <summary>
    /// 判断请求路径（或原始请求目标）经斜杠规范化、百分号解码与路径段拆分后，
    /// 是否会命中受保护的外置配置文件名 <see cref="ConfigFileName"/>。
    /// 覆盖大小写变体、多斜杠（<c>//</c>、<c>///</c>）、反斜杠（<c>\</c> / <c>%5c</c>）、
    /// 百分号编码（<c>%61</c> / <c>%2f</c>）、点段（<c>/./</c>）、尾斜杠、
    /// Windows 尾随点号/空格与任意子路径同名访问，且不误伤 <see cref="RoutePath"/> 与普通静态文件。
    /// </summary>
    public static bool IsBlockedStaticConfigPath(string? requestPath)
    {
        if (string.IsNullOrWhiteSpace(requestPath))
            return false;

        string pathOnly = StripQueryAndFragment(requestPath);
        if (string.IsNullOrEmpty(pathOnly))
            return false;

        if (MatchesBlockedConfigSegment(pathOnly))
            return true;

        // 兼容直接传入或保留百分号编码的路径（最多解码 3 层，防双编码与非法 % 序列异常）
        string current = pathOnly;
        for (int pass = 0; pass < 3 && current.Contains('%', StringComparison.Ordinal); pass++)
        {
            string decoded = SafePercentDecode(current);
            if (string.Equals(decoded, current, StringComparison.Ordinal))
                break;

            current = decoded;
            if (MatchesBlockedConfigSegment(current))
                return true;
        }

        return false;
    }

    private static string StripQueryAndFragment(string path)
    {
        int idx = path.IndexOfAny(['?', '#']);
        return idx >= 0 ? path[..idx] : path;
    }

    private static string SafePercentDecode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static bool MatchesBlockedConfigSegment(string path)
    {
        // 反斜杠统一转为正斜杠，RemoveEmptyEntries 自动折叠连续斜杠并去除首尾斜杠
        string normalized = path.Replace('\\', '/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (segment == "." || segment == "..")
                continue;

            if (IsBlockedConfigFileName(segment))
                return true;
        }

        return false;
    }

    private static bool IsBlockedConfigFileName(string segment)
    {
        if (string.Equals(segment, ConfigFileName, StringComparison.OrdinalIgnoreCase))
            return true;

        // 防御 Windows/NTFS 尾随点号、尾随空白、NUL 或备用数据流（如 android_base_pack_config.json. / %20 / ::$DATA）
        int colonIdx = segment.IndexOf(':');
        ReadOnlySpan<char> candidate = colonIdx >= 0 ? segment.AsSpan(0, colonIdx) : segment.AsSpan();
        candidate = candidate.TrimEnd(". \t\0");
        return candidate.Equals(ConfigFileName.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析外置配置文件路径：默认优先读取运行数据目录下的 <c>android_base_pack_config.json</c>。
    /// </summary>
    public static string ResolveConfigFilePath(string dataRoot, string? configPathOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(configPathOverride))
            return Path.GetFullPath(configPathOverride);

        string effectiveDataRoot = string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(AppContext.BaseDirectory, "data")
            : dataRoot;

        return Path.GetFullPath(Path.Combine(effectiveDataRoot, ConfigFileName));
    }

    /// <summary>
    /// 严格校验外链必须为合法 <c>https://</c> 绝对地址（拒绝 http/javascript/file/ftp、控制字符、反斜杠与凭据欺骗 URL）。
    /// </summary>
    public static bool TryValidateHttpsUrl(string? rawUrl, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        string trimmed = rawUrl.Trim();
        if (trimmed.Length > 2048 || trimmed.Contains('\\', StringComparison.Ordinal))
            return false;

        for (int i = 0; i < trimmed.Length; i++)
        {
            if (char.IsControl(trimmed[i]))
                return false;
        }

        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        // 统一将 scheme 规范化为小写 https://，避免客户端大小写敏感前缀校验误拒
        normalizedUrl = "https://" + trimmed["https://".Length..];
        return true;
    }

    private static LoadResult LoadAndSanitizeConfig(string configPath, ILogger? logger)
    {
        if (!File.Exists(configPath))
            return LoadResult.NotFound();

        byte[] rawBytes;
        try
        {
            using var fs = new FileStream(
                configPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (fs.CanSeek && fs.Length > MaxConfigFileBytes)
            {
                logger?.LogWarning(
                    "[AndroidBasePackConfig] 配置文件体积超限（{Bytes} > {MaxBytes} 字节），已返回 503。",
                    fs.Length,
                    MaxConfigFileBytes);
                return LoadResult.Invalid();
            }

            int initialCapacity = fs.CanSeek && fs.Length > 0 ? (int)fs.Length : 1024;
            using var ms = new MemoryStream(initialCapacity);
            byte[] buffer = new byte[4096];
            int totalRead = 0;
            while (true)
            {
                int read = fs.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;

                totalRead += read;
                if (totalRead > MaxConfigFileBytes)
                {
                    logger?.LogWarning(
                        "[AndroidBasePackConfig] 配置文件读取体积超限（>{MaxBytes} 字节），已返回 503。",
                        MaxConfigFileBytes);
                    return LoadResult.Invalid();
                }

                ms.Write(buffer, 0, read);
            }

            rawBytes = ms.ToArray();
        }
        catch (FileNotFoundException)
        {
            return LoadResult.NotFound();
        }
        catch (DirectoryNotFoundException)
        {
            return LoadResult.NotFound();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[AndroidBasePackConfig] 读取配置文件失败，已返回 503。");
            return LoadResult.Invalid();
        }

        return ParseAndSanitizeBytes(rawBytes, logger);
    }

    private static LoadResult ParseAndSanitizeBytes(byte[] rawBytes, ILogger? logger)
    {
        ReadOnlyMemory<byte> payloadMemory = rawBytes;
        if (payloadMemory.Length >= 3 &&
            payloadMemory.Span[0] == 0xEF &&
            payloadMemory.Span[1] == 0xBB &&
            payloadMemory.Span[2] == 0xBF)
        {
            payloadMemory = payloadMemory[3..];
        }

        if (payloadMemory.IsEmpty)
        {
            logger?.LogWarning("[AndroidBasePackConfig] 配置文件内容为空，已返回 503。");
            return LoadResult.Invalid();
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadMemory, ParseOpts);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                logger?.LogWarning(
                    "[AndroidBasePackConfig] 配置文件顶层不是 JSON 对象（实际类型：{ValueKind}），已返回 503。",
                    root.ValueKind);
                return LoadResult.Invalid();
            }

            // 精确匹配优先，同时兼容大小写不敏感查找，输出统一使用规范 camelCase 字段名
            var exactProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var ignoreCaseProps = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in root.EnumerateObject())
            {
                exactProps[prop.Name] = prop.Value;
                ignoreCaseProps.TryAdd(prop.Name, prop.Value);
            }

            var sanitized = new Dictionary<string, object>(OrderedWhitelistFields.Length, StringComparer.Ordinal);
            foreach (string field in OrderedWhitelistFields)
            {
                if (!exactProps.TryGetValue(field, out var el) &&
                    !ignoreCaseProps.TryGetValue(field, out el))
                {
                    continue;
                }

                if (el.ValueKind == JsonValueKind.Null)
                    continue;

                if (string.Equals(field, ExpectedSizeBytesField, StringComparison.Ordinal))
                {
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long sizeBytes) && sizeBytes >= 0)
                    {
                        sanitized[field] = sizeBytes;
                    }
                    else
                    {
                        logger?.LogWarning(
                            "[AndroidBasePackConfig] 字段 {Field} 不是合法非负整数，已自动剔除。",
                            field);
                    }
                    continue;
                }

                if (HttpsUrlFields.Contains(field))
                {
                    if (el.ValueKind != JsonValueKind.String)
                    {
                        logger?.LogWarning(
                            "[AndroidBasePackConfig] 字段 {Field} 类型非法（{ValueKind}），已自动剔除。",
                            field,
                            el.ValueKind);
                        continue;
                    }

                    string? rawUrl = el.GetString();
                    if (string.IsNullOrWhiteSpace(rawUrl))
                        continue;

                    if (TryValidateHttpsUrl(rawUrl, out string normalizedUrl))
                    {
                        sanitized[field] = normalizedUrl;
                    }
                    else
                    {
                        logger?.LogWarning(
                            "[AndroidBasePackConfig] 字段 {Field} 非合法 https:// 链接，已自动剔除。",
                            field);
                    }
                    continue;
                }

                if (el.ValueKind == JsonValueKind.String)
                {
                    string? rawStr = el.GetString();
                    if (!string.IsNullOrWhiteSpace(rawStr))
                    {
                        sanitized[field] = rawStr.Trim();
                    }
                }
                else
                {
                    logger?.LogWarning(
                        "[AndroidBasePackConfig] 字段 {Field} 类型非法（{ValueKind}），已自动剔除。",
                        field,
                        el.ValueKind);
                }
            }

            byte[] outputBytes = JsonSerializer.SerializeToUtf8Bytes(sanitized, JsonOpts);
            return LoadResult.Ok(outputBytes);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "[AndroidBasePackConfig] 配置文件 JSON 解析失败，已返回 503。");
            return LoadResult.Invalid();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[AndroidBasePackConfig] 处理配置文件时发生异常，已返回 503。");
            return LoadResult.Invalid();
        }
    }
}
