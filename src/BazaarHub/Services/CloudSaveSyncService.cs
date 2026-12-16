using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BazaarHub.Services;

/// <summary>
/// 本地持久化的云存档登录会话（落盘前经当前 Windows 用户级系统加密保护）。
/// </summary>
public sealed class CloudSaveSession
{
    public string CloudServerBase { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public string CloudSaveSecret { get; set; } = string.Empty;
    public long LastSyncedRevision { get; set; }
    public string LastSyncedAtUtc { get; set; } = string.Empty;
    public bool HasLastSyncedSummary { get; set; }
    public int LastSyncedRunsCompleted { get; set; }
    public int LastSyncedVictories { get; set; }
    public string LastSyncedRankLabel { get; set; } = string.Empty;
    public string LastSyncedActiveRunSummary { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceLabel { get; set; } = string.Empty;

    public bool TryGetLastSyncedAtUtc(out DateTimeOffset utc)
        => CloudSaveSlotInfo.TryParseTimestampUtc(LastSyncedAtUtc, out utc);

    public CloudSaveSummary? GetLastSyncedSummary()
    {
        if (!HasLastSyncedSummary) return null;
        return new CloudSaveSummary
        {
            HasKnownStats = true,
            RunsCompleted = Math.Max(0, LastSyncedRunsCompleted),
            Victories = Math.Max(0, LastSyncedVictories),
            RankLabel = LastSyncedRankLabel ?? string.Empty,
            ActiveRunSummary = LastSyncedActiveRunSummary ?? string.Empty
        };
    }

    public void ApplySyncedBaseline(long revision, CloudSaveSummary? summary, DateTimeOffset? syncedAtUtc = null)
    {
        if (revision > 0)
        {
            LastSyncedRevision = revision;
        }
        LastSyncedAtUtc = (syncedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (summary != null && summary.HasKnownStats)
        {
            HasLastSyncedSummary = true;
            LastSyncedRunsCompleted = Math.Max(0, summary.RunsCompleted);
            LastSyncedVictories = Math.Max(0, summary.Victories);
            LastSyncedRankLabel = (summary.RankLabel ?? string.Empty).Trim();
            LastSyncedActiveRunSummary = (summary.ActiveRunSummary ?? string.Empty).Trim();
        }
    }
}

/// <summary>
/// 云端存档进度摘要（用于界面展示与防误覆盖对比）。
/// </summary>
public sealed class CloudSaveSummary
{
    public int RunsCompleted { get; set; }
    public int Victories { get; set; }
    public string RankLabel { get; set; } = string.Empty;
    public string ActiveRunSummary { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasKnownStats { get; set; }

    [JsonIgnore]
    public bool HasAnyProgress =>
        RunsCompleted > 0 ||
        Victories > 0 ||
        !string.IsNullOrWhiteSpace(ActiveRunSummary);

    public string FormatDisplayLine()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(RankLabel))
        {
            parts.Add($"排位：{RankLabel.Trim()}");
        }
        if (RunsCompleted > 0 || Victories > 0)
        {
            parts.Add($"已完成 {RunsCompleted} 场（{Victories} 胜）");
        }
        if (!string.IsNullOrWhiteSpace(ActiveRunSummary))
        {
            parts.Add($"进行中：{ActiveRunSummary.Trim()}");
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : "暂无场次统计";
    }
}

/// <summary>
/// 云端单个存档槽位（最新一版 / 上一版）元数据。
/// </summary>
public sealed class CloudSaveSlotInfo
{
    public long Revision { get; set; }
    public string UploadedAtUtc { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256Hex { get; set; } = string.Empty;
    public string SourcePlatform { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceLabel { get; set; } = string.Empty;
    public CloudSaveSummary Summary { get; set; } = new();

    public bool TryParseUploadedAtUtc(out DateTimeOffset utc)
        => TryParseTimestampUtc(UploadedAtUtc, out utc);

    public static bool TryParseTimestampUtc(string? raw, out DateTimeOffset utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long epoch))
        {
            try
            {
                DateTimeOffset fromEpoch = Math.Abs(epoch) >= 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(epoch)
                    : DateTimeOffset.FromUnixTimeSeconds(epoch);
                if (fromEpoch.Year > 1970 && fromEpoch.Year < 3000)
                {
                    utc = fromEpoch.ToUniversalTime();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset dto) &&
            dto.Year > 1970 && dto.Year < 3000)
        {
            utc = dto.ToUniversalTime();
            return true;
        }

        if (DateTimeOffset.TryParse(trimmed, out DateTimeOffset localParsed) &&
            localParsed.Year > 1970 && localParsed.Year < 3000)
        {
            utc = localParsed.ToUniversalTime();
            return true;
        }

        return false;
    }

    public string FormatLocalTime()
    {
        if (TryParseUploadedAtUtc(out DateTimeOffset dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        return "未知时间";
    }

    public string FormatDeviceDisplay()
    {
        if (!string.IsNullOrWhiteSpace(DeviceLabel))
            return DeviceLabel.Trim();
        string p = (SourcePlatform ?? string.Empty).Trim().ToLowerInvariant();
        return p switch
        {
            "android" or "mobile" => "手机端",
            "pc" or "hub" or "windows" => "电脑端",
            _ => "其他设备"
        };
    }
}

/// <summary>
/// 云存档状态查询结果。
/// </summary>
public sealed class CloudSaveStatusResult
{
    public bool Ok { get; init; }
    public bool Enabled { get; init; } = true;
    public bool AuthExpired { get; init; }
    public string Username { get; init; } = string.Empty;
    public long MaxBytes { get; init; }
    public CloudSaveSlotInfo? Latest { get; init; }
    public CloudSaveSlotInfo? Previous { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 云存档登录结果。
/// </summary>
public sealed class CloudSaveLoginResult
{
    public bool Ok { get; init; }
    public CloudSaveSession? Session { get; init; }
    public CloudSaveStatusResult? Status { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 云存档上传结果（包含冲突检测标记与云端最新摘要）。
/// </summary>
public sealed class CloudSaveUploadResult
{
    public bool Ok { get; init; }
    public bool IsConflict { get; init; }
    public bool AuthExpired { get; init; }
    public long Revision { get; init; }
    public CloudSaveSlotInfo? Latest { get; init; }
    public CloudSaveSlotInfo? Previous { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 云存档下载解密结果。
/// </summary>
public sealed class CloudSaveDownloadResult
{
    public bool Ok { get; init; }
    public bool AuthExpired { get; init; }
    public bool DecryptionFailed { get; init; }
    public string OutputZipPath { get; init; } = string.Empty;
    public string Slot { get; init; } = "latest";
    public CloudSaveSlotInfo? SlotInfo { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 启动后静默检测另一台设备新存档的结果。
/// </summary>
public sealed class CloudSaveNewerCheckResult
{
    public bool HasNewerFromOtherDevice { get; init; }
    public CloudSaveSlotInfo? Latest { get; init; }
    public string TooltipText { get; init; } = string.Empty;
}

/// <summary>
/// PC 端账号云存档服务（零第三方依赖）：
/// - 本地凭证文件使用 Windows crypt32.dll CryptProtectData / CryptUnprotectData（当前用户级保护）加密存储；
/// - 存档文件复用 SaveTransferCryptoService（与安卓端字节级互通）在本地端到端加密后再流式上传；
/// - 鉴权失效自动静默刷新登录凭证并重试，支持双版本槽位（最新一版 / 上一版）与跨设备冲突保护。
/// </summary>
public sealed class CloudSaveSyncService : IDisposable
{
    public const string DefaultSessionFileName = "cloud-session.dat";
    private const int CryptProtectUiForbidden = 0x1;
    private const long MaxAccountSaveJsonBytes = 16L * 1024 * 1024;
    private static readonly TimeSpan SilentProbeTimeout = TimeSpan.FromSeconds(3);

    private static readonly JsonSerializerOptions SessionJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly HashSet<string> ContentHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Content-Disposition",
        "Content-Encoding",
        "Content-Language",
        "Content-MD5",
        "Expires",
        "Last-Modified"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public IntPtr PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _sessionFilePath;
    private readonly string _deviceLabel;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _sessionGate = new();
    private CloudSaveSession? _cachedSession;
    private bool _disposed;

    public CloudSaveSyncService(
        HttpClient? httpClient = null,
        string? sessionFilePath = null,
        string? deviceLabel = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            _ownsHttp = true;
        }

        _sessionFilePath = string.IsNullOrWhiteSpace(sessionFilePath)
            ? GetDefaultSessionFilePath()
            : Path.GetFullPath(sessionFilePath);
        _deviceLabel = string.IsNullOrWhiteSpace(deviceLabel)
            ? BuildDefaultDeviceLabel()
            : deviceLabel.Trim();
    }

    public string SessionFilePath => _sessionFilePath;
    public string DeviceLabel => _deviceLabel;

    public static string GetDefaultSessionFilePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = AppContext.BaseDirectory;
        }
        return Path.GetFullPath(Path.Combine(localAppData, "BazaarHub", DefaultSessionFileName));
    }

    /// <summary>
    /// 派生跨端一致的本地端到端加密口令（PC 与安卓完全一致，绝不传往服务端）。
    /// </summary>
    public static string BuildCloudSaveSecret(string username, string password)
        => "bazaar-cloud-save-v1:" + (username ?? string.Empty).Trim().ToLowerInvariant() + ":" + (password ?? string.Empty);

    /// <summary>
    /// 使用 Windows 当前用户级 CryptProtectData 保护敏感字节。
    /// </summary>
    internal static byte[] ProtectLocalBytes(byte[] plaintext)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("当前系统不支持本地凭证安全加密。");
        if (plaintext == null || plaintext.Length == 0)
            return Array.Empty<byte>();

        var inBlob = new DataBlob { CbData = plaintext.Length };
        var outBlob = new DataBlob();
        try
        {
            inBlob.PbData = Marshal.AllocHGlobal(plaintext.Length);
            Marshal.Copy(plaintext, 0, inBlob.PbData, plaintext.Length);

            if (!CryptProtectData(
                ref inBlob,
                "BazaarHubCloudSession",
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outBlob))
            {
                int err = Marshal.GetLastWin32Error();
                throw new CryptographicException($"保护本地凭证失败（系统错误 {err}）。");
            }

            byte[] protectedBytes = new byte[outBlob.CbData];
            if (outBlob.CbData > 0 && outBlob.PbData != IntPtr.Zero)
            {
                Marshal.Copy(outBlob.PbData, protectedBytes, 0, outBlob.CbData);
            }
            return protectedBytes;
        }
        finally
        {
            ZeroAndFreeHGlobal(inBlob.PbData, inBlob.CbData);
            if (outBlob.PbData != IntPtr.Zero)
            {
                LocalFree(outBlob.PbData);
            }
        }
    }

    /// <summary>
    /// 使用 Windows 当前用户级 CryptUnprotectData 还原敏感字节。
    /// </summary>
    internal static byte[] UnprotectLocalBytes(byte[] protectedBytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("当前系统不支持本地凭证安全解密。");
        if (protectedBytes == null || protectedBytes.Length == 0)
            return Array.Empty<byte>();

        var inBlob = new DataBlob { CbData = protectedBytes.Length };
        var outBlob = new DataBlob();
        try
        {
            inBlob.PbData = Marshal.AllocHGlobal(protectedBytes.Length);
            Marshal.Copy(protectedBytes, 0, inBlob.PbData, protectedBytes.Length);

            if (!CryptUnprotectData(
                ref inBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outBlob))
            {
                int err = Marshal.GetLastWin32Error();
                throw new CryptographicException($"读取本地凭证失败（系统错误 {err}）。");
            }

            byte[] plainBytes = new byte[outBlob.CbData];
            if (outBlob.CbData > 0 && outBlob.PbData != IntPtr.Zero)
            {
                Marshal.Copy(outBlob.PbData, plainBytes, 0, outBlob.CbData);
            }
            return plainBytes;
        }
        finally
        {
            if (inBlob.PbData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inBlob.PbData);
            }
            if (outBlob.PbData != IntPtr.Zero)
            {
                ZeroUnmanagedBuffer(outBlob.PbData, outBlob.CbData);
                LocalFree(outBlob.PbData);
            }
        }
    }

    /// <summary>
    /// 加密保存当前云存档会话至本地磁盘。
    /// </summary>
    public void SaveSession(CloudSaveSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(session, SessionJsonOpts);
        try
        {
            byte[] protectedBytes = ProtectLocalBytes(plainBytes);
            AtomicFileWriter.WriteAllBytesAtomic(_sessionFilePath, protectedBytes);
            lock (_sessionGate)
            {
                _cachedSession = CloneSession(session);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    /// <summary>
    /// 读取并解密本地云存档会话；文件不存在或解密失败返回 null。
    /// </summary>
    public CloudSaveSession? TryLoadSession()
    {
        lock (_sessionGate)
        {
            if (_cachedSession != null)
            {
                return CloneSession(_cachedSession);
            }
        }

        if (!File.Exists(_sessionFilePath))
            return null;

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(_sessionFilePath);
            if (protectedBytes.Length == 0)
                return null;

            byte[] plainBytes = UnprotectLocalBytes(protectedBytes);
            try
            {
                CloudSaveSession? parsed = JsonSerializer.Deserialize<CloudSaveSession>(plainBytes, SessionJsonOpts);
                if (parsed == null ||
                    string.IsNullOrWhiteSpace(parsed.CloudServerBase) ||
                    string.IsNullOrWhiteSpace(parsed.Username) ||
                    string.IsNullOrWhiteSpace(parsed.AccessToken))
                {
                    return null;
                }

                parsed.CloudServerBase = LauncherConfigService.NormalizeServerUrl(parsed.CloudServerBase);
                if (string.IsNullOrWhiteSpace(parsed.DeviceId))
                {
                    parsed.DeviceId = Guid.NewGuid().ToString("N");
                }
                if (string.IsNullOrWhiteSpace(parsed.DeviceLabel))
                {
                    parsed.DeviceLabel = _deviceLabel;
                }

                lock (_sessionGate)
                {
                    _cachedSession = CloneSession(parsed);
                }
                return parsed;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 退出云存档登录并清除本地加密会话。
    /// </summary>
    public void Logout()
    {
        lock (_sessionGate)
        {
            _cachedSession = null;
        }
        TryDeleteQuietly(_sessionFilePath);
    }

    /// <summary>
    /// 单密码一键登录：调用 /api/auth/login/user 后校验 /api/oss/cloud-save/status 连通性并持久化加密会话。
    /// </summary>
    public async Task<CloudSaveLoginResult> LoginAsync(
        string? cloudServerBase,
        string? username,
        string? password,
        CancellationToken ct = default)
    {
        string normalizedServer = LauncherConfigService.NormalizeServerUrl(cloudServerBase);
        if (string.IsNullOrWhiteSpace(normalizedServer))
        {
            return new CloudSaveLoginResult
            {
                Ok = false,
                Message = "当前未连接到线上服务器，请先检查网络或选择线上服务器后再开启云存档。"
            };
        }

        string cleanUser = (username ?? string.Empty).Trim();
        string rawPass = password ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanUser) || string.IsNullOrWhiteSpace(rawPass))
        {
            return new CloudSaveLoginResult
            {
                Ok = false,
                Message = "请输入昵称和密码后再登录。"
            };
        }

        // 若同账号曾在本机登录过，保留原设备标识与已同步版本号，避免重登后误判为陌生设备
        CloudSaveSession? existing = TryLoadSession();
        bool sameAccount = existing != null &&
                           string.Equals(existing.CloudServerBase, normalizedServer, StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(existing.Username, cleanUser, StringComparison.OrdinalIgnoreCase);

        string deviceId = sameAccount && !string.IsNullOrWhiteSpace(existing!.DeviceId)
            ? existing.DeviceId
            : Guid.NewGuid().ToString("N");
        long preservedRev = sameAccount ? existing!.LastSyncedRevision : 0L;
        string preservedSyncedAt = sameAccount ? existing!.LastSyncedAtUtc : string.Empty;
        bool preservedHasSummary = sameAccount && existing!.HasLastSyncedSummary;
        int preservedRuns = sameAccount ? existing!.LastSyncedRunsCompleted : 0;
        int preservedWins = sameAccount ? existing!.LastSyncedVictories : 0;
        string preservedRank = sameAccount ? existing!.LastSyncedRankLabel : string.Empty;
        string preservedActiveRun = sameAccount ? existing!.LastSyncedActiveRunSummary : string.Empty;

        string loginUrl = $"{normalizedServer}/api/auth/login/user";
        var loginPayload = new
        {
            username = cleanUser,
            password = rawPass,
            clientKind = "hub",
            deviceId
        };

        string accessToken;
        string refreshToken;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, loginUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(loginPayload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("X-Client-Kind", "hub");
            req.Headers.TryAddWithoutValidation("X-Device-Id", deviceId);

            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                string serverReason = SanitizeFriendlyServerError(TryExtractServerError(body));
                return new CloudSaveLoginResult
                {
                    Ok = false,
                    Message = string.IsNullOrWhiteSpace(serverReason)
                        ? "账号或密码不正确，请核对后重试。"
                        : serverReason
                };
            }
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new CloudSaveLoginResult { Ok = false, Message = "登录尝试太频繁，请稍等片刻再试。" };
            }
            if (!resp.IsSuccessStatusCode)
            {
                string serverReason = SanitizeFriendlyServerError(TryExtractServerError(body));
                return new CloudSaveLoginResult
                {
                    Ok = false,
                    Message = string.IsNullOrWhiteSpace(serverReason)
                        ? "登录云存档服务失败，请稍后重试。"
                        : serverReason
                };
            }

            if (!TryExtractTokens(body, out accessToken, out refreshToken))
            {
                return new CloudSaveLoginResult
                {
                    Ok = false,
                    Message = "服务器返回了异常的登录结果，请稍后重试。"
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new CloudSaveLoginResult
            {
                Ok = false,
                Message = "无法连接云存档服务器，请检查网络后重试。"
            };
        }

        var candidate = new CloudSaveSession
        {
            CloudServerBase = normalizedServer,
            Username = cleanUser,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            CloudSaveSecret = BuildCloudSaveSecret(cleanUser, rawPass),
            LastSyncedRevision = preservedRev,
            LastSyncedAtUtc = preservedSyncedAt,
            HasLastSyncedSummary = preservedHasSummary,
            LastSyncedRunsCompleted = preservedRuns,
            LastSyncedVictories = preservedWins,
            LastSyncedRankLabel = preservedRank,
            LastSyncedActiveRunSummary = preservedActiveRun,
            DeviceId = deviceId,
            DeviceLabel = _deviceLabel
        };

        // 校验云存档服务连通性后再落盘本地加密会话
        CloudSaveStatusResult status = await FetchStatusWithSessionAsync(candidate, allowRefresh: false, ct);
        if (!status.Ok)
        {
            return new CloudSaveLoginResult
            {
                Ok = false,
                Status = status,
                Message = string.IsNullOrWhiteSpace(status.Message)
                    ? "当前服务器暂未开启云存档功能，请稍后再试。"
                    : status.Message
            };
        }

        if (!string.IsNullOrWhiteSpace(status.Username))
        {
            candidate.Username = status.Username.Trim();
            candidate.CloudSaveSecret = BuildCloudSaveSecret(candidate.Username, rawPass);
        }

        SaveSession(candidate);
        return new CloudSaveLoginResult
        {
            Ok = true,
            Session = CloneSession(candidate),
            Status = status,
            Message = $"已登录账号「{candidate.Username}」，云存档已就绪。"
        };
    }

    /// <summary>
    /// 查询当前账号的云端存档状态与最新/上一版摘要（鉴权过期时自动静默刷新并重试一次）。
    /// </summary>
    public async Task<CloudSaveStatusResult> GetStatusAsync(CancellationToken ct = default)
    {
        CloudSaveSession? session = TryLoadSession();
        if (session == null)
        {
            return new CloudSaveStatusResult
            {
                Ok = false,
                AuthExpired = true,
                Message = "请先登录云存档账号。"
            };
        }

        return await FetchStatusWithSessionAsync(session, allowRefresh: true, ct);
    }

    /// <summary>
    /// 本地端到端加密并上传存档至云端：
    /// - 遇到另一台设备先上传的新档时返回 IsConflict = true 与云端最新摘要，供界面让玩家确认；
    /// - 支持传入 forceOverwrite = true 强制覆盖云端（原最新档由服务端自动保留至上一版）；
    /// - 无论成功或失败均在 finally 清理临时加密文件。
    /// </summary>
    public async Task<CloudSaveUploadResult> UploadCloudSaveAsync(
        string zipPath,
        long? expectedBaseRevision = null,
        bool forceOverwrite = false,
        CloudSaveSummary? summary = null,
        CancellationToken ct = default)
    {
        CloudSaveSession? session = TryLoadSession();
        if (session == null)
        {
            return new CloudSaveUploadResult
            {
                Ok = false,
                AuthExpired = true,
                Message = "请先登录云存档账号后再上传。"
            };
        }

        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new CloudSaveUploadResult
            {
                Ok = false,
                Message = "未能找到准备上传的本机存档，请重试。"
            };
        }

        string tempEncPath = Path.Combine(Path.GetTempPath(), $"bazaar_cloud_up_{Guid.NewGuid():N}.enc");
        try
        {
            // 1. 本地端到端加密（字节级互通安卓端）并计算密文校验摘要
            long encSize;
            string sha256Hex;
            try
            {
                (encSize, sha256Hex) = SaveTransferCryptoService.EncryptFileToFile(
                    zipPath,
                    tempEncPath,
                    session.CloudSaveSecret);
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("过大", StringComparison.Ordinal))
            {
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = "当前存档体积超出云端单次允许上限，请改用「导出存档」手动备份。"
                };
            }
            catch (Exception ex)
            {
                string detail = SanitizeFriendlyServerError(ex.Message);
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = string.IsNullOrWhiteSpace(detail)
                        ? "准备云端存档失败，请重试。"
                        : $"准备云端存档失败：{detail}"
                };
            }

            long baseRevision = expectedBaseRevision ?? session.LastSyncedRevision;
            CloudSaveSummary effectiveSummary = summary ?? ExtractSummaryFromBackupZip(zipPath);

            var summaryPayload = new
            {
                runsCompleted = effectiveSummary.RunsCompleted,
                victories = effectiveSummary.Victories,
                rankLabel = effectiveSummary.RankLabel ?? string.Empty,
                activeRunSummary = effectiveSummary.ActiveRunSummary ?? string.Empty
            };

            // 2. 向服务端发起上传初始化（检测跨设备冲突并获取直传地址）
            string initUrl = $"{session.CloudServerBase}/api/oss/cloud-save/upload-init";
            var initPayload = new
            {
                sizeBytes = encSize,
                sha256Hex,
                fileName = Path.GetFileName(zipPath),
                sourcePlatform = "pc",
                deviceId = session.DeviceId,
                deviceLabel = session.DeviceLabel,
                expectedBaseRevision = baseRevision,
                forceOverwrite,
                summary = summaryPayload
            };
            string initJsonBody = JsonSerializer.Serialize(initPayload);

            var initRes = await SendAuthedJsonAsync(
                session,
                HttpMethod.Post,
                initUrl,
                initJsonBody,
                allowRefresh: true,
                ct);

            if (initRes.AuthExpired)
            {
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    AuthExpired = true,
                    Message = "登录状态已过期，请重新输入账号和密码登录。"
                };
            }

            if (IsConflictResponse(initRes.StatusCode, initRes.Body))
            {
                ParseConflictSlots(initRes.Body, out CloudSaveSlotInfo? conflictLatest, out CloudSaveSlotInfo? conflictPrev);
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    IsConflict = true,
                    Latest = conflictLatest,
                    Previous = conflictPrev,
                    Message = "检测到另一台设备上传了新存档，请确认是否用当前电脑的存档覆盖云端。"
                };
            }

            if (initRes.StatusCode == HttpStatusCode.NotFound || initRes.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = "当前服务器暂未开启云存档功能，请稍后再试或使用「导出存档」。"
                };
            }

            if (initRes.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new CloudSaveUploadResult { Ok = false, Message = "上传太频繁了，请稍等片刻再试。" };
            }

            if (!initRes.IsSuccess)
            {
                string reason = MapFriendlyCloudSaveError(initRes.Body, "准备上传云存档失败，请稍后重试。");
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = reason
                };
            }

            var uploadHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!TryParseUploadInitResponse(
                initRes.Body,
                out string uploadToken,
                out string objectKey,
                out string uploadUrl,
                out long initRevision,
                uploadHeaders))
            {
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = "未能获取有效的云端上传通道，请稍后重试。"
                };
            }

            // 3. 流式 PUT 上传本地密文至对象存储（绝不附带账号鉴权头，遇偶发抖动自动重试一次）
            bool putOk = await PutEncryptedStreamWithRetryAsync(tempEncPath, encSize, uploadUrl, uploadHeaders, ct);
            if (!putOk)
            {
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = "上传存档文件失败，请检查网络后重试。"
                };
            }

            // 4. 提交确认，使云端最新档生效并将旧档归入上一版（严格对齐服务端 uploadToken 字段）
            string commitUrl = $"{session.CloudServerBase}/api/oss/cloud-save/upload-commit";
            var commitPayload = new
            {
                uploadToken,
                uploadId = uploadToken,
                objectKey = string.IsNullOrWhiteSpace(objectKey) ? null : objectKey,
                sizeBytes = encSize,
                sha256Hex,
                sourcePlatform = "pc",
                deviceId = session.DeviceId,
                deviceLabel = session.DeviceLabel,
                expectedBaseRevision = baseRevision,
                forceOverwrite,
                summary = summaryPayload
            };
            string commitJsonBody = JsonSerializer.Serialize(commitPayload, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });

            var commitRes = await SendAuthedJsonAsync(
                session,
                HttpMethod.Post,
                commitUrl,
                commitJsonBody,
                allowRefresh: true,
                ct);

            if (commitRes.AuthExpired)
            {
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    AuthExpired = true,
                    Message = "登录状态已过期，请重新输入账号和密码登录。"
                };
            }

            if (IsConflictResponse(commitRes.StatusCode, commitRes.Body))
            {
                ParseConflictSlots(commitRes.Body, out CloudSaveSlotInfo? conflictLatest, out CloudSaveSlotInfo? conflictPrev);
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    IsConflict = true,
                    Latest = conflictLatest,
                    Previous = conflictPrev,
                    Message = "检测到另一台设备刚刚上传了新存档，请确认是否用当前电脑的存档覆盖云端。"
                };
            }

            if (!commitRes.IsSuccess)
            {
                string reason = MapFriendlyCloudSaveError(commitRes.Body, "保存云端存档记录失败，请稍后重试。");
                return new CloudSaveUploadResult
                {
                    Ok = false,
                    Message = reason
                };
            }

            ParseCommitResponse(commitRes.Body, initRevision, out CloudSaveSlotInfo? latestSlot, out CloudSaveSlotInfo? prevSlot, out long committedRev);
            if (committedRev > 0)
            {
                DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
                DateTimeOffset syncedTime = latestSlot != null && latestSlot.TryParseUploadedAtUtc(out DateTimeOffset serverUtc) && serverUtc > nowUtc
                    ? serverUtc
                    : nowUtc;
                session.ApplySyncedBaseline(committedRev, latestSlot?.Summary.HasKnownStats == true ? latestSlot.Summary : effectiveSummary, syncedTime);
                SaveSession(session);
            }

            return new CloudSaveUploadResult
            {
                Ok = true,
                Revision = committedRev,
                Latest = latestSlot,
                Previous = prevSlot,
                Message = "已成功上传到云端，在另一台电脑或手机登录同一账号即可恢复。"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new CloudSaveUploadResult
            {
                Ok = false,
                Message = "上传云存档时网络出现波动，请检查网络后重试。"
            };
        }
        finally
        {
            TryDeleteQuietly(tempEncPath);
        }
    }

    /// <summary>
    /// 从云端下载指定槽位（"latest" 或 "previous"）密文、校验完整性并在本地解密输出。
    /// 无论成功或失败均在 finally 清理临时密文文件。
    /// </summary>
    public async Task<CloudSaveDownloadResult> DownloadCloudSaveAsync(
        string slot,
        string outputZipPath,
        CancellationToken ct = default)
    {
        string normalizedSlot = string.Equals(slot?.Trim(), "previous", StringComparison.OrdinalIgnoreCase)
            ? "previous"
            : "latest";

        CloudSaveSession? session = TryLoadSession();
        if (session == null)
        {
            return new CloudSaveDownloadResult
            {
                Ok = false,
                AuthExpired = true,
                Slot = normalizedSlot,
                Message = "请先登录云存档账号后再恢复。"
            };
        }

        if (string.IsNullOrWhiteSpace(outputZipPath))
        {
            return new CloudSaveDownloadResult
            {
                Ok = false,
                Slot = normalizedSlot,
                Message = "目标存档路径无效，请重试。"
            };
        }

        string tempEncPath = Path.Combine(Path.GetTempPath(), $"bazaar_cloud_dl_{Guid.NewGuid():N}.enc");
        try
        {
            string metaUrl = $"{session.CloudServerBase}/api/oss/cloud-save/download?slot={Uri.EscapeDataString(normalizedSlot)}";
            var metaRes = await SendAuthedJsonAsync(session, HttpMethod.Get, metaUrl, jsonBody: null, allowRefresh: true, ct);

            if (metaRes.AuthExpired)
            {
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    AuthExpired = true,
                    Slot = normalizedSlot,
                    Message = "登录状态已过期，请重新输入账号和密码登录。"
                };
            }

            if (metaRes.StatusCode == HttpStatusCode.NotFound || metaRes.StatusCode == HttpStatusCode.Gone)
            {
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    Slot = normalizedSlot,
                    Message = normalizedSlot == "previous"
                        ? "云端暂时没有可恢复的上一版存档。"
                        : "云端还没有你的存档，请先上传一份存档。"
                };
            }

            if (metaRes.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    Slot = normalizedSlot,
                    Message = "当前服务器暂未开启云存档功能，请稍后再试。"
                };
            }

