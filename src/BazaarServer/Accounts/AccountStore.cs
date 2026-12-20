using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Game;
using BazaarServer.Storage;

namespace BazaarServer.Accounts;

/// <summary>
/// 账号、多端持久化令牌与英雄生涯战绩存储：
/// - 令牌持久化至 SQLite account_tokens（仅存 SHA-256 哈希），支持同一账号最多 5 端并发登录不互踢、重启 100% 存活、严格过期与类型校验；
/// - 支持可选账号口令/设备密钥保护（PBKDF2-SHA256 盐值哈希）；
/// - 按 AccountId 提供 O(1) 哈希检索，并将高频局内进度写入改为 3 秒防抖合批落盘以消除 SQLite 锁争抢。
/// </summary>
public sealed class AccountStore : IDisposable
{
    public const int MaxActiveTokensPerType = 5;
    public const int AccountProgressSaveDebounceMs = 3000;
    private const int Pbkdf2Iterations = 60_000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex TmpTagRegex = new(@"<[^>]{0,128}>", RegexOptions.Compiled);

    public static readonly string[] KnownPlayableHeroes =
    [
        "Vanessa", "Pygmalien", "Dooley", "Mak", "Stelle", "Jules", "Karnok", "Hero8",
    ];

    public sealed record IssuedTokenPair(
        string AccessToken,
        string RefreshToken,
        DateTime AccessExpiresAt,
        DateTime RefreshExpiresAt,
        string ClientKind);

    private sealed record CachedToken(
        string TokenHash,
        Guid AccountId,
        string TokenType,
        string ClientKind,
        DateTime ExpiresAt,
        bool IsRevoked);

    public const int MaxFailedLoginsPerWindow = 10;
    public const long FailedLoginWindowMs = 60_000;
    private const int MaxAccountSaveRetries = 5;

    private sealed class LoginFailureWindow
    {
        public readonly object Sync = new();
        public readonly Queue<long> TimestampsMs = new();
    }

    private readonly Persistence _db;
    private readonly ConcurrentDictionary<string, Account> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, Account> _byAccountId = new();
    private readonly ConcurrentDictionary<string, Account> _byEmail = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedToken> _tokenCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Account> _dirtyAccounts = new();
    private readonly ConcurrentDictionary<Guid, int> _dirtySaveRetries = new();
    private readonly ConcurrentDictionary<string, LoginFailureWindow> _loginFailureWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly Timer _accountSaveTimer;
    private int _accountSaveTimerArmed;
    private long _accountSaveErrorCount;
    private int _disposed;

    /// <summary>防抖后台账号落盘失败累计次数（用于可观测性与防崩回归验证）。</summary>
    public long AccountSaveErrorCount => Interlocked.Read(ref _accountSaveErrorCount);

    public AccountStore(Persistence db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        EnsureAccountPreferenceColumnsMigrated();
        _accountSaveTimer = new Timer(OnAccountSaveTimer, null, Timeout.Infinite, Timeout.Infinite);
        _db.RegisterFlushCallback(FlushPendingAccountSaves);
    }

