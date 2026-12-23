using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using BazaarBattleService.Models;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages;
using FMODUnity;
using HarmonyLib;
using TMPro;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.SequenceFramework.VisualSequences;
using TheBazaar.UI.Components.ScrollingText;
using TheBazaar.UI.Tooltips;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace BazaarLauncher.Modules;

public static partial class VanillaRuntimeHotpathPatches
{
    // ── P0-2：PC 端「回放（Replay）卡死」与「RecapView 跨态泄漏」全防线与零分配看门狗状态 ──
    private static AccessTools.FieldRef<BoardManager, bool> s_bmShowReplayButtonsRunningField;
    private static PropertyInfo s_bmIsBoardFlippedProp;
    private static PropertyInfo s_bmIsRecapViewOpenProp;
    private static AccessTools.FieldRef<BoardManager, List<RecapItemVisualController>> s_bmRecapControllersField;
    private static AccessTools.FieldRef<BoardManager, BoardDeckVisualController> s_bmOpponentBoardDeckField;
    private static AccessTools.FieldRef<BoardManager, BoardDeckVisualController> s_bmPlayerBoardDeckField;
    private static AccessTools.FieldRef<BoardManager, Animator> s_bmStorageBoardAnimatorField;
    private static FieldInfo s_bmRecapCardsBuildTaskField;
    private static FieldInfo s_bmRecapBuildVersionField;
    private static MethodInfo s_bmSetBoardSocketEffectsVisibleMi;
    private static PropertyInfo s_replayIsReplayingProp;
    private static AccessTools.FieldRef<ReplayState, bool> s_replayExitRequestedField;
    private static MethodInfo s_buttonsShowBackMi;
    private static MethodInfo s_buttonsShowMainMi;
    private static object s_evtRecapEndedObj;
    private static MethodInfo s_evtRecapEndedTriggerMi;
    private static FieldInfo s_appStateBlockInputBackingField;
    private static PropertyInfo s_appStateBlockInputProp;
    private static FieldInfo s_appStateInputBlocksField;
    private static AccessTools.FieldRef<CardsPendingRemovalTriggerComponent, bool> s_pendingRemovalPerformingField;

    private static bool s_showRecapInFlight;
    private static float s_showRecapStartedAt = -1f;
    private static bool s_isForceClosingRecap;
    private static float s_showReplayButtonsStartedAt = -1f;
    private static int s_recapDeckGen;
    private static int s_toggleMovingGen;

    private static float s_replayStartedAt = -1f;
    private static bool s_replaySimulateEntered;
    private static float s_replaySimulateEndedAt = -1f;
    private static float s_replayPausedSince = -1f;
    private static float s_nextReplayWatchdogCheckAt;

    private static CardsPendingRemovalTriggerComponent s_activePendingRemovalComp;
    private static float s_activePendingRemovalStartedAt = -1f;

    // ── P0-3：战前翻牌空窗分帧预热 VFX / ScrollingText 预热 / VO 异步预载 ───────────
    private static readonly ActionType[] s_coreCombatPrewarmActions =
    {
        ActionType.PlayerDamage,
        ActionType.PlayerBurnApply,
        ActionType.PlayerPoisonApply,
        ActionType.PlayerShieldApply,
        ActionType.PlayerHeal,
    };

    private readonly struct VfxWarmupWorkItem
    {
        public readonly string Key;
        public readonly AssetReference AssetRef;
        public readonly string Address;

        public VfxWarmupWorkItem(string key, AssetReference assetRef, string address)
        {
            Key = key;
            AssetRef = assetRef;
            Address = address;
        }
    }

    private static readonly Queue<VfxWarmupWorkItem> s_vfxWarmupQueue = new(64);
    private static readonly HashSet<string> s_vfxWarmupEnqueuedOrDone = new(StringComparer.Ordinal);
    private static readonly HashSet<string> s_psoWarmedVfxKeys = new(StringComparer.Ordinal);
    private static readonly List<ParticleSystem> s_psWarmScratch = new(16);
    private static int s_vfxWarmupInFlight;
    private static bool s_coreVfxQueuedThisRun;
    private static bool s_eventsSubscribedForWarmup;

    private static Func<VFXManager, string, Task<GameObject>> s_vfxMgrInstantiateByAddrDelegate;
    private static FieldInfo s_vfxMgrAssetLoaderField;
    private static Type s_vfxPlayableDirectorType;
    private static FieldInfo s_sctTypeConfigField;
    private static FieldInfo s_sctPrefabPoolsField;
    private static FieldInfo s_sctPoolInactiveField;
    private static FieldInfo s_sctContainerTextField;
    private static FieldInfo s_sctContainerPrefixTextField;
    private static MethodInfo s_sctContainerSetMatMi;
    private static bool s_sctTmpCharsWarmed;

    // VOPlayer / CardAudio / SoundManager 异步 VO Bank 预载缓存（斩断战斗中同步 WaitForCompletion）
    private static bool s_legacyVoSyncGuardEnabled;
    private static FieldInfo s_voLateCardAudioLoadField;
    private static FieldInfo s_voLateCardAudioCardField;
    private static FieldInfo s_voIsSilentEncounterField;
    private static FieldInfo s_voNonTutorialEnabledField;
    private static MethodInfo s_voGetPlaybackStateMi;
    private static MethodInfo s_voIsTutorialPlayingMi;
    private static FieldInfo s_cardAudioCharBankField;
    private static FieldInfo s_cardAudioCharBankAssetField;
    private static FieldInfo s_cardAudioMetaUnloadedField;
    private static FieldInfo s_smBanksField;
    private static FieldInfo s_smBanksVoMetaField;
    private static MethodInfo s_smAddBankMi;
    private static FieldInfo s_smQuittingField;
    private static Type s_fmodBankEnumType;
    private static object s_fmodBankTypeVoValue;
    private static FieldInfo s_cahPreloadAudioField;
    private static FieldInfo s_cahActiveAudioField;
    private static FieldInfo s_cahHeroAudioField;
    private static MethodInfo s_cahDismissAudioMi;
    private static MethodInfo s_cardAudioInitMi;
    private static readonly ConcurrentDictionary<string, Task<bool>> s_voBankAsyncLoading = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, byte> s_voPromoteInFlightIds = new();

    private static void InstallReplayAndWarmupPatches()
    {
        InstallReplayFreezeGuardPatches();
        InstallFirstHitVfxAndAudioWarmupPatches();
    }

    private static void CleanupReplayAndWarmupState()
    {
        UnsubscribeWarmupEvents();
        ResetReplayAndWarmupTransientCaches();
        s_psoWarmedVfxKeys.Clear();
        s_vfxWarmupEnqueuedOrDone.Clear();
        s_voBankAsyncLoading.Clear();
        s_voPromoteInFlightIds.Clear();
        s_sctTmpCharsWarmed = false;
    }

