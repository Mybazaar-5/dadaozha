using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;
using CoreCardTemplate = BazaarCore.Models.CardTemplate;
using CoreMonsterTemplate = BazaarCore.Models.MonsterTemplate;

namespace BazaarServer.Advisor;

// =============================================================================
// 全栈冻结契约 #6：Advisor HTTP / SSE 统一 JSON DTO（camelCase 序列化）
// =============================================================================

public sealed class AdvisorStateDto
{
    public bool HasActiveRun { get; init; }
    public string? RunId { get; init; }
    public string Fingerprint { get; init; } = string.Empty;
    public int Day { get; init; }
    public int Hour { get; init; }
    public string RunState { get; init; } = string.Empty;
    public string Hero { get; init; } = string.Empty;
    public int PlayerHealth { get; init; }
    public int TargetDummyHealth { get; init; }
    public AdvisorBoardDto? Board { get; init; }
    public List<AdvisorMonsterDto> Monsters { get; init; } = new();
    public StashDigestDto StashDigest { get; init; } = new();
    public List<AdvisorCandidateDto> Candidates { get; init; } = new();
}

public sealed class AdvisorBoardDto
{
    public int Samples { get; init; }
    public double DurationMs { get; init; }
    public int StepMs { get; init; } = CombatMetricsSink.BucketSizeMs;
    public double? KillTimeMs { get; init; }
    public double TotalDamage { get; init; }
    public double TotalDefense { get; init; }

    public double[] DirectDamageCurve { get; init; } = Array.Empty<double>();
    public double[] BurnDamageCurve { get; init; } = Array.Empty<double>();
    public double[] PoisonDamageCurve { get; init; } = Array.Empty<double>();
    public double[] TotalDamageCurve { get; init; } = Array.Empty<double>();

    public double[] ShieldCurve { get; init; } = Array.Empty<double>();
    public double[] HealthMaxGainCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveHealCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveRegenCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveLifestealCurve { get; init; } = Array.Empty<double>();
    public double[] TotalDefenseCurve { get; init; } = Array.Empty<double>();

    public AdvisorControlDto Control { get; init; } = new();
    public List<AdvisorCardDto> Cards { get; init; } = new();
    public List<AdvisorSynergyEdgeDto> SynergyEdges { get; init; } = new();
}

public sealed class AdvisorControlDto
{
    public double SlowCount { get; init; }
    public double SlowMs { get; init; }
    public double FreezeCount { get; init; }
    public double FreezeMs { get; init; }
    public double FlyingChangeCount { get; init; }
    public double DestroyCount { get; init; }
}

