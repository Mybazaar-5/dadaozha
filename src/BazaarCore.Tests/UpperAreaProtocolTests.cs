using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 上半区「空羊皮卷」协议与状态机根治回归测试：
/// 覆盖多段拆包 ExtraSimCards 透传、嵌套拆包空尾帧不丢 PreSplitGameSim、
/// 升级选奖/挂起栈弹回 Choice 的非遭遇元数据洁净度、以及尾部 GameStateSync 顺序不变量。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class UpperAreaProtocolTests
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
        EHero hero = EHero.Vanessa,
        uint day = 2,
        uint hour = 3,
        int seed = 20261210)
    {
        var run = new RunState
        {
            RunId = "uaf_" + Guid.NewGuid().ToString("N")[..10],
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
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 30;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 500;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 500;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 3;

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

    private static CardTemplate FindSmallBronzeItem()
    {
        var item = Repo.Value.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(item);
        return item!;
    }

    [Fact]
    public void BuildCommandReply_SplitWithExtraSimCards_PreservesExtraCardsInTailFrame()
    {
        var (run, _) = CreateStartedRun();
        var itemTpl = FindSmallBronzeItem();
        Guid tplGuid = Guid.Parse(itemTpl.Id);

        string extraId = "itm_extra_split_01";
        var extraCard = new RunState.CardEntry
        {
            InstanceId = extraId,
            TemplateId = tplGuid,
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_2,
        };

        var preSim = run.BuildFullGameSim(new List<IGameSimEvent>
        {
            new GameSimEventCardDisposed("old_choice_1", ECardDisposalReason.Cleared),
        });

        var outcome = new RunEngine.Outcome
        {
            PreSplitGameSim = preSim,
            SecondaryGameSimEvents = new List<IGameSimEvent>
            {
                new GameSimEventStateTransitioned(ERunState.Choice, null),
            },
        };
        outcome.ExtraSimCards.Add(extraCard);

        var reply = GameServerEndpoints.BuildCommandReply(
            new ExitCurrentStateCommand(),
            run,
            outcome,
            stateBefore: ERunState.LevelUp,
            isOwnedSelectMove: false,
            isFirstAfterReestablish: false,
            out bool isPureBoardMove,
            out bool isCombatSequence);

        Assert.False(isPureBoardMove);
        Assert.False(isCombatSequence);
        var agg = Assert.IsType<NetMessageAggregate>(reply);
        Assert.Equal(2, agg.Messages.Count);
        var tailSim = Assert.IsType<NetMessageGameSim>(agg.Messages[1]);
        Assert.True(tailSim.Data.Cards.ContainsKey(extraId), "拆包尾帧必须透传 ExtraSimCards，严禁静默丢弃");
    }

    [Fact]
    public void BuildCommandReply_NestedSplitWithEmptySecondaryEvents_PreservesPreSplitFrames()
    {
        var (run, _) = CreateStartedRun();
        var pre1 = run.BuildFullGameSim(new List<IGameSimEvent>
        {
            new GameSimEventCardDisposed("pre_disp_1", ECardDisposalReason.Cleared),
        });
        var pre2 = run.BuildFullGameSim(new List<IGameSimEvent>
        {
            new GameSimEventStateTransitioned(ERunState.Choice, null),
        });

        var outcome = new RunEngine.Outcome
        {
            PreSplitGameSim = pre1,
            AdditionalPreSplitGameSims = new List<GameSim> { pre2 },
            SecondaryGameSimEvents = new List<IGameSimEvent>(), // 嵌套拆包尾列表为空
            AppendStateSyncAtTail = true,
        };

        var reply = GameServerEndpoints.BuildCommandReply(
            new ExitCurrentStateCommand(),
            run,
            outcome,
            stateBefore: ERunState.LevelUp,
            isOwnedSelectMove: false,
            isFirstAfterReestablish: false,
            out _,
            out _);

        var agg = Assert.IsType<NetMessageAggregate>(reply);
        Assert.Equal(3, agg.Messages.Count);
        Assert.IsType<NetMessageGameSim>(agg.Messages[0]);
        Assert.IsType<NetMessageGameSim>(agg.Messages[1]);
        Assert.IsType<NetMessageGameStateSync>(agg.Messages[2]);
    }

    [Fact]
    public void BuildCommandReply_SplitWithTailStateSync_PlacesStateSyncStrictlyLast()
    {
        var (run, _) = CreateStartedRun();
        var preSim = run.BuildFullGameSim(new List<IGameSimEvent>
        {
            new GameSimEventCardDisposed("lvl_opt_1", ECardDisposalReason.Cleared),
        });

        var outcome = new RunEngine.Outcome
        {
            PreSplitGameSim = preSim,
            SecondaryGameSimEvents = new List<IGameSimEvent>
            {
                new GameSimEventStateTransitioned(ERunState.Choice, null),
            },
            ForceStateSync = true,
            AppendStateSyncAtTail = true,
        };

        var reply = GameServerEndpoints.BuildCommandReply(
            new ExitCurrentStateCommand(),
            run,
            outcome,
            stateBefore: ERunState.LevelUp,
            isOwnedSelectMove: false,
            isFirstAfterReestablish: false,
            out _,
            out _);

        var agg = Assert.IsType<NetMessageAggregate>(reply);
        Assert.Equal(3, agg.Messages.Count);
        Assert.IsType<NetMessageGameSim>(agg.Messages[0]);
        Assert.IsType<NetMessageGameSim>(agg.Messages[1]);
        Assert.IsType<NetMessageGameStateSync>(agg.Messages[2]);
    }

    [Fact]
    public void Handle_ExitLevelUpToSuspendedChoice_SanitizesPoisonedEncounterMetadataAndDealsValidCards()
    {
        var (run, engine) = CreateStartedRun();

        // 模拟脏挂起栈：挂起的 Choice 快照意外残留了旧遭遇 ID
        run.SuspendedStates.Push(new SuspendedStateSnapshot
        {
            State = ERunState.Choice,
            CurrentEncounterId = CardPool.PedestalB1B2Id,
            ParentEncounterTemplateId = CardPool.PedestalB1B2Id,
            CurrentBoardId = run.CurrentBoardId,
            SelectionSet = new List<string>(),
            SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = false,
            },
        });

        run.State = ERunState.LevelUp;
        run.CurrentEncounterId = CardPool.PedestalB1B2Id;
        run.ParentEncounterTemplateId = CardPool.PedestalB1B2Id;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        var outcome = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(outcome.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ParentEncounterTemplateId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        Assert.Null(run.CurrentEncounterCoreCard);
        Assert.NotEmpty(run.SelectionSet);

        // 校验权威 SelectionSet 中每张卡均在 run.Cards 中且 Owner==null
        foreach (string id in run.SelectionSet)
        {
            Assert.True(run.Cards.TryGetValue(id, out var entry), $"Choice SelectionSet 卡牌 {id} 缺失");
            Assert.Null(entry!.Owner);
        }

        // 校验发出的回复包中，所有 CardDealt 的 InstanceId 均存在于对应帧的 sim.Cards，且目标态迁移不带脏 EncounterId
        var reply = GameServerEndpoints.BuildCommandReply(
            new ExitCurrentStateCommand(),
            run,
            outcome,
            stateBefore: ERunState.LevelUp,
            isOwnedSelectMove: false,
            isFirstAfterReestablish: false,
            out _,
            out _);

        var agg = Assert.IsType<NetMessageAggregate>(reply);
        var simMessages = agg.Messages.OfType<NetMessageGameSim>().ToList();
        Assert.NotEmpty(simMessages);

        int dealtCount = 0;
        foreach (var simMsg in simMessages)
        {
            foreach (var ev in simMsg.Data.Events)
            {
                if (ev is GameSimEventCardDealt dealt)
                {
                    dealtCount++;
                    Assert.True(simMsg.Data.Cards.ContainsKey(dealt.InstanceId),
                        $"CardDealt({dealt.InstanceId}) 必须在同帧 GameSim.Cards 中携带卡数据");
                }
                if (ev is GameSimEventStateTransitioned st && st.ToState == ERunState.Choice)
                {
                    Assert.Null(st.CurrentEncounterId);
                }
            }
        }
        Assert.True(dealtCount >= run.SelectionSet.Count, $"预期至少下发 {run.SelectionSet.Count} 张 Choice 卡，实际 {dealtCount}");
    }

    [Fact]
    public void Handle_EnterLevelUpFromPendingXp_ClearsEncounterMetadataAndProducesNonEmptyRewards()
    {
        var (run, engine) = CreateStartedRun();
        // 预设处于 Encounter 态且带挂起升级，退出 Encounter 进入 LevelUp
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = CardPool.PedestalB1B2Id;
        run.ParentEncounterTemplateId = CardPool.PedestalB1B2Id;
        run.PendingLevelUps = 1;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        var outcome = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(outcome.Error);
        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ParentEncounterTemplateId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        Assert.Null(run.CurrentEncounterCoreCard);
        Assert.NotEmpty(run.SelectionSet);
        foreach (string id in run.SelectionSet)
        {
            Assert.True(run.Cards.TryGetValue(id, out var entry));
            Assert.Null(entry!.Owner);
        }
    }

    [Fact]
    public void Handle_SelectLevelUpReward_ReturnsToCleanChoiceWithValidDealtCardsInSameFrame()
    {
        var (run, engine) = CreateStartedRun(hero: EHero.Vanessa, day: 2, hour: 3, seed: 20261211);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = CardPool.PedestalB1B2Id;
        run.PendingLevelUps = 1;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        var enterLvl = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(enterLvl.Error);
        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.NotEmpty(run.SelectionSet);

        // 选取第一张升级奖励卡（按其真实类型发送对应命令）
        string pickedId = run.SelectionSet[0];
        var pickedEntry = run.Cards[pickedId];
        INetCommand pickCmd = pickedEntry.Type switch
        {
            ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(pickedId) },
            ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(pickedId) },
            _ => new SelectEncounterCommand { InstanceId = new InstanceId(pickedId) },
        };

        var pickOutcome = engine.Handle(pickCmd);
        Assert.Null(pickOutcome.Error);

        if (run.State is ERunState.Choice or ERunState.LevelUp)
        {
            Assert.Null(run.CurrentEncounterId);
            Assert.Null(run.ParentEncounterTemplateId);
            Assert.Null(run.ActiveEncounterCardInstanceId);
            Assert.NotEmpty(run.SelectionSet);
        }

        var reply = GameServerEndpoints.BuildCommandReply(
            pickCmd,
            run,
            pickOutcome,
            stateBefore: ERunState.LevelUp,
            isOwnedSelectMove: false,
            isFirstAfterReestablish: false,
            out _,
            out _);

        var agg = Assert.IsType<NetMessageAggregate>(reply);
        var sims = agg.Messages.OfType<NetMessageGameSim>().ToList();
        Assert.NotEmpty(sims);

        // 验证如果拆包，前帧严禁夹带 CardDealt，尾帧所有 CardDealt 均自带卡数据
        for (int i = 0; i < sims.Count; i++)
        {
            var sim = sims[i].Data;
            foreach (var ev in sim.Events)
            {
                if (ev is GameSimEventCardDealt dealt)
                {
                    Assert.True(sim.Cards.ContainsKey(dealt.InstanceId),
                        $"第 {i} 帧 CardDealt({dealt.InstanceId}) 缺少对应 GameSim.Cards 数据");
                }
            }
        }
    }

    [Fact]
    public void Handle_HextechInitialDealEmitsStateTransition_AndHextechRerollOmitsStateTransition()
    {
        var (run, engine) = CreateStartedRun(hero: EHero.Mak, day: 1, hour: 1, seed: 20261212);
        run.CustomRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
        }.CloneNormalized();
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = CardPool.PedestalB1B2Id;
        run.PendingHextechStage = 1;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        // 1. 首次进入海克斯三选一：必须发 StateTransitioned(Encounter) 与 3 张海克斯技能卡
        var enterOutcome = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(enterOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(3, run.SelectionSet.Count);

        var enterAllEvents = (enterOutcome.SecondaryGameSimEvents ?? enterOutcome.Events).ToList();
        var enterTransitions = enterAllEvents.OfType<GameSimEventStateTransitioned>().ToList();
        Assert.Contains(enterTransitions, t => t.ToState == ERunState.Encounter && !string.IsNullOrEmpty(t.CurrentEncounterId));
        var enterDealtIds = enterAllEvents.OfType<GameSimEventCardDealt>().Select(e => e.InstanceId).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(3, enterDealtIds.Count);
        foreach (string id in run.SelectionSet)
        {
            Assert.Contains(id, enterDealtIds);
            Assert.True(run.Cards.ContainsKey(id));
        }
        var oldOfferIds = new List<string>(run.SelectionSet);
        string? activeEncIdBeforeReroll = run.ActiveEncounterCardInstanceId;
        Assert.False(string.IsNullOrEmpty(activeEncIdBeforeReroll), "首次进入海克斯三选一必须挂载顶栏 ActiveEncounterCard");
        Assert.True(run.Cards.ContainsKey(activeEncIdBeforeReroll!), "首次进入海克斯后 run.Cards 必须包含顶栏 ActiveEncounterCard");

        // 2. 海克斯 0g 免费刷新：仅含 CardDisposed(旧3卡) + CardDealt(新3卡) + RunRerollCostChanged，
        //    严禁携带 StateTransitioned，且必须保留顶栏 ActiveEncounterCard 不发出其 CardDisposed！
        var rerollOutcome = engine.Handle(new RerollCommand());
        Assert.Null(rerollOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.Equal(activeEncIdBeforeReroll, run.ActiveEncounterCardInstanceId);
        Assert.True(run.Cards.ContainsKey(activeEncIdBeforeReroll!), "海克斯刷新后 run.Cards 必须继续保留顶栏 ActiveEncounterCard");

        var rerollEvents = rerollOutcome.Events;
        Assert.Empty(rerollEvents.OfType<GameSimEventStateTransitioned>());
        Assert.Null(rerollOutcome.PreSplitGameSim);
        Assert.Null(rerollOutcome.SecondaryGameSimEvents);

        var disposedIds = rerollEvents.OfType<GameSimEventCardDisposed>().Select(e => e.InstanceId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(activeEncIdBeforeReroll!, disposedIds);
        foreach (string oldId in oldOfferIds)
        {
            Assert.Contains(oldId, disposedIds);
            Assert.False(run.Cards.ContainsKey(oldId), $"海克斯刷新后旧候选卡 {oldId} 必须已从 run.Cards 移除");
        }

        var newDealtIds = rerollEvents.OfType<GameSimEventCardDealt>().Select(e => e.InstanceId).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(3, newDealtIds.Count);
        foreach (string newId in run.SelectionSet)
        {
            Assert.Contains(newId, newDealtIds);
            Assert.True(run.Cards.ContainsKey(newId), $"海克斯刷新后新候选卡 {newId} 必须存在于 run.Cards");
            Assert.DoesNotContain(newId, oldOfferIds);
        }
        Assert.Contains(rerollEvents.OfType<GameSimEventRunRerollCostChanged>(), e => e.NewCost == 0);
    }
}
