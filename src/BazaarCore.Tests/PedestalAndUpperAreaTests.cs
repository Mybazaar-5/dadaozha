using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Bug 2（升级/附魔台遮挡战斗画面 & 上半区域残留防护）服务端快照、Resume 事件流与 RunEngine 状态机回归测试。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class PedestalAndUpperAreaTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Pygmalien,
        uint day = 3,
        uint hour = 3,
        int seed = 20261209)
    {
        var run = new RunState
        {
            RunId = "bug2_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b00_1111_1100,
            CustomRules = new CustomRunRuleSet().CloneNormalized(),
            RngSeed = seed,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 50;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 1000;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 1000;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 4;

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());

        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(engine, true);

        return (run, engine);
    }

    private static string AllocId(RunState run) => $"c_{++run.NextInstanceSeq}";

    private static CardTemplate FindUpgradePedestalTemplate()
    {
        var ped = Repo.Value.GetCard(CardPool.PedestalB1B2Id)
            ?? Repo.Value.GetCard(CardPool.PedestalSterlingId)
            ?? Repo.Value.CardsById.Values.FirstOrDefault(c =>
                string.Equals(c.Type, "PedestalEncounter", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(c.Id, out _));
        Assert.NotNull(ped);
        return ped!;
    }

    private static CardTemplate FindBronzeUpgradeableItem()
    {
        var item = Repo.Value.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase) &&
            c.Tiers != null &&
            c.Tiers.ContainsKey("Silver"));
        Assert.NotNull(item);
        return item!;
    }

    [Theory]
    [InlineData(ERunState.Choice)]
    [InlineData(ERunState.LevelUp)]
    [InlineData(ERunState.TournamentPvpChoice)]
    [InlineData(ERunState.EndRunVictory)]
    [InlineData(ERunState.EndRunDefeat)]
    public void Deserialize_NonEncounterStates_SanitizesStalePedestalMetadataAndActiveCard(ERunState nonEncounterState)
    {
        var (run, _) = CreateStartedRun();
        var pedTpl = FindUpgradePedestalTemplate();
        Guid pedGuid = Guid.Parse(pedTpl.Id);

        run.State = nonEncounterState;
        run.CurrentEncounterId = pedTpl.Id;
        run.ParentEncounterTemplateId = pedTpl.Id;

        string stalePedInst = AllocId(run);
        run.Cards[stalePedInst] = new RunState.CardEntry
        {
            InstanceId = stalePedInst,
            TemplateId = pedGuid,
            Type = ECardType.PedestalEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        run.ActiveEncounterCardInstanceId = stalePedInst;

        string snapJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var restored = RunSnapshotSerializer.Deserialize(snapJson, Repo.Value);

        Assert.Equal(nonEncounterState, restored.State);
        Assert.Null(restored.CurrentEncounterId);
        Assert.Null(restored.ParentEncounterTemplateId);
        Assert.Null(restored.ActiveEncounterCardInstanceId);
    }

    [Theory]
    [InlineData(ERunState.Pedestal)]
    [InlineData(ERunState.Encounter)]
    [InlineData(ERunState.Loot)]
    public void Deserialize_EncounterAndPedestalStates_PreservesLegitimateEncounterMetadata(ERunState activeState)
    {
        var (run, _) = CreateStartedRun();
        var pedTpl = FindUpgradePedestalTemplate();
        Guid pedGuid = Guid.Parse(pedTpl.Id);

        run.State = activeState;
        run.CurrentEncounterId = pedTpl.Id;

        string activeInst = AllocId(run);
        run.Cards[activeInst] = new RunState.CardEntry
        {
            InstanceId = activeInst,
            TemplateId = pedGuid,
            Type = activeState == ERunState.Pedestal ? ECardType.PedestalEncounter : ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        run.ActiveEncounterCardInstanceId = activeInst;

        string snapJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var restored = RunSnapshotSerializer.Deserialize(snapJson, Repo.Value);

        Assert.Equal(activeState, restored.State);
        Assert.Equal(pedTpl.Id, restored.CurrentEncounterId);
        Assert.Equal(activeInst, restored.ActiveEncounterCardInstanceId);
    }

    [Fact]
    public void BuildResumeStateSyncSnapshot_StripsStrayPedestalCards_ButPreservesSelectionSetOffers()
    {
        var (run, _) = CreateStartedRun();
        var pedTpl = FindUpgradePedestalTemplate();
        Guid pedGuid = Guid.Parse(pedTpl.Id);

        // 场景 A：LevelUp 态中既有合法的升级奖励祭坛选项（在 SelectionSet 内），又有游离残留祭坛卡（不在 SelectionSet 内）
        run.State = ERunState.LevelUp;
        run.CurrentEncounterId = pedTpl.Id; // 模拟脏残留

        string validOfferInst = AllocId(run);
        run.Cards[validOfferInst] = new RunState.CardEntry
        {
            InstanceId = validOfferInst,
            TemplateId = pedGuid,
            Type = ECardType.PedestalEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        run.SelectionSet.Add(validOfferInst);

        string strayPedInst = AllocId(run);
        run.Cards[strayPedInst] = new RunState.CardEntry
        {
            InstanceId = strayPedInst,
            TemplateId = pedGuid,
            Type = ECardType.PedestalEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };

        var levelUpSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run, updateWireTracking: false);
        Assert.Null(levelUpSnap.CurrentState?.CurrentEncounterId);
        Assert.Contains(levelUpSnap.Cards, c => c.InstanceId == validOfferInst);
        Assert.DoesNotContain(levelUpSnap.Cards, c => c.InstanceId == strayPedInst);

        // 场景 B：Combat / Loot 态中严禁携带任何游离 PedestalEncounter 卡，同时保留玩家拥有卡与合法 SelectionSet
        run.State = ERunState.Combat;
        var combatSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run, updateWireTracking: false);
        Assert.DoesNotContain(combatSnap.Cards, c => c.InstanceId == strayPedInst);

        run.State = ERunState.Loot;
        var lootSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run, updateWireTracking: false);
        Assert.DoesNotContain(lootSnap.Cards, c => c.InstanceId == strayPedInst);
    }

    [Fact]
    public void BuildResumeEvents_ClearsStaleEncounterIdInNonEncounterStates_AndKeepsValidInPedestal()
    {
        var (run, _) = CreateStartedRun();
        var pedTpl = FindUpgradePedestalTemplate();

        // 非遭遇态即便 RunState.CurrentEncounterId 被历史脏写，Resume 转场事件必须下发 null
        run.State = ERunState.Choice;
        run.CurrentEncounterId = pedTpl.Id;
        var choiceEvents = RunSnapshotSerializer.BuildResumeEvents(run, stateSyncAlreadyCarriesBoard: true);
        var choiceTrans = choiceEvents.OfType<GameSimEventStateTransitioned>().Single();
        Assert.Equal(ERunState.Choice, choiceTrans.ToState);
        Assert.Null(choiceTrans.CurrentEncounterId);

        // 合法 Pedestal 态则完整保留 CurrentEncounterId
        run.State = ERunState.Pedestal;
        run.CurrentEncounterId = pedTpl.Id;
        var pedEvents = RunSnapshotSerializer.BuildResumeEvents(run, stateSyncAlreadyCarriesBoard: true);
        var pedTrans = pedEvents.OfType<GameSimEventStateTransitioned>().Single();
        Assert.Equal(ERunState.Pedestal, pedTrans.ToState);
        Assert.Equal(pedTpl.Id, pedTrans.CurrentEncounterId);
    }

    [Fact]
    public void RunEngine_UpgradePedestalExitAndCommit_NeverLeaksPedestalStateIntoChoiceOrCombat()
    {
        var (run, engine) = CreateStartedRun(day: 3, hour: 1);
        var pedTpl = FindUpgradePedestalTemplate();
        Guid pedGuid = Guid.Parse(pedTpl.Id);
        var itemTpl = FindBronzeUpgradeableItem();

        // 给玩家手牌放一件可升阶的青铜物品
        string itemInstId = AllocId(run);
        var itemCard = new CardInstance(itemTpl, CardTier.Bronze) { StartSlot = 3 };
        var itemEntry = new RunState.CardEntry
        {
            InstanceId = itemInstId,
            TemplateId = Guid.Parse(itemTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = itemCard,
        };
        run.Cards[itemInstId] = itemEntry;
        Assert.True(run.HandGrid.TryPlaceOrShift(itemCard, 3));

        // 路径 A：进入升级祭坛后直接退出（ExitCurrentStateCommand）
        string pedChoice1 = AllocId(run);
        run.Cards[pedChoice1] = new RunState.CardEntry
        {
            InstanceId = pedChoice1,
            TemplateId = pedGuid,
            Type = ECardType.PedestalEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        run.SelectionSet.Clear();
        run.SelectionSet.Add(pedChoice1);

        var enterOut1 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pedChoice1) });
        Assert.Null(enterOut1.Error);
        Assert.Equal(ERunState.Pedestal, run.State);
        Assert.Equal(pedTpl.Id, run.CurrentEncounterId);

        var exitOut = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);
        Assert.NotEqual(ERunState.Pedestal, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ParentEncounterTemplateId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        var exitTrans = exitOut.Events.OfType<GameSimEventStateTransitioned>().LastOrDefault();
        Assert.NotNull(exitTrans);
        Assert.Null(exitTrans!.CurrentEncounterId);

        // 路径 B：再次进入升级祭坛并提交升级物品（CommitToPedestalCommand）
        run.State = ERunState.Choice;
        string pedChoice2 = AllocId(run);
        run.Cards[pedChoice2] = new RunState.CardEntry
        {
            InstanceId = pedChoice2,
            TemplateId = pedGuid,
            Type = ECardType.PedestalEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        run.SelectionSet.Clear();
        run.SelectionSet.Add(pedChoice2);

        var enterOut2 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pedChoice2) });
        Assert.Null(enterOut2.Error);
        Assert.Equal(ERunState.Pedestal, run.State);

        var commitOut = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(itemInstId) });
        Assert.Null(commitOut.Error);
        Assert.NotEqual(ERunState.Pedestal, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ParentEncounterTemplateId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        var commitTrans = commitOut.Events.OfType<GameSimEventStateTransitioned>().LastOrDefault();
        Assert.NotNull(commitTrans);
        Assert.Null(commitTrans!.CurrentEncounterId);

        // 路径 C：离开祭坛后在下一小时选入野怪战，确认 CurrentEncounterId 与 Resume 快照绝不残留旧祭坛
        run.State = ERunState.Choice;
        var combatEncTpl = Pool.Value.OfType("CombatEncounter")
            .First(c => !string.IsNullOrEmpty(c.MonsterTemplateId) && Guid.TryParse(c.Id, out _));
        string monsterInst = AllocId(run);
        run.Cards[monsterInst] = new RunState.CardEntry
        {
            InstanceId = monsterInst,
            TemplateId = Guid.Parse(combatEncTpl.Id),
            Type = ECardType.CombatEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
        };
        run.SelectionSet.Clear();
        run.SelectionSet.Add(monsterInst);

        var combatOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(monsterInst) });
        Assert.Null(combatOut.Error);
        Assert.NotEqual(pedTpl.Id, run.CurrentEncounterId);

        var postCombatSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run, updateWireTracking: false);
        Assert.DoesNotContain(postCombatSnap.Cards, c => c.Type == ECardType.PedestalEncounter && !run.SelectionSet.Contains(c.InstanceId));
    }

    [Fact]
    public void HextechStart_PickInstantGrantAugment_TransitionsToCleanDay1ChoiceWithThreeEncounters()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
        }.CloneNormalized();

        var run = new RunState
        {
            RunId = "hex_start_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = EHero.Karnok,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules,
            RngSeed = 20261210,
        };

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());

        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(3, run.SelectionSet.Count);

        // 将首张海克斯候选替换为带即时赠金卡的棱彩军械库，完整复现 Karnok 选海克斯后同命令产卡 + 切 Choice 发 3 张 EventEncounter 的场景
        string pickedHexInstId = run.SelectionSet[0];
        var pickedCard = run.Cards[pickedHexInstId];
        var armoryMeta = HextechAugmentCatalog.TryGet("hex_p_prismatic_armory");
        Assert.NotNull(armoryMeta);
        pickedCard.CustomCardId = armoryMeta!.VisualBindingId;
        pickedCard.TemplateId = Guid.Parse(armoryMeta.BaseVisualTemplateId);
        pickedCard.Tier = ETier.Diamond;

        var pickOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(pickedHexInstId) });
        Assert.Null(pickOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.False(run.IsInHextechSelection);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        Assert.Equal(3, run.SelectionSet.Count);

        // 必拆包隔离（PreSplitGameSim 含购技/产金卡，SecondaryGameSimEvents 含 Choice 切态 + 3 张遭遇卡）
        Assert.NotNull(pickOut.PreSplitGameSim);
        Assert.NotNull(pickOut.SecondaryGameSimEvents);
        Assert.Contains(pickOut.PreSplitGameSim!.Events, e => e is GameSimEventCardSpawned);
        Assert.Contains(pickOut.PreSplitGameSim.Events, e => e is GameSimEventPlayerSkillEquipped);
        Assert.Equal(3, pickOut.SecondaryGameSimEvents!.OfType<GameSimEventCardDealt>().Count());
        Assert.Contains(pickOut.SecondaryGameSimEvents, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Choice && st.CurrentEncounterId == null);

        // Choice 态不得残留任何不在 SelectionSet 中的无主孤儿卡
        var selSet = new HashSet<string>(run.SelectionSet, StringComparer.Ordinal);
        Assert.DoesNotContain(run.Cards.Values, c => c.Owner == null && !selSet.Contains(c.InstanceId));
    }

    [Fact]
    public void UpperAreaEmptyChoiceFix_DualPlatformContract_CoversRemoveExistingPendingDrainAndGhostPortraitGuard()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string upperAreaPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.UpperAreaRootFix.cs");
        string gameSimPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.GameSim.cs");
        string compatRootPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.cs");
        string pedestalPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.PedestalAndHints.cs");
        string wave5Path = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.Wave5Stability.cs");

        string upperSrc = File.ReadAllText(upperAreaPath);
        string gameSimSrc = File.ReadAllText(gameSimPath);
        string compatSrc = File.ReadAllText(compatRootPath);
        string pedestalSrc = File.ReadAllText(pedestalPath);
        string wave5Src = File.ReadAllText(wave5Path);

        // PC 端 R5/R6/R7/R8/R9/R10 契约校验
        Assert.Contains("UpperAreaBoardRemoveExistingCardsPrefix", upperSrc);
        Assert.Contains("DrainStaleCardsPendingRemovalOnMain", upperSrc);
        Assert.Contains("PurgeStaleSynthesizedPortraitEntitiesInNonEncounterState", upperSrc);
        Assert.Contains("R6.StaleCurrentEncounterCtrl", upperSrc);
        Assert.Contains("R2.PostZombieEvict", upperSrc);
        Assert.Contains("MonitorAndHealStuckPendingRemovalOnMain", upperSrc);
        Assert.Contains("MonitorAndHealStuckBoardBusyForMissingCards", upperSrc);
        Assert.Contains("UpperAreaLoadBoardStatePresentationFinalizer", upperSrc);
        Assert.Contains("UpperAreaRevealCarpetFinalizer", upperSrc);
        Assert.Contains("MonitorAndHealStuckOuterEntryLocks", upperSrc);
        Assert.Contains("UpperAreaProcessEncounterStatePostfix", upperSrc);
        Assert.Contains("MonitorAndHealMissingEncounterButtons", upperSrc);
        Assert.Contains("else if (ctrl is SkillController sc)", upperSrc);
        Assert.Contains("GetUpperAreaLockSnapshot", upperSrc);
        Assert.DoesNotContain("p != null && p.InstanceId == card.InstanceId", upperSrc);
        Assert.Contains("PurgePendingRemovalAndDrainStaleNowOrMain", gameSimSrc);
        Assert.Contains("uafPendingRemovalDrained", compatSrc);
        Assert.Contains("uafStaleRemoveExistingEvicted", compatSrc);
        Assert.Contains("uafGhostGuidEncounterCleaned", compatSrc);
        Assert.Contains("uafOuterLockRecovered", compatSrc);
        Assert.Contains("uafEncounterButtonsRecovered", compatSrc);
        Assert.Contains("uafCardPoseHealed", compatSrc);
        Assert.Contains("uafTweenDriftGuarded", compatSrc);

        // R11（#520/#528 缩放悬浮卡死 + #532–#538 触发上下跳永久错位）源头根治与全态自愈契约
        Assert.Contains("UpperAreaTweenAvfxApplyModifierPrefix", upperSrc);
        Assert.Contains("UpperAreaCardHoverMovePrefix", upperSrc);
        Assert.Contains("UpperAreaCardResetPositionPostfix", upperSrc);
        Assert.Contains("UpperAreaItemOnDisablePrefix", upperSrc);
        Assert.Contains("UpperAreaLockModeLockPrefix", upperSrc);
        Assert.Contains("UpperAreaLockModeUnlockPostfix", upperSrc);
        Assert.Contains("MonitorAndHealStuckCardPoseAndZoom", upperSrc);
        Assert.Contains("DOPunchPosition(tr, offset,", upperSrc);

        // R12（实机三槽叠图 / 铜银框错叠 / 立绘与黄皇冠残留）全链路根因修复契约
        Assert.Contains("UpperAreaLookupAddCardControllerPrefix", upperSrc);
        Assert.Contains("TryEvictDisplacedControllerOnAdd", upperSrc);
        Assert.Contains("isSupersededDuplicateCtrl", upperSrc);
        Assert.Contains("R12b.BoardRootOrphanEncounter", upperSrc);
        Assert.Contains("UpperAreaEncounterHideBannerPrefix", upperSrc);
        Assert.Contains("UpperAreaEncounterCleanupPostfix", upperSrc);
        Assert.Contains("UpperAreaEncounterSetupSanitizePrefix", upperSrc);
        Assert.Contains("UpperAreaEncounterLoadDataStaleGuardPostfix", upperSrc);
        Assert.Contains("UpperAreaEncounterCreatePvpSkinPostfix", upperSrc);
        Assert.Contains("UpperAreaEncounterSetupControllerSanitizePrefix", upperSrc);
        Assert.Contains("SanitizeEncounterControllerVisuals", upperSrc);
        Assert.Contains("cardVisTr.IsChildOf(child)", upperSrc);
        Assert.Contains("portraitSr.transform.IsChildOf(child)", upperSrc);
        Assert.Contains("HasSpineAnimatedPortraitComponent(cgo)", upperSrc);
        Assert.Contains("UpperAreaItemVisualsSetTierPrefix", upperSrc);
        Assert.Contains("UpperAreaItemVisualsCleanupPostfix", upperSrc);
        Assert.Contains("UpperAreaSkillSetupSanitizePrefix", upperSrc);
        Assert.Contains("UpperAreaSkillUpdateCardSanitizePostfix", upperSrc);
        Assert.Contains("SweepDuplicatePoolableFramesUnderAnchor", upperSrc);

        // #526 PC 军师野怪胜率徽标与背包提醒模态弹窗防穿透契约
        string advisorHudPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "Modules", "CombatAdvisorHudModule.cs");
        string advisorHudSrc = File.ReadAllText(advisorHudPath);
        Assert.Contains("ReadIsModalOverlayBlockingWorldOverlays", advisorHudSrc);
        Assert.Contains("pm.IsAnyPopupOpen", advisorHudSrc);
        Assert.Contains("bm.DialogOpen || bm.IsRecapViewOpen", advisorHudSrc);

        // B015/B022 按钮可见性属性名回归护栏（BoardButtonsManager 真实属性为 Exit/Reroll，严禁回归成不存在的 ExitButton）
        Assert.DoesNotContain("GetProperty(\"ExitButton\"", pedestalSrc);
        Assert.Contains("IsBoardButtonsManagerBothButtonsActive", pedestalSrc);
        Assert.Contains("_w5SkillRevealCompleteField?.SetValue(sc, true)", wave5Src);

        string inspectorPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "GameInspector.cs");
        Assert.Contains("\"upperAreaLocks\"", File.ReadAllText(inspectorPath));

        // 安卓端同源修复契约校验（若本地双端工作区存在）
        string androidPatchPath = @".-android\native-hook\bazaar_compat_patches.hpp";
        if (File.Exists(androidPatchPath))
        {
            string androidSrc = File.ReadAllText(androidPatchPath);
            Assert.Contains("DrainStaleCardsPendingRemovalAndroid", androidSrc);
            Assert.Contains("SpawnCardsStaleNoSlotDup", androidSrc);
            Assert.Contains("R6.GhostPortraitInNonEncounter", androidSrc);
            Assert.Contains("[UpperAreaRootFix][R9c]", androidSrc);
        }
    }

    [Fact]
    public void CustomZhOverlay_CoversClientWordingDriftAndSteamDbGaps()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string[] overlayPaths =
        {
            Path.Combine(repoRoot, "tools", "data", "custom_zh_overlay.json"),
            Path.Combine(repoRoot, "dist", "data", "translations", "custom_zh_overlay.json"),
        };

        string[] expectedEnglishTexts =
        {
            // 玩家 PC/安卓实机反馈的客户端版本措辞漂移模板（麻醉镖 / 灼烧狂怒 / 舱底蠕虫 / 月光宝珠 / 厨师机）
            "This has +1 Multicast if an enemy has a Friend",
            "When you become Enraged, your items gain {ability.0}",
            "When an enemy uses their fastest item, deal {ability.0} Damage",
            "When one of an enemy's items is Hasted, Slow it {ability.0} second(s)",
            "When you Haste a Food, your items gain {ability.1}% Crit Chance",
            // Steam GameData.db.zip 与深层 Quest Reward 补齐项
            "This gains 3 random Types",
            "Heal {aura.0.mod} for each Tempo you have",
            "Sells Burn items from any Hero",
            "For every {aura.9} times you Crit, Charge an item {ability.0} second(s)",
        };

        using var md5 = System.Security.Cryptography.MD5.Create();
        foreach (string path in overlayPaths)
        {
            Assert.True(File.Exists(path), $"缺少外挂词典文件: {path}");
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var hashes = doc.RootElement.GetProperty("hashOverrides");
            foreach (string en in expectedEnglishTexts)
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(en);
                string key = Convert.ToHexString(md5.ComputeHash(bytes)).ToLowerInvariant();
                Assert.True(
                    hashes.TryGetProperty(key, out var zhVal) && !string.IsNullOrWhiteSpace(zhVal.GetString()),
                    $"外挂词典 {path} 缺少关键补齐译文: {en} (md5={key})");
            }
        }
    }
}
