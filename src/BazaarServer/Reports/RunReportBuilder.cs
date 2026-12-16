using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;

namespace BazaarServer.Reports;

// ── 复盘书统一 DTO（严格对齐 Wave 2 全栈冻结契约，统一 camelCase JSON）──────────

/// <summary>GET /api/runs/reports/mine 响应体。</summary>
public sealed class RunReportListResponse
{
    public List<RunReportListItemDto> Runs { get; init; } = new();
}

/// <summary>账号可复盘对局列表单行摘要。</summary>
public sealed class RunReportListItemDto
{
    public string RunId { get; init; } = "";
    public string Hero { get; init; } = "";
    public string HeroZh { get; init; } = "";
    public string PlayMode { get; init; } = "";
    public string ModeId { get; init; } = "standard";
    public string ModeZh { get; init; } = "标准模式";
    public int Day { get; init; }
    public int Victories { get; init; }
    public int Defeats { get; init; }
    public bool IsEnded { get; init; }
    public string EndedReason { get; init; } = "";
    public int DaysRecorded { get; init; }
    public DateTime SavedAt { get; init; }
}

/// <summary>本局生效的肉鸽突变词条摘要（供复盘书 JSON 与离线 HTML 展示真实中文名与效果描述）。</summary>
public sealed class RunReportMutatorDto
{
    public string Id { get; init; } = "";
    public string NameZh { get; init; } = "";
    public string DescZh { get; init; } = "";
    public bool IsPositive { get; init; } = true;
    public double ScoreMultiplierDelta { get; init; }
}

/// <summary>GET /api/runs/{runId}/report 整局完整复盘书载荷。</summary>
public sealed class RunReportDto
{
    public string RunId { get; init; } = "";
    public string Hero { get; init; } = "";
    public string HeroZh { get; init; } = "";
    public string PlayMode { get; init; } = "";
    public string ModeId { get; init; } = "standard";
    public string ModeZh { get; init; } = "标准模式";
    public string? PresetId { get; init; }
    public string? PresetZh { get; init; }
    public List<string>? MutatorIds { get; init; }
    public List<RunReportMutatorDto>? Mutators { get; init; }
    public int Victories { get; init; }
    public int Defeats { get; init; }
    public int MaxDay { get; init; }
    public bool IsEnded { get; init; }
    public string EndedReason { get; init; } = "";
    public DateTime SavedAt { get; init; }
    public bool LegacyFallback { get; init; }
    public List<RunReportDayDto> Days { get; init; } = new();
}

/// <summary>单场（某天 PvE 或 PvP）战斗复盘摘要，与 run_daily_reports.summary_json 同构。</summary>
public sealed class RunReportDayDto
{
    public int Day { get; init; }
    public string CombatType { get; init; } = "PVE"; // PVE | PVP
    public string Result { get; init; } = "win";     // win | lose | draw | unknown
    public int DurationMs { get; init; }
    public string OpponentName { get; init; } = "";
    public string OpponentHero { get; init; } = "";
    public int PlayerHpStart { get; init; }
    public int PlayerHpEnd { get; init; }
    public int OpponentHpStart { get; init; }
    public int OpponentHpEnd { get; init; }
    public RunReportBoardDto PlayerBoard { get; init; } = new();
    public RunReportBoardDto OpponentBoard { get; init; } = new();
    public string ShareCode { get; init; } = "";
    public string OpponentShareCode { get; init; } = "";
    public RunReportCurvesDto Curves { get; init; } = new();
    public RunReportSummaryStatsDto? SummaryStats { get; init; }
    public List<RunReportCardStatDto> CardStats { get; init; } = new();
    public List<RunReportSynergyEdgeDto> SynergyEdges { get; init; } = new();
}

/// <summary>单侧 10 格棋盘快照（同时兼容 Arena BoardSpec 字段结构，支持直接送去竞技场）。</summary>
public sealed class RunReportBoardDto
{
    public string Name { get; init; } = "";
    public string Hero { get; init; } = "Vanessa";
    public int Day { get; init; } = 1;
    public int Level { get; init; } = 1;
    public int HealthMax { get; init; } = GameDefaults.StartingHealth;
    public int UnlockedSlotsMask { get; init; } = 1023;
    public string? ShareCode { get; init; }
    public List<RunReportItemDto> Items { get; init; } = new();
    public List<RunReportSkillDto> Skills { get; init; } = new();
    public List<RunReportSocketEffectDto> SocketEffects { get; init; } = new();
}

/// <summary>10 格棋盘上的单张物品快照。</summary>
public sealed class RunReportItemDto
{
    public string InstanceId { get; init; } = "";
    public string TemplateId { get; init; } = "";
    public string Name { get; set; } = "";
    public string NameEn { get; init; } = "";
    public int Socket { get; init; }
    public string Size { get; init; } = "Small";
    public int Width { get; init; } = 1;
    public string Tier { get; init; } = "Bronze";
    public string? Enchantment { get; init; }
    public Dictionary<string, int> Attributes { get; init; } = new();
}

/// <summary>单张技能快照。</summary>
public sealed class RunReportSkillDto
{
    public string InstanceId { get; init; } = "";
    public string TemplateId { get; init; } = "";
    public string Name { get; set; } = "";
    public string NameEn { get; init; } = "";
    public string Tier { get; init; } = "Bronze";
    public Dictionary<string, int> Attributes { get; init; } = new();
}

/// <summary>槽位六边形特效节点（如炉灶 Heated、冰柜 Chilled 等）。</summary>
public sealed class RunReportSocketEffectDto
{
    public int Socket { get; init; }
    public string TemplateId { get; init; } = "";
    public string EffectType { get; init; } = "";
    public string Name { get; set; } = "";
    public string Tier { get; init; } = "Diamond";
}

/// <summary>0–60s 累计伤害与防御对比曲线（500ms 步长）。</summary>
public sealed class RunReportCurvesDto
{
    public int StepMs { get; init; } = CombatMetricsSink.BucketSizeMs;
    public double[] PlayerDamage { get; init; } = Array.Empty<double>();
    public double[] PlayerDefense { get; init; } = Array.Empty<double>();
    public double[] OpponentDamage { get; init; } = Array.Empty<double>();
    public double[] OpponentDefense { get; init; } = Array.Empty<double>();
    public double[]? PlayerDirectDamage { get; init; }
    public double[]? PlayerBurnDamage { get; init; }
    public double[]? PlayerPoisonDamage { get; init; }
    public double[]? PlayerShield { get; init; }
    public double[]? PlayerEffectiveHeal { get; init; }
}

/// <summary>双方战斗汇总与控制统计。</summary>
public sealed class RunReportSummaryStatsDto
{
    public double PlayerTotalDamage { get; init; }
    public double PlayerTotalDefense { get; init; }
    public double OpponentTotalDamage { get; init; }
    public double OpponentTotalDefense { get; init; }
    public RunReportControlDto PlayerControl { get; init; } = new();
    public RunReportControlDto OpponentControl { get; init; } = new();
}

/// <summary>单侧控制与节奏统计。</summary>
public sealed class RunReportControlDto
{
    public int SlowCount { get; init; }
    public long SlowMs { get; init; }
    public int FreezeCount { get; init; }
    public long FreezeMs { get; init; }
    public int HasteCount { get; init; }
    public long HasteMs { get; init; }
    public int ChargeCount { get; init; }
    public long ChargeMs { get; init; }
    public int FlyingChangeCount { get; init; }
    public int DestroyCount { get; init; }
}

/// <summary>单张卡牌的战斗统计数据。</summary>
public sealed class RunReportCardStatDto
{
    public string InstanceId { get; init; } = "";
    public string TemplateId { get; init; } = "";
    public string Name { get; set; } = "";
    public string Side { get; init; } = "player"; // player | opponent
    public bool IsSkill { get; init; }
    public int StartSlot { get; init; } = -1;
    public string? Tier { get; init; }
    public string? Enchantment { get; init; }
    public int? FirstCastMs { get; init; }
    public int CastCount { get; init; }
    public double Damage { get; init; }
    public double DirectDamage { get; init; }
    public double HpDamage { get; init; }
    public double Defense { get; init; }
    public double Shield { get; init; }
    public double Heal { get; init; }
    public double BurnApplied { get; init; }
    public double PoisonApplied { get; init; }
    public double RegenApplied { get; init; }
    public long HasteMs { get; init; }
    public long SlowMs { get; init; }
    public long FreezeMs { get; init; }
    public long ChargeMs { get; init; }
    public int DestroyCount { get; init; }
}

/// <summary>因果联动拓扑图边。</summary>
public sealed class RunReportSynergyEdgeDto
{
    public string SourceId { get; init; } = "";
    public string SourceName { get; set; } = "";
    public string SourceSide { get; init; } = "player";
    public string TargetId { get; init; } = "";
    public string TargetName { get; set; } = "";
    public string TargetSide { get; init; } = "player";
    public string EffectType { get; init; } = "";
    public int Count { get; init; }
    public double Value { get; init; }
    public long DurationMs { get; init; }
    public int FirstTimeMs { get; init; }
}

