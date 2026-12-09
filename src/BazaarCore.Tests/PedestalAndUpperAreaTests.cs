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
}
