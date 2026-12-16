using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>
/// 在线更新源解析快照（严禁硬编码真实域名与密钥）。
/// </summary>
public sealed class OssUpdateSourceConfig
{
    public bool IsConfigured { get; init; }
    public string PublicBaseUrl { get; init; } = string.Empty;
    public string ManifestPublicKeyB64 { get; init; } = string.Empty;
    public string Channel { get; init; } = "stable";
    public string SourceHint { get; init; } = string.Empty;
}

/// <summary>
/// 在线更新清单中的单个资产描述（整包 / 启动器 / 共享资产）。
/// </summary>
public sealed class OssReleaseAssetInfo
{
    public string Url { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string FileName { get; init; } = string.Empty;
}

/// <summary>
/// 在线增量更新单文件条目。
/// </summary>
public sealed class OssDeltaFileEntry
{
    public string RelativePath { get; init; } = string.Empty;
    public string TargetScope { get; init; } = "game";
    public string Url { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public bool Required { get; init; } = true;
    public string LocalPath { get; set; } = string.Empty;
    public string LocalSha256 { get; set; } = string.Empty;
    public bool NeedsUpdate { get; set; }
    public bool IsProtectedUserFile { get; set; }
}

/// <summary>
/// 清单中的 PC 端发布节点。
/// </summary>
public sealed class OssPcReleaseSection
{
    public OssReleaseAssetInfo? FullPackage { get; init; }
    public OssReleaseAssetInfo? HubExecutable { get; init; }
    public List<OssDeltaFileEntry> DeltaFiles { get; init; } = new();
}

/// <summary>
/// 清单中的跨端共享资产节点。
/// </summary>
public sealed class OssSharedAssetsSection
{
    public OssReleaseAssetInfo? GhostPool { get; init; }
    public OssReleaseAssetInfo? GameData { get; init; }
}

/// <summary>
/// 在线更新发布清单（schemaVersion = 1）。
/// </summary>
public sealed class OssReleaseManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string Version { get; init; } = string.Empty;
    public string PublishedAtUtc { get; init; } = string.Empty;
    public string ReleaseNotesZh { get; init; } = string.Empty;
    public string MinHubVersion { get; init; } = string.Empty;
    public OssPcReleaseSection Pc { get; init; } = new();
    public OssSharedAssetsSection SharedAssets { get; init; } = new();
}

/// <summary>
/// 检查在线更新的结果快照。
/// </summary>
public sealed class OssUpdateCheckResult
{
    public bool Success { get; init; }
    public bool IsConfigured { get; init; }
    public bool SignatureVerified { get; init; }
    public bool HasUpdate { get; init; }
    public bool VersionChanged { get; init; }
    public string CurrentVersion { get; init; } = LauncherConstants.HubVersion;
    public string LatestVersion { get; init; } = string.Empty;
    public string MinHubVersion { get; init; } = string.Empty;
    public bool HubUpgradeRequired { get; init; }
    public string ReleaseNotesZh { get; init; } = string.Empty;
    public OssReleaseManifest? Manifest { get; init; }
    public List<OssDeltaFileEntry> ChangedFiles { get; init; } = new();
    public int SkippedUpToDateCount { get; init; }
    public int SkippedProtectedCount { get; init; }
    public long TotalDownloadBytes { get; init; }
    public string Message { get; init; } = string.Empty;
    public OssUpdateSourceConfig? SourceConfig { get; init; }
}

/// <summary>
/// 增量更新下载与应用进度。
/// </summary>
public sealed class OssDeltaApplyProgress
{
    public int Percent { get; init; }
    public string Stage { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int CurrentFileIndex { get; init; }
    public int TotalFiles { get; init; }
    public long BytesDownloaded { get; init; }
    public long TotalBytes { get; init; }
}

/// <summary>
/// 增量更新执行结果。
/// </summary>
public sealed class OssDeltaApplyResult
{
    public bool Success { get; init; }
    public bool BlockedByRunningGame { get; init; }
    public bool RequiresHubRestart { get; init; }
    public string HubSwapScriptPath { get; init; } = string.Empty;
    public string HubStagedExePath { get; init; } = string.Empty;
    public int UpdatedFilesCount { get; init; }
    public int SkippedProtectedCount { get; init; }
    public long DownloadedBytes { get; init; }
    public List<string> UpdatedPaths { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// PC 端在线增量更新服务：
/// 1. 优先从服务端 /api/oss/config（3s 短超时）解析更新源，失败静默降级至 HubPresetConfig / 程序集构建期元数据；
/// 2. 支持 P-256 签名强制核验 latest.json 与 latest.json.sig，验签不通过立即拒收；
/// 3. 按 SHA-256 计算增量变更清单，流式下载校验后通过 AtomicFileWriter 原子落盘，严格保护用户存档与配置；
/// 4. 更新 BazaarHub.exe 自身时落盘至 _update_staging/BazaarHub.new.exe 并生成原子换壳脚本平滑重启。
/// </summary>
public sealed class OssOnlineUpdateService : IDisposable
{
    public const long MaxManifestBytes = 4L * 1024 * 1024;
    public const long MaxSignatureBytes = 64L * 1024;
    public const long MaxSingleDeltaFileBytes = 512L * 1024 * 1024;
    public const string UpdateStagingFolderName = "_update_staging";
    public const string StagedHubExeFileName = "BazaarHub.new.exe";
    public const string HubSwapScriptFileName = "apply_hub_update.cmd";
    public const string GhostPoolJsonlFileName = "ghost_pool_balanced.jsonl";
    public const string GhostPoolGzipFileName = "ghost_pool_balanced.jsonl.gz";

    private static readonly TimeSpan ConfigProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "player-name.txt",
        "game-dir.txt",
        "hub-settings.json",
        "hub-presets.json",
        "mods_state.json"
    };

    private static readonly string[] ProtectedDirPrefixes =
    {
        "state/",
        "server/state/",
        "save-snapshots/",
        "_bazaarhubbackups/",
        "_bazaarhubstaging/",
        "_update_staging/"
    };

    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public OssOnlineUpdateService(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsClient = false;
        }
        else
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"BazaarHub/{LauncherConstants.HubVersion}");
            _ownsClient = true;
        }
    }

