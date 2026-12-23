using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BazaarBattleService.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarLauncher.Core;
using HarmonyLib;
using TheBazaar;
using TheBazaar.Game.CardFrames;
using TheBazaar.SequenceFramework;
using TheBazaar.SequenceFramework.VisualSequences;
using TheBazaar.UI.EncounterPicker;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using Behaviour = UnityEngine.Behaviour;
using MainThreadDispatcher = BazaarLauncher.Core.MainThreadDispatcher;

namespace BazaarLauncher;

/// <summary>
/// Wave 5 客户端稳定性根治补丁（全部方法/字段签名已严格核对 docs/recon 官方反编译源码）：
///   - P1-14 (RC-PEDESTAL-HAND-VISIBILITY-STRANDED)：BaseCardRevealAnimationDriver.Play Finalizer 及切入 Pedestal/Encounter/Choice 稳态点补调手牌 ShowCard(true)；
///   - P2-06 (RC-CLIENT-REVEAL-QUEUE-RACE)：WaitForCardDealVFX / ItemBoardAnimationController.FromBothSections / Play 跨 await 列表快照与空判保护；
///   - P2-07 (RC-CLIENT-REVEAL-DOUBLE-VFX-FACEDOWN)：翻牌动画收尾/Finalizer 恢复丢失的 runtimeAnimatorController、强置 CardFaceUpParam=true 与 Rig 旋转归正；
///   - P2-08 (RC-CLIENT-SCENE-UNLOAD-ASYNC-VOID-NRE)：7 处退场/切场景后 async void 与动画回调轻量存活与 Data.Run!=null 空保护；
///   - P2-09 (RC-UPGRADE-FUSE-ANIM-UNINTERRUPTED-COMBAT)：CombatState/PVPCombatState.OnEnter 兜底销毁活跃 CardFusionAnimationDriver 并归位巨型升级展示卡；
///   - P2-11 (RC-DRIVER-CLOSED-STASH-MOVE-INACTIVE)：BoardManager.HandleCardMoved Postfix 目标 Player(Hand) 兜底强置 SetActive(true) + ShowCard(true)；
///   - P3-05 (RC-PORTRAIT-FAST-EXIT-RACE)：EncounterState 进场及延迟 ClearPortrait 误删后兜底补调 EnsureCurrentEncounterPortraitAsync()。
/// </summary>
internal static partial class CompatAuditPatch
{
    // ── 诊断计数（供 GetSuppressedStats 输出与回归核验）──
    private static int _w5HandVisibilityRecoveredCount;
    private static int _w5SelectionVisibilityRecoveredCount;
    private static int _w5ChoiceLayoutNormalizedCount;
    private static int _w5PvpPortraitAnchorFixedCount;
    private static int _w5RevealQueueSnapshotCount;
    private static int _w5RevealFaceUpRestoredCount;
    private static int _w5SceneUnloadNreGuardedCount;
    private static int _w5FusionAbortedOnCombatCount;
    private static int _w5MovedHandReactivatedCount;
    private static int _w5MovedClosedStashHiddenCount;
    private static int _w5EncounterPortraitRecoveredCount;

    // ── 跨帧序列号与缓存（切局/切场景统一清理）──
    private static int _w5HandVisibilitySweepSeq;
    private static int _w5PostRevealVerifySeq;
    private static int _w5EncounterPortraitSeq;
    private static int _w5PvpPortraitCheckSeq;
    private static bool _w5NormalizingChoiceSockets;
    private static float _w5LastForceRevealRetryRealtime = -999f;
    private static volatile bool _w5RecoveringEncounterPortrait;
    private static readonly object _w5AnimatorCacheLock = new();
    private static readonly Dictionary<int, object> _w5SavedRuntimeAnimators = new();

    // ── 翻牌 / 动画 / 融合驱动反射缓存 ──
    private static FieldInfo _w5RevealPlayableGraphField;
    private static FieldInfo _w5RevealAnimatorCacheField;
    private static FieldInfo _w5BaseAnimCardsForRevealField;
    private static FieldInfo _w5CardCtrlBoardSectionField;
    private static Func<object, int> _w5CardCtrlGetBoardSectionIntDelegate;
    private static int _w5PlayerBoardSectionIntValue = int.MinValue;
    private static int _w5StorageBoardSectionIntValue = int.MinValue;
    private static PropertyInfo _w5CardCtrlRigProp;
    private static MethodInfo _w5CardCtrlSetArtLayerDefaultMethod;
    private static MethodInfo _w5CardCtrlRestoreArtLayerMethod;
    private static FieldInfo _w5CardCtrlParentAnchorField;
    private static FieldInfo _w5CardCtrlMoveSequenceField;
    private static FieldInfo _w5CardCtrlMovementEnabledField;
    private static PropertyInfo _w5CardCtrlHasVisualProxyProp;
    private static FieldInfo _w5IvcCardFrameAnchorField;
    private static FieldInfo _w5IvcCardIllustrationRendererField;
    private static FieldInfo _w5IvcCurrentFrameField;
    private static FieldInfo _w5IvcCurrentBackField;
    private static FieldInfo _w5IvcBackVisibleField;
    private static FieldInfo _w5BmCarpetLengthField;
    private static FieldInfo _w5BmOpponentItemSocketsField;
    private static bool _w5NormalizingEvenlySpacedSockets;
    private static int _w5ShelfLayoutNormalizedCount;
    private static FieldInfo _w5SkillRevealCompleteField;
    private static FieldInfo _w5SkillCurrentFrameField;
    private static FieldInfo _w5RewardIconRendererField;
    private static FieldInfo _w5RewardWasPurchasedField;
    private static FieldInfo _w5RewardHideCompleteField;
    private static MethodInfo _w5RewardOnSpawnCompleteMethod;
    private static MethodInfo _w5RewardRegisterAnimBehavMethod;
    private static MethodInfo _w5RewardUnregisterAnimBehavMethod;
    private static FieldInfo _w5EcPortraitRendererField;
    private static FieldInfo _w5EcAnimatedPortraitInstanceField;
    private static readonly int _w5RewardAnimIsVisibleHash = Animator.StringToHash("isVisible");
    private static readonly int _w5RewardAnimIsHoveringHash = Animator.StringToHash("isHovering");
    private static readonly int _w5RewardAnimSelectedHash = Animator.StringToHash("selected");
    private static MethodInfo _w5PlayableGraphIsValidMethod;
    private static MethodInfo _w5PlayableGraphDestroyMethod;
    private static PropertyInfo _w5AnimatorRuntimeCtrlProp;

    // ── 融合驱动（P2-09）反射缓存 ──
    private static FieldInfo _w5BmFusionSelectedField;
    private static FieldInfo _w5BmFusionFusedField;
    private static FieldInfo _w5BmFusionStashField;
    private static FieldInfo _w5BmCardsForFuseField;
    private static MethodInfo _w5BmSetPlayingFusionMethod;
    private static FieldInfo _w5FusionPlayableGraphField;
    private static FieldInfo _w5FusionAnimatorCacheField;

    // ── 立绘补齐（P3-05）与 PvP 顶栏锚点（问题 #13）反射缓存 ──
    private static MethodInfo _w5BmEnsurePortraitAsyncMethod;
    private static FieldInfo _w5BmOpponentPortraitBattleField;

    // ── P2-08（7 处场景卸载异步 NRE 保护）反射缓存 ──
    private static FieldInfo _w5SchSoundManagerField;
    private static FieldInfo _w5SchCarpetUnrollField;
    private static FieldInfo _w5SchLeftEndObjField;
    private static FieldInfo _w5SchRightEndObjField;
    private static FieldInfo _w5SchIsUnrollingLeftField;
    private static FieldInfo _w5SchIsUnrollingRightField;
    private static PropertyInfo _w5SmSfxPlayerProp;
    private static FieldInfo _w5SmSfxPlayerField;
    private static MethodInfo _w5SfxPlay3Method;
    private static MethodInfo _w5SfxTriggerCue3Method;

    private static FieldInfo _w5EbdBannerTextField;
    private static FieldInfo _w5EbdVictoryBannerField;
    private static FieldInfo _w5EbdDefeatBannerField;

    private static FieldInfo _w5CarpetAnimatorField;
    private static FieldInfo _w5CarpetSoundHandlerField;

    private static FieldInfo _w5TmVfxManagerField;

    private static PropertyInfo _w5HbcPropManagerProp;

    private static FieldInfo _w5RcRevealCompleteField;
    private static PropertyInfo _w5CcCardDataProp;
    private static Func<object, object> _w5CcGetCardDataDelegate;

    private static void ClearWave5StabilityRunCaches()
    {
        Interlocked.Increment(ref _w5HandVisibilitySweepSeq);
        Interlocked.Increment(ref _w5PostRevealVerifySeq);
        Interlocked.Increment(ref _w5EncounterPortraitSeq);
        Interlocked.Increment(ref _w5PvpPortraitCheckSeq);
        _w5NormalizingChoiceSockets = false;
        _w5LastForceRevealRetryRealtime = -999f;
        _w5RecoveringEncounterPortrait = false;
        lock (_w5AnimatorCacheLock)
        {
            _w5SavedRuntimeAnimators.Clear();
        }
    }

    private static void CancelWave5Watchdogs()
    {
        Interlocked.Increment(ref _w5HandVisibilitySweepSeq);
        Interlocked.Increment(ref _w5PostRevealVerifySeq);
        Interlocked.Increment(ref _w5EncounterPortraitSeq);
        Interlocked.Increment(ref _w5PvpPortraitCheckSeq);
    }

    /// <summary>由 ApplyGameSimGroup 安装：P1-14、P2-06、P2-07、P2-08、P2-09、P2-11。</summary>
    private static void PatchWave5Stability(SafeHarmonyPatcher patcher)
    {
        try
        {
            var cardCtrlType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
            if (cardCtrlType != null)
            {
                const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _w5CardCtrlBoardSectionField = cardCtrlType.GetField("boardSection", anyInst);
                if (_w5CardCtrlBoardSectionField != null)
                {
                    _w5CardCtrlGetBoardSectionIntDelegate = GameInspector.CompileInstanceGetter<int>(cardCtrlType, "boardSection");
                    if (_w5CardCtrlBoardSectionField.FieldType.IsEnum)
                    {
                        try
                        {
                            _w5PlayerBoardSectionIntValue = Convert.ToInt32(Enum.Parse(_w5CardCtrlBoardSectionField.FieldType, "Player"));
                            _w5StorageBoardSectionIntValue = Convert.ToInt32(Enum.Parse(_w5CardCtrlBoardSectionField.FieldType, "Storage"));
                        }
                        catch { }
                    }
                }
                _w5CardCtrlRigProp = cardCtrlType.GetProperty("Rig", anyInst);
                _w5CardCtrlSetArtLayerDefaultMethod = cardCtrlType.GetMethod("SetArtLayerDefault", anyInst, null, Type.EmptyTypes, null);
                _w5CardCtrlRestoreArtLayerMethod = cardCtrlType.GetMethod("RestoreArtLayerAfterHover", anyInst, null, Type.EmptyTypes, null);
                _w5CardCtrlParentAnchorField = cardCtrlType.GetField("parentAnchor", anyInst);
                _w5CardCtrlMoveSequenceField = cardCtrlType.GetField("MoveSequence", anyInst);
                _w5CardCtrlMovementEnabledField = cardCtrlType.GetField("movementEnabled", anyInst);
                _w5CardCtrlHasVisualProxyProp = cardCtrlType.GetProperty("HasVisualProxy", anyInst);
                _w5CcCardDataProp = cardCtrlType.GetProperty("CardData", anyInst);
                _w5CcGetCardDataDelegate = GameInspector.CompileInstanceGetter<object>(cardCtrlType, "CardData");
            }

            {
                const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _w5IvcCardFrameAnchorField = typeof(ItemVisualsController).GetField("cardFrameAnchor", anyInst);
                _w5IvcCardIllustrationRendererField = typeof(ItemVisualsController).GetField("cardIllustrationRenderer", anyInst);
                _w5IvcCurrentFrameField = typeof(ItemVisualsController).GetField("currentFrame", anyInst);
                _w5IvcCurrentBackField = typeof(ItemVisualsController).GetField("currentBack", anyInst);
                _w5IvcBackVisibleField = typeof(ItemVisualsController).GetField("_backVisible", anyInst);
                _w5BmCarpetLengthField = typeof(BoardManager).GetField("_carpetLength", anyInst);
                _w5BmOpponentItemSocketsField = typeof(BoardManager).GetField("opponentItemSockets", anyInst);
                _w5SkillRevealCompleteField = typeof(SkillController).GetField("_revealComplete", anyInst);
                _w5SkillCurrentFrameField = typeof(SkillController).GetField("_currentFrame", anyInst);
                _w5RewardIconRendererField = typeof(RewardController).GetField("iconRenderer", anyInst);
                _w5RewardWasPurchasedField = typeof(RewardController).GetField("_wasPurchased", anyInst);
                _w5RewardHideCompleteField = typeof(RewardController).GetField("hideComplete", anyInst);
                _w5RewardOnSpawnCompleteMethod = typeof(RewardController).GetMethod("OnSpawnComplete", anyInst, null, new[] { typeof(string) }, null);
                _w5RewardRegisterAnimBehavMethod = typeof(RewardController).GetMethod("RegisterAnimatorBehaviours", anyInst, null, Type.EmptyTypes, null);
                _w5RewardUnregisterAnimBehavMethod = typeof(RewardController).GetMethod("UnregisterAnimatorBehaviours", anyInst, null, Type.EmptyTypes, null);
                _w5EcPortraitRendererField = typeof(EncounterController).GetField("portrait", anyInst);
                _w5EcAnimatedPortraitInstanceField = typeof(EncounterController).GetField("_currentAnimatedPortraitInstance", anyInst);
                _w5RcRevealCompleteField ??= typeof(RewardController).GetField("revealComplete", anyInst);
            }

            PatchWave5RevealQueueAndFaceUp(patcher, cardCtrlType);
            PatchWave5SceneUnloadNreGuards(patcher, cardCtrlType);
            PatchWave5CombatFusionAbort(patcher);
            PatchWave5BoardMoveAndStateGuards(patcher);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchWave5Stability: " + ex.Message);
        }
    }

