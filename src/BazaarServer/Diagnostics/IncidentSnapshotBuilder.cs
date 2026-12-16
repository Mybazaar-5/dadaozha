using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Reports;
using BazaarServer.Storage;

namespace BazaarServer.Diagnostics;

/// <summary>
/// 诊断输出强制脱敏与自校验器：
/// 确保任何对外导出的实战诊断快照（Text / JSON / 20 盘战斗日志 / FlightRecorder 尾日志）绝不残留
/// Authorization / Bearer Token / 会话口令 / 密码哈希 / 邮箱 / 非回环私服 IP 或本机用户路径。
/// </summary>
public static partial class IncidentSnapshotRedactor
{
    private static readonly Regex EmailRegex = MyEmailRegex();
    private static readonly Regex NonLoopbackIpv4Regex = MyNonLoopbackIpv4Regex();
    private static readonly Regex NonLoopbackIpv6BracketRegex = MyNonLoopbackIpv6BracketRegex();
    private static readonly Regex UrlCredRegex = MyUrlCredRegex();
    private static readonly Regex PasswordHashValueRegex = MyPasswordHashValueRegex();
    private static readonly Regex PasswordHashKeyValueRegex = MyPasswordHashKeyValueRegex();
    private static readonly Regex AuthHeaderLineRegex = MyAuthHeaderLineRegex();
    private static readonly Regex SecretKeyValueRegex = MySecretKeyValueRegex();
    private static readonly Regex WindowsUserPathRegex = MyWindowsUserPathRegex();
    private static readonly Regex UnixUserPathRegex = MyUnixUserPathRegex();
    private static readonly Regex UnredactedBearerCheckRegex = MyUnredactedBearerCheckRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex MyEmailRegex();

    [GeneratedRegex(@"(?<![\d\.])(?!(?:127\.0\.0\.1|0\.0\.0\.0)(?![\d\.]))(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\d\.])", RegexOptions.CultureInvariant)]
    private static partial Regex MyNonLoopbackIpv4Regex();

    [GeneratedRegex(@"\[(?:::ffff:)?(?!::1\])([0-9a-fA-F]{0,4}:){2,7}[0-9a-fA-F]{0,4}\]", RegexOptions.CultureInvariant)]
    private static partial Regex MyNonLoopbackIpv6BracketRegex();

    [GeneratedRegex(@"(?i)(https?://)([^/\s:@""']+):([^/\s@""']+)@", RegexOptions.CultureInvariant)]
    private static partial Regex MyUrlCredRegex();

