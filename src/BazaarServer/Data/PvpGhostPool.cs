using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using Microsoft.Win32.SafeHandles;

namespace BazaarServer.Data;

/// <summary>
/// 高性能分区 PvP 镜像池（支持无锁只读分桶查询、加载期脏数据清洗、模式分区隔离与无尽高层强化镜像生成）：
/// - 按 <c>(PoolPartition, Day)</c> 预建不可变只读分桶索引，彻底消除高并发全局锁 LINQ 扫描瓶颈；
/// - 加载期即剔除 Day 1 超血/Lv2+ 脏样本与 Day 4/5+ 残缺盘面，直降内存占用并修复 #9 / #25；
/// - 严格依据 <see cref="ResolveGhostPoolPartitionLocal"/>（合流胶水 #5 委派 ServerModHost）统一隔离标准池与自定义/新模式/Mod/沙盒局。
/// </summary>
public sealed class PvpGhostPool : IDisposable
{
    /// <summary>单个 (分区, 天数) 分桶内动态真人镜像的最大保留上限（与静态磁盘/底库镜像彻底解耦，静态盘永不占额、永不被淘汰）。</summary>
    public const int MaxBoardsPerDayBucket = 2500;
    /// <summary>大池战绩分档的最小候选多样性阈值：防止边缘胜场/连败/高目标胜场时 tier1 仅剩 1~几条玩家镜像造成 100% 垄断。</summary>
    public const int MinTierDiversityThreshold = 16;
    /// <summary>小池降级模式下对当前账号近期刚提交自身镜像的默认冷却时长（30 分钟）。</summary>
    public static readonly TimeSpan DefaultSelfRecentCooldown = TimeSpan.FromMinutes(30);
    public const string StandardPartition = "standard";
    public const string GhostPoolJsonlFileName = "ghost_pool_balanced.jsonl";
    public const string GhostPoolGzipFileName = "ghost_pool_balanced.jsonl.gz";

    /// <summary>
    /// 组合无尽分区统一识别入口：精准识别纯无尽（"endless_tower" / "endless"）以及任意
    /// 特殊模式、玩法 Mod、历史版本与无尽叠加的组合分区（如 "hextech+endless"、"multi_enchant+endless"、
    /// "mod:&lt;hash12&gt;+endless_tower"、"hist:&lt;preset&gt;+endless_tower"、"mod:&lt;hash&gt;+hist:&lt;preset&gt;+hextech+endless"）。
    /// 按 '+' 边界精确匹配独立 token，不误伤普通分区或名称含 "endless" 子串的历史预设（如 "hist:endless_patch"）。
    /// </summary>
    public static bool IsEndlessPartition(string? partition)
    {
        if (string.IsNullOrWhiteSpace(partition))
            return false;

        ReadOnlySpan<char> span = partition.AsSpan().Trim();
        while (!span.IsEmpty)
        {
            int plusIdx = span.IndexOf('+');
            ReadOnlySpan<char> token = (plusIdx >= 0 ? span[..plusIdx] : span).Trim();
            if (token.Equals("endless_tower", StringComparison.OrdinalIgnoreCase)
                || token.Equals("endless", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (plusIdx < 0)
                break;
            span = span[(plusIdx + 1)..];
        }
        return false;
    }
    /// <summary>官方 Jules 厨师炉灶（Heated）插槽效果模板 ID。</summary>
    public const string JulesStoveSocketEffectId = "c017c0dd-af3c-47e0-b510-3661d9dcd7f2";
    /// <summary>官方 Jules 厨师冰柜（Chilled）插槽效果模板 ID。</summary>
    public const string JulesCoolerSocketEffectId = "d5515ae3-b98d-4272-8add-82f441969ffe";

    private static readonly HashSet<string> SupportedClientHeroes = new(HeroNames.PlayableHeroes, StringComparer.OrdinalIgnoreCase);

    /// <summary>D2-P1-02 / P0-30：精确判断对局是否包含真正的自定义 Mod 卡（排除原版卡、原位 Patch 卡与系统内置海克斯强化卡 sys_hextech:，兼容独立 UUIDv5 自定义卡）。</summary>
    public static bool HasTrueCustomCard(RunState? run)
    {
        if (run == null) return false;
        foreach (var c in run.Cards.Values)
        {
            if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(c.CustomCardId, out _))
                continue;
            if (c.CoreCard?.Template != null
                && c.CoreCard.Template.IsCustomModCard
                && !HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(c.CoreCard.Template.Id, out _))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(c.CustomCardId) &&
                !c.CustomCardId.StartsWith(HextechAugmentCatalog.VisualBindingPrefix, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(c.CustomCardId, c.TemplateId.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// P0-30（合流胶水 #5）：统一幽灵池分区解析，直接委托单一权威纯函数 ServerModHost.ResolveEffectiveGhostPoolPartition。
    /// </summary>
    public static string ResolveGhostPoolPartitionLocal(
        CustomRunRuleSet? rules,
        bool hasTrueCustomCardInRun,
        ServerModHost? modHost)
        => ServerModHost.ResolveEffectiveGhostPoolPartitionForSelection(rules, BazaarCore.Mods.RunContentSelection.FromRules(rules), hasTrueCustomCardInRun, modHost);

    /// <summary>D3-P1-12（合流胶水 #5）：统一有效 Mod 集哈希，直接委托单一权威函数 ServerModHost.ComputeEffectiveModSetHashForSelection。</summary>
    public static string ComputeEffectiveModHashLocal(IReadOnlyList<string>? selectedModIds, ServerModHost? modHost)
        => ServerModHost.ComputeEffectiveModSetHashForSelection(BazaarCore.Mods.RunContentSelection.FromModIds(selectedModIds), modHost);

    private static readonly string[] ValidFallbackEnchantments =
    [
        "Heavy", "Icy", "Turbo", "Shielded", "Restorative", "Toxic", "Fiery", "Deadly", "Radiant", "Obsidian"
    ];

    /// <summary>
    /// 统一解析 8 位受支持英雄（含 Karnok 与 Hero8），保证镜像预览卡与战斗对手板英雄严格一致。
    /// </summary>
    public static EHero ParseHero(string? hero)
    {
        if (!string.IsNullOrWhiteSpace(hero) &&
            Enum.TryParse<EHero>(hero.Trim(), ignoreCase: true, out var parsed) &&
            parsed != EHero.Common &&
            SupportedClientHeroes.Contains(parsed.ToString()))
        {
            return parsed;
        }
        return EHero.Vanessa;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed class GhostItem
    {
        public int Slot { get; init; }
        public int Width { get; init; } = 1;
        public string TemplateId { get; init; } = "";
        public string InternalName { get; init; } = "";
        public string ZhName { get; init; } = "";
        public string Tier { get; init; } = "Bronze";
        public string? Enchantment { get; init; }
        public Dictionary<string, int> PermanentAttributes { get; init; } = new();
        // D2-P1-10：向后兼容补齐 6 类真实战力字段（严守 CardInstance 实码边界，仅持久化真实存在的双层 Add/Mult、任务与标签）
        public Dictionary<string, double>? PermanentAdd { get; init; }
        public Dictionary<string, double>? PermanentMult { get; init; }
        public List<string>? CompletedQuests { get; init; }
        public Dictionary<string, double>? QuestProgress { get; init; }
        public List<string>? ExtraTags { get; init; }
        public List<string>? ExtraEnchantments { get; init; }
        public bool IsDirectionReversed { get; init; }
        public string? SizeOverride { get; init; }
        public List<string>? BaseTagsOverride { get; init; }
    }

    public sealed class GhostSkill
    {
        public string TemplateId { get; init; } = "";
        public string InternalName { get; init; } = "";
        public string ZhName { get; init; } = "";
        public string Tier { get; init; } = "Bronze";
        // D2-P1-10：成长型技能永久属性与标签
        public Dictionary<string, int>? PermanentAttributes { get; init; }
        public Dictionary<string, double>? PermanentAdd { get; init; }
        public Dictionary<string, double>? PermanentMult { get; init; }
        public List<string>? ExtraTags { get; init; }
    }

    public sealed class GhostSocketEffect
    {
        public int Slot { get; init; }
        public string TemplateId { get; init; } = "";
        public string Tier { get; init; } = "Bronze";
        public string? Enchantment { get; init; }
        public Dictionary<string, int>? PermanentAttributes { get; init; }
    }

    public sealed class GhostBoard
    {
        public string BoardId { get; init; } = "";
        public int Day { get; init; } = 1;
        /// <summary>P0-43：镜像原始录制天数（0 表示历史未填字段，等价于 Day）。</summary>
        public int SourceDay { get; init; }
        /// <summary>P0-43：无尽爬塔外推目标挑战层数（0 表示未外推，等价于 Day）。</summary>
        public int TargetDay { get; init; }
        [JsonIgnore]
        public int EffectiveSourceDay => SourceDay > 0 ? SourceDay : Math.Max(1, Day);
        [JsonIgnore]
        public int EffectiveTargetDay => TargetDay > 0 ? TargetDay : Math.Max(1, Day);
        public string Hero { get; init; } = "Vanessa";
        public int Level { get; init; } = 1;
        public int HealthMax { get; init; } = GameDefaults.StartingHealth;
        /// <summary>开战初始秒回/再生（HealthRegen，0 表示无初始秒回）。</summary>
        public int HealthRegen { get; init; }
        /// <summary>开战初始护盾（Shield，0 表示无初始护盾）。</summary>
        public int Shield { get; init; }
        /// <summary>对手持有金币（Gold，影响按金币缩放的卡牌/技能）。</summary>
        public int Gold { get; init; }
        /// <summary>对手收入（Income，null 表示沿用默认初始收入 5；支持显式设为 0）。</summary>
        public int? Income { get; init; }
        /// <summary>对手全局暴击率百分比加成（CritChance，0..100，叠加至所有卡牌暴击率）。</summary>
        public int CritChance { get; init; }
        /// <summary>对手百分比减伤（PercentDamageReduction，0..100）。</summary>
        public int PercentDamageReduction { get; init; }
        /// <summary>开战初始灼烧层数（Burn，0 表示无初始灼烧）。</summary>
        public int Burn { get; init; }
        /// <summary>开战初始剧毒层数（Poison，0 表示无初始剧毒）。</summary>
        public int Poison { get; init; }
        /// <summary>有效收入值（兼容旧镜像缺省 Income=null 时回退至默认 5）。</summary>
        [JsonIgnore]
        public int EffectiveIncome => Income ?? GameDefaults.StartingIncome;
        public int Prestige { get; init; } = GameDefaults.StartingPrestige;
        public int Wins { get; init; }
        public int Losses { get; init; }
        public int UnlockedSlotsMask { get; init; } = GameDefaults.InitialUnlockedSlotsMask;
        public string PowerBucket { get; init; } = "Normal";
        public double EstimatedWinRate { get; init; } = 0.5;
        public string Source { get; init; } = "";
        public string Persona { get; init; } = "";
        public string Archetype { get; init; } = "";
        /// <summary>自定义对手展示名牌（可选，≤24 字；null 表示使用默认英雄名）。</summary>
        public string? DisplayName { get; init; }
        public bool IsPlayerGhost { get; init; }
        public bool IsCustomRule { get; init; }
        public string PoolPartition { get; init; } = StandardPartition;
        /// <summary>录制该镜像时的底层 GameData.db 版本指纹（单一权威持久化于 SQLite pvp_ghosts.game_data_hash 列，绝不写入 JSON）。</summary>
        [JsonIgnore]
        public string GameDataHash { get; init; } = "";
        /// <summary>录制该镜像的玩家账号规范化 ID（单一权威持久化于 SQLite pvp_ghosts.account_id 列，绝不写入 JSON）。</summary>
        [JsonIgnore]
        public string AccountId { get; init; } = "";
        /// <summary>录制该镜像的原始对局 RunId（单一权威持久化于 SQLite pvp_ghosts.run_id 列，绝不写入 JSON）。</summary>
        [JsonIgnore]
        public string SourceRunId { get; init; } = "";
        /// <summary>录制该镜像的 UTC 时间戳（用于单机/无底库极小池降级时的近期冷却与避开上一局）。</summary>
        [JsonIgnore]
        public DateTime RecordedAtUtc { get; init; } = DateTime.MinValue;
        public List<GhostItem> Items { get; init; } = new();
        public List<GhostSkill> Skills { get; init; } = new();
        public List<GhostSocketEffect>? SocketEffects { get; init; }

        /// <summary>是否来自真实玩家社区/天梯数据源（外部天梯统计源 / 巴扎++ 十胜库 / BazaarHub 实盘）。</summary>
        [JsonIgnore]
        public bool IsRealCommunityGhost =>
            !IsPlayerGhost &&
            (Source.StartsWith("real_", StringComparison.OrdinalIgnoreCase)
             || Source.StartsWith("bazaarplusplus", StringComparison.OrdinalIgnoreCase)
             || Source.StartsWith("compass", StringComparison.OrdinalIgnoreCase)
             || Source.StartsWith("bazaarhub", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// PvP 镜像匹配防撞自身与本局去重过滤上下文：
    /// - 严格级优先排除当前账号（ExcludeAccountId）、当前对局已录镜像（ExcludeRunId）与本局已交手镜像（ExcludeBoardIds）；
    /// - 在单机无底库/极小池场景下按五级平滑降级（冷却外自身旧局 → 避开最近一局自身 → 避开当前局与已遇盘 → 避开当前局 → 兜底），绝不返回 null 或匹配失败。
    /// </summary>
    public sealed record GhostMatchFilter(
        string? ExcludeAccountId = null,
        string? ExcludeRunId = null,
        IReadOnlyCollection<string>? ExcludeBoardIds = null,
        TimeSpan? SelfRecentCooldown = null,
        DateTime? UtcNow = null);

    private enum ExclusionLevel : byte
    {
        /// <summary>严格级：排除当前账号、当前对局、本局已遇镜像。</summary>
        Strict = 0,
        /// <summary>降级 1（无非自身对手时）：放行冷却窗以外的自身更早历史局，仍排除当前局/已遇盘/冷却内近期自身。</summary>
        RelaxSelfAfterCooldown = 1,
        /// <summary>降级 2（全部自身镜像均在冷却窗内时）：避开最近刚提交的上一局自身，优先抽更早历史局。</summary>
        RelaxSelfExcludeLatestRun = 2,
        /// <summary>降级 3：放行所有非当前局、非本局已遇镜像。</summary>
        RelaxSelfCooldown = 3,
        /// <summary>降级 4：仅排除当前局自身镜像。</summary>
        RelaxFacedBoards = 4,
        /// <summary>最终兜底：允许桶内任意合法盘面。</summary>
        Unfiltered = 5,
    }

    private readonly struct NormalizedMatchFilter
    {
        public readonly string? ExcludeAccountId;
        public readonly string? ExcludeRunId;
        public readonly HashSet<string>? ExcludeBoardIds;
        public readonly long CooldownCutoffUtcTicks;
        public readonly bool HasAnyFilter;

        public NormalizedMatchFilter(GhostMatchFilter? filter)
        {
            if (filter == null)
            {
                ExcludeAccountId = null;
                ExcludeRunId = null;
                ExcludeBoardIds = null;
                CooldownCutoffUtcTicks = 0L;
                HasAnyFilter = false;
                return;
            }

            string normAcc = Persistence.NormalizeGhostAccountId(filter.ExcludeAccountId);
            ExcludeAccountId = string.IsNullOrEmpty(normAcc) ? null : normAcc;
            ExcludeRunId = string.IsNullOrWhiteSpace(filter.ExcludeRunId) ? null : filter.ExcludeRunId.Trim();

            if (filter.ExcludeBoardIds is { Count: > 0 })
            {
                HashSet<string>? set = null;
                foreach (string id in filter.ExcludeBoardIds)
                {
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    set ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(id.Trim());
                }
                ExcludeBoardIds = set;
            }
            else
            {
                ExcludeBoardIds = null;
            }

            TimeSpan cooldown = filter.SelfRecentCooldown ?? DefaultSelfRecentCooldown;
            if (cooldown < TimeSpan.Zero) cooldown = TimeSpan.Zero;
            DateTime nowUtc = filter.UtcNow.HasValue
                ? (filter.UtcNow.Value.Kind == DateTimeKind.Utc ? filter.UtcNow.Value : filter.UtcNow.Value.ToUniversalTime())
                : DateTime.UtcNow;
            CooldownCutoffUtcTicks = nowUtc.Ticks > cooldown.Ticks ? (nowUtc - cooldown).Ticks : 0L;
            HasAnyFilter = ExcludeAccountId != null || ExcludeRunId != null || ExcludeBoardIds != null;
        }
    }

    /// <summary>跨版本/旧锚点读时清洗审计聚合键。</summary>
    public readonly record struct GhostSanitizationAuditKey(
        string Source,
        string TemplateId,
        string Attribute,
        string Reason);

    /// <summary>跨版本/旧锚点读时清洗审计汇总快照。</summary>
    public sealed class GhostSanitizationAuditSummary
    {
        public int ScannedBoards { get; init; }
        public int AffectedBoards { get; init; }
        public long TotalCleanedEntries { get; init; }
        public IReadOnlyDictionary<GhostSanitizationAuditKey, long> CountsByKey { get; init; }
            = new Dictionary<GhostSanitizationAuditKey, long>();
        public IReadOnlyDictionary<string, long> CountsByReason { get; init; }
            = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>线程安全的读时清洗审计收集器（按 (source, templateId, attr, reason) 聚合计数）。</summary>
    public sealed class GhostSanitizationAuditCollector
    {
        private readonly ConcurrentDictionary<GhostSanitizationAuditKey, long> _counts = new();
        private int _scannedBoards;
        private int _affectedBoards;

        public void RecordBoardScanned(bool wasAffected)
        {
            Interlocked.Increment(ref _scannedBoards);
            if (wasAffected)
                Interlocked.Increment(ref _affectedBoards);
        }

        public void Record(string source, string templateId, string attribute, string reason)
        {
            var key = new GhostSanitizationAuditKey(source, templateId, attribute, reason);
            _counts.AddOrUpdate(key, 1L, static (_, old) => old + 1L);
        }

        public GhostSanitizationAuditSummary BuildSummary()
        {
            var snapshot = new Dictionary<GhostSanitizationAuditKey, long>(_counts);
            var byReason = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var (k, v) in snapshot)
            {
                total += v;
                byReason[k.Reason] = byReason.GetValueOrDefault(k.Reason, 0L) + v;
            }
            return new GhostSanitizationAuditSummary
            {
                ScannedBoards = Volatile.Read(ref _scannedBoards),
                AffectedBoards = Volatile.Read(ref _affectedBoards),
                TotalCleanedEntries = total,
                CountsByKey = snapshot,
                CountsByReason = byReason,
            };
        }
    }

    /// <summary>幽灵池资产与模板合规审计汇总快照（防 Temporary Art / 缺失立绘 / 未发布或调试卡进入战斗）。</summary>
    public sealed class GhostAssetComplianceAuditSummary
    {
        public int ScannedBoards { get; init; }
        public int CompliantBoards { get; init; }
        public int RejectedBoards { get; init; }
        public bool WhitelistEnforced { get; init; }
        public int WhitelistSize { get; init; }
        public IReadOnlyDictionary<string, long> RejectionCountsByReason { get; init; }
            = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> SampleRejectedBoardIds { get; init; } = Array.Empty<string>();
    }

    private sealed class StoredGhostBoardPayload
    {
        public string BoardId { get; set; } = "";
        public string PowerBucket { get; set; } = "Normal";
        public double EstimatedWinRate { get; set; } = 0.5;
        public bool IsCustomRule { get; set; }
        public string? PoolPartition { get; set; }
        public int HealthRegen { get; set; }
        public int Shield { get; set; }
        public int Gold { get; set; }
        public int? Income { get; set; }
        public int CritChance { get; set; }
        public int PercentDamageReduction { get; set; }
        public int Burn { get; set; }
        public int Poison { get; set; }
        public List<GhostItem> Items { get; set; } = new();
        public List<GhostSkill> Skills { get; set; } = new();
        public List<GhostSocketEffect>? SocketEffects { get; set; }
    }

    private readonly record struct BucketKey(string Partition, int Day);

    [Flags]
    private enum GhostEntryFlags : byte
    {
        None = 0,
        IsPlayerGhost = 1 << 0,
        IsCustomRule = 1 << 1,
        IsRealCommunityGhost = 1 << 2,
        IsFull10Slots = 1 << 3,
        IsHighPower = 1 << 4,
        IsLegacyAnchor = 1 << 5,
    }

    private const byte PowerBucketNormal = 0;
    private const byte PowerBucketStrong = 1;
    private const byte PowerBucketWeak = 2;
    private const byte PowerBucketMetaBoss = 3;

    private const byte HeroCodeUnknown = 0;
    private const byte HeroCodeVanessa = 1;
    private const byte HeroCodePygmalien = 2;
    private const byte HeroCodeDooley = 3;
    private const byte HeroCodeMak = 4;
    private const byte HeroCodeJules = 5;
    private const byte HeroCodeStelle = 6;
    private const byte HeroCodeKarnok = 7;
    private const byte HeroCodeHero8 = 8;

    private const byte SourceCodeUnknown = 0;
    private const byte SourceCodeCommunity = 1;
    private const byte SourceCodePlayer = 2;
    private const byte SourceCodeAi = 3;

    public const int DefaultLruCacheCapacity = 256;

    /// <summary>
    /// Wave 4A #7：轻量索引项。磁盘静态 JSONL 样本仅保留文件字节偏移 + 长度与筛选元数据（不常驻 GhostItem/Dictionary 对象图），
    /// 内存注入/SQLite 真人镜像样本则直接持有 InMemoryBoard，双轨统一进入分桶与严格等概率抽样。
    /// </summary>
    private sealed class GhostIndexEntry
    {
        public string BoardId { get; init; } = "";
        public string Partition { get; init; } = StandardPartition;
        public long FileOffset { get; init; } = -1;
        public int ByteLength { get; init; }
        public int HealthMax { get; init; }
        public ushort Day { get; init; }
        public byte Level { get; init; }
        public byte Wins { get; init; }
        public byte PowerBucketCode { get; init; }
        public byte HeroCode { get; init; }
        public byte SourceCode { get; init; }
        public GhostEntryFlags Flags { get; init; }
        public GhostBoard? InMemoryBoard { get; init; }
        /// <summary>动态真人镜像归属账号（47,722 条磁盘静盘为 null，零堆内存开销）。</summary>
        public string? AccountId { get; init; }
        /// <summary>动态真人镜像来源 RunId（磁盘静盘为 null）。</summary>
        public string? SourceRunId { get; init; }
        /// <summary>动态真人镜像录制 UTC Ticks（磁盘静盘为 0）。</summary>
        public long RecordedAtUtcTicks { get; init; }

        public bool IsPlayerGhost => (Flags & GhostEntryFlags.IsPlayerGhost) != 0;
        public bool IsCustomRule => (Flags & GhostEntryFlags.IsCustomRule) != 0;
        public bool IsRealCommunityGhost => (Flags & GhostEntryFlags.IsRealCommunityGhost) != 0;
        public bool IsFull10Slots => (Flags & GhostEntryFlags.IsFull10Slots) != 0;
        public bool IsHighPower => (Flags & GhostEntryFlags.IsHighPower) != 0;
        public bool IsLegacyAnchor => (Flags & GhostEntryFlags.IsLegacyAnchor) != 0;
        public bool IsDiskBacked => InMemoryBoard == null && FileOffset >= 0 && ByteLength > 0;
    }

    private sealed class DayPartitionBucket
    {
        public required GhostIndexEntry[] All { get; init; }
        public required GhostIndexEntry[] StaticPreferred { get; init; }
        public required GhostIndexEntry[] RealCommunityPreferred { get; init; }
        public required GhostIndexEntry[] PlayerGhosts { get; init; }
        public required GhostIndexEntry[] HighPowerBoards { get; init; }
    }

    private sealed class GhostIndexSnapshot
    {
        private GhostIndexEntry[]? _standardAll;
        private GhostIndexEntry[]? _highDayStrongOrMeta;
        private GhostIndexEntry[]? _lateDay13PlusStrongOrMeta;
        private GhostIndexEntry[]? _allEntries;

        public required IReadOnlyDictionary<BucketKey, DayPartitionBucket> Buckets { get; init; }
        public required FrozenDictionary<string, GhostIndexEntry> BaseByBoardId { get; init; }
        public IReadOnlyDictionary<string, GhostIndexEntry>? DynamicByBoardId { get; init; }
        public IReadOnlySet<string>? EvictedBoardIds { get; init; }
        public required int TotalCount { get; init; }
        public required int PlayerGhostCount { get; init; }
        public required int CustomRuleGhostCount { get; init; }
        public required int DiskIndexedCount { get; init; }

        public GhostIndexEntry[] StandardAll
        {
            get => Volatile.Read(ref _standardAll) ?? MaterializeStandardAll();
            init => _standardAll = value;
        }

        public GhostIndexEntry[] HighDayStrongOrMeta
        {
            get => Volatile.Read(ref _highDayStrongOrMeta) ?? MaterializeHighDayStrongOrMeta();
            init => _highDayStrongOrMeta = value;
        }

        /// <summary>标准分区所有 Day &gt;= 13 强力/Meta 盘面集合（不设 15 天上限），专供无尽爬塔 Day 16+ 抽底板。</summary>
        public GhostIndexEntry[] LateDay13PlusStrongOrMeta
        {
            get => Volatile.Read(ref _lateDay13PlusStrongOrMeta) ?? MaterializeLateDay13PlusStrongOrMeta();
            init => _lateDay13PlusStrongOrMeta = value;
        }

        public GhostIndexEntry[] AllEntries
        {
            get => Volatile.Read(ref _allEntries) ?? MaterializeAllEntries();
            init => _allEntries = value;
        }

        public bool TryGetByBoardId(string boardId, out GhostIndexEntry entry)
        {
            if (DynamicByBoardId != null && DynamicByBoardId.TryGetValue(boardId, out entry!))
                return true;
            if (EvictedBoardIds != null && EvictedBoardIds.Contains(boardId))
            {
                entry = null!;
                return false;
            }
            return BaseByBoardId.TryGetValue(boardId, out entry!);
        }

        private GhostIndexEntry[] MaterializeStandardAll()
        {
            var list = new List<GhostIndexEntry>();
            foreach (var (key, bucket) in Buckets)
            {
                if (string.Equals(key.Partition, StandardPartition, StringComparison.OrdinalIgnoreCase))
                    list.AddRange(bucket.All);
            }
            var arr = list.ToArray();
            return Interlocked.CompareExchange(ref _standardAll, arr, null) ?? arr;
        }

        private GhostIndexEntry[] MaterializeHighDayStrongOrMeta()
        {
            var list = new List<GhostIndexEntry>();
            foreach (var (key, bucket) in Buckets)
            {
                if (string.Equals(key.Partition, StandardPartition, StringComparison.OrdinalIgnoreCase) &&
                    key.Day >= 10)
                {
                    list.AddRange(bucket.HighPowerBoards.Length > 0 ? bucket.HighPowerBoards : bucket.All);
                }
            }
            var arr = list.ToArray();
            return Interlocked.CompareExchange(ref _highDayStrongOrMeta, arr, null) ?? arr;
        }

        private GhostIndexEntry[] MaterializeLateDay13PlusStrongOrMeta()
        {
            var list = new List<GhostIndexEntry>();
            foreach (var (key, bucket) in Buckets)
            {
                if (string.Equals(key.Partition, StandardPartition, StringComparison.OrdinalIgnoreCase) &&
                    key.Day >= 13)
                {
                    list.AddRange(bucket.HighPowerBoards.Length > 0 ? bucket.HighPowerBoards : bucket.All);
                }
            }
            var arr = list.ToArray();
            return Interlocked.CompareExchange(ref _lateDay13PlusStrongOrMeta, arr, null) ?? arr;
        }

        private GhostIndexEntry[] MaterializeAllEntries()
        {
            var list = new List<GhostIndexEntry>(Math.Max(0, TotalCount));
            foreach (var bucket in Buckets.Values)
                list.AddRange(bucket.All);
            var arr = list.ToArray();
            return Interlocked.CompareExchange(ref _allEntries, arr, null) ?? arr;
        }
    }

    /// <summary>按 (SourceFilePath, FileOffset) 持久化的磁盘 JSONL 模板编号缓存（跨快照复用，避免真人镜像入池触发重扫磁盘）。</summary>
    private sealed class DiskKeywordCache
    {
        public required string SourceFilePath { get; init; }
        public required FrozenDictionary<string, int> TemplateToCode { get; init; }
        public required FrozenDictionary<long, int[]> CodesByFileOffset { get; init; }
    }

    /// <summary>绑定到特定 <see cref="GhostIndexSnapshot"/> 实例的紧凑物品/技能模板关键词索引（懒加载）。</summary>
    private sealed class KeywordIndexData
    {
        public required GhostIndexSnapshot BoundSnapshot { get; init; }
        public DiskKeywordCache? DiskCache { get; init; }
        public required FrozenDictionary<string, int> TemplateToCode { get; init; }
        public required int[][] EntryTemplateCodes { get; init; }
    }

    /// <summary>有界线程安全 LRU 热点缓存（按 FileOffset 键缓存按需反序列化的 GhostBoard，锁内仅操作 O(1) 字典与链表指针）。</summary>
    private sealed class BoundedGhostLruCache
    {
        private readonly int _capacity;
        private readonly object _lock = new();
        private readonly Dictionary<long, LinkedListNode<(long Key, GhostBoard Value)>> _map;
        private readonly LinkedList<(long Key, GhostBoard Value)> _order = new();
        private long _hits;
        private long _misses;

        public BoundedGhostLruCache(int capacity)
        {
            _capacity = Math.Max(16, capacity);
            _map = new Dictionary<long, LinkedListNode<(long Key, GhostBoard Value)>>(_capacity);
        }

        public int Capacity => _capacity;

        public int Count
        {
            get { lock (_lock) return _map.Count; }
        }

        public long HitCount => Volatile.Read(ref _hits);
        public long MissCount => Volatile.Read(ref _misses);

        public bool TryGet(long offset, out GhostBoard? board)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(offset, out var node))
                {
                    if (!ReferenceEquals(_order.First, node))
                    {
                        _order.Remove(node);
                        _order.AddFirst(node);
                    }
                    Interlocked.Increment(ref _hits);
                    board = node.Value.Value;
                    return true;
                }
            }
            Interlocked.Increment(ref _misses);
            board = null;
            return false;
        }

        public void Put(long offset, GhostBoard board)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(offset, out var existing))
                {
                    existing.Value = (offset, board);
                    if (!ReferenceEquals(_order.First, existing))
                    {
                        _order.Remove(existing);
                        _order.AddFirst(existing);
                    }
                    return;
                }

                if (_map.Count >= _capacity && _order.Last != null)
                {
                    var tail = _order.Last;
                    _order.RemoveLast();
                    _map.Remove(tail.Value.Key);
                    tail.Value = (offset, board);
                    _order.AddFirst(tail);
                    _map[offset] = tail;
                    return;
                }

                var node = new LinkedListNode<(long Key, GhostBoard Value)>((offset, board));
                _order.AddFirst(node);
                _map[offset] = node;
            }
        }
    }

    private sealed class SharedReadHandleState
    {
        public required string Path { get; init; }
        public required SafeFileHandle Handle { get; init; }
    }

    private readonly Dictionary<BucketKey, List<GhostIndexEntry>> _mutableBuckets = new();
    private readonly List<GhostIndexEntry> _all = new();
    private readonly HashSet<string> _knownBoardIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _writeLock = new();
    private readonly BoundedGhostLruCache _lru;
    private volatile string? _sourceFilePath;
    private readonly object _sharedHandleLock = new();
    private volatile SharedReadHandleState? _sharedReadHandle;
    private volatile bool _disposed;

    private volatile GhostIndexSnapshot _index = BuildEmptySnapshot();
    private readonly object _keywordIndexLock = new();
    private volatile KeywordIndexData? _keywordIndex;
    private volatile DiskKeywordCache? _diskKeywordCache;
    private bool _keywordIndexBuilding;
    private long _keywordIndexLastAccessTicks;
    private sealed class WhitelistComplianceCacheState
    {
        public required GameDataRepository Repo { get; init; }
        public required FrozenSet<string>? ActiveWhitelist { get; init; }
        public required bool WhitelistAutoLoaded { get; init; }
        public required int RepoCardsCount { get; init; }
        public required int AlwaysSpawnableCount { get; init; }
        public required IReadOnlySet<string>? EffectiveWhitelist { get; init; }
        public required FrozenSet<string> CompliantItemIds { get; init; }
        public required FrozenSet<string> CompliantSkillIds { get; init; }
        public required FrozenSet<string> CompliantSocketEffectIds { get; init; }
    }

    private volatile string _currentGameDataHash = "";
    private volatile FrozenSet<string>? _validCardIds;
    private volatile FrozenSet<Guid>? _validCardGuids;
    private volatile bool _whitelistAutoLoaded;
    private volatile string? _whitelistLoadedFrom;
    private volatile WhitelistComplianceCacheState? _complianceCache;

    /// <summary>当前幽灵池是否启用了客户端 Addressables 资产白名单（valid_card_ids.json）。</summary>
    public bool WhitelistEnabled => _validCardIds is { Count: > 0 };

    /// <summary>当前生效的客户端资产白名单条目数（0 表示未启用）。</summary>
    public int ValidCardIdsCount => _validCardIds?.Count ?? 0;

    /// <summary>资产白名单来源路径（仅用于日志与诊断）。</summary>
    public string? WhitelistLoadedFrom => _whitelistLoadedFrom;

    private static FrozenSet<Guid>? BuildValidCardGuids(IEnumerable<string> ids)
    {
        var guids = new HashSet<Guid>();
        foreach (string id in ids)
        {
            if (Guid.TryParse(id, out Guid parsed))
                guids.Add(parsed);
        }
        return guids.Count > 0 ? guids.ToFrozenSet() : null;
    }

    /// <summary>显式注入或清空客户端资产白名单（供服务端启动期同步 CardPool.ValidCardIds 或单元测试精准验证）。</summary>
    public void SetValidCardIds(IEnumerable<string>? validCardIds, string? sourceLabel = "<injected>")
    {
        _complianceCache = null;
        if (validCardIds == null)
        {
            _validCardIds = null;
            _validCardGuids = null;
            _whitelistAutoLoaded = false;
            _whitelistLoadedFrom = null;
            return;
        }
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in validCardIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
                set.Add(id.Trim());
        }
        if (set.Count == 0)
        {
            _validCardIds = null;
            _validCardGuids = null;
            _whitelistAutoLoaded = false;
            _whitelistLoadedFrom = null;
            return;
        }
        _validCardIds = set.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _validCardGuids = BuildValidCardGuids(set);
        _whitelistAutoLoaded = false;
        _whitelistLoadedFrom = sourceLabel;
    }

    /// <summary>
    /// 在 <see cref="Load(string)"/> 期间从同级数据目录轻量读取 <c>valid_card_ids.json</c>（仅 ~326KB，零阻塞）；
    /// 绝不跨目录回退到全局 dist/data，避免隔离临时目录单元测试被外部白名单误杀。
    /// </summary>
    private static FrozenSet<string>? TryLoadSiblingAssetWhitelist(string ghostFilePath, string dataRoot, out string? loadedFrom)
    {
        loadedFrom = null;
        string? ghostDir = Path.GetDirectoryName(ghostFilePath);
        string?[] candidates =
        [
            !string.IsNullOrWhiteSpace(ghostDir) ? Path.Combine(ghostDir, "valid_card_ids.json") : null,
            !string.IsNullOrWhiteSpace(dataRoot) ? Path.Combine(dataRoot, "valid_card_ids.json") : null,
        ];

        string? matchedPath = null;
        for (int i = 0; i < candidates.Length; i++)
        {
            string? cand = candidates[i];
            if (!string.IsNullOrWhiteSpace(cand) && File.Exists(cand))
            {
                matchedPath = cand;
                break;
            }
        }
        if (matchedPath == null)
            return null;

        try
        {
            using var fs = new FileStream(matchedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("valid_ids", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    string? s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        set.Add(s.Trim());
                }
            }
            if (set.Count == 0)
                return null;
            loadedFrom = matchedPath;
            return set.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PvpGhostPool][WARN] 加载同目录资产白名单失败 ({matchedPath}): {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 按 <c>(repo, _validCardIds)</c> 无锁缓存跨版本失配判定与合规物品/技能/槽位模板 ID 集合，
    /// 将 <see cref="IsGhostBoardCompliant"/> 在 <c>PickOpponent</c> 热路径上的耗时压降至 O(盘面卡数) 纳秒级（零全表扫描、零字符串分配）。
    /// </summary>
    private WhitelistComplianceCacheState GetOrBuildComplianceCache(GameDataRepository repo)
    {
        var active = _validCardIds;
        bool autoLoaded = _whitelistAutoLoaded;
        int cardsCount = repo.CardsById.Count;
        int alwaysCount = repo.AlwaysSpawnableItems.Count;

        var cached = _complianceCache;
        if (cached != null
            && ReferenceEquals(cached.Repo, repo)
            && ReferenceEquals(cached.ActiveWhitelist, active)
            && cached.WhitelistAutoLoaded == autoLoaded
            && cached.RepoCardsCount == cardsCount
            && cached.AlwaysSpawnableCount == alwaysCount)
        {
            return cached;
        }

        IReadOnlySet<string>? effective = ComputeEffectiveWhitelistUncached(repo, active, isAutoLoaded: autoLoaded);
        var okItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var okSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var okSockets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tpl in repo.CardsById.Values)
        {
            if (string.IsNullOrWhiteSpace(tpl.Id))
                continue;
            if (string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsBlockedOrPlaceholderGhostItemTemplate(tpl, isExemptCustomOrSandbox: false, effective, out _))
                    okItems.Add(tpl.Id);
            }
            else if (string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsBlockedGhostSkillTemplate(tpl, isExemptCustomOrSandbox: false, effective, out _))
                    okSkills.Add(tpl.Id);
            }
            else if (string.Equals(tpl.Type, "SocketEffect", StringComparison.OrdinalIgnoreCase))
            {
                okSockets.Add(tpl.Id);
            }
        }

        var next = new WhitelistComplianceCacheState
        {
            Repo = repo,
            ActiveWhitelist = active,
            WhitelistAutoLoaded = autoLoaded,
            RepoCardsCount = cardsCount,
            AlwaysSpawnableCount = alwaysCount,
            EffectiveWhitelist = effective,
            CompliantItemIds = okItems.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            CompliantSkillIds = okSkills.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            CompliantSocketEffectIds = okSockets.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        };
        _complianceCache = next;
        return next;
    }

    private static IReadOnlySet<string>? ComputeEffectiveWhitelistUncached(
        GameDataRepository? repo,
        IReadOnlySet<string>? active,
        bool isAutoLoaded)
    {
        if (active == null || active.Count == 0)
            return null;

        // 显式注入或小规模白名单严格生效；仅对自动加载的完整白名单做跨版本 DB 失配防误杀护栏
        if (isAutoLoaded && active.Count >= 100 && repo != null && repo.AlwaysSpawnableItems.Count >= 100)
        {
            int checkedCount = 0;
            int hitCount = 0;
            foreach (var tpl in repo.AlwaysSpawnableItems)
            {
                if (tpl.IsCustomModCard || GameDataRepository.IsSyntheticTestTemplate(tpl))
                    continue;
                checkedCount++;
                if (active.Contains(tpl.Id))
                    hitCount++;
            }
            if (checkedCount >= 100 && hitCount * 2 < checkedCount)
                return null;
        }

        return active;
    }

    /// <summary>
    /// 解析针对指定 <see cref="GameDataRepository"/> 实际应启用的资产白名单：
    /// 若自动加载的大规模白名单与当前运行的 GameData.db 严重失配（如玩家使用不同版本 DB 导致 &lt;50% Always 物品命中），
    /// 自动降级为仅按 DB 存在性 + ArtKey 占位/调试拦截，避免误杀全池（与 CardPool.AuditAndGuardWhitelistMismatch 同构）。
    /// </summary>
    private IReadOnlySet<string>? ResolveEffectiveWhitelist(
        GameDataRepository? repo,
        IReadOnlySet<string>? overrideWhitelist,
        bool enforceWhitelist)
    {
        if (!enforceWhitelist)
            return null;

        if (overrideWhitelist != null)
            return overrideWhitelist.Count > 0 ? overrideWhitelist : null;

        if (_validCardIds == null || _validCardIds.Count == 0)
            return null;

        if (repo != null)
            return GetOrBuildComplianceCache(repo).EffectiveWhitelist;

        return _validCardIds;
    }

    /// <summary>关键词搜索索引与磁盘模板缓存当前是否常驻内存（便于监控与惰性回收测试）。</summary>
    public bool HasKeywordIndexCached => _keywordIndex != null || _diskKeywordCache != null;

    /// <summary>
    /// 惰性回收长时间未使用的关键词搜索索引与磁盘模板缓存（释放 ~8–12 MB 内存），下次搜索时自动按需重建。
    /// </summary>
    public bool PruneIdleKeywordIndex(TimeSpan maxIdle)
    {
        if (_keywordIndex == null && _diskKeywordCache == null)
            return false;

        long lastTicks = Volatile.Read(ref _keywordIndexLastAccessTicks);
        long nowTicks = Environment.TickCount64;
        if (lastTicks > 0 && nowTicks - lastTicks < (long)Math.Max(0, maxIdle.TotalMilliseconds))
            return false;

        lock (_keywordIndexLock)
        {
            if (_keywordIndexBuilding)
                return false;
            if (_keywordIndex == null && _diskKeywordCache == null)
                return false;

            lastTicks = Volatile.Read(ref _keywordIndexLastAccessTicks);
            if (lastTicks > 0 && Environment.TickCount64 - lastTicks < (long)Math.Max(0, maxIdle.TotalMilliseconds))
                return false;

            _keywordIndex = null;
            _diskKeywordCache = null;
            Volatile.Write(ref _keywordIndexLastAccessTicks, 0);
            return true;
        }
    }

    private SharedReadHandleState? GetOrOpenSharedReadHandle(string filePath)
    {
        if (_disposed || string.IsNullOrEmpty(filePath))
            return null;

        var current = _sharedReadHandle;
        if (current != null
            && string.Equals(current.Path, filePath, StringComparison.Ordinal)
            && !current.Handle.IsClosed
            && !current.Handle.IsInvalid)
        {
            return current;
        }

        lock (_sharedHandleLock)
        {
            if (_disposed)
                return null;

            current = _sharedReadHandle;
            if (current != null
                && string.Equals(current.Path, filePath, StringComparison.Ordinal)
                && !current.Handle.IsClosed
                && !current.Handle.IsInvalid)
            {
                return current;
            }

            if (!File.Exists(filePath))
                return null;

            SafeFileHandle? opened = null;
            try
            {
                opened = File.OpenHandle(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.RandomAccess);
                var next = new SharedReadHandleState { Path = filePath, Handle = opened };
                var prev = _sharedReadHandle;
                _sharedReadHandle = next;
                if (prev != null)
                {
                    try { prev.Handle.Dispose(); } catch { }
                }
                return next;
            }
            catch
            {
                try { opened?.Dispose(); } catch { }
                return null;
            }
        }
    }

    /// <summary>
    /// 复用单只读 <see cref="SafeFileHandle"/> 通过 <see cref="RandomAccess.Read"/> 无锁并发读取磁盘区间，
    /// 彻底消除 LRU miss 反复开关 OS 文件句柄的开销（通过 DangerousAddRef/Release 保证与 Dispose 竞态安全）。
    /// </summary>
    private bool TryReadDiskRange(long fileOffset, Span<byte> destination)
    {
        string? filePath = _sourceFilePath;
        if (string.IsNullOrEmpty(filePath))
            return false;

        var state = GetOrOpenSharedReadHandle(filePath);
        if (state == null)
            return false;

        bool addedRef = false;
        try
        {
            state.Handle.DangerousAddRef(ref addedRef);
            if (state.Handle.IsClosed || state.Handle.IsInvalid)
                return false;

            int totalRead = 0;
            while (totalRead < destination.Length)
            {
                int n = RandomAccess.Read(
                    state.Handle,
                    destination.Slice(totalRead),
                    fileOffset + totalRead);
                if (n <= 0) break;
                totalRead += n;
            }
            return totalRead == destination.Length;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (addedRef)
                state.Handle.DangerousRelease();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        SharedReadHandleState? prev;
        lock (_sharedHandleLock)
        {
            prev = _sharedReadHandle;
            _sharedReadHandle = null;
        }
        if (prev != null)
        {
            try { prev.Handle.Dispose(); } catch { }
        }
    }

    private static volatile string _activeGameDataHash = "";
    private static readonly GhostSanitizationAuditCollector RuntimeSanitizationAudit = new();
    private static int _runtimeFirstAuditLogged;

    public PvpGhostPool()
        : this(DefaultLruCacheCapacity)
    {
    }

    public PvpGhostPool(int lruCacheCapacity)
    {
        _lru = new BoundedGhostLruCache(lruCacheCapacity);
    }

    /// <summary>当前服务实例加载的 GameData.db 短 SHA-256 指纹（16 位小写十六进制；未知时为空串）。</summary>
    public string CurrentGameDataHash => _currentGameDataHash;

    /// <summary>进程级当前激活的 GameData.db 短指纹（供静态 ToPlayerState 2 参调用读取）。</summary>
    public static string ActiveGameDataHash => _activeGameDataHash;

    /// <summary>无尽模式 T0~T3 离线梯队索引与精选战斗技能库（未落盘时为空实例，平滑回退旧逻辑）。</summary>
    public EndlessTierIndex EndlessTiers { get; private set; } = new();

    /// <summary>注入当前运行期的底层 GameData.db 版本指纹（用于跨版本读时清洗判定与新录制镜像落库）。</summary>
    public void SetCurrentGameDataHash(string? hash)
    {
        string normalized = string.IsNullOrWhiteSpace(hash) ? "" : hash.Trim().ToLowerInvariant();
        _currentGameDataHash = normalized;
        _activeGameDataHash = normalized;
        Console.WriteLine($"[PvpGhostPool] GameDataHash={(string.IsNullOrEmpty(normalized) ? "<empty>" : normalized)}");
    }

    /// <summary>获取运行期累计的读时清洗审计汇总快照。</summary>
    public static GhostSanitizationAuditSummary GetRuntimeSanitizationAuditSummary()
        => RuntimeSanitizationAudit.BuildSummary();

    /// <summary>
    /// 在服务启动或审计测试中扫描池内全部旧版本罗盘锚点（real_compass_anchor）与跨版本已加载真人镜像，
    /// 直接按磁盘偏移只读扫描且不污染热点 LRU 缓存，输出按 (source, templateId, attr, reason) 聚合的清洗审计汇总。
    /// </summary>
    public GhostSanitizationAuditSummary RunStartupSanitizationAudit(GameDataRepository repo, bool logSummary = true)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var collector = new GhostSanitizationAuditCollector();
        var entries = _index.AllEntries;
        string currentHash = _currentGameDataHash;

        byte[]? rented = null;
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                GhostBoard? board = null;
                if (entry.InMemoryBoard != null)
                {
                    var mem = entry.InMemoryBoard;
                    bool needAudit = string.Equals(mem.Source, "real_compass_anchor", StringComparison.OrdinalIgnoreCase)
                        || (!IsExemptFromCrossVersionSanitization(mem.Source)
                            && mem.IsPlayerGhost
                            && !string.IsNullOrEmpty(currentHash)
                            && !string.Equals(mem.GameDataHash, currentHash, StringComparison.OrdinalIgnoreCase));
                    if (!needAudit) continue;
                    board = mem;
                }
                else if (entry.IsLegacyAnchor && entry.IsDiskBacked)
                {
                    if (rented == null || rented.Length < entry.ByteLength)
                    {
                        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
                        rented = ArrayPool<byte>.Shared.Rent(Math.Max(entry.ByteLength, 8192));
                    }
                    if (TryReadDiskRange(entry.FileOffset, rented.AsSpan(0, entry.ByteLength)))
                        board = ParseLineUtf8(rented.AsSpan(0, entry.ByteLength));
                }

                if (board != null)
                {
                    _ = ToPlayerState(board, repo, currentHash, collector);
                }
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }

        var summary = collector.BuildSummary();
        if (logSummary)
            Console.WriteLine(FormatSanitizationAuditSummary("startup_audit", summary));
        return summary;
    }

