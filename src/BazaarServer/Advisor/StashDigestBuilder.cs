using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Game;
using BazaarServer.Planner;

namespace BazaarServer.Advisor;

/// <summary>
/// 背包关闭态实时摘要（向后兼容旧版 items 契约，并新增对标 LKI 的零噪音语义分层 hints / deployReminders / currencyTrackers）。
/// </summary>
public sealed class StashDigestDto
{
    public int StashCount { get; init; }

    /// <summary>当前是否处于 PvE 打野备战态（三选一野怪或野怪战前选择）。</summary>
    public bool IsPvePlanning { get; init; }

    /// <summary>当前是否处于 PvP 对决备战态（第 6 小时等英雄对决战前）。</summary>
    public bool IsPvpPlanning { get; init; }

    /// <summary>当前是否处于任意战斗备战态（PvE 或 PvP 战前）。</summary>
    public bool IsCombatPlanning { get; init; }

    /// <summary>
    /// 【推荐前端直接消费·零噪音】按 LKI 视觉优先级排好序的左下角统一提示行：
    /// 仅包含可交付包裹（Delivery）、常驻空位警示（LeftEmpty）、打野/开战防遗忘上场提醒（DeployReminder / BoardWarning）、
    /// 备战期装配线拆解（AssemblyLine）与每小时动态变值货币/锤子进度条（ValueTracker）。
    /// 列表为空时前端直接隐藏整个面板。
    /// </summary>
    public List<StashHintRowDto> Hints { get; init; } = new();

    /// <summary>【A 类独立强语义】当前备战态生效的上场/防遗忘提醒（打野永久成长/战利品/转化 + 满层蕨叶蜘蛛 + PvP 专属成长）。</summary>
    public List<StashDeployReminderDto> DeployReminders { get; init; } = new();

    /// <summary>【B 类独立强语义】每小时动态变值货币（如加密货币 Crypto 及同类 Mod 变值币）与锤子进度跟踪。</summary>
    public List<StashCurrencyValueDto> CurrencyTrackers { get; init; } = new();

    /// <summary>【向后兼容字段】供旧版客户端、Web 端与历史测试消费（已彻底移除当铺/口香糖机等泛经济误报与 Utility 噪音）。</summary>
    public List<StashDigestItemDto> Items { get; init; } = new();
}

/// <summary>
/// 左下角背包提示统一渲染行（覆盖圆点提醒行与底部进度条数值行两种 LKI 形态）。
/// </summary>
public sealed class StashHintRowDto
{
    /// <summary>语义分类：Delivery / LeftEmpty / DeployReminder / BoardWarning / AssemblyLine / ValueTracker。</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>视觉色调：Gold（#FFC751）/ Warm（#FF7A6E）/ Tier（按品阶色，满额转金色）。</summary>
    public string Tone { get; init; } = "Gold";

    public string InstanceId { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;

    /// <summary>可直接展示的紧凑主文案（如「美食家巧克力不上场?」「包裹可交付」「加密货币 5 / 5  MAX」）。</summary>
    public string Text { get; init; } = string.Empty;

    public string Detail { get; init; } = string.Empty;
    public bool Highlight { get; init; }

    /// <summary>false = 左侧实心圆点 + Text；true = 左 Name + 右 ValueText（满额追加金色 MAX）+ 底部进度条。</summary>
    public bool IsValueBar { get; init; }

    public int CurrentValue { get; init; }
    public int MaxValue { get; init; }
    public bool IsMax { get; init; }
    public string Tier { get; init; } = string.Empty;
    public string ValueText { get; init; } = string.Empty;
}

/// <summary>
/// A 类强语义项：打野/战斗前防遗忘上场提醒（以及满层蕨叶蜘蛛在场反提醒）。
/// </summary>
public sealed class StashDeployReminderDto
{
    /// <summary>BenchPve / BenchPvp / MaxStackOnBoard。</summary>
    public string Kind { get; init; } = string.Empty;

    public string InstanceId { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;

    /// <summary>简练提醒文案，如「美食家巧克力不上场?」「仙女雕像不上场?」「满层蕨叶蜘蛛上场?」。</summary>
    public string Prompt { get; init; } = string.Empty;

    public string Reason { get; init; } = string.Empty;

    /// <summary>PVE / PVP。</summary>
    public string CombatScope { get; init; } = "PVE";

    public bool ActiveNow { get; init; }
}

/// <summary>
/// B 类强语义项：每小时动态变值货币（Crypto / 同类变值 Mod 货币）与锤子任务进度跟踪。
/// </summary>
public sealed class StashCurrencyValueDto
{
    /// <summary>Crypto / DynamicCurrency / Hammer。</summary>
    public string Kind { get; init; } = string.Empty;