    [GeneratedRegex(@"(?i)(?:\$2[aby]\$\d{2}\$[./A-Za-z0-9]{20,}|pbkdf2(?::sha\d+)?\$[^\s"",;]+|argon2(?:id|i|d)?\$[^\s"",;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex MyPasswordHashValueRegex();

    [GeneratedRegex(@"(?i)(""?(?:password_?hash|auth_?secret_?hash|passwd_?hash|salt_?hash)""?\s*[:=]\s*""?)(?!\[REDACTED_HASH\]|\[REDACTED\])([^"",;\s\r\n]+)(""?)")]
    private static partial Regex MyPasswordHashKeyValueRegex();

    [GeneratedRegex(@"(?im)^(\s*(?:authorization|cookie|set-cookie|x-workshop-token|x-planner-session|x-api-key)\s*:\s*)(?!\[REDACTED\]|<REDACTED_TOKEN>)(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MyAuthHeaderLineRegex();

    [GeneratedRegex(@"(?i)(""?(?:authorization|bearer_?token|access_?token|refresh_?token|auth_?token|session_?token|game_?driver_?token|workshop_?token|x-workshop-token|x-planner-session|password|passwd|auth_?secret|secret_?key|api_?key|private_?key|cookie)""?\s*[:=]\s*""?)(?!\[REDACTED\]|\[REDACTED_HASH\]|<REDACTED_TOKEN>)([^"",;\r\n&\s]+)(""?)")]
    private static partial Regex MySecretKeyValueRegex();

    [GeneratedRegex(@"(?i)([A-Z]:[\\/]+Users[\\/]+)([^\\/\s""'<>|]+)", RegexOptions.CultureInvariant)]
    private static partial Regex MyWindowsUserPathRegex();

    [GeneratedRegex(@"(?i)(/home/|/Users/)([^/\s""'<>|]+)", RegexOptions.CultureInvariant)]
    private static partial Regex MyUnixUserPathRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+(?!\[REDACTED\]|<REDACTED_TOKEN>)[A-Za-z0-9\-._~+/=]{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex MyUnredactedBearerCheckRegex();

    public sealed record RedactionVerificationResult(
        bool Passed,
        int ScrubbedViolationCount,
        IReadOnlyList<string> DetectedCategories);

    /// <summary>对文本执行完整脱敏（Token/口令/密码哈希/邮箱/非回环 IP/用户目录路径），同时严格保持合法 JSON 结构。</summary>
    public static string SanitizeText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string s = DiagnosticsRedactor.RedactText(raw);
        s = UrlCredRegex.Replace(s, "$1[REDACTED_CRED]@");
        s = AuthHeaderLineRegex.Replace(s, "$1[REDACTED]");
        s = PasswordHashKeyValueRegex.Replace(s, "$1[REDACTED_HASH]$3");
        s = PasswordHashValueRegex.Replace(s, "[REDACTED_HASH]");
        s = SecretKeyValueRegex.Replace(s, "$1[REDACTED]$3");
        s = EmailRegex.Replace(s, "[REDACTED_EMAIL]");
        s = NonLoopbackIpv4Regex.Replace(s, "[REDACTED_IP]");
        s = NonLoopbackIpv6BracketRegex.Replace(s, "[[REDACTED_IP]]");
        s = WindowsUserPathRegex.Replace(s, "$1<USER>");
        s = UnixUserPathRegex.Replace(s, "$1<USER>");
        return s;
    }

    /// <summary>脱敏并截断单行摘要。</summary>
    public static string SanitizeInline(string? raw, int maxChars = 160)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        string clean = SanitizeText(raw).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length <= maxChars)
            return clean;
        return clean[..Math.Max(0, maxChars - 1)] + "…";
    }

    /// <summary>
    /// 脱敏后二次自校验：扫描输出是否仍残留任何未脱敏凭证、密码哈希、邮箱或非回环 IP；
    /// 若命中则再次强制擦除并返回精确校验结果。
    /// </summary>
    public static (string CleanText, RedactionVerificationResult Verification) SanitizeAndVerify(string? raw)
    {
        string clean = SanitizeText(raw);
        var categories = DetectLeaks(clean);
        if (categories.Count == 0)
        {
            return (clean, new RedactionVerificationResult(Passed: true, ScrubbedViolationCount: 0, DetectedCategories: Array.Empty<string>()));
        }

        // 二次兜底强清
        string secondPass = SanitizeText(clean);
        var remaining = DetectLeaks(secondPass);
        return (
            secondPass,
            new RedactionVerificationResult(
                Passed: remaining.Count == 0,
                ScrubbedViolationCount: categories.Count,
                DetectedCategories: remaining.Count > 0 ? remaining : categories));
    }

    /// <summary>纯只读检测文本中是否包含任何敏感泄露模式。</summary>
    public static List<string> DetectLeaks(string? text)
    {
        var hits = new List<string>();
        if (string.IsNullOrEmpty(text))
            return hits;

        if (UnredactedBearerCheckRegex.IsMatch(text))
            hits.Add("BEARER_TOKEN");
        if (PasswordHashValueRegex.IsMatch(text) || PasswordHashKeyValueRegex.IsMatch(text))
            hits.Add("PASSWORD_HASH");
        if (AuthHeaderLineRegex.IsMatch(text) || SecretKeyValueRegex.IsMatch(text))
            hits.Add("SECRET_KEY_VALUE");
        if (EmailRegex.IsMatch(text))
            hits.Add("EMAIL");
        if (NonLoopbackIpv4Regex.IsMatch(text) || NonLoopbackIpv6BracketRegex.IsMatch(text))
            hits.Add("NON_LOOPBACK_IP");
        if (UrlCredRegex.IsMatch(text))
            hits.Add("URL_CREDENTIAL");

        return hits;
    }
}

/// <summary>
/// 最近 20 盘完整战斗实战诊断日志的持久化滚动存储（自动轮转、重启不丢、绝不膨胀）。
/// 默认落盘至 <c>&lt;stateDir&gt;/recent_combats_diag.jsonl</c>，最多保留 <see cref="MaxRecentCombats"/> 条完整记录。
/// </summary>
public sealed class RecentCombatDiagStore
{
    public const int MaxRecentCombats = 20;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string? _storageFilePath;
    private readonly object _sync = new();
    private readonly List<IncidentSnapshotBuilder.CombatDiagRecord> _records = new(MaxRecentCombats + 2);
    private bool _loadedFromDisk;
    private CoreAnomalyCounterSnapshot? _lastAnomalyBaseline;

    public string? StorageFilePath => _storageFilePath;

    public RecentCombatDiagStore(string? storageFilePath = null)
    {
        _storageFilePath = string.IsNullOrWhiteSpace(storageFilePath) ? null : storageFilePath.Trim();
    }

    /// <summary>当前已留存的战斗记录数量（0..20）。</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                return _records.Count;
            }
        }
    }

    /// <summary>计算自上一盘记录以来 CoreAnomalyCounters 的增量并推进基线。</summary>
    internal CoreAnomalyCounterSnapshot ConsumeCoreAnomalyDelta(CoreAnomalyCounterSnapshot current)
    {
        lock (_sync)
        {
            var prev = _lastAnomalyBaseline;
            _lastAnomalyBaseline = current;
            if (prev == null)
                return new CoreAnomalyCounterSnapshot(0, 0, 0, 0, 0, 0, 0, 0);

            return new CoreAnomalyCounterSnapshot(
                IllegalTagBlocked: Math.Max(0, current.IllegalTagBlocked - prev.IllegalTagBlocked),
                AuraNaNDetected: Math.Max(0, current.AuraNaNDetected - prev.AuraNaNDetected),
                AuraNonConvergent: Math.Max(0, current.AuraNonConvergent - prev.AuraNonConvergent),
                NumericSanitized: Math.Max(0, current.NumericSanitized - prev.NumericSanitized),
                CombatBudgetHit: Math.Max(0, current.CombatBudgetHit - prev.CombatBudgetHit),
                CombatEventTruncated: Math.Max(0, current.CombatEventTruncated - prev.CombatEventTruncated),
                CombatActionCircuitBroken: Math.Max(0, current.CombatActionCircuitBroken - prev.CombatActionCircuitBroken),
                SandstormAntiStallTriggered: Math.Max(0, current.SandstormAntiStallTriggered - prev.SandstormAntiStallTriggered));
        }
    }

    /// <summary>追加一盘完整战斗实战记录，自动轮转保留最新 20 盘并原子刷盘。</summary>
    public void Record(IncidentSnapshotBuilder.CombatDiagRecord record)
    {
        if (record == null) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            _records.Add(record);
            while (_records.Count > MaxRecentCombats)
                _records.RemoveAt(0);
            PersistLocked();
        }
    }

    /// <summary>
    /// 按最新优先（倒序）读取最近战斗实战记录；
    /// 非回环多租户请求可按 <paramref name="accountHashFilter"/> 严格隔离仅返回本账号战斗记录。
    /// </summary>
    public List<IncidentSnapshotBuilder.CombatDiagRecord> GetRecent(
        int maxCount = MaxRecentCombats,
        string? accountHashFilter = null,
        string? runIdFilter = null)
    {
        int cap = Math.Clamp(maxCount, 0, MaxRecentCombats);
        if (cap == 0)
            return new List<IncidentSnapshotBuilder.CombatDiagRecord>();

        lock (_sync)
        {
            EnsureLoadedLocked();
            var result = new List<IncidentSnapshotBuilder.CombatDiagRecord>(Math.Min(cap, _records.Count));
            for (int i = _records.Count - 1; i >= 0 && result.Count < cap; i--)
            {
                var r = _records[i];
                if (!string.IsNullOrWhiteSpace(accountHashFilter)
                    && !string.Equals(r.AccountHash, accountHashFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(runIdFilter)
                    && !string.Equals(r.RunId, runIdFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                result.Add(r);
            }
            return result;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loadedFromDisk)
            return;
        _loadedFromDisk = true;
        if (string.IsNullOrWhiteSpace(_storageFilePath) || !File.Exists(_storageFilePath))
            return;

        try
        {
            string[] lines = File.ReadAllLines(_storageFilePath, Encoding.UTF8);
            int start = Math.Max(0, lines.Length - MaxRecentCombats * 2);
            for (int i = start; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var parsed = JsonSerializer.Deserialize<IncidentSnapshotBuilder.CombatDiagRecord>(line, JsonOpts);
                    if (parsed != null)
                        _records.Add(parsed);
                }
                catch
                {
                    // 单条坏行跳过，绝不阻断其余历史战斗日志恢复
                }
            }
            while (_records.Count > MaxRecentCombats)
                _records.RemoveAt(0);
        }
        catch
        {
            // 启动读盘容错
        }
    }

    private void PersistLocked()
    {
        if (string.IsNullOrWhiteSpace(_storageFilePath))
            return;

        try
        {
            string? dir = Path.GetDirectoryName(_storageFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder(_records.Count * 1024);
            for (int i = 0; i < _records.Count; i++)
            {
                string line = JsonSerializer.Serialize(_records[i], JsonOpts);
                string cleanLine = IncidentSnapshotRedactor.SanitizeText(line);
                sb.AppendLine(cleanLine);
            }

            string tmpPath = _storageFilePath + ".tmp";
            File.WriteAllText(tmpPath, sb.ToString(), Utf8NoBom);
            File.Move(tmpPath, _storageFilePath, overwrite: true);
        }
        catch
        {
            // 诊断落盘失败不阻断游戏主链路
        }
    }
}

/// <summary>
/// P0 全要素实战黑匣子取证快照统一构建器（Layer 2 只读中枢）：
/// 聚合 6 大排错金矿模块，供 <c>GET /api/diagnostics/incident-snapshot</c>、PC / Hub / Android 诊断包及云端一键上报共享：
/// 1. 版本与运行态概览（服务端版本、GameData.db 摘要、模式/无尽/词条、启用 Mod 清单含纯视觉标记、全部海克斯）；
/// 2. 完整盘面 + 背包 + 技能实时快照（SlotIndex/Size/Tiny/Tier/中英文名/TemplateId/主附魔+全部副附魔槽 ExtraEnchantments/关键数值/官方可见+光环标签 + CoreAnomalyCounters/循环光环环路诊断）；
/// 3. 最近 20 盘完整战斗实战日志（持久化滚动留存，含 0ms/终局全卡明细、事件总数与 60k/90k 裁切/硬截断标志、CoreAnomalyCounters 增量与 Top-5 触发卡）；
/// 4. 最近服务端 FlightRecorder 关键事件、异常与命令错误（去重脱敏，最近 40 条）；
/// 5. 当前货架/遭遇选项快照（Day/Hour/遭遇名/全部选项及孤儿悬空校验）；
/// 6. 脱敏自校验（严格验证无 Token/Bearer/密码哈希/邮箱/非回环私服 IP 残留）。
/// </summary>
public static class IncidentSnapshotBuilder
{
    public const int DefaultRecentCombatsLimit = RecentCombatDiagStore.MaxRecentCombats;
    public const int DefaultFlightEventsLimit = 40;
    public const int DefaultTextMaxBytes = 192 * 1024;
    public const int HardMaxTextBytes = 256 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions SnapshotJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static volatile GameDataRepository? _boundRepo;
    private static volatile ServerModHost? _boundModHost;
    private static readonly RecentCombatDiagStore FallbackStore = new();

    /// <summary>绑定进程级仓库与 Mod 宿主（在服务启动路由装配期调用，供战斗检查点解析中文名与启用 Mod）。</summary>
    public static void BindRuntimeServices(GameDataRepository? repo, ServerModHost? modHost)
    {
        if (repo != null) _boundRepo = repo;
        if (modHost != null) _boundModHost = modHost;
    }

    // ── DTO 定义 ──────────────────────────────────────────────────────────────

    public sealed class IncidentSnapshotDto
    {
        public bool Ok { get; init; } = true;
        public string SchemaVersion { get; init; } = "incident-snapshot-v2";
        public string GeneratedAtUtc { get; init; } = DateTime.UtcNow.ToString("O");
        public RuntimeOverviewDto Runtime { get; init; } = new();
        public LiveBoardSnapshotDto? ActiveRun { get; init; }
        public EncounterShelfSnapshotDto? EncounterAndShelf { get; init; }
        public List<CombatDiagRecord> RecentCombats { get; init; } = new();
        public List<FlightEventDiagEntry> FlightEvents { get; init; } = new();
        public RedactionAuditDto Redaction { get; init; } = new();
    }

    public sealed class RuntimeOverviewDto
    {
        public string ServerVersion { get; init; } = "";
        public long UptimeSeconds { get; init; }
        public GameDataDigestDto GameData { get; init; } = new();
        public ActiveModeDigestDto? ActiveMode { get; init; }
        public List<EnabledModDiagEntry> EnabledMods { get; init; } = new();
        public List<HextechDiagEntry> ActiveHextechs { get; init; } = new();
        public int ActiveSessions { get; init; }
    }

    public sealed class GameDataDigestDto
    {
        public string Hash { get; init; } = "";
        public string SourceName { get; init; } = "";
        public int TotalCards { get; init; }
        public int Items { get; init; }
        public int Skills { get; init; }
        public int Encounters { get; init; }
        public int Monsters { get; init; }
        public int OfficialZhEntries { get; init; }
        public int OverlayZhEntries { get; init; }
    }

    public sealed class ActiveModeDigestDto
    {
        public string PlayMode { get; init; } = "";
        public string PrimaryMode { get; init; } = "Standard";
        public string ModeNameZh { get; init; } = "标准经典";
        public bool IsEndless { get; init; }
        public string Preset { get; init; } = "PureOfficial";
        public string? CustomModeId { get; init; }
        public int MaxEnchantmentSlots { get; init; } = 1;
        public string? AllMiniSizePolicy { get; init; }
        public List<MutatorDiagEntry> Mutators { get; init; } = new();
        public List<string> SelectedModIds { get; init; } = new();
    }

    public sealed record MutatorDiagEntry(string Id, string NameZh);

    public sealed record EnabledModDiagEntry(
        string Id,
        string Name,
        string Version,
        bool IsVisualOnly,
        int CustomCards,
        int CardPatches,
        int CustomMechanics,
        int HeroPortraits,
        string ShortHash);

    public sealed record HextechDiagEntry(string Id, string Tier, string NameZh, string NameEn);

    public sealed class LiveBoardSnapshotDto
    {
        public string RunId { get; init; } = "";
        public uint Day { get; init; }
        public uint Hour { get; init; }
        public string State { get; init; } = "";
        public long StateVersion { get; init; }
        public string Hero { get; init; } = "";
        public uint Victories { get; init; }
        public uint Defeats { get; init; }
        public int Level { get; init; }
        public int Experience { get; init; }
        public int Gold { get; init; }
        public int Income { get; init; }
        public int Prestige { get; init; }
        public int Health { get; init; }
        public int HealthMax { get; init; }
        public ushort UnlockedSlotsMask { get; init; }
        public int UnlockedSlotCount { get; init; }
        public int MasterSeed { get; init; }
        public string? SeedText { get; init; }
        public int MaxEnchantmentSlots { get; init; } = 1;
        public List<CardDiagSnapshot> Hand { get; init; } = new();
        public List<CardDiagSnapshot> Stash { get; init; } = new();
        public List<CardDiagSnapshot> Skills { get; init; } = new();
        public List<CardDiagSnapshot> OtherCards { get; init; } = new();
        public AuraDiagSummary AuraState { get; init; } = new();
    }

    public sealed class AuraDiagSummary
    {
        public CoreAnomalyCounterSnapshot CoreAnomalies { get; init; } = new(0, 0, 0, 0, 0, 0, 0, 0);
        public int OutOfCombatAuraSources { get; init; }
        public bool HasActiveCyclicAura { get; init; }
        public List<string> CyclicAuraCardNames { get; init; } = new();
        public bool AnyRecentCombatAuraNonConvergent { get; init; }
    }

    public sealed class CardDiagSnapshot
    {
        public string InstanceId { get; init; } = "";
        public string Side { get; init; } = "P"; // P=Player, E=Enemy
        public string Section { get; init; } = "";
        public int SlotIndex { get; init; } = -1;
        public string Size { get; init; } = "";
        public bool IsTiny { get; init; }
        public string Tier { get; init; } = "";
        public string NameZh { get; init; } = "";
        public string NameEn { get; init; } = "";
        public string TemplateId { get; init; } = "";
        public string? CustomCardId { get; init; }
        public string? Enchantment { get; init; }
        public List<string> ExtraEnchantments { get; init; } = new();
        public List<string> TempEnchantments { get; init; } = new();
        public int? Damage { get; init; }
        public int? Shield { get; init; }
        public int? Burn { get; init; }
        public int? Poison { get; init; }
        public int? Heal { get; init; }
        public int? Regen { get; init; }
        public int? Value { get; init; }
        public int? CooldownMs { get; init; }
        public int? Multicast { get; init; }
        public int? CritChance { get; init; }
        public int? AmmoMax { get; init; }
        public bool IsDestroyed { get; init; }
        public bool IsFlying { get; init; }
        public List<string> BaseTags { get; init; } = new();
        public List<string> ExtraTags { get; init; } = new();
        public List<string> AuraTags { get; init; } = new();
        public bool HasIllegalTagInRawBag { get; init; }
    }

    public sealed class EncounterShelfSnapshotDto
    {
        public uint Day { get; init; }
        public uint Hour { get; init; }
        public string State { get; init; } = "";
        public string? CurrentEncounterId { get; init; }
        public string? CurrentEncounterNameZh { get; init; }
        public string? CurrentEncounterNameEn { get; init; }
        public string? CurrentEncounterTier { get; init; }
        public string? ParentEncounterTemplateId { get; init; }
        public string? ActiveReplacementSetId { get; init; }
        public string? ActiveExpeditionId { get; init; }
        public string? CurrentBoardId { get; init; }
        public bool CanExit { get; init; }
        public bool CanSelectMultiple { get; init; }
        public bool SelectionIsFree { get; init; }
        public uint RerollCost { get; init; }
        public uint RerollsRemaining { get; init; }
        public int SelectionsMade { get; init; }
        public int? MaxSelections { get; init; }
        public int SuspendedStatesCount { get; init; }
        public int MonsterLootPagesCount { get; init; }
        public int MonsterLootPageIndex { get; init; }
        public bool IsInHextechSelection { get; init; }
        public List<HextechDiagEntry> HextechOffers { get; init; } = new();
        public string? PendingPvpSummary { get; init; }
        public List<ShelfOptionDiagEntry> Options { get; init; } = new();
    }

    public sealed class ShelfOptionDiagEntry
    {
        public int Index { get; init; }
        public string InstanceId { get; init; } = "";
        public bool Dangling { get; init; }
        public string TemplateId { get; init; } = "";
        public string? CustomCardId { get; init; }
        public string Type { get; init; } = "";
        public string NameZh { get; init; } = "";
        public string NameEn { get; init; } = "";
        public string Tier { get; init; } = "";
        public string Size { get; init; } = "";
        public bool IsTiny { get; init; }
        public string? Enchantment { get; init; }
        public List<string> ExtraEnchantments { get; init; } = new();
        public int? BuyPrice { get; init; }
        public bool IsFreeCandidate { get; init; }
        public List<string> Tags { get; init; } = new();
    }

    public sealed class CombatDiagRecord
    {
        public string RecordedAtUtc { get; init; } = DateTime.UtcNow.ToString("O");
        public string AccountHash { get; init; } = "";
        public string RunId { get; init; } = "";
        public uint Day { get; init; }
        public uint Hour { get; init; }
        public string Hero { get; init; } = "";
        public string PlayMode { get; init; } = "";
        public bool IsPvp { get; init; }
        public string CombatType { get; init; } = "PVE";
        public string OpponentName { get; init; } = "";
        public string OpponentHero { get; init; } = "";
        public int CombatSeed { get; init; }
        public string PrimaryMode { get; init; } = "Standard";
        public string ModeNameZh { get; init; } = "标准经典";
        public bool IsEndless { get; init; }
        public List<string> MutatorIds { get; init; } = new();
        public List<HextechDiagEntry> ActiveHextechs { get; init; } = new();
        public List<string> EnabledModLabels { get; init; } = new();
        public int DurationMs { get; init; }
        public string Winner { get; init; } = "";
        public string EndReason { get; init; } = "";
        public int TotalEvents { get; init; }
        public bool HitTieredTrim60k { get; init; }
        public bool HitHardCap90k { get; init; }
        public int EventTruncatedCount { get; init; }
        public int TotalActionsExecuted { get; init; }
        public bool TotalActionCircuitBroken { get; init; }
        public int AuraNonConvergentCount { get; init; }
        public bool HasCyclicAura { get; init; }
        public int NumericSanitizedCount { get; init; }
        public int SandstormAntiStallTicks { get; init; }
        public int StatGainBudgetHits { get; init; }
        public int TickActionBudgetHits { get; init; }
        public int DispatchDepthHits { get; init; }
        public int IcdQueueDropped { get; init; }
        public List<string> AnomalyCodes { get; init; } = new();
        public CoreAnomalyCounterSnapshot CoreAnomalyDelta { get; init; } = new(0, 0, 0, 0, 0, 0, 0, 0);
        public CombatVitalsSnapshot StartVitals { get; init; } = new();
        public CombatVitalsSnapshot EndVitals { get; init; } = new();
        public double PlayerTotalDamageDealt { get; init; }
        public double OpponentTotalDamageDealt { get; init; }
        public double PlayerTotalShieldGained { get; init; }
        public double OpponentTotalShieldGained { get; init; }
        public List<CardDiagSnapshot> PreCombatHand { get; init; } = new();
        public List<CardDiagSnapshot> PreCombatStash { get; init; } = new();
        public List<CardDiagSnapshot> PreCombatSkills { get; init; } = new();
        public List<CardDiagSnapshot> EndCombatCards { get; init; } = new();
        public List<CardTriggerRankEntry> TopTriggeredCards { get; init; } = new();
        public string Source { get; init; } = "live_checkpoint";
    }

    public sealed class CombatVitalsSnapshot
    {
        public int TimeMs { get; init; }
        public int PlayerHp { get; init; }
        public int PlayerMaxHp { get; init; }
        public int PlayerShield { get; init; }
        public int PlayerBurn { get; init; }
        public int PlayerPoison { get; init; }
        public int PlayerRegen { get; init; }
        public int OpponentHp { get; init; }
        public int OpponentMaxHp { get; init; }
        public int OpponentShield { get; init; }
        public int OpponentBurn { get; init; }
        public int OpponentPoison { get; init; }
        public int OpponentRegen { get; init; }
        public bool SandstormActive { get; init; }
        public int SandstormNextDamage { get; init; }
    }

    public sealed record CardTriggerRankEntry(
        string Side,
        int SlotIndex,
        string InstanceId,
        string NameZh,
        string NameEn,
        int FireCount,
        int EventCount,
        int TotalDamage,
        int TotalShield);

    public sealed record FlightEventDiagEntry(
        string TimestampUtc,
        string Source,
        string Code,
        string Summary,
        int RepeatCount = 1);

    public sealed class RedactionAuditDto
    {
        public bool Verified { get; init; }
        public int ScrubbedViolations { get; init; }
        public List<string> Categories { get; init; } = new();
    }

    // ── 1. 战斗检查点自动采集入口（由 FlightRecorderService.RecordCombatCheckpoint 零冲突挂载）──

    /// <summary>
    /// 从权威战斗结算现场零侵入采集单盘完整实战摘要，并写入持久化 20 盘滚动诊断仓库。
    /// </summary>
    public static CombatDiagRecord? RecordCombatFromCheckpoint(
        RunState run,
        CombatResult result,
        string opponentLabel,
        bool isPvp,
        int combatSeed,
        RecentCombatDiagStore? targetStore = null,
        GameDataRepository? repoOverride = null,
        ServerModHost? modHostOverride = null)
    {
        if (run == null || result == null)
            return null;

        try
        {
            var store = targetStore ?? FlightRecorderService.Current?.CombatDiagnostics ?? FallbackStore;
            var repo = repoOverride
                ?? SessionRegistry.TryFindByRunId(run.RunId)?.Engine?.ActiveRepository
                ?? _boundModHost?.ActiveRepository
                ?? _boundRepo;
            var modHost = modHostOverride ?? _boundModHost;

            var record = BuildCombatDiagRecord(run, result, opponentLabel, isPvp, combatSeed, store, repo, modHost);
            store.Record(record);
            return record;
        }
        catch
        {
            return null;
        }
    }

    public static CombatDiagRecord BuildCombatDiagRecord(
        RunState run,
        CombatResult result,
        string opponentLabel,
        bool isPvp,
        int combatSeed,
        RecentCombatDiagStore? deltaStore,
        GameDataRepository? repo,
        ServerModHost? modHost)
    {
        var snapAfter = CoreAnomalyCounters.Snapshot();
        var delta = deltaStore != null
            ? deltaStore.ConsumeCoreAnomalyDelta(snapAfter)
            : new CoreAnomalyCounterSnapshot(0, 0, 0, 0, 0, 0, 0, 0);

        var (hand, stash, skills, _) = CaptureOwnedCardGroups(run, repo);
        var cardMetaById = new Dictionary<string, CardDiagSnapshot>(StringComparer.Ordinal);
        foreach (var c in hand) cardMetaById[c.InstanceId] = c;
        foreach (var c in stash) cardMetaById[c.InstanceId] = c;
        foreach (var c in skills) cardMetaById[c.InstanceId] = c;
        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner == ECombatantId.Opponent && !string.IsNullOrWhiteSpace(entry.InstanceId) && !cardMetaById.ContainsKey(entry.InstanceId))
            {
                cardMetaById[entry.InstanceId] = CaptureCardEntry(entry, repo, side: "E");
            }
        }

        // 解析对手名称与英雄
        string oppHero = isPvp
            ? (run.CurrentPvpOpponent?.Hero.ToString()
               ?? run.PendingPvpGhost?.Hero
               ?? (!string.IsNullOrWhiteSpace(result.Player2Hero) ? result.Player2Hero : "Unknown"))
            : "Monster";
        string oppName = ResolveOpponentDisplayName(run, opponentLabel, isPvp, repo);

        // 首帧 0ms 与末帧双边状态
        var firstTick = result.Timeline.Count > 0 ? result.Timeline[0] : null;
        var lastTick = result.Timeline.Count > 0 ? result.Timeline[^1] : null;

        int p1StartMax = firstTick?.P1MaxHp > 0
            ? firstTick.P1MaxHp
            : run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth);
        int p1StartHp = firstTick != null ? firstTick.P1Hp : run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, p1StartMax);
        int p2StartMax = firstTick?.P2MaxHp > 0
            ? firstTick.P2MaxHp
            : run.OpponentAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0);
        int p2StartHp = firstTick != null ? firstTick.P2Hp : p2StartMax;

        var startVitals = new CombatVitalsSnapshot
        {
            TimeMs = firstTick?.TimeMs ?? 0,
            PlayerHp = p1StartHp,
            PlayerMaxHp = p1StartMax,
            PlayerShield = firstTick?.P1Shield ?? 0,
            PlayerBurn = firstTick?.P1Burn ?? 0,
            PlayerPoison = firstTick?.P1Poison ?? 0,
            PlayerRegen = firstTick?.P1Regen ?? 0,
            OpponentHp = p2StartHp,
            OpponentMaxHp = p2StartMax,
            OpponentShield = firstTick?.P2Shield ?? 0,
            OpponentBurn = firstTick?.P2Burn ?? 0,
            OpponentPoison = firstTick?.P2Poison ?? 0,
            OpponentRegen = firstTick?.P2Regen ?? 0,
            SandstormActive = firstTick?.SandstormActive ?? false,
            SandstormNextDamage = firstTick?.SandstormNextDamage ?? 0,
        };

        var endVitals = new CombatVitalsSnapshot
        {
            TimeMs = lastTick?.TimeMs ?? result.DurationMs,
            PlayerHp = lastTick?.P1Hp ?? result.Player1RemainingHp,
            PlayerMaxHp = lastTick?.P1MaxHp > 0 ? lastTick.P1MaxHp : p1StartMax,
            PlayerShield = lastTick?.P1Shield ?? 0,
            PlayerBurn = lastTick?.P1Burn ?? 0,
            PlayerPoison = lastTick?.P1Poison ?? 0,
            PlayerRegen = lastTick?.P1Regen ?? 0,
            OpponentHp = lastTick?.P2Hp ?? result.Player2RemainingHp,
            OpponentMaxHp = lastTick?.P2MaxHp > 0 ? lastTick.P2MaxHp : p2StartMax,
            OpponentShield = lastTick?.P2Shield ?? 0,
            OpponentBurn = lastTick?.P2Burn ?? 0,
            OpponentPoison = lastTick?.P2Poison ?? 0,
            OpponentRegen = lastTick?.P2Regen ?? 0,
            SandstormActive = lastTick?.SandstormActive ?? false,
            SandstormNextDamage = lastTick?.SandstormNextDamage ?? 0,
        };

        // 战终单卡最终状态（合并 Timeline 末帧属性/标签 + 战前附魔/位置 + 战中临时附魔）
        var tempEnchByCard = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (result.TemporaryEnchantments is { Count: > 0 })
        {
            foreach (var te in result.TemporaryEnchantments)
            {
                if (string.IsNullOrWhiteSpace(te.CardInstanceId) || string.IsNullOrWhiteSpace(te.LastCombatEnchantment))
                    continue;
                if (!tempEnchByCard.TryGetValue(te.CardInstanceId, out var list))
                {
                    list = new List<string>(2);
                    tempEnchByCard[te.CardInstanceId] = list;
                }
                if (!list.Contains(te.LastCombatEnchantment, StringComparer.OrdinalIgnoreCase))
                    list.Add(te.LastCombatEnchantment);
            }
        }

        var endCombatCards = ExtractEndCombatCards(lastTick, cardMetaById, tempEnchByCard);
        var topTriggered = ExtractTopTriggeredCards(result.Events, cardMetaById, limit: 5);

        int totalEvents = result.Events.Count;
        var anom = result.Anomalies;
        int eventTruncated = anom?.EventTruncatedCount ?? 0;
        bool hitTiered60k = totalEvents >= CombatSimulator.MaxCombatEvents || eventTruncated > 0;
        bool hitHard90k = totalEvents >= CombatSimulator.HardMaxCombatEvents;
        int auraNonConv = anom?.AuraNonConvergentCount ?? 0;
        var (_, hasCycleOnBoard) = DetectOutOfCombatAuraCycle(run, repo);
        bool hasCyclicAura = auraNonConv > 0 || delta.AuraNonConvergent > 0 || hasCycleOnBoard;

        string winner = !string.IsNullOrWhiteSpace(result.WinnerPlayerId)
            ? result.WinnerPlayerId
            : (result.IsDraw ? "draw" : "unknown");
        string endReason = ResolveEndReason(result, endVitals);

        var rules = run.CustomRules;
        var enabledModLabels = BuildCompactEnabledModLabels(modHost, rules);
        var hextechs = ResolveHextechList(run.ActiveHextechIds);

        return new CombatDiagRecord
        {
            RecordedAtUtc = DateTime.UtcNow.ToString("O"),
            AccountHash = DiagnosticsRedactor.HashIdentifierShort(run.AccountId),
            RunId = run.RunId ?? string.Empty,
            Day = run.Day,
            Hour = run.Hour,
            Hero = run.Hero.ToString(),
            PlayMode = run.PlayMode.ToString(),
            IsPvp = isPvp,
            CombatType = isPvp ? "PVP" : "PVE",
            OpponentName = IncidentSnapshotRedactor.SanitizeInline(oppName, 64),
            OpponentHero = IncidentSnapshotRedactor.SanitizeInline(oppHero, 32),
            CombatSeed = combatSeed,
            PrimaryMode = rules?.CanonicalPrimaryMode.ToString() ?? "Standard",
            ModeNameZh = GameModeCatalog.GetDisplayNameZh(rules),
            IsEndless = rules?.IsEndlessEnabled ?? false,
            MutatorIds = rules?.MutatorIds is { Count: > 0 } m ? new List<string>(m) : new List<string>(),
            ActiveHextechs = hextechs,
            EnabledModLabels = enabledModLabels,
            DurationMs = Math.Max(0, result.DurationMs),
            Winner = winner,
            EndReason = endReason,
            TotalEvents = totalEvents,
            HitTieredTrim60k = hitTiered60k,
            HitHardCap90k = hitHard90k,
            EventTruncatedCount = eventTruncated,
            TotalActionsExecuted = anom?.TotalActionsExecuted ?? 0,
            TotalActionCircuitBroken = anom?.TotalActionCircuitBroken ?? false,
            AuraNonConvergentCount = auraNonConv,
            HasCyclicAura = hasCyclicAura,
            NumericSanitizedCount = anom?.NumericSanitizedCount ?? 0,
            SandstormAntiStallTicks = anom?.SandstormAntiStallTicks ?? 0,
            StatGainBudgetHits = anom?.StatGainBudgetHits ?? 0,
            TickActionBudgetHits = anom?.TickActionBudgetHits ?? 0,
            DispatchDepthHits = anom?.DispatchDepthHits ?? 0,
            IcdQueueDropped = anom?.IcdQueueDropped ?? 0,
            AnomalyCodes = anom?.AnomalyCodes is { Count: > 0 } codes ? new List<string>(codes) : new List<string>(),
            CoreAnomalyDelta = delta,
            StartVitals = startVitals,
            EndVitals = endVitals,
            PlayerTotalDamageDealt = Math.Round(result.Player1TotalDamageDealt, 1),
            OpponentTotalDamageDealt = Math.Round(result.Player2TotalDamageDealt, 1),
            PlayerTotalShieldGained = Math.Round(result.Player1TotalShieldGained, 1),
            OpponentTotalShieldGained = Math.Round(result.Player2TotalShieldGained, 1),
            PreCombatHand = hand,
            PreCombatStash = stash,
            PreCombatSkills = skills,
            EndCombatCards = endCombatCards,
            TopTriggeredCards = topTriggered,
            Source = "live_checkpoint",
        };
    }

    // ── 2. 六大排错金矿模块全量组装 ──────────────────────────────────────────

    public static IncidentSnapshotDto BuildSnapshot(
        RunState? activeRun,
        Session? activeSession,
        GameDataRepository? repo,
        ServerModHost? modHost,
        PvpGhostPool? ghostPool,
        DiagnosticsRingBuffer? errorRing,
        FlightRecorderService? flightRecorder,
        Persistence? persistence,
        long serverStartTimestamp,
        int maxCombats = DefaultRecentCombatsLimit,
        int maxFlightEvents = DefaultFlightEventsLimit,
        string? accountHashScope = null,
        RecentCombatDiagStore? combatStoreOverride = null)
    {
        var effectiveRepo = repo ?? modHost?.ActiveRepository ?? _boundModHost?.ActiveRepository ?? _boundRepo;
        var effectiveModHost = modHost ?? _boundModHost;
        var effectiveRecorder = flightRecorder ?? FlightRecorderService.Current;
        var combatStore = combatStoreOverride ?? effectiveRecorder?.CombatDiagnostics ?? FallbackStore;

        int combatsCap = Math.Clamp(maxCombats, 0, RecentCombatDiagStore.MaxRecentCombats);
        int flightCap = Math.Clamp(maxFlightEvents, 0, 100);

        // Module 3: 最近 1..20 场战斗实战摘要（优先持久化 20 盘滚动库，空时自动降级回退 SQLite 每日复盘表 + 飞行日志）
        var recentCombats = combatStore.GetRecent(combatsCap, accountHashFilter: accountHashScope);
        if (recentCombats.Count == 0 && combatsCap > 0 && activeRun != null)
        {
            recentCombats = BuildFallbackCombatsFromPersistenceAndFlight(
                activeRun, persistence, effectiveRecorder, combatsCap);
        }

        // Module 1: 版本与运行态概览
        var runtime = BuildRuntimeOverview(activeRun, effectiveRepo, effectiveModHost, ghostPool, serverStartTimestamp);

        // Module 2: 完整盘面 + 背包 + 技能实时快照 + 光环诊断
        LiveBoardSnapshotDto? boardSnap = activeRun != null
            ? BuildLiveBoardSnapshot(activeRun, effectiveRepo, recentCombats)
            : null;

        // Module 5: 当前货架/遭遇选项快照
        EncounterShelfSnapshotDto? shelfSnap = activeRun != null
            ? BuildEncounterAndShelfSnapshot(activeRun, effectiveRepo)
            : null;

        // Module 4: 最近服务端 FlightRecorder 关键事件与错误（去重脱敏，最近 40 条）
        string? targetRunId = activeRun?.RunId ?? (string.IsNullOrWhiteSpace(accountHashScope) ? effectiveRecorder?.LastActiveRunId : null);
        var flightEvents = BuildDedupedFlightEvents(
            effectiveRecorder,
            errorRing,
            activeSession,
            targetRunId,
            includeGlobalErrors: string.IsNullOrWhiteSpace(accountHashScope),
            limit: flightCap);

        // Module 6: 预检当前快照文本态的脱敏校验状态
        var provisional = new IncidentSnapshotDto
        {
            Ok = true,
            SchemaVersion = "incident-snapshot-v2",
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            Runtime = runtime,
            ActiveRun = boardSnap,
            EncounterAndShelf = shelfSnap,
            RecentCombats = recentCombats,
            FlightEvents = flightEvents,
            Redaction = new RedactionAuditDto { Verified = true, ScrubbedViolations = 0 },
        };

        string rawJson = JsonSerializer.Serialize(provisional, SnapshotJsonOpts);
        var (_, verify) = IncidentSnapshotRedactor.SanitizeAndVerify(rawJson);

        return new IncidentSnapshotDto
        {
            Ok = true,
            SchemaVersion = provisional.SchemaVersion,
            GeneratedAtUtc = provisional.GeneratedAtUtc,
            Runtime = provisional.Runtime,
            ActiveRun = provisional.ActiveRun,
            EncounterAndShelf = provisional.EncounterAndShelf,
            RecentCombats = provisional.RecentCombats,
            FlightEvents = provisional.FlightEvents,
            Redaction = new RedactionAuditDto
            {
                Verified = verify.Passed,
                ScrubbedViolations = verify.ScrubbedViolationCount,
                Categories = verify.DetectedCategories.ToList(),
            },
        };
    }

    /// <summary>序列化为经过脱敏自校验的安全 JSON 字符串。</summary>
    public static string RenderSafeJson(IncidentSnapshotDto snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string raw = JsonSerializer.Serialize(snapshot, SnapshotJsonOpts);
        var (clean, _) = IncidentSnapshotRedactor.SanitizeAndVerify(raw);
        return clean;
    }

    /// <summary>
    /// 渲染紧凑高密度的结构化纯文本实战诊断报告（适配 PC/Hub/Android 诊断包与云端一键上报），
    /// 自动执行脱敏自校验并严格控制 UTF-8 体积上限（默认 &lt;= 192 KB，上限 256 KB）。
    /// </summary>
    public static string RenderCompactText(IncidentSnapshotDto snapshot, int maxUtf8Bytes = DefaultTextMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        int budget = Math.Clamp(maxUtf8Bytes, 4096, HardMaxTextBytes);

        var sb = new StringBuilder(16384);
        var rt = snapshot.Runtime;

        sb.AppendLine("====== [大盗扎实战黑匣子快照 incident-snapshot-v2] ======");
        sb.AppendLine($"GeneratedAtUtc: {snapshot.GeneratedAtUtc} | ServerVer: v{rt.ServerVersion} | Uptime: {rt.UptimeSeconds}s | Sessions: {rt.ActiveSessions}");
        sb.AppendLine($"GameData.db: hash={(string.IsNullOrEmpty(rt.GameData.Hash) ? "<unknown>" : rt.GameData.Hash)} | file={rt.GameData.SourceName} | cards={rt.GameData.TotalCards} (items={rt.GameData.Items}, skills={rt.GameData.Skills}, enc={rt.GameData.Encounters}, mon={rt.GameData.Monsters}) | zh={rt.GameData.OfficialZhEntries}+{rt.GameData.OverlayZhEntries}");

        // 1. 模式 / Mod / 海克斯
        if (rt.ActiveMode != null)
        {
            var m = rt.ActiveMode;
            sb.Append($"Mode: {m.ModeNameZh} ({m.PrimaryMode}) | PlayMode={m.PlayMode} | Endless={m.IsEndless} | Preset={m.Preset} | MaxEnchSlots={m.MaxEnchantmentSlots}");
            if (!string.IsNullOrWhiteSpace(m.CustomModeId)) sb.Append($" | CustomMode={m.CustomModeId}");
            if (!string.IsNullOrWhiteSpace(m.AllMiniSizePolicy)) sb.Append($" | AllMini={m.AllMiniSizePolicy}");
            sb.AppendLine();
            if (m.Mutators.Count > 0)
            {
                sb.AppendLine("Mutators: " + string.Join(", ", m.Mutators.Select(x => $"{x.NameZh}({x.Id})")));
            }
        }

        if (rt.EnabledMods.Count == 0)
        {
            sb.AppendLine("EnabledMods: (无)");
        }
        else
        {
            sb.AppendLine($"EnabledMods ({rt.EnabledMods.Count}): " + string.Join("; ", rt.EnabledMods.Select(m =>
                $"{m.Id}@{m.Version}[{(m.IsVisualOnly ? "纯视觉" : "玩法")} cards={m.CustomCards} patch={m.CardPatches} mech={m.CustomMechanics} port={m.HeroPortraits}]")));
        }

        if (rt.ActiveHextechs.Count > 0)
        {
            sb.AppendLine($"ActiveHextechs ({rt.ActiveHextechs.Count}): " + string.Join(", ", rt.ActiveHextechs.Select(h => $"{h.NameZh}[{h.Tier}|{h.Id}]")));
        }
        else if (snapshot.ActiveRun != null)
        {
            sb.AppendLine("ActiveHextechs: (无)");
        }

        // 2. 当前活局盘面 / 背包 / 技能 + 光环异常状态
        sb.AppendLine();
        if (snapshot.ActiveRun == null)
        {
            sb.AppendLine("--- [实时盘面] 当前无活跃对局（仍在下方保留最近战斗实战日志与飞行记录） ---");
        }
        else
        {
            var run = snapshot.ActiveRun;
            sb.AppendLine($"--- [实时盘面] Run={run.RunId} | D{run.Day} H{run.Hour} | State={run.State}(v{run.StateVersion}) | Hero={run.Hero} | W{run.Victories}/L{run.Defeats} ---");
            sb.AppendLine($"Player: Lv{run.Level}(XP={run.Experience}) HP={run.Health}/{run.HealthMax} Gold={run.Gold} Inc={run.Income} Prestige={run.Prestige} | Slots={run.UnlockedSlotCount}/10(mask=0x{run.UnlockedSlotsMask:X3}) | Seed={run.MasterSeed}{(string.IsNullOrEmpty(run.SeedText) ? "" : $"({run.SeedText})")} | MaxEnchSlots={run.MaxEnchantmentSlots}");

            var ca = run.AuraState.CoreAnomalies;
            sb.AppendLine($"AuraState: OocSources={run.AuraState.OutOfCombatAuraSources} | CyclicAura={run.AuraState.HasActiveCyclicAura}{(run.AuraState.CyclicAuraCardNames.Count > 0 ? $"({string.Join("->", run.AuraState.CyclicAuraCardNames)})" : "")} | RecentCombatAuraNonConv={run.AuraState.AnyRecentCombatAuraNonConvergent}");
            sb.AppendLine($"CoreAnomalies: AuraNonConv={ca.AuraNonConvergent} AuraNaN={ca.AuraNaNDetected} IllegalTag={ca.IllegalTagBlocked} NumSanitized={ca.NumericSanitized} BudgetHit={ca.CombatBudgetHit} EvTrunc={ca.CombatEventTruncated} CircuitBreak={ca.CombatActionCircuitBroken} SandstormAntiStall={ca.SandstormAntiStallTriggered}");

            AppendCardSection(sb, $"Hand ({run.Hand.Count})", run.Hand);
            AppendCardSection(sb, $"Stash ({run.Stash.Count})", run.Stash);
            AppendCardSection(sb, $"Skills ({run.Skills.Count})", run.Skills);
            if (run.OtherCards.Count > 0)
                AppendCardSection(sb, $"Other ({run.OtherCards.Count})", run.OtherCards);
        }

        // 3. 当前货架 / 遭遇选项快照
        if (snapshot.EncounterAndShelf != null)
        {
            var sh = snapshot.EncounterAndShelf;
            sb.AppendLine();
            sb.AppendLine($"--- [当前货架/遭遇] D{sh.Day} H{sh.Hour} State={sh.State} | Enc={FormatNamePair(sh.CurrentEncounterNameZh, sh.CurrentEncounterNameEn)} ({sh.CurrentEncounterId ?? "-"}, tier={sh.CurrentEncounterTier ?? "-"}) ---");
            sb.Append($"Rules: CanExit={sh.CanExit} Multi={sh.CanSelectMultiple} Free={sh.SelectionIsFree} RerollCost={sh.RerollCost} RerollsLeft={sh.RerollsRemaining} Sel={sh.SelectionsMade}/{(sh.MaxSelections?.ToString(CultureInfo.InvariantCulture) ?? "∞")} Suspended={sh.SuspendedStatesCount}");
            if (!string.IsNullOrWhiteSpace(sh.ActiveReplacementSetId)) sb.Append($" ReplSet={sh.ActiveReplacementSetId}");
            if (!string.IsNullOrWhiteSpace(sh.ActiveExpeditionId)) sb.Append($" Exp={sh.ActiveExpeditionId}");
            if (!string.IsNullOrWhiteSpace(sh.CurrentBoardId)) sb.Append($" Board={sh.CurrentBoardId}");
            if (sh.MonsterLootPagesCount > 0) sb.Append($" LootPage={sh.MonsterLootPageIndex + 1}/{sh.MonsterLootPagesCount}");
            sb.AppendLine();

            if (sh.IsInHextechSelection && sh.HextechOffers.Count > 0)
            {
                sb.AppendLine("HextechOffers: " + string.Join(" | ", sh.HextechOffers.Select(h => $"{h.NameZh}[{h.Tier}|{h.Id}]")));
            }
            if (!string.IsNullOrWhiteSpace(sh.PendingPvpSummary))
            {
                sb.AppendLine($"PendingPvpOpponent: {sh.PendingPvpSummary}");
            }
            if (sh.Options.Count == 0)
            {
                sb.AppendLine("Options: (空)");
            }
            else
            {
                foreach (var opt in sh.Options)
                {
                    if (opt.Dangling)
                    {
                        sb.AppendLine($"  [{opt.Index}] <DANGLING> inst={opt.InstanceId}");
                        continue;
                    }
                    string tiny = opt.IsTiny ? "+Tiny" : "";
                    string ench = FormatEnchantments(opt.Enchantment, opt.ExtraEnchantments, null);
                    string price = opt.IsFreeCandidate ? "FREE" : (opt.BuyPrice.HasValue ? $"{opt.BuyPrice}g" : "-");
                    string tags = opt.Tags.Count > 0 ? $" tags=[{string.Join(",", opt.Tags)}]" : "";
                    sb.AppendLine($"  [{opt.Index}] {FormatNamePair(opt.NameZh, opt.NameEn)} | {opt.Type} {opt.Tier} {opt.Size}{tiny} | price={price}{ench} | tpl={ShortId(opt.TemplateId, opt.CustomCardId)}{tags}");
                }
            }
        }

        // 4. 最近 1..20 场战斗实战日志（最新在前）
        sb.AppendLine();
        sb.AppendLine($"--- [最近战斗实战日志 ({snapshot.RecentCombats.Count}/{RecentCombatDiagStore.MaxRecentCombats} 盘 · 最新在前)] ---");
        if (snapshot.RecentCombats.Count == 0)
        {
            sb.AppendLine("(尚无已记录的战斗实战日志)");
        }
        else
        {
            for (int i = 0; i < snapshot.RecentCombats.Count; i++)
            {
                var c = snapshot.RecentCombats[i];
                bool detailed = i < 5; // 最新 5 盘输出最详尽战前+战终全卡，其余 6..20 盘紧凑但保留全部关键排错要素防爆体积
                AppendCombatRecord(sb, i + 1, c, detailed);
            }
        }

        // 5. 最近服务端 FlightRecorder 关键事件与错误（去重脱敏，最近 40 条）
        sb.AppendLine();
        sb.AppendLine($"--- [服务端 FlightRecorder 关键事件与错误 ({snapshot.FlightEvents.Count} 条 · 去重脱敏)] ---");
        if (snapshot.FlightEvents.Count == 0)
        {
            sb.AppendLine("(无关键事件或异常)");
        }
        else
        {
            foreach (var ev in snapshot.FlightEvents)
            {
                string ts = ShortUtcTime(ev.TimestampUtc);
                string rep = ev.RepeatCount > 1 ? $" (x{ev.RepeatCount})" : "";
                sb.AppendLine($"  [{ts}] [{ev.Source}:{ev.Code}]{rep} {ev.Summary}");
            }
        }

        // 6. 脱敏自校验落款
        var (cleanBody, verify) = IncidentSnapshotRedactor.SanitizeAndVerify(sb.ToString());
        string footer = $"--- [RedactionSelfCheck] Verified={verify.Passed} | Scrubbed={verify.ScrubbedViolationCount} | Policy=NoToken/NoBearer/NoPwdHash/NoEmail/NoPrivateIP ---\n";
        string full = cleanBody + footer;
        return TruncateUtf8ToBudget(full, budget);
    }

    // ── 内部模块构建辅助 ──────────────────────────────────────────────────────

    private static RuntimeOverviewDto BuildRuntimeOverview(
        RunState? activeRun,
        GameDataRepository? repo,
        ServerModHost? modHost,
        PvpGhostPool? ghostPool,
        long serverStartTimestamp)
    {
        string dbHash = !string.IsNullOrWhiteSpace(ghostPool?.CurrentGameDataHash)
            ? ghostPool!.CurrentGameDataHash
            : PvpGhostPool.ActiveGameDataHash;
        string rawSource = repo?.SourceDataPath ?? repo?.SourceZipPath ?? string.Empty;
        string sourceFile = string.IsNullOrWhiteSpace(rawSource) ? "" : Path.GetFileName(rawSource);

        var gameData = new GameDataDigestDto
        {
            Hash = dbHash ?? string.Empty,
            SourceName = IncidentSnapshotRedactor.SanitizeInline(sourceFile, 64),
            TotalCards = repo?.CardsById.Count ?? 0,
            Items = repo?.AllItems.Count ?? 0,
            Skills = repo?.AllSkills.Count ?? 0,
            Encounters = repo?.AllEncounters.Count ?? 0,
            Monsters = repo?.MonstersById.Count ?? 0,
            OfficialZhEntries = repo?.OfficialBaseLocalizationEntryCount ?? 0,
            OverlayZhEntries = repo?.OverlayLocalizationEntryCount ?? 0,
        };

        var enabledMods = new List<EnabledModDiagEntry>();
        if (modHost != null)
        {
            try
            {
                foreach (var m in modHost.GetAllModStatuses())
                {
                    if (!m.Enabled && !m.Loaded) continue;
                    string shortHash = string.IsNullOrEmpty(m.PackageHash)
                        ? ""
                        : (m.PackageHash.Length > 12 ? m.PackageHash[..12] : m.PackageHash);
                    enabledMods.Add(new EnabledModDiagEntry(
                        Id: m.Id,
                        Name: IncidentSnapshotRedactor.SanitizeInline(m.Name, 48),
                        Version: m.Version ?? "",
                        IsVisualOnly: m.IsVisualOnly,
                        CustomCards: m.CustomCardCount,
                        CardPatches: m.CardPatchCount,
                        CustomMechanics: m.CustomMechanicCount,
                        HeroPortraits: m.HeroPortraitCount,
                        ShortHash: shortHash));
                }
            }
            catch { }
        }

        ActiveModeDigestDto? activeMode = null;
        List<HextechDiagEntry> activeHextechs = new();
        if (activeRun != null)
        {
            var rules = activeRun.CustomRules;
            IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null;
            if (modHost != null && rules?.MutatorIds is { Count: > 0 })
            {
                try
                {
                    var avail = modHost.GetAllAvailableMutators(BazaarCore.Mods.RunContentSelection.FromRules(rules));
                    if (avail.Count > 0)
                        extraMutators = avail.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
                }
                catch { }
            }

            var mutators = new List<MutatorDiagEntry>();
            if (rules?.MutatorIds is { Count: > 0 })
            {
                foreach (string mid in rules.MutatorIds)
                {
                    if (string.IsNullOrWhiteSpace(mid)) continue;
                    var meta = MutatorCatalog.TryGet(mid, extraMutators) ?? MutatorCatalog.TryGet(mid, null);
                    mutators.Add(new MutatorDiagEntry(mid, meta?.NameZh ?? mid));
                }
            }

            var primaryMode = rules?.CanonicalPrimaryMode ?? ESpecialModeId.Standard;
            activeMode = new ActiveModeDigestDto
            {
                PlayMode = activeRun.PlayMode.ToString(),
                PrimaryMode = primaryMode.ToString(),
                ModeNameZh = GameModeCatalog.GetDisplayNameZh(rules),
                IsEndless = rules?.IsEndlessEnabled ?? false,
                Preset = (rules?.PresetId ?? EGameModePreset.PureOfficial).ToString(),
                CustomModeId = string.IsNullOrWhiteSpace(rules?.CustomModeId) ? null : rules!.CustomModeId,
                MaxEnchantmentSlots = activeRun.GetMaxEnchantmentSlots(),
                AllMiniSizePolicy = primaryMode == ESpecialModeId.AllMini ? rules?.AllMiniSizePolicy.ToString() : null,
                Mutators = mutators,
                SelectedModIds = rules?.SelectedModIds is { Count: > 0 } s ? new List<string>(s) : new List<string>(),
            };
            activeHextechs = ResolveHextechList(activeRun.ActiveHextechIds);
        }

        return new RuntimeOverviewDto
        {
            ServerVersion = WorkshopEndpoints.ResolveServerVersion(),
            UptimeSeconds = serverStartTimestamp > 0
                ? BazaarServerRuntimeDiagnostics.ComputeProcessUptimeSeconds(serverStartTimestamp)
                : 0,
            GameData = gameData,
            ActiveMode = activeMode,
            EnabledMods = enabledMods,
            ActiveHextechs = activeHextechs,
            ActiveSessions = SessionRegistry.ActiveCount,
        };
    }

    private static LiveBoardSnapshotDto BuildLiveBoardSnapshot(
        RunState run,
        GameDataRepository? repo,
        IReadOnlyList<CombatDiagRecord> recentCombats)
    {
        var (hand, stash, skills, other) = CaptureOwnedCardGroups(run, repo);
        var (cycleCardNames, hasOocCycle) = DetectOutOfCombatAuraCycle(run, repo);
        // BUG-YEWW：AnyRecentCombatAuraNonConvergent 必须严格仅由真实战斗光环不收敛次数 > 0 决定，
        // 严禁将 c.HasCyclicAura 混入导致 AuraNonConvergent==0 时误报 RecentCombatAuraNonConv=True。
        bool recentCombatNonConv = recentCombats.Any(c =>
            string.Equals(c.RunId, run.RunId, StringComparison.OrdinalIgnoreCase) &&
            c.AuraNonConvergentCount > 0);
        bool recentCombatCyclic = recentCombats.Any(c =>
            string.Equals(c.RunId, run.RunId, StringComparison.OrdinalIgnoreCase) &&
            c.HasCyclicAura);

        int unlockedCount = 0;
        for (int bit = 0; bit < 10; bit++)
        {
            if ((run.UnlockedSlots & (1 << bit)) != 0)
                unlockedCount++;
        }

        return new LiveBoardSnapshotDto
        {
            RunId = run.RunId ?? string.Empty,
            Day = run.Day,
            Hour = run.Hour,
            State = run.State.ToString(),
            StateVersion = run.StateVersion,
            Hero = run.Hero.ToString(),
            Victories = run.Victories,
            Defeats = run.Defeats,
            Level = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1),
            Experience = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Experience, 0),
            Gold = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0),
            Income = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, 0),
            Prestige = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 0),
            Health = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, 0),
            HealthMax = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0),
            UnlockedSlotsMask = run.UnlockedSlots,
            UnlockedSlotCount = unlockedCount,
            MasterSeed = run.MasterSeed,
            SeedText = run.SeedText,
            MaxEnchantmentSlots = run.GetMaxEnchantmentSlots(),
            Hand = hand,
            Stash = stash,
            Skills = skills,
            OtherCards = other,
            AuraState = new AuraDiagSummary
            {
                CoreAnomalies = CoreAnomalyCounters.Snapshot(),
                OutOfCombatAuraSources = run.LastOutOfCombatAuraTargets.Count,
                HasActiveCyclicAura = hasOocCycle || recentCombatCyclic || recentCombatNonConv,
                CyclicAuraCardNames = cycleCardNames,
                AnyRecentCombatAuraNonConvergent = recentCombatNonConv,
            },
        };
    }

    private static EncounterShelfSnapshotDto BuildEncounterAndShelfSnapshot(RunState run, GameDataRepository? repo)
    {
        string? encId = run.CurrentEncounterId;
        CardTemplate? encTpl = !string.IsNullOrWhiteSpace(encId) ? repo?.GetCard(encId) : null;
        string? encZh = encTpl != null ? GhostBoardValidator.ResolveCardNameZh(encTpl, repo) : null;
        string? encEn = encTpl != null
            ? (!string.IsNullOrWhiteSpace(encTpl.DisplayTitle) ? encTpl.DisplayTitle : encTpl.InternalName)
            : null;
        string? encTier = encTpl?.StartingTier;

        // 若活跃遭遇卡在 run.Cards 里有具体品阶，优先取实例品阶
        if (!string.IsNullOrWhiteSpace(run.ActiveEncounterCardInstanceId)
            && run.Cards.TryGetValue(run.ActiveEncounterCardInstanceId, out var activeEncCard))
        {
            encTier = activeEncCard.Tier.ToString();
            if (encTpl == null && activeEncCard.CoreCard?.Template != null)
            {
                encTpl = activeEncCard.CoreCard.Template;
                encZh = GhostBoardValidator.ResolveCardNameZh(encTpl, repo);
                encEn = !string.IsNullOrWhiteSpace(encTpl.DisplayTitle) ? encTpl.DisplayTitle : encTpl.InternalName;
            }
        }

        string? pendingPvpSummary = null;
        if (run.PendingPvpGhost != null)
        {
            var g = run.PendingPvpGhost;
            string safeGhostName = IncidentSnapshotRedactor.SanitizeInline(g.DisplayName ?? g.Hero, 40);
            pendingPvpSummary = $"{safeGhostName} (Hero={g.Hero}, D{g.Day}, items={g.Items?.Count ?? 0}, skills={g.Skills?.Count ?? 0})";
        }

        var options = new List<ShelfOptionDiagEntry>(run.SelectionSet.Count);
        for (int i = 0; i < run.SelectionSet.Count; i++)
        {
            string selId = run.SelectionSet[i];
            if (!run.Cards.TryGetValue(selId, out var entry))
            {
                options.Add(new ShelfOptionDiagEntry
                {
                    Index = i,
                    InstanceId = selId,
                    Dangling = true,
                });
                continue;
            }

            var tpl = ResolveTemplate(entry, repo);
            string nameZh = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : "";
            string nameEn = tpl != null ? (!string.IsNullOrWhiteSpace(tpl.DisplayTitle) ? tpl.DisplayTitle : tpl.InternalName) : "";
            var core = entry.CoreCard;
            var extraEnchs = core?.ExtraEnchantments is { Count: > 0 } ex
                ? new List<string>(ex)
                : new List<string>();
            var visibleTags = ExtractOfficialVisibleTags(entry, core);

            options.Add(new ShelfOptionDiagEntry
            {
                Index = i,
                InstanceId = entry.InstanceId,
                Dangling = false,
                TemplateId = entry.TemplateId.ToString("D"),
                CustomCardId = entry.CustomCardId,
                Type = entry.Type.ToString(),
                NameZh = IncidentSnapshotRedactor.SanitizeInline(nameZh, 48),
                NameEn = IncidentSnapshotRedactor.SanitizeInline(nameEn, 48),
                Tier = entry.Tier.ToString(),
                Size = (core?.EffectiveSize.ToString() ?? entry.Size.ToString()),
                IsTiny = core?.IsTiny ?? (entry.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0) > 0),
                Enchantment = core?.Enchantment ?? entry.Enchantment?.ToString(),
                ExtraEnchantments = extraEnchs,
                BuyPrice = entry.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int bp) ? bp : null,
                IsFreeCandidate = entry.IsFreeCandidate,
                Tags = visibleTags,
            });
        }

        return new EncounterShelfSnapshotDto
        {
            Day = run.Day,
            Hour = run.Hour,
            State = run.State.ToString(),
            CurrentEncounterId = encId,
            CurrentEncounterNameZh = IncidentSnapshotRedactor.SanitizeInline(encZh, 48),
            CurrentEncounterNameEn = IncidentSnapshotRedactor.SanitizeInline(encEn, 48),
            CurrentEncounterTier = encTier,
            ParentEncounterTemplateId = run.ParentEncounterTemplateId,
            ActiveReplacementSetId = run.ActiveReplacementSetId,
            ActiveExpeditionId = run.ActiveExpeditionId,
            CurrentBoardId = run.CurrentBoardId,
            CanExit = run.SelectionRules?.CanExit ?? false,
            CanSelectMultiple = run.SelectionRules?.CanSelectMultiple ?? false,
            SelectionIsFree = run.SelectionRules?.SelectionIsFree ?? false,
            RerollCost = run.RerollCost,
            RerollsRemaining = run.RerollsRemaining,
            SelectionsMade = run.SelectionsMadeInCurrentContext,
            MaxSelections = run.CurrentMaxSelections,
            SuspendedStatesCount = run.SuspendedStates.Count,
            MonsterLootPagesCount = run.MonsterLootPages.Count,
            MonsterLootPageIndex = run.MonsterLootPageIndex,
            IsInHextechSelection = run.IsInHextechSelection,
            HextechOffers = ResolveHextechList(run.HextechOfferIds),
            PendingPvpSummary = pendingPvpSummary,
            Options = options,
        };
    }

    private static (
        List<CardDiagSnapshot> Hand,
        List<CardDiagSnapshot> Stash,
        List<CardDiagSnapshot> Skills,
        List<CardDiagSnapshot> Other) CaptureOwnedCardGroups(RunState run, GameDataRepository? repo)
    {
        var hand = new List<CardDiagSnapshot>();
        var stash = new List<CardDiagSnapshot>();
        var skills = new List<CardDiagSnapshot>();
        var other = new List<CardDiagSnapshot>();

        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player)
                continue;
            var snap = CaptureCardEntry(entry, repo, side: "P");
            if (entry.Type == ECardType.Skill)
            {
                skills.Add(snap);
            }
            else if (entry.Section == EInventorySection.Stash)
            {
                stash.Add(snap);
            }
            else if (entry.Section == EInventorySection.Hand || entry.Type == ECardType.Item)
            {
                hand.Add(snap);
            }
            else
            {
                other.Add(snap);
            }
        }

        static int CompareCards(CardDiagSnapshot a, CardDiagSnapshot b)
        {
            int c = a.SlotIndex.CompareTo(b.SlotIndex);
            return c != 0 ? c : string.CompareOrdinal(a.InstanceId, b.InstanceId);
        }

        hand.Sort(CompareCards);
        stash.Sort(CompareCards);
        skills.Sort(CompareCards);
        other.Sort(CompareCards);
        return (hand, stash, skills, other);
    }

    private static CardDiagSnapshot CaptureCardEntry(RunState.CardEntry entry, GameDataRepository? repo, string side)
    {
        var core = entry.CoreCard;
        var tpl = ResolveTemplate(entry, repo);
        string nameZh = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : "";
        string nameEn = tpl != null
            ? (!string.IsNullOrWhiteSpace(tpl.DisplayTitle) ? tpl.DisplayTitle : tpl.InternalName)
            : "";

        int slotIndex = entry.Socket.HasValue
            ? (int)entry.Socket.Value
            : (core != null ? core.StartSlot : -1);

        bool isTiny = core?.IsTiny ?? (entry.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0) > 0);
        string size = core != null ? core.EffectiveSize.ToString() : entry.Size.ToString();
        string primaryEnch = core?.Enchantment ?? entry.Enchantment?.ToString() ?? string.Empty;

        var extraEnchs = new List<string>();
        if (core?.ExtraEnchantments is { Count: > 0 })
        {
            foreach (string e in core.ExtraEnchantments)
            {
                if (!string.IsNullOrWhiteSpace(e) && !extraEnchs.Contains(e, StringComparer.OrdinalIgnoreCase))
                    extraEnchs.Add(e);
            }
        }

        var tempEnchs = new List<string>();
        if (core != null)
        {
            if (!string.IsNullOrWhiteSpace(core.DayEnchantment)) tempEnchs.Add("Day:" + core.DayEnchantment);
            if (!string.IsNullOrWhiteSpace(core.HourEnchantment)) tempEnchs.Add("Hour:" + core.HourEnchantment);
            foreach (string e in core.DayExtraEnchantments)
                if (!string.IsNullOrWhiteSpace(e)) tempEnchs.Add("Day+:" + e);
            foreach (string e in core.HourExtraEnchantments)
                if (!string.IsNullOrWhiteSpace(e)) tempEnchs.Add("Hour+:" + e);
        }

        var (baseTags, extraTags, auraTags, hasIllegalTag) = ExtractCategorizedTags(entry, core, tpl);

        return new CardDiagSnapshot
        {
            InstanceId = entry.InstanceId ?? string.Empty,
            Side = side,
            Section = entry.Section?.ToString() ?? (entry.Type == ECardType.Skill ? "Skills" : ""),
            SlotIndex = slotIndex,
            Size = size,
            IsTiny = isTiny,
            Tier = (core?.Tier.ToString() ?? entry.Tier.ToString()),
            NameZh = IncidentSnapshotRedactor.SanitizeInline(nameZh, 48),
            NameEn = IncidentSnapshotRedactor.SanitizeInline(nameEn, 48),
            TemplateId = entry.TemplateId != Guid.Empty ? entry.TemplateId.ToString("D") : (tpl?.Id ?? ""),
            CustomCardId = entry.CustomCardId,
            Enchantment = string.IsNullOrWhiteSpace(primaryEnch) ? null : primaryEnch,
            ExtraEnchantments = extraEnchs,
            TempEnchantments = tempEnchs,
            Damage = ReadCardStatInt(entry, core, ECardAttributeType.DamageAmount, "DamageAmount"),
            Shield = ReadCardStatInt(entry, core, ECardAttributeType.ShieldApplyAmount, "ShieldApplyAmount"),
            Burn = ReadCardStatInt(entry, core, ECardAttributeType.BurnApplyAmount, "BurnApplyAmount"),
            Poison = ReadCardStatInt(entry, core, ECardAttributeType.PoisonApplyAmount, "PoisonApplyAmount"),
            Heal = ReadCardStatInt(entry, core, ECardAttributeType.HealAmount, "HealAmount"),
            Regen = ReadCardStatInt(entry, core, ECardAttributeType.RegenApplyAmount, "RegenApplyAmount"),
            Value = ReadCardValueInt(entry, core),
            CooldownMs = ReadCardStatInt(entry, core, ECardAttributeType.CooldownMax, "CooldownMax"),
            Multicast = ReadCardStatInt(entry, core, ECardAttributeType.Multicast, "Multicast"),
            CritChance = ReadCardStatInt(entry, core, ECardAttributeType.CritChance, "CritChance"),
            AmmoMax = ReadCardStatInt(entry, core, ECardAttributeType.AmmoMax, "AmmoMax"),
            IsDestroyed = core?.IsDestroyed ?? false,
            IsFlying = core?.IsFlying ?? false,
            BaseTags = baseTags,
            ExtraTags = extraTags,
            AuraTags = auraTags,
            HasIllegalTagInRawBag = hasIllegalTag,
        };
    }

    private static (List<string> BaseTags, List<string> ExtraTags, List<string> AuraTags, bool HasIllegal) ExtractCategorizedTags(
        RunState.CardEntry entry,
        CardInstance? core,
        CardTemplate? tpl)
    {
        var baseSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extraSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var auraSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasIllegal = false;

        IEnumerable<string>? rawBase = core != null ? (core.BaseTagsOverride ?? core.Template.Tags) : tpl?.Tags;
        if (rawBase != null)
        {
            foreach (string t in rawBase)
            {
                if (CardTagContract.IsOfficialVisibleCardTag(t))
                    baseSet.Add(t);
            }
        }

        if (core != null)
        {
            void ScanBag(HashSet<string> bag, HashSet<string> target)
            {
                foreach (string t in bag)
                {
                    if (CardTagContract.IsOfficialVisibleCardTag(t))
                    {
                        if (!baseSet.Contains(t))
                            target.Add(t);
                    }
                    else if (CardTagContract.IsAttributeBackedStatePseudoTag(t))
                    {
                        hasIllegal = true;
                    }
                }
            }

            ScanBag(core.ExtraTags, extraSet);
            ScanBag(core.DayTags, extraSet);
            ScanBag(core.HourTags, extraSet);
            ScanBag(core.CombatTags, extraSet);
            ScanBag(core.AuraTags, auraSet);

            // 附魔与任务带来的可见标签并入 base/extra 视图（保证不漏）
            foreach (string t in core.GetOfficialVisibleTags())
            {
                if (!baseSet.Contains(t) && !auraSet.Contains(t))
                    extraSet.Add(t);
            }
        }
        else
        {
            foreach (var tagEnum in entry.Tags)
            {
                string name = tagEnum.ToString();
                if (CardTagContract.IsOfficialVisibleCardTag(name) && !baseSet.Contains(name))
                    extraSet.Add(name);
            }
        }

        return (
            baseSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            extraSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            auraSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            hasIllegal);
    }

    private static List<string> ExtractOfficialVisibleTags(RunState.CardEntry entry, CardInstance? core)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (core != null)
        {
            foreach (string t in core.GetOfficialVisibleTags())
                set.Add(t);
        }
        else
        {
            foreach (var t in entry.Tags)
            {
                string name = t.ToString();
                if (CardTagContract.IsOfficialVisibleCardTag(name))
                    set.Add(name);
            }
        }
        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int? ReadCardStatInt(RunState.CardEntry entry, CardInstance? core, ECardAttributeType attrEnum, string attrKey)
    {
        if (core != null)
        {
            double val = core.GetAttribute(attrKey);
            if (double.IsFinite(val) && Math.Abs(val) >= 0.5)
                return (int)Math.Round(val);
        }
        if (entry.Attributes.TryGetValue(attrEnum, out int wireVal) && wireVal != 0)
            return wireVal;
        return null;
    }

    private static int? ReadCardValueInt(RunState.CardEntry entry, CardInstance? core)
    {
        if (entry.Attributes.TryGetValue(ECardAttributeType.SellPrice, out int sp) && sp != 0)
            return sp;
        if (core != null)
        {
            double spCore = core.GetAttribute("SellPrice");
            double valCore = core.GetAttribute("Value");
            double combined = (double.IsFinite(spCore) ? spCore : 0.0) + (double.IsFinite(valCore) ? valCore : 0.0);
            if (Math.Abs(combined) >= 0.5)
                return (int)Math.Round(combined);
        }
        return null;
    }

    /// <summary>纯只读 DFS 检测局外光环目标图是否存在卡牌间有向环路（零状态修改、零误增 CoreAnomalyCounters）。</summary>
    private static (List<string> CycleNames, bool HasCycle) DetectOutOfCombatAuraCycle(RunState run, GameDataRepository? repo)
    {
        if (run.LastOutOfCombatAuraTargets.Count == 0)
            return (new List<string>(), false);

        var adj = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (key, targets) in run.LastOutOfCombatAuraTargets)
        {
            int sep = key.IndexOf('|');
            if (sep <= 0) continue;
            string srcId = key[..sep];
            foreach (string rawTarget in targets)
            {
                if (!rawTarget.StartsWith("C:", StringComparison.Ordinal)) continue;
                string dstId = rawTarget[2..];
                // BUG-YEWW：单卡自增益光环（如吸血章鱼 Custom_0 -> CritChance、黄金附魔 SellPrice x2、迷幻蝠鲼自加多重等
                // TTargetCardSelf）在 LastOutOfCombatAuraTargets 中仅表现为 srcId -> srcId 的无害单跳自边，
                // 并非跨卡反馈环；跳过自边可彻底消除数百张原版卡误报 CyclicAura=True(卡->卡)（真实单卡不收敛由 AuraEngine 运行时计数器捕获）。
                if (string.IsNullOrEmpty(dstId) || string.Equals(dstId, srcId, StringComparison.Ordinal)) continue;
                if (!adj.TryGetValue(srcId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    adj[srcId] = set;
                }
                set.Add(dstId);
            }
        }

        if (adj.Count == 0)
            return (new List<string>(), false);

        // 三色 DFS（0=未访，1=栈中，2=完成）
        var color = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new List<string>();
        var cycleIds = new List<string>();

        bool Dfs(string u)
        {
            color[u] = 1;
            stack.Add(u);
            if (adj.TryGetValue(u, out var neighbors))
            {
                foreach (string v in neighbors)
                {
                    int c = color.GetValueOrDefault(v, 0);
                    if (c == 1)
                    {
                        int idx = stack.IndexOf(v);
                        if (idx >= 0)
                        {
                            for (int k = idx; k < stack.Count; k++)
                                cycleIds.Add(stack[k]);
                            cycleIds.Add(v);
                        }
                        return true;
                    }
                    if (c == 0 && Dfs(v))
                        return true;
                }
            }
            stack.RemoveAt(stack.Count - 1);
            color[u] = 2;
            return false;
        }

        foreach (string node in adj.Keys)
        {
            if (color.GetValueOrDefault(node, 0) == 0 && Dfs(node))
            {
                var names = new List<string>(cycleIds.Count);
                foreach (string id in cycleIds)
                {
                    if (run.Cards.TryGetValue(id, out var card))
                    {
                        var tpl = ResolveTemplate(card, repo);
                        string zh = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : id;
                        names.Add(string.IsNullOrWhiteSpace(zh) ? id : zh);
                    }
                    else
                    {
                        names.Add(id);
                    }
                }
                return (names, true);
            }
        }

        return (new List<string>(), false);
    }

    private static List<CardDiagSnapshot> ExtractEndCombatCards(
        CombatTickState? lastTick,
        Dictionary<string, CardDiagSnapshot> preMetaById,
        Dictionary<string, List<string>> tempEnchByCard)
    {
        var list = new List<CardDiagSnapshot>();
        if (lastTick == null || lastTick.Cards.Count == 0)
            return list;

        foreach (var cf in lastTick.Cards)
        {
            if (string.IsNullOrWhiteSpace(cf.InstanceId)) continue;
            bool isKnownPlayer = preMetaById.TryGetValue(cf.InstanceId, out var pre);
            string side = isKnownPlayer ? "P" : (cf.InstanceId.StartsWith("opp_", StringComparison.OrdinalIgnoreCase) ? "E" : "E");

            var liveVisibleTags = new List<string>();
            if (cf.Tags is { Count: > 0 })
            {
                foreach (string t in cf.Tags)
                {
                    if (CardTagContract.IsOfficialVisibleCardTag(t)
                        && !liveVisibleTags.Contains(t, StringComparer.OrdinalIgnoreCase))
                    {
                        liveVisibleTags.Add(t);
                    }
                }
            }

            var auraAddedAtEnd = new List<string>();
            if (pre != null && liveVisibleTags.Count > 0)
            {
                var baseSet = new HashSet<string>(pre.BaseTags, StringComparer.OrdinalIgnoreCase);
                foreach (string t in liveVisibleTags)
                {
                    if (!baseSet.Contains(t))
                        auraAddedAtEnd.Add(t);
                }
            }

            var tempEnchs = tempEnchByCard.TryGetValue(cf.InstanceId, out var teList)
                ? new List<string>(teList)
                : (pre?.TempEnchantments != null ? new List<string>(pre.TempEnchantments) : new List<string>());

            list.Add(new CardDiagSnapshot
            {
                InstanceId = cf.InstanceId,
                Side = side,
                Section = pre?.Section ?? "Hand",
                SlotIndex = pre?.SlotIndex ?? -1,
                Size = pre?.Size ?? "",
                IsTiny = pre?.IsTiny ?? false,
                Tier = pre?.Tier ?? "",
                NameZh = pre?.NameZh ?? cf.InstanceId,
                NameEn = pre?.NameEn ?? "",
                TemplateId = pre?.TemplateId ?? "",
                CustomCardId = pre?.CustomCardId,
                Enchantment = pre?.Enchantment,
                ExtraEnchantments = pre?.ExtraEnchantments != null ? new List<string>(pre.ExtraEnchantments) : new List<string>(),
                TempEnchantments = tempEnchs,
                Damage = cf.DamageAmount != 0 ? cf.DamageAmount : null,
                Shield = cf.ShieldApplyAmount != 0 ? cf.ShieldApplyAmount : null,
                Burn = cf.BurnApplyAmount != 0 ? cf.BurnApplyAmount : null,
                Poison = cf.PoisonApplyAmount != 0 ? cf.PoisonApplyAmount : null,
                Heal = cf.HealAmount != 0 ? cf.HealAmount : null,
                Regen = cf.RegenApplyAmount != 0 ? cf.RegenApplyAmount : null,
                Value = cf.SellPrice != 0 ? cf.SellPrice : null,
                CooldownMs = cf.CooldownMaxMs > 0 ? cf.CooldownMaxMs : null,
                Multicast = cf.Multicast > 1 ? cf.Multicast : null,
                CritChance = cf.CritChance != 0 ? cf.CritChance : null,
                AmmoMax = cf.AmmoMax > 0 ? cf.AmmoMax : null,
                IsDestroyed = cf.IsDestroyed,
                IsFlying = cf.IsFlying,
                BaseTags = pre?.BaseTags != null ? new List<string>(pre.BaseTags) : liveVisibleTags,
                ExtraTags = pre?.ExtraTags != null ? new List<string>(pre.ExtraTags) : new List<string>(),
                AuraTags = auraAddedAtEnd.Count > 0 ? auraAddedAtEnd : (pre?.AuraTags != null ? new List<string>(pre.AuraTags) : new List<string>()),
            });
        }

        list.Sort((a, b) =>
        {
            int sideCmp = string.CompareOrdinal(a.Side == "P" ? "0" : "1", b.Side == "P" ? "0" : "1");
            if (sideCmp != 0) return sideCmp;
            int slotCmp = a.SlotIndex.CompareTo(b.SlotIndex);
            return slotCmp != 0 ? slotCmp : string.CompareOrdinal(a.InstanceId, b.InstanceId);
        });
        return list;
    }

    private static List<CardTriggerRankEntry> ExtractTopTriggeredCards(
        List<CombatEvent> events,
        Dictionary<string, CardDiagSnapshot> cardMetaById,
        int limit = 5)
    {
        if (events == null || events.Count == 0)
            return new List<CardTriggerRankEntry>();

        var acc = new Dictionary<string, (string Side, int Fires, int Events, double Dmg, double Shield)>(StringComparer.Ordinal);
        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            string? srcId = ev.SourceCardInstanceId;
            if (string.IsNullOrWhiteSpace(srcId)) continue;

            if (!acc.TryGetValue(srcId, out var cur))
            {
                string side = cardMetaById.ContainsKey(srcId) || string.Equals(ev.SourcePlayerId, "player", StringComparison.OrdinalIgnoreCase)
                    ? "P"
                    : "E";
                cur = (side, 0, 0, 0.0, 0.0);
            }

            int fires = cur.Fires + (ev.Type == CombatEventType.CardFired ? 1 : 0);
            int evCnt = cur.Events + 1;
            double dmg = cur.Dmg + (ev.Type == CombatEventType.DamageApplied && double.IsFinite(ev.Value) ? ev.Value : 0.0);
            double shd = cur.Shield + (ev.Type == CombatEventType.ShieldApplied && double.IsFinite(ev.Value) ? ev.Value : 0.0);
            acc[srcId] = (cur.Side, fires, evCnt, dmg, shd);
        }

        return acc
            .OrderByDescending(kv => kv.Value.Fires)
            .ThenByDescending(kv => kv.Value.Events)
            .ThenByDescending(kv => kv.Value.Dmg + kv.Value.Shield)
            .Take(Math.Max(1, limit))
            .Select(kv =>
            {
                cardMetaById.TryGetValue(kv.Key, out var meta);
                return new CardTriggerRankEntry(
                    Side: kv.Value.Side,
                    SlotIndex: meta?.SlotIndex ?? -1,
                    InstanceId: kv.Key,
                    NameZh: meta?.NameZh ?? kv.Key,
                    NameEn: meta?.NameEn ?? "",
                    FireCount: kv.Value.Fires,
                    EventCount: kv.Value.Events,
                    TotalDamage: (int)Math.Round(kv.Value.Dmg),
                    TotalShield: (int)Math.Round(kv.Value.Shield));
            })
            .ToList();
    }

    private static List<CombatDiagRecord> BuildFallbackCombatsFromPersistenceAndFlight(
        RunState activeRun,
        Persistence? persistence,
        FlightRecorderService? recorder,
        int limit)
    {
        var result = new List<CombatDiagRecord>();
        if (persistence != null && !string.IsNullOrWhiteSpace(activeRun.RunId))
        {
            try
            {
                var dailyRows = persistence.LoadRunDailyReports(activeRun.RunId);
                for (int i = dailyRows.Count - 1; i >= 0 && result.Count < limit; i--)
                {
                    var row = dailyRows[i];
                    if (string.IsNullOrWhiteSpace(row.SummaryJson)) continue;
                    var dto = JsonSerializer.Deserialize<RunReportDayDto>(row.SummaryJson, RunReportBuilder.ReportJsonOpts);
                    if (dto == null) continue;

                    var preHand = (dto.PlayerBoard?.Items ?? new List<RunReportItemDto>())
                        .Select(it => new CardDiagSnapshot
                        {
                            InstanceId = it.InstanceId,
                            Side = "P",
                            Section = "Hand",
                            SlotIndex = it.Socket,
                            Size = it.Size,
                            IsTiny = it.Attributes != null && it.Attributes.GetValueOrDefault("Tiny", 0) > 0,
                            Tier = it.Tier,
                            NameZh = IncidentSnapshotRedactor.SanitizeInline(it.Name, 48),
                            NameEn = IncidentSnapshotRedactor.SanitizeInline(it.NameEn, 48),
                            TemplateId = it.TemplateId,
                            Enchantment = it.Enchantment,
                            Damage = it.Attributes != null && it.Attributes.TryGetValue("DamageAmount", out int d) && d != 0 ? d : null,
                            Shield = it.Attributes != null && it.Attributes.TryGetValue("ShieldApplyAmount", out int s) && s != 0 ? s : null,
                            Burn = it.Attributes != null && it.Attributes.TryGetValue("BurnApplyAmount", out int b) && b != 0 ? b : null,
                            Poison = it.Attributes != null && it.Attributes.TryGetValue("PoisonApplyAmount", out int p) && p != 0 ? p : null,
                            Heal = it.Attributes != null && it.Attributes.TryGetValue("HealAmount", out int h) && h != 0 ? h : null,
                            Regen = it.Attributes != null && it.Attributes.TryGetValue("RegenApplyAmount", out int r) && r != 0 ? r : null,
                            CooldownMs = it.Attributes != null && it.Attributes.TryGetValue("CooldownMax", out int cd) && cd > 0 ? cd : null,
                            Multicast = it.Attributes != null && it.Attributes.TryGetValue("Multicast", out int mc) && mc > 1 ? mc : null,
                        })
                        .ToList();

                    var top5 = (dto.CardStats ?? new List<RunReportCardStatDto>())
                        .OrderByDescending(c => c.CastCount)
                        .ThenByDescending(c => c.Damage + c.Shield)
                        .Take(5)
                        .Select(c => new CardTriggerRankEntry(
                            Side: string.Equals(c.Side, "player", StringComparison.OrdinalIgnoreCase) ? "P" : "E",
                            SlotIndex: c.StartSlot,
                            InstanceId: c.InstanceId,
                            NameZh: IncidentSnapshotRedactor.SanitizeInline(c.Name, 48),
                            NameEn: "",
                            FireCount: c.CastCount,
                            EventCount: c.CastCount,
                            TotalDamage: (int)Math.Round(c.Damage),
                            TotalShield: (int)Math.Round(c.Shield)))
                        .ToList();

                    result.Add(new CombatDiagRecord
                    {
                        RecordedAtUtc = row.RecordedAtUtc.ToString("O"),
                        AccountHash = DiagnosticsRedactor.HashIdentifierShort(activeRun.AccountId),
                        RunId = activeRun.RunId,
                        Day = (uint)Math.Max(1, dto.Day),
                        Hour = string.Equals(dto.CombatType, "PVP", StringComparison.OrdinalIgnoreCase) ? 6u : 3u,
                        Hero = activeRun.Hero.ToString(),
                        PlayMode = activeRun.PlayMode.ToString(),
                        IsPvp = string.Equals(dto.CombatType, "PVP", StringComparison.OrdinalIgnoreCase),
                        CombatType = dto.CombatType,
                        OpponentName = IncidentSnapshotRedactor.SanitizeInline(dto.OpponentName, 64),
                        OpponentHero = IncidentSnapshotRedactor.SanitizeInline(dto.OpponentHero, 32),
                        PrimaryMode = activeRun.CustomRules?.CanonicalPrimaryMode.ToString() ?? "Standard",
                        ModeNameZh = GameModeCatalog.GetDisplayNameZh(activeRun.CustomRules),
                        IsEndless = activeRun.CustomRules?.IsEndlessEnabled ?? false,
                        DurationMs = dto.DurationMs,
                        Winner = dto.Result == "win" ? "player" : (dto.Result == "lose" ? "opponent" : dto.Result),
                        EndReason = dto.Result,
                        StartVitals = new CombatVitalsSnapshot
                        {
                            TimeMs = 0,
                            PlayerHp = dto.PlayerHpStart,
                            PlayerMaxHp = dto.PlayerHpStart,
                            OpponentHp = dto.OpponentHpStart,
                            OpponentMaxHp = dto.OpponentHpStart,
                        },
                        EndVitals = new CombatVitalsSnapshot
                        {
                            TimeMs = dto.DurationMs,
                            PlayerHp = dto.PlayerHpEnd,
                            PlayerMaxHp = dto.PlayerHpStart,
                            OpponentHp = dto.OpponentHpEnd,
                            OpponentMaxHp = dto.OpponentHpStart,
                        },
                        PlayerTotalDamageDealt = dto.SummaryStats?.PlayerTotalDamage ?? 0,
                        OpponentTotalDamageDealt = dto.SummaryStats?.OpponentTotalDamage ?? 0,
                        PreCombatHand = preHand,
                        TopTriggeredCards = top5,
                        Source = "daily_report_fallback",
                    });
                }
            }
            catch { }
        }

        if (result.Count == 0 && recorder != null && !string.IsNullOrWhiteSpace(activeRun.RunId))
        {
            try
            {
                var tail = recorder.TryReadRunFlightTail(activeRun.RunId, 160);
                for (int i = tail.Count - 1; i >= 0 && result.Count < limit; i--)
                {
                    if (!tail[i].Contains("\"combat_checkpoint\"", StringComparison.Ordinal)) continue;
                    var node = JsonNode.Parse(tail[i]) as JsonObject;
                    if (node == null) continue;
                    int evCnt = node["eventCount"]?.GetValue<int>() ?? 0;
                    int truncCnt = node["anomalies"]?["eventTruncatedCount"]?.GetValue<int>() ?? 0;
                    result.Add(new CombatDiagRecord
                    {
                        RecordedAtUtc = node["tsUtc"]?.GetValue<string>() ?? DateTime.UtcNow.ToString("O"),
                        RunId = activeRun.RunId,
                        Day = (uint)(node["day"]?.GetValue<int>() ?? 1),
                        Hour = (uint)(node["hour"]?.GetValue<int>() ?? 1),
                        Hero = activeRun.Hero.ToString(),
                        IsPvp = node["isPvp"]?.GetValue<bool>() ?? false,
                        CombatType = (node["isPvp"]?.GetValue<bool>() ?? false) ? "PVP" : "PVE",
                        OpponentName = IncidentSnapshotRedactor.SanitizeInline(node["opponent"]?.GetValue<string>() ?? "", 64),
                        CombatSeed = node["combatSeed"]?.GetValue<int>() ?? 0,
                        DurationMs = node["durationMs"]?.GetValue<int>() ?? 0,
                        Winner = node["winner"]?.GetValue<string>() ?? "unknown",
                        EndReason = (node["isDraw"]?.GetValue<bool>() ?? false) ? "draw" : "checkpoint",
                        TotalEvents = evCnt,
                        HitTieredTrim60k = evCnt >= CombatSimulator.MaxCombatEvents || truncCnt > 0,
                        HitHardCap90k = evCnt >= CombatSimulator.HardMaxCombatEvents,
                        EventTruncatedCount = truncCnt,
                        Source = "flight_checkpoint_fallback",
                    });
                }
            }
            catch { }
        }

        return result;
    }

    private static List<FlightEventDiagEntry> BuildDedupedFlightEvents(
        FlightRecorderService? recorder,
        DiagnosticsRingBuffer? errorRing,
        Session? session,
        string? runId,
        bool includeGlobalErrors,
        int limit)
    {
        if (limit <= 0)
            return new List<FlightEventDiagEntry>();

        var raw = new List<FlightEventDiagEntry>(limit * 2);

        // 1. FlightRecorder 异常记录
        if (recorder != null)
        {
            var anomalies = !string.IsNullOrWhiteSpace(runId)
                ? recorder.GetRecentAnomalies(runId)
                : (includeGlobalErrors ? recorder.GetRecentAnomalies(null) : new List<FlightRecorderService.FlightAnomalyEntry>());
            foreach (var a in anomalies)
            {
                raw.Add(new FlightEventDiagEntry(
                    TimestampUtc: a.TimestampUtc,
                    Source: "flight_anomaly",
                    Code: IncidentSnapshotRedactor.SanitizeInline(a.Code, 48),
                    Summary: IncidentSnapshotRedactor.SanitizeInline(a.Message, 220)));
            }

            // 2. FlightRecorder 尾部重要指令/检查点/异常行
            if (!string.IsNullOrWhiteSpace(runId))
            {
                var tailLines = recorder.TryReadRunFlightTail(runId, 100);
                foreach (string line in tailLines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var jo = JsonNode.Parse(line) as JsonObject;
                        if (jo == null) continue;
                        string kind = jo["kind"]?.GetValue<string>() ?? "event";
                        if (kind == "anomaly") continue; // 已从 GetRecentAnomalies 收录，避免重复
                        string ts = jo["tsUtc"]?.GetValue<string>() ?? "";
                        if (kind == "cmd")
                        {
                            string cmd = jo["cmd"]?.GetValue<string>() ?? "cmd";
                            int day = jo["day"]?.GetValue<int>() ?? 0;
                            int hour = jo["hour"]?.GetValue<int>() ?? 0;
                            string st = jo["state"]?.GetValue<string>() ?? "";
                            int evs = jo["events"]?.GetValue<int>() ?? 0;
                            string fix = jo["fixups"] is JsonArray fa && fa.Count > 0
                                ? " fix=[" + string.Join(",", fa.Select(x => x?.GetValue<string>())) + "]"
                                : "";
                            raw.Add(new FlightEventDiagEntry(
                                ts,
                                "flight_cmd",
                                cmd,
                                IncidentSnapshotRedactor.SanitizeInline($"D{day}H{hour} {st} ev={evs}{fix}", 200)));
                        }
                        else if (kind == "combat_checkpoint")
                        {
                            string opp = jo["opponent"]?.GetValue<string>() ?? "";
                            string win = jo["winner"]?.GetValue<string>() ?? "";
                            int dur = jo["durationMs"]?.GetValue<int>() ?? 0;
                            int evCnt = jo["eventCount"]?.GetValue<int>() ?? 0;
                            raw.Add(new FlightEventDiagEntry(
                                ts,
                                "flight_combat",
                                (jo["isPvp"]?.GetValue<bool>() ?? false) ? "PVP" : "PVE",
                                IncidentSnapshotRedactor.SanitizeInline($"opp={opp} win={win} dur={dur}ms ev={evCnt}", 200)));
                        }
                        else if (kind == "run_header")
                        {
                            string hero = jo["hero"]?.GetValue<string>() ?? "";
                            string mode = jo["primaryMode"]?.GetValue<string>() ?? "";
                            raw.Add(new FlightEventDiagEntry(
                                ts,
                                "flight_run",
                                "RUN_HEADER",
                                IncidentSnapshotRedactor.SanitizeInline($"hero={hero} mode={mode} endless={jo["isEndless"]}", 200)));
                        }
                    }
                    catch { }
                }
            }
        }

        // 3. 服务端错误环形缓冲（HTTP >= 400 / 异常 / 命令拒单）
        if (includeGlobalErrors && errorRing != null)
        {
            foreach (var e in errorRing.Snapshot())
            {
                raw.Add(new FlightEventDiagEntry(
                    TimestampUtc: e.TimestampUtc.ToString("O"),
                    Source: "server_" + e.Category,
                    Code: e.StatusCode > 0 ? $"HTTP_{e.StatusCode}" : e.Category,
                    Summary: IncidentSnapshotRedactor.SanitizeInline($"{e.Method} {e.Path} ({e.DurationMs}ms): {e.Summary}", 220)));
            }
        }

        // 4. 当前会话最近命令日志补充（仅当 FlightRecorder 命令较少时补足现场）
        if (session != null && raw.Count < limit)
        {
            var cmds = session.CommandLog.ToList();
            int start = Math.Max(0, cmds.Count - 15);
            for (int i = start; i < cmds.Count; i++)
            {
                raw.Add(new FlightEventDiagEntry(
                    TimestampUtc: session.LastCommandAt.ToString("O"),
                    Source: "session_cmd",
                    Code: "CMD",
                    Summary: IncidentSnapshotRedactor.SanitizeInline(cmds[i], 200)));
            }
        }

        // 去重折叠（按 Source|Code|Summary 合并并保留最新时间戳与重复次数）
        var dedupMap = new Dictionary<string, FlightEventDiagEntry>(StringComparer.Ordinal);
        var orderKeys = new List<string>(raw.Count);
        foreach (var item in raw)
        {
            string key = $"{item.Source}|{item.Code}|{item.Summary}";
            if (dedupMap.TryGetValue(key, out var existing))
            {
                string latestTs = string.CompareOrdinal(item.TimestampUtc, existing.TimestampUtc) >= 0
                    ? item.TimestampUtc
                    : existing.TimestampUtc;
                dedupMap[key] = existing with { TimestampUtc = latestTs, RepeatCount = existing.RepeatCount + 1 };
            }
            else
            {
                dedupMap[key] = item;
                orderKeys.Add(key);
            }
        }

        var merged = orderKeys
            .Select(k => dedupMap[k])
            .OrderBy(e => e.TimestampUtc, StringComparer.Ordinal)
            .ToList();

        if (merged.Count > limit)
            merged.RemoveRange(0, merged.Count - limit);

        return merged;
    }

    // ── 文本格式化辅助 ────────────────────────────────────────────────────────

    private static void AppendCardSection(StringBuilder sb, string title, List<CardDiagSnapshot> cards)
    {
        sb.AppendLine($"  [{title}]");
        if (cards.Count == 0)
        {
            sb.AppendLine("    (空)");
            return;
        }
        foreach (var c in cards)
        {
            sb.AppendLine("    " + FormatCardLine(c));
        }
    }

    private static string FormatCardLine(CardDiagSnapshot c)
    {
        var sb = new StringBuilder(160);
        string slot = c.SlotIndex >= 0 ? $"S{c.SlotIndex}" : "S-";
        string tiny = c.IsTiny ? "+Tiny" : "";
        sb.Append($"[{c.Side}:{slot}] {FormatNamePair(c.NameZh, c.NameEn)} | {c.Tier} {c.Size}{tiny}");
        string ench = FormatEnchantments(c.Enchantment, c.ExtraEnchantments, c.TempEnchantments);
        if (!string.IsNullOrEmpty(ench)) sb.Append(ench);

        string stats = FormatKeyStats(c);
        if (!string.IsNullOrEmpty(stats)) sb.Append(" | ").Append(stats);

        if (c.IsDestroyed) sb.Append(" | DESTROYED");
        if (c.IsFlying) sb.Append(" | FLYING");

        if (c.BaseTags.Count > 0 || c.ExtraTags.Count > 0 || c.AuraTags.Count > 0)
        {
            sb.Append(" | tags=");
            if (c.BaseTags.Count > 0) sb.Append(string.Join(",", c.BaseTags));
            if (c.ExtraTags.Count > 0) sb.Append($" +ext[{string.Join(",", c.ExtraTags)}]");
            if (c.AuraTags.Count > 0) sb.Append($" +aura[{string.Join(",", c.AuraTags)}]");
        }
        if (c.HasIllegalTagInRawBag) sb.Append(" | !ILLEGAL_TAG");

        string tpl = ShortId(c.TemplateId, c.CustomCardId);
        if (!string.IsNullOrEmpty(tpl)) sb.Append($" | tpl={tpl}");
        return sb.ToString();
    }

    private static void AppendCombatRecord(StringBuilder sb, int ordinal, CombatDiagRecord c, bool detailed)
    {
        string ts = ShortUtcTime(c.RecordedAtUtc);
        string trimFlags = (c.HitTieredTrim60k || c.HitHardCap90k || c.EventTruncatedCount > 0)
            ? $" TRIM[60k={c.HitTieredTrim60k},90k={c.HitHardCap90k},dropped={c.EventTruncatedCount}]"
            : " trim=none";
        string modeTag = c.IsEndless ? $"{c.ModeNameZh}+无尽" : c.ModeNameZh;
        sb.AppendLine($"  #{ordinal} [{ts}] Run={c.RunId} D{c.Day}H{c.Hour} {c.CombatType} {c.Hero} vs {c.OpponentName}({c.OpponentHero}) | {c.DurationMs}ms | win={c.Winner} ({c.EndReason}) | ev={c.TotalEvents}{trimFlags} | mode={modeTag}");

        sb.AppendLine($"     Vitals 0ms: P({c.StartVitals.PlayerHp}/{c.StartVitals.PlayerMaxHp}, shd={c.StartVitals.PlayerShield}) vs E({c.StartVitals.OpponentHp}/{c.StartVitals.OpponentMaxHp}, shd={c.StartVitals.OpponentShield}) | End({c.EndVitals.TimeMs}ms): P(hp={c.EndVitals.PlayerHp}, shd={c.EndVitals.PlayerShield}, brn={c.EndVitals.PlayerBurn}, psn={c.EndVitals.PlayerPoison}) vs E(hp={c.EndVitals.OpponentHp}, shd={c.EndVitals.OpponentShield}, brn={c.EndVitals.OpponentBurn}, psn={c.EndVitals.OpponentPoison}){(c.EndVitals.SandstormActive ? $" | Sandstorm(next={c.EndVitals.SandstormNextDamage})" : "")}");

        var d = c.CoreAnomalyDelta;
        bool hasAnyAnom = c.AuraNonConvergentCount > 0 || c.HasCyclicAura || c.TotalActionCircuitBroken
            || c.EventTruncatedCount > 0 || c.NumericSanitizedCount > 0 || c.SandstormAntiStallTicks > 0
            || c.StatGainBudgetHits > 0 || c.TickActionBudgetHits > 0 || c.DispatchDepthHits > 0 || c.IcdQueueDropped > 0
            || d.AuraNonConvergent > 0 || d.CombatEventTruncated > 0 || d.CombatBudgetHit > 0 || d.NumericSanitized > 0
            || c.AnomalyCodes.Count > 0;
        if (hasAnyAnom)
        {
            sb.AppendLine($"     Anomalies: codes=[{string.Join(",", c.AnomalyCodes)}] auraNonConv={c.AuraNonConvergentCount}(delta={d.AuraNonConvergent}) cyclic={c.HasCyclicAura} circuitBreak={c.TotalActionCircuitBroken} actions={c.TotalActionsExecuted} budget(stat={c.StatGainBudgetHits},tick={c.TickActionBudgetHits},depth={c.DispatchDepthHits},icd={c.IcdQueueDropped}) numSan={c.NumericSanitizedCount} ssAntiStall={c.SandstormAntiStallTicks}");
        }
        else
        {
            sb.AppendLine($"     Anomalies: none | cyclic={c.HasCyclicAura} | actions={c.TotalActionsExecuted} | dmg(P={c.PlayerTotalDamageDealt},E={c.OpponentTotalDamageDealt}) shd(P={c.PlayerTotalShieldGained},E={c.OpponentTotalShieldGained})");
        }

        if (c.ActiveHextechs.Count > 0 || c.EnabledModLabels.Count > 0)
        {
            string hx = c.ActiveHextechs.Count > 0 ? "Hex=[" + string.Join(",", c.ActiveHextechs.Select(x => x.NameZh)) + "]" : "";
            string md = c.EnabledModLabels.Count > 0 ? "Mods=[" + string.Join(",", c.EnabledModLabels) + "]" : "";
            sb.AppendLine($"     BuildCtx: {string.Join(" | ", new[] { hx, md }.Where(x => !string.IsNullOrEmpty(x)))}");
        }

        if (c.TopTriggeredCards.Count > 0)
        {
            sb.AppendLine("     Top5Triggers: " + string.Join(" ; ", c.TopTriggeredCards.Select(t =>
                $"[{t.Side}:S{t.SlotIndex}]{t.NameZh}(fire={t.FireCount},ev={t.EventCount},dmg={t.TotalDamage},shd={t.TotalShield})")));
        }

        if (detailed)
        {
            if (c.PreCombatHand.Count > 0)
            {
                sb.AppendLine($"     PreCombatHand({c.PreCombatHand.Count}):");
                foreach (var card in c.PreCombatHand)
                    sb.AppendLine("       " + FormatCardLine(card));
            }
            if (c.PreCombatSkills.Count > 0)
            {
                sb.AppendLine("     PreCombatSkills: " + string.Join(" ; ", c.PreCombatSkills.Select(FormatCompactCardBadge)));
            }
            if (c.PreCombatStash.Count > 0)
            {
                sb.AppendLine("     PreCombatStash: " + string.Join(" ; ", c.PreCombatStash.Select(FormatCompactCardBadge)));
            }
            if (c.EndCombatCards.Count > 0)
            {
                var pEnd = c.EndCombatCards.Where(x => x.Side == "P").ToList();
                var eEnd = c.EndCombatCards.Where(x => x.Side != "P").ToList();
                if (pEnd.Count > 0)
                {
                    sb.AppendLine($"     EndCombatPlayerCards({pEnd.Count}):");
                    foreach (var card in pEnd)
                        sb.AppendLine("       " + FormatCardLine(card));
                }
                if (eEnd.Count > 0)
                {
                    sb.AppendLine("     EndCombatEnemyCards: " + string.Join(" ; ", eEnd.Select(FormatCompactCardBadge)));
                }
            }
        }
        else
        {
            if (c.PreCombatHand.Count > 0)
            {
                sb.AppendLine("     PreHand: " + string.Join(" ; ", c.PreCombatHand.Select(FormatCompactCardBadge)));
            }
            if (c.PreCombatSkills.Count > 0)
            {
                sb.AppendLine("     PreSkills: " + string.Join(" ; ", c.PreCombatSkills.Select(FormatCompactCardBadge)));
            }
            var pEnd = c.EndCombatCards.Where(x => x.Side == "P").ToList();
            if (pEnd.Count > 0)
            {
                sb.AppendLine("     EndP: " + string.Join(" ; ", pEnd.Select(FormatCompactCardBadge)));
            }
        }
    }

    private static string FormatCompactCardBadge(CardDiagSnapshot c)
    {
        string slot = c.SlotIndex >= 0 ? $"S{c.SlotIndex}:" : "";
        string tiny = c.IsTiny ? "(Tiny)" : "";
        string ench = FormatEnchantments(c.Enchantment, c.ExtraEnchantments, c.TempEnchantments);
        string stats = FormatKeyStats(c);
        string aura = c.AuraTags.Count > 0 ? $" +aura[{string.Join(",", c.AuraTags)}]" : "";
        return $"{slot}{c.NameZh}[{c.Tier}/{c.Size}{tiny}]{ench}{(string.IsNullOrEmpty(stats) ? "" : $"({stats})")}{aura}";
    }

    private static string FormatEnchantments(string? primary, List<string>? extras, List<string>? temps)
    {
        bool hasPrimary = !string.IsNullOrWhiteSpace(primary);
        bool hasExtra = extras is { Count: > 0 };
        bool hasTemp = temps is { Count: > 0 };
        if (!hasPrimary && !hasExtra && !hasTemp)
            return string.Empty;

        var parts = new List<string>(4);
        if (hasPrimary) parts.Add(primary!);
        if (hasExtra)
        {
            foreach (string e in extras!)
                parts.Add("+" + e);
        }
        if (hasTemp)
        {
            foreach (string t in temps!)
                parts.Add("~" + t);
        }
        return " ench=[" + string.Join(",", parts) + "]";
    }

    private static string FormatKeyStats(CardDiagSnapshot c)
    {
        var parts = new List<string>(8);
        if (c.Damage.HasValue) parts.Add($"Dmg={c.Damage.Value}");
        if (c.Shield.HasValue) parts.Add($"Shd={c.Shield.Value}");
        if (c.Burn.HasValue) parts.Add($"Brn={c.Burn.Value}");
        if (c.Poison.HasValue) parts.Add($"Psn={c.Poison.Value}");
        if (c.Heal.HasValue) parts.Add($"Heal={c.Heal.Value}");
        if (c.Regen.HasValue) parts.Add($"Reg={c.Regen.Value}");
        if (c.Value.HasValue) parts.Add($"Val={c.Value.Value}");
        if (c.CooldownMs.HasValue) parts.Add($"CD={c.CooldownMs.Value}ms");
        if (c.Multicast.HasValue && c.Multicast.Value > 1) parts.Add($"Multi=x{c.Multicast.Value}");
        if (c.CritChance.HasValue) parts.Add($"Crit={c.CritChance.Value}%");
        if (c.AmmoMax.HasValue) parts.Add($"Ammo={c.AmmoMax.Value}");
        return string.Join(" ", parts);
    }

    private static string FormatNamePair(string? zh, string? en)
    {
        bool hasZh = !string.IsNullOrWhiteSpace(zh);
        bool hasEn = !string.IsNullOrWhiteSpace(en);
        if (hasZh && hasEn && !string.Equals(zh, en, StringComparison.OrdinalIgnoreCase))
            return $"{zh}({en})";
        if (hasZh) return zh!;
        if (hasEn) return en!;
        return "(未知)";
    }

    private static string ShortId(string? tplId, string? customCardId)
    {
        if (!string.IsNullOrWhiteSpace(customCardId))
            return customCardId!;
        if (string.IsNullOrWhiteSpace(tplId))
            return "";
        return tplId.Length > 13 ? tplId[..13] : tplId;
    }

    private static string ShortUtcTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "??:??:??";
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return iso.Length > 19 ? iso[..19] : iso;
    }

    private static CardTemplate? ResolveTemplate(RunState.CardEntry entry, GameDataRepository? repo)
    {
        if (entry.CoreCard?.Template != null)
            return entry.CoreCard.Template;
        if (repo == null)
            return null;
        string coreId = RunState.ResolveCoreTemplateId(entry);
        return !string.IsNullOrWhiteSpace(coreId) ? repo.GetCard(coreId) : null;
    }

    private static string ResolveOpponentDisplayName(RunState run, string opponentLabel, bool isPvp, GameDataRepository? repo)
    {
        if (isPvp)
        {
            string? pvpName = run.CurrentPvpOpponent?.Name ?? run.PendingPvpGhost?.DisplayName;
            if (!string.IsNullOrWhiteSpace(pvpName))
                return pvpName!;
            return !string.IsNullOrWhiteSpace(opponentLabel) ? opponentLabel : "PvP镜像对手";
        }

        string? encId = !string.IsNullOrWhiteSpace(run.CurrentEncounterId) ? run.CurrentEncounterId : opponentLabel;
        if (!string.IsNullOrWhiteSpace(encId) && repo != null)
        {
            var tpl = repo.GetCard(encId);
            if (tpl != null)
            {
                string zh = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
                if (!string.IsNullOrWhiteSpace(zh))
                    return zh;
                if (!string.IsNullOrWhiteSpace(tpl.DisplayTitle))
                    return tpl.DisplayTitle;
            }
        }
        return !string.IsNullOrWhiteSpace(opponentLabel) ? opponentLabel : "PVE野怪";
    }

    private static string ResolveEndReason(CombatResult result, CombatVitalsSnapshot endVitals)
    {
        string reason;
        if (result.IsSimultaneousDeath) reason = "simultaneous_death";
        else if (result.IsTimeout) reason = "timeout";
        else if (result.IsDraw) reason = "draw";
        else if (string.Equals(result.WinnerPlayerId, "player", StringComparison.OrdinalIgnoreCase)) reason = "ko_player_won";
        else if (!string.IsNullOrWhiteSpace(result.WinnerPlayerId)) reason = "ko_opponent_won";
        else reason = "ended";

        if (endVitals.SandstormActive)
            reason += "+sandstorm";
        return reason;
    }

    private static List<HextechDiagEntry> ResolveHextechList(IEnumerable<string>? ids)
    {
        var list = new List<HextechDiagEntry>();
        if (ids == null) return list;
        foreach (string rawId in ids)
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            var meta = HextechAugmentCatalog.TryGet(rawId);
            list.Add(new HextechDiagEntry(
                Id: meta?.Id ?? rawId.Trim(),
                Tier: meta?.Tier.ToString() ?? "Unknown",
                NameZh: meta?.NameZh ?? rawId.Trim(),
                NameEn: meta?.NameEn ?? ""));
        }
        return list;
    }

    private static List<string> BuildCompactEnabledModLabels(ServerModHost? modHost, CustomRunRuleSet? rules)
    {
        var labels = new List<string>();
        if (modHost != null)
        {
            try
            {
                foreach (var m in modHost.GetAllModStatuses())
                {
                    if (!m.Enabled && !m.Loaded) continue;
                    labels.Add($"{m.Id}{(m.IsVisualOnly ? "(视觉)" : "")}");
                }
            }
            catch { }
        }
        if (labels.Count == 0 && rules?.SelectedModIds is { Count: > 0 })
        {
            foreach (string id in rules.SelectedModIds)
                if (!string.IsNullOrWhiteSpace(id)) labels.Add(id);
        }
        return labels;
    }

    private static string TruncateUtf8ToBudget(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        byte[] bytes = Utf8NoBom.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;

        string suffix = $"\n...(incident snapshot truncated to <= {maxBytes / 1024}KB budget)\n";
        int budget = Math.Max(512, maxBytes - Utf8NoBom.GetByteCount(suffix));
        int cut = budget;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
            cut--;
        return Utf8NoBom.GetString(bytes, 0, cut) + suffix;
    }
}
