using System.Text.Json;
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

    [Theory]
    // requestedIndex, actualSiblingIndex, parentChildCount -> expectedSafeIndex
    [InlineData(0, 0, 5, 0)]     // 正常首元素
    [InlineData(3, 3, 5, 3)]     // 正常区间内
    [InlineData(12, 1, 2, 1)]    // 经典诊断包 7x 崩溃：numElementsCulledAbove>0 时越界，必须回退真实 siblingIndex=1
    [InlineData(12, 0, 1, 0)]    // 仅 1 子节点时越界回退 0
    [InlineData(-1, 2, 4, 2)]    // 负数索引回退真实 siblingIndex
    [InlineData(5, 5, 0, -1)]    // 空父容器返回 -1 跳过导航
    [InlineData(8, -1, 3, -1)]   // 双越界安全跳过
    public void PooledScrollRect_ResolveSafeSiblingIndex_TruthTable_MatchesContract(
        int requestedIndex,
        int actualSiblingIndex,
        int parentChildCount,
        int expected)
    {
        int actual = ClientLifecycleDecisionMath.ResolveSafePooledSiblingIndex(
            requestedIndex, actualSiblingIndex, parentChildCount);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void CombatSpeedSlowMo_StepsNormalizationLabelAndFinalFrames_MatchesContract()
    {
        // 循环步进：0.5× → 1× → 2× → 3× → 4× → 5× → 0.5×
        Assert.Equal(1f, ClientLifecycleDecisionMath.GetNextCombatSpeedStep(0.5f));
        Assert.Equal(2f, ClientLifecycleDecisionMath.GetNextCombatSpeedStep(1f));
        Assert.Equal(3f, ClientLifecycleDecisionMath.GetNextCombatSpeedStep(2f));
        Assert.Equal(4f, ClientLifecycleDecisionMath.GetNextCombatSpeedStep(3f));
        Assert.Equal(5f, ClientLifecycleDecisionMath.GetNextCombatSpeedStep(4f));
        Assert.Equal(0.5f, ClientLifecycleDecisionMath.GetNextCombatSpeedStep(5f));

        // 归一化与格式化标签
        Assert.Equal(0f, ClientLifecycleDecisionMath.NormalizeCombatSpeed(0f));
        Assert.Equal(0.5f, ClientLifecycleDecisionMath.NormalizeCombatSpeed(0.5f));
        Assert.Equal(0.5f, ClientLifecycleDecisionMath.NormalizeCombatSpeed(0.3f));
        Assert.Equal(5f, ClientLifecycleDecisionMath.NormalizeCombatSpeed(9f));
        Assert.Equal("0.5×", ClientLifecycleDecisionMath.FormatCombatSpeedLabel(0.5f));
        Assert.Equal("1×", ClientLifecycleDecisionMath.FormatCombatSpeedLabel(1f));
        Assert.Equal("3×", ClientLifecycleDecisionMath.FormatCombatSpeedLabel(3f));
        Assert.Equal("5×", ClientLifecycleDecisionMath.FormatCombatSpeedLabel(5f));

        // 末 40 帧裁决：0.5× 慢放必须保持 0.5×；2×/3× 降回 1×；5× 极速保持 5×
        Assert.Equal(0.5f, ClientLifecycleDecisionMath.ResolveFinalFramesCombatSpeed(incomingSpeed: 1f, activeManualOrOverrideSpeed: 0.5f));
        Assert.Equal(1f, ClientLifecycleDecisionMath.ResolveFinalFramesCombatSpeed(incomingSpeed: 3f, activeManualOrOverrideSpeed: 3f));
        Assert.Equal(5f, ClientLifecycleDecisionMath.ResolveFinalFramesCombatSpeed(incomingSpeed: 1f, activeManualOrOverrideSpeed: 5f));

        // A-4 读条动态外推窗口：0.5× (100ms/帧) 必须自动放宽等待与外推窗口，1× 保持原有下限
        var wHalf = ClientLifecycleDecisionMath.ComputeSmoothCooldownLeadWindowSec(0.5f);
        var wOne = ClientLifecycleDecisionMath.ComputeSmoothCooldownLeadWindowSec(1f);
        Assert.True(wHalf.MaxSampleWaitSec >= 0.21f, "0.5× 下帧间隔 100ms，最大采样等待窗口须 >= 0.21s");
        Assert.True(wHalf.MaxLeadSec >= 0.12f, "0.5× 下最大外推窗口须 >= 0.12s");
        Assert.Equal(0.12f, wOne.MaxSampleWaitSec, precision: 3);
        Assert.Equal(0.065f, wOne.MaxLeadSec, precision: 3);
    }

    [Theory]
    // featureEnabled, storageOpen, storageMoving, anyTooltipVisibleOrLocked, modalBlocked, monsterCount -> expectedShow
    [InlineData(true, false, false, false, false, 3, true)]   // 正常野怪三选一，无详情遮挡 -> 显示
    [InlineData(true, false, false, true, false, 3, false)]   // 任意物品/怪物详情悬浮或锁定打开 -> 立即隐藏防遮挡
    [InlineData(true, true, false, false, false, 3, false)]   // 开背包 -> 隐藏
    [InlineData(true, false, true, false, false, 3, false)]   // 背包动画中 -> 隐藏
    [InlineData(true, false, false, false, true, 3, false)]   // 模态弹窗/设置/新日 -> 隐藏
    [InlineData(false, false, false, false, false, 3, false)] // 开关关闭 -> 隐藏
    [InlineData(true, false, false, false, false, 0, false)]  // 无野怪数据 -> 隐藏
    public void MonsterWinRateBadges_AntiOcclusion_TruthTable_MatchesContract(
        bool featureEnabled,
        bool storageOpen,
        bool storageMoving,
        bool anyTooltipVisibleOrLocked,
        bool modalBlocked,
        int monsterCount,
        bool expectedShow)
    {
        bool actual = ClientLifecycleDecisionMath.ShouldShowMonsterWinRateBadges(
            featureEnabled,
            storageOpen,
            storageMoving,
            anyTooltipVisibleOrLocked,
            modalBlocked,
            monsterCount);
        Assert.Equal(expectedShow, actual);
    }

    [Theory]
    // hasLeftSocketId, hasOwner -> expectedEligible
    [InlineData(false, false, true)]  // 无槽且无归属（货架/商店/事件/战利品）-> 允许排版
    [InlineData(false, true, false)]  // #21/#23 纵深防线：玩家/对手已归属卡即便短时失槽也绝不扫入上方货架
    [InlineData(true, false, false)]  // 已占槽卡 -> 禁止扫入上方货架
    [InlineData(true, true, false)]   // 正常手牌/背包卡 -> 禁止扫入上方货架
    public void IsEligibleChoiceLayoutCard_RejectsOwnedOrSocketedCards(
        bool hasLeftSocketId,
        bool hasOwner,
        bool expectedEligible)
    {
        Assert.Equal(expectedEligible, ClientLifecycleDecisionMath.IsEligibleChoiceLayoutCard(hasLeftSocketId, hasOwner));
    }

    [Theory]
    // boardReady, portraitVisible, pvpHiding, barVisible -> expectedForceReveal
    [InlineData(true, true, false, false, true)]   // #2651-B L2 重进后头像已落位但经验条隐形 -> 强制补刷显形
    [InlineData(true, true, false, true, false)]   // 经验条已可见 -> 无需重复操作
    [InlineData(true, true, true, false, false)]   // PVP 铺地毯隐藏期 -> 尊重原版隐藏
    [InlineData(true, false, false, false, false)] // 头像尚未落位 -> 等待落位事件
    [InlineData(false, true, false, false, false)] // 棋盘未就绪 -> 暂不干预
    public void ShouldForceRevealPlayerExperienceBar_TruthTable_MatchesContract(
        bool boardReady,
        bool portraitVisible,
        bool pvpHiding,
        bool barVisible,
        bool expectedForceReveal)
    {
        Assert.Equal(
            expectedForceReveal,
            ClientLifecycleDecisionMath.ShouldForceRevealPlayerExperienceBar(boardReady, portraitVisible, pvpHiding, barVisible));
    }

    [Theory]
    [InlineData("Skin_VAN_01a", true)]
    [InlineData("Skin_VAN_01_A", true)]
    [InlineData("Skin_VAN_01-a", true)]
    [InlineData("Skin_VAN_02_B", false)]   // #43 修复：带下划线变体字母绝不可误判为默认皮
    [InlineData("Skin_VAN_02b", false)]
    [InlineData("Skin_VAN_02_A", false)]
    [InlineData("Skin_PYG_01_B", false)]
    [InlineData("Vanessa_Default_Portrait", true)]
    public void IsDefaultHeroSkinAssetName_HandlesSeparatorVariantLetters(string assetName, bool expectedDefault)
    {
        Assert.Equal(expectedDefault, ClientLifecycleDecisionMath.IsDefaultHeroSkinAssetName(assetName));
    }

    [Theory]
    [InlineData("Skin_VAN_01_A", "Vanessa")]
    [InlineData("Portrait_PYG_02_B", "Pygmalien")]
    [InlineData("Hero_DOO_01a", "Dooley")]
    [InlineData("Skin_MAK_01_A", "Mak")]
    [InlineData("Skin_STE_01_A", "Stelle")]
    [InlineData("Skin_JUL_01_A", "Jules")]
    [InlineData("Skin_KAR_01_A", "Karnok")]
    [InlineData("MakeSomethingNeutral", "")] // 不误把包含 make 的词判成 Mak
    public void MatchKnownHeroNameInText_SupportsOfficialShortPrefixes(string rawText, string expectedHero)
    {
        Assert.Equal(expectedHero, ClientLifecycleDecisionMath.MatchKnownHeroNameInText(rawText));
    }

    [Theory]
    [InlineData(" Version: 1.0.13122-ptr-windows-x64-84d93d55 ", "16.7", " Version: 16.7 ")]
    [InlineData(" Version: 1.0.13122-ptr-windows-x64-84d93d55 | BPP 6.5.1.prod | LKI 1.0.23 ", "16.7", " Version: 16.7 | BPP 6.5.1.prod | LKI 1.0.23 ")]
    [InlineData("Version: 1.0.13122-ptr-windows-x64-84d93d55|BPP 6.5.1", "v16.7+abc123", " Version: 16.7 |BPP 6.5.1 ")]
    [InlineData("", "16.7", " Version: 16.7 ")]
    [InlineData(null, "16.7", " Version: 16.7 ")]
    public void FormatUnifiedPcVersionWatermark_UnifiesLongPtrStringAndPreservesThirdPartySuffix(
        string? currentLabelText,
        string pluginVersion,
        string expected)
    {
        Assert.Equal(expected, ClientLifecycleDecisionMath.FormatUnifiedPcVersionWatermark(currentLabelText ?? string.Empty, pluginVersion));
    }

    [Theory]
    // hasPendingXp, isQueued, stuckElapsedSec, maxBlockSec -> expectedBlock, expectedAutoSync
    [InlineData(false, false, 0.0, 2.5, false, false)]          // 无待结算经验 -> 不拦也不需要同步
    [InlineData(false, true, 0.5, 2.5, false, false)]           // 无待结算经验即使序列在队列 -> 不拦也不需要同步
    [InlineData(true, true, 0.0, 2.5, true, false)]             // 正常刚起播经验动画 (0s) -> 短时拦截开包，不抢跑自愈
    [InlineData(true, true, 1.25, 2.5, true, false)]            // 正常播放中途 (1.25s < 2.5s) -> 拦截开包，不自愈
    [InlineData(true, true, 2.499, 2.5, true, false)]           // 紧贴上限前 (2.499s < 2.5s) -> 仍拦截
    [InlineData(true, true, 2.5, 2.5, false, true)]             // 到达超时边界 (2.5s >= 2.5s) -> 放行开包并立即自动对齐
    [InlineData(true, true, 5.0, 2.5, false, true)]             // 严重超时 (5.0s >= 2.5s) -> 放行开包并立即自动对齐
    [InlineData(true, false, 0.0, 2.5, false, true)]            // BUG-SUR7 经典孤儿脏 s_currentXP（队列无经验节点）-> 0s 即放行并自动对齐
    [InlineData(true, false, 1.0, 2.5, false, true)]            // 孤儿脏 s_currentXP（队列无经验节点）-> 放行并自动对齐
    [InlineData(true, false, -1.0, 2.5, false, true)]           // 孤儿脏 s_currentXP 即使时钟负值 -> 依然放行并自动对齐
    [InlineData(true, true, -0.1, 2.5, false, false)]           // 队列中但 elapsed<0 异常时钟 -> 保守不拦截、不误触发超时
    [InlineData(true, true, double.NaN, 2.5, false, false)]     // NaN elapsed -> 不拦截不自愈
    [InlineData(true, true, double.PositiveInfinity, 2.5, false, false)] // +Inf elapsed -> 不拦截不自愈
    [InlineData(true, true, 0.0, 0.0, false, true)]             // maxBlockSec<=0 -> 不阻塞，立即允许对齐
    [InlineData(true, true, 0.5, -1.0, false, true)]            // 负 maxBlockSec -> 不阻塞，立即允许对齐
    [InlineData(true, true, 0.5, 1.0, true, false)]             // 自定义较短阈值未超 -> 拦截
    [InlineData(true, true, 1.0, 1.0, false, true)]             // 自定义较短阈值刚好到达 -> 放行并自动对齐
    public void PendingExperienceStorageGuard_And_AutoSync_TruthTable_MatchesContract(
        bool hasPendingXp,
        bool isExpModelQueuedInSequenceProcessor,
        double stuckElapsedSec,
        double maxBlockSec,
        bool expectedBlock,
        bool expectedAutoSync)
    {
        bool actualBlock = ClientLifecycleDecisionMath.ShouldBlockOpeningStorageForPendingExperience(
            hasPendingXp,
            isExpModelQueuedInSequenceProcessor,
            stuckElapsedSec,
            maxBlockSec);
        bool actualAutoSync = ClientLifecycleDecisionMath.ShouldAutoSyncStaleExperienceBar(
            hasPendingXp,
            isExpModelQueuedInSequenceProcessor,
            stuckElapsedSec,
            maxBlockSec);

        Assert.Equal(expectedBlock, actualBlock);
        Assert.Equal(expectedAutoSync, actualAutoSync);
    }

    [Theory]
    // isNewDayActive, hasPendingDayChanged, hasPreNewDayBlocker, elapsedSec, maxBlockSec, maxOrphanSec -> expectedBypass
    [InlineData(true, true, true, 10.0, 2.2, 4.5, false)]                     // 真正正在播放 NewDay 过场动画 -> 绝不绕过
    [InlineData(true, true, false, 10.0, 2.2, 4.5, false)]                    // 真正正在播放 NewDay 过场动画 -> 绝不绕过
    [InlineData(false, false, true, 10.0, 2.2, 4.5, false)]                   // 无待跨天标志 -> 不触发绕过
    [InlineData(false, false, false, 10.0, 2.2, 4.5, false)]                  // 无待跨天标志 -> 不触发绕过
    [InlineData(false, true, true, -0.1, 2.2, 4.5, false)]                    // 异常负耗时 -> 保守不绕过
    [InlineData(false, true, true, double.NaN, 2.2, 4.5, false)]              // NaN 耗时 -> 保守不绕过
    [InlineData(false, true, true, double.PositiveInfinity, 2.2, 4.5, false)] // +Inf 耗时 -> 保守不绕过
    [InlineData(false, true, true, 0.0, 2.2, 4.5, false)]                     // 存在前置阻塞但刚起算 (0s < 2.2s) -> 暂不绕过
    [InlineData(false, true, true, 2.199, 2.2, 4.5, false)]                   // 存在前置阻塞紧贴阈值前 (2.199s < 2.2s) -> 暂不绕过
    [InlineData(false, true, true, 2.2, 2.2, 4.5, true)]                      // B145 死人开关触发 (2.2s >= 2.2s) -> 放行脱困
    [InlineData(false, true, true, 5.0, 2.2, 4.5, true)]                      // 严重互锁超时 -> 放行脱困
    [InlineData(false, true, true, 1.49, 1.5, 4.5, false)]                    // 自定义阻塞阈值未达 -> 不绕过
    [InlineData(false, true, true, 1.5, 1.5, 4.5, true)]                      // 自定义阻塞阈值到达 -> 放行
    [InlineData(false, true, true, 2.19, 0.0, 4.5, false)]                    // 非法 maxBlockSec<=0 回退 2.2s，未达 -> 不绕过
    [InlineData(false, true, true, 2.2, -1.0, 4.5, true)]                     // 非法 maxBlockSec<=0 回退 2.2s，到达 -> 放行
    [InlineData(false, true, true, 2.2, double.NaN, 4.5, true)]               // NaN maxBlockSec 回退 2.2s -> 放行
    [InlineData(false, true, false, 2.5, 2.2, 4.5, false)]                    // 无前置阻塞（如 LevelUp 消费期 2.5s < 4.5s）-> 不抢跑绕过
    [InlineData(false, true, false, 4.499, 2.2, 4.5, false)]                  // 无前置阻塞紧贴孤儿阈值前 (4.499s < 4.5s) -> 不绕过
    [InlineData(false, true, false, 4.5, 2.2, 4.5, true)]                     // 孤儿 HasPendingDayChanged 达 4.5s -> 死人开关放行
    [InlineData(false, true, false, 8.0, 2.2, 4.5, true)]                     // 孤儿严重滞留 -> 放行
    [InlineData(false, true, false, 2.99, 2.2, 3.0, false)]                   // 自定义孤儿阈值未达 -> 不绕过
    [InlineData(false, true, false, 3.0, 2.2, 3.0, true)]                     // 自定义孤儿阈值到达 -> 放行
    [InlineData(false, true, false, 4.49, 2.2, 0.0, false)]                   // 非法 maxOrphanSec<=0 回退 4.5s，未达 -> 不绕过
    [InlineData(false, true, false, 4.5, 2.2, -2.0, true)]                    // 非法 maxOrphanSec<=0 回退 4.5s，到达 -> 放行
    [InlineData(false, true, false, 4.5, 2.2, double.NaN, true)]              // NaN maxOrphanSec 回退 4.5s -> 放行
    public void PendingDayChangedDeadmanGate_TruthTable_MatchesContract(
        bool isNewDayActive,
        bool hasPendingDayChanged,
        bool hasPreNewDayBlocker,
        double pendingWithoutActiveElapsedSec,
        double maxPendingBlockSec,
        double maxOrphanPendingSec,
        bool expectedBypass)
    {
        bool actual = ClientLifecycleDecisionMath.ShouldBypassStuckPendingDayChangedGate(
            isNewDayActive,
            hasPendingDayChanged,
            hasPreNewDayBlocker,
            pendingWithoutActiveElapsedSec,
            maxPendingBlockSec,
            maxOrphanPendingSec);

        Assert.Equal(expectedBypass, actual);
    }

    [Theory]
    // 空名 / 空白名一律 false
    [InlineData(null, false, false, false)]
    [InlineData("", false, false, false)]
    [InlineData("   ", false, false, false)]
    [InlineData("", true, false, false)]
    [InlineData(null, true, true, false)]
    // S/M/L Item 原版 Asset/FX 全部 8 组内建直接子容器（无 Poolable 且非 (Clone)）-> 一律 false
    [InlineData("Pickup", false, false, false)]
    [InlineData("pickup", false, true, false)]
    [InlineData("Land", false, false, false)]
    [InlineData("Timer", false, false, false)]
    [InlineData("TIMER", false, true, false)]
    [InlineData("HighlightVFX", false, false, false)]
    [InlineData("highlightvfx", false, true, false)]
    [InlineData("Hints", false, false, false)]
    [InlineData("Targeted", false, false, false)]
    [InlineData("Destroy", false, false, false)]
    [InlineData("Activation", false, false, false)]
    // 与 Android 100% 同构：无 (Clone) 的原版内建容器即便意外挂有 Poolable 亦硬豁免 -> 一律 false
    [InlineData("Timer", true, false, false)]
    [InlineData("Pickup", true, false, false)]
    [InlineData("HighlightVFX", true, false, false)]
    // 冷却走条 / 加速 / 减速 / 冰冻内建内部节点（无 Poolable 且非 (Clone)）-> 一律 false
    [InlineData("SmallCooldown_1", false, false, false)]
    [InlineData("MediumCooldown_1", false, false, false)]
    [InlineData("LargeCooldown_1", false, false, false)]
    [InlineData("FX_Small_CooldownGreen_01", false, false, false)]
    [InlineData("FX_Medium_CooldownGreen_01", false, false, false)]
    [InlineData("FX_Large_CooldownGreen_01", false, true, false)]
    [InlineData("FX_Medium_CooldownReset_01", false, false, false)]
    [InlineData("FX_Haste_Parent", false, false, false)]
    [InlineData("FX_Slow_Parent", false, false, false)]
    [InlineData("FX_Freeze_Parent", false, false, false)]
    [InlineData("heatedFXGO", false, false, false)]
    [InlineData("chilledFXGO", false, false, false)]
    [InlineData("destroyEffect", false, false, false)]
    // Skill ParentToken VFXRoot(FX) 7 组原生内建节点（无 Poolable 且非 (Clone)）-> 一律 false
    [InlineData("PickerRay", false, false, false)]
    [InlineData("Hint", false, false, false)]
    [InlineData("FX_SkillSellect_01", false, false, false)]
    [InlineData("FX_SkillMouse_01", false, false, false)]
    [InlineData("FX_SkillSpawn_01", false, false, false)]
    [InlineData("SkillOnClickFX", false, false, false)]
    [InlineData("SkillMouseIdle", false, false, false)]
    // 非动态（无 Poolable 且非 (Clone)）即使名含 Upgrade/Tier 也绝不误判为动态特效 -> false
    [InlineData("UpgradeAnchor", false, false, false)]
    [InlineData("TierFrameRoot", false, true, false)]
    // 动态实例化 (Clone) / Poolable 特效节点（onlyUpgradeOrTiered == false: Cleanup / OnDestroy / Reset）-> 全部 true
    [InlineData("FX_Medium_CardUpgrade_01(Clone)", false, false, true)]
    [InlineData("FX_Medium_CardUpgrade_01(Clone)", true, false, true)]
    [InlineData("FX_Medium_CardUpgrade_01(clone)", false, false, true)]
    [InlineData("FX_Fusion(Clone)", false, false, true)]
    [InlineData("FX_Enchant(Clone)", false, false, true)]
    [InlineData("FX_Enchant_Fiery_01(Clone)", true, false, true)]
    [InlineData("FX_CardReveal_Gold(Clone)", false, false, true)]
    [InlineData("FX_TierUpgrade_Diamond(Clone)", false, false, true)]
    [InlineData("FX_Impact_01(Clone)", false, false, true)]
    [InlineData("FX_Custom_Poolable_Vfx", true, false, true)]
    // 定向清扫（onlyUpgradeOrTiered == true: StopAllVFXAssetsPostfix）：仅放行 Upgrade/Fusion/Enchant/Reveal/Tier 动态节点
    [InlineData("FX_Medium_CardUpgrade_01(Clone)", false, true, true)]
    [InlineData("FX_Medium_CardUpgrade_01", true, true, true)]
    [InlineData("FX_Fusion(Clone)", false, true, true)]
    [InlineData("FX_Enchant(Clone)", false, true, true)]
    [InlineData("FX_CardReveal_Gold(Clone)", false, true, true)]
    [InlineData("FX_Tier_Prismatic(Clone)", true, true, true)]
    [InlineData("FX_Impact_01(Clone)", false, true, false)]
    [InlineData("FX_Custom_Poolable_Vfx", true, true, false)]
    public void DynamicCardVfxRootDirectChild_TruthTable_ProtectsVanillaBuiltinsAndMatchesDynamicClones(
        string? childName,
        bool hasPoolableComponent,
        bool onlyUpgradeOrTiered,
        bool expected)
    {
        bool actual = ClientLifecycleDecisionMath.IsDynamicCardVfxRootDirectChild(
            childName,
            hasPoolableComponent,
            onlyUpgradeOrTiered);

        Assert.Equal(expected, actual);
    }

    [Theory]
    // alive, playing, hidden, jumpToEnd, curTime, endLoopTime, skipReveal, reqSpeed, oocSpeed, minFloor, oocScale -> expImmediate, expSpeed
    [InlineData(false, true, false, true, 1.0, 2.5, false, 3.0, 1, 4.0, 2.5, true, 0.0)]       // Director 已失效 -> 0ms 即时收尾
    [InlineData(true, false, false, true, 1.0, 2.5, false, 3.0, 1, 4.0, 2.5, true, 0.0)]       // Director 未在播放 -> 0ms 即时收尾（防 HideVFX 永不触发 OnPlayableComplete）
    [InlineData(true, true, true, true, 1.0, 2.5, false, 3.0, 1, 4.0, 2.5, true, 0.0)]         // 已隐藏 -> 0ms 即时收尾
    [InlineData(true, true, false, true, 2.50, 2.5, false, 3.0, 1, 4.0, 2.5, true, 0.0)]       // 原版 EndLoop L129 / HideVFX 已过 endLoopTime -> 0ms 即时收尾
    [InlineData(true, true, false, true, 2.485, 2.5, false, 3.0, 1, 4.0, 2.5, true, 0.0)]      // 误差带 endLoopTime - 0.02 内 -> 0ms 即时收尾
    [InlineData(true, true, false, false, 2.80, 2.5, false, 3.0, 1, 3.0, 2.0, false, 3.0)]     // jumpToEnd=false 不按 pastEndLoop 早退，按正常提速播放
    [InlineData(true, true, false, true, 1.0, 2.5, true, 3.0, 1, 4.0, 2.5, true, 0.0)]         // 开启去发牌特效 -> 0ms 即时收尾
    [InlineData(true, true, false, true, 1.0, 2.5, false, 3.0, 1, 4.0, 2.5, false, 4.0)]       // HideVFX 1x 非战速 -> 保底 4.0x
    [InlineData(true, true, false, true, 1.0, 2.5, false, 3.0, 3, 4.0, 2.5, false, 7.5)]       // HideVFX 3x 非战速 -> 3 * 2.5 = 7.5x
    [InlineData(true, true, false, true, 1.0, 2.5, false, 3.0, 2, 3.0, 2.0, false, 4.0)]       // EndLoop 2x 非战速 -> 2 * 2.0 = 4.0x
    [InlineData(true, true, false, true, 1.0, 2.5, false, 6.0, 1, 4.0, 2.5, false, 6.0)]       // 请求倍速高于保底 -> 保留请求倍速 6.0x
    public void EncounterPickerHideFastPath_TruthTable_MatchesContract(
        bool isDirectorAlive,
        bool isDirectorPlaying,
        bool isPickerHidden,
        bool jumpToEnd,
        double currentTime,
        double endLoopTime,
        bool skipBoardRevealEffect,
        double requestedSpeed,
        int outOfCombatSpeedMultiplier,
        double minFloorSpeed,
        double oocScale,
        bool expectedImmediate,
        double expectedSpeed)
    {
        var d = ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath(
            isDirectorAlive,
            isDirectorPlaying,
            isPickerHidden,
            jumpToEnd,
            currentTime,
            endLoopTime,
            skipBoardRevealEffect,
            requestedSpeed,
            outOfCombatSpeedMultiplier,
            minFloorSpeed,
            oocScale);

        Assert.Equal(expectedImmediate, d.ShouldCompleteImmediately);
        Assert.Equal(expectedSpeed, d.AcceleratedSpeed, precision: 4);
    }

    [Theory]
    // isChoice, transOut, transIn, pickerExiting, stashLock, gateReady -> expHasStuckLocks, expClearGate
    [InlineData(true, false, false, false, false, false, false, false)]  // BUG-WFL8 根因 3：ChoiceState 下 Gate 合法占用，绝不可判 locks=1 或清空 Gate
    [InlineData(true, false, false, false, false, true, false, false)]   // ChoiceState 全空闲 -> 不锁不清 Gate
    [InlineData(false, false, false, false, false, false, false, false)] // 非 ChoiceState 单纯 Gate 未就绪 -> 不由 Layer4 盲清（战斗入场由独立 CombatEntryGate 看门狗负责）
    [InlineData(true, false, false, true, false, false, true, false)]    // ChoiceState 下仅 Picker.IsExiting 卡死 -> 触发破锁但不清空 Gate
    [InlineData(true, false, false, false, true, false, true, false)]    // 仅 Stash 锁卡死 -> 触发破锁但不清空 Gate
    [InlineData(false, true, false, false, false, false, true, true)]    // TransitionOut.IsProcessing 真实卡死 -> 触发破锁并联动清 Gate
    [InlineData(true, false, true, false, false, false, true, true)]     // TransitionIn.IsProcessing 真实卡死 -> 触发破锁并联动清 Gate
    public void UpperAreaLayer4Locks_TruthTable_NeverFalsePositivesOnChoiceStateGate(
        bool isChoiceRunState,
        bool isTransitionOutStuck,
        bool isTransitionInStuck,
        bool isPickerExiting,
        bool isStashLockStuck,
        bool isGateReadyToProceed,
        bool expectedHasStuckLocks,
        bool expectedClearGate)
    {
        var d = ClientLifecycleDecisionMath.EvaluateUpperAreaLayer4Locks(
            isChoiceRunState,
            isTransitionOutStuck,
            isTransitionInStuck,
            isPickerExiting,
            isStashLockStuck,
            isGateReadyToProceed);

        Assert.Equal(expectedHasStuckLocks, d.HasStuckLocks);
        Assert.Equal(expectedClearGate, d.ShouldClearVisualSequenceGate);
    }

    [Theory]
    // isChoice, isBoundToActiveModel, isInObjectPool -> expectedAction, expectedAllowPurgeSequenceNodes
    [InlineData(true, true, false, ClientLifecycleDecisionMath.EncounterPickerL1Action.KeepActiveChoicePicker, false)]
    [InlineData(true, false, false, ClientLifecycleDecisionMath.EncounterPickerL1Action.CompleteAndDestroyOrphan, false)]
    [InlineData(true, false, true, ClientLifecycleDecisionMath.EncounterPickerL1Action.SanitizePooledOnlyNoDestroy, false)]   // CanvasHiderComponent setActive=true 入池对象绝不 Destroy
    [InlineData(true, true, true, ClientLifecycleDecisionMath.EncounterPickerL1Action.SanitizePooledOnlyNoDestroy, false)]
    [InlineData(false, true, false, ClientLifecycleDecisionMath.EncounterPickerL1Action.CompleteAndPurgeNonChoice, true)]
    [InlineData(false, false, false, ClientLifecycleDecisionMath.EncounterPickerL1Action.CompleteAndPurgeNonChoice, true)]
    [InlineData(false, false, true, ClientLifecycleDecisionMath.EncounterPickerL1Action.SanitizePooledOnlyNoDestroy, true)]  // 非 Choice 态同样绝不 Destroy 池化对象
    [InlineData(false, true, true, ClientLifecycleDecisionMath.EncounterPickerL1Action.SanitizePooledOnlyNoDestroy, true)]
    public void EncounterPickerL1Reset_TruthTable_ProtectsActiveChoiceAndPooledObjects(
        bool isChoiceRunState,
        bool isBoundToActiveSequenceModel,
        bool isInObjectPool,
        ClientLifecycleDecisionMath.EncounterPickerL1Action expectedAction,
        bool expectedAllowPurgeSequenceNodes)
    {
        Assert.Equal(
            expectedAction,
            ClientLifecycleDecisionMath.EvaluateEncounterPickerL1ResetAction(isChoiceRunState, isBoundToActiveSequenceModel, isInObjectPool));
        Assert.Equal(
            expectedAllowPurgeSequenceNodes,
            ClientLifecycleDecisionMath.ShouldPurgeActivePickerSequenceNodes(isChoiceRunState));
    }

    [Theory]
    // 展示前 Race A：节点仍在 SequenceProcessor 中但已 IsCompleted=true 或已入池 -> 立即同步驱逐防复用后被 TryPool 抢隐藏
    [InlineData(true, false, false, false, false, false, true, true, true, true, false, false, true, true, 1f, false, 0f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.EvictCompletedOrPooledBeforeShow)]
    [InlineData(true, false, false, false, false, false, true, true, true, false, true, false, true, true, 1f, false, 0f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.EvictCompletedOrPooledBeforeShow)]
    // 展示前脱管幽灵：TryPool 已将模型出队但缓存仍非空 -> 清理幽灵引用
    [InlineData(true, false, false, false, false, false, true, false, false, false, false, false, true, true, 1f, false, 0f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow)]
    // 展示前正常异步启动期（nodeActive=true, spawned=false, 未超宽限期）-> 严禁干预（护 B073）
    [InlineData(true, false, false, false, false, false, true, true, false, false, false, false, true, true, 1f, false, 0f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    // 展示前卡间切换或锁定 -> 严禁干预
    [InlineData(true, true, false, false, false, false, true, true, true, true, false, true, false, false, 0f, true, 400f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    [InlineData(true, false, true, false, false, false, true, true, true, true, false, true, false, false, 0f, true, 400f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    // 运行期 Race A 终态（过 650ms 宽限，CurrentCard 非空，但已脱管/入池/IsCompleted）-> 清幽灵并重弹
    [InlineData(false, false, false, false, false, false, true, false, false, false, true, true, false, true, 1f, true, 400f, -400f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow)]
    [InlineData(false, false, false, false, false, false, true, true, true, true, false, true, true, true, 1f, true, 400f, -400f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow)]
    // 运行期 Race B：活节点但 CanvasHider 关闭 / RootCanvas 关闭 / 淡入结束但 alpha<0.9 -> 恢复画布与透明度
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, false, true, 1f, false, 400f, -400f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.RestoreHiddenCanvasOrAlpha)]
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, false, 1f, false, 400f, -400f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.RestoreHiddenCanvasOrAlpha)]
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, true, 0.0f, false, 400f, -400f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.RestoreHiddenCanvasOrAlpha)]
    // 运行期 Race B：Mobile 模式 ScrollRect 淡入结束后仍停在屏外右侧（anchoredX=0 或 +120, width=420）-> 归位 -width
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, true, 1f, true, 420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect)]
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, true, 1f, true, 420f, 120f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect)]
    // 防反噬：Desktop 桌面模式即使存在 MobileScrollRect 且 anchoredX=0，绝不强行左移 -width！
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, true, 1f, false, 420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, true, 1f, false, 420f, 120f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    // 运行期正常已显示 / 正常淡入中 / 正常淡出中 / 未过宽限 / 图例单托盘模式 -> 不干预
    [InlineData(false, false, false, false, false, false, true, true, true, false, false, true, true, true, 1f, true, 420f, -420f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    [InlineData(false, false, false, false, false, true, true, true, true, false, false, true, true, true, 0.2f, true, 420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    [InlineData(false, false, false, false, true, false, true, true, true, false, false, true, false, true, 0f, true, 420f, 50f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    [InlineData(false, false, false, false, false, false, true, false, false, false, true, false, false, false, 0f, true, 420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    [InlineData(false, false, false, true, false, false, true, true, true, false, false, true, false, false, 0f, true, 420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None)]
    public void PrimaryTooltipVisibilityReconcile_TruthTable_CoversRaceAAndRaceB(
        bool isBeforeShowEntry,
        bool isCardToCardTransitionActive,
        bool isLocked,
        bool isLegendTrayOnlyMode,
        bool isFadeOutActive,
        bool isFadeInActive,
        bool hasCurrentCardOrData,
        bool isNodeActiveInProcessor,
        bool hasSpawnedNodeComponent,
        bool isNodeCompleted,
        bool isControllerInPool,
        bool pastShowGraceWindow,
        bool isCanvasHiderVisible,
        bool isRootCanvasEnabled,
        float canvasGroupAlpha,
        bool isMobilePlatformMode,
        float mobileScrollRectWidth,
        float mobileScrollRectAnchoredX,
        ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction expectedAction)
    {
        var actual = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
            isBeforeShowEntry,
            isCardToCardTransitionActive,
            isLocked,
            isLegendTrayOnlyMode,
            isFadeOutActive,
            isFadeInActive,
            hasCurrentCardOrData,
            isNodeActiveInProcessor,
            hasSpawnedNodeComponent,
            isNodeCompleted,
            isControllerInPool,
            pastShowGraceWindow,
            isCanvasHiderVisible,
            isRootCanvasEnabled,
            canvasGroupAlpha,
            isMobilePlatformMode,
            mobileScrollRectWidth,
            mobileScrollRectAnchoredX);

        Assert.Equal(expectedAction, actual);
    }

    [Theory]
    // BUG-97QX：21.1 左锚点 Tooltip（anchorMax.x < 0.5）显示位为 +rect.width + showOffset，隐藏位 <= 0
    // isLeft, width, anchoredX, showOffset -> expectedAction, expectedSnapX
    [InlineData(true, 420f, 420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, 420f)]
    [InlineData(true, 420f, 444f, 24f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, 444f)]
    [InlineData(true, 420f, 210f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, 420f)]
    [InlineData(true, 420f, 209.9f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect, 420f)]
    [InlineData(true, 420f, 0f, 24f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect, 444f)]
    [InlineData(true, 420f, -120f, 16f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect, 436f)]
    // 右锚点 Tooltip（anchorMax.x >= 0.5）显示位为 -rect.width - showOffset，隐藏位 >= 0
    [InlineData(false, 420f, -420f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, -420f)]
    [InlineData(false, 420f, -444f, 24f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, -444f)]
    [InlineData(false, 420f, -210f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, -420f)]
    [InlineData(false, 420f, -209.9f, 0f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect, -420f)]
    [InlineData(false, 420f, 0f, 24f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect, -444f)]
    [InlineData(false, 420f, 120f, 16f, ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect, -436f)]
    public void PrimaryTooltipVisibilityReconcile_Bug97Qx_LeftAndRightAnchoredMirrorMath(
        bool isLeftAnchored,
        float rectWidth,
        float anchoredX,
        float showOffset,
        ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction expectedAction,
        float expectedSnapX)
    {
        var actual = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
            isBeforeShowEntry: false,
            isCardToCardTransitionActive: false,
            isLocked: false,
            isLegendTrayOnlyMode: false,
            isFadeOutActive: false,
            isFadeInActive: false,
            hasCurrentCardOrData: true,
            isNodeActiveInProcessor: true,
            hasSpawnedNodeComponent: true,
            isNodeCompleted: false,
            isControllerInPool: false,
            pastShowGraceWindow: true,
            isCanvasHiderVisible: true,
            isRootCanvasEnabled: true,
            canvasGroupAlpha: 1f,
            isMobilePlatformMode: true,
            mobileScrollRectWidth: rectWidth,
            mobileScrollRectAnchoredX: anchoredX,
            isLeftAnchoredMobileTooltip: isLeftAnchored,
            mobileTooltipShowOffset: showOffset);

        Assert.Equal(expectedAction, actual);
        Assert.Equal(
            expectedSnapX,
            ClientLifecycleDecisionMath.ComputeMobileTooltipShowXPosition(rectWidth, isLeftAnchored, showOffset),
            precision: 3);
    }

    [Fact]
    public void PrimaryTooltipVisibilityReconcile_BeforeShow_ProtectsFadingInPanelAndIdleClearedPool()
    {
        // 正在淡入的活面板绝不触发 ClearPooledGhostAndReshow
        var fadingInAction = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
            isBeforeShowEntry: true,
            isCardToCardTransitionActive: false,
            isLocked: false,
            isLegendTrayOnlyMode: false,
            isFadeOutActive: false,
            isFadeInActive: true,
            hasCurrentCardOrData: true,
            isNodeActiveInProcessor: false,
            hasSpawnedNodeComponent: true,
            isNodeCompleted: false,
            isControllerInPool: false,
            pastShowGraceWindow: true,
            isCanvasHiderVisible: true,
            isRootCanvasEnabled: true,
            canvasGroupAlpha: 0.4f,
            isMobilePlatformMode: true,
            mobileScrollRectWidth: 420f,
            mobileScrollRectAnchoredX: 0f,
            isLeftAnchoredMobileTooltip: true,
            mobileTooltipShowOffset: 0f);
        Assert.Equal(ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, fadingInAction);

        // 正常淡出归池后（CurrentCard == null && CurrentTooltipData == null）不触发 ClearPooledGhostAndReshow
        var idleAction = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
            isBeforeShowEntry: true,
            isCardToCardTransitionActive: false,
            isLocked: false,
            isLegendTrayOnlyMode: false,
            isFadeOutActive: false,
            isFadeInActive: false,
            hasCurrentCardOrData: false,
            isNodeActiveInProcessor: false,
            hasSpawnedNodeComponent: false,
            isNodeCompleted: false,
            isControllerInPool: true,
            pastShowGraceWindow: true,
            isCanvasHiderVisible: true,
            isRootCanvasEnabled: true,
            canvasGroupAlpha: 1f,
            isMobilePlatformMode: false,
            mobileScrollRectWidth: 0f,
            mobileScrollRectAnchoredX: 0f);
        Assert.Equal(ClientLifecycleDecisionMath.PrimaryTooltipVisibilityAction.None, idleAction);
    }

    [Theory]
    // isSamePrimary, hasCard, fadeInActive, hasData, nodeActive, nodeCompleted -> expectedBlock
    [InlineData(false, true, true, true, true, false, false)]   // SecondaryCardTooltipController 或 HideCardTooltipController 已置空缓存 -> 绝不拦截
    [InlineData(false, false, false, true, true, false, false)] // HideCanvas 路径（未调 ClearCurrentCard 但 _cardTooltipController 已置空）-> 绝不拦截
    [InlineData(true, false, false, true, true, true, false)]   // OnNodeSequenceCompleted -> StartTooltipFadeOut（清了 _currentCard 但未清 CurrentTooltipData，且 IsCompleted=true）-> 绝不拦截
    [InlineData(true, false, false, true, false, false, false)] // 节点已不在 SequenceProcessor 中 -> 放行正常淡出
    [InlineData(true, false, false, false, true, false, false)] // 已清数据无新卡 -> 放行正常淡出
    [InlineData(true, true, false, true, true, true, true)]     // 已被新卡接管（CurrentCard 非空）且旧淡出滞后到达 -> 必须拦截防 CloseAnimationCompleted 隐藏新详情
    [InlineData(true, false, true, true, true, true, true)]     // 非卡类新详情正在 fadeIn -> 必须拦截滞后旧淡出
    [InlineData(true, false, false, true, true, false, true)]   // 非卡类（如 PvP 对手/英雄等级）活跃主详情（nodeActive && !completed）-> 必须拦截滞后旧淡出
    public void ShouldBlockStalePrimaryTooltipFadeOutComplete_TruthTable_NeverBlocksNormalOrSecondaryFadeOut(
        bool isSamePrimaryController,
        bool hasCurrentCard,
        bool isFadeInActive,
        bool hasCurrentTooltipData,
        bool isNodeActiveInProcessor,
        bool isNodeCompleted,
        bool expectedBlock)
    {
        bool actual = ClientLifecycleDecisionMath.ShouldBlockStalePrimaryTooltipFadeOutComplete(
            isSamePrimaryController,
            hasCurrentCard,
            isFadeInActive,
            hasCurrentTooltipData,
            isNodeActiveInProcessor,
            isNodeCompleted);

        Assert.Equal(expectedBlock, actual);
    }

    [Theory]
    // isInLevelUp, isBannerActive, isCombat, inGrace, shouldLoop, timelinePlaying -> expectedAction
    [InlineData(true, true, false, false, true, true, ClientLifecycleDecisionMath.LevelUpBannerExitAction.None)]
    [InlineData(false, false, false, false, true, false, ClientLifecycleDecisionMath.LevelUpBannerExitAction.None)]
    [InlineData(false, true, false, true, false, true, ClientLifecycleDecisionMath.LevelUpBannerExitAction.AllowGracefulOutro)]        // 退场 0.6s 正常播完不误报 LOGW
    [InlineData(false, true, false, true, false, false, ClientLifecycleDecisionMath.LevelUpBannerExitAction.SilentResetStoppedTimeline)] // 时间线已停播 -> 静默复位防永留
    [InlineData(false, true, true, true, false, true, ClientLifecycleDecisionMath.LevelUpBannerExitAction.ForceHideAndWarn)]           // 进战立即强制隐藏
    [InlineData(false, true, false, false, false, true, ClientLifecycleDecisionMath.LevelUpBannerExitAction.ForceHideAndWarn)]         // 超过 1.8s 宽限仍未结束 -> 强清并告警
    [InlineData(false, true, false, true, true, true, ClientLifecycleDecisionMath.LevelUpBannerExitAction.ForceHideAndWarn)]           // 仍处于 shouldLoop=true 循环态 -> 异常残留强清
    public void LevelUpBannerExitCleanup_TruthTable_AllowsGracefulOutroAndCleansStoppedTimeline(
        bool isInLevelUpState,
        bool isAnyBannerActive,
        bool isCombatOrReplayState,
        bool isWithinExitGraceWindow,
        bool shouldLoop,
        bool isTimelinePlaying,
        ClientLifecycleDecisionMath.LevelUpBannerExitAction expectedAction)
    {
        var actual = ClientLifecycleDecisionMath.EvaluateLevelUpBannerExitCleanup(
            isInLevelUpState,
            isAnyBannerActive,
            isCombatOrReplayState,
            isWithinExitGraceWindow,
            shouldLoop,
            isTimelinePlaying);

        Assert.Equal(expectedAction, actual);
    }

    [Theory]
    // skipIntro, hasAllHandles, isInTransition, isAlreadyInPvp, isExitRequested -> expectedAction
    [InlineData(true, true, true, true, false, ClientLifecycleDecisionMath.PvpTransitionEnterAction.SkipIntroAndCompleteImmediately)] // 根治 PvPTimeout8s：已入 PVPCombatState 且开跳过 -> 0ms 直通完成
    [InlineData(true, true, true, false, false, ClientLifecycleDecisionMath.PvpTransitionEnterAction.SkipIntroWaitStateChange)]       // 尚未入 PVPCombatState -> 跳过 Loop 等状态切入
    [InlineData(true, true, true, true, true, ClientLifecycleDecisionMath.PvpTransitionEnterAction.SkipIntroWaitStateChange)]         // 已请求过退出 -> 幂等不重复触发
    [InlineData(true, false, true, true, false, ClientLifecycleDecisionMath.PvpTransitionEnterAction.RunVanillaEnterThenExit)]        // 缺关键句柄 -> 安全退回原版并在已入 PvP 时补 Exit
    [InlineData(false, true, true, true, false, ClientLifecycleDecisionMath.PvpTransitionEnterAction.RunVanillaEnterThenExit)]        // 未开跳过但已入 PVPCombatState -> 放行原版后立即补 Exit 防 8s 卡滞
    [InlineData(false, true, true, false, false, ClientLifecycleDecisionMath.PvpTransitionEnterAction.RunVanillaEnter)]               // 标准流程尚未入 PvP -> 纯原版播放
    [InlineData(false, true, false, true, false, ClientLifecycleDecisionMath.PvpTransitionEnterAction.RunVanillaEnter)]               // 非过场态 -> 不补发 Exit
    public void PvpTransitionEnter_TruthTable_PreventsPvpTimeout8sForBothSkipAndVanilla(
        bool skipPvpVsIntro,
        bool hasAllSkipHandles,
        bool isInTransition,
        bool isAlreadyInPvpCombatState,
        bool isExitAlreadyRequested,
        ClientLifecycleDecisionMath.PvpTransitionEnterAction expectedAction)
    {
        var actual = ClientLifecycleDecisionMath.EvaluatePvpTransitionEnter(
            skipPvpVsIntro,
            hasAllSkipHandles,
            isInTransition,
            isAlreadyInPvpCombatState,
            isExitAlreadyRequested);

        Assert.Equal(expectedAction, actual);
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln"))
                && Directory.Exists(Path.Combine(dir.FullName, "tools")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能向上定位 Bazaar.sln 仓库根目录。");
    }

    [Fact]
    public void SharedLifecycleTruthCasesJson_AllSuitesMatchClientLifecycleDecisionMath()
    {
        string jsonPath = Path.Combine(ResolveRepoRoot(), "tools", "shared_lifecycle_truth_cases.json");
        Assert.True(File.Exists(jsonPath), $"缺少双端共享真值用例矩阵: {jsonPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var suites = doc.RootElement.GetProperty("suites");
        int executedCases = 0;

        foreach (var c in suites.GetProperty("two_step_tap_reconcile").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            var r = ClientLifecycleDecisionMath.EvaluateTwoStepTapReconcile(
                inp.GetProperty("currentState").GetInt32(),
                inp.GetProperty("hasTooltipData").GetBoolean(),
                inp.GetProperty("isAlreadyDisplayed").GetBoolean(),
                inp.GetProperty("isTransitionLocked").GetBoolean());
            Assert.Equal(exp.GetProperty("nextCardState").GetInt32(), r.NextCardState);
            Assert.Equal(exp.GetProperty("shouldResetToPreview").GetBoolean(), r.ShouldResetToPreview);
            Assert.Equal(exp.GetProperty("allowProceedPurchase").GetBoolean(), r.AllowProceedPurchase);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("two_step_tap_exit_or_disable").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            var r = ClientLifecycleDecisionMath.EvaluateTwoStepTapExitOrDisable(
                inp.GetProperty("currentState").GetInt32(),
                inp.GetProperty("forceReset").GetBoolean(),
                inp.GetProperty("hoveredTooltipLocked").GetBoolean(),
                inp.GetProperty("isAlreadyDisplayed").GetBoolean());
            Assert.Equal(exp.GetProperty("nextCardState").GetInt32(), r.NextCardState);
            Assert.Equal(exp.GetProperty("shouldReset").GetBoolean(), r.ShouldReset);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("post_combat_buttons").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            var r = ClientLifecycleDecisionMath.EvaluatePostCombatButtons(
                inp.GetProperty("isInReplayState").GetBoolean(),
                inp.GetProperty("isReplaySpawningCombatCards").GetBoolean(),
                inp.GetProperty("isReplayExitRequested").GetBoolean(),
                inp.GetProperty("isSceneOrDayTransitioning").GetBoolean(),
                inp.GetProperty("isRecapPanelOpen").GetBoolean());
            Assert.Equal(exp.GetProperty("allowReplay").GetBoolean(), r.AllowReplay);
            Assert.Equal(exp.GetProperty("allowRecap").GetBoolean(), r.AllowRecap);
            Assert.Equal(exp.GetProperty("allowBack").GetBoolean(), r.AllowBack);
            Assert.Equal(exp.GetProperty("allowContinue").GetBoolean(), r.AllowContinue);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("carpet_fitted_shelf_padding").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            float actual = ClientLifecycleDecisionMath.ComputeCarpetFittedShelfPadding(
                (float)inp.GetProperty("carpetLength").GetDouble(),
                (float)inp.GetProperty("combinedWidth").GetDouble(),
                inp.GetProperty("count").GetInt32(),
                (float)inp.GetProperty("desiredPadding").GetDouble());
            Assert.Equal((float)c.GetProperty("expected").GetDouble(), actual, precision: 4);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("opponent_carpet_blocking_reveal").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.EvaluateOpponentCarpetBlockingReveal(
                inp.GetProperty("isCarpetUnrolling").GetBoolean(),
                inp.GetProperty("isPvpCombatAppState").GetBoolean(),
                inp.GetProperty("isCombatOrEncounterOrLootRunState").GetBoolean(),
                inp.GetProperty("doesOpponentHaveCarpet").GetBoolean(),
                inp.GetProperty("isOpponentCarpetActive").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("stuck_card_tooltips_block_release").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.ShouldReleaseStuckCardTooltipsBlock(
                inp.GetProperty("isCombatRunState").GetBoolean(),
                inp.GetProperty("isCombatAppState").GetBoolean(),
                inp.GetProperty("isSearchOpponentTransitioning").GetBoolean(),
                inp.GetProperty("isCardTooltipsBlocked").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("presentation_busy").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.EvaluatePresentationBusy(
                inp.GetProperty("isSceneTransitioning").GetBoolean(),
                inp.GetProperty("isNewDayTransitioning").GetBoolean(),
                inp.GetProperty("isSimHandlerBusy").GetBoolean(),
                inp.GetProperty("isTransitionInProcessing").GetBoolean(),
                inp.GetProperty("isTransitionOutProcessing").GetBoolean(),
                inp.GetProperty("isBoardAlive").GetBoolean(),
                inp.GetProperty("isBoardCoreMutationBusy").GetBoolean(),
                inp.GetProperty("isCarpetUnrolling").GetBoolean(),
                inp.GetProperty("requireOpponentCarpetReady").GetBoolean(),
                inp.GetProperty("isOpponentCarpetBlocking").GetBoolean(),
                inp.GetProperty("requireRevealQueueIdle").GetBoolean(),
                inp.GetProperty("isRevealQueueBusy").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("exit_blocked").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.EvaluateExitBlocked(
                inp.GetProperty("hasSelectionContextRules").GetBoolean(),
                inp.GetProperty("selectionContextCanExit").GetBoolean(),
                inp.GetProperty("isPresentationBusy").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("pending_experience_storage_guard").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            bool blk = ClientLifecycleDecisionMath.ShouldBlockOpeningStorageForPendingExperience(
                inp.GetProperty("hasPendingXp").GetBoolean(),
                inp.GetProperty("isExpModelQueuedInSequenceProcessor").GetBoolean(),
                inp.GetProperty("stuckElapsedSec").GetDouble(),
                inp.GetProperty("maxBlockSec").GetDouble());
            bool sync = ClientLifecycleDecisionMath.ShouldAutoSyncStaleExperienceBar(
                inp.GetProperty("hasPendingXp").GetBoolean(),
                inp.GetProperty("isExpModelQueuedInSequenceProcessor").GetBoolean(),
                inp.GetProperty("stuckElapsedSec").GetDouble(),
                inp.GetProperty("maxBlockSec").GetDouble());
            Assert.Equal(exp.GetProperty("shouldBlock").GetBoolean(), blk);
            Assert.Equal(exp.GetProperty("shouldAutoSync").GetBoolean(), sync);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("pending_day_changed_deadman_gate").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.ShouldBypassStuckPendingDayChangedGate(
                inp.GetProperty("isNewDayActive").GetBoolean(),
                inp.GetProperty("hasPendingDayChanged").GetBoolean(),
                inp.GetProperty("hasPreNewDayBlocker").GetBoolean(),
                inp.GetProperty("pendingWithoutActiveElapsedSec").GetDouble(),
                inp.GetProperty("maxPendingBlockSec").GetDouble(),
                inp.GetProperty("maxOrphanPendingSec").GetDouble());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("dynamic_card_vfx_root_direct_child").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.IsDynamicCardVfxRootDirectChild(
                inp.GetProperty("childName").GetString(),
                inp.GetProperty("hasPoolableComponent").GetBoolean(),
                inp.GetProperty("onlyUpgradeOrTiered").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("encounter_picker_hide_fast_path").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            var d = ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath(
                inp.GetProperty("isDirectorAlive").GetBoolean(),
                inp.GetProperty("isDirectorPlaying").GetBoolean(),
                inp.GetProperty("isPickerHidden").GetBoolean(),
                inp.GetProperty("jumpToEnd").GetBoolean(),
                inp.GetProperty("currentTime").GetDouble(),
                inp.GetProperty("endLoopTime").GetDouble(),
                inp.GetProperty("skipBoardRevealEffect").GetBoolean(),
                inp.GetProperty("requestedSpeed").GetDouble(),
                inp.GetProperty("outOfCombatSpeedMultiplier").GetInt32(),
                inp.GetProperty("minFloorSpeed").GetDouble(),
                inp.GetProperty("oocScale").GetDouble());
            Assert.Equal(exp.GetProperty("shouldCompleteImmediately").GetBoolean(), d.ShouldCompleteImmediately);
            Assert.Equal(exp.GetProperty("acceleratedSpeed").GetDouble(), d.AcceleratedSpeed, precision: 4);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("upper_area_layer4_locks").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            var d = ClientLifecycleDecisionMath.EvaluateUpperAreaLayer4Locks(
                inp.GetProperty("isChoiceRunState").GetBoolean(),
                inp.GetProperty("isTransitionOutStuck").GetBoolean(),
                inp.GetProperty("isTransitionInStuck").GetBoolean(),
                inp.GetProperty("isPickerExiting").GetBoolean(),
                inp.GetProperty("isStashLockStuck").GetBoolean(),
                inp.GetProperty("isGateReadyToProceed").GetBoolean());
            Assert.Equal(exp.GetProperty("hasStuckLocks").GetBoolean(), d.HasStuckLocks);
            Assert.Equal(exp.GetProperty("shouldClearVisualSequenceGate").GetBoolean(), d.ShouldClearVisualSequenceGate);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("encounter_picker_l1_reset").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var exp = c.GetProperty("expected");
            bool isChoice = inp.GetProperty("isChoiceRunState").GetBoolean();
            var actualAction = ClientLifecycleDecisionMath.EvaluateEncounterPickerL1ResetAction(
                isChoice,
                inp.GetProperty("isBoundToActiveSequenceModel").GetBoolean(),
                inp.GetProperty("isInObjectPool").GetBoolean());
            Assert.Equal(exp.GetProperty("action").GetString(), actualAction.ToString());
            Assert.Equal(
                exp.GetProperty("allowPurgeSequenceNodes").GetBoolean(),
                ClientLifecycleDecisionMath.ShouldPurgeActivePickerSequenceNodes(isChoice));
            executedCases++;
        }

        foreach (var c in suites.GetProperty("primary_tooltip_visibility_reconcile").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool isLeftAnchored = inp.TryGetProperty("isLeftAnchoredMobileTooltip", out var leftProp) && leftProp.GetBoolean();
            float showOffset = inp.TryGetProperty("mobileTooltipShowOffset", out var offProp) ? (float)offProp.GetDouble() : 0f;
            var actual = ClientLifecycleDecisionMath.EvaluatePrimaryTooltipVisibilityReconcile(
                inp.GetProperty("isBeforeShowEntry").GetBoolean(),
                inp.GetProperty("isCardToCardTransitionActive").GetBoolean(),
                inp.GetProperty("isLocked").GetBoolean(),
                inp.GetProperty("isLegendTrayOnlyMode").GetBoolean(),
                inp.GetProperty("isFadeOutActive").GetBoolean(),
                inp.GetProperty("isFadeInActive").GetBoolean(),
                inp.GetProperty("hasCurrentCardOrData").GetBoolean(),
                inp.GetProperty("isNodeActiveInProcessor").GetBoolean(),
                inp.GetProperty("hasSpawnedNodeComponent").GetBoolean(),
                inp.GetProperty("isNodeCompleted").GetBoolean(),
                inp.GetProperty("isControllerInPool").GetBoolean(),
                inp.GetProperty("pastShowGraceWindow").GetBoolean(),
                inp.GetProperty("isCanvasHiderVisible").GetBoolean(),
                inp.GetProperty("isRootCanvasEnabled").GetBoolean(),
                (float)inp.GetProperty("canvasGroupAlpha").GetDouble(),
                inp.GetProperty("isMobilePlatformMode").GetBoolean(),
                (float)inp.GetProperty("mobileScrollRectWidth").GetDouble(),
                (float)inp.GetProperty("mobileScrollRectAnchoredX").GetDouble(),
                isLeftAnchored,
                showOffset);
            Assert.Equal(c.GetProperty("expected").GetString(), actual.ToString());
            executedCases++;
        }

        foreach (var c in suites.GetProperty("stale_primary_tooltip_fadeout_block").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.ShouldBlockStalePrimaryTooltipFadeOutComplete(
                inp.GetProperty("isSamePrimaryController").GetBoolean(),
                inp.GetProperty("hasCurrentCard").GetBoolean(),
                inp.GetProperty("isFadeInActive").GetBoolean(),
                inp.GetProperty("hasCurrentTooltipData").GetBoolean(),
                inp.GetProperty("isNodeActiveInProcessor").GetBoolean(),
                inp.GetProperty("isNodeCompleted").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("levelup_banner_exit_cleanup").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool atEnd = inp.TryGetProperty("isTimelineAtOrPastEnd", out var atEndProp) && atEndProp.GetBoolean();
            var actual = ClientLifecycleDecisionMath.EvaluateLevelUpBannerExitCleanup(
                inp.GetProperty("isInLevelUpState").GetBoolean(),
                inp.GetProperty("isAnyBannerActive").GetBoolean(),
                inp.GetProperty("isCombatOrReplayState").GetBoolean(),
                inp.GetProperty("isWithinExitGraceWindow").GetBoolean(),
                inp.GetProperty("shouldLoop").GetBoolean(),
                inp.GetProperty("isTimelinePlaying").GetBoolean(),
                atEnd);
            Assert.Equal(c.GetProperty("expected").GetString(), actual.ToString());
            executedCases++;
        }

        foreach (var c in suites.GetProperty("tooltip_outside_tap_protection").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            bool actual = ClientLifecycleDecisionMath.ShouldProtectTooltipFromOutsideTapDismiss(
                inp.GetProperty("isHeroOrOpponentOrMonster").GetBoolean(),
                inp.GetProperty("isCardTooltipLocked").GetBoolean(),
                inp.GetProperty("isLockVariantPanelActive").GetBoolean(),
                inp.GetProperty("isLockVariantDropdownOpen").GetBoolean(),
                inp.GetProperty("isNestedTooltipVisible").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetBoolean(), actual);
            executedCases++;
        }

        foreach (var c in suites.GetProperty("choice_selection_set_order").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            int cmp = ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
                inp.GetProperty("selectionIndexA").GetInt32(),
                inp.GetProperty("selectionIndexB").GetInt32(),
                (float)inp.GetProperty("localPosXA").GetDouble(),
                (float)inp.GetProperty("localPosXB").GetDouble(),
                inp.GetProperty("instanceIdA").GetString(),
                inp.GetProperty("instanceIdB").GetString());
            Assert.Equal(c.GetProperty("expectedSign").GetInt32(), Math.Sign(cmp));
            executedCases++;
        }

        foreach (var c in suites.GetProperty("pvp_transition_enter").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var actual = ClientLifecycleDecisionMath.EvaluatePvpTransitionEnter(
                inp.GetProperty("skipPvpVsIntro").GetBoolean(),
                inp.GetProperty("hasAllSkipHandles").GetBoolean(),
                inp.GetProperty("isInTransition").GetBoolean(),
                inp.GetProperty("isAlreadyInPvpCombatState").GetBoolean(),
                inp.GetProperty("isExitAlreadyRequested").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetString(), actual.ToString());
            executedCases++;
        }

        foreach (var c in suites.GetProperty("cross_run_lobby_safe_sweep").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var actual = ClientLifecycleDecisionMath.EvaluateCrossRunLobbySafeSweep(
                inp.GetProperty("everEnteredRun").GetBoolean(),
                inp.GetProperty("sweepDoneForLastRun").GetBoolean(),
                inp.GetProperty("isInActiveRun").GetBoolean(),
                inp.GetProperty("isGameSceneActiveOrLoaded").GetBoolean(),
                inp.GetProperty("isMainMenuScene").GetBoolean(),
                inp.GetProperty("isLoadingOrTransitioning").GetBoolean(),
                inp.GetProperty("isStartRunOrSpectateAppState").GetBoolean(),
                inp.GetProperty("hasActiveDataRun").GetBoolean(),
                inp.GetProperty("isInEndOfRun").GetBoolean(),
                inp.GetProperty("isCombatSimulating").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetString(), actual.ToString());
            executedCases++;
        }

        foreach (var c in suites.GetProperty("layer1_fifo_enqueue").EnumerateArray())
        {
            var inp = c.GetProperty("input");
            var actual = ClientLifecycleDecisionMath.EvaluateLayer1FifoEnqueue(
                inp.GetProperty("isBypassState").GetBoolean(),
                inp.GetProperty("isDispatchingFromQueue").GetBoolean(),
                inp.GetProperty("isQueueNonEmpty").GetBoolean(),
                inp.GetProperty("isHandlerOrTaskBusy").GetBoolean(),
                inp.GetProperty("isBoardSpawnOrPendingRemovalBusy").GetBoolean(),
                inp.GetProperty("isInsideAggregateAfterFirstFrame").GetBoolean());
            Assert.Equal(c.GetProperty("expected").GetString(), actual.ToString());
            executedCases++;
        }

        Assert.True(executedCases >= 101, $"双端共享真值用例矩阵应至少执行 101 组核心用例（含 BUG-97QX 左右锚点镜像与 BUG-4TA5 回归用例），实际={executedCases}");
    }

    [Theory]
    [InlineData("Gameplay", "EndRunDefeatState", false)]
    [InlineData("Gameplay", "EndRunVictoryState", false)]
    [InlineData("Gameplay", "EndOfRunScreen", false)]
    [InlineData("Gameplay", "ChoiceState", true)]
    [InlineData("Gameplay", "CombatState", true)]
    [InlineData("Gameplay", "EncounterState", true)]
    [InlineData("MainMenuScene", "ChoiceState", false)]
    [InlineData("HeroSelectScene", "ChoiceState", false)]
    [InlineData("Bootstrap", "EmptyState", false)]
    public void EvaluateIsActiveInRunState_HidesHudOnSettlementAndLobby(
        string scene, string appState, bool expected)
    {
        Assert.Equal(expected, ClientLifecycleDecisionMath.EvaluateIsActiveInRunState(scene, appState));
    }
}
