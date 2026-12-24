using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using BazaarLauncher.Core;

namespace BazaarLauncher;

/// <summary>
/// V15.3 用户反馈 6 项问题客户端专项修复补丁：
///   1. 问题 2：GameplayMessageController（格子满/金币不足/不可出售等浮窗提示）补齐 CJK 中文字体，根治 □□□ 豆腐块；
///   2. 问题 1：BoardManager 补齐 Encounter/LevelUp/Loot/Pedestal 阶段的待删卡前置清理、禁用碰撞体宽度归零防错位、以及通用货架翻牌看门狗；
///   3. 问题 5B：ProcessCardSpawnedEvents 前置解锁 Opponent（及 Player）容器槽位掩码，并在战斗与异步发卡结束后强制揭示对手物品，杜绝对手物品不可见；
///   4. 问题 6：Resume 重连时强制 PlayerSkillPresentationManager.Initialize 批量重建技能、并在加载完成后巡检补救被隐藏/遗漏的手牌物品与技能。
/// </summary>
internal static partial class CompatAuditPatch
{
    private static int _userFeedbackPatchedCount;
    private static int _gameplayMsgFontFixedCount;
    private static int _layoutColliderGuardCount;
    private static int _opponentCardsForceShownCount;
    private static int _resumeCardsRecoveredCount;
    private static int _resumeSkillsRecoveredCount;
    private static int _js01StartingSocketEffectsRecoveredCount;
    private static int _js01StartingItemsRecoveredCount;
    private static int _js01StartingSkillsRecoveredCount;
    private static int _generalShelfWatchdogSeq;
    private static int _opponentRevealSweepSeq;
    private static int _resumeReconcileSeq;
    private static int _js01ReconcileSeq;
    private static int _js01RunEpoch;
    private static int _js01ReconcileInFlight;
    private static float _js01StartupWindowUntil;
    private static readonly object _js01ReconcileLock = new();
    private static readonly HashSet<string> _js01ReconciledRunKeys = new(StringComparer.Ordinal);

    // ── GameplayMessageController 反射与私有 CJK 字体缓存 ──
    private static FieldInfo _gmcTextObjectField;
    private static TMP_FontAsset _gmcPrivateOsCjkFont;
    private static bool _gmcOsFontAttempted;

    // ── BoardManager 布局/显隐/对手/技能反射缓存 ──
    private static PropertyInfo _bmCurrentStateProp;
    private static PropertyInfo _bmIsInitializedProp;
    private static PropertyInfo _bmIsCarpetUnrollingProp;
    private static PropertyInfo _bmIsUpdatingSkillBoardProp;
    private static MethodInfo _bmMarkBoardAsDirtyMethod;
    private static MethodInfo _bmShowOpponentCardsMethod;
    private static MethodInfo _bmSpawnCardsMethod;
    private static PropertyInfo _appStateSimHandlersProcessingProp;
    private static PropertyInfo _appStateGameSimHandlerProcessingProp;
    private static FieldInfo _appStateCachedRunInitializedField;
    private static MethodInfo _seCheckInitialSocketStateMethod;
    private static PropertyInfo _cardSectionProp;
    private static FieldInfo _bmCardsBeingSpawnedField;
    private static FieldInfo _bmCardsBeingDealtField;
    private static PropertyInfo _bmIsUpdatingBoardProp;
    private static FieldInfo _bmIsRevealingField;
    private static PropertyInfo _bmIsRevealingProp;
    private static FieldInfo _bmIsLoadingCollectiblesField;
    private static FieldInfo _bmSkillsForPlayerPresField;
    private static FieldInfo _bmSkillsForOpponentPresField;
    private static int _spawnCardsQueueCleanedCount;
    private static PropertyInfo _dataCanWeDisplaySeqNodesProp;
    private static PropertyInfo _dataIsStorageOpenProp;
    private static MethodInfo _cardRemovalHasPendingMethod;
    private static MethodInfo _tiTryProcessPendingRemovalMethod;
    private static MethodInfo _lookupGetSkillProxiesMethod;
    private static MethodInfo _playerSpmInitMethod;
    private static PropertyInfo _ufCardCtrlIsVisibleProp;
    private static MethodInfo _ufCardCtrlShowCardMethod;
    private static FieldInfo _ufCardCtrlAnimatorField;
    private static PropertyInfo _ufCardCtrlAnimatorProp;
    private static FieldInfo _ufAnimCardFaceUpParamField;
    private static MethodInfo _ufAnimatorSetBoolHashMethod;
    private static MethodInfo _ufAnimatorSetBoolStrMethod;
    private static Type _ufUnityColliderType;
    private static PropertyInfo _ufColliderEnabledProp;
    private static Func<object, bool> _ufColliderGetEnabledDelegate;
    private static Action<object, bool> _ufColliderSetEnabledDelegate;
    private static MethodInfo _ufPhysicsSyncTransformsMethod;
    private static Action _ufPhysicsSyncTransformsDelegate;
    // 性能优化：仅在 StartRunFinalize 后的 Resume 启动窗口内才于 PlayRevealAnimations 后执行完整性巡检，常规局内翻牌零巡检
    private static float _resumeIntegritySweepWindowUntil;
    // 跨天/衍生玩家物品生成后的轻量显隐与控制器自愈序列号及活跃时间窗（覆盖 PvP 战后 CombatDespawnSim 混发 CardSpawned + CardDealt + 新日过场场景）
    private static int _playerSpawnSweepSeq;
    private static float _playerSpawnSweepWindowUntil;

    // 问题 7 & 7+：商店融合 OnCardFusedHandler 早退清残影 & SocketOperations 跨区落槽去重句柄
    private static FieldInfo _bmCardsForFuseField;
    private static MethodInfo _cardRemovalGetPendingMethod;
    private static MethodInfo _cardRemovalAddCardPendingMethod;
    private static MethodInfo _itemCtrlUpdateCardMethod;
    private static int _fusedEarlyReturnSweepSeq;
    private static int _fusedEarlyReturnCleanedCount;
    private static int _socketOpsDifferentCarpetDedupedCount;

    // 方案 B（PC-P0-1/2/3 & PC-P1-1）：防拖拽/动画/切仓竞态守卫及 MoveCardCommand 前置去重反射句柄
    private static PropertyInfo _ufCardCtrlIsAnyDraggingProp;
    private static PropertyInfo _bmStorageMovingProp;
    private static PropertyInfo _bmIsUpdatingPresentationProp;
    private static FieldInfo _bmIsUpdatingPresentationField;
    private static FieldInfo _bmIsRemovingCardsField;
    private static PropertyInfo _appStateIsWaitingForServerProp;
    private static int _moveCardCommandDedupedCount;
    private static int _processCardMovedSyncedCount;

    // B002：GetOpponentBoardTargets 溢出兜底 + PlayRevealAnimations 忙态跳过即时补翻标记
    private static FieldInfo _bmOpponentBoardTargetsField;
    private static volatile bool _ufRevealSkippedWhileBusy;
    private static float _ufRevealSkippedAtRealtime = -100f;
    private static float _ufLastImmediateRevealRetryRealtime = -100f;
    private static int _ufOpponentTargetOverflowGuardedCount;
    private static int _ufImmediateRevealRetriedCount;

    /// <summary>D4-P1-8：插件卸载时在主线程释放动态 CJK 字体图集、材质与字体资产 GPU 显存。</summary>
    internal static void ReleasePrivateCjkFontOnMain()
    {
        DestroyTmpFontAssetWithGpuResources(ref _gmcPrivateOsCjkFont);
        _gmcOsFontAttempted = false;
    }

    private static void DestroyTmpFontAssetWithGpuResources(ref TMP_FontAsset fa)
    {
        if (fa == null) return;
        try
        {
            if (fa.atlasTextures != null)
            {
                for (int i = 0; i < fa.atlasTextures.Length; i++)
                {
                    if (fa.atlasTextures[i] != null)
                    {
                        try { UnityEngine.Object.Destroy(fa.atlasTextures[i]); } catch { }
                    }
                }
            }
            if (fa.material != null)
            {
                try { UnityEngine.Object.Destroy(fa.material); } catch { }
            }
            try { UnityEngine.Object.Destroy(fa); } catch { }
        }
        catch { }
        fa = null;
    }

    /// <summary>切场/结束对局/热卸载时递增看门狗序列号，取消全部尚未触发的延迟主线程回调。</summary>
    private static void CancelPendingRunScopedWatchdogs()
    {
        Interlocked.Increment(ref _hour6WatchdogSeq);
        Interlocked.Increment(ref _generalShelfWatchdogSeq);
        Interlocked.Increment(ref _opponentRevealSweepSeq);
        Interlocked.Increment(ref _playerSpawnSweepSeq);
        Interlocked.Increment(ref _resumeReconcileSeq);
        Interlocked.Increment(ref _js01ReconcileSeq);
        Interlocked.Increment(ref _fusedEarlyReturnSweepSeq);
        _resumeIntegritySweepWindowUntil = 0f;
        _playerSpawnSweepWindowUntil = 0f;
        _js01StartupWindowUntil = 0f;
        CancelWave5Watchdogs();
    }

    /// <summary>JS-01：随 Data.ResetRunData / 切场 / 局结束 / 热卸载清理开局实体补建幂等缓存与防重入标记。</summary>
    private static void ClearStartingEntitiesReconcileCaches()
    {
        Interlocked.Increment(ref _js01ReconcileSeq);
        Interlocked.Increment(ref _js01RunEpoch);
        Interlocked.Exchange(ref _js01ReconcileInFlight, 0);
        _js01StartupWindowUntil = 0f;
        lock (_js01ReconcileLock)
        {
            _js01ReconciledRunKeys.Clear();
        }
    }

    private static void PatchUserFeedbackFixes(SafeHarmonyPatcher patcher)
    {
        int before = patcher.SucceededCount;

        // ── A. 问题 2：GameplayMessageController CJK 字体修复（根治格子满提示 □□□）──
        try
        {
            var gmcType = AccessTools.TypeByName("TheBazaar.GameplayMessageController");
            if (gmcType != null)
            {
                _gmcTextObjectField = gmcType.GetField("textObject", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                var initMethod = AccessTools.Method(gmcType, "Init");
                if (initMethod != null)
                {
                    patcher.TryPatchMethod(initMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameplayMessageInitPostfix)),
                        optional: true,
                        label: "UserFix.GameplayMessageController.Init");
                }
                var showMethod = AccessTools.Method(gmcType, "ShowNotification", new[] { typeof(string) });
                if (showMethod != null)
                {
                    patcher.TryPatchMethod(showMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameplayMessageShowNotificationPrefix)),
                        optional: true,
                        label: "UserFix.GameplayMessageController.ShowNotification");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.GameplayMessage: " + ex.Message);
        }

        // ── B. 问题 1 & 5B & 6：BoardManager 布局防错位、待删清理、对手显隐与 Resume 技能/手牌修复 ──
        try
        {
            var bmType = GameInspector.FindTypeSafe("BoardManager");
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType != null)
            {
                _dataCanWeDisplaySeqNodesProp = dataType.GetProperty("CanWeDisplaySequenceNodes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _dataIsStorageOpenProp = dataType.GetProperty("IsStorageOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }

            if (bmType != null)
            {
                const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _bmCurrentStateProp = bmType.GetProperty("CurrentState", instFlags);
                _bmIsInitializedProp = bmType.GetProperty("IsInitialized", instFlags);
                _bmIsCarpetUnrollingProp = bmType.GetProperty("IsCarpetUnrolling", instFlags);
                _bmIsUpdatingSkillBoardProp = bmType.GetProperty("IsUpdatingSkillBoard", instFlags);
                _bmMarkBoardAsDirtyMethod = bmType.GetMethod("MarkBoardAsDirty", instFlags, null, Type.EmptyTypes, null);
                _bmHasCardsToRevealMethod ??= AccessTools.Method(bmType, "HasCardsToReveal", Type.EmptyTypes);
                _bmShowOpponentCardsMethod = bmType.GetMethod("ShowOpponentCards", instFlags);
                _bmCardsBeingSpawnedField = bmType.GetField("_cardsBeingSpawned", instFlags);
                _bmCardsBeingDealtField = bmType.GetField("_cardsBeingDealt", instFlags);
                _bmIsUpdatingBoardProp = bmType.GetProperty("IsUpdatingBoard", instFlags);
                // BoardManager.cs:370/374 中 _isRevealing 与 _isLoadingCollectibles 均为私有字段（IsRevealing 为只读属性）
                _bmIsRevealingField = bmType.GetField("_isRevealing", instFlags);
                _bmIsRevealingProp = bmType.GetProperty("IsRevealing", instFlags);
                _bmIsLoadingCollectiblesField = bmType.GetField("_isLoadingCollectibles", instFlags);
                _bmSkillsForPlayerPresField = bmType.GetField("skillsForPlayerPresentation", instFlags);
                _bmSkillsForOpponentPresField = bmType.GetField("skillsForOpponentPresentation", instFlags);
                _bmCardsForFuseField = bmType.GetField("cardsForFuse", instFlags);
                _bmStorageMovingProp = bmType.GetProperty("StorageMoving", instFlags);
                _bmIsUpdatingPresentationProp = bmType.GetProperty("isUpdatingPresentation", instFlags);
                _bmIsUpdatingPresentationField = bmType.GetField("isUpdatingPresentation", instFlags);
                _bmIsRemovingCardsField = bmType.GetField("_isRemovingCards", instFlags);
                _bmIsPlayingUpgradeOrFuseAnimProp ??= bmType.GetProperty("IsPlayingUpgradeOrFuseAnimation", instFlags);
                _bmIsProcessingUpgradeProp ??= bmType.GetProperty("IsProcessingUpgradeOrFuseOrEnchant", instFlags);
                _bmOpponentBoardTargetsField = bmType.GetField("opponentBoardTargets", instFlags);

                // 1. 待删卡清理扩展至 Encounter / LevelUp / Loot / Pedestal（防止旧货架卡与新选项/商店卡错位重叠）
                var pendingRemovalMethod = AccessTools.Method(bmType, "ProcessPendingRemovalBeforeChoiceLayout", new[] { typeof(bool) });
                if (pendingRemovalMethod != null)
                {
                    patcher.TryPatchMethod(pendingRemovalMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessPendingRemovalBeforeLayoutPrefix)),
                        optional: true,
                        label: "UserFix.BoardManager.ProcessPendingRemovalBeforeChoiceLayout");
                }

