using BazaarLauncher.Core;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// v18.2 PC 端（BazaarLauncher）20.x → 21.1 全量语义 Diff 行为回归测试：
/// 覆盖 P0 #1-#8 与 P1 #9-#13 全部核心语义不变量（零 Unity 依赖，纯行为验证）。
/// </summary>
public sealed class Wave21_LauncherSemanticParityTests
{
    // ── P0 #1：BUG-RYJT / BUG-GNLH 回放翻桌 + 21.1 ShowRecapView 并行造卡竞态 ──

    [Theory]
    // inReplay, exitReq, isFlipped, isRecapOpen, isReplaying -> expectedAllow
    [InlineData(true, false, true, false, true, true)]    // 21.1 ReplayState.Replay 翻桌调用 FlipSocketsAndCarpet -> ShowAlternate 必须放行
    [InlineData(true, false, true, true, false, true)]    // Recap 打开且翻桌 -> 放行
    [InlineData(true, false, false, true, false, true)]   // 20.x Recap 打开 -> 放行
    [InlineData(true, false, false, false, true, false)]  // Replay 结束翻回正面（IsBoardFlipped==false）-> 拦截异常 ShowAlternate
    [InlineData(true, false, false, false, false, false)] // 静止 ReplayState 未翻桌未开 Recap -> 拦截
    [InlineData(true, true, true, true, true, false)]     // 正在退出 ReplayState（_exitRequested==true）-> 拦截
    [InlineData(false, false, true, true, true, false)]   // 已离开 ReplayState -> 拦截
    public void P0_1_BoardDeckShowAlternate_AllowsActiveFlippedReplayAndRecapOnly(
        bool isInReplayState,
        bool isReplayExitRequested,
        bool isBoardFlipped,
        bool isRecapViewOpen,
        bool isReplaying,
        bool expectedAllow)
    {
        Assert.Equal(
            expectedAllow,
            ClientLifecycleDecisionMath.ShouldAllowBoardDeckShowAlternate(
                isInReplayState,
                isReplayExitRequested,
                isBoardFlipped,
                isRecapViewOpen,
                isReplaying));
    }

    [Theory]
    // hasTaskField, taskInFlight, legacyInFlight, isRecapOpen, elapsed -> expectedLoading
    [InlineData(true, true, false, true, 0.2f, true)]     // 21.1 FlipBoard 后 _recapCardsBuildTask 仍在途 -> 仍判加载中
    [InlineData(true, true, true, true, 5.0f, true)]      // 21.1 任务仍在途优先于超时
    [InlineData(true, false, true, true, 0.3f, false)]    // 21.1 造卡任务完成且 IsRecapViewOpen=true -> 立即解锁不卡 4.5s
    [InlineData(true, false, true, false, 0.2f, true)]    // 21.1 关闭背包延迟期（尚未 IsRecapViewOpen）-> 保持防重入锁
    [InlineData(true, false, true, false, 5.0f, false)]   // 21.1 极端异常超时 -> 安全兜底解锁
    [InlineData(false, false, true, true, 0.5f, true)]    // 20.x 无 _recapCardsBuildTask 字段 -> 沿用 legacy 锁
    [InlineData(false, false, false, true, 0.5f, false)]  // 20.x FlipBoard 后释放 -> 解锁
    public void P0_1_ShowRecapView_21_1_BuildTaskInFlightTruthTable(
        bool hasRecapBuildTaskField,
        bool isRecapBuildTaskInFlight,
        bool legacyShowRecapInFlight,
        bool isRecapViewOpen,
        float elapsedSec,
        bool expectedLoading)
    {
        Assert.Equal(
            expectedLoading,
            ClientLifecycleDecisionMath.EvaluateRecapViewLoadingInFlight(
                hasRecapBuildTaskField,
                isRecapBuildTaskInFlight,
                legacyShowRecapInFlight,
                isRecapViewOpen,
                elapsedSec));
    }

    // ── P0 #4：VOPlayer.LateCardAudioLoad 静态→实例 + SoundManager.AddBank 4→3 参 ──

    [Theory]
    // hasField, isStatic, hasLoadVoAsync, hasPlayWhenLoaded, addBankParams -> expectedEnableLegacy
    [InlineData(true, true, false, false, 4, true)]   // 20.x 原版 -> 启用旧同步 VO 拦截与 4 参 AddBank 预载
    [InlineData(true, false, true, true, 3, false)]   // 21.1 原版（实例字段 + 原生异步 + 3 参 AddBank）-> 优雅停用
    [InlineData(true, false, false, false, 4, false)] // 仅 LateCardAudioLoad 变实例字段 -> 停用防静态 NRE
    [InlineData(true, true, true, false, 4, false)]   // 存在 LoadVOBankAsync -> 停用
    [InlineData(true, true, false, true, 4, false)]   // 存在 PlayVOWhenLoaded -> 停用
    [InlineData(true, true, false, false, 3, false)]  // AddBank 为 3 参 -> 停用防 TargetParameterCountException
    [InlineData(false, false, false, false, 4, false)]
    public void P0_4_Legacy20xVoSyncGuard_AutoDisablesOn21_1(
        bool hasField,
        bool isStatic,
        bool hasLoadVoAsync,
        bool hasPlayWhenLoaded,
        int addBankParams,
        bool expectedEnableLegacy)
    {
        Assert.Equal(
            expectedEnableLegacy,
            ClientLifecycleDecisionMath.ShouldEnableLegacy20xVoSyncGuard(
                hasField,
                isStatic,
                hasLoadVoAsync,
                hasPlayWhenLoaded,
                addBankParams));
    }

