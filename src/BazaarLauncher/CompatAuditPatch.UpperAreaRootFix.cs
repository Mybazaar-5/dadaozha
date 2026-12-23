using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarBattleService.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarLauncher.Core;
using BazaarLauncher.Modules.DesktopR16;
using DG.Tweening;
using HarmonyLib;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.SequenceFramework;
using TheBazaar.SequenceFramework.VisualSequences;
using TheBazaar.UI.EncounterPicker;
using TheBazaar.UI.Tooltips;
using UnityEngine;
using UnityEngine.EventSystems;

namespace BazaarLauncher;

/// <summary>
/// 上半区「空羊皮卷 / 星光迷雾（无选项、无奖励、无按钮）」四层彻底根治方案（PC 端）：
///   Layer 1（协议/消息串行）：严格 FIFO 异步串行管线串行化同一 NetMessageAggregate 拆出的多条 NetMessageGameSim 与尾部 NetMessageGameStateSync（战斗序列完全旁路，带 4s 单帧超时与离局清空），彻底阻断并发撞毁单例 GameSimHandler 及 UpdateFromStateSync 误删新生成卡牌；
///   Layer 2（状态机与 Picker 死锁）：消除 LevelUpState 冗余二次 AppState.SetState、AppState.SetState(Type,bool) 同消息重入与连续升级误关横幅；为 TransitionInComponent.AwaitEncounterPickerExit 加 1.5s 硬超时，修复 ShowAlternateEncouterPickerSand:183 typo 与 EncounterPickerMapController.EndLoop/Hide 早退漏尾；
///   Layer 3（背包动画代际令牌）：彻底废弃会唤醒旧 PlayStashOut 的 StopTimeline 反噬写法，改为每张 EncounterController 独立单调代际令牌 + CancellationTokenSource 取消旧任务，并在 PlayStashIn 无条件回挂权威卡槽、清 RerollWithStashOpen，同时重构 BoardManager.HideStorageItems 为动态判空 + try/finally 解封 + RewardController 恢复；
///   Layer 4（零盲区终态不变量自检）：在 BoardManager.Update 0.5s 节流巡检，持续 >=1.8s 异常时自动校对状态、解除死锁、清滞留羊皮卷、基于权威 Data.Entities diff 缺失 CardController 并限频安全调 SpawnCards 重建，彻底消灭「退出重进才好」。
/// </summary>
internal static partial class CompatAuditPatch
{
    private const float UafSingleMessageTimeoutSec = 4.0f;
    private const float UafSameMsgSetStateWindowSec = 0.35f;
    private const float UafPickerExitHardTimeoutSec = 1.5f;
    private const float UafStashTimelineHardTimeoutSec = 3.0f;
    private const float UafUpdateTickIntervalSec = 0.5f;
    private const float UafInvariantAnomalyThresholdSec = 1.8f;
    private const float UafRespawnCooldownSec = 2.0f;
    private const int UafMaxRespawnRetriesPerKey = 3;
    private const float UafOrphanSubtreeGraceSec = 1.2f;
    private const float UafPendingRemovalRetrySec = 2.0f;
    private const float UafPendingRemovalHardDrainSec = 3.5f;
    private const float UafBusyLockHardTimeoutSec = 8.0f;
    private const float UafWaitingServerOrphanTimeoutSec = 6.0f;
    private const float UafOuterLockHardTimeoutSec = 12.0f;
    private const float UafMissingEncounterButtonsGraceSec = 1.2f;
    private const float UafCardPoseDriftGraceSec = 0.9f;

    // ── Layer 1：FIFO 异步串行消息队列 ────────────────────────────────────────
    private readonly struct SerializedNetEnvelope
    {
        public readonly NetMessageGameSim GameSim;
        public readonly NetMessageGameStateSync StateSync;
        public readonly int RunGen;

        public SerializedNetEnvelope(NetMessageGameSim sim, NetMessageGameStateSync sync, int runGen)
        {
            GameSim = sim;
            StateSync = sync;
            RunGen = runGen;
        }
    }

    private static readonly Queue<SerializedNetEnvelope> _uafMsgQueue = new();
    private static bool _uafPumpActive;
    private static bool _uafDispatchingFromQueue;
    private static bool _uafRaisedWaitingForServer;
    private static int _uafCombatAggregateDepth;
    private static int _uafAggregateDepth;
    private static int _uafQueueRunGen;
    private static Task _uafActiveSimTask;
    private static Task _uafActiveStateTask;
    private static WeakReference<Cmd> _uafCachedCmdRef;

    private static MethodInfo _uafAppStateOnGameSimReceivedMethod;
    private static MethodInfo _uafAppStateOnGameStateSyncReceivedMethod;
    private static FieldInfo _uafAppStateCachedCombatSimField;
    private static FieldInfo _uafAppStateCachedGameSimField;
    private static FieldInfo _uafAppStateGameSimHandlerField;
    private static FieldInfo _uafAppStateGameStateHandlerField;
    private static MethodInfo _uafGameSimHandlerHandleMethod;
    private static MethodInfo _uafGameSimHandlerSetProcMethod;
    private static MethodInfo _uafGameStateHandlerSetProcMethod;
    private static FieldInfo _uafGameStateHandlerPrivateProcField;
    private static PropertyInfo _uafPedestalCanHandleUpgradeProp;
    private static float _uafPumpLastProgressUnscaled = -1f;

    // ── Layer 2：双 SetState 去重 & EncounterPicker 死锁破除 ──────────────────
    private static Type _uafLastSetStateType;
    private static string _uafLastSetStateSimMsgId;
    private static float _uafLastSetStateUnscaledTime = -999f;

    private static MethodInfo _uafPickerOnPlayableCompleteMethod;
    private static MethodInfo _uafPickerEndLoopAwaitMethod;
    private static MethodInfo _uafPickerCompleteExitMethod;
    private static MethodInfo _uafPickerCancelHideTokenMethod;
    private static FieldInfo _uafPickerEndLoopTimeField;
    private static FieldInfo _uafPickerShouldLoopField;
    private static MethodInfo _uafPickerUpdateSpeedMethod;
    private static MethodInfo _uafPdPlayMethod;
    private static MethodInfo _uafTiIsProcessingSetter;
    private static MethodInfo _uafToIsProcessingSetter;
    private static FieldInfo _uafToClearBoardModelField;
    private static FieldInfo _uafToExperienceModelField;
    private static MethodInfo _uafTiShowBoardStateMethod;
    private static MethodInfo _uafTiShowEncounterCarpetMethod;
    private static MethodInfo _uafBmRevealBoardButtonsMethod;
    private static MethodInfo _uafBmRefreshFusionMethod;
    private static MethodInfo _uafBmCleanUpOppSocketsMethod;
    private static MethodInfo _uafVfxGenerateNonCombatMethod;
    private static FieldInfo _uafBmIsBoardStatePresLoadingField;
    private static MethodInfo _uafBmSetBoardStatePresLoadingMethod;
    private static FieldInfo _uafBmIsUnrollingField;
    private static MethodInfo _uafBmResetCarpetRollMethod;
    private static FieldInfo _uafBmOpponentCollectablesField;
    private static FieldInfo _uafNdCachedRunDayChangedField;
    private static readonly int _uafCarpetTargetLHash = Animator.StringToHash("TargetState_L");
    private static readonly int _uafCarpetTargetRHash = Animator.StringToHash("TargetState_R");
    private static bool _uafRevealCarpetWasSameState;
    private static CarpetController _uafRevealCarpetLastTarget;
    private static float _uafLastNewDayDeadlockHealUnscaled = -999f;
    private static int _uafNewDayDeadlockHealedCount;
    private static int _uafSameStateCarpetUnrollFastPathCount;

    // ── Layer 3：每张 EncounterController 独立单调代际令牌 ────────────────────
    private sealed class StashAnimGenBox
    {
        public int Gen;
        public CancellationTokenSource ActiveCts;
    }

    private static readonly ConditionalWeakTable<EncounterController, StashAnimGenBox> _uafStashGenTable = new();
    private static readonly object _uafStashGenLock = new();

    // ── Layer 4：BoardManager.Update 终态不变量自检与限频状态 ──────────────────
    private static float _uafNextInvariantTickUnscaled;
    private static float _uafLastUnpausedTickUnscaled = -1f;
    private static bool _uafWasPausedOnLastTick;
    private static float _uafPickerExitingObservedSince = -1f;
    private static float _uafCombatEntryGateObservedSince = -1f;
    private static int _uafCombatEntryGateHealedCount;
    private static int _uafPickerEndLoopFastCompletedCount;
    private static string _uafLastObservedAppStateName;
    private static float _uafAnomalyObservedSince = -1f;
    private static float _uafPendingRemovalObservedSince = -1f;
    private static bool _uafPendingRemovalRetried;
    private static float _uafBoardBusyObservedSince = -1f;
    private static float _uafWaitingServerOrphanObservedSince = -1f;
    private static float _uafSimHandlerStuckObservedSince = -1f;
    private static float _uafPresLoadingObservedSince = -1f;
    private static float _uafCarpetUnrollingObservedSince = -1f;
    private static float _uafMissingEncounterButtonsSince = -1f;
    private static float _uafLastEncounterButtonsRecoverUnscaled = -999f;
    private static float _uafLastRespawnUnscaled = -999f;
    private static float _uafLastReconcileUnscaled = -999f;
    private static float _uafLastStateDesyncFixUnscaled = -999f;
    private static bool _uafRespawnInFlight;
    private static ERunState? _uafLastObservedRunState;
    private static string _uafLastBrokenVisSignature;
    private static int _uafBrokenVisRepeatCount;
    private static float _uafLastBrokenVisHealUnscaled = -999f;
    private static readonly List<string> _uafBrokenVisSigScratch = new(8);
    private static readonly Dictionary<string, int> _uafRespawnAttemptsByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<ERunState, int> _uafStateDesyncAttempts = new();
    private static readonly List<Card> _uafMissingCardsScratch = new(8);
    private static readonly HashSet<InstanceId> _uafAliveControllerCardIdsScratch = new();
    private static readonly List<string> _uafMissingIdStringsScratch = new(8);

    // ── R2 / R3 / R4：反向僵尸控制器清扫、RewardController 10s 脱管防线与锁卡销毁前自动解锁 ──
    private sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Instance = new();
        public bool Equals(T x, T y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private static readonly HashSet<Card> _uafLiveEntityRefsScratch = new(ReferenceEqualityComparer<Card>.Instance);
    private static readonly HashSet<CardController> _uafDictCtrlRefsScratch = new(ReferenceEqualityComparer<CardController>.Instance);
    private static readonly List<KeyValuePair<Card, CardController>> _uafDictSnapshotScratch = new(32);
    private static readonly HashSet<int> _uafSeenZombieIdsScratch = new();
    private static readonly List<int> _uafStaleKeyPruneScratch = new(16);
    private static readonly Dictionary<int, float> _uafOrphanSubtreeObservedSince = new();

    private static MethodInfo _uafBmRemoveCardFromAnimQueuesMethod;
    private static FieldInfo _uafBmOppPortraitAnchorField;
    private static FieldInfo _uafBmOppPortraitMerchantField;
    private static FieldInfo _uafBmOppPortraitBattleField;
    private static PropertyInfo _uafTooltipPrimaryCtrlProp;
    private static PropertyInfo _uafTooltipSecondaryCtrlProp;
    private static FieldInfo _uafTooltipCurrentCardField;
    private static PropertyInfo _uafTooltipCurrentCardProp;
    private static MethodInfo _uafRewardSoundStopLoopMethod;
    private static MethodInfo _uafCardCtrlIsLockedSetter;
    private static MethodInfo _uafCardCtrlIsHoveringSetter;
    private static MethodInfo _uafEcEndFullscreenInspMethod;
    private static MethodInfo _uafEcRestoreBannerInspMethod;
    private static WeakReference<CardController> _uafLockedCardRef;
    private static readonly Dictionary<int, float> _uafPoseDriftObservedSince = new();
    private static readonly Dictionary<int, float> _uafCardTriggerTweenActiveUntil = new();
    private static readonly List<CardController> _uafHoverResetScratch = new(8);

    // ── R12：叠图根因四层根治（AddCardController 覆写驱逐 + R2b 同卡双影清扫 + Encounter/Item/Skill 池复用净化） ──
    private const float UafSupersededDupGraceSec = 0.25f;
    private static readonly HashSet<Card> _uafRegisteredLiveCardRefsScratch = new(ReferenceEqualityComparer<Card>.Instance);
    private static readonly HashSet<InstanceId> _uafRegisteredLiveInstIdsScratch = new();
    private static readonly List<Card> _uafLookupStaleKeysScratch = new(4);
    private static readonly List<CardController> _uafBmDirectOrphanEncScratch = new(8);

    private sealed class EncounterSetupGenBox
    {
        public int Gen;
        public bool HasSetupCard;
        public WeakReference<Card> ActiveCardRef;
    }

    private sealed class PendingEncounterSetupOwner
    {
        public WeakReference<EncounterController> ControllerRef;
        public int ExpectedGen;
    }

    private sealed class FrameGenBox
    {
        public int Gen;
    }

    private static readonly ConditionalWeakTable<EncounterController, EncounterSetupGenBox> _uafEcSetupGenTable = new();
    private static readonly ConditionalWeakTable<Card, PendingEncounterSetupOwner> _uafEcPendingCardSetupTable = new();
    private static readonly ConditionalWeakTable<TheBazaar.Game.CardFrames.ItemVisualsController, FrameGenBox> _uafItemFrameGenTable = new();
    private static readonly ConditionalWeakTable<SkillController, FrameGenBox> _uafSkillFrameGenTable = new();

    private static FieldInfo _uafLookupDictField;
    private static FieldInfo _uafBmProcessingSizeChangeField;
    private static FieldInfo _uafEcPortraitField;
    private static FieldInfo _uafEcAnimatedPortraitField;
    private static FieldInfo _uafEcBannerField;
    private static FieldInfo _uafEcBannerProbeField;
    private static FieldInfo _uafEcCardVisualsField;
    private static FieldInfo _uafEcBackgroundRendererField;
    private static FieldInfo _uafEcMyAnimatorField;
    private static FieldInfo _uafIvcFrameAnchorField;
    private static FieldInfo _uafIvcCurrentFrameField;
    private static FieldInfo _uafIvcCurrentBackField;
    private static FieldInfo _uafSkillCurrentFrameField;
    private static Type _uafSpineSkeletonAnimType;
    private static Type _uafSpineSkeletonPartsType;
    private static bool _uafInR12Evict;
    private static bool _uafLevelUpVisualHookInstalled;

    // 诊断计数
    private static int _uafSerializedQueuedCount;
    private static int _uafDedupedSetStateCount;
    private static int _uafPickerDeadlockBrokenCount;
    private static int _uafStashGenAbortedCount;
    private static int _uafInvariantRespawnCount;
    private static int _uafInvariantHealCount;
    private static int _uafSelectionUnlockCount;
    private static int _uafOrphanSubtreeEvictedCount;
    private static int _uafLockedTooltipPreUnlockCount;
    private static int _uafPendingRemovalDrainedCount;
    private static int _uafStaleRemoveExistingEvictedCount;
    private static int _uafGhostGuidEncounterCleanedCount;
    private static int _uafBusyLockRecoveredCount;
    private static int _uafOuterLockRecoveredCount;
    private static int _uafEncounterButtonsRecoveredCount;
    private static int _uafCardPoseHealedCount;
    private static int _uafTweenDriftGuardedCount;
    private static int _uafR12DuplicateEvictedCount;
    private static int _uafR12StaleSetupBlockedCount;
    private static int _uafR12VisualChildrenSanitizedCount;

    internal static bool IsSerializedNetMessageQueueBusy
        => _uafPumpActive || _uafMsgQueue.Count > 0;

    internal static void ClearUpperAreaRootFixCaches()
    {
        Interlocked.Increment(ref _uafQueueRunGen);
        _uafMsgQueue.Clear();
        _uafPumpActive = false;
        _uafDispatchingFromQueue = false;
        _uafCombatAggregateDepth = 0;
        _uafAggregateDepth = 0;
        _uafActiveSimTask = null;
        _uafActiveStateTask = null;
        if (_uafRaisedWaitingForServer)
        {
            _uafRaisedWaitingForServer = false;
            try
            {
                if (!IsCmdProcessingSafe())
                {
                    AppState.IsWaitingForServerResponse = false;
                }
            }
            catch { }
        }

        _uafLastSetStateType = null;
        _uafLastSetStateSimMsgId = null;
        _uafLastSetStateUnscaledTime = -999f;

        _uafNextInvariantTickUnscaled = 0f;
        _uafLastUnpausedTickUnscaled = -1f;
        _uafWasPausedOnLastTick = false;
        _uafPickerExitingObservedSince = -1f;
        _uafCombatEntryGateObservedSince = -1f;
        _uafLastObservedAppStateName = null;
        _uafAnomalyObservedSince = -1f;
        _uafPendingRemovalObservedSince = -1f;
        _uafPendingRemovalRetried = false;
        _uafBoardBusyObservedSince = -1f;
        _uafWaitingServerOrphanObservedSince = -1f;
        _uafSimHandlerStuckObservedSince = -1f;
        _uafPresLoadingObservedSince = -1f;
        _uafCarpetUnrollingObservedSince = -1f;
        _uafMissingEncounterButtonsSince = -1f;
        _uafLastEncounterButtonsRecoverUnscaled = -999f;
        _uafPumpLastProgressUnscaled = -1f;
        _uafLastRespawnUnscaled = -999f;
        _uafLastReconcileUnscaled = -999f;
        _uafLastStateDesyncFixUnscaled = -999f;
        _uafRespawnInFlight = false;
        _uafLastObservedRunState = null;
        _uafLastBrokenVisSignature = null;
        _uafBrokenVisRepeatCount = 0;
        _uafLastBrokenVisHealUnscaled = -999f;
        _uafRespawnAttemptsByKey.Clear();
        _uafStateDesyncAttempts.Clear();
        _uafOrphanSubtreeObservedSince.Clear();
        _uafPoseDriftObservedSince.Clear();
        _uafCardTriggerTweenActiveUntil.Clear();
        _uafLockedCardRef = null;
    }

    private static void PatchUpperAreaRootFix(SafeHarmonyPatcher patcher)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        try
        {
            // ── 缓存反射句柄 ──
            var appStateType = typeof(AppState);
            _uafAppStateOnGameSimReceivedMethod = AccessTools.Method(appStateType, "OnGameSimMessageReceived", new[] { typeof(NetMessageGameSim) });
            _uafAppStateOnGameStateSyncReceivedMethod = AccessTools.Method(appStateType, "OnGameStateSyncMessageReceived", new[] { typeof(NetMessageGameStateSync) });
            _uafAppStateCachedCombatSimField = appStateType.GetField("_cachedCombatSim", anyStatic);
            _uafAppStateCachedGameSimField = appStateType.GetField("_cachedGameSim", anyStatic);
            _uafAppStateGameSimHandlerField = appStateType.GetField("_gameSimHandler", anyStatic);
            _uafAppStateGameStateHandlerField = appStateType.GetField("_gameStateHandler", anyStatic);
            _uafPedestalCanHandleUpgradeProp = typeof(PedestalState).GetProperty("CanHandleCurrentUpgradeMessage", anyInst);

            var gshType = GameInspector.FindTypeSafe("TheBazaar.GameSimHandler");
            if (gshType != null)
            {
                _uafGameSimHandlerHandleMethod = AccessTools.Method(gshType, "Handle", new[] { typeof(NetMessageGameSim) });
                _uafGameSimHandlerSetProcMethod = gshType.GetProperty("IsProcessing", anyInst)?.GetSetMethod(nonPublic: true);
            }
            var gsthTypePre = GameInspector.FindTypeSafe("TheBazaar.GameStateHandler");
            if (gsthTypePre != null)
            {
                _uafGameStateHandlerSetProcMethod = gsthTypePre.GetProperty("IsProcessing", anyInst)?.GetSetMethod(nonPublic: true);
                _uafGameStateHandlerPrivateProcField = gsthTypePre.GetField("_isProcessing", anyInst);
            }

            var pickerType = typeof(EncounterPickerMapController);
            _uafPickerOnPlayableCompleteMethod = AccessTools.Method(pickerType, "OnPlayableComplete");
            _uafPickerEndLoopAwaitMethod = AccessTools.Method(pickerType, "EndLoopAwait", Type.EmptyTypes);
            _uafPickerCompleteExitMethod = AccessTools.Method(pickerType, "CompleteExit", Type.EmptyTypes);
            _uafPickerCancelHideTokenMethod = AccessTools.Method(pickerType, "CancelHideToken", Type.EmptyTypes);
            _uafPickerEndLoopTimeField = pickerType.GetField("endLoopTime", anyInst);
            _uafPickerShouldLoopField = pickerType.GetField("shouldLoop", anyInst);
            _uafPickerUpdateSpeedMethod = AccessTools.Method(pickerType, "UpdateSpeed", new[] { typeof(double) });

            var tiType = typeof(TransitionInComponent);
            _uafTiIsProcessingSetter = tiType.GetProperty("IsProcessing", anyInst)?.GetSetMethod(nonPublic: true);
            _uafTiShowBoardStateMethod = AccessTools.Method(tiType, "ShowBoardState", Type.EmptyTypes);
            _uafTiShowEncounterCarpetMethod = AccessTools.Method(tiType, "ShowEncounterCarpet", Type.EmptyTypes);
            _tiEncounterPickerModelField ??= tiType.GetField("_encounterPickerDataModel", anyInst);
            _tiAltEncounterPickerModelField ??= tiType.GetField("_alternateEncounterPickerDataModel", anyInst);

            var toType = typeof(TransitionOutComponent);
            _uafToIsProcessingSetter = toType.GetProperty("IsProcessing", anyInst)?.GetSetMethod(nonPublic: true);
            _uafToClearBoardModelField = toType.GetField("_clearBoardDataModel", anyInst);
            _uafToExperienceModelField = toType.GetField("_experienceDataModel", anyInst);

            var bmType = typeof(BoardManager);
            _uafBmRevealBoardButtonsMethod = AccessTools.Method(bmType, "RevealBoardButtons", Type.EmptyTypes);
            _uafBmRefreshFusionMethod = AccessTools.Method(bmType, "RefreshFusion", Type.EmptyTypes);
            _uafBmCleanUpOppSocketsMethod = AccessTools.Method(bmType, "CleanUpOpponentBoardAnchorSockets", Type.EmptyTypes);
            _uafBmRemoveCardFromAnimQueuesMethod = AccessTools.Method(bmType, "RemoveCardFromAnimationQueues", new[] { typeof(CardController) });
            _bmOpponentBoardAnchorField ??= bmType.GetField("opponentBoardAnchor", anyInst);
            _bmCardsForFuseField ??= bmType.GetField("cardsForFuse", anyInst);
            _uafBmOppPortraitAnchorField = bmType.GetField("opponentPortraitAnchor", anyInst);
            _uafBmOppPortraitMerchantField = bmType.GetField("opponentPortraitMerchant", anyInst);
            _uafBmOppPortraitBattleField = bmType.GetField("opponentPortraitBattle", anyInst);
            _uafVfxGenerateNonCombatMethod = AccessTools.Method(
                typeof(VFXManager),
                "GenerateNonCombatVFX",
                new[] { typeof(CardController), typeof(CardController), typeof(ActionType) });
            _uafBmIsBoardStatePresLoadingField = bmType.GetField("_isLoadingCollectibles", anyInst);
            _uafBmSetBoardStatePresLoadingMethod = bmType.GetProperty("IsBoardStatePresentationLoading", anyInst)?.GetSetMethod(nonPublic: true);
            _uafBmIsUnrollingField = bmType.GetField("_isUnrolling", anyInst);
            _uafBmResetCarpetRollMethod = AccessTools.Method(bmType, "ResetCarpetRoll", Type.EmptyTypes);
            _uafBmOpponentCollectablesField = bmType.GetField("opponentCollectables", anyInst);
            _uafNdCachedRunDayChangedField = typeof(NewDayTransitionController).GetField("_cachedRunDayChanged", anyInst);

            var tipParentType = typeof(TooltipParentComponent);
            _uafTooltipPrimaryCtrlProp = tipParentType.GetProperty("CardTooltipController", anyInst);
            _uafTooltipSecondaryCtrlProp = tipParentType.GetProperty("SecondaryCardTooltipController", anyInst);
            var tipCtrlType = typeof(CardTooltipController);
            _uafTooltipCurrentCardField = tipCtrlType.GetField("_currentCard", anyInst);
            _uafTooltipCurrentCardProp = tipCtrlType.GetProperty("CurrentCard", anyInst);
            _uafCardCtrlIsLockedSetter = typeof(CardController)
                .GetProperty(nameof(CardController.IsLockedToSocket), anyInst)?
                .GetSetMethod(nonPublic: true);
            _uafCardCtrlIsHoveringSetter = typeof(CardController)
                .GetProperty(nameof(CardController.IsHovering), anyInst)?
                .GetSetMethod(nonPublic: true);
            _uafEcEndFullscreenInspMethod = AccessTools.Method(typeof(EncounterController), "EndFullscreenInspection", Type.EmptyTypes);
            _uafEcRestoreBannerInspMethod = AccessTools.Method(typeof(EncounterController), "RestoreBannerAfterFullscreenInspection", Type.EmptyTypes);

            var rcType = typeof(RewardController);
            _w5RewardWasPurchasedField ??= rcType.GetField("_wasPurchased", anyInst);
            _w5RewardHideCompleteField ??= rcType.GetField("hideComplete", anyInst);
            _w5RcRevealCompleteField ??= rcType.GetField("revealComplete", anyInst);
            _rewardSoundHandlerField ??= rcType.GetField("soundRewardHandler", anyInst);
            if (_rewardSoundHandlerField != null)
            {
                _uafRewardSoundStopLoopMethod = _rewardSoundHandlerField.FieldType.GetMethod(
                    "StopRewardLoop", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(GameObject) }, null);
            }

            var pdType = _lsuEcStashInTimelineField?.FieldType
                ?? _lsuEcStashOutTimelineField?.FieldType
                ?? GameInspector.FindTypeSafe("UnityEngine.Playables.PlayableDirector");
            if (pdType != null)
            {
                EnsurePlayableDirectorReflectionCached(pdType);
                _uafPdPlayMethod = pdType.GetMethod("Play", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            }

            // ════════════════════════════════════════════════════════════════
            //  Layer 1：FIFO 异步串行消息管线（防多 GameSim 与尾部 GameStateSync 互撞）
            // ════════════════════════════════════════════════════════════════
            var netProcType = GameInspector.FindTypeSafe("TheBazaar.NetMessageProcessor");
            if (netProcType != null)
            {
                var receiveM = AccessTools.Method(netProcType, "Receive", new[] { typeof(INetMessage), typeof(bool) });
                if (receiveM != null)
                {
                    patcher.TryPatchMethod(
                        receiveM,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaNetProcReceivePrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaNetProcReceiveFinalizer)),
                        optional: true,
                        label: "Compat.UpperAreaRootFix.NetMessageProcessor.Receive");
                }
            }