    public string InstanceId { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;

    /// <summary>带多件序号的展示名（单件为「加密货币」，多件为「加密货币 ①」「加密货币 ②」）。</summary>
    public string Label { get; init; } = string.Empty;

    public string Tier { get; init; } = "Bronze";
    public int CurrentValue { get; init; }
    public int MaxValue { get; init; }
    public bool IsMax { get; init; }

    /// <summary>右侧数值文本，如「3 / 5」「10 / 10」或无上限变值币的「12金」。</summary>
    public string DisplayValue { get; init; } = string.Empty;

    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// 旧版兼容单条背包摘要项（Category：Deploy / Parcel / AssemblyLine / Quest / Crypto）。
/// </summary>
public sealed class StashDigestItemDto
{
    /// <summary>分类标识：Deploy / Parcel / AssemblyLine / Quest / Crypto。</summary>
    public string Category { get; init; } = string.Empty;

    public string InstanceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Badge { get; init; } = string.Empty;
    public bool Highlight { get; init; }
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// 服务端权威背包摘要构造器（对标 LKI 1.0.23 零噪音克制哲学 + 数据驱动全量原版/Mod 兼容）：
/// - 严格只读扫描 <see cref="RunState"/>（Stash / Hand / SelectionSet / CurrentEncounterId / State）与 <see cref="GameDataRepository"/>；
/// - A 类（上场防遗忘）：仅在 PvE/PvP 对应备战态提示真正会错失永久成长/战利品/转化的未上场物品（含 LKI 12 卡 + 仙女雕像/曲奇/彩绘玻璃窗/狼筅 + PvP 护膝/通缉令 + 满层蕨叶蜘蛛 + 同类 Mod 卡）；
/// - B 类（变值货币与核心进度）：仅跟踪每小时波动变值货币（Crypto 及同类 `TTriggerOnHourStarted + SellPrice + TRangeValue` Mod 卡）与锤子（Hammer 买 10 工具），彻底剔除当铺/口香糖机等泛经济误报；
/// - 零写死噪音：包裹仅目标商人出场时在 Hints 提醒，装配线仅战斗备战态在 Hints 提醒，空位警示仅在回馈卡/和平铸箱/液压机左侧为空时提醒；无事则 Hints 为空。
/// </summary>
public static class StashDigestBuilder
{
    // ── LKI 基准原版 TemplateId 常量 ─────────────────────────────────────────

    public const string HuntingKnifeTemplateId = "9f098979-e499-406c-a6a1-2bc98e88afab";
    public const string BoomerangTemplateId = "af43730d-efaa-4a1d-adeb-bf31d536acf0";
    public const string ConcealedDaggerTemplateId = "5e17cfc3-25c0-4a74-8a33-07ee972e6f6e";
    public const string SilverStakeTemplateId = "3d7961f0-62fa-4b20-94a0-9034ccda129c";
    public const string CandyMailTemplateId = "9b499211-2c75-4781-a0e2-a0dab7d5dc5a";
    public const string SuperSyrupTemplateId = "8863af7b-4b2d-4456-81d8-e1d9f0dce4a9";
    public const string EpicureanChocolateTemplateId = "ca45968e-c996-412b-b359-7bfc3e70e893";
    public const string MemoryCardTemplateId = "566b5c63-4201-41d3-b6d5-0eb527db396a";
    public const string CrystalBonsaiTemplateId = "7da204dd-87ed-45cb-b62b-61904b41baa4";
    public const string BriefcaseTemplateId = "0c99ece6-4aa5-40ac-a663-dc81df03a694";
    public const string DragonToothTemplateId = "3b32361e-2ddc-47b6-bcce-0ac560cb407b";
    public const string HatchetTemplateId = "349fc81f-2b3a-4d39-beaa-6a0d5105a19a";

    public const string SpiderFernTemplateId = "a11bf085-c976-4721-a438-76a0fb36f4a8";
    public const string FairyStatueTemplateId = "d19486fe-3222-42d5-a2c6-b885611893d9";

    public const string RewardsCardTemplateId = "45defd20-6c4e-40a7-b2eb-4c4d2284eabd";
    public const string PeacewroughtTemplateId = "ae22e12a-b6a8-4199-bf1c-82bcbad8f395";
    public const string HydraulicPressTemplateId = "ad80a892-eddc-4856-9a62-9e8f305dd922";
    public const string AssemblyLineTemplateId = "85a8c6f1-b74e-49f3-817b-680112b69ac0";

    public const string CryptoTemplateId = "2434460c-af35-4dde-a69f-1f8781c807d2";
    public const string HammerTemplateId = "f8dd1239-f4a3-4bca-b975-2125906e7fcb";
    public const int HammerQuestTarget = 10;

    private static readonly Dictionary<string, string> CuratedPveBenchReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        [HuntingKnifeTemplateId] = "击败野怪可获得毛皮战利品",
        [BoomerangTemplateId] = "击败野怪可获得随机战利品",
        [ConcealedDaggerTemplateId] = "开战即永久获得金币",
        [SilverStakeTemplateId] = "击败野怪可永久提升伤害",
        [CandyMailTemplateId] = "战后为相邻物品永久增加护盾并销毁自身",
        [SuperSyrupTemplateId] = "战后为相邻物品永久增加暴击率并销毁自身",
        [EpicureanChocolateTemplateId] = "战后为相邻物品永久增加伤害并销毁自身",
        [MemoryCardTemplateId] = "战斗中每次触发永久提升自身价值",
        [CrystalBonsaiTemplateId] = "开战即永久提升自身价值",
        [BriefcaseTemplateId] = "赢得战斗可获得零钱战利品",
        [DragonToothTemplateId] = "开战消耗金币为全场物品永久增加伤害",
        [HatchetTemplateId] = "击败野怪可获得松露战利品",
    };

    private static readonly string[] CircledOrdinals =
    {
        string.Empty, "①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧", "⑨", "⑩"
    };

    private readonly record struct RankedDigestItem(int Priority, int Slot, StashDigestItemDto Item);

    public enum DeployReminderScope
    {
        None = 0,
        PvePlanning = 1,
        PvpOnly = 2,
    }

    private readonly record struct RawCurrencyTracker(
        int Slot,
        string Kind,
        string InstanceId,
        string TemplateId,
        string Name,
        string Tier,
        int CurrentValue,
        int MaxValue,
        bool IsMax,
        string DisplayValue,
        string Detail);

    /// <summary>
    /// 从当前活跃局权威状态只读构造背包摘要（耗时 &lt; 0.1ms，严禁修改 <paramref name="run"/>）。
    /// </summary>
    public static StashDigestDto Build(RunState? run, GameDataRepository? repo)
    {
        if (run == null || repo == null)
            return new StashDigestDto();

        var stashEntries = new List<RunState.CardEntry>(10);
        var handEntries = new List<RunState.CardEntry>(10);

        foreach (var card in run.Cards.Values)
        {
            if (card.Owner != ECombatantId.Player)
                continue;
            if (card.Type != ECardType.Item)
                continue;
            if (card.CoreCard is { IsDestroyed: true } || card.State != ECardState.Alive)
                continue;

            if (card.Section == EInventorySection.Stash)
                stashEntries.Add(card);
            else if (card.Section == EInventorySection.Hand)
                handEntries.Add(card);
        }

        stashEntries.Sort(CompareEntryBySlot);
        handEntries.Sort(CompareEntryBySlot);

        // 收集当前遭遇与货架选项，并精准判定 PvE / PvP 备战阶段
        var activeEncounterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalizedId(activeEncounterIds, run.CurrentEncounterId);
        AddNormalizedId(activeEncounterIds, run.ParentEncounterTemplateId);

        var selectionEncounterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectionEncounterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ResolvePlanningAndSelectionContext(
            run,
            repo,
            selectionEncounterIds,
            selectionEncounterNames,
            out bool isPvePlanning,
            out bool isPvpPlanning);
        bool isCombatPlanning = isPvePlanning || isPvpPlanning;

        // 即使背包为空，仍需检查场上卡提醒（满层蕨叶蜘蛛、回馈卡左侧为空）
        if (stashEntries.Count == 0 && handEntries.Count == 0)
        {
            return new StashDigestDto
            {
                StashCount = 0,
                IsPvePlanning = isPvePlanning,
                IsPvpPlanning = isPvpPlanning,
                IsCombatPlanning = isCombatPlanning,
            };
        }

        var stashSlotMap = BuildSlotMap(stashEntries);
        var handSlotMap = BuildSlotMap(handEntries);

        // 记录当前已上场物品的 TemplateId（与 LKI 一致：同名卡已在场上时，不再提醒背包副本）
        var boardTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < handEntries.Count; i++)
        {
            string bTplId = RunState.ResolveCoreTemplateId(handEntries[i]);
            if (!string.IsNullOrWhiteSpace(bTplId))
                boardTemplateIds.Add(bTplId);
        }

        var deliveryHints = new List<StashHintRowDto>(2);
        var seenDeliveryMerchants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var leftEmptyHints = new List<StashHintRowDto>(3);
        var deployHints = new List<StashHintRowDto>(4);
        var assemblyHints = new List<StashHintRowDto>(2);
        var deployReminders = new List<StashDeployReminderDto>(4);
        var rawTrackers = new List<RawCurrencyTracker>(4);
        var rankedLegacy = new List<RankedDigestItem>(stashEntries.Count + 2);
        var prices = repo.GameMode?.StandardPrices;

        // ── 0. 场上卡检查（与 LKI 对齐：回馈卡左侧为空 + 满层蕨叶蜘蛛反提醒） ──
        CollectBoardAdvisories(
            handEntries,
            handSlotMap,
            repo,
            isPvePlanning,
            leftEmptyHints,
            deployReminders,
            deployHints,
            rankedLegacy);

        // ── 1. 扫描背包全部物品，按严格语义分层收集 ───────────────────────────
        var emittedBenchTemplates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < stashEntries.Count; i++)
        {
            var entry = stashEntries[i];
            string tplId = RunState.ResolveCoreTemplateId(entry);
            var tpl = entry.CoreCard?.Template ?? repo.GetCard(tplId);
            string nameZh = ResolveCardNameZh(entry, tpl, repo);
            int startSlot = ResolveStartSlot(entry);

            // 1a. 背包左侧空位常驻警示（和平铸箱 / 液压机，对齐 LKI n 类）
            if (IsStashLeftNeighborCard(tplId) && IsLeftSlotEmpty(entry, startSlot, stashSlotMap))
            {
                string prompt = $"{nameZh}左侧为空";
                leftEmptyHints.Add(new StashHintRowDto
                {
                    Kind = "LeftEmpty",
                    Tone = "Warm",
                    InstanceId = entry.InstanceId,
                    TemplateId = tplId,
                    Name = nameZh,
                    Text = prompt,
                    Detail = $"「{nameZh}」需在左侧放置目标物品才能生效",
                    Highlight = false,
                    IsValueBar = false,
                    Tier = entry.Tier.ToString(),
                });
            }

            // 1b. A 类：打野/战斗前防遗忘上场提醒（仅在对应备战态输出，且场上未已有同名卡）
            if (isCombatPlanning &&
                !string.IsNullOrWhiteSpace(tplId) &&
                !boardTemplateIds.Contains(tplId) &&
                ClassifyDeployReminder(tplId, tpl, out var scope, out string deployReason))
            {
                bool activeNow = (scope == DeployReminderScope.PvePlanning && isPvePlanning)
                              || (scope == DeployReminderScope.PvpOnly && isPvpPlanning);
                if (activeNow && emittedBenchTemplates.Add(tplId))
                {
                    string prompt = $"{nameZh}不上场?";
                    string scopeStr = scope == DeployReminderScope.PvpOnly ? "PVP" : "PVE";
                    string kindStr = scope == DeployReminderScope.PvpOnly ? "BenchPvp" : "BenchPve";

                    deployReminders.Add(new StashDeployReminderDto
                    {
                        Kind = kindStr,
                        InstanceId = entry.InstanceId,
                        TemplateId = tplId,
                        Name = nameZh,
                        Prompt = prompt,
                        Reason = deployReason,
                        CombatScope = scopeStr,
                        ActiveNow = true,
                    });

                    deployHints.Add(new StashHintRowDto
                    {
                        Kind = "DeployReminder",
                        Tone = "Gold",
                        InstanceId = entry.InstanceId,
                        TemplateId = tplId,
                        Name = nameZh,
                        Text = prompt,
                        Detail = deployReason,
                        Highlight = true,
                        IsValueBar = false,
                        Tier = entry.Tier.ToString(),
                    });

                    rankedLegacy.Add(new RankedDigestItem(0, startSlot, new StashDigestItemDto
                    {
                        Category = "Deploy",
                        InstanceId = entry.InstanceId,
                        Name = nameZh,
                        Badge = "不上场?",
                        Highlight = true,
                        Detail = deployReason,
                    }));
                }
            }

            // 1c. B 类：每小时动态变值货币（Crypto / 同结构 Mod 货币）与锤子进度（Hammer）
            bool matchedCurrencyOrHammerTracker = TryCollectCurrencyOrHammerTracker(
                run,
                entry,
                tplId,
                tpl,
                nameZh,
                startSlot,
                prices,
                out var tracker,
                out var legacyCryptoItem);

            if (matchedCurrencyOrHammerTracker)
            {
                rawTrackers.Add(tracker);
                if (legacyCryptoItem != null)
                {
                    rankedLegacy.Add(new RankedDigestItem(4, startSlot, legacyCryptoItem));
                    continue;
                }
            }

            // 1d. 包裹与目标商人（Parcel）：Hints 仅目标商人已出场/已在场时提醒；旧 Items 保持兼容
            if (TryBuildParcelItem(
                entry,
                tplId,
                tpl,
                nameZh,
                repo,
                activeEncounterIds,
                selectionEncounterIds,
                selectionEncounterNames,
                out var parcelLegacy,
                out bool parcelDeliverable,
                out string deliverableMerchant))
            {
                if (parcelDeliverable && seenDeliveryMerchants.Add(deliverableMerchant))
                {
                    deliveryHints.Add(new StashHintRowDto
                    {
                        Kind = "Delivery",
                        Tone = "Gold",
                        InstanceId = entry.InstanceId,
                        TemplateId = tplId,
                        Name = nameZh,
                        Text = "包裹可交付",
                        Detail = parcelLegacy.Detail,
                        Highlight = true,
                        IsValueBar = false,
                        Tier = entry.Tier.ToString(),
                    });
                }
                rankedLegacy.Add(new RankedDigestItem(1, startSlot, parcelLegacy));
                continue;
            }

            // 1e. 装配线 / 背包邻接拆解转化（AssemblyLine）：Hints 仅战斗备战态输出；旧 Items 保持兼容
            if (TryBuildAssemblyLineItem(
                entry,
                tplId,
                tpl,
                nameZh,
                startSlot,
                stashSlotMap,
                repo,
                out var assemblyLegacy,
                out string assemblyHintText,
                out bool assemblyHintHighlight))
            {
                if (isCombatPlanning)
                {
                    assemblyHints.Add(new StashHintRowDto
                    {
                        Kind = "AssemblyLine",
                        Tone = "Gold",
                        InstanceId = entry.InstanceId,
                        TemplateId = tplId,
                        Name = nameZh,
                        Text = assemblyHintText,
                        Detail = assemblyLegacy.Detail,
                        Highlight = assemblyHintHighlight,
                        IsValueBar = false,
                        Tier = entry.Tier.ToString(),
                    });
                }
                rankedLegacy.Add(new RankedDigestItem(2, startSlot, assemblyLegacy));
                continue;
            }

            // 1f. 锤子 / 持有充能任务卡（仅写入旧 Items 保持向后兼容，不污染 LKI 精简 Hints）
            if (TryBuildQuestOrHammerLegacyItem(
                entry,
                tpl,
                nameZh,
                handEntries,
                repo,
                out var questLegacy))
            {
                rankedLegacy.Add(new RankedDigestItem(3, startSlot, questLegacy));
            }
        }

        // ── 2. 组装 B 类 CurrencyTrackers（多件同类型自动附加 ① ② 编号）与进度条行 ──
        var currencyTrackers = new List<StashCurrencyValueDto>(rawTrackers.Count);
        var valueTrackerHints = new List<StashHintRowDto>(rawTrackers.Count);
        if (rawTrackers.Count > 0)
        {
            rawTrackers.Sort(static (a, b) =>
            {
                int slotCmp = a.Slot.CompareTo(b.Slot);
                return slotCmp != 0 ? slotCmp : string.CompareOrdinal(a.InstanceId, b.InstanceId);
            });

            var kindTotals = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < rawTrackers.Count; i++)
            {
                string k = rawTrackers[i].Kind;
                kindTotals[k] = kindTotals.GetValueOrDefault(k, 0) + 1;
            }

            var kindSeen = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < rawTrackers.Count; i++)
            {
                var raw = rawTrackers[i];
                int seq = kindSeen.GetValueOrDefault(raw.Kind, 0) + 1;
                kindSeen[raw.Kind] = seq;
                string label = kindTotals[raw.Kind] > 1
                    ? $"{raw.Name} {FormatCircledOrdinal(seq)}"
                    : raw.Name;

                currencyTrackers.Add(new StashCurrencyValueDto
                {
                    Kind = raw.Kind,
                    InstanceId = raw.InstanceId,
                    TemplateId = raw.TemplateId,
                    Name = raw.Name,
                    Label = label,
                    Tier = raw.Tier,
                    CurrentValue = raw.CurrentValue,
                    MaxValue = raw.MaxValue,
                    IsMax = raw.IsMax,
                    DisplayValue = raw.DisplayValue,
                    Detail = raw.Detail,
                });

                string fullText = raw.IsMax
                    ? $"{label} {raw.DisplayValue}  MAX"
                    : $"{label} {raw.DisplayValue}";

                valueTrackerHints.Add(new StashHintRowDto
                {
                    Kind = "ValueTracker",
                    Tone = raw.IsMax ? "Gold" : "Tier",
                    InstanceId = raw.InstanceId,
                    TemplateId = raw.TemplateId,
                    Name = label,
                    Text = fullText,
                    Detail = raw.Detail,
                    Highlight = raw.IsMax,
                    IsValueBar = true,
                    CurrentValue = raw.CurrentValue,
                    MaxValue = raw.MaxValue,
                    IsMax = raw.IsMax,
                    Tier = raw.Tier,
                    ValueText = raw.DisplayValue,
                });
            }
        }

