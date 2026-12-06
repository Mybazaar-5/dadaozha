using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Dataset;
using BazaarCore.Dataset.Archetypes;
using BazaarCore.Dataset.Simulation;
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

namespace BazaarCore.Tests;

/// <summary>
/// 专项回归测试：
/// 1. 猎人（Karnok）开局固有钻石技能「卡诺克之怒（Karnok's Rage, 1ac7830c）」全链路验证
///    （RunEngine.StartRun / 预生成拆包不混发 / 自定义开局去重 / 战斗真实触发 4/8/12 怒气与暴怒 / 其他 7 英雄不误发 / FastRunSimulator 对齐）；
/// 2. 自定义开局固定物品与固定技能目录（CardArchetypeIndex.BuildCatalogDto）放行合法 GuidOnly 卡牌验证
///    （「吃了你！」7a4ecd53、全套野怪技能/装备、杜利核心等可见；Never/DEBUG/空白图/退役包裹/重名卡严格排除；
///      以及自定义开局配置「吃了你！」以 Legendary 阶落地并在暴怒时摧毁敌方物品 + 增加 10% 最大生命）。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class KarnokRageAndCustomStartCatalogTests
{
    private const string KarnoksRageId = RunEngine.KarnokInherentStartingSkillId; // 1ac7830c-8506-4e7f-a1b6-8ba302f6a8fe
    private const string EatYouSkillId = "7a4ecd53-fcde-4115-b448-4b71b838ae21";  // 吃了你！
    private const string InspiredRageId = "0beccea0-bb9b-444b-b063-bf6aeadaddc8"; // 灵感怒火
    private const string CultMemberId = "0f1c6082-c742-4d6a-bf11-12ded9a8bb29";   // 教团成员
    private const string TheCoreItemId = "eeeb02b5-9e8d-4af8-9902-2a77b1f838e7";  // 全能核心
    private const string BanannimawId = "f8a1d8b7-4284-4029-a2ba-7bf1b7ea6a16";   // 食蕉巨口
    private const string ScytheId = "0c710f33-d0fd-40c8-aa2d-34fc20f23140";       // 镰刀
    private const string CommunityKatanaId = "16e3ebba-d530-489c-8439-3b47a4182c09";
    private const string UndergroundResistanceSkillId = "254017cc-e3b9-486e-9276-850867ceba6b";
    private const string AeroPackageItemId = "19f99c8c-0984-4024-a350-43665eff2380";
    private const string StayingPowerNeverSkillId = "6a332b72-d300-486b-9659-1ca83e064ed2";
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";      // Medium weapon (no innate Rage)
    private const string LighterId = "3d212e22-12eb-427e-ab96-e7baf1229a7b";      // Small item (no innate Rage)

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero,
        CustomRunRuleSet? rules = null,
        int seed = 62001)
    {
        var run = new RunState
        {
            RunId = "kr_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            AccountId = "acc_kr_" + Guid.NewGuid().ToString("N")[..6],
            Username = "KarnokTester",
            RngSeed = seed,
            CustomRules = rules ?? new CustomRunRuleSet(),
        };
        var engine = new RunEngine(run, Pool.Value, Monsters.Value, LevelUps.Value, Mode.Value, Repo.Value, new PvpGhostPool());
        return (run, engine);
    }

    [Fact]
    public void Karnok_StartRun_GrantsDiamondKarnoksRage_DeduplicatesWithPreset_AndTriggersRageInCombat()
    {
        // 1. 纯净开局：Karnok 必须自带 1 张钻石阶「卡诺克之怒（Karnok's Rage）」
        var (run, engine) = CreateStartedRun(EHero.Karnok, seed: 62001);
        var outcome = engine.StartRun();
        Assert.Null(outcome.Error);

        var karnokSkills = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .ToList();
        var rageSkill = Assert.Single(karnokSkills);
        Assert.Equal(KarnoksRageId, RunState.ResolveCoreTemplateId(rageSkill), ignoreCase: true);
        Assert.Equal(ETier.Diamond, rageSkill.Tier);

        // 首包 Choice 事件严禁混发 CardSpawned，预生成事件在 PreSplitGameSim 中隔离
        Assert.DoesNotContain(outcome.Events, e => e is GameSimEventCardSpawned);
        Assert.NotNull(outcome.PreSplitGameSim);
        Assert.Contains(outcome.PreSplitGameSim!.Events,
            e => e is GameSimEventCardSpawned sp && sp.Type == ECardType.Skill && string.Equals(sp.TemplateId, KarnoksRageId, StringComparison.OrdinalIgnoreCase));

        // 2. 自定义开局重复勾选 Karnok's Rage：必须自动去重，绝不出现 2 张相同技能
        var dupRules = new CustomRunRuleSet
        {
            StartingSkills =
            [
                new PresetCardSpec { TemplateId = KarnoksRageId, Tier = "Diamond" },
                new PresetCardSpec { TemplateId = EatYouSkillId, Tier = "Bronze" },
            ],
        };
        var (dupRun, dupEngine) = CreateStartedRun(EHero.Karnok, rules: dupRules, seed: 62002);
        Assert.Null(dupEngine.StartRun().Error);

        var dupSkills = dupRun.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .ToList();
        Assert.Equal(2, dupSkills.Count);
        Assert.Single(dupSkills, s => string.Equals(RunState.ResolveCoreTemplateId(s), KarnoksRageId, StringComparison.OrdinalIgnoreCase));
        var eatYouEntry = Assert.Single(dupSkills, s => string.Equals(RunState.ResolveCoreTemplateId(s), EatYouSkillId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ETier.Legendary, eatYouEntry.Tier);

        // 3. 实战战斗校验：持有开局自带 Karnok's Rage + 吃了你！，仅使用无自带加怒气的普通 Small/Medium 物品即可正常攒怒气并进入暴怒摧毁敌方物品
        var p1 = new PlayerState("p1", "KarnokP1", HeroNames.Karnok, initialHealthMax: 4000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "OppP2", HeroNames.Vanessa, initialHealthMax: 4000, unlockedHandSlots: 10);

        p1.Skills.Add(new CardInstance(Repo.Value.GetCard(KarnoksRageId)!, CardTier.Diamond));
        p1.Skills.Add(new CardInstance(Repo.Value.GetCard(EatYouSkillId)!, CardTier.Legendary));
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(LighterId)!, CardTier.Bronze))); // Small -> +4 Rage
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(CutlassId)!, CardTier.Bronze))); // Medium -> +8 Rage
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(CutlassId)!, CardTier.Bronze)));

        var sim = CombatSimulator.Simulate(Repo.Value, p1, p2, seed: 42, recordTimeline: true, recordEvents: true);
        var rageAppliedEvents = sim.Events
            .Where(e => e.Type == CombatEventType.PlayerRageApplied && e.TargetPlayerId == p1.PlayerId)
            .ToList();
        Assert.NotEmpty(rageAppliedEvents);
        Assert.Contains(rageAppliedEvents, e => e.Value == 4);
        Assert.Contains(rageAppliedEvents, e => e.Value == 8);
        Assert.Contains(sim.Events, e => e.Type == CombatEventType.PlayerEnraged && e.TargetPlayerId == p1.PlayerId);
        // 触发暴怒后「吃了你！」应摧毁 1 件敌方物品，并提升己方 10% 最大生命值
        Assert.Contains(sim.Events, e => e.Type == CombatEventType.CardDestroyed && e.TargetPlayerId == p2.PlayerId);
        Assert.True(sim.Timeline.Any(f => f.P1MaxHp > 4000), "「吃了你！」摧毁敌方物品后应为己方增加 10% 最大生命值");
    }

    [Theory]
    [InlineData(EHero.Vanessa)]
    [InlineData(EHero.Pygmalien)]
    [InlineData(EHero.Dooley)]
    [InlineData(EHero.Mak)]
    [InlineData(EHero.Stelle)]
    [InlineData(EHero.Jules)]
    [InlineData(EHero.Hero8)]
    public void NonKarnokHeroes_StartRun_DoNotReceiveKarnoksRage(EHero hero)
    {
        var (run, engine) = CreateStartedRun(hero, seed: 62100 + (int)hero);
        Assert.Null(engine.StartRun().Error);

        Assert.DoesNotContain(run.Cards.Values,
            c => c.Owner == ECombatantId.Player
                 && c.Type == ECardType.Skill
                 && string.Equals(RunState.ResolveCoreTemplateId(c), KarnoksRageId, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FastRunSimulator_KarnokParticipant_StartsWithKarnoksRage()
    {
        var sim = new FastRunSimulator();
        var catalog = new ArchetypeCatalog();
        var archetype = catalog.GetByHero(HeroNames.Karnok).First();
        var participant = sim.CreateParticipant(
            runId: "fast_kr_1",
            hero: HeroNames.Karnok,
            persona: PersonaType.GreedyEco,
            archetype: archetype,
            seed: 62201,
            repo: Repo.Value);

        sim.AdvanceOneDayToPvp(participant, day: 1, repo: Repo.Value, catalog: catalog);

        Assert.Contains(participant.PlayerState.Skills,
            s => string.Equals(s.Template.Id, KarnoksRageId, StringComparison.OrdinalIgnoreCase) && s.Tier == CardTier.Diamond);
    }

    [Fact]
    public void CustomStartCatalog_IncludesPlayableGuidOnlySkillsAndItems_AndExcludesRetiredOrDebugCards()
    {
        var dto = CardArchetypeIndex.BuildCatalogDto(Pool.Value, Repo.Value);

        // 1. 「吃了你！」与关键 GuidOnly 技能必须出现在自定义开局技能目录中
        var eatYou = Assert.Single(dto.Skills, s => string.Equals(s.Id, EatYouSkillId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("吃了你", eatYou.NameZh);
        Assert.Equal("Legendary", eatYou.StartingTier, ignoreCase: true);

        Assert.Contains(dto.Skills, s => string.Equals(s.Id, KarnoksRageId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dto.Skills, s => string.Equals(s.Id, InspiredRageId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dto.Skills, s => string.Equals(s.Id, CultMemberId, StringComparison.OrdinalIgnoreCase));

        // 2. 合法可玩的 GuidOnly 物品（杜利核心、野怪传奇战利品等）也应出现在自定义开局物品目录中
        Assert.Contains(dto.Items, i => string.Equals(i.Id, TheCoreItemId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dto.Items, i => string.Equals(i.Id, BanannimawId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dto.Items, i => string.Equals(i.Id, ScytheId, StringComparison.OrdinalIgnoreCase));

        // 3. 严禁泄漏 Never 废卡、DEBUG/空白图技能、退役活动包裹、已下架活动技能与开发者重名武士刀
        Assert.DoesNotContain(dto.Skills, s => string.Equals(s.Id, StayingPowerNeverSkillId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(dto.Skills, s => string.Equals(s.Id, UndergroundResistanceSkillId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(dto.Items, i => string.Equals(i.Id, CommunityKatanaId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(dto.Items, i => string.Equals(i.Id, AeroPackageItemId, StringComparison.OrdinalIgnoreCase));

        foreach (var sk in dto.Skills)
        {
            var tpl = Repo.Value.GetCard(sk.Id);
            Assert.NotNull(tpl);
            Assert.NotEqual("Never", tpl!.SpawningEligibility, StringComparer.OrdinalIgnoreCase);
            Assert.False(MonsterPool.IsBlockedDebugOrBlankArtSkill(tpl), $"技能目录泄漏空白图/调试技能: {sk.Id} ({sk.NameZh})");
        }
    }

    [Fact]
    public void ApplyTournamentRulesToAiBot_DeduplicatesStartingSkillsAgainstExistingSkills()
    {
        var (_, engine) = CreateStartedRun(EHero.Karnok, seed: 62301);
        var aiPlayer = new PlayerState("ai_karnok", "AI", HeroNames.Karnok, initialHealthMax: 500, unlockedHandSlots: 10);
        aiPlayer.Skills.Add(new CardInstance(Repo.Value.GetCard(KarnoksRageId)!, CardTier.Diamond));

        var rules = new CustomRunRuleSet
        {
            StartingSkills =
            [
                new PresetCardSpec { TemplateId = KarnoksRageId, Tier = "Diamond" },
                new PresetCardSpec { TemplateId = EatYouSkillId, Tier = "Legendary" },
                new PresetCardSpec { TemplateId = EatYouSkillId, Tier = "Legendary" },
            ],
        };

        var method = typeof(RunEngine).GetMethod("ApplyTournamentRulesToAiBot", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(engine, [aiPlayer, rules]);

        Assert.Equal(2, aiPlayer.Skills.Count);
        Assert.Single(aiPlayer.Skills, s => string.Equals(s.Template.Id, KarnoksRageId, StringComparison.OrdinalIgnoreCase));
        Assert.Single(aiPlayer.Skills, s => string.Equals(s.Template.Id, EatYouSkillId, StringComparison.OrdinalIgnoreCase));
    }
}
