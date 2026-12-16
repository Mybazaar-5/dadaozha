using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>
/// .bazaarsave.zip 备份包安全校验与元数据探测结果。
/// </summary>
public sealed class SaveBackupInspectionResult
{
    public bool IsValid { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public int SchemaVersion { get; set; }
    public string Source { get; set; } = string.Empty;
    public string ExportedAtUtc { get; set; } = string.Empty;
    public string PlayerName { get; set; } = string.Empty;
    public bool HasPortableAccountJson { get; set; }
    public bool HasStandaloneDb { get; set; }
    public bool HasModsState { get; set; }
    public bool HasClientPrefs { get; set; }
    public int EntryCount { get; set; }
    public long TotalUncompressedBytes { get; set; }
    public List<string> Entries { get; } = new();
}

/// <summary>
/// 存档导出或导入操作结果。
/// </summary>
public sealed class SaveBackupOperationResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public string AutoSnapshotPath { get; set; } = string.Empty;
    public bool RequiresServerImport { get; set; }
    public bool UsedServerApi { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// PC 端跨设备通用存档导出与导入服务（零外部 NuGet 依赖）：
/// - 在线模式：优先对接 BazaarServer /api/account/save-backup/export 与 /import（生成纯 JSON 跨端包，PC↔安卓 100% 互通，不含任何密钥/IP/邮箱）。
/// - 离线模式：未启动本地服时可直接导出/恢复 standalone/bazaar.db + mods_state.json + 去敏后的本地偏好（绝不含 ServerBase/CustomServerUrl/hub-presets/Token）。
/// - 全链路安全门禁：取消人为 8 MB/24 MB 体积小上限，改为流式校验与流式打包；保留 32 项条目上限、Zip-Slip/危险后缀拦截、SHA-256 校验、导入前自动创建本地安全快照与失败自动回滚。
/// </summary>
public static class SaveBackupService
{
    public const string BackupFormatId = "bazaar-save-backup";
    public const int CurrentSchemaVersion = 1;
    public const int MaxSupportedSchemaVersion = 10;
    public const string BackupFileExtension = ".bazaarsave.zip";

    public const long MaxZipBytes = 512L * 1024 * 1024;
    public const int MaxEntries = 32;
    public const long MaxSingleEntryBytes = 1024L * 1024 * 1024;
    public const long MaxTotalExtractedBytes = 1024L * 1024 * 1024;

    private static readonly byte[] SqliteMagicHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");

    private static readonly HashSet<string> AllowedEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifest.json",
        "account-save.json",
        "client-prefs.json",
        "standalone/bazaar.db",
        "standalone/bazaar.db-wal",
        "standalone/bazaar.db-shm",
        "standalone/mods_state.json"
    };

    private static readonly HashSet<string> ForbiddenExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".bat", ".cmd", ".ps1", ".sh", ".vbs", ".js", ".msi", ".com", ".scr", ".apk", ".so", ".jar"
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly JsonSerializerOptions JsonPretty = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions JsonLoose = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// 导入前自动本地安全快照目录（%LOCALAPPDATA%\BazaarHub\save-snapshots）。
    /// </summary>
    public static string GetAutoSnapshotDirectory(string? localAppDataOverride = null)
    {
        string baseDir = !string.IsNullOrWhiteSpace(localAppDataOverride)
            ? localAppDataOverride.Trim()
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = AppContext.BaseDirectory;
        }
        return Path.GetFullPath(Path.Combine(baseDir, "BazaarHub", "save-snapshots"));
    }

