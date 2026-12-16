using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;

namespace BazaarServer.Game;

/// <summary>
/// Layer 2 服务端协议出口事务对账中枢（唯一权威协议守门员）：
/// 包裹 <see cref="RunEngine.StartRun"/> 与 <see cref="RunEngine.Handle"/> 的统一出口屏障。
/// 针对原版客户端 <c>GameSimHandler.HandleMessage</c> 与 <c>RerollButton</c> 的隐式协议契约，
/// 自动比对帧前/帧后权威 <see cref="RunState"/> 快照并补齐或折叠必需事件，从源头杜绝任何新增模式/子步骤因散装状态直改引发客户端失步。
/// </summary>
public static class WireProtocolReconciler
{
    /// <summary>指令执行前的协议可观测关键字段快照。</summary>
    public readonly record struct WireFrameSnapshot(
        ERunState State,
        string? CurrentBoardId,
        (uint? RerollCost, uint? RerollsRemaining) WireReroll,
        ushort UnlockedSlots,
        HashSet<string>? PreUnownedCardIds,
        string MultiEnchantFingerprint = "",
        long VisualBindingsRevisionBefore = 0)
    {
        public static WireFrameSnapshot Capture(RunState run)
        {
            HashSet<string>? unowned = null;
            foreach (var kv in run.Cards)
            {
                if (kv.Value.Owner == null)
                {
                    unowned ??= new HashSet<string>(StringComparer.Ordinal);
                    unowned.Add(kv.Key);
                }
            }
            return new WireFrameSnapshot(
                State: run.State,
                CurrentBoardId: run.CurrentBoardId,
                WireReroll: run.ResolveWireRerollFields(),
                UnlockedSlots: run.UnlockedSlots,
                PreUnownedCardIds: unowned,
                MultiEnchantFingerprint: CaptureMultiEnchantFingerprint(run),
                VisualBindingsRevisionBefore: run.VisualBindingsRevision);
        }
    }

    /// <summary>
    /// W8b：捕获玩家持有物品（Board + Stash）的确定性多附魔指纹（<c>InstanceId=Primary|Extra1|Extra2;...</c>）。
    /// </summary>
    public static string CaptureMultiEnchantFingerprint(RunState? run)
    {
        if (run == null || run.Cards.Count == 0)
            return string.Empty;

        List<(string Id, string EnchKey)>? entries = null;
        foreach (var kv in run.Cards)
        {
            var entry = kv.Value;
            if (entry.Owner != ECombatantId.Player || entry.Type != ECardType.Item)
                continue;
            string fullKey = EnchantmentConvergenceHub.BuildFullEnchantmentContentKey(entry);
            if (string.IsNullOrEmpty(fullKey))
                continue;
            entries ??= new List<(string, string)>(8);
            entries.Add((entry.InstanceId, fullKey));
        }
        if (entries == null || entries.Count == 0)
            return string.Empty;

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        var sb = new System.Text.StringBuilder(entries.Count * 24);
        for (int i = 0; i < entries.Count; i++)
        {
            sb.Append(entries[i].Id).Append('=').Append(entries[i].EnchKey).Append(';');
        }
        return sb.ToString();
    }

    /// <summary>
    /// W8b 出口兜底屏障：若本次指令后玩家持有物品的多附魔指纹发生任意变更且 <c>run.VisualBindingsRevision</c> 尚未递增，
    /// 生产环境自动兜底 <c>run.VisualBindingsRevision++</c>、递增 <c>run.WireW8bFallbackCount</c> 并大声输出 <c>[WARN]</c> 告警，
    /// 绝不静默掩盖源头漏增；测试契约应断言正常走 <see cref="EnchantmentConvergenceHub"/> 后 <c>WireW8bFallbackCount == 0</c>。
    /// </summary>
    public static bool EnsureMultiEnchantRevisionBumped(
        RunState? run,
        string? beforeFingerprint,
        long revisionBefore,
        string? commandName = null)
    {
        if (run == null)
            return false;
        if (run.VisualBindingsRevision != revisionBefore)
            return false;

        string before = beforeFingerprint ?? string.Empty;
        string after = CaptureMultiEnchantFingerprint(run);
        if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
            return false;

        bool involvesMultiEnchant = run.GetMaxEnchantmentSlots() > 1
            || before.Contains('|')
            || after.Contains('|');
        if (!involvesMultiEnchant)
            return false;

        run.VisualBindingsRevision++;
        run.WireW8bFallbackCount++;
        Console.WriteLine(
            $"[WireProtocolReconciler][WARN] WIRE_W8B_MULTI_ENCHANT_REV_BUMP run={run.RunId} cmd={commandName ?? "?"} " +
            $"rev={revisionBefore}->{run.VisualBindingsRevision} count={run.WireW8bFallbackCount} before=[{before}] after=[{after}]");
        return true;
    }