    private static void ResetReplayAndWarmupTransientCaches()
    {
        s_showRecapInFlight = false;
        s_showRecapStartedAt = -1f;
        s_isForceClosingRecap = false;
        s_showReplayButtonsStartedAt = -1f;
        System.Threading.Interlocked.Increment(ref s_recapDeckGen);
        System.Threading.Interlocked.Increment(ref s_toggleMovingGen);
        ResetReplayWatchdogState();
        s_activePendingRemovalComp = null;
        s_activePendingRemovalStartedAt = -1f;

        s_vfxWarmupQueue.Clear();
        s_vfxWarmupInFlight = 0;
        s_coreVfxQueuedThisRun = false;
        s_vfxWarmupEnqueuedOrDone.Clear();
        s_psoWarmedVfxKeys.Clear();
        s_psWarmScratch.Clear();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 一、P0-2：彻底根治 PC 端「回放（Replay）卡死」与「RecapView 跨态泄漏」竞态
    // ═══════════════════════════════════════════════════════════════════════════

    private static void InstallReplayFreezeGuardPatches()
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        s_bmShowReplayButtonsRunningField = TryBindFieldRef<BoardManager, bool>("_showReplayAndRecapButtonsRunning");
        s_bmIsBoardFlippedProp = typeof(BoardManager).GetProperty(nameof(BoardManager.IsBoardFlipped), anyInst);
        s_bmIsRecapViewOpenProp = typeof(BoardManager).GetProperty(nameof(BoardManager.IsRecapViewOpen), anyInst);
        s_bmRecapControllersField = TryBindFieldRef<BoardManager, List<RecapItemVisualController>>("_recapItemVisualControllers");
        s_bmOpponentBoardDeckField = TryBindFieldRef<BoardManager, BoardDeckVisualController>("opponentBoardDeck");
        s_bmPlayerBoardDeckField = TryBindFieldRef<BoardManager, BoardDeckVisualController>("playerBoardDeck");
        s_bmStorageBoardAnimatorField = TryBindFieldRef<BoardManager, Animator>("storageBoardAnimator");
        s_bmRecapCardsBuildTaskField = typeof(BoardManager).GetField("_recapCardsBuildTask", anyInst);
        s_bmRecapBuildVersionField = typeof(BoardManager).GetField("_recapBuildVersion", anyInst);
        s_bmSetBoardSocketEffectsVisibleMi = AccessTools.Method(typeof(BoardManager), "SetBoardSocketEffectsVisible", new[] { typeof(bool), typeof(bool) });
        s_replayIsReplayingProp = typeof(ReplayState).GetProperty(nameof(ReplayState.IsReplaying), anyInst);
        s_replayExitRequestedField = TryBindFieldRef<ReplayState, bool>("_exitRequested");
        s_buttonsShowBackMi = AccessTools.Method(typeof(BoardRecapReplayButtonsController), "ShowBackButtons", Type.EmptyTypes);
        s_buttonsShowMainMi = AccessTools.Method(typeof(BoardRecapReplayButtonsController), "ShowMainButtons", Type.EmptyTypes);
        s_appStateBlockInputProp = typeof(AppState).GetProperty(nameof(AppState.BlockInput), anyStatic);
        s_appStateBlockInputBackingField = typeof(AppState).GetField("<BlockInput>k__BackingField", anyStatic);
        s_appStateInputBlocksField = typeof(AppState).GetField("_inputBlocks", anyStatic);
        s_pendingRemovalPerformingField = TryBindFieldRef<CardsPendingRemovalTriggerComponent, bool>("_isPerformingTask");

        try
        {
            Type eventsType = typeof(Data).Assembly.GetType("TheBazaar.Events") ?? AccessTools.TypeByName("TheBazaar.Events");
            s_evtRecapEndedObj = eventsType?.GetField("RecapEnded", anyStatic)?.GetValue(null);
            s_evtRecapEndedTriggerMi = s_evtRecapEndedObj?.GetType().GetMethod("Trigger", anyInst, null, Type.EmptyTypes, null);
        }
        catch { }

        // 0. 源头前置拦截 BoardRecapReplayButtonsController.Back / Recap / Replay / Continue：
        //    原版 Back()/Recap() 先无条件切换按钮（ShowMainButtons/ShowBackButtons）再触发事件，
        //    若仅拦截下游 BoardManager 回调会导致 Recap 未关却露出 Continue 按钮，引发跨态泄漏与翻板死锁！
        PatchMethodSafe(
            AccessTools.Method(typeof(BoardRecapReplayButtonsController), "Back", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(RecapButtonsBackGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.Buttons.Back.SourceGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardRecapReplayButtonsController), "Recap", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(RecapButtonsRecapGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.Buttons.Recap.SourceGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardRecapReplayButtonsController), "Replay", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(RecapButtonsReplayGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.Buttons.Replay.SourceGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardRecapReplayButtonsController), "Continue", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(RecapButtonsContinueGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.Buttons.Continue.SourceGuard");

        // B007：源头拦截 Recap 界面内的 Exit 按钮，防止加载中/回放中误点导致跨小时/跨日死锁
        PatchMethodSafe(
            AccessTools.Method(typeof(BoardRecapReplayButtonsController), "Exit", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(RecapButtonsExitGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.Buttons.Exit.SourceGuard");

        // 1. 下游纵深防线：拦截 Replay / Recap / Back / Continue / Exit / ForceExitReplayState 回调竞态（Priority.High 排在 QoL 之前）
        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "OnBoardRecapReplayButtonsReplayClicked", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(OnReplayClickedGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.BoardManager.OnReplayClicked.Guard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "OnBoardRecapReplayButtonsOnRecapClicked", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(OnRecapClickedGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.BoardManager.OnRecapClicked.Guard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "OnBoardRecapReplayButtonsOnBackClicked", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(OnBackClickedGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.BoardManager.OnBackClicked.Guard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "OnBoardRecapReplayButtonsContinueClicked", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(OnContinueClickedGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.BoardManager.OnContinueClicked.CloseRecapGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "OnBoardRecapReplayButtonsOnExitClicked", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(OnExitClickedGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.BoardManager.OnExitClicked.CloseRecapGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), nameof(BoardManager.ForceExitReplayState), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ForceExitReplayStateCloseRecapPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.BoardManager.ForceExitReplayState.CloseRecapGuard");

        // 2. ShowRecapView 防重入锁 + FlipBoard 跨态防翻/解锁 + ShowRecapDeck/HideRecapDeck/ToggleIsMoving 协程代次拦截 + BoardDeck.ShowAlternate 兜底拦截
        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "ShowRecapView", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ShowRecapViewReentryGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.BoardManager.ShowRecapView.ReentryGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), nameof(BoardManager.FlipBoard), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(FlipBoardCrossStateGuardPrefix)),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(FlipBoardReleaseRecapLockPostfix)),
            priority: Priority.High,
            label: "Fix.Replay.BoardManager.FlipBoard.CrossStateGuardAndUnlock");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "ShowRecapDeck", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ShowRecapDeckGuardPrefix)),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ShowRecapDeckWrapCoroutinePostfix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.BoardManager.ShowRecapDeck.GenGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "HideRecapDeck", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HideRecapDeckWrapCoroutinePostfix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.BoardManager.HideRecapDeck.GenGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "ToggleIsMoving", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ToggleIsMovingWrapCoroutinePostfix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.BoardManager.ToggleIsMoving.GenGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "HideRecapView", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HideRecapViewBumpGenPrefix)),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HideRecapViewReleaseLockPostfix)),
            label: "Fix.Replay.B007.BoardManager.HideRecapView.GenAndReleaseLock");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardDeckVisualController), nameof(BoardDeckVisualController.ShowAlternate), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardDeckShowAlternateGuardPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.BoardDeckVisualController.ShowAlternate.Guard");

        // 3. ShowReplayAndRecapButtons Prefix + Finalizer（同步异常立复 + 4s 异步兜底）
        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), nameof(BoardManager.ShowReplayAndRecapButtons), new[] { typeof(bool), typeof(bool) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ShowReplayButtonsTrackPrefix)),
            finalizer: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ShowReplayButtonsFinalizer)),
            label: "Fix.Replay.BoardManager.ShowReplayAndRecapButtons.Finalizer");

        // 4. ReplayState.Replay 入口清除悬停暂停 + 启动看门狗计时；Exit / OnExit / NewDayTransition.PlayNewDay 强制同步收口遗留 Recap 并清理看门狗
        PatchMethodSafe(
            AccessTools.Method(typeof(ReplayState), nameof(ReplayState.Replay), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ReplayStateReplayEntryPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.ReplayState.Replay.EntryGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(ReplayState), nameof(ReplayState.Exit), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ReplayStateExitCloseRecapPrefix)),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ReplayStateExitResetWatchdogPostfix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.ReplayState.Exit.CloseRecapAndResetWatchdog");

        PatchMethodSafe(
            AccessTools.Method(typeof(ReplayState), "OnExit", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ReplayStateOnExitCloseRecapPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.ReplayState.OnExit.CloseRecapGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(NewDayTransitionController), "PlayNewDay", new[] { typeof(int) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(NewDayPlayCloseRecapPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.B007.NewDayTransitionController.PlayNewDay.CloseRecapGuard");

        // 5. IsReplaying == true 期间阻断悬停暂停（CardTooltipController.TryPause + GameServiceManager.StartCountdownToLerpOrResetIt）
        PatchMethodSafe(
            AccessTools.Method(typeof(CardTooltipController), nameof(CardTooltipController.TryPause), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BlockHoverPauseDuringReplayPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.CardTooltipController.TryPause.BlockDuringReplay");

        PatchMethodSafe(
            AccessTools.Method(typeof(GameServiceManager), "StartCountdownToLerpOrResetIt", new[] { typeof(bool) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BlockLerpPauseDuringReplayPrefix)),
            priority: Priority.High,
            label: "Fix.Replay.GameServiceManager.StartCountdownToLerpOrResetIt.BlockDuringReplay");

        // 6. CardsPendingRemovalTriggerComponent.Show 追踪在途任务（ReplayState 下 5s 看门狗兜底）
        if (s_pendingRemovalPerformingField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(CardsPendingRemovalTriggerComponent), nameof(CardsPendingRemovalTriggerComponent.Show), Type.EmptyTypes),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(PendingRemovalShowTrackPostfix)),
                label: "Fix.Replay.CardsPendingRemovalTriggerComponent.Show.Watchdog");
        }
    }

    private static bool IsRecapCardsBuildTaskInFlight(BoardManager bm)
    {
        if (bm == null || s_bmRecapCardsBuildTaskField == null) return false;
        try
        {
            return s_bmRecapCardsBuildTaskField.GetValue(bm) is Task t && !t.IsCompleted;
        }
        catch
        {
            return false;
        }
    }

    private static void BumpVanillaRecapBuildVersion(BoardManager bm)
    {
        if (bm == null || s_bmRecapBuildVersionField == null) return;
        try
        {
            if (s_bmRecapBuildVersionField.GetValue(bm) is int cur)
            {
                s_bmRecapBuildVersionField.SetValue(bm, cur + 1);
            }
        }
        catch { }
    }

    internal static bool IsRecapViewLoading()
    {
        BoardManager bm = Singleton<BoardManager>.Instance;
        bool hasBuildTaskField = s_bmRecapCardsBuildTaskField != null;
        bool buildTaskInFlight = IsRecapCardsBuildTaskInFlight(bm);
        float elapsed = s_showRecapStartedAt > 0f ? (Time.realtimeSinceStartup - s_showRecapStartedAt) : 0f;
        bool loading = global::BazaarLauncher.Core.ClientLifecycleDecisionMath.EvaluateRecapViewLoadingInFlight(
            hasRecapBuildTaskField: hasBuildTaskField,
            isRecapBuildTaskInFlight: buildTaskInFlight,
            legacyShowRecapInFlight: s_showRecapInFlight,
            isRecapViewOpen: bm != null && bm.IsRecapViewOpen,
            elapsedSec: elapsed,
            timeoutSec: 4.5f);

        if (!loading && s_showRecapInFlight)
        {
            s_showRecapInFlight = false;
            s_showRecapStartedAt = -1f;
        }
        return loading;
    }

    private static bool IsReplayActiveOrSpawning()
    {
        if (CombatPatch.IsReplaySpawningCombatCards) return true;
        if (AppState.CurrentState is ReplayState rs && rs.IsReplaying) return true;
        return false;
    }

    private static bool IsReplayExitingOrInactive()
    {
        if (AppState.CurrentState is not ReplayState rs) return true;
        if (s_replayExitRequestedField != null && s_replayExitRequestedField(rs)) return true;
        return false;
    }

    private static bool HasResidualRecapVisuals(BoardManager bm)
    {
        if (bm == null || s_bmRecapControllersField == null) return false;
        List<RecapItemVisualController> list = s_bmRecapControllersField(bm);
        return list != null && list.Count > 0;
    }

    private static IEnumerator EmptyCoroutine()
    {
        yield break;
    }

    private static void TryRestoreRecapButtonsMode(BoardManager bm, bool showBackButtons)
    {
        if (bm == null) return;
        try
        {
            BoardRecapReplayButtonsController btns = bm.RecapReplayButtons;
            if (btns == null) return;
            MethodInfo mi = showBackButtons ? s_buttonsShowBackMi : s_buttonsShowMainMi;
            mi?.Invoke(btns, null);
        }
        catch { }
    }

    private static void TryTriggerRecapEndedEvent()
    {
        if (s_evtRecapEndedObj == null || s_evtRecapEndedTriggerMi == null) return;
        try { s_evtRecapEndedTriggerMi.Invoke(s_evtRecapEndedObj, null); } catch { }
    }

    /// <summary>
    /// Bug 5 跨态/异常 RecapView 即时同步收口：归池残留 RecapItemVisualController、复位 IsRecapViewOpen/IsBoardFlipped、
    /// 翻回牌桌正面与卡槽地毯旋转、恢复默认 Deck 与被 ShowRecapDeck() 隐藏的真实手牌/对手卡，避免永久锁死交互与自愈看门狗。
    /// </summary>
    private static void ForceCloseRecapViewImmediate(BoardManager bm, string reason)
    {
        if (bm == null || s_isForceClosingRecap) return;

        s_isForceClosingRecap = true;
        try
        {
            bool wasRecapOpen = bm.IsRecapViewOpen;
            bool wasFlipped = bm.IsBoardFlipped;
            List<RecapItemVisualController> recapList = s_bmRecapControllersField != null ? s_bmRecapControllersField(bm) : null;
            int recapCount = recapList != null ? recapList.Count : 0;

            s_log?.LogWarning(
                $"[VanillaHotpath] 触发 RecapView 跨态/异常即时收口（原因：{reason}，IsRecapViewOpen={wasRecapOpen}，IsBoardFlipped={wasFlipped}，RecapCards={recapCount}）");

            s_showRecapInFlight = false;
            s_showRecapStartedAt = -1f;

            // 21.1：同步递增 BoardManager._recapBuildVersion++，立即作废在途异步 BuildRecapCardsAsync() 造卡
            BumpVanillaRecapBuildVersion(bm);

            // B007：立即递增协程代次，斩断所有仍在 yield 的僵尸 ShowRecapDeck / HideRecapDeck（修复原版 StopCoroutine(new Enumerator()) 无效的 Unity Bug）
            System.Threading.Interlocked.Increment(ref s_recapDeckGen);
            if (!Data.IsStorageOpen)
            {
                System.Threading.Interlocked.Increment(ref s_toggleMovingGen);
                if (bm.StorageMoving)
                {
                    try { bm.StorageMoving = false; } catch { }
                }
            }

            if (wasRecapOpen && s_bmIsRecapViewOpenProp != null && s_bmIsRecapViewOpenProp.SetMethod != null)
            {
                try { s_bmIsRecapViewOpenProp.SetValue(bm, false); } catch { }
            }

            if (wasFlipped)
            {
                try
                {
                    Animator storageAnim = s_bmStorageBoardAnimatorField != null ? s_bmStorageBoardAnimatorField(bm) : null;
                    if (storageAnim != null)
                    {
                        storageAnim.ResetTrigger("FlipOver");
                        storageAnim.ResetTrigger("FlipBack");
                    }
                }
                catch { }
                try { bm.FlipBoard(); } catch { }
                if (bm.IsBoardFlipped && s_bmIsBoardFlippedProp != null && s_bmIsBoardFlippedProp.SetMethod != null)
                {
                    try { s_bmIsBoardFlippedProp.SetValue(bm, false); } catch { }
                }
                // 21.1 BUG-RYJT/BUG-GNLH：FlipSocketsAndCarpet() 严格收进 if (wasFlipped) 内部，严禁在 !wasFlipped 时无条件翻桌！
                try { bm.FlipSocketsAndCarpet(); } catch { }
            }

            if (recapList != null && recapList.Count > 0)
            {
                for (int i = 0; i < recapList.Count; i++)
                {
                    RecapItemVisualController ctrl = recapList[i];
                    if (ctrl == null) continue;
                    GameObject go = ctrl.gameObject;
                    if (!go) continue;
                    try
                    {
                        Poolable poolable = go.GetComponent<Poolable>();
                        if (poolable != null)
                        {
                            if (!poolable.InPool) go.PoolObject();
                        }
                        else
                        {
                            go.SetActive(false);
                        }
                    }
                    catch
                    {
                        try { go.SetActive(false); } catch { }
                    }
                }
                recapList.Clear();
            }

            try
            {
                BoardDeckVisualController oppDeck = s_bmOpponentBoardDeckField != null ? s_bmOpponentBoardDeckField(bm) : null;
                if (oppDeck != null) oppDeck.ShowDefault();
            }
            catch { }

            try
            {
                BoardDeckVisualController plyDeck = s_bmPlayerBoardDeckField != null ? s_bmPlayerBoardDeckField(bm) : null;
                if (plyDeck != null) plyDeck.ShowDefault();
            }
            catch { }

            try
            {
                var lookup = Data.CardAndSkillLookup;
                if (lookup != null)
                {
                    bool storageOpen = Data.IsStorageOpen;
                    foreach (CardController cc in lookup.GetCardControllerCollection())
                    {
                        if (cc == null || cc is EncounterController || cc is SocketEffectController) continue;
                        if (cc.boardSection == BazaarBoard.ESections.Player
                            || (!storageOpen && cc.boardSection == BazaarBoard.ESections.Opponent))
                        {
                            try { cc.ClearVisualProxy(); } catch { }
                            if (cc.gameObject && !cc.gameObject.activeSelf)
                            {
                                cc.gameObject.SetActive(true);
                            }
                        }
                    }
                }
            }
            catch { }

            if (s_bmSetBoardSocketEffectsVisibleMi != null)
            {
                try { s_bmSetBoardSocketEffectsVisibleMi.Invoke(bm, new object[] { true, false }); } catch { }
            }

            if (wasRecapOpen)
            {
                TryTriggerRecapEndedEvent();
            }

            // B007：跨小时/跨日退出期间顺手隐藏残留的 Recap 按钮容器，防止跨日延迟期间被二次误点
            if (reason != null && (reason.StartsWith("OnExitClicked", StringComparison.Ordinal)
                || reason.StartsWith("ForceExitReplayState", StringComparison.Ordinal)
                || reason.StartsWith("ReplayState.", StringComparison.Ordinal)
                || reason.StartsWith("NewDayTransition", StringComparison.Ordinal)
                || reason.StartsWith("CrossStateWatchdog", StringComparison.Ordinal)))
            {
                try
                {
                    BoardRecapReplayButtonsController btns = bm.RecapReplayButtons;
                    if (btns != null) btns.Hide();
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ForceCloseRecapViewImmediate), ex);
        }
        finally
        {
            s_isForceClosingRecap = false;
        }
    }

    private static bool RecapButtonsBackGuardPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm == null
                || IsRecapViewLoading()
                || IsReplayActiveOrSpawning()
                || bm.StorageMoving
                || Data.IsStorageOpen)
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RecapButtonsBackGuardPrefix), ex);
            return true;
        }
    }

    private static bool RecapButtonsRecapGuardPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm == null
                || bm.StorageMoving
                || bm.IsRecapViewOpen
                || IsReplayActiveOrSpawning()
                || IsRecapViewLoading()
                || IsReplayExitingOrInactive())
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RecapButtonsRecapGuardPrefix), ex);
            return true;
        }
    }

    private static bool RecapButtonsReplayGuardPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm == null
                || bm.StorageMoving
                || bm.IsRecapViewOpen
                || IsReplayActiveOrSpawning()
                || IsRecapViewLoading()
                || IsReplayExitingOrInactive())
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RecapButtonsReplayGuardPrefix), ex);
            return true;
        }
    }

    private static bool RecapButtonsContinueGuardPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (IsRecapViewLoading() || (bm != null && bm.StorageMoving))
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RecapButtonsContinueGuardPrefix), ex);
            return true;
        }
    }

    private static bool RecapButtonsExitGuardPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm == null
                || IsRecapViewLoading()
                || IsReplayActiveOrSpawning()
                || Data.IsStorageOpen)
            {
                return false;
            }
            if (bm.StorageMoving && !bm.IsRecapViewOpen)
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RecapButtonsExitGuardPrefix), ex);
            return true;
        }
    }

    private static bool OnReplayClickedGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (__instance.StorageMoving
                || __instance.IsRecapViewOpen
                || IsReplayActiveOrSpawning()
                || IsRecapViewLoading()
                || IsReplayExitingOrInactive())
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnReplayClickedGuardPrefix), ex);
            return true;
        }
    }

    private static bool OnRecapClickedGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (__instance.StorageMoving
                || __instance.IsRecapViewOpen
                || IsReplayActiveOrSpawning()
                || IsRecapViewLoading()
                || IsReplayExitingOrInactive())
            {
                if (!__instance.IsRecapViewOpen && !IsReplayExitingOrInactive()
                    && __instance.RecapReplayButtons != null && __instance.RecapReplayButtons.ShownBack != null)
                {
                    TryRestoreRecapButtonsMode(__instance, showBackButtons: false);
                }
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnRecapClickedGuardPrefix), ex);
            return true;
        }
    }

    private static bool OnBackClickedGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (IsRecapViewLoading() || IsReplayActiveOrSpawning() || __instance.StorageMoving || Data.IsStorageOpen)
            {
                // 纵深防线：若通过非 Back() 路径触发并被拦截且 Recap 仍处于打开态，立即还原 Back 按钮防止 Continue 误露
                if (__instance.IsRecapViewOpen)
                {
                    TryRestoreRecapButtonsMode(__instance, showBackButtons: true);
                }
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnBackClickedGuardPrefix), ex);
            return true;
        }
    }

    private static bool OnContinueClickedGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (IsRecapViewLoading() || (__instance.StorageMoving && !__instance.IsRecapViewOpen))
            {
                return false;
            }
            if (__instance.IsRecapViewOpen || __instance.IsBoardFlipped || (__instance.StorageMoving && !Data.IsStorageOpen) || HasResidualRecapVisuals(__instance))
            {
                ForceCloseRecapViewImmediate(__instance, "ContinueClicked");
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnContinueClickedGuardPrefix), ex);
            return true;
        }
    }

    private static bool OnExitClickedGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (IsRecapViewLoading() || IsReplayActiveOrSpawning() || Data.IsStorageOpen)
            {
                return false;
            }
            if (__instance.IsRecapViewOpen || __instance.IsBoardFlipped || (__instance.StorageMoving && !Data.IsStorageOpen) || HasResidualRecapVisuals(__instance))
            {
                ForceCloseRecapViewImmediate(__instance, "OnExitClicked");
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnExitClickedGuardPrefix), ex);
            return true;
        }
    }

    private static void ForceExitReplayStateCloseRecapPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return;
            // B007：先于原版 ForceExitReplayState() 的 if (IsRecapViewOpen) HideRecapView() 同步收口 Recap，
            // 使原版跳过异步 HideRecapView()/HideRecapDeck()/StorageMoving=true，随后干净执行 ExitRecapReplayState + ReplayState.Exit
            if (__instance.IsRecapViewOpen
                || __instance.IsBoardFlipped
                || (__instance.StorageMoving && !Data.IsStorageOpen)
                || HasResidualRecapVisuals(__instance))
            {
                ForceCloseRecapViewImmediate(__instance, "ForceExitReplayState");
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ForceExitReplayStateCloseRecapPrefix), ex);
        }
    }

    private static bool ShowRecapViewReentryGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (IsRecapViewLoading()
                || __instance.StorageMoving
                || __instance.IsRecapViewOpen
                || IsReplayActiveOrSpawning()
                || IsReplayExitingOrInactive())
            {
                return false;
            }
            System.Threading.Interlocked.Increment(ref s_recapDeckGen);
            s_showRecapInFlight = true;
            s_showRecapStartedAt = Time.realtimeSinceStartup;
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ShowRecapViewReentryGuardPrefix), ex);
            return true;
        }
    }

    private static bool FlipBoardCrossStateGuardPrefix(BoardManager __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (s_isForceClosingRecap) return true;
            // 严禁已退出 ReplayState 后由在途异步 ShowRecapView() 触发 FlipOver 翻转牌桌
            if (!__instance.IsBoardFlipped && IsReplayExitingOrInactive())
            {
                s_showRecapInFlight = false;
                s_showRecapStartedAt = -1f;
                LogWarnOnce("Replay.FlipBoardCrossStateBlocked", "[VanillaHotpath] 已拦截非活跃 ReplayState 期间的 FlipBoard(FlipOver) 防止牌桌跨态倒置。");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(FlipBoardCrossStateGuardPrefix), ex);
            return true;
        }
    }

    private static void FlipBoardReleaseRecapLockPostfix(BoardManager __instance)
    {
        if (!s_showRecapInFlight || __instance == null || !__instance.IsRecapViewOpen)
        {
            return;
        }
        // 21.1 拆分并行 _recapCardsBuildTask = BuildRecapCardsAsync() 后立即调用 FlipBoard()：
        // 若造卡任务仍在途，绝不在 FlipBoard Postfix 过早清空 s_showRecapInFlight
        if (IsRecapCardsBuildTaskInFlight(__instance))
        {
            return;
        }
        s_showRecapInFlight = false;
        s_showRecapStartedAt = -1f;
    }

    private static bool ShowRecapDeckGuardPrefix(BoardManager __instance, ref IEnumerator __result)
    {
        try
        {
            if (__instance == null || !__instance.IsRecapViewOpen || IsReplayExitingOrInactive())
            {
                __result = EmptyCoroutine();
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ShowRecapDeckGuardPrefix), ex);
            return true;
        }
    }

    private static void ShowRecapDeckWrapCoroutinePostfix(BoardManager __instance, ref IEnumerator __result)
    {
        if (__result == null) return;
        int capturedGen = System.Threading.Volatile.Read(ref s_recapDeckGen);
        __result = GuardedShowRecapDeckCoroutine(__result, __instance, capturedGen);
    }

    private static IEnumerator GuardedShowRecapDeckCoroutine(IEnumerator inner, BoardManager bm, int capturedGen)
    {
        while (true)
        {
            if (capturedGen != System.Threading.Volatile.Read(ref s_recapDeckGen)
                || bm == null
                || !bm.IsRecapViewOpen
                || IsReplayExitingOrInactive())
            {
                yield break;
            }
            if (!inner.MoveNext())
            {
                yield break;
            }
            yield return inner.Current;
        }
    }

    private static void HideRecapDeckWrapCoroutinePostfix(ref IEnumerator __result)
    {
        if (__result == null) return;
        int capturedGen = System.Threading.Volatile.Read(ref s_recapDeckGen);
        __result = GuardedHideRecapDeckCoroutine(__result, capturedGen);
    }

    private static IEnumerator GuardedHideRecapDeckCoroutine(IEnumerator inner, int capturedGen)
    {
        while (true)
        {
            if (capturedGen != System.Threading.Volatile.Read(ref s_recapDeckGen))
            {
                yield break;
            }
            if (!inner.MoveNext())
            {
                yield break;
            }
            yield return inner.Current;
        }
    }

    private static void ToggleIsMovingWrapCoroutinePostfix(ref IEnumerator __result)
    {
        if (__result == null) return;
        int capturedGen = System.Threading.Volatile.Read(ref s_toggleMovingGen);
        __result = GuardedToggleIsMovingCoroutine(__result, capturedGen);
    }

    private static IEnumerator GuardedToggleIsMovingCoroutine(IEnumerator inner, int capturedGen)
    {
        while (true)
        {
            if (capturedGen != System.Threading.Volatile.Read(ref s_toggleMovingGen))
            {
                yield break;
            }
            if (!inner.MoveNext())
            {
                yield break;
            }
            yield return inner.Current;
        }
    }

    private static void HideRecapViewBumpGenPrefix(BoardManager __instance)
    {
        if (__instance != null && !__instance.StorageMoving && !Data.IsStorageOpen)
        {
            System.Threading.Interlocked.Increment(ref s_recapDeckGen);
        }
    }

    private static void HideRecapViewReleaseLockPostfix()
    {
        s_showRecapInFlight = false;
        s_showRecapStartedAt = -1f;
    }

    private static bool BoardDeckShowAlternateGuardPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm == null) return false;
            ReplayState rs = AppState.CurrentState as ReplayState;
            bool isInReplayState = rs != null;
            bool isReplayExitRequested = isInReplayState && s_replayExitRequestedField != null && s_replayExitRequestedField(rs);
            bool isReplaying = isInReplayState && rs.IsReplaying;
            return global::BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldAllowBoardDeckShowAlternate(
                isInReplayState: isInReplayState,
                isReplayExitRequested: isReplayExitRequested,
                isBoardFlipped: bm.IsBoardFlipped,
                isRecapViewOpen: bm.IsRecapViewOpen,
                isReplaying: isReplaying);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardDeckShowAlternateGuardPrefix), ex);
            return true;
        }
    }

    private static void ReplayStateExitCloseRecapPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm != null && (bm.IsRecapViewOpen || bm.IsBoardFlipped || (bm.StorageMoving && !Data.IsStorageOpen) || HasResidualRecapVisuals(bm)))
            {
                ForceCloseRecapViewImmediate(bm, "ReplayState.Exit");
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ReplayStateExitCloseRecapPrefix), ex);
        }
    }

    private static void NewDayPlayCloseRecapPrefix()
    {
        try
        {
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm != null && (bm.IsRecapViewOpen || bm.IsBoardFlipped || (bm.StorageMoving && !Data.IsStorageOpen) || HasResidualRecapVisuals(bm)))
            {
                ForceCloseRecapViewImmediate(bm, "NewDayTransition.PlayNewDay");
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(NewDayPlayCloseRecapPrefix), ex);
        }
    }

    private static void ReplayStateOnExitCloseRecapPrefix()
    {
        try
        {
            s_showRecapInFlight = false;
            s_showRecapStartedAt = -1f;
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm != null && (bm.IsRecapViewOpen || bm.IsBoardFlipped || (bm.StorageMoving && !Data.IsStorageOpen) || HasResidualRecapVisuals(bm)))
            {
                ForceCloseRecapViewImmediate(bm, "ReplayState.OnExit");
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ReplayStateOnExitCloseRecapPrefix), ex);
        }
    }

    private static void ShowReplayButtonsTrackPrefix(BoardManager __instance)
    {
        if (__instance != null && s_bmShowReplayButtonsRunningField != null && !s_bmShowReplayButtonsRunningField(__instance))
        {
            s_showReplayButtonsStartedAt = Time.realtimeSinceStartup;
        }
    }

    private static Exception ShowReplayButtonsFinalizer(BoardManager __instance, Exception __exception)
    {
        if (__exception != null)
        {
            try
            {
                if (__instance != null && s_bmShowReplayButtonsRunningField != null)
                {
                    s_bmShowReplayButtonsRunningField(__instance) = false;
                }
                s_showReplayButtonsStartedAt = -1f;
                LogHookErrorThrottled("BoardManager.ShowReplayAndRecapButtons.Finalizer", __exception);
            }
            catch { }
        }
        return __exception;
    }

    private static void ReplayStateReplayEntryPrefix()
    {
        try
        {
            // 入口强制清除残留悬停暂停，杜绝 ReplayState.Replay() 卡死在 GamePauseHandler() / ToggleIsMoving()
            GameServiceManager gsm = Singleton<GameServiceManager>.Instance;
            if (gsm != null && gsm.GamePaused)
            {
                gsm.PauseOrUnpauseGame(toPauseOrUnpause: false);
            }
            if (Time.timeScale <= 0.01f)
            {
                Time.timeScale = 1f;
            }

            s_replayStartedAt = Time.realtimeSinceStartup;
            s_replaySimulateEntered = false;
            s_replaySimulateEndedAt = -1f;
            s_replayPausedSince = -1f;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ReplayStateReplayEntryPrefix), ex);
        }
    }

    private static void ReplayStateExitResetWatchdogPostfix()
    {
        ResetReplayWatchdogState();
        s_showRecapInFlight = false;
        s_showRecapStartedAt = -1f;
    }

    private static void ResetReplayWatchdogState()
    {
        s_replayStartedAt = -1f;
        s_replaySimulateEntered = false;
        s_replaySimulateEndedAt = -1f;
        s_replayPausedSince = -1f;
    }

    internal static void NotifyReplayCombatSimulateEnded()
    {
        if (AppState.CurrentState is ReplayState rs && rs.IsReplaying)
        {
            s_replaySimulateEntered = true;
            s_replaySimulateEndedAt = Time.realtimeSinceStartup;
        }
    }

    private static bool BlockHoverPauseDuringReplayPrefix()
    {
        try
        {
            if (AppState.CurrentState is ReplayState rs && rs.IsReplaying)
            {
                return false;
            }
        }
        catch { }
        return true;
    }

    private static bool BlockLerpPauseDuringReplayPrefix(bool startCountdown)
    {
        try
        {
            if (startCountdown && AppState.CurrentState is ReplayState rs && rs.IsReplaying)
            {
                return false;
            }
        }
        catch { }
        return true;
    }

    private static void PendingRemovalShowTrackPostfix(CardsPendingRemovalTriggerComponent __instance)
    {
        if (__instance != null && AppState.CurrentState is ReplayState)
        {
            s_activePendingRemovalComp = __instance;
            s_activePendingRemovalStartedAt = Time.realtimeSinceStartup;
        }
    }

    private static bool IsAnyModalPopupOpen()
    {
        try
        {
            PopupManager pm = Services.Get<PopupManager>();
            if (pm != null && pm.IsAnyPopupOpen)
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void ForceRecoverStuckReplay(ReplayState rs, string reason)
    {
        try
        {
            s_log?.LogWarning($"[VanillaHotpath] Replay 看门狗触发强恢复（原因：{reason}），正在解冻暂停与回放按钮...");

            GameServiceManager gsm = Singleton<GameServiceManager>.Instance;
            if (gsm != null && gsm.GamePaused)
            {
                gsm.PauseOrUnpauseGame(toPauseOrUnpause: false);
            }
            if (Time.timeScale <= 0.01f)
            {
                Time.timeScale = 1f;
            }

            // 复位 AppState.BlockInput 与 _inputBlocks
            try
            {
                s_appStateInputBlocksField?.SetValue(null, 0);
                if (s_appStateBlockInputProp != null && s_appStateBlockInputProp.SetMethod != null)
                {
                    s_appStateBlockInputProp.SetValue(null, false);
                }
                else
                {
                    s_appStateBlockInputBackingField?.SetValue(null, false);
                }
            }
            catch { }

            // 复位 ReplayState.IsReplaying = false
            try
            {
                s_replayIsReplayingProp?.SetValue(rs, false);
            }
            catch { }

            // 复位 BoardManager 状态并重新展示 Replay / Recap / Continue 按钮
            BoardManager bm = Singleton<BoardManager>.Instance;
            if (bm != null)
            {
                try { bm.StorageMoving = false; } catch { }
                try
                {
                    if (bm.IsBoardFlipped && !bm.IsRecapViewOpen)
                    {
                        bm.FlipBoard();
                        // 若 FlipBoard 异常未能翻回，直接归位属性
                        if (bm.IsBoardFlipped && s_bmIsBoardFlippedProp != null && s_bmIsBoardFlippedProp.SetMethod != null)
                        {
                            s_bmIsBoardFlippedProp.SetValue(bm, false);
                        }
                    }
                }
                catch
                {
                    try { s_bmIsBoardFlippedProp?.SetValue(bm, false); } catch { }
                }

                if (s_bmShowReplayButtonsRunningField != null)
                {
                    s_bmShowReplayButtonsRunningField(bm) = false;
                }
                s_showReplayButtonsStartedAt = -1f;
                s_showRecapInFlight = false;
                s_showRecapStartedAt = -1f;

                try { bm.ShowReplayAndRecapButtons(show: true); } catch { }
                try { bm.ShowCurrentEncounterPortrait(show: true); } catch { }
                try { bm.ToggleOpponentPortrait(isVisible: true); } catch { }
            }

            ResetReplayWatchdogState();
        }
        catch (Exception ex)
        {
            ResetReplayWatchdogState();
            LogHookErrorThrottled(nameof(ForceRecoverStuckReplay), ex);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 二、P0-3：消除 PC 端「每场战斗第一次出伤特效超级卡顿」
    //     1) 盘活 Events.PrePoolEmitters + 战前翻牌空窗分帧预热 VFX + 幕后 PSO 预编
    //     2) ScrollingTextController 核心飘字对象池与 TMP 材质/常用字符预热
    //     3) 斩断战斗中 VOPlayer 同步 Addressables.WaitForCompletion() 阻塞
    // ═══════════════════════════════════════════════════════════════════════════

    private static void InstallFirstHitVfxAndAudioWarmupPatches()
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // 1. 绑定 VFXManager.InstantiateVFX(string) + 监听战前空窗期入口与 Events.PrePoolEmitters
        s_vfxMgrAssetLoaderField = typeof(VFXManager).GetField("_assetLoader", anyInst);
        s_vfxPlayableDirectorType = s_abilityDirectorField?.FieldType ?? AccessTools.TypeByName("UnityEngine.Playables.PlayableDirector");
        MethodInfo instByAddrMi = AccessTools.Method(typeof(VFXManager), "InstantiateVFX", new[] { typeof(string) });
        if (instByAddrMi != null)
        {
            try
            {
                s_vfxMgrInstantiateByAddrDelegate = (Func<VFXManager, string, Task<GameObject>>)Delegate.CreateDelegate(
                    typeof(Func<VFXManager, string, Task<GameObject>>), instByAddrMi);
            }
            catch { }
        }

        PatchMethodSafe(
            AccessTools.Method(typeof(CombatState), "OnEnter", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CombatStateOnEnterWarmupPostfix)),
            label: "Warmup.P0_3.CombatState.OnEnter.PrewarmVfx");

        PatchMethodSafe(
            AccessTools.Method(typeof(PVPCombatState), "OnEnter", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CombatStateOnEnterWarmupPostfix)),
            label: "Warmup.P0_3.PVPCombatState.OnEnter.PrewarmVfx");

        Type combatSimHandlerType = typeof(AppState).Assembly.GetType("TheBazaar.CombatSimHandler")
            ?? AccessTools.TypeByName("TheBazaar.CombatSimHandler");
        if (combatSimHandlerType != null)
        {
            MethodInfo handleMsgMi = AccessTools.Method(combatSimHandlerType, "HandleMessage", new[] { typeof(NetMessageCombatSim) });
            if (handleMsgMi != null)
            {
                PatchMethodSafe(
                    handleMsgMi,
                    prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CombatSimHandleMessageWarmupPrefix)),
                    label: "Warmup.P0_3.CombatSimHandler.HandleMessage.PrewarmVfx");
            }
        }

        SubscribeWarmupEvents();

        // 2. ScrollingTextController.Awake 兜底核心飘字 prewarmCount >= 4 + TMP 材质与常用字符预热
        s_sctTypeConfigField = typeof(ScrollingTextController).GetField("_typeConfig", anyInst);
        s_sctPrefabPoolsField = typeof(ScrollingTextController).GetField("_prefabPoolsByGuid", anyInst);
        s_sctContainerTextField = typeof(ScrollingTextContainer).GetField("text", anyInst);
        s_sctContainerPrefixTextField = typeof(ScrollingTextContainer).GetField("prefixText", anyInst);
        s_sctContainerSetMatMi = AccessTools.Method(typeof(ScrollingTextContainer), "SetTextMaterial", new[] { typeof(Material) });
        Type poolStateType = typeof(ScrollingTextController).GetNestedType("PrefabPoolState", BindingFlags.NonPublic | BindingFlags.Public);
        s_sctPoolInactiveField = poolStateType?.GetField("InactivePool", anyInst);

        PatchMethodSafe(
            AccessTools.Method(typeof(ScrollingTextController), "Awake", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ScrollingTextAwakeBoostPrewarmPrefix)),
            label: "Warmup.P0_3.ScrollingTextController.Awake.MinPrewarm4");

        PatchMethodSafe(
            AccessTools.Method(typeof(ScrollingTextController), "PrewarmPoolsAsync", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ScrollingTextPrewarmPoolsPostfix)),
            label: "Warmup.P0_3.ScrollingTextController.PrewarmPoolsAsync.WarmTmpAndMat");

        // 3. VOPlayer / CardAudioHandler 异步预载遭遇 VO Bank（仅 20.x 启用；21.1 已原生内置 PlayVOWhenLoaded + SoundManager.LoadVOBankAsync）
        const BindingFlags anyMember = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        s_voLateCardAudioLoadField = typeof(VOPlayer).GetField("LateCardAudioLoad", anyMember);
        s_voLateCardAudioCardField = typeof(VOPlayer).GetField("LateCardAudioBazaarCard", anyMember);
        s_voIsSilentEncounterField = typeof(VOPlayer).GetField("IsSilentEncounter", anyInst);
        s_voNonTutorialEnabledField = typeof(VOPlayer).GetField("NonTutorialVOEnabled", anyInst);
        s_voGetPlaybackStateMi = AccessTools.Method(typeof(VOPlayer), "GetVOPlaybackState", Type.EmptyTypes);
        s_voIsTutorialPlayingMi = AccessTools.Method(typeof(VOPlayer), "IsTutorialVOPlaying", Type.EmptyTypes);
        s_cardAudioCharBankField = typeof(CardAudio).GetField("CharacterBank", anyInst);
        s_cardAudioCharBankAssetField = typeof(CardAudio).GetField("CharacterBankAsset", anyInst);
        // S20 旧版元数据 Bank 卸载标记（S21 PTR 中 CardAudio 已移除该字段，仅保留 isInitialized）
        s_cardAudioMetaUnloadedField = FindOptionalLegacyField(typeof(CardAudio), "isMetadataBankUnloaded");
        s_cardAudioInitMi = AccessTools.Method(typeof(CardAudio), "InitializeCardAudio", Type.EmptyTypes);
        s_cahPreloadAudioField = typeof(CardAudioHandler).GetField("PreloadCardAudio", anyInst);
        s_cahActiveAudioField = typeof(CardAudioHandler).GetField("ActiveCardAudio", anyInst);
        s_cahHeroAudioField = typeof(CardAudioHandler).GetField("HeroCardAudio", anyInst);
        s_cahDismissAudioMi = AccessTools.Method(typeof(CardAudioHandler), "DismissCardAudio", Type.EmptyTypes);

        s_smBanksField = typeof(SoundManager).GetField("Banks", anyInst);
        s_smBanksVoMetaField = typeof(SoundManager).GetField("BanksVOMetadata", anyInst);
        s_smQuittingField = typeof(SoundManager).GetField("_quitting", anyInst);
        s_smAddBankMi = AccessTools.Method(typeof(SoundManager), "AddBank");
        int addBankParamCount = 0;
        if (s_smAddBankMi != null)
        {
            ParameterInfo[] addParams = s_smAddBankMi.GetParameters();
            addBankParamCount = addParams.Length;
            if (addParams.Length > 0 && addParams[0].ParameterType.IsEnum)
            {
                s_fmodBankEnumType = addParams[0].ParameterType;
                try { s_fmodBankTypeVoValue = Enum.Parse(s_fmodBankEnumType, "Vo", ignoreCase: true); } catch { }
            }
        }

        bool hasVanillaLoadVoBankAsync = AccessTools.Method(typeof(SoundManager), "LoadVOBankAsync") != null;
        bool hasVanillaPlayVoWhenLoaded = AccessTools.Method(typeof(VOPlayer), "PlayVOWhenLoaded") != null;
        s_legacyVoSyncGuardEnabled = global::BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldEnableLegacy20xVoSyncGuard(
            hasLateCardAudioLoadField: s_voLateCardAudioLoadField != null,
            isLateCardAudioLoadStatic: s_voLateCardAudioLoadField != null && s_voLateCardAudioLoadField.IsStatic,
            hasVanillaLoadVoBankAsync: hasVanillaLoadVoBankAsync,
            hasVanillaPlayVoWhenLoaded: hasVanillaPlayVoWhenLoaded,
            soundManagerAddBankParamCount: addBankParamCount);

        if (s_legacyVoSyncGuardEnabled)
        {
            MethodInfo latePrepMi = AccessTools.Method(typeof(VOPlayer), "LateCardAudioPrep", new[] { typeof(ITCard) });
            if (latePrepMi != null)
            {
                PatchMethodSafe(
                    latePrepMi,
                    postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoPlayerLatePrepAsyncPreloadPostfix)),
                    label: "Warmup.P0_3.VOPlayer.LateCardAudioPrep.AsyncBankPreload");
            }
        }
    }

    private static readonly Action<HashSet<string>> s_onPrePoolEmittersAction = OnPrePoolEmittersWarmup;
    private static readonly Action s_onCombatStartedAction = OnCombatStartedTrackReplay;
    private static readonly Action s_onCombatEndedAction = OnCombatEndedTrackReplay;
    private static readonly Action s_onReplayEndedAction = OnReplayEndedTrackReset;
    private static object s_evtPrePoolEmittersObj;
    private static object s_evtCombatStartedObj;
    private static object s_evtCombatEndedObj;
    private static object s_evtReplayEndedObj;

    private static void SubscribeWarmupEvents()
    {
        if (s_eventsSubscribedForWarmup) return;
        try
        {
            Type eventsType = typeof(Data).Assembly.GetType("TheBazaar.Events") ?? AccessTools.TypeByName("TheBazaar.Events");
            if (eventsType == null) return;

            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            s_evtPrePoolEmittersObj = eventsType.GetField("PrePoolEmitters", anyStatic)?.GetValue(null);
            s_evtCombatStartedObj = eventsType.GetField("CombatStarted", anyStatic)?.GetValue(null);
            s_evtCombatEndedObj = eventsType.GetField("CombatEnded", anyStatic)?.GetValue(null);
            s_evtReplayEndedObj = eventsType.GetField("ReplayEnded", anyStatic)?.GetValue(null);

            TryInvokeEventAddRemove(s_evtPrePoolEmittersObj, "AddListener", s_onPrePoolEmittersAction, includeNullSubscriber: true);
            TryInvokeEventAddRemove(s_evtCombatStartedObj, "AddListener", s_onCombatStartedAction, includeNullSubscriber: true);
            TryInvokeEventAddRemove(s_evtCombatEndedObj, "AddListener", s_onCombatEndedAction, includeNullSubscriber: true);
            TryInvokeEventAddRemove(s_evtReplayEndedObj, "AddListener", s_onReplayEndedAction, includeNullSubscriber: true);
            s_eventsSubscribedForWarmup = true;
        }
        catch (Exception ex)
        {
            LogWarnOnce("Warmup.SubscribeEvents", $"Failed to subscribe PrePoolEmitters/Replay events: {ex.Message}");
        }
    }

    private static void UnsubscribeWarmupEvents()
    {
        if (!s_eventsSubscribedForWarmup) return;
        s_eventsSubscribedForWarmup = false;
        try { TryInvokeEventAddRemove(s_evtPrePoolEmittersObj, "RemoveListener", s_onPrePoolEmittersAction, includeNullSubscriber: false); } catch { }
        try { TryInvokeEventAddRemove(s_evtCombatStartedObj, "RemoveListener", s_onCombatStartedAction, includeNullSubscriber: false); } catch { }
        try { TryInvokeEventAddRemove(s_evtCombatEndedObj, "RemoveListener", s_onCombatEndedAction, includeNullSubscriber: false); } catch { }
        try { TryInvokeEventAddRemove(s_evtReplayEndedObj, "RemoveListener", s_onReplayEndedAction, includeNullSubscriber: false); } catch { }
        s_evtPrePoolEmittersObj = null;
        s_evtCombatStartedObj = null;
        s_evtCombatEndedObj = null;
        s_evtReplayEndedObj = null;
    }

    private static void TryInvokeEventAddRemove(object eventObj, string methodName, Delegate handler, bool includeNullSubscriber)
    {
        if (eventObj == null || handler == null) return;
        Type t = eventObj.GetType();
        Type handlerType = handler.GetType();
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        if (includeNullSubscriber)
        {
            MethodInfo mi = t.GetMethod(methodName, anyInst, null, new[] { handlerType, typeof(MonoBehaviour) }, null);
            mi?.Invoke(eventObj, new object[] { handler, null });
        }
        else
        {
            MethodInfo mi = t.GetMethod(methodName, anyInst, null, new[] { handlerType }, null);
            mi?.Invoke(eventObj, new object[] { handler });
        }
    }

    private static void OnCombatStartedTrackReplay()
    {
        if (AppState.CurrentState is ReplayState rs && rs.IsReplaying)
        {
            s_replaySimulateEntered = true;
            s_replaySimulateEndedAt = -1f;
        }
    }

    private static void OnCombatEndedTrackReplay()
    {
        try
        {
            // ReplayState.Replay() 直接调用 CombatSimHandler.Simulate() 不经过 HandleMessage()/UnsubscribeFromEvents()，
            // 仅在此处 Events.CombatEnded 回调里才能激活判据 B 并同步执行轻量 Emitter 委托与临时字典清扫。
            if (AppState.CurrentState is ReplayState rs && rs.IsReplaying)
            {
                NotifyReplayCombatSimulateEnded();
                ClearAllEmitterProjectileDelegates();
                object handler = s_appStateCombatSimHandlerField?.GetValue(null);
                if (handler != null)
                {
                    ClearCombatSimHandlerTransientDicts(handler);
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnCombatEndedTrackReplay), ex);
        }
    }

    private static void OnReplayEndedTrackReset()
    {
        ResetReplayWatchdogState();
    }

    private static void OnPrePoolEmittersWarmup(HashSet<string> vfxOverrides)
    {
        try
        {
            EnqueueCoreCombatVfxIfNeeded();
            if (vfxOverrides != null && vfxOverrides.Count > 0)
            {
                foreach (string key in vfxOverrides)
                {
                    EnqueueVfxAddressForWarmup(key);
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OnPrePoolEmittersWarmup), ex);
        }
    }

    private static void CombatStateOnEnterWarmupPostfix()
    {
        try
        {
            EnqueueCoreCombatVfxIfNeeded();
            object cachedSim = s_appStateCachedCombatSimField?.GetValue(null);
            if (cachedSim is NetMessageCombatSim msg)
            {
                EnqueueCombatMessageVfxKeys(msg);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CombatStateOnEnterWarmupPostfix), ex);
        }
    }

    private static void CombatSimHandleMessageWarmupPrefix(NetMessageCombatSim message)
    {
        try
        {
            EnqueueCoreCombatVfxIfNeeded();
            EnqueueCombatMessageVfxKeys(message);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CombatSimHandleMessageWarmupPrefix), ex);
        }
    }

    private static void EnqueueCombatMessageVfxKeys(NetMessageCombatSim message)
    {
        var vfxKeys = message?.Data?.VfxKeys;
        if (vfxKeys == null || vfxKeys.Count == 0) return;

        for (int i = 0; i < vfxKeys.Count; i++)
        {
            string key = vfxKeys[i];
            if (!string.IsNullOrWhiteSpace(key))
            {
                EnqueueVfxAddressForWarmup(key);
            }
        }
    }

    private static VFXManager ResolveVfxManager()
    {
        try
        {
            VFXManager mgr = Services.Get<VFXManager>();
            if (mgr != null) return mgr;
        }
        catch { }

        try
        {
            return UnityEngine.Object.FindFirstObjectByType<VFXManager>();
        }
        catch
        {
            return null;
        }
    }

    private static void EnqueueCoreCombatVfxIfNeeded()
    {
        if (s_coreVfxQueuedThisRun) return;
        VFXManager mgr = ResolveVfxManager();
        if (mgr == null) return;

        s_coreVfxQueuedThisRun = true;
        for (int i = 0; i < s_coreCombatPrewarmActions.Length; i++)
        {
            try
            {
                AssetReference assetRef = mgr.GetVFX(s_coreCombatPrewarmActions[i]);
                if (assetRef == null) continue;
                string key = assetRef.ToString();
                if (string.IsNullOrEmpty(key) || !s_vfxWarmupEnqueuedOrDone.Add("ref:" + key)) continue;
                s_vfxWarmupQueue.Enqueue(new VfxWarmupWorkItem("ref:" + key, assetRef, null));
            }
            catch { }
        }
    }

    private static void EnqueueVfxAddressForWarmup(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;
        string trimmed = address.Trim();
        if (!s_vfxWarmupEnqueuedOrDone.Add("addr:" + trimmed)) return;
        s_vfxWarmupQueue.Enqueue(new VfxWarmupWorkItem("addr:" + trimmed, null, trimmed));
    }

    /// <summary>
    /// 主线程每帧极轻入口（由 PerfOptimizerModule.PerfRuntimeBehaviour.Update 调用）：
    ///   1) 若有待预热的战斗 VFX，每帧最多派发 2 个异步预加载入池 + 幕后静默 PSO 预编；
    ///   2) 每 0.25s 跑一次零分配看门狗：ReplayState 下守护 Replay/Buttons/PendingRemoval/按钮失步，
    ///      非 ReplayState 下兜底自愈跨态泄漏的 RecapView/IsBoardFlipped 翻板死锁。
    /// </summary>
    internal static void TickReplayWatchdogAndVfxWarmup()
    {
        if (!s_installed) return;

        // A. 分帧排空战前 VFX 预热队列（队列空时 1 条整型判断秒退，零开销）
        if (s_vfxWarmupQueue.Count > 0 && s_vfxWarmupInFlight < 3)
        {
            DrainVfxWarmupQueueThisFrame();
        }

        // B. 0.25s 低频零分配看门狗（仅 ReplayState 内防回放软锁；M25 跨态轮询旧看门狗已确认由源头退出拦截覆盖且实验 0 触发，已移除）
        float now = Time.realtimeSinceStartup;
        if (now < s_nextReplayWatchdogCheckAt) return;
        s_nextReplayWatchdogCheckAt = now + 0.25f;

        if (AppState.CurrentState is ReplayState rs)
        {
            TickReplayStateWatchdog(rs, now);
        }
    }

    private static void DrainVfxWarmupQueueThisFrame()
    {
        VFXManager mgr = ResolveVfxManager();
        if (mgr == null) return;

        int dispatched = 0;
        while (dispatched < 2 && s_vfxWarmupInFlight < 3 && s_vfxWarmupQueue.Count > 0)
        {
            VfxWarmupWorkItem item = s_vfxWarmupQueue.Dequeue();
            dispatched++;
            s_vfxWarmupInFlight++;
            _ = ExecuteSingleVfxWarmupAsync(mgr, item);
        }
    }

    private static bool DoesVfxAddressExist(VFXManager mgr, string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        try
        {
            AssetLoader loader = (mgr != null ? s_vfxMgrAssetLoaderField?.GetValue(mgr) as AssetLoader : null)
                ?? Services.Get<AssetLoader>();
            if (loader == null) return true;

            if (loader.DoesAddressExist(address)) return true;
            string emitterAddr = address.Replace("/Projectiles/", "/Emitters/");
            if (!string.Equals(emitterAddr, address, StringComparison.Ordinal) && loader.DoesAddressExist(emitterAddr))
            {
                return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static async Task ExecuteSingleVfxWarmupAsync(VFXManager mgr, VfxWarmupWorkItem item)
    {
        try
        {
            if (mgr == null) return;

            GameObject go = null;
            if (item.AssetRef != null)
            {
                go = await mgr.InstantiateVFX(item.AssetRef);
            }
            else if (!string.IsNullOrEmpty(item.Address) && s_vfxMgrInstantiateByAddrDelegate != null)
            {
                if (!DoesVfxAddressExist(mgr, item.Address)) return;
                go = await s_vfxMgrInstantiateByAddrDelegate(mgr, item.Address);
            }

            if (!go) return;

            // 对首次新实例化 VFX 做一次幕后静默 Simulate(0.01f) + Clear() 以提前触发 GPU Shader/PSO 预编
            if (s_psoWarmedVfxKeys.Add(item.Key))
            {
                WarmParticleSystemsOffscreen(go);
            }

            // 若既无 Emitter 也无 PlayableDirector（不在 VFXManager 缓存字典中）：
            // 有 Poolable 则归池，无 Poolable 则在完成 PSO 预热后立即 Destroy，严禁孤儿激活态残留场景根
            Type directorType = s_vfxPlayableDirectorType ?? s_abilityDirectorField?.FieldType;
            bool isCachedEmitterOrDirector = go.GetComponent<Emitter>() != null
                || (directorType != null && go.GetComponent(directorType) != null);
            if (!isCachedEmitterOrDirector)
            {
                Poolable poolable = go.GetComponent<Poolable>();
                if (poolable != null)
                {
                    if (!poolable.InPool)
                    {
                        go.PoolObject();
                    }
                }
                else
                {
                    UnityEngine.Object.Destroy(go);
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled("VfxWarmup.Execute", ex);
        }
        finally
        {
            if (s_vfxWarmupInFlight > 0) s_vfxWarmupInFlight--;
        }
    }

    private static void WarmParticleSystemsOffscreen(GameObject go)
    {
        if (!go) return;
        Transform tr = go.transform;
        Vector3 savedPos = tr.position;
        try
        {
            s_psWarmScratch.Clear();
            go.GetComponentsInChildren(true, s_psWarmScratch);
            if (s_psWarmScratch.Count == 0) return;

            tr.position = new Vector3(0f, -9999f, 0f);
            for (int i = 0; i < s_psWarmScratch.Count; i++)
            {
                ParticleSystem ps = s_psWarmScratch[i];
                if (ps == null) continue;
                ps.Simulate(0.01f, withChildren: false, restart: true, fixedTimeStep: false);
                ps.Clear(withChildren: false);
            }
        }
        catch { }
        finally
        {
            s_psWarmScratch.Clear();
            if (tr != null)
            {
                tr.position = savedPos;
            }
        }
    }

    private static void TickReplayStateWatchdog(ReplayState rs, float now)
    {
        // 1. ShowReplayAndRecapButtons 异步异常防永久锁死（> 4.0s 自动复位）
        BoardManager bm = Singleton<BoardManager>.Instance;
        if (bm != null && s_bmShowReplayButtonsRunningField != null)
        {
            if (s_bmShowReplayButtonsRunningField(bm))
            {
                if (s_showReplayButtonsStartedAt < 0f) s_showReplayButtonsStartedAt = now;
                else if ((now - s_showReplayButtonsStartedAt) > 4.0f)
                {
                    s_bmShowReplayButtonsRunningField(bm) = false;
                    s_showReplayButtonsStartedAt = -1f;
                    s_log?.LogWarning("[VanillaHotpath] BoardManager._showReplayAndRecapButtonsRunning 超时 4.0s 未复位，已自动解锁。");
                }
            }
            else
            {
                s_showReplayButtonsStartedAt = -1f;
            }
        }

        // 2. CardsPendingRemovalTriggerComponent 在 ReplayState 下 5.0s 看门狗
        if (s_activePendingRemovalComp != null && s_pendingRemovalPerformingField != null)
        {
            if (!s_activePendingRemovalComp || !s_pendingRemovalPerformingField(s_activePendingRemovalComp))
            {
                s_activePendingRemovalComp = null;
                s_activePendingRemovalStartedAt = -1f;
            }
            else if (s_activePendingRemovalStartedAt > 0f && (now - s_activePendingRemovalStartedAt) > 5.0f)
            {
                s_pendingRemovalPerformingField(s_activePendingRemovalComp) = false;
                s_activePendingRemovalComp = null;
                s_activePendingRemovalStartedAt = -1f;
                s_log?.LogWarning("[VanillaHotpath] ReplayState 下 CardsPendingRemovalTriggerComponent 超时 5.0s，已重置 _isPerformingTask=false 打破死等。");
            }
        }

        // 2b. ReplayState 按钮失步兜底：Recap 打开且非异步造卡/翻板期间，若 Back 按钮缺失却露出 Continue，自动恢复 Back 按钮
        if (!rs.IsReplaying && bm != null && !bm.StorageMoving && !IsRecapViewLoading() && bm.IsRecapViewOpen)
        {
            BoardRecapReplayButtonsController btns = bm.RecapReplayButtons;
            if (btns != null && btns.ShownBack == null && btns.ShownContinue != null)
            {
                TryRestoreRecapButtonsMode(bm, showBackButtons: true);
                s_log?.LogWarning("[VanillaHotpath] 检测到 ReplayState 下 Recap 打开但按钮失步露出 Continue，已自动恢复 Back 按钮。");
            }
        }

        // 3. ReplayState.IsReplaying == true 三重死锁判定
        if (!rs.IsReplaying)
        {
            if (s_replayStartedAt > 0f) ResetReplayWatchdogState();
            return;
        }

        if (s_replayStartedAt < 0f)
        {
            s_replayStartedAt = now;
        }

        // 判据 A：无模态弹窗打开却 GamePaused == true 超过 3.0s
        GameServiceManager gsm = Singleton<GameServiceManager>.Instance;
        if (gsm != null && gsm.GamePaused && !IsAnyModalPopupOpen())
        {
            if (s_replayPausedSince < 0f) s_replayPausedSince = now;
            else if ((now - s_replayPausedSince) > 3.0f)
            {
                ForceRecoverStuckReplay(rs, "GamePaused 无弹窗持续 > 3.0s");
                return;
            }
        }
        else
        {
            s_replayPausedSince = -1f;
        }

        // 判据 B：Simulate() 已结束但 > 3.5s 仍未退出 IsReplaying
        if (s_replaySimulateEndedAt > 0f && (now - s_replaySimulateEndedAt) > 3.5f)
        {
            ForceRecoverStuckReplay(rs, "Simulate 结束后 > 3.5s 仍卡在 IsReplaying");
            return;
        }

        // 判据 C：触发 Replay 后 > 4.5s 仍未进入 Simulate()
        if (!s_replaySimulateEntered && (now - s_replayStartedAt) > 4.5f)
        {
            ForceRecoverStuckReplay(rs, "点击 Replay 后 > 4.5s 未进入 Simulate");
        }
    }

    // ── ScrollingTextController 对象池与 TMP 预热 ─────────────────────────────────

    private static void ScrollingTextAwakeBoostPrewarmPrefix(ScrollingTextController __instance)
    {
        try
        {
            if (__instance == null || s_sctTypeConfigField == null) return;
            if (s_sctTypeConfigField.GetValue(__instance) is not ScrollingTextTypeConfigSO cfg || cfg.Entries == null) return;

            for (int i = 0; i < cfg.Entries.Count; i++)
            {
                var entry = cfg.Entries[i];
                if (entry == null || entry.maxTotalInstances <= 0) continue;

                // 兜底核心战斗飘字类型：Health(Loss/Gain)、Shield、Burn、Poison 至少预热 4 个
                bool isCore = entry.attributeType == EPlayerAttributeType.Health
                    || entry.attributeType == EPlayerAttributeType.Shield
                    || entry.attributeType == EPlayerAttributeType.Burn
                    || entry.attributeType == EPlayerAttributeType.Poison;
                if (isCore && entry.prewarmCount < 4)
                {
                    entry.prewarmCount = Mathf.Min(4, entry.maxTotalInstances);
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ScrollingTextAwakeBoostPrewarmPrefix), ex);
        }
    }

    private static void ScrollingTextPrewarmPoolsPostfix(ScrollingTextController __instance, Task __result)
    {
        if (__instance == null || __result == null) return;
        _ = WarmScrollingTextTmpAfterPrewarmAsync(__instance, __result);
    }

    private static async Task WarmScrollingTextTmpAfterPrewarmAsync(ScrollingTextController controller, Task prewarmTask)
    {
        try
        {
            await prewarmTask;
            if (controller == null || s_sctPrefabPoolsField == null || s_sctPoolInactiveField == null) return;

            IDictionary pools = s_sctPrefabPoolsField.GetValue(controller) as IDictionary;
            if (pools == null || pools.Count == 0) return;

            ScrollingTextTypeConfigSO cfg = s_sctTypeConfigField?.GetValue(controller) as ScrollingTextTypeConfigSO;
            Material sampleMat = null;
            if (cfg != null && cfg.Entries != null)
            {
                for (int i = 0; i < cfg.Entries.Count; i++)
                {
                    var st = cfg.Entries[i]?.settings;
                    if (st == null) continue;
                    PropertyInfo matProp = st.GetType().GetProperty("TextMaterial", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (matProp?.GetValue(st) is Material m && m != null)
                    {
                        sampleMat = m;
                        break;
                    }
                }
            }

            foreach (DictionaryEntry de in pools)
            {
                object poolState = de.Value;
                if (poolState == null) continue;
                if (s_sctPoolInactiveField.GetValue(poolState) is not Stack<ScrollingTextContainer> stack || stack.Count == 0) continue;

                ScrollingTextContainer container = stack.Peek();
                if (container == null) continue;

                // 1. 预热 TMP 字体常用数字与暴击字符到动态图集（仅执行一次）
                if (!s_sctTmpCharsWarmed)
                {
                    s_sctTmpCharsWarmed = true;
                    TryWarmTmpFontChars(s_sctContainerTextField?.GetValue(container) as TextMeshProUGUI);
                    TryWarmTmpFontChars(s_sctContainerPrefixTextField?.GetValue(container) as TextMeshProUGUI);
                }

                // 2. 提前触发 _prefixMaterial 克隆与 Shader 变体准备（对池内每个闲置容器）
                if (sampleMat != null && s_sctContainerSetMatMi != null)
                {
                    foreach (ScrollingTextContainer c in stack)
                    {
                        if (c == null) continue;
                        try { s_sctContainerSetMatMi.Invoke(c, new object[] { sampleMat }); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(WarmScrollingTextTmpAfterPrewarmAsync), ex);
        }
    }

    private static void TryWarmTmpFontChars(TextMeshProUGUI tmp)
    {
        if (tmp == null || tmp.font == null) return;
        try
        {
            tmp.font.TryAddCharacters("0123456789+-Crit暴击");
        }
        catch { }
    }

    // ── 斩断战斗中 VOPlayer 同步 Addressables.WaitForCompletion() 阻塞 ─────────────

    private static void VoPlayerLatePrepAsyncPreloadPostfix(ITCard itCard)
    {
        try
        {
            if (itCard == null) return;
            SoundManager sm = Services.Get<SoundManager>();
            CardAudioHandler cah = sm?.CardAudioHandler;
            if (sm == null || cah == null) return;

            CardAudio preload = s_cahPreloadAudioField?.GetValue(cah) as CardAudio;
            if (preload != null)
            {
                _ = PreloadCardAudioVoBanksAsync(sm, preload, promoteToActiveIfMatch: false, cah: cah, expectedCard: itCard);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoPlayerLatePrepAsyncPreloadPostfix), ex);
        }
    }

    /// <summary>
    /// 在 VOPlayer.PlayVO Prefix 中协同调用：
    ///   1) 若遭遇 VO 两张 Bank 均已预载就绪，原地安全完成 PreloadCardAudio -> ActiveCardAudio 晋升并置 LateCardAudioLoad=false，
    ///      随后放行原版 PlayVO 直接播音（既零卡顿、绝不静音，也彻底规避原版 CardAudio.LoadVOBank 的重复键 Debug.LogError）；
    ///   2) 若战斗中 Bank 尚未就绪，复用/启动后台异步预载并保持 LateCardAudioLoad=true 直到晋升完成（杜绝串音与永久静音），
    ///      跳过本句 VO 严禁主线程同步 WaitForCompletion()。
    /// 返回 true 表示已拦截（应跳过原版 PlayVO）；返回 false 表示放行原版继续播音。
    /// </summary>
    private static bool TryPreventSyncVoLoadInCombat(VOPlayer player, bool isHero)
    {
        try
        {
            if (!s_legacyVoSyncGuardEnabled || isHero || s_voLateCardAudioLoadField == null) return false;
            object lateTarget = s_voLateCardAudioLoadField.IsStatic ? null : player;
            if (!s_voLateCardAudioLoadField.IsStatic && lateTarget == null) return false;
            if (s_voLateCardAudioLoadField.GetValue(lateTarget) is not bool lateLoad || !lateLoad) return false;

            // 与原版 VOPlayer.PlayVO 入口早退条件对齐：静音遭遇/关闭 VO/教程播音/回放态直接放行原版早退，不误动 LateCardAudioLoad
            if (player != null)
            {
                if (s_voIsSilentEncounterField?.GetValue(player) is bool isSilent && isSilent) return false;
                if (s_voNonTutorialEnabledField?.GetValue(player) is bool voEnabled && !voEnabled) return false;
                if (s_voIsTutorialPlayingMi != null && s_voIsTutorialPlayingMi.Invoke(player, null) is bool tutPlaying && tutPlaying) return false;
            }
            if (AppState.CurrentState != null && AppState.CurrentState.IsReplayActive()) return false;

            SoundManager sm = Services.Get<SoundManager>();
            CardAudioHandler cah = sm?.CardAudioHandler;
            if (sm == null || cah == null) return false;

            CardAudio preload = s_cahPreloadAudioField?.GetValue(cah) as CardAudio;
            ITCard lateCard = s_voLateCardAudioCardField?.GetValue(null) as ITCard;
            if (preload == null || lateCard == null) return false;
            if (string.IsNullOrEmpty(lateCard.AudioKey) || lateCard.AudioKey == "Invalid") return false;
            if (lateCard.Type == ECardType.EncounterStep) return false;

            // 若上一句 VO 尚未播完，原版会直接 return 并保留 LateCardAudioLoad=true 等下次再切；仅确保后台预载已启动，不提前清标志
            if (player != null && s_voGetPlaybackStateMi != null)
            {
                object stateObj = s_voGetPlaybackStateMi.Invoke(player, null);
                if (stateObj is FMOD.Studio.PLAYBACK_STATE pbState && pbState != FMOD.Studio.PLAYBACK_STATE.STOPPED)
                {
                    _ = PreloadCardAudioVoBanksAsync(sm, preload, promoteToActiveIfMatch: false, cah: cah, expectedCard: lateCard);
                    return false;
                }
            }

            string metaBank = s_cardAudioCharBankField?.GetValue(preload) as string;
            string assetBank = s_cardAudioCharBankAssetField?.GetValue(preload) as string;
            bool metaReady = string.IsNullOrEmpty(metaBank) || sm.IsBankLoaded(metaBank, isMetadata: true);
            bool assetReady = string.IsNullOrEmpty(assetBank) || sm.IsBankLoaded(assetBank, isMetadata: false);

            // 两张 Bank 均已就绪：原地安全晋升 PreloadCardAudio -> ActiveCardAudio 并置 LateCardAudioLoad=false，
            // 放行原版 PlayVO 直接用新 ActiveCardAudio 播音，完全避开原版 CardAudio.LoadVOBank() 的重复键 LogError
            if (metaReady && assetReady)
            {
                PromotePreloadedCardAudioSafe(cah, preload, lateCard, clearLateLoadIfMatched: true);
                return false;
            }

            bool inCombatOrReplay = Data.IsInCombat || AppState.CurrentState is ReplayState;
            if (!inCombatOrReplay) return false;

            // 战斗中 Bank 尚未就绪：保持 LateCardAudioLoad=true 防止加载期间串音播成旧遭遇，
            // 复用在途异步加载并在完成后自动安全晋升及清理 LateCardAudioLoad
            int cardAudioId = preload.GetInstanceID();
            if (s_voPromoteInFlightIds.TryAdd(cardAudioId, 1))
            {
                _ = PreloadAndPromoteWithCleanupAsync(sm, preload, cah, lateCard, cardAudioId);
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryPreventSyncVoLoadInCombat), ex);
            return false;
        }
    }

    private static async Task PreloadAndPromoteWithCleanupAsync(
        SoundManager sm,
        CardAudio preload,
        CardAudioHandler cah,
        ITCard expectedCard,
        int cardAudioId)
    {
        try
        {
            await PreloadCardAudioVoBanksAsync(sm, preload, promoteToActiveIfMatch: true, cah: cah, expectedCard: expectedCard);
        }
        finally
        {
            s_voPromoteInFlightIds.TryRemove(cardAudioId, out _);
        }
    }

    private static bool SharesVoBank(CardAudio a, CardAudio b)
    {
        if (a == null || b == null) return false;
        if (ReferenceEquals(a, b)) return true;

        string aMeta = s_cardAudioCharBankField?.GetValue(a) as string;
        string bMeta = s_cardAudioCharBankField?.GetValue(b) as string;
        if (!string.IsNullOrEmpty(aMeta) && string.Equals(aMeta, bMeta, StringComparison.Ordinal))
        {
            return true;
        }

        string aAsset = s_cardAudioCharBankAssetField?.GetValue(a) as string;
        string bAsset = s_cardAudioCharBankAssetField?.GetValue(b) as string;
        return !string.IsNullOrEmpty(aAsset) && string.Equals(aAsset, bAsset, StringComparison.Ordinal);
    }

    private static bool PromotePreloadedCardAudioSafe(
        CardAudioHandler cah,
        CardAudio cardAudio,
        ITCard expectedCard,
        bool clearLateLoadIfMatched)
    {
        if (cah == null || cardAudio == null) return false;
        if (expectedCard != null && expectedCard.Type == ECardType.EncounterStep) return false;

        try
        {
            CardAudio curPreload = s_cahPreloadAudioField?.GetValue(cah) as CardAudio;
            if (!ReferenceEquals(curPreload, cardAudio))
            {
                return false;
            }

            try { s_cardAudioMetaUnloadedField?.SetValue(cardAudio, false); } catch { }

            CardAudio curActive = s_cahActiveAudioField?.GetValue(cah) as CardAudio;
            if (curActive != null)
            {
                CardAudio heroAudio = s_cahHeroAudioField?.GetValue(cah) as CardAudio;
                if (SharesVoBank(curActive, cardAudio) || SharesVoBank(curActive, heroAudio))
                {
                    // 新旧遭遇（或与英雄）共享同一 VO Bank：禁止调用 DismissCardAudio() 误卸载刚载入的共享 Bank
                    s_cahActiveAudioField?.SetValue(cah, null);
                }
                else
                {
                    s_cahDismissAudioMi?.Invoke(cah, null);
                }
            }

            s_cahPreloadAudioField.SetValue(cah, null);
            s_cahActiveAudioField?.SetValue(cah, cardAudio);
            s_cardAudioInitMi?.Invoke(cardAudio, null);

            if (clearLateLoadIfMatched && s_voLateCardAudioLoadField != null)
            {
                ITCard curLateCard = s_voLateCardAudioCardField?.GetValue(null) as ITCard;
                if (expectedCard == null || curLateCard == null || ReferenceEquals(curLateCard, expectedCard))
                {
                    s_voLateCardAudioLoadField.SetValue(null, false);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(PromotePreloadedCardAudioSafe), ex);
            return false;
        }
    }

    private static async Task PreloadCardAudioVoBanksAsync(
        SoundManager sm,
        CardAudio cardAudio,
        bool promoteToActiveIfMatch,
        CardAudioHandler cah,
        ITCard expectedCard)
    {
        if (sm == null || cardAudio == null) return;
        string metaBank = s_cardAudioCharBankField?.GetValue(cardAudio) as string;
        string assetBank = s_cardAudioCharBankAssetField?.GetValue(cardAudio) as string;

        bool assetOk = string.IsNullOrEmpty(assetBank)
            || sm.IsBankLoaded(assetBank, isMetadata: false)
            || await LoadSingleVoBankAsync(sm, assetBank, isMetadata: false);

        bool metaOk = string.IsNullOrEmpty(metaBank)
            || sm.IsBankLoaded(metaBank, isMetadata: true)
            || await LoadSingleVoBankAsync(sm, metaBank, isMetadata: true);

        if (assetOk && metaOk && cardAudio != null)
        {
            try { s_cardAudioMetaUnloadedField?.SetValue(cardAudio, false); } catch { }

            if (promoteToActiveIfMatch && cah != null && expectedCard != null && expectedCard.Type != ECardType.EncounterStep)
            {
                PromotePreloadedCardAudioSafe(cah, cardAudio, expectedCard, clearLateLoadIfMatched: true);
            }
        }
        else if (promoteToActiveIfMatch && cah != null && cardAudio != null && s_voLateCardAudioLoadField != null)
        {
            // 若异步加载失败且仍为当前预载遭遇，释放 LateCardAudioLoad 避免后续反复卡在失败重试循环
            try
            {
                CardAudio curPreload = s_cahPreloadAudioField?.GetValue(cah) as CardAudio;
                ITCard curLateCard = s_voLateCardAudioCardField?.GetValue(null) as ITCard;
                if (ReferenceEquals(curPreload, cardAudio)
                    && (expectedCard == null || curLateCard == null || ReferenceEquals(curLateCard, expectedCard)))
                {
                    s_voLateCardAudioLoadField.SetValue(null, false);
                }
            }
            catch { }
        }
    }

    private static Task<bool> LoadSingleVoBankAsync(SoundManager sm, string bankName, bool isMetadata)
    {
        if (!s_legacyVoSyncGuardEnabled || sm == null || string.IsNullOrEmpty(bankName) || s_smAddBankMi == null || s_fmodBankTypeVoValue == null)
        {
            return Task.FromResult(false);
        }
        if (sm.IsBankLoaded(bankName, isMetadata))
        {
            return Task.FromResult(true);
        }

        string inflightKey = (isMetadata ? "meta:" : "asset:") + bankName;
        var tcs = new TaskCompletionSource<bool>();
        Task<bool> activeTask = s_voBankAsyncLoading.GetOrAdd(inflightKey, tcs.Task);
        if (!ReferenceEquals(activeTask, tcs.Task))
        {
            // 并发调用者共享同一在途 Task<bool>，等待加载完成后再执行安全晋升
            return activeTask;
        }

        _ = LoadSingleVoBankCoreAsync(sm, bankName, isMetadata, inflightKey, tcs);
        return tcs.Task;
    }

    private static async Task LoadSingleVoBankCoreAsync(
        SoundManager sm,
        string bankName,
        bool isMetadata,
        string inflightKey,
        TaskCompletionSource<bool> tcs)
    {
        AsyncOperationHandle<TextAsset> handle = default;
        bool registered = false;
        bool succeeded = false;
        try
        {
            object targetDict = isMetadata ? s_smBanksVoMetaField?.GetValue(sm) : s_smBanksField?.GetValue(sm);
            if (targetDict == null) return;
            if (sm.IsBankLoaded(bankName, isMetadata))
            {
                succeeded = true;
                return;
            }

            handle = Addressables.LoadAssetAsync<TextAsset>(bankName);
            await handle.Task;

            if (sm == null || (s_smQuittingField?.GetValue(sm) is bool q && q))
            {
                return;
            }
            if (handle.Status != AsyncOperationStatus.Succeeded || handle.Result == null)
            {
                return;
            }
            if (sm.IsBankLoaded(bankName, isMetadata))
            {
                succeeded = true;
                return;
            }

            RuntimeManager.LoadBank(handle.Result);
            object res = s_smAddBankMi.Invoke(sm, new object[] { s_fmodBankTypeVoValue, bankName, targetDict, handle });
            registered = res is bool b && b;
            succeeded = registered;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled("VoBankAsyncPreload:" + bankName, ex);
        }
        finally
        {
            if (!registered && handle.IsValid())
            {
                try { Addressables.Release(handle); } catch { }
            }
            if (s_voBankAsyncLoading.TryGetValue(inflightKey, out Task<bool> cur) && ReferenceEquals(cur, tcs.Task))
            {
                s_voBankAsyncLoading.TryRemove(inflightKey, out _);
            }
            tcs.TrySetResult(succeeded);
        }
    }

    private static FieldInfo FindOptionalLegacyField(Type t, string fieldName)
    {
        if (t == null || string.IsNullOrEmpty(fieldName)) return null;
        for (Type cur = t; cur != null; cur = cur.BaseType)
        {
            foreach (var fi in cur.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (string.Equals(fi.Name, fieldName, StringComparison.Ordinal))
                    return fi;
            }
        }
        return null;
    }
}
