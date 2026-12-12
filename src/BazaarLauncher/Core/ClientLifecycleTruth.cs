using Networking;
using TheBazaar.UI.EncounterPicker;
using System;
using System.Reflection;
using BazaarGameShared.Domain.Runs;
using TheBazaar;
using TheBazaar.AppFramework;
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
    private static FieldInfo _bmCarpetLengthField;
    private static FieldInfo _ccCardStateField;
    private static MethodInfo _ccIsAlreadyDisplayedMethod;
    private static MethodInfo _ccHoveredTooltipLockedMethod;
    private static MethodInfo _ccGetTooltipDataMethod;
    private static FieldInfo _ccPvpTooltipDataField;
    private static PropertyInfo _ccCardTooltipControllerProp;
    private static FieldInfo _tpCardTooltipsBlockedField;
    private static PropertyInfo _sotIsTransitioningProp;

    private static void EnsureHandles()
    {
        if (_handlesBound) return;
        _handlesBound = true;
        try
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var bmType = typeof(BoardManager);
            _bmCardsBeingSpawnedField = bmType.GetField("_cardsBeingSpawned", anyInst);
            _bmCardsBeingDealtField = bmType.GetField("_cardsBeingDealt", anyInst);
            _bmIsRevealingField = bmType.GetField("_isRevealing", anyInst);
            _bmCarpetLengthField = bmType.GetField("_carpetLength", anyInst);

            var ccType = typeof(CardController);
            _ccCardStateField = ccType.GetField("_cardState", anyInst);
            _ccIsAlreadyDisplayedMethod = ccType.GetMethod("IsAlreadyBeingDisplayed", anyInst, null, Type.EmptyTypes, null);
            _ccHoveredTooltipLockedMethod = ccType.GetMethod("HoveredTooltipIsLocked", anyInst, null, Type.EmptyTypes, null);
            _ccGetTooltipDataMethod = ccType.GetMethod("GetTooltipData", anyInst, null, Type.EmptyTypes, null);
            _ccPvpTooltipDataField = ccType.GetField("_pvpOpponentTooltipData", anyInst);
            _ccCardTooltipControllerProp = ccType.GetProperty("CardTooltipController", anyInst);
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

    internal static bool IsNewDayTransitionActiveOrPending()
    {
        try
        {
            var nd = Data.NewDayTransitionController;
            if (IsUnityAlive(nd) && (nd.IsActive || nd.HasPendingDayChanged))
                return true;
        }
        catch { }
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
                if (IsUnityAlive(tp) && tipCtrl != null && tp.IsCardTooltipDisplayed(tipCtrl))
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

    internal static void ReconcileCardPreviewStateBeforeTwoStepTap(CardController ctrl)
    {
        if (!IsUnityAlive(ctrl)) return;
        EnsureHandles();
        // 解除非战斗态 TooltipParentComponent._cardTooltipsBlocked 静态粘滞；
        // 严禁基于 IsAlreadyBeingDisplayed() 在 MainPointerUp/ResolveMobilePassThroughTap Prefix 清零 _cardState：
        // 实机已验证二段点击时 IsAlreadyBeingDisplayed() 可能返回 false，强行归零会导致 0->1->0->1 死循环无法进入 ProceedClick！
        // _cardState 复位交由原生 CheckForDeselect 与 OnDisable 负责。
        ReleaseStuckCardTooltipsBlockIfSafe();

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

    internal static void RecordFlightEvent(string tag, string detail)
    {
        FlightRingBuffer.Record(tag, detail);
    }
}
