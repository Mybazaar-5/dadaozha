#nullable enable
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BazaarServer.Services;

/// <summary>
/// 阿里云 OSS 分发与存储外置配置（严格零硬编码，仅从环境变量或本地忽略文件注入）。
/// - 环境变量优先级高于本地 <c>oss.local.json</c>；
/// - 仅配置 <c>publicBaseUrl</c> 时即可开启只读分发；
/// - 写操作（快传 / 分享上传预签名）必须完整配置 <c>bucket + endpoint + accessKeyId + accessKeySecret</c>。
/// </summary>
public sealed record OssConfig
{
    public const string LocalConfigFileName = "oss.local.json";
    public const long MinTransferMaxBytes = 1L * 1024 * 1024;
    public const long DefaultTransferMaxBytes = 64L * 1024 * 1024;
    public const long MaxTransferMaxBytes = 512L * 1024 * 1024;

    public const string EnvBucket = "BAZAAR_OSS_BUCKET";
    public const string EnvEndpoint = "BAZAAR_OSS_ENDPOINT";
    public const string EnvAccessKeyId = "BAZAAR_OSS_ACCESS_KEY_ID";
    public const string EnvAccessKeySecret = "BAZAAR_OSS_ACCESS_KEY_SECRET";
    public const string EnvPublicBaseUrl = "BAZAAR_OSS_PUBLIC_BASE_URL";
    public const string EnvManifestPublicKeyB64 = "BAZAAR_OSS_MANIFEST_PUBLIC_KEY_B64";
    public const string EnvTransferMaxBytes = "BAZAAR_OSS_TRANSFER_MAX_BYTES";
    public const string EnvFallbackReleaseUrl = "BAZAAR_OSS_FALLBACK_RELEASE_URL";

