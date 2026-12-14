using System.Text.RegularExpressions;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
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

        // PC 端 F8 最顶栏常驻 5 键（1:1 对齐 Android：[上报] [大厅] [贴边/回球] [设置] [收起]，严禁塞入社交页）+ 纯视觉换肤标注 + 默认皮与短前缀双端统一锚点 + 军师 HUD 防遮挡与 0.5x 慢放共享真值锚点
        string panelsSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.Panels.cs")));
        Assert.Contains("BtnHeaderUploadDiag", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"上报\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderReturnLobby", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnModalDockToggle", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderSettings", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnDiagResultExportLocal", panelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnHeaderExportDiag", panelsSrc, StringComparison.Ordinal);
        string extTabsSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.ExtendedTabs.cs")));
        Assert.DoesNotContain("BtnUploadDiag", extTabsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnExportDiag", extTabsSrc, StringComparison.Ordinal);
        Assert.Contains("纯视觉换肤", extTabsSrc, StringComparison.Ordinal);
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

    // =========================================================================
    // Layer 4 (v17): Rule F 双端功能/入口同构清单契约 & Rule G 内置 Mod 严格数据契约
    // =========================================================================

    [Fact]
    public void RuleF_CrossPlatformFeatureAndEntryParity_AndPlayerStateFactoryConvergence()
    {
        string root = ResolveMainRepoRoot();

        // ① 最顶栏常驻 5 键日志上报（PC + Android 1:1 对齐顶栏直达，严禁落入社交页）
        string pcPanelsSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.Panels.cs")));
        string pcExtTabsSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.ExtendedTabs.cs")));
        Assert.Contains("BtnHeaderUploadDiag", pcPanelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"上报\"", pcPanelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderSettings", pcPanelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnHeaderExportDiag", pcPanelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnUploadDiag", pcExtTabsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnExportDiag", pcExtTabsSrc, StringComparison.Ordinal);

        // ② 原生设置页「大盗扎」入口（PC 克隆原生 Prefab + 高分 Canvas 自适应锚点，禁止回流土黄卡片）
        string pcNativeOptSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "NativeOptionsDadaozhaSection.cs")));
        Assert.Contains("NavTabDisplayTitle = \"大盗扎\"", pcNativeOptSrc, StringComparison.Ordinal);
        Assert.Contains("TryInjectIntoScrollSpy", pcNativeOptSrc, StringComparison.Ordinal);
        Assert.Contains("FitLeftNavItemsInsideContainer", pcNativeOptSrc, StringComparison.Ordinal);
        Assert.Contains("ReferenceLabelFontSize", pcNativeOptSrc, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"\bCreateCard\s*\("), pcNativeOptSrc);
        Assert.DoesNotMatch(new Regex(@"\bColCardBg\b"), pcNativeOptSrc);
        Assert.DoesNotMatch(new Regex(@"\bSetAsLastSibling\s*\(\s*\)"), pcNativeOptSrc);

        // ③ X-GameData-ETag 动态热刷新对称锚点（PC 端）
        string pcModSyncSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Core", "ModContentSyncClient.cs")));
        string pcDataL10nSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "VanillaRuntimeHotpathPatches.DataAndL10n.cs")));
        Assert.Contains("\"X-GameData-ETag\"", pcModSyncSrc, StringComparison.Ordinal);
        Assert.Contains("gameDataEtag", pcModSyncSrc, StringComparison.Ordinal);
        Assert.Contains("TryTriggerStaticDataRefreshAsync", pcDataL10nSrc, StringComparison.Ordinal);
        Assert.Contains(".gamedata_extracted.meta", pcDataL10nSrc, StringComparison.Ordinal);

        // ④ PlayerStateFactory 在 BazaarServer 唯一收口（豁免 PlayerStateFactory.cs 与 CombatJitWarmup.cs）
        string serverDir = Path.Combine(root, "src", "BazaarServer");
        string factoryPath = Path.Combine(serverDir, "Game", "PlayerStateFactory.cs");
        Assert.True(File.Exists(factoryPath), "缺少 Layer 1 唯一构造收口中枢 src/BazaarServer/Game/PlayerStateFactory.cs");
        string factorySrc = StripComments(File.ReadAllText(factoryPath));
        Assert.Contains("public static class PlayerStateFactory", factorySrc, StringComparison.Ordinal);
        Assert.Contains("ComputeEffectiveMaxEnchantmentSlots", factorySrc, StringComparison.Ordinal);

        var rawPlayerStateRegex = new Regex(@"\bnew\s+PlayerState\s*\(");
        var exemptNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PlayerStateFactory.cs",
            "CombatJitWarmup.cs",
        };
        var rawPlayerStateViolations = new List<string>();
        foreach (string csFile in Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, csFile).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string fname = Path.GetFileName(csFile);
            if (exemptNames.Contains(fname))
            {
                continue;
            }
            string clean = StripComments(File.ReadAllText(csFile));
            if (rawPlayerStateRegex.IsMatch(clean))
            {
                rawPlayerStateViolations.Add(rel);
            }
        }
        Assert.True(
            rawPlayerStateViolations.Count == 0,
            "BazaarServer 业务代码严禁裸 new PlayerState(，必须经由 PlayerStateFactory 构造；违规文件："
            + string.Join(", ", rawPlayerStateViolations));

        // ⑤ Android 端对称同构清单契约（同盘存在兄弟仓时强制校验）
        string androidRoot = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android"));
        if (Directory.Exists(androidRoot))
        {
            string javaDir = Path.Combine(androidRoot, "launcher-java", "com", "bazaar", "selfhosted");
            string overlayJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarInAppOverlay.java")));
            string settingsJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarNativeSettingsDialog.java")));
            string syncJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarModSyncBridge.java")));
            string consoleHtml = File.ReadAllText(Path.Combine(androidRoot, "assets", "bazaar_console.html"));
            string nativeBridgeCpp = StripComments(File.ReadAllText(Path.Combine(androidRoot, "native-hook", "bazaar_mod_bridge.cpp")));

            // Android 最顶栏常驻一键上报（严禁落入社交页）
            Assert.Contains("btnTopUploadDiag", overlayJava, StringComparison.Ordinal);
            Assert.Contains("onTopBarUploadDiagClicked", overlayJava, StringComparison.Ordinal);
            Assert.Contains("topBar.addView(btnTopUploadDiag)", overlayJava, StringComparison.Ordinal);
            Assert.DoesNotContain("BtnUploadDiag", consoleHtml, StringComparison.Ordinal);

            // Android 原生设置页「大盗扎」入口
            Assert.Contains("BazaarNativeSettingsDialog.show(", overlayJava, StringComparison.Ordinal);
            Assert.Contains("setOpenNativeSettingsListener", overlayJava, StringComparison.Ordinal);
            Assert.Contains("大盗扎设置", settingsJava, StringComparison.Ordinal);
            Assert.Contains("promptAndUploadDiagnostics", settingsJava, StringComparison.Ordinal);
            Assert.Contains("onNativeOpenSettingsDialog", syncJava, StringComparison.Ordinal);

            // Android X-GameData-ETag 动态热刷新对称锚点
            Assert.Contains("\"X-GameData-ETag\"", syncJava, StringComparison.Ordinal);
            Assert.Contains("observeGameDataEtag", syncJava, StringComparison.Ordinal);
            Assert.Contains("TriggerStaticDataRefreshIfNeeded", nativeBridgeCpp, StringComparison.Ordinal);

            // ⑥ Android 端 S029 背包内物品军师替换预览同构与防回归守卫
            string fusionHpp = StripComments(File.ReadAllText(Path.Combine(androidRoot, "native-hook", "bazaar_qol_fusion.hpp")));
            string fusionHudJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarFusionHudView.java")));
            Assert.Contains("IsPlayerStashItemCard", fusionHpp, StringComparison.Ordinal);
            Assert.Contains("\"StashItem\"", fusionHpp, StringComparison.Ordinal);
            Assert.Contains("storageMismatch", fusionHpp, StringComparison.Ordinal);
            Assert.DoesNotContain("|| st.isStorageOpen ||", fusionHpp, StringComparison.Ordinal);
            Assert.Contains("\"StashItem\"", fusionHudJava, StringComparison.Ordinal);
            Assert.Contains("\"actionNote\"", fusionHudJava, StringComparison.Ordinal);
            Assert.Contains("\"actionKind\"", fusionHudJava, StringComparison.Ordinal);
        }

        // ⑥ 服务端 + PC 端 S029 背包内物品军师替换预览同构契约
        string advisorSrvSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Advisor", "AdvisorService.cs")));
        string pcAdvisorHudSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "CombatAdvisorHudModule.cs")));
        Assert.Contains("\"StashItem\"", advisorSrvSrc, StringComparison.Ordinal);
        Assert.Contains("ActionNote", advisorSrvSrc, StringComparison.Ordinal);
        Assert.Contains("ActionKind", advisorSrvSrc, StringComparison.Ordinal);
        Assert.Contains("ComputeSingleCardFingerprint", advisorSrvSrc, StringComparison.Ordinal);
        Assert.Contains("IsStrictlyPlayerStashItemCard", pcAdvisorHudSrc, StringComparison.Ordinal);
        Assert.Contains("\"StashItem\"", pcAdvisorHudSrc, StringComparison.Ordinal);
        Assert.Contains("\"actionNote\"", pcAdvisorHudSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RuleG_BuiltinModsStrictDataContract_ZeroUnknownFieldsBlankTooltipsOrBlankMonsters()
    {
        var shared = SharedGameDataFixture.Shared;
        string modsDir = Path.Combine(ResolveMainRepoRoot(), "mods");
        Assert.True(Directory.Exists(modsDir), $"未找到内置 Mod 目录：{modsDir}");

        var (packages, scanIssues) = ModLoader.ScanDirectory(modsDir);
        Assert.True(packages.Count >= 3, $"期望至少扫描到 3 个内置 Mod，实际={packages.Count}");

        var scanErrors = scanIssues
            .Where(i => i.Severity == ModValidationSeverity.Error)
            .Select(i => $"{i.ModId}:{i.Code}:{i.Message}")
            .ToList();
        Assert.True(scanErrors.Count == 0, "扫描 mods/** 出现解析错误：" + string.Join(" | ", scanErrors));

        var (_, validationIssues, _) = ModValidator.ValidateAndSort(packages, shared.Repo, shared.ValidCardIds);

        // 1. 0 未知顶层 JSON 字段（含 UNKNOWN_SCHEMA_FIELD 与 UNSUPPORTED_LEGACY_FIELD，不论 Warning 还是 Error）
        var unknownFieldIssues = validationIssues
            .Where(i => string.Equals(i.Code, "UNKNOWN_SCHEMA_FIELD", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(i.Code, "UNSUPPORTED_LEGACY_FIELD", StringComparison.OrdinalIgnoreCase))
            .Select(i => $"{i.ModId}/{i.TargetId}: {i.Code} - {i.Message}")
            .ToList();
        Assert.True(
            unknownFieldIssues.Count == 0,
            "mods/** 存在未知/已废弃顶层 JSON 字段（易被 System.Text.Json 静默丢弃）：\n" + string.Join("\n", unknownFieldIssues));

        // 2. 0 空白 Item/Skill 有效词条（经 ModValidator Gate 7 + 直接字段双保险校验）
        var blankTooltipIssues = validationIssues
            .Where(i => string.Equals(i.Code, "EMPTY_CARD_TOOLTIP", StringComparison.OrdinalIgnoreCase))
            .Select(i => $"{i.ModId}/{i.TargetId}: {i.Message}")
            .ToList();
        Assert.True(
            blankTooltipIssues.Count == 0,
            "mods/** 存在空白 Item/Skill 词条：\n" + string.Join("\n", blankTooltipIssues));

        var directBlankCards = new List<string>();
        var directBlankMonsters = new List<string>();
        foreach (var pkg in packages)
        {
            string modId = pkg.Manifest.Id;
            foreach (var card in pkg.Cards)
            {
                if (card == null) continue;
                if (string.Equals(card.Type, "Item", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(card.Type, "Skill", StringComparison.OrdinalIgnoreCase))
                {
                    bool hasActive = card.ActiveTooltipsZh != null && card.ActiveTooltipsZh.Any(t => !string.IsNullOrWhiteSpace(t));
                    bool hasPassive = card.PassiveTooltipsZh != null && card.PassiveTooltipsZh.Any(t => !string.IsNullOrWhiteSpace(t));
                    bool hasDesc = !string.IsNullOrWhiteSpace(card.DescZh);
                    if (!hasActive && !hasPassive && !hasDesc)
                    {
                        directBlankCards.Add($"{modId}/{card.CustomId} ({card.Type})");
                    }
                }
            }

            // 3. 0 白板 Monster（非动态镜像怪必须满足 HealthMax > 0 且有效装备数 > 0）
            var mirrorBossMonsterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in pkg.Events)
            {
                if (ev == null) continue;
                bool isMirrorBoss = string.Equals(ev.BossType?.Trim(), "DayStartPlayerMirror", StringComparison.OrdinalIgnoreCase);
                if (isMirrorBoss)
                {
                    if (!string.IsNullOrWhiteSpace(ev.CombatMonster?.Id))
                        mirrorBossMonsterIds.Add(ev.CombatMonster!.Id.Trim());
                    continue;
                }
                if (string.Equals(ev.EventType, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
                {
                    var mon = ev.CombatMonster;
                    mon?.NormalizeLegacyFlatFields();
                    double hp = mon?.Player?.Attributes != null
                        ? mon.Player.Attributes.GetValueOrDefault("HealthMax", 0.0)
                        : 0.0;
                    int equipCount = mon?.Player?.Hand?.Items?
                        .Count(it => it != null && !string.IsNullOrWhiteSpace(it.TemplateId)) ?? 0;
                    if (mon == null || !double.IsFinite(hp) || hp <= 0.0 || equipCount <= 0)
                    {
                        directBlankMonsters.Add($"{modId}/{ev.EventId} (hp={hp}, items={equipCount})");
                    }
                }
            }

            foreach (var mon in pkg.Monsters)
            {
                if (mon == null) continue;
                if (!string.IsNullOrWhiteSpace(mon.Id) && mirrorBossMonsterIds.Contains(mon.Id.Trim()))
                    continue;
                mon.NormalizeLegacyFlatFields();
                double hp = mon.Player?.Attributes != null
                    ? mon.Player.Attributes.GetValueOrDefault("HealthMax", 0.0)
                    : 0.0;
                int equipCount = mon.Player?.Hand?.Items?
                    .Count(it => it != null && !string.IsNullOrWhiteSpace(it.TemplateId)) ?? 0;
                if (!double.IsFinite(hp) || hp <= 0.0 || equipCount <= 0)
                {
                    directBlankMonsters.Add($"{modId}/{mon.Id} (hp={hp}, items={equipCount})");
                }
            }
        }

        var blankMonsterIssues = validationIssues
            .Where(i => string.Equals(i.Code, "MONSTER_INVALID_HEALTH", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(i.Code, "COMBAT_MONSTER_EMPTY_LOADOUT", StringComparison.OrdinalIgnoreCase))
            .Select(i => $"{i.ModId}/{i.TargetId}: {i.Code} - {i.Message}")
            .ToList();
        Assert.True(
            blankMonsterIssues.Count == 0 && directBlankMonsters.Count == 0,
            "mods/** 存在白板野怪（HealthMax <= 0 或装备数为 0）：\n"
            + string.Join("\n", blankMonsterIssues.Concat(directBlankMonsters)));
        Assert.True(
            directBlankCards.Count == 0,
            "mods/** 存在空白有效词条 Item/Skill 卡牌：" + string.Join(", ", directBlankCards));
    }

    // =========================================================================
    // Layer 4 (v17.1): Rule H 禁影子生命周期真值副本 + 堆栈降噪行为契约 + 差异矩阵清单
    // =========================================================================

    [Fact]
    public void RuleH_ZeroShadowLifecycleTruthDuplicates_And_StackFrameNoiseStripContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 扫描全 src/BazaarLauncher/**，硬断言 IsNewDayTransitionActiveOrPending 与 IsUnifiedPresentationBusy
        //    仅允许在 ClientLifecycleTruth.cs 中定义（0 影子副本，防 partial class 作用域遮蔽架空死人开关）
        string launcherDir = Path.Combine(root, "src", "BazaarLauncher");
        string truthPath = Path.Combine(launcherDir, "Core", "ClientLifecycleTruth.cs");
        Assert.True(File.Exists(truthPath), "缺少唯一生命周期真相源 Core/ClientLifecycleTruth.cs");

        string truthClean = StripComments(File.ReadAllText(truthPath));
        Assert.Contains("IsNewDayTransitionActiveOrPending", truthClean, StringComparison.Ordinal);
        Assert.Contains("IsPresentationBusy", truthClean, StringComparison.Ordinal);

        var shadowDeclRegex = new Regex(
            @"^\s*(?:\[[^\]]+\]\s*)*(?:(?:public|private|internal|protected|static|sealed|virtual|override|new|partial|async|unsafe)\s+)*(?:bool|Boolean|System\.Boolean)\s+(IsNewDayTransitionActiveOrPending|IsUnifiedPresentationBusy)\s*\(",
            RegexOptions.Multiline);
        var shadowViolations = new List<string>();
        foreach (string csFile in Directory.EnumerateFiles(launcherDir, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, csFile).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string fileName = Path.GetFileName(csFile);
            if (string.Equals(fileName, "ClientLifecycleTruth.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string clean = StripComments(File.ReadAllText(csFile));
            foreach (Match m in shadowDeclRegex.Matches(clean))
            {
                shadowViolations.Add($"{rel}::{m.Groups[1].Value}");
            }
        }
        Assert.True(
            shadowViolations.Count == 0,
            "v17.1 Rule H 违规：src/BazaarLauncher/** 中除 ClientLifecycleTruth.cs 外禁止声明 IsNewDayTransitionActiveOrPending / IsUnifiedPresentationBusy 影子副本："
            + string.Join(", ", shadowViolations));

        // ② 核验 Android native-hook/bazaar_mobile_perf.hpp 存在 StripIl2CppFrameNoise 且预算 >= 320 字符 / 帧数 >= 5，
        //    并对同算法做行为断言（5 帧真实 IL2CPP 噪音栈剥离压缩后必完整保留第 3-5 帧业务调用方且不含 <00000000）
        int maxFrames = 5;
        int maxCompactLen = 360;
        string androidPerfPath = Path.GetFullPath(
            Path.Combine(root, "..", "thebazaar-android", "native-hook", "bazaar_mobile_perf.hpp"));
        if (File.Exists(androidPerfPath))
        {
            string perfClean = StripComments(File.ReadAllText(androidPerfPath));
            Assert.Contains("StripIl2CppFrameNoise", perfClean, StringComparison.Ordinal);
            Assert.Contains("FormatCompactStackFrames", perfClean, StringComparison.Ordinal);

            Match mFrames = Regex.Match(perfClean, @"\bkMaxFrames\s*=\s*(\d+)");
            Match mBudget = Regex.Match(perfClean, @"\bkMaxCompactLen\s*=\s*(\d+)");
            Assert.True(mFrames.Success, "bazaar_mobile_perf.hpp 的 FormatCompactStackFrames 必须声明 kMaxFrames");
            Assert.True(mBudget.Success, "bazaar_mobile_perf.hpp 的 FormatCompactStackFrames 必须声明 kMaxCompactLen");

            maxFrames = int.Parse(mFrames.Groups[1].Value);
            maxCompactLen = int.Parse(mBudget.Groups[1].Value);
            Assert.True(maxFrames >= 5, $"IL2CPP 紧凑堆栈帧数预算必须 >= 5，实际={maxFrames}");
            Assert.True(maxCompactLen >= 320, $"IL2CPP 紧凑堆栈字符预算必须 >= 320，实际={maxCompactLen}");
        }

        string sampleIl2CppStack = string.Join("\n", new[]
        {
            "  UnityEngine.Component.get_gameObject () [0x00000] in <00000000000000000000000000000000>:0",
            "  TheBazaar.CardVFXController.StopVFX (UnityEngine.ParticleSystem) [0x00000] in <00000000000000000000000000000000>:0",
            "  TheBazaar.CardVFXController.StopTierVFX () [0x00000] in <00000000000000000000000000000000>:0",
            "  TheBazaar.BoardManager.RevealCarpet () [0x00000] in <00000000000000000000000000000000>:0",
            "  TheBazaar.TransitionInComponent.ProcessEncounterState () [0x00000] in <00000000000000000000000000000000>:0",
        });

        string compact = FormatCompactStackFramesMirror(sampleIl2CppStack, maxFrames, maxCompactLen);
        Assert.False(string.IsNullOrWhiteSpace(compact));
        Assert.True(compact.Length <= maxCompactLen, $"压缩后堆栈长度 {compact.Length} 超出预算 {maxCompactLen}");
        Assert.DoesNotContain("<00000000", compact, StringComparison.Ordinal);
        Assert.DoesNotContain("[0x00000]", compact, StringComparison.Ordinal);
        Assert.Contains("UnityEngine.Component.get_gameObject ()", compact, StringComparison.Ordinal);
        // 第 3–5 帧真实业务调用方必须 100% 完整保留，不再被 IL2CPP 地址噪音挤爆截断
        Assert.Contains("TheBazaar.CardVFXController.StopTierVFX ()", compact, StringComparison.Ordinal);
        Assert.Contains("TheBazaar.BoardManager.RevealCarpet ()", compact, StringComparison.Ordinal);
        Assert.Contains("TheBazaar.TransitionInComponent.ProcessEncounterState ()", compact, StringComparison.Ordinal);

        // ③ 核验 tools/layer3_parity_manifest.json 存在且 JSON 合法非空（含 v17.2 扩容的 18 个锁定稳定类与有效白名单原因）
        string manifestPath = Path.Combine(root, "tools", "layer3_parity_manifest.json");
        Assert.True(File.Exists(manifestPath), "缺少核心稳定域双端 Hook 差异矩阵清单 tools/layer3_parity_manifest.json");
        string manifestRaw = File.ReadAllText(manifestPath);
        Assert.False(string.IsNullOrWhiteSpace(manifestRaw));

        using var doc = System.Text.Json.JsonDocument.Parse(manifestRaw);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.TryGetProperty("locked_classes", out var lockedClassesEl));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, lockedClassesEl.ValueKind);
        var lockedClasses = lockedClassesEl.EnumerateArray()
            .Select(e => e.GetString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string requiredCls in new[]
        {
            "BoardManager",
            "CarpetController",
            "TransitionInComponent",
            "TransitionOutComponent",
            "NewDayTransitionController",
            "Projectile",
            "AbilityVFX",
            "CardVFXController",
            "ExperienceBarController",
            "EncounterPicker",
            "EncounterPickerMapController",
            "PooledScrollRectBase",
            "TooltipParentComponent",
            "CardTooltipController",
            "CardController",
            "SearchOpponentTransition",
            "LevelUpVisualController",
            "LevelUpState",
        })
        {
            Assert.Contains(requiredCls, lockedClasses);
        }

        Assert.True(doc.RootElement.TryGetProperty("pc_only_allowlist", out var allowlistEl));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, allowlistEl.ValueKind);
        int allowlistCount = 0;
        foreach (var prop in allowlistEl.EnumerateObject())
        {
            allowlistCount++;
            Assert.True(
                prop.Value.TryGetProperty("android_na_reason", out var reasonEl)
                && reasonEl.ValueKind == System.Text.Json.JsonValueKind.String
                && !string.IsNullOrWhiteSpace(reasonEl.GetString()),
                $"layer3_parity_manifest.json 条目 {prop.Name} 缺少非空 android_na_reason");
        }
        Assert.True(allowlistCount > 0, "layer3_parity_manifest.json 的 pc_only_allowlist 不得为空");
    }

    // =========================================================================
    // Layer 4 (v17.1+): Rule I 全仓附魔统一收口防线（静态扫描 + 行为契约双验证）
    // =========================================================================

    [Fact]
    public void RuleI_EnchantmentConvergenceHub_StaticAndBehaviorContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 核验 Layer 1A/1B 权威附魔收口中枢完好存活
        string cardInstPath = Path.Combine(root, "src", "BazaarCore", "Runtime", "CardInstance.cs");
        string hubPath = Path.Combine(root, "src", "BazaarServer", "Game", "EnchantmentConvergenceHub.cs");
        Assert.True(File.Exists(cardInstPath), "缺少 Layer 1A 附魔内核 src/BazaarCore/Runtime/CardInstance.cs");
        Assert.True(File.Exists(hubPath), "缺少 Layer 1B 附魔收口中枢 src/BazaarServer/Game/EnchantmentConvergenceHub.cs");

        string cardInstClean = StripComments(File.ReadAllText(cardInstPath));
        Assert.Contains("TryApplyEnchantmentUnified(", cardInstClean, StringComparison.Ordinal);
        Assert.Contains("TryMergePermanentEnchantmentsUnified(", cardInstClean, StringComparison.Ordinal);
        Assert.Contains("TryRemoveEnchantmentUnified(", cardInstClean, StringComparison.Ordinal);

        string hubClean = StripComments(File.ReadAllText(hubPath));
        Assert.Contains("public static class EnchantmentConvergenceHub", hubClean, StringComparison.Ordinal);
        Assert.Contains("ApplyToEntry(", hubClean, StringComparison.Ordinal);
        Assert.Contains("ClearOnEntry(", hubClean, StringComparison.Ordinal);
        Assert.Contains("MergeOnFusion(", hubClean, StringComparison.Ordinal);
        Assert.Contains("SyncEntryFromCore(", hubClean, StringComparison.Ordinal);
        Assert.Contains("RegisterEntryEnchantmentState(", hubClean, StringComparison.Ordinal);
        Assert.Contains("RestoreCoreEnchantmentsFromEntry(", hubClean, StringComparison.Ordinal);
        Assert.Contains("InvalidateWireEnchantmentCache(", hubClean, StringComparison.Ordinal);

        // ② 静态红线全量扫描（与 tools/arch_precommit_guard.py / compat_doctor Stage 5 100% 同源）
        var directAssignRegex = new Regex(@"\.\s*Enchantment\s*(?:\?\?=|=(?![=>]))");
        var legacyApplyRegex = new Regex(@"\.\s*ApplyEnchantment\s*\(");
        var rawExtraMutationRegex = new Regex(
            @"\b(?:Permanent|Day|Hour)?ExtraEnchantments\s*(?:\?\.|\.)\s*(?:Clear|Add|AddRange|Insert|Remove|RemoveAt|RemoveAll)\s*\(");

        var assignExempt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "EnchantmentConvergenceHub.cs",
            "CardInstance.cs",
            "RunSnapshotSerializer.cs",
            "CombatSimConverter.cs",
            "RuleModels.cs",
        };
        var coreExempt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CardInstance.cs",
        };

        var ruleIViolations = new List<string>();
        string[] scanRoots =
        [
            Path.Combine(root, "src", "BazaarCore"),
            Path.Combine(root, "src", "BazaarServer"),
            Path.Combine(root, "src", "BazaarDatasetGen"),
        ];

        foreach (string scanDir in scanRoots)
        {
            if (!Directory.Exists(scanDir)) continue;
            bool checkDirectAssign = !scanDir.EndsWith("BazaarDatasetGen", StringComparison.OrdinalIgnoreCase);

            foreach (string csFile in Directory.EnumerateFiles(scanDir, "*.cs", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(root, csFile).Replace('\\', '/');
                if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileName = Path.GetFileName(csFile);
                string clean = StripComments(File.ReadAllText(csFile));

                if (checkDirectAssign && !assignExempt.Contains(fileName) && directAssignRegex.IsMatch(clean))
                {
                    ruleIViolations.Add($"[Rule I-a .Enchantment=] {rel}");
                }
                if (!coreExempt.Contains(fileName) && legacyApplyRegex.IsMatch(clean))
                {
                    ruleIViolations.Add($"[Rule I-b .ApplyEnchantment(] {rel}");
                }
                if (!coreExempt.Contains(fileName) && rawExtraMutationRegex.IsMatch(clean))
                {
                    ruleIViolations.Add($"[Rule I-c *ExtraEnchantments.*] {rel}");
                }
            }
        }

        Assert.True(
            ruleIViolations.Count == 0,
            "Rule I 附魔统一收口防线违规：\n" + string.Join("\n", ruleIViolations));

        // ③ 行为契约验证：CardInstance.TryApplyEnchantmentUnified 与 EnchantmentConvergenceHub 原子收口
        var repo = SharedGameDataFixture.Shared.Repo;
        var medTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Medium
            && c.Enchantments != null
            && c.Enchantments.ContainsKey("Fiery")
            && c.Enchantments.ContainsKey("Toxic")
            && c.Enchantments.ContainsKey("Shielded"));
        var smallTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Small
            && c.Enchantments != null
            && c.Enchantments.ContainsKey("Fiery"));

        // Core 原语：多槽共存 + 最旧淘汰 + Tiny 正交保留原附魔 + 原版 Small 禁写 Tiny
        var coreMed = new CardInstance(medTpl, CardTier.Gold, null, "rule_i_med");
        var r1 = coreMed.TryApplyEnchantmentUnified("Fiery", DurationTarget.Permanent, maxSlots: 2);
        Assert.True(r1.Applied);
        Assert.Equal("Fiery", r1.EffectivePrimaryEnchantment);

        var r2 = coreMed.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, maxSlots: 2);
        Assert.True(r2.Applied);
        Assert.True(r2.ExtraEnchantmentsChanged);
        Assert.Equal(new[] { "Toxic", "Fiery" }, coreMed.GetAllEnchantments());

        var r3 = coreMed.TryApplyEnchantmentUnified("Shielded", DurationTarget.Permanent, maxSlots: 2);
        Assert.True(r3.Applied);
        Assert.Equal(new[] { "Shielded", "Toxic" }, coreMed.GetAllEnchantments());

        var rTinyMed = coreMed.TryApplyEnchantmentUnified("Tiny", DurationTarget.Permanent, maxSlots: 2);
        Assert.True(rTinyMed.Applied);
        Assert.True(rTinyMed.TinyApplied);
        Assert.True(coreMed.IsTiny);
        Assert.Equal(new[] { "Shielded", "Toxic" }, coreMed.GetAllEnchantments());
        Assert.Equal(2, coreMed.NonTinyEnchantmentCount);

        var coreSmall = new CardInstance(smallTpl, CardTier.Gold, "Fiery", "rule_i_small");
        var rTinySmall = coreSmall.TryApplyEnchantmentUnified("Tiny", DurationTarget.Permanent, maxSlots: 2);
        Assert.False(rTinySmall.Applied);
        Assert.Equal("tiny_rejected_small_item", rTinySmall.RejectedReason);
        Assert.False(coreSmall.IsTiny);
        Assert.Equal("Fiery", coreSmall.Enchantment);

        // Server 收口中枢：ApplyToEntry / Tiny 正交 / ClearOnEntry / InvalidateWireEnchantmentCache
        var run = CreateMinimalRun(ERunState.Choice);
        run.CustomRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant }.CloneNormalized();
        var hubCore = new CardInstance(medTpl, CardTier.Gold, null, "rule_i_hub_item");
        var hubEntry = new RunState.CardEntry
        {
            InstanceId = hubCore.InstanceId,
            TemplateId = Guid.Parse(medTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        hubEntry.BindAlignedCoreCard(hubCore);
        run.Cards[hubEntry.InstanceId] = hubEntry;

        var evs = new List<IGameSimEvent>();
        int rev0 = run.VisualBindingsRevision;
        var a1 = EnchantmentConvergenceHub.ApplyToEntry(run, hubEntry, "Fiery", events: evs, emitCardEnchantedEvent: true);
        Assert.True(a1.Applied);
        Assert.Equal(EEnchantmentType.Fiery, hubEntry.Enchantment);
        Assert.True(run.VisualBindingsRevision > rev0);

        int rev1 = run.VisualBindingsRevision;
        var a2 = EnchantmentConvergenceHub.ApplyToEntry(run, hubEntry, "Toxic", events: evs, emitCardEnchantedEvent: true);
        Assert.True(a2.Applied);
        Assert.Equal(EEnchantmentType.Toxic, hubEntry.Enchantment);
        Assert.Equal(new[] { "Fiery" }, hubEntry.CachedExtraEnchantments);
        Assert.True(run.VisualBindingsRevision > rev1);
        var lastEnchEv = evs.OfType<GameSimEventCardEnchanted>().Last();
        Assert.Equal(hubEntry.Enchantment, lastEnchEv.EnchantmentType);

        // 施加 Tiny 保留 Toxic + Fiery，仅缩尺寸
        var aTiny = EnchantmentConvergenceHub.ApplyToEntry(run, hubEntry, "Tiny");
        Assert.True(aTiny.Applied);
        Assert.True(aTiny.TinyApplied);
        Assert.Equal(EEnchantmentType.Toxic, hubEntry.Enchantment);
        Assert.Equal(new[] { "Fiery" }, hubEntry.CachedExtraEnchantments);
        Assert.Equal(ECardSize.Small, hubEntry.Size);
        Assert.True(hubCore.IsTiny);

        // 清附魔仅清普通主/副附魔，不动 Tiny
        var clr = EnchantmentConvergenceHub.ClearOnEntry(run, hubEntry, DurationTarget.Permanent, events: evs, emitCardEnchantedEvent: true);
        Assert.True(clr.Applied);
        Assert.Null(hubEntry.Enchantment);
        Assert.Null(hubEntry.CachedExtraEnchantments);
        Assert.True(hubCore.IsTiny);

        // InvalidateWireEnchantmentCache 清空回放缓存主附魔
        hubEntry.LastEmittedWireState = new RunState.EmittedWireCardState
        {
            Enchantment = EEnchantmentType.Toxic,
        };
        EnchantmentConvergenceHub.InvalidateWireEnchantmentCache(hubEntry);
        Assert.Null(hubEntry.LastEmittedWireState.Enchantment);
    }

    // =========================================================================
    // Layer 4 (v17.1+): Rule J 卡牌 VFXRoot 仅清扫动态直接子节点，严禁关活内建 ParticleSystem（#3174/#3176）
    // =========================================================================

    [Fact]
    public void RuleJ_CardVfxRootsSanitize_DirectChildOnlyAndNeverDeactivatesChildParticleSystems()
    {
        string root = ResolveMainRepoRoot();

        // ① 核验 Layer 3 纯真值表具备 IsDynamicCardVfxRootDirectChild 权威判定入口
        string mathPath = Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientLifecycleDecisionMath.cs");
        Assert.True(File.Exists(mathPath), "缺少 Layer 3 纯真值表 src/BazaarLauncher/Core/ClientLifecycleDecisionMath.cs");
        string mathClean = StripComments(File.ReadAllText(mathPath));
        Assert.Contains("IsDynamicCardVfxRootDirectChild(", mathClean, StringComparison.Ordinal);

        // ② 核验 ClientVfxAudioHygiene.StopAndDeactivateCardVfxRoots 严格走直接子节点 GetChild( + IsDynamicCardVfxRootDirectChild(，
        //    彻底禁止对 VFXRoot/AlternateVFXRoot 递归 GetComponentsInChildren<ParticleSystem> 后调 .gameObject.SetActive(false)
        string hyPath = Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientVfxAudioHygiene.cs");
        Assert.True(File.Exists(hyPath), "缺少 Layer 3 视听治理中枢 src/BazaarLauncher/Core/ClientVfxAudioHygiene.cs");
        string hyClean = StripComments(File.ReadAllText(hyPath));

        string stopRootsBody = ExtractNamedMethodBody(hyClean, "StopAndDeactivateCardVfxRoots");
        Assert.False(string.IsNullOrWhiteSpace(stopRootsBody), "未在 ClientVfxAudioHygiene.cs 找到 StopAndDeactivateCardVfxRoots 定义");
        Assert.Contains("GetChild(", stopRootsBody, StringComparison.Ordinal);
        Assert.Contains("IsDynamicCardVfxRootDirectChild(", stopRootsBody, StringComparison.Ordinal);

        var getChildPsRegex = new Regex(
            @"\bGetComponentsInChildren\s*(?:<\s*(?:UnityEngine\.)?ParticleSystem\s*>|\(\s*typeof\s*\(\s*(?:UnityEngine\.)?ParticleSystem\s*\))");
        var deactivateFalseRegex = new Regex(
            @"(?:\.\s*SetActive\s*\(\s*(?:value\s*:\s*)?false\s*\)|\bStopAndDeactivateParticleSystem\s*\()");

        Assert.DoesNotMatch(getChildPsRegex, stopRootsBody);
        Assert.DoesNotMatch(
            new Regex(@"\.\s*gameObject\s*\.\s*SetActive\s*\(\s*(?:value\s*:\s*)?false\s*\)"),
            stopRootsBody);

        // 核验关键生命周期入口均经由统一安全函数收口
        Assert.Contains("StopAndDeactivateCardVfxRoots(", ExtractNamedMethodBody(hyClean, "CardVfxCleanupSanitizePrefix"), StringComparison.Ordinal);
        Assert.Contains("StopAndDeactivateCardVfxRoots(", ExtractNamedMethodBody(hyClean, "ItemVfxOnDestroyShadowedBasePostfix"), StringComparison.Ordinal);
        Assert.Contains("StopAndDeactivateCardVfxRoots(", ExtractNamedMethodBody(hyClean, "CardVfxStopAllAssetsPostfix"), StringComparison.Ordinal);
        Assert.Contains("StopAndDeactivateCardVfxRoots(", ExtractNamedMethodBody(hyClean, "StopAndDestroyControllerVfxForReset"), StringComparison.Ordinal);

        // ③ 扫描所有 ClientVfxAudioHygiene*.cs：任何 GetComponentsInChildren<ParticleSystem> 所在块内严禁出现 SetActive(false) 或 StopAndDeactivateParticleSystem(
        string coreDir = Path.Combine(root, "src", "BazaarLauncher", "Core");
        var ruleJViolations = new List<string>();
        foreach (string csFile in Directory.EnumerateFiles(coreDir, "ClientVfxAudioHygiene*.cs", SearchOption.TopDirectoryOnly))
        {
            string rel = Path.GetRelativePath(root, csFile).Replace('\\', '/');
            string[] lines = StripComments(File.ReadAllText(csFile)).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!getChildPsRegex.IsMatch(lines[i])) continue;
                int depth = 0;
                int maxProbe = Math.Min(lines.Length, i + 25);
                for (int j = i; j < maxProbe; j++)
                {
                    if (deactivateFalseRegex.IsMatch(lines[j]))
                    {
                        ruleJViolations.Add($"{rel}:{j + 1}");
                        break;
                    }
                    foreach (char ch in lines[j])
                    {
                        if (ch == '{') depth++;
                        else if (ch == '}') depth--;
                    }
                    if (depth < 0) break;
                }
            }
        }
        Assert.True(
            ruleJViolations.Count == 0,
            "Rule J 违规：ClientVfxAudioHygiene 禁止对 GetComponentsInChildren<ParticleSystem> 子节点调用 SetActive(false) / StopAndDeactivateParticleSystem（会永久阉割原版冷却走条与加速减速粒子）："
            + string.Join(", ", ruleJViolations));
    }

    // =========================================================================
    // Layer 4 (v17.1+): Rule K（BUG-WFL8 黄雾单实例/池保护/Layer4 门控）与
    //                   Rule L（BUG-YEWW 联动绿框/全品阶融合箭标双端真 PARITY_OK）
    // =========================================================================

    [Fact]
    public void RuleK_BugWfl8_EncounterPickerFogLifecycleAndSingleInstanceContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 行为不变量复核（拒绝纯 grep 打卡）：ChoiceState Gate 永不假阳性 locks=1、Poolable.InPool 绝不误毁、L1 不强拆活态节点
        var choiceGateDecision = BazaarLauncher.Core.ClientLifecycleDecisionMath.EvaluateUpperAreaLayer4Locks(
            isChoiceRunState: true,
            isTransitionOutStuck: false,
            isTransitionInStuck: false,
            isPickerExiting: false,
            isStashLockStuck: false,
            isGateReadyToProceed: false);
        Assert.False(choiceGateDecision.HasStuckLocks, "ChoiceState 下合法 Gate 占用绝不可被 Layer 4 误判为 locks=1");
        Assert.False(choiceGateDecision.ShouldClearVisualSequenceGate);

        Assert.Equal(
            BazaarLauncher.Core.ClientLifecycleDecisionMath.EncounterPickerL1Action.SanitizePooledOnlyNoDestroy,
            BazaarLauncher.Core.ClientLifecycleDecisionMath.EvaluateEncounterPickerL1ResetAction(
                isChoiceRunState: true, isBoundToActiveSequenceModel: false, isInObjectPool: true));
        Assert.Equal(
            BazaarLauncher.Core.ClientLifecycleDecisionMath.EncounterPickerL1Action.KeepActiveChoicePicker,
            BazaarLauncher.Core.ClientLifecycleDecisionMath.EvaluateEncounterPickerL1ResetAction(
                isChoiceRunState: true, isBoundToActiveSequenceModel: true, isInObjectPool: false));
        Assert.False(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldPurgeActivePickerSequenceNodes(isChoiceRunState: true));
        Assert.True(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldPurgeActivePickerSequenceNodes(isChoiceRunState: false));

        var hideVfxStopped = BazaarLauncher.Core.ClientLifecycleDecisionMath.EvaluateEncounterPickerHideFastPath(
            isDirectorAlive: true, isDirectorPlaying: false, isPickerHidden: false,
            jumpToEnd: true, currentTime: 1.0, endLoopTime: 2.5, skipBoardRevealEffect: false,
            requestedSpeed: 3.0, outOfCombatSpeedMultiplier: 1, minFloorSpeed: 4.0, oocScale: 2.5);
        Assert.True(hideVfxStopped.ShouldCompleteImmediately, "HideVFX 遇已停播 Director 必须 0ms 即时收尾，防止 OnPlayableComplete 永不触发");

        // ② PC 端 Layer 3 中枢防回归锚点
        string uafSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.UpperAreaRootFix.cs")));
        string lsuSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.LevelUpStashGuard.cs")));
        string pedSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.PedestalAndHints.cs")));
        string vrPcSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "VisualQuickResetModule.cs")));
        string qolPcSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "QoLConvenienceModule.cs")));

        Assert.Contains("Compat.UpperAreaRootFix.EncounterPickerMapController.HideVFX", uafSrc, StringComparison.Ordinal);
        Assert.Contains("UpperAreaPickerHideVfxPrefix", uafSrc, StringComparison.Ordinal);
        Assert.Contains("EvaluateEncounterPickerHideFastPath(", uafSrc, StringComparison.Ordinal);
        Assert.Contains("EvaluateUpperAreaLayer4Locks(", uafSrc, StringComparison.Ordinal);
        Assert.Contains("VisualQuickResetModule.Instance?.IsBusy", uafSrc, StringComparison.Ordinal);

        string pcL1PickerBody = ExtractNamedMethodBody(uafSrc, "SanitizeEncounterPickersForL1Reset");
        Assert.False(string.IsNullOrWhiteSpace(pcL1PickerBody), "缺少 PC L1 EncounterPicker 精准清理中枢 SanitizeEncounterPickersForL1Reset");
        Assert.Contains("GetComponent<Poolable>()", pcL1PickerBody, StringComparison.Ordinal);
        Assert.Contains(".InPool", pcL1PickerBody, StringComparison.Ordinal);
        Assert.Contains("EvaluateEncounterPickerL1ResetAction(", pcL1PickerBody, StringComparison.Ordinal);
        Assert.Contains("SanitizePooledOnlyNoDestroy", pcL1PickerBody, StringComparison.Ordinal);

        string pcResetSeqBody = ExtractNamedMethodBody(lsuSrc, "ResetNodeSequenceModelSafe");
        Assert.Contains("ForceCompleteSingleEncounterPicker(", pcResetSeqBody, StringComparison.Ordinal);
        Assert.Contains("SanitizeEncounterPickersForL1Reset(", vrPcSrc, StringComparison.Ordinal);
        Assert.Contains("ClearCardHighlights()", vrPcSrc, StringComparison.Ordinal);
        Assert.Contains("ShouldPurgeActivePickerSequenceNodes(", qolPcSrc, StringComparison.Ordinal);
        Assert.Contains("HideAlternateEncounterPickerIfActiveOnMain", pedSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_livePickerControllers.Clear()", pedSrc, StringComparison.Ordinal);

        // ③ Android 端兄弟仓 1:1 对称契约（焊死 BUG-WFL8 全部 4 条安卓独有根因）
        string androidNativeDir = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook"));
        if (Directory.Exists(androidNativeDir))
        {
            string compatSrc = StripComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_compat_patches.hpp")));
            string vrSrc = StripComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_visual_reset.hpp")));
            string qolSrc = StripComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_qol_fusion.hpp")));

            // 根因 1：ResetNodeSequenceModelSafe 必解显式接口 INodeSequence.ReturnToPool 且归池前先停播 Picker 视觉
            string androidResetSeqBody = ExtractNamedMethodBody(compatSrc, "ResetNodeSequenceModelSafe");
            Assert.False(string.IsNullOrWhiteSpace(androidResetSeqBody), "Android bazaar_compat_patches.hpp 缺少 ResetNodeSequenceModelSafe");
            Assert.Contains("PrepareNodeSequenceCompForPoolAndroid(", androidResetSeqBody, StringComparison.Ordinal);
            Assert.Contains("TheBazaar.SequenceFramework.INodeSequence.ReturnToPool", compatSrc, StringComparison.Ordinal);
            Assert.Contains("IsGoInAssetPoolCompat(", compatSrc, StringComparison.Ordinal);

            // 根因 2：局内 L1 与新局 ResetRunScopedCaches 严禁传 purgeNonPersistentSequenceNodes=true，且 Layer4 避让 L1
            Assert.Matches(
                new Regex(@"ClearGlobalInteractionStaticLocks\s*\(\s*""VisualQuickResetL1""\s*,\s*false\s*\)"),
                vrSrc);
            Assert.Matches(
                new Regex(@"ClearGlobalInteractionStaticLocks\s*\(\s*""ResetRunScopedCaches""\s*,\s*\(\s*newRun\s*==\s*nullptr\s*\)\s*\)"),
                compatSrc);
            Assert.Contains("ReconcileEncounterPickersForStateAndroid(", vrSrc, StringComparison.Ordinal);
            Assert.Contains("g_isVisualResetInProgressCallback = &IsResetInProgress", vrSrc, StringComparison.Ordinal);
            Assert.Contains("g_isVisualResetInProgressCallback", compatSrc, StringComparison.Ordinal);

            // 根因 3：Layer 4 ChoiceState 绝不把合法 Gate 阻塞误计入 gateBlocked / anyLockStuck
            Assert.Contains("gateRawBlocked && (!inChoiceState || gateHasDeadActivator)", compatSrc, StringComparison.Ordinal);

            // 根因 4：严禁对活体 EncounterPicker 追踪表盲清 .clear()（违背 BUG-Q54P）
            Assert.DoesNotMatch(new Regex(@"\bg_liveEncounterPickerRefs\s*\.\s*clear\s*\("), compatSrc);
            Assert.DoesNotMatch(new Regex(@"\bg_trackedPickerCtrls\s*\.\s*clear\s*\("), qolSrc);
            Assert.Contains("DeduplicateOrphanEncounterPickersInChoiceAndroid(", qolSrc, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RuleL_BugYeww_CardHighlightAndFusionGlareAllTierParityContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 核验 tools/layer3_parity_manifest.json：5 项本轮双端对齐的核心锁定域 Hook 严禁回退进 pc_only_allowlist（必须保持真 PARITY_OK）
        string manifestRaw = File.ReadAllText(Path.Combine(root, "tools", "layer3_parity_manifest.json"));
        using (var doc = System.Text.Json.JsonDocument.Parse(manifestRaw))
        {
            var allowlist = doc.RootElement.GetProperty("pc_only_allowlist");
            foreach (string promotedParityHook in new[]
            {
                "BoardManager.HighlightCards",
                "BoardManager.ClearCardHighlights",
                "CardVFXController.StopCardVFX",
                "CardVFXController.PlayVFX",
                "EncounterPickerMapController.HideVFX",
                "CardTooltipController.ClearCurrentCard",
            })
            {
                Assert.False(
                    allowlist.TryGetProperty(promotedParityHook, out _),
                    $"核心锁定域钩子 {promotedParityHook} 已双端 1:1 对称落地，严禁回退至 pc_only_allowlist");
            }
        }

        // ② PC 端 BUG-YEWW 统一收口防线（物品 FusionCardGlare + 技能 SkillFusionGlare 双覆盖 + 禁 Destroy 内置 hint 粒子）
        string hySrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientVfxAudioHygiene.cs")));
        string dragSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "VanillaRuntimeHotpathPatches.DragAndHint.cs")));
        string ufSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CompatAuditPatch.UserFeedbackFixes.cs")));

        Assert.Contains("CardVfxStopCardVfxAllTiersPostfix", hySrc, StringComparison.Ordinal);
        Assert.Contains("CardVfxPlayVfxStaleGlareGuardPrefix", hySrc, StringComparison.Ordinal);
        Assert.Contains("TooltipParentHideCardTooltipClearHintsPostfix", hySrc, StringComparison.Ordinal);
        Assert.Contains("StopAllTiersOfCardVfxGroup", hySrc, StringComparison.Ordinal);
        Assert.Contains("StopAllResidualCardHintVfxOnBoard", hySrc, StringComparison.Ordinal);
        Assert.Contains("SanitizeFusionTransitionVisuals", hySrc, StringComparison.Ordinal);
        Assert.Contains("\"FusionCardGlare\"", hySrc, StringComparison.Ordinal);
        Assert.Contains("\"SkillFusionGlare\"", hySrc, StringComparison.Ordinal);
        Assert.Contains("fusionVFXAssetGroup", hySrc, StringComparison.Ordinal);
        Assert.Contains("VfxSkillController", hySrc, StringComparison.Ordinal);

        string stopHintBody = ExtractNamedMethodBody(hySrc, "StopCardHintAndHighlightVfx");
        Assert.False(string.IsNullOrWhiteSpace(stopHintBody), "ClientVfxAudioHygiene 缺少内置 Hint 粒子安全停播函数 StopCardHintAndHighlightVfx");
        Assert.DoesNotMatch(new Regex(@"\bDestroy(?:Immediate)?\s*\("), stopHintBody);
        Assert.DoesNotContain("destroyGameObjects: true", stopHintBody, StringComparison.Ordinal);

        Assert.Contains("BoardHighlightCardsPrefix", dragSrc, StringComparison.Ordinal);
        Assert.Contains("StopAllResidualCardHintVfxOnBoard()", dragSrc, StringComparison.Ordinal);
        Assert.Contains("ClientVfxAudioHygiene.SanitizeFusionTransitionVisuals(", ufSrc, StringComparison.Ordinal);
        Assert.Contains("InvokeBoardRefreshFusionSafe(", ufSrc, StringComparison.Ordinal);

        // ③ Android 端兄弟仓 1:1 对称契约
        string androidNativeDir = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook"));
        if (Directory.Exists(androidNativeDir))
        {
            string compatSrc = StripComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_compat_patches.hpp")));
            string vrSrc = StripComments(File.ReadAllText(Path.Combine(androidNativeDir, "bazaar_visual_reset.hpp")));

            Assert.Contains("BugYeww.BoardManager.HighlightCards", compatSrc, StringComparison.Ordinal);
            Assert.Contains("BugYeww.BoardManager.ClearCardHighlights", compatSrc, StringComparison.Ordinal);
            Assert.Contains("Hygiene.YEWW.TooltipParentComponent.HideCardTooltipController", compatSrc, StringComparison.Ordinal);
            Assert.Contains("SanitizeFusionTransitionVisualsAndroid", compatSrc, StringComparison.Ordinal);
            Assert.Contains("\"FusionCardGlare\"", compatSrc, StringComparison.Ordinal);
            Assert.Contains("\"SkillFusionGlare\"", compatSrc, StringComparison.Ordinal);

            Assert.Contains("Hygiene.YEWW.CardVFXController.StopCardVFX", vrSrc, StringComparison.Ordinal);
            Assert.Contains("Hygiene.YEWW.CardVFXController.PlayVFX", vrSrc, StringComparison.Ordinal);
            Assert.Contains("\"FusionCardGlare\"", vrSrc, StringComparison.Ordinal);
            Assert.Contains("\"SkillFusionGlare\"", vrSrc, StringComparison.Ordinal);
            Assert.Contains("fusionVFXAssetGroup", vrSrc, StringComparison.Ordinal);
        }
    }

    // =========================================================================
    // Layer 4 & 5 (v17.2): Rule M 容器级全仓防盲清红线 + IL2CPP 反射体检/自愈风暴门禁契约
    // =========================================================================

    [Fact]
    public void RuleM_LiveSceneControllerTrackingContainers_NeverBlindClearedOutsideTeardown()
    {
        string root = ResolveMainRepoRoot();
        var violations = new List<string>();

        // ① PC 端 src/BazaarLauncher/**/*.cs：仅放行 *Scratch 临时缓冲与插件卸载/Dispose/熔断隔离函数体
        string launcherDir = Path.Combine(root, "src", "BazaarLauncher");
        var csClearRx = new Regex(@"\b((?:_live|_tracked|s_live|s_tracked)[A-Za-z0-9_]*)\s*(?:\?\.|\.)\s*Clear\s*\(\s*\)");
        string[] pcTeardownMethods =
        [
            "ResetForUnload",
            "OnUnload",
            "OnDisable",
            "OnDestroy",
            "Dispose",
            "DisposeTrackedLocked",
            "DeactivateInternal",
            "PrepareQuarantineLocked",
            "CleanupHeroExcludeBadges",
            "CleanupDataAndL10nState",
            "RestoreAllTrackedChestsToOriginal",
            "ReleaseTrackedAddressableHandles",
        ];

        foreach (string csFile in Directory.EnumerateFiles(launcherDir, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, csFile).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string clean = StripComments(File.ReadAllText(csFile));
            var exemptRanges = new List<(int Start, int End)>();
            foreach (string fn in pcTeardownMethods)
            {
                if (clean.Contains(fn, StringComparison.Ordinal))
                {
                    exemptRanges.AddRange(ExtractNamedMethodLineRanges(clean, fn));
                }
            }

            string[] lines = clean.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                int lineNo = i + 1;
                foreach (Match m in csClearRx.Matches(lines[i]))
                {
                    string varName = m.Groups[1].Value;
                    if (varName.EndsWith("Scratch", StringComparison.Ordinal)) continue;
                    if (exemptRanges.Any(r => lineNo >= r.Start && lineNo <= r.End)) continue;
                    violations.Add($"[Rule M PC] {rel}:{lineNo} 禁止在非卸载路径盲清 `{varName}.Clear()`");
                }
            }
        }

        // ② Android 端 native-hook/*.{hpp,cpp}：全仓严禁对 g_live*Refs / g_tracked* / s_live*Refs / s_tracked* 直接 .clear()
        string androidNativeDir = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook"));
        if (Directory.Exists(androidNativeDir))
        {
            var cppClearRx = new Regex(@"\b((?:g_live\w*Refs|g_tracked\w*|s_live\w*Refs|s_tracked\w*))\s*\.\s*clear\s*\(\s*\)");
            foreach (string path in Directory.EnumerateFiles(androidNativeDir, "*.*", SearchOption.TopDirectoryOnly)
                         .Where(p => p.EndsWith(".hpp", StringComparison.OrdinalIgnoreCase)
                                  || p.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase)))
            {
                string fname = Path.GetFileName(path);
                string clean = StripComments(File.ReadAllText(path));
                var exemptRanges = new List<(int Start, int End)>();
                foreach (string fn in new[] { "OnUnload", "Shutdown", "Dispose" })
                {
                    if (clean.Contains(fn, StringComparison.Ordinal))
                    {
                        exemptRanges.AddRange(ExtractNamedMethodLineRanges(clean, fn));
                    }
                }
                string[] lines = clean.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    int lineNo = i + 1;
                    foreach (Match m in cppClearRx.Matches(lines[i]))
                    {
                        string varName = m.Groups[1].Value;
                        if (varName.EndsWith("Scratch", StringComparison.Ordinal)) continue;
                        if (exemptRanges.Any(r => lineNo >= r.Start && lineNo <= r.End)) continue;
                        violations.Add($"[Rule M Android] native-hook/{fname}:{lineNo} 禁止盲清 `{varName}.clear()`");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "v17.2 Rule M（容器级防盲清红线）违规（仅允许修剪已销毁弱引用或淘汰最旧项）：\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void V172_Il2CppReflectionGate_And_Layer5SelfHealStormGateContract()
    {
        string root = ResolveMainRepoRoot();

        // ① compat_doctor.py 必须集成 Android IL2CPP 全量反射体检引擎与显式接口自测入口
        string doctorSrc = File.ReadAllText(Path.Combine(root, "tools", "compat_doctor.py"));
        Assert.Contains("def run_android_il2cpp_reflection_gate(", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("EXPLICIT_INTERFACE_BUG", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("load_android_apk_metadata_strings", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("--self-test-il2cpp-reflection", doctorSrc, StringComparison.Ordinal);

        // ② runtime_smoke_gate.py 与 diag_ai.py 必须集成 Layer 5 自愈告警即缺陷门禁（区分无害旧 APK 可选钩子）
        string smokeSrc = File.ReadAllText(Path.Combine(root, "tools", "runtime_smoke_gate.py"));
        Assert.Contains("HARMLESS_OPTIONAL_OLD_APK_HOOKS", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("SELF_HEAL_STORM_PATTERNS", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("PvPTimeout8s", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("LevelUpVisualResidual", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("WIRE_W3_REROLL_EVENT_FILL", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("LoadBoardPresIllegalStorm", smokeSrc, StringComparison.Ordinal);

        string diagSrc = File.ReadAllText(Path.Combine(root, "tools", "diag_ai.py"));
        Assert.Contains("def analyze_self_heal_and_degradation_storms(", diagSrc, StringComparison.Ordinal);
        Assert.Contains("HARMLESS_OPTIONAL_OLD_APK_HOOKS", diagSrc, StringComparison.Ordinal);
        Assert.Contains("PVP_TIMEOUT_8S", diagSrc, StringComparison.Ordinal);
        Assert.Contains("LEVELUP_VISUAL_RESIDUAL", diagSrc, StringComparison.Ordinal);
        Assert.Contains("UPPER_AREA_INVARIANT_STORM", diagSrc, StringComparison.Ordinal);
        Assert.Contains("LOAD_BOARD_PRES_ILLEGAL_STORM", diagSrc, StringComparison.Ordinal);
        Assert.Contains("WIRE_W3_REROLL_EVENT_FILL", diagSrc, StringComparison.Ordinal);
        Assert.Contains("SKIPPED_CRITICAL_HOOKS", diagSrc, StringComparison.Ordinal);
    }

    private static List<(int Start, int End)> ExtractNamedMethodLineRanges(string cleanSource, string methodName)
    {
        var ranges = new List<(int Start, int End)>();
        var lines = cleanSource.Split('\n');
        var declRegex = new Regex($@"(?<![.\->:\w]){Regex.Escape(methodName)}\s*\(");
        var ctrlKwRegex = new Regex(
            @"^(?:if|else|for|foreach|while|switch|try|catch|finally|using|lock|return|throw|await|new|case)\b");
        for (int i = 0; i < lines.Length; i++)
        {
            Match m = declRegex.Match(lines[i]);
            if (!m.Success) continue;
            string prefix = lines[i][..m.Index].Trim();
            if (string.IsNullOrEmpty(prefix)
                || ctrlKwRegex.IsMatch(prefix)
                || prefix.IndexOfAny(['{', '}', ';', '=', '(', ')', '.']) >= 0
                || prefix.Contains("->", StringComparison.Ordinal))
            {
                continue;
            }
            bool foundBrace = false;
            int j = i;
            int searchOffset = m.Index + m.Length;
            while (j < lines.Length && j <= i + 6 && !foundBrace)
            {
                string seg = j == i ? lines[j][searchOffset..] : lines[j];
                bool sawSemi = false;
                foreach (char ch in seg)
                {
                    if (ch == '{') { foundBrace = true; break; }
                    if (ch == ';') { sawSemi = true; break; }
                }
                if (sawSemi && !foundBrace) break;
                if (!foundBrace) j++;
            }
            if (!foundBrace) continue;

            int depth = 0;
            bool started = false;
            for (int k = i; k < lines.Length; k++)
            {
                string seg = k == i ? lines[k][searchOffset..] : lines[k];
                foreach (char ch in seg)
                {
                    if (ch == '{') { depth++; started = true; }
                    else if (ch == '}') { depth--; }
                }
                if (started && depth <= 0)
                {
                    ranges.Add((i + 1, k + 1));
                    i = k;
                    break;
                }
            }
        }
        return ranges;
    }

    private static string ExtractNamedMethodBody(string cleanSource, string methodName)
    {
        var lines = cleanSource.Split('\n');
        var declRegex = new Regex($@"\b{Regex.Escape(methodName)}\s*\(");
        for (int i = 0; i < lines.Length; i++)
        {
            if (!declRegex.IsMatch(lines[i])) continue;
            bool foundBrace = false;
            int j = i;
            while (j < lines.Length && j <= i + 6 && !foundBrace)
            {
                foreach (char ch in lines[j])
                {
                    if (ch == '{') { foundBrace = true; break; }
                    if (ch == ';') break;
                }
                if (!foundBrace && lines[j].Contains(';')) break;
                if (!foundBrace) j++;
            }
            if (!foundBrace) continue;

            int depth = 0;
            bool started = false;
            var sb = new System.Text.StringBuilder();
            for (int k = i; k < lines.Length; k++)
            {
                sb.AppendLine(lines[k]);
                foreach (char ch in lines[k])
                {
                    if (ch == '{') { depth++; started = true; }
                    else if (ch == '}') { depth--; }
                }
                if (started && depth <= 0)
                    return sb.ToString();
            }
        }
        return string.Empty;
    }

    private static string StripIl2CppFrameNoiseMirror(string rawLine)
    {
        string s = rawLine;
        int idx = 0;
        while (idx < s.Length && (idx = s.IndexOf("[0x", idx, StringComparison.Ordinal)) >= 0)
        {
            int closeBracket = s.IndexOf(']', idx + 3);
            if (closeBracket < 0) break;
            int eraseStart = idx;
            if (eraseStart > 0 && s[eraseStart - 1] == ' ') eraseStart--;
            int eraseEnd = closeBracket + 1;
            int inPos = s.IndexOf(" in <", closeBracket + 1, StringComparison.Ordinal);
            if (inPos == closeBracket + 1)
            {
                int gtPos = s.IndexOf('>', inPos + 5);
                if (gtPos >= 0)
                {
                    eraseEnd = gtPos + 1;
                    if (eraseEnd < s.Length && s[eraseEnd] == ':')
                    {
                        eraseEnd++;
                        while (eraseEnd < s.Length && s[eraseEnd] >= '0' && s[eraseEnd] <= '9')
                        {
                            eraseEnd++;
                        }
                    }
                }
            }
            s = s.Remove(eraseStart, eraseEnd - eraseStart);
            idx = eraseStart;
        }
        return s.Trim(' ', '\t', '\r');
    }

    private static string FormatCompactStackFramesMirror(string st, int maxFrames, int maxCompactLen)
    {
        if (string.IsNullOrEmpty(st)) return string.Empty;
        var compact = new System.Text.StringBuilder(maxCompactLen + 64);
        int frames = 0;
        int pos = 0;
        while (pos < st.Length && frames < maxFrames && compact.Length < maxCompactLen)
        {
            int nl = st.IndexOf('\n', pos);
            string line = nl < 0 ? st.Substring(pos) : st.Substring(pos, nl - pos);
            line = StripIl2CppFrameNoiseMirror(line);
            if (line.Length > 0)
            {
                if (compact.Length > 0) compact.Append(" <- ");
                compact.Append(line);
                frames++;
            }
            if (nl < 0) break;
            pos = nl + 1;
        }
        return compact.Length > maxCompactLen ? compact.ToString(0, maxCompactLen) : compact.ToString();
    }

    private static string StripComments(string source)
    {
        string noBlock = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return StripSingleLineComments(noBlock);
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
