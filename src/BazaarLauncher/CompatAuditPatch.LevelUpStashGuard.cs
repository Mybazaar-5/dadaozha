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
/// Bug 9 专项防护（离店 +1 XP 触发升级与按背包动画并发互锁 + 小退重连跨局静态残留死锁）：
///   1. 阻断离店清场 / 经验球飞入 / 升级入场动画期间打开背包（仅拦开包、永不拦关包），避免双动画相撞把新发升级卡孤儿化；
///   2. 清理 BoardManager.EncounterChoicesToStash 中的销毁/卡死残留，解除 ToggleStorage() L2596 永久锁死，并在关包后兜底恢复隐身/失活的 EncounterController 与 RewardController；
///   3. 清理 Data.SequenceProcessor 中因场景卸载导致 SpawnedNodeSequenceComponent==null 而卡在 TryPool()==false 的僵尸节点，并在 Data.Reset() 复位 IsStorageEnabled / VisualSequenceGate / EncounterPickerMapController 静态锁，彻底根治「小退不行」；
///   4. 为进入或重连至 LevelUpState 挂载轻量稳态翻牌与显形看门狗，确保手牌与全部升级选项必然可见可点。
/// </summary>
internal static partial class CompatAuditPatch
{
    private static FieldInfo _lsuBmEncounterChoicesToStashField;
    private static MethodInfo _lsuBmSetStorageOpenFromSystemMethod;
    private static FieldInfo _lsuSeqProcNodeModelsField;
    private static FieldInfo _lsuGateActivatorsField;
    private static FieldInfo _lsuPickerAnimCompleteField;
    private static FieldInfo _lsuPickerIsExitingField;
    private static MethodInfo _lsuPickerSetAnimCompleteMethod;
    private static MethodInfo _lsuPickerSetIsExitingMethod;
    private static FieldInfo _lsuEcStashInTimelineField;
    private static FieldInfo _lsuEcStashOutTimelineField;
    private static FieldInfo _lsuTiCardRevealDataModelField;
    private static FieldInfo _lsuTiPlayerCarpetDataModelField;
    private static MethodInfo _lsuNodeModelResetSpawnStateMethod;
    private static MethodInfo _lsuNodeModelDisableBehavioursMethod;

    private static float _lsuLastLevelUpStartRealtime = -999f;
    private static float _lsuStorageMovingObservedSince = -1f;
    private static int _lsuStashCloseSweepSeq;
    private static int _lsuLevelUpWatchdogSeq;
    private static readonly HashSet<string> _lsuGuardLogOnce = new(StringComparer.Ordinal);
    private static readonly object _lsuGuardLogSync = new();

    private static void ClearLevelUpStashGuardCaches()
    {
        _lsuLastLevelUpStartRealtime = -999f;
        _lsuStorageMovingObservedSince = -1f;
        Interlocked.Increment(ref _lsuStashCloseSweepSeq);
        Interlocked.Increment(ref _lsuLevelUpWatchdogSeq);
    }