                // 2. 布局宽度计算与等距排版时防护禁用碰撞体（bounds.size.x == 0 导致错位/堆叠），优先以强类型 IEnumerable __0 接参消除 object[] __args 装箱
                var getWidthMethod = bmType.GetMethod("GetCombinedWidthOfCardsToLayout", instFlags);
                if (getWidthMethod != null)
                {
                    var wPs = getWidthMethod.GetParameters();
                    MethodInfo wPrefix = (wPs.Length > 0 && typeof(IEnumerable).IsAssignableFrom(wPs[0].ParameterType))
                        ? AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPrefixTyped))
                        : AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPrefix));
                    patcher.TryPatchMethod(getWidthMethod,
                        prefix: wPrefix,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.GetCombinedWidthOfCardsToLayout");
                }
                var layoutEvenMethod = bmType.GetMethod("LayoutChoicesEvenlySpaced", instFlags);
                if (layoutEvenMethod != null)
                {
                    patcher.TryPatchMethod(layoutEvenMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutChoicesEvenlySpacedUnifiedPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutChoicesEvenlySpacedGuardPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.LayoutChoicesEvenlySpaced");
                }

                // 2a-2. B002：GetOpponentBoardTargets(int cardCount) 超过 10 时原版返回 null 导致 SpawnCard 整店跳过（首店全空）
                var getOppTargetsMethod = AccessTools.Method(bmType, "GetOpponentBoardTargets", new[] { typeof(int) });
                if (getOppTargetsMethod != null)
                {
                    patcher.TryPatchMethod(getOppTargetsMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerGetOpponentBoardTargetsPostfix)),
                        optional: true,
                        label: "UserFix.B002.BoardManager.GetOpponentBoardTargets");
                }

                // 2b. 问题 #13：补挂 BoardManager.LayoutChoicesChoice(in List<Card>)，前置卡槽回挂 + 无条件 Physics.SyncTransforms()，
                //     后置以确定性本地坐标归一化彻底根治“世界 Z 写局部 Z / 零宽碰撞体”导致的 ChoiceState 头像错位
                var layoutChoiceMethod = bmType.GetMethod("LayoutChoicesChoice", instFlags);
                if (layoutChoiceMethod != null)
                {
                    patcher.TryPatchMethod(layoutChoiceMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutChoicesChoiceGuardPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutChoicesChoiceGuardPostfix)),
                        optional: true,
                        label: "UserFix.Issue13.BoardManager.LayoutChoicesChoice");
                }

                // 3. SpawnCards：Resume 期间强制走技能快照批量 Initialize，并挂载 Finalizer 兜底清理 skillsForPlayerPresentation 与 IsUpdatingSkillBoard (P1-11)
                //    兼容正式服 6 参与 S21 PTR 7 参重载（第 7 参为 bool deferToNextFrame = true）
                foreach (var m in bmType.GetMethods(instFlags))
                {
                    if (m.Name != "SpawnCards") continue;
                    var ps = m.GetParameters();
                    if (ps.Length >= 6 && ps[5].ParameterType == typeof(bool))
                    {
                        _bmSpawnCardsMethod = m;
                        patcher.TryPatchMethod(m,
                            prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerSpawnCardsPrefix)),
                            finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerSpawnCardsFinalizer)),
                            optional: true,
                            label: "UserFix.BoardManager.SpawnCards");
                        break;
                    }
                }

                // 4. PlayRevealAnimations 前置记录忙态跳过标记 + 结束后补一次 Resume 手牌与对手物品显隐巡检
                var playRevealMethod = AccessTools.Method(bmType, "PlayRevealAnimations");
                if (playRevealMethod != null)
                {
                    patcher.TryPatchMethod(playRevealMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerPlayRevealPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerPlayRevealPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.PlayRevealAnimations");
                }

                // 4b. 问题 7+：商店二合一融合 OnCardFusedHandler 早退时，源卡进 CardsPendingRemoval 却永不触发清理，此处补兜底清理残影
                var onCardFusedMethod = bmType.GetMethod("OnCardFusedHandler", instFlags, null, new[] { typeof(GameSimEventCardFused) }, null);
                if (onCardFusedMethod != null)
                {
                    patcher.TryPatchMethod(onCardFusedMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerOnCardFusedEarlyReturnPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.OnCardFusedHandler");
                }
            }

            // 5. 新日过场动画结束（NewDayTransitionController.Close）后，若近期发生过玩家物品生成，确保复检一次显隐
            var newDayCtrlType = GameInspector.FindTypeSafe("NewDayTransitionController");
            var newDayCloseMethod = newDayCtrlType?.GetMethod("Close", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (newDayCloseMethod != null)
            {
                patcher.TryPatchMethod(newDayCloseMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(NewDayTransitionClosePostfix)),
                    optional: true,
                    label: "UserFix.NewDayTransitionController.Close");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.BoardManager: " + ex.Message);
        }

        // ── C. 问题 5B & 6：GameSimHandler.ProcessCardSpawnedEvents 前置解锁槽位掩码 + 通用看门狗 ──
        try
        {
            var gshType = AccessTools.TypeByName("TheBazaar.GameSimHandler");
            if (gshType != null)
            {
                var procSpawned = gshType.GetMethod("ProcessCardSpawnedEvents", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (procSpawned != null)
                {
                    patcher.TryPatchMethod(procSpawned,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardSpawnedEventsUnlockPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardSpawnedEventsSweepPostfix)),
                        optional: true,
                        label: "UserFix.GameSimHandler.ProcessCardSpawnedEvents");
                }
                var procDealt = gshType.GetMethod("ProcessCardDealtEvents", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (procDealt != null)
                {
                    patcher.TryPatchMethod(procDealt,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardDealtGeneralWatchdogPostfix)),
                        optional: true,
                        label: "UserFix.GameSimHandler.ProcessCardDealtEvents");
                }
                // PC-P0-1：服务端移牌事件 ProcessCardMovedEvents 仅改 Card 元数据不搬 Sockets[]，补齐 Postfix 同步 Hand/Stash 容器
                var procMoved = gshType.GetMethod("ProcessCardMovedEvents", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (procMoved != null)
                {
                    patcher.TryPatchMethod(procMoved,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardMovedEventsSyncContainersPostfix)),
                        optional: true,
                        label: "UserFix.GameSimHandler.ProcessCardMovedEvents");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.GameSimHandler: " + ex.Message);
        }

        // ── D. 问题 6 & JS-01：StartRunAppState.FinalizeRunInitialization 结束后执行开局预生成实体差量补建与 Resume 完整性自愈 ──
        try
        {
            var appStateType = AccessTools.TypeByName("TheBazaar.AppState");
            if (appStateType != null)
            {
                const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                _appStateSimHandlersProcessingProp = appStateType.GetProperty("SimHandlersProcessing", staticFlags);
                _appStateGameSimHandlerProcessingProp = appStateType.GetProperty("GameSimHandlerProcessing", staticFlags);
                _appStateCachedRunInitializedField = appStateType.GetField("_cachedRunInitialized", staticFlags);
                _appStateIsWaitingForServerProp = appStateType.GetProperty("IsWaitingForServerResponse", staticFlags);

                // PC-P1-1：前置跨区+同区容器去重到 AppState.MoveCardCommand Prefix（早于 CardOperationUtility.MoveItem:76 满格拦截与回滚快照）
                MethodInfo moveCardCmdMethod = null;
                foreach (var m in appStateType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "MoveCardCommand") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 3
                        && ps[1].ParameterType == typeof(List<EContainerSocketId>)
                        && ps[2].ParameterType == typeof(EInventorySection))
                    {
                        moveCardCmdMethod = m;
                        break;
                    }
                }
                if (moveCardCmdMethod != null)
                {
                    patcher.TryPatchMethod(moveCardCmdMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(AppStateMoveCardCommandPrefix)),
                        optional: true,
                        label: "UserFix.AppState.MoveCardCommand");
                }
            }
            var cardCtrlStaticType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
            if (cardCtrlStaticType != null)
            {
                _ufCardCtrlIsAnyDraggingProp = cardCtrlStaticType.GetProperty("IsAnyCardDragging", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            var socketEffectCtrlType = GameInspector.FindTypeSafe("SocketEffectController", "TheBazaar.SocketEffectController");
            _seCheckInitialSocketStateMethod = socketEffectCtrlType?.GetMethod("CheckInitialSocketState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            var clientCardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            _cardSectionProp = clientCardType?.GetProperty("Section", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            var startRunType = AccessTools.TypeByName("TheBazaar.StartRunAppState");
            // 问题 3：进入新局/重进对局 StartRunAppState.OnEnter 时强清原生跨局残留静态拖拽锁与选卡动画锁
            var startRunOnEnter = startRunType?.GetMethod(
                "OnEnter",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null);
            if (startRunOnEnter != null)
            {
                patcher.TryPatchMethod(startRunOnEnter,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(StartRunOnEnterResetStaticLocksPrefix)),
                    optional: true,
                    label: "UserFix.StartRunAppState.OnEnter");
            }

            var finalizeMethod = startRunType?.GetMethod("FinalizeRunInitialization", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (finalizeMethod != null)
            {
                patcher.TryPatchMethod(finalizeMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(StartRunFinalizePostfix)),
                    optional: true,
                    label: "UserFix.StartRunAppState.FinalizeRunInitialization");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.StartRunAppState: " + ex.Message);
        }

        // ── E. 问题 7 & 7+：SocketOperations.MoveCardToSocketOnDifferentCarpet 目标容器去重（防跨区拖放/拖卡升阶产生双影）──
        try
        {
            patcher.TryPatch(
                typeof(SocketOperations),
                nameof(SocketOperations.MoveCardToSocketOnDifferentCarpet),
                new[] { typeof(ISocketable), typeof(IPlayerInventory), typeof(IPlayerInventory), typeof(List<EContainerSocketId>) },
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SocketOpsMoveDifferentCarpetPrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SocketOpsMoveDifferentCarpetPostfix)),
                optional: true,
                label: "UserFix.SocketOperations.MoveCardToSocketOnDifferentCarpet");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.SocketOperations: " + ex.Message);
        }

        // ── F. Wave173 客户端源头根治：Bug-01（八臂达维弯刀 2D 预览 Tiny 缩格 + _ISTINY_ON）、Bug-08 B（UpdateInstanceFromTierData NRE）、
        //      BUG-783J（SocketedContainer.Remove 越界）、BUG-D5MK（CardOperationUtility.CreateController 空参数 NRE）──
        InstallWave173PreviewAndContainerFixes(patcher);

        Interlocked.Exchange(ref _userFeedbackPatchedCount, Math.Max(0, patcher.SucceededCount - before));
    }

    // ════════════════════════════════════════════════════════════════════════
    //  1. 问题 2：GameplayMessageController CJK 字体修复（根治 □□□）
    // ════════════════════════════════════════════════════════════════════════

    private static void GameplayMessageInitPostfix(object __instance)
    {
        EnsureGameplayMessageChineseFont(__instance, "你没有空间放置该物品");
    }

    private static void GameplayMessageShowNotificationPrefix(object __instance, string notificationText)
    {
        if (string.IsNullOrEmpty(notificationText)) return;
        EnsureGameplayMessageChineseFont(__instance, notificationText);
    }

    private static void EnsureGameplayMessageChineseFont(object controller, string sampleText)
    {
        try
        {
            if (controller == null || _gmcTextObjectField == null) return;
            if (_gmcTextObjectField.GetValue(controller) is not TextMeshProUGUI tmp || tmp == null) return;

            bool needsCjk = ContainsCjk(sampleText);
            if (!needsCjk) return;

            // 若当前已挂载本补丁的私有动态 CJK 字体，直接放行避免反复重解析
            if (_gmcPrivateOsCjkFont != null && tmp.font == _gmcPrivateOsCjkFont)
                return;

            // 在 Unity 主线程允许动态字体按需尝试烘焙字形（tryAddCharacter: true），准确判定是否真支持中文
            if (tmp.font != null && FontSupportsAllCjkChars(tmp.font, sampleText, tryAdd: true))
                return;

            var cjkFont = ResolveGameplayMessageCjkFont(sampleText);
            if (cjkFont == null) return;

            if (tmp.font != cjkFont)
            {
                tmp.font = cjkFont;
                tmp.UpdateMeshPadding();
                tmp.SetAllDirty();
                Interlocked.Increment(ref _gameplayMsgFontFixedCount);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureGameplayMessageChineseFont: " + ex.Message);
        }
    }

    private static bool ContainsCjk(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= '\u4E00' && c <= '\u9FFF') return true;
        }
        return false;
    }

    private static bool FontSupportsAllCjkChars(TMP_FontAsset font, string text, bool tryAdd)
    {
        if (font == null) return false;
        try
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= '\u4E00' && c <= '\u9FFF')
                {
                    if (!font.HasCharacter(c, searchFallbacks: true, tryAddCharacter: tryAdd))
                        return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TMP_FontAsset ResolveGameplayMessageCjkFont(string sampleText)
    {
        string probeText = ContainsCjk(sampleText) ? sampleText : "空间放置";

        // 1. 优先零开销复用原版 NotoFontFallbackRuntime 已挂载 CJK 回退链的原生中文字库（必须实测支持中文，防止英文/未挂载回退链时误返回拉丁字体）
        try
        {
            var notoType = AccessTools.TypeByName("TheBazaar.Localization.NotoFontFallbackRuntime");
            if (notoType != null)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                foreach (var name in new[] { "_loadedSansPrimary", "_loadedSerifPrimary", "_sansPrimary", "_serifPrimary" })
                {
                    var f = notoType.GetField(name, flags);
                    if (f?.GetValue(null) is TMP_FontAsset fa && fa != null
                        && fa.fallbackFontAssetTable != null && fa.fallbackFontAssetTable.Count > 0
                        && FontSupportsAllCjkChars(fa, probeText, tryAdd: true))
                    {
                        return fa;
                    }
                }
            }
        }
        catch { }

        // 2. 复用本插件 UI 已验证可用的中文字体（若 CustomGameplayUI 已初始化）
        try
        {
            var uiFont = CustomGameplayUI.Instance?.GetActiveUiFont();
            if (uiFont != null && FontSupportsAllCjkChars(uiFont, probeText, tryAdd: true))
                return uiFont;
        }
        catch { }

        // 3. 若原版默认字体支持中文则直接复用
        try
        {
            var def = TMP_Settings.defaultFontAsset;
            if (def != null && FontSupportsAllCjkChars(def, probeText, tryAdd: true))
                return def;
        }
        catch { }

        // 4. 隔离私有 OS 动态中文字体兜底（完整配置 Dynamic + 多图集 + 材质着色器 + 实测字形探测，绝不污染全局 TMP 回退表）
        if (_gmcPrivateOsCjkFont != null)
            return _gmcPrivateOsCjkFont;
        if (_gmcOsFontAttempted)
            return null;
        _gmcOsFontAttempted = true;

        try
        {
            string winFonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
            string[] candidates =
            {
                Path.Combine(winFonts, "msyh.ttc"),
                Path.Combine(winFonts, "msyhbd.ttc"),
                Path.Combine(winFonts, "simhei.ttf"),
                Path.Combine(winFonts, "simsun.ttc"),
            };
            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                TMP_FontAsset fa = null;
                try
                {
                    fa = TMP_FontAsset.CreateFontAsset(path, 0, 36, 4, GlyphRenderMode.SDFAA, 1024, 1024);
                    if (fa == null) continue;
                    fa.name = "BazaarLauncher_GameplayMsg_CJK";
                    fa.hideFlags = HideFlags.HideAndDontSave;
                    fa.atlasPopulationMode = AtlasPopulationMode.Dynamic;
                    fa.isMultiAtlasTexturesEnabled = true;

                    if (fa.material == null || fa.material.shader == null)
                    {
                        Shader shader = TMP_Settings.defaultFontAsset?.material?.shader
                            ?? Shader.Find("TextMeshPro/Mobile/Distance Field")
                            ?? Shader.Find("TextMeshPro/Distance Field");
                        if (shader != null)
                        {
                            var mat = new Material(shader)
                            {
                                name = "BazaarLauncher_GameplayMsg_CJK_Mat",
                                hideFlags = HideFlags.HideAndDontSave,
                            };
                            if (fa.atlasTexture != null)
                                mat.SetTexture(ShaderUtilities.ID_MainTex, fa.atlasTexture);
                            fa.material = mat;
                        }
                    }
                    else
                    {
                        fa.material.hideFlags = HideFlags.HideAndDontSave;
                        if (fa.atlasTexture != null && fa.material.GetTexture(ShaderUtilities.ID_MainTex) == null)
                            fa.material.SetTexture(ShaderUtilities.ID_MainTex, fa.atlasTexture);
                    }

                    if (fa.HasCharacter('空', searchFallbacks: false, tryAddCharacter: true)
                        && fa.HasCharacter('放', searchFallbacks: false, tryAddCharacter: true))
                    {
                        UnityEngine.Object.DontDestroyOnLoad(fa);
                        _gmcPrivateOsCjkFont = fa;
                        return fa;
                    }
                    DestroyTmpFontAssetWithGpuResources(ref fa);
                }
                catch
                {
                    DestroyTmpFontAssetWithGpuResources(ref fa);
                }
            }
        }
        catch { }

        return null;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  2. 问题 1：BoardManager 待删卡前置清理 + 禁用碰撞体防错位 + 通用看门狗
    // ════════════════════════════════════════════════════════════════════════

    private static bool ProcessPendingRemovalBeforeLayoutPrefix(object __instance, bool repositionExistingCards, ref Task __result)
    {
        try
        {
            if (__instance == null) return true;
            if (_bmCurrentStateProp?.GetValue(__instance) is not ERunState state) return true;

            bool isChoiceState = state is ERunState.Choice or ERunState.TournamentPvpChoice;
            // 原版仅在 repositionExistingCards==true 且 Choice/TournamentPvpChoice 下清理待删卡；
            // BUG-N01 同步补齐：
            //   1) Encounter/LevelUp/Loot/Pedestal 无论 repositionExistingCards 真假，只要有 CardsPendingRemoval 均在排布前冲刷（杜绝 Join the Cult 等 EncounterState 旧步孤儿残留）；
            //   2) Choice/TournamentPvpChoice 即使 repositionExistingCards==false 也先清空待删旧遭遇卡，防止与新选项同屏叠压。
            if (!isChoiceState)
            {
                if (state is not (ERunState.Encounter or ERunState.LevelUp or ERunState.Loot or ERunState.Pedestal))
                    return true;
            }
            else if (repositionExistingCards)
            {
                // Choice + repositionExistingCards==true 原版自身就会调 TryProcessCardsPendingRemoval，放行原版即可
                return true;
            }

            var cardRemoval = GameInspector.GetDataCardRemoval();
            if (cardRemoval == null) return true;
            _cardRemovalHasPendingMethod ??= cardRemoval.GetType().GetMethod("HasCardsPendingRemoval", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_cardRemovalHasPendingMethod?.Invoke(cardRemoval, null) is not bool hasPending || !hasPending)
                return true;

            var ti = GameInspector.GetDataTransitionIn();
            if (!IsUnityObjectAlive(ti)) return true;
            _tiTryProcessPendingRemovalMethod ??= ti.GetType().GetMethod("TryProcessCardsPendingRemoval",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(bool), typeof(bool) }, null);
            if (_tiTryProcessPendingRemovalMethod == null) return true;

            if (_tiTryProcessPendingRemovalMethod.Invoke(ti, new object[] { false, false }) is Task task)
            {
                __result = task;
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessPendingRemovalBeforeLayoutPrefix: " + ex.Message);
        }
        return true;
    }

    private static bool EnsureColliderLayoutGuardDelegates()
    {
        if (_ufColliderGetEnabledDelegate != null && _ufColliderSetEnabledDelegate != null)
            return true;

        _ufUnityColliderType ??= GameInspector.FindTypeSafe("UnityEngine.Collider");
        if (_ufUnityColliderType == null) return false;
        _ufColliderEnabledProp ??= _ufUnityColliderType.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
        if (_ufColliderEnabledProp == null) return false;

        try
        {
            var pCol = Expression.Parameter(typeof(object), "col");
            var pVal = Expression.Parameter(typeof(bool), "en");
            var propAcc = Expression.Property(Expression.Convert(pCol, _ufUnityColliderType), _ufColliderEnabledProp);
            _ufColliderGetEnabledDelegate = Expression.Lambda<Func<object, bool>>(propAcc, pCol).Compile();
            _ufColliderSetEnabledDelegate = Expression.Lambda<Action<object, bool>>(Expression.Assign(propAcc, pVal), pCol, pVal).Compile();
        }
        catch
        {
            _ufColliderGetEnabledDelegate = c => _ufColliderEnabledProp.GetValue(c) is bool b && b;
            _ufColliderSetEnabledDelegate = (c, v) => _ufColliderEnabledProp.SetValue(c, v);
        }

        if (_ufPhysicsSyncTransformsDelegate == null)
        {
            var physType = GameInspector.FindTypeSafe("UnityEngine.Physics");
            _ufPhysicsSyncTransformsMethod = physType?.GetMethod("SyncTransforms", BindingFlags.Public | BindingFlags.Static);
            if (_ufPhysicsSyncTransformsMethod != null)
            {
                try
                {
                    _ufPhysicsSyncTransformsDelegate = Expression.Lambda<Action>(Expression.Call(_ufPhysicsSyncTransformsMethod)).Compile();
                }
                catch
                {
                    _ufPhysicsSyncTransformsDelegate = () => _ufPhysicsSyncTransformsMethod.Invoke(null, null);
                }
            }
        }

        return true;
    }

    private static void LayoutGuardCardsCore(IEnumerable list, out List<object> state)
    {
        state = null;
        if (list == null) return;
        var lookup = GameInspector.GetDataLookup();
        if (lookup == null || !EnsureColliderLayoutGuardDelegates()) return;

        bool anyEnabled = false;
        foreach (var cardObj in list)
        {
            if (cardObj == null) continue;
            // 仅处理无主货架/选项卡（LeftSocketId == null），直接强类型读取 ICard.LeftSocketId 零反射零装箱
            if (cardObj is ICard ic)
            {
                if (ic.LeftSocketId.HasValue) continue;
            }
            else if (GameInspector.GetMember(cardObj, "LeftSocketId") != null)
            {
                continue;
            }

            var ctrlObj = GameInspector.GetCardControllerFast(lookup, cardObj);
            if (ctrlObj == null)
            {
                _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ctrlObj = _getCardControllerMethod?.Invoke(lookup, new[] { cardObj });
            }
            if (ctrlObj is not Component comp || comp == null) continue;
            var col = comp.gameObject.GetComponent(_ufUnityColliderType);
            if (col != null && !_ufColliderGetEnabledDelegate(col))
            {
                _ufColliderSetEnabledDelegate(col, true);
                state ??= new List<object>(8);
                state.Add(col);
                anyEnabled = true;
            }
        }
        if (anyEnabled)
        {
            _ufPhysicsSyncTransformsDelegate?.Invoke();
            Interlocked.Increment(ref _layoutColliderGuardCount);
        }
    }

    private static void LayoutGuardCardsPrefixTyped(IEnumerable __0, out List<object> __state)
    {
        __state = null;
        try
        {
            LayoutGuardCardsCore(__0, out __state);
        }
        catch { }
    }

    private static void LayoutGuardCardsPrefix(object __instance, object[] __args, out List<object> __state)
    {
        __state = null;
        try
        {
            if (__args == null || __args.Length == 0 || __args[0] is not IEnumerable list) return;
            LayoutGuardCardsCore(list, out __state);
        }
        catch { }
    }

    private static void LayoutGuardCardsPostfix(List<object> __state)
    {
        // D4-P1-12：不依赖 IsStorageOpen，无条件成对还原 Prefix 临时启用的碰撞体，防止货架/选牌卡片在非储物箱态仍残留误开启碰撞体
        try
        {
            if (__state == null || __state.Count == 0 || _ufColliderSetEnabledDelegate == null) return;
            for (int i = 0; i < __state.Count; i++)
            {
                var col = __state[i];
                if (IsUnityObjectAlive(col))
                {
                    _ufColliderSetEnabledDelegate(col, false);
                }
            }
        }
        catch { }
    }

    private static void LayoutChoicesEvenlySpacedUnifiedPrefix(
        BoardManager __instance,
        in List<BazaarGameClient.Domain.Models.Cards.Card> cards,
        ref float padding,
        float combinedItemWidth,
        out List<object> __state)
    {
        __state = null;
        try
        {
            LayoutGuardCardsCore(cards, out __state);
            if (__instance != null && cards != null && cards.Count > 1 && combinedItemWidth > 0.1f)
            {
                float carpetLength = _w5BmCarpetLengthField?.GetValue(__instance) is float cl && float.IsFinite(cl) && cl > 1f
                    ? cl
                    : 16.4f;
                padding = ComputeCarpetFittedShelfPadding(carpetLength, combinedItemWidth, cards.Count, padding);
            }
        }
        catch { }
    }

    private static void LayoutChoicesEvenlySpacedGuardPostfix(object __instance, object[] __args, List<object> __state)
    {
        try
        {
            NormalizeEvenlySpacedShelfSockets(__instance, __args, reason: "LayoutChoicesEvenlySpaced");
        }
        catch { }
        finally
        {
            LayoutGuardCardsPostfix(__state);
        }
    }

    private static void BoardManagerGetOpponentBoardTargetsPostfix(
        object __instance,
        int cardCount,
        ref BazaarBattleService.Models.EBoardTargets[] __result)
    {
        try
        {
            if (__result != null || cardCount <= 0 || !IsUnityObjectAlive(__instance)) return;
            if (_bmOpponentBoardTargetsField?.GetValue(__instance) is not BazaarBattleService.Models.EBoardTargets[] baseTargets
                || baseTargets.Length == 0)
            {
                return;
            }

            int baseLen = baseTargets.Length;
            var extended = new BazaarBattleService.Models.EBoardTargets[cardCount];
            for (int i = 0; i < cardCount; i++)
            {
                extended[i] = baseTargets[i % baseLen];
            }
            __result = extended;

            int cnt = Interlocked.Increment(ref _ufOpponentTargetOverflowGuardedCount);
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UserFix][B002] BoardManager.GetOpponentBoardTargets({cardCount}) 超出原版上限 {baseLen}，已安全扩容返回目标槽位防止空店跳过 (count={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerGetOpponentBoardTargetsPostfix: " + ex.Message);
        }
    }

    private static void BoardManagerPlayRevealPrefix(object __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            bool hasPendingRemoval = HasCardsPendingRemovalSafe();
            bool dealt = _bmCardsBeingDealtField?.GetValue(__instance) is bool d && d;
            bool spawned = _bmCardsBeingSpawnedField?.GetValue(__instance) is bool s && s;
            bool loadingCol = _bmIsLoadingCollectiblesField?.GetValue(__instance) is bool c && c;
            bool revealing = _bmIsRevealingField?.GetValue(__instance) is bool r && r;

            if (hasPendingRemoval || dealt || spawned || loadingCol || revealing)
            {
                bool hasToReveal = _bmHasCardsToRevealMethod?.Invoke(__instance, null) is bool h && h;
                if (hasToReveal || dealt || spawned)
                {
                    _ufRevealSkippedWhileBusy = true;
                    _ufRevealSkippedAtRealtime = Time.unscaledTime;
                }
            }
            else
            {
                _ufRevealSkippedWhileBusy = false;
            }
        }
        catch { }
    }

    private static void TryRetrySkippedRevealAfterSpawnOnMain(object bm)
    {
        try
        {
            if (!_ufRevealSkippedWhileBusy || !IsUnityObjectAlive(bm)) return;
            float now = Time.unscaledTime;
            if (now - _ufRevealSkippedAtRealtime > 6f)
            {
                _ufRevealSkippedWhileBusy = false;
                return;
            }
            if (now - _ufLastImmediateRevealRetryRealtime < 0.12f) return;

            if (IsBoardUpdatingSafe(bm) || HasCardsPendingRemovalSafe()) return;
            if (_bmCardsBeingDealtField?.GetValue(bm) is bool d && d) return;
            if (_bmCardsBeingSpawnedField?.GetValue(bm) is bool s && s) return;
            if (_bmIsLoadingCollectiblesField?.GetValue(bm) is bool c && c) return;
            if (_bmIsRevealingField?.GetValue(bm) is bool r && r) return;
            if (_dataIsStorageOpenProp?.GetValue(null) is bool stOpen && stOpen) return;
            if (!GameInspector.GetDataCanWeDisplaySeqNodes()) return;

            bool hasToReveal = _bmHasCardsToRevealMethod?.Invoke(bm, null) is bool h && h;
            if (!hasToReveal)
            {
                _ufRevealSkippedWhileBusy = false;
                return;
            }

            _ufRevealSkippedWhileBusy = false;
            _ufLastImmediateRevealRetryRealtime = now;
            if (bm is global::BoardManager typedBm)
            {
                _ = typedBm.PlayRevealAnimations();
                int cnt = Interlocked.Increment(ref _ufImmediateRevealRetriedCount);
                if (cnt == 1 || cnt <= 5 || cnt % 20 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[UserFix][B002] SpawnCards 落地后立即补调被忙态跳过的 PlayRevealAnimations，消除刷新隐形窗 (count={cnt})");
                }
            }
        }
        catch { }
    }

    private static void LayoutChoicesChoiceGuardPrefix(object __instance, object[] __args, out ChoiceLayoutGuardState __state)
    {
        __state = null;
        try
        {
            if (__args == null || __args.Length == 0 || __args[0] is not IEnumerable list) return;
            PrepareChoiceSocketsBeforeLayout(__instance, list, out __state);
        }
        catch { }
    }

    private static void LayoutChoicesChoiceGuardPostfix(object __instance, object[] __args, ChoiceLayoutGuardState __state)
    {
        try
        {
            IEnumerable list = (__args != null && __args.Length > 0) ? __args[0] as IEnumerable : null;
            FinalizeChoiceSocketsAfterLayout(__instance, list, __state);
        }
        catch { }
    }

    private static void ProcessCardDealtGeneralWatchdogPostfix()
    {
        ScheduleGeneralShelfRevealWatchdog();
    }

    private static void ScheduleGeneralShelfRevealWatchdog()
    {
        try
        {
            int seq = Interlocked.Increment(ref _generalShelfWatchdogSeq);
            _ = Task.Delay(1350).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _generalShelfWatchdogSeq) != seq) return;
                MainThreadDispatcher.Enqueue(() => RunGeneralShelfRevealWatchdogOnMain(seq));
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void RunGeneralShelfRevealWatchdogOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _generalShelfWatchdogSeq) != expectedSeq) return;
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState) return;
            if (runState is not (ERunState.Choice or ERunState.TournamentPvpChoice or ERunState.Encounter or ERunState.LevelUp or ERunState.Loot or ERunState.Pedestal))
                return;

            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()) return;
            if (_dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool canDisp && !canDisp) return;

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || _bmHasCardsToRevealMethod == null) return;
            if (IsBoardManagerBusy(bm) || IsSerializedNetMessageQueueBusy) return;

            bool hasToReveal = _bmHasCardsToRevealMethod.Invoke(bm, null) is bool h && h;
            if (hasToReveal)
            {
                var ti = GetStaticDataMember("TransitionIn");
                if (IsUnityObjectAlive(ti))
                {
                    if (_tiIsProcessingProp != null && _tiIsProcessingProp.DeclaringType.IsInstanceOfType(ti)
                        && _tiIsProcessingProp.GetValue(ti) is bool proc && proc)
                    {
                        return;
                    }

                    // 先清理已销毁的僵尸 SequenceProcessor 节点，避免 _cardRevealDataModel 卡死导致 TryRevealCards 无效
                    if (TheBazaar.Data.SequenceProcessor is TheBazaar.SequenceFramework.SequenceProcessor sp)
                    {
                        PurgeZombieSequenceNodes(sp, includeAllNonPersistent: false, reason: "GeneralShelfWatchdog");
                    }
                    if (ti is TheBazaar.SequenceFramework.VisualSequences.TransitionInComponent tiComp)
                    {
                        PurgeSingleZombieModelFromProcessor(_lsuTiCardRevealDataModelField?.GetValue(tiComp) as TheBazaar.SequenceFramework.NodeSequenceDataModel);
                    }

                    if (_tiTryRevealCardsMethod != null && _tiTryRevealCardsMethod.DeclaringType.IsInstanceOfType(ti))
                    {
                        _ = _tiTryRevealCardsMethod.Invoke(ti, null);
                        BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] General shelf reveal watchdog nudged TryRevealCards in state={runState}");
                    }
                }

                // 延后复核一次：若 TryRevealCards 未能成功翻出或翻牌被中途清空，继续由统一稳态自愈兜底
                ScheduleWave5HandVisibilitySettleSweep($"GeneralShelfWatchdog:{runState}");
                return;
            }

            // 问题 #12：若待翻牌队列已被清空（例如 PlayRevealAnimations 提前结束/异常/BoardStatePresentation 中断），
            // 仍必须巡检并恢复隐身/背面/Rig偏斜/Reward未Spawn/Skill未完成揭示的选卡
            ReconcileBoardAndSelectionVisibilityOnMain($"GeneralShelfWatchdog({runState})", allowRevealRetry: true, allowForceRevealStranded: false);
        }
        catch { }
    }

    private static bool IsBoardManagerBusy(object bm)
    {
        try
        {
            if (_bmCardsBeingSpawnedField?.GetValue(bm) is bool bs && bs) return true;
            if (_bmCardsBeingDealtField?.GetValue(bm) is bool bd && bd) return true;
            if (_bmIsUpdatingBoardProp?.GetValue(bm) is bool ub && ub) return true;
            if (_bmIsRevealingField?.GetValue(bm) is bool rvf && rvf) return true;
            if (_bmIsRevealingField == null && _bmIsRevealingProp?.GetValue(bm) is bool rvp && rvp) return true;
            if (_bmIsLoadingCollectiblesField?.GetValue(bm) is bool lc && lc) return true;
        }
        catch { }
        return false;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  3. 问题 5B & 6：槽位掩码前置解锁 + 对手物品必显 + Resume 物品技能自愈
    // ════════════════════════════════════════════════════════════════════════

    private static void ProcessCardSpawnedEventsUnlockPrefix(ref IEnumerable<GameSimEventCardSpawned> events)
    {
        try
        {
            var run = GameInspector.GetDataRun();
            if (run == null) return;

            // 1. 确保 Opponent 的 Hand / Socket 容器始终处于全解锁状态（防止客户端未初始化 UnlockedSockets 导致对手物品被 PlaceOnSocket 拒放）
            var opponent = GameInspector.GetMember(run, "Opponent");
            EnsurePlayerContainerSocketsUnlocked(opponent, 1023);

            // 2. 扫描本批次即将生成的玩家手牌槽位，按物品真实 Size (Small=1/Medium=2/Large=3) 前置补齐全部占用槽位掩码
            if (events != null)
            {
                var materialized = events as IList<GameSimEventCardSpawned> ?? events.ToList();
                events = materialized;

                int neededPlayerHandMask = 0;
                bool hasOpponentSpawn = false;
                bool hasPlayerItemSpawn = false;
                for (int i = 0; i < materialized.Count; i++)
                {
                    var ev = materialized[i];
                    if (ev == null) continue;
                    if (ev.CombatantId == ECombatantId.Opponent)
                    {
                        hasOpponentSpawn = true;
                    }
                    else if (ev.CombatantId == ECombatantId.Player)
                    {
                        if (ev.Type == ECardType.Item)
                        {
                            hasPlayerItemSpawn = true;
                        }
                        if (ev.Section == EInventorySection.Hand && ev.Socket.HasValue)
                        {
                            int sock = (int)ev.Socket.Value;
                            int width = ResolveSpawnedCardSlotWidth(ev.TemplateId);
                            int endSock = Math.Min(10, sock + width);
                            for (int s = Math.Max(0, sock); s < endSock; s++)
                            {
                                neededPlayerHandMask |= (1 << s);
                            }
                        }
                    }
                }

                if (neededPlayerHandMask != 0)
                {
                    var player = GameInspector.GetMember(run, "Player");
                    EnsurePlayerContainerSocketsUnlocked(player, neededPlayerHandMask, unionOnly: true, socketMaskOverride: neededPlayerHandMask);
                }

                if (hasOpponentSpawn)
                {
                    ScheduleOpponentCardsVisibilitySweep();
                }

                if (hasPlayerItemSpawn)
                {
                    _playerSpawnSweepWindowUntil = Time.unscaledTime + 8f;
                    SchedulePlayerSpawnedCardsVisibilitySweep(450, 1250, 2400, 3800);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessCardSpawnedEventsUnlockPrefix: " + ex.Message);
        }
    }

    private static int ResolveSpawnedCardSlotWidth(string templateId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(templateId) || !Guid.TryParse(templateId, out Guid parsedId))
                return 1;
            var tpl = ResolveCardTemplateById(parsedId);
            if (tpl != null)
            {
                int sz = (int)tpl.Size;
                if (sz >= 1 && sz <= 3) return sz;
            }
        }
        catch { }
        return 1;
    }

    private static void ProcessCardSpawnedEventsSweepPostfix()
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.PVPCombat or ERunState.Combat)
            {
                ScheduleOpponentCardsVisibilitySweep();
            }
        }
        catch { }
    }

    private static void EnsurePlayerContainerSocketsUnlocked(object playerObj, int requiredMask, bool unionOnly = false, int socketMaskOverride = 1023)
    {
        if (playerObj == null) return;
        try
        {
            if (requiredMask != 0)
            {
                var hand = GameInspector.GetMember(playerObj, "Hand");
                TryUnlockContainerObject(hand, requiredMask, unionOnly);
            }
            if (socketMaskOverride != 0)
            {
                var socket = GameInspector.GetMember(playerObj, "Socket");
                if (socket != null)
                    TryUnlockContainerObject(socket, socketMaskOverride, unionOnly: true);
            }
        }
        catch { }
    }

    private static void TryUnlockContainerObject(object inventoryObj, int requiredMask, bool unionOnly)
    {
        if (inventoryObj == null || requiredMask == 0) return;
        var container = GameInspector.GetMember(inventoryObj, "Container") ?? inventoryObj;
        if (container == null) return;

        // SocketedContainer.UnlockedSockets 在 BazaarGameShared.dll 中是 public ushort 字段（非属性），直接强类型读写零反射损耗
        if (container is SocketedContainer sc)
        {
            ushort cur = sc.UnlockedSockets;
            ushort target = (ushort)(unionOnly ? (cur | requiredMask) : (cur == 0 ? requiredMask : (cur | requiredMask)));
            if (target != cur)
            {
                sc.UnlockedSockets = target;
            }
            return;
        }

        // 兜底：若出现自定义派生容器类型，依次兼容 Field / Property / UnlockSocket(int)
        var t = container.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        var field = t.GetField("UnlockedSockets", flags);
        if (field != null)
        {
            object curObj = field.GetValue(container);
            int cur = curObj != null ? Convert.ToInt32(curObj) : 0;
            int target = unionOnly ? (cur | requiredMask) : (cur == 0 ? requiredMask : (cur | requiredMask));
            if (target != cur)
            {
                object converted = field.FieldType.IsEnum
                    ? Enum.ToObject(field.FieldType, target)
                    : Convert.ChangeType(target, field.FieldType);
                field.SetValue(container, converted);
            }
            return;
        }

        var prop = t.GetProperty("UnlockedSockets", flags);
        if (prop != null && prop.CanRead && prop.CanWrite)
        {
            object curObj = prop.GetValue(container);
            int cur = curObj != null ? Convert.ToInt32(curObj) : 0;
            int target = unionOnly ? (cur | requiredMask) : (cur == 0 ? requiredMask : (cur | requiredMask));
            if (target != cur)
            {
                object converted = prop.PropertyType.IsEnum
                    ? Enum.ToObject(prop.PropertyType, target)
                    : Convert.ChangeType(target, prop.PropertyType);
                prop.SetValue(container, converted);
            }
        }
    }

    private static void BoardManagerSpawnCardsPrefix(object __instance, object cards, ref bool rebuildSkillPresentationsFromSnapshot)
    {
        try
        {
            if (rebuildSkillPresentationsFromSnapshot || cards is not IEnumerable list) return;

            // 仅在加载/Resume 初期（CanWeDisplaySequenceNodes == false）且非战斗态、本批含玩家技能时，
            // 确认双侧 SkillPresentationManager 均存活且当前尚未渲染任何玩家技能代理，才强制走 Initialize 批量重建，
            // 既规避逐个 Add() 播放时间轴中断导致技能与后续物品丢失，又避免二次局部批次清空已有技能或触发 OpponentSPM 空引用
            bool canDisplay = _dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool cd && cd;
            if (canDisplay) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.Combat or ERunState.PVPCombat)
            {
                return;
            }

            if (!IsUnityObjectAlive(GetStaticDataMember("PlayerSkillPresentationManager"))
                || !IsUnityObjectAlive(GetStaticDataMember("OpponentSkillPresenationManager")))
            {
                return;
            }

            var run = GameInspector.GetDataRun();
            var player = GameInspector.GetMember(run, "Player");
            if (player == null) return;

            bool hasPlayerSkill = false;
            foreach (var cardObj in list)
            {
                if (cardObj is ICard ic && ic.Type == ECardType.Skill)
                {
                    var owner = GameInspector.GetMember(cardObj, "Owner");
                    if (ReferenceEquals(owner, player))
                    {
                        hasPlayerSkill = true;
                        break;
                    }
                }
            }

            if (!hasPlayerSkill) return;

            // 若当前已存在已渲染的玩家技能代理，交由 RunResumeIntegritySweepOnMain 按全量实体列表增量校验，避免局部 Initialize 冲掉已有技能
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (lookup != null)
            {
                _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_lookupGetSkillProxiesMethod?.Invoke(lookup, null) is IEnumerable proxies)
                {
                    foreach (var proxy in proxies)
                    {
                        var c = GameInspector.GetMember(proxy, "Card");
                        if (c != null && ReferenceEquals(GameInspector.GetMember(c, "Owner"), player))
                            return;
                    }
                }
            }

            rebuildSkillPresentationsFromSnapshot = true;
            BazaarLauncherPlugin.Log?.LogInfo("[UserFix] Resume SpawnCards: forced rebuildSkillPresentationsFromSnapshot=true for player skills");
        }
        catch { }
    }

    private static Exception BoardManagerSpawnCardsFinalizer(object __instance, Exception __exception, ref Task __result)
    {
        try
        {
            if (__exception != null)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: BoardManager.SpawnCards 同步异常，兜底清理技能待展现队列并复位 IsUpdatingSkillBoard: {__exception.Message}");
                CleanupSpawnCardsSkillQueuesOnMain(__instance, forceResetSkillUpdating: true);
                __result = Task.CompletedTask;
                return null;
            }

            if (__result == null || __result.IsCompleted)
            {
                bool faulted = __result != null && (__result.IsFaulted || __result.IsCanceled);
                CleanupSpawnCardsSkillQueuesOnMain(__instance, forceResetSkillUpdating: faulted);
                RunPostSpawnCardsCombatOpponentSweep();
                MainThreadDispatcher.Enqueue(() => TryRetrySkippedRevealAfterSpawnOnMain(__instance));
                return null;
            }

            __result = WrapBoardManagerSpawnCardsTask(__result, __instance);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerSpawnCardsFinalizer: " + ex.Message);
        }
        return __exception;
    }

    private static async Task WrapBoardManagerSpawnCardsTask(Task inner, object bm)
    {
        bool hadError = false;
        try
        {
            await inner;
        }
        catch (OperationCanceledException)
        {
            hadError = true;
            throw;
        }
        catch (Exception ex)
        {
            hadError = true;
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: BoardManager.SpawnCards 异步异常，兜底清理技能队列: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            MainThreadDispatcher.Enqueue(() =>
            {
                CleanupSpawnCardsSkillQueuesOnMain(bm, forceResetSkillUpdating: hadError);
                RunPostSpawnCardsCombatOpponentSweep();
                TryRetrySkippedRevealAfterSpawnOnMain(bm);
            });
        }
    }

    private static void RunPostSpawnCardsCombatOpponentSweep()
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState
                && runState is ERunState.PVPCombat or ERunState.Combat)
            {
                EnsureOpponentCardsVisibleOnMain();
            }
        }
        catch { }
    }

    /// <summary>
    /// P1-11 根治：确保 BoardManager.SpawnCards 异常或提前退出后必定清空 skillsForPlayerPresentation / skillsForOpponentPresentation
    /// 并复位 IsUpdatingSkillBoard = false，彻底切断“遗留队列触发滚雪球克隆 7 个钻石技能分身”的恶性循环。
    /// </summary>
    private static void CleanupSpawnCardsSkillQueuesOnMain(object bm, bool forceResetSkillUpdating)
    {
        try
        {
            if (IsUnityObjectAlive(bm))
            {
                bool stillUpdating = _bmIsUpdatingBoardProp?.GetValue(bm) is bool ub && ub;
                if (!stillUpdating || forceResetSkillUpdating)
                {
                    if (_bmSkillsForPlayerPresField?.GetValue(bm) is IList playerSkills && playerSkills.Count > 0)
                    {
                        int staleCount = playerSkills.Count;
                        playerSkills.Clear();
                        int cnt = Interlocked.Increment(ref _spawnCardsQueueCleanedCount);
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"CompatAuditPatch[P1-11]: SpawnCards 退出后残留 skillsForPlayerPresentation={staleCount}，已兜底清空防技能克隆爆炸 (count={cnt})");
                    }
                    if (_bmSkillsForOpponentPresField?.GetValue(bm) is IList oppSkills && oppSkills.Count > 0)
                    {
                        oppSkills.Clear();
                    }
                }
            }

            if (forceResetSkillUpdating || Volatile.Read(ref _activeSkillAddCount) <= 0)
            {
                ResetSkillBoardUpdatingFlag(GetStaticDataMember("PlayerSkillPresentationManager"));
                ResetSkillBoardUpdatingFlag(GetStaticDataMember("OpponentSkillPresenationManager"));
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CleanupSpawnCardsSkillQueuesOnMain: " + ex.Message);
        }
    }

    private static void BoardManagerPlayRevealPostfix(Task __result)
    {
        // 性能优化：仅在开局/Resume 启动窗口、近期玩家衍生窗口，或本局尚未完成 JS-01 对账时触发巡检；
        // 一旦本局 JS-01 对账成功写入 _js01ReconciledRunKeys，日常局内翻牌依然 O(1) 零开销早退！
        bool inResumeWindow = Time.unscaledTime <= _resumeIntegritySweepWindowUntil;
        bool inPlayerSpawnWindow = Time.unscaledTime <= _playerSpawnSweepWindowUntil;
        bool inJs01Window = Time.unscaledTime <= _js01StartupWindowUntil || !IsCurrentRunAlreadyReconciledForJs01();
        if (!inResumeWindow && !inPlayerSpawnWindow && !inJs01Window)
            return;

        try
        {
            if (__result == null || __result.IsCompleted)
            {
                if (GameInspector.GetDataCanWeDisplaySeqNodes())
                {
                    if (inJs01Window) TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
                    if (inResumeWindow) ScheduleResumeIntegritySweep(350);
                    if (inPlayerSpawnWindow) SchedulePlayerSpawnedCardsVisibilitySweep(200);
                }
                return;
            }

            // PlayRevealAnimations 为 async Task，必须在完整动画结束后再安排巡检，避免 _isRevealing 仍为 true 时过早退出
            __result.ContinueWith(_ =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        if (!GameInspector.GetDataCanWeDisplaySeqNodes()) return;
                        if (Time.unscaledTime <= _js01StartupWindowUntil || !IsCurrentRunAlreadyReconciledForJs01())
                        {
                            TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
                        }
                        if (Time.unscaledTime <= _resumeIntegritySweepWindowUntil)
                        {
                            ScheduleResumeIntegritySweep(250);
                        }
                        if (Time.unscaledTime <= _playerSpawnSweepWindowUntil)
                        {
                            SchedulePlayerSpawnedCardsVisibilitySweep(200);
                        }
                    }
                    catch { }
                });
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void NewDayTransitionClosePostfix()
    {
        try
        {
            if (!IsCurrentRunAlreadyReconciledForJs01())
            {
                ScheduleStartingEntitiesReconcile(200, 900);
            }
            if (Time.unscaledTime <= _playerSpawnSweepWindowUntil)
            {
                SchedulePlayerSpawnedCardsVisibilitySweep(200, 900);
            }
        }
        catch { }
    }

    private static void StartRunFinalizePostfix(Task __result)
    {
        _resumeIntegritySweepWindowUntil = Time.unscaledTime + 8f;
        bool alreadyReconciled = IsCurrentRunAlreadyReconciledForJs01();
        if (alreadyReconciled)
        {
            _js01StartupWindowUntil = 0f;
        }
        else
        {
            _js01StartupWindowUntil = Time.unscaledTime + 10f;
        }

        if (__result == null)
        {
            if (!alreadyReconciled)
            {
                ScheduleStartingEntitiesReconcile(120, 350, 750, 1300, 2100, 3200);
            }
            ScheduleResumeIntegritySweep(450, 1300);
            return;
        }
        try
        {
            __result.ContinueWith(_ =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    _resumeIntegritySweepWindowUntil = Time.unscaledTime + 8f;
                    if (IsCurrentRunAlreadyReconciledForJs01())
                    {
                        _js01StartupWindowUntil = 0f;
                        return;
                    }
                    _js01StartupWindowUntil = Time.unscaledTime + 10f;
                    // 若首帧揭示已提前结束，立刻尝试执行开局预生成实体差量补建；否则由后续重试或 PlayRevealAnimations 收尾无缝接管
                    TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
                    if (!IsCurrentRunAlreadyReconciledForJs01())
                    {
                        ScheduleStartingEntitiesReconcile(120, 350, 750, 1300, 2100, 3200);
                    }
                });
                ScheduleResumeIntegritySweep(250, 1100);
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void ScheduleOpponentCardsVisibilitySweep()
    {
        try
        {
            int seq = Interlocked.Increment(ref _opponentRevealSweepSeq);
            foreach (int delay in new[] { 250, 750, 1400, 2200 })
            {
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _opponentRevealSweepSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(EnsureOpponentCardsVisibleOnMain);
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void EnsureOpponentCardsVisibleOnMain()
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState ||
                runState is not (ERunState.PVPCombat or ERunState.Combat))
            {
                return;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;

            // B037：统一走客户端呈现总忙态门控（含场景过渡/消息管线/地毯未铺或展开中/官方翻牌队列），杜绝抢先强翻
            if (ClientLifecycleTruth.IsPresentationBusy(bm, requireOpponentCarpetReady: true, requireRevealQueueIdle: true))
                return;

            var run = GameInspector.GetDataRun();
            var opponent = GameInspector.GetMember(run, "Opponent");
            if (opponent == null) return;

            var entities = GameInspector.GetDataEntities();
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (entities == null || lookup == null) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null) return;

            var hiddenOppCtrls = new List<object>();
            var missingOppCards = new List<object>();

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic || ic.Type != ECardType.Item) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, opponent)) continue;

                var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                if (!IsUnityObjectAlive(ctrl))
                {
                    missingOppCards.Add(cardObj);
                    continue;
                }

                EnsureCardControllerVisibleCache(ctrl);
                bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                if (!visible)
                {
                    hiddenOppCtrls.Add(ctrl);
                }
            }

            if (hiddenOppCtrls.Count > 0)
            {
                // 先调原生 ShowOpponentCards()（其内部按 !IsCardVisible 过滤并同步刷新 Heated/Chilled VFX），再补翻面 Animator 参数
                if (_bmShowOpponentCardsMethod != null)
                {
                    try { _bmShowOpponentCardsMethod.Invoke(bm, null); } catch { }
                }
                for (int i = 0; i < hiddenOppCtrls.Count; i++)
                {
                    ForceShowCardController(hiddenOppCtrls[i]);
                }
                Interlocked.Increment(ref _opponentCardsForceShownCount);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Forced ShowOpponentCards() for {hiddenOppCtrls.Count} late-spawned opponent item(s)");
            }

            if (missingOppCards.Count > 0 && !IsBoardManagerBusy(bm))
            {
                TryRespawnMissingCards(bm, missingOppCards, rebuildSkills: false);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureOpponentCardsVisibleOnMain: " + ex.Message);
        }
    }

    private static void SchedulePlayerSpawnedCardsVisibilitySweep(params int[] delaysMs)
    {
        try
        {
            int[] delays = (delaysMs != null && delaysMs.Length > 0)
                ? delaysMs
                : new[] { 450, 1250, 2400, 3800 };
            int seq = Interlocked.Increment(ref _playerSpawnSweepSeq);
            foreach (int delay in delays)
            {
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _playerSpawnSweepSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => EnsurePlayerSpawnedCardsVisibleOnMain(seq));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void EnsurePlayerSpawnedCardsVisibleOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _playerSpawnSweepSeq) != expectedSeq) return;
            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()) return;
            if (_dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool canDisp && !canDisp) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.PVPCombat or ERunState.Combat or ERunState.EndRunVictory or ERunState.EndRunDefeat)
            {
                return;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || IsBoardManagerBusy(bm)) return;
            if (!IsSafeForContainerReconcile(bm, allowInServerSimHandler: false)) return;

            var run = GameInspector.GetDataRun();
            var player = GameInspector.GetMember(run, "Player");
            var entities = GameInspector.GetDataEntities();
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (player == null || entities == null || lookup == null) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null) return;

            bool storageOpen = _dataIsStorageOpenProp?.GetValue(null) is bool so && so;
            var allPlayerBoardItems = new List<object>();
            var missingPlayerItems = new List<object>();
            int revealedCount = 0;

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic || ic.Type != ECardType.Item) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, player)) continue;

                if (ic.LeftSocketId.HasValue && ic.Section is EInventorySection.Hand or EInventorySection.Stash)
                {
                    allPlayerBoardItems.Add(cardObj);
                }

                var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                if (!IsUnityObjectAlive(ctrl))
                {
                    missingPlayerItems.Add(cardObj);
                    continue;
                }

                var secObj = GameInspector.GetMember(cardObj, "Section");
                if (secObj is EInventorySection sec
                    && (sec == EInventorySection.Hand || (sec == EInventorySection.Stash && storageOpen))
                    && ctrl is Component comp && comp.gameObject.activeInHierarchy)
                {
                    EnsureCardControllerVisibleCache(ctrl);
                    bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                    if (!visible)
                    {
                        ForceShowCardController(ctrl);
                        revealedCount++;
                    }
                }
            }

            // PC-P0-2：对全部在场玩家 Hand/Stash 物品（含已有 3D 卡但容器缺失者）先做一次安全容器对齐
            if (allPlayerBoardItems.Count > 0 && player is IPlayer iPlayerPostSpawn)
            {
                EnsurePlayerItemsInContainersSafe(iPlayerPostSpawn, allPlayerBoardItems, entities);
            }

            if (revealedCount > 0)
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, revealedCount);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Post-spawn sweep revealed {revealedCount} hidden player item(s)");
            }

            if (missingPlayerItems.Count > 0 && !IsBoardManagerBusy(bm))
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, missingPlayerItems.Count);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Post-spawn sweep respawning {missingPlayerItems.Count} missing player item controller(s)");
                TryRespawnMissingCardsAndMarkDirty(bm, missingPlayerItems, rebuildSkills: false, expectedSeq: expectedSeq, isPlayerSpawnSweep: true);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsurePlayerSpawnedCardsVisibleOnMain: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  4. JS-01（方案 A1）：开局预生成实体差量补建（SocketEffect / 预设 Item / 预设 Skill）
    //     根治 P1-10 拆包 + StartRunAppState 跳过 GameStateHandler.SyncItems 导致的
    //     厨师 Jules 冰火位、Hero8 音符及自定义开局预设物品/技能开局隐形与容器未落盘问题。
    // ════════════════════════════════════════════════════════════════════════

    private static bool IsSimHandlersProcessing()
    {
        try
        {
            if (_appStateSimHandlersProcessingProp?.GetValue(null) is bool simProc && simProc)
                return true;
            if (_appStateGameSimHandlerProcessingProp?.GetValue(null) is bool gsProc && gsProc)
                return true;
        }
        catch { }
        return false;
    }

    private static bool IsBoardReadyAndSettledForStartingReconcile(object bm, bool allowCardsToReveal)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            if (_bmIsInitializedProp?.GetValue(bm) is bool isInit && !isInit) return false;
            if (IsSimHandlersProcessing()) return false;
            if (!GameInspector.GetDataCanWeDisplaySeqNodes()) return false;
            if (IsBoardManagerBusy(bm)) return false;
            if (!IsSafeForContainerReconcile(bm, allowInServerSimHandler: false)) return false;
            if (_bmIsCarpetUnrollingProp?.GetValue(bm) is bool unrolling && unrolling) return false;
            if (_bmIsUpdatingSkillBoardProp?.GetValue(bm) is bool updSkill && updSkill) return false;
            if (!allowCardsToReveal && _bmHasCardsToRevealMethod != null
                && _bmHasCardsToRevealMethod.Invoke(bm, null) is bool hasToReveal && hasToReveal)
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveCurrentRunReconcileKey(object run)
    {
        if (run == null) return string.Empty;
        try
        {
            if (_appStateCachedRunInitializedField?.GetValue(null) is NetMessageRunInitialized ri
                && !string.IsNullOrWhiteSpace(ri.RunId))
            {
                return ri.RunId.Trim();
            }

            string id = GameInspector.GetMember(run, "RunId")?.ToString()
                ?? GameInspector.GetMember(run, "Id")?.ToString();
            if (!string.IsNullOrWhiteSpace(id))
                return id.Trim();

            return $"runobj:{RuntimeHelpers.GetHashCode(run)}|{GameInspector.GetMember(run, "GameModeId")}";
        }
        catch
        {
            return $"runobj:{RuntimeHelpers.GetHashCode(run)}";
        }
    }

    private static bool IsRunAlreadyReconciledForStartingEntities(string runKey)
    {
        if (string.IsNullOrEmpty(runKey)) return false;
        lock (_js01ReconcileLock)
        {
            return _js01ReconciledRunKeys.Contains(runKey);
        }
    }

    private static bool TryMarkRunReconciledForStartingEntities(string runKey)
    {
        if (string.IsNullOrEmpty(runKey)) return false;
        lock (_js01ReconcileLock)
        {
            return _js01ReconciledRunKeys.Add(runKey);
        }
    }

    private static void UnmarkRunReconciledForStartingEntities(string runKey)
    {
        if (string.IsNullOrEmpty(runKey)) return;
        lock (_js01ReconcileLock)
        {
            _js01ReconciledRunKeys.Remove(runKey);
        }
    }

    private static bool IsCurrentRunAlreadyReconciledForJs01()
    {
        try
        {
            var run = GameInspector.GetDataRun();
            if (run == null) return false;
            string runKey = ResolveCurrentRunReconcileKey(run);
            return !string.IsNullOrEmpty(runKey) && IsRunAlreadyReconciledForStartingEntities(runKey);
        }
        catch
        {
            return false;
        }
    }

    private static void ScheduleStartingEntitiesReconcile(params int[] delaysMs)
    {
        if (delaysMs == null || delaysMs.Length == 0) return;
        try
        {
            int seq = Interlocked.Increment(ref _js01ReconcileSeq);
            for (int i = 0; i < delaysMs.Length; i++)
            {
                int delay = delaysMs[i];
                bool allowFallback = delay >= 2500;
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _js01ReconcileSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => TryReconcileStartingEntitiesOnMain(seq, allowFallback));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void TryReconcileStartingEntitiesOnMain(int? expectedSeq, bool allowFallbackWhileCardsToReveal)
    {
        if (expectedSeq.HasValue && Volatile.Read(ref _js01ReconcileSeq) != expectedSeq.Value)
            return;

        object run;
        object playerObj;
        IDictionary entities;
        object lookup;
        object bm;
        string runKey;

        try
        {
            string appStateName = GameInspector.GetAppStateName();
            if (string.IsNullOrEmpty(appStateName)
                || appStateName is "null" or "err" or "EmptyState" or "StartRunAppState" or "StartTournamentSpectateAppState" or "ReplayState")
            {
                return;
            }

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState
                && runState is ERunState.EndRunVictory or ERunState.EndRunDefeat)
            {
                return;
            }

            run = GameInspector.GetDataRun();
            if (run == null) return;

            runKey = ResolveCurrentRunReconcileKey(run);
            if (string.IsNullOrEmpty(runKey)) return;
            if (IsRunAlreadyReconciledForStartingEntities(runKey))
            {
                _js01StartupWindowUntil = 0f;
                return;
            }

            bm = GameInspector.GetBoardManagerCached();
            if (!IsBoardReadyAndSettledForStartingReconcile(bm, allowFallbackWhileCardsToReveal))
                return;

            playerObj = GameInspector.GetMember(run, "Player");
            entities = GameInspector.GetDataEntities();
            lookup = GameInspector.GetDataLookup();
            if (playerObj == null || entities == null || lookup == null)
                return;
        }
        catch
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _js01ReconcileInFlight, 1, 0) != 0)
            return;

        bool asyncContinuationOwnsRelease = false;
        try
        {
            if (IsRunAlreadyReconciledForStartingEntities(runKey))
            {
                _js01StartupWindowUntil = 0f;
                return;
            }

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null)
                return;

            var missingSocketEffects = new List<object>();
            var allPlayerBoardItems = new List<object>();
            var missingItems = new List<object>();
            var allPlayerSkills = new List<object>();

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, playerObj)) continue;

                if (IsSocketEffectCardObject(cardObj))
                {
                    if (!ic.LeftSocketId.HasValue) continue;
                    int sockIdx = (int)ic.LeftSocketId.Value;
                    if (sockIdx < 0 || sockIdx >= 10) continue;

                    // 防御性对齐：DTOUtils.GetSection 依赖 Section == Hand 将玩家插座映射至 BazaarBoard.ESections.Player
                    if (!ic.Section.HasValue && _cardSectionProp != null && _cardSectionProp.CanWrite)
                    {
                        try { _cardSectionProp.SetValue(cardObj, (EInventorySection?)EInventorySection.Hand); } catch { }
                    }

                    var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                    if (!IsUnityObjectAlive(ctrl))
                    {
                        missingSocketEffects.Add(cardObj);
                    }
                    continue;
                }

                if (ic.Type == ECardType.Item)
                {
                    if (!ic.LeftSocketId.HasValue || !ic.Section.HasValue) continue;
                    if (ic.Section.Value is not (EInventorySection.Hand or EInventorySection.Stash)) continue;

                    allPlayerBoardItems.Add(cardObj);
                    var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                    if (!IsUnityObjectAlive(ctrl))
                    {
                        missingItems.Add(cardObj);
                    }
                    continue;
                }

                if (ic.Type == ECardType.Skill)
                {
                    allPlayerSkills.Add(cardObj);
                }
            }

            // 核查玩家技能表现代理（PlayerSkillPresentationManager）是否齐全（3D 展示严格封顶前 40 枚，避免 41+ 技能局循环触发重建）
            int missingSkillsCount = CountMissingVisiblePlayerSkills(allPlayerSkills, lookup);

            // PC-P0-2：即便全部物品已有 3D 控制器，也先对全部在场玩家 Hand/Stash 物品执行一次容器对齐（防“已有 3D 卡但不在容器”）
            var iPlayer = playerObj as IPlayer;
            if (allPlayerBoardItems.Count > 0 && iPlayer != null)
            {
                EnsurePlayerItemsInContainersSafe(iPlayer, allPlayerBoardItems, entities);
            }

            // 快路径：Resume Run 或无开局预生成实体时所有控制器/技能代理已就绪，标记本局已幂等收口后零额外开销直接返回
            if (missingSocketEffects.Count == 0 && missingItems.Count == 0 && missingSkillsCount == 0)
            {
                TryMarkRunReconciledForStartingEntities(runKey);
                _js01StartupWindowUntil = 0f;
                return;
            }

            // 若存在缺失技能但 PlayerSkillPresentationManager 尚未初始化或正在刷新，延后到下一次重试而不提前标为已收口
            if (missingSkillsCount > 0)
            {
                var spm = GetStaticDataMember("PlayerSkillPresentationManager");
                if (!IsUnityObjectAlive(spm) || IsSkillBoardUpdating(spm))
                {
                    return;
                }
            }

            // 1. 容器真源对齐（全部在场玩家物品已在上方完成双遍安全对齐）：
            //    - SocketEffect：复用 P2-39 逻辑，同时安全写入 Player.Socket.Container 并对齐 Player.SocketEffects.Container
            //    - Skill：幂等同步至 Player.Skills 集合（供融合/光环检索）
            if (missingSocketEffects.Count > 0 && iPlayer != null)
            {
                SyncPlayerSocketEffectContainers(iPlayer, entities, syncLegacySocketEffectsContainer: true);
            }
            if (missingSkillsCount > 0)
            {
                EnsurePlayerSkillsListSynced(playerObj, allPlayerSkills);
            }

            // 2. 合并 SocketEffect + Item 执行单次受 P1-11 Finalizer 保护的 BoardManager.SpawnCards 差量补建；
            //    Skill 走独立的 PlayerSkillPresentationManager.Initialize(allPlayerSkills) 批量重建，避免触碰 OpponentSPM 或触发 P1-11 Add 克隆。
            //    严格遵循“确认有效发起/完成后再标记收口并累加统计”，避免反射失败或未实际补建时锁死重试与虚增计数。
            var missingBoardCards = new List<object>(missingSocketEffects.Count + missingItems.Count);
            missingBoardCards.AddRange(missingSocketEffects);
            missingBoardCards.AddRange(missingItems);

            if (missingBoardCards.Count > 0)
            {
                Task spawnTask = TryRespawnMissingCardsTask(bm, missingBoardCards, rebuildSkills: false);
                if (spawnTask == null)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[JS-01] BoardManager.SpawnCards did not launch for run={runKey} " +
                        $"(socketEffects={missingSocketEffects.Count}, items={missingItems.Count}); keeping unreconciled for retry.");
                    return;
                }

                if (!spawnTask.IsCompleted)
                {
                    // 异步补建已有效启动：先标记本 RunId 防止期间其它定时回调重入；若异步异常或后续技能重建未就绪则回退标记允许重试
                    TryMarkRunReconciledForStartingEntities(runKey);
                    _js01StartupWindowUntil = 0f;
                    asyncContinuationOwnsRelease = true;
                    int launchEpoch = Volatile.Read(ref _js01RunEpoch);
                    string runKeySnapshot = runKey;
                    var spawnedSocketEffectsSnapshot = missingSocketEffects;
                    var spawnedItemsSnapshot = missingItems;
                    var skillsSnapshot = missingSkillsCount > 0 ? allPlayerSkills : null;
                    int skillsMissingSnapshot = missingSkillsCount;

                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[JS-01] Reconciling starting pre-spawned entities (run={runKeySnapshot}): " +
                        $"socketEffects={spawnedSocketEffectsSnapshot.Count}, items={spawnedItemsSnapshot.Count}, skills={skillsMissingSnapshot}");

                    spawnTask.ContinueWith(completedTask =>
                    {
                        MainThreadDispatcher.Enqueue(() =>
                        {
                            // 若等待异步 SpawnCards 期间发生 Data.ResetRunData / 切场 / 局结束，旧局续体直接静默退出，严禁干扰新局
                            if (Volatile.Read(ref _js01RunEpoch) != launchEpoch)
                                return;
                            try
                            {
                                if (completedTask.IsFaulted || completedTask.IsCanceled)
                                {
                                    UnmarkRunReconciledForStartingEntities(runKeySnapshot);
                                    _js01StartupWindowUntil = Math.Max(_js01StartupWindowUntil, Time.unscaledTime + 4f);
                                    ScheduleStartingEntitiesReconcile(400, 1200);
                                    BazaarLauncherPlugin.Log?.LogWarning(
                                        $"[JS-01] Async SpawnCards faulted/canceled for run={runKeySnapshot}; unmarked reconciled for retry.");
                                    return;
                                }

                                if (spawnedSocketEffectsSnapshot.Count > 0)
                                    Interlocked.Add(ref _js01StartingSocketEffectsRecoveredCount, spawnedSocketEffectsSnapshot.Count);
                                if (spawnedItemsSnapshot.Count > 0)
                                    Interlocked.Add(ref _js01StartingItemsRecoveredCount, spawnedItemsSnapshot.Count);

                                FinalizeStartingBoardSpawnOnMain(bm, lookup, spawnedSocketEffectsSnapshot, spawnedItemsSnapshot);
                                if (skillsSnapshot != null && skillsSnapshot.Count > 0)
                                {
                                    if (!TryRebuildPlayerSkillPresentation(skillsSnapshot, skillsMissingSnapshot, isJs01Starting: true))
                                    {
                                        UnmarkRunReconciledForStartingEntities(runKeySnapshot);
                                        _js01StartupWindowUntil = Math.Max(_js01StartupWindowUntil, Time.unscaledTime + 4f);
                                        ScheduleStartingEntitiesReconcile(400, 1200);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.FinalizeStartingBoardSpawnOnMain: " + ex.Message);
                            }
                            finally
                            {
                                if (Volatile.Read(ref _js01RunEpoch) == launchEpoch)
                                {
                                    Interlocked.Exchange(ref _js01ReconcileInFlight, 0);
                                }
                            }
                        });
                    }, TaskScheduler.Default);
                }
                else
                {
                    if (spawnTask.IsFaulted || spawnTask.IsCanceled)
                    {
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"[JS-01] Sync SpawnCards faulted/canceled for run={runKey}; keeping unreconciled for retry.");
                        return;
                    }

                    if (missingSocketEffects.Count > 0)
                        Interlocked.Add(ref _js01StartingSocketEffectsRecoveredCount, missingSocketEffects.Count);
                    if (missingItems.Count > 0)
                        Interlocked.Add(ref _js01StartingItemsRecoveredCount, missingItems.Count);

                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[JS-01] Reconciled starting pre-spawned entities (run={runKey}): " +
                        $"socketEffects={missingSocketEffects.Count}, items={missingItems.Count}, skills={missingSkillsCount}");

                    FinalizeStartingBoardSpawnOnMain(bm, lookup, missingSocketEffects, missingItems);

                    bool skillsOk = missingSkillsCount == 0
                        || TryRebuildPlayerSkillPresentation(allPlayerSkills, missingSkillsCount, isJs01Starting: true);
                    if (skillsOk)
                    {
                        TryMarkRunReconciledForStartingEntities(runKey);
                        _js01StartupWindowUntil = 0f;
                    }
                }
            }
            else if (missingSkillsCount > 0)
            {
                if (TryRebuildPlayerSkillPresentation(allPlayerSkills, missingSkillsCount, isJs01Starting: true))
                {
                    TryMarkRunReconciledForStartingEntities(runKey);
                    _js01StartupWindowUntil = 0f;
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[JS-01] Reconciled starting pre-spawned skills (run={runKey}): skills={missingSkillsCount}");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryReconcileStartingEntitiesOnMain: " + ex.Message);
        }
        finally
        {
            if (!asyncContinuationOwnsRelease)
            {
                Interlocked.Exchange(ref _js01ReconcileInFlight, 0);
            }
        }
    }

    private static void FinalizeStartingBoardSpawnOnMain(
        object bm,
        object lookup,
        List<object> spawnedSocketEffects,
        List<object> spawnedItems)
    {
        if (!IsUnityObjectAlive(bm) || lookup == null) return;

        // 1. 若补建了手牌/背包物品，调用原生 MarkBoardAsDirty() 让 UpdateBoard() 消费 cardItemBoardAnimationController._cardsForMovement，
        //    同时兜底确保手牌可见（背包未打开时保留原生 hideOnSpawn 隐藏态）
        if (spawnedItems != null && spawnedItems.Count > 0)
        {
            try { _bmMarkBoardAsDirtyMethod?.Invoke(bm, null); } catch { }

            for (int i = 0; i < spawnedItems.Count; i++)
            {
                var itemObj = spawnedItems[i];
                if (itemObj is not ICard ic || ic.Section != EInventorySection.Hand) continue;
                var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { itemObj });
                if (!IsUnityObjectAlive(ctrl)) continue;

                EnsureCardControllerVisibleCache(ctrl);
                bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                if (!visible)
                {
                    ForceShowCardController(ctrl);
                }
            }
        }

        // 2. 补建的 SocketEffect 在非翻牌稳态下兜底执行一次幂等 CheckInitialSocketState()，
        //    确保空槽位立即激活冰火/音符 3D 特效与悬停碰撞体，已占位槽位自动退活并交由物品卡面展示 Heated/Chilled VFX
        if (spawnedSocketEffects != null && spawnedSocketEffects.Count > 0 && _seCheckInitialSocketStateMethod != null)
        {
            bool isRevealing = (_bmIsRevealingField?.GetValue(bm) is bool rf && rf)
                || (_bmIsRevealingField == null && _bmIsRevealingProp?.GetValue(bm) is bool rp && rp);
            if (!isRevealing)
            {
                for (int i = 0; i < spawnedSocketEffects.Count; i++)
                {
                    var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { spawnedSocketEffects[i] });
                    if (IsUnityObjectAlive(ctrl) && _seCheckInitialSocketStateMethod.DeclaringType.IsInstanceOfType(ctrl))
                    {
                        try { _seCheckInitialSocketStateMethod.Invoke(ctrl, null); } catch { }
                    }
                }
            }
        }
    }

    private static HashSet<InstanceId> CollectAliveSkillProxyInstanceIds(object lookup)
    {
        var existingSkillIds = new HashSet<InstanceId>();
        if (lookup == null) return existingSkillIds;

        _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_lookupGetSkillProxiesMethod?.Invoke(lookup, null) is IEnumerable proxies)
        {
            foreach (var proxy in proxies)
            {
                if (!IsUnityObjectAlive(proxy)) continue;
                var c = GameInspector.GetMember(proxy, "Card");
                if (c is ICard pic)
                {
                    existingSkillIds.Add(pic.GetInstanceId());
                }
            }
        }
        return existingSkillIds;
    }

    private readonly struct ContainerPlacementTarget
    {
        public readonly ICard Card;
        public readonly ISocketable Socketable;
        public readonly InstanceId ItemId;
        public readonly EInventorySection Section;
        public readonly SocketedContainer Container;
        public readonly SocketedContainer OppositeContainer;
        public readonly int Left;
        public readonly int Width;

        public ContainerPlacementTarget(
            ICard card,
            ISocketable socketable,
            InstanceId itemId,
            EInventorySection section,
            SocketedContainer container,
            SocketedContainer oppositeContainer,
            int left,
            int width)
        {
            Card = card;
            Socketable = socketable;
            ItemId = itemId;
            Section = section;
            Container = container;
            OppositeContainer = oppositeContainer;
            Left = left;
            Width = width;
        }
    }

    /// <summary>
    /// JS-01 & 方案 B（PC-P0-3）：双遍冲突安全将玩家 Item 写入 Player.Hand.Container / Player.Stash.Container。
    /// 入口执行完整防拖拽/切仓/动画/待删竞态守卫；双遍放置避免换位互锁与失败蒸发；
    /// 严格校验 sockId >= 0 &amp;&amp; sockId + width &lt;= 10、脏占位用 RemoveSocketableCompletely 清理、校验 PlaceOnSocket 返回值。
    /// </summary>
    private static void EnsurePlayerItemsInContainersSafe(
        IPlayer player,
        List<object> items,
        IDictionary entities,
        bool allowInServerSimHandler = false)
    {
        if (player == null || items == null || items.Count == 0) return;

        var bm = GameInspector.GetBoardManagerCached();
        if (!IsSafeForContainerReconcile(bm, allowInServerSimHandler)) return;

        var handContainer = player.Hand?.Container;
        var stashContainer = player.Stash?.Container;

        var pendingMoves = new List<ContainerPlacementTarget>(items.Count);
        var movingIds = new HashSet<InstanceId>();
        var movingRefs = new HashSet<ISocketable>();
        // 追踪本批次已预留的目标槽位，防止同批次内两张卡声明重叠区间互相踩踏
        int reservedHandMask = 0;
        int reservedStashMask = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var itemObj = items[i];
            if (itemObj is not ICard ic || itemObj is not ISocketable socketable) continue;
            if (!ReferenceEquals(ic.Owner, player) || !ic.Section.HasValue || !ic.LeftSocketId.HasValue) continue;

            EInventorySection section = ic.Section.Value;
            SocketedContainer container = section switch
            {
                EInventorySection.Hand => handContainer,
                EInventorySection.Stash => stashContainer,
                _ => null,
            };
            SocketedContainer oppositeContainer = section switch
            {
                EInventorySection.Hand => stashContainer,
                EInventorySection.Stash => handContainer,
                _ => null,
            };
            if (container?.Sockets == null) continue;

            int left = (int)ic.LeftSocketId.Value;
            int width = Math.Clamp((int)ic.Size, 1, 3);
            int maxSockets = Math.Min(container.Sockets.Length, 10);
            // PC-P0-3：严格校验边界 [0, 10]，杜绝越界解锁 bit 10..15 或传非法槽位给 PlaceOnSocket
            if (left < 0 || left + width > maxSockets) continue;

            InstanceId itemId = ic.GetInstanceId();

            // 无论目标容器是否已落位，先摘除对侧容器中的残留双占（彻底防止 Hand/Stash 双容器同时持有同一物品）
            RemoveSocketableCompletely(oppositeContainer, socketable, itemId);

            // 若目标区间已全部准确指向同一实例，仅清理区外残影槽位后直接跳过
            bool alreadyPlaced = true;
            for (int s = left; s < left + width; s++)
            {
                if (!ReferenceEquals(container.Sockets[s], socketable))
                {
                    alreadyPlaced = false;
                    break;
                }
            }
            if (alreadyPlaced)
            {
                ClearStraySocketableOutsideRange(container, socketable, itemId, left, width);
                continue;
            }

            int targetMask = 0;
            for (int s = left; s < left + width; s++)
            {
                targetMask |= (1 << s);
            }

            if (section == EInventorySection.Hand)
            {
                if ((reservedHandMask & targetMask) != 0) continue;
                reservedHandMask |= targetMask;
            }
            else if (section == EInventorySection.Stash)
            {
                if ((reservedStashMask & targetMask) != 0) continue;
                reservedStashMask |= targetMask;
            }

            pendingMoves.Add(new ContainerPlacementTarget(ic, socketable, itemId, section, container, oppositeContainer, left, width));
            movingRefs.Add(socketable);
            if (!EqualityComparer<InstanceId>.Default.Equals(itemId, default))
            {
                movingIds.Add(itemId);
            }
        }

        if (pendingMoves.Count == 0) return;

        // 冲突预检：识别可安全放置的项与需清理的脏占位；对被“非本批移动中的合法在场物品”占用的项予以跳过，绝不强行覆盖或提前摘除
        var approvedMoves = new List<ContainerPlacementTarget>(pendingMoves.Count);
        var staleToEvict = new List<(SocketedContainer Container, ISocketable Occupant, InstanceId OccupantId)>(4);

        for (int i = 0; i < pendingMoves.Count; i++)
        {
            var move = pendingMoves[i];
            bool blockedByLiveItem = false;
            List<(ISocketable Occupant, InstanceId OccupantId)> localStale = null;

            for (int s = move.Left; s < move.Left + move.Width; s++)
            {
                var occ = move.Container.Sockets[s];
                if (occ == null || ReferenceEquals(occ, move.Socketable)) continue;

                InstanceId occId = occ is ICard occIdCard ? occIdCard.GetInstanceId() : default;
                bool hasOccId = !EqualityComparer<InstanceId>.Default.Equals(occId, default);

                // 同批次内互换位置（如 A <-> B）的合法伙伴会在 Pass 1 同步让位，不构成阻塞
                if (movingRefs.Contains(occ) || (hasOccId && movingIds.Contains(occId)))
                    continue;

                bool isLiveValidOccupant = false;
                if (occ is ICard occCard && ReferenceEquals(occCard.Owner, player)
                    && occCard.Section == move.Section && occCard.LeftSocketId.HasValue
                    && entities != null && entities.Contains(occCard.GetInstanceId()))
                {
                    int occLeft = (int)occCard.LeftSocketId.Value;
                    int occWidth = Math.Clamp((int)occCard.Size, 1, 3);
                    if (s >= occLeft && s < occLeft + occWidth)
                    {
                        isLiveValidOccupant = true;
                    }
                }

                if (isLiveValidOccupant)
                {
                    blockedByLiveItem = true;
                    break;
                }

                localStale ??= new List<(ISocketable, InstanceId)>(2);
                localStale.Add((occ, occId));
            }

            if (blockedByLiveItem)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[JS-01] Skipping container placement for item {move.ItemId} at {move.Section}:{move.Left} because target slot is occupied by another live item.");
                continue;
            }

            approvedMoves.Add(move);
            if (localStale != null)
            {
                for (int r = 0; r < localStale.Count; r++)
                {
                    staleToEvict.Add((move.Container, localStale[r].Occupant, localStale[r].OccupantId));
                }
            }
        }

        if (approvedMoves.Count == 0) return;

        // 备份改动前槽位快照，若 Pass 2 中任一 PlaceOnSocket 失败可按原槽位恢复，彻底杜绝卡牌蒸发
        ISocketable[] handBackup = handContainer?.Sockets != null ? (ISocketable[])handContainer.Sockets.Clone() : null;
        ISocketable[] stashBackup = stashContainer?.Sockets != null ? (ISocketable[])stashContainer.Sockets.Clone() : null;

        // Pass 1：统一清理脏占位（改用 RemoveSocketableCompletely 扫清多槽/重复残影）并摘除本批待移动物品的旧占位
        for (int r = 0; r < staleToEvict.Count; r++)
        {
            var entry = staleToEvict[r];
            RemoveSocketableCompletely(entry.Container, entry.Occupant, entry.OccupantId);
        }

        for (int i = 0; i < approvedMoves.Count; i++)
        {
            var move = approvedMoves[i];
            RemoveSocketableCompletely(move.OppositeContainer, move.Socketable, move.ItemId);
            RemoveSocketableCompletely(move.Container, move.Socketable, move.ItemId);
        }

        // Pass 2：按合法区间 [0, 10) 解锁掩码并放置，严格校验 PlaceOnSocket 返回值，失败时回补原槽位防止蒸发
        for (int i = 0; i < approvedMoves.Count; i++)
        {
            var move = approvedMoves[i];
            int maxSockets = Math.Min(move.Container.Sockets.Length, 10);
            if (move.Left < 0 || move.Left + move.Width > maxSockets)
            {
                RestoreSocketableFromBackupIfFree(move.Socketable, move.ItemId, handContainer, handBackup, stashContainer, stashBackup);
                continue;
            }

            int neededMask = 0;
            for (int s = move.Left; s < move.Left + move.Width; s++)
            {
                neededMask |= (1 << s);
            }
            neededMask &= 0x03FF;
            ushort curMask = move.Container.UnlockedSockets;
            ushort nextMask = (ushort)(curMask | neededMask);
            if (nextMask != curMask)
            {
                move.Container.UnlockedSockets = nextMask;
            }

            bool placed = move.Container.PlaceOnSocket(move.Socketable, move.Card.LeftSocketId.Value);
            if (!placed)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[JS-01] PlaceOnSocket returned false for item {move.ItemId} at {move.Section}:{move.Left} (width={move.Width}); restoring prior container slots to prevent evaporation.");
                RestoreSocketableFromBackupIfFree(move.Socketable, move.ItemId, handContainer, handBackup, stashContainer, stashBackup);
            }
        }
    }

    private static void RestoreSocketableFromBackupIfFree(
        ISocketable socketable,
        InstanceId itemId,
        SocketedContainer handContainer,
        ISocketable[] handBackup,
        SocketedContainer stashContainer,
        ISocketable[] stashBackup)
    {
        if (socketable == null) return;
        if (TryRestoreInSingleContainer(socketable, itemId, handContainer, handBackup)) return;
        TryRestoreInSingleContainer(socketable, itemId, stashContainer, stashBackup);
    }

    private static bool TryRestoreInSingleContainer(
        ISocketable socketable,
        InstanceId itemId,
        SocketedContainer container,
        ISocketable[] backup)
    {
        if (container?.Sockets == null || backup == null) return false;
        bool hasValidId = !EqualityComparer<InstanceId>.Default.Equals(itemId, default);
        int len = Math.Min(container.Sockets.Length, backup.Length);
        bool foundAny = false;
        for (int i = 0; i < len; i++)
        {
            var prev = backup[i];
            if (prev == null) continue;
            if (ReferenceEquals(prev, socketable)
                || (hasValidId && prev is ICard pc && EqualityComparer<InstanceId>.Default.Equals(pc.GetInstanceId(), itemId)))
            {
                foundAny = true;
                if (container.Sockets[i] != null && !ReferenceEquals(container.Sockets[i], socketable))
                {
                    return false;
                }
            }
        }
        if (!foundAny) return false;

        for (int i = 0; i < len; i++)
        {
            var prev = backup[i];
            if (prev == null) continue;
            if (ReferenceEquals(prev, socketable)
                || (hasValidId && prev is ICard pc && EqualityComparer<InstanceId>.Default.Equals(pc.GetInstanceId(), itemId)))
            {
                container.Sockets[i] = socketable;
            }
        }
        return true;
    }

    /// <summary>JS-01：幂等同步玩家开局技能至 Data.Run.Player.Skills，避免缺失 PlayerSkillEquipped 事件导致融合/光环检测漏判。</summary>
    private static void EnsurePlayerSkillsListSynced(object playerObj, List<object> allPlayerSkills)
    {
        if (playerObj == null || allPlayerSkills == null || allPlayerSkills.Count == 0) return;
        try
        {
            if (GameInspector.GetMember(playerObj, "Skills") is not IList skillsList) return;
            var listType = skillsList.GetType();
            Type elemType = listType.IsGenericType ? listType.GetGenericArguments()[0] : null;

            var existingIds = new HashSet<InstanceId>();
            for (int i = 0; i < skillsList.Count; i++)
            {
                if (skillsList[i] is ICard existing)
                {
                    existingIds.Add(existing.GetInstanceId());
                }
            }

            for (int i = 0; i < allPlayerSkills.Count; i++)
            {
                var sk = allPlayerSkills[i];
                if (sk is not ICard sic) continue;
                if (elemType != null && !elemType.IsInstanceOfType(sk)) continue;
                if (existingIds.Add(sic.GetInstanceId()))
                {
                    skillsList.Add(sk);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsurePlayerSkillsListSynced: " + ex.Message);
        }
    }

    /// <summary>
    /// 计算玩家 3D 技能展示栏缺失代理数：按 TemplateId 去重并与 <see cref="SkillBoardVisibleCap"/>（40）取小，
    /// 彻底避免 41+ 技能局因为溢出技能不生成 3D 代理而反复触发 Initialize 重建闪烁。
    /// </summary>
    private static int CountMissingVisiblePlayerSkills(List<object> allPlayerSkills, object lookup)
    {
        if (allPlayerSkills == null || allPlayerSkills.Count == 0 || lookup == null) return 0;
        var existingSkillIds = CollectAliveSkillProxyInstanceIds(lookup);
        var seenTpls = new HashSet<Guid>();
        int uniqueCount = 0;
        int presentUniqueCount = 0;
        for (int i = 0; i < allPlayerSkills.Count; i++)
        {
            var sk = allPlayerSkills[i];
            if (sk == null) continue;
            if (GameInspector.GetMember(sk, "TemplateId") is Guid tplId && tplId != Guid.Empty)
            {
                if (!seenTpls.Add(tplId)) continue;
            }
            uniqueCount++;
            if (sk is ICard sic && existingSkillIds.Contains(sic.GetInstanceId()))
                presentUniqueCount++;
        }
        int expectedVisible = Math.Min(uniqueCount, SkillBoardVisibleCap);
        if (existingSkillIds.Count >= expectedVisible || presentUniqueCount >= expectedVisible)
            return 0;
        return Math.Max(0, expectedVisible - Math.Max(presentUniqueCount, existingSkillIds.Count));
    }

    /// <summary>
    /// 通过 PlayerSkillPresentationManager.Initialize 批量重建玩家技能代理（已挂载 P1-44 去重与索引复位补丁），
    /// 彻底规避逐个 Add() 导致的 P1-11 技能栏克隆爆炸与 OpponentSkillPresenationManager 误触风险。
    /// </summary>
    private static bool TryRebuildPlayerSkillPresentation(List<object> allPlayerSkills, int missingSkills, bool isJs01Starting)
    {
        if (allPlayerSkills == null || allPlayerSkills.Count == 0) return false;
        try
        {
            var spm = GetStaticDataMember("PlayerSkillPresentationManager");
            if (!IsUnityObjectAlive(spm) || IsSkillBoardUpdating(spm)) return false;

            _playerSpmInitMethod ??= spm.GetType().GetMethod("Initialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_playerSpmInitMethod == null) return false;

            var ps = _playerSpmInitMethod.GetParameters();
            if (ps.Length != 1 || !ps[0].ParameterType.IsGenericType) return false;

            var elemType = ps[0].ParameterType.GetGenericArguments()[0];
            var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType));
            for (int i = 0; i < allPlayerSkills.Count; i++)
            {
                if (elemType.IsInstanceOfType(allPlayerSkills[i]))
                {
                    typedList.Add(allPlayerSkills[i]);
                }
            }
            if (typedList.Count == 0) return false;

            _ = _playerSpmInitMethod.Invoke(spm, new object[] { typedList });
            if (isJs01Starting)
            {
                Interlocked.Add(ref _js01StartingSkillsRecoveredCount, Math.Max(1, missingSkills));
                BazaarLauncherPlugin.Log?.LogInfo($"[JS-01] Rebuilt {typedList.Count} starting player skill(s) via Initialize (missing={missingSkills})");
            }
            else
            {
                Interlocked.Add(ref _resumeSkillsRecoveredCount, Math.Max(1, missingSkills));
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Resume sweep rebuilt {typedList.Count} player skill(s) (missing={missingSkills})");
            }
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryRebuildPlayerSkillPresentation: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// B051-A (#1002/#1005)：玩家装备技能（尤其每日海克斯/升级技能紧跟拆包切 Choice 态）后武装短窗巡检，
    /// 兜底修复因跨态打断 PlaySkillPurchaseAnimation 导致新技能代理停留在 SetActive(false) 或 NewDay 遮罩期漏建而不显示。
    /// </summary>
    internal static void ArmPostSkillEquippedVerificationWindow()
    {
        try
        {
            _resumeIntegritySweepWindowUntil = Math.Max(_resumeIntegritySweepWindowUntil, Time.unscaledTime + 4.5f);
            ScheduleResumeIntegritySweep(420, 1150, 2200);
        }
        catch { }
    }

    internal static void SchedulePostReplayPlayerBoardSync()
    {
        try
        {
            _resumeIntegritySweepWindowUntil = Math.Max(_resumeIntegritySweepWindowUntil, Time.unscaledTime + 3.0f);
            ScheduleResumeIntegritySweep(80, 320);
        }
        catch { }
    }

    private static void ScheduleResumeIntegritySweep(params int[] delaysMs)
    {
        if (delaysMs == null || delaysMs.Length == 0) return;
        try
        {
            int seq = Interlocked.Increment(ref _resumeReconcileSeq);
            for (int i = 0; i < delaysMs.Length; i++)
            {
                int delay = delaysMs[i];
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _resumeReconcileSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => RunResumeIntegritySweepOnMain(seq));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void RunResumeIntegritySweepOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _resumeReconcileSeq) != expectedSeq) return;
            if (_dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool canDisp && !canDisp) return;
            if (IsSimHandlersProcessing()) return;

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || IsBoardManagerBusy(bm)) return;
            if (!IsSafeForContainerReconcile(bm, allowInServerSimHandler: false)) return;

            // 若仍处于开局启动窗口且首帧待揭示卡尚未播完，暂缓巡检以免抢在 JS-01 前提前补建漏写容器
            if (Time.unscaledTime <= _js01StartupWindowUntil
                && _bmHasCardsToRevealMethod != null
                && _bmHasCardsToRevealMethod.Invoke(bm, null) is bool stillHasReveal && stillHasReveal)
            {
                return;
            }

            // 先由 JS-01 统一完成一次开局预生成实体（含 SocketEffect / 预设 Item / 预设 Skill）的容器对齐与差量补建；
            // 在开局启动窗口内，只要 JS-01 正在异步执行或当前局尚未通过 JS-01 全门控收口（如地毯展开/技能栏更新/SPM 未就绪等），
            // 均直接让行给 JS-01，严禁绕过 JS-01 门控抢跑导致并发重入、漏同步 SocketEffect 或误计 Resume 计数
            TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
            if (Volatile.Read(ref _js01ReconcileInFlight) != 0) return;

            var run = GameInspector.GetDataRun();
            if (run == null) return;
            if (Time.unscaledTime <= _js01StartupWindowUntil)
            {
                string runKey = ResolveCurrentRunReconcileKey(run);
                if (string.IsNullOrEmpty(runKey) || !IsRunAlreadyReconciledForStartingEntities(runKey))
                {
                    return;
                }
            }

            var player = GameInspector.GetMember(run, "Player");
            var entities = GameInspector.GetDataEntities();
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (player == null || entities == null || lookup == null) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null) return;

            var allPlayerBoardItems = new List<object>();
            var missingPlayerItems = new List<object>();
            var allPlayerSkills = new List<object>();
            int revealedHiddenHand = 0;

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, player)) continue;

                if (ic.Type == ECardType.Skill)
                {
                    allPlayerSkills.Add(cardObj);
                    continue;
                }

                if (ic.Type != ECardType.Item) continue;

                if (ic.LeftSocketId.HasValue && ic.Section is EInventorySection.Hand or EInventorySection.Stash)
                {
                    allPlayerBoardItems.Add(cardObj);
                }

                var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                if (!IsUnityObjectAlive(ctrl))
                {
                    missingPlayerItems.Add(cardObj);
                    continue;
                }

                // 修复 Resume 中因 _playerCardsOnBoard.Clear() 或 PlayRevealAnimations 跳过而卡死在 ShowCard(false) 的玩家手牌
                var secObj = GameInspector.GetMember(cardObj, "Section");
                if (secObj is EInventorySection sec && sec == EInventorySection.Hand)
                {
                    EnsureCardControllerVisibleCache(ctrl);
                    bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                    if (!visible)
                    {
                        ForceShowCardController(ctrl);
                        revealedHiddenHand++;
                    }
                }
            }

            // PC-P0-2：对全部在场玩家 Hand/Stash 物品（含已有 3D 卡但容器缺失者）统一先执行一次安全容器对齐
            if (allPlayerBoardItems.Count > 0 && player is IPlayer iPlayerResume)
            {
                EnsurePlayerItemsInContainersSafe(iPlayerResume, allPlayerBoardItems, entities);
            }

            if (revealedHiddenHand > 0)
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, revealedHiddenHand);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Resume sweep revealed {revealedHiddenHand} hidden player hand item(s)");
            }

            if (missingPlayerItems.Count > 0)
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, missingPlayerItems.Count);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Resume sweep respawning {missingPlayerItems.Count} missing player item controller(s)");
                TryRespawnMissingCardsAndMarkDirty(bm, missingPlayerItems, rebuildSkills: false, expectedSeq: expectedSeq, isPlayerSpawnSweep: false);
            }

            // 核验全部玩家技能在 PlayerSkillPresentationManager 中均有对应代理渲染器，缺失则批量 Initialize 重建；
            // B051-A：若代理已进 _skillList 但因跨态拆包打断 PlaySkillPurchaseAnimation 遗留在 SetActive(false) / zero-scale，就地激活显形！
            if (allPlayerSkills.Count > 0)
            {
                EnsurePlayerSkillsListSynced(player, allPlayerSkills);
                var spmCheck = GetStaticDataMember("PlayerSkillPresentationManager");
                if (!IsSkillBoardUpdating(spmCheck))
                {
                    _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_lookupGetSkillProxiesMethod?.Invoke(lookup, null) is IEnumerable skillProxies)
                    {
                        foreach (var proxy in skillProxies)
                        {
                            if (proxy is not Component pc || pc == null || pc.gameObject == null) continue;
                            var c = GameInspector.GetMember(proxy, "Card");
                            if (c == null || !ReferenceEquals(GameInspector.GetMember(c, "Owner"), player)) continue;
                            if (!pc.gameObject.activeSelf)
                            {
                                pc.gameObject.SetActive(true);
                            }
                            if (pc.transform.localScale.sqrMagnitude < 0.001f)
                            {
                                pc.transform.localScale = Vector3.one;
                            }
                        }
                    }
                }

                int missingSkills = CountMissingVisiblePlayerSkills(allPlayerSkills, lookup);
                if (missingSkills > 0)
                {
                    TryRebuildPlayerSkillPresentation(allPlayerSkills, missingSkills, isJs01Starting: false);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RunResumeIntegritySweepOnMain: " + ex.Message);
        }
    }

    private static void TryRespawnMissingCards(object bm, List<object> cards, bool rebuildSkills)
    {
        _ = TryRespawnMissingCardsTask(bm, cards, rebuildSkills);
    }

    /// <summary>
    /// PC-P0-2：补建缺失控制器并在 SpawnCards 完成后于主线程补调 BoardManager.MarkBoardAsDirty()，确保 3D 棋盘槽位与交互即时生效。
    /// </summary>
    private static void TryRespawnMissingCardsAndMarkDirty(object bm, List<object> cards, bool rebuildSkills, int expectedSeq, bool isPlayerSpawnSweep)
    {
        Task spawnTask = TryRespawnMissingCardsTask(bm, cards, rebuildSkills);
        if (spawnTask == null) return;

        if (spawnTask.IsCompleted)
        {
            if (!spawnTask.IsFaulted && !spawnTask.IsCanceled && IsUnityObjectAlive(bm))
            {
                try { _bmMarkBoardAsDirtyMethod?.Invoke(bm, null); } catch { }
            }
            return;
        }

        var capturedBm = bm;
        spawnTask.ContinueWith(completedTask =>
        {
            if (completedTask.IsFaulted || completedTask.IsCanceled) return;
            MainThreadDispatcher.Enqueue(() =>
            {
                try
                {
                    int curSeq = isPlayerSpawnSweep
                        ? Volatile.Read(ref _playerSpawnSweepSeq)
                        : Volatile.Read(ref _resumeReconcileSeq);
                    if (curSeq != expectedSeq) return;
                    if (!IsUnityObjectAlive(capturedBm)) return;
                    _bmMarkBoardAsDirtyMethod?.Invoke(capturedBm, null);
                }
                catch { }
            });
        }, TaskScheduler.Default);
    }

    private static Task TryRespawnMissingCardsTask(object bm, List<object> cards, bool rebuildSkills)
    {
        if (bm == null || cards == null || cards.Count == 0 || _bmSpawnCardsMethod == null) return null;
        try
        {
            var ps = _bmSpawnCardsMethod.GetParameters();
            if (ps.Length < 6 || !ps[0].ParameterType.IsGenericType) return null;
            var elemType = ps[0].ParameterType.GetGenericArguments()[0];
            var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType));
            for (int i = 0; i < cards.Count; i++)
            {
                if (elemType.IsInstanceOfType(cards[i]))
                    typedList.Add(cards[i]);
            }
            if (typedList.Count == 0) return null;

            var invokeArgs = new object[ps.Length];
            invokeArgs[0] = typedList;
            invokeArgs[1] = false;
            invokeArgs[2] = false;
            invokeArgs[3] = true;
            invokeArgs[4] = true;
            invokeArgs[5] = rebuildSkills;
            for (int i = 6; i < ps.Length; i++)
            {
                invokeArgs[i] = ps[i].HasDefaultValue
                    ? ps[i].DefaultValue
                    : (ps[i].ParameterType == typeof(bool) ? (object)true : null);
            }

            return _bmSpawnCardsMethod.Invoke(bm, invokeArgs) as Task;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryRespawnMissingCardsTask: " + ex.Message);
            return null;
        }
    }

    private static void EnsureCardControllerVisibleCache(object ctrl)
    {
        if (ctrl == null) return;
        var t = ctrl.GetType();
        if (_ufCardCtrlIsVisibleProp == null || !_ufCardCtrlIsVisibleProp.DeclaringType.IsInstanceOfType(ctrl))
            _ufCardCtrlIsVisibleProp = t.GetProperty("IsCardVisible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_ufCardCtrlShowCardMethod == null || !_ufCardCtrlShowCardMethod.DeclaringType.IsInstanceOfType(ctrl))
            _ufCardCtrlShowCardMethod = t.GetMethod("ShowCard", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
        // CardController.Animator 为 public Animator 字段（CardController.cs:61），优先按继承链查找字段并保留属性兜底
        if (_ufCardCtrlAnimatorField == null || !_ufCardCtrlAnimatorField.DeclaringType.IsInstanceOfType(ctrl))
            _ufCardCtrlAnimatorField = FindFieldInHierarchy(t, "Animator");
        if (_ufCardCtrlAnimatorField == null && (_ufCardCtrlAnimatorProp == null || !_ufCardCtrlAnimatorProp.DeclaringType.IsInstanceOfType(ctrl)))
            _ufCardCtrlAnimatorProp = t.GetProperty("Animator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
    }

    private static void ForceShowCardController(object ctrl)
    {
        if (ctrl == null) return;
        try
        {
            _ufCardCtrlShowCardMethod?.Invoke(ctrl, new object[] { true });
            if (ctrl is Component ctrlComp && !ctrlComp.gameObject.activeInHierarchy)
            {
                return;
            }
            var anim = _ufCardCtrlAnimatorField != null
                ? _ufCardCtrlAnimatorField.GetValue(ctrl)
                : _ufCardCtrlAnimatorProp?.GetValue(ctrl);
            if (IsUnityObjectAlive(anim) && (anim is not Behaviour animBeh || animBeh.isActiveAndEnabled))
            {
                if (_ufAnimCardFaceUpParamField == null)
                {
                    var defType = AccessTools.TypeByName("TheBazaar.AnimationParameterDefinitions") ?? GameInspector.FindTypeSafe("AnimationParameterDefinitions");
                    _ufAnimCardFaceUpParamField = defType?.GetField("CardFaceUpParam", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
                var paramVal = _ufAnimCardFaceUpParamField?.GetValue(null);
                if (paramVal is int hash)
                {
                    _ufAnimatorSetBoolHashMethod ??= anim.GetType().GetMethod("SetBool", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(bool) }, null);
                    _ufAnimatorSetBoolHashMethod?.Invoke(anim, new object[] { hash, true });
                }
                else if (paramVal is string name && !string.IsNullOrEmpty(name))
                {
                    _ufAnimatorSetBoolStrMethod ??= anim.GetType().GetMethod("SetBool", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string), typeof(bool) }, null);
                    _ufAnimatorSetBoolStrMethod?.Invoke(anim, new object[] { name, true });
                }
            }
        }
        catch { }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  5. 问题 3（StartRunAppState.OnEnter 静态锁强清）& 问题 7/7+（商店融合早退清残影 + 跨区落槽去重）
    // ════════════════════════════════════════════════════════════════════════

    private static void StartRunOnEnterResetStaticLocksPrefix()
    {
        // 进入新局或重进对局时先强清官方未复位的 4 项静态拖拽/选卡锁，防止跨局残留锁死交互
        ResetVanillaStaticInteractionLocks("StartRunAppState.OnEnter");
    }

    private static void RemoveSocketableCompletely(SocketedContainer container, ISocketable socketable, InstanceId itemId)
    {
        if (container?.Sockets == null || socketable == null) return;
        container.Remove(socketable);
        ClearSocketableMatchesFromSockets(container.Sockets, socketable, itemId);
    }

    private static void ClearStraySocketableOutsideRange(SocketedContainer container, ISocketable socketable, InstanceId itemId, int keepLeft, int keepWidth)
    {
        var sockets = container?.Sockets;
        if (sockets == null || socketable == null) return;
        bool hasValidId = !EqualityComparer<InstanceId>.Default.Equals(itemId, default);
        for (int i = 0; i < sockets.Length; i++)
        {
            if (i >= keepLeft && i < keepLeft + keepWidth) continue;
            var slot = sockets[i];
            if (slot == null) continue;
            if (ReferenceEquals(slot, socketable)
                || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId)))
            {
                sockets[i] = null;
            }
        }
    }

    private static bool ClearSocketableMatchesFromSockets(ISocketable[] sockets, ISocketable item, InstanceId itemId)
    {
        if (sockets == null || item == null) return false;
        bool hasValidId = !EqualityComparer<InstanceId>.Default.Equals(itemId, default);
        bool removed = false;
        for (int i = 0; i < sockets.Length; i++)
        {
            var slot = sockets[i];
            if (slot == null) continue;
            if (ReferenceEquals(slot, item)
                || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId)))
            {
                sockets[i] = null;
                removed = true;
            }
        }
        return removed;
    }

    /// <summary>
    /// 问题 7 & 7+：跨区移动（Hand &lt;-&gt; Stash 或换毯）前对目标容器执行去重，
    /// 防止因既往双占导致 BuildToLinkedList / SwapItemsOnToBoard 将同一物品自我克隆成两份。
    /// </summary>
    private static void SocketOpsMoveDifferentCarpetPrefix(ISocketable item, IPlayerInventory toInventory, IPlayerInventory fromInventory)
    {
        try
        {
            if (item == null || toInventory?.Container?.Sockets == null) return;
            if (ReferenceEquals(toInventory, fromInventory)) return;

            InstanceId itemId = item is ICard ic ? ic.GetInstanceId() : default;
            if (ClearSocketableMatchesFromSockets(toInventory.Container.Sockets, item, itemId))
            {
                int cnt = Interlocked.Increment(ref _socketOpsDifferentCarpetDedupedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[UserFix] SocketOperations.MoveCardToSocketOnDifferentCarpet 目标容器去重：已摘除残留重复项 (id={itemId}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SocketOpsMoveDifferentCarpetPrefix: " + ex.Message);
        }
    }

    /// <summary>
    /// 问题 7 & 7+：跨区移动成功后核验源容器，摘除可能因同 InstanceId 不同对象引用而漏删的残影项。
    /// </summary>
    private static void SocketOpsMoveDifferentCarpetPostfix(ISocketable item, IPlayerInventory toInventory, IPlayerInventory fromInventory, (bool, List<ISocketable>) __result)
    {
        try
        {
            if (!__result.Item1 || item == null || fromInventory?.Container?.Sockets == null) return;
            if (ReferenceEquals(toInventory, fromInventory)) return;

            InstanceId itemId = item is ICard ic ? ic.GetInstanceId() : default;
            if (ClearSocketableMatchesFromSockets(fromInventory.Container.Sockets, item, itemId))
            {
                Interlocked.Increment(ref _socketOpsDifferentCarpetDedupedCount);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SocketOpsMoveDifferentCarpetPostfix: " + ex.Message);
        }
    }

    /// <summary>
    /// 问题 7+ 与 BUG-YEWW 统一收口：
    /// 1) 无论正常融合还是早退分支，均立即通过 ClientVfxAudioHygiene.SanitizeFusionTransitionVisuals 复位源卡/目标卡
    ///    _isInUpgradePreview、全品阶熄灭旧阶 FusionCardGlare 与联动 Hint 绿框、并调用 BoardManager.ClearCardHighlights()；
    /// 2) 正常异步融合路径在动画收尾后补调一次 SanitizeFusionTransitionVisuals + RefreshFusion()，杜绝新阶卡残留旧阶箭标；
    /// 3) 早退路径保留既有 CardsPendingRemoval 3D 源卡残影清扫并补跑 RefreshFusion()。
    /// </summary>
    private static void BoardManagerOnCardFusedEarlyReturnPostfix(object __instance, GameSimEventCardFused data)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || data == null || string.IsNullOrEmpty(data.SelectedInstanceId))
                return;

            InstanceId selectedId = InstanceId.TryParse(data.SelectedInstanceId);
            if (EqualityComparer<InstanceId>.Default.Equals(selectedId, default))
                return;

            InstanceId fusedId = !string.IsNullOrEmpty(data.FusedInstanceId)
                ? InstanceId.TryParse(data.FusedInstanceId)
                : default;

            var bmTyped = __instance as BoardManager;
            var selectedCtrl = ResolveCardControllerByInstanceIdForFusion(selectedId);
            var fusedCtrl = ResolveCardControllerByInstanceIdForFusion(fusedId);
            ClientVfxAudioHygiene.SanitizeFusionTransitionVisuals(bmTyped, selectedCtrl, fusedCtrl);

            // 使用局级 epoch 而非单次自增，避免连续两次商店融合互相取消前一次的收尾清理
            int epoch = Volatile.Read(ref _fusedEarlyReturnSweepSeq);

            // 正常异步融合路径会在首个 await 前同步执行 cardsForFuse.Add(selectedCard)；待原生融合动画结束后再补一次收尾熄灭与 RefreshFusion
            if (IsCardInBoardCardsForFuse(__instance, selectedId))
            {
                if (bmTyped != null)
                {
                    _ = ObserveNormalFusionCompletionAndRefreshAsync(epoch, bmTyped, selectedId, fusedId);
                }
                return;
            }

            if (bmTyped != null)
            {
                InvokeBoardRefreshFusionSafe(bmTyped);
            }

            var capturedBm = __instance;
            MainThreadDispatcher.Enqueue(() => CleanupStrandedFusedCardPendingRemovalOnMain(epoch, capturedBm, selectedId, fusedId, "NextFrame"));
            foreach (int delayMs in new[] { 120, 450 })
            {
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _fusedEarlyReturnSweepSeq) != epoch) return;
                    MainThreadDispatcher.Enqueue(() => CleanupStrandedFusedCardPendingRemovalOnMain(epoch, capturedBm, selectedId, fusedId, $"{delayMs}ms"));
                }, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerOnCardFusedEarlyReturnPostfix: " + ex.Message);
        }
    }

    private static CardController ResolveCardControllerByInstanceIdForFusion(InstanceId targetId)
    {
        if (EqualityComparer<InstanceId>.Default.Equals(targetId, default))
            return null;
        try
        {
            var lookup = TheBazaar.Data.CardAndSkillLookup;
            if (lookup == null) return null;

            var entities = TheBazaar.Data.Entities;
            if (entities != null && entities.TryGetValue(targetId, out var card) && card != null)
            {
                var cc = lookup.GetCardController(card);
                if (IsUnityObjectAlive(cc)) return cc;
            }

            var dict = lookup.CardControllerDictionary;
            if (dict != null && dict.Count > 0)
            {
                foreach (var kv in dict)
                {
                    if (kv.Key != null
                        && EqualityComparer<InstanceId>.Default.Equals(kv.Key.InstanceId, targetId)
                        && IsUnityObjectAlive(kv.Value))
                    {
                        return kv.Value;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static void InvokeBoardRefreshFusionSafe(BoardManager bm)
    {
        if (!IsUnityObjectAlive(bm)) return;
        try
        {
            if (IsBoardRemovingCardsSafe(bm) || IsAnyCardDraggingSafe())
                return;
            _uafBmRefreshFusionMethod ??= typeof(BoardManager).GetMethod(
                "RefreshFusion",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null);
            _uafBmRefreshFusionMethod?.Invoke(bm, null);
        }
        catch { }
    }

    private static async Task ObserveNormalFusionCompletionAndRefreshAsync(
        int expectedEpoch,
        BoardManager bm,
        InstanceId selectedId,
        InstanceId fusedId)
    {
        try
        {
            const int maxPolls = 45; // 45 * 80ms = 3.6s，覆盖完整融合+缩格动画
            for (int i = 0; i < maxPolls; i++)
            {
                await Task.Delay(80).ConfigureAwait(false);
                if (Volatile.Read(ref _fusedEarlyReturnSweepSeq) != expectedEpoch)
                    return;

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                MainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        if (Volatile.Read(ref _fusedEarlyReturnSweepSeq) != expectedEpoch || !IsUnityObjectAlive(bm))
                        {
                            tcs.TrySetResult(true);
                            return;
                        }
                        bool stillAnimating = bm.IsPlayingUpgradeOrFuseAnimation || IsCardInBoardCardsForFuse(bm, selectedId);
                        if (!stillAnimating)
                        {
                            var postFusedCtrl = ResolveCardControllerByInstanceIdForFusion(fusedId);
                            ClientVfxAudioHygiene.SanitizeFusionTransitionVisuals(bm, null, postFusedCtrl);
                            InvokeBoardRefreshFusionSafe(bm);
                            tcs.TrySetResult(true);
                            return;
                        }
                        tcs.TrySetResult(false);
                    }
                    catch
                    {
                        tcs.TrySetResult(true);
                    }
                });

                if (await tcs.Task.ConfigureAwait(false))
                    return;
            }
        }
        catch { }
    }

    private static bool IsCardInBoardCardsForFuse(object bm, InstanceId targetId)
    {
        if (bm == null || EqualityComparer<InstanceId>.Default.Equals(targetId, default)) return false;
        _bmCardsForFuseField ??= bm.GetType().GetField("cardsForFuse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_bmCardsForFuseField?.GetValue(bm) is not IEnumerable list) return false;

        foreach (var entry in list)
        {
            if (entry is ICard ic && EqualityComparer<InstanceId>.Default.Equals(ic.GetInstanceId(), targetId))
            {
                return true;
            }
        }
        return false;
    }

    private static void CleanupStrandedFusedCardPendingRemovalOnMain(int expectedSeq, object bm, InstanceId selectedId, InstanceId fusedId, string reason)
    {
        try
        {
            if (Volatile.Read(ref _fusedEarlyReturnSweepSeq) != expectedSeq) return;
            if (!IsUnityObjectAlive(bm)) return;
            if (IsSimHandlersProcessing()) return;
            if (IsCardInBoardCardsForFuse(bm, selectedId)) return;

            var entities = GameInspector.GetDataEntities();
            // 若源卡仍在 Data.Entities 中（尚未进入 ProcessCardDisposedEvents），等待下一次延迟复核
            if (entities != null && entities.Contains(selectedId)) return;

            var cardRemoval = GameInspector.GetDataCardRemoval();
            if (cardRemoval == null) return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var crType = cardRemoval.GetType();
            _cardRemovalHasPendingMethod ??= crType.GetMethod("HasCardsPendingRemoval", anyInst, null, Type.EmptyTypes, null);
            _cardRemovalGetPendingMethod ??= crType.GetMethod("GetCardsPendingRemoval", anyInst, null, Type.EmptyTypes, null);
            _cardRemovalAddCardPendingMethod ??= crType.GetMethod("AddCardPendingRemoval", anyInst);

            bool selectedInPending = false;
            if (_cardRemovalGetPendingMethod?.Invoke(cardRemoval, null) is IEnumerable pendingList)
            {
                foreach (var pendingCard in pendingList)
                {
                    if (pendingCard is ICard pic && EqualityComparer<InstanceId>.Default.Equals(pic.GetInstanceId(), selectedId))
                    {
                        selectedInPending = true;
                        break;
                    }
                }
            }

            // 若源卡已被移出 Data.Entities、不在 cardsForFuse、也未在待删队列，但 3D 控制器仍残留于查找表，则补入待删队列一并清理
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (!selectedInPending && lookup != null && GameInspector.GetMember(lookup, "CardControllerDictionary") is IDictionary ctrlDict)
            {
                object lingeringCard = null;
                foreach (DictionaryEntry kv in ctrlDict)
                {
                    if (kv.Key is ICard kc
                        && EqualityComparer<InstanceId>.Default.Equals(kc.GetInstanceId(), selectedId)
                        && IsUnityObjectAlive(kv.Value))
                    {
                        lingeringCard = kv.Key;
                        break;
                    }
                }

                if (lingeringCard != null && _cardRemovalAddCardPendingMethod != null)
                {
                    var addPs = _cardRemovalAddCardPendingMethod.GetParameters();
                    if (addPs.Length == 1 && addPs[0].ParameterType.IsInstanceOfType(lingeringCard))
                    {
                        _cardRemovalAddCardPendingMethod.Invoke(cardRemoval, new[] { lingeringCard });
                        selectedInPending = true;
                    }
                }
            }

            if (!selectedInPending)
                return;

            // PC-P1-2：防与正在进行的清牌或玩家拖拽并发冲突（命中时等待下一次延迟复核）
            if (IsBoardRemovingCardsSafe(bm) || IsAnyCardDraggingSafe())
                return;

            var ti = GameInspector.GetDataTransitionIn();
            if (IsUnityObjectAlive(ti))
            {
                _tiTryProcessPendingRemovalMethod ??= ti.GetType().GetMethod(
                    "TryProcessCardsPendingRemoval",
                    anyInst,
                    null,
                    new[] { typeof(bool), typeof(bool) },
                    null);
                if (_tiTryProcessPendingRemovalMethod?.Invoke(ti, new object[] { false, false }) is Task task)
                {
                    _ = ObserveDeferredPendingRemovalTask(task);
                }
                int cnt = Interlocked.Increment(ref _fusedEarlyReturnCleanedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[UserFix] OnCardFusedHandler 早退残留清理：已触发 TryProcessCardsPendingRemoval (selectedId={selectedId}, reason={reason}, count={cnt})");
            }

            // PC-P1-2：仅在确认命中早退残留且棋盘空闲（非动画/非更新/非删卡/非拖拽）时，反射 2 参 ItemController.UpdateCard(Card, bool) 并以 (null, false) 补刷 3D 视图
            bool animBusy = _bmIsPlayingUpgradeOrFuseAnimProp != null
                && _bmIsPlayingUpgradeOrFuseAnimProp.DeclaringType.IsInstanceOfType(bm)
                && _bmIsPlayingUpgradeOrFuseAnimProp.GetValue(bm) is bool playing && playing;
            if (!animBusy
                && !IsBoardUpdatingSafe(bm)
                && !IsBoardRemovingCardsSafe(bm)
                && !IsAnyCardDraggingSafe()
                && !EqualityComparer<InstanceId>.Default.Equals(fusedId, default)
                && entities != null && entities.Contains(fusedId)
                && lookup != null)
            {
                var fusedCard = entities[fusedId];
                _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", anyInst);
                if (fusedCard != null && _getCardControllerMethod != null)
                {
                    var fusedCtrl = _getCardControllerMethod.Invoke(lookup, new[] { fusedCard });
                    if (IsUnityObjectAlive(fusedCtrl))
                    {
                        if (_itemCtrlUpdateCardMethod == null || !_itemCtrlUpdateCardMethod.DeclaringType.IsInstanceOfType(fusedCtrl))
                        {
                            _itemCtrlUpdateCardMethod = ResolveItemUpdateCardMethod(fusedCtrl.GetType());
                        }
                        if (_itemCtrlUpdateCardMethod != null && _itemCtrlUpdateCardMethod.DeclaringType.IsInstanceOfType(fusedCtrl))
                        {
                            var updResult = _itemCtrlUpdateCardMethod.Invoke(fusedCtrl, new object[] { null, false });
                            if (updResult is Task updTask)
                            {
                                _ = ObserveDeferredPendingRemovalTask(updTask);
                            }
                        }
                    }
                }
            }

            // BUG-YEWW：早退清理收尾同步复核目标卡残留融合箭标与联动绿框并刷新盘面融合状态
            if (bm is BoardManager bmTypedPost)
            {
                var postFusedCtrl = ResolveCardControllerByInstanceIdForFusion(fusedId);
                ClientVfxAudioHygiene.SanitizeFusionTransitionVisuals(bmTypedPost, null, postFusedCtrl);
                InvokeBoardRefreshFusionSafe(bmTypedPost);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CleanupStrandedFusedCardPendingRemovalOnMain: " + ex.Message);
        }
    }

    private static MethodInfo ResolveItemUpdateCardMethod(Type ctrlType)
    {
        if (ctrlType == null) return null;
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        foreach (var m in ctrlType.GetMethods(anyInst))
        {
            if (m.Name != "UpdateCard") continue;
            var ps = m.GetParameters();
            if (ps.Length == 2
                && !ps[0].ParameterType.IsValueType
                && ps[1].ParameterType == typeof(bool))
            {
                return m;
            }
        }
        return null;
    }

    private static async Task ObserveDeferredPendingRemovalTask(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ObserveDeferredPendingRemovalTask: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  6. 方案 B（PC-P0-1 / PC-P0-3 / PC-P1-1）：竞态守卫、ProcessCardMovedEvents 同步与 MoveCardCommand 前置去重
    // ════════════════════════════════════════════════════════════════════════

    private static bool IsAnyCardDraggingSafe()
    {
        try
        {
            if (_ufCardCtrlIsAnyDraggingProp == null)
            {
                var cardCtrlType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
                _ufCardCtrlIsAnyDraggingProp = cardCtrlType?.GetProperty("IsAnyCardDragging", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            return _ufCardCtrlIsAnyDraggingProp?.GetValue(null) is bool dragging && dragging;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoardStorageMovingSafe(object bm)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            _bmStorageMovingProp ??= bm.GetType().GetProperty("StorageMoving", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return _bmStorageMovingProp != null
                && _bmStorageMovingProp.DeclaringType.IsInstanceOfType(bm)
                && _bmStorageMovingProp.GetValue(bm) is bool moving && moving;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAppStateWaitingForServerResponseSafe()
    {
        try
        {
            if (_appStateIsWaitingForServerProp == null)
            {
                var appStateType = GameInspector.FindTypeSafe("TheBazaar.AppState", "AppState");
                _appStateIsWaitingForServerProp = appStateType?.GetProperty("IsWaitingForServerResponse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            return _appStateIsWaitingForServerProp?.GetValue(null) is bool waiting && waiting;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasCardsPendingRemovalSafe()
    {
        try
        {
            var cardRemoval = GameInspector.GetDataCardRemoval();
            if (cardRemoval == null) return false;
            _cardRemovalHasPendingMethod ??= cardRemoval.GetType().GetMethod(
                "HasCardsPendingRemoval",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null);
            return _cardRemovalHasPendingMethod?.Invoke(cardRemoval, null) is bool pending && pending;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoardUpdatingPresentationSafe(object bm)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            if (_bmIsUpdatingPresentationProp == null && _bmIsUpdatingPresentationField == null)
            {
                var t = bm.GetType();
                _bmIsUpdatingPresentationProp = t.GetProperty("isUpdatingPresentation", anyInst);
                _bmIsUpdatingPresentationField = t.GetField("isUpdatingPresentation", anyInst);
            }
            if (_bmIsUpdatingPresentationProp != null && _bmIsUpdatingPresentationProp.DeclaringType.IsInstanceOfType(bm))
            {
                return _bmIsUpdatingPresentationProp.GetValue(bm) is bool pVal && pVal;
            }
            if (_bmIsUpdatingPresentationField != null && _bmIsUpdatingPresentationField.DeclaringType.IsInstanceOfType(bm))
            {
                return _bmIsUpdatingPresentationField.GetValue(bm) is bool fVal && fVal;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoardRemovingCardsSafe(object bm)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            _bmIsRemovingCardsField ??= bm.GetType().GetField("_isRemovingCards", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return _bmIsRemovingCardsField != null
                && _bmIsRemovingCardsField.DeclaringType.IsInstanceOfType(bm)
                && _bmIsRemovingCardsField.GetValue(bm) is bool removing && removing;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoardUpdatingSafe(object bm)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            _bmIsUpdatingBoardProp ??= bm.GetType().GetProperty("IsUpdatingBoard", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return _bmIsUpdatingBoardProp != null
                && _bmIsUpdatingBoardProp.DeclaringType.IsInstanceOfType(bm)
                && _bmIsUpdatingBoardProp.GetValue(bm) is bool updating && updating;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoardPlayingOrProcessingUpgradeOrFuseSafe(object bm)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _bmIsPlayingUpgradeOrFuseAnimProp ??= bm.GetType().GetProperty("IsPlayingUpgradeOrFuseAnimation", anyInst);
            _bmIsProcessingUpgradeProp ??= bm.GetType().GetProperty("IsProcessingUpgradeOrFuseOrEnchant", anyInst);

            if (_bmIsPlayingUpgradeOrFuseAnimProp != null
                && _bmIsPlayingUpgradeOrFuseAnimProp.DeclaringType.IsInstanceOfType(bm)
                && _bmIsPlayingUpgradeOrFuseAnimProp.GetValue(bm) is bool playing && playing)
            {
                return true;
            }
            if (_bmIsProcessingUpgradeProp != null
                && _bmIsProcessingUpgradeProp.DeclaringType.IsInstanceOfType(bm)
                && _bmIsProcessingUpgradeProp.GetValue(bm) is bool proc && proc)
            {
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// PC-P0-3：容器对账统一防竞态守卫（完整覆盖 8 项标志）。
    /// allowInServerSimHandler == true 仅用于 GameSimHandler.ProcessCardMovedEvents 权威响应同步路径，
    /// 放行在 Cmd.ExecuteAndProcess 内必然为 true 的 IsWaitingForServerResponse / SimHandlersProcessing 与同包待删队列，
    /// 同时仍严格阻断拖拽、切仓、呈现更新、删卡与升级/融合动画期竞态。
    /// </summary>
    private static bool IsSafeForContainerReconcile(object bm, bool allowInServerSimHandler)
    {
        if (IsAnyCardDraggingSafe()) return false;
        if (IsBoardStorageMovingSafe(bm)) return false;
        if (IsBoardUpdatingPresentationSafe(bm)) return false;
        if (IsBoardRemovingCardsSafe(bm)) return false;
        if (IsBoardPlayingOrProcessingUpgradeOrFuseSafe(bm)) return false;

        if (!allowInServerSimHandler)
        {
            if (IsAppStateWaitingForServerResponseSafe()) return false;
            if (HasCardsPendingRemovalSafe()) return false;
            if (IsSimHandlersProcessing()) return false;
        }

        return true;
    }

    /// <summary>
    /// PC-P0-1：原生 GameSimHandler.ProcessCardMovedEvents 只改写 Card.Section / LeftSocketId 而不搬运 Hand/Stash.Container.Sockets[]；
    /// 此处 Postfix 在非拖拽、非切仓动画态下同步全量在场玩家物品容器，杜绝后续拖拽报 Failed to move card / 弹回 / 卖不掉。
    /// </summary>
    private static void ProcessCardMovedEventsSyncContainersPostfix()
    {
        try
        {
            if (IsAnyCardDraggingSafe()) return;
            var bm = GameInspector.GetBoardManagerCached();
            if (IsBoardStorageMovingSafe(bm)) return;

            var run = GameInspector.GetDataRun();
            var playerObj = run != null ? GameInspector.GetMember(run, "Player") : null;
            if (playerObj is not IPlayer iPlayer) return;

            var entities = GameInspector.GetDataEntities();
            if (entities == null) return;

            var playerItems = new List<object>();
            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic || ic.Type != ECardType.Item) continue;
                if (!ReferenceEquals(ic.Owner, playerObj)) continue;
                if (!ic.LeftSocketId.HasValue || !ic.Section.HasValue) continue;
                if (ic.Section.Value is not (EInventorySection.Hand or EInventorySection.Stash)) continue;
                playerItems.Add(cardObj);
            }

            if (playerItems.Count > 0)
            {
                EnsurePlayerItemsInContainersSafe(iPlayer, playerItems, entities, allowInServerSimHandler: true);
                Interlocked.Increment(ref _processCardMovedSyncedCount);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessCardMovedEventsSyncContainersPostfix: " + ex.Message);
        }
    }

    /// <summary>
    /// PC-P1-1：在 AppState.MoveCardCommand 入口前置执行跨区 + 同区容器去重，
    /// 早于 AppState.cs:777 回滚快照与 CardOperationUtility.MoveItem:76 满格拦截，同时保留 SocketOperations 底层兜底。
    /// </summary>
    private static void AppStateMoveCardCommandPrefix(object card, EInventorySection section)
    {
        try
        {
            if (card is not ICard ic || card is not ISocketable socketable) return;
            if (section is not (EInventorySection.Hand or EInventorySection.Stash)) return;

            var run = GameInspector.GetDataRun();
            var playerObj = run != null ? GameInspector.GetMember(run, "Player") : null;
            if (playerObj is not IPlayer player || !ReferenceEquals(ic.Owner, playerObj)) return;

            var handCont = player.Hand?.Container;
            var stashCont = player.Stash?.Container;
            SocketedContainer targetCont = section == EInventorySection.Hand ? handCont : stashCont;
            SocketedContainer oppositeOfTarget = section == EInventorySection.Hand ? stashCont : handCont;

            InstanceId itemId = ic.GetInstanceId();
            int width = Math.Clamp((int)ic.Size, 1, 3);
            bool cleaned = false;

            if (ic.Section.HasValue && ic.Section.Value != section)
            {
                // 跨区移动（Hand <-> Stash）：先清除目标容器中的残留双占，再对源容器做同区多余副本去重
                if (targetCont?.Sockets != null && ClearSocketableMatchesFromSockets(targetCont.Sockets, socketable, itemId))
                {
                    cleaned = true;
                }
                SocketedContainer fromCont = ic.Section.Value == EInventorySection.Hand
                    ? handCont
                    : ic.Section.Value == EInventorySection.Stash ? stashCont : null;
                if (fromCont?.Sockets != null && DeduplicateCardInsideSingleContainer(fromCont, socketable, itemId, ic.LeftSocketId, width))
                {
                    cleaned = true;
                }
            }
            else
            {
                // 同区移动（Hand -> Hand 或 Stash -> Stash）：先清除对侧容器双占，再清理当前容器内多余/散落克隆槽位
                if (oppositeOfTarget?.Sockets != null && ClearSocketableMatchesFromSockets(oppositeOfTarget.Sockets, socketable, itemId))
                {
                    cleaned = true;
                }
                if (targetCont?.Sockets != null && DeduplicateCardInsideSingleContainer(targetCont, socketable, itemId, ic.LeftSocketId, width))
                {
                    cleaned = true;
                }
            }

            if (cleaned)
            {
                int cnt = Interlocked.Increment(ref _moveCardCommandDedupedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[UserFix] AppState.MoveCardCommand 前置容器去重：已摘除跨区/同区重复槽位 (id={itemId}, from={ic.Section}, to={section}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.AppStateMoveCardCommandPrefix: " + ex.Message);
        }
    }

    /// <summary>
    /// 对单个容器内同一卡牌的多余克隆槽位去重：优先保留 ic.LeftSocketId 对应的合法区间（若存在匹配），
    /// 否则保留首个连续匹配段（最多 width 格），并将保留槽位统一归正为当前 socketable 实例引用，清除其余所有重复槽位。
    /// </summary>
    private static bool DeduplicateCardInsideSingleContainer(
        SocketedContainer container,
        ISocketable socketable,
        InstanceId itemId,
        EContainerSocketId? preferredLeft,
        int width)
    {
        var sockets = container?.Sockets;
        if (sockets == null || socketable == null) return false;

        bool hasValidId = !EqualityComparer<InstanceId>.Default.Equals(itemId, default);
        int len = sockets.Length;
        int matchCount = 0;
        int firstMatchIdx = -1;

        for (int i = 0; i < len; i++)
        {
            var slot = sockets[i];
            if (slot == null) continue;
            if (ReferenceEquals(slot, socketable)
                || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId)))
            {
                if (firstMatchIdx < 0) firstMatchIdx = i;
                matchCount++;
            }
        }

        if (matchCount == 0) return false;

        int keepStart = -1;
        if (preferredLeft.HasValue)
        {
            int pref = (int)preferredLeft.Value;
            if (pref >= 0 && pref + width <= len)
            {
                bool prefHasMatch = false;
                for (int s = pref; s < pref + width; s++)
                {
                    var slot = sockets[s];
                    if (slot != null && (ReferenceEquals(slot, socketable)
                        || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId))))
                    {
                        prefHasMatch = true;
                        break;
                    }
                }
                if (prefHasMatch) keepStart = pref;
            }
        }

        if (keepStart < 0)
        {
            keepStart = firstMatchIdx;
        }
        int keepEnd = Math.Min(keepStart + width, len);

        bool modified = false;
        for (int i = 0; i < len; i++)
        {
            var slot = sockets[i];
            if (slot == null) continue;
            bool isMatch = ReferenceEquals(slot, socketable)
                || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId));
            if (!isMatch) continue;

            if (i >= keepStart && i < keepEnd)
            {
                if (!ReferenceEquals(slot, socketable))
                {
                    sockets[i] = socketable;
                    modified = true;
                }
            }
            else
            {
                sockets[i] = null;
                modified = true;
            }
        }

        return modified;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Wave173 源头根治：
    //    1. Bug-01：八臂达维弯刀 2D 预览 Tiny 缩格与 _ISTINY_ON（不污染共享 TCardBase、0 重复挂点）；
    //    2. Bug-08 B：CardPreviewBase.UpdateInstanceFromTierData NRE（含 SetupForStore 补建 _clientCard）；
    //    3. BUG-783J：SocketedContainer.Remove 按引用全数组安全清除，彻底消灭 IndexOutOfRangeException；
    //    4. BUG-D5MK：CardOperationUtility.CreateController 空参数护盾。
    // ════════════════════════════════════════════════════════════════════════

    private sealed class TinyPreviewRecord
    {
        public bool IsTiny;
        public ECardSize EffectiveSize;

        public TinyPreviewRecord(bool isTiny, ECardSize effectiveSize)
        {
            IsTiny = isTiny;
            EffectiveSize = effectiveSize;
        }
    }

    private struct TinyUiCardScope
    {
        public TCardBase CardBase;
        public bool IsTiny;
        public ECardSize EffectiveSize;
        public bool Active;
    }

    private static readonly ConditionalWeakTable<Component, TinyPreviewRecord> _w173TinyPreviewRecords = new();
    private static TinyUiCardScope _w173ActiveTinyUiScope;

    private static FieldInfo _w173AlSmallUiRefField;
    private static FieldInfo _w173AlMediumUiRefField;
    private static MethodInfo _w173AlInstantiateByRefMethod;
    private static FieldInfo _w173PreviewCardDataField;
    private static FieldInfo _w173PreviewClientCardField;
    private static FieldInfo _w173PreviewMaterialField;
    private static MethodInfo _w173PreviewUpdateOffsetMethod;
    private static FieldInfo _w173PreviewItemCardRectField;
    private static FieldInfo _w173PreviewItemAspectFitterField;
    private static FieldInfo _w173MonsterTooltipActiveCardsField;

    private static int _w173TinyPreviewAppliedCount;
    private static int _w173TierDataNreGuardedCount;
    private static int _w173SocketRemoveSafeCount;
    private static int _w173CreateControllerNullGuardedCount;

    private static void InstallWave173PreviewAndContainerFixes(SafeHarmonyPatcher patcher)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        try
        {
            var alType = typeof(AssetLoader);
            _w173AlSmallUiRefField = alType.GetField("SmallCardUIAssetRef", anyInst);
            _w173AlMediumUiRefField = alType.GetField("MediumCardUIAssetRef", anyInst);
            foreach (var m in alType.GetMethods(anyInst))
            {
                if (m.Name != "InstantiateAssetAsyncByReference") continue;
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[0].ParameterType == typeof(UnityEngine.AddressableAssets.AssetReference))
                {
                    _w173AlInstantiateByRefMethod = m;
                    break;
                }
            }

            var previewBaseType = typeof(TheBazaar.UI.CardPreviewBase);
            _w173PreviewCardDataField = previewBaseType.GetField("_cardData", anyInst);
            _w173PreviewClientCardField = previewBaseType.GetField("_clientCard", anyInst);
            _w173PreviewMaterialField = previewBaseType.GetField("_cardMaterial", anyInst);
            _w173PreviewUpdateOffsetMethod = previewBaseType.GetMethod("UpdateOffset", anyInst, null, Type.EmptyTypes, null);

            var previewItemType = typeof(TheBazaar.UI.CardPreviewItem);
            _w173PreviewItemCardRectField = previewItemType.GetField("_cardRect", anyInst);
            _w173PreviewItemAspectFitterField = previewItemType.GetField("_aspectRatioFitter", anyInst);

            var monsterTooltipType = typeof(TheBazaar.UI.Tooltips.MonsterBoardTooltip);
            _w173MonsterTooltipActiveCardsField = monsterTooltipType.GetField("_activeCards", anyInst);

            // 1a. Bug-01：AssetLoader.InstantiateUICardAsync(TCardInstance, Transform, CancellationToken)
            var instUiByInstance = alType.GetMethod(
                "InstantiateUICardAsync",
                anyInst,
                null,
                new[] { typeof(TCardInstance), typeof(Transform), typeof(CancellationToken) },
                null);
            if (instUiByInstance != null)
            {
                patcher.TryPatchMethod(
                    instUiByInstance,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173AssetLoaderInstantiateUICardInstancePrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173AssetLoaderInstantiateUICardInstancePostfix)),
                    optional: true,
                    label: "Wave173.Bug01.AssetLoader.InstantiateUICardAsync(TCardInstance)");
            }

            // 1b. Bug-01：AssetLoader.GenerateUICard（兼容正式服 3 参与 S21 PTR 4 参重载）
            var genUiCard = alType.GetMethod(
                "GenerateUICard",
                anyInst,
                null,
                new[] { typeof(Transform), typeof(CancellationToken), typeof(TCardBase) },
                null)
                ?? alType.GetMethod(
                    "GenerateUICard",
                    anyInst,
                    null,
                    new[] { typeof(Transform), typeof(CancellationToken), typeof(TCardBase), typeof(TCardInstance) },
                    null);
            if (genUiCard != null)
            {
                patcher.TryPatchMethod(
                    genUiCard,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173AssetLoaderGenerateUICardPrefix)),
                    optional: true,
                    label: "Wave173.Bug01.AssetLoader.GenerateUICard");
            }

            // 1c. Bug-01：CardPreviewBase.get_Size 返回缩格后真实尺寸
            var previewGetSize = previewBaseType.GetProperty("Size", anyInst)?.GetGetMethod(nonPublic: true);
            if (previewGetSize != null)
            {
                patcher.TryPatchMethod(
                    previewGetSize,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173CardPreviewBaseGetSizePostfix)),
                    optional: true,
                    label: "Wave173.Bug01.CardPreviewBase.get_Size");
            }

            // 1d. Bug-01：CardPreviewItem.LoadArt 完成后启用 _ISTINY_ON（覆写原版 UpdateCardImageMaterial:102 硬编码 DisableKeyword）
            var previewItemLoadArt = previewItemType.GetMethod(
                "LoadArt",
                anyInst | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(bool), typeof(CancellationToken) },
                null);
            if (previewItemLoadArt != null)
            {
                patcher.TryPatchMethod(
                    previewItemLoadArt,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173CardPreviewItemLoadArtPostfix)),
                    optional: true,
                    label: "Wave173.Bug01.CardPreviewItem.LoadArt");
            }

            // 1e. Bug-01：MonsterBoardTooltip.Show(float) 完成后对 Tiny 预览卡锁定缩格宽高比与位置（避免被其他 Resize Prefix 还原为 Medium）
            var monsterTooltipShow = monsterTooltipType.GetMethod("Show", anyInst, null, new[] { typeof(float) }, null);
            if (monsterTooltipShow != null)
            {
                patcher.TryPatchMethod(
                    monsterTooltipShow,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173MonsterBoardTooltipShowPostfix)),
                    optional: true,
                    label: "Wave173.Bug01.MonsterBoardTooltip.Show");
            }

            // 2. Bug-08 B：CardPreviewBase.UpdateInstanceFromTierData(ETier) 空引用护盾（根治 SetupForStore 漏建 _clientCard 与残缺 Tiers NRE）
            var updateTierData = previewBaseType.GetMethod("UpdateInstanceFromTierData", anyInst, null, new[] { typeof(ETier) }, null);
            if (updateTierData != null)
            {
                patcher.TryPatchMethod(
                    updateTierData,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173CardPreviewUpdateInstanceFromTierDataPrefix)),
                    optional: true,
                    label: "Wave173.Bug08.CardPreviewBase.UpdateInstanceFromTierData");
            }

            // 3. BUG-783J：SocketedContainer.Remove(ISocketable) 按引用安全清槽（根治 Socket_9 越界与尺寸变化误清邻居槽位）
            var scRemove = typeof(SocketedContainer).GetMethod("Remove", anyInst, null, new[] { typeof(ISocketable) }, null);
            if (scRemove != null)
            {
                patcher.TryPatchMethod(
                    scRemove,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173SocketedContainerRemoveSafePrefix)),
                    optional: true,
                    label: "Wave173.Bug783J.SocketedContainer.Remove");
            }

            // 4. BUG-D5MK：CardOperationUtility.CreateController 空参数护盾
            var cardOpUtilType = typeof(TheBazaar.CardOperationUtility);
            MethodInfo createCtrlMethod = null;
            foreach (var m in cardOpUtilType.GetMethods(anyStatic))
            {
                if (m.Name == "CreateController" && m.GetParameters().Length == 4)
                {
                    createCtrlMethod = m;
                    break;
                }
            }
            if (createCtrlMethod != null)
            {
                patcher.TryPatchMethod(
                    createCtrlMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(Wave173CardOperationCreateControllerNullGuardPrefix)),
                    optional: true,
                    label: "Wave173.BugD5MK.CardOperationUtility.CreateController");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.InstallWave173PreviewAndContainerFixes: " + ex.Message);
        }
    }

    /// <summary>
    /// Layer 1 统一缩格规则：仅当 Item 原模板尺寸为 Medium/Large 且实例带 <c>Attributes[Tiny] &gt; 0</c> 时降 1 阶（Large-&gt;Medium, Medium-&gt;Small）；
    /// 原版 Small 严禁写入/触发 Tiny 缩格。
    /// </summary>
    private static bool TryResolveTinyPreviewFromInstance(TCardInstance cardInstance, out TCardBase cardBase, out ECardSize effectiveSize)
    {
        cardBase = null;
        effectiveSize = ECardSize.Medium;
        if (cardInstance == null) return false;

        try
        {
            var staticData = TheBazaar.Data.GetStatic();
            if (staticData == null) return false;
            cardBase = staticData.GetCardById(cardInstance.TemplateId) as TCardBase;
            if (cardBase == null || cardBase.Type != ECardType.Item || cardBase.Size == ECardSize.Small)
            {
                return false;
            }
            var attrs = cardInstance.Attributes;
            if (attrs == null || !attrs.TryGetValue(ECardAttributeType.Tiny, out int tinyVal) || tinyVal <= 0)
            {
                return false;
            }

            effectiveSize = cardBase.Size == ECardSize.Large ? ECardSize.Medium : ECardSize.Small;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void Wave173AssetLoaderInstantiateUICardInstancePrefix(
        TCardInstance __0,
        out TinyUiCardScope __state)
    {
        __state = _w173ActiveTinyUiScope;
        if (TryResolveTinyPreviewFromInstance(__0, out var cardBase, out var effectiveSize))
        {
            _w173ActiveTinyUiScope = new TinyUiCardScope
            {
                CardBase = cardBase,
                IsTiny = true,
                EffectiveSize = effectiveSize,
                Active = true,
            };
        }
        else
        {
            _w173ActiveTinyUiScope = default;
        }
    }

    private static void Wave173AssetLoaderInstantiateUICardInstancePostfix(
        TCardInstance __0,
        TinyUiCardScope __state,
        ref Task<GameObject> __result)
    {
        bool isTiny = TryResolveTinyPreviewFromInstance(__0, out _, out var effectiveSize);
        _w173ActiveTinyUiScope = __state;
        if (__result != null)
        {
            __result = ContinueApplyTinyPreviewAfterInstantiateAsync(__result, isTiny, effectiveSize);
        }
    }

    private static bool Wave173AssetLoaderGenerateUICardPrefix(
        AssetLoader __instance,
        Transform __0,
        CancellationToken __1,
        TCardBase __2,
        ref Task<TheBazaar.UI.CardPreviewBase> __result)
    {
        if (!_w173ActiveTinyUiScope.Active || !_w173ActiveTinyUiScope.IsTiny || __instance == null || __2 == null)
        {
            return true;
        }
        if (!ReferenceEquals(_w173ActiveTinyUiScope.CardBase, __2))
        {
            return true;
        }

        ECardSize targetSize = _w173ActiveTinyUiScope.EffectiveSize;
        _w173ActiveTinyUiScope = default;

        try
        {
            var assetRef = targetSize switch
            {
                ECardSize.Small => _w173AlSmallUiRefField?.GetValue(__instance) as UnityEngine.AddressableAssets.AssetReference,
                ECardSize.Medium => _w173AlMediumUiRefField?.GetValue(__instance) as UnityEngine.AddressableAssets.AssetReference,
                _ => null,
            };
            if (assetRef == null || _w173AlInstantiateByRefMethod == null)
            {
                return true;
            }

            __result = GenerateTinyUICardAsync(__instance, __0, __1, assetRef, targetSize);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static async Task<TheBazaar.UI.CardPreviewBase> GenerateTinyUICardAsync(
        AssetLoader assetLoader,
        Transform parentTransform,
        CancellationToken token,
        UnityEngine.AddressableAssets.AssetReference assetRef,
        ECardSize targetSize)
    {
        if (_w173AlInstantiateByRefMethod?.Invoke(assetLoader, new object[] { assetRef, null }) is not Task<GameObject> instTask)
        {
            return null;
        }
        GameObject go = await instTask;
        token.ThrowIfCancellationRequested();
        if (go == null) return null;

        if (!go.TryGetComponent<TheBazaar.UI.CardPreviewBase>(out var component) || component == null)
        {
            UnityEngine.Object.Destroy(go);
            return null;
        }

        if (parentTransform != null)
        {
            go.transform.SetParent(parentTransform, worldPositionStays: false);
        }

        _w173TinyPreviewRecords.AddOrUpdate(component, new TinyPreviewRecord(true, targetSize));
        ApplyTinyPreviewGeometryAndOffset(component, targetSize);
        component.Resize();
        ApplyTinyPreviewGeometryAndOffset(component, targetSize);
        return component;
    }

    private static async Task<GameObject> ContinueApplyTinyPreviewAfterInstantiateAsync(
        Task<GameObject> innerTask,
        bool isTiny,
        ECardSize effectiveSize)
    {
        GameObject go = await innerTask;
        if (go == null) return null;

        try
        {
            if (go.TryGetComponent<TheBazaar.UI.CardPreviewBase>(out var preview) && preview != null)
            {
                if (isTiny)
                {
                    _w173TinyPreviewRecords.AddOrUpdate(preview, new TinyPreviewRecord(true, effectiveSize));
                    ApplyTinyStateToPreview(preview, isTiny: true, effectiveSize);
                    Interlocked.Increment(ref _w173TinyPreviewAppliedCount);
                }
                else
                {
                    _w173TinyPreviewRecords.Remove(preview);
                    ApplyTinyMaterialKeywordSafe(preview, enableTiny: false);
                }
            }
        }
        catch { }

        return go;
    }

    private static void ApplyTinyStateToPreview(TheBazaar.UI.CardPreviewBase preview, bool isTiny, ECardSize effectiveSize)
    {
        if (preview == null) return;
        try
        {
            if (isTiny)
            {
                if (_w173PreviewClientCardField?.GetValue(preview) is BazaarGameClient.Domain.Models.Cards.Card clientCard && clientCard != null)
                {
                    clientCard.Size = effectiveSize;
                    if (clientCard.Attributes == null)
                    {
                        clientCard.Attributes = new Dictionary<ECardAttributeType, int>();
                    }
                    if (!clientCard.Attributes.TryGetValue(ECardAttributeType.Tiny, out int curTiny) || curTiny <= 0)
                    {
                        clientCard.Attributes[ECardAttributeType.Tiny] = 1;
                    }
                }
                ApplyTinyMaterialKeywordSafe(preview, enableTiny: true);
                ApplyTinyPreviewGeometryAndOffset(preview, effectiveSize);
            }
            else
            {
                ApplyTinyMaterialKeywordSafe(preview, enableTiny: false);
            }
        }
        catch { }
    }

    private static void ApplyTinyMaterialKeywordSafe(Component preview, bool enableTiny)
    {
        if (preview == null || _w173PreviewMaterialField == null) return;
        try
        {
            if (_w173PreviewMaterialField.GetValue(preview) is Material mat && mat != null)
            {
                if (enableTiny) mat.EnableKeyword("_ISTINY_ON");
                else mat.DisableKeyword("_ISTINY_ON");
            }
        }
        catch { }
    }

    private static void ApplyTinyPreviewGeometryAndOffset(Component preview, ECardSize effectiveSize)
    {
        if (preview == null) return;
        try
        {
            if (preview is TheBazaar.UI.CardPreviewItem)
            {
                var fitter = _w173PreviewItemAspectFitterField?.GetValue(preview) as UnityEngine.UI.AspectRatioFitter;
                if (fitter == null)
                {
                    preview.TryGetComponent(out fitter);
                }
                float targetRatio = effectiveSize switch
                {
                    ECardSize.Small => 0.5f,
                    ECardSize.Large => 1.5f,
                    _ => 1.0f,
                };
                if (fitter != null && Mathf.Abs(fitter.aspectRatio - targetRatio) > 0.005f)
                {
                    fitter.aspectRatio = targetRatio;
                }

                var cardRect = _w173PreviewItemCardRectField?.GetValue(preview) as RectTransform;
                if (cardRect == null)
                {
                    preview.TryGetComponent(out cardRect);
                }
                if (cardRect != null && fitter != null && preview.transform.parent is RectTransform parentRect)
                {
                    Vector2 anchoredPos = cardRect.anchoredPosition;
                    if (fitter.aspectMode == UnityEngine.UI.AspectRatioFitter.AspectMode.HeightControlsWidth)
                    {
                        float w = fitter.aspectRatio * parentRect.rect.height;
                        anchoredPos.x = w * 0.5f;
                        anchoredPos.y = 0f;
                        cardRect.anchoredPosition = anchoredPos;
                    }
                    else if (fitter.aspectMode == UnityEngine.UI.AspectRatioFitter.AspectMode.WidthControlsHeight && fitter.aspectRatio > 0.001f)
                    {
                        float h = parentRect.rect.width / fitter.aspectRatio;
                        anchoredPos.x = 0f;
                        anchoredPos.y = h * 0.5f;
                        cardRect.anchoredPosition = anchoredPos;
                    }
                }
            }

            _w173PreviewUpdateOffsetMethod?.Invoke(preview, null);
        }
        catch { }
    }

    private static void Wave173CardPreviewBaseGetSizePostfix(TheBazaar.UI.CardPreviewBase __instance, ref int __result)
    {
        if (__instance == null) return;
        if (_w173TinyPreviewRecords.TryGetValue(__instance, out var rec) && rec != null && rec.IsTiny)
        {
            __result = (int)rec.EffectiveSize;
        }
    }

    private static void Wave173CardPreviewItemLoadArtPostfix(TheBazaar.UI.CardPreviewItem __instance, ref Task __result)
    {
        if (__instance == null || __result == null) return;
        __result = ContinueApplyTinyMaterialAfterLoadArtAsync(__result, __instance);
    }

    private static async Task ContinueApplyTinyMaterialAfterLoadArtAsync(Task innerTask, TheBazaar.UI.CardPreviewItem previewItem)
    {
        await innerTask;
        if (previewItem == null) return;
        try
        {
            bool isTiny = false;
            ECardSize effectiveSize = ECardSize.Small;
            if (_w173TinyPreviewRecords.TryGetValue(previewItem, out var rec) && rec != null && rec.IsTiny)
            {
                isTiny = true;
                effectiveSize = rec.EffectiveSize;
            }
            else if (_w173PreviewCardDataField?.GetValue(previewItem) is TCardBase tpl
                && tpl != null
                && tpl.Type == ECardType.Item
                && tpl.Size != ECardSize.Small
                && _w173PreviewClientCardField?.GetValue(previewItem) is BazaarGameClient.Domain.Models.Cards.Card cc
                && cc?.Attributes != null
                && cc.Attributes.TryGetValue(ECardAttributeType.Tiny, out int tv)
                && tv > 0)
            {
                isTiny = true;
                effectiveSize = tpl.Size == ECardSize.Large ? ECardSize.Medium : ECardSize.Small;
                _w173TinyPreviewRecords.AddOrUpdate(previewItem, new TinyPreviewRecord(true, effectiveSize));
            }

            ApplyTinyStateToPreview(previewItem, isTiny, effectiveSize);
        }
        catch { }
    }

    private static void Wave173MonsterBoardTooltipShowPostfix(TheBazaar.UI.Tooltips.MonsterBoardTooltip __instance)
    {
        if (__instance == null || _w173MonsterTooltipActiveCardsField == null) return;
        try
        {
            if (_w173MonsterTooltipActiveCardsField.GetValue(__instance) is not IList activeCards || activeCards.Count == 0)
            {
                return;
            }
            for (int i = 0; i < activeCards.Count; i++)
            {
                if (activeCards[i] is TheBazaar.UI.CardPreviewItem card && card != null
                    && _w173TinyPreviewRecords.TryGetValue(card, out var rec)
                    && rec != null && rec.IsTiny)
                {
                    ApplyTinyStateToPreview(card, isTiny: true, rec.EffectiveSize);
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Bug-08 B 源头根治：原版 <c>CardPreviewItem.SetupForStore</c> 未初始化 <c>_clientCard</c> 即调用 <c>UpdateInstanceFromTierData</c>，
    /// 且原版方法未对 <c>hasTierData.Tiers</c> / <c>tier2.Value</c> / <c>Attributes</c> 做空检查，高频抛出 NRE。
    /// </summary>
    private static bool Wave173CardPreviewUpdateInstanceFromTierDataPrefix(TheBazaar.UI.CardPreviewBase __instance, ETier __0)
    {
        if (__instance == null) return false;
        try
        {
            if (_w173PreviewCardDataField?.GetValue(__instance) is not TCardBase cardData || cardData == null)
            {
                Interlocked.Increment(ref _w173TierDataNreGuardedCount);
                return false;
            }

            if (cardData is not BazaarGameShared.Domain.Cards.Interfaces.IHasTierData hasTierData)
            {
                return false;
            }

            var clientCard = _w173PreviewClientCardField?.GetValue(__instance) as BazaarGameClient.Domain.Models.Cards.Card;
            if (clientCard == null)
            {
                clientCard = TheBazaar.DTOUtils.CreateCard(cardData.Id.ToString(), cardData.Type);
                if (clientCard == null)
                {
                    Interlocked.Increment(ref _w173TierDataNreGuardedCount);
                    return false;
                }
                _w173PreviewClientCardField?.SetValue(__instance, clientCard);
                Interlocked.Increment(ref _w173TierDataNreGuardedCount);
            }

            if (clientCard.Attributes == null)
            {
                clientCard.Attributes = new Dictionary<ECardAttributeType, int>();
            }

            var tiers = hasTierData.Tiers;
            if (tiers == null)
            {
                Interlocked.Increment(ref _w173TierDataNreGuardedCount);
                return false;
            }

            bool hasNullSubEntry = false;
            foreach (var kv in tiers)
            {
                if (kv.Key > __0) break;
                if (kv.Value == null || kv.Value.Attributes == null)
                {
                    hasNullSubEntry = true;
                    break;
                }
            }

            if (!hasNullSubEntry)
            {
                return true;
            }

            Interlocked.Increment(ref _w173TierDataNreGuardedCount);
            foreach (var kv in tiers)
            {
                if (kv.Key > __0) break;
                var attrs = kv.Value?.Attributes;
                if (attrs == null) continue;
                foreach (var attr in attrs)
                {
                    clientCard.Attributes[attr.Key] = attr.Value;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// BUG-783J 源头根治：原版 <c>SocketedContainer.Remove(ISocketable)</c> 依赖当前 <c>socketable.Size</c> 直接写
    /// <c>Sockets[socketFor + 1/+2] = null</c>，全迷你模式卡片位于 <c>Socket_9</c> 或发生尺寸变化时必炸
    /// <c>IndexOutOfRangeException</c> 并误清邻居槽位。按引用全数组清零既零越界又绝不误伤邻卡。
    /// </summary>
    private static bool Wave173SocketedContainerRemoveSafePrefix(
        SocketedContainer __instance,
        ISocketable __0,
        ref bool __result)
    {
        if (__instance == null || __0 == null || __instance.Sockets == null)
        {
            __result = false;
            return false;
        }

        var sockets = __instance.Sockets;
        bool removed = false;
        for (int i = 0; i < sockets.Length; i++)
        {
            if (ReferenceEquals(sockets[i], __0))
            {
                sockets[i] = null;
                removed = true;
            }
        }
        if (removed)
        {
            Interlocked.Increment(ref _w173SocketRemoveSafeCount);
        }
        __result = removed;
        return false;
    }

    /// <summary>
    /// BUG-D5MK 客户端侧护盾：拦截空卡/空槽位进入 <c>CardOperationUtility.CreateController</c>，防止单卡 NRE 炸断整批 <c>SpawnCards</c>。
    /// </summary>
    private static bool Wave173CardOperationCreateControllerNullGuardPrefix(
        BazaarGameClient.Domain.Models.Cards.Card __0,
        TheBazaar.CardSocketController __2,
        ref Task<global::CardController> __result)
    {
        if (__0 == null || __2 == null || __2.gameObject == null || TheBazaar.AppFramework.Services.Get<AssetLoader>() == null)
        {
            int cnt = Interlocked.Increment(ref _w173CreateControllerNullGuardedCount);
            if (cnt <= 5 || cnt % 20 == 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[CompatAuditPatch][Wave173] CardOperationUtility.CreateController 拦截空参数防 SpawnCards 中断 (cardNull={__0 == null}, socketNull={__2 == null}, count={cnt})");
            }
            __result = Task.FromResult<global::CardController>(null);
            return false;
        }
        return true;
    }
}