    public string Bucket { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string AccessKeyId { get; init; } = string.Empty;
    public string AccessKeySecret { get; init; } = string.Empty;
    public string PublicBaseUrl { get; init; } = string.Empty;
    public string ManifestPublicKeyB64 { get; init; } = string.Empty;
    public long TransferMaxBytes { get; init; } = DefaultTransferMaxBytes;
    public string FallbackReleaseUrl { get; init; } = string.Empty;

    /// <summary>是否已完整配置阿里云 OSS 写凭证（用于签发预签名 URL）。</summary>
    public bool HasWriteCredentials =>
        !string.IsNullOrWhiteSpace(Bucket)
        && !string.IsNullOrWhiteSpace(Endpoint)
        && !string.IsNullOrWhiteSpace(AccessKeyId)
        && !string.IsNullOrWhiteSpace(AccessKeySecret);

    /// <summary>公开只读下载分发是否已启用（仅需 <see cref="PublicBaseUrl"/> 有效即可独立启用）。</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(PublicBaseUrl);

    /// <summary>跨端加密存档快传是否已启用。</summary>
    public bool TransferEnabled => HasWriteCredentials;

    /// <summary>公开云端分享（蓝图/回放/预设存档/Mod）上传是否已启用。</summary>
    public bool SharedUploadEnabled => HasWriteCredentials;

    /// <summary>稳定渠道最新清单地址。</summary>
    public string ManifestUrl => Enabled
        ? $"{PublicBaseUrl}/public/releases/stable/latest.json"
        : string.Empty;

    /// <summary>稳定渠道最新清单 ECDSA P-256 签名地址。</summary>
    public string SignatureUrl => Enabled
        ? $"{PublicBaseUrl}/public/releases/stable/latest.json.sig"
        : string.Empty;

    /// <summary>构造并规范化一份配置实例。</summary>
    public static OssConfig CreateNormalized(
        string? bucket = null,
        string? endpoint = null,
        string? accessKeyId = null,
        string? accessKeySecret = null,
        string? publicBaseUrl = null,
        string? manifestPublicKeyB64 = null,
        long? transferMaxBytes = null,
        string? fallbackReleaseUrl = null)
    {
        string normBucket = NormalizeSimpleToken(bucket);
        string normEndpoint = NormalizeEndpoint(endpoint);
        string normAk = (accessKeyId ?? string.Empty).Trim();
        string normSk = (accessKeySecret ?? string.Empty).Trim();
        string normPublicBase = NormalizePublicBaseUrl(publicBaseUrl, normBucket, normEndpoint);
        string normPubKey = NormalizeBase64Text(manifestPublicKeyB64);
        long normMaxBytes = ClampTransferMaxBytes(transferMaxBytes);
        string normFallback = NormalizeHttpUrl(fallbackReleaseUrl);

        return new OssConfig
        {
            Bucket = normBucket,
            Endpoint = normEndpoint,
            AccessKeyId = normAk,
            AccessKeySecret = normSk,
            PublicBaseUrl = normPublicBase,
            ManifestPublicKeyB64 = normPubKey,
            TransferMaxBytes = normMaxBytes,
            FallbackReleaseUrl = normFallback,
        };
    }

    /// <summary>
    /// 加载外置 OSS 配置：环境变量优先级高于本地 <c>oss.local.json</c>
    /// （依次查找 <paramref name="configFilePathOverride"/>、<c>{stateDir}/oss.local.json</c>、<c>{AppContext.BaseDirectory}/oss.local.json</c>）。
    /// </summary>
    public static OssConfig Load(
        string? stateDir = null,
        string? configFilePathOverride = null,
        Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;

        string? bucket = null;
        string? endpoint = null;
        string? accessKeyId = null;
        string? accessKeySecret = null;
        string? publicBaseUrl = null;
        string? manifestPublicKeyB64 = null;
        long? transferMaxBytes = null;
        string? fallbackReleaseUrl = null;

        string? jsonPath = ResolveLocalConfigPath(stateDir, configFilePathOverride);
        if (!string.IsNullOrEmpty(jsonPath) && File.Exists(jsonPath))
        {
            TryReadLocalConfigFile(
                jsonPath,
                ref bucket,
                ref endpoint,
                ref accessKeyId,
                ref accessKeySecret,
                ref publicBaseUrl,
                ref manifestPublicKeyB64,
                ref transferMaxBytes,
                ref fallbackReleaseUrl);
        }

        // 环境变量优先生效（非空白即覆盖文件配置）
        string? envBucket = ReadEnvNonEmpty(envReader, EnvBucket);
        string? envEndpoint = ReadEnvNonEmpty(envReader, EnvEndpoint);
        string? envAk = ReadEnvNonEmpty(envReader, EnvAccessKeyId);
        string? envSk = ReadEnvNonEmpty(envReader, EnvAccessKeySecret);
        string? envPublicBase = ReadEnvNonEmpty(envReader, EnvPublicBaseUrl);
        string? envPubKey = ReadEnvNonEmpty(envReader, EnvManifestPublicKeyB64);
        string? envMaxBytes = ReadEnvNonEmpty(envReader, EnvTransferMaxBytes);
        string? envFallback = ReadEnvNonEmpty(envReader, EnvFallbackReleaseUrl);

        if (envBucket != null) bucket = envBucket;
        if (envEndpoint != null) endpoint = envEndpoint;
        if (envAk != null) accessKeyId = envAk;
        if (envSk != null) accessKeySecret = envSk;
        if (envPublicBase != null) publicBaseUrl = envPublicBase;
        if (envPubKey != null) manifestPublicKeyB64 = envPubKey;
        if (envMaxBytes != null && long.TryParse(envMaxBytes, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedMax))
            transferMaxBytes = parsedMax;
        if (envFallback != null) fallbackReleaseUrl = envFallback;

        return CreateNormalized(
            bucket: bucket,
            endpoint: endpoint,
            accessKeyId: accessKeyId,
            accessKeySecret: accessKeySecret,
            publicBaseUrl: publicBaseUrl,
            manifestPublicKeyB64: manifestPublicKeyB64,
            transferMaxBytes: transferMaxBytes,
            fallbackReleaseUrl: fallbackReleaseUrl);
    }

    /// <summary>规范化 OSS Endpoint：允许带或不带 https:// / http://，自动提取为纯 host。</summary>
    public static string NormalizeEndpoint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string s = raw.Trim();
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = s["https://".Length..];
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            s = s["http://".Length..];

        int slashIdx = s.IndexOf('/');
        if (slashIdx >= 0)
            s = s[..slashIdx];

        s = s.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(s) || s.Contains('@') || s.Contains('\\'))
            return string.Empty;

        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsControl(s[i]) || char.IsWhiteSpace(s[i]))
                return string.Empty;
        }

        return s.ToLowerInvariant();
    }

    /// <summary>规范化公开基地址：若未指定但已配置 bucket 与 endpoint，则默认推导为 https://{bucket}.{endpoint}。</summary>
    public static string NormalizePublicBaseUrl(string? raw, string normalizedBucket, string normalizedEndpoint)
    {
        string explicitUrl = NormalizeHttpUrl(raw);
        if (!string.IsNullOrEmpty(explicitUrl))
            return explicitUrl.TrimEnd('/');

        if (!string.IsNullOrEmpty(normalizedBucket) && !string.IsNullOrEmpty(normalizedEndpoint))
            return $"https://{normalizedBucket}.{normalizedEndpoint}";

        return string.Empty;
    }

    /// <summary>将快传大小上限钳制在 [1 MB, 512 MB]，缺省或非正值回退 64 MB。</summary>
    public static long ClampTransferMaxBytes(long? value)
    {
        if (!value.HasValue || value.Value <= 0)
            return DefaultTransferMaxBytes;
        return Math.Clamp(value.Value, MinTransferMaxBytes, MaxTransferMaxBytes);
    }

    private static string? ResolveLocalConfigPath(string? stateDir, string? configFilePathOverride)
    {
        if (!string.IsNullOrWhiteSpace(configFilePathOverride))
            return Path.GetFullPath(configFilePathOverride);

        if (!string.IsNullOrWhiteSpace(stateDir))
        {
            string inState = Path.Combine(stateDir, LocalConfigFileName);
            if (File.Exists(inState))
                return inState;
        }

        string inBase = Path.Combine(AppContext.BaseDirectory, LocalConfigFileName);
        if (File.Exists(inBase))
            return inBase;

        return null;
    }

    private static void TryReadLocalConfigFile(
        string path,
        ref string? bucket,
        ref string? endpoint,
        ref string? accessKeyId,
        ref string? accessKeySecret,
        ref string? publicBaseUrl,
        ref string? manifestPublicKeyB64,
        ref long? transferMaxBytes,
        ref string? fallbackReleaseUrl)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            ReadOnlyMemory<byte> mem = bytes;
            if (mem.Length >= 3 && mem.Span[0] == 0xEF && mem.Span[1] == 0xBB && mem.Span[2] == 0xBF)
                mem = mem[3..];
            if (mem.IsEmpty)
                return;

            using var doc = JsonDocument.Parse(mem, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 16,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string name = prop.Name;
                if (string.Equals(name, "bucket", StringComparison.OrdinalIgnoreCase))
                    bucket = ReadJsonString(prop.Value) ?? bucket;
                else if (string.Equals(name, "endpoint", StringComparison.OrdinalIgnoreCase))
                    endpoint = ReadJsonString(prop.Value) ?? endpoint;
                else if (string.Equals(name, "accessKeyId", StringComparison.OrdinalIgnoreCase))
                    accessKeyId = ReadJsonString(prop.Value) ?? accessKeyId;
                else if (string.Equals(name, "accessKeySecret", StringComparison.OrdinalIgnoreCase))
                    accessKeySecret = ReadJsonString(prop.Value) ?? accessKeySecret;
                else if (string.Equals(name, "publicBaseUrl", StringComparison.OrdinalIgnoreCase))
                    publicBaseUrl = ReadJsonString(prop.Value) ?? publicBaseUrl;
                else if (string.Equals(name, "manifestPublicKeyB64", StringComparison.OrdinalIgnoreCase))
                    manifestPublicKeyB64 = ReadJsonString(prop.Value) ?? manifestPublicKeyB64;
                else if (string.Equals(name, "transferMaxBytes", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long num))
                        transferMaxBytes = num;
                    else if (prop.Value.ValueKind == JsonValueKind.String
                             && long.TryParse(prop.Value.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                        transferMaxBytes = parsed;
                }
                else if (string.Equals(name, "fallbackReleaseUrl", StringComparison.OrdinalIgnoreCase))
                    fallbackReleaseUrl = ReadJsonString(prop.Value) ?? fallbackReleaseUrl;
            }
        }
        catch
        {
            // 配置文件缺失或格式损坏时静默降级为未配置，绝不崩溃服务端启动
        }
    }

    private static string? ReadJsonString(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.String)
            return null;
        string? s = el.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static string? ReadEnvNonEmpty(Func<string, string?> envReader, string key)
    {
        string? val = envReader(key);
        return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
    }

    private static string NormalizeSimpleToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string s = raw.Trim();
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsControl(s[i]) || char.IsWhiteSpace(s[i]) || s[i] == '/' || s[i] == '\\')
                return string.Empty;
        }
        return s;
    }

    private static string NormalizeBase64Text(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (!char.IsWhiteSpace(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string NormalizeHttpUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string s = raw.Trim();
        if (s.Length > 2048 || s.Contains('\\'))
            return string.Empty;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsControl(s[i]))
                return string.Empty;
        }

        if (!Uri.TryCreate(s, UriKind.Absolute, out Uri? uri))
            return string.Empty;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            return string.Empty;

        string scheme = uri.Scheme.ToLowerInvariant();
        int sepIdx = s.IndexOf("://", StringComparison.Ordinal);
        return sepIdx > 0 ? scheme + s[sepIdx..] : s;
    }
}

