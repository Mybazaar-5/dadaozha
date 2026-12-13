using System.Text.RegularExpressions;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Advisor;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 双端统一收敛架构机械化防回归契约测试套件（参见 docs/architecture/UNIFIED_CONVERGENCE_ARCHITECTURE.md）：
/// 1. Layer 1（Core）：GameData.db 全库 3400+ 模板 Tiny 属性真相源校验 + CardTagContract 官方 30 ECardTag 1:1 对齐 +
///    全生命周期（Permanent/Day/Hour/Combat/Aura）标签集合零污染、变身/融合零传染、历史脏快照自动清洗；
/// 2. Layer 2（Server）：WireProtocolReconciler 出口六大协议不变量（W1~W6）单元测试，锁死原版 GameSimHandler.cs:36 与 RerollButton.cs:89 隐式契约；
/// 3. Layer 3 &amp; Cross-Repo（Static Guards）：源码级静态扫描红线，从源头阻断退回点状补丁、重复状态钩子、1 参死反射 StopSfx 与 Android #132/裸 DobbyHook。
/// </summary>
public sealed class ArchitectureConvergenceContractTests
{
    private static string ResolveMainRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln"))
                && Directory.Exists(Path.Combine(dir.FullName, "src", "BazaarCore")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能从测试运行目录向上定位 Bazaar.sln 主仓根目录。");
    }