    /// <summary>
    /// 统一对账 <see cref="RunEngine.StartRun"/> 开局出口不变量（覆盖开局特殊活动/海克斯/礼物 0 金币刷新、空货架防锁死与非遭遇态净空）。
    /// </summary>
    public static void ReconcileStartRunExit(
        RunState run,
        RunEngine.Outcome outcome,
        bool runEnded,
        Func<bool> hasRemainingLootCandidates,
        Action<List<IGameSimEvent>, HashSet<string>>? reconcileShelfAuras = null)
    {
        if (outcome.Error != null) return;

        // W1: 同包折叠重复 BoardOverridden
        CoalesceBoardOverriddenEvents(outcome.Events, boardIdBeforeCommand: null);

        if (runEnded) return;

        // W2: 空货架防死锁硬不变量
        EnsureEmptyShelfNeverDeadlocks(run, runEnded, hasRemainingLootCandidates);

        // W3: 开局即处于带有效刷新能力的状态（如海克斯/开局技能/礼物三选一）时，确保下发 GameSimEventRunRerollCostChanged
        var wireAfter = run.ResolveWireRerollFields();
        if (wireAfter.RerollCost.HasValue && !OutcomeHasEvent<GameSimEventRunRerollCostChanged>(outcome))
        {
            outcome.Events.Add(new GameSimEventRunRerollCostChanged(wireAfter.RerollCost.Value));
        }

        // W5a/b/c: 非遭遇态上半区净空 + 货架/玩家物品归属槽位纯净不变量
        EnforceNonEncounterUpperAreaPurity(run, outcome);
        EnforceSelectionAndOwnedPlacementPurity(run, outcome, wireFixups: null);

        // W7: 货架候选卡局外光环与自身派生面板属性（B030）出口幂等同步屏障
        if (reconcileShelfAuras != null && run.SelectionSet.Count > 0)
        {
            reconcileShelfAuras(outcome.SecondaryGameSimEvents ?? outcome.Events, outcome.DirtyCardIds);
        }

        // Layer 2 黑匣子 v2：自动录制开局头信息
        BazaarServer.Diagnostics.FlightRecorderService.Current?.RecordRunHeader(run);
    }

