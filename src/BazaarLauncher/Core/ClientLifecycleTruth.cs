using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using Networking;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.SequenceFramework;
using TheBazaar.SequenceFramework.VisualSequences;
using TheBazaar.UI.Components;
using TheBazaar.UI.EncounterPicker;
using TheBazaar.Utilities;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BazaarLauncher.Core;

/// <summary>
/// Layer 3 客户端运行态唯一权威真相源（与 Android <c>BazaarLifecycleTruth</c> 1:1 语义镜像）：
/// 统一收口场景过渡、主菜单稳态、消息管线、新日遮罩、遭遇地毯展开、翻牌队列及货架退出/刷新规则判定，
/// 彻底终结各补丁/自愈看门狗各自拼凑 <c>Is*Busy</c> 引发的抢跑原版动画或双端行为漂移。
/// </summary>
internal static class ClientLifecycleTruth
{
    private static bool _handlesBound;
    private static FieldInfo _bmCardsBeingSpawnedField;
    private static FieldInfo _bmCardsBeingDealtField;
    private static FieldInfo _bmIsRevealingField;
    private static FieldInfo _bmIsHidingStorageItemsField;
    private static FieldInfo _bmCarpetLengthField;
    private static MethodInfo _bmEnableStorageMethod;
    private static FieldInfo _ccCardStateField;
    private static MethodInfo _ccIsAlreadyDisplayedMethod;
    private static MethodInfo _ccHoveredTooltipLockedMethod;
    private static MethodInfo _ccGetTooltipDataMethod;
    private static FieldInfo _ccPvpTooltipDataField;
    private static PropertyInfo _ccCardTooltipControllerProp;
    private static FieldInfo _tpCardTooltipsBlockedField;
    private static FieldInfo _tpCardTooltipDataModelField;
    private static FieldInfo _tpCardTooltipControllerField;
    private static FieldInfo _tpMobileTooltipSideSwapTaskField;
    private static FieldInfo _ttcNodeSeqCompField;
    private static FieldInfo _ttcHasShownField;
    private static FieldInfo _ttcCanvasGroupField;
    private static FieldInfo _ttcRootCanvasField;
    private static FieldInfo _ttcFadeInSeqField;
    private static FieldInfo _ttcFadeOutSeqField;
    private static FieldInfo _ttcMobileScrollRectField;
    private static PropertyInfo _ttcMobileTooltipShowOffsetProp;
    private static FieldInfo _ttcMobileTooltipShowOffsetField;
    private static FieldInfo _ttcIsLockedField;
    private static PropertyInfo _ttcCurrentCardProp;
    private static PropertyInfo _ttcCurrentTooltipDataProp;
    private static PropertyInfo _ttcCanvasHiderProp;
    private static PropertyInfo _ttcIsLegendTrayOnlyProp;
    private static MethodInfo _ttcClearCurrentCardMethod;
    private static FieldInfo _nscIsCompletedBackingField;
    private static FieldInfo _nscIsActivatedBackingField;
    private static PropertyInfo _nscIsCompletedProp;
    private static MethodInfo _canvasHiderIsVisibleMethod;
    private static MethodInfo _canvasHiderSetVisibilityMethod;
    private static MethodInfo _tweenIsActiveMethod;
    private static MethodInfo _ccShowTooltipsMethod;
    private static double _lastTooltipShowAttemptSec = -10.0;
    private static double _lastTooltipVisHealSec = -10.0;
    private static double _lastTooltipReshowSec = -10.0;
    private static WeakReference<CardController> _lastTooltipReshowCtrlRef;
    private static PropertyInfo _sotIsTransitioningProp;
    private static FieldInfo _expBarPlayerStaticField;
    private static FieldInfo _expBarCurrentXpStaticField;
    private static FieldInfo _expBarCachedGainedInstField;
    private static MethodInfo _expBarUpdateUiMethod;
    private static FieldInfo _toExperienceDataModelField;
    private static FieldInfo _spNodeSequenceDataModelsField;
    private static FieldInfo _appStateInputBlocksField;
    private static MethodInfo _appStateBlockInputSetter;
    private static double _pendingXpBlockedSinceSec = -1.0;
    private static double _pendingDayWithoutActiveSinceSec = -1.0;

    internal readonly struct BoardInteractionResetReport
    {
        public bool ExperienceBarSynced { get; }
        public bool StorageReenabled { get; }
        public bool StorageMovingCleared { get; }
        public bool HidingStorageItemsCleared { get; }
        public bool BlockInputCleared { get; }
        public bool DialogCloseRequested { get; }
        public bool ReadOnlyModeCleared { get; }
        public bool ModalDialogOpen { get; }
        public bool CardsBeingDealt { get; }
        public bool CardsBeingSpawned { get; }
        public bool IsRevealing { get; }
        public bool IsBoardStatePresentationLoading { get; }

        public bool AnyLockCleared =>
            ExperienceBarSynced || StorageReenabled || StorageMovingCleared || HidingStorageItemsCleared
            || BlockInputCleared || DialogCloseRequested || ReadOnlyModeCleared;

        public bool AnyDealSpawnRevealBusy => CardsBeingDealt || CardsBeingSpawned || IsRevealing;

        public bool AnyPresentationOrDealBusy => AnyDealSpawnRevealBusy || IsBoardStatePresentationLoading;

        public BoardInteractionResetReport(
            bool experienceBarSynced,
            bool storageReenabled,
            bool storageMovingCleared,
            bool hidingStorageItemsCleared,
            bool blockInputCleared,
            bool dialogCloseRequested,
            bool readOnlyModeCleared,
            bool modalDialogOpen,
            bool cardsBeingDealt,
            bool cardsBeingSpawned,
            bool isRevealing,
            bool isBoardStatePresentationLoading)
        {
            ExperienceBarSynced = experienceBarSynced;
            StorageReenabled = storageReenabled;
            StorageMovingCleared = storageMovingCleared;
            HidingStorageItemsCleared = hidingStorageItemsCleared;
            BlockInputCleared = blockInputCleared;
            DialogCloseRequested = dialogCloseRequested;
            ReadOnlyModeCleared = readOnlyModeCleared;
            ModalDialogOpen = modalDialogOpen;
            CardsBeingDealt = cardsBeingDealt;
            CardsBeingSpawned = cardsBeingSpawned;
            IsRevealing = isRevealing;
            IsBoardStatePresentationLoading = isBoardStatePresentationLoading;
        }

        public string ToSummary()
        {
            var sb = new StringBuilder(128);
            sb.Append("xp=").Append(ExperienceBarSynced ? '1' : '0')
              .Append(" enStash=").Append(StorageReenabled ? '1' : '0')
              .Append(" move=").Append(StorageMovingCleared ? '1' : '0')
              .Append(" hide=").Append(HidingStorageItemsCleared ? '1' : '0')
              .Append(" blkIn=").Append(BlockInputCleared ? '1' : '0')
              .Append(" dlgCls=").Append(DialogCloseRequested ? '1' : '0')
              .Append(" ro=").Append(ReadOnlyModeCleared ? '1' : '0')
              .Append(" modal=").Append(ModalDialogOpen ? '1' : '0')
              .Append(" dealt=").Append(CardsBeingDealt ? '1' : '0')
              .Append(" spawned=").Append(CardsBeingSpawned ? '1' : '0')
              .Append(" rev=").Append(IsRevealing ? '1' : '0')
              .Append(" presLoad=").Append(IsBoardStatePresentationLoading ? '1' : '0');
            return sb.ToString();
        }
    }