    private static RunState CreateMinimalRun(ERunState state = ERunState.Encounter)
    {
        var pool = SharedGameDataFixture.Shared.Pool;
        var run = new RunState
        {
            RunId = "arch_contract_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 3,
            Hour = 2,
            State = state,
            UnlockedSlots = 0b00_0011_1111,
            StartSelectionDone = true,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 50);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 3);
        return run;
    }

    // =========================================================================
    // Layer 1: CardTagContract & GameData.db 真相源契约
    // =========================================================================

    [Fact]
    public void Layer1_OfficialVisibleCardTags_MatchesVanillaECardTagEnumOneToOne()
    {
        var officialEnumNames = Enum.GetNames<ECardTag>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(officialEnumNames.Count, CardTagContract.OfficialVisibleCardTags.Count);
        foreach (var name in officialEnumNames)
        {
            Assert.True(CardTagContract.IsOfficialVisibleCardTag(name), $"官方 ECardTag.{name} 必须包含在 CardTagContract.OfficialVisibleCardTags 中");
        }

        Assert.False(CardTagContract.IsOfficialVisibleCardTag("Tiny"));
        Assert.True(CardTagContract.IsAttributeBackedStatePseudoTag("Tiny"));
        Assert.True(CardTagContract.IsAttributeBackedStatePseudoTag(" tiny "));
    }

    [Fact]
    public void Layer1_GameDataDbAllTemplates_NeverStoreTinyInTagsOrHiddenTags()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        Assert.True(repo.CardsById.Count >= 3000, "应加载全量 GameData.db 卡牌模板");

        foreach (var tpl in repo.CardsById.Values)
        {
            Assert.DoesNotContain(tpl.Tags, t => CardTagContract.IsAttributeBackedStatePseudoTag(t));
            Assert.DoesNotContain(tpl.HiddenTags, t => CardTagContract.IsAttributeBackedStatePseudoTag(t));
        }
    }

    [Fact]
    public void Layer1_TinyAcrossAllDurationsAndApis_NeverPollutesTagBagsOrLeaksAcrossTransformAndSnapshot()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var mediumTpl = repo.CardsById.Values.First(c => c.Type == "Item" && c.Size == "Medium" && c.Tags.Contains("Weapon"));
        var targetTpl = repo.CardsById.Values.First(c => c.Type == "Item" && c.Size == "Large" && !c.Tags.Contains("Weapon"));

        var card = new CardInstance(mediumTpl, CardTier.Silver, instanceId: "arch_tiny_1");

        // 覆盖全部属性周期与兼容 AddTag/ApplyAuraAddTag 入口
        card.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        card.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Day);
        card.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Hour);
        card.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Combat);
        card.AddTag("Tiny", DurationTarget.Permanent);
        card.AddTag("Tiny", DurationTarget.Day);
        card.AddTag("Tiny", DurationTarget.Hour);
        card.AddTag("Tiny", DurationTarget.Combat);
        card.ApplyAuraAddTag("Tiny");

        Assert.True(card.IsTiny);
        Assert.Equal("Small", card.EffectiveSize.ToString());
        Assert.DoesNotContain("Tiny", card.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", card.DayTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", card.HourTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", card.CombatTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", card.AuraTags, StringComparer.OrdinalIgnoreCase);

        // 变身保留：复制自定义标签 Apparel，但绝不将 Tiny 作为可见标签传染给非 Tiny 新模板
        card.AddTag("Apparel", DurationTarget.Permanent);
        var transformed = new CardInstance(targetTpl, CardTier.Silver, instanceId: "arch_trans_1");
        transformed.CopyTransformRetentionFrom(card, DurationTarget.Permanent, inheritEnchantment: true);
        Assert.Contains("Apparel", transformed.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", transformed.ExtraTags, StringComparer.OrdinalIgnoreCase);

        // 融合保留：Tiny 通过属性层正常继承，但融合后目标卡的所有 *Tags 集合依旧 0 污染
        var fusedBase = new CardInstance(targetTpl, CardTier.Gold, instanceId: "arch_fused_1");
        fusedBase.MergeFromFusedCard(card);
        Assert.True(fusedBase.IsTiny, "融合带 Tiny 属性的材料卡应通过属性层继承缩小效果");
        Assert.DoesNotContain("Tiny", fusedBase.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", fusedBase.DayTags, StringComparer.OrdinalIgnoreCase);

        // 历史脏存档兼容：即使旧存档 JSON 里残留 ExtraTags=["Tiny"]，反序列化后也必须迁移至属性层并彻底洗净 ExtraTags
        var run = CreateMinimalRun(ERunState.Choice);
        card.ExtraTags.Add("Tiny"); // 人为注入历史脏数据模拟旧快照
        var entry = new RunState.CardEntry
        {
            InstanceId = card.InstanceId,
            TemplateId = Guid.Parse(mediumTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Stash,
            Socket = EContainerSocketId.Socket_0,
        };
        entry.BindAlignedCoreCard(card);
        run.Cards[card.InstanceId] = entry;

        string json = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(json, repo);
        var restoredCore = restored.Cards[card.InstanceId].CoreCard!;
        Assert.True(restoredCore.IsTiny);
        Assert.DoesNotContain("Tiny", restoredCore.ExtraTags, StringComparer.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Layer 2: WireProtocolReconciler 六大出口不变量契约 (W1 ~ W6)
    // =========================================================================

    [Fact]
    public void Layer2_StartRunAndCommandExit_AutoReconcilesRerollCostChangedAndExhaustion()
    {
        // 1. StartRun 开局即带 0 金币刷新（如海克斯/礼物开局三选一），业务层漏发事件时自动补齐
        var startRun = CreateMinimalRun(ERunState.Encounter);
        startRun.ConfigureRerollWindow(
            cost: 0,
            remaining: 1,
            canSelectMultiple: false,
            selectionIsFree: true,
            canExit: false);
        var startOutcome = new RunEngine.Outcome();

        WireProtocolReconciler.ReconcileStartRunExit(startRun, startOutcome, runEnded: false, () => false);

        var startRerollEv = Assert.Single(startOutcome.Events.OfType<GameSimEventRunRerollCostChanged>());
        Assert.Equal(0u, startRerollEv.NewCost);

        // 2. Handle 指令同态内耗尽最后一次刷新（RerollsRemaining: 1 -> 0），业务层未手写事件时自动补发一次通知驱动客户端隐藏按钮
        var beforeExhaust = WireProtocolReconciler.WireFrameSnapshot.Capture(startRun);
        startRun.DisableRerollWindow();
        var exhaustOutcome = new RunEngine.Outcome();

        WireProtocolReconciler.ReconcileCommandExit(
            startRun,
            exhaustOutcome,
            in beforeExhaust,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);

        Assert.Single(exhaustOutcome.Events.OfType<GameSimEventRunRerollCostChanged>());
    }

    [Fact]
    public void Layer2_CommandExit_CoalescesAndAutoEmitsBoardOverriddenAndSocketsUnlocked()
    {
        var run = CreateMinimalRun(ERunState.Encounter);
        run.CurrentBoardId = "Board_Old";
        var before = WireProtocolReconciler.WireFrameSnapshot.Capture(run);

        // 模拟业务分支连续切板两次 + 解锁新卡槽，但漏发最终切板与解锁事件
        run.CurrentBoardId = "Board_Final";
        run.UnlockedSlots |= (1 << 6) | (1 << 7);

        var outcome = new RunEngine.Outcome();
        outcome.Events.Add(new GameSimEventBoardOverridden("Board_Intermediate", null));
        outcome.Events.Add(new GameSimEventBoardOverridden("Board_Final", null));

        WireProtocolReconciler.ReconcileCommandExit(
            run,
            outcome,
            in before,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);

        // W1: 同包内两条 BoardOverridden 必须折叠为最终的 1 条
        var boardEv = Assert.Single(outcome.Events.OfType<GameSimEventBoardOverridden>());
        Assert.Equal("Board_Final", boardEv.Board);

        // W4: 新增解锁的 Socket_6 / Socket_7 必须自动补发 GameSimEventSocketsUnlocked
        var unlockEv = Assert.Single(outcome.Events.OfType<GameSimEventSocketsUnlocked>());
        Assert.Equal(run.UnlockedSlots, unlockEv.UnlockedSocketsBitmask);
        Assert.Equal(EInventorySection.Hand, unlockEv.Section);
    }

    [Fact]
    public void Layer2_CommandExit_ClosesVanillaGameSimHandlerLine36StaleShelfBlindSpotAndEmptyShelfDeadlock()
    {
        var run = CreateMinimalRun(ERunState.Encounter);
        run.SelectionRules = new TSelectionContextRules { CanExit = false };

        // 帧前货架上有 2 张无主候选卡（Owner == null）
        run.Cards["shelf_old_1"] = new RunState.CardEntry
        {
            InstanceId = "shelf_old_1",
            TemplateId = Guid.NewGuid(),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        run.Cards["shelf_old_2"] = new RunState.CardEntry
        {
            InstanceId = "shelf_old_2",
            TemplateId = Guid.NewGuid(),
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = null,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_2,
        };

        var before = WireProtocolReconciler.WireFrameSnapshot.Capture(run);

        // 模拟业务分支在同态内直接清空了货架卡且仅发了 CardDealt（命中原版 GameSimHandler.cs:36 不触发 MarkStaleVisibleCardsForRemoval 的盲区）
        run.Cards.Clear();
        run.SelectionSet.Clear();
        var outcome = new RunEngine.Outcome();

        WireProtocolReconciler.ReconcileCommandExit(
            run,
            outcome,
            in before,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);

        // W5: 必须自动补发 GameSimEventCardDisposed 清除客户端残影
        var disposedIds = outcome.Events
            .OfType<GameSimEventCardDisposed>()
            .Select(e => e.InstanceId.ToString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("shelf_old_1", disposedIds);
        Assert.Contains("shelf_old_2", disposedIds);

        // W2: 空货架 Encounter 绝不允许维持 CanExit == false 锁死玩家
        Assert.True(run.SelectionRules.CanExit);
    }

    // =========================================================================
    // Layer 3 & Cross-Repo: 源码级静态红线守卫（CI / dotnet test 强门禁）
    // =========================================================================

    [Fact]
    public void ArchitectureStaticGuard_CoreServerAndLauncherHubsRemainIntactAndFreeOfRegressions()
    {
        string root = ResolveMainRepoRoot();

        // 1. CardInstance.cs 严禁重新引入向 *Tags 容器直写 "Tiny" 的污染代码
        string cardInstanceSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarCore", "Runtime", "CardInstance.cs")));
        Assert.DoesNotMatch(
            new Regex(@"\b(?:ExtraTags|DayTags|HourTags|CombatTags|AuraTags|posSet)\.Add\(\s*""Tiny""\s*\)"),
            cardInstanceSrc);

        // 2. RunEngine.cs 必须在 StartRun 与 Handle 两个唯一出口挂载 WireProtocolReconciler
        string runEngineSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "RunEngine.cs")));
        Assert.Contains("WireProtocolReconciler.ReconcileStartRunExit(", runEngineSrc, StringComparison.Ordinal);
        Assert.Contains("WireProtocolReconciler.ReconcileCommandExit(", runEngineSrc, StringComparison.Ordinal);

        // 3. PC ClientLifecycleTruth + ClientVfxAudioHygiene 必须存活且使用 2 参数 SFXPlayer.StopSfx 签名
        string ltPath = Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientLifecycleTruth.cs");
        string hyPath = Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientVfxAudioHygiene.cs");
        Assert.True(File.Exists(ltPath), "缺少 PC 统一生命周期只读真相中枢 ClientLifecycleTruth.cs");
        Assert.True(File.Exists(hyPath), "缺少 PC 统一视听生命周期清理中枢 ClientVfxAudioHygiene.cs");

        string hySrc = StripSingleLineComments(File.ReadAllText(hyPath));
        Assert.Contains("ps.Length == 2", hySrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B040.ItemVFXController.OnDestroy", hySrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B040.CardVFXController.Cleanup", hySrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B039.SoundMenuHandler.OnSceneChanged", hySrc, StringComparison.Ordinal);
        // B115 局内残留红线/沙暴双 Director 清扫 + 诊断包 7 次 PooledScrollRectBase 越界根治锚点 + #2651-B 经验条防隐形锚点
        Assert.Contains("Hygiene.B115.BazaarVFXManager.CombatPlaybackDone", hySrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B115.PooledScrollRectBase.HandleNavigation", hySrc, StringComparison.Ordinal);
        Assert.Contains("SanitizeCombatResidualVfxAndLines", hySrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B116.BoardUIController.Init", hySrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B116.BoardManager.OnPlayerPortraitPlaced", hySrc, StringComparison.Ordinal);
        Assert.Contains("ReconcilePlayerExperienceBarVisibility", hySrc, StringComparison.Ordinal);

        // #21/#23 货架纵深防线 + #2651-A 海克斯 UUIDv5 刷新同步 + #2649 主菜单胜负同步 + P0 云端上报预设同步锚点
        string w5Src = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.Wave5Stability.cs")));
        Assert.Contains("ClientLifecycleDecisionMath.IsEligibleChoiceLayoutCard", w5Src, StringComparison.Ordinal);
        string modSyncSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Core", "ModContentSyncClient.cs")));
        Assert.Contains("IsRfc4122UuidV5", modSyncSrc, StringComparison.Ordinal);
        string gameSimPatchSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.GameSim.cs")));
        Assert.Contains("OnRunConfigUpdateFromHttpClientPostfix", gameSimPatchSrc, StringComparison.Ordinal);
        Assert.Contains("ResumeVisualInitPostfix", gameSimPatchSrc, StringComparison.Ordinal);
        string hubPresetSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarHub", "Services", "HubPresetLoader.cs")));
        Assert.Contains("SyncPresetToGameAndAppData", hubPresetSrc, StringComparison.Ordinal);
        Assert.Contains("TryCacheRemoteUrlAsPresetIfAbsent", hubPresetSrc, StringComparison.Ordinal);
        string bumpScriptSrc = File.ReadAllText(
            Path.Combine(root, ".agents", "skills", "bazaar-release-pipeline", "scripts", "bump_and_package.py"));
        Assert.Contains("resolve_deploy_remote_preset", bumpScriptSrc, StringComparison.Ordinal);
        Assert.Contains("git-tracked payload/hub-presets.json absent", bumpScriptSrc, StringComparison.Ordinal);

        // PC 端 F8 最顶栏常驻一键上报云端（不再塞入社交页）+ 纯视觉换肤标注 + 默认皮与短前缀双端统一锚点 + 军师 HUD 防遮挡与 0.5x 慢放共享真值锚点
        string panelsSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.Panels.cs")));
        Assert.Contains("BtnHeaderUploadDiag", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("一键上报云端", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderExportDiag", panelsSrc, StringComparison.Ordinal);
        string extTabsSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.ExtendedTabs.cs")));
        Assert.DoesNotContain("BtnUploadDiag", extTabsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnExportDiag", extTabsSrc, StringComparison.Ordinal);
        Assert.Contains("纯视觉换肤 · 不污染榜单与镜像", extTabsSrc, StringComparison.Ordinal);
        string customVisSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "CustomContentVisualModule.cs")));
        Assert.Contains("ClientLifecycleDecisionMath.IsDefaultHeroSkinAssetName", customVisSrc, StringComparison.Ordinal);
        Assert.Contains("ClientLifecycleDecisionMath.MatchKnownHeroNameInText", customVisSrc, StringComparison.Ordinal);
        string advisorHudSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "CombatAdvisorHudModule.cs")));
        Assert.Contains("ShouldShowMonsterWinRateBadges", advisorHudSrc, StringComparison.Ordinal);
        Assert.Contains("IsPrimaryTooltipVisible", advisorHudSrc, StringComparison.Ordinal);
        Assert.Contains("/api/advisor/card-enchantments", advisorHudSrc, StringComparison.Ordinal);

        // 4. CompatAuditPatch*.cs 中 BoardManager.OnStateChanged 必须保持唯一有序合并入口（= 1）
        int onStateChangedRegistrations = 0;
        foreach (var file in Directory.GetFiles(Path.Combine(root, "src", "BazaarLauncher"), "CompatAuditPatch*.cs"))
        {
            string code = StripSingleLineComments(File.ReadAllText(file));
            onStateChangedRegistrations += Regex.Matches(code, @"label\s*:\s*""[^""]*BoardManager\.OnStateChanged[^""]*""").Count;
        }
        Assert.Equal(1, onStateChangedRegistrations);

        // 4b. Layer 1/2/3 第二轮查缺补漏契约锚点校验（B030 / #865-#872 / B032）
        string auraSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarCore", "Engine", "AuraEngine.cs")));
        Assert.Contains("ListHasActiveSelfOutOfCombatAura", auraSrc, StringComparison.Ordinal);

        string reconcilerSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "WireProtocolReconciler.cs")));
        Assert.Contains("reconcileShelfAuras", reconcilerSrc, StringComparison.Ordinal);
        Assert.Contains("AuraEngine.RecalculateAuras(p1Core, p2Core, RuleScope.OutOfCombat", runEngineSrc, StringComparison.Ordinal);

        string ltSrc = StripSingleLineComments(File.ReadAllText(ltPath));
        Assert.Contains("ReconcileCardPreviewStateBeforeTwoStepTap", ltSrc, StringComparison.Ordinal);
        Assert.Contains("_pvpOpponentTooltipData", ltSrc, StringComparison.Ordinal);
        Assert.Contains("Hygiene.B032.CardController.MainPointerUp", hySrc, StringComparison.Ordinal);
        // 防回归铁律：ShowCardTooltipController 为 async void 且二段轻触依赖原版 _cardState，严禁在 MainPointerUp / ResolveMobilePassThroughTap 同步 Prefix/Postfix 清零 _cardState
        Assert.DoesNotContain("CardControllerTwoStepTapPostfix", hySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("ReconcileCardPreviewStateAfterTwoStepTap", ltSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteCardControllerState(cardController, 0)", ltSrc, StringComparison.Ordinal);

        // 5. 若同盘存在兄弟仓 thebazaar-android，同步校验 Android 原生架构红线（含 #855-#857 Singleton<T>.Instance 静态字段门禁与 B032 对称锚点）
        string androidNativeDir = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook"));
        if (Directory.Exists(androidNativeDir))
        {
            string vrPath = Path.Combine(androidNativeDir, "bazaar_visual_reset.hpp");
            string bridgePath = Path.Combine(androidNativeDir, "bazaar_mod_bridge.cpp");
            string compatPath = Path.Combine(androidNativeDir, "bazaar_compat_patches.hpp");
            string perfPath = Path.Combine(androidNativeDir, "bazaar_mobile_perf.hpp");
            Assert.True(File.Exists(vrPath));
            Assert.True(File.Exists(bridgePath));
            Assert.True(File.Exists(compatPath));
            Assert.True(File.Exists(perfPath));

            string vrSrc = StripSingleLineComments(File.ReadAllText(vrPath));
            Assert.Contains("Hygiene.B040.ItemVFXController.OnDestroy", vrSrc, StringComparison.Ordinal);
            Assert.Contains("Hygiene.B039.SoundMenuHandler.OnSceneChanged", vrSrc, StringComparison.Ordinal);
            Assert.Contains("\"StopSfx\", 2", vrSrc, StringComparison.Ordinal);

            string bridgeSrc = StripSingleLineComments(File.ReadAllText(bridgePath));
            Assert.Contains("BindSingletonAccessor", bridgeSrc, StringComparison.Ordinal);
            Assert.Contains("ReadSingletonInstance", bridgeSrc, StringComparison.Ordinal);

            string compatSrc = StripSingleLineComments(File.ReadAllText(compatPath));
            Assert.Contains("ReconcileCardControllerPreviewStateBeforeTapAndroid", compatSrc, StringComparison.Ordinal);
            Assert.Contains("_pvpOpponentTooltipData", compatSrc, StringComparison.Ordinal);
            // 防回归铁律（#1445-#1446）：TooltipParentComponent._cardTooltipsBlocked 为 static bool，严禁按实例字段读写（会覆盖对象 klass vtable 引发 SIGSEGV）
            Assert.Contains("field_static_get_value(g_fTooltipParentCardTooltipsBlocked", compatSrc, StringComparison.Ordinal);
            Assert.Contains("field_static_set_value(g_fTooltipParentCardTooltipsBlocked", compatSrc, StringComparison.Ordinal);
            Assert.DoesNotContain("ReadBoolField(tp, g_fTooltipParentCardTooltipsBlocked", compatSrc, StringComparison.Ordinal);
            Assert.DoesNotContain("WriteBoolField(tp, g_fTooltipParentCardTooltipsBlocked", compatSrc, StringComparison.Ordinal);
            // 防回归铁律：严禁在 MainPointerUp / ResolveMobilePassThroughTap 同步 Prefix 清零 _cardState（否则二段点选永久死循环 0->1->0->1）
            Assert.DoesNotContain("WriteIntField(self, g_fCardControllerCardState, 0)", compatSrc, StringComparison.Ordinal);
            string perfSrc = StripSingleLineComments(File.ReadAllText(perfPath));
            Assert.DoesNotContain("SyncCardControllerStateOnPointerExitAndroid", perfSrc, StringComparison.Ordinal);

            // 严禁在 bazaar_mod_bridge.cpp (BindSingletonAccessor) 之外的任何头文件裸调 FindPropGetterInHierarchy(..., "Instance")
            var rawInstancePropRegex = new Regex(@"FindPropGetterInHierarchy\s*\([^,]+,\s*""Instance""\s*\)");
            foreach (var hpp in Directory.GetFiles(androidNativeDir, "*.hpp"))
            {
                string hppCode = StripSingleLineComments(File.ReadAllText(hpp));
                Assert.DoesNotMatch(rawInstancePropRegex, hppCode);
            }

            // ZeroShell 底层永不借壳红线：安卓端严禁残留 Small Gains 海克斯借壳常量
            Assert.DoesNotContain("kHextechDonorSkillGuid", bridgeSrc, StringComparison.Ordinal);
        }

        // 6. ZeroShell 底层「永不借壳」核心中枢存活与废除黑名单符号防回流
        string sciPath = Path.Combine(root, "src", "BazaarCore", "Models", "StandaloneCardIdentity.cs");
        string overlayBuilderPath = Path.Combine(root, "src", "BazaarServer", "Data", "DynamicGameDataOverlayBuilder.cs");
        Assert.True(File.Exists(sciPath), "缺少零借壳统一身份中枢 StandaloneCardIdentity.cs");
        Assert.True(File.Exists(overlayBuilderPath), "缺少服务端动态 GameData.db.zip 合成器 DynamicGameDataOverlayBuilder.cs");

        string cardPoolSrc = StripSingleLineComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Data", "CardPool.cs")));
        Assert.DoesNotContain("BuiltinVisualFallbackMap", cardPoolSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("CustomToBaseVisualId", cardPoolSrc, StringComparison.Ordinal);

        string dataL10nSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "VanillaRuntimeHotpathPatches.DataAndL10n.cs")));
        Assert.DoesNotContain("TrySynthesizeVirtualHextechCard", dataL10nSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("s_virtualHextechProtoSkillBlob", dataL10nSrc, StringComparison.Ordinal);
        Assert.Contains("TryTriggerStaticDataRefreshAsync", dataL10nSrc, StringComparison.Ordinal);
        Assert.Contains(".gamedata_extracted.meta", dataL10nSrc, StringComparison.Ordinal);

        string customRulesSrc = StripSingleLineComments(File.ReadAllText(Path.Combine(root, "src", "BazaarCore", "Models", "CustomRuleModels.cs")));
        Assert.DoesNotContain("SilverDonorSkillId", customRulesSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("GoldDonorSkillId", customRulesSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("PrismaticDonorSkillId", customRulesSrc, StringComparison.Ordinal);

        string workshopJsSrc = StripSingleLineComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "wwwroot", "workshop", "app.js")));
        Assert.DoesNotContain("DEFAULT_STEP_VISUAL", workshopJsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("DEFAULT_EVENT_VISUAL", workshopJsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("DEFAULT_ITEM_SMALL_VISUAL", workshopJsSrc, StringComparison.Ordinal);
    }

    // =========================================================================
    // Round 2 Stress-Test Contracts: B030 / #865-#872 / B041
    // =========================================================================

    [Fact]
    public void Layer1_B030_UnownedShelfSelectionCards_EvaluateSelfAurasWithoutLeakingCrossCardBuffs()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var p1 = new PlayerState("player", "Player", "Vanessa", unlockedHandSlots: 10);

        // 玩家场上有 1 把普通武器（基础伤害 > 0），零棋盘光环（验证 hasP1Aura == false 时早停门控不会误跳过货架自身光环）
        var cutlassTpl = repo.GetCard("7d270d9f-9201-4e1a-9d66-467e11d4b5c1")!;
        var playerWeapon = new CardInstance(cutlassTpl, CardTier.Bronze, "player", "p1_cutlass");
        Assert.True(p1.Hand.TryPlaceOrShift(playerWeapon, 0));
        double baseWeaponDmg = playerWeapon.GetAttribute("DamageAmount");

        // 货架候选卡 1：尖刺圆盾（Spiked Buckler，基础 Damage=0, Shield=25，TTargetCardSelf 光环 Damage += Self.Shield）
        var bucklerTpl = repo.GetCard("1cce58b4-701c-46c0-aec7-c41f81186b61")!;
        var shelfBuckler = new CardInstance(bucklerTpl, CardTier.Bronze, null, "shelf_buckler");
        Assert.Equal(0, shelfBuckler.GetAttribute("DamageAmount"));
        double bucklerShield = shelfBuckler.GetAttribute("ShieldApplyAmount");
        Assert.True(bucklerShield > 0);

        // 货架候选卡 2：广告牌（Billboard，基础 Shield=0，TTargetCardSelf 光环 Shield += Self.SellPrice * Self.Custom_0）
        var billboardTpl = repo.GetCard("18e2e46f-6419-44b3-80fa-11b13bc7b831")!;
        var shelfBillboard = new CardInstance(billboardTpl, CardTier.Gold, null, "shelf_billboard");
        shelfBillboard.PermanentAdd["SellPrice"] = 10;
        shelfBillboard.PermanentAdd["Custom_0"] = 3;

        // 货架候选卡 3：从真实 GameData.db 取一张带局外跨卡 DamageAmount 增益光环的未买货架卡，验证未购买前绝不向玩家棋盘泄漏增益
        var crossBuffTpl = repo.CardsById.Values.First(c =>
            c.Type == "Item" &&
            c.Auras.Values.Any(a =>
                a.Action?.Type == "TAuraActionCardModifyAttribute" &&
                string.Equals(a.Action.AttributeType, "DamageAmount", StringComparison.OrdinalIgnoreCase) &&
                a.Action.Target?.Type != "TTargetCardSelf"));
        var leakProbe = new CardInstance(crossBuffTpl, CardTier.Gold, null, "shelf_leak_probe");

        var shelfCards = new List<CardInstance> { shelfBuckler, shelfBillboard, leakProbe };
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 1, hour: 1, repo, selectionCards: shelfCards);

        // 货架自身派生面板属性必须精确算出，且绝不向玩家手牌武器泄漏 +999 伤害
        Assert.Equal(bucklerShield, shelfBuckler.GetAttribute("DamageAmount"));
        double expectedBillboardShield = shelfBillboard.GetAttribute("SellPrice") * shelfBillboard.GetAttribute("Custom_0");
        Assert.True(expectedBillboardShield >= 30);
        Assert.Equal(expectedBillboardShield, shelfBillboard.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(baseWeaponDmg, playerWeapon.GetAttribute("DamageAmount"));
    }

    [Fact]
    public void Layer2_PreCombatSpawnSim_ResolvesOpponentQuestRewardAndSelfAurasForPostBattleReplay()
    {
        var shared = SharedGameDataFixture.Shared;
        var run = CreateMinimalRun(ERunState.Choice);
        run.Day = 5;
        run.Hour = 6;

        // 玩家放 1 件武器参战
        const string cutlassId = "7d270d9f-9201-4e1a-9d66-467e11d4b5c1";
        var cutlassTpl = shared.Repo.GetCard(cutlassId)!;
        var p1Weapon = new CardInstance(cutlassTpl, CardTier.Gold, "player", "p1_wep") { StartSlot = 2 };
        Assert.True(run.HandGrid.TryPlaceOrShift(p1Weapon, 2));
        var p1Entry = new RunState.CardEntry
        {
            InstanceId = p1Weapon.InstanceId,
            TemplateId = Guid.Parse(cutlassId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_2,
        };
        p1Entry.BindAlignedCoreCard(p1Weapon);
        RunState.PopulateMetaFromTemplate(p1Entry, shared.Pool.Get(cutlassId), cutlassTpl);
        run.SyncEntryFromCoreCardAndDiff(p1Entry, shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[p1Entry.InstanceId] = p1Entry;

        // 构造敌方 PvP 镜像：携带已完成 Quest_1(+275 护盾光环) & Quest_2(+1 多重释放) 的丝绸围巾 + 带价值光环的广告牌
        const string silkScarfId = "aff2d8f4-528a-4229-8175-8901fcadcb70";
        const string billboardId = "18e2e46f-6419-44b3-80fa-11b13bc7b831";
        var engine = new RunEngine(run, shared.Pool, shared.Monsters, shared.LevelUps, shared.Mode, shared.Repo, new PvpGhostPool());
        var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
        shop.DealHourEncounters();

        run.PendingPvpGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "arch_scarf_billboard_ghost",
            Day = 5,
            Hero = "Pygmalien",
            Level = 6,
            HealthMax = 1500,
            Prestige = 20,
            Wins = 4,
            PoolPartition = PvpGhostPool.StandardPartition,
            Items =
            [
                new PvpGhostPool.GhostItem
                {
                    TemplateId = silkScarfId,
                    Tier = "Gold",
                    Slot = 1,
                    Width = 2,
                    Enchantment = "Radiant",
                    CompletedQuests = ["Quest_1", "Quest_2"],
                },
                new PvpGhostPool.GhostItem
                {
                    TemplateId = billboardId,
                    Tier = "Gold",
                    Slot = 3,
                    Width = 3,
                    PermanentAdd = new Dictionary<string, double> { ["SellPrice"] = 10, ["Custom_0"] = 4 },
                },
            ],
        };

        string pvpEncId = run.SelectionSet.Single(id => run.Cards[id].Type == ECardType.PvpEncounter);
        var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpEncId) });
        Assert.Null(pvpOut.Error);
        Assert.NotNull(pvpOut.CombatSpawnSim);

        // 原版 ReplayState.OnEnter() 战后直接从 CombatSpawnSim.Cards 重建对手卡牌，必须携带光环求值后的 350 护盾（75+275）与非零广告牌护盾
        var oppSpawnedIds = pvpOut.CombatSpawnSim!.Events
            .OfType<GameSimEventCardSpawned>()
            .Where(e => e.CombatantId == ECombatantId.Opponent)
            .ToList();

        var scarfSpawn = Assert.Single(oppSpawnedIds, e => e.TemplateId.ToString().Equals(silkScarfId, StringComparison.OrdinalIgnoreCase));
        var scarfSimCard = pvpOut.CombatSpawnSim.Cards[scarfSpawn.InstanceId];
        Assert.Equal(350, scarfSimCard.Attributes[ECardAttributeType.ShieldApplyAmount].Value);
        Assert.True(scarfSimCard.Attributes[ECardAttributeType.Multicast].Value >= 2, "丝绸围巾完成 Quest_2 后开战快照 Multicast 必须高于基础值 1");

        var billboardSpawn = Assert.Single(oppSpawnedIds, e => e.TemplateId.ToString().Equals(billboardId, StringComparison.OrdinalIgnoreCase));
        var billboardSimCard = pvpOut.CombatSpawnSim.Cards[billboardSpawn.InstanceId];
        Assert.True(billboardSimCard.Attributes[ECardAttributeType.ShieldApplyAmount].Value > 0);
    }

    [Fact]
    public void Layer2_B041_ChumPurchaseUpgradeSpawnsPiranha_ReconcilesCleanlyWithoutDeadlock()
    {
        var shared = SharedGameDataFixture.Shared;
        var run = CreateMinimalRun(ERunState.Encounter);
        const string chumId = "c7435ab5-dd8b-4c78-a5a4-6b2795dacaf3";
        var chumTpl = shared.Repo.GetCard(chumId)!;

        // 玩家手牌已有 1 张青铜鱼饵（Chum）
        var ownedCore = new CardInstance(chumTpl, CardTier.Bronze, "player", "p1_chum") { StartSlot = 0 };
        Assert.True(run.HandGrid.TryPlaceOrShift(ownedCore, 0));
        var ownedEntry = new RunState.CardEntry
        {
            InstanceId = ownedCore.InstanceId,
            TemplateId = Guid.Parse(chumId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        ownedEntry.BindAlignedCoreCard(ownedCore);
        RunState.PopulateMetaFromTemplate(ownedEntry, shared.Pool.Get(chumId), chumTpl);
        run.SyncEntryFromCoreCardAndDiff(ownedEntry, shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[ownedEntry.InstanceId] = ownedEntry;

        // 货架上摆第 2 张青铜鱼饵供购买融合升银并触发升级衍生食人鱼（Piranha）
        var shelfCore = new CardInstance(chumTpl, CardTier.Bronze, null, "shelf_chum");
        var shelfEntry = new RunState.CardEntry
        {
            InstanceId = shelfCore.InstanceId,
            TemplateId = Guid.Parse(chumId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = null,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        shelfEntry.BindAlignedCoreCard(shelfCore);
        RunState.PopulateMetaFromTemplate(shelfEntry, shared.Pool.Get(chumId), chumTpl);
        run.SyncEntryFromCoreCardAndDiff(shelfEntry, shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        shelfEntry.Attributes[ECardAttributeType.BuyPrice] = 2;
        run.Cards[shelfEntry.InstanceId] = shelfEntry;
        run.SelectionSet.Add(shelfEntry.InstanceId);

        var engine = new RunEngine(run, shared.Pool, shared.Monsters, shared.LevelUps, shared.Mode, shared.Repo, new PvpGhostPool());
        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfEntry.InstanceId),
        });

        Assert.Null(buyOut.Error);
        Assert.Equal(ETier.Silver, run.Cards[ownedEntry.InstanceId].Tier);
        Assert.False(run.Cards.ContainsKey(shelfEntry.InstanceId));
        Assert.True(
            run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item) >= 2,
            "鱼饵（Chum）升级至白银时必须成功衍生食人鱼并保持协议出口一致");
    }

    [Fact]
    public void Layer3_AdvisorCardEnchantments_ReturnsLocalizedAllEnchantmentsAndHandlesUnknownCard()
    {
        var shared = SharedGameDataFixture.Shared;
        var advisor = new AdvisorService(new SessionStore());

        // Cutlass（弯刀）在真实 GameData.db 中拥有多条官方附魔，返回必须按标准顺序且全带非空中文名与中文效果摘要
        const string cutlassId = "7d270d9f-9201-4e1a-9d66-467e11d4b5c1";
        var (status, resp) = advisor.GetCardEnchantments(accountId: null, templateId: cutlassId, tierRaw: "Gold", fallbackRepo: shared.Repo);

        Assert.Equal(200, status);
        Assert.True(resp.Ok);
        Assert.Equal(cutlassId, resp.TemplateId, ignoreCase: true);
        Assert.Equal("Gold", resp.Tier);
        Assert.False(string.IsNullOrWhiteSpace(resp.CardName));
        Assert.True(resp.Enchantments.Count >= 8, $"弯刀应返回 >=8 种附魔一览，实际 {resp.Enchantments.Count}");
        Assert.All(resp.Enchantments, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Type));
            Assert.False(string.IsNullOrWhiteSpace(e.NameZh));
            Assert.False(string.IsNullOrWhiteSpace(e.Summary));
        });

        // 未知卡牌返回 404，空 templateId 返回 400
        var (status404, resp404) = advisor.GetCardEnchantments(null, "00000000-0000-0000-0000-000000000000", null, shared.Repo);
        Assert.Equal(404, status404);
        Assert.False(resp404.Ok);

        var (status400, resp400) = advisor.GetCardEnchantments(null, " ", null, shared.Repo);
        Assert.Equal(400, status400);
        Assert.False(resp400.Ok);

        // 核验 AdvisorEndpoints 已暴露共享路由 /api/advisor/card-enchantments
        string endpointsSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(ResolveMainRepoRoot(), "src", "BazaarServer", "Advisor", "AdvisorEndpoints.cs")));
        Assert.Contains("/api/advisor/card-enchantments", endpointsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void BugSur7_PendingExperienceStorageGuard_And_L1LockReset_AreConvergedAcrossPcAndAndroid()
    {
        string root = ResolveMainRepoRoot();

        // 1. PC 端 Layer 3：严禁无条件直拦 ExperienceBarController.HasPendingExperience()，必须经由统一中枢超期/孤儿自愈 + L1 解锁
        string pcGuard = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.LevelUpStashGuard.cs")));
        string pcTruth = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientLifecycleTruth.cs")));
        string pcVr = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "VisualQuickResetModule.cs")));

        Assert.Contains("EvaluatePendingExperienceStorageBlock", pcGuard, StringComparison.Ordinal);
        Assert.Contains("HasActiveDisableStashSequence", pcGuard, StringComparison.Ordinal);
        Assert.Contains("TrySyncStaleExperienceBarIfIdle", pcGuard, StringComparison.Ordinal);
        Assert.Contains("ShouldBlockOpeningStorageForPendingExperience", pcTruth, StringComparison.Ordinal);
        Assert.Contains("ShouldAutoSyncStaleExperienceBar", pcTruth, StringComparison.Ordinal);
        Assert.Contains("ResetBoardInteractionAndStorageLocksForL1", pcTruth, StringComparison.Ordinal);
        Assert.Contains("ResetBoardInteractionAndStorageLocksForL1", pcVr, StringComparison.Ordinal);

        // 2. 安卓端 Layer 3 1:1 对称契约（同盘存在兄弟仓时强制校验）
        string androidNativeDir = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook"));
        if (Directory.Exists(androidNativeDir))
        {
            string compatSrc = StripSingleLineComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_compat_patches.hpp")));
            string vrSrc = StripSingleLineComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_visual_reset.hpp")));

            Assert.Contains("EvaluatePendingExperienceStorageBlockAndroid", compatSrc, StringComparison.Ordinal);
            Assert.Contains("SyncExperienceBarCurrentXpIfIdleAndroid", compatSrc, StringComparison.Ordinal);
            Assert.Contains("HasActiveDisableStashBehaviourSequenceAndroid", compatSrc, StringComparison.Ordinal);
            Assert.Contains("ResetStaleInputAndDialogLocksForL1Android", compatSrc, StringComparison.Ordinal);
            Assert.Contains("s_currentXP", compatSrc, StringComparison.Ordinal);
            Assert.Contains("_cachedExperienceGained", compatSrc, StringComparison.Ordinal);
            Assert.Contains("SyncExperienceBarCurrentXpIfIdleAndroid", vrSrc, StringComparison.Ordinal);
            Assert.Contains("EncounterChoicesToStash", vrSrc, StringComparison.Ordinal);
            Assert.Contains("ResetStaleInputAndDialogLocksForL1Android", vrSrc, StringComparison.Ordinal);
        }
    }

    private static string StripSingleLineComments(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length);
        foreach (var line in source.Split('\n'))
        {
            int idx = line.IndexOf("//", StringComparison.Ordinal);
            sb.AppendLine(idx >= 0 ? line[..idx] : line);
        }
        return sb.ToString();
    }
}