    /// <summary>
    /// 统一对账 <see cref="RunEngine.Handle"/> 指令出口的八大协议不变量（W1 ~ W8）与黑匣子 CommandTape 录制。
    /// </summary>
    public static void ReconcileCommandExit(
        RunState run,
        RunEngine.Outcome outcome,
        in WireFrameSnapshot before,
        bool runEnded,
        bool synthesizedEncounterCardThisCommand,
        bool needsTailStateSyncThisCommand,
        Func<bool> hasRemainingLootCandidates,
        Action<List<IGameSimEvent>, HashSet<string>>? reconcileShelfAuras = null,
        string? commandName = null)
    {
        if (outcome.Error != null) return;
        List<string>? wireFixups = null;
        var tailEvs = outcome.CombatDespawnSim?.Events ?? outcome.SecondaryGameSimEvents ?? outcome.Events;
        bool isTerminalOrCombat = runEnded
            || run.State is ERunState.Combat or ERunState.PVPCombat
                or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown;

        // ── W1：BoardOverridden 同包折叠 + 漏发自动补齐 ──
        CoalesceBoardOverriddenEvents(outcome.Events, before.CurrentBoardId);
        if (outcome.SecondaryGameSimEvents != null && !ReferenceEquals(outcome.SecondaryGameSimEvents, outcome.Events))
        {
            CoalesceBoardOverriddenEvents(outcome.SecondaryGameSimEvents, before.CurrentBoardId);
        }
        if (!isTerminalOrCombat
            && !outcome.ForceStateSync
            && !string.Equals(run.CurrentBoardId ?? string.Empty, before.CurrentBoardId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            && !OutcomeHasEvent<GameSimEventBoardOverridden>(outcome))
        {
            tailEvs.Add(new GameSimEventBoardOverridden(run.CurrentBoardId, null));
            (wireFixups ??= new List<string>()).Add("WIRE_W1_BOARD_OVERRIDDEN_FILL");
        }

        // ── W2：空货架状态机硬不变量（Encounter/Loot 空货架绝不锁死 CanExit=false） ──
        bool canExitBeforeW2 = run.SelectionRules.CanExit;
        EnsureEmptyShelfNeverDeadlocks(run, runEnded, hasRemainingLootCandidates);
        if (!canExitBeforeW2 && run.SelectionRules.CanExit)
        {
            (wireFixups ??= new List<string>()).Add("WIRE_W2_EMPTY_SHELF_UNLOCK");
        }

        // ── W3：刷新费用/剩余次数协议对账（根治直改 RerollCost/RerollsRemaining 漏发事件导致 RerollButton 失步） ──
        if (!runEnded)
        {
            var wireAfter = run.ResolveWireRerollFields();
            bool rerollChanged = wireAfter != before.WireReroll || run.State != before.State;
            bool needEmitActive = wireAfter.RerollCost.HasValue && rerollChanged;
            // 同态内刷新能力从有变为无（如次数耗尽或子步骤关闭刷新）时同样触发一次事件，驱动客户端 RerollButton.UpdateView() 立即读取最新 0/null 隐藏按钮
            bool needEmitExhaustedSameState = !wireAfter.RerollCost.HasValue
                && before.WireReroll.RerollCost.HasValue
                && run.State == before.State
                && run.State is ERunState.Encounter or ERunState.Loot;

            if ((needEmitActive || needEmitExhaustedSameState)
                && !OutcomeHasEvent<GameSimEventRunRerollCostChanged>(outcome))
            {
                tailEvs.Add(new GameSimEventRunRerollCostChanged(wireAfter.RerollCost ?? run.RerollCost));
                (wireFixups ??= new List<string>()).Add("WIRE_W3_REROLL_EVENT_FILL");
            }
        }

        // ── W4：手牌槽位解锁协议对账（新增解锁位而业务分支漏发 GameSimEventSocketsUnlocked 时自动补齐） ──
        ushort newlyUnlockedMask = (ushort)(run.UnlockedSlots & ~before.UnlockedSlots);
        if (!isTerminalOrCombat
            && !outcome.ForceStateSync
            && newlyUnlockedMask != 0
            && !OutcomeHasEvent<GameSimEventSocketsUnlocked>(outcome))
        {
            var newlySet = new HashSet<EContainerSocketId>();
            for (int bit = 0; bit < 10; bit++)
            {
                if ((newlyUnlockedMask & (1 << bit)) != 0)
                    newlySet.Add((EContainerSocketId)bit);
            }
            tailEvs.Insert(0, new GameSimEventSocketsUnlocked(newlySet, run.UnlockedSlots, EInventorySection.Hand));
            (wireFixups ??= new List<string>()).Add("WIRE_W4_SOCKETS_UNLOCKED_FILL");
        }

        // ── W5：上下半区纯净对账 + 原版 CleanupVisibleCardsMissingFromEntities / 安卓缺方法盲区补盲 + 玩家物品槽位硬不变量 ──
        if (!runEnded)
        {
            EnforceNonEncounterUpperAreaPurity(run, outcome);
            if (!isTerminalOrCombat)
            {
                EnforceSelectionAndOwnedPlacementPurity(run, outcome, wireFixups ??= new List<string>());
            }

            // 闭合原版 GameSimHandler.cs:36 与安卓 1.0.13269-prod 缺失 MarkStaleVisibleCardsForRemoval 的双重盲区：
            // 即使本帧包含 StateTransitioned / CardSpawned / BoardOverridden，只要旧无主货架卡已从 run.Cards 移除且本包未携带对应删除事件，
            // 客户端 Data.Entities 仍会保留该实体并在下次 CardDealt 被 BoardManager.GetExistingCards() 吸进上方选项架（如糖果机多出一张历史物品卡）！
            // 因此无条件为所有漏发清除事件的已移除旧无主卡补发 GameSimEventCardDisposed(id, Cleared)，彻底杜绝双端货架幽灵残卡！
            if (!isTerminalOrCombat
                && outcome.Combat == null
                && !outcome.ForceStateSync
                && !outcome.AppendStateSyncAtTail
                && before.PreUnownedCardIds is { Count: > 0 })
            {
                int disposedCount = 0;
                foreach (string oldId in before.PreUnownedCardIds)
                {
                    if (run.Cards.ContainsKey(oldId)) continue;
                    if (OutcomeCoversRemovedUnownedCard(outcome, oldId)) continue;
                    tailEvs.Add(new GameSimEventCardDisposed(oldId, ECardDisposalReason.Cleared));
                    disposedCount++;
                }
                if (disposedCount > 0)
                {
                    (wireFixups ??= new List<string>()).Add($"WIRE_W5_STALE_DISPOSED_{disposedCount}");
                }
            }
        }

        // ── W6：客户端事件顺序与内部合成顶栏卡的尾部 GameStateSync 守卫 ──
        // BUG-N01：当本包已完整发射匹配状态的 StateTransitioned(run.State, curEnc) 与新货架 CardDealt 时，
        // 原版客户端已通过 EncounterState/BoardManager.OnEncounterPlaced 原生渲染顶栏与新货架，
        // 严禁在同条 NetMessageAggregate 尾部强挂破坏性 NetMessageGameStateSync（否则 Data.Entities.Clear() 会撞毁在途 BoardManager.SpawnCards 引发 NRE）；
        // 仅在无新货架 CardDealt（如 P0-14 升级弹栈恢复空货架挂起遭遇）或缺少匹配 StateTransitioned 时才补发尾部 GameStateSync 对齐顶栏。
        if (synthesizedEncounterCardThisCommand
            && run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
        {
            bool hasMatchingTransition = OutcomeHasStateTransitionTo(outcome, run.State, run.ResolveWireCurrentEncounterId());
            bool hasDealtCards = OutcomeHasEvent<GameSimEventCardDealt>(outcome);
            if (!(hasMatchingTransition && hasDealtCards))
            {
                outcome.AppendStateSyncAtTail = true;
            }
        }
        if (!isTerminalOrCombat
            && (needsTailStateSyncThisCommand || OutcomeNeedsTailStateSyncForClientOrdering(outcome)))
        {
            outcome.AppendStateSyncAtTail = true;
        }

        // ── W7：货架候选卡局外光环与自身派生面板属性（B030）出口幂等同步屏障 ──
        // 覆盖 OnReroll、StartRun 初始发牌、OnExitState 新一轮选卡及未来任何发牌分支漏调 RecalculateAurasAndSyncBoard 的盲区。
        if (!isTerminalOrCombat
            && outcome.Combat == null
            && reconcileShelfAuras != null
            && run.SelectionSet.Count > 0)
        {
            reconcileShelfAuras(tailEvs, outcome.DirtyCardIds);
        }

        // ── W8：DirtyCardIds 与 LastEmittedWireState 统一对账屏障（B052-1） ──
        // 自动剔除已移除/变形销毁的陈旧 ID，并将任何 Tags / HiddenTags / Attributes / Tier / Size / Enchantment
        // 相对上次已下发快照发生漂移的存活卡纳入 outcome.DirtyCardIds，根治任何局外批次漏传 dirtyCardIds 引发的标签或面板失步。
        if (!runEnded)
        {
            outcome.DirtyCardIds.RemoveWhere(id => !run.Cards.ContainsKey(id));
            foreach (var kv in run.Cards)
            {
                var entry = kv.Value;
                if (entry.LastEmittedWireState != null && RunSnapshotSerializer.HasWireCardChanged(entry))
                {
                    outcome.DirtyCardIds.Add(kv.Key);
                }
            }

            // ── W8b：多附魔指纹修订号出口兜底屏障（生产保底+大声告警，源头走 EnchantmentConvergenceHub 时应恒为 0） ──
            if (EnsureMultiEnchantRevisionBumped(run, before.MultiEnchantFingerprint, before.VisualBindingsRevisionBefore, commandName))
            {
                (wireFixups ??= new List<string>()).Add("WIRE_W8B_MULTI_ENCHANT_REV_BUMP");
            }
        }

        // ── Layer 2 黑匣子 v2：后台自动录制 CommandTape 与协议自愈异常 ──
        var recorder = BazaarServer.Diagnostics.FlightRecorderService.Current;
        if (recorder != null)
        {
            int splitPreEvents = (outcome.PreSplitGameSim?.Events?.Count ?? 0)
                + (outcome.AdditionalPreSplitGameSims?.Sum(s => s?.Events?.Count ?? 0) ?? 0);
            int primaryOrSecondaryEvents = outcome.SecondaryGameSimEvents != null
                ? (ReferenceEquals(outcome.SecondaryGameSimEvents, outcome.Events)
                    ? outcome.SecondaryGameSimEvents.Count
                    : outcome.Events.Count + outcome.SecondaryGameSimEvents.Count)
                : outcome.Events.Count;
            int totalEvents = splitPreEvents
                + primaryOrSecondaryEvents
                + (outcome.CombatDespawnSim?.Events?.Count ?? 0);
            recorder.RecordCommandTape(run, commandName, wireFixups, totalEvents, outcome.AppendStateSyncAtTail);
            if (runEnded)
            {
                recorder.FlushRun(run.RunId, archiveToGzip: true);
            }
        }
    }

    public static void EnsureEmptyShelfNeverDeadlocks(
        RunState run,
        bool runEnded,
        Func<bool> hasRemainingLootCandidates)
    {
        if (runEnded) return;
        if (run.State is not (ERunState.Encounter or ERunState.Loot)) return;
        if (run.SelectionSet.Count > 0) return;
        if (run.State == ERunState.Loot && hasRemainingLootCandidates()) return;
        if (run.SelectionRules.CanExit) return;

        var unlocked = RunState.CloneRules(run.SelectionRules);
        unlocked.CanExit = true;
        run.SelectionRules = unlocked;
    }

    private static void EnforceNonEncounterUpperAreaPurity(RunState run, RunEngine.Outcome outcome)
    {
        if (run.State is not (ERunState.Choice or ERunState.LevelUp)) return;

        run.CurrentEncounterId = null;
        run.ParentEncounterTemplateId = null;
        run.ActiveEncounterCardInstanceId = null;
        run.CurrentEncounterCoreCard = null;

        var activeSel = new HashSet<string>(run.SelectionSet, StringComparer.Ordinal);
        List<string>? orphanIds = null;
        foreach (var kv in run.Cards)
        {
            if (kv.Value.Owner == null && !activeSel.Contains(kv.Key))
            {
                orphanIds ??= new List<string>(2);
                orphanIds.Add(kv.Key);
            }
        }
        if (orphanIds == null) return;

        var tailEvs = outcome.CombatDespawnSim?.Events ?? outcome.SecondaryGameSimEvents ?? outcome.Events;
        foreach (string orphanId in orphanIds)
        {
            run.Cards.Remove(orphanId);
            if (!OutcomeCoversRemovedUnownedCard(outcome, orphanId))
            {
                tailEvs.Add(new GameSimEventCardDisposed(orphanId, ECardDisposalReason.Cleared));
            }
        }
    }

    /// <summary>
    /// W5b/W5c 统一出口纯净守卫（根治背包物品变成上方选项 / 货架混入孤儿卡）：
    /// 1. W5b：清洗 SelectionSet 中任何已归属玩家（Owner != null）、重复、缺失或误等于 ActiveEncounterCardInstanceId 的脏 ID，
    ///    并回收 Encounter / Loot / Pedestal 状态下既不在 SelectionSet 又非顶栏 ActiveEncounterCard 的孤儿无主卡；
    /// 2. W5c：校验所有 Owner == Player 的 Item 均拥有合法非空 Section（Hand/Stash）与 Socket（0..9），
    ///    一旦发现失去槽位/分区的幽灵物品（在原版 DTOUtils.GetSection 与 BoardManager.SpawnCards 中会跌入 Opponent 上方货架并标买价），
    ///    自动按 HandGrid/StashGrid 真值修复并触发尾部 GameStateSync 强对齐。
    /// </summary>
    private static void EnforceSelectionAndOwnedPlacementPurity(
        RunState run,
        RunEngine.Outcome outcome,
        List<string>? wireFixups)
    {
        var tailEvs = outcome.CombatDespawnSim?.Events ?? outcome.SecondaryGameSimEvents ?? outcome.Events;

        // 1. W5b：SelectionSet 纯净校验（严禁已归属玩家或悬空/顶栏卡混入 SelectionSet）
        if (run.SelectionSet.Count > 0)
        {
            var seenSel = new HashSet<string>(StringComparer.Ordinal);
            var cleanSel = new List<string>(run.SelectionSet.Count);
            bool dirtySel = false;
            foreach (string selId in run.SelectionSet)
            {
                if (string.IsNullOrWhiteSpace(selId)
                    || string.Equals(selId, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)
                    || !run.Cards.TryGetValue(selId, out var cand)
                    || cand.Owner != null
                    || !seenSel.Add(selId))
                {
                    dirtySel = true;
                    continue;
                }
                cleanSel.Add(selId);
            }
            if (dirtySel)
            {
                run.SelectionSet.Clear();
                run.SelectionSet.AddRange(cleanSel);
                wireFixups?.Add("WIRE_W5B_SELECTION_PURITY");
            }
        }

        // 2. W5b：Encounter / Loot / Pedestal 状态下清理既不在 SelectionSet 又非顶栏活跃遭遇卡的孤儿无主卡
        if (run.State is ERunState.Encounter or ERunState.Loot or ERunState.Pedestal)
        {
            var activeSel = new HashSet<string>(run.SelectionSet, StringComparer.Ordinal);
            List<string>? orphanUnowned = null;
            foreach (var kv in run.Cards)
            {
                if (kv.Value.Owner != null) continue;
                if (string.Equals(kv.Key, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)) continue;
                if (activeSel.Contains(kv.Key)) continue;
                orphanUnowned ??= new List<string>(2);
                orphanUnowned.Add(kv.Key);
            }
            if (orphanUnowned != null)
            {
                foreach (string oid in orphanUnowned)
                {
                    run.Cards.Remove(oid);
                    if (!OutcomeCoversRemovedUnownedCard(outcome, oid))
                        tailEvs.Add(new GameSimEventCardDisposed(oid, ECardDisposalReason.Cleared));
                }
                wireFixups?.Add($"WIRE_W5B_ORPHAN_UNOWNED_{orphanUnowned.Count}");
            }
        }

        // 3. W5c：玩家已拥有物品必须具备合法非空 Section 与 Socket，严禁 Socket==null / Section==null 下发至客户端跌入上方货架
        bool repairedPlacement = false;
        List<RunState.CardEntry>? unplaceableItems = null;
        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type != ECardType.Item)
                continue;
            bool validSection = entry.Section is EInventorySection.Hand or EInventorySection.Stash;
            bool validSocket = entry.Socket.HasValue && (int)entry.Socket.Value is >= 0 and <= 9;
            if (validSection && validSocket)
                continue;

            var core = entry.CoreCard;
            if (core != null && run.HandGrid.Cards.Contains(core) && core.StartSlot is >= 0 and <= 9)
            {
                entry.Section = EInventorySection.Hand;
                entry.Socket = (EContainerSocketId)core.StartSlot;
                outcome.DirtyCardIds.Add(entry.InstanceId);
                repairedPlacement = true;
                continue;
            }
            if (core != null && run.StashGrid.Cards.Contains(core) && core.StartSlot is >= 0 and <= 9)
            {
                entry.Section = EInventorySection.Stash;
                entry.Socket = (EContainerSocketId)core.StartSlot;
                outcome.DirtyCardIds.Add(entry.InstanceId);
                repairedPlacement = true;
                continue;
            }

            if (core != null)
            {
                run.HandGrid.UnlockedMask = run.UnlockedSlots;
                run.StashGrid.UnlockedMask = 1023;
                EInventorySection pref = entry.Section == EInventorySection.Stash ? EInventorySection.Stash : EInventorySection.Hand;
                var primary = pref == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
                var fallback = pref == EInventorySection.Stash ? run.HandGrid : run.StashGrid;
                if (primary.TryAddAuto(core) && core.StartSlot is >= 0 and <= 9)
                {
                    entry.Section = pref;
                    entry.Socket = (EContainerSocketId)core.StartSlot;
                    outcome.DirtyCardIds.Add(entry.InstanceId);
                    repairedPlacement = true;
                    continue;
                }
                if (fallback.TryAddAuto(core) && core.StartSlot is >= 0 and <= 9)
                {
                    entry.Section = pref == EInventorySection.Stash ? EInventorySection.Hand : EInventorySection.Stash;
                    entry.Socket = (EContainerSocketId)core.StartSlot;
                    outcome.DirtyCardIds.Add(entry.InstanceId);
                    repairedPlacement = true;
                    continue;
                }
            }

            unplaceableItems ??= new List<RunState.CardEntry>(1);
            unplaceableItems.Add(entry);
        }

        if (unplaceableItems != null)
        {
            foreach (var ghost in unplaceableItems)
            {
                if (ghost.CoreCard != null)
                {
                    run.HandGrid.Remove(ghost.CoreCard);
                    run.StashGrid.Remove(ghost.CoreCard);
                }
                run.Cards.Remove(ghost.InstanceId);
                outcome.DirtyCardIds.Remove(ghost.InstanceId);
                if (!OutcomeCoversRemovedUnownedCard(outcome, ghost.InstanceId))
                    tailEvs.Add(new GameSimEventCardDisposed(ghost.InstanceId, ECardDisposalReason.Cleared));
            }
            repairedPlacement = true;
            wireFixups?.Add($"WIRE_W5C_EVICT_UNPLACED_{unplaceableItems.Count}");
        }
        if (repairedPlacement)
        {
            outcome.AppendStateSyncAtTail = true;
            wireFixups?.Add("WIRE_W5C_OWNED_PLACEMENT_REPAIR");
        }
    }

