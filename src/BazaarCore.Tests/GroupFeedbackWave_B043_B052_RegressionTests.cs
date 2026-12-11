using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.TempoNet.Enums;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarServer.Accounts;
using BazaarServer.Storage;
using Microsoft.Data.Sqlite;

namespace BazaarCore.Tests;

[Collection("ShopEngineStaticState")]
public sealed class GroupFeedbackWave_B043_B052_RegressionTests
{
    private static TestInfrastructure.SharedGameDataFixture.SharedGameDataSnapshot Shared => TestInfrastructure.SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero = EHero.Vanessa,
        uint day = 4,
        uint hour = 1,
        int gold = 100,
        int seed = 88401,
        CustomRunRuleSet? rules = null)
    {
        var run = new RunState
        {
            RunId = "grp_fb_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            RngSeed = seed,
            CustomRules = rules,
        };
        run.PlayerAttributes[EPlayerAttributeType.Gold] = gold;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 600;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 600;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 6;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;

        var shop = new ShopEngine(run, Shared.Pool, Shared.Repo, rules);
        shop.DealHourEncounters();

        var engine = new RunEngine(
            run,
            Shared.Pool,
            Shared.CreateMonstersCopy(),
            Shared.LevelUps,
            Shared.Mode,
            Shared.Repo,
            new PvpGhostPool());
        return (run, engine);
    }

    private static RunState.CardEntry AcquireFreeItemViaEngine(
        RunState run,
        RunEngine engine,
        string templateId,
        CardTier tier)
    {
        var prevState = run.State;
        var prevEnc = run.CurrentEncounterId;
        var savedSelection = run.SelectionSet.ToList();

        var tpl = Shared.Repo.GetCard(templateId)!;
        var core = new CardInstance(tpl, tier);
        var shop = new ShopEngine(run, Shared.Pool, Shared.Repo);
        var entry = shop.CreateEntryFromCoreInstance(core, isFree: true);
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(entry.InstanceId);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "b84f1f89-67c3-438e-9b56-48120c317865";

        var res = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(entry.InstanceId) });
        Assert.Null(res.Error);

        run.State = prevState;
        run.CurrentEncounterId = prevEnc;
        run.SelectionSet.Clear();
        run.SelectionSet.AddRange(savedSelection);
        return run.Cards[entry.InstanceId];
    }

    [Fact]
    public void B046_MerchantDiscount25Percent_AwayFromZeroRounding_MoneyTreeBronze6Becomes5()
    {
        Assert.Equal(5, ShopEngine.ComputeDiscountedBuyPrice(6, 25));
        Assert.Equal(2, ShopEngine.ComputeDiscountedBuyPrice(2, 25));
        Assert.Equal(2, ShopEngine.ComputeDiscountedBuyPrice(3, 25));

        var moneyTreeTpl = Shared.Repo.GetCard("49895243-8b5d-407f-9c8c-efdd05b3a34a")!;
        var core = new CardInstance(moneyTreeTpl, CardTier.Bronze);
        var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 3, hour: 1);
        var shop = new ShopEngine(run, Shared.Pool, Shared.Repo);
        var entry = shop.CreateEntryFromCoreInstance(core, isFree: false);
        Assert.Equal(6, entry.Attributes[ECardAttributeType.BuyPrice]);

        var disc = shop.ApplyMerchantItemDiscount(entry, ShopEngine.MerchantItemDiscountPercent);
        Assert.NotNull(disc);
        Assert.Equal(6, disc!.BasePrice);
        Assert.Equal(5, disc.DiscountedPrice);
        Assert.Equal(5, entry.Attributes[ECardAttributeType.BuyPrice]);
        Assert.Equal(5, RunState.ComputeCardBuyPrice(entry, core, Shared.Repo.GameMode.StandardPrices));
    }

    [Fact]
    public void B049_TravelAgent_DealsBothSteps_AndNeverSpawnsOnceAllTicketsExpiredAtDay10Plus()
    {
        Assert.True(CardPool.HasAnyUnexpiredExpeditionTicket(9, 5));
        Assert.True(CardPool.HasAnyUnexpiredExpeditionTicket(10, 0));
        Assert.False(CardPool.HasAnyUnexpiredExpeditionTicket(10, 1));
        Assert.False(CardPool.HasAnyUnexpiredExpeditionTicket(12, 2));

        var (run4, eng4) = CreateRun(hero: EHero.Vanessa, day: 4, hour: 2, gold: 80, seed: 88409);
        var shop4 = new ShopEngine(run4, Shared.Pool, Shared.Repo);
        shop4.DealEncounterShelf(CardPool.TravelAgentEncounterId, isReroll: false);
        run4.State = ERunState.Encounter;
        run4.CurrentEncounterId = CardPool.TravelAgentEncounterId;

        var stepTemplateIds = run4.SelectionSet
            .Select(id => run4.Cards[id].TemplateId.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(CardPool.TravelAgentSurpriseMeStepId, stepTemplateIds);
        Assert.Contains(CardPool.TravelAgentBrowseAllStepId, stepTemplateIds);

        var browseStep = run4.SelectionSet
            .Select(id => run4.Cards[id])
            .First(c => string.Equals(c.TemplateId.ToString(), CardPool.TravelAgentBrowseAllStepId, StringComparison.OrdinalIgnoreCase));
        Assert.Null(eng4.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(browseStep.InstanceId) }).Error);

        var dealtTickets = run4.SelectionSet
            .Select(id => run4.Cards[id].TemplateId.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(CardPool.CrashSiteExpeditionTicketId, dealtTickets);
        Assert.Contains(CardPool.JungleExpeditionTicketId, dealtTickets);
        Assert.Contains(CardPool.TinyWorldExpeditionTicketId, dealtTickets);

        var boostedRules = new CustomRunRuleSet();
        var prop = typeof(CustomRunRuleSet).GetProperty("EventExpeditionAgent");
        if (prop != null)
        {
            var targetType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            prop.SetValue(boostedRules, Convert.ChangeType(8.0, targetType));
        }

        foreach (uint expiredDay in new uint[] { 10, 12 })
        {
            var (expiredRun, _) = CreateRun(hero: EHero.Vanessa, day: expiredDay, hour: 2, seed: 88500 + (int)expiredDay, rules: boostedRules);
            var expiredShop = new ShopEngine(expiredRun, Shared.Pool, Shared.Repo, boostedRules);
            for (int i = 0; i < 250; i++)
            {
                expiredRun.VisitedDayEncounterIds.Clear();
                expiredRun.VisitedSingleSpawnEncounterIds.Clear();
                expiredShop.DealHourEncounters();
                Assert.DoesNotContain(
                    expiredRun.SelectionSet,
                    id => string.Equals(expiredRun.Cards[id].TemplateId.ToString(), CardPool.TravelAgentEncounterId, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void B044_And_B050_EnchantmentFirewallBlocksIllegalShinyOnPitchfork_AndPostCombatRevertForcesWireEnchantmentRestore()
    {
        var (run, engine) = CreateRun(day: 5, hour: 1);
        var ownedPf = AcquireFreeItemViaEngine(run, engine, "ce0ee6fc-ff37-488c-95e1-f975339dec75", CardTier.Silver);

        // B050: Pitchfork 模板不支持 Shiny，必须被源头拦截
        ownedPf.CoreCard!.ApplyEnchantment("Shiny", DurationTarget.Permanent);
        run.SyncEntryFromCoreCardAndDiff(ownedPf, Shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        Assert.True(ownedPf.Enchantment == null || ownedPf.Enchantment.ToString() == "None");

        // B044: 原有永久附魔 Deadly，战中临时获 Shielded 附魔后退场，必须清空 LastEmittedWireState.Enchantment 以显式下发 Deadly
        ownedPf.CoreCard.ApplyEnchantment("Deadly", DurationTarget.Permanent);
        run.SyncEntryFromCoreCardAndDiff(ownedPf, Shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        Assert.Equal("Deadly", ownedPf.Enchantment?.ToString());
        _ = run.BuildFullGameSim(new List<IGameSimEvent>());
        Assert.NotNull(ownedPf.LastEmittedWireState);
        Assert.NotNull(ownedPf.LastEmittedWireState!.Enchantment);

        var despawnEvents = new List<IGameSimEvent>();
        var dirtyIds = new HashSet<string>(StringComparer.Ordinal);
        engine.EmitPostCombatTemporaryEnchantmentRevertsWithOwner(
            new[] { new BazaarCore.Combat.CombatTemporaryEnchantmentRecord { CardInstanceId = ownedPf.InstanceId, OwnerPlayerId = "p1" } },
            despawnEvents,
            dirtyIds,
            selfSimPlayerId: "p1",
            stripSimIdPrefix: null);

        Assert.Contains(ownedPf.InstanceId, dirtyIds);
        Assert.Null(ownedPf.LastEmittedWireState.Enchantment);
    }

    [Fact]
    public void B052_1_CargoShorts_SyncsDistinctBoardTagsToShelfAndBoard_WithoutTinyTagLeak()
    {
        const string cargoShortsId = "783cda9d-1550-42d5-9651-51883da5ad66";
        const string bayonetId = "5e17cfc3-25c0-4a74-8a33-07ee972e6f6e";
        const string pitchforkId = "ce0ee6fc-ff37-488c-95e1-f975339dec75";

        var (run, engine) = CreateRun(hero: EHero.Pygmalien, day: 5, hour: 1, gold: 100, seed: 88601);
        _ = AcquireFreeItemViaEngine(run, engine, bayonetId, CardTier.Bronze);
        var w2 = AcquireFreeItemViaEngine(run, engine, pitchforkId, CardTier.Silver);
        w2.CoreCard!.BaseAttributes["Tiny"] = 1;
        Assert.True(w2.CoreCard.IsTiny);

        var ownedCargo = AcquireFreeItemViaEngine(run, engine, cargoShortsId, CardTier.Silver);
        var tagNames = ownedCargo.Tags.Select(t => t.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Apparel", tagNames);
        Assert.Contains("Weapon", tagNames);
        Assert.DoesNotContain("Tiny", tagNames);
        Assert.True(ownedCargo.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 1) >= 2);
    }

    [Fact]
    public void B052_2_OnHourStarted_TriggersOnlyWhenSelectingEncounterFromChoice()
    {
        var hourSpawnerTpl = Shared.Repo.CardsById.Values.First(c =>
            c.Type == "Item" &&
            !c.InternalName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase) &&
            Shared.Pool.IsAssetValid(c.Id) &&
            c.Abilities.Values.Any(ab =>
                ab?.Trigger?.Type == "TTriggerOnHourStarted" &&
                ab.Action?.Type == "TActionGameSpawnCards" &&
                (ab.Prerequisites == null || ab.Prerequisites.Count == 0)));

        var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 3, hour: 1, gold: 100, seed: 88701);
        var defaultTier = Enum.TryParse<CardTier>(hourSpawnerTpl.DefaultTier.ToString(), ignoreCase: true, out var pt) ? pt : CardTier.Bronze;
        _ = AcquireFreeItemViaEngine(run, engine, hourSpawnerTpl.Id, defaultTier);
        run.State = ERunState.Choice;
        new ShopEngine(run, Shared.Pool, Shared.Repo).DealHourEncounters();

        int ownedBeforePick = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player);
        var pick = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => c.Type != ECardType.CombatEncounter && c.Type != ECardType.PvpEncounter)
            ?? run.SelectionSet.Select(id => run.Cards[id]).First();

        var pickOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pick.InstanceId) });
        Assert.Null(pickOut.Error);

        int ownedAfterPick = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player);
        Assert.True(ownedAfterPick > ownedBeforePick, "从 Choice 点选具体遭遇进入该小时时应触发 TTriggerOnHourStarted 产卡");
    }
}