    /// <summary>向前兼容幂等补列：为旧版 accounts 表安全追加本地段位与全闪卡偏好列（绝不破坏既有数据）。</summary>
    private void EnsureAccountPreferenceColumnsMigrated()
    {
        try
        {
            _db.ExecuteWrite((conn, tx) =>
            {
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var info = conn.CreateCommand())
                {
                    info.Transaction = tx;
                    info.CommandText = "PRAGMA table_info(accounts);";
                    using var reader = info.ExecuteReader();
                    while (reader.Read())
                    {
                        if (!reader.IsDBNull(1))
                            existing.Add(reader.GetString(1));
                    }
                }

                (string Col, string Def)[] requiredColumns =
                [
                    ("local_rank_tier", "INTEGER NOT NULL DEFAULT 0"),
                    ("local_rank_division", "INTEGER NOT NULL DEFAULT 5"),
                    ("local_rank_points", "INTEGER NOT NULL DEFAULT 0"),
                    ("local_rank_rating", "INTEGER NOT NULL DEFAULT 1500"),
                    ("local_rank_display_enabled", "INTEGER NOT NULL DEFAULT 1"),
                    ("unlock_all_foil_card_skins", "INTEGER NOT NULL DEFAULT 0"),
                    ("auto_equip_all_foil_skins", "INTEGER NOT NULL DEFAULT 0"),
                ];

                foreach (var (col, def) in requiredColumns)
                {
                    if (existing.Contains(col)) continue;
                    using var alter = conn.CreateCommand();
                    alter.Transaction = tx;
                    alter.CommandText = $"ALTER TABLE accounts ADD COLUMN {col} {def};";
                    alter.ExecuteNonQuery();
                }
            });
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine($"[AccountStore][WARN] accounts 偏好列迁移跳过：{ex.Message}"); } catch { }
        }
    }

    public sealed class HeroCareerStats
    {
        public string Hero { get; set; } = "";
        public int GamesPlayed { get; set; }
        public int RankedGamesPlayed { get; set; }
        public int PlayerVictories { get; set; }
        public int MonsterVictories { get; set; }
        public int MonsterDefeats { get; set; }
        public int RunsWon { get; set; }
        public int RunsLost { get; set; }
        public uint BestDay { get; set; }
        public int DaysPlayed { get; set; }
        public int EventsCompleted { get; set; }
        public int MerchantsVisited { get; set; }
        public int CoinsSpent { get; set; }
        public int LivesLost { get; set; }
        public int SecondsSpentPlaying { get; set; }
        public int ItemsSold { get; set; }
        public long DamageDealt { get; set; }
        public int ChestsEarned { get; set; }
        public int LegendaryItemsAcquired { get; set; }
        public int GhostBattles { get; set; }
        public int GhostVictories { get; set; }
        public int GhostRunsEnded { get; set; }
        public int BronzeTrophies { get; set; }
        public int SilverTrophies { get; set; }
        public int GoldTrophies { get; set; }
        public int DiamondTrophies { get; set; }
        public int TenWinTrophies { get; set; }
    }

    public sealed class HeroLoadoutState
    {
        public string HeroId { get; set; } = "";
        public string BoardId { get; set; } = "";
        public string CarpetId { get; set; } = "";
        public string CardBackId { get; set; } = "";
        public string ToyId { get; set; } = "";
        public string StashId { get; set; } = "";
        public string BankId { get; set; } = "";
        public string AlbumId { get; set; } = "";
        public string HeroSkinId { get; set; } = "";
        public List<string> CardSkinIds { get; set; } = new();
        public bool RandomizeLoadout { get; set; }

        public HeroLoadoutState Clone() => new()
        {
            HeroId = HeroId,
            BoardId = BoardId,
            CarpetId = CarpetId,
            CardBackId = CardBackId,
            ToyId = ToyId,
            StashId = StashId,
            BankId = BankId,
            AlbumId = AlbumId,
            HeroSkinId = HeroSkinId,
            CardSkinIds = CardSkinIds != null ? new List<string>(CardSkinIds) : new List<string>(),
            RandomizeLoadout = RandomizeLoadout,
        };
    }

    public sealed record ChestOpenDraw(
        Guid CollectibleGuid,
        string NormalizedId,
        bool IsCardSkin,
        bool IsDuplicate,
        int GemsAwarded);

    /// <summary>商店原子购买失败原因枚举（用于收藏者每日特惠与宝箱商店精准映射错误码）。</summary>
    public enum StorePurchaseFailReason
    {
        None = 0,
        InvalidArguments = 1,
        AlreadyPurchased = 2,
        InsufficientGems = 3,
    }

    public const int LocalRankMinTier = 0;       // Bronze (ERank.Bronze)
    public const int LocalRankMaxTier = 4;       // Legendary (ERank.Legendary)
    public const int LocalRankLegendTier = 4;
    public const int LocalRankLowestDivision = 5;
    public const int LocalRankHighestDivision = 1;
    public const int LocalRankStarsPerDivision = 5;
    public const int LocalRankDefaultRating = 1500;

    public sealed record LocalRankSnapshot(
        int Tier,
        int Division,
        int RankPoints,
        int Rating,
        bool DisplayEnabled,
        string Label);

    public sealed record LocalRankDeltaResult(
        bool Applied,
        int StarDelta,
        int RatingDelta,
        LocalRankSnapshot Before,
        LocalRankSnapshot After);

    public sealed record FoilSkinPreferencesSnapshot(
        bool UnlockAllFoilCardSkins,
        bool AutoEquipAllFoilSkins);

    public sealed class CareerSnapshotDto
    {
        public Dictionary<string, HeroCareerStats> Heroes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RecordedRunIds { get; set; } = new();
        public Dictionary<string, HeroLoadoutState> HeroLoadouts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int? UnopenedChestCount { get; set; }
        public List<string> OpenedCardSkinIds { get; set; } = new();
        public int? Gems { get; set; }
        public string? BoundEmail { get; set; }
        public string? DailySpecialPurchaseDateUtc { get; set; }
        public List<string> DailySpecialPurchasedIds { get; set; } = new();
        public string? DailySpecialViewedDateUtc { get; set; }
        public int? LocalRankTier { get; set; }
        public int? LocalRankDivision { get; set; }
        public int? LocalRankPoints { get; set; }
        public int? LocalRankRating { get; set; }
        public bool? LocalRankDisplayEnabled { get; set; }
        public List<string>? RecordedRankRunIds { get; set; }
        public bool? UnlockAllFoilCardSkins { get; set; }
        public bool? AutoEquipAllFoilSkins { get; set; }
    }

    public sealed class Account
    {
        public Guid AccountId { get; init; }
        public string Username { get; init; } = "";
        public string IdentityKey { get; init; } = "";
        public string BoundEmail { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTime AccessExpiresAt { get; set; }
        public DateTime RefreshExpiresAt { get; set; }
        public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
        public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;
        public string AuthSecretHash { get; set; } = "";
        public string Role { get; set; } = "player";
        public int LastPingMs { get; set; }
        public int RunsCompleted { get; set; }
        public int Victories { get; set; }
        public int Defeats { get; set; }
        public uint BestDay { get; set; }
        public int UnopenedChestCount { get; set; } = 30;
        public int Gems { get; set; } = 999999;
        public Dictionary<string, HeroCareerStats> HeroStats { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RecordedRunIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HeroLoadoutState> HeroLoadouts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> OpenedCardSkinIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string DailySpecialPurchaseDateUtc { get; set; } = "";
        public HashSet<string> DailySpecialPurchasedIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string DailySpecialViewedDateUtc { get; set; } = "";
        public int LocalRankTier { get; set; } = LocalRankMinTier;
        public int LocalRankDivision { get; set; } = LocalRankLowestDivision;
        public int LocalRankPoints { get; set; } = 0;
        public int LocalRankRating { get; set; } = LocalRankDefaultRating;
        public bool LocalRankDisplayEnabled { get; set; } = true;
        public HashSet<string> RecordedRankRunIds { get; } = new(StringComparer.Ordinal);
        public bool UnlockAllFoilCardSkins { get; set; } = false;
        public bool AutoEquipAllFoilSkins { get; set; } = false;

        public bool HasSecretProtection => !string.IsNullOrWhiteSpace(AuthSecretHash);
    }

    /// <summary>按 Steam 票据建号/登录（旧路径，支持多端并发不互踢）。</summary>
    public Account GetOrCreateBySteamTicket(string ticketHex, string clientKind = "game", string deviceId = "")
        => GetOrCreate("steam:" + Fingerprint(ticketHex), DeriveNameFromFingerprint(ticketHex), clientKind, deviceId);

    /// <summary>按用户名建号/登录（新路径：输入名字即登录，支持邮箱 @ 前缀自动归一同名账号，支持多端并发不互踢）。</summary>
    public Account GetOrCreateByName(string username, string clientKind = "game", string deviceId = "")
    {
        string clean = NormalizeName(ExtractEmailPrefixOrSelf(username));
        return GetOrCreate("name:" + clean.ToLowerInvariant(), clean, clientKind, deviceId);
    }

    /// <summary>
    /// 按用户名或邮箱登录并校验/绑定可选口令或设备密钥（D8-P1-03 无锁 PBKDF2 + 原子建号防抢登 + 失败限流）：
    /// - 阶段 1（短持 _lock，纯只读查找）：绝不提前向内存表插入未设密新账号；
    /// - 阶段 2（完全无锁）：在锁外并发执行 PBKDF2 校验或哈希计算，绝不阻塞全局 _lock；
    /// - 阶段 3（短持 _lock，原子建号 / CAS 提交）：新账号首纳秒即带完整 AuthSecretHash，消除无密抢登窗口。
    /// </summary>
    public (bool Ok, Account? Account, IssuedTokenPair? Tokens, string? ErrorZh) LoginByNameWithSecret(
        string username,
        string? secret,
        string clientKind = "game",
        string deviceId = "",
        bool allowAutoBindSecret = true,
        string? boundEmail = null)
    {
        string normalizedEmail = NormalizeEmail(boundEmail);
        if (string.IsNullOrEmpty(normalizedEmail) && LooksLikeEmail(username))
        {
            normalizedEmail = NormalizeEmail(username);
        }

        string clean = NormalizeName(ExtractEmailPrefixOrSelf(username));
        string key = "name:" + clean.ToLowerInvariant();
        string rateKey = !string.IsNullOrEmpty(normalizedEmail) ? "email:" + normalizedEmail : key;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            // 阶段 1：短持 _lock，仅做只读查找（不存在时绝不提前创建无密 Account 入表！）
            Account? existingAcc;
            string? storedHash = null;
            bool hasProtection = false;

            lock (_lock)
            {
                existingAcc = TryFindExistingAccountLocked(key, normalizedEmail);
                if (existingAcc != null)
                {
                    storedHash = existingAcc.AuthSecretHash;
                    hasProtection = existingAcc.HasSecretProtection;
                }
            }

            // 阶段 2：完全无锁执行限流与 PBKDF2（120k~180k 轮，允许全服并发，不阻塞登录与其他账号操作）
            // P0-6：新注册建号（existingAcc == null）只要传入非空合法 secret 必须无条件计算并落盘 AuthSecretHash；
            // allowAutoBindSecret 仅限制对“已存在无口令旧账号”的静默自动绑密，杜绝邮箱/移动端注册裸奔。
            string? candidateHash = null;
            bool shouldBindSecret = existingAcc == null || allowAutoBindSecret;
            if (hasProtection)
            {
                if (IsLoginRateLimited(rateKey))
                    return (false, null, null, "账号口令错误次数过多，请 1 分钟后再试。");

                if (string.IsNullOrWhiteSpace(secret) || !VerifySecretHash(secret.Trim(), storedHash!))
                {
                    RecordFailedLogin(rateKey);
                    return (false, null, null, "账号口令校验失败，请输入正确的登录口令。");
                }
            }
            else if (shouldBindSecret && !string.IsNullOrWhiteSpace(secret))
            {
                string trimmed = secret.Trim();
                if (trimmed.Length < 4 || trimmed.Length > 128)
                    return (false, null, null, "账号口令长度需在 4 到 128 个字符之间。");

                if (IsSha256Hex(trimmed))
                    trimmed = trimmed.ToLowerInvariant();
                candidateHash = HashSecret(trimmed);
            }

            // 阶段 3：短持 _lock，原子建号或 CAS 核验提交
            Account? committedAcc = null;
            bool needSave = false;
            bool shouldRetry = false;

            lock (_lock)
            {
                if (existingAcc == null)
                {
                    // 复查是否被并发线程抢先创建
                    var raced = TryFindExistingAccountLocked(key, normalizedEmail);
                    if (raced != null)
                    {
                        shouldRetry = true;
                    }
                    else
                    {
                        // 一次性原子构造带最终口令哈希的完整 Account 再入表，杜绝无密抢登窗口
                        var created = new Account
                        {
                            AccountId = GuidFromHash("acc:" + key),
                            Username = clean,
                            IdentityKey = key,
                            AuthSecretHash = candidateHash ?? string.Empty,
                            BoundEmail = normalizedEmail,
                            LastActiveUtc = DateTime.UtcNow,
                        };
                        _byKey[key] = created;
                        _byAccountId[created.AccountId] = created;
                        IndexBoundEmail(created);
                        committedAcc = created;
                        needSave = true;
                    }
                }
                else
                {
                    // CAS 复核：若并发期间口令被他人修改/绑定，释放锁后按新状态重走一次无锁验证
                    if (!string.Equals(existingAcc.AuthSecretHash ?? "", storedHash ?? "", StringComparison.Ordinal))
                    {
                        shouldRetry = true;
                    }
                    else
                    {
                        if (!existingAcc.HasSecretProtection && allowAutoBindSecret && !string.IsNullOrEmpty(candidateHash))
                        {
                            existingAcc.AuthSecretHash = candidateHash;
                            needSave = true;
                        }
                        if (!string.IsNullOrEmpty(normalizedEmail) && string.IsNullOrWhiteSpace(existingAcc.BoundEmail))
                        {
                            existingAcc.BoundEmail = normalizedEmail;
                            _byEmail[normalizedEmail] = existingAcc;
                            needSave = true;
                        }
                        existingAcc.LastActiveUtc = DateTime.UtcNow;
                        committedAcc = existingAcc;
                    }
                }
            }

            if (shouldRetry)
                continue;

            if (committedAcc != null)
            {
                ClearFailedLogins(rateKey);
                if (needSave)
                    SaveAccount(committedAcc);

                var pair = IssuePersistentTokens(committedAcc, clientKind, deviceId);
                return (true, committedAcc, pair, null);
            }
        }

        return (false, null, null, "账号登录状态正在并发更新，请稍后重试。");
    }

    /// <summary>为已登录账号设置或修改登录口令保护（无锁 PBKDF2 + CAS 提交，改密后吊销全部旧 RefreshToken 及其他端旧 AccessToken）。</summary>
    public (bool Ok, string? ErrorZh) SetOrUpdateSecret(
        Account acc,
        string? currentSecret,
        string newSecret,
        string? keepCurrentAccessToken = null)
    {
        if (acc == null) return (false, "账号不存在。");
        string trimmedNew = (newSecret ?? "").Trim();
        if (trimmedNew.Length < 4 || trimmedNew.Length > 128)
            return (false, "新口令长度必须在 4 到 128 个字符之间。");

        // 阶段 1：短锁快照当前哈希
        string originalHash;
        lock (_lock)
        {
            originalHash = acc.AuthSecretHash ?? string.Empty;
        }

        // 阶段 2：无锁执行旧口令验算与新口令 PBKDF2 派生
        if (!string.IsNullOrWhiteSpace(originalHash))
        {
            if (string.IsNullOrWhiteSpace(currentSecret) || !VerifySecretHash(currentSecret.Trim(), originalHash))
                return (false, "原口令不正确，无法修改。");
        }
        if (IsSha256Hex(trimmedNew))
            trimmedNew = trimmedNew.ToLowerInvariant();
        string newHash = HashSecret(trimmedNew);

        // 阶段 3：短锁 CAS 提交
        lock (_lock)
        {
            if (!string.Equals(acc.AuthSecretHash ?? string.Empty, originalHash, StringComparison.Ordinal))
                return (false, "账号口令已被其他会话修改，请刷新后重试。");
            acc.AuthSecretHash = newHash;
            acc.RefreshToken = string.Empty;
            if (string.IsNullOrWhiteSpace(keepCurrentAccessToken))
                acc.AccessToken = string.Empty;
        }

        _db.UpdateAccountSecretHash(acc.AccountId, newHash);
        // P2 安全加固：改密后强制吊销该账号全部 30 天 RefreshToken 与其他设备的旧 AccessToken（若传入当前改密会话 AccessToken 则予以保留）
        RevokeAllTokensForAccount(acc.AccountId, exceptRawAccessToken: null, tokenType: "refresh");
        RevokeAllTokensForAccount(acc.AccountId, exceptRawAccessToken: keepCurrentAccessToken, tokenType: "access");
        return (true, null);
    }

    private Account? TryFindExistingAccountLocked(string key, string normalizedEmail)
    {
        if (!string.IsNullOrEmpty(normalizedEmail) && _byEmail.TryGetValue(normalizedEmail, out var emailAcc))
        {
            _byAccountId[emailAcc.AccountId] = emailAcc;
            return emailAcc;
        }

        if (_byKey.TryGetValue(key, out var existing))
        {
            _byAccountId[existing.AccountId] = existing;
            return existing;
        }

        var row = _db.LoadAccount(key);
        if (row == null)
            return null;

        var loaded = AccountFromRow(row);
        _byKey[key] = loaded;
        _byAccountId[loaded.AccountId] = loaded;
        IndexBoundEmail(loaded);
        return loaded;
    }

    private bool IsLoginRateLimited(string rateKey)
    {
        if (!_loginFailureWindows.TryGetValue(rateKey, out var win))
            return false;

        long now = Environment.TickCount64;
        lock (win.Sync)
        {
            while (win.TimestampsMs.Count > 0 && now - win.TimestampsMs.Peek() > FailedLoginWindowMs)
                win.TimestampsMs.Dequeue();
            return win.TimestampsMs.Count >= MaxFailedLoginsPerWindow;
        }
    }

    private void RecordFailedLogin(string rateKey)
    {
        long now = Environment.TickCount64;
        var win = _loginFailureWindows.GetOrAdd(rateKey, _ => new LoginFailureWindow());
        lock (win.Sync)
        {
            while (win.TimestampsMs.Count > 0 && now - win.TimestampsMs.Peek() > FailedLoginWindowMs)
                win.TimestampsMs.Dequeue();
            win.TimestampsMs.Enqueue(now);
        }

        if (_loginFailureWindows.Count > 4096)
            PruneExpiredLoginFailureWindows(now);
    }

    private void ClearFailedLogins(string rateKey)
    {
        _loginFailureWindows.TryRemove(rateKey, out _);
    }

    private void PruneExpiredLoginFailureWindows(long nowMs)
    {
        foreach (var kv in _loginFailureWindows)
        {
            bool empty;
            lock (kv.Value.Sync)
            {
                while (kv.Value.TimestampsMs.Count > 0 && nowMs - kv.Value.TimestampsMs.Peek() > FailedLoginWindowMs)
                    kv.Value.TimestampsMs.Dequeue();
                empty = kv.Value.TimestampsMs.Count == 0;
            }
            if (empty)
                _loginFailureWindows.TryRemove(kv.Key, out _);
        }
    }

    private Account GetOrCreate(string key, string username, string clientKind, string deviceId)
    {
        Account acc;
        bool isNew;
        lock (_lock)
        {
            acc = EnsureAccountLoadedLocked(key, username, out isNew);
            acc.LastActiveUtc = DateTime.UtcNow;
        }
        if (isNew)
            SaveAccount(acc);

        IssuePersistentTokens(acc, clientKind, deviceId);
        return acc;
    }

    private Account EnsureAccountLoadedLocked(string key, string username, out bool isNew)
    {
        isNew = false;
        if (_byKey.TryGetValue(key, out var existing))
        {
            _byAccountId[existing.AccountId] = existing;
            return existing;
        }

        var row = _db.LoadAccount(key);
        Account acc;
        if (row != null)
        {
            acc = AccountFromRow(row);
        }
        else
        {
            isNew = true;
            acc = new Account
            {
                AccountId = GuidFromHash("acc:" + key),
                Username = username,
                IdentityKey = key,
            };
        }
        _byKey[key] = acc;
        _byAccountId[acc.AccountId] = acc;
        IndexBoundEmail(acc);
        return acc;
    }

    private Account AccountFromRow(Persistence.AccountRow row)
    {
        var acc = new Account
        {
            AccountId = row.AccountId,
            Username = row.Username,
            IdentityKey = row.IdentityKey,
            CreatedAt = row.CreatedAt,
            LastActiveUtc = row.LastSeen,
            AuthSecretHash = row.AuthSecretHash ?? "",
            Role = string.IsNullOrWhiteSpace(row.Role) ? "player" : row.Role,
            LastPingMs = row.LastPingMs,
            RunsCompleted = row.RunsCompleted,
            Victories = row.Victories,
            Defeats = row.Defeats,
            BestDay = row.BestDay,
        };
        bool loadedPrefsFromJson = LoadCareerJsonIntoAccount(acc, row.CareerJson);
        if (!loadedPrefsFromJson)
            TryLoadAccountPreferenceColumnsFromDb(acc);
        NormalizeAccountRankAndFoilFields(acc);
        return acc;
    }

    private void TryLoadAccountPreferenceColumnsFromDb(Account acc)
    {
        try
        {
            _db.ExecuteRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT local_rank_tier, local_rank_division, local_rank_points,
                           local_rank_rating, local_rank_display_enabled,
                           unlock_all_foil_card_skins, auto_equip_all_foil_skins
                    FROM accounts
                    WHERE account_id = $id
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$id", acc.AccountId.ToString("D"));
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    if (!r.IsDBNull(0)) acc.LocalRankTier = r.GetInt32(0);
                    if (!r.IsDBNull(1)) acc.LocalRankDivision = r.GetInt32(1);
                    if (!r.IsDBNull(2)) acc.LocalRankPoints = r.GetInt32(2);
                    if (!r.IsDBNull(3)) acc.LocalRankRating = r.GetInt32(3);
                    if (!r.IsDBNull(4)) acc.LocalRankDisplayEnabled = r.GetInt32(4) != 0;
                    if (!r.IsDBNull(5)) acc.UnlockAllFoilCardSkins = r.GetInt32(5) != 0;
                    if (!r.IsDBNull(6)) acc.AutoEquipAllFoilSkins = r.GetInt32(6) != 0;
                }
                return 0;
            });
        }
        catch { }
    }

    private static bool LoadCareerJsonIntoAccount(Account acc, string? careerJson)
    {
        if (string.IsNullOrWhiteSpace(careerJson)) return false;
        bool hasAnyPrefField = false;
        try
        {
            var snap = JsonSerializer.Deserialize<CareerSnapshotDto>(careerJson, JsonOpts);
            if (snap == null) return false;
            if (snap.Heroes != null)
            {
                foreach (var kv in snap.Heroes)
                {
                    if (kv.Value == null) continue;
                    kv.Value.Hero = string.IsNullOrEmpty(kv.Value.Hero) ? kv.Key : kv.Value.Hero;
                    acc.HeroStats[kv.Key] = kv.Value;
                }
            }
            if (snap.RecordedRunIds != null)
            {
                foreach (string rid in snap.RecordedRunIds)
                {
                    if (!string.IsNullOrWhiteSpace(rid)) acc.RecordedRunIds.Add(rid);
                }
            }
            if (snap.HeroLoadouts != null)
            {
                foreach (var kv in snap.HeroLoadouts)
                {
                    if (kv.Value == null) continue;
                    var cloned = kv.Value.Clone();
                    cloned.HeroId = string.IsNullOrEmpty(cloned.HeroId) ? kv.Key : cloned.HeroId;
                    acc.HeroLoadouts[kv.Key] = cloned;
                }
            }
            if (snap.UnopenedChestCount.HasValue)
            {
                acc.UnopenedChestCount = Math.Max(0, snap.UnopenedChestCount.Value);
            }
            if (snap.OpenedCardSkinIds != null)
            {
                foreach (string sid in snap.OpenedCardSkinIds)
                {
                    string norm = NormalizeCollectibleId(sid);
                    if (!string.IsNullOrEmpty(norm)) acc.OpenedCardSkinIds.Add(norm);
                }
            }
            if (snap.Gems.HasValue)
            {
                acc.Gems = Math.Max(0, snap.Gems.Value);
            }
            if (!string.IsNullOrWhiteSpace(snap.BoundEmail))
            {
                acc.BoundEmail = NormalizeEmail(snap.BoundEmail);
            }
            if (!string.IsNullOrWhiteSpace(snap.DailySpecialPurchaseDateUtc))
            {
                acc.DailySpecialPurchaseDateUtc = snap.DailySpecialPurchaseDateUtc.Trim();
            }
            if (snap.DailySpecialPurchasedIds != null)
            {
                foreach (string pid in snap.DailySpecialPurchasedIds)
                {
                    string norm = NormalizeCollectibleId(pid);
                    if (!string.IsNullOrEmpty(norm)) acc.DailySpecialPurchasedIds.Add(norm);
                }
            }
            if (!string.IsNullOrWhiteSpace(snap.DailySpecialViewedDateUtc))
            {
                acc.DailySpecialViewedDateUtc = snap.DailySpecialViewedDateUtc.Trim();
            }
            if (snap.LocalRankTier.HasValue)
            {
                acc.LocalRankTier = snap.LocalRankTier.Value;
                hasAnyPrefField = true;
            }
            if (snap.LocalRankDivision.HasValue)
            {
                acc.LocalRankDivision = snap.LocalRankDivision.Value;
                hasAnyPrefField = true;
            }
            if (snap.LocalRankPoints.HasValue)
            {
                acc.LocalRankPoints = snap.LocalRankPoints.Value;
                hasAnyPrefField = true;
            }
            if (snap.LocalRankRating.HasValue)
            {
                acc.LocalRankRating = snap.LocalRankRating.Value;
                hasAnyPrefField = true;
            }
            if (snap.LocalRankDisplayEnabled.HasValue)
            {
                acc.LocalRankDisplayEnabled = snap.LocalRankDisplayEnabled.Value;
                hasAnyPrefField = true;
            }
            if (snap.RecordedRankRunIds != null)
            {
                foreach (string rid in snap.RecordedRankRunIds)
                {
                    if (!string.IsNullOrWhiteSpace(rid)) acc.RecordedRankRunIds.Add(rid);
                }
            }
            if (snap.UnlockAllFoilCardSkins.HasValue)
            {
                acc.UnlockAllFoilCardSkins = snap.UnlockAllFoilCardSkins.Value;
                hasAnyPrefField = true;
            }
            if (snap.AutoEquipAllFoilSkins.HasValue)
            {
                acc.AutoEquipAllFoilSkins = snap.AutoEquipAllFoilSkins.Value;
                hasAnyPrefField = true;
            }
        }
        catch { }
        return hasAnyPrefField;
    }

    internal static void NormalizeAccountRankAndFoilFields(Account acc)
    {
        acc.LocalRankTier = Math.Clamp(acc.LocalRankTier, LocalRankMinTier, LocalRankMaxTier);
        if (acc.LocalRankTier >= LocalRankLegendTier)
        {
            acc.LocalRankDivision = LocalRankHighestDivision;
            acc.LocalRankPoints = 0;
        }
        else
        {
            acc.LocalRankDivision = Math.Clamp(acc.LocalRankDivision, LocalRankHighestDivision, LocalRankLowestDivision);
            acc.LocalRankPoints = Math.Clamp(acc.LocalRankPoints, 0, LocalRankStarsPerDivision - 1);
        }
        acc.LocalRankRating = Math.Clamp(acc.LocalRankRating, 0, 99999);
        if (!acc.UnlockAllFoilCardSkins)
            acc.AutoEquipAllFoilSkins = false;
    }

    private static string SerializeCareerJson(Account acc)
    {
        NormalizeAccountRankAndFoilFields(acc);
        var dto = new CareerSnapshotDto
        {
            Heroes = acc.HeroStats,
            RecordedRunIds = acc.RecordedRunIds.TakeLast(500).ToList(),
            HeroLoadouts = acc.HeroLoadouts,
            UnopenedChestCount = acc.UnopenedChestCount,
            OpenedCardSkinIds = acc.OpenedCardSkinIds.ToList(),
            Gems = acc.Gems,
            BoundEmail = string.IsNullOrWhiteSpace(acc.BoundEmail) ? null : acc.BoundEmail,
            DailySpecialPurchaseDateUtc = string.IsNullOrWhiteSpace(acc.DailySpecialPurchaseDateUtc) ? null : acc.DailySpecialPurchaseDateUtc,
            DailySpecialPurchasedIds = acc.DailySpecialPurchasedIds.ToList(),
            DailySpecialViewedDateUtc = string.IsNullOrWhiteSpace(acc.DailySpecialViewedDateUtc) ? null : acc.DailySpecialViewedDateUtc,
            LocalRankTier = acc.LocalRankTier,
            LocalRankDivision = acc.LocalRankDivision,
            LocalRankPoints = acc.LocalRankPoints,
            LocalRankRating = acc.LocalRankRating,
            LocalRankDisplayEnabled = acc.LocalRankDisplayEnabled,
            RecordedRankRunIds = acc.RecordedRankRunIds.TakeLast(500).ToList(),
            UnlockAllFoilCardSkins = acc.UnlockAllFoilCardSkins,
            AutoEquipAllFoilSkins = acc.AutoEquipAllFoilSkins,
        };
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    /// <summary>
    /// 导出用于跨设备存档迁移的脱敏生涯快照：保留全量英雄战绩、藏品/皮肤配装、宝石、未开宝箱、本地段位、全闪卡开关与特惠进度，
    /// 严格剥离 BoundEmail / 口令哈希 / 令牌等隐私与鉴权凭据。
    /// </summary>
    public CareerSnapshotDto ExportPortableCareerSnapshot(Account acc)
    {
        if (acc == null) return new CareerSnapshotDto();
        lock (_lock)
        {
            NormalizeAccountRankAndFoilFields(acc);
            var heroes = new Dictionary<string, HeroCareerStats>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in acc.HeroStats)
            {
                if (kv.Value != null)
                    heroes[kv.Key] = CloneStats(kv.Value);
            }

            var loadouts = new Dictionary<string, HeroLoadoutState>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in acc.HeroLoadouts)
            {
                if (kv.Value != null)
                    loadouts[kv.Key] = kv.Value.Clone();
            }

            return new CareerSnapshotDto
            {
                Heroes = heroes,
                RecordedRunIds = acc.RecordedRunIds.TakeLast(500).ToList(),
                HeroLoadouts = loadouts,
                UnopenedChestCount = Math.Max(0, acc.UnopenedChestCount),
                OpenedCardSkinIds = acc.OpenedCardSkinIds.ToList(),
                Gems = Math.Max(0, acc.Gems),
                BoundEmail = null,
                DailySpecialPurchaseDateUtc = string.IsNullOrWhiteSpace(acc.DailySpecialPurchaseDateUtc) ? null : acc.DailySpecialPurchaseDateUtc,
                DailySpecialPurchasedIds = acc.DailySpecialPurchasedIds.ToList(),
                DailySpecialViewedDateUtc = string.IsNullOrWhiteSpace(acc.DailySpecialViewedDateUtc) ? null : acc.DailySpecialViewedDateUtc,
                LocalRankTier = acc.LocalRankTier,
                LocalRankDivision = acc.LocalRankDivision,
                LocalRankPoints = acc.LocalRankPoints,
                LocalRankRating = acc.LocalRankRating,
                LocalRankDisplayEnabled = acc.LocalRankDisplayEnabled,
                RecordedRankRunIds = acc.RecordedRankRunIds.TakeLast(500).ToList(),
                UnlockAllFoilCardSkins = acc.UnlockAllFoilCardSkins,
                AutoEquipAllFoilSkins = acc.AutoEquipAllFoilSkins,
            };
        }
    }

    /// <summary>
    /// 存档导入事务提交后从 SQLite 原子刷新内存账号对象（保持现有活跃登录令牌与口令哈希不失效）。
    /// </summary>
    public Account? ReloadAccountFromDb(Guid accountId)
    {
        if (accountId == Guid.Empty) return null;
        _dirtyAccounts.TryRemove(accountId, out _);
        _dirtySaveRetries.TryRemove(accountId, out _);

        var row = _db.LoadAccountById(accountId);
        if (row == null) return null;

        lock (_lock)
        {
            if (_byAccountId.TryGetValue(accountId, out var existing))
            {
                string preservedEmail = existing.BoundEmail;
                existing.RunsCompleted = row.RunsCompleted;
                existing.Victories = row.Victories;
                existing.Defeats = row.Defeats;
                existing.BestDay = row.BestDay;
                existing.LastActiveUtc = DateTime.UtcNow;
                existing.HeroStats.Clear();
                existing.RecordedRunIds.Clear();
                existing.HeroLoadouts.Clear();
                existing.OpenedCardSkinIds.Clear();
                existing.DailySpecialPurchaseDateUtc = "";
                existing.DailySpecialPurchasedIds.Clear();
                existing.DailySpecialViewedDateUtc = "";
                existing.UnopenedChestCount = 30;
                existing.Gems = 999999;
                existing.LocalRankTier = LocalRankMinTier;
                existing.LocalRankDivision = LocalRankLowestDivision;
                existing.LocalRankPoints = 0;
                existing.LocalRankRating = LocalRankDefaultRating;
                existing.LocalRankDisplayEnabled = true;
                existing.RecordedRankRunIds.Clear();
                existing.UnlockAllFoilCardSkins = false;
                existing.AutoEquipAllFoilSkins = false;

                bool loadedPrefs = LoadCareerJsonIntoAccount(existing, row.CareerJson);
                if (!loadedPrefs)
                    TryLoadAccountPreferenceColumnsFromDb(existing);
                NormalizeAccountRankAndFoilFields(existing);
                if (string.IsNullOrWhiteSpace(existing.BoundEmail) && !string.IsNullOrWhiteSpace(preservedEmail))
                {
                    existing.BoundEmail = preservedEmail;
                }
                IndexBoundEmail(existing);
                return existing;
            }

            var loaded = AccountFromRow(row);
            _byKey[loaded.IdentityKey] = loaded;
            _byAccountId[loaded.AccountId] = loaded;
            IndexBoundEmail(loaded);
            return loaded;
        }
    }

    private void IndexBoundEmail(Account acc)
    {
        if (!string.IsNullOrWhiteSpace(acc.BoundEmail))
        {
            _byEmail[acc.BoundEmail] = acc;
        }
    }

    // ── 多端持久化 Token 管理 ────────────────────────────────────────────────

    /// <summary>
    /// 签发新的持久化令牌对并落盘至 account_tokens。
    /// 同一账号允许最多 5 端并存活跃令牌不互踢，超出上限时仅淘汰最旧 1 枚。
    /// </summary>
    public IssuedTokenPair IssuePersistentTokens(Account acc, string clientKind = "game", string deviceId = "")
    {
        DateTime now = DateTime.UtcNow;
        string kind = NormalizeClientKind(clientKind);
        string dev = (deviceId ?? "").Trim();
        if (dev.Length > 64) dev = dev[..64];

        DateTime accessExp = now.AddHours(24);
        DateTime refreshExp = now.AddDays(30);
        string access = BuildJwtAccessToken(acc, now, accessExp);
        string refresh = "ref_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        string accessHash = Fingerprint(access);
        string refreshHash = Fingerprint(refresh);

        _db.UpsertAccountToken(new Persistence.AccountTokenRow(
            accessHash, acc.AccountId, "access", kind, dev, now, accessExp, null));
        _db.UpsertAccountToken(new Persistence.AccountTokenRow(
            refreshHash, acc.AccountId, "refresh", kind, dev, now, refreshExp, null));

        // 限制多端活跃令牌上限为 5，不互踢现有并存端
        var trimmedAccess = _db.TrimExcessAccountTokens(acc.AccountId, "access", MaxActiveTokensPerType, now);
        var trimmedRefresh = _db.TrimExcessAccountTokens(acc.AccountId, "refresh", MaxActiveTokensPerType, now);
        foreach (string oldHash in trimmedAccess) _tokenCache.TryRemove(oldHash, out _);
        foreach (string oldHash in trimmedRefresh) _tokenCache.TryRemove(oldHash, out _);

        _tokenCache[accessHash] = new CachedToken(accessHash, acc.AccountId, "access", kind, accessExp, false);
        _tokenCache[refreshHash] = new CachedToken(refreshHash, acc.AccountId, "refresh", kind, refreshExp, false);

        lock (_lock)
        {
            acc.AccessToken = access;
            acc.RefreshToken = refresh;
            acc.AccessExpiresAt = accessExp;
            acc.RefreshExpiresAt = refreshExp;
            acc.LastActiveUtc = now;
        }

        return new IssuedTokenPair(access, refresh, accessExp, refreshExp, kind);
    }

    /// <summary>
    /// 校验 Access Token（仅接受未吊销且未过期的 access 类型令牌；内存未命中时自动回查 SQLite 保证重启 100% 存活）。
    /// </summary>
    public Account? FindByAccessToken(string? token)
    {
        string raw = StripBearerPrefix(token);
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var entry = ResolveTokenEntry(raw);
        if (entry == null || entry.IsRevoked) return null;
        if (!string.Equals(entry.TokenType, "access", StringComparison.OrdinalIgnoreCase)) return null;
        if (entry.ExpiresAt <= DateTime.UtcNow)
        {
            _tokenCache.TryRemove(entry.TokenHash, out _);
            return null;
        }

        var acc = ResolveAccountByGuid(entry.AccountId);
        if (acc != null)
            acc.LastActiveUtc = DateTime.UtcNow;
        return acc;
    }

    /// <summary>
    /// 使用 Refresh Token（兼容旧客户端传有效 Access Token）轮换签发全新令牌对并落盘，同时吊销旧 Refresh Token。
    /// </summary>
    public (bool Ok, Account? Account, IssuedTokenPair? Tokens, string? ErrorZh) TryRefreshTokens(
        string? rawToken,
        string clientKind = "game",
        string deviceId = "")
    {
        string clean = StripBearerPrefix(rawToken);
        if (string.IsNullOrWhiteSpace(clean))
            return (false, null, null, "缺少刷新令牌，请重新登录。");

        var entry = ResolveTokenEntry(clean);
        if (entry == null || entry.IsRevoked || entry.ExpiresAt <= DateTime.UtcNow)
            return (false, null, null, "刷新令牌无效或已过期，请重新登录。");

        var acc = ResolveAccountByGuid(entry.AccountId);
        if (acc == null)
            return (false, null, null, "关联账号不存在，请重新登录。");

        string effectiveKind = string.IsNullOrWhiteSpace(clientKind) ? entry.ClientKind : clientKind;
        var nextPair = IssuePersistentTokens(acc, effectiveKind, deviceId);

        // 若使用 refresh 令牌刷新，则安全轮换吊销旧 refresh 令牌，防止重放
        if (string.Equals(entry.TokenType, "refresh", StringComparison.OrdinalIgnoreCase))
        {
            RevokeTokenHash(entry.TokenHash);
        }

        return (true, acc, nextPair, null);
    }

    /// <summary>主动吊销指定明文令牌（用于登出）。</summary>
    public bool RevokeToken(string? rawToken)
    {
        string clean = StripBearerPrefix(rawToken);
        if (string.IsNullOrWhiteSpace(clean)) return false;
        string hash = Fingerprint(clean);
        RevokeTokenHash(hash);
        return true;
    }

    /// <summary>按账号批量吊销令牌（用于改密或全端下线，可按 tokenType 过滤并豁免当前会话 AccessToken）。</summary>
    public int RevokeAllTokensForAccount(Guid accountId, string? exceptRawAccessToken = null, string? tokenType = null)
    {
        if (accountId == Guid.Empty) return 0;
        string cleanExcept = StripBearerPrefix(exceptRawAccessToken);
        string? exceptHash = string.IsNullOrWhiteSpace(cleanExcept) ? null : Fingerprint(cleanExcept);

        int count = 0;
        try
        {
            var revokedHashes = _db.RevokeAccountTokens(accountId, tokenType, exceptHash);
            count = revokedHashes.Count;
            foreach (string h in revokedHashes)
                _tokenCache.TryRemove(h, out _);
        }
        catch { }

        foreach (var kv in _tokenCache)
        {
            var entry = kv.Value;
            if (entry.AccountId != accountId) continue;
            if (!string.IsNullOrWhiteSpace(tokenType) &&
                !string.Equals(entry.TokenType, tokenType, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(exceptHash) &&
                string.Equals(entry.TokenHash, exceptHash, StringComparison.Ordinal))
                continue;
            _tokenCache.TryRemove(kv.Key, out _);
        }

        return count;
    }

    private void RevokeTokenHash(string hash)
    {
        _tokenCache.TryRemove(hash, out _);
        try { _db.RevokeAccountToken(hash); } catch { }
    }

    private CachedToken? ResolveTokenEntry(string rawToken)
    {
        string hash = Fingerprint(rawToken);
        if (_tokenCache.TryGetValue(hash, out var cached))
            return cached;

        var row = _db.LoadAccountTokenByHash(hash);
        if (row == null) return null;

        bool revoked = row.RevokedAt.HasValue;
        var entry = new CachedToken(row.TokenHash, row.AccountId, row.TokenType, row.ClientKind, row.ExpiresAt, revoked);
        if (!revoked && row.ExpiresAt > DateTime.UtcNow)
            _tokenCache[hash] = entry;
        return entry;
    }

    private Account? ResolveAccountByGuid(Guid accountId)
    {
        if (accountId == Guid.Empty) return null;
        if (_byAccountId.TryGetValue(accountId, out var acc))
            return acc;

        lock (_lock)
        {
            if (_byAccountId.TryGetValue(accountId, out acc))
                return acc;

            var row = _db.LoadAccountById(accountId);
            if (row == null) return null;
            acc = AccountFromRow(row);
            _byKey[acc.IdentityKey] = acc;
            _byAccountId[acc.AccountId] = acc;
            IndexBoundEmail(acc);
            return acc;
        }
    }

    public Account? FindByAccountId(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        if (Guid.TryParse(accountId.Trim(), out var guid))
            return ResolveAccountByGuid(guid);

        string norm = accountId.Replace("-", "").Trim();
        if (norm.Length == 32 && Guid.TryParseExact(norm, "N", out guid))
            return ResolveAccountByGuid(guid);

        return null;
    }

    public Account? FindByUsername(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        if (LooksLikeEmail(username))
        {
            string normEmail = NormalizeEmail(username);
            if (!string.IsNullOrEmpty(normEmail) && _byEmail.TryGetValue(normEmail, out var byEmailAcc))
                return byEmailAcc;
        }
        string key = "name:" + NormalizeName(ExtractEmailPrefixOrSelf(username)).ToLowerInvariant();
        if (_byKey.TryGetValue(key, out var acc)) return acc;

        var row = _db.LoadAccount(key);
        if (row == null) return null;
        lock (_lock)
        {
            if (_byKey.TryGetValue(key, out acc)) return acc;
            acc = AccountFromRow(row);
            _byKey[key] = acc;
            _byAccountId[acc.AccountId] = acc;
            IndexBoundEmail(acc);
            return acc;
        }
    }

    public IEnumerable<Account> All => _byKey.Values;

    /// <summary>记录玩家在线心跳与最近测速 RTT。</summary>
    public void TouchActivity(Account acc, int? pingMs = null)
    {
        if (acc == null) return;
        acc.LastActiveUtc = DateTime.UtcNow;
        if (pingMs.HasValue && pingMs.Value >= 0)
        {
            acc.LastPingMs = Math.Clamp(pingMs.Value, 0, 60000);
        }
    }

    /// <summary>判断账号近期是否在线（默认 3 分钟内有请求/心跳即视为在线）。</summary>
    public bool IsRecentlyOnline(Account acc, TimeSpan? window = null)
    {
        if (acc == null) return false;
        return DateTime.UtcNow - acc.LastActiveUtc <= (window ?? TimeSpan.FromMinutes(3));
    }

    /// <summary>统计当前在线玩家总数。</summary>
    public int CountOnlinePlayers(TimeSpan? window = null)
    {
        DateTime cutoff = DateTime.UtcNow - (window ?? TimeSpan.FromMinutes(3));
        int count = 0;
        foreach (var acc in _byKey.Values)
        {
            if (acc.LastActiveUtc >= cutoff) count++;
        }
        return count;
    }

    /// <summary>从 SQLite 加载全部账号、生涯战绩与有效持久化令牌到内存（服务端启动时调用）。</summary>
    public void LoadAllFromDb()
    {
        try
        {
            var rows = _db.LoadAllAccounts();
            foreach (var row in rows)
            {
                if (_byKey.ContainsKey(row.IdentityKey)) continue;
                var acc = AccountFromRow(row);
                _byKey[row.IdentityKey] = acc;
                _byAccountId[acc.AccountId] = acc;
                IndexBoundEmail(acc);
            }

            var tokens = _db.LoadActiveAccountTokens();
            foreach (var t in tokens)
            {
                _tokenCache[t.TokenHash] = new CachedToken(
                    t.TokenHash, t.AccountId, t.TokenType, t.ClientKind, t.ExpiresAt, false);
            }
            Console.WriteLine($"[AccountStore] 已加载 {_byKey.Count} 个账号与 {tokens.Count} 枚活跃持久化令牌");
        }
        catch (Exception ex) { Console.WriteLine("[AccountStore] LoadAllFromDb 失败: " + ex.Message); }
    }

    /// <summary>立即将账号与生涯战绩同步写回 SQLite（并移除挂起防抖项）。</summary>
    public void SaveAccount(Account acc)
    {
        if (acc == null) return;
        _dirtyAccounts.TryRemove(acc.AccountId, out _);
        _dirtySaveRetries.TryRemove(acc.AccountId, out _);
        SaveAccountCore(acc);
    }

    /// <summary>将所有挂起防抖的账号进度立即同步落盘（优雅停机调用）；瞬时失败时自动重入队退避重试。</summary>
    public void FlushPendingAccountSaves()
    {
        var toFlush = _dirtyAccounts.Keys.ToList();
        bool needRetrySchedule = false;
        long maxBackoffMs = AccountProgressSaveDebounceMs;

        foreach (Guid id in toFlush)
        {
            if (!_dirtyAccounts.TryRemove(id, out var acc))
                continue;

            if (SaveAccountCore(acc))
            {
                _dirtySaveRetries.TryRemove(id, out _);
                continue;
            }

            Interlocked.Increment(ref _accountSaveErrorCount);
            if (_disposed == 0)
            {
                int retries = _dirtySaveRetries.AddOrUpdate(id, 1, (_, old) => old + 1);
                if (retries <= MaxAccountSaveRetries)
                {
                    _dirtyAccounts.TryAdd(id, acc);
                    long backoff = Math.Min(8000L, 500L << Math.Min(retries - 1, 4));
                    if (backoff > maxBackoffMs) maxBackoffMs = backoff;
                    needRetrySchedule = true;
                }
                else
                {
                    _dirtySaveRetries.TryRemove(id, out _);
                }
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            if (needRetrySchedule)
                ArmAccountSaveTimer(maxBackoffMs);
            else if (!_dirtyAccounts.IsEmpty)
                ArmAccountSaveTimer(AccountProgressSaveDebounceMs);
        }
    }

    private void ArmAccountSaveTimer(long delayMs)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // P1-11：仅在未 armed 时启动定时，避免高频写入不断重置延时导致全服账号防抖饿死
        if (Interlocked.CompareExchange(ref _accountSaveTimerArmed, 1, 0) != 0)
            return;
        try
        {
            _accountSaveTimer.Change(Math.Max(50L, delayMs), Timeout.Infinite);
        }
        catch
        {
            Interlocked.Exchange(ref _accountSaveTimerArmed, 0);
        }
    }

    private void ScheduleAccountSaveDebounced(Account acc)
    {
        if (acc == null) return;
        if (Volatile.Read(ref _disposed) != 0)
        {
            SaveAccountCore(acc);
            return;
        }
        _dirtyAccounts[acc.AccountId] = acc;
        ArmAccountSaveTimer(AccountProgressSaveDebounceMs);
    }

    private void OnAccountSaveTimer(object? _)
    {
        // 先清零 armed 再消费，确保消费期间并发新写入的脏项可立即重新 arm，绝不漏盘
        Interlocked.Exchange(ref _accountSaveTimerArmed, 0);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            FlushPendingAccountSaves();
        }
        catch (Exception ex)
        {
            // 绝对兜底：防止任何未捕获异常从 ThreadPool Timer 回调逃逸导致进程终止
            Interlocked.Increment(ref _accountSaveErrorCount);
            try { Console.Error.WriteLine($"[AccountStore][ERROR] 账号防抖定时器回调异常：{ex.Message}"); } catch { }
            if (Volatile.Read(ref _disposed) == 0 && !_dirtyAccounts.IsEmpty)
                ArmAccountSaveTimer(AccountProgressSaveDebounceMs);
        }
    }

    private bool SaveAccountCore(Account acc)
    {
        try
        {
            string careerJson;
            string secretHash;
            string role;
            int pingMs;
            int runsCompleted, victories, defeats;
            uint bestDay;
            int rankTier, rankDiv, rankPts, rankRating;
            bool rankDisplay, unlockFoil, autoEquipFoil;
            lock (_lock)
            {
                careerJson = SerializeCareerJson(acc);
                secretHash = acc.AuthSecretHash;
                role = acc.Role;
                pingMs = acc.LastPingMs;
                runsCompleted = acc.RunsCompleted;
                victories = acc.Victories;
                defeats = acc.Defeats;
                bestDay = acc.BestDay;
                rankTier = acc.LocalRankTier;
                rankDiv = acc.LocalRankDivision;
                rankPts = acc.LocalRankPoints;
                rankRating = acc.LocalRankRating;
                rankDisplay = acc.LocalRankDisplayEnabled;
                unlockFoil = acc.UnlockAllFoilCardSkins;
                autoEquipFoil = acc.AutoEquipAllFoilSkins;
            }
            _db.SaveAccount(new Persistence.AccountRow(
                acc.AccountId, acc.Username, acc.IdentityKey,
                runsCompleted, victories, defeats, bestDay,
                acc.CreatedAt, DateTime.UtcNow, careerJson,
                secretHash, role, pingMs));
            SyncAccountPreferenceColumnsToDb(
                acc.AccountId, rankTier, rankDiv, rankPts, rankRating, rankDisplay, unlockFoil, autoEquipFoil);
            return true;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine($"[AccountStore][WARN] 保存账号 {acc.AccountId:N} 失败：{ex.Message}"); } catch { }
            return false;
        }
    }

    private void SyncAccountPreferenceColumnsToDb(
        Guid accountId,
        int rankTier,
        int rankDiv,
        int rankPts,
        int rankRating,
        bool rankDisplay,
        bool unlockFoil,
        bool autoEquipFoil)
    {
        try
        {
            _db.ExecuteWrite((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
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
                cmd.Parameters.AddWithValue("$rt", rankTier);
                cmd.Parameters.AddWithValue("$rd", rankDiv);
                cmd.Parameters.AddWithValue("$rp", rankPts);
                cmd.Parameters.AddWithValue("$rr", rankRating);
                cmd.Parameters.AddWithValue("$rde", rankDisplay ? 1 : 0);
                cmd.Parameters.AddWithValue("$uf", unlockFoil ? 1 : 0);
                cmd.Parameters.AddWithValue("$af", autoEquipFoil ? 1 : 0);
                cmd.Parameters.AddWithValue("$id", accountId.ToString("D"));
                cmd.ExecuteNonQuery();
            });
        }
        catch { }
    }

    // ── 本地段位（Local Ranked Progression）与全闪卡偏好开关 ────────────────

    public static string FormatLocalRankLabel(int tier, int division, int rankPoints, int rating)
    {
        int clampedTier = Math.Clamp(tier, LocalRankMinTier, LocalRankMaxTier);
        if (clampedTier >= LocalRankLegendTier)
        {
            return $"传奇 (MMR {Math.Max(0, rating)})";
        }

        string tierZh = clampedTier switch
        {
            0 => "青铜",
            1 => "白银",
            2 => "黄金",
            3 => "钻石",
            _ => "传奇",
        };
        string roman = Math.Clamp(division, LocalRankHighestDivision, LocalRankLowestDivision) switch
        {
            5 => "V",
            4 => "IV",
            3 => "III",
            2 => "II",
            _ => "I",
        };
        int stars = Math.Clamp(rankPoints, 0, LocalRankStarsPerDivision);
        return $"{tierZh} {roman} ({stars}/{LocalRankStarsPerDivision}★)";
    }

    /// <summary>按胜场计算本地段位星数变动（非 Legend）与 MMR 变动（Legend）。</summary>
    public static (int StarDelta, int LegendRatingDelta) ComputeLocalRankDeltaForWins(int victories)
    {
        int w = Math.Max(0, victories);
        return w switch
        {
            <= 3 => (-1, -25),
            <= 5 => (0, 0),
            <= 7 => (1, 15),
            <= 9 => (2, 30),
            _ => (3, 45),
        };
    }

    /// <summary>纯数学步进本地段位：满 5 星进级（5→1→下一大段 5），Bronze V 0 星封底；Legend 段位改为 Rating 增减。</summary>
    public static (int Tier, int Division, int RankPoints, int Rating) StepLocalRank(
        int tier,
        int division,
        int rankPoints,
        int rating,
        int victories)
    {
        int curTier = Math.Clamp(tier, LocalRankMinTier, LocalRankMaxTier);
        int curDiv = curTier >= LocalRankLegendTier
            ? LocalRankHighestDivision
            : Math.Clamp(division, LocalRankHighestDivision, LocalRankLowestDivision);
        int curPts = curTier >= LocalRankLegendTier
            ? 0
            : Math.Clamp(rankPoints, 0, LocalRankStarsPerDivision - 1);
        int curRating = Math.Max(0, rating);

        var (starDelta, ratingDelta) = ComputeLocalRankDeltaForWins(victories);

        if (curTier >= LocalRankLegendTier)
        {
            return (LocalRankLegendTier, LocalRankHighestDivision, 0, Math.Max(0, curRating + ratingDelta));
        }

        if (starDelta > 0)
        {
            for (int i = 0; i < starDelta; i++)
            {
                if (curTier >= LocalRankLegendTier)
                    break;
                curPts++;
                if (curPts >= LocalRankStarsPerDivision)
                {
                    curPts = 0;
                    if (curDiv > LocalRankHighestDivision)
                    {
                        curDiv--;
                    }
                    else
                    {
                        curTier++;
                        if (curTier >= LocalRankLegendTier)
                        {
                            curTier = LocalRankLegendTier;
                            curDiv = LocalRankHighestDivision;
                            curPts = 0;
                            if (curRating <= 0)
                                curRating = LocalRankDefaultRating;
                            break;
                        }
                        curDiv = LocalRankLowestDivision;
                    }
                }
            }
        }
        else if (starDelta < 0)
        {
            int losses = -starDelta;
            for (int i = 0; i < losses; i++)
            {
                if (curPts > 0)
                {
                    curPts--;
                }
                else if (curDiv < LocalRankLowestDivision)
                {
                    curDiv++;
                    curPts = LocalRankStarsPerDivision - 1;
                }
                else if (curTier > LocalRankMinTier)
                {
                    curTier--;
                    curDiv = LocalRankHighestDivision;
                    curPts = LocalRankStarsPerDivision - 1;
                }
                else
                {
                    // Bronze V 0 星封底
                    curTier = LocalRankMinTier;
                    curDiv = LocalRankLowestDivision;
                    curPts = 0;
                    break;
                }
            }
        }

        return (curTier, curDiv, curPts, curRating);
    }

    public LocalRankSnapshot GetLocalRankSnapshot(Account acc)
    {
        if (acc == null)
        {
            return new LocalRankSnapshot(
                LocalRankMinTier,
                LocalRankLowestDivision,
                0,
                LocalRankDefaultRating,
                true,
                FormatLocalRankLabel(LocalRankMinTier, LocalRankLowestDivision, 0, LocalRankDefaultRating));
        }
        lock (_lock)
        {
            NormalizeAccountRankAndFoilFields(acc);
            return BuildLocalRankSnapshotLocked(acc);
        }
    }

    private static LocalRankSnapshot BuildLocalRankSnapshotLocked(Account acc)
        => new(
            acc.LocalRankTier,
            acc.LocalRankDivision,
            acc.LocalRankPoints,
            acc.LocalRankRating,
            acc.LocalRankDisplayEnabled,
            FormatLocalRankLabel(acc.LocalRankTier, acc.LocalRankDivision, acc.LocalRankPoints, acc.LocalRankRating));

    /// <summary>更新本地段位展示开关或手动重置段位（立即落盘，隐藏展示不丢失累计进度）。</summary>
    public LocalRankSnapshot UpdateLocalRankSettings(Account acc, bool? displayEnabled = null, bool reset = false)
    {
        if (acc == null) return GetLocalRankSnapshot(acc!);
        LocalRankSnapshot snap;
        bool changed = false;
        lock (_lock)
        {
            NormalizeAccountRankAndFoilFields(acc);
            if (reset)
            {
                acc.LocalRankTier = LocalRankMinTier;
                acc.LocalRankDivision = LocalRankLowestDivision;
                acc.LocalRankPoints = 0;
                acc.LocalRankRating = LocalRankDefaultRating;
                changed = true;
            }
            if (displayEnabled.HasValue && acc.LocalRankDisplayEnabled != displayEnabled.Value)
            {
                acc.LocalRankDisplayEnabled = displayEnabled.Value;
                changed = true;
            }
            snap = BuildLocalRankSnapshotLocked(acc);
        }
        if (changed)
            SaveAccount(acc);
        return snap;
    }

    /// <summary>
    /// 对局完成结算本地段位升降星 / Legend Rating（按 runId 严格幂等防重；仅应由标准/排位无作弊对局局末调用）。
    /// 即使 LocalRankDisplayEnabled == false 亦在后台正常累计，重新开启展示立即呈现最新段位。
    /// </summary>
    public LocalRankDeltaResult ApplyLocalRankForCompletedRun(Account acc, string runId, int victories)
    {
        if (acc == null)
        {
            var empty = GetLocalRankSnapshot(acc!);
            return new LocalRankDeltaResult(false, 0, 0, empty, empty);
        }

        LocalRankSnapshot before;
        LocalRankSnapshot after;
        int starDelta;
        int ratingDelta;
        bool applied;

        lock (_lock)
        {
            NormalizeAccountRankAndFoilFields(acc);
            before = BuildLocalRankSnapshotLocked(acc);

            if (!string.IsNullOrWhiteSpace(runId) && !acc.RecordedRankRunIds.Add(runId.Trim()))
            {
                return new LocalRankDeltaResult(false, 0, 0, before, before);
            }

            (starDelta, ratingDelta) = ComputeLocalRankDeltaForWins(victories);
            var (nextTier, nextDiv, nextPts, nextRating) = StepLocalRank(
                acc.LocalRankTier,
                acc.LocalRankDivision,
                acc.LocalRankPoints,
                acc.LocalRankRating,
                victories);

            acc.LocalRankTier = nextTier;
            acc.LocalRankDivision = nextDiv;
            acc.LocalRankPoints = nextPts;
            acc.LocalRankRating = nextRating;
            NormalizeAccountRankAndFoilFields(acc);
            after = BuildLocalRankSnapshotLocked(acc);
            applied = true;
        }

        if (applied)
            SaveAccount(acc);

        return new LocalRankDeltaResult(
            applied,
            before.Tier >= LocalRankLegendTier ? 0 : starDelta,
            before.Tier >= LocalRankLegendTier ? ratingDelta : 0,
            before,
            after);
    }

    public FoilSkinPreferencesSnapshot GetFoilSkinPreferences(Account acc)
    {
        if (acc == null) return new FoilSkinPreferencesSnapshot(false, false);
        lock (_lock)
        {
            NormalizeAccountRankAndFoilFields(acc);
            return new FoilSkinPreferencesSnapshot(acc.UnlockAllFoilCardSkins, acc.AutoEquipAllFoilSkins);
        }
    }

    /// <summary>
    /// 切换「一键解锁全闪卡」与「一键自动装备全闪卡」开关（严禁修改或清空玩家真实开箱的 OpenedCardSkinIds）。
    /// - equipAll=true：开启全闪卡解锁并开启自动装备；
    /// - unequipAll=true：仅关闭自动装备（不破坏解锁态，除非同时显式传 unlockAllFoilCardSkins=false）；
    /// - 关闭 UnlockAllFoilCardSkins 时自动联动关闭 AutoEquipAllFoilSkins 并立即无损回退至玩家真实开箱集合。
    /// </summary>
    public FoilSkinPreferencesSnapshot UpdateFoilSkinPreferences(
        Account acc,
        bool? unlockAllFoilCardSkins = null,
        bool? autoEquipAllFoilSkins = null,
        bool equipAll = false,
        bool unequipAll = false)
    {
        if (acc == null) return new FoilSkinPreferencesSnapshot(false, false);
        FoilSkinPreferencesSnapshot snap;
        bool changed = false;
        lock (_lock)
        {
            bool prevUnlock = acc.UnlockAllFoilCardSkins;
            bool prevAuto = acc.AutoEquipAllFoilSkins;

            bool nextUnlock = prevUnlock;
            bool nextAuto = prevAuto;

            if (equipAll)
            {
                nextUnlock = true;
                nextAuto = true;
            }
            if (unequipAll)
            {
                nextAuto = false;
            }
            if (unlockAllFoilCardSkins.HasValue)
            {
                nextUnlock = unlockAllFoilCardSkins.Value;
                if (!nextUnlock)
                    nextAuto = false;
            }
            if (autoEquipAllFoilSkins.HasValue)
            {
                nextAuto = autoEquipAllFoilSkins.Value;
                if (nextAuto && (!unlockAllFoilCardSkins.HasValue || unlockAllFoilCardSkins.Value))
                    nextUnlock = true;
            }
            if (!nextUnlock)
                nextAuto = false;

            acc.UnlockAllFoilCardSkins = nextUnlock;
            acc.AutoEquipAllFoilSkins = nextAuto;
            changed = (prevUnlock != nextUnlock) || (prevAuto != nextAuto);
            snap = new FoilSkinPreferencesSnapshot(acc.UnlockAllFoilCardSkins, acc.AutoEquipAllFoilSkins);
        }
        if (changed)
            SaveAccount(acc);
        return snap;
    }

    /// <summary>终局或投降结算生涯战绩（按 RunId 幂等，不会重复累计）。</summary>
    public bool RecordRunCompleted(Account acc, RunState run, bool isConceded = false, int elapsedSeconds = 0)
    {
        if (acc == null || run == null) return false;
        int prestige = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 20);
        return RecordRunCompleted(
            acc, run.RunId, run.Hero, run.PlayMode, run.Day,
            run.Victories, run.Defeats, prestige, run.State, isConceded, elapsedSeconds);
    }

    /// <summary>终局或投降结算生涯战绩（支持直接从持久化行数据结算）。</summary>
    public bool RecordRunCompleted(
        Account acc,
        string runId,
        EHero hero,
        EPlayMode playMode,
        uint day,
        uint victories,
        uint defeats,
        int prestige,
        ERunState endState,
        bool isConceded = false,
        int elapsedSeconds = 0)
    {
        if (acc == null || string.IsNullOrWhiteSpace(runId)) return false;

        var dbRun = _db.LoadRun(runId);
        if (dbRun != null && !_db.TryMarkCareerRecorded(runId))
        {
            return false;
        }

        lock (_lock)
        {
            if (!acc.RecordedRunIds.Add(runId))
                return false;

            acc.RunsCompleted++;
            acc.Victories += (int)victories;
            acc.Defeats += (int)defeats;
            if (day > acc.BestDay) acc.BestDay = day;

            string heroKey = hero == EHero.Common ? "Vanessa" : hero.ToString();
            var stats = GetOrCreateHeroStatsLocked(acc, heroKey);
            stats.GamesPlayed++;
            if (playMode == EPlayMode.Ranked) stats.RankedGamesPlayed++;
            stats.PlayerVictories += (int)victories;
            stats.LivesLost += (int)defeats;
            stats.DaysPlayed += (int)Math.Max(1u, day);
            if (day > stats.BestDay) stats.BestDay = day;
            if (elapsedSeconds > 0) stats.SecondsSpentPlaying += elapsedSeconds;

            bool wonRun = !isConceded && (endState == ERunState.EndRunVictory || victories >= 10);
            int rewardChests = Game.RunEngine.ComputeRunChestCount(playMode, (int)victories, isConceded);
            if (rewardChests > 0)
            {
                stats.ChestsEarned += rewardChests;
                // G-12（#5754）：完赛奖励宝箱同步入账到账号可开宝箱余额，确保 post-run / /api/Chests/unopened 计数实时一致
                acc.UnopenedChestCount = Math.Max(0, acc.UnopenedChestCount + rewardChests);
            }
            if (wonRun)
            {
                stats.RunsWon++;
                stats.TenWinTrophies++;
                if (prestige >= 20 && defeats == 0)
                    stats.DiamondTrophies++;
                else
                    stats.GoldTrophies++;
            }
            else
            {
                stats.RunsLost++;
                if (victories >= 7)
                    stats.SilverTrophies++;
                else if (victories >= 4)
                    stats.BronzeTrophies++;
            }
        }

        SaveAccount(acc);
        return true;
    }

    /// <summary>局内增量统计（内存即时累加 + 3 秒防抖落盘，消除高频买卖卡写锁争抢）。</summary>
    public void RecordInRunProgress(
        Account acc,
        EHero hero,
        int monsterVictoriesDelta = 0,
        int monsterDefeatsDelta = 0,
        int itemsSoldDelta = 0,
        int coinsSpentDelta = 0,
        int eventsCompletedDelta = 0,
        int merchantsVisitedDelta = 0,
        long damageDealtDelta = 0,
        int legendaryAcquiredDelta = 0)
    {
        if (acc == null) return;
        string heroKey = hero == EHero.Common ? "Vanessa" : hero.ToString();

        lock (_lock)
        {
            var stats = GetOrCreateHeroStatsLocked(acc, heroKey);
            stats.MonsterVictories += monsterVictoriesDelta;
            stats.MonsterDefeats += monsterDefeatsDelta;
            stats.ItemsSold += itemsSoldDelta;
            stats.CoinsSpent += coinsSpentDelta;
            stats.EventsCompleted += eventsCompletedDelta;
            stats.MerchantsVisited += merchantsVisitedDelta;
            stats.DamageDealt += damageDealtDelta;
            stats.LegendaryItemsAcquired += legendaryAcquiredDelta;
            acc.LastActiveUtc = DateTime.UtcNow;
        }

        ScheduleAccountSaveDebounced(acc);
    }

    /// <summary>返回全量英雄的真实生涯统计快照（供 /api/PlayerProfiles/me/career 使用）。</summary>
    public List<HeroCareerStats> GetAllHeroCareerStats(Account acc)
    {
        lock (_lock)
        {
            var result = new List<HeroCareerStats>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string h in KnownPlayableHeroes)
            {
                seen.Add(h);
                result.Add(CloneStats(GetOrCreateHeroStatsLocked(acc, h)));
            }

            foreach (var kv in acc.HeroStats)
            {
                if (seen.Add(kv.Key))
                    result.Add(CloneStats(kv.Value));
            }
            return result;
        }
    }

    private static HeroCareerStats GetOrCreateHeroStatsLocked(Account acc, string heroKey)
    {
        if (!acc.HeroStats.TryGetValue(heroKey, out var stats))
        {
            stats = new HeroCareerStats { Hero = heroKey };
            acc.HeroStats[heroKey] = stats;
        }
        return stats;
    }

    private static HeroCareerStats CloneStats(HeroCareerStats s) => new()
    {
        Hero = s.Hero,
        GamesPlayed = s.GamesPlayed,
        RankedGamesPlayed = s.RankedGamesPlayed,
        PlayerVictories = s.PlayerVictories,
        MonsterVictories = s.MonsterVictories,
        MonsterDefeats = s.MonsterDefeats,
        RunsWon = s.RunsWon,
        RunsLost = s.RunsLost,
        BestDay = s.BestDay,
        DaysPlayed = s.DaysPlayed,
        EventsCompleted = s.EventsCompleted,
        MerchantsVisited = s.MerchantsVisited,
        CoinsSpent = s.CoinsSpent,
        LivesLost = s.LivesLost,
        SecondsSpentPlaying = s.SecondsSpentPlaying,
        ItemsSold = s.ItemsSold,
        DamageDealt = s.DamageDealt,
        ChestsEarned = s.ChestsEarned,
        LegendaryItemsAcquired = s.LegendaryItemsAcquired,
        GhostBattles = s.GhostBattles,
        GhostVictories = s.GhostVictories,
        GhostRunsEnded = s.GhostRunsEnded,
        BronzeTrophies = s.BronzeTrophies,
        SilverTrophies = s.SilverTrophies,
        GoldTrophies = s.GoldTrophies,
        DiamondTrophies = s.DiamondTrophies,
        TenWinTrophies = s.TenWinTrophies,
    };

    public int Count => _byKey.Count;

    // ── 英雄配装、卡牌皮肤与宝箱库存持久化 ────────────────────────────────

    public static string NormalizeCollectibleId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        if (Guid.TryParse(id.Trim(), out var g)) return g.ToString("N");
        return id.Trim().Replace("-", "").ToLowerInvariant();
    }

    public HeroLoadoutState GetHeroLoadout(Account acc, string heroId)
    {
        string key = string.IsNullOrWhiteSpace(heroId) ? "Vanessa" : heroId.Trim();
        lock (_lock)
        {
            return GetOrCreateHeroLoadoutLocked(acc, key).Clone();
        }
    }

    public List<HeroLoadoutState> GetAllHeroLoadouts(Account acc, IEnumerable<string> heroIds)
    {
        lock (_lock)
        {
            var list = new List<HeroLoadoutState>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string h in heroIds)
            {
                if (string.IsNullOrWhiteSpace(h) || !seen.Add(h)) continue;
                list.Add(GetOrCreateHeroLoadoutLocked(acc, h).Clone());
            }
            foreach (var kv in acc.HeroLoadouts)
            {
                if (seen.Add(kv.Key))
                {
                    list.Add(kv.Value.Clone());
                }
            }
            return list;
        }
    }

    public HeroLoadoutState EquipCollectible(Account acc, string heroId, string collectibleId, string? collectibleType)
    {
        string key = string.IsNullOrWhiteSpace(heroId) ? "Vanessa" : heroId.Trim();
        string normId = NormalizeCollectibleId(collectibleId);
        HeroLoadoutState result;
        lock (_lock)
        {
            var loadout = GetOrCreateHeroLoadoutLocked(acc, key);
            if (!string.IsNullOrEmpty(normId))
            {
                switch ((collectibleType ?? "").Trim().ToLowerInvariant())
                {
                    case "hero_skin":
                    case "heroskin":
                    case "heroskins":
                        loadout.HeroSkinId = normId;
                        break;
                    case "board":
                    case "boards":
                        loadout.BoardId = normId;
                        break;
                    case "carpet":
                    case "carpets":
                        loadout.CarpetId = normId;
                        break;
                    case "card_back":
                    case "cardback":
                    case "cardbacks":
                        loadout.CardBackId = normId;
                        break;
                    case "toy":
                    case "toys":
                        loadout.ToyId = normId;
                        break;
                    case "stash":
                    case "stashes":
                        loadout.StashId = normId;
                        break;
                    case "bank":
                    case "banks":
                        loadout.BankId = normId;
                        break;
                    case "album":
                    case "albums":
                        loadout.AlbumId = normId;
                        break;
                    case "card_skin":
                    case "cardskin":
                    case "cardskins":
                        loadout.CardSkinIds ??= new List<string>();
                        if (!loadout.CardSkinIds.Contains(normId, StringComparer.OrdinalIgnoreCase))
                        {
                            loadout.CardSkinIds.Add(normId);
                        }
                        break;
                }
            }
            result = loadout.Clone();
        }
        SaveAccount(acc);
        return result;
    }

    public HeroLoadoutState UnequipCollectible(Account acc, string heroId, string collectibleId)
    {
        string key = string.IsNullOrWhiteSpace(heroId) ? "Vanessa" : heroId.Trim();
        string normId = NormalizeCollectibleId(collectibleId);
        HeroLoadoutState result;
        lock (_lock)
        {
            var loadout = GetOrCreateHeroLoadoutLocked(acc, key);
            if (!string.IsNullOrEmpty(normId))
            {
                if (string.Equals(loadout.HeroSkinId, normId, StringComparison.OrdinalIgnoreCase)) loadout.HeroSkinId = "";
                if (string.Equals(loadout.BoardId, normId, StringComparison.OrdinalIgnoreCase)) loadout.BoardId = "";
                if (string.Equals(loadout.CarpetId, normId, StringComparison.OrdinalIgnoreCase)) loadout.CarpetId = "";
                if (string.Equals(loadout.CardBackId, normId, StringComparison.OrdinalIgnoreCase)) loadout.CardBackId = "";
                if (string.Equals(loadout.ToyId, normId, StringComparison.OrdinalIgnoreCase)) loadout.ToyId = "";
                if (string.Equals(loadout.StashId, normId, StringComparison.OrdinalIgnoreCase)) loadout.StashId = "";
                if (string.Equals(loadout.BankId, normId, StringComparison.OrdinalIgnoreCase)) loadout.BankId = "";
                if (string.Equals(loadout.AlbumId, normId, StringComparison.OrdinalIgnoreCase)) loadout.AlbumId = "";
                loadout.CardSkinIds?.RemoveAll(x => string.Equals(x, normId, StringComparison.OrdinalIgnoreCase));
            }
            result = loadout.Clone();
        }
        SaveAccount(acc);
        return result;
    }

    public HeroLoadoutState ApplyEquipLoadout(
        Account acc,
        string heroId,
        string? boardId,
        string? carpetId,
        string? cardBackId,
        string? toyId,
        string? stashId,
        string? bankId,
        string? albumId,
        string? heroSkinId)
    {
        string key = string.IsNullOrWhiteSpace(heroId) ? "Vanessa" : heroId.Trim();
        HeroLoadoutState result;
        lock (_lock)
        {
            var loadout = GetOrCreateHeroLoadoutLocked(acc, key);
            if (boardId != null) loadout.BoardId = NormalizeCollectibleId(boardId);
            if (carpetId != null) loadout.CarpetId = NormalizeCollectibleId(carpetId);
            if (cardBackId != null) loadout.CardBackId = NormalizeCollectibleId(cardBackId);
            if (toyId != null) loadout.ToyId = NormalizeCollectibleId(toyId);
            if (stashId != null) loadout.StashId = NormalizeCollectibleId(stashId);
            if (bankId != null) loadout.BankId = NormalizeCollectibleId(bankId);
            if (albumId != null) loadout.AlbumId = NormalizeCollectibleId(albumId);
            if (heroSkinId != null) loadout.HeroSkinId = NormalizeCollectibleId(heroSkinId);
            result = loadout.Clone();
        }
        SaveAccount(acc);
        return result;
    }

    public int GetUnopenedChestCount(Account acc)
    {
        lock (_lock) return acc.UnopenedChestCount;
    }

    public int GetGems(Account acc)
    {
        lock (_lock) return acc.Gems;
    }

    /// <summary>原子增加账号宝石余额并立即持久化（用于挑战货币奖励与活动发放）。</summary>
    public int AddGems(Account acc, int delta)
    {
        if (acc == null || delta <= 0) return acc != null ? GetGems(acc) : 0;
        int total;
        lock (_lock)
        {
            acc.Gems = Math.Max(0, acc.Gems + delta);
            total = acc.Gems;
        }
        SaveAccount(acc);
        return total;
    }

    /// <summary>原子设置账号宝石余额并立即持久化（用于测试场景与管理调整）。</summary>
    public int SetGems(Account acc, int gems)
    {
        if (acc == null) return 0;
        int clamped = Math.Max(0, gems);
        lock (_lock)
        {
            acc.Gems = clamped;
        }
        SaveAccount(acc);
        return clamped;
    }

    /// <summary>原子批量补发账号已拥有藏品 ID 并立即持久化。</summary>
    public int GrantOwnedCollectibles(Account acc, IEnumerable<string> collectibleIds)
    {
        if (acc == null || collectibleIds == null) return 0;
        int added = 0;
        lock (_lock)
        {
            foreach (string raw in collectibleIds)
            {
                string norm = NormalizeCollectibleId(raw);
                if (!string.IsNullOrEmpty(norm) && acc.OpenedCardSkinIds.Add(norm))
                {
                    added++;
                }
            }
        }
        if (added > 0)
            SaveAccount(acc);
        return added;
    }

    /// <summary>读取账号在指定 UTC 自然日内于收藏者每日特惠商店已购买的规范化藏品 ID 集合。</summary>
    public HashSet<string> GetDailySpecialPurchasedIds(Account acc, string utcDateKey)
    {
        if (acc == null || string.IsNullOrWhiteSpace(utcDateKey))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            if (!string.Equals(acc.DailySpecialPurchaseDateUtc, utcDateKey, StringComparison.Ordinal))
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return new HashSet<string>(acc.DailySpecialPurchasedIds, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>判断账号在指定 UTC 自然日内是否已查看过收藏者每日特惠商店。</summary>
    public bool HasViewedDailySpecialToday(Account acc, string utcDateKey)
    {
        if (acc == null || string.IsNullOrWhiteSpace(utcDateKey)) return false;
        lock (_lock)
        {
            return string.Equals(acc.DailySpecialViewedDateUtc, utcDateKey, StringComparison.Ordinal);
        }
    }

    /// <summary>记录账号在指定 UTC 自然日已查看每日特惠（防抖落盘避免阻塞读请求）。</summary>
    public void MarkDailySpecialViewed(Account acc, string utcDateKey)
    {
        if (acc == null || string.IsNullOrWhiteSpace(utcDateKey)) return;
        bool changed = false;
        lock (_lock)
        {
            if (!string.Equals(acc.DailySpecialViewedDateUtc, utcDateKey, StringComparison.Ordinal))
            {
                acc.DailySpecialViewedDateUtc = utcDateKey;
                changed = true;
            }
        }
        if (changed)
            ScheduleAccountSaveDebounced(acc);
    }

    /// <summary>
    /// 原子校验并执行收藏者每日特惠宝石购买：
    /// 单锁内校验是否已拥有/当日已购与宝石余额，扣减宝石、藏品入库、登记当日已购并立即持久化。
    /// </summary>
    public (bool Ok, StorePurchaseFailReason FailReason, int RemainingGems) TryPurchaseDailySpecial(
        Account acc,
        string collectibleId,
        int gemCost,
        string utcDateKey,
        bool alreadyOwnedByDefaultPool = false)
    {
        if (acc == null || string.IsNullOrWhiteSpace(collectibleId) || gemCost < 0 || string.IsNullOrWhiteSpace(utcDateKey))
            return (false, StorePurchaseFailReason.InvalidArguments, acc != null ? GetGems(acc) : 0);

        string normId = NormalizeCollectibleId(collectibleId);
        if (string.IsNullOrEmpty(normId))
            return (false, StorePurchaseFailReason.InvalidArguments, GetGems(acc));

        int remainingGems;
        lock (_lock)
        {
            if (!string.Equals(acc.DailySpecialPurchaseDateUtc, utcDateKey, StringComparison.Ordinal))
            {
                acc.DailySpecialPurchaseDateUtc = utcDateKey;
                acc.DailySpecialPurchasedIds.Clear();
            }

            if (alreadyOwnedByDefaultPool
                || acc.DailySpecialPurchasedIds.Contains(normId)
                || acc.OpenedCardSkinIds.Contains(normId))
            {
                return (false, StorePurchaseFailReason.AlreadyPurchased, acc.Gems);
            }

            if (acc.Gems < gemCost)
            {
                return (false, StorePurchaseFailReason.InsufficientGems, acc.Gems);
            }

            acc.Gems -= gemCost;
            acc.OpenedCardSkinIds.Add(normId);
            acc.DailySpecialPurchasedIds.Add(normId);
            acc.DailySpecialViewedDateUtc = utcDateKey;
            acc.LastActiveUtc = DateTime.UtcNow;
            remainingGems = acc.Gems;
        }

        SaveAccount(acc);
        return (true, StorePurchaseFailReason.None, remainingGems);
    }

    /// <summary>
    /// 原子校验并执行宝箱商店宝石购箱：
    /// 单锁内校验数量与宝石余额，扣减宝石并增加未开启宝箱库存，最后立即持久化。
    /// </summary>
    public (bool Ok, StorePurchaseFailReason FailReason, int RemainingGems, int TotalUnopenedChests) TryPurchaseStoreChests(
        Account acc,
        int quantity,
        int gemCost)
    {
        if (acc == null || quantity <= 0 || gemCost < 0)
        {
            return (
                false,
                StorePurchaseFailReason.InvalidArguments,
                acc != null ? GetGems(acc) : 0,
                acc != null ? GetUnopenedChestCount(acc) : 0);
        }

        int remainingGems;
        int totalChests;
        lock (_lock)
        {
            if (acc.Gems < gemCost)
            {
                return (false, StorePurchaseFailReason.InsufficientGems, acc.Gems, acc.UnopenedChestCount);
            }

            acc.Gems -= gemCost;
            acc.UnopenedChestCount = Math.Max(0, acc.UnopenedChestCount + quantity);
            acc.LastActiveUtc = DateTime.UtcNow;
            remainingGems = acc.Gems;
            totalChests = acc.UnopenedChestCount;
        }

        SaveAccount(acc);
        return (true, StorePurchaseFailReason.None, remainingGems, totalChests);
    }

    /// <summary>读取账号在指定赛季的通行证进度（由 SQLite account_season_progress 持久化驱动）。</summary>
    public Persistence.SeasonTrackProgressRow GetSeasonTrackProgress(Account acc, int seasonId)
        => acc == null
            ? new Persistence.SeasonTrackProgressRow(Guid.Empty, seasonId, 0, true, Array.Empty<int>(), Array.Empty<int>(), 0, 0, DateTime.UtcNow)
            : _db.LoadSeasonTrackProgress(acc.AccountId, seasonId);

    /// <summary>累加账号在指定赛季的通行证 XP 并持久化落盘。</summary>
    public int AddSeasonTrackExperience(Account acc, int seasonId, int xpDelta)
        => acc == null ? 0 : _db.AddSeasonTrackExperience(acc.AccountId, seasonId, xpDelta);

    public List<string> GetOpenedCardSkinIds(Account acc)
    {
        lock (_lock) return acc.OpenedCardSkinIds.ToList();
    }

    public int AddUnopenedChests(Account acc, int count)
    {
        int total;
        lock (_lock)
        {
            acc.UnopenedChestCount = Math.Max(0, acc.UnopenedChestCount + Math.Max(0, count));
            total = acc.UnopenedChestCount;
        }
        SaveAccount(acc);
        return total;
    }

    public (bool Ok, List<ChestOpenDraw> Draws, int RemainingChests, int TotalGems) TryOpenChests(
        Account acc,
        int requestedCount,
        Func<HashSet<string>, ChestOpenDraw> drawOne)
    {
        var draws = new List<ChestOpenDraw>();
        int remaining;
        int totalGems;
        lock (_lock)
        {
            if (requestedCount <= 0 || acc.UnopenedChestCount <= 0)
            {
                return (false, draws, acc.UnopenedChestCount, acc.Gems);
            }
            int actual = Math.Min(requestedCount, acc.UnopenedChestCount);
            for (int i = 0; i < actual; i++)
            {
                var draw = drawOne(acc.OpenedCardSkinIds);
                draws.Add(draw);
                if (draw.IsDuplicate)
                {
                    acc.Gems += Math.Max(0, draw.GemsAwarded);
                }
                else if (!string.IsNullOrEmpty(draw.NormalizedId))
                {
                    acc.OpenedCardSkinIds.Add(draw.NormalizedId);
                }
            }
            acc.UnopenedChestCount -= actual;
            remaining = acc.UnopenedChestCount;
            totalGems = acc.Gems;
        }
        SaveAccount(acc);
        return (true, draws, remaining, totalGems);
    }

    private static HeroLoadoutState GetOrCreateHeroLoadoutLocked(Account acc, string heroKey)
    {
        if (!acc.HeroLoadouts.TryGetValue(heroKey, out var loadout))
        {
            loadout = new HeroLoadoutState { HeroId = heroKey };
            acc.HeroLoadouts[heroKey] = loadout;
        }
        return loadout;
    }

    // ── 安全哈希与文本清洗工具 ──────────────────────────────────────────────

    private static readonly string JwtHeaderB64 = Base64UrlEncode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));

    /// <summary>
    /// 构造标准三段式 JWT 形态 AccessToken（header.payload.sig），payload 内含 email 与 native_verified="true"
    /// 以兼容移动端 MobileAuthService.AccountState 解析，同时由随机 jti + 192-bit 签名保证密码学熵。
    /// </summary>
    public static string BuildJwtAccessToken(Account acc, DateTime issuedAtUtc, DateTime expiresAtUtc)
    {
        string email = !string.IsNullOrWhiteSpace(acc.BoundEmail)
            ? acc.BoundEmail
            : acc.Username + "@bazaar.local";
        string payloadJson = JsonSerializer.Serialize(new
        {
            sub = acc.AccountId.ToString("D"),
            name = acc.Username,
            email,
            native_verified = "true",
            iat = new DateTimeOffset(issuedAtUtc).ToUnixTimeSeconds(),
            exp = new DateTimeOffset(expiresAtUtc).ToUnixTimeSeconds(),
            jti = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
        });
        string payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        string sigB64 = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        return $"{JwtHeaderB64}.{payloadB64}.{sigB64}";
    }

    private static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool LooksLikeEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        int at = s.IndexOf('@');
        return at > 0 && at < s.Length - 1;
    }

    public static string NormalizeEmail(string? raw)
    {
        if (!LooksLikeEmail(raw)) return string.Empty;
        string s = raw!.Trim().ToLowerInvariant();
        return s.Length > 128 ? s[..128] : s;
    }

    public static string ExtractEmailPrefixOrSelf(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        int at = s.IndexOf('@');
        if (at > 0 && at < s.Length - 1)
        {
            string prefix = s[..at].Trim();
            if (!string.IsNullOrEmpty(prefix))
                return prefix;
        }
        return s;
    }

    public static bool IsSha256Hex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length != 64) return false;
        foreach (char c in s)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public static string HashSecret(string rawSecret)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hashRaw = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(rawSecret),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);
        string sha256Hex = Fingerprint(rawSecret);
        byte[] hashSha256 = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(sha256Hex),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);
        return $"v1:{Pbkdf2Iterations}:{Convert.ToHexString(salt).ToLowerInvariant()}:{Convert.ToHexString(hashRaw).ToLowerInvariant()}:{Convert.ToHexString(hashSha256).ToLowerInvariant()}";
    }

    public static bool VerifySecretHash(string rawSecret, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(rawSecret) || string.IsNullOrWhiteSpace(storedHash))
            return false;

        string[] parts = storedHash.Split(':');
        if ((parts.Length != 4 && parts.Length != 5) || parts[0] != "v1" || !int.TryParse(parts[1], out int iterations) || iterations < 1000)
            return false;

        try
        {
            byte[] salt = Convert.FromHexString(parts[2]);
            byte[] expectedRaw = Convert.FromHexString(parts[3]);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(rawSecret),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expectedRaw.Length);
            if (CryptographicOperations.FixedTimeEquals(actual, expectedRaw))
                return true;

            // 兼容场景 1：服务端存储的是移动端 SHA-256 口令，调用方传入明文
            string sha256Input = Fingerprint(rawSecret);
            byte[] actualFromPlainSha = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(sha256Input),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expectedRaw.Length);
            if (CryptographicOperations.FixedTimeEquals(actualFromPlainSha, expectedRaw))
                return true;

            // 兼容场景 2：服务端存储了明文+SHA-256 双摘要（5 段式），移动端前端传入 SHA-256 哈希
            if (parts.Length == 5)
            {
                byte[] expectedSha256 = Convert.FromHexString(parts[4]);
                byte[] actualMobileSha = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(rawSecret.Trim().ToLowerInvariant()),
                    salt,
                    iterations,
                    HashAlgorithmName.SHA256,
                    expectedSha256.Length);
                if (CryptographicOperations.FixedTimeEquals(actualMobileSha, expectedSha256))
                    return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>剥离 Unity TMP 富文本尖括号、Unicode BiDi 双向控制符与不可见控制字符，防止 UI 注入。</summary>
    public static string SanitizeDisplayText(string? raw, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string stripped = TmpTagRegex.Replace(raw, string.Empty);
        var sb = new StringBuilder(Math.Min(stripped.Length, maxLength));
        foreach (char c in stripped)
        {
            if (IsForbiddenControlOrBidi(c)) continue;
            if (c == '<' || c == '>') continue;
            if (c == '\r' || c == '\n' || c == '\t')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(c);
            }
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString().Trim();
    }

    private static bool IsForbiddenControlOrBidi(char c)
    {
        if (char.IsControl(c) && c != '\r' && c != '\n' && c != '\t')
            return true;
        int code = c;
        return (code >= 0x202A && code <= 0x202E)
            || (code >= 0x2066 && code <= 0x2069)
            || code == 0x200E || code == 0x200F || code == 0xFEFF;
    }

    private static string StripBearerPrefix(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return string.Empty;
        string trimmed = token.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return trimmed[7..].Trim();
        return trimmed;
    }

    private static string NormalizeClientKind(string? clientKind)
    {
        string k = (clientKind ?? "game").Trim().ToLowerInvariant();
        return k is "game" or "launcher" or "web" ? k : "game";
    }

    public static string NormalizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Player";
        string sanitized = SanitizeDisplayText(raw, 64);
        var sb = new StringBuilder(sanitized.Length);
        foreach (char c in sanitized)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c > 127)
                sb.Append(c);
        }
        string s = sb.ToString();
        if (string.IsNullOrEmpty(s)) s = "Player";
        if (s.Length > 32) s = s[..32];
        return s;
    }

    private static string DeriveNameFromFingerprint(string ticket)
    {
        string fp = Fingerprint(ticket);
        return "Player_" + fp[..8];
    }

    public static string Fingerprint(string s)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s ?? ""))).ToLowerInvariant();

    private static Guid GuidFromHash(string s)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(s));
        byte[] g = new byte[16];
        Array.Copy(hash, g, 16);
        return new Guid(g);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _accountSaveTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        try { FlushPendingAccountSaves(); } catch { }
        try { _accountSaveTimer.Dispose(); } catch { }
    }
}
