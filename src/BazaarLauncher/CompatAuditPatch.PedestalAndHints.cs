using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Enchantments;
using BazaarGameShared.Domain.Cards.Encounter.Pedestal;
using BazaarGameShared.Domain.Cards.Encounter.Pedestal.Behaviors;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Prerequisites.Conditionals;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Domain.Targeting;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarLauncher.Core;
using HarmonyLib;
using UnityEngine;

namespace BazaarLauncher;

internal static partial class CompatAuditPatch
{
    // ── 10. PedestalState：升阶/附魔即时刷新 UI、悬停预览双保险与退出恢复 ─────

    // P0-17：祭坛提交拒单/异常中断解砖状态与反射句柄（仅定义于本局部文件，兼容 netstandard2.1）
    private static Type _pedestalStateType;
    private static MethodInfo _bmClearUpgradeOrFuseOrEnchantMethod;
    private static PropertyInfo _bmIsProcessingUpgradeProp;
    private static MethodInfo _bmIsProcessingUpgradeSetter;
    private static PropertyInfo _bmIsPlayingUpgradeOrFuseAnimProp;
    private static FieldInfo _bmEnchantManagerField;
    private static PropertyInfo _enchantMgrIsEnchantingProp;
    private static MethodInfo _bmIsObservedBoardSyncActiveMethod;
    private static MethodInfo _cardCtrlEnableMovementMethod;
    private static FieldInfo _cardCtrlMovementEnabledField;
    private static MethodInfo _itemCtrlMoveBackMethod;
    private static FieldInfo _cmdIsProcessingField;

    // P1-42 + Bug 2：祭坛呈现原生 CleanUp + 1.8s 看门狗、DialogOpen/EnableMovement 兜底复位、
    // 过期清理锁自动解封（2.2s）、_encounterAssetDataSO 归属 GUID 校验与上半区域系统性防遮挡句柄
    private const int PresentationCleanUpWatchdogMs = 1800;
    private const float CleaningUpPresentationMaxAgeSec = 2.2f;
    private static PropertyInfo _bspCleanupCompleteProp;
    private static PropertyInfo _bmDialogOpenProp;
    private static MethodInfo _bmRequestDialogCloseMethod;
    private static MethodInfo _bmHasPresFeatureMethod;
    private static object _boardTransitionFeatureValue;
    private static FieldInfo _cardCtrlAnimatorField;
    private static PropertyInfo _cardCtrlAnimatorProp;
    private static PropertyInfo _animatorRuntimeControllerProp;
    private static Type _popupManagerType;
    private static PropertyInfo _popupMgrIsAnyPopupOpenProp;
    private static PropertyInfo _popupMgrIsSettingsOpenProp;
    private static MethodInfo _servicesGetMethod;
    private static readonly Dictionary<int, float> _cleaningUpPresentationSince = new();
    private static int _uiRefreshGeneration;
    private static int _encounterSoLoadGen;
    private static Guid _loadedEncounterSoGuid;
    private static int _upperAreaWatchdogSeq;
    private static readonly HashSet<Component> _livePickerControllers = new();
    private static readonly object _upperAreaTrackLock = new();
    private static WeakReference<object> _cachedLevelUpVisualCtrlRef;
    private static FieldInfo _lvlVisMainObjectField;
    private static FieldInfo _lvlVisHealthBarObjectField;
    private static FieldInfo _lvlVisShouldLoopField;
    private static FieldInfo _lvlVisTimelineField;
    private static MethodInfo _lvlVisResetMethod;
    private static float _levelUpExitGraceUntilUnscaled;
    private static FieldInfo _epmcVfxRootField;
    private static FieldInfo _epmcPlayableField;
    private static FieldInfo _tiEncounterPickerModelField;
    private static FieldInfo _tiAltEncounterPickerModelField;
    private static MethodInfo _bbmHideButtonsMethod;
    private static PropertyInfo _sotSingletonInstanceProp;
    private static PropertyInfo _sotIsInTransitionProp;
    private static FieldInfo _sotSceneRootField;
    private static MethodInfo _sotHideScreenImmediateMethod;

    // P1-13：祭坛升级视觉品阶一致性校验句柄（ItemVisualsController.currentTier vs CardData.Tier）
    private static string _lastPedestalUpgradedCardId;
    private static int _pedestalVisualTierFixedCount;
    private static PropertyInfo _itemCtrlVisualsProp;
    private static FieldInfo _itemCtrlVisualsField;
    private static FieldInfo _ivcCurrentTierField;

    // Bug 3：非基座接管态升阶且 CanFuse()==true 时原版 BoardManager.OnCardUpgradedHandler 静默漏刷的兜底反射句柄与并发去重表（复用分部类 _bmIsUpdatingBoardProp）
    private static PropertyInfo _pedestalCanHandleUpgradeProp;
    private static FieldInfo _pedestalCanHandleUpgradeField;
    private static MethodInfo _cardExtensionsCanFuseMethod;
    private static PropertyInfo _cardCtrlVfxControllerProp;
    private static PropertyInfo _itemCtrlCardVfxControllerProp;
    private static MethodInfo _vfxPlayCardUpgradeMethod;
    private static readonly ConcurrentDictionary<string, int> _pendingDeferredNonPedestalUpgrades = new(StringComparer.Ordinal);
    private static int _nonPedestalFuseableUpgradeFixedCount;

    // P2-32：Mod 链式祭坛（Pedestal -> Pedestal/Encounter）在 AppState.SetState 前写回有效下一跳 CurrentEncounterId
    private static PropertyInfo _dataCurrentEncounterIdProp;
    private static MethodInfo _bmTryLoadCurrentEncounterSoMethod;
    private static Guid _pendingChainedPedestalEncounterId;
    private static ERunState _pendingChainedPedestalTargetState;
    private static float _pendingChainedPedestalUntil;

    // P2-42：CardTooltipController.ClearCurrentCard 原生死代码退订修补预编译委托与实例委托缓存
    private static FieldInfo _ctcIsInitializedField;
    private static FieldInfo _ctcIsLockedField;
    private static FieldInfo _ctcPrimaryControllerField;
    private static MethodInfo _ctcOnPrimaryShowCompletedMethod;
    private static EventInfo _btcOnShowCompletedEvent;
    private static Func<object, bool> _ctcGetIsInitializedDelegate;
    private static Func<object, bool> _ctcGetIsLockedDelegate;
    private static Func<object, object> _ctcGetPrimaryControllerDelegate;
    private static Action<object, Delegate> _btcRemoveOnShowCompletedDelegate;
    private static readonly ConditionalWeakTable<object, Delegate> _ctcOnPrimaryShowDelegateCache = new();

    // 问题 3：ProcessLockedTooltip 回退比对、原生跨局静态交互锁强清与 PedestalState 无合法卡显示退出按钮反射句柄
    private static PropertyInfo _ccCardTooltipControllerProp;
    private static PropertyInfo _ccCardDataProp;
    private static MethodInfo _ccHideCardHintsMethod;
    private static MethodInfo _tipParentIsLockedMethod;
    private static MethodInfo _tipParentGetCurrentDataMethod;
    private static MethodInfo _tipParentAreCardsEqualMethod;
    private static MethodInfo _tipParentUnlockMethod;
    private static PropertyInfo _tipParentPrimaryTooltipCtrlProp;
    private static PropertyInfo _tipParentSecondaryTooltipCtrlProp;
    private static PropertyInfo _ctcCurrentCardProp;
    private static MethodInfo _ctcUnlockMethod;
    private static PropertyInfo _ctdCardInstanceProp;
    private static int _lockedTooltipFallbackUnlockedCount;

    private static PropertyInfo _ccIsAnyCardDraggingProp;
    private static MethodInfo _ccIsAnyCardDraggingSetter;
    private static FieldInfo _ccIsAnyCardDraggingBackingField;
    private static PropertyInfo _ccDraggedCardProp;
    private static MethodInfo _ccDraggedCardSetter;
    private static FieldInfo _ccDraggedCardBackingField;

    // P0-2 / P1-1 / P1-2：GameStateSync 状态对齐、OnErrorMessageReceived 脏 CurrentEncounterId 清理与 CanBeClicked 僵尸 MoveSequence 清理
    private static FieldInfo _appStateSemaphoreField;
    private static FieldInfo _appStateCachedCombatSimField;
    private static FieldInfo _ccMoveSequenceField;
    private static int _stateSyncAppStateReconcileInFlight;
    private static int _stateSyncAppStateReconcileGen;
    private static int _stateSyncAppStateReconciledCount;
    private static int _dirtyCurrentEncounterIdClearedCount;
    private static int _staleMoveSequenceClearedCount;
    private static bool _hasOptimisticSelectEncounter;
    private static Guid? _optimisticPrevEncounterId;
    private static Guid _optimisticSelectedTemplateId;
    private static ERunState _optimisticStateAtSend;
    private static float _optimisticSelectedAtRealtime = -999f;
    private static PropertyInfo _epmcPickerAnimCompleteProp;
    private static MethodInfo _epmcPickerAnimCompleteSetter;
    private static FieldInfo _epmcPickerAnimCompleteBackingField;
    private static PropertyInfo _epmcIsExitingProp;
    private static MethodInfo _epmcIsExitingSetter;
    private static FieldInfo _epmcIsExitingBackingField;

    private static FieldInfo _bmDefaultMerchantButtonsField;
    private static FieldInfo _bmDefaultCombatButtonsField;
    private static FieldInfo _bmButtonsForRevealField;
    private static MethodInfo _bmDetermineBoardStatePresMethod;
    private static MethodInfo _bbmShowButtonsMethod;
    private static MethodInfo _bbmToggleExitMethod;
    private static MethodInfo _bbmToggleRerollMethod;
    private static MethodInfo _bbmEnableExitMethod;
    private static PropertyInfo _bbmExitProp;
    private static PropertyInfo _bbmRerollProp;
    private static MethodInfo _exitBtnShowMethod;
    private static int _pedestalExitCheckSeq;
    private static int _pedestalExitFallbackShownCount;
    private static int _pedestalMissingSoSelfHealGen;
    private static int _pedestalMissingSoSelfHealCount;

    // 性能优化：用存活登记集合与局内标志取代全场景 FindObjectsByType(..., FindObjectsInactive.Include)
    private static readonly HashSet<Component> _liveBoardPresentations = new();
    private static readonly List<Component> _liveBoardPresScratch = new(8);
    private static volatile bool _everEnteredPedestalInRun;
    private static volatile bool _anyUpgradePreviewEntered;
    private static readonly ConcurrentDictionary<string, Func<object>> _staticDataMemberGetters = new(StringComparer.Ordinal);

    private static WeakReference<object> _pendingPedestalItemCtrlRef;
    private static InstanceId _pendingPedestalCardId;
    private static volatile bool _hasPendingPedestalCommit;
    private static volatile bool _pedestalCommitInFlight;
    private static int _pedestalCommitGeneration;
    private static InstanceId _lastRecoveredPedestalCardId;
    private static bool _hasLastRecoveredPedestalCardId;
    private static float _lastRecoveredPedestalAt = -100f;
    private static int _pedestalCommitRecoveredCount;
    [ThreadStatic] private static Stack<bool> _pedestalCmdWasBusyStack;
    [ThreadStatic] private static bool _inSendCommitToPedestalCall;

    // P1-27：BoardTransitionController 切板避让与 IsTransitioning 兜底复位反射句柄
    private static FieldInfo _bmBoardTransitionField;
    private static Type _btcType;
    private static PropertyInfo _btcIsTransitioningProp;
    private static MethodInfo _btcIsTransitioningSetter;
    private static FieldInfo _btcIsTransitioningBackingField;
    private static int _activeBoardTransitionCount;
    private static int _boardTransitionResetCount;
    [ThreadStatic] private static Stack<bool> _boardTransitionWasAlreadyRunningStack;

    private static void PatchPedestalState(SafeHarmonyPatcher patcher)
    {
        try
        {
            var pedType = GameInspector.FindTypeSafe("TheBazaar.PedestalState");
            if (pedType == null) return;
            _pedestalStateType = pedType;

            _pedestalAnimCompletedField = pedType.GetField("_animationCompleted", BindingFlags.NonPublic | BindingFlags.Instance);
            _pedestalTemplateField = pedType.GetField("_pedestalTemplate", BindingFlags.NonPublic | BindingFlags.Instance);

            var onEnter = AccessTools.Method(pedType, "OnEnter");
            if (onEnter != null && patcher.TryPatchMethod(
                onEnter,
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalOnEnterPostfix)),
                optional: true,
                label: "PedestalState.OnEnter"))
            {
                _pedestalHintsPatchedCount++;
            }

