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
        HashSet<string>? PreUnownedCardIds)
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
                PreUnownedCardIds: unowned);
        }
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

        // W5a: 非遭遇态（Choice / LevelUp）上半区净空不变量
        EnforceNonEncounterUpperAreaPurity(run, outcome);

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
        var tailEvs = outcome.SecondaryGameSimEvents ?? outcome.Events;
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

        // ── W5：非遭遇态（Choice / LevelUp）上半区净空 + 原版 CleanupVisibleCardsMissingFromEntities 盲区补盲 ──
        if (!runEnded)
        {
            EnforceNonEncounterUpperAreaPurity(run, outcome);

            // 闭合原版 GameSimHandler.cs:36 盲区：
            // 原版仅在 !events.Any(CardTransformed) && events.Any(CardSpawned || CardTransformReverted || StateTransitioned || BoardOverridden)
            // 时才执行 MarkStaleVisibleCardsForRemoval()。若同态换货架仅发 CardDealt 或同帧混有 CardTransformed，
            // 且旧无主货架卡已从 run.Cards 移除但漏发 CardDisposed，此处自动补齐 GameSimEventCardDisposed(id, Cleared)，彻底杜绝货架幽灵残卡！
            if (!isTerminalOrCombat
                && outcome.Combat == null
                && !outcome.ForceStateSync
                && !outcome.AppendStateSyncAtTail
                && before.PreUnownedCardIds is { Count: > 0 }
                && !DoesFrameTriggerVanillaStaleCardCleanup(tailEvs))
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
        if (synthesizedEncounterCardThisCommand
            && run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
        {
            outcome.AppendStateSyncAtTail = true;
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
        }

        // ── Layer 2 黑匣子 v2：后台自动录制 CommandTape 与协议自愈异常 ──
        var recorder = BazaarServer.Diagnostics.FlightRecorderService.Current;
        if (recorder != null)
        {
            int totalEvents = outcome.Events.Count + (outcome.SecondaryGameSimEvents?.Count ?? 0);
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

        var tailEvs = outcome.SecondaryGameSimEvents ?? outcome.Events;
        foreach (string orphanId in orphanIds)
        {
            run.Cards.Remove(orphanId);
            if (!OutcomeCoversRemovedUnownedCard(outcome, orphanId))
            {
                tailEvs.Add(new GameSimEventCardDisposed(orphanId, ECardDisposalReason.Cleared));
            }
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
