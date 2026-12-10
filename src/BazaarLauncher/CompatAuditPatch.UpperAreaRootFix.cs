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
    private const float UafZombieDictCtrlGraceSec = 1.5f;
    private const float UafOrphanSubtreeGraceSec = 1.2f;
    private const float UafRewardCleanupZombieTimeoutSec = 1.0f;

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
    private static MethodInfo _uafGameSimHandlerHandleMethod;
    private static PropertyInfo _uafPedestalCanHandleUpgradeProp;

    // ── Layer 2：双 SetState 去重 & EncounterPicker 死锁破除 ──────────────────
    private static Type _uafLastSetStateType;
    private static string _uafLastSetStateSimMsgId;
    private static float _uafLastSetStateUnscaledTime = -999f;

    private static MethodInfo _uafPickerOnPlayableCompleteMethod;
    private static MethodInfo _uafPickerEndLoopAwaitMethod;
    private static FieldInfo _uafPickerEndLoopTimeField;
    private static MethodInfo _uafPdPlayMethod;
    private static MethodInfo _uafTiIsProcessingSetter;
    private static MethodInfo _uafToIsProcessingSetter;
    private static MethodInfo _uafTiShowBoardStateMethod;
    private static MethodInfo _uafTiShowEncounterCarpetMethod;
    private static MethodInfo _uafBmRevealBoardButtonsMethod;
    private static MethodInfo _uafBmRefreshFusionMethod;
    private static MethodInfo _uafBmCleanUpOppSocketsMethod;
    private static MethodInfo _uafVfxGenerateNonCombatMethod;
    private static FieldInfo _uafBmIsBoardStatePresLoadingField;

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
    private static float _uafAnomalyObservedSince = -1f;
    private static float _uafLastRespawnUnscaled = -999f;
    private static float _uafLastReconcileUnscaled = -999f;
    private static float _uafLastStateDesyncFixUnscaled = -999f;
    private static bool _uafRespawnInFlight;
    private static ERunState? _uafLastObservedRunState;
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

    private struct TrackedRewardCleanup
    {
        public WeakReference<RewardController> Ref;
        public float ObservedSince;
        public bool WasPurchased;
    }

    private static readonly HashSet<Card> _uafLiveEntityRefsScratch = new(ReferenceEqualityComparer<Card>.Instance);
    private static readonly HashSet<CardController> _uafDictCtrlRefsScratch = new(ReferenceEqualityComparer<CardController>.Instance);
    private static readonly List<KeyValuePair<Card, CardController>> _uafDictSnapshotScratch = new(32);
    private static readonly HashSet<int> _uafSeenZombieIdsScratch = new();
    private static readonly List<int> _uafStaleKeyPruneScratch = new(16);
    private static readonly Dictionary<int, float> _uafStaleDictCtrlObservedSince = new();
    private static readonly Dictionary<int, float> _uafOrphanSubtreeObservedSince = new();
    private static readonly Dictionary<int, TrackedRewardCleanup> _uafTrackedRewardCleanups = new();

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

    // 诊断计数
    private static int _uafSerializedQueuedCount;
    private static int _uafDedupedSetStateCount;
    private static int _uafPickerDeadlockBrokenCount;
    private static int _uafStashGenAbortedCount;
    private static int _uafInvariantRespawnCount;
    private static int _uafInvariantHealCount;
    private static int _uafSelectionUnlockCount;
    private static int _uafZombieDictEvictedCount;
    private static int _uafOrphanSubtreeEvictedCount;
    private static int _uafRewardCleanupEvictedCount;
    private static int _uafLockedTooltipPreUnlockCount;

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
        _uafAnomalyObservedSince = -1f;
        _uafLastRespawnUnscaled = -999f;
        _uafLastReconcileUnscaled = -999f;
        _uafLastStateDesyncFixUnscaled = -999f;
        _uafRespawnInFlight = false;
        _uafLastObservedRunState = null;
        _uafRespawnAttemptsByKey.Clear();
        _uafStateDesyncAttempts.Clear();
        _uafStaleDictCtrlObservedSince.Clear();
        _uafOrphanSubtreeObservedSince.Clear();
        _uafTrackedRewardCleanups.Clear();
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
            _uafPedestalCanHandleUpgradeProp = typeof(PedestalState).GetProperty("CanHandleCurrentUpgradeMessage", anyInst);

            var gshType = GameInspector.FindTypeSafe("TheBazaar.GameSimHandler");
            if (gshType != null)
            {
                _uafGameSimHandlerHandleMethod = AccessTools.Method(gshType, "Handle", new[] { typeof(NetMessageGameSim) });
            }

            var pickerType = typeof(EncounterPickerMapController);
            _uafPickerOnPlayableCompleteMethod = AccessTools.Method(pickerType, "OnPlayableComplete");
            _uafPickerEndLoopAwaitMethod = AccessTools.Method(pickerType, "EndLoopAwait", Type.EmptyTypes);
            _uafPickerEndLoopTimeField = pickerType.GetField("endLoopTime", anyInst);

            var tiType = typeof(TransitionInComponent);
            _uafTiIsProcessingSetter = tiType.GetProperty("IsProcessing", anyInst)?.GetSetMethod(nonPublic: true);
            _uafTiShowBoardStateMethod = AccessTools.Method(tiType, "ShowBoardState", Type.EmptyTypes);
            _uafTiShowEncounterCarpetMethod = AccessTools.Method(tiType, "ShowEncounterCarpet", Type.EmptyTypes);
            _tiEncounterPickerModelField ??= tiType.GetField("_encounterPickerDataModel", anyInst);
            _tiAltEncounterPickerModelField ??= tiType.GetField("_alternateEncounterPickerDataModel", anyInst);

            var toType = typeof(TransitionOutComponent);
            _uafToIsProcessingSetter = toType.GetProperty("IsProcessing", anyInst)?.GetSetMethod(nonPublic: true);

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

            var tipParentType = typeof(TooltipParentComponent);
            _uafTooltipPrimaryCtrlProp = tipParentType.GetProperty("CardTooltipController", anyInst);
            _uafTooltipSecondaryCtrlProp = tipParentType.GetProperty("SecondaryCardTooltipController", anyInst);
            var tipCtrlType = typeof(CardTooltipController);
            _uafTooltipCurrentCardField = tipCtrlType.GetField("_currentCard", anyInst);
            _uafTooltipCurrentCardProp = tipCtrlType.GetProperty("CurrentCard", anyInst);
            _uafCardCtrlIsLockedSetter = typeof(CardController)
                .GetProperty(nameof(CardController.IsLockedToSocket), anyInst)?
                .GetSetMethod(nonPublic: true);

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
                patcher.TryPatchMethod(
                    lvlVisOnStateChanged,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaLevelUpVisualOnStateChangedPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.LevelUpVisualController.OnStateChanged");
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
                patcher.TryPatchMethod(
                    pickerEndLoop,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaPickerEndLoopPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.EncounterPickerMapController.EndLoop");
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

            // R3：RewardController.OnCardPurchased / Cleanup 脱管超时追踪（消灭 _wasPurchased 跳过 PoolObject 与 10s 死等）
            var rcOnPurchased = AccessTools.Method(rcType, nameof(RewardController.OnCardPurchased), Type.EmptyTypes);
            if (rcOnPurchased != null)
            {
                patcher.TryPatchMethod(
                    rcOnPurchased,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaRewardOnCardPurchasedPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.RewardController.OnCardPurchased");
            }

            var rcCleanup = AccessTools.Method(rcType, nameof(RewardController.Cleanup), Type.EmptyTypes);
            if (rcCleanup != null)
            {
                patcher.TryPatchMethod(
                    rcCleanup,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaRewardCleanupPostfix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.RewardController.Cleanup");
            }

            // R4：BoardManager.OnCardDisposed(List<Card>) 销毁前预解锁被锁定的检视卡，杜绝 2.1x 放大卡焊死左侧
            var bmOnCardDisposed = AccessTools.Method(bmType, "OnCardDisposed", new[] { typeof(List<Card>) });
            if (bmOnCardDisposed != null)
            {
                patcher.TryPatchMethod(
                    bmOnCardDisposed,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(UpperAreaBoardOnCardDisposedPrefix)),
                    optional: true,
                    label: "Compat.UpperAreaRootFix.BoardManager.OnCardDisposed");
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
        try
        {
            while (_uafMsgQueue.Count > 0)
            {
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
                    || IsPedestalAwaitingUpgradeAnimSafe();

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

                        if (!simPending && !statePending && !handlerBusy && !pedestalWaiting)
                            break;

                        if (Time.realtimeSinceStartup - startRealtime >= UafSingleMessageTimeoutSec)
                        {
                            BazaarLauncherPlugin.Log?.LogWarning(
                                $"[UpperAreaRootFix][Layer1] 单帧消息串行等待超时 ({UafSingleMessageTimeoutSec:0.0}s)，强制放行下一帧 " +
                                $"(simPending={simPending}, statePending={statePending}, handlerBusy={handlerBusy}, pedestal={pedestalWaiting}, remaining={_uafMsgQueue.Count})");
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
            // 连续多级升级（LevelUpState -> LevelUpState）时，禁止原版 L123 按 PreviousState==LevelUpState 误关新升级横幅
            if (data != null
                && data.PreviousState?.GetType() == typeof(LevelUpState)
                && data.CurrentState?.GetType() == typeof(LevelUpState))
            {
                return false;
            }
        }
        catch { }
        return true;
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

    private static void UpperAreaPickerEndLoopPostfix(EncounterPickerMapController __instance, ref Task __result)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return;
            EncounterPickerTrackPostfix(__instance);
            __result = EnsurePickerEndLoopCompletesSafeAsync(__instance, __result);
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

    private static bool ForceCompleteSingleEncounterPicker(Component pickerComp, string reason)
    {
        if (!IsUnityObjectAlive(pickerComp)) return false;
        bool didWork = false;
        try
        {
            object dirObj = _epmcPlayableField?.GetValue(pickerComp);
            if (IsUnityObjectAlive(dirObj))
            {
                EnsurePlayableDirectorReflectionCached(dirObj.GetType());
                try { _lsuPdStopMethod?.Invoke(dirObj, null); } catch { }
                try { SetPlayableDirectorTimeSafe(dirObj, 0.0); } catch { }
                if (_uafPickerOnPlayableCompleteMethod != null)
                {
                    try { _uafPickerOnPlayableCompleteMethod.Invoke(pickerComp, new[] { dirObj }); didWork = true; } catch { }
                }
            }

            var vfxRoot = _epmcVfxRootField?.GetValue(pickerComp) as GameObject;
            if (vfxRoot != null && vfxRoot.activeSelf)
            {
                vfxRoot.SetActive(false);
                didWork = true;
            }

            try { _uafPickerEndLoopAwaitMethod?.Invoke(pickerComp, null); } catch { }
        }
        catch { }

        if (EncounterPickerMapController.IsExiting || !EncounterPickerMapController.PickerAnimationComplete)
        {
            SetEncounterPickerStaticFlagsSafe(animComplete: true, isExiting: false);
            didWork = true;
        }

        if (didWork)
        {
            int cnt = Interlocked.Increment(ref _uafPickerDeadlockBrokenCount);
            if (cnt == 1 || cnt == 5 || cnt % 20 == 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][Layer2] 强行收尾卡滞 EncounterPickerMapController ({reason}, count={cnt})");
            }
        }
        return didWork;
    }

    internal static bool ForceCompleteAllEncounterPickersOnMain(string reason, bool purgeSequenceNodes)
    {
        bool any = false;
        try
        {
            List<Component> pickers = null;
            lock (_upperAreaTrackLock)
            {
                if (_livePickerControllers.Count > 0)
                {
                    pickers = new List<Component>(_livePickerControllers);
                }
            }

            if (pickers != null)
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
                    PurgeSingleZombieModelFromProcessor(pm);
                }
                if (_tiAltEncounterPickerModelField?.GetValue(tiComp) is NodeSequenceDataModel apm)
                {
                    PurgeSingleZombieModelFromProcessor(apm);
                }
            }

            _uafPickerExitingObservedSince = -1f;
            if (any)
            {
                int cnt = Interlocked.Increment(ref _uafPickerDeadlockBrokenCount);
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

            // 暂停/弹窗/对话框打开时冻结计时并顺延基准，严禁误判超时
            bool paused = Time.timeScale <= 0.01f || __instance.DialogOpen || IsAnyNativePopupOpen();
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
                    if (_uafAnomalyObservedSince > 0f) _uafAnomalyObservedSince += pausedDelta;
                    if (_lsuStorageMovingObservedSince > 0f) _lsuStorageMovingObservedSince += pausedDelta;
                    if (_lsuIsHidingStorageObservedSince > 0f) _lsuIsHidingStorageObservedSince += pausedDelta;
                    AdvanceTrackedZombieTimestampsByPauseDelta(pausedDelta);
                }
            }
            _uafLastUnpausedTickUnscaled = now;

            if (Data.Run == null || Data.CurrentState == null)
                return;

            // 高频锁监控 1：EncounterPickerMapController.IsExiting 持续 >= 1.5s 立刻破锁
            if (EncounterPickerMapController.IsExiting)
            {
                if (_uafPickerExitingObservedSince < 0f)
                {
                    _uafPickerExitingObservedSince = now;
                }
                else if (now - _uafPickerExitingObservedSince >= UafPickerExitHardTimeoutSec)
                {
                    ForceCompleteAllEncounterPickersOnMain("UpdateMonitor:IsExiting>=1.5s", purgeSequenceNodes: true);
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

            // 以下进入稳态终态不变量自检
            ERunState dataStateName = Data.CurrentState.StateName;
            if (dataStateName != _uafLastObservedRunState)
            {
                _uafLastObservedRunState = dataStateName;
                _uafAnomalyObservedSince = -1f;
                _uafRespawnAttemptsByKey.Clear();
                _uafStateDesyncAttempts.Clear();
            }

            if (!IsSelectionRecoveryRunState(dataStateName))
            {
                _uafAnomalyObservedSince = -1f;
                return;
            }

            if (Data.IsStorageOpen
                || __instance.IsRecapViewOpen
                || CardController.IsAnyCardDragging
                || IsNewDayTransitionActiveOrPending()
                || AppState.IsWaitingForServerResponse
                || AppState.SimHandlersProcessing
                || IsSerializedNetMessageQueueBusy
                || __instance.IsBoardStatePresentationLoading
                || __instance.IsCarpetUnrolling)
            {
                _uafAnomalyObservedSince = -1f;
                return;
            }

            var curAppState = AppState.CurrentState;
            if (IsStartupAppState(curAppState))
            {
                _uafAnomalyObservedSince = -1f;
                return;
            }

            if (!Data.CanWeDisplaySequenceNodes)
            {
                return;
            }

            // R3：独立于 1.8s 正向异常聚合，凡已触发 OnCardPurchased/Cleanup 且持续活跃 >= 1.0s 的 RewardController 立即强制归池（消灭 10s 死等与光柱残留）
            SweepTimedOutRewardCleanups(__instance, now);

            bool isChoiceState = dataStateName == ERunState.Choice || dataStateName == ERunState.TournamentPvpChoice;

            // 异常 A：AppState 与 Data.CurrentState 脱节
            bool stateDesync = curAppState is RunAppState runApp && runApp.StateName != dataStateName;

            // 异常 B：过渡锁持续卡死
            bool transOutStuck = Data.TransitionOut != null && Data.TransitionOut.IsProcessing;
            bool transInStuck = Data.TransitionIn != null && Data.TransitionIn.IsProcessing;
            bool stashLockStuck = __instance.StorageMoving
                || __instance.IsHidingStorageItems
                || (HasLiveEncounterChoicesToStash(__instance)
                    && _lsuLastToggleStorageRealtime > 0f
                    && (now - _lsuLastToggleStorageRealtime) >= ZombieStashLockTimeoutSec
                    && !HasAnyActiveEncounterStashTimeline(__instance));
            bool stuckLocks = transOutStuck || transInStuck || EncounterPickerMapController.IsExiting || stashLockStuck;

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
            }

            // 异常 C：非 Choice 态滞留金色羊皮卷
            bool stuckNonChoicePicker = !isChoiceState && (
                !EncounterPickerMapController.PickerAnimationComplete
                || EncounterPickerMapController.IsExiting
                || HasAnyTrackedActivePickerVfx());

            // 异常 D：权威 Data.Entities 存在应显无主选项/奖励卡但 CardControllerDictionary 缺失对应控制器
            int expectedUpperCardCount = CollectMissingUpperAreaCards(__instance, _uafMissingCardsScratch);
            bool hasMissingControllers = _uafMissingCardsScratch.Count > 0;

            // 异常 E：揭示队列卡死，或存在隐身/缩 0/脱父/禁碰撞/Reward未Spawn 的已创建选卡
            bool hasStuckReveal = __instance.HasCardsToReveal();
            bool hasBrokenExistingCard = expectedUpperCardCount > 0 && HasAnyBrokenUpperAreaController(__instance, now);

            if (!stateDesync && !stuckLocks && !stuckNonChoicePicker && !hasMissingControllers && !hasStuckReveal && !hasBrokenExistingCard)
            {
                _uafAnomalyObservedSince = -1f;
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
                hasBrokenExistingCard);

            _uafAnomalyObservedSince = now;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix][Layer4] UpdatePostfix 异常: " + ex.Message);
        }
    }

    private static bool HasAnyTrackedActivePickerVfx()
    {
        lock (_upperAreaTrackLock)
        {
            foreach (var p in _livePickerControllers)
            {
                if (!IsUnityObjectAlive(p)) continue;
                var vfxRoot = _epmcVfxRootField?.GetValue(p) as GameObject;
                if (vfxRoot != null && vfxRoot.activeInHierarchy)
                    return true;
            }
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
            for (int i = 0; i < pending.Count; i++)
            {
                var p = pending[i];
                if (ReferenceEquals(p, card) || (p != null && p.InstanceId == card.InstanceId))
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

    private static bool HasAnyBrokenUpperAreaController(BoardManager bm, float now)
    {
        var entities = Data.Entities;
        var ctrlDict = Data.CardAndSkillLookup?.CardControllerDictionary;
        if (entities == null || ctrlDict == null) return false;

        bool withinStashGrace = (HasLiveEncounterChoicesToStash(bm) || HasAnyActiveEncounterStashTimeline(bm))
            && _lsuLastToggleStorageRealtime > 0f
            && (now - _lsuLastToggleStorageRealtime) < ZombieStashLockTimeoutSec;

        foreach (var kv in ctrlDict)
        {
            CardController ctrl = kv.Value;
            if (!IsUnityObjectAlive(ctrl) || ctrl == Data.CurrentEncounterController)
                continue;
            if (ctrl.boardSection != BazaarBoard.ESections.Opponent)
                continue;
            var cardData = ctrl.CardData;
            if (cardData == null || !entities.ContainsKey(cardData.InstanceId) || IsCardPendingRemoval(ctrl))
                continue;

            if (ctrl is EncounterController ec)
            {
                if (withinStashGrace || IsEncounterStashTimelineActivelyPlaying(ec.gameObject))
                    continue;

                if (!ec.gameObject.activeInHierarchy
                    || !ec.IsCardVisible
                    || (ec.BoxCollider != null && !ec.BoxCollider.enabled)
                    || ec.transform.parent == bm.transform
                    || ec.transform.parent == null
                    || !ec.transform.parent.gameObject.activeInHierarchy
                    || (ec.CardVisuals != null && (!ec.CardVisuals.activeSelf || IsVisualScaleCollapsed(ec.CardVisuals.transform.localScale))))
                {
                    return true;
                }
            }
            else if (ctrl is RewardController rc)
            {
                if (rc.IsPurchasedFromClick) continue;
                if (_w5RewardWasPurchasedField?.GetValue(rc) is bool pur && pur) continue;
                if (_w5RewardHideCompleteField?.GetValue(rc) is bool hid && hid) continue;

                bool revealDone = _w5RcRevealCompleteField?.GetValue(rc) is bool done && done;
                if (!rc.gameObject.activeInHierarchy
                    || !rc.IsCardVisible
                    || !revealDone
                    || (rc.BoxCollider != null && !rc.BoxCollider.enabled)
                    || IsVisualScaleCollapsed(rc.transform.localScale))
                {
                    return true;
                }
            }
            else
            {
                if (!ctrl.gameObject.activeInHierarchy
                    || !ctrl.IsCardVisible
                    || (ctrl.BoxCollider != null && !ctrl.BoxCollider.enabled)
                    || IsVisualScaleCollapsed(ctrl.transform.localScale))
                {
                    return true;
                }
            }
        }
        return false;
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
        bool hasBrokenExistingCard)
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
                Interlocked.Increment(ref _uafInvariantHealCount);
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
            }

            ReconcileBoardAndSelectionVisibilityOnMain("UpperAreaTerminalInvariant", allowRevealRetry: true, allowForceRevealStranded: true);
            if (dataStateName is ERunState.Choice or ERunState.TournamentPvpChoice)
            {
                NormalizeChoiceSocketsDeterministic(bm, cardsOrNull: null, reason: "UpperAreaTerminalInvariant");
            }
            actions.Append("ReconcileVisuals;");
        }

        if (actions.Length > 0)
        {
            int cnt = Interlocked.Increment(ref _uafInvariantHealCount);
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
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][Layer4] 权威 Data.Entities 缺失 {filtered.Count} 张上半区 CardController，正在调 SpawnCards 重建 " +
                $"(key={signatureKey}, attempt={attempt}/{UafMaxRespawnRetriesPerKey}, totalRespawns={cnt})");

            await bm.SpawnCards(
                filtered,
                repositionExistingCards: true,
                playRevealAnimation: false,
                activateAtSpawn: true,
                allowSpawnWhileDisconnected: true);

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

    // ════════════════════════════════════════════════════════════════════════
    //  R2 / R3 / R4 实现：反向僵尸控制器清扫、Reward 10s 脱管防线与锁卡预解锁
    // ════════════════════════════════════════════════════════════════════════

    private static void AdvanceTrackedZombieTimestampsByPauseDelta(float pausedDelta)
    {
        if (pausedDelta <= 0f) return;

        if (_uafStaleDictCtrlObservedSince.Count > 0)
        {
            _uafStaleKeyPruneScratch.Clear();
            foreach (var kv in _uafStaleDictCtrlObservedSince)
                _uafStaleKeyPruneScratch.Add(kv.Key);
            for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
            {
                int k = _uafStaleKeyPruneScratch[i];
                _uafStaleDictCtrlObservedSince[k] += pausedDelta;
            }
        }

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

        if (_uafTrackedRewardCleanups.Count > 0)
        {
            _uafStaleKeyPruneScratch.Clear();
            foreach (var kv in _uafTrackedRewardCleanups)
                _uafStaleKeyPruneScratch.Add(kv.Key);
            for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
            {
                int k = _uafStaleKeyPruneScratch[i];
                var entry = _uafTrackedRewardCleanups[k];
                entry.ObservedSince += pausedDelta;
                _uafTrackedRewardCleanups[k] = entry;
            }
        }
    }

    private static void UpperAreaRewardOnCardPurchasedPostfix(RewardController __instance)
    {
        TrackRewardControllerCleanup(__instance, wasPurchased: true);
    }

    private static void UpperAreaRewardCleanupPostfix(RewardController __instance)
    {
        bool wasPurchased = false;
        try
        {
            if (__instance != null && _w5RewardWasPurchasedField?.GetValue(__instance) is bool pur)
                wasPurchased = pur;
        }
        catch { }
        TrackRewardControllerCleanup(__instance, wasPurchased);
    }

    private static void TrackRewardControllerCleanup(RewardController rc, bool wasPurchased)
    {
        if (!IsUnityObjectAlive(rc)) return;
        try
        {
            int id = rc.GetInstanceID();
            float now = Time.unscaledTime;
            if (_uafTrackedRewardCleanups.TryGetValue(id, out var existing))
            {
                existing.Ref = new WeakReference<RewardController>(rc);
                existing.WasPurchased |= wasPurchased;
                _uafTrackedRewardCleanups[id] = existing;
            }
            else
            {
                _uafTrackedRewardCleanups[id] = new TrackedRewardCleanup
                {
                    Ref = new WeakReference<RewardController>(rc),
                    ObservedSince = now,
                    WasPurchased = wasPurchased,
                };
            }
        }
        catch { }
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

    private static void SweepTimedOutRewardCleanups(BoardManager bm, float now)
    {
        if (_uafTrackedRewardCleanups.Count == 0) return;

        var entities = Data.Entities;
        _uafStaleKeyPruneScratch.Clear();

        foreach (var kv in _uafTrackedRewardCleanups)
        {
            int id = kv.Key;
            var entry = kv.Value;
            if (entry.Ref == null || !entry.Ref.TryGetTarget(out var rc) || !IsUnityObjectAlive(rc))
            {
                _uafStaleKeyPruneScratch.Add(id);
                continue;
            }

            if (rc.gameObject == null || !rc.gameObject.activeInHierarchy)
            {
                // 已顺利入池失活，直接摘除追踪
                _uafStaleKeyPruneScratch.Add(id);
                continue;
            }

            // 必须读取 RewardController 实时 _wasPurchased，严禁用上一轮旧卡的 entry.WasPurchased 遮蔽池复用判定：
            // 原版 OnCardPurchased() 会同步经 Cleanup() 置 CardData = null；只要此刻 CardData 非空、实时 !_wasPurchased
            // 且严格引用匹配 Data.Entities 中的活卡，即 100% 证明已从对象池复用给新奖励卡，必须立刻移出追踪放行！
            bool liveWasPurchased = false;
            try
            {
                if (_w5RewardWasPurchasedField?.GetValue(rc) is bool pur && pur)
                    liveWasPurchased = true;
            }
            catch { }

            Card cardData = rc.CardData;
            if (cardData != null && !liveWasPurchased && entities != null &&
                entities.TryGetValue(cardData.InstanceId, out var liveEntity) && ReferenceEquals(liveEntity, cardData))
            {
                _uafStaleKeyPruneScratch.Add(id);
                continue;
            }

            bool isPurchasedZombie = entry.WasPurchased || liveWasPurchased;
            if (!isPurchasedZombie && cardData != null)
            {
                continue;
            }

            if (now - entry.ObservedSince < UafRewardCleanupZombieTimeoutSec)
            {
                continue;
            }

            _uafStaleKeyPruneScratch.Add(id);
            if (ForceEvictZombieCardController(bm, cardData, rc, "R3.RewardCleanupTimeout"))
            {
                int cnt = Interlocked.Increment(ref _uafRewardCleanupEvictedCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[UpperAreaRootFix][R3] 已强制回收脱管 RewardController (livePurchased={liveWasPurchased}, cachedPurchased={entry.WasPurchased}, elapsed={(now - entry.ObservedSince):F2}s, totalEvicted={cnt})");
            }
        }

        for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
        {
            _uafTrackedRewardCleanups.Remove(_uafStaleKeyPruneScratch[i]);
        }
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

        // 2. R2a：反向扫描 CardControllerDictionary 快照，清扫已脱离 Data.Entities 引用的过期控制器
        _uafDictSnapshotScratch.Clear();
        _uafDictCtrlRefsScratch.Clear();
        foreach (var kv in ctrlDict)
        {
            _uafDictSnapshotScratch.Add(kv);
            if (IsUnityObjectAlive(kv.Value))
                _uafDictCtrlRefsScratch.Add(kv.Value);
        }

        _uafSeenZombieIdsScratch.Clear();
        int dictEvicted = 0;

        for (int i = 0; i < _uafDictSnapshotScratch.Count; i++)
        {
            var kv = _uafDictSnapshotScratch[i];
            Card dictKeyCard = kv.Key;
            CardController ctrl = kv.Value;

            if (!IsUnityObjectAlive(ctrl))
                continue;
            if (ctrl is SocketEffectController)
                continue;
            if (ctrl is not (SkillController or RewardController or ItemController or EncounterController))
                continue;
            if (IsPortraitAnchoredController(bm, ctrl))
                continue;

            Card ctrlCard = ctrl.CardData;
            bool keyAlive = dictKeyCard != null && _uafLiveEntityRefsScratch.Contains(dictKeyCard);
            bool dataAlive = ctrlCard != null && _uafLiveEntityRefsScratch.Contains(ctrlCard);
            if (keyAlive || dataAlive)
                continue;

            Card targetCard = dictKeyCard ?? ctrlCard;
            if (IsCardInCardsForFuse(bm, targetCard) || IsCardCurrentlyDragging(targetCard, ctrl))
                continue;

            int id = ctrl.GetInstanceID();
            _uafSeenZombieIdsScratch.Add(id);

            if (!_uafStaleDictCtrlObservedSince.TryGetValue(id, out float since))
            {
                _uafStaleDictCtrlObservedSince[id] = now;
                continue;
            }
            if (now - since < UafZombieDictCtrlGraceSec)
                continue;

            _uafStaleDictCtrlObservedSince.Remove(id);
            if (ForceEvictZombieCardController(bm, targetCard, ctrl, "R2a.StaleDictRef"))
            {
                dictEvicted++;
                _uafDictCtrlRefsScratch.Remove(ctrl);
            }
        }

        // 裁剪本轮已消失的 R2a 观测键
        if (_uafStaleDictCtrlObservedSince.Count > 0)
        {
            _uafStaleKeyPruneScratch.Clear();
            foreach (var kv in _uafStaleDictCtrlObservedSince)
            {
                if (!_uafSeenZombieIdsScratch.Contains(kv.Key))
                    _uafStaleKeyPruneScratch.Add(kv.Key);
            }
            for (int i = 0; i < _uafStaleKeyPruneScratch.Count; i++)
                _uafStaleDictCtrlObservedSince.Remove(_uafStaleKeyPruneScratch[i]);
        }

        if (dictEvicted > 0)
        {
            int total = Interlocked.Add(ref _uafZombieDictEvictedCount, dictEvicted);
            BazaarLauncherPlugin.Log?.LogWarning(
                $"[UpperAreaRootFix][R2a] Layer 4 反向引用 diff 已回收 {dictEvicted} 个脱离 Data.Entities 的僵尸控制器 (totalEvicted={total})");
        }

        // 3. R2b：扫描 opponentBoardAnchor 子树下 activeInHierarchy 且 CardData==null 或不在字典中的脱管节点
        //    B015：同步纳入 EncounterController（保留立绘锚点 / 活跃实体 / 合法 Stash 选项保护），清扫商店货架上残留的旧遭遇大卡（如 B1&B2）
        Transform oppAnchor = _bmOpponentBoardAnchorField?.GetValue(bm) as Transform;
        if (!IsUnityObjectAlive(oppAnchor)) return;

        ERunState curRunStateForOrphan = Data.CurrentState?.StateName ?? ERunState.Choice;
        bool inEncounterPortraitStateForOrphan = curRunStateForOrphan is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot;
        IList stashEncounterList = _lsuBmEncounterChoicesToStashField?.GetValue(bm) as IList;

        _uafSeenZombieIdsScratch.Clear();
        int orphanEvicted = 0;
        var activeSubtreeCtrls = oppAnchor.GetComponentsInChildren<CardController>(includeInactive: false);
        for (int i = 0; i < activeSubtreeCtrls.Length; i++)
        {
            CardController ctrl = activeSubtreeCtrls[i];
            if (!IsUnityObjectAlive(ctrl)) continue;
            if (ctrl is not (SkillController or RewardController or ItemController or EncounterController)) continue;
            if (IsPortraitAnchoredController(bm, ctrl)) continue;

            Card ctrlCard = ctrl.CardData;
            // 若在 Encounter/Pedestal/Loot 态下，一张指向 Socket_5 立绘锚点的非当前主立绘 EncounterController 滞留在 opponentBoardAnchor 货架子树中，
            // 属于典型的切店幽灵残留（如 B1&B2 叠在默兰德先生货架上），允许进入宽限回收
            bool isStalePortraitSocketEncounterOnShelf = inEncounterPortraitStateForOrphan
                && ctrl is EncounterController
                && ctrl != Data.CurrentEncounterController
                && ctrlCard != null
                && ctrlCard.LeftSocketId == EContainerSocketId.Socket_5
                && ctrlCard.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter;

            // 若该控制器持有合法存活的实体引用（哪怕正处于 SpawnCard 注册前窗口），绝不误杀
            if (!isStalePortraitSocketEncounterOnShelf && ctrlCard != null && _uafLiveEntityRefsScratch.Contains(ctrlCard))
                continue;
            if (IsCardInCardsForFuse(bm, ctrlCard) || IsCardCurrentlyDragging(ctrlCard, ctrl))
                continue;
            if (!isStalePortraitSocketEncounterOnShelf
                && ctrl is EncounterController
                && stashEncounterList != null
                && stashEncounterList.Contains(ctrl.gameObject)
                && ctrlCard != null
                && entities.ContainsKey(ctrlCard.InstanceId))
                continue;

            bool isDetached = isStalePortraitSocketEncounterOnShelf || ctrlCard == null || !_uafDictCtrlRefsScratch.Contains(ctrl);
            if (!isDetached)
                continue;

            int id = ctrl.GetInstanceID();
            _uafSeenZombieIdsScratch.Add(id);

            if (!_uafOrphanSubtreeObservedSince.TryGetValue(id, out float since))
            {
                _uafOrphanSubtreeObservedSince[id] = now;
                continue;
            }
            if (now - since < UafOrphanSubtreeGraceSec)
                continue;

            _uafOrphanSubtreeObservedSince.Remove(id);
            if (ForceEvictZombieCardController(bm, ctrlCard, ctrl, "R2b.OrphanOpponentSubtree"))
            {
                orphanEvicted++;
            }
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
                $"[UpperAreaRootFix][R2b] 已回收 opponentBoardAnchor 下 {orphanEvicted} 个脱管活跃幽灵控制器 (totalEvicted={total})");
            try { _uafBmCleanUpOppSocketsMethod?.Invoke(bm, null); } catch { }
        }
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

    private static void UpperAreaEncounterProceedClickPrefix(EncounterController __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || !__instance.IsLockedToSocket) return;
            if (AppState.IsWaitingForServerResponse || Data.IsStorageOpen) return;
            TryUnlockStaleLockedSelectionEncounter(GameInspector.GetBoardManagerCached() as BoardManager, __instance, "ProceedClick");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[UpperAreaRootFix] EncounterProceedClickPrefix 异常: " + ex.Message);
        }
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
}
