using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.Storage;

namespace BazaarServer.Accounts;

/// <summary>
/// 双端（PC Hub / PC 浏览器工作台 / 安卓局内控制台）统一便携存档备份与恢复服务：
/// - 统一采用 `.bazaarsave.zip`（schemaVersion=1），跨 PC ↔ 安卓 ↔ 远端自建服无缝互通；
/// - 严格零密钥/零令牌/零私服地址脱敏（严禁导出 AuthSecretHash、AccountTokens、BoundEmail、ServerBase 等敏感信息）；
/// - 导入前强制在 `<stateDir>/save-backups/` 生成自动安全快照并轮转保留最近 5 份；
/// - 严格执行 Zip-Slip 路径穿越拦截、白名单条目校验、Zip Bomb 字节上限、JSON/SQLite 魔数与结构校验；
/// - 同时兼容解析纯 JSON 便携包（`account-save.json`）与 PC Hub 离线导出的本地单机包（`standalone/bazaar.db`），
///   并以单事务原子写入目标 SQLite 数据库，提交后再刷新内存缓存。
/// </summary>
public sealed class AccountSaveBackupService
{
    public const string BackupFormatId = "bazaar-save-backup";
    public const int CurrentSchemaVersion = 1;
    public const int MaxForwardCompatibleSchemaVersion = 10;
    // 取消人为 8 MB/16 MB/24 MB 业务小上限，仅保留防极端恶意压缩炸弹的流式兜底护栏
    public const long MaxBackupZipBytes = 512L * 1024 * 1024;
    public const int MaxZipEntries = 32;
    public const long MaxSingleEntryBytes = 1024L * 1024 * 1024;
    public const long MaxTotalExtractedBytes = 1024L * 1024 * 1024;
    public const int MaxAutoSnapshotsPerAccount = 5;                // 每账号导入前自动快照轮转保留份数
    public const int MaxImportedGhostLineups = 50;                  // 最多导入自定义对手方案数
    public const int MaxImportedSeasonTracks = 32;                  // 最多导入赛季进度行数