    /// <summary>由 ApplyEncounterAndChallengeGroup 安装：P3-05 商人立绘快速切店竞态恢复。</summary>
    private static void PatchWave5EncounterPortraitGuard(SafeHarmonyPatcher patcher)
    {
        try
        {
            var bmType = GameInspector.FindTypeSafe("BoardManager");
            if (bmType == null) return;

            _w5BmEnsurePortraitAsyncMethod ??= AccessTools.Method(bmType, "EnsureCurrentEncounterPortraitAsync", Type.EmptyTypes);

            // 已合并至 Compat.Unified.BoardManager.OnStateChanged 单一有序入口

            var clearPortrait = AccessTools.Method(bmType, "ClearPortrait", Type.EmptyTypes);
            if (clearPortrait != null)
            {
                patcher.TryPatchMethod(
                    clearPortrait,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ClearPortraitPostfix)),
                    optional: true,
                    label: "Wave5.P3_05.BoardManager.ClearPortrait");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchWave5EncounterPortraitGuard: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  P1-14 + P2-06 + P2-07：翻牌队列快照防越界、Play Finalizer 显形兜底与翻面归正
    // ════════════════════════════════════════════════════════════════════════

    private static void PatchWave5RevealQueueAndFaceUp(SafeHarmonyPatcher patcher, Type cardCtrlType)
    {
        try
        {
            // 1. BaseCardBoardAnimationController.WaitForCardDealVFX：跨 await 拷贝列表快照防 116 次越界异常 (P2-06)
            var baseBoardAnimType = GameInspector.FindTypeSafe("TheBazaar.BaseCardBoardAnimationController");
            if (baseBoardAnimType != null)
            {
                _w5BaseAnimCardsForRevealField = baseBoardAnimType.GetField("_cardsForReveal", BindingFlags.NonPublic | BindingFlags.Instance);
                var waitDealMethod = AccessTools.Method(baseBoardAnimType, "WaitForCardDealVFX");
                // 21.1 将 WaitForCardDealVFX 返回值改为 Task<List<CardController>> 且原生已拷贝快照并依赖原始 controllers 引用做 IsStillRevealing 检测；
                // 仅在 20.x（ReturnType == typeof(Task)）挂接旧 Prefix，杜绝 21.1 InvalidCastException 与 IsStillRevealing 失配
                if (waitDealMethod != null && waitDealMethod.ReturnType == typeof(Task) && cardCtrlType != null)
                {
                    var ps = waitDealMethod.GetParameters();
                    var expectedListType = typeof(List<>).MakeGenericType(cardCtrlType);
                    if (ps.Length >= 1 && ps[0].ParameterType == expectedListType)
                    {
                        var prefixGeneric = typeof(CompatAuditPatch)
                            .GetMethod(nameof(Wave5WaitForCardDealVfxPrefixGeneric), BindingFlags.NonPublic | BindingFlags.Static)
                            ?.MakeGenericMethod(cardCtrlType);
                        if (prefixGeneric != null)
                        {
                            patcher.TryPatchMethod(
                                waitDealMethod,
                                prefix: prefixGeneric,
                                optional: true,
                                label: "Wave5.P2_06.BaseCardBoardAnimationController.WaitForCardDealVFX");
                        }
                    }
                }
            }

            // 2. ItemBoardAnimationController.FromBothSections / PlayRevealSequence / PlaySkippedRevealSequence (P2-06 + P2-07)
            var itemBoardAnimType = GameInspector.FindTypeSafe("TheBazaar.ItemBoardAnimationController");
            if (itemBoardAnimType != null)
            {
                var fromBoth = AccessTools.Method(itemBoardAnimType, "FromBothSections");
                if (fromBoth != null && cardCtrlType != null)
                {
                    var prefixGeneric = typeof(CompatAuditPatch)
                        .GetMethod(nameof(Wave5FromBothSectionsPrefixGeneric), BindingFlags.NonPublic | BindingFlags.Static)
                        ?.MakeGenericMethod(cardCtrlType);
                    if (prefixGeneric != null)
                    {
                        patcher.TryPatchMethod(
                            fromBoth,
                            prefix: prefixGeneric,
                            optional: true,
                            label: "Wave5.P2_06.ItemBoardAnimationController.FromBothSections");
                    }
                }

                var playRevealSeq = AccessTools.Method(itemBoardAnimType, "PlayRevealSequence", Type.EmptyTypes);
                if (playRevealSeq != null)
                {
                    patcher.TryPatchMethod(
                        playRevealSeq,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ItemBoardPlayRevealPrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ItemBoardPlayRevealFinalizer)),
                        prefixPriority: Priority.High,
                        optional: true,
                        label: "Wave5.P2_07.ItemBoardAnimationController.PlayRevealSequence");
                }

                var playSkipped = AccessTools.Method(itemBoardAnimType, "PlaySkippedRevealSequence", Type.EmptyTypes);
                if (playSkipped != null)
                {
                    patcher.TryPatchMethod(
                        playSkipped,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ItemBoardPlaySkippedRevealPrefix)),
                        optional: true,
                        label: "Wave5.P2_06.ItemBoardAnimationController.PlaySkippedRevealSequence");
                }
            }

            // 2b. 问题 #12：Skill / Reward / Encounter 揭示序列收尾兜底（原版 SkillBoardAnimationController 完全无 try/finally）
            var skillBoardAnimType = typeof(SkillBoardAnimationController);
            var skillPlayReveal = AccessTools.Method(skillBoardAnimType, "PlayRevealSequence", Type.EmptyTypes);
            if (skillPlayReveal != null)
            {
                patcher.TryPatchMethod(
                    skillPlayReveal,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ItemBoardPlayRevealPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5SkillBoardPlayRevealFinalizer)),
                    prefixPriority: Priority.High,
                    optional: true,
                    label: "Wave5.Issue12.SkillBoardAnimationController.PlayRevealSequence");
            }

            var rewardBoardAnimType = typeof(RewardBoardAnimationController);
            var rewardPlayReveal = AccessTools.Method(rewardBoardAnimType, "PlayRevealSequence", Type.EmptyTypes);
            if (rewardPlayReveal != null)
            {
                patcher.TryPatchMethod(
                    rewardPlayReveal,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ItemBoardPlayRevealPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RewardBoardPlayRevealFinalizer)),
                    optional: true,
                    label: "Wave5.Issue12.RewardBoardAnimationController.PlayRevealSequence");
            }

            var encounterBoardAnimType = typeof(EncounterBoardAnimationController);
            var encounterPlayReveal = AccessTools.Method(encounterBoardAnimType, "PlayRevealSequence", Type.EmptyTypes);
            if (encounterPlayReveal != null)
            {
                patcher.TryPatchMethod(
                    encounterPlayReveal,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ItemBoardPlayRevealPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5EncounterBoardPlayRevealFinalizer)),
                    optional: true,
                    label: "Wave5.Issue12.EncounterBoardAnimationController.PlayRevealSequence");
            }

            // 2c. 问题 #12 + B013：RewardController.PlaySpawnAnimation 对象池复用前彻底复位标志与 Animator 状态机并重绑 AnimatorNotifyBehaviour，
            //     防止 keepAnimatorStateOnDisable=true / Cleanup 取消残留导致 10s 卡死或跳过 OnSpawnComplete 变不可点；Postfix 配 1.8s 兜底显形
            var rewardPlaySpawn = AccessTools.Method(typeof(RewardController), nameof(RewardController.PlaySpawnAnimation), Type.EmptyTypes);
            if (rewardPlaySpawn != null)
            {
                patcher.TryPatchMethod(
                    rewardPlaySpawn,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RewardPlaySpawnPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RewardPlaySpawnPostfix)),
                    optional: true,
                    label: "Wave5.Issue12_B013.RewardController.PlaySpawnAnimation");
            }

            // 3. BaseCardRevealAnimationDriver.Play：快照保护 + 保留 runtimeAnimatorController + Finalizer 兜底翻面/归正/手牌显形 (P1-14 + P2-06 + P2-07)
            var revealDriverType = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.Animation.BaseCardRevealAnimationDriver");
            if (revealDriverType != null && cardCtrlType != null)
            {
                _w5RevealPlayableGraphField = revealDriverType.GetField("_playableGraph", BindingFlags.NonPublic | BindingFlags.Instance);
                _w5RevealAnimatorCacheField = revealDriverType.GetField("_animatorCache", BindingFlags.NonPublic | BindingFlags.Instance);

                var expectedListType = typeof(List<>).MakeGenericType(cardCtrlType);
                var playMethod = AccessTools.Method(revealDriverType, "Play", new[] { expectedListType, typeof(bool), typeof(bool) })
                    ?? AccessTools.Method(revealDriverType, "Play");
                if (playMethod != null)
                {
                    var ps = playMethod.GetParameters();
                    if (ps.Length >= 1 && ps[0].ParameterType == expectedListType)
                    {
                        var prefixGeneric = typeof(CompatAuditPatch)
                            .GetMethod(nameof(Wave5RevealDriverPlayPrefixGeneric), BindingFlags.NonPublic | BindingFlags.Static)
                            ?.MakeGenericMethod(cardCtrlType);
                        if (prefixGeneric != null)
                        {
                            patcher.TryPatchMethod(
                                playMethod,
                                prefix: prefixGeneric,
                                finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RevealDriverPlayFinalizer)),
                                optional: true,
                                label: "Wave5.P1_14_P2_07.BaseCardRevealAnimationDriver.Play");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchWave5RevealQueueAndFaceUp: " + ex.Message);
        }
    }

    /// <summary>P2-06：跨 await 前将 _cardsForReveal 拷贝为独立活对象快照，彻底消除 RemoveCardFromAnimationQueues 原地删表导致的越界异常。</summary>
    private static bool Wave5WaitForCardDealVfxPrefixGeneric<TCardCtrl>(ref List<TCardCtrl> controllers, ref Task __result)
    {
        try
        {
            if (controllers == null || controllers.Count == 0)
            {
                __result = Task.CompletedTask;
                return false;
            }

            var snapshot = new List<TCardCtrl>(controllers.Count);
            for (int i = 0; i < controllers.Count; i++)
            {
                var c = controllers[i];
                if (IsUnityObjectAlive(c))
                {
                    snapshot.Add(c);
                }
            }

            if (snapshot.Count == 0)
            {
                __result = Task.CompletedTask;
                return false;
            }

            controllers = snapshot;
            Interlocked.Increment(ref _w5RevealQueueSnapshotCount);
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>P2-06：空列表/单元素/含已销毁元素的 FromBothSections 安全判空，杜绝访问 cardControllers[0] 抛 ArgumentOutOfRangeException。</summary>
    private static bool Wave5FromBothSectionsPrefixGeneric<TCardCtrl>(List<TCardCtrl> cardControllers, ref bool __result)
    {
        try
        {
            if (cardControllers == null || cardControllers.Count <= 1)
            {
                __result = false;
                return false;
            }

            object firstSection = null;
            bool hasFirst = false;
            for (int i = 0; i < cardControllers.Count; i++)
            {
                var ctrl = cardControllers[i];
                if (!IsUnityObjectAlive(ctrl)) continue;

                object sec = _w5CardCtrlBoardSectionField != null
                    ? _w5CardCtrlBoardSectionField.GetValue(ctrl)
                    : GameInspector.GetMember(ctrl, "boardSection");
                if (!hasFirst)
                {
                    firstSection = sec;
                    hasFirst = true;
                }
                else if (!Equals(firstSection, sec))
                {
                    __result = true;
                    return false;
                }
            }

            __result = false;
            return false;
        }
        catch
        {
            __result = false;
            return false;
        }
    }

    private static bool Wave5ItemBoardPlayRevealPrefix(object __instance, ref Task __result, out List<object> __state)
    {
        __state = null;
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                __result = Task.CompletedTask;
                return false;
            }

            if (_w5BaseAnimCardsForRevealField?.GetValue(__instance) is IList revealList)
            {
                var snap = new List<object>(revealList.Count);
                for (int i = revealList.Count - 1; i >= 0; i--)
                {
                    var item = revealList[i];
                    if (!IsUnityObjectAlive(item))
                    {
                        revealList.RemoveAt(i);
                        continue;
                    }
                    snap.Add(item);
                    CaptureCardRuntimeAnimatorController(item);
                }

                if (snap.Count == 0)
                {
                    __result = Task.CompletedTask;
                    return false;
                }

                __state = snap;
            }
        }
        catch { }
        return true;
    }

    private static Exception Wave5ItemBoardPlayRevealFinalizer(List<object> __state, Exception __exception, ref Task __result)
    {
        try
        {
            if (__state == null || __state.Count == 0)
                return __exception;

            if (__exception != null || __result == null || __result.IsCompleted)
            {
                MainThreadDispatcher.Enqueue(() => EnsureRevealedCardsFaceUpAndUprightOnMain(__state, "ItemBoardAnimationController.PlayRevealSequence:Sync"));
                return __exception;
            }

            __result = WrapItemBoardPlayRevealTask(__result, __state);
        }
        catch { }
        return __exception;
    }

    private static async Task WrapItemBoardPlayRevealTask(Task inner, List<object> snapshotCards)
    {
        try
        {
            await inner;
        }
        finally
        {
            MainThreadDispatcher.Enqueue(() => EnsureRevealedCardsFaceUpAndUprightOnMain(snapshotCards, "ItemBoardAnimationController.PlayRevealSequence:Async"));
        }
    }

    private static Exception Wave5SkillBoardPlayRevealFinalizer(List<object> __state, Exception __exception, ref Task __result)
        => HandleGenericBoardPlayRevealFinalizer(__state, __exception, ref __result, "SkillBoardAnimationController.PlayRevealSequence");

    private static Exception Wave5RewardBoardPlayRevealFinalizer(List<object> __state, Exception __exception, ref Task __result)
        => HandleGenericBoardPlayRevealFinalizer(__state, __exception, ref __result, "RewardBoardAnimationController.PlayRevealSequence");

    private static Exception Wave5EncounterBoardPlayRevealFinalizer(List<object> __state, Exception __exception, ref Task __result)
        => HandleGenericBoardPlayRevealFinalizer(__state, __exception, ref __result, "EncounterBoardAnimationController.PlayRevealSequence");

    private static Exception HandleGenericBoardPlayRevealFinalizer(List<object> snapshotCards, Exception exception, ref Task result, string tag)
    {
        try
        {
            if (snapshotCards == null || snapshotCards.Count == 0)
                return exception;

            if (exception != null || result == null || result.IsCompleted)
            {
                MainThreadDispatcher.Enqueue(() => EnsureRevealedCardsFaceUpAndUprightOnMain(snapshotCards, tag + ":Sync"));
                return exception;
            }

            result = WrapGenericBoardPlayRevealTask(result, snapshotCards, tag);
        }
        catch { }
        return exception;
    }

    private static async Task WrapGenericBoardPlayRevealTask(Task inner, List<object> snapshotCards, string tag)
    {
        try
        {
            await inner;
        }
        finally
        {
            MainThreadDispatcher.Enqueue(() => EnsureRevealedCardsFaceUpAndUprightOnMain(snapshotCards, tag + ":Async"));
        }
    }

    private static void Wave5RewardPlaySpawnPrefix(RewardController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            // 若已处于无卡数据的退场态，不干扰已触发购买的回收流程；若持有新 CardData，则属于对象池复用新发牌，必须清空前一次残留状态
            if (__instance.CardData == null && _w5RewardWasPurchasedField?.GetValue(__instance) is bool purchased && purchased)
                return;

            try { _w5RewardWasPurchasedField?.SetValue(__instance, false); } catch { }
            try { _w5RcRevealCompleteField?.SetValue(__instance, false); } catch { }
            try { _w5RewardHideCompleteField?.SetValue(__instance, false); } catch { }

            var anim = __instance.Animator;
            if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null)
            {
                anim.ResetTrigger(_w5RewardAnimSelectedHash);
                anim.SetBool(_w5RewardAnimIsHoveringHash, false);
                anim.SetBool(_w5RewardAnimIsVisibleHash, false);
                // B013：keepAnimatorStateOnDisable=true 会把前一次 Selected/Despawn 态带入二次复用，
                // 必须先注销旧行为监听 -> Rebind()+Update(0f) 复位至 Entry -> 重新注册 AnimatorNotifyBehaviour，
                // 保证随后原版 SetBool("isVisible", true) 必触发 Spawn_Complete 回调（同时保留 Setup 的 keepAnimatorStateOnDisable=true 防开背包隐藏）。
                try { _w5RewardUnregisterAnimBehavMethod?.Invoke(__instance, null); } catch { }
                anim.Rebind();
                anim.Update(0f);
                try { _w5RewardRegisterAnimBehavMethod?.Invoke(__instance, null); } catch { }
            }
        }
        catch { }
    }

    private static void Wave5RewardPlaySpawnPostfix(RewardController __instance, ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || __result == null) return;
            if (__result.IsCompleted)
            {
                EnsureRewardControllerVisibleAfterPlaySpawnOnMain(__instance, "PlaySpawnAnimation:Sync");
                return;
            }
            __result = WrapRewardPlaySpawnTask(__result, __instance);
        }
        catch { }
    }

    private static async Task WrapRewardPlaySpawnTask(Task inner, RewardController reward)
    {
        try
        {
            // B013：若因极端时序 Spawn_Complete 动画事件在 1.8s 内仍未回调，主动在主线程补调 OnSpawnComplete("Spawn_Complete")
            // 立即释放原版 10s WaitUntil(() => revealComplete) 阻塞并点亮价格标与点击态
            var timeoutTask = Task.Delay(1800);
            var finished = await Task.WhenAny(inner, timeoutTask);
            if (finished == timeoutTask && !inner.IsCompleted)
            {
                MainThreadDispatcher.Enqueue(() => EnsureRewardControllerVisibleAfterPlaySpawnOnMain(reward, "PlaySpawnAnimation:1.8sTimeout"));
            }
            await inner;
        }
        finally
        {
            MainThreadDispatcher.Enqueue(() => EnsureRewardControllerVisibleAfterPlaySpawnOnMain(reward, "PlaySpawnAnimation:Done"));
        }
    }

    private static void EnsureRewardControllerVisibleAfterPlaySpawnOnMain(RewardController rc, string tag)
    {
        try
        {
            if (!IsUnityObjectAlive(rc) || !rc.isActiveAndEnabled || rc.CardData == null) return;
            if (_w5RewardWasPurchasedField?.GetValue(rc) is bool purchased && purchased) return;
            if (IsCardPendingRemoval(rc)) return;

            bool revealDone = _w5RcRevealCompleteField?.GetValue(rc) is bool rd && rd;
            if (revealDone && rc.IsCardVisible) return;

            var anim = rc.Animator;
            if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null)
            {
                anim.SetBool(_w5RewardAnimIsVisibleHash, true);
            }
            _w5RewardOnSpawnCompleteMethod?.Invoke(rc, new object[] { "Spawn_Complete" });
            BazaarLauncherPlugin.Log?.LogWarning(
                $"CompatAuditPatch[B013]: RewardController 兜底补齐 OnSpawnComplete (tag={tag}, revealDone={revealDone}, visible={rc.IsCardVisible})");
        }
        catch { }
    }

    /// <summary>供 PedestalAndHints 在 GameStateSync 收尾后兜底补齐未走揭示动画的 RewardController。</summary>
    internal static bool EnsureRewardControllerVisibleAfterSync(BoardManager bm, RewardController rc)
    {
        try
        {
            if (!IsUnityObjectAlive(rc) || !rc.isActiveAndEnabled || rc.CardData == null) return false;
            if (_w5RewardWasPurchasedField?.GetValue(rc) is bool purchased && purchased) return false;

            bool revealDone = _w5RcRevealCompleteField?.GetValue(rc) is bool rd && rd;
            if (revealDone && rc.IsCardVisible)
            {
                try { _uafBmRemoveCardFromAnimQueuesMethod?.Invoke(bm, new object[] { rc }); } catch { }
                return false;
            }

            var anim = rc.Animator;
            if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null)
            {
                anim.ResetTrigger(_w5RewardAnimSelectedHash);
                anim.SetBool(_w5RewardAnimIsHoveringHash, false);
                anim.SetBool(_w5RewardAnimIsVisibleHash, true);
            }

            _w5RewardOnSpawnCompleteMethod?.Invoke(rc, new object[] { "Spawn_Complete" });
            try { _uafBmRemoveCardFromAnimQueuesMethod?.Invoke(bm, new object[] { rc }); } catch { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool Wave5ItemBoardPlaySkippedRevealPrefix(object __instance, ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                __result = Task.CompletedTask;
                return false;
            }

            if (_w5BaseAnimCardsForRevealField?.GetValue(__instance) is IList revealList)
            {
                for (int i = revealList.Count - 1; i >= 0; i--)
                {
                    if (!IsUnityObjectAlive(revealList[i]))
                    {
                        revealList.RemoveAt(i);
                    }
                }
                if (revealList.Count == 0)
                {
                    __result = Task.CompletedTask;
                    return false;
                }
            }
        }
        catch { }
        return true;
    }

    private static bool Wave5RevealDriverPlayPrefixGeneric<TCardCtrl>(
        object __instance,
        ref List<TCardCtrl> itemControllers,
        ref Task __result,
        out List<object> __state)
    {
        __state = null;
        try
        {
            if (__instance == null || itemControllers == null || itemControllers.Count == 0)
            {
                __result = Task.CompletedTask;
                MainThreadDispatcher.Enqueue(() => ReconcilePlayerHandVisibilityOnMain("RevealDriverPlay:EmptyInput"));
                return false;
            }

            var filtered = new List<TCardCtrl>(itemControllers.Count);
            var snapObjects = new List<object>(itemControllers.Count);
            for (int i = 0; i < itemControllers.Count; i++)
            {
                var ctrl = itemControllers[i];
                if (!IsUnityObjectAlive(ctrl)) continue;
                if (ctrl is Component comp && (comp.gameObject == null || !comp.gameObject.activeInHierarchy)) continue;

                CaptureCardRuntimeAnimatorController(ctrl);
                filtered.Add(ctrl);
                snapObjects.Add(ctrl);
            }

            if (filtered.Count == 0)
            {
                __result = Task.CompletedTask;
                MainThreadDispatcher.Enqueue(() => ReconcilePlayerHandVisibilityOnMain("RevealDriverPlay:AllInactive"));
                return false;
            }

            itemControllers = filtered;
            __state = snapObjects;
            return true;
        }
        catch
        {
            return true;
        }
    }

    private static Exception Wave5RevealDriverPlayFinalizer(
        object __instance,
        List<object> __state,
        Exception __exception,
        ref Task __result)
    {
        R12.Driver(__instance, __result);
        try
        {
            // 若 Prefix 因空/全失活列表短路，不干扰可能仍在运行的其他 PlayableGraph
            if (__state == null && __exception == null)
                return null;

            if (__exception != null || __result == null || __result.IsCompleted)
            {
                MainThreadDispatcher.Enqueue(() => FinalizeRevealDriverOnMain(__instance, __state, "BaseCardRevealAnimationDriver.Play:Sync"));
                return __exception;
            }

            __result = WrapRevealDriverPlayTask(__result, __instance, __state);
        }
        catch { }
        return __exception;
    }

    private static async Task WrapRevealDriverPlayTask(Task inner, object driver, List<object> snapshotCards)
    {
        try
        {
            await inner;
        }
        finally
        {
            MainThreadDispatcher.Enqueue(() => FinalizeRevealDriverOnMain(driver, snapshotCards, "BaseCardRevealAnimationDriver.Play:Async"));
        }
    }

    private static void FinalizeRevealDriverOnMain(object driver, List<object> snapshotCards, string reason)
    {
        try
        {
            // 1. 若 Play 内部发生异常跳过末尾销毁，兜底释放残余 PlayableGraph
            if (driver != null && _w5RevealPlayableGraphField != null)
            {
                DestroyNullablePlayableGraphField(driver, _w5RevealPlayableGraphField);
                RestoreAnimatorCacheDictionary(driver, _w5RevealAnimatorCacheField);
            }

            // 2. P2-07：强制校验已翻牌卡牌的 runtimeAnimatorController、CardFaceUpParam=true、Rig 姿态归正与默认图层
            if (snapshotCards != null && snapshotCards.Count > 0)
            {
                EnsureRevealedCardsFaceUpAndUprightOnMain(snapshotCards, reason);
            }

            // 3. P1-14：翻牌驱动结束后兜底扫描玩家手牌中 activeInHierarchy && !IsCardVisible 的滞留隐身卡并补调 ShowCard(true)
            ReconcilePlayerHandVisibilityOnMain(reason);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.FinalizeRevealDriverOnMain: " + ex.Message);
        }
    }

    private static void CaptureCardRuntimeAnimatorController(object ctrl)
    {
        if (ctrl is not Component comp || comp == null) return;
        try
        {
            EnsureCardControllerVisibleCache(ctrl);
            var anim = _ufCardCtrlAnimatorField != null
                ? _ufCardCtrlAnimatorField.GetValue(ctrl)
                : _ufCardCtrlAnimatorProp?.GetValue(ctrl);
            if (!IsUnityObjectAlive(anim)) return;

            _w5AnimatorRuntimeCtrlProp ??= anim.GetType().GetProperty("runtimeAnimatorController", BindingFlags.Public | BindingFlags.Instance);
            var runtimeCtrl = _w5AnimatorRuntimeCtrlProp?.GetValue(anim);
            if (!IsUnityObjectAlive(runtimeCtrl)) return;

            int id = comp.GetInstanceID();
            lock (_w5AnimatorCacheLock)
            {
                if (_w5SavedRuntimeAnimators.Count > 512)
                {
                    _w5SavedRuntimeAnimators.Clear();
                }
                _w5SavedRuntimeAnimators[id] = runtimeCtrl;
            }
        }
        catch { }
    }

    private static bool RestoreCardRuntimeAnimatorControllerIfMissing(object ctrl)
    {
        if (ctrl is not Component comp || comp == null) return false;
        try
        {
            EnsureCardControllerVisibleCache(ctrl);
            var anim = _ufCardCtrlAnimatorField != null
                ? _ufCardCtrlAnimatorField.GetValue(ctrl)
                : _ufCardCtrlAnimatorProp?.GetValue(ctrl);
            if (!IsUnityObjectAlive(anim)) return false;

            _w5AnimatorRuntimeCtrlProp ??= anim.GetType().GetProperty("runtimeAnimatorController", BindingFlags.Public | BindingFlags.Instance);
            if (_w5AnimatorRuntimeCtrlProp == null) return false;

            var curRuntime = _w5AnimatorRuntimeCtrlProp.GetValue(anim);
            if (IsUnityObjectAlive(curRuntime)) return false;

            object saved = null;
            int id = comp.GetInstanceID();
            lock (_w5AnimatorCacheLock)
            {
                _w5SavedRuntimeAnimators.TryGetValue(id, out saved);
            }
            if (IsUnityObjectAlive(saved))
            {
                _w5AnimatorRuntimeCtrlProp.SetValue(anim, saved);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void RestoreAnimatorCacheDictionary(object driver, FieldInfo cacheField)
    {
        if (driver == null || cacheField == null) return;
        try
        {
            if (cacheField.GetValue(driver) is not IDictionary dict || dict.Count == 0) return;
            foreach (DictionaryEntry kv in dict)
            {
                var ctrl = kv.Key;
                var savedRc = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || !IsUnityObjectAlive(savedRc)) continue;
                EnsureCardControllerVisibleCache(ctrl);
                var anim = _ufCardCtrlAnimatorField != null
                    ? _ufCardCtrlAnimatorField.GetValue(ctrl)
                    : _ufCardCtrlAnimatorProp?.GetValue(ctrl);
                if (!IsUnityObjectAlive(anim)) continue;
                _w5AnimatorRuntimeCtrlProp ??= anim.GetType().GetProperty("runtimeAnimatorController", BindingFlags.Public | BindingFlags.Instance);
                if (_w5AnimatorRuntimeCtrlProp != null && !IsUnityObjectAlive(_w5AnimatorRuntimeCtrlProp.GetValue(anim)))
                {
                    _w5AnimatorRuntimeCtrlProp.SetValue(anim, savedRc);
                }
            }
            dict.Clear();
        }
        catch { }
    }

    private static bool DestroyNullablePlayableGraphField(object owner, FieldInfo graphField)
    {
        if (owner == null || graphField == null) return false;
        try
        {
            object boxedGraph = graphField.GetValue(owner);
            if (boxedGraph == null) return false;

            var gt = boxedGraph.GetType();
            _w5PlayableGraphIsValidMethod ??= gt.GetMethod("IsValid", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _w5PlayableGraphDestroyMethod ??= gt.GetMethod("Destroy", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

            bool wasValid = _w5PlayableGraphIsValidMethod != null
                && _w5PlayableGraphIsValidMethod.Invoke(boxedGraph, null) is bool v && v;
            if (wasValid)
            {
                _w5PlayableGraphDestroyMethod?.Invoke(boxedGraph, null);
            }
            graphField.SetValue(owner, null);
            return wasValid;
        }
        catch
        {
            return false;
        }
    }

    private static bool ResetCardRigPoseIfSkewed(object ctrl, bool forceReset)
    {
        if (!IsUnityObjectAlive(ctrl)) return false;
        try
        {
            Transform rig = _w5CardCtrlRigProp?.GetValue(ctrl) as Transform;
            if (rig == null) return false;

            bool skewed = forceReset
                || Quaternion.Angle(rig.localRotation, Quaternion.identity) > 0.5f
                || rig.localPosition.sqrMagnitude > 1e-4f
                || (rig.localScale - Vector3.one).sqrMagnitude > 1e-4f;

            Transform child0 = rig.childCount > 0 ? rig.GetChild(0) : null;
            if (!skewed && child0 != null)
            {
                skewed = Quaternion.Angle(child0.localRotation, Quaternion.identity) > 0.5f
                    || child0.localPosition.sqrMagnitude > 1e-4f
                    || (child0.localScale - Vector3.one).sqrMagnitude > 1e-4f;
            }

            if (!skewed) return false;

            rig.localPosition = Vector3.zero;
            rig.localRotation = Quaternion.identity;
            rig.localScale = Vector3.one;
            if (child0 != null)
            {
                child0.localPosition = Vector3.zero;
                child0.localRotation = Quaternion.identity;
                child0.localScale = Vector3.one;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSelectionRecoveryAppState(string appStateName)
        => appStateName is "LootState" or "ChoiceState" or "TournamentPvpChoiceState" or "EncounterState" or "LevelUpState" or "PedestalState";

    private static bool IsSelectionRecoveryRunState(ERunState runState)
        => runState is ERunState.Loot or ERunState.Choice or ERunState.TournamentPvpChoice or ERunState.Encounter or ERunState.LevelUp or ERunState.Pedestal;

    private static bool IsCardInAnyRevealQueue(BoardManager bm, CardController ctrl)
    {
        if (!IsUnityObjectAlive(bm) || ctrl == null) return false;
        try
        {
            var items = bm.cardItemBoardAnimationController?.GetCardsForReveal();
            if (items != null && items.Contains(ctrl)) return true;

            var skills = bm.skillItemBoardAnimationController?.GetCardsForReveal();
            if (skills != null && skills.Contains(ctrl)) return true;

            var rewards = bm.rewardItemBoardAnimationController?.GetCardsForReveal();
            if (rewards != null && rewards.Contains(ctrl)) return true;

            var encs = bm.encounterItemBoardAnimationController?.GetCardsForReveal();
            if (encs != null && encs.Contains(ctrl)) return true;

            var dataEncs = Data.EncounterItemBoardAnimationController?.GetCardsForReveal();
            if (dataEncs != null && dataEncs.Contains(ctrl)) return true;
        }
        catch { }
        return false;
    }

    private static bool IsCardPendingRemoval(CardController ctrl)
    {
        try
        {
            var cardData = ctrl?.CardData;
            if (cardData == null) return false;
            var pending = Data.CardRemoval?.CardsPendingRemoval;
            if (pending == null || pending.Count == 0) return false;
            for (int i = 0; i < pending.Count; i++)
            {
                var p = pending[i];
                if (p != null && (ReferenceEquals(p, cardData) || p.InstanceId == cardData.InstanceId))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool AnimatorHasBoolParam(Animator anim, int paramHash)
    {
        if (anim == null || !anim.isActiveAndEnabled || anim.runtimeAnimatorController == null)
            return false;
        try
        {
            var parameters = anim.parameters;
            if (parameters == null) return false;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].nameHash == paramHash && parameters[i].type == AnimatorControllerParameterType.Bool)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryGetCardFaceUpParamHash(out int hash)
    {
        hash = 0;
        try
        {
            if (_ufAnimCardFaceUpParamField == null)
            {
                var defType = AccessTools.TypeByName("TheBazaar.AnimationParameterDefinitions") ?? GameInspector.FindTypeSafe("AnimationParameterDefinitions");
                _ufAnimCardFaceUpParamField = defType?.GetField("CardFaceUpParam", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            var val = _ufAnimCardFaceUpParamField?.GetValue(null);
            if (val is int h)
            {
                hash = h;
                return true;
            }
            if (val is string s && !string.IsNullOrEmpty(s))
            {
                hash = Animator.StringToHash(s);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool HasDisabledCoreFrameRenderers(GameObject frameRoot)
    {
        if (frameRoot == null) return false;
        try
        {
            var renderers = frameRoot.GetComponentsInChildren<Renderer>(includeInactive: false);
            if (renderers == null || renderers.Length == 0) return false;
            for (int i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i];
                if (r == null || r.enabled) continue;
                if (r is not (MeshRenderer or SkinnedMeshRenderer or SpriteRenderer)) continue;
                string rn = r.name ?? "";
                if (rn.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0
                    || rn.IndexOf("debug", StringComparison.OrdinalIgnoreCase) >= 0
                    || rn.IndexOf("vfx", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void EnableCoreFrameRenderers(GameObject frameRoot)
    {
        if (frameRoot == null) return;
        try
        {
            var renderers = frameRoot.GetComponentsInChildren<Renderer>(includeInactive: false);
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i];
                if (r == null || r.enabled) continue;
                if (r is not (MeshRenderer or SkinnedMeshRenderer or SpriteRenderer)) continue;
                string rn = r.name ?? "";
                if (rn.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0
                    || rn.IndexOf("debug", StringComparison.OrdinalIgnoreCase) >= 0
                    || rn.IndexOf("vfx", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }
                r.enabled = true;
            }
        }
        catch { }
    }

    /// <summary>
    /// 问题 #12：ItemController 真视觉恢复（活跃态、Animator、Rig、缩放、CardFaceUp、cardFrameAnchor、卡图/边框渲染器、uiLayer、碰撞体及极端偏位）。
    /// 绝不唤醒位于未激活对象池内的卡牌，不干扰正在拖拽或悬停的卡牌。
    /// </summary>
    private static bool EnsureItemCardVisuallyRestored(ItemController ic, bool forceRigReset)
    {
        if (!IsUnityObjectAlive(ic) || ic.IsDragging || ic.IsPurchasedFromClick)
            return false;
        if (_w5CardCtrlHasVisualProxyProp?.GetValue(ic) is bool hasProxy && hasProxy)
            return false;

        Transform parent = ic.transform.parent;
        if (parent == null || !parent.gameObject.activeInHierarchy)
            return false;

        bool changed = false;

        if (!ic.gameObject.activeSelf)
        {
            ic.gameObject.SetActive(true);
            changed = true;
        }

        bool restoredAnim = RestoreCardRuntimeAnimatorControllerIfMissing(ic);
        if (restoredAnim) changed = true;

        if (!ic.IsHovering && ResetCardRigPoseIfSkewed(ic, forceReset: forceRigReset || restoredAnim))
        {
            changed = true;
        }

        if (IsVisualScaleCollapsed(ic.transform.localScale))
        {
            Vector3 targetScale = IsVisualScaleCollapsed(ic.SocketScale) ? Vector3.one : ic.SocketScale;
            ic.transform.localScale = targetScale;
            changed = true;
        }

        var ivc = ic.VisualsController;
        Transform frameAnchor = ivc != null ? _w5IvcCardFrameAnchorField?.GetValue(ivc) as Transform : null;
        Renderer illusRenderer = ivc != null ? _w5IvcCardIllustrationRendererField?.GetValue(ivc) as Renderer : null;
        GameObject curFrame = ivc != null ? _w5IvcCurrentFrameField?.GetValue(ivc) as GameObject : null;

        bool faceDown = false;
        if (ic.Animator != null && TryGetCardFaceUpParamHash(out int faceUpHash) && AnimatorHasBoolParam(ic.Animator, faceUpHash))
        {
            try { faceDown = !ic.Animator.GetBool(faceUpHash); } catch { }
        }

        bool anchorInactive = frameAnchor != null && !frameAnchor.gameObject.activeSelf;
        if (!ic.IsCardVisible || anchorInactive || faceDown)
        {
            EnsureCardControllerVisibleCache(ic);
            ForceShowCardController(ic);
            if (frameAnchor != null && !frameAnchor.gameObject.activeSelf)
            {
                frameAnchor.gameObject.SetActive(true);
            }
            changed = true;
        }

        if (illusRenderer != null && !illusRenderer.enabled)
        {
            illusRenderer.enabled = true;
            changed = true;
        }

        if (curFrame != null)
        {
            if (!curFrame.activeSelf)
            {
                curFrame.SetActive(true);
                changed = true;
            }
            if (HasDisabledCoreFrameRenderers(curFrame))
            {
                EnableCoreFrameRenderers(curFrame);
                changed = true;
            }
        }

        // B002 双保险：正面朝向相机的物品卡绝不允许 currentBack 保持激活遮挡卡面正面
        if (ivc != null)
        {
            GameObject curBack = _w5IvcCurrentBackField?.GetValue(ivc) as GameObject;
            if (curBack != null && curBack.activeSelf && frameAnchor != null)
            {
                Camera mainCam = Camera.main;
                if (mainCam != null && Vector3.Dot(frameAnchor.up, mainCam.transform.position - frameAnchor.position) >= 0f)
                {
                    curBack.SetActive(false);
                    try { _w5IvcBackVisibleField?.SetValue(ivc, false); } catch { }
                    changed = true;
                }
            }
            BazaarLauncher.Modules.VanillaRuntimeHotpathPatches.SyncItemVisualsCardBackNow(ivc);
        }

        if (!ic.IsHovering && !ic.IsDragging && !ic.IsLockedToSocket)
        {
            int expectedLayer = ObjectLayers.uiLayer;
            bool badLayer = (frameAnchor != null && frameAnchor.gameObject.layer != expectedLayer)
                || (curFrame != null && curFrame.layer != expectedLayer);
            if (badLayer)
            {
                try { ic.SetArtLayerDefault(); } catch { }
                changed = true;
            }
        }

        if (ic.BoxCollider != null && !ic.BoxCollider.enabled)
        {
            ic.BoxCollider.enabled = true;
            changed = true;
        }

        bool hasActiveMove = _w5CardCtrlMoveSequenceField?.GetValue(ic) != null;
        bool moveEnabled = _w5CardCtrlMovementEnabledField?.GetValue(ic) is not bool me || me;
        bool inPedestal = Data.CurrentState != null && Data.CurrentState.StateName == ERunState.Pedestal;
        if (!ic.IsHovering && !ic.IsDragging && !ic.IsLockedToSocket && !inPedestal && !hasActiveMove && moveEnabled)
        {
            Vector3 expectedLocal = ic.GetDestinationOffset();
            if ((ic.transform.localPosition - expectedLocal).sqrMagnitude > 25f)
            {
                try { ic.MoveToSocket(); } catch { }
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// 问题 #12：SkillController 真视觉恢复（含 _revealComplete 标记、TokenAnchor、_currentFrame 渲染器、SkillMerchantScale 缩放、Rig 与 uiLayer）。
    /// </summary>
    private static bool EnsureSkillCardVisuallyRestored(SkillController sc, bool forceRigReset)
    {
        if (!IsUnityObjectAlive(sc) || sc.IsDragging || sc.IsLockedToSocket || sc.IsPurchasedFromClick)
            return false;

        Transform parent = sc.transform.parent;
        if (parent == null || !parent.gameObject.activeInHierarchy)
        {
            var bm = Singleton<BoardManager>.Instance;
            Transform authSock = ResolveAuthoritativeSocketTransform(sc);
            if (!IsUnityObjectAlive(bm) || !IsUnityObjectAlive(authSock))
                return false;
            EnsureSocketAnchorActiveAndMounted(bm, authSock);
            if (sc.transform.parent != authSock)
            {
                sc.transform.SetParent(authSock, worldPositionStays: false);
            }
            parent = authSock;
        }

        bool changed = false;

        if (!sc.gameObject.activeSelf)
        {
            sc.gameObject.SetActive(true);
            changed = true;
        }

        bool restoredAnim = RestoreCardRuntimeAnimatorControllerIfMissing(sc);
        if (restoredAnim) changed = true;

        if (!sc.IsHovering && ResetCardRigPoseIfSkewed(sc, forceReset: forceRigReset || restoredAnim))
        {
            changed = true;
        }

        if (IsVisualScaleCollapsed(sc.transform.localScale))
        {
            Vector3 targetScale = IsVisualScaleCollapsed(sc.SocketScale) ? new Vector3(2.2f, 2.2f, 2.2f) : sc.SocketScale;
            sc.transform.localScale = targetScale;
            changed = true;
        }

        bool revealDone = _w5SkillRevealCompleteField?.GetValue(sc) is bool rc && rc;
        bool tokenInactive = sc.TokenAnchor != null && !sc.TokenAnchor.gameObject.activeSelf;
        if (!sc.IsCardVisible || tokenInactive || !revealDone)
        {
            try
            {
                sc.ShowCard(true);
                _w5SkillRevealCompleteField?.SetValue(sc, true);
                sc.CheckHighlightVFX();
                sc.ShowVFX();
            }
            catch { }
            changed = true;
        }

        GameObject curFrame = _w5SkillCurrentFrameField?.GetValue(sc) as GameObject;
        if (curFrame != null)
        {
            if (!curFrame.activeSelf)
            {
                curFrame.SetActive(true);
                changed = true;
            }
            if (HasDisabledCoreFrameRenderers(curFrame))
            {
                EnableCoreFrameRenderers(curFrame);
                changed = true;
            }
        }

        if (!sc.IsHovering && !sc.IsDragging && !sc.IsLockedToSocket)
        {
            if (sc.TokenAnchor != null && sc.TokenAnchor.gameObject.layer != ObjectLayers.uiLayer)
            {
                try { sc.SetArtLayerDefault(); } catch { }
                changed = true;
            }
        }

        if (sc.BoxCollider != null && !sc.BoxCollider.enabled)
        {
            sc.BoxCollider.enabled = true;
            changed = true;
        }

        bool hasActiveMove = _w5CardCtrlMoveSequenceField?.GetValue(sc) != null;
        bool moveEnabled = _w5CardCtrlMovementEnabledField?.GetValue(sc) is not bool me || me;
        if (!sc.IsHovering && !sc.IsDragging && !hasActiveMove && moveEnabled)
        {
            Vector3 expectedLocal = sc.GetDestinationOffset();
            if ((sc.transform.localPosition - expectedLocal).sqrMagnitude > 25f)
            {
                try { sc.MoveToSocket(); } catch { }
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// 问题 #12：RewardController 真视觉恢复（解除对象池复用导致的 isVisible=false / revealComplete=false 卡死，保留已购/退场保护）。
    /// </summary>
    private static bool EnsureRewardCardVisuallyRestored(RewardController rc)
    {
        if (!IsUnityObjectAlive(rc) || rc.IsPurchasedFromClick)
            return false;
        if (_w5RewardWasPurchasedField?.GetValue(rc) is bool purchased && purchased)
            return false;
        if (_w5RewardHideCompleteField?.GetValue(rc) is bool hidden && hidden)
            return false;

        Transform parent = rc.transform.parent;
        if (parent == null || !parent.gameObject.activeInHierarchy)
            return false;

        bool changed = false;

        if (!rc.gameObject.activeSelf)
        {
            rc.gameObject.SetActive(true);
            changed = true;
        }

        if (_w5CardCtrlParentAnchorField?.GetValue(rc) is GameObject parentAnchor && parentAnchor != null && !parentAnchor.activeSelf)
        {
            parentAnchor.SetActive(true);
            changed = true;
        }

        if (IsVisualScaleCollapsed(rc.transform.localScale))
        {
            Vector3 targetScale = IsVisualScaleCollapsed(rc.SocketScale) ? Vector3.one : rc.SocketScale;
            rc.transform.localScale = targetScale;
            changed = true;
        }

        if (_w5RewardIconRendererField?.GetValue(rc) is Renderer iconRenderer && iconRenderer != null && !iconRenderer.enabled)
        {
            iconRenderer.enabled = true;
            changed = true;
        }

        var anim = rc.Animator;
        bool animInvisible = false;
        if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null)
        {
            if (AnimatorHasBoolParam(anim, _w5RewardAnimIsVisibleHash))
            {
                try { animInvisible = !anim.GetBool(_w5RewardAnimIsVisibleHash); } catch { }
            }
            if (animInvisible)
            {
                try
                {
                    anim.ResetTrigger(_w5RewardAnimSelectedHash);
                    if (!rc.IsHovering)
                    {
                        anim.SetBool(_w5RewardAnimIsHoveringHash, false);
                    }
                    anim.SetBool(_w5RewardAnimIsVisibleHash, true);
                }
                catch { }
                changed = true;
            }
        }

        bool revealDone = _w5RcRevealCompleteField?.GetValue(rc) is bool done && done;
        if (!rc.IsCardVisible || !revealDone)
        {
            try
            {
                _w5RewardOnSpawnCompleteMethod?.Invoke(rc, new object[] { "Spawn_Complete" });
            }
            catch { }

            if (_w5RcRevealCompleteField?.GetValue(rc) is not bool doneNow || !doneNow)
            {
                try { _w5RcRevealCompleteField?.SetValue(rc, true); } catch { }
            }
            if (!rc.IsCardVisible)
            {
                try { rc.ShowCard(true); } catch { }
            }
            changed = true;
        }

        if (rc.BoxCollider != null && !rc.BoxCollider.enabled)
        {
            rc.BoxCollider.enabled = true;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 问题 #12：EncounterController 选卡真视觉恢复（复用 LevelUpStashGuard 恢复并补充根缩放、uiLayer 与静态立绘 Renderer 校验）。
    /// </summary>
    private static bool EnsureSelectionEncounterCardVisuallyRestored(BoardManager bm, EncounterController ec, bool allowForceStopTimelines)
    {
        if (!IsUnityObjectAlive(ec) || ec == Data.CurrentEncounterController || ec.IsPurchasedFromClick)
            return false;

        bool changed = EnsureEncounterCardVisuallyRestored(bm, ec, allowForceStopTimelines);

        if (!allowForceStopTimelines && IsEncounterStashTimelineActivelyPlaying(ec.gameObject))
            return changed;

        if (IsVisualScaleCollapsed(ec.transform.localScale))
        {
            Vector3 targetScale = IsVisualScaleCollapsed(ec.SocketScale) ? Vector3.one : ec.SocketScale;
            ec.transform.localScale = targetScale;
            changed = true;
        }

        if (!ec.IsHovering && !ec.IsLockedToSocket && ec.CardVisuals != null && ec.CardVisuals.layer != ObjectLayers.uiLayer)
        {
            try { ec.SetArtLayerDefault(); } catch { }
            changed = true;
        }

        if (_w5EcPortraitRendererField?.GetValue(ec) is SpriteRenderer sr && sr != null && sr.sprite != null && !sr.enabled)
        {
            // IPortraitAssetData.UseAnimatedPortrait 在 EncounterAssetDataSO 上为显式接口实现，必须强类型接口判别并同步校验动态 Spine 实例
            bool useAnimated = ec.CurrentEncounterDataObject is TheBazaar.Assets.Scripts.ScriptableObjectsScripts.IPortraitAssetData portraitData
                && portraitData.UseAnimatedPortrait;
            bool hasLiveAnimatedPortrait = _w5EcAnimatedPortraitInstanceField?.GetValue(ec) is GameObject animPortrait
                && IsUnityObjectAlive(animPortrait);
            if (!useAnimated && !hasLiveAnimatedPortrait)
            {
                sr.enabled = true;
                changed = true;
            }
        }

        // 问题 #13：ChoiceState / TournamentPvpChoiceState 稳态下校验卡槽位于 opponentBoardAnchor、局部坐标未越界且 ec 贴合 mapOffset
        if (!ec.IsHovering
            && !ec.IsLockedToSocket
            && _w5CardCtrlMoveSequenceField?.GetValue(ec) == null
            && Data.CurrentState != null
            && (Data.CurrentState.StateName == ERunState.Choice || Data.CurrentState.StateName == ERunState.TournamentPvpChoice)
            && IsUnityObjectAlive(bm))
        {
            Transform oppBoardAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
            Transform socket = ResolveAuthoritativeSocketTransform(ec) ?? ec.transform.parent;
            if (IsUnityObjectAlive(oppBoardAnchor) && IsUnityObjectAlive(socket))
            {
                if (socket.parent != oppBoardAnchor || IsChoiceSocketOutOfBounds(socket, CountLiveChoiceSelectionCards()))
                {
                    if (NormalizeChoiceSocketsDeterministic(bm, cardsOrNull: null, reason: "EnsureSelectionEncounter"))
                    {
                        changed = true;
                    }
                }

                if (ec.transform.parent != socket)
                {
                    ec.transform.SetParent(socket, worldPositionStays: false);
                    changed = true;
                }

                Vector3 mapOffset = GetEncounterMapOffsetSafe(ec);
                if ((ec.transform.localPosition - mapOffset).sqrMagnitude > 0.01f)
                {
                    ec.transform.SetLocalPositionAndRotation(mapOffset, Quaternion.identity);
                    changed = true;
                }
            }
        }

        return changed;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  问题 #13：ChoiceState 确定性本地排版归一化 + PvP 战中顶栏头像锚点守卫
    // ════════════════════════════════════════════════════════════════════════

    private sealed class ChoiceLayoutGuardState
    {
        public List<object> EnabledColliders;
        public bool HadDisabledColliderWhileStorageOpen;
    }

    private static bool IsEligibleChoiceLayoutCard(object cardObj, object opponent)
    {
        if (cardObj == null) return false;
        if (cardObj is ICard ic)
        {
            // #21/#23 纵深防线：严格对齐原版 GameStateHandler.SyncItems (x.Owner == null)，
            // 严禁任何已归属玩家（Data.Run.Player）或对手（opponent）的卡在短时失槽时被误扫进上方货架排版
            bool hasOwner = ic.Owner != null;
            if (!ClientLifecycleDecisionMath.IsEligibleChoiceLayoutCard(ic.LeftSocketId.HasValue, hasOwner))
                return false;
            if (ic.Type == ECardType.Skill && opponent != null && ReferenceEquals(ic.Owner, opponent))
                return false;
            return true;
        }
        bool hasLeftSocket = GameInspector.GetMember(cardObj, "LeftSocketId") != null;
        var owner = GameInspector.GetMember(cardObj, "Owner");
        if (!ClientLifecycleDecisionMath.IsEligibleChoiceLayoutCard(hasLeftSocket, owner != null))
            return false;
        if (GameInspector.GetMember(cardObj, "Type") is ECardType ct && ct == ECardType.Skill)
        {
            if (opponent != null && ReferenceEquals(owner, opponent)) return false;
        }
        return true;
    }

    private static float ResolveChoiceCardFallbackWidth(CardController ctrl, object cardObj)
    {
        if (ctrl is EncounterController) return 2.517f;
        ECardSize size = ECardSize.Small;
        if (cardObj is ICard ic) size = ic.Size;
        else if (ctrl?.CardData != null) size = ctrl.CardData.Size;

        return size switch
        {
            ECardSize.Small => 1.64f,
            ECardSize.Medium => 3.28f,
            ECardSize.Large => 4.92f,
            _ => 2.517f,
        };
    }

    /// <summary>
    /// 校验碰撞体宽度是否处于该类卡牌的合理稳态区间，杜绝入场缩放/翻牌动画中缩水的 bounds.size.x（如 0.85f）
    /// 绕过 >=0.5f 阈值导致遭遇卡或货架卡被压缩至半宽横向重叠（M8E3909C861BF）。
    /// </summary>
    private static float ResolveSanitizedLayoutWidth(CardController ctrl, object cardObj, Collider col, out bool usedFallback)
    {
        float fallbackW = ResolveChoiceCardFallbackWidth(ctrl, cardObj);
        if (col != null)
        {
            float bx = col.bounds.size.x;
            if (float.IsFinite(bx))
            {
                if (ctrl is EncounterController)
                {
                    if (bx >= 2.10f && bx <= 3.10f)
                    {
                        usedFallback = false;
                        return bx;
                    }
                }
                else if (bx >= fallbackW * 0.75f && bx <= fallbackW * 1.35f)
                {
                    usedFallback = false;
                    return bx;
                }
            }
        }
        usedFallback = true;
        return fallbackW;
    }

    private static float ResolveSanitizedEncounterExtZ(CardController ctrl, Collider col)
    {
        if (col != null)
        {
            float bz = col.bounds.extents.z;
            if (float.IsFinite(bz))
            {
                if (ctrl is EncounterController)
                {
                    if (bz >= 0.85f && bz <= 1.35f) return bz;
                    return 1.0945f;
                }
                if (bz >= 0.50f && bz <= 2.20f) return bz;
            }
        }
        return ctrl is EncounterController ? 1.0945f : 0.5f;
    }

    private static bool IsChoiceSocketOutOfBounds(Transform socket, int choiceCount)
    {
        if (!IsUnityObjectAlive(socket)) return false;
        Vector3 lp = socket.localPosition;
        if (!float.IsFinite(lp.x) || !float.IsFinite(lp.y) || !float.IsFinite(lp.z))
            return true;
        float maxZ = choiceCount >= 5 ? 3.20f : 2.50f;
        if (lp.z < 0.20f || lp.z > maxZ || Mathf.Abs(lp.x) > 8.0f)
            return true;
        if (choiceCount <= 1 && Mathf.Abs(lp.x) > 0.35f)
            return true;
        return false;
    }

    private static int CountLiveChoiceSelectionCards()
    {
        try
        {
            var lookup = Data.CardAndSkillLookup;
            var entities = Data.Entities;
            if (lookup?.CardControllerDictionary == null || entities == null) return 0;

            var opponent = Data.Run?.Opponent;
            int count = 0;
            foreach (var kv in lookup.CardControllerDictionary)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                if (ctrl.boardSection != BazaarBoard.ESections.Opponent) continue;
                var cardData = ctrl.CardData;
                if (cardData == null || !entities.ContainsKey(cardData.InstanceId)) continue;
                if (IsCardPendingRemoval(ctrl)) continue;
                if (!IsEligibleChoiceLayoutCard(cardData, opponent)) continue;
                if (ctrl is EncounterController or ItemController or SkillController or RewardController)
                {
                    count++;
                }
            }
            return count;
        }
        catch
        {
            return 0;
        }
    }

    private static void PrepareChoiceSocketsBeforeLayout(object bmObj, IEnumerable cards, out ChoiceLayoutGuardState state)
    {
        state = null;
        if (bmObj is not BoardManager bm || !IsUnityObjectAlive(bm) || cards == null) return;
        if (!EnsureColliderLayoutGuardDelegates()) return;

        var lookup = Data.CardAndSkillLookup;
        if (lookup == null) return;

        Transform oppBoardAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
        var opponent = Data.Run?.Opponent;
        bool storageOpen = Data.IsStorageOpen;
        bool hasEligibleCard = false;

        foreach (var cardObj in cards)
        {
            if (!IsEligibleChoiceLayoutCard(cardObj, opponent)) continue;

            var ctrlObj = GameInspector.GetCardControllerFast(lookup, cardObj);
            if (ctrlObj == null)
            {
                _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ctrlObj = _getCardControllerMethod?.Invoke(lookup, new[] { cardObj });
            }
            if (ctrlObj is not CardController ctrl || !IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController)
                continue;

            hasEligibleCard = true;

            Transform socket = ResolveAuthoritativeSocketTransform(ctrl);
            if (IsUnityObjectAlive(oppBoardAnchor) && IsUnityObjectAlive(socket) && socket.parent != oppBoardAnchor)
            {
                socket.SetParent(oppBoardAnchor, worldPositionStays: false);
                socket.SetLocalPositionAndRotation(new Vector3(0f, 0.21f, 0f), Quaternion.identity);
                socket.localScale = Vector3.one;
            }
            if (!storageOpen && IsUnityObjectAlive(socket) && !socket.gameObject.activeSelf)
            {
                socket.gameObject.SetActive(true);
            }

            var col = ctrl.gameObject.GetComponent(_ufUnityColliderType);
            if (col != null && !_ufColliderGetEnabledDelegate(col))
            {
                _ufColliderSetEnabledDelegate(col, true);
                state ??= new ChoiceLayoutGuardState();
                state.EnabledColliders ??= new List<object>(8);
                state.EnabledColliders.Add(col);
                if (storageOpen)
                {
                    state.HadDisabledColliderWhileStorageOpen = true;
                }
            }
        }

        if (hasEligibleCard)
        {
            // 只要存在选卡即强制 Physics.SyncTransforms()，杜绝同帧回挂/启用 Collider 后读取到 0 宽 bounds
            _ufPhysicsSyncTransformsDelegate?.Invoke();
            if (state?.EnabledColliders != null && state.EnabledColliders.Count > 0)
            {
                Interlocked.Increment(ref _layoutColliderGuardCount);
            }
        }
    }

    private static void FinalizeChoiceSocketsAfterLayout(object bmObj, IEnumerable cards, ChoiceLayoutGuardState state)
    {
        try
        {
            if (bmObj is BoardManager bm && IsUnityObjectAlive(bm))
            {
                NormalizeChoiceSocketsDeterministic(bm, cards, reason: "LayoutChoicesChoice");

                // 根因 RC3B：严禁在开包排布期间置 bm.RerollWithStashOpen = true，
                // 否则原版 EncounterController.PlayStashIn 会跳过 SetParent(socketAnchor) 将卡牌写到 BoardManager.transform 下的错位坐标。
            }
        }
        finally
        {
            if (state?.EnabledColliders != null && state.EnabledColliders.Count > 0)
            {
                LayoutGuardCardsPostfix(state.EnabledColliders);
            }
        }
    }

    /// <summary>
    /// 问题 #13 根治核心：使用与世界 Z 完全解耦的确定性本地坐标公式重排 Choice 选卡卡槽。
    /// 彻底根治原版 BoardManager.LayoutChoicesChoice 将 world.z - 1f 写入 local.z 与零宽碰撞体导致的 (+1.26, -1.00) 漂移错位。
    /// </summary>
    internal static Dictionary<string, int> BuildAuthoritativeSelectionSetOrderMap()
    {
        try
        {
            IEnumerable sel = Data.CurrentState?.SelectionSet;
            if (sel == null)
            {
                object curState = GameInspector.GetDataCurrentState();
                if (curState != null)
                    sel = GameInspector.GetMember(curState, "SelectionSet") as IEnumerable;
            }
            if (sel == null)
            {
                object runObj = GameInspector.GetDataRun();
                if (runObj != null)
                    sel = GameInspector.GetMember(runObj, "SelectionSet") as IEnumerable;
            }
            if (sel == null) return null;

            Dictionary<string, int> order = null;
            int idx = 0;
            foreach (object item in sel)
            {
                string id = item?.ToString();
                if (!string.IsNullOrEmpty(id))
                {
                    order ??= new Dictionary<string, int>(8, StringComparer.OrdinalIgnoreCase);
                    if (!order.ContainsKey(id))
                    {
                        order[id] = idx;
                    }
                }
                idx++;
            }
            return order;
        }
        catch
        {
            return null;
        }
    }

    private static bool NormalizeChoiceSocketsDeterministic(BoardManager bm, IEnumerable cardsOrNull, string reason)
    {
        if (_w5NormalizingChoiceSockets || !IsUnityObjectAlive(bm)) return false;

        _w5NormalizingChoiceSockets = true;
        List<object> tempEnabledCols = null;
        try
        {
            Transform oppBoardAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
            var lookup = Data.CardAndSkillLookup;
            if (!IsUnityObjectAlive(oppBoardAnchor) || lookup == null) return false;

            var opponent = Data.Run?.Opponent;
            var entries = new List<(object CardObj, CardController Ctrl, Transform Socket, Collider Col)>(8);
            var seen = new HashSet<CardController>();

            if (cardsOrNull != null)
            {
                foreach (var cardObj in cardsOrNull)
                {
                    if (!IsEligibleChoiceLayoutCard(cardObj, opponent)) continue;
                    if (cardObj is Card typedCard)
                    {
                        if (Data.Entities != null && !Data.Entities.ContainsKey(typedCard.InstanceId)) continue;
                        if (IsCardPendingRemovalByCard(typedCard)) continue;
                    }

                    var ctrlObj = GameInspector.GetCardControllerFast(lookup, cardObj);
                    if (ctrlObj == null)
                    {
                        _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        ctrlObj = _getCardControllerMethod?.Invoke(lookup, new[] { cardObj });
                    }
                    if (ctrlObj is not CardController ctrl || !IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController)
                        continue;
                    if (IsCardPendingRemoval(ctrl)) continue;
                    if (!seen.Add(ctrl)) continue;

                    Transform socket = ResolveAuthoritativeSocketTransform(ctrl);
                    if (!IsUnityObjectAlive(socket)) continue;

                    Collider col = ctrl.gameObject.GetComponent<Collider>();
                    entries.Add((cardObj, ctrl, socket, col));
                }

                // BUG-4TA5 / #6595 双保险：若上游传入列表（如 L1 刷新或同步）乱序，仍以服务端权威 SelectionSet 顺序稳定归位
                Dictionary<string, int> selectionOrderArg = BuildAuthoritativeSelectionSetOrderMap();
                if (selectionOrderArg != null && selectionOrderArg.Count > 0 && entries.Count > 1)
                {
                    var indexed = new List<((object CardObj, CardController Ctrl, Transform Socket, Collider Col) Item, int OrigIdx)>(entries.Count);
                    bool anyMatched = false;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        var item = entries[i];
                        string id = item.Ctrl.CardData != null ? item.Ctrl.CardData.InstanceId.ToString() : string.Empty;
                        if (!string.IsNullOrEmpty(id) && selectionOrderArg.ContainsKey(id))
                            anyMatched = true;
                        indexed.Add((item, i));
                    }
                    if (anyMatched)
                    {
                        indexed.Sort((a, b) =>
                        {
                            string idA = a.Item.Ctrl.CardData != null ? a.Item.Ctrl.CardData.InstanceId.ToString() : string.Empty;
                            string idB = b.Item.Ctrl.CardData != null ? b.Item.Ctrl.CardData.InstanceId.ToString() : string.Empty;
                            int idxA = (!string.IsNullOrEmpty(idA) && selectionOrderArg.TryGetValue(idA, out int sa)) ? sa : -1;
                            int idxB = (!string.IsNullOrEmpty(idB) && selectionOrderArg.TryGetValue(idB, out int sb)) ? sb : -1;
                            return ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
                                idxA, idxB, a.OrigIdx, b.OrigIdx, idA, idB);
                        });
                        for (int i = 0; i < indexed.Count; i++)
                            entries[i] = indexed[i].Item;
                    }
                }
            }
            else if (lookup.CardControllerDictionary != null && Data.Entities != null)
            {
                foreach (var kv in lookup.CardControllerDictionary)
                {
                    CardController ctrl = kv.Value;
                    if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                    if (ctrl.boardSection != BazaarBoard.ESections.Opponent) continue;
                    var cardData = ctrl.CardData;
                    if (cardData == null || !Data.Entities.ContainsKey(cardData.InstanceId)) continue;
                    if (IsCardPendingRemoval(ctrl)) continue;
                    if (!IsEligibleChoiceLayoutCard(cardData, opponent)) continue;
                    if (ctrl is not (EncounterController or ItemController or SkillController or RewardController))
                        continue;
                    if (!seen.Add(ctrl)) continue;

                    Transform socket = ResolveAuthoritativeSocketTransform(ctrl);
                    if (!IsUnityObjectAlive(socket)) continue;

                    Collider col = ctrl.gameObject.GetComponent<Collider>();
                    entries.Add((cardData, ctrl, socket, col));
                }

                // #6595 双端对齐：优先按服务端权威 SelectionSet 顺序排布，仅对未命中 SelectionSet 的项回退本地 X 坐标与 InstanceId
                Dictionary<string, int> selectionOrder = BuildAuthoritativeSelectionSetOrderMap();
                entries.Sort((a, b) =>
                {
                    string idA = a.Ctrl.CardData != null ? a.Ctrl.CardData.InstanceId.ToString() : string.Empty;
                    string idB = b.Ctrl.CardData != null ? b.Ctrl.CardData.InstanceId.ToString() : string.Empty;
                    int idxA = (selectionOrder != null && !string.IsNullOrEmpty(idA) && selectionOrder.TryGetValue(idA, out int sa)) ? sa : -1;
                    int idxB = (selectionOrder != null && !string.IsNullOrEmpty(idB) && selectionOrder.TryGetValue(idB, out int sb)) ? sb : -1;
                    return ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
                        idxA,
                        idxB,
                        a.Socket.localPosition.x,
                        b.Socket.localPosition.x,
                        idA,
                        idB);
                });
            }

            int m = entries.Count;
            if (m == 0) return false;

            if (EnsureColliderLayoutGuardDelegates())
            {
                if (cardsOrNull == null)
                {
                    for (int i = 0; i < m; i++)
                    {
                        var col = entries[i].Col;
                        if (col != null && !col.enabled)
                        {
                            col.enabled = true;
                            tempEnabledCols ??= new List<object>(4);
                            tempEnabledCols.Add(col);
                        }
                    }
                }
                _ufPhysicsSyncTransformsDelegate?.Invoke();
            }

            var widths = new float[m];
            float totalW = 0f;
            float maxExtZ = 0f;
            for (int i = 0; i < m; i++)
            {
                var (cardObj, ctrl, _, col) = entries[i];
                float w = ResolveSanitizedLayoutWidth(ctrl, cardObj, col, out _);
                float extZ = ResolveSanitizedEncounterExtZ(ctrl, col);
                widths[i] = w;
                totalW += w;
                if (extZ > maxExtZ) maxExtZ = extZ;
            }

            const float gap = 0.8f;
            const float baseLocalZ = 0.745f;
            totalW += gap * (m - 1);
            float zArc = Mathf.Max(0f, maxExtZ - 0.2f);
            float mid = (m + 1) * 0.5f;
            float cursorX = -0.5f * totalW;

            bool adjustedAny = false;
            for (int i = 0; i < m; i++)
            {
                var (_, ctrl, socket, _) = entries[i];
                bool wrongParent = socket.parent != oppBoardAnchor;
                if (wrongParent)
                {
                    socket.SetParent(oppBoardAnchor, worldPositionStays: false);
                }

                float curY = socket.localPosition.y;
                float localY = (float.IsFinite(curY) && curY >= 0.01f && curY <= 1.0f) ? curY : 0.21f;
                float localX = cursorX + widths[i] * 0.5f;
                float localZ = baseLocalZ + (ctrl is EncounterController ? zArc * Mathf.Floor(Mathf.Abs(mid - (i + 1))) : 0f);
                Vector3 targetLocalPos = new Vector3(localX, localY, localZ);

                if (wrongParent
                    || (socket.localPosition - targetLocalPos).sqrMagnitude > 1e-4f
                    || Quaternion.Angle(socket.localRotation, Quaternion.identity) > 0.5f
                    || (socket.localScale - Vector3.one).sqrMagnitude > 1e-4f)
                {
                    socket.SetLocalPositionAndRotation(targetLocalPos, Quaternion.identity);
                    socket.localScale = Vector3.one;
                    adjustedAny = true;
                }

                cursorX += widths[i] + gap;
            }

            if (adjustedAny)
            {
                int cnt = Interlocked.Increment(ref _w5ChoiceLayoutNormalizedCount);
                if (cnt == 1 || cnt <= 5 || cnt % 20 == 0 || !string.Equals(reason, "LayoutChoicesChoice", StringComparison.Ordinal))
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[Issue13]: 确定性本地坐标归一化 {m} 个 Choice 卡槽 (reason={reason}, count={cnt})");
                }
            }

            return adjustedAny;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.NormalizeChoiceSocketsDeterministic: " + ex.Message);
            return false;
        }
        finally
        {
            if (tempEnabledCols != null && tempEnabledCols.Count > 0)
            {
                LayoutGuardCardsPostfix(tempEnabledCols);
            }
            _w5NormalizingChoiceSockets = false;
        }
    }

    /// <summary>
    /// B002 商店/升级/战利品货架排版根治：
    /// 修复原版 BoardManager.GetCombinedWidthOfCardsToLayout 未跳过 LeftSocketId.HasValue / 待删卡导致
    /// combinedItemWidth 与 cards.Count 失真留空隙，以及 LayoutChoicesEvenlySpaced 保留动态卡槽旧 localPosition.y/z
    /// 导致神秘传送门/海克斯切换后卡牌上下漂移错位的问题。
    /// </summary>
    private static bool NormalizeEvenlySpacedShelfSockets(object bmObj, object[] layoutArgs, string reason)
    {
        if (_w5NormalizingEvenlySpacedSockets || bmObj is not BoardManager bm || !IsUnityObjectAlive(bm))
            return false;

        var runState = Data.CurrentState?.StateName;
        if (runState is not (ERunState.Encounter or ERunState.LevelUp or ERunState.Loot or ERunState.Pedestal))
            return false;

        if (layoutArgs == null || layoutArgs.Length == 0 || layoutArgs[0] is not IEnumerable rawCards)
            return false;

        _w5NormalizingEvenlySpacedSockets = true;
        try
        {
            Transform oppBoardAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
            var lookup = Data.CardAndSkillLookup;
            if (!IsUnityObjectAlive(oppBoardAnchor) || lookup == null)
                return false;

            var opponent = Data.Run?.Opponent;
            var fixedOppSockets = new HashSet<Transform>();
            if (_w5BmOpponentItemSocketsField?.GetValue(bm) is IList rawFixed)
            {
                for (int i = 0; i < rawFixed.Count; i++)
                {
                    if (rawFixed[i] is Component sc && IsUnityObjectAlive(sc))
                    {
                        fixedOppSockets.Add(sc.transform);
                    }
                }
            }

            int rawCount = 0;
            var entries = new List<(Card CardData, CardController Ctrl, Transform Socket, Collider Col, bool IsFixedSocket, int OrigIdx)>(8);
            var seen = new HashSet<CardController>();
            bool allSameType = true;
            ECardType? firstType = null;

            foreach (var cardObj in rawCards)
            {
                rawCount++;
                if (cardObj is not Card card) continue;
                if (card.LeftSocketId.HasValue) continue;
                if (card.Type == ECardType.Skill && opponent != null && ReferenceEquals(card.Owner, opponent)) continue;
                if (IsCardPendingRemovalByCard(card)) continue;

                CardController ctrl = lookup.GetCardController(card);
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController) continue;
                if (!seen.Add(ctrl)) continue;

                Transform socket = ResolveAuthoritativeSocketTransform(ctrl);
                if (!IsUnityObjectAlive(socket)) continue;

                if (!firstType.HasValue) firstType = card.Type;
                else if (firstType.Value != card.Type) allSameType = false;

                Collider col = ctrl.gameObject.GetComponent<Collider>();
                entries.Add((card, ctrl, socket, col, fixedOppSockets.Contains(socket), entries.Count));
            }

            int m = entries.Count;
            if (m == 0) return false;

            // BUG-4TA5 根治：LevelUp / Encounter / Loot / Pedestal 等距货架排版优先严格按服务端权威 SelectionSet 排序，
            // 防止 L1 无感刷新或同步重组按 Data.Entities 哈希序遍历导致升级奖励/货架左右位置颠倒！
            Dictionary<string, int> shelfSelectionOrder = BuildAuthoritativeSelectionSetOrderMap();
            if (shelfSelectionOrder != null && shelfSelectionOrder.Count > 0 && m > 1)
            {
                bool anyMatched = false;
                for (int i = 0; i < m; i++)
                {
                    string id = entries[i].CardData.InstanceId.ToString();
                    if (!string.IsNullOrEmpty(id) && shelfSelectionOrder.ContainsKey(id))
                    {
                        anyMatched = true;
                        break;
                    }
                }
                if (anyMatched)
                {
                    entries.Sort((a, b) =>
                    {
                        string idA = a.CardData.InstanceId.ToString();
                        string idB = b.CardData.InstanceId.ToString();
                        int idxA = (!string.IsNullOrEmpty(idA) && shelfSelectionOrder.TryGetValue(idA, out int sa)) ? sa : -1;
                        int idxB = (!string.IsNullOrEmpty(idB) && shelfSelectionOrder.TryGetValue(idB, out int sb)) ? sb : -1;
                        return ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
                            idxA, idxB, a.OrigIdx, b.OrigIdx, idA, idB);
                    });
                }
            }

            float carpetLength = _w5BmCarpetLengthField?.GetValue(bm) is float cl && float.IsFinite(cl) && cl > 1f
                ? cl
                : 16.4f;

            var widths = new float[m];
            float combinedWidth = 0f;
            bool hadZeroWidthCollider = false;
            for (int i = 0; i < m; i++)
            {
                var (card, ctrl, _, col, _, _) = entries[i];
                float w = ResolveSanitizedLayoutWidth(ctrl, card, col, out bool usedFallback);
                if (usedFallback)
                {
                    hadZeroWidthCollider = true;
                }
                widths[i] = w;
                combinedWidth += w;
            }

            // 还原原版各态 padding，仅当原版 rawCount/混入干扰卡/零宽碰撞体导致失真时重算对齐
            float incomingPadding = (layoutArgs.Length >= 2 && layoutArgs[1] is float fp && float.IsFinite(fp)) ? fp : 0.4f;
            float padding;
            if (!allSameType)
            {
                padding = Mathf.Clamp((carpetLength - combinedWidth) / (m - 1 + 4), 0.15f, 1.8f);
            }
            else if (rawCount != m || hadZeroWidthCollider)
            {
                padding = runState.Value switch
                {
                    ERunState.Encounter => firstType == ECardType.Item ? 0.26f : 1.25f,
                    ERunState.LevelUp => 1.25f,
                    _ => 0.4f,
                };
            }
            else
            {
                padding = Mathf.Clamp(incomingPadding, 0f, 2.0f);
            }
            padding = ComputeCarpetFittedShelfPadding(carpetLength, combinedWidth, m, padding);

            float totalW = combinedWidth + padding * (m - 1);
            float cursorX = -0.5f * totalW;
            bool adjustedAny = false;

            for (int i = 0; i < m; i++)
            {
                var (_, ctrl, socket, _, isFixedSocket, _) = entries[i];
                Vector3 destOffset = ctrl.GetDestinationOffset();
                float targetX = cursorX + widths[i] * 0.5f - destOffset.x;

                Vector3 curLp = socket.localPosition;
                float targetY;
                float targetZ;
                Quaternion targetRot;

                if (!isFixedSocket && socket.parent == oppBoardAnchor)
                {
                    // 原版 CreateSocketAnchor 固定 _socketAnchorOffset = (0, 0.21, 0)，归正 Y/Z 与旋转杜绝跨态上下漂移
                    targetY = 0.21f;
                    targetZ = 0f;
                    targetRot = Quaternion.identity;
                }
                else
                {
                    targetY = (float.IsFinite(curLp.y) && Mathf.Abs(curLp.y) <= 0.6f) ? curLp.y : 0f;
                    targetZ = (float.IsFinite(curLp.z) && Mathf.Abs(curLp.z) <= 2.5f) ? curLp.z : 0f;
                    targetRot = (!bm.IsBoardFlipped && Quaternion.Angle(socket.localRotation, Quaternion.identity) > 1f)
                        ? Quaternion.identity
                        : socket.localRotation;
                }

                Vector3 targetLp = new Vector3(targetX, targetY, targetZ);
                if ((curLp - targetLp).sqrMagnitude > 1e-4f
                    || Quaternion.Angle(socket.localRotation, targetRot) > 0.5f)
                {
                    socket.SetLocalPositionAndRotation(targetLp, targetRot);
                    adjustedAny = true;
                }

                if ((ctrl.transform.localPosition - destOffset).sqrMagnitude > 1e-4f
                    || Quaternion.Angle(ctrl.transform.localRotation, Quaternion.identity) > 0.5f)
                {
                    ctrl.transform.SetLocalPositionAndRotation(destOffset, Quaternion.identity);
                    adjustedAny = true;
                }

                cursorX += widths[i] + padding;
            }

            if (adjustedAny)
            {
                int cnt = Interlocked.Increment(ref _w5ShelfLayoutNormalizedCount);
                if (cnt == 1 || cnt <= 5 || cnt % 20 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[B002]: 货架等距排版已归一化 {m}/{rawCount} 张卡 (state={runState}, reason={reason}, count={cnt})");
                }
            }

            return adjustedAny;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.NormalizeEvenlySpacedShelfSockets: " + ex.Message);
            return false;
        }
        finally
        {
            _w5NormalizingEvenlySpacedSockets = false;
        }
    }

    /// <summary>
    /// 问题 #13 战中顶栏防线：在 PVPCombatState / ReplayState（非 Recap / 非悬停 / 无 MoveSequence）下，
    /// 确保 CurrentEncounterController 正确挂在 opponentPortraitBattle 且 localPosition/Rotation/Scale 归零归一。
    /// </summary>
    private static void EnsurePvpBattlePortraitAnchoredOnMain(BoardManager bm, string reason)
    {
        try
        {
            if (AppState.CurrentState is not (PVPCombatState or ReplayState))
                return;
            if (!IsUnityObjectAlive(bm) || bm.IsRecapViewOpen)
                return;

            EncounterController cur = Data.CurrentEncounterController;
            if (!IsUnityObjectAlive(cur)) return;
            if (cur.IsHovering || _w5CardCtrlMoveSequenceField?.GetValue(cur) != null)
                return;

            Transform battleAnchor = _w5BmOpponentPortraitBattleField?.GetValue(bm) as Transform;
            if (!IsUnityObjectAlive(battleAnchor)) return;

            bool wrongParent = cur.transform.parent != battleAnchor;
            bool badPos = cur.transform.localPosition.sqrMagnitude > 0.0004f;
            bool badRot = Quaternion.Angle(cur.transform.localRotation, Quaternion.identity) > 0.5f;
            bool badScale = (cur.transform.localScale - Vector3.one).sqrMagnitude > 0.0025f;
            if (!wrongParent && !badPos && !badRot && !badScale)
                return;

            if (wrongParent)
            {
                cur.transform.SetParent(battleAnchor, worldPositionStays: false);
            }
            cur.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            cur.transform.localScale = Vector3.one;

            int cnt = Interlocked.Increment(ref _w5PvpPortraitAnchorFixedCount);
            BazaarLauncherPlugin.Log?.LogInfo(
                $"CompatAuditPatch[Issue13]: 归正 PvP 战中顶栏对手头像锚点 (reason={reason}, wrongParent={wrongParent}, badPos={badPos}, badScale={badScale}, count={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsurePvpBattlePortraitAnchoredOnMain: " + ex.Message);
        }
    }

    private static void ScheduleWave5PvpPortraitAnchorCheck(string reason)
    {
        try
        {
            int seq = Interlocked.Increment(ref _w5PvpPortraitCheckSeq);
            EnsurePvpBattlePortraitAnchoredOnMain(Singleton<BoardManager>.Instance, reason + ":Immediate");
            _ = Task.Delay(300).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _w5PvpPortraitCheckSeq) != seq) return;
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _w5PvpPortraitCheckSeq) != seq) return;
                    EnsurePvpBattlePortraitAnchoredOnMain(Singleton<BoardManager>.Instance, reason + ":Delayed300ms");
                });
            }, TaskScheduler.Default);
        }
        catch { }
    }

    /// <summary>
    /// P2-07 + 问题 #12：翻牌收尾或被中途打断后，
    /// 兜底恢复四类卡牌（Item / Skill / Reward / Encounter）的动画控制器、FaceUp=true、Rig 姿态、缩放、渲染器与默认图层。
    /// </summary>
    private static void EnsureRevealedCardsFaceUpAndUprightOnMain(List<object> cards, string reason)
    {
        if (cards == null || cards.Count == 0) return;
        try
        {
            var bm = Singleton<BoardManager>.Instance;
            bool storageOpen = Data.IsStorageOpen;
            int fixedCount = 0;

            for (int i = 0; i < cards.Count; i++)
            {
                var ctrl = cards[i];
                if (ctrl is not CardController cc || !IsUnityObjectAlive(cc))
                    continue;
                if (cc == Data.CurrentEncounterController || IsCardPendingRemoval(cc))
                    continue;
                if (cc.boardSection == BazaarBoard.ESections.Opponent)
                {
                    if (storageOpen || ClientLifecycleTruth.IsOpponentCarpetBlockingReveal(bm))
                        continue;
                }

                bool repaired = false;
                if (cc is ItemController ic)
                {
                    repaired = EnsureItemCardVisuallyRestored(ic, forceRigReset: false);
                }
                else if (cc is SkillController sc)
                {
                    repaired = EnsureSkillCardVisuallyRestored(sc, forceRigReset: false);
                }
                else if (cc is RewardController rc)
                {
                    repaired = EnsureRewardCardVisuallyRestored(rc);
                }
                else if (cc is EncounterController ec)
                {
                    repaired = EnsureSelectionEncounterCardVisuallyRestored(bm, ec, allowForceStopTimelines: false);
                }
                else if (cc.gameObject != null && cc.gameObject.activeInHierarchy)
                {
                    bool restoredAnim = RestoreCardRuntimeAnimatorControllerIfMissing(cc);
                    bool resetPose = ResetCardRigPoseIfSkewed(cc, forceReset: restoredAnim);
                    EnsureCardControllerVisibleCache(cc);
                    bool wasInvisible = _ufCardCtrlIsVisibleProp?.GetValue(cc) is bool vis && !vis;
                    if (wasInvisible || restoredAnim || resetPose)
                    {
                        ForceShowCardController(cc);
                        if (!cc.IsHovering && _w5CardCtrlSetArtLayerDefaultMethod != null && _w5CardCtrlSetArtLayerDefaultMethod.DeclaringType.IsInstanceOfType(cc))
                        {
                            try { _w5CardCtrlSetArtLayerDefaultMethod.Invoke(cc, null); } catch { }
                        }
                        repaired = true;
                    }
                }

                if (repaired)
                {
                    fixedCount++;
                }
            }

            if (fixedCount > 0)
            {
                Interlocked.Add(ref _w5RevealFaceUpRestoredCount, fixedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[P2-07/Issue12]: 翻牌收尾兜底恢复 {fixedCount} 张卡牌可见性/正面/姿态/图层 ({reason})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureRevealedCardsFaceUpAndUprightOnMain: " + ex.Message);
        }
    }

    /// <summary>
    /// P1-14 兼容入口：转调统一的棋盘手牌 + 选卡区稳态自愈。
    /// </summary>
    private static void ReconcilePlayerHandVisibilityOnMain(string reason)
        => ReconcileBoardAndSelectionVisibilityOnMain(reason, allowRevealRetry: false, allowForceRevealStranded: false);

    /// <summary>
    /// P1-14 + 问题 #12（打完小怪点继续后选卡隐身但悬停可见）：
    /// 在 LootState / ChoiceState / TournamentPvpChoiceState / EncounterState / LevelUpState / PedestalState 稳态点：
    ///   1. 若待翻牌队列停滞且棋盘已空闲，清理僵尸 SequenceProcessor 节点并补调 PlayRevealAnimations；
    ///   2. 巡检玩家 Hand 物品与 Opponent 选卡区全部活卡（Item / Skill / Reward / Encounter），修复隐藏/背面/Rig偏斜/缩零/渲染器关闭/错层/Reward未Spawn/Skill未完成揭示。
    /// </summary>
    private static void ReconcileBoardAndSelectionVisibilityOnMain(string reason, bool allowRevealRetry, bool allowForceRevealStranded)
    {
        try
        {
            var curAppState = GameInspector.GetCurrentAppState();
            string appStateName = curAppState?.GetType().Name ?? "";
            if (!IsSelectionRecoveryAppState(appStateName))
                return;

            var dataState = Data.CurrentState;
            if (dataState == null || !IsSelectionRecoveryRunState(dataState.StateName))
                return;

            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending())
                return;

            var bm = Singleton<BoardManager>.Instance;
            if (!IsUnityObjectAlive(bm) || !bm.IsInitialized)
                return;

            if (IsBoardManagerBusy(bm) || bm.IsBoardStatePresentationLoading || bm.IsCarpetUnrolling)
                return;

            if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval())
                return;

            if (Data.TransitionOut != null && Data.TransitionOut.IsProcessing)
                return;

            if (EncounterPickerMapController.IsExiting)
                return;

            if (CardController.IsAnyCardDragging)
                return;

            bool storageBlockingOpponent = Data.IsStorageOpen || bm.StorageMoving || bm.IsHidingStorageItems;

            // 阶段 1：若仍有卡滞留在待翻牌队列且当前允许重试，清理僵尸序列节点后补调 PlayRevealAnimations
            bool hasQueuedReveal = bm.HasCardsToReveal();
            if (hasQueuedReveal && allowRevealRetry && !storageBlockingOpponent && Data.CanWeDisplaySequenceNodes)
            {
                bool tiBusy = Data.TransitionIn is TransitionInComponent tiCheck && tiCheck.IsProcessing;
                float now = Time.unscaledTime;
                if ((!tiBusy || allowForceRevealStranded) && (now - _w5LastForceRevealRetryRealtime) >= 1.25f)
                {
                    _w5LastForceRevealRetryRealtime = now;
                    if (Data.SequenceProcessor is SequenceProcessor sp)
                    {
                        PurgeZombieSequenceNodes(sp, includeAllNonPersistent: false, reason: "SelectionRevealRetry:" + appStateName);
                    }
                    if (Data.TransitionIn is TransitionInComponent tiComp)
                    {
                        PurgeSingleZombieModelFromProcessor(_lsuTiCardRevealDataModelField?.GetValue(tiComp) as NodeSequenceDataModel);
                        PurgeSingleZombieModelFromProcessor(_lsuTiPlayerCarpetDataModelField?.GetValue(tiComp) as NodeSequenceDataModel);
                    }

                    _ = bm.PlayRevealAnimations();
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[Issue12]: 检测到待翻牌队列停滞，主动补调 PlayRevealAnimations (state={appStateName}, reason={reason})");
                    ScheduleWave5PostRevealVerify($"RetryReveal:{appStateName}");
                    if (!allowForceRevealStranded)
                    {
                        return;
                    }
                }
            }

            // 阶段 2：逐张核验玩家手牌与对手选卡区全部活卡
            var run = Data.Run;
            var player = run?.Player;
            var entities = Data.Entities;
            var lookup = Data.CardAndSkillLookup;
            if (player == null || entities == null || lookup?.CardControllerDictionary == null)
                return;

            bool hasLiveStashLock = !storageBlockingOpponent && (HasLiveEncounterChoicesToStash(bm) || HasAnyActiveEncounterStashTimeline(bm));
            bool withinStashGrace = hasLiveStashLock
                && _lsuLastToggleStorageRealtime > 0f
                && (Time.unscaledTime - _lsuLastToggleStorageRealtime) < ZombieStashLockTimeoutSec;

            int handRecovered = 0;
            int selectionRecovered = 0;

            foreach (var kv in lookup.CardControllerDictionary)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController)
                    continue;

                var cardData = ctrl.CardData;
                if (cardData == null || !entities.ContainsKey(cardData.InstanceId))
                    continue;
                if (IsCardPendingRemoval(ctrl))
                    continue;

                bool isPlayerHandItem = ctrl is ItemController
                    && ReferenceEquals(cardData.Owner, player)
                    && cardData.Section == EInventorySection.Hand
                    && ctrl.boardSection == BazaarBoard.ESections.Player;

                bool isOpponentSelectionCard = ctrl.boardSection == BazaarBoard.ESections.Opponent
                    && !storageBlockingOpponent
                    && ctrl is ItemController or SkillController or RewardController or EncounterController;

                if (!isPlayerHandItem && !isOpponentSelectionCard)
                    continue;

                // 尚在合法待翻牌队列且未到最终强制兜底检查点时，跳过避免抢跑正常入场翻牌动画
                if (hasQueuedReveal && !allowForceRevealStranded && IsCardInAnyRevealQueue(bm, ctrl))
                    continue;

                bool repaired = false;
                if (ctrl is ItemController ic)
                {
                    repaired = EnsureItemCardVisuallyRestored(ic, forceRigReset: false);
                }
                else if (ctrl is SkillController sc)
                {
                    repaired = EnsureSkillCardVisuallyRestored(sc, forceRigReset: false);
                }
                else if (ctrl is RewardController rc)
                {
                    repaired = EnsureRewardCardVisuallyRestored(rc);
                }
                else if (ctrl is EncounterController ec)
                {
                    if (withinStashGrace)
                        continue;
                    repaired = EnsureSelectionEncounterCardVisuallyRestored(bm, ec, allowForceStopTimelines: allowForceRevealStranded && !withinStashGrace);
                }

                if (repaired)
                {
                    if (isPlayerHandItem) handRecovered++;
                    else selectionRecovered++;
                }
            }

            if (handRecovered > 0)
            {
                Interlocked.Add(ref _w5HandVisibilityRecoveredCount, handRecovered);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[P1-14]: 稳态点恢复 {handRecovered} 张隐身/异常手牌 (state={appStateName}, reason={reason})");
            }
            if (selectionRecovered > 0)
            {
                Interlocked.Add(ref _w5SelectionVisibilityRecoveredCount, selectionRecovered);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[Issue12]: 稳态点恢复 {selectionRecovered} 张隐身/异常选卡 (state={appStateName}, reason={reason})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ReconcileBoardAndSelectionVisibilityOnMain: " + ex.Message);
        }
    }

    private static void ScheduleWave5HandVisibilitySettleSweep(string stateName)
    {
        try
        {
            int seq = Interlocked.Increment(ref _w5HandVisibilitySweepSeq);
            var bm = GameInspector.GetBoardManagerCached();
            if (IsUnityObjectAlive(bm) && !IsBoardManagerBusy(bm))
            {
                ReconcileBoardAndSelectionVisibilityOnMain("StateEnterImmediate:" + stateName, allowRevealRetry: false, allowForceRevealStranded: false);
            }

            // 三点渐进复核：400ms（常规短翻牌结束）、1250ms（覆盖战后清场/Addressables 加载后重试翻牌）、2500ms（最终兜底强恢复）
            foreach (var (delayMs, retryReveal, forceStranded) in new[] { (400, false, false), (1250, true, false), (2500, true, true) })
            {
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _w5HandVisibilitySweepSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        if (Volatile.Read(ref _w5HandVisibilitySweepSeq) != seq) return;
                        ReconcileBoardAndSelectionVisibilityOnMain(
                            $"StateEnterSettled({delayMs}ms):{stateName}",
                            allowRevealRetry: retryReveal,
                            allowForceRevealStranded: forceStranded);
                    });
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void ScheduleWave5PostRevealVerify(string reason)
    {
        try
        {
            int seq = Interlocked.Increment(ref _w5PostRevealVerifySeq);
            foreach (var (delayMs, retryReveal, forceStranded) in new[] { (250, false, false), (950, true, true) })
            {
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _w5PostRevealVerifySeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        if (Volatile.Read(ref _w5PostRevealVerifySeq) != seq) return;
                        ReconcileBoardAndSelectionVisibilityOnMain(
                            $"PostRevealVerify({delayMs}ms):{reason}",
                            allowRevealRetry: retryReveal,
                            allowForceRevealStranded: forceStranded);
                    });
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  P2-08：退场/切场景后 7 处 async void / 动画回调轻量存活与 Data.Run!=null 保护
    // ════════════════════════════════════════════════════════════════════════

    private static void PatchWave5SceneUnloadNreGuards(SafeHarmonyPatcher patcher, Type cardCtrlType)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // 1. SoundCarpetHandler.PlayCarpetUnroll(string targetState, int cueDelay)
        try
        {
            var schType = GameInspector.FindTypeSafe("TheBazaar.SoundCarpetHandler", "SoundCarpetHandler");
            if (schType != null)
            {
                _w5SchSoundManagerField = schType.GetField("_soundManager", anyInst);
                _w5SchCarpetUnrollField = schType.GetField("CarpetUnroll", anyInst);
                _w5SchLeftEndObjField = schType.GetField("LeftEndObject", anyInst);
                _w5SchRightEndObjField = schType.GetField("RightEndObject", anyInst);
                _w5SchIsUnrollingLeftField = schType.GetField("IsUnrollingLeft", anyInst);
                _w5SchIsUnrollingRightField = schType.GetField("IsUnrollingRight", anyInst);

                var playUnroll = AccessTools.Method(schType, "PlayCarpetUnroll", new[] { typeof(string), typeof(int) });
                if (playUnroll != null)
                {
                    patcher.TryPatchMethod(
                        playUnroll,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5SoundCarpetPlayUnrollPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.SoundCarpetHandler.PlayCarpetUnroll");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.SoundCarpetHandler: " + ex.Message);
        }

        // 2. EndBattleDialog.ShowBanner & EndBattleDialog.Reset (+ async void 状态机退场 NRE 收口)
        try
        {
            var ebdType = AccessTools.TypeByName("EndBattleDialog")
                ?? GameInspector.FindTypeSafe("EndBattleDialog", "TheBazaar.EndBattleDialog");
            if (ebdType != null)
            {
                _w5EbdBannerTextField = ebdType.GetField("bannerText", anyInst);
                _w5EbdVictoryBannerField = ebdType.GetField("victoryBanner", anyInst);
                _w5EbdDefeatBannerField = ebdType.GetField("defeatBanner", anyInst);

                var resetMethod = AccessTools.Method(ebdType, "Reset", Type.EmptyTypes);
                if (resetMethod != null)
                {
                    patcher.TryPatchMethod(
                        resetMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5EndBattleDialogResetPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.EndBattleDialog.Reset");
                }

                var showBanner = AccessTools.Method(ebdType, "ShowBanner");
                if (showBanner != null)
                {
                    patcher.TryPatchMethod(
                        showBanner,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5EndBattleDialogShowBannerPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.EndBattleDialog.ShowBanner");
                }

                PatchAsyncVoidStateMachineUnloadFinalizer(patcher, ebdType, "ShowBanner", "Wave5.P2_08.EndBattleDialog.ShowBanner.MoveNext");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.EndBattleDialog: " + ex.Message);
        }

        // 3. CarpetController（UnlockPlayerSockets / UnlockSocketsBitmask / UpdateUnrollState / AnimateCarpetToUnlocks / AnimateCarpetsToUnlockInstant / HandleOnLevelUpVisuals）
        try
        {
            var carpetType = GameInspector.FindTypeSafe("TheBazaar.CarpetController", "CarpetController");
            if (carpetType != null)
            {
                _w5CarpetAnimatorField = carpetType.GetField("CarpetAnimator", anyInst);
                _w5CarpetSoundHandlerField = carpetType.GetField("soundCarpetHandler", anyInst);

                var unlockPlayer = AccessTools.Method(carpetType, "UnlockPlayerSockets", Type.EmptyTypes);
                if (unlockPlayer != null)
                {
                    patcher.TryPatchMethod(
                        unlockPlayer,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CarpetUnlockPlayerSocketsPrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5TaskUnloadNreFinalizer)),
                        optional: true,
                        label: "Wave5.P2_08.CarpetController.UnlockPlayerSockets");
                }

                var unlockBitmask = AccessTools.Method(carpetType, "UnlockSocketsBitmask", new[] { typeof(SocketedContainer), typeof(bool) });
                if (unlockBitmask != null)
                {
                    patcher.TryPatchMethod(
                        unlockBitmask,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CarpetUnlockBitmaskPrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5TaskUnloadNreFinalizer)),
                        optional: true,
                        label: "Wave5.P2_08.CarpetController.UnlockSocketsBitmask");
                }

                var updateUnroll = AccessTools.Method(carpetType, "UpdateUnrollState", new[] { typeof(int), typeof(int), typeof(int) });
                if (updateUnroll != null)
                {
                    patcher.TryPatchMethod(
                        updateUnroll,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CarpetAnimatorAliveTaskPrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5TaskUnloadNreFinalizer)),
                        optional: true,
                        label: "Wave5.P2_08.CarpetController.UpdateUnrollState");
                }

                var animToUnlocks = AccessTools.Method(carpetType, "AnimateCarpetToUnlocks", new[] { typeof(int), typeof(int) });
                if (animToUnlocks != null)
                {
                    patcher.TryPatchMethod(
                        animToUnlocks,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CarpetAnimateToUnlocksPrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5TaskUnloadNreFinalizer)),
                        optional: true,
                        label: "Wave5.P2_08.CarpetController.AnimateCarpetToUnlocks");
                }

                var animInstant = AccessTools.Method(carpetType, "AnimateCarpetsToUnlockInstant", new[] { typeof(int), typeof(int) });
                if (animInstant != null)
                {
                    patcher.TryPatchMethod(
                        animInstant,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CarpetAnimatorAliveVoidPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.CarpetController.AnimateCarpetsToUnlockInstant");
                }

                var handleLvl = AccessTools.Method(carpetType, "HandleOnLevelUpVisuals", new[] { typeof(bool) });
                if (handleLvl != null)
                {
                    patcher.TryPatchMethod(
                        handleLvl,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RequireAliveAndRunVoidPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.CarpetController.HandleOnLevelUpVisuals");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.CarpetController: " + ex.Message);
        }

        // 4. ClearBoardTriggerComponent.Show & HandleNewDayTransition (+ Show 状态机退场 NRE 收口)
        try
        {
            var clearBoardType = GameInspector.FindTypeSafe("TheBazaar.SequenceFramework.VisualSequences.ClearBoardTriggerComponent");
            if (clearBoardType != null)
            {
                // 21.1 已原生引入 ExecuteShowWithLifecycleAsync + _showCts + try/catch 生命周期管理，
                // 跳过旧 Wave5 HandleNewDayTransition / Show.MoveNext NRE 补丁消除启动告警
                bool has21LifecycleShow = AccessTools.Method(clearBoardType, "ExecuteShowWithLifecycleAsync", Type.EmptyTypes) != null;
                if (!has21LifecycleShow)
                {
                    var showMethod = AccessTools.Method(clearBoardType, "Show", Type.EmptyTypes);
                    if (showMethod != null)
                    {
                        patcher.TryPatchMethod(
                            showMethod,
                            prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ClearBoardShowPrefix)),
                            optional: true,
                            label: "Wave5.P2_08.ClearBoardTriggerComponent.Show");
                    }

                    PatchAsyncVoidStateMachineUnloadFinalizer(patcher, clearBoardType, "Show", "Wave5.P2_08.ClearBoardTriggerComponent.Show.MoveNext");

                    var newDayMethod = AccessTools.Method(clearBoardType, "HandleNewDayTransition", Type.EmptyTypes);
                    if (newDayMethod != null)
                    {
                        patcher.TryPatchMethod(
                            newDayMethod,
                            prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RequireAliveAndRunTaskPrefix)),
                            finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5TaskUnloadNreFinalizer)),
                            optional: true,
                            label: "Wave5.P2_08.ClearBoardTriggerComponent.HandleNewDayTransition");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.ClearBoardTriggerComponent: " + ex.Message);
        }

        // 5. TransformManager.StartTransformVFX（泛型 Task<VFXLoopController> 保护）+ OnCombatCardTransformed / OnCardTransformReverted
        try
        {
            var tmType = GameInspector.FindTypeSafe("TheBazaar.Managers.TransformManager", "TransformManager");
            if (tmType != null)
            {
                _w5TmVfxManagerField = tmType.GetField("_vfxManager", anyInst);

                var startVfx = AccessTools.Method(tmType, "StartTransformVFX");
                if (startVfx != null && startVfx.ReturnType.IsGenericType && startVfx.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
                {
                    var retElemType = startVfx.ReturnType.GetGenericArguments()[0];
                    var prefixGen = typeof(CompatAuditPatch)
                        .GetMethod(nameof(Wave5StartTransformVfxPrefixGeneric), BindingFlags.NonPublic | BindingFlags.Static)
                        ?.MakeGenericMethod(retElemType);
                    var postfixGen = typeof(CompatAuditPatch)
                        .GetMethod(nameof(Wave5StartTransformVfxPostfixGeneric), BindingFlags.NonPublic | BindingFlags.Static)
                        ?.MakeGenericMethod(retElemType);
                    if (prefixGen != null && postfixGen != null)
                    {
                        patcher.TryPatchMethod(
                            startVfx,
                            prefix: prefixGen,
                            postfix: postfixGen,
                            optional: true,
                            label: "Wave5.P2_08.TransformManager.StartTransformVFX");
                    }
                }

                var onTrans = tmType.GetMethods(anyInst).FirstOrDefault(m => m.Name == "OnCombatCardTransformed" && m.GetParameters().Length == 1);
                if (onTrans != null)
                {
                    patcher.TryPatchMethod(
                        onTrans,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RequireAliveAndRunVoidPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.TransformManager.OnCombatCardTransformed");
                }

                var onRev = tmType.GetMethods(anyInst).FirstOrDefault(m => m.Name == "OnCardTransformReverted" && m.GetParameters().Length == 1);
                if (onRev != null)
                {
                    patcher.TryPatchMethod(
                        onRev,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RequireAliveAndRunVoidPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.TransformManager.OnCardTransformReverted");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.TransformManager: " + ex.Message);
        }

        // 6. HeroBoardController.RefreshPropManager（await Task.Yield() 后组件销毁 NRE 防护）
        try
        {
            var hbcType = AccessTools.TypeByName("HeroBoardController")
                ?? GameInspector.FindTypeSafe("HeroBoardController", "TheBazaar.HeroBoardController");
            if (hbcType != null)
            {
                _w5HbcPropManagerProp = hbcType.GetProperty("PropManager", anyInst);
                var refreshMethod = AccessTools.Method(hbcType, "RefreshPropManager", Type.EmptyTypes);
                if (refreshMethod != null)
                {
                    patcher.TryPatchMethod(
                        refreshMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5HeroBoardRefreshPropManagerPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.HeroBoardController.RefreshPropManager");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.HeroBoardController: " + ex.Message);
        }

        // 7. RewardController.OnSpawnComplete & CardController.UpdatePriceTag（含 RewardController 继承调用链）
        try
        {
            var rcType = AccessTools.TypeByName("RewardController")
                ?? GameInspector.FindTypeSafe("RewardController", "TheBazaar.RewardController");
            if (rcType != null)
            {
                _w5RcRevealCompleteField = rcType.GetField("revealComplete", anyInst);
                var onSpawnComplete = AccessTools.Method(rcType, "OnSpawnComplete", new[] { typeof(string) });
                if (onSpawnComplete != null)
                {
                    patcher.TryPatchMethod(
                        onSpawnComplete,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5RewardOnSpawnCompletePrefix)),
                        optional: true,
                        label: "Wave5.P2_08.RewardController.OnSpawnComplete");
                }
            }

            if (cardCtrlType != null)
            {
                var updatePriceTag = AccessTools.Method(cardCtrlType, "UpdatePriceTag", new[] { typeof(ERunState) });
                if (updatePriceTag != null)
                {
                    patcher.TryPatchMethod(
                        updatePriceTag,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CardControllerUpdatePriceTagPrefix)),
                        optional: true,
                        label: "Wave5.P2_08.CardController.UpdatePriceTag");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5.RewardAndPriceTag: " + ex.Message);
        }
    }

    private static bool IsInGameplaySceneSafe()
    {
        try
        {
            string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            return sceneName.IndexOf("Gameplay", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSceneUnloadingOrNoRun()
        => GameInspector.GetDataRun() == null
           || !IsInGameplaySceneSafe()
           || !IsUnityObjectAlive(GameInspector.GetBoardManagerCached());

    private static void PatchAsyncVoidStateMachineUnloadFinalizer(
        SafeHarmonyPatcher patcher,
        Type declaringType,
        string methodName,
        string label)
    {
        try
        {
            string prefix = "<" + methodName + ">d__";
            var smType = declaringType
                .GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(nt => nt.Name.StartsWith(prefix, StringComparison.Ordinal)
                    && typeof(IAsyncStateMachine).IsAssignableFrom(nt));
            if (smType == null) return;

            var moveNext = smType.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (moveNext != null)
            {
                patcher.TryPatchMethod(
                    moveNext,
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5AsyncVoidUnloadNreFinalizer)),
                    optional: true,
                    label: label);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch.PatchAsyncVoidStateMachineUnloadFinalizer({label}): {ex.Message}");
        }
    }

    private static Exception Wave5AsyncVoidUnloadNreFinalizer(Exception __exception)
    {
        if (__exception == null) return null;
        if ((__exception is NullReferenceException or MissingReferenceException) && IsSceneUnloadingOrNoRun())
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return null;
        }
        return __exception;
    }

    private static bool Wave5RequireAliveAndRunVoidPrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance) || GameInspector.GetDataRun() == null)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        return true;
    }

    private static bool Wave5RequireAliveAndRunTaskPrefix(object __instance, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance) || GameInspector.GetDataRun() == null)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    private static Exception Wave5TaskUnloadNreFinalizer(object __instance, Exception __exception, ref Task __result)
    {
        if (__exception != null)
        {
            if ((__exception is NullReferenceException or MissingReferenceException)
                && (!IsUnityObjectAlive(__instance) || IsSceneUnloadingOrNoRun()))
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                __result = Task.CompletedTask;
                return null;
            }
            return __exception;
        }

        if (__result != null && !__result.IsCompleted)
        {
            __result = WrapUnloadSafeTask(__result, __instance);
        }
        else if (__result != null && __result.IsFaulted)
        {
            var baseEx = __result.Exception?.GetBaseException();
            if ((baseEx is NullReferenceException or MissingReferenceException)
                && (!IsUnityObjectAlive(__instance) || IsSceneUnloadingOrNoRun()))
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                __result = Task.CompletedTask;
            }
        }
        return null;
    }

    private static async Task WrapUnloadSafeTask(Task inner, object owner)
    {
        try
        {
            await inner;
        }
        catch (Exception ex) when ((ex is NullReferenceException or MissingReferenceException)
            && (!IsUnityObjectAlive(owner) || IsSceneUnloadingOrNoRun()))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
        }
    }

    // ── P2-08 #1：SoundCarpetHandler.PlayCarpetUnroll 安全异步替换 ──
    private static bool Wave5SoundCarpetPlayUnrollPrefix(object __instance, string targetState, int cueDelay)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || GameInspector.GetDataRun() == null)
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return false;
            }

            if (_w5SchSoundManagerField == null || _w5SchCarpetUnrollField == null
                || _w5SchLeftEndObjField == null || _w5SchRightEndObjField == null
                || _w5SchIsUnrollingLeftField == null || _w5SchIsUnrollingRightField == null)
            {
                return true;
            }

            var soundMgr = _w5SchSoundManagerField.GetValue(__instance);
            var sfxPlayer = ResolveSfxPlayer(soundMgr);
            if (!IsUnityObjectAlive(soundMgr) || !IsUnityObjectAlive(sfxPlayer))
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return false;
            }

            EnsureSfxPlayerMethods(sfxPlayer.GetType());
            if (_w5SfxPlay3Method == null || _w5SfxTriggerCue3Method == null)
            {
                return true;
            }

            _ = SafePlayCarpetUnrollAsync(__instance, targetState, cueDelay);
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static object ResolveSfxPlayer(object soundMgr)
    {
        if (soundMgr == null) return null;
        var smt = soundMgr.GetType();
        if (_w5SmSfxPlayerProp == null && _w5SmSfxPlayerField == null)
        {
            _w5SmSfxPlayerProp = smt.GetProperty("SFXPlayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_w5SmSfxPlayerProp == null)
            {
                _w5SmSfxPlayerField = smt.GetField("SFXPlayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
        }
        return _w5SmSfxPlayerProp != null ? _w5SmSfxPlayerProp.GetValue(soundMgr) : _w5SmSfxPlayerField?.GetValue(soundMgr);
    }

    private static void EnsureSfxPlayerMethods(Type sfxPlayerType)
    {
        if (_w5SfxPlay3Method != null && _w5SfxTriggerCue3Method != null) return;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        foreach (var m in sfxPlayerType.GetMethods(flags))
        {
            if (_w5SfxPlay3Method == null && m.Name == "PlaySfx")
            {
                var ps = m.GetParameters();
                if (ps.Length == 3 && ps[1].ParameterType == typeof(GameObject) && ps[2].ParameterType == typeof(string))
                {
                    _w5SfxPlay3Method = m;
                }
            }
            else if (_w5SfxTriggerCue3Method == null && m.Name == "SfxTriggerCue")
            {
                var ps = m.GetParameters();
                if (ps.Length == 3 && ps[1].ParameterType == typeof(bool) && ps[2].ParameterType == typeof(string))
                {
                    _w5SfxTriggerCue3Method = m;
                }
            }
        }
    }

    private static async Task SafePlayCarpetUnrollAsync(object handler, string targetState, int cueDelay)
    {
        FieldInfo flagField;
        FieldInfo endObjField;
        if (string.Equals(targetState, "TargetState_L", StringComparison.Ordinal))
        {
            flagField = _w5SchIsUnrollingLeftField;
            endObjField = _w5SchLeftEndObjField;
        }
        else if (string.Equals(targetState, "TargetState_R", StringComparison.Ordinal))
        {
            flagField = _w5SchIsUnrollingRightField;
            endObjField = _w5SchRightEndObjField;
        }
        else
        {
            return;
        }

        try
        {
            if (!IsUnityObjectAlive(handler)) return;
            if (flagField.GetValue(handler) is bool already && already) return;

            var soundMgr = _w5SchSoundManagerField.GetValue(handler);
            var sfxPlayer = ResolveSfxPlayer(soundMgr);
            if (!IsUnityObjectAlive(soundMgr) || !IsUnityObjectAlive(sfxPlayer)) return;

            object carpetEventRef = _w5SchCarpetUnrollField.GetValue(handler);
            var endObj = endObjField.GetValue(handler) as GameObject;
            _w5SfxPlay3Method.Invoke(sfxPlayer, new object[] { carpetEventRef, endObj, targetState });
            flagField.SetValue(handler, true);

            if (cueDelay > 0)
            {
                await Task.Delay(cueDelay);
            }

            // 切场景/终局退主菜单后组件已销毁或 Data.Run 已清空：安全早退，杜绝 0.35s 延迟 NRE
            if (!IsUnityObjectAlive(handler) || GameInspector.GetDataRun() == null)
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return;
            }

            var soundMgrAfter = _w5SchSoundManagerField.GetValue(handler);
            var sfxPlayerAfter = ResolveSfxPlayer(soundMgrAfter);
            if (!IsUnityObjectAlive(soundMgrAfter) || !IsUnityObjectAlive(sfxPlayerAfter))
            {
                flagField.SetValue(handler, false);
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return;
            }

            object carpetEventRefAfter = _w5SchCarpetUnrollField.GetValue(handler);
            _w5SfxTriggerCue3Method.Invoke(sfxPlayerAfter, new object[] { carpetEventRefAfter, true, targetState });
            flagField.SetValue(handler, false);
        }
        catch (Exception ex) when (ex is NullReferenceException or MissingReferenceException or TargetInvocationException)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
        }
        catch { }
    }

    // ── P2-08 #2：EndBattleDialog.Reset / ShowBanner 销毁空保护 ──
    private static bool Wave5EndBattleDialogResetPrefix(object __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return false;
            }

            var bannerText = _w5EbdBannerTextField?.GetValue(__instance) as TMP_Text;
            var victoryBanner = _w5EbdVictoryBannerField?.GetValue(__instance) as Component;
            var defeatBanner = _w5EbdDefeatBannerField?.GetValue(__instance) as Component;
            if (bannerText == null || victoryBanner == null || defeatBanner == null)
            {
                if (bannerText != null)
                {
                    Color c = bannerText.color;
                    c.a = 0f;
                    bannerText.color = c;
                }
                if (victoryBanner != null && victoryBanner.gameObject != null) victoryBanner.gameObject.SetActive(false);
                if (defeatBanner != null && defeatBanner.gameObject != null) defeatBanner.gameObject.SetActive(false);
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool Wave5EndBattleDialogShowBannerPrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance) || GameInspector.GetDataRun() == null)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        var victoryBanner = _w5EbdVictoryBannerField?.GetValue(__instance) as Component;
        var defeatBanner = _w5EbdDefeatBannerField?.GetValue(__instance) as Component;
        if (victoryBanner == null || defeatBanner == null)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        return true;
    }

    // ── P2-08 #3：CarpetController 存活与 Animator 空保护 ──
    private static bool Wave5CarpetUnlockPlayerSocketsPrefix(object __instance, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance)
            || GameInspector.GetDataRun() == null
            || !IsUnityObjectAlive(_w5CarpetAnimatorField?.GetValue(__instance)))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    private static bool Wave5CarpetUnlockBitmaskPrefix(object __instance, SocketedContainer unlockedSockets, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance)
            || unlockedSockets == null
            || !IsUnityObjectAlive(_w5CarpetAnimatorField?.GetValue(__instance)))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    private static bool Wave5CarpetAnimatorAliveTaskPrefix(object __instance, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance)
            || !IsUnityObjectAlive(_w5CarpetAnimatorField?.GetValue(__instance)))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    private static bool Wave5CarpetAnimateToUnlocksPrefix(object __instance, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance)
            || !IsUnityObjectAlive(_w5CarpetAnimatorField?.GetValue(__instance))
            || (_w5CarpetSoundHandlerField != null && !IsUnityObjectAlive(_w5CarpetSoundHandlerField.GetValue(__instance))))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    private static bool Wave5CarpetAnimatorAliveVoidPrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance) || !IsUnityObjectAlive(_w5CarpetAnimatorField?.GetValue(__instance)))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        return true;
    }

    // ── P2-08 #4：ClearBoardTriggerComponent.Show 存活与状态空保护 ──
    private static bool Wave5ClearBoardShowPrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance)
            || GameInspector.GetDataRun() == null
            || GameInspector.GetDataCurrentState() == null
            || !IsUnityObjectAlive(GameInspector.GetBoardManagerCached()))
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        return true;
    }

    // ── P2-08 #5：TransformManager.StartTransformVFX 泛型空安全与销毁保护 ──
    private static bool Wave5StartTransformVfxPrefixGeneric<TVfxLoop>(
        object __instance,
        Transform sourceTransform,
        ECardSize size,
        ref Task<TVfxLoop> __result)
    {
        if (!IsUnityObjectAlive(__instance)
            || !IsUnityObjectAlive(sourceTransform)
            || (int)size == 0
            || GameInspector.GetDataRun() == null
            || _w5TmVfxManagerField?.GetValue(__instance) == null)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            __result = Task.FromResult<TVfxLoop>(default);
            return false;
        }
        return true;
    }

    private static void Wave5StartTransformVfxPostfixGeneric<TVfxLoop>(
        object __instance,
        Transform sourceTransform,
        ref Task<TVfxLoop> __result)
    {
        if (__result == null || (__result.IsCompleted && !__result.IsFaulted)) return;
        __result = WrapStartTransformVfxTaskGeneric(__result, __instance, sourceTransform);
    }

    private static async Task<TVfxLoop> WrapStartTransformVfxTaskGeneric<TVfxLoop>(
        Task<TVfxLoop> inner,
        object transformMgr,
        Transform sourceTransform)
    {
        try
        {
            return await inner;
        }
        catch (Exception ex) when (ex is NullReferenceException or MissingReferenceException or ArgumentOutOfRangeException)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return default;
        }
    }

    // ── P2-08 #6：HeroBoardController.RefreshPropManager 安全异步替换 ──
    private static bool Wave5HeroBoardRefreshPropManagerPrefix(object __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return false;
            }
            if (_w5HbcPropManagerProp == null) return true;

            _ = SafeRefreshHeroBoardPropManagerAsync(__instance);
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static async Task SafeRefreshHeroBoardPropManagerAsync(object heroBoardCtrl)
    {
        try
        {
            if (!IsUnityObjectAlive(heroBoardCtrl)) return;
            if (_w5HbcPropManagerProp.GetValue(heroBoardCtrl) is not Behaviour propMgr || propMgr == null || !propMgr.isActiveAndEnabled)
                return;

            propMgr.enabled = false;
            await Task.Yield();

            if (!IsUnityObjectAlive(heroBoardCtrl) || !IsUnityObjectAlive(propMgr))
            {
                Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
                return;
            }
            propMgr.enabled = true;
        }
        catch (Exception ex) when (ex is NullReferenceException or MissingReferenceException)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
        }
        catch { }
    }

    // ── P2-08 #7：RewardController.OnSpawnComplete & CardController.UpdatePriceTag 空保护 ──
    private static bool Wave5RewardOnSpawnCompletePrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance)
            || GameInspector.GetDataRun() == null
            || GameInspector.GetDataCurrentState() == null
            || _w5CcCardDataProp?.GetValue(__instance) == null)
        {
            try
            {
                if (IsUnityObjectAlive(__instance))
                {
                    _w5RcRevealCompleteField?.SetValue(__instance, true);
                }
            }
            catch { }
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        return true;
    }

    private static bool Wave5CardControllerUpdatePriceTagPrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance)
            || GameInspector.GetDataRun() == null
            || (_w5CcGetCardDataDelegate != null ? _w5CcGetCardDataDelegate(__instance) : _w5CcCardDataProp?.GetValue(__instance)) == null)
        {
            Interlocked.Increment(ref _w5SceneUnloadNreGuardedCount);
            return false;
        }
        return true;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  P2-09：CombatState / PVPCombatState.OnEnter 兜底销毁活跃融合升级展示层
    // ════════════════════════════════════════════════════════════════════════

    private static void PatchWave5CombatFusionAbort(SafeHarmonyPatcher patcher)
    {
        try
        {
            var bmType = GameInspector.FindTypeSafe("BoardManager");
            if (bmType != null)
            {
                const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _w5BmFusionSelectedField = bmType.GetField("cardFusionToBoardSelectedAnimationDriver", anyInst);
                _w5BmFusionFusedField = bmType.GetField("cardFusionToBoardFusedAnimationDriver", anyInst);
                _w5BmFusionStashField = bmType.GetField("cardFusionToStashAnimationDriver", anyInst);
                _w5BmCardsForFuseField = bmType.GetField("cardsForFuse", anyInst);
                _w5BmSetPlayingFusionMethod = bmType.GetMethod("SetIsPlayingUpgradeOrFuseAnimation", anyInst, null, new[] { typeof(bool) }, null);
                _bmIsPlayingUpgradeOrFuseAnimProp ??= bmType.GetProperty("IsPlayingUpgradeOrFuseAnimation", anyInst);
            }

            var fusionDriverType = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.Animation.CardFusionAnimationDriver");
            if (fusionDriverType != null)
            {
                _w5FusionPlayableGraphField = fusionDriverType.GetField("_playableGraph", BindingFlags.NonPublic | BindingFlags.Instance);
                _w5FusionAnimatorCacheField = fusionDriverType.GetField("_animatorCache", BindingFlags.NonPublic | BindingFlags.Instance);
            }

            const BindingFlags declaredInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var combatStateType = GameInspector.FindTypeSafe("TheBazaar.CombatState");
            var combatOnEnter = combatStateType?.GetMethod("OnEnter", declaredInst, null, Type.EmptyTypes, null);
            if (combatOnEnter != null)
            {
                patcher.TryPatchMethod(
                    combatOnEnter,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CombatStateOnEnterPrefix)),
                    optional: true,
                    label: "Wave5.P2_09.CombatState.OnEnter");
            }

            var pvpCombatStateType = GameInspector.FindTypeSafe("TheBazaar.PVPCombatState");
            var pvpOnEnter = pvpCombatStateType?.GetMethod("OnEnter", declaredInst, null, Type.EmptyTypes, null);
            if (pvpOnEnter != null)
            {
                patcher.TryPatchMethod(
                    pvpOnEnter,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5CombatStateOnEnterPrefix)),
                    optional: true,
                    label: "Wave5.P2_09.PVPCombatState.OnEnter");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchWave5CombatFusionAbort: " + ex.Message);
        }
    }

    private static void Wave5CombatStateOnEnterPrefix(object __instance)
    {
        ForceFinishActiveCardFusionAnimationsOnMain("CombatState.OnEnter");
        bool isPvp = __instance != null && string.Equals(__instance.GetType().Name, "PVPCombatState", StringComparison.Ordinal);
        ForceCleanupUpperAreaForCombatOnMain(isPvp ? "PVPCombatState.OnEnter" : "CombatState.OnEnter", isPvp);
    }

    /// <summary>
    /// P2-09（RC-UPGRADE-FUSE-ANIM-UNINTERRUPTED-COMBAT）：进入战斗前中止所有仍活跃的 CardFusionAnimationDriver PlayableGraph，
    /// 恢复被挂起的 ItemController 动画控制器、图层、Rig 缩放/位移与卡槽归位，防止 650x650 巨型升级卡带入战斗遮屏。
    /// </summary>
    private static void ForceFinishActiveCardFusionAnimationsOnMain(string reason)
    {
        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;

            bool anyAborted = false;
            var affectedItems = new List<object>();

            FieldInfo[] driverFields = { _w5BmFusionSelectedField, _w5BmFusionFusedField, _w5BmFusionStashField };
            for (int i = 0; i < driverFields.Length; i++)
            {
                var driver = driverFields[i]?.GetValue(bm);
                if (driver == null) continue;

                // 先收集 _animatorCache 中的 ItemController 引用再恢复并清理
                if (_w5FusionAnimatorCacheField?.GetValue(driver) is IDictionary cacheDict && cacheDict.Count > 0)
                {
                    foreach (DictionaryEntry kv in cacheDict)
                    {
                        if (IsUnityObjectAlive(kv.Key))
                        {
                            affectedItems.Add(kv.Key);
                        }
                    }
                    RestoreAnimatorCacheDictionary(driver, _w5FusionAnimatorCacheField);
                    anyAborted = true;
                }

                if (_w5FusionPlayableGraphField != null && DestroyNullablePlayableGraphField(driver, _w5FusionPlayableGraphField))
                {
                    anyAborted = true;
                }
            }

            // 同步收尾正在融合中被消耗但尚未归池的临时卡展示对象
            if (_w5BmCardsForFuseField?.GetValue(bm) is IList fuseCards && fuseCards.Count > 0)
            {
                var lookup = GetStaticDataMember("CardAndSkillLookup");
                var entities = GameInspector.GetDataEntities();
                if (lookup != null)
                {
                    _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int i = 0; i < fuseCards.Count; i++)
                    {
                        var fc = fuseCards[i];
                        if (fc == null) continue;
                        var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { fc });
                        if (IsUnityObjectAlive(ctrl))
                        {
                            affectedItems.Add(ctrl);
                            // 若被消耗卡已不在实体表，立即隐藏防止巨型副卡悬浮在战场中央
                            object fcId = GameInspector.GetMember(fc, "InstanceId");
                            if (entities != null && fcId != null && !entities.Contains(fcId) && ctrl is Component fcomp && fcomp.gameObject != null)
                            {
                                fcomp.gameObject.SetActive(false);
                            }
                            anyAborted = true;
                        }
                    }
                }
            }

            for (int i = 0; i < affectedItems.Count; i++)
            {
                var ctrl = affectedItems[i];
                if (!IsUnityObjectAlive(ctrl)) continue;

                RestoreCardRuntimeAnimatorControllerIfMissing(ctrl);
                ResetCardRigPoseIfSkewed(ctrl, forceReset: true);

                try
                {
                    if (_w5CardCtrlRestoreArtLayerMethod != null && _w5CardCtrlRestoreArtLayerMethod.DeclaringType.IsInstanceOfType(ctrl))
                        _w5CardCtrlRestoreArtLayerMethod.Invoke(ctrl, null);
                    else if (_w5CardCtrlSetArtLayerDefaultMethod != null && _w5CardCtrlSetArtLayerDefaultMethod.DeclaringType.IsInstanceOfType(ctrl))
                        _w5CardCtrlSetArtLayerDefaultMethod.Invoke(ctrl, null);
                }
                catch { }

                // 解封视觉更新并归位到原卡槽
                try
                {
                    var blockM = ctrl.GetType().GetMethod("BlockVisualUpdates", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                    blockM?.Invoke(ctrl, new object[] { false });
                    var moveBackM = ctrl.GetType().GetMethod("MoveBack", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    moveBackM?.Invoke(ctrl, null);
                }
                catch { }
            }

            bool wasFlagPlaying = _bmIsPlayingUpgradeOrFuseAnimProp?.GetValue(bm) is bool pl && pl;
            if (anyAborted || wasFlagPlaying)
            {
                try { _w5BmSetPlayingFusionMethod?.Invoke(bm, new object[] { false }); } catch { }
                int cnt = Interlocked.Increment(ref _w5FusionAbortedOnCombatCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[P2-09]: 进战兜底收尾活跃融合升级动画 ({reason}, affectedItems={affectedItems.Count}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ForceFinishActiveCardFusionAnimationsOnMain: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  P2-11 + P1-14 状态点：BoardManager.HandleCardMoved & OnStateChanged 守卫
    // ════════════════════════════════════════════════════════════════════════

    private static void PatchWave5BoardMoveAndStateGuards(SafeHarmonyPatcher patcher)
    {
        try
        {
            var bmType = GameInspector.FindTypeSafe("BoardManager");
            if (bmType == null) return;

            // P2-11：HandleCardMoved(InstanceId, bool) Postfix 目标 Player(Hand) 强激活与显形
            var handleMoved = AccessTools.Method(bmType, "HandleCardMoved", new[] { typeof(InstanceId), typeof(bool) });
            if (handleMoved != null)
            {
                patcher.TryPatchMethod(
                    handleMoved,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5HandleCardMovedPostfix)),
                    optional: true,
                    label: "Wave5.P2_11.BoardManager.HandleCardMoved");
            }

            // P1-14 + 问题 #12：切入 LootState / ChoiceState / LevelUpState / EncounterState / PedestalState 稳态点手牌与选卡可见性兜底
            // 已合并至 Compat.Unified.BoardManager.OnStateChanged 单一有序入口

            // 问题 #12：监听 PlayRevealAnimations 忙态早退（HasCardsPendingRemoval / IsLoadingCardsOrCollectibles）及异步结束复核
            var playRevealAnims = AccessTools.Method(bmType, nameof(BoardManager.PlayRevealAnimations), Type.EmptyTypes);
            if (playRevealAnims != null)
            {
                patcher.TryPatchMethod(
                    playRevealAnims,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5BoardPlayRevealAnimationsPostfix)),
                    optional: true,
                    label: "Wave5.Issue12.BoardManager.PlayRevealAnimations");
            }

            // 问题 #12：打完小怪点继续（ReplayState.Exit）立即布设战后选卡揭示与可见性稳态巡检
            var replayExit = AccessTools.Method(typeof(ReplayState), nameof(ReplayState.Exit), Type.EmptyTypes);
            if (replayExit != null)
            {
                patcher.TryPatchMethod(
                    replayExit,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5ReplayExitSelectionVisibilityPostfix)),
                    optional: true,
                    label: "Wave5.Issue12.ReplayState.Exit.SelectionVisibility");
            }

            // 问题 #13：PvP 战中顶栏对手头像锚点归正守卫（AssignNewEncounterToPortrait / SetPortraitFrame）
            _w5BmOpponentPortraitBattleField = bmType.GetField("opponentPortraitBattle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var assignPortrait = AccessTools.Method(bmType, nameof(BoardManager.AssignNewEncounterToPortrait));
            if (assignPortrait != null)
            {
                patcher.TryPatchMethod(
                    assignPortrait,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5AssignNewEncounterToPortraitPostfix)),
                    optional: true,
                    label: "Wave5.Issue13.BoardManager.AssignNewEncounterToPortrait");
            }

            var setPortraitFrame = AccessTools.Method(bmType, "SetPortraitFrame", new[] { typeof(bool), typeof(bool) })
                ?? AccessTools.Method(bmType, "SetPortraitFrame");
            if (setPortraitFrame != null)
            {
                patcher.TryPatchMethod(
                    setPortraitFrame,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave5SetPortraitFramePostfix)),
                    optional: true,
                    label: "Wave5.Issue13.BoardManager.SetPortraitFrame");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchWave5BoardMoveAndStateGuards: " + ex.Message);
        }
    }

    /// <summary>
    /// P2-11（RC-DRIVER-CLOSED-STASH-MOVE-INACTIVE）：当卡牌移入目标 section == Player（Hand）时，
    /// 无论 movedLocally 为 true/false，一律兜底强置目标卡牌 GameObject.SetActive(true) 与 ShowCard(true)，
    /// 彻底根治从关闭态 Stash 直移至 Hand 后 3D 卡永久隐身留空蓝毯。
    /// </summary>
    private static void Wave5HandleCardMovedPostfix(InstanceId instanceId)
    {
        try
        {
            var entities = GameInspector.GetDataEntities();
            var lookup = GameInspector.GetDataLookup();
            if (entities == null || lookup == null || !entities.Contains(instanceId)) return;

            var cardObj = entities[instanceId];
            if (cardObj is not ICard ic || ic.Type != ECardType.Item)
                return;

            bool isHand = ic.Section == EInventorySection.Hand;
            bool isStash = ic.Section == EInventorySection.Stash;
            if (!isHand && !isStash)
                return;

            var ctrl = GameInspector.GetCardControllerFast(lookup, cardObj);
            if (ctrl == null)
            {
                _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { cardObj });
            }
            if (ctrl is not Component comp || comp == null || comp.gameObject == null) return;

            if (isStash)
            {
                // 对称守卫：卡片归入 Storage 且背包处于关闭态（!Data.IsStorageOpen，非正常开包动画中）时，
                // 若原版 !movedLocally 等路径将 GO 激活为 true，立即隐藏防止大卡框架穿透露在上方野怪后方。
                if (Data.IsStorageOpen) return;
                if (CardController.IsAnyCardDragging && ReferenceEquals(CardController.DraggedCard, cardObj)) return;

                if (_w5CardCtrlGetBoardSectionIntDelegate != null && _w5StorageBoardSectionIntValue != int.MinValue)
                {
                    if (_w5CardCtrlGetBoardSectionIntDelegate(ctrl) != _w5StorageBoardSectionIntValue)
                        return;
                }
                else
                {
                    object boardSec = _w5CardCtrlBoardSectionField != null
                        ? _w5CardCtrlBoardSectionField.GetValue(ctrl)
                        : GameInspector.GetMember(ctrl, "boardSection");
                    if (boardSec != null && !string.Equals(boardSec.ToString(), "Storage", StringComparison.Ordinal))
                        return;
                }

                if (comp.gameObject.activeSelf)
                {
                    comp.gameObject.SetActive(false);
                    int hiddenCnt = Interlocked.Increment(ref _w5MovedClosedStashHiddenCount);
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[P2-11]: 关包态移入 Storage 卡牌 {instanceId} 兜底隐藏防穿透 (count={hiddenCnt})");
                }
                return;
            }

            // 确认归属玩家区（BazaarBoard.ESections.Player）：通过预编译无装箱整型比对彻底消除 Enum.ToString() 分配
            if (_w5CardCtrlGetBoardSectionIntDelegate != null && _w5PlayerBoardSectionIntValue != int.MinValue)
            {
                if (_w5CardCtrlGetBoardSectionIntDelegate(ctrl) != _w5PlayerBoardSectionIntValue)
                    return;
            }
            else
            {
                object boardSec = _w5CardCtrlBoardSectionField != null
                    ? _w5CardCtrlBoardSectionField.GetValue(ctrl)
                    : GameInspector.GetMember(ctrl, "boardSection");
                if (boardSec != null && !string.Equals(boardSec.ToString(), "Player", StringComparison.Ordinal))
                    return;
            }

            bool wasInactive = !comp.gameObject.activeSelf;
            if (wasInactive)
            {
                comp.gameObject.SetActive(true);
            }

            EnsureCardControllerVisibleCache(ctrl);
            bool wasInvisible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool vis && !vis;
            if (wasInactive || wasInvisible)
            {
                ForceShowCardController(ctrl);
                int cnt = Interlocked.Increment(ref _w5MovedHandReactivatedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[P2-11]: 移入 Hand 卡牌 {instanceId} 兜底激活并显形 (wasInactive={wasInactive}, wasInvisible={wasInvisible}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.Wave5HandleCardMovedPostfix: " + ex.Message);
        }
    }

    private static void Wave5HandVisibilityOnStateChangedPostfix(object obj)
    {
        try
        {
            if (obj == null) return;
            var cur = GameInspector.GetMember(obj, "CurrentState");
            string curStateName = cur?.GetType().Name ?? "";
            if (IsSelectionRecoveryAppState(curStateName))
            {
                Interlocked.Increment(ref _w5PvpPortraitCheckSeq);
                ScheduleWave5HandVisibilitySettleSweep(curStateName);
            }
            else
            {
                // 离开选卡/布阵态（例如进战/进回放/终局）立即取消在途延迟巡检
                Interlocked.Increment(ref _w5HandVisibilitySweepSeq);
                Interlocked.Increment(ref _w5PostRevealVerifySeq);
                if (curStateName is "PVPCombatState" or "ReplayState")
                {
                    ScheduleWave5PvpPortraitAnchorCheck("OnStateChanged:" + curStateName);
                }
                else
                {
                    Interlocked.Increment(ref _w5PvpPortraitCheckSeq);
                }
            }
        }
        catch { }
    }

    private static void Wave5AssignNewEncounterToPortraitPostfix(BoardManager __instance)
    {
        try
        {
            EnsurePvpBattlePortraitAnchoredOnMain(__instance, "AssignNewEncounterToPortrait");
        }
        catch { }
    }

    private static void Wave5SetPortraitFramePostfix(BoardManager __instance, bool isCombat)
    {
        try
        {
            if (isCombat)
            {
                EnsurePvpBattlePortraitAnchoredOnMain(__instance, "SetPortraitFrame(true)");
            }
        }
        catch { }
    }

    private static void Wave5ReplayExitSelectionVisibilityPostfix()
    {
        try
        {
            ScheduleWave5HandVisibilitySettleSweep("ReplayState.Exit");
        }
        catch { }
    }

    private static void Wave5BoardPlayRevealAnimationsPostfix(BoardManager __instance, Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            string curStateName = GameInspector.GetAppStateName();
            if (!IsSelectionRecoveryAppState(curStateName)) return;

            if (__result == null || __result.IsCompleted)
            {
                if (__instance.HasCardsToReveal())
                {
                    // PlayRevealAnimations 因 HasCardsPendingRemoval / IsLoadingCardsOrCollectibles 提前返回：
                    // 立即布设多点稳态巡检，待清场/发卡结束后自动补翻与自愈
                    ScheduleWave5HandVisibilitySettleSweep($"PlayRevealEarlyReturn:{curStateName}");
                }
                else
                {
                    ScheduleWave5PostRevealVerify($"PlayRevealSync:{curStateName}");
                }
                return;
            }

            long simVer = Volatile.Read(ref _gameSimVersion);
            _ = __result.ContinueWith(_ =>
            {
                if (Volatile.Read(ref _gameSimVersion) != simVer) return;
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _gameSimVersion) != simVer) return;
                    string stateNow = GameInspector.GetAppStateName();
                    if (!IsSelectionRecoveryAppState(stateNow)) return;
                    ScheduleWave5PostRevealVerify($"PlayRevealAsync:{stateNow}");
                });
            }, TaskScheduler.Default);
        }
        catch { }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  P3-05（RC-PORTRAIT-FAST-EXIT-RACE）：商人/祭坛/战利品立绘被延迟 ClearPortrait 或 Resume 跳过误删兜底恢复
    // ════════════════════════════════════════════════════════════════════════

    private static bool IsWave5PortraitRecoveryAppState(string stateName)
        => string.Equals(stateName, "EncounterState", StringComparison.Ordinal)
           || string.Equals(stateName, "CombatState", StringComparison.Ordinal)
           || string.Equals(stateName, "PedestalState", StringComparison.Ordinal)
           || string.Equals(stateName, "LootState", StringComparison.Ordinal);

    private static bool IsWave5PortraitRecoveryRunState(ERunState runState)
        => runState is ERunState.Encounter or ERunState.Combat or ERunState.Pedestal or ERunState.Loot;

    private static void Wave5EncounterStatePortraitOnStateChangedPostfix(object obj)
    {
        try
        {
            if (obj == null) return;
            var cur = GameInspector.GetMember(obj, "CurrentState");
            string curStateName = cur?.GetType().Name ?? "";
            if (!IsWave5PortraitRecoveryAppState(curStateName))
            {
                Interlocked.Increment(ref _w5EncounterPortraitSeq);
                return;
            }

            int seq = Interlocked.Increment(ref _w5EncounterPortraitSeq);
            // 覆盖前店 ClearBoardTriggerComponent.Show() 600ms 延迟 ClearPortrait、Resume 跳 EncounterPlacedEvent 及奇遇链式切换窗口（300ms / 750ms 双点复核）
            foreach (int delayMs in new[] { 300, 750 })
            {
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _w5EncounterPortraitSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => RecoverMissingEncounterPortraitOnMain(seq, $"{curStateName}Enter({delayMs}ms)"));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void Wave5ClearPortraitPostfix()
    {
        try
        {
            if (_w5RecoveringEncounterPortrait) return;
            var curAppState = GameInspector.GetCurrentAppState();
            string curAppName = curAppState?.GetType().Name ?? "";
            if (!string.Equals(curAppName, "EncounterState", StringComparison.Ordinal)
                && !string.Equals(curAppName, "PedestalState", StringComparison.Ordinal)
                && !string.Equals(curAppName, "LootState", StringComparison.Ordinal))
                return;

            Guid encId = GameInspector.GetDataCurrentEncounterIdGuid();
            if (encId == Guid.Empty)
                return;

            int seq = Volatile.Read(ref _w5EncounterPortraitSeq);
            // 延后至下一帧与 120ms 后复核：若属 AssignNewEncounterToPortrait 内合法切换则下一帧已有新立绘；
            // 若属前店 600ms 延迟 ClearPortrait 误删则立绘为空，立即触发 EnsureCurrentEncounterPortraitAsync() 恢复！
            MainThreadDispatcher.Enqueue(() => RecoverMissingEncounterPortraitOnMain(seq, "ClearPortraitNextFrame"));
            _ = Task.Delay(120).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _w5EncounterPortraitSeq) != seq) return;
                MainThreadDispatcher.Enqueue(() => RecoverMissingEncounterPortraitOnMain(seq, "ClearPortraitDelayed(120ms)"));
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void RecoverMissingEncounterPortraitOnMain(int expectedSeq, string reason)
    {
        try
        {
            if (Volatile.Read(ref _w5EncounterPortraitSeq) != expectedSeq) return;
            if (_w5RecoveringEncounterPortrait) return;

            var curAppState = GameInspector.GetCurrentAppState();
            string curAppName = curAppState?.GetType().Name ?? "";
            if (!IsWave5PortraitRecoveryAppState(curAppName))
                return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState
                || !IsWave5PortraitRecoveryRunState(runState))
                return;

            Guid encId = GameInspector.GetDataCurrentEncounterIdGuid();
            if (encId == Guid.Empty)
                return;

            var curPortrait = GameInspector.GetDataCurrentEncounterController();
            bool portraitHealthy = false;
            if (curPortrait is Component pComp && pComp != null && pComp.gameObject != null && pComp.gameObject.activeInHierarchy)
            {
                var pCard = _w5CcGetCardDataDelegate != null
                    ? _w5CcGetCardDataDelegate(curPortrait)
                    : GameInspector.GetMember(curPortrait, "CardData");
                if (pCard is ICard pic)
                {
                    if (pic.TemplateId == encId) portraitHealthy = true;
                }
                else if (pCard != null && GameInspector.GetMember(pCard, "TemplateId") is Guid pTplId && pTplId == encId)
                {
                    portraitHealthy = true;
                }
            }
            if (portraitHealthy) return;

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;

            _w5BmEnsurePortraitAsyncMethod ??= AccessTools.Method(bm.GetType(), "EnsureCurrentEncounterPortraitAsync", Type.EmptyTypes);
            if (_w5BmEnsurePortraitAsyncMethod == null) return;

            _w5RecoveringEncounterPortrait = true;
            if (_w5BmEnsurePortraitAsyncMethod.Invoke(bm, null) is Task task)
            {
                _ = ObserveRecoverPortraitTask(task);
            }
            else
            {
                _w5RecoveringEncounterPortrait = false;
            }

            int cnt = Interlocked.Increment(ref _w5EncounterPortraitRecoveredCount);
            BazaarLauncherPlugin.Log?.LogInfo(
                $"CompatAuditPatch[P3-05]: 检测到 {curAppName} 顶栏遭遇立绘缺失 (encId={encId}, reason={reason}, count={cnt})，已补调 EnsureCurrentEncounterPortraitAsync()");
        }
        catch (Exception ex)
        {
            _w5RecoveringEncounterPortrait = false;
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RecoverMissingEncounterPortraitOnMain: " + ex.Message);
        }
    }

    private static async Task ObserveRecoverPortraitTask(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch[P3-05]: EnsureCurrentEncounterPortraitAsync 异常已捕获: " + ex.Message);
        }
        finally
        {
            _w5RecoveringEncounterPortrait = false;
        }
    }
}
