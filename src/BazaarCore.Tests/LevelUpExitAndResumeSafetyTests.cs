using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Bug 9 服务端链路核验与回归测试：
/// 验证「退出事件拿 +1 XP 恰好触发升级（含截图实机场景 Vanessa Day 8 Lv8→Lv9 及 Lv2~15 全等级）→
/// 快照序列化 → 小退重连恢复（BuildResumeStateSyncSnapshot + BuildResumeEvents）→ 重连后选升级选项」全链路不变量。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class LevelUpExitAndResumeSafetyTests
{
    private static (RunState Run, RunEngine Engine)
        CreateRunAtEventBeforeLevelUp(EHero hero, uint day, uint hour, int currentLevel, int seed)
    {
        var shared = SharedGameDataFixture.Shared;
        int expPerLvl = Math.Max(1, shared.Mode.ExperiencePerLevel);
        var run = new RunState
        {
            RunId = "bug9_lvl_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Encounter,
            UnlockedSlots = 0x3FF, // 满 10 格手牌位（对应 Day 8 实机）
            CustomRules = new CustomRunRuleSet().CloneNormalized(),
            RngSeed = seed,
            StartSelectionDone = true,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, currentLevel);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, expPerLvl - 1);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 50);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2713);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2713);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);

        // 放一件手牌物品和一件背包物品，验证重连时 Hand + Stash 均完整下发
        var sampleItems = shared.Pool.ShopItems(hero.ToString(), includeCommon: false)
            .Where(t => string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(t.Id, out _))
            .Take(2)
            .ToList();
        Assert.Equal(2, sampleItems.Count);
        var handCore = new CardInstance(shared.Repo.GetCard(sampleItems[0].Id)!, CardTier.Silver, null, "itm_hand_0");
        var handEntry = new RunState.CardEntry
        {
            InstanceId = handCore.InstanceId,
            TemplateId = Guid.Parse(sampleItems[0].Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = handCore,
        };
        var stashCore = new CardInstance(shared.Repo.GetCard(sampleItems[1].Id)!, CardTier.Silver, null, "itm_stash_0");
        var stashEntry = new RunState.CardEntry
        {
            InstanceId = stashCore.InstanceId,
            TemplateId = Guid.Parse(sampleItems[1].Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Stash,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = stashCore,
        };
        run.Cards[handEntry.InstanceId] = handEntry;
        run.Cards[stashEntry.InstanceId] = stashEntry;

        // 置入一个常规可退出 EventEncounter，携带 PendingEncounterExitXp = 1
        var merchantOrEvent = shared.Pool.Encounters(hero.ToString(), "EventEncounter")
            .First(t => Guid.TryParse(t.Id, out _) && shared.Repo.GetCard(t.Id)?.ShouldProgressHour != false);
        run.CurrentEncounterId = merchantOrEvent.Id;
        run.PendingEncounterExitXp = 1;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = true,
            SelectionIsFree = false,
            CanExit = true,
        };

        var engine = new RunEngine(
            run,
            shared.Pool,
            shared.CreateMonstersCopy(),
            shared.LevelUps,
            shared.Mode,
            shared.Repo,
            new PvpGhostPool(),
            archetypeIndex: shared.ArchetypeIndex);
        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(engine, true);

        return (run, engine);
    }

    [Fact]
    public void ExitEncounter_With1XpLevelUpToLv9_AndResume_PreservesValidLevelUpSelectionAndHandStash()
    {
        var shared = SharedGameDataFixture.Shared;
        var (run, engine) =
            CreateRunAtEventBeforeLevelUp(EHero.Vanessa, day: 8, hour: 2, currentLevel: 8, seed: 20261209);

        // 1. 退出事件 → 触发 +1 XP 升至 Lv9 并进入 ERunState.LevelUp
        var exitOutcome = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOutcome.Error);
        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.Equal(9, run.PlayerAttributes[EPlayerAttributeType.Level]);
        Assert.Equal(0, run.PlayerAttributes[EPlayerAttributeType.Experience]);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        Assert.NotEmpty(run.SelectionSet);
        Assert.Contains(exitOutcome.Events, e => e is GameSimEventPlayerExperienceGained xp && xp.Amount == 1);
        Assert.Contains(exitOutcome.Events, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.LevelUp && st.CurrentEncounterId == null);
        Assert.Equal(run.SelectionSet.Count, exitOutcome.Events.OfType<GameSimEventCardDealt>().Count());

        // 2. 模拟「小退重连」：完整序列化 → 反序列化 → 重建 RunEngine → 构造 Resume StateSync + Resume Events
        string serialized = RunSnapshotSerializer.Serialize(run, startSelectionDone: engine.StartSelectionDone);
        Assert.True(RunSnapshotSerializer.TryDeserialize(serialized, shared.Repo, out var restored, out var dto));
        Assert.NotNull(restored);
        Assert.True(dto!.StartSelectionDone);

        var resumedEngine = new RunEngine(
            restored!,
            shared.Pool,
            shared.CreateMonstersCopy(),
            shared.LevelUps,
            shared.Mode,
            shared.Repo,
            new PvpGhostPool(),
            archetypeIndex: shared.ArchetypeIndex);
        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(resumedEngine, dto.StartSelectionDone);

        Assert.Equal(ERunState.LevelUp, restored!.State);
        Assert.Null(restored.CurrentEncounterId);
        Assert.Null(restored.ActiveEncounterCardInstanceId);
        Assert.Equal(run.SelectionSet.Count, restored.SelectionSet.Count);

        var syncSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(restored);
        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(restored, stateSyncAlreadyCarriesBoard: true);

        Assert.NotNull(syncSnap.CurrentState);
        Assert.Equal(ERunState.LevelUp, syncSnap.CurrentState!.StateName);
        Assert.Null(syncSnap.CurrentState.CurrentEncounterId);
        Assert.Equal(restored.SelectionSet.Count, syncSnap.CurrentState.SelectionSet!.Count);

        // 确认 Hand 与 Stash 物品全部在 Resume CardSpawned 中下发
        var spawnedIds = resumeEvents.OfType<GameSimEventCardSpawned>().Select(e => e.InstanceId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("itm_hand_0", spawnedIds);
        Assert.Contains("itm_stash_0", spawnedIds);

        // 确认全部升级选项卡均在 Resume CardDealt 中下发，且与 SelectionSet 严格一致
        var dealtIds = resumeEvents.OfType<GameSimEventCardDealt>().Select(e => e.InstanceId).ToList();
        Assert.Equal(restored.SelectionSet, dealtIds);
        Assert.All(dealtIds, id => Assert.Contains(syncSnap.Cards, c => c.InstanceId == id && c.Owner == null));

        // 确认 StateTransitioned(LevelUp, null) 位于恢复事件流中且 CurrentEncounterId 为 null
        var resumeTransition = Assert.Single(resumeEvents.OfType<GameSimEventStateTransitioned>());
        Assert.Equal(ERunState.LevelUp, resumeTransition.ToState);
        Assert.Null(resumeTransition.CurrentEncounterId);

        // 3. 重连后点击任意升级选项应能正常推进，不会卡死
        string pickId = restored.SelectionSet[0];
        var pickCard = restored.Cards[pickId];
        INetCommand pickCmd = pickCard.Type switch
        {
            ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(pickId) },
            ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(pickId) },
            _ => new SelectEncounterCommand { InstanceId = new InstanceId(pickId) },
        };
        var pickOutcome = resumedEngine.Handle(pickCmd);
        Assert.Null(pickOutcome.Error);
        Assert.NotEqual(ERunState.LevelUp, restored.State);
    }

    [Fact]
    public void ExitEncounter_With1XpLevelUp_AllLevels2To15_SurviveResumeWithNonEmptyOptions()
    {
        var shared = SharedGameDataFixture.Shared;
        for (int targetLevel = 2; targetLevel <= 15; targetLevel++)
        {
            var (run, engine) =
                CreateRunAtEventBeforeLevelUp(EHero.Vanessa, day: (uint)Math.Max(1, targetLevel - 1), hour: 2, currentLevel: targetLevel - 1, seed: 9000 + targetLevel);

            var exitOutcome = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitOutcome.Error);
            Assert.Equal(ERunState.LevelUp, run.State);
            Assert.Equal(targetLevel, run.PlayerAttributes[EPlayerAttributeType.Level]);
            Assert.NotEmpty(run.SelectionSet);

            string serialized = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
            Assert.True(RunSnapshotSerializer.TryDeserialize(serialized, shared.Repo, out var restored, out _));
            var resumedEngine = new RunEngine(
                restored!,
                shared.Pool,
                shared.CreateMonstersCopy(),
                shared.LevelUps,
                shared.Mode,
                shared.Repo,
                new PvpGhostPool(),
                archetypeIndex: shared.ArchetypeIndex);
            typeof(RunEngine)
                .GetProperty(nameof(RunEngine.StartSelectionDone))!
                .SetValue(resumedEngine, true);

            Assert.Equal(ERunState.LevelUp, restored!.State);
            Assert.NotEmpty(restored.SelectionSet);
            var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(restored, stateSyncAlreadyCarriesBoard: true);
            Assert.Equal(restored.SelectionSet.Count, resumeEvents.OfType<GameSimEventCardDealt>().Count());
        }
    }
}