    /// <summary>将清洗审计汇总格式化为单行可读日志（ASCII 键名确保不同控制台代码页下清晰可读）。</summary>
    public static string FormatSanitizationAuditSummary(string stage, GhostSanitizationAuditSummary summary)
    {
        var reasonsPart = summary.CountsByReason.Count == 0
            ? "none"
            : string.Join(", ", summary.CountsByReason
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}={kv.Value}"));
        var topKeysPart = summary.CountsByKey.Count == 0
            ? "none"
            : string.Join("; ", summary.CountsByKey
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key.TemplateId, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .Select(kv => $"({kv.Key.Source},{kv.Key.TemplateId},{kv.Key.Attribute},{kv.Key.Reason})={kv.Value}"));
        return $"[PvpGhostPool][SanitizeAudit] stage={stage} scannedBoards={summary.ScannedBoards} affectedBoards={summary.AffectedBoards} " +
               $"totalCleaned={summary.TotalCleanedEntries} uniqueKeys={summary.CountsByKey.Count} byReason={{{reasonsPart}}} top=[{topKeysPart}]";
    }

    public int Count => _index.TotalCount;
    public int PlayerGhostCount => _index.PlayerGhostCount;
    public int CustomRuleGhostCount => _index.CustomRuleGhostCount;
    public int DiskIndexedCount => _index.DiskIndexedCount;
    public int CachedMaterializedCount => _lru.Count;
    public int LruCapacity => _lru.Capacity;
    public long LruHitCount => _lru.HitCount;
    public long LruMissCount => _lru.MissCount;

