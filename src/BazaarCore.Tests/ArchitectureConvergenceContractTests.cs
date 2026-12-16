using System.Text.RegularExpressions;
using BazaarCore.Combat;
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
using BazaarServer.Mods;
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

        // 1. Layer 1: CardInstance.cs 严禁重新引入向 *Tags 容器直写 "Tiny" 的污染代码
        string cardInstanceSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarCore", "Runtime", "CardInstance.cs")));
        Assert.DoesNotMatch(
            new Regex(@"\b(?:ExtraTags|DayTags|HourTags|CombatTags|AuraTags|posSet)\.Add\(\s*""Tiny""\s*\)"),
            cardInstanceSrc);

        // 2. Layer 2: RunEngine.cs 必须在 StartRun 与 Handle 两个唯一出口挂载 WireProtocolReconciler
        string runEngineSrc = StripSingleLineComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "RunEngine.cs")));
        Assert.Contains("WireProtocolReconciler.ReconcileStartRunExit(", runEngineSrc, StringComparison.Ordinal);
        Assert.Contains("WireProtocolReconciler.ReconcileCommandExit(", runEngineSrc, StringComparison.Ordinal);
        Assert.Contains("AuraEngine.RecalculateAuras(p1Core, p2Core, RuleScope.OutOfCombat", runEngineSrc, StringComparison.Ordinal);

        // 3. Layer 3: PC ClientLifecycleTruth + ClientVfxAudioHygiene 必须存活且使用 2 参数 SFXPlayer.StopSfx 签名（防 1 参死反射）
        string ltPath = Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientLifecycleTruth.cs");
        string hyPath = Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientVfxAudioHygiene.cs");
        Assert.True(File.Exists(ltPath), "缺少 PC 统一生命周期只读真相中枢 ClientLifecycleTruth.cs");
        Assert.True(File.Exists(hyPath), "缺少 PC 统一视听生命周期清理中枢 ClientVfxAudioHygiene.cs");

        string hySrc = StripSingleLineComments(File.ReadAllText(hyPath));
        string ltSrc = StripSingleLineComments(File.ReadAllText(ltPath));
        Assert.Contains("ps.Length == 2", hySrc, StringComparison.Ordinal);
        // 防回归铁律：ShowCardTooltipController 为 async void 且二段轻触依赖原版 _cardState，严禁在同步 Prefix/Postfix 清零 _cardState
        Assert.DoesNotContain("CardControllerTwoStepTapPostfix", hySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("ReconcileCardPreviewStateAfterTwoStepTap", ltSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteCardControllerState(cardController, 0)", ltSrc, StringComparison.Ordinal);

        // 4. CompatAuditPatch*.cs 中 BoardManager.OnStateChanged 必须保持唯一有序合并入口（= 1）
        int onStateChangedRegistrations = 0;
        foreach (var file in Directory.GetFiles(Path.Combine(root, "src", "BazaarLauncher"), "CompatAuditPatch*.cs"))
        {
            string code = StripSingleLineComments(File.ReadAllText(file));
            onStateChangedRegistrations += Regex.Matches(code, @"label\s*:\s*""[^""]*BoardManager\.OnStateChanged[^""]*""").Count;
        }
        Assert.Equal(1, onStateChangedRegistrations);

        // 5. 若同盘存在兄弟仓 thebazaar-android，同步校验 Android 原生架构硬红线（#855-#857 Singleton<T>.Instance 静态字段、Tooltip 静态字段防 SIGSEGV、ZeroShell）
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
            Assert.Contains("\"StopSfx\", 2", vrSrc, StringComparison.Ordinal);

            string bridgeSrc = StripSingleLineComments(File.ReadAllText(bridgePath));
            Assert.Contains("BindSingletonAccessor", bridgeSrc, StringComparison.Ordinal);
            Assert.Contains("ReadSingletonInstance", bridgeSrc, StringComparison.Ordinal);

            string compatSrc = StripSingleLineComments(File.ReadAllText(compatPath));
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
    public void BugSur7_PendingExperienceStorageGuard_BehaviorContract_PreventsPermanentLock()
    {
        // 以真实纯真值行为替代源码方法名打卡：
        // 1. 孤儿脏 s_currentXP（队列无经验节点）必须 0s 立即放行开包并触发自动对齐，绝不永久锁死背包
        Assert.False(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldBlockOpeningStorageForPendingExperience(
            hasPendingXp: true, isExpModelQueuedInSequenceProcessor: false, stuckElapsedSec: 0.0, maxBlockSec: 2.5));
        Assert.True(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldAutoSyncStaleExperienceBar(
            hasPendingXp: true, isExpModelQueuedInSequenceProcessor: false, stuckElapsedSec: 0.0, maxBlockSec: 2.5));

        // 2. 正常播放窗口内短时拦截，超过死人开关上限 2.5s 自动放行并对齐
        Assert.True(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldBlockOpeningStorageForPendingExperience(
            hasPendingXp: true, isExpModelQueuedInSequenceProcessor: true, stuckElapsedSec: 1.0, maxBlockSec: 2.5));
        Assert.False(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldBlockOpeningStorageForPendingExperience(
            hasPendingXp: true, isExpModelQueuedInSequenceProcessor: true, stuckElapsedSec: 2.5, maxBlockSec: 2.5));
        Assert.True(BazaarLauncher.Core.ClientLifecycleDecisionMath.ShouldAutoSyncStaleExperienceBar(
            hasPendingXp: true, isExpModelQueuedInSequenceProcessor: true, stuckElapsedSec: 2.5, maxBlockSec: 2.5));
    }

    // =========================================================================
    // Layer 4 (v17.3): Rule F 双端关键结构红线 & PlayerStateFactory 唯一构造收口 & Rule G 内置 Mod 严检
    // =========================================================================

    [Fact]
    public void RuleF_CrossPlatformFeatureAndEntryParity_AndPlayerStateFactoryConvergence()
    {
        string root = ResolveMainRepoRoot();

        // ① 最顶栏常驻一键上报（严禁退回社交页）
        string pcPanelsSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.Panels.cs")));
        string pcExtTabsSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.ExtendedTabs.cs")));
        Assert.Contains("BtnHeaderUploadDiag", pcPanelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnUploadDiag", pcExtTabsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnExportDiag", pcExtTabsSrc, StringComparison.Ordinal);

        // ② 原生设置页「大盗扎」防丑 UI 回流红线（Rule D）
        string pcNativeOptSrc = StripComments(
            File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "NativeOptionsDadaozhaSection.cs")));
        Assert.Contains("FitLeftNavItemsInsideContainer", pcNativeOptSrc, StringComparison.Ordinal);
        Assert.Contains("ReferenceLabelFontSize", pcNativeOptSrc, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"\bCreateCard\s*\("), pcNativeOptSrc);
        Assert.DoesNotMatch(new Regex(@"\bColCardBg\b"), pcNativeOptSrc);
        Assert.DoesNotMatch(new Regex(@"\bSetAsLastSibling\s*\(\s*\)"), pcNativeOptSrc);

        // ③ PlayerStateFactory 在 BazaarServer 唯一构造收口（Rule A，豁免 PlayerStateFactory.cs 与 CombatJitWarmup.cs）
        string serverDir = Path.Combine(root, "src", "BazaarServer");
        string factoryPath = Path.Combine(serverDir, "Game", "PlayerStateFactory.cs");
        Assert.True(File.Exists(factoryPath), "缺少 Layer 1 唯一构造收口中枢 src/BazaarServer/Game/PlayerStateFactory.cs");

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

        // ④ Android 端顶栏常驻上报结构不退回（同盘存在兄弟仓时校验）
        string androidRoot = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android"));
        if (Directory.Exists(androidRoot))
        {
            string javaDir = Path.Combine(androidRoot, "launcher-java", "com", "bazaar", "selfhosted");
            string overlayJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarInAppOverlay.java")));
            string consoleHtml = File.ReadAllText(Path.Combine(androidRoot, "assets", "bazaar_console.html"));
            Assert.Contains("btnTopUploadDiag", overlayJava, StringComparison.Ordinal);
            Assert.DoesNotContain("BtnUploadDiag", consoleHtml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RuleG_BuiltinModsStrictDataContract_ZeroUnknownFieldsBlankTooltipsOrBlankMonsters()
    {
        var shared = SharedGameDataFixture.Shared;
        string modsDir = Path.Combine(ResolveMainRepoRoot(), "mods");
        Assert.True(Directory.Exists(modsDir), $"未找到内置 Mod 目录：{modsDir}");

        var (packages, scanIssues) = ModLoader.ScanDirectory(modsDir);
        Assert.True(packages.Count >= 2, $"期望至少扫描到 2 个内置 Mod（clockwork-forge / mirror-world），实际={packages.Count}");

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

    [Fact]
    public void Layer2_W8b_EnchantmentConvergenceHub_ZeroExitFallbackContract()
    {
        // v17.3 真实行为契约：
        // 一切正常经由 EnchantmentConvergenceHub 写入/叠槽/满槽置换/融合/清除附魔的操作，
        // 必须在中枢内部直接完成 VisualBindingsRevision 递增，出口 W8b 兜底补救次数恒为 0！
        var repo = SharedGameDataFixture.Shared.Repo;
        var medTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Medium
            && c.Enchantments != null
            && c.Enchantments.ContainsKey("Fiery")
            && c.Enchantments.ContainsKey("Toxic")
            && c.Enchantments.ContainsKey("Shielded"));

        var run = CreateMinimalRun(ERunState.Choice);
        run.CustomRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant }.CloneNormalized();

        var coreA = new CardInstance(medTpl, CardTier.Gold, null, "w8b_item_a");
        var entryA = new RunState.CardEntry
        {
            InstanceId = coreA.InstanceId,
            TemplateId = Guid.Parse(medTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        entryA.BindAlignedCoreCard(coreA);
        run.Cards[entryA.InstanceId] = entryA;

        // 1. 单次施魔（Fiery）-> 中枢内在递增修订号，出口 W8b 补救 == false 且 WireW8bFallbackCount == 0
        var snap1 = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        Assert.True(EnchantmentConvergenceHub.ApplyToEntry(run, entryA, "Fiery").Applied);
        Assert.False(
            WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(run, snap1.MultiEnchantFingerprint, snap1.VisualBindingsRevisionBefore),
            "经 EnchantmentConvergenceHub 施加主附魔后，W8b 出口兜底补救必须为 0");
        Assert.Equal(0, run.WireW8bFallbackCount);

        // 2. 叠加副附魔（Toxic -> Primary=Toxic, Extra=[Fiery]）-> 出口 W8b 补救 == false
        var snap2 = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        Assert.True(EnchantmentConvergenceHub.ApplyToEntry(run, entryA, "Toxic").Applied);
        Assert.False(
            WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(run, snap2.MultiEnchantFingerprint, snap2.VisualBindingsRevisionBefore),
            "经 EnchantmentConvergenceHub 叠加多附魔后，W8b 出口兜底补救必须为 0");
        Assert.Equal(0, run.WireW8bFallbackCount);

        // 3. 满槽置换（Shielded -> 淘汰旧槽）-> 出口 W8b 补救 == false
        var snap3 = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        Assert.True(EnchantmentConvergenceHub.ApplyToEntry(run, entryA, "Shielded").Applied);
        Assert.False(
            WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(run, snap3.MultiEnchantFingerprint, snap3.VisualBindingsRevisionBefore),
            "经 EnchantmentConvergenceHub 满槽置换附魔后，W8b 出口兜底补救必须为 0");
        Assert.Equal(0, run.WireW8bFallbackCount);

        // 4. 清除附魔 -> 出口 W8b 补救 == false
        var snap4 = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        Assert.True(EnchantmentConvergenceHub.ClearOnEntry(run, entryA, DurationTarget.Permanent).Applied);
        Assert.False(
            WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(run, snap4.MultiEnchantFingerprint, snap4.VisualBindingsRevisionBefore),
            "经 EnchantmentConvergenceHub 清除附魔后，W8b 出口兜底补救必须为 0");
        Assert.Equal(0, run.WireW8bFallbackCount);

        // 5. 反向哨兵自证：人为模拟某未知分支绕开中枢直改 CoreCard 多附魔且漏增 VisualBindingsRevision -> W8b 哨兵必须能侦测并兜底递增与记账
        var snapTamper = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        long revBeforeTamper = run.VisualBindingsRevision;
        Assert.True(coreA.TryApplyEnchantmentUnified("Fiery", DurationTarget.Permanent, maxSlots: 2, preventOverride: false).Applied);
        Assert.True(coreA.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, maxSlots: 2, preventOverride: false).Applied);
        Assert.True(
            WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(run, snapTamper.MultiEnchantFingerprint, snapTamper.VisualBindingsRevisionBefore),
            "当外部绕开中枢直改 CoreCard 多附魔且漏增修订号时，W8b 兜底哨兵必须触发并返回 true");
        Assert.Equal(revBeforeTamper + 1, run.VisualBindingsRevision);
        Assert.Equal(1, run.WireW8bFallbackCount);
    }

    // =========================================================================
    // Wave 17.3 真实行为契约：无尽镜像倍率 / 全额退货 / 八臂达维 Tiny 掉落 / 门票一票一次
    // =========================================================================

    [Fact]
    public void Wave173_Contract_EndlessMirrorBoss_NeverStacksEndlessMultipliersOrDoubleBakesAuras()
    {
        var shared = SharedGameDataFixture.Shared;
        var beltTpl = shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.InternalName, "Belt", StringComparison.OrdinalIgnoreCase));
        var endlessRules = new CustomRunRuleSet
        {
            IsEndless = true,
            EndlessMaxDay = 99,
            EnemyStatMultiplier = 1.25,
        }.CloneNormalized();

        var player = PlayerStateFactory.Create(
            playerId: "arch_mirror_p1",
            displayName: "P1",
            hero: "Pygmalien",
            initialHealthMax: 10_000,
            initialPrestige: 20,
            initialGold: 50,
            customRules: endlessRules);
        player.Day = 42;
        player.Hour = 5;
        player.Hand.TryAddAuto(new CardInstance(beltTpl, CardTier.Diamond, null, "arch_p1_belt"));
        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 42, 5, shared.Repo);

        var frozen = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(player, hpMultiplier: 1.0, cardIdPrefix: "arch_mir_");
        var mirrorEnc = new CardTemplate
        {
            Id = "mirror-world:enc_mirror_boss",
            Type = "CombatEncounter",
            InternalName = "Mirror Self",
            ModBossType = "DayStartPlayerMirror",
            ModBossHpMultiplier = 1.25,
        };
        var boss = PlayerStateFactory.BuildDayStartMirrorBossPlayer(mirrorEnc, frozen, player, shared.Repo);
        AuraEngine.RecalculateAuras(player, boss, RuleScope.OutOfCombat, 42, 5, shared.Repo);

        double ratio = (double)boss.HealthMax / player.HealthMax;
        Assert.InRange(ratio, 1.15, 1.35);

        // 镜像战斗修正器必须彻底剔除无尽单边血/攻/CDR 倍率
        var mirrorMod = PlayerStateFactory.BuildMirrorBossCombatModifiers(endlessRules, day: 42);
        Assert.Equal(1.0, mirrorMod.HealthMultiplierP2, precision: 4);
        Assert.Equal(1.0, mirrorMod.OffenseMultiplierP2, precision: 4);
        Assert.Equal(0.0, mirrorMod.CooldownReductionP2Pct, precision: 4);
    }

    [Fact]
    public void Wave173_Contract_FullRefundHextech_MatchesPurchasePriceWithoutDoubleEconomyExploit()
    {
        var shared = SharedGameDataFixture.Shared;
        var prices = shared.Repo.GameMode.StandardPrices;
        const string cutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
        var cutlassTpl = shared.Repo.GetCard(cutlassId)!;
        int stdBuy = ShopEngine.PriceFor(ECardSize.Medium, ETier.Bronze, prices).Buy;

        var run = CreateMinimalRun(ERunState.Choice);
        run.CustomRules = new CustomRunRuleSet { MutatorIds = [MutatorCatalog.DoubleEconomy] }.CloneNormalized();
        run.ActiveHextechIds.Add("hex_s_full_refund");

        var core = new CardInstance(cutlassTpl, CardTier.Bronze, null, "arch_refund_cutlass");
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(cutlassId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        entry.BindAlignedCoreCard(core);
        run.SyncEntryFromCoreCardAndDiff(entry, prices, emitAuraRefreshEvent: false);

        int sellPrice = run.ResolveAuthoritativeSellPrice(entry, prices);
        Assert.Equal(stdBuy, sellPrice);
        Assert.True(sellPrice <= stdBuy, "全额退货叠 DoubleEconomy 时卖价严禁超过买价导致无限刷钱");
    }

    [Fact]
    public void Wave173_Contract_EightArmDavvy_CutlassLootPreservesPermanentTinyWithZeroTagPollution()
    {
        var shared = SharedGameDataFixture.Shared;
        const string davvyId = "50a31ea0-ed74-484a-b04b-30f6fe273958";
        const string davvyEncId = "96349563-bfb5-46ef-8dff-dbf1ff0d4196";
        const string cutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";

        var davvy = shared.CreateMonstersCopy()
            .FirstOrDefault(m => string.Equals(m.Id, davvyId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(davvy);

        var run = CreateMinimalRun(ERunState.Choice);
        run.Day = 13;
        var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
        shop.PreparePaginatedMonsterLoot(davvy!, shared.Pool.Get(davvyEncId));

        var dealtCutlass = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => string.Equals(RunState.ResolveCoreTemplateId(c), cutlassId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(dealtCutlass);
        Assert.Equal(ECardSize.Small, dealtCutlass!.Size);
        Assert.Equal(1, dealtCutlass.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
        Assert.NotNull(dealtCutlass.CoreCard);
        Assert.True(dealtCutlass.CoreCard!.IsTiny);
        Assert.DoesNotContain("Tiny", dealtCutlass.CoreCard.ExtraTags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wave173_Contract_ExpeditionTickets_UnlockNextDayAndConsumeTicketOnce()
    {
        var shared = SharedGameDataFixture.Shared;
        string[] allTicketIds =
        [
            CardPool.CrashSiteExpeditionTicketId,
            CardPool.JungleExpeditionTicketId,
            CardPool.TinyWorldExpeditionTicketId,
        ];

        // 1. 全部 3 张探险门票在标准任意天数及无尽高天均永不过期
        foreach (int day in new[] { 3, 5, 6, 9, 10, 14, 25 })
        {
            Assert.True(CardPool.HasAnyUnexpiredExpeditionTicket(day, 1));
            foreach (string ticketId in allTicketIds)
            {
                Assert.False(
                    CardPool.IsExpeditionTicketExpired(ticketId, day, 1),
                    $"v17.3 门票新规：门票 {ticketId} 在 Day {day} Hour 1 不得过期");
            }
        }

        // 2. 前十天（Day <= 10）严格执行原版固定探索日规则（Day 6 坠毁点 / Day 9 丛林神庙 / Day 10 微缩世界），非固定日绝不提前触发
        var run = CreateMinimalRun(ERunState.Choice);
        run.Day = 5;
        run.Hour = 1;
        void AddTicket(string instId, string ticketTemplateId, EInventorySection section, EContainerSocketId socket)
        {
            var entry = new RunState.CardEntry
            {
                InstanceId = instId,
                TemplateId = Guid.Parse(ticketTemplateId),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Gold,
                Owner = ECombatantId.Player,
                State = ECardState.Alive,
                Section = section,
                Socket = socket,
            };
            var tpl = shared.Repo.GetCard(ticketTemplateId);
            Assert.NotNull(tpl);
            var core = new CardInstance(tpl!, CardTier.Gold, null, instId);
            entry.BindAlignedCoreCard(core);
            run.Cards[instId] = entry;
            var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
            Assert.True(grid.TryPlaceOrShift(core, (int)socket));
        }

        AddTicket("arch_tk_jungle_1", CardPool.JungleExpeditionTicketId, EInventorySection.Hand, EContainerSocketId.Socket_0);
        AddTicket("arch_tk_jungle_2", CardPool.JungleExpeditionTicketId, EInventorySection.Stash, EContainerSocketId.Socket_0);
        AddTicket("arch_tk_crash_1", CardPool.CrashSiteExpeditionTicketId, EInventorySection.Stash, EContainerSocketId.Socket_1);

        var planDay5 = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.False(planDay5.ShouldTrigger, "前十天非固定日 Day 5 Hour 1 持票不得提前解锁神庙或坠毁点");

        run.Day = 6;
        run.Hour = 1;
        var planDay6Vanilla = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.True(planDay6Vanilla.ShouldTrigger, "前十天固定日 Day 6 Hour 1 持有坠毁点票必须触发坠毁点单入口");
        Assert.False(planDay6Vanilla.RequiresChoice, "前十天 Day 6 仅允许开放当日对应的坠毁点单入口，绝不提前开放神庙");
        Assert.Equal(CardPool.CrashSiteExpeditionRoomId, planDay6Vanilla.DirectRoomEncounterId);

        run.Day = 10;
        run.Hour = 1;
        var planDay10NoTiny = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.False(planDay10NoTiny.ShouldTrigger, "前十天 Day 10 未持微缩世界票时，持有神庙/坠毁点票也不得提前触发");

        // 3. 10 天后（Day > 10，如 Day 11 Hour 1 携带 2 张神庙票 + 1 张坠毁点票）-> 触发「持票次日生效」去重开放双入口
        run.Day = 11;
        run.Hour = 1;
        var planDay11 = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.True(planDay11.ShouldTrigger, "10 天后 Day 11 Hour 1 持票必须解锁探险入口");
        Assert.True(planDay11.RequiresChoice, "10 天后同时持有多种探险门票时必须返回多选入口");
        Assert.Equal(2, planDay11.CandidateRoomEncounterIds.Count);
        Assert.Contains(CardPool.JungleExpeditionRoomId, planDay11.CandidateRoomEncounterIds);
        Assert.Contains(CardPool.CrashSiteExpeditionRoomId, planDay11.CandidateRoomEncounterIds);

        // 4. 进房严格只消耗 1 张对应门票（2 张神庙票仅扣 1 张，坠毁点票不受波及）
        var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
        var stepEngine = new EncounterStepEngine(run, shared.Pool, shared.Repo, shop, new Random(20261215));
        var consumeEvents = new List<IGameSimEvent>();
        Assert.True(stepEngine.ConsumeExpeditionTicketForRoom(CardPool.JungleExpeditionRoomId, consumeEvents));
        Assert.Single(consumeEvents);
        var remainingAfterFirst = EncounterStepEngine.FindHeldExpeditionTickets(run);
        Assert.Equal(1, remainingAfterFirst.Count(t => string.Equals(t.RoomEncounterId, CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, remainingAfterFirst.Count(t => string.Equals(t.RoomEncounterId, CardPool.CrashSiteExpeditionRoomId, StringComparison.OrdinalIgnoreCase)));

        // 同日防重：当天已进过神庙则不再重复列出神庙，但未进过的坠毁点仍可进入
        run.VisitedDayEncounterIds.Add(CardPool.JungleExpeditionRoomId);
        var planSameDay = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.True(planSameDay.ShouldTrigger);
        Assert.False(planSameDay.RequiresChoice);
        Assert.Equal(CardPool.CrashSiteExpeditionRoomId, planSameDay.DirectRoomEncounterId);

        // 5. 10 天后跨至次日 Day 12（即使历史曾访问过也不得被永久锁死）：凭第 2 张神庙票可再次进入；消耗完后次日无票不再触发
        run.Day = 12;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        run.VisitedSingleSpawnEncounterIds.Add(CardPool.JungleExpeditionRoomId);
        var planDay12 = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.True(planDay12.ShouldTrigger);
        Assert.Contains(CardPool.JungleExpeditionRoomId, planDay12.CandidateRoomEncounterIds);

        Assert.True(stepEngine.ConsumeExpeditionTicketForRoom(CardPool.JungleExpeditionRoomId));
        Assert.True(stepEngine.ConsumeExpeditionTicketForRoom(CardPool.CrashSiteExpeditionRoomId));
        Assert.Empty(EncounterStepEngine.FindHeldExpeditionTickets(run));

        run.Day = 13;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        var planNoTicket = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.False(planNoTicket.ShouldTrigger, "全部门票消耗完毕且无新票时次日不得再解锁探险入口");

        // 6. 再次获得新票后（含无尽高天 Day 25），次日 Hour 1 立即重新开放单入口
        AddTicket("arch_tk_tiny_new", CardPool.TinyWorldExpeditionTicketId, EInventorySection.Stash, EContainerSocketId.Socket_2);
        run.Day = 25;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        var planEndlessReentry = EncounterStepEngine.BuildDayStartExpeditionPlan(run, shared.Pool, shared.Repo);
        Assert.True(planEndlessReentry.ShouldTrigger, "无尽高天再次打到新门票后次日必须可重新进入");
        Assert.False(planEndlessReentry.RequiresChoice);
        Assert.Equal(CardPool.TinyWorldExpeditionRoomId, planEndlessReentry.DirectRoomEncounterId);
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
        // 聚焦真实行为不变量（去除脆性源码内部私有函数名打卡）：
        // ChoiceState Gate 永不假阳性 locks=1、Poolable.InPool 绝不误毁、L1 不强拆活态节点、已停播 Director 0ms 即时收尾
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

        // 保留真正致命的 Android 显式接口名防回归红线（INodeSequence.ReturnToPool）
        string root = ResolveMainRepoRoot();
        string androidCompatPath = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook", "bazaar_compat_patches.hpp"));
        if (File.Exists(androidCompatPath))
        {
            string compatSrc = StripComments(File.ReadAllText(androidCompatPath));
            Assert.Contains("TheBazaar.SequenceFramework.INodeSequence.ReturnToPool", compatSrc, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RuleL_BugYeww_CardHighlightAndFusionGlareAllTierParityContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 核验 tools/layer3_parity_manifest.json：6 项已双端对齐的核心锁定域 Hook 严禁回退进 pc_only_allowlist（保持真 PARITY_OK）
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

        // ② 保留核心安全红线：内置 Hint 粒子安全停播函数严禁 Destroy 内置节点
        string hySrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Core", "ClientVfxAudioHygiene.cs")));
        string stopHintBody = ExtractNamedMethodBody(hySrc, "StopCardHintAndHighlightVfx");
        Assert.False(string.IsNullOrWhiteSpace(stopHintBody), "ClientVfxAudioHygiene 缺少内置 Hint 粒子安全停播函数 StopCardHintAndHighlightVfx");
        Assert.DoesNotMatch(new Regex(@"\bDestroy(?:Immediate)?\s*\("), stopHintBody);
        Assert.DoesNotContain("destroyGameObjects: true", stopHintBody, StringComparison.Ordinal);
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
    public void V173_SingleSourceLogRedFlags_SharedTruthCases_And_Il2CppReflectionGateContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 单一日志红牌真源 tools/log_red_flags.json 完整性 + 0 自愈阈值（threshold == 1）硬锁
        string redFlagsPath = Path.Combine(root, "tools", "log_red_flags.json");
        Assert.True(File.Exists(redFlagsPath), "缺少日志红牌单一真源 tools/log_red_flags.json");
        using (var rfDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(redFlagsPath)))
        {
            var rfRoot = rfDoc.RootElement;
            var harmless = rfRoot.GetProperty("harmless_optional_old_apk_hooks")
                .EnumerateArray().Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.Ordinal);
            Assert.True(harmless.Count >= 6, $"无害旧 APK 可选钩子白名单应 >= 6，实际={harmless.Count}");

            var bepinexIds = rfRoot.GetProperty("bepinex_zero_tolerance")
                .EnumerateArray().Select(e => e.GetProperty("id").GetString() ?? "").ToHashSet(StringComparer.Ordinal);
            foreach (string req in new[]
            {
                "NullReferenceException", "PickerSelfHeal", "PvPTimeout8s", "LevelUpVisualResidual",
                "SafeHarmonyDegradedHook", "ProjectileInactiveCoroutine", "WIRE_W3_REROLL_EVENT_FILL",
            })
            {
                Assert.Contains(req, bepinexIds);
            }

            var selfHealRules = rfRoot.GetProperty("self_heal_zero_tolerance").EnumerateArray().ToList();
            Assert.True(selfHealRules.Count >= 2, "self_heal_zero_tolerance 必须至少涵盖 UpperAreaInvariant 与 LoadBoardPresIllegal");
            foreach (var r in selfHealRules)
            {
                int th = r.GetProperty("threshold").GetInt32();
                Assert.Equal(1, th); // v17.3 硬收紧：0 自愈容忍（出现 1 次即亮红牌！）
            }

            var serverIds = rfRoot.GetProperty("server_zero_tolerance")
                .EnumerateArray().Select(e => e.GetProperty("id").GetString() ?? "").ToHashSet(StringComparer.Ordinal);
            Assert.Contains("ServerAdvisorPreview404", serverIds);
            Assert.Contains("WIRE_W3_REROLL_EVENT_FILL", serverIds);
            Assert.Contains("WIRE_W8B_MULTI_ENCHANT_REV_BUMP", serverIds);

            var flightTags = rfRoot.GetProperty("flight_ring_self_heal_tags")
                .EnumerateArray().Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.Ordinal);
            Assert.True(flightTags.Count >= 8, "flight_ring_self_heal_tags 必须涵盖客户端飞行环核心自愈标签");
        }

        // ② runtime_smoke_gate.py、diag_ai.py 与 verify_gate.py 必须共同消费单一真源且诚实标注
        string smokeSrc = File.ReadAllText(Path.Combine(root, "tools", "runtime_smoke_gate.py"));
        Assert.Contains("log_red_flags.json", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("/diag/hooks", smokeSrc, StringComparison.Ordinal);
        Assert.Contains("/diag/self-heal", smokeSrc, StringComparison.Ordinal);

        string diagSrc = File.ReadAllText(Path.Combine(root, "tools", "diag_ai.py"));
        Assert.Contains("log_red_flags.json", diagSrc, StringComparison.Ordinal);
        Assert.Contains("FLIGHT_RING_SELF_HEAL", diagSrc, StringComparison.Ordinal);

        string verifyGateSrc = File.ReadAllText(Path.Combine(root, "tools", "verify_gate.py"));
        Assert.Contains("[客户端未验证]", verifyGateSrc, StringComparison.Ordinal);

        // ③ 双端共享纯真值用例矩阵 tools/shared_lifecycle_truth_cases.json 合法且覆盖完备
        string sharedTruthPath = Path.Combine(root, "tools", "shared_lifecycle_truth_cases.json");
        Assert.True(File.Exists(sharedTruthPath), "缺少双端共享生命周期真值用例矩阵 tools/shared_lifecycle_truth_cases.json");
        using (var stDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(sharedTruthPath)))
        {
            var suites = stDoc.RootElement.GetProperty("suites");
            int suiteCount = 0;
            int caseCount = 0;
            foreach (var prop in suites.EnumerateObject())
            {
                suiteCount++;
                caseCount += prop.Value.GetArrayLength();
            }
            Assert.True(suiteCount >= 15 && caseCount >= 70, $"共享真值用例矩阵规模不足: suites={suiteCount}, cases={caseCount}");
        }

        // ④ compat_doctor.py 必须保留高价值 Android IL2CPP 全量反射体检引擎与自测入口
        string doctorSrc = File.ReadAllText(Path.Combine(root, "tools", "compat_doctor.py"));
        Assert.Contains("def run_android_il2cpp_reflection_gate(", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("EXPLICIT_INTERFACE_BUG", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("load_android_apk_metadata_strings", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("--self-test-il2cpp-reflection", doctorSrc, StringComparison.Ordinal);
    }

    // =========================================================================
    // Layer 4 (Historical Compendium): RunContentSelection 单点收口 + 幽灵池分级隔离 + Rule F 双端历史图鉴同构契约
    // =========================================================================

    [Fact]
    public void HistoricalContent_ServerMustNotBypassRunContentSelection_StaticContract()
    {
        string root = ResolveMainRepoRoot();
        string serverDir = Path.Combine(root, "src", "BazaarServer");

        // ① 禁止 src/BazaarServer/ 绕过 RunContentSelection.FromRules 直接向核心解析中枢传入 *.SelectedModIds
        var bypassRegex = new Regex(
            @"\b(ResolveRunModContext|ResolveEffectiveRegistryForMods|ResolveReadOnlyModView|GetAllAvailableMutators|ComputeEffectiveModSetHash|ComputeEffectiveModSetHashForSelection|ComputeEffectiveModSetHashLocal|ComputeEffectiveModSetHashLocalForSelection|ResolveEffectiveGhostPoolPartition|ResolveEffectiveGhostPoolPartitionForSelection|ExportMergedLocalizationForMods)\s*\([^;\n]*\b\w+\s*\??\.\s*SelectedModIds\b");

        var violations = new List<string>();
        foreach (string csFile in Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, csFile).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string clean = StripComments(File.ReadAllText(csFile));
            string[] lines = clean.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (!bypassRegex.IsMatch(line))
                    continue;

                // 唯一允许白名单：ServerModHost.cs 内部为了分离纯玩法 Mod 哈希以构造 mod:<hash12>+hist:<preset> 组合分区键
                if (string.Equals(Path.GetFileName(csFile), "ServerModHost.cs", StringComparison.OrdinalIgnoreCase)
                    && line.Contains("RunContentSelection.FromModIds(effSelection.SelectedModIds)", StringComparison.Ordinal))
                {
                    continue;
                }

                violations.Add($"{rel}:{i + 1}: {line.Trim()}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "src/BazaarServer/ 严禁绕过 RunContentSelection.FromRules(...) 直接传入 rules.SelectedModIds：\n"
            + string.Join("\n", violations));

        // ② ServerModHost 必须升级为 32 槽有界 LRU（严禁残留旧版满 16 整表 .Clear()）且 ZeroShell 不向动态 GameData.db.zip 注入 sys_historical_overlay
        string modHostSrc = StripComments(File.ReadAllText(Path.Combine(serverDir, "Mods", "ServerModHost.cs")));
        Assert.Contains("IsolatedCacheCapacity = 32", modHostSrc, StringComparison.Ordinal);
        Assert.Contains("BoundedLruCache<string, RunModContext>", modHostSrc, StringComparison.Ordinal);
        Assert.Contains("BoundedLruCache<string, ModRegistry>", modHostSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_runModContextCache.Count >= 16", modHostSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_isolatedRegistryCache.Count >= 16", modHostSrc, StringComparison.Ordinal);

        string dynamicOverlaySrc = StripComments(File.ReadAllText(Path.Combine(serverDir, "Data", "DynamicGameDataOverlayBuilder.cs")));
        Assert.DoesNotContain("HistoricalCardCatalog", dynamicOverlaySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("sys_historical_overlay", dynamicOverlaySrc, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoricalContent_GhostPoolPartitionIsolation_AndOverlayShallowCloneBehavior()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var baseRules = new CustomRunRuleSet();

        // ① 纯原版标准局保持 "standard"，联合哈希为空串（0 回归）
        Assert.Equal(
            "standard",
            ServerModHost.ResolveEffectiveGhostPoolPartitionForSelection(baseRules, RunContentSelection.FromRules(baseRules), hasCustomCardInRun: false, modHost: null));
        Assert.Equal(
            string.Empty,
            ServerModHost.ComputeEffectiveModSetHashForSelection(RunContentSelection.Empty, modHost: null));

        // ② 官方大版本预设进入 "hist:<presetId>" 互打，严禁落入 "standard"
        var presetRules = new CustomRunRuleSet
        {
            HistoricalPresetId = "v1.0.0",
            HistoricalCardOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["11111111-1111-1111-1111-111111111111"] = "s1",
                ["22222222-2222-2222-2222-222222222222"] = "s2",
            },
        };
        string presetPartition = ServerModHost.ResolveEffectiveGhostPoolPartitionForSelection(
            presetRules, RunContentSelection.FromRules(presetRules), hasCustomCardInRun: false, modHost: null);
        Assert.Equal("hist:v1.0.0", presetPartition);
        Assert.NotEqual("standard", presetPartition);

        // ③ 自由散选单卡进入 "hist:custom"，严禁落入 "standard"
        var scatterRules = new CustomRunRuleSet
        {
            HistoricalPresetId = null,
            HistoricalCardOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["22222222-2222-2222-2222-222222222222"] = "s2",
                ["11111111-1111-1111-1111-111111111111"] = "s1",
            },
        };
        string scatterPartition = ServerModHost.ResolveEffectiveGhostPoolPartitionForSelection(
            scatterRules, RunContentSelection.FromRules(scatterRules), hasCustomCardInRun: false, modHost: null);
        Assert.Equal("hist:custom", scatterPartition);
        Assert.NotEqual("standard", scatterPartition);

        // ④ 沙盒局即使叠加历史覆写也必须严守 "none"（绝不入幽灵池）
        var sandboxHistRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.SandboxLab,
            HistoricalPresetId = "v1.0.0",
            HistoricalCardOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["11111111-1111-1111-1111-111111111111"] = "s1",
            },
        };
        Assert.Equal(
            "none",
            ServerModHost.ResolveEffectiveGhostPoolPartitionForSelection(
                sandboxHistRules, RunContentSelection.FromRules(sandboxHistRules), hasCustomCardInRun: false, modHost: null));

        // ⑤ 历史覆写联合哈希非空且与字典插入顺序无关（12 位小写 hex，用于 ETag 失效与官方榜拦截）
        string hashA = ServerModHost.ComputeEffectiveModSetHashForSelection(RunContentSelection.FromRules(presetRules), modHost: null);
        string hashB = ServerModHost.ComputeEffectiveModSetHashForSelection(RunContentSelection.FromRules(scatterRules), modHost: null);
        Assert.Equal(12, hashA.Length);
        Assert.Equal(hashA, hashB);

        // ⑥ HistoricalOverlayRepositoryBuilder：无覆写时零拷贝直返 BaseRepository，默认 32 槽有界 LRU
        var builder = new HistoricalOverlayRepositoryBuilder(repo, HistoricalCardCatalog.Empty);
        Assert.Equal(HistoricalOverlayRepositoryBuilder.DefaultCacheCapacity, builder.Capacity);
        Assert.Same(repo, builder.BuildOrGet(null));
        Assert.Same(repo, builder.BuildOrGet(new Dictionary<string, string>()));
    }

    [Fact]
    public void RuleF_HistoricalCompendium_DualPlatformParityContract()
    {
        string root = ResolveMainRepoRoot();

        // ① 服务端统一历史路由与收口锚点
        string modEndpointsSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Mods", "ModEndpoints.cs")));
        Assert.Contains("/api/mods/history/index", modEndpointsSrc, StringComparison.Ordinal);
        Assert.Contains("/api/mods/history/card/{templateId}", modEndpointsSrc, StringComparison.Ordinal);
        Assert.Contains("/api/mods/history/selection", modEndpointsSrc, StringComparison.Ordinal);
        Assert.Contains("RunContentSelection.FromRules(run.CustomRules)", modEndpointsSrc, StringComparison.Ordinal);

        string runEngineSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "RunEngine.cs")));
        Assert.Contains("ApplySandboxContentContext", runEngineSrc, StringComparison.Ordinal);
        Assert.Contains("TryResolveVisualOverrideLookupId", runEngineSrc, StringComparison.Ordinal);

        string simConverterSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "CombatSimConverter.cs")));
        Assert.Contains("coreCard?.SizeOverride", simConverterSrc, StringComparison.Ordinal);
        Assert.Contains("productCard?.SizeOverride", simConverterSrc, StringComparison.Ordinal);

        string snapshotSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "RunSnapshotSerializer.cs")));
        Assert.Contains("coreTpl.Quests is { Count: > 0 }", snapshotSrc, StringComparison.Ordinal);

        // ② PC 端统一历史路由、双入口融合与局内 IsPatchOverride 对齐锚点
        string pcStoreSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "Historical", "HistoricalCardIndexStore.cs")));
        string pcSyncSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Core", "ModContentSyncClient.cs")));
        string pcLocSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "LocalizationOverlayModule.cs")));
        string pcVisSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "CustomContentVisualModule.cs")));
        string pcMenuSrc = StripComments(File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "NativeMenuEmbedModule.cs")));

        Assert.Contains("/api/mods/history/selection", pcSyncSrc, StringComparison.Ordinal);
        Assert.Contains("SyncFromServerAsync", pcStoreSrc, StringComparison.Ordinal);
        Assert.Contains("ov.ClearQuests", pcLocSrc, StringComparison.Ordinal);
        Assert.Contains("ov.ReplaceTags", pcLocSrc, StringComparison.Ordinal);
        Assert.Contains("ov.VersionBadge", pcLocSrc, StringComparison.Ordinal);
        Assert.Contains("CreateTooltipData", pcVisSrc, StringComparison.Ordinal);
        Assert.Contains("MountMainMenuHistoryButton", pcMenuSrc, StringComparison.Ordinal);
        Assert.Contains("MountHeroSelectHistoryButton", pcMenuSrc, StringComparison.Ordinal);

        // ③ Android 端对称同构清单契约（同盘存在兄弟仓时强制校验）
        string androidRoot = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android"));
        if (Directory.Exists(androidRoot))
        {
            string javaDir = Path.Combine(androidRoot, "launcher-java", "com", "bazaar", "selfhosted");
            string packStorePath = Path.Combine(javaDir, "BazaarHistoricalPackStore.java");
            string codexViewPath = Path.Combine(javaDir, "BazaarHistoricalCodexView.java");
            Assert.True(File.Exists(packStorePath), "Android 端缺少 BazaarHistoricalPackStore.java（违反 Rule F 历史图鉴双端同构）");
            Assert.True(File.Exists(codexViewPath), "Android 端缺少 BazaarHistoricalCodexView.java（违反 Rule F 历史图鉴双端同构）");

            string packStoreJava = StripComments(File.ReadAllText(packStorePath));
            string syncBridgeJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarModSyncBridge.java")));
            string extractorJava = StripComments(File.ReadAllText(Path.Combine(javaDir, "BazaarEmbeddedExtractor.java")));

            Assert.Contains("/api/mods/history/selection", packStoreJava, StringComparison.Ordinal);
            Assert.Contains("historical_cards.pack", packStoreJava, StringComparison.Ordinal);
            Assert.Contains("onNativeOpenHistoricalCodex", syncBridgeJava, StringComparison.Ordinal);
            Assert.Contains("versionBadge", syncBridgeJava, StringComparison.Ordinal);
            Assert.Contains("replaceTags", syncBridgeJava, StringComparison.Ordinal);
            Assert.Contains("clearQuests", syncBridgeJava, StringComparison.Ordinal);
            Assert.Contains(".historical_cards_stamp", extractorJava, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RuleF_CrossEndPresetSsot_ZeroDriftContract()
    {
        string root = ResolveMainRepoRoot();
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        var presets = new (EGameModePreset EnumVal, string Name, CustomRunRuleSet Truth)[]
        {
            (EGameModePreset.PureOfficial, "PureOfficial", PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.Standard)),
            (EGameModePreset.EnhancedFun, "EnhancedFun", PresetCatalog.Create(EGameModePreset.EnhancedFun, ESpecialModeId.Standard)),
            (EGameModePreset.ExtremeRoguelike, "ExtremeRoguelike", PresetCatalog.Create(EGameModePreset.ExtremeRoguelike, ESpecialModeId.Standard)),
        };

        // 1. 主真源闭环：三套内置预设经 ResolveEffectivePresetId 往返绝不得意外降级为 Custom
        foreach (var (enumVal, name, truth) in presets)
        {
            Assert.Equal(enumVal, truth.ResolveEffectivePresetId());
            Assert.True(truth.MonsterLootChooseOne, $"真源预设 {name} 的 MonsterLootChooseOne 必须为 true");
        }

        // 2. PC 客户端 CustomGameplayUI.Models.cs::ApplyNumericPresetValuesOnly 必须 1:1 对齐 PresetCatalog.Create
        string pcModelsPath = Path.Combine(root, "src", "BazaarLauncher", "CustomGameplayUI.Models.cs");
        string pcClean = StripComments(File.ReadAllText(pcModelsPath));
        string pcFnBody = ExtractNamedMethodBody(pcClean, "ApplyNumericPresetValuesOnly");
        Assert.False(string.IsNullOrWhiteSpace(pcFnBody), "未在 CustomGameplayUI.Models.cs 找到 ApplyNumericPresetValuesOnly");

        Match efMatch = Regex.Match(pcFnBody, @"if\s*\([^\n]*""EnhancedFun""[^\n]*\)\s*\{");
        Match erMatch = Regex.Match(pcFnBody, @"if\s*\([^\n]*""ExtremeRoguelike""[^\n]*\)\s*\{");
        Assert.True(efMatch.Success, "PC ApplyNumericPresetValuesOnly 缺少 EnhancedFun 分支");
        Assert.True(erMatch.Success, "PC ApplyNumericPresetValuesOnly 缺少 ExtremeRoguelike 分支");

        string pcEfBlock = ExtractBracedBlockFrom(pcFnBody, efMatch.Index + efMatch.Length - 1);
        string pcErBlock = ExtractBracedBlockFrom(pcFnBody, erMatch.Index + erMatch.Length - 1);
        string pcPoTail = pcFnBody[(erMatch.Index + erMatch.Length - 1 + pcErBlock.Length)..];

        var pcBlocks = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PureOfficial"] = pcPoTail,
            ["EnhancedFun"] = pcEfBlock,
            ["ExtremeRoguelike"] = pcErBlock,
        };

        foreach (var (_, name, truth) in presets)
        {
            string block = pcBlocks[name];
            AssertCsInt(block, "StartingGold", truth.StartingGold, $"PC.{name}");
            AssertCsInt(block, "StartingIncome", truth.StartingIncome, $"PC.{name}");
            AssertCsInt(block, "StartingExperience", truth.StartingExperience, $"PC.{name}");
            AssertCsInt(block, "StartingPrestige", truth.StartingPrestige, $"PC.{name}");
            AssertCsInt(block, "StartingHealth", truth.StartingHealth, $"PC.{name}");
            AssertCsBool(block, "MonsterLootChooseOne", truth.MonsterLootChooseOne, $"PC.{name}");
            AssertCsInt(block, "MonsterLootBonusChoices", truth.MonsterLootBonusChoices, $"PC.{name}");
            AssertCsInt(block, "MonsterLootTierBonus", truth.MonsterLootTierBonus, $"PC.{name}");
            AssertCsDouble(block, "ShopHighTierBonusPct", truth.ShopHighTierBonusPct, $"PC.{name}", inv);
            AssertCsDouble(block, "ShopPriceMultiplier", truth.ShopPriceMultiplier, $"PC.{name}", inv);
            AssertCsDouble(block, "EnemyStatMultiplier", truth.EnemyStatMultiplier, $"PC.{name}", inv);
            AssertCsBool(block, "DisableFatesRevive", truth.DisableFatesRevive, $"PC.{name}");

            var pcMults = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (Match mm in Regex.Matches(block, @"EncounterCategoryMultipliers\[\s*""([^""]+)""\s*\]\s*=\s*([^;]+);"))
            {
                pcMults[mm.Groups[1].Value] = double.Parse(mm.Groups[2].Value.Trim().TrimEnd('f', 'F', 'd', 'D'), inv);
            }
            Assert.Equal(truth.EncounterCategoryMultipliers.Count, pcMults.Count);
            foreach (var (k, expectedVal) in truth.EncounterCategoryMultipliers)
            {
                Assert.True(pcMults.TryGetValue(k, out double actualVal), $"PC.{name} 缺少遭遇倍率键 {k}");
                Assert.True(Math.Abs(actualVal - expectedVal) <= 1e-6, $"PC.{name}.EncounterCategoryMultipliers[{k}]={actualVal} != 真源 {expectedVal}");
            }
        }

        // 3. Android 控制台 bazaar_console.html（同盘存在兄弟仓时强校验：消费 defaultRules + 兜底表 1:1 零漂移）
        string androidConsolePath = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "assets", "bazaar_console.html"));
        if (File.Exists(androidConsolePath))
        {
            string html = File.ReadAllText(androidConsolePath);
            Assert.Contains("defaultRules", html, StringComparison.Ordinal);

            Match jsObjMatch = Regex.Match(html, @"\bPRESET_NUMERIC_VALUES\s*=\s*\{");
            Assert.True(jsObjMatch.Success, "Android bazaar_console.html 缺少 PRESET_NUMERIC_VALUES 兜底表");
            string jsRawObj = ExtractBracedBlockFrom(html, jsObjMatch.Index + jsObjMatch.Length - 1);
            string jsonNormalized = NormalizeJsObjectLiteralToJson(jsRawObj);

            using var doc = System.Text.Json.JsonDocument.Parse(jsonNormalized);
            foreach (var (_, name, truth) in presets)
            {
                Assert.True(doc.RootElement.TryGetProperty(name, out var pEl), $"Android PRESET_NUMERIC_VALUES 缺少预设 {name}");
                AssertJsonInt(pEl, "startingGold", truth.StartingGold, $"Android.{name}");
                AssertJsonInt(pEl, "startingIncome", truth.StartingIncome, $"Android.{name}");
                AssertJsonInt(pEl, "startingExperience", truth.StartingExperience, $"Android.{name}");
                AssertJsonInt(pEl, "startingPrestige", truth.StartingPrestige, $"Android.{name}");
                AssertJsonInt(pEl, "startingHealth", truth.StartingHealth, $"Android.{name}");
                AssertJsonBool(pEl, "monsterLootChooseOne", truth.MonsterLootChooseOne, $"Android.{name}");
                AssertJsonInt(pEl, "monsterLootBonusChoices", truth.MonsterLootBonusChoices, $"Android.{name}");
                AssertJsonInt(pEl, "monsterLootTierBonus", truth.MonsterLootTierBonus, $"Android.{name}");
                AssertJsonDouble(pEl, "shopHighTierBonusPct", truth.ShopHighTierBonusPct, $"Android.{name}");
                AssertJsonDouble(pEl, "shopPriceMultiplier", truth.ShopPriceMultiplier, $"Android.{name}");
                AssertJsonDouble(pEl, "enemyStatMultiplier", truth.EnemyStatMultiplier, $"Android.{name}");
                AssertJsonBool(pEl, "disableFatesRevive", truth.DisableFatesRevive, $"Android.{name}");

                bool hasMultProp = pEl.TryGetProperty("encounterCategoryMultipliers", out var mEl)
                    && mEl.ValueKind == System.Text.Json.JsonValueKind.Object;
                if (truth.EncounterCategoryMultipliers.Count == 0)
                {
                    if (hasMultProp)
                        Assert.Empty(mEl.EnumerateObject());
                }
                else
                {
                    Assert.True(hasMultProp, $"Android.{name} 缺少 encounterCategoryMultipliers（真源含 {truth.EncounterCategoryMultipliers.Count} 项）");
                    var actualMults = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var prop in mEl.EnumerateObject())
                        actualMults[prop.Name] = prop.Value.GetDouble();
                    Assert.Equal(truth.EncounterCategoryMultipliers.Count, actualMults.Count);
                    foreach (var (k, expectedVal) in truth.EncounterCategoryMultipliers)
                    {
                        Assert.True(actualMults.TryGetValue(k, out double actualVal), $"Android.{name}.encounterCategoryMultipliers 缺少键 {k}");
                        Assert.True(Math.Abs(actualVal - expectedVal) <= 1e-6, $"Android.{name}.encounterCategoryMultipliers[{k}]={actualVal} != 真源 {expectedVal}");
                    }
                }
            }
        }
    }

    [Fact]
    public void RuleF_CompatDoctor_Arm64PrologueAndPresetGateContract()
    {
        string root = ResolveMainRepoRoot();
        string doctorPath = Path.Combine(root, "tools", "compat_doctor.py");
        Assert.True(File.Exists(doctorPath), "缺少 tools/compat_doctor.py");
        string doctorSrc = File.ReadAllText(doctorPath);

        // 1. compat_doctor 必须具备 1:1 ARM64 序言解码铁闸与跨端预设真源铁闸并接入 Stage 5
        Assert.Contains("def validate_arm64_hook_prologue(", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("def run_android_arm64_prologue_gate(", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("def run_cross_end_preset_ssot_gate(", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("run_android_arm64_prologue_gate(android_repo, a_hooks)", doctorSrc, StringComparison.Ordinal);
        Assert.Contains("run_cross_end_preset_ssot_gate(repo_root, launcher_dir, android_repo)", doctorSrc, StringComparison.Ordinal);

        foreach (string mask in new[] { "0xD65F0000", "0xD65F0BFF", "0xD65F0FFF", "0x14000000", "0xD61F0000", "0x54000000", "0x34000000", "0x36000000", "0x3B000000", "0x18000000" })
        {
            Assert.Contains(mask, doctorSrc, StringComparison.OrdinalIgnoreCase);
        }

        // 2. 与安卓 C++ 运行时 ValidateArm64HookPrologue 关键位掩码保持 1:1 锁步
        string bridgeCppPath = Path.GetFullPath(Path.Combine(root, "..", "thebazaar-android", "native-hook", "bazaar_mod_bridge.cpp"));
        if (File.Exists(bridgeCppPath))
        {
            string bridgeSrc = File.ReadAllText(bridgeCppPath);
            Assert.Contains("ValidateArm64HookPrologue(", bridgeSrc, StringComparison.Ordinal);
            foreach (string mask in new[] { "0xD65F0000u", "0x14000000u", "0xD61F0000u", "0x3B000000u" })
            {
                Assert.Contains(mask, bridgeSrc, StringComparison.Ordinal);
            }
        }
    }

    private static string ExtractBracedBlockFrom(string text, int openBraceIdx)
    {
        int depth = 0;
        char inStr = '\0';
        bool esc = false;
        for (int i = openBraceIdx; i < text.Length; i++)
        {
            char ch = text[i];
            if (inStr != '\0')
            {
                if (esc) { esc = false; }
                else if (ch == '\\') { esc = true; }
                else if (ch == inStr) { inStr = '\0'; }
                continue;
            }
            if (ch == '"' || ch == '\'') { inStr = ch; }
            else if (ch == '{') { depth++; }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0) return text[openBraceIdx..(i + 1)];
            }
        }
        return string.Empty;
    }

    private static string NormalizeJsObjectLiteralToJson(string jsObj)
    {
        string cleaned = Regex.Replace(jsObj, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        cleaned = Regex.Replace(cleaned, @"//[^\r\n]*", string.Empty);
        cleaned = cleaned.Replace('\'', '"');
        cleaned = Regex.Replace(cleaned, @"([{,\s])([A-Za-z_][A-Za-z0-9_]*)\s*:", "$1\"$2\":");
        cleaned = Regex.Replace(cleaned, @",\s*([}\]])", "$1");
        return cleaned;
    }

    private static void AssertCsInt(string block, string prop, int expected, string ctx)
    {
        Match m = Regex.Match(block, $@"\b{prop}\s*=\s*(-?\d+)\s*;");
        Assert.True(m.Success, $"{ctx} 缺少整数赋值 {prop}");
        Assert.Equal(expected, int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static void AssertCsBool(string block, string prop, bool expected, string ctx)
    {
        Match m = Regex.Match(block, $@"\b{prop}\s*=\s*(true|false)\s*;", RegexOptions.IgnoreCase);
        Assert.True(m.Success, $"{ctx} 缺少布尔赋值 {prop}");
        Assert.Equal(expected, bool.Parse(m.Groups[1].Value));
    }

    private static void AssertCsDouble(string block, string prop, double expected, string ctx, System.Globalization.CultureInfo inv)
    {
        Match m = Regex.Match(block, $@"\b{prop}\s*=\s*(-?\d+(?:\.\d+)?)[fFdD]?\s*;");
        Assert.True(m.Success, $"{ctx} 缺少浮点赋值 {prop}");
        double actual = double.Parse(m.Groups[1].Value, inv);
        Assert.True(Math.Abs(actual - expected) <= 1e-6, $"{ctx}.{prop}={actual} != 真源 {expected}");
    }

    private static void AssertJsonInt(System.Text.Json.JsonElement el, string prop, int expected, string ctx)
    {
        Assert.True(el.TryGetProperty(prop, out var v), $"{ctx} 缺少字段 {prop}（真源={expected}）");
        Assert.Equal(expected, v.GetInt32());
    }

    private static void AssertJsonBool(System.Text.Json.JsonElement el, string prop, bool expected, string ctx)
    {
        Assert.True(el.TryGetProperty(prop, out var v), $"{ctx} 缺少字段 {prop}（真源={expected}）");
        Assert.Equal(expected, v.GetBoolean());
    }

    private static void AssertJsonDouble(System.Text.Json.JsonElement el, string prop, double expected, string ctx)
    {
        Assert.True(el.TryGetProperty(prop, out var v), $"{ctx} 缺少字段 {prop}（真源={expected}）");
        double actual = v.GetDouble();
        Assert.True(Math.Abs(actual - expected) <= 1e-6, $"{ctx}.{prop}={actual} != 真源 {expected}");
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