    /// <summary>精确镜像原版 GameSimHandler.CleanupVisibleCardsMissingFromEntities（第 36 行）的触发条件。</summary>
    public static bool DoesFrameTriggerVanillaStaleCardCleanup(IReadOnlyList<IGameSimEvent>? events)
    {
        if (events == null || events.Count == 0) return false;
        bool hasTransformed = false;
        bool hasCleanupTrigger = false;
        for (int i = 0; i < events.Count; i++)
        {
            switch (events[i])
            {
                case GameSimEventCardTransformed:
                    hasTransformed = true;
                    break;
                case GameSimEventCardSpawned:
                case GameSimEventCardTransformReverted:
                case GameSimEventStateTransitioned:
                case GameSimEventBoardOverridden:
                    hasCleanupTrigger = true;
                    break;
            }
        }
        return !hasTransformed && hasCleanupTrigger;
    }

    private static bool OutcomeHasStateTransitionTo(RunEngine.Outcome outcome, ERunState expectedState, string? expectedEncounterId)
    {
        bool CheckList(IReadOnlyList<IGameSimEvent>? list)
        {
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is GameSimEventStateTransitioned st && st.ToState == expectedState)
                {
                    if (string.IsNullOrWhiteSpace(expectedEncounterId))
                        return true;
                    if (string.Equals(st.CurrentEncounterId, expectedEncounterId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        if (CheckList(outcome.Events)) return true;
        if (outcome.SecondaryGameSimEvents != null
            && !ReferenceEquals(outcome.SecondaryGameSimEvents, outcome.Events)
            && CheckList(outcome.SecondaryGameSimEvents))
            return true;
        if (CheckList(outcome.PreSplitGameSim?.Events)) return true;
        if (outcome.AdditionalPreSplitGameSims is { Count: > 0 })
        {
            foreach (var extra in outcome.AdditionalPreSplitGameSims)
            {
                if (CheckList(extra?.Events)) return true;
            }
        }
        return false;
    }

    private static bool OutcomeHasEvent<TEvent>(RunEngine.Outcome outcome) where TEvent : IGameSimEvent
    {
        if (ListHasEvent<TEvent>(outcome.Events)) return true;
        if (outcome.SecondaryGameSimEvents != null
            && !ReferenceEquals(outcome.SecondaryGameSimEvents, outcome.Events)
            && ListHasEvent<TEvent>(outcome.SecondaryGameSimEvents))
            return true;
        if (ListHasEvent<TEvent>(outcome.PreSplitGameSim?.Events)) return true;
        if (outcome.AdditionalPreSplitGameSims is { Count: > 0 })
        {
            foreach (var extra in outcome.AdditionalPreSplitGameSims)
            {
                if (ListHasEvent<TEvent>(extra?.Events)) return true;
            }
        }
        if (ListHasEvent<TEvent>(outcome.CombatDespawnSim?.Events)) return true;
        return false;
    }

    private static bool ListHasEvent<TEvent>(IReadOnlyList<IGameSimEvent>? list) where TEvent : IGameSimEvent
    {
        if (list == null) return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is TEvent) return true;
        }
        return false;
    }

    private static bool OutcomeCoversRemovedUnownedCard(RunEngine.Outcome outcome, string instanceId)
    {
        if (ListCoversCardRemoval(outcome.Events, instanceId)) return true;
        if (outcome.SecondaryGameSimEvents != null
            && !ReferenceEquals(outcome.SecondaryGameSimEvents, outcome.Events)
            && ListCoversCardRemoval(outcome.SecondaryGameSimEvents, instanceId))
            return true;
        if (ListCoversCardRemoval(outcome.PreSplitGameSim?.Events, instanceId)) return true;
        if (outcome.AdditionalPreSplitGameSims is { Count: > 0 })
        {
            foreach (var extra in outcome.AdditionalPreSplitGameSims)
            {
                if (ListCoversCardRemoval(extra?.Events, instanceId)) return true;
            }
        }
        if (ListCoversCardRemoval(outcome.CombatDespawnSim?.Events, instanceId)) return true;
        if (ListCoversCardRemoval(outcome.CombatSpawnSim?.Events, instanceId)) return true;
        return false;
    }

    private static bool ListCoversCardRemoval(IReadOnlyList<IGameSimEvent>? list, string id)
    {
        if (list == null) return false;
        for (int i = 0; i < list.Count; i++)
        {
            switch (list[i])
            {
                case GameSimEventCardDisposed d when string.Equals(d.InstanceId, id, StringComparison.Ordinal):
                case GameSimEventCardPurchased p when string.Equals(p.InstanceId, id, StringComparison.Ordinal):
                case GameSimEventCardSold s when string.Equals(s.InstanceId, id, StringComparison.Ordinal):
                case GameSimEventCardFused f when string.Equals(f.SelectedInstanceId, id, StringComparison.Ordinal) || string.Equals(f.FusedInstanceId, id, StringComparison.Ordinal):
                    return true;
            }
        }
        return false;
    }

    public static void CoalesceBoardOverriddenEvents(List<IGameSimEvent> events, string? boardIdBeforeCommand)
    {
        if (events == null || events.Count == 0) return;
        int lastIdx = -1;
        int count = 0;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is GameSimEventBoardOverridden)
            {
                count++;
                lastIdx = i;
            }
        }
        if (count == 0) return;