            if (!metaRes.IsSuccess)
            {
                string reason = SanitizeFriendlyServerError(TryExtractServerError(metaRes.Body));
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    Slot = normalizedSlot,
                    Message = string.IsNullOrWhiteSpace(reason) ? "获取云端存档信息失败，请稍后重试。" : reason
                };
            }

            if (!TryParseDownloadMetaResponse(metaRes.Body, out string downloadUrl, out string expectedSha, out CloudSaveSlotInfo? slotInfo))
            {
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    Slot = normalizedSlot,
                    Message = "未能获取到有效的云端存档下载地址，请稍后重试。"
                };
            }

            // 流式下载密文并同步校验完整度（绝不向对象存储附带账号鉴权头）
            string actualSha;
            using (HttpResponseMessage dlResp = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (dlResp.StatusCode == HttpStatusCode.NotFound || dlResp.StatusCode == HttpStatusCode.Gone)
                {
                    return new CloudSaveDownloadResult
                    {
                        Ok = false,
                        Slot = normalizedSlot,
                        Message = "云端存档文件暂时不可用，请稍后重试。"
                    };
                }
                if (!dlResp.IsSuccessStatusCode)
                {
                    return new CloudSaveDownloadResult
                    {
                        Ok = false,
                        Slot = normalizedSlot,
                        Message = "下载云端存档失败，请检查网络后重试。"
                    };
                }

                long maxEncBytes = SaveTransferCryptoService.MaxTransferFileBytes + SaveTransferCryptoService.MinEnvelopeSizeBytes + 1024;
                if (dlResp.Content.Headers.ContentLength is long contentLen && contentLen > maxEncBytes)
                {
                    return new CloudSaveDownloadResult
                    {
                        Ok = false,
                        Slot = normalizedSlot,
                        Message = "云端存档体积超出安全限制，已取消下载。"
                    };
                }

                long totalRead = 0;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (Stream remoteStream = await dlResp.Content.ReadAsStreamAsync(ct))
                await using (var fs = new FileStream(tempEncPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
                    {
                        totalRead += read;
                        if (totalRead > maxEncBytes)
                        {
                            return new CloudSaveDownloadResult
                            {
                                Ok = false,
                                Slot = normalizedSlot,
                                Message = "下载文件体积超出安全限制，已取消恢复。"
                            };
                        }
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        hasher.AppendData(buffer, 0, read);
                    }
                    await fs.FlushAsync(ct);
                }

                actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            string normalizedExpected = UpdateSyncService.NormalizeSha256(expectedSha);
            if (!string.IsNullOrEmpty(normalizedExpected) &&
                !string.Equals(actualSha, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    Slot = normalizedSlot,
                    Message = "下载的云端存档不完整，可能网络中断，请重试。"
                };
            }

            // 本地端到端解密写出目标文件
            var (decryptOk, _) = SaveTransferCryptoService.DecryptFileToFile(
                tempEncPath,
                outputZipPath,
                session.CloudSaveSecret);

            if (!decryptOk)
            {
                return new CloudSaveDownloadResult
                {
                    Ok = false,
                    DecryptionFailed = true,
                    Slot = normalizedSlot,
                    SlotInfo = slotInfo,
                    Message = "密码与云端存档加密时不一致，请确认原密码，或从当前设备重新上传覆盖。"
                };
            }

            if (normalizedSlot == "latest" && slotInfo != null && slotInfo.Revision > 0)
            {
                DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
                DateTimeOffset syncedTime = slotInfo.TryParseUploadedAtUtc(out DateTimeOffset serverUtc) && serverUtc > nowUtc
                    ? serverUtc
                    : nowUtc;
                CloudSaveSummary restoredSummary = slotInfo.Summary.HasKnownStats
                    ? slotInfo.Summary
                    : ExtractSummaryFromBackupZip(outputZipPath);
                session.ApplySyncedBaseline(slotInfo.Revision, restoredSummary, syncedTime);
                SaveSession(session);
            }

            return new CloudSaveDownloadResult
            {
                Ok = true,
                OutputZipPath = Path.GetFullPath(outputZipPath),
                Slot = normalizedSlot,
                SlotInfo = slotInfo,
                Message = "云端存档已下载完成，即将核对并恢复到本机。"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new CloudSaveDownloadResult
            {
                Ok = false,
                Slot = normalizedSlot,
                Message = "下载云存档时网络出现波动，请检查网络后重试。"
            };
        }
        finally
        {
            TryDeleteQuietly(tempEncPath);
        }
    }

    /// <summary>
    /// 后台静默探测另一台设备是否上传了更新的云存档（短超时 3 秒，绝不抛异常、绝不阻塞界面）。
    /// </summary>
    public async Task<CloudSaveNewerCheckResult> CheckHasNewerCloudSaveAsync(CancellationToken ct = default)
    {
        try
        {
            CloudSaveSession? session = TryLoadSession();
            if (session == null)
            {
                return new CloudSaveNewerCheckResult { HasNewerFromOtherDevice = false };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(SilentProbeTimeout);

            CloudSaveStatusResult status = await FetchStatusWithSessionAsync(session, allowRefresh: true, timeoutCts.Token);
            if (!status.Ok || status.Latest == null)
            {
                return new CloudSaveNewerCheckResult { HasNewerFromOtherDevice = false };
            }

            bool isNewer = status.Latest.Revision > session.LastSyncedRevision;
            bool isSameDevice = IsSameDevice(status.Latest, session);
            if (!isNewer || isSameDevice)
            {
                return new CloudSaveNewerCheckResult
                {
                    HasNewerFromOtherDevice = false,
                    Latest = status.Latest
                };
            }

            string tooltip = $"检测到另一台设备（{status.Latest.FormatDeviceDisplay()}）于 {status.Latest.FormatLocalTime()} 上传了新存档。\n" +
                             $"{status.Latest.Summary.FormatDisplayLine()}";
            return new CloudSaveNewerCheckResult
            {
                HasNewerFromOtherDevice = true,
                Latest = status.Latest,
                TooltipText = tooltip
            };
        }
        catch
        {
            return new CloudSaveNewerCheckResult { HasNewerFromOtherDevice = false };
        }
    }

    /// <summary>
    /// 主动标记本地已与指定云端版本号及进度基线对齐（如导入成功或界面刷新后同步）。
    /// </summary>
    public void UpdateLastSyncedRevision(long revision)
        => UpdateLastSyncedBaseline(revision, summary: null, syncedAtUtc: null);

    /// <summary>
    /// 主动更新本机云存档同步基线（版本号 + 同步时间 + 进度摘要），供自动同步防覆盖判定使用。
    /// </summary>
    public void UpdateLastSyncedBaseline(long revision, CloudSaveSummary? summary, DateTimeOffset? syncedAtUtc = null)
    {
        if (revision <= 0) return;
        CloudSaveSession? session = TryLoadSession();
        if (session == null) return;
        session.ApplySyncedBaseline(revision, summary, syncedAtUtc);
        SaveSession(session);
    }

    /// <summary>
    /// 向运行中的本地单机服或远端服查询当前账号的实时进度摘要（与安卓端同源 /api/account/save-backup/summary）。
    /// </summary>
    public static async Task<CloudSaveSummary?> TryFetchLocalSaveSummaryFromServerAsync(
        HttpClient httpClient,
        string? serverBase,
        string? playerName,
        CancellationToken ct = default)
    {
        if (httpClient == null || string.IsNullOrWhiteSpace(serverBase))
            return null;

        try
        {
            string url = $"{serverBase.TrimEnd('/')}/api/account/save-backup/summary";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(playerName))
            {
                string trimmed = playerName.Trim();
                req.Headers.TryAddWithoutValidation("X-Bazaar-Username-Utf8", Uri.EscapeDataString(trimmed));
                req.Headers.TryAddWithoutValidation("X-Username-B64", Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmed)));
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            using HttpResponseMessage resp = await httpClient.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
                return null;

            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(body))
                return null;

            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            JsonElement s = TryGetObject(root, "summary", out JsonElement nested) ? nested : root;
            var summary = new CloudSaveSummary
            {
                HasKnownStats = true,
                RunsCompleted = Math.Max(0, GetInt(s, "runsCompleted")),
                Victories = Math.Max(0, GetInt(s, "victories")),
                RankLabel = FirstNonEmpty(GetString(s, "rankLabel"), GetString(s, "localRankLabel"))
            };

            string activeText = GetString(s, "activeRunSummary");
            if (string.IsNullOrWhiteSpace(activeText) && TryGetBool(s, "hasActiveRun", out bool hasActive) && hasActive)
            {
                int activeDay = GetInt(s, "activeRunDay", 0);
                int activeWins = GetInt(s, "activeRunVictories", 0);
                activeText = activeDay > 0
                    ? (activeWins > 0 ? $"第 {activeDay} 天（{activeWins} 胜）" : $"第 {activeDay} 天")
                    : "有进行中的对局";
            }
            summary.ActiveRunSummary = activeText;
            return summary;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 探测本机独立单机存档目录是否存在有效数据库及其最近修改时间（UTC）。
    /// </summary>
    public static (bool HasLocalDb, DateTimeOffset? LastModifiedUtc) ProbeLocalStateDirectory(string? stateDir)
    {
        if (string.IsNullOrWhiteSpace(stateDir) || !Directory.Exists(stateDir))
            return (false, null);

        string dbPath = Path.Combine(stateDir, "bazaar.db");
        if (!File.Exists(dbPath))
            return (false, null);

        try
        {
            var dbInfo = new FileInfo(dbPath);
            if (dbInfo.Length <= 0)
                return (false, null);

            DateTimeOffset latestUtc = new DateTimeOffset(DateTime.SpecifyKind(dbInfo.LastWriteTimeUtc, DateTimeKind.Utc));
            foreach (string extraName in new[] { "bazaar.db-wal", "mods_state.json" })
            {
                string extraPath = Path.Combine(stateDir, extraName);
                if (File.Exists(extraPath))
                {
                    var fi = new FileInfo(extraPath);
                    if (fi.Length > 0)
                    {
                        var extraUtc = new DateTimeOffset(DateTime.SpecifyKind(fi.LastWriteTimeUtc, DateTimeKind.Utc));
                        if (extraUtc > latestUtc)
                        {
                            latestUtc = extraUtc;
                        }
                    }
                }
            }
            return (true, latestUtc);
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>
    /// 从本机导出的便携存档压缩包中提取进度摘要（场次、胜场、排位、进行中对局），用于展示和防手滑保护。
    /// </summary>
    public static CloudSaveSummary ExtractSummaryFromBackupZip(string? zipPath)
    {
        var summary = new CloudSaveSummary();
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            return summary;

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), "account-save.json", StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.Length <= 0 || entry.Length > MaxAccountSaveJsonBytes)
                return summary;

            using Stream stream = entry.Open();
            using JsonDocument doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return summary;

            summary.HasKnownStats = true;
            summary.RunsCompleted = Math.Max(0, GetInt(root, "runsCompleted"));
            summary.Victories = Math.Max(0, GetInt(root, "victories"));

            if (TryGetObject(root, "career", out JsonElement careerEl))
            {
                int tier = GetInt(careerEl, "localRankTier", 0);
                int division = GetInt(careerEl, "localRankDivision", 5);
                int points = GetInt(careerEl, "localRankPoints", 0);
                int rating = GetInt(careerEl, "localRankRating", 1000);
                summary.RankLabel = FormatRankLabel(tier, division, points, rating);
            }

            if (TryGetObject(root, "activeRun", out JsonElement runEl))
            {
                string runId = GetString(runEl, "runId");
                int day = GetInt(runEl, "day", 0);
                int runWins = GetInt(runEl, "victories", 0);
                if (!string.IsNullOrWhiteSpace(runId) || day > 0)
                {
                    summary.ActiveRunSummary = day > 0
                        ? $"第 {day} 天（{runWins} 胜）"
                        : "有进行中的对局";
                }
            }
        }
        catch
        {
            // 提取摘要失败不影响主上传流程
        }

        return summary;
    }

    private async Task<CloudSaveStatusResult> FetchStatusWithSessionAsync(
        CloudSaveSession session,
        bool allowRefresh,
        CancellationToken ct)
    {
        string statusUrl = $"{session.CloudServerBase}/api/oss/cloud-save/status";
        try
        {
            var res = await SendAuthedJsonAsync(session, HttpMethod.Get, statusUrl, jsonBody: null, allowRefresh, ct);
            if (res.AuthExpired)
            {
                return new CloudSaveStatusResult
                {
                    Ok = false,
                    AuthExpired = true,
                    Message = "登录状态已过期，请重新输入账号和密码登录。"
                };
            }

            if (res.StatusCode == HttpStatusCode.NotFound || res.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new CloudSaveStatusResult
                {
                    Ok = false,
                    Enabled = false,
                    Message = "当前服务器暂未开启云存档功能，请稍后再试，或使用「导出存档」手动备份。"
                };
            }

            if (!res.IsSuccess)
            {
                string reason = SanitizeFriendlyServerError(TryExtractServerError(res.Body));
                return new CloudSaveStatusResult
                {
                    Ok = false,
                    Message = string.IsNullOrWhiteSpace(reason) ? "获取云存档状态失败，请稍后重试。" : reason
                };
            }

            using JsonDocument doc = JsonDocument.Parse(res.Body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new CloudSaveStatusResult { Ok = false, Message = "云端返回的数据格式异常，请稍后重试。" };
            }

            if (TryGetBool(root, "enabled", out bool enabled) && !enabled)
            {
                return new CloudSaveStatusResult
                {
                    Ok = false,
                    Enabled = false,
                    Message = "当前服务器暂未开启云存档功能，请稍后再试，或使用「导出存档」手动备份。"
                };
            }

            if (TryGetBool(root, "ok", out bool ok) && !ok)
            {
                string reason = SanitizeFriendlyServerError(TryExtractServerError(res.Body));
                return new CloudSaveStatusResult
                {
                    Ok = false,
                    Message = string.IsNullOrWhiteSpace(reason) ? "获取云存档状态失败，请稍后重试。" : reason
                };
            }

            string user = FirstNonEmpty(GetString(root, "username"), session.Username);
            long maxBytes = GetLong(root, "maxBytes", "transferMaxBytes");
            CloudSaveSlotInfo? latest = TryGetObject(root, "latest", out JsonElement latestEl)
                ? ParseSlotInfo(latestEl)
                : (TryGetObject(root, "latestSlot", out JsonElement latestSlotEl) ? ParseSlotInfo(latestSlotEl) : null);
            CloudSaveSlotInfo? previous = TryGetObject(root, "previous", out JsonElement prevEl)
                ? ParseSlotInfo(prevEl)
                : (TryGetObject(root, "previousSlot", out JsonElement prevSlotEl) ? ParseSlotInfo(prevSlotEl) : null);

            return new CloudSaveStatusResult
            {
                Ok = true,
                Enabled = true,
                Username = user,
                MaxBytes = maxBytes,
                Latest = latest,
                Previous = previous,
                Message = latest != null ? "已获取云端存档信息。" : "云端暂无存档。"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new CloudSaveStatusResult
            {
                Ok = false,
                Message = "无法连接云存档服务器，请检查网络后重试。"
            };
        }
    }

    private sealed record AuthedHttpResponse(bool IsSuccess, HttpStatusCode StatusCode, string Body, bool AuthExpired);

    private async Task<AuthedHttpResponse> SendAuthedJsonAsync(
        CloudSaveSession session,
        HttpMethod method,
        string url,
        string? jsonBody,
        bool allowRefresh,
        CancellationToken ct)
    {
        (bool isSuccess, HttpStatusCode code, string body) = await SendSingleAuthedRequestAsync(session, method, url, jsonBody, ct);
        if (code != HttpStatusCode.Unauthorized)
        {
            return new AuthedHttpResponse(isSuccess, code, body, AuthExpired: false);
        }

        if (!allowRefresh || string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            return new AuthedHttpResponse(false, code, body, AuthExpired: true);
        }

        // 自动静默刷新凭证并重试一次
        bool refreshed = await TryRefreshSessionAsync(session, ct);
        if (!refreshed)
        {
            return new AuthedHttpResponse(false, HttpStatusCode.Unauthorized, body, AuthExpired: true);
        }

        (bool retrySuccess, HttpStatusCode retryCode, string retryBody) = await SendSingleAuthedRequestAsync(session, method, url, jsonBody, ct);
        return new AuthedHttpResponse(retrySuccess, retryCode, retryBody, AuthExpired: retryCode == HttpStatusCode.Unauthorized);
    }

    private async Task<(bool IsSuccess, HttpStatusCode StatusCode, string Body)> SendSingleAuthedRequestAsync(
        CloudSaveSession session,
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        req.Headers.TryAddWithoutValidation("X-Client-Kind", "hub");
        if (!string.IsNullOrWhiteSpace(session.DeviceId))
        {
            req.Headers.TryAddWithoutValidation("X-Device-Id", session.DeviceId);
        }
        if (jsonBody != null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.IsSuccessStatusCode, resp.StatusCode, body);
    }

    private async Task<bool> TryRefreshSessionAsync(CloudSaveSession session, CancellationToken ct)
    {
        string tokenBefore = session.AccessToken;
        await _refreshLock.WaitAsync(ct);
        try
        {
            // 若并发请求已刷新了本地会话，直接复用最新凭证避免重复轮换失效
            CloudSaveSession? latestStored = TryLoadSession();
            if (latestStored != null &&
                string.Equals(latestStored.Username, session.Username, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(latestStored.AccessToken) &&
                !string.Equals(latestStored.AccessToken, tokenBefore, StringComparison.Ordinal))
            {
                session.AccessToken = latestStored.AccessToken;
                session.RefreshToken = latestStored.RefreshToken;
                return true;
            }

            string refreshUrl = $"{session.CloudServerBase}/api/auth/refreshtokens";
            var payload = new
            {
                refreshToken = session.RefreshToken,
                clientKind = "hub",
                deviceId = session.DeviceId
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, refreshUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("X-Client-Kind", "hub");
            if (!string.IsNullOrWhiteSpace(session.DeviceId))
            {
                req.Headers.TryAddWithoutValidation("X-Device-Id", session.DeviceId);
            }

            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!TryExtractTokens(body, out string newAccess, out string newRefresh))
            {
                return false;
            }

            session.AccessToken = newAccess;
            if (!string.IsNullOrWhiteSpace(newRefresh))
            {
                session.RefreshToken = newRefresh;
            }
            SaveSession(session);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<bool> PutEncryptedStreamWithRetryAsync(
        string encFilePath,
        long encSize,
        string uploadUrl,
        Dictionary<string, string> extraHeaders,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                (bool ok, bool retryable) = await PutEncryptedStreamCoreAsync(encFilePath, encSize, uploadUrl, extraHeaders, ct);
                if (ok) return true;
                if (!retryable || attempt == 1) return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (attempt == 1) return false;
            }

            await Task.Delay(500, ct);
        }
        return false;
    }

    private async Task<(bool Ok, bool Retryable)> PutEncryptedStreamCoreAsync(
        string encFilePath,
        long encSize,
        string uploadUrl,
        Dictionary<string, string> extraHeaders,
        CancellationToken ct)
    {
        await using var encStream = new FileStream(encFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var putReq = new HttpRequestMessage(HttpMethod.Put, uploadUrl);
        var streamContent = new StreamContent(encStream, 81920);

        string contentType = "application/octet-stream";
        if (extraHeaders.TryGetValue("Content-Type", out string? signedContentType) &&
            !string.IsNullOrWhiteSpace(signedContentType))
        {
            contentType = signedContentType.Trim();
        }

        streamContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsedMediaType)
            ? parsedMediaType
            : new MediaTypeHeaderValue("application/octet-stream");
        streamContent.Headers.ContentLength = encSize;
        putReq.Content = streamContent;

        foreach (var kv in extraHeaders)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) ||
                string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ContentHeaderNames.Contains(kv.Key))
            {
                streamContent.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            else
            {
                putReq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        using HttpResponseMessage putResp = await _http.SendAsync(putReq, ct);
        if (putResp.IsSuccessStatusCode)
            return (true, false);

        int code = (int)putResp.StatusCode;
        bool retryable = code >= 500 || putResp.StatusCode == HttpStatusCode.RequestTimeout;
        return (false, retryable);
    }

    private static bool IsSameDevice(CloudSaveSlotInfo latest, CloudSaveSession session)
    {
        if (!string.IsNullOrWhiteSpace(latest.DeviceLabel) && !string.IsNullOrWhiteSpace(session.DeviceLabel))
        {
            return string.Equals(latest.DeviceLabel.Trim(), session.DeviceLabel.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        if (!string.IsNullOrWhiteSpace(latest.DeviceId) && !string.IsNullOrWhiteSpace(session.DeviceId))
        {
            return string.Equals(latest.DeviceId.Trim(), session.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool IsConflictResponse(HttpStatusCode statusCode, string body)
    {
        if (statusCode == HttpStatusCode.Conflict)
            return true;

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string code = GetString(doc.RootElement, "code");
                    if (string.Equals(code, "CONFLICT_NEWER_CLOUD", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static void ParseConflictSlots(string body, out CloudSaveSlotInfo? latest, out CloudSaveSlotInfo? previous)
    {
        latest = null;
        previous = null;
        if (string.IsNullOrWhiteSpace(body)) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (TryGetObject(root, "latest", out JsonElement latestEl) ||
                TryGetObject(root, "currentLatest", out latestEl) ||
                TryGetObject(root, "cloudLatest", out latestEl))
            {
                latest = ParseSlotInfo(latestEl);
            }
            if (TryGetObject(root, "previous", out JsonElement prevEl))
            {
                previous = ParseSlotInfo(prevEl);
            }
        }
        catch { }
    }

    private static bool TryParseUploadInitResponse(
        string json,
        out string uploadToken,
        out string objectKey,
        out string uploadUrl,
        out long revision,
        Dictionary<string, string> headers)
    {
        uploadToken = string.Empty;
        objectKey = string.Empty;
        uploadUrl = string.Empty;
        revision = 0;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (TryGetBool(root, "ok", out bool ok) && !ok) return false;

            // 优先匹配服务端真实字段 uploadToken，兼顾历史别名
            uploadToken = FirstNonEmpty(
                GetString(root, "uploadToken"),
                GetString(root, "uploadId"),
                GetString(root, "draftId"),
                GetString(root, "pendingId"),
                GetString(root, "commitToken"));
            objectKey = GetString(root, "objectKey");
            uploadUrl = FirstNonEmpty(GetString(root, "uploadUrl"), GetString(root, "putUrl"), GetString(root, "url"));
            revision = GetLong(root, "nextRevision", "revision", "targetRevision");

            if (string.IsNullOrWhiteSpace(uploadToken))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(uploadUrl) ||
                !Uri.TryCreate(uploadUrl, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }

            if ((TryGetObject(root, "headers", out JsonElement hdrEl) ||
                 TryGetObject(root, "uploadHeaders", out hdrEl)) &&
                hdrEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in hdrEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Name))
                    {
                        headers[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ParseCommitResponse(
        string json,
        long fallbackRevision,
        out CloudSaveSlotInfo? latest,
        out CloudSaveSlotInfo? previous,
        out long committedRevision)
    {
        latest = null;
        previous = null;
        committedRevision = fallbackRevision;

        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (TryGetObject(root, "latest", out JsonElement latestEl))
            {
                latest = ParseSlotInfo(latestEl);
            }
            if (TryGetObject(root, "previous", out JsonElement prevEl))
            {
                previous = ParseSlotInfo(prevEl);
            }

            long topRev = GetLong(root, "revision", "newRevision");
            if (latest != null && latest.Revision > 0)
            {
                committedRevision = latest.Revision;
            }
            else if (topRev > 0)
            {
                committedRevision = topRev;
            }
        }
        catch { }
    }

    private static bool TryParseDownloadMetaResponse(
        string json,
        out string downloadUrl,
        out string sha256Hex,
        out CloudSaveSlotInfo? slotInfo)
    {
        downloadUrl = string.Empty;
        sha256Hex = string.Empty;
        slotInfo = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (TryGetBool(root, "ok", out bool ok) && !ok) return false;

            downloadUrl = FirstNonEmpty(GetString(root, "downloadUrl"), GetString(root, "getUrl"), GetString(root, "url"));
            sha256Hex = FirstNonEmpty(GetString(root, "sha256Hex"), GetString(root, "sha256"));

            if (TryGetObject(root, "metadata", out JsonElement metaEl) ||
                TryGetObject(root, "slotInfo", out metaEl) ||
                TryGetObject(root, "record", out metaEl))
            {
                slotInfo = ParseSlotInfo(metaEl);
            }
            else
            {
                slotInfo = ParseSlotInfo(root);
            }

            if (string.IsNullOrWhiteSpace(sha256Hex) && slotInfo != null)
            {
                sha256Hex = slotInfo.Sha256Hex;
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) ||
                !Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static CloudSaveSlotInfo ParseSlotInfo(JsonElement obj)
    {
        var summary = new CloudSaveSummary();
        JsonElement summarySource = TryGetObject(obj, "summary", out JsonElement nestedSummary) ? nestedSummary : obj;
        summary.RunsCompleted = Math.Max(0, GetInt(summarySource, "runsCompleted"));
        summary.Victories = Math.Max(0, GetInt(summarySource, "victories"));
        summary.RankLabel = GetString(summarySource, "rankLabel");
        summary.ActiveRunSummary = GetString(summarySource, "activeRunSummary");
        summary.HasKnownStats = TryGetObject(obj, "summary", out _) ||
                                summary.RunsCompleted > 0 ||
                                summary.Victories > 0 ||
                                !string.IsNullOrWhiteSpace(summary.RankLabel) ||
                                !string.IsNullOrWhiteSpace(summary.ActiveRunSummary);

        return new CloudSaveSlotInfo
        {
            Revision = GetLong(obj, "revision"),
            // 优先匹配服务端真实字段 savedAtUtc，兼顾历史别名
            UploadedAtUtc = FirstNonEmpty(
                GetString(obj, "savedAtUtc"),
                GetString(obj, "uploadedAtUtc"),
                GetString(obj, "updatedAtUtc"),
                GetString(obj, "createdAtUtc"),
                GetString(obj, "timestampUtc")),
            SizeBytes = GetLong(obj, "sizeBytes", "size"),
            Sha256Hex = FirstNonEmpty(GetString(obj, "sha256Hex"), GetString(obj, "sha256")),
            SourcePlatform = GetString(obj, "sourcePlatform"),
            DeviceId = GetString(obj, "deviceId"),
            DeviceLabel = GetString(obj, "deviceLabel"),
            Summary = summary
        };
    }

    private static bool TryExtractTokens(string json, out string accessToken, out string refreshToken)
    {
        accessToken = string.Empty;
        refreshToken = string.Empty;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            accessToken = FirstNonEmpty(GetString(root, "accessToken"), GetString(root, "token"));
            refreshToken = FirstNonEmpty(GetString(root, "refreshToken"), GetString(root, "alternateRefreshToken"));
            return !string.IsNullOrWhiteSpace(accessToken);
        }
        catch
        {
            return false;
        }
    }

    private static string TryExtractServerError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return FirstNonEmpty(GetString(doc.RootElement, "message"), GetString(doc.RootElement, "error"));
            }
        }
        catch { }
        return string.Empty;
    }

    private static string MapFriendlyCloudSaveError(string? body, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string code = GetString(doc.RootElement, "code").Trim().ToUpperInvariant();
                    string mapped = code switch
                    {
                        "UPLOAD_TOKEN_NOT_FOUND" or "INVALID_UPLOAD_TOKEN" => "本次上传已过期，请重新点击上传。",
                        "SIZE_EXCEEDED" => "当前存档体积超出云端允许上限，请改用「导出存档」手动备份。",
                        "RATE_LIMITED" => "操作过于频繁，请稍等片刻后再试。",
                        "OSS_NOT_CONFIGURED" => "当前服务器暂未开启云存档功能，请稍后再试或使用「导出存档」。",
                        "NO_CLOUD_SAVE" => "云端还没有该版本的存档记录。",
                        _ => string.Empty
                    };
                    if (!string.IsNullOrEmpty(mapped))
                        return mapped;
                }
            }
            catch { }
        }

        string reason = SanitizeFriendlyServerError(TryExtractServerError(body));
        return string.IsNullOrWhiteSpace(reason) ? fallback : reason;
    }

    private static string SanitizeFriendlyServerError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string text = raw.Trim();
        // 避免底层技术名词直接透出到玩家界面
        string[] forbiddenTerms =
        {
            "DPAPI", "PBKDF2", "AES-GCM", "ECDSA", "Pre-signed", "Token",
            "SHA-256", "SHA256", "BZSAVE1", "CAS", "SPKI", "409", "401", "503", "HTTP"
        };
        foreach (string term in forbiddenTerms)
        {
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
        }
        return text;
    }

    private static string FormatRankLabel(int tier, int division, int rankPoints, int rating)
    {
        int clampedTier = Math.Clamp(tier, 0, 4);
        if (clampedTier >= 4)
        {
            return $"传奇 (MMR {Math.Max(0, rating)})";
        }

        string tierZh = clampedTier switch
        {
            0 => "青铜",
            1 => "白银",
            2 => "黄金",
            3 => "钻石",
            _ => "传奇"
        };
        string roman = Math.Clamp(division, 1, 5) switch
        {
            5 => "V",
            4 => "IV",
            3 => "III",
            2 => "II",
            _ => "I"
        };
        int stars = Math.Clamp(rankPoints, 0, 5);
        return $"{tierZh} {roman} ({stars}/5★)";
    }

    private static string BuildDefaultDeviceLabel()
    {
        string machine = (Environment.MachineName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(machine))
            return "PC 电脑";
        if (machine.Length > 36)
            machine = machine[..36];
        return $"PC · {machine}";
    }

    private static CloudSaveSession CloneSession(CloudSaveSession src) => new()
    {
        CloudServerBase = src.CloudServerBase,
        Username = src.Username,
        AccessToken = src.AccessToken,
        RefreshToken = src.RefreshToken,
        CloudSaveSecret = src.CloudSaveSecret,
        LastSyncedRevision = src.LastSyncedRevision,
        LastSyncedAtUtc = src.LastSyncedAtUtc,
        HasLastSyncedSummary = src.HasLastSyncedSummary,
        LastSyncedRunsCompleted = src.LastSyncedRunsCompleted,
        LastSyncedVictories = src.LastSyncedVictories,
        LastSyncedRankLabel = src.LastSyncedRankLabel,
        LastSyncedActiveRunSummary = src.LastSyncedActiveRunSummary,
        DeviceId = src.DeviceId,
        DeviceLabel = src.DeviceLabel
    };

    private static void ZeroUnmanagedBuffer(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        byte[] zeros = new byte[Math.Min(length, 4096)];
        int offset = 0;
        while (offset < length)
        {
            int chunk = Math.Min(zeros.Length, length - offset);
            Marshal.Copy(zeros, 0, IntPtr.Add(ptr, offset), chunk);
            offset += chunk;
        }
    }

    private static void ZeroAndFreeHGlobal(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero) return;
        try
        {
            ZeroUnmanagedBuffer(ptr, length);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static void TryDeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch { }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetObject(JsonElement obj, string name, out JsonElement value)
        => TryGetPropertyIgnoreCase(obj, name, out value) && value.ValueKind == JsonValueKind.Object;

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out JsonElement el))
        {
            if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        }
        value = false;
        return false;
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el))
            return string.Empty;
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? string.Empty;
        if (el.ValueKind == JsonValueKind.Number)
            return el.GetRawText();
        return string.Empty;
    }

    private static int GetInt(JsonElement obj, string name, int defaultValue = 0)
    {
        return TryGetPropertyIgnoreCase(obj, name, out JsonElement el) && el.TryGetInt32(out int v)
            ? v
            : defaultValue;
    }

    private static long GetLong(JsonElement obj, params string[] names)
    {
        foreach (string n in names)
        {
            if (TryGetPropertyIgnoreCase(obj, n, out JsonElement el) && el.TryGetInt64(out long v))
                return v;
        }
        return 0L;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshLock.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