    /// <summary>
    /// 在自动同步（拉取或上传）前为本机独立存档留存一份自动安全快照（支持轮转保留，绝不无限堆积磁盘）。
    /// 返回快照路径；若本机尚无有效数据库则返回空串。
    /// </summary>
    public static string TryCreateAutoLocalSnapshot(
        string? localStateDir,
        string? playerName = null,
        string prefix = "auto_before_sync",
        string? snapshotDir = null)
    {
        if (string.IsNullOrWhiteSpace(localStateDir))
            return string.Empty;

        string existingDb = Path.Combine(localStateDir, "bazaar.db");
        if (!File.Exists(existingDb))
            return string.Empty;

        try
        {
            if (new FileInfo(existingDb).Length <= 0)
                return string.Empty;

            string targetSnapDir = string.IsNullOrWhiteSpace(snapshotDir)
                ? GetAutoSnapshotDirectory()
                : snapshotDir;
            Directory.CreateDirectory(targetSnapDir);

            string safePrefix = string.IsNullOrWhiteSpace(prefix) ? "auto_before_sync" : prefix.Trim();
            string snapFile = Path.Combine(
                targetSnapDir,
                $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{BackupFileExtension}");
            SaveBackupOperationResult snapRes = ExportOfflineStandaloneBackup(localStateDir, snapFile, playerName: playerName);
            if (!snapRes.Success)
                return string.Empty;

            RotateAutoSnapshotsByPattern(targetSnapDir, $"{safePrefix}_*{BackupFileExtension}", UpdateArtifactHygieneService.DefaultKeepAutoSaveSnapshots);
            return snapRes.OutputPath;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 生成推荐的默认导出文件名（如 bazaar-save-20261213-163000.bazaarsave.zip）。
    /// </summary>
    public static string BuildDefaultBackupFileName(string? playerName = null)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string safeUser = SanitizeFileNameSegment(playerName);
        return string.IsNullOrEmpty(safeUser)
            ? $"bazaar-save-{stamp}{BackupFileExtension}"
            : $"bazaar-save-{safeUser}-{stamp}{BackupFileExtension}";
    }

    /// <summary>
    /// 流式校验并探测本地 .bazaarsave.zip 文件（不整包读入内存，支持任意正常大小的单机数据库存档）。
    /// </summary>
    public static SaveBackupInspectionResult InspectAndValidateBackupZip(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return FailInspect("所选备份文件不存在。");
        }

        var fi = new FileInfo(zipPath);
        if (fi.Length == 0)
        {
            return FailInspect("备份文件为空。");
        }
        if (fi.Length > MaxZipBytes)
        {
            return FailInspect($"备份文件过大（{fi.Length / (1024.0 * 1024.0):F2} MB），超过异常文件保护上限（{MaxZipBytes / (1024 * 1024)} MB）。");
        }

        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return InspectAndValidateBackupZipStream(fs, fi.Length);
    }

    /// <summary>
    /// 严格校验内存中的 .bazaarsave.zip 字节流（防 Zip-Slip / Zip-Bomb / 危险后缀 / 非法 SQLite 头 / SHA-256 篡改）。
    /// </summary>
    public static SaveBackupInspectionResult InspectAndValidateBackupZipBytes(byte[] zipBytes)
    {
        if (zipBytes == null || zipBytes.Length < 22)
        {
            return FailInspect("备份文件数据损坏或不是有效的 ZIP 压缩包。");
        }
        if (zipBytes.Length > MaxZipBytes)
        {
            return FailInspect($"备份文件超过异常文件保护上限（{MaxZipBytes / (1024 * 1024)} MB）。");
        }
        using var ms = new MemoryStream(zipBytes, writable: false);
        return InspectAndValidateBackupZipStream(ms, zipBytes.Length);
    }

    private static SaveBackupInspectionResult InspectAndValidateBackupZipStream(Stream zipStream, long streamLength)
    {
        if (streamLength < 22)
        {
            return FailInspect("备份文件数据损坏或不是有效的 ZIP 压缩包。");
        }

        byte[] header2 = new byte[2];
        if (zipStream.Read(header2, 0, 2) < 2 || header2[0] != (byte)'P' || header2[1] != (byte)'K')
        {
            return FailInspect("备份文件头不是标准 ZIP 格式。");
        }
        zipStream.Position = 0;

        var result = new SaveBackupInspectionResult();
        var entryShas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        byte[]? manifestBytes = null;
        byte[]? accountJsonBytes = null;
        byte[]? clientPrefsBytes = null;
        bool dbMagicValid = false;

        try
        {
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

            if (archive.Entries.Count == 0)
            {
                return FailInspect("备份压缩包内没有任何文件。");
            }
            if (archive.Entries.Count > MaxEntries)
            {
                return FailInspect($"备份压缩包内条目过多（{archive.Entries.Count} 项，上限 {MaxEntries} 项）。");
            }

            long totalExtracted = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalized = NormalizeAndValidateEntryName(entry.FullName, out string? pathErr);
                if (pathErr != null)
                {
                    return FailInspect(pathErr);
                }

                // 忽略纯目录占位项
                if (normalized.EndsWith("/", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!AllowedEntries.Contains(normalized))
                {
                    return FailInspect($"备份包包含未授权的文件条目：{normalized}");
                }

                if (entry.Length > MaxSingleEntryBytes)
                {
                    return FailInspect($"备份条目 {normalized} 声明解压体积超过单文件保护上限（{MaxSingleEntryBytes / (1024 * 1024)} MB）。");
                }

                if (entryShas.ContainsKey(normalized))
                {
                    return FailInspect($"备份包存在重复条目：{normalized}");
                }

                bool captureSmallJson = normalized.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                    || normalized.Equals("account-save.json", StringComparison.OrdinalIgnoreCase)
                    || normalized.Equals("client-prefs.json", StringComparison.OrdinalIgnoreCase);

                (long entryBytes, string shaHex, byte[]? captured, byte[] headBytes, string? readErr) =
                    InspectEntryStreaming(entry, MaxSingleEntryBytes, captureSmallJson);
                if (readErr != null)
                {
                    return FailInspect(readErr);
                }

                totalExtracted += entryBytes;
                if (totalExtracted > MaxTotalExtractedBytes)
                {
                    return FailInspect($"备份包总解压体积超过保护上限（{MaxTotalExtractedBytes / (1024 * 1024)} MB），疑似异常压缩包。");
                }

                entryShas[normalized] = shaHex;
                result.Entries.Add(normalized);

                if (normalized.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    manifestBytes = captured;
                else if (normalized.Equals("account-save.json", StringComparison.OrdinalIgnoreCase))
                    accountJsonBytes = captured;
                else if (normalized.Equals("client-prefs.json", StringComparison.OrdinalIgnoreCase))
                    clientPrefsBytes = captured;
                else if (normalized.Equals("standalone/bazaar.db", StringComparison.OrdinalIgnoreCase))
                    dbMagicValid = headBytes.Length >= SqliteMagicHeader.Length
                        && headBytes.AsSpan(0, SqliteMagicHeader.Length).SequenceEqual(SqliteMagicHeader);
            }

            result.EntryCount = entryShas.Count;
            result.TotalUncompressedBytes = totalExtracted;
        }
        catch (InvalidDataException)
        {
            return FailInspect("备份包不是有效的 ZIP 文件或已损坏。");
        }
        catch (Exception ex)
        {
            return FailInspect($"解析备份包失败：{ex.Message}");
        }

        if (manifestBytes == null)
        {
            return FailInspect("备份包缺少清单文件 manifest.json。");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return FailInspect("manifest.json 格式无效。");
            }

            string format = TryGetString(root, "format") ?? string.Empty;
            if (!string.Equals(format, BackupFormatId, StringComparison.OrdinalIgnoreCase))
            {
                return FailInspect($"不支持的备份格式标识：{format}");
            }

            int schemaVer = TryGetInt(root, "schemaVersion") ?? 0;
            if (schemaVer < 1 || schemaVer > MaxSupportedSchemaVersion)
            {
                return FailInspect($"不支持的备份结构版本：v{schemaVer}");
            }

            result.Format = format;
            result.SchemaVersion = schemaVer;
            result.Source = TryGetString(root, "sourcePlatform") ?? TryGetString(root, "source") ?? string.Empty;
            result.ExportedAtUtc = TryGetString(root, "exportedAtUtc") ?? string.Empty;
            result.PlayerName = FirstNonEmpty(
                TryGetString(root, "accountUsername"),
                TryGetString(root, "playerName"),
                TryReadPlayerNameFromPrefsBytes(clientPrefsBytes));

            // 若服务端清单提供 contentSha256 且包内含 account-save.json，强制核验摘要
            string? contentSha = TryGetString(root, "contentSha256");
            if (!string.IsNullOrWhiteSpace(contentSha) && entryShas.TryGetValue("account-save.json", out string? actualAccSha))
            {
                if (!string.Equals(actualAccSha, contentSha.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return FailInspect("account-save.json 完整性校验（contentSha256）失败，备份可能已损坏或被篡改。");
                }
            }

            // 若清单带有 files[].sha256，则强制逐项核验完整性
            if (root.TryGetProperty("files", out JsonElement filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in filesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? path = TryGetString(item, "path");
                    string? expectedSha = TryGetString(item, "sha256");
                    if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(expectedSha)) continue;

                    string normPath = path.Replace('\\', '/').TrimStart('/');
                    if (!entryShas.TryGetValue(normPath, out string? actualSha))
                    {
                        return FailInspect($"备份包缺少清单声明的文件：{normPath}");
                    }

                    if (!string.Equals(actualSha, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return FailInspect($"文件 {normPath} 完整性校验（SHA-256）失败，备份可能已损坏或被篡改。");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return FailInspect($"读取 manifest.json 失败：{ex.Message}");
        }

        result.HasPortableAccountJson = entryShas.ContainsKey("account-save.json");
        result.HasStandaloneDb = entryShas.ContainsKey("standalone/bazaar.db");
        result.HasModsState = entryShas.ContainsKey("standalone/mods_state.json");
        result.HasClientPrefs = entryShas.ContainsKey("client-prefs.json");

        if (!result.HasPortableAccountJson && !result.HasStandaloneDb)
        {
            return FailInspect("备份包既不含跨端存档 account-save.json，也不含单机数据库 standalone/bazaar.db。");
        }

        if (result.HasStandaloneDb && !dbMagicValid)
        {
            return FailInspect("standalone/bazaar.db 不是合法的 SQLite 3 数据库文件。");
        }

        if (result.HasPortableAccountJson && accountJsonBytes != null)
        {
            try
            {
                using JsonDocument _ = JsonDocument.Parse(accountJsonBytes);
            }
            catch (Exception ex)
            {
                return FailInspect($"account-save.json 语法损坏：{ex.Message}");
            }
        }

        result.IsValid = true;
        return result;
    }

    /// <summary>
    /// 离线导出本机单机存档目录（bazaar.db + mods_state.json + 去敏本地偏好）为标准 .bazaarsave.zip。
    /// 严禁写入任何私服地址、自定义服务器 URL、hub-presets.json 或鉴权密钥。
    /// </summary>
    public static SaveBackupOperationResult ExportOfflineStandaloneBackup(
        string stateDir,
        string outputZipPath,
        HubPreferences? preferences = null,
        string? playerName = null,
        string? hubVersion = null)
    {
        if (string.IsNullOrWhiteSpace(stateDir) || !Directory.Exists(stateDir))
        {
            return FailOp("单机存档目录尚不存在（请先运行一次本地单机版后再导出）。");
        }

        string dbPath = Path.Combine(stateDir, "bazaar.db");
        if (!File.Exists(dbPath) || new FileInfo(dbPath).Length == 0)
        {
            return FailOp($"未在 {stateDir} 找到有效的本地存档数据库 bazaar.db。");
        }

        try
        {
            if (!HasSqliteHeaderMagicFile(dbPath))
            {
                return FailOp("本地 bazaar.db 文件头异常，无法导出。");
            }

            // 先流式快照到本地临时暂存目录，避免导出过程中并发修改且彻底不打包平台强相关的 bazaar.db-shm
            string stageDir = Path.Combine(Path.GetTempPath(), $"bazaar_hub_export_{Guid.NewGuid():N}");
            Directory.CreateDirectory(stageDir);
            try
            {
                var stagedEntries = new List<(string ZipPath, string LocalPath, long SizeBytes, string Sha256)>();

                void StageFile(string zipEntryName, string srcPath)
                {
                    string tmpCopy = Path.Combine(stageDir, $"f_{stagedEntries.Count}_{Path.GetFileName(zipEntryName)}");
                    (long len, string sha) = CopyFileSharedAndHash(srcPath, tmpCopy);
                    stagedEntries.Add((zipEntryName, tmpCopy, len, sha));
                }

                StageFile("standalone/bazaar.db", dbPath);

                string walPath = Path.Combine(stateDir, "bazaar.db-wal");
                if (File.Exists(walPath) && new FileInfo(walPath).Length > 0)
                {
                    StageFile("standalone/bazaar.db-wal", walPath);
                }

                string modsStatePath = Path.Combine(stateDir, "mods_state.json");
                if (File.Exists(modsStatePath))
                {
                    StageFile("standalone/mods_state.json", modsStatePath);
                }

                string cleanPlayer = (playerName ?? string.Empty).Trim();
                // 仅导出严格去敏的客户端非敏感偏好（明确剥离 ServerBase / CustomServerUrl / SavedCustomServers / hub-presets / Token）
                object sanitizedPrefs = new
                {
                    exportedFrom = "BazaarHub",
                    hubVersion = string.IsNullOrWhiteSpace(hubVersion) ? LauncherConstants.HubVersion : hubVersion,
                    playerName = cleanPlayer,
                    performanceOptions = preferences?.PerformanceOptions != null
                        ? new
                        {
                            preferences.PerformanceOptions.OptimizeBootConfig,
                            preferences.PerformanceOptions.EnableNativeGfxJobs,
                            preferences.PerformanceOptions.GcMaxTimeSliceMs,
                            preferences.PerformanceOptions.JobWorkerCount,
                            preferences.PerformanceOptions.TuneNativeMemoryAllocators,
                            preferences.PerformanceOptions.ArgNoLog,
                            preferences.PerformanceOptions.ArgGcIncremental,
                            preferences.PerformanceOptions.ArgWindowModeBorderless,
                            preferences.PerformanceOptions.ArgForceD3D11,
                            preferences.PerformanceOptions.ArgHighProcessPriority,
                            preferences.PerformanceOptions.OptimizeAddressablesSettings,
                            preferences.PerformanceOptions.OptimizeBepInExLogging,
                            preferences.PerformanceOptions.ApplyLauncherPerfSettings,
                            preferences.PerformanceOptions.MaxForegroundFps,
                            preferences.PerformanceOptions.BackgroundFps,
                            preferences.PerformanceOptions.LazyLoadCosmetics,
                            preferences.PerformanceOptions.ReduceHighConcurrencyVfx
                        }
                        : null
                };
                byte[] prefsBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(sanitizedPrefs, JsonPretty));
                string prefsStage = Path.Combine(stageDir, "client-prefs.json");
                File.WriteAllBytes(prefsStage, prefsBytes);
                stagedEntries.Add(("client-prefs.json", prefsStage, prefsBytes.Length, ComputeSha256Hex(prefsBytes)));

                var manifestFileItems = stagedEntries
                    .OrderBy(x => x.ZipPath, StringComparer.OrdinalIgnoreCase)
                    .Select(x => new
                    {
                        path = x.ZipPath,
                        sizeBytes = x.SizeBytes,
                        sha256 = x.Sha256
                    })
                    .ToList();

                var manifest = new
                {
                    format = BackupFormatId,
                    schemaVersion = CurrentSchemaVersion,
                    source = "pc-hub-offline",
                    sourcePlatform = "pc-hub-offline",
                    hubVersion = string.IsNullOrWhiteSpace(hubVersion) ? LauncherConstants.HubVersion : hubVersion,
                    accountUsername = cleanPlayer,
                    playerName = cleanPlayer,
                    exportedAtUtc = DateTime.UtcNow.ToString("O"),
                    containsPortableJson = false,
                    containsStandaloneDb = true,
                    hasStandaloneDb = true,
                    files = manifestFileItems
                };
                byte[] manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, JsonPretty));

                string? outDir = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
                if (!string.IsNullOrWhiteSpace(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }

                string tmpZip = outputZipPath + $".tmp_{Guid.NewGuid():N}";
                try
                {
                    using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
                    {
                        WriteZipEntry(archive, "manifest.json", manifestBytes);
                        foreach (var item in stagedEntries.OrderBy(x => x.ZipPath, StringComparer.OrdinalIgnoreCase))
                        {
                            WriteZipEntryFromFile(archive, item.ZipPath, item.LocalPath);
                        }
                    }

                    File.Move(tmpZip, outputZipPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                }

                return new SaveBackupOperationResult
                {
                    Success = true,
                    OutputPath = Path.GetFullPath(outputZipPath),
                    UsedServerApi = false,
                    Message = $"已导出离线单机存档备份：{Path.GetFileName(outputZipPath)}（不含私服地址与登录密钥，可在 PC 或安卓端导入）。"
                };
            }
            finally
            {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            return FailOp($"导出离线存档失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 离线导入包含 standalone/bazaar.db 的 .bazaarsave.zip 到本地单机存档目录。
    /// 导入前强制自动在 save-snapshots 创建当前本地存档安全快照，失败自动回滚。
    /// 若备份包为纯跨端 JSON（如安卓端导出的 account-save.json），返回 RequiresServerImport=true 交由本地服务端 API 导入。
    /// </summary>
    public static SaveBackupOperationResult ImportOfflineStandaloneBackup(
        string zipPath,
        string stateDir,
        string? snapshotDir = null,
        Action<string>? log = null)
    {
        SaveBackupInspectionResult inspect = InspectAndValidateBackupZip(zipPath);
        if (!inspect.IsValid)
        {
            return FailOp(inspect.ErrorMessage);
        }

        if (!inspect.HasStandaloneDb)
        {
            return new SaveBackupOperationResult
            {
                Success = false,
                RequiresServerImport = inspect.HasPortableAccountJson,
                Message = inspect.HasPortableAccountJson
                    ? "该备份为跨端标准 JSON 存档包（account-save.json），需通过本地服务端接口安全写入当前账号。"
                    : "该备份包不含可恢复的单机数据库。"
            };
        }

        Directory.CreateDirectory(stateDir);
        string resolvedSnapshotDir = string.IsNullOrWhiteSpace(snapshotDir)
            ? GetAutoSnapshotDirectory()
            : snapshotDir;

        // 1. 若本地已有存档，导入前强制创建一份安全快照
        string autoSnapPath = string.Empty;
        string existingDb = Path.Combine(stateDir, "bazaar.db");
        if (File.Exists(existingDb) && new FileInfo(existingDb).Length > 0)
        {
            Directory.CreateDirectory(resolvedSnapshotDir);
            string snapName = $"auto_before_import_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{BackupFileExtension}";
            string candidateSnap = Path.Combine(resolvedSnapshotDir, snapName);
            SaveBackupOperationResult snapRes = ExportOfflineStandaloneBackup(stateDir, candidateSnap);
            if (!snapRes.Success)
            {
                return FailOp($"导入已中止：无法为现有存档创建安全回滚快照（{snapRes.Message}）。");
            }
            autoSnapPath = snapRes.OutputPath;
            RotateAutoSnapshots(resolvedSnapshotDir, UpdateArtifactHygieneService.DefaultKeepAutoSaveSnapshots);
            log?.Invoke($"[存档导入] 已自动创建导入前安全快照：{autoSnapPath}");
        }

        // 2. 流式提取目标文件到临时文件后原子替换（严禁还原跨平台 bazaar.db-shm），异常时从自动快照回滚
        try
        {
            string? dbTmp = null;
            string? walTmp = null;
            string? modsTmp = null;
            try
            {
                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                        if (norm.Equals("standalone/bazaar.db", StringComparison.OrdinalIgnoreCase))
                        {
                            dbTmp = ExtractEntryToTempFile(entry, Path.Combine(stateDir, "bazaar.db"), MaxSingleEntryBytes);
                        }
                        else if (norm.Equals("standalone/bazaar.db-wal", StringComparison.OrdinalIgnoreCase))
                        {
                            walTmp = ExtractEntryToTempFile(entry, Path.Combine(stateDir, "bazaar.db-wal"), MaxSingleEntryBytes);
                        }
                        else if (norm.Equals("standalone/mods_state.json", StringComparison.OrdinalIgnoreCase))
                        {
                            modsTmp = ExtractEntryToTempFile(entry, Path.Combine(stateDir, "mods_state.json"), MaxSingleEntryBytes);
                        }
                    }
                }

                if (string.IsNullOrEmpty(dbTmp) || !File.Exists(dbTmp))
                {
                    throw new InvalidOperationException("备份包缺少 standalone/bazaar.db。");
                }

                File.Move(dbTmp, Path.Combine(stateDir, "bazaar.db"), overwrite: true);
                dbTmp = null;

                string walTarget = Path.Combine(stateDir, "bazaar.db-wal");
                if (!string.IsNullOrEmpty(walTmp) && File.Exists(walTmp))
                {
                    File.Move(walTmp, walTarget, overwrite: true);
                    walTmp = null;
                }
                else if (File.Exists(walTarget))
                {
                    File.Delete(walTarget);
                }

                // 始终清理目标目录旧 bazaar.db-shm（SQLite 打开时自动重建本机安全索引，避免跨端冲突）
                string shmTarget = Path.Combine(stateDir, "bazaar.db-shm");
                if (File.Exists(shmTarget))
                {
                    File.Delete(shmTarget);
                }

                if (!string.IsNullOrEmpty(modsTmp) && File.Exists(modsTmp))
                {
                    File.Move(modsTmp, Path.Combine(stateDir, "mods_state.json"), overwrite: true);
                    modsTmp = null;
                }
            }
            finally
            {
                try { if (!string.IsNullOrEmpty(dbTmp) && File.Exists(dbTmp)) File.Delete(dbTmp); } catch { }
                try { if (!string.IsNullOrEmpty(walTmp) && File.Exists(walTmp)) File.Delete(walTmp); } catch { }
                try { if (!string.IsNullOrEmpty(modsTmp) && File.Exists(modsTmp)) File.Delete(modsTmp); } catch { }
            }

            log?.Invoke($"[存档导入] 已完成本地单机存档恢复：{stateDir}");
            return new SaveBackupOperationResult
            {
                Success = true,
                OutputPath = stateDir,
                AutoSnapshotPath = autoSnapPath,
                UsedServerApi = false,
                Message = string.IsNullOrEmpty(autoSnapPath)
                    ? "已成功导入单机存档备份！"
                    : $"已成功导入单机存档备份！导入前旧档已自动快照保护于：{Path.GetFileName(autoSnapPath)}"
            };
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(autoSnapPath) && File.Exists(autoSnapPath))
            {
                try
                {
                    TryRestoreRawStandaloneSnapshot(autoSnapPath, stateDir);
                    log?.Invoke("[存档导入] 写入失败，已自动从导入前快照无损回滚原存档。");
                }
                catch { }
            }

            return FailOp($"导入本地存档失败（已保持原有存档不受破坏）：{ex.Message}");
        }
    }

    /// <summary>
    /// 通过运行中服务端 /api/account/save-backup/export 导出跨设备标准 .bazaarsave.zip（纯 JSON，PC↔安卓互通，无密钥无邮箱）。
    /// </summary>
    public static async Task<SaveBackupOperationResult> ExportFromServerAsync(
        HttpClient httpClient,
        string serverBase,
        string? playerName,
        string outputZipPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverBase))
        {
            return FailOp("未指定服务端地址。");
        }

        string url = $"{serverBase.TrimEnd('/')}/api/account/save-backup/export";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AttachPlayerHeaders(req, playerName);

            using HttpResponseMessage resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                string errText = await ReadErrorSummaryAsync(resp, cancellationToken);
                return FailOp($"服务端导出存档失败（HTTP {(int)resp.StatusCode}）：{errText}");
            }

            byte[] zipBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken);
            SaveBackupInspectionResult check = InspectAndValidateBackupZipBytes(zipBytes);
            if (!check.IsValid)
            {
                return FailOp($"服务端返回的备份包未通过本地安全校验：{check.ErrorMessage}");
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            WriteAtomicFile(outputZipPath, zipBytes);

            return new SaveBackupOperationResult
            {
                Success = true,
                OutputPath = Path.GetFullPath(outputZipPath),
                UsedServerApi = true,
                Message = $"已导出跨设备通用存档：{Path.GetFileName(outputZipPath)}（PC 与安卓互通，不含私服地址与账号密钥）。"
            };
        }
        catch (Exception ex)
        {
            return FailOp($"请求服务端导出存档失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 通过运行中服务端 /api/account/save-backup/import 安全导入 .bazaarsave.zip（同时支持跨端 JSON 包与 PC 离线库包）。
    /// </summary>
    public static async Task<SaveBackupOperationResult> ImportToServerAsync(
        HttpClient httpClient,
        string serverBase,
        string? playerName,
        string zipPath,
        string? localStateDirForExtraSnapshot = null,
        string? snapshotDir = null,
        CancellationToken cancellationToken = default)
    {
        SaveBackupInspectionResult check = InspectAndValidateBackupZip(zipPath);
        if (!check.IsValid)
        {
            return FailOp(check.ErrorMessage);
        }

        string localSnap = string.Empty;
        if (!string.IsNullOrWhiteSpace(localStateDirForExtraSnapshot))
        {
            string existingDb = Path.Combine(localStateDirForExtraSnapshot, "bazaar.db");
            if (File.Exists(existingDb) && new FileInfo(existingDb).Length > 0)
            {
                string targetSnapDir = string.IsNullOrWhiteSpace(snapshotDir)
                    ? GetAutoSnapshotDirectory()
                    : snapshotDir;
                Directory.CreateDirectory(targetSnapDir);
                string snapFile = Path.Combine(targetSnapDir, $"auto_before_import_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{BackupFileExtension}");
                SaveBackupOperationResult snapRes = ExportOfflineStandaloneBackup(localStateDirForExtraSnapshot, snapFile, playerName: playerName);
                if (snapRes.Success)
                {
                    localSnap = snapRes.OutputPath;
                    RotateAutoSnapshots(targetSnapDir, UpdateArtifactHygieneService.DefaultKeepAutoSaveSnapshots);
                }
            }
        }

        string url = $"{serverBase.TrimEnd('/')}/api/account/save-backup/import";
        try
        {
            using var fileStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StreamContent(fileStream, 65536)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            AttachPlayerHeaders(req, playerName);

            using HttpResponseMessage resp = await httpClient.SendAsync(req, cancellationToken);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                string errMsg = TryExtractJsonMessage(body) ?? $"HTTP {(int)resp.StatusCode}";
                return FailOp($"服务端导入存档失败：{errMsg}");
            }

            string serverAutoBackup = string.Empty;
            var warnings = new List<string>();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;
                serverAutoBackup = TryGetString(root, "autoBackupFileName")
                    ?? TryGetString(root, "autoBackupPath")
                    ?? string.Empty;
                if (root.TryGetProperty("warnings", out JsonElement warnEl) && warnEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement w in warnEl.EnumerateArray())
                    {
                        if (w.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(w.GetString()))
                        {
                            warnings.Add(w.GetString()!);
                        }
                    }
                }
            }
            catch { }

            string snapNote = !string.IsNullOrEmpty(serverAutoBackup)
                ? $"服务端已自动留存导入前安全快照（{Path.GetFileName(serverAutoBackup)}）。"
                : (!string.IsNullOrEmpty(localSnap) ? $"本机已自动留存导入前安全快照（{Path.GetFileName(localSnap)}）。" : string.Empty);

            var ok = new SaveBackupOperationResult
            {
                Success = true,
                OutputPath = zipPath,
                AutoSnapshotPath = !string.IsNullOrEmpty(serverAutoBackup) ? serverAutoBackup : localSnap,
                UsedServerApi = true,
                Message = $"存档导入成功！重新进入游戏或重连即可看到恢复后的存档。{snapNote}"
            };
            ok.Warnings.AddRange(warnings);
            return ok;
        }
        catch (Exception ex)
        {
            return FailOp($"请求服务端导入存档失败：{ex.Message}");
        }
    }

    private static void AttachPlayerHeaders(HttpRequestMessage req, string? playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName)) return;
        string trimmed = playerName.Trim();
        // 严格对齐服务端 CustomRuleEndpoints.ResolveUsernameFromHeaders：
        // X-Bazaar-Username-Utf8 为 RFC3986 百分号 UTF-8 编码，X-Username-B64 为 Base64 UTF-8 兜底
        req.Headers.TryAddWithoutValidation("X-Bazaar-Username-Utf8", Uri.EscapeDataString(trimmed));
        req.Headers.TryAddWithoutValidation("X-Username-B64", Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmed)));
    }

    private static async Task<string> ReadErrorSummaryAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            string body = await resp.Content.ReadAsStringAsync(ct);
            return TryExtractJsonMessage(body) ?? (string.IsNullOrWhiteSpace(body) ? resp.ReasonPhrase ?? "未知错误" : body[..Math.Min(200, body.Length)]);
        }
        catch
        {
            return resp.ReasonPhrase ?? "未知错误";
        }
    }

    private static string? TryExtractJsonMessage(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return TryGetString(doc.RootElement, "error")
                ?? TryGetString(doc.RootElement, "message")
                ?? TryGetString(doc.RootElement, "detail");
        }
        catch
        {
            return null;
        }
    }

    private static void TryRestoreRawStandaloneSnapshot(string snapshotZipPath, string stateDir)
    {
        using var archive = ZipFile.OpenRead(snapshotZipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            string? target = norm switch
            {
                "standalone/bazaar.db" => Path.Combine(stateDir, "bazaar.db"),
                "standalone/bazaar.db-wal" => Path.Combine(stateDir, "bazaar.db-wal"),
                "standalone/mods_state.json" => Path.Combine(stateDir, "mods_state.json"),
                _ => null
            };
            if (target == null) continue;
            string tmp = ExtractEntryToTempFile(entry, target, MaxSingleEntryBytes);
            File.Move(tmp, target, overwrite: true);
        }
        string shmTarget = Path.Combine(stateDir, "bazaar.db-shm");
        try { if (File.Exists(shmTarget)) File.Delete(shmTarget); } catch { }
    }

    private static void RotateAutoSnapshots(string snapshotDir, int keep)
        => RotateAutoSnapshotsByPattern(snapshotDir, $"auto_before_import_*{BackupFileExtension}", keep);

    private static void RotateAutoSnapshotsByPattern(string snapshotDir, string pattern, int keep)
    {
        try
        {
            List<FileInfo> files = Directory.GetFiles(snapshotDir, pattern, SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            for (int i = Math.Max(1, keep); i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch { }
    }

    private static string NormalizeAndValidateEntryName(string rawName, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "备份包包含空文件名条目。";
            return string.Empty;
        }

        if (rawName.Contains('\0'))
        {
            error = "备份包条目名包含非法空字符。";
            return string.Empty;
        }

        string normalized = rawName.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            (normalized.Length >= 2 && normalized[1] == ':'))
        {
            error = $"检测到绝对路径越界条目（Zip-Slip 防护拦截）：{rawName}";
            return string.Empty;
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "." || seg == "..")
            {
                error = $"检测到目录穿越条目（Zip-Slip 防护拦截）：{rawName}";
                return string.Empty;
            }
            string stem = Path.GetFileNameWithoutExtension(seg);
            if (ReservedDeviceNames.Contains(stem))
            {
                error = $"检测到 Windows 保留设备名条目：{rawName}";
                return string.Empty;
            }
        }

        string ext = Path.GetExtension(normalized.TrimEnd('/'));
        if (!string.IsNullOrEmpty(ext) && ForbiddenExtensions.Contains(ext))
        {
            error = $"备份包包含禁止的可执行/脚本后缀文件：{rawName}";
            return string.Empty;
        }

        return normalized;
    }

    private static (long Bytes, string Sha256Hex, byte[]? Captured, byte[] HeadBytes, string? Error) InspectEntryStreaming(
        ZipArchiveEntry entry,
        long maxBytes,
        bool captureBytes)
    {
        using Stream stream = entry.Open();
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var captureMs = captureBytes ? new MemoryStream() : null;
        byte[] buf = new byte[65536];
        byte[] head = new byte[SqliteMagicHeader.Length];
        int headFilled = 0;
        long total = 0;
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return (total, string.Empty, null, Array.Empty<byte>(),
                    $"备份条目 {entry.FullName} 实际解压体积超出保护上限（{maxBytes / (1024 * 1024)} MB），疑似异常压缩包。");
            }
            hasher.AppendData(buf, 0, read);
            if (headFilled < head.Length)
            {
                int copy = Math.Min(read, head.Length - headFilled);
                Buffer.BlockCopy(buf, 0, head, headFilled, copy);
                headFilled += copy;
            }
            captureMs?.Write(buf, 0, read);
        }

        string shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        byte[] finalHead = headFilled == head.Length ? head : head[..headFilled];
        return (total, shaHex, captureMs?.ToArray(), finalHead, null);
    }

    private static string ExtractEntryToTempFile(ZipArchiveEntry entry, string targetPath, long maxBytes)
    {
        string tmp = targetPath + $".tmp_{Guid.NewGuid():N}";
        try
        {
            using Stream inStream = entry.Open();
            using var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            byte[] buf = new byte[65536];
            long total = 0;
            int read;
            while ((read = inStream.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidOperationException($"备份条目 {entry.FullName} 解压体积超出保护上限（{maxBytes / (1024 * 1024)} MB）。");
                }
                outFs.Write(buf, 0, read);
            }
            return tmp;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static bool HasSqliteHeaderMagicFile(string filePath)
    {
        try
        {
            byte[] header = new byte[SqliteMagicHeader.Length];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(header, 0, header.Length);
            return read == SqliteMagicHeader.Length && header.AsSpan().SequenceEqual(SqliteMagicHeader);
        }
        catch
        {
            return false;
        }
    }

    private static (long SizeBytes, string Sha256Hex) CopyFileSharedAndHash(string srcPath, string dstPath)
    {
        using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[65536];
        long total = 0;
        int read;
        while ((read = src.Read(buf, 0, buf.Length)) > 0)
        {
            dst.Write(buf, 0, read);
            hasher.AppendData(buf, 0, read);
            total += read;
        }
        return (total, Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant());
    }

    private static void WriteZipEntryFromFile(ZipArchive archive, string entryName, string filePath)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream dst = entry.Open();
        using var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        src.CopyTo(dst, 65536);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return string.Empty;
    }

    private static string? TryReadPlayerNameFromPrefsBytes(byte[]? prefsBytes)
    {
        if (prefsBytes == null || prefsBytes.Length == 0) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(prefsBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return TryGetString(doc.RootElement, "playerName") ?? TryGetString(doc.RootElement, "accountUsername");
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAtomicFile(string targetPath, byte[] bytes)
    {
        string tmp = targetPath + $".tmp_{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, byte[] data)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static string ComputeSha256Hex(byte[] bytes)
    {
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string? TryGetString(JsonElement obj, string prop)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
            {
                return p.Value.GetString();
            }
        }
        return null;
    }

    private static int? TryGetInt(JsonElement obj, string prop)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int v))
            {
                return v;
            }
        }
        return null;
    }

    private static string SanitizeFileNameSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (char c in raw.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c)) continue;
            sb.Append(c);
            if (sb.Length >= 20) break;
        }
        return sb.ToString();
    }

    private static SaveBackupInspectionResult FailInspect(string msg) => new()
    {
        IsValid = false,
        ErrorMessage = msg
    };

    private static SaveBackupOperationResult FailOp(string msg) => new()
    {
        Success = false,
        Message = msg
    };
}