            // D4-P2-3：PedestalState 若未声明重写 OnExit，显式瞄准其基类 TheBazaar.AppState.OnExit，消除基类方法隐式漂移
            var appStateType = GameInspector.FindTypeSafe("TheBazaar.AppState");
            var onExit = pedType.GetMethod("OnExit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null)
                ?? (appStateType != null ? AccessTools.Method(appStateType, "OnExit", Type.EmptyTypes) : AccessTools.Method(pedType, "OnExit", Type.EmptyTypes));
            if (onExit != null && patcher.TryPatchMethod(
                onExit,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalOnExitPrefix)),
                optional: true,
                label: onExit.DeclaringType == pedType ? "PedestalState.OnExit" : "AppState.OnExit(PedestalGuard)"))
            {
                _pedestalHintsPatchedCount++;
            }

            var onGameSim = AccessTools.Method(pedType, "OnGameSimMessage", new[] { typeof(NetMessageGameSim) });
            if (onGameSim != null && patcher.TryPatchMethod(
                onGameSim,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalOnGameSimMessagePrefix)),
                optional: true,
                label: "PedestalState.OnGameSimMessage"))
            {
                _pedestalHintsPatchedCount++;
            }

            var mUpd = AccessTools.Method(pedType, "HandleCardUpgradedEvent", new[] { typeof(NetMessageGameSim) });
            if (mUpd != null && patcher.TryPatchMethod(
                mUpd,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalUpgradePrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalUpgradeOrEnchantPostfix)),
                optional: true,
                label: "PedestalState.HandleCardUpgradedEvent"))
            {
                _pedestalHintsPatchedCount++;
            }

            var mEnch = AccessTools.Method(pedType, "HandleCardEnchantmentEvent", new[] { typeof(NetMessageGameSim) });
            if (mEnch != null && patcher.TryPatchMethod(
                mEnch,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalEnchantPrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalUpgradeOrEnchantPostfix)),
                optional: true,
                label: "PedestalState.HandleCardEnchantmentEvent"))
            {
                _pedestalHintsPatchedCount++;
            }

            // P1-13：PedestalState.CompleteTransition 收尾后核验视觉品阶与 CardData.Tier 是否一致
            var mCompleteTrans = AccessTools.Method(pedType, "CompleteTransition", Type.EmptyTypes);
            if (mCompleteTrans != null && patcher.TryPatchMethod(
                mCompleteTrans,
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PedestalCompleteTransitionPostfix)),
                optional: true,
                label: "PedestalState.CompleteTransition"))
            {
                _pedestalHintsPatchedCount++;
            }

            // 升级台悬停预览双保险 1：兼容复合 SelectionCriteria (如 Partner Portal - Forja)
            var cardExtType = GameInspector.FindTypeSafe("TheBazaar.CardExtensions");
            var canPedUpg = cardExtType == null ? null : AccessTools.Method(cardExtType, "CanUseTPedestalBehaviorUpgrade");
            if (canPedUpg != null && patcher.TryPatchMethod(
                canPedUpg,
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CanUsePedestalUpgradePostfix)),
                optional: true,
                label: "CardExtensions.CanUseTPedestalBehaviorUpgrade"))
            {
                _pedestalHintsPatchedCount++;
            }

            // 升级台悬停预览双保险 2：CurrentEncounterController 未及时就绪或复合条件时兜底
            var tipParentType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.TooltipParentComponent");
            var isUpgPedState = tipParentType == null ? null : AccessTools.Method(tipParentType, "IsUpgradePedestalState");
            if (isUpgPedState != null && patcher.TryPatchMethod(
                isUpgPedState,
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(IsUpgradePedestalStatePostfix)),
                optional: true,
                label: "TooltipParentComponent.IsUpgradePedestalState"))
            {
                _pedestalHintsPatchedCount++;
            }

            // 离开 PedestalState 时恢复所有升级预览标记，并按原生 CleanUp + 1.8s 看门狗安全回收祭坛呈现
            var bspType = GameInspector.FindTypeSafe("TheBazaar.BoardStatePresentation", "BoardStatePresentation");
            if (bspType != null)
            {
                _bspType = bspType;
                _bspCleanUpCompleteMethod = AccessTools.Method(bspType, "CleanUpComplete", Type.EmptyTypes);
                _bspCleanupCompleteProp = bspType.GetProperty("CleanupComplete", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bspCancellationTokenField = bspType.GetField("_cancellationToken", BindingFlags.NonPublic | BindingFlags.Instance);
                _bspHasFeatureMethod = AccessTools.Method(bspType, "HasFeature");
                if (_bspHasFeatureMethod != null)
                {
                    var featParams = _bspHasFeatureMethod.GetParameters();
                    if (featParams.Length == 1 && featParams[0].ParameterType.IsEnum)
                    {
                        _pedestalFeatureValues.Clear();
                        _boardTransitionFeatureValue = null;
                        foreach (var enumVal in Enum.GetValues(featParams[0].ParameterType))
                        {
                            string enumName = enumVal?.ToString() ?? "";
                            if (string.Equals(enumName, "BoardTransition", StringComparison.OrdinalIgnoreCase))
                            {
                                _boardTransitionFeatureValue = enumVal;
                            }
                            if (enumName.IndexOf("Pedestal", StringComparison.OrdinalIgnoreCase) >= 0
                                || enumName.IndexOf("Enchant", StringComparison.OrdinalIgnoreCase) >= 0
                                || enumName.IndexOf("Upgrade", StringComparison.OrdinalIgnoreCase) >= 0
                                || enumName.IndexOf("Artist", StringComparison.OrdinalIgnoreCase) >= 0
                                || enumName.IndexOf("Artisan", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                _pedestalFeatureValues.Add(enumVal);
                            }
                        }
                    }
                }

                var bspInit = AccessTools.Method(bspType, "Initialize");
                if (bspInit != null && patcher.TryPatchMethod(
                    bspInit,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardStatePresentationInitializePostfix)),
                    optional: true,
                    label: "BoardStatePresentation.Initialize"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var bspCleanUp = AccessTools.Method(bspType, "CleanUp", Type.EmptyTypes);
                if (bspCleanUp != null && patcher.TryPatchMethod(
                    bspCleanUp,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardStatePresentationCleanUpPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardStatePresentationCleanUpPostfix)),
                    optional: true,
                    label: "BoardStatePresentation.CleanUp"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var bspOnDestroy = AccessTools.Method(bspType, "OnDestroy", Type.EmptyTypes);
                if (bspOnDestroy != null && patcher.TryPatchMethod(
                    bspOnDestroy,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardStatePresentationOnDestroyPostfix)),
                    optional: true,
                    label: "BoardStatePresentation.OnDestroy"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // P0-17：捕获拖入祭坛的 ItemController，供服务端拒单或异常中断时恢复拖拽与归位
                var bspItemDroppedOnPedestal = bspType
                    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "ItemDroppedOnPedestalHandler" && m.GetParameters().Length == 1);
                if (bspItemDroppedOnPedestal != null && patcher.TryPatchMethod(
                    bspItemDroppedOnPedestal,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ItemDroppedOnPedestalHandlerPostfix)),
                    optional: true,
                    label: "BoardStatePresentation.ItemDroppedOnPedestalHandler"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // P1-42：缓存 PopupManager / Services.Get 句柄，供看门狗复位 DialogOpen 前避让原生弹窗
            _popupManagerType = GameInspector.FindTypeSafe("TheBazaar.PopupManager", "PopupManager");
            if (_popupManagerType != null)
            {
                _popupMgrIsAnyPopupOpenProp = _popupManagerType.GetProperty("IsAnyPopupOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _popupMgrIsSettingsOpenProp = _popupManagerType.GetProperty("IsSettingsOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            var servicesType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services", "TheBazaar.Services", "Services");
            if (servicesType != null && _popupManagerType != null)
            {
                var getOpen = servicesType
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                if (getOpen != null)
                {
                    try { _servicesGetMethod = getOpen.MakeGenericMethod(_popupManagerType); } catch { }
                }
            }

            var bmType = GameInspector.FindTypeSafe("BoardManager");
            if (bmType != null)
            {
                _bmShouldLoadPresMethod = AccessTools.Method(bmType, "ShouldLoadBoardStatePresentation", Type.EmptyTypes);
                _bmHasPresFeatureMethod = AccessTools.Method(bmType, "HasPresentationFeature");
                _bmTryLoadCurrentEncounterSoMethod = AccessTools.Method(bmType, "TryLoadCurrentEncounterSO", Type.EmptyTypes);
                _bmRemovePresMethod = AccessTools.Method(bmType, "RemoveBoardStatePresentation", Type.EmptyTypes);
                _bmInvalidateLoadRequestsMethod = AccessTools.Method(bmType, "InvalidateBoardStatePresentationLoadRequests", Type.EmptyTypes);
                _bmBoardStatePresProp = bmType.GetProperty("BoardStatePresentation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bmIsBoardStatePresLoadingProp = bmType.GetProperty("IsBoardStatePresentationLoading", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bmLoadRequestVersionField = bmType.GetField("_boardStatePresentationLoadRequestVersion", BindingFlags.NonPublic | BindingFlags.Instance);
                _bmPresRefField = bmType.GetField("boardStatePresentationReference", BindingFlags.NonPublic | BindingFlags.Instance);
                _bmEncounterAssetSoField ??= bmType.GetField("_encounterAssetDataSO", BindingFlags.NonPublic | BindingFlags.Instance);
                _bmOpponentBoardAnchorField = bmType.GetField("opponentBoardAnchor", BindingFlags.NonPublic | BindingFlags.Instance);
                _bmBoardTransitionField = bmType.GetField("_boardTransition", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _bmClearUpgradeOrFuseOrEnchantMethod = AccessTools.Method(bmType, "ClearUpgradeOrFuseOrEnchantProcessing", Type.EmptyTypes);
                _bmIsProcessingUpgradeProp = bmType.GetProperty("IsProcessingUpgradeOrFuseOrEnchant", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bmIsProcessingUpgradeSetter = _bmIsProcessingUpgradeProp?.GetSetMethod(nonPublic: true);
                _bmIsPlayingUpgradeOrFuseAnimProp = bmType.GetProperty("IsPlayingUpgradeOrFuseAnimation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bmIsUpdatingBoardProp = bmType.GetProperty("IsUpdatingBoard", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bmEnchantManagerField = bmType.GetField("_enchantManager", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _bmIsObservedBoardSyncActiveMethod = bmType.GetMethod("IsObservedBoardSyncActive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                _bmDialogOpenProp = bmType.GetProperty("DialogOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _bmRequestDialogCloseMethod = AccessTools.Method(bmType, "RequestDialogClose", Type.EmptyTypes);
                _bmDefaultMerchantButtonsField = bmType.GetField("defaultMerchantBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _bmDefaultCombatButtonsField = bmType.GetField("defaultCombatBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _bmButtonsForRevealField = bmType.GetField("buttonsForReveal", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _cardSocketCtrlType = GameInspector.FindTypeSafe("CardSocketController", "TheBazaar.CardSocketController");
                _cardCtrlBaseType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
                _socketEffectCtrlType = GameInspector.FindTypeSafe("SocketEffectController", "TheBazaar.SocketEffectController");
                if (_cardCtrlBaseType != null)
                {
                    _cardCtrlAnimatorField ??= FindFieldInHierarchy(_cardCtrlBaseType, "Animator");
                    _cardCtrlAnimatorProp ??= _cardCtrlBaseType.GetProperty("Animator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
                }

                // 锚定 Unity.VisualScripting.CustomEvent.Trigger(GameObject, string, object[]) 供看门狗兜底销毁前触发原生 "Clean Up"
                var vsCustomEventType = GameInspector.FindTypeSafe("Unity.VisualScripting.CustomEvent");
                if (vsCustomEventType != null)
                {
                    _vsCustomEventTriggerMethod = vsCustomEventType
                        .GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m =>
                        {
                            if (m.Name != "Trigger") return false;
                            var ps = m.GetParameters();
                            return ps.Length == 3
                                && ps[0].ParameterType == typeof(GameObject)
                                && ps[1].ParameterType == typeof(string)
                                && ps[2].ParameterType == typeof(object[]);
                        });
                }

                var onStateChanged = AccessTools.Method(bmType, "OnStateChanged");
                if (onStateChanged != null && patcher.TryPatchMethod(
                    onStateChanged,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UnifiedBoardManagerOnStateChangedPostfix)),
                    postfixPriority: Priority.High,
                    optional: true,
                    label: "Compat.Unified.BoardManager.OnStateChanged"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var determinePres = AccessTools.Method(bmType, "DetermineBoardStatePresentation", Type.EmptyTypes);
                _bmDetermineBoardStatePresMethod = determinePres;
                if (determinePres != null && patcher.TryPatchMethod(
                    determinePres,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(DetermineBoardStatePresentationPostfix)),
                    optional: true,
                    label: "BoardManager.DetermineBoardStatePresentation"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var loadPres = AccessTools.Method(bmType, "LoadBoardStatePresentation", Type.EmptyTypes);
                if (loadPres != null && patcher.TryPatchMethod(
                    loadPres,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LoadBoardStatePresentationPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LoadBoardStatePresentationPostfix)),
                    optional: true,
                    label: "BoardManager.LoadBoardStatePresentation"))
                {
                    _pedestalHintsPatchedCount++;
                }

                if (_bmRemovePresMethod != null && patcher.TryPatchMethod(
                    _bmRemovePresMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(RemoveBoardStatePresentationPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(RemoveBoardStatePresentationPostfix)),
                    optional: true,
                    label: "BoardManager.RemoveBoardStatePresentation"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // P1-13 & Bug 3：Prefix 捕获调用前棋盘忙状态（规避 WaitUntil 挂起期间 Postfix 同步抢跑导致双播 VFX），
                // Postfix 覆盖 PedestalState 缺 BoardStatePresentation 兜底及非基座接管态 CanFuse()==true 升阶视觉漏刷恢复
                var onCardUpgraded = AccessTools.Method(bmType, "OnCardUpgradedHandler", new[] { typeof(GameSimEventCardUpgraded) });
                if (onCardUpgraded != null && patcher.TryPatchMethod(
                    onCardUpgraded,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerOnCardUpgradedPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerOnCardUpgradedPostfix)),
                    optional: true,
                    label: "BoardManager.OnCardUpgradedHandler"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var reconcilePres = AccessTools.Method(bmType, "ReconcilePresentationAfterStateSyncAsync");
                if (reconcilePres != null && patcher.TryPatchMethod(
                    reconcilePres,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ReconcilePresentationAfterStateSyncPostfix)),
                    optional: true,
                    label: "BoardManager.ReconcilePresentationAfterStateSyncAsync"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // Bug 2：BoardManager.TryLoadCurrentEncounterSO 异步加载代次与归属 GUID 校验，杜绝前序祭坛 SO 慢回调覆写战斗/选项态
                if (_bmTryLoadCurrentEncounterSoMethod != null && patcher.TryPatchMethod(
                    _bmTryLoadCurrentEncounterSoMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TryLoadCurrentEncounterSoPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TryLoadCurrentEncounterSoPostfix)),
                    optional: true,
                    label: "BoardManager.TryLoadCurrentEncounterSO"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // Bug 2：ShouldLoadBoardStatePresentation 硬守卫，禁止非呈现态或过期祭坛 SO 放行加载（同步终止在途实例化）
                if (_bmShouldLoadPresMethod != null && patcher.TryPatchMethod(
                    _bmShouldLoadPresMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ShouldLoadBoardStatePresentationPostfix)),
                    optional: true,
                    label: "BoardManager.ShouldLoadBoardStatePresentation"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // 问题 3：祭坛预制体不含 NeedBoardButtons 导致 HideBoardButtons 强制隐藏退出键；无合法可附魔/可作用卡且 CanExit==true 时补显退出键防软锁
                var hideBoardButtons = AccessTools.Method(bmType, "HideBoardButtons", Type.EmptyTypes);
                if (hideBoardButtons != null && patcher.TryPatchMethod(
                    hideBoardButtons,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerHideBoardButtonsPostfix)),
                    optional: true,
                    label: "BoardManager.HideBoardButtons"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // B015：RevealBoardButtons 前按当前权威 ERunState 过滤 buttonsForReveal，杜绝残留 defaultMerchantBoardButtons 覆在 3 选 1 界面上方
                var revealBoardButtons = AccessTools.Method(bmType, "RevealBoardButtons", Type.EmptyTypes);
                if (revealBoardButtons != null && patcher.TryPatchMethod(
                    revealBoardButtons,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerRevealBoardButtonsPrefix)),
                    optional: true,
                    label: "UpperArea.BoardManager.RevealBoardButtons.StateFilter"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // Bug 2（触类旁通）：ClearBoardTriggerComponent.Show 补盲（加载中 IsBoardStatePresentationLoading==true 时原版漏取消）
            var clearBoardType = GameInspector.FindTypeSafe(
                "TheBazaar.SequenceFramework.VisualSequences.ClearBoardTriggerComponent",
                "ClearBoardTriggerComponent");
            var clearBoardShow = clearBoardType == null ? null : AccessTools.Method(clearBoardType, "Show", Type.EmptyTypes);
            if (clearBoardShow != null && patcher.TryPatchMethod(
                clearBoardShow,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ClearBoardTriggerShowPresentationGuardPrefix)),
                optional: true,
                label: "ClearBoardTriggerComponent.Show.PresentationLoadingGuard"))
            {
                _pedestalHintsPatchedCount++;
            }

            PatchUpperAreaOverlayGuards(patcher);

            // P2-32：缓存 Data.CurrentEncounterId（属性）并补丁 AppState.SetState(ERunState)，在 PedestalState.cs:66 清空后写回链式下一跳 ID
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            _dataCurrentEncounterIdProp ??= dataType?.GetProperty("CurrentEncounterId", BindingFlags.Public | BindingFlags.Static);
            var chainedAppStateType = GameInspector.FindTypeSafe("TheBazaar.AppState");
            var setStateByRunState = chainedAppStateType == null ? null : AccessTools.Method(chainedAppStateType, "SetState", new[] { typeof(ERunState) });
            if (setStateByRunState != null && patcher.TryPatchMethod(
                setStateByRunState,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(AppStateSetStateChainedPedestalPrefix)),
                optional: true,
                label: "AppState.SetState.ChainedPedestal"))
            {
                _pedestalHintsPatchedCount++;
            }

            // P2-16：补丁 TransformManager.OnCombatCardTransformed / OnCardTransformReverted，在局外变形完成时兜底清零 IsProcessingUpgradeOrFuseOrEnchant
            var transformMgrType = GameInspector.FindTypeSafe("TheBazaar.Managers.TransformManager", "TransformManager");
            if (transformMgrType != null)
            {
                var onTransformed = transformMgrType
                    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "OnCombatCardTransformed" && m.GetParameters().Length == 1);
                if (onTransformed != null && patcher.TryPatchMethod(
                    onTransformed,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransformManagerOnCardTransformedPostfix)),
                    optional: true,
                    label: "TransformManager.OnCombatCardTransformed"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var onReverted = transformMgrType
                    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "OnCardTransformReverted" && m.GetParameters().Length == 1);
                if (onReverted != null && patcher.TryPatchMethod(
                    onReverted,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransformManagerOnCardTransformedPostfix)),
                    optional: true,
                    label: "TransformManager.OnCardTransformReverted"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            PatchPedestalRejectionRecovery(patcher);
            PatchBoardTransitionController(patcher);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PedestalState: " + ex.Message);
        }
    }

    private static TCardEncounterPedestal ResolveActivePedestalTemplate(object encounterCard = null, object pedestalStateObj = null)
    {
        TCardEncounterPedestal pedTpl = null;
        if (encounterCard != null)
        {
            pedTpl = GameInspector.GetMember(encounterCard, "Template") as TCardEncounterPedestal;
        }

        if (pedTpl == null)
        {
            var curEncCtrl = GameInspector.GetDataCurrentEncounterController();
            if (curEncCtrl != null && !(curEncCtrl is UnityEngine.Object uo && uo == null))
            {
                var encCard = GameInspector.GetMember(curEncCtrl, "CardData");
                pedTpl = GameInspector.GetMember(encCard, "Template") as TCardEncounterPedestal;
            }
        }

        if (pedTpl == null && pedestalStateObj != null && _pedestalTemplateField != null)
        {
            pedTpl = _pedestalTemplateField.GetValue(pedestalStateObj) as TCardEncounterPedestal;
        }

        if (pedTpl == null)
        {
            var curState = GameInspector.GetCurrentAppState();
            if (curState != null && curState.GetType().Name == "PedestalState" && _pedestalTemplateField != null)
            {
                pedTpl = _pedestalTemplateField.GetValue(curState) as TCardEncounterPedestal;
            }
        }

        if (pedTpl == null)
        {
            Guid encGuid = GameInspector.GetDataCurrentEncounterIdGuid();
            if (encGuid != Guid.Empty)
            {
                pedTpl = GameInspector.GetDataCardById(encGuid) as TCardEncounterPedestal;
            }
        }

        return pedTpl;
    }

    private static TCardEncounterPedestal ResolveActiveUpgradePedestalTemplate(object encounterCard = null, object pedestalStateObj = null)
    {
        var pedTpl = ResolveActivePedestalTemplate(encounterCard, pedestalStateObj);
        if (pedTpl == null) return null;
        return pedTpl.Behavior is TPedestalBehaviorUpgrade ? pedTpl : null;
    }

    private static object GetStaticDataMember(string memberName)
    {
        if (string.IsNullOrEmpty(memberName)) return null;
        Func<object> getter = _staticDataMemberGetters.GetOrAdd(memberName, static name =>
        {
            Type dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            return dataType != null ? GameInspector.CompileStaticGetter(dataType, name) : static () => null;
        });
        try { return getter(); }
        catch { return null; }
    }

    private static bool IsUpgradeablePlayerItem(object card)
    {
        if (card == null) return false;
        if (GameInspector.GetMember(card, "Type") is not ECardType cardType || cardType != ECardType.Item)
            return false;

        var run = GameInspector.GetDataRun();
        var player = run != null ? GameInspector.GetMember(run, "Player") : null;
        var owner = GameInspector.GetMember(card, "Owner");
        if (player == null || !ReferenceEquals(owner, player))
            return false;

        var cardExtensionsType = GameInspector.FindTypeSafe("TheBazaar.CardExtensions");
        _canCardUpgradeMethod ??= cardExtensionsType?.GetMethod("CanCardUpgrade", BindingFlags.Public | BindingFlags.Static);
        if (_canCardUpgradeMethod != null)
        {
            return _canCardUpgradeMethod.Invoke(null, new[] { card }) is bool canUpg && canUpg;
        }

        return GameInspector.GetMember(card, "Tier") is ETier tier && tier < ETier.Diamond;
    }

    private static bool EvaluatePedestalSelectionCriteria(TCardEncounterPedestal pedTpl, object card)
    {
        if (pedTpl == null || card == null) return false;
        if (pedTpl.SelectionCriteria == null) return true;

        try
        {
            var run = GameInspector.GetDataRun();
            if (run != null)
            {
                if (_cardCondContextCtor == null)
                {
                    var ctors = typeof(CardConditionalContext).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _cardCondContextCtor = ctors.FirstOrDefault(c =>
                    {
                        var ps = c.GetParameters();
                        return ps.Length == 4 && ps[0].ParameterType.IsInstanceOfType(run);
                    });
                }
                if (_cardCondContextCtor != null && card is ICard icard)
                {
                    var ctx = _cardCondContextCtor.Invoke(new[] { run, null, null, null }) as CardConditionalContext;
                    if (ctx != null)
                    {
                        return pedTpl.SelectionCriteria.IsSatisfiedBy(icard, ctx);
                    }
                }
            }
        }
        catch { }

        // 若条件上下文构造失败，退回到 PedestalState.CanBeUpgraded
        try
        {
            var curState = GameInspector.GetCurrentAppState();
            if (curState != null && curState.GetType().Name == "PedestalState")
            {
                var mCan = curState.GetType().GetMethod("CanBeUpgraded", BindingFlags.Public | BindingFlags.Instance);
                if (mCan != null)
                {
                    return mCan.Invoke(curState, new[] { card }) is bool ok && ok;
                }
            }
        }
        catch { }

        return false;
    }

    // P2 反射基类显式锚定辅助，避免从派生实例懒缓存导致跨控制器强转风险
    private static object _cachedPedestalUpgradeModeEnum;
    private static object _cachedDefaultTooltipModeEnum;

    private static void EnsurePedestalPreviewReflectionAnchored()
    {
        var cardCtrlType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
        if (cardCtrlType != null)
        {
            _enterUpgradePreviewMethod ??= cardCtrlType.GetMethod("EnterUpgradePreview", BindingFlags.Public | BindingFlags.Instance);
            _exitUpgradePreviewCardMethod ??= cardCtrlType.GetMethod("ExitUpgradePreview", BindingFlags.Public | BindingFlags.Instance);
            _refreshFullTooltipMethod ??= cardCtrlType.GetMethod("RefreshFullTooltip", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        var tipParentType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.TooltipParentComponent");
        if (tipParentType != null)
        {
            _exitUpgradePreviewAllMethod ??= tipParentType.GetMethod("ExitUpgradePreviewOnAllPlayerCards", BindingFlags.Public | BindingFlags.Instance);
            _cardTooltipControllerProp ??= tipParentType.GetProperty("CardTooltipController", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        }

        var tipCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipController");
        if (tipCtrlType != null)
        {
            _getDisplayModeMethod ??= tipCtrlType.GetMethod("GetDisplayMode", BindingFlags.Public | BindingFlags.Instance);
            _setDisplayModeMethod ??= tipCtrlType.GetMethod("SetDisplayMode", BindingFlags.Public | BindingFlags.Instance);
            if (_setDisplayModeMethod != null && (_cachedPedestalUpgradeModeEnum == null || _cachedDefaultTooltipModeEnum == null))
            {
                try
                {
                    var modeType = _setDisplayModeMethod.GetParameters()[0].ParameterType;
                    _cachedPedestalUpgradeModeEnum ??= Enum.Parse(modeType, "PedestalUpgradeTooltip");
                    _cachedDefaultTooltipModeEnum ??= Enum.Parse(modeType, "Default");
                }
                catch { }
            }
        }
    }

    private static void CanUsePedestalUpgradePostfix(object card, object cardToSelect, ref bool __result)
    {
        // 拖拽 Top 10：非升级底座态 O(1) 零反射直接短路！
        if (__result || !_wasInUpgradePedestal || cardToSelect == null) return;
        try
        {
            if (!IsUpgradeablePlayerItem(cardToSelect)) return;
            var pedTpl = ResolveActiveUpgradePedestalTemplate(card);
            if (pedTpl == null) return;

            if (EvaluatePedestalSelectionCriteria(pedTpl, cardToSelect))
            {
                __result = true;
            }
        }
        catch { }
    }

    private static void IsUpgradePedestalStatePostfix(object tooltipData, ref bool __result)
    {
        // 拖拽 Top 10：非升级底座态 O(1) 零反射直接短路！
        if (__result || !_wasInUpgradePedestal || tooltipData == null) return;
        try
        {
            var curAppState = GameInspector.GetCurrentAppState();
            if (curAppState == null || curAppState.GetType().Name != "PedestalState")
                return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState || runState != ERunState.Pedestal)
                return;

            var cardInst = GameInspector.GetMember(tooltipData, "CardInstance");
            if (!IsUpgradeablePlayerItem(cardInst)) return;

            var pedTpl = ResolveActiveUpgradePedestalTemplate(null, curAppState);
            if (pedTpl == null) return;

            if (EvaluatePedestalSelectionCriteria(pedTpl, cardInst))
            {
                __result = true;
                Interlocked.Increment(ref _pedestalPreviewFallbackCount);
            }
        }
        catch { }
    }

    private static void PedestalOnEnterPostfix(object __instance, Task __result)
    {
        _pedestalCommitRequested = false;
        _pendingPedestalExitAbort = false;
        _wasInAnyPedestal = true;
        _everEnteredPedestalInRun = true;
        ResetPendingPedestalCommitTracking();

        ApplyPedestalOnEnterRefresh(__instance, checkStillCurrent: false);

        // PedestalState.OnEnter 为 async Task，原版在 await base.OnEnter() 之后才赋值 _pedestalTemplate，
        // 因此需挂载 __result 完成回调，回到主线程后再补刷一次模板与悬停升级预览。
        if (__result != null && !__result.IsCompleted && __instance != null)
        {
            var captured = __instance;
            __result.ContinueWith(_ =>
            {
                BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() => ApplyPedestalOnEnterRefresh(captured, checkStillCurrent: true));
            }, TaskScheduler.Default);
        }
    }

    private static void ApplyPedestalOnEnterRefresh(object pedestalInstance, bool checkStillCurrent)
    {
        try
        {
            if (pedestalInstance == null) return;
            if (checkStillCurrent)
            {
                if (!_wasInAnyPedestal) return;
                var curState = GetStaticDataMember("CurrentState");
                if (curState != null && !ReferenceEquals(curState, pedestalInstance)) return;
            }

            // 若原生 OnEnter 时 _pedestalTemplate 为空，尝试按 Data.CurrentEncounterId 补全（兼容附魔/升级/变形全类祭坛）
            var resolvedAnyTpl = ResolveActivePedestalTemplate(null, pedestalInstance);
            if (_pedestalTemplateField != null && _pedestalTemplateField.GetValue(pedestalInstance) == null && resolvedAnyTpl != null)
            {
                _pedestalTemplateField.SetValue(pedestalInstance, resolvedAnyTpl);
            }

            // B012/B015 纵深自愈：PedestalState.OnEnter 落定后若 _encounterAssetDataSO 仍为空且尚未加载出祭坛呈现，主动补载 SO 并重跑 DetermineBoardStatePresentation
            var bm = GameInspector.GetBoardManagerCached();
            if (checkStillCurrent && IsUnityObjectAlive(bm) && HasActiveCurrentEncounterId())
            {
                bool hasSo = _bmEncounterAssetSoField?.GetValue(bm) is UnityEngine.Object soObj && soObj != null;
                bool hasPres = IsUnityObjectAlive(GetBoardStatePresentationObj(bm));
                bool isLoading = _bmIsBoardStatePresLoadingProp?.GetValue(bm) is bool lb && lb;
                if (!hasSo && !hasPres && !isLoading)
                {
                    ScheduleMissingPedestalPresentationSelfHeal(bm, GameInspector.GetDataCurrentEncounterIdGuid());
                }
            }

            // 问题 3：进入任意祭坛后巡检是否存在合法可作用卡牌；若无合法卡且 CanExit==true 则补显退出按钮防软锁
            SchedulePedestalNoValidCardExitCheck(bm, pedestalInstance, "PedestalOnEnter", 150, 500, 1100);

            var pedTpl = _pedestalTemplateField?.GetValue(pedestalInstance) as TCardEncounterPedestal
                         ?? resolvedAnyTpl;
            if (pedTpl?.Behavior is not TPedestalBehaviorUpgrade)
            {
                _wasInUpgradePedestal = false;
                return;
            }

            _wasInUpgradePedestal = true;
            _anyUpgradePreviewEntered = true;
            RefreshHoveredUpgradePreviewOnEnter(pedTpl);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PedestalOnEnterPostfix: " + ex.Message);
        }
    }

    private static void RefreshHoveredUpgradePreviewOnEnter(TCardEncounterPedestal pedTpl)
    {
        EnsurePedestalPreviewReflectionAnchored();
        var lookup = GameInspector.GetDataLookup();
        if (lookup == null) return;
        if (GameInspector.GetMember(lookup, "CardControllerDictionary") is not IDictionary dict) return;

        var tipParent = GetStaticDataMember("TooltipParentComponent");
        foreach (DictionaryEntry kv in dict)
        {
            var ctrl = kv.Value;
            if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null)) continue;
            if (GameInspector.GetMember(ctrl, "IsCursorOverCard") is not bool over || !over) continue;

            var cardData = GameInspector.GetMember(ctrl, "CardData");
            if (!IsUpgradeablePlayerItem(cardData) || !EvaluatePedestalSelectionCriteria(pedTpl, cardData))
                continue;

            if (_enterUpgradePreviewMethod != null && _enterUpgradePreviewMethod.DeclaringType.IsInstanceOfType(ctrl))
            {
                _enterUpgradePreviewMethod.Invoke(ctrl, null);
            }

            var cardTipData = GameInspector.GetMember(ctrl, "_cardTooltipData");
            cardTipData?.GetType().GetProperty("CanFuse", BindingFlags.Public | BindingFlags.Instance)?.SetValue(cardTipData, true);

            if (tipParent != null && !(tipParent is UnityEngine.Object tpuo && tpuo == null)
                && _cardTooltipControllerProp != null && _cardTooltipControllerProp.DeclaringType.IsInstanceOfType(tipParent))
            {
                var tipCtrl = _cardTooltipControllerProp.GetValue(tipParent);
                if (tipCtrl != null && !(tipCtrl is UnityEngine.Object tcuo && tcuo == null))
                {
                    var tipData = GameInspector.GetMember(tipCtrl, "CurrentTooltipData");
                    var tipCard = tipData != null ? GameInspector.GetMember(tipData, "CardInstance") : null;
                    if (ReferenceEquals(tipCard, cardData))
                    {
                        tipData?.GetType().GetProperty("CanFuse", BindingFlags.Public | BindingFlags.Instance)?.SetValue(tipData, true);
                        if (_setDisplayModeMethod != null && _cachedPedestalUpgradeModeEnum != null
                            && _setDisplayModeMethod.DeclaringType.IsInstanceOfType(tipCtrl))
                        {
                            _setDisplayModeMethod.Invoke(tipCtrl, new[] { _cachedPedestalUpgradeModeEnum });
                        }
                    }
                }
            }

            if (_refreshFullTooltipMethod != null && _refreshFullTooltipMethod.DeclaringType.IsInstanceOfType(ctrl))
            {
                _refreshFullTooltipMethod.Invoke(ctrl, null);
            }
            break;
        }
    }

    private static void BoardManagerOnStateChangedPostfix(object __instance, object obj)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object bmUo && bmUo == null) || obj == null) return;
            ResetShowCardHintDedupeCache();
            var prev = GameInspector.GetMember(obj, "PreviousState");
            var cur = GameInspector.GetMember(obj, "CurrentState");
            string curStateName = cur?.GetType().Name ?? "";
            if (curStateName is "ChoiceState" or "CombatState" or "PVPCombatState" or "EndRunVictoryState" or "EndRunDefeatState")
            {
                ClearParentEncounterCache("OnStateChanged:" + curStateName);
            }
            bool wasPedestal = prev != null && prev.GetType().Name == "PedestalState";
            bool nowPedestal = cur != null && cur.GetType().Name == "PedestalState";
            bool nowPedestalContext = nowPedestal || IsInPedestalRunState() || IsCurrentEncounterPedestal();

            if (nowPedestalContext)
            {
                _wasInAnyPedestal = true;
                _everEnteredPedestalInRun = true;
                _pedestalVerifyNonPedestalExit = true;
                // 断线重连直接切入底座态时兜底同步升级底座标志，确保非底座态 O(1) 短路始终精准
                if (!_wasInUpgradePedestal && ResolveActiveUpgradePedestalTemplate(null, nowPedestal ? cur : null) != null)
                {
                    _wasInUpgradePedestal = true;
                    _anyUpgradePreviewEntered = true;
                }
                var curPres = GetBoardStatePresentationObj(__instance);
                if (curPres != null)
                {
                    TrackPedestalPresentation(curPres);
                }
            }

            if ((wasPedestal || _wasInUpgradePedestal) && !nowPedestal)
            {
                _wasInUpgradePedestal = false;
                _anyUpgradePreviewEntered = true;
                ExitAllUpgradePreviewsSafely();
                // P1-13：切离祭坛时核验目标及玩家物品 3D 视觉品阶（uiTier）与 CardData.Tier 是否一致
                ReconcilePedestalUpgradedItemVisuals(_lastPedestalUpgradedCardId, "BoardManager.OnStateChanged:LeavePedestal", scanAllPlayerItems: true);
            }

            bool isHardNonPres = IsHardNonPresentationRunState()
                || (IsHardNonPresentationStateName(curStateName) && !IsAppStateTransitioningIntoActivePresentation(curStateName));
            bool isCombatEntry = curStateName is "CombatState" or "PVPCombatState" or "ReplayState";
            bool isLootEntry = curStateName == "LootState";

            if ((wasPedestal || _wasInAnyPedestal || _pedestalVerifyNonPedestalExit) && !nowPedestalContext)
            {
                _wasInAnyPedestal = false;
                if (_hasPendingPedestalCommit || IsPedestalProcessingFlagStuck(__instance))
                {
                    RecoverPendingPedestalCommit("BoardManager.OnStateChanged:LeavePedestal");
                }
                // V13.2 + Bug 2：PedestalState.OnGameSimMessage 移除了 GameSimEventStateTransitioned，
                // 导致 GameSimHandler 不会调用 TryLoadCurrentEncounterSO()，BoardManager._encounterAssetDataSO 会残留指向旧基座资产！
                // 离开基座进入非呈现态/Loot/无遭遇 ID 或 SO 归属 GUID 失配时立即置空 _encounterAssetDataSO 并作废加载请求！
                if (!HasActiveCurrentEncounterId() || isHardNonPres || isLootEntry
                    || IsEncounterAssetSoMismatchedWithCurrentEncounter(__instance)
                    || HasCurrentEncounterAssetPedestalFeature(__instance))
                {
                    ClearStaleBoardManagerEncounterAssetSo(__instance, "OnStateChanged:LeavePedestal");
                }
                // P0-02 + Bug 2：进入战斗/回放态采取强制同步清理（零帧遮挡），其余态走安全清理 + 孤儿清扫
                ExitAllUpgradePreviewsSafely();
                CleanupStalePedestalBoardPresentation(__instance, "OnStateChanged:" + curStateName, forceImmediate: isCombatEntry, allowWhileInPedestalState: false);
                var keepOnLeave = GetBoardStatePresentationObj(__instance);
                SweepOrphanPedestalPresentationsInScene(
                    !isHardNonPres && keepOnLeave != null && !IsTrackedOrPedestalPresentation(keepOnLeave) ? keepOnLeave : null,
                    forceBypassThrottle: true);
                SweepOrphanPedestalChildrenUnderOpponentAnchor(__instance);
            }
            else if (curStateName is "EncounterState" or "ChoiceState" or "TournamentPvpChoiceState"
                or "CombatState" or "PVPCombatState" or "ReplayState" or "LootState"
                or "LevelUpState" or "EndRunVictoryState" or "EndRunDefeatState")
            {
                // Bug 2（触类旁通）：补齐 LevelUpState / ReplayState / TournamentPvpChoiceState / EndRun* 全量非祭坛态守护
                if (!nowPedestalContext)
                {
                    if (_anyUpgradePreviewEntered)
                    {
                        ExitAllUpgradePreviewsSafely();
                    }
                    if (!HasActiveCurrentEncounterId() || isHardNonPres
                        || IsEncounterAssetSoMismatchedWithCurrentEncounter(__instance)
                        || HasCurrentEncounterAssetPedestalFeature(__instance))
                    {
                        ClearStaleBoardManagerEncounterAssetSo(__instance, "OnStateChanged:" + curStateName);
                    }
                    var curPres = GetBoardStatePresentationObj(__instance);
                    bool isLoading = _bmIsBoardStatePresLoadingProp?.GetValue(__instance) is bool lb && lb;
                    bool needCleanup = _everEnteredPedestalInRun || curPres != null || isLoading || HasAnyLiveBoardPresentations();
                    if (needCleanup)
                    {
                        bool shouldCleanCur = curPres != null && (IsTrackedOrPedestalPresentation(curPres) || isHardNonPres || isLootEntry);
                        if (shouldCleanCur || (isLoading && (isHardNonPres || isLootEntry)))
                        {
                            CleanupStalePedestalBoardPresentation(__instance, "OnStateChanged:" + curStateName, forceImmediate: isCombatEntry, allowWhileInPedestalState: false);
                        }
                        var keepPres = GetBoardStatePresentationObj(__instance);
                        SweepOrphanPedestalPresentationsInScene(
                            !isHardNonPres && keepPres != null && !IsTrackedOrPedestalPresentation(keepPres) ? keepPres : null,
                            forceBypassThrottle: isCombatEntry || isHardNonPres);
                        if (_everEnteredPedestalInRun || isCombatEntry || isLootEntry)
                        {
                            SweepOrphanPedestalChildrenUnderOpponentAnchor(__instance);
                        }
                    }
                }
            }

            // Bug 2（上半区域系统性体检）：切态时联动清理残留升级横幅、PvP 匹配遮罩、战斗态旧商户按钮，并预约地图沙尘卡滞看门狗
            string prevStateName = prev?.GetType().Name ?? "";
            if (prevStateName == "LevelUpState" && curStateName != "LevelUpState")
            {
                _levelUpExitGraceUntilUnscaled = Time.unscaledTime + 1.8f;
                if (curStateName is "ChoiceState" or "TournamentPvpChoiceState")
                {
                    ScheduleUpperAreaOverlayWatchdog(curStateName);
                }
            }
            EnforceUpperAreaHygieneOnStateChanged(__instance, curStateName);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerOnStateChangedPostfix: " + ex.Message);
        }
    }

    private static bool HasAnyLiveBoardPresentations()
    {
        lock (_pedestalPresLock)
        {
            return _liveBoardPresentations.Count > 0 || _pedestalPresentationIds.Count > 0;
        }
    }

    private static void BoardStatePresentationInitializePostfix(object __instance)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            if (__instance is Component liveComp)
            {
                lock (_pedestalPresLock)
                {
                    // Rule M：严禁超容时盲清存活 BoardStatePresentation 追踪表，先修剪已销毁引用，仍超容仅移除单个非活体/旧项
                    if (_liveBoardPresentations.Count > 64)
                    {
                        _liveBoardPresentations.RemoveWhere(p => !IsUnityObjectAlive(p));
                        while (_liveBoardPresentations.Count >= 64)
                        {
                            Component oldest = null;
                            foreach (var p in _liveBoardPresentations) { oldest = p; break; }
                            if (oldest == null) break;
                            _liveBoardPresentations.Remove(oldest);
                        }
                    }
                    _liveBoardPresentations.Add(liveComp);
                }
            }
            // P1-27：切板过场期间不将切板演出实例错误登记为祭坛实例
            if (!IsBoardTransitioning() && (IsInPedestalContext() || HasPedestalFeature(__instance)))
            {
                _everEnteredPedestalInRun = true;
                TrackPedestalPresentation(__instance);
            }
        }
        catch { }
    }

    private static void BoardStatePresentationOnDestroyPostfix(object __instance)
    {
        try
        {
            if (__instance is Component comp)
            {
                int id = comp.GetInstanceID();
                lock (_pedestalPresLock)
                {
                    _liveBoardPresentations.Remove(comp);
                    _pedestalPresentationIds.Remove(id);
                    _forceCleanedPresentationIds.Remove(id);
                    _cleaningUpPresentationSince.Remove(id);
                    if (_lastPedestalPresentationId == id)
                    {
                        _lastPedestalPresentationId = 0;
                    }
                }
            }
        }
        catch { }
    }

    private static bool IsPresentationCleanupComplete(object presObj)
    {
        if (presObj == null || (presObj is UnityEngine.Object uo && uo == null)) return true;
        try
        {
            return _bspCleanupCompleteProp?.GetValue(presObj) is bool done && done;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPresentationCleaningUp(int instanceId)
    {
        if (instanceId == 0) return false;
        float now = Time.unscaledTime;
        lock (_pedestalPresLock)
        {
            if (!_cleaningUpPresentationSince.TryGetValue(instanceId, out float since))
                return false;
            // Bug 2：防止 RemoveBoardStatePresentation 取消/早退导致清理锁永生，超过 2.2s 自动失效
            if (now - since > CleaningUpPresentationMaxAgeSec)
            {
                _cleaningUpPresentationSince.Remove(instanceId);
                return false;
            }
            return true;
        }
    }

    private static void MarkPresentationCleaningUp(object presObj)
    {
        if (presObj is not Component comp || comp == null) return;
        int id = comp.GetInstanceID();
        float now = Time.unscaledTime;
        lock (_pedestalPresLock)
        {
            if (_cleaningUpPresentationSince.Count > 128) _cleaningUpPresentationSince.Clear();
            _cleaningUpPresentationSince[id] = now;
        }
    }

    private static void UnmarkPresentationCleaningUp(object presObj)
    {
        if (presObj is not Component comp) return;
        int id = comp.GetInstanceID();
        lock (_pedestalPresLock)
        {
            _cleaningUpPresentationSince.Remove(id);
        }
    }

    private static bool BoardStatePresentationCleanUpPrefix(object __instance, ref Task __result)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null))
            {
                __result = Task.CompletedTask;
                return false;
            }

            // P1-27：BoardTransitionController 切板期间放行非祭坛切板过场实例的原生 CleanUp，防止打断切板演出或提前销毁
            int instId = __instance is Component instComp ? instComp.GetInstanceID() : 0;
            if (IsBoardTransitioning() && !IsTrackedPedestalPresentationId(instId) && !IsForceCleanedPresentation(__instance))
            {
                return true;
            }

            // P1-42：仅在对象已失活（Visual Scripting 蓝图无法执行 "Clean Up"）、已被强制清理或已完成清理时短路；
            // 活跃祭坛/呈现对象一律放行原生 CleanUp()，并在 Postfix 中挂载 1.8s 看门狗兜底，避免同帧硬销毁导致 DialogOpen/EnableMovement 未成对归位！
            bool isInactive = __instance is Component c && c.gameObject != null && !c.gameObject.activeInHierarchy;
            if (isInactive || IsForceCleanedPresentation(__instance) || IsPresentationCleanupComplete(__instance))
            {
                bool newlyCleaned = ShortCircuitAndDestroyPresentation(__instance);
                if (newlyCleaned)
                {
                    Interlocked.Increment(ref _pedestalPresentationCleanedCount);
                }
                __result = Task.CompletedTask;
                return false;
            }

            MarkPresentationCleaningUp(__instance);
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardStatePresentationCleanUpPrefix: " + ex.Message);
            return true;
        }
    }

    private static void BoardStatePresentationCleanUpPostfix(object __instance, ref Task __result)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null) || __result == null)
                return;

            int instId = __instance is Component instComp ? instComp.GetInstanceID() : 0;
            // P1-27：切板过场中的非祭坛实例不挂看门狗，保持原生切板完整生命周期
            if (IsBoardTransitioning() && !IsTrackedPedestalPresentationId(instId))
                return;

            if (__result.IsCompleted)
            {
                UnmarkPresentationCleaningUp(__instance);
                return;
            }

            __result = WrapBoardStatePresentationCleanUpWithWatchdog(__result, __instance);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardStatePresentationCleanUpPostfix: " + ex.Message);
        }
    }

    private static async Task WrapBoardStatePresentationCleanUpWithWatchdog(Task inner, object presObj)
    {
        try
        {
            var delayTask = Task.Delay(PresentationCleanUpWatchdogMs);
            var finished = await Task.WhenAny(inner, delayTask);
            if (finished == inner)
            {
                await inner;
                return;
            }

            // 观察超时后原 Task 的潜在取消/异常，避免 UnobservedTaskException
            _ = inner.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

            // 超过 1.8s 仍未完成 CleanUp：在主线程强制回收该呈现对象，并兜底复位 DialogOpen 与玩家卡牌移动态
            var tcs = new TaskCompletionSource<bool>();
            PostToMainThread(() =>
            {
                try
                {
                    bool stillAlive = presObj != null && !(presObj is UnityEngine.Object uo && uo == null);
                    if (stillAlive && !IsPresentationCleanupComplete(presObj))
                    {
                        bool newlyCleaned = ShortCircuitAndDestroyPresentation(presObj);
                        if (newlyCleaned)
                        {
                            Interlocked.Increment(ref _pedestalPresentationCleanedCount);
                        }
                        RestoreBoardDialogAndPlayerItemMovementAfterWatchdog("BoardStatePresentation.CleanUpWatchdog");
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"CompatAuditPatch[P1-42]: BoardStatePresentation.CleanUp 超过 {PresentationCleanUpWatchdogMs}ms 未完成，已触发看门狗回收并兜底恢复交互/拖拽态");
                    }
                }
                catch (Exception ex)
                {
                    BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CleanUpWatchdog: " + ex.Message);
                }
                finally
                {
                    tcs.TrySetResult(true);
                }
            });
            await tcs.Task;
        }
        finally
        {
            UnmarkPresentationCleaningUp(presObj);
        }
    }

    private static bool IsAnyNativePopupOpen()
    {
        try
        {
            if (_servicesGetMethod == null || (_popupMgrIsAnyPopupOpenProp == null && _popupMgrIsSettingsOpenProp == null))
                return false;
            var popupMgr = _servicesGetMethod.Invoke(null, null);
            if (popupMgr == null || (popupMgr is UnityEngine.Object puo && puo == null))
                return false;
            if (_popupMgrIsAnyPopupOpenProp?.GetValue(popupMgr) is bool anyOpen && anyOpen)
                return true;
            if (_popupMgrIsSettingsOpenProp?.GetValue(popupMgr) is bool settingsOpen && settingsOpen)
                return true;
        }
        catch { }
        return false;
    }

    private static void RestoreBoardDialogAndPlayerItemMovementAfterWatchdog(string reason)
    {
        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            if (bm != null && !(bm is UnityEngine.Object bmUo && bmUo == null))
            {
                // 仅当 BoardManager.DialogOpen 为 true 且当前无原生 Popup/设置弹窗打开时，成对调用 RequestDialogClose()
                if (_bmDialogOpenProp?.GetValue(bm) is bool dialogOpen && dialogOpen && !IsAnyNativePopupOpen())
                {
                    _bmRequestDialogCloseMethod?.Invoke(bm, null);
                }

                // 若此时没有正在播放的升阶/附魔动画，兜底恢复被祭坛蓝图锁死的玩家手牌/储物箱物品 EnableMovement(true)
                if (!IsUpgradeOrEnchantAnimationActivelyPlaying(bm))
                {
                    RestoreDisabledPlayerItemControllersMovement(reason);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RestoreBoardDialogAndPlayerItemMovementAfterWatchdog: " + ex.Message);
        }
    }

    private static void RestoreDisabledPlayerItemControllersMovement(string reason)
    {
        try
        {
            var run = GameInspector.GetDataRun();
            var player = run != null ? GameInspector.GetMember(run, "Player") : null;
            var lookup = GameInspector.GetDataLookup();
            if (player == null || lookup == null) return;
            if (GameInspector.GetMember(lookup, "CardControllerDictionary") is not IDictionary dict) return;

            int restored = 0;
            foreach (DictionaryEntry kv in dict)
            {
                var ctrl = kv.Value;
                if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null)) continue;
                var cardData = GameInspector.GetMember(ctrl, "CardData");
                if (cardData == null) continue;
                if (GameInspector.GetMember(cardData, "Type") is not ECardType cardType || cardType != ECardType.Item)
                    continue;
                if (!ReferenceEquals(GameInspector.GetMember(cardData, "Owner"), player))
                    continue;
                if (_itemGetIsDraggingDelegate != null && ctrl.GetType().Name == "ItemController" && _itemGetIsDraggingDelegate(ctrl))
                    continue;

                var ctrlType = ctrl.GetType();
                var movField = _cardCtrlMovementEnabledField != null && _cardCtrlMovementEnabledField.DeclaringType.IsInstanceOfType(ctrl)
                    ? _cardCtrlMovementEnabledField
                    : FindFieldInHierarchy(ctrlType, "movementEnabled");
                if (movField?.GetValue(ctrl) is bool enabled && !enabled)
                {
                    var enableMethod = _cardCtrlEnableMovementMethod != null && _cardCtrlEnableMovementMethod.DeclaringType.IsInstanceOfType(ctrl)
                        ? _cardCtrlEnableMovementMethod
                        : AccessTools.Method(ctrlType, "EnableMovement", new[] { typeof(bool) });
                    enableMethod?.Invoke(ctrl, new object[] { true });
                    restored++;
                }
            }

            if (restored > 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[P1-42]: 看门狗恢复 {restored} 张被锁移动态的玩家物品 EnableMovement(true) (reason={reason})");
            }
        }
        catch { }
    }

    private static void DetermineBoardStatePresentationPostfix(object __instance, ref Task __result)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null) || __result == null) return;
            __result = WrapBoardPresentationCheckTask(__result, __instance, "DetermineBoardStatePresentation");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.DetermineBoardStatePresentationPostfix: " + ex.Message);
        }
    }

    private static bool LoadBoardStatePresentationPrefix(object __instance, ref Task __result, out object __state)
    {
        __state = null;
        if (__instance == null || (__instance is UnityEngine.Object bmUo && bmUo == null)) return true;
        try
        {
            // P0-02：捕获加载前的原 BoardStatePresentation 局部引用，防止 LoadBoardStatePresentation 内 await CleanUp() 并发覆写漏毁旧 3D 祭坛
            __state = GetBoardStatePresentationObj(__instance);

            // V13.2 + Bug 2：
            // 1) 无激活遭遇 ID（如退出祭坛回到 Choice/LevelUp）；
            // 2) 当前处于硬性非呈现态（Combat/PVPCombat/Replay/Choice/LevelUp/EndRun*）；
            // 3) _encounterAssetDataSO 归属 GUID 与当前 Data.CurrentEncounterId 失配（含 SelectEncounterCommand 乐观写入窗口与 PedestalState 剥离切态包残留）；
            // 4) 非祭坛态却挂载了含 PedestalCollection 特征的旧基座资产（如进野怪战/Loot/商店前残留升级台 SO）；
            // 以上任一命中时立即清掉陈旧 _encounterAssetDataSO、作废在途加载请求（含 IsBoardStatePresentationLoading==true 并发场景）、
            // 回收旧 BoardStatePresentation 并短路，彻底杜绝升级/附魔台被重新实例化到战斗或选项画面中央！
            bool inHardNonPres = IsHardNonPresentationState(out string nonPresState);
            bool inPedestalCtx = IsInPedestalContext();
            bool noEncounter = !HasActiveCurrentEncounterId();
            bool staleSoMismatch = IsEncounterAssetSoMismatchedWithCurrentEncounter(__instance);
            bool stalePedestalSoOutsidePedestal = !inPedestalCtx && HasCurrentEncounterAssetPedestalFeature(__instance);

            var curPres = __state;
            bool hasLivePres = IsUnityObjectAlive(curPres);
            bool hasDirtyEncounterSo = IsUnityObjectAlive(_bmEncounterAssetSoField?.GetValue(__instance));
            bool isLoading = _bmIsBoardStatePresLoadingProp?.GetValue(__instance) is bool b && b;

            // 21.1 ReconcilePresentationAfterStateSyncAsync 每次正常同步都会进入 LoadBoardStatePresentation()：
            // 无脏 _encounterAssetDataSO / BoardStatePresentation / IsBoardStatePresentationLoading 的常规同步直接静默放行，不打假告警不扫全场景
            if (ClientLifecycleDecisionMath.ShouldShortCircuitLoadBoardStatePresentation(
                    noEncounter: noEncounter,
                    inHardNonPresentationState: inHardNonPres,
                    staleSoMismatch: staleSoMismatch,
                    stalePedestalSoOutsidePedestal: stalePedestalSoOutsidePedestal,
                    hasDirtyEncounterSo: hasDirtyEncounterSo,
                    hasLiveBoardStatePresentation: hasLivePres,
                    isBoardStatePresentationLoading: isLoading))
            {
                ClearStaleBoardManagerEncounterAssetSo(__instance,
                    $"LoadBoardStatePresentationPrefix(noEnc={noEncounter},nonPres={nonPresState},mismatch={staleSoMismatch},pedOut={stalePedestalSoOutsidePedestal})");
                InvalidatePresentationLoads(__instance);

                bool forceImmediate = inHardNonPres && IsCombatOrReplayState();
                if (hasLivePres || isLoading)
                {
                    CleanupStalePedestalBoardPresentation(__instance,
                        "LoadBoardStatePresentationPrefix:" + (string.IsNullOrEmpty(nonPresState) ? "StaleOrNoEncounter" : nonPresState),
                        forceImmediate: forceImmediate,
                        allowWhileInPedestalState: false);
                }
                SweepOrphanPedestalPresentationsInScene(null, forceBypassThrottle: true);
                SweepOrphanPedestalChildrenUnderOpponentAnchor(__instance);
                if (!inPedestalCtx)
                {
                    ExitAllUpgradePreviewsSafely();
                }
                __state = null;
                __result = Task.CompletedTask;
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.LoadBoardStatePresentationPrefix: " + ex.Message);
        }
        return true;
    }

    private static void LoadBoardStatePresentationPostfix(object __instance, object __state, ref Task __result)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null) || __result == null) return;
            __result = WrapBoardPresentationCheckTask(__result, __instance, "LoadBoardStatePresentation", __state);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.LoadBoardStatePresentationPostfix: " + ex.Message);
        }
    }

    private static void ReconcilePresentationAfterStateSyncPostfix(object __instance, ref Task __result)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null) || __result == null) return;
            __result = WrapBoardPresentationCheckTask(__result, __instance, "ReconcilePresentationAfterStateSync", capturedOldPres: null);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ReconcilePresentationAfterStateSyncPostfix: " + ex.Message);
        }
    }

    private static async Task WrapBoardPresentationCheckTask(Task inner, object boardManager, string sourceTag, object capturedOldPres = null)
    {
        try
        {
            await inner;
        }
        finally
        {
            PostToMainThread(() =>
            {
                try
                {
                    if (boardManager == null || (boardManager is UnityEngine.Object bmUo && bmUo == null))
                        return;

                    var curPres = GetBoardStatePresentationObj(boardManager);

                    // P0-02：若加载前捕获的旧 3D 祭坛已被新实例覆写却仍存活在场景中，立即兜底销毁避免孤儿滞留
                    if (capturedOldPres != null
                        && IsUnityObjectAlive(capturedOldPres)
                        && !ReferenceEquals(capturedOldPres, curPres)
                        && (IsTrackedOrPedestalPresentation(capturedOldPres) || !IsInPedestalContext()))
                    {
                        if (ShortCircuitAndDestroyPresentation(capturedOldPres))
                        {
                            Interlocked.Increment(ref _pedestalPresentationCleanedCount);
                        }
                    }

                    if (IsInPedestalContext())
                    {
                        _wasInAnyPedestal = true;
                        _pedestalVerifyNonPedestalExit = true;
                        if (curPres != null)
                        {
                            TrackPedestalPresentation(curPres);
                        }
                        // 问题 3：DetermineBoardStatePresentation / LoadBoardStatePresentation 落定后若无合法可附魔/可作用卡且 CanExit==true，确保显示退出按钮
                        SchedulePedestalNoValidCardExitCheck(boardManager, null, sourceTag, 80, 350);
                    }
                    else
                    {
                        bool inHardNonPres = IsHardNonPresentationState(out _);
                        bool inCombatOrReplay = IsCombatOrReplayState();
                        if (!HasActiveCurrentEncounterId() || inHardNonPres
                            || IsEncounterAssetSoMismatchedWithCurrentEncounter(boardManager)
                            || HasCurrentEncounterAssetPedestalFeature(boardManager))
                        {
                            ClearStaleBoardManagerEncounterAssetSo(boardManager, sourceTag);
                        }
                        else if (string.Equals(sourceTag, "ReconcilePresentationAfterStateSync", StringComparison.Ordinal)
                            && HasActiveCurrentEncounterId()
                            && _bmEncounterAssetSoField?.GetValue(boardManager) == null
                            && _bmTryLoadCurrentEncounterSoMethod != null)
                        {
                            // 重连/状态同步进入有效 Encounter 且尚未加载 SO 时补载当前遭遇 SO
                            _ = _bmTryLoadCurrentEncounterSoMethod.Invoke(boardManager, null) as Task;
                        }

                        // P0-02 + Bug 2：同步恢复/切换至非祭坛态后，兜底清理一切残留孤儿 3D 祭坛并执行 ExitUpgradePreview()
                        CleanupStalePedestalBoardPresentation(boardManager, sourceTag, forceImmediate: inCombatOrReplay, allowWhileInPedestalState: false);
                        var keepPres = GetBoardStatePresentationObj(boardManager);
                        SweepOrphanPedestalPresentationsInScene(
                            !inHardNonPres && keepPres != null && !IsTrackedOrPedestalPresentation(keepPres) ? keepPres : null,
                            forceBypassThrottle: true);
                        SweepOrphanPedestalChildrenUnderOpponentAnchor(boardManager);
                        ExitAllUpgradePreviewsSafely();
                    }

                    if (string.Equals(sourceTag, "ReconcilePresentationAfterStateSync", StringComparison.Ordinal))
                    {
                        RecoverRewardsAndButtonsAfterStateSyncOnMain(boardManager);
                    }
                }
                catch (Exception ex)
                {
                    BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.WrapBoardPresentationCheckTask: " + ex.Message);
                }
            });
        }
    }

    private static bool RemoveBoardStatePresentationPrefix(object __instance, ref Task __result, out object __state)
    {
        __state = null;
        if (__instance == null || (__instance is UnityEngine.Object bmUo && bmUo == null)) return true;
        try
        {
            // V13.2：若当前无激活遭遇 ID，提前清掉陈旧 _encounterAssetDataSO，避免后续重入加载旧基座资产
            if (!HasActiveCurrentEncounterId())
            {
                ClearStaleBoardManagerEncounterAssetSo(__instance);
            }

            var curPres = GetBoardStatePresentationObj(__instance);
            bool inPedestalCtx = IsInPedestalContext();

            // P0-02：在 await CleanUp() 前捕获原 BoardStatePresentation 局部引用，彻底避免并发覆写/置空导致官方第 927 行 Destroy 漏毁旧 3D 祭坛！
            __state = curPres;

            if (curPres == null)
            {
                _pendingPedestalExitAbort = false;
                if (!inPedestalCtx)
                {
                    SweepOrphanPedestalPresentationsInScene(null, forceBypassThrottle: true);
                    SweepOrphanPedestalChildrenUnderOpponentAnchor(__instance);
                    ExitAllUpgradePreviewsSafely();
                }
            }
            else if (curPres is Component curComp && curComp.gameObject != null && !curComp.gameObject.activeInHierarchy)
            {
                CleanupStalePedestalBoardPresentation(__instance, "RemoveBoardStatePresentationPrefix:Inactive", forceImmediate: true, allowWhileInPedestalState: true);
                SweepOrphanPedestalPresentationsInScene(null, forceBypassThrottle: true);
                SweepOrphanPedestalChildrenUnderOpponentAnchor(__instance);
                if (!inPedestalCtx) ExitAllUpgradePreviewsSafely();
                __state = null;
                __result = Task.CompletedTask;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RemoveBoardStatePresentationPrefix: " + ex.Message);
            return true;
        }
    }

    private static void RemoveBoardStatePresentationPostfix(object __instance, object __state, ref Task __result)
    {
        try
        {
            if (__state == null) return;
            if (__result == null || __result.IsCompleted)
            {
                EnsureCapturedPresentationDestroyedOnMain(__instance, __state, "RemoveBoardStatePresentation:Sync");
                return;
            }
            __result = WrapRemoveBoardStatePresentationTask(__result, __instance, __state);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RemoveBoardStatePresentationPostfix: " + ex.Message);
        }
    }

    private static async Task WrapRemoveBoardStatePresentationTask(Task inner, object boardManager, object capturedPres)
    {
        try
        {
            await inner;
        }
        finally
        {
            PostToMainThread(() => EnsureCapturedPresentationDestroyedOnMain(boardManager, capturedPres, "RemoveBoardStatePresentation:Async"));
        }
    }

    /// <summary>
    /// P0-02 根治：RemoveBoardStatePresentation 的 await CleanUp() 结束后，无论属性 BoardStatePresentation 是否已被并发置空或覆写，
    /// 均依据事前捕获的局部引用 capturedPres 强制销毁旧 3D 祭坛 GameObject 并清理升级预览高光。
    /// </summary>
    private static void EnsureCapturedPresentationDestroyedOnMain(object boardManager, object capturedPres, string reason)
    {
        try
        {
            if (capturedPres != null && IsUnityObjectAlive(capturedPres))
            {
                bool bmAlive = IsUnityObjectAlive(boardManager);
                object curPres = bmAlive ? GetBoardStatePresentationObj(boardManager) : null;
                if (bmAlive && ReferenceEquals(curPres, capturedPres))
                {
                    _bmBoardStatePresProp?.SetValue(boardManager, null);
                    _bmIsBoardStatePresLoadingProp?.SetValue(boardManager, false);
                }

                if (ShortCircuitAndDestroyPresentation(capturedPres))
                {
                    int cnt = Interlocked.Increment(ref _pedestalPresentationCleanedCount);
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"CompatAuditPatch[P0-02]: {reason} 捕获旧 BoardStatePresentation 局部引用在 CleanUp 后仍存活，已强制销毁防孤儿滞留 (count={cnt})");
                }
            }

            if (!IsInPedestalContext())
            {
                object keepPres = IsUnityObjectAlive(boardManager) ? GetBoardStatePresentationObj(boardManager) : null;
                SweepOrphanPedestalPresentationsInScene(
                    keepPres != null && !IsTrackedOrPedestalPresentation(keepPres) ? keepPres : null,
                    forceBypassThrottle: true);
                if (IsUnityObjectAlive(boardManager))
                {
                    SweepOrphanPedestalChildrenUnderOpponentAnchor(boardManager);
                }
                ExitAllUpgradePreviewsSafely();
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureCapturedPresentationDestroyedOnMain: " + ex.Message);
        }
    }

    private static void CleanupStalePedestalBoardPresentation(object boardManager, string reason, bool forceImmediate, bool allowWhileInPedestalState)
    {
        try
        {
            if (boardManager == null || (boardManager is UnityEngine.Object bmUo && bmUo == null))
                return;

            bool inPedestalCtx = IsInPedestalContext();
            if (inPedestalCtx && !allowWhileInPedestalState)
                return;

            var curPres = GetBoardStatePresentationObj(boardManager);
            bool isLoading = _bmIsBoardStatePresLoadingProp?.GetValue(boardManager) is bool b && b;
            bool inHardNonPres = !inPedestalCtx && IsHardNonPresentationState(out _);
            bool shouldLoad = !inHardNonPres
                && _bmShouldLoadPresMethod != null
                && _bmShouldLoadPresMethod.Invoke(boardManager, null) is bool sl && sl;

            bool isPedestalPres = curPres != null
                && (IsTrackedOrPedestalPresentation(curPres) || IsForceCleanedPresentation(curPres));

            // 二层保险：切换到非基座状态后，若新遭遇模板无独立中央 Presentation（如葵仙子等商店）或处于硬性非呈现态（战斗/选卡/升级），
            // 任何尚未销毁的旧 BoardStatePresentation 均按陈旧卷轴回收
            bool staleUnreplacedPres = !inPedestalCtx && curPres != null && (!shouldLoad && (_pedestalVerifyNonPedestalExit || inHardNonPres));

            // 若当前已合法进入带独立呈现的后续非基座奇遇，且当前持有的是新呈现而非基座卷轴，仅清扫场景孤立基座实例，不破坏当前正常加载
            if (!inPedestalCtx && shouldLoad && !forceImmediate && !isPedestalPres)
            {
                _pendingPedestalExitAbort = false;
                _pedestalVerifyNonPedestalExit = false;
                SweepOrphanPedestalPresentationsInScene(curPres);
                return;
            }

            if (!forceImmediate && !isPedestalPres && !staleUnreplacedPres && !inHardNonPres && !(_pendingPedestalExitAbort && !shouldLoad))
            {
                if (!inPedestalCtx && curPres == null && !isLoading)
                {
                    _pedestalVerifyNonPedestalExit = false;
                }
                SweepOrphanPedestalPresentationsInScene(!inPedestalCtx && shouldLoad ? curPres : null);
                return;
            }

            // 若退出基座时资源仍在异步加载且暂未实例化出展示对象，保留中止标志以便异步回调后兜底收尾
            _pendingPedestalExitAbort = (forceImmediate || inHardNonPres) && curPres == null && isLoading;

            if (curPres != null || isLoading)
            {
                // P1-42：若当前呈现仍活跃且非强制同步路径（非进战急清），优先委托原生 RemoveBoardStatePresentation()（由 1.8s 看门狗护航）优雅退出；
                // 并挂载 ContinueWith 保证无论成功/取消/异常均必定解绑 _cleaningUpPresentationSince，彻底杜绝清理锁泄漏。
                int curPresId = curPres is Component presComp && presComp != null ? presComp.GetInstanceID() : 0;
                bool curPresActive = curPres is Component activeComp && activeComp != null && activeComp.gameObject != null && activeComp.gameObject.activeInHierarchy;
                if (!forceImmediate && curPres != null && curPresActive && _bmRemovePresMethod != null)
                {
                    if (!IsPresentationCleaningUp(curPresId))
                    {
                        MarkPresentationCleaningUp(curPres);
                        Task removeTask = null;
                        try
                        {
                            removeTask = _bmRemovePresMethod.Invoke(boardManager, null) as Task;
                        }
                        catch
                        {
                            UnmarkPresentationCleaningUp(curPres);
                        }
                        if (removeTask == null || removeTask.IsCompleted)
                        {
                            UnmarkPresentationCleaningUp(curPres);
                        }
                        else
                        {
                            var presRef = curPres;
                            _ = removeTask.ContinueWith(_ => UnmarkPresentationCleaningUp(presRef), TaskScheduler.Default);
                        }
                        BazaarLauncherPlugin.Log?.LogInfo(
                            $"CompatAuditPatch[P1-42]: triggered graceful RemoveBoardStatePresentation via {reason} (presId={curPresId})");
                    }
                    SweepOrphanPedestalPresentationsInScene(curPres);
                    return;
                }

                // 仅当新奇遇不加载或正在移除旧基座呈现时才作废加载请求，避免误伤新奇遇正在发起的异步加载
                if (!shouldLoad || isPedestalPres || staleUnreplacedPres || inHardNonPres || forceImmediate)
                {
                    InvalidatePresentationLoads(boardManager);
                    _bmPresRefField?.SetValue(boardManager, null);
                    _bmIsBoardStatePresLoadingProp?.SetValue(boardManager, false);
                }

                if (curPres != null)
                {
                    _bmBoardStatePresProp?.SetValue(boardManager, null);
                }

                bool cleaned = curPres != null && ShortCircuitAndDestroyPresentation(curPres);
                if (cleaned || isLoading)
                {
                    int cnt = Interlocked.Increment(ref _pedestalPresentationCleanedCount);
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch: recycled stale pedestal presentation via {reason} (hasPres={curPres != null}, wasLoading={isLoading}, allowInPedestal={allowWhileInPedestalState}, force={forceImmediate}, count={cnt})");
                }
            }

            SweepOrphanPedestalPresentationsInScene(null);
            if (!inPedestalCtx && !isLoading && GetBoardStatePresentationObj(boardManager) == null)
            {
                _pedestalVerifyNonPedestalExit = false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CleanupStalePedestalBoardPresentation: " + ex.Message);
        }
    }

    private static float _lastOrphanPedestalSweepTime = -10f;

    /// <summary>
    /// P1-43：跨局/切场景时统一清零全部祭坛静态字段（8 项 + Batch 1C 挂起提交态）与拖拽/高亮去重静态字段（4+ 项），
    /// 彻底杜绝跨局状态污染或悬挂弱引用。
    /// </summary>
    internal static void ResetPedestalAndDragRunScopedCaches()
    {
        // 8 个祭坛静态字段 + 清理追踪与挂起提交状态
        _pedestalCommitRequested = false;
        _wasInUpgradePedestal = false;
        _wasInAnyPedestal = false;
        _everEnteredPedestalInRun = false;
        _anyUpgradePreviewEntered = false;
        _pendingPedestalExitAbort = false;
        _pedestalVerifyNonPedestalExit = false;
        _lastOrphanPedestalSweepTime = -10f;
        lock (_pedestalPresLock)
        {
            _lastPedestalPresentationId = 0;
            // Rule M：切局/首帧重置时严禁盲清存活的 BoardStatePresentation，仅修剪已销毁引用
            _liveBoardPresentations.RemoveWhere(p => !IsUnityObjectAlive(p));
            _pedestalPresentationIds.Clear();
            _forceCleanedPresentationIds.Clear();
            _cleaningUpPresentationSince.Clear();
        }
        _levelUpExitGraceUntilUnscaled = 0f;
        _loadedEncounterSoGuid = Guid.Empty;
        Interlocked.Increment(ref _encounterSoLoadGen);
        Interlocked.Increment(ref _upperAreaWatchdogSeq);
        lock (_upperAreaTrackLock)
        {
            // 严禁跨局/首帧重置时盲清存活的 EncounterPickerMapController，仅修剪已销毁引用
            _livePickerControllers.RemoveWhere(p => !IsUnityObjectAlive(p));
            _cachedLevelUpVisualCtrlRef = null;
        }
        ResetPendingPedestalCommitTracking();
        _hasLastRecoveredPedestalCardId = false;
        _lastRecoveredPedestalCardId = default;
        _lastRecoveredPedestalAt = -100f;
        _pendingChainedPedestalEncounterId = Guid.Empty;
        _pendingChainedPedestalUntil = 0f;
        _lastPedestalUpgradedCardId = null;
        _pendingDeferredNonPedestalUpgrades.Clear();
        Interlocked.Increment(ref _uiRefreshGeneration);
        Interlocked.Increment(ref _pedestalExitCheckSeq);

        // 4+ 个拖拽/售卖区悬停去重静态字段
        _activeDraggingItem = null;
        _lastPreviewItemId = 0;
        _lastPreviewWorldPos = Vector3.zero;
        _lastPreviewStorageOpen = false;
        _lastPreviewFrame = -100;
        _currentSellZoneHovered = false;
        ResetShowCardHintDedupeCache();

        // P0-2 / P1-2 跨局复位：清空状态对齐重入锁、递增代次取消遗留重试并清空发包前乐观选卡快照
        Interlocked.Increment(ref _stateSyncAppStateReconcileGen);
        Interlocked.Exchange(ref _stateSyncAppStateReconcileInFlight, 0);
        _hasOptimisticSelectEncounter = false;
        _optimisticPrevEncounterId = null;
        _optimisticSelectedTemplateId = Guid.Empty;
        _optimisticSelectedAtRealtime = -999f;

        // 问题 3：强清原生跨局残留静态拖拽锁与选卡动画锁（Data.ResetRunData 经 ClearRunScopedCaches 必达此处）
        ResetVanillaStaticInteractionLocks("ResetPedestalAndDragRunScopedCaches");
    }

    /// <summary>
    /// 问题 3：跨局重进 / Data.ResetRunData / StartRunAppState.OnEnter 时强制复位官方未清理的 4 项静态交互锁：
    /// CardController.IsAnyCardDragging = false、CardController.DraggedCard = null、
    /// EncounterPickerMapController.PickerAnimationComplete = true、EncounterPickerMapController.IsExiting = false。
    /// </summary>
    internal static void ResetVanillaStaticInteractionLocks(string reason)
    {
        try
        {
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            var cardCtrlType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
            if (cardCtrlType != null)
            {
                _ccIsAnyCardDraggingProp ??= cardCtrlType.GetProperty("IsAnyCardDragging", anyStatic);
                _ccIsAnyCardDraggingSetter ??= _ccIsAnyCardDraggingProp?.GetSetMethod(nonPublic: true);
                _ccIsAnyCardDraggingBackingField ??= cardCtrlType.GetField("<IsAnyCardDragging>k__BackingField", anyStatic);

                _ccDraggedCardProp ??= cardCtrlType.GetProperty("DraggedCard", anyStatic);
                _ccDraggedCardSetter ??= _ccDraggedCardProp?.GetSetMethod(nonPublic: true);
                _ccDraggedCardBackingField ??= cardCtrlType.GetField("<DraggedCard>k__BackingField", anyStatic);

                if (_ccIsAnyCardDraggingSetter != null)
                {
                    _ccIsAnyCardDraggingSetter.Invoke(null, new object[] { false });
                }
                else
                {
                    _ccIsAnyCardDraggingBackingField?.SetValue(null, false);
                }

                if (_ccDraggedCardSetter != null)
                {
                    _ccDraggedCardSetter.Invoke(null, new object[] { null });
                }
                else
                {
                    _ccDraggedCardBackingField?.SetValue(null, null);
                }
            }

            var pickerCtrlType = GameInspector.FindTypeSafe(
                "TheBazaar.UI.EncounterPicker.EncounterPickerMapController",
                "EncounterPickerMapController");
            if (pickerCtrlType != null)
            {
                _epmcPickerAnimCompleteProp ??= pickerCtrlType.GetProperty("PickerAnimationComplete", anyStatic);
                _epmcPickerAnimCompleteSetter ??= _epmcPickerAnimCompleteProp?.GetSetMethod(nonPublic: true);
                _epmcPickerAnimCompleteBackingField ??= pickerCtrlType.GetField("<PickerAnimationComplete>k__BackingField", anyStatic);

                _epmcIsExitingProp ??= pickerCtrlType.GetProperty("IsExiting", anyStatic);
                _epmcIsExitingSetter ??= _epmcIsExitingProp?.GetSetMethod(nonPublic: true);
                _epmcIsExitingBackingField ??= pickerCtrlType.GetField("<IsExiting>k__BackingField", anyStatic);

                if (_epmcPickerAnimCompleteSetter != null)
                {
                    _epmcPickerAnimCompleteSetter.Invoke(null, new object[] { true });
                }
                else
                {
                    _epmcPickerAnimCompleteBackingField?.SetValue(null, true);
                }

                if (_epmcIsExitingSetter != null)
                {
                    _epmcIsExitingSetter.Invoke(null, new object[] { false });
                }
                else
                {
                    _epmcIsExitingBackingField?.SetValue(null, false);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch.ResetVanillaStaticInteractionLocks({reason}): {ex.Message}");
        }
    }

    private static void BoardManagerHideBoardButtonsPostfix(object __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            if (!IsInPedestalContext()) return;
            SchedulePedestalNoValidCardExitCheck(__instance, null, "HideBoardButtons", 60, 260);
        }
        catch { }
    }

    private static void SchedulePedestalNoValidCardExitCheck(object boardManager, object pedestalStateObj, string reason, params int[] delaysMs)
    {
        if (delaysMs == null || delaysMs.Length == 0) return;
        try
        {
            int seq = Interlocked.Increment(ref _pedestalExitCheckSeq);
            for (int i = 0; i < delaysMs.Length; i++)
            {
                int delay = delaysMs[i];
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _pedestalExitCheckSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => EnsurePedestalExitButtonWhenNoValidCardsOnMain(seq, boardManager, pedestalStateObj, $"{reason}({delay}ms)"));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    /// <summary>
    /// 问题 3：祭坛预制体不含 NeedBoardButtons 会隐藏默认退出按钮；
    /// 当 PedestalState 中玩家场上与背包均无任何合法可附魔/可作用物品，且 SelectionContextRules.CanExit == true 时，
    /// 仅显式激活并启用 Exit 按钮（保持 Reroll 隐藏），防止玩家彻底卡死在祭坛内。
    /// </summary>
    private static void EnsurePedestalExitButtonWhenNoValidCardsOnMain(int expectedSeq, object boardManager, object pedestalStateObj, string reason)
    {
        try
        {
            if (Volatile.Read(ref _pedestalExitCheckSeq) != expectedSeq) return;

            var curAppState = GameInspector.GetCurrentAppState();
            if (curAppState == null || !string.Equals(curAppState.GetType().Name, "PedestalState", StringComparison.Ordinal))
                return;

            var dataState = GameInspector.GetDataCurrentState();
            if (dataState == null) return;
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState || runState != ERunState.Pedestal)
                return;

            var rules = GameInspector.GetMember(dataState, "SelectionContextRules");
            bool canExit = rules == null || (GameInspector.GetMember(rules, "CanExit") is bool ce && ce);
            if (!canExit) return;

            if (HasAnyValidPedestalCard(pedestalStateObj ?? curAppState, out bool templateReady))
                return;
            if (!templateReady)
                return;

            var bm = IsUnityObjectAlive(boardManager) ? boardManager : GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;

            _bmDefaultMerchantButtonsField ??= bm.GetType().GetField("defaultMerchantBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var merchantButtons = _bmDefaultMerchantButtonsField?.GetValue(bm);
            if (!IsUnityObjectAlive(merchantButtons)) return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var mbType = merchantButtons.GetType();
            _bbmToggleRerollMethod ??= mbType.GetMethod("ToggleRerollButton", anyInst, null, new[] { typeof(bool) }, null);
            _bbmToggleExitMethod ??= mbType.GetMethod("ToggleExitButton", anyInst, null, new[] { typeof(bool) }, null);
            _bbmEnableExitMethod ??= mbType.GetMethod("EnableExitButton", anyInst, null, new[] { typeof(bool) }, null);
            _bbmExitProp ??= mbType.GetProperty("Exit", anyInst);

            var exitBtn = _bbmExitProp?.GetValue(merchantButtons);
            bool alreadyVisible = exitBtn is Component exitComp && exitComp != null
                && exitComp.gameObject != null && exitComp.gameObject.activeInHierarchy;

            _bbmToggleRerollMethod?.Invoke(merchantButtons, new object[] { false });
            _bbmToggleExitMethod?.Invoke(merchantButtons, new object[] { true });
            _bbmEnableExitMethod?.Invoke(merchantButtons, new object[] { true });

            if (IsUnityObjectAlive(exitBtn))
            {
                _exitBtnShowMethod ??= exitBtn.GetType().GetMethod("Show", anyInst, null, Type.EmptyTypes, null);
                _exitBtnShowMethod?.Invoke(exitBtn, null);
            }

            if (!alreadyVisible)
            {
                int cnt = Interlocked.Increment(ref _pedestalExitFallbackShownCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[PedestalExit]: 检测到 PedestalState 无合法可作用卡牌且 CanExit=true (reason={reason}, count={cnt})，已兜底显示并启用 Exit 按钮");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsurePedestalExitButtonWhenNoValidCardsOnMain: " + ex.Message);
        }
    }

    private static bool HasAnyValidPedestalCard(object pedestalStateObj, out bool templateReady)
    {
        templateReady = true;
        var run = GameInspector.GetDataRun();
        var playerObj = run != null ? GameInspector.GetMember(run, "Player") : null;
        if (playerObj == null) return false;

        var items = new List<object>();
        var seenIds = new HashSet<InstanceId>();

        void TryAddPlayerItem(object cardObj)
        {
            if (cardObj is not ICard ic || ic.Type != ECardType.Item) return;
            if (!ReferenceEquals(ic.Owner, playerObj)) return;
            var id = ic.GetInstanceId();
            if (!EqualityComparer<InstanceId>.Default.Equals(id, default) && !seenIds.Add(id)) return;
            items.Add(cardObj);
        }

        if (playerObj is IPlayer iPlayer)
        {
            var handItems = iPlayer.Hand?.GetItems();
            if (handItems != null)
            {
                for (int i = 0; i < handItems.Count; i++) TryAddPlayerItem(handItems[i]);
            }
            var stashItems = iPlayer.Stash?.GetItems();
            if (stashItems != null)
            {
                for (int i = 0; i < stashItems.Count; i++) TryAddPlayerItem(stashItems[i]);
            }
        }

        var entities = GameInspector.GetDataEntities();
        if (entities != null)
        {
            foreach (DictionaryEntry kv in entities)
            {
                if (kv.Value is ICard ic
                    && ic.Type == ECardType.Item
                    && ReferenceEquals(ic.Owner, playerObj)
                    && ic.Section is EInventorySection.Hand or EInventorySection.Stash)
                {
                    TryAddPlayerItem(kv.Value);
                }
            }
        }

        if (items.Count == 0)
            return false;

        var pedTpl = ResolveActivePedestalTemplate(null, pedestalStateObj);
        if (pedTpl == null)
        {
            // 若玩家手牌/背包非空但祭坛模板尚未就绪，暂不误判为无合法卡，交由后续延迟复核判定
            templateReady = false;
            return false;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (pedTpl.SelectionCriteria != null && !EvaluatePedestalSelectionCriteria(pedTpl, item))
                continue;

            if (pedTpl.Behavior is TPedestalBehaviorUpgrade)
            {
                if (!IsUpgradeablePlayerItem(item))
                    continue;
            }
            else if (pedTpl.Behavior is TPedestalBehaviorEnchant enchBeh)
            {
                if (GameInspector.GetMember(item, "Template") is TCardItem itemTpl
                    && !itemTpl.TryGetEnchantmentTemplate(enchBeh.Enchantment, out _))
                {
                    continue;
                }
                if (GameInspector.GetMember(item, "Enchantment") is EEnchantmentType curEnch
                    && curEnch == enchBeh.Enchantment)
                {
                    continue;
                }
                // 多附魔同步检查：若副槽已持有该附魔则不可重复附魔，与服务端 RunEngine.TryPickPedestalEnchantment 同口径
                if (item is ICard icEnch
                    && global::BazaarLauncher.Core.ModContentSyncClient.HasAnyMultiEnchantments
                    && global::BazaarLauncher.Core.ModContentSyncClient.TryGetMultiEnchantment(icEnch.GetInstanceId().ToString(), out var meEnch)
                    && meEnch?.All != null)
                {
                    string targetName = enchBeh.Enchantment.ToString();
                    bool hasInExtra = false;
                    for (int ei = 0; ei < meEnch.All.Length; ei++)
                    {
                        if (string.Equals(meEnch.All[ei], targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            hasInExtra = true;
                            break;
                        }
                    }
                    if (hasInExtra)
                        continue;
                }
            }
            else if (pedTpl.Behavior is TPedestalBehaviorEnchantRandom randBeh)
            {
                if (GameInspector.GetMember(item, "Template") is TCardItem itemTpl)
                {
                    EEnchantmentType? curRandEnch = GameInspector.GetMember(item, "Enchantment") is EEnchantmentType curEnchVal
                        ? curEnchVal
                        : (EEnchantmentType?)null;
                    string itemInstId = item is ICard icRand ? icRand.GetInstanceId().ToString() : null;
                    if (!HasRemainingRandomPedestalEnchantment(itemTpl, randBeh, curRandEnch, itemInstId))
                        continue;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// 与服务端 RunEngine.TryPickPedestalEnchantment 100% 同口径的随机附魔台座（艺术家等）准入判定：
    /// - 单附魔模式（CurrentMaxEnchantmentSlots &lt;= 1）：严格与 behavior.Enchantments 随机池取交集（排除已拥有附魔）；
    /// - 多附魔模式（CurrentMaxEnchantmentSlots &gt; 1）：优先检查随机池，池满时与服务端同步顺延至模板全部合法附魔（含第 13 种 Golden），
    ///   仅当全部 13/13 合法附魔已集齐才判为无可追加附魔，彻底杜绝 12/13 拖卡卡死或 13/13 误放行。
    /// </summary>
    internal static bool HasRemainingRandomPedestalEnchantment(
        TCardItem itemTpl,
        TPedestalBehaviorEnchantRandom randBeh,
        EEnchantmentType? currentEnchantment,
        string instanceId)
    {
        if (itemTpl == null || itemTpl.Enchantments == null || itemTpl.Enchantments.Count == 0)
            return false;

        string[] ownedExtras = null;
        if (!string.IsNullOrEmpty(instanceId)
            && global::BazaarLauncher.Core.ModContentSyncClient.HasAnyMultiEnchantments
            && global::BazaarLauncher.Core.ModContentSyncClient.TryGetMultiEnchantment(instanceId, out var meRand)
            && meRand?.All != null
            && meRand.All.Length > 0)
        {
            ownedExtras = meRand.All;
        }

        bool IsOwned(EEnchantmentType candidate)
        {
            if (currentEnchantment.HasValue && currentEnchantment.Value == candidate)
                return true;
            if (ownedExtras != null)
            {
                string candName = candidate.ToString();
                for (int i = 0; i < ownedExtras.Length; i++)
                {
                    if (string.Equals(ownedExtras[i], candName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        bool hasWeightedPool = randBeh?.Enchantments != null && randBeh.Enchantments.Count > 0;
        if (hasWeightedPool)
        {
            foreach (var entry in randBeh.Enchantments)
            {
                if (entry == null) continue;
                if (itemTpl.Enchantments.ContainsKey(entry.Enchantment) && !IsOwned(entry.Enchantment))
                    return true;
            }
        }

        bool isMultiEnchantMode = global::BazaarLauncher.Core.ModContentSyncClient.CurrentMaxEnchantmentSlots > 1
            || (ownedExtras != null && ownedExtras.Length > 1);
        if (hasWeightedPool && !isMultiEnchantMode)
        {
            // 单附魔模式下严格以台座随机池为准，池内无剩余可用附魔即拒附
            return false;
        }

        // 多附魔模式（或未配置显式权重池的随机附魔台座）：顺延检查模板全部合法附魔（含第 13 种 Golden）
        foreach (var ek in itemTpl.Enchantments.Keys)
        {
            if (!IsOwned(ek))
                return true;
        }

        return false;
    }

    internal static bool HasOwnedEnchantment(EEnchantmentType targetEnchantment, EEnchantmentType? currentEnchantment, string instanceId)
    {
        if (currentEnchantment.HasValue && currentEnchantment.Value == targetEnchantment)
            return true;

        if (!string.IsNullOrEmpty(instanceId)
            && global::BazaarLauncher.Core.ModContentSyncClient.HasAnyMultiEnchantments
            && global::BazaarLauncher.Core.ModContentSyncClient.TryGetMultiEnchantment(instanceId, out var me)
            && me?.All != null)
        {
            string targetName = targetEnchantment.ToString();
            for (int i = 0; i < me.All.Length; i++)
            {
                if (string.Equals(me.All[i], targetName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static void SweepOrphanPedestalPresentationsInScene(object validKeepPres, bool forceBypassThrottle = false)
    {
        try
        {
            if (_bspType == null) return;

            bool isBoardTransitioning = IsBoardTransitioning();
            // P1-27：切板过场期间非强制扫描直接避让；强制扫描模式下仍仅清理明确具备祭坛特征或已登记祭坛的孤儿实例，绝不触碰切板演出实例
            if (isBoardTransitioning && !forceBypassThrottle)
                return;

            // 性能优化：彻底消除全场景 UnityEngine.Object.FindObjectsByType(..., FindObjectsInactive.Include) 扫描，
            // 改由 BoardStatePresentation.Initialize/OnDestroy 维护的存活登记集合 _liveBoardPresentations 直接 O(K) 巡检（K 通常为 0~2）
            _liveBoardPresScratch.Clear();
            bool hasTrackedPedestals;
            lock (_pedestalPresLock)
            {
                hasTrackedPedestals = _pedestalPresentationIds.Count > 0;
                if (_liveBoardPresentations.Count == 0 && !hasTrackedPedestals)
                {
                    return;
                }
                foreach (var comp in _liveBoardPresentations)
                {
                    _liveBoardPresScratch.Add(comp);
                }
            }

            bool inHardNonPres = IsHardNonPresentationState(out _);
            bool inCombatOrReplay = IsCombatOrReplayState();

            if (!hasTrackedPedestals && !forceBypassThrottle && !_everEnteredPedestalInRun && !inHardNonPres)
            {
                _liveBoardPresScratch.Clear();
                return;
            }

            float now = Time.unscaledTime;
            if (!forceBypassThrottle && validKeepPres == null && now - _lastOrphanPedestalSweepTime < 0.35f)
            {
                _liveBoardPresScratch.Clear();
                return;
            }
            _lastOrphanPedestalSweepTime = now;

            int keepId = validKeepPres is Component keepComp && keepComp != null ? keepComp.GetInstanceID() : 0;
            bool inPedestalCtx = IsInPedestalContext();
            for (int i = 0; i < _liveBoardPresScratch.Count; i++)
            {
                var comp = _liveBoardPresScratch[i];
                if (comp == null)
                {
                    lock (_pedestalPresLock) { _liveBoardPresentations.Remove(comp); }
                    continue;
                }
                int id = comp.GetInstanceID();
                if (id == 0) continue;
                if (keepId != 0 && id == keepId) continue;

                // 保护切板过场正在运行的 BoardTransition 临时呈现，但切板结束后的残留照常清扫
                bool isBoardTransPres = HasBoardTransitionFeature(comp);
                if (isBoardTransitioning && isBoardTransPres) continue;

                // P1-42：非进战急清下，正在走原生 CleanUp() + 1.8s 看门狗优雅退出的实例不提前强拆
                if (!inCombatOrReplay && IsPresentationCleaningUp(id)) continue;

                bool isTracked = IsTrackedPedestalPresentationId(id);
                bool hasPedestalFeat = !inPedestalCtx && HasPedestalFeature(comp);
                bool staleInNonPres = !inPedestalCtx && inHardNonPres && (!isBoardTransPres || !isBoardTransitioning);
                if (isTracked || staleInNonPres || (forceBypassThrottle && hasPedestalFeat))
                {
                    if (ShortCircuitAndDestroyPresentation(comp))
                    {
                        Interlocked.Increment(ref _pedestalPresentationCleanedCount);
                    }
                }
            }
            _liveBoardPresScratch.Clear();
        }
        catch { }
    }

    private static bool IsTrackedPedestalPresentationId(int instanceId)
    {
        if (instanceId == 0) return false;
        lock (_pedestalPresLock)
        {
            return _pedestalPresentationIds.Contains(instanceId);
        }
    }

    private static bool IsInPedestalContext()
    {
        if (IsInPedestalRunState()) return true;
        var appState = GameInspector.GetCurrentAppState();
        if (appState != null && string.Equals(appState.GetType().Name, "PedestalState", StringComparison.Ordinal))
            return true;
        return IsCurrentEncounterPedestal();
    }

    private static bool HasActiveCurrentEncounterId()
    {
        return GameInspector.GetDataCurrentEncounterIdGuid() != Guid.Empty;
    }

    private static void ClearStaleBoardManagerEncounterAssetSo(object boardManager, string reason = null)
    {
        if (boardManager == null || _bmEncounterAssetSoField == null) return;
        try
        {
            _loadedEncounterSoGuid = Guid.Empty;
            if (_bmEncounterAssetSoField.GetValue(boardManager) != null)
            {
                _bmEncounterAssetSoField.SetValue(boardManager, null);
                int cnt = Interlocked.Increment(ref _staleEncounterSoClearedCount);
                if (cnt == 1 || cnt <= 5 || cnt % 20 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[Bug2]: 已清空陈旧 BoardManager._encounterAssetDataSO (reason={reason ?? "?"}, count={cnt})");
                }
            }
        }
        catch { }
    }

    private static void InvalidatePresentationLoads(object boardManager)
    {
        if (boardManager == null) return;
        try
        {
            if (_bmInvalidateLoadRequestsMethod != null)
            {
                _bmInvalidateLoadRequestsMethod.Invoke(boardManager, null);
            }
            else
            {
                BumpBoardStatePresentationLoadVersion(boardManager);
            }
        }
        catch { }
    }

    private static bool IsHardNonPresentationStateName(string appStateName)
    {
        return appStateName is "CombatState"
            or "PVPCombatState"
            or "ReplayState"
            or "ChoiceState"
            or "TournamentPvpChoiceState"
            or "LevelUpState"
            or "EndRunVictoryState"
            or "EndRunDefeatState";
    }

    private static bool IsHardNonPresentationRunState()
    {
        var dataState = GameInspector.GetDataCurrentState();
        if (GameInspector.GetMember(dataState, "StateName") is ERunState rs)
        {
            return rs is ERunState.Combat
                or ERunState.PVPCombat
                or ERunState.Choice
                or ERunState.TournamentPvpChoice
                or ERunState.TournamentWaitingRoom
                or ERunState.LevelUp
                or ERunState.EndRunVictory
                or ERunState.EndRunDefeat
                or ERunState.Shutdown;
        }
        return false;
    }

    /// <summary>
    /// B012/B015：识别 GameSimHandler 切态过渡窗口（Data.CurrentState.StateName 已更新为 Pedestal/Encounter 且已写入合法非战斗 EncounterId，
    /// 但随后一步 AppState.SetState(toState) 尚未执行，导致 AppState.CurrentState 暂时滞留在 ChoiceState / LevelUpState / TournamentPvpChoiceState）。
    /// 此窗口内绝不可把刚加载的祭坛/事件 SO 当作旧残留清空。
    /// </summary>
    private static bool IsAppStateTransitioningIntoActivePresentation(string appStateName)
    {
        if (appStateName is not ("ChoiceState" or "TournamentPvpChoiceState" or "LevelUpState"))
            return false;

        var dataState = GameInspector.GetDataCurrentState();
        if (GameInspector.GetMember(dataState, "StateName") is not ERunState rs)
            return false;
        if (rs != ERunState.Pedestal && rs != ERunState.Encounter)
            return false;

        Guid curEncGuid = GameInspector.GetDataCurrentEncounterIdGuid();
        if (curEncGuid == Guid.Empty)
            return false;

        var cardTpl = GameInspector.GetDataCardById(curEncGuid);
        if (cardTpl != null && GameInspector.GetMember(cardTpl, "Type") is ECardType ct
            && (ct == ECardType.CombatEncounter || ct == ECardType.PvpEncounter))
        {
            return false;
        }
        return true;
    }

    private static bool IsHardNonPresentationState(out string stateName)
    {
        var appState = GameInspector.GetCurrentAppState();
        stateName = appState?.GetType().Name ?? "";
        if (IsHardNonPresentationRunState())
        {
            var dataState = GameInspector.GetDataCurrentState();
            stateName = GameInspector.GetMember(dataState, "StateName")?.ToString() ?? stateName;
            return true;
        }
        if (IsHardNonPresentationStateName(stateName))
        {
            if (IsAppStateTransitioningIntoActivePresentation(stateName))
                return false;
            return true;
        }
        return false;
    }

    private static void ScheduleMissingPedestalPresentationSelfHeal(object boardManager, Guid expectedEncounterGuid)
    {
        if (!IsUnityObjectAlive(boardManager) || expectedEncounterGuid == Guid.Empty) return;
        if (_bmTryLoadCurrentEncounterSoMethod == null || _bmDetermineBoardStatePresMethod == null) return;
        int gen = Interlocked.Increment(ref _pedestalMissingSoSelfHealGen);
        _ = RunMissingPedestalPresentationSelfHealAsync(boardManager, expectedEncounterGuid, gen);
    }

    private static async Task RunMissingPedestalPresentationSelfHealAsync(object boardManager, Guid expectedEncounterGuid, int gen)
    {
        try
        {
            await Task.Delay(120);
            var tcs = new TaskCompletionSource<bool>();
            PostToMainThread(() =>
            {
                try
                {
                    if (gen != Volatile.Read(ref _pedestalMissingSoSelfHealGen)
                        || !IsUnityObjectAlive(boardManager)
                        || !IsInPedestalContext()
                        || GameInspector.GetDataCurrentEncounterIdGuid() != expectedEncounterGuid
                        || IsUnityObjectAlive(GetBoardStatePresentationObj(boardManager))
                        || (_bmIsBoardStatePresLoadingProp?.GetValue(boardManager) is bool lb && lb))
                    {
                        tcs.TrySetResult(false);
                        return;
                    }
                    int count = Interlocked.Increment(ref _pedestalMissingSoSelfHealCount);
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"CompatAuditPatch[B012/B015]: 检测到进入 PedestalState 后 _encounterAssetDataSO 缺失，触发自愈补载 (enc={expectedEncounterGuid}, count={count})");
                    tcs.TrySetResult(true);
                }
                catch
                {
                    tcs.TrySetResult(false);
                }
            });

            if (!await tcs.Task) return;

            var loadTcs = new TaskCompletionSource<Task>();
            PostToMainThread(() =>
            {
                try
                {
                    if (gen != Volatile.Read(ref _pedestalMissingSoSelfHealGen) || !IsUnityObjectAlive(boardManager))
                    {
                        loadTcs.TrySetResult(null);
                        return;
                    }
                    loadTcs.TrySetResult(_bmTryLoadCurrentEncounterSoMethod.Invoke(boardManager, null) as Task);
                }
                catch
                {
                    loadTcs.TrySetResult(null);
                }
            });

            var loadTask = await loadTcs.Task;
            if (loadTask != null)
            {
                await loadTask;
            }

            PostToMainThread(() =>
            {
                try
                {
                    if (gen != Volatile.Read(ref _pedestalMissingSoSelfHealGen)
                        || !IsUnityObjectAlive(boardManager)
                        || !IsInPedestalContext()
                        || GameInspector.GetDataCurrentEncounterIdGuid() != expectedEncounterGuid
                        || IsUnityObjectAlive(GetBoardStatePresentationObj(boardManager))
                        || (_bmIsBoardStatePresLoadingProp?.GetValue(boardManager) is bool lb && lb))
                    {
                        return;
                    }
                    if (_bmEncounterAssetSoField?.GetValue(boardManager) is UnityEngine.Object soObj && soObj != null)
                    {
                        _ = _bmDetermineBoardStatePresMethod.Invoke(boardManager, null) as Task;
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    /// <summary>
    /// B013 纵深兜底：当真正发生 NetMessageGameStateSync / 重连时，GameStateHandler.SyncItems 以 playRevealAnimation=false 重建 RewardController
    /// 会跳过 PlaySpawnAnimation/OnSpawnComplete（导致糖果球等 EncounterStep 无价格标、IsCardVisible=false 无法点击），同时 ResetTransientBoardPresentation 可能隐藏按钮。
    /// 此处在 ReconcilePresentationAfterStateSyncAsync 收尾后统一补齐可见性、价格标与退出键可点态。
    /// </summary>
    private static void RecoverRewardsAndButtonsAfterStateSyncOnMain(object boardManager)
    {
        if (boardManager is not BoardManager bm || !IsUnityObjectAlive(bm)) return;
        try
        {
            var lookup = TheBazaar.Data.CardAndSkillLookup;
            var ctrlDict = lookup?.CardControllerDictionary;
            if (ctrlDict != null && ctrlDict.Count > 0)
            {
                List<RewardController> rewardsToHeal = null;
                foreach (var kv in ctrlDict)
                {
                    if (kv.Value is RewardController rc
                        && IsUnityObjectAlive(rc)
                        && rc.isActiveAndEnabled
                        && rc.CardData != null
                        && rc.boardSection == BazaarBattleService.Models.BazaarBoard.ESections.Opponent
                        && !IsCardPendingRemoval(rc))
                    {
                        rewardsToHeal ??= new List<RewardController>(4);
                        rewardsToHeal.Add(rc);
                    }
                }

                if (rewardsToHeal != null)
                {
                    int healed = 0;
                    for (int i = 0; i < rewardsToHeal.Count; i++)
                    {
                        if (EnsureRewardControllerVisibleAfterSync(bm, rewardsToHeal[i]))
                        {
                            healed++;
                        }
                    }
                    if (healed > 0)
                    {
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"CompatAuditPatch[B013]: GameStateSync 后已补齐 {healed} 个 RewardController 的可见性、价格标与点击态");
                    }
                }
            }

            // 仅在普通 Encounter（无全接管自定义 BoardStatePresentation）下确保商店/事件按钮与 Exit 按钮状态同步
            var curState = TheBazaar.Data.CurrentState;
            if (curState != null
                && curState.StateName == ERunState.Encounter
                && !IsUnityObjectAlive(GetBoardStatePresentationObj(bm)))
            {
                var rules = GameInspector.GetMember(curState, "SelectionContextRules");
                bool canExit = rules == null || (GameInspector.GetMember(rules, "CanExit") is bool ce && ce);
                _bmDefaultMerchantButtonsField ??= bm.GetType().GetField("defaultMerchantBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                var merchantButtons = _bmDefaultMerchantButtonsField?.GetValue(bm);
                if (IsUnityObjectAlive(merchantButtons))
                {
                    var mbType = merchantButtons.GetType();
                    _bbmShowButtonsMethod ??= mbType.GetMethod("ShowButtons", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    _bbmEnableExitMethod ??= mbType.GetMethod("EnableExitButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                    if (canExit && !IsBoardButtonsManagerVisiblyActive(merchantButtons))
                    {
                        _bbmShowButtonsMethod?.Invoke(merchantButtons, null);
                    }
                    _bbmEnableExitMethod?.Invoke(merchantButtons, new object[] { canExit });
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RecoverRewardsAndButtonsAfterStateSyncOnMain: " + ex.Message);
        }
    }

    private static bool IsBoardButtonsManagerVisiblyActive(object buttonsManager)
    {
        if (!IsUnityObjectAlive(buttonsManager)) return false;
        try
        {
            if (buttonsManager is Component comp && comp.gameObject != null && !comp.gameObject.activeInHierarchy)
                return false;
            var mbType = buttonsManager.GetType();
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _bbmExitProp ??= mbType.GetProperty("Exit", anyInst);
            _bbmRerollProp ??= mbType.GetProperty("Reroll", anyInst);
            var exitBtn = _bbmExitProp?.GetValue(buttonsManager) as Component;
            if (exitBtn != null && exitBtn.gameObject != null && exitBtn.gameObject.activeInHierarchy)
                return true;
            var rerollBtn = _bbmRerollProp?.GetValue(buttonsManager) as Component;
            if (rerollBtn != null && rerollBtn.gameObject != null && rerollBtn.gameObject.activeInHierarchy)
                return true;
        }
        catch { }
        return false;
    }

    private static bool IsBoardButtonsManagerBothButtonsActive(object buttonsManager)
    {
        if (!IsUnityObjectAlive(buttonsManager)) return false;
        try
        {
            if (buttonsManager is Component comp && comp.gameObject != null && !comp.gameObject.activeInHierarchy)
                return false;
            var mbType = buttonsManager.GetType();
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _bbmExitProp ??= mbType.GetProperty("Exit", anyInst);
            _bbmRerollProp ??= mbType.GetProperty("Reroll", anyInst);
            var exitBtn = _bbmExitProp?.GetValue(buttonsManager) as Component;
            var rerollBtn = _bbmRerollProp?.GetValue(buttonsManager) as Component;
            return exitBtn != null && exitBtn.gameObject != null && exitBtn.gameObject.activeInHierarchy
                && rerollBtn != null && rerollBtn.gameObject != null && rerollBtn.gameObject.activeInHierarchy;
        }
        catch { }
        return false;
    }

    private static bool IsCombatOrReplayState()
    {
        var appState = GameInspector.GetCurrentAppState();
        string appName = appState?.GetType().Name ?? "";
        if (appName is "CombatState" or "PVPCombatState" or "ReplayState")
            return true;
        var dataState = GameInspector.GetDataCurrentState();
        return GameInspector.GetMember(dataState, "StateName") is ERunState rs
            && (rs == ERunState.Combat || rs == ERunState.PVPCombat);
    }

    private static bool HasBoardTransitionFeature(object presObj)
    {
        if (presObj == null || (presObj is UnityEngine.Object uo && uo == null)) return false;
        try
        {
            if (_bspHasFeatureMethod != null && _boardTransitionFeatureValue != null)
            {
                return _bspHasFeatureMethod.Invoke(presObj, new[] { _boardTransitionFeatureValue }) is bool hasFeat && hasFeat;
            }
        }
        catch { }
        return false;
    }

    private static bool HasCurrentEncounterAssetPedestalFeature(object boardManager)
    {
        if (boardManager == null || _bmHasPresFeatureMethod == null || _pedestalFeatureValues.Count == 0)
            return false;
        try
        {
            if (_bmEncounterAssetSoField?.GetValue(boardManager) == null)
                return false;
            for (int i = 0; i < _pedestalFeatureValues.Count; i++)
            {
                if (_bmHasPresFeatureMethod.Invoke(boardManager, new[] { _pedestalFeatureValues[i] }) is bool hasFeat && hasFeat)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsEncounterAssetSoMismatchedWithCurrentEncounter(object boardManager)
    {
        if (boardManager == null || _bmEncounterAssetSoField == null) return false;
        try
        {
            var curSo = _bmEncounterAssetSoField.GetValue(boardManager);
            if (curSo == null || (curSo is UnityEngine.Object suo && suo == null))
                return false;

            Guid curEncGuid = GameInspector.GetDataCurrentEncounterIdGuid();
            if (curEncGuid == Guid.Empty)
                return true;

            if (_loadedEncounterSoGuid != Guid.Empty && _loadedEncounterSoGuid != curEncGuid)
                return true;

            // 若当前 Encounter 模板类型本身为 CombatEncounter/PvpEncounter，绝不允许加载祭坛或残留 SO
            var cardTpl = GameInspector.GetDataCardById(curEncGuid);
            if (cardTpl != null && GameInspector.GetMember(cardTpl, "Type") is ECardType ct
                && (ct == ECardType.CombatEncounter || ct == ECardType.PvpEncounter))
            {
                return HasCurrentEncounterAssetPedestalFeature(boardManager);
            }
        }
        catch { }
        return false;
    }

    private static void TryLoadCurrentEncounterSoPrefix(object __instance, out (int Gen, Guid ExpectedGuid) __state)
    {
        int gen = Interlocked.Increment(ref _encounterSoLoadGen);
        Guid curGuid = GameInspector.GetDataCurrentEncounterIdGuid();
        __state = (gen, curGuid);
        _loadedEncounterSoGuid = Guid.Empty;
        try
        {
            if (curGuid == Guid.Empty || IsHardNonPresentationState(out _))
            {
                InvalidatePresentationLoads(__instance);
            }
        }
        catch { }
    }

    private static void TryLoadCurrentEncounterSoPostfix(object __instance, (int Gen, Guid ExpectedGuid) __state, ref Task __result)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            if (__result == null || __result.IsCompleted)
            {
                ValidateLoadedEncounterSoOnMain(__instance, __state.Gen, __state.ExpectedGuid);
                return;
            }
            __result = WrapTryLoadCurrentEncounterSoTask(__result, __instance, __state.Gen, __state.ExpectedGuid);
        }
        catch { }
    }

    private static async Task WrapTryLoadCurrentEncounterSoTask(Task inner, object boardManager, int gen, Guid expectedGuid)
    {
        try
        {
            await inner;
        }
        finally
        {
            PostToMainThread(() => ValidateLoadedEncounterSoOnMain(boardManager, gen, expectedGuid));
        }
    }

    private static void ValidateLoadedEncounterSoOnMain(object boardManager, int gen, Guid expectedGuid)
    {
        try
        {
            if (boardManager == null || (boardManager is UnityEngine.Object uo && uo == null) || _bmEncounterAssetSoField == null)
                return;

            var curSo = _bmEncounterAssetSoField.GetValue(boardManager);
            if (curSo == null || (curSo is UnityEngine.Object suo && suo == null))
            {
                if (gen == Volatile.Read(ref _encounterSoLoadGen))
                    _loadedEncounterSoGuid = Guid.Empty;
                return;
            }

            Guid nowGuid = GameInspector.GetDataCurrentEncounterIdGuid();
            bool superseded = gen != Volatile.Read(ref _encounterSoLoadGen);
            bool guidChanged = expectedGuid == Guid.Empty || nowGuid != expectedGuid;
            bool forbidden = IsHardNonPresentationState(out _) || (!IsInPedestalContext() && HasCurrentEncounterAssetPedestalFeature(boardManager));

            if (superseded || guidChanged || forbidden)
            {
                ClearStaleBoardManagerEncounterAssetSo(boardManager,
                    $"TryLoadCurrentEncounterSO:StaleCallback(superseded={superseded},guidChanged={guidChanged},forbidden={forbidden})");
                InvalidatePresentationLoads(boardManager);
                return;
            }

            _loadedEncounterSoGuid = expectedGuid;
        }
        catch { }
    }

    private static void ShouldLoadBoardStatePresentationPostfix(object __instance, ref bool __result)
    {
        if (!__result || __instance == null) return;
        try
        {
            if (IsHardNonPresentationState(out _)
                || IsEncounterAssetSoMismatchedWithCurrentEncounter(__instance)
                || (!IsInPedestalContext() && HasCurrentEncounterAssetPedestalFeature(__instance)))
            {
                __result = false;
            }
        }
        catch { }
    }

    private static void ClearBoardTriggerShowPresentationGuardPrefix()
    {
        try
        {
            // Bug 2（触类旁通）：原版 ClearBoardTriggerComponent.Show 仅检查 BoardStatePresentation != null，
            // 若在途加载尚未落地（IsBoardStatePresentationLoading == true && BoardStatePresentation == null）会漏掉取消，导致稍后旧祭坛冒出！
            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;
            bool isLoading = _bmIsBoardStatePresLoadingProp?.GetValue(bm) is bool lb && lb;
            var curPres = GetBoardStatePresentationObj(bm);
            if (isLoading && curPres == null && !IsInPedestalContext())
            {
                InvalidatePresentationLoads(bm);
                _bmPresRefField?.SetValue(bm, null);
                if (!HasActiveCurrentEncounterId() || IsHardNonPresentationState(out _) || HasCurrentEncounterAssetPedestalFeature(bm))
                {
                    ClearStaleBoardManagerEncounterAssetSo(bm, "ClearBoardTriggerComponent.Show:LoadingGuard");
                }
            }
        }
        catch { }
    }

    // ── Bug 2 触类旁通：屏幕上半区域遮挡物系统性自愈（地图沙尘 / 升级横幅 / PvP 遮罩 / 战斗态旧商户按钮 / 进战自动收包）──

    private static void PatchUpperAreaOverlayGuards(SafeHarmonyPatcher patcher)
    {
        try
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            var pickerType = GameInspector.FindTypeSafe("TheBazaar.UI.EncounterPicker.EncounterPickerMapController", "EncounterPickerMapController");
            if (pickerType != null)
            {
                _epmcVfxRootField = pickerType.GetField("vfxRoot", anyInst);
                _epmcPlayableField = pickerType.GetField("playable", anyInst);

                var showM = AccessTools.Method(pickerType, "Show", Type.EmptyTypes);
                if (showM != null && patcher.TryPatchMethod(
                    showM,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(EncounterPickerTrackPostfix)),
                    optional: true,
                    label: "UpperArea.EncounterPickerMapController.Show"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var destroyM = AccessTools.Method(pickerType, "OnDestroy", Type.EmptyTypes);
                if (destroyM != null && patcher.TryPatchMethod(
                    destroyM,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(EncounterPickerOnDestroyPostfix)),
                    optional: true,
                    label: "UpperArea.EncounterPickerMapController.OnDestroy"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            var lvlType = GameInspector.FindTypeSafe("TheBazaar.LevelUpVisualController", "LevelUpVisualController");
            if (lvlType != null)
            {
                _lvlVisMainObjectField = lvlType.GetField("MainLevelUpObject", anyInst);
                _lvlVisHealthBarObjectField = lvlType.GetField("HealthBarLevelUpObject", anyInst);
                _lvlVisShouldLoopField = lvlType.GetField("shouldLoop", anyInst);
                _lvlVisTimelineField = lvlType.GetField("LevelUpTimeline", anyInst);
                _lvlVisResetMethod = AccessTools.Method(lvlType, "ResetLevelUpVisuals", Type.EmptyTypes);

                var startM = AccessTools.Method(lvlType, "Start", Type.EmptyTypes);
                if (startM != null && patcher.TryPatchMethod(
                    startM,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpVisualTrackPostfix)),
                    optional: true,
                    label: "UpperArea.LevelUpVisualController.Start"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var startLvlM = AccessTools.Method(lvlType, "StartLevelUp", Type.EmptyTypes);
                if (startLvlM != null && patcher.TryPatchMethod(
                    startLvlM,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpVisualStartLevelUpGuardPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LevelUpVisualTrackPostfix)),
                    prefixPriority: Priority.High,
                    optional: true,
                    label: "UpperArea.LevelUpVisualController.StartLevelUp.Track"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            var tiType = GameInspector.FindTypeSafe("TheBazaar.SequenceFramework.VisualSequences.TransitionInComponent", "TransitionInComponent");
            if (tiType != null)
            {
                _tiEncounterPickerModelField = tiType.GetField("_encounterPickerDataModel", anyInst);
                _tiAltEncounterPickerModelField = tiType.GetField("_alternateEncounterPickerDataModel", anyInst);
            }

            var sotType = GameInspector.FindTypeSafe("SearchOpponentTransition", "TheBazaar.SearchOpponentTransition");
            if (sotType != null)
            {
                _sotSingletonInstanceProp = sotType.GetProperty("Instance", anyStatic | BindingFlags.FlattenHierarchy);
                _sotIsInTransitionProp = sotType.GetProperty("IsInTransition", anyStatic);
                _sotSceneRootField = sotType.GetField("_sceneRoot", anyInst);
                _sotHideScreenImmediateMethod = AccessTools.Method(sotType, "HideScreenImmediate", Type.EmptyTypes);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchUpperAreaOverlayGuards: " + ex.Message);
        }
    }

    private static void EncounterPickerTrackPostfix(object __instance)
    {
        if (__instance is not Component comp || comp == null) return;
        lock (_upperAreaTrackLock)
        {
            if (_livePickerControllers.Count > 16) _livePickerControllers.RemoveWhere(p => !IsUnityObjectAlive(p));
            _livePickerControllers.Add(comp);
        }
    }

    private static void EncounterPickerOnDestroyPostfix(object __instance)
    {
        if (__instance is not Component comp) return;
        lock (_upperAreaTrackLock)
        {
            _livePickerControllers.Remove(comp);
        }
    }

    private static void LevelUpVisualTrackPostfix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance)) return;
        lock (_upperAreaTrackLock)
        {
            _cachedLevelUpVisualCtrlRef = new WeakReference<object>(__instance);
        }
    }

    internal static bool ShouldAllowLevelUpVisualStart(string appStateName, ERunState? dataRunState)
    {
        if (string.Equals(appStateName, "LevelUpState", StringComparison.Ordinal))
            return true;
        if (dataRunState.HasValue && dataRunState.Value == ERunState.LevelUp)
            return true;
        return false;
    }

    private static bool IsInLevelUpStateForVisuals()
    {
        var appState = GameInspector.GetCurrentAppState();
        string appName = appState?.GetType().Name;
        var dataState = GameInspector.GetDataCurrentState();
        ERunState? runState = GameInspector.GetMember(dataState, "StateName") is ERunState rs ? rs : (ERunState?)null;
        return ShouldAllowLevelUpVisualStart(appName, runState);
    }

    private static bool LevelUpVisualStartLevelUpGuardPrefix(object __instance)
    {
        try
        {
            if (IsInLevelUpStateForVisuals())
                return true;

            // 根治原版延迟触发（TransitionOut/UpdateLevel 异步续体）与 LevelUpVisuals(bool endLevelup) L185
            // 在 shouldLoop==false && endLevelup==true 时误入 else StartLevelUp() 的非升级态重开横幅缺陷。
            if (IsUnityObjectAlive(__instance))
            {
                ResetLevelUpVisualControllerClean(__instance);
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsPlayableDirectorAtOrPastEndSafe(object tlObj)
    {
        if (!IsUnityObjectAlive(tlObj)) return false;
        try
        {
            double dur = GameInspector.GetMember(tlObj, "duration") is double d ? d : 0.0;
            if (dur <= 0.05) return false;
            double cur = GetPlayableDirectorTimeSafe(tlObj);
            return cur >= dur - 0.02;
        }
        catch { return false; }
    }

    private static void ResetLevelUpVisualControllerClean(object lvlCtrl)
    {
        if (!IsUnityObjectAlive(lvlCtrl)) return;
        try
        {
            var tlObj = _lvlVisTimelineField?.GetValue(lvlCtrl);
            if (IsPlayableDirectorObjectPlayingSafe(tlObj))
            {
                TryStopPlayableDirectorSafe(tlObj);
            }
            if (_lvlVisResetMethod != null && _lvlVisResetMethod.DeclaringType.IsInstanceOfType(lvlCtrl))
            {
                _lvlVisResetMethod.Invoke(lvlCtrl, null);
            }
            var mainGo = _lvlVisMainObjectField?.GetValue(lvlCtrl) as GameObject;
            var hpGo = _lvlVisHealthBarObjectField?.GetValue(lvlCtrl) as GameObject;
            if (mainGo != null && mainGo.activeSelf) mainGo.SetActive(false);
            if (hpGo != null && hpGo.activeSelf) hpGo.SetActive(false);
        }
        catch { }
    }

    /// <summary>
    /// Bug 2：进入战斗（CombatState / PVPCombatState.OnEnter）零帧强制清场：
    /// 1) 立即清掉陈旧 _encounterAssetDataSO、作废在途加载、强制销毁任何残余升级/附魔祭坛与孤儿对象；
    /// 2) 若玩家开着背包进战，平滑收起背包避免储物箱托盘盖住敌方战区；
    /// 3) 隐藏残留商户按钮（绝不误关 defaultCombatBoardButtons）、残留升级横幅、非 PvP 的搜索对手遮罩，并预约地图沙尘卡滞复核。
    /// </summary>
    internal static void ForceCleanupUpperAreaForCombatOnMain(string reason, bool isPvp)
    {
        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            if (IsUnityObjectAlive(bm))
            {
                ClearStaleBoardManagerEncounterAssetSo(bm, reason);
                InvalidatePresentationLoads(bm);
                CleanupStalePedestalBoardPresentation(bm, reason, forceImmediate: true, allowWhileInPedestalState: false);
                SweepOrphanPedestalPresentationsInScene(null, forceBypassThrottle: true);
                SweepOrphanPedestalChildrenUnderOpponentAnchor(bm);
                ExitAllUpgradePreviewsSafely();
                HideDefaultMerchantButtonsSafely(bm);
                TryCloseOpenStorageOnCombatEnter(bm, reason);
            }
            else
            {
                SweepOrphanPedestalPresentationsInScene(null, forceBypassThrottle: true);
            }

            // AppState.ChangeState 先调 OnEnter(L423) 后广播 Events.StateChanged(L425)；
            // 当单一权威根入口 UpperAreaLevelUpVisualOnStateChangedPostfix 已挂载时，交由同帧 L425 根入口静默收口，
            // 严禁在 L423 抢跑将刚离开 LevelUpState 正常播退场尾段的横幅误判为异常残留打自愈红牌；异常滞留仍由 UpperAreaWatchdog 诚实强清记账。
            if (!_uafLevelUpVisualHookInstalled)
            {
                HideStaleLevelUpVisualsIfOutsideLevelUp(reason);
            }
            if (!isPvp)
            {
                HideStaleSearchOpponentTransitionIfNonPvp(reason);
            }
            else
            {
                // BUG-WFL8：原版 AppState.cs:394 进战斗会调 ShowAlternateEncouterPickerSand()，
                // 但 TransitionInComponent.ProcessPVPCombatState() 漏调 HideAlternateEncounterPicker()（仅 PVE 调了），此处补齐礼貌收尾
                HideAlternateEncounterPickerIfActiveOnMain(reason);
            }
            ScheduleUpperAreaOverlayWatchdog(isPvp ? "PVPCombatState" : "CombatState");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ForceCleanupUpperAreaForCombatOnMain: " + ex.Message);
        }
    }

    private static void EnforceUpperAreaHygieneOnStateChanged(object boardManager, string curStateName)
    {
        try
        {
            if (string.IsNullOrEmpty(curStateName)) return;

            if (curStateName is "CombatState" or "PVPCombatState")
            {
                HideDefaultMerchantButtonsSafely(boardManager);
                PruneButtonsForReveal(boardManager, removeMerchant: true, removeCombat: false);
                TryCloseOpenStorageOnCombatEnter(boardManager, "OnStateChanged:" + curStateName);
            }
            else if (curStateName == "LootState")
            {
                HideDefaultMerchantButtonsSafely(boardManager);
                PruneButtonsForReveal(boardManager, removeMerchant: true, removeCombat: false);
            }
            else if (curStateName is "ChoiceState" or "TournamentPvpChoiceState" or "LevelUpState" or "EndRunVictoryState" or "EndRunDefeatState")
            {
                // B015：切入选项/升级/结算态时同步清理残留商户帘幕、刷新/退出按钮以及待揭示队列 buttonsForReveal
                if (!IsAppStateTransitioningIntoActivePresentation(curStateName))
                {
                    HideDefaultMerchantButtonsSafely(boardManager);
                    HideDefaultCombatButtonsSafely(boardManager);
                    PruneButtonsForReveal(boardManager, removeMerchant: true, removeCombat: true);
                }
            }

            // BUG-4TA5 / Wave18.4 根治：Events.StateChanged 同帧广播中 BoardManager.OnStateChanged 先于 LevelUpVisualController.OnStateChanged 触发；
            // 当单一权威根入口 UpperAreaLevelUpVisualOnStateChangedPostfix 已挂载时，统一交由根入口同帧静默收口（含进战），杜绝同帧抢跑误打红牌。
            if (curStateName != "LevelUpState" && !_uafLevelUpVisualHookInstalled)
            {
                HideStaleLevelUpVisualsIfOutsideLevelUp("OnStateChanged:" + curStateName);
            }

            if (curStateName is "CombatState" or "ChoiceState" or "EncounterState" or "PedestalState" or "LootState" or "LevelUpState")
            {
                HideStaleSearchOpponentTransitionIfNonPvp("OnStateChanged:" + curStateName);
            }

            if (curStateName is "CombatState" or "PVPCombatState" or "PedestalState" or "EncounterState" or "LootState" or "LevelUpState")
            {
                ScheduleUpperAreaOverlayWatchdog(curStateName);
            }
        }
        catch { }
    }

    private static void HideDefaultMerchantButtonsSafely(object boardManager)
    {
        if (!IsUnityObjectAlive(boardManager)) return;
        try
        {
            _bmDefaultMerchantButtonsField ??= boardManager.GetType().GetField("defaultMerchantBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var merchantButtons = _bmDefaultMerchantButtonsField?.GetValue(boardManager);
            if (!IsUnityObjectAlive(merchantButtons)) return;
            _bbmHideButtonsMethod ??= merchantButtons.GetType().GetMethod("HideButtons", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _bbmHideButtonsMethod?.Invoke(merchantButtons, null);
        }
        catch { }
    }

    private static void HideDefaultCombatButtonsSafely(object boardManager)
    {
        if (!IsUnityObjectAlive(boardManager)) return;
        try
        {
            _bmDefaultCombatButtonsField ??= boardManager.GetType().GetField("defaultCombatBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var combatButtons = _bmDefaultCombatButtonsField?.GetValue(boardManager);
            if (!IsUnityObjectAlive(combatButtons)) return;
            _bbmHideButtonsMethod ??= combatButtons.GetType().GetMethod("HideButtons", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _bbmHideButtonsMethod?.Invoke(combatButtons, null);
        }
        catch { }
    }

    private static void PruneButtonsForReveal(object boardManager, bool removeMerchant, bool removeCombat)
    {
        if (!IsUnityObjectAlive(boardManager) || (!removeMerchant && !removeCombat)) return;
        try
        {
            _bmButtonsForRevealField ??= boardManager.GetType().GetField("buttonsForReveal", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (_bmButtonsForRevealField?.GetValue(boardManager) is not IList list || list.Count == 0)
                return;

            _bmDefaultMerchantButtonsField ??= boardManager.GetType().GetField("defaultMerchantBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _bmDefaultCombatButtonsField ??= boardManager.GetType().GetField("defaultCombatBoardButtons", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var merchantButtons = removeMerchant ? _bmDefaultMerchantButtonsField?.GetValue(boardManager) : null;
            var combatButtons = removeCombat ? _bmDefaultCombatButtonsField?.GetValue(boardManager) : null;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                object item = list[i];
                if ((removeMerchant && merchantButtons != null && ReferenceEquals(item, merchantButtons))
                    || (removeCombat && combatButtons != null && ReferenceEquals(item, combatButtons)))
                {
                    list.RemoveAt(i);
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// B015：BoardManager.RevealBoardButtons 前置过滤，杜绝前序商店切态遗留在 buttonsForReveal 中的 defaultMerchantBoardButtons
    /// 在 ChoiceState/LevelUpState/CombatState 下被再次 ShowButtons() 覆在顶栏上方。
    /// </summary>
    private static void BoardManagerRevealBoardButtonsPrefix(object __instance)
    {
        if (!IsUnityObjectAlive(__instance)) return;
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState rs)
                return;

            if (rs is ERunState.Choice or ERunState.TournamentPvpChoice or ERunState.LevelUp or ERunState.EndRunVictory or ERunState.EndRunDefeat)
            {
                PruneButtonsForReveal(__instance, removeMerchant: true, removeCombat: true);
                HideDefaultMerchantButtonsSafely(__instance);
                HideDefaultCombatButtonsSafely(__instance);
            }
            else if (rs is ERunState.Combat or ERunState.PVPCombat or ERunState.Loot)
            {
                PruneButtonsForReveal(__instance, removeMerchant: true, removeCombat: false);
                HideDefaultMerchantButtonsSafely(__instance);
            }
            else if (rs is ERunState.Encounter or ERunState.Pedestal)
            {
                PruneButtonsForReveal(__instance, removeMerchant: false, removeCombat: true);
                HideDefaultCombatButtonsSafely(__instance);
            }
        }
        catch { }
    }

    private static void TryCloseOpenStorageOnCombatEnter(object boardManager, string reason)
    {
        try
        {
            if (!TheBazaar.Data.IsStorageOpen) return;
            if (boardManager is not BoardManager bm || !IsUnityObjectAlive(bm) || !bm.IsInitialized) return;

            if (bm.StorageMoving)
            {
                int waitMs = Math.Max(320, (int)(bm.StorageAnimationTime * 1000f) + 120);
                _ = Task.Delay(waitMs).ContinueWith(_ =>
                {
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsUnityObjectAlive(bm) || !bm.IsInitialized || !TheBazaar.Data.IsStorageOpen) return;
                        if (!IsCombatOrReplayState()) return;
                        CloseStorageFromSystemSafe(bm, "AutoCloseStorageOnCombatDeferred:" + reason);
                    });
                }, TaskScheduler.Default);
            }
            else
            {
                CloseStorageFromSystemSafe(bm, "AutoCloseStorageOnCombat:" + reason);
            }
        }
        catch { }
    }

    private static bool IsPlayableDirectorObjectPlayingSafe(object tlObj)
    {
        if (!IsUnityObjectAlive(tlObj)) return false;
        try
        {
            var st = GameInspector.GetMember(tlObj, "state");
            return st != null && string.Equals(st.ToString(), "Playing", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static void HideStaleLevelUpVisualsIfOutsideLevelUp(string reason)
    {
        try
        {
            var appState = GameInspector.GetCurrentAppState();
            if (appState != null && string.Equals(appState.GetType().Name, "LevelUpState", StringComparison.Ordinal))
                return;
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState rs && rs == ERunState.LevelUp)
                return;

            object lvlCtrl = null;
            lock (_upperAreaTrackLock)
            {
                if (_cachedLevelUpVisualCtrlRef != null && _cachedLevelUpVisualCtrlRef.TryGetTarget(out var target))
                {
                    lvlCtrl = target;
                }
            }
            if (!IsUnityObjectAlive(lvlCtrl)) return;

            var mainGo = _lvlVisMainObjectField?.GetValue(lvlCtrl) as GameObject;
            var hpGo = _lvlVisHealthBarObjectField?.GetValue(lvlCtrl) as GameObject;
            bool mainActive = mainGo != null && mainGo.activeInHierarchy;
            bool hpActive = hpGo != null && hpGo.activeInHierarchy;
            if (!mainActive && !hpActive) return;

            bool shouldLoop = _lvlVisShouldLoopField?.GetValue(lvlCtrl) is not bool sl || sl;
            var tlObj = _lvlVisTimelineField?.GetValue(lvlCtrl);
            bool tlPlaying = IsPlayableDirectorObjectPlayingSafe(tlObj);
            bool tlAtEnd = IsPlayableDirectorAtOrPastEndSafe(tlObj);
            bool isCombatOrReplay = IsCombatOrReplayState();
            float nowUnscaled = Time.unscaledTime;
            bool isWithinGrace = _levelUpExitGraceUntilUnscaled > 0f && nowUnscaled < _levelUpExitGraceUntilUnscaled;
            bool isSyncStateChanged = reason != null && reason.StartsWith("OnStateChanged:", StringComparison.Ordinal);

            // 同帧 Events.StateChanged 广播中 BoardManager.OnStateChanged 可能先于 LevelUpVisualController.OnStateChanged 执行：
            // 此时原版 EndLoop() 尚未将 shouldLoop 置 false；非战斗态下若处于退出宽限内，或刚启动升级庆祝动画（如战后经验直接触发 StartLevelUp），
            // 应放行让原版自然播完退场，若真超过宽限仍未结束则由 2.5s UpperAreaWatchdog 精准强清并记账。
            if (!isCombatOrReplay && isSyncStateChanged)
            {
                if (isWithinGrace)
                    return;

                bool justStarted = _lsuLastLevelUpStartRealtime > 0f && (nowUnscaled - _lsuLastLevelUpStartRealtime) < 2.2f;
                if (tlPlaying && justStarted)
                {
                    _levelUpExitGraceUntilUnscaled = Math.Max(_levelUpExitGraceUntilUnscaled, nowUnscaled + 2.2f);
                    string curAppName = appState?.GetType().Name ?? string.Empty;
                    if (!string.IsNullOrEmpty(curAppName))
                    {
                        ScheduleUpperAreaOverlayWatchdog(curAppName);
                    }
                    return;
                }
            }

            var action = ClientLifecycleDecisionMath.EvaluateLevelUpBannerExitCleanup(
                isInLevelUpState: false,
                isAnyBannerActive: true,
                isCombatOrReplayState: isCombatOrReplay,
                isWithinExitGraceWindow: isWithinGrace,
                shouldLoop: shouldLoop,
                isTimelinePlaying: tlPlaying,
                isTimelineAtOrPastEnd: tlAtEnd);

            if (action == ClientLifecycleDecisionMath.LevelUpBannerExitAction.AllowGracefulOutro)
                return;

            ResetLevelUpVisualControllerClean(lvlCtrl);

            if (action == ClientLifecycleDecisionMath.LevelUpBannerExitAction.SilentResetStoppedTimeline)
                return;

            int cnt = Interlocked.Increment(ref _upperAreaOverlayRecoveredCount);
            ClientLifecycleTruth.RecordFlightEvent(
                "LEVELUP_VISUAL_STALE_HIDDEN",
                $"reason={reason} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"CompatAuditPatch[UpperArea]: 非升级态检测到残留 LevelUpVisualController 横幅 ({reason}, count={cnt})，已兜底复位隐藏");
        }
        catch { }
    }

    private static void HideStaleSearchOpponentTransitionIfNonPvp(string reason)
    {
        try
        {
            var appState = GameInspector.GetCurrentAppState();
            string appName = appState?.GetType().Name ?? "";
            if (appName is "PVPCombatState" or "TournamentPvpChoiceState") return;
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState rs
                && (rs == ERunState.PVPCombat || rs == ERunState.TournamentPvpChoice))
                return;

            if (_sotSingletonInstanceProp == null) return;
            var sot = _sotSingletonInstanceProp.GetValue(null);
            if (!IsUnityObjectAlive(sot)) return;

            bool inTrans = _sotIsInTransitionProp?.GetValue(null) is bool b && b;
            var rootGo = _sotSceneRootField?.GetValue(sot) as GameObject;
            bool rootActive = rootGo != null && rootGo.activeInHierarchy;
            if (!inTrans && !rootActive) return;

            _sotHideScreenImmediateMethod?.Invoke(sot, null);
            int cnt = Interlocked.Increment(ref _upperAreaOverlayRecoveredCount);
            ClientLifecycleTruth.RecordFlightEvent(
                "PVP_TRANSITION_STALE_HIDDEN",
                $"reason={reason} inTrans={inTrans} rootActive={rootActive} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"CompatAuditPatch[UpperArea]: 非 PvP 态检测到残留 SearchOpponentTransition 遮罩 ({reason}, inTrans={inTrans}, rootActive={rootActive}, count={cnt})，已强制 HideScreenImmediate");
        }
        catch { }
    }

    private static void ScheduleUpperAreaOverlayWatchdog(string targetStateName)
    {
        try
        {
            int seq = Interlocked.Increment(ref _upperAreaWatchdogSeq);
            _ = Task.Delay(2500).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _upperAreaWatchdogSeq) != seq) return;
                MainThreadDispatcher.Enqueue(() => RunUpperAreaOverlayWatchdogOnMain(seq, targetStateName));
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void RunUpperAreaOverlayWatchdogOnMain(int expectedSeq, string expectedStateName)
    {
        try
        {
            if (Volatile.Read(ref _upperAreaWatchdogSeq) != expectedSeq) return;
            if (GameInspector.GetDataRun() == null) return;

            var appState = GameInspector.GetCurrentAppState();
            string curAppName = appState?.GetType().Name ?? "";
            if (string.IsNullOrEmpty(curAppName) || curAppName is "StartRunAppState" or "EmptyState")
                return;
            if (curAppName is "ChoiceState" or "TournamentPvpChoiceState")
            {
                HideStaleLevelUpVisualsIfOutsideLevelUp("UpperAreaWatchdog:" + curAppName);
                return;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;

            // 1. 复核非呈现态是否仍有漏网祭坛/呈现（覆盖慢异步加载与重连边缘窗口）
            if (!IsInPedestalContext() && (IsHardNonPresentationState(out _) || curAppName == "LootState"))
            {
                var curPres = GetBoardStatePresentationObj(bm);
                bool hasLive = HasAnyLiveBoardPresentations();
                if (curPres != null || hasLive)
                {
                    bool isCombat = IsCombatOrReplayState();
                    if (curPres != null && (isCombat || IsTrackedOrPedestalPresentation(curPres)))
                    {
                        CleanupStalePedestalBoardPresentation(bm, "UpperAreaWatchdog:" + curAppName, forceImmediate: isCombat, allowWhileInPedestalState: false);
                    }
                    SweepOrphanPedestalPresentationsInScene(null, forceBypassThrottle: true);
                    SweepOrphanPedestalChildrenUnderOpponentAnchor(bm);
                }
            }

            // 2. 复核非升级态残留升级横幅、非 PvP 态残留搜索遮罩
            if (curAppName != "LevelUpState")
            {
                HideStaleLevelUpVisualsIfOutsideLevelUp("UpperAreaWatchdog:" + curAppName);
            }
            if (curAppName != "PVPCombatState")
            {
                HideStaleSearchOpponentTransitionIfNonPvp("UpperAreaWatchdog:" + curAppName);
            }

            // 3. 复核非选卡态（含 Boss 战 CombatState / Pedestal / Encounter / Loot / LevelUp）卡滞的 EncounterPickerMapController（地图沙尘覆盖上半区且阻断 PickerAnimationComplete）
            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()) return;
            if (curAppName == "PVPCombatState" && _sotIsInTransitionProp?.GetValue(null) is bool pvpTrans && pvpTrans)
                return;

            RecoverStuckEncounterPickerInNonChoiceStateOnMain("UpperAreaWatchdog:" + expectedStateName + "->" + curAppName);
        }
        catch { }
    }

    private static void HideAlternateEncounterPickerIfActiveOnMain(string reason)
    {
        try
        {
            if (TheBazaar.Data.TransitionIn is not TheBazaar.SequenceFramework.VisualSequences.TransitionInComponent tiComp)
                return;
            if (_tiAltEncounterPickerModelField?.GetValue(tiComp) is not TheBazaar.SequenceFramework.NodeSequenceDataModel altModel)
                return;

            var spawned = altModel.SpawnedNodeSequenceComponent;
            if (IsUnityObjectAlive(spawned) && spawned.IsActivated)
            {
                try { spawned.NodeSequence?.Completed(); } catch { }
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[UpperArea]: 补齐 ProcessPVPCombatState 漏关的 _alternateEncounterPickerDataModel ({reason})");
            }
        }
        catch { }
    }

    private static void RecoverStuckEncounterPickerInNonChoiceStateOnMain(string reason)
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState rs
                && (rs == ERunState.Choice || rs == ERunState.TournamentPvpChoice))
                return;

            bool stuckStatic = !TheBazaar.UI.EncounterPicker.EncounterPickerMapController.PickerAnimationComplete
                || TheBazaar.UI.EncounterPicker.EncounterPickerMapController.IsExiting;
            bool activeVfx = HasAnyTrackedActivePickerVfx();
            bool altModelQueued = false;
            if (TheBazaar.Data.TransitionIn is TheBazaar.SequenceFramework.VisualSequences.TransitionInComponent tiComp
                && _tiAltEncounterPickerModelField?.GetValue(tiComp) is TheBazaar.SequenceFramework.NodeSequenceDataModel apm)
            {
                altModelQueued = apm.IsSpawned
                    || (TheBazaar.Data.SequenceProcessor?.NodeSequenceDataModels?.Contains(apm) == true);
            }

            if (stuckStatic || activeVfx || altModelQueued)
            {
                ForceCompleteAllEncounterPickersOnMain("UpperAreaWatchdog:" + reason, purgeSequenceNodes: true);
                int cnt = Interlocked.Increment(ref _upperAreaOverlayRecoveredCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[UpperArea]: 非选卡态检测到卡滞 EncounterPickerMapController ({reason}, stuckStatic={stuckStatic}, activeVfx={activeVfx}, altQueued={altModelQueued}, count={cnt})，已统一清理外部轨道/序列节点并复位静态锁");
            }
        }
        catch { }
    }

    private static bool IsCurrentEncounterPedestal()
    {
        try
        {
            // V13.2 修复问题 #4（根因 1）：PedestalState 退出调用 AppState.SetState(ChoiceState) 瞬间，
            // Data.CurrentEncounterId 已被置为 null，但 Data.CurrentEncounterController 尚未被 ClearPortrait() 清除！
            // 若继续回退读取旧 CurrentEncounterController，会误判当前仍在基座态，导致 OnStateChanged 跳过清理！
            Guid encGuid = GameInspector.GetDataCurrentEncounterIdGuid();
            if (encGuid == Guid.Empty)
                return false;

            if (GameInspector.GetDataCardById(encGuid) is TCardEncounterPedestal)
                return true;

            var curEncCtrl = GameInspector.GetDataCurrentEncounterController();
            if (curEncCtrl != null && !(curEncCtrl is UnityEngine.Object uo && uo == null))
            {
                var encCard = GameInspector.GetMember(curEncCtrl, "CardData");
                if (GameInspector.GetMember(encCard, "Template") is TCardEncounterPedestal)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsInPedestalRunState()
    {
        var dataState = GameInspector.GetDataCurrentState();
        return GameInspector.GetMember(dataState, "StateName") is ERunState runState && runState == ERunState.Pedestal;
    }

    private static bool HasPedestalFeature(object presObj)
    {
        if (presObj == null || (presObj is UnityEngine.Object uo && uo == null)) return false;
        try
        {
            if (_bspHasFeatureMethod != null && _pedestalFeatureValues.Count > 0)
            {
                foreach (var featVal in _pedestalFeatureValues)
                {
                    if (_bspHasFeatureMethod.Invoke(presObj, new[] { featVal }) is bool hasFeat && hasFeat)
                        return true;
                }
            }

            if (presObj is Component comp && comp.gameObject != null)
            {
                string goName = comp.gameObject.name ?? "";
                if (goName.IndexOf("Pedestal", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Enchant", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Upgrade", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Artisan", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Artist", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Scroll", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static void TrackPedestalPresentation(object presObj)
    {
        if (presObj is not Component comp || comp == null) return;
        int id = comp.GetInstanceID();
        lock (_pedestalPresLock)
        {
            if (_pedestalPresentationIds.Count > 128) _pedestalPresentationIds.Clear();
            _pedestalPresentationIds.Add(id);
            _lastPedestalPresentationId = id;
        }
    }

    private static bool IsTrackedOrPedestalPresentation(object presObj)
    {
        if (presObj == null || (presObj is UnityEngine.Object uo && uo == null)) return false;
        if (presObj is Component comp && comp != null)
        {
            int id = comp.GetInstanceID();
            lock (_pedestalPresLock)
            {
                if (_pedestalPresentationIds.Contains(id) || (_lastPedestalPresentationId != 0 && _lastPedestalPresentationId == id))
                    return true;
            }
        }
        return HasPedestalFeature(presObj);
    }

    private static void PostToMainThread(Action action)
    {
        if (action == null) return;
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            action();
            return;
        }

        if (_unitySyncContext != null)
        {
            _unitySyncContext.Post(_ => action(), null);
            return;
        }

        action();
    }

    private static bool IsForceCleanedPresentation(object presObj)
    {
        if (presObj is not Component comp) return false;
        int id = comp.GetInstanceID();
        lock (_pedestalPresLock)
        {
            return _forceCleanedPresentationIds.Contains(id);
        }
    }

    private static bool ShortCircuitAndDestroyPresentation(object presObj)
    {
        if (presObj == null || (presObj is UnityEngine.Object uo && uo == null))
            return false;

        bool newlyMarked = true;
        if (presObj is Component comp)
        {
            int id = comp.GetInstanceID();
            lock (_pedestalPresLock)
            {
                _liveBoardPresentations.Remove(comp);
                if (_forceCleanedPresentationIds.Count > 128) _forceCleanedPresentationIds.Clear();
                newlyMarked = _forceCleanedPresentationIds.Add(id);
                _pedestalPresentationIds.Remove(id);
            }
        }

        // 0. V13.2 修复问题 #4（根因 3）：在销毁 BoardStatePresentation.gameObject 前，先同步触发原生 Visual Scripting "Clean Up" 事件，
        //    让基座蓝图自行清理它在 OnInitialize 中挂载到 BoardOpponentAnchor 或场景外部的附魔/升级台实体与粒子，防止台座遗留挡住中间 3 格！
        if (presObj is Component vsComp && vsComp.gameObject != null && vsComp.gameObject.activeInHierarchy)
        {
            InvokeVisualScriptingCleanUpEvent(vsComp.gameObject);
        }

        // 1. 立即置位 CleanupComplete = true 并取消等待令牌，瞬间满足 <CleanUp>b__70_0 条件
        try { _bspCleanUpCompleteMethod?.Invoke(presObj, null); } catch { }
        try
        {
            if (_bspCancellationTokenField?.GetValue(presObj) is CancellationTokenSource cts && !cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        }
        catch { }

        // 2. 立即失活隐藏并销毁残余基座 GameObject（Unity 将在当帧末触发 OnDestroy 解绑全部事件，视觉当帧消失）
        if (presObj is Component presComp && presComp.gameObject != null)
        {
            if (presComp.gameObject.activeSelf)
            {
                presComp.gameObject.SetActive(false);
            }
            UnityEngine.Object.Destroy(presComp.gameObject);
        }

        return newlyMarked;
    }

    private static void InvokeVisualScriptingCleanUpEvent(GameObject targetGo)
    {
        if (targetGo == null || _vsCustomEventTriggerMethod == null) return;
        try
        {
            _vsCustomEventTriggerMethod.Invoke(null, new object[] { targetGo, "Clean Up", Array.Empty<object>() });
        }
        catch
        {
            // 忽略已失活或不含 Visual Scripting ScriptMachine 的对象异常
        }
    }

    private static void SweepOrphanPedestalChildrenUnderOpponentAnchor(object boardManager)
    {
        if (boardManager == null || _bmOpponentBoardAnchorField == null) return;
        try
        {
            if (IsBoardTransitioning(boardManager)) return;
            if (IsInPedestalContext()) return;
            var curPres = GetBoardStatePresentationObj(boardManager);
            if (curPres != null) return;
            if (_bmOpponentBoardAnchorField.GetValue(boardManager) is not Transform oppAnchor || oppAnchor == null)
                return;

            int childCount = oppAnchor.childCount;
            for (int i = childCount - 1; i >= 0; i--)
            {
                var child = oppAnchor.GetChild(i);
                if (child == null || child.gameObject == null) continue;
                var go = child.gameObject;

                // 严格保护合法卡槽、卡牌与插槽特效子物体
                if (_cardSocketCtrlType != null && go.GetComponent(_cardSocketCtrlType) != null) continue;
                if (_cardCtrlBaseType != null && go.GetComponent(_cardCtrlBaseType) != null) continue;
                if (_socketEffectCtrlType != null && go.GetComponent(_socketEffectCtrlType) != null) continue;

                bool hasBsp = _bspType != null && go.GetComponentInChildren(_bspType, includeInactive: true) != null;
                string nm = go.name ?? "";
                bool looksLikePedestalVisual = hasBsp
                    || nm.IndexOf("Pedestal", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Enchant", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Upgrade", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Artisan", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Artist", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Forge", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Anvil", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Altar", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Presentation", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Scroll", StringComparison.OrdinalIgnoreCase) >= 0;

                if (!looksLikePedestalVisual) continue;

                InvokeVisualScriptingCleanUpEvent(go);
                if (go.activeSelf) go.SetActive(false);
                UnityEngine.Object.Destroy(go);
                Interlocked.Increment(ref _pedestalPresentationCleanedCount);
            }
        }
        catch { }
    }

    private static object GetBoardStatePresentationObj(object boardManager)
    {
        if (boardManager == null || _bmBoardStatePresProp == null) return null;
        var val = _bmBoardStatePresProp.GetValue(boardManager);
        if (val == null || (val is UnityEngine.Object uo && uo == null)) return null;
        return val;
    }

    private static void BumpBoardStatePresentationLoadVersion(object boardManager)
    {
        if (boardManager == null || _bmLoadRequestVersionField == null) return;
        if (_bmLoadRequestVersionField.GetValue(boardManager) is int curVer)
        {
            _bmLoadRequestVersionField.SetValue(boardManager, curVer + 1);
        }
    }

    private static void ExitAllUpgradePreviewsSafely()
    {
        if (!_anyUpgradePreviewEntered && !_wasInUpgradePedestal) return;
        _anyUpgradePreviewEntered = false;
        EnsurePedestalPreviewReflectionAnchored();
        var tipParent = GetStaticDataMember("TooltipParentComponent");
        if (tipParent != null && !(tipParent is UnityEngine.Object tpuo && tpuo == null))
        {
            if (_exitUpgradePreviewAllMethod != null && _exitUpgradePreviewAllMethod.DeclaringType.IsInstanceOfType(tipParent))
            {
                _exitUpgradePreviewAllMethod.Invoke(tipParent, null);
            }

            if (_cardTooltipControllerProp != null && _cardTooltipControllerProp.DeclaringType.IsInstanceOfType(tipParent))
            {
                var tipCtrl = _cardTooltipControllerProp.GetValue(tipParent);
                if (tipCtrl != null && !(tipCtrl is UnityEngine.Object tcuo && tcuo == null))
                {
                    var mode = (_getDisplayModeMethod != null && _getDisplayModeMethod.DeclaringType.IsInstanceOfType(tipCtrl))
                        ? _getDisplayModeMethod.Invoke(tipCtrl, null)
                        : null;
                    if (mode != null && string.Equals(mode.ToString(), "PedestalUpgradeTooltip", StringComparison.Ordinal))
                    {
                        if (_setDisplayModeMethod != null && _cachedDefaultTooltipModeEnum != null
                            && _setDisplayModeMethod.DeclaringType.IsInstanceOfType(tipCtrl))
                        {
                            _setDisplayModeMethod.Invoke(tipCtrl, new[] { _cachedDefaultTooltipModeEnum });
                        }
                    }
                }
            }
        }

        var lookup = GameInspector.GetDataLookup();
        if (lookup != null && GameInspector.GetMember(lookup, "CardControllerDictionary") is IDictionary dict)
        {
            foreach (DictionaryEntry kv in dict)
            {
                var ctrl = kv.Value;
                if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null)) continue;
                if (GameInspector.GetMember(ctrl, "_isInUpgradePreview") is bool inPrev && inPrev)
                {
                    if (_exitUpgradePreviewCardMethod != null && _exitUpgradePreviewCardMethod.DeclaringType.IsInstanceOfType(ctrl))
                    {
                        _exitUpgradePreviewCardMethod.Invoke(ctrl, null);
                    }
                }
            }
        }
    }

    private static void PedestalUpgradePrefix(NetMessageGameSim message, out string __state)
    {
        __state = null;
        try
        {
            __state = message?.Data?.Events?.OfType<GameSimEventCardUpgraded>().FirstOrDefault()?.InstanceId;
        }
        catch { }
    }

    private static void PedestalEnchantPrefix(NetMessageGameSim message, out string __state)
    {
        __state = null;
        try
        {
            __state = message?.Data?.Events?.OfType<GameSimEventCardEnchanted>().FirstOrDefault()?.InstanceId;
        }
        catch { }
    }

    private static void PedestalUpgradeOrEnchantPostfix(object __instance, bool __result, string __state)
    {
        if (!__result) return;

        // 服务端已确认升阶/附魔成功，清除挂起提交追踪，避免后续无关事件误触发回退归位
        ClearPendingPedestalCommitTracking();

        try
        {
            if (!string.IsNullOrEmpty(__state))
            {
                _lastPedestalUpgradedCardId = __state;
                ForceRefreshItemControllerUi(__state);
                // P1-13：祭坛升级动画正常结束窗口（600ms）与 6s 超时收尾窗口（6200ms）各做一次视觉阶一致性核验，
                // 防止祭坛蓝图延迟置位 blockVisualUpdates 或未触发 UpdateCard 导致 3D 边框/伤害/卖价冻结在旧阶
                SchedulePedestalVisualTierReconcile(__state, 600, 6200);
            }

            // P2-15 (O-1)：将基座演出完成与战斗倍速 CombatPatch.SpeedOverride 解耦，仅在显式请求快进提交时才跳过祭坛演出，
            // 避免玩家开启 >=2x 战斗倍速时连带跳过附魔/升级祭坛动画
            if (_pedestalCommitRequested)
            {
                _pedestalCommitRequested = false;
                if (__instance != null && _pedestalAnimCompletedField != null)
                {
                    _pedestalAnimCompletedField.SetValue(__instance, true);
                    Interlocked.Increment(ref _pedestalFastCompletedCount);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PedestalPostfix: " + ex.Message);
        }
    }

    private static void PedestalCompleteTransitionPostfix()
    {
        try
        {
            string targetId = _lastPedestalUpgradedCardId;
            PostToMainThread(() => ReconcilePedestalUpgradedItemVisuals(targetId, "PedestalState.CompleteTransition", scanAllPlayerItems: true));
            SchedulePedestalVisualTierReconcile(targetId, 200);
        }
        catch { }
    }

    private static void BoardManagerOnCardUpgradedPrefix(object __instance, out bool __state)
    {
        // 在原版 OnCardUpgradedHandler 执行前采样忙标志，精准区分 TaskUtils.WaitUntil 同步快路径 vs 异步挂起路径
        __state = IsBoardBusyForCardUpgrade(__instance);
    }

    private static void BoardManagerOnCardUpgradedPostfix(object __instance, GameSimEventCardUpgraded data, bool __state)
    {
        try
        {
            if (data == null || string.IsNullOrEmpty(data.InstanceId)) return;
            string cardId = data.InstanceId;

            bool pedestalHandlesUpgrade = IsPedestalHandlingCurrentUpgrade();
            bool inPedestal = IsInPedestalContext();

            // P1-13：当 PedestalState 正式接管升级消息（BoardManager.cs:3746 flag==true）且 BoardStatePresentation 缺失时兜底刷新
            if (pedestalHandlesUpgrade)
            {
                _lastPedestalUpgradedCardId = cardId;
                if (GetBoardStatePresentationObj(__instance) == null)
                {
                    PostToMainThread(() => ForceRefreshItemControllerUi(cardId));
                    SchedulePedestalVisualTierReconcile(cardId, 250, 1200);
                }
                else
                {
                    SchedulePedestalVisualTierReconcile(cardId, 800, 6200);
                }
                return;
            }

            if (inPedestal)
            {
                _lastPedestalUpgradedCardId = cardId;
                SchedulePedestalVisualTierReconcile(cardId, 800, 6200);
            }

            // Bug 3（非基座接管态下 CanFuse()==true 升阶视觉静默漏刷，如商店内自力更升靴把卡升到与货架同名同阶）：
            // 原版 BoardManager.OnCardUpgradedHandler (L3727-3773) 在 !flag && value.CanFuse() && cardController is ItemController
            // 时三个分支全部落空。此处严格按入场前忙态分流：
            // 1) !wasBusyBefore：原版 WaitUntil 同步快路径已完成，在主线程直接复核 CanFuse()==true 并补刷（与原版 !CanFuse() 严格互斥）；
            // 2) wasBusyBefore：原版挂起在 WaitUntil（例如同包 CardFused 已置忙但 CardDisposed 尚未执行，或连升/附魔并发中），
            //    严禁此时抢跑引发双播 VFX；改为异步轮询等待 !IsPlayingUpgradeOrFuseAnimation && !_enchantManager.IsEnchanting && !IsUpdatingBoard
            //    连续稳定 >= 200ms（覆盖 TaskUtils.WaitUntil 100ms 轮询周期）后再回主线程复核 CanFuse()==true 并补刷。
            if (!__state)
            {
                PostToMainThread(() => TryRecoverNonPedestalFuseableItemUpgradeVisual(cardId, "Immediate"));
            }
            else
            {
                int gen = Volatile.Read(ref _uiRefreshGeneration);
                _ = DeferRecoverNonPedestalFuseableItemUpgradeVisualAsync(__instance, cardId, gen);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerOnCardUpgradedPostfix: " + ex.Message);
        }
    }

    private static bool IsBoardBusyForCardUpgrade(object boardManager)
    {
        if (boardManager == null || (boardManager is UnityEngine.Object buo && buo == null))
            return false;
        try
        {
            var bmType = boardManager.GetType();
            if (_bmIsPlayingUpgradeOrFuseAnimProp == null || !_bmIsPlayingUpgradeOrFuseAnimProp.DeclaringType.IsInstanceOfType(boardManager))
                _bmIsPlayingUpgradeOrFuseAnimProp = bmType.GetProperty("IsPlayingUpgradeOrFuseAnimation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_bmIsPlayingUpgradeOrFuseAnimProp?.GetValue(boardManager) is bool playing && playing)
                return true;

            if (_bmIsUpdatingBoardProp == null || !_bmIsUpdatingBoardProp.DeclaringType.IsInstanceOfType(boardManager))
                _bmIsUpdatingBoardProp = bmType.GetProperty("IsUpdatingBoard", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_bmIsUpdatingBoardProp?.GetValue(boardManager) is bool updating && updating)
                return true;

            if (_bmEnchantManagerField == null || !_bmEnchantManagerField.DeclaringType.IsInstanceOfType(boardManager))
                _bmEnchantManagerField = bmType.GetField("_enchantManager", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var enchMgr = _bmEnchantManagerField?.GetValue(boardManager);
            if (enchMgr != null && !(enchMgr is UnityEngine.Object euo && euo == null))
            {
                if (_enchantMgrIsEnchantingProp == null || !_enchantMgrIsEnchantingProp.DeclaringType.IsInstanceOfType(enchMgr))
                    _enchantMgrIsEnchantingProp = enchMgr.GetType().GetProperty("IsEnchanting", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_enchantMgrIsEnchantingProp?.GetValue(enchMgr) is bool enchanting && enchanting)
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 严格对齐原版 BoardManager.cs:3746：AppState.CurrentState is PedestalState pedestalState &amp;&amp; pedestalState.CanHandleCurrentUpgradeMessage。
    /// 非 PedestalState 一律返回 false；PedestalState 下属性/后端字段均不可解析时保守返回 true，防与基座接管冲突。
    /// </summary>
    private static bool IsPedestalHandlingCurrentUpgrade()
    {
        try
        {
            var appState = GameInspector.GetCurrentAppState();
            if (appState == null) return false;
            var stateType = appState.GetType();
            if (!string.Equals(stateType.Name, "PedestalState", StringComparison.Ordinal))
                return false;

            if (_pedestalCanHandleUpgradeProp == null || !_pedestalCanHandleUpgradeProp.DeclaringType.IsInstanceOfType(appState))
            {
                _pedestalCanHandleUpgradeProp = stateType.GetProperty(
                    "CanHandleCurrentUpgradeMessage",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            if (_pedestalCanHandleUpgradeProp?.GetValue(appState) is bool propVal)
                return propVal;

            if (_pedestalCanHandleUpgradeField == null || !_pedestalCanHandleUpgradeField.DeclaringType.IsInstanceOfType(appState))
            {
                _pedestalCanHandleUpgradeField = stateType.GetField(
                    "<CanHandleCurrentUpgradeMessage>k__BackingField",
                    BindingFlags.NonPublic | BindingFlags.Instance);
            }
            if (_pedestalCanHandleUpgradeField?.GetValue(appState) is bool fieldVal)
                return fieldVal;

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task DeferRecoverNonPedestalFuseableItemUpgradeVisualAsync(object boardManager, string cardId, int generation)
    {
        if (string.IsNullOrEmpty(cardId)) return;
        if (_pendingDeferredNonPedestalUpgrades.TryGetValue(cardId, out int existingGen) && existingGen == generation)
            return;
        _pendingDeferredNonPedestalUpgrades[cardId] = generation;

        try
        {
            const int pollIntervalMs = 50;
            const int requiredStableIdleMs = 200;
            const int maxTotalWaitMs = 12000;

            var totalSw = System.Diagnostics.Stopwatch.StartNew();
            var idleSw = new System.Diagnostics.Stopwatch();

            // 至少让出首轮事件循环，确保同包 CardDisposed 与前序融合/附魔状态全部落定
            await Task.Delay(pollIntervalMs);

            while (totalSw.ElapsedMilliseconds < maxTotalWaitMs)
            {
                if (generation != Volatile.Read(ref _uiRefreshGeneration))
                    return;

                int outcome = 0; // 0=继续等待, 1=已完成, 2=中止
                var tcs = new TaskCompletionSource<int>();
                PostToMainThread(() =>
                {
                    try
                    {
                        if (generation != Volatile.Read(ref _uiRefreshGeneration)
                            || boardManager == null
                            || (boardManager is UnityEngine.Object buo && buo == null))
                        {
                            outcome = 2;
                            return;
                        }

                        if (IsBoardBusyForCardUpgrade(boardManager))
                        {
                            idleSw.Reset();
                            outcome = 0;
                            return;
                        }

                        if (!idleSw.IsRunning)
                        {
                            idleSw.Start();
                            outcome = 0;
                            return;
                        }

                        if (idleSw.ElapsedMilliseconds >= requiredStableIdleMs)
                        {
                            TryRecoverNonPedestalFuseableItemUpgradeVisual(cardId, "DeferredAfterBusy");
                            outcome = 1;
                            return;
                        }

                        outcome = 0;
                    }
                    catch
                    {
                        outcome = 2;
                    }
                    finally
                    {
                        tcs.TrySetResult(outcome);
                    }
                });

                int status = await tcs.Task;
                if (status != 0)
                    return;

                await Task.Delay(pollIntervalMs);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.DeferRecoverNonPedestalFuseableItemUpgradeVisualAsync: " + ex.Message);
        }
        finally
        {
            if (_pendingDeferredNonPedestalUpgrades.TryGetValue(cardId, out int curGen) && curGen == generation)
                _pendingDeferredNonPedestalUpgrades.TryRemove(cardId, out _);
        }
    }

    private static void TryRecoverNonPedestalFuseableItemUpgradeVisual(string cardId, string triggerTag)
    {
        if (string.IsNullOrEmpty(cardId)) return;
        try
        {
            if (IsPedestalHandlingCurrentUpgrade()) return;

            var entities = GameInspector.GetDataEntities();
            var lookup = GameInspector.GetDataLookup();
            if (entities == null || lookup == null) return;

            var iid = new InstanceId(cardId);
            if (!entities.Contains(iid)) return;
            var entity = entities[iid];
            if (entity == null) return;
            if (!string.Equals(entity.GetType().Name, "ItemCard", StringComparison.Ordinal)) return;

            if (!TryEvaluateCardCanFuse(entity)) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod(
                "GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { entity });
            if (ctrl == null || (ctrl is UnityEngine.Object cuo && cuo == null)) return;
            if (!string.Equals(ctrl.GetType().Name, "ItemController", StringComparison.Ordinal)) return;

            TryPlayItemCardUpgradeVfx(ctrl);
            ForceRefreshItemControllerUi(cardId);
            TryInvokeBoardManagerRefreshFusionSafe();
            int fixedCount = Interlocked.Increment(ref _nonPedestalFuseableUpgradeFixedCount);
            BazaarLauncherPlugin.Log?.LogInfo(
                $"CompatAuditPatch[Bug3]: 非基座接管态升阶后命中 CanFuse()==true 漏刷分支 (card={cardId}, path={triggerTag}, count={fixedCount})，已补播升级 VFX、强制刷新 ItemController UI 并调用 RefreshFusion()");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryRecoverNonPedestalFuseableItemUpgradeVisual: " + ex.Message);
        }
    }

    private static bool TryEvaluateCardCanFuse(object cardEntity)
    {
        if (cardEntity == null) return false;
        try
        {
            if (_cardExtensionsCanFuseMethod == null)
            {
                var extType = GameInspector.FindTypeSafe("TheBazaar.CardExtensions", "CardExtensions");
                if (extType != null)
                {
                    _cardExtensionsCanFuseMethod = extType
                        .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "CanFuse" && m.GetParameters().Length == 1 && m.ReturnType == typeof(bool));
                }
            }
            if (_cardExtensionsCanFuseMethod == null) return false;
            return _cardExtensionsCanFuseMethod.Invoke(null, new[] { cardEntity }) is bool canFuse && canFuse;
        }
        catch
        {
            return false;
        }
    }

    private static void TryPlayItemCardUpgradeVfx(object itemCtrl)
    {
        if (itemCtrl == null || (itemCtrl is UnityEngine.Object uo && uo == null)) return;
        try
        {
            var ctrlType = itemCtrl.GetType();
            if (_cardCtrlVfxControllerProp == null || !_cardCtrlVfxControllerProp.DeclaringType.IsInstanceOfType(itemCtrl))
            {
                _cardCtrlVfxControllerProp = ctrlType.GetProperty("VFXController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
            }
            object vfxCtrl = _cardCtrlVfxControllerProp?.GetValue(itemCtrl);
            if (vfxCtrl == null || (vfxCtrl is UnityEngine.Object vuo1 && vuo1 == null))
            {
                if (_itemCtrlCardVfxControllerProp == null || !_itemCtrlCardVfxControllerProp.DeclaringType.IsInstanceOfType(itemCtrl))
                {
                    _itemCtrlCardVfxControllerProp = ctrlType.GetProperty("CardVFXController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
                }
                vfxCtrl = _itemCtrlCardVfxControllerProp?.GetValue(itemCtrl);
            }
            if (vfxCtrl == null || (vfxCtrl is UnityEngine.Object vuo2 && vuo2 == null)) return;

            if (_vfxPlayCardUpgradeMethod == null || !_vfxPlayCardUpgradeMethod.DeclaringType.IsInstanceOfType(vfxCtrl))
            {
                _vfxPlayCardUpgradeMethod = vfxCtrl.GetType().GetMethod("PlayCardUpgradeVFX", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            }
            _vfxPlayCardUpgradeMethod?.Invoke(vfxCtrl, null);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryPlayItemCardUpgradeVfx: " + ex.Message);
        }
    }

    private static void SchedulePedestalVisualTierReconcile(string targetCardId, params int[] delaysMs)
    {
        if (delaysMs == null || delaysMs.Length == 0) return;
        try
        {
            int gen = Volatile.Read(ref _uiRefreshGeneration);
            for (int i = 0; i < delaysMs.Length; i++)
            {
                int delay = delaysMs[i];
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (gen != Volatile.Read(ref _uiRefreshGeneration)) return;
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        if (gen != Volatile.Read(ref _uiRefreshGeneration)) return;
                        ReconcilePedestalUpgradedItemVisuals(targetCardId, $"PedestalTimeoutReconcile({delay}ms)", scanAllPlayerItems: true);
                    });
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static bool TryGetItemControllerUiTier(object itemCtrl, out ETier? uiTier)
    {
        uiTier = null;
        if (itemCtrl == null || (itemCtrl is UnityEngine.Object uo && uo == null)) return false;
        try
        {
            var t = itemCtrl.GetType();
            if (_itemCtrlVisualsProp == null || !_itemCtrlVisualsProp.DeclaringType.IsInstanceOfType(itemCtrl))
            {
                _itemCtrlVisualsProp = t.GetProperty("VisualsController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            object visuals = _itemCtrlVisualsProp?.GetValue(itemCtrl);
            if (visuals == null)
            {
                if (_itemCtrlVisualsField == null || !_itemCtrlVisualsField.DeclaringType.IsInstanceOfType(itemCtrl))
                {
                    _itemCtrlVisualsField = FindFieldInHierarchy(t, "visualsController");
                }
                visuals = _itemCtrlVisualsField?.GetValue(itemCtrl);
            }
            if (visuals == null || (visuals is UnityEngine.Object vuo && vuo == null)) return false;

            if (_ivcCurrentTierField == null || !_ivcCurrentTierField.DeclaringType.IsInstanceOfType(visuals))
            {
                _ivcCurrentTierField = visuals.GetType().GetField("currentTier", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            }
            if (_ivcCurrentTierField == null) return false;

            object rawTier = _ivcCurrentTierField.GetValue(visuals);
            if (rawTier is ETier et)
            {
                uiTier = et;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P1-13（RC-PEDESTAL-VISUAL-UPDATE-DROPPED）：检测玩家 ItemController 的视觉阶（ItemVisualsController.currentTier）
    /// 与逻辑阶（CardData.Tier）是否一致；若不一致则解除视觉锁定并强制调用 UpdateCard() 刷新 3D 边框、伤害与卖价。
    /// </summary>
    private static void ReconcilePedestalUpgradedItemVisuals(string preferredInstanceId, string reason, bool scanAllPlayerItems = true)
    {
        try
        {
            var run = GameInspector.GetDataRun();
            var player = run != null ? GameInspector.GetMember(run, "Player") : null;
            var lookup = GameInspector.GetDataLookup();
            if (player == null || lookup == null) return;

            int refreshed = 0;

            void CheckAndRefreshController(object ctrl, object cardData)
            {
                if (ctrl == null || (ctrl is UnityEngine.Object cuo && cuo == null)) return;
                if (!string.Equals(ctrl.GetType().Name, "ItemController", StringComparison.Ordinal)) return;
                if (cardData == null) cardData = GameInspector.GetMember(ctrl, "CardData");
                if (cardData == null) return;
                if (GameInspector.GetMember(cardData, "Tier") is not ETier logicalTier) return;

                if (!TryGetItemControllerUiTier(ctrl, out ETier? uiTier)) return;
                if (uiTier.HasValue && uiTier.Value == logicalTier) return;

                string iid = GameInspector.GetMember(cardData, "InstanceId")?.ToString() ?? "";
                if (IsItemAnimatorBusyWithPlayableGraph(ctrl))
                {
                    if (!string.IsNullOrEmpty(iid))
                    {
                        int gen = Volatile.Read(ref _uiRefreshGeneration);
                        _ = DeferForceRefreshItemControllerUiAsync(iid, gen);
                    }
                    return;
                }

                ApplyItemControllerUiRefreshNow(ctrl);
                refreshed++;
                Interlocked.Increment(ref _pedestalVisualTierFixedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[P1-13]: 检测到 ItemController 视觉阶滞后 (card={iid}, uiTier={uiTier?.ToString() ?? "null"}, logicalTier={logicalTier}, reason={reason})，已强制调用 UpdateCard()");
            }

            if (!string.IsNullOrEmpty(preferredInstanceId))
            {
                var targetCtrl = ResolveLiveCardControllerForUiRefresh(preferredInstanceId);
                if (targetCtrl != null)
                {
                    CheckAndRefreshController(targetCtrl, null);
                }
            }

            if (scanAllPlayerItems && GameInspector.GetMember(lookup, "CardControllerDictionary") is IDictionary dict)
            {
                foreach (DictionaryEntry kv in dict)
                {
                    var cardObj = kv.Key;
                    var ctrl = kv.Value;
                    if (cardObj == null || ctrl == null) continue;
                    if (!ReferenceEquals(GameInspector.GetMember(cardObj, "Owner"), player)) continue;
                    if (GameInspector.GetMember(cardObj, "Type") is not ECardType ct || ct != ECardType.Item) continue;
                    CheckAndRefreshController(ctrl, cardObj);
                }
            }

            if (refreshed > 0)
            {
                TryInvokeBoardManagerRefreshFusionSafe();
                if (!IsInPedestalContext())
                {
                    _lastPedestalUpgradedCardId = null;
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ReconcilePedestalUpgradedItemVisuals: " + ex.Message);
        }
    }

    /// <summary>
    /// B146：物品升级补播特效或视觉阶刷新后安全调用原版 <c>BoardManager.RefreshFusion()</c>，
    /// 及时熄灭过期的可融合高亮 <c>FusionCardGlareVFX</c> 残留。
    /// </summary>
    private static void TryInvokeBoardManagerRefreshFusionSafe()
    {
        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            if (bm == null || (bm is UnityEngine.Object buo && buo == null)) return;
            _uafBmRefreshFusionMethod ??= AccessTools.Method(bm.GetType(), "RefreshFusion", Type.EmptyTypes);
            _uafBmRefreshFusionMethod?.Invoke(bm, null);
        }
        catch { }
    }

    // ── P0-17：祭坛提交拒单/命令失败/状态同步回弹/异常离场解砖 ─────────────────

    private static void PatchPedestalRejectionRecovery(SafeHarmonyPatcher patcher)
    {
        try
        {
            var cardCtrlType = _cardCtrlBaseType ?? GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
            if (cardCtrlType != null)
            {
                _cardCtrlEnableMovementMethod ??= AccessTools.Method(cardCtrlType, "EnableMovement", new[] { typeof(bool) });
                _cardCtrlMovementEnabledField ??= FindFieldInHierarchy(cardCtrlType, "movementEnabled");
                _cardCtrlAnimatorField ??= FindFieldInHierarchy(cardCtrlType, "Animator");
                _cardCtrlAnimatorProp ??= cardCtrlType.GetProperty("Animator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
            }

            var itemCtrlType = GameInspector.FindTypeSafe("ItemController", "TheBazaar.ItemController");
            if (itemCtrlType != null)
            {
                _itemCtrlMoveBackMethod ??= AccessTools.Method(itemCtrlType, "MoveBack", Type.EmptyTypes);
            }

            var cmdType = GameInspector.FindTypeSafe("TheBazaar.Cmd");
            if (cmdType != null)
            {
                _cmdIsProcessingField = cmdType.GetField("_isProcessing", BindingFlags.NonPublic | BindingFlags.Instance);

                var sendCommit = AccessTools.Method(cmdType, "SendCommitToPedestal", new[] { typeof(InstanceId) })
                    ?? AccessTools.Method(cmdType, "SendCommitToPedestal");
                if (sendCommit != null && patcher.TryPatchMethod(
                    sendCommit,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SendCommitToPedestalPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SendCommitToPedestalFinalizer)),
                    optional: true,
                    label: "Cmd.SendCommitToPedestal"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var execAndProcess = cmdType
                    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "ExecuteAndProcess" && typeof(Task).IsAssignableFrom(m.ReturnType));
                if (execAndProcess != null && patcher.TryPatchMethod(
                    execAndProcess,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CmdExecuteAndProcessPostfix)),
                    optional: true,
                    label: "Cmd.ExecuteAndProcess"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            var nmType = GameInspector.FindTypeSafe("Networking.NetworkManager");
            if (nmType != null)
            {
                var handleCmdErr = AccessTools.Method(nmType, "HandleCommandErrorMessage", new[] { typeof(NetMessageError) });
                if (handleCmdErr != null && patcher.TryPatchMethod(
                    handleCmdErr,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(NetworkManagerHandleCommandErrorPostfix)),
                    optional: true,
                    label: "NetworkManager.HandleCommandErrorMessage"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var handleCmdFail = AccessTools.Method(nmType, "HandleCommandFailure", new[] { typeof(Exception) });
                if (handleCmdFail != null && patcher.TryPatchMethod(
                    handleCmdFail,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(NetworkManagerHandleCommandFailurePostfix)),
                    optional: true,
                    label: "NetworkManager.HandleCommandFailure"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var handleRecFail = AccessTools.Method(nmType, "HandleRecoveryFailure", new[] { typeof(string) });
                if (handleRecFail != null && patcher.TryPatchMethod(
                    handleRecFail,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(NetworkManagerHandleRecoveryFailurePostfix)),
                    optional: true,
                    label: "NetworkManager.HandleRecoveryFailure"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // 关键：当服务端返回 NetMessageAggregate([NetMessageError, NetMessageGameStateSync]) 时，
            // Cmd.ExecuteAndProcess 不会调用 NetworkManager.HandleCommandErrorMessage，而是经 NetMessageProcessor 分发至 AppState.OnErrorMessageReceived
            var appStateType = GameInspector.FindTypeSafe("TheBazaar.AppState");
            _appStateSemaphoreField = appStateType?.GetField("_stateSemaphore", BindingFlags.NonPublic | BindingFlags.Static);
            _appStateCachedCombatSimField = appStateType?.GetField("_cachedCombatSim", BindingFlags.NonPublic | BindingFlags.Static);

            var onErrMsg = appStateType == null ? null : AccessTools.Method(appStateType, "OnErrorMessageReceived", new[] { typeof(NetMessageError) });
            if (onErrMsg != null && patcher.TryPatchMethod(
                onErrMsg,
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(AppStateOnErrorMessageReceivedPostfix)),
                optional: true,
                label: "AppState.OnErrorMessageReceived"))
            {
                _pedestalHintsPatchedCount++;
            }

            // P1-2：记录 SelectEncounterCommand 发包前脏写的 Data.CurrentEncounterId，服务端报错未切态时安全回滚
            var selectEncounterCmd = appStateType == null ? null : AccessTools.Method(appStateType, "SelectEncounterCommand", new[] { typeof(InstanceId) });
            if (selectEncounterCmd != null && patcher.TryPatchMethod(
                selectEncounterCmd,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(AppStateSelectEncounterCommandTrackPrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(AppStateSelectEncounterCommandTrackPostfix)),
                optional: true,
                label: "AppState.SelectEncounterCommand.DirtyIdTrack"))
            {
                _pedestalHintsPatchedCount++;
            }

            var gshType = GameInspector.FindTypeSafe("TheBazaar.GameStateHandler");
            var gshHandle = gshType == null ? null : AccessTools.Method(gshType, "HandleMessage", new[] { typeof(NetMessageGameStateSync) });
            if (gshHandle != null && typeof(Task).IsAssignableFrom(gshHandle.ReturnType) && patcher.TryPatchMethod(
                gshHandle,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameStateHandlerHandleMessagePrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameStateHandlerHandleMessagePostfix)),
                optional: true,
                label: "GameStateHandler.HandleMessage"))
            {
                _pedestalHintsPatchedCount++;
            }

            // P1-1：CardController.CanBeClicked 清理已失活/被 DOKill 杀死的僵尸 MoveSequence，避免永久静默拒点
            var ccMoveSeqType = typeof(CardController);
            _ccMoveSequenceField = ccMoveSeqType.GetField("MoveSequence", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var canBeClicked = AccessTools.Method(ccMoveSeqType, "CanBeClicked", new[] { typeof(UnityEngine.EventSystems.PointerEventData) });
            if (canBeClicked != null && _ccMoveSequenceField != null && patcher.TryPatchMethod(
                canBeClicked,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardControllerCanBeClickedMoveSeqGuardPrefix)),
                optional: true,
                label: "CardController.CanBeClicked.StaleMoveSeqGuard"))
            {
                _pedestalHintsPatchedCount++;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchPedestalRejectionRecovery: " + ex.Message);
        }
    }

    private static bool IsObservedBoardSyncActiveSafe()
    {
        try
        {
            return _bmIsObservedBoardSyncActiveMethod != null
                && _bmIsObservedBoardSyncActiveMethod.Invoke(null, null) is bool active
                && active;
        }
        catch
        {
            return false;
        }
    }

    private static void ResetPendingPedestalCommitTracking()
    {
        Interlocked.Increment(ref _pedestalCommitGeneration);
        _hasPendingPedestalCommit = false;
        _pedestalCommitInFlight = false;
        _pendingPedestalItemCtrlRef = null;
        _pendingPedestalCardId = default;
    }

    private static void ClearPendingPedestalCommitTracking()
    {
        _hasPendingPedestalCommit = false;
        _pedestalCommitInFlight = false;
        _pendingPedestalItemCtrlRef = null;
        _pendingPedestalCardId = default;
    }

    private static void TrackPendingPedestalCommit(InstanceId cardId, object itemController, bool markInFlight)
    {
        Interlocked.Increment(ref _pedestalCommitGeneration);
        _hasPendingPedestalCommit = true;
        if (markInFlight)
        {
            _pedestalCommitInFlight = true;
        }
        if (cardId != default)
        {
            if (_pendingPedestalCardId != default && _pendingPedestalCardId != cardId)
            {
                _pendingPedestalItemCtrlRef = null;
            }
            _pendingPedestalCardId = cardId;
        }

        if (itemController != null && !(itemController is UnityEngine.Object uo && uo == null))
        {
            _pendingPedestalItemCtrlRef = new WeakReference<object>(itemController);
            if (_pendingPedestalCardId == default)
            {
                var cardData = GameInspector.GetMember(itemController, "CardData");
                if (cardData is ICard ic)
                {
                    _pendingPedestalCardId = ic.GetInstanceId();
                }
            }
        }
        else if (cardId != default)
        {
            var resolved = ResolveItemControllerByInstanceId(cardId);
            if (resolved != null)
            {
                _pendingPedestalItemCtrlRef = new WeakReference<object>(resolved);
            }
        }
    }

    private static object ResolveItemControllerByInstanceId(InstanceId cardId)
    {
        if (cardId == default) return null;
        try
        {
            var entities = GameInspector.GetDataEntities();
            var lookup = GameInspector.GetDataLookup();
            if (entities != null && lookup != null && entities.Contains(cardId))
            {
                var entity = entities[cardId];
                if (entity != null)
                {
                    _getCardControllerMethod ??= lookup.GetType().GetMethod(
                        "GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { entity });
                    if (ctrl != null && !(ctrl is UnityEngine.Object uo && uo == null))
                    {
                        return ctrl;
                    }
                }
            }

            if (lookup != null && GameInspector.GetMember(lookup, "CardControllerDictionary") is IDictionary dict)
            {
                foreach (DictionaryEntry kv in dict)
                {
                    if (kv.Key is ICard ic && ic.GetInstanceId() == cardId)
                    {
                        var ctrl = kv.Value;
                        if (ctrl != null && !(ctrl is UnityEngine.Object uo && uo == null))
                        {
                            return ctrl;
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static bool IsUpgradeOrEnchantAnimationActivelyPlaying(object boardManager)
    {
        if (boardManager == null || (boardManager is UnityEngine.Object bmUo && bmUo == null))
            return false;
        try
        {
            if (_bmIsPlayingUpgradeOrFuseAnimProp?.GetValue(boardManager) is bool playing && playing)
                return true;

            var enchMgr = _bmEnchantManagerField?.GetValue(boardManager);
            if (enchMgr != null && !(enchMgr is UnityEngine.Object emUo && emUo == null))
            {
                _enchantMgrIsEnchantingProp ??= enchMgr.GetType().GetProperty("IsEnchanting", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_enchantMgrIsEnchantingProp?.GetValue(enchMgr) is bool enchanting && enchanting)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsPedestalProcessingFlagStuck(object boardManager = null)
    {
        try
        {
            boardManager ??= GameInspector.GetBoardManagerCached();
            if (boardManager == null || (boardManager is UnityEngine.Object bmUo && bmUo == null))
                return false;
            if (_bmIsProcessingUpgradeProp?.GetValue(boardManager) is not bool isProc || !isProc)
                return false;
            return !IsUpgradeOrEnchantAnimationActivelyPlaying(boardManager);
        }
        catch
        {
            return false;
        }
    }

    private static bool ClearBoardUpgradeOrFuseOrEnchantProcessing(object boardManager = null)
    {
        try
        {
            boardManager ??= GameInspector.GetBoardManagerCached();
            if (boardManager == null || (boardManager is UnityEngine.Object bmUo && bmUo == null))
                return false;

            if (IsUpgradeOrEnchantAnimationActivelyPlaying(boardManager))
                return false;

            bool wasSet = _bmIsProcessingUpgradeProp?.GetValue(boardManager) is bool b && b;
            if (!wasSet) return false;

            if (_bmClearUpgradeOrFuseOrEnchantMethod != null)
            {
                _bmClearUpgradeOrFuseOrEnchantMethod.Invoke(boardManager, null);
                return true;
            }

            if (_bmIsProcessingUpgradeSetter != null)
            {
                _bmIsProcessingUpgradeSetter.Invoke(boardManager, new object[] { false });
                return true;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ClearBoardUpgradeOrFuseOrEnchantProcessing: " + ex.Message);
        }
        return false;
    }

    private static bool RestoreItemControllerMovementAndMoveBack(object ctrl, bool onlyIfMovementDisabled = false)
    {
        if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null))
            return false;
        try
        {
            var ctrlType = ctrl.GetType();
            var enableMethod = _cardCtrlEnableMovementMethod != null && _cardCtrlEnableMovementMethod.DeclaringType.IsInstanceOfType(ctrl)
                ? _cardCtrlEnableMovementMethod
                : AccessTools.Method(ctrlType, "EnableMovement", new[] { typeof(bool) });

            if (onlyIfMovementDisabled)
            {
                var movField = _cardCtrlMovementEnabledField != null && _cardCtrlMovementEnabledField.DeclaringType.IsInstanceOfType(ctrl)
                    ? _cardCtrlMovementEnabledField
                    : FindFieldInHierarchy(ctrlType, "movementEnabled");
                if (movField?.GetValue(ctrl) is bool enabled && enabled)
                {
                    return false;
                }
            }

            // 必须先 EnableMovement(true)，否则 ItemController.MoveBack() 内部的 if (movementEnabled) 会直接跳过归位
            enableMethod?.Invoke(ctrl, new object[] { true });

            var moveBackMethod = _itemCtrlMoveBackMethod != null && _itemCtrlMoveBackMethod.DeclaringType.IsInstanceOfType(ctrl)
                ? _itemCtrlMoveBackMethod
                : AccessTools.Method(ctrlType, "MoveBack", Type.EmptyTypes);
            moveBackMethod?.Invoke(ctrl, null);
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RestoreItemControllerMovementAndMoveBack: " + ex.Message);
            return false;
        }
    }

    private static void RecoverPendingPedestalCommit(string reason)
    {
        PostToMainThread(() => RecoverPendingPedestalCommitOnMainThread(reason));
    }

    private static void RecoverPendingPedestalCommitIfGenerationMatches(int generation, string reason)
    {
        if (generation != Volatile.Read(ref _pedestalCommitGeneration))
            return;
        if (!_pedestalCommitInFlight && !_hasPendingPedestalCommit)
            return;
        PostToMainThread(() =>
        {
            if (generation != Volatile.Read(ref _pedestalCommitGeneration))
                return;
            if (!_pedestalCommitInFlight && !_hasPendingPedestalCommit)
                return;
            RecoverPendingPedestalCommitOnMainThread(reason);
        });
    }

    private static void RecoverPendingPedestalCommitOnMainThread(string reason)
    {
        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            bool hadPending = _hasPendingPedestalCommit || _pedestalCommitInFlight;
            bool flagStuck = IsPedestalProcessingFlagStuck(bm);
            if (!hadPending && !flagStuck)
                return;

            object targetCtrl = null;
            if (_pendingPedestalItemCtrlRef != null
                && _pendingPedestalItemCtrlRef.TryGetTarget(out var cachedCtrl)
                && cachedCtrl != null
                && !(cachedCtrl is UnityEngine.Object cuo && cuo == null))
            {
                targetCtrl = cachedCtrl;
            }

            InstanceId cardId = _pendingPedestalCardId;
            if (targetCtrl == null && cardId != default)
            {
                targetCtrl = ResolveItemControllerByInstanceId(cardId);
            }

            // 先清理待处理态，确保可重入安全；短暂保留 cardId 供紧随其后的 NetMessageGameStateSync 做二次核验
            _hasPendingPedestalCommit = false;
            _pedestalCommitInFlight = false;
            _pendingPedestalItemCtrlRef = null;
            _pendingPedestalCardId = default;
            if (cardId != default)
            {
                _lastRecoveredPedestalCardId = cardId;
                _hasLastRecoveredPedestalCardId = true;
                _lastRecoveredPedestalAt = Time.unscaledTime;
            }

            bool restoredItem = RestoreItemControllerMovementAndMoveBack(targetCtrl, onlyIfMovementDisabled: false);
            bool clearedFlag = ClearBoardUpgradeOrFuseOrEnchantProcessing(bm);

            if (restoredItem || clearedFlag || hadPending)
            {
                int cnt = Interlocked.Increment(ref _pedestalCommitRecoveredCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[P0-17]: 祭坛提交拒单/异常中断已解砖 (reason={reason}, cardId={cardId}, restoredItem={restoredItem}, clearedProcessingFlag={clearedFlag}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RecoverPendingPedestalCommitOnMainThread: " + ex.Message);
        }
    }

    private static void ItemDroppedOnPedestalHandlerPostfix(object controller)
    {
        try
        {
            if (controller == null || (controller is UnityEngine.Object uo && uo == null))
                return;
            // 锦标赛观战回放触发的本地演出不发送 CommitToPedestal，避免误记为待提交命令
            if (IsObservedBoardSyncActiveSafe())
                return;
            if (!IsInPedestalContext())
                return;

            InstanceId cardId = default;
            var cardData = GameInspector.GetMember(controller, "CardData");
            if (cardData is ICard ic)
            {
                cardId = ic.GetInstanceId();
            }
            TrackPendingPedestalCommit(cardId, controller, markInFlight: false);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ItemDroppedOnPedestalHandlerPostfix: " + ex.Message);
        }
    }

    private static void SendCommitToPedestalPrefix(object __instance, InstanceId cardId)
    {
        bool wasAlreadyProcessing = false;
        _inSendCommitToPedestalCall = true;
        try
        {
            wasAlreadyProcessing = __instance != null
                && _cmdIsProcessingField?.GetValue(__instance) is bool proc
                && proc;
            TrackPendingPedestalCommit(cardId, null, markInFlight: true);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SendCommitToPedestalPrefix: " + ex.Message);
        }
        (_pedestalCmdWasBusyStack ??= new Stack<bool>(2)).Push(wasAlreadyProcessing);
    }

    private static Exception SendCommitToPedestalFinalizer(Exception __exception)
    {
        _inSendCommitToPedestalCall = false;
        bool wasAlreadyProcessing = false;
        if (_pedestalCmdWasBusyStack != null && _pedestalCmdWasBusyStack.Count > 0)
        {
            wasAlreadyProcessing = _pedestalCmdWasBusyStack.Pop();
        }

        if (__exception != null)
        {
            RecoverPendingPedestalCommit("SendCommitToPedestalException:" + __exception.GetType().Name);
        }
        else if (wasAlreadyProcessing)
        {
            // Cmd.ExecuteAndProcess 在 _isProcessing == true 时会直接忽略本次提交，立即解砖
            RecoverPendingPedestalCommit("SendCommitToPedestalIgnoredWhileBusy");
        }
        return __exception;
    }

    private static void CmdExecuteAndProcessPostfix(ref Task __result)
    {
        try
        {
            if (!_inSendCommitToPedestalCall || !_pedestalCommitInFlight)
                return;

            int gen = Volatile.Read(ref _pedestalCommitGeneration);
            if (__result == null || __result.IsCompleted)
            {
                RecoverPendingPedestalCommitIfGenerationMatches(gen, "CmdExecuteAndProcessCompletedSyncWithoutUpgrade");
                return;
            }

            __result = WrapPedestalCommitCommandTask(__result, gen);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CmdExecuteAndProcessPostfix: " + ex.Message);
        }
    }

    private static async Task WrapPedestalCommitCommandTask(Task inner, int generation)
    {
        try
        {
            await inner;
        }
        finally
        {
            RecoverPendingPedestalCommitIfGenerationMatches(generation, "CmdExecuteAndProcessCompletedWithoutUpgrade");
        }
    }

    private static void PedestalOnGameSimMessagePrefix(NetMessageGameSim message)
    {
        try
        {
            var events = message?.Data?.Events;
            if (events == null) return;

            bool hasUpgradeOrEnchant = false;
            bool hasOtherPedestalSuccess = false;
            bool hasCardRemoved = false;
            bool leavesPedestal = false;
            GameSimEventStateTransitioned lastTransition = null;
            for (int i = 0; i < events.Count; i++)
            {
                var evt = events[i];
                if (evt is GameSimEventCardUpgraded || evt is GameSimEventCardEnchanted)
                {
                    hasUpgradeOrEnchant = true;
                }
                else if (evt is GameSimEventCardTransformed || evt is GameSimEventPedestalActivated)
                {
                    hasOtherPedestalSuccess = true;
                }
                else if (evt is GameSimEventCardSold || evt is GameSimEventCardDisposed)
                {
                    hasCardRemoved = true;
                }
                else if (evt is GameSimEventStateTransitioned st)
                {
                    lastTransition = st;
                    if (st.ToState != ERunState.Pedestal)
                    {
                        leavesPedestal = true;
                    }
                }
            }

            // P2-32：捕获 Mod 链式祭坛（Pedestal -> Pedestal/Encounter）的下一跳有效 CurrentEncounterId，
            // 供原生 PedestalState.cs:66 清空 Data.CurrentEncounterId = null 后在 AppState.SetState 前写回
            if (lastTransition != null)
            {
                if (lastTransition.ToState is ERunState.Pedestal or ERunState.Encounter)
                {
                    Guid nextEncId = Guid.Empty;
                    if (!string.IsNullOrEmpty(lastTransition.CurrentEncounterId))
                    {
                        Guid.TryParse(lastTransition.CurrentEncounterId, out nextEncId);
                    }
                    if (nextEncId == Guid.Empty)
                    {
                        string runStateEncId = message?.Data?.CurrentState?.CurrentEncounterId;
                        if (!string.IsNullOrEmpty(runStateEncId))
                        {
                            Guid.TryParse(runStateEncId, out nextEncId);
                        }
                    }

                    if (nextEncId != Guid.Empty)
                    {
                        _pendingChainedPedestalTargetState = lastTransition.ToState;
                        _pendingChainedPedestalEncounterId = nextEncId;
                        _pendingChainedPedestalUntil = Time.unscaledTime + 12f;
                    }
                    else
                    {
                        _pendingChainedPedestalEncounterId = Guid.Empty;
                    }
                }
                else
                {
                    _pendingChainedPedestalEncounterId = Guid.Empty;
                }
            }

            if (hasUpgradeOrEnchant)
            {
                // 服务端已接受升阶/附魔提交，立即关闭挂起标记，由原生升阶/附魔动画结束后复位 IsProcessingUpgradeOrFuseOrEnchant
                ClearPendingPedestalCommitTracking();
            }
            else if (hasOtherPedestalSuccess)
            {
                // 变形祭坛（TPedestalBehaviorTransform 等）成功提交时发 PedestalActivated / CardTransformed 而非升阶/附魔事件：
                // 仅清除挂起追踪并归零 IsProcessingUpgradeOrFuseOrEnchant（防离场 10 秒死等），不对正要变形销毁的旧卡调用 MoveBack() 或误报拒单
                ClearPendingPedestalCommitTracking();
                ClearBoardUpgradeOrFuseOrEnchantProcessing();
            }
            else if (leavesPedestal && (_hasPendingPedestalCommit || IsPedestalProcessingFlagStuck()))
            {
                RecoverPendingPedestalCommit("PedestalStateTransitionedWithoutUpgrade");
            }
            else if (!leavesPedestal && hasCardRemoved)
            {
                // 若玩家在祭坛内卖掉最后一件合法可附魔/可作用物品，及时复检并补显退出按钮防止软锁
                SchedulePedestalNoValidCardExitCheck(GameInspector.GetBoardManagerCached(), null, "PedestalCardRemoved", 120, 400);
            }
        }
        catch { }
    }

    private static void AppStateSetStateChainedPedestalPrefix(ERunState runState)
    {
        try
        {
            if (_pendingChainedPedestalEncounterId == Guid.Empty) return;

            if (Time.unscaledTime > _pendingChainedPedestalUntil)
            {
                _pendingChainedPedestalEncounterId = Guid.Empty;
                return;
            }

            if (runState == _pendingChainedPedestalTargetState
                && (runState is ERunState.Pedestal or ERunState.Encounter))
            {
                Guid nextEncId = _pendingChainedPedestalEncounterId;
                _pendingChainedPedestalEncounterId = Guid.Empty;

                if (_dataCurrentEncounterIdProp == null)
                {
                    var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
                    _dataCurrentEncounterIdProp = dataType?.GetProperty("CurrentEncounterId", BindingFlags.Public | BindingFlags.Static);
                }

                if (_dataCurrentEncounterIdProp != null)
                {
                    var curVal = _dataCurrentEncounterIdProp.GetValue(null);
                    bool curMissing = curVal == null || (curVal is Guid g && g == Guid.Empty);
                    if (curMissing)
                    {
                        _dataCurrentEncounterIdProp.SetValue(null, (Guid?)nextEncId);
                        // 同步触发 BoardManager.TryLoadCurrentEncounterSO()，避免 PedestalState 移除 StateTransitioned 后残留旧基座 _encounterAssetDataSO
                        var bm = GameInspector.GetBoardManagerCached();
                        if (IsUnityObjectAlive(bm))
                        {
                            _bmTryLoadCurrentEncounterSoMethod ??= bm.GetType().GetMethod("TryLoadCurrentEncounterSO", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                            if (_bmTryLoadCurrentEncounterSoMethod != null && _bmTryLoadCurrentEncounterSoMethod.DeclaringType.IsInstanceOfType(bm))
                            {
                                _ = _bmTryLoadCurrentEncounterSoMethod.Invoke(bm, null) as Task;
                            }
                        }
                        BazaarLauncherPlugin.Log?.LogInfo(
                            $"CompatAuditPatch[P2-32]: 链式祭坛跳转在 AppState.SetState({runState}) 前写回下一跳 CurrentEncounterId={nextEncId}");
                    }
                }
            }
            else
            {
                _pendingChainedPedestalEncounterId = Guid.Empty;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.AppStateSetStateChainedPedestalPrefix: " + ex.Message);
        }
    }

    private static void TransformManagerOnCardTransformedPostfix()
    {
        try
        {
            var appStateName = GameInspector.GetAppStateName();
            if (appStateName is "CombatState" or "PVPCombatState" or "ReplayState")
                return;

            // P2-16：局外变形（TPedestalBehaviorTransform 等）触发后立即尝试清零 IsProcessingUpgradeOrFuseOrEnchant，
            // 并因 OnCombatCardTransformed 为 async void，补挂 650ms 主线程延迟复核确保 SpawnCardInstantly 完成后不会残留标志
            ClearBoardUpgradeOrFuseOrEnchantProcessing();
            int gen = Volatile.Read(ref _uiRefreshGeneration);
            _ = ClearUpgradeFlagAfterTransformDelayAsync(gen);
        }
        catch { }
    }

    private static async Task ClearUpgradeFlagAfterTransformDelayAsync(int generation)
    {
        try
        {
            await Task.Delay(650);
            if (generation != Volatile.Read(ref _uiRefreshGeneration))
                return;
            PostToMainThread(() =>
            {
                if (generation != Volatile.Read(ref _uiRefreshGeneration))
                    return;
                var appStateName = GameInspector.GetAppStateName();
                if (appStateName is "CombatState" or "PVPCombatState" or "ReplayState")
                    return;
                ClearBoardUpgradeOrFuseOrEnchantProcessing();
            });
        }
        catch { }
    }

    private static void PedestalOnExitPrefix(object __instance)
    {
        try
        {
            // PedestalState 未重写 OnExit()，AccessTools.Method 会挂到基类 AppState.OnExit()；必须按实例类型过滤，避免非祭坛态退出误触发
            if (__instance == null) return;
            bool isPedestal = (_pedestalStateType != null && _pedestalStateType.IsInstanceOfType(__instance))
                || string.Equals(__instance.GetType().Name, "PedestalState", StringComparison.Ordinal);
            if (!isPedestal) return;

            Interlocked.Increment(ref _pedestalExitCheckSeq);
            if (_hasPendingPedestalCommit || IsPedestalProcessingFlagStuck())
            {
                RecoverPendingPedestalCommit("PedestalState.OnExit");
            }
            // P2-16：离开 PedestalState 时无论挂起追踪是否已被变形事件提前清空，均兜底归零 IsProcessingUpgradeOrFuseOrEnchant
            ClearBoardUpgradeOrFuseOrEnchantProcessing();
            // P1-13：切出祭坛时兜底核验所有玩家 ItemController 的 uiTier 与 CardData.Tier 一致性，缺失刷新则强调 UpdateCard()
            ReconcilePedestalUpgradedItemVisuals(_lastPedestalUpgradedCardId, "PedestalState.OnExit", scanAllPlayerItems: true);
        }
        catch { }
    }

    private static void NetworkManagerHandleCommandErrorPostfix(NetMessageError message)
    {
        try
        {
            if (_hasPendingPedestalCommit || _pedestalCommitInFlight || (IsInPedestalContext() && IsPedestalProcessingFlagStuck()))
            {
                RecoverPendingPedestalCommit($"NetworkManager.HandleCommandErrorMessage({message?.ErrorType})");
            }
            TryClearDirtyCurrentEncounterIdOnError($"NetworkManager.HandleCommandErrorMessage({message?.ErrorType})");
        }
        catch { }
    }

    private static void NetworkManagerHandleCommandFailurePostfix(Exception error)
    {
        try
        {
            if (_hasPendingPedestalCommit || _pedestalCommitInFlight || (IsInPedestalContext() && IsPedestalProcessingFlagStuck()))
            {
                RecoverPendingPedestalCommit($"NetworkManager.HandleCommandFailure({error?.GetType().Name})");
            }
        }
        catch { }
    }

    private static void NetworkManagerHandleRecoveryFailurePostfix(string error)
    {
        try
        {
            if (_hasPendingPedestalCommit || _pedestalCommitInFlight || IsPedestalProcessingFlagStuck())
            {
                RecoverPendingPedestalCommit("NetworkManager.HandleRecoveryFailure");
            }
        }
        catch { }
    }

    private static void AppStateSelectEncounterCommandTrackPrefix(InstanceId instanceId)
    {
        try
        {
            if (TheBazaar.Data.Entities != null
                && TheBazaar.Data.Entities.TryGetValue(instanceId, out var card)
                && card != null)
            {
                _optimisticPrevEncounterId = TheBazaar.Data.CurrentEncounterId;
                _optimisticSelectedTemplateId = card.TemplateId;
                _optimisticStateAtSend = TheBazaar.Data.CurrentState != null
                    ? TheBazaar.Data.CurrentState.StateName
                    : (TheBazaar.AppState.CurrentState is TheBazaar.RunAppState ras ? ras.StateName : ERunState.Choice);
                _optimisticSelectedAtRealtime = Time.unscaledTime;
                _hasOptimisticSelectEncounter = true;
            }
        }
        catch { }
    }

    private static void AppStateSelectEncounterCommandTrackPostfix(bool __result)
    {
        if (!__result)
        {
            _hasOptimisticSelectEncounter = false;
        }
    }

    private static void AppStateOnErrorMessageReceivedPostfix(NetMessageError message)
    {
        try
        {
            if (_hasPendingPedestalCommit || _pedestalCommitInFlight || (IsInPedestalContext() && IsPedestalProcessingFlagStuck()))
            {
                RecoverPendingPedestalCommit($"AppState.OnErrorMessageReceived({message?.ErrorType})");
            }
            TryClearDirtyCurrentEncounterIdOnError($"AppState.OnErrorMessageReceived({message?.ErrorType})");
        }
        catch { }
    }

    /// <summary>
    /// P1-2：AppState.SelectEncounterCommand 发包前会乐观脏写 Data.CurrentEncounterId，
    /// 若服务端返回错误且未切换状态，安全回滚/清理脏写值，防止后续 CardController.UpdateData 将同模板选项误锁为 IsLockedToSocket=true。
    /// </summary>
    private static void TryClearDirtyCurrentEncounterIdOnError(string source)
    {
        try
        {
            Guid? curEncId = TheBazaar.Data.CurrentEncounterId;
            if (!curEncId.HasValue)
            {
                _hasOptimisticSelectEncounter = false;
                return;
            }

            var curEncCtrl = TheBazaar.Data.CurrentEncounterController;
            var curAppState = TheBazaar.AppState.CurrentState;
            var curDataState = TheBazaar.Data.CurrentState;

            // 路径 A：精确命中刚刚 SelectEncounterCommand 的发包前脏写，且服务端未切态、未真正进入该遭遇
            if (_hasOptimisticSelectEncounter
                && (Time.unscaledTime - _optimisticSelectedAtRealtime) <= 6.0f
                && curEncId.Value == _optimisticSelectedTemplateId)
            {
                bool dataUnchanged = curDataState == null || curDataState.StateName == _optimisticStateAtSend;
                bool appUnchanged = curAppState is not TheBazaar.RunAppState curRas || curRas.StateName == _optimisticStateAtSend;
                bool notEnteredTarget = !IsUnityObjectAlive(curEncCtrl)
                    || curEncCtrl.CardData == null
                    || curEncCtrl.CardData.TemplateId != _optimisticSelectedTemplateId;

                if (dataUnchanged && appUnchanged && notEnteredTarget)
                {
                    TheBazaar.Data.CurrentEncounterId = _optimisticPrevEncounterId;
                    _hasOptimisticSelectEncounter = false;
                    RecordCompatHackHit("P1-DirtyEncId", ref _dirtyCurrentEncounterIdClearedCount, source);
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[CompatAuditPatch] {source} 后检测到发包前脏写 Data.CurrentEncounterId={curEncId.Value} 且未切态，已安全回滚为 {(_optimisticPrevEncounterId?.ToString() ?? "null")}。");
                    return;
                }
            }

            // 路径 B：停留在纯选项态（Choice/LevelUp/TournamentPvpChoice）且无活跃遭遇控制器，直接清理残留脏值
            bool inChoiceSelectionAppState = curAppState is TheBazaar.ChoiceState
                or TheBazaar.LevelUpState
                or TheBazaar.TournamentPvpChoiceState;
            bool inChoiceSelectionDataState = curDataState == null
                || curDataState.StateName is ERunState.Choice or ERunState.LevelUp or ERunState.TournamentPvpChoice;

            if (!IsUnityObjectAlive(curEncCtrl) && inChoiceSelectionAppState && inChoiceSelectionDataState)
            {
                TheBazaar.Data.CurrentEncounterId = null;
                _hasOptimisticSelectEncounter = false;
                RecordCompatHackHit("P1-DirtyEncId", ref _dirtyCurrentEncounterIdClearedCount, source + ":ChoiceFallback");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[CompatAuditPatch] {source} 后在选项态 ({curAppState?.GetType().Name}) 检测到残留 Data.CurrentEncounterId={curEncId.Value} 且无活跃遭遇控制器，已安全清零。");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryClearDirtyCurrentEncounterIdOnError: " + ex.Message);
        }
    }

    private static void CardControllerCanBeClickedMoveSeqGuardPrefix(CardController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || _ccMoveSequenceField == null) return;
            if (_ccMoveSequenceField.GetValue(__instance) is DG.Tweening.Sequence seq
                && !DG.Tweening.TweenExtensions.IsActive(seq))
            {
                _ccMoveSequenceField.SetValue(__instance, null);
                RecordCompatHackHit("P1-MoveSeq", ref _staleMoveSequenceClearedCount, "ClearedInactiveMoveSequence");
            }
        }
        catch { }
    }

    private static void GameStateHandlerHandleMessagePrefix()
    {
        try
        {
            if (_hasPendingPedestalCommit || _pedestalCommitInFlight)
            {
                RecoverPendingPedestalCommit("GameStateSyncRollback:BeforeSync");
            }
            else if (IsInPedestalContext() && IsPedestalProcessingFlagStuck())
            {
                ClearBoardUpgradeOrFuseOrEnchantProcessing();
            }
        }
        catch { }
    }

    private static void GameStateHandlerHandleMessagePostfix(ref Task __result)
    {
        try
        {
            bool recentRecovery = _hasLastRecoveredPedestalCardId && (Time.unscaledTime - _lastRecoveredPedestalAt <= 3f);
            bool needPedestalVerify = _hasPendingPedestalCommit || _pedestalCommitInFlight || recentRecovery || IsPedestalProcessingFlagStuck();
            InstanceId verifyCardId = needPedestalVerify
                ? (_pendingPedestalCardId != default ? _pendingPedestalCardId : _lastRecoveredPedestalCardId)
                : default;

            if (__result == null || __result.IsCompleted)
            {
                if (needPedestalVerify)
                {
                    PostToMainThread(() => VerifyPedestalPostStateSyncRecovery(verifyCardId));
                }
                ScheduleAppStateReconcileAfterGameStateSync();
                return;
            }

            __result = WrapGameStateSyncPostActionsTask(__result, needPedestalVerify, verifyCardId);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.GameStateHandlerHandleMessagePostfix: " + ex.Message);
        }
    }

    private static async Task WrapGameStateSyncPostActionsTask(Task inner, bool needPedestalVerify, InstanceId verifyCardId)
    {
        try
        {
            await inner;
        }
        finally
        {
            if (needPedestalVerify)
            {
                PostToMainThread(() => VerifyPedestalPostStateSyncRecovery(verifyCardId));
            }
            ScheduleAppStateReconcileAfterGameStateSync();
        }
    }

    private static void ScheduleAppStateReconcileAfterGameStateSync()
    {
        int gen = Interlocked.Increment(ref _stateSyncAppStateReconcileGen);
        // 必须强制推迟至下一主线程帧（EnqueueNextFrame），确保外层 GameMessageHandler<T>.Handle 的 finally { IsProcessing = false; } 先落盘
        MainThreadDispatcher.EnqueueNextFrame(() => TryReconcileAppStateAfterGameStateSyncOnMain(gen, retryIndex: 0));
    }

    private static bool IsExplicitInteractiveRunState(ERunState state)
    {
        return state == ERunState.LevelUp
            || state == ERunState.Choice
            || state == ERunState.Encounter
            || state == ERunState.Loot
            || state == ERunState.Pedestal
            || state == ERunState.TournamentPvpChoice;
    }

    /// <summary>
    /// P0-2：GameStateHandler.HandleMessage 仅同步 Data 与卡牌视图、从未调用 AppState.SetState。
    /// 同步完成后延迟到下一主线程帧，在严格守卫（非战斗/非回放/非切态/非观战/防重入）下将滞留旧态的 AppState 对齐至 Data.CurrentState.StateName；
    /// 若遇 1 帧瞬态锁/过场标志，自动补最多 2 次短延迟重试（150ms / 400ms）防漏对齐。
    /// </summary>
    private static void TryReconcileAppStateAfterGameStateSyncOnMain(int gen, int retryIndex)
    {
        if (Volatile.Read(ref _stateSyncAppStateReconcileGen) != gen)
            return;

        if (Interlocked.CompareExchange(ref _stateSyncAppStateReconcileInFlight, 1, 0) != 0)
            return;

        bool releaseImmediately = true;
        try
        {
            if (IsObservedBoardSyncActiveSafe()) return;

            var dataStateObj = TheBazaar.Data.CurrentState;
            if (dataStateObj == null) return;

            ERunState dataState = dataStateObj.StateName;
            if (!IsExplicitInteractiveRunState(dataState)) return;

            var curAppState = TheBazaar.AppState.CurrentState;
            if (curAppState == null) return;

            string curAppTypeName = curAppState.GetType().Name;
            if (curAppState is TheBazaar.CombatState
                || curAppState is TheBazaar.PVPCombatState
                || curAppState is TheBazaar.ReplayState
                || curAppState is TheBazaar.EndRunVictoryState
                || curAppState is TheBazaar.EndRunDefeatState
                || string.Equals(curAppTypeName, "StartRunAppState", StringComparison.Ordinal)
                || string.Equals(curAppTypeName, "StartTournamentSpectateAppState", StringComparison.Ordinal))
            {
                return;
            }

            if (curAppState is not TheBazaar.RunAppState curRunAppState) return;
            if (curRunAppState.StateName == dataState) return;
            if (_appStateCachedCombatSimField?.GetValue(null) != null) return;

            // 严格避开活跃消息处理、正在进行的 SetState 切态信号量及棋盘过场；若仅为瞬态忙标志则短延迟重试最多 2 次
            bool transientBusy = TheBazaar.AppState.SimHandlersProcessing
                || (_appStateSemaphoreField?.GetValue(null) is SemaphoreSlim sem && sem.CurrentCount == 0)
                || IsBoardTransitioning()
                || (TheBazaar.Data.TransitionOut?.IsProcessing ?? false)
                || (TheBazaar.Data.TransitionIn?.IsProcessing ?? false);

            if (transientBusy)
            {
                if (retryIndex < 2)
                {
                    int delayMs = retryIndex == 0 ? 150 : 400;
                    int nextRetry = retryIndex + 1;
                    _ = Task.Delay(delayMs).ContinueWith(_ =>
                    {
                        if (Volatile.Read(ref _stateSyncAppStateReconcileGen) != gen) return;
                        MainThreadDispatcher.EnqueueNextFrame(() => TryReconcileAppStateAfterGameStateSyncOnMain(gen, nextRetry));
                    }, TaskScheduler.Default);
                }
                return;
            }

            RecordCompatHackHit("P0-StateSyncAlign", ref _stateSyncAppStateReconciledCount, $"{curRunAppState.StateName}->{dataState}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[CompatAuditPatch] GameStateSync 完成后检测到状态机分裂 (AppState={curRunAppState.StateName}, Data={dataState}, retry={retryIndex})，自动调用 AppState.SetState({dataState}) 对齐。");

            Task setTask = TheBazaar.AppState.SetState(dataState);
            if (setTask != null && !setTask.IsCompleted)
            {
                releaseImmediately = false;
                _ = setTask.ContinueWith(_ => Interlocked.Exchange(ref _stateSyncAppStateReconcileInFlight, 0), TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryReconcileAppStateAfterGameStateSyncOnMain: " + ex.Message);
        }
        finally
        {
            if (releaseImmediately)
            {
                Interlocked.Exchange(ref _stateSyncAppStateReconcileInFlight, 0);
            }
        }
    }

    private static void VerifyPedestalPostStateSyncRecovery(InstanceId verifyCardId)
    {
        try
        {
            if (_hasPendingPedestalCommit || _pedestalCommitInFlight)
            {
                RecoverPendingPedestalCommitOnMainThread("GameStateSyncRollback:AfterSync");
                return;
            }

            ClearBoardUpgradeOrFuseOrEnchantProcessing();
            if (verifyCardId != default)
            {
                var ctrl = ResolveItemControllerByInstanceId(verifyCardId);
                if (ctrl != null)
                {
                    RestoreItemControllerMovementAndMoveBack(ctrl, onlyIfMovementDisabled: true);
                }
            }
        }
        catch { }
    }

    // ── P1-27：BoardTransitionController 切板避让与 IsTransitioning Finalizer 兜底 ──

    private static void PatchBoardTransitionController(SafeHarmonyPatcher patcher)
    {
        try
        {
            _btcType = GameInspector.FindTypeSafe("TheBazaar.BoardTransitionController", "BoardTransitionController");
            if (_btcType == null) return;

            _btcIsTransitioningProp = _btcType.GetProperty("IsTransitioning", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _btcIsTransitioningSetter = _btcIsTransitioningProp?.GetSetMethod(nonPublic: true);
            _btcIsTransitioningBackingField = _btcType.GetField("<IsTransitioning>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);

            var prefix = AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardTransitionPrefix));
            var finalizer = AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardTransitionFinalizer));

            var mTransitionTo = AccessTools.Method(_btcType, "TransitionTo", new[] { typeof(string), typeof(string) })
                ?? _btcType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "TransitionTo" && typeof(Task).IsAssignableFrom(m.ReturnType));
            if (mTransitionTo != null && typeof(Task).IsAssignableFrom(mTransitionTo.ReturnType) && patcher.TryPatchMethod(
                mTransitionTo,
                prefix: prefix,
                finalizer: finalizer,
                optional: true,
                label: "BoardTransitionController.TransitionTo"))
            {
                _pedestalHintsPatchedCount++;
            }

            var mTransitionToPlayer = AccessTools.Method(_btcType, "TransitionToPlayerBoard", new[] { typeof(string) })
                ?? _btcType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "TransitionToPlayerBoard" && typeof(Task).IsAssignableFrom(m.ReturnType));
            if (mTransitionToPlayer != null && typeof(Task).IsAssignableFrom(mTransitionToPlayer.ReturnType) && patcher.TryPatchMethod(
                mTransitionToPlayer,
                prefix: prefix,
                finalizer: finalizer,
                optional: true,
                label: "BoardTransitionController.TransitionToPlayerBoard"))
            {
                _pedestalHintsPatchedCount++;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchBoardTransitionController: " + ex.Message);
        }
    }

    private static bool IsControllerTransitioning(object controller)
    {
        if (controller == null || _btcIsTransitioningProp == null) return false;
        try
        {
            return _btcIsTransitioningProp.GetValue(controller) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoardTransitioning(object boardManager = null)
    {
        try
        {
            if (Volatile.Read(ref _activeBoardTransitionCount) > 0)
                return true;

            boardManager ??= GameInspector.GetBoardManagerCached();
            if (boardManager == null || (boardManager is UnityEngine.Object bmUo && bmUo == null) || _bmBoardTransitionField == null)
                return false;

            var btc = _bmBoardTransitionField.GetValue(boardManager);
            return IsControllerTransitioning(btc);
        }
        catch
        {
            return false;
        }
    }

    private static void ResetBoardTransitionFlagIfStuck(object controller, string methodName)
    {
        if (controller == null) return;
        try
        {
            if (!IsControllerTransitioning(controller))
                return;

            bool resetOk = false;
            if (_btcIsTransitioningSetter != null)
            {
                _btcIsTransitioningSetter.Invoke(controller, new object[] { false });
                resetOk = true;
            }
            else if (_btcIsTransitioningBackingField != null)
            {
                _btcIsTransitioningBackingField.SetValue(controller, false);
                resetOk = true;
            }

            if (resetOk)
            {
                int cnt = Interlocked.Increment(ref _boardTransitionResetCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[P1-27]: BoardTransitionController.{methodName} 异常或提前退出，已兜底归零 IsTransitioning = false (count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ResetBoardTransitionFlagIfStuck: " + ex.Message);
        }
    }

    private static void BoardTransitionPrefix(object __instance)
    {
        bool wasAlreadyTransitioning = false;
        try
        {
            wasAlreadyTransitioning = IsControllerTransitioning(__instance);
        }
        catch { }
        (_boardTransitionWasAlreadyRunningStack ??= new Stack<bool>(2)).Push(wasAlreadyTransitioning);
    }

    private static Exception BoardTransitionFinalizer(object __instance, MethodBase __originalMethod, Exception __exception, ref Task __result)
    {
        bool wasAlreadyTransitioning = false;
        if (_boardTransitionWasAlreadyRunningStack != null && _boardTransitionWasAlreadyRunningStack.Count > 0)
        {
            wasAlreadyTransitioning = _boardTransitionWasAlreadyRunningStack.Pop();
        }

        // 若调用前外层切板已在进行中，本次重入调用会直接返回，绝不可误清外层 IsTransitioning
        if (wasAlreadyTransitioning)
            return __exception;

        string methodName = __originalMethod?.Name ?? "Transition";
        if (__exception != null || __result == null)
        {
            ResetBoardTransitionFlagIfStuck(__instance, methodName);
            return __exception;
        }

        if (__result.IsCompleted)
        {
            // async Task 状态机内若在首个 await 前同步抛错/取消，Roslyn 会返回已 Faulted/Canceled 的 Task
            ResetBoardTransitionFlagIfStuck(__instance, methodName);
            return __exception;
        }

        __result = WrapBoardTransitionTask(__result, __instance, methodName);
        return __exception;
    }

    private static async Task WrapBoardTransitionTask(Task inner, object controller, string methodName)
    {
        Interlocked.Increment(ref _activeBoardTransitionCount);
        try
        {
            await inner;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning(
                $"CompatAuditPatch[P1-27]: BoardTransitionController.{methodName} 异步切板异常: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _activeBoardTransitionCount);
            PostToMainThread(() => ResetBoardTransitionFlagIfStuck(controller, methodName));
        }
    }

    private static bool IsItemAnimatorBusyWithPlayableGraph(object ctrl)
    {
        if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null)) return false;
        try
        {
            object animatorObj = null;
            var animField = _cardCtrlAnimatorField != null && _cardCtrlAnimatorField.DeclaringType.IsInstanceOfType(ctrl)
                ? _cardCtrlAnimatorField
                : FindFieldInHierarchy(ctrl.GetType(), "Animator");
            if (animField != null)
            {
                animatorObj = animField.GetValue(ctrl);
            }
            else
            {
                var animProp = _cardCtrlAnimatorProp != null && _cardCtrlAnimatorProp.DeclaringType.IsInstanceOfType(ctrl)
                    ? _cardCtrlAnimatorProp
                    : ctrl.GetType().GetProperty("Animator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
                animatorObj = animProp?.GetValue(ctrl);
            }

            if (animatorObj != null && !(animatorObj is UnityEngine.Object auo && auo == null))
            {
                _animatorRuntimeControllerProp ??= animatorObj.GetType().GetProperty("runtimeAnimatorController", BindingFlags.Public | BindingFlags.Instance);
                // PlayEnchantmentVisual 期间会临时将 runtimeAnimatorController 置 null 并由 PlayableGraph 接管；
                // 若此时强解 blockVisualUpdates 并刷新 UI 会导致动画竞态/模型卡态（兼顾 Unity 伪空对象判断）
                if (_animatorRuntimeControllerProp != null)
                {
                    var rcVal = _animatorRuntimeControllerProp.GetValue(animatorObj);
                    if (rcVal == null || (rcVal is UnityEngine.Object rUo && rUo == null))
                        return true;
                }
            }
        }
        catch { }

        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            if (bm != null && !(bm is UnityEngine.Object bmUo && bmUo == null))
            {
                var enchMgr = _bmEnchantManagerField?.GetValue(bm);
                if (enchMgr != null && !(enchMgr is UnityEngine.Object emUo && emUo == null))
                {
                    _enchantMgrIsEnchantingProp ??= enchMgr.GetType().GetProperty("IsEnchanting", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_enchantMgrIsEnchantingProp?.GetValue(enchMgr) is bool enchanting && enchanting)
                        return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static void ForceRefreshItemControllerUi(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return;
        var ctrl = ResolveLiveCardControllerForUiRefresh(instanceId);
        if (ctrl == null) return;

        // P1-42：若 ItemController.PlayEnchantmentVisual 正通过 PlayableGraph 接管动画（runtimeAnimatorController == null 或 IsEnchanting），
        // 延后到动画控制器恢复后再解封 blockVisualUpdates 并刷新 UI，彻底避免竞态！
        if (IsItemAnimatorBusyWithPlayableGraph(ctrl))
        {
            int gen = Volatile.Read(ref _uiRefreshGeneration);
            _ = DeferForceRefreshItemControllerUiAsync(instanceId, gen);
            return;
        }

        ApplyItemControllerUiRefreshNow(ctrl);
    }

    private static object ResolveLiveCardControllerForUiRefresh(string instanceId)
    {
        var entities = GameInspector.GetDataEntities();
        var lookup = GameInspector.GetDataLookup();
        if (entities == null || lookup == null) return null;

        var iid = new InstanceId(instanceId);
        if (!entities.Contains(iid)) return null;
        var entity = entities[iid];
        if (entity == null) return null;

        _getCardControllerMethod ??= lookup.GetType().GetMethod(
            "GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { entity });
        if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null)) return null;
        return ctrl;
    }

    private static async Task DeferForceRefreshItemControllerUiAsync(string instanceId, int generation)
    {
        try
        {
            // 最长轮询 4.0s（40 × 100ms），等待 PlayEnchantmentVisual 的 finally 恢复 runtimeAnimatorController
            for (int attempt = 0; attempt < 40; attempt++)
            {
                await Task.Delay(100);
                if (generation != Volatile.Read(ref _uiRefreshGeneration))
                    return;

                bool completed = false;
                var tcs = new TaskCompletionSource<bool>();
                PostToMainThread(() =>
                {
                    try
                    {
                        if (generation != Volatile.Read(ref _uiRefreshGeneration))
                        {
                            completed = true;
                            return;
                        }

                        var ctrl = ResolveLiveCardControllerForUiRefresh(instanceId);
                        if (ctrl == null)
                        {
                            completed = true;
                            return;
                        }

                        if (!IsItemAnimatorBusyWithPlayableGraph(ctrl))
                        {
                            ApplyItemControllerUiRefreshNow(ctrl);
                            completed = true;
                        }
                    }
                    catch
                    {
                        completed = true;
                    }
                    finally
                    {
                        tcs.TrySetResult(true);
                    }
                });
                await tcs.Task;
                if (completed) return;
            }

            // 超时兜底：仅当当前控制器依然存活且运行代次一致时执行一次刷新
            PostToMainThread(() =>
            {
                try
                {
                    if (generation != Volatile.Read(ref _uiRefreshGeneration)) return;
                    var ctrl = ResolveLiveCardControllerForUiRefresh(instanceId);
                    if (ctrl != null && !IsItemAnimatorBusyWithPlayableGraph(ctrl))
                    {
                        ApplyItemControllerUiRefreshNow(ctrl);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    private static void ApplyItemControllerUiRefreshNow(object ctrl)
    {
        if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null)) return;
        var ctrlType = ctrl.GetType();
        for (var t = ctrlType; t != null; t = t.BaseType)
        {
            var blockField = t.GetField("blockVisualUpdates", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (blockField != null)
            {
                blockField.SetValue(ctrl, false);
                break;
            }
        }

        var mFromEvent = ctrlType.GetMethod("UpdateCardFromEvent", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (mFromEvent != null)
        {
            mFromEvent.Invoke(ctrl, null);
            return;
        }

        var mUpdate = ctrlType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "UpdateCard");
        if (mUpdate != null)
        {
            var ps = mUpdate.GetParameters();
            if (ps.Length == 0)
                mUpdate.Invoke(ctrl, null);
            else if (ps.Length == 2)
                mUpdate.Invoke(ctrl, new object[] { null, false });
            else if (ps.Length == 1)
                mUpdate.Invoke(ctrl, new object[] { null });
        }
    }

    // ── 10. RewardController.PlayDespawnAnimation：高倍速跳过 10s 退场动画死等 ──

    private static void PatchRewardController(SafeHarmonyPatcher patcher)
    {
        try
        {
            var rcType = GameInspector.FindTypeSafe("RewardController", "TheBazaar.RewardController");
            if (rcType == null) return;

            _rewardHideCompleteField = rcType.GetField("hideComplete", BindingFlags.NonPublic | BindingFlags.Instance);
            // RewardController 继承自 CardController，其 Animator 为公有字段而非属性，优先按层级查字段并保留属性兜底
            _rewardAnimatorField = FindFieldInHierarchy(rcType, "Animator");
            _rewardAnimatorProp = rcType.GetProperty("Animator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
            _rewardSoundHandlerField = rcType.GetField("soundRewardHandler", BindingFlags.NonPublic | BindingFlags.Instance);

            var mDespawn = AccessTools.Method(rcType, "PlayDespawnAnimation");
            if (mDespawn != null && patcher.TryPatchMethod(
                mDespawn,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(PlayDespawnAnimationPrefix)),
                optional: true,
                label: "RewardController.PlayDespawnAnimation"))
            {
                _pedestalHintsPatchedCount++;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RewardController: " + ex.Message);
        }
    }

    private static bool PlayDespawnAnimationPrefix(object __instance, ref Task __result)
    {
        if (CombatPatch.SpeedOverride <= 1.5f || __instance == null)
            return true;

        try
        {
            if (_rewardHideCompleteField?.GetValue(__instance) is bool alreadyHidden && alreadyHidden)
                return true;

            if (__instance is not Component comp || comp.gameObject == null || !comp.gameObject.activeSelf)
                return true;

            var animator = _rewardAnimatorField?.GetValue(__instance) ?? _rewardAnimatorProp?.GetValue(__instance);
            if (animator != null)
            {
                var setBool = animator.GetType().GetMethod("SetBool", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string), typeof(bool) }, null);
                setBool?.Invoke(animator, new object[] { "isVisible", false });
            }

            var soundHandler = _rewardSoundHandlerField?.GetValue(__instance);
            if (soundHandler != null)
            {
                var stopLoop = soundHandler.GetType().GetMethod("StopRewardLoop", BindingFlags.Public | BindingFlags.Instance);
                stopLoop?.Invoke(soundHandler, new object[] { comp.gameObject });
            }

            _rewardHideCompleteField?.SetValue(__instance, true);
            Interlocked.Increment(ref _rewardDespawnSkippedCount);
            __result = Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PlayDespawnAnimationPrefix: " + ex.Message);
            return true;
        }
    }

    // ── 11. 悬停高亮与目标筛选对齐（#11 + 拖拽 Top 1 根治：帧级去重、零装箱、零每帧全表反射）──

    private struct CardTagSyncStamp
    {
        public long GameSimVersion;
        public Guid TemplateId;
        public int EnchantmentCode;
    }

    private static PropertyInfo _cardTagsProp;
    private static PropertyInfo _itemEnchantmentProp;
    private static MethodInfo _itemGetEnchantmentsMethod;
    private static PropertyInfo _cardCtrlCardDataProp;
    private static FieldInfo _cardCtrlBoardSectionField;
    private static MethodInfo _cardCtrlShowCardHintMethod;
    private static Type _clientCardType;

    // 预编译热路径强类型委托（彻底消除 Activator.CreateInstance、非泛型 IDictionary 装箱与逐卡反射 GetValue）
    private static Func<object, HashSet<ECardTag>> _cardGetTagsDelegate;
    private static Func<object, EEnchantmentType?> _itemGetEnchantmentDelegate;
    private static Func<object, ICard> _cardCtrlGetCardDataDelegate;
    private static Func<object, object> _cardCtrlGetBoardSectionDelegate;
    private static Func<object, int> _cardCtrlGetBoardSectionIntDelegate;
    private static int _opponentBoardSectionIntValue = int.MinValue;
    private static Func<object, bool> _itemGetIsDraggingDelegate;
    // P1-47：ItemController.PreviewMove 补齐 CanPreviewMove() 与售卖区/储物区检测句柄
    private static Func<object, bool> _itemCanPreviewMoveDelegate;
    private static Func<object, bool> _itemCheckForSellZoneDelegate;
    private static Func<object, bool> _itemCheckForStorageToyDelegate;
    private static Func<object, bool> _itemGetHoveringStorageDelegate;
    private static Action<object, bool> _itemSetHoveringStorageDelegate;
    private static Action<object, bool> _bmSetSellZoneHoveredDelegate;
    private static FieldInfo _bmActiveStorageToyField;
    private static MethodInfo _storageToyOpenMethod;
    private static MethodInfo _storageToyCloseMethod;
    private static Func<bool> _dataGetIsStorageOpenDelegate;
    private static Func<object, object> _hintGetCardDelegate;
    private static Func<object, int> _hintGetTypeCodeDelegate;
    private static Func<IEnumerable, object, IEnumerable> _filterHintCardsFast;
    private static Func<IEnumerable, ICard, IEnumerable> _dedupeHintsFast;
    private static Action<object, object, bool, bool, HashSet<ECardState>, HashSet<InstanceId>, List<ICard>> _collectEntitiesFast;
    private static Type _itemCardRuntimeType;

    private static readonly Dictionary<InstanceId, (HashSet<ECardTag> Tags, HashSet<EHiddenTag> Hidden)> _enchDynamicSyncedTags = new();
    private static readonly Dictionary<InstanceId, CardTagSyncStamp> _cardTagSyncStamps = new();

    // 拖拽 Top 1：CardController.ShowCardHint 帧级/状态级去重缓存（主线程访问）
    private static bool _hasActiveHintCache;
    private static int _lastHintCardCtrlId;
    private static InstanceId _lastHintCardInstanceId;
    private static bool _lastHintHasSocket;
    private static int _lastHintSocketVal;
    private static int _lastHintSectionVal;
    private static bool _lastHintSellZone;
    private static long _lastHintGameSimVer;

    // 拖拽 Top 1：ItemController.PreviewMove 微位移短路 + BoardManager.SetSellZoneHovered 边沿触发（零 WeakReference 分配）
    private static Component _activeDraggingItem;
    private static int _lastPreviewItemId;
    private static Vector3 _lastPreviewWorldPos;
    private static bool _lastPreviewStorageOpen;
    private static int _lastPreviewFrame = -100;
    private static bool _currentSellZoneHovered;

    internal static void ResetShowCardHintDedupeCache()
    {
        _hasActiveHintCache = false;
        _lastHintCardCtrlId = 0;
        _lastHintCardInstanceId = default;
        _lastHintHasSocket = false;
        _lastHintSocketVal = int.MinValue;
        _lastHintSectionVal = int.MinValue;
        _lastHintSellZone = false;
        _lastHintGameSimVer = -1;
    }

    private static void ResetDragPreviewDedupeCache()
    {
        _activeDraggingItem = null;
        _lastPreviewItemId = 0;
        _lastPreviewWorldPos = Vector3.zero;
        _lastPreviewStorageOpen = false;
        _lastPreviewFrame = -100;
        _currentSellZoneHovered = false;
        ResetShowCardHintDedupeCache();
    }

    private static void PatchTargetingAndHints(SafeHarmonyPatcher patcher)
    {
        try
        {
            var xmostGetTargets = AccessTools.Method(
                typeof(TTargetCardXMost),
                nameof(TTargetCardXMost.GetTargets),
                new[]
                {
                    typeof(TargetingContext),
                    typeof(uint?),
                    typeof(List<ITCardConditional>),
                    typeof(HashSet<ECardState>),
                });
            if (xmostGetTargets != null && patcher.TryPatchMethod(
                xmostGetTargets,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TargetCardXMostGetTargetsPrefix)),
                optional: true,
                label: "TTargetCardXMost.GetTargets"))
            {
                _pedestalHintsPatchedCount++;
            }

            var hintServiceType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Hints.HintService");
            var listHints = hintServiceType == null ? null : AccessTools.Method(hintServiceType, "ListHints");
            if (listHints != null && patcher.TryPatchMethod(
                listHints,
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(HintServiceListHintsPrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(HintServiceListHintsPostfix)),
                optional: true,
                label: "HintService.ListHints"))
            {
                _pedestalHintsPatchedCount++;
            }

            var hintType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Hints.Hint");
            if (hintType != null)
            {
                CompileHintAccessors(hintType);
            }

            _clientCardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            if (_clientCardType != null)
            {
                _cardTagsProp = _clientCardType.GetProperty("Tags", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _cardGetTagsDelegate = CompilePropertyGetter<HashSet<ECardTag>>(_clientCardType, _cardTagsProp);
                BuildTypedCardHelpers(_clientCardType);
            }

            _itemCardRuntimeType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.ItemCard");
            if (_itemCardRuntimeType != null)
            {
                _itemEnchantmentProp = _itemCardRuntimeType.GetProperty("Enchantment", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _itemGetEnchantmentsMethod = _itemCardRuntimeType.GetMethod("GetEnchantments", BindingFlags.Public | BindingFlags.Instance);
                _itemGetEnchantmentDelegate = CompilePropertyGetter<EEnchantmentType?>(_itemCardRuntimeType, _itemEnchantmentProp);
            }

            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType != null)
            {
                var storageProp = dataType.GetProperty("IsStorageOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (storageProp != null)
                {
                    try
                    {
                        _dataGetIsStorageOpenDelegate = Expression.Lambda<Func<bool>>(Expression.Property(null, storageProp)).Compile();
                    }
                    catch
                    {
                        _dataGetIsStorageOpenDelegate = () => storageProp.GetValue(null) is bool b && b;
                    }
                }
            }

            // CardController.ShowCardHint / HideCardHints：帧级状态去重 + 清除时自动复位
            var cardCtrlType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
            if (cardCtrlType != null)
            {
                _cardCtrlCardDataProp = cardCtrlType.GetProperty("CardData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
                _cardCtrlBoardSectionField = FindFieldInHierarchy(cardCtrlType, "boardSection");
                _cardCtrlShowCardHintMethod = AccessTools.Method(cardCtrlType, "ShowCardHint");

                _cardCtrlGetCardDataDelegate = CompilePropertyGetter<ICard>(cardCtrlType, _cardCtrlCardDataProp);
                if (_cardCtrlBoardSectionField != null)
                {
                    try
                    {
                        var p = Expression.Parameter(typeof(object), "ctrl");
                        var fieldAcc = Expression.Field(Expression.Convert(p, cardCtrlType), _cardCtrlBoardSectionField);
                        _cardCtrlGetBoardSectionDelegate = Expression.Lambda<Func<object, object>>(Expression.Convert(fieldAcc, typeof(object)), p).Compile();
                        _cardCtrlGetBoardSectionIntDelegate = Expression.Lambda<Func<object, int>>(Expression.Convert(fieldAcc, typeof(int)), p).Compile();
                    }
                    catch
                    {
                        _cardCtrlGetBoardSectionDelegate = obj => _cardCtrlBoardSectionField.GetValue(obj);
                        _cardCtrlGetBoardSectionIntDelegate = obj => Convert.ToInt32(_cardCtrlBoardSectionField.GetValue(obj) ?? -1);
                    }

                    if (_cardCtrlBoardSectionField.FieldType.IsEnum)
                    {
                        try
                        {
                            _opponentBoardSectionIntValue = Convert.ToInt32(Enum.Parse(_cardCtrlBoardSectionField.FieldType, "Opponent"));
                        }
                        catch { }
                    }
                }

                if (_cardCtrlShowCardHintMethod != null)
                {
                    ParameterInfo[] hintPs = _cardCtrlShowCardHintMethod.GetParameters();
                    MethodInfo showHintPrefix = AccessTools.Method(typeof(CompatAuditPatch), nameof(CardControllerShowCardHintPrefix));
                    if (hintPs.Length >= 2 && hintPs[1].ParameterType.IsValueType && hintPs[1].ParameterType.IsEnum)
                    {
                        var openGeneric = typeof(CompatAuditPatch).GetMethod(
                            nameof(CardControllerShowCardHintPrefixGeneric),
                            BindingFlags.NonPublic | BindingFlags.Static);
                        if (openGeneric != null)
                        {
                            try { showHintPrefix = openGeneric.MakeGenericMethod(hintPs[1].ParameterType); } catch { }
                        }
                    }

                    if (patcher.TryPatchMethod(
                        _cardCtrlShowCardHintMethod,
                        prefix: showHintPrefix,
                        optional: true,
                        label: "CardController.ShowCardHint"))
                    {
                        _pedestalHintsPatchedCount++;
                    }
                }

                var hideHints = AccessTools.Method(cardCtrlType, "HideCardHints", Type.EmptyTypes);
                if (hideHints != null && patcher.TryPatchMethod(
                    hideHints,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ResetHintDedupePostfix)),
                    optional: true,
                    label: "CardController.HideCardHints"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // ItemController.PreviewMove Prefix（含 CanPreviewMove + 售卖区/储物区检测保真）& FinishMove / CancelDragFromSystemTransition 复位
            var itemCtrlType = GameInspector.FindTypeSafe("ItemController", "TheBazaar.ItemController");
            if (itemCtrlType != null)
            {
                var isDraggingProp = itemCtrlType.GetProperty("IsDragging", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (isDraggingProp != null)
                {
                    _itemGetIsDraggingDelegate = CompilePropertyGetter<bool>(itemCtrlType, isDraggingProp);
                }

                // P1-47：编译 PreviewMove 前置校验与售卖区/储物区检测热路径委托
                var canPreviewMethod = AccessTools.Method(itemCtrlType, "CanPreviewMove", Type.EmptyTypes);
                _itemCanPreviewMoveDelegate = CompileBoolMethod(itemCtrlType, canPreviewMethod);

                var checkSellZoneMethod = AccessTools.Method(itemCtrlType, "CheckForSellZone", Type.EmptyTypes);
                _itemCheckForSellZoneDelegate = CompileBoolMethod(itemCtrlType, checkSellZoneMethod);

                var checkStorageToyMethod = AccessTools.Method(itemCtrlType, "CheckForStorageToy", Type.EmptyTypes);
                _itemCheckForStorageToyDelegate = CompileBoolMethod(itemCtrlType, checkStorageToyMethod);

                var hoveringStorageField = FindFieldInHierarchy(itemCtrlType, "hoveringStorage");
                if (hoveringStorageField != null && hoveringStorageField.FieldType == typeof(bool))
                {
                    try
                    {
                        var pObj = Expression.Parameter(typeof(object), "inst");
                        var pVal = Expression.Parameter(typeof(bool), "val");
                        var acc = Expression.Field(Expression.Convert(pObj, itemCtrlType), hoveringStorageField);
                        _itemGetHoveringStorageDelegate = Expression.Lambda<Func<object, bool>>(acc, pObj).Compile();
                        _itemSetHoveringStorageDelegate = Expression.Lambda<Action<object, bool>>(Expression.Assign(acc, pVal), pObj, pVal).Compile();
                    }
                    catch
                    {
                        _itemGetHoveringStorageDelegate = obj => hoveringStorageField.GetValue(obj) is bool b && b;
                        _itemSetHoveringStorageDelegate = (obj, val) => hoveringStorageField.SetValue(obj, val);
                    }
                }

                var previewMove = AccessTools.Method(itemCtrlType, "PreviewMove", new[] { typeof(Vector3) });
                if (previewMove != null && patcher.TryPatchMethod(
                    previewMove,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ItemControllerPreviewMovePrefix)),
                    optional: true,
                    label: "ItemController.PreviewMove"))
                {
                    _pedestalHintsPatchedCount++;
                }

                var finishMove = AccessTools.Method(itemCtrlType, "FinishMove", new[] { typeof(bool) })
                    ?? AccessTools.Method(itemCtrlType, "FinishMove");
                if (finishMove != null && patcher.TryPatchMethod(
                    finishMove,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ItemControllerFinishMovePostfix)),
                    optional: true,
                    label: "ItemController.FinishMove"))
                {
                    _pedestalHintsPatchedCount++;
                }

                // P1-43：系统切态强行取消拖拽时同步清零拖拽/售卖区悬停缓存
                var cancelDrag = AccessTools.Method(itemCtrlType, "CancelDragFromSystemTransition", Type.EmptyTypes);
                if (cancelDrag != null && patcher.TryPatchMethod(
                    cancelDrag,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ItemControllerCancelDragPostfix)),
                    optional: true,
                    label: "ItemController.CancelDragFromSystemTransition"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // BoardManager.SetSellZoneHovered 边沿触发售卖区提示刷新 + ClearCardHighlights 复位去重缓存
            var bmType = GameInspector.FindTypeSafe("BoardManager");
            if (bmType != null)
            {
                var setSellZoneHovered = AccessTools.Method(bmType, "SetSellZoneHovered", new[] { typeof(bool) });
                if (setSellZoneHovered != null)
                {
                    try
                    {
                        var pBm = Expression.Parameter(typeof(object), "bm");
                        var pFlag = Expression.Parameter(typeof(bool), "hovered");
                        _bmSetSellZoneHoveredDelegate = Expression.Lambda<Action<object, bool>>(
                            Expression.Call(Expression.Convert(pBm, bmType), setSellZoneHovered, pFlag), pBm, pFlag).Compile();
                    }
                    catch
                    {
                        _bmSetSellZoneHoveredDelegate = (bm, hovered) => setSellZoneHovered.Invoke(bm, new object[] { hovered });
                    }

                    if (patcher.TryPatchMethod(
                        setSellZoneHovered,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardSetSellZoneHoveredPostfix)),
                        optional: true,
                        label: "BoardManager.SetSellZoneHovered"))
                    {
                        _pedestalHintsPatchedCount++;
                    }
                }

                _bmActiveStorageToyField = bmType.GetField("activeStorageToy", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_bmActiveStorageToyField != null)
                {
                    _storageToyOpenMethod = AccessTools.Method(_bmActiveStorageToyField.FieldType, "OpenStorageToy", Type.EmptyTypes);
                    _storageToyCloseMethod = AccessTools.Method(_bmActiveStorageToyField.FieldType, "CloseStorageToy", Type.EmptyTypes);
                }

                var clearHighlights = AccessTools.Method(bmType, "ClearCardHighlights", Type.EmptyTypes);
                if (clearHighlights != null && patcher.TryPatchMethod(
                    clearHighlights,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ResetHintDedupePostfix)),
                    optional: true,
                    label: "BoardManager.ClearCardHighlights"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // P2-42：修补原生 CardTooltipController.ClearCurrentCard 先置空 _primaryTooltipController 再退订 OnShowCompleted 的死代码泄漏
            var ctcType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipController");
            if (ctcType != null)
            {
                _ctcIsInitializedField = ctcType.GetField("_isInitialized", BindingFlags.NonPublic | BindingFlags.Instance);
                _ctcIsLockedField = FindFieldInHierarchy(ctcType, "isLocked");
                _ctcPrimaryControllerField = ctcType.GetField("_primaryTooltipController", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _ctcOnPrimaryShowCompletedMethod = ctcType.GetMethod("OnPrimaryShowCompletedThenPulse", BindingFlags.NonPublic | BindingFlags.Instance);
                _btcOnShowCompletedEvent = ctcType.GetEvent("OnShowCompleted", BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy);

                _ctcGetIsInitializedDelegate = GameInspector.CompileInstanceGetter<bool>(ctcType, "_isInitialized");
                _ctcGetIsLockedDelegate = GameInspector.CompileInstanceGetter<bool>(ctcType, "isLocked");
                _ctcGetPrimaryControllerDelegate = GameInspector.CompileInstanceGetter<object>(ctcType, "_primaryTooltipController");

                if (_btcOnShowCompletedEvent?.RemoveMethod != null)
                {
                    try
                    {
                        var removeM = _btcOnShowCompletedEvent.RemoveMethod;
                        var pTarget = Expression.Parameter(typeof(object), "target");
                        var pDel = Expression.Parameter(typeof(Delegate), "handler");
                        var call = Expression.Call(
                            Expression.Convert(pTarget, removeM.DeclaringType ?? ctcType),
                            removeM,
                            Expression.Convert(pDel, _btcOnShowCompletedEvent.EventHandlerType));
                        _btcRemoveOnShowCompletedDelegate = Expression.Lambda<Action<object, Delegate>>(call, pTarget, pDel).Compile();
                    }
                    catch
                    {
                        _btcRemoveOnShowCompletedDelegate = (t, d) => _btcOnShowCompletedEvent.RemoveEventHandler(t, d);
                    }
                }

                var clearCurrentCard = AccessTools.Method(ctcType, "ClearCurrentCard", Type.EmptyTypes);
                if (clearCurrentCard != null && _ctcPrimaryControllerField != null && _ctcOnPrimaryShowCompletedMethod != null && _btcOnShowCompletedEvent != null
                    && patcher.TryPatchMethod(
                        clearCurrentCard,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardTooltipClearCurrentCardPrefix)),
                        optional: true,
                        label: "CardTooltipController.ClearCurrentCard"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }

            // 问题 3：CardController.ProcessLockedTooltip 引用不等时回退比对卡牌相等（防止预览附魔或重刷重建后锁定 Tooltip 死锁）
            var cardCtrlTypeForLock = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");
            if (cardCtrlTypeForLock != null)
            {
                const BindingFlags anyInstLock = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _ccCardTooltipControllerProp ??= cardCtrlTypeForLock.GetProperty("CardTooltipController", anyInstLock);
                _ccCardDataProp ??= cardCtrlTypeForLock.GetProperty("CardData", anyInstLock);
                _ccHideCardHintsMethod ??= cardCtrlTypeForLock.GetMethod("HideCardHints", anyInstLock, null, Type.EmptyTypes, null);

                var processLockedTooltip = cardCtrlTypeForLock.GetMethod("ProcessLockedTooltip", anyInstLock, null, Type.EmptyTypes, null);
                if (processLockedTooltip != null && patcher.TryPatchMethod(
                    processLockedTooltip,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardControllerProcessLockedTooltipPostfix)),
                    optional: true,
                    label: "CardController.ProcessLockedTooltip"))
                {
                    _pedestalHintsPatchedCount++;
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchTargetingAndHints: " + ex.Message);
        }
    }

    /// <summary>
    /// 问题 3：原生 CardController.ProcessLockedTooltip 仅比较 TooltipData 引用相等；
    /// 切换附魔/品阶预览（ApplyPreviewTooltip）或卡牌重刷重建后会生成新 CardTooltipData 实例，导致点卡本身无法解锁。
    /// 此处仅在原生返回 false 且 Tooltip 仍处于锁定态时，按卡牌实例/InstanceId 相等回退解锁。
    /// </summary>
    private static void CardControllerProcessLockedTooltipPostfix(object __instance, ref bool __result)
    {
        if (__result || !IsUnityObjectAlive(__instance)) return;
        try
        {
            var tipParent = GetStaticDataMember("TooltipParentComponent");
            if (!IsUnityObjectAlive(tipParent)) return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var tipParentType = tipParent.GetType();
            _tipParentIsLockedMethod ??= tipParentType.GetMethod("IsCardTooltipControllerLocked", anyInst);
            _tipParentGetCurrentDataMethod ??= tipParentType.GetMethod("GetCurrentTooltipDataFromCardTooltipController", anyInst);
            _tipParentAreCardsEqualMethod ??= tipParentType.GetMethod("CardTooltipControllerAreCardsEqual", anyInst);
            _tipParentUnlockMethod ??= tipParentType.GetMethod("UnlockCardTooltipController", anyInst, null, Type.EmptyTypes, null);
            _tipParentPrimaryTooltipCtrlProp ??= tipParentType.GetProperty("CardTooltipController", anyInst);
            _tipParentSecondaryTooltipCtrlProp ??= tipParentType.GetProperty("SecondaryCardTooltipController", anyInst);

            var myCard = _ccCardDataProp?.GetValue(__instance) ?? GameInspector.GetMember(__instance, "CardData");
            if (myCard == null) return;

            // PC-P1-2：卡牌重建后引用不等会使 __instance.CardTooltipController（经 GetCardTooltipController 引用比对）返回 null，
            // 故当其为 null 或未命中时回退遍历 TooltipParentComponent.CardTooltipController 与 SecondaryCardTooltipController，使 InstanceId 兜底真正可达
            object directCtrl = _ccCardTooltipControllerProp?.GetValue(__instance);
            object primaryCtrl = null;
            object secondaryCtrl = null;
            if (!IsUnityObjectAlive(directCtrl))
            {
                primaryCtrl = _tipParentPrimaryTooltipCtrlProp?.GetValue(tipParent);
                secondaryCtrl = _tipParentSecondaryTooltipCtrlProp?.GetValue(tipParent);
            }
            else
            {
                // 若直接获取的控制器非锁定态，也把主/次控制器纳入兜底候选，避免双控制器场景漏判
                if (_tipParentIsLockedMethod?.Invoke(tipParent, new[] { directCtrl }) is not bool directLocked || !directLocked)
                {
                    primaryCtrl = _tipParentPrimaryTooltipCtrlProp?.GetValue(tipParent);
                    secondaryCtrl = _tipParentSecondaryTooltipCtrlProp?.GetValue(tipParent);
                }
            }

            object matchedLockedCtrl = null;
            for (int cIdx = 0; cIdx < 3; cIdx++)
            {
                object candidate = cIdx switch
                {
                    0 => directCtrl,
                    1 => primaryCtrl,
                    _ => secondaryCtrl,
                };
                if (!IsUnityObjectAlive(candidate)) continue;
                if (cIdx == 1 && ReferenceEquals(candidate, directCtrl)) continue;
                if (cIdx == 2 && (ReferenceEquals(candidate, directCtrl) || ReferenceEquals(candidate, primaryCtrl))) continue;

                if (_tipParentIsLockedMethod?.Invoke(tipParent, new[] { candidate }) is not bool isLocked || !isLocked)
                    continue;

                bool sameCard = false;

                if (_tipParentAreCardsEqualMethod != null)
                {
                    var ps = _tipParentAreCardsEqualMethod.GetParameters();
                    if (ps.Length == 2
                        && ps[0].ParameterType.IsInstanceOfType(myCard)
                        && ps[1].ParameterType.IsInstanceOfType(candidate)
                        && _tipParentAreCardsEqualMethod.Invoke(tipParent, new[] { myCard, candidate }) is bool eq && eq)
                    {
                        sameCard = true;
                    }
                }

                if (!sameCard && _tipParentGetCurrentDataMethod != null)
                {
                    var lockedData = _tipParentGetCurrentDataMethod.Invoke(tipParent, new[] { candidate });
                    if (lockedData != null)
                    {
                        _ctdCardInstanceProp ??= lockedData.GetType().GetProperty("CardInstance", anyInst);
                        var lockedCard = _ctdCardInstanceProp != null && _ctdCardInstanceProp.DeclaringType.IsInstanceOfType(lockedData)
                            ? _ctdCardInstanceProp.GetValue(lockedData)
                            : GameInspector.GetMember(lockedData, "CardInstance");
                        if (AreSameCardInstance(lockedCard, myCard))
                        {
                            sameCard = true;
                        }
                    }
                }

                if (!sameCard)
                {
                    _ctcCurrentCardProp ??= candidate.GetType().GetProperty("CurrentCard", anyInst);
                    var curCard = _ctcCurrentCardProp != null && _ctcCurrentCardProp.DeclaringType.IsInstanceOfType(candidate)
                        ? _ctcCurrentCardProp.GetValue(candidate)
                        : GameInspector.GetMember(candidate, "CurrentCard");
                    if (AreSameCardInstance(curCard, myCard))
                    {
                        sameCard = true;
                    }
                }

                if (sameCard)
                {
                    matchedLockedCtrl = candidate;
                    break;
                }
            }

            if (matchedLockedCtrl == null) return;

            if (_ccHideCardHintsMethod != null && _ccHideCardHintsMethod.DeclaringType.IsInstanceOfType(__instance))
            {
                _ccHideCardHintsMethod.Invoke(__instance, null);
            }

            // 优先通过主入口解锁，若命中对象为 SecondaryCardTooltipController（或仍处于锁定态）则直接对其补调 Unlock()
            object resolvedPrimary = primaryCtrl ?? _tipParentPrimaryTooltipCtrlProp?.GetValue(tipParent);
            if (resolvedPrimary == null || ReferenceEquals(matchedLockedCtrl, resolvedPrimary))
            {
                _tipParentUnlockMethod?.Invoke(tipParent, null);
            }

            if (_tipParentIsLockedMethod?.Invoke(tipParent, new[] { matchedLockedCtrl }) is bool stillLocked && stillLocked)
            {
                _ctcUnlockMethod ??= matchedLockedCtrl.GetType().GetMethod("Unlock", anyInst, null, Type.EmptyTypes, null);
                if (_ctcUnlockMethod != null && _ctcUnlockMethod.DeclaringType.IsInstanceOfType(matchedLockedCtrl))
                {
                    _ctcUnlockMethod.Invoke(matchedLockedCtrl, null);
                }
            }

            __result = true;
            Interlocked.Increment(ref _lockedTooltipFallbackUnlockedCount);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CardControllerProcessLockedTooltipPostfix: " + ex.Message);
        }
    }

    private static bool AreSameCardInstance(object a, object b)
    {
        if (a == null || b == null) return false;
        if (ReferenceEquals(a, b)) return true;
        if (a is ICard ca && b is ICard cb)
        {
            var idA = ca.GetInstanceId();
            var idB = cb.GetInstanceId();
            if (!EqualityComparer<InstanceId>.Default.Equals(idA, default)
                && EqualityComparer<InstanceId>.Default.Equals(idA, idB))
            {
                return true;
            }
        }
        return false;
    }

    private static void CardTooltipClearCurrentCardPrefix(object __instance)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            // 严格对齐 CardTooltipController.cs:1124 条件：仅在 _isInitialized && !isLocked 时才执行清理退订（零反射/零装箱）
            if (_ctcGetIsInitializedDelegate != null && !_ctcGetIsInitializedDelegate(__instance))
                return;
            if (_ctcGetIsLockedDelegate != null && _ctcGetIsLockedDelegate(__instance))
                return;

            var primary = _ctcGetPrimaryControllerDelegate?.Invoke(__instance);
            if (primary == null || (primary is UnityEngine.Object puo && puo == null))
                return;

            if (_btcOnShowCompletedEvent != null && _ctcOnPrimaryShowCompletedMethod != null)
            {
                if (!_ctcOnPrimaryShowDelegateCache.TryGetValue(__instance, out Delegate handler))
                {
                    handler = Delegate.CreateDelegate(
                        _btcOnShowCompletedEvent.EventHandlerType,
                        __instance,
                        _ctcOnPrimaryShowCompletedMethod,
                        throwOnBindFailure: false);
                    if (handler != null)
                    {
                        _ctcOnPrimaryShowDelegateCache.Add(__instance, handler);
                    }
                }
                if (handler != null)
                {
                    if (_btcRemoveOnShowCompletedDelegate != null)
                    {
                        _btcRemoveOnShowCompletedDelegate(primary, handler);
                    }
                    else
                    {
                        _btcOnShowCompletedEvent.RemoveEventHandler(primary, handler);
                    }
                }
            }
        }
        catch { }
    }

    private static Func<object, bool> CompileBoolMethod(Type declaringType, MethodInfo method)
    {
        if (declaringType == null || method == null || method.ReturnType != typeof(bool) || method.GetParameters().Length != 0)
            return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            var call = Expression.Call(Expression.Convert(p, declaringType), method);
            return Expression.Lambda<Func<object, bool>>(call, p).Compile();
        }
        catch
        {
            return obj => method.Invoke(obj, null) is bool b && b;
        }
    }

    private static Func<object, T> CompilePropertyGetter<T>(Type declaringType, PropertyInfo prop)
    {
        if (declaringType == null || prop == null) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            var access = Expression.Property(Expression.Convert(p, declaringType), prop);
            Expression body = typeof(T) == prop.PropertyType ? access : Expression.Convert(access, typeof(T));
            return Expression.Lambda<Func<object, T>>(body, p).Compile();
        }
        catch
        {
            return obj =>
            {
                object v = prop.GetValue(obj);
                return v is T tv ? tv : default;
            };
        }
    }

    private static void CompileHintAccessors(Type hintType)
    {
        var cardProp = hintType.GetProperty("Card", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var cardField = hintType.GetField("Card", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var typeProp = hintType.GetProperty("Type", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var typeField = hintType.GetField("Type", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        if (cardProp != null)
        {
            _hintGetCardDelegate = CompilePropertyGetter<object>(hintType, cardProp);
        }
        else if (cardField != null)
        {
            try
            {
                var p = Expression.Parameter(typeof(object), "h");
                var acc = Expression.Field(Expression.Convert(p, hintType), cardField);
                _hintGetCardDelegate = Expression.Lambda<Func<object, object>>(Expression.Convert(acc, typeof(object)), p).Compile();
            }
            catch { _hintGetCardDelegate = h => cardField.GetValue(h); }
        }

        if (typeProp != null)
        {
            try
            {
                var p = Expression.Parameter(typeof(object), "h");
                var acc = Expression.Property(Expression.Convert(p, hintType), typeProp);
                _hintGetTypeCodeDelegate = Expression.Lambda<Func<object, int>>(Expression.Convert(acc, typeof(int)), p).Compile();
            }
            catch { _hintGetTypeCodeDelegate = h => Convert.ToInt32(typeProp.GetValue(h) ?? 0); }
        }
        else if (typeField != null)
        {
            try
            {
                var p = Expression.Parameter(typeof(object), "h");
                var acc = Expression.Field(Expression.Convert(p, hintType), typeField);
                _hintGetTypeCodeDelegate = Expression.Lambda<Func<object, int>>(Expression.Convert(acc, typeof(int)), p).Compile();
            }
            catch { _hintGetTypeCodeDelegate = h => Convert.ToInt32(typeField.GetValue(h) ?? 0); }
        }

        try
        {
            var dedupeOpen = typeof(CompatAuditPatch).GetMethod(nameof(DedupeHintsTyped), BindingFlags.NonPublic | BindingFlags.Static);
            if (dedupeOpen != null)
            {
                var closed = dedupeOpen.MakeGenericMethod(hintType);
                _dedupeHintsFast = (Func<IEnumerable, ICard, IEnumerable>)Delegate.CreateDelegate(
                    typeof(Func<IEnumerable, ICard, IEnumerable>), closed);
            }
        }
        catch { }
    }

    private static void BuildTypedCardHelpers(Type clientCardType)
    {
        try
        {
            var filterOpen = typeof(CompatAuditPatch).GetMethod(nameof(FilterHintCardsTyped), BindingFlags.NonPublic | BindingFlags.Static);
            if (filterOpen != null)
            {
                var closed = filterOpen.MakeGenericMethod(clientCardType);
                _filterHintCardsFast = (Func<IEnumerable, object, IEnumerable>)Delegate.CreateDelegate(
                    typeof(Func<IEnumerable, object, IEnumerable>), closed);
            }

            var collectOpen = typeof(CompatAuditPatch).GetMethod(nameof(CollectEntitiesTyped), BindingFlags.NonPublic | BindingFlags.Static);
            if (collectOpen != null)
            {
                var closed = collectOpen.MakeGenericMethod(clientCardType);
                _collectEntitiesFast = (Action<object, object, bool, bool, HashSet<ECardState>, HashSet<InstanceId>, List<ICard>>)Delegate.CreateDelegate(
                    typeof(Action<object, object, bool, bool, HashSet<ECardState>, HashSet<InstanceId>, List<ICard>>), closed);
            }
        }
        catch { }
    }

    private static FieldInfo FindFieldInHierarchy(Type type, string fieldName)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var f = t.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        return null;
    }

    // ── P1-47：零分配稳定槽位排序（严格对齐官方 TargetSystem：Section -> Owner(Opponent 先于 Player) -> LeftSocketId -> 原始索引）──

    [ThreadStatic] private static Dictionary<InstanceId, int> _tsXMostOriginalIndex;

    private static int CompareXMostCards(ICard a, ICard b, IPlayer opponentPlayer, IPlayer localPlayer, Dictionary<InstanceId, int> originalIndex)
    {
        int secA = a.Section == EInventorySection.Hand ? 0 : (a.Section == EInventorySection.Stash ? 1 : 2);
        int secB = b.Section == EInventorySection.Hand ? 0 : (b.Section == EInventorySection.Stash ? 1 : 2);
        int cmp = secA.CompareTo(secB);
        if (cmp != 0) return cmp;

        // 对齐官方 TargetSystem.GetAllHands / GetAllStashes / GetAllHandsAndStashes：Opponent 先于 Player
        int ownerA = ReferenceEquals(a.Owner, opponentPlayer) ? 0 : (ReferenceEquals(a.Owner, localPlayer) ? 1 : 2);
        int ownerB = ReferenceEquals(b.Owner, opponentPlayer) ? 0 : (ReferenceEquals(b.Owner, localPlayer) ? 1 : 2);
        cmp = ownerA.CompareTo(ownerB);
        if (cmp != 0) return cmp;

        int sockA = a.LeftSocketId.HasValue ? (int)a.LeftSocketId.Value : int.MaxValue;
        int sockB = b.LeftSocketId.HasValue ? (int)b.LeftSocketId.Value : int.MaxValue;
        cmp = sockA.CompareTo(sockB);
        if (cmp != 0) return cmp;

        if (originalIndex != null)
        {
            int idxA = originalIndex.TryGetValue(a.GetInstanceId(), out int ia) ? ia : int.MaxValue;
            int idxB = originalIndex.TryGetValue(b.GetInstanceId(), out int ib) ? ib : int.MaxValue;
            return idxA.CompareTo(idxB);
        }
        return 0;
    }

    private static void StableSortXMostInPlace(List<ICard> list, IPlayer opponentPlayer, IPlayer localPlayer, Dictionary<InstanceId, int> originalIndex)
    {
        // 原位稳定插入排序：卡牌数 <= 20 时 O(N) 接近有序且 0 额外堆分配，严格保持稳定序
        for (int i = 1; i < list.Count; i++)
        {
            var key = list[i];
            int j = i - 1;
            while (j >= 0 && CompareXMostCards(list[j], key, opponentPlayer, localPlayer, originalIndex) > 0)
            {
                list[j + 1] = list[j];
                j--;
            }
            list[j + 1] = key;
        }
    }

    private static void PruneNullSocketAndSortInPlace(List<ICard> list, IPlayer opponentPlayer, IPlayer localPlayer, Dictionary<InstanceId, int> originalIndex)
    {
        int write = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            if (c != null && c.LeftSocketId.HasValue)
            {
                list[write++] = c;
            }
        }
        if (write < list.Count)
        {
            list.RemoveRange(write, list.Count - write);
        }
        if (list.Count > 1)
        {
            StableSortXMostInPlace(list, opponentPlayer, localPlayer, originalIndex);
        }
    }

    /// <summary>
    /// 修复 #11 + P1-47 零 LINQ/零装箱稳定排序重构：
    /// 严格对齐服务端 TargetResolver（Collect -> 按需版本同步附魔标签 -> ExcludeSelf(引用+InstanceId) -> 记录原始顺序 -> 原位稳定排序 -> Conditions 过滤 -> Priority -> LeftMost/RightMost）。
    /// </summary>
    private static bool TargetCardXMostGetTargetsPrefix(
        TTargetCardXMost __instance,
        TargetingContext ctx,
        uint? NumberOfAllowedTargets,
        List<ITCardConditional> targetingPriorities,
        HashSet<ECardState> cardStateFilter,
        ref List<ICard> __result)
    {
        try
        {
            if (__instance == null || ctx.Run == null)
                return true;

            SyncClientCardTagsAndHiddenTags(ctx.TargetingCard);

            var candidates = CollectXMostCandidates(__instance.TargetSection, ctx, cardStateFilter);
            for (int i = 0; i < candidates.Count; i++)
            {
                SyncClientCardTagsAndHiddenTags(candidates[i]);
            }

            // 1. 先按引用与 InstanceId 双重严格排除自身（对齐服务端 ExcludeSelf 优先于条件筛选与极值选取）
            if (ctx.TargetingCard != null && __instance.ExcludeSelf)
            {
                var selfId = ctx.TargetingCard.GetInstanceId();
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    var c = candidates[i];
                    if (c == null || ReferenceEquals(c, ctx.TargetingCard) || c.GetInstanceId() == selfId)
                    {
                        candidates.RemoveAt(i);
                    }
                }
            }

            // 记录原始集合顺序，确保跨 HashSet 条件过滤与平局比较均严格保序
            var origIndex = _tsXMostOriginalIndex ??= new Dictionary<InstanceId, int>(24);
            origIndex.Clear();
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (c != null)
                {
                    var cid = c.GetInstanceId();
                    if (!origIndex.ContainsKey(cid))
                    {
                        origIndex[cid] = i;
                    }
                }
            }

            var localPlayer = ctx.Run.GetPlayer();
            var opponentPlayer = ctx.Run.GetOpponent();

            // 2. 原位过滤未入格卡牌并按 (Section, Owner, LeftSocketId, OriginalIndex) 稳定排序，0 LINQ 分配
            PruneNullSocketAndSortInPlace(candidates, opponentPlayer, localPlayer, origIndex);

            // 3. 应用 Conditions 条件筛选后立即重新按稳定键恢复顺序（防止 HashSet 破坏槽位与原始顺序）
            if (__instance.Conditions != null && candidates.Count > 0)
            {
                var condCtx = new CardConditionalContext(ctx.Run, candidates, ctx.TargetingCard, ctx.EventContext);
                var set = _tsCardSet ??= new HashSet<ICard>();
                set.Clear();
                for (int i = 0; i < candidates.Count; i++) set.Add(candidates[i]);

                var filtered = __instance.Conditions.Filter(set, condCtx);
                candidates.Clear();
                if (filtered != null)
                {
                    foreach (var fc in filtered)
                    {
                        if (fc != null && fc.LeftSocketId.HasValue)
                        {
                            candidates.Add(fc);
                        }
                    }
                    if (candidates.Count > 1)
                    {
                        StableSortXMostInPlace(candidates, opponentPlayer, localPlayer, origIndex);
                    }
                }
            }

            // 4. 若指定了优先级条件列表且允许目标数 > 0，按优先级保留并在同级内继续维持稳定槽位顺序
            if (candidates.Count > 0 && NumberOfAllowedTargets.GetValueOrDefault() > 0 && targetingPriorities != null && targetingPriorities.Count > 0)
            {
                var prioritized = new List<ICard>(candidates.Count);
                var seenIds = _tsSeenInstanceIds ??= new HashSet<InstanceId>();
                seenIds.Clear();
                var fullSet = _tsCardSet ??= new HashSet<ICard>();
                fullSet.Clear();
                for (int i = 0; i < candidates.Count; i++) fullSet.Add(candidates[i]);

                var priScratch = _tsPriScratch ??= new List<ICard>(16);
                var priCtx = new CardConditionalContext(ctx.Run, candidates, ctx.TargetingCard, ctx.EventContext);

                for (int pi = 0; pi < targetingPriorities.Count; pi++)
                {
                    var priCond = targetingPriorities[pi];
                    if (priCond == null) continue;
                    var matched = priCond.Filter(fullSet, priCtx);
                    if (matched == null || matched.Count == 0) continue;

                    priScratch.Clear();
                    foreach (var mc in matched)
                    {
                        if (mc != null && mc.LeftSocketId.HasValue)
                        {
                            priScratch.Add(mc);
                        }
                    }
                    if (priScratch.Count > 1)
                    {
                        StableSortXMostInPlace(priScratch, opponentPlayer, localPlayer, origIndex);
                    }

                    for (int mi = 0; mi < priScratch.Count; mi++)
                    {
                        var mc = priScratch[mi];
                        if (seenIds.Add(mc.GetInstanceId()))
                        {
                            prioritized.Add(mc);
                        }
                    }
                }

                if (prioritized.Count > 0)
                {
                    candidates = prioritized;
                }
            }

            if (candidates.Count == 0)
            {
                __result = new List<ICard>(0);
                return false;
            }

            __result = __instance.TargetMode switch
            {
                ETargetCardXMostTargetMode.LeftMostCard => new List<ICard>(1) { candidates[0] },
                ETargetCardXMostTargetMode.RightMostCard => new List<ICard>(1) { candidates[candidates.Count - 1] },
                _ => new List<ICard>(0),
            };
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TargetCardXMostGetTargetsPrefix: " + ex.Message);
            return true;
        }
    }

    /// <summary>零装箱强类型 Data.Entities 枚举器（彻底消除非泛型 IDictionary 遍历时的 InstanceId + DictionaryEntry 装箱）。</summary>
    private static void CollectEntitiesTyped<TCard>(
        object entitiesObj,
        object localPlayer,
        bool wantHand,
        bool wantStash,
        HashSet<ECardState> cardStateFilter,
        HashSet<InstanceId> seen,
        List<ICard> list) where TCard : class, ICard
    {
        if (entitiesObj is Dictionary<InstanceId, TCard> typedDict)
        {
            foreach (var kv in typedDict)
            {
                var ent = kv.Value;
                if (ent == null || ent.Type != ECardType.Item || !ReferenceEquals(ent.Owner, localPlayer)) continue;
                if (!ent.LeftSocketId.HasValue) continue;
                var sec = ent.Section;
                if (sec == EInventorySection.Hand)
                {
                    if (!wantHand) continue;
                }
                else if (sec == EInventorySection.Stash)
                {
                    if (!wantStash) continue;
                }
                else
                {
                    continue;
                }
                bool stateOk = cardStateFilter != null ? cardStateFilter.Contains(ent.State) : ent.State == ECardState.Alive;
                if (!stateOk) continue;
                if (seen.Add(kv.Key))
                {
                    list.Add(ent);
                }
            }
            return;
        }

        if (entitiesObj is IDictionary fallbackDict)
        {
            foreach (DictionaryEntry kv in fallbackDict)
            {
                if (kv.Value is not ICard ent) continue;
                if (ent.Type != ECardType.Item || !ReferenceEquals(ent.Owner, localPlayer)) continue;
                if (!ent.LeftSocketId.HasValue) continue;
                if (ent.Section == EInventorySection.Hand && !wantHand) continue;
                if (ent.Section == EInventorySection.Stash && !wantStash) continue;
                if (ent.Section != EInventorySection.Hand && ent.Section != EInventorySection.Stash) continue;
                bool stateOk = cardStateFilter != null ? cardStateFilter.Contains(ent.State) : ent.State == ECardState.Alive;
                if (!stateOk) continue;
                if (seen.Add(ent.GetInstanceId()))
                {
                    list.Add(ent);
                }
            }
        }
    }

    private static List<ICard> CollectXMostCandidates(ETargetCardXMostTargetSection section, TargetingContext ctx, HashSet<ECardState> cardStateFilter)
    {
        IEnumerable<ICard> raw = section switch
        {
            ETargetCardXMostTargetSection.AbsolutePlayerHand => TargetSystem.GetAbsolutePlayerHand(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.AbsolutePlayerStash => TargetSystem.GetAbsolutePlayerStash(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.AbsolutePlayerHandAndStash => TargetSystem.GetAbsolutePlayerHandAndStash(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.AllHands => TargetSystem.GetAllHands(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.AllHandsAndStashes => TargetSystem.GetAllHandsAndStashes(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.AllStashes => TargetSystem.GetAllStashes(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.SelfHand => TargetSystem.GetPlayerHand(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.SelfHandAndStash => TargetSystem.GetPlayerHandAndStash(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.SelfStash => TargetSystem.GetPlayerStash(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.OpponentHand => TargetSystem.GetOpponentHand(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.OpponentHandAndStash => TargetSystem.GetOpponentHandAndStash(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.OpponentStash => TargetSystem.GetOpponentStash(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.AbsolutePlayerSocketEffects => TargetSystem.GetAbsolutePlayerSocketEffects(ctx.Run, cardStateFilter),
            ETargetCardXMostTargetSection.SelfSocketEffects => TargetSystem.GetPlayerSocketEffects(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.OpponentSocketEffects => TargetSystem.GetOpponentSocketEffects(ctx.Run, ctx.TargetingCard?.Owner, cardStateFilter),
            ETargetCardXMostTargetSection.AllSocketEffects => TargetSystem.GetAllSocketEffects(ctx.Run, cardStateFilter),
            _ => Array.Empty<ICard>(),
        };

        var list = new List<ICard>(16);
        var seen = _tsCollectSeenIds ??= new HashSet<InstanceId>();
        seen.Clear();
        if (raw != null)
        {
            foreach (var c in raw)
            {
                if (c != null && seen.Add(c.GetInstanceId()))
                {
                    list.Add(c);
                }
            }
        }

        // 若目标为本地玩家的 Hand/Stash，额外结合 Data.Entities 对账，防止客户端拖动/购买后 Container.Sockets 尚未同步导致漏卡或错序
        bool wantHand = section is ETargetCardXMostTargetSection.AbsolutePlayerHand
            or ETargetCardXMostTargetSection.AbsolutePlayerHandAndStash
            or ETargetCardXMostTargetSection.SelfHand
            or ETargetCardXMostTargetSection.SelfHandAndStash;
        bool wantStash = section is ETargetCardXMostTargetSection.AbsolutePlayerStash
            or ETargetCardXMostTargetSection.AbsolutePlayerHandAndStash
            or ETargetCardXMostTargetSection.SelfStash
            or ETargetCardXMostTargetSection.SelfHandAndStash;

        if (wantHand || wantStash)
        {
            var localPlayer = ctx.Run.GetPlayer();
            bool isAbsolute = section is ETargetCardXMostTargetSection.AbsolutePlayerHand
                or ETargetCardXMostTargetSection.AbsolutePlayerStash
                or ETargetCardXMostTargetSection.AbsolutePlayerHandAndStash;
            var resolvedPlayer = isAbsolute ? localPlayer : (ctx.TargetingCard?.Owner ?? localPlayer);

            if (localPlayer != null && ReferenceEquals(resolvedPlayer, localPlayer))
            {
                var entities = GameInspector.GetDataEntities();
                if (entities != null)
                {
                    // 先原位踢掉已离场或已不属于该分区的旧 Container 残留项
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var c = list[i];
                        if (ReferenceEquals(c.Owner, localPlayer)
                            && ((c.Section != EInventorySection.Hand && c.Section != EInventorySection.Stash)
                                || (c.Section == EInventorySection.Hand && !wantHand)
                                || (c.Section == EInventorySection.Stash && !wantStash)))
                        {
                            list.RemoveAt(i);
                        }
                    }

                    seen.Clear();
                    for (int i = 0; i < list.Count; i++)
                    {
                        seen.Add(list[i].GetInstanceId());
                    }

                    if (_collectEntitiesFast != null)
                    {
                        _collectEntitiesFast(entities, localPlayer, wantHand, wantStash, cardStateFilter, seen, list);
                    }
                    else
                    {
                        foreach (DictionaryEntry kv in entities)
                        {
                            if (kv.Value is not ICard ent) continue;
                            if (ent.Type != ECardType.Item || !ReferenceEquals(ent.Owner, localPlayer)) continue;
                            if (!ent.LeftSocketId.HasValue) continue;
                            if (ent.Section == EInventorySection.Hand && !wantHand) continue;
                            if (ent.Section == EInventorySection.Stash && !wantStash) continue;
                            if (ent.Section != EInventorySection.Hand && ent.Section != EInventorySection.Stash) continue;
                            bool stateOk = cardStateFilter != null ? cardStateFilter.Contains(ent.State) : ent.State == ECardState.Alive;
                            if (!stateOk) continue;
                            if (seen.Add(ent.GetInstanceId()))
                            {
                                list.Add(ent);
                            }
                        }
                    }
                }
            }
        }

        return list;
    }

    // 悬停/拖拽热路径 ThreadStatic 复用缓冲池（0 每帧 HashSet/List 分配）
    [ThreadStatic] private static HashSet<ECardTag> _tsDesiredTags;
    [ThreadStatic] private static HashSet<EHiddenTag> _tsDesiredHidden;
    [ThreadStatic] private static HashSet<ECardTag> _tsEnchAddedTags;
    [ThreadStatic] private static HashSet<EHiddenTag> _tsEnchAddedHidden;
    [ThreadStatic] private static HashSet<ICard> _tsCardSet;
    [ThreadStatic] private static HashSet<InstanceId> _tsSeenInstanceIds;
    [ThreadStatic] private static HashSet<InstanceId> _tsCollectSeenIds;
    [ThreadStatic] private static List<ICard> _tsPriScratch;
    [ThreadStatic] private static HashSet<(InstanceId, int)> _tsSeenHintPairs;

    /// <summary>
    /// 拖拽 Top 1 根治：按 (GameSimVersion, TemplateId, Enchantment) 脏标按需同步，同版本同附魔 O(1) 零反射直接返回；
    /// 附魔定义优先走强类型 TCardItem.Enchantments 避免 GetEnchantments() 分配 ReadOnlyDictionary，且未变化时不新建 HashSet！
    /// </summary>
    private static void SyncClientCardTagsAndHiddenTags(ICard card)
    {
        if (card == null) return;
        try
        {
            InstanceId iid = card.GetInstanceId();
            var tpl = card.GetTemplate();
            Guid tplId = tpl != null ? tpl.Id : Guid.Empty;

            EEnchantmentType? enchNullable = null;
            if (_itemCardRuntimeType != null && _itemCardRuntimeType.IsInstanceOfType(card))
            {
                if (_itemGetEnchantmentDelegate != null)
                {
                    enchNullable = _itemGetEnchantmentDelegate(card);
                }
                else if (_itemEnchantmentProp != null && _itemEnchantmentProp.DeclaringType.IsInstanceOfType(card))
                {
                    if (_itemEnchantmentProp.GetValue(card) is EEnchantmentType et) enchNullable = et;
                }
            }

            int enchCode = enchNullable.HasValue ? (int)enchNullable.Value : -1;
            long curVer = Volatile.Read(ref _gameSimVersion);

            if (_cardTagSyncStamps.TryGetValue(iid, out var stamp)
                && stamp.GameSimVersion == curVer
                && stamp.EnchantmentCode == enchCode
                && stamp.TemplateId == tplId)
            {
                return;
            }

            var desiredTags = _tsDesiredTags ??= new HashSet<ECardTag>();
            var desiredHidden = _tsDesiredHidden ??= new HashSet<EHiddenTag>();
            var enchAddedTags = _tsEnchAddedTags ??= new HashSet<ECardTag>();
            var enchAddedHidden = _tsEnchAddedHidden ??= new HashSet<EHiddenTag>();
            desiredTags.Clear();
            desiredHidden.Clear();
            enchAddedTags.Clear();
            enchAddedHidden.Clear();

            if (tpl != null)
            {
                // Layer 1 纵深防御：仅同步官方合法标签，绝对拦截 "Tiny" 衍生伪标签与越界枚举值写入 Tags/HiddenTags；
                // 对独立自定义卡（RFC 4122 UUIDv5）只消费其自身干净模板标签，零外部底壳污染。
                if (tpl.HiddenTags != null)
                {
                    foreach (var ht in tpl.HiddenTags)
                    {
                        if (IsSafeSyncHiddenTag(ht)) desiredHidden.Add(ht);
                    }
                }
                if (tpl.Tags != null)
                {
                    foreach (var tg in tpl.Tags)
                    {
                        if (IsSafeSyncCardTag(tg)) desiredTags.Add(tg);
                    }
                }
            }

            if (enchNullable.HasValue)
            {
                EEnchantmentType enchType = enchNullable.Value;
                TEnchantment enchDef = null;
                if (tpl is TCardItem itemTpl && itemTpl.Enchantments != null)
                {
                    itemTpl.Enchantments.TryGetValue(enchType, out enchDef);
                }
                else if (_itemGetEnchantmentsMethod != null && _itemGetEnchantmentsMethod.DeclaringType.IsInstanceOfType(card))
                {
                    if (_itemGetEnchantmentsMethod.Invoke(card, null) is IReadOnlyDictionary<EEnchantmentType, TEnchantment> roDict)
                    {
                        roDict.TryGetValue(enchType, out enchDef);
                    }
                }

                if (enchDef != null)
                {
                    if (enchDef.HiddenTags != null)
                    {
                        foreach (var ht in enchDef.HiddenTags)
                        {
                            if (!IsSafeSyncHiddenTag(ht)) continue;
                            if (!desiredHidden.Contains(ht)) enchAddedHidden.Add(ht);
                            desiredHidden.Add(ht);
                        }
                    }
                    if (enchDef.Tags != null)
                    {
                        foreach (var tg in enchDef.Tags)
                        {
                            if (!IsSafeSyncCardTag(tg)) continue;
                            if (!desiredTags.Contains(tg)) enchAddedTags.Add(tg);
                            desiredTags.Add(tg);
                        }
                    }
                }
            }

            HashSet<ECardTag> cardTags = _cardGetTagsDelegate != null && _clientCardType != null && _clientCardType.IsInstanceOfType(card)
                ? _cardGetTagsDelegate(card)
                : (_cardTagsProp != null && _cardTagsProp.DeclaringType.IsInstanceOfType(card) ? _cardTagsProp.GetValue(card) as HashSet<ECardTag> : null);

            bool hasPrev = _enchDynamicSyncedTags.TryGetValue(iid, out var prevSynced);
            if (hasPrev)
            {
                if (card.HiddenTags != null && prevSynced.Hidden.Count > 0)
                {
                    foreach (var oldHt in prevSynced.Hidden)
                    {
                        if (!desiredHidden.Contains(oldHt)) card.HiddenTags.Remove(oldHt);
                    }
                }
                if (cardTags != null && prevSynced.Tags.Count > 0)
                {
                    foreach (var oldTg in prevSynced.Tags)
                    {
                        if (!desiredTags.Contains(oldTg)) cardTags.Remove(oldTg);
                    }
                }
            }

            if (card.HiddenTags != null)
            {
                foreach (var ht in desiredHidden)
                {
                    if (IsSafeSyncHiddenTag(ht)) card.HiddenTags.Add(ht);
                }
            }
            if (cardTags != null)
            {
                foreach (var tg in desiredTags)
                {
                    if (IsSafeSyncCardTag(tg)) cardTags.Add(tg);
                }
            }

            static bool IsSafeSyncCardTag(ECardTag tg)
            {
                int v = (int)tg;
                if (v < (int)ECardTag.Weapon) return false;
                if (v <= (int)ECardTag.Instrument) return true;
                return Enum.IsDefined(typeof(ECardTag), tg)
                    && !string.Equals(tg.ToString(), "Tiny", StringComparison.OrdinalIgnoreCase);
            }

            static bool IsSafeSyncHiddenTag(EHiddenTag ht)
            {
                int v = (int)ht;
                if (v < (int)EHiddenTag.Damage) return false;
                if (v <= (int)EHiddenTag.SpawnMusicNote) return true;
                return Enum.IsDefined(typeof(EHiddenTag), ht)
                    && !string.Equals(ht.ToString(), "Tiny", StringComparison.OrdinalIgnoreCase);
            }

            if (enchAddedTags.Count > 0 || enchAddedHidden.Count > 0)
            {
                // 仅当附魔动态标签集合真正变化时才替换缓存集合，彻底消灭无意义的 new HashSet×2 分配
                bool unchanged = hasPrev
                    && prevSynced.Tags.Count == enchAddedTags.Count
                    && prevSynced.Hidden.Count == enchAddedHidden.Count
                    && prevSynced.Tags.SetEquals(enchAddedTags)
                    && prevSynced.Hidden.SetEquals(enchAddedHidden);
                if (!unchanged)
                {
                    // T2-1：与 _cardTagSyncStamps 对齐的 256 单局上限，防止无尽/长局中无界累积历史卡牌动态附魔标签集合
                    if (_enchDynamicSyncedTags.Count >= 256 && !hasPrev)
                    {
                        _enchDynamicSyncedTags.Clear();
                    }
                    _enchDynamicSyncedTags[iid] = (new HashSet<ECardTag>(enchAddedTags), new HashSet<EHiddenTag>(enchAddedHidden));
                }
            }
            else if (hasPrev)
            {
                _enchDynamicSyncedTags.Remove(iid);
            }

            if (_cardTagSyncStamps.Count > 256)
            {
                _cardTagSyncStamps.Clear();
            }
            _cardTagSyncStamps[iid] = new CardTagSyncStamp
            {
                GameSimVersion = curVer,
                TemplateId = tplId,
                EnchantmentCode = enchCode,
            };
        }
        catch { }
    }

    private static IEnumerable FilterHintCardsTyped<TCard>(IEnumerable allCards, object me) where TCard : class
    {
        ICard meCard = me as ICard;
        InstanceId meId = meCard != null ? meCard.GetInstanceId() : default;

        // 两阶段零分配快路径：先扫描 IList<TCard> / ICollection<TCard> 并同步标签，若全部元素合法直接原样透传（0 新 List 分配）
        if (allCards is IList<TCard> typedListIn)
        {
            int count = typedListIn.Count;
            bool needsFilter = false;
            for (int i = 0; i < count; i++)
            {
                var item = typedListIn[i];
                if (item == null)
                {
                    needsFilter = true;
                    continue;
                }
                if (item is ICard card)
                {
                    SyncClientCardTagsAndHiddenTags(card);
                    if (!needsFilter)
                    {
                        bool isSelf = ReferenceEquals(item, me) || (meCard != null && card.GetInstanceId() == meId);
                        if (!isSelf && (card.Owner == null || card.State != ECardState.Alive
                            || (card.Type == ECardType.Item && card.Section != EInventorySection.Hand && card.Section != EInventorySection.Stash)))
                        {
                            needsFilter = true;
                        }
                    }
                }
            }
            if (!needsFilter) return allCards;

            var filtered = new List<TCard>(count);
            for (int i = 0; i < count; i++)
            {
                var item = typedListIn[i];
                if (item == null) continue;
                if (item is ICard card)
                {
                    bool isSelf = ReferenceEquals(item, me) || (meCard != null && card.GetInstanceId() == meId);
                    if (!isSelf)
                    {
                        if (card.Owner == null || card.State != ECardState.Alive) continue;
                        if (card.Type == ECardType.Item && card.Section != EInventorySection.Hand && card.Section != EInventorySection.Stash) continue;
                    }
                }
                filtered.Add(item);
            }
            return filtered;
        }

        if (allCards is ICollection<TCard> typedCol)
        {
            bool needsFilter = false;
            foreach (var item in typedCol)
            {
                if (item == null)
                {
                    needsFilter = true;
                    continue;
                }
                if (item is ICard card)
                {
                    SyncClientCardTagsAndHiddenTags(card);
                    if (!needsFilter)
                    {
                        bool isSelf = ReferenceEquals(item, me) || (meCard != null && card.GetInstanceId() == meId);
                        if (!isSelf && (card.Owner == null || card.State != ECardState.Alive
                            || (card.Type == ECardType.Item && card.Section != EInventorySection.Hand && card.Section != EInventorySection.Stash)))
                        {
                            needsFilter = true;
                        }
                    }
                }
            }
            if (!needsFilter) return allCards;

            var typedList = new List<TCard>(typedCol.Count);
            foreach (var item in typedCol)
            {
                if (item == null) continue;
                if (item is ICard card)
                {
                    bool isSelf = ReferenceEquals(item, me) || (meCard != null && card.GetInstanceId() == meId);
                    if (!isSelf)
                    {
                        if (card.Owner == null || card.State != ECardState.Alive) continue;
                        if (card.Type == ECardType.Item && card.Section != EInventorySection.Hand && card.Section != EInventorySection.Stash) continue;
                    }
                }
                typedList.Add(item);
            }
            return typedList;
        }

        var fallbackList = new List<TCard>(24);
        foreach (var obj in allCards)
        {
            if (obj is not TCard item) continue;
            if (item is ICard card)
            {
                SyncClientCardTagsAndHiddenTags(card);
                bool isSelf = ReferenceEquals(item, me) || (meCard != null && card.GetInstanceId() == meId);
                if (!isSelf)
                {
                    if (card.Owner == null || card.State != ECardState.Alive) continue;
                    if (card.Type == ECardType.Item && card.Section != EInventorySection.Hand && card.Section != EInventorySection.Stash) continue;
                }
            }
            fallbackList.Add(item);
        }
        return fallbackList;
    }

    private static IEnumerable DedupeHintsTyped<THint>(IEnumerable rawHints, ICard meCard) where THint : class
    {
        InstanceId selfId = meCard.GetInstanceId();
        var seenPairs = _tsSeenHintPairs ??= new HashSet<(InstanceId, int)>();
        seenPairs.Clear();

        // 两阶段零分配快路径：若 IList<THint> 无自指、无 null、无重复提示，直接原样返回（0 新 List 分配且绝不暴露共享缓冲）
        if (rawHints is IList<THint> rawList)
        {
            int count = rawList.Count;
            if (count == 0) return rawHints;

            bool needsFilter = false;
            for (int i = 0; i < count; i++)
            {
                var h = rawList[i];
                if (h == null)
                {
                    needsFilter = true;
                    break;
                }
                var targetObj = _hintGetCardDelegate?.Invoke(h);
                if (targetObj is ICard targetCard)
                {
                    InstanceId targetId = targetCard.GetInstanceId();
                    if (ReferenceEquals(targetObj, meCard) || targetId == selfId)
                    {
                        needsFilter = true;
                        break;
                    }
                    int typeCode = _hintGetTypeCodeDelegate != null ? _hintGetTypeCodeDelegate(h) : 0;
                    if (!seenPairs.Add((targetId, typeCode)))
                    {
                        needsFilter = true;
                        break;
                    }
                }
            }

            if (!needsFilter) return rawHints;

            seenPairs.Clear();
            var filteredList = new List<THint>(count);
            for (int i = 0; i < count; i++)
            {
                var h = rawList[i];
                if (h == null) continue;
                var targetObj = _hintGetCardDelegate?.Invoke(h);
                if (targetObj is ICard targetCard)
                {
                    InstanceId targetId = targetCard.GetInstanceId();
                    if (ReferenceEquals(targetObj, meCard) || targetId == selfId)
                        continue;
                    int typeCode = _hintGetTypeCodeDelegate != null ? _hintGetTypeCodeDelegate(h) : 0;
                    if (!seenPairs.Add((targetId, typeCode)))
                        continue;
                }
                filteredList.Add(h);
            }
            return filteredList;
        }

        var fallbackFiltered = new List<THint>(8);
        foreach (var obj in rawHints)
        {
            if (obj is not THint h) continue;
            var targetObj = _hintGetCardDelegate?.Invoke(h);
            if (targetObj is ICard targetCard)
            {
                InstanceId targetId = targetCard.GetInstanceId();
                if (ReferenceEquals(targetObj, meCard) || targetId == selfId)
                    continue;

                int typeCode = _hintGetTypeCodeDelegate != null ? _hintGetTypeCodeDelegate(h) : 0;
                if (!seenPairs.Add((targetId, typeCode)))
                    continue;
            }
            fallbackFiltered.Add(h);
        }

        return fallbackFiltered;
    }

    private static void HintServiceListHintsPrefix(object me, ref IEnumerable allCards)
    {
        try
        {
            if (me is ICard meCard)
            {
                SyncClientCardTagsAndHiddenTags(meCard);
            }

            if (allCards == null || _filterHintCardsFast == null) return;
            allCards = _filterHintCardsFast(allCards, me);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.HintServiceListHintsPrefix: " + ex.Message);
        }
    }

    private static void HintServiceListHintsPostfix(object me, ref IEnumerable __result)
    {
        try
        {
            if (__result == null || me is not ICard meCard || _dedupeHintsFast == null) return;
            __result = _dedupeHintsFast(__result, meCard);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.HintServiceListHintsPostfix: " + ex.Message);
        }
    }

    private static class EnumToInt32<TEnum> where TEnum : struct, Enum
    {
        internal static readonly Func<TEnum, int> Convert = Compile();

        private static Func<TEnum, int> Compile()
        {
            var p = Expression.Parameter(typeof(TEnum), "v");
            return Expression.Lambda<Func<TEnum, int>>(Expression.Convert(p, typeof(int)), p).Compile();
        }
    }

    private static bool CheckAndUpdateShowCardHintDedupe(object instance, EContainerSocketId? socketId, int secVal)
    {
        if (instance is not UnityEngine.Object uo || uo == null) return true;

        int ctrlId = uo.GetInstanceID();
        ICard cardData = _cardCtrlGetCardDataDelegate?.Invoke(instance);
        InstanceId cardId = cardData != null ? cardData.GetInstanceId() : default;
        bool hasSocket = socketId.HasValue;
        int sockVal = hasSocket ? (int)socketId.Value : -1;
        bool sellZone = _currentSellZoneHovered;
        long simVer = Volatile.Read(ref _gameSimVersion);

        if (_hasActiveHintCache
            && ctrlId == _lastHintCardCtrlId
            && cardId == _lastHintCardInstanceId
            && hasSocket == _lastHintHasSocket
            && sockVal == _lastHintSocketVal
            && secVal == _lastHintSectionVal
            && sellZone == _lastHintSellZone
            && simVer == _lastHintGameSimVer)
        {
            return false;
        }

        _hasActiveHintCache = true;
        _lastHintCardCtrlId = ctrlId;
        _lastHintCardInstanceId = cardId;
        _lastHintHasSocket = hasSocket;
        _lastHintSocketVal = sockVal;
        _lastHintSectionVal = secVal;
        _lastHintSellZone = sellZone;
        _lastHintGameSimVer = simVer;
        return true;
    }

    /// <summary>
    /// 拖拽 Top 1（零装箱泛型闭包）：CardController.ShowCardHint 帧级/状态级去重。
    /// 直接以精确枚举值类型 TSection 接参并通过预编译 EnumToInt32 转换，彻底消灭每次调用的枚举装箱！
    /// </summary>
    private static bool CardControllerShowCardHintPrefixGeneric<TSection>(object __instance, EContainerSocketId? socketId, TSection section)
        where TSection : struct, Enum
    {
        try
        {
            return CheckAndUpdateShowCardHintDedupe(__instance, socketId, EnumToInt32<TSection>.Convert(section));
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CardControllerShowCardHintPrefixGeneric: " + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// 拖拽 Top 1：CardController.ShowCardHint 帧级/状态级去重（兼容回退签名）。
    /// 当同一卡牌在同一槽位、同一分区、同一售卖区状态且 GameSim 版本未变化时直接短路，砍掉 95%+ 无效每帧高亮重算！
    /// </summary>
    private static bool CardControllerShowCardHintPrefix(object __instance, EContainerSocketId? socketId, object section)
    {
        try
        {
            int secVal = section != null ? Convert.ToInt32(section) : -1;
            return CheckAndUpdateShowCardHintDedupe(__instance, socketId, secVal);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CardControllerShowCardHintPrefix: " + ex.Message);
        }
        return true;
    }

    private static void ResetHintDedupePostfix()
    {
        try
        {
            ResetShowCardHintDedupeCache();
        }
        catch { }
    }

    /// <summary>
    /// 拖拽 Top 1 + P1-47：ItemController.PreviewMove 微位移短路守卫（零 WeakReference、消除正常拖动双倍 CanPreviewMove）。
    /// 总是先记录当前拖拽卡牌静态引用；仅在命中微位移短路阈值时才执行 CanPreviewMove() 与售卖区/储物区保真判定，
    /// 正常拖动直接返回 true 交由原方法（或 VanillaRuntimeHotpathPatches）执行唯一一次 CanPreviewMove()！
    /// </summary>
    private static bool ItemControllerPreviewMovePrefix(Component __instance, Vector3 worldPosition, ref bool __result)
    {
        try
        {
            if (__instance == null) return true;

            _activeDraggingItem = __instance;

            if (_itemGetIsDraggingDelegate != null && !_itemGetIsDraggingDelegate(__instance))
            {
                _lastPreviewItemId = 0;
                return true;
            }

            int id = __instance.GetInstanceID();
            int frame = Time.frameCount;
            bool storageOpen = _dataGetIsStorageOpenDelegate != null && _dataGetIsStorageOpenDelegate();

            if (id == _lastPreviewItemId
                && storageOpen == _lastPreviewStorageOpen
                && frame - _lastPreviewFrame <= 2
                && (worldPosition - _lastPreviewWorldPos).sqrMagnitude < 0.000004f)
            {
                // P1-47：仅在即将微位移短路时才调用原生 CanPreviewMove() 校验（含锁定 Tooltip、PvP 战后敌方卡、储物箱区隔等），
                // 避免常规拖动帧在 Prefix 和原方法各调用一次 CanPreviewMove()
                if (_itemCanPreviewMoveDelegate == null)
                    return true;

                if (!_itemCanPreviewMoveDelegate(__instance))
                {
                    _lastPreviewItemId = 0;
                    return true;
                }

                // 必须具备完整的售卖区/储物区检测委托与 BoardManager 实例，否则放行原方法以免吞掉区域判定
                var bm = GameInspector.GetBoardManagerCached();
                if (bm == null || (bm is UnityEngine.Object bmUo && bmUo == null)
                    || _itemCheckForSellZoneDelegate == null
                    || _itemCheckForStorageToyDelegate == null
                    || _itemGetHoveringStorageDelegate == null
                    || _itemSetHoveringStorageDelegate == null
                    || _bmSetSellZoneHoveredDelegate == null
                    || _bmActiveStorageToyField == null
                    || _cardCtrlGetBoardSectionIntDelegate == null)
                {
                    return true;
                }

                __instance.transform.position = worldPosition;

                int sectionInt = _cardCtrlGetBoardSectionIntDelegate(__instance);
                if (sectionInt != _opponentBoardSectionIntValue)
                {
                    _bmSetSellZoneHoveredDelegate(bm, _itemCheckForSellZoneDelegate(__instance));
                }

                bool prevHoveringStorage = _itemGetHoveringStorageDelegate(__instance);
                bool nowHoveringStorage = _itemCheckForStorageToyDelegate(__instance);
                _itemSetHoveringStorageDelegate(__instance, nowHoveringStorage);
                if (prevHoveringStorage != nowHoveringStorage)
                {
                    var toy = _bmActiveStorageToyField.GetValue(bm);
                    if (toy != null && !(toy is UnityEngine.Object toyUo && toyUo == null))
                    {
                        if (prevHoveringStorage && !nowHoveringStorage && !storageOpen)
                        {
                            _storageToyCloseMethod?.Invoke(toy, null);
                        }
                        else if (nowHoveringStorage && !prevHoveringStorage)
                        {
                            _storageToyOpenMethod?.Invoke(toy, null);
                        }
                    }
                }

                _lastPreviewFrame = frame;
                __result = true;
                return false;
            }

            _lastPreviewItemId = id;
            _lastPreviewWorldPos = worldPosition;
            _lastPreviewStorageOpen = storageOpen;
            _lastPreviewFrame = frame;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ItemControllerPreviewMovePrefix: " + ex.Message);
        }
        return true;
    }

    /// <summary>
    /// 拖拽 Top 1：取代旧 PreviewMovePostfix 的每帧二次 CheckForSellZone()！
    /// 仅在 BoardManager.SetSellZoneHovered(bool) 状态真正发生跳变时触发一次，进入售卖区瞬间以真实 LeftSocketId 刷新高亮。
    /// </summary>
    private static void BoardSetSellZoneHoveredPostfix(bool isHovered)
    {
        try
        {
            if (isHovered == _currentSellZoneHovered) return;
            _currentSellZoneHovered = isHovered;
            ResetShowCardHintDedupeCache();

            if (!isHovered || _cardCtrlShowCardHintMethod == null) return;
            var draggingItem = _activeDraggingItem;
            if (draggingItem == null)
                return;

            var cardData = _cardCtrlGetCardDataDelegate?.Invoke(draggingItem);
            var boardSection = _cardCtrlGetBoardSectionDelegate?.Invoke(draggingItem);
            if (cardData == null || boardSection == null) return;

            _cardCtrlShowCardHintMethod.Invoke(draggingItem, new object[] { cardData.LeftSocketId, boardSection });
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardSetSellZoneHoveredPostfix: " + ex.Message);
        }
    }

    private static void ItemControllerFinishMovePostfix()
    {
        try
        {
            ResetDragPreviewDedupeCache();
            BazaarLauncher.Modules.PerfOptimizerModule.ResetDragHoverCaches();
        }
        catch { }
    }

    private static void ItemControllerCancelDragPostfix()
    {
        try
        {
            ResetDragPreviewDedupeCache();
            BazaarLauncher.Modules.PerfOptimizerModule.ResetDragHoverCaches();
        }
        catch { }
    }

}
