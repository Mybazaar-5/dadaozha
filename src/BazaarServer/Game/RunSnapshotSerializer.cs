using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarGameShared.TempoNet.Enums;
using BazaarServer.Data;

namespace BazaarServer.Game;

/// <summary>
/// 单局运行态（RunState）与挂起状态栈的无损 JSON 序列化器。
/// 负责将对局核心属性、候选项、选卡规则、PvP 对手信息、手牌/背包格子及每张卡牌的
/// CardEntry + CardInstance（PermanentAdd/PermanentMult/HourAdd/HourMult/DayAdd/DayMult/
/// ExtraTags/QuestProgress/CompletedQuests/TransformReplacementTemplateId 等）
/// 完整落盘，并在续玩或服务端重启时无损重建 RunState、HandGrid 与 StashGrid。
/// </summary>
public static class RunSnapshotSerializer
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed class RunSnapshotDto
    {
        public int Version { get; set; } = 1;
        public string RunId { get; set; } = "";
        public Guid GameModeId { get; set; }
        public EHero Hero { get; set; }
        public EPlayMode PlayMode { get; set; }
        public string? AccountId { get; set; }
        public string? Username { get; set; }
        public Guid? TournamentSessionId { get; set; }
        public CustomRunRuleSet? CustomRules { get; set; }
        public bool TendencyLocked { get; set; }
        public List<List<MonsterLootPageItemDto>>? MonsterLootPages { get; set; }
        public int MonsterLootPageIndex { get; set; }

        public uint Day { get; set; } = 1;
        public uint Hour { get; set; } = 1;
        public uint Victories { get; set; }
        public uint Defeats { get; set; }
        /// <summary>P0-16：持久化已完成 PvP 结算的最高天数（可空以精确区分“新快照显式为 0”与“历史旧快照缺失字段”）。</summary>
        public uint? LastCompletedPvpDay { get; set; }
        /// <summary>本局已交手 PvP 对手英雄历史（用于断线重连后延续防连碰同英雄约束）。</summary>
        public List<string>? RecentPvpOpponentHeroes { get; set; }
        /// <summary>本局已交手 PvP 镜像 BoardId 历史（用于断线重连后延续单局去重约束）。</summary>
        public List<string>? RecentPvpOpponentBoardIds { get; set; }
        public bool HasVisitedFates { get; set; }
        public bool FatesUsed { get; set; }
        public string DataVersion { get; set; } = "5.0.0";

        public ERunState State { get; set; } = ERunState.Choice;
        public string? CurrentEncounterId { get; set; }
        public string? ParentEncounterTemplateId { get; set; }
        public string? ActiveEncounterCardInstanceId { get; set; }
        public uint RerollCost { get; set; } = 2;
        public uint? BaseRerollCost { get; set; }
        public bool FreeFirstShopRerollPending { get; set; }
        public uint RerollsRemaining { get; set; } = 3;
        public List<string> SelectionSet { get; set; } = new();
        public SelectionRulesSnapshotDto SelectionRules { get; set; } = new();
        public ushort UnlockedSlots { get; set; } = 0b00_0111_1000;

        public bool StartSelectionDone { get; set; }
        public bool PendingLevelUp { get; set; }
        public int PendingLevelUps { get; set; }
        public bool PendingAdvanceHourAfterLevelUp { get; set; }
        public List<string>? PendingOpeningEventIds { get; set; }
        public List<string>? TriggeredScheduledOfficialEventIds { get; set; }
        public string? ActiveOpeningEventId { get; set; }
        public List<string>? ActiveHextechIds { get; set; }
        public int HextechWholesaleDailyProcs { get; set; }
        public int HextechStageIndex { get; set; }
        public int PendingHextechStage { get; set; }
        public List<string>? HextechOfferIds { get; set; }
        public int HextechRerollsLeft { get; set; }
        public int HextechRerollCountInStage { get; set; }
        public bool IsInHextechSelection { get; set; }
        public int PendingEncounterExitXp { get; set; }
        public bool GainedHourXpThisHour { get; set; }
        public bool GainedAdvanceHourXpThisHour { get; set; }
        public uint? HourStartEffectsDispatchedDay { get; set; }
        public uint? HourStartEffectsDispatchedHour { get; set; }
        public int SelectionsMadeInCurrentContext { get; set; }
        public int? CurrentMaxSelections { get; set; }
        public Dictionary<string, int> ActiveShelfDiscounts { get; set; } = new();
        public Dictionary<string, int>? ActiveShelfOriginalPrices { get; set; }
        public Dictionary<string, double>? TakeoverChanceBonuses { get; set; }
        public bool PendingClearExpeditionAfterLoot { get; set; }
        public bool PendingAdvanceDayAfterMirrorLoot { get; set; }
        public bool PendingRerollNextChoiceEncounters { get; set; }
        public bool ZeroHourReturnAfterCombat { get; set; }
        public bool JulesLv8DualSocketGranted { get; set; }
        public int RngSeed { get; set; }
        public int MasterSeed { get; set; }
        public string? SeedText { get; set; }
        public bool IsCustomSeededRun { get; set; }
        public string? PinnedLineupName { get; set; }
        public Dictionary<string, int>? StreamOccurrences { get; set; }
        public int StreamOccurrenceStamp { get; set; }
        public int NextInstanceSeq { get; set; }
        public int BossRushWavesCleared { get; set; }
        public bool EndlessTenWinCelebrated { get; set; }
        public int DailyRerollSequence { get; set; }
        public int VisualBindingsRevision { get; set; }
        public Dictionary<string, string>? ActiveCombatOpponentCustomCardIds { get; set; }

        public Dictionary<string, int> PlayerAttributes { get; set; } = new();
        public Dictionary<string, double>? BasePlayerAttributes { get; set; }
        public Dictionary<string, double> PlayerHourAdd { get; set; } = new();
        public Dictionary<string, double> PlayerHourMult { get; set; } = new();
        public Dictionary<string, double>? PlayerHourAdditiveMult { get; set; }
        public Dictionary<string, double> PlayerDayAdd { get; set; } = new();
        public Dictionary<string, double> PlayerDayMult { get; set; } = new();
        public Dictionary<string, double>? PlayerDayAdditiveMult { get; set; }
        public Dictionary<string, double> PlayerAuraAdd { get; set; } = new();
        public Dictionary<string, double> PlayerAuraMult { get; set; } = new();
        public Dictionary<string, double>? PlayerAuraAdditiveMult { get; set; }
        public List<string> VisitedSingleSpawnEncounterIds { get; set; } = new();
        public List<string> VisitedDayEncounterIds { get; set; } = new();
        public List<string> OfferedDayEncounterIds { get; set; } = new();
        public List<string>? CurrentEncounterSeenTemplateIds { get; set; }
        public uint OfferedDayEncounterDay { get; set; }
        public uint OfferedDayEncounterLastHour { get; set; }
        public string? ActiveReplacementSetId { get; set; }
        public string? ActiveExpeditionId { get; set; }
        public string? ActiveExpeditionVariant { get; set; }
        public List<string> ExpeditionVisitedRoomIds { get; set; } = new();
        public string? CurrentBoardId { get; set; }

        // V4 奇境探险与版本乱战持久化字段
        public uint? HandLockedUntilPvpDay { get; set; }
        public string? HandLockedBannerZh { get; set; }
        public List<string>? ActiveStageEffects { get; set; }
        public string? ActiveStageBannerZh { get; set; }
        public List<string>? BlindBoxInstanceIds { get; set; }
        public string? ActiveTagFilter { get; set; }
        public List<string>? CompletedExpeditionSetIds { get; set; }
        public List<string>? PinnedHistoricalTemplates { get; set; }
        public int VersionRerollCount { get; set; }
        public string? ActiveGraftRecipeId { get; set; }
        public bool GraftStabilizerOwned { get; set; }
        public string? TrialFaultModuleId { get; set; }
        public int OpeningLagBurstMs { get; set; }
        public bool IsGoldenNostalgiaDay { get; set; }
        public string? DailyVersionChaosSummaryZh { get; set; }
        public List<string>? PendingTagBlindChoices { get; set; }
        public List<RunState.PlannedHandSwapOption>? PendingHandSwapPlans { get; set; }
        public int PendingShopFreeRerollsRemaining { get; set; }
        public List<string> ExclusionSet { get; set; } = new();
        public bool ExclusionSetInitialized { get; set; }
        public Dictionary<string, int> OpponentAttributes { get; set; } = new();
        public PvpOpponentSnapshotDto? CurrentPvpOpponent { get; set; }
        public PvpGhostPool.GhostBoard? PendingPvpGhost { get; set; }

        /// <summary>预留给 Wave 2 局外升级/事件中断压栈（SuspendedStates）的序列化栈。</summary>
        public List<SuspendedStateSnapshotDto> SuspendedStateStack { get; set; } = new();

        public List<CardSnapshotEntryDto> Cards { get; set; } = new();
    }

    public sealed class MonsterLootPageItemDto
    {
        public string TemplateId { get; set; } = "";
        public string Tier { get; set; } = "Bronze";
        public string? Enchantment { get; set; }
        public int SlotCost { get; set; } = 1;
        public bool IsTiny { get; set; }
    }

    public sealed class SelectionRulesSnapshotDto
    {
        public bool CanSelectMultiple { get; set; } = true;
        public bool SelectionIsFree { get; set; }
        public bool CanExit { get; set; } = true;
        public RerollRulesSnapshotDto? RerollRules { get; set; }
        public bool WillAutoSellOnExit { get; set; }
        public Guid? NextEncounterOnExit { get; set; }
    }

    public sealed class RerollRulesSnapshotDto
    {
        public int? TotalAllowedRerolls { get; set; }
        public int? CostIncrease { get; set; }
        public int? StartingCost { get; set; }
        public int? CostMax { get; set; }
    }

    public sealed class SuspendedStateSnapshotDto
    {
        public ERunState State { get; set; }
        public string? CurrentEncounterId { get; set; }
        public string? ParentEncounterTemplateId { get; set; }
        public string? ActiveEncounterCardInstanceId { get; set; }
        public CardSnapshotEntryDto? ActiveEncounterCard { get; set; }
        public List<string> SelectionSet { get; set; } = new();
        public SelectionRulesSnapshotDto? SelectionRules { get; set; }
        public uint RerollCost { get; set; }
        public uint? BaseRerollCost { get; set; }
        public uint RerollsRemaining { get; set; }
        public int SelectionsMadeInCurrentContext { get; set; }
        public int? CurrentMaxSelections { get; set; }
        public Dictionary<string, int> ActiveShelfDiscounts { get; set; } = new();
        public Dictionary<string, int>? ActiveShelfOriginalPrices { get; set; }
        public string? CurrentBoardId { get; set; }
        public List<List<MonsterLootPageItemDto>>? MonsterLootPages { get; set; }
        public int MonsterLootPageIndex { get; set; }
        public int PendingEncounterExitXp { get; set; }
        public List<string>? CurrentEncounterSeenTemplateIds { get; set; }
        public List<CardSnapshotEntryDto> SuspendedCards { get; set; } = new();
    }

    public sealed class PvpOpponentLoadoutSnapshotDto
    {
        public string? AccountId { get; set; }
        public string? BoardId { get; set; }
        public string? CarpetId { get; set; }
        public string? CardBackId { get; set; }
        public string? ToyId { get; set; }
        public string? StashId { get; set; }
        public string? BankId { get; set; }
        public string? AlbumId { get; set; }
        public List<string>? HeroSkinIds { get; set; }
        public List<string>? CardSkinIds { get; set; }
    }

    public sealed class PvpOpponentCollectionItemDto
    {
        public Guid Id { get; set; }
        public Guid ItemId { get; set; }
        public int? MintNumber { get; set; }
    }

    public sealed class PvpOpponentSnapshotDto
    {
        public string Name { get; set; } = "Unknown";
        public string TitlePrefix { get; set; } = "";
        public string TitleSuffix { get; set; } = "";
        public ERank? Rank { get; set; }
        public int Rating { get; set; }
        public int Division { get; set; }
        public uint Victories { get; set; }
        public int Prestige { get; set; }
        public int Level { get; set; }
        public EHero Hero { get; set; }
        public string? AccountId { get; set; }
        public PvpOpponentLoadoutSnapshotDto? PlayerLoadout { get; set; }
        public List<PvpOpponentCollectionItemDto>? PlayerCollection { get; set; }
    }

    public sealed class CardSnapshotEntryDto
    {
        public string InstanceId { get; set; } = "";
        public Guid TemplateId { get; set; }
        public string? CustomCardId { get; set; }
        public ECardType Type { get; set; } = ECardType.Item;
        public ECardSize Size { get; set; } = ECardSize.Medium;
        public ETier Tier { get; set; } = ETier.Bronze;
        public EEnchantmentType? Enchantment { get; set; }
        public ECombatantId? Owner { get; set; }
        public EContainerSocketId? Socket { get; set; }
        public EInventorySection? Section { get; set; }
        public ECardState State { get; set; } = ECardState.Alive;
        public bool IsFreeCandidate { get; set; }
        public bool IsPocketFoldApplied { get; set; }
        public List<EHero> Heroes { get; set; } = new();
        public List<ECardTag> Tags { get; set; } = new();
        public List<EHiddenTag> HiddenTags { get; set; } = new();
        public Dictionary<string, int> Attributes { get; set; } = new();

        // CardInstance 持久态与临时附魔/品阶分层字段（P1-30）
        public bool HasCoreCard { get; set; }
        public int StartSlot { get; set; } = -1;
        public string? CoreEnchantment { get; set; }
        public ETier? PermanentTier { get; set; }
        public bool HasEnchantmentLayers { get; set; }
        public string? PermanentEnchantment { get; set; }
        public string? DayEnchantment { get; set; }
        public string? HourEnchantment { get; set; }
        public List<string>? PermanentExtraEnchantments { get; set; }
        public List<string>? DayExtraEnchantments { get; set; }
        public List<string>? HourExtraEnchantments { get; set; }
        public bool IsDirectionReversed { get; set; }
        public string? SizeOverride { get; set; }
        public List<string>? BaseTagsOverride { get; set; }
        public Dictionary<string, double> PermanentAdd { get; set; } = new();
        public Dictionary<string, double> PermanentMult { get; set; } = new();
        public Dictionary<string, double>? PermanentAdditiveMult { get; set; }
        public Dictionary<string, double> HourAdd { get; set; } = new();
        public Dictionary<string, double> HourMult { get; set; } = new();
        public Dictionary<string, double>? HourAdditiveMult { get; set; }
        public Dictionary<string, double> DayAdd { get; set; } = new();
        public Dictionary<string, double> DayMult { get; set; } = new();
        public Dictionary<string, double>? DayAdditiveMult { get; set; }
        public List<string> ExtraTags { get; set; } = new();
        public List<string>? PermanentRemovedTags { get; set; }
        public List<string>? DayTags { get; set; }
        public List<string>? DayRemovedTags { get; set; }
        public List<string>? HourTags { get; set; }
        public List<string>? HourRemovedTags { get; set; }
        public Dictionary<string, double> QuestProgress { get; set; } = new();
        public List<string> CompletedQuests { get; set; } = new();
        public string? TransformReplacementTemplateId { get; set; }
        public GraftedCardData? GraftedData { get; set; }
    }

    /// <summary>P0-15：两阶段反序列化第一阶段轻量快照头 DTO（零 Cards 反序列化、零 GameDataRepository 访问）。</summary>
    public sealed record RunSnapshotHeader(
        string RunId,
        EPlayMode PlayMode,
        Guid? TournamentSessionId,
        ERunState State,
        bool StartSelectionDone,
        CustomRunRuleSet? CustomRules);

    /// <summary>P0-15：规范化 SelectedModIds（Trim → 去空白 → 忽略大小写去重 → 小写 Ordinal 升序）。</summary>
    public static List<string> NormalizeSelectedModIds(IEnumerable<string>? ids)
    {
        if (ids == null) return new List<string>();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string raw in ids)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string norm = raw.Trim().ToLowerInvariant();
            if (set.Add(norm))
                list.Add(norm);
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    /// <summary>P0-15：判定两组 SelectedModIds 经规范化后是否完全等价。</summary>
    public static bool AreModSetsEqual(IEnumerable<string>? a, IEnumerable<string>? b)
    {
        var na = NormalizeSelectedModIds(a);
        var nb = NormalizeSelectedModIds(b);
        if (na.Count != nb.Count) return false;
        for (int i = 0; i < na.Count; i++)
        {
            if (!string.Equals(na[i], nb[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// P0-15：第一阶段轻量只读快照头解析（仅读取顶层元字段与 CustomRules/fallbackRulesJson，
    /// 绝不反序列化 Cards、绝不触碰 GameDataRepository，以便先按快照自身 SelectedModIds 解析权威 Mod 上下文）。
    /// </summary>
    public static bool TryReadHeader(
        string? snapshotJson,
        string? fallbackRulesJson,
        out RunSnapshotHeader? header)
    {
        header = null;
        if (string.IsNullOrWhiteSpace(snapshotJson)) return false;

        static bool TryFindProp(JsonElement root, string name, out JsonElement prop)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    prop = p.Value;
                    return true;
                }
            }
            prop = default;
            return false;
        }

        static TEnum ReadEnum<TEnum>(JsonElement el, TEnum fallback) where TEnum : struct, Enum
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
                return (TEnum)Enum.ToObject(typeof(TEnum), num);
            if (el.ValueKind == JsonValueKind.String && Enum.TryParse<TEnum>(el.GetString(), ignoreCase: true, out var parsed))
                return parsed;
            return fallback;
        }

        try
        {
            using var doc = JsonDocument.Parse(snapshotJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            string runId = TryFindProp(root, "runId", out var runIdEl) && runIdEl.ValueKind == JsonValueKind.String
                ? (runIdEl.GetString() ?? "")
                : "";
            EPlayMode playMode = TryFindProp(root, "playMode", out var pmEl)
                ? ReadEnum(pmEl, EPlayMode.Unranked)
                : EPlayMode.Unranked;
            Guid? tourneyId = null;
            if (TryFindProp(root, "tournamentSessionId", out var tidEl) &&
                tidEl.ValueKind == JsonValueKind.String &&
                Guid.TryParse(tidEl.GetString(), out var parsedTid) &&
                parsedTid != Guid.Empty)
            {
                tourneyId = parsedTid;
            }
            ERunState state = TryFindProp(root, "state", out var stEl)
                ? ReadEnum(stEl, ERunState.Choice)
                : ERunState.Choice;
            bool starterDone = TryFindProp(root, "startSelectionDone", out var sdEl) &&
                (sdEl.ValueKind == JsonValueKind.True || (sdEl.ValueKind == JsonValueKind.Number && sdEl.TryGetInt32(out int n) && n != 0));

            CustomRunRuleSet? customRules = null;
            if (TryFindProp(root, "customRules", out var crEl) && crEl.ValueKind == JsonValueKind.Object)
            {
                try { customRules = JsonSerializer.Deserialize<CustomRunRuleSet>(crEl.GetRawText(), JsonOpts)?.CloneNormalized(extraMutators: null, preserveUnregisteredMutators: true); }
                catch { }
            }
            if (customRules == null && !string.IsNullOrWhiteSpace(fallbackRulesJson))
            {
                try { customRules = JsonSerializer.Deserialize<CustomRunRuleSet>(fallbackRulesJson, JsonOpts)?.CloneNormalized(extraMutators: null, preserveUnregisteredMutators: true); }
                catch { }
            }

            header = new RunSnapshotHeader(runId, playMode, tourneyId, state, starterDone, customRules);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>将 RunState 序列化为可落盘的 JSON 字符串。</summary>
    public static string Serialize(
        RunState run,
        bool? startSelectionDone = null,
        bool pendingLevelUp = false,
        IEnumerable<SuspendedStateSnapshotDto>? suspendedStates = null,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        var dto = SerializeToDto(run, startSelectionDone, pendingLevelUp, suspendedStates, extraMutators);
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    /// <summary>将 RunState 转换为强类型快照 DTO（便于单测与上层组合）。</summary>
    public static RunSnapshotDto SerializeToDto(
        RunState run,
        bool? startSelectionDone = null,
        bool pendingLevelUp = false,
        IEnumerable<SuspendedStateSnapshotDto>? suspendedStates = null,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        ArgumentNullException.ThrowIfNull(run);

        int effectivePendingLevelUps = run.PendingLevelUps > 0
            ? run.PendingLevelUps
            : (pendingLevelUp ? 1 : 0);

        var dto = new RunSnapshotDto
        {
            Version = 1,
            RunId = run.RunId ?? "",
            GameModeId = run.GameModeId,
            Hero = run.Hero,
            PlayMode = run.PlayMode,
            AccountId = run.AccountId,
            Username = string.IsNullOrEmpty(run.Username) ? null : run.Username,
            TournamentSessionId = run.TournamentSessionId,
            CustomRules = (run.CustomRules ?? new CustomRunRuleSet()).CloneNormalized(
                extraMutators,
                preserveUnregisteredMutators: extraMutators == null),
            TendencyLocked = run.TendencyLocked,
            MonsterLootPageIndex = run.MonsterLootPageIndex,
            Day = run.Day,
            Hour = run.Hour,
            Victories = run.Victories,
            Defeats = run.Defeats,
            LastCompletedPvpDay = run.LastCompletedPvpDay,
            RecentPvpOpponentHeroes = run.RecentPvpOpponentHeroes.Count > 0 ? new List<string>(run.RecentPvpOpponentHeroes) : null,
            RecentPvpOpponentBoardIds = run.RecentPvpOpponentBoardIds.Count > 0 ? new List<string>(run.RecentPvpOpponentBoardIds) : null,
            HasVisitedFates = run.FatesUsed,
            FatesUsed = run.FatesUsed,
            DataVersion = string.IsNullOrEmpty(run.DataVersion) ? "5.0.0" : run.DataVersion,
            State = run.State,
            CurrentEncounterId = run.CurrentEncounterId,
            ParentEncounterTemplateId = run.ParentEncounterTemplateId,
            ActiveEncounterCardInstanceId = run.ActiveEncounterCardInstanceId,
            RerollCost = run.RerollCost,
            BaseRerollCost = run.BaseRerollCost,
            FreeFirstShopRerollPending = run.FreeFirstShopRerollPending,
            RerollsRemaining = run.RerollsRemaining,
            SelectionSet = new List<string>(run.SelectionSet),
            SelectionRules = ToRulesDto(run.SelectionRules),
            UnlockedSlots = run.UnlockedSlots,
            StartSelectionDone = startSelectionDone ?? (run.StartSelectionDone || run.Day > 1 || run.Hour > 1),
            PendingLevelUp = effectivePendingLevelUps > 0,
            PendingLevelUps = effectivePendingLevelUps,
            PendingAdvanceHourAfterLevelUp = run.PendingAdvanceHourAfterLevelUp,
            PendingEncounterExitXp = Math.Max(0, run.PendingEncounterExitXp),
            GainedHourXpThisHour = run.GainedHourXpThisHour,
            GainedAdvanceHourXpThisHour = run.GainedAdvanceHourXpThisHour,
            HourStartEffectsDispatchedDay = run.HourStartEffectsDispatchedFor?.Day,
            HourStartEffectsDispatchedHour = run.HourStartEffectsDispatchedFor?.Hour,
            SelectionsMadeInCurrentContext = run.SelectionsMadeInCurrentContext,
            CurrentMaxSelections = run.CurrentMaxSelections,
            PendingClearExpeditionAfterLoot = run.PendingClearExpeditionAfterLoot,
            PendingAdvanceDayAfterMirrorLoot = run.PendingAdvanceDayAfterMirrorLoot,
            PendingRerollNextChoiceEncounters = run.PendingRerollNextChoiceEncounters,
            ZeroHourReturnAfterCombat = run.ZeroHourReturnAfterCombat,
            JulesLv8DualSocketGranted = run.JulesLv8DualSocketGranted,
            RngSeed = run.RngSeed,
            MasterSeed = run.MasterSeed,
            SeedText = run.SeedText,
            IsCustomSeededRun = run.IsCustomSeededRun,
            PinnedLineupName = run.PinnedLineupName,
            StreamOccurrenceStamp = run.StreamOccurrenceStamp,
            NextInstanceSeq = run.NextInstanceSeq,
            BossRushWavesCleared = run.BossRushWavesCleared,
            EndlessTenWinCelebrated = run.EndlessTenWinCelebrated,
            DailyRerollSequence = run.DailyRerollSequence,
            VisualBindingsRevision = run.VisualBindingsRevision,
            PendingOpeningEventIds = run.PendingOpeningEventIds.Count > 0 ? new List<string>(run.PendingOpeningEventIds) : null,
            TriggeredScheduledOfficialEventIds = run.TriggeredScheduledOfficialEventIds.Count > 0 ? new List<string>(run.TriggeredScheduledOfficialEventIds) : null,
            ActiveOpeningEventId = run.ActiveOpeningEventId,
            ActiveHextechIds = run.ActiveHextechIds.Count > 0 ? new List<string>(run.ActiveHextechIds) : null,
            HextechWholesaleDailyProcs = Math.Max(0, run.HextechWholesaleDailyProcs),
            HextechStageIndex = run.HextechStageIndex,
            PendingHextechStage = run.PendingHextechStage,
            HextechOfferIds = run.HextechOfferIds.Count > 0 ? new List<string>(run.HextechOfferIds) : null,
            HextechRerollsLeft = run.HextechRerollsLeft,
            HextechRerollCountInStage = run.HextechRerollCountInStage,
            IsInHextechSelection = run.IsInHextechSelection,
            PendingPvpGhost = run.PendingPvpGhost,
            ActiveReplacementSetId = run.ActiveReplacementSetId,
            ActiveExpeditionId = run.ActiveExpeditionId,
            ActiveExpeditionVariant = run.ActiveExpeditionVariant,
            CurrentBoardId = run.CurrentBoardId,
            HandLockedUntilPvpDay = run.HandLockedUntilPvpDay,
            HandLockedBannerZh = run.HandLockedBannerZh,
            ActiveStageEffects = run.ActiveStageEffects.Count > 0 ? new List<string>(run.ActiveStageEffects) : null,
            ActiveStageBannerZh = run.ActiveStageBannerZh,
            BlindBoxInstanceIds = run.BlindBoxInstanceIds.Count > 0 ? run.BlindBoxInstanceIds.ToList() : null,
            ActiveTagFilter = run.ActiveTagFilter,
            CompletedExpeditionSetIds = run.CompletedExpeditionSetIds.Count > 0 ? new List<string>(run.CompletedExpeditionSetIds) : null,
            PinnedHistoricalTemplates = run.PinnedHistoricalTemplates.Count > 0 ? run.PinnedHistoricalTemplates.ToList() : null,
            VersionRerollCount = run.VersionRerollCount,
            ActiveGraftRecipeId = run.ActiveGraftRecipeId,
            GraftStabilizerOwned = run.GraftStabilizerOwned,
            TrialFaultModuleId = run.TrialFaultModuleId,
            OpeningLagBurstMs = run.OpeningLagBurstMs,
            IsGoldenNostalgiaDay = run.IsGoldenNostalgiaDay,
            DailyVersionChaosSummaryZh = run.DailyVersionChaosSummaryZh,
            PendingTagBlindChoices = run.PendingTagBlindChoices.Count > 0 ? new List<string>(run.PendingTagBlindChoices) : null,
            PendingHandSwapPlans = run.PendingHandSwapPlans.Count > 0
                ? run.PendingHandSwapPlans.Select(p => new RunState.PlannedHandSwapOption
                {
                    OptionIndex = p.OptionIndex,
                    SummaryZh = p.SummaryZh,
                    InvolvedInstanceIds = new List<string>(p.InvolvedInstanceIds),
                    TargetSlots = new List<int>(p.TargetSlots),
                }).ToList()
                : null,
            PendingShopFreeRerollsRemaining = run.PendingShopFreeRerollsRemaining,
        };

        foreach (var kv in run.ActiveShelfDiscounts)
            dto.ActiveShelfDiscounts[kv.Key] = kv.Value;
        if (run.ActiveShelfOriginalPrices.Count > 0)
        {
            dto.ActiveShelfOriginalPrices = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in run.ActiveShelfOriginalPrices)
                dto.ActiveShelfOriginalPrices[kv.Key] = kv.Value;
        }
        if (run.ActiveCombatOpponentCustomCardIds.Count > 0)
        {
            dto.ActiveCombatOpponentCustomCardIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in run.ActiveCombatOpponentCustomCardIds)
                dto.ActiveCombatOpponentCustomCardIds[kv.Key] = kv.Value;
        }
        if (run.TakeoverChanceBonuses.Count > 0)
        {
            dto.TakeoverChanceBonuses = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in run.TakeoverChanceBonuses)
                dto.TakeoverChanceBonuses[kv.Key] = kv.Value;
        }
        if (run.StreamOccurrences.Count > 0)
        {
            dto.StreamOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in run.StreamOccurrences)
                dto.StreamOccurrences[kv.Key] = kv.Value;
        }

        foreach (string expRoomId in run.ExpeditionVisitedRoomIds)
            dto.ExpeditionVisitedRoomIds.Add(expRoomId);

        foreach (var kv in run.PlayerAttributes)
            dto.PlayerAttributes[kv.Key.ToString()] = kv.Value;

        if (run.BasePlayerAttributes.Count > 0)
        {
            dto.BasePlayerAttributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            CopyDoubleDict(run.BasePlayerAttributes, dto.BasePlayerAttributes);
        }

        CopyDoubleDict(run.PlayerHourAdd, dto.PlayerHourAdd);
        CopyDoubleDict(run.PlayerHourMult, dto.PlayerHourMult);
        if (run.PlayerHourAdditiveMult.Count > 0)
        {
            dto.PlayerHourAdditiveMult = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            CopyDoubleDict(run.PlayerHourAdditiveMult, dto.PlayerHourAdditiveMult);
        }
        CopyDoubleDict(run.PlayerDayAdd, dto.PlayerDayAdd);
        CopyDoubleDict(run.PlayerDayMult, dto.PlayerDayMult);
        if (run.PlayerDayAdditiveMult.Count > 0)
        {
            dto.PlayerDayAdditiveMult = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            CopyDoubleDict(run.PlayerDayAdditiveMult, dto.PlayerDayAdditiveMult);
        }

        foreach (var kv in run.PlayerAuraAdd)
            dto.PlayerAuraAdd[kv.Key] = kv.Value;

        foreach (var kv in run.PlayerAuraMult)
            dto.PlayerAuraMult[kv.Key] = kv.Value;
        if (run.PlayerAuraAdditiveMult.Count > 0)
        {
            dto.PlayerAuraAdditiveMult = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            CopyDoubleDict(run.PlayerAuraAdditiveMult, dto.PlayerAuraAdditiveMult);
        }

        foreach (string visited in run.VisitedSingleSpawnEncounterIds)
            dto.VisitedSingleSpawnEncounterIds.Add(visited);

        foreach (string visitedDay in run.VisitedDayEncounterIds)
            dto.VisitedDayEncounterIds.Add(visitedDay);

        foreach (string offeredDay in run.OfferedDayEncounterIds)
            dto.OfferedDayEncounterIds.Add(offeredDay);
        if (run.CurrentEncounterSeenTemplateIds.Count > 0)
            dto.CurrentEncounterSeenTemplateIds = run.CurrentEncounterSeenTemplateIds.ToList();
        dto.OfferedDayEncounterDay = run.OfferedDayEncounterDay;
        dto.OfferedDayEncounterLastHour = run.OfferedDayEncounterLastHour;

        dto.ExclusionSetInitialized = run.ExclusionSetInitialized;
        foreach (string excludedId in run.ExclusionSet)
            dto.ExclusionSet.Add(excludedId);

        foreach (var kv in run.OpponentAttributes)
            dto.OpponentAttributes[kv.Key.ToString()] = kv.Value;

        if (run.CurrentPvpOpponent != null)
        {
            var opp = run.CurrentPvpOpponent;
            PvpOpponentLoadoutSnapshotDto? loadoutDto = null;
            if (opp.PlayerLoadout != null)
            {
                loadoutDto = new PvpOpponentLoadoutSnapshotDto
                {
                    AccountId = opp.PlayerLoadout.accountId,
                    BoardId = opp.PlayerLoadout.boardId,
                    CarpetId = opp.PlayerLoadout.carpetId,
                    CardBackId = opp.PlayerLoadout.cardBackId,
                    ToyId = opp.PlayerLoadout.toyId,
                    StashId = opp.PlayerLoadout.stashId,
                    BankId = opp.PlayerLoadout.bankId,
                    AlbumId = opp.PlayerLoadout.albumId,
                    HeroSkinIds = opp.PlayerLoadout.heroSkinIds != null ? new List<string>(opp.PlayerLoadout.heroSkinIds) : null,
                    CardSkinIds = opp.PlayerLoadout.cardSkinIds != null ? new List<string>(opp.PlayerLoadout.cardSkinIds) : null,
                };
            }
            List<PvpOpponentCollectionItemDto>? collectionDto = null;
            if (opp.PlayerCollection is { Count: > 0 })
            {
                collectionDto = opp.PlayerCollection
                    .Select(ci => new PvpOpponentCollectionItemDto
                    {
                        Id = ci.Id,
                        ItemId = ci.ItemId,
                        MintNumber = ci.MintNumber,
                    })
                    .ToList();
            }

            dto.CurrentPvpOpponent = new PvpOpponentSnapshotDto
            {
                Name = opp.Name,
                TitlePrefix = opp.TitlePrefix,
                TitleSuffix = opp.TitleSuffix,
                Rank = opp.Rank,
                Rating = opp.Rating,
                Division = opp.Division,
                Victories = opp.Victories,
                Prestige = opp.Prestige,
                Level = opp.Level,
                Hero = opp.Hero,
                AccountId = opp.PlayerLoadout?.accountId,
                PlayerLoadout = loadoutDto,
                PlayerCollection = collectionDto,
            };
        }

        if (suspendedStates != null)
        {
            dto.SuspendedStateStack.AddRange(suspendedStates);
        }
        else if (run.SuspendedStates.Count > 0)
        {
            // Stack<T> 默认从栈顶枚举；反序写入以保持栈底→栈顶顺序，反序列化逐个 Push 即可原样恢复
            foreach (var s in run.SuspendedStates.Reverse())
            {
                var sDto = new SuspendedStateSnapshotDto
                {
                    State = s.State,
                    CurrentEncounterId = s.CurrentEncounterId,
                    ParentEncounterTemplateId = s.ParentEncounterTemplateId,
                    ActiveEncounterCardInstanceId = s.ActiveEncounterCardInstanceId,
                    ActiveEncounterCard = s.ActiveEncounterCard != null ? ToCardDto(s.ActiveEncounterCard) : null,
                    SelectionSet = new List<string>(s.SelectionSet),
                    SelectionRules = ToRulesDto(s.SelectionRules),
                    RerollCost = s.RerollCost,
                    BaseRerollCost = s.BaseRerollCost,
                    RerollsRemaining = s.RerollsRemaining,
                    SelectionsMadeInCurrentContext = s.SelectionsMadeInCurrentContext,
                    CurrentMaxSelections = s.CurrentMaxSelections,
                    CurrentBoardId = s.CurrentBoardId,
                    MonsterLootPageIndex = Math.Max(0, s.MonsterLootPageIndex),
                    PendingEncounterExitXp = Math.Max(0, s.PendingEncounterExitXp),
                };
                foreach (var kv in s.ActiveShelfDiscounts)
                    sDto.ActiveShelfDiscounts[kv.Key] = kv.Value;
                if (s.ActiveShelfOriginalPrices.Count > 0)
                {
                    sDto.ActiveShelfOriginalPrices = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var kv in s.ActiveShelfOriginalPrices)
                        sDto.ActiveShelfOriginalPrices[kv.Key] = kv.Value;
                }
                if (s.CurrentEncounterSeenTemplateIds.Count > 0)
                {
                    sDto.CurrentEncounterSeenTemplateIds = new List<string>(s.CurrentEncounterSeenTemplateIds);
                }
                if (s.MonsterLootPages.Count > 0)
                {
                    sDto.MonsterLootPages = s.MonsterLootPages
                        .Select(page => page.Select(item => new MonsterLootPageItemDto
                        {
                            TemplateId = item.TemplateId,
                            Tier = item.Tier,
                            Enchantment = item.Enchantment,
                            SlotCost = item.SlotCost,
                            IsTiny = item.IsTiny,
                        }).ToList())
                        .ToList();
                }
                foreach (var sc in s.SuspendedCards)
                    sDto.SuspendedCards.Add(ToCardDto(sc));
                dto.SuspendedStateStack.Add(sDto);
            }
        }

        if (run.MonsterLootPages.Count > 0)
        {
            dto.MonsterLootPages = run.MonsterLootPages
                .Select(page => page.Select(item => new MonsterLootPageItemDto
                {
                    TemplateId = item.TemplateId,
                    Tier = item.Tier,
                    Enchantment = item.Enchantment,
                    SlotCost = item.SlotCost,
                    IsTiny = item.IsTiny,
                }).ToList())
                .ToList();
        }

        foreach (var card in run.Cards.Values)
            dto.Cards.Add(ToCardDto(card));

        return dto;
    }

    /// <summary>尝试反序列化快照 JSON，旧版非 JSON 文本或损坏数据会安全返回 false。</summary>
    public static bool TryDeserialize(
        string? json,
        GameDataRepository? repo,
        out RunState? run,
        out RunSnapshotDto? snapshot,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        run = null;
        snapshot = null;
        if (string.IsNullOrWhiteSpace(json)) return false;

        string trimmed = json.TrimStart();
        if (!trimmed.StartsWith('{')) return false;

        try
        {
            snapshot = JsonSerializer.Deserialize<RunSnapshotDto>(json, JsonOpts);
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.RunId))
                return false;

            run = DeserializeFromDto(snapshot, repo, extraMutators);
            return true;
        }
        catch
        {
            run = null;
            snapshot = null;
            return false;
        }
    }

    /// <summary>从 JSON 字符串反序列化完整 RunState 并重建 HandGrid 与 StashGrid。</summary>
    public static RunState Deserialize(
        string json,
        GameDataRepository? repo,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        if (!TryDeserialize(json, repo, out var run, out _, extraMutators) || run == null)
            throw new InvalidOperationException("Invalid run snapshot JSON.");
        return run;
    }

    /// <summary>从 RunSnapshotDto 重建完整 RunState、CardEntry、CardInstance、HandGrid 与 StashGrid。</summary>
    public static RunState DeserializeFromDto(
        RunSnapshotDto dto,
        GameDataRepository? repo,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        ArgumentNullException.ThrowIfNull(dto);

        int restoredPendingLevelUps = dto.PendingLevelUps > 0
            ? dto.PendingLevelUps
            : (dto.PendingLevelUp ? 1 : 0);

        uint restoredLastPvpDay = dto.LastCompletedPvpDay ?? (
            dto.Day > 0 &&
            (dto.CustomRules?.SpecialModeId ?? ESpecialModeId.Standard) != ESpecialModeId.BossRush &&
            dto.Victories + dto.Defeats >= dto.Day
                ? dto.Day
                : 0u);

        var run = new RunState
        {
            RunId = dto.RunId,
            GameModeId = dto.GameModeId,
            Hero = dto.Hero,
            PlayMode = dto.PlayMode,
            AccountId = dto.AccountId,
            Username = dto.Username ?? string.Empty,
            TournamentSessionId = dto.TournamentSessionId,
            CustomRules = (dto.CustomRules ?? new CustomRunRuleSet()).CloneNormalized(
                extraMutators,
                preserveUnregisteredMutators: extraMutators == null),
            // D2-P1-14：收紧 TendencyLocked 恢复判定（移除过宽的 dto.State != ERunState.Choice，防止 Day 1 Hour 1 开场 Encounter 未选卡即误锁）
            TendencyLocked = dto.TendencyLocked
                || dto.Day > 1
                || dto.Hour > 1
                || dto.StartSelectionDone
                || dto.SelectionsMadeInCurrentContext > 0,
            MonsterLootPageIndex = Math.Max(0, dto.MonsterLootPageIndex),
            Day = Math.Max(1u, dto.Day),
            Hour = Math.Max(1u, dto.Hour),
            Victories = dto.Victories,
            Defeats = dto.Defeats,
            LastCompletedPvpDay = restoredLastPvpDay,
            FatesUsed = dto.FatesUsed || dto.HasVisitedFates,
            DataVersion = string.IsNullOrEmpty(dto.DataVersion) ? "5.0.0" : dto.DataVersion,
            State = dto.State,
            CurrentEncounterId = dto.CurrentEncounterId,
            ParentEncounterTemplateId = dto.ParentEncounterTemplateId,
            ActiveEncounterCardInstanceId = dto.ActiveEncounterCardInstanceId,
            ExclusionSetInitialized = dto.ExclusionSetInitialized,
            RerollCost = dto.RerollCost,
            BaseRerollCost = dto.BaseRerollCost,
            FreeFirstShopRerollPending = dto.FreeFirstShopRerollPending,
            RerollsRemaining = dto.RerollsRemaining,
            UnlockedSlots = dto.UnlockedSlots == 0 ? (ushort)0b00_0111_1000 : dto.UnlockedSlots,
            PendingLevelUps = restoredPendingLevelUps,
            PendingAdvanceHourAfterLevelUp = dto.PendingAdvanceHourAfterLevelUp,
            PendingEncounterExitXp = Math.Max(0, dto.PendingEncounterExitXp),
            GainedHourXpThisHour = dto.GainedHourXpThisHour,
            GainedAdvanceHourXpThisHour = dto.GainedAdvanceHourXpThisHour,
            HourStartEffectsDispatchedFor = dto.HourStartEffectsDispatchedDay.HasValue && dto.HourStartEffectsDispatchedHour.HasValue
                ? (dto.HourStartEffectsDispatchedDay.Value, dto.HourStartEffectsDispatchedHour.Value)
                : null,
            SelectionsMadeInCurrentContext = Math.Max(0, dto.SelectionsMadeInCurrentContext),
            CurrentMaxSelections = dto.CurrentMaxSelections.HasValue ? Math.Max(1, dto.CurrentMaxSelections.Value) : null,
            StartSelectionDone = dto.StartSelectionDone,
            PendingClearExpeditionAfterLoot = dto.PendingClearExpeditionAfterLoot,
            PendingAdvanceDayAfterMirrorLoot = dto.PendingAdvanceDayAfterMirrorLoot,
            PendingRerollNextChoiceEncounters = dto.PendingRerollNextChoiceEncounters,
            RngSeed = dto.RngSeed,
            MasterSeed = dto.MasterSeed,
            SeedText = dto.SeedText,
            IsCustomSeededRun = dto.IsCustomSeededRun,
            ZeroHourReturnAfterCombat = dto.ZeroHourReturnAfterCombat,
            JulesLv8DualSocketGranted = dto.JulesLv8DualSocketGranted,
            PinnedLineupName = dto.PinnedLineupName,
            StreamOccurrenceStamp = dto.StreamOccurrenceStamp,
            NextInstanceSeq = Math.Max(0, dto.NextInstanceSeq),
            BossRushWavesCleared = Math.Max(0, dto.BossRushWavesCleared),
            EndlessTenWinCelebrated = dto.EndlessTenWinCelebrated,
            DailyRerollSequence = Math.Max(0, dto.DailyRerollSequence),
            VisualBindingsRevision = Math.Max(0, dto.VisualBindingsRevision),
            ActiveOpeningEventId = string.IsNullOrWhiteSpace(dto.ActiveOpeningEventId) ? null : dto.ActiveOpeningEventId.Trim(),
            HextechStageIndex = Math.Max(0, dto.HextechStageIndex),
            PendingHextechStage = Math.Max(0, dto.PendingHextechStage),
            HextechRerollsLeft = Math.Max(0, dto.HextechRerollsLeft),
            HextechRerollCountInStage = Math.Max(0, dto.HextechRerollCountInStage),
            IsInHextechSelection = dto.IsInHextechSelection,
            PendingPvpGhost = dto.PendingPvpGhost,
            ActiveReplacementSetId = dto.ActiveReplacementSetId
                ?? ShopEngine.TryResolveReplacementSetIdForExpedition(dto.ActiveExpeditionId, dto.ActiveExpeditionVariant),
            ActiveExpeditionId = dto.ActiveExpeditionId,
            ActiveExpeditionVariant = dto.ActiveExpeditionVariant,
            CurrentBoardId = dto.CurrentBoardId,
            HandLockedUntilPvpDay = dto.HandLockedUntilPvpDay,
            HandLockedBannerZh = dto.HandLockedBannerZh,
            ActiveStageBannerZh = dto.ActiveStageBannerZh,
            ActiveTagFilter = dto.ActiveTagFilter,
            VersionRerollCount = Math.Max(0, dto.VersionRerollCount),
            ActiveGraftRecipeId = dto.ActiveGraftRecipeId,
            GraftStabilizerOwned = dto.GraftStabilizerOwned,
            TrialFaultModuleId = dto.TrialFaultModuleId,
            OpeningLagBurstMs = Math.Clamp(dto.OpeningLagBurstMs, 0, 5000),
            IsGoldenNostalgiaDay = dto.IsGoldenNostalgiaDay,
            DailyVersionChaosSummaryZh = dto.DailyVersionChaosSummaryZh,
            PendingShopFreeRerollsRemaining = Math.Max(0, dto.PendingShopFreeRerollsRemaining),
        };

        if (dto.ActiveStageEffects != null)
        {
            foreach (string eff in dto.ActiveStageEffects)
                run.AddStageEffect(eff);
        }
        if (dto.BlindBoxInstanceIds != null)
        {
            foreach (string bid in dto.BlindBoxInstanceIds)
            {
                if (!string.IsNullOrWhiteSpace(bid))
                    run.BlindBoxInstanceIds.Add(bid.Trim());
            }
        }
        if (dto.CompletedExpeditionSetIds != null)
        {
            foreach (string cid in dto.CompletedExpeditionSetIds)
            {
                if (!string.IsNullOrWhiteSpace(cid) && !run.CompletedExpeditionSetIds.Contains(cid.Trim(), StringComparer.OrdinalIgnoreCase))
                    run.CompletedExpeditionSetIds.Add(cid.Trim());
            }
        }
        if (dto.PinnedHistoricalTemplates != null)
        {
            foreach (string pid in dto.PinnedHistoricalTemplates)
            {
                if (!string.IsNullOrWhiteSpace(pid))
                    run.PinnedHistoricalTemplates.Add(pid.Trim());
            }
        }
        if (dto.PendingTagBlindChoices != null)
        {
            foreach (string tag in dto.PendingTagBlindChoices)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                    run.PendingTagBlindChoices.Add(tag.Trim());
            }
        }
        if (dto.PendingHandSwapPlans != null)
        {
            foreach (var plan in dto.PendingHandSwapPlans)
            {
                if (plan == null) continue;
                run.PendingHandSwapPlans.Add(new RunState.PlannedHandSwapOption
                {
                    OptionIndex = plan.OptionIndex,
                    SummaryZh = plan.SummaryZh ?? string.Empty,
                    InvolvedInstanceIds = plan.InvolvedInstanceIds != null ? new List<string>(plan.InvolvedInstanceIds) : new List<string>(),
                    TargetSlots = plan.TargetSlots != null ? new List<int>(plan.TargetSlots) : new List<int>(),
                });
            }
        }

        if (dto.RecentPvpOpponentHeroes != null)
        {
            foreach (string h in dto.RecentPvpOpponentHeroes)
            {
                if (!string.IsNullOrWhiteSpace(h))
                    run.RecentPvpOpponentHeroes.Add(h.Trim());
            }
        }
        if (dto.RecentPvpOpponentBoardIds != null)
        {
            foreach (string boardId in dto.RecentPvpOpponentBoardIds)
            {
                if (!string.IsNullOrWhiteSpace(boardId))
                    run.RecentPvpOpponentBoardIds.Add(boardId.Trim());
            }
        }
        if (dto.PendingOpeningEventIds != null)
        {
            foreach (string evId in dto.PendingOpeningEventIds)
            {
                if (!string.IsNullOrWhiteSpace(evId))
                    run.PendingOpeningEventIds.Add(evId.Trim());
            }
        }
        if (dto.TriggeredScheduledOfficialEventIds != null)
        {
            foreach (string evId in dto.TriggeredScheduledOfficialEventIds)
            {
                if (!string.IsNullOrWhiteSpace(evId))
                    run.TriggeredScheduledOfficialEventIds.Add(evId.Trim());
            }
        }
        if (dto.ActiveHextechIds != null)
        {
            foreach (string hxId in dto.ActiveHextechIds)
            {
                if (!string.IsNullOrWhiteSpace(hxId) && !run.ActiveHextechIds.Contains(hxId.Trim(), StringComparer.OrdinalIgnoreCase))
                    run.ActiveHextechIds.Add(hxId.Trim());
            }
        }
        run.HextechWholesaleDailyProcs = Math.Max(0, dto.HextechWholesaleDailyProcs);
        if (dto.HextechOfferIds != null)
        {
            foreach (string offerId in dto.HextechOfferIds)
            {
                if (!string.IsNullOrWhiteSpace(offerId))
                    run.HextechOfferIds.Add(offerId.Trim());
            }
        }
        if (dto.ActiveShelfDiscounts != null)
        {
            foreach (var kv in dto.ActiveShelfDiscounts)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    run.ActiveShelfDiscounts[kv.Key] = Math.Max(0, kv.Value);
            }
        }
        if (dto.ActiveShelfOriginalPrices != null)
        {
            foreach (var kv in dto.ActiveShelfOriginalPrices)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    run.ActiveShelfOriginalPrices[kv.Key] = Math.Max(0, kv.Value);
            }
        }
        if (dto.ActiveCombatOpponentCustomCardIds != null)
        {
            foreach (var kv in dto.ActiveCombatOpponentCustomCardIds)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    run.ActiveCombatOpponentCustomCardIds[kv.Key] = kv.Value;
            }
        }

        if (dto.TakeoverChanceBonuses != null)
        {
            foreach (var kv in dto.TakeoverChanceBonuses)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && double.IsFinite(kv.Value) && kv.Value > 0)
                    run.TakeoverChanceBonuses[kv.Key] = Math.Min(1.0, kv.Value);
            }
        }
        if (dto.StreamOccurrences != null)
        {
            foreach (var kv in dto.StreamOccurrences)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                    run.StreamOccurrences[kv.Key] = kv.Value;
            }
        }

        if (dto.ExpeditionVisitedRoomIds != null)
        {
            foreach (string expRoomId in dto.ExpeditionVisitedRoomIds)
            {
                if (!string.IsNullOrWhiteSpace(expRoomId))
                    run.ExpeditionVisitedRoomIds.Add(expRoomId);
            }
        }

        if (dto.MonsterLootPages is { Count: > 0 })
        {
            foreach (var page in dto.MonsterLootPages)
            {
                if (page == null) continue;
                var restoredPage = new List<RunState.MonsterLootPageItemState>();
                foreach (var item in page)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.TemplateId)) continue;
                    restoredPage.Add(new RunState.MonsterLootPageItemState(
                        item.TemplateId,
                        string.IsNullOrWhiteSpace(item.Tier) ? "Bronze" : item.Tier,
                        item.Enchantment,
                        Math.Max(1, item.SlotCost),
                        item.IsTiny));
                }
                if (restoredPage.Count > 0)
                    run.MonsterLootPages.Add(restoredPage);
            }
            if (run.MonsterLootPages.Count > 0)
                run.MonsterLootPageIndex = Math.Clamp(run.MonsterLootPageIndex, 0, run.MonsterLootPages.Count - 1);
            else
                run.MonsterLootPageIndex = 0;
        }

        if (dto.SelectionSet != null)
            run.SelectionSet.AddRange(dto.SelectionSet);

        if (dto.SelectionRules != null)
            run.SelectionRules = FromRulesDto(dto.SelectionRules);

        if (dto.PlayerAttributes is { Count: > 0 })
        {
            run.PlayerAttributes.Clear();
            foreach (var kv in dto.PlayerAttributes)
            {
                if (Enum.TryParse<EPlayerAttributeType>(kv.Key, true, out var pa))
                    run.PlayerAttributes[pa] = kv.Value;
            }
        }

        CopyDoubleDict(dto.BasePlayerAttributes, run.BasePlayerAttributes);
        CopyDoubleDict(dto.PlayerHourAdd, run.PlayerHourAdd);
        CopyDoubleDict(dto.PlayerHourMult, run.PlayerHourMult);
        CopyDoubleDict(dto.PlayerHourAdditiveMult, run.PlayerHourAdditiveMult);
        CopyDoubleDict(dto.PlayerDayAdd, run.PlayerDayAdd);
        CopyDoubleDict(dto.PlayerDayMult, run.PlayerDayMult);
        CopyDoubleDict(dto.PlayerDayAdditiveMult, run.PlayerDayAdditiveMult);
        CopyDoubleDict(dto.PlayerAuraAdd, run.PlayerAuraAdd);
        CopyDoubleDict(dto.PlayerAuraMult, run.PlayerAuraMult);
        CopyDoubleDict(dto.PlayerAuraAdditiveMult, run.PlayerAuraAdditiveMult);
        // 与持久化快照中的 PlayerAttributes 对齐初始推导基准，防止反序列化后首轮误判外部篡改
        if (run.BasePlayerAttributes.Count > 0)
        {
            foreach (var kv in run.PlayerAttributes)
                run.LastDerivedPlayerAttributes[kv.Key] = kv.Value;
        }

        if (dto.VisitedSingleSpawnEncounterIds != null)
        {
            foreach (string visited in dto.VisitedSingleSpawnEncounterIds)
            {
                if (!string.IsNullOrWhiteSpace(visited))
                    run.VisitedSingleSpawnEncounterIds.Add(visited);
            }
        }

        if (dto.VisitedDayEncounterIds != null)
        {
            foreach (string visitedDay in dto.VisitedDayEncounterIds)
            {
                if (!string.IsNullOrWhiteSpace(visitedDay))
                    run.VisitedDayEncounterIds.Add(visitedDay);
            }
        }

        if (dto.OfferedDayEncounterIds != null)
        {
            foreach (string offeredDay in dto.OfferedDayEncounterIds)
            {
                if (!string.IsNullOrWhiteSpace(offeredDay))
                    run.OfferedDayEncounterIds.Add(offeredDay);
            }
        }
        if (dto.CurrentEncounterSeenTemplateIds != null)
        {
            foreach (string seenTplId in dto.CurrentEncounterSeenTemplateIds)
            {
                if (!string.IsNullOrWhiteSpace(seenTplId))
                    run.CurrentEncounterSeenTemplateIds.Add(seenTplId);
            }
        }
        run.OfferedDayEncounterDay = dto.OfferedDayEncounterDay;
        run.OfferedDayEncounterLastHour = dto.OfferedDayEncounterLastHour;

        if (dto.ExclusionSet != null)
        {
            foreach (string excludedId in dto.ExclusionSet)
            {
                if (!string.IsNullOrWhiteSpace(excludedId))
                    run.ExclusionSet.Add(excludedId);
            }
            if (dto.ExclusionSet.Count > 0)
                run.ExclusionSetInitialized = true;
        }

        if (dto.OpponentAttributes is { Count: > 0 })
        {
            run.OpponentAttributes.Clear();
            foreach (var kv in dto.OpponentAttributes)
            {
                if (Enum.TryParse<EPlayerAttributeType>(kv.Key, true, out var oa))
                    run.OpponentAttributes[oa] = kv.Value;
            }
            if (!run.OpponentAttributes.ContainsKey(EPlayerAttributeType.Gold))
                run.OpponentAttributes[EPlayerAttributeType.Gold] = 0;
            if (!run.OpponentAttributes.TryGetValue(EPlayerAttributeType.Income, out int oppInc) || oppInc < 0)
                run.OpponentAttributes[EPlayerAttributeType.Income] = Math.Max(0, run.CustomRules?.StartingIncome ?? GameDefaults.StartingIncome);
        }
        else if (run.State is not (ERunState.Combat or ERunState.PVPCombat))
        {
            // 非战斗态且快照未保存对手属性时，显式清空默认初始化的 15 个假对手属性以保证往返幂等性
            run.OpponentAttributes.Clear();
        }

        if (dto.CurrentPvpOpponent != null)
        {
            var oppDto = dto.CurrentPvpOpponent;
            BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout? loadout = null;
            if (oppDto.PlayerLoadout != null)
            {
                static string? SanitizeSavedLoadoutSlot(string? raw)
                {
                    if (raw == null) return null;
                    if (RunEngine.IsLegacyDefaultPseudoLoadoutId(raw)) return string.Empty;
                    return raw;
                }

                var safeHeroSkinIds = oppDto.PlayerLoadout.HeroSkinIds?
                    .Select(RunEngine.SanitizeEquippableHeroSkinId)
                    .Where(id => id != null && !RunEngine.IsLegacyDefaultPseudoLoadoutId(id))
                    .Cast<string>()
                    .ToArray();
                loadout = new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout
                {
                    accountId = oppDto.PlayerLoadout.AccountId ?? oppDto.AccountId,
                    boardId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.BoardId),
                    carpetId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.CarpetId),
                    cardBackId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.CardBackId),
                    toyId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.ToyId),
                    stashId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.StashId),
                    bankId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.BankId),
                    albumId = SanitizeSavedLoadoutSlot(oppDto.PlayerLoadout.AlbumId),
                    heroSkinIds = safeHeroSkinIds is { Length: > 0 } ? safeHeroSkinIds : null,
                    cardSkinIds = oppDto.PlayerLoadout.CardSkinIds?.ToArray(),
                };
            }
            else if (!string.IsNullOrWhiteSpace(oppDto.AccountId))
            {
                loadout = new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout { accountId = oppDto.AccountId };
            }
            else if (dto.PendingPvpGhost != null && !string.IsNullOrWhiteSpace(dto.PendingPvpGhost.BoardId))
            {
                loadout = new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout { accountId = $"ghost_{dto.PendingPvpGhost.BoardId}" };
            }

            List<BazaarGameShared.TempoNet.Responses.CollectionItemInstanceResponse>? collection = null;
            if (oppDto.PlayerCollection is { Count: > 0 })
            {
                var seenIds = new HashSet<Guid>();
                collection = new List<BazaarGameShared.TempoNet.Responses.CollectionItemInstanceResponse>(oppDto.PlayerCollection.Count);
                foreach (var ci in oppDto.PlayerCollection)
                {
                    if (RunEngine.IsNonEquippableHeroSkinId(ci.ItemId.ToString("N")))
                        continue;
                    // 历史存档若存在哈希生成的 ci.Id != ci.ItemId（且 ItemId 为有效非空 GUID），统一归一为 Id = ci.ItemId，
                    // 确保原版 Data.UpdateOpponentCollectibles() 按 x.Id == loadoutId 即刻自愈命中全槽位
                    Guid normalizedId = ci.ItemId != Guid.Empty ? ci.ItemId : ci.Id;
                    if (normalizedId != Guid.Empty && !seenIds.Add(normalizedId))
                        continue;
                    collection.Add(new BazaarGameShared.TempoNet.Responses.CollectionItemInstanceResponse
                    {
                        Id = normalizedId,
                        ItemId = ci.ItemId,
                        MintNumber = ci.MintNumber,
                    });
                }
            }

            run.CurrentPvpOpponent = new SimPvpOpponent(
                oppDto.Name,
                oppDto.TitlePrefix,
                oppDto.TitleSuffix,
                oppDto.Rank,
                oppDto.Rating,
                oppDto.Division,
                oppDto.Victories,
                oppDto.Prestige,
                oppDto.Level,
                oppDto.Hero,
                loadout,
                collection);
        }

        var historicalOverrides = run.CustomRules?.HistoricalCardOverrides;
        if (dto.SuspendedStateStack != null)
        {
            foreach (var sDto in dto.SuspendedStateStack)
            {
                var snap = new SuspendedStateSnapshot
                {
                    State = sDto.State,
                    CurrentEncounterId = sDto.CurrentEncounterId,
                    ParentEncounterTemplateId = sDto.ParentEncounterTemplateId,
                    ActiveEncounterCardInstanceId = sDto.ActiveEncounterCardInstanceId,
                    ActiveEncounterCard = FromCardDto(sDto.ActiveEncounterCard, repo, historicalOverrides),
                    SelectionSet = sDto.SelectionSet != null ? new List<string>(sDto.SelectionSet) : new List<string>(),
                    SelectionRules = sDto.SelectionRules != null ? FromRulesDto(sDto.SelectionRules) : new TSelectionContextRules(),
                    RerollCost = sDto.RerollCost,
                    BaseRerollCost = sDto.BaseRerollCost,
                    RerollsRemaining = sDto.RerollsRemaining,
                    SelectionsMadeInCurrentContext = Math.Max(0, sDto.SelectionsMadeInCurrentContext),
                    CurrentMaxSelections = sDto.CurrentMaxSelections.HasValue ? Math.Max(1, sDto.CurrentMaxSelections.Value) : null,
                    CurrentBoardId = sDto.CurrentBoardId,
                    MonsterLootPageIndex = Math.Max(0, sDto.MonsterLootPageIndex),
                    PendingEncounterExitXp = Math.Max(0, sDto.PendingEncounterExitXp),
                };
                if (sDto.ActiveShelfDiscounts != null)
                {
                    foreach (var kv in sDto.ActiveShelfDiscounts)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                            snap.ActiveShelfDiscounts[kv.Key] = Math.Max(0, kv.Value);
                    }
                }
                if (sDto.ActiveShelfOriginalPrices != null)
                {
                    foreach (var kv in sDto.ActiveShelfOriginalPrices)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                            snap.ActiveShelfOriginalPrices[kv.Key] = Math.Max(0, kv.Value);
                    }
                }
                if (sDto.CurrentEncounterSeenTemplateIds != null)
                {
                    foreach (string seenTplId in sDto.CurrentEncounterSeenTemplateIds)
                    {
                        if (!string.IsNullOrWhiteSpace(seenTplId))
                            snap.CurrentEncounterSeenTemplateIds.Add(seenTplId);
                    }
                }
                if (sDto.MonsterLootPages is { Count: > 0 })
                {
                    foreach (var page in sDto.MonsterLootPages)
                    {
                        if (page == null) continue;
                        var restoredPage = new List<RunState.MonsterLootPageItemState>();
                        foreach (var item in page)
                        {
                            if (item == null || string.IsNullOrWhiteSpace(item.TemplateId)) continue;
                            restoredPage.Add(new RunState.MonsterLootPageItemState(
                                item.TemplateId,
                                string.IsNullOrWhiteSpace(item.Tier) ? "Bronze" : item.Tier,
                                item.Enchantment,
                                Math.Max(1, item.SlotCost),
                                item.IsTiny));
                        }
                        if (restoredPage.Count > 0)
                            snap.MonsterLootPages.Add(restoredPage);
                    }
                    if (snap.MonsterLootPages.Count > 0)
                        snap.MonsterLootPageIndex = Math.Clamp(snap.MonsterLootPageIndex, 0, snap.MonsterLootPages.Count - 1);
                    else
                        snap.MonsterLootPageIndex = 0;
                }
                if (sDto.SuspendedCards != null)
                {
                    foreach (var scDto in sDto.SuspendedCards)
                    {
                        var scEntry = FromCardDto(scDto, repo, historicalOverrides);
                        if (scEntry != null) snap.SuspendedCards.Add(scEntry);
                    }
                }
                run.SuspendedStates.Push(snap);
            }
        }

        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.HandGrid.Cards.Clear();
        run.StashGrid.UnlockedMask = 1023;
        run.StashGrid.Cards.Clear();

        var handEntries = new List<RunState.CardEntry>();
        var stashEntries = new List<RunState.CardEntry>();

        if (dto.Cards != null)
        {
            foreach (var cDto in dto.Cards)
            {
                var entry = FromCardDto(cDto, repo, historicalOverrides);
                if (entry == null) continue;

                run.Cards[entry.InstanceId] = entry;

                if (entry.Owner == ECombatantId.Player && entry.Type == ECardType.Item)
                {
                    if (entry.Section == EInventorySection.Stash)
                        stashEntries.Add(entry);
                    else
                        handEntries.Add(entry);
                }
            }
        }

        // #2689 & BUG-N04 折叠空间（hex_p_pocket_fold）续局前置预挂与残留清洗：
        // 先剥离所有非手牌目标（含背包 Stash）上可能残留的历史 PocketFold 缩格标记（绝不误清合法 Tiny 附魔/非光环 Tiny），
        // 再在 PlaceEntriesIntoGrid 落格前为最右侧中型/大型手牌恢复光环层 Tiny，避免 10/10 满盘续局被误挤入背包。
        bool hasPocketFoldOnLoad = run.ActiveHextechIds.Contains("hex_p_pocket_fold", StringComparer.OrdinalIgnoreCase);
        CardInstance? foldTargetCore = null;
        if (hasPocketFoldOnLoad && handEntries.Count > 0)
        {
            var orderedHandCores = handEntries
                .OrderBy(e => e.Socket.HasValue ? (int)e.Socket.Value : 99)
                .ThenBy(e => e.InstanceId, StringComparer.Ordinal)
                .Where(e => e.CoreCard != null)
                .Select(e => e.CoreCard!)
                .ToList();
            foldTargetCore = HextechCombatEngine.FindPocketFoldTarget(orderedHandCores);
        }

        foreach (var entry in handEntries.Concat(stashEntries))
        {
            if (entry.CoreCard == null) continue;
            if (foldTargetCore != null && ReferenceEquals(entry.CoreCard, foldTargetCore))
                continue;
            if (entry.IsPocketFoldApplied || entry.CoreCard.AuraAdd.ContainsKey("Tiny"))
            {
                entry.IsPocketFoldApplied = false;
                entry.CoreCard.AuraAdd.Remove("Tiny");
                entry.Size = entry.CoreCard.EffectiveSize switch
                {
                    CardSize.Large => ECardSize.Large,
                    CardSize.Medium => ECardSize.Medium,
                    _ => ECardSize.Small,
                };
                if (!entry.CoreCard.IsTiny)
                    entry.Attributes.Remove(ECardAttributeType.Tiny);
            }
        }

        if (foldTargetCore != null)
        {
            foldTargetCore.AuraAdd["Tiny"] = Math.Max(1.0, foldTargetCore.AuraAdd.GetValueOrDefault("Tiny", 0.0));
            var foldEntry = handEntries.FirstOrDefault(e => ReferenceEquals(e.CoreCard, foldTargetCore));
            if (foldEntry != null)
            {
                foldEntry.IsPocketFoldApplied = true;
                foldEntry.Size = foldTargetCore.EffectiveSize switch
                {
                    CardSize.Large => ECardSize.Large,
                    CardSize.Medium => ECardSize.Medium,
                    _ => ECardSize.Small,
                };
                foldEntry.Attributes[ECardAttributeType.Tiny] = 1;
                run.PocketFoldTinyTargetInstanceId = foldEntry.InstanceId;
            }
        }

        PlaceEntriesIntoGrid(handEntries, run.HandGrid, EInventorySection.Hand, defaultSlot: 3, fallbackEntries: stashEntries);
        PlaceEntriesIntoGrid(stashEntries, run.StashGrid, EInventorySection.Stash, defaultSlot: 0, fallbackEntries: null);

        // 反序列化槽位硬不变量：若极端溢出导致某玩家 Item 既未落入 HandGrid 也未落入 StashGrid（Socket == null），
        // 严禁留存于 run.Cards 进入在线快照（原版客户端 BoardManager.SpawnCards 会把 Socket==null 卡摆到上方 Opponent 选项架），
        // 直接按权威卖价折算金币并安全清理。
        var unplacedOwnedItems = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player &&
                        c.Type == ECardType.Item &&
                        (!c.Socket.HasValue || c.Section is not (EInventorySection.Hand or EInventorySection.Stash)))
            .ToList();
        foreach (var ghost in unplacedOwnedItems)
        {
            if (ghost.CoreCard != null)
            {
                run.HandGrid.Remove(ghost.CoreCard);
                run.StashGrid.Remove(ghost.CoreCard);
            }
            if (repo?.GameMode.StandardPrices != null)
            {
                int sellGold = run.ResolveAuthoritativeSellPrice(ghost, repo.GameMode.StandardPrices);
                if (sellGold > 0)
                    run.AddPlayerGold(sellGold);
            }
            run.Cards.Remove(ghost.InstanceId);
        }

        // 旧快照兼容：若未持久化 NextInstanceSeq，从已有卡牌键第一个与第二个 '_' 间的十六进制序号推导最大值 + 1，防止重连后实例 ID 碰撞
        if (run.NextInstanceSeq == 0)
        {
            int maxSeq = -1;
            static void ScanInstanceSeq(string? id, ref int currentMax)
            {
                if (string.IsNullOrEmpty(id)) return;
                int first = id.IndexOf('_');
                if (first < 0) return;
                int second = id.IndexOf('_', first + 1);
                if (second <= first + 1) return;
                if (int.TryParse(
                        id.AsSpan(first + 1, second - first - 1),
                        System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out int parsedSeq) &&
                    parsedSeq >= 0 && parsedSeq < int.MaxValue && parsedSeq > currentMax)
                {
                    currentMax = parsedSeq;
                }
            }
            foreach (string id in run.Cards.Keys)
                ScanInstanceSeq(id, ref maxSeq);
            foreach (var snap in run.SuspendedStates)
            {
                ScanInstanceSeq(snap.ActiveEncounterCard?.InstanceId, ref maxSeq);
                foreach (var sc in snap.SuspendedCards)
                    ScanInstanceSeq(sc.InstanceId, ref maxSeq);
            }
            if (maxSeq >= 0)
                run.NextInstanceSeq = maxSeq + 1;
        }

        // Bug 2 / 上半区防脏态：非遭遇态（Choice / LevelUp / TournamentPvpChoice / 终局态）严禁继承历史快照残留的
        // CurrentEncounterId / ParentEncounterTemplateId / 游离 ActiveEncounterCard（防重连加载旧祭坛 BoardStatePresentation 遮屏）
        if (IsNonEncounterRunState(run.State))
        {
            run.CurrentEncounterId = null;
            run.ParentEncounterTemplateId = null;
            if (!string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId))
            {
                if (!run.SelectionSet.Contains(run.ActiveEncounterCardInstanceId) &&
                    run.Cards.TryGetValue(run.ActiveEncounterCardInstanceId, out var staleActive) &&
                    staleActive.Owner == null)
                {
                    run.Cards.Remove(run.ActiveEncounterCardInstanceId);
                }
                run.ActiveEncounterCardInstanceId = null;
            }
        }

        // 兜底校验（D2-P1-14 + D3-P1-10）：兼容非 GUID 自定义 Mod 遭遇，按逻辑模板 ID 或 Wire GUID 字符串忽略大小写匹配回填
        if (!IsNonEncounterRunState(run.State) && string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId))
        {
            string? lookupId = !string.IsNullOrWhiteSpace(run.ParentEncounterTemplateId)
                ? run.ParentEncounterTemplateId
                : run.CurrentEncounterId;
            if (!string.IsNullOrEmpty(lookupId))
            {
                var matchedActive = run.Cards.Values.FirstOrDefault(c =>
                    c.Owner == null &&
                    (string.Equals(RunState.ResolveCoreTemplateId(c), lookupId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(c.TemplateId.ToString(), lookupId, StringComparison.OrdinalIgnoreCase)) &&
                    c.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter &&
                    !run.SelectionSet.Contains(c.InstanceId));
                if (matchedActive != null)
                {
                    run.ActiveEncounterCardInstanceId = matchedActive.InstanceId;
                    if (matchedActive.Type != ECardType.PvpEncounter)
                        matchedActive.Socket ??= EContainerSocketId.Socket_5;
                }
            }
        }

        // 兼容历史快照（未持久化 ParentEncounterTemplateId）：若当前处于 Encounter 态且存在活跃父级事件/基座卡，按逻辑模板 ID 自动回填
        if (string.IsNullOrWhiteSpace(run.ParentEncounterTemplateId) &&
            run.State == ERunState.Encounter &&
            !string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId) &&
            run.Cards.TryGetValue(run.ActiveEncounterCardInstanceId, out var activeParentCard) &&
            activeParentCard.Type is ECardType.EventEncounter or ECardType.PedestalEncounter)
        {
            run.ParentEncounterTemplateId = RunState.ResolveCoreTemplateId(activeParentCard);
        }

        run.RefreshImmutableRulesSnapshot(extraMutators);
        run.PublishPublicSummary();
        BazaarServer.Diagnostics.FlightRecorderService.VerifyResumeDiff(dto, run);
        return run;
    }

    private static CardSnapshotEntryDto ToCardDto(RunState.CardEntry card)
    {
        var cDto = new CardSnapshotEntryDto
        {
            InstanceId = card.InstanceId,
            TemplateId = card.TemplateId,
            CustomCardId = card.CustomCardId,
            Type = card.Type,
            Size = card.Size,
            Tier = card.Tier,
            Enchantment = card.Enchantment,
            Owner = card.Owner,
            Socket = card.Socket,
            Section = card.Section,
            State = card.State,
            IsFreeCandidate = card.IsFreeCandidate,
            IsPocketFoldApplied = card.IsPocketFoldApplied,
            Heroes = card.Heroes.ToList(),
            Tags = card.Tags.ToList(),
            HiddenTags = card.HiddenTags.ToList(),
        };

        foreach (var kv in card.Attributes)
            cDto.Attributes[kv.Key.ToString()] = kv.Value;

        if (card.CoreCard != null)
        {
            var core = card.CoreCard;
            cDto.HasCoreCard = true;
            cDto.StartSlot = core.StartSlot;
            cDto.CoreEnchantment = core.Enchantment;
            // P1-30：显式持久化永久品质与永久/当日/本小时三层附魔，防止重连后临时附魔永久转正
            cDto.PermanentTier = RunState.MapCoreTier(core.PermanentTier);
            cDto.HasEnchantmentLayers = true;
            cDto.PermanentEnchantment = core.PermanentEnchantment;
            cDto.DayEnchantment = core.DayEnchantment;
            cDto.HourEnchantment = core.HourEnchantment;
            if (core.PermanentExtraEnchantments.Count > 0)
                cDto.PermanentExtraEnchantments = new List<string>(core.PermanentExtraEnchantments);
            if (core.DayExtraEnchantments.Count > 0)
                cDto.DayExtraEnchantments = new List<string>(core.DayExtraEnchantments);
            if (core.HourExtraEnchantments.Count > 0)
                cDto.HourExtraEnchantments = new List<string>(core.HourExtraEnchantments);
            if (core.IsDirectionReversed)
                cDto.IsDirectionReversed = true;
            if (core.SizeOverride.HasValue)
                cDto.SizeOverride = core.SizeOverride.Value.ToString();
            if (core.BaseTagsOverride is { Count: > 0 })
                cDto.BaseTagsOverride = new List<string>(core.BaseTagsOverride);

            CopyDoubleDict(core.PermanentAdd, cDto.PermanentAdd);
            CopyDoubleDict(core.PermanentMult, cDto.PermanentMult);
            if (core.PermanentAdditiveMult.Count > 0)
            {
                cDto.PermanentAdditiveMult = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                CopyDoubleDict(core.PermanentAdditiveMult, cDto.PermanentAdditiveMult);
            }
            CopyDoubleDict(core.HourAdd, cDto.HourAdd);
            CopyDoubleDict(core.HourMult, cDto.HourMult);
            if (core.HourAdditiveMult.Count > 0)
            {
                cDto.HourAdditiveMult = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                CopyDoubleDict(core.HourAdditiveMult, cDto.HourAdditiveMult);
            }
            CopyDoubleDict(core.DayAdd, cDto.DayAdd);
            CopyDoubleDict(core.DayMult, cDto.DayMult);
            if (core.DayAdditiveMult.Count > 0)
            {
                cDto.DayAdditiveMult = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                CopyDoubleDict(core.DayAdditiveMult, cDto.DayAdditiveMult);
            }

            foreach (string tag in core.ExtraTags)
            {
                if (CardTagContract.IsAttributeBackedStatePseudoTag(tag))
                {
                    if (!cDto.PermanentAdd.TryGetValue("Tiny", out double pt) || pt <= 0)
                        cDto.PermanentAdd["Tiny"] = 1.0;
                    continue;
                }
                cDto.ExtraTags.Add(tag);
            }
            if (core.PermanentRemovedTags.Count > 0) cDto.PermanentRemovedTags = core.PermanentRemovedTags.ToList();
            if (core.DayTags.Count > 0)
            {
                var cleanDay = core.DayTags.Where(t => !CardTagContract.IsAttributeBackedStatePseudoTag(t)).ToList();
                if (cleanDay.Count > 0) cDto.DayTags = cleanDay;
            }
            if (core.DayRemovedTags.Count > 0) cDto.DayRemovedTags = core.DayRemovedTags.ToList();
            if (core.HourTags.Count > 0)
            {
                var cleanHour = core.HourTags.Where(t => !CardTagContract.IsAttributeBackedStatePseudoTag(t)).ToList();
                if (cleanHour.Count > 0) cDto.HourTags = cleanHour;
            }
            if (core.HourRemovedTags.Count > 0) cDto.HourRemovedTags = core.HourRemovedTags.ToList();
            CopyDoubleDict(core.QuestProgress, cDto.QuestProgress);
            foreach (string q in core.CompletedQuests)
                cDto.CompletedQuests.Add(q);

            cDto.TransformReplacementTemplateId = core.TransformReplacementTemplateId;
        }
        cDto.GraftedData = (card.CoreCard?.GraftedData ?? card.GraftedData)?.Clone();

        return cDto;
    }

    private static RunState.CardEntry? FromCardDto(
        CardSnapshotEntryDto? cDto,
        GameDataRepository? repo,
        IReadOnlyDictionary<string, string>? historicalOverrides = null)
    {
        if (cDto == null || string.IsNullOrWhiteSpace(cDto.InstanceId))
            return null;

        Guid resolvedTemplateId = TryResolveStandaloneCustomCardTemplateGuid(cDto.CustomCardId, cDto.TemplateId, out var standaloneTpl)
            ? standaloneTpl
            : cDto.TemplateId;

        var entry = new RunState.CardEntry
        {
            InstanceId = cDto.InstanceId,
            TemplateId = resolvedTemplateId,
            CustomCardId = cDto.CustomCardId,
            Type = cDto.Type,
            Size = cDto.Size,
            Tier = cDto.Tier,
            Enchantment = cDto.Enchantment,
            Owner = cDto.Owner,
            Socket = cDto.Socket,
            Section = cDto.Section,
            State = cDto.State,
            IsFreeCandidate = cDto.IsFreeCandidate,
            IsPocketFoldApplied = cDto.IsPocketFoldApplied,
            GraftedData = cDto.GraftedData?.Clone(),
        };

        if (cDto.Heroes != null)
            foreach (var h in cDto.Heroes) entry.Heroes.Add(h);
        if (cDto.Tags != null)
            foreach (var t in cDto.Tags) entry.Tags.Add(t);
        if (cDto.HiddenTags != null)
            foreach (var ht in cDto.HiddenTags) entry.HiddenTags.Add(ht);
        if (cDto.Attributes != null)
        {
            foreach (var kv in cDto.Attributes)
            {
                if (Enum.TryParse<ECardAttributeType>(kv.Key, true, out var ca))
                    entry.Attributes[ca] = kv.Value;
            }
        }
        if (cDto.CompletedQuests != null)
        {
            foreach (string cq in cDto.CompletedQuests)
                entry.SyncedCompletedQuests.Add(cq);
        }

        if (cDto.HasCoreCard || cDto.Owner == ECombatantId.Player ||
            cDto.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect)
        {
            // 仅还原 CoreCard 实例本身，不覆写 entry.HiddenTags，保持快照往返序列化字节级一致；
            // 下发客户端时 ToSimCard 与 SyncEntryFromCoreCardAndDiff 会按 CoreCard 动态重算精确 HiddenTags
            entry.CoreCard = RebuildCoreCard(cDto, repo, historicalOverrides);
            // 仅当该卡启用了无任务历史版本覆写（HistoricalCardOverrides 命中且模板 Quests 为空）时清空残留同步集，保持常规快照 100% 无损往返
            if (entry.CoreCard?.Template != null
                && historicalOverrides != null
                && historicalOverrides.ContainsKey(entry.CoreCard.Template.Id)
                && !(entry.CoreCard.Template.Quests is { Count: > 0 }))
            {
                entry.SyncedCompletedQuests.Clear();
            }
        }

        return entry;
    }

    /// <summary>
    /// 按 CoreCard 状态版本号缓存解析后的 HiddenTags（消除每卡每包重复 Enum.TryParse）。
    /// 返回的只读集合不可被调用方原地修改。
    /// </summary>
    public static HashSet<EHiddenTag>? ResolveWireHiddenTagsCached(RunState.CardEntry c)
    {
        var core = c.CoreCard;
        if (core != null &&
            (core.Template.HiddenTags.Count > 0 ||
             !string.IsNullOrEmpty(core.Enchantment) ||
             core.ExtraEnchantments.Count > 0 ||
             core.IsTiny ||
             core.ActiveAbilities.Count > 0))
        {
            int attrVer = core.AttributeVersion;
            int abCount = core.ActiveAbilities.Count;
            bool isTiny = core.IsTiny;
            string? enchKey = core.ExtraEnchantments.Count == 0
                ? core.Enchantment
                : string.Concat(core.Enchantment ?? string.Empty, "|", RunState.BuildExtraEnchantmentsKey(core));
            if (c.CachedWireHiddenTagsVersion == attrVer
                && c.CachedWireHiddenTagsAbilityCount == abCount
                && c.CachedWireHiddenTagsIsTiny == isTiny
                && string.Equals(c.CachedWireHiddenTagsEnchantment, enchKey, StringComparison.Ordinal))
            {
                return c.CachedWireHiddenTags;
            }

            HashSet<EHiddenTag>? resolved = null;
            foreach (string rawHt in core.GetAllHiddenTags())
            {
                if (RunState.HiddenTagLookup.TryGetValue(rawHt, out var parsedHt))
                {
                    resolved ??= new HashSet<EHiddenTag>();
                    resolved.Add(parsedHt);
                }
            }
            c.CachedWireHiddenTagsVersion = attrVer;
            c.CachedWireHiddenTagsAbilityCount = abCount;
            c.CachedWireHiddenTagsIsTiny = isTiny;
            c.CachedWireHiddenTagsEnchantment = enchKey;
            c.CachedWireHiddenTags = resolved;
            return resolved;
        }

        return c.HiddenTags.Count > 0 ? c.HiddenTags : null;
    }

    internal static RunState.EmittedWireCardState CaptureWireStateFromSnapshot(RunState.CardEntry c)
    {
        var state = new RunState.EmittedWireCardState
        {
            TemplateId = c.TemplateId,
            Size = c.Size,
            Tier = c.Tier,
            Enchantment = c.Enchantment,
            State = c.State,
            Owner = c.Owner,
            Section = c.Section,
            Socket = c.Socket,
        };
        foreach (var h in c.Heroes) state.Heroes.Add(h);
        foreach (var t in c.Tags) state.Tags.Add(t);
        foreach (var ht in c.HiddenTags) state.HiddenTags.Add(ht);
        foreach (var kv in c.Attributes) state.Attributes[kv.Key] = kv.Value;
        return state;
    }

    private static bool SetsEqual<T>(HashSet<T>? a, HashSet<T>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        return a!.SetEquals(b!);
    }

    /// <summary>
    /// P0-1：对比当前 CardEntry 与上次已下发的值级摘要，判断是否存在任意字段/属性/标签/定位变化。
    /// </summary>
    public static bool HasWireCardChanged(RunState.CardEntry c, bool omitPlacement = false)
    {
        ArgumentNullException.ThrowIfNull(c);
        var prev = c.LastEmittedWireState;
        if (prev == null) return true;
        if (c.PendingForceSyncAttributes.Count > 0) return true;

        if (c.TemplateId != prev.TemplateId
            || c.Size != prev.Size
            || c.Tier != prev.Tier
            || c.Enchantment != prev.Enchantment
            || c.State != prev.State)
        {
            return true;
        }

        if (!omitPlacement &&
            (c.Owner != prev.Owner || c.Section != prev.Section || c.Socket != prev.Socket))
        {
            return true;
        }

        if (c.Attributes.Count != prev.Attributes.Count) return true;
        foreach (var kv in c.Attributes)
        {
            if (!prev.Attributes.TryGetValue(kv.Key, out int oldVal) || oldVal != kv.Value)
                return true;
        }

        if (c.LastEmittedAttributeKeys != null)
        {
            foreach (var prevKey in c.LastEmittedAttributeKeys)
            {
                if (!c.Attributes.ContainsKey(prevKey))
                    return true;
            }
        }

        if (!SetsEqual(c.Tags, prev.Tags)) return true;
        if (!SetsEqual(c.Heroes, prev.Heroes)) return true;
        var resolvedHidden = ResolveWireHiddenTagsCached(c);
        if (!SetsEqual(resolvedHidden, prev.HiddenTags)) return true;

        return false;
    }

    /// <summary>
    /// 将服务端 CardEntry（含 CoreCard 动态附魔/光环重算后的 HiddenTags 与权威槽位）转换为客户端消费的 SimUpdateCard。
    /// 当 <paramref name="omitPlacement"/> 为 true 时（本帧存在对该现存卡的 GameSimEventCardMoved），
    /// 将 Placement 置 null，避免 Data.UpdateFromGameSimAsync 提前覆写坐标导致观战态吞掉 ProcessCardMovedEvents 移位动画。
    /// 当 <paramref name="incrementalDiff"/> 为 true 且该卡存在 <see cref="RunState.CardEntry.LastEmittedWireState"/> 时，
    /// 仅下发实际变化的字段与属性差分（100% 对齐客户端 DataExtensions.Update 的 null 跳过语义）。
    /// </summary>
    public static SimUpdateCard ToSimCard(
        RunState.CardEntry c,
        bool clearPendingForceSync = false,
        bool omitPlacement = false,
        bool incrementalDiff = false)
    {
        ArgumentNullException.ThrowIfNull(c);

        var resolvedHidden = ResolveWireHiddenTagsCached(c);
        var lastWire = c.LastEmittedWireState;
        var prev = incrementalDiff ? lastWire : null;
        SimUpdateCard delta;

        if (prev == null)
        {
            // P1-6：全量分支若上次已下发的 Tags/HiddenTags/Heroes 非空而当前已清空，必须显式下发空集而非 null，避免客户端 DataExtensions.Update 跳过导致幽灵标签永久残留
            delta = new SimUpdateCard
            {
                InstanceId = c.InstanceId,
                Enchantment = c.Enchantment,
                Size = c.Size,
                Tier = c.Tier,
                State = c.State,
                Tags = c.Tags.Count > 0
                    ? new HashSet<ECardTag>(c.Tags)
                    : (lastWire?.Tags is { Count: > 0 } ? new HashSet<ECardTag>() : null),
                HiddenTags = resolvedHidden is { Count: > 0 }
                    ? new HashSet<EHiddenTag>(resolvedHidden)
                    : (lastWire?.HiddenTags is { Count: > 0 } ? new HashSet<EHiddenTag>() : null),
                Heroes = c.Heroes.Count > 0
                    ? new HashSet<EHero>(c.Heroes)
                    : (lastWire?.Heroes is { Count: > 0 } ? new HashSet<EHero>() : null),
                Placement = omitPlacement
                    ? null
                    : new CardDeltaPlacement
                    {
                        Owner = c.Owner,
                        Socket = c.Socket,
                        Section = c.Section,
                    },
            };
            // P1-11：若上次已下发的属性键集合中有键已从当前 Attributes 移除，发射 EAttributeDeltaType.Delete 消除客户端 0 值幽灵宝石/价签
            if (c.LastEmittedAttributeKeys != null)
            {
                foreach (var prevKey in c.LastEmittedAttributeKeys)
                {
                    if (!c.Attributes.ContainsKey(prevKey) && !c.PendingForceSyncAttributes.ContainsKey(prevKey))
                    {
                        delta.Attributes[prevKey] = new AttributeDelta { DeltaType = EAttributeDeltaType.Delete, Value = 0 };
                    }
                }
            }
            foreach (var kv in c.Attributes)
            {
                delta.Attributes[kv.Key] = new AttributeDelta { DeltaType = EAttributeDeltaType.Update, Value = kv.Value };
            }
        }
        else
        {
            bool placementChanged = !omitPlacement
                && (c.Owner != prev.Owner || c.Section != prev.Section || c.Socket != prev.Socket);
            bool tagsChanged = !SetsEqual(c.Tags, prev.Tags);
            bool hiddenChanged = !SetsEqual(resolvedHidden, prev.HiddenTags);
            bool heroesChanged = !SetsEqual(c.Heroes, prev.Heroes);

            delta = new SimUpdateCard
            {
                InstanceId = c.InstanceId,
                Enchantment = (c.Enchantment != prev.Enchantment && c.Enchantment.HasValue) ? c.Enchantment : null,
                Size = c.Size != prev.Size ? c.Size : null,
                Tier = c.Tier != prev.Tier ? c.Tier : null,
                State = c.State,
                Tags = tagsChanged ? new HashSet<ECardTag>(c.Tags) : null,
                HiddenTags = hiddenChanged
                    ? (resolvedHidden != null ? new HashSet<EHiddenTag>(resolvedHidden) : new HashSet<EHiddenTag>())
                    : null,
                Heroes = heroesChanged ? new HashSet<EHero>(c.Heroes) : null,
                Placement = placementChanged
                    ? new CardDeltaPlacement
                    {
                        Owner = c.Owner,
                        Socket = c.Socket,
                        Section = c.Section,
                    }
                    : null,
            };

            foreach (var prevKv in prev.Attributes)
            {
                if (!c.Attributes.ContainsKey(prevKv.Key) && !c.PendingForceSyncAttributes.ContainsKey(prevKv.Key))
                {
                    delta.Attributes[prevKv.Key] = new AttributeDelta { DeltaType = EAttributeDeltaType.Delete, Value = 0 };
                }
            }
            if (c.LastEmittedAttributeKeys != null)
            {
                foreach (var prevKey in c.LastEmittedAttributeKeys)
                {
                    if (!c.Attributes.ContainsKey(prevKey)
                        && !c.PendingForceSyncAttributes.ContainsKey(prevKey)
                        && !delta.Attributes.ContainsKey(prevKey))
                    {
                        delta.Attributes[prevKey] = new AttributeDelta { DeltaType = EAttributeDeltaType.Delete, Value = 0 };
                    }
                }
            }
            foreach (var kv in c.Attributes)
            {
                if (!prev.Attributes.TryGetValue(kv.Key, out int oldVal) || oldVal != kv.Value)
                {
                    delta.Attributes[kv.Key] = new AttributeDelta { DeltaType = EAttributeDeltaType.Update, Value = kv.Value };
                }
            }
        }

        if (c.PendingForceSyncAttributes.Count > 0)
        {
            foreach (var kv in c.PendingForceSyncAttributes)
            {
                delta.Attributes[kv.Key] = new AttributeDelta { DeltaType = EAttributeDeltaType.Update, Value = kv.Value };
            }
            if (clearPendingForceSync)
                c.PendingForceSyncAttributes.Clear();
        }
        if (clearPendingForceSync)
        {
            var emittedNow = new HashSet<ECardAttributeType>(c.Attributes.Keys);
            foreach (var kv in delta.Attributes)
            {
                if (kv.Value.DeltaType == EAttributeDeltaType.Update)
                    emittedNow.Add(kv.Key);
            }
            c.LastEmittedAttributeKeys = emittedNow;

            var wireState = c.LastEmittedWireState ??= new RunState.EmittedWireCardState();
            wireState.TemplateId = c.TemplateId;
            wireState.Size = c.Size;
            wireState.Tier = c.Tier;
            wireState.Enchantment = c.Enchantment;
            wireState.State = c.State;
            wireState.Owner = c.Owner;
            wireState.Section = c.Section;
            wireState.Socket = c.Socket;
            wireState.Heroes.Clear();
            foreach (var h in c.Heroes) wireState.Heroes.Add(h);
            wireState.Tags.Clear();
            foreach (var t in c.Tags) wireState.Tags.Add(t);
            wireState.HiddenTags.Clear();
            if (resolvedHidden != null)
            {
                foreach (var ht in resolvedHidden) wireState.HiddenTags.Add(ht);
            }
            wireState.Attributes.Clear();
            foreach (var kv in c.Attributes) wireState.Attributes[kv.Key] = kv.Value;
            foreach (var kv in delta.Attributes)
            {
                if (kv.Value.DeltaType == EAttributeDeltaType.Update)
                    wireState.Attributes[kv.Key] = kv.Value.Value;
                else if (kv.Value.DeltaType == EAttributeDeltaType.Delete)
                    wireState.Attributes.Remove(kv.Key);
            }
        }
        return delta;
    }

    /// <summary>
    /// 推断是否已完成开局三选一技能环节，供恢复 RunEngine.StartSelectionDone 使用。
    /// </summary>
    public static bool InferStartSelectionDone(RunState run)
    {
        if (run.Day > 1 || run.Hour > 1) return true;
        if (run.State != ERunState.Encounter) return true;
        if (run.Cards.Values.Any(c => c.Owner == ECombatantId.Player)) return true;
        string starterId = ShopEngine.GetStarterEncounterId(run.Hero);
        if (!string.IsNullOrEmpty(run.CurrentEncounterId) &&
            !string.Equals(run.CurrentEncounterId, starterId, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsNonEncounterRunState(ERunState state)
        => state is ERunState.Choice
            or ERunState.LevelUp
            or ERunState.TournamentPvpChoice
            or ERunState.TournamentWaitingRoom
            or ERunState.EndRunVictory
            or ERunState.EndRunDefeat
            or ERunState.Shutdown;

    /// <summary>
    /// 零借壳老存档/热恢复模板自愈判定：
    /// 凡 CustomCardId 非空且非原版卡 GUID 的条目（含全部系统海克斯与自定义 Mod 卡/事件/步骤），
    /// 自动将其旧借壳 TemplateId 原位迁移为 StandaloneCardIdentity.ResolveWireGuid(CustomCardId)。
    /// </summary>
    private static bool TryResolveStandaloneCustomCardTemplateGuid(
        string? customCardId,
        Guid currentTemplateId,
        out Guid standaloneGuid)
    {
        standaloneGuid = Guid.Empty;
        if (string.IsNullOrWhiteSpace(customCardId))
            return false;

        string trimmed = customCardId.Trim();
        if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(trimmed, out _))
        {
            standaloneGuid = StandaloneCardIdentity.ResolveWireGuid(trimmed);
            return standaloneGuid != Guid.Empty;
        }

        // 若 CustomCardId 本身即与当前 TemplateId 相同的 GUID（如历史原位 Patch 误写入原版 GUID），保持原样不动
        if (Guid.TryParse(trimmed, out var parsedCustomGuid)
            && parsedCustomGuid != Guid.Empty
            && parsedCustomGuid == currentTemplateId)
        {
            return false;
        }

        standaloneGuid = StandaloneCardIdentity.ResolveWireGuid(trimmed);
        return standaloneGuid != Guid.Empty;
    }

    /// <summary>老存档/热恢复零借壳模板自愈：将全部海克斯与自定义 Mod 卡的旧借壳 TemplateId 原位迁移为各自独立 RFC 4122 UUIDv5。</summary>
    public static void NormalizeStandaloneCustomCardTemplateIds(RunState run)
    {
        if (run == null) return;
        foreach (var card in run.Cards.Values)
        {
            if (TryResolveStandaloneCustomCardTemplateGuid(card.CustomCardId, card.TemplateId, out var standaloneTpl)
                && card.TemplateId != standaloneTpl)
            {
                card.TemplateId = standaloneTpl;
            }
        }
        foreach (var suspended in run.SuspendedStates)
        {
            if (suspended.ActiveEncounterCard is { } actCard
                && TryResolveStandaloneCustomCardTemplateGuid(actCard.CustomCardId, actCard.TemplateId, out var actStandalone)
                && actCard.TemplateId != actStandalone)
            {
                actCard.TemplateId = actStandalone;
            }
            foreach (var sc in suspended.SuspendedCards)
            {
                if (TryResolveStandaloneCustomCardTemplateGuid(sc.CustomCardId, sc.TemplateId, out var scStandalone)
                    && sc.TemplateId != scStandalone)
                {
                    sc.TemplateId = scStandalone;
                }
            }
        }
    }

    /// <summary>
    /// 构造 Resume 首包专用的 NetMessageGameStateSync 快照：
    /// 保留服务端 RunState.Cards 中的 ActiveEncounterCard（绝不修改或误删服务端权威牌库），
    /// 仅从首包 GameStateSnapshotDTO.Cards 中排除 ActiveEncounterCard（及任何不在 SelectionSet 且与当前 WireEncounterId 同模板的顶栏遭遇卡），
    /// 确保客户端紧随其后处理 BuildResumeEvents 发出的 GameSimEventStateTransitioned 时在 Data.Entities 中未命中该卡，
    /// 从而原生触发 EncounterPlacedEvent 挂出祭坛/奇遇/商店/野怪战利品顶栏肖像（根治 Pedestal/Encounter Resume 丢肖像与 CurrentEncounterController 为 null）。
    /// </summary>
    public static GameStateSnapshotDTO BuildResumeStateSyncSnapshot(RunState run, bool updateWireTracking = true)
    {
        ArgumentNullException.ThrowIfNull(run);
        NormalizeStandaloneCustomCardTemplateIds(run);
        var snap = run.BuildSnapshot(updateWireTracking: updateWireTracking);

        bool nonEncounterState = IsNonEncounterRunState(run.State);
        if (nonEncounterState && snap.CurrentState != null)
        {
            snap.CurrentState.CurrentEncounterId = null;
        }

        if (snap.Cards is not { Count: > 0 })
            return snap;

        string? activeId = run.ActiveEncounterCardInstanceId;
        string? wireEncId = nonEncounterState ? null : run.ResolveWireCurrentEncounterId();
        Guid wireEncGuid = Guid.Empty;
        bool hasWireEncGuid = !string.IsNullOrWhiteSpace(wireEncId) && Guid.TryParse(wireEncId, out wireEncGuid);
        var selectionSet = new HashSet<string>(run.SelectionSet, StringComparer.Ordinal);
        bool combatOrLootState = run.State is ERunState.Combat or ERunState.PVPCombat or ERunState.Loot;

        snap.Cards.RemoveWhere(c =>
        {
            if (c.Owner != null) return false;
            if (selectionSet.Contains(c.InstanceId)) return false;
            // 非遭遇态或战斗/战利品态严禁从快照携带不在 SelectionSet 中的游离祭坛/遭遇卡
            if (nonEncounterState &&
                c.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter)
                return true;
            if (combatOrLootState && c.Type == ECardType.PedestalEncounter)
                return true;
            if (!string.IsNullOrEmpty(activeId) &&
                string.Equals(c.InstanceId, activeId, StringComparison.Ordinal))
                return true;
            // 兜底：若存在与当前 StateTransitioned.CurrentEncounterId 同模板且不在 SelectionSet 中的无主顶栏遭遇卡，一并排除避免阻断 EncounterPlacedEvent
            if (hasWireEncGuid &&
                c.TemplateId == wireEncGuid &&
                c.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter)
                return true;
            return false;
        });

        return snap;
    }

    /// <summary>
    /// 生成客户端 Resume Run 所需的恢复事件流，使 StartRunAppState + GameSimHandler + BoardManager
    /// 在收到 NetMessageRunInitialized + NetMessageGameStateSync + NetMessageGameSim 后
    /// 无损还原玩家手牌、背包、技能、候选货架与当前状态。
    /// </summary>
    public static List<IGameSimEvent> BuildResumeEvents(RunState run, bool stateSyncAlreadyCarriesBoard = false)
    {
        var events = new List<IGameSimEvent>
        {
            new GameSimEventPlayerInitialized
            {
                CombatantId = ECombatantId.Player,
                Hero = run.Hero,
            },
            new GameSimEventPlayerInitialized
            {
                CombatantId = ECombatantId.Opponent,
                Hero = run.CurrentPvpOpponent?.Hero ?? EHero.Common,
            },
        };

        // V15.3 问题 6：必须在 PlayerInitialized 之后、CardSpawned 之前显式下发玩家当前全部已解锁槽位掩码，
        // 防止客户端重连时 Hand 容器仍保持初始窄槽掩码导致左右外侧槽位物品被 PlaceOnSocket 拒放而凭空消失！
        var unlockedSockets = new HashSet<EContainerSocketId>();
        for (int s = 0; s < 10; s++)
        {
            if ((run.UnlockedSlots & (1 << s)) != 0)
                unlockedSockets.Add((EContainerSocketId)s);
        }
        if (unlockedSockets.Count > 0)
        {
            events.Add(new GameSimEventSocketsUnlocked(unlockedSockets, run.UnlockedSlots, EInventorySection.Hand));
        }

        // 1. 恢复玩家已拥有的物品与技能（先归一化老存档海克斯与自定义卡独立 UUIDv5 协议模板，彻底告别借壳键冲突）
        NormalizeStandaloneCustomCardTemplateIds(run);
        foreach (var card in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player))
        {
            events.Add(new GameSimEventCardSpawned(
                card.InstanceId,
                card.TemplateId.ToString(),
                card.Type,
                ECombatantId.Player,
                card.Section,
                card.Socket));

            if (card.Type == ECardType.Skill)
            {
                events.Add(new GameSimEventPlayerSkillEquipped(card.InstanceId, ECombatantId.Player));
            }
        }

        // 2. P2-35 & Bug 2 防呆：先清洗 SelectionSet 中任何悬空、重复、已归属或误混入 ActiveEncounterCard 的脏 ID，
        //    再清理不在有效 SelectionSet 中的孤儿无主卡，确保 GameStateSync.SelectionSet / GameSim.SelectionSet / CardDealt 三方 100% 强一致。
        var cleanSelectionSet = new List<string>(run.SelectionSet.Count);
        var activeSelectionSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (string selId in run.SelectionSet)
        {
            if (string.IsNullOrWhiteSpace(selId)) continue;
            if (string.Equals(selId, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
                continue;
            if (run.Cards.TryGetValue(selId, out var cand) && cand.Owner == null && activeSelectionSet.Add(selId))
            {
                cleanSelectionSet.Add(selId);
            }
        }
        if (cleanSelectionSet.Count != run.SelectionSet.Count)
        {
            run.SelectionSet.Clear();
            run.SelectionSet.AddRange(cleanSelectionSet);
        }

        var orphanOwnerlessIds = run.Cards.Values
            .Where(c => c.Owner == null &&
                        !string.Equals(c.InstanceId, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal) &&
                        !activeSelectionSet.Contains(c.InstanceId))
            .Select(c => c.InstanceId)
            .ToList();
        foreach (string orphanId in orphanOwnerlessIds)
        {
            run.Cards.Remove(orphanId);
        }

        foreach (string selId in cleanSelectionSet)
        {
            if (run.Cards.TryGetValue(selId, out var cand))
            {
                events.Add(new GameSimEventCardDealt(cand.InstanceId, cand.TemplateId.ToString(), cand.Type));
            }
        }

        // 3. 若处于远征/特殊遭遇切板态且前置 NetMessageGameStateSync 尚未携带 Board，同包下发 GameSimEventBoardOverridden（D2-P1-04：避免重连重复切板撞锁）
        if (!stateSyncAlreadyCarriesBoard && !string.IsNullOrWhiteSpace(run.CurrentBoardId))
        {
            events.Add(new GameSimEventBoardOverridden(run.CurrentBoardId, null));
        }

        // 4. 恢复当前真实状态与当前遭遇（P1-28：统一复用 RunState.ResolveWireCurrentEncounterId，防止空串/子步/非 GUID Mod 遭遇崩溃；
        //    Bug 2 防呆：非遭遇态强制置空 resumeEncounterId，严禁把残留祭坛模板 ID 带入 Choice/LevelUp/终局态）
        string? resumeEncounterId = IsNonEncounterRunState(run.State)
            ? null
            : run.ResolveWireCurrentEncounterId();
        events.Add(new GameSimEventStateTransitioned(run.State, resumeEncounterId));

        // 5. P1-35：若断线恢复结算中断战斗直接进入终局，补发终局结算事件使客户端弹出 RunCompleted 结算面板
        if (run.PendingResumeRunCompletedEvent != null)
        {
            events.Add(run.PendingResumeRunCompletedEvent);
            run.PendingResumeRunCompletedEvent = null;
        }

        return events;
    }

    private static CardInstance RebuildCoreCard(
        CardSnapshotEntryDto cDto,
        GameDataRepository? repo,
        IReadOnlyDictionary<string, string>? historicalOverrides = null)
    {
        // P0-15 / 零借壳：严格区分自定义 Mod 卡（CustomCardId 非空且非原版卡）与原版/原位 Patch 卡；
        // 自定义卡在极端缺包时严禁静默回退成原版模板，必须安全退化为全非 null 占位模板防篡改与 NRE。
        bool isDistinctCustomCardId = !string.IsNullOrWhiteSpace(cDto.CustomCardId) &&
            !string.Equals(cDto.CustomCardId, cDto.TemplateId.ToString(), StringComparison.OrdinalIgnoreCase);
        bool isCustomByRepo = !string.IsNullOrWhiteSpace(cDto.CustomCardId)
            && repo?.GetCard(cDto.CustomCardId!)?.IsCustomModCard == true;
        bool isStandaloneCustomCard = isDistinctCustomCardId || isCustomByRepo;

        BazaarCore.Models.CardTemplate? coreTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(cDto.CustomCardId)
            ?? (isStandaloneCustomCard
                ? repo?.GetCard(cDto.CustomCardId!)
                : ((!string.IsNullOrWhiteSpace(cDto.CustomCardId) ? repo?.GetCard(cDto.CustomCardId!) : null)
                   ?? repo?.GetCard(cDto.TemplateId.ToString())));

        if (coreTpl == null)
        {
            string fallbackId = !string.IsNullOrWhiteSpace(cDto.CustomCardId)
                ? cDto.CustomCardId!
                : cDto.TemplateId.ToString();
            if (isStandaloneCustomCard)
            {
                string expectedStandaloneId = StandaloneCardIdentity.ResolveWireGuidString(fallbackId);
                Console.WriteLine($"[RunSnapshotSerializer][WARN] 缺失自定义 Mod 模板 '{fallbackId}'（独立协议 ID {expectedStandaloneId}），已安全退化为无能力占位模板以避免静默篡改。");
            }
            string safeTier = cDto.Tier.ToString();
            if (string.IsNullOrWhiteSpace(safeTier)) safeTier = "Bronze";
            coreTpl = new BazaarCore.Models.CardTemplate
            {
                Id = fallbackId,
                Type = MapCoreType(cDto.Type),
                Size = cDto.Size.ToString(),
                StartingTier = safeTier,
                Tiers = new Dictionary<string, BazaarCore.Models.TierData>(StringComparer.OrdinalIgnoreCase)
                {
                    [safeTier] = new BazaarCore.Models.TierData()
                },
                Abilities = new Dictionary<string, BazaarCore.Models.AbilityDefinition>(),
                Auras = new Dictionary<string, BazaarCore.Models.AuraDefinition>(),
                Tags = new List<string>(),
                HiddenTags = new List<string>(),
                Heroes = new List<string>(),
            };
        }

        // P1-30：按永久品阶与持久/当日/本小时三层附魔无损重建 CoreCard（向后兼容未含分层字段的旧快照）
        bool hasLayers = cDto.HasEnchantmentLayers || cDto.DayEnchantment != null || cDto.HourEnchantment != null;
        CardTier permTier = cDto.PermanentTier.HasValue
            ? ShopEngine.ToCoreTier(cDto.PermanentTier.Value)
            : ShopEngine.ToCoreTier(cDto.Tier);
        string? permEnch = hasLayers
            ? cDto.PermanentEnchantment
            : (cDto.Enchantment?.ToString() ?? cDto.CoreEnchantment);

        var core = new CardInstance(coreTpl, permTier, permEnch, cDto.InstanceId);
        if (!string.IsNullOrWhiteSpace(cDto.SizeOverride) && Enum.TryParse<CardSize>(cDto.SizeOverride, ignoreCase: true, out var parsedSz))
            core.SizeOverride = parsedSz;
        if (cDto.BaseTagsOverride is { Count: > 0 })
        {
            // B109 历史存档自愈（兼容 v16.5 随机标签曾洗掉原版 Loot/Reagent 等基础标签的旧档）：
            // 始终以原版模板可见标签为底座保序并入已持久化标签，防止续玩旧档时拆卸场（Salvage Yard）因缺失 Loot 标签无限刷战利品。
            var mergedBaseTags = new List<string>(core.Template.Tags.Count + cDto.BaseTagsOverride.Count);
            var seenBaseTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < core.Template.Tags.Count; i++)
            {
                var origTag = core.Template.Tags[i];
                if (!string.IsNullOrWhiteSpace(origTag) &&
                    CardTagContract.IsOfficialVisibleCardTag(origTag) &&
                    seenBaseTags.Add(origTag))
                {
                    mergedBaseTags.Add(origTag);
                }
            }
            for (int i = 0; i < cDto.BaseTagsOverride.Count; i++)
            {
                var savedTag = cDto.BaseTagsOverride[i];
                if (!string.IsNullOrWhiteSpace(savedTag) &&
                    CardTagContract.IsOfficialVisibleCardTag(savedTag) &&
                    seenBaseTags.Add(savedTag))
                {
                    mergedBaseTags.Add(savedTag);
                }
            }
            if (mergedBaseTags.Count > 0)
                core.BaseTagsOverride = mergedBaseTags;
        }
        PlayerLayerModifierBridge.SetAttachedStandardPrices(core, repo?.GameMode?.StandardPrices);

        if (ShopEngine.ToCoreTier(cDto.Tier) != core.Tier)
            core.SetTier(ShopEngine.ToCoreTier(cDto.Tier), isTemporary: true);

        if (cDto.PermanentExtraEnchantments is { Count: > 0 })
            core.SyncPermanentExtraEnchantments(cDto.PermanentExtraEnchantments);
        int restoreTotalSlots = Math.Clamp(
            1 + (cDto.PermanentExtraEnchantments?.Count ?? 0)
              + (string.IsNullOrWhiteSpace(cDto.DayEnchantment) ? 0 : 1) + (cDto.DayExtraEnchantments?.Count ?? 0)
              + (string.IsNullOrWhiteSpace(cDto.HourEnchantment) ? 0 : 1) + (cDto.HourExtraEnchantments?.Count ?? 0),
            1,
            CardInstance.UnlimitedEnchantmentSlots);
        if (cDto.DayExtraEnchantments is { Count: > 0 } || !string.IsNullOrWhiteSpace(cDto.DayEnchantment))
        {
            if (cDto.DayExtraEnchantments is { Count: > 0 })
            {
                for (int i = cDto.DayExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrWhiteSpace(cDto.DayExtraEnchantments[i]))
                        core.ApplyEnchantmentWithSlotLimit(cDto.DayExtraEnchantments[i], DurationTarget.Day, preventOverride: false, maxSlots: restoreTotalSlots);
                }
            }
            if (!string.IsNullOrWhiteSpace(cDto.DayEnchantment))
                core.ApplyEnchantmentWithSlotLimit(cDto.DayEnchantment, DurationTarget.Day, preventOverride: false, maxSlots: restoreTotalSlots);
        }
        if (cDto.IsDirectionReversed)
            core.IsDirectionReversed = true;
        if (cDto.HourExtraEnchantments is { Count: > 0 } || !string.IsNullOrWhiteSpace(cDto.HourEnchantment))
        {
            if (cDto.HourExtraEnchantments is { Count: > 0 })
            {
                for (int i = cDto.HourExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrWhiteSpace(cDto.HourExtraEnchantments[i]))
                        core.ApplyEnchantmentWithSlotLimit(cDto.HourExtraEnchantments[i], DurationTarget.Hour, preventOverride: false, maxSlots: restoreTotalSlots);
                }
            }
            if (!string.IsNullOrWhiteSpace(cDto.HourEnchantment))
                core.ApplyEnchantmentWithSlotLimit(cDto.HourEnchantment, DurationTarget.Hour, preventOverride: false, maxSlots: restoreTotalSlots);
        }

        bool stripHistoricalClearedQuests = historicalOverrides != null
            && historicalOverrides.ContainsKey(coreTpl.Id)
            && !(coreTpl.Quests is { Count: > 0 });

        if (cDto.CompletedQuests is { Count: > 0 } && !stripHistoricalClearedQuests)
        {
            foreach (string q in cDto.CompletedQuests)
                core.CompletedQuests.Add(q);
            core.RebuildTierAndEnchantmentData();
        }

        CopyDoubleDict(cDto.PermanentAdd, core.PermanentAdd);
        CopyDoubleDict(cDto.PermanentMult, core.PermanentMult);
        CopyDoubleDict(cDto.PermanentAdditiveMult, core.PermanentAdditiveMult);
        CopyDoubleDict(cDto.HourAdd, core.HourAdd);
        CopyDoubleDict(cDto.HourMult, core.HourMult);
        CopyDoubleDict(cDto.HourAdditiveMult, core.HourAdditiveMult);
        CopyDoubleDict(cDto.DayAdd, core.DayAdd);
        CopyDoubleDict(cDto.DayMult, core.DayMult);
        CopyDoubleDict(cDto.DayAdditiveMult, core.DayAdditiveMult);

        if (cDto.ExtraTags != null)
        {
            foreach (string tag in cDto.ExtraTags)
            {
                if (CardTagContract.IsAttributeBackedStatePseudoTag(tag))
                {
                    if (!core.PermanentAdd.TryGetValue("Tiny", out double pt) || pt <= 0)
                        core.PermanentAdd["Tiny"] = 1.0;
                    continue;
                }
                core.ExtraTags.Add(tag);
            }
        }
        if (cDto.PermanentRemovedTags != null)
            foreach (string tag in cDto.PermanentRemovedTags) core.PermanentRemovedTags.Add(tag);
        if (cDto.DayTags != null)
        {
            foreach (string tag in cDto.DayTags)
            {
                if (CardTagContract.IsAttributeBackedStatePseudoTag(tag)) continue;
                core.DayTags.Add(tag);
            }
        }
        if (cDto.DayRemovedTags != null)
            foreach (string tag in cDto.DayRemovedTags) core.DayRemovedTags.Add(tag);
        if (cDto.HourTags != null)
        {
            foreach (string tag in cDto.HourTags)
            {
                if (CardTagContract.IsAttributeBackedStatePseudoTag(tag)) continue;
                core.HourTags.Add(tag);
            }
        }
        if (cDto.HourRemovedTags != null)
            foreach (string tag in cDto.HourRemovedTags) core.HourRemovedTags.Add(tag);
        core.MarkAttributeDirty();
        if (!stripHistoricalClearedQuests)
        {
            CopyDoubleDict(cDto.QuestProgress, core.QuestProgress);
        }

        if (!string.IsNullOrEmpty(cDto.TransformReplacementTemplateId))
        {
            core.TransformReplacementTemplateId = cDto.TransformReplacementTemplateId;
        }

        // V4 禁忌卡牌灵魂缝合无损重建（恢复 GraftedData / GraftedAbilities / GraftedAuras / GraftedAttrBonuses）
        if (cDto.GraftedData != null)
        {
            RunState.RestoreGraftedStateOnCoreCard(core, cDto.GraftedData, repo);
        }

        core.StartSlot = cDto.Socket.HasValue ? (int)cDto.Socket.Value : cDto.StartSlot;
        // 还原所有永久/按日/按小时属性修饰符后重新补满有效弹药上限
        core.RefillAmmoToMax();
        return core;
    }

    private static void CopyDoubleDict(IDictionary<string, double>? src, IDictionary<string, double> dst)
    {
        if (src == null) return;
        foreach (var kv in src)
            dst[kv.Key] = kv.Value;
    }

    private static void PlaceEntriesIntoGrid(
        List<RunState.CardEntry> entries,
        BoardGrid grid,
        EInventorySection targetSection,
        int defaultSlot,
        List<RunState.CardEntry>? fallbackEntries)
    {
        var ordered = entries
            .OrderBy(e => e.Socket.HasValue ? (int)e.Socket.Value : int.MaxValue)
            .ToList();

        foreach (var entry in ordered)
        {
            if (entry.CoreCard == null) continue;
            entry.Size = entry.CoreCard.EffectiveSize switch
            {
                CardSize.Large => ECardSize.Large,
                CardSize.Medium => ECardSize.Medium,
                _ => ECardSize.Small,
            };

            int desired = entry.Socket.HasValue
                ? (int)entry.Socket.Value
                : (entry.CoreCard.StartSlot >= 0 ? entry.CoreCard.StartSlot : defaultSlot);

            bool placed = desired >= 0 && grid.TryPlaceOrShift(entry.CoreCard, desired);
            if (!placed)
            {
                int auto = grid.FindFirstAvailableSlot(entry.CoreCard);
                if (auto >= 0)
                    placed = grid.TryPlaceOrShift(entry.CoreCard, auto);
                else
                    placed = grid.TryAddAuto(entry.CoreCard);
            }

            if (!placed)
            {
                if (fallbackEntries != null)
                {
                    entry.Section = EInventorySection.Stash;
                    entry.Socket = null;
                    entry.CoreCard.StartSlot = -1;
                    fallbackEntries.Add(entry);
                }
                else
                {
                    // 手牌与背包双区均无空位时标记 Socket=null 供外层反序列化兜底清理，严禁留存落位失败的幽灵物品进入在线快照
                    entry.Socket = null;
                    entry.CoreCard.StartSlot = -1;
                }
            }
        }

        // 将网格权威坐标全量写回该区每一张卡，避免 TryPlaceOrShift 挤开邻卡后旧卡 Socket 失步
        foreach (var entry in ordered)
        {
            if (entry.CoreCard == null || !grid.Cards.Contains(entry.CoreCard)) continue;
            entry.Section = targetSection;
            entry.Socket = (EContainerSocketId)Math.Clamp(entry.CoreCard.StartSlot, 0, 9);
        }
    }

    private static string MapCoreType(ECardType type) => type switch
    {
        ECardType.Skill => "Skill",
        ECardType.EventEncounter => "EventEncounter",
        ECardType.EncounterStep => "EncounterStep",
        ECardType.PedestalEncounter => "PedestalEncounter",
        ECardType.CombatEncounter => "CombatEncounter",
        ECardType.PvpEncounter => "PvpEncounter",
        ECardType.SocketEffect => "SocketEffect",
        ECardType.PlayerEffect => "PlayerEffect",
        _ => "Item",
    };

    private static SelectionRulesSnapshotDto ToRulesDto(TSelectionContextRules? rules)
    {
        rules ??= new TSelectionContextRules();
        return new SelectionRulesSnapshotDto
        {
            CanSelectMultiple = rules.CanSelectMultiple,
            SelectionIsFree = rules.SelectionIsFree,
            CanExit = rules.CanExit,
            WillAutoSellOnExit = rules.WillAutoSellOnExit,
            NextEncounterOnExit = rules.NextEncounterOnExit,
            RerollRules = rules.RerollRules == null
                ? null
                : new RerollRulesSnapshotDto
                {
                    TotalAllowedRerolls = rules.RerollRules.TotalAllowedRerolls,
                    CostIncrease = rules.RerollRules.CostIncrease,
                    StartingCost = rules.RerollRules.StartingCost,
                    CostMax = rules.RerollRules.CostMax,
                },
        };
    }

    private static TSelectionContextRules FromRulesDto(SelectionRulesSnapshotDto dto)
    {
        return new TSelectionContextRules
        {
            CanSelectMultiple = dto.CanSelectMultiple,
            SelectionIsFree = dto.SelectionIsFree,
            CanExit = dto.CanExit,
            WillAutoSellOnExit = dto.WillAutoSellOnExit,
            NextEncounterOnExit = dto.NextEncounterOnExit,
            RerollRules = dto.RerollRules == null
                ? null
                : new RerollRules
                {
                    TotalAllowedRerolls = dto.RerollRules.TotalAllowedRerolls,
                    CostIncrease = dto.RerollRules.CostIncrease,
                    StartingCost = dto.RerollRules.StartingCost,
                    CostMax = dto.RerollRules.CostMax,
                },
        };
    }
}