/// <summary>
/// 纯 .NET 标准库阿里云 OSS V1 签名客户端、ECDSA P-256 清单验签器与 <c>BZSAVE1</c> 端到端加密契约实现。
/// 零第三方 SDK 依赖，与 PC Hub、Android 端、Web 端与 Python 发布脚本保持 100% 字节级一致。
/// </summary>
public sealed class AliyunOssClient
{
    public const int MaxObjectKeyLength = 1024;

    private static readonly HttpClient BestEffortDeleteHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    public OssConfig Config { get; }

    public AliyunOssClient(OssConfig config)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// 规范化并严格校验 OSS 对象键：
    /// 去除前导 <c>/</c>，禁止空路径、反斜杠、<c>..</c>、<c>\0</c>、ASCII 控制字符、空段（<c>//</c>）以及 <c>?</c>/<c>#</c>。
    /// </summary>
    public static string NormalizeAndValidateObjectKey(string? objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
            throw new ArgumentException("OSS 对象键不能为空。", nameof(objectKey));

        // 检查原始字符串是否包含 NUL、控制字符或反斜杠
        for (int i = 0; i < objectKey.Length; i++)
        {
            char c = objectKey[i];
            if (c == '\0' || char.IsControl(c))
                throw new ArgumentException("OSS 对象键禁止包含空字节或控制字符。", nameof(objectKey));
            if (c == '\\')
                throw new ArgumentException("OSS 对象键禁止包含反斜杠。", nameof(objectKey));
            if (c == '?' || c == '#')
                throw new ArgumentException("OSS 对象键禁止包含查询或锚点分隔符。", nameof(objectKey));
        }

        string normalized = objectKey.TrimStart('/');
        if (string.IsNullOrWhiteSpace(normalized))
            throw new ArgumentException("规范化后的 OSS 对象键不能为空。", nameof(objectKey));
        if (normalized.Length > MaxObjectKeyLength)
            throw new ArgumentException($"OSS 对象键长度超过上限（{MaxObjectKeyLength}）。", nameof(objectKey));
        if (normalized.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("OSS 对象键禁止包含相对路径段 '..'。", nameof(objectKey));

        string[] segments = normalized.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0 || seg == "." || seg == "..")
                throw new ArgumentException("OSS 对象键包含非法空段或相对路径段。", nameof(objectKey));
        }

