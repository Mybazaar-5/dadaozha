using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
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
/// 前十天（Day 1~10）原版神庙/远征固定日规则 vs 10 天后（Day 11+）持票次日生效规则全边界行为回归测试：
///   1. Day 1~10 逐日穷举：仅 Day 6（坠毁点）、Day 9（丛林神庙）、Day 10（微缩世界）Hour 1 开放对应唯一入口，
///      其余天数与跨房门票绝不提前触发；
///   2. 核心边界日 Day 9 -> Day 10 -> Day 11：持 2 张神庙票在 Day 9 进庙仅扣 1 张，Day 10 仍在十天内绝不触发神庙，
///      跨入 Day 11（10 天后）后余票立即次日生效且不被前十天访问记录锁死；
///   3. 10 天后（含常规加时赛 Day 11+ 与无尽模式 Day 15+）：多票去重并列自选、进房严格仅扣 1 张对应票、同日防重、
///      无票不刷、白昼打到新票次日 Hour 1 重开；
///   4. 非 Hour 1 永不触发、无票伪造入口必拒。
/// </summary>
public sealed class TempleDayBoundaryTests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        uint day = 1,
        uint hour = 1,
        int seed = 174001,
        CustomRunRuleSet? customRules = null)
    {
        var run = new RunState
        {
            RunId = $"temple_b_{seed}_{Guid.NewGuid():N}"[..24],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            Day = day,
            Hour = hour,
            RngSeed = seed,
            MasterSeed = seed,
            UnlockedSlots = 0x3FF,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
        };
        run.HandGrid.UnlockedMask = 0x3FF;
        run.StashGrid.UnlockedMask = 0x3FF;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 1500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 1500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, Math.Max(1, (int)day));
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 100);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 5);

        var engine = new RunEngine(run, Fx.Pool, Fx.Monsters, Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts, Fx.ArchetypeIndex);
        run.StartSelectionDone = true;
        run.State = ERunState.Choice;
        return (run, engine);
    }

    private static RunState.CardEntry AddTicket(
        RunState run,
        string ticketTemplateId,
        EInventorySection section,
        int slot)
    {
        var coreTpl = Fx.Repo.GetCard(ticketTemplateId);
        Assert.NotNull(coreTpl);
        string instId = $"tkt_{Guid.NewGuid():N}"[..16];
        var core = new CardInstance(coreTpl!, CardTier.Bronze, null, instId);

        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = 0x3FF;
        Assert.True(grid.TryPlaceOrShift(core, slot) || grid.TryAddAuto(core), $"无法放置门票 {ticketTemplateId}");

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(coreTpl!.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(core.EffectiveSize.ToString()),
            Tier = ShopEngine.ParseTier(core.Tier.ToString()),
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)Math.Clamp(core.StartSlot, 0, 9),
        };
        entry.BindAlignedCoreCard(core);
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(ticketTemplateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string encounterTemplateId, string prefix = "exp")
    {
        var tpl = Fx.Pool.Get(encounterTemplateId);
        var coreTpl = Fx.Repo.GetCard(encounterTemplateId);
        string instId = $"{prefix}_{Guid.NewGuid():N}"[..16];
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(encounterTemplateId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Legendary,
            Owner = null,
            IsFreeCandidate = true,
        };
        RunState.PopulateMetaFromTemplate(entry, tpl, coreTpl);
        entry.Attributes[ECardAttributeType.BuyPrice] = 0;
        run.Cards[instId] = entry;
        run.SelectionSet.Add(instId);
        return entry;
    }

    [Fact]
    public void Days1To10_StrictlyFollowVanillaFixedDays_EvenWhenAllThreeTicketsHeld()
    {
        Assert.Equal(10, EncounterStepEngine.VanillaFixedExpeditionMaxDay);

        for (uint day = 1; day <= 10; day++)
        {
            var (run, _) = CreateStartedRun(day: day, hour: 1, seed: 174100 + (int)day);
            AddTicket(run, CardPool.CrashSiteExpeditionTicketId, EInventorySection.Hand, slot: 0);
            AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Hand, slot: 1);
            AddTicket(run, CardPool.TinyWorldExpeditionTicketId, EInventorySection.Stash, slot: 0);

            var plan = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
            var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
            shop.DealHourEncounters(null, run.VisitedDayEncounterIds);

            var offeredExpRooms = run.SelectionSet
                .Select(id => run.Cards[id].TemplateId.ToString())
                .Where(CardPool.IsExpeditionRoomTemplate)
                .ToList();

            string? expectedRoom = day switch
            {
                6u => CardPool.CrashSiteExpeditionRoomId,
                9u => CardPool.JungleExpeditionRoomId,
                10u => CardPool.TinyWorldExpeditionRoomId,
                _ => null,
            };

            if (expectedRoom == null)
            {
                Assert.False(plan.ShouldTrigger, $"前十天非固定日 Day {day} Hour 1 持三票也不得提前触发远征");
                Assert.Empty(plan.CandidateRoomEncounterIds);
                Assert.Empty(offeredExpRooms);
                Assert.Equal(3, run.SelectionSet.Count);
            }
            else
            {
                Assert.True(plan.ShouldTrigger, $"前十天固定日 Day {day} Hour 1 持匹配门票必须触发原版远征");
                Assert.False(plan.RequiresChoice, $"前十天固定日 Day {day} 仅开放当日唯一远征房，不得多选跨房开放");
                Assert.Equal(expectedRoom, plan.DirectRoomEncounterId, StringComparer.OrdinalIgnoreCase);
                Assert.Single(plan.CandidateRoomEncounterIds);
                Assert.Single(offeredExpRooms);
                Assert.Equal(expectedRoom, offeredExpRooms[0], StringComparer.OrdinalIgnoreCase);
                Assert.Equal(4, run.SelectionSet.Count);
            }
        }
    }

    [Theory]
    [InlineData(6u, CardPool.JungleExpeditionTicketId, CardPool.TinyWorldExpeditionTicketId)]
    [InlineData(9u, CardPool.CrashSiteExpeditionTicketId, CardPool.TinyWorldExpeditionTicketId)]
    [InlineData(10u, CardPool.CrashSiteExpeditionTicketId, CardPool.JungleExpeditionTicketId)]
    public void Days6_9_10_HoldingOnlyNonMatchingTickets_NeverTriggersAnyExpedition(
        uint fixedDay,
        string otherTicket1,
        string otherTicket2)
    {
        var (run, _) = CreateStartedRun(day: fixedDay, hour: 1, seed: 174200 + (int)fixedDay);
        AddTicket(run, otherTicket1, EInventorySection.Hand, slot: 0);
        AddTicket(run, otherTicket2, EInventorySection.Stash, slot: 0);

        var plan = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
        Assert.False(plan.ShouldTrigger, $"前十天 Day {fixedDay} 未持有当日对应门票时，持有其他门票不得触发远征");
        Assert.Empty(plan.CandidateRoomEncounterIds);

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.DoesNotContain(
            run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString()),
            CardPool.IsExpeditionRoomTemplate);
    }

    [Fact]
    public void BoundaryDays9To11_TwoTempleTickets_Day9Vanilla_Day10Blocked_Day11PostDay10Unlocked()
    {
        var (run, engine) = CreateStartedRun(day: 9, hour: 1, seed: 174301);
        var ticket1 = AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Hand, slot: 0);
        var ticket2 = AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Stash, slot: 0);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);

        // 1. Day 9 Hour 1（前十天神庙固定日）：开放神庙单入口，点击进入仅消耗 1 张门票（剩 1 张）
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        var day9TempleCard = run.SelectionSet
            .Select(id => run.Cards[id])
            .Single(c => string.Equals(c.TemplateId.ToString(), CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase));
        var enterDay9 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(day9TempleCard.InstanceId) });
        Assert.Null(enterDay9.Error);
        Assert.Equal(CardPool.JungleExpeditionRoomId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);

        int remainingAfterDay9 = EncounterStepEngine.FindHeldExpeditionTickets(run)
            .Count(t => string.Equals(t.TicketTemplateId, CardPool.JungleExpeditionTicketId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, remainingAfterDay9);
        Assert.False(run.Cards.ContainsKey(ticket1.InstanceId));
        Assert.True(run.Cards.ContainsKey(ticket2.InstanceId));
        Assert.Contains(CardPool.JungleExpeditionRoomId, run.VisitedDayEncounterIds);
        Assert.DoesNotContain(CardPool.JungleExpeditionRoomId, run.VisitedSingleSpawnEncounterIds);

        // 同日防重：Day 9 同日绝不再开放神庙
        run.State = ERunState.Choice;
        run.ClearActiveReplacementSet();
        run.CurrentEncounterId = null;
        run.SelectionSet.Clear();
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.DoesNotContain(
            run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString()),
            tid => string.Equals(tid, CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase));

        // 2. Day 10 Hour 1（仍处于前十天 Day <= 10）：手握剩余第 2 张神庙票，但 Day 10 是微缩世界日，绝不可提前触发神庙！
        run.Day = 10;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        run.ClearOfferedDayEncounters();
        run.SelectionSet.Clear();
        var planDay10 = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
        Assert.False(planDay10.ShouldTrigger, "Day 10 仍属于前十天原规则，剩余神庙票不得在 Day 10 触发");
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.DoesNotContain(
            run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString()),
            CardPool.IsExpeditionRoomTemplate);

        // 3. Day 11 Hour 1（刚跨入 10 天后 Day > 10）：剩余第 2 张神庙票立即生效，进入后严格消耗第 2 张（剩 0 张）
        run.Day = 11;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        run.ClearOfferedDayEncounters();
        run.SelectionSet.Clear();
        var planDay11 = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
        Assert.True(planDay11.ShouldTrigger, "进入 10 天后（Day 11 Hour 1），持有的剩余神庙票必须立即生效");
        Assert.False(planDay11.RequiresChoice);
        Assert.Equal(CardPool.JungleExpeditionRoomId, planDay11.DirectRoomEncounterId, StringComparer.OrdinalIgnoreCase);

        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        var day11TempleCard = run.SelectionSet
            .Select(id => run.Cards[id])
            .Single(c => string.Equals(c.TemplateId.ToString(), CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase));
        var enterDay11 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(day11TempleCard.InstanceId) });
        Assert.Null(enterDay11.Error);
        Assert.Equal(CardPool.JungleExpeditionRoomId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(EncounterStepEngine.FindHeldExpeditionTickets(run));
        Assert.Contains(enterDay11.Events, e => e is GameSimEventCardDisposed d && d.InstanceId == ticket2.InstanceId);

        // 4. Day 12 Hour 1（已无票）：不再开放任何远征入口
        run.Day = 12;
        run.Hour = 1;
        run.State = ERunState.Choice;
        run.ClearActiveReplacementSet();
        run.CurrentEncounterId = null;
        run.VisitedDayEncounterIds.Clear();
        run.ClearOfferedDayEncounters();
        run.SelectionSet.Clear();
        Assert.False(EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo).ShouldTrigger);
    }

    [Theory]
    [InlineData(false, 11u)] // 标准模式加时 Day 11+
    [InlineData(true, 15u)]  // 无尽模式高天 Day 15+
    public void PostDay10_MultiTicketChoice_StrictSingleConsume_AndNextDayReentryWithNewTicket(
        bool isEndless,
        uint startDay)
    {
        var rules = new CustomRunRuleSet { IsEndless = isEndless, EndlessMaxDay = 30 };
        var (run, engine) = CreateStartedRun(day: startDay, hour: 1, seed: 174400 + (int)startDay, customRules: rules);

        AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Hand, slot: 0);
        AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Stash, slot: 0);
        AddTicket(run, CardPool.CrashSiteExpeditionTicketId, EInventorySection.Stash, slot: 1);
        AddTicket(run, CardPool.TinyWorldExpeditionTicketId, EInventorySection.Stash, slot: 2);

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, rules, Fx.ArchetypeIndex);

        // 1. 10 天后同时持有 3 种不同门票（共 4 张）-> 去重并列开放全部 3 入口
        var plan1 = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
        Assert.True(plan1.ShouldTrigger);
        Assert.True(plan1.RequiresChoice);
        Assert.Equal(3, plan1.CandidateRoomEncounterIds.Count);
        Assert.Contains(CardPool.JungleExpeditionRoomId, plan1.CandidateRoomEncounterIds);
        Assert.Contains(CardPool.CrashSiteExpeditionRoomId, plan1.CandidateRoomEncounterIds);
        Assert.Contains(CardPool.TinyWorldExpeditionRoomId, plan1.CandidateRoomEncounterIds);

        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.Equal(6, run.SelectionSet.Count); // 常规 3 + 3 远征入口

        // 选进神庙 -> 严格仅扣 1 张神庙票，其余 1 神庙 + 1 坠毁 + 1 微缩完好保留
        var templeCard = run.SelectionSet
            .Select(id => run.Cards[id])
            .Single(c => string.Equals(c.TemplateId.ToString(), CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase));
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(templeCard.InstanceId) }).Error);

        var heldAfterEnter1 = EncounterStepEngine.FindHeldExpeditionTickets(run);
        Assert.Equal(1, heldAfterEnter1.Count(t => string.Equals(t.RoomEncounterId, CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, heldAfterEnter1.Count(t => string.Equals(t.RoomEncounterId, CardPool.CrashSiteExpeditionRoomId, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, heldAfterEnter1.Count(t => string.Equals(t.RoomEncounterId, CardPool.TinyWorldExpeditionRoomId, StringComparison.OrdinalIgnoreCase)));

        // 2. 次日 Hour 1（startDay + 1）：凭第 2 张神庙票仍可再进神庙，消耗完神庙票后仅剩坠毁+微缩
        run.Day = startDay + 1;
        run.Hour = 1;
        run.State = ERunState.Choice;
        run.ClearActiveReplacementSet();
        run.CurrentEncounterId = null;
        run.VisitedDayEncounterIds.Clear();
        run.ClearOfferedDayEncounters();
        run.SelectionSet.Clear();

        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        var templeCardDay2 = run.SelectionSet
            .Select(id => run.Cards[id])
            .Single(c => string.Equals(c.TemplateId.ToString(), CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase));
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(templeCardDay2.InstanceId) }).Error);

        Assert.Equal(0, EncounterStepEngine.FindHeldExpeditionTickets(run)
            .Count(t => string.Equals(t.RoomEncounterId, CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase)));

        // 3. 在 startDay + 2 白昼 Hour 2 新获 1 张神庙票 -> 当天 Hour 2 不触发，次日 startDay + 3 Hour 1 重新触发神庙入口
        run.Day = startDay + 2;
        run.Hour = 2;
        run.State = ERunState.Choice;
        run.ClearActiveReplacementSet();
        run.CurrentEncounterId = null;
        run.VisitedDayEncounterIds.Clear();
        AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Hand, slot: 3);
        Assert.False(EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo).ShouldTrigger);

        run.Day = startDay + 3;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        var planReentry = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
        Assert.True(planReentry.ShouldTrigger);
        Assert.Contains(CardPool.JungleExpeditionRoomId, planReentry.CandidateRoomEncounterIds);
    }

    [Theory]
    [InlineData(6u, 2u)]
    [InlineData(9u, 4u)]
    [InlineData(10u, 5u)]
    [InlineData(11u, 2u)]
    [InlineData(15u, 4u)]
    public void NonHour1_NeverTriggersExpeditionEntrance_BeforeOrAfterDay10(uint day, uint hour)
    {
        var (run, _) = CreateStartedRun(day: day, hour: hour, seed: 174500 + (int)(day * 10 + hour));
        AddTicket(run, CardPool.CrashSiteExpeditionTicketId, EInventorySection.Hand, slot: 0);
        AddTicket(run, CardPool.JungleExpeditionTicketId, EInventorySection.Hand, slot: 1);
        AddTicket(run, CardPool.TinyWorldExpeditionTicketId, EInventorySection.Stash, slot: 0);

        var plan = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Fx.Pool, Fx.Repo);
        Assert.False(plan.ShouldTrigger, $"非 Hour 1（Day {day} Hour {hour}）绝不可触发探险入口");

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.DoesNotContain(
            run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString()),
            CardPool.IsExpeditionRoomTemplate);
    }

    [Theory]
    [InlineData(9u, CardPool.JungleExpeditionRoomId)]
    [InlineData(11u, CardPool.JungleExpeditionRoomId)]
    [InlineData(11u, CardPool.CrashSiteExpeditionRoomId)]
    [InlineData(11u, CardPool.TinyWorldExpeditionRoomId)]
    public void TicketlessForgedExpeditionCommand_AlwaysRejected(uint day, string roomId)
    {
        var (run, engine) = CreateStartedRun(day: day, hour: 1, seed: 174600 + (int)day);
        var forged = InjectChoiceEncounter(run, roomId, prefix: "exp");
        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(forged.InstanceId) });
        Assert.NotNull(res.Error);
        Assert.NotEqual(roomId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);
    }
}