    /// <summary>
    /// 强制验签方法：验证 latest.json 原始字节与其 Base64 签名是否由指定公钥（X.509 SPKI DER Base64）签发。
    /// 任何格式异常、空输入或签名不匹配均返回 false。
    /// </summary>
    public static bool VerifyManifestSignature(byte[] manifestBytes, string signatureBase64, string publicKeySpkiBase64)
    {
        if (manifestBytes == null || manifestBytes.Length == 0)
            return false;
        if (string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(publicKeySpkiBase64))
            return false;

        try
        {
            string cleanPubKey = NormalizeBase64Payload(publicKeySpkiBase64);
            string cleanSig = NormalizeSignatureText(signatureBase64);
            if (string.IsNullOrEmpty(cleanPubKey) || string.IsNullOrEmpty(cleanSig))
                return false;

            byte[] spkiDer = Convert.FromBase64String(cleanPubKey);
            byte[] sigDer = Convert.FromBase64String(cleanSig);
            if (spkiDer.Length == 0 || sigDer.Length == 0)
                return false;

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spkiDer, out _);
            return ecdsa.VerifyData(
                manifestBytes,
                sigDer,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断相对路径是否命中用户配置/存档硬保护名单（严禁更新覆盖 .cfg / bazaar.db* / player-name.txt / 用户状态目录）。
    /// </summary>
    public static bool IsProtectedUserPath(string? relativePath, string? targetScope = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return true;

        string norm = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(norm))
            return true;

        if (UpdateSyncService.IsProtectedClientUserFile(norm))
            return true;

        if (norm.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            return true;

        string fileName = Path.GetFileName(norm);
        if (ProtectedFileNames.Contains(fileName))
            return true;

        if (fileName.StartsWith("bazaar.db", StringComparison.OrdinalIgnoreCase))
            return true;

        string lower = norm.ToLowerInvariant();
        foreach (string prefix in ProtectedDirPrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal) ||
                lower.Contains("/" + prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // 防止更新直接覆写用户存档备份目录
        if (lower.EndsWith(".bazaarsave.zip", StringComparison.Ordinal))
            return true;

        _ = targetScope;
        return false;
    }

    /// <summary>
    /// 解析在线更新源：
    /// 1. 优先尝试 GET {serverBase}/api/oss/config（3s 短超时，失败静默降级）；
    /// 2. 其次读取 HubPresetConfig 与程序集内嵌元数据；
    /// 3. 均为空时返回 IsConfigured = false。
    /// </summary>
    public async Task<OssUpdateSourceConfig> ResolveUpdateSourceAsync(
        string? serverBase,
        HubPresetConfig? preset = null,
        string? explicitPublicBaseUrl = null,
        string? explicitPublicKeyB64 = null,
        CancellationToken cancellationToken = default)
    {
        HubPresetConfig activePreset = preset ?? HubPresetRegistry.Current;

        string fallbackBaseUrl = !string.IsNullOrWhiteSpace(activePreset.OssPublicBaseUrl)
            ? NormalizeHttpUrl(activePreset.OssPublicBaseUrl)
            : NormalizeHttpUrl(HubPresetLoader.ReadEmbeddedDefaultOssPublicUrl());
        string fallbackPubKey = !string.IsNullOrWhiteSpace(activePreset.OssManifestPublicKeyB64)
            ? activePreset.OssManifestPublicKeyB64.Trim()
            : HubPresetLoader.ReadEmbeddedOssManifestPublicKeyB64();

        if (!string.IsNullOrWhiteSpace(explicitPublicBaseUrl))
        {
            string explicitNorm = NormalizeHttpUrl(explicitPublicBaseUrl);
            if (!string.IsNullOrEmpty(explicitNorm))
            {
                return new OssUpdateSourceConfig
                {
                    IsConfigured = true,
                    PublicBaseUrl = explicitNorm,
                    ManifestPublicKeyB64 = !string.IsNullOrWhiteSpace(explicitPublicKeyB64)
                        ? explicitPublicKeyB64.Trim()
                        : fallbackPubKey,
                    Channel = "stable",
                    SourceHint = "指定更新源"
                };
            }
        }

        string normalizedServer = NormalizeHttpUrl(serverBase);
        if (!string.IsNullOrEmpty(normalizedServer))
        {
            OssUpdateSourceConfig? remoteCfg = await TryFetchServerOssConfigAsync(
                normalizedServer,
                fallbackPubKey,
                cancellationToken);
            if (remoteCfg != null && remoteCfg.IsConfigured)
            {
                return remoteCfg;
            }
        }

        if (!string.IsNullOrEmpty(fallbackBaseUrl))
        {
            return new OssUpdateSourceConfig
            {
                IsConfigured = true,
                PublicBaseUrl = fallbackBaseUrl,
                ManifestPublicKeyB64 = fallbackPubKey,
                Channel = "stable",
                SourceHint = "内置更新源"
            };
        }

        return new OssUpdateSourceConfig
        {
            IsConfigured = false,
            PublicBaseUrl = string.Empty,
            ManifestPublicKeyB64 = fallbackPubKey,
            Channel = "stable",
            SourceHint = "未配置"
        };
    }

    /// <summary>
    /// 检查在线更新，完成清单拉取、签名校验与本地文件增量差异计算。
    /// </summary>
    public async Task<OssUpdateCheckResult> CheckForUpdatesAsync(
        string? serverBase,
        string? gameDir,
        string? hubDir = null,
        HubPresetConfig? preset = null,
        CancellationToken cancellationToken = default,
        string? explicitPublicBaseUrl = null,
        string? explicitPublicKeyB64 = null,
        string? currentVersionOverride = null)
    {
        string currentVersion = string.IsNullOrWhiteSpace(currentVersionOverride)
            ? LauncherConstants.HubVersion
            : currentVersionOverride.Trim();
        (string effectiveHubExeDir, string effectivePackageRootDir) = ResolveHubLayoutDirectories(hubDir);

        OssUpdateSourceConfig source = await ResolveUpdateSourceAsync(
            serverBase,
            preset,
            explicitPublicBaseUrl,
            explicitPublicKeyB64,
            cancellationToken);

        if (!source.IsConfigured || string.IsNullOrWhiteSpace(source.PublicBaseUrl))
        {
            return new OssUpdateCheckResult
            {
                Success = true,
                IsConfigured = false,
                HasUpdate = false,
                CurrentVersion = currentVersion,
                Message = "当前暂未开启在线更新源，请留意群内新版安装包。",
                SourceConfig = source
            };
        }

        string channel = string.IsNullOrWhiteSpace(source.Channel) ? "stable" : source.Channel.Trim();
        string manifestUrl = $"{source.PublicBaseUrl.TrimEnd('/')}/public/releases/{Uri.EscapeDataString(channel)}/latest.json";
        string sigUrl = $"{source.PublicBaseUrl.TrimEnd('/')}/public/releases/{Uri.EscapeDataString(channel)}/latest.json.sig";

        byte[] manifestBytes;
        try
        {
            using var resp = await _http.GetAsync(manifestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new OssUpdateCheckResult
                {
                    Success = false,
                    IsConfigured = true,
                    CurrentVersion = currentVersion,
                    Message = "暂时没有获取到更新清单，请稍后再试或留意群内新版安装包。",
                    SourceConfig = source
                };
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new OssUpdateCheckResult
                {
                    Success = false,
                    IsConfigured = true,
                    CurrentVersion = currentVersion,
                    Message = $"检查更新失败（服务器返回状态 {(int)resp.StatusCode}），请稍后重试。",
                    SourceConfig = source
                };
            }

            manifestBytes = await SafePathAndZipGuard.ReadHttpContentWithLimitAsync(
                resp.Content,
                MaxManifestBytes,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OssUpdateCheckResult
            {
                Success = false,
                IsConfigured = true,
                CurrentVersion = currentVersion,
                Message = $"无法连接更新服务器，请检查网络后重试（{ex.Message}）。",
                SourceConfig = source
            };
        }

        // 若配置了清单校验公钥，必须强校验 latest.json.sig，失败立即拒收
        bool signatureVerified = false;
        if (!string.IsNullOrWhiteSpace(source.ManifestPublicKeyB64))
        {
            string sigText;
            try
            {
                using var sigResp = await _http.GetAsync(sigUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!sigResp.IsSuccessStatusCode)
                {
                    return new OssUpdateCheckResult
                    {
                        Success = false,
                        IsConfigured = true,
                        SignatureVerified = false,
                        CurrentVersion = currentVersion,
                        Message = "未能获取更新校验文件，为保障安全已取消本次更新，请稍后再试。",
                        SourceConfig = source
                    };
                }

                byte[] sigRaw = await SafePathAndZipGuard.ReadHttpContentWithLimitAsync(
                    sigResp.Content,
                    MaxSignatureBytes,
                    cancellationToken);
                sigText = Encoding.UTF8.GetString(sigRaw).Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return new OssUpdateCheckResult
                {
                    Success = false,
                    IsConfigured = true,
                    SignatureVerified = false,
                    CurrentVersion = currentVersion,
                    Message = "无法下载更新校验文件，为保障安全已取消本次更新，请稍后重试。",
                    SourceConfig = source
                };
            }

            if (!VerifyManifestSignature(manifestBytes, sigText, source.ManifestPublicKeyB64))
            {
                return new OssUpdateCheckResult
                {
                    Success = false,
                    IsConfigured = true,
                    SignatureVerified = false,
                    CurrentVersion = currentVersion,
                    Message = "更新清单校验未通过，为保护文件安全已拦截本次更新，请留意群内新版安装包。",
                    SourceConfig = source
                };
            }

            signatureVerified = true;
        }

        OssReleaseManifest manifest;
        try
        {
            manifest = ParseManifest(manifestBytes, source.PublicBaseUrl);
        }
        catch (Exception ex)
        {
            return new OssUpdateCheckResult
            {
                Success = false,
                IsConfigured = true,
                SignatureVerified = signatureVerified,
                CurrentVersion = currentVersion,
                Message = $"更新清单内容格式异常，无法解析（{ex.Message}）。",
                SourceConfig = source
            };
        }

        // 构造完整待比对增量列表（若 hubExecutable 未出现在 deltaFiles 中则自动补齐）
        var candidates = new List<OssDeltaFileEntry>(manifest.Pc.DeltaFiles);
        if (manifest.Pc.HubExecutable != null &&
            !string.IsNullOrWhiteSpace(manifest.Pc.HubExecutable.Url) &&
            !candidates.Any(f =>
                string.Equals(f.TargetScope, "hub", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(f.RelativePath), "BazaarHub.exe", StringComparison.OrdinalIgnoreCase)))
        {
            string hubExeName = string.IsNullOrWhiteSpace(manifest.Pc.HubExecutable.FileName)
                ? "BazaarHub.exe"
                : Path.GetFileName(manifest.Pc.HubExecutable.FileName);
            candidates.Add(new OssDeltaFileEntry
            {
                RelativePath = hubExeName,
                TargetScope = "hub",
                Url = manifest.Pc.HubExecutable.Url,
                Sha256 = manifest.Pc.HubExecutable.Sha256,
                SizeBytes = manifest.Pc.HubExecutable.SizeBytes,
                Required = true
            });
        }

        bool hasValidGameDir = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir);
        var changedFiles = new List<OssDeltaFileEntry>();
        int skippedUpToDate = 0;
        int skippedProtected = 0;
        long totalBytes = 0;

        foreach (OssDeltaFileEntry entry in candidates)
        {
            string scope = NormalizeTargetScope(entry.TargetScope);
            string baseDir = scope == "hub"
                ? ResolveHubEntryBaseDirectory(entry.RelativePath, effectiveHubExeDir, effectivePackageRootDir)
                : (gameDir ?? string.Empty);

            if (IsProtectedUserPath(entry.RelativePath, scope))
            {
                entry.IsProtectedUserFile = true;
                entry.NeedsUpdate = false;
                skippedProtected++;
                continue;
            }

            // 提前拦截目录穿越条目
            string targetFullPath;
            try
            {
                string checkRoot = !string.IsNullOrWhiteSpace(baseDir) ? baseDir : effectiveHubExeDir;
                targetFullPath = SafePathAndZipGuard.ResolveSafeChildPath(checkRoot, entry.RelativePath);
            }
            catch
            {
                entry.IsProtectedUserFile = true;
                entry.NeedsUpdate = false;
                skippedProtected++;
                continue;
            }

            if (scope == "game" && !hasValidGameDir)
            {
                entry.LocalPath = string.Empty;
                entry.LocalSha256 = string.Empty;
                entry.NeedsUpdate = true;
                changedFiles.Add(entry);
                if (entry.SizeBytes > 0) totalBytes += entry.SizeBytes;
                continue;
            }

            entry.LocalPath = targetFullPath;
            string localSha = File.Exists(targetFullPath)
                ? UpdateSyncService.ComputeFileSha256(targetFullPath)
                : string.Empty;
            entry.LocalSha256 = localSha;

            string expectedSha = UpdateSyncService.NormalizeSha256(entry.Sha256);
            bool upToDate = File.Exists(targetFullPath) &&
                            !string.IsNullOrEmpty(expectedSha) &&
                            string.Equals(localSha, expectedSha, StringComparison.OrdinalIgnoreCase);

            if (upToDate)
            {
                entry.NeedsUpdate = false;
                skippedUpToDate++;
            }
            else
            {
                entry.NeedsUpdate = true;
                changedFiles.Add(entry);
                if (entry.SizeBytes > 0) totalBytes += entry.SizeBytes;
            }
        }

        bool versionChanged = !string.IsNullOrWhiteSpace(manifest.Version) &&
                              SemVerComparer.IsGreaterThan(manifest.Version, currentVersion);
        bool hubUpgradeRequired = !string.IsNullOrWhiteSpace(manifest.MinHubVersion) &&
                                  SemVerComparer.IsLessThan(currentVersion, manifest.MinHubVersion);
        bool hasUpdate = versionChanged || changedFiles.Count > 0;

        string latestDisplay = string.IsNullOrWhiteSpace(manifest.Version)
            ? currentVersion
            : SemVerComparer.FormatDisplayVersion(manifest.Version);
        string currentDisplay = SemVerComparer.FormatDisplayVersion(currentVersion);

        string summaryMsg = hasUpdate
            ? (changedFiles.Count > 0
                ? $"发现新版本 v{latestDisplay}（当前 v{currentDisplay}），共 {changedFiles.Count} 个文件需要更新（约 {UpdateSyncService.FormatBytes(totalBytes)}）。"
                : $"发现新版本 v{latestDisplay}（当前 v{currentDisplay}）。")
            : $"当前已是最新版本（v{currentDisplay}），无需更新。";

        return new OssUpdateCheckResult
        {
            Success = true,
            IsConfigured = true,
            SignatureVerified = signatureVerified,
            HasUpdate = hasUpdate,
            VersionChanged = versionChanged,
            CurrentVersion = currentDisplay,
            LatestVersion = latestDisplay,
            MinHubVersion = manifest.MinHubVersion,
            HubUpgradeRequired = hubUpgradeRequired,
            ReleaseNotesZh = manifest.ReleaseNotesZh,
            Manifest = manifest,
            ChangedFiles = changedFiles,
            SkippedUpToDateCount = skippedUpToDate,
            SkippedProtectedCount = skippedProtected,
            TotalDownloadBytes = totalBytes,
            Message = summaryMsg,
            SourceConfig = source
        };
    }

    /// <summary>
    /// 流式下载并原子应用增量更新文件：
    /// - 严格拦截目录穿越与受保护用户文件；
    /// - 涉及游戏目录 DLL/核心文件且游戏运行中时提前友好拦截；
    /// - 逐文件校验 SHA-256，全部校验通过后才原子替换；
    /// - 更新 BazaarHub.exe 本身时写入 _update_staging/BazaarHub.new.exe 并生成原子换壳 .cmd 脚本。
    /// </summary>
    public async Task<OssDeltaApplyResult> ApplyDeltaUpdateAsync(
        OssUpdateCheckResult checkResult,
        string? gameDir,
        string? hubDir = null,
        IProgress<OssDeltaApplyProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        Func<bool>? isGameRunningProbe = null,
        Func<CancellationToken, Task>? beforeCommitHubFilesAsync = null)
    {
        if (checkResult == null || !checkResult.Success)
        {
            return new OssDeltaApplyResult
            {
                Success = false,
                Message = checkResult?.Message ?? "更新检查结果无效，请重新检查更新。"
            };
        }

        (string effectiveHubExeDir, string effectivePackageRootDir) = ResolveHubLayoutDirectories(hubDir);

        var actionable = new List<(OssDeltaFileEntry Entry, string Scope, string TargetFullPath)>();
        var warnings = new List<string>();
        int skippedProtected = 0;

        foreach (OssDeltaFileEntry entry in checkResult.ChangedFiles)
        {
            string scope = NormalizeTargetScope(entry.TargetScope);
            if (IsProtectedUserPath(entry.RelativePath, scope))
            {
                skippedProtected++;
                warnings.Add($"已跳过受保护的用户文件：{entry.RelativePath}");
                continue;
            }

            if (scope == "game" && (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)))
            {
                return new OssDeltaApplyResult
                {
                    Success = false,
                    SkippedProtectedCount = skippedProtected,
                    Message = "本次更新包含游戏目录文件，请先在首页定位有效的《The Bazaar》游戏安装目录后再更新。"
                };
            }

            string rootDir = scope == "hub"
                ? ResolveHubEntryBaseDirectory(entry.RelativePath, effectiveHubExeDir, effectivePackageRootDir)
                : Path.GetFullPath(gameDir!);
            string targetFullPath;
            try
            {
                targetFullPath = SafePathAndZipGuard.ResolveSafeChildPath(rootDir, entry.RelativePath);
            }
            catch (Exception ex)
            {
                return new OssDeltaApplyResult
                {
                    Success = false,
                    SkippedProtectedCount = skippedProtected,
                    Message = $"更新清单包含不安全的文件路径，已中止更新（{ex.Message}）。"
                };
            }

            if (string.IsNullOrWhiteSpace(entry.Url))
            {
                return new OssDeltaApplyResult
                {
                    Success = false,
                    SkippedProtectedCount = skippedProtected,
                    Message = $"文件 {entry.RelativePath} 缺少有效下载地址，无法更新。"
                };
            }

            actionable.Add((entry, scope, targetFullPath));
        }

        if (actionable.Count == 0)
        {
            // 即便所有更新包文件 SHA 已是最新，仍自检一次已落盘的 .jsonl.gz 是否尚未解压到 data\
            EnsureGhostPoolJsonlDecompressed(effectivePackageRootDir, dataDir: null, log: log, force: false);
            return new OssDeltaApplyResult
            {
                Success = true,
                SkippedProtectedCount = skippedProtected,
                Message = "当前文件均已是最新状态，无需下载。"
            };
        }

        // 若涉及游戏目录文件（特别是 DLL/EXE），先提示关闭游戏
        bool touchesGameFiles = actionable.Any(x => x.Scope == "game");
        bool gameRunning = isGameRunningProbe?.Invoke() ?? UpdateSyncService.IsGameProcessRunning();
        if (touchesGameFiles && gameRunning)
        {
            return new OssDeltaApplyResult
            {
                Success = false,
                BlockedByRunningGame = true,
                SkippedProtectedCount = skippedProtected,
                Message = "检测到《The Bazaar》游戏正在运行，请先完全关闭游戏窗口后再点击更新。"
            };
        }

        string tempWorkDir = Path.Combine(Path.GetTempPath(), $"BazaarHub_OnlineUpdate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkDir);

        long expectedTotalBytes = actionable.Sum(x => Math.Max(0L, x.Entry.SizeBytes));
        long downloadedTotalBytes = 0;

        try
        {
            var stagedFiles = new List<(OssDeltaFileEntry Entry, string Scope, string TargetFullPath, string TempFilePath, long WrittenBytes)>();

            // 阶段 1：全部流式下载至临时目录并逐文件校验 SHA-256
            for (int i = 0; i < actionable.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (entry, scope, targetFullPath) = actionable[i];
                string fileLabel = Path.GetFileName(entry.RelativePath);
                string tempFile = Path.Combine(tempWorkDir, $"f_{i:D3}_{Guid.NewGuid():N}.bin");

                log?.Invoke($"[在线更新] 正在下载 ({i + 1}/{actionable.Count})：{entry.RelativePath}");
                long fileBytesBefore = downloadedTotalBytes;

                long written = await DownloadStreamAndVerifySha256Async(
                    entry.Url,
                    tempFile,
                    entry.Sha256,
                    MaxSingleDeltaFileBytes,
                    bytesSoFar =>
                    {
                        long curTotal = fileBytesBefore + bytesSoFar;
                        int pct = expectedTotalBytes > 0
                            ? 5 + (int)Math.Min(75, curTotal * 75.0 / expectedTotalBytes)
                            : 5 + (int)((i + 0.5) * 75.0 / actionable.Count);
                        progress?.Report(new OssDeltaApplyProgress
                        {
                            Percent = Math.Clamp(pct, 5, 80),
                            Stage = "下载更新",
                            Message = $"正在下载 ({i + 1}/{actionable.Count})：{fileLabel}（{UpdateSyncService.FormatBytes(curTotal)}）",
                            CurrentFileIndex = i + 1,
                            TotalFiles = actionable.Count,
                            BytesDownloaded = curTotal,
                            TotalBytes = expectedTotalBytes
                        });
                    },
                    cancellationToken);

                downloadedTotalBytes += written;
                stagedFiles.Add((entry, scope, targetFullPath, tempFile, written));
            }

            // 若包含启动器/内置单机服文件，在正式落盘前通知调用方释放相关进程文件占用
            if (beforeCommitHubFilesAsync != null && stagedFiles.Any(x => x.Scope == "hub"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                log?.Invoke("[在线更新] 正在释放本地单机服文件占用以准备安装更新...");
                progress?.Report(new OssDeltaApplyProgress
                {
                    Percent = 81,
                    Stage = "准备安装",
                    Message = "正在释放本地单机服文件占用...",
                    CurrentFileIndex = 0,
                    TotalFiles = stagedFiles.Count,
                    BytesDownloaded = downloadedTotalBytes,
                    TotalBytes = Math.Max(expectedTotalBytes, downloadedTotalBytes)
                });
                await beforeCommitHubFilesAsync(cancellationToken);
            }

            // 阶段 2：逐文件原子落盘（自身 BazaarHub.exe 走暂存换壳脚本）
            var updatedPaths = new List<string>();
            bool requiresHubRestart = false;
            string hubSwapScriptPath = string.Empty;
            string hubStagedExePath = string.Empty;

            for (int i = 0; i < stagedFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (entry, scope, targetFullPath, tempFile, written) = stagedFiles[i];

                int pct = 82 + (int)((i + 1) * 16.0 / stagedFiles.Count);
                progress?.Report(new OssDeltaApplyProgress
                {
                    Percent = Math.Clamp(pct, 82, 98),
                    Stage = "应用更新",
                    Message = $"正在安装 ({i + 1}/{stagedFiles.Count})：{Path.GetFileName(entry.RelativePath)}",
                    CurrentFileIndex = i + 1,
                    TotalFiles = stagedFiles.Count,
                    BytesDownloaded = downloadedTotalBytes,
                    TotalBytes = Math.Max(expectedTotalBytes, downloadedTotalBytes)
                });

                if (scope == "hub" && IsSelfHubExecutableTarget(entry.RelativePath, targetFullPath))
                {
                    string stagingDir = Path.Combine(effectiveHubExeDir, UpdateStagingFolderName);
                    Directory.CreateDirectory(stagingDir);
                    hubStagedExePath = Path.Combine(stagingDir, StagedHubExeFileName);
                    AtomicFileWriter.CopyFileAtomic(tempFile, hubStagedExePath);

                    string liveExePath = ResolveLiveHubExecutablePath(effectiveHubExeDir, targetFullPath);
                    hubSwapScriptPath = Path.Combine(stagingDir, HubSwapScriptFileName);
                    string scriptContent = BuildAtomicHubSwapCmdScript(
                        Environment.ProcessId,
                        hubStagedExePath,
                        liveExePath);
                    AtomicFileWriter.WriteAllTextAtomic(hubSwapScriptPath, scriptContent, Utf8NoBom);

                    requiresHubRestart = true;
                    updatedPaths.Add(entry.RelativePath);
                    log?.Invoke($"[在线更新] 启动器主程序已暂存就绪，等待重启替换：{hubStagedExePath}");
                }
                else
                {
                    AtomicFileWriter.CopyFileAtomic(tempFile, targetFullPath);
                    updatedPaths.Add(entry.RelativePath);
                    log?.Invoke($"[在线更新] 已更新：{entry.RelativePath}（{UpdateSyncService.FormatBytes(written)}）");

                    // 落盘 ghost_pool_balanced.jsonl.gz 后立即原子流式解压到 data\ghost_pool_balanced.jsonl（保留原 .gz 防下次重下）
                    if (scope == "hub" && IsGhostPoolGzipRelativePath(entry.RelativePath))
                    {
                        string targetJsonl = Path.Combine(effectivePackageRootDir, "data", GhostPoolJsonlFileName);
                        TryDecompressGzipFileAtomic(targetFullPath, targetJsonl, log, force: true);
                    }
                }
            }

            // 兜底自检：若包根目录或 data\ 已存在较新的 ghost_pool_balanced.jsonl.gz 而 data\ghost_pool_balanced.jsonl 缺失或过期，补齐解压
            EnsureGhostPoolJsonlDecompressed(effectivePackageRootDir, dataDir: null, log: log, force: false);

            progress?.Report(new OssDeltaApplyProgress
            {
                Percent = 100,
                Stage = "更新完成",
                Message = requiresHubRestart
                    ? "更新已准备就绪，即将重启启动器完成替换。"
                    : $"更新完成，共更新 {updatedPaths.Count} 个文件。",
                CurrentFileIndex = stagedFiles.Count,
                TotalFiles = stagedFiles.Count,
                BytesDownloaded = downloadedTotalBytes,
                TotalBytes = Math.Max(expectedTotalBytes, downloadedTotalBytes)
            });

            string finalMsg = requiresHubRestart
                ? $"已下载并准备好 {updatedPaths.Count} 个更新文件（{UpdateSyncService.FormatBytes(downloadedTotalBytes)}），需要重启启动器以完成升级。"
                : $"更新完成！已更新 {updatedPaths.Count} 个文件（共 {UpdateSyncService.FormatBytes(downloadedTotalBytes)}）。";

            return new OssDeltaApplyResult
            {
                Success = true,
                RequiresHubRestart = requiresHubRestart,
                HubSwapScriptPath = hubSwapScriptPath,
                HubStagedExePath = hubStagedExePath,
                UpdatedFilesCount = updatedPaths.Count,
                SkippedProtectedCount = skippedProtected,
                DownloadedBytes = downloadedTotalBytes,
                UpdatedPaths = updatedPaths,
                Warnings = warnings,
                Message = finalMsg
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[在线更新] 更新失败：{ex.Message}");
            return new OssDeltaApplyResult
            {
                Success = false,
                SkippedProtectedCount = skippedProtected,
                DownloadedBytes = downloadedTotalBytes,
                Warnings = warnings,
                Message = $"更新未能完成：{ex.Message}"
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempWorkDir))
                {
                    Directory.Delete(tempWorkDir, recursive: true);
                }
            }
            catch
            {
                // 忽略临时下载目录清理占用
            }
        }
    }

    /// <summary>
    /// 后台启动启动器原子换壳脚本（调用方随后立即退出当前进程）。
    /// </summary>
    public static bool LaunchHubSwapScript(string swapScriptPath)
    {
        if (string.IsNullOrWhiteSpace(swapScriptPath) || !File.Exists(swapScriptPath))
            return false;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{swapScriptPath}\"\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(swapScriptPath) ?? AppContext.BaseDirectory
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildAtomicHubSwapCmdScript(int currentPid, string stagedExePath, string targetExePath)
    {
        static string SanitizeCmdValue(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value
                .Replace("\"", string.Empty)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty)
                .Replace("%", "%%");
        }

        string safeStaged = SanitizeCmdValue(stagedExePath);
        string safeTarget = SanitizeCmdValue(targetExePath);
        string safeBackup = safeTarget + ".bak";
        string safeWorkDir = SanitizeCmdValue(Path.GetDirectoryName(targetExePath) ?? AppContext.BaseDirectory);

        var sb = new StringBuilder();
        void Line(string text)
        {
            sb.Append(text);
            sb.Append("\r\n");
        }

        Line("@echo off");
        Line("setlocal EnableExtensions");
        Line("chcp 65001 >nul");
        Line($"set \"OLD_PID={currentPid}\"");
        Line($"set \"SRC={safeStaged}\"");
        Line($"set \"DST={safeTarget}\"");
        Line($"set \"BAK={safeBackup}\"");
        Line($"set \"WORKDIR={safeWorkDir}\"");
        Line("set /a WAIT_TRY=0");
        Line(":wait_exit");
        Line("tasklist /FI \"PID eq %OLD_PID%\" 2>nul | find /I \"%OLD_PID%\" >nul");
        Line("if errorlevel 1 goto wait_done");
        Line("set /a WAIT_TRY+=1");
        Line("if %WAIT_TRY% GEQ 30 goto wait_done");
        Line("ping -n 2 127.0.0.1 >nul");
        Line("goto wait_exit");
        Line(":wait_done");
        Line("if not exist \"%SRC%\" goto launch_and_clean");
        Line("if exist \"%DST%\" if exist \"%BAK%\" del /F /Q \"%BAK%\" >nul 2>&1");
        Line("set /a REPLACE_TRY=0");
        Line(":do_replace");
        Line("if exist \"%DST%\" if not exist \"%BAK%\" (");
        Line("  move /Y \"%DST%\" \"%BAK%\" >nul 2>&1");
        Line("  if errorlevel 1 goto replace_retry");
        Line(")");
        Line("move /Y \"%SRC%\" \"%DST%\" >nul 2>&1");
        Line("if errorlevel 1 (");
        Line("  copy /Y \"%SRC%\" \"%DST%\" >nul 2>&1");
        Line("  if errorlevel 1 (");
        Line("    if exist \"%BAK%\" if exist \"%DST%\" del /F /Q \"%DST%\" >nul 2>&1");
        Line("    goto replace_retry");
        Line("  )");
        Line("  del /F /Q \"%SRC%\" >nul 2>&1");
        Line(")");
        Line("if exist \"%DST%\" (");
        Line("  if exist \"%BAK%\" del /F /Q \"%BAK%\" >nul 2>&1");
        Line("  goto launch_and_clean");
        Line(")");
        Line(":replace_retry");
        Line("set /a REPLACE_TRY+=1");
        Line("if %REPLACE_TRY% LSS 15 (");
        Line("  ping -n 2 127.0.0.1 >nul");
        Line("  goto do_replace");
        Line(")");
        Line(":rollback");
        Line("if not exist \"%DST%\" (");
        Line("  if exist \"%BAK%\" move /Y \"%BAK%\" \"%DST%\" >nul 2>&1");
        Line(")");
        Line(":launch_and_clean");
        Line("if exist \"%DST%\" start \"\" /D \"%WORKDIR%\" \"%DST%\"");
        Line("del /F /Q \"%~f0\" >nul 2>&1");
        return sb.ToString();
    }

    private async Task<OssUpdateSourceConfig?> TryFetchServerOssConfigAsync(
        string serverBase,
        string fallbackPubKey,
        CancellationToken cancellationToken)
    {
        string url = $"{serverBase.TrimEnd('/')}/api/oss/config";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ConfigProbeTimeout);

        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
                return null;

            byte[] raw = await SafePathAndZipGuard.ReadHttpContentWithLimitAsync(
                resp.Content,
                256L * 1024,
                timeoutCts.Token);
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (TryGetBool(root, "enabled", out bool enabled) && !enabled)
                return null;

            string rawBaseUrl = FirstNonEmpty(
                GetString(root, "publicBaseUrl"),
                GetString(root, "ossPublicBaseUrl"),
                GetString(root, "cdnBaseUrl"),
                GetString(root, "baseUrl"));
            string normalizedBase = NormalizeHttpUrl(rawBaseUrl);
            if (string.IsNullOrEmpty(normalizedBase))
                return null;

            string remoteKey = FirstNonEmpty(
                GetString(root, "manifestPublicKeyB64"),
                GetString(root, "ossManifestPublicKeyB64"),
                GetString(root, "publicKeyB64"),
                GetString(root, "manifestPublicKey"));
            // 若本地已烧录公钥而服务端未返回公钥，强制保留本地公钥防止降级绕过
            string effectiveKey = !string.IsNullOrWhiteSpace(remoteKey) ? remoteKey.Trim() : fallbackPubKey;
            string channel = FirstNonEmpty(GetString(root, "releaseChannel"), GetString(root, "channel"));
            if (string.IsNullOrWhiteSpace(channel)) channel = "stable";

            return new OssUpdateSourceConfig
            {
                IsConfigured = true,
                PublicBaseUrl = normalizedBase,
                ManifestPublicKeyB64 = effectiveKey,
                Channel = channel.Trim(),
                SourceHint = "服务器在线配置"
            };
        }
        catch
        {
            // 3s 短超时探测失败静默降级至预设/内嵌配置
            return null;
        }
    }

    private async Task<long> DownloadStreamAndVerifySha256Async(
        string url,
        string destinationFilePath,
        string expectedSha256,
        long maxBytes,
        Action<long>? onBytesRead,
        CancellationToken cancellationToken)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"文件下载失败（状态码 {(int)resp.StatusCode}）");
        }

        if (maxBytes > 0 && resp.Content.Headers.ContentLength is long contentLen && contentLen > maxBytes)
        {
            throw new InvalidDataException($"文件体积超过安全上限（{UpdateSyncService.FormatBytes(contentLen)}）");
        }

        long totalRead = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        await using (Stream remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken))
        await using (var fs = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            byte[] buffer = new byte[81920];
            int read;
            long lastReported = 0;
            while ((read = await remoteStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                totalRead += read;
                if (maxBytes > 0 && totalRead > maxBytes)
                {
                    throw new InvalidDataException("下载文件体积超出允许上限，已取消写入。");
                }

                await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                hasher.AppendData(buffer, 0, read);

                if (totalRead - lastReported >= 65536)
                {
                    lastReported = totalRead;
                    onBytesRead?.Invoke(totalRead);
                }
            }

            await fs.FlushAsync(cancellationToken);
            onBytesRead?.Invoke(totalRead);
        }

        string actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        string normExpected = UpdateSyncService.NormalizeSha256(expectedSha256);
        if (!string.IsNullOrEmpty(normExpected) &&
            !string.Equals(actualSha, normExpected, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(destinationFilePath); } catch { }
            throw new InvalidDataException("文件完整性校验未通过，请重试。");
        }

        return totalRead;
    }

    private static OssReleaseManifest ParseManifest(byte[] manifestBytes, string publicBaseUrl)
    {
        using JsonDocument doc = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("清单根节点不是 JSON 对象");
        }

        int schemaVersion = GetInt(root, "schemaVersion", defaultValue: 1);
        string version = GetString(root, "version");
        string publishedAt = FirstNonEmpty(GetString(root, "publishedAtUtc"), GetString(root, "publishedAt"));
        string notesZh = FirstNonEmpty(
            GetString(root, "releaseNotesZh"),
            GetString(root, "releaseNotes"),
            GetString(root, "notes"));
        string minHubVersion = GetString(root, "minHubVersion");

        var deltaFiles = new List<OssDeltaFileEntry>();
        OssReleaseAssetInfo? fullPackage = null;
        OssReleaseAssetInfo? hubExecutable = null;

        if (TryGetObject(root, "pc", out JsonElement pcEl))
        {
            if (TryGetObject(pcEl, "fullPackage", out JsonElement fullEl))
                fullPackage = ParseAssetInfo(fullEl, publicBaseUrl);
            if (TryGetObject(pcEl, "hubExecutable", out JsonElement hubEl))
                hubExecutable = ParseAssetInfo(hubEl, publicBaseUrl);

            if (TryGetArray(pcEl, "deltaFiles", out JsonElement deltaArr))
            {
                foreach (JsonElement item in deltaArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string relPath = FirstNonEmpty(
                        GetString(item, "relativePath"),
                        GetString(item, "targetPath"),
                        GetString(item, "path"));
                    if (string.IsNullOrWhiteSpace(relPath)) continue;

                    string rawUrl = FirstNonEmpty(GetString(item, "url"), GetString(item, "downloadUrl"));
                    deltaFiles.Add(new OssDeltaFileEntry
                    {
                        RelativePath = relPath.Trim(),
                        TargetScope = NormalizeTargetScope(GetString(item, "targetScope")),
                        Url = ResolveAssetUrl(publicBaseUrl, rawUrl),
                        Sha256 = UpdateSyncService.NormalizeSha256(FirstNonEmpty(GetString(item, "sha256"), GetString(item, "hash"))),
                        SizeBytes = GetLong(item, "sizeBytes", "size", "bytes"),
                        Required = !TryGetBool(item, "required", out bool req) || req
                    });
                }
            }
        }

        OssReleaseAssetInfo? ghostPool = null;
        OssReleaseAssetInfo? gameData = null;
        if (TryGetObject(root, "sharedAssets", out JsonElement sharedEl))
        {
            if (TryGetObject(sharedEl, "ghostPool", out JsonElement ghostEl))
                ghostPool = ParseAssetInfo(ghostEl, publicBaseUrl);
            if (TryGetObject(sharedEl, "gameData", out JsonElement gdEl))
                gameData = ParseAssetInfo(gdEl, publicBaseUrl);
        }

        return new OssReleaseManifest
        {
            SchemaVersion = schemaVersion,
            Version = version.Trim(),
            PublishedAtUtc = publishedAt.Trim(),
            ReleaseNotesZh = notesZh.Trim(),
            MinHubVersion = minHubVersion.Trim(),
            Pc = new OssPcReleaseSection
            {
                FullPackage = fullPackage,
                HubExecutable = hubExecutable,
                DeltaFiles = deltaFiles
            },
            SharedAssets = new OssSharedAssetsSection
            {
                GhostPool = ghostPool,
                GameData = gameData
            }
        };
    }

    private static OssReleaseAssetInfo? ParseAssetInfo(JsonElement obj, string publicBaseUrl)
    {
        string rawUrl = FirstNonEmpty(GetString(obj, "url"), GetString(obj, "downloadUrl"));
        string sha = UpdateSyncService.NormalizeSha256(FirstNonEmpty(GetString(obj, "sha256"), GetString(obj, "hash")));
        long size = GetLong(obj, "sizeBytes", "size", "bytes");
        string fileName = FirstNonEmpty(GetString(obj, "fileName"), GetString(obj, "name"));

        if (string.IsNullOrWhiteSpace(rawUrl) && string.IsNullOrWhiteSpace(sha))
            return null;

        return new OssReleaseAssetInfo
        {
            Url = ResolveAssetUrl(publicBaseUrl, rawUrl),
            Sha256 = sha,
            SizeBytes = size,
            FileName = fileName.Trim()
        };
    }

    public static string ResolveAssetUrl(string publicBaseUrl, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        string trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (string.IsNullOrWhiteSpace(publicBaseUrl))
            return trimmed;

        return $"{publicBaseUrl.TrimEnd('/')}/{trimmed.TrimStart('/')}";
    }

    /// <summary>
    /// 解析 scope="hub" 的双目录布局：
    /// - 正式整包布局：BazaarHub.exe 位于 &lt;pkgRoot&gt;\BazaarHub\ 且父目录存在 server\ 或 payload\ 时，
    ///   HubExeDir = &lt;pkgRoot&gt;\BazaarHub，PackageRootDir = &lt;pkgRoot&gt;；
    /// - 平铺布局（旧包/开发目录/单目录）：HubExeDir 与 PackageRootDir 保持一致，100% 向后兼容。
    /// </summary>
    public static (string HubExeDir, string PackageRootDir) ResolveHubLayoutDirectories(string? hubDir)
    {
        string raw = string.IsNullOrWhiteSpace(hubDir) ? AppContext.BaseDirectory : hubDir;
        string hubExeDir = NormalizeDirectoryPath(raw);
        try
        {
            var dirInfo = new DirectoryInfo(hubExeDir);
            if (string.Equals(dirInfo.Name, "BazaarHub", StringComparison.OrdinalIgnoreCase) &&
                dirInfo.Parent != null)
            {
                string parentFull = NormalizeDirectoryPath(dirInfo.Parent.FullName);
                bool parentHasServer = Directory.Exists(Path.Combine(parentFull, "server"));
                bool parentHasPayload = Directory.Exists(Path.Combine(parentFull, "payload"));
                if (parentHasServer || parentHasPayload)
                {
                    return (hubExeDir, parentFull);
                }
            }
        }
        catch
        {
            // 目录元信息异常时安全回退为平铺目录
        }

        return (hubExeDir, hubExeDir);
    }

    /// <summary>
    /// 按相对路径归口 scope="hub" 项的落地根目录：
    /// server/*、data/*、payload/*、mods/* 与 ghost_pool_balanced.jsonl* 落位到整包根目录 PackageRootDir；
    /// BazaarHub.exe 及启动器同目录伴生文件仍落位到 HubExeDir。
    /// </summary>
    public static string ResolveHubEntryBaseDirectory(string? relativePath, string hubExeDir, string packageRootDir)
    {
        string norm = (relativePath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        if (IsPackageRootRelativePath(norm))
        {
            return packageRootDir;
        }
        return hubExeDir;
    }

    private static bool IsPackageRootRelativePath(string normalizedRelativePath)
    {
        if (string.IsNullOrEmpty(normalizedRelativePath))
            return false;

        return normalizedRelativePath.StartsWith("server/", StringComparison.OrdinalIgnoreCase)
            || normalizedRelativePath.StartsWith("data/", StringComparison.OrdinalIgnoreCase)
            || normalizedRelativePath.StartsWith("payload/", StringComparison.OrdinalIgnoreCase)
            || normalizedRelativePath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedRelativePath, GhostPoolGzipFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedRelativePath, GhostPoolJsonlFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判断更新清单相对路径是否为压缩版对手镜像库（根目录或 data/ 下的 ghost_pool_balanced.jsonl.gz）。</summary>
    public static bool IsGhostPoolGzipRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;
        string norm = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        return string.Equals(norm, GhostPoolGzipFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, $"data/{GhostPoolGzipFileName}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 将 GZip 压缩文件流式原子解压到目标路径（先写防碰撞 .tmp 再 File.Move 覆盖，解压完毕保留原 .gz 并对齐时间戳防重复解压）。
    /// </summary>
    public static bool TryDecompressGzipFileAtomic(
        string gzFilePath,
        string targetFilePath,
        Action<string>? log = null,
        bool force = false)
    {
        if (string.IsNullOrWhiteSpace(gzFilePath) || string.IsNullOrWhiteSpace(targetFilePath) || !File.Exists(gzFilePath))
            return false;

        try
        {
            var gzInfo = new FileInfo(gzFilePath);
            if (gzInfo.Length <= 0)
                return false;

            if (!force && File.Exists(targetFilePath))
            {
                var targetInfo = new FileInfo(targetFilePath);
                if (targetInfo.Length > 0 && gzInfo.LastWriteTimeUtc <= targetInfo.LastWriteTimeUtc)
                    return false;
            }

            DateTime gzWriteUtc = gzInfo.LastWriteTimeUtc;
            long writtenBytes = 0;
            AtomicFileWriter.WriteWithTempFile(targetFilePath, tmpPath =>
            {
                using var src = new FileStream(gzFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, FileOptions.SequentialScan);
                using var gz = new GZipStream(src, CompressionMode.Decompress);
                using var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920);
                byte[] buffer = new byte[81920];
                int read;
                while ((read = gz.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dst.Write(buffer, 0, read);
                    writtenBytes += read;
                }
                dst.Flush();
                if (writtenBytes <= 0)
                    throw new InvalidDataException("解压结果为空，已取消覆盖目标文件。");
            });

            try { File.SetLastWriteTimeUtc(targetFilePath, gzWriteUtc); } catch { }
            log?.Invoke($"[在线更新] 已自动解压对手镜像库：{targetFilePath}（{UpdateSyncService.FormatBytes(writtenBytes)}）");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[在线更新] 警告：解压对手镜像库失败（{Path.GetFileName(gzFilePath)}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 检测整包根目录或 data 目录下的 ghost_pool_balanced.jsonl.gz，按需原子流式解压到 data\ghost_pool_balanced.jsonl。
    /// </summary>
    public static string? EnsureGhostPoolJsonlDecompressed(
        string packageRootDir,
        string? dataDir = null,
        Action<string>? log = null,
        bool force = false)
    {
        if (string.IsNullOrWhiteSpace(packageRootDir) && string.IsNullOrWhiteSpace(dataDir))
            return null;

        string effectiveDataDir = !string.IsNullOrWhiteSpace(dataDir)
            ? dataDir
            : Path.Combine(packageRootDir, "data");
        string targetJsonl = Path.Combine(effectiveDataDir, GhostPoolJsonlFileName);

        var gzCandidates = new List<string>(2)
        {
            Path.Combine(effectiveDataDir, GhostPoolGzipFileName),
        };
        if (!string.IsNullOrWhiteSpace(packageRootDir))
            gzCandidates.Add(Path.Combine(packageRootDir, GhostPoolGzipFileName));

        string? bestGz = null;
        DateTime bestWriteUtc = DateTime.MinValue;
        foreach (string cand in gzCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(cand)) continue;
                var info = new FileInfo(cand);
                if (info.Length <= 0) continue;
                if (bestGz == null || info.LastWriteTimeUtc > bestWriteUtc)
                {
                    bestGz = cand;
                    bestWriteUtc = info.LastWriteTimeUtc;
                }
            }
            catch
            {
                // 忽略异常路径
            }
        }

        if (bestGz != null)
        {
            TryDecompressGzipFileAtomic(bestGz, targetJsonl, log, force);
        }

        try
        {
            return File.Exists(targetJsonl) && new FileInfo(targetJsonl).Length > 0 ? targetJsonl : null;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeDirectoryPath(string dirPath)
    {
        string full = Path.GetFullPath(dirPath);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsSelfHubExecutableTarget(string relativePath, string targetFullPath)
    {
        string fileName = Path.GetFileName(relativePath.Replace('\\', '/'));
        if (string.Equals(fileName, "BazaarHub.exe", StringComparison.OrdinalIgnoreCase))
            return true;

        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            string.Equals(Path.GetFullPath(procPath), Path.GetFullPath(targetFullPath), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string ResolveLiveHubExecutablePath(string effectiveHubExeDir, string fallbackTargetFullPath)
    {
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            procPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Path.GetFileName(procPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            string procFull = Path.GetFullPath(procPath);
            string? procDir = Path.GetDirectoryName(procFull);
            if (!string.IsNullOrEmpty(procDir) &&
                string.Equals(NormalizeDirectoryPath(procDir), NormalizeDirectoryPath(effectiveHubExeDir), StringComparison.OrdinalIgnoreCase))
            {
                return procFull;
            }
        }

        return Path.GetFullPath(fallbackTargetFullPath);
    }

    private static string NormalizeTargetScope(string? rawScope)
    {
        return string.Equals(rawScope?.Trim(), "hub", StringComparison.OrdinalIgnoreCase)
            ? "hub"
            : "game";
    }

    private static string NormalizeHttpUrl(string? rawUrl)
    {
        string normalized = LauncherConfigService.NormalizeServerUrl(rawUrl);
        if (string.IsNullOrWhiteSpace(normalized))
            return string.Empty;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return string.Empty;
        }
        return normalized;
    }

    private static string NormalizeSignatureText(string rawSig)
    {
        string trimmed = rawSig.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string extracted = FirstNonEmpty(
                        GetString(doc.RootElement, "signature"),
                        GetString(doc.RootElement, "sig"),
                        GetString(doc.RootElement, "signatureBase64"));
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        trimmed = extracted;
                    }
                }
            }
            catch
            {
                // 非 JSON 时按原始 Base64 继续解析
            }
        }
        return NormalizeBase64Payload(trimmed);
    }

    private static string NormalizeBase64Payload(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        using var sr = new StringReader(raw);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            string t = line.Trim();
            if (t.Length == 0 || t.StartsWith("-----", StringComparison.Ordinal))
                continue;
            foreach (char ch in t)
            {
                if (!char.IsWhiteSpace(ch))
                    sb.Append(ch);
            }
        }
        return sb.ToString();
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

    private static bool TryGetArray(JsonElement obj, string name, out JsonElement value)
        => TryGetPropertyIgnoreCase(obj, name, out value) && value.ValueKind == JsonValueKind.Array;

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
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
