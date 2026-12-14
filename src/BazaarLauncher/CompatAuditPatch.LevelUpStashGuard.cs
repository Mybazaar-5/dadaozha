using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BazaarBattleService.Models;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarLauncher.Core;
using HarmonyLib;
using TheBazaar;
using TheBazaar.SequenceFramework;
using TheBazaar.SequenceFramework.VisualSequences;
using TheBazaar.UI.Components;
using TheBazaar.UI.EncounterPicker;
using UnityEngine;

namespace BazaarLauncher;

/// <summary>
/// Bug 9 与背包开关稳态专项防护（离店 +1 XP 触发升级与按背包并发互锁 + 开关背包防吞事件选项 + 触类旁通卡槽防提前归池 + 小退重连跨局静态残留死锁）：
///   1. 阻断离店清场 / 经验球飞入 / 升级入场动画期间打开背包（仅拦开包、永不拦关包），避免双动画相撞把新发升级卡孤儿化；
///   2. 严格尊重官服 BoardManager.EncounterChoicesToStash 并发锁：仅清理 null/已销毁/!activeInHierarchy 项，或距最近实际 ToggleStorage >3.5s 且 !IsHidingStorageItems 且无活跃 Timeline 的真僵尸锁；
///   3. 加固 EncounterController 开关包幂等性（PullFromSocket 防覆盖 socketAnchor、PlayStashIn 停旧时间线/归零脏 time/找回激活卡槽、TimelineIsCompleted 改用 TrySetResult 保证 director.time=0 必执行）与真视觉恢复（localScale / BoxCollider / 父节点与 mapOffset / Timeline 归零）；
///   4. 守卫 BoardManager.CleanUpOpponentBoardAnchorSockets 在背包过渡与隐藏期短路跳过，并兜底超时复位卡死的 _isHidingStorageItems 与存活对手区卡可见性；
///   5. 清理 Data.SequenceProcessor 僵尸节点、复位 Data.Reset() 静态锁，并维持 LevelUpState 稳态翻牌与真视觉恢复看门狗。
/// </summary>
internal static partial class CompatAuditPatch
{
    private const float ZombieStashLockTimeoutSec = 3.5f;

    private static FieldInfo _lsuBmEncounterChoicesToStashField;
    private static FieldInfo _lsuBmIsHidingStorageItemsField;
    private static MethodInfo _lsuBmSetStorageOpenFromSystemMethod;
    private static FieldInfo _lsuSeqProcNodeModelsField;
    private static FieldInfo _lsuGateActivatorsField;
    private static FieldInfo _lsuPickerAnimCompleteField;
    private static FieldInfo _lsuPickerIsExitingField;
    private static MethodInfo _lsuPickerSetAnimCompleteMethod;
    private static MethodInfo _lsuPickerSetIsExitingMethod;
    private static FieldInfo _lsuEcStashInTimelineField;
    private static FieldInfo _lsuEcStashOutTimelineField;
    private static FieldInfo _lsuEcSocketAnchorField;
    private static FieldInfo _lsuEcMapOffsetField;
    private static FieldInfo _lsuEcTimelineCompleteField;
    private static MethodInfo _lsuEcStopTimelineMethod;
    private static MethodInfo _lsuEcTimelineIsCompletedMethod;
    private static PropertyInfo _lsuPdStateProp;
    private static PropertyInfo _lsuPdTimeProp;
    private static MethodInfo _lsuPdStopMethod;
    private static EventInfo _lsuPdStoppedEvent;
    private static FieldInfo _lsuTiCardRevealDataModelField;
    private static FieldInfo _lsuTiPlayerCarpetDataModelField;
    private static MethodInfo _lsuNodeModelResetSpawnStateMethod;
    private static MethodInfo _lsuNodeModelDisableBehavioursMethod;

    private static float _lsuLastLevelUpStartRealtime = -999f;
    private static float _lsuLastToggleStorageRealtime = -999f;
    private static float _lsuStorageMovingObservedSince = -1f;
    private static float _lsuIsHidingStorageObservedSince = -1f;
    private static int _lsuConsecutiveOpenBlockCount;
    private static float _lsuLastConsecutiveBlockWarnRealtime = -999f;
    private static int _lsuToggleStorageEnteredFrame = -1;
    private static int _lsuStashCloseSweepSeq;
    private static int _lsuLevelUpWatchdogSeq;
    private static readonly HashSet<string> _lsuGuardLogOnce = new(StringComparer.Ordinal);
    private static readonly object _lsuGuardLogSync = new();

    private static void ClearLevelUpStashGuardCaches()
    {
        _lsuLastLevelUpStartRealtime = -999f;
        _lsuLastToggleStorageRealtime = -999f;
        _lsuStorageMovingObservedSince = -1f;
        _lsuIsHidingStorageObservedSince = -1f;
        _lsuConsecutiveOpenBlockCount = 0;
        _lsuLastConsecutiveBlockWarnRealtime = -999f;
        _lsuToggleStorageEnteredFrame = -1;
        ClientLifecycleTruth.ResetPendingExperienceStorageBlockClock();
        Interlocked.Increment(ref _lsuStashCloseSweepSeq);
        Interlocked.Increment(ref _lsuLevelUpWatchdogSeq);
        ClearUpperAreaRootFixCaches();
    }

