using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Game;
using BazaarServer.Planner;

namespace BazaarServer.Advisor;

/// <summary>
/// 背包关闭态实时摘要（与全栈冻结契约 #6 对齐）。
/// </summary>
public sealed class StashDigestDto
{
    public int StashCount { get; init; }
    public List<StashDigestItemDto> Items { get; init; } = new();
}

/// <summary>
/// 单条背包智能提示项（覆盖装配线拆解、加密货币估值、锤子/持有任务、包裹目标商人及兜底经济触发物）。
/// </summary>
public sealed class StashDigestItemDto
{
    /// <summary>分类标识：Parcel / AssemblyLine / Quest / Crypto / Utility。</summary>
    public string Category { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Badge { get; init; } = string.Empty;
    public bool Highlight { get; init; }
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// 服务端权威背包摘要构造器：
/// 直接基于 <see cref="RunState"/>（Stash / Hand / SelectionSet / CurrentEncounterId）与 <see cref="GameDataRepository"/>
/// （含全部原版卡与社区 Mod 卡及中文本地化名称）进行数据驱动扫描，零写死卡表、低噪音、毫秒级只读执行。
/// </summary>
public static class StashDigestBuilder
{
    private readonly record struct RankedDigestItem(int Priority, int Slot, StashDigestItemDto Item);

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

        if (stashEntries.Count == 0)
            return new StashDigestDto { StashCount = 0 };

        stashEntries.Sort(CompareEntryBySlot);
        handEntries.Sort(CompareEntryBySlot);

        // 映射背包 0..9 物理占位，精准定位任意卡牌的直接左侧/右侧邻卡（完整兼容大/中/小/Tiny 宽度）
        var stashSlotMap = BuildSlotMap(stashEntries);

        // 收集当前已进入遭遇（CurrentEncounterId / ParentEncounterTemplateId）与当前货架选项（SelectionSet）中的遭遇模板 ID
        var activeEncounterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalizedId(activeEncounterIds, run.CurrentEncounterId);
        AddNormalizedId(activeEncounterIds, run.ParentEncounterTemplateId);

        var selectionEncounterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectionEncounterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

                var selTpl = repo.GetCard(selTplId);
                if (selTpl != null)
                {
                    if (!string.IsNullOrWhiteSpace(selTpl.InternalName))
                        selectionEncounterNames.Add(selTpl.InternalName.Trim());
                    string zh = ResolveCardNameZh(selTpl, repo);
                    if (!string.IsNullOrWhiteSpace(zh))
                        selectionEncounterNames.Add(zh);
                }
            }
        }

        var ranked = new List<RankedDigestItem>(stashEntries.Count);
        var prices = repo.GameMode?.StandardPrices;

        for (int i = 0; i < stashEntries.Count; i++)
        {
            var entry = stashEntries[i];
            string tplId = RunState.ResolveCoreTemplateId(entry);
            var tpl = entry.CoreCard?.Template ?? repo.GetCard(tplId);
            string nameZh = ResolveCardNameZh(entry, tpl, repo);
            int startSlot = ResolveStartSlot(entry);

            // 1. 包裹 / 特定目标商人交互卡（Parcel）
            if (TryBuildParcelItem(
                entry,
                tpl,
                nameZh,
                repo,
                activeEncounterIds,
                selectionEncounterIds,
                selectionEncounterNames,
                out var parcelItem))
            {
                ranked.Add(new RankedDigestItem(1, startSlot, parcelItem));
                continue;
            }

            // 2. 装配线 / 背包邻接拆解转化类卡（AssemblyLine）
            if (TryBuildAssemblyLineItem(
                entry,
                tpl,
                nameZh,
                startSlot,
                stashSlotMap,
                repo,
                out var assemblyItem))
            {
                ranked.Add(new RankedDigestItem(2, startSlot, assemblyItem));
                continue;
            }

            // 3. 锤子 / 持有充能任务类卡（Quest）
            if (TryBuildQuestOrHammerItem(
                entry,
                tpl,
                nameZh,
                handEntries,
                repo,
                out var questItem))
            {
                ranked.Add(new RankedDigestItem(3, startSlot, questItem));
                continue;
            }

            // 4. 加密货币 / 成长价值经济卡（Crypto）
            if (TryBuildCryptoOrGrowthEconomyItem(
                run,
                entry,
                tpl,
                nameZh,
                prices,
                out var cryptoItem))
            {
                ranked.Add(new RankedDigestItem(4, startSlot, cryptoItem));
                continue;
            }

            // 5. 兜底：背包内可立即收益的特殊经济/计数/战利品触发物（克制输出，不刷普通备战卡噪音）
            if (TryBuildUtilityItem(
                entry,
                tpl,
                nameZh,
                repo,
                out var utilityItem))
            {
                ranked.Add(new RankedDigestItem(5, startSlot, utilityItem));
            }
        }