    // ── P0 #7：CardGemGroupBase 原生 _useMultiRowLayout 让权 ──

    [Theory]
    // useMultiRow, hasMultiRows, hasSmallRules, matchesRule, slotWidth, count -> expectedYield
    [InlineData(false, false, false, false, 1, 4, false)] // 20.x 或未开 _useMultiRowLayout -> 由补丁排双排
    [InlineData(true, true, false, false, 1, 4, true)]    // 21.1 已原生排多排（BottomRowZOffset < 0）-> 直接让权
    [InlineData(true, true, true, true, 1, 5, true)]      // 21.1 桌面规则命中 5 宝石 -> 让权
    [InlineData(true, false, true, false, 1, 3, true)]    // 21.1 桌面有规则时 Small 3 枚原生走单排 Small -> 让权
    [InlineData(true, false, true, false, 1, 6, false)]   // 21.1 桌面规则未覆盖 Small 6 枚极端附魔 -> 补丁兜底
    [InlineData(true, false, false, false, 2, 5, true)]   // 21.1 无桌面规则时 Medium 5 枚原生走 Medium 尺寸 -> 让权
    [InlineData(true, false, false, false, 2, 6, true)]   // 21.1 无桌面规则时 Medium 6 枚原生走 3+3 多排 -> 让权
    [InlineData(true, false, false, false, 3, 7, false)]  // 21.1 Large 7 枚超出原版规则 -> 补丁兜底
    public void P0_7_CardGemLayout_YieldsToVanilla21_1MultiRowWhenCovered(
        bool useMultiRow,
        bool hasMultiRows,
        bool hasSmallRules,
        bool matchesRule,
        int slotWidth,
        int visibleGemCount,
        bool expectedYield)
    {
        Assert.Equal(
            expectedYield,
            ClientLifecycleDecisionMath.ShouldYieldToVanillaMultiRowGemLayout(
                useMultiRow,
                hasMultiRows,
                hasSmallRules,
                matchesRule,
                slotWidth,
                visibleGemCount));
    }

    // ── P1 #9：#6595 事件快捷刷新按 SelectionSet 服务端权威顺序排布 ──

    [Fact]
    public void P1_9_ChoiceEntriesSort_UsesAuthoritativeSelectionSetOrderOverLocalXAndInstanceId()
    {
        // 模拟服务端 SelectionSet 权威顺序：[enc_c, enc_a, enc_b]，但本地旧坐标与字典序完全相反
        var items = new List<(string Id, int SelIdx, float LocalX)>
        {
            ("enc_b", 2, -5.0f),
            ("enc_a", 1, 0.0f),
            ("enc_c", 0, 5.0f),
        };

        items.Sort((a, b) => ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
            a.SelIdx, b.SelIdx, a.LocalX, b.LocalX, a.Id, b.Id));

        Assert.Equal(new[] { "enc_c", "enc_a", "enc_b" }, items.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void P1_9_ChoiceEntriesSort_FallsBackToLocalXAndInstanceIdWhenNotInSelectionSet()
    {
        var items = new List<(string Id, int SelIdx, float LocalX)>
        {
            ("card_z", -1, 2.0f),
            ("card_b", -1, -2.0f),
            ("card_a", -1, -2.0f),
            ("card_sel", 0, 9.0f),
        };

        items.Sort((a, b) => ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
            a.SelIdx, b.SelIdx, a.LocalX, b.LocalX, a.Id, b.Id));

        Assert.Equal(new[] { "card_sel", "card_a", "card_b", "card_z" }, items.Select(x => x.Id).ToArray());
    }

    // ── P1 #10：LegendRenderer.RenderLegend 非升级副卡图例保护 ──

    [Theory]
    [InlineData(true, true, true, true, true)]    // SecondaryUpgradeTooltip 走主卡托盘分支 -> 清理副卡自身 _tray
    [InlineData(true, true, true, false, false)]  // 非升级副卡（Default / PedestalUpgradeTooltip）走自身 _tray -> 绝不误清！
    [InlineData(true, true, false, true, false)]  // 词条图例开关关闭 -> 走自身 _tray -> 不清
    [InlineData(false, true, true, true, false)]  // 无主卡控制器 -> 走自身 _tray -> 不清
    [InlineData(true, false, true, true, false)]  // 主卡无托盘组件 -> 走自身 _tray -> 不清
    public void P1_10_LegendRenderer_OnlyClearsSecondaryTrayForSecondaryUpgradeMode(
        bool hasPrimary,
        bool hasPrimaryTray,
        bool legendEnabled,
        bool isSecondaryUpgradeMode,
        bool expectedClear)
    {
        Assert.Equal(
            expectedClear,
            ClientLifecycleDecisionMath.ShouldClearSecondaryLegendTrayAfterRender(
                hasPrimary, hasPrimaryTray, legendEnabled, isSecondaryUpgradeMode));
    }

