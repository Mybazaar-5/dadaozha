using BazaarLauncher.Core;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Layer 3 客户端生命周期纯真值表毫秒级回归测试（零 Unity 依赖）：
/// 锁死二段点击 _cardState 复位矩阵、战后结算四按钮放行矩阵、地毯自适应间距公式、
/// 以及转场忙态 / CanExit 禁退 / 遭遇地毯门控与陈旧 Tooltip 阻塞释放逻辑。
/// </summary>
public sealed class ClientLifecycleDecisionMathTests
{
    [Theory]
    // currentState, hasTooltipData, isAlreadyDisplayed, isTransitionLocked -> expectedNext, expectedReset, expectedAllowPurchase
    [InlineData(0, true, false, false, 0, false, false)]   // 首点未选中态：保持 0，先弹预览
    [InlineData(0, true, true, false, 0, false, false)]    // 状态 0 即使悬浮已展示：也不盲买
    [InlineData(1, true, false, false, 0, true, false)]    // 经典 B032：状态=1 但详情未展示 -> 强制归零阻断盲买
    [InlineData(2, true, false, false, 0, true, false)]    // 异常高状态且详情未展示 -> 强制归零
    [InlineData(1, true, true, false, 1, false, true)]     // 正常二段确认：状态=1 且详情真实展示 -> 放行购买
    [InlineData(1, false, false, false, 1, false, true)]   // 无详情数据的特例卡 -> 保持原态放行
    [InlineData(1, true, true, true, 0, true, false)]      // 转场锁死期间 -> 强制归零且禁止购买
    [InlineData(0, true, true, true, 0, false, false)]     // 转场锁死期间且原为 0 -> 保持 0 且禁止购买
    public void TwoStepTapReconcile_TruthTable_MatchesContract(
        int currentState,
        bool hasTooltipData,
        bool isAlreadyDisplayed,
        bool isTransitionLocked,
        int expectedNext,
        bool expectedReset,
        bool expectedAllowPurchase)
    {
        var r = ClientLifecycleDecisionMath.EvaluateTwoStepTapReconcile(
            currentState, hasTooltipData, isAlreadyDisplayed, isTransitionLocked);

        Assert.Equal(expectedNext, r.NextCardState);
        Assert.Equal(expectedReset, r.ShouldResetToPreview);
        Assert.Equal(expectedAllowPurchase, r.AllowProceedPurchase);
    }

    [Theory]
    // currentState, forceReset, hoveredTooltipLocked, isAlreadyDisplayed -> expectedNext, expectedReset
    [InlineData(0, false, false, false, 0, false)]
    [InlineData(0, true, false, false, 0, false)]
    [InlineData(1, false, true, false, 1, false)]  // 悬浮锁定时不复位
    [InlineData(1, false, false, true, 1, false)]  // 详情仍在展示时不复位
    [InlineData(1, false, false, false, 0, true)]  // 移出且未锁定/未展示 -> 复位 0
    [InlineData(1, true, true, true, 0, true)]     // forceReset 一律强制归零
    public void TwoStepTapExitOrDisable_TruthTable_MatchesContract(
        int currentState,
        bool forceReset,
        bool hoveredTooltipLocked,
        bool isAlreadyDisplayed,
        int expectedNext,
        bool expectedReset)
    {
        var r = ClientLifecycleDecisionMath.EvaluateTwoStepTapExitOrDisable(
            currentState, forceReset, hoveredTooltipLocked, isAlreadyDisplayed);

        Assert.Equal(expectedNext, r.NextCardState);
        Assert.Equal(expectedReset, r.ShouldReset);
    }

    [Theory]
    // inReplay, spawningCards, exitRequested, transitioning, recapOpen -> replay, recap, back, continue
    [InlineData(false, false, false, false, false, false, false, false, false)] // 非 ReplayState 全禁
    [InlineData(true, true, false, false, false, false, false, false, false)]   // #887-#891 SpawnCombatCards 异步未落地 -> 全禁防叠卡
    [InlineData(true, false, false, true, false, false, false, false, false)]   // 场景/新日转场中 -> 全禁
    [InlineData(true, false, true, false, false, false, false, false, false)]   // 已点退出防二次连点 -> 全禁
    [InlineData(true, false, false, false, true, false, false, true, false)]    // Recap 面板打开 -> 仅放行 Back
    [InlineData(true, false, false, false, false, true, true, false, true)]     // 稳态 Replay 主界面 -> 放行 Replay/Recap/Continue
    public void PostCombatButtons_TruthTable_MatchesContract(
        bool isInReplayState,
        bool isReplaySpawningCombatCards,
        bool isReplayExitRequested,
        bool isSceneOrDayTransitioning,
        bool isRecapPanelOpen,
        bool expReplay,
        bool expRecap,
        bool expBack,
        bool expContinue)
    {
        var d = ClientLifecycleDecisionMath.EvaluatePostCombatButtons(
            isInReplayState,
            isReplaySpawningCombatCards,
            isReplayExitRequested,
            isSceneOrDayTransitioning,
            isRecapPanelOpen);

        Assert.Equal(expReplay, d.AllowReplay);
        Assert.Equal(expRecap, d.AllowRecap);
        Assert.Equal(expBack, d.AllowBack);
        Assert.Equal(expContinue, d.AllowContinue);
    }