        ranked.Sort(static (a, b) =>
        {
            int hlCmp = b.Item.Highlight.CompareTo(a.Item.Highlight);
            if (hlCmp != 0) return hlCmp;
            int priCmp = a.Priority.CompareTo(b.Priority);
            if (priCmp != 0) return priCmp;
            int slotCmp = a.Slot.CompareTo(b.Slot);
            if (slotCmp != 0) return slotCmp;
            return string.CompareOrdinal(a.Item.InstanceId, b.Item.InstanceId);
        });

        var items = new List<StashDigestItemDto>(ranked.Count);
        for (int i = 0; i < ranked.Count; i++)
            items.Add(ranked[i].Item);

        return new StashDigestDto
        {
            StashCount = stashEntries.Count,
            Items = items,
        };
    }

    // =========================================================================
    // 1. 包裹与目标商人（Parcel）
    // =========================================================================

    private static bool TryBuildParcelItem(
        RunState.CardEntry entry,
        CardTemplate? tpl,
        string nameZh,
        GameDataRepository repo,
        HashSet<string> activeEncounterIds,
        HashSet<string> selectionEncounterIds,
        HashSet<string> selectionEncounterNames,
        out StashDigestItemDto item)
    {
        item = default!;
        if (tpl == null)
            return false;

        var targetEncounterIds = ExtractTargetEncounterIds(tpl);
        bool isPackageName = ContainsIgnoreCase(tpl.InternalName, "Package")
                          || ContainsIgnoreCase(tpl.InternalName, "Parcel")
                          || nameZh.Contains("包裹", StringComparison.Ordinal);

        if (targetEncounterIds.Count == 0 && !isPackageName)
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

        // 若模板中未提取到具体 GUID，则按 "X's Package" / "X的包裹" 名称兜底匹配目标商人
        if (string.IsNullOrWhiteSpace(primaryMerchantName))
            primaryMerchantName = InferMerchantNameFromPackageName(tpl.InternalName, nameZh);

        bool matchedSelectionByName = matchedActiveId == null
            && matchedSelectionId == null
            && !string.IsNullOrWhiteSpace(primaryMerchantName)
            && selectionEncounterNames.Contains(primaryMerchantName);

        if (matchedActiveId != null)
        {
            string mName = ResolveEncounterNameZh(matchedActiveId, repo) ?? primaryMerchantName ?? "目标商人";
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
        CardTemplate? tpl,
        string nameZh,
        int startSlot,
        RunState.CardEntry?[] stashSlotMap,
        GameDataRepository repo,
        out StashDigestItemDto item)
    {
        item = default!;
        if (tpl == null)
            return false;

        bool isKnownAssembly = ContainsIgnoreCase(tpl.InternalName, "Assembly Line")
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
    // 3. 锤子与持有/充能任务类卡（Quest）
    // =========================================================================

    private static bool TryBuildQuestOrHammerItem(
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
                        // 优先聚焦尚未完成但最接近完成的任务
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

        // 3c. 升级锤（Upgrade Hammer）与卖出强化/变形手牌目标的工具卡（如 Catalyst / 升级锤类）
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
        // Upgrade Hammer（青铜/白银/黄金/钻石）升级手牌最左「品阶不高于锤子且低于传奇」的物品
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

    // =========================================================================
    // 4. 加密货币与成长经济估值（Crypto）
    // =========================================================================

    private static bool TryBuildCryptoOrGrowthEconomyItem(
        RunState run,
        RunState.CardEntry entry,
        CardTemplate? tpl,
        string nameZh,
        StandardPricesSettings? prices,
        out StashDigestItemDto item)
    {
        item = default!;

        bool isCrypto = (tpl != null && (string.Equals(tpl.InternalName, "Crypto", StringComparison.OrdinalIgnoreCase)
                                      || ContainsIgnoreCase(tpl.InternalName, "Crypto")))
                     || nameZh.Contains("加密", StringComparison.Ordinal);

        bool hasStashValueGrowth = isCrypto || HasStashEconomyGrowthAbility(tpl);

        int currentSell = run.ResolveAuthoritativeSellPrice(entry, prices);
        int baseSell = ResolveBaseSellPrice(entry, tpl, prices);
        int gain = currentSell - baseSell;

        // 加密货币始终展示实时估值；其他成长经济卡在具备背包成长能力或估值显著高于基础价（+4金以上）时展示
        if (!isCrypto && !hasStashValueGrowth && gain < 4)
            return false;

        if (!isCrypto && currentSell <= 0)
            return false;

        string badge = gain > 0
            ? $"{currentSell}金 (+{gain})"
            : (gain < 0 ? $"{currentSell}金 ({gain})" : $"{currentSell}金");

        bool highlight = isCrypto
            ? currentSell >= Math.Max(6, baseSell + 4)
            : gain >= 6;

        string detail = gain > 0
            ? $"当前权威估值 {currentSell} 金（较基础 {baseSell} 金上涨 +{gain}）"
            : (isCrypto
                ? $"当前权威估值 {currentSell} 金（每小时波动，基础 {baseSell} 金）"
                : $"当前权威估值 {currentSell} 金（基础 {baseSell} 金）");

        item = new StashDigestItemDto
        {
            Category = "Crypto",
            InstanceId = entry.InstanceId,
            Name = nameZh,
            Badge = badge,
            Highlight = highlight,
            Detail = detail,
        };
        return true;
    }

    private static bool HasStashEconomyGrowthAbility(CardTemplate? tpl)
    {
        if (tpl?.Abilities == null)
            return false;

        foreach (var ab in tpl.Abilities.Values)
        {
            if (ab == null || !WorksInStash(ab.ActiveIn))
                continue;

            string? tr = ab.Trigger?.Type;
            bool periodic = string.Equals(tr, "TTriggerOnHourStarted", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(tr, "TTriggerOnDayStarted", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(tr, "TTriggerOnFightEnded", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(tr, "TTriggerOnCardSold", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(tr, "TTriggerOnCardPurchased", StringComparison.OrdinalIgnoreCase);
            if (!periodic)
                continue;

            if (string.Equals(ab.Action?.Type, "TActionCardModifyAttribute", StringComparison.OrdinalIgnoreCase))
            {
                string attr = ab.Action.ResolveCardAttributeName(string.Empty);
                if (string.Equals(attr, "SellPrice", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(attr, "Value", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int ResolveBaseSellPrice(RunState.CardEntry entry, CardTemplate? tpl, StandardPricesSettings? prices)
    {
        if (entry.CoreCard != null &&
            entry.CoreCard.BaseAttributes.TryGetValue("SellPrice", out double coreBase) &&
            coreBase > 0)
        {
            return (int)Math.Round(coreBase);
        }

        if (tpl?.Tiers != null &&
            tpl.Tiers.TryGetValue(entry.Tier.ToString(), out var td) &&
            td.Attributes.TryGetValue("SellPrice", out double tierSell) &&
            tierSell > 0)
        {
            return (int)Math.Round(tierSell);
        }

        return ShopEngine.PriceFor(entry.Size, entry.Tier, prices).Sell;
    }

    // =========================================================================
    // 5. 兜底：背包内可立即收益的特殊经济/计数/战利品卡（Utility）
    // =========================================================================

    private static bool TryBuildUtilityItem(
        RunState.CardEntry entry,
        CardTemplate? tpl,
        string nameZh,
        GameDataRepository repo,
        out StashDigestItemDto item)
    {
        item = default!;
        if (tpl == null)
            return false;

        bool isLootTag = entry.Tags.Contains(ECardTag.Loot)
                      || (tpl.Tags != null && tpl.Tags.Any(t => string.Equals(t, "Loot", StringComparison.OrdinalIgnoreCase)));

        bool hasSellReward = false;
        bool hasStashPeriodicTrigger = false;

        if (tpl.Abilities != null)
        {
            foreach (var ab in tpl.Abilities.Values)
            {
                if (ab == null || !WorksInStash(ab.ActiveIn))
                    continue;
                string? tr = ab.Trigger?.Type;
                if (string.Equals(tr, "TTriggerOnCardSold", StringComparison.OrdinalIgnoreCase))
                {
                    hasSellReward = true;
                }
                else if (string.Equals(tr, "TTriggerOnDayStarted", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(tr, "TTriggerOnHourStarted", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(tr, "TTriggerOnFightEnded", StringComparison.OrdinalIgnoreCase))
                {
                    string? act = ab.Action?.Type;
                    if (string.Equals(act, "TActionGameSpawnCards", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(act, "TActionPlayerModifyAttribute", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(act, "TActionCardUpgrade", StringComparison.OrdinalIgnoreCase))
                    {
                        hasStashPeriodicTrigger = true;
                    }
                }
            }
        }

        int counter = entry.Attributes.GetValueOrDefault(ECardAttributeType.Counter, 0);
        if (!isLootTag && !hasStashPeriodicTrigger && !(hasSellReward && counter > 0))
            return false;

        if (isLootTag && !hasSellReward)
            return false;

        string firstTip = ExtractCompactFirstTooltip(entry, repo);
        string badge = counter > 0
            ? $"计数 {counter}"
            : (isLootTag && hasSellReward ? "卖出增益" : "背包生效");

        item = new StashDigestItemDto
        {
            Category = "Utility",
            InstanceId = entry.InstanceId,
            Name = nameZh,
            Badge = badge,
            Highlight = false,
            Detail = string.IsNullOrWhiteSpace(firstTip)
                ? (hasSellReward ? "卖出可触发即时收益" : "位于背包中持续触发增益")
                : firstTip,
        };
        return true;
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

    private static string ExtractCompactFirstTooltip(RunState.CardEntry entry, GameDataRepository repo)
    {
        if (entry.CoreCard == null) return string.Empty;
        try
        {
            var lines = TooltipFormatter.FormatTooltips(entry.CoreCard, null, repo.Localization);
            if (lines.Count == 0) return string.Empty;
            string line = lines[0].Replace("[被动] ", "", StringComparison.Ordinal)
                                  .Replace("[主动] ", "", StringComparison.Ordinal)
                                  .Trim();
            return Truncate(line, 48);
        }
        catch
        {
            return string.Empty;
        }
    }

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
