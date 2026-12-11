using System;

namespace BazaarLauncher.Core;

/// <summary>
/// Layer 3 客户端生命周期纯状态判定与算术真值表内核（零 Unity 依赖，netstandard2.1 / net8.0 双兼容）。
/// 直接通过 .csproj 编译链接共享给 BazaarCore.Tests 运行毫秒级全矩阵回归单测，
/// 同时作为 Android C++ 端（bazaar_compat_patches.hpp / bazaar_visual_reset.hpp）1:1 对照的权威真值表。
/// </summary>
public static class ClientLifecycleDecisionMath
{
    /// <summary>二段点击前/后对账结果。</summary>
    public readonly struct TwoStepTapReconcileResult
    {
        public int NextCardState { get; }
        public bool ShouldResetToPreview { get; }
        public bool AllowProceedPurchase { get; }

        public TwoStepTapReconcileResult(int nextCardState, bool shouldResetToPreview, bool allowProceedPurchase)
        {
            NextCardState = nextCardState;
            ShouldResetToPreview = shouldResetToPreview;
            AllowProceedPurchase = allowProceedPurchase;
        }
    }

    /// <summary>移出/禁用卡牌时的二段点击复位判定结果。</summary>
    public readonly struct TwoStepExitReconcileResult
    {
        public int NextCardState { get; }
        public bool ShouldReset { get; }

        public TwoStepExitReconcileResult(int nextCardState, bool shouldReset)
        {
            NextCardState = nextCardState;
            ShouldReset = shouldReset;
        }
    }

    /// <summary>战后结算四按钮（Replay / Recap / Back / Continue）放行真值表。</summary>
    public readonly struct PostCombatButtonsDecision
    {
        public bool AllowReplay { get; }
        public bool AllowRecap { get; }
        public bool AllowBack { get; }
        public bool AllowContinue { get; }

        public PostCombatButtonsDecision(bool allowReplay, bool allowRecap, bool allowBack, bool allowContinue)
        {
            AllowReplay = allowReplay;
            AllowRecap = allowRecap;
            AllowBack = allowBack;
            AllowContinue = allowContinue;
        }
    }

    /// <summary>
    /// #738 双端唯一权威货架地毯宽度自适应间距公式（零 Unity Mathf 依赖）。
    /// </summary>
    public static float ComputeCarpetFittedShelfPadding(
        float carpetLength,
        float combinedWidth,
        int count,
        float desiredPadding)
    {
        if (float.IsNaN(desiredPadding) || float.IsInfinity(desiredPadding))
            desiredPadding = 0.4f;
        if (count <= 1
            || float.IsNaN(carpetLength) || float.IsInfinity(carpetLength) || carpetLength <= 0.5f
            || float.IsNaN(combinedWidth) || float.IsInfinity(combinedWidth) || combinedWidth <= 0.1f)
        {
            return desiredPadding;
        }

        float rawMaxFit = (carpetLength - combinedWidth) / (count - 1);
        float maxFitPadding = rawMaxFit > 0f ? rawMaxFit : 0f;
        return desiredPadding > maxFitPadding ? maxFitPadding : desiredPadding;
    }

    /// <summary>
    /// B032 二段点选 _cardState 转移真值表：
    /// 守住不变量——凡存在可展示详情数据且当前未真实展示本卡 Tooltip 时，_cardState 必归零，绝不允许首点盲买。
    /// </summary>
    public static TwoStepTapReconcileResult EvaluateTwoStepTapReconcile(
        int currentCardState,
        bool hasTooltipData,
        bool isAlreadyDisplayed,
        bool isTransitionLocked = false)
    {
        if (isTransitionLocked)
        {
            // 转场锁死期间一律归零且不放行购买
            return new TwoStepTapReconcileResult(0, currentCardState != 0, false);
        }

        if (currentCardState == 0)
        {
            // 当前处于未选中态：保持 0，本次点击进入预览而非直接购买
            return new TwoStepTapReconcileResult(0, false, false);
        }

        if (!hasTooltipData)
        {
            // 无详情数据的卡（如纯占位或特例）：不强制篡改状态，允许按原状态放行
            return new TwoStepTapReconcileResult(currentCardState, false, true);
        }

        if (!isAlreadyDisplayed)
        {
            // 状态非 0 但 Tooltip 未真实展示：强制回退 0，阻断盲买
            return new TwoStepTapReconcileResult(0, true, false);
        }

        // 状态非 0 且详情已真实展示：放行确认购买
        return new TwoStepTapReconcileResult(currentCardState, false, true);
    }