    private static void PatchLevelUpStashAndSequenceResilienceGuards(SafeHarmonyPatcher patcher)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        try
        {
            // 1. BoardManager：储物箱开关竞态防线 + 残留锁清理 + 关包恢复
            var bmType = typeof(BoardManager);
            _lsuBmEncounterChoicesToStashField = bmType.GetField("EncounterChoicesToStash", anyInst);
            _lsuBmSetStorageOpenFromSystemMethod = AccessTools.Method(bmType, "SetStorageOpenFromSystemAsync", new[] { typeof(bool) });

            var tryToggleStorage = AccessTools.Method(bmType, "TryToggleStorage", Type.EmptyTypes);
            if (tryToggleStorage != null)
            {
                patcher.TryPatchMethod(
                    tryToggleStorage,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpStashTryToggleStoragePrefix)),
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

            // EncounterController 储物箱时间线字段缓存（判断条目是否真正在播放动画）
            var ecType = typeof(EncounterController);
            _lsuEcStashInTimelineField = ecType.GetField("_stashInTimeline", anyInst);
            _lsuEcStashOutTimelineField = ecType.GetField("_stashOutTimeline", anyInst);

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

    // ── 防线 1：BoardManager.TryToggleStorage / ToggleStorage ────────────────

    private static bool LevelUpStashTryToggleStoragePrefix(BoardManager __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;

            bool isOpen = Data.IsStorageOpen;
            if (!isOpen)
            {
                // 仅在玩家试图「打开」背包时拦截离店/经验/升级入场并发窗口，杜绝双动画正面相撞
                if (ShouldBlockOpeningStorageNow(__instance, out string blockReason))
                {
                    RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "BlockOpen:" + blockReason);
                    LogLevelUpStashGuardOnce(
                        "blockOpen:" + blockReason,
                        $"[LevelUpStashGuard] 已拦截过场/升级入场窗口打开背包 (reason={blockReason})，避免与升级动画并发锁死。");
                    return false;
                }

                SanitizeEncounterChoicesToStash(__instance, forceClearIfIdle: true);
            }
            else
            {
                // 背包已打开时必须保证永远能关上：修复 IsStorageEnabled 遗留 false、StorageMoving 超时卡死与 EncounterChoicesToStash 残留
                if (!Data.IsStorageEnabled)
                {
                    Data.EnableStorage(enable: true);
                    RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, "ReenableStorageToClose");
                }

                RecoverStuckStorageMovingIfNeeded(__instance);
                SanitizeEncounterChoicesToStash(__instance, forceClearIfIdle: true);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] TryToggleStoragePrefix 异常: " + ex.Message);
        }
        return true;
    }

    private static void LevelUpStashToggleStoragePrefix(BoardManager __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            __state = Data.IsStorageOpen;

            if (__state && !Data.IsStorageEnabled)
            {
                Data.EnableStorage(enable: true);
            }
            SanitizeEncounterChoicesToStash(__instance, forceClearIfIdle: true);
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

            // __state == true 表示本次是由开包转为关包（且 Data.IsStorageOpen 已切回 false）
            if (__state && !Data.IsStorageOpen)
            {
                int delayMs = Math.Max(450, (int)(__instance.StorageAnimationTime * 1000f) + 450);
                int seq = Interlocked.Increment(ref _lsuStashCloseSweepSeq);
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _lsuStashCloseSweepSeq) != seq) return;
                    BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
                    {
                        if (Volatile.Read(ref _lsuStashCloseSweepSeq) != seq) return;
                        RecoverOpponentAndLevelUpCardsAfterStorageClose(__instance);
                    });
                }, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[LevelUpStashGuard] ToggleStoragePostfix 异常: " + ex.Message);
        }
    }

    private static bool ShouldBlockOpeningStorageNow(BoardManager bm, out string reason)
    {
        reason = string.Empty;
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
        if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval())
        {
            reason = "CardsPendingRemoval";
            return true;
        }
        try
        {
            if (ExperienceBarController.HasPendingExperience())
            {
                reason = "PendingExperience";
                return true;
            }
        }
        catch { }

        if (bm.HasCardsToReveal())
        {
            reason = "HasCardsToReveal";
            return true;
        }

        // 升级横幅入场动画前 1.1s 禁止开包，稳态后允许正常开关背包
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

    private static void SanitizeEncounterChoicesToStash(BoardManager bm, bool forceClearIfIdle)
    {
        if (_lsuBmEncounterChoicesToStashField?.GetValue(bm) is not IList list || list.Count == 0)
            return;

        int removed = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            object item = list[i];
            if (item is not GameObject go || go == null || !go.activeInHierarchy)
            {
                list.RemoveAt(i);
                removed++;
                continue;
            }

            if (forceClearIfIdle && !IsEncounterStashTimelineActivelyPlaying(go))
            {
                list.RemoveAt(i);
                removed++;
            }
        }

        if (removed > 0)
        {
            RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, $"PrunedEncounterChoicesToStash:{removed}");
        }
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
            var stateProp = directorObj.GetType().GetProperty("state", BindingFlags.Public | BindingFlags.Instance);
            object stateVal = stateProp?.GetValue(directorObj, null);
            return stateVal != null && string.Equals(stateVal.ToString(), "Playing", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void RecoverOpponentAndLevelUpCardsAfterStorageClose(BoardManager bm)
    {
        try
        {
            if (!IsUnityObjectAlive(bm) || Data.IsStorageOpen || bm.StorageMoving || bm.IsRevealing) return;
            SanitizeEncounterChoicesToStash(bm, forceClearIfIdle: true);

            var lookup = Data.CardAndSkillLookup;
            if (lookup?.CardControllerDictionary == null) return;

            int recovered = 0;
            foreach (var kv in lookup.CardControllerDictionary)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                if (ctrl.boardSection != BazaarBoard.ESections.Opponent) continue;

                // 恢复被 HideOpponentItems SetActive(false) 停用但漏恢复的对手区 / 升级区卡
                if (!ctrl.gameObject.activeSelf)
                {
                    ctrl.gameObject.SetActive(true);
                    recovered++;
                }

                if (ctrl is EncounterController ec)
                {
                    bool colliderDisabled = ec.BoxCollider != null && !ec.BoxCollider.enabled;
                    if (!ec.IsCardVisible || colliderDisabled)
                    {
                        if (ec.BoxCollider != null) ec.BoxCollider.enabled = true;
                        ec.ShowCard(true);
                        bm.TryRemoveFromEncounterChoicesList(ec.gameObject);
                        recovered++;
                    }
                }
                else if (ctrl is RewardController rc)
                {
                    if (!rc.IsCardVisible)
                    {
                        if (rc.BoxCollider != null) rc.BoxCollider.enabled = true;
                        rc.ShowCard(true);
                        _ = rc.PlaySpawnAnimation();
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
                RecordCompatHackHit("Bug9-Stash", ref _levelUpStashGuardRecoveredCount, $"StorageCloseRecovered:{recovered}");
                BazaarLauncherPlugin.Log?.LogInfo($"[LevelUpStashGuard] 关包后兜底恢复 {recovered} 处隐身/失活对手或升级选项卡。");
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
            SanitizeEncounterChoicesToStash(bm, forceClearIfIdle: true);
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

            // 2. 巡检玩家 Hand 物品与无主升级选项卡，恢复任何被 HideOpponentItems / PlayStashOut 误隐身或停用的控制器
            var lookup = Data.CardAndSkillLookup;
            if (lookup?.CardControllerDictionary == null) return;

            int recovered = 0;
            foreach (var kv in lookup.CardControllerDictionary)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                if (ctrl.boardSection != BazaarBoard.ESections.Opponent && ctrl.boardSection != BazaarBoard.ESections.Player)
                    continue;

                if (!ctrl.gameObject.activeSelf)
                {
                    ctrl.gameObject.SetActive(true);
                    recovered++;
                }

                if (ctrl is EncounterController ec)
                {
                    if (!ec.IsCardVisible || (ec.BoxCollider != null && !ec.BoxCollider.enabled))
                    {
                        if (ec.BoxCollider != null) ec.BoxCollider.enabled = true;
                        ec.ShowCard(true);
                        bm.TryRemoveFromEncounterChoicesList(ec.gameObject);
                        recovered++;
                    }
                }
                else if (ctrl is RewardController rc)
                {
                    if (!rc.IsCardVisible)
                    {
                        if (rc.BoxCollider != null) rc.BoxCollider.enabled = true;
                        rc.ShowCard(true);
                        _ = rc.PlaySpawnAnimation();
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