    public static PvpGhostPool Load(string dataRoot)
    {
        var pool = new PvpGhostPool();
        string? path = ResolvePath(dataRoot);
        // 即使静态镜像库缺失，也始终尝试初始化无尽梯队与精选战斗技能索引（endless_combat_skills.json）
        pool.EndlessTiers = EndlessTierIndex.LoadFromDataDirectory(dataRoot, path, verifyFingerprintSync: false);
        if (path == null || !File.Exists(path))
        {
            Console.WriteLine("[PvpGhostPool] ghost_pool_balanced.jsonl not found; using dynamic fallback");
            return pool;
        }

        pool._sourceFilePath = path;
        var autoWhitelist = TryLoadSiblingAssetWhitelist(path, dataRoot, out string? wlPath);
        if (autoWhitelist is { Count: > 0 })
        {
            pool._validCardIds = autoWhitelist;
            pool._validCardGuids = BuildValidCardGuids(autoWhitelist);
            pool._whitelistAutoLoaded = true;
            pool._whitelistLoadedFrom = wlPath;
        }
        int rawLines = 0;
        int droppedDirty = 0;
        int droppedAssetWhitelist = 0;

        // Wave 4A #7：单遍 FileStream 字节扫描 + 零堆分配 Utf8JsonReader，按精确 (FileOffset, ByteLength) 建轻量索引，
        // 彻底避免全量留存 29,555 个 GhostBoard/GhostItem/Dictionary 对象图（堆内存由 ~523MB 降至 <15MB，冷启 <0.5s）。
        var reusableItemCounts = new Dictionary<string, int>(16, StringComparer.OrdinalIgnoreCase);
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 256 * 1024, FileOptions.SequentialScan))
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                int buffered = 0;
                long bufStartOffset = 0;
                bool isFirstLine = true;

                while (true)
                {
                    if (buffered == buf.Length)
                    {
                        byte[] bigger = ArrayPool<byte>.Shared.Rent(buf.Length * 2);
                        Buffer.BlockCopy(buf, 0, bigger, 0, buffered);
                        ArrayPool<byte>.Shared.Return(buf);
                        buf = bigger;
                    }

                    int read = fs.Read(buf, buffered, buf.Length - buffered);
                    int total = buffered + read;
                    int pos = 0;

                    while (pos < total)
                    {
                        int nlRel = Array.IndexOf(buf, (byte)'\n', pos, total - pos);
                        if (nlRel < 0)
                        {
                            if (read > 0)
                                break; // 行跨缓冲边界，留待下轮续读
                            nlRel = total; // 文件尾最后一行无换行符
                        }

                        int lineStart = pos;
                        int lineEnd = nlRel;
                        if (lineEnd > lineStart && buf[lineEnd - 1] == (byte)'\r')
                            lineEnd--;

                        if (isFirstLine)
                        {
                            isFirstLine = false;
                            if (lineEnd - lineStart >= 3 && buf[lineStart] == 0xEF && buf[lineStart + 1] == 0xBB && buf[lineStart + 2] == 0xBF)
                                lineStart += 3;
                        }

                        while (lineStart < lineEnd && IsAsciiWhitespace(buf[lineStart])) lineStart++;
                        while (lineEnd > lineStart && IsAsciiWhitespace(buf[lineEnd - 1])) lineEnd--;

                        int lineLen = lineEnd - lineStart;
                        if (lineLen > 0)
                        {
                            rawLines++;
                            long lineOffset = bufStartOffset + lineStart;
                            var entry = TryIndexUtf8Line(
                                buf.AsSpan(lineStart, lineLen),
                                lineOffset,
                                lineLen,
                                reusableItemCounts,
                                pool._validCardIds,
                                pool._validCardGuids,
                                out bool rejectedByAssetWhitelist);
                            if (entry == null)
                            {
                                droppedDirty++;
                                if (rejectedByAssetWhitelist)
                                    droppedAssetWhitelist++;
                            }
                            else
                                pool.AddEntryUnlocked(entry);
                        }

                        pos = nlRel < total ? nlRel + 1 : total;
                    }

                    if (pos < total)
                    {
                        int remaining = total - pos;
                        Buffer.BlockCopy(buf, pos, buf, 0, remaining);
                        buffered = remaining;
                        bufStartOffset += pos;
                    }
                    else
                    {
                        buffered = 0;
                        bufStartOffset += total;
                    }

                    if (read == 0)
                        break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        pool.RebuildReadIndexUnlocked();
        Console.WriteLine(
            $"[PvpGhostPool] indexed {pool._all.Count}/{rawLines} clean ghost boards (dropped {droppedDirty} dirty/incomplete, " +
            $"assetWhitelistDropped={droppedAssetWhitelist}, whitelist={pool.ValidCardIdsCount}, disk-offset mode, LRU={pool._lru.Capacity}) " +
            $"from {path} ({pool._mutableBuckets.Count} partition-day buckets)");
        return pool;
    }

    private static bool IsAsciiWhitespace(byte b)
        => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';

    private static bool IsRealCommunitySource(string? source)
        => !string.IsNullOrEmpty(source)
        && (source.StartsWith("real_", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("bazaarplusplus", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("compass", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("bazaarhub", StringComparison.OrdinalIgnoreCase));

    private static byte EncodePowerBucket(string? powerBucket)
    {
        if (string.IsNullOrWhiteSpace(powerBucket)) return PowerBucketNormal;
        if (powerBucket.Equals("Strong", StringComparison.OrdinalIgnoreCase)) return PowerBucketStrong;
        if (powerBucket.Equals("Weak", StringComparison.OrdinalIgnoreCase)) return PowerBucketWeak;
        if (powerBucket.Equals("MetaBoss", StringComparison.OrdinalIgnoreCase)) return PowerBucketMetaBoss;
        return PowerBucketNormal;
    }

    private static bool TryEncodePowerBucket(string? powerBucket, out byte code)
    {
        if (string.IsNullOrWhiteSpace(powerBucket))
        {
            code = PowerBucketNormal;
            return false;
        }
        string s = powerBucket.Trim();
        if (s.Equals("Normal", StringComparison.OrdinalIgnoreCase)) { code = PowerBucketNormal; return true; }
        if (s.Equals("Strong", StringComparison.OrdinalIgnoreCase)) { code = PowerBucketStrong; return true; }
        if (s.Equals("Weak", StringComparison.OrdinalIgnoreCase)) { code = PowerBucketWeak; return true; }
        if (s.Equals("MetaBoss", StringComparison.OrdinalIgnoreCase)) { code = PowerBucketMetaBoss; return true; }
        code = PowerBucketNormal;
        return false;
    }

    private static byte EncodeHeroCode(string? hero)
    {
        if (string.IsNullOrWhiteSpace(hero)) return HeroCodeUnknown;
        string s = hero.Trim();
        if (s.Equals(HeroNames.Vanessa, StringComparison.OrdinalIgnoreCase)) return HeroCodeVanessa;
        if (s.Equals(HeroNames.Pygmalien, StringComparison.OrdinalIgnoreCase)) return HeroCodePygmalien;
        if (s.Equals(HeroNames.Dooley, StringComparison.OrdinalIgnoreCase)) return HeroCodeDooley;
        if (s.Equals(HeroNames.Mak, StringComparison.OrdinalIgnoreCase)) return HeroCodeMak;
        if (s.Equals(HeroNames.Jules, StringComparison.OrdinalIgnoreCase)) return HeroCodeJules;
        if (s.Equals(HeroNames.Stelle, StringComparison.OrdinalIgnoreCase)) return HeroCodeStelle;
        if (s.Equals(HeroNames.Karnok, StringComparison.OrdinalIgnoreCase)) return HeroCodeKarnok;
        if (s.Equals(HeroNames.Hero8, StringComparison.OrdinalIgnoreCase)) return HeroCodeHero8;
        return HeroCodeUnknown;
    }

    private static byte EncodeSourceCode(bool isPlayerGhost, string? source)
    {
        if (isPlayerGhost)
            return SourceCodePlayer;
        if (string.IsNullOrWhiteSpace(source))
            return SourceCodeUnknown;

        string s = source.Trim();
        if (IsRealCommunitySource(s) || s.Equals("community", StringComparison.OrdinalIgnoreCase))
            return SourceCodeCommunity;
        if (s.Equals("player", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("player_", StringComparison.OrdinalIgnoreCase))
            return SourceCodePlayer;
        if (s.Equals("ai", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("ai_", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("synthetic", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("selfplay", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("bot", StringComparison.OrdinalIgnoreCase)
            || s.Equals("fallback", StringComparison.OrdinalIgnoreCase))
            return SourceCodeAi;
        return SourceCodeUnknown;
    }

    private static bool TryEncodeSourceFilter(string? source, out byte code)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            code = SourceCodeUnknown;
            return false;
        }
        string s = source.Trim();
        if (s.Equals("community", StringComparison.OrdinalIgnoreCase)) { code = SourceCodeCommunity; return true; }
        if (s.Equals("player", StringComparison.OrdinalIgnoreCase)) { code = SourceCodePlayer; return true; }
        if (s.Equals("ai", StringComparison.OrdinalIgnoreCase)) { code = SourceCodeAi; return true; }
        code = SourceCodeUnknown;
        return false;
    }

    private static bool PropEquals(ref Utf8JsonReader reader, ReadOnlySpan<byte> camel, ReadOnlySpan<byte> pascal)
        => reader.ValueTextEquals(camel) || reader.ValueTextEquals(pascal);

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        int end = span.Length;
        while (start < end && IsAsciiWhitespace(span[start])) start++;
        while (end > start && IsAsciiWhitespace(span[end - 1])) end--;
        return span.Slice(start, end - start);
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca == cb) continue;
            if ((uint)(ca - 'A') <= ('Z' - 'A')) ca = (byte)(ca | 0x20);
            if ((uint)(cb - 'A') <= ('Z' - 'A')) cb = (byte)(cb | 0x20);
            if (ca != cb) return false;
        }
        return true;
    }

    private static bool AsciiStartsWithIgnoreCase(ReadOnlySpan<byte> span, ReadOnlySpan<byte> prefix)
        => span.Length >= prefix.Length && AsciiEqualsIgnoreCase(span.Slice(0, prefix.Length), prefix);

    private static byte EncodeHeroCodeUtf8(ReadOnlySpan<byte> raw)
    {
        var s = TrimAsciiWhitespace(raw);
        if (s.IsEmpty) return HeroCodeUnknown;
        if (AsciiEqualsIgnoreCase(s, "Vanessa"u8)) return HeroCodeVanessa;
        if (AsciiEqualsIgnoreCase(s, "Pygmalien"u8)) return HeroCodePygmalien;
        if (AsciiEqualsIgnoreCase(s, "Dooley"u8)) return HeroCodeDooley;
        if (AsciiEqualsIgnoreCase(s, "Mak"u8)) return HeroCodeMak;
        if (AsciiEqualsIgnoreCase(s, "Jules"u8)) return HeroCodeJules;
        if (AsciiEqualsIgnoreCase(s, "Stelle"u8)) return HeroCodeStelle;
        if (AsciiEqualsIgnoreCase(s, "Karnok"u8)) return HeroCodeKarnok;
        if (AsciiEqualsIgnoreCase(s, "Hero8"u8)) return HeroCodeHero8;
        return HeroCodeUnknown;
    }

    private static byte EncodePowerBucketUtf8(ReadOnlySpan<byte> raw)
    {
        var s = TrimAsciiWhitespace(raw);
        if (s.IsEmpty) return PowerBucketNormal;
        if (AsciiEqualsIgnoreCase(s, "Strong"u8)) return PowerBucketStrong;
        if (AsciiEqualsIgnoreCase(s, "Weak"u8)) return PowerBucketWeak;
        if (AsciiEqualsIgnoreCase(s, "MetaBoss"u8)) return PowerBucketMetaBoss;
        return PowerBucketNormal;
    }

    private static bool IsRealCommunitySourceUtf8(ReadOnlySpan<byte> s)
        => !s.IsEmpty
        && (AsciiStartsWithIgnoreCase(s, "real_"u8)
            || AsciiStartsWithIgnoreCase(s, "bazaarplusplus"u8)
            || AsciiStartsWithIgnoreCase(s, "compass"u8)
            || AsciiStartsWithIgnoreCase(s, "bazaarhub"u8));

    private static void ClassifySourceUtf8(
        ReadOnlySpan<byte> raw,
        out byte nonPlayerSourceCode,
        out bool isRealCommunity,
        out bool isSyntheticSelfplay,
        out bool isLegacyAnchor)
    {
        isRealCommunity = IsRealCommunitySourceUtf8(raw);
        isSyntheticSelfplay = AsciiEqualsIgnoreCase(raw, "synthetic_selfplay"u8);
        isLegacyAnchor = AsciiEqualsIgnoreCase(raw, "real_compass_anchor"u8);

        var s = TrimAsciiWhitespace(raw);
        if (s.IsEmpty)
        {
            nonPlayerSourceCode = SourceCodeUnknown;
            return;
        }
        if (IsRealCommunitySourceUtf8(s) || AsciiEqualsIgnoreCase(s, "community"u8))
        {
            nonPlayerSourceCode = SourceCodeCommunity;
            return;
        }
        if (AsciiEqualsIgnoreCase(s, "player"u8) || AsciiStartsWithIgnoreCase(s, "player_"u8))
        {
            nonPlayerSourceCode = SourceCodePlayer;
            return;
        }
        if (AsciiEqualsIgnoreCase(s, "ai"u8)
            || AsciiStartsWithIgnoreCase(s, "ai_"u8)
            || AsciiStartsWithIgnoreCase(s, "synthetic"u8)
            || AsciiStartsWithIgnoreCase(s, "selfplay"u8)
            || AsciiStartsWithIgnoreCase(s, "bot"u8)
            || AsciiEqualsIgnoreCase(s, "fallback"u8))
        {
            nonPlayerSourceCode = SourceCodeAi;
            return;
        }
        nonPlayerSourceCode = SourceCodeUnknown;
    }

    private static byte ClassifyPersonaUtf8(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) return 0;
        if (AsciiEqualsIgnoreCase(raw, "CluelessNewbie"u8)
            || AsciiEqualsIgnoreCase(raw, "GreedyBust"u8)
            || AsciiEqualsIgnoreCase(raw, "MessyHybrid"u8))
            return 1;
        if (AsciiEqualsIgnoreCase(raw, "Casual"u8))
            return 2;
        return 0;
    }

    private static bool IsTemplateAllowedByDiskWhitelist(
        ReadOnlySpan<byte> utf8Line,
        int tplStart,
        int tplLen,
        string? escapedTplId,
        FrozenSet<string> validCardIds,
        FrozenSet<Guid>? validCardGuids,
        bool allowVirtualHextechSkill)
    {
        // 零堆分配快路径：对 36 字节标准 ASCII GUID 直接 Utf8Parser 解析并查 FrozenSet<Guid>
        if (escapedTplId == null && tplStart >= 0 && tplLen > 0 && validCardGuids != null)
        {
            var trimmedSpan = TrimAsciiWhitespace(utf8Line.Slice(tplStart, tplLen));
            if (trimmedSpan.IsEmpty)
                return false;
            if (trimmedSpan.Length == 36
                && Utf8Parser.TryParse(trimmedSpan, out Guid parsedGuid, out int consumed, 'D')
                && consumed == 36)
            {
                if (validCardGuids.Contains(parsedGuid))
                    return true;
                if (!allowVirtualHextechSkill)
                    return false;
            }
        }

        string? tplId = escapedTplId ?? (tplStart >= 0 && tplLen > 0
            ? Encoding.UTF8.GetString(utf8Line.Slice(tplStart, tplLen))
            : null);
        if (string.IsNullOrWhiteSpace(tplId))
            return false;
        string trimmed = tplId.Trim();
        if (validCardIds.Contains(trimmed))
            return true;
        if (allowVirtualHextechSkill && HextechAugmentCatalog.TryGetVirtualSkillTemplate(trimmed) != null)
            return true;
        return false;
    }

    /// <summary>
    /// 零 JsonDocument 且近零字符串分配的 Utf8JsonReader 单遍行索引器：
    /// 100% 精确复现 IsCleanStaticGhostForLoad 清洗判定并产出极轻量的 GhostIndexEntry（全行仅 boardId 分配一次字符串）；
    /// 当提供 <paramref name="validCardIds"/> 时同步在加载期剔除含非白名单/缺失立绘模板的静态脏镜像。
    /// </summary>
    private static GhostIndexEntry? TryIndexUtf8Line(
        ReadOnlySpan<byte> utf8Line,
        long fileOffset,
        int byteLength,
        Dictionary<string, int> reusableItemCounts,
        FrozenSet<string>? validCardIds,
        FrozenSet<Guid>? validCardGuids,
        out bool rejectedByAssetWhitelist)
    {
        rejectedByAssetWhitelist = false;
        try
        {
            var reader = new Utf8JsonReader(utf8Line, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            string boardId = "";
            int day = 1;
            byte heroCode = HeroCodeVanessa;
            bool heroSupported = true;
            int level = 1;
            int healthMax = GameDefaults.StartingHealth;
            int wins = 0;
            byte pbCode = PowerBucketNormal;
            byte nonPlayerSourceCode = SourceCodeUnknown;
            bool rawIsRealCommunity = false;
            bool isSyntheticAi = false;
            bool isLegacyAnchor = false;
            bool isExemptSource = false;
            byte personaKind = 0;
            bool isPlayerGhost = false;
            bool isCustomRule = false;
            bool hasPartition = false;
            bool partitionIsStandard = false;
            bool partitionIsCustom = false;
            string? otherPartition = null;

            int itemCount = 0;
            int totalWidth = 0;
            bool allWidth1 = true;
            bool hasInvalidOrTripleItem = false;
            bool hasDisallowedAsset = false;
            int skillCount = 0;

            Span<int> seenTplStarts = stackalloc int[16];
            Span<int> seenTplLens = stackalloc int[16];
            Span<byte> seenTplCounts = stackalloc byte[16];

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                if (PropEquals(ref reader, "boardId"u8, "BoardId"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                        boardId = reader.GetString() ?? "";
                }
                else if (PropEquals(ref reader, "day"u8, "Day"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int d))
                        day = Math.Max(1, d);
                }
                else if (PropEquals(ref reader, "hero"u8, "Hero"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                        {
                            heroCode = EncodeHeroCodeUtf8(reader.ValueSpan);
                            heroSupported = heroCode != HeroCodeUnknown;
                        }
                        else
                        {
                            string h = reader.GetString() ?? "";
                            heroCode = EncodeHeroCode(h);
                            heroSupported = IsSupportedClientHero(h);
                        }
                    }
                }
                else if (PropEquals(ref reader, "level"u8, "Level"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int lv))
                        level = lv;
                }
                else if (PropEquals(ref reader, "healthMax"u8, "HealthMax"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int hp))
                        healthMax = Math.Max(100, hp);
                }
                else if (PropEquals(ref reader, "wins"u8, "Wins"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int w))
                        wins = w;
                }
                else if (PropEquals(ref reader, "powerBucket"u8, "PowerBucket"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        pbCode = (!reader.HasValueSequence && !reader.ValueIsEscaped)
                            ? EncodePowerBucketUtf8(reader.ValueSpan)
                            : EncodePowerBucket(reader.GetString());
                    }
                }
                else if (PropEquals(ref reader, "source"u8, "Source"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                        {
                            var srcSpan = reader.ValueSpan;
                            ClassifySourceUtf8(srcSpan, out nonPlayerSourceCode, out rawIsRealCommunity, out isSyntheticAi, out isLegacyAnchor);
                            isExemptSource = AsciiEqualsIgnoreCase(srcSpan, "custom"u8) || AsciiEqualsIgnoreCase(srcSpan, "sandbox"u8);
                        }
                        else
                        {
                            string src = reader.GetString() ?? "";
                            rawIsRealCommunity = IsRealCommunitySource(src);
                            isSyntheticAi = string.Equals(src, "synthetic_selfplay", StringComparison.OrdinalIgnoreCase);
                            isLegacyAnchor = string.Equals(src, "real_compass_anchor", StringComparison.OrdinalIgnoreCase);
                            isExemptSource = IsExemptFromCrossVersionSanitization(src);
                            nonPlayerSourceCode = EncodeSourceCode(isPlayerGhost: false, src);
                        }
                    }
                }
                else if (PropEquals(ref reader, "persona"u8, "Persona"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                        {
                            personaKind = ClassifyPersonaUtf8(reader.ValueSpan);
                        }
                        else
                        {
                            string p = reader.GetString() ?? "";
                            if (string.Equals(p, "CluelessNewbie", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(p, "GreedyBust", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(p, "MessyHybrid", StringComparison.OrdinalIgnoreCase))
                                personaKind = 1;
                            else if (string.Equals(p, "Casual", StringComparison.OrdinalIgnoreCase))
                                personaKind = 2;
                            else
                                personaKind = 0;
                        }
                    }
                }
                else if (PropEquals(ref reader, "isPlayerGhost"u8, "IsPlayerGhost"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                        isPlayerGhost = reader.GetBoolean();
                }
                else if (PropEquals(ref reader, "isCustomRule"u8, "IsCustomRule"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                        isCustomRule = reader.GetBoolean();
                }
                else if (PropEquals(ref reader, "poolPartition"u8, "PoolPartition"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                        {
                            var trimmed = TrimAsciiWhitespace(reader.ValueSpan);
                            if (trimmed.IsEmpty)
                            {
                                hasPartition = false;
                            }
                            else if (AsciiEqualsIgnoreCase(trimmed, "standard"u8))
                            {
                                hasPartition = true;
                                partitionIsStandard = true;
                                partitionIsCustom = false;
                                otherPartition = null;
                            }
                            else if (AsciiEqualsIgnoreCase(trimmed, "custom"u8))
                            {
                                hasPartition = true;
                                partitionIsStandard = false;
                                partitionIsCustom = true;
                                otherPartition = null;
                            }
                            else
                            {
                                hasPartition = true;
                                partitionIsStandard = false;
                                partitionIsCustom = false;
                                otherPartition = Encoding.UTF8.GetString(trimmed).ToLowerInvariant();
                            }
                        }
                        else
                        {
                            string? rawPart = reader.GetString();
                            if (!string.IsNullOrWhiteSpace(rawPart))
                            {
                                string norm = rawPart.Trim().ToLowerInvariant();
                                hasPartition = true;
                                partitionIsStandard = string.Equals(norm, StandardPartition, StringComparison.Ordinal);
                                partitionIsCustom = string.Equals(norm, "custom", StringComparison.Ordinal);
                                otherPartition = (partitionIsStandard || partitionIsCustom) ? null : norm;
                            }
                        }
                    }
                }
                else if (PropEquals(ref reader, "items"u8, "Items"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        int seenUnique = 0;
                        bool overflowToDict = false;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                reader.Skip();
                                continue;
                            }
                            int itemWidth = 1;
                            bool hasTpl = false;
                            int tplStart = -1;
                            int tplLen = 0;
                            string? escapedTplId = null;

                            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                            {
                                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                                if (PropEquals(ref reader, "width"u8, "Width"u8))
                                {
                                    reader.Read();
                                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int iw))
                                        itemWidth = iw;
                                }
                                else if (PropEquals(ref reader, "templateId"u8, "TemplateId"u8))
                                {
                                    reader.Read();
                                    if (reader.TokenType == JsonTokenType.String)
                                    {
                                        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                                        {
                                            var val = reader.ValueSpan;
                                            int startIdx = (int)reader.TokenStartIndex + 1;
                                            if (startIdx >= 0 && startIdx + val.Length <= utf8Line.Length && utf8Line.Slice(startIdx, val.Length).SequenceEqual(val))
                                            {
                                                hasTpl = true;
                                                tplStart = startIdx;
                                                tplLen = val.Length;
                                                escapedTplId = null;
                                            }
                                            else
                                            {
                                                escapedTplId = reader.GetString();
                                                hasTpl = true;
                                                tplStart = -1;
                                            }
                                        }
                                        else
                                        {
                                            escapedTplId = reader.GetString();
                                            hasTpl = true;
                                            tplStart = -1;
                                        }
                                    }
                                }
                                else
                                {
                                    reader.Read();
                                    reader.Skip();
                                }
                            }
                            itemCount++;
                            int clampedW = Math.Clamp(itemWidth, 1, 3);
                            totalWidth += clampedW;
                            if (clampedW != 1) allWidth1 = false;

                            if (!hasTpl)
                            {
                                hasInvalidOrTripleItem = true;
                            }
                            else
                            {
                                if (validCardIds != null && !hasDisallowedAsset
                                    && !IsTemplateAllowedByDiskWhitelist(utf8Line, tplStart, tplLen, escapedTplId, validCardIds, validCardGuids, allowVirtualHextechSkill: false))
                                {
                                    hasDisallowedAsset = true;
                                }

                                if (tplStart >= 0 && !overflowToDict)
                                {
                                    var tplSpan = utf8Line.Slice(tplStart, tplLen);
                                    if (TrimAsciiWhitespace(tplSpan).IsEmpty)
                                    {
                                        hasInvalidOrTripleItem = true;
                                    }
                                    else
                                    {
                                        int matchedIdx = -1;
                                        for (int k = 0; k < seenUnique; k++)
                                        {
                                            if (AsciiEqualsIgnoreCase(utf8Line.Slice(seenTplStarts[k], seenTplLens[k]), tplSpan))
                                            {
                                                matchedIdx = k;
                                                break;
                                            }
                                        }
                                        if (matchedIdx >= 0)
                                        {
                                            byte nextCnt = (byte)(seenTplCounts[matchedIdx] + 1);
                                            seenTplCounts[matchedIdx] = nextCnt;
                                            if (nextCnt >= 3) hasInvalidOrTripleItem = true;
                                        }
                                        else if (seenUnique < 16)
                                        {
                                            seenTplStarts[seenUnique] = tplStart;
                                            seenTplLens[seenUnique] = tplLen;
                                            seenTplCounts[seenUnique] = 1;
                                            seenUnique++;
                                        }
                                        else
                                        {
                                            overflowToDict = true;
                                            reusableItemCounts.Clear();
                                            for (int k = 0; k < seenUnique; k++)
                                            {
                                                string prevKey = Encoding.UTF8.GetString(utf8Line.Slice(seenTplStarts[k], seenTplLens[k]));
                                                reusableItemCounts[prevKey] = seenTplCounts[k];
                                            }
                                            string curKey = Encoding.UTF8.GetString(tplSpan);
                                            int cnt = reusableItemCounts.GetValueOrDefault(curKey, 0) + 1;
                                            reusableItemCounts[curKey] = cnt;
                                            if (cnt >= 3) hasInvalidOrTripleItem = true;
                                        }
                                    }
                                }
                                else
                                {
                                    if (!overflowToDict)
                                    {
                                        overflowToDict = true;
                                        reusableItemCounts.Clear();
                                        for (int k = 0; k < seenUnique; k++)
                                        {
                                            string prevKey = Encoding.UTF8.GetString(utf8Line.Slice(seenTplStarts[k], seenTplLens[k]));
                                            reusableItemCounts[prevKey] = seenTplCounts[k];
                                        }
                                    }
                                    string? tplId = escapedTplId ?? (tplStart >= 0 ? Encoding.UTF8.GetString(utf8Line.Slice(tplStart, tplLen)) : null);
                                    if (string.IsNullOrWhiteSpace(tplId))
                                    {
                                        hasInvalidOrTripleItem = true;
                                    }
                                    else
                                    {
                                        int cnt = reusableItemCounts.GetValueOrDefault(tplId, 0) + 1;
                                        reusableItemCounts[tplId] = cnt;
                                        if (cnt >= 3) hasInvalidOrTripleItem = true;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (PropEquals(ref reader, "skills"u8, "Skills"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            skillCount++;
                            if (validCardIds == null || hasDisallowedAsset || reader.TokenType != JsonTokenType.StartObject)
                            {
                                reader.Skip();
                                continue;
                            }
                            bool hasSkTpl = false;
                            int skTplStart = -1;
                            int skTplLen = 0;
                            string? skEscapedTplId = null;
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                            {
                                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                                if (PropEquals(ref reader, "templateId"u8, "TemplateId"u8))
                                {
                                    reader.Read();
                                    if (reader.TokenType == JsonTokenType.String)
                                    {
                                        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                                        {
                                            var val = reader.ValueSpan;
                                            int startIdx = (int)reader.TokenStartIndex + 1;
                                            if (startIdx >= 0 && startIdx + val.Length <= utf8Line.Length && utf8Line.Slice(startIdx, val.Length).SequenceEqual(val))
                                            {
                                                hasSkTpl = true;
                                                skTplStart = startIdx;
                                                skTplLen = val.Length;
                                            }
                                            else
                                            {
                                                skEscapedTplId = reader.GetString();
                                                hasSkTpl = true;
                                            }
                                        }
                                        else
                                        {
                                            skEscapedTplId = reader.GetString();
                                            hasSkTpl = true;
                                        }
                                    }
                                }
                                else
                                {
                                    reader.Read();
                                    reader.Skip();
                                }
                            }
                            if (!hasSkTpl || !IsTemplateAllowedByDiskWhitelist(utf8Line, skTplStart, skTplLen, skEscapedTplId, validCardIds, validCardGuids, allowVirtualHextechSkill: true))
                                hasDisallowedAsset = true;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            // 100% 等价复现 IsCleanStaticGhostForLoad 清洗规则 + 资产白名单守卫
            if (itemCount == 0 || hasInvalidOrTripleItem) return null;
            if (hasDisallowedAsset && !isCustomRule && !isExemptSource)
            {
                rejectedByAssetWhitelist = true;
                return null;
            }
            var (minHp, maxHp, maxLv) = GetSaneBoundsForDay(day);
            int effectiveMinHp = isPlayerGhost ? Math.Min(100, minHp) : minHp;
            int effectiveMaxHp = (isPlayerGhost && day == 1) ? 550 : maxHp;
            int effectiveMaxLv = (isPlayerGhost && day == 1) ? 2 : maxLv;
            if (healthMax < effectiveMinHp || healthMax > effectiveMaxHp || level < 1 || level > effectiveMaxLv)
                return null;
            if (!heroSupported) return null;
            if (personaKind == 1 || (personaKind == 2 && day >= 4))
                return null;

            if (isSyntheticAi)
            {
                if (day >= 3 && level < day) return null;
                if (day >= 4 && skillCount == 0) return null;
                if (day >= 5 && itemCount >= 8 && allWidth1) return null;
            }

            bool widthOk = day switch
            {
                <= 1 => level <= 2 && healthMax <= 550 && totalWidth >= 2,
                2 => totalWidth >= 4,
                3 => totalWidth >= 5,
                4 => totalWidth >= 6,
                _ => totalWidth >= 8,
            };
            if (!widthOk) return null;

            string normPartition;
            if (!hasPartition || partitionIsStandard)
                normPartition = isCustomRule ? "custom" : StandardPartition;
            else if (partitionIsCustom)
                normPartition = "custom";
            else
                normPartition = otherPartition!;

            var flags = GhostEntryFlags.None;
            if (isPlayerGhost) flags |= GhostEntryFlags.IsPlayerGhost;
            if (isCustomRule) flags |= GhostEntryFlags.IsCustomRule;
            if (!isPlayerGhost && rawIsRealCommunity) flags |= GhostEntryFlags.IsRealCommunityGhost;
            if (day >= 4 && totalWidth >= 10) flags |= GhostEntryFlags.IsFull10Slots;
            if (pbCode is PowerBucketStrong or PowerBucketMetaBoss) flags |= GhostEntryFlags.IsHighPower;
            if (isLegacyAnchor) flags |= GhostEntryFlags.IsLegacyAnchor;

            return new GhostIndexEntry
            {
                BoardId = boardId,
                Partition = normPartition,
                FileOffset = fileOffset,
                ByteLength = byteLength,
                HealthMax = healthMax,
                Day = (ushort)Math.Clamp(day, 1, 99),
                Level = (byte)Math.Clamp(level, 1, byte.MaxValue),
                Wins = (byte)Math.Clamp(wins, 0, byte.MaxValue),
                PowerBucketCode = pbCode,
                HeroCode = heroCode,
                SourceCode = isPlayerGhost ? SourceCodePlayer : nonPlayerSourceCode,
                Flags = flags,
                InMemoryBoard = null,
            };
        }
        catch
        {
            return null;
        }
    }

    private static GhostIndexEntry CreateInMemoryEntry(GhostBoard board)
    {
        int clampedDay = Math.Clamp(board.Day, 1, 99);
        string partition = NormalizePartition(board.PoolPartition, board.IsCustomRule);
        if (string.Equals(partition, StandardPartition, StringComparison.Ordinal))
            partition = StandardPartition;

        byte pbCode = EncodePowerBucket(board.PowerBucket);
        var flags = GhostEntryFlags.None;
        if (board.IsPlayerGhost) flags |= GhostEntryFlags.IsPlayerGhost;
        if (board.IsCustomRule) flags |= GhostEntryFlags.IsCustomRule;
        if (board.IsRealCommunityGhost) flags |= GhostEntryFlags.IsRealCommunityGhost;
        if (clampedDay >= 4 && GetTotalSlotWidth(board, null) >= 10) flags |= GhostEntryFlags.IsFull10Slots;
        if (pbCode is PowerBucketStrong or PowerBucketMetaBoss) flags |= GhostEntryFlags.IsHighPower;
        if (string.Equals(board.Source, "real_compass_anchor", StringComparison.OrdinalIgnoreCase)) flags |= GhostEntryFlags.IsLegacyAnchor;

        string normAccount = Persistence.NormalizeGhostAccountId(board.AccountId);
        string normRunId = !string.IsNullOrWhiteSpace(board.SourceRunId)
            ? board.SourceRunId.Trim()
            : Persistence.TryExtractRunIdFromGhostBoardId(board.BoardId);
        long recordedTicks = board.RecordedAtUtc > DateTime.MinValue
            ? (board.RecordedAtUtc.Kind == DateTimeKind.Utc ? board.RecordedAtUtc : board.RecordedAtUtc.ToUniversalTime()).Ticks
            : 0L;

        return new GhostIndexEntry
        {
            BoardId = board.BoardId ?? "",
            Partition = partition,
            FileOffset = -1,
            ByteLength = 0,
            HealthMax = board.HealthMax,
            Day = (ushort)clampedDay,
            Level = (byte)Math.Clamp(board.Level, 1, byte.MaxValue),
            Wins = (byte)Math.Clamp(board.Wins, 0, byte.MaxValue),
            PowerBucketCode = pbCode,
            HeroCode = EncodeHeroCode(board.Hero),
            SourceCode = EncodeSourceCode(board.IsPlayerGhost, board.Source),
            Flags = flags,
            InMemoryBoard = board,
            AccountId = string.IsNullOrEmpty(normAccount) ? null : normAccount,
            SourceRunId = string.IsNullOrEmpty(normRunId) ? null : normRunId,
            RecordedAtUtcTicks = recordedTicks,
        };
    }

    private GhostBoard? MaterializeEntry(GhostIndexEntry entry)
    {
        if (entry.InMemoryBoard != null)
            return entry.InMemoryBoard;
        if (!entry.IsDiskBacked)
            return null;

        if (_lru.TryGet(entry.FileOffset, out var cached) && cached != null)
            return cached;

        var board = MaterializeEntryNoCache(entry);
        if (board != null)
            _lru.Put(entry.FileOffset, board);
        return board;
    }

    /// <summary>
    /// 按磁盘偏移或内存引用实体化单条镜像盘面，但不读写热点 LRU 缓存（供编排台搜索与单条预览复用，避免污染战斗热缓存）。
    /// </summary>
    private GhostBoard? MaterializeEntryNoCache(GhostIndexEntry entry)
    {
        if (entry.InMemoryBoard != null)
            return entry.InMemoryBoard;
        if (!entry.IsDiskBacked)
            return null;

        byte[] rented = ArrayPool<byte>.Shared.Rent(entry.ByteLength);
        try
        {
            if (!TryReadDiskRange(entry.FileOffset, rented.AsSpan(0, entry.ByteLength)))
                return null;

            return ParseLineUtf8(rented.AsSpan(0, entry.ByteLength));
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>按 BoardId O(1) 查询单条镜像盘面（包含磁盘静态池与内存真人镜像），读取时不污染战斗 LRU 缓存。</summary>
    public GhostBoard? GetGhostById(string boardId)
        => GetGhostById(boardId, effectiveRepo: null);

    /// <summary>按 BoardId O(1) 查询单条镜像盘面，可选按 <paramref name="effectiveRepo"/> 补齐缺失的物品/技能中英文名（不污染 LRU）。</summary>
    public GhostBoard? GetGhostById(string boardId, GameDataRepository? effectiveRepo)
    {
        if (string.IsNullOrWhiteSpace(boardId))
            return null;

        var snap = _index;
        if (!snap.TryGetByBoardId(boardId.Trim(), out var entry))
            return null;

        var board = MaterializeEntryNoCache(entry);
        if (board == null)
            return null;

        return EnrichBoardNamesIfNeeded(board, effectiveRepo);
    }

    /// <summary>
    /// 在内存索引快照上按多维条件搜索 PvP 镜像池（支持懒加载物品/技能关键词索引、可选 Mod 过滤、不污染战斗 LRU 缓存）。
    /// 每页上限 20 条，总命中上限 500 条（超限时 <see cref="GhostPoolSearchResult.Truncated"/> 为 true）。
    /// </summary>
    public GhostPoolSearchResult SearchGhosts(
        GhostPoolSearchRequest req,
        GameDataRepository? effectiveRepo = null,
        IReadOnlySet<string>? allowedModIds = null,
        Func<string, string?>? resolveTemplateModId = null)
    {
        req ??= new GhostPoolSearchRequest();
        const int MaxSearchResults = 500;
        int page = Math.Max(1, req.Page);
        int pageSize = req.PageSize <= 0 ? 20 : Math.Min(req.PageSize, 20);

        GhostPoolSearchResult EmptyResult(bool indexBuilding = false) => new()
        {
            Total = 0,
            Page = page,
            PageSize = pageSize,
            Truncated = false,
            IndexBuilding = indexBuilding,
            Items = new List<GhostBoard>(),
        };

        var snap = _index;
        if (snap.TotalCount == 0)
            return EmptyResult();

        int? dayFilter = req.Day;
        if (dayFilter.HasValue && dayFilter.Value <= 0)
            return EmptyResult();

        byte heroFilter = HeroCodeUnknown;
        if (!string.IsNullOrWhiteSpace(req.Hero))
        {
            heroFilter = EncodeHeroCode(req.Hero);
            if (heroFilter == HeroCodeUnknown)
                return EmptyResult();
        }

        byte? powerFilter = null;
        if (!string.IsNullOrWhiteSpace(req.PowerBucket))
        {
            if (!TryEncodePowerBucket(req.PowerBucket, out byte pb))
                return EmptyResult();
            powerFilter = pb;
        }

        byte? sourceFilter = null;
        if (!string.IsNullOrWhiteSpace(req.Source))
        {
            if (!TryEncodeSourceFilter(req.Source, out byte sc))
                return EmptyResult();
            sourceFilter = sc;
        }

        string? partitionFilter = string.IsNullOrWhiteSpace(req.Partition)
            ? null
            : req.Partition.Trim().ToLowerInvariant();

        int? hpMin = req.HpMin;
        int? hpMax = req.HpMax;
        if (hpMin.HasValue && hpMax.HasValue && hpMin.Value > hpMax.Value)
            return EmptyResult();

        int? levelMin = req.LevelMin;
        int? levelMax = req.LevelMax;
        if (levelMin.HasValue && levelMax.HasValue && levelMin.Value > levelMax.Value)
            return EmptyResult();

        string? keyword = string.IsNullOrWhiteSpace(req.Keyword) ? null : req.Keyword.Trim();
        KeywordIndexData? kwIndex = null;
        HashSet<int>? matchedTemplateCodes = null;
        int singleMatchedCode = -1;

        if (keyword != null)
        {
            if (!TryGetOrStartKeywordIndex(snap, out kwIndex) || kwIndex == null)
                return EmptyResult(indexBuilding: true);

            matchedTemplateCodes = ResolveMatchedTemplateCodes(kwIndex, keyword, effectiveRepo, out singleMatchedCode);
            if (matchedTemplateCodes.Count == 0)
                return EmptyResult();
        }

        bool hasModFilter = allowedModIds != null && resolveTemplateModId != null;
        Dictionary<string, bool>? templateAllowedCache = hasModFilter
            ? new Dictionary<string, bool>(64, StringComparer.Ordinal)
            : null;

        bool IsTemplateAllowedCached(string? templateId)
        {
            if (string.IsNullOrWhiteSpace(templateId))
                return true;
            if (templateAllowedCache!.TryGetValue(templateId, out bool cached))
                return cached;
            bool allowed = IsTemplateAllowedByMods(templateId, allowedModIds!, resolveTemplateModId!);
            templateAllowedCache[templateId] = allowed;
            return allowed;
        }

        bool IsBoardAllowedCached(GhostBoard board)
        {
            if (board.Items != null)
            {
                for (int j = 0; j < board.Items.Count; j++)
                {
                    if (!IsTemplateAllowedCached(board.Items[j]?.TemplateId))
                        return false;
                }
            }
            if (board.Skills != null)
            {
                for (int j = 0; j < board.Skills.Count; j++)
                {
                    if (!IsTemplateAllowedCached(board.Skills[j]?.TemplateId))
                        return false;
                }
            }
            if (board.SocketEffects != null)
            {
                for (int j = 0; j < board.SocketEffects.Count; j++)
                {
                    if (!IsTemplateAllowedCached(board.SocketEffects[j]?.TemplateId))
                        return false;
                }
            }
            return true;
        }

        KeywordIndexData? modFilterKwIndex = null;
        HashSet<int>? disallowedTemplateCodes = null;
        int singleDisallowedCode = -1;

        if (hasModFilter)
        {
            var existingKw = kwIndex ?? TryGetReadyKeywordIndexWithoutDiskScan(snap);
            // 大磁盘池（>256 盘面）启用 Mod 过滤且关键词索引未就绪时，走后台单飞顺序扫描建索引，
            // 绝不在 HTTP 请求线程同步随机读全盘 48,381 行！
            if (existingKw == null && snap.DiskIndexedCount > 256)
            {
                if (!TryGetOrStartKeywordIndex(snap, out existingKw) || existingKw == null)
                    return EmptyResult(indexBuilding: true);
            }
            if (existingKw != null && ReferenceEquals(existingKw.BoundSnapshot, snap))
            {
                modFilterKwIndex = existingKw;
                foreach (var (tid, code) in existingKw.TemplateToCode)
                {
                    if (!IsTemplateAllowedCached(tid))
                    {
                        disallowedTemplateCodes ??= new HashSet<int>();
                        disallowedTemplateCodes.Add(code);
                    }
                }
                if (disallowedTemplateCodes is { Count: 1 })
                {
                    foreach (int c in disallowedTemplateCodes)
                        singleDisallowedCode = c;
                }
            }
        }

        var allEntries = snap.AllEntries;
        int skip = (page - 1) * pageSize;
        var pageEntries = new List<GhostIndexEntry>(pageSize);
        List<GhostBoard>? preMaterializedPage = null;
        int matchedCount = 0;
        bool truncated = false;

        // 仅小型磁盘测试池（<=256 行）且无关键词索引时复用共享只读 SafeFileHandle 直检磁盘行模板（不写 LRU、不重复开关句柄）
        bool needDiskModCheck = hasModFilter && modFilterKwIndex == null && snap.DiskIndexedCount > 0;
        Func<string?, bool>? isTemplateAllowedDelegate = needDiskModCheck ? IsTemplateAllowedCached : null;
        byte[]? diskModBuf = null;

        try
        {
            for (int i = 0; i < allEntries.Length; i++)
            {
                var e = allEntries[i];
                if (dayFilter.HasValue && e.Day != dayFilter.Value) continue;
                if (heroFilter != HeroCodeUnknown && e.HeroCode != heroFilter) continue;
                if (powerFilter.HasValue && e.PowerBucketCode != powerFilter.Value) continue;
                if (sourceFilter.HasValue && e.SourceCode != sourceFilter.Value) continue;
                if (partitionFilter != null && !string.Equals(e.Partition, partitionFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (hpMin.HasValue && e.HealthMax < hpMin.Value) continue;
                if (hpMax.HasValue && e.HealthMax > hpMax.Value) continue;
                if (levelMin.HasValue && e.Level < levelMin.Value) continue;
                if (levelMax.HasValue && e.Level > levelMax.Value) continue;

                if (matchedTemplateCodes != null)
                {
                    var codes = kwIndex!.EntryTemplateCodes[i];
                    if (!HasAnyTemplateCode(codes, matchedTemplateCodes, singleMatchedCode))
                        continue;
                }

                GhostBoard? preParsedDiskBoard = null;

                if (hasModFilter)
                {
                    if (e.InMemoryBoard != null)
                    {
                        if (!IsBoardAllowedCached(e.InMemoryBoard))
                            continue;
                    }
                    else if (modFilterKwIndex != null)
                    {
                        if (disallowedTemplateCodes is { Count: > 0 })
                        {
                            var codes = modFilterKwIndex.EntryTemplateCodes[i];
                            if (HasAnyTemplateCode(codes, disallowedTemplateCodes, singleDisallowedCode))
                                continue;
                        }
                    }
                    else if (e.IsDiskBacked)
                    {
                        if (diskModBuf == null || diskModBuf.Length < e.ByteLength)
                        {
                            if (diskModBuf != null)
                                ArrayPool<byte>.Shared.Return(diskModBuf);
                            diskModBuf = ArrayPool<byte>.Shared.Rent(Math.Max(e.ByteLength, 8192));
                        }

                        if (!TryReadDiskRange(e.FileOffset, diskModBuf.AsSpan(0, e.ByteLength)))
                            continue;

                        ReadOnlySpan<byte> lineSpan = diskModBuf.AsSpan(0, e.ByteLength);
                        if (!IsUtf8LineAllowedByMods(lineSpan, isTemplateAllowedDelegate!))
                            continue;

                        if (matchedCount < MaxSearchResults
                            && matchedCount >= skip
                            && (preMaterializedPage?.Count ?? 0) < pageSize)
                        {
                            preParsedDiskBoard = ParseLineUtf8(lineSpan);
                            if (preParsedDiskBoard == null)
                                continue;
                        }
                    }
                    else
                    {
                        continue;
                    }
                }

                if (matchedCount >= MaxSearchResults)
                {
                    truncated = true;
                    break;
                }

                if (matchedCount >= skip)
                {
                    if (needDiskModCheck)
                    {
                        preMaterializedPage ??= new List<GhostBoard>(pageSize);
                        if (preMaterializedPage.Count < pageSize)
                        {
                            var readyBoard = preParsedDiskBoard ?? e.InMemoryBoard;
                            if (readyBoard != null)
                                preMaterializedPage.Add(EnrichBoardNamesIfNeeded(readyBoard, effectiveRepo));
                        }
                    }
                    else if (pageEntries.Count < pageSize)
                    {
                        pageEntries.Add(e);
                    }
                }

                matchedCount++;
            }
        }
        finally
        {
            if (diskModBuf != null)
                ArrayPool<byte>.Shared.Return(diskModBuf);
        }

        List<GhostBoard> items;
        if (needDiskModCheck)
        {
            items = preMaterializedPage ?? new List<GhostBoard>();
        }
        else
        {
            items = new List<GhostBoard>(pageEntries.Count);
            for (int i = 0; i < pageEntries.Count; i++)
            {
                var board = MaterializeEntryNoCache(pageEntries[i]);
                if (board == null)
                    continue;
                if (hasModFilter && !IsBoardAllowedCached(board))
                    continue;
                items.Add(EnrichBoardNamesIfNeeded(board, effectiveRepo));
            }
        }

        return new GhostPoolSearchResult
        {
            Total = matchedCount,
            Page = page,
            PageSize = pageSize,
            Truncated = truncated,
            IndexBuilding = false,
            Items = items,
        };
    }

    private KeywordIndexData? TryGetReadyKeywordIndexWithoutDiskScan(GhostIndexSnapshot snap)
    {
        var current = _keywordIndex;
        if (current != null && ReferenceEquals(current.BoundSnapshot, snap))
        {
            Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);
            return current;
        }

        if (snap.TotalCount == 0 || snap.DiskIndexedCount == 0 || _diskKeywordCache == null)
            return null;

        lock (_keywordIndexLock)
        {
            current = _keywordIndex;
            if (current != null && ReferenceEquals(current.BoundSnapshot, snap))
            {
                Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);
                return current;
            }

            var incremental = TryBuildKeywordIndexFromDiskCache(snap, _diskKeywordCache, _sourceFilePath, current);
            if (incremental != null)
            {
                _keywordIndex = incremental;
                Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);
                return incremental;
            }
            return null;
        }
    }

    private bool TryGetOrStartKeywordIndex(GhostIndexSnapshot snap, out KeywordIndexData? index)
    {
        Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);
        var current = _keywordIndex;
        if (current != null && ReferenceEquals(current.BoundSnapshot, snap))
        {
            index = current;
            return true;
        }

        if (snap.TotalCount == 0)
        {
            index = null;
            return true;
        }

        bool shouldStart = false;
        lock (_keywordIndexLock)
        {
            current = _keywordIndex;
            if (current != null && ReferenceEquals(current.BoundSnapshot, snap))
            {
                index = current;
                return true;
            }

            // 若无磁盘项，或 _sourceFilePath 未变且所有磁盘项 FileOffset 均已命中磁盘缓存，
            // 直接 O(内存条数) 同步构建新快照索引，绝不重扫磁盘、绝不返回 IndexBuilding = true！
            string? currentFilePath = _sourceFilePath;
            var incremental = TryBuildKeywordIndexFromDiskCache(snap, _diskKeywordCache, currentFilePath, current);
            if (incremental != null)
            {
                _keywordIndex = incremental;
                Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);
                index = incremental;
                return true;
            }

            if (!_keywordIndexBuilding)
            {
                _keywordIndexBuilding = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var targetSnap = snap;
                    for (int pass = 0; pass < 3; pass++)
                    {
                        string? latestFilePath = _sourceFilePath;
                        var (built, builtDiskCache) = BuildDiskCacheAndKeywordIndex(targetSnap, latestFilePath);
                        lock (_keywordIndexLock)
                        {
                            if (builtDiskCache != null)
                                _diskKeywordCache = builtDiskCache;
                            _keywordIndex = built;
                            Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);

                            var latestSnap = _index;
                            string? afterFilePath = _sourceFilePath;
                            if ((ReferenceEquals(latestSnap, targetSnap)
                                 && string.Equals(afterFilePath, latestFilePath, StringComparison.Ordinal))
                                || latestSnap.TotalCount == 0)
                            {
                                _keywordIndexBuilding = false;
                                return;
                            }

                            // 后台扫描期间若仅新增内存真人镜像（磁盘缓存已覆盖全部磁盘项），同步完成增量构建即可，不再重扫磁盘
                            var incremental = TryBuildKeywordIndexFromDiskCache(latestSnap, _diskKeywordCache, afterFilePath, built);
                            if (incremental != null)
                            {
                                _keywordIndex = incremental;
                                Volatile.Write(ref _keywordIndexLastAccessTicks, Environment.TickCount64);
                                _keywordIndexBuilding = false;
                                return;
                            }

                            targetSnap = latestSnap;
                        }
                    }

                    lock (_keywordIndexLock)
                    {
                        _keywordIndexBuilding = false;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[PvpGhostPool] keyword index build failed: {ex.Message}");
                    lock (_keywordIndexLock)
                    {
                        _keywordIndexBuilding = false;
                    }
                }
            });
        }

        index = null;
        return false;
    }

    /// <summary>
    /// 尝试仅凭已持久化的磁盘行缓存 <see cref="DiskKeywordCache"/> 与内存 <c>InMemoryBoard</c> 同步构建新快照的关键词索引。
    /// 若存在未缓存的磁盘项或数据源文件路径变更，返回 <c>null</c> 以回退到单飞后台扫描。
    /// </summary>
    private static KeywordIndexData? TryBuildKeywordIndexFromDiskCache(
        GhostIndexSnapshot snap,
        DiskKeywordCache? diskCache,
        string? currentFilePath,
        KeywordIndexData? prevIndex)
    {
        if (snap.DiskIndexedCount > 0)
        {
            if (diskCache == null
                || string.IsNullOrEmpty(currentFilePath)
                || !string.Equals(diskCache.SourceFilePath, currentFilePath, StringComparison.Ordinal))
            {
                return null;
            }
        }

        var allEntries = snap.AllEntries;
        int count = allEntries.Length;
        var entryCodes = new int[count][];

        bool canReusePrevSlots = prevIndex != null
            && diskCache != null
            && ReferenceEquals(prevIndex.DiskCache, diskCache);
        var prevEntries = canReusePrevSlots ? prevIndex!.BoundSnapshot.AllEntries : null;
        var prevCodes = canReusePrevSlots ? prevIndex!.EntryTemplateCodes : null;

        var baseTemplateMap = snap.DiskIndexedCount > 0 ? diskCache!.TemplateToCode : null;
        Dictionary<string, int>? extendedTemplateMap = null;

        int GetOrAddCode(string templateId)
        {
            if (extendedTemplateMap == null)
            {
                if (baseTemplateMap != null && baseTemplateMap.TryGetValue(templateId, out int existing))
                    return existing;
                extendedTemplateMap = baseTemplateMap != null
                    ? new Dictionary<string, int>(baseTemplateMap, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, int>(64, StringComparer.OrdinalIgnoreCase);
            }
            if (!extendedTemplateMap.TryGetValue(templateId, out int code))
            {
                code = extendedTemplateMap.Count;
                extendedTemplateMap[templateId] = code;
            }
            return code;
        }

        var reusableCodes = new HashSet<int>(16);

        for (int i = 0; i < count; i++)
        {
            var e = allEntries[i];
            if (e.InMemoryBoard != null)
            {
                reusableCodes.Clear();
                var b = e.InMemoryBoard;
                if (b.Items != null)
                {
                    for (int j = 0; j < b.Items.Count; j++)
                    {
                        string? tid = b.Items[j]?.TemplateId;
                        if (!string.IsNullOrWhiteSpace(tid))
                            reusableCodes.Add(GetOrAddCode(tid));
                    }
                }
                if (b.Skills != null)
                {
                    for (int j = 0; j < b.Skills.Count; j++)
                    {
                        string? tid = b.Skills[j]?.TemplateId;
                        if (!string.IsNullOrWhiteSpace(tid))
                            reusableCodes.Add(GetOrAddCode(tid));
                    }
                }
                entryCodes[i] = reusableCodes.Count > 0 ? reusableCodes.ToArray() : Array.Empty<int>();
            }
            else if (e.IsDiskBacked)
            {
                if (prevEntries != null && i < prevEntries.Length && ReferenceEquals(prevEntries[i], e))
                {
                    entryCodes[i] = prevCodes![i];
                }
                else if (diskCache != null && diskCache.CodesByFileOffset.TryGetValue(e.FileOffset, out var cachedCodes))
                {
                    entryCodes[i] = cachedCodes;
                }
                else
                {
                    return null;
                }
            }
            else
            {
                entryCodes[i] = Array.Empty<int>();
            }
        }

        var finalTemplateMap = extendedTemplateMap != null
            ? extendedTemplateMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            : (baseTemplateMap ?? FrozenDictionary<string, int>.Empty);

        return new KeywordIndexData
        {
            BoundSnapshot = snap,
            DiskCache = snap.DiskIndexedCount > 0 ? diskCache : null,
            TemplateToCode = finalTemplateMap,
            EntryTemplateCodes = entryCodes,
        };
    }

    private static (KeywordIndexData Index, DiskKeywordCache? DiskCache) BuildDiskCacheAndKeywordIndex(
        GhostIndexSnapshot snap,
        string? sourceFilePath)
    {
        var allEntries = snap.AllEntries;
        int count = allEntries.Length;
        var entryCodes = new int[count][];
        var diskTemplateToCode = new Dictionary<string, int>(2048, StringComparer.OrdinalIgnoreCase);

        int GetOrAddDiskCode(string templateId)
        {
            if (!diskTemplateToCode.TryGetValue(templateId, out int code))
            {
                code = diskTemplateToCode.Count;
                diskTemplateToCode[templateId] = code;
            }
            return code;
        }

        Dictionary<string, int>? diskSlotByBoardId = null;
        Dictionary<long, int>? diskSlotByOffset = null;
        int diskNeeded = 0;

        for (int i = 0; i < count; i++)
        {
            var e = allEntries[i];
            if (e.IsDiskBacked)
            {
                diskNeeded++;
                if (!string.IsNullOrWhiteSpace(e.BoardId))
                {
                    diskSlotByBoardId ??= new Dictionary<string, int>(snap.DiskIndexedCount, StringComparer.OrdinalIgnoreCase);
                    diskSlotByBoardId.TryAdd(e.BoardId, i);
                }
                else
                {
                    diskSlotByOffset ??= new Dictionary<long, int>();
                    diskSlotByOffset[e.FileOffset] = i;
                }
            }
        }

        DiskKeywordCache? newDiskCache = null;
        var reusableCodes = new HashSet<int>(16);

        if (diskNeeded > 0)
        {
            if (string.IsNullOrEmpty(sourceFilePath) || !File.Exists(sourceFilePath))
                throw new FileNotFoundException("Ghost pool JSONL source file not found.", sourceFilePath);

            var codesByOffset = new Dictionary<long, int[]>(diskNeeded);
            var reusableLineTemplates = new List<string>(24);
            using var fs = new FileStream(
                sourceFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 256 * 1024,
                FileOptions.SequentialScan);

            byte[] buf = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                int buffered = 0;
                long bufStartOffset = 0;
                bool isFirstLine = true;

                while (true)
                {
                    if (buffered == buf.Length)
                    {
                        byte[] bigger = ArrayPool<byte>.Shared.Rent(buf.Length * 2);
                        Buffer.BlockCopy(buf, 0, bigger, 0, buffered);
                        ArrayPool<byte>.Shared.Return(buf);
                        buf = bigger;
                    }

                    int read = fs.Read(buf, buffered, buf.Length - buffered);
                    int total = buffered + read;
                    int pos = 0;

                    while (pos < total)
                    {
                        int nlRel = Array.IndexOf(buf, (byte)'\n', pos, total - pos);
                        if (nlRel < 0)
                        {
                            if (read > 0)
                                break;
                            nlRel = total;
                        }

                        int lineStart = pos;
                        int lineEnd = nlRel;
                        if (lineEnd > lineStart && buf[lineEnd - 1] == (byte)'\r')
                            lineEnd--;

                        if (isFirstLine)
                        {
                            isFirstLine = false;
                            if (lineEnd - lineStart >= 3 && buf[lineStart] == 0xEF && buf[lineStart + 1] == 0xBB && buf[lineStart + 2] == 0xBF)
                                lineStart += 3;
                        }

                        while (lineStart < lineEnd && IsAsciiWhitespace(buf[lineStart])) lineStart++;
                        while (lineEnd > lineStart && IsAsciiWhitespace(buf[lineEnd - 1])) lineEnd--;

                        int lineLen = lineEnd - lineStart;
                        if (lineLen > 0)
                        {
                            long lineOffset = bufStartOffset + lineStart;
                            reusableLineTemplates.Clear();
                            if (TryExtractBoardTemplatesUtf8(
                                    buf.AsSpan(lineStart, lineLen),
                                    diskSlotByOffset == null ? diskSlotByBoardId : null,
                                    out string? boardId,
                                    reusableLineTemplates))
                            {
                                int slot = -1;
                                if (!string.IsNullOrWhiteSpace(boardId) && diskSlotByBoardId != null && diskSlotByBoardId.TryGetValue(boardId, out int sById))
                                    slot = sById;
                                else if (diskSlotByOffset != null && diskSlotByOffset.TryGetValue(lineOffset, out int sByOff))
                                    slot = sByOff;

                                if (slot >= 0)
                                {
                                    reusableCodes.Clear();
                                    for (int t = 0; t < reusableLineTemplates.Count; t++)
                                        reusableCodes.Add(GetOrAddDiskCode(reusableLineTemplates[t]));
                                    int[] lineCodes = reusableCodes.Count > 0 ? reusableCodes.ToArray() : Array.Empty<int>();
                                    entryCodes[slot] = lineCodes;
                                    codesByOffset[allEntries[slot].FileOffset] = lineCodes;
                                }
                            }
                        }

                        pos = nlRel < total ? nlRel + 1 : total;
                    }

                    if (pos < total)
                    {
                        int remaining = total - pos;
                        Buffer.BlockCopy(buf, pos, buf, 0, remaining);
                        buffered = remaining;
                        bufStartOffset += pos;
                    }
                    else
                    {
                        buffered = 0;
                        bufStartOffset += total;
                    }

                    if (read == 0)
                        break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            // 兜底确保所有磁盘槽位均写入缓存映射
            for (int i = 0; i < count; i++)
            {
                var e = allEntries[i];
                if (e.IsDiskBacked)
                {
                    entryCodes[i] ??= Array.Empty<int>();
                    codesByOffset.TryAdd(e.FileOffset, entryCodes[i]);
                }
            }

            newDiskCache = new DiskKeywordCache
            {
                SourceFilePath = sourceFilePath,
                TemplateToCode = diskTemplateToCode.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                CodesByFileOffset = codesByOffset.ToFrozenDictionary(),
            };
        }

        // 在磁盘编号前缀 0..K-1 之上补充内存真人镜像的模板编号（磁盘行 int[] 零拷贝复用）
        var baseTemplateMap = newDiskCache?.TemplateToCode;
        Dictionary<string, int>? extendedTemplateMap = null;

        int GetOrAddMemoryCode(string templateId)
        {
            if (extendedTemplateMap == null)
            {
                if (baseTemplateMap != null && baseTemplateMap.TryGetValue(templateId, out int existing))
                    return existing;
                extendedTemplateMap = baseTemplateMap != null
                    ? new Dictionary<string, int>(baseTemplateMap, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, int>(64, StringComparer.OrdinalIgnoreCase);
            }
            if (!extendedTemplateMap.TryGetValue(templateId, out int code))
            {
                code = extendedTemplateMap.Count;
                extendedTemplateMap[templateId] = code;
            }
            return code;
        }

        for (int i = 0; i < count; i++)
        {
            var e = allEntries[i];
            if (e.InMemoryBoard != null)
            {
                reusableCodes.Clear();
                var b = e.InMemoryBoard;
                if (b.Items != null)
                {
                    for (int j = 0; j < b.Items.Count; j++)
                    {
                        string? tid = b.Items[j]?.TemplateId;
                        if (!string.IsNullOrWhiteSpace(tid))
                            reusableCodes.Add(GetOrAddMemoryCode(tid));
                    }
                }
                if (b.Skills != null)
                {
                    for (int j = 0; j < b.Skills.Count; j++)
                    {
                        string? tid = b.Skills[j]?.TemplateId;
                        if (!string.IsNullOrWhiteSpace(tid))
                            reusableCodes.Add(GetOrAddMemoryCode(tid));
                    }
                }
                entryCodes[i] = reusableCodes.Count > 0 ? reusableCodes.ToArray() : Array.Empty<int>();
            }
            else
            {
                entryCodes[i] ??= Array.Empty<int>();
            }
        }

        var finalTemplateMap = extendedTemplateMap != null
            ? extendedTemplateMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            : (baseTemplateMap ?? FrozenDictionary<string, int>.Empty);

        var idx = new KeywordIndexData
        {
            BoundSnapshot = snap,
            DiskCache = newDiskCache,
            TemplateToCode = finalTemplateMap,
            EntryTemplateCodes = entryCodes,
        };
        return (idx, newDiskCache);
    }

    private static bool IsUtf8LineAllowedByMods(
        ReadOnlySpan<byte> utf8Line,
        Func<string?, bool> isTemplateAllowed)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Line, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                if (PropEquals(ref reader, "items"u8, "Items"u8)
                    || PropEquals(ref reader, "skills"u8, "Skills"u8)
                    || PropEquals(ref reader, "socketEffects"u8, "SocketEffects"u8))
                {
                    if (!reader.Read()) break;
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                reader.Skip();
                                continue;
                            }
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                            {
                                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                                if (PropEquals(ref reader, "templateId"u8, "TemplateId"u8))
                                {
                                    if (!reader.Read()) break;
                                    if (reader.TokenType == JsonTokenType.String)
                                    {
                                        if (!isTemplateAllowed(reader.GetString()))
                                            return false;
                                    }
                                    else
                                    {
                                        reader.Skip();
                                    }
                                }
                                else
                                {
                                    if (!reader.Read()) break;
                                    reader.Skip();
                                }
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    if (!reader.Read()) break;
                    reader.Skip();
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryExtractBoardTemplatesUtf8(
        ReadOnlySpan<byte> utf8Line,
        Dictionary<string, int>? filterByBoardId,
        out string? boardId,
        List<string> templateIds)
    {
        boardId = null;
        try
        {
            var reader = new Utf8JsonReader(utf8Line, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                if (PropEquals(ref reader, "boardId"u8, "BoardId"u8))
                {
                    if (!reader.Read()) break;
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        boardId = reader.GetString();
                        if (filterByBoardId != null && !string.IsNullOrWhiteSpace(boardId) && !filterByBoardId.ContainsKey(boardId))
                            return false;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (PropEquals(ref reader, "items"u8, "Items"u8) || PropEquals(ref reader, "skills"u8, "Skills"u8))
                {
                    if (!reader.Read()) break;
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                reader.Skip();
                                continue;
                            }
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                            {
                                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                                if (PropEquals(ref reader, "templateId"u8, "TemplateId"u8))
                                {
                                    if (!reader.Read()) break;
                                    if (reader.TokenType == JsonTokenType.String)
                                    {
                                        string? tid = reader.GetString();
                                        if (!string.IsNullOrWhiteSpace(tid))
                                            templateIds.Add(tid);
                                    }
                                    else
                                    {
                                        reader.Skip();
                                    }
                                }
                                else
                                {
                                    if (!reader.Read()) break;
                                    reader.Skip();
                                }
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    if (!reader.Read()) break;
                    reader.Skip();
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<int> ResolveMatchedTemplateCodes(
        KeywordIndexData kwIndex,
        string keyword,
        GameDataRepository? effectiveRepo,
        out int singleCode)
    {
        var matched = new HashSet<int>();
        singleCode = -1;

        foreach (var (tid, code) in kwIndex.TemplateToCode)
        {
            if (tid.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(code);
                continue;
            }

            if (effectiveRepo == null)
                continue;

            var tpl = effectiveRepo.GetCard(tid);
            if (tpl == null)
                continue;

            if ((!string.IsNullOrEmpty(tpl.InternalName) && tpl.InternalName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(tpl.DisplayTitle) && tpl.DisplayTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(code);
                continue;
            }

            var loc = effectiveRepo.Localization;
            if (loc != null)
            {
                string? locText = loc.GetLocalizedText(tpl.Localization?.Title);
                if (!string.IsNullOrEmpty(locText) && locText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(code);
                    continue;
                }
                string? locTitle = loc.GetLocalizedTitle(tpl);
                if (!string.IsNullOrEmpty(locTitle) && locTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(code);
                    continue;
                }
            }
        }

        if (matched.Count == 1)
        {
            foreach (int c in matched)
                singleCode = c;
        }
        return matched;
    }

    private static bool HasAnyTemplateCode(int[] codes, HashSet<int> targets, int singleTarget)
    {
        if (codes.Length == 0) return false;
        if (singleTarget >= 0)
        {
            for (int i = 0; i < codes.Length; i++)
            {
                if (codes[i] == singleTarget)
                    return true;
            }
            return false;
        }

        for (int i = 0; i < codes.Length; i++)
        {
            if (targets.Contains(codes[i]))
                return true;
        }
        return false;
    }

    private static bool IsTemplateAllowedByMods(
        string? templateId,
        IReadOnlySet<string> allowedModIds,
        Func<string, string?> resolveTemplateModId)
    {
        if (string.IsNullOrWhiteSpace(templateId))
            return true;
        string? modId = resolveTemplateModId(templateId);
        if (string.IsNullOrWhiteSpace(modId))
            return true;
        return allowedModIds.Contains(modId);
    }

    private static string ResolveCardZhName(CardTemplate? tpl, GameDataRepository? repo)
    {
        if (tpl == null) return "";
        string? locTitle = repo?.Localization?.GetLocalizedTitle(tpl);
        if (!string.IsNullOrWhiteSpace(locTitle))
            return locTitle;
        string? locText = repo?.Localization?.GetLocalizedText(tpl.Localization?.Title);
        if (!string.IsNullOrWhiteSpace(locText))
            return locText;
        if (!string.IsNullOrWhiteSpace(tpl.DisplayTitle))
            return tpl.DisplayTitle;
        return tpl.InternalName ?? "";
    }

    private static bool ContainsCjk(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF')
                return true;
        }
        return false;
    }

    private static bool NeedsZhNameRefresh(string? zhName, string? internalName)
    {
        if (string.IsNullOrWhiteSpace(zhName))
            return true;
        if (!string.IsNullOrWhiteSpace(internalName)
            && string.Equals(zhName.Trim(), internalName.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;
        return !ContainsCjk(zhName);
    }

    private static string ClampGhostTierName(string? rawTier, CardTemplate tpl)
    {
        CardTier parsed = TierHelper.ParseTier(rawTier);
        if (parsed < tpl.DefaultTier)
            return tpl.DefaultTier.ToString();
        return string.IsNullOrWhiteSpace(rawTier) ? tpl.DefaultTier.ToString() : rawTier;
    }

    private static GhostBoard EnrichBoardNamesIfNeeded(GhostBoard board, GameDataRepository? repo)
    {
        if (repo == null)
            return board;

        bool sanitizePoolBoard = !IsExemptFromCrossVersionSanitization(board.Source);
        bool needsEnrich = false;
        if (board.Items != null)
        {
            for (int i = 0; i < board.Items.Count; i++)
            {
                var it = board.Items[i];
                if (it == null) continue;
                bool missingInternal = string.IsNullOrWhiteSpace(it.InternalName);
                bool refreshZh = NeedsZhNameRefresh(it.ZhName, it.InternalName);
                if (sanitizePoolBoard || missingInternal || refreshZh)
                {
                    var tpl = repo.GetCard(it.TemplateId);
                    if (tpl != null)
                    {
                        if (sanitizePoolBoard && TierHelper.ParseTier(it.Tier) < tpl.DefaultTier)
                        {
                            needsEnrich = true;
                            break;
                        }
                        if (missingInternal
                            || (refreshZh && !string.Equals(ResolveCardZhName(tpl, repo), it.ZhName, StringComparison.Ordinal)))
                        {
                            needsEnrich = true;
                            break;
                        }
                    }
                }
            }
        }

        if (!needsEnrich && board.Skills != null)
        {
            for (int i = 0; i < board.Skills.Count; i++)
            {
                var sk = board.Skills[i];
                if (sk == null) continue;
                bool missingInternal = string.IsNullOrWhiteSpace(sk.InternalName);
                bool refreshZh = NeedsZhNameRefresh(sk.ZhName, sk.InternalName);
                if (sanitizePoolBoard || missingInternal || refreshZh)
                {
                    var tpl = repo.GetCard(sk.TemplateId)
                        ?? HextechAugmentCatalog.TryGetVirtualSkillTemplate(sk.TemplateId);
                    if (tpl != null)
                    {
                        if (sanitizePoolBoard
                            && (IsBlockedGhostSkillTemplate(tpl, isExemptCustomOrSandbox: false)
                                || TierHelper.ParseTier(sk.Tier) < tpl.DefaultTier))
                        {
                            needsEnrich = true;
                            break;
                        }
                        if (missingInternal
                            || (refreshZh && !string.Equals(ResolveCardZhName(tpl, repo), sk.ZhName, StringComparison.Ordinal)))
                        {
                            needsEnrich = true;
                            break;
                        }
                    }
                }
            }
        }

        if (!needsEnrich)
            return board;

        var enrichedItems = new List<GhostItem>(board.Items?.Count ?? 0);
        if (board.Items != null)
        {
            for (int i = 0; i < board.Items.Count; i++)
            {
                var it = board.Items[i];
                if (it == null) continue;
                bool missingInternal = string.IsNullOrWhiteSpace(it.InternalName);
                bool refreshZh = NeedsZhNameRefresh(it.ZhName, it.InternalName);
                if (sanitizePoolBoard || missingInternal || refreshZh)
                {
                    var tpl = repo.GetCard(it.TemplateId);
                    if (tpl != null)
                    {
                        string resolvedTier = sanitizePoolBoard ? ClampGhostTierName(it.Tier, tpl) : it.Tier;
                        string resolvedZh = refreshZh ? ResolveCardZhName(tpl, repo) : it.ZhName;
                        string effectiveZh = !string.IsNullOrWhiteSpace(resolvedZh) ? resolvedZh : it.ZhName;
                        string resolvedInternal = missingInternal ? (tpl.InternalName ?? "") : it.InternalName;
                        if (!string.Equals(resolvedTier, it.Tier, StringComparison.Ordinal)
                            || !string.Equals(effectiveZh, it.ZhName, StringComparison.Ordinal)
                            || !string.Equals(resolvedInternal, it.InternalName, StringComparison.Ordinal))
                        {
                            enrichedItems.Add(new GhostItem
                            {
                                Slot = it.Slot,
                                Width = it.Width,
                                TemplateId = it.TemplateId,
                                InternalName = resolvedInternal,
                                ZhName = effectiveZh,
                                Tier = resolvedTier,
                                Enchantment = it.Enchantment,
                                PermanentAttributes = it.PermanentAttributes,
                                PermanentAdd = it.PermanentAdd,
                                PermanentMult = it.PermanentMult,
                                CompletedQuests = it.CompletedQuests,
                                QuestProgress = it.QuestProgress,
                                ExtraTags = it.ExtraTags,
                            });
                            continue;
                        }
                    }
                }
                enrichedItems.Add(it);
            }
        }

        var enrichedSkills = new List<GhostSkill>(board.Skills?.Count ?? 0);
        if (board.Skills != null)
        {
            for (int i = 0; i < board.Skills.Count; i++)
            {
                var sk = board.Skills[i];
                if (sk == null) continue;
                bool missingInternal = string.IsNullOrWhiteSpace(sk.InternalName);
                bool refreshZh = NeedsZhNameRefresh(sk.ZhName, sk.InternalName);
                if (sanitizePoolBoard || missingInternal || refreshZh)
                {
                    var tpl = repo.GetCard(sk.TemplateId)
                        ?? HextechAugmentCatalog.TryGetVirtualSkillTemplate(sk.TemplateId);
                    if (tpl != null)
                    {
                        if (sanitizePoolBoard && IsBlockedGhostSkillTemplate(tpl, isExemptCustomOrSandbox: false))
                            continue;
                        string resolvedTier = sanitizePoolBoard ? ClampGhostTierName(sk.Tier, tpl) : sk.Tier;
                        string resolvedZh = refreshZh ? ResolveCardZhName(tpl, repo) : sk.ZhName;
                        string effectiveZh = !string.IsNullOrWhiteSpace(resolvedZh) ? resolvedZh : sk.ZhName;
                        string resolvedInternal = missingInternal ? (tpl.InternalName ?? "") : sk.InternalName;
                        if (!string.Equals(resolvedTier, sk.Tier, StringComparison.Ordinal)
                            || !string.Equals(effectiveZh, sk.ZhName, StringComparison.Ordinal)
                            || !string.Equals(resolvedInternal, sk.InternalName, StringComparison.Ordinal))
                        {
                            enrichedSkills.Add(new GhostSkill
                            {
                                TemplateId = sk.TemplateId,
                                InternalName = resolvedInternal,
                                ZhName = effectiveZh,
                                Tier = resolvedTier,
                                PermanentAttributes = sk.PermanentAttributes,
                                PermanentAdd = sk.PermanentAdd,
                                PermanentMult = sk.PermanentMult,
                                ExtraTags = sk.ExtraTags,
                            });
                            continue;
                        }
                    }
                }
                enrichedSkills.Add(sk);
            }
        }

        return new GhostBoard
        {
            BoardId = board.BoardId,
            Day = board.Day,
            SourceDay = board.SourceDay,
            TargetDay = board.TargetDay,
            Hero = board.Hero,
            Level = board.Level,
            HealthMax = board.HealthMax,
            HealthRegen = board.HealthRegen,
            Shield = board.Shield,
            Gold = board.Gold,
            Income = board.Income,
            CritChance = board.CritChance,
            PercentDamageReduction = board.PercentDamageReduction,
            Burn = board.Burn,
            Poison = board.Poison,
            Prestige = board.Prestige,
            Wins = board.Wins,
            Losses = board.Losses,
            UnlockedSlotsMask = board.UnlockedSlotsMask,
            PowerBucket = board.PowerBucket,
            EstimatedWinRate = board.EstimatedWinRate,
            Source = board.Source,
            Persona = board.Persona,
            Archetype = board.Archetype,
            DisplayName = board.DisplayName,
            IsPlayerGhost = board.IsPlayerGhost,
            IsCustomRule = board.IsCustomRule,
            PoolPartition = board.PoolPartition,
            GameDataHash = board.GameDataHash,
            AccountId = board.AccountId,
            SourceRunId = board.SourceRunId,
            RecordedAtUtc = board.RecordedAtUtc,
            Items = enrichedItems,
            Skills = enrichedSkills,
            SocketEffects = board.SocketEffects,
        };
    }

    /// <summary>
    /// 依据天梯校准曲线返回每日 PvP 自然中位数血量预期（Day 4 ≈ 1000、Day 7 ≈ 2200、Day 10 ≈ 4400）。
    /// </summary>
    public static int GetExpectedMedianHealthForDay(int day) => Math.Max(1, day) switch
    {
        1 => 300,
        2 => 550,
        3 => 750,
        4 => 1000,
        5 => 1350,
        6 => 1750,
        7 => 2200,
        8 => 2800,
        9 => 3500,
        10 => 4400,
        11 => 5400,
        12 => 6400,
        13 => 7400,
        14 => 8400,
        int d => 9400 + (d - 15) * 1000,
    };

    /// <summary>
    /// 返回每日合理 PvP 镜像区间 (MinHp, MaxHp, MaxLevel)。
    /// 前期（Day 1..4）严格拦截超血/超等级异常脏镜像；中后期放宽至合法成长上界。
    /// </summary>
    public static (int MinHp, int MaxHp, int MaxLevel) GetSaneBoundsForDay(int day) => Math.Max(1, day) switch
    {
        1 => (200, 550, 2),
        2 => (300, 900, 3),
        3 => (400, 1500, 4),
        4 => (500, 2500, 5),
        5 => (650, 4500, 6),
        6 => (850, 7500, 8),
        7 => (1100, 10000, 11),
        8 => (1400, 15000, 14),
        9 => (1750, 20000, 17),
        10 => (2100, 25000, 20),
        11 => (2400, 33000, 22),
        12 => (2700, 41000, 24),
        13 => (3000, 50000, 26),
        14 => (3200, 65000, 28),
        int d => (3500 + (d - 15) * 300, 80000 + (d - 15) * 5000, Math.Max(30, d + 15)),
    };

    /// <summary>返回指定天数对应的合法 PvP 镜像上限（MaxHp, MaxLevel），用于清理与拦截失真脏镜像。</summary>
    public static (int MaxHp, int MaxLevel) GetSaneCapsForDay(int day)
    {
        var (_, maxHp, maxLv) = GetSaneBoundsForDay(day);
        return (maxHp, maxLv);
    }

    /// <summary>校验指定镜像是否符合该天数合理血量区间与等级上限。</summary>
    public static bool IsSaneGhostForDay(GhostBoard ghost, int day)
    {
        if (ghost == null) return false;
        if (ghost.Items == null || ghost.Items.Count == 0) return false;
        var (minHp, maxHp, maxLv) = GetSaneBoundsForDay(day);
        int effectiveMinHp = ghost.IsPlayerGhost ? Math.Min(100, minHp) : minHp;
        int effectiveMaxHp = (ghost.IsPlayerGhost && day == 1) ? 550 : maxHp;
        int effectiveMaxLv = (ghost.IsPlayerGhost && day == 1) ? 2 : maxLv;
        return ghost.HealthMax >= effectiveMinHp
            && ghost.HealthMax <= effectiveMaxHp
            && ghost.Level >= 1
            && ghost.Level <= effectiveMaxLv;
    }

    /// <summary>
    /// 静态池加载期强力卫生过滤：剔除 Day 1 超血(&gt;550)/Lv3+、不支持英雄、异常同卡>=3件、
    /// 故意演菜/乱搭的 AI 人格（CluelessNewbie / GreedyBust / MessyHybrid）、Day 4+ 低级垃圾拼盘与残缺盘面。
    /// </summary>
    private static bool IsCleanStaticGhostForLoad(GhostBoard ghost)
    {
        if (!IsSaneGhostForDay(ghost, ghost.Day)) return false;
        if (!IsSupportedClientHero(ghost.Hero)) return false;
        if (HasAbnormalDuplicateOrInvalidItems(ghost, repo: null)) return false;

        // 硬过滤故意演菜/胡乱混搭的合成 AI 人格，避免污染实战对手体验
        if (!string.IsNullOrEmpty(ghost.Persona) && IsJunkSyntheticPersona(ghost.Persona, ghost.Day))
            return false;

        bool isSyntheticAi = string.Equals(ghost.Source, "synthetic_selfplay", StringComparison.OrdinalIgnoreCase);
        if (isSyntheticAi)
        {
            if (ghost.Day >= 3 && ghost.Level < ghost.Day)
                return false;
            if (ghost.Day >= 4 && ghost.Skills.Count == 0)
                return false;
            // 剔除 Day 5+ 无核塞满 8+ 件全 1 格小垃圾的 AI 杂烩盘面
            if (ghost.Day >= 5 && ghost.Items.Count >= 8 && ghost.Items.All(it => Math.Clamp(it.Width, 1, 3) == 1))
                return false;
        }

        int totalWidth = GetTotalSlotWidth(ghost, repo: null);
        if (ghost.Day <= 1)
            return ghost.Level <= 2 && ghost.HealthMax <= 550 && totalWidth >= 2;
        if (ghost.Day == 2)
            return totalWidth >= 4;
        if (ghost.Day == 3)
            return totalWidth >= 5;
        if (ghost.Day == 4)
            return totalWidth >= 6;
        return totalWidth >= 8;
    }

    private static bool IsJunkSyntheticPersona(string persona, int day)
    {
        if (string.Equals(persona, "CluelessNewbie", StringComparison.OrdinalIgnoreCase)
            || string.Equals(persona, "GreedyBust", StringComparison.OrdinalIgnoreCase)
            || string.Equals(persona, "MessyHybrid", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return day >= 4 && string.Equals(persona, "Casual", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从 SQLite pvp_ghosts 表加载已沉淀的真人玩家镜像并热加入对应分区-天数分桶。</summary>
    public int LoadFromDb(Persistence db, bool includeCustomRule = true)
        => LoadFromDb(db, repo: null, includeCustomRule: includeCustomRule);

    /// <summary>从 SQLite pvp_ghosts 表加载已沉淀的真人玩家镜像，并同步执行英雄与资产合规过滤。</summary>
    public int LoadFromDb(Persistence db, GameDataRepository? repo, bool includeCustomRule = true)
    {
        if (db == null) return 0;
        var rows = db.LoadPvpGhosts(2000, includeCustomRule: includeCustomRule);
        int added = 0;
        int skippedNonCompliant = 0;
        int crossVersionCount = 0;
        string currentHash = _currentGameDataHash;

        lock (_writeLock)
        {
            foreach (var row in rows)
            {
                var board = ParseDbRow(row);
                if (board == null) continue;
                if (!board.IsCustomRule && !IsSaneGhostForDay(board, board.Day)) continue;
                if (!board.IsCustomRule && !IsGhostBoardCompliant(board, repo))
                {
                    skippedNonCompliant++;
                    continue;
                }
                if (AddBoardUnlocked(board))
                {
                    added++;
                    if (!string.IsNullOrEmpty(currentHash)
                        && !IsExemptFromCrossVersionSanitization(board.Source)
                        && !string.Equals(board.GameDataHash, currentHash, StringComparison.OrdinalIgnoreCase))
                    {
                        crossVersionCount++;
                    }
                }
            }
            if (added > 0)
                RebuildReadIndexUnlocked();
        }

        if (added > 0 || skippedNonCompliant > 0)
            Console.WriteLine($"[PvpGhostPool] loaded {added} player ghost boards from db (total={Count}, skippedNonCompliant={skippedNonCompliant}, crossVersionReadSanitize={crossVersionCount})");
        return added;
    }

    /// <summary>校验镜像盘面是否至少包含一件在指定仓库中存在的合法物品模板（用于固定剧本缺 Mod 时的安全回落判定）。</summary>
    public static bool HasAnyValidItem(GhostBoard? board, GameDataRepository? repo)
    {
        if (board?.Items == null || board.Items.Count == 0 || repo == null)
            return false;
        for (int i = 0; i < board.Items.Count; i++)
        {
            var it = board.Items[i];
            if (it != null && !string.IsNullOrWhiteSpace(it.TemplateId) && repo.GetCard(it.TemplateId) != null)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 从任意运行态 <see cref="RunState"/> 导出当前盘面快照为 <see cref="GhostBoard"/>（不受 <c>ShouldSkipGhostPool</c> / 沙盒隔离限制），
    /// 完整保留物品永久双层属性（PermanentAdd/PermanentMult）、任务进度、额外标签、技能与插槽效果，供沙盒捕获等场景使用。
    /// </summary>
    public static GhostBoard SnapshotBoardFromRun(
        RunState run,
        GameDataRepository? repo,
        int targetDay,
        string? displayName = null,
        string? poolPartition = null,
        string? source = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        int safeDay = Math.Max(1, targetDay);
        var (items, skills, socketEffects) = ExtractRunBoardComponents(run, repo);

        int wins = (int)run.Victories;
        int losses = (int)run.Defeats;
        int healthMax = Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth));
        int healthRegen = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthRegen, 0));
        int gold = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0));
        int income = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, GameDefaults.StartingIncome));
        int pdr = Math.Clamp(run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.PercentDamageReduction, 0), 0, 100);
        int critChance = Enum.TryParse<EPlayerAttributeType>("CritChance", ignoreCase: true, out var critAttrSnap)
            ? Math.Clamp(run.PlayerAttributes.GetValueOrDefault(critAttrSnap, 0), 0, 100)
            : 0;
        int prestige = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, GameDefaults.StartingPrestige);
        int level = Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1));
        int unlockedSlots = run.UnlockedSlots > 0 ? run.UnlockedSlots : DefaultUnlockedMaskForDay(safeDay);
        string hero = run.Hero == EHero.Common ? "Vanessa" : run.Hero.ToString();

        string resolvedPartition;
        if (!string.IsNullOrWhiteSpace(poolPartition))
        {
            resolvedPartition = poolPartition.Trim().ToLowerInvariant();
        }
        else
        {
            resolvedPartition = NormalizePartition(run.CustomRules?.ResolveGhostPoolPartition(), run.IsCustomRuleRun);
            if (string.Equals(resolvedPartition, "none", StringComparison.OrdinalIgnoreCase))
                resolvedPartition = StandardPartition;
        }

        bool effectiveCustom = run.IsCustomRuleRun
            || !string.Equals(resolvedPartition, StandardPartition, StringComparison.OrdinalIgnoreCase);

        string powerBucket = wins >= Math.Max(1, safeDay - 1)
            ? "Strong"
            : losses >= wins + 2
                ? "Weak"
                : "Normal";
        double estWr = Math.Clamp(0.45 + wins * 0.05 - losses * 0.04, 0.15, 0.95);
        string runKey = string.IsNullOrWhiteSpace(run.RunId) ? "run" : run.RunId;

        return new GhostBoard
        {
            BoardId = $"snapshot_{runKey}_d{safeDay}",
            Day = safeDay,
            SourceDay = safeDay,
            TargetDay = safeDay,
            Hero = hero,
            Level = level,
            HealthMax = healthMax,
            HealthRegen = healthRegen,
            Gold = gold,
            Income = income,
            CritChance = critChance,
            PercentDamageReduction = pdr,
            Prestige = prestige,
            Wins = wins,
            Losses = losses,
            UnlockedSlotsMask = unlockedSlots,
            PowerBucket = powerBucket,
            EstimatedWinRate = estWr,
            Source = source ?? (run.IsSandboxRun ? "sandbox" : "player"),
            DisplayName = displayName,
            IsPlayerGhost = true,
            IsCustomRule = effectiveCustom,
            PoolPartition = resolvedPartition,
            Items = items,
            Skills = skills,
            SocketEffects = socketEffects.Count > 0 ? socketEffects : null,
        };
    }

    private static (List<GhostItem> Items, List<GhostSkill> Skills, List<GhostSocketEffect> SocketEffects) ExtractRunBoardComponents(
        RunState run,
        GameDataRepository? repo)
    {
        var items = new List<GhostItem>();
        foreach (var entry in run.Cards.Values
                     .Where(c => c.Owner == ECombatantId.Player &&
                                 c.Type == ECardType.Item &&
                                 (c.Section == null || c.Section == EInventorySection.Hand))
                     .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99))
        {
            int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : (entry.CoreCard?.StartSlot ?? 0);
            int width = Math.Clamp((int)entry.Size, 1, 3);

            var perm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double>? permAdd = null;
            Dictionary<string, double>? permMult = null;
            List<string>? completedQuests = null;
            Dictionary<string, double>? questProgress = null;
            List<string>? extraTags = null;

            if (entry.CoreCard != null)
            {
                var core = entry.CoreCard;
                // 仅持久化 CoreCard 真实永久修改层（PermanentAdd / PermanentMult），绝不拷入含光环（Aura）/ 限时层（Hour/Day）
                var permKeys = new HashSet<string>(core.PermanentAdd.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var mk in core.PermanentMult.Keys)
                    permKeys.Add(mk);

                foreach (string key in permKeys)
                {
                    if (IsDerivedGhostAttributeKey(key))
                        continue;
                    double baseVal = core.BaseAttributes.GetValueOrDefault(key, 0);
                    double addVal = core.PermanentAdd.GetValueOrDefault(key, 0);
                    double mult = core.PermanentMult.GetValueOrDefault(key, 1.0);
                    if (Math.Abs(addVal) > 1e-6)
                    {
                        permAdd ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        permAdd[key] = addVal;
                    }
                    if (Math.Abs(mult - 1.0) > 1e-6)
                    {
                        permMult ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        permMult[key] = mult;
                    }
                    int unscaled = (int)Math.Round((baseVal + addVal) * mult);
                    if (Math.Abs(unscaled - baseVal) > 0.001)
                        perm[key] = unscaled;
                }

                if (core.CompletedQuests.Count > 0)
                    completedQuests = core.CompletedQuests.ToList();
                if (core.QuestProgress.Count > 0)
                    questProgress = new Dictionary<string, double>(core.QuestProgress, StringComparer.OrdinalIgnoreCase);
                if (core.ExtraTags.Count > 0)
                    extraTags = core.ExtraTags.ToList();
            }
            else
            {
                foreach (var kv in entry.Attributes)
                {
                    string key = kv.Key.ToString();
                    if (IsDerivedGhostAttributeKey(key))
                        continue;
                    perm[key] = kv.Value;
                }
            }

            string templateId = string.IsNullOrWhiteSpace(entry.CustomCardId) ? entry.TemplateId.ToString() : entry.CustomCardId!;
            CardTemplate? tpl = repo?.GetCard(templateId);

            items.Add(new GhostItem
            {
                Slot = Math.Clamp(slot, 0, 9),
                Width = width,
                TemplateId = templateId,
                InternalName = tpl?.InternalName ?? "",
                ZhName = tpl != null ? ResolveCardZhName(tpl, repo) : "",
                Tier = entry.Tier.ToString(),
                Enchantment = entry.Enchantment?.ToString(),
                PermanentAttributes = perm,
                PermanentAdd = permAdd,
                PermanentMult = permMult,
                CompletedQuests = completedQuests,
                QuestProgress = questProgress,
                ExtraTags = extraTags,
                ExtraEnchantments = entry.CoreCard?.PermanentExtraEnchantments is { Count: > 0 } pee ? new List<string>(pee) : null,
                IsDirectionReversed = entry.CoreCard?.IsDirectionReversed ?? false,
                SizeOverride = entry.CoreCard?.SizeOverride?.ToString(),
                BaseTagsOverride = entry.CoreCard?.BaseTagsOverride is { Count: > 0 } bto ? new List<string>(bto) : null,
            });
        }

        var skills = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .Select(c =>
            {
                Dictionary<string, int>? skPerm = null;
                Dictionary<string, double>? skAdd = null;
                Dictionary<string, double>? skMult = null;
                List<string>? skTags = null;
                if (c.CoreCard != null)
                {
                    var core = c.CoreCard;
                    var keys = new HashSet<string>(core.PermanentAdd.Keys, StringComparer.OrdinalIgnoreCase);
                    foreach (var mk in core.PermanentMult.Keys) keys.Add(mk);
                    foreach (string key in keys)
                    {
                        if (IsDerivedGhostAttributeKey(key)) continue;
                        double baseVal = core.BaseAttributes.GetValueOrDefault(key, 0);
                        double addVal = core.PermanentAdd.GetValueOrDefault(key, 0);
                        double mult = core.PermanentMult.GetValueOrDefault(key, 1.0);
                        if (Math.Abs(addVal) > 1e-6)
                        {
                            skAdd ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            skAdd[key] = addVal;
                        }
                        if (Math.Abs(mult - 1.0) > 1e-6)
                        {
                            skMult ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            skMult[key] = mult;
                        }
                        int unscaled = (int)Math.Round((baseVal + addVal) * mult);
                        if (Math.Abs(unscaled - baseVal) > 0.001)
                        {
                            skPerm ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            skPerm[key] = unscaled;
                        }
                    }
                    if (core.ExtraTags.Count > 0)
                        skTags = core.ExtraTags.ToList();
                }

                string templateId = string.IsNullOrWhiteSpace(c.CustomCardId) ? c.TemplateId.ToString() : c.CustomCardId!;
                CardTemplate? tpl = repo?.GetCard(templateId)
                    ?? HextechAugmentCatalog.TryGetVirtualSkillTemplate(templateId);

                return new GhostSkill
                {
                    TemplateId = templateId,
                    InternalName = tpl?.InternalName ?? "",
                    ZhName = tpl != null ? ResolveCardZhName(tpl, repo) : "",
                    Tier = c.Tier.ToString(),
                    PermanentAttributes = skPerm,
                    PermanentAdd = skAdd,
                    PermanentMult = skMult,
                    ExtraTags = skTags,
                };
            })
            .ToList();

        var socketEffects = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect)
            .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .Select(c =>
            {
                Dictionary<string, int>? sePerm = null;
                if (c.CoreCard != null && (c.CoreCard.PermanentAdd.Count > 0 || c.CoreCard.PermanentMult.Count > 0))
                {
                    sePerm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var k in c.CoreCard.PermanentAdd.Keys.Concat(c.CoreCard.PermanentMult.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (IsDerivedGhostAttributeKey(k)) continue;
                        double baseVal = c.CoreCard.BaseAttributes.GetValueOrDefault(k, 0);
                        double addVal = c.CoreCard.PermanentAdd.GetValueOrDefault(k, 0);
                        double mult = c.CoreCard.PermanentMult.GetValueOrDefault(k, 1.0);
                        int unscaled = (int)Math.Round((baseVal + addVal) * mult);
                        if (Math.Abs(unscaled - baseVal) > 0.001)
                            sePerm[k] = unscaled;
                    }
                    if (sePerm.Count == 0) sePerm = null;
                }
                return new GhostSocketEffect
                {
                    Slot = Math.Clamp(c.Socket.HasValue ? (int)c.Socket.Value : (c.CoreCard?.StartSlot ?? 0), 0, 9),
                    TemplateId = string.IsNullOrWhiteSpace(c.CustomCardId) ? c.TemplateId.ToString() : c.CustomCardId!,
                    Tier = c.Tier.ToString(),
                    Enchantment = c.Enchantment?.ToString(),
                    PermanentAttributes = sePerm,
                };
            })
            .ToList();

        return (items, skills, socketEffects);
    }

    /// <summary>P0-3：在会话门闩内轻量提取的不可变真人 PvP 幽灵提交快照，可在 HTTP 回包后再异步落库与增量入池。</summary>
    public sealed class PreparedPlayerGhost
    {
        internal GhostBoard Board { get; init; } = null!;
        internal Persistence.PvpGhostRow DbRow { get; init; } = null!;
    }

    /// <summary>在调用线程捕获当前玩家盘面的不可变幽灵快照（零 SQLite I/O、零全索引重建）。</summary>
    public PreparedPlayerGhost? PreparePlayerGhost(
        RunState run,
        bool isCustomRule = false,
        string? poolPartition = null)
    {
        if (run == null) return null;
        if (run.CustomRules?.ShouldSkipGhostPool == true)
            return null;

        string resolvedPartition = NormalizePartition(
            poolPartition ?? run.CustomRules?.ResolveGhostPoolPartition(),
            isCustomRule || run.IsCustomRuleRun);
        if (string.Equals(resolvedPartition, "none", StringComparison.OrdinalIgnoreCase))
            return null;

        bool effectiveCustom = isCustomRule
            || run.IsCustomRuleRun
            || !string.Equals(resolvedPartition, StandardPartition, StringComparison.OrdinalIgnoreCase);

        int day = (int)Math.Max(1u, run.Day);
        string boardId = $"player_{run.RunId}_d{day}";

        lock (_writeLock)
        {
            if (_knownBoardIds.Contains(boardId))
                return null;
        }

        var (items, skills, socketEffects) = ExtractRunBoardComponents(run, repo: null);

        if (items.Count == 0)
            return null;

        int wins = (int)run.Victories;
        int losses = (int)run.Defeats;
        int healthMax = Math.Max(100, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth));
        int healthRegen = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthRegen, 0));
        int gold = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0));
        int income = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, GameDefaults.StartingIncome));
        int pdr = Math.Clamp(run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.PercentDamageReduction, 0), 0, 100);
        int critChance = Enum.TryParse<EPlayerAttributeType>("CritChance", ignoreCase: true, out var critAttrRec)
            ? Math.Clamp(run.PlayerAttributes.GetValueOrDefault(critAttrRec, 0), 0, 100)
            : 0;
        int prestige = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, GameDefaults.StartingPrestige);
        int level = Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1));
        int unlockedSlots = run.UnlockedSlots > 0 ? run.UnlockedSlots : DefaultUnlockedMaskForDay(day);
        string hero = run.Hero == EHero.Common ? "Vanessa" : run.Hero.ToString();

        string powerBucket = wins >= Math.Max(1, day - 1)
            ? "Strong"
            : losses >= wins + 2
                ? "Weak"
                : "Normal";
        double estWr = Math.Clamp(0.45 + wins * 0.05 - losses * 0.04, 0.15, 0.95);

        var payload = new StoredGhostBoardPayload
        {
            BoardId = boardId,
            PowerBucket = powerBucket,
            EstimatedWinRate = estWr,
            IsCustomRule = effectiveCustom,
            PoolPartition = resolvedPartition,
            HealthRegen = healthRegen,
            Gold = gold,
            Income = income,
            CritChance = critChance,
            PercentDamageReduction = pdr,
            Items = items,
            Skills = skills,
            SocketEffects = socketEffects.Count > 0 ? socketEffects : null,
        };

        string currentGameDataHash = _currentGameDataHash;
        string ownerAccountId = Persistence.NormalizeGhostAccountId(run.AccountId);
        string sourceRunId = run.RunId?.Trim() ?? "";
        var now = DateTime.UtcNow;

        var board = new GhostBoard
        {
            BoardId = boardId,
            Day = day,
            Hero = hero,
            Level = level,
            HealthMax = healthMax,
            HealthRegen = healthRegen,
            Gold = gold,
            Income = income,
            CritChance = critChance,
            PercentDamageReduction = pdr,
            Prestige = prestige,
            Wins = wins,
            Losses = losses,
            UnlockedSlotsMask = unlockedSlots,
            PowerBucket = powerBucket,
            EstimatedWinRate = estWr,
            IsPlayerGhost = true,
            IsCustomRule = effectiveCustom,
            PoolPartition = resolvedPartition,
            GameDataHash = currentGameDataHash,
            AccountId = ownerAccountId,
            SourceRunId = sourceRunId,
            RecordedAtUtc = now,
            Items = items,
            Skills = skills,
            SocketEffects = socketEffects.Count > 0 ? socketEffects : null,
        };

        // 标准分区拒绝超血脏镜像；自定义/无尽高分区分允许其真实强度入专属分区，绝不污染标准池
        if (!effectiveCustom && !IsSaneGhostForDay(board, day))
            return null;

        // Phase 0 漏洞 #4 根治：统一由权威 GameModeCatalog 解析（补齐 HextechAugments 及 (Mode, IsEndless) 组合分区）
        string effectiveModeId = GameModeCatalog.ResolveGhostRowModeId(run.CustomRules, effectiveCustom, resolvedPartition);

        string boardJson = JsonSerializer.Serialize(payload, JsonOpts);

        var dbRow = new Persistence.PvpGhostRow(
            Id: 0,
            Day: day,
            Hero: hero,
            Wins: wins,
            Losses: losses,
            HealthMax: healthMax,
            Prestige: prestige,
            Level: level,
            UnlockedSlots: unlockedSlots,
            BoardJson: boardJson,
            CreatedAt: now,
            IsCustomRule: effectiveCustom,
            ModeId: effectiveModeId,
            PoolPartition: resolvedPartition,
            GameDataHash: currentGameDataHash,
            AccountId: ownerAccountId,
            SourceRunId: sourceRunId);

        return new PreparedPlayerGhost { Board = board, DbRow = dbRow };
    }

    /// <summary>将预先捕获的不可变玩家幽灵快照落库 SQLite 并以 O(单桶) 增量更新内存索引（零全池 LOH 拷贝）。</summary>
    public GhostBoard? CommitPreparedPlayerGhost(PreparedPlayerGhost? prepared, Persistence db)
    {
        if (prepared == null || db == null) return null;

        var board = prepared.Board;
        lock (_writeLock)
        {
            if (_knownBoardIds.Contains(board.BoardId))
                return null;
        }

        // D2-P1-10 & v15.6 A3：完整传入 ModeId / PoolPartition / GameDataHash（单一权威持久化于数据库列，绝不写入 payload JSON）
        db.InsertPvpGhost(prepared.DbRow);

        lock (_writeLock)
        {
            var entry = CreateInMemoryEntry(board);
            if (AddEntryUnlocked(entry, out var bucketKey, out var evicted))
                ApplyIncrementalBucketUpdateUnlocked(bucketKey, entry, evicted);
        }

        return board;
    }

    public GhostBoard? RecordPlayerGhost(
        RunState run,
        Persistence db,
        bool isCustomRule = false,
        string? poolPartition = null)
    {
        if (run == null || db == null) return null;
        var prepared = PreparePlayerGhost(run, isCustomRule, poolPartition);
        return CommitPreparedPlayerGhost(prepared, db);
    }

    /// <summary>
    /// 按 <c>(poolPartition, day)</c> 无锁快速匹配对手镜像（零锁竞争，亚毫秒级返回）：
    /// - 标准模式（<c>partition == "standard"</c>）100% 屏蔽任何非标准/自定义/Mod 镜像，且 Day 16+ 统一聚合全部 <c>Day &gt;= 13</c> 桶 1:1 混抽；
    /// - 无尽爬塔 Day 11+ 若同层专属样本不足 5 条，Day 11~15 从 <c>Day &gt;= 10</c> 强盘抽底板，Day 16+ 从 <c>Day &gt;= 13</c> 强盘（<c>LateDay13PlusStrongOrMeta</c>）抽底板再按 <see cref="EndlessTowerScaler"/> 相对倍率强化；
    /// - 向后兼容旧 7 参数签名。
    /// </summary>
    public GhostBoard PickOpponent(
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo = null,
        bool includeCustomRuleGhosts = false,
        string? poolPartition = null)
        => PickOpponent(
            day,
            playerWins,
            playerLosses,
            rng,
            repo,
            includeCustomRuleGhosts,
            poolPartition,
            recentOpponentHeroes: null);

    /// <summary>
    /// 按 <c>(poolPartition, day)</c> 匹配对手镜像，并结合本局已交手英雄历史 <paramref name="recentOpponentHeroes"/>
    /// 执行「防连续同英雄 + 单局频次平滑」约束（杜绝 5 天遇到 4 天同英雄）。
    /// </summary>
    public GhostBoard PickOpponent(
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        bool includeCustomRuleGhosts,
        string? poolPartition,
        IReadOnlyList<string>? recentOpponentHeroes)
        => PickOpponent(
            day,
            playerWins,
            playerLosses,
            rng,
            repo,
            includeCustomRuleGhosts,
            poolPartition,
            recentOpponentHeroes,
            filter: null);

    /// <summary>
    /// 按 <c>(poolPartition, day)</c> 匹配对手镜像，支持防撞自身（排除当前账号/当前局/本局已交手镜像）与单机小池五级优雅降级兜底，
    /// 同时结合 <paramref name="recentOpponentHeroes"/> 执行英雄防连碰与频次平滑。
    /// </summary>
    public GhostBoard PickOpponent(
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        bool includeCustomRuleGhosts,
        string? poolPartition,
        IReadOnlyList<string>? recentOpponentHeroes,
        GhostMatchFilter? filter)
    {
        var snap = _index;
        int effectiveDay = Math.Max(1, day);
        string targetPartition = NormalizePartition(poolPartition, includeCustomRuleGhosts);
        var normFilter = new NormalizedMatchFilter(filter);

        // 1. 无尽爬塔高层（Day 11+，统一覆盖纯无尽 endless_tower 及所有组合无尽分区如 hextech+endless / mod:xxx+endless_tower 等）：
        //    优先专属目标无尽分区同层「非自身合法」真人池（>=5条）；
        //    不足时 Day 11~15 由 Day >= 10 强盘、Day 16+ 由 Day >= 13 强盘（LateDay13PlusStrongOrMeta，不设 15 天上限）抽底板并升阶附魔构造。
        //    单机玩家自己打满 5 局不再锁死在自身镜像内，改由强盘底板缩放对抗；无静态底库极端小池仍平滑降级兜底。
        if (IsEndlessPartition(targetPartition) && effectiveDay > 10)
        {
            snap.Buckets.TryGetValue(new BucketKey(targetPartition, effectiveDay), out var endlessBucket);
            if (endlessBucket != null
                && CountMatching(endlessBucket.All, normFilter, ExclusionLevel.Strict) >= 5)
            {
                var picked = PickFromBucket(
                    endlessBucket, effectiveDay, playerWins, playerLosses, rng, repo,
                    isStandardPartition: false, recentOpponentHeroes, normFilter, ExclusionLevel.Strict);
                if (picked != null) return picked;
            }

            GhostIndexEntry[] strongPool = effectiveDay > 15 && snap.LateDay13PlusStrongOrMeta.Length > 0
                ? snap.LateDay13PlusStrongOrMeta
                : snap.HighDayStrongOrMeta;
            GhostIndexEntry[] tieredPool = FilterPoolByEndlessTier(strongPool, effectiveDay, rng);
            GhostBoard? baseStrong = TryMaterializeRandom(tieredPool, rng, repo, recentOpponentHeroes, normFilter, ExclusionLevel.Strict)
                ?? (tieredPool != strongPool
                    ? TryMaterializeRandom(strongPool, rng, repo, recentOpponentHeroes, normFilter, ExclusionLevel.Strict)
                    : null);
            if (baseStrong != null)
                return BuildScaledEndlessGhost(baseStrong, effectiveDay, rng, repo, EndlessTiers, targetPartition);

            // 若标准强盘在严格级无命中，先尝试标准池严格级，再尝试同无尽分区的低层真人镜像（11 <= d < effectiveDay，保留真实 SourceDay 做相对缩放）
            GhostBoard? strictStd = TryPickStandardBucket(
                snap, effectiveDay, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, ExclusionLevel.Strict);
            if (strictStd != null)
                return BuildScaledEndlessGhost(strictStd, effectiveDay, rng, repo, EndlessTiers, targetPartition);

            GhostBoard? strictLowerEndless = TryPickLowerEndlessFloorBucket(
                snap, targetPartition, effectiveDay, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, ExclusionLevel.Strict);
            if (strictLowerEndless != null)
                return BuildScaledEndlessGhost(strictLowerEndless, effectiveDay, rng, repo, EndlessTiers, targetPartition);

            if (normFilter.HasAnyFilter)
            {
                ReadOnlySpan<ExclusionLevel> degradedLevels =
                [
                    ExclusionLevel.RelaxSelfAfterCooldown,
                    ExclusionLevel.RelaxSelfExcludeLatestRun,
                    ExclusionLevel.RelaxSelfCooldown,
                    ExclusionLevel.RelaxFacedBoards,
                    ExclusionLevel.Unfiltered,
                ];
                for (int li = 0; li < degradedLevels.Length; li++)
                {
                    var lvl = degradedLevels[li];
                    if (endlessBucket != null && endlessBucket.All.Length >= 5)
                    {
                        var degEndless = PickFromBucket(
                            endlessBucket, effectiveDay, playerWins, playerLosses, rng, repo,
                            isStandardPartition: false, recentOpponentHeroes, normFilter, lvl);
                        if (degEndless != null) return degEndless;
                    }
                    var degStrong = TryMaterializeRandom(tieredPool, rng, repo, recentOpponentHeroes, normFilter, lvl)
                        ?? (tieredPool != strongPool ? TryMaterializeRandom(strongPool, rng, repo, recentOpponentHeroes, normFilter, lvl) : null)
                        ?? TryPickStandardBucket(snap, effectiveDay, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, lvl)
                        ?? TryPickLowerEndlessFloorBucket(snap, targetPartition, effectiveDay, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, lvl);
                    if (degStrong != null)
                        return BuildScaledEndlessGhost(degStrong, effectiveDay, rng, repo, EndlessTiers, targetPartition);
                }
            }

            // 极端空池无尽兜底：使用基准天(<=10)满装带技能底板，防止 ComputeRelativeScaling(day, day) 锁死 1.0x
            return BuildDynamicFallbackGhost(
                effectiveDay,
                rng,
                repo,
                poolPartition: targetPartition,
                isCustomRule: true,
                recentOpponentHeroes: recentOpponentHeroes,
                validCardIds: _validCardIds,
                endlessTiers: EndlessTiers,
                boardIdPrefix: "fallback");
        }

        // 2. 非标准专属分区：按「排除自身/已遇后的有效样本量」与标准实盘池严格 1:1 等概率混合
        //    （若本分区只有玩家自己的镜像而标准池有非自身实盘，则有效自定义样本为 0，自动跳过自撞直取标准实盘）
        bool isNonStandardPartition = !string.Equals(targetPartition, StandardPartition, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(targetPartition, "none", StringComparison.OrdinalIgnoreCase);
        if (isNonStandardPartition)
        {
            if (effectiveDay > 15)
            {
                int customCount = CountDay13PlusEntries(snap, targetPartition, normFilter, ExclusionLevel.Strict);
                if (customCount > 0)
                {
                    int standardCount = CountDay13PlusEntries(snap, StandardPartition, normFilter, ExclusionLevel.Strict);
                    int combinedCount = customCount + standardCount;
                    if (standardCount == 0 || rng.Next(combinedCount) < customCount)
                    {
                        var picked = PickFromMergedDay13PlusBuckets(
                            snap,
                            targetPartition,
                            effectiveDay,
                            playerWins,
                            playerLosses,
                            rng,
                            repo,
                            recentOpponentHeroes,
                            normFilter,
                            ExclusionLevel.Strict);
                        if (picked != null) return picked;
                    }
                }
            }
            else if (snap.Buckets.TryGetValue(new BucketKey(targetPartition, effectiveDay), out var customBucket)
                && customBucket.All.Length > 0)
            {
                int customCount = CountMatching(customBucket.All, normFilter, ExclusionLevel.Strict);
                if (customCount > 0)
                {
                    int standardCount = snap.Buckets.TryGetValue(new BucketKey(StandardPartition, effectiveDay), out var stdBucket)
                        ? CountMatching(stdBucket.All, normFilter, ExclusionLevel.Strict)
                        : 0;
                    int combinedCount = customCount + standardCount;
                    if (standardCount == 0 || rng.Next(combinedCount) < customCount)
                    {
                        var picked = PickFromBucket(
                            customBucket, effectiveDay, playerWins, playerLosses, rng, repo,
                            isStandardPartition: false, recentOpponentHeroes, normFilter, ExclusionLevel.Strict);
                        if (picked != null) return picked;
                    }
                }
            }
        }

        // 3. 标准分区（或自定义分区有效样本不足时的只读回退），无底库/极小池时按五级降级兜底
        return PickStandardBucketOrFallback(
            snap,
            effectiveDay,
            playerWins,
            playerLosses,
            rng,
            repo,
            recentOpponentHeroes,
            fallbackSyntheticDay: null,
            normFilter: normFilter,
            customFallbackPartition: isNonStandardPartition ? targetPartition : null);
    }

    /// <summary>
    /// 在同无尽分区的低层桶（11 &lt;= d &lt; targetDay）中按天数降序寻找合法真人镜像底板，
    /// 保留其真实 SourceDay 以支持 P0-43 精确相对缩放（如 Day 25 -&gt; Day 30）。
    /// </summary>
    private GhostBoard? TryPickLowerEndlessFloorBucket(
        GhostIndexSnapshot snap,
        string targetPartition,
        int targetDay,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes,
        NormalizedMatchFilter normFilter,
        ExclusionLevel level)
    {
        if (targetDay <= 11 || snap.Buckets.Count == 0)
            return null;

        var lowerDays = new List<int>();
        foreach (var key in snap.Buckets.Keys)
        {
            if (key.Day >= 11 && key.Day < targetDay
                && string.Equals(key.Partition, targetPartition, StringComparison.OrdinalIgnoreCase))
            {
                lowerDays.Add(key.Day);
            }
        }
        if (lowerDays.Count == 0)
            return null;

        lowerDays.Sort((a, b) => b.CompareTo(a));
        for (int i = 0; i < lowerDays.Count; i++)
        {
            int d = lowerDays[i];
            if (!snap.Buckets.TryGetValue(new BucketKey(targetPartition, d), out var bucket) || bucket.All.Length == 0)
                continue;
            var picked = PickFromBucket(
                bucket, d, playerWins, playerLosses, rng, repo,
                isStandardPartition: false, recentOpponentHeroes, normFilter, level);
            if (picked != null)
                return picked;
        }
        return null;
    }

    private static bool IsSameAccount(GhostIndexEntry e, in NormalizedMatchFilter filter)
        => filter.ExcludeAccountId != null
           && e.AccountId != null
           && string.Equals(e.AccountId, filter.ExcludeAccountId, StringComparison.OrdinalIgnoreCase);

    private static bool IsSameRun(GhostIndexEntry e, in NormalizedMatchFilter filter)
        => filter.ExcludeRunId != null
           && e.SourceRunId != null
           && string.Equals(e.SourceRunId, filter.ExcludeRunId, StringComparison.OrdinalIgnoreCase);

    private static bool IsAlreadyFaced(GhostIndexEntry e, in NormalizedMatchFilter filter)
        => filter.ExcludeBoardIds != null
           && !string.IsNullOrEmpty(e.BoardId)
           && filter.ExcludeBoardIds.Contains(e.BoardId);

    private static bool MatchesFilter(
        GhostIndexEntry e,
        in NormalizedMatchFilter filter,
        ExclusionLevel level,
        string? latestSelfRunId = null)
    {
        if (!filter.HasAnyFilter || level == ExclusionLevel.Unfiltered)
            return true;

        if (IsSameRun(e, filter))
            return false;

        if (level == ExclusionLevel.RelaxFacedBoards)
            return true;

        if (IsAlreadyFaced(e, filter))
            return false;

        if (level == ExclusionLevel.RelaxSelfCooldown)
            return true;

        if (!IsSameAccount(e, filter))
            return true;

        return level switch
        {
            ExclusionLevel.Strict => false,
            ExclusionLevel.RelaxSelfAfterCooldown => e.RecordedAtUtcTicks > 0 && e.RecordedAtUtcTicks < filter.CooldownCutoffUtcTicks,
            ExclusionLevel.RelaxSelfExcludeLatestRun =>
                string.IsNullOrEmpty(latestSelfRunId)
                || string.IsNullOrEmpty(e.SourceRunId)
                || !string.Equals(e.SourceRunId, latestSelfRunId, StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    private static int CountMatching(
        GhostIndexEntry[] entries,
        in NormalizedMatchFilter filter,
        ExclusionLevel level,
        string? latestSelfRunId = null)
    {
        if (!filter.HasAnyFilter || level == ExclusionLevel.Unfiltered)
            return entries.Length;

        int count = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            if (MatchesFilter(entries[i], filter, level, latestSelfRunId))
                count++;
        }
        return count;
    }

    private static string? ResolveLatestSelfRunId(
        IReadOnlyList<GhostIndexEntry> entries,
        in NormalizedMatchFilter filter)
    {
        if (filter.ExcludeAccountId == null || entries.Count == 0)
            return null;

        string? latestRun = null;
        long maxTicks = long.MinValue;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (!IsSameAccount(e, filter) || IsSameRun(e, filter) || IsAlreadyFaced(e, filter))
                continue;
            if (string.IsNullOrEmpty(e.SourceRunId))
                continue;
            if (e.RecordedAtUtcTicks >= maxTicks)
            {
                maxTicks = e.RecordedAtUtcTicks;
                latestRun = e.SourceRunId;
            }
        }
        return latestRun;
    }

    private static string? ResolveLatestSelfRunId(
        List<(int Day, DayPartitionBucket Bucket)> buckets,
        in NormalizedMatchFilter filter)
    {
        if (filter.ExcludeAccountId == null || buckets.Count == 0)
            return null;

        string? latestRun = null;
        long maxTicks = long.MinValue;
        for (int b = 0; b < buckets.Count; b++)
        {
            var arr = buckets[b].Bucket.PlayerGhosts;
            for (int i = 0; i < arr.Length; i++)
            {
                var e = arr[i];
                if (!IsSameAccount(e, filter) || IsSameRun(e, filter) || IsAlreadyFaced(e, filter))
                    continue;
                if (string.IsNullOrEmpty(e.SourceRunId))
                    continue;
                if (e.RecordedAtUtcTicks >= maxTicks)
                {
                    maxTicks = e.RecordedAtUtcTicks;
                    latestRun = e.SourceRunId;
                }
            }
        }
        return latestRun;
    }

    /// <summary>
    /// 按本局已遇对手英雄历史构造多样性分级候选集：
    /// - TierA：非上一场对手英雄 且 属于当前候选集中出场次数最少的英雄（天然实现 8 英雄轮转平滑与零连碰）；
    /// - TierB：仅排除上一场对手英雄（防连续同英雄兜底）。
    /// </summary>
    private static (List<GhostIndexEntry>? BestSmooth, List<GhostIndexEntry>? NonConsecutive) BuildHeroDiversityTiers(
        IReadOnlyList<GhostIndexEntry> candidates,
        IReadOnlyList<string>? recentOpponentHeroes)
    {
        if (candidates.Count == 0 || recentOpponentHeroes == null || recentOpponentHeroes.Count == 0)
            return (null, null);

        byte lastHeroCode = HeroCodeUnknown;
        Span<int> counts = stackalloc int[9];
        int validHistory = 0;
        for (int i = 0; i < recentOpponentHeroes.Count; i++)
        {
            byte hc = EncodeHeroCode(recentOpponentHeroes[i]);
            if (hc == HeroCodeUnknown || hc >= counts.Length) continue;
            counts[hc]++;
            lastHeroCode = hc;
            validHistory++;
        }
        if (validHistory == 0)
            return (null, null);

        int minNonLastCount = int.MaxValue;
        int nonLastTotal = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            byte hc = candidates[i].HeroCode;
            if (hc == HeroCodeUnknown || hc >= counts.Length) continue;
            if (hc == lastHeroCode) continue;
            nonLastTotal++;
            if (counts[hc] < minNonLastCount)
                minNonLastCount = counts[hc];
        }

        if (nonLastTotal == 0)
            return (null, null);

        var bestSmooth = new List<GhostIndexEntry>(Math.Min(candidates.Count, nonLastTotal));
        var nonConsecutive = new List<GhostIndexEntry>(nonLastTotal);
        for (int i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            byte hc = e.HeroCode;
            if (hc == HeroCodeUnknown || hc >= counts.Length || hc == lastHeroCode)
                continue;
            nonConsecutive.Add(e);
            if (counts[hc] == minNonLastCount)
                bestSmooth.Add(e);
        }

        return (bestSmooth.Count > 0 ? bestSmooth : null, nonConsecutive.Count > 0 ? nonConsecutive : null);
    }

    private GhostBoard? TryMaterializeRandom(
        GhostIndexEntry[] entries,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes = null,
        NormalizedMatchFilter normFilter = default,
        ExclusionLevel level = ExclusionLevel.Unfiltered)
    {
        if (entries.Length == 0) return null;

        IReadOnlyList<GhostIndexEntry> poolEntries;
        if (!normFilter.HasAnyFilter || level == ExclusionLevel.Unfiltered)
        {
            poolEntries = entries;
        }
        else
        {
            string? latestSelfRunId = level == ExclusionLevel.RelaxSelfExcludeLatestRun
                ? ResolveLatestSelfRunId(entries, normFilter)
                : null;
            var filtered = new List<GhostIndexEntry>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                if (MatchesFilter(entries[i], normFilter, level, latestSelfRunId))
                    filtered.Add(entries[i]);
            }
            if (filtered.Count == 0)
                return null;
            poolEntries = filtered;
        }

        var (bestSmooth, nonConsecutive) = BuildHeroDiversityTiers(poolEntries, recentOpponentHeroes);
        IReadOnlyList<GhostIndexEntry> source = bestSmooth ?? nonConsecutive ?? poolEntries;
        int maxAttempts = Math.Min(source.Count, 12);
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            var cand = source[rng.Next(source.Count)];
            var board = MaterializeEntry(cand);
            if (board != null && IsGhostBoardCompliant(board, repo))
                return board;
        }
        if (!ReferenceEquals(source, poolEntries))
        {
            int fallbackAttempts = Math.Min(poolEntries.Count, 12);
            for (int attempt = 0; attempt < fallbackAttempts; attempt++)
            {
                var cand = poolEntries[rng.Next(poolEntries.Count)];
                var board = MaterializeEntry(cand);
                if (board != null && IsGhostBoardCompliant(board, repo))
                    return board;
            }
        }
        return null;
    }

    /// <summary>
    /// 统计指定分区下全部 <c>Day &gt;= 13</c> 分桶内满足过滤条件的有效镜像样本总数。
    /// </summary>
    private static int CountDay13PlusEntries(
        GhostIndexSnapshot snap,
        string partition,
        in NormalizedMatchFilter filter = default,
        ExclusionLevel level = ExclusionLevel.Unfiltered)
    {
        int total = 0;
        foreach (var (key, bucket) in snap.Buckets)
        {
            if (key.Day >= 13 && string.Equals(key.Partition, partition, StringComparison.OrdinalIgnoreCase))
                total += CountMatching(bucket.All, filter, level);
        }
        return total;
    }

    /// <summary>
    /// Day 16+ 终局开放池抽取：聚合指定分区下全部 <c>Day &gt;= 13</c> 分桶（涵盖静态 Day 13/14/15/16+ 与本服滚动沉淀的 Day 13+ 真人盘面，不设 15 天上限），
    /// 按 1:1 盘面等概率混池筛选，沿用防撞自身过滤、战绩分档防退化、英雄防连碰平滑及各盘自身天数中位数血量带评估。
    /// </summary>
    private GhostBoard? PickFromMergedDay13PlusBuckets(
        GhostIndexSnapshot snap,
        string partition,
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes,
        NormalizedMatchFilter normFilter = default,
        ExclusionLevel level = ExclusionLevel.Unfiltered)
    {
        var day13PlusBuckets = new List<(int Day, DayPartitionBucket Bucket)>();
        int totalRealCommunityPreferred = 0;
        int totalAllEntries = 0;
        foreach (var (key, bucket) in snap.Buckets)
        {
            if (key.Day >= 13 && string.Equals(key.Partition, partition, StringComparison.OrdinalIgnoreCase))
            {
                day13PlusBuckets.Add((key.Day, bucket));
                totalRealCommunityPreferred += bucket.RealCommunityPreferred.Length;
                totalAllEntries += bucket.All.Length;
            }
        }
        if (day13PlusBuckets.Count == 0)
            return null;

        // 按天数升序固定遍历顺序，保证同种子随机抽样的跨运行确定性
        day13PlusBuckets.Sort(static (a, b) => a.Day.CompareTo(b.Day));

        string? latestSelfRunId = level == ExclusionLevel.RelaxSelfExcludeLatestRun
            ? ResolveLatestSelfRunId(day13PlusBuckets, normFilter)
            : null;

        bool preferRealCommunity = totalRealCommunityPreferred > 0
            && (totalRealCommunityPreferred >= 30 || rng.NextDouble() < 0.90);

        int preferredBucketMask = playerLosses >= playerWins + 2
            ? ((1 << PowerBucketWeak) | (1 << PowerBucketNormal))
            : (day >= 3 && playerWins >= day - 1)
                ? ((1 << PowerBucketStrong) | (1 << PowerBucketNormal) | (1 << PowerBucketMetaBoss))
                : ((1 << PowerBucketNormal) | (1 << PowerBucketStrong));

        int estimatedCapacity = Math.Max(16, preferRealCommunity ? totalRealCommunityPreferred + 32 : totalAllEntries);
        var tier1 = new List<GhostIndexEntry>(Math.Min(estimatedCapacity, 512));
        var tier2 = new List<GhostIndexEntry>(Math.Min(estimatedCapacity, 1024));
        var fallback = new List<GhostIndexEntry>(estimatedCapacity);
        // preferRealCommunity 为真时 RealCommunityPreferred（!IsPlayerGhost）与 PlayerGhosts（IsPlayerGhost）天然互斥且跨桶 BoardId 全局唯一，免去热路径数千次哈希开销
        HashSet<string>? seenBoardIds = preferRealCommunity
            ? null
            : new HashSet<string>(estimatedCapacity, StringComparer.OrdinalIgnoreCase);

        void ConsiderCandidate(GhostIndexEntry e)
        {
            if (!MatchesFilter(e, normFilter, level, latestSelfRunId)) return;
            if (seenBoardIds != null && !string.IsNullOrEmpty(e.BoardId) && !seenBoardIds.Add(e.BoardId)) return;

            fallback.Add(e);
            bool bucketHit = ((preferredBucketMask >> e.PowerBucketCode) & 1) != 0;
            int winDiff = Math.Abs(e.Wins - playerWins);
            if (bucketHit && winDiff <= 1)
                tier1.Add(e);
            else if (bucketHit || winDiff <= 2)
                tier2.Add(e);
        }

        // 全部 Day >= 13 桶的社区实盘与本服真人镜像汇总到同一候选池，严格按 1:1 盘面等概率混抽
        for (int bIdx = 0; bIdx < day13PlusBuckets.Count; bIdx++)
        {
            var bucket = day13PlusBuckets[bIdx].Bucket;
            GhostIndexEntry[] staticSource = preferRealCommunity
                ? bucket.RealCommunityPreferred
                : (bucket.StaticPreferred.Length > 0 ? bucket.StaticPreferred : bucket.All);

            for (int i = 0; i < staticSource.Length; i++)
                ConsiderCandidate(staticSource[i]);
            for (int i = 0; i < bucket.PlayerGhosts.Length; i++)
                ConsiderCandidate(bucket.PlayerGhosts[i]);
        }

        if (fallback.Count == 0)
            return null;

        // 合并 Day >= 13 池时按各盘自身 e.Day 评估中位数血量带宽，并防止边缘胜场 tier1 极度稀疏垄断
        return SelectFromTiersWithDiversity(
            tier1, tier2, fallback, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian: true);
    }

    private GhostBoard? TryPickStandardBucket(
        GhostIndexSnapshot snap,
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes,
        NormalizedMatchFilter normFilter,
        ExclusionLevel level)
    {
        if (day > 15)
        {
            var mergedPicked = PickFromMergedDay13PlusBuckets(
                snap,
                StandardPartition,
                day,
                playerWins,
                playerLosses,
                rng,
                repo,
                recentOpponentHeroes,
                normFilter,
                level);
            if (mergedPicked != null) return mergedPicked;

            for (int probe = 12; probe >= 10; probe--)
            {
                if (snap.Buckets.TryGetValue(new BucketKey(StandardPartition, probe), out var nearBucket))
                {
                    var picked = PickFromBucket(
                        nearBucket, probe, playerWins, playerLosses, rng, repo,
                        isStandardPartition: true, recentOpponentHeroes, normFilter, level);
                    if (picked != null) return picked;
                }
            }
        }
        else if (snap.Buckets.TryGetValue(new BucketKey(StandardPartition, day), out var exactBucket))
        {
            var picked = PickFromBucket(
                exactBucket, day, playerWins, playerLosses, rng, repo,
                isStandardPartition: true, recentOpponentHeroes, normFilter, level);
            if (picked != null) return picked;
        }

        if (day <= 1)
            return null;

        // 全标准集内按合理区间回退
        var (minHp, maxHp, maxLv) = GetSaneBoundsForDay(day);
        string? latestSelfRunId = level == ExclusionLevel.RelaxSelfExcludeLatestRun
            ? ResolveLatestSelfRunId(snap.StandardAll, normFilter)
            : null;
        var eligible = new List<GhostIndexEntry>();
        foreach (var e in snap.StandardAll)
        {
            if (!MatchesFilter(e, normFilter, level, latestSelfRunId)) continue;
            int effMinHp = e.IsPlayerGhost ? Math.Min(100, minHp) : minHp;
            int effMaxHp = (e.IsPlayerGhost && day == 1) ? 550 : maxHp;
            int effMaxLv = (e.IsPlayerGhost && day == 1) ? 2 : maxLv;
            if (e.HealthMax >= effMinHp && e.HealthMax <= effMaxHp && e.Level >= 1 && e.Level <= effMaxLv)
                eligible.Add(e);
        }
        if (eligible.Count > 0)
        {
            var picked = PickByMedianBandDistributionWithDiversity(
                eligible, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian: day > 15);
            if (picked != null) return picked;
        }

        return null;
    }

    private GhostBoard PickStandardBucketOrFallback(
        GhostIndexSnapshot snap,
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes = null,
        int? fallbackSyntheticDay = null,
        NormalizedMatchFilter normFilter = default,
        string? customFallbackPartition = null)
    {
        // 优先在严格排除级（非自身、非当前局、非本局已遇）下匹配
        var strictPicked = TryPickStandardBucket(
            snap, day, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, ExclusionLevel.Strict);
        if (strictPicked != null) return strictPicked;

        // 单机无静态底库/极小池场景：按冷却外旧局 → 避开最近一局自身 → 避开当前局与已遇盘 → 避开当前局 → 兜底 顺序优雅降级，绝不匹配失败
        if (normFilter.HasAnyFilter)
        {
            ReadOnlySpan<ExclusionLevel> degradedLevels =
            [
                ExclusionLevel.RelaxSelfAfterCooldown,
                ExclusionLevel.RelaxSelfExcludeLatestRun,
                ExclusionLevel.RelaxSelfCooldown,
                ExclusionLevel.RelaxFacedBoards,
                ExclusionLevel.Unfiltered,
            ];
            for (int li = 0; li < degradedLevels.Length; li++)
            {
                var lvl = degradedLevels[li];
                if (!string.IsNullOrEmpty(customFallbackPartition))
                {
                    if (day > 15)
                    {
                        var customDeg = PickFromMergedDay13PlusBuckets(
                            snap, customFallbackPartition, day, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, lvl);
                        if (customDeg != null) return customDeg;
                    }
                    else if (snap.Buckets.TryGetValue(new BucketKey(customFallbackPartition, day), out var customBucket))
                    {
                        var customDeg = PickFromBucket(
                            customBucket, day, playerWins, playerLosses, rng, repo,
                            isStandardPartition: false, recentOpponentHeroes, normFilter, lvl);
                        if (customDeg != null) return customDeg;
                    }
                }

                var stdDeg = TryPickStandardBucket(
                    snap, day, playerWins, playerLosses, rng, repo, recentOpponentHeroes, normFilter, lvl);
                if (stdDeg != null) return stdDeg;
            }
        }

        return BuildDynamicFallbackGhost(
            fallbackSyntheticDay ?? day,
            rng,
            repo,
            poolPartition: customFallbackPartition ?? StandardPartition,
            isCustomRule: !string.IsNullOrEmpty(customFallbackPartition),
            recentOpponentHeroes: recentOpponentHeroes,
            validCardIds: _validCardIds,
            endlessTiers: EndlessTiers,
            boardIdPrefix: "fallback");
    }

    private GhostBoard? PickFromBucket(
        DayPartitionBucket bucket,
        int day,
        int playerWins,
        int playerLosses,
        Random rng,
        GameDataRepository? repo,
        bool isStandardPartition = true,
        IReadOnlyList<string>? recentOpponentHeroes = null,
        NormalizedMatchFilter normFilter = default,
        ExclusionLevel level = ExclusionLevel.Unfiltered)
    {
        // 真实社区/天梯盘面（巴扎++ 十胜库 / 外部天梯统计源实测盘）享有 90% 压倒性优先权，彻底告别胡扯 AI
        GhostIndexEntry[] staticSource;
        if (bucket.RealCommunityPreferred.Length > 0
            && (bucket.RealCommunityPreferred.Length >= 30 || rng.NextDouble() < 0.90))
        {
            staticSource = bucket.RealCommunityPreferred;
        }
        else
        {
            staticSource = bucket.StaticPreferred.Length > 0 ? bucket.StaticPreferred : bucket.All;
        }
        if (staticSource.Length == 0) return null;

        string? latestSelfRunId = level == ExclusionLevel.RelaxSelfExcludeLatestRun
            ? ResolveLatestSelfRunId(bucket.PlayerGhosts, normFilter)
            : null;

        // 使用 byte 位掩码替代字符串数组 + MatchesPowerBucketCode(byte->string) 比较
        int preferredBucketMask = playerLosses >= playerWins + 2
            ? ((1 << PowerBucketWeak) | (1 << PowerBucketNormal))
            : (day >= 3 && playerWins >= day - 1)
                ? ((1 << PowerBucketStrong) | (1 << PowerBucketNormal) | (1 << PowerBucketMetaBoss))
                : ((1 << PowerBucketNormal) | (1 << PowerBucketStrong));

        bool includePlayerSeparately = bucket.PlayerGhosts.Length > 0 && !ReferenceEquals(staticSource, bucket.All);
        int estimatedTotal = staticSource.Length + (includePlayerSeparately ? bucket.PlayerGhosts.Length : 0);
        var tier1 = new List<GhostIndexEntry>(Math.Min(estimatedTotal, 64));
        var tier2 = new List<GhostIndexEntry>(Math.Min(estimatedTotal, 128));
        var fallback = new List<GhostIndexEntry>(estimatedTotal);
        // 静态池在建桶前已通过 _knownBoardIds 全局去重；仅当 staticSource 含 PlayerGhost 且需追加 PlayerGhosts 时才惰性记录少量重复 ID
        HashSet<string>? seenStaticPlayerIds = null;

        void ConsiderCandidate(GhostIndexEntry e)
        {
            if (!MatchesFilter(e, normFilter, level, latestSelfRunId)) return;
            // D2-P1-10：仅标准分区施加 Day 1 血量/等级上限拦截，允许高血自定义/词条分区正常匹配 Day 1 同分区对手
            if (isStandardPartition && day <= 1 && (e.Level > 2 || e.HealthMax > 550)) return;

            fallback.Add(e);
            bool bucketHit = ((preferredBucketMask >> e.PowerBucketCode) & 1) != 0;
            int winDiff = Math.Abs(e.Wins - playerWins);
            if (bucketHit && winDiff <= 1)
                tier1.Add(e);
            else if (bucketHit || winDiff <= 2)
                tier2.Add(e);
        }

        // 所有真实盘面（社区/天梯实盘 + 本服 SQLite 真人镜像）进入同一候选池，严格按 1:1 盘面等概率参与筛选与抽样
        for (int i = 0; i < staticSource.Length; i++)
        {
            var e = staticSource[i];
            if (includePlayerSeparately && e.IsPlayerGhost && !string.IsNullOrEmpty(e.BoardId))
            {
                seenStaticPlayerIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                seenStaticPlayerIds.Add(e.BoardId);
            }
            ConsiderCandidate(e);
        }

        if (includePlayerSeparately)
        {
            for (int i = 0; i < bucket.PlayerGhosts.Length; i++)
            {
                var pe = bucket.PlayerGhosts[i];
                if (seenStaticPlayerIds != null && !string.IsNullOrEmpty(pe.BoardId) && seenStaticPlayerIds.Contains(pe.BoardId))
                    continue;
                ConsiderCandidate(pe);
            }
        }

        if (fallback.Count == 0)
            return null;

        return SelectFromTiersWithDiversity(
            tier1, tier2, fallback, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian: false);
    }

    private GhostBoard? SelectFromTiersWithDiversity(
        List<GhostIndexEntry> tier1,
        List<GhostIndexEntry> tier2,
        List<GhostIndexEntry> fallback,
        int day,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes,
        bool useEntryOwnDayMedian)
    {
        if (fallback.Count == 0) return null;

        // 当真实大池中边缘胜场（如 Day 11+ 连败 wins=0 或自定义高目标胜场 wins>=11）导致 tier1 仅剩 <16 条时，
        // 拒绝把几千条盘面缩成 1 条孤岛造成 100% 垄断，自动合并 tier1∪tier2（不足时落回 fallback）；极小测试池则保留严格分层。
        bool widenSparseTiers = fallback.Count >= MinTierDiversityThreshold;

        if (tier1.Count > 0 && (!widenSparseTiers || tier1.Count >= MinTierDiversityThreshold))
        {
            var picked = PickByMedianBandDistributionWithDiversity(tier1, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian);
            if (picked != null) return picked;
        }

        if (tier2.Count > 0)
        {
            if (widenSparseTiers && tier1.Count > 0 && tier1.Count < MinTierDiversityThreshold)
            {
                int mergedCount = tier1.Count + tier2.Count;
                if (mergedCount >= MinTierDiversityThreshold)
                {
                    var merged12 = new List<GhostIndexEntry>(mergedCount);
                    merged12.AddRange(tier1);
                    merged12.AddRange(tier2);
                    var picked = PickByMedianBandDistributionWithDiversity(merged12, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian);
                    if (picked != null) return picked;
                }
            }
            else if (!widenSparseTiers || tier2.Count >= MinTierDiversityThreshold)
            {
                var picked = PickByMedianBandDistributionWithDiversity(tier2, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian);
                if (picked != null) return picked;
            }
        }

        return PickByMedianBandDistributionWithDiversity(fallback, day, rng, repo, recentOpponentHeroes, useEntryOwnDayMedian);
    }

    private GhostBoard? PickByMedianBandDistributionWithDiversity(
        List<GhostIndexEntry> candidates,
        int day,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes,
        bool useEntryOwnDayMedian = false)
    {
        if (candidates.Count == 0) return null;
        if (recentOpponentHeroes is { Count: > 0 })
        {
            var (bestSmooth, nonConsecutive) = BuildHeroDiversityTiers(candidates, recentOpponentHeroes);
            if (bestSmooth is { Count: > 0 })
            {
                var picked = PickByMedianBandDistribution(bestSmooth, day, rng, repo, useEntryOwnDayMedian);
                if (picked != null) return picked;
            }
            if (nonConsecutive is { Count: > 0 })
            {
                var picked = PickByMedianBandDistribution(nonConsecutive, day, rng, repo, useEntryOwnDayMedian);
                if (picked != null) return picked;
            }
        }
        return PickByMedianBandDistribution(candidates, day, rng, repo, useEntryOwnDayMedian);
    }

    private static bool ContainsBucket(string[] buckets, string target)
    {
        for (int i = 0; i < buckets.Length; i++)
        {
            if (string.Equals(buckets[i], target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>静态兼容桥接（供历史反射单测校验未知模板/技能/槽位拦截，内部统一委派 IsGhostBoardCompliantStatic）。</summary>
    private static bool HasInvalidRepoItem(GhostBoard board, GameDataRepository? repo)
        => !IsGhostBoardCompliantStatic(board, repo, validCardIds: null);

    /// <summary>
    /// B122 统一幽灵镜像合规校验入口（单一真源，供抽样匹配、RunEngine 预览锁板复验与 LoadFromDb 共享）：
    /// 拦截未知英雄、缺失于当前 GameData.db、类型错配、占位/空/过期 .mat 立绘（防客户端回退 Temporary Art）、
    /// 未发布 Never/调试卡及客户端资产白名单缺失卡；编排台 custom / sandbox 与自定义 Mod/合成测试模板自动豁免。
    /// </summary>
    public bool IsGhostBoardCompliant(
        GhostBoard? board,
        GameDataRepository? repo,
        IReadOnlySet<string>? validCardIdsOverride = null,
        bool enforceWhitelist = true)
    {
        if (board == null || board.Items == null || board.Items.Count == 0)
            return false;

        // 热路径无锁 O(1) 模板合规快检（仅当所有物品/技能/槽位全部命中预建合规集合时直接返回 true，任意未命中无缝回落精确慢路径）
        if (validCardIdsOverride == null && enforceWhitelist && repo != null)
        {
            var cache = GetOrBuildComplianceCache(repo);
            if (!IsExemptFromCrossVersionSanitization(board.Source))
            {
                if (!string.IsNullOrWhiteSpace(board.Hero) && !IsSupportedClientHero(board.Hero))
                    return false;

                bool allFastCompliant = true;
                var items = board.Items;
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if (it == null || string.IsNullOrEmpty(it.TemplateId) || !cache.CompliantItemIds.Contains(it.TemplateId))
                    {
                        allFastCompliant = false;
                        break;
                    }
                }
                if (allFastCompliant && board.Skills != null)
                {
                    var skills = board.Skills;
                    for (int i = 0; i < skills.Count; i++)
                    {
                        var sk = skills[i];
                        if (sk == null || string.IsNullOrEmpty(sk.TemplateId) || !cache.CompliantSkillIds.Contains(sk.TemplateId))
                        {
                            allFastCompliant = false;
                            break;
                        }
                    }
                }
                if (allFastCompliant && board.SocketEffects != null)
                {
                    var sockets = board.SocketEffects;
                    for (int i = 0; i < sockets.Count; i++)
                    {
                        var se = sockets[i];
                        if (se == null || string.IsNullOrEmpty(se.TemplateId) || !cache.CompliantSocketEffectIds.Contains(se.TemplateId))
                        {
                            allFastCompliant = false;
                            break;
                        }
                    }
                }
                if (allFastCompliant)
                    return true;
            }
            return IsGhostBoardCompliantCore(board, repo, cache.EffectiveWhitelist, out _);
        }

        var effectiveWhitelist = ResolveEffectiveWhitelist(repo, validCardIdsOverride, enforceWhitelist);
        return IsGhostBoardCompliantCore(board, repo, effectiveWhitelist, out _);
    }

    /// <summary>静态无实例合规校验入口（供仅持有 GameDataRepository 与显式白名单的调用方/单测使用）。</summary>
    public static bool IsGhostBoardCompliantStatic(
        GhostBoard? board,
        GameDataRepository? repo,
        IReadOnlySet<string>? validCardIds = null)
        => IsGhostBoardCompliantCore(board, repo, validCardIds, out _);

    private static bool IsGhostBoardCompliantCore(
        GhostBoard? board,
        GameDataRepository? repo,
        IReadOnlySet<string>? validCardIds,
        out string? failureReason)
    {
        failureReason = null;
        if (board == null || board.Items == null || board.Items.Count == 0)
        {
            failureReason = "empty_board";
            return false;
        }

        bool isExempt = IsExemptFromCrossVersionSanitization(board.Source);
        if (!isExempt && !string.IsNullOrWhiteSpace(board.Hero) && !IsSupportedClientHero(board.Hero))
        {
            failureReason = "unsupported_hero";
            return false;
        }

        bool hasWhitelist = validCardIds is { Count: > 0 };
        if (repo == null && !hasWhitelist)
            return true;

        for (int i = 0; i < board.Items.Count; i++)
        {
            var it = board.Items[i];
            if (it == null || string.IsNullOrWhiteSpace(it.TemplateId))
            {
                failureReason = "item_empty_template_id";
                return false;
            }
            if (repo != null)
            {
                var tpl = repo.GetCard(it.TemplateId);
                if (tpl == null)
                {
                    failureReason = "item_missing_in_repo";
                    return false;
                }
                if (IsBlockedOrPlaceholderGhostItemTemplate(tpl, isExempt, validCardIds, out string? itemReason))
                {
                    failureReason = itemReason ?? "item_blocked_or_placeholder";
                    return false;
                }
            }
            else if (hasWhitelist && !isExempt && !validCardIds!.Contains(it.TemplateId.Trim()))
            {
                failureReason = "item_not_in_asset_whitelist";
                return false;
            }
        }

        if (board.Skills != null)
        {
            for (int i = 0; i < board.Skills.Count; i++)
            {
                var sk = board.Skills[i];
                if (sk == null || string.IsNullOrWhiteSpace(sk.TemplateId))
                {
                    failureReason = "skill_empty_template_id";
                    return false;
                }
                if (repo != null)
                {
                    var tpl = repo.GetCard(sk.TemplateId)
                        ?? HextechAugmentCatalog.TryGetVirtualSkillTemplate(sk.TemplateId);
                    if (tpl == null)
                    {
                        failureReason = "skill_missing_in_repo";
                        return false;
                    }
                    if (IsBlockedGhostSkillTemplate(tpl, isExempt, validCardIds, out string? skillReason))
                    {
                        failureReason = skillReason ?? "skill_blocked_or_placeholder";
                        return false;
                    }
                }
                else if (hasWhitelist
                    && !isExempt
                    && HextechAugmentCatalog.TryGetVirtualSkillTemplate(sk.TemplateId) == null
                    && !validCardIds!.Contains(sk.TemplateId.Trim()))
                {
                    failureReason = "skill_not_in_asset_whitelist";
                    return false;
                }
            }
        }

        if (board.SocketEffects != null && repo != null)
        {
            for (int i = 0; i < board.SocketEffects.Count; i++)
            {
                var se = board.SocketEffects[i];
                if (se == null || string.IsNullOrWhiteSpace(se.TemplateId))
                {
                    failureReason = "socket_empty_template_id";
                    return false;
                }
                var tpl = repo.GetCard(se.TemplateId);
                if (tpl == null)
                {
                    failureReason = "socket_missing_in_repo";
                    return false;
                }
                if (!isExempt
                    && !tpl.IsCustomModCard
                    && !GameDataRepository.IsSyntheticTestTemplate(tpl)
                    && !string.Equals(tpl.Type, "SocketEffect", StringComparison.OrdinalIgnoreCase))
                {
                    failureReason = "socket_wrong_type";
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 对当前池内全部已索引镜像执行只读资产合规扫描（不污染热点 LRU 缓存），产出按原因聚合的审计报告。
    /// </summary>
    public GhostAssetComplianceAuditSummary RunAssetComplianceAudit(
        GameDataRepository repo,
        IReadOnlySet<string>? validCardIdsOverride = null,
        bool enforceWhitelist = true)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var effectiveWhitelist = ResolveEffectiveWhitelist(repo, validCardIdsOverride, enforceWhitelist);
        var entries = _index.AllEntries;
        int scanned = 0;
        int compliant = 0;
        int rejected = 0;
        var reasons = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var samples = new List<string>(16);

        byte[]? rented = null;
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                GhostBoard? board = entry.InMemoryBoard;
                if (board == null && entry.IsDiskBacked)
                {
                    if (rented == null || rented.Length < entry.ByteLength)
                    {
                        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
                        rented = ArrayPool<byte>.Shared.Rent(Math.Max(entry.ByteLength, 8192));
                    }
                    if (TryReadDiskRange(entry.FileOffset, rented.AsSpan(0, entry.ByteLength)))
                        board = ParseLineUtf8(rented.AsSpan(0, entry.ByteLength));
                }
                if (board == null)
                    continue;

                scanned++;
                if (IsGhostBoardCompliantCore(board, repo, effectiveWhitelist, out string? reason))
                {
                    compliant++;
                }
                else
                {
                    rejected++;
                    string r = string.IsNullOrWhiteSpace(reason) ? "unknown" : reason;
                    reasons[r] = reasons.GetValueOrDefault(r, 0L) + 1L;
                    if (samples.Count < 16)
                        samples.Add($"{board.BoardId}:{r}");
                }
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }

        return new GhostAssetComplianceAuditSummary
        {
            ScannedBoards = scanned,
            CompliantBoards = compliant,
            RejectedBoards = rejected,
            WhitelistEnforced = effectiveWhitelist is { Count: > 0 },
            WhitelistSize = effectiveWhitelist?.Count ?? 0,
            RejectionCountsByReason = reasons,
            SampleRejectedBoardIds = samples,
        };
    }

    /// <summary>
    /// 按 <c>endless_ghost_tiers.json</c> 精确抽取不超过 <paramref name="maxTier"/>（如 1 = T0/T1 强盘）的镜像；
    /// 供 Part A 镜中世界空盘兜底（T1）与 Part B BossRush 每 5 波里程碑 PvP 巅峰镜像（T1/T0）复用。
    /// </summary>
    public GhostBoard? PickTieredOpponentForDay(
        int targetDay,
        int maxTier,
        Random rng,
        GameDataRepository? repo,
        int minTier = 0)
    {
        if (!EndlessTiers.IsLoaded)
            return null;

        var snap = _index;
        int clampedDay = Math.Clamp(targetDay, 1, 15);
        IReadOnlyList<GhostIndexEntry>? pool = null;
        if (snap.Buckets.TryGetValue(new BucketKey(StandardPartition, clampedDay), out var dayPool) && dayPool.All.Length > 0)
            pool = dayPool.All;
        else
        {
            for (int d = Math.Min(clampedDay, 15); d >= 1; d--)
            {
                if (snap.Buckets.TryGetValue(new BucketKey(StandardPartition, d), out var fb) && fb.All.Length > 0)
                {
                    pool = fb.All;
                    break;
                }
            }
        }
        if (pool == null || pool.Count == 0)
            return null;

        var matched = new List<GhostIndexEntry>();
        var looser = new List<GhostIndexEntry>();
        for (int i = 0; i < pool.Count; i++)
        {
            var e = pool[i];
            if (!EndlessTiers.TryGetTier(e.BoardId, out var tierInfo)) continue;
            if (tierInfo.Tier >= minTier && tierInfo.Tier <= maxTier)
                matched.Add(e);
            else if (tierInfo.Tier <= maxTier)
                looser.Add(e);
        }

        var chosenPool = matched.Count > 0 ? matched : (looser.Count > 0 ? looser : null);
        if (chosenPool == null || chosenPool.Count == 0)
            return null;

        int attempts = Math.Min(12, chosenPool.Count);
        for (int a = 0; a < attempts; a++)
        {
            var entry = chosenPool[rng.Next(chosenPool.Count)];
            var board = MaterializeEntry(entry);
            if (board == null || board.Items.Count < 2) continue;
            if (repo != null && !IsGhostBoardCompliant(board, repo)) continue;
            return targetDay > 10 && targetDay > board.Day
                ? BuildScaledEndlessGhost(board, targetDay, rng, repo, EndlessTiers)
                : board;
        }
        return null;
    }

    private GhostIndexEntry[] FilterPoolByEndlessTier(GhostIndexEntry[] pool, int targetDay, Random rng)
    {
        if (!EndlessTiers.IsLoaded || pool.Length == 0)
            return pool;

        int targetTier = EndlessTierIndex.PickTargetTier(targetDay, rng);
        var exact = new List<GhostIndexEntry>(pool.Length / 4);
        var fallback = new List<GhostIndexEntry>(pool.Length / 2);
        int maxAllowedTier = targetDay >= 20 ? 2 : 3; // Day 20+ 彻底踢出 T3

        for (int i = 0; i < pool.Length; i++)
        {
            var e = pool[i];
            if (!EndlessTiers.TryGetTier(e.BoardId, out var tierInfo)) continue;
            if (tierInfo.Tier == targetTier)
                exact.Add(e);
            else if (tierInfo.Tier <= maxAllowedTier)
                fallback.Add(e);
        }

        if (exact.Count > 0) return exact.ToArray();
        if (fallback.Count > 0) return fallback.ToArray();
        return pool;
    }

    private static GhostBoard BuildScaledEndlessGhost(
        GhostBoard source,
        int targetDay,
        Random rng,
        GameDataRepository? repo,
        EndlessTierIndex? endlessTiers = null,
        string? targetPartition = null)
    {
        var scaling = EndlessTowerScaler.Compute(targetDay);
        var upgradedItems = new List<GhostItem>(source.Items.Count);
        int enchantBudget = scaling.GuaranteedRandomEnchantCount;

        for (int i = 0; i < source.Items.Count; i++)
        {
            var it = source.Items[i];
            var curTier = TierHelper.ParseTier(it.Tier);
            var targetTier = curTier < scaling.MinimumGhostItemTier ? scaling.MinimumGhostItemTier : curTier;
            var tpl = repo?.GetCard(it.TemplateId);
            if (tpl != null)
                targetTier = SpawnQueryEngine.ClampToSupportedTier(tpl, targetTier);

            string? ench = it.Enchantment;
            if (string.IsNullOrWhiteSpace(ench) && enchantBudget > 0)
            {
                ench = PickLegalEnchantment(tpl, rng);
                if (!string.IsNullOrWhiteSpace(ench))
                    enchantBudget--;
            }

            upgradedItems.Add(new GhostItem
            {
                Slot = it.Slot,
                Width = it.Width,
                TemplateId = it.TemplateId,
                InternalName = it.InternalName,
                ZhName = it.ZhName,
                Tier = targetTier.ToString(),
                Enchantment = ench,
                PermanentAttributes = new Dictionary<string, int>(it.PermanentAttributes, StringComparer.OrdinalIgnoreCase),
                PermanentAdd = it.PermanentAdd != null ? new Dictionary<string, double>(it.PermanentAdd, StringComparer.OrdinalIgnoreCase) : null,
                PermanentMult = it.PermanentMult != null ? new Dictionary<string, double>(it.PermanentMult, StringComparer.OrdinalIgnoreCase) : null,
                CompletedQuests = it.CompletedQuests != null ? new List<string>(it.CompletedQuests) : null,
                QuestProgress = it.QuestProgress != null ? new Dictionary<string, double>(it.QuestProgress, StringComparer.OrdinalIgnoreCase) : null,
                ExtraTags = it.ExtraTags != null ? new List<string>(it.ExtraTags) : null,
            });
        }

        return new GhostBoard
        {
            BoardId = $"endless_d{targetDay}_{source.BoardId}",
            Day = targetDay,
            SourceDay = source.EffectiveSourceDay,
            TargetDay = targetDay,
            Hero = source.Hero,
            Level = Math.Max(source.Level, targetDay),
            HealthMax = source.HealthMax, // 具体倍率由 CombatModifiers.FromRulesAndDay 统一缩放，防止双重乘算
            HealthRegen = source.HealthRegen,
            Shield = source.Shield,
            Gold = source.Gold,
            Income = source.Income,
            CritChance = source.CritChance,
            PercentDamageReduction = source.PercentDamageReduction,
            Burn = source.Burn,
            Poison = source.Poison,
            Prestige = Math.Max(1, source.Prestige),
            Wins = Math.Max(source.Wins, targetDay - 1),
            Losses = source.Losses,
            UnlockedSlotsMask = 1023,
            PowerBucket = "MetaBoss",
            EstimatedWinRate = Math.Max(0.75, source.EstimatedWinRate),
            IsPlayerGhost = source.IsPlayerGhost,
            IsCustomRule = true,
            PoolPartition = string.IsNullOrWhiteSpace(targetPartition) ? "endless_tower" : targetPartition,
            AccountId = source.AccountId,
            SourceRunId = source.SourceRunId,
            RecordedAtUtc = source.RecordedAtUtc,
            Items = upgradedItems,
            Skills = BuildEndlessGhostSkills(source, targetDay, rng, repo, endlessTiers),
            SocketEffects = source.SocketEffects != null ? new List<GhostSocketEffect>(source.SocketEffects) : null,
        };
    }

    private static List<GhostSkill> BuildEndlessGhostSkills(
        GhostBoard source,
        int targetDay,
        Random rng,
        GameDataRepository? repo,
        EndlessTierIndex? endlessTiers)
    {
        var skills = new List<GhostSkill>(source.Skills.Count + 20);
        var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sk in source.Skills)
        {
            if (skills.Count >= EndlessTierIndex.HardMaxOpponentSkills) break;
            if (string.IsNullOrWhiteSpace(sk.TemplateId)) continue;
            if (existingIds.Add(sk.TemplateId))
                skills.Add(sk);
        }

        // 1) 离线精选战斗技能库补发（总技能数严格封顶 20 枚）
        if (endlessTiers != null && skills.Count < EndlessTierIndex.HardMaxOpponentSkills)
        {
            string[]? boardTags = endlessTiers.TryGetTier(source.BoardId, out var tierEntry) ? tierEntry.Tags : null;
            var bonusSkills = endlessTiers.PickBonusCombatSkills(existingIds, boardTags, targetDay, rng, repo);
            foreach (var (tplId, tier) in bonusSkills)
            {
                if (skills.Count >= EndlessTierIndex.HardMaxOpponentSkills) break;
                var tpl = repo?.GetCard(tplId);
                skills.Add(new GhostSkill
                {
                    TemplateId = tplId,
                    InternalName = tpl?.InternalName ?? tplId,
                    ZhName = tpl?.InternalName ?? tplId,
                    Tier = tier.ToString(),
                });
                existingIds.Add(tplId);
            }
        }

        // 2) Day 50+ 对手非对称战斗海克斯白名单注入（1 -> 2 -> 3 枚，仅限 IsOpponentCombatEligible）
        if (targetDay >= 50)
        {
            var hexPicks = EndlessTierIndex.PickOpponentCombatHextech(targetDay, rng, existingIds);
            foreach (var aug in hexPicks)
            {
                if (!existingIds.Add(HextechAugmentCatalog.VisualBindingPrefix + aug.Id)) continue;
                skills.Add(new GhostSkill
                {
                    TemplateId = HextechAugmentCatalog.VisualBindingPrefix + aug.Id,
                    InternalName = aug.NameEn,
                    ZhName = aug.NameZh,
                    Tier = CardTier.Diamond.ToString(),
                });
            }
        }

        return skills;
    }

    private static string? PickLegalEnchantment(CardTemplate? tpl, Random rng)
    {
        if (tpl?.Enchantments is { Count: > 0 })
        {
            var keys = tpl.Enchantments.Keys
                .Where(k => !Game.ShopEngine.IsDeprecatedEnchantmentName(k))
                .ToList();
            return keys.Count > 0 ? keys[rng.Next(keys.Count)] : null;
        }
        return null;
    }

    private GhostBoard? PickByMedianBandDistribution(
        List<GhostIndexEntry> candidates,
        int day,
        Random rng,
        GameDataRepository? repo,
        bool useEntryOwnDayMedian = false)
    {
        if (candidates.Count == 0) return null;
        double fixedMedian = useEntryOwnDayMedian ? 0 : GetExpectedMedianHealthForDay(day);
        int fixedNormalMin = (int)Math.Round(fixedMedian * 0.70);
        int fixedNormalMax = (int)Math.Round(fixedMedian * 1.80);
        int fixedTailMin = (int)Math.Round(fixedMedian * 2.20);

        var normalAll = new List<GhostIndexEntry>();
        var ultraTail = new List<GhostIndexEntry>();
        var midAll = new List<GhostIndexEntry>();

        for (int i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            int normalMin, normalMax, tailMin;
            if (useEntryOwnDayMedian)
            {
                double entryMedian = GetExpectedMedianHealthForDay(Math.Max(1, (int)e.Day));
                normalMin = (int)Math.Round(entryMedian * 0.70);
                normalMax = (int)Math.Round(entryMedian * 1.80);
                tailMin = (int)Math.Round(entryMedian * 2.20);
            }
            else
            {
                normalMin = fixedNormalMin;
                normalMax = fixedNormalMax;
                tailMin = fixedTailMin;
            }

            if (e.HealthMax >= normalMin && e.HealthMax <= normalMax)
                normalAll.Add(e);
            else if (e.HealthMax > tailMin)
                ultraTail.Add(e);
            else
                midAll.Add(e);
        }

        // 血量带上限封顶（Upper-Bound Cap）而非固定配额：
        // - 极端血量样本稀少时按真实占比抽样（1:1 严格等权，根治单个高/低血玩家镜像独吞 3%~5% 造成百倍放大的问题）；
        // - 极端血量样本偏多时仍严格封顶在 ultraTail <= 3%、midAll <= 2%，维持整体血量分布健康。
        int totalCount = normalAll.Count + midAll.Count + ultraTail.Count;
        if (totalCount == 0) return null;

        double tailProb = ultraTail.Count == 0
            ? 0.0
            : (normalAll.Count > 0 || midAll.Count > 0
                ? Math.Min(0.03, (double)ultraTail.Count / totalCount)
                : 1.0);
        double midProb = midAll.Count == 0
            ? 0.0
            : (normalAll.Count > 0
                ? Math.Min(0.02, (double)midAll.Count / totalCount)
                : Math.Max(0.0, 1.0 - tailProb));

        double roll = rng.NextDouble();
        if (tailProb > 0 && roll < tailProb && ultraTail.Count > 0)
        {
            var picked = DrawValidFromBand(ultraTail, rng, repo);
            if (picked != null) return picked;
        }

        if (midProb > 0 && roll >= tailProb && roll < tailProb + midProb && midAll.Count > 0)
        {
            var picked = DrawValidFromBand(midAll, rng, repo);
            if (picked != null) return picked;
        }

        if (normalAll.Count > 0)
        {
            var picked = DrawValidFromBand(normalAll, rng, repo);
            if (picked != null) return picked;
        }

        if (midAll.Count > 0)
        {
            var picked = DrawValidFromBand(midAll, rng, repo);
            if (picked != null) return picked;
        }

        if (ultraTail.Count > 0)
        {
            var picked = DrawValidFromBand(ultraTail, rng, repo);
            if (picked != null) return picked;
        }

        return null;
    }

    private GhostBoard? DrawValidFromBand(List<GhostIndexEntry> band, Random rng, GameDataRepository? repo)
    {
        // 无放回均匀拒绝采样：抽中不合法项则 swap-remove，保证对剩余合法项保持严格均匀概率分布
        while (band.Count > 0)
        {
            int idx = rng.Next(band.Count);
            var entry = band[idx];
            var board = MaterializeEntry(entry);
            if (board != null && IsGhostBoardCompliant(board, repo))
                return board;

            int last = band.Count - 1;
            band[idx] = band[last];
            band.RemoveAt(last);
        }
        return null;
    }

    private bool AddBoardUnlocked(GhostBoard board)
        => AddEntryUnlocked(CreateInMemoryEntry(board));

    private bool AddEntryUnlocked(GhostIndexEntry entry)
        => AddEntryUnlocked(entry, out _, out _);

    private bool AddEntryUnlocked(GhostIndexEntry entry, out BucketKey bucketKey, out List<GhostIndexEntry>? evicted)
    {
        bucketKey = default;
        evicted = null;
        if (!string.IsNullOrEmpty(entry.BoardId) && !_knownBoardIds.Add(entry.BoardId))
            return false;

        int bucketDay = Math.Clamp((int)entry.Day, 1, 99);
        bucketKey = new BucketKey(entry.Partition, bucketDay);
        if (!_mutableBuckets.TryGetValue(bucketKey, out var list))
        {
            list = new List<GhostIndexEntry>();
            _mutableBuckets[bucketKey] = list;
        }
        list.Add(entry);
        _all.Add(entry);
        // 静态底库镜像永不计入动态配额，仅新写入可淘汰动态真人镜像时才触发单桶配额裁剪（冷启动 O(1) 零扫描）
        evicted = IsEvictablePlayerEntry(entry) ? TrimDayBucketUnlocked(list) : null;
        return true;
    }

    /// <summary>
    /// 解耦静态底库与动态真人上限：仅统计并裁剪当前分桶内满足 <see cref="IsEvictablePlayerEntry"/> 的动态真人镜像，
    /// 超出 <see cref="MaxBoardsPerDayBucket"/> 时按 FIFO 淘汰最老动态真人盘，静态底库盘面永不被占用配额或误淘汰。
    /// </summary>
    private List<GhostIndexEntry>? TrimDayBucketUnlocked(List<GhostIndexEntry> dayList)
    {
        if (dayList.Count <= MaxBoardsPerDayBucket)
            return null;

        int dynamicPlayerCount = 0;
        for (int i = 0; i < dayList.Count; i++)
        {
            if (IsEvictablePlayerEntry(dayList[i]))
                dynamicPlayerCount++;
        }

        if (dynamicPlayerCount <= MaxBoardsPerDayBucket)
            return null;

        List<GhostIndexEntry>? evicted = null;
        while (dynamicPlayerCount > MaxBoardsPerDayBucket)
        {
            int victimIdx = dayList.FindIndex(IsEvictablePlayerEntry);
            if (victimIdx < 0)
                break;

            var victim = dayList[victimIdx];
            dayList.RemoveAt(victimIdx);
            _all.Remove(victim);
            if (!string.IsNullOrEmpty(victim.BoardId))
                _knownBoardIds.Remove(victim.BoardId);
            evicted ??= new List<GhostIndexEntry>();
            evicted.Add(victim);
            dynamicPlayerCount--;
        }
        return evicted;
    }

    private static DayPartitionBucket BuildSingleBucket(List<GhostIndexEntry> list)
    {
        var allArr = list.ToArray();
        var playerList = new List<GhostIndexEntry>();
        var full10List = new List<GhostIndexEntry>();
        var realCommAll = new List<GhostIndexEntry>();
        var realCommFull10 = new List<GhostIndexEntry>();
        var highPower = new List<GhostIndexEntry>();

        for (int i = 0; i < allArr.Length; i++)
        {
            var e = allArr[i];
            if (e.IsPlayerGhost) playerList.Add(e);
            if (e.IsFull10Slots)
                full10List.Add(e);
            if (e.IsRealCommunityGhost)
            {
                realCommAll.Add(e);
                if (e.IsFull10Slots) realCommFull10.Add(e);
            }
            if (e.IsHighPower)
                highPower.Add(e);
        }

        return new DayPartitionBucket
        {
            All = allArr,
            StaticPreferred = full10List.Count > 0 ? full10List.ToArray() : allArr,
            RealCommunityPreferred = realCommFull10.Count >= 16
                ? realCommFull10.ToArray()
                : realCommAll.ToArray(),
            PlayerGhosts = playerList.ToArray(),
            HighPowerBoards = highPower.ToArray(),
        };
    }

    /// <summary>
    /// P0-3 单桶增量索引更新：仅重建命中的单个 (partition, day) 分桶并增量维护动态 BoardId 表，
    /// 彻底避免每场 PvP 拷贝全池 29,555 条镜像数组与重建大对象字典（LOH/Gen2 GC 归零）。
    /// </summary>
    private void ApplyIncrementalBucketUpdateUnlocked(
        BucketKey touchedKey,
        GhostIndexEntry added,
        List<GhostIndexEntry>? evicted)
    {
        var prev = _index;
        if (!_mutableBuckets.TryGetValue(touchedKey, out var bucketList))
        {
            RebuildReadIndexUnlocked();
            return;
        }

        var nextBuckets = new Dictionary<BucketKey, DayPartitionBucket>(prev.Buckets.Count + 1);
        foreach (var kv in prev.Buckets)
            nextBuckets[kv.Key] = kv.Value;
        nextBuckets[touchedKey] = BuildSingleBucket(bucketList);

        var nextDynamic = prev.DynamicByBoardId != null
            ? new Dictionary<string, GhostIndexEntry>(prev.DynamicByBoardId, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, GhostIndexEntry>(4, StringComparer.OrdinalIgnoreCase);

        HashSet<string>? nextEvicted = prev.EvictedBoardIds != null
            ? new HashSet<string>(prev.EvictedBoardIds, StringComparer.OrdinalIgnoreCase)
            : null;

        int totalDelta = 1;
        int playerDelta = added.IsPlayerGhost ? 1 : 0;
        int customDelta = added.IsCustomRule ? 1 : 0;
        int diskDelta = added.IsDiskBacked ? 1 : 0;

        if (!string.IsNullOrWhiteSpace(added.BoardId))
        {
            nextDynamic[added.BoardId] = added;
            nextEvicted?.Remove(added.BoardId);
        }

        if (evicted != null)
        {
            for (int i = 0; i < evicted.Count; i++)
            {
                var v = evicted[i];
                totalDelta--;
                if (v.IsPlayerGhost) playerDelta--;
                if (v.IsCustomRule) customDelta--;
                if (v.IsDiskBacked) diskDelta--;
                if (!string.IsNullOrWhiteSpace(v.BoardId))
                {
                    nextDynamic.Remove(v.BoardId);
                    if (prev.BaseByBoardId.ContainsKey(v.BoardId))
                    {
                        nextEvicted ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        nextEvicted.Add(v.BoardId);
                    }
                }
            }
        }

        _index = new GhostIndexSnapshot
        {
            Buckets = nextBuckets,
            BaseByBoardId = prev.BaseByBoardId,
            DynamicByBoardId = nextDynamic,
            EvictedBoardIds = nextEvicted,
            TotalCount = Math.Max(0, prev.TotalCount + totalDelta),
            PlayerGhostCount = Math.Max(0, prev.PlayerGhostCount + playerDelta),
            CustomRuleGhostCount = Math.Max(0, prev.CustomRuleGhostCount + customDelta),
            DiskIndexedCount = Math.Max(0, prev.DiskIndexedCount + diskDelta),
        };
    }

    private void RebuildReadIndexUnlocked()
    {
        var buckets = new Dictionary<BucketKey, DayPartitionBucket>(_mutableBuckets.Count);
        var standardAll = new List<GhostIndexEntry>();
        var highDayStrong = new List<GhostIndexEntry>();
        var lateDay13PlusStrong = new List<GhostIndexEntry>();
        int playerCount = 0;
        int customCount = 0;
        int diskCount = 0;

        foreach (var (key, list) in _mutableBuckets)
        {
            var bucket = BuildSingleBucket(list);
            buckets[key] = bucket;

            if (string.Equals(key.Partition, StandardPartition, StringComparison.OrdinalIgnoreCase))
            {
                standardAll.AddRange(bucket.All);
                if (key.Day >= 10)
                {
                    var strongOrAll = bucket.HighPowerBoards.Length > 0 ? bucket.HighPowerBoards : bucket.All;
                    highDayStrong.AddRange(strongOrAll);
                    if (key.Day >= 13)
                        lateDay13PlusStrong.AddRange(strongOrAll);
                }
            }
        }

        var byBoardId = new Dictionary<string, GhostIndexEntry>(_all.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _all.Count; i++)
        {
            var e = _all[i];
            if (e.IsPlayerGhost) playerCount++;
            if (e.IsCustomRule) customCount++;
            if (e.IsDiskBacked) diskCount++;
            if (!string.IsNullOrWhiteSpace(e.BoardId))
                byBoardId.TryAdd(e.BoardId, e);
        }

        _index = new GhostIndexSnapshot
        {
            Buckets = buckets.ToFrozenDictionary(),
            StandardAll = standardAll.ToArray(),
            HighDayStrongOrMeta = highDayStrong.ToArray(),
            LateDay13PlusStrongOrMeta = lateDay13PlusStrong.ToArray(),
            AllEntries = _all.ToArray(),
            BaseByBoardId = byBoardId.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            DynamicByBoardId = null,
            EvictedBoardIds = null,
            TotalCount = _all.Count,
            PlayerGhostCount = playerCount,
            CustomRuleGhostCount = customCount,
            DiskIndexedCount = diskCount,
        };
    }

    private static GhostIndexSnapshot BuildEmptySnapshot() => new()
    {
        Buckets = FrozenDictionary<BucketKey, DayPartitionBucket>.Empty,
        StandardAll = Array.Empty<GhostIndexEntry>(),
        HighDayStrongOrMeta = Array.Empty<GhostIndexEntry>(),
        LateDay13PlusStrongOrMeta = Array.Empty<GhostIndexEntry>(),
        AllEntries = Array.Empty<GhostIndexEntry>(),
        BaseByBoardId = FrozenDictionary<string, GhostIndexEntry>.Empty,
        DynamicByBoardId = null,
        EvictedBoardIds = null,
        TotalCount = 0,
        PlayerGhostCount = 0,
        CustomRuleGhostCount = 0,
        DiskIndexedCount = 0,
    };

    private static string NormalizePartition(string? partition, bool isCustomRule)
    {
        if (!string.IsNullOrWhiteSpace(partition))
        {
            string norm = partition.Trim().ToLowerInvariant();
            // 严防自定义规则镜像误入标准分区：显式标记 isCustomRule=true 时绝不允许落在 "standard"
            if (isCustomRule && string.Equals(norm, StandardPartition, StringComparison.OrdinalIgnoreCase))
                return "custom";
            return norm;
        }
        return isCustomRule ? "custom" : StandardPartition;
    }

    private static bool IsEvictablePlayerEntry(GhostIndexEntry entry)
        => entry.IsPlayerGhost ||
           entry.BoardId.StartsWith("player_", StringComparison.OrdinalIgnoreCase);

    private static GhostBoard? ParseDbRow(Persistence.PvpGhostRow row)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<StoredGhostBoardPayload>(row.BoardJson, JsonOpts);
            if (payload == null) return null;

            string boardId = string.IsNullOrWhiteSpace(payload.BoardId)
                ? $"player_db_{row.Id}_d{row.Day}"
                : payload.BoardId;
            bool isCustom = row.IsCustomRule || payload.IsCustomRule;
            string partition = NormalizePartition(
                !string.IsNullOrWhiteSpace(row.PoolPartition) && !string.Equals(row.PoolPartition, StandardPartition, StringComparison.OrdinalIgnoreCase)
                    ? row.PoolPartition
                    : (payload.PoolPartition ?? row.PoolPartition),
                isCustom);

            string normAcc = Persistence.NormalizeGhostAccountId(row.AccountId);
            string normRun = !string.IsNullOrWhiteSpace(row.SourceRunId)
                ? row.SourceRunId.Trim()
                : Persistence.TryExtractRunIdFromGhostBoardId(boardId);
            DateTime recordedUtc = row.CreatedAt.Kind == DateTimeKind.Utc
                ? row.CreatedAt
                : row.CreatedAt.ToUniversalTime();

            return new GhostBoard
            {
                BoardId = boardId,
                Day = row.Day,
                Hero = string.IsNullOrWhiteSpace(row.Hero) ? "Vanessa" : row.Hero,
                Level = Math.Max(1, row.Level),
                HealthMax = Math.Max(100, row.HealthMax),
                HealthRegen = Math.Max(0, payload.HealthRegen),
                Shield = Math.Max(0, payload.Shield),
                Gold = Math.Max(0, payload.Gold),
                Income = payload.Income.HasValue ? Math.Max(0, payload.Income.Value) : null,
                CritChance = Math.Clamp(payload.CritChance, 0, 100),
                PercentDamageReduction = Math.Clamp(payload.PercentDamageReduction, 0, 100),
                Burn = Math.Max(0, payload.Burn),
                Poison = Math.Max(0, payload.Poison),
                Prestige = row.Prestige,
                Wins = row.Wins,
                Losses = row.Losses,
                UnlockedSlotsMask = row.UnlockedSlots > 0 ? row.UnlockedSlots : DefaultUnlockedMaskForDay(row.Day),
                PowerBucket = string.IsNullOrWhiteSpace(payload.PowerBucket) ? "Normal" : payload.PowerBucket,
                EstimatedWinRate = payload.EstimatedWinRate > 0 ? payload.EstimatedWinRate : 0.5,
                IsPlayerGhost = true,
                IsCustomRule = isCustom,
                PoolPartition = partition,
                GameDataHash = row.GameDataHash ?? "",
                AccountId = normAcc,
                SourceRunId = normRun,
                RecordedAtUtc = recordedUtc,
                Items = payload.Items ?? new List<GhostItem>(),
                Skills = payload.Skills ?? new List<GhostSkill>(),
                SocketEffects = payload.SocketEffects,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 探测同级 data/ 或上级包根目录的 <c>ghost_pool_balanced.jsonl.gz</c>，
    /// 当目标 <c>dataRoot/ghost_pool_balanced.jsonl</c> 缺失、为空或旧于 .gz 时原子流式解压（保留原 .gz 供在线增量校验）。
    /// </summary>
    public static string? EnsureGhostPoolDecompressed(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            return null;

        string inDataJsonl = Path.Combine(dataRoot, GhostPoolJsonlFileName);
        string? bestGz = FindNewestGhostPoolGzipCandidate(dataRoot);
        if (bestGz != null && ShouldDecompressGzipToTarget(bestGz, inDataJsonl))
        {
            TryDecompressGzipFileAtomic(bestGz, inDataJsonl);
        }

        try
        {
            if (File.Exists(inDataJsonl) && new FileInfo(inDataJsonl).Length > 0)
                return inDataJsonl;
        }
        catch
        {
            // 文件元信息读取异常时安全回退
        }

        return null;
    }

    private static string? FindNewestGhostPoolGzipCandidate(string dataRoot)
    {
        var candidates = new List<string>(2)
        {
            Path.Combine(dataRoot, GhostPoolGzipFileName),
        };
        try
        {
            string normalizedDataRoot = Path.GetFullPath(dataRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? parentDir = Directory.GetParent(normalizedDataRoot)?.FullName;
            if (!string.IsNullOrWhiteSpace(parentDir))
                candidates.Add(Path.Combine(parentDir, GhostPoolGzipFileName));
        }
        catch
        {
            // 忽略非法路径
        }

        string? best = null;
        DateTime bestWriteUtc = DateTime.MinValue;
        for (int i = 0; i < candidates.Count; i++)
        {
            string cand = candidates[i];
            try
            {
                if (!File.Exists(cand)) continue;
                var info = new FileInfo(cand);
                if (info.Length <= 0) continue;
                if (best == null || info.LastWriteTimeUtc > bestWriteUtc)
                {
                    best = cand;
                    bestWriteUtc = info.LastWriteTimeUtc;
                }
            }
            catch
            {
                // 忽略单路径元信息读取异常
            }
        }
        return best;
    }

    private static bool ShouldDecompressGzipToTarget(string gzPath, string targetJsonlPath)
    {
        try
        {
            if (!File.Exists(targetJsonlPath))
                return true;
            var targetInfo = new FileInfo(targetJsonlPath);
            if (targetInfo.Length <= 0)
                return true;
            var gzInfo = new FileInfo(gzPath);
            return gzInfo.LastWriteTimeUtc > targetInfo.LastWriteTimeUtc;
        }
        catch
        {
            return true;
        }
    }

    private static bool TryDecompressGzipFileAtomic(string gzPath, string targetJsonlPath)
    {
        if (string.IsNullOrWhiteSpace(gzPath) || string.IsNullOrWhiteSpace(targetJsonlPath) || !File.Exists(gzPath))
            return false;

        string? targetDir = Path.GetDirectoryName(targetJsonlPath);
        if (!string.IsNullOrWhiteSpace(targetDir))
            Directory.CreateDirectory(targetDir);

        string tmpPath = $"{targetJsonlPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            DateTime gzWriteUtc = File.GetLastWriteTimeUtc(gzPath);
            long totalWritten = 0;
            using (var src = new FileStream(gzPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, FileOptions.SequentialScan))
            using (var gz = new GZipStream(src, CompressionMode.Decompress))
            using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    int read;
                    while ((read = gz.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        dst.Write(buffer, 0, read);
                        totalWritten += read;
                    }
                    dst.Flush();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (totalWritten <= 0)
            {
                try { File.Delete(tmpPath); } catch { }
                Console.WriteLine($"[PvpGhostPool] WARNING: decompressed {gzPath} produced 0 bytes; keeping existing target.");
                return false;
            }

            try { File.SetLastWriteTimeUtc(tmpPath, gzWriteUtc); } catch { }
            File.Move(tmpPath, targetJsonlPath, overwrite: true);
            try { File.SetLastWriteTimeUtc(targetJsonlPath, gzWriteUtc); } catch { }
            Console.WriteLine($"[PvpGhostPool] Decompressed {gzPath} -> {targetJsonlPath} ({totalWritten:N0} bytes)");
            return true;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            Console.WriteLine($"[PvpGhostPool] WARNING: failed to decompress {gzPath}: {ex.Message}");
            return false;
        }
    }

    private static string? ResolvePath(string dataRoot)
    {
        string? env = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            if (env.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && File.Exists(env))
            {
                string target = env[..^3];
                if (ShouldDecompressGzipToTarget(env, target))
                    TryDecompressGzipFileAtomic(env, target);
                if (File.Exists(target) && new FileInfo(target).Length > 0)
                    return target;
            }
            else if (File.Exists(env))
            {
                string siblingGz = env + ".gz";
                if (File.Exists(siblingGz) && ShouldDecompressGzipToTarget(siblingGz, env))
                    TryDecompressGzipFileAtomic(siblingGz, env);
                return env;
            }
            else if (File.Exists(env + ".gz"))
            {
                string siblingGz = env + ".gz";
                if (TryDecompressGzipFileAtomic(siblingGz, env) && File.Exists(env))
                    return env;
            }
        }

        string? inData = EnsureGhostPoolDecompressed(dataRoot);
        if (inData != null) return inData;

        string repoOutput = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "output", "pvp_dataset", GhostPoolJsonlFileName));
        if (File.Exists(repoOutput)) return repoOutput;

        string cwdDist = Path.Combine(Environment.CurrentDirectory, "dist", "data", GhostPoolJsonlFileName);
        if (File.Exists(cwdDist)) return cwdDist;

        return null;
    }

    private static GhostBoard? ParseLineUtf8(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            var board = JsonSerializer.Deserialize<GhostBoard>(utf8Json, JsonOpts);
            if (board == null) return null;
            int day = Math.Max(1, board.Day);
            int healthMax = Math.Max(100, board.HealthMax);
            string hero = string.IsNullOrWhiteSpace(board.Hero) ? "Vanessa" : board.Hero;
            string powerBucket = string.IsNullOrWhiteSpace(board.PowerBucket) ? "Normal" : board.PowerBucket;
            string normPartition = NormalizePartition(board.PoolPartition, board.IsCustomRule);
            return new GhostBoard
            {
                BoardId = board.BoardId ?? "",
                Day = day,
                SourceDay = board.SourceDay,
                TargetDay = board.TargetDay,
                Hero = hero,
                Level = Math.Max(1, board.Level),
                HealthMax = healthMax,
                HealthRegen = Math.Max(0, board.HealthRegen),
                Shield = Math.Max(0, board.Shield),
                Gold = Math.Max(0, board.Gold),
                Income = board.Income.HasValue ? Math.Max(0, board.Income.Value) : null,
                CritChance = Math.Clamp(board.CritChance, 0, 100),
                PercentDamageReduction = Math.Clamp(board.PercentDamageReduction, 0, 100),
                Burn = Math.Max(0, board.Burn),
                Poison = Math.Max(0, board.Poison),
                Prestige = board.Prestige > 0 ? board.Prestige : 20,
                Wins = board.Wins,
                Losses = board.Losses,
                UnlockedSlotsMask = board.UnlockedSlotsMask > 0 ? board.UnlockedSlotsMask : DefaultUnlockedMaskForDay(day),
                PowerBucket = powerBucket,
                EstimatedWinRate = board.EstimatedWinRate > 0 ? board.EstimatedWinRate : 0.5,
                Source = board.Source ?? "",
                Persona = board.Persona ?? "",
                Archetype = board.Archetype ?? "",
                DisplayName = board.DisplayName,
                IsPlayerGhost = board.IsPlayerGhost,
                IsCustomRule = board.IsCustomRule,
                PoolPartition = normPartition,
                Items = board.Items ?? new List<GhostItem>(),
                Skills = board.Skills ?? new List<GhostSkill>(),
                SocketEffects = board.SocketEffects,
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSupportedClientHero(string? hero)
        => !string.IsNullOrWhiteSpace(hero) && SupportedClientHeroes.Contains(hero.Trim());

    /// <summary>判断镜像物品是否携带 Tiny 缩小状态（PermanentAdd / PermanentAttributes 正值 Tiny 或历史 ExtraTags 含 "Tiny"）。</summary>
    public static bool HasGhostItemTiny(GhostItem? it)
    {
        if (it == null) return false;
        if (it.PermanentAdd != null)
        {
            foreach (var (k, v) in it.PermanentAdd)
            {
                if (string.Equals(k, "Tiny", StringComparison.OrdinalIgnoreCase) && double.IsFinite(v) && v > 0)
                    return true;
            }
        }
        if (it.PermanentAttributes != null)
        {
            foreach (var (k, v) in it.PermanentAttributes)
            {
                if (string.Equals(k, "Tiny", StringComparison.OrdinalIgnoreCase) && v > 0)
                    return true;
            }
        }
        if (it.ExtraTags != null)
        {
            for (int i = 0; i < it.ExtraTags.Count; i++)
            {
                if (string.Equals(it.ExtraTags[i]?.Trim(), "Tiny", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>计算镜像物品的有效占格宽度（带 Tiny 时 Large → 2、Medium → 1、Small → 1；无模板回退已存 Width）。</summary>
    public static int ResolveGhostItemEffectiveWidth(GhostItem it, CardTemplate? tpl)
    {
        if (tpl != null)
        {
            bool isTiny = HasGhostItemTiny(it);
            return isTiny
                ? (tpl.CardSize == CardSize.Large ? 2 : 1)
                : Math.Clamp(tpl.CardSize.SlotCount(), 1, 3);
        }
        return Math.Clamp(it.Width, 1, 3);
    }

    private static int GetTotalSlotWidth(GhostBoard board, GameDataRepository? repo)
    {
        int total = 0;
        foreach (var it in board.Items)
        {
            var tpl = repo?.GetCard(it.TemplateId);
            total += ResolveGhostItemEffectiveWidth(it, tpl);
        }
        return total;
    }

    private static bool HasAbnormalDuplicateOrInvalidItems(GhostBoard board, GameDataRepository? repo)
    {
        if (board.Items.Count == 0) return true;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in board.Items)
        {
            if (string.IsNullOrWhiteSpace(it.TemplateId)) return true;
            if (repo != null && repo.GetCard(it.TemplateId) == null) return true;
            counts[it.TemplateId] = counts.GetValueOrDefault(it.TemplateId, 0) + 1;
            if (counts[it.TemplateId] >= 3)
                return true;
        }
        return false;
    }

    /// <summary>按官方成长节奏推导指定天数的基准解锁地毯掩码（Day 1=4格, Day 2=6格, Day 3=8格, Day 4+=10格）。</summary>
    public static int DefaultUnlockedMaskForDay(int day) => day switch
    {
        <= 1 => 0b00_0111_1000, // 120 (Socket_3..6, 4格)
        2 => 0b00_1111_1100,    // 252 (Socket_2..7, 6格)
        3 => 0b01_1111_1110,    // 510 (Socket_1..8, 8格)
        _ => 1023,              // 1023 (Socket_0..9, 10格)
    };

    /// <summary>
    /// 修复 P1-2：彻底移除末尾 <c>Math.Max(mask, 1023)</c> 硬解锁 Bug！
    /// 依据天数（Day 1=4格、Day 2=6格、Day 3=8格、Day >= 4=10格）与实际物品占格取并集，
    /// 既防止 Day 1 对手异常解锁 10 格，又确保所有随身装备无损落盘。
    /// </summary>
    public static int ComputeEffectiveUnlockedSlotsMask(GhostBoard ghost, GameDataRepository? repo = null)
    {
        int dayBaseline = DefaultUnlockedMaskForDay(ghost.Day);
        int rawMask = ghost.UnlockedSlotsMask > 0 ? (ghost.UnlockedSlotsMask & 1023) : dayBaseline;
        int mask = ghost.Day >= 4 ? 1023 : (dayBaseline | rawMask);

        if (ghost.Items != null)
        {
            foreach (var it in ghost.Items)
            {
                var tpl = repo?.GetCard(it.TemplateId);
                int w = ResolveGhostItemEffectiveWidth(it, tpl);
                for (int offset = 0; offset < w; offset++)
                {
                    int slot = it.Slot + offset;
                    if (slot is >= 0 and < 10)
                        mask |= 1 << slot;
                }
            }
        }
        if (ghost.SocketEffects != null)
        {
            foreach (var se in ghost.SocketEffects)
            {
                if (se != null && se.Slot is >= 0 and < 10)
                    mask |= 1 << se.Slot;
            }
        }
        return mask & 1023;
    }

    /// <summary>
    /// 判断卡牌 ArtKey 是否属于会触发原版客户端 <c>ItemVisualsController.GetCardMaterial</c>
    /// 回退加载 <c>defaultArtAssetSO</c>（黑底火柴人 <c>Temporary Art</c>）的空值/占位/过期材质键。
    /// </summary>
    public static bool IsInvalidOrPlaceholderArtKey(string? artKey)
    {
        if (string.IsNullOrWhiteSpace(artKey))
            return true;
        string s = artKey.Trim();
        if (string.Equals(s, "Invalid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "Placeholder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "None", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (s.Contains("Placeholder", StringComparison.OrdinalIgnoreCase)
            || s.Contains("TempArt", StringComparison.OrdinalIgnoreCase)
            || s.Contains("TemporaryArt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // 原版 ItemVisualsController.cs:170：以 .mat 结尾的旧 ArtKey 会报错并加载失败回退 Temporary Art
        return s.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTemplateInAssetWhitelist(CardTemplate tpl, IReadOnlySet<string> validCardIds)
        => !string.IsNullOrWhiteSpace(tpl.Id) && validCardIds.Contains(tpl.Id);

    /// <summary>
    /// B122：判断镜像物品模板是否为未发布/调试/占位立绘或不在客户端资产白名单内的危险模板；
    /// 豁免编排台 custom/sandbox、自定义 Mod 卡、单元测试合成模板以及合法官方商人送货包裹（具备正式卡图与白名单条目）。
    /// </summary>
    public static bool IsBlockedOrPlaceholderGhostItemTemplate(
        CardTemplate? tpl,
        bool isExemptCustomOrSandbox,
        IReadOnlySet<string>? validCardIds = null)
        => IsBlockedOrPlaceholderGhostItemTemplate(tpl, isExemptCustomOrSandbox, validCardIds, out _);

    private static bool IsBlockedOrPlaceholderGhostItemTemplate(
        CardTemplate? tpl,
        bool isExemptCustomOrSandbox,
        IReadOnlySet<string>? validCardIds,
        out string? reason)
    {
        reason = null;
        if (tpl == null)
        {
            reason = "item_null_template";
            return true;
        }
        if (isExemptCustomOrSandbox || tpl.IsCustomModCard || GameDataRepository.IsSyntheticTestTemplate(tpl))
            return false;

        if (!string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
        {
            reason = "item_wrong_type";
            return true;
        }

        string name = (tpl.InternalName ?? string.Empty).Trim();
        if (string.Equals(name, "DELETE", StringComparison.OrdinalIgnoreCase)
            || name.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TEMPLATE]", StringComparison.OrdinalIgnoreCase))
        {
            reason = "item_debug_or_deleted";
            return true;
        }

        if (IsInvalidOrPlaceholderArtKey(tpl.ArtKey))
        {
            reason = "item_placeholder_or_empty_art";
            return true;
        }

        if (validCardIds is { Count: > 0 } && !IsTemplateInAssetWhitelist(tpl, validCardIds))
        {
            reason = "item_not_in_asset_whitelist";
            return true;
        }

        return false;
    }

    /// <summary>判断镜像来源是否豁免跨版本读时清洗（编排台自定义盘面与沙盒盘面绝不触及）。</summary>
    private static bool IsBlockedGhostSkillTemplate(CardTemplate tpl, bool isExemptCustomOrSandbox)
        => IsBlockedGhostSkillTemplate(tpl, isExemptCustomOrSandbox, validCardIds: null, out _);

    private static bool IsBlockedGhostSkillTemplate(
        CardTemplate tpl,
        bool isExemptCustomOrSandbox,
        IReadOnlySet<string>? validCardIds,
        out string? reason)
    {
        reason = null;
        // 编排台自定义/沙盒显式配置的盘面、自定义 Mod 技能、系统虚拟海克斯技能与单元测试纯内存合成模板不拦截
        if (isExemptCustomOrSandbox
            || tpl.IsCustomModCard
            || GameDataRepository.IsSyntheticTestTemplate(tpl)
            || HextechAugmentCatalog.TryGetVirtualSkillTemplate(tpl.Id) != null)
        {
            return false;
        }

        if (!string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
        {
            reason = "skill_wrong_type";
            return true;
        }

        string name = (tpl.InternalName ?? string.Empty).Trim();
        if (string.Equals(name, "DELETE", StringComparison.OrdinalIgnoreCase)
            || name.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TEMPLATE]", StringComparison.OrdinalIgnoreCase)
            || MonsterPool.IsBlockedDebugOrBlankArtSkill(tpl))
        {
            reason = "skill_debug_or_blank_art";
            return true;
        }

        if (IsInvalidOrPlaceholderArtKey(tpl.ArtKey))
        {
            reason = "skill_placeholder_or_empty_art";
            return true;
        }

        // 静态/历史幽灵池中混入的已下架 SpawningEligibility == "Never" 原版技能一律剔除
        if (string.Equals(tpl.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase))
        {
            reason = "skill_never_spawn";
            return true;
        }

        if (validCardIds is { Count: > 0 } && !IsTemplateInAssetWhitelist(tpl, validCardIds))
        {
            reason = "skill_not_in_asset_whitelist";
            return true;
        }

        return false;
    }

    private static bool IsExemptFromCrossVersionSanitization(string? source)
        => string.Equals(source, "custom", StringComparison.OrdinalIgnoreCase)
        || string.Equals(source, "sandbox", StringComparison.OrdinalIgnoreCase);

    /// <summary>判断属性键是否为受跨版本存在性与非倒扣守卫约束的输出属性（显式豁免 CooldownMax）。</summary>
    private static bool IsGuardedOutputAttribute(string attr)
        => !string.Equals(attr, "CooldownMax", StringComparison.OrdinalIgnoreCase)
        && (CardInstance.IsOutputMagnitudeAttribute(attr)
            || string.Equals(attr, "AmmoMax", StringComparison.OrdinalIgnoreCase));

    /// <summary>判断属性键能否解析为当前版本合法的 ECardAttributeType 枚举成员（拒绝纯数字字符串伪匹配）。</summary>
    private static bool IsValidCardAttributeKey(string? key)
        => !string.IsNullOrWhiteSpace(key)
        && !char.IsDigit(key[0])
        && key[0] != '-'
        && Enum.TryParse<ECardAttributeType>(key, ignoreCase: true, out var parsed)
        && Enum.IsDefined(typeof(ECardAttributeType), parsed);

    private static bool TryResolveValidEnchantment(CardTemplate tpl, string enchantment, out string canonical)
    {
        if (tpl.Enchantments != null)
        {
            if (tpl.Enchantments.ContainsKey(enchantment))
            {
                canonical = enchantment;
                return true;
            }
            foreach (string key in tpl.Enchantments.Keys)
            {
                if (string.Equals(key, enchantment, StringComparison.OrdinalIgnoreCase))
                {
                    canonical = key;
                    return true;
                }
            }
        }
        canonical = "";
        return false;
    }

    private static bool TryResolveValidQuestKey(CardTemplate tpl, string questKey, out string canonical)
    {
        if (tpl.Quests is { Count: > 0 })
        {
            for (int qi = 0; qi < tpl.Quests.Count; qi++)
            {
                var entries = tpl.Quests[qi].Entries;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    string attr = entries[ei].AttributeType;
                    if (!string.IsNullOrWhiteSpace(attr)
                        && string.Equals(attr, questKey, StringComparison.OrdinalIgnoreCase))
                    {
                        canonical = attr;
                        return true;
                    }
                }
            }
        }
        canonical = "";
        return false;
    }

    /// <summary>把 GhostBoard 转换为可供 BazaarCore.CombatSimulator 直接演算的 PlayerState。</summary>
    public static PlayerState ToPlayerState(GhostBoard ghost, GameDataRepository repo)
        => ToPlayerState(ghost, repo, _activeGameDataHash, auditCollector: null, customRules: null);

    /// <summary>
    /// 把 GhostBoard 转换为 PlayerState，显式支持注入当前 GameDataHash、审计收集器与可选对局规则：
    /// 1) 统一先挂载任务并重建品阶/附魔/任务奖励，再挂载分层或平铺永久属性（消除平铺+已完成任务双倍叠算）；
    /// 2) 仅对旧版本罗盘锚点（real_compass_anchor）与跨版本真人镜像（含空指纹 "" 视作未知版本，不回写库）执行双轨读时清洗；
    /// 3) 编排台自定义盘面（custom）、沙盒盘面（sandbox）与当期同版本真人镜像严格零改动；
    /// 4) 按规则/multi_enchant 分区/虚拟海克斯（sys_hextech:*）与盘面卡牌 NonTinyEnchantmentCount 安全抬升 MaxEnchantmentSlots。
    /// </summary>
    public static PlayerState ToPlayerState(
        GhostBoard ghost,
        GameDataRepository repo,
        string? currentGameDataHash,
        GhostSanitizationAuditCollector? auditCollector = null,
        CustomRunRuleSet? customRules = null)
    {
        EHero parsedHero = ParseHero(ghost.Hero);
        string safeHero = parsedHero.ToString();
        string label = ghost.IsPlayerGhost
            ? $"{safeHero}(真人镜像)"
            : $"{safeHero}镜像";

        string effectiveHash = currentGameDataHash ?? _activeGameDataHash;
        bool isExempt = IsExemptFromCrossVersionSanitization(ghost.Source);
        bool isLegacyAnchor = string.Equals(ghost.Source, "real_compass_anchor", StringComparison.OrdinalIgnoreCase);
        bool isCrossVersionPlayerGhost = !isExempt
            && ghost.IsPlayerGhost
            && !string.IsNullOrEmpty(effectiveHash)
            && !string.Equals(ghost.GameDataHash, effectiveHash, StringComparison.OrdinalIgnoreCase);
        bool shouldSanitize = !isExempt && (isLegacyAnchor || isCrossVersionPlayerGhost);

        string auditSource = !string.IsNullOrWhiteSpace(ghost.Source)
            ? ghost.Source
            : (ghost.IsPlayerGhost ? "player_ghost" : "unknown");
        var activeCollector = auditCollector ?? (shouldSanitize ? RuntimeSanitizationAudit : null);
        bool boardAffected = false;

        void RecordClean(string tplId, string attr, string reason)
        {
            boardAffected = true;
            activeCollector?.Record(auditSource, tplId, attr, reason);
        }

        void ApplySanitizedLayeredAttributes(
            CardInstance targetCard,
            string tplId,
            Dictionary<string, double>? permAdd,
            Dictionary<string, double>? permMult)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (permAdd != null)
            {
                foreach (string k in permAdd.Keys) keys.Add(k);
            }
            if (permMult != null)
            {
                foreach (string k in permMult.Keys) keys.Add(k);
            }

            foreach (string ak in keys)
            {
                if (IsDerivedGhostAttributeKey(ak))
                    continue;

                double addVal = 0.0;
                bool hasAdd = permAdd != null
                    && permAdd.TryGetValue(ak, out addVal)
                    && double.IsFinite(addVal)
                    && Math.Abs(addVal) > 1e-6;
                if (!hasAdd) addVal = 0.0;

                double multVal = 1.0;
                bool hasMult = permMult != null
                    && permMult.TryGetValue(ak, out multVal)
                    && double.IsFinite(multVal)
                    && Math.Abs(multVal - 1.0) > 1e-6;
                if (!hasMult) multVal = 1.0;

                if (!hasAdd && !hasMult)
                    continue;

                if (!IsValidCardAttributeKey(ak))
                {
                    RecordClean(tplId, ak, "invalid_attribute_key");
                    continue;
                }

                if (IsGuardedOutputAttribute(ak))
                {
                    bool hasOutputAttr = targetCard.BaseAttributes.ContainsKey(ak)
                        || targetCard.EnchantmentBaseAttributes.ContainsKey(ak);
                    if (!hasOutputAttr)
                    {
                        RecordClean(tplId, ak, "orphan_output_attribute");
                        continue;
                    }

                    double baseVal = targetCard.BaseAttributes.TryGetValue(ak, out double bv)
                        ? bv
                        : targetCard.EnchantmentBaseAttributes.GetValueOrDefault(ak, 0);
                    double effAdd = hasAdd ? addVal : 0.0;
                    double effMult = hasMult ? multVal : 1.0;
                    double projected = (baseVal + effAdd) * effMult;
                    if (projected < baseVal - 1e-6)
                    {
                        if (hasAdd && effAdd < -1e-6)
                        {
                            RecordClean(tplId, ak, "negative_output_delta");
                            hasAdd = false;
                            effAdd = 0.0;
                            projected = baseVal * effMult;
                        }
                        if (projected < baseVal - 1e-6 && hasMult && effMult < 1.0 - 1e-6)
                        {
                            RecordClean(tplId, ak, "negative_output_mult");
                            hasMult = false;
                        }
                    }
                }

                if (hasAdd)
                    targetCard.PermanentAdd[ak] = addVal;
                if (hasMult)
                    targetCard.PermanentMult[ak] = multVal;
            }
        }

        void ApplySanitizedFlatAttributes(
            CardInstance targetCard,
            CardTemplate tpl,
            Dictionary<string, int> permAttrs)
        {
            foreach (var (ak, av) in permAttrs)
            {
                if (IsDerivedGhostAttributeKey(ak))
                    continue;

                if (!IsValidCardAttributeKey(ak))
                {
                    RecordClean(tpl.Id, ak, "invalid_attribute_key");
                    continue;
                }

                if (string.Equals(ak, "Lifesteal", StringComparison.OrdinalIgnoreCase) && av <= 0)
                {
                    RecordClean(tpl.Id, ak, "non_positive_lifesteal");
                    continue;
                }

                if (string.Equals(ak, "Multicast", StringComparison.OrdinalIgnoreCase))
                {
                    double baseMc = targetCard.BaseAttributes.TryGetValue("Multicast", out double mcVal)
                        ? mcVal
                        : (string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0);
                    if (av <= baseMc + 1e-6)
                    {
                        RecordClean(tpl.Id, ak, "redundant_multicast");
                        continue;
                    }
                    double mcDelta = av - baseMc;
                    if (Math.Abs(mcDelta) > 0.001)
                        targetCard.PermanentAdd[ak] = mcDelta;
                    continue;
                }

                if (IsGuardedOutputAttribute(ak))
                {
                    bool hasOutputAttr = targetCard.BaseAttributes.ContainsKey(ak)
                        || targetCard.EnchantmentBaseAttributes.ContainsKey(ak);
                    if (!hasOutputAttr)
                    {
                        RecordClean(tpl.Id, ak, "orphan_output_attribute");
                        continue;
                    }

                    double baseVal = targetCard.BaseAttributes.TryGetValue(ak, out double bv)
                        ? bv
                        : targetCard.EnchantmentBaseAttributes.GetValueOrDefault(ak, 0);
                    double delta = av - baseVal;
                    if (delta < -1e-6)
                    {
                        RecordClean(tpl.Id, ak, "negative_output_delta");
                        continue;
                    }
                    if (Math.Abs(delta) > 0.001)
                        targetCard.PermanentAdd[ak] = delta;
                    continue;
                }

                // CooldownMax 等非输出属性明确豁免，允许正向减 CD 与常规属性覆盖
                double nonGuardedBase = targetCard.BaseAttributes.GetValueOrDefault(ak, 0);
                double nonGuardedDelta = av - nonGuardedBase;
                if (Math.Abs(nonGuardedDelta) > 0.001)
                    targetCard.PermanentAdd[ak] = nonGuardedDelta;
            }
        }

        var ps = PlayerStateFactory.CreateFromGhost(
            playerId: "pvp_" + ghost.BoardId,
            displayName: label,
            hero: safeHero,
            initialHealthMax: ghost.HealthMax,
            initialPrestige: ghost.Prestige,
            initialGold: Math.Max(0, ghost.Gold),
            initialIncome: Math.Max(0, ghost.EffectiveIncome),
            unlockedHandSlots: 10,
            level: Math.Max(1, ghost.Level),
            wins: Math.Max(0, ghost.Wins),
            losses: Math.Max(0, ghost.Losses),
            initialShield: Math.Max(0, ghost.Shield),
            initialBurn: Math.Max(0, ghost.Burn),
            initialPoison: Math.Max(0, ghost.Poison),
            customRules: customRules,
            isMultiEnchantPartition: IsMultiEnchantGhostPartition(ghost.PoolPartition));
        if (ghost.HealthRegen > 0)
            ps.Attributes["HealthRegen"] = ghost.HealthRegen;
        if (ghost.CritChance > 0)
            ps.Attributes["CritChance"] = Math.Clamp(ghost.CritChance, 0, 100);
        if (ghost.PercentDamageReduction > 0)
            ps.Attributes["PercentDamageReduction"] = Math.Clamp(ghost.PercentDamageReduction, 0, 100);
        ps.Hand.UnlockedMask = ComputeEffectiveUnlockedSlotsMask(ghost, repo);

        int itemIdx = 0;
        foreach (var it in ghost.Items)
        {
            var tpl = repo.GetCard(it.TemplateId);
            if (tpl == null) continue;
            if (IsBlockedOrPlaceholderGhostItemTemplate(tpl, isExempt, validCardIds: null, out _))
            {
                RecordClean(tpl.Id, "Item", "blocked_placeholder_or_invalid_art_item");
                continue;
            }
            string prefix = tpl.Id.Length >= 6 ? tpl.Id[..6] : tpl.Id;

            // 1. B050：构造 CardInstance 前无条件执行模板级附魔合法性校验（覆盖同版本历史落库镜像与跨版本镜像），
            //    严禁目标模板不支持的越权附魔（如闪亮草叉 Shiny Pitchfork）流入战斗引发表里分裂。
            string? effectiveEnchantment = it.Enchantment;
            if (!string.IsNullOrWhiteSpace(effectiveEnchantment))
            {
                if (TryResolveValidEnchantment(tpl, effectiveEnchantment, out string canonicalEnch))
                {
                    effectiveEnchantment = canonicalEnch;
                }
                else
                {
                    RecordClean(tpl.Id, $"Enchantment:{effectiveEnchantment}", "invalid_enchantment");
                    effectiveEnchantment = null;
                }
            }

            CardTier itemTier = TierHelper.ParseTier(it.Tier);
            if (itemTier < tpl.DefaultTier)
                itemTier = tpl.DefaultTier;
            var card = new CardInstance(tpl, itemTier, effectiveEnchantment, $"opp_{itemIdx++}_{it.Slot}_{prefix}");

            // 2. 统一先挂载 QuestProgress 与 CompletedQuests（不可重复任务补满 Target），再重建品阶/附魔/任务奖励，
            //    确保后续平铺差值反解与分层跨版本检查基于完整的“品阶 + 附魔 + 已完成任务”基础值，彻底消除双倍叠算。
            if (it.QuestProgress is { Count: > 0 })
            {
                foreach (var (qk, qv) in it.QuestProgress)
                {
                    if (string.IsNullOrWhiteSpace(qk) || !double.IsFinite(qv))
                        continue;
                    if (shouldSanitize)
                    {
                        if (TryResolveValidQuestKey(tpl, qk, out string canonicalQ))
                            card.QuestProgress[canonicalQ] = qv;
                        else
                            RecordClean(tpl.Id, qk, "invalid_quest_progress");
                    }
                    else
                    {
                        card.QuestProgress[qk] = qv;
                    }
                }
            }
            if (it.CompletedQuests is { Count: > 0 })
            {
                bool anyCompletedQuest = false;
                foreach (string qid in it.CompletedQuests)
                {
                    if (string.IsNullOrWhiteSpace(qid))
                        continue;
                    string effectiveQid = qid;
                    if (shouldSanitize)
                    {
                        if (!TryResolveValidQuestKey(tpl, qid, out string canonicalQ))
                        {
                            RecordClean(tpl.Id, qid, "invalid_completed_quest");
                            continue;
                        }
                        effectiveQid = canonicalQ;
                    }
                    card.CompletedQuests.Add(effectiveQid);
                    anyCompletedQuest = true;
                    if (TooltipFormatter.TryFindNonRepeatableQuestTarget(tpl, effectiveQid, out double questTarget)
                        && card.QuestProgress.GetValueOrDefault(effectiveQid, 0) < questTarget)
                    {
                        card.QuestProgress[effectiveQid] = questTarget;
                    }
                }
                if (anyCompletedQuest)
                {
                    // 激活已完成任务对应的奖励能力与属性，使 BaseAttributes 包含任务奖励
                    card.RebuildTierAndEnchantmentData();
                }
            }

            // 3. 再挂载永久属性：优先无损还原 PermanentAdd / PermanentMult 双层；历史 JSONL 缺省时回退平铺 PermanentAttributes
            bool hasLayeredPerm = (it.PermanentAdd is { Count: > 0 }) || (it.PermanentMult is { Count: > 0 });
            if (hasLayeredPerm)
            {
                if (shouldSanitize)
                {
                    ApplySanitizedLayeredAttributes(card, tpl.Id, it.PermanentAdd, it.PermanentMult);
                }
                else
                {
                    if (it.PermanentAdd != null)
                    {
                        foreach (var (ak, av) in it.PermanentAdd)
                        {
                            if (!IsDerivedGhostAttributeKey(ak) && double.IsFinite(av) && Math.Abs(av) > 1e-6)
                                card.PermanentAdd[ak] = av;
                        }
                    }
                    if (it.PermanentMult != null)
                    {
                        foreach (var (ak, mv) in it.PermanentMult)
                        {
                            if (!IsDerivedGhostAttributeKey(ak) && double.IsFinite(mv) && Math.Abs(mv - 1.0) > 1e-6)
                                card.PermanentMult[ak] = mv;
                        }
                    }
                }
            }
            else if (it.PermanentAttributes != null)
            {
                if (shouldSanitize)
                {
                    ApplySanitizedFlatAttributes(card, tpl, it.PermanentAttributes);
                }
                else
                {
                    foreach (var (ak, av) in it.PermanentAttributes)
                    {
                        if (IsDerivedGhostAttributeKey(ak))
                            continue;
                        double baseVal = card.BaseAttributes.GetValueOrDefault(ak, 0);
                        double delta = av - baseVal;
                        if (Math.Abs(delta) > 0.001)
                            card.PermanentAdd[ak] = delta;
                    }
                }
            }

            if (it.ExtraEnchantments is { Count: > 0 })
                card.SyncPermanentExtraEnchantments(it.ExtraEnchantments);
            if (it.IsDirectionReversed)
                card.IsDirectionReversed = true;
            if (!string.IsNullOrWhiteSpace(it.SizeOverride) && Enum.TryParse<CardSize>(it.SizeOverride, ignoreCase: true, out var ghostSzOverride))
                card.SizeOverride = ghostSzOverride;
            if (it.BaseTagsOverride is { Count: > 0 })
                card.BaseTagsOverride = new List<string>(it.BaseTagsOverride);

            if (it.ExtraTags is { Count: > 0 })
            {
                bool hasTinyExtraTag = false;
                foreach (string tag in it.ExtraTags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        string trimmedTag = tag.Trim();
                        card.ExtraTags.Add(trimmedTag);
                        if (string.Equals(trimmedTag, "Tiny", StringComparison.OrdinalIgnoreCase))
                            hasTinyExtraTag = true;
                    }
                }
                // D1：历史镜像仅在 ExtraTags 写 "Tiny" 未写属性时，补 PermanentAdd["Tiny"] = 1 保证客户端 IsTiny() 正常识别
                if (hasTinyExtraTag && (!card.PermanentAdd.TryGetValue("Tiny", out double curTiny) || curTiny <= 0))
                    card.PermanentAdd["Tiny"] = 1;
            }

            if (!ps.Hand.TryPlaceOrShift(card, Math.Clamp(it.Slot, 0, 9)))
                ps.Hand.TryAddAuto(card);
        }

        // 运行期非自定义/非真人静态镜像的技能品阶与野怪技能堆叠护栏（防御旧池/兜底镜像中混入前几天钻技能或全怪物技能）
        bool applyRuntimeSkillGuardrail = !isExempt && !ghost.IsPlayerGhost;
        bool isLiveOfficialTelemetry = string.Equals(ghost.Source, "real_firebazaar", StringComparison.OrdinalIgnoreCase);
        CardTier maxStaticSkillTierForDay = GetMaxAllowedStaticSkillTierForDay(ghost.Day);
        int maxCommonOnlyMonsterSkills = isLiveOfficialTelemetry
            ? (ghost.Day <= 3 ? 1 : (ghost.Day <= 6 ? 2 : 3))
            : (ghost.Day <= 3 ? 0 : 1);
        int commonOnlyKeptCount = 0;
        bool hasAnyNonCommonSkill = false;
        if (applyRuntimeSkillGuardrail)
        {
            foreach (var skCheck in ghost.Skills)
            {
                var tplCheck = repo.GetCard(skCheck.TemplateId)
                    ?? HextechAugmentCatalog.TryGetVirtualSkillTemplate(skCheck.TemplateId);
                if (tplCheck == null || IsBlockedGhostSkillTemplate(tplCheck, isExempt)) continue;
                if (!IsCommonOnlyMonsterSkillTemplate(tplCheck))
                {
                    hasAnyNonCommonSkill = true;
                    break;
                }
            }
        }

        int skillIdx = 0;
        foreach (var sk in ghost.Skills)
        {
            var tpl = repo.GetCard(sk.TemplateId)
                ?? HextechAugmentCatalog.TryGetVirtualSkillTemplate(sk.TemplateId);
            if (tpl == null) continue;
            if (IsBlockedGhostSkillTemplate(tpl, isExempt)) continue;
            string prefix = tpl.Id.Length >= 6 ? tpl.Id[..6] : tpl.Id;
            CardTier skillTier = TierHelper.ParseTier(sk.Tier);
            if (skillTier < tpl.DefaultTier)
                skillTier = tpl.DefaultTier;

            if (applyRuntimeSkillGuardrail
                && !tpl.IsCustomModCard
                && !GameDataRepository.IsSyntheticTestTemplate(tpl))
            {
                bool isKarnokInherent = parsedHero == EHero.Karnok
                    && string.Equals(tpl.Id, RunEngine.KarnokInherentStartingSkillId, StringComparison.OrdinalIgnoreCase);

                if (IsCommonOnlyMonsterSkillTemplate(tpl))
                {
                    int effectiveCommonLimit = (!hasAnyNonCommonSkill && isLiveOfficialTelemetry)
                        ? 1
                        : maxCommonOnlyMonsterSkills;
                    bool blockAllMonsterBoard = !hasAnyNonCommonSkill && !isLiveOfficialTelemetry;
                    if (effectiveCommonLimit <= 0
                        || commonOnlyKeptCount >= effectiveCommonLimit
                        || blockAllMonsterBoard)
                    {
                        RecordClean(tpl.Id, "Skill", "monster_skill_stack_guard");
                        continue;
                    }
                    commonOnlyKeptCount++;
                }

                if (!isKarnokInherent)
                {
                    if (skillTier == CardTier.Legendary)
                    {
                        int minLegendaryDay = isLiveOfficialTelemetry ? 9 : 10;
                        if (ghost.Day < minLegendaryDay)
                        {
                            if (tpl.DefaultTier <= maxStaticSkillTierForDay)
                                skillTier = maxStaticSkillTierForDay;
                            else
                            {
                                RecordClean(tpl.Id, "Tier", "early_legendary_skill_guard");
                                continue;
                            }
                        }
                    }
                    else if (skillTier > maxStaticSkillTierForDay)
                    {
                        if (tpl.DefaultTier <= maxStaticSkillTierForDay)
                        {
                            skillTier = maxStaticSkillTierForDay;
                            RecordClean(tpl.Id, "Tier", "early_high_tier_skill_downgraded");
                        }
                        else
                        {
                            RecordClean(tpl.Id, "Tier", "early_high_tier_skill_dropped");
                            continue;
                        }
                    }
                }
            }

            var skillCard = new CardInstance(tpl, skillTier, null, $"oppskl_{skillIdx++}_{prefix}");
            bool hasSkLayered = (sk.PermanentAdd is { Count: > 0 }) || (sk.PermanentMult is { Count: > 0 });
            if (hasSkLayered)
            {
                if (shouldSanitize)
                {
                    ApplySanitizedLayeredAttributes(skillCard, tpl.Id, sk.PermanentAdd, sk.PermanentMult);
                }
                else
                {
                    if (sk.PermanentAdd != null)
                    {
                        foreach (var (ak, av) in sk.PermanentAdd)
                        {
                            if (!IsDerivedGhostAttributeKey(ak) && double.IsFinite(av) && Math.Abs(av) > 1e-6)
                                skillCard.PermanentAdd[ak] = av;
                        }
                    }
                    if (sk.PermanentMult != null)
                    {
                        foreach (var (ak, mv) in sk.PermanentMult)
                        {
                            if (!IsDerivedGhostAttributeKey(ak) && double.IsFinite(mv) && Math.Abs(mv - 1.0) > 1e-6)
                                skillCard.PermanentMult[ak] = mv;
                        }
                    }
                }
            }
            else if (sk.PermanentAttributes is { Count: > 0 })
            {
                if (shouldSanitize)
                {
                    ApplySanitizedFlatAttributes(skillCard, tpl, sk.PermanentAttributes);
                }
                else
                {
                    foreach (var (ak, av) in sk.PermanentAttributes)
                    {
                        if (IsDerivedGhostAttributeKey(ak)) continue;
                        double baseVal = skillCard.BaseAttributes.GetValueOrDefault(ak, 0);
                        double delta = av - baseVal;
                        if (Math.Abs(delta) > 0.001)
                            skillCard.PermanentAdd[ak] = delta;
                    }
                }
            }
            if (sk.ExtraTags is { Count: > 0 })
            {
                foreach (string tag in sk.ExtraTags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                        skillCard.ExtraTags.Add(tag);
                }
            }
            ps.Skills.Add(skillCard);
        }

        // D2-P1-10 & 厨师冰火位运行期兜底护栏：还原镜像自带 SocketEffects；
        // 若为非自定义/非沙盒的 Jules（厨师）镜像且缺失 SocketEffects，按当天槽位与盘面食材/厨具冰火依赖自动补齐炉灶/冰柜。
        IReadOnlyList<GhostSocketEffect>? effectiveSocketEffects = ghost.SocketEffects;
        if (!isExempt
            && parsedHero == EHero.Jules
            && (effectiveSocketEffects == null || effectiveSocketEffects.Count == 0))
        {
            var synthesized = SynthesizeJulesSocketEffects(ghost, repo);
            if (synthesized.Count > 0)
                effectiveSocketEffects = synthesized;
        }

        if (effectiveSocketEffects is { Count: > 0 })
        {
            int seIdx = 0;
            foreach (var se in effectiveSocketEffects)
            {
                var tpl = repo.GetCard(se.TemplateId);
                if (tpl == null) continue;
                string prefix = tpl.Id.Length >= 6 ? tpl.Id[..6] : tpl.Id;
                string? seEnchantment = se.Enchantment;
                if (shouldSanitize && !string.IsNullOrWhiteSpace(seEnchantment))
                {
                    if (TryResolveValidEnchantment(tpl, seEnchantment, out string canonSeEnch))
                        seEnchantment = canonSeEnch;
                    else
                    {
                        RecordClean(tpl.Id, $"Enchantment:{seEnchantment}", "invalid_enchantment");
                        seEnchantment = null;
                    }
                }
                var seCard = new CardInstance(tpl, TierHelper.ParseTier(se.Tier), seEnchantment, $"oppse_{seIdx++}_{se.Slot}_{prefix}")
                {
                    StartSlot = Math.Clamp(se.Slot, 0, 9),
                };
                if (se.PermanentAttributes is { Count: > 0 })
                {
                    if (shouldSanitize)
                    {
                        ApplySanitizedFlatAttributes(seCard, tpl, se.PermanentAttributes);
                    }
                    else
                    {
                        foreach (var (ak, av) in se.PermanentAttributes)
                        {
                            if (IsDerivedGhostAttributeKey(ak)) continue;
                            double baseVal = seCard.BaseAttributes.GetValueOrDefault(ak, 0);
                            double delta = av - baseVal;
                            if (Math.Abs(delta) > 0.001)
                                seCard.PermanentAdd[ak] = delta;
                        }
                    }
                }
                ps.SocketEffects.Add(seCard);
            }
        }

        if (activeCollector != null)
        {
            activeCollector.RecordBoardScanned(boardAffected);
            if (auditCollector == null && boardAffected && Interlocked.CompareExchange(ref _runtimeFirstAuditLogged, 1, 0) == 0)
            {
                Console.WriteLine(FormatSanitizationAuditSummary("first_runtime_match", RuntimeSanitizationAudit.BuildSummary()));
            }
        }

        ps.MaxEnchantmentSlots = ResolveGhostMaxEnchantmentSlots(ghost, ps, customRules);
        ps.PrepareForCombat();
        return ps;
    }

    /// <summary>
    /// 计算幽灵镜像所需的最小安全附魔槽位上限（与 RunEngine / ArenaDuelService 一致）：
    /// 综合对局规则、multi_enchant 分区标识、盘面虚拟海克斯（sys_hextech:*）与所有已还原卡牌的非 Tiny 附魔总数，
    /// 防止多附魔幽灵镜像在战斗演算与战中动态附魔时被默认单槽截断。
    /// </summary>
    private static int ResolveGhostMaxEnchantmentSlots(
        GhostBoard ghost,
        PlayerState ps,
        CustomRunRuleSet? customRules = null)
    {
        return PlayerStateFactory.SyncMaxEnchantmentSlotsFloor(
            ps: ps,
            customRules: customRules,
            isMultiEnchantPartition: IsMultiEnchantGhostPartition(ghost.PoolPartition));
    }

    private static bool IsMultiEnchantGhostPartition(string? partition)
    {
        if (string.IsNullOrWhiteSpace(partition))
            return false;
        foreach (string rawSeg in partition.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(rawSeg, "multi_enchant", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>官方每日允许的静态/社区镜像最高技能品阶（Day 1 仅 Bronze，Day 2-4 最高 Silver，Day 5-8 最高 Gold，Day 9+ 开放 Diamond）。</summary>
    public static CardTier GetMaxAllowedStaticSkillTierForDay(int day) => Math.Max(1, day) switch
    {
        <= 1 => CardTier.Bronze,
        <= 4 => CardTier.Silver,
        <= 8 => CardTier.Gold,
        _ => CardTier.Diamond,
    };

    private static bool IsCommonOnlyMonsterSkillTemplate(CardTemplate tpl)
        => tpl.Heroes is { Count: 1 }
           && string.Equals(tpl.Heroes[0], "Common", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 为缺失 SocketEffects 的 Jules（厨师）镜像确定性合成符合当天解锁槽位与盘面冰火依赖的炉灶（Stove）/冰柜（Cooler）。
    /// </summary>
    public static List<GhostSocketEffect> SynthesizeJulesSocketEffects(GhostBoard ghost, GameDataRepository? repo)
    {
        var result = new List<GhostSocketEffect>();
        if (ghost == null || repo == null)
            return result;
        if (repo.GetCard(JulesStoveSocketEffectId) == null || repo.GetCard(JulesCoolerSocketEffectId) == null)
            return result;

        int day = Math.Max(1, ghost.Day);
        int level = Math.Max(1, ghost.Level);
        int effMask = ComputeEffectiveUnlockedSlotsMask(ghost, repo);
        var unlockedSlots = new List<int>(10);
        for (int s = 0; s < 10; s++)
        {
            if ((effMask & (1 << s)) != 0)
                unlockedSlots.Add(s);
        }
        if (unlockedSlots.Count == 0)
            return result;

        (int minSockets, int maxSockets) = day switch
        {
            <= 1 => level >= 2 ? (2, 2) : (1, 1),
            2 => (2, 2),
            <= 4 => (2, 3),
            <= 7 => (3, 4),
            _ => (4, 5),
        };
        minSockets = Math.Min(minSockets, unlockedSlots.Count);
        maxSockets = Math.Min(maxSockets, unlockedSlots.Count);

        var items = ghost.Items ?? [];
        var itemSlots = new List<List<int>>(items.Count);
        var slotToItem = new Dictionary<int, int>(10);
        var needsHeated = new bool[items.Count];
        var needsChilled = new bool[items.Count];
        var heatedAdj = new bool[items.Count];
        var heatedLeft = new bool[items.Count];
        var chilledAdj = new bool[items.Count];
        var wantsNonHeated = new bool[items.Count];
        var isFood = new bool[items.Count];
        var isTool = new bool[items.Count];
        var isPizzaCutter = new bool[items.Count];

        int heatedTheme = 0;
        int chilledTheme = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var tpl = repo.GetCard(it.TemplateId);
            int w = ResolveGhostItemEffectiveWidth(it, tpl);
            var slots = new List<int>(w);
            for (int offset = 0; offset < w; offset++)
            {
                int s = it.Slot + offset;
                if (s is >= 0 and < 10 && (effMask & (1 << s)) != 0)
                {
                    slots.Add(s);
                    slotToItem[s] = i;
                }
            }
            itemSlots.Add(slots);
            if (tpl == null) continue;

            var sb = new StringBuilder();
            if (tpl.Localization?.Tooltips != null)
            {
                foreach (var tt in tpl.Localization.Tooltips)
                {
                    if (!string.IsNullOrEmpty(tt?.Content?.Text))
                    {
                        sb.Append(tt.Content.Text);
                        sb.Append(" ; ");
                    }
                }
            }
            string tips = sb.ToString();
            needsHeated[i] = tips.Contains("Heated:", StringComparison.OrdinalIgnoreCase);
            needsChilled[i] = tips.Contains("Chilled:", StringComparison.OrdinalIgnoreCase);
            heatedAdj[i] = tips.Contains("Adjacent items are Heated", StringComparison.OrdinalIgnoreCase);
            heatedLeft[i] = tips.Contains("item to the left is Heated", StringComparison.OrdinalIgnoreCase);
            chilledAdj[i] = tips.Contains("Adjacent items are Chilled", StringComparison.OrdinalIgnoreCase);
            wantsNonHeated[i] = tips.Contains("non-Heated", StringComparison.OrdinalIgnoreCase);
            isPizzaCutter[i] = string.Equals(tpl.InternalName, "Pizza Cutter", StringComparison.OrdinalIgnoreCase);

            bool hasHeatedRef = tpl.HiddenTags.Contains("HeatedReference", StringComparer.OrdinalIgnoreCase)
                || tpl.Tags.Contains("HeatedReference", StringComparer.OrdinalIgnoreCase);
            bool hasChilledRef = tpl.HiddenTags.Contains("ChilledReference", StringComparer.OrdinalIgnoreCase)
                || tpl.Tags.Contains("ChilledReference", StringComparer.OrdinalIgnoreCase);
            isFood[i] = tpl.Tags.Contains("Food", StringComparer.OrdinalIgnoreCase);
            isTool[i] = tpl.Tags.Contains("Tool", StringComparer.OrdinalIgnoreCase);

            if (needsHeated[i]) heatedTheme += 2;
            else if (hasHeatedRef && !wantsNonHeated[i]) heatedTheme += 1;

            if (needsChilled[i]) chilledTheme += 2;
            else if (hasChilledRef) chilledTheme += 1;
        }

        var passiveHeated = new HashSet<int>();
        var passiveChilled = new HashSet<int>();
        var pizzaRightFood = new HashSet<int>();

        for (int i = 0; i < items.Count; i++)
        {
            if (itemSlots[i].Count == 0) continue;
            int leftS = itemSlots[i][0] - 1;
            int rightS = itemSlots[i][^1] + 1;
            bool hasLeft = slotToItem.TryGetValue(leftS, out int leftIdx);
            bool hasRight = slotToItem.TryGetValue(rightS, out int rightIdx);
            if (heatedAdj[i])
            {
                if (hasLeft) passiveHeated.Add(leftIdx);
                if (hasRight) passiveHeated.Add(rightIdx);
            }
            if (heatedLeft[i] && hasLeft) passiveHeated.Add(leftIdx);
            if (chilledAdj[i])
            {
                if (hasLeft) passiveChilled.Add(leftIdx);
                if (hasRight) passiveChilled.Add(rightIdx);
            }
            if (isPizzaCutter[i] && hasRight && isFood[rightIdx])
                pizzaRightFood.Add(rightIdx);
        }

        var assigned = new SortedDictionary<int, bool>(); // slot -> true=Stove, false=Cooler
        var coveredStove = new HashSet<int>();
        var coveredCooler = new HashSet<int>();

        bool TryAssign(int itemIdx, bool isStove)
        {
            if (assigned.Count >= maxSockets) return false;
            var covered = isStove ? coveredStove : coveredCooler;
            if (covered.Contains(itemIdx)) return false;

            var slots = itemSlots[itemIdx];
            var free = new List<int>(slots.Count);
            for (int k = 0; k < slots.Count; k++)
            {
                if (!assigned.ContainsKey(slots[k]))
                    free.Add(slots[k]);
            }
            if (free.Count == 0) return false;
            int chosenSlot = free[free.Count / 2];
            assigned[chosenSlot] = isStove;
            covered.Add(itemIdx);
            return true;
        }

        // 1. 强单温需求物品（优先未被邻格覆盖者）
        var p1 = new List<(int Priority, int Idx, bool IsStove)>();
        for (int i = 0; i < items.Count; i++)
        {
            if (needsHeated[i] && !needsChilled[i])
                p1.Add((passiveHeated.Contains(i) ? 2 : 0, i, true));
            else if (needsChilled[i] && !needsHeated[i])
                p1.Add((passiveChilled.Contains(i) ? 2 : 0, i, false));
        }
        p1.Sort((a, b) => a.Priority != b.Priority ? a.Priority.CompareTo(b.Priority) : a.Idx.CompareTo(b.Idx));
        foreach (var (_, idx, isStove) in p1)
            TryAssign(idx, isStove);

        // 2. Pizza Cutter 右侧食物 + 双温物品（Cornucopia / LauLau / Feast）
        foreach (int idx in pizzaRightFood.OrderBy(x => x))
        {
            if (!passiveHeated.Contains(idx))
                TryAssign(idx, true);
        }
        for (int i = 0; i < items.Count; i++)
        {
            if (needsHeated[i] && needsChilled[i])
            {
                bool preferStove = heatedTheme >= chilledTheme;
                TryAssign(i, preferStove);
                if (itemSlots[i].Count >= 2 && assigned.Count < maxSockets)
                    TryAssign(i, !preferStove);
            }
        }

        // 3. 补足当天最低炉灶/冰柜槽位数（确定性偏向主题，中性时按 BoardId 哈希稳定选火/冰）
        int hashBias = string.IsNullOrEmpty(ghost.BoardId)
            ? day
            : StringComparer.Ordinal.GetHashCode(ghost.BoardId);
        bool defaultStove = heatedTheme > chilledTheme
            || (heatedTheme == chilledTheme && (hashBias & 1) == 0);

        if (assigned.Count < minSockets)
        {
            var fillOrder = Enumerable.Range(0, items.Count)
                .OrderBy(i => isFood[i] ? 0 : (isTool[i] ? 1 : 2))
                .ThenBy(i => wantsNonHeated[i] ? 1 : 0)
                .ThenBy(i => i);
            foreach (int i in fillOrder)
            {
                if (assigned.Count >= minSockets) break;
                bool pickStove = wantsNonHeated[i] ? false : defaultStove;
                if (heatedTheme == chilledTheme && assigned.Count >= 1 && day >= 2 && !wantsNonHeated[i])
                {
                    int stoves = assigned.Values.Count(v => v);
                    int coolers = assigned.Count - stoves;
                    pickStove = stoves <= coolers;
                }
                TryAssign(i, pickStove);
            }
        }

        for (int i = 0; i < unlockedSlots.Count && assigned.Count < minSockets; i++)
        {
            int s = unlockedSlots[i];
            if (assigned.ContainsKey(s)) continue;
            int stoves = assigned.Values.Count(v => v);
            int coolers = assigned.Count - stoves;
            bool pickStove = heatedTheme > chilledTheme || (heatedTheme == chilledTheme && stoves <= coolers);
            assigned[s] = pickStove;
        }

        foreach (var (slot, isStove) in assigned)
        {
            result.Add(new GhostSocketEffect
            {
                Slot = slot,
                TemplateId = isStove ? JulesStoveSocketEffectId : JulesCoolerSocketEffectId,
                Tier = "Diamond",
            });
        }
        return result;
    }

    /// <summary>保持唯一 3 参签名兼容反射单测（避免同名重载触发 AmbiguousMatchException）。</summary>
    private static GhostBoard BuildFallbackGhost(
        int day,
        Random rng,
        GameDataRepository? repo)
        => BuildFallbackGhostWithHistory(day, rng, repo, recentOpponentHeroes: null);

    private static GhostBoard BuildFallbackGhostWithHistory(
        int day,
        Random rng,
        GameDataRepository? repo,
        IReadOnlyList<string>? recentOpponentHeroes)
        => BuildDynamicFallbackGhost(
            day,
            rng,
            repo,
            poolPartition: StandardPartition,
            isCustomRule: false,
            recentOpponentHeroes: recentOpponentHeroes,
            validCardIds: null,
            endlessTiers: null,
            boardIdPrefix: "fallback");

    /// <summary>
    /// 统一构造合规的动态兜底对手镜像（供 <see cref="PvpGhostPool"/> 空池兜底与 <c>RunEngine.BuildEmergencyFallbackGhost</c> 共享，杜绝双份实现漂移）：
    /// - Day 1 严守起始 300 血与中间 4 格（Socket 3..6）约束；
    /// - Day 5+ 填满 8~10 格合规装备、按天数匹配品阶/附魔、采用天梯中位数血量曲线并配备合理基础战斗技能；
    /// - 若目标分区属于无尽模式且 <paramref name="day"/> &gt; 10，自动以 Day 10 为基准盘面（SourceDay = 10）经 <see cref="BuildScaledEndlessGhost"/> 强化，避免相对缩放锁死 1.0x。
    /// </summary>
    public static GhostBoard BuildDynamicFallbackGhost(
        int day,
        Random rng,
        GameDataRepository? repo,
        string? poolPartition = null,
        bool isCustomRule = false,
        IReadOnlyList<string>? recentOpponentHeroes = null,
        IReadOnlySet<string>? validCardIds = null,
        EndlessTierIndex? endlessTiers = null,
        string? boardIdPrefix = null)
    {
        rng ??= Random.Shared;
        int clampedDay = Math.Max(1, day);
        string normPartition = NormalizePartition(poolPartition, isCustomRule);
        string effectivePrefix = string.IsNullOrWhiteSpace(boardIdPrefix) ? "fallback" : boardIdPrefix.Trim();

        if (IsEndlessPartition(normPartition) && clampedDay > 10)
        {
            int baseDay = Math.Min(clampedDay, 10);
            var baseBoard = BuildDynamicFallbackGhostCore(
                baseDay,
                rng,
                repo,
                StandardPartition,
                isCustomRule: false,
                recentOpponentHeroes,
                validCardIds,
                effectivePrefix);
            return BuildScaledEndlessGhost(baseBoard, clampedDay, rng, repo, endlessTiers, normPartition);
        }

        return BuildDynamicFallbackGhostCore(
            clampedDay,
            rng,
            repo,
            normPartition,
            isCustomRule,
            recentOpponentHeroes,
            validCardIds,
            effectivePrefix);
    }

    private static GhostBoard BuildDynamicFallbackGhostCore(
        int clampedDay,
        Random rng,
        GameDataRepository? repo,
        string poolPartition,
        bool isCustomRule,
        IReadOnlyList<string>? recentOpponentHeroes,
        IReadOnlySet<string>? validCardIds,
        string boardIdPrefix)
    {
        var heroes = HeroNames.PlayableHeroes;
        string hero = PickDiverseFallbackHero(heroes, recentOpponentHeroes, rng);
        int unlockedMask = DefaultUnlockedMaskForDay(clampedDay);
        var (minHp, maxHp, maxLv) = GetSaneBoundsForDay(clampedDay);
        int hp = clampedDay == 1
            ? GameDefaults.StartingHealth
            : Math.Clamp(GetExpectedMedianHealthForDay(clampedDay), minHp, maxHp);
        int level = Math.Clamp(clampedDay + 1, 2, Math.Max(2, maxLv));
        int income = Math.Clamp(5 + Math.Max(0, clampedDay - 1), 5, 25);
        int gold = clampedDay <= 1 ? 0 : Math.Clamp(clampedDay * 3, 0, 50);

        // D2-P2-06：严格在 DefaultUnlockedMaskForDay(clampedDay) 已解锁连续槽位内落子（如 Day 1 仅限槽位 3..6），零越界
        int minSlot = 0;
        while (minSlot < 10 && (unlockedMask & (1 << minSlot)) == 0) minSlot++;
        int maxExclusiveSlot = minSlot;
        while (maxExclusiveSlot < 10 && (unlockedMask & (1 << maxExclusiveSlot)) != 0) maxExclusiveSlot++;
        int unlockedCount = Math.Max(0, maxExclusiveSlot - minSlot);

        int targetSlots = clampedDay switch
        {
            1 => Math.Min(unlockedCount, 3),
            2 => Math.Min(unlockedCount, 5),
            3 => Math.Min(unlockedCount, 7),
            4 => Math.Min(unlockedCount, 8),
            _ => unlockedCount, // Day 5+ 占满 8~10 格
        };

        CardTier targetItemTier = clampedDay >= 10 ? CardTier.Diamond
            : clampedDay >= 6 ? CardTier.Gold
            : clampedDay >= 3 ? CardTier.Silver
            : CardTier.Bronze;
        int enchantBudget = clampedDay >= 10 ? 2 : clampedDay >= 7 ? 1 : 0;

        var items = new List<GhostItem>();
        if (repo != null && unlockedCount > 0)
        {
            bool allowLarge = clampedDay >= 3 && unlockedCount >= 8;
            var rawPool = repo.GetSpawnableItemsForHero(hero)
                .Where(c => allowLarge || c.CardSize != CardSize.Large)
                .ToList();
            var cleanPool = rawPool
                .Where(c => !IsBlockedOrPlaceholderGhostItemTemplate(c, isExemptCustomOrSandbox: false, validCardIds: validCardIds))
                .ToList();
            if (cleanPool.Count == 0 && validCardIds is { Count: > 0 })
            {
                cleanPool = rawPool
                    .Where(c => !IsBlockedOrPlaceholderGhostItemTemplate(c, isExemptCustomOrSandbox: false, validCardIds: null))
                    .ToList();
            }
            var pool = cleanPool.Count > 0 ? cleanPool : rawPool;

            var usedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int largeCount = 0;
            int slot = minSlot;
            int occupied = 0;

            while (pool.Count > 0 && slot < maxExclusiveSlot && occupied < targetSlots)
            {
                int remaining = maxExclusiveSlot - slot;
                int maxAllowedWidth = Math.Min(remaining, largeCount >= 1 ? 2 : 3);

                // 优先选择尚未重复的合法装备；若无可选则放宽至同卡最多 2 张（严禁 >=3 张触发异常重复）
                var candidates = pool.Where(c =>
                {
                    int cw = c.CardSize switch { CardSize.Large => 3, CardSize.Medium => 2, _ => 1 };
                    return cw <= maxAllowedWidth && usedCounts.GetValueOrDefault(c.Id, 0) == 0;
                }).ToList();
                if (candidates.Count == 0)
                {
                    candidates = pool.Where(c =>
                    {
                        int cw = c.CardSize switch { CardSize.Large => 3, CardSize.Medium => 2, _ => 1 };
                        return cw <= maxAllowedWidth && usedCounts.GetValueOrDefault(c.Id, 0) < 2;
                    }).ToList();
                }
                if (candidates.Count == 0)
                    break;

                var tpl = candidates[rng.Next(candidates.Count)];
                int w = tpl.CardSize switch { CardSize.Large => 3, CardSize.Medium => 2, _ => 1 };
                var clampedTier = SpawnQueryEngine.ClampToSupportedTier(tpl, targetItemTier);

                string? ench = null;
                if (enchantBudget > 0)
                {
                    ench = PickLegalEnchantment(tpl, rng);
                    if (!string.IsNullOrWhiteSpace(ench))
                        enchantBudget--;
                }

                items.Add(new GhostItem
                {
                    Slot = slot,
                    Width = w,
                    TemplateId = tpl.Id,
                    InternalName = tpl.InternalName,
                    Tier = clampedTier.ToString(),
                    Enchantment = ench,
                });
                usedCounts[tpl.Id] = usedCounts.GetValueOrDefault(tpl.Id, 0) + 1;
                if (w >= 3) largeCount++;
                slot += w;
                occupied += w;
            }
        }

        int targetSkillCount = clampedDay switch
        {
            <= 1 => 0,
            2 or 3 => 1,
            4 or 5 => 2,
            6 or 7 => 3,
            8 or 9 => 4,
            _ => 5,
        };
        var skills = new List<GhostSkill>(targetSkillCount);
        if (repo != null && targetSkillCount > 0)
        {
            CardTier targetSkillTier = clampedDay >= 10 ? CardTier.Diamond
                : clampedDay >= 7 ? CardTier.Gold
                : clampedDay >= 4 ? CardTier.Silver
                : CardTier.Bronze;

            var rawSkills = repo.GetSpawnableSkillsForHero(hero, includeCommon: true);
            var cleanSkills = rawSkills
                .Where(s => !IsBlockedGhostSkillTemplate(s, isExemptCustomOrSandbox: false, validCardIds: validCardIds, out _)
                    && !MonsterPool.IsBlockedDebugOrBlankArtSkill(s))
                .ToList();
            if (cleanSkills.Count == 0 && validCardIds is { Count: > 0 })
            {
                cleanSkills = rawSkills
                    .Where(s => !IsBlockedGhostSkillTemplate(s, isExemptCustomOrSandbox: false, validCardIds: null, out _)
                        && !MonsterPool.IsBlockedDebugOrBlankArtSkill(s))
                    .ToList();
            }

            var pickedSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int attempts = Math.Max(targetSkillCount * 6, 24);
            while (skills.Count < targetSkillCount && cleanSkills.Count > 0 && attempts-- > 0)
            {
                var skTpl = cleanSkills[rng.Next(cleanSkills.Count)];
                if (!pickedSkillIds.Add(skTpl.Id)) continue;
                var clampedSkillTier = SpawnQueryEngine.ClampToSupportedTier(skTpl, targetSkillTier);
                skills.Add(new GhostSkill
                {
                    TemplateId = skTpl.Id,
                    InternalName = skTpl.InternalName,
                    Tier = clampedSkillTier.ToString(),
                });
            }
        }

        var board = new GhostBoard
        {
            BoardId = $"{boardIdPrefix}_d{clampedDay}",
            Day = clampedDay,
            SourceDay = clampedDay,
            Hero = hero,
            Level = level,
            HealthMax = hp,
            Gold = gold,
            Income = income,
            Prestige = 20,
            Wins = Math.Max(0, clampedDay - 1),
            UnlockedSlotsMask = unlockedMask,
            PowerBucket = clampedDay >= 10 ? "Strong" : "Normal",
            EstimatedWinRate = 0.5,
            IsCustomRule = isCustomRule,
            PoolPartition = poolPartition,
            Items = items,
            Skills = skills,
        };
        if (string.Equals(hero, HeroNames.Jules, StringComparison.OrdinalIgnoreCase) && repo != null)
        {
            var julesSockets = SynthesizeJulesSocketEffects(board, repo);
            if (julesSockets.Count > 0)
            {
                board = new GhostBoard
                {
                    BoardId = board.BoardId,
                    Day = board.Day,
                    SourceDay = board.SourceDay,
                    Hero = board.Hero,
                    Level = board.Level,
                    HealthMax = board.HealthMax,
                    Gold = board.Gold,
                    Income = board.Income,
                    Prestige = board.Prestige,
                    Wins = board.Wins,
                    UnlockedSlotsMask = board.UnlockedSlotsMask,
                    PowerBucket = board.PowerBucket,
                    EstimatedWinRate = board.EstimatedWinRate,
                    IsCustomRule = board.IsCustomRule,
                    PoolPartition = board.PoolPartition,
                    Items = board.Items,
                    Skills = board.Skills,
                    SocketEffects = julesSockets,
                };
            }
        }
        return board;
    }

    private static string PickDiverseFallbackHero(
        IReadOnlyList<string> heroes,
        IReadOnlyList<string>? recentOpponentHeroes,
        Random rng)
    {
        if (heroes.Count == 0) return "Vanessa";
        if (recentOpponentHeroes == null || recentOpponentHeroes.Count == 0)
            return heroes[rng.Next(heroes.Count)];

        string last = recentOpponentHeroes[^1];
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < recentOpponentHeroes.Count; i++)
        {
            string h = recentOpponentHeroes[i];
            if (!string.IsNullOrWhiteSpace(h))
                counts[h] = counts.GetValueOrDefault(h, 0) + 1;
        }
        int minCount = int.MaxValue;
        var candidates = new List<string>(heroes.Count);
        for (int i = 0; i < heroes.Count; i++)
        {
            string h = heroes[i];
            if (string.Equals(h, last, StringComparison.OrdinalIgnoreCase)) continue;
            int c = counts.GetValueOrDefault(h, 0);
            if (c < minCount)
            {
                minCount = c;
                candidates.Clear();
                candidates.Add(h);
            }
            else if (c == minCount)
            {
                candidates.Add(h);
            }
        }
        return candidates.Count > 0
            ? candidates[rng.Next(candidates.Count)]
            : heroes[rng.Next(heroes.Count)];
    }

    private static bool IsDerivedGhostAttributeKey(string key)
        => string.Equals(key, "Ammo", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "BuyPrice", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "QuestCompletedCount", StringComparison.OrdinalIgnoreCase);

    private static string? GetStr(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int GetInt(JsonElement el, string name, int fallback)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : fallback;
}

/// <summary>镜像池多维内存搜索请求 DTO。</summary>
public sealed class GhostPoolSearchRequest
{
    public int? Day { get; set; }
    public string? Hero { get; set; }
    public string? PowerBucket { get; set; }     // "" | Weak | Normal | Strong | MetaBoss
    public string? Source { get; set; }          // "" | community | player | ai
    public string? Partition { get; set; }       // 可选分区过滤（为空时不限或按需）
    public int? HpMin { get; set; }
    public int? HpMax { get; set; }
    public int? LevelMin { get; set; }
    public int? LevelMax { get; set; }
    public string? Keyword { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

/// <summary>镜像池搜索分页响应 DTO。</summary>
public sealed class GhostPoolSearchResult
{
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public bool Truncated { get; set; }
    public bool IndexBuilding { get; set; }
    public List<PvpGhostPool.GhostBoard> Items { get; set; } = new();
}