    /// <summary>
    /// 指针移出或卡牌禁用时的二段点击状态复位真值表。
    /// </summary>
    public static TwoStepExitReconcileResult EvaluateTwoStepTapExitOrDisable(
        int currentCardState,
        bool forceReset,
        bool hoveredTooltipLocked,
        bool isAlreadyDisplayed)
    {
        if (currentCardState == 0)
            return new TwoStepExitReconcileResult(0, false);

        if (!forceReset && (hoveredTooltipLocked || isAlreadyDisplayed))
            return new TwoStepExitReconcileResult(currentCardState, false);

        return new TwoStepExitReconcileResult(0, true);
    }

    /// <summary>
    /// #1048 陈旧 _cardTooltipsBlocked 阻塞位安全释放真值表：
    /// 仅在非战斗（RunState & AppState 均非战斗）、非 PvP 匹配转场且当前确实被阻塞时允许自动解除。
    /// </summary>
    public static bool ShouldReleaseStuckCardTooltipsBlock(
        bool isCombatRunState,
        bool isCombatAppState,
        bool isSearchOpponentTransitioning,
        bool isCardTooltipsBlocked)
    {
        if (!isCardTooltipsBlocked) return false;
        if (isCombatRunState || isCombatAppState) return false;
        if (isSearchOpponentTransitioning) return false;
        return true;
    }

    /// <summary>
    /// B037 原版精确地毯门控真值表：
    /// 1. IsCarpetUnrolling 全状态通用阻塞；
    /// 2. DoesOpponentHaveCarpet && !IsOpponentCarpetActive 仅在非 PVP 的 Combat/Encounter/Loot 生效。
    /// </summary>
    public static bool EvaluateOpponentCarpetBlockingReveal(
        bool isCarpetUnrolling,
        bool isPvpCombatAppState,
        bool isCombatOrEncounterOrLootRunState,
        bool doesOpponentHaveCarpet,
        bool isOpponentCarpetActive)
    {
        if (isCarpetUnrolling) return true;
        if (isPvpCombatAppState) return false;
        return isCombatOrEncounterOrLootRunState && doesOpponentHaveCarpet && !isOpponentCarpetActive;
    }

    /// <summary>
    /// 客户端呈现/过场/地毯/翻牌总忙态布尔合成公式。
    /// </summary>
    public static bool EvaluatePresentationBusy(
        bool isSceneTransitioning,
        bool isNewDayTransitioning,
        bool isSimHandlersProcessing,
        bool isEncounterPickerExiting,
        bool isTransitionInOrOutProcessing,
        bool isBoardAlive,
        bool isBoardCoreMutationBusy,
        bool isCarpetUnrolling,
        bool requireOpponentCarpetReady,
        bool isOpponentCarpetBlocking,
        bool requireRevealQueueIdle,
        bool isRevealQueueBusy)
    {
        if (isSceneTransitioning) return true;
        if (isNewDayTransitioning) return true;
        if (isSimHandlersProcessing) return true;
        if (isEncounterPickerExiting) return true;
        if (isTransitionInOrOutProcessing) return true;
        if (!isBoardAlive) return true;
        if (isBoardCoreMutationBusy) return true;
        if (isCarpetUnrolling) return true;
        if (requireOpponentCarpetReady && isOpponentCarpetBlocking) return true;
        if (requireRevealQueueIdle && isRevealQueueBusy) return true;
        return false;
    }

    /// <summary>
    /// B031-A 货架禁退与忙态布尔合成公式：
    /// 显式声明 CanExit == false 或当前呈现管线仍忙时，禁止退出当前货架/事件。
    /// </summary>
    public static bool EvaluateExitBlocked(
        bool hasSelectionContextRules,
        bool selectionContextCanExit,
        bool isPresentationBusy)
    {
        if (isPresentationBusy) return true;
        return hasSelectionContextRules && !selectionContextCanExit;
    }

    /// <summary>
    /// 战后结算四按钮（Replay / Recap / Back / Continue）放行真值表（对应 P1-02 / #887-#891）：
    /// - ReplayState.SpawnCombatCards 异步重生未落地或场景/新日转场期间，四按钮一律锁死，杜绝提前退场叠卡；
    /// - 已经发出退场请求（exitRequested）后，禁止再次点击 Replay/Recap/Continue；
    /// - 战后数据面板（Recap）打开期间，优先放行 Back（返回复盘界面），收口 Replay/Continue 防误触穿透。
    /// </summary>
    public static PostCombatButtonsDecision EvaluatePostCombatButtons(
        bool isInReplayState,
        bool isReplaySpawningCombatCards,
        bool isReplayExitRequested,
        bool isSceneOrDayTransitioning,
        bool isRecapPanelOpen)
    {
        if (!isInReplayState || isReplaySpawningCombatCards || isSceneOrDayTransitioning)
            return new PostCombatButtonsDecision(false, false, false, false);

        if (isReplayExitRequested)
            return new PostCombatButtonsDecision(false, false, false, false);

        if (isRecapPanelOpen)
            return new PostCombatButtonsDecision(false, false, true, false);

        return new PostCombatButtonsDecision(true, true, false, true);
    }
}
