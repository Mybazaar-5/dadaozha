using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Runs;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 17.9 PC 端打野战后自动跳过（AutoSkipPvePostCombat）时序回归行为单测：
/// 1. 复现原版 ReplayState.OnEnter() 内同步执行 UpdateVictoriesAndPrestige() 时，旧 Postfix 复位把 _pveReplayReady 清回 false 导致自动跳过失效的真 Bug；
/// 2. 验证异步进入（OnEnter 先返回、随后触发 UpdateVictoriesAndPrestige）仍会前置清空上局脏状态并正常就绪；
/// 3. 验证 OnEnter 期间用户主动点回放/战报触发 CancelCurrentPveAutoSkipPrefix 后，不会被 Postfix 误清回 false；
/// 4. 验证 PvP 战斗无论在 OnEnter 同步段还是 TickPveAutoSkip 实时兜底复核 _wasPVPCombat 时，绝不误跳；
/// 5. 验证 QoL.ReplayState.OnEnter 为单一挂点同时挂载 Prefix + Postfix（0 重复挂点）。
/// </summary>
public sealed class Wave179_PcAutoSkipTimingTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private readonly Wave2CLauncherAssemblyFixture _fx;

    public Wave179_PcAutoSkipTimingTests(Wave2CLauncherAssemblyFixture fx) => _fx = fx;

    private sealed class FakeReplayState
    {
        private bool _wasPVPCombat;
        private bool _exitRequested;

        public FakeReplayState(bool wasPvp, bool exitRequested = false)
        {
            _wasPVPCombat = wasPvp;
            _exitRequested = exitRequested;
        }

        public void SetWasPvp(bool wasPvp) => _wasPVPCombat = wasPvp;
        public bool ReadExitRequested() => _exitRequested;
    }

    private Type QolType => _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.QoLConvenienceModule", throwOnError: true)!;
    private Type DecisionType => _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.QoLDecisionCore", throwOnError: true)!;

    private bool GetStaticBool(string fieldName)
    {
        FieldInfo? f = QolType.GetField(fieldName, StaticAny);
        Assert.NotNull(f);
        return (bool)f!.GetValue(null)!;
    }

    private void SetStaticBool(string fieldName, bool value)
    {
        FieldInfo? f = QolType.GetField(fieldName, StaticAny);
        Assert.NotNull(f);
        f!.SetValue(null, value);
    }

    private bool EvalShouldAutoSkip(
        bool isPvp,
        bool cancelled,
        bool ready,
        bool isReplaying = false,
        bool isRecapOpen = false,
        string runStateName = "ChoiceState",
        float elapsedSeconds = 0.5f)
    {
        MethodInfo? m = DecisionType.GetMethod("ShouldAutoSkipPveReplay", StaticAny);
        Assert.NotNull(m);
        return (bool)m!.Invoke(null, new object[]
        {
            true,           // featureEnabled
            isPvp,          // isPvpCombat
            cancelled,      // cancelledByUser
            isReplaying,    // isReplaying
            isRecapOpen,    // isRecapOpen
            ready,          // isReplayReady
            false,          // isSpawningCombatCards
            false,          // isClientBusy
            false,          // hasCardsPendingRemoval
            runStateName,   // runStateName
            elapsedSeconds, // elapsedSeconds
        })!;
    }

    private void WithFakeWasPvpBinding(Action action)
    {
        FieldInfo? wasPvpCacheField = QolType.GetField("_replayWasPvpField", StaticAny);
        Assert.NotNull(wasPvpCacheField);
        object? origFieldInfo = wasPvpCacheField!.GetValue(null);
        FieldInfo fakeWasPvp = typeof(FakeReplayState).GetField("_wasPVPCombat", BindingFlags.NonPublic | BindingFlags.Instance)!;

        try
        {
            wasPvpCacheField.SetValue(null, fakeWasPvp);
            action();
        }
        finally
        {
            wasPvpCacheField.SetValue(null, origFieldInfo);
            SetStaticBool("_pveReplayReady", false);
            SetStaticBool("_pveReplayIsPvp", false);
            SetStaticBool("_pveReplayUserCancelled", false);
            SetStaticBool("_pveReplayAutoSkipTriggered", false);
        }
    }

    private void InvokeOnEnterPrefixIfPresent()
    {
        MethodInfo? prefix = QolType.GetMethod("ReplayStateOnEnterPrefix", StaticAny);
        prefix?.Invoke(null, null);
    }

    private void InvokeOnEnterPostfix(object fakeReplay)
    {
        MethodInfo? postfix = QolType.GetMethod("ReplayStateOnEnterPostfix", StaticAny);
        Assert.NotNull(postfix);
        postfix!.Invoke(null, new[] { fakeReplay });
    }

    private void InvokeUpdateVictoriesReadyPostfix()
    {
        MethodInfo? ready = QolType.GetMethod("ReplayStateReadyPostfix", StaticAny);
        Assert.NotNull(ready);
        ready!.Invoke(null, null);
    }

    private void InvokeCancelPrefix()
    {
        MethodInfo? cancel = QolType.GetMethod("CancelCurrentPveAutoSkipPrefix", StaticAny);
        Assert.NotNull(cancel);
        cancel!.Invoke(null, null);
    }

    [Fact]
    public void BugAutoSkip_SyncUpdateVictoriesInsideOnEnter_MustPreservePveReplayReadyAndAllowSkip()
    {
        WithFakeWasPvpBinding(() =>
        {
            // 1. 预置上一场残留脏态（模拟上一场为 PvP 且曾触发/取消过）
            SetStaticBool("_pveReplayReady", true);
            SetStaticBool("_pveReplayIsPvp", true);
            SetStaticBool("_pveReplayUserCancelled", true);
            SetStaticBool("_pveReplayAutoSkipTriggered", true);

            var fakeReplay = new FakeReplayState(wasPvp: true);

            // 2. 模拟原版 ReplayState.OnEnter() 完整 Harmony 生命周期：
            //    Prefix -> OnEnter 体写 _wasPVPCombat=false 并同步执行 UpdateVictoriesAndPrestige() -> OnEnter 返回触发 Postfix
            InvokeOnEnterPrefixIfPresent();
            fakeReplay.SetWasPvp(false);
            InvokeUpdateVictoriesReadyPostfix();
            InvokeOnEnterPostfix(fakeReplay);

            bool ready = GetStaticBool("_pveReplayReady");
            bool isPvp = GetStaticBool("_pveReplayIsPvp");
            bool cancelled = GetStaticBool("_pveReplayUserCancelled");
            bool triggered = GetStaticBool("_pveReplayAutoSkipTriggered");

            Assert.True(ready, "OnEnter 内同步调用 UpdateVictoriesAndPrestige 后，_pveReplayReady 不得被 OnEnter Postfix 清回 false！");
            Assert.False(isPvp, "PvE 战斗 _pveReplayIsPvp 应为 false");
            Assert.False(cancelled, "未手动取消时 _pveReplayUserCancelled 应已由 Prefix 复位为 false");
            Assert.False(triggered, "新一轮进入 ReplayState 时 _pveReplayAutoSkipTriggered 应已由 Prefix 复位为 false");
            Assert.True(EvalShouldAutoSkip(isPvp, cancelled, ready), "普通 PvE 战后就绪且超时阈值满足后应允许自动跳过");
        });
    }

    [Fact]
    public void BugAutoSkip_AsyncUpdateVictoriesAfterOnEnter_StillResetsStaleFlagsAndBecomesReady()
    {
        WithFakeWasPvpBinding(() =>
        {
            SetStaticBool("_pveReplayReady", true);
            SetStaticBool("_pveReplayIsPvp", true);
            SetStaticBool("_pveReplayUserCancelled", true);
            SetStaticBool("_pveReplayAutoSkipTriggered", true);

            var fakeReplay = new FakeReplayState(wasPvp: true);

            // 异步场景：OnEnter 在 await DisposeCurrentCards() 处挂起返回，UpdateVictoriesAndPrestige 尚未执行
            InvokeOnEnterPrefixIfPresent();
            fakeReplay.SetWasPvp(false);
            InvokeOnEnterPostfix(fakeReplay);

            Assert.False(GetStaticBool("_pveReplayReady"), "UpdateVictoriesAndPrestige 尚未触发前应为 false");
            Assert.False(GetStaticBool("_pveReplayIsPvp"), "Prefix/Postfix 应将上局残留的 PvP 标记复位为 false");
            Assert.False(GetStaticBool("_pveReplayUserCancelled"));
            Assert.False(GetStaticBool("_pveReplayAutoSkipTriggered"));

            // 随后异步续体执行 UpdateVictoriesAndPrestige
            InvokeUpdateVictoriesReadyPostfix();

            Assert.True(GetStaticBool("_pveReplayReady"));
            Assert.True(EvalShouldAutoSkip(
                GetStaticBool("_pveReplayIsPvp"),
                GetStaticBool("_pveReplayUserCancelled"),
                GetStaticBool("_pveReplayReady")));
        });
    }

    [Fact]
    public void BugAutoSkip_UserCancelsReplayOrRecapDuringOnEnter_MustNotBeResetByPostfix()
    {
        WithFakeWasPvpBinding(() =>
        {
            var fakeReplay = new FakeReplayState(wasPvp: false);

            // 模拟 OnEnter 返回前玩家已点回放/战报触发 CancelCurrentPveAutoSkipPrefix
            InvokeOnEnterPrefixIfPresent();
            InvokeUpdateVictoriesReadyPostfix();
            InvokeCancelPrefix();
            InvokeOnEnterPostfix(fakeReplay);

            bool cancelled = GetStaticBool("_pveReplayUserCancelled");
            bool ready = GetStaticBool("_pveReplayReady");
            Assert.True(cancelled, "OnEnter 期间用户取消标记不得被 ReplayStateOnEnterPostfix 清回 false！");
            Assert.False(EvalShouldAutoSkip(GetStaticBool("_pveReplayIsPvp"), cancelled, ready),
                "用户主动点回放或战报后必须取消本次自动跳过");
        });
    }

    [Fact]
    public void BugAutoSkip_PvpCombat_NeverAutoSkips_AndLiveTickFallbackDetectsWasPvpField()
    {
        WithFakeWasPvpBinding(() =>
        {
            var fakePvpReplay = new FakeReplayState(wasPvp: false);

            // 1. 常规 PvP：OnEnter 内写 _wasPVPCombat = true 并同步触发 UpdateVictoriesAndPrestige
            InvokeOnEnterPrefixIfPresent();
            fakePvpReplay.SetWasPvp(true);
            InvokeUpdateVictoriesReadyPostfix();
            InvokeOnEnterPostfix(fakePvpReplay);

            Assert.True(GetStaticBool("_pveReplayReady"));
            Assert.True(GetStaticBool("_pveReplayIsPvp"), "PvP 战斗 Postfix 必须准确读出 _wasPVPCombat = true");
            Assert.False(EvalShouldAutoSkip(
                GetStaticBool("_pveReplayIsPvp"),
                GetStaticBool("_pveReplayUserCancelled"),
                GetStaticBool("_pveReplayReady")),
                "PvP 战斗绝不允许自动跳过");

            // 2. 兜底复核：即使 _pveReplayIsPvp 曾为 false，TickPveAutoSkip 实时复核 _replayWasPvpField 也必须拦住 PvP
            SetStaticBool("_pveReplayIsPvp", false);
            MethodInfo? syncLivePvp = QolType.GetMethod("SyncLiveReplayIsPvp", StaticAny);
            Assert.NotNull(syncLivePvp);
            bool detectedPvp = (bool)syncLivePvp!.Invoke(null, new object[] { fakePvpReplay })!;
            Assert.True(detectedPvp, "TickPveAutoSkip 实时复核 _wasPVPCombat 必须识别出 PvP 战斗");
            Assert.True(GetStaticBool("_pveReplayIsPvp"));
            Assert.False(EvalShouldAutoSkip(detectedPvp, false, true));
        });
    }

    [Fact]
    public void BugAutoSkip_InstallHookContract_SingleOnEnterPatchWithPrefixAndPostfix()
    {
        string qolPath = Path.Combine(TestDataLocator.ResolveRepoRoot(), "src", "BazaarLauncher", "Modules", "QoLConvenienceModule.cs");
        string src = File.ReadAllText(qolPath, Encoding.UTF8);

        // 1. 必须存在 ReplayStateOnEnterPrefix 方法
        Assert.NotNull(QolType.GetMethod("ReplayStateOnEnterPrefix", StaticAny));

        // 2. QoL.ReplayState.OnEnter 必须仅挂载 1 次（0 重复挂点），且同时传入 prefix 与 postfix
        MatchCollection labelMatches = Regex.Matches(src, @"label\s*:\s*""QoL\.ReplayState\.OnEnter""");
        Assert.Single(labelMatches);

        int idx = labelMatches[0].Index;
        int winStart = Math.Max(0, idx - 360);
        string patchBlock = src.Substring(winStart, idx - winStart + 40);
        Assert.Contains("nameof(ReplayStateOnEnterPrefix)", patchBlock, StringComparison.Ordinal);
        Assert.Contains("nameof(ReplayStateOnEnterPostfix)", patchBlock, StringComparison.Ordinal);

        // 3. TickPveAutoSkip 必须实时兜底复核 _replayWasPvpField / SyncLiveReplayIsPvp
        int tickIdx = src.IndexOf("private void TickPveAutoSkip()", StringComparison.Ordinal);
        Assert.True(tickIdx >= 0);
        int tickEnd = src.IndexOf("private static bool VoStartIdleTimerPrefix", tickIdx, StringComparison.Ordinal);
        Assert.True(tickEnd > tickIdx);
        string tickBody = src.Substring(tickIdx, tickEnd - tickIdx);
        Assert.Contains("SyncLiveReplayIsPvp(", tickBody, StringComparison.Ordinal);
    }

    [Fact]
    public void LevelUpVisualRootGuards_BlockNonLevelUpStart_AndCleanUpOnSubsequentStateChanged()
    {
        Type patchType = _fx.LauncherAssembly.GetType("BazaarLauncher.CompatAuditPatch", throwOnError: true)!;
        MethodInfo? allowStart = patchType.GetMethod("ShouldAllowLevelUpVisualStart", StaticAny);
        MethodInfo? shouldReset = patchType.GetMethod("ShouldResetLevelUpVisualOnStateChanged", StaticAny);
        Assert.NotNull(allowStart);
        Assert.NotNull(shouldReset);

        // 1. 仅当 AppState==LevelUpState 或 Data.CurrentState==ERunState.LevelUp 时允许 StartLevelUp
        Assert.True((bool)allowStart!.Invoke(null, new object?[] { "LevelUpState", ERunState.Choice })!);
        Assert.True((bool)allowStart.Invoke(null, new object?[] { "ChoiceState", ERunState.LevelUp })!);
        Assert.False((bool)allowStart.Invoke(null, new object?[] { "ChoiceState", ERunState.Choice })!);
        Assert.False((bool)allowStart.Invoke(null, new object?[] { "EncounterState", ERunState.Encounter })!);
        Assert.False((bool)allowStart.Invoke(null, new object?[] { "CombatState", null })!);

        // 2. 首次离开 LevelUpState -> ChoiceState：正常播放退场尾段时放行自然播完，停播/到尾/仍循环/进战立即收口
        Assert.False((bool)shouldReset!.Invoke(null, new object[] { "LevelUpState", "ChoiceState", true, false, true, false })!);
        Assert.True((bool)shouldReset.Invoke(null, new object[] { "LevelUpState", "ChoiceState", true, false, false, false })!);
        Assert.True((bool)shouldReset.Invoke(null, new object[] { "LevelUpState", "ChoiceState", true, false, true, true })!);
        Assert.True((bool)shouldReset.Invoke(null, new object[] { "LevelUpState", "ChoiceState", true, true, true, false })!);
        Assert.True((bool)shouldReset.Invoke(null, new object[] { "LevelUpState", "CombatState", true, false, true, false })!);

        // 3. 已推进到后续非升级态（Choice -> Encounter / Encounter -> Choice）：若横幅仍活跃必须在 OnStateChanged 根入口收口
        Assert.True((bool)shouldReset.Invoke(null, new object[] { "ChoiceState", "EncounterState", true, false, true, false })!);
        Assert.True((bool)shouldReset.Invoke(null, new object[] { "EncounterState", "ChoiceState", true, false, true, false })!);

        // 4. 目标态为 LevelUpState 或横幅已不活跃时绝不误清
        Assert.False((bool)shouldReset.Invoke(null, new object[] { "ChoiceState", "LevelUpState", true, true, true, false })!);
        Assert.False((bool)shouldReset.Invoke(null, new object[] { "EncounterState", "ChoiceState", false, false, false, false })!);

        // 5. 校验复选框静态标题已与 Hub/副标题/Toast 统一为「自动装备已拥有闪卡」
        string nativeOptPath = Path.Combine(TestDataLocator.ResolveRepoRoot(), "src", "BazaarLauncher", "Modules", "NativeOptionsDadaozhaSection.cs");
        string nativeOptSrc = File.ReadAllText(nativeOptPath, Encoding.UTF8);
        Assert.Contains("\"自动装备已拥有闪卡\"", nativeOptSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("\"自动装备已解锁闪卡\"", nativeOptSrc, StringComparison.Ordinal);
    }
}