    private static void PatchLevelUpStashAndSequenceResilienceGuards(SafeHarmonyPatcher patcher)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        try
        {
            // 1. BoardManager：储物箱开关竞态防线 + 残留锁超时清理 + 卡槽防提前归池 + 关包稳态恢复
            var bmType = typeof(BoardManager);
            _lsuBmEncounterChoicesToStashField = bmType.GetField("EncounterChoicesToStash", anyInst);
            _lsuBmIsHidingStorageItemsField = bmType.GetField("_isHidingStorageItems", anyInst);
            _lsuBmSetStorageOpenFromSystemMethod = AccessTools.Method(bmType, "SetStorageOpenFromSystemAsync", new[] { typeof(bool) });

            var tryToggleStorage = AccessTools.Method(bmType, "TryToggleStorage", Type.EmptyTypes);
            if (tryToggleStorage != null)
            {
                patcher.TryPatchMethod(
                    tryToggleStorage,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpStashTryToggleStoragePrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpStashTryToggleStoragePostfix)),
                    optional: true,
                    label: "Compat.LevelUpStash.BoardManager.TryToggleStorage");
            }

            var toggleStorage = AccessTools.Method(bmType, "ToggleStorage", Type.EmptyTypes);
            if (toggleStorage != null)
            {
                patcher.TryPatchMethod(
                    toggleStorage,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpStashToggleStoragePrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpStashToggleStoragePostfix)),
                    optional: true,
                    label: "Compat.LevelUpStash.BoardManager.ToggleStorage");
            }

            var cleanUpOppSockets = AccessTools.Method(bmType, "CleanUpOpponentBoardAnchorSockets", Type.EmptyTypes);
            if (cleanUpOppSockets != null)
            {
                patcher.TryPatchMethod(
                    cleanUpOppSockets,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardCleanUpOpponentSocketsGuardPrefix)),
                    optional: true,
                    label: "Compat.LevelUpStash.BoardManager.CleanUpOpponentBoardAnchorSockets");
            }

            // EncounterController 储物箱时间线、卡槽锚点与开关包幂等性防线
            var ecType = typeof(EncounterController);
            _lsuEcStashInTimelineField = ecType.GetField("_stashInTimeline", anyInst);
            _lsuEcStashOutTimelineField = ecType.GetField("_stashOutTimeline", anyInst);
            _lsuEcSocketAnchorField = ecType.GetField("socketAnchor", anyInst);
            _lsuEcMapOffsetField = ecType.GetField("mapOffset", anyInst);
            _lsuEcTimelineCompleteField = ecType.GetField("timelineComplete", anyInst);
            _lsuEcStopTimelineMethod = AccessTools.Method(ecType, "StopTimeline");
            _lsuEcTimelineIsCompletedMethod = AccessTools.Method(ecType, "TimelineIsCompleted");
            EnsurePlayableDirectorReflectionCached(_lsuEcStashInTimelineField?.FieldType ?? _lsuEcStashOutTimelineField?.FieldType);

            var pullFromSocket = AccessTools.Method(ecType, "PullFromSocket", Type.EmptyTypes);
            if (pullFromSocket != null)
            {
                patcher.TryPatchMethod(
                    pullFromSocket,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(EncounterPullFromSocketGuardPrefix)),
                    optional: true,
                    label: "Compat.LevelUpStash.EncounterController.PullFromSocket");
            }

            // 注意：EncounterController.PlayStashIn / PlayStashOut 已由 CompatAuditPatch.UpperAreaRootFix.cs
            // 统一以“单调代际令牌 + CancellationTokenSource”彻底重构接管，废弃旧 StopTimeline 反噬写法。

            if (_lsuEcTimelineIsCompletedMethod != null)
            {
                patcher.TryPatchMethod(
                    _lsuEcTimelineIsCompletedMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(EncounterTimelineIsCompletedSafePrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(EncounterTimelineIsCompletedFinalizer)),
                    optional: true,
                    label: "Compat.LevelUpStash.EncounterController.TimelineIsCompleted");
            }

            // 2. SequenceProcessor & Data.Reset：根治「小退不行」跨重连视觉序列僵尸节点与静态锁残留
            var spType = typeof(SequenceProcessor);
            _lsuSeqProcNodeModelsField = spType.GetField("_nodeSequenceDataModels", anyInst);

            var nodeModelType = typeof(NodeSequenceDataModel);
            _lsuNodeModelResetSpawnStateMethod = nodeModelType.GetMethod("ResetSpawnState", anyInst);
            _lsuNodeModelDisableBehavioursMethod = nodeModelType.GetMethod("DisableBehaviours", anyInst);

            var addNodeModel = AccessTools.Method(spType, "AddNodeSequenceDataModel", new[] { typeof(NodeSequenceDataModel) });
            if (addNodeModel != null)
            {
                patcher.TryPatchMethod(
                    addNodeModel,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SequenceProcessorAddNodeModelPrefix)),
                    optional: true,
                    label: "Compat.LevelUpStash.SequenceProcessor.AddNodeSequenceDataModel");
            }

            var tryCompleteAndPool = AccessTools.Method(spType, "TryCompleteAndPoolActiveNodes", Type.EmptyTypes);
            if (tryCompleteAndPool != null)
            {
                patcher.TryPatchMethod(
                    tryCompleteAndPool,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SequenceProcessorTryCompleteAndPoolPrefix)),
                    optional: true,
                    label: "Compat.LevelUpStash.SequenceProcessor.TryCompleteAndPoolActiveNodes");
            }

            var gateType = typeof(VisualSequenceGate);
            _lsuGateActivatorsField = gateType.GetField("_activators", anyInst);

            var pickerType = typeof(EncounterPickerMapController);
            _lsuPickerAnimCompleteField = pickerType.GetField("<PickerAnimationComplete>k__BackingField", anyStatic);
            _lsuPickerIsExitingField = pickerType.GetField("<IsExiting>k__BackingField", anyStatic);
            _lsuPickerSetAnimCompleteMethod = pickerType.GetProperty("PickerAnimationComplete", anyStatic)?.GetSetMethod(nonPublic: true);
            _lsuPickerSetIsExitingMethod = pickerType.GetProperty("IsExiting", anyStatic)?.GetSetMethod(nonPublic: true);

            var dataReset = AccessTools.Method(typeof(Data), "Reset", Type.EmptyTypes);
            if (dataReset != null)
            {
                patcher.TryPatchMethod(
                    dataReset,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(DataResetLevelUpAndSequencePostfix)),
                    optional: true,
                    label: "Compat.LevelUpStash.Data.Reset");
            }

            // 3. LevelUpVisualController & TransitionInComponent：防止双动画重叠 + 重连稳态翻牌看门狗
            var lvlType = typeof(LevelUpVisualController);

            var startLevelUp = AccessTools.Method(lvlType, "StartLevelUp", Type.EmptyTypes);
            if (startLevelUp != null)
            {
                patcher.TryPatchMethod(
                    startLevelUp,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpVisualStartLevelUpPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpVisualStartLevelUpPostfix)),
                    optional: true,
                    label: "Compat.LevelUpStash.LevelUpVisualController.StartLevelUp");
            }

            var tiType = typeof(TransitionInComponent);
            _lsuTiCardRevealDataModelField = tiType.GetField("_cardRevealDataModel", anyInst);
            _lsuTiPlayerCarpetDataModelField = tiType.GetField("_playerCarpetDataModel", anyInst);

            var checkReloadLevelUp = AccessTools.Method(tiType, "CheckForReloadIntoLevelUpState", Type.EmptyTypes);
            if (checkReloadLevelUp != null)
            {
                patcher.TryPatchMethod(
                    checkReloadLevelUp,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransitionInCheckReloadLevelUpPostfix)),
                    optional: true,
                    label: "Compat.LevelUpStash.TransitionInComponent.CheckForReloadIntoLevelUpState");
            }

            // 4. 挂载四层上半区空羊皮卷彻底根治补丁（FIFO 串行队列 + 双 SetState/Picker 破死锁 + 代际令牌 + 终态不变量重建）
            PatchUpperAreaRootFix(patcher);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchLevelUpStashAndSequenceResilienceGuards: " + ex.Message);
        }
    }

    private static void LogLevelUpStashGuardOnce(string key, string message)
    {
        bool shouldLog;
        lock (_lsuGuardLogSync)
        {
            shouldLog = _lsuGuardLogOnce.Count < 128 && _lsuGuardLogOnce.Add(key);
        }
        if (shouldLog)
        {
            BazaarLauncherPlugin.Log?.LogWarning(message);
        }
    }

    // ── 防线 1：BoardManager.TryToggleStorage / ToggleStorage / 卡槽防提前归池 ──

    private static void RecordConsecutiveStashOpenBlock(BoardManager bm, string blockReason)
    {
        _lsuConsecutiveOpenBlockCount++;
        if (_lsuConsecutiveOpenBlockCount < 2) return;

        float now = Time.unscaledTime;
        if (now - _lsuLastConsecutiveBlockWarnRealtime < 2.0f) return;
        _lsuLastConsecutiveBlockWarnRealtime = now;

        bool hasPendingXp = false;
        try { hasPendingXp = ExperienceBarController.HasPendingExperience(); } catch { }
        bool allowInteraction = false;
        try { allowInteraction = bm.AllowInteraction; } catch { }
        int stashChoicesCount = 0;
        try
        {
            if (_lsuBmEncounterChoicesToStashField?.GetValue(bm) is IList list)
                stashChoicesCount = list.Count;
        }
        catch { }

        ClientLifecycleTruth.TryReadBoardDealSpawnRevealBusy(
            bm,
            out bool dealt,
            out bool spawned,
            out bool revealing,
            out bool presLoad);

        string snapshot =
            $"reason={blockReason} streak={_lsuConsecutiveOpenBlockCount} IsStorageEnabled={Data.IsStorageEnabled} " +
            $"StorageMoving={bm.StorageMoving} HasPendingXp={hasPendingXp} AllowInteraction={allowInteraction} " +
            $"IsHiding={bm.IsHidingStorageItems} DialogOpen={bm.DialogOpen} BlockInput={AppState.BlockInput} " +
            $"ReadOnly={bm.IsReadOnlyInspectionMode} Recap={bm.IsRecapViewOpen} StashChoices={stashChoicesCount} " +
            $"Dealt={dealt} Spawned={spawned} Rev={revealing} PresLoad={presLoad}";
        ClientLifecycleTruth.RecordFlightEvent("STASH_OPEN_BLOCKED", snapshot);
        BazaarLauncherPlugin.Log?.LogWarning($"[LevelUpStashGuard] 连续多次开包未生效/被拦截: {snapshot}");
    }

    private static bool LevelUpStashTryToggleStoragePrefix(BoardManager __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;

            bool isOpen = Data.IsStorageOpen;
            __state = isOpen;
            if (!isOpen)
            {
                // 仅在玩家试图「打开」背包时拦截离店/经验/升级入场并发窗口，杜绝双动画正面相撞
                if (ShouldBlockOpeningStorageNow(__instance, out string blockReason))
                {
                    RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "BlockOpen:" + blockReason);
                    LogLevelUpStashGuardOnce(
                        "blockOpen:" + blockReason,
                        $"[LevelUpStashGuard] 已拦截过场/升级入场窗口打开背包 (reason={blockReason})，避免与升级动画并发锁死。");
                    RecordConsecutiveStashOpenBlock(__instance, blockReason);
                    return false;
                }

                // BUG-SUR7 对称自愈：无活跃 DisableStashBehaviour 序列时，对称恢复陈旧 IsStorageEnabled=false 与卡滞 StorageMoving=true
                if (!Data.IsStorageEnabled && !ClientLifecycleTruth.HasActiveDisableStashSequence())
                {
                    Data.EnableStorage(enable: true);
                    ClientLifecycleTruth.TryEnableBoardStorageHighlight(__instance);
                    RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "ReenableStorageToOpen");
                    ClientLifecycleTruth.RecordFlightEvent("STASH_OPEN_HEAL", "ReenabledStaleStorageDisabled");
                    BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] 开包放行前检测到无活跃 DisableStashBehaviour 序列但 Data.IsStorageEnabled=false，已对称自愈恢复。");
                }

                RecoverStuckStorageMovingIfNeeded(__instance);
                RecoverStuckIsHidingStorageIfNeeded(__instance);
                SanitizeEncounterChoicesToStash(__instance, allowTimedOutZombieClear: true);
            }
            else
            {
                _lsuConsecutiveOpenBlockCount = 0;
                // 背包已打开时必须保证永远能关上：仅清理已销毁项或 >3.5s 真僵尸锁，绝不提前拆毁正常在途 VFX/Timeline 锁
                if (!Data.IsStorageEnabled)
                {
                    Data.EnableStorage(enable: true);
                    ClientLifecycleTruth.TryEnableBoardStorageHighlight(__instance);
                    RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "ReenableStorageToClose");
                }

                RecoverStuckStorageMovingIfNeeded(__instance);
                RecoverStuckIsHidingStorageIfNeeded(__instance);
                SanitizeEncounterChoicesToStash(__instance, allowTimedOutZombieClear: true);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] TryToggleStoragePrefix 异常: " + ex.Message);
        }
        return true;
    }

    private static void LevelUpStashTryToggleStoragePostfix(BoardManager __instance, bool __state, bool __runOriginal)
    {
        try
        {
            if (!__runOriginal || !IsUnityObjectAlive(__instance)) return;
            bool isNowOpen = Data.IsStorageOpen;
            if (isNowOpen != __state)
            {
                _lsuConsecutiveOpenBlockCount = 0;
                return;
            }
            if (!__state)
            {
                // 若本次已进入 ToggleStorage，交由 ToggleStoragePostfix 统一计数，避免单次点击连计 2 次
                if (_lsuToggleStorageEnteredFrame == Time.frameCount)
                    return;
                string vanillaReason = !__instance.AllowInteraction
                    ? "VanillaAllowInteractionFalse"
                    : (__instance.IsStorageOpeningBlocked()
                        ? "VanillaStorageOpeningBlocked"
                        : (AppState.CurrentState is ReplayState
                            ? "VanillaReplayState"
                            : "VanillaToggleNoOp"));
                RecordConsecutiveStashOpenBlock(__instance, vanillaReason);
            }
        }
        catch { }
    }

    private static void LevelUpStashToggleStoragePrefix(BoardManager __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            _lsuToggleStorageEnteredFrame = Time.frameCount;
            __state = Data.IsStorageOpen;

            if (!Data.IsStorageEnabled && (__state || !ClientLifecycleTruth.HasActiveDisableStashSequence()))
            {
                Data.EnableStorage(enable: true);
                ClientLifecycleTruth.TryEnableBoardStorageHighlight(__instance);
            }
            RecoverStuckStorageMovingIfNeeded(__instance);
            RecoverStuckIsHidingStorageIfNeeded(__instance);
            SanitizeEncounterChoicesToStash(__instance, allowTimedOutZombieClear: true);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] ToggleStoragePrefix 异常: " + ex.Message);
        }
    }

    private static void LevelUpStashToggleStoragePostfix(BoardManager __instance, bool __state)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;

            // 仅当 Data.IsStorageOpen 实际发生翻转时刷新时间戳（若原版 L2596 因并发锁早退，不续命 3.5s 僵尸计时）
            bool isNowOpen = Data.IsStorageOpen;
            if (isNowOpen != __state)
            {
                _lsuConsecutiveOpenBlockCount = 0;
                _lsuLastToggleStorageRealtime = Time.unscaledTime;
                if (isNowOpen)
                {
                    // 重新开包时取消此前关包预约的稳态恢复检查
                    Interlocked.Increment(ref _lsuStashCloseSweepSeq);
                }
            }
            else if (!__state)
            {
                RecordConsecutiveStashOpenBlock(__instance, "VanillaToggleStorageEarlyReturn");
            }

            // __state == true && !isNowOpen 表示本次已由开包切回关包：预约分阶段稳态兜底检查
            if (__state && !isNowOpen)
            {
                int animMs = Math.Max(250, (int)(__instance.StorageAnimationTime * 1000f));
                int stage1Ms = Math.Max(1000, animMs + 750);
                int stage2Ms = Math.Max(2200, animMs + 1950);
                int stage3Ms = Math.Max(3800, animMs + 3550);
                int seq = Interlocked.Increment(ref _lsuStashCloseSweepSeq);

                ScheduleStorageCloseSteadyCheck(__instance, seq, stage1Ms, allowTimeoutForceRecover: false);
                ScheduleStorageCloseSteadyCheck(__instance, seq, stage2Ms, allowTimeoutForceRecover: false);
                ScheduleStorageCloseSteadyCheck(__instance, seq, stage3Ms, allowTimeoutForceRecover: true);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] ToggleStoragePostfix 异常: " + ex.Message);
        }
    }

    private static void ScheduleStorageCloseSteadyCheck(BoardManager bm, int seq, int delayMs, bool allowTimeoutForceRecover)
    {
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            if (Volatile.Read(ref _lsuStashCloseSweepSeq) != seq) return;
            BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _lsuStashCloseSweepSeq) != seq) return;
                RecoverOpponentAndLevelUpCardsAfterStorageClose(bm, allowTimeoutForceRecover);
            });
        }, TaskScheduler.Default);
    }

    private static bool BoardCleanUpOpponentSocketsGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;

            // 在背包开启、翻板动画、HideStorageItems 隐藏期或仍有存活 EncounterChoicesToStash 尚未归位时，
            // 严禁提前将 childCount==0 或暂隐对手卡的卡槽剥离/归池失活
            if (Data.IsStorageOpen || __instance.StorageMoving || __instance.IsHidingStorageItems)
            {
                return false;
            }
            if (HasLiveEncounterChoicesToStash(__instance))
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] CleanUpOpponentSocketsGuardPrefix 异常: " + ex.Message);
        }
        return true;
    }

    private static bool EncounterPullFromSocketGuardPrefix(EncounterController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;
            var bm = Singleton<BoardManager>.Instance;
            if (!IsUnityObjectAlive(bm)) return true;

            // 若卡牌父节点已是 BoardManager（说明上次 PullFromSocket 后尚未归位），禁止重复覆写 socketAnchor
            if (__instance.transform.parent == bm.transform)
            {
                if (_lsuEcSocketAnchorField != null)
                {
                    var existingAnchor = _lsuEcSocketAnchorField.GetValue(__instance) as Transform;
                    if (!IsUnityObjectAlive(existingAnchor) || existingAnchor == bm.transform)
                    {
                        Transform authSocket = ResolveAuthoritativeSocketTransform(__instance);
                        if (IsUnityObjectAlive(authSocket))
                        {
                            _lsuEcSocketAnchorField.SetValue(__instance, authSocket);
                        }
                    }
                }
                RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "BlockedDuplicatePullFromSocket");
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] PullFromSocketPrefix 异常: " + ex.Message);
        }
        return true;
    }

    private static bool EncounterTimelineIsCompletedSafePrefix(EncounterController __instance, object __0)
    {
        try
        {
            // 若必要反射句柄不完整则回退原方法，由下方 Finalizer 兜底保证 director.time = 0.0
            if (_lsuEcTimelineCompleteField == null || _lsuEcTimelineIsCompletedMethod == null)
                return true;

            if (__0 != null && IsUnityObjectAlive(__0))
            {
                EnsurePlayableDirectorReflectionCached(__0.GetType());
                if (_lsuPdStoppedEvent == null)
                    return true;

                UnsubscribeTimelineCompletedSafe(__instance, __0);
            }

            // 用 TrySetResult(true) 替代原版 SetResult(true)，避免并发重叠完成抛 InvalidOperationException 跳过 director.time = 0.0
            if (IsUnityObjectAlive(__instance) && _lsuEcTimelineCompleteField.GetValue(__instance) is TaskCompletionSource<bool> tcs)
            {
                if (!tcs.TrySetResult(true))
                {
                    RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "TimelineTrySetResultAlreadyCompleted");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] TimelineIsCompletedSafePrefix 异常: " + ex.Message);
        }
        finally
        {
            if (__0 != null && IsUnityObjectAlive(__0))
            {
                SetPlayableDirectorTimeSafe(__0, 0.0);
            }
        }
        return false;
    }

    private static Exception EncounterTimelineIsCompletedFinalizer(object __0, Exception __exception)
    {
        if (__0 != null && IsUnityObjectAlive(__0))
        {
            SetPlayableDirectorTimeSafe(__0, 0.0);
        }
        if (__exception is InvalidOperationException)
        {
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "TimelineFinalizerSwallowedDuplicateResult");
            return null;
        }
        return __exception;
    }

    private static bool ShouldBlockOpeningStorageNow(BoardManager bm, out string reason)
    {
        reason = string.Empty;
        if (AppState.IsWaitingForServerResponse)
        {
            reason = "WaitingForServerResponse";
            return true;
        }
        if (AppState.SimHandlersProcessing || IsSerializedNetMessageQueueBusy)
        {
            reason = "SimHandlersProcessing";
            return true;
        }
        if (Data.TransitionOut != null && Data.TransitionOut.IsProcessing)
        {
            reason = "TransitionOutProcessing";
            return true;
        }
        if (Data.TransitionIn != null && Data.TransitionIn.IsProcessing)
        {
            reason = "TransitionInProcessing";
            return true;
        }
        if (EncounterPickerMapController.IsExiting)
        {
            reason = "EncounterPickerExiting";
            return true;
        }
        if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval())
        {
            reason = "CardsPendingRemoval";
            return true;
        }
        if (IsBoardManagerBusy(bm) || bm.IsBoardStatePresentationLoading)
        {
            reason = "BoardManagerBusy";
            return true;
        }
        try
        {
            if (ClientLifecycleTruth.EvaluatePendingExperienceStorageBlock(
                Time.unscaledTime,
                "LevelUpStashGuard.ShouldBlockOpeningStorageNow",
                out bool xpHealed))
            {
                reason = "PendingExperience";
                return true;
            }
            if (xpHealed)
            {
                RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "HealedStalePendingExperienceOnOpen");
            }
        }
        catch { }

        if (bm.HasCardsToReveal())
        {
            reason = "HasCardsToReveal";
            return true;
        }

        // 升级横幅入场动画前 1.15s 禁止开包，稳态后允许正常开关背包
        if (Data.CurrentState != null && Data.CurrentState.StateName == ERunState.LevelUp)
        {
            float elapsedSinceLvlStart = Time.unscaledTime - _lsuLastLevelUpStartRealtime;
            if (elapsedSinceLvlStart >= 0f && elapsedSinceLvlStart < 1.15f)
            {
                reason = "LevelUpIntroAnimating";
                return true;
            }
        }

        return false;
    }

    private static void RecoverStuckStorageMovingIfNeeded(BoardManager bm)
    {
        if (!bm.StorageMoving)
        {
            _lsuStorageMovingObservedSince = -1f;
            return;
        }

        float now = Time.unscaledTime;
        if (_lsuStorageMovingObservedSince < 0f)
        {
            _lsuStorageMovingObservedSince = now;
            return;
        }

        if (now - _lsuStorageMovingObservedSince >= 2.5f)
        {
            bm.StorageMoving = false;
            _lsuStorageMovingObservedSince = -1f;
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "ResetStuckStorageMoving");
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] 检测到 StorageMoving 持续卡死 >2.5s，已强制复位为 false");
        }
    }

    private static void RecoverStuckIsHidingStorageIfNeeded(BoardManager bm)
    {
        if (!IsUnityObjectAlive(bm) || !bm.IsHidingStorageItems)
        {
            _lsuIsHidingStorageObservedSince = -1f;
            return;
        }

        // 翻板动画仍在进行或背包处于打开态时属于正常过渡，不计超时
        if (bm.StorageMoving || Data.IsStorageOpen)
        {
            _lsuIsHidingStorageObservedSince = -1f;
            return;
        }

        float now = Time.unscaledTime;
        if (_lsuIsHidingStorageObservedSince < 0f)
        {
            _lsuIsHidingStorageObservedSince = now;
        }

        bool exceededSinceToggle = _lsuLastToggleStorageRealtime > 0f
            && (now - _lsuLastToggleStorageRealtime) >= ZombieStashLockTimeoutSec;
        bool exceededSinceObserved = (now - _lsuIsHidingStorageObservedSince) >= ZombieStashLockTimeoutSec;

        if (exceededSinceToggle || exceededSinceObserved)
        {
            _lsuBmIsHidingStorageItemsField?.SetValue(bm, false);
            _lsuIsHidingStorageObservedSince = -1f;
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "ResetStuckIsHidingStorageItems");
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] 检测到 BoardManager._isHidingStorageItems 持续卡死 >3.5s，已强制复位为 false");
        }
    }

    private static bool HasLiveEncounterChoicesToStash(BoardManager bm)
    {
        if (!IsUnityObjectAlive(bm) || _lsuBmEncounterChoicesToStashField?.GetValue(bm) is not IList list || list.Count == 0)
            return false;

        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is GameObject go && go != null && go.activeInHierarchy)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAnyActiveEncounterStashTimeline(BoardManager bm)
    {
        if (!IsUnityObjectAlive(bm) || _lsuBmEncounterChoicesToStashField?.GetValue(bm) is not IList list || list.Count == 0)
            return false;

        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is GameObject go && go != null && IsEncounterStashTimelineActivelyPlaying(go))
            {
                return true;
            }
        }
        return false;
    }

    private static void SanitizeEncounterChoicesToStash(BoardManager bm, bool allowTimedOutZombieClear)
    {
        if (!IsUnityObjectAlive(bm) || _lsuBmEncounterChoicesToStashField?.GetValue(bm) is not IList list || list.Count == 0)
            return;

        float now = Time.unscaledTime;
        if (_lsuLastToggleStorageRealtime < 0f)
        {
            // 若在未观测到 ToggleStorage 前即存在残留条目，以当前时刻作为起算基准，仍严格给足 3.5s 宽限期
            _lsuLastToggleStorageRealtime = now;
        }

        bool timedOutZombieWindow = allowTimedOutZombieClear
            && !bm.StorageMoving
            && !bm.IsHidingStorageItems
            && (now - _lsuLastToggleStorageRealtime) >= ZombieStashLockTimeoutSec;

        int removedDead = 0;
        int removedZombie = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            object item = list[i];
            if (item is not GameObject go || go == null || !go.activeInHierarchy)
            {
                list.RemoveAt(i);
                removedDead++;
                continue;
            }

            if (timedOutZombieWindow && !IsEncounterStashTimelineActivelyPlaying(go))
            {
                // 超过 3.5s 仍滞留且无活跃 Timeline、无隐藏期：确认为真僵尸锁，清理并归零空闲脏时间线
                var ec = go.GetComponent<EncounterController>();
                if (IsUnityObjectAlive(ec))
                {
                    ResetIdleEncounterTimelinesTimeSafe(ec);
                }
                list.RemoveAt(i);
                removedZombie++;
            }
        }

        if (removedDead > 0)
        {
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, $"PrunedDeadEncounterChoicesToStash:{removedDead}");
        }
        if (removedZombie > 0)
        {
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, $"PrunedTimedOutZombieStashLock:{removedZombie}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[LevelUpStashGuard] 清理 {removedZombie} 项超时(>3.5s)僵尸 EncounterChoicesToStash 锁条目，解除卡死。");
        }
    }

    private static void EnsurePlayableDirectorReflectionCached(Type directorType)
    {
        if (_lsuPdStateProp != null && _lsuPdTimeProp != null && _lsuPdStopMethod != null && _lsuPdStoppedEvent != null)
            return;

        directorType ??= GameInspector.FindTypeSafe("UnityEngine.Playables.PlayableDirector");
        if (directorType == null) return;

        const BindingFlags pubInst = BindingFlags.Public | BindingFlags.Instance;
        _lsuPdStateProp ??= directorType.GetProperty("state", pubInst);
        _lsuPdTimeProp ??= directorType.GetProperty("time", pubInst);
        _lsuPdStopMethod ??= directorType.GetMethod("Stop", pubInst, null, Type.EmptyTypes, null);
        _lsuPdStoppedEvent ??= directorType.GetEvent("stopped", pubInst);
    }

    private static bool IsEncounterStashTimelineActivelyPlaying(GameObject go)
    {
        if (go == null) return false;
        var ec = go.GetComponent<EncounterController>();
        if (ec == null) return false;
        return IsPlayableDirectorPlayingSafe(_lsuEcStashInTimelineField?.GetValue(ec))
            || IsPlayableDirectorPlayingSafe(_lsuEcStashOutTimelineField?.GetValue(ec));
    }

    private static bool IsPlayableDirectorPlayingSafe(object directorObj)
    {
        if (!IsUnityObjectAlive(directorObj)) return false;
        try
        {
            EnsurePlayableDirectorReflectionCached(directorObj.GetType());
            object stateVal = _lsuPdStateProp?.GetValue(directorObj, null);
            return stateVal != null && string.Equals(stateVal.ToString(), "Playing", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static double GetPlayableDirectorTimeSafe(object directorObj)
    {
        if (!IsUnityObjectAlive(directorObj)) return 0.0;
        try
        {
            EnsurePlayableDirectorReflectionCached(directorObj.GetType());
            return _lsuPdTimeProp?.GetValue(directorObj, null) is double t ? t : 0.0;
        }
        catch
        {
            return 0.0;
        }
    }

    private static void SetPlayableDirectorTimeSafe(object directorObj, double time)
    {
        if (!IsUnityObjectAlive(directorObj)) return;
        try
        {
            EnsurePlayableDirectorReflectionCached(directorObj.GetType());
            _lsuPdTimeProp?.SetValue(directorObj, time, null);
        }
        catch { }
    }

    private static void UnsubscribeTimelineCompletedSafe(EncounterController ec, object directorObj)
    {
        if (!IsUnityObjectAlive(ec) || !IsUnityObjectAlive(directorObj) || _lsuEcTimelineIsCompletedMethod == null)
            return;
        try
        {
            EnsurePlayableDirectorReflectionCached(directorObj.GetType());
            if (_lsuPdStoppedEvent?.EventHandlerType == null) return;
            Delegate handler = Delegate.CreateDelegate(_lsuPdStoppedEvent.EventHandlerType, ec, _lsuEcTimelineIsCompletedMethod);
            _lsuPdStoppedEvent.RemoveEventHandler(directorObj, handler);
        }
        catch { }
    }

    private static void StopEncounterTimelineSafe(EncounterController ec, object directorObj)
    {
        if (!IsUnityObjectAlive(directorObj)) return;
        try
        {
            if (IsUnityObjectAlive(ec) && _lsuEcStopTimelineMethod != null)
            {
                _lsuEcStopTimelineMethod.Invoke(ec, new[] { directorObj });
            }
            else
            {
                UnsubscribeTimelineCompletedSafe(ec, directorObj);
                EnsurePlayableDirectorReflectionCached(directorObj.GetType());
                _lsuPdStopMethod?.Invoke(directorObj, null);
                if (IsUnityObjectAlive(ec) && _lsuEcTimelineCompleteField?.GetValue(ec) is TaskCompletionSource<bool> tcs)
                {
                    tcs.TrySetResult(true);
                }
            }
        }
        catch { }
        finally
        {
            SetPlayableDirectorTimeSafe(directorObj, 0.0);
        }
    }

    private static void ResetIdleEncounterTimelinesTimeSafe(EncounterController ec)
    {
        if (!IsUnityObjectAlive(ec)) return;
        object inDir = _lsuEcStashInTimelineField?.GetValue(ec);
        if (IsUnityObjectAlive(inDir) && !IsPlayableDirectorPlayingSafe(inDir) && Math.Abs(GetPlayableDirectorTimeSafe(inDir)) > 1e-6)
        {
            SetPlayableDirectorTimeSafe(inDir, 0.0);
        }
        object outDir = _lsuEcStashOutTimelineField?.GetValue(ec);
        if (IsUnityObjectAlive(outDir) && !IsPlayableDirectorPlayingSafe(outDir) && Math.Abs(GetPlayableDirectorTimeSafe(outDir)) > 1e-6)
        {
            SetPlayableDirectorTimeSafe(outDir, 0.0);
        }
    }

    private static Transform ResolveAuthoritativeSocketTransform(CardController ctrl)
    {
        if (!IsUnityObjectAlive(ctrl)) return null;
        try
        {
            var dict = Data.CardControllerToSocketTransforms;
            if (dict != null && dict.TryGetValue(ctrl, out var sockets) && sockets != null && sockets.Count > 0)
            {
                var sock = sockets[0];
                if (IsUnityObjectAlive(sock))
                {
                    return sock.transform;
                }
            }
        }
        catch { }
        return null;
    }

    private static void EnsureSocketAnchorActiveAndMounted(BoardManager bm, Transform socketTransform)
    {
        if (!IsUnityObjectAlive(socketTransform)) return;
        try
        {
            bool inChoiceState = Data.CurrentState != null
                && (Data.CurrentState.StateName == ERunState.Choice || Data.CurrentState.StateName == ERunState.TournamentPvpChoice);

            bool remountedInChoice = false;
            if (IsUnityObjectAlive(bm))
            {
                Transform oppBoardAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
                if (IsUnityObjectAlive(oppBoardAnchor)
                    && socketTransform.parent != oppBoardAnchor
                    && (!socketTransform.gameObject.activeInHierarchy
                        || (socketTransform.parent != null && string.Equals(socketTransform.parent.name, "ObjectPoolCollectionAnchor", StringComparison.Ordinal))))
                {
                    // 问题 #13：ChoiceState 下禁止以 worldPositionStays=true 将错位世界坐标焊死；回挂后必走确定性重排自愈
                    socketTransform.SetParent(oppBoardAnchor, worldPositionStays: !inChoiceState);
                    if (inChoiceState)
                    {
                        socketTransform.SetLocalPositionAndRotation(new Vector3(0f, 0.21f, 0.745f), Quaternion.identity);
                        socketTransform.localScale = Vector3.one;
                        remountedInChoice = true;
                    }
                }
            }
            if (!socketTransform.gameObject.activeSelf)
            {
                socketTransform.gameObject.SetActive(true);
            }
            if (inChoiceState && IsUnityObjectAlive(bm))
            {
                Transform oppBoardAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
                if (IsUnityObjectAlive(oppBoardAnchor)
                    && socketTransform.parent == oppBoardAnchor
                    && (remountedInChoice || IsChoiceSocketOutOfBounds(socketTransform, CountLiveChoiceSelectionCards())))
                {
                    NormalizeChoiceSocketsDeterministic(bm, cardsOrNull: null, reason: "EnsureSocketAnchorActiveAndMounted");
                }
            }
        }
        catch { }
    }

    private static Vector3 GetEncounterMapOffsetSafe(EncounterController ec)
    {
        if (IsUnityObjectAlive(ec) && _lsuEcMapOffsetField?.GetValue(ec) is Vector3 offset)
        {
            return offset;
        }
        return new Vector3(0f, 0.3f, 0f);
    }

    private static bool IsVisualScaleCollapsed(Vector3 scale)
    {
        return Mathf.Abs(scale.x) < 0.05f || Mathf.Abs(scale.y) < 0.05f || Mathf.Abs(scale.z) < 0.05f;
    }

    /// <summary>
    /// 真实视觉恢复单个对手区/升级区 EncounterController：
    /// 不只调用 ShowCard(true)，而是同步复位两根 Timeline、cardVisuals.localScale、BoxCollider、权威卡槽父节点与 mapOffset。
    /// </summary>
    private static bool EnsureEncounterCardVisuallyRestored(BoardManager bm, EncounterController ec, bool allowForceStopTimelines)
    {
        if (!IsUnityObjectAlive(ec) || ec == Data.CurrentEncounterController) return false;

        bool timelinePlaying = IsEncounterStashTimelineActivelyPlaying(ec.gameObject);
        if (timelinePlaying && !allowForceStopTimelines)
            return false;

        bool goInactive = !ec.gameObject.activeSelf || !ec.gameObject.activeInHierarchy;
        bool colliderDisabled = ec.BoxCollider != null && !ec.BoxCollider.enabled;
        GameObject visuals = ec.CardVisuals;
        bool visualsBroken = visuals != null && (!visuals.activeSelf || IsVisualScaleCollapsed(visuals.transform.localScale));
        Transform parent = ec.transform.parent;
        bool detachedOrDeadParent = (IsUnityObjectAlive(bm) && parent == bm.transform)
            || parent == null
            || !parent.gameObject.activeInHierarchy;
        object inDir = _lsuEcStashInTimelineField?.GetValue(ec);
        object outDir = _lsuEcStashOutTimelineField?.GetValue(ec);
        bool dirtyTimeline = (!IsPlayableDirectorPlayingSafe(inDir) && Math.Abs(GetPlayableDirectorTimeSafe(inDir)) > 1e-6)
            || (!IsPlayableDirectorPlayingSafe(outDir) && Math.Abs(GetPlayableDirectorTimeSafe(outDir)) > 1e-6);

        if (!goInactive && ec.IsCardVisible && !colliderDisabled && !visualsBroken && !detachedOrDeadParent && !dirtyTimeline)
            return false;

        // 1. 递增代际令牌立即作废所有在途旧 PlayStashOut/In 任务，再静默停止双 Timeline，杜绝旧任务醒来反杀 ShowCard(false)
        BeginNextStashAnimGeneration(ec);
        SilentStopDirectorWithoutWakingLegacyTcs(ec, outDir);
        SilentStopDirectorWithoutWakingLegacyTcs(ec, inDir);

        // 2. 恢复有效卡槽父节点与 mapOffset 局部坐标
        if (detachedOrDeadParent)
        {
            Transform targetSocket = _lsuEcSocketAnchorField?.GetValue(ec) as Transform;
            if (!IsUnityObjectAlive(targetSocket) || (IsUnityObjectAlive(bm) && targetSocket == bm.transform))
            {
                targetSocket = ResolveAuthoritativeSocketTransform(ec);
            }
            if (!IsUnityObjectAlive(targetSocket)
                && IsUnityObjectAlive(parent)
                && (!IsUnityObjectAlive(bm) || parent != bm.transform))
            {
                // 兜底：若原父卡槽对象仍存活且仅为失活/归池态，回退激活并重新挂载该父节点
                targetSocket = parent;
            }
            if (IsUnityObjectAlive(targetSocket))
            {
                EnsureSocketAnchorActiveAndMounted(bm, targetSocket);
                ec.transform.SetParent(targetSocket, worldPositionStays: true);
                ec.transform.SetLocalPositionAndRotation(GetEncounterMapOffsetSafe(ec), Quaternion.identity);
                _lsuEcSocketAnchorField?.SetValue(ec, null);
            }
        }

        // 3. 完整恢复节点激活、cardVisuals 缩放、碰撞体与显隐标记
        if (!ec.gameObject.activeSelf)
        {
            ec.gameObject.SetActive(true);
        }
        if (visuals != null)
        {
            if (IsVisualScaleCollapsed(visuals.transform.localScale))
            {
                visuals.transform.localScale = Vector3.one;
            }
            if (!visuals.activeSelf)
            {
                visuals.SetActive(true);
            }
        }
        if (ec.BoxCollider != null)
        {
            ec.BoxCollider.enabled = true;
        }
        ec.ShowCard(true);
        if (IsUnityObjectAlive(bm))
        {
            bm.TryRemoveFromEncounterChoicesList(ec.gameObject);
        }
        return true;
    }

    private static void RecoverOpponentAndLevelUpCardsAfterStorageClose(BoardManager bm, bool allowTimeoutForceRecover)
    {
        try
        {
            if (!IsUnityObjectAlive(bm) || Data.IsStorageOpen || bm.IsRevealing) return;

            RecoverStuckStorageMovingIfNeeded(bm);
            if (bm.StorageMoving) return;

            RecoverStuckIsHidingStorageIfNeeded(bm);
            if (bm.IsHidingStorageItems) return;

            if (allowTimeoutForceRecover)
            {
                SanitizeEncounterChoicesToStash(bm, allowTimedOutZombieClear: true);
            }
            else
            {
                // 未到 3.5s 超时前仅清理已销毁/失活条目，绝不误拆正在等待 GenerateNonCombatVFX 的合法锁
                SanitizeEncounterChoicesToStash(bm, allowTimedOutZombieClear: false);
            }

            bool encounterStashStillInFlight = HasLiveEncounterChoicesToStash(bm) || HasAnyActiveEncounterStashTimeline(bm);

            var lookup = Data.CardAndSkillLookup;
            if (lookup?.CardControllerDictionary == null) return;

            int recovered = 0;
            foreach (var kv in lookup.CardControllerDictionary)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                if (ctrl.boardSection != BazaarBoard.ESections.Opponent) continue;

                if (ctrl is EncounterController ec)
                {
                    // 在途动画（含 GenerateNonCombatVFX）尚未超时前不介入 EncounterController，避免抢跑打断入场动画
                    if (!allowTimeoutForceRecover && encounterStashStillInFlight)
                        continue;

                    if (EnsureEncounterCardVisuallyRestored(bm, ec, allowForceStopTimelines: allowTimeoutForceRecover))
                    {
                        recovered++;
                    }
                    continue;
                }

                // 触类旁通容错：若 HideStorageItems 因单卡销毁中途抛异常中断，补齐其余存活对手区卡（商店/技能/奖励/战利品）可见性
                if (!ctrl.gameObject.activeSelf)
                {
                    ctrl.gameObject.SetActive(true);
                    recovered++;
                }

                if (ctrl is RewardController rc)
                {
                    Transform authSock = ResolveAuthoritativeSocketTransform(rc);
                    if (IsUnityObjectAlive(authSock))
                    {
                        EnsureSocketAnchorActiveAndMounted(bm, authSock);
                    }
                    if (EnsureRewardCardVisuallyRestored(rc))
                    {
                        recovered++;
                    }
                }
                else
                {
                    bool colliderDisabled = ctrl.BoxCollider != null && !ctrl.BoxCollider.enabled;
                    if (!ctrl.IsCardVisible || colliderDisabled)
                    {
                        if (ctrl.BoxCollider != null) ctrl.BoxCollider.enabled = true;
                        ctrl.ShowCard(true);
                        recovered++;
                    }
                }
            }

            if (recovered > 0)
            {
                RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, $"StorageCloseRecovered:{recovered}");
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[LevelUpStashGuard] 关包稳态兜底恢复 {recovered} 处隐身/缩零/失活对手或升级选项卡 (timeoutStage={allowTimeoutForceRecover})。");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] RecoverOpponentAndLevelUpCardsAfterStorageClose 异常: " + ex.Message);
        }
    }

    // ── 防线 2：SequenceProcessor 与 Data.Reset 跨重连僵尸节点/静态锁清洗 ──

    private static bool IsDestroyedSequenceZombie(NodeSequenceDataModel model)
    {
        if (model == null || !model.IsSpawned) return false;
        // 精确区分：Unity 伪 null（托管对象非 null 但底层 MonoBehaviour 已随旧场景销毁）为确定僵尸；
        // 真 null（ReferenceEquals == true）可能是正在 await CreateNodeSequenceComponent() 的合法在途序列。
        var comp = model.SpawnedNodeSequenceComponent;
        return !object.ReferenceEquals(comp, null) && comp == null;
    }

    private static void ResetNodeSequenceModelSafe(NodeSequenceDataModel model)
    {
        if (model == null) return;
        try
        {
            var comp = model.SpawnedNodeSequenceComponent;
            if (!object.ReferenceEquals(comp, null) && comp != null)
            {
                // BUG-WFL8 防御加固：原版 NodeSequenceComponent.ReturnToPool() 遇 CanvasHiderComponent 时会以 setActive=true 入池
                // 且不停止 PlayableDirector / 不关闭 vfxRoot；归池前先静默停播并关闭 EncounterPickerMapController 视觉，杜绝脏对象入池复燃。
                try
                {
                    var pickerComp = comp.GetComponent<EncounterPickerMapController>()
                        ?? comp.GetComponentInChildren<EncounterPickerMapController>(includeInactive: true);
                    if (IsUnityObjectAlive(pickerComp))
                    {
                        ForceCompleteSingleEncounterPicker(pickerComp, "ResetNodeSequenceModelSafe", resetStaticFlags: false);
                    }
                }
                catch { }

                try { comp.NodeSequence?.ReturnToPool(); } catch { }
            }

            if (_lsuNodeModelResetSpawnStateMethod != null)
            {
                _lsuNodeModelResetSpawnStateMethod.Invoke(model, null);
                try { _lsuNodeModelDisableBehavioursMethod?.Invoke(model, null); } catch { }
                return;
            }

            model.ResetRuntimeData();
        }
        catch { }
    }

    private static void SequenceProcessorAddNodeModelPrefix(SequenceProcessor __instance, NodeSequenceDataModel __0)
    {
        try
        {
            if (__instance == null || __0 == null) return;
            if (!IsDestroyedSequenceZombie(__0)) return;

            if (_lsuSeqProcNodeModelsField?.GetValue(__instance) is IList nodes && nodes.Contains(__0))
            {
                nodes.Remove(__0);
            }

            ResetNodeSequenceModelSafe(__0);
            RecordCompatHackHit("Bug9-Seq", ref _levelUpStashGuardRecoveredCount, "ZombieNodeResetOnAdd:" + __0.name);
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[LevelUpStashGuard] 清理 SequenceProcessor 僵尸节点 '{__0.name}'（IsSpawned=true 但组件已随旧场景销毁），解除跨重连翻牌/过场永久锁死！");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] SequenceProcessorAddNodeModelPrefix 异常: " + ex.Message);
        }
    }

    private static void SequenceProcessorTryCompleteAndPoolPrefix(SequenceProcessor __instance)
    {
        try
        {
            if (__instance == null) return;
            PurgeZombieSequenceNodes(__instance, includeAllNonPersistent: false, reason: "SceneUnloadPool");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] SequenceProcessorTryCompleteAndPoolPrefix 异常: " + ex.Message);
        }
    }

    private static void DataResetLevelUpAndSequencePostfix()
    {
        try
        {
            ClearLevelUpStashGuardCaches();

            // 1. 修复 Data.ResetStash() 漏复位 IsStorageEnabled = true
            if (!Data.IsStorageEnabled)
            {
                Data.EnableStorage(enable: true);
                RecordCompatHackHit("Bug9-Seq", ref _levelUpStashGuardRecoveredCount, "ResetIsStorageEnabled");
            }

            // 2. 复位 EncounterPickerMapController 跨局静态锁
            try
            {
                if (_lsuPickerSetAnimCompleteMethod != null)
                    _lsuPickerSetAnimCompleteMethod.Invoke(null, new object[] { true });
                else
                    _lsuPickerAnimCompleteField?.SetValue(null, true);

                if (_lsuPickerSetIsExitingMethod != null)
                    _lsuPickerSetIsExitingMethod.Invoke(null, new object[] { false });
                else
                    _lsuPickerIsExitingField?.SetValue(null, false);
            }
            catch { }

            // 3. 清理 VisualSequenceGate 中随旧场景销毁的失活 activator
            if (Data.VisualSequenceGate is VisualSequenceGate gate &&
                _lsuGateActivatorsField?.GetValue(gate) is IList activators &&
                activators.Count > 0)
            {
                int pruned = 0;
                for (int i = activators.Count - 1; i >= 0; i--)
                {
                    if (!IsUnityObjectAlive(activators[i]))
                    {
                        activators.RemoveAt(i);
                        pruned++;
                    }
                }
                if (pruned > 0)
                {
                    RecordCompatHackHit("Bug9-Seq", ref _levelUpStashGuardRecoveredCount, $"PrunedDeadGateActivators:{pruned}");
                }
            }

            // 4. 清理 SequenceProcessor 中残留的非跨场景节点（仅保留带 StayOpenOnSceneLoadSequenceDetail 的全局弹窗）
            if (Data.SequenceProcessor is SequenceProcessor sp)
            {
                PurgeZombieSequenceNodes(sp, includeAllNonPersistent: true, reason: "Data.Reset");
            }

            // 5. BUG-SUR7：切局/重连重置后同步对齐残留 ExperienceBarController.s_currentXP，防止脏静态经验跨局锁包
            ClientLifecycleTruth.TrySyncStaleExperienceBarIfIdle("Data.Reset", forceUpdateUi: false);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] DataResetLevelUpAndSequencePostfix 异常: " + ex.Message);
        }
    }

    private static int PurgeZombieSequenceNodes(SequenceProcessor sp, bool includeAllNonPersistent, string reason)
    {
        if (sp == null || _lsuSeqProcNodeModelsField?.GetValue(sp) is not IList nodes || nodes.Count == 0)
            return 0;

        int purged = 0;
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i] is not NodeSequenceDataModel model || model == null)
            {
                nodes.RemoveAt(i);
                purged++;
                continue;
            }

            bool isZombie = IsDestroyedSequenceZombie(model);
            bool isNonPersistentAtRunBoundary = includeAllNonPersistent
                && model.GetSequenceDetail<StayOpenOnSceneLoadSequenceDetail>() == null;

            if (isZombie || isNonPersistentAtRunBoundary)
            {
                nodes.RemoveAt(i);
                ResetNodeSequenceModelSafe(model);
                purged++;
            }
        }

        if (purged > 0)
        {
            RecordCompatHackHit("Bug9-Seq", ref _levelUpStashGuardRecoveredCount, $"PurgedSeqNodes({reason}):{purged}");
            BazaarLauncherPlugin.Log?.LogInfo($"[LevelUpStashGuard] 已清理 {purged} 个残留视觉序列节点 ({reason})。");
        }
        // BUG-SUR7：清理序列节点尾部顺手对齐陈旧经验条，避免移走 _experienceDataModel 后遗留脏 s_currentXP 永久锁包
        ClientLifecycleTruth.TrySyncStaleExperienceBarIfIdle("PurgeZombieSequenceNodes:" + reason, forceUpdateUi: false);
        return purged;
    }

    private static void PurgeSingleZombieModelFromProcessor(NodeSequenceDataModel model)
    {
        if (model == null || !model.IsSpawned || model.SpawnedNodeSequenceComponent != null)
            return;

        if (Data.SequenceProcessor is SequenceProcessor sp &&
            _lsuSeqProcNodeModelsField?.GetValue(sp) is IList nodes)
        {
            nodes.Remove(model);
        }
        ResetNodeSequenceModelSafe(model);
        ClientLifecycleTruth.TrySyncStaleExperienceBarIfIdle("PurgeSingleZombieModel:" + model.name, forceUpdateUi: false);
    }

    // ── 防线 3：LevelUpVisualController 入场防叠与重连稳态看门狗 ─────────────

    private static void LevelUpVisualStartLevelUpPrefix(LevelUpVisualController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            _lsuLastLevelUpStartRealtime = Time.unscaledTime;

            // 若进入 LevelUp 时背包已经处于打开态（例如开着包结算经验升级），立即请求系统平滑收起背包，
            // 防止新落地的升级选项卡在 Data.IsStorageOpen==true 下被 PlayStashOut(false) 孤儿化
            if (Data.IsStorageOpen && Singleton<BoardManager>.Instance != null && Singleton<BoardManager>.Instance.IsInitialized)
            {
                var bm = Singleton<BoardManager>.Instance;
                if (bm.StorageMoving)
                {
                    // 背包正处于开包动画途中，等开包动画落稳后再平滑收起，避免开/关动画互撞
                    int waitMs = Math.Max(320, (int)(bm.StorageAnimationTime * 1000f) + 120);
                    _ = Task.Delay(waitMs).ContinueWith(_ =>
                    {
                        BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
                        {
                            if (!IsUnityObjectAlive(bm) || !bm.IsInitialized || !Data.IsStorageOpen) return;
                            if (Data.CurrentState == null || Data.CurrentState.StateName != ERunState.LevelUp) return;
                            CloseStorageFromSystemSafe(bm, "AutoCloseStorageOnLevelUpStartDeferred");
                        });
                    }, TaskScheduler.Default);
                }
                else
                {
                    CloseStorageFromSystemSafe(bm, "AutoCloseStorageOnLevelUpStart");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] StartLevelUpPrefix 异常: " + ex.Message);
        }
    }

    private static void CloseStorageFromSystemSafe(BoardManager bm, string hitTag)
    {
        try
        {
            RecoverStuckIsHidingStorageIfNeeded(bm);
            SanitizeEncounterChoicesToStash(bm, allowTimedOutZombieClear: true);
            if (!Data.IsStorageEnabled) Data.EnableStorage(enable: true);
            if (_lsuBmSetStorageOpenFromSystemMethod != null)
            {
                _lsuBmSetStorageOpenFromSystemMethod.Invoke(bm, new object[] { false });
            }
            else
            {
                bm.TryToggleStorage();
            }
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, hitTag);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] CloseStorageFromSystemSafe 异常: " + ex.Message);
        }
    }

    private static void LevelUpVisualStartLevelUpPostfix(LevelUpVisualController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            ScheduleLevelUpSettleWatchdog("StartLevelUp");
        }
        catch { }
    }

    private static void TransitionInCheckReloadLevelUpPostfix(TransitionInComponent __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            if (Data.CurrentState != null && Data.CurrentState.StateName == ERunState.LevelUp)
            {
                ScheduleLevelUpSettleWatchdog("ReloadIntoLevelUp");
            }
        }
        catch { }
    }

    private static void ScheduleLevelUpSettleWatchdog(string reason)
    {
        int seq = Interlocked.Increment(ref _lsuLevelUpWatchdogSeq);
        foreach (int delayMs in new[] { 1600, 3200 })
        {
            _ = Task.Delay(delayMs).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _lsuLevelUpWatchdogSeq) != seq) return;
                BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _lsuLevelUpWatchdogSeq) != seq) return;
                    RunLevelUpSettleWatchdogOnMain($"{reason}@{delayMs}ms");
                });
            }, TaskScheduler.Default);
        }
    }

    private static void RunLevelUpSettleWatchdogOnMain(string reason)
    {
        try
        {
            if (Data.CurrentState == null || Data.CurrentState.StateName != ERunState.LevelUp) return;
            var bm = Singleton<BoardManager>.Instance;
            if (!IsUnityObjectAlive(bm) || !bm.IsInitialized) return;
            if (Data.IsStorageOpen || bm.StorageMoving) return;
            RecoverStuckIsHidingStorageIfNeeded(bm);
            if (bm.IsHidingStorageItems) return;
            if (Data.TransitionOut != null && Data.TransitionOut.IsProcessing) return;
            if (bm.IsUpdatingBoard || bm.IsRevealing) return;

            // 1. 若仍有待翻牌（手牌或升级卡）却因 SequenceProcessor 僵尸节点导致卡死未翻牌，主动解锁并直调 PlayRevealAnimations
            if (bm.HasCardsToReveal())
            {
                if (Data.SequenceProcessor is SequenceProcessor sp)
                {
                    PurgeZombieSequenceNodes(sp, includeAllNonPersistent: false, reason: "LevelUpWatchdog");
                }
                if (Data.TransitionIn is TransitionInComponent ti)
                {
                    PurgeSingleZombieModelFromProcessor(_lsuTiCardRevealDataModelField?.GetValue(ti) as NodeSequenceDataModel);
                    PurgeSingleZombieModelFromProcessor(_lsuTiPlayerCarpetDataModelField?.GetValue(ti) as NodeSequenceDataModel);
                }

                _ = bm.PlayRevealAnimations();
                RecordCompatHackHit("Bug9-LevelUp", ref _levelUpStashGuardRecoveredCount, "WatchdogForceReveal:" + reason);
                BazaarLauncherPlugin.Log?.LogWarning($"[LevelUpStashGuard] LevelUp 稳态看门狗检测到待翻牌队列停滞，已主动补调 PlayRevealAnimations ({reason})。");
                return;
            }

            // 2. 巡检玩家 Hand 物品与无主升级选项卡，执行真视觉恢复（同步复位 localScale / 父节点 / mapOffset / Timeline）
            // 若刚自动收包且仍处于 3.5s 合法在途动画/VFX 宽限期，跳过介入 EncounterController，避免 1.6s 提前拆锁
            bool hasLiveStashLock = HasLiveEncounterChoicesToStash(bm) || HasAnyActiveEncounterStashTimeline(bm);
            if (hasLiveStashLock && _lsuLastToggleStorageRealtime < 0f)
            {
                _lsuLastToggleStorageRealtime = Time.unscaledTime;
            }
            bool withinStashGrace = hasLiveStashLock
                && (Time.unscaledTime - _lsuLastToggleStorageRealtime) < ZombieStashLockTimeoutSec;

            var lookup = Data.CardAndSkillLookup;
            if (lookup?.CardControllerDictionary == null) return;

            int recovered = 0;
            foreach (var kv in lookup.CardControllerDictionary)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                if (ctrl.boardSection != BazaarBoard.ESections.Opponent && ctrl.boardSection != BazaarBoard.ESections.Player)
                    continue;

                if (ctrl is EncounterController ec)
                {
                    if (withinStashGrace)
                        continue;

                    if (EnsureEncounterCardVisuallyRestored(bm, ec, allowForceStopTimelines: !withinStashGrace))
                    {
                        recovered++;
                    }
                    continue;
                }

                if (!ctrl.gameObject.activeSelf)
                {
                    ctrl.gameObject.SetActive(true);
                    recovered++;
                }

                if (ctrl is RewardController rc)
                {
                    Transform authSock = ResolveAuthoritativeSocketTransform(rc);
                    if (IsUnityObjectAlive(authSock))
                    {
                        EnsureSocketAnchorActiveAndMounted(bm, authSock);
                    }
                    if (EnsureRewardCardVisuallyRestored(rc))
                    {
                        recovered++;
                    }
                }
                else if (!ctrl.IsCardVisible)
                {
                    if (ctrl.BoxCollider != null) ctrl.BoxCollider.enabled = true;
                    ctrl.ShowCard(true);
                    recovered++;
                }
            }

            if (recovered > 0)
            {
                RecordCompatHackHit("Bug9-LevelUp", ref _levelUpStashGuardRecoveredCount, $"WatchdogVisibleRecovered:{recovered}");
                BazaarLauncherPlugin.Log?.LogWarning($"[LevelUpStashGuard] LevelUp 稳态看门狗恢复 {recovered} 张隐身手牌/升级卡 ({reason})。");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] RunLevelUpSettleWatchdogOnMain 异常: " + ex.Message);
        }
    }
}