            if (_uafAppStateOnGameSimReceivedMethod != null)
            {
                patcher.TryPatchMethod(
                    _uafAppStateOnGameSimReceivedMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaOnGameSimReceivedPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.AppState.OnGameSimMessageReceived");
            }

            if (_uafAppStateOnGameStateSyncReceivedMethod != null)
            {
                patcher.TryPatchMethod(
                    _uafAppStateOnGameStateSyncReceivedMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaOnGameStateSyncReceivedPrefix)),
                    prefixPriority: Priority.High,
                    optional: true,
                    label: "Compat.UpperAreaRootFix.AppState.OnGameStateSyncMessageReceived");
            }

            if (gshType != null)
            {
                var simHandleMsg = AccessTools.Method(gshType, "HandleMessage", new[] { typeof(NetMessageGameSim) });
                if (simHandleMsg != null)
                {
                    patcher.TryPatchMethod(
                        simHandleMsg,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaGameSimHandleMessagePostfix)),
                        optional: true,
                        label: "Compat.UpperAreaRootFix.GameSimHandler.HandleMessage");
                }
            }

            var gsthType = GameInspector.FindTypeSafe("TheBazaar.GameStateHandler");
            if (gsthType != null)
            {
                var stateHandleMsg = AccessTools.Method(gsthType, "HandleMessage", new[] { typeof(NetMessageGameStateSync) });
                if (stateHandleMsg != null)
                {
                    patcher.TryPatchMethod(
                        stateHandleMsg,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaGameStateHandleMessagePrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaGameStateHandleMessagePostfix)),
                        optional: true,
                        label: "Compat.UpperAreaRootFix.GameStateHandler.HandleMessage");
                }
            }

            // ════════════════════════════════════════════════════════════════
            //  Layer 2：双 SetState 去重 & EncounterPicker 无限死锁破除
            // ════════════════════════════════════════════════════════════════
            var lvlStateOnSim = AccessTools.Method(typeof(LevelUpState), "OnGameSimMessage", new[] { typeof(NetMessageGameSim) });
            if (lvlStateOnSim != null)
            {
                patcher.TryPatchMethod(
                    lvlStateOnSim,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLevelUpStateOnGameSimPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.LevelUpState.OnGameSimMessage");
            }

            var appSetStateType = AccessTools.Method(appStateType, "SetState", new[] { typeof(Type), typeof(bool) });
            if (appSetStateType != null)
            {
                patcher.TryPatchMethod(
                    appSetStateType,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaAppStateSetStateTypePrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.AppState.SetState(Type,bool)");
            }

            var lvlVisOnStateChanged = AccessTools.Method(typeof(LevelUpVisualController), "OnStateChanged", new[] { typeof(StateChangedEvent) });
            if (lvlVisOnStateChanged != null)
            {
                if (patcher.TryPatchMethod(
                    lvlVisOnStateChanged,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLevelUpVisualOnStateChangedPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLevelUpVisualOnStateChangedPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.LevelUpVisualController.OnStateChanged"))
                {
                    _uafLevelUpVisualHookInstalled = true;
                }
            }

            var awaitPickerExit = AccessTools.Method(tiType, "AwaitEncounterPickerExit", Type.EmptyTypes);
            if (awaitPickerExit != null)
            {
                patcher.TryPatchMethod(
                    awaitPickerExit,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaAwaitEncounterPickerExitPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.TransitionInComponent.AwaitEncounterPickerExit");
            }

            var showAltSand = AccessTools.Method(tiType, "ShowAlternateEncouterPickerSand", Type.EmptyTypes);
            if (showAltSand != null)
            {
                patcher.TryPatchMethod(
                    showAltSand,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaShowAlternateSandPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.TransitionInComponent.ShowAlternateEncouterPickerSand");
            }

            var pickerEndLoop = AccessTools.Method(pickerType, "EndLoop", new[] { typeof(CancellationToken), typeof(bool) });
            if (pickerEndLoop != null)
            {
                if (pickerEndLoop.ReturnType == typeof(Task))
                {
                    patcher.TryPatchMethod(
                        pickerEndLoop,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerEndLoopPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerEndLoopPostfix)),
                        optional: true,
                        label: "Compat.UpperAreaRootFix.EncounterPickerMapController.EndLoop");
                }
                else if (pickerEndLoop.ReturnType == typeof(Task<bool>))
                {
                    // 21.1 将 EndLoop 返回值改为 Task<bool>：挂强类型 Task<bool> Prefix/Postfix，
                    // 既零 InvalidCastException，又恢复 SkipBoardRevealEffect 即时 CompleteExit() 与 UpdateSpeed 尾段提速
                    patcher.TryPatchMethod(
                        pickerEndLoop,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerEndLoopBoolPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerEndLoopBoolPostfix)),
                        optional: true,
                        label: "Compat.UpperAreaRootFix.EncounterPickerMapController.EndLoop");
                }
            }

            var pickerHide = AccessTools.Method(pickerType, "Hide", Type.EmptyTypes);
            if (pickerHide != null)
            {
                patcher.TryPatchMethod(
                    pickerHide,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerHidePostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.EncounterPickerMapController.Hide");
            }

            // BUG-PYMS [6b] / BUG-WFL8 PC<->Android 双端对称加固：
            // 原版 EncounterPickerMapController.HideVFX(double) 仅由 EncounterPickerMapController.cs:83 Hide()（开背包分支）单点调用，
            // 调用后无后续状态覆写（满足 L3-5）。原版漏置 shouldLoop=false 且在已停播/已过 endLoopTime 时永不触发 OnPlayableComplete。
            var pickerHideVfx = AccessTools.Method(pickerType, "HideVFX", new[] { typeof(double) });
            if (pickerHideVfx != null)
            {
                patcher.TryPatchMethod(
                    pickerHideVfx,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerHideVfxPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.EncounterPickerMapController.HideVFX");
            }

            // ════════════════════════════════════════════════════════════════
            //  Layer 3：背包动画代际令牌重构（取代 StopTimeline 反噬）+ HideStorageItems 重构
            // ════════════════════════════════════════════════════════════════
            var ecType = typeof(EncounterController);
            var playStashIn = AccessTools.Method(ecType, "PlayStashIn", Type.EmptyTypes);
            if (playStashIn != null)
            {
                patcher.TryPatchMethod(
                    playStashIn,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterPlayStashInPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.EncounterController.PlayStashIn");
            }

            var playStashOut = AccessTools.Method(ecType, "PlayStashOut", new[] { typeof(bool) });
            if (playStashOut != null)
            {
                patcher.TryPatchMethod(
                    playStashOut,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterPlayStashOutPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.EncounterController.PlayStashOut");
            }

            var hideStorageItems = AccessTools.Method(bmType, "HideStorageItems", new[] { typeof(List<GameObject>) });
            if (hideStorageItems != null)
            {
                patcher.TryPatchMethod(
                    hideStorageItems,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaBoardHideStorageItemsPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.HideStorageItems");
            }

            // ════════════════════════════════════════════════════════════════
            //  Layer 4：BoardManager.Update 零盲区终态不变量自检闭环（含 R2/R3/R4 反向僵尸清扫与锁卡预解锁）
            // ════════════════════════════════════════════════════════════════
            var bmUpdate = AccessTools.Method(bmType, "Update", Type.EmptyTypes);
            if (bmUpdate != null)
            {
                patcher.TryPatchMethod(
                    bmUpdate,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaBoardManagerUpdatePostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.Update");
            }

            // R4：BoardManager.OnCardDisposed(List<Card>) 销毁前预解锁被锁定的检视卡，杜绝 2.1x 放大卡焊死左侧
            // （M18b R3 RewardController.OnCardPurchased / Cleanup 陈旧 0 触发清扫钩子已于 Wave173 安全移除，同时减少 RewardController.Cleanup 重复挂点）
            var bmOnCardDisposed = AccessTools.Method(bmType, "OnCardDisposed", new[] { typeof(List<Card>) });
            if (bmOnCardDisposed != null)
            {
                patcher.TryPatchMethod(
                    bmOnCardDisposed,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaBoardOnCardDisposedPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.OnCardDisposed");
            }

            // R5：BoardManager.RemoveExistingCards(List<Card>, bool) 前置驱逐已脱离 Data.Entities 引用或滞留 CardsPendingRemoval 的同 InstanceId 旧控制器，
            // 彻底根治 GameStateSync + TryProcessCardsPendingRemoval 竞态/NRE 时原版按 InstanceId 查重把全部新 EventEncounter/商品卡过滤跳过的「永久空地图」缺陷！
            var bmRemoveExistingCards = AccessTools.Method(bmType, "RemoveExistingCards", new[] { typeof(List<Card>), typeof(bool) });
            if (bmRemoveExistingCards != null)
            {
                patcher.TryPatchMethod(
                    bmRemoveExistingCards,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaBoardRemoveExistingCardsPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.RemoveExistingCards");
            }

            // R9a：为原版缺少 try/finally 的 BoardManager.LoadBoardStatePresentation() 补齐异常/取消复位 IsBoardStatePresentationLoading = false
            var bmLoadBoardPres = AccessTools.Method(bmType, "LoadBoardStatePresentation", Type.EmptyTypes);
            if (bmLoadBoardPres != null)
            {
                patcher.TryPatchMethod(
                    bmLoadBoardPres,
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLoadBoardStatePresentationFinalizer)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.LoadBoardStatePresentation");
            }

            // R9b + B145：为原版 BoardManager.RevealCarpet(CarpetController) 补齐异常/取消复位 _isUnrolling = false，
            // 并检测 PVE/商店已将 TargetState_L/R 置为目标同态（如 5/5）导致 PVP RevealCarpet 永不触发 CarpetUnrolledAnimEvent 的 10s 超时死等
            var bmRevealCarpet = AccessTools.Method(bmType, "RevealCarpet", new[] { typeof(CarpetController) });
            if (bmRevealCarpet != null)
            {
                patcher.TryPatchMethod(
                    bmRevealCarpet,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaRevealCarpetPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaRevealCarpetFinalizer)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.RevealCarpet");
            }

            // R10a（B022）：修复原版 TransitionInComponent.ProcessEncounterState 与 TransitionOutComponent.HandleOnStateChanged 的组合盲区：
            // 从 LevelUpState / LootState / CombatState（EncounterPicker 早已关闭且 IsEncounterToEncounterTransition()==false）切入无自定义 BoardStatePresentation 的普通遭遇（如 Argenta/Pip/Bjorn 等 13+ 升级技能商）时，
            // 原版两条路径都跳过 ShowBoardState()，导致 defaultMerchantBoardButtons（左刷新+右退出/继续按钮）永久隐藏！
            var tiProcessEncounter = AccessTools.Method(tiType, "ProcessEncounterState", Type.EmptyTypes);
            if (tiProcessEncounter != null)
            {
                patcher.TryPatchMethod(
                    tiProcessEncounter,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaProcessEncounterStatePostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.TransitionInComponent.ProcessEncounterState");
            }

            // 升级/三选一候选卡防锁死（根治 PedestalState.cs:64-66 先 Handle 再清 CurrentEncounterId 致同模板卡如 B1&B2 被误置 IsLockedToSocket=true 点不动）
            var ecProceedClick = AccessTools.Method(ecType, "ProceedClick", new[] { typeof(PointerEventData) });
            if (ecProceedClick != null)
            {
                patcher.TryPatchMethod(
                    ecProceedClick,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterProceedClickPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.EncounterController.ProceedClick");
            }

            // ════════════════════════════════════════════════════════════════
            //  R11（#520/#528 缩放悬浮卡死 + #532–#538 触发上下跳永久错位）源头根治
            // ════════════════════════════════════════════════════════════════
            var tweenAvfxApply = AccessTools.Method(typeof(TweenAVFXMod), nameof(TweenAVFXMod.ApplyModifier), new[] { typeof(AbilityVFX), typeof(ModEntry) });
            if (tweenAvfxApply != null)
            {
                patcher.TryPatchMethod(
                    tweenAvfxApply,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaTweenAvfxApplyModifierPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R11.TweenAVFXMod.ApplyModifier");
            }

            var ccHoverMove = AccessTools.Method(typeof(CardController), nameof(CardController.HoverMove), Type.EmptyTypes);
            if (ccHoverMove != null)
            {
                patcher.TryPatchMethod(
                    ccHoverMove,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaCardHoverMovePrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R11.CardController.HoverMove");
            }

            var ccResetPos = AccessTools.Method(typeof(CardController), nameof(CardController.ResetPosition), new[] { typeof(bool) });
            if (ccResetPos != null)
            {
                patcher.TryPatchMethod(
                    ccResetPos,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaCardResetPositionPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R11.CardController.ResetPosition");
            }

            var icOnDisable = AccessTools.Method(typeof(ItemController), "OnDisable", Type.EmptyTypes);
            if (icOnDisable != null)
            {
                patcher.TryPatchMethod(
                    icOnDisable,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaItemOnDisablePrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R11.ItemController.OnDisable");
            }

            foreach (string lockCtrlName in new[] { "TheBazaar.UI.Tooltips.DesktopLockModeController", "TheBazaar.UI.Tooltips.MobileLockModeController" })
            {
                var lockCtrlType = GameInspector.FindTypeSafe(lockCtrlName);
                if (lockCtrlType == null) continue;
                var lockMi = AccessTools.Method(lockCtrlType, "Lock", new[] { typeof(CardTooltipController) });
                if (lockMi != null)
                {
                    patcher.TryPatchMethod(
                        lockMi,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLockModeLockPrefix)),
                        optional: true,
                        label: $"Compat.UpperAreaRootFix.R11.{lockCtrlType.Name}.Lock");
                }
                var unlockMi = AccessTools.Method(lockCtrlType, "Unlock", new[] { typeof(CardTooltipController) });
                if (unlockMi != null)
                {
                    patcher.TryPatchMethod(
                        unlockMi,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLockModeUnlockPostfix)),
                        optional: true,
                        label: $"Compat.UpperAreaRootFix.R11.{lockCtrlType.Name}.Unlock");
                }
            }

            // ════════════════════════════════════════════════════════════════
            //  R12（实机三槽叠图 / 铜银框错叠 / 立绘与黄皇冠残留）全链路根治
            // ════════════════════════════════════════════════════════════════
            _uafLookupDictField = typeof(TheBazaar.Tooltips.CardAndSkillLookup).GetField("_cardControllerDictionary", anyInst);
            _uafBmProcessingSizeChangeField = bmType.GetField("_isProcessingCardSizePresentationChanges", anyInst);
            _uafEcPortraitField = ecType.GetField("portrait", anyInst);
            _uafEcAnimatedPortraitField = ecType.GetField("_currentAnimatedPortraitInstance", anyInst);
            _uafEcBannerField = ecType.GetField("encounterBanner", anyInst);
            _uafEcBannerProbeField = ecType.GetField("_inspectionBoundsBannerProbe", anyInst);
            _uafEcCardVisualsField = ecType.GetField("cardVisuals", anyInst);
            _uafEcBackgroundRendererField = ecType.GetField("backgroundRenderer", anyInst);
            _uafEcMyAnimatorField = ecType.GetField("myAnimator", anyInst);
            var ivcType = typeof(TheBazaar.Game.CardFrames.ItemVisualsController);
            _uafIvcFrameAnchorField = ivcType.GetField("cardFrameAnchor", anyInst);
            _uafIvcCurrentFrameField = ivcType.GetField("currentFrame", anyInst);
            _uafIvcCurrentBackField = ivcType.GetField("currentBack", anyInst);
            _uafSkillCurrentFrameField = typeof(SkillController).GetField("_currentFrame", anyInst);
            _uafSpineSkeletonAnimType = GameInspector.FindTypeSafe("Spine.Unity.SkeletonAnimation");
            _uafSpineSkeletonPartsType = GameInspector.FindTypeSafe("Spine.Unity.SkeletonPartsRenderer");

            // R12a：CardAndSkillLookup.AddCardController 覆写同卡/同 InstanceId 旧控制器前，同步清理驱逐被挤出的旧控制器，杜绝并发双生叠罗汉
            var addCardCtrlMi = AccessTools.Method(
                typeof(TheBazaar.Tooltips.CardAndSkillLookup),
                nameof(TheBazaar.Tooltips.CardAndSkillLookup.AddCardController),
                new[] { typeof(Card), typeof(CardController) });
            if (addCardCtrlMi != null)
            {
                patcher.TryPatchMethod(
                    addCardCtrlMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLookupAddCardControllerPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12a.CardAndSkillLookup.AddCardController");
            }

            // R12c：EncounterController 对象池彻底净化 + HideBanner 先脱离父节点 + Setup/SetupEncounterController 异步防串台
            var ecHideBannerMi = AccessTools.Method(ecType, "HideBanner", Type.EmptyTypes);
            if (ecHideBannerMi != null)
            {
                patcher.TryPatchMethod(
                    ecHideBannerMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterHideBannerPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12c.EncounterController.HideBanner");
            }

            var ecCleanupMi = AccessTools.Method(ecType, nameof(EncounterController.Cleanup), Type.EmptyTypes);
            if (ecCleanupMi != null)
            {
                patcher.TryPatchMethod(
                    ecCleanupMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterCleanupPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12c.EncounterController.Cleanup");
            }

            var ecSetupMi = AccessTools.Method(ecType, nameof(EncounterController.Setup), new[] { typeof(Card) });
            if (ecSetupMi != null)
            {
                patcher.TryPatchMethod(
                    ecSetupMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterSetupSanitizePrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12c.EncounterController.Setup");
            }

            var ecLoadEncDataMi = AccessTools.Method(
                ecType,
                "LoadEncounterData",
                new[] { typeof(Card), typeof(BazaarGameShared.Domain.Cards.ITCard) });
            if (ecLoadEncDataMi != null)
            {
                patcher.TryPatchMethod(
                    ecLoadEncDataMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterLoadDataStaleGuardPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12c.EncounterController.LoadEncounterData");
            }

            var ecCreatePvpSkinMi = AccessTools.Method(ecType, "CreateOpponentSkinData", Type.EmptyTypes);
            if (ecCreatePvpSkinMi != null)
            {
                patcher.TryPatchMethod(
                    ecCreatePvpSkinMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterCreatePvpSkinPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterCreatePvpSkinPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12c.EncounterController.CreateOpponentSkinData");
            }

            var ecSetupCtrlMi = AccessTools.Method(
                ecType,
                nameof(EncounterController.SetupEncounterController),
                new[] { typeof(TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO) });
            if (ecSetupCtrlMi != null)
            {
                patcher.TryPatchMethod(
                    ecSetupCtrlMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaEncounterSetupControllerSanitizePrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12c.EncounterController.SetupEncounterController");
            }

            // R12d：横向触类旁通 —— ItemVisualsController / SkillController 框体池化复用与异步叠框防线
            var ivcSetTierMi = AccessTools.Method(ivcType, "SetCardTierAsset", new[] { typeof(ETier), typeof(bool) });
            if (ivcSetTierMi != null)
            {
                patcher.TryPatchMethod(
                    ivcSetTierMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaItemVisualsSetTierPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaItemVisualsSetTierPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12d.ItemVisualsController.SetCardTierAsset");
            }

            var ivcCleanupMi = AccessTools.Method(ivcType, "Cleanup", Type.EmptyTypes);
            if (ivcCleanupMi != null)
            {
                patcher.TryPatchMethod(
                    ivcCleanupMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaItemVisualsCleanupPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12d.ItemVisualsController.Cleanup");
            }

            var skillSetupMi = AccessTools.Method(typeof(SkillController), nameof(SkillController.Setup), new[] { typeof(string), typeof(Card), typeof(bool) });
            if (skillSetupMi != null)
            {
                patcher.TryPatchMethod(
                    skillSetupMi,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaSkillSetupSanitizePrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaSkillSetupSanitizePostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12d.SkillController.Setup");
            }

            var skillUpdateMi = AccessTools.Method(typeof(SkillController), nameof(SkillController.UpdateCard), new[] { typeof(Card), typeof(bool) });
            if (skillUpdateMi != null)
            {
                patcher.TryPatchMethod(
                    skillUpdateMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaSkillUpdateCardSanitizePostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.R12d.SkillController.UpdateCard");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix] PatchUpperAreaRootFix 异常: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Layer 1 实现：FIFO 异步串行管线（防拆包多 GameSim 与尾部 StateSync 并发互踩）
    // ════════════════════════════════════════════════════════════════════════

    private static void UpperAreaNetProcReceivePrefix(INetMessage message, out int __state)
    {
        __state = 0;
        try
        {
            if (message is not NetMessageAggregate agg || agg.Messages == null) return;
            _uafAggregateDepth++;
            __state = 1;
            for (int i = 0; i < agg.Messages.Count; i++)
            {
                if (agg.Messages[i] is NetMessageCombatSim)
                {
                    _uafCombatAggregateDepth++;
                    __state = 2;
                    break;
                }
            }
        }
        catch { }
    }

    private static Exception UpperAreaNetProcReceiveFinalizer(int __state, Exception __exception)
    {
        if (__state >= 2 && _uafCombatAggregateDepth > 0)
            _uafCombatAggregateDepth--;
        if (__state >= 1 && _uafAggregateDepth > 0)
            _uafAggregateDepth--;
        return __exception;
    }

    private static bool IsStartupAppState(AppState state)
    {
        if (state == null) return false;
        string name = state.GetType().Name;
        return string.Equals(name, "StartRunAppState", StringComparison.Ordinal)
            || string.Equals(name, "StartTournamentSpectateAppState", StringComparison.Ordinal);
    }

    private static bool ShouldBypassSerializedNetQueue()
    {
        if (_uafCombatAggregateDepth > 0) return true;
        if (_uafAppStateCachedCombatSimField?.GetValue(null) != null) return true;
        var cur = AppState.CurrentState;
        if (cur == null) return true;
        if (IsStartupAppState(cur)
            || cur is CombatState
            || cur is PVPCombatState
            || cur is ReplayState)
        {
            return true;
        }
        return cur is not RunAppState;
    }

    private static bool IsCmdProcessingSafe()
    {
        try
        {
            Cmd cmd = null;
            if (_uafCachedCmdRef != null && _uafCachedCmdRef.TryGetTarget(out var cached) && IsUnityObjectAlive(cached))
            {
                cmd = cached;
            }
            else
            {
                cmd = Cmd.GetInstance();
                if (IsUnityObjectAlive(cmd))
                {
                    _uafCachedCmdRef = new WeakReference<Cmd>(cmd);
                }
            }
            return IsUnityObjectAlive(cmd) && cmd.IsProcessing;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPedestalAwaitingUpgradeAnimSafe()
    {
        try
        {
            if (AppState.CurrentState is PedestalState ps && _uafPedestalCanHandleUpgradeProp != null)
            {
                return _uafPedestalCanHandleUpgradeProp.GetValue(ps) is bool waiting && waiting;
            }
        }
        catch { }
        return false;
    }

    private static bool UpperAreaOnGameSimReceivedPrefix(NetMessageGameSim obj)
    {
        if (_uafDispatchingFromQueue || obj == null || ShouldBypassSerializedNetQueue())
            return true;

        try
        {
            int runGen = Volatile.Read(ref _uafQueueRunGen);
            _uafMsgQueue.Enqueue(new SerializedNetEnvelope(obj, null, runGen));
            if (!_uafPumpActive)
            {
                _ = PumpSerializedNetMessagesAsync(runGen);
            }
            else
            {
                int cnt = Interlocked.Increment(ref _uafSerializedQueuedCount);
                if (!AppState.IsWaitingForServerResponse)
                {
                    AppState.IsWaitingForServerResponse = true;
                    _uafRaisedWaitingForServer = true;
                }
                if (cnt == 1 || cnt == 5 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[UpperAreaRootFix][Layer1] 串行化入队并发 NetMessageGameSim (id={obj.MessageId}, queueLen={_uafMsgQueue.Count}, totalQueued={cnt})");
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer1] OnGameSimReceivedPrefix 异常，回退直放: " + ex.Message);
            return true;
        }
    }

    private static bool UpperAreaOnGameStateSyncReceivedPrefix(NetMessageGameStateSync obj)
    {
        if (_uafDispatchingFromQueue || obj == null || ShouldBypassSerializedNetQueue())
            return true;

        try
        {
            int runGen = Volatile.Read(ref _uafQueueRunGen);
            _uafMsgQueue.Enqueue(new SerializedNetEnvelope(null, obj, runGen));
            if (!_uafPumpActive)
            {
                _ = PumpSerializedNetMessagesAsync(runGen);
            }
            else
            {
                int cnt = Interlocked.Increment(ref _uafSerializedQueuedCount);
                if (!AppState.IsWaitingForServerResponse)
                {
                    AppState.IsWaitingForServerResponse = true;
                    _uafRaisedWaitingForServer = true;
                }
                if (cnt == 1 || cnt == 5 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[UpperAreaRootFix][Layer1] 串行化入队尾部 NetMessageGameStateSync (id={obj.MessageId}, queueLen={_uafMsgQueue.Count}, totalQueued={cnt})");
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer1] OnGameStateSyncReceivedPrefix 异常，回退直放: " + ex.Message);
            return true;
        }
    }

    private static void UpperAreaGameSimHandleMessagePostfix(Task __result)
    {
        if (_uafDispatchingFromQueue || (_uafPumpActive && (_uafActiveSimTask == null || _uafActiveSimTask.IsCompleted)))
        {
            _uafActiveSimTask = __result;
        }
    }

    private static void UpperAreaGameStateHandleMessagePrefix()
    {
        // R4：进入权威 GameStateSync 重建全部 Card 实例前，先安全解锁已锁定的检视卡并复位图层，
        // 避免 UpdateFromStateSync 清空 Entities 引用后 Unlock() 查不到旧控制器而把放大卡焊死在左侧。
        UnlockAllLockedTooltipsSafe("GameStateHandler.HandleMessage");
        // BUG-N04：进入全量 GameStateSync 前安全终止任何在途 TinyTransition，防止 UpdateFromStateSync 与禁碰撞/缩格动画撞车卡单格
        ResetInFlightTinyTransitionsBeforeStateSync("GameStateHandler.HandleMessage");
    }

    private static FieldInfo _uafItemCtrlIsHandlingSizeChangeField;
    private static FieldInfo _uafItemCtrlTinyTransitionCardField;
    private static MethodInfo _uafItemCtrlEndTinyTransitionMethod;
    private static MethodInfo _uafItemCtrlBlockVisualUpdatesMethod;
    private static MethodInfo _uafCardCtrlEnableColliderMethod;
    private static MethodInfo _uafBmCompleteTinyTransitionMethod;

    private static void ResetInFlightTinyTransitionsBeforeStateSync(string source)
    {
        try
        {
            var lookup = GameInspector.GetDataLookup();
            if (lookup == null) return;
            var ctrls = GameInspector.GetMember(lookup, "CardControllers") as IEnumerable;
            if (ctrls == null) return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var itemType = GameInspector.FindTypeSafe("ItemController");
            if (itemType == null) return;
            _uafItemCtrlIsHandlingSizeChangeField ??= itemType.GetField("_isHandlingSizeChange", anyInst);
            _uafItemCtrlTinyTransitionCardField ??= itemType.GetField("_tinyTransitionCard", anyInst);
            _uafItemCtrlEndTinyTransitionMethod ??= itemType.GetMethod("EndTinyTransition", anyInst, null, Type.EmptyTypes, null);
            _uafItemCtrlBlockVisualUpdatesMethod ??= itemType.GetMethod("BlockVisualUpdates", anyInst, null, new[] { typeof(bool) }, null);
            _uafCardCtrlEnableColliderMethod ??= typeof(CardController).GetMethod("EnableCollider", anyInst, null, new[] { typeof(bool) }, null);
            _uafBmCompleteTinyTransitionMethod ??= typeof(BoardManager).GetMethod("CompleteTinyCardTransition", anyInst);

            var bm = Singleton<BoardManager>.Instance;
            int resetCount = 0;
            foreach (object obj in ctrls)
            {
                if (obj == null || !itemType.IsInstanceOfType(obj) || !IsUnityObjectAlive(obj)) continue;
                bool handlingSize = _uafItemCtrlIsHandlingSizeChangeField?.GetValue(obj) is bool hs && hs;
                object tinyCard = _uafItemCtrlTinyTransitionCardField?.GetValue(obj);
                if (!handlingSize && !IsUnityObjectAlive(tinyCard)) continue;

                if (handlingSize && IsUnityObjectAlive(tinyCard) && IsUnityObjectAlive(bm) && _uafBmCompleteTinyTransitionMethod != null)
                {
                    var cardData = (obj as CardController)?.CardData;
                    if (cardData != null)
                    {
                        try { _uafBmCompleteTinyTransitionMethod.Invoke(bm, new object[] { cardData, obj, tinyCard }); } catch { }
                    }
                }
                try { _uafItemCtrlEndTinyTransitionMethod?.Invoke(obj, null); } catch { }
                try { _uafItemCtrlBlockVisualUpdatesMethod?.Invoke(obj, new object[] { false }); } catch { }
                try { _uafCardCtrlEnableColliderMethod?.Invoke(obj, new object[] { true }); } catch { }
                if (obj is CardController cc)
                {
                    try { cc.SetCardAction(CardController.CardActions.Idle); } catch { }
                }
                resetCount++;
            }
            if (resetCount > 0)
            {
                BazaarLauncherPlugin.Log?.LogInfo($"[BUG-N04][TinyTransitionReset] GameStateSync 前已安全复位 {resetCount} 个在途缩格过渡 ({source})");
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("CompatAuditPatch:ResetInFlightTinyTransitions", diagEx); }
    }

    private static bool IsBoardSpawnOrPendingRemovalBusyForLayer1Safe()
    {
        try
        {
            var bm = Singleton<BoardManager>.Instance;
            if (IsUnityObjectAlive(bm))
            {
                if (_bmIsUpdatingBoardProp?.GetValue(bm) is bool upd && upd) return true;
                if (_bmCardsBeingSpawnedField?.GetValue(bm) is bool sp && sp) return true;
                if (_bmCardsBeingDealtField?.GetValue(bm) is bool dl && dl) return true;
            }
            var cardRemoval = GameInspector.GetDataCardRemoval();
            if (cardRemoval != null)
            {
                _cardRemovalHasPendingMethod ??= cardRemoval.GetType().GetMethod(
                    "HasCardsPendingRemoval", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_cardRemovalHasPendingMethod?.Invoke(cardRemoval, null) is bool hasRem && hasRem)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static void UpperAreaGameStateHandleMessagePostfix(Task __result)
    {
        if (_uafDispatchingFromQueue || (_uafPumpActive && (_uafActiveStateTask == null || _uafActiveStateTask.IsCompleted)))
        {
            _uafActiveStateTask = __result;
        }
    }

    private static async Task PumpSerializedNetMessagesAsync(int startedRunGen)
    {
        if (_uafPumpActive) return;
        _uafPumpActive = true;
        _uafPumpLastProgressUnscaled = Time.unscaledTime;
        try
        {
            while (_uafMsgQueue.Count > 0)
            {
                _uafPumpLastProgressUnscaled = Time.unscaledTime;
                if (startedRunGen != Volatile.Read(ref _uafQueueRunGen))
                {
                    _uafMsgQueue.Clear();
                    break;
                }

                var env = _uafMsgQueue.Dequeue();
                if (env.RunGen != Volatile.Read(ref _uafQueueRunGen) || Data.Run == null)
                {
                    continue;
                }

                // 若当前已切入战斗态/收到 CombatSim，立即直放残余包不阻塞战斗
                if (ShouldBypassSerializedNetQueue())
                {
                    DispatchSerializedEnvelopeDirect(env);
                    continue;
                }

                // 排空第 2..N 帧期间维持等待锁，防止玩家在拆包帧间抢点或开包
                if (_uafMsgQueue.Count > 0 && !AppState.IsWaitingForServerResponse)
                {
                    AppState.IsWaitingForServerResponse = true;
                    _uafRaisedWaitingForServer = true;
                }

                _uafActiveSimTask = null;
                _uafActiveStateTask = null;

                DispatchSerializedEnvelopeDirect(env);

                // 等待当前帧真正执行完毕（含 GameSimHandler.CleanupVisibleCardsMissingFromEntities 与 finally 释放 IsProcessing）
                bool hasInFlightWork = (_uafActiveSimTask != null && !_uafActiveSimTask.IsCompleted)
                    || (_uafActiveStateTask != null && !_uafActiveStateTask.IsCompleted)
                    || AppState.SimHandlersProcessing
                    || IsPedestalAwaitingUpgradeAnimSafe()
                    || IsBoardSpawnOrPendingRemovalBusyForLayer1Safe();

                // 若正处于多包 NetMessageAggregate 展开期，哪怕首帧暂未挂起也至少让出一帧，确保同包后续帧走队列严密衔接
                if (hasInFlightWork || _uafAggregateDepth > 0)
                {
                    float startRealtime = Time.realtimeSinceStartup;
                    if (_uafAggregateDepth > 0)
                    {
                        await Task.Yield();
                    }

                    while (startedRunGen == Volatile.Read(ref _uafQueueRunGen))
                    {
                        if (_uafMsgQueue.Count > 0 && !AppState.IsWaitingForServerResponse && !ShouldBypassSerializedNetQueue())
                        {
                            AppState.IsWaitingForServerResponse = true;
                            _uafRaisedWaitingForServer = true;
                        }

                        bool simPending = _uafActiveSimTask != null && !_uafActiveSimTask.IsCompleted;
                        bool statePending = _uafActiveStateTask != null && !_uafActiveStateTask.IsCompleted;
                        bool handlerBusy = AppState.SimHandlersProcessing;
                        bool pedestalWaiting = IsPedestalAwaitingUpgradeAnimSafe();
                        bool boardSpawnBusy = IsBoardSpawnOrPendingRemovalBusyForLayer1Safe();

                        if (!simPending && !statePending && !handlerBusy && !pedestalWaiting && !boardSpawnBusy)
                            break;

                        if (Time.realtimeSinceStartup - startRealtime >= UafSingleMessageTimeoutSec)
                        {
                            BazaarLauncherPlugin.Log?.LogWarning(
                                $"[UpperAreaRootFix][Layer1] 单帧消息串行等待超时 ({UafSingleMessageTimeoutSec:0.0}s)，强制放行下一帧 " +
                                $"(simPending={simPending}, statePending={statePending}, handlerBusy={handlerBusy}, pedestal={pedestalWaiting}, boardSpawnBusy={boardSpawnBusy}, remaining={_uafMsgQueue.Count})");
                            break;
                        }

                        await Task.Yield();
                    }

                    // 仍有后续排队帧时额外让出一帧，让前帧 GameMessageHandler.Handle finally 与 StateChanged 监听器完整落地
                    if (_uafMsgQueue.Count > 0 && startedRunGen == Volatile.Read(ref _uafQueueRunGen))
                    {
                        await Task.Yield();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer1] PumpSerializedNetMessagesAsync 异常: " + ex.Message);
        }
        finally
        {
            _uafActiveSimTask = null;
            _uafActiveStateTask = null;
            _uafPumpActive = false;
            _uafPumpLastProgressUnscaled = -1f;

            if (_uafRaisedWaitingForServer)
            {
                _uafRaisedWaitingForServer = false;
                try
                {
                    if (!IsCmdProcessingSafe())
                    {
                        AppState.IsWaitingForServerResponse = false;
                    }
                }
                catch { }
            }

            // 兜底：若在 finally 瞬间又有新包进入队列，立刻补启泵
            if (_uafMsgQueue.Count > 0 && startedRunGen == Volatile.Read(ref _uafQueueRunGen) && Data.Run != null)
            {
                _ = PumpSerializedNetMessagesAsync(startedRunGen);
            }
        }
    }

    private static void DispatchSerializedEnvelopeDirect(SerializedNetEnvelope env)
    {
        _uafDispatchingFromQueue = true;
        try
        {
            if (env.GameSim != null && _uafAppStateOnGameSimReceivedMethod != null)
            {
                _uafAppStateOnGameSimReceivedMethod.Invoke(null, new object[] { env.GameSim });
            }
            else if (env.StateSync != null && _uafAppStateOnGameStateSyncReceivedMethod != null)
            {
                _uafAppStateOnGameStateSyncReceivedMethod.Invoke(null, new object[] { env.StateSync });
            }
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer1] DispatchSerializedEnvelopeDirect 目标异常: " + tie.InnerException.Message);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer1] DispatchSerializedEnvelopeDirect 异常: " + ex.Message);
        }
        finally
        {
            _uafDispatchingFromQueue = false;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Layer 2 实现：双 SetState 去重 & EncounterPicker 无限死锁破除
    // ════════════════════════════════════════════════════════════════════════

    private static bool UpperAreaLevelUpStateOnGameSimPrefix(LevelUpState __instance, NetMessageGameSim message)
    {
        try
        {
            var data = message?.Data;
            var curState = data?.CurrentState;
            if (curState == null || curState.StateName == ERunState.LevelUp || curState.StateName == ERunState.EndRunDefeat)
                return true;

            var events = data.Events;
            if (events == null || events.Count == 0)
                return true;

            bool hasMatchingTransitionEvent = false;
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i] is GameSimEventStateTransitioned st && st.ToState == curState.StateName)
                {
                    hasMatchingTransitionEvent = true;
                    break;
                }
            }

            if (!hasMatchingTransitionEvent)
                return true;

            // 事件流已包含目标状态迁移：仅执行基类 RunAppState.OnGameSimMessage，跳过 LevelUpState.cs:17 冗余同步二次 SetState
            object handler = _uafAppStateGameSimHandlerField?.GetValue(null);
            if (handler == null || _uafGameSimHandlerHandleMethod == null)
                return true;

            _uafAppStateCachedGameSimField?.SetValue(null, message);
            if (_uafAppStateCachedCombatSimField?.GetValue(null) == null)
            {
                _ = _uafGameSimHandlerHandleMethod.Invoke(handler, new object[] { message });
            }

            int cnt = Interlocked.Increment(ref _uafDedupedSetStateCount);
            if (cnt == 1 || cnt == 5 || cnt % 25 == 0)
            {
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[UpperAreaRootFix][Layer2] 已拦截 LevelUpState 冗余二次 AppState.SetState({curState.StateName}) (count={cnt})");
            }
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer2] LevelUpStateOnGameSimPrefix 异常: " + ex.Message);
            return true;
        }
    }

    private static bool UpperAreaAppStateSetStateTypePrefix(Type stateType, bool clearStack, ref Task __result)
    {
        try
        {
            if (stateType == null) return true;

            var cur = AppState.CurrentState;
            string curMsgId = (_uafAppStateCachedGameSimField?.GetValue(null) as NetMessageGameSim)?.MessageId ?? string.Empty;
            float now = Time.unscaledTime;

            // 同消息流短窗内对完全相同的目标状态去重（含首趟仍在 await OnExit 期间的并发二次 SetState），
            // 彻底杜绝 TransitionOutComponent 并发重入洗掉新卡；
            // 合法连续 Encounter->Encounter / Choice->Choice / LevelUp->LevelUp 均来自不同 MessageId，100% 放行！
            if (_uafLastSetStateType == stateType
                && !string.IsNullOrEmpty(curMsgId)
                && string.Equals(curMsgId, _uafLastSetStateSimMsgId, StringComparison.Ordinal)
                && (now - _uafLastSetStateUnscaledTime) >= 0f
                && (now - _uafLastSetStateUnscaledTime) < UafSameMsgSetStateWindowSec)
            {
                int cnt = Interlocked.Increment(ref _uafDedupedSetStateCount);
                if (cnt == 1 || cnt == 5 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[UpperAreaRootFix][Layer2] 去重同消息重复 AppState.SetState({stateType.Name}) (msgId={curMsgId}, count={cnt})");
                }
                __result = Task.CompletedTask;
                return false;
            }

            _uafLastSetStateType = stateType;
            _uafLastSetStateSimMsgId = curMsgId;
            _uafLastSetStateUnscaledTime = now;
        }
        catch { }
        return true;
    }

    private static bool UpperAreaLevelUpVisualOnStateChangedPrefix(LevelUpVisualController __instance, StateChangedEvent data)
    {
        try
        {
            if (IsUnityObjectAlive(__instance))
            {
                _uafLevelUpVisualHookInstalled = true;
                lock (_upperAreaTrackLock)
                {
                    _cachedLevelUpVisualCtrlRef = new WeakReference<object>(__instance);
                }
            }
            // 连续多级升级（LevelUpState -> LevelUpState）时，禁止原版 L123 按 PreviousState==LevelUpState 误关新升级横幅
            if (data != null && data.PreviousState?.GetType() == typeof(LevelUpState))
            {
                if (data.CurrentState?.GetType() == typeof(LevelUpState))
                {
                    return false;
                }
                _levelUpExitGraceUntilUnscaled = Time.unscaledTime + 2.2f;
            }
        }
        catch { }
        return true;
    }

    internal static bool ShouldResetLevelUpVisualOnStateChanged(
        string prevStateName,
        string curStateName,
        bool isAnyBannerActive,
        bool shouldLoop,
        bool isTimelinePlaying,
        bool isTimelineAtOrPastEnd)
    {
        if (!isAnyBannerActive)
            return false;
        if (string.Equals(curStateName, "LevelUpState", StringComparison.Ordinal))
            return false;

        bool leavingLevelUp = string.Equals(prevStateName, "LevelUpState", StringComparison.Ordinal);
        if (!leavingLevelUp)
        {
            // 已离开 LevelUpState 并切入后续非升级态（如 Choice -> Encounter / Encounter -> Choice / 进战）：
            // 在原版 LevelUpVisualController.OnStateChanged 根入口直接收口，避免退场尾段拖延或卡 Hold 导致跨态残留。
            return true;
        }

        if (curStateName is "CombatState" or "PVPCombatState" or "ReplayState")
            return true;

        return shouldLoop || !isTimelinePlaying || isTimelineAtOrPastEnd;
    }

    private static void UpperAreaLevelUpVisualOnStateChangedPostfix(LevelUpVisualController __instance, StateChangedEvent data)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || data == null) return;
            string prevName = data.PreviousState?.GetType().Name ?? string.Empty;
            string curName = data.CurrentState?.GetType().Name ?? string.Empty;
            if (string.Equals(curName, "LevelUpState", StringComparison.Ordinal))
                return;

            var mainGo = _lvlVisMainObjectField?.GetValue(__instance) as GameObject;
            var hpGo = _lvlVisHealthBarObjectField?.GetValue(__instance) as GameObject;
            bool anyActive = (mainGo != null && mainGo.activeInHierarchy) || (hpGo != null && hpGo.activeInHierarchy);
            if (!anyActive) return;

            bool shouldLoop = _lvlVisShouldLoopField?.GetValue(__instance) is not bool sl || sl;
            var tlObj = _lvlVisTimelineField?.GetValue(__instance);
            bool tlPlaying = IsPlayableDirectorObjectPlayingSafe(tlObj);
            bool tlAtEnd = IsPlayableDirectorAtOrPastEndSafe(tlObj);

            if (ShouldResetLevelUpVisualOnStateChanged(prevName, curName, anyActive, shouldLoop, tlPlaying, tlAtEnd))
            {
                ResetLevelUpVisualControllerClean(__instance);
            }
        }
        catch { }
    }

    private static bool UpperAreaAwaitEncounterPickerExitPrefix(TransitionInComponent __instance, ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                __result = Task.CompletedTask;
                return false;
            }

            object pickerModel = _tiEncounterPickerModelField?.GetValue(__instance);
            if (pickerModel == null || !EncounterPickerMapController.IsExiting)
            {
                __result = Task.CompletedTask;
                return false;
            }

            __result = AwaitEncounterPickerExitBoundedAsync(__instance);
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer2] AwaitEncounterPickerExitPrefix 异常: " + ex.Message);
            return true;
        }
    }

    private static async Task AwaitEncounterPickerExitBoundedAsync(TransitionInComponent ti)
    {
        float unpausedElapsed = 0f;
        float wallStart = Time.realtimeSinceStartup;
        while (EncounterPickerMapController.IsExiting)
        {
            if (!IsUnityObjectAlive(ti) || Data.Run == null)
                break;

            var bm = Singleton<BoardManager>.Instance;
            bool paused = Time.timeScale <= 0.01f || (IsUnityObjectAlive(bm) && bm.DialogOpen) || IsAnyNativePopupOpen();
            if (!paused)
            {
                unpausedElapsed += Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            }

            bool hardTimeout = unpausedElapsed >= UafPickerExitHardTimeoutSec
                || (!paused && (Time.realtimeSinceStartup - wallStart) >= 6.0f);
            if (hardTimeout)
            {
                ForceCompleteAllEncounterPickersOnMain("AwaitEncounterPickerExit:Timeout1.5s", purgeSequenceNodes: true);
                break;
            }

            await Task.Yield();
        }
    }

    private static bool UpperAreaShowAlternateSandPrefix(TransitionInComponent __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;
            if (_tiAltEncounterPickerModelField?.GetValue(__instance) is not NodeSequenceDataModel altModel)
                return true;

            _ = ShowAlternateEncounterPickerSandFixedAsync(__instance, altModel);
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer2] ShowAlternateSandPrefix 异常: " + ex.Message);
            return true;
        }
    }

    private static async Task ShowAlternateEncounterPickerSandFixedAsync(TransitionInComponent ti, NodeSequenceDataModel altModel)
    {
        try
        {
            if (!IsUnityObjectAlive(ti) || altModel == null || Data.SequenceProcessor == null)
                return;

            if (Data.SequenceProcessor.AddNodeSequenceDataModel(altModel))
            {
                altModel.ActivateActivationCondition();
                // 修复原版 TransitionInComponent.cs:183 typo：等待 _alternateEncounterPickerDataModel 而非主 _encounterPickerDataModel
                await altModel.WaitForSpawnedNodeSequenceComponent();
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer2] ShowAlternateEncounterPickerSandFixedAsync 异常: " + ex.Message);
        }
    }

    private static bool TryFastCompleteEncounterPickerEndLoop(EncounterPickerMapController picker, bool jumpToEnd)
    {
        EncounterPickerTrackPostfix(picker);

        object dirObj = _epmcPlayableField?.GetValue(picker);
        bool dirAlive = IsUnityObjectAlive(dirObj);
        if (dirAlive)
        {
            EnsurePlayableDirectorReflectionCached(dirObj.GetType());
        }
        bool dirPlaying = dirAlive && IsPlayableDirectorPlayingSafe(dirObj);
        float endLoopT = (_uafPickerEndLoopTimeField?.GetValue(picker) is float et) ? et : 0f;
        double curTime = dirAlive ? GetPlayableDirectorTimeSafe(dirObj) : 0.0;
        bool removeDealVfx = BazaarLauncherPlugin.SkipBoardRevealEffect?.Value == true;
        int oocSpeed = Math.Max(1, BazaarLauncherPlugin.OutOfCombatSpeedMultiplier?.Value ?? 1);

        // BUG-FH3L + BUG-WFL8：统一走 ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath 真值表，
        // 根治原版早退丢回调与已停播/已隐藏/去发牌特效时的退场卡顿
        var hideDecision = ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath(
            isDirectorAlive: dirAlive,
            isDirectorPlaying: dirPlaying,
            isPickerHidden: picker.IsHidden,
            jumpToEnd: jumpToEnd,
            currentTime: curTime,
            endLoopTime: endLoopT,
            skipBoardRevealEffect: removeDealVfx,
            requestedSpeed: 3.0,
            outOfCombatSpeedMultiplier: oocSpeed,
            minFloorSpeed: 3.0,
            oocScale: 2.0);
        if (!hideDecision.ShouldCompleteImmediately)
        {
            return false;
        }

        ForceCompleteSingleEncounterPicker(picker, "EndLoopImmediate", isProactiveFastExit: true);
        _uafPickerExitingObservedSince = -1f;
        int fastCnt = Interlocked.Increment(ref _uafPickerEndLoopFastCompletedCount);
        if (fastCnt <= 5 || fastCnt % 25 == 0)
        {
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[UpperAreaRootFix][BUG-FH3L] EncounterPicker.EndLoop 零卡顿即时收尾 (cur={curTime:F2}/{endLoopT:F2}, playing={dirPlaying}, hidden={picker.IsHidden}, noDealVfx={removeDealVfx}, count={fastCnt})");
        }
        return true;
    }

    private static void AccelerateEncounterPickerEndLoopTail(EncounterPickerMapController picker)
    {
        try
        {
            int oocSpeed = Math.Max(1, BazaarLauncherPlugin.OutOfCombatSpeedMultiplier?.Value ?? 1);
            var speedDecision = ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath(
                isDirectorAlive: true,
                isDirectorPlaying: true,
                isPickerHidden: false,
                jumpToEnd: false,
                currentTime: 0.0,
                endLoopTime: 0.0,
                skipBoardRevealEffect: false,
                requestedSpeed: 3.0,
                outOfCombatSpeedMultiplier: oocSpeed,
                minFloorSpeed: 3.0,
                oocScale: 2.0);
            _uafPickerUpdateSpeedMethod?.Invoke(picker, new object[] { speedDecision.AcceleratedSpeed });
        }
        catch { }
    }

    private static bool UpperAreaPickerEndLoopPrefix(EncounterPickerMapController __instance, bool jumpToEnd, ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
                __result = Task.CompletedTask;
                return false;
            }
            if (TryFastCompleteEncounterPickerEndLoop(__instance, jumpToEnd))
            {
                __result = Task.CompletedTask;
                return false;
            }
        }
        catch { }
        return true;
    }

    private static void UpperAreaPickerEndLoopPostfix(EncounterPickerMapController __instance, ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            EncounterPickerTrackPostfix(__instance);
            AccelerateEncounterPickerEndLoopTail(__instance);
            __result = EnsurePickerEndLoopCompletesSafeAsync(__instance, __result);
        }
        catch { }
    }

    private static bool UpperAreaPickerEndLoopBoolPrefix(EncounterPickerMapController __instance, bool jumpToEnd, ref Task<bool> __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
                __result = Task.FromResult(true);
                return false;
            }
            if (TryFastCompleteEncounterPickerEndLoop(__instance, jumpToEnd))
            {
                __result = Task.FromResult(true);
                return false;
            }
        }
        catch { }
        return true;
    }

    private static void UpperAreaPickerEndLoopBoolPostfix(EncounterPickerMapController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            EncounterPickerTrackPostfix(__instance);
            // 21.1 原生 EndLoop 已自带 10f 超时、CancellationToken 与 HideAsync CompleteExit() 收口，
            // 此处仅提速尾段动画，不再套 1.5s 强杀包装防假死锁自愈
            AccelerateEncounterPickerEndLoopTail(__instance);
        }
        catch { }
    }

    private static async Task EnsurePickerEndLoopCompletesSafeAsync(EncounterPickerMapController picker, Task inner)
    {
        try
        {
            if (inner != null && !inner.IsCompleted)
            {
                float unpaused = 0f;
                while (!inner.IsCompleted && IsUnityObjectAlive(picker))
                {
                    if (Time.timeScale > 0.01f && !IsAnyNativePopupOpen())
                    {
                        unpaused += Mathf.Min(Time.unscaledDeltaTime, 0.1f);
                    }
                    if (unpaused >= UafPickerExitHardTimeoutSec)
                    {
                        ForceCompleteSingleEncounterPicker(picker, "EndLoopTimeout1.5s");
                        return;
                    }
                    await Task.Yield();
                }
            }

            if (!IsUnityObjectAlive(picker)) return;

            // 修复原版 EndLoop L129：当 playable.time >= endLoopTime 时直接 return，导致 stopped 永不触发、IsExiting/vfxRoot 永久残留
            object dirObj = _epmcPlayableField?.GetValue(picker);
            bool dirPlaying = IsPlayableDirectorPlayingSafe(dirObj);
            if (!dirPlaying && (!picker.IsHidden || EncounterPickerMapController.IsExiting || !EncounterPickerMapController.PickerAnimationComplete))
            {
                ForceCompleteSingleEncounterPicker(picker, "EndLoopEarlyReturnCleanup");
            }
        }
        catch { }
    }

    private static void UpperAreaPickerHidePostfix(EncounterPickerMapController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            EncounterPickerTrackPostfix(__instance);
            if (_uafPickerExitingObservedSince < 0f && EncounterPickerMapController.IsExiting)
            {
                _uafPickerExitingObservedSince = Time.unscaledTime;
            }
        }
        catch { }
    }

    /// <summary>
    /// BUG-PYMS [6b] / BUG-WFL8 对称加固（对应 Android Hook_EncounterPickerMapController_HideVFX）：
    /// 全原版唯一调用点为 EncounterPickerMapController.cs:83 Hide() 的 Data.IsStorageOpen 分支，调用后即结束无后续覆写（满足 L3-5）。
    /// 修复原版漏置 shouldLoop=false（致 TimeMachine 回环）及已停播/已过 endLoopTime 不触发 OnPlayableComplete 导致的黄雾永久锁死。
    /// </summary>
    private static bool UpperAreaPickerHideVfxPrefix(EncounterPickerMapController __instance, ref double newSpeed)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
                return false;
            }
            EncounterPickerTrackPostfix(__instance);
            try { _uafPickerShouldLoopField?.SetValue(__instance, false); } catch { }

            object dirObj = _epmcPlayableField?.GetValue(__instance);
            bool dirAlive = IsUnityObjectAlive(dirObj);
            if (dirAlive)
            {
                EnsurePlayableDirectorReflectionCached(dirObj.GetType());
            }
            bool dirPlaying = dirAlive && IsPlayableDirectorPlayingSafe(dirObj);
            float endLoopT = (_uafPickerEndLoopTimeField?.GetValue(__instance) is float et) ? et : 0f;
            double curTime = dirAlive ? GetPlayableDirectorTimeSafe(dirObj) : 0.0;
            bool removeDealVfx = BazaarLauncherPlugin.SkipBoardRevealEffect?.Value == true;
            int oocSpeed = Math.Max(1, BazaarLauncherPlugin.OutOfCombatSpeedMultiplier?.Value ?? 1);

            var decision = ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath(
                isDirectorAlive: dirAlive,
                isDirectorPlaying: dirPlaying,
                isPickerHidden: __instance.IsHidden,
                jumpToEnd: true,
                currentTime: curTime,
                endLoopTime: endLoopT,
                skipBoardRevealEffect: removeDealVfx,
                requestedSpeed: newSpeed,
                outOfCombatSpeedMultiplier: oocSpeed,
                minFloorSpeed: 4.0,
                oocScale: 2.5);

            if (decision.ShouldCompleteImmediately)
            {
                ForceCompleteSingleEncounterPicker(__instance, "HideVfxImmediate", isProactiveFastExit: true);
                _uafPickerExitingObservedSince = -1f;
                int fastCnt = Interlocked.Increment(ref _uafPickerEndLoopFastCompletedCount);
                if (fastCnt <= 5 || fastCnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[UpperAreaRootFix][BUG-WFL8] EncounterPicker.HideVFX 零卡顿即时收尾 (cur={curTime:F2}/{endLoopT:F2}, playing={dirPlaying}, hidden={__instance.IsHidden}, noDealVfx={removeDealVfx}, count={fastCnt})");
                }
                return false;
            }

            newSpeed = decision.AcceleratedSpeed;
            if (_uafPickerExitingObservedSince < 0f && EncounterPickerMapController.IsExiting)
            {
                _uafPickerExitingObservedSince = Time.unscaledTime;
            }
        }
        catch { }
        return true;
    }

    private static void SetEncounterPickerStaticFlagsSafe(bool animComplete, bool isExiting)
    {
        try
        {
            if (_lsuPickerSetAnimCompleteMethod != null)
                _lsuPickerSetAnimCompleteMethod.Invoke(null, new object[] { animComplete });
            else
                _lsuPickerAnimCompleteField?.SetValue(null, animComplete);

            if (_lsuPickerSetIsExitingMethod != null)
                _lsuPickerSetIsExitingMethod.Invoke(null, new object[] { isExiting });
            else
                _lsuPickerIsExitingField?.SetValue(null, isExiting);
        }
        catch { }
    }

    private static bool ForcePurgeSequenceModelFromProcessor(NodeSequenceDataModel model)
    {
        if (model == null) return false;
        try
        {
            bool inProcessor = false;
            IList nodes = null;
            if (Data.SequenceProcessor is SequenceProcessor sp && _lsuSeqProcNodeModelsField?.GetValue(sp) is IList list)
            {
                nodes = list;
                inProcessor = nodes.Contains(model);
            }
            if (!inProcessor && !model.IsSpawned)
                return false;

            // 严格顺序：先对存活/已生成组件 ReturnToPool + ResetSpawnState + DisableBehaviours，再从 _nodeSequenceDataModels 出队
            ResetNodeSequenceModelSafe(model);
            if (nodes != null)
            {
                try { nodes.Remove(model); } catch { }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ForceCompleteSingleEncounterPicker(
        Component pickerComp,
        string reason,
        bool resetStaticFlags = true,
        bool isProactiveFastExit = false)
    {
        if (!IsUnityObjectAlive(pickerComp)) return false;
        bool didWork = false;
        try
        {
            try { _uafPickerShouldLoopField?.SetValue(pickerComp, false); } catch { }
            if (_uafPickerCancelHideTokenMethod != null)
            {
                try { _uafPickerCancelHideTokenMethod.Invoke(pickerComp, null); } catch { }
            }

            object dirObj = _epmcPlayableField?.GetValue(pickerComp);
            if (IsUnityObjectAlive(dirObj))
            {
                EnsurePlayableDirectorReflectionCached(dirObj.GetType());
                // BUG-FH3L：改用 Layer 3 统一外部轨道清理中枢（time=0 -> Evaluate -> Stop + outputs/GetGenericBinding 粒子隐藏）
                ClientVfxAudioHygiene.SanitizePlayableDirectorExternal(dirObj, disableLineRenderers: true, deactivateBoundVfx: true);
                if (resetStaticFlags && _uafPickerCompleteExitMethod == null && _uafPickerOnPlayableCompleteMethod != null)
                {
                    try { _uafPickerOnPlayableCompleteMethod.Invoke(pickerComp, new[] { dirObj }); didWork = true; } catch { }
                }
            }

            var vfxRoot = _epmcVfxRootField?.GetValue(pickerComp) as GameObject;
            if (vfxRoot != null)
            {
                ClientVfxAudioHygiene.StopAndClearVisualsUnderExternal(vfxRoot, disableLineRenderers: true);
                if (vfxRoot.activeSelf)
                {
                    vfxRoot.SetActive(false);
                    didWork = true;
                }
            }

            // 21.1 优先调用原生 CompleteExit()（同步重置 _isExitingInstance、vfxRoot、EndLoopAwait 与静态标志）
            if (resetStaticFlags && _uafPickerCompleteExitMethod != null)
            {
                try { _uafPickerCompleteExitMethod.Invoke(pickerComp, null); didWork = true; } catch { }
            }
            else
            {
                try { _uafPickerEndLoopAwaitMethod?.Invoke(pickerComp, null); } catch { }
            }
        }
        catch { }

        if (resetStaticFlags && (EncounterPickerMapController.IsExiting || !EncounterPickerMapController.PickerAnimationComplete))
        {
            SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
            didWork = true;
        }

        if (didWork)
        {
            if (isProactiveFastExit)
            {
                ClientLifecycleTruth.RecordFlightEvent("L1_PICKER_FAST_EXIT", $"reason={reason}");
            }
            else
            {
                int cnt = Interlocked.Increment(ref _uafPickerDeadlockBrokenCount);
                ClientLifecycleTruth.RecordFlightEvent("PICKER_DEADLOCK_BROKEN", $"reason={reason} count={cnt}");
                if (cnt == 1 || cnt == 5 || cnt % 20 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[UpperAreaRootFix][Layer2] 强行收尾卡滞 EncounterPickerMapController ({reason}, count={cnt})");
                }
            }
        }
        return didWork;
    }

    /// <summary>
    /// BUG-WFL8 Layer 3 L1 无感刷新专用 EncounterPicker 精准清理中枢：
    /// 1) 非 ChoiceState：彻底停播全部残留黄雾并从 SequenceProcessor 归池出队；
    /// 2) ChoiceState：严格保留当前 TransitionIn._encounterPickerDataModel / _alternateEncounterPickerDataModel
    ///    所绑定的唯一合法活体实例（绝不强拆活态序列节点导致重生成叠层），仅将脱离序列模型的多余孤儿/重复黄雾停播隐藏并销毁。
    /// </summary>
    internal static int SanitizeEncounterPickersForL1Reset(string reason)
    {
        int cleaned = 0;
        try
        {
            ERunState? stateName = Data.CurrentState?.StateName;
            bool isChoiceState = stateName == ERunState.Choice || stateName == ERunState.TournamentPvpChoice;

            if (!isChoiceState)
            {
                if (ForceCompleteAllEncounterPickersOnMain(reason, purgeSequenceNodes: true))
                {
                    cleaned++;
                }
                return cleaned;
            }

            // ChoiceState：收集当前 TransitionIn 合法绑定的活体 EncounterPicker 实例，仅清理多余孤儿副本
            var boundPickers = new HashSet<Component>();
            if (Data.TransitionIn is TransitionInComponent tiComp)
            {
                var models = new[]
                {
                    _tiEncounterPickerModelField?.GetValue(tiComp) as NodeSequenceDataModel,
                    _tiAltEncounterPickerModelField?.GetValue(tiComp) as NodeSequenceDataModel,
                };
                for (int i = 0; i < models.Length; i++)
                {
                    var spawned = models[i]?.SpawnedNodeSequenceComponent;
                    if (!IsUnityObjectAlive(spawned)) continue;
                    var comp = spawned.GetComponent<EncounterPickerMapController>()
                        ?? spawned.GetComponentInChildren<EncounterPickerMapController>(includeInactive: true);
                    if (IsUnityObjectAlive(comp))
                    {
                        boundPickers.Add(comp);
                    }
                }
            }

            bool hasActiveBoundPicker = boundPickers.Count > 0;
            var allPickers = CollectLiveEncounterPickers(forceSceneScan: true);
            for (int i = 0; i < allPickers.Count; i++)
            {
                var p = allPickers[i];
                if (!IsUnityObjectAlive(p))
                {
                    lock (_upperAreaTrackLock) { _livePickerControllers.Remove(p); }
                    continue;
                }

                // 优先以权威 Poolable.InPool 判定合法入池对象（防 CanvasHiderComponent 走 PoolObject(setActive: true) 时 activeInHierarchy 仍为 true 被误毁）
                var poolable = p.GetComponent<Poolable>() ?? p.GetComponentInParent<Poolable>(true);
                bool isInPool = poolable != null && poolable.InPool;
                var action = ClientLifecycleDecisionMath.EvaluateEncounterPickerL1ResetAction(
                    isChoiceRunState: true,
                    isBoundToActiveSequenceModel: boundPickers.Contains(p),
                    isInObjectPool: isInPool);
                if (action == ClientLifecycleDecisionMath.EncounterPickerL1Action.KeepActiveChoicePicker)
                    continue;

                var orphanVfxRoot = _epmcVfxRootField?.GetValue(p) as GameObject;
                bool vfxActive = orphanVfxRoot != null && orphanVfxRoot.activeInHierarchy;

                if (action == ClientLifecycleDecisionMath.EncounterPickerL1Action.SanitizePooledOnlyNoDestroy)
                {
                    // 合法池化对象严禁 Destroy；若其 vfxRoot 异常仍处于激活态，仅静默停播并隐藏视觉
                    if (vfxActive)
                    {
                        ForceCompleteSingleEncounterPicker(p, reason + ":PooledVfxSanitize", resetStaticFlags: !hasActiveBoundPicker);
                        cleaned++;
                    }
                    continue;
                }

                // 未标记 Poolable.InPool 但自身与 vfxRoot 均已非活跃的休眠物体同样不盲删
                if (!p.gameObject.activeInHierarchy && !vfxActive)
                    continue;

                ForceCompleteSingleEncounterPicker(p, reason + ":ChoiceOrphanDuplicate", resetStaticFlags: !hasActiveBoundPicker);
                lock (_upperAreaTrackLock) { _livePickerControllers.Remove(p); }
                try
                {
                    if (p.gameObject != null)
                    {
                        UnityEngine.Object.Destroy(p.gameObject);
                    }
                }
                catch { }
                cleaned++;
            }

            // ChoiceState 下若没有任何合法活跃 Picker 但 IsExiting 静态锁却卡死，顺手复位退出锁
            if (!hasActiveBoundPicker && EncounterPickerMapController.IsExiting)
            {
                SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
            }

            if (cleaned > 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][BUG-WFL8] {reason} 在 ChoiceState 精准清除 {cleaned} 个多余孤儿 EncounterPicker（保留合法绑定实例={boundPickers.Count}）");
            }
        }
        catch { }
        return cleaned;
    }

    internal static bool ForceCompleteAllEncounterPickersOnMain(string reason, bool purgeSequenceNodes)
    {
        bool any = false;
        try
        {
            var pickers = CollectLiveEncounterPickers(forceSceneScan: true);

            if (pickers.Count > 0)
            {
                for (int i = 0; i < pickers.Count; i++)
                {
                    var p = pickers[i];
                    if (!IsUnityObjectAlive(p))
                    {
                        lock (_upperAreaTrackLock) { _livePickerControllers.Remove(p); }
                        continue;
                    }
                    if (ForceCompleteSingleEncounterPicker(p, reason))
                    {
                        any = true;
                    }
                }
            }

            if (EncounterPickerMapController.IsExiting || !EncounterPickerMapController.PickerAnimationComplete)
            {
                SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
                any = true;
            }

            if (purgeSequenceNodes && Data.TransitionIn is TransitionInComponent tiComp)
            {
                if (_tiEncounterPickerModelField?.GetValue(tiComp) is NodeSequenceDataModel pm)
                {
                    ForcePurgeSequenceModelFromProcessor(pm);
                }
                if (_tiAltEncounterPickerModelField?.GetValue(tiComp) is NodeSequenceDataModel apm)
                {
                    ForcePurgeSequenceModelFromProcessor(apm);
                }
            }
            if (purgeSequenceNodes)
            {
                ClientVfxAudioHygiene.SanitizeInjectedEncounterPickers();
            }

            _uafPickerExitingObservedSince = -1f;
            if (any)
            {
                int cnt = Interlocked.Increment(ref _uafPickerDeadlockBrokenCount);
                ClientLifecycleTruth.RecordFlightEvent("PICKER_DEADLOCK_BROKEN", $"all reason={reason} purge={purgeSequenceNodes} count={cnt}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][Layer2] 已全面破除 EncounterPicker 卡死 ({reason}, purgeNodes={purgeSequenceNodes}, total={cnt})");
            }
        }
        catch { }
        return any;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Layer 3 实现：背包动画代际令牌取消（彻底消除 StopTimeline 反噬）+ HideStorageItems 重构
    // ════════════════════════════════════════════════════════════════════════

    private static (int Gen, CancellationToken Token) BeginNextStashAnimGeneration(EncounterController ec)
    {
        lock (_uafStashGenLock)
        {
            var box = _uafStashGenTable.GetOrCreateValue(ec);
            box.Gen++;
            int myGen = box.Gen;
            var oldCts = box.ActiveCts;
            var newCts = new CancellationTokenSource();
            box.ActiveCts = newCts;
            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch { }
                try { oldCts.Dispose(); } catch { }
            }
            return (myGen, newCts.Token);
        }
    }

    private static int GetCurrentStashAnimGeneration(EncounterController ec)
    {
        lock (_uafStashGenLock)
        {
            return _uafStashGenTable.TryGetValue(ec, out var box) ? box.Gen : 0;
        }
    }

    private static void SilentStopDirectorWithoutWakingLegacyTcs(EncounterController ec, object directorObj)
    {
        if (!IsUnityObjectAlive(directorObj)) return;
        try
        {
            EnsurePlayableDirectorReflectionCached(directorObj.GetType());
            UnsubscribeTimelineCompletedSafe(ec, directorObj);
            _lsuPdStopMethod?.Invoke(directorObj, null);
            SetPlayableDirectorTimeSafe(directorObj, 0.0);
        }
        catch { }
    }

    private static async Task<bool> PlayEncounterDirectorBoundedAsync(
        EncounterController ec,
        object directorObj,
        int myGen,
        CancellationToken ct)
    {
        if (!IsUnityObjectAlive(ec) || !IsUnityObjectAlive(directorObj))
            return false;

        EnsurePlayableDirectorReflectionCached(directorObj.GetType());
        if (_uafPdPlayMethod == null)
        {
            _uafPdPlayMethod = directorObj.GetType().GetMethod("Play", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        }

        // 先静默归零并停掉旧播，避免时间线卡在非 0 位置
        SilentStopDirectorWithoutWakingLegacyTcs(ec, directorObj);

        var localTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 同步写入原字段，确保其它原版逻辑读取 timelineComplete 时保持一致
        try { _lsuEcTimelineCompleteField?.SetValue(ec, localTcs); } catch { }

        Delegate stoppedHandler = null;
        try
        {
            if (_lsuPdStoppedEvent?.EventHandlerType != null)
            {
                Action<object> onStopped = _ =>
                {
                    localTcs.TrySetResult(true);
                };
                // 使用闭包方法绑定到 Action<PlayableDirector>（参数兼容 object）
                var wrapperMethod = typeof(CompatAuditPatch).GetMethod(
                    nameof(CreatePlayableStoppedAdapter),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (wrapperMethod != null)
                {
                    var paramTypes = _lsuPdStoppedEvent.EventHandlerType.GetMethod("Invoke")?.GetParameters();
                    if (paramTypes != null && paramTypes.Length == 1)
                    {
                        var closed = wrapperMethod.MakeGenericMethod(paramTypes[0].ParameterType);
                        stoppedHandler = closed.Invoke(null, new object[] { localTcs }) as Delegate;
                        if (stoppedHandler != null)
                        {
                            _lsuPdStoppedEvent.AddEventHandler(directorObj, stoppedHandler);
                        }
                    }
                }
            }

            _uafPdPlayMethod?.Invoke(directorObj, null);

            float unpaused = 0f;
            while (!localTcs.Task.IsCompleted)
            {
                if (ct.IsCancellationRequested || !IsUnityObjectAlive(ec) || GetCurrentStashAnimGeneration(ec) != myGen)
                {
                    return false;
                }

                if (!IsPlayableDirectorPlayingSafe(directorObj))
                {
                    // Director 已自然播完或被停播
                    break;
                }

                if (Time.timeScale > 0.01f)
                {
                    unpaused += Mathf.Min(Time.unscaledDeltaTime, 0.1f);
                }

                if (unpaused >= UafStashTimelineHardTimeoutSec)
                {
                    break;
                }

                await Task.Yield();
            }

            return !ct.IsCancellationRequested && IsUnityObjectAlive(ec) && GetCurrentStashAnimGeneration(ec) == myGen;
        }
        finally
        {
            if (stoppedHandler != null && IsUnityObjectAlive(directorObj) && _lsuPdStoppedEvent != null)
            {
                try { _lsuPdStoppedEvent.RemoveEventHandler(directorObj, stoppedHandler); } catch { }
            }
            // 仅当当前仍属于最新代际 myGen 时才停播并归零时间线（同步覆盖自然结束与 3.0s 超时退出）；
            // 若已被新代际取代，严禁触碰 directorObj，避免旧代际 finally 反杀新代际正在播放的同根时间线。
            if (IsUnityObjectAlive(ec) && IsUnityObjectAlive(directorObj) && GetCurrentStashAnimGeneration(ec) == myGen)
            {
                try
                {
                    _lsuPdStopMethod?.Invoke(directorObj, null);
                    SetPlayableDirectorTimeSafe(directorObj, 0.0);
                }
                catch { }
            }
            localTcs.TrySetResult(true);
        }
    }

    private static Action<TDirector> CreatePlayableStoppedAdapter<TDirector>(TaskCompletionSource<bool> tcs)
    {
        return _ => tcs.TrySetResult(true);
    }

    private static bool UpperAreaEncounterPlayStashInPrefix(EncounterController __instance, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance))
        {
            __result = Task.CompletedTask;
            return false;
        }

        __result = SafeEncounterPlayStashInAsync(__instance);
        return false;
    }

    private static bool UpperAreaEncounterPlayStashOutPrefix(EncounterController __instance, bool showVFX, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance))
        {
            __result = Task.CompletedTask;
            return false;
        }

        __result = SafeEncounterPlayStashOutAsync(__instance, showVFX);
        return false;
    }

    private static async Task SafeEncounterPlayStashInAsync(EncounterController ec)
    {
        var (myGen, ct) = BeginNextStashAnimGeneration(ec);
        try
        {
            if (!IsUnityObjectAlive(ec) || ec == Data.CurrentEncounterController)
                return;

            var bm = Singleton<BoardManager>.Instance;
            object outDir = _lsuEcStashOutTimelineField?.GetValue(ec);
            object inDir = _lsuEcStashInTimelineField?.GetValue(ec);

            // 1. 静默停止 _stashOutTimeline，绝不唤醒旧 PlayStashOut 执行 ShowCard(false)
            SilentStopDirectorWithoutWakingLegacyTcs(ec, outDir);
            SilentStopDirectorWithoutWakingLegacyTcs(ec, inDir);

            // 2. 无条件恢复有效权威卡槽父节点并清除 RerollWithStashOpen，根治 RC3B 飞坐标
            if (IsUnityObjectAlive(bm))
            {
                bm.RerollWithStashOpen = false;
            }

            Transform targetAnchor = _lsuEcSocketAnchorField?.GetValue(ec) as Transform;
            bool anchorInvalid = !IsUnityObjectAlive(targetAnchor)
                || (IsUnityObjectAlive(bm) && targetAnchor == bm.transform)
                || !targetAnchor.gameObject.activeInHierarchy;

            if (anchorInvalid)
            {
                targetAnchor = ResolveAuthoritativeSocketTransform(ec);
            }

            if (IsUnityObjectAlive(targetAnchor))
            {
                EnsureSocketAnchorActiveAndMounted(bm, targetAnchor);
                if (ec.transform.parent != targetAnchor)
                {
                    ec.transform.SetParent(targetAnchor, worldPositionStays: false);
                }
                ec.transform.SetLocalPositionAndRotation(GetEncounterMapOffsetSafe(ec), Quaternion.identity);
                ec.transform.localScale = Vector3.one;
                _lsuEcSocketAnchorField?.SetValue(ec, targetAnchor);
            }

            if (!ec.gameObject.activeSelf)
            {
                ec.gameObject.SetActive(true);
            }
            if (ec.BoxCollider != null)
            {
                ec.BoxCollider.enabled = true;
            }

            // 3. 播放入场 VFX 后立即校验代际号，若已被新的开包动作取代则中止
            try
            {
                var vfx = Services.Get<VFXManager>();
                if (vfx != null && _uafVfxGenerateNonCombatMethod != null
                    && _uafVfxGenerateNonCombatMethod.Invoke(vfx, new object[] { ec, ec, ActionType.EncounterToStashSpawnedCard }) is Task vfxTask)
                {
                    await vfxTask;
                }
            }
            catch { }

            if (ct.IsCancellationRequested || !IsUnityObjectAlive(ec) || GetCurrentStashAnimGeneration(ec) != myGen || Data.IsStorageOpen)
            {
                Interlocked.Increment(ref _uafStashGenAbortedCount);
                return;
            }

            ec.ShowCard(true);

            if (IsUnityObjectAlive(inDir))
            {
                bool completed = await PlayEncounterDirectorBoundedAsync(ec, inDir, myGen, ct);
                if (!completed || !IsUnityObjectAlive(ec) || GetCurrentStashAnimGeneration(ec) != myGen || Data.IsStorageOpen)
                {
                    Interlocked.Increment(ref _uafStashGenAbortedCount);
                    return;
                }
            }

            // 4. 终态收口：确保 CardVisuals 非零缩放、激活、可点击且清出并发锁
            GameObject visuals = ec.CardVisuals;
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
            _lsuEcSocketAnchorField?.SetValue(ec, null);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer3] SafeEncounterPlayStashInAsync 异常: " + ex.Message);
        }
    }

    private static async Task SafeEncounterPlayStashOutAsync(EncounterController ec, bool showVFX)
    {
        var (myGen, ct) = BeginNextStashAnimGeneration(ec);
        try
        {
            if (!IsUnityObjectAlive(ec) || ec == Data.CurrentEncounterController)
                return;

            var bm = Singleton<BoardManager>.Instance;
            if (IsUnityObjectAlive(bm))
            {
                bm.RerollWithStashOpen = false;
                // 修复 RC3A：若是在背包已开启状态下由 BoardManager.SpawnCard 直调 PlayStashOut(showVFX:false)，
                // 原版既未 PullFromSocket 也没入 EncounterChoicesToStash；此处统一补齐，确保关包必走 PlayStashIn 回位！
                if (Data.IsStorageOpen && ec.transform.parent != bm.transform)
                {
                    ec.PullFromSocket();
                }
                if (_lsuBmEncounterChoicesToStashField?.GetValue(bm) is IList stashList
                    && !stashList.Contains(ec.gameObject))
                {
                    stashList.Add(ec.gameObject);
                }
            }

            object inDir = _lsuEcStashInTimelineField?.GetValue(ec);
            object outDir = _lsuEcStashOutTimelineField?.GetValue(ec);
            SilentStopDirectorWithoutWakingLegacyTcs(ec, inDir);
            SilentStopDirectorWithoutWakingLegacyTcs(ec, outDir);

            if (showVFX)
            {
                try
                {
                    var vfx = Services.Get<VFXManager>();
                    if (vfx != null && _uafVfxGenerateNonCombatMethod != null
                        && _uafVfxGenerateNonCombatMethod.Invoke(vfx, new object[] { ec, ec, ActionType.EncounterToStashDespawnedCard }) is Task vfxTask)
                    {
                        await vfxTask;
                    }
                }
                catch { }
            }

            // 代际校验 #1：若 VFX 期间玩家已关包，立即静默中止，严禁再播 _stashOutTimeline 或 ShowCard(false)！
            if (ct.IsCancellationRequested || !IsUnityObjectAlive(ec) || GetCurrentStashAnimGeneration(ec) != myGen || !Data.IsStorageOpen)
            {
                Interlocked.Increment(ref _uafStashGenAbortedCount);
                return;
            }

            if (ec.BoxCollider != null)
            {
                ec.BoxCollider.enabled = false;
            }

            if (IsUnityObjectAlive(outDir))
            {
                bool completed = await PlayEncounterDirectorBoundedAsync(ec, outDir, myGen, ct);
                // 代际校验 #2：若播动画期间被 PlayStashIn 接管，立即中止，绝不执行 ShowCard(false)！
                if (!completed || !IsUnityObjectAlive(ec) || GetCurrentStashAnimGeneration(ec) != myGen || !Data.IsStorageOpen)
                {
                    Interlocked.Increment(ref _uafStashGenAbortedCount);
                    return;
                }
            }

            ec.ShowCard(false);
            if (IsUnityObjectAlive(bm) && !bm.IsHidingStorageItems)
            {
                bm.TryRemoveFromEncounterChoicesList(ec.gameObject);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer3] SafeEncounterPlayStashOutAsync 异常: " + ex.Message);
        }
    }

    private static bool UpperAreaBoardHideStorageItemsPrefix(BoardManager __instance, List<GameObject> itemsToEnable, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance))
        {
            __result = Task.CompletedTask;
            return false;
        }

        __result = SafeHideStorageItemsAsync(__instance, itemsToEnable);
        return false;
    }

    private static async Task SafeHideStorageItemsAsync(BoardManager bm, List<GameObject> itemsToEnable)
    {
        try
        {
            _lsuBmIsHidingStorageItemsField?.SetValue(bm, true);

            int delayMs = Math.Max(50, (int)(bm.StorageAnimationTime * 1000f));
            await Task.Delay(delayMs);

            if (!IsUnityObjectAlive(bm)) return;

            var stashInTargets = new List<EncounterController>(6);
            if (!Data.IsStorageOpen)
            {
                var stashList = _lsuBmEncounterChoicesToStashField?.GetValue(bm) as IList;
                var lookup = Data.CardAndSkillLookup;
                if (lookup?.CardControllerDictionary != null)
                {
                    foreach (var ctrl in lookup.CardControllerDictionary.Values)
                    {
                        if (!IsUnityObjectAlive(ctrl)) continue;

                        if (ctrl.boardSection == BazaarBoard.ESections.Storage)
                        {
                            if (ctrl.gameObject.activeSelf)
                            {
                                ctrl.gameObject.SetActive(false);
                            }
                            continue;
                        }

                        if (ctrl is EncounterController ec && ec != Data.CurrentEncounterController)
                        {
                            bool inStashList = stashList != null && stashList.Contains(ec.gameObject);
                            bool needsRestore = inStashList
                                || ec.transform.parent == bm.transform
                                || !ec.IsCardVisible
                                || (ec.BoxCollider != null && !ec.BoxCollider.enabled)
                                || (ec.CardVisuals != null && IsVisualScaleCollapsed(ec.CardVisuals.transform.localScale));
                            if (needsRestore && !IsCardPendingRemoval(ec))
                            {
                                stashInTargets.Add(ec);
                            }
                        }
                    }
                }

                for (int i = 0; i < stashInTargets.Count; i++)
                {
                    if (IsUnityObjectAlive(stashInTargets[i]) && !Data.IsStorageOpen)
                    {
                        _ = stashInTargets[i].PlayStashIn();
                    }
                }
            }

            // 有界等待翻板完成（最多 3.0s，绝不无限挂死）
            float waitStart = Time.realtimeSinceStartup;
            while (IsUnityObjectAlive(bm) && bm.StorageMoving)
            {
                if (Time.realtimeSinceStartup - waitStart >= 3.0f)
                {
                    bm.StorageMoving = false;
                    BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer3] HideStorageItems 等待 StorageMoving 超时 3.0s，已强制解封");
                    break;
                }
                await Task.Yield();
            }

            if (!IsUnityObjectAlive(bm)) return;

            // 若等待期间玩家未重新开包，动态全量扫描存活对手区卡牌（彻底取代旧 itemsToEnable 静态列表，防 MissingReferenceException 与漏新卡）
            if (!Data.IsStorageOpen)
            {
                if (itemsToEnable != null)
                {
                    for (int i = 0; i < itemsToEnable.Count; i++)
                    {
                        var go = itemsToEnable[i];
                        if (go != null && !go.activeSelf)
                        {
                            try { go.SetActive(true); } catch { }
                        }
                    }
                }

                var lookup = Data.CardAndSkillLookup;
                if (lookup?.CardControllerDictionary != null)
                {
                    foreach (var ctrl in lookup.CardControllerDictionary.Values)
                    {
                        if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController)
                            continue;
                        if (ctrl.boardSection != BazaarBoard.ESections.Opponent)
                            continue;
                        if (IsCardPendingRemoval(ctrl))
                            continue;

                        if (!ctrl.gameObject.activeSelf)
                        {
                            ctrl.gameObject.SetActive(true);
                        }

                        // 修复 RC3C：关包后被 OnDisable 取消 PlaySpawnAnimation 的 RewardController 必须完整恢复可见态
                        if (ctrl is RewardController rc)
                        {
                            Transform authSock = ResolveAuthoritativeSocketTransform(rc);
                            if (IsUnityObjectAlive(authSock))
                            {
                                EnsureSocketAnchorActiveAndMounted(bm, authSock);
                            }
                            EnsureRewardCardVisuallyRestored(rc);
                        }
                        else if (ctrl is not EncounterController)
                        {
                            if (ctrl.BoxCollider != null && !ctrl.BoxCollider.enabled)
                            {
                                ctrl.BoxCollider.enabled = true;
                            }
                            if (!ctrl.IsCardVisible)
                            {
                                ctrl.ShowCard(true);
                            }
                        }
                    }
                }
            }

            try { _uafBmRefreshFusionMethod?.Invoke(bm, null); } catch { }
            try { _uafBmCleanUpOppSocketsMethod?.Invoke(bm, null); } catch { }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer3] SafeHideStorageItemsAsync 异常: " + ex.Message);
        }
        finally
        {
            if (IsUnityObjectAlive(bm))
            {
                try { _lsuBmIsHidingStorageItemsField?.SetValue(bm, false); } catch { }
            }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Layer 4 实现：BoardManager.Update 零盲区终态不变量自检与漏卡 SpawnCards 重建
    // ════════════════════════════════════════════════════════════════════════

    private static void UpperAreaBoardManagerUpdatePostfix(BoardManager __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || !__instance.IsInitialized)
                return;

            float now = Time.unscaledTime;
            if (now < _uafNextInvariantTickUnscaled)
                return;
            _uafNextInvariantTickUnscaled = now + UafUpdateTickIntervalSec;

            // 暂停/弹窗/对话框打开或 L1/L2 画面重置进行中时冻结计时并顺延基准，严禁误判超时或与 L1 拆建视图并发撞车（R12a）
            bool paused = Time.timeScale <= 0.01f
                || __instance.DialogOpen
                || IsAnyNativePopupOpen()
                || (BazaarLauncher.Modules.VisualQuickResetModule.Instance?.IsBusy == true);
            if (paused)
            {
                _uafWasPausedOnLastTick = true;
                return;
            }
            if (_uafWasPausedOnLastTick)
            {
                _uafWasPausedOnLastTick = false;
                if (_uafLastUnpausedTickUnscaled > 0f)
                {
                    float pausedDelta = Mathf.Max(0f, now - _uafLastUnpausedTickUnscaled);
                    if (_uafPickerExitingObservedSince > 0f) _uafPickerExitingObservedSince += pausedDelta;
                    if (_uafCombatEntryGateObservedSince > 0f) _uafCombatEntryGateObservedSince += pausedDelta;
                    if (_uafAnomalyObservedSince > 0f) _uafAnomalyObservedSince += pausedDelta;
                    if (_uafPendingRemovalObservedSince > 0f) _uafPendingRemovalObservedSince += pausedDelta;
                    if (_uafBoardBusyObservedSince > 0f) _uafBoardBusyObservedSince += pausedDelta;
                    if (_uafWaitingServerOrphanObservedSince > 0f) _uafWaitingServerOrphanObservedSince += pausedDelta;
                    if (_uafSimHandlerStuckObservedSince > 0f) _uafSimHandlerStuckObservedSince += pausedDelta;
                    if (_uafPresLoadingObservedSince > 0f) _uafPresLoadingObservedSince += pausedDelta;
                    if (_uafCarpetUnrollingObservedSince > 0f) _uafCarpetUnrollingObservedSince += pausedDelta;
                    if (_uafMissingEncounterButtonsSince > 0f) _uafMissingEncounterButtonsSince += pausedDelta;
                    if (_uafPumpLastProgressUnscaled > 0f) _uafPumpLastProgressUnscaled += pausedDelta;
                    if (_lsuStorageMovingObservedSince > 0f) _lsuStorageMovingObservedSince += pausedDelta;
                    if (_lsuIsHidingStorageObservedSince > 0f) _lsuIsHidingStorageObservedSince += pausedDelta;
                    AdvanceTrackedZombieTimestampsByPauseDelta(pausedDelta);
                }
            }
            _uafLastUnpausedTickUnscaled = now;

            if (Data.Run == null || Data.CurrentState == null)
                return;

            // 高频锁监控 1：EncounterPickerMapController.IsExiting 死锁兜底（21.1 playable 正常播退场动画期间绝不 1.5s 误杀刷假自愈）
            if (EncounterPickerMapController.IsExiting)
            {
                if (_uafPickerExitingObservedSince < 0f)
                {
                    _uafPickerExitingObservedSince = now;
                }
                else
                {
                    bool has21CompleteExit = HasNativeEncounterPickerCompleteExit21();
                    bool anyPlayingDir = has21CompleteExit && HasAnyTrackedPlayingPickerDirector();
                    if (ClientLifecycleDecisionMath.ShouldTriggerEncounterPickerDeadlockSelfHeal(
                            hasNativeCompleteExit21: has21CompleteExit,
                            hasAnyLivePlayingExitDirector: anyPlayingDir,
                            elapsedSec: now - _uafPickerExitingObservedSince,
                            legacyThresholdSec: UafPickerExitHardTimeoutSec,
                            playingHardCapSec: 8.0))
                    {
                        bool isCurChoice = Data.CurrentState.StateName is ERunState.Choice or ERunState.TournamentPvpChoice;
                        bool purgeNodes = ClientLifecycleDecisionMath.ShouldPurgeActivePickerSequenceNodes(isCurChoice);
                        ForceCompleteAllEncounterPickersOnMain("UpdateMonitor:IsExiting>=1.5s", purgeSequenceNodes: purgeNodes);
                    }
                }
            }
            else
            {
                _uafPickerExitingObservedSince = -1f;
            }

            // 高频锁监控 2：背包关闭状态下 StorageMoving / _isHidingStorageItems 持续卡死自动解封
            if (!Data.IsStorageOpen)
            {
                RecoverStuckStorageMovingIfNeeded(__instance);
                RecoverStuckIsHidingStorageIfNeeded(__instance);
            }

            // BUG-UL5U：主详情面板池化幽灵 / 画布隐藏 / 屏外偏移四不变量运行期视觉自愈（先于 R11b 执行，避免先误缩卡）
            ClientLifecycleTruth.EnsureLivePrimaryTooltipActuallyVisible();

            // R11b（#520/#528 缩放悬浮卡死 + #532–#538 触发上下错位）全态稳态自愈（覆盖战斗中与选怪/商店/升级全态）
            MonitorAndHealStuckCardPoseAndZoom(__instance, now);

            // BUG-FH3L：零额外重复钩子，在 AppState 状态跃迁（离开 Combat/Replay 或进入 ChoiceState）时
            // 立即触发轻量化幂等沙暴残影清理；非 Choice 态同步清扫残留的 InjectedEncounterPickerMapController
            string curAppNameForFh3l = AppState.CurrentState?.GetType().Name ?? string.Empty;
            if (!string.IsNullOrEmpty(curAppNameForFh3l)
                && !string.Equals(curAppNameForFh3l, _uafLastObservedAppStateName, StringComparison.Ordinal))
            {
                string prevAppNameForFh3l = _uafLastObservedAppStateName ?? string.Empty;
                _uafLastObservedAppStateName = curAppNameForFh3l;
                bool leftCombatOrReplay = prevAppNameForFh3l is "CombatState" or "PVPCombatState" or "ReplayState";
                bool enteredChoice = curAppNameForFh3l is "ChoiceState" or "TournamentPvpChoiceState";
                if (leftCombatOrReplay || enteredChoice)
                {
                    ClientVfxAudioHygiene.SanitizeAllSandstormControllersForReset();
                }
                if (enteredChoice && !ClientLifecycleTruth.IsNewDayTransitionActiveOrPending())
                {
                    TryClearOpponentCollectablesSafe(__instance, alsoHideOpponentCarpet: true, reason: "EnterChoiceState");
                }
                if (!enteredChoice && curAppNameForFh3l is not ("StartRunAppState" or "EmptyState")
                    && !ClientLifecycleTruth.IsNewDayTransitionActiveOrPending())
                {
                    ClientVfxAudioHygiene.SanitizeInjectedEncounterPickers();
                }
            }

            // BUG-FH3L：填补战斗态早退盲区 —— EncounterState -> CombatState 过渡期若 TransitionOut.IsProcessing=true
            // 或 VisualSequenceGate 被阻塞持续 >= 2.2s（且 TransitionIn 未开始），将永久挡死 PlayRevealAnimations ->
            // Events.CombatRevealCompleted（引发 CombatSimHandler.cs:67 20s 硬超时）
            bool inActiveCombatApp = curAppNameForFh3l is "CombatState" or "PVPCombatState"
                && !Data.IsStorageOpen && !__instance.IsRecapViewOpen;
            bool pvpInTrans = curAppNameForFh3l == "PVPCombatState"
                && _sotIsInTransitionProp?.GetValue(null) is bool pt && pt;
            if (inActiveCombatApp && !pvpInTrans)
            {
                bool cToutStuck = Data.TransitionOut != null && Data.TransitionOut.IsProcessing;
                bool cTinProc = Data.TransitionIn != null && Data.TransitionIn.IsProcessing;
                bool cGateBlocked = Data.VisualSequenceGate != null && !Data.VisualSequenceGate.IsReadyToProceed;
                if ((cToutStuck || cGateBlocked) && !cTinProc)
                {
                    if (_uafCombatEntryGateObservedSince < 0f)
                    {
                        _uafCombatEntryGateObservedSince = now;
                    }
                    else if (now - _uafCombatEntryGateObservedSince >= 2.2f)
                    {
                        _uafCombatEntryGateObservedSince = -1f;
                        if (Data.TransitionIn is TransitionInComponent cTi)
                        {
                            PurgePendingRemovalZombieNodeOnMain(cTi, "CombatEntryGateDeadlock");
                        }
                        if (Data.TransitionOut is TransitionOutComponent cTout)
                        {
                            if (_uafToClearBoardModelField?.GetValue(cTout) is NodeSequenceDataModel cb)
                            {
                                ForcePurgeSequenceModelFromProcessor(cb);
                            }
                            if (_uafToExperienceModelField?.GetValue(cTout) is NodeSequenceDataModel em)
                            {
                                ForcePurgeSequenceModelFromProcessor(em);
                            }
                            try { if (Data.VisualSequenceGate is VisualSequenceGate concreteGate) concreteGate.UnregisterActivator(cTout); } catch { }
                            try { _uafToIsProcessingSetter?.Invoke(cTout, new object[] { false }); } catch { }
                        }
                        try
                        {
                            if (Data.VisualSequenceGate != null && _lsuGateActivatorsField?.GetValue(Data.VisualSequenceGate) is IList acts && acts.Count > 0)
                            {
                                acts.Clear();
                            }
                        }
                        catch { }
                        if (EncounterPickerMapController.IsExiting || HasAnyTrackedActivePickerVfx())
                        {
                            ForceCompleteAllEncounterPickersOnMain("CombatEntryGateDeadlock", purgeSequenceNodes: true);
                        }
                        int cnt = Interlocked.Increment(ref _uafCombatEntryGateHealedCount);
                        ClientLifecycleTruth.RecordFlightEvent(
                            "COMBAT_ENTRY_GATE_HEAL",
                            $"app={curAppNameForFh3l} tout={cToutStuck} gate={cGateBlocked} count={cnt}");
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"[UpperAreaRootFix][BUG-FH3L][CombatEntryGate] 战斗入场 TransitionOut/Gate 阻塞 >=2.2s，已强制放行以解封 PlayRevealAnimations/CombatRevealCompleted (app={curAppNameForFh3l}, tout={cToutStuck}, gateBlocked={cGateBlocked}, count={cnt})");
                    }
                }
                else
                {
                    _uafCombatEntryGateObservedSince = -1f;
                }
            }
            else
            {
                _uafCombatEntryGateObservedSince = -1f;
            }

            // 以下进入稳态终态不变量自检
            ERunState dataStateName = Data.CurrentState.StateName;
            if (dataStateName != _uafLastObservedRunState)
            {
                _uafLastObservedRunState = dataStateName;
                _uafAnomalyObservedSince = -1f;
                _uafLastBrokenVisSignature = null;
                _uafBrokenVisRepeatCount = 0;
                _uafLastBrokenVisHealUnscaled = -999f;
                _uafRespawnAttemptsByKey.Clear();
                _uafStateDesyncAttempts.Clear();
            }

            if (!IsSelectionRecoveryRunState(dataStateName))
            {
                _uafAnomalyObservedSince = -1f;
                _uafPendingRemovalObservedSince = -1f;
                _uafPendingRemovalRetried = false;
                _uafBoardBusyObservedSince = -1f;
                ResetOuterLockWatchdogTimers();
                return;
            }

            // R9c：在 Layer 4 入口早退之前，对可能因原版缺 finally 或底层异常永挂的 5 类外围锁做安全超时观测与自愈
            // （严格排除合法暂停/过场/真实在途网络请求，彻底消灭「底层外围锁卡死令 Layer 4 永远早退」的最后一道盲区）
            MonitorAndHealStuckOuterEntryLocks(__instance, now);

            // B145 / L3-1 死人开关律：区分「真正正在播放新日过场」与「仅 HasPendingDayChanged=true 被前置阻塞锁死超过 2.2s」
            bool newDayBlocking = ClientLifecycleTruth.IsNewDayTransitionActiveOrPending(
                out bool newDayDeadManBypassed,
                out bool hasPreNewDayBlocker,
                out double pendingNewDayElapsed);
            if (newDayDeadManBypassed)
            {
                MonitorAndHealStuckPendingNewDayOnMain(
                    __instance,
                    dataStateName,
                    now,
                    hasPreNewDayBlocker,
                    pendingNewDayElapsed);
            }

            if (Data.IsStorageOpen
                || __instance.IsRecapViewOpen
                || CardController.IsAnyCardDragging
                || newDayBlocking
                || AppState.IsWaitingForServerResponse
                || AppState.SimHandlersProcessing
                || IsSerializedNetMessageQueueBusy
                || __instance.IsBoardStatePresentationLoading
                || __instance.IsCarpetUnrolling)
            {
                _uafAnomalyObservedSince = -1f;
                _uafPendingRemovalObservedSince = -1f;
                _uafPendingRemovalRetried = false;
                _uafBoardBusyObservedSince = -1f;
                return;
            }

            var curAppState = AppState.CurrentState;
            if (IsStartupAppState(curAppState))
            {
                _uafAnomalyObservedSince = -1f;
                _uafPendingRemovalObservedSince = -1f;
                _uafPendingRemovalRetried = false;
                _uafBoardBusyObservedSince = -1f;
                ResetOuterLockWatchdogTimers();
                ClientLifecycleTruth.ResetPendingDayChangedGateClock();
                return;
            }

            if (!Data.CanWeDisplaySequenceNodes)
            {
                return;
            }

            // R6：非遭遇态（Choice / LevelUp 且 CurrentEncounterId==null）立即清扫客户端 DTOUtils.CreateCard 本地合成、服务端不知情的 Socket_5 幽灵 GUID 遭遇实体与控制器
            // （根除海克斯/传送门开局切回 Choice 后误点幽灵卡触发 400 + GameStateSync 的导火索）
            PurgeStaleSynthesizedPortraitEntitiesInNonEncounterState(__instance, dataStateName, "Layer4Update");

            // R7：非战斗交互态 CardsPendingRemoval 卡死看门狗（2.0s 重试，3.5s 强制驱逐节点并同步排空过期卡，打破永久锁死 Layer 4 / PlayRevealAnimations）
            MonitorAndHealStuckPendingRemovalOnMain(__instance, now);

            bool isChoiceState = dataStateName == ERunState.Choice || dataStateName == ERunState.TournamentPvpChoice;

            // 异常 A：AppState 与 Data.CurrentState 脱节
            bool stateDesync = curAppState is RunAppState runApp && runApp.StateName != dataStateName;

            // 异常 B：过渡锁持续卡死（BUG-WFL8 真值表守卫：ChoiceState 下 VisualSequenceGate.IsReadyToProceed==false 属正常态，绝不纳入 stuckLocks）
            bool transOutStuck = Data.TransitionOut != null && Data.TransitionOut.IsProcessing;
            bool transInStuck = Data.TransitionIn != null && Data.TransitionIn.IsProcessing;
            bool stashLockStuck = __instance.StorageMoving
                || __instance.IsHidingStorageItems
                || (HasLiveEncounterChoicesToStash(__instance)
                    && _lsuLastToggleStorageRealtime > 0f
                    && (now - _lsuLastToggleStorageRealtime) >= ZombieStashLockTimeoutSec
                    && !HasAnyActiveEncounterStashTimeline(__instance));
            bool isGateReady = Data.VisualSequenceGate == null || Data.VisualSequenceGate.IsReadyToProceed;
            var lockDecision = ClientLifecycleDecisionMath.EvaluateUpperAreaLayer4Locks(
                isChoiceRunState: isChoiceState,
                isTransitionOutStuck: transOutStuck,
                isTransitionInStuck: transInStuck,
                isPickerExiting: EncounterPickerMapController.IsExiting,
                isStashLockStuck: stashLockStuck,
                isGateReadyToProceed: isGateReady);
            bool stuckLocks = lockDecision.HasStuckLocks;

            // R2（Layer 4 反向僵尸控制器清扫 + opponentBoardAnchor 脱管子树回收）：
            // 仅在稳态空闲（非过场处理、非改盘更新、非开包/战斗/拖拽）下执行，先清净多余僵尸再评估正向缺卡
            if (!transOutStuck && !transInStuck && !__instance.IsUpdatingBoard && !_uafRespawnInFlight)
            {
                SweepZombieAndOrphanCardControllers(__instance, now);
                HealStaleLockedSelectionEncounters(__instance, dataStateName, curAppState);

                // B015：Choice/LevelUp 稳态下若残留可见的商店默认按钮（帘幕/刷新/退出），立即兜底收起
                if (!stateDesync
                    && (isChoiceState || dataStateName == ERunState.LevelUp))
                {
                    var merchantButtons = _bmDefaultMerchantButtonsField?.GetValue(__instance);
                    if (IsBoardButtonsManagerVisiblyActive(merchantButtons))
                    {
                        HideDefaultMerchantButtonsSafely(__instance);
                        PruneButtonsForReveal(__instance, removeMerchant: true, removeCombat: true);
                    }
                }

                // R10b（B022）：普通 Encounter 稳态下（无自定义 BoardStatePresentation 且 EncounterPicker 已退场）若 defaultMerchantBoardButtons 仍未显示，
                // 持续 >= 1.2s 自动补调 ShowBoardState()/DetermineBoardStatePresentation() 恢复刷新与退出/继续按钮
                MonitorAndHealMissingEncounterButtons(__instance, dataStateName, curAppState, stateDesync, now);
            }
            else
            {
                _uafMissingEncounterButtonsSince = -1f;
            }

            // 异常 C：非 Choice 态滞留金色羊皮卷
            bool stuckNonChoicePicker = !isChoiceState && (
                !EncounterPickerMapController.PickerAnimationComplete
                || EncounterPickerMapController.IsExiting
                || HasAnyTrackedActivePickerVfx());

            // 异常 D：权威 Data.Entities 存在应显无主选项/奖励卡但 CardControllerDictionary 缺失对应控制器
            int expectedUpperCardCount = CollectMissingUpperAreaCards(__instance, _uafMissingCardsScratch);
            bool hasMissingControllers = _uafMissingCardsScratch.Count > 0;

            // R8（BUG-SUR7 解除 !hasMissingControllers 窄前提）：若 BoardManager 忙态标志（_cardsBeingDealt / _cardsBeingSpawned / _isRevealing）
            // 在非战斗、非加载藏品稳态下持续卡死 >= 8.0s（无论是否缺卡），立即安全复位解封交互与 Layer 4 自愈
            MonitorAndHealStuckBoardBusyForMissingCards(__instance, now, hasMissingControllers);

            // 异常 E：揭示队列卡死，或存在隐身/缩 0/脱父/禁碰撞/Reward未Spawn 的已创建选卡（附同批防乒乓退避收敛护栏）
            bool hasStuckReveal = __instance.HasCardsToReveal();
            string brokenVisSig = null;
            string brokenVisSummary = null;
            bool hasRawBrokenCard = expectedUpperCardCount > 0
                && TryCollectBrokenUpperAreaControllerSignature(__instance, dataStateName, now, out brokenVisSig, out brokenVisSummary);
            bool brokenVisDue = false;
            bool brokenVisAllowLog = true;
            if (!hasRawBrokenCard)
            {
                _uafLastBrokenVisSignature = null;
                _uafBrokenVisRepeatCount = 0;
                _uafLastBrokenVisHealUnscaled = -999f;
            }
            else
            {
                if (!string.Equals(brokenVisSig, _uafLastBrokenVisSignature, StringComparison.Ordinal))
                {
                    _uafLastBrokenVisSignature = brokenVisSig;
                    _uafBrokenVisRepeatCount = 0;
                    _uafLastBrokenVisHealUnscaled = -999f;
                }
                float requiredCooldownSec = _uafBrokenVisRepeatCount switch
                {
                    0 => 0f,
                    1 => 2.0f,
                    2 => 6.0f,
                    _ => 30.0f,
                };
                brokenVisDue = _uafLastBrokenVisHealUnscaled < 0f || (now - _uafLastBrokenVisHealUnscaled) >= requiredCooldownSec;
                brokenVisAllowLog = _uafBrokenVisRepeatCount <= 3;
            }
            bool hasBrokenExistingCard = hasRawBrokenCard && brokenVisDue;

            if (!stateDesync && !stuckLocks && !stuckNonChoicePicker && !hasMissingControllers && !hasStuckReveal && !hasBrokenExistingCard)
            {
                if (!hasRawBrokenCard)
                {
                    _uafAnomalyObservedSince = -1f;
                }
                return;
            }

            if (_uafAnomalyObservedSince < 0f)
            {
                _uafAnomalyObservedSince = now;
                return;
            }

            if (now - _uafAnomalyObservedSince < UafInvariantAnomalyThresholdSec)
                return;

            // 异常已稳定持续 >= 1.8s：按严格顺序执行自愈
            ExecuteUpperAreaTerminalSelfHeal(
                __instance,
                dataStateName,
                now,
                stateDesync,
                transOutStuck,
                transInStuck,
                stashLockStuck,
                stuckNonChoicePicker,
                hasStuckReveal,
                hasBrokenExistingCard,
                hasBrokenExistingCard ? brokenVisSummary : null,
                brokenVisAllowLog);

            _uafAnomalyObservedSince = now;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer4] UpdatePostfix 异常: " + ex.Message);
        }
    }

    private static float _lastPickerSceneScanAt = -10f;

    private static List<Component> CollectLiveEncounterPickers(bool forceSceneScan)
    {
        var list = new List<Component>();
        lock (_upperAreaTrackLock)
        {
            _livePickerControllers.RemoveWhere(p => !IsUnityObjectAlive(p));
            foreach (var p in _livePickerControllers)
            {
                list.Add(p);
            }
        }
        try
        {
            if (Data.TransitionIn is TransitionInComponent tiComp)
            {
                var models = new[]
                {
                    _tiEncounterPickerModelField?.GetValue(tiComp) as NodeSequenceDataModel,
                    _tiAltEncounterPickerModelField?.GetValue(tiComp) as NodeSequenceDataModel,
                };
                foreach (var dm in models)
                {
                    var spawned = dm?.SpawnedNodeSequenceComponent;
                    if (!IsUnityObjectAlive(spawned)) continue;
                    var comp = spawned.GetComponent<EncounterPickerMapController>();
                    if (IsUnityObjectAlive(comp) && !list.Contains(comp))
                    {
                        list.Add(comp);
                        EncounterPickerTrackPostfix(comp);
                    }
                }
            }
            float nowRt = Time.realtimeSinceStartup;
            if (forceSceneScan || (list.Count == 0 && (nowRt - _lastPickerSceneScanAt) >= 2f))
            {
                _lastPickerSceneScanAt = nowRt;
                var found = UnityEngine.Object.FindObjectsByType<EncounterPickerMapController>(FindObjectsSortMode.None);
                if (found != null)
                {
                    for (int i = 0; i < found.Length; i++)
                    {
                        var p = found[i];
                        if (IsUnityObjectAlive(p) && !list.Contains(p))
                        {
                            list.Add(p);
                            EncounterPickerTrackPostfix(p);
                        }
                    }
                }
            }
        }
        catch { }
        return list;
    }

    internal static bool HasNativeEncounterPickerCompleteExit21()
        => _uafPickerCompleteExitMethod != null;

    internal static bool IsPlayableDirectorPlayingPublic(object dirObj)
    {
        if (!IsUnityObjectAlive(dirObj)) return false;
        EnsurePlayableDirectorReflectionCached(dirObj.GetType());
        return IsPlayableDirectorPlayingSafe(dirObj);
    }

    internal static bool HasAnyTrackedPlayingPickerDirector()
    {
        var pickers = CollectLiveEncounterPickers(forceSceneScan: false);
        for (int i = 0; i < pickers.Count; i++)
        {
            var p = pickers[i];
            if (!IsUnityObjectAlive(p)) continue;
            object dirObj = _epmcPlayableField?.GetValue(p);
            if (!IsUnityObjectAlive(dirObj)) continue;
            EnsurePlayableDirectorReflectionCached(dirObj.GetType());
            if (IsPlayableDirectorPlayingSafe(dirObj))
                return true;
        }
        return false;
    }

    internal static bool HasAnyTrackedActivePickerVfx()
    {
        var pickers = CollectLiveEncounterPickers(forceSceneScan: false);
        for (int i = 0; i < pickers.Count; i++)
        {
            var p = pickers[i];
            if (!IsUnityObjectAlive(p)) continue;
            var vfxRoot = _epmcVfxRootField?.GetValue(p) as GameObject;
            if (vfxRoot != null && vfxRoot.activeInHierarchy)
                return true;
        }
        return false;
    }

    private static bool IsCardPendingRemovalByCard(Card card)
    {
        if (card == null) return false;
        try
        {
            var removal = Data.CardRemoval;
            var pending = removal?.CardsPendingRemoval;
            if (pending == null || pending.Count == 0) return false;
            // 必须严格按对象引用 ReferenceEquals 匹配，严禁按 InstanceId 匹配把 GameStateSync 新建的权威 Card 误判为待删旧卡！
            for (int i = 0; i < pending.Count; i++)
            {
                if (ReferenceEquals(pending[i], card))
                {
                    return true;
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
    /// R5：在原版 BoardManager.RemoveExistingCards 按 InstanceId 查重之前，
    /// 扫描即将生成的 cards 列表：若 CardControllerDictionary 中存在同 InstanceId 但 CardData 已脱离当前权威 Data.Entities 引用
    /// 或仍在 Data.CardRemoval.CardsPendingRemoval 中的过期旧控制器，立即同步驱逐归池，
    /// 彻底杜绝 GameStateSync + TryProcessCardsPendingRemoval 竞态/NRE 下把新 EventEncounter / 商品 / 玩家卡全部过滤跳过导致「空地图」。
    /// </summary>
    private static void UpperAreaBoardRemoveExistingCardsPrefix(BoardManager __instance, List<Card> cards)
    {
        if (!IsUnityObjectAlive(__instance) || cards == null || cards.Count == 0)
            return;
        try
        {
            var entities = Data.Entities;
            var lookup = Data.CardAndSkillLookup;
            var ctrlDict = lookup?.CardControllerDictionary;
            if (entities == null || ctrlDict == null || ctrlDict.Count == 0)
                return;

            var incomingById = new Dictionary<InstanceId, Card>(cards.Count);
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                if (c != null) incomingById[c.InstanceId] = c;
            }
            if (incomingById.Count == 0) return;

            List<(Card DictKey, CardController Ctrl)> staleToEvict = null;
            foreach (var kv in ctrlDict)
            {
                CardController ctrl = kv.Value;
                if (!IsUnityObjectAlive(ctrl)) continue;
                if (ctrl is SocketEffectController) continue;
                if (ctrl == Data.CurrentEncounterController) continue;

                Card ctrlCard = ctrl.CardData ?? kv.Key;
                if (ctrlCard == null) continue;
                if (!incomingById.TryGetValue(ctrlCard.InstanceId, out Card incomingCard))
                    continue;

                // 严格引用相同且不在待删列表中的是合法现存控制器，放行原版去重
                bool isSameAuthorityRef = ReferenceEquals(ctrlCard, incomingCard)
                    && (!entities.TryGetValue(ctrlCard.InstanceId, out var liveCard) || ReferenceEquals(liveCard, ctrlCard));
                bool isMarkedPendingRemoval = IsCardPendingRemovalByCard(ctrlCard);
                if (isSameAuthorityRef && !isMarkedPendingRemoval)
                    continue;

                if (IsCardInCardsForFuse(__instance, ctrlCard) || IsCardCurrentlyDragging(ctrlCard, ctrl))
                    continue;

                staleToEvict ??= new List<(Card, CardController)>(4);
                staleToEvict.Add((kv.Key ?? ctrlCard, ctrl));
            }

            if (staleToEvict == null || staleToEvict.Count == 0)
                return;

            int evicted = 0;
            for (int i = 0; i < staleToEvict.Count; i++)
            {
                var (dictKey, ctrl) = staleToEvict[i];
                if (ForceEvictZombieCardController(__instance, dictKey, ctrl, "RemoveExistingCards.StaleRef"))
                {
                    evicted++;
                }
            }

            if (evicted > 0)
            {
                int total = Interlocked.Add(ref _uafStaleRemoveExistingEvictedCount, evicted);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R5] RemoveExistingCards 前置驱逐 {evicted} 个同 InstanceId 过期旧控制器，防止 GameStateSync 吞掉新发选项/商品卡 (total={total})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R5] UpperAreaBoardRemoveExistingCardsPrefix 异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 同步安全排空 Data.CardRemoval.CardsPendingRemoval 中已脱离当前权威 Data.Entities 对象引用的过期待删卡及其旧控制器。
    /// 专供 TryProcessCardsPendingRemoval 发生 NRE / Fault 或非战斗态滞留超时后立即收口，杜绝永久锁死 SpawnCards / PlayRevealAnimations / Layer 4。
    /// </summary>
    internal static int DrainStaleCardsPendingRemovalOnMain(string reason)
    {
        try
        {
            var removal = Data.CardRemoval;
            var pending = removal?.CardsPendingRemoval;
            if (removal == null || pending == null || pending.Count == 0)
                return 0;

            var entities = Data.Entities;
            var liveRefs = new HashSet<Card>(ReferenceEqualityComparer<Card>.Instance);
            if (entities != null)
            {
                foreach (var kv in entities)
                {
                    if (kv.Value != null) liveRefs.Add(kv.Value);
                }
            }

            var bm = GameInspector.GetBoardManagerCached() as BoardManager;
            var ctrlDict = Data.CardAndSkillLookup?.CardControllerDictionary;
            var snapshot = new List<Card>(pending.Count);
            for (int i = 0; i < pending.Count; i++)
            {
                snapshot.Add(pending[i]);
            }

            int drained = 0;
            for (int i = 0; i < snapshot.Count; i++)
            {
                Card staleCard = snapshot[i];
                if (staleCard == null)
                {
                    try { removal.GetCardsPendingRemoval()?.Remove(null); } catch { }
                    continue;
                }

                // 若仍指向当前权威 Data.Entities 存活对象（非过期旧引用），跳过不误杀
                if (liveRefs.Contains(staleCard))
                    continue;

                CardController ctrl = null;
                if (ctrlDict != null)
                {
                    if (!ctrlDict.TryGetValue(staleCard, out ctrl) || !IsUnityObjectAlive(ctrl))
                    {
                        ctrl = null;
                        foreach (var kv in ctrlDict)
                        {
                            if (IsUnityObjectAlive(kv.Value) && ReferenceEquals(kv.Value.CardData, staleCard))
                            {
                                ctrl = kv.Value;
                                break;
                            }
                        }
                    }
                }

                if (IsUnityObjectAlive(ctrl) && IsUnityObjectAlive(bm))
                {
                    if (!IsCardInCardsForFuse(bm, staleCard) && !IsCardCurrentlyDragging(staleCard, ctrl))
                    {
                        if (ctrl == Data.CurrentEncounterController && !Data.KeepPortraitActive)
                        {
                            try { Data.ClearCurrentEncounterController(); } catch { }
                        }
                        ForceEvictZombieCardController(bm, staleCard, ctrl, "DrainPendingRemoval:" + reason);
                    }
                    else
                    {
                        try { removal.RemoveCard(staleCard); } catch { }
                    }
                }
                else
                {
                    try { removal.RemoveCard(staleCard); } catch { }
                    try { Data.CardAndSkillLookup?.RemoveCardController(staleCard); } catch { }
                }
                drained++;
            }

            if (drained > 0)
            {
                if (!removal.HasCardsPendingRemoval())
                {
                    try { removal.CardRemovalComplete(); } catch { }
                }
                _uafRespawnAttemptsByKey.Clear();
                int total = Interlocked.Add(ref _uafPendingRemovalDrainedCount, drained);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R7] 已同步排空 {drained} 张滞留 CardsPendingRemoval 过期旧卡并回收旧控制器 (reason={reason}, remaining={removal.CardsPendingRemoval?.Count ?? 0}, total={total})");
            }
            return drained;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][R7] DrainStaleCardsPendingRemovalOnMain({reason}) 异常: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// R6：非遭遇态（Choice / TournamentPvpChoice / LevelUp 且 CurrentEncounterId==null）清扫客户端本地合成的 Socket_5 幽灵遭遇实体与控制器。
    /// 根治 StartRun/Resume 海克斯或传送门开局经 GameSimHandler DTOUtils.CreateCard 合成随机 GUID 锚点卡后，切回 Choice 无法被服务端 CardDisposed 清除的隐患。
    /// </summary>
    private static void PurgeStaleSynthesizedPortraitEntitiesInNonEncounterState(BoardManager bm, ERunState dataStateName, string reason)
    {
        if (dataStateName is not (ERunState.Choice or ERunState.TournamentPvpChoice or ERunState.LevelUp))
            return;
        if (Data.CurrentEncounterId.HasValue && Data.CurrentEncounterId.Value != Guid.Empty)
            return;

        HashSet<string> selectionIds = null;
        var selSet = Data.CurrentState?.SelectionSet;
        if (selSet != null && selSet.Count > 0)
        {
            selectionIds = new HashSet<string>(selSet, StringComparer.Ordinal);
        }

        var entities = Data.Entities;
        if (entities != null && entities.Count > 0)
        {
            List<Card> ghostPortraits = null;
            foreach (var kv in entities)
            {
                Card card = kv.Value;
                if (card == null || card.Owner != null) continue;
                if (card.LeftSocketId != EContainerSocketId.Socket_5) continue;
                if (card.Type is not (ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter))
                    continue;
                string instVal = card.InstanceId.Value ?? string.Empty;
                if (selectionIds != null && selectionIds.Contains(instVal))
                    continue;

                ghostPortraits ??= new List<Card>(2);
                ghostPortraits.Add(card);
            }

            if (ghostPortraits != null && ghostPortraits.Count > 0)
            {
                var ctrlDict = Data.CardAndSkillLookup?.CardControllerDictionary;
                int cleaned = 0;
                for (int i = 0; i < ghostPortraits.Count; i++)
                {
                    Card ghost = ghostPortraits[i];
                    entities.Remove(ghost.InstanceId);

                    CardController ctrl = null;
                    if (ctrlDict != null && ctrlDict.TryGetValue(ghost, out var found) && IsUnityObjectAlive(found))
                    {
                        ctrl = found;
                    }
                    if (IsUnityObjectAlive(Data.CurrentEncounterController)
                        && (ReferenceEquals(Data.CurrentEncounterController.CardData, ghost)
                            || (Data.CurrentEncounterController.CardData != null && Data.CurrentEncounterController.CardData.InstanceId == ghost.InstanceId)))
                    {
                        ctrl ??= Data.CurrentEncounterController;
                        try { Data.ClearCurrentEncounterController(); } catch { }
                    }

                    if (IsUnityObjectAlive(ctrl))
                    {
                        ForceEvictZombieCardController(bm, ghost, ctrl, "R6.GhostPortraitInNonEncounter:" + reason);
                    }
                    else
                    {
                        try { Data.CardRemoval?.RemoveCard(ghost); } catch { }
                        try { Data.CardAndSkillLookup?.RemoveCardController(ghost); } catch { }
                    }
                    cleaned++;
                }

                if (cleaned > 0)
                {
                    int total = Interlocked.Add(ref _uafGhostGuidEncounterCleanedCount, cleaned);
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[UpperAreaRootFix][R6] 已在 {dataStateName} 态清扫 {cleaned} 张客户端残留 Socket_5 幽灵顶栏遭遇实体 (reason={reason}, total={total})");
                }
            }
        }

        // R6 补充（B025 残余漏口）：非遭遇态（CurrentEncounterId==null 且非过场动画期）若 Data.CurrentEncounterController 仍存活且其 CardData 已被 CardDisposed 移出 Data.Entities，
        // R2a/R2b 会因 IsPortraitAnchoredController 无条件豁免它而无法回收；此处同步解除 KeepPortraitActive 并驱逐该过期主立绘控制器。
        bool transBusy = (Data.TransitionOut != null && Data.TransitionOut.IsProcessing)
            || (Data.TransitionIn != null && Data.TransitionIn.IsProcessing);
        var staleCurEnc = transBusy ? null : Data.CurrentEncounterController;
        if (IsUnityObjectAlive(staleCurEnc))
        {
            Card encCard = staleCurEnc.CardData;
            string encInst = encCard?.InstanceId.Value ?? string.Empty;
            bool inSelection = !string.IsNullOrEmpty(encInst) && selectionIds != null && selectionIds.Contains(encInst);
            if (!inSelection)
            {
                try { Data.SetKeepPortraitActive(false); } catch { }
                try { Data.ClearCurrentEncounterController(); } catch { }
                if (ForceEvictZombieCardController(bm, encCard, staleCurEnc, "R6.StaleCurrentEncounterCtrl:" + reason))
                {
                    int total = Interlocked.Increment(ref _uafGhostGuidEncounterCleanedCount);
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[UpperAreaRootFix][R6] 已在 {dataStateName} 态清扫残留过期 Data.CurrentEncounterController (inst={encInst}, reason={reason}, total={total})");
                    if (dataStateName is ERunState.Choice or ERunState.TournamentPvpChoice)
                    {
                        NormalizeChoiceSocketsDeterministic(bm, cardsOrNull: null, reason: "R6.StaleCurrentEncounterCtrl");
                    }
                }
            }
        }
    }

    private static void MonitorAndHealStuckPendingRemovalOnMain(BoardManager bm, float now)
    {
        var removal = Data.CardRemoval;
        if (removal == null || !removal.HasCardsPendingRemoval())
        {
            _uafPendingRemovalObservedSince = -1f;
            _uafPendingRemovalRetried = false;
            return;
        }

        if (_uafPendingRemovalObservedSince < 0f)
        {
            _uafPendingRemovalObservedSince = now;
            _uafPendingRemovalRetried = false;
            return;
        }

        float elapsed = now - _uafPendingRemovalObservedSince;
        if (!_uafPendingRemovalRetried && elapsed >= UafPendingRemovalRetrySec)
        {
            _uafPendingRemovalRetried = true;
            if (Data.TransitionIn is TransitionInComponent ti && IsUnityObjectAlive(ti))
            {
                try { _ = ti.TryProcessCardsPendingRemoval(wasSold: false, playRemovalVFX: false); } catch { }
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R7] 非战斗态 CardsPendingRemoval 滞留 {elapsed:0.0}s，已补调 TryProcessCardsPendingRemoval(false, false)");
            }
        }
        else if (elapsed >= UafPendingRemovalHardDrainSec)
        {
            if (Data.TransitionIn is TransitionInComponent ti && IsUnityObjectAlive(ti))
            {
                PurgePendingRemovalZombieNodeOnMain(ti, "Layer4PendingRemTimeout");
            }
            DrainStaleCardsPendingRemovalOnMain("Layer4PendingRemTimeout");
            _uafPendingRemovalObservedSince = -1f;
            _uafPendingRemovalRetried = false;
        }
    }

    private static void MonitorAndHealStuckBoardBusyForMissingCards(BoardManager bm, float now, bool hasMissingControllers)
    {
        // 非战斗稳态保守校验：战斗/回放期严禁介入
        if (AppState.CurrentState is { } curAppState && (curAppState.IsCombatState() || curAppState is ReplayState))
        {
            _uafBoardBusyObservedSince = -1f;
            return;
        }

        // 若正在加载藏品资源，保守不介入
        if (_bmIsLoadingCollectiblesField?.GetValue(bm) is bool lc && lc)
        {
            _uafBoardBusyObservedSince = -1f;
            return;
        }

        bool dealing = _bmCardsBeingDealtField?.GetValue(bm) is bool bd0 && bd0;
        bool spawning = _bmCardsBeingSpawnedField?.GetValue(bm) is bool bs0 && bs0;
        bool revealing = _bmIsRevealingField?.GetValue(bm) is bool rv0 && rv0;
        if (!dealing && !spawning && !revealing)
        {
            _uafBoardBusyObservedSince = -1f;
            return;
        }

        if (_uafBoardBusyObservedSince < 0f)
        {
            _uafBoardBusyObservedSince = now;
            return;
        }

        if (now - _uafBoardBusyObservedSince < UafBusyLockHardTimeoutSec)
            return;

        bool resetAny = false;
        try
        {
            if (dealing && _bmCardsBeingDealtField != null)
            {
                _bmCardsBeingDealtField.SetValue(bm, false);
                resetAny = true;
            }
            if (spawning && _bmCardsBeingSpawnedField != null)
            {
                _bmCardsBeingSpawnedField.SetValue(bm, false);
                resetAny = true;
            }
            if (revealing && _bmIsRevealingField != null)
            {
                _bmIsRevealingField.SetValue(bm, false);
                resetAny = true;
            }
        }
        catch { }

        _uafBoardBusyObservedSince = -1f;
        if (resetAny)
        {
            if (hasMissingControllers)
            {
                _uafRespawnAttemptsByKey.Clear();
            }
            int cnt = Interlocked.Increment(ref _uafBusyLockRecoveredCount);
            ClientLifecycleTruth.RecordFlightEvent(
                "R8_BOARD_BUSY_RESET",
                $"dealing={dealing} spawning={spawning} revealing={revealing} missing={hasMissingControllers} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][R8] 检测到 BoardManager 忙态标志在非战斗稳态持续卡死超过 {UafBusyLockHardTimeoutSec:0.0}s " +
                $"(dealing={dealing}, spawning={spawning}, revealing={revealing}, hasMissing={hasMissingControllers})，已安全复位解封交互与自愈 (count={cnt})");
        }
    }

    private static void ResetOuterLockWatchdogTimers()
    {
        _uafWaitingServerOrphanObservedSince = -1f;
        _uafSimHandlerStuckObservedSince = -1f;
        _uafPresLoadingObservedSince = -1f;
        _uafCarpetUnrollingObservedSince = -1f;
        _uafMissingEncounterButtonsSince = -1f;
    }

    /// <summary>
    /// R10a（B022）：TransitionInComponent.ProcessEncounterState Postfix。
    /// 根治从 LevelUpState / LootState / CombatState 等非 Choice 态（或 EncounterPicker 已提前关闭）切入无自定义 BoardStatePresentation
    /// 的普通遭遇（如 Argenta/Pip/Bjorn 等 13+ 升级技能商）时，原版 TransitionOutComponent 与 ProcessEncounterState 双向跳过 ShowBoardState()
    /// 导致 defaultMerchantBoardButtons（左刷新 + 右退出/继续按钮）永久缺失的原生缺陷。
    /// </summary>
    private static void UpperAreaProcessEncounterStatePostfix(TransitionInComponent __instance, ref Task __result)
    {
        if (!IsUnityObjectAlive(__instance)) return;
        if (__result == null || __result.IsCompleted)
        {
            TryRecoverMissingEncounterButtonsAfterProcess(__instance, "ProcessEncounterState:Sync");
            return;
        }
        __result = WrapProcessEncounterStateButtonsAsync(__result, __instance);
    }

    private static async Task WrapProcessEncounterStateButtonsAsync(Task inner, TransitionInComponent ti)
    {
        await inner;
        TryRecoverMissingEncounterButtonsAfterProcess(ti, "ProcessEncounterState:Async");
    }

    private static bool IsSequenceModelInProcessor(NodeSequenceDataModel target)
    {
        if (target == null) return false;
        var models = Data.SequenceProcessor?.NodeSequenceDataModels;
        if (models == null) return false;
        foreach (var m in models)
        {
            if (ReferenceEquals(m, target))
                return true;
        }
        return false;
    }

    private static void TryRecoverMissingEncounterButtonsAfterProcess(TransitionInComponent ti, string reason)
    {
        try
        {
            if (!IsUnityObjectAlive(ti) || Data.Run == null) return;
            if (Data.CurrentState?.StateName != ERunState.Encounter || AppState.CurrentState is not EncounterState)
                return;
            if (Data.IsStorageOpen || ClientLifecycleTruth.IsNewDayTransitionActiveOrPending() || !Data.CanWeDisplaySequenceNodes)
                return;
            if (EncounterPickerMapController.IsExiting)
                return;

            var pickerModel = _tiEncounterPickerModelField?.GetValue(ti) as NodeSequenceDataModel;
            if (IsSequenceModelInProcessor(pickerModel))
            {
                return;
            }

            var bm = Singleton<BoardManager>.Instance;
            if (!IsUnityObjectAlive(bm) || !bm.IsInitialized || bm.IsBoardStatePresentationLoading)
                return;
            var merchantButtons = _bmDefaultMerchantButtonsField?.GetValue(bm);
            if (bm.ShouldLoadBoardStatePresentation())
            {
                // B031-A：BossRush / 开局礼物 / 升级技能三选一等自定义呈现若携带可用刷新次数（如 0 金币刷新），
                // 官方 DetermineBoardStatePresentation 会误隐藏 RerollButton，此处仅精准恢复刷新按钮（绝不误显退出按钮）。
                TryRecoverMissingRerollOnlyButton(merchantButtons, reason);
                return;
            }

            bool stalePres = bm.IsBoardStatePresentationLoaded();
            // B031-A 链路收口：当 CanExit == false（如升级/开局技能三选一）时，退出按钮本应隐藏，
            // 绝不可因 Exit 未激活而误判 buttonsMissing 进而强拉 ShowBoardState() 误显退出按钮，仅守护 RerollButton。
            if (!stalePres && IsCurrentStateCanExitFalse())
            {
                TryRecoverMissingRerollOnlyButton(merchantButtons, reason);
                return;
            }
            bool buttonsMissing = !IsBoardButtonsManagerBothButtonsActive(merchantButtons);
            if (!stalePres && !buttonsMissing)
                return;

            float now = Time.unscaledTime;
            if (now - _uafLastEncounterButtonsRecoverUnscaled < 0.8f)
                return;
            _uafLastEncounterButtonsRecoverUnscaled = now;

            if (_uafTiShowBoardStateMethod != null)
            {
                _ = _uafTiShowBoardStateMethod.Invoke(ti, null);
                int cnt = Interlocked.Increment(ref _uafEncounterButtonsRecoveredCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R10a] 普通 Encounter 态检测到缺失商店按钮/残留呈现，已补调 ShowBoardState() 恢复刷新与继续按钮 " +
                    $"(reason={reason}, stalePres={stalePres}, buttonsMissing={buttonsMissing}, enc={Data.CurrentEncounterId}, total={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][R10a] TryRecoverMissingEncounterButtonsAfterProcess({reason}) 异常: {ex.Message}");
        }
    }

    /// <summary>
    /// R10b（B022）：Layer 4 稳态自愈 — 若普通 Encounter（无自定义 BoardStatePresentation 且 EncounterPicker 已退场）
    /// 持续 >= 1.2s 仍缺失 defaultMerchantBoardButtons（左刷新 / 右退出按钮），自动通过官方 ShowBoardState() 或 ShowButtons() 恢复。
    /// </summary>
    private static void MonitorAndHealMissingEncounterButtons(
        BoardManager bm,
        ERunState dataStateName,
        AppState curAppState,
        bool stateDesync,
        float now)
    {
        try
        {
            if (stateDesync
                || dataStateName != ERunState.Encounter
                || curAppState is not EncounterState
                || bm.IsBoardStatePresentationLoading
                || EncounterPickerMapController.IsExiting
                || HasAnyTrackedActivePickerVfx())
            {
                _uafMissingEncounterButtonsSince = -1f;
                return;
            }

            if (Data.IsStorageOpen || ClientLifecycleTruth.IsNewDayTransitionActiveOrPending() || !Data.CanWeDisplaySequenceNodes)
            {
                _uafMissingEncounterButtonsSince = -1f;
                return;
            }

            if (Data.TransitionIn is TransitionInComponent tiCheck && IsUnityObjectAlive(tiCheck))
            {
                var pickerModel = _tiEncounterPickerModelField?.GetValue(tiCheck) as NodeSequenceDataModel;
                if (IsSequenceModelInProcessor(pickerModel))
                {
                    _uafMissingEncounterButtonsSince = -1f;
                    return;
                }
            }

            var merchantButtons = _bmDefaultMerchantButtonsField?.GetValue(bm);
            if (bm.ShouldLoadBoardStatePresentation())
            {
                // B031-A：自定义呈现（如海克斯/开局技能三选一）期间在确认非背包/非过场/非选卡队列后守护可用刷新按钮
                TryRecoverMissingRerollOnlyButton(merchantButtons, "Layer4.Presentation");
                _uafMissingEncounterButtonsSince = -1f;
                return;
            }

            bool stalePres = bm.IsBoardStatePresentationLoaded();
            if (!stalePres && IsCurrentStateCanExitFalse())
            {
                TryRecoverMissingRerollOnlyButton(merchantButtons, "Layer4.NoExit");
                _uafMissingEncounterButtonsSince = -1f;
                return;
            }
            bool buttonsMissing = !IsBoardButtonsManagerBothButtonsActive(merchantButtons);
            if (!stalePres && !buttonsMissing)
            {
                _uafMissingEncounterButtonsSince = -1f;
                return;
            }

            if (_uafMissingEncounterButtonsSince < 0f)
            {
                _uafMissingEncounterButtonsSince = now;
                return;
            }

            if (now - _uafMissingEncounterButtonsSince < UafMissingEncounterButtonsGraceSec)
                return;
            if (now - _uafLastEncounterButtonsRecoverUnscaled < 1.5f)
                return;

            _uafLastEncounterButtonsRecoverUnscaled = now;
            _uafMissingEncounterButtonsSince = now;

            if (stalePres && Data.TransitionIn is TransitionInComponent ti && IsUnityObjectAlive(ti) && _uafTiShowBoardStateMethod != null)
            {
                _ = _uafTiShowBoardStateMethod.Invoke(ti, null);
            }
            else if (IsUnityObjectAlive(merchantButtons))
            {
                HideDefaultCombatButtonsSafely(bm);
                _bbmShowButtonsMethod ??= merchantButtons.GetType().GetMethod("ShowButtons", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _bbmShowButtonsMethod?.Invoke(merchantButtons, null);
            }
            else if (Data.TransitionIn is TransitionInComponent tiFallback && IsUnityObjectAlive(tiFallback) && _uafTiShowBoardStateMethod != null)
            {
                _ = _uafTiShowBoardStateMethod.Invoke(tiFallback, null);
            }

            int cnt = Interlocked.Increment(ref _uafEncounterButtonsRecoveredCount);
            ClientLifecycleTruth.RecordFlightEvent(
                "ENCOUNTER_BUTTONS_HEAL",
                $"r10b stalePres={stalePres} buttonsMissing={buttonsMissing} enc={Data.CurrentEncounterId} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][R10b] Layer 4 稳态自愈：Encounter 态缺失刷新/继续按钮已持续 {UafMissingEncounterButtonsGraceSec:0.0}s，已自动恢复 " +
                $"(stalePres={stalePres}, buttonsMissing={buttonsMissing}, enc={Data.CurrentEncounterId}, total={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R10b] MonitorAndHealMissingEncounterButtons 异常: " + ex.Message);
        }
    }

    /// <summary>
    /// B031-A：当 Encounter 态带有可用刷新次数（RerollsRemaining &gt; 0 且 RerollCost 有值），
    /// 但 defaultMerchantBoardButtons.Reroll 被隐藏时，仅恢复刷新按钮（不动 ExitButton，严格尊重 CanExit=false）。
    /// </summary>
    private static bool IsCurrentStateCanExitFalse() => ClientLifecycleTruth.IsCurrentStateCanExitFalse();

    private static void TryRecoverMissingRerollOnlyButton(object merchantButtons, string reason)
    {
        try
        {
            if (Data.IsStorageOpen || ClientLifecycleTruth.IsNewDayTransitionActiveOrPending() || !Data.CanWeDisplaySequenceNodes) return;
            var curState = Data.CurrentState;
            if (curState == null || curState.StateName != ERunState.Encounter) return;
            if (!curState.RerollsRemaining.HasValue || curState.RerollsRemaining.Value == 0) return;
            if (!curState.RerollCost.HasValue) return;
            if (!IsUnityObjectAlive(merchantButtons)) return;

            var bbmType = merchantButtons.GetType();
            var rerollObj = bbmType.GetProperty("Reroll", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(merchantButtons)
                ?? bbmType.GetField("rerollButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(merchantButtons);
            if (rerollObj is not Component rerollComp || !IsUnityObjectAlive(rerollComp)) return;
            if (rerollComp.gameObject.activeInHierarchy) return;

            float now = Time.unscaledTime;
            if (now - _uafLastEncounterButtonsRecoverUnscaled < 0.8f) return;
            _uafLastEncounterButtonsRecoverUnscaled = now;

            bbmType.GetMethod("ToggleRerollButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(merchantButtons, new object[] { true });
            bbmType.GetMethod("EnableRerollButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(merchantButtons, new object[] { true });
            if (!rerollComp.gameObject.activeSelf) rerollComp.gameObject.SetActive(true);
            rerollObj.GetType().GetMethod("Show", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null)?.Invoke(rerollObj, null);
            int cnt = Interlocked.Increment(ref _uafEncounterButtonsRecoveredCount);
            ClientLifecycleTruth.RecordFlightEvent("ENCOUNTER_BUTTONS_HEAL", $"rerollOnly reason={reason} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][B031-A] Encounter 态存在可用刷新次数 (left={curState.RerollsRemaining}, cost={curState.RerollCost}) 但 RerollButton 隐藏，已精准恢复刷新按钮 (reason={reason}, total={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][B031-A] TryRecoverMissingRerollOnlyButton({reason}) 异常: {ex.Message}");
        }
    }

    /// <summary>
    /// R9a：为原版缺少 try/finally 的 BoardManager.LoadBoardStatePresentation() 挂载同步/异步 Finalizer，
    /// 一旦出现异常或取消，立刻复位 IsBoardStatePresentationLoading = false 杜绝永久锁死交互与 Layer 4。
    /// </summary>
    private static Exception UpperAreaLoadBoardStatePresentationFinalizer(BoardManager __instance, Exception __exception, ref Task __result)
    {
        if (__exception != null)
        {
            ResetBoardStatePresentationLoadingSafe(__instance, "SyncException:" + __exception.GetType().Name);
            return __exception;
        }
        if (__result == null) return null;
        if (__result.IsCompleted)
        {
            if (__result.IsFaulted || __result.IsCanceled)
            {
                ResetBoardStatePresentationLoadingSafe(__instance, __result.IsCanceled ? "SyncCanceled" : "SyncFault");
            }
            return null;
        }
        __result = WrapSafeLoadBoardStatePresentationTask(__result, __instance);
        return null;
    }

    private static async Task WrapSafeLoadBoardStatePresentationTask(Task inner, BoardManager bm)
    {
        try
        {
            await inner;
        }
        catch (OperationCanceledException)
        {
            ResetBoardStatePresentationLoadingSafe(bm, "AsyncCanceled");
            throw;
        }
        catch (Exception ex)
        {
            ResetBoardStatePresentationLoadingSafe(bm, "AsyncFault:" + ex.GetType().Name);
            throw;
        }
    }

    private static void ResetBoardStatePresentationLoadingSafe(BoardManager bm, string reason)
    {
        if (!IsUnityObjectAlive(bm)) return;
        try
        {
            if (bm.IsBoardStatePresentationLoading && _uafBmSetBoardStatePresLoadingMethod != null)
            {
                _uafBmSetBoardStatePresLoadingMethod.Invoke(bm, new object[] { false });
                int cnt = Interlocked.Increment(ref _uafOuterLockRecoveredCount);
                ClientLifecycleTruth.RecordFlightEvent("OUTER_ENTRY_LOCK_HEAL", $"presLoading reason={reason} count={cnt}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R9a] 已兜底复位 IsBoardStatePresentationLoading=false (reason={reason}, total={cnt})");
            }
        }
        catch { }
    }

    private static bool AnimatorHasIntParamSafe(Animator anim, int nameHash)
    {
        if (anim == null || anim.runtimeAnimatorController == null) return false;
        try
        {
            var parameters = anim.parameters;
            if (parameters == null) return false;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].nameHash == nameHash && parameters[i].type == AnimatorControllerParameterType.Int)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsCarpetAnimatorAlreadyAtTargetSockets(
        CarpetController carpet,
        out int curL,
        out int curR,
        out int desL,
        out int desR)
    {
        curL = -1;
        curR = -1;
        desL = -1;
        desR = -1;
        if (!IsUnityObjectAlive(carpet) || !carpet.gameObject.activeInHierarchy)
            return false;
        var anim = carpet.CarpetAnimator;
        if (anim == null || !anim.isActiveAndEnabled)
            return false;
        if (!AnimatorHasIntParamSafe(anim, _uafCarpetTargetLHash) || !AnimatorHasIntParamSafe(anim, _uafCarpetTargetRHash))
            return false;

        try
        {
            var run = Data.Run;
            var owner = carpet.CombatantOwnerId == ECombatantId.Player ? run?.Player : run?.Opponent;
            var container = owner?.Hand?.Container;
            if (container == null)
                return false;

            int socketCount = BazaarGameClient.Domain.Models.Player.SocketCount;
            int half = socketCount / 2;
            int leftOpen = 0;
            int rightOpen = 0;
            for (int i = 0; i < socketCount; i++)
            {
                if (!container.IsSocketLocked(i))
                {
                    if (i < half) leftOpen++;
                    else rightOpen++;
                }
            }

            curL = anim.GetInteger(_uafCarpetTargetLHash);
            curR = anim.GetInteger(_uafCarpetTargetRHash);
            desL = leftOpen;
            desR = rightOpen;
            return curL == desL && curR == desR;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCarpetAnimatorTransitioning(CarpetController carpet)
    {
        var anim = IsUnityObjectAlive(carpet) ? carpet.CarpetAnimator : null;
        if (anim == null || !anim.isActiveAndEnabled) return false;
        try
        {
            int layers = anim.layerCount;
            if (layers > 1 && anim.IsInTransition(1)) return true;
            if (layers > 2 && anim.IsInTransition(2)) return true;
        }
        catch { }
        return false;
    }

    private static void UpperAreaRevealCarpetPrefix(BoardManager __instance, CarpetController carpetToReveal)
    {
        _uafRevealCarpetLastTarget = carpetToReveal;
        _uafRevealCarpetWasSameState = IsCarpetAnimatorAlreadyAtTargetSockets(
            carpetToReveal,
            out _,
            out _,
            out _,
            out _);
    }

    /// <summary>
    /// R9b + B145：为原版缺少 try/finally 的 BoardManager.RevealCarpet() 挂载同步/异步 Finalizer，
    /// 异常/取消时自动调用 ResetCarpetRoll() 复位 _isUnrolling = false；
    /// 同时在 PVE/商店遗留同态 TargetState_L/R（如 5/5）导致 PVP RevealCarpet 永不触发 CarpetUnrolledAnimEvent 时快速安全直通，彻底消除 10s 卡顿。
    /// </summary>
    private static Exception UpperAreaRevealCarpetFinalizer(
        BoardManager __instance,
        CarpetController carpetToReveal,
        Exception __exception,
        ref Task __result)
    {
        var targetCarpet = carpetToReveal ?? _uafRevealCarpetLastTarget;
        bool wasSameState = _uafRevealCarpetWasSameState && ReferenceEquals(_uafRevealCarpetLastTarget, targetCarpet);
        _uafRevealCarpetWasSameState = false;
        _uafRevealCarpetLastTarget = null;

        if (__exception != null)
        {
            ResetCarpetUnrollingSafe(__instance, "SyncException:" + __exception.GetType().Name);
            return __exception;
        }
        if (__result == null) return null;
        if (__result.IsCompleted)
        {
            if (__result.IsFaulted || __result.IsCanceled)
            {
                ResetCarpetUnrollingSafe(__instance, __result.IsCanceled ? "SyncCanceled" : "SyncFault");
            }
            return null;
        }
        __result = WrapSafeRevealCarpetTask(__result, __instance, targetCarpet, wasSameState);
        return null;
    }

    private static async Task WrapSafeRevealCarpetTask(Task inner, BoardManager bm, CarpetController carpet, bool wasAlreadySameState)
    {
        _ = EnsureCarpetUnrolledNoTimeoutAsync(bm, carpet, inner, wasAlreadySameState);
        try
        {
            await inner;
        }
        catch (OperationCanceledException)
        {
            ResetCarpetUnrollingSafe(bm, "AsyncCanceled");
            throw;
        }
        catch (Exception ex)
        {
            ResetCarpetUnrollingSafe(bm, "AsyncFault:" + ex.GetType().Name);
            throw;
        }
    }

    private static async Task EnsureCarpetUnrolledNoTimeoutAsync(
        BoardManager bm,
        CarpetController carpet,
        Task revealTask,
        bool wasAlreadySameState)
    {
        try
        {
            float startUnscaled = Time.unscaledTime;
            await Task.Delay(120);
            while (!revealTask.IsCompleted)
            {
                if (!IsUnityObjectAlive(bm) || !bm.IsCarpetUnrolling)
                    return;
                if (!IsUnityObjectAlive(carpet))
                {
                    ResetCarpetUnrollingSafe(bm, "CarpetDestroyedDuringReveal");
                    return;
                }

                float elapsed = Time.unscaledTime - startUnscaled;
                if (carpet.isActiveAndEnabled)
                {
                    bool nowSameState = IsCarpetAnimatorAlreadyAtTargetSockets(
                        carpet,
                        out int curL,
                        out int curR,
                        out int desL,
                        out int desR);
                    // 遵守“尽量少碰原版”铁律：非同态分支等待至 1.50s 之后再介入，让原版展地毯动画在自然尾帧自行回调 CarpetUnrolledAnimEvent()，
                    // 仅在真正同态或原版动画事件确实丢失/超时卡死时触发 R9b 兜底自愈。
                    bool shouldFastComplete =
                        (wasAlreadySameState && elapsed >= 0.12f)
                        || (nowSameState && elapsed >= 1.50f && !IsCarpetAnimatorTransitioning(carpet))
                        || elapsed >= 2.50f;
                    if (shouldFastComplete)
                    {
                        try { carpet.CarpetUnrolledAnimEvent(); } catch { }
                        int cnt = Interlocked.Increment(ref _uafSameStateCarpetUnrollFastPathCount);
                        ClientLifecycleTruth.RecordFlightEvent(
                            "R9B_CARPET_UNROLL_FASTPATH",
                            $"wasSame={wasAlreadySameState} nowSame={nowSameState} L={curL}/{desL} R={curR}/{desR} t={elapsed:0.00}s");
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"[UpperAreaRootFix][R9b][B145] RevealCarpet 同态/动画事件缺失安全直通，已免除 10s 超时卡顿 " +
                            $"(wasSame={wasAlreadySameState}, nowSame={nowSameState}, L={curL}/{desL}, R={curR}/{desR}, elapsed={elapsed:0.00}s, count={cnt})");
                        return;
                    }
                }
                else if (elapsed >= 2.5f)
                {
                    return;
                }

                await Task.Delay(80);
            }
        }
        catch { }
    }

    /// <summary>
    /// B145：非战斗态幂等清理滞留的对手场地/藏品（<c>BoardManager.TryClearOpponentCollectables()</c>）。
    /// </summary>
    private static bool TryClearOpponentCollectablesSafe(BoardManager bm, bool alsoHideOpponentCarpet, string reason)
    {
        if (!IsUnityObjectAlive(bm)) return false;
        try
        {
            var appState = AppState.CurrentState;
            if (appState != null && (appState.IsCombatState() || appState is ReplayState))
                return false;
            if (_sotIsInTransitionProp?.GetValue(null) is bool inPvpTrans && inPvpTrans)
                return false;
            var nd = Data.NewDayTransitionController;
            if (IsUnityObjectAlive(nd) && nd.IsActive)
                return false;

            var oppCol = _uafBmOpponentCollectablesField?.GetValue(bm);
            if (oppCol == null)
                return false;

            if (alsoHideOpponentCarpet)
            {
                try { bm.HideOpponentCarpet(); } catch { }
            }
            bm.TryClearOpponentCollectables();
            ClientLifecycleTruth.RecordFlightEvent("B145_CLEAR_OPP_COLLECTABLES", $"reason={reason}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][B145] 检测到非战斗态对手场地/藏品滞留，已幂等触发 TryClearOpponentCollectables() (reason={reason})");
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][B145] TryClearOpponentCollectablesSafe({reason}) 异常: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// B145 / L3-1 死人开关脱困执行器：
    /// 当 <c>HasPendingDayChanged == true</c> 但因 <c>toutProc=1</c> / <c>WaitForExperience</c> / <c>CardsPendingRemoval</c> 互锁超过 2.2s 未进入播放态时，
    /// 优先释放经验条、驱逐僵尸经验序列与待删卡（放行原版 <c>ClearBoardTriggerComponent.Show() -&gt; PlayNewDay() -&gt; TryClearOpponentCollectables()</c>）；
    /// 若超过 3.4s 仍未恢复或无经验/待删卡阻挡，则直接解封 TransitionOut/VisualSequenceGate 并幂等清理对手场地，杜绝跨天卡死与对手场地拖入次日。
    /// </summary>
    private static void MonitorAndHealStuckPendingNewDayOnMain(
        BoardManager bm,
        ERunState dataStateName,
        float now,
        bool hasPreNewDayBlocker,
        double pendingElapsedSec)
    {
        if (now - _uafLastNewDayDeadlockHealUnscaled < 1.5f)
            return;
        _uafLastNewDayDeadlockHealUnscaled = now;

        try
        {
            var actions = new StringBuilder(128);
            bool xpSynced = ClientLifecycleTruth.TrySyncStaleExperienceBarIfIdle("B145.NewDayDeadlock", forceUpdateUi: true);
            if (xpSynced) actions.Append("SyncXpBar;");

            bool purgedExpModel = false;
            if (Data.TransitionOut is TransitionOutComponent ndTout && IsUnityObjectAlive(ndTout))
            {
                if (_uafToExperienceModelField?.GetValue(ndTout) is NodeSequenceDataModel expModel
                    && IsSequenceModelInProcessor(expModel))
                {
                    ForcePurgeSequenceModelFromProcessor(expModel);
                    purgedExpModel = true;
                    actions.Append("PurgeExpSeq;");
                }
            }

            int drainedCards = 0;
            if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval())
            {
                if (Data.TransitionIn is TransitionInComponent ndTi && IsUnityObjectAlive(ndTi))
                {
                    PurgePendingRemovalZombieNodeOnMain(ndTi, "B145.NewDayDeadlock");
                }
                drainedCards = DrainStaleCardsPendingRemovalOnMain("B145.NewDayDeadlock");
                if (drainedCards > 0) actions.Append($"DrainPendingRem({drainedCards});");
            }

            bool needHardRelease = pendingElapsedSec >= 3.4 || (!xpSynced && !purgedExpModel && drainedCards == 0);
            if (needHardRelease)
            {
                if (Data.TransitionOut is TransitionOutComponent tout && IsUnityObjectAlive(tout))
                {
                    if (_uafToClearBoardModelField?.GetValue(tout) is NodeSequenceDataModel cbModel
                        && IsSequenceModelInProcessor(cbModel))
                    {
                        ForcePurgeSequenceModelFromProcessor(cbModel);
                        actions.Append("PurgeClearBoardSeq;");
                    }
                    if (tout.IsProcessing)
                    {
                        try { if (Data.VisualSequenceGate is VisualSequenceGate concreteGate) concreteGate.UnregisterActivator(tout); } catch { }
                        try { _uafToIsProcessingSetter?.Invoke(tout, new object[] { false }); } catch { }
                        actions.Append("UnstickTransitionOut;");
                    }
                }
                try
                {
                    if (Data.VisualSequenceGate != null
                        && _lsuGateActivatorsField?.GetValue(Data.VisualSequenceGate) is IList acts
                        && acts.Count > 0)
                    {
                        acts.Clear();
                        actions.Append("ClearGate;");
                    }
                }
                catch { }

                if (dataStateName != ERunState.LevelUp)
                {
                    if (TryClearOpponentCollectablesSafe(bm, alsoHideOpponentCarpet: true, reason: "B145.NewDayDeadlock"))
                    {
                        actions.Append("ClearOppCollectables;");
                    }

                    // 若已持续 >= 4.5s 处于 Choice 态且无动画播放，清掉孤儿 _cachedRunDayChanged 防止永久脏标志
                    if (pendingElapsedSec >= 4.5
                        && dataStateName is ERunState.Choice or ERunState.TournamentPvpChoice
                        && Data.NewDayTransitionController is NewDayTransitionController ndCtrl
                        && IsUnityObjectAlive(ndCtrl)
                        && !ndCtrl.IsActive
                        && ndCtrl.HasPendingDayChanged)
                    {
                        try { _uafNdCachedRunDayChangedField?.SetValue(ndCtrl, null); } catch { }
                        ClientLifecycleTruth.ResetPendingDayChangedGateClock();
                        actions.Append("ClearOrphanPendingDay;");
                    }
                }
            }

            if (actions.Length > 0)
            {
                int cnt = Interlocked.Increment(ref _uafNewDayDeadlockHealedCount);
                ClientLifecycleTruth.RecordFlightEvent(
                    "B145_NEWDAY_DEADLOCK_HEALED",
                    $"state={dataStateName} blocker={hasPreNewDayBlocker} t={pendingElapsedSec:0.0}s actions={actions} cnt={cnt}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][B145] 跨天 HasPendingDayChanged 死人开关脱困已触发 " +
                    $"(state={dataStateName}, blocker={hasPreNewDayBlocker}, elapsed={pendingElapsedSec:0.0}s, actions={actions}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][B145] MonitorAndHealStuckPendingNewDayOnMain 异常: " + ex.Message);
        }
    }

    private static void ResetCarpetUnrollingSafe(BoardManager bm, string reason)
    {
        if (!IsUnityObjectAlive(bm)) return;
        try
        {
            if (bm.IsCarpetUnrolling)
            {
                if (_uafBmResetCarpetRollMethod != null)
                {
                    _uafBmResetCarpetRollMethod.Invoke(bm, null);
                }
                else
                {
                    _uafBmIsUnrollingField?.SetValue(bm, false);
                }
                int cnt = Interlocked.Increment(ref _uafOuterLockRecoveredCount);
                ClientLifecycleTruth.RecordFlightEvent("OUTER_ENTRY_LOCK_HEAL", $"carpetUnrolling reason={reason} count={cnt}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R9b] 已兜底复位 IsCarpetUnrolling=false (reason={reason}, total={cnt})");
            }
        }
        catch { }
    }

    /// <summary>
    /// R9c：监控并解封会永久阻止 Layer 4 进入的 5 类外围锁：
    /// 1) 假 AppState.IsWaitingForServerResponse（无在途 Cmd 且无排队包持续 >= 6s）；
    /// 2) Layer 1 串行队列泵无推进卡死（>= 12s）；
    /// 3) AppState.SimHandlersProcessing 卡死（无在途 Cmd 持续 >= 12s）；
    /// 4) IsBoardStatePresentationLoading 卡死（非新日过场持续 >= 12s）；
    /// 5) IsCarpetUnrolling 卡死（非新日过场持续 >= 12s）。
    /// </summary>
    private static void MonitorAndHealStuckOuterEntryLocks(BoardManager bm, float now)
    {
        if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending() || IsStartupAppState(AppState.CurrentState))
        {
            ResetOuterLockWatchdogTimers();
            return;
        }

        bool cmdBusy = IsCmdProcessingSafe();

        // 1. Layer 1 串行泵超时卡滞自愈（>= 12s 无任何队列推进）
        if (_uafPumpActive && _uafPumpLastProgressUnscaled > 0f && (now - _uafPumpLastProgressUnscaled) >= UafOuterLockHardTimeoutSec)
        {
            _uafPumpActive = false;
            _uafActiveSimTask = null;
            _uafActiveStateTask = null;
            _uafPumpLastProgressUnscaled = -1f;
            int cnt = Interlocked.Increment(ref _uafOuterLockRecoveredCount);
            ClientLifecycleTruth.RecordFlightEvent("OUTER_ENTRY_LOCK_HEAL", $"pumpStuck queueLen={_uafMsgQueue.Count} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][R9c] Layer 1 串行消息泵超过 {UafOuterLockHardTimeoutSec:0.0}s 无推进，已强制解封 (queueLen={_uafMsgQueue.Count}, total={cnt})");
            if (_uafMsgQueue.Count > 0 && Data.Run != null)
            {
                _ = PumpSerializedNetMessagesAsync(Volatile.Read(ref _uafQueueRunGen));
            }
        }

        // 2. 孤儿 AppState.IsWaitingForServerResponse（无真实在途 HTTP Cmd 且串行队列空闲 >= 6s）
        if (AppState.IsWaitingForServerResponse && !cmdBusy && !IsSerializedNetMessageQueueBusy)
        {
            if (_uafWaitingServerOrphanObservedSince < 0f)
            {
                _uafWaitingServerOrphanObservedSince = now;
            }
            else if ((now - _uafWaitingServerOrphanObservedSince) >= UafWaitingServerOrphanTimeoutSec)
            {
                AppState.IsWaitingForServerResponse = false;
                _uafRaisedWaitingForServer = false;
                _uafWaitingServerOrphanObservedSince = -1f;
                int cnt = Interlocked.Increment(ref _uafOuterLockRecoveredCount);
                ClientLifecycleTruth.RecordFlightEvent("OUTER_ENTRY_LOCK_HEAL", $"waitingForServerOrphan timeout={UafWaitingServerOrphanTimeoutSec:0.0}s count={cnt}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R9c] 检测到孤儿 IsWaitingForServerResponse=true（无在途 Cmd）超过 {UafWaitingServerOrphanTimeoutSec:0.0}s，已安全复位 (total={cnt})");
            }
        }
        else
        {
            _uafWaitingServerOrphanObservedSince = -1f;
        }

        // 3. AppState.SimHandlersProcessing 超过原版全部 10s WaitUntil 极限仍未释放（>= 12s 且无在途 Cmd）
        if (AppState.SimHandlersProcessing && !cmdBusy)
        {
            if (_uafSimHandlerStuckObservedSince < 0f)
            {
                _uafSimHandlerStuckObservedSince = now;
            }
            else if ((now - _uafSimHandlerStuckObservedSince) >= UafOuterLockHardTimeoutSec)
            {
                bool clearedAny = false;
                try
                {
                    var gsh = _uafAppStateGameSimHandlerField?.GetValue(null);
                    if (gsh != null && _uafGameSimHandlerSetProcMethod != null)
                    {
                        _uafGameSimHandlerSetProcMethod.Invoke(gsh, new object[] { false });
                        clearedAny = true;
                    }
                    var gsth = _uafAppStateGameStateHandlerField?.GetValue(null);
                    if (gsth != null)
                    {
                        if (_uafGameStateHandlerSetProcMethod != null)
                        {
                            _uafGameStateHandlerSetProcMethod.Invoke(gsth, new object[] { false });
                            clearedAny = true;
                        }
                        if (_uafGameStateHandlerPrivateProcField != null)
                        {
                            _uafGameStateHandlerPrivateProcField.SetValue(gsth, false);
                            clearedAny = true;
                        }
                    }
                }
                catch { }
                _uafActiveSimTask = null;
                _uafActiveStateTask = null;
                _uafSimHandlerStuckObservedSince = -1f;
                if (clearedAny)
                {
                    _uafRespawnAttemptsByKey.Clear();
                    int cnt = Interlocked.Increment(ref _uafOuterLockRecoveredCount);
                    ClientLifecycleTruth.RecordFlightEvent("OUTER_ENTRY_LOCK_HEAL", $"simHandlersProcessing timeout={UafOuterLockHardTimeoutSec:0.0}s count={cnt}");
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[UpperAreaRootFix][R9c] 检测到 SimHandlersProcessing 持续超过 {UafOuterLockHardTimeoutSec:0.0}s 未释放，已安全解封恢复交互与自愈 (total={cnt})");
                }
            }
        }
        else
        {
            _uafSimHandlerStuckObservedSince = -1f;
        }

        // 4. IsBoardStatePresentationLoading 持续超过 12s
        if (bm.IsBoardStatePresentationLoading)
        {
            if (_uafPresLoadingObservedSince < 0f)
            {
                _uafPresLoadingObservedSince = now;
            }
            else if ((now - _uafPresLoadingObservedSince) >= UafOuterLockHardTimeoutSec)
            {
                _uafPresLoadingObservedSince = -1f;
                ResetBoardStatePresentationLoadingSafe(bm, "Watchdog12s");
            }
        }
        else
        {
            _uafPresLoadingObservedSince = -1f;
        }

        // 5. IsCarpetUnrolling 持续超过 12s
        if (bm.IsCarpetUnrolling)
        {
            if (_uafCarpetUnrollingObservedSince < 0f)
            {
                _uafCarpetUnrollingObservedSince = now;
            }
            else if ((now - _uafCarpetUnrollingObservedSince) >= UafOuterLockHardTimeoutSec)
            {
                _uafCarpetUnrollingObservedSince = -1f;
                ResetCarpetUnrollingSafe(bm, "Watchdog12s");
            }
        }
        else
        {
            _uafCarpetUnrollingObservedSince = -1f;
        }
    }

    /// <summary>供 GameInspector (/inspect) 输出全部上半区实时锁状态，彻底消灭 -nolog 模式下的黑盒排查。</summary>
    internal static Dictionary<string, object> GetUpperAreaLockSnapshot()
    {
        var bm = GameInspector.GetBoardManagerCached() as BoardManager;
        bool bmAlive = IsUnityObjectAlive(bm);
        return new Dictionary<string, object>
        {
            ["waitingForServer"] = SafeReadBool(() => AppState.IsWaitingForServerResponse),
            ["cmdProcessing"] = IsCmdProcessingSafe(),
            ["simHandlersProcessing"] = SafeReadBool(() => AppState.SimHandlersProcessing),
            ["serializedQueueBusy"] = IsSerializedNetMessageQueueBusy,
            ["serializedQueueLen"] = _uafMsgQueue.Count,
            ["canDisplaySequenceNodes"] = SafeReadBool(() => Data.CanWeDisplaySequenceNodes),
            ["hasCardsPendingRemoval"] = SafeReadBool(() => Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval()),
            ["pendingRemovalCount"] = SafeReadInt(() => Data.CardRemoval?.CardsPendingRemoval?.Count ?? 0),
            ["transitionInProcessing"] = SafeReadBool(() => Data.TransitionIn != null && Data.TransitionIn.IsProcessing),
            ["transitionOutProcessing"] = SafeReadBool(() => Data.TransitionOut != null && Data.TransitionOut.IsProcessing),
            ["pickerExiting"] = SafeReadBool(() => EncounterPickerMapController.IsExiting),
            ["pickerAnimComplete"] = SafeReadBool(() => EncounterPickerMapController.PickerAnimationComplete),
            ["boardBusy"] = bmAlive && IsBoardManagerBusy(bm),
            ["boardStatePresLoading"] = bmAlive && SafeReadBool(() => bm.IsBoardStatePresentationLoading),
            ["carpetUnrolling"] = bmAlive && SafeReadBool(() => bm.IsCarpetUnrolling),
            ["respawnInFlight"] = _uafRespawnInFlight,
            ["newDayTransitionActive"] = ClientLifecycleTruth.IsNewDayTransitionActiveOrPending(),
        };
    }

    private static bool SafeReadBool(Func<bool> getter)
    {
        try { return getter(); } catch { return false; }
    }

    private static int SafeReadInt(Func<int> getter)
    {
        try { return getter(); } catch { return 0; }
    }

    /// <summary>
    /// 权威 diff：统计 Data.Entities 中所有应显示在上半区选卡/货架区的无主卡（严格过滤 Owner==null && TemplateId!=CurrentEncounterId && !PendingRemoval），
    /// 并收集缺失存活 CardController 的卡牌列表（双查字典键与 InstanceId，杜绝误判重复刷卡）。
    /// </summary>
    private static int CollectMissingUpperAreaCards(BoardManager bm, List<Card> missingOut)
    {
        missingOut.Clear();
        var entities = Data.Entities;
        var lookup = Data.CardAndSkillLookup;
        var ctrlDict = lookup?.CardControllerDictionary;
        if (entities == null || ctrlDict == null)
            return 0;

        Guid curEncGuid = Data.CurrentEncounterId ?? Guid.Empty;
        InstanceId curEncCtrlCardId = default;
        bool hasCurEncCtrlCardId = false;
        if (IsUnityObjectAlive(Data.CurrentEncounterController) && Data.CurrentEncounterController.CardData != null)
        {
            curEncCtrlCardId = Data.CurrentEncounterController.CardData.InstanceId;
            hasCurEncCtrlCardId = true;
        }

        _uafAliveControllerCardIdsScratch.Clear();
        foreach (var kv in ctrlDict)
        {
            if (!IsUnityObjectAlive(kv.Value)) continue;
            if (kv.Key != null) _uafAliveControllerCardIdsScratch.Add(kv.Key.InstanceId);
            if (kv.Value.CardData != null) _uafAliveControllerCardIdsScratch.Add(kv.Value.CardData.InstanceId);
        }

        int expectedTotal = 0;
        ERunState curStateName = Data.CurrentState?.StateName ?? ERunState.Choice;
        bool inEncounterPortraitState = curStateName is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot;

        foreach (var kv in entities)
        {
            Card card = kv.Value;
            if (card == null || card.Owner != null)
                continue;
            if (curEncGuid != Guid.Empty && card.TemplateId == curEncGuid)
                continue;
            if (hasCurEncCtrlCardId && card.InstanceId == curEncCtrlCardId)
                continue;
            // 排除 Encounter/Pedestal/Loot 态位于 Socket_5 的顶栏立绘锚点遭遇卡，杜绝向中央货架误刷立绘卡
            if (inEncounterPortraitState
                && card.LeftSocketId == EContainerSocketId.Socket_5
                && card.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter)
                continue;
            if (IsCardPendingRemovalByCard(card))
                continue;

            expectedTotal++;

            bool hasAliveCtrl = (ctrlDict.TryGetValue(card, out var directCtrl) && IsUnityObjectAlive(directCtrl))
                || _uafAliveControllerCardIdsScratch.Contains(card.InstanceId);
            if (!hasAliveCtrl)
            {
                missingOut.Add(card);
            }
        }
        return expectedTotal;
    }

    private static bool TryCollectBrokenUpperAreaControllerSignature(
        BoardManager bm,
        ERunState dataStateName,
        float now,
        out string signature,
        out string summary)
    {
        signature = null;
        summary = null;
        var entities = Data.Entities;
        var ctrlDict = Data.CardAndSkillLookup?.CardControllerDictionary;
        if (entities == null || ctrlDict == null) return false;

        bool withinStashGrace = (HasLiveEncounterChoicesToStash(bm) || HasAnyActiveEncounterStashTimeline(bm))
            && _lsuLastToggleStorageRealtime > 0f
            && (now - _lsuLastToggleStorageRealtime) < ZombieStashLockTimeoutSec;

        Transform oppAnchor = null;
        bool oppAnchorActive = true;
        try
        {
            oppAnchor = bm.GetAnchor(AnchorSide.Opponent, AnchorType.Board);
            if (IsUnityObjectAlive(oppAnchor))
            {
                oppAnchorActive = oppAnchor.gameObject.activeInHierarchy;
            }
        }
        catch { }

        _uafBrokenVisSigScratch.Clear();
        int encCnt = 0, rewCnt = 0, sklCnt = 0, itmCnt = 0;
        uint unionMask = 0;

        foreach (var kv in ctrlDict)
        {
            CardController ctrl = kv.Value;
            if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController)
                continue;
            if (ctrl.boardSection != BazaarBoard.ESections.Opponent)
                continue;
            if (ctrl.IsPurchasedFromClick || IsCardControllerHasVisualProxySafe(ctrl))
                continue;
            var cardData = ctrl.CardData;
            if (cardData == null || !entities.ContainsKey(cardData.InstanceId) || IsCardPendingRemoval(ctrl))
                continue;

            uint reasons = 0;
            char kindChar = '\0';

            if (ctrl is EncounterController ec)
            {
                if (withinStashGrace || IsEncounterStashTimelineActivelyPlaying(ec.gameObject))
                    continue;

                if (!ec.gameObject.activeInHierarchy) reasons |= 0x01u;
                if (!ec.IsCardVisible) reasons |= 0x02u;
                if (ec.BoxCollider != null && !ec.BoxCollider.enabled) reasons |= 0x08u;
                if (ec.transform.parent == bm.transform
                    || ec.transform.parent == null
                    || !ec.transform.parent.gameObject.activeInHierarchy
                    || (ec.CardVisuals != null && (!ec.CardVisuals.activeSelf || IsVisualScaleCollapsed(ec.CardVisuals.transform.localScale))))
                {
                    reasons |= 0x80u;
                }
                if (reasons != 0)
                {
                    kindChar = 'E';
                    encCnt++;
                }
            }
            else if (ctrl is RewardController rc)
            {
                if (_w5RewardWasPurchasedField?.GetValue(rc) is bool pur && pur) continue;
                if (_w5RewardHideCompleteField?.GetValue(rc) is bool hid && hid) continue;
                // 与 EnsureRewardCardVisuallyRestored 对齐：父节点失活/空时无法单独唤醒，跳过避免 1.8s 死循环
                Transform rcParent = rc.transform.parent;
                if (rcParent == null || !rcParent.gameObject.activeInHierarchy) continue;

                bool revealDone = _w5RcRevealCompleteField?.GetValue(rc) is bool done && done;
                if (!rc.gameObject.activeInHierarchy) reasons |= 0x01u;
                if (!rc.IsCardVisible) reasons |= 0x02u;
                if (rc.BoxCollider != null && !rc.BoxCollider.enabled) reasons |= 0x08u;
                if (!revealDone) reasons |= 0x10u;
                if (IsVisualScaleCollapsed(rc.transform.localScale)) reasons |= 0x100u;
                if (reasons != 0)
                {
                    kindChar = 'R';
                    rewCnt++;
                }
            }
            else if (ctrl is SkillController sc)
            {
                if (sc.IsDragging || sc.IsLockedToSocket) continue;
                Transform scParent = sc.transform.parent;
                bool parentActive = scParent != null && scParent.gameObject.activeInHierarchy;
                if (!parentActive)
                {
                    // 与 EnsureSkillCardVisuallyRestored 对齐：仅当 opponentBoardAnchor 活跃且可解析权威卡槽时视为可恢复异常
                    if (!oppAnchorActive || !IsUnityObjectAlive(ResolveAuthoritativeSocketTransform(sc)))
                        continue;
                }

                bool revealDone = _w5SkillRevealCompleteField == null || (_w5SkillRevealCompleteField.GetValue(sc) is bool done && done);
                bool tokenInactive = sc.TokenAnchor != null && !sc.TokenAnchor.gameObject.activeInHierarchy;
                GameObject curFrame = _w5SkillCurrentFrameField?.GetValue(sc) as GameObject;
                bool frameInactive = curFrame != null && !curFrame.activeInHierarchy;

                if (!parentActive || !sc.gameObject.activeInHierarchy) reasons |= 0x01u;
                if (!sc.IsCardVisible) reasons |= 0x02u;
                if (sc.BoxCollider != null && !sc.BoxCollider.enabled) reasons |= 0x08u;
                if (!revealDone || tokenInactive || frameInactive) reasons |= 0x40u;
                if (IsVisualScaleCollapsed(sc.transform.localScale)) reasons |= 0x100u;
                if (reasons != 0)
                {
                    kindChar = 'S';
                    sklCnt++;
                }
            }
            else if (ctrl is ItemController ic)
            {
                // 显式收窄为 ItemController（过滤 SocketEffectController 等非四类对象），并与 EnsureItemCardVisuallyRestored 前置 1:1 对齐
                if (ic.IsDragging) continue;
                Transform icParent = ic.transform.parent;
                if (icParent == null || !icParent.gameObject.activeInHierarchy) continue;

                if (!ic.gameObject.activeInHierarchy) reasons |= 0x01u;
                if (!ic.IsCardVisible) reasons |= 0x02u;
                if (ic.BoxCollider != null && !ic.BoxCollider.enabled) reasons |= 0x08u;
                if (IsVisualScaleCollapsed(ic.transform.localScale)) reasons |= 0x100u;
                if (reasons != 0)
                {
                    kindChar = 'I';
                    itmCnt++;
                }
            }

            if (reasons != 0)
            {
                unionMask |= reasons;
                string idStr = cardData.InstanceId.Value ?? ctrl.GetInstanceID().ToString();
                _uafBrokenVisSigScratch.Add($"{kindChar}:{reasons:x}:{idStr}");
            }
        }

        if (_uafBrokenVisSigScratch.Count == 0)
            return false;

        _uafBrokenVisSigScratch.Sort(StringComparer.Ordinal);
        signature = $"{dataStateName}|{string.Join(";", _uafBrokenVisSigScratch)}";
        summary = $"broken={_uafBrokenVisSigScratch.Count}[e={encCnt},r={rewCnt},s={sklCnt},i={itmCnt},mask=0x{unionMask:x}]";
        return true;
    }

    private static void ExecuteUpperAreaTerminalSelfHeal(
        BoardManager bm,
        ERunState dataStateName,
        float now,
        bool stateDesync,
        bool transOutStuck,
        bool transInStuck,
        bool stashLockStuck,
        bool stuckNonChoicePicker,
        bool hasStuckReveal,
        bool hasBrokenExistingCard,
        string brokenVisSummary = null,
        bool brokenVisAllowLog = true)
    {
        var actions = new StringBuilder(128);

        // 1. 校对 AppState 与 Data.CurrentState 脱节
        if (stateDesync && (now - _uafLastStateDesyncFixUnscaled) >= UafRespawnCooldownSec)
        {
            _uafStateDesyncAttempts.TryGetValue(dataStateName, out int attempts);
            if (attempts < UafMaxRespawnRetriesPerKey)
            {
                _uafStateDesyncAttempts[dataStateName] = attempts + 1;
                _uafLastStateDesyncFixUnscaled = now;
                _ = AppState.SetState(dataStateName);
                int healCnt = Interlocked.Increment(ref _uafInvariantHealCount);
                ClientLifecycleTruth.RecordFlightEvent(
                    "UPPER_AREA_INVARIANT_HEAL",
                    $"stateDesync app={AppState.CurrentState?.GetType().Name} data={dataStateName} attempt={attempts + 1} count={healCnt}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][Layer4] 检测到状态脱节 (app={AppState.CurrentState?.GetType().Name}, data={dataStateName}, attempt={attempts + 1})，已主动对齐 AppState.SetState");
                return;
            }
        }

        // 2. 解除卡死的 TransitionOut / VisualSequenceGate / TransitionIn / Stash 锁 + 清僵尸 SequenceProcessor 节点
        if (transOutStuck && Data.TransitionOut != null)
        {
            try { _uafToIsProcessingSetter?.Invoke(Data.TransitionOut, new object[] { false }); } catch { }
            actions.Append("UnstickTransitionOut;");
        }
        if (transInStuck && Data.TransitionIn != null)
        {
            try { _uafTiIsProcessingSetter?.Invoke(Data.TransitionIn, new object[] { false }); } catch { }
            actions.Append("UnstickTransitionIn;");
        }
        if (transOutStuck || transInStuck)
        {
            try
            {
                if (Data.VisualSequenceGate != null && _lsuGateActivatorsField?.GetValue(Data.VisualSequenceGate) is IList acts && acts.Count > 0)
                {
                    acts.Clear();
                    actions.Append("ClearGate;");
                }
            }
            catch { }
            if (Data.SequenceProcessor is SequenceProcessor sp)
            {
                PurgeZombieSequenceNodes(sp, includeAllNonPersistent: false, reason: "UpperAreaInvariantUnstick");
            }
            if (transOutStuck && ClientLifecycleTruth.TrySyncStaleExperienceBarIfIdle("UpperAreaInvariantUnstick:TransitionOut", forceUpdateUi: true))
            {
                actions.Append("SyncXpBar;");
            }
            if (transOutStuck
                && dataStateName is ERunState.Choice or ERunState.TournamentPvpChoice or ERunState.LevelUp
                && TryClearOpponentCollectablesSafe(bm, alsoHideOpponentCarpet: dataStateName != ERunState.LevelUp, reason: "Layer4.TransitionOutUnstick"))
            {
                actions.Append("ClearOppCollectables;");
            }
        }
        if (stashLockStuck)
        {
            bm.StorageMoving = false;
            try { _lsuBmIsHidingStorageItemsField?.SetValue(bm, false); } catch { }
            SanitizeEncounterChoicesToStash(bm, allowTimedOutZombieClear: true);
            actions.Append("UnstickStashLocks;");
        }

        // 3. 非 Choice 态强关滞留羊皮卷，并补调被阻塞的 ShowBoardState / RevealBoardButtons
        if (stuckNonChoicePicker)
        {
            if (ForceCompleteAllEncounterPickersOnMain("InvariantHeal:NonChoicePicker", purgeSequenceNodes: true))
            {
                actions.Append("HideStuckPicker;");
            }
            if (Data.TransitionIn is TransitionInComponent tiComp && !IsBoardManagerBusy(bm))
            {
                if (dataStateName is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
                {
                    try { _ = _uafTiShowBoardStateMethod?.Invoke(tiComp, null); } catch { }
                    try { _uafTiShowEncounterCarpetMethod?.Invoke(tiComp, null); } catch { }
                    try { _uafBmRevealBoardButtonsMethod?.Invoke(bm, null); } catch { }
                    actions.Append("NudgeBoardState;");
                }
            }
        }

        // 4. 核心突破：缺失 CardController 限频重建（严格去重 + >=2.0s 冷却 + 每组上限 3 次）
        if (_uafMissingCardsScratch.Count > 0
            && !_uafRespawnInFlight
            && !IsBoardManagerBusy(bm)
            && (Data.CardRemoval == null || !Data.CardRemoval.HasCardsPendingRemoval())
            && (now - _uafLastRespawnUnscaled) >= UafRespawnCooldownSec)
        {
            string missingKey = BuildMissingCardsSignatureKey(dataStateName, _uafMissingCardsScratch);
            _uafRespawnAttemptsByKey.TryGetValue(missingKey, out int retryCount);
            if (retryCount < UafMaxRespawnRetriesPerKey)
            {
                _uafRespawnAttemptsByKey[missingKey] = retryCount + 1;
                _uafLastRespawnUnscaled = now;
                var toSpawn = new List<Card>(_uafMissingCardsScratch);
                _ = RespawnMissingUpperAreaCardsAsync(bm, toSpawn, dataStateName, missingKey, retryCount + 1);
                actions.Append($"RespawnMissing({toSpawn.Count});");
            }
        }

        // 5. 揭示队列停滞或已有控制器隐身/缩0/脱父/禁碰撞：统一恢复
        bool hadNonVisActions = actions.Length > 0;
        if ((hasStuckReveal || hasBrokenExistingCard) && !_uafRespawnInFlight && (now - _uafLastReconcileUnscaled) >= 1.5f)
        {
            _uafLastReconcileUnscaled = now;
            if (hasStuckReveal && !IsBoardManagerBusy(bm))
            {
                if (Data.SequenceProcessor is SequenceProcessor sp)
                {
                    PurgeZombieSequenceNodes(sp, includeAllNonPersistent: false, reason: "UpperAreaInvariantReveal");
                }
                if (Data.TransitionIn is TransitionInComponent tiComp)
                {
                    PurgeSingleZombieModelFromProcessor(_lsuTiCardRevealDataModelField?.GetValue(tiComp) as NodeSequenceDataModel);
                }
                _ = bm.PlayRevealAnimations();
                actions.Append("ForceReveal;");
                hadNonVisActions = true;
            }

            ReconcileBoardAndSelectionVisibilityOnMain("UpperAreaTerminalInvariant", allowRevealRetry: true, allowForceRevealStranded: true);
            if (hasBrokenExistingCard)
            {
                _uafBrokenVisRepeatCount++;
                _uafLastBrokenVisHealUnscaled = now;
            }
            if ((dataStateName is ERunState.Choice or ERunState.TournamentPvpChoice) && (hasStuckReveal || _uafBrokenVisRepeatCount <= 3))
            {
                NormalizeChoiceSocketsDeterministic(bm, cardsOrNull: null, reason: "UpperAreaTerminalInvariant");
            }
            if (!string.IsNullOrEmpty(brokenVisSummary))
            {
                string backoffSuffix = _uafBrokenVisRepeatCount >= 3 ? ",backoff=30s" : "";
                actions.Append($"ReconcileVisuals({brokenVisSummary},rep={_uafBrokenVisRepeatCount}{backoffSuffix});");
            }
            else
            {
                actions.Append("ReconcileVisuals;");
            }
        }

        if (actions.Length > 0 && (hadNonVisActions || brokenVisAllowLog))
        {
            int cnt = Interlocked.Increment(ref _uafInvariantHealCount);
            ClientLifecycleTruth.RecordFlightEvent(
                "UPPER_AREA_INVARIANT_HEAL",
                $"state={dataStateName} actions={actions} count={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][Layer4] 终态不变量自愈触发 (state={dataStateName}, actions={actions}, totalHeals={cnt})");
        }
    }

    private static string BuildMissingCardsSignatureKey(ERunState stateName, List<Card> missingCards)
    {
        _uafMissingIdStringsScratch.Clear();
        for (int i = 0; i < missingCards.Count; i++)
        {
            _uafMissingIdStringsScratch.Add(missingCards[i].InstanceId.Value ?? string.Empty);
        }
        _uafMissingIdStringsScratch.Sort(StringComparer.Ordinal);
        return $"{stateName}:{string.Join(",", _uafMissingIdStringsScratch)}";
    }

    private static async Task RespawnMissingUpperAreaCardsAsync(
        BoardManager bm,
        List<Card> toSpawn,
        ERunState expectedState,
        string signatureKey,
        int attempt)
    {
        if (_uafRespawnInFlight) return;
        _uafRespawnInFlight = true;
        try
        {
            if (!IsUnityObjectAlive(bm) || Data.Run == null || Data.CurrentState == null || Data.CurrentState.StateName != expectedState)
                return;

            // 二次精确复核，避免并发帧已刚创建出来
            var ctrlDict = Data.CardAndSkillLookup?.CardControllerDictionary;
            var entities = Data.Entities;
            if (ctrlDict == null || entities == null) return;

            var aliveIds = new HashSet<InstanceId>();
            foreach (var kv in ctrlDict)
            {
                if (!IsUnityObjectAlive(kv.Value)) continue;
                if (kv.Key != null) aliveIds.Add(kv.Key.InstanceId);
                if (kv.Value.CardData != null) aliveIds.Add(kv.Value.CardData.InstanceId);
            }

            var filtered = new List<Card>(toSpawn.Count);
            Guid curEncGuid = Data.CurrentEncounterId ?? Guid.Empty;
            for (int i = 0; i < toSpawn.Count; i++)
            {
                var c = toSpawn[i];
                if (c == null || c.Owner != null) continue;
                if (curEncGuid != Guid.Empty && c.TemplateId == curEncGuid) continue;
                if (!entities.TryGetValue(c.InstanceId, out var latest) || latest != c) continue;
                if (IsCardPendingRemovalByCard(c)) continue;
                if (aliveIds.Contains(c.InstanceId)) continue;
                filtered.Add(c);
            }

            if (filtered.Count == 0)
                return;

            int cnt = Interlocked.Increment(ref _uafInvariantRespawnCount);
            ClientLifecycleTruth.RecordFlightEvent(
                "UPPER_AREA_INVARIANT_RESPAWN",
                $"state={expectedState} count={filtered.Count} attempt={attempt} total={cnt}");
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][Layer4] 权威 Data.Entities 缺失 {filtered.Count} 张上半区 CardController，正在调 SpawnCards 重建 " +
                $"(key={signatureKey}, attempt={attempt}/{UafMaxRespawnRetriesPerKey}, totalRespawns={cnt})");

            await InvokeSpawnCardsCompatAsync(
                bm,
                filtered,
                repositionExistingCards: true,
                playRevealAnimation: false,
                activateAtSpawn: true,
                allowSpawnWhileDisconnected: true,
                rebuildSkillPresentationsFromSnapshot: false);

            if (!IsUnityObjectAlive(bm) || Data.CurrentState == null || Data.CurrentState.StateName != expectedState)
                return;

            if (expectedState is ERunState.Choice or ERunState.TournamentPvpChoice)
            {
                NormalizeChoiceSocketsDeterministic(bm, filtered, reason: "UpperAreaInvariantRespawn");
            }
            ReconcileBoardAndSelectionVisibilityOnMain("UpperAreaInvariantRespawn", allowRevealRetry: true, allowForceRevealStranded: true);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer4] RespawnMissingUpperAreaCardsAsync 异常: " + ex.Message);
        }
        finally
        {
            _uafRespawnInFlight = false;
        }
    }

    private static MethodInfo _cachedSpawnCardsCompatMethod;

    /// <summary>
    /// 双版本自适应调用 BoardManager.SpawnCards（兼容旧正式服 5/6 参与 S21 PTR 7 参 deferToNextFrame），
    /// 彻底避免不同 Managed DLL 编译/运行期产生 MissingMethodException。
    /// </summary>
    internal static Task InvokeSpawnCardsCompatAsync(
        object bm,
        List<Card> cards,
        bool repositionExistingCards,
        bool playRevealAnimation,
        bool activateAtSpawn,
        bool allowSpawnWhileDisconnected,
        bool rebuildSkillPresentationsFromSnapshot)
    {
        if (bm == null || cards == null || cards.Count == 0)
            return Task.CompletedTask;

        MethodInfo m = _cachedSpawnCardsCompatMethod;
        if (m == null || !m.DeclaringType.IsInstanceOfType(bm))
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            MethodInfo best = null;
            int bestLen = -1;
            foreach (var cand in bm.GetType().GetMethods(flags))
            {
                if (cand.Name != "SpawnCards") continue;
                var cps = cand.GetParameters();
                if (cps.Length >= 5 && cps.Length > bestLen)
                {
                    best = cand;
                    bestLen = cps.Length;
                }
            }
            m = best;
            _cachedSpawnCardsCompatMethod = m;
        }

        if (m == null)
            return Task.CompletedTask;

        var ps = m.GetParameters();
        var args = new object[ps.Length];
        args[0] = cards;
        if (ps.Length > 1) args[1] = repositionExistingCards;
        if (ps.Length > 2) args[2] = playRevealAnimation;
        if (ps.Length > 3) args[3] = activateAtSpawn;
        if (ps.Length > 4) args[4] = allowSpawnWhileDisconnected;
        if (ps.Length > 5) args[5] = rebuildSkillPresentationsFromSnapshot;
        for (int i = 6; i < ps.Length; i++)
        {
            args[i] = ps[i].HasDefaultValue
                ? ps[i].DefaultValue
                : (ps[i].ParameterType == typeof(bool) ? (object)true : null);
        }

        return m.Invoke(bm, args) as Task ?? Task.CompletedTask;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  R2 / R3 / R4 实现：反向僵尸控制器清扫、Reward 10s 脱管防线与锁卡预解锁
    // ════════════════════════════════════════════════════════════════════════

    private static void AdvanceTrackedZombieTimestampsByPauseDelta(float pausedDelta)
    {
        if (pausedDelta <= 0f) return;

        if (_uafOrphanSubtreeObservedSince.Count > 0)
        {
            _uafStaleKeyPruneScratch.Clear();
            foreach (var kv in _uafOrphanSubtreeObservedSince)
                _uafStaleKeyPruneScratch.Add(kv.Key);
            for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
            {
                int k = _uafStaleKeyPruneScratch[i];
                _uafOrphanSubtreeObservedSince[k] += pausedDelta;
            }
        }

        if (_uafPoseDriftObservedSince.Count > 0)
        {
            _uafStaleKeyPruneScratch.Clear();
            foreach (var kv in _uafPoseDriftObservedSince)
                _uafStaleKeyPruneScratch.Add(kv.Key);
            for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
            {
                int k = _uafStaleKeyPruneScratch[i];
                _uafPoseDriftObservedSince[k] += pausedDelta;
            }
        }
    }

    private static void UpperAreaBoardOnCardDisposedPrefix(List<Card> cards)
    {
        // R4：在原版 OnCardDisposed 将卡送入待删队列前，检查是否有即将销毁的卡正处于锁定放大检视态，
        // 若命中立刻先行解锁并恢复默认渲染层，防止 CardAndSkillLookup 移除后 Unlock 查不到控制器而把放大卡焊死在屏幕左侧。
        if (cards == null || cards.Count == 0) return;
        try
        {
            // 无锁态 O(1) 快速短路，零遍历开销
            var tp = Data.TooltipParentComponent;
            if (!IsUnityObjectAlive(tp) || !tp.HasAnyLockedTooltipControllers())
                return;

            var lookup = Data.CardAndSkillLookup;
            for (int i = 0; i < cards.Count; i++)
            {
                Card card = cards[i];
                if (card == null) continue;
                CardController ctrl = null;
                try { ctrl = lookup?.GetCardController(card); } catch { }
                UnlockLockedTooltipIfCardMatches(card, ctrl, "BoardManager.OnCardDisposed");
                if (!tp.HasAnyLockedTooltipControllers())
                    break;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R4] OnCardDisposedPrefix 异常: " + ex.Message);
        }
    }

    private static Card ReadTooltipCurrentCardSafe(CardTooltipController tipCtrl)
    {
        if (!IsUnityObjectAlive(tipCtrl)) return null;
        try
        {
            if (_uafTooltipCurrentCardField != null)
                return _uafTooltipCurrentCardField.GetValue(tipCtrl) as Card;
            if (_uafTooltipCurrentCardProp != null)
                return _uafTooltipCurrentCardProp.GetValue(tipCtrl) as Card;
        }
        catch { }
        return null;
    }

    private static void UnlockAllLockedTooltipsSafe(string reason)
    {
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityObjectAlive(tp) || !tp.HasAnyLockedTooltipControllers())
                return;

            CardTooltipController primary = _uafTooltipPrimaryCtrlProp?.GetValue(tp) as CardTooltipController;
            CardTooltipController secondary = _uafTooltipSecondaryCtrlProp?.GetValue(tp) as CardTooltipController;
            Card c1 = IsUnityObjectAlive(primary) && tp.IsCardTooltipControllerLocked(primary) ? ReadTooltipCurrentCardSafe(primary) : null;
            Card c2 = IsUnityObjectAlive(secondary) && tp.IsCardTooltipControllerLocked(secondary) ? ReadTooltipCurrentCardSafe(secondary) : null;

            CardController ctrl1 = c1 != null ? Data.CardAndSkillLookup?.GetCardController(c1) : null;
            CardController ctrl2 = c2 != null ? Data.CardAndSkillLookup?.GetCardController(c2) : null;

            tp.UnlockAllLockedTooltipControllers();

            // 仅兜底恢复渲染层与提示，严禁 DOKill() 误杀 Unlock 刚启动的 cardController.Move() 回槽补间
            ResetUnlockedCardControllerVisuals(ctrl1);
            ResetUnlockedCardControllerVisuals(ctrl2);

            int cnt = Interlocked.Increment(ref _uafLockedTooltipPreUnlockCount);
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[UpperAreaRootFix][R4] 已在 {reason} 前自动解锁全部锁定检视卡 (totalPreUnlocks={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][R4] UnlockAllLockedTooltipsSafe({reason}) 异常: " + ex.Message);
        }
    }

    private static void UnlockLockedTooltipIfCardMatches(Card card, CardController ctrl, string reason)
    {
        if (card == null && !IsUnityObjectAlive(ctrl)) return;
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityObjectAlive(tp) || !tp.HasAnyLockedTooltipControllers())
                return;

            Card effectiveCard = card ?? (IsUnityObjectAlive(ctrl) ? ctrl.CardData : null);
            CardTooltipController primary = _uafTooltipPrimaryCtrlProp?.GetValue(tp) as CardTooltipController;
            CardTooltipController secondary = _uafTooltipSecondaryCtrlProp?.GetValue(tp) as CardTooltipController;

            bool matched = false;
            if (IsUnityObjectAlive(primary) && tp.IsCardTooltipControllerLocked(primary) &&
                DoesTooltipMatchCard(primary, effectiveCard, ctrl))
            {
                matched = true;
            }
            if (!matched && IsUnityObjectAlive(secondary) && tp.IsCardTooltipControllerLocked(secondary) &&
                DoesTooltipMatchCard(secondary, effectiveCard, ctrl))
            {
                matched = true;
            }

            if (!matched) return;

            tp.UnlockAllLockedTooltipControllers();
            ResetUnlockedCardControllerVisuals(ctrl);

            int cnt = Interlocked.Increment(ref _uafLockedTooltipPreUnlockCount);
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[UpperAreaRootFix][R4] 命中被毁/回收锁卡，已预解锁并复位渲染层 (reason={reason}, inst={effectiveCard?.InstanceId.Value ?? "?"}, totalPreUnlocks={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][R4] UnlockLockedTooltipIfCardMatches({reason}) 异常: " + ex.Message);
        }
    }

    private static bool DoesTooltipMatchCard(CardTooltipController tipCtrl, Card card, CardController ctrl)
    {
        Card lockedCard = ReadTooltipCurrentCardSafe(tipCtrl);
        if (lockedCard == null) return false;
        if (card != null)
        {
            if (ReferenceEquals(lockedCard, card)) return true;
            if (lockedCard.InstanceId == card.InstanceId && !string.IsNullOrEmpty(card.InstanceId.Value)) return true;
        }
        if (IsUnityObjectAlive(ctrl))
        {
            try
            {
                var lookedUp = Data.CardAndSkillLookup?.GetCardController(lockedCard);
                if (ReferenceEquals(lookedUp, ctrl)) return true;
            }
            catch { }
        }
        return false;
    }

    private static void ResetUnlockedCardControllerVisuals(CardController ctrl)
    {
        if (!IsUnityObjectAlive(ctrl)) return;
        try { ctrl.SetArtLayerDefault(); } catch { }
        try { ctrl.HideCardHints(); } catch { }
    }

    private static bool IsPortraitAnchoredController(BoardManager bm, CardController ctrl)
    {
        if (!IsUnityObjectAlive(ctrl)) return false;
        if (ctrl == Data.CurrentEncounterController) return true;
        if (ctrl is EncounterController ec && ec.IsHeroPortrait) return true;

        Transform playerPort = bm.playerPortraitAnchor;
        Transform oppPort = _uafBmOppPortraitAnchorField?.GetValue(bm) as Transform;
        Transform oppMerch = _uafBmOppPortraitMerchantField?.GetValue(bm) as Transform;
        Transform oppBattle = _uafBmOppPortraitBattleField?.GetValue(bm) as Transform;

        Transform cur = ctrl.transform;
        for (int depth = 0; depth < 4 && cur != null; depth++)
        {
            if (cur == playerPort || cur == oppPort || cur == oppMerch || cur == oppBattle)
                return true;
            cur = cur.parent;
        }
        return false;
    }

    private static bool IsCardInCardsForFuse(BoardManager bm, Card card)
    {
        if (card == null || !IsUnityObjectAlive(bm)) return false;
        try
        {
            if (_bmCardsForFuseField?.GetValue(bm) is IList fuseList && fuseList.Count > 0)
            {
                for (int i = 0; i < fuseList.Count; i++)
                {
                    if (fuseList[i] is Card fc && (ReferenceEquals(fc, card) || fc.InstanceId == card.InstanceId))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool IsCardCurrentlyDragging(Card card, CardController ctrl)
    {
        if (ctrl is SkillController sc && sc.IsDragging) return true;
        if (ctrl is ItemController ic && ic.IsDragging) return true;
        if (CardController.IsAnyCardDragging && card != null)
        {
            Card dragged = CardController.DraggedCard;
            if (dragged != null && (ReferenceEquals(dragged, card) || dragged.InstanceId == card.InstanceId))
                return true;
        }
        return false;
    }

    private static void SweepZombieAndOrphanCardControllers(BoardManager bm, float now)
    {
        var entities = Data.Entities;
        var lookup = Data.CardAndSkillLookup;
        var ctrlDict = lookup?.CardControllerDictionary;
        if (entities == null || ctrlDict == null) return;

        // 1. 构建权威 Data.Entities 严格对象引用集合（严禁只按 InstanceId 放行，以精确捕获 GameStateSync 后残留的旧引用手牌双影 ItemController！）
        _uafLiveEntityRefsScratch.Clear();
        foreach (var kv in entities)
        {
            if (kv.Value != null)
                _uafLiveEntityRefsScratch.Add(kv.Value);
        }

        // 2. 构建权威字典快照供 R12b 同卡双影与脱管子树比对（M18b R2a 陈旧延迟字典扫描已由 R5/R7/R12a 源头覆盖且实验 0 触发，已移除）
        _uafDictSnapshotScratch.Clear();
        _uafDictCtrlRefsScratch.Clear();
        foreach (var kv in ctrlDict)
        {
            _uafDictSnapshotScratch.Add(kv);
            if (IsUnityObjectAlive(kv.Value))
                _uafDictCtrlRefsScratch.Add(kv.Value);
        }

        // 3. R2b + R12b：扫描 opponentBoardAnchor 子树（及非开包态下 BoardManager.transform 直接挂接的游离 EncounterController）
        //    核心修复（R12b）：若某活跃控制器已不在 CardControllerDictionary 中，而其 CardData（同引用或同 InstanceId）
        //    已被字典中另一个存活权威控制器占位，则它属于并发双生覆盖产生的“同卡双影幽灵”，绝不可因 CardData 存活于 Data.Entities 而豁免！
        Transform oppAnchor = _bmOpponentBoardAnchorField?.GetValue(bm) as Transform;
        if (!IsUnityObjectAlive(oppAnchor)) return;

        ERunState curRunStateForOrphan = Data.CurrentState?.StateName ?? ERunState.Choice;
        bool inEncounterPortraitStateForOrphan = curRunStateForOrphan is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot;
        IList stashEncounterList = _lsuBmEncounterChoicesToStashField?.GetValue(bm) as IList;
        bool processingSizeChange = IsBoardProcessingCardSizePresentationChanges(bm);

        _uafRegisteredLiveCardRefsScratch.Clear();
        _uafRegisteredLiveInstIdsScratch.Clear();
        for (int i = 0; i < _uafDictSnapshotScratch.Count; i++)
        {
            var kv = _uafDictSnapshotScratch[i];
            if (!IsUnityObjectAlive(kv.Value) || !_uafDictCtrlRefsScratch.Contains(kv.Value)) continue;
            if (kv.Key != null && _uafLiveEntityRefsScratch.Contains(kv.Key))
            {
                _uafRegisteredLiveCardRefsScratch.Add(kv.Key);
                _uafRegisteredLiveInstIdsScratch.Add(kv.Key.InstanceId);
            }
            Card valCard = kv.Value.CardData;
            if (valCard != null && _uafLiveEntityRefsScratch.Contains(valCard))
            {
                _uafRegisteredLiveCardRefsScratch.Add(valCard);
                _uafRegisteredLiveInstIdsScratch.Add(valCard.InstanceId);
            }
        }

        _uafSeenZombieIdsScratch.Clear();
        int orphanEvicted = 0;
        var activeSubtreeCtrls = oppAnchor.GetComponentsInChildren<CardController>(includeInactive: false);
        for (int i = 0; i < activeSubtreeCtrls.Length; i++)
        {
            orphanEvicted += TryInspectAndEvictOrphanControllerR2b(
                bm, activeSubtreeCtrls[i], now, entities, stashEncounterList,
                inEncounterPortraitStateForOrphan, processingSizeChange, "R2b.OrphanOpponentSubtree");
        }

        // R12b 扩展：PullFromSocket() 会把遭遇卡重挂到 BoardManager.transform 下；在非开包/非动画稳态补扫直接子节点中的脱管 EncounterController
        if (!Data.IsStorageOpen && !bm.StorageMoving)
        {
            _uafBmDirectOrphanEncScratch.Clear();
            Transform bmTr = bm.transform;
            int directCount = bmTr.childCount;
            for (int i = 0; i < directCount; i++)
            {
                Transform child = bmTr.GetChild(i);
                if (!IsUnityObjectAlive(child) || !child.gameObject.activeInHierarchy) continue;
                var directEc = child.GetComponent<EncounterController>();
                if (IsUnityObjectAlive(directEc))
                {
                    _uafBmDirectOrphanEncScratch.Add(directEc);
                }
            }
            for (int i = 0; i < _uafBmDirectOrphanEncScratch.Count; i++)
            {
                orphanEvicted += TryInspectAndEvictOrphanControllerR2b(
                    bm, _uafBmDirectOrphanEncScratch[i], now, entities, stashEncounterList,
                    inEncounterPortraitStateForOrphan, processingSizeChange, "R12b.BoardRootOrphanEncounter");
            }
            _uafBmDirectOrphanEncScratch.Clear();
        }

        if (_uafOrphanSubtreeObservedSince.Count > 0)
        {
            _uafStaleKeyPruneScratch.Clear();
            foreach (var kv in _uafOrphanSubtreeObservedSince)
            {
                if (!_uafSeenZombieIdsScratch.Contains(kv.Key))
                    _uafStaleKeyPruneScratch.Add(kv.Key);
            }
            for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
                _uafOrphanSubtreeObservedSince.Remove(_uafStaleKeyPruneScratch[i]);
        }

        if (orphanEvicted > 0)
        {
            int total = Interlocked.Add(ref _uafOrphanSubtreeEvictedCount, orphanEvicted);
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][R2b] 已回收 opponentBoardAnchor / BoardManager 根下 {orphanEvicted} 个脱管活跃幽灵控制器 (totalEvicted={total})");
            try { _uafBmCleanUpOppSocketsMethod?.Invoke(bm, null); } catch { }
        }

        // B025 残余漏口修复：在 Choice / TournamentPvpChoice 态下，一旦 R12b 驱逐了僵尸遭遇卡，
        // 立即用确定性本地坐标重排剩余存活选卡，防止剩余 3 卡滞留在原 4 卡非对称弧形坐标上。
        if (orphanEvicted > 0
            && curRunStateForOrphan is ERunState.Choice or ERunState.TournamentPvpChoice)
        {
            NormalizeChoiceSocketsDeterministic(bm, cardsOrNull: null, reason: "R2.PostZombieEvict");
        }
    }

    private static int TryInspectAndEvictOrphanControllerR2b(
        BoardManager bm,
        CardController ctrl,
        float now,
        IDictionary<InstanceId, Card> entities,
        IList stashEncounterList,
        bool inEncounterPortraitStateForOrphan,
        bool processingSizeChange,
        string reason)
    {
        if (!IsUnityObjectAlive(ctrl)) return 0;
        if (ctrl is not (SkillController or RewardController or ItemController or EncounterController)) return 0;
        if (IsPortraitAnchoredController(bm, ctrl)) return 0;
        if (processingSizeChange && ctrl is ItemController) return 0;

        Card ctrlCard = ctrl.CardData;
        bool inAuthoritativeDict = _uafDictCtrlRefsScratch.Contains(ctrl);

        // 若在 Encounter/Pedestal/Loot 态下，一张指向 Socket_5 立绘锚点的非当前主立绘 EncounterController 滞留在 opponentBoardAnchor 货架子树中，
        // 属于典型的切店幽灵残留（如 B1&B2 叠在默兰德先生货架上），允许进入宽限回收
        bool isStalePortraitSocketEncounterOnShelf = inEncounterPortraitStateForOrphan
            && ctrl is EncounterController
            && ctrl != Data.CurrentEncounterController
            && ctrlCard != null
            && ctrlCard.LeftSocketId == EContainerSocketId.Socket_5
            && ctrlCard.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter;

        // R12b 核心：当该控制器已不在 CardControllerDictionary 中，但同引用或同 InstanceId 已有其他存活权威控制器占位时，
        // 判定为并发双生覆写产生的“同卡双影幽灵”，严禁继续被 liveEntityRefs 豁免！
        bool isSupersededDuplicateCtrl = !inAuthoritativeDict
            && ctrlCard != null
            && (_uafRegisteredLiveCardRefsScratch.Contains(ctrlCard)
                || _uafRegisteredLiveInstIdsScratch.Contains(ctrlCard.InstanceId));

        // 仅当字典尚无其他权威控制器占位时，才保护处于 SpawnCard 注册前异步窗口的活实体控制器
        if (!isStalePortraitSocketEncounterOnShelf
            && !isSupersededDuplicateCtrl
            && ctrlCard != null
            && _uafLiveEntityRefsScratch.Contains(ctrlCard))
            return 0;
        if (IsCardInCardsForFuse(bm, ctrlCard) || IsCardCurrentlyDragging(ctrlCard, ctrl))
            return 0;
        if (!isStalePortraitSocketEncounterOnShelf
            && !isSupersededDuplicateCtrl
            && ctrl is EncounterController
            && stashEncounterList != null
            && stashEncounterList.Contains(ctrl.gameObject)
            && ctrlCard != null
            && entities.ContainsKey(ctrlCard.InstanceId))
            return 0;

        bool isDetached = isStalePortraitSocketEncounterOnShelf || isSupersededDuplicateCtrl || ctrlCard == null || !inAuthoritativeDict;
        if (!isDetached)
            return 0;

        int id = ctrl.GetInstanceID();
        _uafSeenZombieIdsScratch.Add(id);

        float graceSec = isSupersededDuplicateCtrl ? UafSupersededDupGraceSec : UafOrphanSubtreeGraceSec;
        if (!_uafOrphanSubtreeObservedSince.TryGetValue(id, out float since))
        {
            _uafOrphanSubtreeObservedSince[id] = now;
            return 0;
        }
        if (now - since < graceSec)
            return 0;

        _uafOrphanSubtreeObservedSince.Remove(id);
        string evictReason = isSupersededDuplicateCtrl ? "R12b.SupersededDupCtrl" : reason;
        if (ForceEvictZombieCardController(bm, ctrlCard, ctrl, evictReason))
        {
            if (isSupersededDuplicateCtrl)
            {
                Interlocked.Increment(ref _uafR12DuplicateEvictedCount);
            }
            return 1;
        }
        return 0;
    }

    private static bool ForceEvictZombieCardController(BoardManager bm, Card card, CardController ctrl, string reason)
    {
        if (!IsUnityObjectAlive(ctrl)) return false;

        try
        {
            Card effectiveCard = card ?? ctrl.CardData;

            // R4：先检查并解锁锁定检视态，防止放大卡脱管滞留左侧
            UnlockLockedTooltipIfCardMatches(effectiveCard, ctrl, reason);

            // 停止 DOTween 与动画队列引用
            try { ctrl.transform.DOKill(); } catch { }
            try { _uafBmRemoveCardFromAnimQueuesMethod?.Invoke(bm, new object[] { ctrl }); } catch { }

            // 从 CardRemoval / CardAndSkillLookup / BoardTarget / SocketTransforms 彻底摘除
            if (effectiveCard != null)
            {
                try { Data.CardRemoval?.RemoveCard(effectiveCard); } catch { }
                try { Data.CardAndSkillLookup?.RemoveCardController(effectiveCard); } catch { }
            }
            if (card != null && !ReferenceEquals(card, effectiveCard))
            {
                try { Data.CardRemoval?.RemoveCard(card); } catch { }
                try { Data.CardAndSkillLookup?.RemoveCardController(card); } catch { }
            }
            try { Data.CardControllerToBoardTarget?.Remove(ctrl); } catch { }
            try { Data.CardControllerToSocketTransforms?.Remove(ctrl); } catch { }

            try { ctrl.ClearSocketController(); } catch { }
            try { ctrl.SetArtLayerDefault(); } catch { }

            if (ctrl is RewardController rc)
            {
                // 严禁对 RewardController 再次调用 async void Cleanup()（会重入 10s PlayDespawnAnimation 与重复追踪），
                // 先在失活归池前打断在途退场等待、复位 Animator 状态机与停音效；归池失活（OnDisable 已取消令牌）后再把 hideComplete 复位回 false 防污染对象池！
                try { _w5RewardWasPurchasedField?.SetValue(rc, false); } catch { }
                try { _w5RewardHideCompleteField?.SetValue(rc, true); } catch { }
                try { _rewardHideCompleteField?.SetValue(rc, true); } catch { }
                try { _w5RcRevealCompleteField?.SetValue(rc, false); } catch { }
                try
                {
                    if (rc.Animator != null && rc.Animator.isActiveAndEnabled)
                    {
                        rc.Animator.ResetTrigger("selected");
                        rc.Animator.SetBool("isHovering", false);
                        rc.Animator.SetBool("isVisible", false);
                    }
                }
                catch { }
                try
                {
                    var snd = _rewardSoundHandlerField?.GetValue(rc);
                    if (snd != null && _uafRewardSoundStopLoopMethod != null && rc.gameObject != null)
                        _uafRewardSoundStopLoopMethod.Invoke(snd, new object[] { rc.gameObject });
                }
                catch { }
                try { rc.ShowCard(false); } catch { }
                try { rc.ResetRig(); } catch { }
            }
            else
            {
                try { ctrl.Cleanup(); } catch { }
                try { ctrl.ResetRig(); } catch { }
            }

            GameObject go = ctrl.gameObject;
            if (IsUnityObjectAlive(go))
            {
                try
                {
                    go.PoolObject(setActive: false);
                }
                catch
                {
                    try { go.SetActive(false); } catch { }
                }
                if (go.activeSelf)
                {
                    try { go.SetActive(false); } catch { }
                }
            }

            // 归池失活（OnDisable 已取消 PlayDespawnAnimation 令牌）后，将 RewardController 状态字段彻底归零，杜绝 hideComplete=true 污染对象池复用新卡
            if (ctrl is RewardController rcPooled)
            {
                try { _w5RewardHideCompleteField?.SetValue(rcPooled, false); } catch { }
                try { _rewardHideCompleteField?.SetValue(rcPooled, false); } catch { }
                try { _w5RewardWasPurchasedField?.SetValue(rcPooled, false); } catch { }
                try { _w5RcRevealCompleteField?.SetValue(rcPooled, false); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix] ForceEvictZombieCardController({reason}) 异常: " + ex.Message);
            return false;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  纯选卡态（LevelUp / Choice / TournamentPvpChoice）候选遭遇卡误锁死防线
    //  根治原版 PedestalState.cs:64-66 离开祭坛时先 Handle(message) 生成新卡再清 Data.CurrentEncounterId=null、
    //  或客户端乐观写入脏 CurrentEncounterId 导致同名候选卡（如 Day 3 B1&B2）在 CardController.UpdateData:396
    //  被误置 IsLockedToSocket=true、点击在 EncounterController.ProceedClick:1237 静默拒点的死锁。
    // ════════════════════════════════════════════════════════════════════════

    private static bool IsPureSelectionRunState(ERunState state)
        => state == ERunState.LevelUp || state == ERunState.Choice || state == ERunState.TournamentPvpChoice;

    private static bool IsPureSelectionAppState(AppState appState)
        => appState is LevelUpState || appState is ChoiceState || appState is TournamentPvpChoiceState;

    private static bool TryClearStaleCurrentEncounterIdInPureSelection(string reason)
    {
        try
        {
            if (!IsPureSelectionAppState(AppState.CurrentState)) return false;
            var dataState = Data.CurrentState;
            if (dataState == null || !IsPureSelectionRunState(dataState.StateName)) return false;

            Guid? curEncId = Data.CurrentEncounterId;
            if (!curEncId.HasValue || curEncId.Value == Guid.Empty) return false;

            var curEncCtrl = Data.CurrentEncounterController;
            if (IsUnityObjectAlive(curEncCtrl) && curEncCtrl.CardData != null
                && curEncCtrl.CardData.TemplateId == curEncId.Value)
            {
                return false;
            }

            Data.CurrentEncounterId = null;
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][SelectionUnlock] 纯选卡态清理残留脏 Data.CurrentEncounterId={curEncId.Value} (state={dataState.StateName}, reason={reason})");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryUnlockStaleLockedSelectionEncounter(BoardManager bm, EncounterController ec, string reason)
    {
        if (!IsUnityObjectAlive(ec) || !ec.IsLockedToSocket || _uafCardCtrlIsLockedSetter == null)
            return false;

        if (!IsPureSelectionAppState(AppState.CurrentState))
            return false;

        var dataState = Data.CurrentState;
        if (dataState == null || !IsPureSelectionRunState(dataState.StateName))
            return false;

        if (ec.IsHeroPortrait || ReferenceEquals(ec, Data.CurrentEncounterController))
            return false;

        if (IsUnityObjectAlive(bm) && IsPortraitAnchoredController(bm, ec))
            return false;

        Card card = ec.CardData;
        if (card == null || card.Owner != null || card.LeftSocketId.HasValue)
            return false;

        if (Data.Entities == null || !Data.Entities.TryGetValue(card.InstanceId, out Card live) || live == null)
            return false;

        if (IsCardPendingRemovalByCard(card))
            return false;

        _uafCardCtrlIsLockedSetter.Invoke(ec, new object[] { false });
        TryClearStaleCurrentEncounterIdInPureSelection(reason);
        int cnt = Interlocked.Increment(ref _uafSelectionUnlockCount);
        BazaarLauncherPlugin.Log?.LogWarning(
            $"[UpperAreaRootFix][SelectionUnlock] 已解除纯选卡态候选 EncounterController 误置的 IsLockedToSocket=true " +
            $"(state={dataState.StateName}, tpl={card.TemplateId}, inst={card.InstanceId}, reason={reason}, total={cnt})");
        return true;
    }

    private static bool UpperAreaEncounterProceedClickPrefix(EncounterController __instance, PointerEventData __0)
    {
        try
        {
            if (IsUnityObjectAlive(__instance) && __instance.IsLockedToSocket
                && !AppState.IsWaitingForServerResponse && !Data.IsStorageOpen)
            {
                TryUnlockStaleLockedSelectionEncounter(GameInspector.GetBoardManagerCached() as BoardManager, __instance, "ProceedClick");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix] EncounterProceedClickPrefix 异常: " + ex.Message);
        }
        return Desktop.OnEncounterProceedClick(__instance, __0);
    }

    private static void HealStaleLockedSelectionEncounters(BoardManager bm, ERunState dataStateName, AppState curAppState)
    {
        try
        {
            if (!IsPureSelectionRunState(dataStateName) || !IsPureSelectionAppState(curAppState))
                return;

            TryClearStaleCurrentEncounterIdInPureSelection("Layer4Tick");

            var dict = Data.CardAndSkillLookup?.CardControllerDictionary;
            if (dict == null || dict.Count == 0 || _uafCardCtrlIsLockedSetter == null)
                return;

            _uafDictSnapshotScratch.Clear();
            foreach (var kv in dict)
            {
                if (kv.Value is EncounterController ec && IsUnityObjectAlive(ec) && ec.IsLockedToSocket)
                {
                    _uafDictSnapshotScratch.Add(kv);
                }
            }

            for (int i = 0; i < _uafDictSnapshotScratch.Count; i++)
            {
                if (_uafDictSnapshotScratch[i].Value is EncounterController ec)
                {
                    TryUnlockStaleLockedSelectionEncounter(bm, ec, "Layer4Tick");
                }
            }
            _uafDictSnapshotScratch.Clear();
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix] HealStaleLockedSelectionEncounters 异常: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  R11（#520/#528 卡牌/野怪 2x 放大悬浮卡死 + #532–#538 触发上下跳永久错位）
    // ════════════════════════════════════════════════════════════════════════

    private static Vector3 ResolveExpectedCardScale(CardController cc)
    {
        if (!IsUnityObjectAlive(cc)) return Vector3.one;
        Vector3 sockScale = cc.SocketScale;
        if (IsVisualScaleCollapsed(sockScale) || float.IsNaN(sockScale.x) || float.IsNaN(sockScale.y) || float.IsNaN(sockScale.z))
            return Vector3.one;
        return sockScale;
    }

    private static bool IsCardControllerHasVisualProxySafe(CardController cc)
    {
        try
        {
            return cc != null && _w5CardCtrlHasVisualProxyProp?.GetValue(cc) is bool hp && hp;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCardCurrentlyShownInTooltip(CardController cc)
    {
        if (!IsUnityObjectAlive(cc) || cc.CardData == null) return false;
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityObjectAlive(tp) || !tp.IsPrimaryTooltipDisplayed) return false;

            bool Matches(object ctrlObj)
            {
                if (ctrlObj == null) return false;
                if (ctrlObj is UnityEngine.Object uo && uo == null) return false;
                Card shown = (_uafTooltipCurrentCardProp?.GetValue(ctrlObj) ?? _uafTooltipCurrentCardField?.GetValue(ctrlObj)) as Card;
                if (shown == null) return false;
                return ReferenceEquals(shown, cc.CardData) || shown.InstanceId == cc.CardData.InstanceId;
            }

            if (Matches(_uafTooltipPrimaryCtrlProp?.GetValue(tp))) return true;
            if (Matches(_uafTooltipSecondaryCtrlProp?.GetValue(tp))) return true;
        }
        catch { }
        return false;
    }

    private static void ForceRestoreCardPoseToSocket(CardController cc, bool hideTooltips, string reason)
    {
        if (!IsUnityObjectAlive(cc) || cc.transform.parent == null || cc.IsPurchasedFromClick) return;
        if (cc is ItemController ic && ic.IsDragging) return;
        if (IsCardControllerHasVisualProxySafe(cc)) return;

        Transform t = cc.transform;
        try { DOTween.Kill(t, complete: false); } catch { }
        try { DOTween.Kill($"{t.GetInstanceID()}-Move", complete: false); } catch { }

        if (cc.IsHovering)
        {
            try { cc.ResetPosition(hideTooltips); } catch { }
            if (cc.IsHovering)
            {
                try { _uafCardCtrlIsHoveringSetter?.Invoke(cc, new object[] { false }); } catch { }
            }
        }

        Vector3 expectedLocal = cc.GetDestinationOffset();
        Vector3 expectedScale = ResolveExpectedCardScale(cc);
        t.localPosition = expectedLocal;
        t.localScale = expectedScale;

        try { cc.SetArtLayerDefault(); } catch { }

        if (cc is EncounterController ec)
        {
            try { _uafEcEndFullscreenInspMethod?.Invoke(ec, null); } catch { }
            try { _uafEcRestoreBannerInspMethod?.Invoke(ec, null); } catch { }
        }

        // ItemController.OnDisable 属于正常退池/切态隐藏前的主动位姿归位（L1 池卫生），非运行期卡滞自愈
        if (string.Equals(reason, "ItemOnDisable", StringComparison.Ordinal))
        {
            ClientLifecycleTruth.RecordFlightEvent(
                "L1_ITEM_DISABLE_POSE_RESET",
                $"type={cc.GetType().Name}");
            return;
        }

        int cnt = Interlocked.Increment(ref _uafCardPoseHealedCount);
        ClientLifecycleTruth.RecordFlightEvent(
            "CARD_POSE_ZOOM_HEAL",
            $"reason={reason} type={cc.GetType().Name} count={cnt}");
        if (cnt <= 10 || cnt % 20 == 0)
        {
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[UpperAreaRootFix][R11] 已恢复异常放大/错位卡牌 ({reason}, type={cc.GetType().Name}, inst={cc.CardData?.InstanceId}, total={cnt})");
        }
    }

    /// <summary>
    /// R11a（#532–#538 源头根治）：接管 TweenAVFXMod.ApplyModifier 的 ProjectileSource 分支。
    /// 解决原版 4 处根因缺陷：
    ///   1) 高频触发二次 DelayedCall 调 DOTween.Kill(text) (complete:false) 后，modEntry.forceReset==false 导致 ResetPosition 空跑、新 DOMove/DOPunch 从半空叠加；
    ///   2) 原版 DOPunchPosition(offset + target.position) 误把世界坐标叠加进相对 punch 向量；
    ///   3) 原版 ResetPosition 误用 target.parent.position + cardController.socketOffset（忽略父节点旋转/缩放），改为本地坐标 target.localPosition = cardController.GetDestinationOffset()；
    ///   4) 补齐 OnComplete + OnKill 无条件本地归位与交互/拖拽/悬停/锁卡期保护，彻底消灭触发上下跳后永久错位。
    /// </summary>
    private static bool UpperAreaTweenAvfxApplyModifierPrefix(AbilityVFX abilityVFX, ModEntry modEntry)
    {
        if (abilityVFX == null || modEntry == null || modEntry.tweenTarget != TweenTarget.ProjectileSource)
            return true;

        try
        {
            Card srcCard = abilityVFX.data?.SourceCard;
            CardController cardController = srcCard != null ? Data.CardAndSkillLookup?.GetCardController(srcCard) : null;
            if (!IsUnityObjectAlive(cardController))
                return false;

            Transform target = cardController.transform;
            if (target == null)
                return false;

            float mirrorSign = (modEntry.mirror && abilityVFX.sourcePosition.z > 0f) ? -1f : 1f;
            Vector3 offset = new Vector3(
                modEntry.position.x * mirrorSign,
                modEntry.position.y * mirrorSign,
                modEntry.position.z * mirrorSign);

            LoopType loopType = modEntry.loopType switch
            {
                TweenLoop.Incremental => LoopType.Incremental,
                TweenLoop.Restart => LoopType.Restart,
                TweenLoop.Yoyo => LoopType.Yoyo,
                _ => LoopType.Restart,
            };
            int loops = modEntry.loopType != TweenLoop.None ? modEntry.loops : 0;
            float delay = Mathf.Max(0f, modEntry.delay);
            float duration = Mathf.Max(0.01f, modEntry.duration);
            TheBazaar.TweenType tweenType = modEntry.tweenType;
            bool isShake = modEntry.shake;
            bool isPunch = modEntry.punch;
            float strength = modEntry.strength;
            int vibrate = modEntry.vibrate;
            float randomness = modEntry.randomness;
            bool fadeOut = modEntry.fadeOut;
            float elasticity = modEntry.elasticity;
            Ease ease = modEntry.ease;

            int targetInstId = target.GetInstanceID();
            float activeSpan = Mathf.Clamp(delay + duration * Mathf.Max(1, loops + 1) + 0.25f, 0.25f, 2.5f);
            _uafCardTriggerTweenActiveUntil[targetInstId] = Time.unscaledTime + activeSpan;
            Interlocked.Increment(ref _uafTweenDriftGuardedCount);

            void ResetCardToAuthoritativeSocket()
            {
                if (!IsUnityObjectAlive(cardController)) return;
                Transform tr = cardController.transform;
                if (tr == null || tr.parent == null) return;
                if (cardController.IsHovering || cardController.HoveredTooltipIsLocked()) return;
                if (cardController is ItemController ic && ic.IsDragging) return;
                if (IsCardControllerHasVisualProxySafe(cardController)) return;
                if (_w5CardCtrlMoveSequenceField?.GetValue(cardController) != null) return;
                tr.localPosition = cardController.GetDestinationOffset();
            }

            DOVirtual.DelayedCall(delay, () =>
            {
                try
                {
                    if (!IsUnityObjectAlive(cardController)) return;
                    Transform tr = cardController.transform;
                    if (tr == null || tr.parent == null || !cardController.gameObject.activeInHierarchy) return;
                    if (cardController.IsHovering || cardController.HoveredTooltipIsLocked()) return;
                    if (cardController is ItemController ic && ic.IsDragging) return;
                    if (IsCardControllerHasVisualProxySafe(cardController)) return;
                    if (_w5CardCtrlMoveSequenceField?.GetValue(cardController) != null) return;

                    string tweenId = $"{tr.GetInstanceID()}-{tweenType}";
                    DOTween.Kill(tweenId, complete: false);
                    // 关键：每次新触发前无条件本地归位到权威卡槽基准，彻底杜绝半空起点累计偏移
                    ResetCardToAuthoritativeSocket();

                    if (tweenType != TheBazaar.TweenType.Move) return;

                    _uafCardTriggerTweenActiveUntil[tr.GetInstanceID()] = Time.unscaledTime + Mathf.Clamp(duration * Mathf.Max(1, loops + 1) + 0.2f, 0.2f, 2.2f);

                    if (isShake)
                    {
                        DG.Tweening.ShortcutExtensions.DOShakePosition(tr, duration, strength, vibrate, randomness, snapping: false, fadeOut)
                            .SetEase(ease)
                            .SetLoops(loops, loopType)
                            .SetId(tweenId)
                            .OnComplete(ResetCardToAuthoritativeSocket)
                            .OnKill(ResetCardToAuthoritativeSocket);
                    }
                    else if (isPunch)
                    {
                        // 修正原版把世界坐标 target.position 错加进相对 punch 向量的缺陷
                        DG.Tweening.ShortcutExtensions.DOPunchPosition(tr, offset, duration, vibrate, elasticity)
                            .SetEase(ease)
                            .SetLoops(loops, loopType)
                            .SetId(tweenId)
                            .OnComplete(ResetCardToAuthoritativeSocket)
                            .OnKill(ResetCardToAuthoritativeSocket);
                    }
                    else
                    {
                        Vector3 baseWorldPos = tr.position;
                        DG.Tweening.ShortcutExtensions.DOMove(tr, baseWorldPos + offset, duration)
                            .SetEase(ease)
                            .SetLoops(loops, loopType)
                            .SetId(tweenId)
                            .OnComplete(ResetCardToAuthoritativeSocket)
                            .OnKill(ResetCardToAuthoritativeSocket);
                    }
                    DOTween.Restart(tweenId);
                }
                catch { }
            });

            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R11] UpperAreaTweenAvfxApplyModifierPrefix 异常: " + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// R11a（#520/#528 源头根治 1）：全局 Hover 互斥——任意卡牌进入 HoverMove() 前，
    /// 自动归位其余处于 IsHovering 且未锁卡检视的卡牌，彻底杜绝多张卡同时 2x 放大悬浮叠压。
    /// </summary>
    private static void UpperAreaCardHoverMovePrefix(CardController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            var dict = Data.CardAndSkillLookup?.CardControllerDictionary;
            if (dict == null || dict.Count == 0) return;

            _uafHoverResetScratch.Clear();
            foreach (var kv in dict)
            {
                CardController other = kv.Value;
                if (!IsUnityObjectAlive(other) || ReferenceEquals(other, __instance)) continue;
                if (!other.IsHovering) continue;
                if (other.HoveredTooltipIsLocked()) continue;
                if (other is ItemController ic && ic.IsDragging) continue;
                _uafHoverResetScratch.Add(other);
            }

            for (int i = 0; i < _uafHoverResetScratch.Count; i++)
            {
                ForceRestoreCardPoseToSocket(_uafHoverResetScratch[i], hideTooltips: false, "HoverMutex");
            }
            _uafHoverResetScratch.Clear();
        }
        catch { }
    }

    /// <summary>
    /// R11a（#520/#528 源头根治 2）：补齐原版 CardController.ResetPosition() 漏还原 transform.localScale 的缺口。
    /// </summary>
    private static void UpperAreaCardResetPositionPostfix(CardController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || __instance.IsPurchasedFromClick) return;
            if (__instance is ItemController ic && ic.IsDragging) return;
            Vector3 expectedScale = ResolveExpectedCardScale(__instance);
            if ((__instance.transform.localScale - expectedScale).sqrMagnitude > 0.0025f)
            {
                __instance.transform.localScale = expectedScale;
            }
        }
        catch { }
    }

    /// <summary>
    /// R11a（#520/#528 源头根治 3）：原版 ItemController.OnDisable() 仅调 MoveSequence?.Kill()（complete:false），
    /// 开关背包/进冒险/Recap 隐藏再显示后悬停卡会永久卡在镜头前 2x 位置；在禁用前强制复位至卡槽与正常缩放。
    /// </summary>
    private static void UpperAreaItemOnDisablePrefix(ItemController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || __instance.IsPurchasedFromClick || __instance.IsDragging) return;
            if (__instance.transform.parent == null || IsCardControllerHasVisualProxySafe(__instance)) return;

            bool needsSnap = __instance.IsHovering
                || (__instance.transform.localPosition - __instance.GetDestinationOffset()).sqrMagnitude > 0.04f
                || (__instance.transform.localScale - ResolveExpectedCardScale(__instance)).sqrMagnitude > 0.01f;
            if (!needsSnap) return;

            ForceRestoreCardPoseToSocket(__instance, hideTooltips: false, "ItemOnDisable");
        }
        catch { }
    }

    private static Card ResolveTooltipCurrentCard(CardTooltipController controller)
    {
        if (!IsUnityObjectAlive(controller)) return null;
        try
        {
            return (_uafTooltipCurrentCardProp?.GetValue(controller) ?? _uafTooltipCurrentCardField?.GetValue(controller)) as Card;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// R11a（#520/#528 源头根治 4）：Desktop/Mobile LockModeController 追踪上次锁卡对象，
    /// 切卡锁定或 Unlock 时 CurrentCard 已变/清空仍能 100% 归位旧放大卡。
    /// </summary>
    private static void UpperAreaLockModeLockPrefix(CardTooltipController controller)
    {
        try
        {
            Card curCard = ResolveTooltipCurrentCard(controller);
            CardController incoming = curCard != null
                ? Data.CardAndSkillLookup?.GetCardController(curCard)
                : null;

            if (_uafLockedCardRef != null && _uafLockedCardRef.TryGetTarget(out var prev) && IsUnityObjectAlive(prev)
                && !ReferenceEquals(prev, incoming))
            {
                ForceRestoreCardPoseToSocket(prev, hideTooltips: false, "LockSwitchPrev");
            }

            _uafLockedCardRef = IsUnityObjectAlive(incoming) ? new WeakReference<CardController>(incoming) : null;
        }
        catch { }
    }

    private static void UpperAreaLockModeUnlockPostfix(CardTooltipController controller)
    {
        try
        {
            if (_uafLockedCardRef == null) return;
            if (_uafLockedCardRef.TryGetTarget(out var tracked) && IsUnityObjectAlive(tracked))
            {
                Card curCard = ResolveTooltipCurrentCard(controller);
                CardController current = curCard != null
                    ? Data.CardAndSkillLookup?.GetCardController(curCard)
                    : null;
                if (!ReferenceEquals(tracked, current) || !tracked.PositionedInSocket || tracked.IsHovering)
                {
                    if (!tracked.HoveredTooltipIsLocked())
                    {
                        ForceRestoreCardPoseToSocket(tracked, hideTooltips: false, "UnlockTrackedFallback");
                    }
                }
            }
            _uafLockedCardRef = null;
        }
        catch { }
    }

    /// <summary>
    /// R11b（#520/#528 + #532–#538 全态稳态自愈）：每 0.5s 巡检存活 ItemController 与 EncounterController，
    /// 严守零误伤原则（放行拖拽中、合法锁卡检视、当前鼠标/触控正悬停且 Tooltip 正展示该卡、在途 MoveSequence、
    /// 及合法战斗短时触发跳动窗），仅对持续 >= 0.9s 的异常残余放大/悬浮/纵轴偏移自动回正。
    /// </summary>
    private static void MonitorAndHealStuckCardPoseAndZoom(BoardManager bm, float now)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)
                || Data.IsStorageOpen
                || bm.IsRecapViewOpen
                || bm.IsBoardFlipped
                || bm.IsUpdatingBoard
                || bm.StorageMoving
                || CardController.IsAnyCardDragging
                || ClientLifecycleTruth.IsNewDayTransitionActiveOrPending())
            {
                _uafPoseDriftObservedSince.Clear();
                return;
            }

            var dict = Data.CardAndSkillLookup?.CardControllerDictionary;
            if (dict == null || dict.Count == 0)
            {
                _uafPoseDriftObservedSince.Clear();
                return;
            }

            ERunState runState = Data.CurrentState?.StateName ?? ERunState.Choice;
            bool inCombat = runState is ERunState.Combat or ERunState.PVPCombat;
            bool inPedestal = runState == ERunState.Pedestal;
            var curEncCtrl = Data.CurrentEncounterController;

            _uafSeenZombieIdsScratch.Clear();
            _uafHoverResetScratch.Clear();

            foreach (var kv in dict)
            {
                CardController cc = kv.Value;
                if (!IsUnityObjectAlive(cc)) continue;
                if (cc is not ItemController && cc is not EncounterController) continue;
                if (inCombat && cc is EncounterController) continue;
                if (ReferenceEquals(cc, curEncCtrl)) continue;
                if (!cc.gameObject.activeInHierarchy || cc.transform.parent == null) continue;
                if (cc.IsPurchasedFromClick || cc.IsLockedToSocket || IsCardControllerHasVisualProxySafe(cc)) continue;
                if (cc is ItemController ic && ic.IsDragging) continue;
                if (_w5CardCtrlMoveSequenceField?.GetValue(cc) != null) continue;
                if (cc.HoveredTooltipIsLocked()) continue;

                bool legitimatelyHovered = cc.IsCursorOverCard && IsCardCurrentlyShownInTooltip(cc);
                if (legitimatelyHovered) continue;

                int instId = cc.transform.GetInstanceID();
                if (_uafCardTriggerTweenActiveUntil.TryGetValue(instId, out float activeUntil))
                {
                    if (now < activeUntil) continue;
                    _uafCardTriggerTweenActiveUntil.Remove(instId);
                }

                bool staleHover = cc.IsHovering;
                Vector3 expectedScale = ResolveExpectedCardScale(cc);
                bool badScale = (cc.transform.localScale - expectedScale).sqrMagnitude > 0.01f;
                Vector3 expectedLocal = cc.GetDestinationOffset();
                bool posDrifted = (!inPedestal || cc is EncounterController)
                    && (cc.transform.localPosition - expectedLocal).sqrMagnitude > 0.04f;

                if (!staleHover && !badScale && !posDrifted) continue;

                _uafSeenZombieIdsScratch.Add(instId);
                if (!_uafPoseDriftObservedSince.TryGetValue(instId, out float since))
                {
                    _uafPoseDriftObservedSince[instId] = now;
                }
                else if ((now - since) >= UafCardPoseDriftGraceSec)
                {
                    _uafHoverResetScratch.Add(cc);
                    _uafPoseDriftObservedSince.Remove(instId);
                }
            }

            if (_uafPoseDriftObservedSince.Count > 0)
            {
                _uafStaleKeyPruneScratch.Clear();
                foreach (var kv in _uafPoseDriftObservedSince)
                {
                    if (!_uafSeenZombieIdsScratch.Contains(kv.Key))
                        _uafStaleKeyPruneScratch.Add(kv.Key);
                }
                for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
                {
                    _uafPoseDriftObservedSince.Remove(_uafStaleKeyPruneScratch[i]);
                }
            }

            for (int i = 0; i < _uafHoverResetScratch.Count; i++)
            {
                ForceRestoreCardPoseToSocket(_uafHoverResetScratch[i], hideTooltips: false, "SteadyStatePoseHeal");
            }
            _uafHoverResetScratch.Clear();
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R11] MonitorAndHealStuckCardPoseAndZoom 异常: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  R12 实现：实机三槽叠图 / 铜银框错叠 / 立绘与黄皇冠残留四层根治
    // ════════════════════════════════════════════════════════════════════════

    private static bool IsBoardProcessingCardSizePresentationChanges(BoardManager bm)
    {
        if (!IsUnityObjectAlive(bm) || _uafBmProcessingSizeChangeField == null) return false;
        try
        {
            return _uafBmProcessingSizeChangeField.GetValue(bm) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// R12a：原版 CardAndSkillLookup.AddCardController 直接覆写 _cardControllerDictionary[cardInstance] = cardController，
    /// 当 BoardManager.SpawnCards 跨 await 并发重入为同一批 3 张活卡各生成一套控制器时，被覆盖的前一套旧控制器
    /// 未经 Cleanup() 即脱出字典却仍活跃焊在原坐标上形成像素级双卡叠罗汉。
    /// 在覆写发生前同步摘除并安全回收被挤出的旧同卡/同 InstanceId 控制器（避让英雄立绘、当前主立绘、拖拽/融合与 Tiny 切框态）。
    /// </summary>
    private static void UpperAreaLookupAddCardControllerPrefix(
        TheBazaar.Tooltips.CardAndSkillLookup __instance,
        Card cardInstance,
        CardController cardController)
    {
        if (_uafInR12Evict || __instance == null || cardInstance == null || !IsUnityObjectAlive(cardController))
            return;

        try
        {
            if (_uafLookupDictField?.GetValue(__instance) is not Dictionary<Card, CardController> dict || dict.Count == 0)
                return;

            var bm = GameInspector.GetBoardManagerCached() as BoardManager;
            bool processingSizeChange = IsBoardProcessingCardSizePresentationChanges(bm);

            _uafLookupStaleKeysScratch.Clear();
            CardController displacedSameKey = null;
            if (dict.TryGetValue(cardInstance, out var existingSame) && IsUnityObjectAlive(existingSame) && !ReferenceEquals(existingSame, cardController))
            {
                displacedSameKey = existingSame;
            }

            InstanceId incomingId = cardInstance.InstanceId;
            foreach (var kv in dict)
            {
                if (ReferenceEquals(kv.Key, cardInstance)) continue;
                if (kv.Key != null && kv.Key.InstanceId == incomingId)
                {
                    _uafLookupStaleKeysScratch.Add(kv.Key);
                }
            }

            if (displacedSameKey == null && _uafLookupStaleKeysScratch.Count == 0)
                return;

            _uafInR12Evict = true;
            try
            {
                if (displacedSameKey != null)
                {
                    TryEvictDisplacedControllerOnAdd(bm, cardInstance, displacedSameKey, processingSizeChange, "R12a.SameCardOverwrite");
                }

                for (int i = 0; i < _uafLookupStaleKeysScratch.Count; i++)
                {
                    Card staleKey = _uafLookupStaleKeysScratch[i];
                    if (dict.TryGetValue(staleKey, out var staleCtrl))
                    {
                        dict.Remove(staleKey);
                        if (IsUnityObjectAlive(staleCtrl) && !ReferenceEquals(staleCtrl, cardController) && !ReferenceEquals(staleCtrl, displacedSameKey))
                        {
                            TryEvictDisplacedControllerOnAdd(bm, staleKey, staleCtrl, processingSizeChange, "R12a.SameInstIdOverwrite");
                        }
                    }
                }
            }
            finally
            {
                _uafLookupStaleKeysScratch.Clear();
                _uafInR12Evict = false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R12a] AddCardControllerPrefix 异常: " + ex.Message);
        }
    }

    private static void TryEvictDisplacedControllerOnAdd(
        BoardManager bm,
        Card oldCard,
        CardController oldCtrl,
        bool processingSizeChange,
        string reason)
    {
        if (!IsUnityObjectAlive(oldCtrl)) return;
        if (oldCtrl is SocketEffectController) return;
        if (oldCtrl is EncounterController ec && ec.IsHeroPortrait) return;
        if (ReferenceEquals(oldCtrl, Data.CurrentEncounterController)) return;
        if (IsPortraitAnchoredController(bm, oldCtrl)) return;
        if (processingSizeChange && oldCtrl is ItemController) return;
        if (IsCardInCardsForFuse(bm, oldCard) || IsCardCurrentlyDragging(oldCard, oldCtrl)) return;

        // 注意：只清理旧控制器，绝不调用 Data.CardAndSkillLookup.RemoveCardController(oldCard) 误删新写入槽位，
        // 也不调用 Data.CardRemoval.RemoveCard 干扰新卡流程；直接释放旧控制器自身视觉与入池！
        try
        {
            UnlockLockedTooltipIfCardMatches(oldCard, oldCtrl, reason);
            try { oldCtrl.transform.DOKill(); } catch { }
            try { _uafBmRemoveCardFromAnimQueuesMethod?.Invoke(bm, new object[] { oldCtrl }); } catch { }
            try { Data.CardControllerToBoardTarget?.Remove(oldCtrl); } catch { }
            try { Data.CardControllerToSocketTransforms?.Remove(oldCtrl); } catch { }
            try { oldCtrl.ClearSocketController(); } catch { }
            try { oldCtrl.SetArtLayerDefault(); } catch { }

            if (oldCtrl is RewardController rc)
            {
                try { _w5RewardWasPurchasedField?.SetValue(rc, false); } catch { }
                try { _w5RewardHideCompleteField?.SetValue(rc, true); } catch { }
                try { _rewardHideCompleteField?.SetValue(rc, true); } catch { }
                try { rc.ShowCard(false); } catch { }
                try { rc.ResetRig(); } catch { }
            }
            else
            {
                try { oldCtrl.Cleanup(); } catch { }
                try { oldCtrl.ResetRig(); } catch { }
            }

            GameObject go = oldCtrl.gameObject;
            if (IsUnityObjectAlive(go))
            {
                try { go.PoolObject(setActive: false); }
                catch
                {
                    try { go.SetActive(false); } catch { }
                }
                if (go.activeSelf)
                {
                    try { go.SetActive(false); } catch { }
                }
            }

            if (oldCtrl is RewardController rcPooled)
            {
                try { _w5RewardHideCompleteField?.SetValue(rcPooled, false); } catch { }
                try { _rewardHideCompleteField?.SetValue(rcPooled, false); } catch { }
                try { _w5RewardWasPurchasedField?.SetValue(rcPooled, false); } catch { }
                try { _w5RcRevealCompleteField?.SetValue(rcPooled, false); } catch { }
            }

            int cnt = Interlocked.Increment(ref _uafR12DuplicateEvictedCount);
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][R12a] 拦截到 CardAndSkillLookup 覆写同卡控制器 ({reason}, inst={oldCard?.InstanceId.Value ?? "?"}, type={oldCtrl.GetType().Name})，已同步驱逐旧双影控制器 (total={cnt})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[UpperAreaRootFix][R12a] 驱逐旧控制器异常({reason}): " + ex.Message);
        }
    }

    private static void ClearEncounterSetupGeneration(EncounterController ec)
    {
        if (ec == null) return;
        var box = _uafEcSetupGenTable.GetOrCreateValue(ec);
        box.Gen++;
        box.HasSetupCard = false;
        box.ActiveCardRef = null;
    }

    private static void RecordEncounterSetupCard(EncounterController ec, Card cardData)
    {
        if (ec == null) return;
        var box = _uafEcSetupGenTable.GetOrCreateValue(ec);
        int nextGen = ++box.Gen;
        box.HasSetupCard = cardData != null;
        box.ActiveCardRef = cardData != null ? new WeakReference<Card>(cardData) : null;
        if (cardData != null)
        {
            var owner = _uafEcPendingCardSetupTable.GetOrCreateValue(cardData);
            owner.ControllerRef = new WeakReference<EncounterController>(ec);
            owner.ExpectedGen = nextGen;
        }
    }

    private static bool IsGameObjectInPoolSafe(GameObject go)
    {
        if (!IsUnityObjectAlive(go)) return true;
        try
        {
            var poolable = go.GetComponent<Poolable>();
            return poolable != null && poolable.InPool;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasSpineAnimatedPortraitComponent(GameObject go)
    {
        if (!IsUnityObjectAlive(go)) return false;
        try
        {
            if (_uafSpineSkeletonAnimType != null && go.GetComponentInChildren(_uafSpineSkeletonAnimType, true) != null)
                return true;
            if (_uafSpineSkeletonPartsType != null && go.GetComponentInChildren(_uafSpineSkeletonPartsType, true) != null)
                return true;
        }
        catch { }
        return false;
    }

    private static void DetachAndPoolOrDestroyChildSafe(GameObject childGo, bool preferDestroy)
    {
        if (!IsUnityObjectAlive(childGo)) return;
        try { childGo.transform.SetParent(null, worldPositionStays: false); } catch { }
        if (!preferDestroy)
        {
            try
            {
                var poolable = childGo.GetComponent<Poolable>();
                if (poolable != null)
                {
                    if (!poolable.InPool)
                    {
                        childGo.PoolObject(setActive: false);
                    }
                    else if (childGo.activeSelf)
                    {
                        childGo.SetActive(false);
                    }
                    return;
                }
            }
            catch { }
        }
        try { UnityEngine.Object.Destroy(childGo); } catch { }
    }

    /// <summary>
    /// R12c：彻底净化 EncounterController 的立绘 SpriteRenderer、动态 Spine 立绘与底部 Banner 子树：
    ///   1. 强制清 portrait.sprite = null 并失活 portrait.gameObject，根除无立绘卡（如 Armory）复用后透出旧卡立绘；
    ///   2. 销毁 _currentAnimatedPortraitInstance 并清扫 portrait.transform.parent 下任何脱管残留的 Spine 动态立绘子物体；
    ///   3. 先 SetParent(null) 再归池 encounterBanner，并清扫 myAnimator.transform 下任何脱管残留的 Poolable Banner 子物体。
    /// </summary>
    private static void SanitizeEncounterControllerVisuals(EncounterController ec, bool isCleanup)
    {
        if (!IsUnityObjectAlive(ec)) return;
        int cleaned = 0;

        try
        {
            GameObject cardVisGo = _uafEcCardVisualsField?.GetValue(ec) as GameObject;
            GameObject probeGo = _uafEcBannerProbeField?.GetValue(ec) as GameObject;
            var bgRend = _uafEcBackgroundRendererField?.GetValue(ec) as Renderer;
            Transform bgTr = IsUnityObjectAlive(bgRend) ? bgRend.transform : null;

            var portraitSr = _uafEcPortraitField?.GetValue(ec) as SpriteRenderer;
            Transform portraitParent = null;
            if (IsUnityObjectAlive(portraitSr))
            {
                if (portraitSr.sprite != null)
                {
                    portraitSr.sprite = null;
                    cleaned++;
                }
                if (portraitSr.gameObject.activeSelf)
                {
                    portraitSr.gameObject.SetActive(false);
                }
                portraitParent = portraitSr.transform.parent;
            }

            if (_uafEcAnimatedPortraitField?.GetValue(ec) is GameObject animGo && IsUnityObjectAlive(animGo))
            {
                _uafEcAnimatedPortraitField.SetValue(ec, null);
                DetachAndPoolOrDestroyChildSafe(animGo, preferDestroy: true);
                cleaned++;
            }

            // 清扫 portrait.transform.parent 下残留的脱管 Spine 动态立绘实例（严格排除 portrait / cardVisuals / probe / background 及任何主体视觉祖先链）
            var myAnim = _uafEcMyAnimatorField?.GetValue(ec) as Animator;
            Transform bannerHost = IsUnityObjectAlive(myAnim) ? myAnim.transform : ec.transform;
            Transform cardVisTr = IsUnityObjectAlive(cardVisGo) ? cardVisGo.transform : null;
            Transform ecTr = ec.transform;
            if (IsUnityObjectAlive(portraitParent))
            {
                for (int i = portraitParent.childCount - 1; i >= 0; i--)
                {
                    Transform child = portraitParent.GetChild(i);
                    if (!IsUnityObjectAlive(child)) continue;
                    if (child == ecTr) continue;
                    if (IsUnityObjectAlive(portraitSr) && (child == portraitSr.transform || portraitSr.transform.IsChildOf(child))) continue;
                    GameObject cgo = child.gameObject;
                    if (ReferenceEquals(cgo, cardVisGo) || ReferenceEquals(cgo, probeGo)) continue;
                    if (cardVisTr != null && cardVisTr.IsChildOf(child)) continue;
                    if (bgTr != null && (child == bgTr || bgTr.IsChildOf(child))) continue;
                    if (cgo.GetComponent<CardController>() != null) continue;
                    // 仅清理确认携带 Spine 骨骼组件的动态立绘实例，绝不误毁其他非 Spine 视觉子件
                    if (HasSpineAnimatedPortraitComponent(cgo))
                    {
                        DetachAndPoolOrDestroyChildSafe(cgo, preferDestroy: true);
                        cleaned++;
                    }
                }
            }

            // 先脱离父节点再归池 encounterBanner，杜绝归池后的黄皇冠 Banner 仍挂在 myAnimator.transform 下
            if (_uafEcBannerField?.GetValue(ec) is GameObject bannerGo && IsUnityObjectAlive(bannerGo))
            {
                _uafEcBannerField.SetValue(ec, null);
                DetachAndPoolOrDestroyChildSafe(bannerGo, preferDestroy: false);
                cleaned++;
            }

            // 清扫 myAnimator.transform 下脱管残留的 Poolable Banner（严格跳过 cardVisuals / probe / portrait / background 及任何祖先链）
            if (IsUnityObjectAlive(bannerHost))
            {
                for (int i = bannerHost.childCount - 1; i >= 0; i--)
                {
                    Transform child = bannerHost.GetChild(i);
                    if (!IsUnityObjectAlive(child)) continue;
                    if (child == ecTr) continue;
                    GameObject cgo = child.gameObject;
                    if (ReferenceEquals(cgo, cardVisGo) || ReferenceEquals(cgo, probeGo)) continue;
                    if (cardVisTr != null && cardVisTr.IsChildOf(child)) continue;
                    if (IsUnityObjectAlive(portraitSr) && (child == portraitSr.transform || child == portraitParent || portraitSr.transform.IsChildOf(child))) continue;
                    if (bgTr != null && (child == bgTr || bgTr.IsChildOf(child))) continue;
                    if (cgo.GetComponent<CardController>() != null || HasSpineAnimatedPortraitComponent(cgo)) continue;
                    if (cgo.GetComponent<Poolable>() != null)
                    {
                        DetachAndPoolOrDestroyChildSafe(cgo, preferDestroy: false);
                        cleaned++;
                    }
                }
            }

            if (cleaned > 0)
            {
                Interlocked.Add(ref _uafR12VisualChildrenSanitizedCount, cleaned);
                if (!isCleanup)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[UpperAreaRootFix][R12c] EncounterController 复用前已净化 {cleaned} 个残留立绘/Banner 节点 (go={ec.name})");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][R12c] SanitizeEncounterControllerVisuals 异常: " + ex.Message);
        }
    }

    private static void UpperAreaEncounterHideBannerPrefix(EncounterController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            if (_uafEcBannerField?.GetValue(__instance) is GameObject bannerGo && IsUnityObjectAlive(bannerGo))
            {
                // 在原版 encounterBanner.PoolObject() 之前先脱离父节点，避免归池 Banner 滞留原卡子树
                bannerGo.transform.SetParent(null, worldPositionStays: false);
            }
        }
        catch { }
    }

    private static void UpperAreaEncounterCleanupPostfix(EncounterController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            ClearEncounterSetupGeneration(__instance);
            SanitizeEncounterControllerVisuals(__instance, isCleanup: true);
        }
        catch { }
    }

    private static void UpperAreaEncounterSetupSanitizePrefix(EncounterController __instance, Card cardData)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            RecordEncounterSetupCard(__instance, cardData);
            SanitizeEncounterControllerVisuals(__instance, isCleanup: false);
        }
        catch { }
    }

    /// <summary>
    /// R12c（根治 Setup(A) → Cleanup → Setup(B) 跨代晚醒覆写）：
    /// 排在最外层（Priority.Last，位于 H-6 fallback 之后）校验该 cardData 绑定的 EncounterController 是否仍处于同一 Setup 代际且未归池；
    /// 若已归池或已复用为其他 Card，直接返回 null，由原版 EncounterController.cs:487 自然跳过 SetupEncounterController。
    /// </summary>
    [HarmonyPriority(Priority.Last)]
    private static void UpperAreaEncounterLoadDataStaleGuardPostfix(
        Card cardData,
        ref Task<TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO> __result)
    {
        try
        {
            if (__result == null || cardData == null) return;
            if (!_uafEcPendingCardSetupTable.TryGetValue(cardData, out var owner) || owner?.ControllerRef == null)
                return;
            __result = WrapEncounterLoadDataStaleGuardAsync(__result, cardData, owner.ControllerRef, owner.ExpectedGen);
        }
        catch { }
    }

    private static async Task<TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO> WrapEncounterLoadDataStaleGuardAsync(
        Task<TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO> innerTask,
        Card cardData,
        WeakReference<EncounterController> ecRef,
        int expectedGen)
    {
        var asset = innerTask != null ? await innerTask : null;
        if (asset == null) return null;

        try
        {
            if (ecRef == null || !ecRef.TryGetTarget(out var ec) || !IsUnityObjectAlive(ec)
                || IsGameObjectInPoolSafe(ec.gameObject))
            {
                Interlocked.Increment(ref _uafR12StaleSetupBlockedCount);
                return null;
            }
            if (!_uafEcSetupGenTable.TryGetValue(ec, out var box)
                || box.Gen != expectedGen
                || !ReferenceEquals(ec.CardData, cardData))
            {
                Interlocked.Increment(ref _uafR12StaleSetupBlockedCount);
                return null;
            }
        }
        catch { }
        return asset;
    }

    private static void UpperAreaEncounterCreatePvpSkinPrefix(EncounterController __instance, out int __state)
    {
        __state = 0;
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            var box = _uafEcSetupGenTable.GetOrCreateValue(__instance);
            __state = box.Gen;
        }
        catch { }
    }

    private static void UpperAreaEncounterCreatePvpSkinPostfix(
        EncounterController __instance,
        int __state,
        ref Task<TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO> __result)
    {
        try
        {
            if (__result == null || !IsUnityObjectAlive(__instance)) return;
            __result = WrapEncounterPvpSkinStaleGuardAsync(__result, __instance, __state);
        }
        catch { }
    }

    private static async Task<TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO> WrapEncounterPvpSkinStaleGuardAsync(
        Task<TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO> innerTask,
        EncounterController ec,
        int expectedGen)
    {
        var asset = innerTask != null ? await innerTask : null;
        if (asset == null) return null;

        try
        {
            if (!IsUnityObjectAlive(ec) || IsGameObjectInPoolSafe(ec.gameObject))
            {
                Interlocked.Increment(ref _uafR12StaleSetupBlockedCount);
                return null;
            }
            if (_uafEcSetupGenTable.TryGetValue(ec, out var box) && box.Gen != expectedGen)
            {
                Interlocked.Increment(ref _uafR12StaleSetupBlockedCount);
                return null;
            }
        }
        catch { }
        return asset;
    }

    private static bool UpperAreaEncounterSetupControllerSanitizePrefix(
        EncounterController __instance,
        TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO encounterData,
        ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance))
            {
                __result = Task.CompletedTask;
                return false;
            }

            // R12c 异步防串台守卫：
            // 1) 严禁用 CardData==null 拦截：BoardBuilder.LoadHeroPortraitAsync 会在 SetupHero() 之前直接调 SetupEncounterController(encounterData)，
            //    此时 IsHeroPortrait==false 且 CardData==null，必须放行英雄立绘装配！
            // 2) 仅拦截：① 已归池实例（Poolable.InPool==true）；② 通过 Setup(Card) 记录了绑定卡但当前 CardData 已不再匹配的晚醒旧回调。
            bool staleBoundCard = false;
            if (_uafEcSetupGenTable.TryGetValue(__instance, out var box) && box.HasSetupCard)
            {
                Card expectedCard = null;
                box.ActiveCardRef?.TryGetTarget(out expectedCard);
                staleBoundCard = expectedCard == null || !ReferenceEquals(__instance.CardData, expectedCard);
            }

            if (IsGameObjectInPoolSafe(__instance.gameObject) || staleBoundCard)
            {
                Interlocked.Increment(ref _uafR12StaleSetupBlockedCount);
                __result = Task.CompletedTask;
                return false;
            }

            // 进入原版 SetupEncounterController 前再次确保旧 portrait.sprite 与孤儿 Spine/Banner 已彻底净化
            SanitizeEncounterControllerVisuals(__instance, isCleanup: false);
        }
        catch { }
        return true;
    }

    // ── R12d：ItemVisualsController & SkillController 横向触类旁通（框体防叠与异步代际守卫） ──

    private static void SweepDuplicatePoolableFramesUnderAnchor(Transform anchor, GameObject keepPrimary, GameObject keepSecondary, string tag)
    {
        if (!IsUnityObjectAlive(anchor)) return;
        int swept = 0;
        for (int i = anchor.childCount - 1; i >= 0; i--)
        {
            Transform child = anchor.GetChild(i);
            if (!IsUnityObjectAlive(child)) continue;
            GameObject cgo = child.gameObject;
            if (ReferenceEquals(cgo, keepPrimary) || ReferenceEquals(cgo, keepSecondary)) continue;
            if (cgo.GetComponent<Poolable>() != null)
            {
                DetachAndPoolOrDestroyChildSafe(cgo, preferDestroy: false);
                swept++;
            }
        }
        if (swept > 0)
        {
            Interlocked.Add(ref _uafR12VisualChildrenSanitizedCount, swept);
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[UpperAreaRootFix][R12d] {tag} 已清扫 {swept} 个冗余叠层 Poolable 框体 (anchor={anchor.name})");
        }
    }

    private static void UpperAreaItemVisualsSetTierPrefix(
        TheBazaar.Game.CardFrames.ItemVisualsController __instance,
        ETier tier,
        out int __state)
    {
        __state = 0;
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            var box = _uafItemFrameGenTable.GetOrCreateValue(__instance);
            __state = ++box.Gen;
        }
        catch { }
    }

    private static void UpperAreaItemVisualsSetTierPostfix(
        TheBazaar.Game.CardFrames.ItemVisualsController __instance,
        int __state,
        ref Task __result)
    {
        try
        {
            if (__result == null || !IsUnityObjectAlive(__instance) || __state == 0) return;
            __result = WrapItemVisualsSetTierTask(__result, __instance, __state);
        }
        catch { }
    }

    private static async Task WrapItemVisualsSetTierTask(
        Task innerTask,
        TheBazaar.Game.CardFrames.ItemVisualsController ivc,
        int expectedGen)
    {
        if (innerTask != null)
        {
            await innerTask;
        }
        try
        {
            if (!IsUnityObjectAlive(ivc)) return;
            var anchor = _uafIvcFrameAnchorField?.GetValue(ivc) as Transform;
            var curFrame = _uafIvcCurrentFrameField?.GetValue(ivc) as GameObject;
            var curBack = _uafIvcCurrentBackField?.GetValue(ivc) as GameObject;
            if (_uafItemFrameGenTable.TryGetValue(ivc, out var box) && box.Gen != expectedGen)
            {
                // 已有更新一代的 SetCardTierAsset 抢先启动：若 currentFrame 仍是旧代误挂，不破坏新代，仅清扫多余叠框
                SweepDuplicatePoolableFramesUnderAnchor(anchor, curFrame, curBack, "ItemVisuals.SetCardTierAsset(Stale)");
                return;
            }
            SweepDuplicatePoolableFramesUnderAnchor(anchor, curFrame, curBack, "ItemVisuals.SetCardTierAsset");
        }
        catch { }
    }

    private static void UpperAreaItemVisualsCleanupPostfix(TheBazaar.Game.CardFrames.ItemVisualsController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            var box = _uafItemFrameGenTable.GetOrCreateValue(__instance);
            box.Gen++;
            var anchor = _uafIvcFrameAnchorField?.GetValue(__instance) as Transform;
            var curFrame = _uafIvcCurrentFrameField?.GetValue(__instance) as GameObject;
            var curBack = _uafIvcCurrentBackField?.GetValue(__instance) as GameObject;
            SweepDuplicatePoolableFramesUnderAnchor(anchor, curFrame, curBack, "ItemVisuals.Cleanup");
        }
        catch { }
    }

    private static void UpperAreaSkillSetupSanitizePrefix(SkillController __instance, out int __state)
    {
        __state = 0;
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            var box = _uafSkillFrameGenTable.GetOrCreateValue(__instance);
            __state = ++box.Gen;
            if (_uafSkillCurrentFrameField?.GetValue(__instance) is GameObject oldFrame && IsUnityObjectAlive(oldFrame))
            {
                _uafSkillCurrentFrameField.SetValue(__instance, null);
                DetachAndPoolOrDestroyChildSafe(oldFrame, preferDestroy: false);
            }
            SweepDuplicatePoolableFramesUnderAnchor(__instance.TokenAnchor, null, null, "SkillController.Setup(Pre)");
        }
        catch { }
    }

    private static void UpperAreaSkillSetupSanitizePostfix(SkillController __instance, int __state, ref Task __result)
    {
        try
        {
            if (__result == null || !IsUnityObjectAlive(__instance)) return;
            __result = WrapSkillFrameSanitizeTask(__result, __instance, "SkillController.Setup");
        }
        catch { }
    }

    private static void UpperAreaSkillUpdateCardSanitizePostfix(SkillController __instance, ref Task __result)
    {
        try
        {
            if (__result == null || !IsUnityObjectAlive(__instance)) return;
            __result = WrapSkillFrameSanitizeTask(__result, __instance, "SkillController.UpdateCard");
        }
        catch { }
    }

    private static async Task WrapSkillFrameSanitizeTask(Task innerTask, SkillController sc, string tag)
    {
        if (innerTask != null)
        {
            await innerTask;
        }
        try
        {
            if (!IsUnityObjectAlive(sc)) return;
            var curFrame = _uafSkillCurrentFrameField?.GetValue(sc) as GameObject;
            SweepDuplicatePoolableFramesUnderAnchor(sc.TokenAnchor, curFrame, null, tag);
        }
        catch { }
    }
}