public sealed class AdvisorCardDto
{
    public string InstanceId { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsSkill { get; init; }
    public double? FirstCastMs { get; init; }
    public double CastCount { get; init; }
    public double Damage { get; init; }
    public double Damage15 { get; init; }
    public double Damage30 { get; init; }
    public double Damage45 { get; init; }
    public double Defense { get; init; }
    public double Defense15 { get; init; }
    public double Defense30 { get; init; }
    public double Defense45 { get; init; }
    public string TooltipSummary { get; init; } = string.Empty;
}

public sealed class AdvisorSynergyEdgeDto
{
    public string SourceId { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public string TargetId { get; init; } = string.Empty;
    public string TargetName { get; init; } = string.Empty;
    public string EffectType { get; init; } = string.Empty;
    public double Count { get; init; }
    public double Value { get; init; }
    public double DurationMs { get; init; }
}

public sealed class AdvisorMonsterQuestPreviewDto
{
    public string CardInstanceId { get; init; } = string.Empty;
    public string CardTemplateId { get; init; } = string.Empty;
    public string CardName { get; init; } = string.Empty;
    public string QuestKey { get; init; } = string.Empty;
    public string QuestLabel { get; init; } = string.Empty;
    public double CompletionRatePct { get; init; }
    public double CurrentValue { get; init; }
    public double ProjectedValue { get; init; }
    public double TargetValue { get; init; }
    public bool LikelyCompletes { get; init; }
}

public sealed class AdvisorMonsterDto
{
    public string EncounterInstanceId { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Samples { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public int Draws { get; init; }
    public double WinRate { get; init; }
    public double AvgDurationMs { get; init; }
    public double AvgPlayerHpRemaining { get; init; }
    public bool Frozen { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AdvisorMonsterQuestPreviewDto>? QuestPreviews { get; init; }
}

public sealed class AdvisorCandidateDto
{
    public string InstanceId { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string CandidateType { get; init; } = string.Empty;
    public string Tier { get; init; } = "Bronze";
    public int Price { get; init; }
    public string? Enchantment { get; init; }
}

public sealed class AdvisorCardEnchantmentItemDto
{
    public string Type { get; init; } = string.Empty;
    public string NameZh { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
}

public sealed class AdvisorCardEnchantmentsResponse
{
    public bool Ok { get; init; }
    public string TemplateId { get; init; } = string.Empty;
    public string CardName { get; init; } = string.Empty;
    public string Tier { get; init; } = "Bronze";
    public List<AdvisorCardEnchantmentItemDto> Enchantments { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

public sealed class AdvisorEncounterPreviewChoiceDto
{
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}

public sealed class AdvisorEncounterPreviewResponse
{
    public bool Ok { get; init; }
    public bool Supported { get; init; }
    public string TemplateId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public List<string> Rules { get; init; } = new();
    public List<AdvisorEncounterPreviewChoiceDto> Choices { get; init; } = new();
    public int TotalChoices { get; init; }
    public bool HasDynamicPool { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

public sealed class AdvisorMonsterMoreRequest
{
    public string? EncounterInstanceId { get; set; }
    public int? TargetSamples { get; set; }
}

public sealed class AdvisorMonsterMoreResponse
{
    public bool Ok { get; init; }
    public AdvisorMonsterDto? Monster { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

public sealed class AdvisorPreviewRequest
{
    public string? CandidateInstanceId { get; set; }
    public string? CandidateType { get; set; }
    public string? TargetInstanceId { get; set; }
    public int? TargetSocket { get; set; }
    public int? HorizonSec { get; set; }
}

public sealed class AdvisorPreviewResponse
{
    public bool Ok { get; init; }
    public string CandidateInstanceId { get; init; } = string.Empty;
    public string CandidateName { get; init; } = string.Empty;
    public string CandidateType { get; init; } = string.Empty;
    public string BaselineFingerprint { get; init; } = string.Empty;
    public int HorizonSec { get; init; }
    public double[] PreviewTotalDamageCurve { get; init; } = Array.Empty<double>();
    public double[] PreviewTotalDefenseCurve { get; init; } = Array.Empty<double>();
    public double DeltaDamage { get; init; }
    public double DeltaDefense { get; init; }
    public double? DeltaKillTimeMs { get; init; }
    public double? BaselineKillTimeMs { get; init; }
    public double? PreviewKillTimeMs { get; init; }
    public string Summary { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionNote { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReplacedCardNames { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReplacedInstanceIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>
/// 服务端局内军师分析与实时伴生核心服务：
/// - 严格执行三层云服算力保护：
///   1) 有界盘面指纹 LRU + TTL 缓存（默认 256 条），命中零模拟秒返；
///   2) 单账号同时最多 1 个在途分析任务，新请求立即 Cancel 旧请求（防止悬停排队雪崩）；
///   3) 与主对局隔离的受限分析并发池 SemaphoreSlim(Math.Max(2, ProcessorCount / 2))；
/// - 严守锁纪律：仅在 session.Gate 内做毫秒级只读深拷贝快照并立刻释放，全部 CombatAnalyticsEngine 模拟在锁外执行；
/// - 严禁计算幽灵池 PvP 赛前胜率、严禁做排列暴力寻优；
/// - 支持战后 PvE 野怪胜率冻结回顾与 50→100→200→500 无损追加模拟。
/// </summary>
public sealed class AdvisorService
{
    public const int DefaultBoardSamples = 20;
    public const int DefaultMonsterSamples = 50;
    public const int MaxMonsterSamples = 500;
    public const int DefaultPreviewHorizonSec = 30;
    public const int DefaultLruCapacity = 256;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PreviewCacheTtl = TimeSpan.FromMinutes(5);

    private readonly SessionStore _sessions;
    private readonly ServerModHost? _modHost;
    private readonly CardPool? _cardPool;
    private readonly MonsterPoolStore? _monsterPoolStore;
    private readonly ServerRuntimeSnapshotProvider? _runtimeSnapshots;

    // 第三层保护：与主对局完全隔离的分析并发门控
    private readonly int _maxAnalysisConcurrency;
    private readonly SemaphoreSlim _computeGate;

    // 第二层保护：单账号同时仅允许 1 个在途分析任务（新请求立即取消旧任务）
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightByAccount = new(StringComparer.OrdinalIgnoreCase);

    // 第一层保护：有界指纹 LRU + TTL 缓存
    private readonly BoundedLruCache<string, BoardAnalysisResult> _boardCache;
    private readonly BoundedLruCache<string, List<MonsterMatchupResult>> _monsterBatchCache;
    private readonly BoundedLruCache<string, AdvisorPreviewResponse> _previewCache;

    // 账号维度野怪三选一与战后冻结记忆、最近一次成功盘面分析（供超深无尽局软超时优雅降级复用，防军师摆烂）
    private readonly ConcurrentDictionary<string, AccountMonsterMemory> _monsterMemoryByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BoardAnalysisResult> _lastBoardByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _softComputeTimeout;
    private readonly TimeSpan _gateAcquireTimeout;
    private long _monsterVersionSeq;

    // SSE 账号实时更新订阅者
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<byte>>> _sseSubscribers = new(StringComparer.OrdinalIgnoreCase);

    public int MaxAnalysisConcurrency => _maxAnalysisConcurrency;
    public int CachedBoardCount => _boardCache.Count;
    public int CachedPreviewCount => _previewCache.Count;
    public TimeSpan EffectiveSoftComputeTimeout => _softComputeTimeout;

    public AdvisorService(
        SessionStore sessions,
        ServerModHost? modHost = null,
        CardPool? cardPool = null,
        MonsterPoolStore? monsterPoolStore = null,
        ServerRuntimeSnapshotProvider? runtimeSnapshots = null,
        int lruCapacity = DefaultLruCapacity,
        TimeSpan? cacheTtl = null,
        TimeSpan? softComputeTimeout = null,
        TimeSpan? gateAcquireTimeout = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _modHost = modHost;
        _cardPool = cardPool;
        _monsterPoolStore = monsterPoolStore;
        _runtimeSnapshots = runtimeSnapshots;

        _maxAnalysisConcurrency = Math.Max(2, Environment.ProcessorCount / 2);
        _computeGate = new SemaphoreSlim(_maxAnalysisConcurrency, _maxAnalysisConcurrency);
        _softComputeTimeout = softComputeTimeout is { Ticks: > 0 } st ? st : SoftComputeTimeout;
        _gateAcquireTimeout = gateAcquireTimeout is { Ticks: > 0 } gt ? gt : DefaultGateAcquireTimeout;

        int cap = Math.Clamp(lruCapacity, 16, 2048);
        var ttl = cacheTtl is { Ticks: > 0 } t ? t : DefaultCacheTtl;
        _boardCache = new BoundedLruCache<string, BoardAnalysisResult>(cap, ttl);
        _monsterBatchCache = new BoundedLruCache<string, List<MonsterMatchupResult>>(cap, ttl);
        _previewCache = new BoundedLruCache<string, AdvisorPreviewResponse>(cap, PreviewCacheTtl);
    }

    // =========================================================================
    // 公开主入口：State / Monster-More / Preview / SSE 轻量探测与通知
    // =========================================================================

    /// <summary>
    /// 通知指定账号的 SSE 伴生订阅者立即检查最新状态（供内部扩展或外部事件触发调用，非阻塞）。
    /// </summary>
    public void NotifyAccountUpdated(string? accountId)
    {
        string norm = NormalizeAccountKey(accountId);
        if (string.IsNullOrEmpty(norm)) return;
        if (!_sseSubscribers.TryGetValue(norm, out var map) || map.IsEmpty)
            return;

        foreach (var ch in map.Values)
            ch.Writer.TryWrite(1);
    }

    /// <summary>
    /// 注册指定账号的 SSE 更新通知通道，返回读端与释放委托。
    /// </summary>
    public (ChannelReader<byte> Reader, Action Unsubscribe) SubscribeAccountUpdates(string accountId)
    {
        string norm = NormalizeAccountKey(accountId);
        var ch = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        var subId = Guid.NewGuid();
        var map = _sseSubscribers.GetOrAdd(norm, _ => new ConcurrentDictionary<Guid, Channel<byte>>());
        map[subId] = ch;

        void Unsubscribe()
        {
            if (_sseSubscribers.TryGetValue(norm, out var bucket))
            {
                bucket.TryRemove(subId, out _);
                if (bucket.IsEmpty)
                    _sseSubscribers.TryRemove(norm, out _);
            }
            ch.Writer.TryComplete();
        }

        return (ch.Reader, Unsubscribe);
    }

    /// <summary>
    /// 查询指定物品模板在对应品阶下的全量附魔中文效果一览（优先使用玩家当前活跃局含 Mod 覆盖的 ActiveRepository，回退全局 GameDataRepository）。
    /// </summary>
    public (int StatusCode, AdvisorCardEnchantmentsResponse Response) GetCardEnchantments(
        string? accountId,
        string? templateId,
        string? tierRaw,
        GameDataRepository? fallbackRepo)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            return (400, new AdvisorCardEnchantmentsResponse
            {
                Ok = false,
                Code = "INVALID_TEMPLATE_ID",
                Error = "templateId 不能为空。",
            });
        }

        string cleanId = templateId.Trim();
        GameDataRepository? repo = null;
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            var session = FindSessionForAccount(_sessions, accountId);
            if (session != null)
            {
                var handle = SessionRegistry.Get(session.Sid);
                repo = handle?.Engine?.ActiveRepository;
            }
        }
        repo ??= fallbackRepo;
        if (repo == null)
        {
            return (503, new AdvisorCardEnchantmentsResponse
            {
                Ok = false,
                TemplateId = cleanId,
                Code = "DATA_NOT_READY",
                Error = "卡牌数据仓库尚未就绪。",
            });
        }

        var tpl = repo.GetCard(cleanId);
        if (tpl == null)
        {
            return (404, new AdvisorCardEnchantmentsResponse
            {
                Ok = false,
                TemplateId = cleanId,
                Code = "CARD_NOT_FOUND",
                Error = "未找到对应卡牌模板。",
            });
        }

        string cardName = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
        string resolvedTierName = !string.IsNullOrWhiteSpace(tierRaw)
            ? tierRaw.Trim()
            : (!string.IsNullOrWhiteSpace(tpl.StartingTier) ? tpl.StartingTier! : "Bronze");
        CardTier coreTier = TierHelper.ParseTier(resolvedTierName);

        var items = new List<AdvisorCardEnchantmentItemDto>(12);
        if (tpl.Enchantments != null && tpl.Enchantments.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string enchKey)
            {
                if (string.IsNullOrWhiteSpace(enchKey) || !seen.Add(enchKey)) return;
                string summary = TooltipFormatter.FormatEnchantmentSummary(tpl, enchKey, coreTier, repo.Localization);
                if (string.IsNullOrWhiteSpace(summary)) return;
                items.Add(new AdvisorCardEnchantmentItemDto
                {
                    Type = enchKey,
                    NameZh = EnchantmentNames.GetChineseName(enchKey),
                    Summary = summary.Trim(),
                });
            }

            // 先按官方标准附魔顺序输出，再补齐自定义 Mod 扩展附魔
            for (int i = 0; i < EnchantmentNames.All.Length; i++)
            {
                string std = EnchantmentNames.All[i];
                if (tpl.Enchantments.ContainsKey(std))
                    TryAdd(std);
            }
            foreach (string key in tpl.Enchantments.Keys)
            {
                TryAdd(key);
            }
        }

        return (200, new AdvisorCardEnchantmentsResponse
        {
            Ok = true,
            TemplateId = tpl.Id ?? cleanId,
            CardName = cardName,
            Tier = coreTier.ToString(),
            Enchantments = items,
        });
    }

    private const int MaxEncounterPreviewChoices = 24;
    private static readonly Regex EncounterPlaceholderRegex = new(@"\{([^}]+)\}", RegexOptions.Compiled);
    private static readonly Regex EncounterRichTextTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);

    /// <summary>
    /// 纯只读查询指定非战斗奇遇/祭坛遭遇（含内置与第三方 Mod 奇遇）的中文预览摘要、选择规则与静态候选项；
    /// 自动排除 CombatEncounter / PvpEncounter，绝不消耗 RNG 或改写任何对局状态。
    /// </summary>
    public (int StatusCode, AdvisorEncounterPreviewResponse Response) GetEncounterPreview(
        string? accountId,
        string? templateId,
        GameDataRepository? fallbackRepo)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            return (400, new AdvisorEncounterPreviewResponse
            {
                Ok = false,
                Supported = false,
                Code = "INVALID_TEMPLATE_ID",
                Error = "templateId 不能为空。",
            });
        }

        string cleanId = templateId.Trim();
        GameDataRepository? repo = null;
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            var session = FindSessionForAccount(_sessions, accountId);
            if (session != null)
            {
                var handle = SessionRegistry.Get(session.Sid);
                repo = handle?.Engine?.ActiveRepository;
            }
        }
        repo ??= fallbackRepo;
        if (repo == null)
        {
            return (503, new AdvisorEncounterPreviewResponse
            {
                Ok = false,
                Supported = false,
                TemplateId = cleanId,
                Code = "DATA_NOT_READY",
                Error = "卡牌数据仓库尚未就绪。",
            });
        }

        var tpl = ResolveEncounterTemplateReadOnly(repo, cleanId);
        if (tpl == null)
        {
            return (404, new AdvisorEncounterPreviewResponse
            {
                Ok = false,
                Supported = false,
                TemplateId = cleanId,
                Code = "CARD_NOT_FOUND",
                Error = "未找到对应遭遇模板。",
            });
        }

        if (!IsPreviewSupportedEncounterType(tpl.Type))
        {
            return (200, new AdvisorEncounterPreviewResponse
            {
                Ok = true,
                Supported = false,
                TemplateId = tpl.Id ?? cleanId,
            });
        }

        string title = ResolveEncounterDisplayTitle(tpl, repo);
        string description = ResolveEncounterDisplayDescription(tpl, repo);
        var rules = ExtractEncounterPreviewRules(tpl);
        var (choices, totalChoices, hasDynamicPool) = ExtractEncounterPreviewChoices(tpl, repo);

        return (200, new AdvisorEncounterPreviewResponse
        {
            Ok = true,
            Supported = true,
            TemplateId = tpl.Id ?? cleanId,
            Title = title,
            Description = description,
            Rules = rules,
            Choices = choices,
            TotalChoices = totalChoices,
            HasDynamicPool = hasDynamicPool,
        });
    }

    private static CoreCardTemplate? ResolveEncounterTemplateReadOnly(GameDataRepository repo, string cleanId)
    {
        var direct = repo.GetCard(cleanId);
        if (direct != null) return direct;

        if (Guid.TryParse(cleanId, out var wireGuid) && wireGuid != Guid.Empty)
        {
            foreach (var candidate in repo.CardsById.Values)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Id)) continue;
                if (Guid.TryParse(candidate.Id, out _)) continue;
                if (StandaloneCardIdentity.ResolveWireGuid(candidate.Id) == wireGuid)
                    return candidate;
            }
        }

        return null;
    }

    private static bool IsPreviewSupportedEncounterType(string? cardType)
    {
        if (string.IsNullOrWhiteSpace(cardType)) return false;
        if (string.Equals(cardType, "CombatEncounter", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cardType, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return string.Equals(cardType, "EventEncounter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cardType, "PedestalEncounter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cardType, "EncounterStep", StringComparison.OrdinalIgnoreCase)
            || cardType.Contains("Encounter", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveEncounterDisplayTitle(CoreCardTemplate tpl, GameDataRepository repo)
    {
        string? raw = repo.Localization?.GetLocalizedText(tpl.Localization?.Title)
            ?? tpl.Localization?.Title?.Text;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string cleaned = CleanEncounterPreviewDisplayText(RenderEncounterPreviewText(raw, tpl));
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned;
        }
        return CleanEncounterPreviewDisplayText(GhostBoardValidator.ResolveCardNameZh(tpl, repo));
    }

    private static string ResolveEncounterDisplayDescription(CoreCardTemplate tpl, GameDataRepository repo)
    {
        var parts = new List<string>();
        string? rawDesc = repo.Localization?.GetLocalizedText(tpl.Localization?.Description)
            ?? tpl.Localization?.Description?.Text;
        if (!string.IsNullOrWhiteSpace(rawDesc))
        {
            string rendered = CleanEncounterPreviewDisplayText(RenderEncounterPreviewText(rawDesc, tpl));
            if (!string.IsNullOrWhiteSpace(rendered))
                parts.Add(rendered);
        }

        if (parts.Count == 0 && tpl.Localization?.Tooltips is { Count: > 0 } tooltips)
        {
            var seenLines = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tip in tooltips)
            {
                string? rawTip = repo.Localization?.GetLocalizedText(tip.Content) ?? tip.Content?.Text;
                if (string.IsNullOrWhiteSpace(rawTip)) continue;
                string rendered = CleanEncounterPreviewDisplayText(RenderEncounterPreviewText(rawTip, tpl));
                if (!string.IsNullOrWhiteSpace(rendered) && seenLines.Add(rendered))
                    parts.Add(rendered);
            }
        }

        return string.Join("；", parts);
    }

    private static List<string> ExtractEncounterPreviewRules(CoreCardTemplate tpl)
    {
        var rules = new List<string>(5);
        var selCtx = tpl.SelectionContext;
        if (selCtx == null)
            return rules;

        double? limitVal = TryExtractStaticFixedValue(selCtx.SpawnContext?.Limit);
        if (limitVal is >= 1)
            rules.Add($"至多 {(int)Math.Round(limitVal.Value)} 项");

        var r = selCtx.Rules;
        if (r != null)
        {
            rules.Add(r.CanSelectMultiple ? "可多选" : "单选");
            if (r.SelectionIsFree)
                rules.Add("免费选择");
            if (r.CanExit)
                rules.Add("可离开");
            if (r.RerollRules != null)
            {
                int? allowedRerolls = r.RerollRules.GetEffectiveAllowedRerolls();
                if (!allowedRerolls.HasValue || allowedRerolls.Value > 0)
                {
                    int startingCost = r.RerollRules.GetEffectiveStartingCost();
                    rules.Add($"首次刷新 {startingCost} 金");
                }
            }
        }

        return rules;
    }

    private static (List<AdvisorEncounterPreviewChoiceDto> Choices, int TotalChoices, bool HasDynamicPool)
        ExtractEncounterPreviewChoices(CoreCardTemplate tpl, GameDataRepository repo)
    {
        var choices = new List<AdvisorEncounterPreviewChoiceDto>();
        int totalChoices = 0;
        bool hasDynamicPool = false;

        RuleNode? spawnContext = tpl.SelectionContext?.SpawnContext;
        if (spawnContext == null && tpl.Abilities != null)
        {
            foreach (var ab in tpl.Abilities.Values)
            {
                if (ab?.Action != null &&
                    string.Equals(ab.Action.Type, "TActionGameDealCards", StringComparison.OrdinalIgnoreCase) &&
                    ab.Action.SpawnContext != null)
                {
                    spawnContext = ab.Action.SpawnContext;
                    break;
                }
            }
        }

        if (spawnContext == null)
            return (choices, totalChoices, hasDynamicPool);

        var seenRefIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDisplayPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void InspectFilters(IReadOnlyList<RuleNode>? filters)
        {
            if (filters == null || filters.Count == 0) return;
            foreach (var filter in filters)
            {
                if (filter == null || string.IsNullOrWhiteSpace(filter.Type)) continue;
                if (string.Equals(filter.Type, "TSpawnFilterIdList", StringComparison.OrdinalIgnoreCase))
                {
                    if (filter.Ids == null || filter.Ids.Count == 0) continue;
                    foreach (string rawRefId in filter.Ids)
                    {
                        if (string.IsNullOrWhiteSpace(rawRefId)) continue;
                        string refId = rawRefId.Trim();
                        if (!seenRefIds.Add(refId)) continue;

                        var refTpl = ResolveEncounterTemplateReadOnly(repo, refId);
                        if (refTpl == null) continue;
                        if (refTpl.Type is not ("EncounterStep" or "EventEncounter" or "PedestalEncounter" or "Item" or "Skill"))
                            continue;

                        string refTitle = ResolveEncounterDisplayTitle(refTpl, repo);
                        string refDesc = ResolveEncounterDisplayDescription(refTpl, repo);
                        if (string.IsNullOrWhiteSpace(refTitle) && string.IsNullOrWhiteSpace(refDesc))
                            continue;

                        string dedupKey = $"{refTitle}\u001F{refDesc}";
                        if (!seenDisplayPairs.Add(dedupKey))
                            continue;

                        totalChoices++;
                        if (choices.Count < MaxEncounterPreviewChoices)
                        {
                            choices.Add(new AdvisorEncounterPreviewChoiceDto
                            {
                                Title = refTitle,
                                Description = refDesc,
                            });
                        }
                    }
                }
                else
                {
                    hasDynamicPool = true;
                }
            }
        }

        InspectFilters(spawnContext.Filters);
        if (spawnContext.Groups != null)
        {
            foreach (var group in spawnContext.Groups)
            {
                if (group == null) continue;
                InspectFilters(group.Filters);
            }
        }

        return (choices, totalChoices, hasDynamicPool);
    }

    public static string RenderEncounterPreviewText(string raw, CoreCardTemplate tpl)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        bool isZh = ContainsCjkChar(raw);

        string replaced = EncounterPlaceholderRegex.Replace(raw, match =>
        {
            string token = match.Groups[1].Value.Trim();
            var tail = raw.AsSpan(match.Index + match.Length).TrimStart();
            bool hasUnitSuffix = tail.StartsWith("秒") || tail.StartsWith("second", StringComparison.OrdinalIgnoreCase);

            if (TryResolveStaticPlaceholder(token, tpl, hasUnitSuffix, isZh, out string resolved))
                return resolved;

            // 动态或无法静态确定的占位符做友好降级，完整保留整句说明，绝不输出 [?] 或丢弃整句
            return isZh ? "按当前属性" : "scaled";
        });

        return replaced.Replace("[?]", string.Empty, StringComparison.Ordinal);
    }

    private static bool TryResolveStaticPlaceholder(
        string token,
        CoreCardTemplate tpl,
        bool hasUnitSuffix,
        bool isZh,
        out string rendered)
    {
        rendered = string.Empty;
        var parts = token.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            if (TryReadStaticTemplateAttribute(tpl, token, out double directVal))
            {
                rendered = FormatStaticPreviewNumber(directVal, token, actionType: null, hasUnitSuffix, isZh);
                return true;
            }
            return false;
        }

        string kind = parts[0];
        string id = parts[1];
        string? subKind = parts.Length >= 3 ? parts[2] : null;

        if (kind.Equals("ability", StringComparison.OrdinalIgnoreCase))
        {
            var ab = FindAbilityById(tpl, id);
            if (ab?.Action != null &&
                TryResolveStaticActionValue(ab.Action, subKind, tpl, hasUnitSuffix, isZh, out rendered))
            {
                return true;
            }
            return false;
        }

        if (kind.Equals("aura", StringComparison.OrdinalIgnoreCase))
        {
            var au = FindAuraById(tpl, id);
            if (au?.Action != null &&
                TryResolveStaticActionValue(au.Action, subKind, tpl, hasUnitSuffix, isZh, out rendered))
            {
                return true;
            }
            return false;
        }

        if (kind.Equals("item", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("attr", StringComparison.OrdinalIgnoreCase))
        {
            if (TryReadStaticTemplateAttribute(tpl, id, out double attrVal))
            {
                rendered = FormatStaticPreviewNumber(attrVal, id, actionType: null, hasUnitSuffix, isZh);
                return true;
            }
            return false;
        }

        return false;
    }

    private static AbilityDefinition? FindAbilityById(CoreCardTemplate tpl, string id)
    {
        if (tpl.Abilities == null || tpl.Abilities.Count == 0) return null;
        if (tpl.Abilities.TryGetValue(id, out var direct)) return direct;
        foreach (var ab in tpl.Abilities.Values)
        {
            if (string.Equals(ab.Id, id, StringComparison.OrdinalIgnoreCase))
                return ab;
        }
        return null;
    }

    private static AuraDefinition? FindAuraById(CoreCardTemplate tpl, string id)
    {
        if (tpl.Auras == null || tpl.Auras.Count == 0) return null;
        if (tpl.Auras.TryGetValue(id, out var direct)) return direct;
        foreach (var au in tpl.Auras.Values)
        {
            if (string.Equals(au.Id, id, StringComparison.OrdinalIgnoreCase))
                return au;
        }
        return null;
    }

    private static bool TryResolveStaticActionValue(
        RuleNode action,
        string? subKind,
        CoreCardTemplate tpl,
        bool hasUnitSuffix,
        bool isZh,
        out string rendered)
    {
        rendered = string.Empty;

        if (string.Equals(subKind, "targets", StringComparison.OrdinalIgnoreCase))
        {
            double? targetFixed = TryExtractStaticFixedValue(action.TargetCount);
            if (targetFixed.HasValue)
            {
                rendered = Math.Max(1, Math.Round(targetFixed.Value)).ToString("0", CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }

        if (string.Equals(subKind, "mod", StringComparison.OrdinalIgnoreCase))
        {
            var baseNode = action.ReferenceValue ?? action.GetValueNode(GameDatabaseLoader.JsonOptions);
            double? modFixed = TryExtractStaticFixedValue(baseNode?.Modifier?.Value ?? action.Modifier?.Value);
            if (modFixed.HasValue)
            {
                rendered = Math.Round(modFixed.Value, 1).ToString("0.#", CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }

        double? staticVal = TryExtractStaticFixedValue(action.ReferenceValue)
            ?? TryExtractStaticFixedValue(action.GetValueNode(GameDatabaseLoader.JsonOptions))
            ?? action.GetFixedNumericValue()
            ?? TryExtractStaticFixedValue(action.SpawnContext?.Limit)
            ?? TryExtractStaticFixedValue(action.Limit)
            ?? TryExtractStaticFixedValue(action.Duration);

        if (staticVal.HasValue)
        {
            rendered = FormatStaticPreviewNumber(staticVal.Value, action.AttributeType, action.Type, hasUnitSuffix, isZh);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(action.AttributeType) &&
            TryReadStaticTemplateAttribute(tpl, action.AttributeType, out double attrVal))
        {
            rendered = FormatStaticPreviewNumber(attrVal, action.AttributeType, action.Type, hasUnitSuffix, isZh);
            return true;
        }

        return false;
    }

    private static double? TryExtractStaticFixedValue(RuleNode? node)
    {
        if (node == null) return null;
        if (!string.IsNullOrEmpty(node.Type) &&
            !string.Equals(node.Type, "TFixedValue", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        double? raw = node.GetFixedNumericValue();
        if (!raw.HasValue) return null;

        double val = raw.Value;
        if (node.Modifier != null)
        {
            double? mod = TryExtractStaticFixedValue(node.Modifier.Value);
            if (!mod.HasValue) return null;
            val = node.Modifier.ModifyMode switch
            {
                "Add" => val + mod.Value,
                "Subtract" => val - mod.Value,
                "Multiply" => val * mod.Value,
                "Divide" when Math.Abs(mod.Value) > 1e-9 => val / mod.Value,
                _ => val,
            };
        }
        return double.IsFinite(val) ? val : null;
    }

    private static bool TryReadStaticTemplateAttribute(CoreCardTemplate tpl, string attrName, out double value)
    {
        value = 0;
        if (tpl.Tiers == null || tpl.Tiers.Count == 0 || string.IsNullOrWhiteSpace(attrName))
            return false;

        string tierKey = !string.IsNullOrWhiteSpace(tpl.StartingTier) ? tpl.StartingTier! : "Bronze";
        if (tpl.Tiers.TryGetValue(tierKey, out var tierData) &&
            tierData.Attributes != null &&
            tierData.Attributes.TryGetValue(attrName, out value))
        {
            return true;
        }

        foreach (var td in tpl.Tiers.Values)
        {
            if (td?.Attributes != null && td.Attributes.TryGetValue(attrName, out value))
                return true;
        }

        return false;
    }

    private static string FormatStaticPreviewNumber(
        double val,
        string? attrName,
        string? actionType,
        bool hasUnitSuffix,
        bool isZh)
    {
        bool isDuration = actionType is "TActionCardHaste" or "TActionCardSlow" or "TActionCardFreeze" or "TActionCardCharge"
            || IsPreviewDurationMsAttribute(attrName);
        if (isDuration && Math.Abs(val) >= 100)
        {
            double sec = val / 1000.0;
            string secStr = sec.ToString("0.##", CultureInfo.InvariantCulture);
            if (hasUnitSuffix) return secStr;
            return isZh ? $"{secStr}秒" : $"{secStr}s";
        }
        return Math.Round(val, 1).ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static bool IsPreviewDurationMsAttribute(string? attrName)
    {
        if (string.IsNullOrEmpty(attrName)) return false;
        return attrName.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Haste", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("HasteAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("SlowAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FreezeAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("ChargeAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.EndsWith("Duration", StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanEncounterPreviewDisplayText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string noTags = EncounterRichTextTagRegex.Replace(raw, string.Empty);
        string normalized = noTags.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(normalized.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
        }
        return sb.ToString();
    }

    private static bool ContainsCjkChar(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch >= '\u4E00' && ch <= '\u9FFF') return true;
        }
        return false;
    }

    /// <summary>
    /// 会话驱逐或结束时清理该账号的冻结野怪记忆与在途取消令牌。
    /// </summary>
    public void ClearForAccount(string? accountId)
    {
        string norm = NormalizeAccountKey(accountId);
        if (string.IsNullOrEmpty(norm)) return;

        if (_inFlightByAccount.TryRemove(norm, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        _monsterMemoryByAccount.TryRemove(norm, out _);
        _lastBoardByAccount.TryRemove(norm, out _);
        NotifyAccountUpdated(norm);
    }

    /// <summary>
    /// 清理过期 LRU 缓存与孤儿账号野怪记忆（供定时维护任务调用）。
    /// </summary>
    public int PruneExpiredCaches()
    {
        int removed = _boardCache.PruneExpired()
                    + _monsterBatchCache.PruneExpired()
                    + _previewCache.PruneExpired();

        DateTime cutoff = DateTime.UtcNow - TimeSpan.FromHours(2);
        foreach (var kv in _monsterMemoryByAccount)
        {
            if (kv.Value.UpdatedAtUtc < cutoff && _monsterMemoryByAccount.TryRemove(kv))
                removed++;
        }
        return removed;
    }

    /// <summary>
    /// O(1) 无锁状态版本探测（供 SSE 伴生推送与低频安全兜底巡检使用）：
    /// 仅读取不可变引用与原子 StateVersion / MonsterMemory.Version，绝不抢占 session.Gate、绝不深拷贝盘面或计算 SHA-256。
    /// </summary>
    public Task<string> PeekQuickStateVersionAsync(string accountId, int? targetDummyHealthOverride, CancellationToken ct)
        => Task.FromResult(PeekQuickStateVersionFast(accountId, targetDummyHealthOverride));

    /// <summary>
    /// 同步 O(1) 无锁状态版本探测（零锁、零盘面深拷贝、零野怪列表复制、零 SHA-256）。
    /// </summary>
    public string PeekQuickStateVersionFast(string accountId, int? targetDummyHealthOverride = null)
    {
        string normAcc = NormalizeAccountKey(accountId);
        var session = FindSessionForAccount(_sessions, normAcc);
        if (session == null)
            return "no_run";

        var handle = SessionRegistry.Get(session.Sid);
        var run = handle?.Run;
        if (run == null || run.PublicSummary.IsTerminal)
            return "no_run";

        long stateVer = run.StateVersion;
        long monsterRev = _monsterMemoryByAccount.TryGetValue(normAcc, out var mem) ? mem.Version : 0;
        int dummyOverride = targetDummyHealthOverride is > 0 ? targetDummyHealthOverride.Value : 0;
        return $"{run.RunId}|s{stateVer}|m{monsterRev}|d{dummyOverride}";
    }

    /// <summary>
    /// 获取当前活跃局完整军师状态（盘面 0–60s 曲线、单卡 Tooltip 触发链、PvE 野怪胜率/冻结回顾、背包摘要与候选列表）。
    /// </summary>
    public async Task<AdvisorStateDto> GetStateAsync(
        string accountId,
        int? targetDummyHealthOverride = null,
        CancellationToken ct = default)
    {
        string normAcc = NormalizeAccountKey(accountId);
        var snap = await CaptureRunSnapshotAsync(normAcc, targetDummyHealthOverride, includeStashDigest: true, ct);
        if (snap == null)
        {
            return new AdvisorStateDto
            {
                HasActiveRun = false,
                Fingerprint = "no_run",
                StashDigest = new StashDigestDto(),
            };
        }

        // 1. 解析并计算（或命中缓存）盘面木桩分析
        var boardResult = await GetOrComputeBoardAnalysisAsync(normAcc, snap, ct);

        // 2. 解析并计算（或命中缓存/战后冻结）PvE 野怪胜率（严禁模拟 PvP 幽灵池！）
        var monsterDtos = await ResolveMonsterDtosAsync(normAcc, snap, ct);

        long monsterRev = _monsterMemoryByAccount.TryGetValue(normAcc, out var mem) ? mem.Version : 0;
        string finalFingerprint = monsterRev > 0
            ? $"{snap.StateFingerprint}_m{monsterRev}"
            : snap.StateFingerprint;

        return new AdvisorStateDto
        {
            HasActiveRun = true,
            RunId = snap.RunId,
            Fingerprint = finalFingerprint,
            Day = snap.Day,
            Hour = snap.Hour,
            RunState = snap.RunStateName,
            Hero = snap.Hero,
            PlayerHealth = snap.PlayerHealthMax,
            TargetDummyHealth = snap.TargetDummyHealth,
            Board = BuildBoardDto(boardResult, snap.Repo, DefaultPreviewHorizonSec * 1000),
            Monsters = monsterDtos,
            StashDigest = snap.StashDigest,
            Candidates = snap.Candidates,
        };
    }

    /// <summary>
    /// 对指定 PvE 野怪追加模拟采样（50 → 100 → 200 → 500，上限 500 场），基于 SeedOffset 无损合并。
    /// </summary>
    public async Task<(int StatusCode, AdvisorMonsterMoreResponse Response)> ExpandMonsterSamplesAsync(
        string accountId,
        AdvisorMonsterMoreRequest? request,
        CancellationToken ct = default)
    {
        string normAcc = NormalizeAccountKey(accountId);
        if (request == null || string.IsNullOrWhiteSpace(request.EncounterInstanceId))
        {
            return (400, new AdvisorMonsterMoreResponse
            {
                Ok = false,
                Code = "BAD_REQUEST",
                Error = "必须提供 encounterInstanceId。",
            });
        }

        string encInstId = request.EncounterInstanceId.Trim();
        var snap = await CaptureRunSnapshotAsync(normAcc, targetDummyHealthOverride: null, includeStashDigest: false, ct);
        if (snap == null)
        {
            return (404, new AdvisorMonsterMoreResponse
            {
                Ok = false,
                Code = "NO_ACTIVE_RUN",
                Error = "当前没有进行中的对局。",
            });
        }

        // 确保账号野怪记忆已就绪（若客户端直接点追加，先确保有初始 50 场基准）
        if (!_monsterMemoryByAccount.TryGetValue(normAcc, out var mem) ||
            !string.Equals(mem.RunId, snap.RunId, StringComparison.OrdinalIgnoreCase) ||
            mem.Day != snap.Day)
        {
            await ResolveMonsterDtosAsync(normAcc, snap, ct);
            _monsterMemoryByAccount.TryGetValue(normAcc, out mem);
        }

        if (mem == null)
        {
            return (404, new AdvisorMonsterMoreResponse
            {
                Ok = false,
                Code = "MONSTER_NOT_FOUND",
                Error = "当前没有可追加模拟的 PvE 野怪（PvP 对手不提供赛前胜率预测）。",
            });
        }

        CachedMonsterEntry? targetEntry = null;
        bool isFrozen;
        lock (mem.Sync)
        {
            targetEntry = FindMonsterEntryLocked(mem, encInstId);
            isFrozen = mem.IsFrozen;
        }

        if (targetEntry == null)
        {
            return (404, new AdvisorMonsterMoreResponse
            {
                Ok = false,
                Code = "MONSTER_NOT_FOUND",
                Error = $"未找到野怪遭遇：{encInstId}",
            });
        }

        int currentSamples = targetEntry.Result.SampleCount;
        int requestedTarget = request.TargetSamples is > 0
            ? Math.Clamp(request.TargetSamples.Value, DefaultMonsterSamples, MaxMonsterSamples)
            : ResolveNextSampleTier(currentSamples);

        if (requestedTarget <= currentSamples)
        {
            return (200, new AdvisorMonsterMoreResponse
            {
                Ok = true,
                Monster = ToMonsterDto(targetEntry, isFrozen, snap.Repo),
            });
        }

        int deltaSamples = requestedTarget - currentSamples;
        var simBoard = targetEntry.SnapshotBoard ?? snap.PlayerBoard;
        PlayerState? monsterState = targetEntry.SnapshotOpponentBoard?.CloneForCombat();
        var encTpl = snap.Repo.GetCard(targetEntry.TemplateId);
        bool isMirrorBoss = PlayerStateFactory.IsDayStartPlayerMirrorEncounter(encTpl);
        if (monsterState == null)
        {
            if (isMirrorBoss)
            {
                monsterState = PlayerStateFactory.BuildDayStartMirrorBossPlayer(
                    encTpl!, snap.DayStartMirrorSnapshotClone, simBoard, snap.Repo);
            }
            else
            {
                var coreMonster = snap.Repo.MonstersById.TryGetValue(targetEntry.MonsterId, out var mt) ? mt : null;
                if (coreMonster == null)
                {
                    return (404, new AdvisorMonsterMoreResponse
                    {
                        Ok = false,
                        Code = "MONSTER_TEMPLATE_MISSING",
                        Error = "未在当前词库中找到该野怪模板。",
                    });
                }
                monsterState = BuildCleanMonsterPlayerState(snap.Repo, coreMonster);
            }
        }
        int totalSkills = CountBoardSkills(simBoard) + CountBoardSkills(monsterState);
        // Bug-13：超深长局（120+/160+ 双边技能）单次追加采样软封顶并按时间预算分块合并，防点 + 拖垮服务端
        if (totalSkills >= 160)
            deltaSamples = Math.Min(deltaSamples, 4);
        else if (totalSkills >= 120)
            deltaSamples = Math.Min(deltaSamples, 8);

        var oppModifiers = isMirrorBoss
            ? BuildMirrorBossModifiersForSnapshot(snap, monsterState)
            : null;
        var input = MonsterChoiceInput.FromPlayerState(
            targetEntry.MonsterId,
            targetEntry.Name,
            monsterState,
            modifiersOverride: oppModifiers);

        MonsterMatchupResult merged;
        try
        {
            merged = await RunWithAccountSlotAsync(normAcc, linkedCt => Task.Run(() =>
            {
                var addedRes = AnalyzeSingleMonsterWithTimeBudget(
                    snap,
                    simBoard,
                    input,
                    deltaSamples,
                    seedOffset: currentSamples,
                    skillCount: totalSkills,
                    effectiveModifiers: oppModifiers ?? snap.PveModifiers,
                    linkedCt);
                return addedRes != null
                    ? CombatAnalyticsEngine.MergeMonsterSamples(targetEntry.Result, addedRes)
                    : targetEntry.Result;
            }, linkedCt), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            merged = targetEntry.Result;
        }

        AdvisorMonsterDto updatedDto;
        lock (mem.Sync)
        {
            var liveEntry = FindMonsterEntryLocked(mem, encInstId);
            if (liveEntry != null)
            {
                if (merged.SampleCount > liveEntry.Result.SampleCount)
                {
                    liveEntry.Result = merged;
                    mem.Version = Interlocked.Increment(ref _monsterVersionSeq);
                    mem.UpdatedAtUtc = DateTime.UtcNow;
                }
                updatedDto = ToMonsterDto(liveEntry, mem.IsFrozen, snap.Repo);
            }
            else
            {
                updatedDto = ToMonsterDto(new CachedMonsterEntry
                {
                    EncounterInstanceId = targetEntry.EncounterInstanceId,
                    TemplateId = targetEntry.TemplateId,
                    MonsterId = targetEntry.MonsterId,
                    Name = targetEntry.Name,
                    Result = merged,
                    SnapshotBoard = targetEntry.SnapshotBoard,
                }, isFrozen, snap.Repo);
            }
        }

        NotifyAccountUpdated(normAcc);
        return (200, new AdvisorMonsterMoreResponse
        {
            Ok = true,
            Monster = updatedDto,
        });
    }

    /// <summary>
    /// 悬停/点选候选预览模拟（商店买卡、技能新增/升级、同模板融合升阶、固定附魔、升阶祭坛、事件选项），
    /// 返回第 4 紫红预览曲线与带符号差值（伤害差/防御差/斩杀时间差/中文摘要）。
    /// </summary>
    public async Task<(int StatusCode, AdvisorPreviewResponse Response)> AnalyzePreviewAsync(
        string accountId,
        AdvisorPreviewRequest? request,
        CancellationToken ct = default)
    {
        string normAcc = NormalizeAccountKey(accountId);
        if (request == null || string.IsNullOrWhiteSpace(request.CandidateInstanceId))
        {
            return (400, BuildPreviewError("BAD_REQUEST", "必须提供 candidateInstanceId。"));
        }

        string candId = request.CandidateInstanceId.Trim();
        string? targetInstId = string.IsNullOrWhiteSpace(request.TargetInstanceId) ? null : request.TargetInstanceId.Trim();
        int? targetSocket = request.TargetSocket is >= 0 and < BoardGrid.Capacity ? request.TargetSocket : null;
        int horizonSec = request.HorizonSec is > 0
            ? Math.Clamp(request.HorizonSec.Value, 1, 60)
            : DefaultPreviewHorizonSec;

        var snap = await CaptureRunSnapshotAsync(normAcc, targetDummyHealthOverride: null, includeStashDigest: false, ct);
        if (snap == null)
            return (404, BuildPreviewError("NO_ACTIVE_RUN", "当前没有进行中的对局。"));

        // 先定位候选对象（支持 SelectionSet 实例 ID、活跃 Pedestal ID、背包物品或模板 ID 回退，耗时 < 0.01ms）
        var resolved = ResolveCandidateForPreview(snap, candId, request.CandidateType);
        if (resolved == null)
        {
            // Bug #4 容错：若客户端误发当前桌面顶层遭遇卡（EventEncounter / 随机 PedestalEncounter / CombatEncounter / PvpEncounter），
            // 以轻量 200 优雅降级返回，杜绝 404 错误环轰炸；真正不存在的 ID 仍保留 404 CANDIDATE_NOT_FOUND 契约。
            if (snap.NonPreviewableSelectionCards.TryGetValue(candId, out var nonPrev))
            {
                string nonPrevType = nonPrev.CardType is ECardType.CombatEncounter or ECardType.PvpEncounter
                    ? "Encounter"
                    : "EventOption";
                string nonPrevNote = nonPrev.CardType is ECardType.CombatEncounter or ECardType.PvpEncounter
                    ? "战斗遭遇不参与单卡替换预览"
                    : "该事件/祭坛入口暂不支持直接战力预览";
                _boardCache.TryGet(snap.BoardFingerprint, out var cachedBaseline);
                return (200, BuildNoOpPreviewResponse(
                    candId,
                    nonPrev.Name,
                    nonPrevType,
                    snap.BoardFingerprint,
                    horizonSec,
                    cachedBaseline,
                    summary: nonPrevNote,
                    actionKind: "NoCombatEffect",
                    actionNote: nonPrevNote));
            }

            return (404, BuildPreviewError("CANDIDATE_NOT_FOUND", $"未在当前选项中找到候选目标：{candId}"));
        }

        bool isResolvedStashItem = string.Equals(resolved.CandidateType, "StashItem", StringComparison.OrdinalIgnoreCase);
        string cardFpSuffix = isResolvedStashItem && resolved.CoreCardClone != null
            ? "|cfp=" + ComputeSingleCardFingerprint(resolved.CoreCardClone)
            : string.Empty;
        string cacheKey = $"{snap.BoardFingerprint}|cand={candId}|type={request.CandidateType ?? "auto"}|tgt={targetInstId ?? ""}|sock={targetSocket?.ToString(CultureInfo.InvariantCulture) ?? ""}|h={horizonSec}{cardFpSuffix}";
        if (_previewCache.TryGet(cacheKey, out var cachedPreview) && cachedPreview != null)
            return (200, cachedPreview);

        // 先确保有基准盘面分析（优先直接命中缓存零模拟）
        var baseline = await GetOrComputeBoardAnalysisAsync(normAcc, snap, ct);

        AdvisorPreviewResponse response;
        try
        {
            response = await RunWithAccountSlotAsync(normAcc, linkedCt => Task.Run(() =>
            {
            // 背包物品强制走 StashItem（绝不误走 UpgradeFuse，且先从克隆盘面 Stash 移除以防光环双算）
            string effectiveType;
            if (isResolvedStashItem)
            {
                effectiveType = "StashItem";
            }
            else
            {
                bool hasExplicitType = !string.IsNullOrWhiteSpace(request.CandidateType)
                                    && !string.Equals(request.CandidateType.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
                effectiveType = NormalizeRequestedCandidateType(hasExplicitType ? request.CandidateType : resolved.CandidateType);
            }

            // 商店物品与背包物品 100% 同源复用两阶段有界智能替换引擎
            bool useItemPlacementEngine =
                string.Equals(effectiveType, "StashItem", StringComparison.OrdinalIgnoreCase)
                || string.Equals(effectiveType, "ShopItem", StringComparison.OrdinalIgnoreCase)
                || (resolved.CardType == ECardType.Item
                    && !string.Equals(effectiveType, "UpgradeFuse", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effectiveType, "Enchantment", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effectiveType, "UpgradePedestal", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effectiveType, "Skill", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effectiveType, "EventOption", StringComparison.OrdinalIgnoreCase));

            if (useItemPlacementEngine)
            {
                string canonicalItemType = isResolvedStashItem ? "StashItem" : "ShopItem";
                return EvaluateItemPlacementOrReplacementPreview(
                    snap,
                    baseline,
                    resolved,
                    candId,
                    canonicalItemType,
                    targetInstId,
                    targetSocket,
                    horizonSec,
                    linkedCt);
            }

            var candidateBoard = snap.PlayerBoard.CloneForCombat();
            string actionNote = ApplyCandidateMutation(
                candidateBoard,
                baseline,
                snap,
                resolved,
                request.CandidateType,
                targetInstId,
                targetSocket,
                out bool mutated,
                out effectiveType);

            if (!mutated)
            {
                string noOpNote = string.IsNullOrWhiteSpace(actionNote)
                    ? "该候选对当前上阵盘面无直接战斗数值变化"
                    : actionNote;
                return BuildNoOpPreviewResponse(
                    candId,
                    resolved.Name,
                    effectiveType,
                    snap.BoardFingerprint,
                    horizonSec,
                    baseline,
                    summary: noOpNote,
                    actionKind: "NoCombatEffect",
                    actionNote: noOpNote);
            }

            // 若 UpgradeFuse 找不到目标并回退为 ShopItem，且未走上面替换引擎，此处仍由 ApplyCandidateMutation 完整处理
            // 刷新局外光环与弹药，使附魔/新卡/升级/事件带来的跨卡光环立即生效（局外只读预览传 allowCyclicStep: false 防重复步进）
            try
            {
                AuraEngine.RecalculateAuras(
                    candidateBoard,
                    null,
                    RuleScope.OutOfCombat,
                    snap.Day,
                    snap.Hour,
                    snap.Repo,
                    selectionCards: null,
                    allowCyclicStep: false);
            }
            catch { }

            var previewOpts = BuildBoardAnalysisOptions(snap, ResolveAdaptiveParallelism(CountBoardSkills(candidateBoard)), CountBoardSkills(candidateBoard));
            var preview = CombatAnalyticsEngine.AnalyzeCandidatePreview(
                snap.Repo,
                baseline,
                candidateBoard,
                previewOpts,
                linkedCt);

            int horizonMs = horizonSec * 1000;
            var (deltaDmg, deltaDef, baseDmg, _, baseDef, _) = preview.GetDeltaAtMs(horizonMs);
            string summary = FormatPreviewSummaryZh(actionNote, deltaDmg, baseDmg, deltaDef, baseDef, preview.KillTimeDeltaMs, horizonSec);

            return new AdvisorPreviewResponse
            {
                Ok = true,
                CandidateInstanceId = candId,
                CandidateName = resolved.Name,
                CandidateType = effectiveType,
                BaselineFingerprint = snap.BoardFingerprint,
                HorizonSec = horizonSec,
                PreviewTotalDamageCurve = preview.Candidate.TotalDamageCurve,
                PreviewTotalDefenseCurve = preview.Candidate.TotalDefenseCurve,
                DeltaDamage = deltaDmg,
                DeltaDefense = deltaDef,
                DeltaKillTimeMs = preview.KillTimeDeltaMs,
                BaselineKillTimeMs = preview.Baseline.KillTimeMs,
                PreviewKillTimeMs = preview.Candidate.KillTimeMs,
                Summary = summary,
                ActionKind = effectiveType,
                ActionNote = actionNote,
            };
        }, linkedCt), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            const string timeoutNote = "当前盘面技能较多，已自动降载以优先保障对局流畅";
            return (200, BuildNoOpPreviewResponse(
                candId,
                resolved.Name,
                resolved.CandidateType,
                snap.BoardFingerprint,
                horizonSec,
                baseline,
                summary: timeoutNote,
                actionKind: "DegradedTimeout",
                actionNote: timeoutNote));
        }

        _previewCache.Set(cacheKey, response);
        return (200, response);
    }

    // =========================================================================
    // 毫秒级只读状态快照采集（严守 session.Gate 锁纪律）
    // =========================================================================

    private sealed class AdvisorRunSnapshot
    {
        public required string RunId { get; init; }
        public required int Day { get; init; }
        public required int Hour { get; init; }
        public required ERunState RunState { get; init; }
        public required string RunStateName { get; init; }
        public required string Hero { get; init; }
        public required int PlayerHealthMax { get; init; }
        public required int TargetDummyHealth { get; init; }
        public required string? CurrentEncounterId { get; init; }
        public required string? ParentEncounterTemplateId { get; init; }
        public required CustomRunRuleSet CustomRules { get; init; }
        public required CombatModifiers PveModifiers { get; init; }
        public IReadOnlyList<string>? ActiveHextechIds { get; init; }
        public required GameDataRepository Repo { get; init; }
        public required ModRuntimeContext? ModRuntime { get; init; }
        public required string ModSetHash { get; init; }
        public required PlayerState PlayerBoard { get; init; }
        public required string BoardFingerprint { get; init; }
        public required string StateFingerprint { get; init; }
        public required StashDigestDto StashDigest { get; init; }
        public required List<AdvisorCandidateDto> Candidates { get; init; }
        public required List<SnapshotCandidateEntry> CandidateDetails { get; init; }
        public required Dictionary<string, SnapshotNonPreviewableEntry> NonPreviewableSelectionCards { get; init; }
        public required List<SnapshotMonsterChoice> ActiveMonsterChoices { get; init; }
        public required bool HasPvpEncounterInSelection { get; init; }
        public required SnapshotPedestalInfo? ActivePedestal { get; init; }
        public required CardInstance? ActiveEncounterCoreClone { get; init; }
        public PlayerState? DayStartMirrorSnapshotClone { get; init; }
    }

    private sealed record SnapshotNonPreviewableEntry(
        string InstanceId,
        string TemplateId,
        string Name,
        ECardType CardType);

    private sealed class SnapshotCandidateEntry
    {
        public required string InstanceId { get; init; }
        public required string TemplateId { get; init; }
        public required string Name { get; init; }
        public required ECardType CardType { get; init; }
        public required string CandidateType { get; init; }
        public required string Tier { get; init; }
        public required int Price { get; init; }
        public required string? Enchantment { get; init; }
        public required CardInstance? CoreCardClone { get; init; }
        public required CoreCardTemplate? CoreTemplate { get; init; }
    }

    private sealed class SnapshotMonsterChoice
    {
        public required string EncounterInstanceId { get; init; }
        public required string TemplateId { get; init; }
        public required string MonsterId { get; init; }
        public required string Name { get; init; }
        public bool IsDayStartPlayerMirror { get; init; }
        public CoreCardTemplate? EncounterTemplate { get; init; }
        public string? DynamicOpponentFingerprint { get; init; }
    }

    private sealed class SnapshotPedestalInfo
    {
        public required string EncounterTemplateId { get; init; }
        public required string Name { get; init; }
        public required string BehaviorType { get; init; }
        public required string? FixedEnchantment { get; init; }
    }

    private sealed class CachedMonsterEntry
    {
        public required string EncounterInstanceId { get; init; }
        public required string TemplateId { get; init; }
        public required string MonsterId { get; init; }
        public required string Name { get; init; }
        public required MonsterMatchupResult Result { get; set; }
        public PlayerState? SnapshotBoard { get; init; }
        public PlayerState? SnapshotOpponentBoard { get; init; }
    }

    private sealed class AccountMonsterMemory
    {
        private long _version = 1;
        public readonly object Sync = new();
        public required string RunId { get; set; }
        public required int Day { get; set; }
        public required string BoardFingerprint { get; set; }
        public required string SelectionKey { get; set; }
        public bool IsFrozen { get; set; }
        public string? EngagedEncounterTemplateId { get; set; }
        public List<CachedMonsterEntry> Entries { get; set; } = new();
        public long Version
        {
            get => Volatile.Read(ref _version);
            set => Volatile.Write(ref _version, value);
        }
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    private async Task<AdvisorRunSnapshot?> CaptureRunSnapshotAsync(
        string accountId,
        int? targetDummyHealthOverride,
        bool includeStashDigest,
        CancellationToken ct)
    {
        var session = FindSessionForAccount(_sessions, accountId);
        if (session == null)
            return null;

        using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        gateCts.CancelAfter(_gateAcquireTimeout);
        try
        {
            await session.Gate.WaitAsync(gateCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Bug-13：主对局 /commands 正在持锁执行高耗时战斗时，军师快速退让不堆积等锁
            return null;
        }

        AdvisorRunSnapshot? snapshotResult = null;
        try
        {
            var handle = SessionRegistry.Get(session.Sid);
            if (handle == null || handle.Run == null || handle.Engine == null)
                return null;
            if (Persistence.IsTerminalState(handle.Run.State))
                return null;

            var run = handle.Run;
            var repo = handle.Engine.ActiveRepository;
            var rules = (run.CustomRules ?? new CustomRunRuleSet()).CloneNormalized(extraMutators: null, preserveUnregisteredMutators: true);
            string[]? activeHexSnapshot = run.ActiveHextechIds.Count > 0 ? run.ActiveHextechIds.ToArray() : null;

            // 解析当前对局生效的 Mod 运行上下文（Mod 机制、拦截器与自定义词条）
            ModRuntimeContext? modRuntime = null;
            string modSetHash = string.Empty;
            if (_modHost != null && _cardPool != null && _monsterPoolStore != null && _runtimeSnapshots != null)
            {
                try
                {
                    var runModCtx = _modHost.ResolveRunModContext(
                        BazaarCore.Mods.RunContentSelection.FromRules(rules),
                        _cardPool,
                        _monsterPoolStore.SnapshotList(),
                        _runtimeSnapshots.Current.ArchetypeIndex);
                    modRuntime = runModCtx.RuntimeContext;
                    modSetHash = runModCtx.EffectiveModSetHash ?? string.Empty;
                }
                catch { }
            }

            // 1. 只读深拷贝玩家盘面（绝不修改 live RunState，也不复用 live CardInstance 引用）
            var playerBoard = ClonePlayerStateReadOnly(run, repo);
            int day = Math.Max(1, (int)run.Day);
            int hour = Math.Max(1, (int)run.Hour);
            int playerHpMax = Math.Max(1, playerBoard.HealthMax);
            int targetDummyHp = targetDummyHealthOverride is > 0
                ? Math.Clamp(targetDummyHealthOverride.Value, 100, 100_000)
                : ResolveDefaultTargetDummyHealth(day, playerHpMax);

            // 2. 构造权威 PvE/木桩战斗修正器（含预设档位、无尽爬塔、BossRush、突变词条与 Mod 模式钩子）
            bool isBossRush = rules.SpecialModeId == ESpecialModeId.BossRush;
            var pveModifiers = CombatModifiers.FromRulesAndDay(
                rules,
                day,
                isBossRush: isBossRush,
                isPve: true,
                bossRushWave: day,
                isSymmetricHumanPvp: false,
                endlessGhostSourceDay: null,
                customMutators: modRuntime?.EffectiveCustomMutatorsById,
                activeHextechIds: run.ActiveHextechIds);
            ApplyGameModeHookModifiersSafe(modRuntime, rules, pveModifiers, day);

            // 3. 识别当前活跃基座信息（用于 Pedestal 态附魔/升阶预览）
            SnapshotPedestalInfo? activePedestal = ResolvePedestalInfo(run.CurrentEncounterId, repo);
            CardInstance? activeEncClone = run.CurrentEncounterCoreCard?.CloneNonCombatState();

            // 4. 扫描 SelectionSet 候选与 PvE 野怪选项（严格过滤 PvP 遭遇，绝不计算幽灵胜率！）
            var ownedMap = BuildOwnedTierLookup(run);
            var candidates = new List<AdvisorCandidateDto>();
            var candidateDetails = new List<SnapshotCandidateEntry>();
            var nonPreviewableSelection = new Dictionary<string, SnapshotNonPreviewableEntry>(StringComparer.OrdinalIgnoreCase);
            var activeMonsters = new List<SnapshotMonsterChoice>();
            bool hasPvpInSelection = false;

            void TrackNonPreviewable(RunState.CardEntry entry, string tplId, string displayName)
            {
                var info = new SnapshotNonPreviewableEntry(entry.InstanceId, tplId, displayName, entry.Type);
                if (!string.IsNullOrWhiteSpace(entry.InstanceId))
                    nonPreviewableSelection[entry.InstanceId] = info;
                if (!string.IsNullOrWhiteSpace(tplId) && !nonPreviewableSelection.ContainsKey(tplId))
                    nonPreviewableSelection[tplId] = info;
            }

            if (run.SelectionSet != null && run.SelectionSet.Count > 0)
            {
                for (int i = 0; i < run.SelectionSet.Count; i++)
                {
                    string sid = run.SelectionSet[i];
                    if (string.IsNullOrWhiteSpace(sid) || !run.Cards.TryGetValue(sid, out var selEntry))
                        continue;

                    string selTplId = RunState.ResolveCoreTemplateId(selEntry);
                    var coreTpl = selEntry.CoreCard?.Template ?? repo.GetCard(selTplId);
                    string nameZh = ResolveCardNameZh(selEntry, coreTpl, repo);

                    // 严格拦截 PvP 遭遇
                    if (IsPvpEncounterEntry(selEntry, selTplId, coreTpl))
                    {
                        hasPvpInSelection = true;
                        TrackNonPreviewable(selEntry, selTplId, nameZh);
                        continue;
                    }

                    // 识别 PvE 野怪选项（优先识别 DayStartPlayerMirror 动态镜像 Boss，与 RunEngine 同源构造，不再误读 3600 血兜底怪）
                    if (selEntry.Type == ECardType.CombatEncounter &&
                        PlayerStateFactory.IsDayStartPlayerMirrorEncounter(coreTpl))
                    {
                        string monsterId = !string.IsNullOrWhiteSpace(coreTpl?.CombatantType?.MonsterTemplateId)
                            ? coreTpl!.CombatantType!.MonsterTemplateId!
                            : $"mirror:{selTplId}";
                        string monsterName = !string.IsNullOrWhiteSpace(nameZh)
                            ? nameZh
                            : (coreTpl?.Localization?.Title?.Text ?? "镜中之我");
                        activeMonsters.Add(new SnapshotMonsterChoice
                        {
                            EncounterInstanceId = selEntry.InstanceId,
                            TemplateId = selTplId,
                            MonsterId = monsterId,
                            Name = monsterName,
                            IsDayStartPlayerMirror = true,
                            EncounterTemplate = coreTpl,
                        });
                        TrackNonPreviewable(selEntry, selTplId, monsterName);
                        continue;
                    }

                    if (selEntry.Type == ECardType.CombatEncounter &&
                        TryResolvePlayableMonster(selTplId, coreTpl, repo, out string monsterIdStatic, out CoreMonsterTemplate? coreMonster))
                    {
                        string monsterName = !string.IsNullOrWhiteSpace(nameZh)
                            ? nameZh
                            : (coreMonster?.InternalName ?? monsterIdStatic);
                        activeMonsters.Add(new SnapshotMonsterChoice
                        {
                            EncounterInstanceId = selEntry.InstanceId,
                            TemplateId = selTplId,
                            MonsterId = monsterIdStatic,
                            Name = monsterName,
                        });
                        TrackNonPreviewable(selEntry, selTplId, monsterName);
                        continue;
                    }

                    // 识别可预览候选（商店物品/融合升阶/技能/定向附魔或升阶祭坛/奇遇选项）
                    if (TryBuildCandidateEntry(run, selEntry, selTplId, coreTpl, nameZh, ownedMap, out var detail, out var dto))
                    {
                        candidateDetails.Add(detail);
                        candidates.Add(dto);
                    }
                    else if (selEntry.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter)
                    {
                        TrackNonPreviewable(selEntry, selTplId, nameZh);
                    }
                }
            }

            // Pedestal 态下：将当前祭坛作为候选条目暴露（方便 PC 端与 Web 端对目标卡执行附魔/升阶预览）
            if (run.State == ERunState.Pedestal && activePedestal != null)
            {
                string pedInstId = "pedestal:" + activePedestal.EncounterTemplateId;
                string pedCandType = string.Equals(activePedestal.BehaviorType, "TPedestalBehaviorUpgrade", StringComparison.OrdinalIgnoreCase)
                    ? "UpgradePedestal"
                    : "Enchantment";
                string pedDisplayName = !string.IsNullOrEmpty(activePedestal.FixedEnchantment)
                    ? $"{activePedestal.Name} ({EnchantmentNames.GetChineseName(activePedestal.FixedEnchantment)})"
                    : activePedestal.Name;

                candidates.Add(new AdvisorCandidateDto
                {
                    InstanceId = pedInstId,
                    TemplateId = activePedestal.EncounterTemplateId,
                    Name = pedDisplayName,
                    CandidateType = pedCandType,
                    Tier = "Bronze",
                    Price = 0,
                    Enchantment = activePedestal.FixedEnchantment,
                });
                candidateDetails.Add(new SnapshotCandidateEntry
                {
                    InstanceId = pedInstId,
                    TemplateId = activePedestal.EncounterTemplateId,
                    Name = pedDisplayName,
                    CardType = ECardType.PedestalEncounter,
                    CandidateType = pedCandType,
                    Tier = "Bronze",
                    Price = 0,
                    Enchantment = activePedestal.FixedEnchantment,
                    CoreCardClone = activeEncClone,
                    CoreTemplate = repo.GetCard(activePedestal.EncounterTemplateId),
                });
            }

            // 5. 计算背包摘要（仅需在完整状态请求时生成，耗时 < 0.1ms）
            var stashDigest = includeStashDigest
                ? StashDigestBuilder.Build(run, repo)
                : new StashDigestDto();

            // 6. 计算双指纹：BoardFingerprint（仅战斗相关盘面）与 StateFingerprint（全量伴生状态）
            string boardFp = ComputeBoardFingerprint(
                run.RunId,
                day,
                hour,
                run.Hero.ToString(),
                playerHpMax,
                targetDummyHp,
                playerBoard,
                rules,
                modSetHash);
            string stateFp = ComputeStateFingerprint(
                boardFp,
                run,
                candidates,
                activeMonsters);

            // #6394 根治：仅消费当天的冻结镜像快照，防止跨天残留旧快照污染军师预览
            PlayerState? mirrorSnapClone = run.DayStartMirrorSnapshot != null && run.DayStartMirrorSnapshotDay == day
                ? PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(
                    run.DayStartMirrorSnapshot,
                    playerId: "mirror_boss",
                    displayName: "镜中之我",
                    hpMultiplier: 1.0,
                    cardIdPrefix: "adv_mir_")
                : null;

            snapshotResult = new AdvisorRunSnapshot
            {
                RunId = run.RunId,
                Day = day,
                Hour = hour,
                RunState = run.State,
                RunStateName = run.State.ToString(),
                Hero = run.Hero.ToString(),
                PlayerHealthMax = playerHpMax,
                TargetDummyHealth = targetDummyHp,
                CurrentEncounterId = run.CurrentEncounterId,
                ParentEncounterTemplateId = run.ParentEncounterTemplateId,
                CustomRules = rules,
                PveModifiers = pveModifiers,
                ActiveHextechIds = activeHexSnapshot,
                Repo = repo,
                ModRuntime = modRuntime,
                ModSetHash = modSetHash,
                PlayerBoard = playerBoard,
                BoardFingerprint = boardFp,
                StateFingerprint = stateFp,
                StashDigest = stashDigest,
                Candidates = candidates,
                CandidateDetails = candidateDetails,
                NonPreviewableSelectionCards = nonPreviewableSelection,
                ActiveMonsterChoices = activeMonsters,
                HasPvpEncounterInSelection = hasPvpInSelection,
                ActivePedestal = activePedestal,
                ActiveEncounterCoreClone = activeEncClone,
                DayStartMirrorSnapshotClone = mirrorSnapClone,
            };
        }
        finally
        {
            try { session.Gate.Release(); } catch (ObjectDisposedException) { }
        }

        // Bug-13 锁纪律优化：将可能携带 200+ 技能的镜像 Boss 预览构造与指纹计算移至 session.Gate 锁外执行，绝不阻塞 /commands
        if (snapshotResult != null && snapshotResult.ActiveMonsterChoices.Count > 0)
        {
            for (int i = 0; i < snapshotResult.ActiveMonsterChoices.Count; i++)
            {
                var choice = snapshotResult.ActiveMonsterChoices[i];
                if (choice.IsDayStartPlayerMirror && choice.EncounterTemplate != null)
                {
                    var previewOpp = PlayerStateFactory.BuildDayStartMirrorBossPlayer(
                        choice.EncounterTemplate,
                        snapshotResult.DayStartMirrorSnapshotClone,
                        snapshotResult.PlayerBoard,
                        snapshotResult.Repo);
                    snapshotResult.ActiveMonsterChoices[i] = new SnapshotMonsterChoice
                    {
                        EncounterInstanceId = choice.EncounterInstanceId,
                        TemplateId = choice.TemplateId,
                        MonsterId = choice.MonsterId,
                        Name = choice.Name,
                        IsDayStartPlayerMirror = true,
                        EncounterTemplate = choice.EncounterTemplate,
                        DynamicOpponentFingerprint = ComputeDynamicOpponentFingerprint(previewOpp),
                    };
                }
            }
        }

        return snapshotResult;
    }

    private static PlayerState ClonePlayerStateReadOnly(RunState run, GameDataRepository repo)
    {
        int hpMax = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth);
        int prestige = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, GameDefaults.StartingPrestige);
        int gold = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, GameDefaults.StartingGold);
        int level = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);

        var ps = PlayerStateFactory.CreateFromRun(
            run: run,
            playerId: "player",
            displayName: "Player",
            initialHealthMax: Math.Max(1, hpMax),
            initialPrestige: prestige,
            initialGold: gold,
            levelOverride: Math.Max(1, level),
            fatesUsedOverride: run.FatesUsed,
            copyExclusionSet: false,
            applyLayeredPlayerState: false);

        // 只读复制基础属性（绝不调用会回写 RunState 的 ApplyLayeredPlayerStateTo）
        foreach (var (k, v) in run.BasePlayerAttributes)
        {
            if (!string.IsNullOrWhiteSpace(k) && double.IsFinite(v))
                ps.Attributes[k] = v;
        }
        foreach (var (ak, v) in run.PlayerAttributes)
        {
            string key = ak.ToString();
            if (!ps.Attributes.ContainsKey(key))
                ps.Attributes[key] = v;
        }

        // 只读同步三层玩家修饰字典（PlayerLayerModifierBridge 仅写目标 ps，不触碰 run）
        PlayerLayerModifierBridge.ApplyHourLayer(ps, run.PlayerHourAdd, run.PlayerHourMult, run.PlayerHourAdditiveMult);
        PlayerLayerModifierBridge.ApplyDayLayer(ps, run.PlayerDayAdd, run.PlayerDayMult, run.PlayerDayAdditiveMult);
        PlayerLayerModifierBridge.ApplyAuraLayer(ps, run.PlayerAuraAdd, run.PlayerAuraMult, run.PlayerAuraAdditiveMult);

        int effHpMax = Math.Max(1, ps.HealthMax);
        int curHp = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, effHpMax);
        ps.CurrentHealth = Math.Clamp(curHp, 1, effHpMax);

        ps.Hand.UnlockedMask = run.UnlockedSlots;
        ps.Stash.UnlockedMask = 1023;

        if (run.ExclusionSetInitialized)
        {
            ps.InitializeExclusionSet(null);
            foreach (string exId in run.ExclusionSet)
                ps.ExclusionSet.Add(exId);
        }

        var ownedCards = new List<RunState.CardEntry>();
        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player)
                continue;
            if (entry.State != ECardState.Alive)
                continue;
            if (entry.CoreCard is { IsDestroyed: true })
                continue;
            ownedCards.Add(entry);
        }

        ownedCards.Sort(static (a, b) =>
        {
            int sa = a.Socket.HasValue ? (int)a.Socket.Value : 99;
            int sb = b.Socket.HasValue ? (int)b.Socket.Value : 99;
            int cmp = sa.CompareTo(sb);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.InstanceId, b.InstanceId);
        });

        for (int i = 0; i < ownedCards.Count; i++)
        {
            var entry = ownedCards[i];
            var clone = CloneEntryCoreCard(entry, repo);
            if (clone == null)
                continue;

            if (entry.Type == ECardType.Skill)
            {
                if (MonsterPool.IsBlockedDebugOrBlankArtSkill(clone.Template))
                    continue;
                ps.Skills.Add(clone);
            }
            else if (entry.Type == ECardType.SocketEffect)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : clone.StartSlot;
                clone.StartSlot = Math.Clamp(slot, 0, BoardGrid.Capacity - 1);
                ps.SocketEffects.Add(clone);
            }
            else if (entry.Section == EInventorySection.Stash)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : Math.Max(0, clone.StartSlot);
                if (!ps.Stash.TryPlaceOrShift(clone, slot))
                    ps.Stash.TryAddAuto(clone);
            }
            else if (entry.Type == ECardType.Item)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : (clone.StartSlot >= 0 ? clone.StartSlot : 3);
                if (!ps.Hand.TryPlaceOrShift(clone, slot))
                    ps.Hand.TryAddAuto(clone);
            }
        }

        return ps;
    }

    private static CardInstance? CloneEntryCoreCard(RunState.CardEntry entry, GameDataRepository repo)
    {
        if (entry.CoreCard != null)
            return entry.CoreCard.CloneNonCombatState(entry.InstanceId);

        string tplId = RunState.ResolveCoreTemplateId(entry);
        var tpl = repo.GetCard(tplId);
        if (tpl == null)
            return null;

        var ci = new CardInstance(
            tpl,
            ShopEngine.ToCoreTier(entry.Tier),
            entry.Enchantment?.ToString(),
            entry.InstanceId);
        if (entry.Socket.HasValue)
            ci.StartSlot = (int)entry.Socket.Value;
        return ci;
    }

    // =========================================================================
    // 盘面曲线分析（LRU 缓存 + 单账号在途取消 + 全局并发门控）
    // =========================================================================

    private async Task<BoardAnalysisResult> GetOrComputeBoardAnalysisAsync(
        string normAcc,
        AdvisorRunSnapshot snap,
        CancellationToken ct)
    {
        if (_boardCache.TryGet(snap.BoardFingerprint, out var cached) && cached != null)
        {
            _lastBoardByAccount[normAcc] = cached;
            return cached;
        }

        try
        {
            var computed = await RunWithAccountSlotAsync(normAcc, linkedCt => Task.Run(() =>
            {
                int skillCount = CountBoardSkills(snap.PlayerBoard);
                var opts = BuildBoardAnalysisOptions(snap, ResolveAdaptiveParallelism(skillCount), skillCount);
                return CombatAnalyticsEngine.AnalyzeBoard(snap.Repo, snap.PlayerBoard, opts, linkedCt);
            }, linkedCt), ct);

            _boardCache.Set(snap.BoardFingerprint, computed);
            _lastBoardByAccount[normAcc] = computed;
            return computed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Bug-13：软超时优雅降级（优先复用最近一次成功盘面曲线，否则返回安全零样本占位结果，绝不抛 500 导致军师彻底罢工）
            if (_lastBoardByAccount.TryGetValue(normAcc, out var previous) && previous != null)
                return previous;
            return BuildDegradedBoardResult(snap);
        }
    }

    private static BoardAnalysisResult BuildDegradedBoardResult(AdvisorRunSnapshot snap) => new()
    {
        PlayerId = snap.PlayerBoard.PlayerId,
        Hero = snap.Hero,
        PlayerInitialMaxHp = snap.PlayerHealthMax,
        TargetHealth = snap.TargetDummyHealth,
        SampleCount = 0,
        BaseSeed = ComputeBoardBaseSeed(snap.RunId, snap.Day),
        HorizonMs = ResolveAdaptiveHorizonMs(CountBoardSkills(snap.PlayerBoard)),
        SandstormEnabled = false,
        CombatType = "PVE",
        AppliedModifiers = snap.PveModifiers,
    };

    private static BoardAnalysisOptions BuildBoardAnalysisOptions(AdvisorRunSnapshot snap, int maxDop, int skillCount = 0, int? sampleCountOverride = null) => new()
    {
        TargetHealth = snap.TargetDummyHealth,
        SampleCount = sampleCountOverride is > 0 ? sampleCountOverride.Value : ResolveAdaptiveBoardSamples(skillCount),
        BaseSeed = ComputeBoardBaseSeed(snap.RunId, snap.Day),
        HorizonMs = ResolveAdaptiveHorizonMs(skillCount),
        SandstormEnabled = false,
        CombatType = "PVE",
        Modifiers = snap.PveModifiers,
        MaxDegreeOfParallelism = maxDop,
        MechanicDefinitionsOverride = snap.ModRuntime?.MechanicsById,
        PipelineInterceptorsOverride = snap.ModRuntime?.PipelineInterceptors,
    };

    // =========================================================================
    // 野怪三选一战前胜率 + 战后冻结回顾（严格排除 PvP 幽灵池）
    // =========================================================================

    private async Task<List<AdvisorMonsterDto>> ResolveMonsterDtosAsync(
        string normAcc,
        AdvisorRunSnapshot snap,
        CancellationToken ct)
    {
        // 严禁计算 PvP 幽灵池赛前胜率：进入 PvP 战斗或 Hour 6 PvP 选项时直接返回空列表
        if (snap.RunState == ERunState.PVPCombat || snap.HasPvpEncounterInSelection)
        {
            return new List<AdvisorMonsterDto>(0);
        }

        // 场景 A：当前桌面存在 PvE 野怪三选一（Choice 或特殊 PvE 选择态）
        if (snap.ActiveMonsterChoices.Count > 0)
        {
            string selectionKey = BuildMonsterSelectionKey(snap.ActiveMonsterChoices);

            // 若当前账号已有同局同天同盘面同选项的记忆（例如刚点击过 + 追加采样至 100/200/500），直接复用不退回 50 场
            if (_monsterMemoryByAccount.TryGetValue(normAcc, out var existingMem))
            {
                lock (existingMem.Sync)
                {
                    if (string.Equals(existingMem.RunId, snap.RunId, StringComparison.OrdinalIgnoreCase)
                        && existingMem.Day == snap.Day
                        && string.Equals(existingMem.BoardFingerprint, snap.BoardFingerprint, StringComparison.Ordinal)
                        && string.Equals(existingMem.SelectionKey, selectionKey, StringComparison.Ordinal)
                        && existingMem.Entries.Count == snap.ActiveMonsterChoices.Count)
                    {
                        existingMem.IsFrozen = false;
                        existingMem.UpdatedAtUtc = DateTime.UtcNow;
                        return existingMem.Entries.Select(e => ToMonsterDto(e, frozen: false, snap.Repo)).ToList();
                    }
                }
            }

            // 命中跨账号/重复查询 LRU 缓存，零模拟秒返
            string batchCacheKey = $"{snap.BoardFingerprint}|m={selectionKey}";
            List<MonsterMatchupResult> matchupResults;
            List<PlayerState?>? builtOpponents = null;
            if (_monsterBatchCache.TryGet(batchCacheKey, out var cachedBatch) &&
                cachedBatch != null &&
                cachedBatch.Count == snap.ActiveMonsterChoices.Count)
            {
                matchupResults = cachedBatch;
            }
            else
            {
                var inputs = new List<MonsterChoiceInput>(snap.ActiveMonsterChoices.Count);
                builtOpponents = new List<PlayerState?>(snap.ActiveMonsterChoices.Count);
                int maxOppSkills = 0;
                for (int i = 0; i < snap.ActiveMonsterChoices.Count; i++)
                {
                    var mc = snap.ActiveMonsterChoices[i];
                    var monsterState = BuildAdvisorMonsterPlayerState(snap, mc);
                    if (monsterState != null)
                    {
                        maxOppSkills = Math.Max(maxOppSkills, CountBoardSkills(monsterState));
                        var perMonsterMods = mc.IsDayStartPlayerMirror
                            ? BuildMirrorBossModifiersForSnapshot(snap, monsterState)
                            : null;
                        inputs.Add(MonsterChoiceInput.FromPlayerState(mc.MonsterId, mc.Name, monsterState, modifiersOverride: perMonsterMods));
                        builtOpponents.Add(mc.IsDayStartPlayerMirror ? monsterState.CloneForCombat() : null);
                    }
                }

                if (inputs.Count == 0)
                    return new List<AdvisorMonsterDto>(0);

                try
                {
                    matchupResults = await RunWithAccountSlotAsync(normAcc, linkedCt => Task.Run(() =>
                    {
                        // Bug-13：按双边总技能数门控采样量与并发度，并在超深长局按时间预算分块合并（保留已完成样本，永不整批丢弃崩溃）
                        int skillCount = CountBoardSkills(snap.PlayerBoard) + maxOppSkills;
                        return AnalyzeMonsterChoicesWithTimeBudget(snap, snap.PlayerBoard, inputs, skillCount, linkedCt);
                    }, linkedCt), ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new List<AdvisorMonsterDto>(0);
                }

                if (matchupResults.Count > 0)
                    _monsterBatchCache.Set(batchCacheKey, matchupResults);
            }

            var memEntries = new List<CachedMonsterEntry>(matchupResults.Count);
            var boardCloneForExpand = snap.PlayerBoard.CloneForCombat();
            for (int i = 0; i < matchupResults.Count && i < snap.ActiveMonsterChoices.Count; i++)
            {
                var mc = snap.ActiveMonsterChoices[i];
                PlayerState? cachedOppBoard = (builtOpponents != null && i < builtOpponents.Count)
                    ? builtOpponents[i]
                    : (mc.IsDayStartPlayerMirror ? BuildAdvisorMonsterPlayerState(snap, mc) : null);
                memEntries.Add(new CachedMonsterEntry
                {
                    EncounterInstanceId = mc.EncounterInstanceId,
                    TemplateId = mc.TemplateId,
                    MonsterId = mc.MonsterId,
                    Name = mc.Name,
                    Result = matchupResults[i],
                    SnapshotBoard = boardCloneForExpand,
                    SnapshotOpponentBoard = cachedOppBoard,
                });
            }

            long nextVersion = Interlocked.Increment(ref _monsterVersionSeq);
            _monsterMemoryByAccount[normAcc] = new AccountMonsterMemory
            {
                RunId = snap.RunId,
                Day = snap.Day,
                BoardFingerprint = snap.BoardFingerprint,
                SelectionKey = selectionKey,
                IsFrozen = false,
                EngagedEncounterTemplateId = null,
                Entries = memEntries,
                Version = nextVersion,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            return memEntries.Select(e => ToMonsterDto(e, frozen: false, snap.Repo)).ToList();
        }

        // 场景 B：当前进入 PvE 战斗（Combat）、战后掉落（Loot）或同日战后阶段 → 冻结回顾最近一次 PvE 野怪胜率
        if (_monsterMemoryByAccount.TryGetValue(normAcc, out var mem))
        {
            lock (mem.Sync)
            {
                bool sameRunAndDay = string.Equals(mem.RunId, snap.RunId, StringComparison.OrdinalIgnoreCase)
                                  && mem.Day == snap.Day;
                if (!sameRunAndDay)
                {
                    // 换天或换局：自动失效旧冻结记忆
                    _monsterMemoryByAccount.TryRemove(normAcc, out _);
                }
                else if (mem.Entries.Count > 0)
                {
                    // 若正处于 PvE Combat 态，锁定当前交战的这只野怪模板 ID
                    if (snap.RunState == ERunState.Combat && !string.IsNullOrWhiteSpace(snap.CurrentEncounterId))
                    {
                        mem.EngagedEncounterTemplateId = snap.CurrentEncounterId;
                    }

                    // 仅在 PvE 战斗/战后掉落/当日未到 Hour 6 PvP 时保留冻结回顾
                    if (snap.RunState is ERunState.Combat or ERunState.Loot || snap.Hour < 6)
                    {
                        mem.IsFrozen = true;
                        mem.UpdatedAtUtc = DateTime.UtcNow;

                        if (!string.IsNullOrWhiteSpace(mem.EngagedEncounterTemplateId))
                        {
                            var engaged = mem.Entries.FirstOrDefault(e =>
                                string.Equals(e.TemplateId, mem.EngagedEncounterTemplateId, StringComparison.OrdinalIgnoreCase));
                            if (engaged != null)
                                return new List<AdvisorMonsterDto> { ToMonsterDto(engaged, frozen: true, snap.Repo) };
                        }

                        return mem.Entries.Select(e => ToMonsterDto(e, frozen: true, snap.Repo)).ToList();
                    }
                }
            }
        }

        // 场景 C：奇遇直接触发 PvE 战斗且此前未经三选一缓存 → 实时补算当前 PvE 野怪并标记 frozen: true
        if (snap.RunState == ERunState.Combat &&
            !string.IsNullOrWhiteSpace(snap.CurrentEncounterId) &&
            !string.Equals(snap.CurrentEncounterId, ShopEngine.Hour6PvpCardId, StringComparison.OrdinalIgnoreCase))
        {
            var encTpl = snap.Repo.GetCard(snap.CurrentEncounterId);
            bool isMirrorBoss = PlayerStateFactory.IsDayStartPlayerMirrorEncounter(encTpl);
            string? resolvedMonsterId = null;
            PlayerState? monsterState = null;

            if (encTpl != null && isMirrorBoss)
            {
                resolvedMonsterId = !string.IsNullOrWhiteSpace(encTpl.CombatantType?.MonsterTemplateId)
                    ? encTpl.CombatantType!.MonsterTemplateId!
                    : $"mirror:{snap.CurrentEncounterId}";
                monsterState = PlayerStateFactory.BuildDayStartMirrorBossPlayer(
                    encTpl, snap.DayStartMirrorSnapshotClone, snap.PlayerBoard, snap.Repo);
            }
            else if (encTpl != null &&
                TryResolvePlayableMonster(snap.CurrentEncounterId, encTpl, snap.Repo, out string monsterId, out var coreMonster) &&
                coreMonster != null)
            {
                resolvedMonsterId = monsterId;
                monsterState = BuildCleanMonsterPlayerState(snap.Repo, coreMonster);
            }

            if (encTpl != null && !string.IsNullOrWhiteSpace(resolvedMonsterId) && monsterState != null)
            {
                string mName = GhostBoardValidator.ResolveCardNameZh(encTpl, snap.Repo);
                var combatMods = isMirrorBoss
                    ? BuildMirrorBossModifiersForSnapshot(snap, monsterState)
                    : null;
                var input = MonsterChoiceInput.FromPlayerState(resolvedMonsterId, mName, monsterState, modifiersOverride: combatMods);

                List<MonsterMatchupResult> choiceList;
                try
                {
                    choiceList = await RunWithAccountSlotAsync(normAcc, linkedCt => Task.Run(() =>
                    {
                        int skillCount = CountBoardSkills(snap.PlayerBoard) + CountBoardSkills(monsterState);
                        return AnalyzeMonsterChoicesWithTimeBudget(snap, snap.PlayerBoard, new[] { input }, skillCount, linkedCt);
                    }, linkedCt), ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    choiceList = new List<MonsterMatchupResult>(0);
                }

                if (choiceList.Count > 0)
                {
                    var entry = new CachedMonsterEntry
                    {
                        EncounterInstanceId = "combat:" + snap.CurrentEncounterId,
                        TemplateId = snap.CurrentEncounterId,
                        MonsterId = resolvedMonsterId,
                        Name = mName,
                        Result = choiceList[0],
                        SnapshotBoard = snap.PlayerBoard.CloneForCombat(),
                        SnapshotOpponentBoard = isMirrorBoss ? monsterState.CloneForCombat() : null,
                    };

                    _monsterMemoryByAccount[normAcc] = new AccountMonsterMemory
                    {
                        RunId = snap.RunId,
                        Day = snap.Day,
                        BoardFingerprint = snap.BoardFingerprint,
                        SelectionKey = snap.CurrentEncounterId,
                        IsFrozen = true,
                        EngagedEncounterTemplateId = snap.CurrentEncounterId,
                        Entries = new List<CachedMonsterEntry> { entry },
                        Version = Interlocked.Increment(ref _monsterVersionSeq),
                        UpdatedAtUtc = DateTime.UtcNow,
                    };

                    return new List<AdvisorMonsterDto> { ToMonsterDto(entry, frozen: true, snap.Repo) };
                }
            }
        }

        return new List<AdvisorMonsterDto>(0);
    }

    // =========================================================================
    // 候选预览盘面变更应用（商店卡 / 技能 / 融合升阶 / 固定附魔 / 升阶祭坛 / 事件选项）
    // =========================================================================

    private static SnapshotCandidateEntry? ResolveCandidateForPreview(
        AdvisorRunSnapshot snap,
        string candidateInstanceId,
        string? requestedType)
    {
        bool preferStash = !string.IsNullOrWhiteSpace(requestedType)
            && string.Equals(NormalizeRequestedCandidateType(requestedType), "StashItem", StringComparison.OrdinalIgnoreCase);

        if (preferStash)
        {
            var stashHit = TryResolveStashCandidate(snap, candidateInstanceId, allowTemplateFallback: true);
            if (stashHit != null)
                return stashHit;
        }

        for (int i = 0; i < snap.CandidateDetails.Count; i++)
        {
            if (string.Equals(snap.CandidateDetails[i].InstanceId, candidateInstanceId, StringComparison.OrdinalIgnoreCase))
                return snap.CandidateDetails[i];
        }

        // 兼容直接传 TemplateId 匹配当前货架或当前祭坛
        for (int i = 0; i < snap.CandidateDetails.Count; i++)
        {
            if (string.Equals(snap.CandidateDetails[i].TemplateId, candidateInstanceId, StringComparison.OrdinalIgnoreCase))
                return snap.CandidateDetails[i];
        }

        // Pedestal 态兜底：若客户端直接传了 "pedestal" / 附魔名称
        if (snap.ActivePedestal != null &&
            (candidateInstanceId.StartsWith("pedestal", StringComparison.OrdinalIgnoreCase)
             || string.Equals(requestedType, "Enchantment", StringComparison.OrdinalIgnoreCase)
             || string.Equals(requestedType, "UpgradePedestal", StringComparison.OrdinalIgnoreCase)))
        {
            return snap.CandidateDetails.FirstOrDefault(c => c.CardType == ECardType.PedestalEncounter);
        }

        // 未命中货架/祭坛时，回退查玩家背包物品（绝不将背包物品混入 AdvisorStateDto.Candidates）
        if (!preferStash)
        {
            bool allowTplFallback = string.IsNullOrWhiteSpace(requestedType)
                || string.Equals(requestedType.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
            var stashFallback = TryResolveStashCandidate(snap, candidateInstanceId, allowTemplateFallback: allowTplFallback);
            if (stashFallback != null)
                return stashFallback;
        }

        return null;
    }

    private static SnapshotCandidateEntry? TryResolveStashCandidate(
        AdvisorRunSnapshot snap,
        string candidateInstanceId,
        bool allowTemplateFallback)
    {
        var stashCards = snap.PlayerBoard.Stash.Cards;
        if (stashCards == null || stashCards.Count == 0)
            return null;

        for (int i = 0; i < stashCards.Count; i++)
        {
            var card = stashCards[i];
            if (card.IsDestroyed || !string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(card.InstanceId, candidateInstanceId, StringComparison.OrdinalIgnoreCase))
                return BuildStashCandidateEntry(card, snap.Repo);
        }

        if (allowTemplateFallback)
        {
            for (int i = 0; i < stashCards.Count; i++)
            {
                var card = stashCards[i];
                if (card.IsDestroyed || !string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(card.Template.Id, candidateInstanceId, StringComparison.OrdinalIgnoreCase))
                    return BuildStashCandidateEntry(card, snap.Repo);
            }
        }

        return null;
    }

    private static SnapshotCandidateEntry BuildStashCandidateEntry(CardInstance stashCard, GameDataRepository repo)
    {
        return new SnapshotCandidateEntry
        {
            InstanceId = stashCard.InstanceId,
            TemplateId = stashCard.Template.Id,
            Name = GhostBoardValidator.ResolveCardNameZh(stashCard.Template, repo),
            CardType = ECardType.Item,
            CandidateType = "StashItem",
            Tier = stashCard.Tier.ToString(),
            Price = 0,
            Enchantment = stashCard.Enchantment,
            CoreCardClone = stashCard.CloneNonCombatState(stashCard.InstanceId),
            CoreTemplate = stashCard.Template,
        };
    }

    private sealed class ItemPlacementPlan
    {
        public required string ActionKind { get; init; }
        public required string ActionNote { get; init; }
        public required List<string> ReplacedInstanceIds { get; init; }
        public required List<string> ReplacedNames { get; init; }
        public required PlayerState PreparedBoard { get; init; }
    }

    /// <summary>
    /// 商店物品与背包物品 100% 同源复用的两阶段有界智能替换引擎（严禁全排列暴力枚举）：
    /// - Phase 0：克隆盘面并先从 Stash 移除被试穿背包卡（防 Stash/HandAndStash 光环双算）+ 纯战利品/纯局外卡 0 模拟秒返 + 解锁格不足拦截；
    /// - Phase 1：有界生成最多 4 个去重候选方案（空位直上 + 同模板低阶替换 + 最弱/次弱单卡覆盖 + 最小格均组合/最弱相邻连续子段），尊重 Tiny 缩格与光环核心保护；
    /// - Phase 2：单方案直跑标准精度；多方案同种子快筛（2–4 samples）选唯一最优解，再对赢家跑 1 次标准精度输出精确紫红曲线。
    /// </summary>
    private AdvisorPreviewResponse EvaluateItemPlacementOrReplacementPreview(
        AdvisorRunSnapshot snap,
        BoardAnalysisResult baseline,
        SnapshotCandidateEntry resolved,
        string candId,
        string canonicalCandidateType,
        string? targetInstanceId,
        int? targetSocket,
        int horizonSec,
        CancellationToken linkedCt)
    {
        bool isStashItem = string.Equals(canonicalCandidateType, "StashItem", StringComparison.OrdinalIgnoreCase);
        var itemPrototype = resolved.CoreCardClone?.CloneNonCombatState("prev_" + resolved.InstanceId)
            ?? (resolved.CoreTemplate != null
                ? new CardInstance(resolved.CoreTemplate, TierHelper.ParseTier(resolved.Tier), resolved.Enchantment, "prev_" + resolved.InstanceId)
                : null);
        if (itemPrototype == null)
        {
            const string missingMsg = "物品模板不可用";
            return BuildNoOpPreviewResponse(
                candId, resolved.Name, canonicalCandidateType, snap.BoardFingerprint, horizonSec, baseline,
                summary: missingMsg, actionKind: "NoCombatEffect", actionNote: missingMsg);
        }

        // Phase 0a：克隆基准盘面；若为背包物品，必须先从克隆盘面 Stash 中移除该卡实例（杜绝 Stash/HandAndStash 光环双倍计算，真实扣除原背包被动）
        var baseBoard = snap.PlayerBoard.CloneForCombat();
        if (isStashItem)
        {
            var stashSelf = baseBoard.Stash.Cards.FirstOrDefault(c =>
                string.Equals(c.InstanceId, resolved.InstanceId, StringComparison.OrdinalIgnoreCase));
            if (stashSelf != null)
                baseBoard.Stash.Remove(stashSelf);
        }

        // Phase 0b：数据驱动识别纯战利品 / 卖出卡 / 纯局外背包生效卡 → 0 模拟秒返
        if (ClassifyNonCombatItem(itemPrototype, out string? noCombatReason))
        {
            string note = noCombatReason ?? "在背包即可生效，无直接战斗数值变化";
            return BuildNoOpPreviewResponse(
                candId, resolved.Name, canonicalCandidateType, snap.BoardFingerprint, horizonSec, baseline,
                summary: note, actionKind: "NoCombatEffect", actionNote: note);
        }

        // Phase 0c：校验已解锁场位总格数（SlotWidth 自动反映 Tiny 缩格与 SizeOverride）
        int cardWidth = Math.Max(1, itemPrototype.SlotWidth);
        int unlockedSlots = baseBoard.Hand.UnlockedCount;
        if (cardWidth > unlockedSlots)
        {
            string fitMsg = $"当前已解锁场位不足（仅解锁 {unlockedSlots} 格，需 {cardWidth} 格），无法上阵";
            return BuildNoOpPreviewResponse(
                candId, resolved.Name, canonicalCandidateType, snap.BoardFingerprint, horizonSec, baseline,
                summary: fitMsg, actionKind: "CannotFit", actionNote: fitMsg);
        }

        // 计算盘面各卡保留分（基线伤害/防御/DOT/因果出边 + 光环核心保护分 + 战斗被动保底分）
        var retentionScores = BuildHandRetentionScoreMap(baseBoard.Hand.Cards, baseline);

        // Phase 1：生成有界候选方案集合（严禁暴力排列组合）
        int skillCount = CountBoardSkills(baseBoard);
        int maxEvalPlans = skillCount >= 80 ? 1 : (skillCount >= 40 ? 2 : 4);
        var plans = BuildBoundedPlacementPlans(
            baseBoard,
            itemPrototype,
            resolved.Name,
            snap,
            retentionScores,
            targetInstanceId,
            targetSocket,
            maxEvalPlans);

        if (plans.Count == 0)
        {
            string fallbackMsg = $"当前已解锁场位不足，无法将「{resolved.Name}」放入当前盘面";
            return BuildNoOpPreviewResponse(
                candId, resolved.Name, canonicalCandidateType, snap.BoardFingerprint, horizonSec, baseline,
                summary: fallbackMsg, actionKind: "CannotFit", actionNote: fallbackMsg);
        }

        // Phase 2：单方案直算；多方案使用配对低样本快筛（2–4 samples）择优后再对赢家跑 1 次标准精度模拟
        int horizonMs = horizonSec * 1000;
        ItemPlacementPlan winner = plans[0];
        if (plans.Count > 1)
        {
            int stdSamples = ResolveAdaptiveBoardSamples(skillCount);
            int screenSamples = skillCount >= 40 ? Math.Min(2, stdSamples) : Math.Min(4, stdSamples);
            var screenOpts = BuildBoardAnalysisOptions(
                snap,
                ResolveAdaptiveParallelism(skillCount),
                skillCount,
                sampleCountOverride: screenSamples);

            var (baseDmgAtH, baseDefAtH) = baseline.SampleAtMs(horizonMs);
            double dmgScale = Math.Max(100.0, baseDmgAtH);
            double defScale = Math.Max(100.0, baseDefAtH);
            double bestScore = double.NegativeInfinity;

            for (int i = 0; i < plans.Count; i++)
            {
                linkedCt.ThrowIfCancellationRequested();
                var plan = plans[i];
                var screenRes = CombatAnalyticsEngine.AnalyzeBoard(snap.Repo, plan.PreparedBoard, screenOpts, linkedCt);
                var (pDmg, pDef) = screenRes.SampleAtMs(horizonMs);

                double dmgNorm = (pDmg - baseDmgAtH) / dmgScale;
                double defNorm = (pDef - baseDefAtH) / defScale;
                double killTimeBonus = 0.0;
                if (baseline.KillTimeMs.HasValue && screenRes.KillTimeMs.HasValue)
                    killTimeBonus = (baseline.KillTimeMs.Value - screenRes.KillTimeMs.Value) / 10000.0;
                else if (screenRes.KillTimeMs.HasValue && !baseline.KillTimeMs.HasValue)
                    killTimeBonus = 0.25;
                else if (!screenRes.KillTimeMs.HasValue && baseline.KillTimeMs.HasValue)
                    killTimeBonus = -0.25;

                // 综合战斗收益分（微小平手偏好：空位直上优先，其次替换张数更少）
                double tieBreak = string.Equals(plan.ActionKind, "PlaceInEmptySlot", StringComparison.Ordinal)
                    ? 0.001
                    : -0.0005 * plan.ReplacedInstanceIds.Count;
                double compositeScore = dmgNorm * 1.0 + defNorm * 0.75 + killTimeBonus + tieBreak;
                if (compositeScore > bestScore)
                {
                    bestScore = compositeScore;
                    winner = plan;
                }
            }
        }

        // 对唯一赢家跑 1 次标准精度 AnalyzeCandidatePreview 输出精确紫红曲线
        int winnerSkillCount = CountBoardSkills(winner.PreparedBoard);
        var previewOpts = BuildBoardAnalysisOptions(snap, ResolveAdaptiveParallelism(winnerSkillCount), winnerSkillCount);
        var preview = CombatAnalyticsEngine.AnalyzeCandidatePreview(
            snap.Repo,
            baseline,
            winner.PreparedBoard,
            previewOpts,
            linkedCt);

        var (deltaDmg, deltaDef, baseDmg, _, baseDef, _) = preview.GetDeltaAtMs(horizonMs);
        string summary = FormatPreviewSummaryZh(winner.ActionNote, deltaDmg, baseDmg, deltaDef, baseDef, preview.KillTimeDeltaMs, horizonSec);
        if (isStashItem && HasPreCombatGrowthTrigger(itemPrototype) && Math.Abs(deltaDmg) < 0.5 && Math.Abs(deltaDef) < 0.5)
        {
            summary += "（战前上阵可触发成长/战利品）";
        }

        return new AdvisorPreviewResponse
        {
            Ok = true,
            CandidateInstanceId = candId,
            CandidateName = resolved.Name,
            CandidateType = canonicalCandidateType,
            BaselineFingerprint = snap.BoardFingerprint,
            HorizonSec = horizonSec,
            PreviewTotalDamageCurve = preview.Candidate.TotalDamageCurve,
            PreviewTotalDefenseCurve = preview.Candidate.TotalDefenseCurve,
            DeltaDamage = deltaDmg,
            DeltaDefense = deltaDef,
            DeltaKillTimeMs = preview.KillTimeDeltaMs,
            BaselineKillTimeMs = preview.Baseline.KillTimeMs,
            PreviewKillTimeMs = preview.Candidate.KillTimeMs,
            Summary = summary,
            ActionKind = winner.ActionKind,
            ActionNote = winner.ActionNote,
            ReplacedCardNames = winner.ReplacedNames.Count > 0 ? winner.ReplacedNames : null,
            ReplacedInstanceIds = winner.ReplacedInstanceIds.Count > 0 ? winner.ReplacedInstanceIds : null,
        };
    }

    private static List<ItemPlacementPlan> BuildBoundedPlacementPlans(
        PlayerState baseBoard,
        CardInstance itemPrototype,
        string itemName,
        AdvisorRunSnapshot snap,
        Dictionary<string, double> retentionScores,
        string? targetInstanceId,
        int? targetSocket,
        int maxEvalPlans)
    {
        var plans = new List<ItemPlacementPlan>(Math.Max(1, maxEvalPlans));
        var seenVictimKeys = new HashSet<string>(StringComparer.Ordinal);
        int cardWidth = Math.Max(1, itemPrototype.SlotWidth);
        int freeSlots = baseBoard.Hand.CountFreeUnlockedSlots();
        int deficit = Math.Max(0, cardWidth - freeSlots);

        bool TryAddReplacementPlan(IReadOnlyList<CardInstance> victims, int? explicitSlot = null)
        {
            if (plans.Count >= maxEvalPlans)
                return false;

            var orderedVictims = victims
                .Where(v => v != null)
                .GroupBy(v => v.InstanceId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(v => v.StartSlot >= 0 ? v.StartSlot : 99)
                .ThenBy(v => v.InstanceId, StringComparer.Ordinal)
                .ToList();

            string dedupKey = orderedVictims.Count == 0
                ? $"__empty__@{explicitSlot?.ToString(CultureInfo.InvariantCulture) ?? "auto"}"
                : string.Join("|", orderedVictims.Select(v => v.InstanceId).OrderBy(id => id, StringComparer.OrdinalIgnoreCase));
            if (!seenVictimKeys.Add(dedupKey))
                return false;

            var planBoard = baseBoard.CloneForCombat();
            var replacedIds = new List<string>(orderedVictims.Count);
            var replacedNames = new List<string>(orderedVictims.Count);
            int? preferredSlot = explicitSlot;

            for (int i = 0; i < orderedVictims.Count; i++)
            {
                var victimRef = orderedVictims[i];
                var liveVictim = planBoard.Hand.Cards.FirstOrDefault(c =>
                    string.Equals(c.InstanceId, victimRef.InstanceId, StringComparison.OrdinalIgnoreCase));
                if (liveVictim == null)
                    continue;
                if (!preferredSlot.HasValue && liveVictim.StartSlot >= 0)
                    preferredSlot = liveVictim.StartSlot;
                planBoard.Hand.Remove(liveVictim);
                replacedIds.Add(liveVictim.InstanceId);
                replacedNames.Add(GhostBoardValidator.ResolveCardNameZh(liveVictim.Template, snap.Repo));
            }

            var clone = itemPrototype.CloneNonCombatState(itemPrototype.InstanceId);
            bool placed = preferredSlot.HasValue
                ? (planBoard.Hand.TryPlaceOrShift(clone, preferredSlot.Value)
                    || planBoard.Hand.TryPlaceAtFirstContiguousEmptySlot(clone)
                    || planBoard.Hand.TryAddAuto(clone))
                : (planBoard.Hand.TryPlaceAtFirstContiguousEmptySlot(clone)
                    || planBoard.Hand.TryAddAuto(clone));
            if (!placed)
                return false;

            RecalculateOutOfCombatAurasSafe(planBoard, snap);

            string actionKind = replacedIds.Count > 0 ? "ReplaceItems" : "PlaceInEmptySlot";
            string actionNote = replacedNames.Count > 0
                ? $"替换「{string.Join("+", replacedNames)}」上阵「{itemName}」"
                : (explicitSlot.HasValue
                    ? $"将「{itemName}」置于 {explicitSlot.Value + 1} 号位"
                    : $"空位直上「{itemName}」");

            plans.Add(new ItemPlacementPlan
            {
                ActionKind = actionKind,
                ActionNote = actionNote,
                ReplacedInstanceIds = replacedIds,
                ReplacedNames = replacedNames,
                PreparedBoard = planBoard,
            });
            return true;
        }

        // 显式指定目标卡（保留原有定点替换能力）
        if (!string.IsNullOrWhiteSpace(targetInstanceId))
        {
            var explicitVictim = baseBoard.Hand.Cards.FirstOrDefault(c =>
                string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase));
            if (explicitVictim != null)
            {
                var victims = new List<CardInstance> { explicitVictim };
                int gained = explicitVictim.SlotWidth;
                if (freeSlots + gained < cardWidth)
                {
                    AppendWeakestFillVictims(baseBoard.Hand.Cards, victims, cardWidth - freeSlots - gained, retentionScores);
                }
                if (TryAddReplacementPlan(victims, explicitVictim.StartSlot >= 0 ? explicitVictim.StartSlot : null))
                    return plans;
            }
        }

        // 显式指定目标槽位（保留原有定点放槽能力）
        if (targetSocket.HasValue)
        {
            if (freeSlots >= cardWidth && TryAddReplacementPlan(Array.Empty<CardInstance>(), targetSocket.Value))
                return plans;

            var victims = new List<CardInstance>();
            var atSlot = baseBoard.Hand.GetCardAtSlot(targetSocket.Value);
            int gained = 0;
            if (atSlot != null)
            {
                victims.Add(atSlot);
                gained += atSlot.SlotWidth;
            }
            if (freeSlots + gained < cardWidth)
                AppendWeakestFillVictims(baseBoard.Hand.Cards, victims, cardWidth - freeSlots - gained, retentionScores);
            if (TryAddReplacementPlan(victims, targetSocket.Value))
                return plans;
        }

        // 情况 A：存在足够空位 → 必生成「空位直上」方案；若场上已有同模板更低品阶卡，也一并纳入对比
        if (deficit == 0)
        {
            TryAddReplacementPlan(Array.Empty<CardInstance>());

            var lowerSameTpl = baseBoard.Hand.Cards
                .Where(c => string.Equals(c.Template.Id, itemPrototype.Template.Id, StringComparison.OrdinalIgnoreCase)
                            && c.Tier < itemPrototype.Tier)
                .OrderBy(c => c.Tier)
                .ThenBy(c => retentionScores.GetValueOrDefault(c.InstanceId, 0.0))
                .FirstOrDefault();
            if (lowerSameTpl != null && plans.Count < maxEvalPlans)
            {
                TryAddReplacementPlan(new[] { lowerSameTpl }, lowerSameTpl.StartSlot >= 0 ? lowerSameTpl.StartSlot : null);
            }
            return plans;
        }

        // 情况 B：空位不足 → 有界启发式生成最多 maxEvalPlans (≤4) 组高价值置换方案
        var handCards = baseBoard.Hand.Cards;
        if (handCards.Count == 0)
            return plans;

        // 方案 ①：优先替换同模板更低品阶卡（若宽度仍不够再按格均分补移最弱卡）
        var sameTplLower = handCards
            .Where(c => string.Equals(c.Template.Id, itemPrototype.Template.Id, StringComparison.OrdinalIgnoreCase)
                        && c.Tier < itemPrototype.Tier)
            .OrderBy(c => c.Tier)
            .ThenBy(c => retentionScores.GetValueOrDefault(c.InstanceId, 0.0))
            .FirstOrDefault();
        if (sameTplLower != null)
        {
            var vList = new List<CardInstance> { sameTplLower };
            int remainNeed = deficit - sameTplLower.SlotWidth;
            if (remainNeed > 0)
                AppendWeakestFillVictims(handCards, vList, remainNeed, retentionScores);
            if (vList.Sum(v => v.SlotWidth) >= deficit)
                TryAddReplacementPlan(vList);
        }

        // 方案 ② & ③：最弱单卡与次弱单卡覆盖缺口（单张即可覆盖 deficit，最小扰动且对冲静态估分误差）
        var singleCovering = handCards
            .Where(c => c.SlotWidth >= deficit)
            .OrderBy(c => retentionScores.GetValueOrDefault(c.InstanceId, 0.0))
            .ThenBy(c => Math.Abs(c.SlotWidth - deficit))
            .ThenBy(c => c.SlotWidth)
            .ThenBy(c => c.Tier)
            .ToList();
        for (int i = 0; i < singleCovering.Count && i < 2 && plans.Count < maxEvalPlans; i++)
        {
            TryAddReplacementPlan(new[] { singleCovering[i] });
        }

        // 方案 ④：按单位格保留分（scorePerSlot）升序凑齐最小合法组合（自动剪枝多余受害卡，兼容 1–2 件换中/大件）
        if (plans.Count < maxEvalPlans)
        {
            var greedyVictims = new List<CardInstance>();
            AppendWeakestFillVictims(handCards, greedyVictims, deficit, retentionScores);
            PruneRedundantVictims(greedyVictims, deficit, retentionScores);
            if (greedyVictims.Sum(v => v.SlotWidth) >= deficit)
                TryAddReplacementPlan(greedyVictims);
        }

        // 方案 ⑤（补齐至 maxEvalPlans）：最弱相邻连续子段（专为 2–3 张相邻小卡换 1 张中/大卡保留邻位光环服务）
        if (plans.Count < maxEvalPlans)
        {
            var bySlot = handCards
                .OrderBy(c => c.StartSlot >= 0 ? c.StartSlot : 99)
                .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
                .ToList();
            var adjacentWindows = new List<(List<CardInstance> Cards, double TotalScore)>();
            for (int start = 0; start < bySlot.Count; start++)
            {
                int wSum = 0;
                double sSum = 0.0;
                var win = new List<CardInstance>(3);
                for (int end = start; end < bySlot.Count && win.Count < 3; end++)
                {
                    var cur = bySlot[end];
                    win.Add(cur);
                    wSum += cur.SlotWidth;
                    sSum += retentionScores.GetValueOrDefault(cur.InstanceId, 0.0);
                    if (wSum >= deficit)
                    {
                        // 仅保留极小覆盖窗口（移除首尾任一卡即不满足 deficit）
                        if (win.Count == 1 || (wSum - win[0].SlotWidth < deficit && wSum - win[^1].SlotWidth < deficit))
                            adjacentWindows.Add((new List<CardInstance>(win), sSum));
                        break;
                    }
                }
            }

            adjacentWindows.Sort(static (a, b) =>
            {
                int cmp = a.TotalScore.CompareTo(b.TotalScore);
                return cmp != 0 ? cmp : a.Cards.Count.CompareTo(b.Cards.Count);
            });

            for (int i = 0; i < adjacentWindows.Count && plans.Count < maxEvalPlans; i++)
            {
                TryAddReplacementPlan(adjacentWindows[i].Cards);
            }
        }

        return plans;
    }

    private static void AppendWeakestFillVictims(
        IReadOnlyList<CardInstance> handCards,
        List<CardInstance> victims,
        int remainingDeficit,
        Dictionary<string, double> retentionScores)
    {
        if (remainingDeficit <= 0)
            return;

        var chosen = new HashSet<string>(victims.Select(v => v.InstanceId), StringComparer.OrdinalIgnoreCase);
        var candidates = handCards
            .Where(c => !chosen.Contains(c.InstanceId))
            .OrderBy(c => retentionScores.GetValueOrDefault(c.InstanceId, 0.0) / Math.Max(1, c.SlotWidth))
            .ThenBy(c => retentionScores.GetValueOrDefault(c.InstanceId, 0.0))
            .ThenBy(c => c.Tier)
            .ToList();

        int gained = 0;
        for (int i = 0; i < candidates.Count && gained < remainingDeficit; i++)
        {
            var c = candidates[i];
            victims.Add(c);
            gained += c.SlotWidth;
        }
    }

    private static void PruneRedundantVictims(
        List<CardInstance> victims,
        int deficit,
        Dictionary<string, double> retentionScores)
    {
        if (victims.Count <= 1)
            return;

        int totalW = victims.Sum(v => v.SlotWidth);
        // 优先保留高价值卡（从高分到低分尝试移出冗余受害者）
        var byScoreDesc = victims
            .OrderByDescending(v => retentionScores.GetValueOrDefault(v.InstanceId, 0.0))
            .ToList();
        for (int i = 0; i < byScoreDesc.Count; i++)
        {
            var v = byScoreDesc[i];
            if (victims.Count > 1 && totalW - v.SlotWidth >= deficit)
            {
                victims.Remove(v);
                totalW -= v.SlotWidth;
            }
        }
    }

    private static Dictionary<string, double> BuildHandRetentionScoreMap(
        IReadOnlyList<CardInstance> handCards,
        BoardAnalysisResult baseline)
    {
        var impactById = new Dictionary<string, double>(baseline.Cards.Count, StringComparer.Ordinal);
        for (int i = 0; i < baseline.Cards.Count; i++)
        {
            var c = baseline.Cards[i];
            impactById[c.InstanceId] = c.AvgDirectDamage
                + c.AvgDefenseTotal
                + (c.AvgBurnApplied + c.AvgPoisonApplied) * 8.0
                + c.OutgoingEdges.Count * 50.0;
        }

        var scores = new Dictionary<string, double>(handCards.Count, StringComparer.Ordinal);
        for (int i = 0; i < handCards.Count; i++)
        {
            var card = handCards[i];
            double baseImpact = impactById.GetValueOrDefault(card.InstanceId, 0.0);
            double auraBonus = ComputeAuraCoreProtectionScore(card);
            double passiveBonus = HasCombatPassiveAbility(card) ? 30.0 : 0.0;
            double tierBonus = (int)card.Tier * 5.0;
            scores[card.InstanceId] = baseImpact + auraBonus + passiveBonus + tierBonus;
        }
        return scores;
    }

    /// <summary>
    /// 光环核心保护分：防止 0 直接伤害的强力光环辅助卡（如为相邻/全场武器技能提速、加伤、加暴击或多重施法的光环核心）被误当最弱卡替换掉。
    /// </summary>
    private static double ComputeAuraCoreProtectionScore(CardInstance card)
    {
        if (card.ActiveAuras == null || card.ActiveAuras.Count == 0)
            return 0.0;

        double best = 0.0;
        for (int i = 0; i < card.ActiveAuras.Count; i++)
        {
            var aura = card.ActiveAuras[i];
            if (!IsCombatRelevantAura(aura))
                continue;

            string? targetType = aura.Action?.Target?.Type;
            bool isSelfOnly = string.Equals(targetType, "TTargetCardSelf", StringComparison.OrdinalIgnoreCase);
            double weight = isSelfOnly ? 80.0 : 200.0;
            if (weight > best)
                best = weight;
        }
        return best;
    }

    private static bool HasCombatPassiveAbility(CardInstance card)
    {
        if (card.ActiveAbilities == null || card.ActiveAbilities.Count == 0)
            return false;

        for (int i = 0; i < card.ActiveAbilities.Count; i++)
        {
            var ab = card.ActiveAbilities[i];
            if (ab == null || string.Equals(ab.ActiveIn, "StashOnly", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(ab.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ab.Trigger != null && IsCombatTriggerNode(ab.Trigger, includePreCombatFightHooks: false))
                return true;
        }
        return false;
    }

    private static readonly HashSet<string> PureOutOfCombatTriggers = new(StringComparer.Ordinal)
    {
        "TTriggerOnCardSold",
        "TTriggerOnCardPurchased",
        "TTriggerOnCardSelected",
        "TTriggerOnCardMoved",
        "TTriggerOnCardUpgraded",
        "TTriggerOnCardEnchanted",
        "TTriggerOnPlayerLeveledUp",
        "TTriggerOnEncounterSelected",
        "TTriggerOnEncounterEntered",
        "TTriggerOnEncounterExited",
        "TTriggerOnEncounterCardsDealt",
        "TTriggerOnDayStarted",
        "TTriggerOnHourStarted",
        "TTriggerOnRunStarted",
        "TTriggerOnRunCompleted",
    };

    private static readonly HashSet<string> PureEconomyAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SellPrice",
        "BuyPrice",
        "Income",
        "Gold",
        "Experience",
        "Level",
        "Prestige",
    };

    /// <summary>
    /// 数据驱动判定卡牌是否为「无直接战斗效果的纯战利品/卖出卡/纯局外卡」（兼容全原版与自定义 Mod）：
    /// 仅当卡牌同时满足「无主动战斗冷却」「无战斗/战前触发能力」「无战斗向光环」「无未完成战斗任务」时返回 true（0 模拟秒返）。
    /// </summary>
    private static bool ClassifyNonCombatItem(CardInstance card, out string? reasonZh)
    {
        reasonZh = null;

        // 1. 有主动冷却（CooldownMax > 0）→ 属于正常战斗主动卡
        if (card.EffectiveCooldownMs > 0)
            return false;

        // 2. 存在战斗向或战前（FightStarted/FightEnded）触发能力 → 允许进入模拟
        if (card.ActiveAbilities != null)
        {
            for (int i = 0; i < card.ActiveAbilities.Count; i++)
            {
                var ab = card.ActiveAbilities[i];
                if (ab == null || ab.Trigger == null)
                    continue;
                if (string.Equals(ab.ActiveIn, "StashOnly", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isFightHook = TriggerContainsType(ab.Trigger, "TTriggerOnFightStarted")
                                || TriggerContainsType(ab.Trigger, "TTriggerOnFightEnded");
                if (string.Equals(ab.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase) && !isFightHook)
                    continue;

                if (IsCombatTriggerNode(ab.Trigger, includePreCombatFightHooks: true))
                    return false;
            }
        }

        // 3. 存在战斗向光环 → 允许进入模拟
        if (card.ActiveAuras != null)
        {
            for (int i = 0; i < card.ActiveAuras.Count; i++)
            {
                if (IsCombatRelevantAura(card.ActiveAuras[i]))
                    return false;
            }
        }

        // 4. 存在未完成的战斗向 Quest（如需要战斗内触发推进的任务卡）→ 允许进入模拟
        if (card.Template.Quests is { Count: > 0 })
        {
            for (int qi = 0; qi < card.Template.Quests.Count; qi++)
            {
                var q = card.Template.Quests[qi];
                if (q?.Entries == null) continue;
                for (int ei = 0; ei < q.Entries.Count; ei++)
                {
                    var entry = q.Entries[ei];
                    if (entry?.Trigger == null) continue;
                    if (card.IsQuestCompleted(entry.AttributeType)) continue;
                    if (IsCombatTriggerNode(entry.Trigger, includePreCombatFightHooks: true))
                        return false;
                }
            }
        }

        bool isLootOrSell = card.HasTag("Loot") || HasAnyAbilityTriggerType(card, "TTriggerOnCardSold");
        reasonZh = isLootOrSell
            ? "战利品/消耗品：卖出触发效果，无需上阵"
            : "在背包即可生效，无直接战斗数值变化";
        return true;
    }

    private static bool IsCombatRelevantAura(AuraDefinition? aura)
    {
        if (aura == null)
            return false;
        if (string.Equals(aura.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(aura.ActiveIn, "StashOnly", StringComparison.OrdinalIgnoreCase))
            return false;

        string? actionType = aura.Action?.Type;
        if (string.Equals(actionType, "TAuraActionCardModifyAttribute", StringComparison.OrdinalIgnoreCase)
            || string.Equals(actionType, "TAuraActionPlayerModifyAttribute", StringComparison.OrdinalIgnoreCase))
        {
            string? attr = aura.Action?.AttributeType;
            if (!string.IsNullOrEmpty(attr) && PureEconomyAttributes.Contains(attr))
                return false;
        }

        return true;
    }

    private static bool IsCombatTriggerNode(RuleNode? trigger, bool includePreCombatFightHooks)
    {
        if (trigger == null)
            return false;

        string t = trigger.Type ?? string.Empty;
        if (string.IsNullOrEmpty(t))
            return false;

        if (string.Equals(t, "TTriggerOr", StringComparison.Ordinal) && trigger.Triggers != null)
        {
            for (int i = 0; i < trigger.Triggers.Count; i++)
            {
                if (IsCombatTriggerNode(trigger.Triggers[i], includePreCombatFightHooks))
                    return true;
            }
            return false;
        }

        if (PureOutOfCombatTriggers.Contains(t))
            return false;

        if (string.Equals(t, "TTriggerOnFightStarted", StringComparison.Ordinal)
            || string.Equals(t, "TTriggerOnFightEnded", StringComparison.Ordinal))
        {
            return includePreCombatFightHooks;
        }

        if (string.Equals(t, "TTriggerOnCardAttributeChanged", StringComparison.Ordinal)
            || string.Equals(t, "TTriggerOnPlayerAttributeChanged", StringComparison.Ordinal))
        {
            bool isPlayer = string.Equals(t, "TTriggerOnPlayerAttributeChanged", StringComparison.Ordinal);
            string? attr = trigger.ResolveAttributeChangedFilter(isPlayer);
            if (!string.IsNullOrEmpty(attr) && PureEconomyAttributes.Contains(attr))
                return false;
        }

        return true;
    }

    private static bool HasAnyAbilityTriggerType(CardInstance card, string triggerType)
    {
        if (card.ActiveAbilities == null)
            return false;
        for (int i = 0; i < card.ActiveAbilities.Count; i++)
        {
            if (TriggerContainsType(card.ActiveAbilities[i]?.Trigger, triggerType))
                return true;
        }
        return false;
    }

    private static bool HasPreCombatGrowthTrigger(CardInstance card)
        => HasAnyAbilityTriggerType(card, "TTriggerOnFightStarted")
        || HasAnyAbilityTriggerType(card, "TTriggerOnFightEnded");

    private static bool TriggerContainsType(RuleNode? trigger, string expectedType)
    {
        if (trigger == null)
            return false;
        if (string.Equals(trigger.Type, expectedType, StringComparison.Ordinal))
            return true;
        if (string.Equals(trigger.Type, "TTriggerOr", StringComparison.Ordinal) && trigger.Triggers != null)
        {
            for (int i = 0; i < trigger.Triggers.Count; i++)
            {
                if (TriggerContainsType(trigger.Triggers[i], expectedType))
                    return true;
            }
        }
        return false;
    }

    private static void RecalculateOutOfCombatAurasSafe(PlayerState board, AdvisorRunSnapshot snap)
    {
        try
        {
            AuraEngine.RecalculateAuras(
                board,
                null,
                RuleScope.OutOfCombat,
                snap.Day,
                snap.Hour,
                snap.Repo,
                selectionCards: null,
                allowCyclicStep: false);
        }
        catch { }
    }

    /// <summary>
    /// 单卡状态指纹（用于背包预览缓存键）：
    /// 完整编码 TemplateId / Tier / Enchantment / ExtraEnchantments / IsTiny / SizeOverride / SlotWidth /
    /// Permanent/Day/Hour 修饰层 / ExtraTags / CompletedQuests / QuestProgress，
    /// 确保背包卡被升阶、附魔、缩格或数值强化后缓存立即失效，杜绝脏命中。
    /// </summary>
    private static string ComputeSingleCardFingerprint(CardInstance card)
    {
        var sb = new StringBuilder(192);
        sb.Append(card.Template.Id).Append('|')
          .Append((int)card.Tier).Append('|')
          .Append(card.Enchantment ?? string.Empty).Append('|')
          .Append(card.IsTiny ? '1' : '0').Append('|')
          .Append(card.SizeOverride?.ToString() ?? string.Empty).Append('|')
          .Append(card.SlotWidth).Append('|')
          .Append(card.IsDirectionReversed ? '1' : '0').Append('|');

        if (card.ExtraEnchantments.Count > 0)
        {
            for (int i = 0; i < card.ExtraEnchantments.Count; i++)
                sb.Append(card.ExtraEnchantments[i]).Append(',');
        }
        sb.Append('|');

        AppendSortedDict(sb, card.PermanentAdd);
        sb.Append('|');
        AppendSortedDict(sb, card.PermanentMult);
        sb.Append('|');
        AppendSortedDict(sb, card.PermanentAdditiveMult);
        sb.Append('|');
        AppendSortedDict(sb, card.DayAdd);
        sb.Append('|');
        AppendSortedDict(sb, card.DayMult);
        sb.Append('|');
        AppendSortedDict(sb, card.HourAdd);
        sb.Append('|');
        AppendSortedDict(sb, card.HourMult);
        sb.Append('|');

        if (card.ExtraTags.Count > 0)
        {
            foreach (var t in card.ExtraTags.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                sb.Append('#').Append(t);
        }
        if (card.DayTags.Count > 0)
        {
            foreach (var t in card.DayTags.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                sb.Append('d').Append(t);
        }
        if (card.HourTags.Count > 0)
        {
            foreach (var t in card.HourTags.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                sb.Append('h').Append(t);
        }
        if (card.CompletedQuests.Count > 0)
        {
            foreach (var q in card.CompletedQuests.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                sb.Append('Q').Append(q);
        }
        if (card.QuestProgress.Count > 0)
        {
            foreach (var qkv in card.QuestProgress.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append('q').Append(qkv.Key).Append('=').Append(qkv.Value.ToString("0.#", CultureInfo.InvariantCulture));
        }

        return ComputeShortSha256(sb.ToString());
    }

    private static string ApplyCandidateMutation(
        PlayerState board,
        BoardAnalysisResult baseline,
        AdvisorRunSnapshot snap,
        SnapshotCandidateEntry cand,
        string? requestedType,
        string? targetInstanceId,
        int? targetSocket,
        out bool mutated,
        out string effectiveType)
    {
        mutated = false;
        bool hasExplicitType = !string.IsNullOrWhiteSpace(requestedType)
                            && !string.Equals(requestedType.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
        effectiveType = NormalizeRequestedCandidateType(hasExplicitType ? requestedType : cand.CandidateType);

        // 1. 融合升阶（同模板同阶升级）
        if (string.Equals(effectiveType, "UpgradeFuse", StringComparison.OrdinalIgnoreCase))
        {
            var match = FindFuseTarget(board, cand.TemplateId, cand.Tier, targetInstanceId);
            if (match != null && match.CanUpgrade())
            {
                string matchName = GhostBoardValidator.ResolveCardNameZh(match.Template, snap.Repo);
                var oldTier = match.Tier;
                match.TryUpgrade();

                // 若候选卡携带附魔且原卡有空附魔槽，同步继承附魔（支持多附魔共存）
                if (!string.IsNullOrEmpty(cand.Enchantment) &&
                    !match.HasEnchantment(cand.Enchantment) &&
                    (board.MaxEnchantmentSlots > 1 || match.NonTinyEnchantmentCount == 0))
                {
                    match.TryApplyEnchantmentUnified(cand.Enchantment, DurationTarget.Permanent, board.MaxEnchantmentSlots, preventOverride: false);
                }

                // 若该卡在背包，尝试放入手牌空位以便在木桩模拟中评估升阶后的实战增量
                if (board.Stash.Cards.Contains(match))
                {
                    board.Stash.Remove(match);
                    if (!board.Hand.TryPlaceAtFirstContiguousEmptySlot(match))
                        board.Hand.TryAddAuto(match);
                }

                mutated = true;
                return $"融合升阶「{matchName}」（{TierToZh(oldTier)}→{TierToZh(match.Tier)}）";
            }

            // 未找到可融合目标则回退按普通物品/技能购买模拟
            effectiveType = cand.CardType == ECardType.Skill ? "Skill" : "ShopItem";
        }

        // 2. 技能新增或同模板升级
        if (string.Equals(effectiveType, "Skill", StringComparison.OrdinalIgnoreCase) || cand.CardType == ECardType.Skill)
        {
            effectiveType = "Skill";
            var existingSkill = board.Skills.FirstOrDefault(s =>
                string.Equals(s.Template.Id, cand.TemplateId, StringComparison.OrdinalIgnoreCase));
            if (existingSkill != null)
            {
                if (existingSkill.CanUpgrade())
                {
                    var oldTier = existingSkill.Tier;
                    existingSkill.TryUpgrade();
                    mutated = true;
                    return $"升级技能「{cand.Name}」（{TierToZh(oldTier)}→{TierToZh(existingSkill.Tier)}）";
                }
                return $"技能「{cand.Name}」已达最高品阶";
            }

            var skillClone = cand.CoreCardClone?.CloneNonCombatState("prev_" + cand.InstanceId)
                          ?? (cand.CoreTemplate != null ? new CardInstance(cand.CoreTemplate, TierHelper.ParseTier(cand.Tier), null, "prev_" + cand.InstanceId) : null);
            if (skillClone == null)
                return "技能模板不可用";

            board.Skills.Add(skillClone);
            mutated = true;
            return $"获取技能「{cand.Name}」";
        }

        // 3. 固定附魔预览（优先应用于指定 targetInstanceId，否则自动选择首个可附魔主输出/主力卡）
        if (string.Equals(effectiveType, "Enchantment", StringComparison.OrdinalIgnoreCase))
        {
            string? enchName = cand.Enchantment
                            ?? cand.CoreTemplate?.Behavior?.Enchantment
                            ?? snap.ActivePedestal?.FixedEnchantment;
            if (string.IsNullOrWhiteSpace(enchName))
                return "随机附魔祭坛不预设固定附魔类型";

            var targetCard = SelectBestEnchantTarget(board, baseline, enchName, targetInstanceId);
            if (targetCard == null)
                return $"当前场上没有支持「{EnchantmentNames.GetChineseName(enchName)}」附魔的物品";

            string targetName = GhostBoardValidator.ResolveCardNameZh(targetCard.Template, snap.Repo);
            targetCard.TryApplyEnchantmentUnified(enchName, DurationTarget.Permanent, board.MaxEnchantmentSlots, preventOverride: false);
            mutated = true;
            return $"为「{targetName}」附魔「{EnchantmentNames.GetChineseName(enchName)}」";
        }

        // 4. 升阶祭坛预览（优先应用于指定 targetInstanceId，否则自动选择主力可升阶手牌）
        if (string.Equals(effectiveType, "UpgradePedestal", StringComparison.OrdinalIgnoreCase))
        {
            var targetCard = SelectBestUpgradeTarget(board, baseline, targetInstanceId);
            if (targetCard == null)
                return "当前场上暂无可升阶的物品";

            string targetName = GhostBoardValidator.ResolveCardNameZh(targetCard.Template, snap.Repo);
            var oldTier = targetCard.Tier;
            targetCard.TryUpgrade();
            mutated = true;
            return $"升阶「{targetName}」（{TierToZh(oldTier)}→{TierToZh(targetCard.Tier)}）";
        }

        // 5. 商店/战利品物品购买放置预览（优先空位，满盘则按指定槽位/目标卡或自动择弱替换）
        if (string.Equals(effectiveType, "ShopItem", StringComparison.OrdinalIgnoreCase) || cand.CardType == ECardType.Item)
        {
            effectiveType = "ShopItem";
            var itemClone = cand.CoreCardClone?.CloneNonCombatState("prev_" + cand.InstanceId)
                         ?? (cand.CoreTemplate != null ? new CardInstance(cand.CoreTemplate, TierHelper.ParseTier(cand.Tier), cand.Enchantment, "prev_" + cand.InstanceId) : null);
            if (itemClone == null)
                return "物品模板不可用";

            return PlaceOrReplaceShopItem(board, baseline, snap.Repo, itemClone, cand.Name, targetInstanceId, targetSocket, out mutated);
        }

        // 6. 奇遇事件选项（EventOption）：在隔离克隆盘面上直接跑权威 OutOfCombatController.OnCardSelected
        if (cand.CoreCardClone != null || cand.CoreTemplate != null)
        {
            effectiveType = "EventOption";
            var stepClone = cand.CoreCardClone?.CloneNonCombatState("prev_" + cand.InstanceId)
                         ?? new CardInstance(cand.CoreTemplate!, TierHelper.ParseTier(cand.Tier), cand.Enchantment, "prev_" + cand.InstanceId);

            var selectionClones = new List<CardInstance>(snap.CandidateDetails.Count);
            for (int i = 0; i < snap.CandidateDetails.Count; i++)
            {
                var sc = snap.CandidateDetails[i].CoreCardClone;
                if (sc != null)
                    selectionClones.Add(sc.CloneNonCombatState());
            }

            try
            {
                var rng = new Random(ComputeBoardBaseSeed(snap.RunId, snap.Day) ^ 0x51A7);
                OutOfCombatController.OnCardSelected(
                    board,
                    stepClone,
                    snap.Repo,
                    rng,
                    selectionClones,
                    snap.CurrentEncounterId,
                    snap.ActiveEncounterCoreClone?.CloneNonCombatState());
                mutated = true;
                return $"选择事件「{cand.Name}」";
            }
            catch
            {
                return $"事件「{cand.Name}」为多步/随机分支，暂无法单步预览";
            }
        }

        return "暂不支持该候选类型的预览";
    }

    private static string PlaceOrReplaceShopItem(
        PlayerState board,
        BoardAnalysisResult baseline,
        GameDataRepository repo,
        CardInstance itemClone,
        string itemName,
        string? targetInstanceId,
        int? targetSocket,
        out bool mutated)
    {
        mutated = false;

        // 情况 1：显式指定了要替换的场上目标卡
        if (!string.IsNullOrWhiteSpace(targetInstanceId))
        {
            var victim = board.Hand.Cards.FirstOrDefault(c =>
                string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase));
            if (victim != null)
            {
                string victimName = GhostBoardValidator.ResolveCardNameZh(victim.Template, repo);
                int slot = victim.StartSlot >= 0 ? victim.StartSlot : 3;
                board.Hand.Remove(victim);

                if (board.Hand.TryPlaceOrShift(itemClone, slot) ||
                    board.Hand.TryPlaceAtFirstContiguousEmptySlot(itemClone) ||
                    board.Hand.TryAddAuto(itemClone))
                {
                    mutated = true;
                    return $"替换「{victimName}」上阵「{itemName}」";
                }

                // 新卡更宽时，额外移除右侧/最弱相邻卡腾位
                var extraRemoved = EvictCardsToFitWidth(board.Hand, baseline, repo, itemClone.SlotWidth, slot);
                if (board.Hand.TryPlaceOrShift(itemClone, slot) || board.Hand.TryAddAuto(itemClone))
                {
                    extraRemoved.Insert(0, victimName);
                    mutated = true;
                    return $"替换「{string.Join("+", extraRemoved)}」上阵「{itemName}」";
                }
                return $"当前已解锁格子不足以放下「{itemName}」";
            }
        }

        // 情况 2：显式指定了目标槽位
        if (targetSocket.HasValue)
        {
            if (board.Hand.TryPlaceOrShift(itemClone, targetSocket.Value))
            {
                mutated = true;
                return $"将「{itemName}」置于 {targetSocket.Value + 1} 号位";
            }
            var removed = EvictCardsToFitWidth(board.Hand, baseline, repo, itemClone.SlotWidth, targetSocket.Value);
            if (board.Hand.TryPlaceOrShift(itemClone, targetSocket.Value) || board.Hand.TryAddAuto(itemClone))
            {
                mutated = true;
                return removed.Count > 0
                    ? $"替换「{string.Join("+", removed)}」上阵「{itemName}」"
                    : $"将「{itemName}」置于 {targetSocket.Value + 1} 号位";
            }
        }

        // 情况 3：有空位直接放入手牌空槽（不破坏原阵型）
        if (board.Hand.TryPlaceAtFirstContiguousEmptySlot(itemClone) || board.Hand.TryAddAuto(itemClone))
        {
            mutated = true;
            return $"空位上阵「{itemName}」";
        }

        // 情况 4：满盘时，按基线输出+防御贡献最低原则做单次合理替换展示（绝不做排列暴力寻优）
        if (itemClone.SlotWidth > board.Hand.UnlockedCount)
            return $"当前仅解锁 {board.Hand.UnlockedCount} 格，无法放下 {itemClone.SlotWidth} 格物品「{itemName}」";

        var evictedNames = EvictCardsToFitWidth(board.Hand, baseline, repo, itemClone.SlotWidth, preferredSlot: null);
        if (board.Hand.TryPlaceAtFirstContiguousEmptySlot(itemClone) || board.Hand.TryAddAuto(itemClone))
        {
            mutated = true;
            return evictedNames.Count > 0
                ? $"替换「{string.Join("+", evictedNames)}」上阵「{itemName}」"
                : $"上阵「{itemName}」";
        }

        return $"无法将「{itemName}」放入当前盘面";
    }

    private static List<string> EvictCardsToFitWidth(
        BoardGrid hand,
        BoardAnalysisResult baseline,
        GameDataRepository repo,
        int neededWidth,
        int? preferredSlot)
    {
        var removedNames = new List<string>();
        var impactById = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < baseline.Cards.Count; i++)
        {
            var c = baseline.Cards[i];
            impactById[c.InstanceId] = c.AvgDirectDamage + c.AvgDefenseTotal + (c.AvgBurnApplied + c.AvgPoisonApplied) * 8.0 + c.OutgoingEdges.Count * 50.0;
        }

        while (hand.CountFreeUnlockedSlots() < neededWidth && hand.Cards.Count > 0)
        {
            CardInstance? victim = null;
            if (preferredSlot.HasValue)
            {
                victim = hand.GetCardAtSlot(preferredSlot.Value);
            }

            if (victim == null)
            {
                // 优先选择宽度恰好匹配且贡献最低的卡，其次选贡献最低的卡
                victim = hand.Cards
                    .OrderBy(c => c.SlotWidth == neededWidth ? 0 : 1)
                    .ThenBy(c => impactById.GetValueOrDefault(c.InstanceId, 0.0))
                    .ThenBy(c => c.Tier)
                    .First();
            }

            hand.Remove(victim);
            removedNames.Add(GhostBoardValidator.ResolveCardNameZh(victim.Template, repo));
        }

        return removedNames;
    }

    private static CardInstance? FindFuseTarget(PlayerState board, string templateId, string tierStr, string? targetInstanceId)
    {
        var desiredTier = TierHelper.ParseTier(tierStr);
        bool Matches(CardInstance c) =>
            string.Equals(c.Template.Id, templateId, StringComparison.OrdinalIgnoreCase)
            && c.Tier == desiredTier
            && c.CanUpgrade();

        if (!string.IsNullOrWhiteSpace(targetInstanceId))
        {
            var exact = board.Hand.Cards.FirstOrDefault(c => string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase) && Matches(c))
                     ?? board.Skills.FirstOrDefault(c => string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase) && Matches(c))
                     ?? board.Stash.Cards.FirstOrDefault(c => string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase) && Matches(c));
            if (exact != null) return exact;
        }

        return board.Hand.Cards.FirstOrDefault(Matches)
            ?? board.Skills.FirstOrDefault(Matches)
            ?? board.Stash.Cards.FirstOrDefault(Matches);
    }

    private static CardInstance? SelectBestEnchantTarget(
        PlayerState board,
        BoardAnalysisResult baseline,
        string enchantment,
        string? targetInstanceId)
    {
        bool IsEligible(CardInstance c)
        {
            if (c.Template.Enchantments == null || c.Template.Enchantments.Count == 0)
                return false;
            bool supports = c.Template.Enchantments.Keys.Any(k => string.Equals(k, enchantment, StringComparison.OrdinalIgnoreCase));
            if (!supports) return false;
            return !c.HasEnchantment(enchantment);
        }

        if (!string.IsNullOrWhiteSpace(targetInstanceId))
        {
            var explicitTarget = board.Hand.Cards.FirstOrDefault(c =>
                string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase) && IsEligible(c));
            if (explicitTarget != null)
                return explicitTarget;
        }

        var scoreById = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < baseline.Cards.Count; i++)
        {
            var c = baseline.Cards[i];
            scoreById[c.InstanceId] = c.AvgDirectDamage + (c.AvgBurnApplied + c.AvgPoisonApplied) * 10.0 + c.AvgDefenseTotal * 0.6 + c.AvgCastCount * 20.0;
        }

        return board.Hand.Cards
            .Where(IsEligible)
            .OrderByDescending(c => scoreById.GetValueOrDefault(c.InstanceId, 0.0))
            .ThenByDescending(c => c.Tier)
            .FirstOrDefault();
    }

    private static CardInstance? SelectBestUpgradeTarget(
        PlayerState board,
        BoardAnalysisResult baseline,
        string? targetInstanceId)
    {
        if (!string.IsNullOrWhiteSpace(targetInstanceId))
        {
            var explicitTarget = board.Hand.Cards.FirstOrDefault(c =>
                string.Equals(c.InstanceId, targetInstanceId, StringComparison.OrdinalIgnoreCase) && c.CanUpgrade());
            if (explicitTarget != null)
                return explicitTarget;
        }

        var scoreById = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < baseline.Cards.Count; i++)
        {
            var c = baseline.Cards[i];
            scoreById[c.InstanceId] = c.AvgDirectDamage + (c.AvgBurnApplied + c.AvgPoisonApplied) * 10.0 + c.AvgDefenseTotal * 0.6 + c.AvgCastCount * 20.0;
        }

        return board.Hand.Cards
            .Where(c => c.CanUpgrade())
            .OrderByDescending(c => scoreById.GetValueOrDefault(c.InstanceId, 0.0))
            .ThenByDescending(c => c.Tier)
            .FirstOrDefault();
    }

    // =========================================================================
    // 并发控制与账号单在途槽位（第二层 & 第三层保护）
    // =========================================================================

    /// <summary>单次军师模拟软预算超时（6s；防止超深无尽 200+ 技能盘面长时间独占线程池并挤占 /commands 进战算力，超时优雅降级绝不摆烂）。</summary>
    private static readonly TimeSpan SoftComputeTimeout = TimeSpan.FromSeconds(6);

    /// <summary>采集对局快照时等待 session.Gate 的最大超时（4s，避开普通战斗持锁同时防极端长局战斗下军师请求无限积压）。</summary>
    private static readonly TimeSpan DefaultGateAcquireTimeout = TimeSpan.FromSeconds(4);

    private static int CountBoardSkills(PlayerState? board) => board?.Skills.Count ?? 0;

    /// <summary>按技能规模自适应缩放盘面模拟样本数（&lt;40 技能零变化，40+/80+/120+/160+ 阶梯降载护航 /commands）。</summary>
    public static int ResolveAdaptiveBoardSamples(int skillCount) => skillCount switch
    {
        >= 160 => 2,
        >= 120 => 3,
        >= 80 => 6,
        >= 40 => 10,
        _ => DefaultBoardSamples,
    };

    /// <summary>按技能规模自适应缩放野怪三选一初始样本数（&lt;40 技能零变化，超深长局大幅降载并支持分块时间预算早停）。</summary>
    public static int ResolveAdaptiveMonsterSamples(int skillCount) => skillCount switch
    {
        >= 160 => 2,
        >= 120 => 4,
        >= 80 => 8,
        >= 40 => 24,
        _ => DefaultMonsterSamples,
    };

    /// <summary>按技能规模自适应缩放木桩曲线模拟时域（&lt;120 技能保持完整 60s，120+ 技能收紧至 30s，160+ 技能收紧至 20s）。</summary>
    public static int ResolveAdaptiveHorizonMs(int skillCount) => skillCount switch
    {
        >= 160 => 20_000,
        >= 120 => 30_000,
        _ => CombatMetricsSink.HorizonMs,
    };

    private static CombatModifiers BuildMirrorBossModifiersForSnapshot(AdvisorRunSnapshot snap, PlayerState mirrorBoss)
    {
        var p2HexIds = HextechAugmentCatalog.ExtractActiveIdsFromSkills(mirrorBoss.Skills);
        var mod = PlayerStateFactory.BuildMirrorBossCombatModifiers(
            snap.CustomRules,
            snap.Day,
            snap.ModRuntime?.EffectiveCustomMutatorsById,
            snap.ActiveHextechIds,
            p2HexIds.Count > 0 ? p2HexIds : null);
        ApplyGameModeHookModifiersSafe(snap.ModRuntime, snap.CustomRules, mod, snap.Day);
        return mod;
    }

    private List<MonsterMatchupResult> AnalyzeMonsterChoicesWithTimeBudget(
        AdvisorRunSnapshot snap,
        PlayerState playerBoard,
        IReadOnlyList<MonsterChoiceInput> inputs,
        int skillCount,
        CancellationToken linkedCt)
    {
        int totalSamples = ResolveAdaptiveMonsterSamples(skillCount);
        int dop = ResolveAdaptiveParallelism(skillCount);

        // 常规技能规模（<80 技能）直接走原单批快路径（< 15ms，零额外分块开销）
        if (skillCount < 80)
        {
            var fastOpts = new MonsterAnalysisOptions
            {
                SampleCount = totalSamples,
                SeedOffset = 0,
                BaseSeed = ComputeMonsterBaseSeed(snap.RunId, snap.Day),
                SandstormEnabled = snap.PveModifiers.SandstormEnabled,
                Modifiers = snap.PveModifiers,
                MaxDegreeOfParallelism = dop,
                MechanicDefinitionsOverride = snap.ModRuntime?.MechanicsById,
                PipelineInterceptorsOverride = snap.ModRuntime?.PipelineInterceptors,
            };
            return CombatAnalyticsEngine.AnalyzeMonsterChoices(snap.Repo, playerBoard, inputs, fastOpts, linkedCt).Choices.ToList();
        }

        // 超深长局（80+ 技能）：按小块（每次 1~2 样本）增量跑批并检查软时间预算，超预算后无损返回已算样本而非整批抛弃崩溃
        int chunkSamples = skillCount >= 120 ? 1 : 2;
        double softBudgetMs = Math.Max(500.0, _softComputeTimeout.TotalMilliseconds * 0.78);
        var sw = Stopwatch.StartNew();
        MonsterMatchupResult[]? accumulated = null;
        int completedSamples = 0;

        while (completedSamples < totalSamples)
        {
            if (completedSamples > 0 && (linkedCt.IsCancellationRequested || sw.Elapsed.TotalMilliseconds >= softBudgetMs))
                break;

            linkedCt.ThrowIfCancellationRequested();
            int batchCount = Math.Min(chunkSamples, totalSamples - completedSamples);
            var batchOpts = new MonsterAnalysisOptions
            {
                SampleCount = batchCount,
                SeedOffset = completedSamples,
                BaseSeed = ComputeMonsterBaseSeed(snap.RunId, snap.Day),
                SandstormEnabled = snap.PveModifiers.SandstormEnabled,
                Modifiers = snap.PveModifiers,
                MaxDegreeOfParallelism = dop,
                MechanicDefinitionsOverride = snap.ModRuntime?.MechanicsById,
                PipelineInterceptorsOverride = snap.ModRuntime?.PipelineInterceptors,
            };

            var batchRes = CombatAnalyticsEngine.AnalyzeMonsterChoices(snap.Repo, playerBoard, inputs, batchOpts, linkedCt);
            if (batchRes.Choices.Count == 0)
                break;

            if (accumulated == null)
            {
                accumulated = batchRes.Choices.ToArray();
            }
            else
            {
                int count = Math.Min(accumulated.Length, batchRes.Choices.Count);
                for (int i = 0; i < count; i++)
                    accumulated[i] = CombatAnalyticsEngine.MergeMonsterSamples(accumulated[i], batchRes.Choices[i]);
            }
            completedSamples += batchCount;
        }

        return accumulated != null ? accumulated.ToList() : new List<MonsterMatchupResult>(0);
    }

    private MonsterMatchupResult? AnalyzeSingleMonsterWithTimeBudget(
        AdvisorRunSnapshot snap,
        PlayerState playerBoard,
        MonsterChoiceInput input,
        int deltaSamples,
        int seedOffset,
        int skillCount,
        CombatModifiers effectiveModifiers,
        CancellationToken linkedCt)
    {
        int dop = ResolveAdaptiveParallelism(skillCount);
        if (skillCount < 80)
        {
            var opts = new MonsterAnalysisOptions
            {
                SampleCount = deltaSamples,
                SeedOffset = seedOffset,
                BaseSeed = ComputeMonsterBaseSeed(snap.RunId, snap.Day),
                SandstormEnabled = effectiveModifiers.SandstormEnabled,
                Modifiers = effectiveModifiers,
                MaxDegreeOfParallelism = dop,
                MechanicDefinitionsOverride = snap.ModRuntime?.MechanicsById,
                PipelineInterceptorsOverride = snap.ModRuntime?.PipelineInterceptors,
            };
            var appended = CombatAnalyticsEngine.AnalyzeMonsterChoices(snap.Repo, playerBoard, new[] { input }, opts, linkedCt);
            return appended.Choices.Count > 0 ? appended.Choices[0] : null;
        }

        int chunkSamples = skillCount >= 120 ? 1 : 2;
        double softBudgetMs = Math.Max(500.0, _softComputeTimeout.TotalMilliseconds * 0.78);
        var sw = Stopwatch.StartNew();
        MonsterMatchupResult? acc = null;
        int done = 0;

        while (done < deltaSamples)
        {
            if (done > 0 && (linkedCt.IsCancellationRequested || sw.Elapsed.TotalMilliseconds >= softBudgetMs))
                break;

            linkedCt.ThrowIfCancellationRequested();
            int batchCount = Math.Min(chunkSamples, deltaSamples - done);
            var opts = new MonsterAnalysisOptions
            {
                SampleCount = batchCount,
                SeedOffset = seedOffset + done,
                BaseSeed = ComputeMonsterBaseSeed(snap.RunId, snap.Day),
                SandstormEnabled = effectiveModifiers.SandstormEnabled,
                Modifiers = effectiveModifiers,
                MaxDegreeOfParallelism = dop,
                MechanicDefinitionsOverride = snap.ModRuntime?.MechanicsById,
                PipelineInterceptorsOverride = snap.ModRuntime?.PipelineInterceptors,
            };
            var batch = CombatAnalyticsEngine.AnalyzeMonsterChoices(snap.Repo, playerBoard, new[] { input }, opts, linkedCt);
            if (batch.Choices.Count == 0)
                break;
            acc = acc == null ? batch.Choices[0] : CombatAnalyticsEngine.MergeMonsterSamples(acc, batch.Choices[0]);
            done += batchCount;
        }
        return acc;
    }

    private async Task<T> RunWithAccountSlotAsync<T>(
        string normAcc,
        Func<CancellationToken, Task<T>> work,
        CancellationToken requestCt)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        CancellationTokenSource? prev = null;
        _inFlightByAccount.AddOrUpdate(
            normAcc,
            _ =>
            {
                prev = null;
                return linkedCts;
            },
            (_, existing) =>
            {
                prev = existing;
                return linkedCts;
            });
        if (prev != null && !ReferenceEquals(prev, linkedCts))
        {
            // 立即取消该账号旧的在途分析任务（尤其是连续悬停预览）
            try { prev.Cancel(); } catch { }
        }

        bool gateAcquired = false;
        try
        {
            await _computeGate.WaitAsync(linkedCts.Token);
            gateAcquired = true;
            linkedCts.Token.ThrowIfCancellationRequested();
            linkedCts.CancelAfter(_softComputeTimeout);
            return await work(linkedCts.Token);
        }
        finally
        {
            if (gateAcquired)
                _computeGate.Release();

            _inFlightByAccount.TryRemove(new KeyValuePair<string, CancellationTokenSource>(normAcc, linkedCts));
            linkedCts.Dispose();
        }
    }

    public int ResolveAdaptiveParallelism(int skillCount = 0)
    {
        // 单人请求时吃满配额实现 < 15ms 响应；多人并发抢占门控或 40+/80+/100+ 技能爽局时逐级退避，100+ 技能强制单线程为 /commands 留足 CPU 核心
        if (skillCount >= 100)
            return 1;
        int baseDop = _computeGate.CurrentCount == 0
            ? Math.Max(1, _maxAnalysisConcurrency / 2)
            : _maxAnalysisConcurrency;
        if (skillCount >= 80)
            return Math.Min(baseDop, Environment.ProcessorCount <= 4 ? 1 : 2);
        if (skillCount >= 40)
            return Math.Min(baseDop, 2);
        return baseDop;
    }

    // =========================================================================
    // DTO 投影与中文本地化格式化
    // =========================================================================

    public static AdvisorBoardDto BuildBoardDto(BoardAnalysisResult res, GameDataRepository repo, int tooltipHorizonMs)
    {
        // 建立实例 ID -> 中文化卡名映射，确保单卡名称、因果拓扑边与原生 Tooltip 触发链均为权威中文（兼容社区 Mod）
        var zhNameByInstanceId = new Dictionary<string, string>(res.Cards.Count, StringComparer.Ordinal);
        for (int i = 0; i < res.Cards.Count; i++)
        {
            var c = res.Cards[i];
            string zh = c.CardName;
            if (!string.IsNullOrWhiteSpace(c.TemplateId))
            {
                var tpl = repo.GetCard(c.TemplateId);
                if (tpl != null)
                    zh = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
            }
            zhNameByInstanceId[c.InstanceId] = zh;
        }

        string ResolveLocalizedInstanceName(string instanceId, string fallback)
            => zhNameByInstanceId.TryGetValue(instanceId, out var zh) && !string.IsNullOrWhiteSpace(zh)
                ? zh
                : fallback;

        var cardDtos = new List<AdvisorCardDto>(res.Cards.Count);
        for (int i = 0; i < res.Cards.Count; i++)
        {
            var c = res.Cards[i];
            string zhName = ResolveLocalizedInstanceName(c.InstanceId, c.CardName);
            cardDtos.Add(new AdvisorCardDto
            {
                InstanceId = c.InstanceId,
                TemplateId = c.TemplateId ?? string.Empty,
                Name = zhName,
                IsSkill = c.IsSkill,
                FirstCastMs = c.AvgFirstCastMs,
                CastCount = c.AvgCastCount,
                Damage = c.AvgDirectDamage,
                Damage15 = c.Damage15,
                Damage30 = c.Damage30,
                Damage45 = c.Damage45,
                Defense = Math.Round(c.AvgDefenseTotal, 2),
                Defense15 = c.Defense15,
                Defense30 = c.Defense30,
                Defense45 = c.Defense45,
                TooltipSummary = FormatLocalizedTooltipSummary(c, tooltipHorizonMs, ResolveLocalizedInstanceName),
            });
        }

        var edgeDtos = new List<AdvisorSynergyEdgeDto>(res.CausalEdges.Count);
        for (int i = 0; i < res.CausalEdges.Count; i++)
        {
            var e = res.CausalEdges[i];
            edgeDtos.Add(new AdvisorSynergyEdgeDto
            {
                SourceId = e.SourceCardId,
                SourceName = ResolveLocalizedInstanceName(e.SourceCardId, e.SourceCardName),
                TargetId = e.TargetCardId,
                TargetName = ResolveLocalizedInstanceName(e.TargetCardId, e.TargetCardName),
                EffectType = e.EffectType.ToString(),
                Count = e.AvgCount,
                Value = e.AvgValue,
                DurationMs = e.AvgDurationMs,
            });
        }

        return new AdvisorBoardDto
        {
            Samples = res.SampleCount,
            DurationMs = res.AvgDurationMs,
            StepMs = res.BucketSizeMs,
            KillTimeMs = res.KillTimeMs,
            TotalDamage = res.AvgTotalDamage,
            TotalDefense = res.AvgTotalDefense,
            DirectDamageCurve = res.DirectDamageCurve,
            BurnDamageCurve = res.BurnDamageCurve,
            PoisonDamageCurve = res.PoisonDamageCurve,
            TotalDamageCurve = res.TotalDamageCurve,
            ShieldCurve = res.ShieldCurve,
            HealthMaxGainCurve = res.HealthMaxGainCurve,
            EffectiveHealCurve = res.EffectiveHealCurve,
            EffectiveRegenCurve = res.EffectiveRegenCurve,
            EffectiveLifestealCurve = res.EffectiveLifestealCurve,
            TotalDefenseCurve = res.TotalDefenseCurve,
            Control = new AdvisorControlDto
            {
                SlowCount = res.Control.AvgSlowCount,
                SlowMs = res.Control.AvgSlowMs,
                FreezeCount = res.Control.AvgFreezeCount,
                FreezeMs = res.Control.AvgFreezeMs,
                FlyingChangeCount = res.Control.AvgFlyingChangeCount,
                DestroyCount = res.Control.AvgDestroyCount,
            },
            Cards = cardDtos,
            SynergyEdges = edgeDtos,
        };
    }

    private static string FormatLocalizedTooltipSummary(
        CardAnalyticsSummary card,
        int horizonMs,
        Func<string, string, string> resolveZhName,
        int maxLinks = 2)
    {
        int sec = Math.Clamp(horizonMs / 1000, 1, 60);
        double casts = card.GetAvgCastsUpToMs(sec * 1000);
        var sb = new StringBuilder(96);

        // 精简单一时间窗格式，杜绝客户端再拼第二时间窗导致「0-6s: ... · 0-30s ...」矛盾（#2552）
        if (card.AvgFirstCastMs.HasValue)
            sb.Append(CultureInfo.InvariantCulture, $"({sec}s) 首动{card.AvgFirstCastMs.Value / 1000.0:0.0}s · {casts:0.#}次");
        else if (card.AvgCastCount > 0)
            sb.Append(CultureInfo.InvariantCulture, $"({sec}s) 触发{casts:0.#}次");
        else
            sb.Append("被动/光环生效");

        if (maxLinks > 0 && (card.OutgoingEdges.Count > 0 || card.IncomingEdges.Count > 0))
        {
            int added = 0;
            for (int i = 0; i < card.OutgoingEdges.Count && added < maxLinks; i++)
            {
                var e = card.OutgoingEdges[i];
                if (e.AvgCount < 0.1) continue;
                string tgtZh = resolveZhName(e.TargetCardId, e.TargetCardName);
                sb.Append(" · ");
                sb.Append(FormatEffectShortZh(e.EffectType));
                sb.Append('→');
                sb.Append(tgtZh);
                if (e.AvgDurationMs >= 100)
                    sb.Append(CultureInfo.InvariantCulture, $" {e.AvgDurationMs / 1000.0:0.#}s");
                else
                    sb.Append(CultureInfo.InvariantCulture, $" ×{e.AvgCount:0.#}");
                added++;
            }
            for (int i = 0; i < card.IncomingEdges.Count && added < maxLinks; i++)
            {
                var e = card.IncomingEdges[i];
                if (e.AvgCount < 0.1) continue;
                string srcZh = resolveZhName(e.SourceCardId, e.SourceCardName);
                sb.Append(" · ←");
                sb.Append(srcZh);
                sb.Append(' ');
                sb.Append(FormatEffectShortZh(e.EffectType));
                added++;
            }
        }

        return sb.ToString();
    }

    private static string FormatEffectShortZh(CombatCausalEffectType effect) => effect switch
    {
        CombatCausalEffectType.Charge => "充能",
        CombatCausalEffectType.Haste => "加速",
        CombatCausalEffectType.Slow => "减速",
        CombatCausalEffectType.Freeze => "冰冻",
        CombatCausalEffectType.Damage => "伤害",
        CombatCausalEffectType.Shield => "护盾",
        CombatCausalEffectType.Heal => "治疗",
        CombatCausalEffectType.Burn => "灼烧",
        CombatCausalEffectType.Poison => "剧毒",
        CombatCausalEffectType.Regen => "再生",
        CombatCausalEffectType.Lifesteal => "吸血",
        CombatCausalEffectType.HealthMaxGain => "加血上限",
        CombatCausalEffectType.FlyingChanged => "飞行",
        CombatCausalEffectType.Destroy => "摧毁",
        CombatCausalEffectType.ForceUse => "连携触发",
        _ => "联动",
    };

    private static AdvisorMonsterDto ToMonsterDto(CachedMonsterEntry entry, bool frozen, GameDataRepository? repo = null) => new()
    {
        EncounterInstanceId = entry.EncounterInstanceId,
        TemplateId = entry.TemplateId,
        Name = entry.Name,
        Samples = entry.Result.SampleCount,
        Wins = entry.Result.Wins,
        Losses = entry.Result.Losses,
        Draws = entry.Result.Draws,
        WinRate = entry.Result.WinRate,
        AvgDurationMs = entry.Result.AvgDurationMs,
        AvgPlayerHpRemaining = entry.Result.AvgPlayerRemainingHp,
        Frozen = frozen,
        QuestPreviews = ToQuestPreviewDtos(entry.Result.QuestPreviews, repo),
    };

    /// <summary>将 Core 层野怪任务完成预览转换为面向双端 HUD 的本地化中文 DTO（无任务卡时返回 null）。</summary>
    public static List<AdvisorMonsterQuestPreviewDto>? ToQuestPreviewDtos(
        IReadOnlyList<MonsterQuestPreviewResult>? previews,
        GameDataRepository? repo)
    {
        if (previews is not { Count: > 0 })
            return null;

        var list = new List<AdvisorMonsterQuestPreviewDto>(previews.Count);
        for (int i = 0; i < previews.Count; i++)
        {
            var q = previews[i];
            string cardNameZh = q.CardName;
            if (repo != null && !string.IsNullOrWhiteSpace(q.CardTemplateId))
            {
                var tpl = repo.GetCard(q.CardTemplateId);
                if (tpl != null)
                    cardNameZh = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
            }
            list.Add(new AdvisorMonsterQuestPreviewDto
            {
                CardInstanceId = q.CardInstanceId,
                CardTemplateId = q.CardTemplateId,
                CardName = cardNameZh,
                QuestKey = q.QuestKey,
                QuestLabel = q.QuestLabel,
                CompletionRatePct = q.CompletionRatePct,
                CurrentValue = q.CurrentValue,
                ProjectedValue = q.ProjectedValue,
                TargetValue = q.TargetValue,
                LikelyCompletes = q.LikelyCompletes,
            });
        }
        return list;
    }

    private static string FormatPreviewSummaryZh(
        string actionNote,
        double deltaDmg,
        double baseDmg,
        double deltaDef,
        double baseDef,
        double? killDeltaMs,
        int horizonSec)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(actionNote))
            parts.Add(actionNote);

        string dmgSign = deltaDmg >= 0 ? "+" : "";
        if (Math.Abs(deltaDmg) >= 0.5)
        {
            if (baseDmg > 1.0)
            {
                double pct = deltaDmg / baseDmg * 100.0;
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{horizonSec}s伤害 {dmgSign}{deltaDmg:0.#} ({dmgSign}{pct:0.#}%)"));
            }
            else
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{horizonSec}s伤害 {dmgSign}{deltaDmg:0.#}"));
            }
        }

        if (Math.Abs(deltaDef) >= 0.5)
        {
            string defSign = deltaDef >= 0 ? "+" : "";
            if (baseDef > 1.0)
            {
                double defPct = deltaDef / baseDef * 100.0;
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"防御 {defSign}{deltaDef:0.#} ({defSign}{defPct:0.#}%)"));
            }
            else
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"防御 {defSign}{deltaDef:0.#}"));
            }
        }

        if (killDeltaMs.HasValue && Math.Abs(killDeltaMs.Value) >= 50)
        {
            double sec = Math.Abs(killDeltaMs.Value) / 1000.0;
            parts.Add(killDeltaMs.Value < 0
                ? string.Create(CultureInfo.InvariantCulture, $"斩杀快 {sec:0.0}s")
                : string.Create(CultureInfo.InvariantCulture, $"斩杀慢 {sec:0.0}s"));
        }

        if (parts.Count <= 1)
            parts.Add("对当前曲线影响极小");

        return string.Join(" · ", parts);
    }

    private static AdvisorPreviewResponse BuildNoOpPreviewResponse(
        string candidateInstanceId,
        string candidateName,
        string candidateType,
        string baselineFingerprint,
        int horizonSec,
        BoardAnalysisResult? baseline,
        string summary,
        string? actionKind = null,
        string? actionNote = null) => new()
    {
        Ok = true,
        CandidateInstanceId = candidateInstanceId,
        CandidateName = candidateName,
        CandidateType = candidateType,
        BaselineFingerprint = baselineFingerprint,
        HorizonSec = horizonSec,
        PreviewTotalDamageCurve = baseline?.TotalDamageCurve ?? Array.Empty<double>(),
        PreviewTotalDefenseCurve = baseline?.TotalDefenseCurve ?? Array.Empty<double>(),
        DeltaDamage = 0,
        DeltaDefense = 0,
        DeltaKillTimeMs = 0,
        BaselineKillTimeMs = baseline?.KillTimeMs,
        PreviewKillTimeMs = baseline?.KillTimeMs,
        Summary = summary,
        ActionKind = actionKind,
        ActionNote = actionNote ?? summary,
    };

    private static AdvisorPreviewResponse BuildPreviewError(string code, string error) => new()
    {
        Ok = false,
        Code = code,
        Error = error,
    };

    // =========================================================================
    // 指纹计算、候选识别与辅助工具
    // =========================================================================

    private static string ComputeBoardFingerprint(
        string runId,
        int day,
        int hour,
        string hero,
        int playerHpMax,
        int targetDummyHp,
        PlayerState board,
        CustomRunRuleSet rules,
        string modSetHash)
    {
        var sb = new StringBuilder(512);
        sb.Append(runId).Append('|').Append(day).Append('|').Append(hour).Append('|')
          .Append(hero).Append('|').Append(playerHpMax).Append('|').Append(targetDummyHp).Append('|')
          .Append(board.Hand.UnlockedMask).Append('|')
          .Append(rules.SpecialModeId).Append('|').Append(rules.PresetId).Append('|')
          .Append(rules.EnemyStatMultiplier.ToString("0.###", CultureInfo.InvariantCulture)).Append('|')
          .Append(modSetHash).Append('|');

        if (rules.MutatorIds is { Count: > 0 })
        {
            for (int i = 0; i < rules.MutatorIds.Count; i++)
                sb.Append(rules.MutatorIds[i]).Append(',');
        }
        sb.Append('|');

        // 玩家属性关键层（影响初始生命/暴击/减伤/再生等）
        AppendSortedDict(sb, board.Attributes);
        AppendSortedDict(sb, board.DayAdd);
        AppendSortedDict(sb, board.HourAdd);
        AppendSortedDict(sb, board.AuraAdd);

        void AppendCards(IReadOnlyList<CardInstance> list, string tag)
        {
            sb.Append(tag).Append('[');
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                sb.Append(c.InstanceId).Append(':').Append(c.Template.Id).Append(':')
                  .Append(c.StartSlot).Append(':').Append((int)c.Tier).Append(':')
                  .Append(c.Enchantment ?? "").Append(':').Append(c.IsTiny ? '1' : '0').Append(':');
                AppendSortedDict(sb, c.PermanentAdd);
                AppendSortedDict(sb, c.PermanentMult);
                AppendSortedDict(sb, c.DayAdd);
                AppendSortedDict(sb, c.HourAdd);
                if (c.ExtraTags.Count > 0)
                {
                    foreach (var t in c.ExtraTags.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                        sb.Append('#').Append(t);
                }
                if (c.CompletedQuests.Count > 0)
                {
                    foreach (var q in c.CompletedQuests.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                        sb.Append('Q').Append(q);
                }
                if (c.QuestProgress.Count > 0)
                {
                    foreach (var qkv in c.QuestProgress.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                        sb.Append('q').Append(qkv.Key).Append('=').Append(qkv.Value.ToString("0.#", CultureInfo.InvariantCulture));
                }
                sb.Append(';');
            }
            sb.Append(']');
        }

        AppendCards(board.Hand.Cards, "H");
        AppendCards(board.Skills, "S");
        AppendCards(board.SocketEffects, "E");
        if (board.Stash.Cards.Any(c => !c.IsDestroyed && c.Template.Quests is { Count: > 0 }))
        {
            var stashQuestCards = board.Stash.Cards.Where(c => !c.IsDestroyed && c.Template.Quests is { Count: > 0 }).ToList();
            AppendCards(stashQuestCards, "SQ");
        }

        return ComputeShortSha256(sb.ToString());
    }

    private static string ComputeStateFingerprint(
        string boardFp,
        RunState run,
        List<AdvisorCandidateDto> candidates,
        List<SnapshotMonsterChoice> monsters)
    {
        var sb = new StringBuilder(256);
        sb.Append(boardFp).Append('|')
          .Append(run.State).Append('|')
          .Append(run.CurrentEncounterId ?? "").Append('|')
          .Append(run.ParentEncounterTemplateId ?? "").Append('|')
          .Append(run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0)).Append('|');

        sb.Append("SEL[");
        if (run.SelectionSet != null)
        {
            for (int i = 0; i < run.SelectionSet.Count; i++)
                sb.Append(run.SelectionSet[i]).Append(',');
        }
        sb.Append("]C[");
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            sb.Append(c.InstanceId).Append(':').Append(c.CandidateType).Append(':').Append(c.Price).Append(',');
        }
        sb.Append("]M[");
        for (int i = 0; i < monsters.Count; i++)
            sb.Append(monsters[i].EncounterInstanceId).Append(':').Append(monsters[i].MonsterId).Append(',');
        sb.Append("]ST[");
        // 将背包槽位与关键属性（含模板/附魔/变值上限/任务进度）纳入指纹，确保移动背包/加密货币调价或附魔/锤子进度推进时 SSE 自动刷新
        foreach (var card in run.Cards.Values
                     .Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash)
                     .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
                     .ThenBy(c => c.InstanceId, StringComparer.Ordinal))
        {
            int sell = card.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0);
            int counter = card.Attributes.GetValueOrDefault(ECardAttributeType.Counter, 0);
            int custom0 = card.Attributes.GetValueOrDefault(ECardAttributeType.Custom_0, 0);
            int quest2 = card.Attributes.GetValueOrDefault(ECardAttributeType.Quest_2, 0);
            int qCnt = card.CoreCard?.CompletedQuests.Count ?? 0;
            double qSum = card.CoreCard != null ? card.CoreCard.QuestProgress.Values.Sum() : 0;
            string ench = card.Enchantment?.ToString() ?? card.CoreCard?.Enchantment ?? string.Empty;
            sb.Append(card.InstanceId).Append('@').Append(card.Socket.HasValue ? (int)card.Socket.Value : -1)
              .Append(':').Append(RunState.ResolveCoreTemplateId(card))
              .Append(':').Append((int)card.Tier).Append(':').Append(ench).Append(':')
              .Append(sell).Append(':').Append(custom0).Append(':').Append(quest2).Append(':')
              .Append(counter).Append(':').Append(qCnt).Append(':')
              .Append(qSum.ToString("0.#", CultureInfo.InvariantCulture)).Append(';');
        }
        sb.Append(']');

        return ComputeShortSha256(sb.ToString());
    }

    private static void AppendSortedDict(StringBuilder sb, Dictionary<string, double> dict)
    {
        if (dict.Count == 0) return;
        foreach (var kv in dict.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value.ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
        }
    }

    private static string ComputeShortSha256(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    private static int ComputeBoardBaseSeed(string runId, int day)
    {
        unchecked
        {
            int h = 1009;
            for (int i = 0; i < runId.Length; i++)
                h = (h * 31) + runId[i];
            return (h ^ (day * 7919)) & 0x7fffffff;
        }
    }

    private static int ComputeMonsterBaseSeed(string runId, int day)
        => (ComputeBoardBaseSeed(runId, day) ^ 0x1337BEEF) & 0x7fffffff;

    private static int ResolveDefaultTargetDummyHealth(int day, int playerHpMax)
    {
        int byDay = day switch
        {
            <= 1 => 350,
            2 => 550,
            3 => 800,
            4 => 1100,
            5 => 1450,
            6 => 1850,
            7 => 2250,
            8 => 2700,
            9 => 3200,
            10 => 3750,
            _ => 3750 + (day - 10) * 500,
        };
        return Math.Clamp(Math.Max(byDay, playerHpMax), 200, 100_000);
    }

    private static int ResolveNextSampleTier(int currentSamples) => currentSamples switch
    {
        < 50 => 50,
        < 100 => 100,
        < 200 => 200,
        < 500 => 500,
        _ => MaxMonsterSamples,
    };

    private static PlayerState BuildCleanMonsterPlayerState(GameDataRepository repo, CoreMonsterTemplate coreMonster)
    {
        var ps = CombatSimulator.BuildMonsterPlayerState(repo, coreMonster);
        if (ps.Skills.RemoveAll(s => MonsterPool.IsBlockedDebugOrBlankArtSkill(s.Template)) > 0)
            ps.PrepareForCombat();
        return ps;
    }

    private static void ApplyGameModeHookModifiersSafe(
        ModRuntimeContext? modRuntime,
        CustomRunRuleSet rules,
        CombatModifiers modifiers,
        int day)
    {
        if (modRuntime?.ModeHooks == null || modRuntime.ModeHooks.Count == 0)
            return;

        string? modeId = !string.IsNullOrWhiteSpace(rules.CustomModeId)
            ? rules.CustomModeId!.Trim()
            : (rules.SpecialModeId != ESpecialModeId.Standard ? rules.SpecialModeId.ToString() : null);
        if (string.IsNullOrWhiteSpace(modeId))
            return;

        if (modRuntime.ModeHooks.TryGetValue(modeId, out var hook) && hook != null)
        {
            try { hook.OnCombatModifiersBuilt(modifiers, day, isPvp: false); }
            catch { }
        }
    }

    private static bool IsPvpEncounterEntry(RunState.CardEntry entry, string templateId, CoreCardTemplate? coreTpl)
    {
        if (entry.Type == ECardType.PvpEncounter)
            return true;
        if (string.Equals(templateId, ShopEngine.Hour6PvpCardId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (coreTpl != null)
        {
            if (string.Equals(coreTpl.Type, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(coreTpl.InternalName) &&
                coreTpl.InternalName.Contains("PvP", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private const string JungleExpeditionGreenheartEncounterId = "d1dc075f-f5d4-4bb7-9655-55591e123941";
    private const string JungleExpeditionGreenheartMonsterId = "5c185768-3f09-4b9a-87c8-9b8e95d43b5b";

    /// <summary>
    /// 仅对第 9 天神庙野怪（[Jungle Expedition] Greenheart Guardian）的已核对事件/怪物模板 ID 精确配对做军师识别例外放行，
    /// 避免被 MonsterPool.IsExcludedDevOrTestMonsterName 中的 "Greenheart" 调试过滤误杀，且不扩大放行范围。
    /// </summary>
    private static bool IsAdvisorExemptedTempleGuardian(string? encounterTemplateId, string? monsterTemplateId)
        => string.Equals(encounterTemplateId, JungleExpeditionGreenheartEncounterId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(monsterTemplateId, JungleExpeditionGreenheartMonsterId, StringComparison.OrdinalIgnoreCase);

    public static bool TryResolvePlayableMonster(
        string encTemplateId,
        CoreCardTemplate? coreTpl,
        GameDataRepository repo,
        out string monsterId,
        out CoreMonsterTemplate? coreMonster)
    {
        monsterId = string.Empty;
        coreMonster = null;
        if (coreTpl == null || !string.Equals(coreTpl.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
            return false;

        string? mtId = coreTpl.CombatantType?.MonsterTemplateId;
        if (string.IsNullOrWhiteSpace(mtId))
            return false;

        if (!repo.MonstersById.TryGetValue(mtId, out var found) || found == null)
            return false;
        if (MonsterPool.IsExcludedDevOrTestMonsterName(found.InternalName) &&
            !IsAdvisorExemptedTempleGuardian(encTemplateId, found.Id))
            return false;

        monsterId = found.Id;
        coreMonster = found;
        return true;
    }

    private static SnapshotPedestalInfo? ResolvePedestalInfo(string? encounterId, GameDataRepository repo)
    {
        if (string.IsNullOrWhiteSpace(encounterId))
            return null;

        var tpl = repo.GetCard(encounterId);
        if (tpl == null || !string.Equals(tpl.Type, "PedestalEncounter", StringComparison.OrdinalIgnoreCase))
            return null;

        string behType = tpl.Behavior?.Type ?? string.Empty;
        string? fixedEnch = string.Equals(behType, "TPedestalBehaviorEnchant", StringComparison.OrdinalIgnoreCase)
            ? tpl.Behavior?.Enchantment
            : null;

        return new SnapshotPedestalInfo
        {
            EncounterTemplateId = tpl.Id,
            Name = GhostBoardValidator.ResolveCardNameZh(tpl, repo),
            BehaviorType = behType,
            FixedEnchantment = fixedEnch,
        };
    }

    private static Dictionary<(string TemplateId, ETier Tier), int> BuildOwnedTierLookup(RunState run)
    {
        var map = new Dictionary<(string, ETier), int>();
        foreach (var card in run.Cards.Values)
        {
            if (card.Owner != ECombatantId.Player) continue;
            if (card.Type is not (ECardType.Item or ECardType.Skill)) continue;
            if (card.State != ECardState.Alive || card.CoreCard is { IsDestroyed: true }) continue;

            string tplId = RunState.ResolveCoreTemplateId(card).ToLowerInvariant();
            var key = (tplId, card.Tier);
            map[key] = map.GetValueOrDefault(key, 0) + 1;
        }
        return map;
    }

    private static bool TryBuildCandidateEntry(
        RunState run,
        RunState.CardEntry selEntry,
        string selTplId,
        CoreCardTemplate? coreTpl,
        string nameZh,
        Dictionary<(string TemplateId, ETier Tier), int> ownedMap,
        out SnapshotCandidateEntry detail,
        out AdvisorCandidateDto dto)
    {
        detail = default!;
        dto = default!;

        string candType;
        string? ench = selEntry.Enchantment?.ToString() ?? selEntry.CoreCard?.Enchantment;
        int price = (run.SelectionRules?.SelectionIsFree ?? false) || selEntry.IsFreeCandidate
            ? 0
            : selEntry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);

        if (selEntry.Type == ECardType.Item)
        {
            bool canFuse = ShopEngine.ToCoreTier(selEntry.Tier) < CardTier.Legendary
                        && ownedMap.ContainsKey((selTplId.ToLowerInvariant(), selEntry.Tier));
            candType = canFuse ? "UpgradeFuse" : "ShopItem";
        }
        else if (selEntry.Type == ECardType.Skill)
        {
            bool canFuse = ShopEngine.ToCoreTier(selEntry.Tier) < CardTier.Legendary
                        && ownedMap.ContainsKey((selTplId.ToLowerInvariant(), selEntry.Tier));
            candType = canFuse ? "UpgradeFuse" : "Skill";
        }
        else if (selEntry.Type == ECardType.PedestalEncounter && coreTpl?.Behavior != null)
        {
            string behType = coreTpl.Behavior.Type ?? string.Empty;
            if (string.Equals(behType, "TPedestalBehaviorEnchant", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(coreTpl.Behavior.Enchantment))
            {
                candType = "Enchantment";
                ench = coreTpl.Behavior.Enchantment;
            }
            else if (string.Equals(behType, "TPedestalBehaviorUpgrade", StringComparison.OrdinalIgnoreCase))
            {
                candType = "UpgradePedestal";
            }
            else
            {
                return false;
            }
        }
        else if (selEntry.Type == ECardType.EncounterStep)
        {
            candType = "EventOption";
        }
        else
        {
            return false;
        }

        string tierStr = selEntry.Tier.ToString();
        var clonedCore = selEntry.CoreCard?.CloneNonCombatState(selEntry.InstanceId);

        detail = new SnapshotCandidateEntry
        {
            InstanceId = selEntry.InstanceId,
            TemplateId = selTplId,
            Name = nameZh,
            CardType = selEntry.Type,
            CandidateType = candType,
            Tier = tierStr,
            Price = Math.Max(0, price),
            Enchantment = ench,
            CoreCardClone = clonedCore,
            CoreTemplate = coreTpl,
        };
        dto = new AdvisorCandidateDto
        {
            InstanceId = selEntry.InstanceId,
            TemplateId = selTplId,
            Name = nameZh,
            CandidateType = candType,
            Tier = tierStr,
            Price = Math.Max(0, price),
            Enchantment = ench,
        };
        return true;
    }

    private static string NormalizeRequestedCandidateType(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
            return "ShopItem";

        return rawType.Trim().ToLowerInvariant() switch
        {
            "shop" or "shopitem" or "item" or "buy" => "ShopItem",
            "stash" or "stashitem" or "bag" => "StashItem",
            "skill" => "Skill",
            "fuse" or "upgradefuse" or "fusion" or "upgrade" => "UpgradeFuse",
            "enchant" or "enchantment" or "pedestalenchant" => "Enchantment",
            "upgradepedestal" or "pedestalupgrade" => "UpgradePedestal",
            "event" or "eventoption" or "step" => "EventOption",
            _ => rawType.Trim(),
        };
    }

    private static CachedMonsterEntry? FindMonsterEntryLocked(AccountMonsterMemory mem, string encounterInstanceId)
    {
        for (int i = 0; i < mem.Entries.Count; i++)
        {
            var e = mem.Entries[i];
            if (string.Equals(e.EncounterInstanceId, encounterInstanceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.TemplateId, encounterInstanceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.MonsterId, encounterInstanceId, StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }
        return null;
    }

    private static PlayerState? BuildAdvisorMonsterPlayerState(AdvisorRunSnapshot snap, SnapshotMonsterChoice choice)
    {
        if (choice.IsDayStartPlayerMirror && choice.EncounterTemplate != null)
        {
            return PlayerStateFactory.BuildDayStartMirrorBossPlayer(
                choice.EncounterTemplate,
                snap.DayStartMirrorSnapshotClone,
                snap.PlayerBoard,
                snap.Repo);
        }

        if (snap.Repo.MonstersById.TryGetValue(choice.MonsterId, out var coreMonster))
        {
            return BuildCleanMonsterPlayerState(snap.Repo, coreMonster);
        }

        return null;
    }

    private static string ComputeDynamicOpponentFingerprint(PlayerState opp)
    {
        var sb = new StringBuilder(160);
        sb.Append(opp.HealthMax).Append('|').Append(opp.Hero).Append('|');
        for (int i = 0; i < opp.Hand.Cards.Count; i++)
        {
            var c = opp.Hand.Cards[i];
            sb.Append(c.Template.Id).Append('@').Append((int)c.Tier).Append(':').Append(c.StartSlot);
            var enchs = c.GetAllEnchantments();
            if (enchs.Count > 0) sb.Append('#').Append(string.Join('+', enchs));
            sb.Append(',');
        }
        sb.Append('|');
        for (int i = 0; i < opp.Skills.Count; i++)
        {
            var s = opp.Skills[i];
            sb.Append(s.Template.Id).Append('@').Append((int)s.Tier).Append(',');
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private static string BuildMonsterSelectionKey(List<SnapshotMonsterChoice> choices)
    {
        var sb = new StringBuilder(96);
        for (int i = 0; i < choices.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(choices[i].EncounterInstanceId).Append(':').Append(choices[i].MonsterId);
            if (!string.IsNullOrEmpty(choices[i].DynamicOpponentFingerprint))
            {
                sb.Append('#').Append(choices[i].DynamicOpponentFingerprint);
            }
        }
        return sb.ToString();
    }

    private static Session? FindSessionForAccount(SessionStore? sessions, string accountId)
    {
        if (sessions == null || string.IsNullOrWhiteSpace(accountId))
            return null;

        if (Guid.TryParse(accountId, out var parsed))
        {
            return sessions.GetByAccount(parsed.ToString("N"))
                ?? sessions.GetByAccount(parsed.ToString("D"));
        }
        return sessions.GetByAccount(accountId);
    }

    private static string NormalizeAccountKey(string? accountId)
        => PlannerSessionStore.NormalizeAccountId(accountId);

    private static string ResolveCardNameZh(RunState.CardEntry entry, CoreCardTemplate? tpl, GameDataRepository repo)
    {
        if (tpl != null)
            return GhostBoardValidator.ResolveCardNameZh(tpl, repo);
        return !string.IsNullOrWhiteSpace(entry.CustomCardId)
            ? entry.CustomCardId!
            : entry.TemplateId.ToString("D");
    }

    private static string TierToZh(CardTier tier) => tier switch
    {
        CardTier.Silver => "白银",
        CardTier.Gold => "黄金",
        CardTier.Diamond => "钻石",
        CardTier.Legendary => "传奇",
        _ => "青铜",
    };

    // =========================================================================
    // 线程安全有界 LRU + TTL 缓存（第一层云服算力保护）
    // =========================================================================

    private sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
    {
        private sealed class NodeEntry
        {
            public required TKey Key { get; init; }
            public required TValue Value { get; set; }
            public required DateTime ExpiresAtUtc { get; set; }
        }

        private readonly int _capacity;
        private readonly TimeSpan _ttl;
        private readonly object _sync = new();
        private readonly Dictionary<TKey, LinkedListNode<NodeEntry>> _map;
        private readonly LinkedList<NodeEntry> _lru = new();

        public BoundedLruCache(int capacity, TimeSpan ttl)
        {
            _capacity = Math.Max(1, capacity);
            _ttl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromMinutes(5);
            _map = new Dictionary<TKey, LinkedListNode<NodeEntry>>(_capacity);
        }

        public int Count
        {
            get { lock (_sync) return _map.Count; }
        }

        public bool TryGet(TKey key, out TValue? value)
        {
            lock (_sync)
            {
                if (!_map.TryGetValue(key, out var node))
                {
                    value = default;
                    return false;
                }

                if (node.Value.ExpiresAtUtc <= DateTime.UtcNow)
                {
                    _lru.Remove(node);
                    _map.Remove(key);
                    value = default;
                    return false;
                }

                _lru.Remove(node);
                _lru.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        public void Set(TKey key, TValue value)
        {
            DateTime expires = DateTime.UtcNow.Add(_ttl);
            lock (_sync)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    existing.Value.Value = value;
                    existing.Value.ExpiresAtUtc = expires;
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    return;
                }

                var entry = new NodeEntry
                {
                    Key = key,
                    Value = value,
                    ExpiresAtUtc = expires,
                };
                var node = new LinkedListNode<NodeEntry>(entry);
                _lru.AddFirst(node);
                _map[key] = node;

                while (_map.Count > _capacity && _lru.Last != null)
                {
                    var tail = _lru.Last;
                    _lru.RemoveLast();
                    _map.Remove(tail.Value.Key);
                }
            }
        }

        public int PruneExpired()
        {
            DateTime now = DateTime.UtcNow;
            int removed = 0;
            lock (_sync)
            {
                var node = _lru.Last;
                while (node != null)
                {
                    var prev = node.Previous;
                    if (node.Value.ExpiresAtUtc <= now)
                    {
                        _lru.Remove(node);
                        _map.Remove(node.Value.Key);
                        removed++;
                    }
                    node = prev;
                }
            }
            return removed;
        }
    }
}