    [Theory]
    [InlineData(16.4f, 10.0f, 3, 0.5f, 0.5f)]        // 宽裕地毯：保持 desiredPadding
    [InlineData(12.0f, 11.0f, 5, 0.5f, 0.25f)]       // 紧凑压缩：(12 - 11) / 4 = 0.25 < 0.5
    [InlineData(10.0f, 12.0f, 4, 0.5f, 0.0f)]        // 超宽卡牌：间距兜底为 0，绝不为负
    [InlineData(16.4f, 4.0f, 1, 0.6f, 0.6f)]         // 单卡无需压缩
    [InlineData(0.2f, 4.0f, 4, 0.5f, 0.5f)]          // 异常地毯宽度兜底返回 desired
    [InlineData(16.4f, 10.0f, 3, float.NaN, 0.4f)]   // NaN desiredPadding 自动回退 0.4
    public void CarpetFittedShelfPadding_Formula_MatchesContract(
        float carpetLength,
        float combinedWidth,
        int count,
        float desiredPadding,
        float expected)
    {
        float actual = ClientLifecycleDecisionMath.ComputeCarpetFittedShelfPadding(
            carpetLength, combinedWidth, count, desiredPadding);
        Assert.Equal(expected, actual, precision: 4);
    }

    [Theory]
    // isUnrolling, isPvpApp, isTargetRun, hasCarpet, carpetActive -> expectedBlocking
    [InlineData(true, true, false, false, false, true)]   // 地毯正在展开：全状态必拦
    [InlineData(false, true, true, true, false, false)]   // B037：PVPCombatState 用 mirroredPlayerCarpet，绝不误拦
    [InlineData(false, false, true, true, false, true)]   // 非 PVP 的 Combat/Encounter/Loot 地毯未激活 -> 拦截
    [InlineData(false, false, true, true, true, false)]   // 地毯已激活 -> 放行
    [InlineData(false, false, false, true, false, false)] // Choice/LevelUp 等非遭遇态 -> 不误拦
    public void OpponentCarpetBlockingReveal_TruthTable_MatchesContract(
        bool isCarpetUnrolling,
        bool isPvpCombatAppState,
        bool isCombatOrEncounterOrLootRunState,
        bool doesOpponentHaveCarpet,
        bool isOpponentCarpetActive,
        bool expectedBlocking)
    {
        bool actual = ClientLifecycleDecisionMath.EvaluateOpponentCarpetBlockingReveal(
            isCarpetUnrolling,
            isPvpCombatAppState,
            isCombatOrEncounterOrLootRunState,
            doesOpponentHaveCarpet,
            isOpponentCarpetActive);
        Assert.Equal(expectedBlocking, actual);
    }

    [Theory]
    // isCombatRun, isCombatApp, isSearchTransition, isBlocked -> expectedRelease
    [InlineData(false, false, false, true, true)]   // 非战斗稳态残留阻塞 -> 释放
    [InlineData(false, false, false, false, false)] // 本来没阻塞 -> 无需操作
    [InlineData(true, false, false, true, false)]   // Combat RunState -> 禁止释放
    [InlineData(false, true, false, true, false)]   // Combat AppState -> 禁止释放
    [InlineData(false, false, true, true, false)]   // PvP 匹配过场中 -> 禁止释放
    public void StuckCardTooltipsBlockRelease_TruthTable_MatchesContract(
        bool isCombatRunState,
        bool isCombatAppState,
        bool isSearchOpponentTransitioning,
        bool isCardTooltipsBlocked,
        bool expectedRelease)
    {
        bool actual = ClientLifecycleDecisionMath.ShouldReleaseStuckCardTooltipsBlock(
            isCombatRunState, isCombatAppState, isSearchOpponentTransitioning, isCardTooltipsBlocked);
        Assert.Equal(expectedRelease, actual);
    }

    [Fact]
    public void PresentationBusy_And_ExitBlocked_CompositeGates_WorkAsExpected()
    {
        // 全空闲态 -> 不忙
        Assert.False(ClientLifecycleDecisionMath.EvaluatePresentationBusy(
            false, false, false, false, false,
            isBoardAlive: true,
            isBoardCoreMutationBusy: false,
            isCarpetUnrolling: false,
            requireOpponentCarpetReady: true,
            isOpponentCarpetBlocking: false,
            requireRevealQueueIdle: true,
            isRevealQueueBusy: false));

        // 可选地毯检查关闭时，即使地毯未就绪也不判忙
        Assert.False(ClientLifecycleDecisionMath.EvaluatePresentationBusy(
            false, false, false, false, false,
            isBoardAlive: true,
            isBoardCoreMutationBusy: false,
            isCarpetUnrolling: false,
            requireOpponentCarpetReady: false,
            isOpponentCarpetBlocking: true,
            requireRevealQueueIdle: false,
            isRevealQueueBusy: true));

        // 任一核心忙态触发即判忙
        Assert.True(ClientLifecycleDecisionMath.EvaluatePresentationBusy(
            false, true, false, false, false,
            true, false, false, false, false, false, false));

        // B031-A 禁退合成
        Assert.True(ClientLifecycleDecisionMath.EvaluateExitBlocked(hasSelectionContextRules: true, selectionContextCanExit: false, isPresentationBusy: false));
        Assert.True(ClientLifecycleDecisionMath.EvaluateExitBlocked(hasSelectionContextRules: true, selectionContextCanExit: true, isPresentationBusy: true));
        Assert.False(ClientLifecycleDecisionMath.EvaluateExitBlocked(hasSelectionContextRules: true, selectionContextCanExit: true, isPresentationBusy: false));
        Assert.False(ClientLifecycleDecisionMath.EvaluateExitBlocked(hasSelectionContextRules: false, selectionContextCanExit: false, isPresentationBusy: false));
    }
}