    private static readonly byte[] Sqlite3HeaderMagic = "SQLite format 3\0"u8.ToArray();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> AllowedZipEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifest.json",
        "account-save.json",
        "client-prefs.json",
        "standalone/bazaar.db",
        "standalone/bazaar.db-wal",
        "standalone/bazaar.db-shm",
        "standalone/mods_state.json",
    };

    private static readonly HashSet<string> ForbiddenExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".bat", ".cmd", ".ps1", ".sh", ".py", ".js", ".vbs",
        ".msi", ".so", ".dylib", ".com", ".scr", ".pif", ".hta", ".jar",
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly Persistence _db;
    private readonly AccountStore _accounts;
    private readonly PlayerRuleStore _rules;

    public AccountSaveBackupService(Persistence db, AccountStore accounts, PlayerRuleStore rules)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
    }

    // ── DTO 模型 ─────────────────────────────────────────────────────────────

    public sealed class SaveBackupManifest
    {
        public string Format { get; set; } = BackupFormatId;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Scope { get; set; } = "account";
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public string AppVersion { get; set; } = "";
        public string SourcePlatform { get; set; } = "server";
        public string AccountUsername { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public bool HasAccountProfile { get; set; }
        public bool HasActiveRun { get; set; }
        public bool HasCustomRules { get; set; }
        public bool HasGhostLineups { get; set; }
        public bool HasStandaloneDb { get; set; }
        public string ContentSha256 { get; set; } = "";
    }

    public sealed class SeasonTrackBackupDto
    {
        public int SeasonId { get; set; }
        public int Experience { get; set; }
        public bool IsPaid { get; set; } = true;
        public int[] ClaimedFreeRewardTiers { get; set; } = Array.Empty<int>();
        public int[] ClaimedPaidRewardTiers { get; set; } = Array.Empty<int>();
        public int ClaimedFreeInfiniteTierCount { get; set; }
        public int ClaimedPaidInfiniteTierCount { get; set; }
    }

    public sealed class RunGhostBackupDto
    {
        public int Day { get; set; }
        public string Kind { get; set; } = "";
        public string GhostJson { get; set; } = "";
    }

    public sealed class ActiveRunBackupDto
    {
        public string RunId { get; set; } = "";
        public int Hero { get; set; }
        public int PlayMode { get; set; }
        public string GameModeId { get; set; } = "";
        public uint Day { get; set; }
        public uint Hour { get; set; }
        public uint Victories { get; set; }
        public uint Defeats { get; set; }
        public int Prestige { get; set; }
        public int Gold { get; set; }
        public int Income { get; set; }
        public int State { get; set; }
        public DateTime SavedAtUtc { get; set; }
        public string Snapshot { get; set; } = "";
        public bool IsCustomRule { get; set; }
        public string ModeId { get; set; } = "standard";
        public string PresetId { get; set; } = "PureOfficial";
        public string MutatorsJson { get; set; } = "[]";
        public string DailySeedDate { get; set; } = "";
        public int MaxFloor { get; set; }
        public int Score { get; set; }
        public string RulesJson { get; set; } = "";
        public bool IsTainted { get; set; }
        public List<RunGhostBackupDto> RunGhosts { get; set; } = new();
    }

    public sealed class GhostLineupBackupDto
    {
        public string LineupId { get; set; } = "";
        public string Name { get; set; } = "";
        public int DaysCount { get; set; }
        public string LineupJson { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    public sealed class AccountSaveBackupPayload
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public string Username { get; set; } = "";
        public int RunsCompleted { get; set; }
        public int Victories { get; set; }
        public int Defeats { get; set; }
        public uint BestDay { get; set; }
        public AccountStore.CareerSnapshotDto Career { get; set; } = new();
        public string CustomRulesJson { get; set; } = "";
        public string ChallengesJson { get; set; } = "";
        public List<SeasonTrackBackupDto> SeasonProgress { get; set; } = new();
        public List<GhostLineupBackupDto> GhostLineups { get; set; } = new();
        public ActiveRunBackupDto? ActiveRun { get; set; }
    }

    public sealed record SaveBackupExportResult(
        byte[] ZipBytes,
        string SuggestedFileName,
        string ContentSha256,
        SaveBackupManifest Manifest);

    public sealed record SaveBackupSummary(
        string Username,
        int RunsCompleted,
        int Victories,
        int Defeats,
        uint BestDay,
        int Gems,
        int UnopenedChestCount,
        int OpenedCollectibleCount,
        bool HasActiveRun,
        string? ActiveRunHero,
        uint ActiveRunDay,
        uint ActiveRunHour,
        int GhostLineupCount,
        int SeasonProgressCount,
        bool HasCustomRules,
        int AutoSnapshotCount);

    public sealed record SaveBackupImportResult(
        bool Ok,
        string? ErrorCode,
        string Message,
        string RestoredUsername,
        string SourceUsername,
        bool ImportedActiveRun,
        int ImportedGhostLineups,
        int ImportedSeasonTracks,
        int ImportedCollectibles,
        string? AutoBackupFileName);

    // ── 摘要查询 ─────────────────────────────────────────────────────────────

    public SaveBackupSummary GetSummary(AccountStore.Account account, string? stateDir = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        _accounts.FlushPendingAccountSaves();
        _db.FlushAccountPendingSaves(account.AccountId);

        var career = _accounts.ExportPortableCareerSnapshot(account);
        var activeRun = _db.LoadLatestActiveRun(account.AccountId);
        var seasons = LoadAllSeasonTracksForAccount(account.AccountId);
        var lineups = LoadAllGhostLineupsRaw(account.AccountId);
        string customRulesJson = _db.LoadAccountCustomRules(account.AccountId);

        int autoSnapCount = CountAutoSnapshots(stateDir ?? ResolveStateDirFromDbPath(), account.AccountId);

        return new SaveBackupSummary(
            Username: account.Username,
            RunsCompleted: account.RunsCompleted,
            Victories: account.Victories,
            Defeats: account.Defeats,
            BestDay: account.BestDay,
            Gems: career.Gems ?? account.Gems,
            UnopenedChestCount: career.UnopenedChestCount ?? account.UnopenedChestCount,
            OpenedCollectibleCount: career.OpenedCardSkinIds?.Count ?? 0,
            HasActiveRun: activeRun != null,
            ActiveRunHero: activeRun != null ? activeRun.Hero.ToString() : null,
            ActiveRunDay: activeRun?.Day ?? 0,
            ActiveRunHour: activeRun?.Hour ?? 0,
            GhostLineupCount: lineups.Count,
            SeasonProgressCount: seasons.Count,
            HasCustomRules: !string.IsNullOrWhiteSpace(customRulesJson),
            AutoSnapshotCount: autoSnapCount);
    }

    // ── 导出 ─────────────────────────────────────────────────────────────────

    public SaveBackupExportResult ExportAccountBackupZip(
        AccountStore.Account account,
        string sourcePlatform = "server",
        string? appVersion = null)
    {
        ArgumentNullException.ThrowIfNull(account);

        _accounts.FlushPendingAccountSaves();
        _db.FlushAccountPendingSaves(account.AccountId);

        var payload = BuildAccountBackupPayload(account);
        byte[] payloadBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
        string payloadSha = ComputeSha256Hex(payloadBytes);

        string resolvedVersion = !string.IsNullOrWhiteSpace(appVersion)
            ? appVersion.Trim()
            : ResolveServerVersion();

        var manifest = new SaveBackupManifest
        {
            Format = BackupFormatId,
            SchemaVersion = CurrentSchemaVersion,
            Scope = "account",
            ExportedAtUtc = payload.ExportedAtUtc,
            AppVersion = resolvedVersion,
            SourcePlatform = string.IsNullOrWhiteSpace(sourcePlatform) ? "server" : sourcePlatform.Trim(),
            AccountUsername = payload.Username,
            HasAccountProfile = true,
            HasActiveRun = payload.ActiveRun != null,
            HasCustomRules = !string.IsNullOrWhiteSpace(payload.CustomRulesJson),
            HasGhostLineups = payload.GhostLineups.Count > 0,
            HasStandaloneDb = false,
            ContentSha256 = payloadSha,
        };

        byte[] manifestBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, JsonOpts));

        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(archive, "manifest.json", manifestBytes);
                WriteZipEntry(archive, "account-save.json", payloadBytes);
            }
            zipBytes = ms.ToArray();
        }

        string safeName = SanitizeFileNameStem(account.Username);
        string fileName = $"bazaar_save_{safeName}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.bazaarsave.zip";
        return new SaveBackupExportResult(zipBytes, fileName, payloadSha, manifest);
    }

    // ── 导入 ─────────────────────────────────────────────────────────────────

    public SaveBackupImportResult ImportAccountBackupZip(
        AccountStore.Account targetAccount,
        byte[] zipBytes,
        string? stateDir = null,
        bool markImportedRunTainted = false,
        SessionStore? sessions = null,
        string? preferredSourceUsername = null)
    {
        if (targetAccount == null)
            return Fail("AUTH_REQUIRED", "目标账号无效，请先登录。");

        if (zipBytes == null || zipBytes.Length == 0)
            return Fail("EMPTY_FILE", "存档备份包内容为空。");

        if (zipBytes.Length > MaxBackupZipBytes)
            return Fail("FILE_TOO_LARGE", $"存档备份包体积超出安全上限（最大 {MaxBackupZipBytes / (1024 * 1024)} MB）。");

        using var ms = new MemoryStream(zipBytes, writable: false);
        return ImportAccountBackupZipStream(
            targetAccount,
            ms,
            stateDir: stateDir,
            markImportedRunTainted: markImportedRunTainted,
            sessions: sessions,
            preferredSourceUsername: preferredSourceUsername);
    }

    public SaveBackupImportResult ImportAccountBackupZipFile(
        AccountStore.Account targetAccount,
        string zipFilePath,
        string? stateDir = null,
        bool markImportedRunTainted = false,
        SessionStore? sessions = null,
        string? preferredSourceUsername = null)
    {
        if (targetAccount == null)
            return Fail("AUTH_REQUIRED", "目标账号无效，请先登录。");

        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
            return Fail("EMPTY_FILE", "存档备份文件不存在。");

        var fi = new FileInfo(zipFilePath);
        if (fi.Length <= 0)
            return Fail("EMPTY_FILE", "存档备份包内容为空。");

        if (fi.Length > MaxBackupZipBytes)
            return Fail("FILE_TOO_LARGE", $"存档备份包体积超出安全上限（最大 {MaxBackupZipBytes / (1024 * 1024)} MB）。");

        using var fs = new FileStream(zipFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ImportAccountBackupZipStream(
            targetAccount,
            fs,
            stateDir: stateDir,
            markImportedRunTainted: markImportedRunTainted,
            sessions: sessions,
            preferredSourceUsername: preferredSourceUsername);
    }

    public SaveBackupImportResult ImportAccountBackupZipStream(
        AccountStore.Account targetAccount,
        Stream zipStream,
        string? stateDir = null,
        bool markImportedRunTainted = false,
        SessionStore? sessions = null,
        string? preferredSourceUsername = null)
    {
        if (targetAccount == null)
            return Fail("AUTH_REQUIRED", "目标账号无效，请先登录。");

        if (zipStream == null || !zipStream.CanRead)
            return Fail("EMPTY_FILE", "存档备份包内容为空。");

        string extractTempDir = Path.Combine(Path.GetTempPath(), $"bazaar_save_extract_{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractTempDir);

        try
        {
            // 1. 流式严格解压校验（Zip-Slip / Zip-Bomb / 白名单条目 / 危险扩展名；大单机库直落临时文件零堆拷贝）
            Dictionary<string, string> entryFiles;
            try
            {
                entryFiles = ExtractWhitelistedEntriesToTempDirSafely(zipStream, extractTempDir);
            }
            catch (InvalidDataException ex)
            {
                return Fail("INVALID_ARCHIVE", ex.Message);
            }
            catch (Exception ex)
            {
                return Fail("INVALID_ARCHIVE", $"无法解析存档备份包（请确认是合法的 .bazaarsave.zip 文件）：{ex.Message}");
            }

            if (!entryFiles.TryGetValue("manifest.json", out string? manifestPath))
                return Fail("MISSING_MANIFEST", "备份包缺少 manifest.json，不是合法的大盗扎存档包。");

            byte[] manifestBytes = File.ReadAllBytes(manifestPath);
            SaveBackupManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<SaveBackupManifest>(manifestBytes, JsonOpts);
            }
            catch
            {
                return Fail("INVALID_MANIFEST", "备份包 manifest.json 格式损坏，已拒绝导入。");
            }

            if (manifest == null || !string.Equals(manifest.Format, BackupFormatId, StringComparison.OrdinalIgnoreCase))
                return Fail("INVALID_FORMAT", "备份包格式标识不匹配，仅支持大盗扎标准 .bazaarsave.zip 存档包。");

            if (manifest.SchemaVersion < 1 || manifest.SchemaVersion > MaxForwardCompatibleSchemaVersion)
                return Fail("UNSUPPORTED_VERSION", $"不支持的存档格式版本 v{manifest.SchemaVersion}（当前支持 v1~v{MaxForwardCompatibleSchemaVersion}）。");

            // 若清单带有 files[].sha256，强制流式校验每一项完整性
            string? filesCheckErr = ValidateManifestFilesSha256(manifestBytes, entryFiles);
            if (filesCheckErr != null)
                return Fail("CHECKSUM_MISMATCH", filesCheckErr);

            // 2. 解析负载：优先标准 account-save.json；兼容 PC Hub / 安卓离线导出的 standalone/bazaar.db
            AccountSaveBackupPayload? payload;
            if (entryFiles.TryGetValue("account-save.json", out string? accountJsonPath))
            {
                byte[] accountJsonBytes = File.ReadAllBytes(accountJsonPath);
                if (!string.IsNullOrWhiteSpace(manifest.ContentSha256) && manifest.HasAccountProfile)
                {
                    string actualSha = ComputeSha256Hex(accountJsonBytes);
                    if (!string.Equals(actualSha, manifest.ContentSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail("CHECKSUM_MISMATCH", "存档包内容校验（SHA-256）不匹配，文件可能已损坏或被截断，已拒绝导入。");
                    }
                }

                try
                {
                    payload = JsonSerializer.Deserialize<AccountSaveBackupPayload>(accountJsonBytes, JsonOpts);
                }
                catch (Exception ex)
                {
                    return Fail("INVALID_PAYLOAD", $"存档内容 account-save.json 解析失败：{ex.Message}");
                }
            }
            else if (entryFiles.TryGetValue("standalone/bazaar.db", out string? dbFilePath))
            {
                if (!HasSqliteHeaderMagicFile(dbFilePath))
                    return Fail("INVALID_SQLITE", "离线单机存档中的 bazaar.db 文件头非法，已拒绝导入。");

                entryFiles.TryGetValue("standalone/bazaar.db-wal", out string? walFilePath);
                string? clientPrefsPlayerName = entryFiles.TryGetValue("client-prefs.json", out string? prefsPath)
                    ? TryReadPlayerNameFromClientPrefsFile(prefsPath)
                    : null;
                string? sourceHintName = FirstNonEmpty(
                    preferredSourceUsername,
                    manifest.AccountUsername,
                    manifest.PlayerName,
                    clientPrefsPlayerName,
                    targetAccount.Username);

                try
                {
                    // 严禁把跨平台打包来的 bazaar.db-shm 写入目标 SQLite 临时目录（交由本机 SQLite 自动重建安全索引）
                    payload = ExtractAccountPayloadFromStandaloneSqliteFile(
                        dbFilePath,
                        walFilePath,
                        sourceHintName);
                }
                catch (Exception ex)
                {
                    return Fail("SQLITE_READ_FAILED", $"读取离线单机存档数据库失败：{ex.Message}");
                }

                if (payload == null)
                    return Fail("NO_ACCOUNT_IN_DB", "离线单机存档数据库中未找到任何有效玩家账号记录。");
            }
            else
            {
                return Fail("EMPTY_ARCHIVE", "备份包内既无 account-save.json 也无 standalone/bazaar.db，无法恢复存档。");
            }

            if (payload == null)
                return Fail("INVALID_PAYLOAD", "存档负载为空，已拒绝导入。");

            string? validationErr = ValidateAndNormalizePayload(payload);
            if (validationErr != null)
                return Fail("INVALID_PAYLOAD", validationErr);

            // 3. 导入前自动为当前账号创建本地安全快照（防误操作，轮转保留最新 5 份）
            string resolvedStateDir = !string.IsNullOrWhiteSpace(stateDir)
                ? stateDir
                : ResolveStateDirFromDbPath();

            string? autoBackupFileName = null;
            try
            {
                autoBackupFileName = CreatePreImportAutoSnapshot(targetAccount, resolvedStateDir);
            }
            catch (Exception ex)
            {
                return Fail("PRE_BACKUP_FAILED", $"导入前创建本地安全快照失败，已安全中止导入以避免覆盖风险：{ex.Message}");
            }

            // 4. 在单事务中原子写入目标账号全部存档数据（严禁触碰 auth_secret_hash / account_tokens / mode_leaderboards / pvp_ghosts）
            return CommitImportedPayload(
                targetAccount,
                payload,
                autoBackupFileName,
                markImportedRunTainted,
                sessions);
        }
        finally
        {
            try { SqliteConnection.ClearAllPools(); } catch { }
            try { if (Directory.Exists(extractTempDir)) Directory.Delete(extractTempDir, recursive: true); } catch { }
        }
    }

    private SaveBackupImportResult CommitImportedPayload(
        AccountStore.Account targetAccount,
        AccountSaveBackupPayload payload,
        string? autoBackupFileName,
        bool markImportedRunTainted,
        SessionStore? sessions)
    {
        _accounts.FlushPendingAccountSaves();
        _db.FlushAccountPendingSaves(targetAccount.AccountId);

        string targetAccIdD = targetAccount.AccountId.ToString("D");
        string nowIso = DateTime.UtcNow.ToString("O");

        // 保留目标账号原有的 BoundEmail（便携存档已剥离邮箱，不覆盖目标账号绑定关系）
        var careerToSave = SanitizeCareerForImport(payload.Career, targetAccount.BoundEmail);
        string careerJson = JsonSerializer.Serialize(careerToSave, CompactJsonOpts);

        bool importedActiveRun = false;
        int importedLineups = 0;
        int importedSeasons = 0;

        try
        {
            _db.ExecuteWrite((conn, tx) =>
            {
                // 4a. 更新 accounts 进度、生涯、藏品与自定义规则（保活身份/口令/角色）
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO accounts (
                            account_id, username, identity_key, runs_completed, victories, defeats, best_day,
                            created_at, last_seen, career_json, custom_rules_json, auth_secret_hash, role, last_ping_ms)
                        VALUES ($id, $u, $k, $rc, $w, $l, $bd, $ca, $ls, $cj, $cr, $ash, $role, $ping)
                        ON CONFLICT(account_id) DO UPDATE SET
                            runs_completed = excluded.runs_completed,
                            victories = excluded.victories,
                            defeats = excluded.defeats,
                            best_day = excluded.best_day,
                            last_seen = excluded.last_seen,
                            career_json = excluded.career_json,
                            custom_rules_json = excluded.custom_rules_json;
                        DELETE FROM account_custom_rules WHERE account_id = $id;
                        """;
                    cmd.Parameters.AddWithValue("$id", targetAccIdD);
                    cmd.Parameters.AddWithValue("$u", targetAccount.Username);
                    cmd.Parameters.AddWithValue("$k", targetAccount.IdentityKey);
                    cmd.Parameters.AddWithValue("$rc", Math.Max(0, payload.RunsCompleted));
                    cmd.Parameters.AddWithValue("$w", Math.Max(0, payload.Victories));
                    cmd.Parameters.AddWithValue("$l", Math.Max(0, payload.Defeats));
                    cmd.Parameters.AddWithValue("$bd", (int)Math.Min(payload.BestDay, 9999u));
                    cmd.Parameters.AddWithValue("$ca", targetAccount.CreatedAt.ToString("O"));
                    cmd.Parameters.AddWithValue("$ls", nowIso);
                    cmd.Parameters.AddWithValue("$cj", careerJson);
                    cmd.Parameters.AddWithValue("$cr", payload.CustomRulesJson ?? "");
                    cmd.Parameters.AddWithValue("$ash", targetAccount.AuthSecretHash ?? "");
                    cmd.Parameters.AddWithValue("$role", string.IsNullOrWhiteSpace(targetAccount.Role) ? "player" : targetAccount.Role);
                    cmd.Parameters.AddWithValue("$ping", Math.Max(0, targetAccount.LastPingMs));
                    cmd.ExecuteNonQuery();
                }

                // 4a-2. 同步写入 accounts 表的本地段位与全闪卡开关列（兼容旧库无列时跳过）
                if (ColumnExists(conn, "accounts", "local_rank_tier") &&
                    ColumnExists(conn, "accounts", "unlock_all_foil_card_skins"))
                {
                    using var prefCmd = conn.CreateCommand();
                    prefCmd.Transaction = tx;
                    prefCmd.CommandText = """
                        UPDATE accounts
                        SET local_rank_tier = $rt,
                            local_rank_division = $rd,
                            local_rank_points = $rp,
                            local_rank_rating = $rr,
                            local_rank_display_enabled = $rde,
                            unlock_all_foil_card_skins = $uf,
                            auto_equip_all_foil_skins = $af
                        WHERE account_id = $id;
                        """;
                    prefCmd.Parameters.AddWithValue("$rt", careerToSave.LocalRankTier ?? AccountStore.LocalRankMinTier);
                    prefCmd.Parameters.AddWithValue("$rd", careerToSave.LocalRankDivision ?? AccountStore.LocalRankLowestDivision);
                    prefCmd.Parameters.AddWithValue("$rp", careerToSave.LocalRankPoints ?? 0);
                    prefCmd.Parameters.AddWithValue("$rr", careerToSave.LocalRankRating ?? AccountStore.LocalRankDefaultRating);
                    prefCmd.Parameters.AddWithValue("$rde", (careerToSave.LocalRankDisplayEnabled ?? true) ? 1 : 0);
                    prefCmd.Parameters.AddWithValue("$uf", (careerToSave.UnlockAllFoilCardSkins ?? false) ? 1 : 0);
                    prefCmd.Parameters.AddWithValue("$af", (careerToSave.AutoEquipAllFoilSkins ?? false) ? 1 : 0);
                    prefCmd.Parameters.AddWithValue("$id", targetAccIdD);
                    prefCmd.ExecuteNonQuery();
                }

                // 4b. 恢复挑战进度
                if (!string.IsNullOrWhiteSpace(payload.ChallengesJson))
                {
                    using var chCmd = conn.CreateCommand();
                    chCmd.Transaction = tx;
                    chCmd.CommandText = """
                        INSERT INTO account_challenges (account_id, challenges_json, updated_at)
                        VALUES ($id, $json, $ua)
                        ON CONFLICT(account_id) DO UPDATE SET
                            challenges_json = excluded.challenges_json,
                            updated_at = excluded.updated_at;
                        """;
                    chCmd.Parameters.AddWithValue("$id", targetAccIdD);
                    chCmd.Parameters.AddWithValue("$json", payload.ChallengesJson);
                    chCmd.Parameters.AddWithValue("$ua", nowIso);
                    chCmd.ExecuteNonQuery();
                }

                // 4c. 恢复赛季通行证进度
                if (payload.SeasonProgress != null && payload.SeasonProgress.Count > 0)
                {
                    foreach (var s in payload.SeasonProgress.Take(MaxImportedSeasonTracks))
                    {
                        int sid = Math.Clamp(s.SeasonId > 0 ? s.SeasonId : 2, 1, 999);
                        using var sCmd = conn.CreateCommand();
                        sCmd.Transaction = tx;
                        sCmd.CommandText = """
                            INSERT INTO account_season_progress (
                                account_id, season_id, experience, is_paid,
                                claimed_free_tiers_json, claimed_paid_tiers_json,
                                claimed_free_infinite_count, claimed_paid_infinite_count, updated_at)
                            VALUES ($id, $sid, $exp, $paid, $freeJson, $paidJson, $freeInf, $paidInf, $ua)
                            ON CONFLICT(account_id, season_id) DO UPDATE SET
                                experience = excluded.experience,
                                is_paid = excluded.is_paid,
                                claimed_free_tiers_json = excluded.claimed_free_tiers_json,
                                claimed_paid_tiers_json = excluded.claimed_paid_tiers_json,
                                claimed_free_infinite_count = excluded.claimed_free_infinite_count,
                                claimed_paid_infinite_count = excluded.claimed_paid_infinite_count,
                                updated_at = excluded.updated_at;
                            """;
                        sCmd.Parameters.AddWithValue("$id", targetAccIdD);
                        sCmd.Parameters.AddWithValue("$sid", sid);
                        sCmd.Parameters.AddWithValue("$exp", Math.Max(0, s.Experience));
                        sCmd.Parameters.AddWithValue("$paid", s.IsPaid ? 1 : 0);
                        sCmd.Parameters.AddWithValue("$freeJson", JsonSerializer.Serialize(s.ClaimedFreeRewardTiers ?? Array.Empty<int>()));
                        sCmd.Parameters.AddWithValue("$paidJson", JsonSerializer.Serialize(s.ClaimedPaidRewardTiers ?? Array.Empty<int>()));
                        sCmd.Parameters.AddWithValue("$freeInf", Math.Max(0, s.ClaimedFreeInfiniteTierCount));
                        sCmd.Parameters.AddWithValue("$paidInf", Math.Max(0, s.ClaimedPaidInfiniteTierCount));
                        sCmd.Parameters.AddWithValue("$ua", nowIso);
                        sCmd.ExecuteNonQuery();
                        importedSeasons++;
                    }
                }

                // 4d. 恢复自定义对手方案（先清目标账号既有方案再写入，防止跨账号 lineup_id 主键冲突）
                if (payload.GhostLineups != null && payload.GhostLineups.Count > 0)
                {
                    using (var delLineups = conn.CreateCommand())
                    {
                        delLineups.Transaction = tx;
                        delLineups.CommandText = "DELETE FROM player_ghost_lineups WHERE account_id = $aid;";
                        delLineups.Parameters.AddWithValue("$aid", targetAccIdD);
                        delLineups.ExecuteNonQuery();
                    }

                    foreach (var l in payload.GhostLineups.Take(MaxImportedGhostLineups))
                    {
                        if (string.IsNullOrWhiteSpace(l.LineupJson) || !IsValidJsonObject(l.LineupJson))
                            continue;

                        string newLineupId = "gl_" + Guid.NewGuid().ToString("N")[..12];
                        string patchedLineupJson = PatchJsonRootStringProperty(l.LineupJson, "lineupId", newLineupId);

                        using var insL = conn.CreateCommand();
                        insL.Transaction = tx;
                        insL.CommandText = """
                            INSERT INTO player_ghost_lineups (
                                lineup_id, account_id, name, days_count, lineup_json, created_at, updated_at)
                            VALUES ($lid, $aid, $name, $dc, $json, $ca, $ua);
                            """;
                        insL.Parameters.AddWithValue("$lid", newLineupId);
                        insL.Parameters.AddWithValue("$aid", targetAccIdD);
                        insL.Parameters.AddWithValue("$name", AccountStore.SanitizeDisplayText(l.Name, 40) is { Length: > 0 } cleanName ? cleanName : "导入方案");
                        insL.Parameters.AddWithValue("$dc", Math.Clamp(l.DaysCount, 0, 99));
                        insL.Parameters.AddWithValue("$json", patchedLineupJson);
                        insL.Parameters.AddWithValue("$ca", (l.CreatedAtUtc == default ? DateTime.UtcNow : l.CreatedAtUtc).ToString("O"));
                        insL.Parameters.AddWithValue("$ua", nowIso);
                        insL.ExecuteNonQuery();
                        importedLineups++;
                    }
                }

                // 4e. 恢复进行中的活跃对局（若有）：先优雅结束目标账号旧活跃局，再以无碰撞新 RunId 写入导入局
                if (payload.ActiveRun != null && !string.IsNullOrWhiteSpace(payload.ActiveRun.Snapshot))
                {
                    using (var endOld = conn.CreateCommand())
                    {
                        endOld.Transaction = tx;
                        endOld.CommandText = """
                            UPDATE runs
                            SET is_ended = 1,
                                ended_reason = CASE WHEN ended_reason = '' THEN 'replaced_by_save_import' ELSE ended_reason END
                            WHERE account_id = $aid AND is_ended = 0;
                            """;
                        endOld.Parameters.AddWithValue("$aid", targetAccIdD);
                        endOld.ExecuteNonQuery();
                    }

                    string importedRunId = "run_imp_" + Guid.NewGuid().ToString("N")[..12];
                    string patchedSnapshot = PatchJsonRootStringProperty(payload.ActiveRun.Snapshot, "RunId", importedRunId);
                    string gameModeIdStr = Guid.TryParse(payload.ActiveRun.GameModeId, out var gmid)
                        ? gmid.ToString("D")
                        : Guid.Empty.ToString("D");

                    using (var insRun = conn.CreateCommand())
                    {
                        insRun.Transaction = tx;
                        insRun.CommandText = """
                            INSERT INTO runs (
                                run_id, account_id, hero, play_mode, game_mode_id, day, hour,
                                victories, defeats, prestige, gold, income, state, saved_at, snapshot,
                                is_ended, ended_reason, career_recorded, started_at, is_custom_rule,
                                tournament_session_id, mode_id, preset_id, mutators_json, daily_seed_date,
                                max_floor, score, final_rank, rules_json, is_tainted)
                            VALUES (
                                $rid, $aid, $hero, $pm, $gmid, $day, $hour,
                                $vic, $def, $pre, $gold, $inc, $state, $saved, $snap,
                                0, '', 0, $started, $icr,
                                '', $modeId, $presetId, $mutJson, $dailyDate,
                                $maxFloor, $score, 0, $rulesJson, $tainted);
                            """;
                        insRun.Parameters.AddWithValue("$rid", importedRunId);
                        insRun.Parameters.AddWithValue("$aid", targetAccIdD);
                        insRun.Parameters.AddWithValue("$hero", payload.ActiveRun.Hero);
                        insRun.Parameters.AddWithValue("$pm", payload.ActiveRun.PlayMode);
                        insRun.Parameters.AddWithValue("$gmid", gameModeIdStr);
                        insRun.Parameters.AddWithValue("$day", (int)Math.Min(payload.ActiveRun.Day, 999u));
                        insRun.Parameters.AddWithValue("$hour", (int)Math.Min(payload.ActiveRun.Hour, 99u));
                        insRun.Parameters.AddWithValue("$vic", (int)Math.Min(payload.ActiveRun.Victories, 999u));
                        insRun.Parameters.AddWithValue("$def", (int)Math.Min(payload.ActiveRun.Defeats, 999u));
                        insRun.Parameters.AddWithValue("$pre", Math.Clamp(payload.ActiveRun.Prestige, 0, 10000));
                        insRun.Parameters.AddWithValue("$gold", Math.Clamp(payload.ActiveRun.Gold, 0, 10_000_000));
                        insRun.Parameters.AddWithValue("$inc", Math.Clamp(payload.ActiveRun.Income, -10000, 1_000_000));
                        insRun.Parameters.AddWithValue("$state", payload.ActiveRun.State);
                        insRun.Parameters.AddWithValue("$saved", nowIso);
                        insRun.Parameters.AddWithValue("$snap", patchedSnapshot);
                        insRun.Parameters.AddWithValue("$started", (payload.ActiveRun.SavedAtUtc == default ? DateTime.UtcNow : payload.ActiveRun.SavedAtUtc).ToString("O"));
                        insRun.Parameters.AddWithValue("$icr", payload.ActiveRun.IsCustomRule ? 1 : 0);
                        insRun.Parameters.AddWithValue("$modeId", string.IsNullOrWhiteSpace(payload.ActiveRun.ModeId) ? "standard" : payload.ActiveRun.ModeId);
                        insRun.Parameters.AddWithValue("$presetId", string.IsNullOrWhiteSpace(payload.ActiveRun.PresetId) ? "PureOfficial" : payload.ActiveRun.PresetId);
                        insRun.Parameters.AddWithValue("$mutJson", string.IsNullOrWhiteSpace(payload.ActiveRun.MutatorsJson) ? "[]" : payload.ActiveRun.MutatorsJson);
                        insRun.Parameters.AddWithValue("$dailyDate", payload.ActiveRun.DailySeedDate ?? "");
                        insRun.Parameters.AddWithValue("$maxFloor", Math.Max(0, payload.ActiveRun.MaxFloor));
                        insRun.Parameters.AddWithValue("$score", Math.Max(0, payload.ActiveRun.Score));
                        insRun.Parameters.AddWithValue("$rulesJson", payload.ActiveRun.RulesJson ?? "");
                        insRun.Parameters.AddWithValue("$tainted", (markImportedRunTainted || payload.ActiveRun.IsTainted) ? 1 : 0);
                        insRun.ExecuteNonQuery();
                    }

                    if (payload.ActiveRun.RunGhosts != null && payload.ActiveRun.RunGhosts.Count > 0)
                    {
                        foreach (var rg in payload.ActiveRun.RunGhosts.Take(100))
                        {
                            if (string.IsNullOrWhiteSpace(rg.Kind) || string.IsNullOrWhiteSpace(rg.GhostJson))
                                continue;
                            using var rgCmd = conn.CreateCommand();
                            rgCmd.Transaction = tx;
                            rgCmd.CommandText = """
                                INSERT OR REPLACE INTO run_ghosts (run_id, day, kind, ghost_json, recorded_at)
                                VALUES ($rid, $day, $kind, $json, $rec);
                                """;
                            rgCmd.Parameters.AddWithValue("$rid", importedRunId);
                            rgCmd.Parameters.AddWithValue("$day", Math.Clamp(rg.Day, 1, 999));
                            rgCmd.Parameters.AddWithValue("$kind", rg.Kind.Trim());
                            rgCmd.Parameters.AddWithValue("$json", rg.GhostJson);
                            rgCmd.Parameters.AddWithValue("$rec", nowIso);
                            rgCmd.ExecuteNonQuery();
                        }
                    }

                    importedActiveRun = true;
                }
            });
        }
        catch (Exception ex)
        {
            return Fail("DB_COMMIT_FAILED", $"写入存档失败（已自动回滚且导入前备份完好）：{ex.Message}");
        }

        // 5. 事务提交成功后刷新内存缓存与活跃游戏会话
        _accounts.ReloadAccountFromDb(targetAccount.AccountId);
        _rules.InvalidateCache(targetAccount.AccountId);

        if (sessions != null)
        {
            var liveSession = sessions.GetByAccount(targetAccIdD);
            if (liveSession != null)
            {
                sessions.Remove(liveSession.Sid);
                SessionRegistry.Detach(liveSession.Sid);
            }
        }

        int collectibleCount = careerToSave.OpenedCardSkinIds?.Count ?? 0;
        string summaryMsg =
            $"存档导入成功（来源：{payload.Username} → 当前账号：{targetAccount.Username}；" +
            $"藏品 {collectibleCount} 件、赛季 {importedSeasons} 条、方案 {importedLineups} 套" +
            $"{(importedActiveRun ? "、含进行中对局" : "")}）。导入前已自动备份至 {autoBackupFileName}。";

        return new SaveBackupImportResult(
            Ok: true,
            ErrorCode: null,
            Message: summaryMsg,
            RestoredUsername: targetAccount.Username,
            SourceUsername: payload.Username,
            ImportedActiveRun: importedActiveRun,
            ImportedGhostLineups: importedLineups,
            ImportedSeasonTracks: importedSeasons,
            ImportedCollectibles: collectibleCount,
            AutoBackupFileName: autoBackupFileName);
    }

    // ── 内部构建与校验辅助 ───────────────────────────────────────────────────

    private AccountSaveBackupPayload BuildAccountBackupPayload(AccountStore.Account account)
    {
        var career = _accounts.ExportPortableCareerSnapshot(account);
        string customRulesJson = _db.LoadAccountCustomRules(account.AccountId);
        string challengesJson = _db.LoadAccountChallengesJson(account.AccountId);
        var seasons = LoadAllSeasonTracksForAccount(account.AccountId);
        var lineups = LoadAllGhostLineupsRaw(account.AccountId);
        var activeRun = LoadActiveRunWithGhosts(account.AccountId);

        return new AccountSaveBackupPayload
        {
            SchemaVersion = CurrentSchemaVersion,
            ExportedAtUtc = DateTime.UtcNow,
            Username = account.Username,
            RunsCompleted = account.RunsCompleted,
            Victories = account.Victories,
            Defeats = account.Defeats,
            BestDay = account.BestDay,
            Career = career,
            CustomRulesJson = customRulesJson ?? "",
            ChallengesJson = challengesJson ?? "",
            SeasonProgress = seasons,
            GhostLineups = lineups,
            ActiveRun = activeRun,
        };
    }

    private List<SeasonTrackBackupDto> LoadAllSeasonTracksForAccount(Guid accountId)
    {
        string key = accountId.ToString("D");
        return _db.ExecuteRead(conn =>
        {
            var list = new List<SeasonTrackBackupDto>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT season_id, experience, is_paid, claimed_free_tiers_json, claimed_paid_tiers_json,
                       claimed_free_infinite_count, claimed_paid_infinite_count
                FROM account_season_progress
                WHERE account_id = $id
                ORDER BY season_id ASC;
                """;
            cmd.Parameters.AddWithValue("$id", key);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new SeasonTrackBackupDto
                {
                    SeasonId = r.GetInt32(0),
                    Experience = Math.Max(0, r.GetInt32(1)),
                    IsPaid = r.GetInt32(2) != 0,
                    ClaimedFreeRewardTiers = ParseIntArray(r.IsDBNull(3) ? null : r.GetString(3)),
                    ClaimedPaidRewardTiers = ParseIntArray(r.IsDBNull(4) ? null : r.GetString(4)),
                    ClaimedFreeInfiniteTierCount = Math.Max(0, r.GetInt32(5)),
                    ClaimedPaidInfiniteTierCount = Math.Max(0, r.GetInt32(6)),
                });
            }
            return list;
        });
    }

    private List<GhostLineupBackupDto> LoadAllGhostLineupsRaw(Guid accountId)
    {
        string key = accountId.ToString("D");
        return _db.ExecuteRead(conn =>
        {
            var list = new List<GhostLineupBackupDto>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT lineup_id, name, days_count, lineup_json, created_at, updated_at
                FROM player_ghost_lineups
                WHERE account_id = $aid
                ORDER BY updated_at DESC
                LIMIT 50;
                """;
            cmd.Parameters.AddWithValue("$aid", key);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new GhostLineupBackupDto
                {
                    LineupId = r.IsDBNull(0) ? "" : r.GetString(0),
                    Name = r.IsDBNull(1) ? "" : r.GetString(1),
                    DaysCount = r.IsDBNull(2) ? 0 : r.GetInt32(2),
                    LineupJson = r.IsDBNull(3) ? "" : r.GetString(3),
                    CreatedAtUtc = ParseIsoUtc(r.IsDBNull(4) ? null : r.GetString(4)),
                    UpdatedAtUtc = ParseIsoUtc(r.IsDBNull(5) ? null : r.GetString(5)),
                });
            }
            return list;
        });
    }

    private ActiveRunBackupDto? LoadActiveRunWithGhosts(Guid accountId)
    {
        var runRow = _db.LoadLatestActiveRun(accountId);
        if (runRow == null || string.IsNullOrWhiteSpace(runRow.Snapshot))
            return null;

        var ghosts = _db.ExecuteRead(conn =>
        {
            var list = new List<RunGhostBackupDto>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT day, kind, ghost_json FROM run_ghosts WHERE run_id = $rid ORDER BY day ASC;";
            cmd.Parameters.AddWithValue("$rid", runRow.RunId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new RunGhostBackupDto
                {
                    Day = r.GetInt32(0),
                    Kind = r.IsDBNull(1) ? "" : r.GetString(1),
                    GhostJson = r.IsDBNull(2) ? "" : r.GetString(2),
                });
            }
            return list;
        });

        return new ActiveRunBackupDto
        {
            RunId = runRow.RunId,
            Hero = (int)runRow.Hero,
            PlayMode = (int)runRow.PlayMode,
            GameModeId = runRow.GameModeId.ToString("D"),
            Day = runRow.Day,
            Hour = runRow.Hour,
            Victories = runRow.Victories,
            Defeats = runRow.Defeats,
            Prestige = runRow.Prestige,
            Gold = runRow.Gold,
            Income = runRow.Income,
            State = (int)runRow.State,
            SavedAtUtc = runRow.SavedAt,
            Snapshot = runRow.Snapshot,
            IsCustomRule = runRow.IsCustomRule,
            ModeId = runRow.ModeId,
            PresetId = runRow.PresetId,
            MutatorsJson = runRow.MutatorsJson,
            DailySeedDate = runRow.DailySeedDate,
            MaxFloor = runRow.MaxFloor,
            Score = runRow.Score,
            RulesJson = runRow.RulesJson,
            IsTainted = runRow.IsTainted,
            RunGhosts = ghosts,
        };
    }

    /// <summary>
    /// 从 PC Hub / 安卓离线导出的 `standalone/bazaar.db` 临时文件中提取指定或最近活跃玩家的可移植存档负载
    /// （严禁读取 account_tokens / auth_secret_hash 等敏感凭据表，且绝不写出跨平台 bazaar.db-shm）。
    /// </summary>
    private static AccountSaveBackupPayload? ExtractAccountPayloadFromStandaloneSqliteFile(
        string dbFilePath,
        string? walFilePath,
        string? preferredUsername)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_save_import_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempDbPath = Path.Combine(tempDir, "bazaar.db");

        try
        {
            File.Copy(dbFilePath, tempDbPath, overwrite: true);
            bool hasWal = !string.IsNullOrWhiteSpace(walFilePath) && File.Exists(walFilePath) && new FileInfo(walFilePath).Length > 0;
            if (hasWal)
            {
                File.Copy(walFilePath!, tempDbPath + "-wal", overwrite: true);
            }

            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = tempDbPath,
                Mode = hasWal ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
                Pooling = false,
            };

            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();

            if (!TableExists(conn, "accounts"))
                throw new InvalidDataException("数据库缺少 accounts 表，不是合法的大盗扎存档库。");

            // 选择匹配用户名（或最近活跃的非 guest 账号）
            string? accountId = null;
            string username = "";
            int runsCompleted = 0, victories = 0, defeats = 0;
            uint bestDay = 0;
            string careerJson = "";
            string customRulesJson = "";

            string prefClean = string.IsNullOrWhiteSpace(preferredUsername) ? "" : preferredUsername.Trim();
            using (var cmd = conn.CreateCommand())
            {
                bool hasCustomRulesCol = ColumnExists(conn, "accounts", "custom_rules_json");
                bool hasCareerCol = ColumnExists(conn, "accounts", "career_json");
                string selectCareer = hasCareerCol ? "career_json" : "''";
                string selectRules = hasCustomRulesCol ? "custom_rules_json" : "''";

                cmd.CommandText = $"""
                    SELECT account_id, username, runs_completed, victories, defeats, best_day,
                           {selectCareer}, {selectRules}
                    FROM accounts
                    ORDER BY
                        CASE WHEN LOWER(username) = LOWER($pref) AND $pref != '' THEN 0
                             WHEN LOWER(username) != 'guest' THEN 1
                             ELSE 2 END ASC,
                        last_seen DESC
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$pref", prefClean);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return null;

                accountId = r.GetString(0);
                username = r.IsDBNull(1) ? "Player" : r.GetString(1);
                runsCompleted = r.IsDBNull(2) ? 0 : Math.Max(0, r.GetInt32(2));
                victories = r.IsDBNull(3) ? 0 : Math.Max(0, r.GetInt32(3));
                defeats = r.IsDBNull(4) ? 0 : Math.Max(0, r.GetInt32(4));
                bestDay = r.IsDBNull(5) ? 0u : (uint)Math.Max(0, r.GetInt32(5));
                careerJson = r.IsDBNull(6) ? "" : r.GetString(6);
                customRulesJson = r.IsDBNull(7) ? "" : r.GetString(7);
            }

            if (string.IsNullOrWhiteSpace(accountId)) return null;

            if (string.IsNullOrWhiteSpace(customRulesJson) && TableExists(conn, "account_custom_rules"))
            {
                using var rCmd = conn.CreateCommand();
                rCmd.CommandText = "SELECT custom_rules_json FROM account_custom_rules WHERE account_id = $aid LIMIT 1;";
                rCmd.Parameters.AddWithValue("$aid", accountId);
                if (rCmd.ExecuteScalar() is string s) customRulesJson = s;
            }

            var career = new AccountStore.CareerSnapshotDto();
            if (!string.IsNullOrWhiteSpace(careerJson))
            {
                try
                {
                    career = JsonSerializer.Deserialize<AccountStore.CareerSnapshotDto>(careerJson, CompactJsonOpts)
                             ?? new AccountStore.CareerSnapshotDto();
                    career.BoundEmail = null; // 严格剥离 PII
                }
                catch { }
            }

            if (ColumnExists(conn, "accounts", "local_rank_tier") &&
                ColumnExists(conn, "accounts", "unlock_all_foil_card_skins"))
            {
                using var pCmd = conn.CreateCommand();
                pCmd.CommandText = """
                    SELECT local_rank_tier, local_rank_division, local_rank_points,
                           local_rank_rating, local_rank_display_enabled,
                           unlock_all_foil_card_skins, auto_equip_all_foil_skins
                    FROM accounts WHERE account_id = $aid LIMIT 1;
                    """;
                pCmd.Parameters.AddWithValue("$aid", accountId);
                using var pr = pCmd.ExecuteReader();
                if (pr.Read())
                {
                    if (!pr.IsDBNull(0)) career.LocalRankTier = pr.GetInt32(0);
                    if (!pr.IsDBNull(1)) career.LocalRankDivision = pr.GetInt32(1);
                    if (!pr.IsDBNull(2)) career.LocalRankPoints = pr.GetInt32(2);
                    if (!pr.IsDBNull(3)) career.LocalRankRating = pr.GetInt32(3);
                    if (!pr.IsDBNull(4)) career.LocalRankDisplayEnabled = pr.GetInt32(4) != 0;
                    if (!pr.IsDBNull(5)) career.UnlockAllFoilCardSkins = pr.GetInt32(5) != 0;
                    if (!pr.IsDBNull(6)) career.AutoEquipAllFoilSkins = pr.GetInt32(6) != 0;
                }
            }

            string challengesJson = "";
            if (TableExists(conn, "account_challenges"))
            {
                using var chCmd = conn.CreateCommand();
                chCmd.CommandText = "SELECT challenges_json FROM account_challenges WHERE account_id = $aid LIMIT 1;";
                chCmd.Parameters.AddWithValue("$aid", accountId);
                if (chCmd.ExecuteScalar() is string s) challengesJson = s;
            }

            var seasons = new List<SeasonTrackBackupDto>();
            if (TableExists(conn, "account_season_progress"))
            {
                using var sCmd = conn.CreateCommand();
                sCmd.CommandText = """
                    SELECT season_id, experience, is_paid, claimed_free_tiers_json, claimed_paid_tiers_json,
                           claimed_free_infinite_count, claimed_paid_infinite_count
                    FROM account_season_progress WHERE account_id = $aid ORDER BY season_id ASC;
                    """;
                sCmd.Parameters.AddWithValue("$aid", accountId);
                using var sr = sCmd.ExecuteReader();
                while (sr.Read())
                {
                    seasons.Add(new SeasonTrackBackupDto
                    {
                        SeasonId = sr.GetInt32(0),
                        Experience = Math.Max(0, sr.GetInt32(1)),
                        IsPaid = sr.GetInt32(2) != 0,
                        ClaimedFreeRewardTiers = ParseIntArray(sr.IsDBNull(3) ? null : sr.GetString(3)),
                        ClaimedPaidRewardTiers = ParseIntArray(sr.IsDBNull(4) ? null : sr.GetString(4)),
                        ClaimedFreeInfiniteTierCount = Math.Max(0, sr.GetInt32(5)),
                        ClaimedPaidInfiniteTierCount = Math.Max(0, sr.GetInt32(6)),
                    });
                }
            }

            var lineups = new List<GhostLineupBackupDto>();
            if (TableExists(conn, "player_ghost_lineups"))
            {
                using var lCmd = conn.CreateCommand();
                lCmd.CommandText = """
                    SELECT lineup_id, name, days_count, lineup_json, created_at, updated_at
                    FROM player_ghost_lineups WHERE account_id = $aid ORDER BY updated_at DESC LIMIT 50;
                    """;
                lCmd.Parameters.AddWithValue("$aid", accountId);
                using var lr = lCmd.ExecuteReader();
                while (lr.Read())
                {
                    lineups.Add(new GhostLineupBackupDto
                    {
                        LineupId = lr.IsDBNull(0) ? "" : lr.GetString(0),
                        Name = lr.IsDBNull(1) ? "" : lr.GetString(1),
                        DaysCount = lr.IsDBNull(2) ? 0 : lr.GetInt32(2),
                        LineupJson = lr.IsDBNull(3) ? "" : lr.GetString(3),
                        CreatedAtUtc = ParseIsoUtc(lr.IsDBNull(4) ? null : lr.GetString(4)),
                        UpdatedAtUtc = ParseIsoUtc(lr.IsDBNull(5) ? null : lr.GetString(5)),
                    });
                }
            }

            ActiveRunBackupDto? activeRun = null;
            if (TableExists(conn, "runs"))
            {
                bool hasExtCols = ColumnExists(conn, "runs", "mode_id") && ColumnExists(conn, "runs", "rules_json");
                string extCols = hasExtCols
                    ? "mode_id, preset_id, mutators_json, daily_seed_date, max_floor, score, rules_json, is_tainted"
                    : "'standard', 'PureOfficial', '[]', '', 0, 0, '', 0";

                using var runCmd = conn.CreateCommand();
                runCmd.CommandText = $$"""
                    SELECT run_id, hero, play_mode, game_mode_id, day, hour, victories, defeats,
                           prestige, gold, income, state, saved_at, snapshot, is_custom_rule,
                           {{extCols}}
                    FROM runs
                    WHERE account_id = $aid
                      AND is_ended = 0
                      AND state NOT IN (3, 4, 10)
                      AND snapshot IS NOT NULL
                      AND TRIM(snapshot) LIKE '{%'
                    ORDER BY saved_at DESC
                    LIMIT 1;
                    """;
                runCmd.Parameters.AddWithValue("$aid", accountId);
                using var rr = runCmd.ExecuteReader();
                if (rr.Read())
                {
                    string rid = rr.GetString(0);
                    activeRun = new ActiveRunBackupDto
                    {
                        RunId = rid,
                        Hero = rr.GetInt32(1),
                        PlayMode = rr.GetInt32(2),
                        GameModeId = rr.IsDBNull(3) ? "" : rr.GetString(3),
                        Day = (uint)Math.Max(0, rr.GetInt32(4)),
                        Hour = (uint)Math.Max(0, rr.GetInt32(5)),
                        Victories = (uint)Math.Max(0, rr.GetInt32(6)),
                        Defeats = (uint)Math.Max(0, rr.GetInt32(7)),
                        Prestige = rr.GetInt32(8),
                        Gold = rr.GetInt32(9),
                        Income = rr.GetInt32(10),
                        State = rr.GetInt32(11),
                        SavedAtUtc = ParseIsoUtc(rr.IsDBNull(12) ? null : rr.GetString(12)),
                        Snapshot = rr.IsDBNull(13) ? "" : rr.GetString(13),
                        IsCustomRule = !rr.IsDBNull(14) && rr.GetInt32(14) != 0,
                        ModeId = rr.IsDBNull(15) ? "standard" : rr.GetString(15),
                        PresetId = rr.IsDBNull(16) ? "PureOfficial" : rr.GetString(16),
                        MutatorsJson = rr.IsDBNull(17) ? "[]" : rr.GetString(17),
                        DailySeedDate = rr.IsDBNull(18) ? "" : rr.GetString(18),
                        MaxFloor = rr.IsDBNull(19) ? 0 : rr.GetInt32(19),
                        Score = rr.IsDBNull(20) ? 0 : rr.GetInt32(20),
                        RulesJson = rr.IsDBNull(21) ? "" : rr.GetString(21),
                        IsTainted = !rr.IsDBNull(22) && rr.GetInt32(22) != 0,
                    };

                    if (TableExists(conn, "run_ghosts"))
                    {
                        using var gCmd = conn.CreateCommand();
                        gCmd.CommandText = "SELECT day, kind, ghost_json FROM run_ghosts WHERE run_id = $rid ORDER BY day ASC;";
                        gCmd.Parameters.AddWithValue("$rid", rid);
                        using var gr = gCmd.ExecuteReader();
                        while (gr.Read())
                        {
                            activeRun.RunGhosts.Add(new RunGhostBackupDto
                            {
                                Day = gr.GetInt32(0),
                                Kind = gr.IsDBNull(1) ? "" : gr.GetString(1),
                                GhostJson = gr.IsDBNull(2) ? "" : gr.GetString(2),
                            });
                        }
                    }
                }
            }

            return new AccountSaveBackupPayload
            {
                SchemaVersion = CurrentSchemaVersion,
                ExportedAtUtc = DateTime.UtcNow,
                Username = username,
                RunsCompleted = runsCompleted,
                Victories = victories,
                Defeats = defeats,
                BestDay = bestDay,
                Career = career,
                CustomRulesJson = customRulesJson,
                ChallengesJson = challengesJson,
                SeasonProgress = seasons,
                GhostLineups = lineups,
                ActiveRun = activeRun,
            };
        }
        finally
        {
            try { SqliteConnection.ClearAllPools(); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>流式严格校验并解压白名单条目至隔离临时目录（防 Zip-Slip、防 Zip Bomb、零大文件内存翻倍）。</summary>
    private static Dictionary<string, string> ExtractWhitelistedEntriesToTempDirSafely(Stream zipStream, string extractTempDir)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long totalExtracted = 0;
        byte[] buffer = new byte[81920];

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

        if (archive.Entries.Count == 0)
            throw new InvalidDataException("存档压缩包为空。");

        if (archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException($"存档压缩包条目数（{archive.Entries.Count}）超过安全上限（{MaxZipEntries}），已拒绝导入。");

        int fileIdx = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = ValidateAndNormalizeZipEntryName(entry.FullName);
            if (normalized.EndsWith("/", StringComparison.Ordinal))
                continue;

            if (result.ContainsKey(normalized))
                throw new InvalidDataException($"存档压缩包包含重复条目（已拒绝）：{normalized}");

            string outFile = Path.Combine(extractTempDir, $"entry_{fileIdx++}_{Path.GetFileName(normalized)}");
            using (var entryStream = entry.Open())
            using (var outFs = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                long entryTotal = 0;
                int read;
                while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    entryTotal += read;
                    totalExtracted += read;
                    if (entryTotal > MaxSingleEntryBytes)
                        throw new InvalidDataException($"条目 {normalized} 解压体积超出单文件上限（{MaxSingleEntryBytes / (1024 * 1024)} MB）。");
                    if (totalExtracted > MaxTotalExtractedBytes)
                        throw new InvalidDataException($"存档包累计解压体积超出安全上限（{MaxTotalExtractedBytes / (1024 * 1024)} MB），疑似 Zip Bomb。");
                    outFs.Write(buffer, 0, read);
                }
            }

            result[normalized] = outFile;
        }

        return result;
    }

    private static string ValidateAndNormalizeZipEntryName(string? rawNameInput)
    {
        string rawName = rawNameInput ?? string.Empty;
        if (rawName.Contains('\0'))
            throw new InvalidDataException("存档压缩包包含非法空字符路径，已拦截。");

        string normalized = rawName.Replace('\\', '/');
        if (normalized.EndsWith("/", StringComparison.Ordinal))
            return normalized;

        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            Path.IsPathRooted(rawName) ||
            normalized.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"检测到绝对路径或盘符路径，已拦截：{rawName}");
        }

        string[] segments = normalized.Split('/');
        foreach (string seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
                throw new InvalidDataException($"检测到路径穿越（Zip-Slip）风险，已拦截：{rawName}");
            if (seg.EndsWith('.') || seg.EndsWith(' '))
                throw new InvalidDataException($"路径段包含非法尾随点或空格，已拦截：{rawName}");
            int dotIdx = seg.IndexOf('.');
            string baseName = dotIdx >= 0 ? seg[..dotIdx] : seg;
            if (WindowsReservedNames.Contains(baseName))
                throw new InvalidDataException($"路径段命中系统保留设备名，已拦截：{rawName}");
            foreach (char ch in seg)
            {
                if (char.IsControl(ch))
                    throw new InvalidDataException($"路径段包含非法控制字符，已拦截：{rawName}");
            }
        }

        string ext = Path.GetExtension(normalized);
        if (!string.IsNullOrEmpty(ext) && ForbiddenExtensions.Contains(ext))
            throw new InvalidDataException($"存档压缩包包含禁止的可执行或脚本文件（已整包拒收）：{rawName}");

        if (!AllowedZipEntries.Contains(normalized))
            throw new InvalidDataException($"存档压缩包包含未知或非白名单条目（已拒绝）：{rawName}");

        return normalized;
    }

    private static string? ValidateManifestFilesSha256(byte[] manifestBytes, Dictionary<string, string> entryFiles)
    {
        try
        {
            using var doc = JsonDocument.Parse(manifestBytes);
            if (!doc.RootElement.TryGetProperty("files", out var filesEl) || filesEl.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var item in filesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? p = null;
                string? expectedSha = null;
                foreach (var prop in item.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "path", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                        p = prop.Value.GetString();
                    else if (string.Equals(prop.Name, "sha256", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                        expectedSha = prop.Value.GetString();
                }
                if (string.IsNullOrWhiteSpace(p) || string.IsNullOrWhiteSpace(expectedSha)) continue;
                string norm = p.Replace('\\', '/').TrimStart('/');
                if (!entryFiles.TryGetValue(norm, out string? localPath))
                    return $"备份包缺少清单声明的文件：{norm}";
                string actual = ComputeSha256HexFile(localPath);
                if (!string.Equals(actual, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
                    return $"文件 {norm} 完整性校验（SHA-256）失败，备份可能已损坏或被截断。";
            }
        }
        catch { }
        return null;
    }

    private static string? TryReadPlayerNameFromClientPrefsFile(string prefsPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(prefsPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if ((string.Equals(prop.Name, "playerName", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(prop.Name, "accountUsername", StringComparison.OrdinalIgnoreCase)) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? v = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
        }
        catch { }
        return null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
        }
        return null;
    }

    private static bool HasSqliteHeaderMagicFile(string filePath)
    {
        try
        {
            byte[] header = new byte[Sqlite3HeaderMagic.Length];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int read = fs.Read(header, 0, header.Length);
            return read == Sqlite3HeaderMagic.Length && header.AsSpan().SequenceEqual(Sqlite3HeaderMagic);
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeSha256HexFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>严格校验 ZIP 结构（防 Zip-Slip、防 Zip Bomb、白名单路径与扩展名拦截）。</summary>
    public static Dictionary<string, byte[]> ExtractWhitelistedEntriesSafely(byte[] zipBytes)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long totalExtracted = 0;
        byte[] buffer = new byte[81920];

        using var ms = new MemoryStream(zipBytes, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

        if (archive.Entries.Count == 0)
            throw new InvalidDataException("存档压缩包为空。");

        if (archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException($"存档压缩包条目数（{archive.Entries.Count}）超过安全上限（{MaxZipEntries}），已拒绝导入。");

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = ValidateAndNormalizeZipEntryName(entry.FullName);
            if (normalized.EndsWith("/", StringComparison.Ordinal))
                continue;

            if (result.ContainsKey(normalized))
                throw new InvalidDataException($"存档压缩包包含重复条目（已拒绝）：{normalized}");

            using var entryStream = entry.Open();
            using var outMs = new MemoryStream();
            long entryTotal = 0;
            int read;
            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryTotal += read;
                totalExtracted += read;
                if (entryTotal > MaxSingleEntryBytes)
                    throw new InvalidDataException($"条目 {normalized} 解压体积超出单文件上限（{MaxSingleEntryBytes / (1024 * 1024)} MB）。");
                if (totalExtracted > MaxTotalExtractedBytes)
                    throw new InvalidDataException($"存档包累计解压体积超出安全上限（{MaxTotalExtractedBytes / (1024 * 1024)} MB），疑似 Zip Bomb。");
                outMs.Write(buffer, 0, read);
            }

            result[normalized] = outMs.ToArray();
        }

        return result;
    }

    private static string? ValidateAndNormalizePayload(AccountSaveBackupPayload payload)
    {
        if (payload.SchemaVersion < 1 || payload.SchemaVersion > MaxForwardCompatibleSchemaVersion)
            return $"存档负载版本不受支持（v{payload.SchemaVersion}）。";

        payload.Username = AccountStore.NormalizeName(payload.Username);
        payload.RunsCompleted = Math.Clamp(payload.RunsCompleted, 0, 1_000_000);
        payload.Victories = Math.Clamp(payload.Victories, 0, 10_000_000);
        payload.Defeats = Math.Clamp(payload.Defeats, 0, 10_000_000);
        payload.BestDay = Math.Min(payload.BestDay, 9999u);
        payload.Career ??= new AccountStore.CareerSnapshotDto();

        if (!string.IsNullOrWhiteSpace(payload.CustomRulesJson) && !IsValidJsonObject(payload.CustomRulesJson))
            return "备份包中的自定义规则（customRulesJson）不是合法 JSON 对象。";

        if (!string.IsNullOrWhiteSpace(payload.ChallengesJson) && !IsValidJsonObject(payload.ChallengesJson))
            return "备份包中的挑战进度（challengesJson）不是合法 JSON 对象。";

        if (payload.ActiveRun != null)
        {
            if (string.IsNullOrWhiteSpace(payload.ActiveRun.Snapshot) || !IsValidJsonObject(payload.ActiveRun.Snapshot))
                return "备份包中的活跃对局快照（activeRun.snapshot）不是合法 JSON 对象。";
        }

        return null;
    }

    private static AccountStore.CareerSnapshotDto SanitizeCareerForImport(
        AccountStore.CareerSnapshotDto? src,
        string? preserveBoundEmail)
    {
        int clampedTier = Math.Clamp(src?.LocalRankTier ?? AccountStore.LocalRankMinTier, AccountStore.LocalRankMinTier, AccountStore.LocalRankMaxTier);
        int clampedDivision = clampedTier >= AccountStore.LocalRankLegendTier
            ? AccountStore.LocalRankHighestDivision
            : Math.Clamp(src?.LocalRankDivision ?? AccountStore.LocalRankLowestDivision, AccountStore.LocalRankHighestDivision, AccountStore.LocalRankLowestDivision);
        int clampedPoints = clampedTier >= AccountStore.LocalRankLegendTier
            ? 0
            : Math.Clamp(src?.LocalRankPoints ?? 0, 0, AccountStore.LocalRankStarsPerDivision - 1);
        int clampedRating = Math.Clamp(src?.LocalRankRating ?? AccountStore.LocalRankDefaultRating, 0, 99999);
        bool rankDisplayEnabled = src?.LocalRankDisplayEnabled ?? true;
        bool unlockAllFoil = src?.UnlockAllFoilCardSkins ?? false;
        bool autoEquipAllFoil = unlockAllFoil && (src?.AutoEquipAllFoilSkins ?? false);

        var dto = new AccountStore.CareerSnapshotDto
        {
            Heroes = new Dictionary<string, AccountStore.HeroCareerStats>(StringComparer.OrdinalIgnoreCase),
            RecordedRunIds = new List<string>(),
            HeroLoadouts = new Dictionary<string, AccountStore.HeroLoadoutState>(StringComparer.OrdinalIgnoreCase),
            UnopenedChestCount = Math.Clamp(src?.UnopenedChestCount ?? 30, 0, 100_000),
            OpenedCardSkinIds = new List<string>(),
            Gems = Math.Clamp(src?.Gems ?? 999999, 0, 100_000_000),
            BoundEmail = string.IsNullOrWhiteSpace(preserveBoundEmail) ? null : preserveBoundEmail,
            DailySpecialPurchaseDateUtc = string.IsNullOrWhiteSpace(src?.DailySpecialPurchaseDateUtc) ? null : src!.DailySpecialPurchaseDateUtc.Trim(),
            DailySpecialPurchasedIds = new List<string>(),
            DailySpecialViewedDateUtc = string.IsNullOrWhiteSpace(src?.DailySpecialViewedDateUtc) ? null : src!.DailySpecialViewedDateUtc.Trim(),
            LocalRankTier = clampedTier,
            LocalRankDivision = clampedDivision,
            LocalRankPoints = clampedPoints,
            LocalRankRating = clampedRating,
            LocalRankDisplayEnabled = rankDisplayEnabled,
            RecordedRankRunIds = src?.RecordedRankRunIds?.Where(x => !string.IsNullOrWhiteSpace(x)).TakeLast(500).ToList() ?? new List<string>(),
            UnlockAllFoilCardSkins = unlockAllFoil,
            AutoEquipAllFoilSkins = autoEquipAllFoil,
        };

        if (src?.Heroes != null)
        {
            foreach (var kv in src.Heroes)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                kv.Value.Hero = string.IsNullOrWhiteSpace(kv.Value.Hero) ? kv.Key : kv.Value.Hero;
                dto.Heroes[kv.Key] = kv.Value;
            }
        }

        if (src?.RecordedRunIds != null)
        {
            dto.RecordedRunIds.AddRange(src.RecordedRunIds.Where(x => !string.IsNullOrWhiteSpace(x)).TakeLast(500));
        }

        if (src?.HeroLoadouts != null)
        {
            foreach (var kv in src.HeroLoadouts)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                var cloned = kv.Value.Clone();
                cloned.HeroId = string.IsNullOrWhiteSpace(cloned.HeroId) ? kv.Key : cloned.HeroId;
                dto.HeroLoadouts[kv.Key] = cloned;
            }
        }

        if (src?.OpenedCardSkinIds != null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawId in src.OpenedCardSkinIds)
            {
                string norm = AccountStore.NormalizeCollectibleId(rawId);
                if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                    dto.OpenedCardSkinIds.Add(norm);
            }
        }

        if (src?.DailySpecialPurchasedIds != null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawId in src.DailySpecialPurchasedIds)
            {
                string norm = AccountStore.NormalizeCollectibleId(rawId);
                if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                    dto.DailySpecialPurchasedIds.Add(norm);
            }
        }

        return dto;
    }

    private string CreatePreImportAutoSnapshot(AccountStore.Account account, string stateDir)
    {
        string backupDir = Path.Combine(stateDir, "save-backups");
        Directory.CreateDirectory(backupDir);

        var exported = ExportAccountBackupZip(account, sourcePlatform: "auto-before-import");
        string shortId = account.AccountId.ToString("N")[..8];
        string fileName = $"auto_before_import_{shortId}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.bazaarsave.zip";
        string targetPath = Path.Combine(backupDir, fileName);
        string tmpPath = targetPath + $".tmp_{Guid.NewGuid():N}";

        try
        {
            File.WriteAllBytes(tmpPath, exported.ZipBytes);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }

        RotateAutoSnapshots(backupDir, shortId, MaxAutoSnapshotsPerAccount);
        return fileName;
    }

    private static void RotateAutoSnapshots(string backupDir, string accountShortId, int maxKeep)
    {
        try
        {
            if (!Directory.Exists(backupDir)) return;
            string pattern = $"auto_before_import_{accountShortId}_*.bazaarsave.zip";
            var files = new DirectoryInfo(backupDir)
                .EnumerateFiles(pattern)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();

            for (int i = maxKeep; i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch { }
    }

    private static int CountAutoSnapshots(string stateDir, Guid accountId)
    {
        try
        {
            string backupDir = Path.Combine(stateDir, "save-backups");
            if (!Directory.Exists(backupDir)) return 0;
            string shortId = accountId.ToString("N")[..8];
            return Directory.EnumerateFiles(backupDir, $"auto_before_import_{shortId}_*.bazaarsave.zip").Count();
        }
        catch
        {
            return 0;
        }
    }

    private string ResolveStateDirFromDbPath()
        => Path.GetDirectoryName(_db.DbPath) ?? Path.Combine(AppContext.BaseDirectory, "state");

    private static void WriteZipEntry(ZipArchive archive, string entryName, byte[] data)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static bool HasSqliteHeaderMagic(byte[] data)
        => data != null && data.Length >= Sqlite3HeaderMagic.Length && data.AsSpan(0, Sqlite3HeaderMagic.Length).SequenceEqual(Sqlite3HeaderMagic);

    private static bool IsValidJsonObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    private static string PatchJsonRootStringProperty(string json, string propName, string newValue)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonObject obj)
            {
                foreach (var kv in obj.ToList())
                {
                    if (string.Equals(kv.Key, propName, StringComparison.OrdinalIgnoreCase))
                    {
                        obj[kv.Key] = newValue;
                        return obj.ToJsonString(CompactJsonOpts);
                    }
                }
            }
        }
        catch { }
        return json;
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() != null;
    }

    private static bool ColumnExists(SqliteConnection conn, string tableName, string columnName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(1) && string.Equals(r.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int[] ParseIntArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<int>();
        try { return JsonSerializer.Deserialize<int[]>(json) ?? Array.Empty<int>(); }
        catch { return Array.Empty<int>(); }
    }

    private static DateTime ParseIsoUtc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DateTime.UtcNow;
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt
            : DateTime.UtcNow;
    }

    private static string ComputeSha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string SanitizeFileNameStem(string? raw)
    {
        string s = string.IsNullOrWhiteSpace(raw) ? "player" : raw.Trim();
        var sb = new StringBuilder(Math.Min(s.Length, 24));
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-' || (c >= 0x4E00 && c <= 0x9FFF))
                sb.Append(c);
            if (sb.Length >= 24) break;
        }
        return sb.Length > 0 ? sb.ToString() : "player";
    }

    private static string ResolveServerVersion()
    {
        try
        {
            var attr = typeof(AccountSaveBackupService).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(attr?.InformationalVersion))
            {
                string raw = attr.InformationalVersion;
                int plus = raw.IndexOf('+');
                return (plus > 0 ? raw[..plus] : raw).Trim();
            }
        }
        catch { }
        return "16.6";
    }

    private static SaveBackupImportResult Fail(string code, string message)
        => new(false, code, message, "", "", false, 0, 0, 0, null);
}