/// <summary>
/// 整局离线交互式 HTML 复盘书核心构建器：
/// 1. 零二次模拟：直接消费 <see cref="CombatMetricsSummary"/>（由 <see cref="CombatMetricsSink.ExtractSummaryFromCombatResult"/> 提取）归档每日紧凑摘要；
/// 2. 兼容生成可直接导入编排台与竞技场的 <c>BZR1:</c> 离线分享码；
/// 3. 优雅兼容历史老对局（无 <c>run_daily_reports</c> 时自动回退拼装 <c>run_ghosts</c> + 快照）；
/// 4. 输出 100% 零外链单文件巴扎暗金离线交互式 HTML（约 80–150 KB），支持 PC 鼠标与手机触控缩放拖拽、Canvas 曲线、SVG 因果拓扑与离线导出 PNG 长图。
/// </summary>
public static class RunReportBuilder
{
    public static readonly JsonSerializerOptions ReportJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions BlueprintEncodeJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] DisplayAttributeKeys =
    [
        "CooldownMax",
        "DamageAmount",
        "ShieldApplyAmount",
        "HealAmount",
        "BurnApplyAmount",
        "PoisonApplyAmount",
        "RegenApplyAmount",
        "CritChance",
        "AmmoMax",
        "Multicast",
        "Lifesteal",
        "Flying",
        "Tiny",
        "DestroyImmunity",
    ];

    private static readonly HashSet<string> DerivedGhostAttrKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ammo",
        "BuyPrice",
        "QuestCompletedCount",
    };

    // ── 1. 战后零二次模拟每日摘要构造（由 RunEngine 战斗结算调用）─────────────────

    /// <summary>
    /// 从正式战斗已产出的 <see cref="CombatMetricsSummary"/> 与双方开战盘面构建单场复盘摘要，严格零二次模拟。
    /// </summary>
    public static RunReportDayDto BuildDailyRecord(
        CombatMetricsSummary summary,
        PlayerState selfCore,
        PlayerState oppCore,
        GameDataRepository repo,
        ServerModHost? modHost,
        int day,
        string combatType,
        string resultText,
        string opponentName,
        string opponentHero,
        bool playerIsSimSide2,
        int? playerHpStartOverride = null,
        int? opponentHpStartOverride = null,
        int masterSeed = 0,
        IReadOnlyList<string>? selectedModIds = null,
        string? creatorUsername = null,
        string? runId = null,
        RunContentSelection? contentSelection = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(selfCore);
        ArgumentNullException.ThrowIfNull(oppCore);
        ArgumentNullException.ThrowIfNull(repo);

        int safeDay = Math.Max(1, day);
        string normCombatType = string.IsNullOrWhiteSpace(combatType) ? "PVE" : combatType.Trim().ToUpperInvariant();
        string normResult = string.IsNullOrWhiteSpace(resultText) ? "win" : resultText.Trim().ToLowerInvariant();
        int effectiveSeed = masterSeed != 0 ? masterSeed : ComputeStableSeed(runId, safeDay, normCombatType);

        var playerSideMetrics = playerIsSimSide2 ? summary.Player2 : summary.Player1;
        var oppSideMetrics = playerIsSimSide2 ? summary.Player1 : summary.Player2;

        int playerHpStart = playerHpStartOverride is > 0
            ? playerHpStartOverride.Value
            : (playerIsSimSide2 ? summary.Player2InitialMaxHp : summary.Player1InitialMaxHp);
        if (playerHpStart <= 0) playerHpStart = Math.Max(1, selfCore.HealthMax);

        int oppHpStart = opponentHpStartOverride is > 0
            ? opponentHpStartOverride.Value
            : (playerIsSimSide2 ? summary.Player1InitialMaxHp : summary.Player2InitialMaxHp);
        if (oppHpStart <= 0) oppHpStart = Math.Max(1, oppCore.HealthMax);

        int playerHpEnd = Math.Max(0, playerIsSimSide2 ? summary.Player2RemainingHp : summary.Player1RemainingHp);
        int oppHpEnd = Math.Max(0, playerIsSimSide2 ? summary.Player1RemainingHp : summary.Player2RemainingHp);

        string safeSelfName = string.IsNullOrWhiteSpace(creatorUsername)
            ? (string.IsNullOrWhiteSpace(selfCore.DisplayName) ? "我方" : selfCore.DisplayName)
            : AccountStore.SanitizeDisplayText(creatorUsername, 32);
        string safeOppName = string.IsNullOrWhiteSpace(opponentName)
            ? (string.IsNullOrWhiteSpace(oppCore.DisplayName) ? "未知对手" : oppCore.DisplayName)
            : AccountStore.SanitizeDisplayText(opponentName, 40);

        string selfHero = string.IsNullOrWhiteSpace(selfCore.Hero) ? "Vanessa" : selfCore.Hero;
        string effOppHero = !string.IsNullOrWhiteSpace(opponentHero)
            ? opponentHero
            : (string.IsNullOrWhiteSpace(oppCore.Hero) ? "Common" : oppCore.Hero);

        var effSelection = contentSelection ?? RunContentSelection.FromModIds(selectedModIds);
        string playerShareCode = TryEncodePlayerStateToShareCode(
            selfCore,
            repo,
            modHost,
            safeDay,
            effectiveSeed,
            selectedModIds,
            safeSelfName,
            $"D{safeDay} {PlannerCatalogConstants.GetHeroNameZh(selfHero)} 复盘阵容",
            effSelection);

        string opponentShareCode = TryEncodePlayerStateToShareCode(
            oppCore,
            repo,
            modHost,
            safeDay,
            effectiveSeed,
            selectedModIds,
            safeOppName,
            $"D{safeDay} {safeOppName}",
            effSelection);

        var playerBoard = CaptureBoardSnapshot(selfCore, repo, safeDay, safeSelfName, selfHero, playerHpStart, playerShareCode);
        var opponentBoard = CaptureBoardSnapshot(oppCore, repo, safeDay, safeOppName, effOppHero, oppHpStart, opponentShareCode);

        // 建立卡实例 ID -> (中文名, 规范实例 ID) 映射，兼容同步 PvP 的 opp_ 前缀翻转
        var cardLookup = BuildCardNameLookup(playerBoard, opponentBoard, repo);

        int stepMs = summary.BucketSizeMs > 0 ? summary.BucketSizeMs : CombatMetricsSink.BucketSizeMs;
        int activeBuckets = ComputeTrimmedBucketCount(summary.DurationMs, stepMs, playerSideMetrics, oppSideMetrics);

        var curves = new RunReportCurvesDto
        {
            StepMs = stepMs,
            PlayerDamage = SliceCurve(playerSideMetrics.TotalDamageCurve, activeBuckets),
            PlayerDefense = SliceCurve(playerSideMetrics.TotalDefenseCurve, activeBuckets),
            OpponentDamage = SliceCurve(oppSideMetrics.TotalDamageCurve, activeBuckets),
            OpponentDefense = SliceCurve(oppSideMetrics.TotalDefenseCurve, activeBuckets),
            PlayerDirectDamage = SliceCurve(playerSideMetrics.DirectDamageCurve, activeBuckets),
            PlayerBurnDamage = SliceCurve(playerSideMetrics.BurnDamageCurve, activeBuckets),
            PlayerPoisonDamage = SliceCurve(playerSideMetrics.PoisonDamageCurve, activeBuckets),
            PlayerShield = SliceCurve(playerSideMetrics.ShieldCurve, activeBuckets),
            PlayerEffectiveHeal = SliceCurve(playerSideMetrics.EffectiveHealCurve, activeBuckets),
        };

        var summaryStats = new RunReportSummaryStatsDto
        {
            PlayerTotalDamage = Math.Round(playerSideMetrics.TotalDamage, 1),
            PlayerTotalDefense = Math.Round(playerSideMetrics.TotalDefense, 1),
            OpponentTotalDamage = Math.Round(oppSideMetrics.TotalDamage, 1),
            OpponentTotalDefense = Math.Round(oppSideMetrics.TotalDefense, 1),
            PlayerControl = MapControl(playerSideMetrics.Control),
            OpponentControl = MapControl(oppSideMetrics.Control),
        };

        int playerSimSide = playerIsSimSide2 ? 1 : 0;
        var cardStats = new List<RunReportCardStatDto>(summary.Cards.Count);
        foreach (var c in summary.Cards)
        {
            bool isPlayer = c.SideIndex == playerSimSide;
            string sideTag = isPlayer ? "player" : "opponent";
            var resolved = ResolveCardIdentity(c.InstanceId, c.TemplateId, c.CardName, isPlayer, cardLookup, repo);
            double totalDef = Math.Round(c.ShieldGained + c.HealthMaxGain + c.EffectiveHeal + c.EffectiveLifesteal, 1);

            cardStats.Add(new RunReportCardStatDto
            {
                InstanceId = resolved.NormalizedInstanceId,
                TemplateId = !string.IsNullOrEmpty(c.TemplateId) ? c.TemplateId : resolved.TemplateId,
                Name = resolved.DisplayName,
                Side = sideTag,
                IsSkill = c.IsSkill,
                StartSlot = c.StartSlot,
                Tier = c.Tier,
                Enchantment = c.Enchantment,
                FirstCastMs = c.FirstCastMs,
                CastCount = c.CastCount,
                Damage = Math.Round(c.DirectDamage, 1),
                DirectDamage = Math.Round(c.DirectDamage, 1),
                HpDamage = Math.Round(c.HpDamage, 1),
                Defense = totalDef,
                Shield = Math.Round(c.ShieldGained, 1),
                Heal = Math.Round(c.EffectiveHeal + c.EffectiveLifesteal, 1),
                BurnApplied = Math.Round(c.BurnApplied, 1),
                PoisonApplied = Math.Round(c.PoisonApplied, 1),
                RegenApplied = Math.Round(c.RegenApplied, 1),
                HasteMs = c.HasteMs,
                SlowMs = c.SlowMs,
                FreezeMs = c.FreezeMs,
                ChargeMs = c.ChargeMs,
                DestroyCount = c.DestroyCount,
            });
        }

        // 因果联动边：按频次/时长排序，单场保留最多 120 条核心边控制单文件体积
        var synergyEdges = new List<RunReportSynergyEdgeDto>(Math.Min(summary.CausalEdges.Count, 120));
        int edgeLimit = Math.Min(summary.CausalEdges.Count, 120);
        for (int i = 0; i < edgeLimit; i++)
        {
            var e = summary.CausalEdges[i];
            bool srcIsPlayer = e.SourceSide == playerSimSide;
            bool tgtIsPlayer = e.TargetSide == playerSimSide;
            var srcResolved = ResolveCardIdentity(e.SourceCardId, null, e.SourceCardName, srcIsPlayer, cardLookup, repo);
            var tgtResolved = ResolveCardIdentity(e.TargetCardId, null, e.TargetCardName, tgtIsPlayer, cardLookup, repo);

            synergyEdges.Add(new RunReportSynergyEdgeDto
            {
                SourceId = srcResolved.NormalizedInstanceId,
                SourceName = srcResolved.DisplayName,
                SourceSide = srcIsPlayer ? "player" : "opponent",
                TargetId = tgtResolved.NormalizedInstanceId,
                TargetName = tgtResolved.DisplayName,
                TargetSide = tgtIsPlayer ? "player" : "opponent",
                EffectType = e.EffectType.ToString(),
                Count = e.Count,
                Value = Math.Round(e.TotalValue, 1),
                DurationMs = e.TotalDurationMs,
                FirstTimeMs = e.FirstTimeMs,
            });
        }

        return new RunReportDayDto
        {
            Day = safeDay,
            CombatType = normCombatType,
            Result = normResult,
            DurationMs = Math.Max(0, summary.DurationMs),
            OpponentName = safeOppName,
            OpponentHero = effOppHero,
            PlayerHpStart = playerHpStart,
            PlayerHpEnd = playerHpEnd,
            OpponentHpStart = oppHpStart,
            OpponentHpEnd = oppHpEnd,
            PlayerBoard = playerBoard,
            OpponentBoard = opponentBoard,
            ShareCode = playerShareCode,
            OpponentShareCode = opponentShareCode,
            Curves = curves,
            SummaryStats = summaryStats,
            CardStats = cardStats,
            SynergyEdges = synergyEdges,
        };
    }

    /// <summary>将单场复盘摘要序列化为紧凑 JSON，供异步写入 run_daily_reports。</summary>
    public static string SerializeDailyRecord(RunReportDayDto dayReport)
        => JsonSerializer.Serialize(dayReport, ReportJsonOpts);

    // ── 2. 整局复盘书聚合（含老对局 run_ghosts 兼容回退）─────────────────────────

    /// <summary>将模式键（snake_case 或枚举名）统一映射为三端一致的中文玩法模式名。</summary>
    public static string ResolveModeNameZh(string? modeId)
    {
        if (string.IsNullOrWhiteSpace(modeId))
            return "标准模式";
        return modeId.Trim().ToLowerInvariant().Replace("-", "_") switch
        {
            "standard" => "标准模式",
            "endless_tower" or "endlesstower" => "无尽爬塔",
            "cross_hero" or "cross_hero_mayhem" or "crossheromayhem" => "跨职业大乱斗",
            "mutator" or "mutator_challenge" or "mutatorchallenge" => "肉鸽词条挑战",
            "daily" or "daily_challenge" or "dailychallenge" => "每日同种子挑战",
            "boss_rush" or "bossrush" => "Boss 车轮战",
            "sandbox" or "sandbox_lab" or "sandboxlab" => "沙盒构筑实验室",
            _ => modeId.Trim(),
        };
    }

    /// <summary>将规则预设枚举统一映射为三端一致的中文预设名。</summary>
    public static string ResolvePresetNameZh(EGameModePreset preset) => preset switch
    {
        EGameModePreset.EnhancedFun => "爽玩增强",
        EGameModePreset.ExtremeRoguelike => "极限肉鸽",
        EGameModePreset.Custom => "自定义",
        _ => "经典官方",
    };

    /// <summary>将词条 ID 列表映射为包含中文名与效果描述的词条明细（支持内置 14 条与隔离 Mod 自定义词条）。</summary>
    public static List<RunReportMutatorDto> ResolveMutatorDetails(
        IEnumerable<string>? mutatorIds,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        var list = new List<RunReportMutatorDto>();
        if (mutatorIds == null)
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawId in mutatorIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                continue;
            string id = rawId.Trim();
            if (!seen.Add(id))
                continue;
            var meta = MutatorCatalog.TryGet(id, extraMutators)
                ?? (extraMutators != null ? MutatorCatalog.TryGet(id, extraMutators: null) : null);
            string nameZh = meta != null && !string.IsNullOrWhiteSpace(meta.NameZh) ? meta.NameZh.Trim() : id;
            list.Add(new RunReportMutatorDto
            {
                Id = meta?.Id ?? id,
                NameZh = nameZh,
                DescZh = meta?.DescZh?.Trim() ?? "",
                IsPositive = meta?.IsPositive ?? true,
                ScoreMultiplierDelta = meta?.ScoreMultiplierDelta ?? 0.0,
            });
        }
        return list;
    }

    /// <summary>将持久化列表行转换为 GET /api/runs/reports/mine 响应 DTO。</summary>
    public static RunReportListResponse BuildRunListResponse(IReadOnlyList<Persistence.ReportRunSummaryRow> rows)
    {
        var items = new List<RunReportListItemDto>(rows.Count);
        foreach (var row in rows)
        {
            string heroId = row.Hero == EHero.Common ? "Vanessa" : row.Hero.ToString();
            string modeId = string.IsNullOrWhiteSpace(row.ModeId) ? "standard" : row.ModeId;
            items.Add(new RunReportListItemDto
            {
                RunId = row.RunId,
                Hero = heroId,
                HeroZh = PlannerCatalogConstants.GetHeroNameZh(heroId),
                PlayMode = row.PlayMode.ToString(),
                ModeId = modeId,
                ModeZh = ResolveModeNameZh(modeId),
                Day = (int)Math.Max(1u, row.Day),
                Victories = (int)row.Victories,
                Defeats = (int)row.Defeats,
                IsEnded = row.IsEnded,
                EndedReason = row.EndedReason,
                DaysRecorded = row.DaysRecorded,
                SavedAt = row.SavedAtUtc,
            });
        }
        return new RunReportListResponse { Runs = items };
    }

    /// <summary>
    /// 读取并拼装指定对局的完整复盘书数据；
    /// 优先读取 run_daily_reports 全部战斗归档，若为迁移前历史老局则优雅回退拼装 run_ghosts 与快照盘面。
    /// </summary>
    public static RunReportDto BuildRunReport(
        Persistence.RunRow runRow,
        Persistence db,
        ServerModHost modHost)
    {
        ArgumentNullException.ThrowIfNull(runRow);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(modHost);

        var repo = modHost.ActiveRepository;
        var dailyRows = db.LoadRunDailyReports(runRow.RunId);
        var days = new List<RunReportDayDto>(dailyRows.Count);
        bool legacyFallback = false;

        foreach (var dr in dailyRows)
        {
            if (string.IsNullOrWhiteSpace(dr.SummaryJson))
                continue;
            try
            {
                var parsed = JsonSerializer.Deserialize<RunReportDayDto>(dr.SummaryJson, ReportJsonOpts);
                if (parsed != null)
                {
                    EnrichDayDisplayNames(parsed, repo);
                    days.Add(parsed);
                }
            }
            catch
            {
                // 单条坏 JSON 容错跳过，避免整本复盘书打不开
            }
        }

        if (days.Count == 0)
        {
            var fallbackDays = BuildLegacyFallbackDays(runRow, db, modHost);
            if (fallbackDays.Count > 0)
            {
                legacyFallback = true;
                days.AddRange(fallbackDays);
            }
        }

        string heroId = runRow.Hero == EHero.Common ? "Vanessa" : runRow.Hero.ToString();
        bool isEnded = runRow.IsEnded || Persistence.IsTerminalState(runRow.State);
        string endedReason = runRow.EndedReason;
        if (isEnded && string.IsNullOrWhiteSpace(endedReason))
        {
            endedReason = runRow.State switch
            {
                ERunState.EndRunVictory => "victory",
                ERunState.EndRunDefeat => "defeat",
                ERunState.Shutdown => "shutdown",
                _ => "ended",
            };
        }

        int maxDay = Math.Max((int)runRow.Day, days.Count > 0 ? days.Max(d => d.Day) : 1);

        // 从轻量快照头提取本局锁定的规则预设、特殊模式与肉鸽词条，统一映射真实中文名
        CustomRunRuleSet? runRules = null;
        if (!string.IsNullOrWhiteSpace(runRow.Snapshot) && runRow.Snapshot.TrimStart().StartsWith('{'))
        {
            try
            {
                if (RunSnapshotSerializer.TryReadHeader(runRow.Snapshot, null, out var header) && header?.CustomRules != null)
                    runRules = header.CustomRules;
            }
            catch
            {
                // 精简占位快照或历史格式头解析失败时安全回退
            }
        }

        string modeId = string.IsNullOrWhiteSpace(runRow.ModeId) ? "standard" : runRow.ModeId;
        if (string.Equals(modeId, "standard", StringComparison.OrdinalIgnoreCase)
            && runRules != null
            && runRules.SpecialModeId != ESpecialModeId.Standard)
        {
            modeId = Persistence.ResolveModeKey(runRules.SpecialModeId);
        }

        string modeZh = ResolveModeNameZh(modeId);
        if (runRules != null && !string.IsNullOrWhiteSpace(runRules.CustomModeId))
        {
            try
            {
                string cmId = runRules.CustomModeId.Trim();
                var effReg = modHost.ResolveEffectiveRegistryForMods(RunContentSelection.FromRules(runRules));
                var cm = effReg.GetCustomMode(cmId) ?? modHost.ResolveActiveCustomMode(cmId);
                if (cm != null && !string.IsNullOrWhiteSpace(cm.NameZh))
                    modeZh = cm.NameZh.Trim();
            }
            catch
            {
                // 自定义模式元数据解析异常时保留默认模式中文名
            }
        }

        string? presetId = runRules != null ? runRules.PresetId.ToString() : null;
        string? presetZh = runRules != null ? ResolvePresetNameZh(runRules.PresetId) : null;
        List<string>? mutatorIds = null;
        List<RunReportMutatorDto>? mutators = null;
        if (runRules != null && runRules.MutatorIds is { Count: > 0 })
        {
            IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null;
            try
            {
                var avail = modHost.GetAllAvailableMutators(RunContentSelection.FromRules(runRules));
                if (avail.Count > 0)
                    extraMutators = avail.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                // Mod 词条元数据查询异常时回退内置 MutatorCatalog
            }

            var resolvedMutators = ResolveMutatorDetails(runRules.MutatorIds, extraMutators);
            if (resolvedMutators.Count > 0)
            {
                mutators = resolvedMutators;
                mutatorIds = resolvedMutators.Select(m => m.Id).ToList();
            }
        }

        return new RunReportDto
        {
            RunId = runRow.RunId,
            Hero = heroId,
            HeroZh = PlannerCatalogConstants.GetHeroNameZh(heroId),
            PlayMode = runRow.PlayMode.ToString(),
            ModeId = modeId,
            ModeZh = modeZh,
            PresetId = presetId,
            PresetZh = presetZh,
            MutatorIds = mutatorIds,
            Mutators = mutators,
            Victories = (int)runRow.Victories,
            Defeats = (int)runRow.Defeats,
            MaxDay = maxDay,
            IsEnded = isEnded,
            EndedReason = endedReason,
            SavedAt = runRow.SavedAt,
            LegacyFallback = legacyFallback,
            Days = days,
        };
    }

    // ── 3. 单文件零外链离线交互式 HTML 复盘书生成器 ─────────────────────────────

    /// <summary>
    /// 渲染 100% 单文件零外链离线交互式 HTML 复盘书（手写巴扎暗金风格 + 原生 Canvas 折线图 + 可缩放拖拽 SVG 因果拓扑 + 离线 PNG 长图导出）。
    /// </summary>
    public static string RenderStandaloneHtml(RunReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        string heroZh = string.IsNullOrWhiteSpace(report.HeroZh)
            ? PlannerCatalogConstants.GetHeroNameZh(report.Hero)
            : report.HeroZh;
        string titleText = $"《大巴扎》整局复盘书 · {heroZh} · {report.Victories}胜{report.Defeats}负 · D{report.MaxDay}";
        string safeTitle = WebUtility.HtmlEncode(titleText);
        string safeJson = SerializeSafeEmbeddedJson(report);

        return HtmlTemplate
            .Replace("__REPORT_TITLE__", safeTitle, StringComparison.Ordinal)
            .Replace("__REPORT_JSON__", safeJson, StringComparison.Ordinal);
    }

    /// <summary>严格转义内嵌到 &lt;script&gt; 块中的 JSON 字符串，杜绝 &lt;/script&gt; 提前闭合与 XSS 注入。</summary>
    public static string SerializeSafeEmbeddedJson<T>(T value)
    {
        string raw = JsonSerializer.Serialize(value, ReportJsonOpts);
        return raw
            .Replace("<", "\\u003c", StringComparison.Ordinal)
            .Replace(">", "\\u003e", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal)
            .Replace("\u2028", "\\u2028", StringComparison.Ordinal)
            .Replace("\u2029", "\\u2029", StringComparison.Ordinal);
    }

    // ── 内部辅助：棋盘快照、老局回退、BZR1 分享码编码 ────────────────────────────

    private static RunReportBoardDto CaptureBoardSnapshot(
        PlayerState ps,
        GameDataRepository repo,
        int day,
        string boardName,
        string hero,
        int hpMax,
        string shareCode)
    {
        var items = new List<RunReportItemDto>(ps.Hand.Cards.Count);
        foreach (var card in ps.Hand.Cards.OrderBy(c => c.StartSlot).ThenBy(c => c.InstanceId, StringComparer.Ordinal))
        {
            var tpl = card.Template;
            string nameZh = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
            string nameEn = !string.IsNullOrWhiteSpace(tpl.DisplayTitle) ? tpl.DisplayTitle : tpl.InternalName;
            items.Add(new RunReportItemDto
            {
                InstanceId = card.InstanceId,
                TemplateId = tpl.Id,
                Name = nameZh,
                NameEn = nameEn ?? "",
                Socket = Math.Clamp(card.StartSlot, 0, 9),
                Size = card.EffectiveSize.ToString(),
                Width = Math.Clamp(card.SlotWidth, 1, 3),
                Tier = card.Tier.ToString(),
                Enchantment = string.IsNullOrWhiteSpace(card.Enchantment) ? null : card.Enchantment,
                Attributes = ExtractCoreCardAttributes(card),
            });
        }

        var skills = new List<RunReportSkillDto>(ps.Skills.Count);
        foreach (var sk in ps.Skills)
        {
            var tpl = sk.Template;
            string nameZh = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
            string nameEn = !string.IsNullOrWhiteSpace(tpl.DisplayTitle) ? tpl.DisplayTitle : tpl.InternalName;
            skills.Add(new RunReportSkillDto
            {
                InstanceId = sk.InstanceId,
                TemplateId = tpl.Id,
                Name = nameZh,
                NameEn = nameEn ?? "",
                Tier = sk.Tier.ToString(),
                Attributes = ExtractCoreCardAttributes(sk),
            });
        }

        var socketEffects = new List<RunReportSocketEffectDto>(ps.SocketEffects.Count);
        foreach (var se in ps.SocketEffects.OrderBy(c => c.StartSlot))
        {
            var tpl = se.Template;
            socketEffects.Add(new RunReportSocketEffectDto
            {
                Socket = Math.Clamp(se.StartSlot, 0, 9),
                TemplateId = tpl.Id,
                EffectType = ResolveSocketEffectType(tpl.Id, tpl),
                Name = GhostBoardValidator.ResolveCardNameZh(tpl, repo),
                Tier = se.Tier.ToString(),
            });
        }

        return new RunReportBoardDto
        {
            Name = boardName,
            Hero = string.IsNullOrWhiteSpace(hero) ? "Vanessa" : hero,
            Day = day,
            Level = Math.Max(1, ps.Level),
            HealthMax = Math.Max(1, hpMax),
            UnlockedSlotsMask = ps.Hand.UnlockedMask > 0 ? ps.Hand.UnlockedMask : 1023,
            ShareCode = string.IsNullOrWhiteSpace(shareCode) ? null : shareCode,
            Items = items,
            Skills = skills,
            SocketEffects = socketEffects,
        };
    }

    private static Dictionary<string, int> ExtractCoreCardAttributes(CardInstance card)
    {
        var attrs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string key in DisplayAttributeKeys)
        {
            bool hasKey = card.BaseAttributes.ContainsKey(key)
                || card.PermanentAdd.ContainsKey(key)
                || card.PermanentMult.ContainsKey(key)
                || card.AuraAdd.ContainsKey(key)
                || card.EnchantmentBaseAttributes.ContainsKey(key);
            if (!hasKey && key != "CooldownMax")
                continue;

            double val = card.GetAttribute(key);
            if (!double.IsFinite(val))
                continue;

            int rounded = (int)Math.Round(val);
            if (rounded > 0)
                attrs[key] = rounded;
        }
        return attrs;
    }

    private static string ResolveSocketEffectType(string? templateId, CardTemplate? tpl)
    {
        if (!string.IsNullOrWhiteSpace(templateId))
        {
            if (string.Equals(templateId, PvpGhostPool.JulesStoveSocketEffectId, StringComparison.OrdinalIgnoreCase))
                return "Heated";
            if (string.Equals(templateId, PvpGhostPool.JulesCoolerSocketEffectId, StringComparison.OrdinalIgnoreCase))
                return "Chilled";
        }

        string hint = $"{tpl?.InternalName} {tpl?.DisplayTitle}";
        if (hint.Contains("Stove", StringComparison.OrdinalIgnoreCase) ||
            hint.Contains("Heat", StringComparison.OrdinalIgnoreCase) ||
            hint.Contains("Oven", StringComparison.OrdinalIgnoreCase))
        {
            return "Heated";
        }
        if (hint.Contains("Cooler", StringComparison.OrdinalIgnoreCase) ||
            hint.Contains("Chill", StringComparison.OrdinalIgnoreCase) ||
            hint.Contains("Ice", StringComparison.OrdinalIgnoreCase) ||
            hint.Contains("Freez", StringComparison.OrdinalIgnoreCase))
        {
            return "Chilled";
        }

        string fallback = tpl?.InternalName?.Trim() ?? "";
        return string.IsNullOrEmpty(fallback) ? "SocketEffect" : fallback;
    }

    /// <summary>
    /// 将单侧 <see cref="PlayerState"/> 编码为标准 <c>BZR1:</c> 离线分享码（可直接被编排台与竞技场导入）。
    /// </summary>
    public static string TryEncodePlayerStateToShareCode(
        PlayerState ps,
        GameDataRepository repo,
        ServerModHost? modHost,
        int day,
        int masterSeed,
        IReadOnlyList<string>? selectedModIds,
        string? creatorUsername,
        string? title,
        RunContentSelection? contentSelection = null)
    {
        try
        {
            if (ps == null || ps.Hand.Cards.Count == 0)
                return "";

            int clampedDay = Math.Clamp(day, 1, PlannerCatalogConstants.MaxLineupDays);
            string hero = PlannerCatalogConstants.NormalizeHeroId(ps.Hero) ?? "Vanessa";
            int safeSeed = masterSeed != 0 ? masterSeed : ComputeStableSeed(ps.PlayerId, clampedDay, hero);

            var ghostItems = new List<PvpGhostPool.GhostItem>(ps.Hand.Cards.Count);
            foreach (var c in ps.Hand.Cards.OrderBy(x => x.StartSlot))
            {
                var tpl = c.Template;
                var (permAttrs, permAdd, permMult) = ExtractSafeGhostAttributes(c);
                ghostItems.Add(new PvpGhostPool.GhostItem
                {
                    Slot = Math.Clamp(c.StartSlot, 0, 9),
                    Width = Math.Clamp(c.SlotWidth, 1, 3),
                    TemplateId = tpl.Id,
                    InternalName = tpl.InternalName ?? "",
                    ZhName = GhostBoardValidator.ResolveCardNameZh(tpl, repo),
                    Tier = c.Tier.ToString(),
                    Enchantment = string.IsNullOrWhiteSpace(c.Enchantment) ? null : c.Enchantment,
                    PermanentAttributes = permAttrs,
                    PermanentAdd = permAdd,
                    PermanentMult = permMult,
                    CompletedQuests = c.CompletedQuests.Count > 0 ? c.CompletedQuests.ToList() : null,
                    QuestProgress = c.QuestProgress.Count > 0
                        ? new Dictionary<string, double>(c.QuestProgress, StringComparer.OrdinalIgnoreCase)
                        : null,
                    ExtraTags = c.ExtraTags.Count > 0 ? c.ExtraTags.ToList() : null,
                });
            }

            var ghostSkills = new List<PvpGhostPool.GhostSkill>(ps.Skills.Count);
            foreach (var sk in ps.Skills)
            {
                var tpl = sk.Template;
                var (permAttrs, permAdd, permMult) = ExtractSafeGhostAttributes(sk);
                ghostSkills.Add(new PvpGhostPool.GhostSkill
                {
                    TemplateId = tpl.Id,
                    InternalName = tpl.InternalName ?? "",
                    ZhName = GhostBoardValidator.ResolveCardNameZh(tpl, repo),
                    Tier = sk.Tier.ToString(),
                    PermanentAttributes = permAttrs.Count > 0 ? permAttrs : null,
                    PermanentAdd = permAdd,
                    PermanentMult = permMult,
                    ExtraTags = sk.ExtraTags.Count > 0 ? sk.ExtraTags.ToList() : null,
                });
            }

            var ghostSockets = new List<PvpGhostPool.GhostSocketEffect>(ps.SocketEffects.Count);
            foreach (var se in ps.SocketEffects.OrderBy(x => x.StartSlot))
            {
                var (permAttrs, _, _) = ExtractSafeGhostAttributes(se);
                ghostSockets.Add(new PvpGhostPool.GhostSocketEffect
                {
                    Slot = Math.Clamp(se.StartSlot, 0, 9),
                    TemplateId = se.Template.Id,
                    Tier = se.Tier.ToString(),
                    Enchantment = string.IsNullOrWhiteSpace(se.Enchantment) ? null : se.Enchantment,
                    PermanentAttributes = permAttrs.Count > 0 ? permAttrs : null,
                });
            }

            var board = new PvpGhostPool.GhostBoard
            {
                BoardId = $"report_d{clampedDay}",
                Day = clampedDay,
                Hero = hero,
                Level = Math.Clamp(ps.Level, PlannerCatalogConstants.LevelMin, PlannerCatalogConstants.LevelMax),
                HealthMax = Math.Clamp(ps.HealthMax, PlannerCatalogConstants.HealthMin, PlannerCatalogConstants.HealthMax),
                HealthRegen = Math.Clamp((int)Math.Round(ps.GetAttribute("HealthRegen")), 0, PlannerCatalogConstants.HealthRegenMax),
                Shield = Math.Clamp(ps.InitialCombatShield, 0, PlannerCatalogConstants.ShieldMax),
                Gold = Math.Clamp(ps.Gold, 0, PlannerCatalogConstants.GoldMax),
                Income = Math.Clamp(ps.Income, 0, PlannerCatalogConstants.IncomeMax),
                CritChance = Math.Clamp((int)Math.Round(ps.GetAttribute("CritChance")), 0, 100),
                PercentDamageReduction = Math.Clamp((int)Math.Round(ps.GetAttribute("PercentDamageReduction")), 0, 100),
                Prestige = Math.Clamp(ps.Prestige, 0, PlannerCatalogConstants.PrestigeMax),
                Wins = Math.Clamp(ps.Wins, 0, PlannerCatalogConstants.WinsLossesMax),
                Losses = Math.Clamp(ps.Losses, 0, PlannerCatalogConstants.WinsLossesMax),
                UnlockedSlotsMask = ps.Hand.UnlockedMask > 0 ? ps.Hand.UnlockedMask : 1023,
                DisplayName = AccountStore.SanitizeDisplayText(creatorUsername, PlannerCatalogConstants.MaxDisplayName),
                Items = ghostItems,
                Skills = ghostSkills,
                SocketEffects = ghostSockets.Count > 0 ? ghostSockets : null,
            };

            return EncodeGhostBoardToShareCode(board, clampedDay, safeSeed, selectedModIds, modHost, repo, creatorUsername, title, contentSelection);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>将单个 <see cref="PvpGhostPool.GhostBoard"/> 编码为标准 <c>BZR1:</c> 离线分享码。</summary>
    public static string EncodeGhostBoardToShareCode(
        PvpGhostPool.GhostBoard board,
        int day,
        int masterSeed,
        IReadOnlyList<string>? selectedModIds,
        ServerModHost? modHost,
        GameDataRepository? repo,
        string? creatorUsername,
        string? title,
        RunContentSelection? contentSelection = null)
    {
        try
        {
            if (board == null)
                return "";

            int clampedDay = Math.Clamp(day, 1, PlannerCatalogConstants.MaxLineupDays);
            string hero = PlannerCatalogConstants.NormalizeHeroId(board.Hero) ?? "Vanessa";
            int safeSeed = masterSeed != 0 ? masterSeed : ComputeStableSeed(board.BoardId, clampedDay, hero);
            string seedText = DailyChallengeSeedGenerator.FormatSeedCode(safeSeed);

            var effSelection = contentSelection ?? RunContentSelection.FromModIds(selectedModIds);
            var modEnv = PlannerCatalogConstants.BuildModEnvironmentSpec(effSelection, modHost, repo);
            var pkg = new RunBlueprintPackage
            {
                SchemaVersion = 1,
                SeedAlgoVersion = SeedAlgo.Current,
                ExportScope = "events_and_ghosts",
                Title = AccountStore.SanitizeDisplayText(title, PlannerCatalogConstants.MaxLineupName),
                CreatorUsername = AccountStore.SanitizeDisplayText(creatorUsername, 40),
                CreatedAtUtc = DateTime.UtcNow,
                Hero = hero,
                MasterSeed = safeSeed,
                SeedText = seedText,
                IncludeRules = false,
                ModEnvironment = modEnv,
                DayGhosts = new Dictionary<int, PvpGhostPool.GhostBoard>
                {
                    [clampedDay] = board,
                },
            };

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(pkg, BlueprintEncodeJsonOpts);
            byte[] gz = CompressGzip(jsonBytes);
            string code = "BZR1:" + Base64UrlEncode(gz);
            return code.Length <= RunBlueprintService.MaxOfflineCodeChars ? code : "";
        }
        catch
        {
            return "";
        }
    }

    private static (Dictionary<string, int> PermAttrs, Dictionary<string, double>? PermAdd, Dictionary<string, double>? PermMult)
        ExtractSafeGhostAttributes(CardInstance core)
    {
        var perm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, double>? permAdd = null;
        Dictionary<string, double>? permMult = null;

        var keys = new HashSet<string>(core.PermanentAdd.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string mk in core.PermanentMult.Keys)
            keys.Add(mk);

        foreach (string key in keys)
        {
            if (DerivedGhostAttrKeys.Contains(key) || GhostBoardValidator.IsBlockedFrequencyAttribute(key))
                continue;

            double baseVal = core.BaseAttributes.GetValueOrDefault(key, 0);
            double addVal = core.PermanentAdd.GetValueOrDefault(key, 0);
            double mult = core.PermanentMult.GetValueOrDefault(key, 1.0);
            if (!double.IsFinite(baseVal) || !double.IsFinite(addVal) || !double.IsFinite(mult))
                continue;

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

        return (perm, permAdd, permMult);
    }

    private static List<RunReportDayDto> BuildLegacyFallbackDays(
        Persistence.RunRow runRow,
        Persistence db,
        ServerModHost modHost)
    {
        var days = new List<RunReportDayDto>();
        var repo = modHost.ActiveRepository;
        var facedGhosts = db.LoadRunGhosts(runRow.RunId, "faced");

        // 尝试从 runs.snapshot 提取我方最终盘面作为老局回退展示
        RunReportBoardDto? finalPlayerBoard = null;
        string finalPlayerShareCode = "";
        int masterSeed = ComputeStableSeed(runRow.RunId, (int)runRow.Day, "legacy");
        List<string>? selectedModIds = null;

        if (!string.IsNullOrWhiteSpace(runRow.Snapshot) && runRow.Snapshot.TrimStart().StartsWith('{'))
        {
            try
            {
                RunSnapshotSerializer.TryReadHeader(runRow.Snapshot, null, out var header);
                var headerSelection = RunContentSelection.FromRules(header?.CustomRules);
                selectedModIds = headerSelection.SelectedModIds?.ToList();
                var effReg = modHost.ResolveEffectiveRegistryForMods(headerSelection);
                repo = effReg.ActiveRepository;

                if (RunSnapshotSerializer.TryDeserialize(
                        runRow.Snapshot,
                        repo,
                        out var runState,
                        out _,
                        extraMutators: effReg.CustomMutatorsById) && runState != null)
                {
                    if (runState.MasterSeed != 0)
                        masterSeed = runState.MasterSeed;

                    var playerGhost = BuildGhostBoardFromRunState(runState, repo);
                    finalPlayerShareCode = EncodeGhostBoardToShareCode(
                        playerGhost,
                        (int)Math.Max(1u, runState.Day),
                        masterSeed,
                        selectedModIds,
                        modHost,
                        repo,
                        runState.Username,
                        $"D{runState.Day} 最终盘面",
                        RunContentSelection.FromRules(runState.CustomRules));
                    finalPlayerBoard = ConvertGhostBoardToReportBoard(playerGhost, repo, "我方（终局盘面）", finalPlayerShareCode);
                }
            }
            catch
            {
                // 历史快照不兼容时安全回退
            }
        }

        if (facedGhosts.Count > 0)
        {
            int lastDay = facedGhosts.Keys.Max();
            foreach (var (day, ghost) in facedGhosts.OrderBy(kv => kv.Key))
            {
                string oppShare = EncodeGhostBoardToShareCode(
                    ghost,
                    day,
                    masterSeed,
                    selectedModIds,
                    modHost,
                    repo,
                    ghost.DisplayName,
                    $"D{day} 交手对手");
                string oppName = !string.IsNullOrWhiteSpace(ghost.DisplayName)
                    ? ghost.DisplayName
                    : $"{PlannerCatalogConstants.GetHeroNameZh(ghost.Hero)} 镜像";
                var oppBoard = ConvertGhostBoardToReportBoard(ghost, repo, oppName, oppShare);

                var pBoard = (day == lastDay && finalPlayerBoard != null)
                    ? finalPlayerBoard
                    : new RunReportBoardDto
                    {
                        Name = "我方（历史局未录单日曲线）",
                        Hero = runRow.Hero == EHero.Common ? "Vanessa" : runRow.Hero.ToString(),
                        Day = day,
                        Level = Math.Max(1, day + 1),
                        HealthMax = ghost.HealthMax,
                    };

                days.Add(new RunReportDayDto
                {
                    Day = day,
                    CombatType = "PVP",
                    Result = "unknown",
                    DurationMs = 0,
                    OpponentName = oppName,
                    OpponentHero = ghost.Hero,
                    PlayerHpStart = pBoard.HealthMax,
                    PlayerHpEnd = pBoard.HealthMax,
                    OpponentHpStart = oppBoard.HealthMax,
                    OpponentHpEnd = oppBoard.HealthMax,
                    PlayerBoard = pBoard,
                    OpponentBoard = oppBoard,
                    ShareCode = day == lastDay ? finalPlayerShareCode : "",
                    OpponentShareCode = oppShare,
                    Curves = new RunReportCurvesDto(),
                });
            }
        }
        else if (finalPlayerBoard != null)
        {
            int d = (int)Math.Max(1u, runRow.Day);
            days.Add(new RunReportDayDto
            {
                Day = d,
                CombatType = "SNAPSHOT",
                Result = runRow.State == ERunState.EndRunVictory ? "win" : (runRow.State == ERunState.EndRunDefeat ? "lose" : "unknown"),
                DurationMs = 0,
                OpponentName = "历史终局快照",
                OpponentHero = "Common",
                PlayerHpStart = finalPlayerBoard.HealthMax,
                PlayerHpEnd = finalPlayerBoard.HealthMax,
                OpponentHpStart = 0,
                OpponentHpEnd = 0,
                PlayerBoard = finalPlayerBoard,
                OpponentBoard = new RunReportBoardDto { Name = "无对手记录", Hero = "Common", Day = d, HealthMax = 0 },
                ShareCode = finalPlayerShareCode,
                OpponentShareCode = "",
                Curves = new RunReportCurvesDto(),
            });
        }

        return days;
    }

    private static PvpGhostPool.GhostBoard BuildGhostBoardFromRunState(RunState run, GameDataRepository repo)
    {
        var items = new List<PvpGhostPool.GhostItem>();
        foreach (var entry in run.Cards.Values
                     .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section == EInventorySection.Hand)
                     .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99))
        {
            string tplId = string.IsNullOrWhiteSpace(entry.CustomCardId) ? entry.TemplateId.ToString() : entry.CustomCardId!;
            var tpl = repo.GetCard(tplId);
            int width = entry.CoreCard != null
                ? entry.CoreCard.SlotWidth
                : entry.Size switch
                {
                    ECardSize.Large => 3,
                    ECardSize.Medium => 2,
                    _ => 1,
                };
            var (perm, permAdd, permMult) = entry.CoreCard != null
                ? ExtractSafeGhostAttributes(entry.CoreCard)
                : (new Dictionary<string, int>(), null, null);

            items.Add(new PvpGhostPool.GhostItem
            {
                Slot = entry.Socket.HasValue ? Math.Clamp((int)entry.Socket.Value, 0, 9) : 0,
                Width = Math.Clamp(width, 1, 3),
                TemplateId = tplId,
                InternalName = tpl?.InternalName ?? "",
                ZhName = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : tplId,
                Tier = entry.Tier.ToString(),
                Enchantment = entry.Enchantment?.ToString(),
                PermanentAttributes = perm,
                PermanentAdd = permAdd,
                PermanentMult = permMult,
            });
        }

        var skills = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .Select(c =>
            {
                string tplId = string.IsNullOrWhiteSpace(c.CustomCardId) ? c.TemplateId.ToString() : c.CustomCardId!;
                var tpl = repo.GetCard(tplId);
                return new PvpGhostPool.GhostSkill
                {
                    TemplateId = tplId,
                    InternalName = tpl?.InternalName ?? "",
                    ZhName = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : tplId,
                    Tier = c.Tier.ToString(),
                };
            })
            .ToList();

        var sockets = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect)
            .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .Select(c => new PvpGhostPool.GhostSocketEffect
            {
                Slot = c.Socket.HasValue ? Math.Clamp((int)c.Socket.Value, 0, 9) : 0,
                TemplateId = string.IsNullOrWhiteSpace(c.CustomCardId) ? c.TemplateId.ToString() : c.CustomCardId!,
                Tier = c.Tier.ToString(),
                Enchantment = c.Enchantment?.ToString(),
            })
            .ToList();

        return new PvpGhostPool.GhostBoard
        {
            BoardId = $"snap_{run.RunId}",
            Day = (int)Math.Max(1u, run.Day),
            Hero = run.Hero == EHero.Common ? "Vanessa" : run.Hero.ToString(),
            Level = Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1)),
            HealthMax = Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth)),
            UnlockedSlotsMask = run.UnlockedSlots > 0 ? run.UnlockedSlots : 1023,
            Items = items,
            Skills = skills,
            SocketEffects = sockets.Count > 0 ? sockets : null,
        };
    }

    private static RunReportBoardDto ConvertGhostBoardToReportBoard(
        PvpGhostPool.GhostBoard ghost,
        GameDataRepository repo,
        string name,
        string shareCode)
    {
        var items = new List<RunReportItemDto>();
        if (ghost.Items != null)
        {
            int idx = 0;
            foreach (var it in ghost.Items.OrderBy(x => x.Slot))
            {
                var tpl = repo.GetCard(it.TemplateId);
                string zh = !string.IsNullOrWhiteSpace(it.ZhName)
                    ? it.ZhName
                    : (tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : it.InternalName);
                int w = Math.Clamp(it.Width > 0 ? it.Width : (tpl?.CardSize.SlotCount() ?? 1), 1, 3);
                string sizeStr = w switch { 3 => "Large", 2 => "Medium", _ => "Small" };
                items.Add(new RunReportItemDto
                {
                    InstanceId = $"ghost_it_{idx++}",
                    TemplateId = it.TemplateId,
                    Name = string.IsNullOrWhiteSpace(zh) ? it.TemplateId : zh,
                    NameEn = tpl?.DisplayTitle ?? it.InternalName,
                    Socket = Math.Clamp(it.Slot, 0, 9),
                    Size = sizeStr,
                    Width = w,
                    Tier = string.IsNullOrWhiteSpace(it.Tier) ? "Bronze" : it.Tier,
                    Enchantment = it.Enchantment,
                    Attributes = it.PermanentAttributes != null
                        ? new Dictionary<string, int>(it.PermanentAttributes, StringComparer.Ordinal)
                        : new Dictionary<string, int>(),
                });
            }
        }

        var skills = new List<RunReportSkillDto>();
        if (ghost.Skills != null)
        {
            int idx = 0;
            foreach (var sk in ghost.Skills)
            {
                var tpl = repo.GetCard(sk.TemplateId);
                string zh = !string.IsNullOrWhiteSpace(sk.ZhName)
                    ? sk.ZhName
                    : (tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : sk.InternalName);
                skills.Add(new RunReportSkillDto
                {
                    InstanceId = $"ghost_sk_{idx++}",
                    TemplateId = sk.TemplateId,
                    Name = string.IsNullOrWhiteSpace(zh) ? sk.TemplateId : zh,
                    NameEn = tpl?.DisplayTitle ?? sk.InternalName,
                    Tier = string.IsNullOrWhiteSpace(sk.Tier) ? "Bronze" : sk.Tier,
                });
            }
        }

        var sockets = new List<RunReportSocketEffectDto>();
        if (ghost.SocketEffects != null)
        {
            foreach (var se in ghost.SocketEffects.OrderBy(x => x.Slot))
            {
                var tpl = repo.GetCard(se.TemplateId);
                sockets.Add(new RunReportSocketEffectDto
                {
                    Socket = Math.Clamp(se.Slot, 0, 9),
                    TemplateId = se.TemplateId,
                    EffectType = ResolveSocketEffectType(se.TemplateId, tpl),
                    Name = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : ResolveSocketEffectType(se.TemplateId, null),
                    Tier = string.IsNullOrWhiteSpace(se.Tier) ? "Diamond" : se.Tier,
                });
            }
        }

        return new RunReportBoardDto
        {
            Name = name,
            Hero = string.IsNullOrWhiteSpace(ghost.Hero) ? "Vanessa" : ghost.Hero,
            Day = Math.Max(1, ghost.Day),
            Level = Math.Max(1, ghost.Level),
            HealthMax = Math.Max(1, ghost.HealthMax),
            UnlockedSlotsMask = ghost.UnlockedSlotsMask > 0 ? ghost.UnlockedSlotsMask : 1023,
            ShareCode = string.IsNullOrWhiteSpace(shareCode) ? null : shareCode,
            Items = items,
            Skills = skills,
            SocketEffects = sockets,
        };
    }

    private static void EnrichDayDisplayNames(RunReportDayDto day, GameDataRepository repo)
    {
        void EnrichBoard(RunReportBoardDto? board)
        {
            if (board == null) return;
            foreach (var it in board.Items)
            {
                if (string.IsNullOrWhiteSpace(it.Name) || it.Name == it.TemplateId)
                {
                    var tpl = repo.GetCard(it.TemplateId);
                    if (tpl != null) it.Name = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
                }
            }
            foreach (var sk in board.Skills)
            {
                if (string.IsNullOrWhiteSpace(sk.Name) || sk.Name == sk.TemplateId)
                {
                    var tpl = repo.GetCard(sk.TemplateId);
                    if (tpl != null) sk.Name = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
                }
            }
            foreach (var se in board.SocketEffects)
            {
                if (string.IsNullOrWhiteSpace(se.Name))
                {
                    var tpl = repo.GetCard(se.TemplateId);
                    se.Name = tpl != null ? GhostBoardValidator.ResolveCardNameZh(tpl, repo) : se.EffectType;
                }
            }
        }

        EnrichBoard(day.PlayerBoard);
        EnrichBoard(day.OpponentBoard);

        foreach (var cs in day.CardStats)
        {
            if (string.IsNullOrWhiteSpace(cs.Name) || cs.Name == cs.TemplateId || cs.Name == cs.InstanceId)
            {
                var tpl = !string.IsNullOrWhiteSpace(cs.TemplateId) ? repo.GetCard(cs.TemplateId) : null;
                if (tpl != null) cs.Name = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
            }
        }
    }

    private readonly record struct ResolvedCardInfo(
        string NormalizedInstanceId,
        string TemplateId,
        string DisplayName);

    private static Dictionary<(bool IsPlayer, string Key), ResolvedCardInfo> BuildCardNameLookup(
        RunReportBoardDto playerBoard,
        RunReportBoardDto oppBoard,
        GameDataRepository repo)
    {
        var map = new Dictionary<(bool IsPlayer, string Key), ResolvedCardInfo>();

        void Register(bool isPlayer, string instId, string tplId, string name)
        {
            if (string.IsNullOrWhiteSpace(instId)) return;
            var info = new ResolvedCardInfo(instId, tplId, string.IsNullOrWhiteSpace(name) ? tplId : name);
            map[(isPlayer, instId)] = info;

            string stripped = StripOppPrefix(instId);
            if (!string.Equals(stripped, instId, StringComparison.Ordinal))
                map.TryAdd((isPlayer, stripped), info);
            map.TryAdd((isPlayer, "opp_" + stripped), info);
        }

        foreach (var it in playerBoard.Items) Register(true, it.InstanceId, it.TemplateId, it.Name);
        foreach (var sk in playerBoard.Skills) Register(true, sk.InstanceId, sk.TemplateId, sk.Name);
        foreach (var it in oppBoard.Items) Register(false, it.InstanceId, it.TemplateId, it.Name);
        foreach (var sk in oppBoard.Skills) Register(false, sk.InstanceId, sk.TemplateId, sk.Name);

        return map;
    }

    private static ResolvedCardInfo ResolveCardIdentity(
        string rawInstanceId,
        string? rawTemplateId,
        string? fallbackName,
        bool isPlayer,
        Dictionary<(bool IsPlayer, string Key), ResolvedCardInfo> lookup,
        GameDataRepository repo)
    {
        if (!string.IsNullOrWhiteSpace(rawInstanceId))
        {
            if (lookup.TryGetValue((isPlayer, rawInstanceId), out var hit))
                return hit;
            string stripped = StripOppPrefix(rawInstanceId);
            if (lookup.TryGetValue((isPlayer, stripped), out hit))
                return hit;
            if (lookup.TryGetValue((!isPlayer, rawInstanceId), out hit))
                return hit;
        }

        string tplId = rawTemplateId ?? "";
        string display = fallbackName ?? "";
        if (!string.IsNullOrWhiteSpace(tplId))
        {
            var tpl = repo.GetCard(tplId);
            if (tpl != null)
                display = GhostBoardValidator.ResolveCardNameZh(tpl, repo);
        }
        if (string.IsNullOrWhiteSpace(display))
            display = !string.IsNullOrWhiteSpace(tplId) ? tplId : rawInstanceId;

        return new ResolvedCardInfo(rawInstanceId, tplId, display);
    }

    private static string StripOppPrefix(string id)
        => id.StartsWith("opp_", StringComparison.Ordinal) ? id[4..] : id;

    private static int ComputeTrimmedBucketCount(
        int durationMs,
        int stepMs,
        CombatSideMetricsSummary p1,
        CombatSideMetricsSummary p2)
    {
        int maxLen = Math.Max(
            Math.Max(p1.TotalDamageCurve.Length, p1.TotalDefenseCurve.Length),
            Math.Max(p2.TotalDamageCurve.Length, p2.TotalDefenseCurve.Length));
        if (maxLen <= 0)
            return 0;

        int safeStep = Math.Max(100, stepMs);
        int fromDuration = (int)Math.Ceiling(Math.Max(safeStep, durationMs) / (double)safeStep) + 1;
        return Math.Clamp(fromDuration, Math.Min(2, maxLen), maxLen);
    }

    private static double[] SliceCurve(double[]? curve, int count)
    {
        if (curve == null || curve.Length == 0 || count <= 0)
            return Array.Empty<double>();
        int len = Math.Min(curve.Length, count);
        var copy = new double[len];
        for (int i = 0; i < len; i++)
            copy[i] = Math.Round(curve[i], 1);
        return copy;
    }

    private static RunReportControlDto MapControl(CombatControlSummary c) => new()
    {
        SlowCount = c.SlowCount,
        SlowMs = c.SlowMs,
        FreezeCount = c.FreezeCount,
        FreezeMs = c.FreezeMs,
        HasteCount = c.HasteCount,
        HasteMs = c.HasteMs,
        ChargeCount = c.ChargeCount,
        ChargeMs = c.ChargeMs,
        FlyingChangeCount = c.FlyingChangeCount,
        DestroyCount = c.DestroyCount,
    };

    private static int ComputeStableSeed(string? key, int day, string tag)
    {
        unchecked
        {
            uint h = 2166136261;
            void Mix(string s)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= 16777619;
                }
            }
            Mix(key ?? "bazaar");
            Mix("|");
            Mix(day.ToString(CultureInfo.InvariantCulture));
            Mix("|");
            Mix(tag ?? "");
            int signed = (int)(h & 0x7FFF_FFFF);
            return signed == 0 ? 1337 : signed;
        }
    }

    private static byte[] CompressGzip(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(input, 0, input.Length);
        return ms.ToArray();
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ── 4. 单文件零外链巴扎暗金离线交互式 HTML 模板（CSS + 原生 JS + Canvas + SVG）──

    private const string HtmlTemplate = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=2,user-scalable=yes">
<title>__REPORT_TITLE__</title>
<style>
:root{
  --bg:#090d14;--bg2:#101622;--panel:#151d2d;--panel2:#1b2538;--card:#111826;
  --gold:#d8a94a;--gold-hi:#f4d37e;--gold-dim:#7c5e27;--gold-glow:rgba(216,169,74,.24);
  --text:#ede4d0;--muted:#9aa6bd;--border:rgba(216,169,74,.28);
  --win:#3fd08c;--lose:#eb5a64;--draw:#79b2f7;
  --t-bronze:#b97743;--t-silver:#b5c5d8;--t-gold:#efb83b;--t-diamond:#58d8ff;--t-legendary:#ff6f43;
  --c-dmg:#f59e0b;--c-def:#2dd4bf;--c-odmg:#f43f5e;--c-odef:#a78bfa;
  --radius:12px;--font:"Microsoft YaHei","PingFang SC","Noto Sans SC","Segoe UI",system-ui,-apple-system,sans-serif;
}
*{box-sizing:border-box}
html,body{margin:0;padding:0;background:radial-gradient(1200px 520px at 50% -80px,#1b2439 0%,#0b0f18 58%,#070a10 100%);color:var(--text);font-family:var(--font);font-size:14px;line-height:1.5;min-height:100vh;-webkit-font-smoothing:antialiased}
::-webkit-scrollbar{width:8px;height:8px}
::-webkit-scrollbar-track{background:#0b1019}
::-webkit-scrollbar-thumb{background:#34435f;border-radius:4px}
::-webkit-scrollbar-thumb:hover{background:#526589}
.wrap{max-width:1360px;margin:0 auto;padding:16px 16px 40px}
.header{background:linear-gradient(135deg,rgba(28,37,56,.96),rgba(14,19,31,.98));border:1px solid var(--border);border-radius:16px;padding:18px 20px;box-shadow:0 16px 40px rgba(0,0,0,.45),inset 0 1px 0 rgba(244,211,126,.18);position:relative;overflow:hidden}
.header::before{content:"";position:absolute;inset:0 0 auto 0;height:2px;background:linear-gradient(90deg,transparent,var(--gold-hi),var(--gold),transparent)}
.h-top{display:flex;flex-wrap:wrap;justify-content:space-between;align-items:center;gap:14px}
.h-brand{display:flex;align-items:center;gap:14px;min-width:0}
.hero-crest{width:54px;height:54px;border-radius:14px;display:flex;align-items:center;justify-content:center;font-size:22px;font-weight:800;color:#0b0f18;border:2px solid var(--gold-hi);box-shadow:0 0 22px var(--gold-glow);flex:none}
.h-title{font-size:21px;font-weight:800;color:var(--gold-hi);letter-spacing:.4px;display:flex;flex-wrap:wrap;align-items:center;gap:8px}
.h-sub{font-size:12px;color:var(--muted);margin-top:3px;display:flex;flex-wrap:wrap;gap:10px}
.pill{display:inline-flex;align-items:center;gap:4px;padding:2px 9px;border-radius:999px;font-size:12px;font-weight:600;border:1px solid var(--border);background:rgba(216,169,74,.12);color:var(--gold-hi)}
.pill.win{background:rgba(63,208,140,.15);border-color:rgba(63,208,140,.45);color:#6ef0b4}
.pill.lose{background:rgba(235,90,100,.16);border-color:rgba(235,90,100,.45);color:#ff9ba2}
.pill.draw{background:rgba(121,178,247,.16);border-color:rgba(121,178,247,.45);color:#a6d0ff}
.h-actions{display:flex;flex-wrap:wrap;gap:8px}
.btn{appearance:none;border:1px solid var(--border);background:linear-gradient(180deg,#232f48,#172033);color:var(--text);padding:7px 12px;border-radius:9px;font-size:12.5px;font-weight:600;cursor:pointer;display:inline-flex;align-items:center;gap:6px;transition:all .16s ease;font-family:inherit;white-space:nowrap}
.btn:hover{border-color:var(--gold-hi);color:var(--gold-hi);transform:translateY(-1px);box-shadow:0 6px 16px rgba(0,0,0,.35)}
.btn:active{transform:translateY(0)}
.btn.primary{background:linear-gradient(180deg,#d8a94a,#9b7021);color:#10141e;border-color:var(--gold-hi)}
.btn.primary:hover{filter:brightness(1.08);color:#090d14}
.btn.sm{padding:4px 9px;font-size:12px;border-radius:7px}
.btn.active{background:rgba(216,169,74,.22);border-color:var(--gold-hi);color:var(--gold-hi)}
.btn:disabled{opacity:.42;cursor:not-allowed;transform:none}
.kpi-row{display:grid;grid-template-columns:repeat(auto-fit,minmax(135px,1fr));gap:10px;margin-top:14px}
.kpi{background:rgba(10,14,23,.65);border:1px solid rgba(216,169,74,.18);border-radius:10px;padding:9px 12px}
.kpi-l{font-size:11px;color:var(--muted)}
.kpi-v{font-size:18px;font-weight:800;color:var(--gold-hi);margin-top:2px}
.mut-bar{margin-top:12px;padding:9px 12px;border-radius:10px;background:rgba(10,14,23,.68);border:1px solid rgba(216,169,74,.22);display:flex;flex-wrap:wrap;align-items:flex-start;gap:8px}
.mut-label{font-size:11.5px;font-weight:700;color:var(--gold-hi);padding:3px 0;white-space:nowrap}
.mut-list{display:flex;flex-wrap:wrap;gap:7px;flex:1;min-width:0}
.mut-chip{display:inline-flex;flex-wrap:wrap;align-items:center;gap:5px;padding:3px 9px;border-radius:8px;font-size:12px;border:1px solid rgba(216,169,74,.32);background:rgba(216,169,74,.1)}
.mut-chip.pos{border-color:rgba(63,208,140,.42);background:rgba(63,208,140,.1);color:#9bf5ca}
.mut-chip.neg{border-color:rgba(235,90,100,.45);background:rgba(235,90,100,.12);color:#ffb0b6}
.mut-mult{font-size:10.5px;font-weight:700;padding:0 5px;border-radius:999px;background:rgba(9,13,20,.65);color:var(--gold-hi)}
.mut-desc{font-size:11px;color:var(--muted)}
.nav-bar{margin-top:14px;background:var(--panel);border:1px solid var(--border);border-radius:14px;padding:10px 12px;display:flex;flex-direction:column;gap:8px}
.nav-tools{display:flex;flex-wrap:wrap;align-items:center;justify-content:space-between;gap:8px}
.filter-group{display:flex;gap:6px;flex-wrap:wrap}
.day-strip{display:flex;gap:7px;overflow-x:auto;padding:2px 2px 6px;scrollbar-width:thin}
.day-chip{flex:none;display:flex;flex-direction:column;align-items:flex-start;gap:2px;padding:7px 11px;border-radius:10px;border:1px solid rgba(255,255,255,.1);background:#101624;color:var(--text);cursor:pointer;min-width:96px;transition:all .15s}
.day-chip:hover{border-color:var(--gold);background:#172136}
.day-chip.active{border-color:var(--gold-hi);background:linear-gradient(180deg,rgba(216,169,74,.24),rgba(216,169,74,.08));box-shadow:0 0 0 1px rgba(244,211,126,.35),0 6px 18px rgba(0,0,0,.35)}
.day-chip .dc-top{display:flex;align-items:center;justify-content:space-between;width:100%;font-size:12px;font-weight:700}
.day-chip .dc-opp{font-size:11px;color:var(--muted);max-width:118px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.dot{width:7px;height:7px;border-radius:50%;display:inline-block}
.dot.win{background:var(--win);box-shadow:0 0 8px var(--win)}
.dot.lose{background:var(--lose);box-shadow:0 0 8px var(--lose)}
.dot.draw,.dot.unknown{background:var(--draw)}
.section{margin-top:16px;background:linear-gradient(180deg,rgba(22,30,46,.95),rgba(15,21,34,.98));border:1px solid var(--border);border-radius:14px;padding:15px 16px;box-shadow:0 12px 30px rgba(0,0,0,.32)}
.sec-head{display:flex;flex-wrap:wrap;align-items:center;justify-content:space-between;gap:10px;margin-bottom:12px;padding-bottom:9px;border-bottom:1px solid rgba(216,169,74,.16)}
.sec-title{font-size:15px;font-weight:800;color:var(--gold-hi);display:flex;align-items:center;gap:8px}
.vs-banner{display:grid;grid-template-columns:1fr auto 1fr;gap:14px;align-items:center}
.side-box{background:rgba(9,13,20,.65);border:1px solid rgba(255,255,255,.08);border-radius:12px;padding:11px 14px}
.side-box.opp{text-align:right}
.side-name{font-size:15px;font-weight:800;color:var(--text);display:flex;align-items:center;gap:8px;flex-wrap:wrap}
.side-box.opp .side-name{justify-content:flex-end}
.hp-track{height:10px;border-radius:999px;background:#090d14;border:1px solid rgba(255,255,255,.1);overflow:hidden;margin:7px 0 4px}
.hp-fill{height:100%;border-radius:999px;transition:width .3s ease}
.hp-fill.self{background:linear-gradient(90deg,#1ea873,#4be8a2)}
.hp-fill.opp{background:linear-gradient(90deg,#d93c52,#fb7185)}
.hp-meta{font-size:12px;color:var(--muted);display:flex;justify-content:space-between;gap:8px;flex-wrap:wrap}
.vs-mid{display:flex;flex-direction:column;align-items:center;gap:5px;min-width:110px}
.vs-badge{font-size:18px;font-weight:900;padding:4px 14px;border-radius:10px;letter-spacing:1px}
.vs-badge.win{background:rgba(63,208,140,.18);color:#6ef0b4;border:1px solid rgba(63,208,140,.5)}
.vs-badge.lose{background:rgba(235,90,100,.18);color:#ff9ba2;border:1px solid rgba(235,90,100,.5)}
.vs-badge.draw,.vs-badge.unknown{background:rgba(121,178,247,.18);color:#a6d0ff;border:1px solid rgba(121,178,247,.5)}
.board-block{margin-bottom:14px}
.board-block:last-child{margin-bottom:0}
.board-label{display:flex;flex-wrap:wrap;justify-content:space-between;align-items:center;gap:8px;margin-bottom:8px;font-size:13px;font-weight:700;color:var(--gold-hi)}
.board-scroll{overflow-x:auto;padding-bottom:4px}
.board-wrap{min-width:740px}
.hex-row{display:grid;grid-template-columns:repeat(10,minmax(0,1fr));gap:6px;margin-bottom:4px;min-height:24px}
.hex-cell{display:flex;align-items:center;justify-content:center;position:relative}
.hex-badge{display:inline-flex;align-items:center;gap:3px;padding:2px 6px;border-radius:6px;font-size:10.5px;font-weight:700;cursor:default;white-space:nowrap;border:1px solid rgba(255,255,255,.22)}
.hex-badge.heated{background:rgba(249,115,22,.22);border-color:#fb923c;color:#fed7aa;box-shadow:0 0 10px rgba(249,115,22,.35)}
.hex-badge.chilled{background:rgba(56,189,248,.22);border-color:#38bdf8;color:#bae6fd;box-shadow:0 0 10px rgba(56,189,248,.35)}
.hex-badge.other{background:rgba(192,132,252,.22);border-color:#c084fc;color:#e9d5ff}
.grid10{display:grid;grid-template-columns:repeat(10,minmax(0,1fr));gap:6px;background:rgba(7,10,16,.78);border:1px solid rgba(216,169,74,.22);border-radius:12px;padding:8px}
.slot-empty{min-height:112px;border-radius:9px;border:1px dashed rgba(154,166,189,.22);background:rgba(17,24,38,.45);display:flex;align-items:center;justify-content:center;color:rgba(154,166,189,.35);font-size:11px}
.slot-empty.locked{background:repeating-linear-gradient(45deg,rgba(15,20,32,.65),rgba(15,20,32,.65) 6px,rgba(8,11,18,.8) 6px,rgba(8,11,18,.8) 12px);border-style:solid;border-color:rgba(255,255,255,.06)}
.b-card{min-height:112px;border-radius:10px;background:linear-gradient(165deg,#1d273c,#101726);border:2px solid var(--t-bronze);padding:7px 8px;display:flex;flex-direction:column;justify-content:space-between;cursor:pointer;position:relative;overflow:hidden;transition:transform .14s,box-shadow .14s}
.b-card:hover,.b-card.selected{transform:translateY(-2px);box-shadow:0 8px 22px rgba(0,0,0,.55),0 0 0 2px var(--gold-hi);z-index:2}
.b-card.tier-Bronze{border-color:var(--t-bronze)}
.b-card.tier-Silver{border-color:var(--t-silver)}
.b-card.tier-Gold{border-color:var(--t-gold);box-shadow:inset 0 0 18px rgba(239,184,59,.12)}
.b-card.tier-Diamond{border-color:var(--t-diamond);box-shadow:inset 0 0 18px rgba(88,216,255,.14)}
.b-card.tier-Legendary{border-color:var(--t-legendary);box-shadow:inset 0 0 20px rgba(255,111,67,.18)}
.bc-top{display:flex;justify-content:space-between;align-items:flex-start;gap:4px}
.bc-name{font-size:12.5px;font-weight:800;color:#f6efdf;line-height:1.25;word-break:break-word}
.bc-tier{font-size:10px;font-weight:700;padding:1px 5px;border-radius:4px;background:rgba(0,0,0,.45);flex:none}
.bc-ench{display:inline-block;margin-top:4px;font-size:10.5px;font-weight:700;padding:1px 6px;border-radius:999px;background:rgba(168,85,247,.25);border:1px solid rgba(192,132,252,.55);color:#f3e8ff;width:fit-content}
.bc-attrs{display:flex;flex-wrap:wrap;gap:4px;margin-top:5px;font-size:10.5px;color:#cbd5e1}
.bc-attr{background:rgba(8,12,20,.65);padding:1px 5px;border-radius:4px;border:1px solid rgba(255,255,255,.08)}
.bc-foot{display:flex;justify-content:space-between;align-items:center;gap:4px;margin-top:6px;padding-top:4px;border-top:1px solid rgba(255,255,255,.08);font-size:10.5px;color:var(--gold-hi)}
.skill-row{display:flex;flex-wrap:wrap;gap:6px;margin-top:8px;align-items:center}
.skill-chip{display:inline-flex;align-items:center;gap:6px;padding:4px 9px;border-radius:999px;background:#111827;border:1.5px solid var(--t-bronze);font-size:12px;cursor:pointer;transition:all .14s}
.skill-chip:hover,.skill-chip.selected{box-shadow:0 0 0 2px var(--gold-hi);transform:translateY(-1px)}
.skill-chip.tier-Silver{border-color:var(--t-silver)}
.skill-chip.tier-Gold{border-color:var(--t-gold)}
.skill-chip.tier-Diamond{border-color:var(--t-diamond)}
.skill-chip.tier-Legendary{border-color:var(--t-legendary)}
.inspector{margin-top:12px;background:rgba(9,13,20,.82);border:1px solid var(--gold-dim);border-radius:12px;padding:12px 14px;display:flex;flex-wrap:wrap;justify-content:space-between;gap:12px;align-items:center}
.insp-main{min-width:220px;flex:1}
.insp-title{font-size:15px;font-weight:800;color:var(--gold-hi);display:flex;flex-wrap:wrap;align-items:center;gap:8px}
.insp-metrics{display:flex;flex-wrap:wrap;gap:8px;margin-top:6px}
.im-tag{padding:3px 8px;border-radius:7px;background:#161f32;border:1px solid rgba(255,255,255,.09);font-size:12px}
.two-col{display:grid;grid-template-columns:1fr 1fr;gap:16px}
.chart-wrap{position:relative;width:100%;height:310px;background:#0a0e17;border:1px solid rgba(255,255,255,.08);border-radius:12px;overflow:hidden;touch-action:none}
.chart-wrap canvas{width:100%;height:100%;display:block}
.chart-tip{position:absolute;pointer-events:none;background:rgba(10,14,23,.95);border:1px solid var(--gold);border-radius:9px;padding:8px 10px;font-size:12px;box-shadow:0 10px 24px rgba(0,0,0,.55);display:none;z-index:5;min-width:155px}
.legend{display:flex;flex-wrap:wrap;gap:8px;margin-top:8px}
.leg-item{display:inline-flex;align-items:center;gap:6px;padding:3px 9px;border-radius:999px;background:#101624;border:1px solid rgba(255,255,255,.1);font-size:12px;cursor:pointer;user-select:none}
.leg-item.off{opacity:.38;text-decoration:line-through}
.leg-sw{width:12px;height:3px;border-radius:2px}
.topo-wrap{position:relative;width:100%;height:360px;background:radial-gradient(circle at 50% 50%,#121a2a,#090d14);border:1px solid rgba(255,255,255,.08);border-radius:12px;overflow:hidden;touch-action:none;cursor:grab}
.topo-wrap.dragging{cursor:grabbing}
.topo-wrap svg{width:100%;height:100%;display:block;user-select:none}
.topo-hint{position:absolute;left:10px;bottom:8px;font-size:11px;color:var(--muted);background:rgba(9,13,20,.75);padding:3px 8px;border-radius:6px;pointer-events:none}
.tbl-wrap{overflow-x:auto}
table{width:100%;border-collapse:collapse;font-size:12.5px}
th,td{padding:8px 9px;text-align:left;border-bottom:1px solid rgba(255,255,255,.07);white-space:nowrap}
th{color:var(--gold-hi);font-weight:700;cursor:pointer;user-select:none;background:rgba(10,14,23,.5)}
th:hover{color:#fff}
tr:hover td{background:rgba(216,169,74,.06)}
.num{text-align:right;font-variant-numeric:tabular-nums}
.empty-box{padding:36px 20px;text-align:center;color:var(--muted);font-size:14px}
.modal-bg{position:fixed;inset:0;background:rgba(4,7,12,.76);display:none;align-items:center;justify-content:center;padding:16px;z-index:50;backdrop-filter:blur(4px)}
.modal-bg.open{display:flex}
.modal{background:#121928;border:1px solid var(--gold);border-radius:16px;max-width:560px;width:100%;padding:18px 20px;box-shadow:0 24px 60px rgba(0,0,0,.65)}
.modal h3{margin:0 0 8px;color:var(--gold-hi);font-size:17px}
.code-box{width:100%;background:#090d14;border:1px solid rgba(216,169,74,.3);border-radius:9px;color:#cbd5e1;padding:8px 10px;font-family:Consolas,monospace;font-size:11.5px;resize:none;height:66px}
.toast{position:fixed;left:50%;bottom:22px;transform:translateX(-50%) translateY(20px);background:#1b263b;border:1px solid var(--gold-hi);color:var(--gold-hi);padding:9px 16px;border-radius:999px;font-size:13px;font-weight:700;opacity:0;pointer-events:none;transition:all .2s ease;z-index:80;box-shadow:0 12px 30px rgba(0,0,0,.5)}
.toast.show{opacity:1;transform:translateX(-50%) translateY(0)}
@media (max-width:980px){.two-col{grid-template-columns:1fr}.vs-banner{grid-template-columns:1fr;text-align:left}.side-box.opp{text-align:left}.side-box.opp .side-name{justify-content:flex-start}.vs-mid{flex-direction:row;justify-content:flex-start}}
@media (max-width:600px){.wrap{padding:10px 10px 30px}.header{padding:14px}.h-title{font-size:17px}.hero-crest{width:44px;height:44px;font-size:18px}.chart-wrap{height:260px}.topo-wrap{height:310px}}
</style>
</head>
<body>
<div class="wrap">
  <header class="header" id="runHeader"></header>
  <nav class="nav-bar" id="dayNav"></nav>
  <main id="dayContent"></main>
</div>

<div class="modal-bg" id="arenaModal">
  <div class="modal">
    <h3>⚔ 送去 3D 竞技场（斗蛐蛐）</h3>
    <p style="margin:0 0 10px;color:var(--muted);font-size:13px">本复盘书为纯离线单文件。点击下方按钮一键复制当前场次的 <b>BZR1</b> 阵容分享码，粘贴到编排台「⚔ 竞技场」即可 100 场秒算胜率或进游戏原生 3D 真打！</p>
    <div style="margin-bottom:10px">
      <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:4px;font-size:12px;color:var(--gold-hi)"><span>我方阵容分享码</span><button class="btn sm" id="btnCopyModalSelf">📋 复制我方码</button></div>
      <textarea class="code-box" id="modalSelfCode" readonly></textarea>
    </div>
    <div style="margin-bottom:14px">
      <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:4px;font-size:12px;color:var(--gold-hi)"><span>敌方阵容分享码</span><button class="btn sm" id="btnCopyModalOpp">📋 复制敌方码</button></div>
      <textarea class="code-box" id="modalOppCode" readonly></textarea>
    </div>
    <div style="display:flex;justify-content:flex-end;gap:8px;flex-wrap:wrap">
      <button class="btn primary" id="btnOpenArena">⚔ 前往 /planner 竞技场</button>
      <button class="btn" id="btnCloseArena">关闭</button>
    </div>
  </div>
</div>
<div class="toast" id="toast"></div>

<script id="report-data" type="application/json">__REPORT_JSON__</script>
<script>
(function(){
"use strict";
const DATA = JSON.parse(document.getElementById("report-data").textContent || "{}");
const HERO_META = {
  Vanessa:{zh:"瓦内莎",color:"#e25563",short:"瓦"},
  Pygmalien:{zh:"皮格马利翁",color:"#d8a94a",short:"皮"},
  Dooley:{zh:"杜利",color:"#46b3e6",short:"杜"},
  Mak:{zh:"马克",color:"#58c97a",short:"马"},
  Jules:{zh:"朱尔斯",color:"#f28c38",short:"朱"},
  Stelle:{zh:"斯黛尔",color:"#6890f0",short:"斯"},
  Karnok:{zh:"卡诺克",color:"#b469f2",short:"卡"},
  Hero8:{zh:"双龙",color:"#f06b98",short:"龙"},
  Common:{zh:"野怪",color:"#7f8ea3",short:"怪"}
};
const TIER_ZH = {Bronze:"青铜",Silver:"白银",Gold:"黄金",Diamond:"钻石",Legendary:"传奇"};
const ENCH_ZH = {
  Heavy:"沉重",Icy:"寒冰",Turbo:"疾速",Shielded:"护盾",Restorative:"恢复",Toxic:"剧毒",
  Fiery:"炽热",Deadly:"致命",Radiant:"辉耀",Obsidian:"黑曜石",Golden:"黄金",Shiny:"闪耀",
  Mossy:"长青",Lifesteal:"吸血"
};
const MODE_ZH = {
  standard:"标准模式",Standard:"标准模式",
  endless_tower:"无尽爬塔",EndlessTower:"无尽爬塔",
  cross_hero:"跨职业大乱斗",CrossHeroMayhem:"跨职业大乱斗",
  mutator:"肉鸽词条挑战",MutatorChallenge:"肉鸽词条挑战",
  daily:"每日同种子挑战",DailyChallenge:"每日同种子挑战",
  boss_rush:"Boss 车轮战",BossRush:"Boss 车轮战",
  sandbox:"沙盒构筑实验室",SandboxLab:"沙盒构筑实验室",
  hextech:"海克斯强化",HextechAugments:"海克斯强化"
};
const PRESET_ZH = {
  PureOfficial:"经典官方",EnhancedFun:"爽玩增强",ExtremeRoguelike:"极限肉鸽",Custom:"自定义"
};
const MUTATOR_FALLBACK_ZH = {
  turbo_frenzy:{nameZh:"极速狂潮",descZh:"全员物品冷却 -35%（下限 500ms），沙暴提前 5 秒启动",isPositive:false,scoreMultiplierDelta:0.25},
  all_enchanted:{nameZh:"万物附魔",descZh:"商店、战利品、奇遇生成的所有物品 100% 附带合法随机附魔",isPositive:true,scoreMultiplierDelta:0.15},
  double_economy:{nameZh:"双倍经济",descZh:"初始金币、每日收入、战斗与卖卡金币全部 ×2，物价不变",isPositive:true,scoreMultiplierDelta:-0.10},
  glass_cannon:{nameZh:"玻璃大炮",descZh:"双方生命上限 -40%，所有伤害、灼烧与剧毒施加量 +80%",isPositive:false,scoreMultiplierDelta:0.35},
  golden_start:{nameZh:"全金开局",descZh:"Day 1 解锁 8 格手牌，自动发放 2 件随机 Gold 物品与 1 个 Gold 技能",isPositive:true,scoreMultiplierDelta:-0.15},
  shop_half_off:{nameZh:"商店全折",descZh:"商人买价统一 5 折（最低 1 金），刷新费用 -50%",isPositive:true,scoreMultiplierDelta:-0.10},
  double_trigger:{nameZh:"双倍触发",descZh:"全员所有主动物品默认 Multicast +1（单卡额外加成封顶 +2）",isPositive:true,scoreMultiplierDelta:0.30},
  blood_market:{nameZh:"血色黑市",descZh:"商店刷新 0 金币，但每次刷新消耗 5% 当前生命上限（下限 50 HP）",isPositive:false,scoreMultiplierDelta:0.25},
  titan_vitality:{nameZh:"泰坦巨躯",descZh:"双方生命上限 ×2.5，护盾与再生效能 +50%，沙暴延后 10 秒",isPositive:true,scoreMultiplierDelta:0.20},
  crit_overload:{nameZh:"暴击过载",descZh:"全员基础暴击率 +50%，暴击倍率由 200% 提升至 275%",isPositive:true,scoreMultiplierDelta:0.25},
  frozen_wasteland:{nameZh:"冰霜荒原",descZh:"战斗每 4 秒随机冻结双方各 1 件未冻结物品 1.0 秒",isPositive:false,scoreMultiplierDelta:0.30},
  event_carnival:{nameZh:"奇遇狂欢",descZh:"白昼奇遇事件与附魔/升阶祭坛出现权重 ×2.5",isPositive:true,scoreMultiplierDelta:0.15},
  ironman_no_fates:{nameZh:"铁人无悔",descZh:"禁用 Fates 濒死复活、初始声望降为 10",isPositive:false,scoreMultiplierDelta:0.60},
  cross_hero_chaos:{nameZh:"跨界异变",descZh:"每家常规商店额外混入 1~2 件跨英雄高阶物品",isPositive:true,scoreMultiplierDelta:0.20}
};
const PLAY_ZH = {Unranked:"普通匹配",Ranked:"排位赛",Normal:"普通匹配"};
const END_ZH = {victory:"十胜登顶",defeat:"遗憾落败",conceded:"主动投降",shutdown:"对局终止",ended:"已结束"};
const ATTR_ZH = {
  CooldownMax:"冷却",DamageAmount:"伤",ShieldApplyAmount:"盾",HealAmount:"疗",
  BurnApplyAmount:"灼",PoisonApplyAmount:"毒",RegenApplyAmount:"再",CritChance:"暴",
  AmmoMax:"弹",Multicast:"连",Lifesteal:"吸",Flying:"飞",Tiny:"小",DestroyImmunity:"不毁"
};
const EDGE_META = {
  Charge:{zh:"充能",color:"#facc15",cat:"speed"},
  Haste:{zh:"加速",color:"#38bdf8",cat:"speed"},
  Slow:{zh:"减速",color:"#fb923c",cat:"ctrl"},
  Freeze:{zh:"冰冻",color:"#67e8f9",cat:"ctrl"},
  Burn:{zh:"灼烧",color:"#f97316",cat:"dmg"},
  Poison:{zh:"剧毒",color:"#4ade80",cat:"dmg"},
  Shield:{zh:"护盾",color:"#2dd4bf",cat:"def"},
  Damage:{zh:"伤害",color:"#f43f5e",cat:"dmg"},
  Heal:{zh:"治疗",color:"#34d399",cat:"def"},
  Regen:{zh:"再生",color:"#86efac",cat:"def"},
  Lifesteal:{zh:"吸血",color:"#fb7185",cat:"def"},
  HealthMaxGain:{zh:"增血",color:"#a3e635",cat:"def"},
  ForceUse:{zh:"强发",color:"#e879f9",cat:"speed"},
  Destroy:{zh:"摧毁",color:"#ef4444",cat:"ctrl"},
  FlyingChanged:{zh:"飞行",color:"#93c5fd",cat:"ctrl"},
  PassiveTrigger:{zh:"联动",color:"#c084fc",cat:"speed"}
};

const state = {
  filter:"ALL",
  selectedIdx:0,
  selectedCardId:null,
  hoveredCardId:null,
  chartMode:"compare", // compare | stack
  hiddenSeries:{},
  topoFilter:"all",
  topoSelfOnly:false,
  topoTransform:{x:0,y:0,k:1},
  tableSide:"player",
  sortCol:"damage",
  sortAsc:false
};

function esc(s){
  return String(s == null ? "" : s)
    .replace(/&/g,"&amp;").replace(/</g,"&lt;").replace(/>/g,"&gt;")
    .replace(/"/g,"&quot;").replace(/'/g,"&#39;");
}
function heroInfo(id){ return HERO_META[id] || {zh:id || "未知",color:"#d8a94a",short:(id||"?")[0]}; }
function fmtSec(ms){ return ms == null ? "-" : (ms/1000).toFixed(1) + "s"; }
function fmtNum(v){
  if (v == null || !isFinite(v)) return "0";
  const a = Math.abs(v);
  if (a >= 10000) return (v/1000).toFixed(1) + "k";
  return Math.round(v) === v ? String(v) : v.toFixed(1);
}
function fmtTime(iso){
  if (!iso) return "";
  try{
    const d = new Date(iso);
    if (isNaN(d.getTime())) return iso;
    const p = n => String(n).padStart(2,"0");
    return `${d.getFullYear()}-${p(d.getMonth()+1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`;
  }catch{ return iso; }
}
let toastTimer = 0;
function showToast(msg){
  const el = document.getElementById("toast");
  el.textContent = msg;
  el.classList.add("show");
  clearTimeout(toastTimer);
  toastTimer = setTimeout(()=>el.classList.remove("show"), 2200);
}
function copyText(text, okMsg){
  if (!text){ showToast("当前场次暂无可复制的分享码"); return; }
  if (navigator.clipboard && navigator.clipboard.writeText){
    navigator.clipboard.writeText(text).then(()=>showToast(okMsg)).catch(()=>fallbackCopy(text, okMsg));
  } else fallbackCopy(text, okMsg);
}
function fallbackCopy(text, okMsg){
  const ta = document.createElement("textarea");
  ta.value = text; ta.style.position = "fixed"; ta.style.opacity = "0";
  document.body.appendChild(ta); ta.select();
  try{ document.execCommand("copy"); showToast(okMsg); }catch{ showToast("复制失败，请手动选中复制"); }
  document.body.removeChild(ta);
}
function getFilteredDays(){
  const all = Array.isArray(DATA.days) ? DATA.days : [];
  if (state.filter === "ALL") return all;
  return all.filter(d => String(d.combatType || "").toUpperCase() === state.filter);
}
function currentDay(){
  const list = getFilteredDays();
  if (!list.length) return null;
  if (state.selectedIdx >= list.length) state.selectedIdx = list.length - 1;
  if (state.selectedIdx < 0) state.selectedIdx = 0;
  return list[state.selectedIdx];
}

function resolveReportMutators(){
  if (Array.isArray(DATA.mutators) && DATA.mutators.length){
    return DATA.mutators.map(m => {
      const id = String((m && m.id) || "").trim();
      const fb = MUTATOR_FALLBACK_ZH[id.toLowerCase()];
      return {
        id,
        nameZh: (m && m.nameZh) || (fb && fb.nameZh) || id,
        descZh: (m && m.descZh) || (fb && fb.descZh) || "",
        isPositive: m && typeof m.isPositive === "boolean" ? m.isPositive : (fb ? fb.isPositive : true),
        scoreMultiplierDelta: (m && typeof m.scoreMultiplierDelta === "number") ? m.scoreMultiplierDelta : (fb ? fb.scoreMultiplierDelta : 0)
      };
    }).filter(m => m.nameZh);
  }
  if (Array.isArray(DATA.mutatorIds) && DATA.mutatorIds.length){
    return DATA.mutatorIds.map(raw => {
      const id = String(raw || "").trim();
      if (!id) return null;
      const fb = MUTATOR_FALLBACK_ZH[id.toLowerCase()];
      return {
        id,
        nameZh: (fb && fb.nameZh) || id,
        descZh: (fb && fb.descZh) || "",
        isPositive: fb ? fb.isPositive : true,
        scoreMultiplierDelta: fb ? fb.scoreMultiplierDelta : 0
      };
    }).filter(Boolean);
  }
  return [];
}

function renderHeader(){
  const h = heroInfo(DATA.hero);
  const days = Array.isArray(DATA.days) ? DATA.days : [];
  const pvp = days.filter(d => d.combatType === "PVP");
  const pve = days.filter(d => d.combatType === "PVE");
  const pvpW = pvp.filter(d => d.result === "win").length;
  const pveW = pve.filter(d => d.result === "win").length;
  const durList = days.filter(d => d.durationMs > 0).map(d => d.durationMs);
  const avgDur = durList.length ? durList.reduce((a,b)=>a+b,0)/durList.length : 0;
  const endTag = DATA.isEnded ? (END_ZH[DATA.endedReason] || DATA.endedReason || "已结束") : "进行中";
  const endCls = DATA.endedReason === "victory" ? "win" : (DATA.endedReason === "defeat" || DATA.endedReason === "conceded" ? "lose" : "draw");
  const modeLabel = DATA.modeZh || MODE_ZH[DATA.modeId] || DATA.modeId || "标准模式";
  const presetLabel = DATA.presetZh || (DATA.presetId ? (PRESET_ZH[DATA.presetId] || DATA.presetId) : "");
  const playLabel = PLAY_ZH[DATA.playMode] || DATA.playMode || "";
  const mutators = resolveReportMutators();
  const mutBarHtml = mutators.length
    ? `<div class="mut-bar"><span class="mut-label">生效词条（${mutators.length}）</span><div class="mut-list">${mutators.map(m => {
        const cls = m.isPositive === false ? "neg" : "pos";
        const icon = m.isPositive === false ? "🔥" : "✨";
        const delta = Number(m.scoreMultiplierDelta) || 0;
        const deltaStr = delta !== 0 ? `${delta > 0 ? "+" : ""}${delta.toFixed(2)}x` : "";
        return `<span class="mut-chip ${cls}" title="${esc(m.descZh || m.nameZh)}"><b>${icon} ${esc(m.nameZh)}</b>${deltaStr ? `<span class="mut-mult">${esc(deltaStr)}</span>` : ""}${m.descZh ? `<span class="mut-desc">${esc(m.descZh)}</span>` : ""}</span>`;
      }).join("")}</div></div>`
    : "";

  document.getElementById("runHeader").innerHTML = `
    <div class="h-top">
      <div class="h-brand">
        <div class="hero-crest" style="background:linear-gradient(135deg,${esc(h.color)},#f4d37e)">${esc(h.short)}</div>
        <div>
          <div class="h-title">
            <span>${esc(DATA.heroZh || h.zh)} · 整局离线复盘书</span>
            <span class="pill ${endCls}">${esc(endTag)}</span>
            <span class="pill">${esc(modeLabel)}${playLabel ? " · " + esc(playLabel) : ""}</span>
            ${presetLabel ? `<span class="pill">${esc(presetLabel)}</span>` : ""}
            ${DATA.legacyFallback ? '<span class="pill draw">历史兼容快照</span>' : ""}
          </div>
          <div class="h-sub">
            <span>对局 ID：<b>${esc(DATA.runId || "-")}</b></span>
            <span>战绩：<b>${DATA.victories || 0} 胜 / ${DATA.defeats || 0} 负</b></span>
            <span>最高天数：<b>Day ${DATA.maxDay || 1}</b></span>
            <span>归档时间：${esc(fmtTime(DATA.savedAt))}</span>
          </div>
        </div>
      </div>
      <div class="h-actions">
        <button class="btn primary" id="btnExportPng">🖼 导出 PNG 长图</button>
        <button class="btn" id="btnCopySelf">📋 复制我方 BZR1</button>
        <button class="btn" id="btnCopyOpp">📋 复制敌方 BZR1</button>
        <button class="btn" id="btnArena">⚔ 送去竞技场</button>
      </div>
    </div>
    ${mutBarHtml}
    <div class="kpi-row">
      <div class="kpi"><div class="kpi-l">最终战绩</div><div class="kpi-v">${DATA.victories || 0}W - ${DATA.defeats || 0}L</div></div>
      <div class="kpi"><div class="kpi-l">已归档战斗</div><div class="kpi-v">${days.length} 场</div></div>
      <div class="kpi"><div class="kpi-l">PvP 胜率</div><div class="kpi-v">${pvp.length ? Math.round(pvpW*100/pvp.length) + "% (" + pvpW + "/" + pvp.length + ")" : "-"}</div></div>
      <div class="kpi"><div class="kpi-l">PvE 胜率</div><div class="kpi-v">${pve.length ? Math.round(pveW*100/pve.length) + "% (" + pveW + "/" + pve.length + ")" : "-"}</div></div>
      <div class="kpi"><div class="kpi-l">场均战斗时长</div><div class="kpi-v">${avgDur > 0 ? fmtSec(avgDur) : "-"}</div></div>
    </div>
  `;

  document.getElementById("btnExportPng").onclick = exportPngLongImage;
  document.getElementById("btnCopySelf").onclick = () => {
    const d = currentDay(); copyText(d && (d.shareCode || (d.playerBoard && d.playerBoard.shareCode)), "已复制当前场次我方 BZR1 分享码");
  };
  document.getElementById("btnCopyOpp").onclick = () => {
    const d = currentDay(); copyText(d && (d.opponentShareCode || (d.opponentBoard && d.opponentBoard.shareCode)), "已复制当前场次敌方 BZR1 分享码");
  };
  document.getElementById("btnArena").onclick = openArenaModal;
}

function renderNav(){
  const all = Array.isArray(DATA.days) ? DATA.days : [];
  const list = getFilteredDays();
  const nav = document.getElementById("dayNav");
  nav.innerHTML = `
    <div class="nav-tools">
      <div class="filter-group">
        <button class="btn sm ${state.filter==="ALL"?"active":""}" data-f="ALL">全部 (${all.length})</button>
        <button class="btn sm ${state.filter==="PVP"?"active":""}" data-f="PVP">仅 PvP (${all.filter(x=>x.combatType==="PVP").length})</button>
        <button class="btn sm ${state.filter==="PVE"?"active":""}" data-f="PVE">仅 PvE (${all.filter(x=>x.combatType==="PVE").length})</button>
      </div>
      <div class="filter-group">
        <button class="btn sm" id="btnPrevDay" ${state.selectedIdx<=0?"disabled":""}>◀ 上一场</button>
        <span style="font-size:12px;color:var(--muted);padding:4px 4px">${list.length ? (state.selectedIdx+1)+" / "+list.length : "0 / 0"}</span>
        <button class="btn sm" id="btnNextDay" ${state.selectedIdx>=list.length-1?"disabled":""}>下一场 ▶</button>
      </div>
    </div>
    <div class="day-strip" id="dayStrip">
      ${list.map((d, i) => {
        const tag = d.combatType === "PVP" ? "PvP" : (d.combatType === "PVE" ? "PvE" : d.combatType);
        const rCls = d.result === "win" ? "win" : (d.result === "lose" ? "lose" : "draw");
        return `<button class="day-chip ${i===state.selectedIdx?"active":""}" data-idx="${i}">
          <div class="dc-top"><span>D${d.day} ${esc(tag)}</span><span class="dot ${rCls}"></span></div>
          <div class="dc-opp">${esc(d.opponentName || heroInfo(d.opponentHero).zh)}</div>
          <div style="font-size:10.5px;color:var(--muted)">${d.durationMs>0 ? fmtSec(d.durationMs) : "快照"}</div>
        </button>`;
      }).join("")}
    </div>
  `;
  nav.querySelectorAll("[data-f]").forEach(btn => btn.onclick = () => {
    state.filter = btn.getAttribute("data-f");
    state.selectedIdx = 0;
    state.selectedCardId = null;
    renderAll();
  });
  nav.querySelectorAll("[data-idx]").forEach(btn => btn.onclick = () => {
    state.selectedIdx = Number(btn.getAttribute("data-idx")) || 0;
    state.selectedCardId = null;
    state.topoTransform = {x:0,y:0,k:1};
    renderAll();
  });
  const prev = document.getElementById("btnPrevDay");
  const next = document.getElementById("btnNextDay");
  if (prev) prev.onclick = () => { if (state.selectedIdx > 0){ state.selectedIdx--; state.selectedCardId = null; renderAll(); } };
  if (next) next.onclick = () => { if (state.selectedIdx < list.length - 1){ state.selectedIdx++; state.selectedCardId = null; renderAll(); } };
  const activeChip = nav.querySelector(".day-chip.active");
  if (activeChip && activeChip.scrollIntoView) activeChip.scrollIntoView({block:"nearest",inline:"center"});
}

function getCardStatMap(day){
  const m = new Map();
  (day.cardStats || []).forEach(cs => { if (cs.instanceId) m.set(cs.instanceId, cs); });
  return m;
}

function renderHexRow(board){
  const bySlot = new Map();
  (board.socketEffects || []).forEach(se => {
    const s = Math.max(0, Math.min(9, Number(se.socket) || 0));
    if (!bySlot.has(s)) bySlot.set(s, []);
    bySlot.get(s).push(se);
  });
  let html = '<div class="hex-row">';
  for (let s = 0; s < 10; s++){
    const arr = bySlot.get(s);
    if (!arr || !arr.length){
      html += `<div class="hex-cell"><span style="font-size:10px;color:rgba(154,166,189,.35)">${s+1}</span></div>`;
      continue;
    }
    html += '<div class="hex-cell">' + arr.map(se => {
      const t = String(se.effectType || "").toLowerCase();
      const cls = t.includes("heat") ? "heated" : (t.includes("chill") ? "chilled" : "other");
      const icon = cls === "heated" ? "🔥" : (cls === "chilled" ? "❄" : "⬡");
      const label = se.name || se.effectType || "特效";
      return `<span class="hex-badge ${cls}" title="槽位 ${s+1} 六边形特效：${esc(label)}">
        <svg width="11" height="12" viewBox="0 0 12 14" style="flex:none"><polygon points="6,1 11,4 11,10 6,13 1,10 1,4" fill="currentColor" opacity="0.28" stroke="currentColor" stroke-width="1.3"/></svg>
        ${icon} ${esc(label.slice(0,4))}
      </span>`;
    }).join("") + '</div>';
  }
  return html + '</div>';
}

function renderBoardHtml(board, sideTag, statMap){
  const items = Array.isArray(board.items) ? board.items.slice().sort((a,b)=>(a.socket||0)-(b.socket||0)) : [];
  const mask = board.unlockedSlotsMask || 1023;
  const cells = [];
  const occupied = new Array(10).fill(false);
  const startAt = new Map();
  items.forEach(it => {
    const s = Math.max(0, Math.min(9, Number(it.socket) || 0));
    const w = Math.max(1, Math.min(3, Number(it.width) || (it.size==="Large"?3:it.size==="Medium"?2:1)));
    let placed = false;
    for (let tryS = s; tryS <= 10 - w; tryS++){
      let ok = true;
      for (let k = 0; k < w; k++) if (occupied[tryS+k]) ok = false;
      if (ok){
        for (let k = 0; k < w; k++) occupied[tryS+k] = true;
        startAt.set(tryS, {item:it, w});
        placed = true;
        break;
      }
    }
    if (!placed){
      for (let tryS = 0; tryS <= 10 - w; tryS++){
        let ok = true;
        for (let k = 0; k < w; k++) if (occupied[tryS+k]) ok = false;
        if (ok){
          for (let k = 0; k < w; k++) occupied[tryS+k] = true;
          startAt.set(tryS, {item:it, w});
          break;
        }
      }
    }
  });

  for (let s = 0; s < 10; ){
    const hit = startAt.get(s);
    if (hit){
      const it = hit.item;
      const cs = statMap.get(it.instanceId);
      const tier = it.tier || "Bronze";
      const ench = it.enchantment ? (ENCH_ZH[it.enchantment] || it.enchantment) : "";
      const attrParts = [];
      const a = it.attributes || {};
      if (a.CooldownMax) attrParts.push(`⏱${(a.CooldownMax/1000).toFixed(1)}s`);
      if (a.DamageAmount) attrParts.push(`⚔${fmtNum(a.DamageAmount)}`);
      if (a.ShieldApplyAmount) attrParts.push(`🛡${fmtNum(a.ShieldApplyAmount)}`);
      if (a.BurnApplyAmount) attrParts.push(`🔥${fmtNum(a.BurnApplyAmount)}`);
      if (a.PoisonApplyAmount) attrParts.push(`☠${fmtNum(a.PoisonApplyAmount)}`);
      if (a.HealAmount) attrParts.push(`💚${fmtNum(a.HealAmount)}`);
      if (a.CritChance) attrParts.push(`💥${a.CritChance}%`);
      const sel = state.selectedCardId && state.selectedCardId === it.instanceId ? "selected" : "";
      const footL = cs ? `发 ${cs.castCount}次` : `${hit.w}格`;
      const footR = cs ? (cs.damage > 0 ? `伤 ${fmtNum(cs.damage)}` : (cs.defense > 0 ? `防 ${fmtNum(cs.defense)}` : (cs.firstCastMs != null ? fmtSec(cs.firstCastMs) : "-"))) : "";
      cells.push(`
        <div class="b-card tier-${esc(tier)} ${sel}" style="grid-column:span ${hit.w}" data-card-id="${esc(it.instanceId)}" data-side="${sideTag}">
          <div>
            <div class="bc-top">
              <div class="bc-name">${esc(it.name || it.templateId)}</div>
              <span class="bc-tier">${esc(TIER_ZH[tier] || tier)}</span>
            </div>
            ${ench ? `<span class="bc-ench">✦ ${esc(ench)}</span>` : ""}
            ${attrParts.length ? `<div class="bc-attrs">${attrParts.slice(0,4).map(p=>`<span class="bc-attr">${esc(p)}</span>`).join("")}</div>` : ""}
          </div>
          <div class="bc-foot"><span>${esc(footL)}</span><span>${esc(footR)}</span></div>
        </div>`);
      s += hit.w;
    } else {
      const unlocked = ((mask >> s) & 1) === 1;
      cells.push(`<div class="slot-empty ${unlocked?"":"locked"}">${unlocked ? "空" : "锁"}</div>`);
      s += 1;
    }
  }

  const skills = Array.isArray(board.skills) ? board.skills : [];
  const skillsHtml = skills.length
    ? `<div class="skill-row"><span style="font-size:12px;color:var(--muted)">技能：</span>${skills.map(sk => {
        const cs = statMap.get(sk.instanceId);
        const tier = sk.tier || "Bronze";
        const sel = state.selectedCardId && state.selectedCardId === sk.instanceId ? "selected" : "";
        return `<span class="skill-chip tier-${esc(tier)} ${sel}" data-card-id="${esc(sk.instanceId)}" data-side="${sideTag}">
          <b>${esc(sk.name || sk.templateId)}</b>
          <span style="font-size:11px;color:var(--muted)">${esc(TIER_ZH[tier]||tier)}${cs && cs.castCount>0 ? " · ×"+cs.castCount : ""}</span>
        </span>`;
      }).join("")}</div>`
    : "";

  const h = heroInfo(board.hero);
  return `
    <div class="board-block">
      <div class="board-label">
        <span>${sideTag==="player"?"🛡 我方盘面":"⚔ 敌方盘面"} · ${esc(board.name || h.zh)}（${esc(h.zh)} Lv.${board.level||1} · HP ${fmtNum(board.healthMax||0)}）</span>
        ${board.shareCode ? `<button class="btn sm" data-copy-board="${sideTag}">📋 复制此盘面 BZR1</button>` : ""}
      </div>
      <div class="board-scroll">
        <div class="board-wrap">
          ${renderHexRow(board)}
          <div class="grid10">${cells.join("")}</div>
        </div>
      </div>
      ${skillsHtml}
    </div>`;
}

function activeCardId(){ return state.selectedCardId || state.hoveredCardId; }

function renderInspectorHtml(day, statMap){
  const curId = activeCardId();
  if (!curId){
    return `<div class="inspector"><div class="insp-main"><div class="insp-title">👆 悬停或点击棋盘物品 / 技能查看详细实战数据</div><div style="font-size:12px;color:var(--muted);margin-top:3px">将同步高亮下方因果联动拓扑图中与该卡相关的充能、加速、控制与输出连线。</div></div></div>`;
  }
  const allBoards = [
    {side:"player", b:day.playerBoard||{}},
    {side:"opponent", b:day.opponentBoard||{}}
  ];
  let meta = null, side = "player", isSkill = false;
  for (const x of allBoards){
    const it = (x.b.items||[]).find(k => k.instanceId === curId);
    if (it){ meta = it; side = x.side; break; }
    const sk = (x.b.skills||[]).find(k => k.instanceId === curId);
    if (sk){ meta = sk; side = x.side; isSkill = true; break; }
  }
  const cs = statMap.get(curId);
  const name = (meta && meta.name) || (cs && cs.name) || curId;
  const tier = (meta && meta.tier) || (cs && cs.tier) || "";
  const ench = (meta && meta.enchantment) || (cs && cs.enchantment) || "";
  const metrics = [];
  if (cs){
    metrics.push(`首次发动：<b>${fmtSec(cs.firstCastMs)}</b>`);
    metrics.push(`发动次数：<b>${cs.castCount}</b>`);
    if (cs.damage > 0) metrics.push(`直接伤害：<b>${fmtNum(cs.damage)}</b>`);
    if (cs.defense > 0) metrics.push(`总防御：<b>${fmtNum(cs.defense)}</b>`);
    if (cs.shield > 0) metrics.push(`护盾：<b>${fmtNum(cs.shield)}</b>`);
    if (cs.heal > 0) metrics.push(`有效回复：<b>${fmtNum(cs.heal)}</b>`);
    if (cs.burnApplied > 0) metrics.push(`施加灼烧：<b>${fmtNum(cs.burnApplied)}</b>`);
    if (cs.poisonApplied > 0) metrics.push(`施加剧毒：<b>${fmtNum(cs.poisonApplied)}</b>`);
    if (cs.hasteMs > 0) metrics.push(`加速：<b>${fmtSec(cs.hasteMs)}</b>`);
    if (cs.chargeMs > 0) metrics.push(`充能：<b>${fmtSec(cs.chargeMs)}</b>`);
    if (cs.slowMs > 0) metrics.push(`减速：<b>${fmtSec(cs.slowMs)}</b>`);
    if (cs.freezeMs > 0) metrics.push(`冰冻：<b>${fmtSec(cs.freezeMs)}</b>`);
  } else {
    metrics.push("本场未记录单卡触发明细");
  }
  const attrs = (meta && meta.attributes) ? Object.entries(meta.attributes) : [];
  const attrStr = attrs.map(([k,v]) => `${ATTR_ZH[k]||k}: ${k==="CooldownMax" ? (v/1000).toFixed(1)+"s" : v}`).join(" · ");

  return `
    <div class="inspector">
      <div class="insp-main">
        <div class="insp-title">
          <span>${side==="player"?"🛡 我方":"⚔ 敌方"}${isSkill?"技能":"物品"} · ${esc(name)}</span>
          ${tier ? `<span class="pill">${esc(TIER_ZH[tier]||tier)}</span>` : ""}
          ${ench ? `<span class="pill">✦ ${esc(ENCH_ZH[ench]||ench)}</span>` : ""}
          ${meta && meta.nameEn ? `<span style="font-size:12px;color:var(--muted);font-weight:400">${esc(meta.nameEn)}</span>` : ""}
        </div>
        ${attrStr ? `<div style="font-size:12px;color:var(--muted);margin-top:4px">核心属性：${esc(attrStr)}</div>` : ""}
        <div class="insp-metrics">${metrics.map(m => `<span class="im-tag">${m}</span>`).join("")}</div>
      </div>
      <button class="btn sm" id="btnClearSel">取消选中</button>
    </div>`;
}

function renderDay(){
  const root = document.getElementById("dayContent");
  const d = currentDay();
  if (!d){
    root.innerHTML = `<div class="section empty-box">本局暂未归档任何战斗记录。<br><span style="font-size:12px">完成 PvE 或 PvP 战斗后将自动归档至每日复盘书。</span></div>`;
    return;
  }
  const statMap = getCardStatMap(d);
  const pHpPct = d.playerHpStart > 0 ? Math.max(0, Math.min(100, Math.round(d.playerHpEnd * 100 / d.playerHpStart))) : 0;
  const oHpPct = d.opponentHpStart > 0 ? Math.max(0, Math.min(100, Math.round(d.opponentHpEnd * 100 / d.opponentHpStart))) : 0;
  const resZh = d.result === "win" ? "胜 利" : (d.result === "lose" ? "战 败" : (d.result === "draw" ? "平 局" : "快 照"));
  const resCls = d.result === "win" ? "win" : (d.result === "lose" ? "lose" : "draw");
  const st = d.summaryStats || {};
  const pCtrl = st.playerControl || {};
  const oCtrl = st.opponentControl || {};
  const selfHero = heroInfo((d.playerBoard && d.playerBoard.hero) || DATA.hero);
  const oppHero = heroInfo(d.opponentHero || (d.opponentBoard && d.opponentBoard.hero));

  root.innerHTML = `
    <section class="section">
      <div class="vs-banner">
        <div class="side-box">
          <div class="side-name"><span>${esc((d.playerBoard&&d.playerBoard.name)||"我方")}</span><span class="pill">${esc(selfHero.zh)}</span></div>
          <div class="hp-track"><div class="hp-fill self" style="width:${pHpPct}%"></div></div>
          <div class="hp-meta">
            <span>HP ${fmtNum(d.playerHpEnd)} / ${fmtNum(d.playerHpStart)}</span>
            <span>伤 ${fmtNum(st.playerTotalDamage)} · 防 ${fmtNum(st.playerTotalDefense)} · 控 ${fmtSec((pCtrl.slowMs||0)+(pCtrl.freezeMs||0))}</span>
          </div>
        </div>
        <div class="vs-mid">
          <div class="vs-badge ${resCls}">${resZh}</div>
          <div style="font-size:12px;color:var(--muted)">Day ${d.day} · ${esc(d.combatType)} · ${d.durationMs>0 ? fmtSec(d.durationMs) : "-"}</div>
        </div>
        <div class="side-box opp">
          <div class="side-name"><span class="pill">${esc(oppHero.zh)}</span><span>${esc(d.opponentName || oppHero.zh)}</span></div>
          <div class="hp-track"><div class="hp-fill opp" style="width:${oHpPct}%"></div></div>
          <div class="hp-meta">
            <span>伤 ${fmtNum(st.opponentTotalDamage)} · 防 ${fmtNum(st.opponentTotalDefense)} · 控 ${fmtSec((oCtrl.slowMs||0)+(oCtrl.freezeMs||0))}</span>
            <span>HP ${fmtNum(d.opponentHpEnd)} / ${fmtNum(d.opponentHpStart)}</span>
          </div>
        </div>
      </div>
    </section>

    <section class="section">
      <div class="sec-head">
        <div class="sec-title">♟ 双方 10 格暗金棋盘 · 技能栏 · 槽位六边形特效</div>
        <div style="font-size:12px;color:var(--muted)">点击或悬停卡牌查看实战统计与因果联动</div>
      </div>
      ${renderBoardHtml(d.playerBoard || {}, "player", statMap)}
      ${renderBoardHtml(d.opponentBoard || {}, "opponent", statMap)}
      <div id="inspectorHost">${renderInspectorHtml(d, statMap)}</div>
    </section>

    <div class="two-col">
      <section class="section" style="margin-top:16px">
        <div class="sec-head">
          <div class="sec-title">📈 0–60s 伤害 / 防御对比曲线</div>
          <div class="filter-group">
            <button class="btn sm ${state.chartMode==="compare"?"active":""}" id="btnChartCompare">双方对比</button>
            <button class="btn sm ${state.chartMode==="stack"?"active":""}" id="btnChartStack">我方伤害构成</button>
          </div>
        </div>
        <div class="chart-wrap" id="chartWrap">
          <canvas id="curveCanvas"></canvas>
          <div class="chart-tip" id="chartTip"></div>
        </div>
        <div class="legend" id="chartLegend"></div>
      </section>

      <section class="section" style="margin-top:16px">
        <div class="sec-head">
          <div class="sec-title">🕸 因果联动拓扑图（支持缩放拖拽）</div>
          <div class="filter-group">
            <button class="btn sm ${state.topoFilter==="all"?"active":""}" data-tf="all">全部</button>
            <button class="btn sm ${state.topoFilter==="speed"?"active":""}" data-tf="speed">充能/加速</button>
            <button class="btn sm ${state.topoFilter==="ctrl"?"active":""}" data-tf="ctrl">控制</button>
            <button class="btn sm ${state.topoSelfOnly?"active":""}" id="btnTopoSelf">仅我方</button>
            <button class="btn sm" id="btnTopoIn">＋</button>
            <button class="btn sm" id="btnTopoOut">－</button>
            <button class="btn sm" id="btnTopoReset">重置</button>
          </div>
        </div>
        <div class="topo-wrap" id="topoWrap">
          <svg id="topoSvg"></svg>
          <div class="topo-hint">滚轮/双指缩放 · 拖拽平移 · 点击节点联动高亮</div>
        </div>
      </section>
    </div>

    <section class="section">
      <div class="sec-head">
        <div class="sec-title">📊 单卡实战统计明细</div>
        <div class="filter-group">
          <button class="btn sm ${state.tableSide==="player"?"active":""}" data-ts="player">我方卡牌</button>
          <button class="btn sm ${state.tableSide==="opponent"?"active":""}" data-ts="opponent">敌方卡牌</button>
        </div>
      </div>
      <div class="tbl-wrap" id="cardTableHost"></div>
    </section>
  `;

  // 绑定棋盘卡牌点击锁定与鼠标悬停即时预览
  root.querySelectorAll("[data-card-id]").forEach(el => {
    el.onclick = () => {
      const cid = el.getAttribute("data-card-id");
      state.selectedCardId = (state.selectedCardId === cid) ? null : cid;
      state.hoveredCardId = null;
      updateCardSelection(d, statMap);
    };
    el.onmouseenter = () => {
      if (state.selectedCardId) return;
      state.hoveredCardId = el.getAttribute("data-card-id");
      updateCardSelection(d, statMap);
    };
    el.onmouseleave = () => {
      if (state.selectedCardId || !state.hoveredCardId) return;
      state.hoveredCardId = null;
      updateCardSelection(d, statMap);
    };
  });
  root.querySelectorAll("[data-copy-board]").forEach(btn => {
    btn.onclick = () => {
      const s = btn.getAttribute("data-copy-board");
      const code = s === "player" ? (d.shareCode || (d.playerBoard && d.playerBoard.shareCode)) : (d.opponentShareCode || (d.opponentBoard && d.opponentBoard.shareCode));
      copyText(code, s === "player" ? "已复制我方 BZR1 分享码" : "已复制敌方 BZR1 分享码");
    };
  });
  bindInspectorClear(d, statMap);

  document.getElementById("btnChartCompare").onclick = () => { state.chartMode = "compare"; renderDay(); };
  document.getElementById("btnChartStack").onclick = () => { state.chartMode = "stack"; renderDay(); };
  root.querySelectorAll("[data-tf]").forEach(b => b.onclick = () => { state.topoFilter = b.getAttribute("data-tf"); renderTopology(d); root.querySelectorAll("[data-tf]").forEach(x=>x.classList.toggle("active", x===b)); });
  document.getElementById("btnTopoSelf").onclick = () => { state.topoSelfOnly = !state.topoSelfOnly; document.getElementById("btnTopoSelf").classList.toggle("active", state.topoSelfOnly); renderTopology(d); };
  document.getElementById("btnTopoIn").onclick = () => { state.topoTransform.k = Math.min(3.2, state.topoTransform.k * 1.22); applyTopoTransform(); };
  document.getElementById("btnTopoOut").onclick = () => { state.topoTransform.k = Math.max(0.45, state.topoTransform.k / 1.22); applyTopoTransform(); };
  document.getElementById("btnTopoReset").onclick = () => { state.topoTransform = {x:0,y:0,k:1}; applyTopoTransform(); };
  root.querySelectorAll("[data-ts]").forEach(b => b.onclick = () => { state.tableSide = b.getAttribute("data-ts"); renderCardTable(d); root.querySelectorAll("[data-ts]").forEach(x=>x.classList.toggle("active", x===b)); });

  renderChart(d);
  renderTopology(d);
  renderCardTable(d);
}

function bindInspectorClear(d, statMap){
  const clr = document.getElementById("btnClearSel");
  if (clr) clr.onclick = () => { state.selectedCardId = null; updateCardSelection(d, statMap); };
}

function updateCardSelection(d, statMap){
  const curId = activeCardId();
  document.querySelectorAll("[data-card-id]").forEach(el => {
    el.classList.toggle("selected", Boolean(curId) && el.getAttribute("data-card-id") === curId);
  });
  const host = document.getElementById("inspectorHost");
  if (host){
    host.innerHTML = renderInspectorHtml(d, statMap);
    bindInspectorClear(d, statMap);
  }
  renderTopology(d);
}

// ── 折线图（原生高 DPI Canvas + 悬停/触控读数）───────────────────────────────────

function getChartSeries(day){
  const c = day.curves || {};
  if (state.chartMode === "stack"){
    return [
      {key:"pDir",label:"我方直接伤害",color:"#f59e0b",dash:[],data:c.playerDirectDamage||[]},
      {key:"pBurn",label:"我方灼烧伤害",color:"#fb7185",dash:[],data:c.playerBurnDamage||[]},
      {key:"pPoi",label:"我方剧毒伤害",color:"#4ade80",dash:[],data:c.playerPoisonDamage||[]},
      {key:"pShd",label:"我方护盾防御",color:"#2dd4bf",dash:[5,4],data:c.playerShield||[]},
      {key:"pHeal",label:"我方有效治疗",color:"#60a5fa",dash:[3,3],data:c.playerEffectiveHeal||[]}
    ];
  }
  return [
    {key:"pDmg",label:"我方累计伤害",color:"#f59e0b",dash:[],data:c.playerDamage||[]},
    {key:"pDef",label:"我方累计防御",color:"#2dd4bf",dash:[],data:c.playerDefense||[]},
    {key:"oDmg",label:"敌方累计伤害",color:"#f43f5e",dash:[6,4],data:c.opponentDamage||[]},
    {key:"oDef",label:"敌方累计防御",color:"#a78bfa",dash:[6,4],data:c.opponentDefense||[]}
  ];
}

function renderChart(day){
  const wrap = document.getElementById("chartWrap");
  const canvas = document.getElementById("curveCanvas");
  const tip = document.getElementById("chartTip");
  const leg = document.getElementById("chartLegend");
  if (!wrap || !canvas) return;

  const series = getChartSeries(day);
  leg.innerHTML = series.map(s => `<span class="leg-item ${state.hiddenSeries[s.key]?"off":""}" data-sk="${s.key}">
    <span class="leg-sw" style="background:${s.color}"></span>${esc(s.label)}
  </span>`).join("");
  leg.querySelectorAll("[data-sk]").forEach(el => el.onclick = () => {
    const k = el.getAttribute("data-sk");
    state.hiddenSeries[k] = !state.hiddenSeries[k];
    renderChart(day);
  });

  const stepMs = (day.curves && day.curves.stepMs) || 500;
  const maxLen = series.reduce((m,s)=>Math.max(m, s.data.length), 0);
  const dpr = Math.min(window.devicePixelRatio || 1, 2);
  const W = wrap.clientWidth || 560;
  const H = wrap.clientHeight || 300;
  canvas.width = Math.round(W * dpr);
  canvas.height = Math.round(H * dpr);
  const ctx = canvas.getContext("2d");
  ctx.setTransform(dpr,0,0,dpr,0,0);

  const pad = {l:52,r:18,t:18,b:30};
  const cw = W - pad.l - pad.r;
  const ch = H - pad.t - pad.b;

  function draw(hoverIdx){
    ctx.clearRect(0,0,W,H);
    if (maxLen < 2){
      ctx.fillStyle = "#9aa6bd"; ctx.font = "13px sans-serif"; ctx.textAlign = "center";
      ctx.fillText("本场暂无 0–60s 过程曲线数据", W/2, H/2);
      return;
    }
    let maxY = 10;
    series.forEach(s => {
      if (state.hiddenSeries[s.key]) return;
      for (let i = 0; i < s.data.length; i++) if (s.data[i] > maxY) maxY = s.data[i];
    });
    maxY = Math.ceil(maxY * 1.12);

    // 网格与坐标轴
    ctx.strokeStyle = "rgba(154,166,189,.13)";
    ctx.lineWidth = 1;
    ctx.fillStyle = "#8a97b0";
    ctx.font = "11px sans-serif";
    ctx.textAlign = "right";
    for (let g = 0; g <= 4; g++){
      const y = pad.t + ch - (ch * g / 4);
      ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(W - pad.r, y); ctx.stroke();
      ctx.fillText(fmtNum(maxY * g / 4), pad.l - 7, y + 4);
    }
    ctx.textAlign = "center";
    const totalSec = ((maxLen - 1) * stepMs) / 1000;
    const xTicks = Math.min(6, Math.max(2, Math.round(totalSec / 5)));
    for (let t = 0; t <= xTicks; t++){
      const x = pad.l + (cw * t / xTicks);
      ctx.beginPath(); ctx.moveTo(x, pad.t); ctx.lineTo(x, pad.t + ch); ctx.stroke();
      ctx.fillText((totalSec * t / xTicks).toFixed(0) + "s", x, H - 9);
    }

    // 绘制曲线
    series.forEach(s => {
      if (state.hiddenSeries[s.key] || !s.data.length) return;
      ctx.save();
      ctx.strokeStyle = s.color;
      ctx.lineWidth = 2.3;
      ctx.setLineDash(s.dash);
      ctx.beginPath();
      for (let i = 0; i < s.data.length; i++){
        const x = pad.l + (cw * i / (maxLen - 1));
        const y = pad.t + ch - (ch * (s.data[i] || 0) / maxY);
        if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      }
      ctx.stroke();
      ctx.restore();
    });

    // 悬停准星
    if (hoverIdx != null && hoverIdx >= 0 && hoverIdx < maxLen){
      const hx = pad.l + (cw * hoverIdx / (maxLen - 1));
      ctx.save();
      ctx.strokeStyle = "rgba(244,211,126,.65)";
      ctx.lineWidth = 1.2;
      ctx.setLineDash([4,3]);
      ctx.beginPath(); ctx.moveTo(hx, pad.t); ctx.lineTo(hx, pad.t + ch); ctx.stroke();
      ctx.restore();
      series.forEach(s => {
        if (state.hiddenSeries[s.key] || hoverIdx >= s.data.length) return;
        const hy = pad.t + ch - (ch * (s.data[hoverIdx] || 0) / maxY);
        ctx.fillStyle = s.color;
        ctx.beginPath(); ctx.arc(hx, hy, 4, 0, Math.PI*2); ctx.fill();
      });
    }
  }
  draw(null);

  function handlePointer(clientX){
    if (maxLen < 2) return;
    const rect = canvas.getBoundingClientRect();
    const rx = clientX - rect.left;
    const ratio = Math.max(0, Math.min(1, (rx - pad.l) / Math.max(1, cw)));
    const idx = Math.round(ratio * (maxLen - 1));
    draw(idx);
    const sec = (idx * stepMs / 1000).toFixed(1);
    tip.innerHTML = `<div style="font-weight:800;color:var(--gold-hi);margin-bottom:4px">⏱ ${sec}s</div>` +
      series.filter(s => !state.hiddenSeries[s.key]).map(s =>
        `<div style="display:flex;justify-content:space-between;gap:12px"><span style="color:${s.color}">● ${esc(s.label)}</span><b>${fmtNum(s.data[idx]||0)}</b></div>`
      ).join("");
    tip.style.display = "block";
    const tipX = Math.min(W - 175, Math.max(8, (rx > W * 0.62 ? rx - 172 : rx + 12)));
    tip.style.left = tipX + "px";
    tip.style.top = "12px";
  }
  wrap.onmousemove = e => handlePointer(e.clientX);
  wrap.onmouseleave = () => { tip.style.display = "none"; draw(null); };
  wrap.ontouchstart = wrap.ontouchmove = e => {
    if (e.touches && e.touches[0]){ e.preventDefault(); handlePointer(e.touches[0].clientX); }
  };
  wrap.ontouchend = () => { tip.style.display = "none"; draw(null); };
}

// ── 因果联动拓扑图（原生 SVG + 鼠标滚轮/双指缩放与拖拽平移）──────────────────────

function applyTopoTransform(){
  const g = document.getElementById("topoViewport");
  if (!g) return;
  const t = state.topoTransform;
  g.setAttribute("transform", `translate(${t.x.toFixed(1)},${t.y.toFixed(1)}) scale(${t.k.toFixed(3)})`);
}

function renderTopology(day){
  const wrap = document.getElementById("topoWrap");
  const svg = document.getElementById("topoSvg");
  if (!wrap || !svg) return;

  let edges = Array.isArray(day.synergyEdges) ? day.synergyEdges.slice() : [];
  if (state.topoSelfOnly) edges = edges.filter(e => e.sourceSide === "player" && e.targetSide === "player");
  if (state.topoFilter !== "all"){
    edges = edges.filter(e => (EDGE_META[e.effectType] || {cat:"speed"}).cat === state.topoFilter);
  }
  edges = edges.slice(0, 48);

  if (!edges.length){
    svg.innerHTML = `<text x="50%" y="50%" text-anchor="middle" fill="#9aa6bd" font-size="13">当前筛选条件下暂无因果联动边</text>`;
    return;
  }

  // 构建节点
  const nodeMap = new Map();
  function ensureNode(id, name, side){
    if (!nodeMap.has(id)) nodeMap.set(id, {id, name:name||id, side:side||"player", deg:0});
    nodeMap.get(id).deg++;
  }
  edges.forEach(e => {
    ensureNode(e.sourceId, e.sourceName, e.sourceSide);
    ensureNode(e.targetId, e.targetName, e.targetSide);
  });

  const pNodes = Array.from(nodeMap.values()).filter(n => n.side === "player").sort((a,b)=>b.deg-a.deg);
  const oNodes = Array.from(nodeMap.values()).filter(n => n.side !== "player").sort((a,b)=>b.deg-a.deg);

  const W = wrap.clientWidth || 560;
  const H = wrap.clientHeight || 360;
  const cx = W / 2, cy = H / 2;

  function placeGroup(nodes, baseX, spreadX){
    const n = nodes.length;
    if (!n) return;
    if (n <= 6){
      const gapY = Math.min(54, (H - 70) / Math.max(1, n));
      const startY = cy - (gapY * (n - 1)) / 2;
      nodes.forEach((nd, i) => {
        nd.x = baseX + (i % 2 === 0 ? -spreadX : spreadX);
        nd.y = startY + i * gapY;
      });
    } else {
      const rx = Math.max(78, Math.min(130, W * 0.22));
      const ry = Math.max(105, Math.min(145, H * 0.38));
      nodes.forEach((nd, i) => {
        const ang = (Math.PI * 2 * i / n) - Math.PI / 2;
        nd.x = baseX + Math.cos(ang) * rx;
        nd.y = cy + Math.sin(ang) * ry;
      });
    }
  }

  if (oNodes.length === 0){
    const n = pNodes.length;
    const rx = Math.min(W * 0.34, 195), ry = Math.min(H * 0.36, 130);
    pNodes.forEach((nd, i) => {
      const ang = (Math.PI * 2 * i / Math.max(1, n)) - Math.PI / 2;
      nd.x = cx + Math.cos(ang) * rx;
      nd.y = cy + Math.sin(ang) * ry;
    });
  } else {
    placeGroup(pNodes, W * 0.27, 36);
    placeGroup(oNodes, W * 0.73, 36);
  }

  const selId = activeCardId();
  const defs = `<defs>${Object.entries(EDGE_META).map(([k,m]) =>
    `<marker id="arr-${k}" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse"><path d="M0,1 L10,5 L0,9 z" fill="${m.color}"/></marker>`
  ).join("")}<marker id="arr-def" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse"><path d="M0,1 L10,5 L0,9 z" fill="#d8a94a"/></marker></defs>`;

  // 计算平行边弯曲偏移
  const pairCount = new Map();
  const edgeSvg = edges.map(e => {
    const s = nodeMap.get(e.sourceId), t = nodeMap.get(e.targetId);
    if (!s || !t) return "";
    const pk = [s.id, t.id].sort().join("|");
    const idx = pairCount.get(pk) || 0;
    pairCount.set(pk, idx + 1);
    const meta = EDGE_META[e.effectType] || {zh:e.effectType,color:"#d8a94a"};
    const active = !selId || s.id === selId || t.id === selId;
    const opacity = active ? 0.9 : 0.16;
    const strokeW = Math.min(4.2, 1.3 + Math.log2(1 + (e.count || 1)) * 0.8);
    const dx = t.x - s.x, dy = t.y - s.y;
    const dist = Math.hypot(dx, dy) || 1;
    const nx = -dy / dist, ny = dx / dist;
    const curve = (idx % 2 === 0 ? 1 : -1) * (18 + Math.floor(idx / 2) * 18);
    const mx = (s.x + t.x) / 2 + nx * curve;
    const my = (s.y + t.y) / 2 + ny * curve;
    const sx = s.x + (dx / dist) * 34, sy = s.y + (dy / dist) * 15;
    const tx = t.x - (dx / dist) * 38, ty = t.y - (dy / dist) * 16;
    const lbl = `${meta.zh}×${e.count}${e.durationMs>0 ? " " + (e.durationMs/1000).toFixed(1)+"s" : ""}`;
    const arrId = EDGE_META[e.effectType] ? `arr-${e.effectType}` : "arr-def";
    return `<g opacity="${opacity}">
      <path d="M${sx.toFixed(1)},${sy.toFixed(1)} Q${mx.toFixed(1)},${my.toFixed(1)} ${tx.toFixed(1)},${ty.toFixed(1)}" fill="none" stroke="${meta.color}" stroke-width="${strokeW.toFixed(1)}" marker-end="url(#${arrId})"/>
      <text x="${mx.toFixed(1)}" y="${(my-3).toFixed(1)}" text-anchor="middle" fill="${meta.color}" font-size="10" font-weight="700" paint-order="stroke" stroke="#090d14" stroke-width="3">${esc(lbl)}</text>
    </g>`;
  }).join("");

  const nodeSvg = Array.from(nodeMap.values()).map(nd => {
    const isSel = selId === nd.id;
    const stroke = isSel ? "#f4d37e" : (nd.side === "player" ? "#d8a94a" : "#f43f5e");
    const fill = nd.side === "player" ? "#172236" : "#271722";
    const label = nd.name.length > 8 ? nd.name.slice(0,7) + "…" : nd.name;
    const bw = Math.max(76, label.length * 12 + 18);
    return `<g class="topo-node" data-nid="${esc(nd.id)}" transform="translate(${nd.x.toFixed(1)},${nd.y.toFixed(1)})" style="cursor:pointer">
      <rect x="${(-bw/2).toFixed(1)}" y="-14" width="${bw.toFixed(1)}" height="28" rx="8" fill="${fill}" stroke="${stroke}" stroke-width="${isSel?2.6:1.6}"/>
      <text x="0" y="4" text-anchor="middle" fill="#f6efdf" font-size="11.5" font-weight="700">${esc(label)}</text>
      <title>${esc(nd.name)}（${nd.side==="player"?"我方":"敌方"}）</title>
    </g>`;
  }).join("");

  svg.innerHTML = `${defs}<g id="topoViewport">${edgeSvg}${nodeSvg}</g>`;
  applyTopoTransform();

  svg.querySelectorAll(".topo-node").forEach(el => {
    el.onclick = e => {
      e.stopPropagation();
      const nid = el.getAttribute("data-nid");
      state.selectedCardId = (state.selectedCardId === nid) ? null : nid;
      updateCardSelection(day, getCardStatMap(day));
    };
  });

  // 鼠标缩放与平移 + 手机双指缩放/单指拖拽
  if (!wrap._boundTopo){
    wrap._boundTopo = true;
    let dragging = false, lx = 0, ly = 0, pinchDist = 0;
    wrap.onwheel = e => {
      e.preventDefault();
      const factor = e.deltaY < 0 ? 1.14 : 0.88;
      state.topoTransform.k = Math.max(0.45, Math.min(3.2, state.topoTransform.k * factor));
      applyTopoTransform();
    };
    wrap.onmousedown = e => { dragging = true; lx = e.clientX; ly = e.clientY; wrap.classList.add("dragging"); };
    window.addEventListener("mousemove", e => {
      if (!dragging) return;
      state.topoTransform.x += (e.clientX - lx);
      state.topoTransform.y += (e.clientY - ly);
      lx = e.clientX; ly = e.clientY;
      applyTopoTransform();
    });
    window.addEventListener("mouseup", () => { dragging = false; wrap.classList.remove("dragging"); });
    wrap.ontouchstart = e => {
      if (e.touches.length === 1){ dragging = true; lx = e.touches[0].clientX; ly = e.touches[0].clientY; }
      else if (e.touches.length === 2){
        dragging = false;
        pinchDist = Math.hypot(e.touches[0].clientX - e.touches[1].clientX, e.touches[0].clientY - e.touches[1].clientY);
      }
    };
    wrap.ontouchmove = e => {
      if (e.touches.length === 1 && dragging){
        e.preventDefault();
        state.topoTransform.x += (e.touches[0].clientX - lx);
        state.topoTransform.y += (e.touches[0].clientY - ly);
        lx = e.touches[0].clientX; ly = e.touches[0].clientY;
        applyTopoTransform();
      } else if (e.touches.length === 2){
        e.preventDefault();
        const nd = Math.hypot(e.touches[0].clientX - e.touches[1].clientX, e.touches[0].clientY - e.touches[1].clientY);
        if (pinchDist > 0){
          state.topoTransform.k = Math.max(0.45, Math.min(3.2, state.topoTransform.k * (nd / pinchDist)));
          applyTopoTransform();
        }
        pinchDist = nd;
      }
    };
    wrap.ontouchend = () => { dragging = false; pinchDist = 0; };
  }
}

// ── 单卡详细数据表 ───────────────────────────────────────────────────────────────

function renderCardTable(day){
  const host = document.getElementById("cardTableHost");
  if (!host) return;
  const rows = (day.cardStats || []).filter(c => c.side === state.tableSide).slice();
  if (!rows.length){
    host.innerHTML = `<div class="empty-box" style="padding:18px">暂无单卡统计数据</div>`;
    return;
  }
  rows.sort((a,b) => {
    const va = a[state.sortCol] ?? -1, vb = b[state.sortCol] ?? -1;
    const cmp = typeof va === "string" ? va.localeCompare(vb) : (va - vb);
    return state.sortAsc ? cmp : -cmp;
  });
  const cols = [
    ["name","卡牌",false],["firstCastMs","首发",true],["castCount","次数",true],
    ["damage","伤害",true],["defense","防御",true],["burnApplied","灼烧",true],
    ["poisonApplied","剧毒",true],["hasteMs","加速",true],["chargeMs","充能",true],
    ["slowMs","减速",true],["freezeMs","冰冻",true]
  ];
  host.innerHTML = `<table><thead><tr>${cols.map(([k,lbl,num]) =>
    `<th class="${num?"num":""}" data-sort="${k}">${lbl}${state.sortCol===k ? (state.sortAsc?" ▲":" ▼") : ""}</th>`
  ).join("")}</tr></thead><tbody>${rows.map(r => `
    <tr data-row-id="${esc(r.instanceId)}" style="cursor:pointer">
      <td><b>${esc(r.name || r.templateId)}</b> <span style="font-size:11px;color:var(--muted)">${r.isSkill?"技能":(r.tier?(TIER_ZH[r.tier]||r.tier):"")}</span></td>
      <td class="num">${fmtSec(r.firstCastMs)}</td>
      <td class="num">${r.castCount}</td>
      <td class="num" style="color:var(--c-dmg)">${fmtNum(r.damage)}</td>
      <td class="num" style="color:var(--c-def)">${fmtNum(r.defense)}</td>
      <td class="num">${r.burnApplied>0?fmtNum(r.burnApplied):"-"}</td>
      <td class="num">${r.poisonApplied>0?fmtNum(r.poisonApplied):"-"}</td>
      <td class="num">${r.hasteMs>0?fmtSec(r.hasteMs):"-"}</td>
      <td class="num">${r.chargeMs>0?fmtSec(r.chargeMs):"-"}</td>
      <td class="num">${r.slowMs>0?fmtSec(r.slowMs):"-"}</td>
      <td class="num">${r.freezeMs>0?fmtSec(r.freezeMs):"-"}</td>
    </tr>`).join("")}</tbody></table>`;

  host.querySelectorAll("[data-sort]").forEach(th => th.onclick = () => {
    const col = th.getAttribute("data-sort");
    if (state.sortCol === col) state.sortAsc = !state.sortAsc; else { state.sortCol = col; state.sortAsc = false; }
    renderCardTable(day);
  });
  host.querySelectorAll("[data-row-id]").forEach(tr => tr.onclick = () => {
    state.selectedCardId = tr.getAttribute("data-row-id");
    updateCardSelection(day, getCardStatMap(day));
  });
}

// ── ⚔ 送去竞技场弹窗 ────────────────────────────────────────────────────────────

function openArenaModal(){
  const d = currentDay();
  const selfCode = (d && (d.shareCode || (d.playerBoard && d.playerBoard.shareCode))) || "";
  const oppCode = (d && (d.opponentShareCode || (d.opponentBoard && d.opponentBoard.shareCode))) || "";
  document.getElementById("modalSelfCode").value = selfCode || "（当前场次无我方 BZR1 分享码）";
  document.getElementById("modalOppCode").value = oppCode || "（当前场次无敌方 BZR1 分享码）";
  document.getElementById("btnCopyModalSelf").onclick = () => copyText(selfCode, "已复制我方 BZR1 分享码");
  document.getElementById("btnCopyModalOpp").onclick = () => copyText(oppCode, "已复制敌方 BZR1 分享码");
  document.getElementById("btnOpenArena").onclick = () => {
    if (selfCode){ try{ localStorage.setItem("bazaar_arena_import_self", selfCode); }catch{} }
    if (oppCode){ try{ localStorage.setItem("bazaar_arena_import_opp", oppCode); }catch{} }
    if (location.protocol === "http:" || location.protocol === "https:"){
      window.open("/planner/#tab=arena", "_blank");
    } else {
      copyText(selfCode || oppCode, "已复制 BZR1 分享码，请切到服务器 /planner 竞技场粘贴导入");
    }
  };
  document.getElementById("arenaModal").classList.add("open");
}
document.getElementById("btnCloseArena").onclick = () => document.getElementById("arenaModal").classList.remove("open");
document.getElementById("arenaModal").onclick = e => { if (e.target.id === "arenaModal") e.target.classList.remove("open"); };

// ── 纯离线本地 Canvas 一键导出高清 PNG 长图 ──────────────────────────────────────

function roundRect(ctx, x, y, w, h, r){
  ctx.beginPath();
  ctx.moveTo(x+r, y); ctx.arcTo(x+w, y, x+w, y+h, r); ctx.arcTo(x+w, y+h, x, y+h, r);
  ctx.arcTo(x, y+h, x, y, r); ctx.arcTo(x, y, x+w, y, r); ctx.closePath();
}

function drawCanvasBoard(ctx, board, title, y0, statMap){
  const tierCol = {Bronze:"#b97743",Silver:"#b5c5d8",Gold:"#efb83b",Diamond:"#58d8ff",Legendary:"#ff6f43"};
  ctx.fillStyle = "#f4d37e"; ctx.font = "bold 16px sans-serif"; ctx.textAlign = "left";
  ctx.fillText(`${title} · ${board.name || heroInfo(board.hero).zh}（${heroInfo(board.hero).zh} Lv.${board.level||1} · HP ${fmtNum(board.healthMax||0)}）`, 32, y0);

  const bx = 32, by = y0 + 26, bw = 1016, gap = 6, cw = (bw - gap * 9) / 10, ch = 104;
  // 六边形槽位特效标签
  (board.socketEffects || []).forEach(se => {
    const s = Math.max(0, Math.min(9, Number(se.socket) || 0));
    const sx = bx + s * (cw + gap) + cw / 2;
    const isHeat = String(se.effectType||"").toLowerCase().includes("heat");
    ctx.fillStyle = isHeat ? "#fb923c" : "#38bdf8";
    ctx.font = "bold 11px sans-serif"; ctx.textAlign = "center";
    ctx.fillText((isHeat?"🔥":"❄") + (se.name||se.effectType||"").slice(0,4), sx, by - 7);
  });

  // 槽位底框
  const occupied = new Array(10).fill(false);
  const items = (board.items || []).slice().sort((a,b)=>(a.socket||0)-(b.socket||0));
  const placed = [];
  items.forEach(it => {
    const s = Math.max(0, Math.min(9, Number(it.socket) || 0));
    const w = Math.max(1, Math.min(3, Number(it.width) || 1));
    for (let ts = s; ts <= 10 - w; ts++){
      let ok = true; for (let k = 0; k < w; k++) if (occupied[ts+k]) ok = false;
      if (ok){ for (let k = 0; k < w; k++) occupied[ts+k] = true; placed.push({it, s:ts, w}); return; }
    }
  });

  for (let s = 0; s < 10; s++){
    if (occupied[s]) continue;
    const x = bx + s * (cw + gap);
    roundRect(ctx, x, by, cw, ch, 8);
    ctx.fillStyle = "#0e1420"; ctx.fill();
    ctx.strokeStyle = "rgba(154,166,189,.2)"; ctx.lineWidth = 1; ctx.stroke();
  }
  placed.forEach(({it, s, w}) => {
    const x = bx + s * (cw + gap);
    const pw = cw * w + gap * (w - 1);
    roundRect(ctx, x, by, pw, ch, 9);
    const grad = ctx.createLinearGradient(x, by, x, by + ch);
    grad.addColorStop(0, "#1e2940"); grad.addColorStop(1, "#111827");
    ctx.fillStyle = grad; ctx.fill();
    ctx.strokeStyle = tierCol[it.tier] || "#b97743"; ctx.lineWidth = 2.2; ctx.stroke();

    ctx.fillStyle = "#f6efdf"; ctx.font = "bold 13px sans-serif"; ctx.textAlign = "left";
    const nm = (it.name || it.templateId || "").slice(0, w * 7);
    ctx.fillText(nm, x + 8, by + 22);
    if (it.enchantment){
      ctx.fillStyle = "#e9d5ff"; ctx.font = "11px sans-serif";
      ctx.fillText("✦ " + (ENCH_ZH[it.enchantment] || it.enchantment), x + 8, by + 40);
    }
    const cs = statMap.get(it.instanceId);
    ctx.fillStyle = "#f4d37e"; ctx.font = "11px sans-serif";
    if (cs){
      ctx.fillText(`发${cs.castCount}次 · 伤${fmtNum(cs.damage)} · 防${fmtNum(cs.defense)}`, x + 8, by + ch - 12);
    } else {
      ctx.fillStyle = "#9aa6bd";
      ctx.fillText(TIER_ZH[it.tier] || it.tier || "", x + 8, by + ch - 12);
    }
  });

  const skills = board.skills || [];
  ctx.fillStyle = "#9aa6bd"; ctx.font = "12px sans-serif"; ctx.textAlign = "left";
  const skLine = skills.length ? "技能：" + skills.map(sk => sk.name || sk.templateId).join(" · ").slice(0, 72) : "技能：无";
  ctx.fillText(skLine, 32, by + ch + 22);
  return by + ch + 44;
}

function exportPngLongImage(){
  const d = currentDay();
  if (!d){ showToast("当前没有可导出的战斗场次"); return; }
  try{
    const W = 1080, H = 980, scale = 2;
    const c = document.createElement("canvas");
    c.width = W * scale; c.height = H * scale;
    const ctx = c.getContext("2d");
    ctx.scale(scale, scale);

    const bg = ctx.createLinearGradient(0, 0, 0, H);
    bg.addColorStop(0, "#141c2c"); bg.addColorStop(1, "#090d14");
    ctx.fillStyle = bg; ctx.fillRect(0, 0, W, H);
    ctx.strokeStyle = "#d8a94a"; ctx.lineWidth = 3;
    roundRect(ctx, 14, 14, W - 28, H - 28, 16); ctx.stroke();

    // 标题栏
    const h = heroInfo(DATA.hero);
    ctx.fillStyle = "#f4d37e"; ctx.font = "bold 24px sans-serif"; ctx.textAlign = "left";
    ctx.fillText(`《大巴扎》复盘长图 · ${DATA.heroZh || h.zh} · ${DATA.victories||0}胜${DATA.defeats||0}负`, 32, 54);
    ctx.fillStyle = "#9aa6bd"; ctx.font = "14px sans-serif";
    const rTxt = d.result==="win"?"胜利":(d.result==="lose"?"战败":(d.result==="draw"?"平局":"快照"));
    ctx.fillText(`Day ${d.day} ${d.combatType} · 对阵 ${d.opponentName || heroInfo(d.opponentHero).zh} · ${rTxt} · 时长 ${fmtSec(d.durationMs)} · 我方HP ${fmtNum(d.playerHpEnd)}/${fmtNum(d.playerHpStart)}`, 32, 80);

    const statMap = getCardStatMap(d);
    let y = 114;
    y = drawCanvasBoard(ctx, d.playerBoard || {}, "🛡 我方盘面", y, statMap);
    y = drawCanvasBoard(ctx, d.opponentBoard || {}, "⚔ 敌方盘面", y + 8, statMap);

    // 曲线区
    ctx.fillStyle = "#f4d37e"; ctx.font = "bold 16px sans-serif"; ctx.textAlign = "left";
    ctx.fillText("📈 0–60s 伤害 / 防御对比曲线", 32, y + 12);
    const gx = 32, gy = y + 26, gw = 640, gh = 220;
    roundRect(ctx, gx, gy, gw, gh, 10);
    ctx.fillStyle = "#0a0e17"; ctx.fill();
    ctx.strokeStyle = "rgba(216,169,74,.25)"; ctx.lineWidth = 1; ctx.stroke();

    const cv = d.curves || {};
    const lines = [
      {col:"#f59e0b",dash:[],arr:cv.playerDamage||[]},
      {col:"#2dd4bf",dash:[],arr:cv.playerDefense||[]},
      {col:"#f43f5e",dash:[6,4],arr:cv.opponentDamage||[]},
      {col:"#a78bfa",dash:[6,4],arr:cv.opponentDefense||[]}
    ];
    const mLen = lines.reduce((m,l)=>Math.max(m,l.arr.length),0);
    if (mLen >= 2){
      let maxY = 10;
      lines.forEach(l => l.arr.forEach(v => { if (v > maxY) maxY = v; }));
      maxY *= 1.12;
      lines.forEach(l => {
        if (!l.arr.length) return;
        ctx.save(); ctx.strokeStyle = l.col; ctx.lineWidth = 2.4; ctx.setLineDash(l.dash);
        ctx.beginPath();
        for (let i = 0; i < l.arr.length; i++){
          const px = gx + 18 + (gw - 36) * i / (mLen - 1);
          const py = gy + gh - 18 - (gh - 36) * (l.arr[i] || 0) / maxY;
          if (i === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
        }
        ctx.stroke(); ctx.restore();
      });
    } else {
      ctx.fillStyle = "#9aa6bd"; ctx.font = "13px sans-serif"; ctx.textAlign = "center";
      ctx.fillText("无曲线数据", gx + gw / 2, gy + gh / 2);
    }

    // 右侧 Top 单卡战绩榜
    const rx = 692, ry = gy, rw = 356, rh = gh;
    roundRect(ctx, rx, ry, rw, rh, 10);
    ctx.fillStyle = "#0e1420"; ctx.fill();
    ctx.strokeStyle = "rgba(216,169,74,.25)"; ctx.lineWidth = 1; ctx.stroke();
    ctx.fillStyle = "#f4d37e"; ctx.font = "bold 14px sans-serif"; ctx.textAlign = "left";
    ctx.fillText("🏆 我方核心单卡战绩 Top 6", rx + 14, ry + 26);
    const topCards = (d.cardStats || []).filter(x => x.side === "player")
      .sort((a,b) => (b.damage + b.defense) - (a.damage + a.defense)).slice(0, 6);
    topCards.forEach((cs, idx) => {
      const cy = ry + 54 + idx * 27;
      ctx.fillStyle = "#ede4d0"; ctx.font = "bold 13px sans-serif"; ctx.textAlign = "left";
      ctx.fillText(`${idx+1}. ${(cs.name||"").slice(0,11)}`, rx + 14, cy);
      ctx.fillStyle = "#f59e0b"; ctx.textAlign = "right"; ctx.font = "12px sans-serif";
      ctx.fillText(`伤${fmtNum(cs.damage)} / 防${fmtNum(cs.defense)} / ×${cs.castCount}`, rx + rw - 14, cy);
    });

    ctx.fillStyle = "#7c8aa3"; ctx.font = "12px sans-serif"; ctx.textAlign = "left";
    ctx.fillText(`对局 ID：${DATA.runId || "-"} · 纯离线单文件复盘书生成`, 32, H - 30);

    c.toBlob(blob => {
      if (!blob){ showToast("导出 PNG 失败"); return; }
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = `bazaar-report-${(DATA.runId||"run").replace(/[^a-zA-Z0-9_-]/g,"")}-d${d.day}-${d.combatType}.png`;
      document.body.appendChild(a); a.click(); document.body.removeChild(a);
      setTimeout(()=>URL.revokeObjectURL(url), 4000);
      showToast("已导出高清 PNG 长图");
    }, "image/png");
  }catch(err){
    showToast("导出失败：" + (err && err.message ? err.message : err));
  }
}

function renderAll(){
  renderHeader();
  renderNav();
  renderDay();
}

window.addEventListener("keydown", e => {
  const list = getFilteredDays();
  if (!list.length) return;
  if (e.key === "ArrowLeft" && state.selectedIdx > 0){ state.selectedIdx--; state.selectedCardId = null; renderAll(); }
  else if (e.key === "ArrowRight" && state.selectedIdx < list.length - 1){ state.selectedIdx++; state.selectedCardId = null; renderAll(); }
});
window.addEventListener("resize", () => {
  const d = currentDay();
  if (d){ renderChart(d); renderTopology(d); }
});

// 默认定位到最后一场（通常最具回顾价值的终局或最新战）
const initList = getFilteredDays();
if (initList.length > 0) state.selectedIdx = initList.length - 1;
renderAll();
})();
</script>
</body>
</html>
""";
}