        // ── 3. 按 LKI 视觉优先级组装统一 Hints 列表 ───────────────────────────
        // 顺序：Delivery（包裹可交付） -> LeftEmpty（常驻空位警示） -> DeployReminder/BoardWarning（打野/开战防遗忘）
        //       -> AssemblyLine（备战拆解） -> ValueTracker（每小时变值货币 / 锤子进度条）
        var hints = new List<StashHintRowDto>(
            deliveryHints.Count + leftEmptyHints.Count + deployHints.Count + assemblyHints.Count + valueTrackerHints.Count);
        hints.AddRange(deliveryHints);
        hints.AddRange(leftEmptyHints);
        hints.AddRange(deployHints);
        hints.AddRange(assemblyHints);
        hints.AddRange(valueTrackerHints);

        // ── 4. 排序向后兼容 Items 列表 ────────────────────────────────────────
        rankedLegacy.Sort(static (a, b) =>
        {
            int hlCmp = b.Item.Highlight.CompareTo(a.Item.Highlight);
            if (hlCmp != 0) return hlCmp;
            int priCmp = a.Priority.CompareTo(b.Priority);
            if (priCmp != 0) return priCmp;
            int slotCmp = a.Slot.CompareTo(b.Slot);
            if (slotCmp != 0) return slotCmp;
            return string.CompareOrdinal(a.Item.InstanceId, b.Item.InstanceId);
        });

        var legacyItems = new List<StashDigestItemDto>(rankedLegacy.Count);
        for (int i = 0; i < rankedLegacy.Count; i++)
            legacyItems.Add(rankedLegacy[i].Item);

        return new StashDigestDto
        {
            StashCount = stashEntries.Count,
            IsPvePlanning = isPvePlanning,
            IsPvpPlanning = isPvpPlanning,
            IsCombatPlanning = isCombatPlanning,
            Hints = hints,
            DeployReminders = deployReminders,
            CurrencyTrackers = currencyTrackers,
            Items = legacyItems,
        };
    }

    // =========================================================================
    // 0. 备战阶段判定 & 场上卡提醒（满层蕨叶蜘蛛 / 回馈卡左侧为空）
    // =========================================================================