        return normalized;
    }

    /// <summary>按 <c>/</c> 分段对对象键执行 RFC 3986 URL 百分号编码，保留斜杠分隔符。</summary>
    public static string EncodeObjectKeyPath(string normalizedObjectKey)
    {
        string[] segments = normalizedObjectKey.Split('/');
        var sb = new StringBuilder(normalizedObjectKey.Length + 16);
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0) sb.Append('/');
            sb.Append(Uri.EscapeDataString(segments[i]));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 计算阿里云 OSS V1 标准 HMAC-SHA1 Base64 签名：
    /// <c>StringToSign = "{verb}\n{contentMd5}\n{contentType}\n{dateOrExpires}\n{canonicalizedOssHeaders}{canonicalizedResource}"</c>。
    /// </summary>
    public static string ComputeOssV1Signature(
        string accessKeySecret,
        string httpVerb,
        string contentMd5,
        string contentType,
        string dateOrExpires,
        string canonicalizedResource,
        string canonicalizedOssHeaders = "")
    {
        if (string.IsNullOrEmpty(accessKeySecret))
            throw new ArgumentException("AccessKeySecret 不能为空。", nameof(accessKeySecret));
        if (string.IsNullOrWhiteSpace(httpVerb))
            throw new ArgumentException("HTTP 方法不能为空。", nameof(httpVerb));

        string verb = httpVerb.Trim().ToUpperInvariant();
        string stringToSign = $"{verb}\n{contentMd5 ?? string.Empty}\n{contentType ?? string.Empty}\n{dateOrExpires}\n{canonicalizedOssHeaders ?? string.Empty}{canonicalizedResource}";
        byte[] keyBytes = Encoding.UTF8.GetBytes(accessKeySecret);
        byte[] dataBytes = Encoding.UTF8.GetBytes(stringToSign);
        byte[] mac = HMACSHA1.HashData(keyBytes, dataBytes);
        return Convert.ToBase64String(mac);
    }

    /// <summary>
    /// 签发阿里云 OSS V1 Pre-signed URL（按相对有效期计算过期 Unix 秒）。
    /// </summary>
    public string GeneratePresignedUrl(
        string httpMethod,
        string objectKey,
        TimeSpan expiresIn,
        string contentType = "",
        string contentMd5 = "",
        DateTimeOffset? nowUtcOverride = null)
    {
        if (expiresIn <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(expiresIn), "预签名有效期必须大于 0。");

        long expiresUnixSec = (nowUtcOverride ?? DateTimeOffset.UtcNow).Add(expiresIn).ToUnixTimeSeconds();
        return GeneratePresignedUrlAt(httpMethod, objectKey, expiresUnixSec, contentType, contentMd5);
    }

    /// <summary>
    /// 签发阿里云 OSS V1 Pre-signed URL（指定绝对 Unix 秒过期时间，便于确定性向量测试）。
    /// </summary>
    public string GeneratePresignedUrlAt(
        string httpMethod,
        string objectKey,
        long expiresUnixSec,
        string contentType = "",
        string contentMd5 = "")
    {
        if (!Config.HasWriteCredentials)
            throw new InvalidOperationException("未配置完整的阿里云 OSS 凭证，无法签发预签名链接。");
        if (string.IsNullOrWhiteSpace(httpMethod))
            throw new ArgumentException("HTTP 方法不能为空。", nameof(httpMethod));
        if (expiresUnixSec <= 0)
            throw new ArgumentOutOfRangeException(nameof(expiresUnixSec), "过期时间戳必须为正整数。");

        string verb = httpMethod.Trim().ToUpperInvariant();
        for (int i = 0; i < verb.Length; i++)
        {
            if (verb[i] < 'A' || verb[i] > 'Z')
                throw new ArgumentException($"非法的 HTTP 方法：{httpMethod}", nameof(httpMethod));
        }

        string key = NormalizeAndValidateObjectKey(objectKey);
        string canonicalizedResource = $"/{Config.Bucket}/{key}";
        string signature = ComputeOssV1Signature(
            Config.AccessKeySecret,
            verb,
            contentMd5 ?? string.Empty,
            contentType ?? string.Empty,
            expiresUnixSec.ToString(CultureInfo.InvariantCulture),
            canonicalizedResource);

        string encodedPath = EncodeObjectKeyPath(key);
        return $"https://{Config.Bucket}.{Config.Endpoint}/{encodedPath}" +
               $"?OSSAccessKeyId={Uri.EscapeDataString(Config.AccessKeyId)}" +
               $"&Expires={expiresUnixSec.ToString(CultureInfo.InvariantCulture)}" +
               $"&Signature={Uri.EscapeDataString(signature)}";
    }

    /// <summary>快捷签发 PUT 上传预签名链接。</summary>
    public string GeneratePresignedPutUrl(
        string objectKey,
        TimeSpan expiresIn,
        string contentType = "application/octet-stream",
        string contentMd5 = "",
        DateTimeOffset? nowUtcOverride = null)
        => GeneratePresignedUrl("PUT", objectKey, expiresIn, contentType, contentMd5, nowUtcOverride);

    /// <summary>快捷签发 GET 下载预签名链接。</summary>
    public string GeneratePresignedGetUrl(
        string objectKey,
        TimeSpan expiresIn,
        DateTimeOffset? nowUtcOverride = null)
        => GeneratePresignedUrl("GET", objectKey, expiresIn, contentType: string.Empty, contentMd5: string.Empty, nowUtcOverride: nowUtcOverride);

    /// <summary>拼接公开只读对象直链（使用 <see cref="OssConfig.PublicBaseUrl"/>）。</summary>
    public string BuildPublicObjectUrl(string objectKey)
    {
        if (!Config.Enabled)
            throw new InvalidOperationException("未配置 OSS 公开访问基地址。");
        string key = NormalizeAndValidateObjectKey(objectKey);
        return $"{Config.PublicBaseUrl}/{EncodeObjectKeyPath(key)}";
    }

    /// <summary>
    /// 构造阿里云 OSS V1 <c>DELETE</c> 请求的 <c>Authorization</c> 头值（<c>OSS {AccessKeyId}:{Signature}</c>）。
    /// </summary>
    public static string BuildOssV1DeleteAuthorizationHeader(
        OssConfig cfg,
        string objectKey,
        string gmtDateHeader)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (!cfg.HasWriteCredentials)
            throw new InvalidOperationException("未配置完整的阿里云 OSS 凭证，无法构造 DELETE 签名头。");
        if (string.IsNullOrWhiteSpace(gmtDateHeader))
            throw new ArgumentException("GMT Date 头不能为空。", nameof(gmtDateHeader));

        string key = NormalizeAndValidateObjectKey(objectKey);
        string canonicalizedResource = $"/{cfg.Bucket}/{key}";
        string signature = ComputeOssV1Signature(
            cfg.AccessKeySecret,
            "DELETE",
            contentMd5: string.Empty,
            contentType: string.Empty,
            dateOrExpires: gmtDateHeader.Trim(),
            canonicalizedResource: canonicalizedResource);
        return $"OSS {cfg.AccessKeyId}:{signature}";
    }

    /// <summary>
    /// 异步 best-effort 删除阿里云 OSS 对象（使用 OSS V1 <c>DELETE</c> 签名）。
    /// 用于历史云存档版本超过保留上限时后台清理过期旧对象：永不抛异常、不阻塞主请求。
    /// </summary>
    public static async Task<bool> TryDeleteObjectBestEffortAsync(
        OssConfig? cfg,
        string? objectKey,
        CancellationToken ct = default)
    {
        if (cfg == null || !cfg.HasWriteCredentials || string.IsNullOrWhiteSpace(objectKey))
            return false;

        try
        {
            string key = NormalizeAndValidateObjectKey(objectKey);
            string gmtDate = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);
            string authorization = BuildOssV1DeleteAuthorizationHeader(cfg, key, gmtDate);
            string url = $"https://{cfg.Bucket}.{cfg.Endpoint}/{EncodeObjectKeyPath(key)}";

            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.TryAddWithoutValidation("Date", gmtDate);
            req.Headers.TryAddWithoutValidation("Authorization", authorization);

            using var resp = await BestEffortDeleteHttpClient.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>异步 best-effort 删除当前配置 Bucket 下的指定 OSS 对象（永不抛异常）。</summary>
    public Task<bool> TryDeleteObjectBestEffortAsync(string? objectKey, CancellationToken ct = default)
        => TryDeleteObjectBestEffortAsync(Config, objectKey, ct);

    /// <summary>
    /// 使用 ECDSA P-256（SHA-256，ASN.1 DER 签名格式）校验 <c>latest.json</c> 清单字节与 Base64 签名。
    /// 公钥必须为 X.509 SubjectPublicKeyInfo (SPKI) DER 编码的 Base64 字符串。
    /// </summary>
    public static bool VerifyEcdsaP256ManifestSignature(
        byte[] manifestBytes,
        string signatureBase64,
        string publicKeySpkiBase64)
    {
        if (manifestBytes == null || manifestBytes.Length == 0)
            return false;
        if (string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(publicKeySpkiBase64))
            return false;

        try
        {
            byte[] sigBytes = Convert.FromBase64String(StripWhitespace(signatureBase64));
            byte[] pubKeyDer = Convert.FromBase64String(StripPemAndWhitespace(publicKeySpkiBase64));

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pubKeyDer, out _);
            if (ecdsa.KeySize != 256)
                return false;

            return ecdsa.VerifyData(
                manifestBytes,
                sigBytes,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>使用指定 ECDSA P-256 私钥签发 ASN.1 DER Base64 清单签名（仅用于自动化测试）。</summary>
    public static string SignEcdsaP256ForTests(byte[] manifestBytes, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(manifestBytes);
        ArgumentNullException.ThrowIfNull(privateKey);

        byte[] sig = privateKey.SignData(
            manifestBytes,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        return Convert.ToBase64String(sig);
    }

    /// <summary>生成临时 ECDSA P-256 密钥对并签发清单签名，返回 (SPKI 公钥 Base64, DER 签名 Base64)（仅用于自动化测试）。</summary>
    public static (string PublicKeySpkiBase64, string SignatureBase64) SignEcdsaP256ForTests(byte[] manifestBytes)
    {
        ArgumentNullException.ThrowIfNull(manifestBytes);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pubKeyB64 = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
        string sigB64 = SignEcdsaP256ForTests(manifestBytes, ecdsa);
        return (pubKeyB64, sigB64);
    }

    /// <summary>按 <c>BZSAVE1</c> 端到端加密契约加密载荷（代理至 <see cref="BzSaveE2eeCrypto"/>）。</summary>
    public static byte[] EncryptBzSave1(
        ReadOnlySpan<byte> plaintext,
        string pin,
        byte[]? saltOverride = null,
        byte[]? nonceOverride = null,
        int iterations = BzSaveE2eeCrypto.DefaultIterations)
        => BzSaveE2eeCrypto.Encrypt(plaintext, pin, saltOverride, nonceOverride, iterations);

    /// <summary>按 <c>BZSAVE1</c> 端到端加密契约解密载荷（代理至 <see cref="BzSaveE2eeCrypto"/>）。</summary>
    public static byte[] DecryptBzSave1(ReadOnlySpan<byte> envelope, string pin)
        => BzSaveE2eeCrypto.Decrypt(envelope, pin);

    private static string StripWhitespace(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (!char.IsWhiteSpace(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string StripPemAndWhitespace(string value)
    {
        string trimmed = value.Trim();
        if (!trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
            return StripWhitespace(trimmed);

        var sb = new StringBuilder(trimmed.Length);
        foreach (string rawLine in trimmed.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("-----", StringComparison.Ordinal))
                continue;
            sb.Append(line);
        }
        return sb.ToString();
    }
}

/// <summary>
/// 跨端加密存档快传 <c>BZSAVE1</c> 端到端加密参考实现（与 PC Hub / Android / Web 100% 字节级互通）：
/// <list type="bullet">
///   <item>报文布局：<c>"BZSAVE1\0"</c>(8B) + big-endian uint32 <c>iterations</c>(4B, 默认 100000) + <c>salt</c>(16B) + <c>nonce</c>(12B) + <c>ciphertext</c> + <c>tag</c>(16B)</item>
///   <item>密钥派生：<c>PBKDF2-HMAC-SHA256(UTF8(pin.Trim()), salt, iterations, 32)</c></item>
///   <item>认证加密：<c>AES-256-GCM</c>，<c>AAD = ASCII("BZSAVE1")</c> (7B)</item>
/// </list>
/// </summary>
public static class BzSaveE2eeCrypto
{
    public const int DefaultIterations = 100_000;
    public const int MinIterations = 10_000;
    public const int MaxIterations = 2_000_000;
    public const int MagicLength = 8;
    public const int IterationsFieldLength = 4;
    public const int SaltLength = 16;
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int KeyLength = 32;
    public const int HeaderLength = MagicLength + IterationsFieldLength + SaltLength + NonceLength; // 40 bytes
    public const int MinEnvelopeLength = HeaderLength + TagLength; // 56 bytes

    private static readonly byte[] HeaderMagic = "BZSAVE1\0"u8.ToArray();
    private static readonly byte[] AadBytes = "BZSAVE1"u8.ToArray();

    /// <summary>使用玩家口令加密明文字节，输出标准 <c>BZSAVE1</c> 二进制信封。</summary>
    public static byte[] Encrypt(
        ReadOnlySpan<byte> plaintext,
        string pin,
        byte[]? saltOverride = null,
        byte[]? nonceOverride = null,
        int iterations = DefaultIterations)
    {
        if (string.IsNullOrWhiteSpace(pin))
            throw new ArgumentException("加密口令不能为空。", nameof(pin));
        if (iterations < MinIterations || iterations > MaxIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations), $"PBKDF2 迭代次数须在 {MinIterations} ~ {MaxIterations} 之间。");

        byte[] salt;
        if (saltOverride != null)
        {
            if (saltOverride.Length != SaltLength)
                throw new ArgumentException($"salt 长度必须为 {SaltLength} 字节。", nameof(saltOverride));
            salt = saltOverride;
        }
        else
        {
            salt = RandomNumberGenerator.GetBytes(SaltLength);
        }

        byte[] nonce;
        if (nonceOverride != null)
        {
            if (nonceOverride.Length != NonceLength)
                throw new ArgumentException($"nonce 长度必须为 {NonceLength} 字节。", nameof(nonceOverride));
            nonce = nonceOverride;
        }
        else
        {
            nonce = RandomNumberGenerator.GetBytes(NonceLength);
        }

        byte[] output = new byte[HeaderLength + plaintext.Length + TagLength];
        HeaderMagic.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(MagicLength, IterationsFieldLength), (uint)iterations);
        salt.CopyTo(output, MagicLength + IterationsFieldLength);
        nonce.CopyTo(output, MagicLength + IterationsFieldLength + SaltLength);

        byte[] pinBytes = Encoding.UTF8.GetBytes(pin.Trim());
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(pinBytes, salt, iterations, HashAlgorithmName.SHA256, KeyLength);
        try
        {
            Span<byte> ciphertextSpan = output.AsSpan(HeaderLength, plaintext.Length);
            Span<byte> tagSpan = output.AsSpan(HeaderLength + plaintext.Length, TagLength);
            using var aesGcm = new AesGcm(key, TagLength);
            aesGcm.Encrypt(nonce, plaintext, ciphertextSpan, tagSpan, AadBytes);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(pinBytes);
        }
    }

    /// <summary>校验信封头并解密 <c>BZSAVE1</c> 二进制信封；口令错误或密文/标签/头部被篡改时抛出 <see cref="CryptographicException"/>。</summary>
    public static byte[] Decrypt(ReadOnlySpan<byte> envelope, string pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
            throw new CryptographicException("解密口令不能为空。");
        if (envelope.Length < MinEnvelopeLength)
            throw new CryptographicException("BZSAVE1 加密报文长度不足。");

        if (!envelope[..MagicLength].SequenceEqual(HeaderMagic))
            throw new CryptographicException("无效的 BZSAVE1 报文魔数头。");

        uint iterationsRaw = BinaryPrimitives.ReadUInt32BigEndian(envelope.Slice(MagicLength, IterationsFieldLength));
        if (iterationsRaw < MinIterations || iterationsRaw > MaxIterations)
            throw new CryptographicException($"非法的 PBKDF2 迭代次数：{iterationsRaw}。");

        ReadOnlySpan<byte> salt = envelope.Slice(MagicLength + IterationsFieldLength, SaltLength);
        ReadOnlySpan<byte> nonce = envelope.Slice(MagicLength + IterationsFieldLength + SaltLength, NonceLength);
        int ciphertextLen = envelope.Length - HeaderLength - TagLength;
        ReadOnlySpan<byte> ciphertext = envelope.Slice(HeaderLength, ciphertextLen);
        ReadOnlySpan<byte> tag = envelope.Slice(HeaderLength + ciphertextLen, TagLength);

        byte[] pinBytes = Encoding.UTF8.GetBytes(pin.Trim());
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(pinBytes, salt, (int)iterationsRaw, HashAlgorithmName.SHA256, KeyLength);
        try
        {
            byte[] plaintext = new byte[ciphertextLen];
            using var aesGcm = new AesGcm(key, TagLength);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintext, AadBytes);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(pinBytes);
        }
    }
}

/// <summary>账号云存档脱敏摘要（仅包含生涯/段位/对局概览，不含任何密钥或令牌）。</summary>
public sealed class CloudSaveSummaryDto
{
    public int RunsCompleted { get; set; }
    public int Victories { get; set; }
    public string RankLabel { get; set; } = string.Empty;
    public string ActiveRunSummary { get; set; } = string.Empty;
}

/// <summary>账号云存档版本槽位元数据（每次提交推进不可变 Revision 与新 ObjectKey）。</summary>
public sealed class CloudSaveSlotDto
{
    public int Revision { get; set; }
    public string ObjectKey { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256Hex { get; set; } = string.Empty;
    public string DeviceLabel { get; set; } = string.Empty;
    public string SourcePlatform { get; set; } = string.Empty;
    public DateTime SavedAtUtc { get; set; }
    public CloudSaveSummaryDto Summary { get; set; } = new();
}