    // ── P1 #12：LoadBoardStatePresentation 21.1 常规同步去噪 ──

    [Theory]
    // noEnc, hardNonPres, staleMismatch, stalePedOut, dirtySo, livePres, isLoading -> expectedShortCircuit
    [InlineData(true, true, false, false, false, false, false, false)]  // 21.1 ChoiceState/CombatState 常规干净同步 -> 静默放行不打告警不扫场景
    [InlineData(false, true, false, false, false, false, false, false)] // 21.1 CombatState 常规干净同步 -> 静默放行
    [InlineData(true, true, false, false, true, false, false, true)]    // 存在残留脏 _encounterAssetDataSO -> 拦截清理
    [InlineData(true, true, false, false, false, true, false, true)]    // 存在残留活体 BoardStatePresentation -> 拦截清理
    [InlineData(true, true, false, false, false, false, true, true)]    // 存在在途 IsBoardStatePresentationLoading -> 拦截作废
    [InlineData(false, false, true, false, false, false, false, true)]  // SO GUID 与当前遭遇失配 -> 拦截清理
    [InlineData(false, false, false, true, false, false, false, true)]  // 非祭坛态挂载祭坛 SO -> 拦截清理
    [InlineData(false, false, false, false, true, true, true, false)]   // 合法祭坛态正常加载 -> 放行
    public void P1_12_LoadBoardStatePresentation_SilentlyPassesCleanRegularSync(
        bool noEncounter,
        bool inHardNonPres,
        bool staleMismatch,
        bool stalePedestalOutside,
        bool hasDirtySo,
        bool hasLivePres,
        bool isLoading,
        bool expectedShortCircuit)
    {
        Assert.Equal(
            expectedShortCircuit,
            ClientLifecycleDecisionMath.ShouldShortCircuitLoadBoardStatePresentation(
                noEncounter,
                inHardNonPres,
                staleMismatch,
                stalePedestalOutside,
                hasDirtySo,
                hasLivePres,
                isLoading));
    }

    // ── P1 #13c：CombatPatch 尊重 21.1 锦标赛观战追帧 ──

    [Theory]
    [InlineData(true, true, true)]   // 观战落后且原版返回 true -> 尊重追帧不被本地 1x 覆盖
    [InlineData(false, true, false)] // 原版返回 false -> 按用户设置处理
    [InlineData(true, false, false)] // 非观战落后（如首战快进）-> 按用户设置处理
    [InlineData(false, false, false)]
    public void P1_13_CombatPatch_RespectsVanillaSpectatorCatchUpFastForward(
        bool vanillaResult,
        bool isObservedBehind,
        bool expectedRespect)
    {
        Assert.Equal(
            expectedRespect,
            ClientLifecycleDecisionMath.ShouldRespectVanillaFastForwardCatchUp(vanillaResult, isObservedBehind));
    }

    // ── P0 #5（真机复验追修）：21.1 EncounterPicker 正常播退场动画期间绝不被 1.5s/2.0s 看门狗误杀 ──

    [Theory]
    // has21CompleteExit, anyPlayingDir, elapsedSec, legacyThreshold, hardCap -> expectedTrigger
    [InlineData(true, true, 1.5, 1.5, 8.0, false)]   // 21.1 playable 正在正常播退场，1.5s 绝不误报 PICKER_DEADLOCK_BROKEN
    [InlineData(true, true, 2.0, 2.0, 8.0, false)]   // 21.1 QoL 2.0s 阈值也不误杀活体退场动画
    [InlineData(true, true, 7.9, 1.5, 8.0, false)]   // 未达 8s 硬上限前持续放行
    [InlineData(true, true, 8.0, 1.5, 8.0, true)]    // 超过 8s 硬上限仍保留最终兜底
    [InlineData(true, false, 1.49, 1.5, 8.0, false)] // 21.1 Director 已停播未达 1.5s -> 暂不触发
    [InlineData(true, false, 1.5, 1.5, 8.0, true)]   // 21.1 Director 已停播真卡死达 1.5s -> 触发自愈
    [InlineData(false, true, 1.5, 1.5, 8.0, true)]   // 20.x 无原生 CompleteExit -> 维持 1.5s 死锁兜底
    [InlineData(false, false, 2.0, 2.0, 8.0, true)]  // 20.x QoL 2.0s -> 维持兜底
    public void P0_5_EncounterPickerDeadlockSelfHeal_ProtectsLivePlaying21_1ExitDirector(
        bool has21CompleteExit,
        bool anyPlayingDir,
        double elapsedSec,
        double legacyThresholdSec,
        double playingHardCapSec,
        bool expectedTrigger)
    {
        Assert.Equal(
            expectedTrigger,
            ClientLifecycleDecisionMath.ShouldTriggerEncounterPickerDeadlockSelfHeal(
                has21CompleteExit,
                anyPlayingDir,
                elapsedSec,
                legacyThresholdSec,
                playingHardCapSec));
    }
}