    private static void EnsureHandles()
    {
        if (_handlesBound) return;
        _handlesBound = true;
        try
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var bmType = typeof(BoardManager);
            _bmCardsBeingSpawnedField = bmType.GetField("_cardsBeingSpawned", anyInst);
            _bmCardsBeingDealtField = bmType.GetField("_cardsBeingDealt", anyInst);
            _bmIsRevealingField = bmType.GetField("_isRevealing", anyInst);
            _bmIsHidingStorageItemsField = bmType.GetField("_isHidingStorageItems", anyInst);
            _bmCarpetLengthField = bmType.GetField("_carpetLength", anyInst);
            _bmEnableStorageMethod = bmType.GetMethod("EnableStorage", anyInst, null, new[] { typeof(bool) }, null);

            var ccType = typeof(CardController);
            _ccCardStateField = ccType.GetField("_cardState", anyInst);
            _ccIsAlreadyDisplayedMethod = ccType.GetMethod("IsAlreadyBeingDisplayed", anyInst, null, Type.EmptyTypes, null);
            _ccHoveredTooltipLockedMethod = ccType.GetMethod("HoveredTooltipIsLocked", anyInst, null, Type.EmptyTypes, null);
            _ccGetTooltipDataMethod = ccType.GetMethod("GetTooltipData", anyInst, null, Type.EmptyTypes, null);
            _ccPvpTooltipDataField = ccType.GetField("_pvpOpponentTooltipData", anyInst);
            _ccCardTooltipControllerProp = ccType.GetProperty("CardTooltipController", anyInst);

            // ExperienceBarController: s_player / s_currentXP 为 private static，_cachedExperienceGained 与 UpdateUI 为实例成员
            var expType = typeof(ExperienceBarController);
            _expBarPlayerStaticField = expType.GetField("s_player", anyStatic);
            _expBarCurrentXpStaticField = expType.GetField("s_currentXP", anyStatic);
            _expBarCachedGainedInstField = expType.GetField("_cachedExperienceGained", anyInst);
            _expBarUpdateUiMethod = expType.GetMethod("UpdateUI", anyInst, null, new[] { typeof(BazaarGameClient.Domain.Models.Player) }, null);

            _toExperienceDataModelField = typeof(TransitionOutComponent).GetField("_experienceDataModel", anyInst);
            _spNodeSequenceDataModelsField = typeof(SequenceProcessor).GetField("_nodeSequenceDataModels", anyInst);

            var appStateType = typeof(AppState);
            _appStateInputBlocksField = appStateType.GetField("_inputBlocks", anyStatic);
            _appStateBlockInputSetter = appStateType.GetProperty("BlockInput", anyStatic)?.GetSetMethod(nonPublic: true);
        }
        catch { }
    }

    internal static bool IsUnityAlive(object obj)
        => obj != null && !(obj is UnityEngine.Object uo && uo == null);

    internal static bool IsSceneTransitioning()
    {
        try
        {
            if (SceneLoader.IsTransitioning) return true;
        }
        catch { }
        return GameInspector.IsSceneTransitioning();
    }

    /// <summary>
    /// B031-B 双端对称权威主菜单判定：
    /// 1. 场景加载/卸载过渡期间（<c>SceneLoader.IsTransitioning</c>）绝不视为主菜单；
    /// 2. 当 <c>AppState.CurrentState</c> 短暂处于 <c>null</c> 或 <c>EmptyState</c> 时，必须核实当前真实激活场景为 <c>HeroSelectScene</c>，
    ///    杜绝 <c>GameplayLoading</c> 卸载空窗误判回主菜单提前触发 <c>StartNewRun()</c>。
    /// </summary>
    internal static bool IsAuthoritativeMainMenu()
    {
        try
        {
            if (IsSceneTransitioning()) return false;
            string appStateName = GameInspector.GetAppStateName() ?? string.Empty;
            if (appStateName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0
                || appStateName.IndexOf("HeroSelect", StringComparison.OrdinalIgnoreCase) >= 0
                || appStateName.IndexOf("Login", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            string activeSceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            bool inHeroSelectScene = false;
            try { inHeroSelectScene = SceneLoader.ActiveScene == SceneID.HeroSelectScene; } catch { }
            if (!inHeroSelectScene)
            {
                inHeroSelectScene = activeSceneName.IndexOf("HeroSelect", StringComparison.OrdinalIgnoreCase) >= 0
                    || activeSceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            if (string.IsNullOrEmpty(appStateName) || appStateName == "null" || appStateName == "EmptyState")
            {
                var bm = Singleton<BoardManager>.Instance;
                var nm = NetworkManager.GetInstance();
                bool netInit = nm != null && nm.IsInitialized;
                return !IsUnityAlive(bm) && !netInit && inHeroSelectScene;
            }
        }
        catch { }
        return false;
    }

    internal static void ResetPendingDayChangedGateClock()
    {
        _pendingDayWithoutActiveSinceSec = -1.0;
    }

    /// <summary>
    /// 检测是否存在会阻塞 <c>TransitionOutComponent.ProcessEncounterOut()</c> 推进到 <c>ClearBoardTriggerComponent.Show()</c> -&gt; <c>PlayNewDay()</c> 的前置阻塞源。
    /// </summary>
    internal static bool HasPreNewDayBlocker()
    {
        try
        {
            if (Data.TransitionOut != null && Data.TransitionOut.IsProcessing)
                return true;
            if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval())
                return true;
            if (Data.VisualSequenceGate != null && !Data.VisualSequenceGate.IsReadyToProceed)
                return true;
            if (ExperienceBarController.HasPendingExperience())
                return true;
        }
        catch { }
        return false;
    }

    internal static bool IsNewDayTransitionActiveOrPending()
        => IsNewDayTransitionActiveOrPending(out _, out _, out _);

    /// <summary>
    /// B145 / L3-1 死人开关律跨天门控（与 Android 1:1 对称）：
    /// 1. 真正正在播放新日动画（<c>nd.IsActive == true</c>）时恒返 <c>true</c>（永不打断正常播放）；
    /// 2. 仅 <c>nd.HasPendingDayChanged == true</c> 但尚未进入播放态时，通过
    ///    <see cref="ClientLifecycleDecisionMath.ShouldBypassStuckPendingDayChangedGate"/> 引入最大阻断窗口（前置阻塞 2.2s / 孤儿滞留 4.5s）；
    ///    超时后返回 <c>false</c> 且置 <paramref name="bypassedByDeadManSwitch"/>=<c>true</c>，不再短路封死 Layer 4 自愈。
    /// </summary>
    internal static bool IsNewDayTransitionActiveOrPending(
        out bool bypassedByDeadManSwitch,
        out bool hasPreNewDayBlocker,
        out double pendingElapsedSec)
    {
        bypassedByDeadManSwitch = false;
        hasPreNewDayBlocker = false;
        pendingElapsedSec = 0.0;
        try
        {
            var nd = Data.NewDayTransitionController;
            if (!IsUnityAlive(nd))
            {
                _pendingDayWithoutActiveSinceSec = -1.0;
                return false;
            }
            if (nd.IsActive)
            {
                _pendingDayWithoutActiveSinceSec = -1.0;
                return true;
            }
            if (!nd.HasPendingDayChanged)
            {
                _pendingDayWithoutActiveSinceSec = -1.0;
                return false;
            }

            // 暂停期间冻结死人开关计时，避免玩家主动暂停导致误触
            if (Time.timeScale <= 0.001f)
            {
                _pendingDayWithoutActiveSinceSec = -1.0;
                return true;
            }

            double nowSec = Time.unscaledTime;
            if (_pendingDayWithoutActiveSinceSec < 0.0 || nowSec < _pendingDayWithoutActiveSinceSec)
            {
                _pendingDayWithoutActiveSinceSec = nowSec;
            }
            pendingElapsedSec = Math.Max(0.0, nowSec - _pendingDayWithoutActiveSinceSec);
            hasPreNewDayBlocker = HasPreNewDayBlocker();

            if (ClientLifecycleDecisionMath.ShouldBypassStuckPendingDayChangedGate(
                isNewDayActive: false,
                hasPendingDayChanged: true,
                hasPreNewDayBlocker: hasPreNewDayBlocker,
                pendingWithoutActiveElapsedSec: pendingElapsedSec))
            {
                bypassedByDeadManSwitch = true;
                return false;
            }

            return true;
        }
        catch
        {
            _pendingDayWithoutActiveSinceSec = -1.0;
        }
        return false;
    }

    internal static bool IsSimOrCommandPipelineBusy()
    {
        try
        {
            if (AppState.SimHandlersProcessing || AppState.IsWaitingForServerResponse)
                return true;
            var cmd = Singleton<Cmd>.Instance;
            if (IsUnityAlive(cmd) && cmd.IsProcessing)
                return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// B037 原版精确地毯门控：
    /// 1. <c>bm.IsCarpetUnrolling</c> 全状态通用；
    /// 2. <c>DoesOpponentHaveCarpet() &amp;&amp; !IsOpponentCarpetActive()</c> 严格限定在原版真实展开遭遇地毯的三个状态
    ///    （非 PVP 的 <c>Combat</c> / <c>Encounter</c> / <c>Loot</c>），绝不误拦使用 <c>mirroredPlayerCarpet</c> 的 <c>PVPCombatState</c> 或 <c>Choice/LevelUp</c>。
    /// </summary>
    internal static bool IsOpponentCarpetBlockingReveal(BoardManager bm)
    {
        if (!IsUnityAlive(bm)) return false;
        try
        {
            var rs = Data.CurrentState?.StateName;
            bool inTargetRunState = rs is ERunState.Combat or ERunState.Encounter or ERunState.Loot;
            bool isPvpAppState = AppState.CurrentState is PVPCombatState;
            bool hasCarpet = inTargetRunState && !isPvpAppState && bm.DoesOpponentHaveCarpet();
            bool carpetActive = hasCarpet && bm.IsOpponentCarpetActive();
            return ClientLifecycleDecisionMath.EvaluateOpponentCarpetBlockingReveal(
                isCarpetUnrolling: bm.IsCarpetUnrolling,
                isPvpCombatAppState: isPvpAppState,
                isCombatOrEncounterOrLootRunState: inTargetRunState,
                doesOpponentHaveCarpet: hasCarpet,
                isOpponentCarpetActive: carpetActive);
        }
        catch { }
        return false;
    }

    internal static bool IsBoardCoreMutationBusy(BoardManager bm)
    {
        if (!IsUnityAlive(bm)) return true;
        EnsureHandles();
        try
        {
            if (_bmCardsBeingSpawnedField?.GetValue(bm) is bool bs && bs) return true;
            if (_bmCardsBeingDealtField?.GetValue(bm) is bool bd && bd) return true;
            if (bm.IsUpdatingBoard || bm.IsUpdatingSkillBoard) return true;
            if (bm.StorageMoving || bm.IsHidingStorageItems) return true;
            if (bm.IsBoardStatePresentationLoading) return true;
            if (bm.IsPlayingUpgradeOrFuseAnimation || bm.IsProcessingUpgradeOrFuseOrEnchant) return true;
            if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval()) return true;
        }
        catch { }
        return false;
    }

    internal static bool IsRevealQueueBusy(BoardManager bm)
    {
        if (!IsUnityAlive(bm)) return false;
        EnsureHandles();
        try
        {
            if (bm.HasCardsToReveal() || bm.IsRevealing) return true;
            if (_bmIsRevealingField?.GetValue(bm) is bool rv && rv) return true;
        }
        catch { }
        return false;
    }

    /// <summary>客户端呈现/过场/地毯/翻牌总忙态唯一权威门控。</summary>
    internal static bool IsPresentationBusy(
        object bmObj,
        bool requireOpponentCarpetReady = false,
        bool requireRevealQueueIdle = true)
    {
        try
        {
            if (IsSceneTransitioning()) return true;
            if (IsNewDayTransitionActiveOrPending()) return true;
            if (AppState.SimHandlersProcessing) return true;
            if (EncounterPickerMapController.IsExiting) return true;
            if (Data.TransitionIn != null && Data.TransitionIn.IsProcessing) return true;
            if (Data.TransitionOut != null && Data.TransitionOut.IsProcessing) return true;
            if (bmObj is not BoardManager bm || !IsUnityAlive(bm)) return true;
            if (IsBoardCoreMutationBusy(bm)) return true;
            if (bm.IsCarpetUnrolling) return true;
            if (requireOpponentCarpetReady && IsOpponentCarpetBlockingReveal(bm)) return true;
            if (requireRevealQueueIdle && IsRevealQueueBusy(bm)) return true;
        }
        catch { }
        return false;
    }

    /// <summary>B031-A 双端对称规则判定：当前权威状态是否显式声明 <c>SelectionContextRules.CanExit == false</c>。</summary>
    internal static bool IsCurrentStateCanExitFalse()
    {
        try
        {
            var rules = Data.CurrentState?.SelectionContextRules;
            return rules != null && !rules.CanExit;
        }
        catch
        {
            var rulesObj = Data.CurrentState != null ? GameInspector.GetMember(Data.CurrentState, "SelectionContextRules") : null;
            return rulesObj != null && GameInspector.GetMember(rulesObj, "CanExit") is bool ce && !ce;
        }
    }

    /// <summary>#738 双端唯一权威货架地毯宽度自适应间距公式。</summary>
    internal static float ComputeCarpetFittedShelfPadding(
        float carpetLength,
        float combinedWidth,
        int count,
        float desiredPadding)
        => ClientLifecycleDecisionMath.ComputeCarpetFittedShelfPadding(carpetLength, combinedWidth, count, desiredPadding);

    internal static float ReadBoardCarpetLength(BoardManager bm, float fallback = 16.4f)
    {
        if (!IsUnityAlive(bm)) return fallback;
        EnsureHandles();
        try
        {
            if (_bmCarpetLengthField?.GetValue(bm) is float cl && float.IsFinite(cl) && cl > 1f)
                return cl;
        }
        catch { }
        return fallback;
    }

    /// <summary>
    /// B032 预览-确认二段状态机真值对齐（与 Android <c>ReconcileCardControllerPreviewStateAndroid</c> 1:1 对称）：
    /// 原版 <c>CardController.MainPointerUp</c> / <c>ResolveMobilePassThroughTap</c> 仅凭 <c>_cardState != 0</c> 直接执行 <c>ProceedClick</c> 购买，
    /// 未核实当前卡牌详情面板是否真实展示（<c>IsAlreadyBeingDisplayed()</c>）。当发牌/过场尾段 <c>CardTooltipsBlocked</c> 静默吞掉 <c>ShowTooltips()</c>
    /// 或 <c>OnPointerExit</c> 隐藏面板未复位 <c>_cardState</c> 时，会引发「首点无介绍、二点盲买」。
    /// 强制守住不变量：凡存在可展示详情数据且当前未真实展示本卡 Tooltip 时，<c>_cardState</c> 必归零，确保首点永远先弹预览。
    /// </summary>
    /// <summary>
    /// #1048：原版 <c>TooltipParentComponent._cardTooltipsBlocked</c> 在 <c>OnPvpTransitionBegan</c> 置为 true，
    /// 仅依赖 <c>OnCombatRevealCompleted</c> 复位；一旦跳过/中断战斗揭幕，该标志将永久卡在 true，导致后续点任何卡只放大不弹详情。
    /// 在非战斗且非活跃 PvP 搜索过场稳态点击卡牌前自动解除陈旧阻塞位。
    /// </summary>
    internal static void ReleaseStuckCardTooltipsBlockIfSafe()
    {
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityAlive(tp)) return;
            var rs = Data.CurrentState?.StateName;
            if (rs is ERunState.Combat or ERunState.PVPCombat) return;
            string appStateName = GameInspector.GetAppStateName() ?? string.Empty;
            if (appStateName is "CombatState" or "PVPCombatState") return;

            _sotIsTransitioningProp ??= typeof(SearchOpponentTransition).GetProperty(
                "IsInTransition",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (_sotIsTransitioningProp?.GetValue(null) is bool tr && tr)
                return;

            // TooltipParentComponent._cardTooltipsBlocked 为 private static bool，必须按 BindingFlags.Static 读取与复位
            _tpCardTooltipsBlockedField ??= tp.GetType().GetField(
                "_cardTooltipsBlocked",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            bool blocked = _tpCardTooltipsBlockedField?.GetValue(null) is bool b && b;
            if (ClientLifecycleDecisionMath.ShouldReleaseStuckCardTooltipsBlock(
                isCombatRunState: false,
                isCombatAppState: false,
                isSearchOpponentTransitioning: false,
                isCardTooltipsBlocked: blocked))
            {
                _tpCardTooltipsBlockedField.SetValue(null, false);
            }
        }
        catch { }
    }

    /// <summary>
    /// 核实指定卡牌控制器对应的详情面板是否真实处于展示中：
    /// 补齐原版 <c>CardController.IsAlreadyBeingDisplayed()</c> 遗漏 <c>_pvpOpponentTooltipData</c> 的盲区，
    /// 避免 PvP 遭遇卡在二段点击 Prefix 中被误判未展示并反复清回 <c>_cardState = 0</c>。
    /// </summary>
    internal static bool IsCardTooltipDisplayedForController(CardController ctrl)
    {
        if (!IsUnityAlive(ctrl)) return false;
        EnsureHandles();
        try
        {
            if (_ccIsAlreadyDisplayedMethod != null
                && _ccIsAlreadyDisplayedMethod.Invoke(ctrl, null) is bool displayed
                && displayed)
            {
                return true;
            }

            var pvpTooltipData = _ccPvpTooltipDataField?.GetValue(ctrl);
            if (pvpTooltipData != null)
            {
                var tp = Data.TooltipParentComponent;
                var tipCtrl = _ccCardTooltipControllerProp?.GetValue(ctrl) as TheBazaar.UI.Tooltips.CardTooltipController;
                if (IsUnityAlive(tp) && IsUnityAlive(tipCtrl) && IsTooltipControllerVisuallyDisplayed(tp, tipCtrl))
                {
                    var curData = tp.GetCurrentTooltipDataFromCardTooltipController(tipCtrl);
                    if (ReferenceEquals(curData, pvpTooltipData))
                    {
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static void EnsureTooltipReconcileHandles(object tp, object ttc)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        if (tp != null)
        {
            var tpType = tp.GetType();
            _tpCardTooltipDataModelField ??= tpType.GetField("_cardTooltipDataModel", anyInst);
            _tpCardTooltipControllerField ??= tpType.GetField("_cardTooltipController", anyInst);
            _tpMobileTooltipSideSwapTaskField ??= tpType.GetField("_mobileTooltipSideSwapTask", anyInst);
        }
        if (ttc != null)
        {
            var ttcType = ttc.GetType();
            _ttcNodeSeqCompField ??= ttcType.GetField("_nodeSequenceComponent", anyInst);
            _ttcHasShownField ??= ttcType.GetField("_hasShown", anyInst);
            _ttcCanvasGroupField ??= ttcType.GetField("tooltipCanvasGroup", anyInst);
            _ttcRootCanvasField ??= ttcType.GetField("_rootCanvasComponent", anyInst);
            _ttcFadeInSeqField ??= ttcType.GetField("fadeInSequence", anyInst);
            _ttcFadeOutSeqField ??= ttcType.GetField("fadeOutSequence", anyInst);
            _ttcMobileScrollRectField ??= ttcType.GetField("_mobileSecondaryTooltipScrollRect", anyInst);
            _ttcMobileTooltipShowOffsetProp ??= ttcType.GetProperty("MobileTooltipShowOffset", anyInst);
            _ttcMobileTooltipShowOffsetField ??= ttcType.GetField("_mobileTooltipShowOffset", anyInst);
            _ttcIsLockedField ??= ttcType.GetField("isLocked", anyInst);
            _ttcCurrentCardProp ??= ttcType.GetProperty("CurrentCard", anyInst);
            _ttcCurrentTooltipDataProp ??= ttcType.GetProperty("CurrentTooltipData", anyInst);
            _ttcCanvasHiderProp ??= ttcType.GetProperty("CanvasHiderComponent", anyInst);
            _ttcIsLegendTrayOnlyProp ??= ttcType.GetProperty("IsLegendTrayOnlyMode", anyInst);
            _ttcClearCurrentCardMethod ??= ttcType.GetMethod("ClearCurrentCard", anyInst, null, Type.EmptyTypes, null);
        }
        if (_nscIsCompletedProp == null)
        {
            var nscType = typeof(NodeSequenceComponent);
            _nscIsCompletedProp = nscType.GetProperty("IsCompleted", anyInst);
            _nscIsCompletedBackingField = nscType.GetField("<IsCompleted>k__BackingField", anyInst);
            _nscIsActivatedBackingField = nscType.GetField("<IsActivated>k__BackingField", anyInst);
        }
        if (_tweenIsActiveMethod == null)
        {
            var tweenExtType = GameInspector.FindTypeSafe("DG.Tweening.TweenExtensions", "TweenExtensions");
            var tweenType = GameInspector.FindTypeSafe("DG.Tweening.Tween", "Tween");
            if (tweenExtType != null && tweenType != null)
            {
                _tweenIsActiveMethod = tweenExtType.GetMethod("IsActive", BindingFlags.Public | BindingFlags.Static, null, new[] { tweenType }, null);
            }
        }
        _ccShowTooltipsMethod ??= typeof(CardController).GetMethod("ShowTooltips", anyInst, null, Type.EmptyTypes, null);
    }

    private static bool IsDotweenActiveSafe(object tweenObj)
    {
        if (tweenObj == null) return false;
        try
        {
            if (_tweenIsActiveMethod != null && _tweenIsActiveMethod.Invoke(null, new[] { tweenObj }) is bool a)
                return a;
        }
        catch { }
        return false;
    }

    private static bool IsComponentInAssetPoolSafe(Component comp)
    {
        if (!IsUnityAlive(comp)) return false;
        try
        {
            var poolable = comp.GetComponent<Poolable>() ?? comp.GetComponentInParent<Poolable>(includeInactive: true);
            return poolable != null && poolable.InPool;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsTooltipControllerCanvasVisible(object ttc, bool fallbackIfUnknown = true)
    {
        if (!IsUnityAlive(ttc)) return false;
        try
        {
            EnsureTooltipReconcileHandles(null, ttc);
            var hider = _ttcCanvasHiderProp?.GetValue(ttc);
            if (!IsUnityAlive(hider)) return false;
            _canvasHiderIsVisibleMethod ??= hider.GetType().GetMethod("IsVisible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (_canvasHiderIsVisibleMethod != null && _canvasHiderIsVisibleMethod.Invoke(hider, null) is bool v)
                return v;
        }
        catch { }
        return fallbackIfUnknown;
    }

    /// <summary>
    /// 替代原版有类型比较缺陷的 <c>TooltipParentComponent.IsCardTooltipDisplayed(CardTooltipController)</c>
    /// （原版将 CardTooltipController 与 NodeSequenceComponent 做引用相等比较恒返 false）。
    /// </summary>
    internal static bool IsTooltipControllerVisuallyDisplayed(TheBazaar.UI.Tooltips.TooltipParentComponent tp, TheBazaar.UI.Tooltips.CardTooltipController tipCtrl)
    {
        if (!IsUnityAlive(tp) || !IsUnityAlive(tipCtrl)) return false;
        if (!tp.IsPrimaryTooltipDisplayed) return false;
        if (IsComponentInAssetPoolSafe(tipCtrl)) return false;
        return IsTooltipControllerCanvasVisible(tipCtrl, fallbackIfUnknown: true);
    }

    internal static void NotifyShowTooltipsAttempt()
    {
        _lastTooltipShowAttemptSec = Time.unscaledTime;
    }

    /// <summary>
    /// BUG-UL5U：渲染活跃卡牌详情或拦截滞后 OnFadeOutComplete 时，复位节点 IsCompleted 残留并恢复 CanvasHider / RootCanvas 可见性。
    /// </summary>
    internal static void EnsureCardTooltipNodeNotCompletedOnShow(object ttc)
    {
        if (!IsUnityAlive(ttc)) return;
        try
        {
            EnsureTooltipReconcileHandles(null, ttc);
            var comp = _ttcNodeSeqCompField?.GetValue(ttc) as NodeSequenceComponent;
            if (IsUnityAlive(comp))
            {
                bool completed = (_nscIsCompletedProp?.GetValue(comp) is bool c && c)
                    || (_nscIsCompletedBackingField?.GetValue(comp) is bool cb && cb);
                if (completed)
                {
                    _nscIsCompletedBackingField?.SetValue(comp, false);
                    _nscIsActivatedBackingField?.SetValue(comp, true);
                    RecordFlightEvent("TOOLTIP_NODE_UNCOMPLETED", "reset_completed_on_active_render");
                }
            }
            var hider = _ttcCanvasHiderProp?.GetValue(ttc);
            if (IsUnityAlive(hider))
            {
                _canvasHiderIsVisibleMethod ??= hider.GetType().GetMethod("IsVisible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _canvasHiderSetVisibilityMethod ??= hider.GetType().GetMethod("SetVisibility", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                bool vis = _canvasHiderIsVisibleMethod?.Invoke(hider, null) is bool v && v;
                if (!vis)
                {
                    _canvasHiderSetVisibilityMethod?.Invoke(hider, new object[] { true });
                }
            }
            if (_ttcRootCanvasField?.GetValue(ttc) is UnityEngine.Behaviour rootCanvas && IsUnityAlive(rootCanvas) && !rootCanvas.enabled)
            {
                rootCanvas.enabled = true;
            }
        }
        catch { }
    }

    /// <summary>
    /// BUG-UL5U：在 <c>CardTooltipController.OnFadeOutComplete</c> Prefix 中拦截滞后旧淡出回调，
    /// 严格按 <see cref="ClientLifecycleDecisionMath.ShouldBlockStalePrimaryTooltipFadeOutComplete"/> 仅在
    /// <c>tp._cardTooltipController == ttc</c> 且确实已被新卡接管时才拦截，绝不误伤正常关闭、HideCanvas、OnNodeSequenceCompleted 或 SecondaryCardTooltipController。
    /// </summary>
    internal static bool OnPrimaryTooltipFadeOutPreCheck(object ttc)
    {
        if (!IsUnityAlive(ttc)) return true;
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityAlive(tp)) return true;
            EnsureTooltipReconcileHandles(tp, ttc);
            var cachedPrimary = _tpCardTooltipControllerField?.GetValue(tp);
            bool isSamePrimary = ReferenceEquals(cachedPrimary, ttc);
            if (!isSamePrimary) return true;

            bool hasCard = _ttcCurrentCardProp?.GetValue(ttc) != null;
            bool fadeInActive = IsDotweenActiveSafe(_ttcFadeInSeqField?.GetValue(ttc));
            bool hasData = _ttcCurrentTooltipDataProp?.GetValue(ttc) != null;
            var model = _tpCardTooltipDataModelField?.GetValue(tp) as NodeSequenceDataModel;
            var seqProc = Data.SequenceProcessor;
            bool nodeActive = seqProc != null && model != null && seqProc.IsNodeActive(model);
            var comp = (_ttcNodeSeqCompField?.GetValue(ttc) as NodeSequenceComponent) ?? model?.SpawnedNodeSequenceComponent;
            bool compCompleted = IsUnityAlive(comp) && ((_nscIsCompletedProp?.GetValue(comp) is bool c && c)
                || (_nscIsCompletedBackingField?.GetValue(comp) is bool cb && cb));

            if (ClientLifecycleDecisionMath.ShouldBlockStalePrimaryTooltipFadeOutComplete(
                isSamePrimaryController: true,
                hasCurrentCard: hasCard,
                isFadeInActive: fadeInActive,
                hasCurrentTooltipData: hasData,
                isNodeActiveInProcessor: nodeActive,
                isNodeCompleted: compCompleted))
            {
                EnsureCardTooltipNodeNotCompletedOnShow(ttc);
                RecordFlightEvent("TOOLTIP_STALE_FADEOUT_BLOCKED", hasCard ? "active_card" : (fadeInActive ? "fadein_active" : "active_data"));
                BazaarLauncherPlugin.Log?.LogWarning("[BUG-UL5U][TooltipSync] 拦截滞后 OnFadeOutComplete 覆盖正在展示的活跃主 CardTooltipController");
                return false;
            }
        }
        catch { }
        return true;
    }

    /// <summary>
    /// BUG-UL5U：正常淡出结束后，清理 <c>TooltipParentComponent._cardTooltipController</c> 指向已完结对象的陈旧缓存。
    /// </summary>
    internal static void OnPrimaryTooltipFadeOutCompleted(object ttc)
    {
        if (!IsUnityAlive(ttc)) return;
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityAlive(tp)) return;
            EnsureTooltipReconcileHandles(tp, ttc);
            var cached = _tpCardTooltipControllerField?.GetValue(tp);
            if (ReferenceEquals(cached, ttc) && _ttcCurrentTooltipDataProp?.GetValue(ttc) == null)
            {
                _tpCardTooltipControllerField?.SetValue(tp, null);
                if (!IsDotweenActiveSafe(_ttcFadeInSeqField?.GetValue(ttc)))
                {
                    _ttcHasShownField?.SetValue(ttc, false);
                }
            }
        }
        catch { }
    }

    private static bool IsMobileTooltipSideSwapInFlight(object tp)
    {
        if (tp == null || _tpMobileTooltipSideSwapTaskField == null) return false;
        try
        {
            return _tpMobileTooltipSideSwapTaskField.GetValue(tp) is System.Threading.Tasks.Task swapTask
                && !swapTask.IsCompleted;
        }
        catch
        {
            return false;
        }
    }

    private static float ReadMobileTooltipShowOffsetSafe(object ttc)
    {
        if (ttc == null) return 0f;
        try
        {
            if (_ttcMobileTooltipShowOffsetProp?.GetValue(ttc) is float pv && !float.IsNaN(pv) && !float.IsInfinity(pv))
                return pv;
            if (_ttcMobileTooltipShowOffsetField?.GetValue(ttc) is float fv && !float.IsNaN(fv) && !float.IsInfinity(fv))
                return fv;
        }
        catch { }
        return 0f;
    }

    /// <summary>
    /// BUG-UL5U 根因 A 防线：展示前同步驱逐已完结（IsCompleted==true）或已入池的 <c>_cardTooltipDataModel</c> 与脱管缓存，
    /// 确保 <c>ShowCardTooltipController</c> 走干净的新建路径而不被下一帧 <c>SequenceProcessor.TryPool</c> 抢隐藏。
    /// </summary>
    internal static void ReconcileTooltipNodeSequenceBeforeShow()
    {
        try
        {
            var tp = Data.TooltipParentComponent;
            if (!IsUnityAlive(tp)) return;
            EnsureTooltipReconcileHandles(tp, null);
            // 21.1 左右侧切换 SwapMobileTooltipSideAsync 进行中直接跳过，严禁中途清理或误记自愈
            if (IsMobileTooltipSideSwapInFlight(tp)) return;

            var model = _tpCardTooltipDataModelField?.GetValue(tp) as NodeSequenceDataModel;
            var cachedTtc = _tpCardTooltipControllerField?.GetValue(tp) as Component;
            bool hasCachedTtc = IsUnityAlive(cachedTtc);
            if (hasCachedTtc) EnsureTooltipReconcileHandles(tp, cachedTtc);

            var seqProc = Data.SequenceProcessor;
            bool nodeActive = seqProc != null && model != null && seqProc.IsNodeActive(model);
            var spawnedComp = model?.SpawnedNodeSequenceComponent;
            bool hasSpawned = IsUnityAlive(spawnedComp);
            bool compCompleted = hasSpawned && ((_nscIsCompletedProp?.GetValue(spawnedComp) is bool c && c)
                || (_nscIsCompletedBackingField?.GetValue(spawnedComp) is bool cb && cb));
            bool inPool = (hasSpawned && IsComponentInAssetPoolSafe(spawnedComp))
                || (hasCachedTtc && IsComponentInAssetPoolSafe(cachedTtc));
            bool isLocked = hasCachedTtc && _ttcIsLockedField?.GetValue(cachedTtc) is bool lk && lk;
            bool fadeInActive = hasCachedTtc && IsDotweenActiveSafe(_ttcFadeInSeqField?.GetValue(cachedTtc));
            bool cachedHasCard = hasCachedTtc && _ttcCurrentCardProp?.GetValue(cachedTtc) != null;
            bool cachedHasData = hasCachedTtc && _ttcCurrentTooltipDataProp?.GetValue(cachedTtc) != null;
            bool cachedHasCardOrData = cachedHasCard || cachedHasData;

            // 21.1 BUG-97QX：正常淡出归池（CurrentCard == null && CurrentTooltipData == null）静默清零 _cardTooltipController，
            // 不记 node_inactive 自愈飞行事件，也不触碰正在淡入的活面板 _hasShown
            if (hasCachedTtc && !cachedHasCardOrData && !fadeInActive && (!nodeActive || inPool))
            {
                _tpCardTooltipControllerField?.SetValue(tp, null);
                if (!nodeActive)
                {
                    return;
                }
            }

            bool pastGrace = (Time.unscaledTime - _lastTooltipShowAttemptSec) >= 0.65;

            var action = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
                isBeforeShowEntry: true,
                isCardToCardTransitionActive: tp.IsCardToCardTransitionActive,
                isLocked: isLocked,
                isLegendTrayOnlyMode: false,
                isFadeOutActive: false,
                isFadeInActive: fadeInActive,
                hasCurrentCardOrData: cachedHasCardOrData,
                isNodeActiveInProcessor: nodeActive,
                hasSpawnedNodeComponent: hasSpawned,
                isNodeCompleted: compCompleted,
                isControllerInPool: inPool,
                pastShowGraceWindow: pastGrace,
                isCanvasHiderVisible: true,
                isRootCanvasEnabled: true,
                canvasGroupAlpha: 1f,
                isMobilePlatformMode: false,
                mobileScrollRectWidth: 0f,
                mobileScrollRectAnchoredX: 0f);

            if (action == ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.EvictCompletedOrPooledBeforeShow && model != null)
            {
                _tpCardTooltipControllerField?.SetValue(tp, null);
                if (hasCachedTtc && !fadeInActive) _ttcHasShownField?.SetValue(cachedTtc, false);
                if (hasSpawned && spawnedComp is INodeSequence nodeSeq)
                {
                    try { nodeSeq.ReturnToPool(); } catch { }
                }
                try { model.ResetRuntimeData(); } catch { }
                try { seqProc?.RemoveNodeSequenceDataModel(model); } catch { }
                RecordFlightEvent("TOOLTIP_PRE_SHOW_EVICT_COMPLETED", compCompleted ? "completed" : "in_pool");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[BUG-UL5U][TooltipSync] 展示前驱逐已完结/入池 _cardTooltipDataModel (completed={compCompleted}, inPool={inPool})");
            }
            else if (action == ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow && hasCachedTtc)
            {
                _tpCardTooltipControllerField?.SetValue(tp, null);
                try { _ttcClearCurrentCardMethod?.Invoke(cachedTtc, null); } catch { }
                if (!fadeInActive) _ttcHasShownField?.SetValue(cachedTtc, false);
                RecordFlightEvent("TOOLTIP_PRE_SHOW_CLEAR_GHOST", inPool ? "cached_in_pool" : (!nodeActive ? "node_inactive" : "no_spawned_comp"));
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[BUG-UL5U][TooltipSync] 清理脱管/入池残留 _cardTooltipController (nodeActive={nodeActive}, inPool={inPool}, spawned={hasSpawned})");
            }
        }
        catch { }
    }

    /// <summary>
    /// BUG-UL5U 运行期四不变量视觉自愈（由 BoardManager 节流调用，严守 L3-1/L3-2 冷却）。
    /// </summary>
    internal static void EnsureLivePrimaryTooltipActuallyVisible()
    {
        try
        {
            double now = Time.unscaledTime;
            if ((now - _lastTooltipVisHealSec) < 0.5) return;
            var rs = Data.CurrentState?.StateName;
            if (rs is ERunState.Combat or ERunState.PVPCombat) return;
            string appStateName = GameInspector.GetAppStateName() ?? string.Empty;
            if (appStateName is "CombatState" or "PVPCombatState" or "ReplayState") return;
            if (CardController.IsAnyCardDragging) return;

            var tp = Data.TooltipParentComponent;
            if (!IsUnityAlive(tp)) return;
            EnsureTooltipReconcileHandles(tp, null);
            if (IsMobileTooltipSideSwapInFlight(tp)) return;
            var ttc = _tpCardTooltipControllerField?.GetValue(tp) as Component;
            if (!IsUnityAlive(ttc)) return;
            EnsureTooltipReconcileHandles(tp, ttc);

            var curCard = _ttcCurrentCardProp?.GetValue(ttc) as BazaarGameClient.Domain.Models.Cards.Card;
            var curData = _ttcCurrentTooltipDataProp?.GetValue(ttc);
            bool hasData = curCard != null || curData != null;
            if (!hasData) return;

            bool isLocked = _ttcIsLockedField?.GetValue(ttc) is bool lk && lk;
            // 原版 CardTooltipController.StartTooltipFadeOut 仅清空 _currentCard 而不清空 CurrentTooltipData；
            // 若当前既未锁定详情，也没有任何存活 CardController 处于悬停/预览态（IsCursorOverCard || _cardState == 1），
            // 说明这是空闲已隐藏面板而非异常卡透明，绝不可强拉 alpha=1 或误记自愈。
            bool hasActiveCardIntent = isLocked;
            if (!hasActiveCardIntent && curCard != null && Data.CardAndSkillLookup != null)
            {
                var intentCtrl = Data.CardAndSkillLookup.GetCardController(curCard);
                if (IsUnityAlive(intentCtrl))
                {
                    EnsureHandles();
                    int intentState = _ccCardStateField?.GetValue(intentCtrl) is int st ? st : 0;
                    hasActiveCardIntent = intentCtrl.IsCursorOverCard || intentState == 1;
                }
            }
            if (!hasActiveCardIntent) return;

            var model = _tpCardTooltipDataModelField?.GetValue(tp) as NodeSequenceDataModel;
            var seqProc = Data.SequenceProcessor;
            bool nodeActive = seqProc != null && model != null && seqProc.IsNodeActive(model);
            var spawnedComp = model?.SpawnedNodeSequenceComponent;
            bool hasSpawned = IsUnityAlive(spawnedComp);
            bool compCompleted = hasSpawned && ((_nscIsCompletedProp?.GetValue(spawnedComp) is bool c && c)
                || (_nscIsCompletedBackingField?.GetValue(spawnedComp) is bool cb && cb));
            bool inPool = IsComponentInAssetPoolSafe(ttc);
            bool isLegendOnly = _ttcIsLegendTrayOnlyProp?.GetValue(ttc) is bool lo && lo;
            bool fadeOutActive = IsDotweenActiveSafe(_ttcFadeOutSeqField?.GetValue(ttc));
            bool fadeInActive = IsDotweenActiveSafe(_ttcFadeInSeqField?.GetValue(ttc));
            bool pastGrace = (now - _lastTooltipShowAttemptSec) >= 0.65;
            bool canvasVisible = IsTooltipControllerCanvasVisible(ttc, fallbackIfUnknown: true);
            bool rootCanvasEnabled = _ttcRootCanvasField?.GetValue(ttc) is not UnityEngine.Behaviour rc || !IsUnityAlive(rc) || rc.enabled;
            float alpha = _ttcCanvasGroupField?.GetValue(ttc) is CanvasGroup cg && IsUnityAlive(cg) ? cg.alpha : 1f;
            bool isMobileMode = tp.GetCurrentPlatformMode() == TheBazaar.UI.Tooltips.TooltipParentComponent.TooltipPlatformMode.Mobile;
            float scrollW = 0f;
            float scrollX = 0f;
            bool isLeftAnchoredMobileTooltip = false;
            float mobileShowOffset = 0f;
            RectTransform scrollRt = null;
            if (isMobileMode && _ttcMobileScrollRectField?.GetValue(ttc) is Component sr && IsUnityAlive(sr) && sr.transform is RectTransform rt)
            {
                scrollRt = rt;
                scrollW = rt.rect.width;
                scrollX = rt.anchoredPosition.x;
                isLeftAnchoredMobileTooltip = rt.anchorMax.x < 0.5f;
                mobileShowOffset = ReadMobileTooltipShowOffsetSafe(ttc);
            }

            var action = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
                isBeforeShowEntry: false,
                isCardToCardTransitionActive: tp.IsCardToCardTransitionActive,
                isLocked: isLocked,
                isLegendTrayOnlyMode: isLegendOnly,
                isFadeOutActive: fadeOutActive,
                isFadeInActive: fadeInActive,
                hasCurrentCardOrData: hasData,
                isNodeActiveInProcessor: nodeActive,
                hasSpawnedNodeComponent: hasSpawned,
                isNodeCompleted: compCompleted,
                isControllerInPool: inPool,
                pastShowGraceWindow: pastGrace,
                isCanvasHiderVisible: canvasVisible,
                isRootCanvasEnabled: rootCanvasEnabled,
                canvasGroupAlpha: alpha,
                isMobilePlatformMode: isMobileMode,
                mobileScrollRectWidth: scrollW,
                mobileScrollRectAnchoredX: scrollX,
                isLeftAnchoredMobileTooltip: isLeftAnchoredMobileTooltip,
                mobileTooltipShowOffset: mobileShowOffset);

            if (action == ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None) return;

            _lastTooltipVisHealSec = now;
            if (action == ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow)
            {
                _tpCardTooltipControllerField?.SetValue(tp, null);
                _ttcHasShownField?.SetValue(ttc, false);
                if (model != null && nodeActive && (compCompleted || inPool))
                {
                    if (hasSpawned && spawnedComp is INodeSequence nodeSeq) { try { nodeSeq.ReturnToPool(); } catch { } }
                    try { model.ResetRuntimeData(); } catch { }
                    try { seqProc?.RemoveNodeSequenceDataModel(model); } catch { }
                }
                bool reshown = false;
                if (curCard != null && Data.CardAndSkillLookup != null && _ccShowTooltipsMethod != null)
                {
                    var ownerCtrl = Data.CardAndSkillLookup.GetCardController(curCard);
                    if (IsUnityAlive(ownerCtrl))
                    {
                        EnsureHandles();
                        int cState = _ccCardStateField?.GetValue(ownerCtrl) is int st ? st : 0;
                        bool sameCooling = _lastTooltipReshowCtrlRef != null
                            && _lastTooltipReshowCtrlRef.TryGetTarget(out var prevCtrl)
                            && ReferenceEquals(prevCtrl, ownerCtrl)
                            && (now - _lastTooltipReshowSec) < 1.5;
                        if ((cState == 1 || ownerCtrl.IsCursorOverCard) && !sameCooling)
                        {
                            _lastTooltipReshowSec = now;
                            _lastTooltipReshowCtrlRef = new WeakReference<CardController>(ownerCtrl);
                            _lastTooltipShowAttemptSec = now;
                            _ccShowTooltipsMethod.Invoke(ownerCtrl, null);
                            reshown = true;
                        }
                    }
                }
                RecordFlightEvent("TOOLTIP_VISIBILITY_SELF_HEAL", reshown ? "ghost_pooled_reshow" : "ghost_pooled_cleared");
                BazaarLauncherPlugin.Log?.LogWarning($"[BUG-UL5U][TooltipVisHeal] 检测到池化/脱管主详情幽灵 (reshown={reshown})，已自愈清理");
            }
            else if (action == ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.RestoreHiddenCanvasOrAlpha)
            {
                EnsureCardTooltipNodeNotCompletedOnShow(ttc);
                if (_ttcCanvasGroupField?.GetValue(ttc) is CanvasGroup cgFix && IsUnityAlive(cgFix) && cgFix.alpha < 0.9f)
                {
                    cgFix.alpha = 1f;
                    _ttcHasShownField?.SetValue(ttc, true);
                }
                RecordFlightEvent("TOOLTIP_VISIBILITY_SELF_HEAL", "restore_canvas_or_alpha");
                BazaarLauncherPlugin.Log?.LogWarning("[BUG-UL5U][TooltipVisHeal] 检测到活跃主详情面板画布关闭或透明度卡零，已恢复显示");
            }
            else if (action == ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect && scrollRt != null)
            {
                var pos = scrollRt.anchoredPosition;
                pos.x = ClientLifecycleDecisionMath.ComputeMobileTooltipShowXPosition(
                    scrollW,
                    isLeftAnchoredMobileTooltip,
                    mobileShowOffset);
                scrollRt.anchoredPosition = pos;
                RecordFlightEvent("TOOLTIP_VISIBILITY_SELF_HEAL", "mobile_scrollrect_offscreen");
                BazaarLauncherPlugin.Log?.LogWarning(
                    isLeftAnchoredMobileTooltip
                        ? "[BUG-UL5U][TooltipVisHeal] 检测到移动端左侧详情容器停在屏外，已归位显示"
                        : "[BUG-UL5U][TooltipVisHeal] 检测到移动端右侧详情容器停在屏外，已归位显示");
            }
        }
        catch { }
    }

    internal static void ReconcileCardPreviewStateBeforeTwoStepTap(CardController ctrl)
    {
        if (!IsUnityAlive(ctrl)) return;
        EnsureHandles();
        // 解除非战斗态 TooltipParentComponent._cardTooltipsBlocked 静态粘滞；
        // 严禁基于 IsAlreadyBeingDisplayed() 在 MainPointerUp/ResolveMobilePassThroughTap Prefix 清零 _cardState：
        // 实机已验证二段点击时 IsAlreadyBeingDisplayed() 可能返回 false，强行归零会导致 0->1->0->1 死循环无法进入 ProceedClick！
        // _cardState 复位交由原生 CheckForDeselect 与 OnDisable 负责。
        ReleaseStuckCardTooltipsBlockIfSafe();
        ReconcileTooltipNodeSequenceBeforeShow();

        // 对称自愈 CardController.IsAnyCardDragging 静态粘滞（无活体拖拽卡时误锁 ShowTooltips）
        try
        {
            if (CardController.IsAnyCardDragging)
            {
                var draggedCard = CardController.DraggedCard;
                bool activeDragAlive = false;
                if (draggedCard != null && Data.CardAndSkillLookup != null)
                {
                    var draggedCtrl = Data.CardAndSkillLookup.GetCardController(draggedCard);
                    activeDragAlive = draggedCtrl is ItemController ic && IsUnityAlive(ic) && ic.IsDragging;
                }
                if (!activeDragAlive)
                {
                    var setDragging = typeof(CardController).GetProperty(
                        "IsAnyCardDragging",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetSetMethod(true);
                    setDragging?.Invoke(null, new object[] { false });
                    var setDragged = typeof(CardController).GetProperty(
                        "DraggedCard",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetSetMethod(true);
                    setDragged?.Invoke(null, new object[] { null });
                }
            }
        }
        catch { }
    }

    internal static void ReconcileCardPreviewStateOnExitOrDisable(CardController ctrl, bool forceReset = false)
    {
        if (!IsUnityAlive(ctrl)) return;
        EnsureHandles();
        try
        {
            if (_ccCardStateField == null) return;
            if (_ccCardStateField.GetValue(ctrl) is not int st || st == 0) return;
            bool locked = !forceReset && _ccHoveredTooltipLockedMethod != null
                && _ccHoveredTooltipLockedMethod.Invoke(ctrl, null) is bool l && l;
            bool displayed = !forceReset && IsCardTooltipDisplayedForController(ctrl);
            var decision = ClientLifecycleDecisionMath.EvaluateTwoStepTapExitOrDisable(
                currentCardState: st,
                forceReset: forceReset,
                hoveredTooltipLocked: locked,
                isAlreadyDisplayed: displayed);
            if (decision.ShouldReset)
            {
                _ccCardStateField.SetValue(ctrl, decision.NextCardState);
                RecordFlightEvent("TAP_STATE_RECONCILED", $"from={st} to={decision.NextCardState} force={forceReset} locked={locked} disp={displayed}");
            }
        }
        catch { }
    }

    private const int FlightEventMemoryRingCapacity = 512;

    private readonly struct FlightEventRecord
    {
        public readonly long Seq;
        public readonly string TsUtc;
        public readonly string Tag;
        public readonly string Detail;
        public readonly bool IsSelfHeal;

        public FlightEventRecord(long seq, string tsUtc, string tag, string detail, bool isSelfHeal)
        {
            Seq = seq;
            TsUtc = tsUtc;
            Tag = tag;
            Detail = detail;
            IsSelfHeal = isSelfHeal;
        }
    }

    private static readonly object _flightMemLock = new();
    private static readonly FlightEventRecord[] _flightMemRing = new FlightEventRecord[FlightEventMemoryRingCapacity];
    private static readonly Dictionary<string, int> _flightAllCountsByTag = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> _flightSelfHealCountsByTag = new(StringComparer.Ordinal);
    private static long _flightMemSeq;
    private static int _flightMemCount;
    private static int _flightMemWriteIdx;
    private static int _flightTotalSelfHealCount;
    private static int _flightTotalEventCount;

    /// <summary>
    /// 判定飞行记录标签是否属于“运行期自愈/脱困事件”：
    /// 主动触发的 L1 重置与启动标记记为观测事件（<c>false</c>），不误计入 0 自愈红牌；
    /// 其余所有隐式自愈/兜底纠偏均记为 <c>true</c>，供 <c>GET /diag/self-heal</c> 精确暴露，消除磁盘日志仅记 Error 的盲区。
    /// </summary>
    internal static bool IsSelfHealFlightTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return false;
        if (string.Equals(tag, "STARTUP", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(tag, "L1_LOCKS_RESET", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(tag, "L1_CLEAR_BUSY_FLAGS", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(tag, "L1_PICKER_FAST_EXIT", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(tag, "L1_XP_BAR_RESET", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(tag, "L1_ITEM_DISABLE_POSE_RESET", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    internal static void RecordFlightEvent(string tag, string detail)
    {
        string cleanTag = string.IsNullOrWhiteSpace(tag) ? "EVT" : tag.Trim();
        string cleanDetail = detail ?? string.Empty;
        if (cleanDetail.Length > 280) cleanDetail = cleanDetail.Substring(0, 280);
        bool isSelfHeal = IsSelfHealFlightTag(cleanTag);
        string tsUtc = DateTime.UtcNow.ToString("O");

        lock (_flightMemLock)
        {
            long seq = ++_flightMemSeq;
            _flightTotalEventCount++;
            _flightAllCountsByTag.TryGetValue(cleanTag, out int allCur);
            _flightAllCountsByTag[cleanTag] = allCur + 1;

            if (isSelfHeal)
            {
                _flightTotalSelfHealCount++;
                _flightSelfHealCountsByTag.TryGetValue(cleanTag, out int healCur);
                _flightSelfHealCountsByTag[cleanTag] = healCur + 1;
            }

            _flightMemRing[_flightMemWriteIdx] = new FlightEventRecord(seq, tsUtc, cleanTag, cleanDetail, isSelfHeal);
            _flightMemWriteIdx = (_flightMemWriteIdx + 1) % FlightEventMemoryRingCapacity;
            if (_flightMemCount < FlightEventMemoryRingCapacity)
            {
                _flightMemCount++;
            }
        }

        FlightRingBuffer.Record(cleanTag, cleanDetail);
    }

    /// <summary>
    /// 直读内存飞行环与精确自愈计数，供 <c>GameDriver</c> 的 <c>GET /diag/self-heal</c> 端点输出，
    /// 彻底解决 BepInEx 磁盘日志仅记 Error 导致 Info/Warning 级自愈不可见的门禁盲区。
    /// </summary>
    internal static Dictionary<string, object> BuildSelfHealDiagSnapshot(long sinceSeq = 0, bool includeAll = false)
    {
        long lastSeq;
        int totalSelfHeal;
        int totalFlight;
        Dictionary<string, int> countsByTag;
        Dictionary<string, int> allCountsByTag;
        List<Dictionary<string, object>> events;

        lock (_flightMemLock)
        {
            lastSeq = _flightMemSeq;
            totalSelfHeal = _flightTotalSelfHealCount;
            totalFlight = _flightTotalEventCount;
            countsByTag = new Dictionary<string, int>(_flightSelfHealCountsByTag, StringComparer.Ordinal);
            allCountsByTag = new Dictionary<string, int>(_flightAllCountsByTag, StringComparer.Ordinal);
            events = new List<Dictionary<string, object>>(_flightMemCount);

            int startIdx = _flightMemCount == FlightEventMemoryRingCapacity ? _flightMemWriteIdx : 0;
            for (int i = 0; i < _flightMemCount; i++)
            {
                var rec = _flightMemRing[(startIdx + i) % FlightEventMemoryRingCapacity];
                if (rec.Seq <= sinceSeq) continue;
                if (!includeAll && !rec.IsSelfHeal) continue;
                events.Add(new Dictionary<string, object>
                {
                    ["seq"] = rec.Seq,
                    ["tsUtc"] = rec.TsUtc,
                    ["tag"] = rec.Tag,
                    ["detail"] = rec.Detail,
                    ["isSelfHeal"] = rec.IsSelfHeal,
                });
            }
        }

        return new Dictionary<string, object>
        {
            ["ok"] = true,
            ["lastSeq"] = lastSeq,
            ["totalSelfHealCount"] = totalSelfHeal,
            ["totalFlightEventCount"] = totalFlight,
            ["countsByTag"] = countsByTag,
            ["allCountsByTag"] = allCountsByTag,
            ["events"] = events,
        };
    }

    internal static void ResetPendingExperienceStorageBlockClock()
    {
        _pendingXpBlockedSinceSec = -1.0;
        _pendingDayWithoutActiveSinceSec = -1.0;
    }

    /// <summary>
    /// BUG-SUR7：核实 <c>Data.TransitionOut._experienceDataModel</c> 是否确实存在于 <c>Data.SequenceProcessor._nodeSequenceDataModels</c>
    /// 且未沦为底层组件已销毁的 Unity 伪空僵尸节点。
    /// </summary>
    internal static bool IsExperienceDataModelQueuedInSequenceProcessor()
    {
        EnsureHandles();
        try
        {
            if (Data.TransitionOut is not TransitionOutComponent toComp || !IsUnityAlive(toComp))
                return false;
            var expModel = _toExperienceDataModelField?.GetValue(toComp) as NodeSequenceDataModel;
            if (expModel == null)
                return false;
            if (Data.SequenceProcessor is not SequenceProcessor sp)
                return false;
            if (_spNodeSequenceDataModelsField?.GetValue(sp) is not IList list || !list.Contains(expModel))
                return false;

            // 若节点已标记 IsSpawned 但底层 MonoBehaviour 已被旧场景销毁（Unity 伪 null），不视为活跃排队动画
            if (expModel.IsSpawned)
            {
                var comp = expModel.SpawnedNodeSequenceComponent;
                if (!object.ReferenceEquals(comp, null) && comp == null)
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 检查当前 <c>SequenceProcessor</c> 是否存在真正存活且挂载了 <c>DisableStashBehaviour</c> 的活跃节点序列，
    /// 供开包分支对称自愈 <c>Data.IsStorageEnabled</c> 前精准避让原版教学/剧情显式禁包窗口。
    /// </summary>
    internal static bool HasActiveDisableStashSequence()
    {
        EnsureHandles();
        try
        {
            if (Data.SequenceProcessor is not SequenceProcessor sp)
                return false;

            if (_spNodeSequenceDataModelsField?.GetValue(sp) is IList nodes)
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (nodes[i] is NodeSequenceDataModel model && IsLiveNodeWithDisableStashBehaviour(model))
                        return true;
                }
            }

            var parents = sp.ParentSequences;
            if (parents != null)
            {
                foreach (var parent in parents)
                {
                    var containers = parent?.NodeSequenceContainers;
                    if (containers == null) continue;
                    for (int i = 0; i < containers.Length; i++)
                    {
                        var childModel = containers[i]?.NodeSequenceDataModel;
                        if (IsLiveNodeWithDisableStashBehaviour(childModel))
                            return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool IsLiveNodeWithDisableStashBehaviour(NodeSequenceDataModel model)
    {
        if (model == null || !model.IsSpawned || !IsUnityAlive(model.SpawnedNodeSequenceComponent))
            return false;
        var behaviours = model.Behaviours;
        if (behaviours == null || behaviours.Count == 0)
            return false;
        for (int i = 0; i < behaviours.Count; i++)
        {
            if (behaviours[i] is DisableStashBehaviour)
                return true;
        }
        return false;
    }

    /// <summary>
    /// BUG-SUR7 经验条真值对齐与视觉刷新中枢：
    /// 当非活跃经验动画期（或 <paramref name="forceUpdateUi"/> 为真）检测到 <c>ExperienceBarController.s_currentXP</c>
    /// 与玩家权威 <c>EPlayerAttributeType.Experience</c> 脱节或残留 <c>_cachedExperienceGained</c> 时，
    /// 统一对齐静态 <c>s_currentXP</c>、清空实例 <c>_cachedExperienceGained</c> 并调用活跃 <c>ExperienceBarController.UpdateUI(player)</c>，
    /// 同步根治背包永久锁死与经验条灰掉卡 <c>0/8</c>。
    /// </summary>
    internal static bool TrySyncStaleExperienceBarIfIdle(string reason, bool forceUpdateUi = false)
    {
        EnsureHandles();
        try
        {
            if (!forceUpdateUi && IsExperienceDataModelQueuedInSequenceProcessor())
                return false;

            var sPlayer = _expBarPlayerStaticField?.GetValue(null) as BazaarGameClient.Domain.Models.Player;
            var runPlayer = Data.Run?.Player;
            var player = runPlayer ?? sPlayer;
            if (player == null || player.Attributes == null)
                return false;

            int authoritativeXp = 0;
            if (player.Attributes.TryGetValue(EPlayerAttributeType.Experience, out int xpVal))
            {
                authoritativeXp = xpVal;
            }

            int prevCurrentXp = _expBarCurrentXpStaticField?.GetValue(null) is int cx ? cx : authoritativeXp;
            bool xpDesync = prevCurrentXp != authoritativeXp;
            bool playerRefDesync = runPlayer != null && !ReferenceEquals(sPlayer, runPlayer);

            ExperienceBarController expCtrl = Data.PlayerExperienceBar as ExperienceBarController;
            bool hasLiveCtrl = IsUnityAlive(expCtrl);
            if (!hasLiveCtrl && (xpDesync || forceUpdateUi))
            {
                try
                {
                    expCtrl = UnityEngine.Object.FindFirstObjectByType<ExperienceBarController>();
                    hasLiveCtrl = IsUnityAlive(expCtrl);
                }
                catch { }
            }

            bool hadCached = hasLiveCtrl && _expBarCachedGainedInstField?.GetValue(expCtrl) != null;

            if (!xpDesync && !hadCached && !playerRefDesync && !forceUpdateUi)
                return false;

            if (playerRefDesync && _expBarPlayerStaticField != null)
            {
                _expBarPlayerStaticField.SetValue(null, runPlayer);
                sPlayer = runPlayer;
            }

            if (xpDesync && _expBarCurrentXpStaticField != null)
            {
                _expBarCurrentXpStaticField.SetValue(null, authoritativeXp);
            }

            if (hadCached && hasLiveCtrl && _expBarCachedGainedInstField != null)
            {
                _expBarCachedGainedInstField.SetValue(expCtrl, null);
            }

            if (hasLiveCtrl && sPlayer != null && _expBarUpdateUiMethod != null)
            {
                try { _expBarUpdateUiMethod.Invoke(expCtrl, new object[] { player }); } catch { }
            }

            if (xpDesync || hadCached)
            {
                _pendingXpBlockedSinceSec = -1.0;
                // Data.Reset 属于 Layer 1 跨局显式根清理（清空上局遗留经验计数），不是运行期自愈，不误记入 0 自愈红牌。
                if (string.Equals(reason, "Data.Reset", StringComparison.OrdinalIgnoreCase))
                {
                    RecordFlightEvent(
                        "L1_XP_BAR_RESET",
                        $"reason={reason} prev={prevCurrentXp} auth={authoritativeXp} hadCached={hadCached}");
                }
                else
                {
                    RecordFlightEvent(
                        "XP_BAR_SYNCED",
                        $"reason={reason} prev={prevCurrentXp} auth={authoritativeXp} hadCached={hadCached} forceUi={forceUpdateUi}");
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[ClientLifecycleTruth] 经验条陈旧待结算态已自愈对齐 (reason={reason}, s_currentXP: {prevCurrentXp} -> {authoritativeXp}, hadCached={hadCached}, forceUi={forceUpdateUi})");
                }
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// BUG-SUR7 事件驱动开包经验拦截评估（零每帧轮询）：
    /// 走 <see cref="ClientLifecycleDecisionMath"/> 纯真值表判定；若应自动对齐则立即自愈并返回 <c>false</c> 放行开包。
    /// </summary>
    internal static bool EvaluatePendingExperienceStorageBlock(double nowSec, string caller, out bool healed)
    {
        healed = false;
        bool hasPendingXp;
        try
        {
            hasPendingXp = ExperienceBarController.HasPendingExperience();
        }
        catch
        {
            return false;
        }

        if (!hasPendingXp)
        {
            _pendingXpBlockedSinceSec = -1.0;
            return false;
        }

        bool queued = IsExperienceDataModelQueuedInSequenceProcessor();
        if (!queued)
        {
            _pendingXpBlockedSinceSec = -1.0;
        }
        else if (_pendingXpBlockedSinceSec < 0.0 || nowSec < _pendingXpBlockedSinceSec)
        {
            _pendingXpBlockedSinceSec = nowSec;
        }

        double elapsed = queued && _pendingXpBlockedSinceSec >= 0.0
            ? Math.Max(0.0, nowSec - _pendingXpBlockedSinceSec)
            : 0.0;

        if (ClientLifecycleDecisionMath.ShouldAutoSyncStaleExperienceBar(
            hasPendingXp: true,
            isExpModelQueuedInSequenceProcessor: queued,
            stuckElapsedSec: elapsed))
        {
            healed = TrySyncStaleExperienceBarIfIdle(
                reason: $"{caller}(queued={queued},elapsed={elapsed:F2}s)",
                forceUpdateUi: true);
            _pendingXpBlockedSinceSec = -1.0;
            return false;
        }

        return ClientLifecycleDecisionMath.ShouldBlockOpeningStorageForPendingExperience(
            hasPendingXp: true,
            isExpModelQueuedInSequenceProcessor: queued,
            stuckElapsedSec: elapsed);
    }

    /// <summary>
    /// 核实当前是否存在真实打开的原版模态弹窗（<c>PopupManager</c> 含 <c>FightMenuDialog</c>/设置窗、<c>BugReportDialog</c>、新日遮罩）。
    /// </summary>
    internal static bool IsAnyVanillaModalDialogOpen()
    {
        try
        {
            if (IsNewDayTransitionActiveOrPending())
                return true;

            var popupMgr = Services.Get<PopupManager>();
            if (IsUnityAlive(popupMgr) && (popupMgr.IsAnyPopupOpen || popupMgr.IsSettingsOpen))
                return true;

            if (BugReportDialog.IsOpen)
                return true;
        }
        catch { }
        return false;
    }

    internal static void TryEnableBoardStorageHighlight(BoardManager bm)
    {
        if (!IsUnityAlive(bm)) return;
        EnsureHandles();
        try
        {
            _bmEnableStorageMethod?.Invoke(bm, new object[] { true });
        }
        catch { }
    }

    internal static bool TryReadBoardDealSpawnRevealBusy(
        BoardManager bm,
        out bool cardsBeingDealt,
        out bool cardsBeingSpawned,
        out bool isRevealing,
        out bool isPresentationLoading)
    {
        cardsBeingDealt = false;
        cardsBeingSpawned = false;
        isRevealing = false;
        isPresentationLoading = false;
        if (!IsUnityAlive(bm)) return false;
        EnsureHandles();
        try
        {
            cardsBeingDealt = _bmCardsBeingDealtField?.GetValue(bm) is bool bd && bd;
            cardsBeingSpawned = _bmCardsBeingSpawnedField?.GetValue(bm) is bool bs && bs;
            isRevealing = (_bmIsRevealingField?.GetValue(bm) is bool rv && rv) || bm.IsRevealing;
            isPresentationLoading = bm.IsBoardStatePresentationLoading;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool ClearStuckDealSpawnRevealFlagsForL1(BoardManager bm, string reason)
    {
        if (!IsUnityAlive(bm)) return false;
        EnsureHandles();
        bool cleared = false;
        try
        {
            if (_bmCardsBeingDealtField?.GetValue(bm) is bool bd && bd)
            {
                _bmCardsBeingDealtField.SetValue(bm, false);
                cleared = true;
            }
            if (_bmCardsBeingSpawnedField?.GetValue(bm) is bool bs && bs)
            {
                _bmCardsBeingSpawnedField.SetValue(bm, false);
                cleared = true;
            }
            if (_bmIsRevealingField?.GetValue(bm) is bool rv && rv)
            {
                _bmIsRevealingField.SetValue(bm, false);
                cleared = true;
            }
            if (cleared)
            {
                RecordFlightEvent("L1_CLEAR_BUSY_FLAGS", $"reason={reason}");
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[ClientLifecycleTruth] L1 显式解封卡滞棋盘发牌/揭示标志 (reason={reason})");
            }
        }
        catch { }
        return cleared;
    }

    /// <summary>
    /// BUG-SUR7 L1 画面无感重置交互/背包脱困统一收口：
    /// 1) 强制同步陈旧经验条与 <c>s_currentXP</c>；
    /// 2) 复位 <c>Data.EnableStorage(true)</c> / <c>bm.EnableStorage(true)</c>、<c>StorageMoving</c>、<c>_isHidingStorageItems</c>；
    /// 3) 无真实原版模态弹窗打开时清理残留 <c>AppState.BlockInput</c>（<c>_inputBlocks = 0</c>）、<c>bm.RequestDialogClose()</c>、非观战态下 <c>SetReadOnlyInspectionMode(false)</c>；
    /// 4) 采集并返回 <c>_cardsBeingDealt / _cardsBeingSpawned / _isRevealing / IsBoardStatePresentationLoading</c> 忙态报告。
    /// </summary>
    internal static BoardInteractionResetReport ResetBoardInteractionAndStorageLocksForL1(BoardManager bm, string reason)
    {
        EnsureHandles();
        bool expSynced = TrySyncStaleExperienceBarIfIdle(reason, forceUpdateUi: true);
        bool storageReenabled = false;
        bool storageMovingCleared = false;
        bool hidingStorageCleared = false;
        bool blockInputCleared = false;
        bool dialogCloseRequested = false;
        bool readOnlyCleared = false;
        bool modalOpen = IsAnyVanillaModalDialogOpen();

        if (IsUnityAlive(bm))
        {
            try
            {
                if (!Data.IsStorageEnabled)
                {
                    Data.EnableStorage(true);
                    storageReenabled = true;
                }
                TryEnableBoardStorageHighlight(bm);
            }
            catch { }

            try
            {
                if (bm.StorageMoving)
                {
                    bm.StorageMoving = false;
                    storageMovingCleared = true;
                }
            }
            catch { }

            try
            {
                if (bm.IsHidingStorageItems)
                {
                    _bmIsHidingStorageItemsField?.SetValue(bm, false);
                    hidingStorageCleared = true;
                }
            }
            catch { }

            if (!modalOpen)
            {
                try
                {
                    int inputBlocks = _appStateInputBlocksField?.GetValue(null) is int ib ? ib : 0;
                    if (AppState.BlockInput || inputBlocks > 0)
                    {
                        _appStateInputBlocksField?.SetValue(null, 0);
                        _appStateBlockInputSetter?.Invoke(null, new object[] { false });
                        blockInputCleared = true;
                    }
                }
                catch { }

                try
                {
                    if (bm.DialogOpen)
                    {
                        bm.RequestDialogClose();
                        dialogCloseRequested = true;
                    }
                }
                catch { }

                try
                {
                    bool isSpectating = bm.IsStorageOpeningBlocked()
                        || string.Equals(AppState.CurrentState?.GetType().Name, "StartTournamentSpectateAppState", StringComparison.Ordinal);
                    if (!isSpectating && bm.IsReadOnlyInspectionMode)
                    {
                        bm.SetReadOnlyInspectionMode(false);
                        readOnlyCleared = true;
                    }
                }
                catch { }
            }
        }

        TryReadBoardDealSpawnRevealBusy(
            bm,
            out bool cardsBeingDealt,
            out bool cardsBeingSpawned,
            out bool isRevealing,
            out bool isPresentationLoading);

        var report = new BoardInteractionResetReport(
            experienceBarSynced: expSynced,
            storageReenabled: storageReenabled,
            storageMovingCleared: storageMovingCleared,
            hidingStorageItemsCleared: hidingStorageCleared,
            blockInputCleared: blockInputCleared,
            dialogCloseRequested: dialogCloseRequested,
            readOnlyModeCleared: readOnlyCleared,
            modalDialogOpen: modalOpen,
            cardsBeingDealt: cardsBeingDealt,
            cardsBeingSpawned: cardsBeingSpawned,
            isRevealing: isRevealing,
            isBoardStatePresentationLoading: isPresentationLoading);

        if (report.AnyLockCleared || report.AnyPresentationOrDealBusy)
        {
            string summary = report.ToSummary();
            RecordFlightEvent("L1_LOCKS_RESET", $"reason={reason} {summary}");
            BazaarLauncherPlugin.Log?.LogInfo($"[ClientLifecycleTruth] L1 交互/背包锁清理完成 (reason={reason}, {summary})");
        }

        return report;
    }
}