    private static void ResolvePlanningAndSelectionContext(
        RunState run,
        GameDataRepository repo,
        HashSet<string> selectionEncounterIds,
        HashSet<string> selectionEncounterNames,
        out bool isPvePlanning,
        out bool isPvpPlanning)
    {
        isPvePlanning = false;
        isPvpPlanning = false;

        bool canBeCombatPlanning = run.State is ERunState.Choice or ERunState.Encounter;

        if (run.SelectionSet != null)
        {
            for (int i = 0; i < run.SelectionSet.Count; i++)
            {
                string sid = run.SelectionSet[i];
                if (string.IsNullOrWhiteSpace(sid) || !run.Cards.TryGetValue(sid, out var selEntry))
                    continue;

                string selTplId = RunState.ResolveCoreTemplateId(selEntry);
                AddNormalizedId(selectionEncounterIds, selTplId);
                if (selEntry.TemplateId != Guid.Empty)
                    AddNormalizedId(selectionEncounterIds, selEntry.TemplateId.ToString("D"));

                var selTpl = selEntry.CoreCard?.Template ?? repo.GetCard(selTplId);
                if (selTpl != null)
                {
                    if (!string.IsNullOrWhiteSpace(selTpl.InternalName))
                        selectionEncounterNames.Add(selTpl.InternalName.Trim());
                    string zh = ResolveCardNameZh(selTpl, repo);
                    if (!string.IsNullOrWhiteSpace(zh))
                        selectionEncounterNames.Add(zh);
                }

                if (!canBeCombatPlanning)
                    continue;

                if (IsPvpEncounterEntry(selEntry, selTplId, selTpl))
                {
                    isPvpPlanning = true;
                }
                else if (selEntry.Type == ECardType.CombatEncounter ||
                         (selTpl != null && string.Equals(selTpl.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)))
                {
                    isPvePlanning = true;
                }
            }
        }

        // 兜底：若已进入某战斗遭遇的战前过渡态（CurrentEncounterId 指向战斗遭遇且状态仍为 Encounter）
        if (canBeCombatPlanning && !isPvePlanning && !isPvpPlanning && !string.IsNullOrWhiteSpace(run.CurrentEncounterId))
        {
            var curTpl = repo.GetCard(run.CurrentEncounterId);
            if (IsPvpEncounterTemplate(run.CurrentEncounterId, curTpl))
                isPvpPlanning = true;
            else if (curTpl != null && string.Equals(curTpl.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
                isPvePlanning = true;
        }
    }

    private static bool IsPvpEncounterEntry(RunState.CardEntry entry, string templateId, CardTemplate? tpl)
    {
        if (entry.Type == ECardType.PvpEncounter)
            return true;
        return IsPvpEncounterTemplate(templateId, tpl);
    }

    private static bool IsPvpEncounterTemplate(string templateId, CardTemplate? tpl)
    {
        if (string.Equals(templateId, ShopEngine.Hour6PvpCardId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (tpl != null)
        {
            if (string.Equals(tpl.Type, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(tpl.InternalName) &&
                tpl.InternalName.Contains("PvP", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void CollectBoardAdvisories(
        List<RunState.CardEntry> handEntries,
        RunState.CardEntry?[] handSlotMap,
        GameDataRepository repo,
        bool isPvePlanning,
        List<StashHintRowDto> leftEmptyHints,
        List<StashDeployReminderDto> deployReminders,
        List<StashHintRowDto> deployHints,
        List<RankedDigestItem> rankedLegacy)
    {
        bool emittedSpiderFern = false;

        for (int i = 0; i < handEntries.Count; i++)
        {
            var entry = handEntries[i];
            string tplId = RunState.ResolveCoreTemplateId(entry);
            var tpl = entry.CoreCard?.Template ?? repo.GetCard(tplId);
            string nameZh = ResolveCardNameZh(entry, tpl, repo);
            int startSlot = ResolveStartSlot(entry);

            // 1. 回馈卡（Rewards Card）在场上且场上至少 2 件物品、左侧为空
            if (handEntries.Count >= 2 &&
                string.Equals(tplId, RewardsCardTemplateId, StringComparison.OrdinalIgnoreCase) &&
                IsLeftSlotEmpty(entry, startSlot, handSlotMap))
            {
                string prompt = $"{nameZh}左侧为空";
                leftEmptyHints.Add(new StashHintRowDto
                {
                    Kind = "LeftEmpty",
                    Tone = "Warm",
                    InstanceId = entry.InstanceId,
                    TemplateId = tplId,
                    Name = nameZh,
                    Text = prompt,
                    Detail = $"「{nameZh}」访问商人时会提升自身与左侧物品价值，当前左侧为空",
                    Highlight = false,
                    IsValueBar = false,
                    Tier = entry.Tier.ToString(),
                });
            }

            // 2. 满层蕨叶蜘蛛（Spider Fern）在 PvE 备战态仍在场上 -> 反向提醒避免胜场清零
            if (isPvePlanning &&
                !emittedSpiderFern &&
                string.Equals(tplId, SpiderFernTemplateId, StringComparison.OrdinalIgnoreCase) &&
                IsSpiderFernMaxStacked(entry, tpl))
            {
                emittedSpiderFern = true;
                string prompt = $"满层{nameZh}上场?";
                const string reason = "多重触发层数已达上限，继续获胜将会重置层数";

                deployReminders.Add(new StashDeployReminderDto
                {
                    Kind = "MaxStackOnBoard",
                    InstanceId = entry.InstanceId,
                    TemplateId = tplId,
                    Name = nameZh,
                    Prompt = prompt,
                    Reason = reason,
                    CombatScope = "PVE",
                    ActiveNow = true,
                });

                deployHints.Add(new StashHintRowDto
                {
                    Kind = "BoardWarning",
                    Tone = "Gold",
                    InstanceId = entry.InstanceId,
                    TemplateId = tplId,
                    Name = nameZh,
                    Text = prompt,
                    Detail = reason,
                    Highlight = true,
                    IsValueBar = false,
                    Tier = entry.Tier.ToString(),
                });

                rankedLegacy.Add(new RankedDigestItem(0, startSlot, new StashDigestItemDto
                {
                    Category = "Deploy",
                    InstanceId = entry.InstanceId,
                    Name = nameZh,
                    Badge = "满层上场?",
                    Highlight = true,
                    Detail = reason,
                }));
            }
        }
    }

    private static bool IsSpiderFernMaxStacked(RunState.CardEntry entry, CardTemplate? tpl)
    {
        int cap = ReadEffectiveIntAttribute(entry, tpl, "Custom_0", ECardAttributeType.Custom_0);
        if (cap <= 0)
            return false;
        int cur = ReadEffectiveIntAttribute(entry, tpl: null, "Custom_3", ECardAttributeType.Custom_3);
        return cur >= cap;
    }

    private static bool IsStashLeftNeighborCard(string tplId)
        => string.Equals(tplId, PeacewroughtTemplateId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(tplId, HydraulicPressTemplateId, StringComparison.OrdinalIgnoreCase);

    private static bool IsLeftSlotEmpty(RunState.CardEntry entry, int startSlot, RunState.CardEntry?[] slotMap)
    {
        int leftSlot = startSlot - 1;
        if (leftSlot < 0 || leftSlot >= slotMap.Length)
            return true;
        var neighbor = slotMap[leftSlot];
        return neighbor == null || ReferenceEquals(neighbor, entry);
    }

    // =========================================================================
    // A 类：打野/战斗前防遗忘上场判定（LKI 12 卡全覆盖 + 全量数据驱动原版/Mod 识别）
    // =========================================================================

    public static bool ClassifyDeployReminder(
        string tplId,
        CardTemplate? tpl,
        out DeployReminderScope scope,
        out string reason)
    {
        scope = DeployReminderScope.None;
        reason = string.Empty;

        if (string.Equals(tplId, SpiderFernTemplateId, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(tplId) && CuratedPveBenchReasons.TryGetValue(tplId, out var curatedReason))
        {
            scope = DeployReminderScope.PvePlanning;
            reason = curatedReason;
            return true;
        }

        if (tpl?.Abilities == null || tpl.Abilities.Count == 0)
            return false;

        foreach (var ab in tpl.Abilities.Values)
        {
            if (ab == null) continue;
            // 仅识别必须上场才触发的技能（HandOnly）；背包内也能生效的卡无需催促上场
            if (!string.Equals(ab.ActiveIn, "HandOnly", StringComparison.OrdinalIgnoreCase))
                continue;

            var trigger = ab.Trigger;
            var action = ab.Action;
            if (trigger == null || action == null)
                continue;

            string trType = trigger.Type ?? string.Empty;
            string actType = action.Type ?? string.Empty;

            if (string.Equals(trType, "TTriggerOnFightEnded", StringComparison.OrdinalIgnoreCase))
            {
                // 战败惩罚（如输掉销毁自身）不是上场收益
                if (string.Equals(trigger.CombatOutcome, "Lose", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(actType, "TActionCardDestroy", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? inferredReason = ClassifyPermanentFightEndedReward(actType, action);
                if (inferredReason != null)
                {
                    bool pvpOnly = string.Equals(trigger.CombatType, "PVP", StringComparison.OrdinalIgnoreCase);
                    scope = pvpOnly ? DeployReminderScope.PvpOnly : DeployReminderScope.PvePlanning;
                    reason = inferredReason;
                    return true;
                }
            }
            else if (string.Equals(trType, "TTriggerOnFightStarted", StringComparison.OrdinalIgnoreCase))
            {
                // 过滤仅本场生效的临时增益/临时变形（例如全息投影仪）
                if (!IsPermanentActionDuration(action.Duration))
                    continue;

                string? inferredReason = ClassifyPermanentFightStartedReward(actType, action);
                if (inferredReason != null)
                {
                    bool pvpOnly = string.Equals(trigger.CombatType, "PVP", StringComparison.OrdinalIgnoreCase);
                    scope = pvpOnly ? DeployReminderScope.PvpOnly : DeployReminderScope.PvePlanning;
                    reason = inferredReason;
                    return true;
                }
            }
        }

        return false;
    }

    private static string? ClassifyPermanentFightEndedReward(string actType, RuleNode action)
    {
        if (string.Equals(actType, "TActionGameSpawnCards", StringComparison.OrdinalIgnoreCase))
            return "战斗获胜可产出战利品/额外物品";
        if (string.Equals(actType, "TActionCardTransform", StringComparison.OrdinalIgnoreCase))
            return "战斗获胜可触发转化升级";
        if (string.Equals(actType, "TActionCardUpgrade", StringComparison.OrdinalIgnoreCase))
            return "战斗获胜可永久提升品阶";

        string op = action.Operation ?? string.Empty;
        if (string.Equals(actType, "TActionCardModifyAttribute", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(op, "Add", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(op, "Multiply", StringComparison.OrdinalIgnoreCase)))
        {
            string attr = action.ResolveCardAttributeName(string.Empty);
            return attr switch
            {
                "SellPrice" or "Value" => "战后可永久提升物品价值",
                "DamageAmount" => "战后可永久提升伤害",
                "ShieldApplyAmount" => "战后可永久提升护盾",
                "CritChance" => "战后可永久提升暴击率",
                _ => "战后可永久成长属性",
            };
        }

        if (string.Equals(actType, "TActionPlayerModifyAttribute", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(op, "Add", StringComparison.OrdinalIgnoreCase))
        {
            string attr = action.AttributeType ?? string.Empty;
            if (string.Equals(attr, "HealthMax", StringComparison.OrdinalIgnoreCase))
                return "战后可永久提升最大生命值";
            if (string.Equals(attr, "Gold", StringComparison.OrdinalIgnoreCase))
                return "战后可永久获得金币";
            if (string.Equals(attr, "Income", StringComparison.OrdinalIgnoreCase))
                return "战后可永久提升收入";
            if (string.Equals(attr, "Experience", StringComparison.OrdinalIgnoreCase))
                return "战后可获得额外经验值";
            if (string.Equals(attr, "Prestige", StringComparison.OrdinalIgnoreCase))
                return "战后可获得声望";
        }

        return null;
    }

    private static string? ClassifyPermanentFightStartedReward(string actType, RuleNode action)
    {
        string op = action.Operation ?? string.Empty;
        if (!string.Equals(op, "Add", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(actType, "TActionPlayerModifyAttribute", StringComparison.OrdinalIgnoreCase))
        {
            string attr = action.AttributeType ?? string.Empty;
            if (string.Equals(attr, "Gold", StringComparison.OrdinalIgnoreCase))
                return "开战即永久获得金币";
            if (string.Equals(attr, "Income", StringComparison.OrdinalIgnoreCase))
                return "开战即永久提升收入";
            if (string.Equals(attr, "Experience", StringComparison.OrdinalIgnoreCase))
                return "开战即获得经验值";
            if (string.Equals(attr, "HealthMax", StringComparison.OrdinalIgnoreCase))
                return "开战即永久提升最大生命值";
        }

        if (string.Equals(actType, "TActionCardModifyAttribute", StringComparison.OrdinalIgnoreCase))
        {
            string attr = action.ResolveCardAttributeName(string.Empty);
            if (string.Equals(attr, "SellPrice", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "Value", StringComparison.OrdinalIgnoreCase))
            {
                return "开战即永久提升自身价值";
            }
        }

        return null;
    }

    private static bool IsPermanentActionDuration(RuleNode? duration)
    {
        if (duration == null)
            return true;
        string dt = duration.DurationType ?? string.Empty;
        return string.IsNullOrEmpty(dt)
            || string.Equals(dt, "Permanent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(dt, "UntilEndOfRun", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // B 类：每小时动态变值货币（Crypto 及同类 TRangeValue Mod 币）+ 锤子进度（Hammer）
    // =========================================================================

    private static bool TryCollectCurrencyOrHammerTracker(
        RunState run,
        RunState.CardEntry entry,
        string tplId,
        CardTemplate? tpl,
        string nameZh,
        int startSlot,
        StandardPricesSettings? prices,
        out RawCurrencyTracker tracker,
        out StashDigestItemDto? legacyCryptoItem)
    {
        tracker = default;
        legacyCryptoItem = null;

        // B1. 锤子（Hammer f8dd1239-...，购买 10 工具任务进度，完全对齐 LKI M.cs）
        if (string.Equals(tplId, HammerTemplateId, StringComparison.OrdinalIgnoreCase))
        {
            int cur = Math.Clamp((int)Math.Round(ReadQuestProgress(entry, entry.CoreCard, "Quest_2")), 0, HammerQuestTarget);
            bool isMax = cur >= HammerQuestTarget;
            string displayValue = $"{cur} / {HammerQuestTarget}";
            string detail = isMax
                ? $"购买工具任务已完成（{displayValue} MAX），卖出可升级最左物品"
                : $"持有购买工具任务进度 {displayValue}";

            tracker = new RawCurrencyTracker(
                Slot: startSlot,
                Kind: "Hammer",
                InstanceId: entry.InstanceId,
                TemplateId: tplId,
                Name: nameZh,
                Tier: entry.Tier.ToString(),
                CurrentValue: cur,
                MaxValue: HammerQuestTarget,
                IsMax: isMax,
                DisplayValue: displayValue,
                Detail: detail);
            // 锤子的旧 Items 条目交由后续 Quest 分支生成，避免重复
            return true;
        }

        // B2. 加密货币（Crypto）与每小时随机/波动变值货币（彻底排除普通当铺/口香糖机等非变值经济卡！）
        bool isKnownCrypto = string.Equals(tplId, CryptoTemplateId, StringComparison.OrdinalIgnoreCase);
        bool isHourlyDynamicCurrency = isKnownCrypto || IsHourlyFluctuatingCurrencyTemplate(tpl, entry, out _);
        if (!isHourlyDynamicCurrency)
            return false;

        int currentSell = Math.Max(0, run.ResolveAuthoritativeSellPrice(entry, prices));
        int maxVal = ResolveHourlyCurrencyMaxValue(entry, tpl, isKnownCrypto);
        bool isFull = maxVal > 0 && currentSell >= maxVal;

        string dispVal = maxVal > 0 ? $"{currentSell} / {maxVal}" : $"{currentSell}金";
        string detailZh = maxVal > 0
            ? (isFull
                ? $"每小时随机波动 0–{maxVal} 金（当前 {currentSell} 金，已满额！）"
                : $"每小时随机波动 0–{maxVal} 金（当前 {currentSell} 金）")
            : $"每小时动态波动估值，当前 {currentSell} 金";

        tracker = new RawCurrencyTracker(
            Slot: startSlot,
            Kind: isKnownCrypto ? "Crypto" : "DynamicCurrency",
            InstanceId: entry.InstanceId,
            TemplateId: tplId,
            Name: nameZh,
            Tier: entry.Tier.ToString(),
            CurrentValue: currentSell,
            MaxValue: maxVal,
            IsMax: isFull,
            DisplayValue: dispVal,
            Detail: detailZh);

        string legacyBadge = maxVal > 0
            ? (isFull ? $"{currentSell}/{maxVal}金 MAX" : $"{currentSell}/{maxVal}金")
            : $"{currentSell}金";

        legacyCryptoItem = new StashDigestItemDto
        {
            Category = "Crypto",
            InstanceId = entry.InstanceId,
            Name = nameZh,
            Badge = legacyBadge,
            Highlight = isFull || (maxVal == 0 && currentSell >= 6),
            Detail = detailZh,
        };
        return true;
    }

    public static bool IsHourlyFluctuatingCurrencyTemplate(
        CardTemplate? tpl,
        RunState.CardEntry? entry,
        out int rangeMax)
    {
        rangeMax = 0;
        if (tpl?.Abilities == null)
            return false;

        // 优先匹配当前品阶启用的技能，避免低阶卡读到高阶上限
        HashSet<string>? activeAbilityIds = null;
        if (entry != null &&
            tpl.Tiers != null &&
            tpl.Tiers.TryGetValue(entry.Tier.ToString(), out var tierData) &&
            tierData.AbilityIds is { Count: > 0 })
        {
            activeAbilityIds = new HashSet<string>(tierData.AbilityIds, StringComparer.OrdinalIgnoreCase);
        }

        bool matched = false;
        int bestMax = 0;

        foreach (var (abId, ab) in tpl.Abilities)
        {
            if (ab == null || !WorksInStash(ab.ActiveIn))
                continue;
            if (!string.Equals(ab.Trigger?.Type, "TTriggerOnHourStarted", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(ab.Action?.Type, "TActionCardModifyAttribute", StringComparison.OrdinalIgnoreCase))
                continue;

            string attr = ab.Action.ResolveCardAttributeName(string.Empty);
            if (!string.Equals(attr, "SellPrice", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(attr, "Value", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var valNode = ab.Action.GetValueNode(GameDatabaseLoader.JsonOptions);
            if (valNode == null || !string.Equals(valNode.Type, "TRangeValue", StringComparison.OrdinalIgnoreCase))
                continue;

            matched = true;
            bool inTier = activeAbilityIds == null || activeAbilityIds.Contains(abId);
            if (inTier && valNode.MaxValue is > 0)
            {
                bestMax = Math.Max(bestMax, (int)Math.Round(valNode.MaxValue.Value));
            }
        }

        rangeMax = bestMax;
        return matched;
    }

    private static int ResolveHourlyCurrencyMaxValue(
        RunState.CardEntry entry,
        CardTemplate? tpl,
        bool isKnownCrypto)
    {
        int baseMax = ReadEffectiveIntAttribute(entry, tpl, "Custom_0", ECardAttributeType.Custom_0);
        if (baseMax <= 0 && IsHourlyFluctuatingCurrencyTemplate(tpl, entry, out int rangeMax))
            baseMax = rangeMax;

        if (baseMax <= 0 && isKnownCrypto)
        {
            baseMax = entry.Tier switch
            {
                ETier.Bronze => 5,
                ETier.Silver => 10,
                ETier.Gold => 20,
                ETier.Diamond => 40,
                ETier.Legendary => 40,
                _ => 0,
            };
        }

        if (baseMax <= 0)
            return 0;

        int mult = HasDoubleValueEnchantment(entry) ? 2 : 1;
        return (int)Math.Min(int.MaxValue, (long)baseMax * mult);
    }

    private static bool HasDoubleValueEnchantment(RunState.CardEntry entry)
    {
        if (entry.Enchantment is EEnchantmentType.Golden or EEnchantmentType.Shiny)
            return true;
        string? coreEnch = entry.CoreCard?.Enchantment;
        return string.Equals(coreEnch, "Golden", StringComparison.OrdinalIgnoreCase)
            || string.Equals(coreEnch, "Shiny", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 1. 包裹与目标商人（Parcel）
    // =========================================================================

    private static bool TryBuildParcelItem(
        RunState.CardEntry entry,
        string tplId,
        CardTemplate? tpl,
        string nameZh,
        GameDataRepository repo,
        HashSet<string> activeEncounterIds,
        HashSet<string> selectionEncounterIds,
        HashSet<string> selectionEncounterNames,
        out StashDigestItemDto item,
        out bool isDeliverableNow,
        out string deliverableMerchantKey)
    {
        item = default!;
        isDeliverableNow = false;
        deliverableMerchantKey = string.Empty;
        if (tpl == null)
            return false;

        var targetEncounterIds = ExtractTargetEncounterIds(tpl);
        bool hasPackageTag = HasHiddenTag(tpl, "Package");
        bool isPackageName = ContainsIgnoreCase(tpl.InternalName, "Package")
                          || ContainsIgnoreCase(tpl.InternalName, "Parcel")
                          || nameZh.Contains("包裹", StringComparison.Ordinal);

        if (targetEncounterIds.Count == 0 && !hasPackageTag && !isPackageName)
            return false;

        string? matchedActiveId = null;
        string? matchedSelectionId = null;
        string? primaryMerchantName = null;

        for (int i = 0; i < targetEncounterIds.Count; i++)
        {
            string encId = targetEncounterIds[i];
            if (primaryMerchantName == null)
                primaryMerchantName = ResolveEncounterNameZh(encId, repo);

            if (activeEncounterIds.Contains(encId))
            {
                matchedActiveId = encId;
                break;
            }
            if (matchedSelectionId == null && selectionEncounterIds.Contains(encId))
            {
                matchedSelectionId = encId;
            }
        }

        if (string.IsNullOrWhiteSpace(primaryMerchantName))
            primaryMerchantName = InferMerchantNameFromPackageName(tpl.InternalName, nameZh);

        bool matchedSelectionByName = matchedActiveId == null
            && matchedSelectionId == null
            && !string.IsNullOrWhiteSpace(primaryMerchantName)
            && selectionEncounterNames.Contains(primaryMerchantName);

        if (matchedActiveId != null)
        {
            string mName = ResolveEncounterNameZh(matchedActiveId, repo) ?? primaryMerchantName ?? "目标商人";
            isDeliverableNow = true;
            deliverableMerchantKey = matchedActiveId;
            item = new StashDigestItemDto
            {
                Category = "Parcel",
                InstanceId = entry.InstanceId,
                Name = nameZh,
                Badge = "正在目标商人!",
                Highlight = true,
                Detail = $"当前已在「{mName}」处，卖出即可领取包裹奖励",
            };
            return true;
        }

        if (matchedSelectionId != null || matchedSelectionByName)
        {
            string mName = (matchedSelectionId != null ? ResolveEncounterNameZh(matchedSelectionId, repo) : null)
                        ?? primaryMerchantName
                        ?? "目标商人";
            isDeliverableNow = true;
            deliverableMerchantKey = matchedSelectionId ?? mName;
            item = new StashDigestItemDto
            {
                Category = "Parcel",
                InstanceId = entry.InstanceId,
                Name = nameZh,
                Badge = "目标商人已出场!",
                Highlight = true,
                Detail = $"「{mName}」已出现在当前选项中，进入并卖出即可领奖",
            };
            return true;
        }

        string displayMerchant = string.IsNullOrWhiteSpace(primaryMerchantName) ? "指定商人" : primaryMerchantName;
        item = new StashDigestItemDto
        {
            Category = "Parcel",
            InstanceId = entry.InstanceId,
            Name = nameZh,
            Badge = $"目标:{Truncate(displayMerchant, 10)}",
            Highlight = false,
            Detail = $"留待遇见「{displayMerchant}」时卖出换取专属奖励",
        };
        return true;
    }

    private static List<string> ExtractTargetEncounterIds(CardTemplate tpl)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void WalkNode(RuleNode? node, int depth)
        {
            if (node == null || depth > 10)
                return;

            if (string.Equals(node.Type, "TRunConditionalCurrentEncounter", StringComparison.OrdinalIgnoreCase))
            {
                CollectEncounterConditionIds(node, ids, seen, depth + 1);
                return;
            }

            if (node.Prerequisites != null)
            {
                for (int i = 0; i < node.Prerequisites.Count; i++)
                    WalkNode(node.Prerequisites[i], depth + 1);
            }

            foreach (var cond in node.GetConditionList(GameDatabaseLoader.JsonOptions))
                WalkNode(cond, depth + 1);

            if (node.Subject != null)
                WalkNode(node.Subject, depth + 1);
            if (node.Target != null)
                WalkNode(node.Target, depth + 1);
        }

        if (tpl.Abilities != null)
        {
            foreach (var ab in tpl.Abilities.Values)
            {
                if (ab == null) continue;
                if (ab.Prerequisites != null)
                {
                    for (int i = 0; i < ab.Prerequisites.Count; i++)
                        WalkNode(ab.Prerequisites[i], 0);
                }
                WalkNode(ab.Trigger, 0);
                WalkNode(ab.Action, 0);
            }
        }

        return ids;
    }

    private static void CollectEncounterConditionIds(
        RuleNode node,
        List<string> ids,
        HashSet<string> seen,
        int depth)
    {
        if (depth > 12) return;

        if (!string.IsNullOrWhiteSpace(node.EncounterId) && seen.Add(node.EncounterId.Trim()))
            ids.Add(node.EncounterId.Trim());

        if (node.EncounterIds != null)
        {
            for (int i = 0; i < node.EncounterIds.Count; i++)
            {
                string eid = node.EncounterIds[i]?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(eid) && seen.Add(eid))
                    ids.Add(eid);
            }
        }

        if (string.Equals(node.Type, "TCardConditionalId", StringComparison.OrdinalIgnoreCase) &&
            node.IsNot != true)
        {
            if (!string.IsNullOrWhiteSpace(node.Id) && seen.Add(node.Id.Trim()))
                ids.Add(node.Id.Trim());
            if (node.Ids != null)
            {
                for (int i = 0; i < node.Ids.Count; i++)
                {
                    string cid = node.Ids[i]?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(cid) && seen.Add(cid))
                        ids.Add(cid);
                }
            }
        }

        foreach (var cond in node.GetConditionList(GameDatabaseLoader.JsonOptions))
            CollectEncounterConditionIds(cond, ids, seen, depth + 1);
    }

    // =========================================================================
    // 2. 装配线 / 背包邻接拆解转化类卡（AssemblyLine）
    // =========================================================================

    private static bool TryBuildAssemblyLineItem(
        RunState.CardEntry entry,
        string tplId,
        CardTemplate? tpl,
        string nameZh,
        int startSlot,
        RunState.CardEntry?[] stashSlotMap,
        GameDataRepository repo,
        out StashDigestItemDto item,
        out string hintText,
        out bool hintHighlight)
    {
        item = default!;
        hintText = string.Empty;
        hintHighlight = false;
        if (tpl == null)
            return false;

        // 和平铸箱 / 液压机已由专属 LeftEmpty 规则处理，避免重复生成装配线拆解行
        if (IsStashLeftNeighborCard(tplId))
            return false;

        bool isKnownAssembly = string.Equals(tplId, AssemblyLineTemplateId, StringComparison.OrdinalIgnoreCase)
                            || ContainsIgnoreCase(tpl.InternalName, "Assembly Line")
                            || nameZh.Contains("装配线", StringComparison.Ordinal);

        string? positionalDirection = null; // "Left" or "Right"
        bool isDismantleOrTransform = isKnownAssembly;
        bool skipsLegendary = isKnownAssembly;

        if (tpl.Abilities != null)
        {
            foreach (var ab in tpl.Abilities.Values)
            {
                if (ab == null) continue;
                if (!WorksInStash(ab.ActiveIn))
                    continue;

                string? triggerType = ab.Trigger?.Type;
                bool isOutOfCombatPeriodic = string.Equals(triggerType, "TTriggerOnFightEnded", StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(triggerType, "TTriggerOnDayStarted", StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(triggerType, "TTriggerOnHourStarted", StringComparison.OrdinalIgnoreCase);

                if (ab.Action?.Target != null &&
                    string.Equals(ab.Action.Target.Type, "TTargetCardPositional", StringComparison.OrdinalIgnoreCase))
                {
                    string mode = ab.Action.Target.TargetMode ?? string.Empty;
                    if (string.Equals(mode, "LeftCard", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(mode, "LeftCards", StringComparison.OrdinalIgnoreCase))
                    {
                        if (isOutOfCombatPeriodic || isKnownAssembly)
                        {
                            positionalDirection = "Left";
                            if (IsTransformOrDismantleAction(ab.Action.Type))
                                isDismantleOrTransform = true;
                        }
                    }
                    else if (string.Equals(mode, "RightCard", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(mode, "RightCards", StringComparison.OrdinalIgnoreCase))
                    {
                        if (isOutOfCombatPeriodic && IsTransformOrDismantleAction(ab.Action.Type))
                        {
                            positionalDirection ??= "Right";
                            isDismantleOrTransform = true;
                        }
                    }
                }
            }
        }

        if (!isKnownAssembly && (!isDismantleOrTransform || positionalDirection == null))
            return false;

        bool isLeft = !string.Equals(positionalDirection, "Right", StringComparison.Ordinal);
        string dirZh = isLeft ? "左侧" : "右侧";
        int width = ResolveSlotWidth(entry);
        int neighborSlot = isLeft ? startSlot - 1 : startSlot + width;

        RunState.CardEntry? neighbor = neighborSlot >= 0 && neighborSlot < stashSlotMap.Length
            ? stashSlotMap[neighborSlot]
            : null;
        if (ReferenceEquals(neighbor, entry))
            neighbor = null;

        if (neighbor == null)
        {
            hintText = isKnownAssembly ? "装配线正在拆解: 空" : $"{nameZh}正在拆解: 空";
            hintHighlight = false;
            item = new StashDigestItemDto
            {
                Category = "AssemblyLine",
                InstanceId = entry.InstanceId,
                Name = nameZh,
                Badge = $"{dirZh}空位",
                Highlight = false,
                Detail = $"{dirZh}暂无物品，将待转化/拆解的目标卡放至{dirZh}即可生效",
            };
            return true;
        }

        string neighborTplId = RunState.ResolveCoreTemplateId(neighbor);
        var neighborTpl = neighbor.CoreCard?.Template ?? repo.GetCard(neighborTplId);
        string neighborName = ResolveCardNameZh(neighbor, neighborTpl, repo);
        string tierZh = TierToZh(neighbor.Tier);

        if (skipsLegendary && neighbor.Tier == ETier.Legendary)
        {
            hintText = isKnownAssembly
                ? $"装配线正在拆解: {neighborName}(传奇不可拆)"
                : $"{nameZh}正在拆解: {neighborName}(传奇不可拆)";
            hintHighlight = false;
            item = new StashDigestItemDto
            {
                Category = "AssemblyLine",
                InstanceId = entry.InstanceId,
                Name = nameZh,
                Badge = $"{dirZh}传奇不可拆",
                Highlight = false,
                Detail = $"{dirZh}「{neighborName}」为传奇品阶，不会触发拆解",
            };
            return true;
        }

        hintText = isKnownAssembly
            ? $"装配线正在拆解: {neighborName}"
            : $"{nameZh}正在拆解: {neighborName}";
        hintHighlight = true;
        item = new StashDigestItemDto
        {
            Category = "AssemblyLine",
            InstanceId = entry.InstanceId,
            Name = nameZh,
            Badge = $"拆解→{Truncate(neighborName, 10)}",
            Highlight = true,
            Detail = $"将对{dirZh}「{neighborName}」（{tierZh}）执行拆解/转化",
        };
        return true;
    }

    private static bool IsTransformOrDismantleAction(string? actionType)
        => string.Equals(actionType, "TActionCardTransform", StringComparison.OrdinalIgnoreCase)
        || string.Equals(actionType, "TActionCardDestroy", StringComparison.OrdinalIgnoreCase)
        || string.Equals(actionType, "TActionCardUpgrade", StringComparison.OrdinalIgnoreCase);

    // =========================================================================
    // 3. 锤子与持有/充能任务类卡（仅输出至向后兼容 Legacy Items）
    // =========================================================================

    private static bool TryBuildQuestOrHammerLegacyItem(
        RunState.CardEntry entry,
        CardTemplate? tpl,
        string nameZh,
        List<RunState.CardEntry> handEntries,
        GameDataRepository repo,
        out StashDigestItemDto item)
    {
        item = default!;
        var core = entry.CoreCard;

        // 3a. 模板显式定义的 Quests 任务进度（如 Hammer / Safe / Pinata / 社区 Mod 任务卡）
        if (tpl?.Quests is { Count: > 0 })
        {
            QuestEntry? focusEntry = null;
            double focusProg = 0;
            double focusTarget = 1;
            bool allCompleted = true;
            int totalEntries = 0;
            int completedCount = 0;

            for (int g = 0; g < tpl.Quests.Count; g++)
            {
                var group = tpl.Quests[g];
                if (group?.Entries == null) continue;
                for (int e = 0; e < group.Entries.Count; e++)
                {
                    var qe = group.Entries[e];
                    if (qe == null || string.IsNullOrWhiteSpace(qe.AttributeType)) continue;

                    totalEntries++;
                    double target = Math.Max(1.0, qe.Target);
                    double prog = ReadQuestProgress(entry, core, qe.AttributeType);
                    bool done = (core != null && core.IsQuestCompleted(qe.AttributeType)) || prog >= target;
                    if (done)
                    {
                        completedCount++;
                        if (focusEntry == null)
                        {
                            focusEntry = qe;
                            focusProg = Math.Max(prog, target);
                            focusTarget = target;
                        }
                    }
                    else
                    {
                        allCompleted = false;
                        if (focusEntry == null || focusProg >= focusTarget || (prog / target) > (focusProg / focusTarget))
                        {
                            focusEntry = qe;
                            focusProg = prog;
                            focusTarget = target;
                        }
                    }
                }
            }

            if (totalEntries > 0 && focusEntry != null)
            {
                int curInt = Math.Max(0, (int)Math.Round(focusProg));
                int tgtInt = Math.Max(1, (int)Math.Round(focusTarget));
                string goalText = core != null
                    ? TooltipFormatter.FormatQuestGoalText(core, focusEntry, repo.Localization)
                    : string.Empty;

                if (allCompleted)
                {
                    item = new StashDigestItemDto
                    {
                        Category = "Quest",
                        InstanceId = entry.InstanceId,
                        Name = nameZh,
                        Badge = "已就绪",
                        Highlight = true,
                        Detail = string.IsNullOrWhiteSpace(goalText)
                            ? $"任务已全部完成（{curInt}/{tgtInt}），可上场或兑现"
                            : $"任务已完成：{Truncate(goalText, 36)}（{curInt}/{tgtInt}）",
                    };
                    return true;
                }

                bool nearReady = (tgtInt > 1 && curInt >= tgtInt - 1) || completedCount > 0;
                string badge = completedCount > 0 && totalEntries > 1
                    ? $"阶段 {completedCount}/{totalEntries} · {curInt}/{tgtInt}"
                    : $"进度 {curInt}/{tgtInt}";
                string detail = string.IsNullOrWhiteSpace(goalText)
                    ? $"持有任务进度 {curInt}/{tgtInt}"
                    : $"{Truncate(goalText, 36)}（{curInt}/{tgtInt}）";

                item = new StashDigestItemDto
                {
                    Category = "Quest",
                    InstanceId = entry.InstanceId,
                    Name = nameZh,
                    Badge = badge,
                    Highlight = nearReady,
                    Detail = detail,
                };
                return true;
            }
        }

        // 3b. 持有属性含 Quest_1..12 但模板未声明结构化 Quests（兜底 Mod 卡）
        foreach (var kv in entry.Attributes)
        {
            string attrName = kv.Key.ToString();
            if (attrName.StartsWith("Quest_", StringComparison.OrdinalIgnoreCase) &&
                !attrName.Equals("QuestCompletedCount", StringComparison.OrdinalIgnoreCase))
            {
                int cur = Math.Max(0, kv.Value);
                item = new StashDigestItemDto
                {
                    Category = "Quest",
                    InstanceId = entry.InstanceId,
                    Name = nameZh,
                    Badge = $"进度 {cur}",
                    Highlight = false,
                    Detail = $"持有任务当前累计计数：{cur}",
                };
                return true;
            }
        }

        // 3c. 升级锤（Upgrade Hammer）与卖出强化/变形手牌目标的工具卡
        if (tpl != null && IsSellUpgradeOrTransformTool(tpl, nameZh, out bool isUpgradeHammer))
        {
            if (isUpgradeHammer)
            {
                var target = FindLeftmostUpgradeHammerTarget(entry.Tier, handEntries);
                if (target != null)
                {
                    string targetTplId = RunState.ResolveCoreTemplateId(target);
                    string targetName = ResolveCardNameZh(target, target.CoreCard?.Template ?? repo.GetCard(targetTplId), repo);
                    ETier nextTier = GetNextTier(target.Tier);
                    item = new StashDigestItemDto
                    {
                        Category = "Quest",
                        InstanceId = entry.InstanceId,
                        Name = nameZh,
                        Badge = "已就绪",
                        Highlight = true,
                        Detail = $"卖出将升级手牌最左「{targetName}」（{TierToZh(target.Tier)}→{TierToZh(nextTier)}）",
                    };
                }
                else
                {
                    item = new StashDigestItemDto
                    {
                        Category = "Quest",
                        InstanceId = entry.InstanceId,
                        Name = nameZh,
                        Badge = "待命",
                        Highlight = false,
                        Detail = $"手牌暂无可升级的低阶物品（当前锤子：{TierToZh(entry.Tier)}）",
                    };
                }
                return true;
            }

            if (handEntries.Count > 0)
            {
                var leftmost = handEntries[0];
                string targetTplId = RunState.ResolveCoreTemplateId(leftmost);
                string targetName = ResolveCardNameZh(leftmost, leftmost.CoreCard?.Template ?? repo.GetCard(targetTplId), repo);
                item = new StashDigestItemDto
                {
                    Category = "Quest",
                    InstanceId = entry.InstanceId,
                    Name = nameZh,
                    Badge = "卖出就绪",
                    Highlight = false,
                    Detail = $"卖出将作用于手牌最左「{targetName}」",
                };
                return true;
            }
        }

        return false;
    }

    private static bool IsSellUpgradeOrTransformTool(CardTemplate tpl, string nameZh, out bool isUpgradeHammer)
    {
        isUpgradeHammer = ContainsIgnoreCase(tpl.InternalName, "Upgrade Hammer")
                       || nameZh.Contains("升级锤", StringComparison.Ordinal);
        if (isUpgradeHammer)
            return true;

        if (tpl.Abilities == null)
            return false;

        foreach (var ab in tpl.Abilities.Values)
        {
            if (ab == null || !WorksInStash(ab.ActiveIn))
                continue;
            if (!string.Equals(ab.Trigger?.Type, "TTriggerOnCardSold", StringComparison.OrdinalIgnoreCase))
                continue;

            string? actType = ab.Action?.Type;
            if (string.Equals(actType, "TActionCardUpgrade", StringComparison.OrdinalIgnoreCase))
            {
                isUpgradeHammer = true;
                return true;
            }
            if (string.Equals(actType, "TActionCardTransform", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(actType, "TActionCardEnchant", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static RunState.CardEntry? FindLeftmostUpgradeHammerTarget(ETier hammerTier, List<RunState.CardEntry> handEntries)
    {
        var coreHammerTier = ShopEngine.ToCoreTier(hammerTier);
        for (int i = 0; i < handEntries.Count; i++)
        {
            var cand = handEntries[i];
            var coreCandTier = ShopEngine.ToCoreTier(cand.Tier);
            if (coreCandTier < CardTier.Legendary && coreCandTier <= coreHammerTier)
                return cand;
        }
        return null;
    }

    private static ETier GetNextTier(ETier tier) => tier switch
    {
        ETier.Bronze => ETier.Silver,
        ETier.Silver => ETier.Gold,
        ETier.Gold => ETier.Diamond,
        ETier.Diamond => ETier.Legendary,
        _ => ETier.Legendary,
    };

    private static double ReadQuestProgress(RunState.CardEntry entry, CardInstance? core, string questAttr)
    {
        double prog = core != null ? core.GetQuestProgress(questAttr) : 0;
        if (Enum.TryParse<ECardAttributeType>(questAttr, true, out var attrEnum) &&
            entry.Attributes.TryGetValue(attrEnum, out int wireVal))
        {
            prog = Math.Max(prog, wireVal);
        }
        return prog;
    }

    private static int ReadEffectiveIntAttribute(
        RunState.CardEntry entry,
        CardTemplate? tpl,
        string attrName,
        ECardAttributeType wireAttr)
    {
        double best = 0;
        if (entry.CoreCard != null)
        {
            double cv = entry.CoreCard.GetAttribute(attrName);
            if (double.IsFinite(cv) && cv > best)
                best = cv;
        }
        if (entry.Attributes.TryGetValue(wireAttr, out int wireVal) && wireVal > best)
            best = wireVal;

        if (best <= 0 &&
            tpl?.Tiers != null &&
            tpl.Tiers.TryGetValue(entry.Tier.ToString(), out var td) &&
            td.Attributes.TryGetValue(attrName, out double tierVal) &&
            double.IsFinite(tierVal))
        {
            best = tierVal;
        }

        return (int)Math.Round(best);
    }

    // =========================================================================
    // 辅助函数
    // =========================================================================

    private static RunState.CardEntry?[] BuildSlotMap(List<RunState.CardEntry> entries)
    {
        var map = new RunState.CardEntry?[BoardGrid.Capacity];
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            int start = ResolveStartSlot(e);
            if (start < 0 || start >= BoardGrid.Capacity) continue;
            int w = ResolveSlotWidth(e);
            for (int s = start; s < start + w && s < BoardGrid.Capacity; s++)
                map[s] = e;
        }
        return map;
    }

    private static int CompareEntryBySlot(RunState.CardEntry a, RunState.CardEntry b)
    {
        int sa = ResolveStartSlot(a);
        int sb = ResolveStartSlot(b);
        int cmp = sa.CompareTo(sb);
        return cmp != 0 ? cmp : string.CompareOrdinal(a.InstanceId, b.InstanceId);
    }

    private static int ResolveStartSlot(RunState.CardEntry entry)
    {
        if (entry.CoreCard is { StartSlot: >= 0 and < BoardGrid.Capacity })
            return entry.CoreCard.StartSlot;
        if (entry.Socket.HasValue)
            return Math.Clamp((int)entry.Socket.Value, 0, BoardGrid.Capacity - 1);
        return 0;
    }

    private static int ResolveSlotWidth(RunState.CardEntry entry)
    {
        if (entry.CoreCard != null)
            return Math.Clamp(entry.CoreCard.SlotWidth, 1, 3);
        return entry.Size switch
        {
            ECardSize.Large => 3,
            ECardSize.Medium => 2,
            _ => 1,
        };
    }

    private static bool WorksInStash(string? activeIn)
        => string.Equals(activeIn, "HandAndStash", StringComparison.OrdinalIgnoreCase)
        || string.Equals(activeIn, "StashOnly", StringComparison.OrdinalIgnoreCase)
        || string.Equals(activeIn, "Anywhere", StringComparison.OrdinalIgnoreCase);

    private static bool HasHiddenTag(CardTemplate tpl, string tag)
    {
        if (tpl.HiddenTags == null) return false;
        for (int i = 0; i < tpl.HiddenTags.Count; i++)
        {
            if (string.Equals(tpl.HiddenTags[i], tag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void AddNormalizedId(HashSet<string> set, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        string trimmed = raw.Trim();
        set.Add(trimmed);
        if (Guid.TryParse(trimmed, out var g))
            set.Add(g.ToString("D"));
    }

    private static string ResolveCardNameZh(RunState.CardEntry entry, CardTemplate? tpl, GameDataRepository repo)
    {
        if (tpl != null)
            return ResolveCardNameZh(tpl, repo);
        return !string.IsNullOrWhiteSpace(entry.CustomCardId)
            ? entry.CustomCardId!
            : entry.TemplateId.ToString("D");
    }

    private static string ResolveCardNameZh(CardTemplate tpl, GameDataRepository repo)
        => GhostBoardValidator.ResolveCardNameZh(tpl, repo);

    private static string? ResolveEncounterNameZh(string encounterId, GameDataRepository repo)
    {
        if (string.IsNullOrWhiteSpace(encounterId)) return null;
        var encTpl = repo.GetCard(encounterId);
        if (encTpl == null) return null;
        return ResolveCardNameZh(encTpl, repo);
    }

    private static string? InferMerchantNameFromPackageName(string? internalName, string nameZh)
    {
        if (!string.IsNullOrWhiteSpace(nameZh))
        {
            int idxZh = nameZh.IndexOf("的包裹", StringComparison.Ordinal);
            if (idxZh > 0)
                return nameZh[..idxZh].Trim();
        }
        if (!string.IsNullOrWhiteSpace(internalName))
        {
            int idxEn = internalName.IndexOf("'s Package", StringComparison.OrdinalIgnoreCase);
            if (idxEn > 0)
                return internalName[..idxEn].Trim();
            idxEn = internalName.IndexOf("' Package", StringComparison.OrdinalIgnoreCase);
            if (idxEn > 0)
                return internalName[..idxEn].Trim();
        }
        return null;
    }

    private static string FormatCircledOrdinal(int index)
        => index > 0 && index < CircledOrdinals.Length ? CircledOrdinals[index] : $"#{index}";

    private static bool ContainsIgnoreCase(string? text, string needle)
        => !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text ?? string.Empty;
        return text[..Math.Max(1, maxChars - 1)] + "…";
    }

    private static string TierToZh(ETier tier) => tier switch
    {
        ETier.Silver => "白银",
        ETier.Gold => "黄金",
        ETier.Diamond => "钻石",
        ETier.Legendary => "传奇",
        _ => "青铜",
    };
}