        var finalEv = (GameSimEventBoardOverridden)events[lastIdx];
        bool sameAsBefore = string.Equals(finalEv.Board ?? "", boardIdBeforeCommand ?? "", StringComparison.OrdinalIgnoreCase);
        if (count == 1 && !sameAsBefore)
            return;

        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i] is GameSimEventBoardOverridden)
            {
                if (sameAsBefore || i != lastIdx)
                    events.RemoveAt(i);
            }
        }
    }

    public static bool FrameNeedsTailStateSyncForClientOrdering(IReadOnlyList<IGameSimEvent>? frameEvents)
    {
        if (frameEvents == null || frameEvents.Count < 2)
            return false;

        bool hasSocketsUnlocked = false;
        List<(string InstanceId, EInventorySection? Section)>? playerBoardSpawns = null;
        List<(string InstanceId, EInventorySection Section)>? playerBoardMoves = null;
        for (int i = 0; i < frameEvents.Count; i++)
        {
            switch (frameEvents[i])
            {
                case GameSimEventSocketsUnlocked:
                    hasSocketsUnlocked = true;
                    break;
                case GameSimEventCardSpawned sp
                    when sp.CombatantId == ECombatantId.Player
                         && (sp.Section is EInventorySection.Hand or EInventorySection.Stash || sp.Socket.HasValue):
                    playerBoardSpawns ??= new List<(string, EInventorySection?)>(2);
                    playerBoardSpawns.Add((sp.InstanceId, sp.Section));
                    break;
                case GameSimEventCardMoved mv
                    when mv.Owner == ECombatantId.Player
                         && mv.ToInventory is EInventorySection.Hand or EInventorySection.Stash:
                    playerBoardMoves ??= new List<(string, EInventorySection)>(2);
                    playerBoardMoves.Add((mv.InstanceId, mv.ToInventory));
                    break;
            }
        }

        if (playerBoardSpawns == null || playerBoardSpawns.Count == 0)
            return false;
        if (hasSocketsUnlocked)
            return true;
        if (playerBoardMoves == null || playerBoardMoves.Count == 0)
            return false;

        for (int s = 0; s < playerBoardSpawns.Count; s++)
        {
            var (spawnId, spawnSec) = playerBoardSpawns[s];
            var effectiveSpawnSec = spawnSec ?? EInventorySection.Hand;
            for (int m = 0; m < playerBoardMoves.Count; m++)
            {
                var (moveId, moveSec) = playerBoardMoves[m];
                if (moveSec == effectiveSpawnSec && !string.Equals(moveId, spawnId, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static bool OutcomeNeedsTailStateSyncForClientOrdering(RunEngine.Outcome outcome)
    {
        if (FrameNeedsTailStateSyncForClientOrdering(outcome.Events))
            return true;
        if (FrameNeedsTailStateSyncForClientOrdering(outcome.PreSplitGameSim?.Events))
            return true;
        if (FrameNeedsTailStateSyncForClientOrdering(outcome.SecondaryGameSimEvents))
            return true;
        if (outcome.AdditionalPreSplitGameSims is { Count: > 0 })
        {
            foreach (var extra in outcome.AdditionalPreSplitGameSims)
            {
                if (FrameNeedsTailStateSyncForClientOrdering(extra?.Events))
                    return true;
            }
        }
        return false;
    }
}
