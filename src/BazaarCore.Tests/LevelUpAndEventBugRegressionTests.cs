using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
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
/// Bug 1（Lv1→Lv2 升级奖励稳定返回官方里程碑 + LevelUpTable 白名单/译名漂移自愈保底）、
/// Bug 5（口香糖机等 Spawn+Deal(Replace) 步骤拆包隔离 + 槽位顺序稳定 + 满槽溢出折卖与零卖价等比退费）、
/// 以及 #20（挂起升级压弹栈保留 CurrentEncounterSeenTemplateIds）永久回归测试。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class LevelUpAndEventBugRegressionTests
{
    private const string PipEnchantedItemRewardId = "8f0ee98c-3d74-4879-ae38-ae6498cd6f0d"; // S21 Lv2 "Shiny!" (Pip - Enchanted Item Reward)
    private const string DamagePackageStepId = "dc826594-7ae1-4f27-83c1-af9987707afa";      // S21 Lv2 全英雄通用 Package 步骤
    private const string BurnPackageStepId = "cfe30d76-a934-4d48-861d-84f5bbdecc27";        // S21 Lv2 全英雄通用 Package 步骤
    private const string GumballMachineEventId = "af395a8a-f327-4ebf-96a3-58f6016976b7";
    private const string GetOneGumball10Id = "2bdbc51e-2632-428e-800c-159c5a75ae79";
    private const string GetFiveGumballs10Id = "f4668be5-11ae-4941-89e0-20deff2a6975";
    private const string GetOneGumball9Id = "07a62f0e-1e52-4b1a-8b6d-cc8013aa5e57";
    private const string GetFiveGumballs9Id = "cd800282-fe07-4e3a-876e-852975eee4f7";
    private const string GetOneGumball5Id = "8625d026-b600-47a7-b17d-1b3e4574c3b4";
    private const string GetFiveGumballs5Id = "5d44b42e-8e87-48f5-97c5-1b72adc55cbe";
    private const string GetOneGumball4Id = "51552e23-8750-475b-aab0-6fe305235349";
    private const string GetOneGumball3Id = "8e25c210-71dd-4975-aaa6-1a21b19e0cd2";
    private const string GetOneGumball2Id = "fcdf98e1-d891-49d2-a42a-497ad7445822";
    private const string GetOneGumball1Id = "623f2dc8-9ce0-4f05-9da2-368035c357ac";
    private const string BasicChocolateBarsStepId = "cb2959f6-d683-4142-b7d8-8dbfd08dd386";
    private const string DeluxeChocolateBarsStepId = "d05a49b1-1973-47c5-a95c-9e2d85d82558";

    private static readonly EHero[] AllHeroes =
    [
        EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Jules,
        EHero.Mak, EHero.Stelle, EHero.Karnok, EHero.Hero8,
    ];

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    // ── Bug 1：Lv1→Lv2 与全等级/全英雄升级奖励不变量 + 自愈保底 ─────────────────

    [Fact(DisplayName = "Bug1_AllHeroes_Lv1ToLv2_AlwaysDealsOfficialShinyAndPip_NeverSkillTriChoice")]
    public void Bug1_AllHeroes_Lv1ToLv2_AlwaysDealsOfficialShinyAndPip_NeverSkillTriChoice()
    {
        foreach (var hero in AllHeroes)
        {
            var run = new RunState
            {
                RunId = $"bug1_lv2_{hero}",
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = hero,
                RngSeed = 20261208 + (int)hero,
            };
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);

            // 自然推进至首次进入 LevelUp（Lv1 -> Lv2）
            for (int step = 0; step < 30 && run.State != ERunState.LevelUp; step++)
            {
                if (run.State == ERunState.Choice && run.SelectionSet.Count > 0)
                    eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
                else if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot or ERunState.Combat or ERunState.PVPCombat)
                    eng.Handle(new ExitCurrentStateCommand());
            }

            Assert.Equal(ERunState.LevelUp, run.State);
            Assert.Equal(2, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1));
            AssertLv2OfficialMilestones(run, hero.ToString());

            // 验证快照序列化与断线重连恢复后仍严格保留官方里程碑（不退化为 3 技能）
            string snap = RunSnapshotSerializer.Serialize(run);
            var restored = RunSnapshotSerializer.Deserialize(snap, Fx.Repo);
            Assert.NotNull(restored);
            Assert.Equal(ERunState.LevelUp, restored!.State);
            AssertLv2OfficialMilestones(restored, $"{hero}-Resumed");
        }
    }

    [Fact(DisplayName = "Bug1_Mak_AllModesMutatorsAndOpeningEvents_Lv1ToLv2_NeverDegradesToSkills")]
    public void Bug1_Mak_AllModesMutatorsAndOpeningEvents_Lv1ToLv2_NeverDegradesToSkills()
    {
        var scenarios = new List<(string Label, CustomRunRuleSet Rules)>
        {
            ("PureOfficial", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.Standard, PresetId = EGameModePreset.PureOfficial }),
            ("CrossHeroMayhem+AllEnchanted", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.CrossHeroMayhem, MutatorIds = [MutatorCatalog.AllEnchanted] }),
            ("AllMutators", new CustomRunRuleSet { MutatorIds = MutatorCatalog.All.Select(m => m.Id).ToList() }),
            ("HextechAugments", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments }),
            ("DailyChallenge", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.DailyChallenge, DailyChallengeDate = "2026-12-08" }),
        };
        foreach (var ev in OfficialStartingEventCatalog.All)
            scenarios.Add(($"OpenEvent:{ev.Id}", new CustomRunRuleSet { StartingOfficialEventIds = [ev.Id] }));

        foreach (var (label, rawRules) in scenarios)
        {
            var run = new RunState
            {
                RunId = "bug1_mode_" + label,
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = EHero.Mak,
                CustomRules = rawRules.CloneNormalized(),
                RngSeed = 20261208,
            };
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);

            AdvanceThroughOpeningStates(eng, run);

            if (run.State != ERunState.LevelUp && run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1) < 2)
            {
                eng.Handle(new CheatCommand { Args = ["exp", "8"] });
                if (run.State == ERunState.Choice && run.SelectionSet.Count > 0)
                {
                    eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
                    if (run.State is ERunState.Encounter or ERunState.Pedestal)
                        eng.Handle(new ExitCurrentStateCommand());
                }
            }

            Assert.Equal(ERunState.LevelUp, run.State);
            AssertLv2OfficialMilestones(run, label, allowCrossHeroInspired: true);
        }
    }

    [Fact(DisplayName = "Bug1_LevelUpTable_StaleAssetWhitelist_RecoversExplicitMilestones_AndPreservesHardRules")]
    public void Bug1_LevelUpTable_StaleAssetWhitelist_RecoversExplicitMilestones_AndPreservesHardRules()
    {
        // 1. 模拟线上资产白名单滞后导致 isAssetValid 全返回 false：S21 Lv2 显式 IdList 组必须自愈恢复 3 个 EncounterStep（Package + Pip Enchanted Item Reward + Pip Surprise Me），绝不返回空池
        foreach (var hero in AllHeroes)
        {
            var ps = new PlayerState("p", hero.ToString(), hero.ToString(), 500, 20, 15, 6) { Level = 2, Day = 1 };
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, ps, null, new Random(101));

            var recovered = Fx.LevelUps.RollRewardsWithTier(2, ctx, isAssetValid: _ => false);
            var ids = recovered.Select(x => x.TemplateId).ToList();

            Assert.Equal(3, ids.Count);
            Assert.Contains(PipEnchantedItemRewardId, ids, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(ids, id => Fx.Repo.GetCard(id)?.InternalName?.EndsWith("Package", StringComparison.OrdinalIgnoreCase) == true);
            Assert.Contains(ids, id => Fx.Repo.GetCard(id)?.InternalName?.StartsWith("Pip - Surprise Me", StringComparison.OrdinalIgnoreCase) == true);
            Assert.All(ids, id => Assert.NotEqual("Skill", Fx.Repo.GetCard(id)?.Type));
        }

        // 2. 全英雄 Lv2..Lv30 在白名单漂移时同样不坠入空池（显式 IdList 均自愈），且严禁把 Jules 专属里程碑泄漏给非 Jules 英雄
        const string chefBrolinId = "7a4f9be7-9132-45a2-9885-6f2ce40a59be";
        const string chefBrolin2Id = "9c832828-fbc9-4b89-841b-2c2247bdc3a6";
        foreach (var hero in AllHeroes)
        {
            for (int lv = 2; lv <= 30; lv++)
            {
                var ps = new PlayerState("p", hero.ToString(), hero.ToString(), 500, 20, 15, 10)
                {
                    Level = lv,
                    Day = Math.Max(1, lv - 1),
                };
                var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, ps, null, new Random(200 + lv));

                var normal = Fx.LevelUps.RollRewardsWithTier(lv, ctx, isAssetValid: id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
                Assert.NotEmpty(normal);
                Assert.All(normal, x => Assert.NotEqual("Skill", Fx.Repo.GetCard(x.TemplateId)?.Type));

                var drifted = Fx.LevelUps.RollRewardsWithTier(lv, ctx, isAssetValid: _ => false);
                Assert.NotEmpty(drifted);
                if (hero != EHero.Jules)
                {
                    Assert.DoesNotContain(drifted, x => string.Equals(x.TemplateId, chefBrolinId, StringComparison.OrdinalIgnoreCase));
                    Assert.DoesNotContain(drifted, x => string.Equals(x.TemplateId, chefBrolin2Id, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        // 3. 自愈保底仍严格尊重 ExclusionSet（被明确禁用的模板绝不被放行）
        {
            var ps = new PlayerState("p", "Mak", HeroNames.Mak, 500, 20, 15, 6) { Level = 2, Day = 1 };
            ps.InitializeExclusionSet(null);
            ps.ExclusionSet.Add(PipEnchantedItemRewardId);
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, ps, null, new Random(303));

            var recovered = Fx.LevelUps.RollRewardsWithTier(2, ctx, isTutorial: false, isAssetValid: _ => false, pickCountOverride: null, out bool usedFallback);
            Assert.True(usedFallback);
            var ids = recovered.Select(x => x.TemplateId).ToList();
            Assert.Equal(2, ids.Count);
            Assert.DoesNotContain(PipEnchantedItemRewardId, ids, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(ids, id => Fx.Repo.GetCard(id)?.InternalName?.EndsWith("Package", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    [Fact(DisplayName = "Bug1_EndToEnd_ShopEngineAndRunEngine_DriftedWhitelist_DealsOfficialShinyAndPip_NeverSkillFallback")]
    public void Bug1_EndToEnd_ShopEngineAndRunEngine_DriftedWhitelist_DealsOfficialShinyAndPip_NeverSkillFallback()
    {
        // 构造刻意移除 S21 Lv2 核心步骤（8f0ee98c + 全部 Package 步骤）的漂移资产白名单（模拟线上 valid_card_ids.json 落后于 GameData.db）
        var driftedValidIds = Fx.CreateValidCardIdsCopy();
        Assert.True(driftedValidIds.Remove(PipEnchantedItemRewardId));
        Assert.True(driftedValidIds.Remove(DamagePackageStepId));
        Assert.True(driftedValidIds.Remove(BurnPackageStepId));
        foreach (var pkg in Fx.Repo.CardsById.Values.Where(c =>
            string.Equals(c.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase) &&
            c.InternalName != null &&
            c.InternalName.EndsWith(" Package", StringComparison.OrdinalIgnoreCase)))
        {
            driftedValidIds.Remove(pkg.Id);
        }

        var driftedPool = CardPool.FromRepository(
            Fx.Repo,
            Fx.DataDir,
            validWhitelistOverride: driftedValidIds);

        Assert.False(driftedPool.IsPlayerSpawnableId(PipEnchantedItemRewardId, allowGuidOnly: true));
        Assert.False(driftedPool.IsPlayerSpawnableId(DamagePackageStepId, allowGuidOnly: true));

        // 1. 端到端 ShopEngine.DealLevelUpChoices：全 8 英雄 Lv2 必须完整拿到 S21 3 个官方里程碑步骤，绝不二次滤空并坠入 3 技能兜底
        foreach (var hero in AllHeroes)
        {
            var run = new RunState
            {
                RunId = $"bug1_e2e_drift_shop_{hero}",
                GameModeId = driftedPool.DefaultGameModeId,
                Hero = hero,
                Day = 1,
                Hour = 4,
                RngSeed = 4040 + (int)hero,
            };
            var shop = new ShopEngine(run, driftedPool, Fx.Repo);
            var ps = new PlayerState("p", hero.ToString(), hero.ToString(), 500, 20, 15, 6) { Level = 2, Day = 1 };

            shop.DealLevelUpChoices(2, Fx.LevelUps, ps);
            Assert.Equal(ERunState.LevelUp, run.State);
            AssertLv2OfficialMilestones(run, $"DriftedShop-{hero}");
        }

        // 2. 端到端完整 RunEngine（Mak Lv1->Lv2 + 点选恢复的 Shiny! 8f0ee98c 步骤）：全程不退化 3 技能且选项可正常交互执行
        {
            var run = new RunState
            {
                RunId = "bug1_e2e_drift_run_mak",
                GameModeId = driftedPool.DefaultGameModeId,
                Hero = EHero.Mak,
                RngSeed = 20261208,
            };
            var eng = new RunEngine(run, driftedPool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, new PvpGhostPool());
            Assert.Null(eng.StartRun().Error);
            Assert.Null(eng.Handle(new CheatCommand { Args = ["exp", "8"] }).Error);
            if (run.State == ERunState.Choice && run.SelectionSet.Count > 0)
            {
                eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
                if (run.State is ERunState.Encounter or ERunState.Pedestal)
                    eng.Handle(new ExitCurrentStateCommand());
            }

            Assert.Equal(ERunState.LevelUp, run.State);
            AssertLv2OfficialMilestones(run, "DriftedRunEngine-Mak");

            // 选中 Pip - Enchanted Item Reward (Shiny!, 8f0ee98c) 并验证可执行无报错
            string shinyInstId = run.SelectionSet.First(id =>
                string.Equals(RunState.ResolveCoreTemplateId(run.Cards[id]), PipEnchantedItemRewardId, StringComparison.OrdinalIgnoreCase));
            var pickShiny = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(shinyInstId) });
            Assert.Null(pickShiny.Error);
        }

        // 3. 安全硬边界：即使在白名单漂移触发自愈时，Never 模板与 ExclusionSet 显式禁用模板仍被绝对拦截
        {
            var neverTpl = Fx.Repo.CardsById.Values.First(c =>
                string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase) &&
                !GameDataRepository.IsSyntheticTestTemplate(c));
            Assert.False(driftedPool.IsPlayerSpawnableId(neverTpl.Id, allowGuidOnly: true));
            var ps = new PlayerState("p", "Mak", HeroNames.Mak, 500, 20, 15, 6) { Level = 2, Day = 1 };
            ps.InitializeExclusionSet(null);
            ps.ExclusionSet.Add(PipEnchantedItemRewardId);
            var run = new RunState
            {
                RunId = "bug1_e2e_drift_exclusion",
                GameModeId = driftedPool.DefaultGameModeId,
                Hero = EHero.Mak,
                Day = 1,
                Hour = 4,
                RngSeed = 4099,
            };
            var shop = new ShopEngine(run, driftedPool, Fx.Repo);
            shop.DealLevelUpChoices(2, Fx.LevelUps, ps);
            Assert.Equal(2, run.SelectionSet.Count);
            Assert.DoesNotContain(run.SelectionSet, id =>
                string.Equals(RunState.ResolveCoreTemplateId(run.Cards[id]), PipEnchantedItemRewardId, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact(DisplayName = "Bug1_Lv2_SelectPip_Grants2Gold_AndDeals4PureBronzeSkills")]
    public void Bug1_Lv2_SelectPip_Grants2Gold_AndDeals4PureBronzeSkills()
    {
        var run = new RunState
        {
            RunId = "bug1_lv2_pip_e2e",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Mak,
            RngSeed = 20261208,
        };
        var eng = CreateEngine(run);
        Assert.Null(eng.StartRun().Error);
        Assert.Null(eng.Handle(new CheatCommand { Args = ["exp", "8"] }).Error);
        if (run.State == ERunState.Choice && run.SelectionSet.Count > 0)
        {
            eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
            if (run.State is ERunState.Encounter or ERunState.Pedestal)
                eng.Handle(new ExitCurrentStateCommand());
        }

        Assert.Equal(ERunState.LevelUp, run.State);
        AssertLv2OfficialMilestones(run, "Mak-PrePip");

        // S21 Lv2 改版为 3 个 EncounterStep：点选 Pip - Enchanted Item Reward (8f0ee98c, "Shiny!") 展开 3 件免费小型青铜物品
        string pipInstId = run.SelectionSet.First(id =>
            string.Equals(RunState.ResolveCoreTemplateId(run.Cards[id]), PipEnchantedItemRewardId, StringComparison.OrdinalIgnoreCase));
        var pickPip = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pipInstId) });
        Assert.Null(pickPip.Error);

        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.True(run.SelectionRules.SelectionIsFree);
        Assert.Equal(3, run.SelectionSet.Count);
        foreach (string itemId in run.SelectionSet)
        {
            var card = run.Cards[itemId];
            Assert.Equal(ECardType.Item, card.Type);
            Assert.Equal(ETier.Bronze, card.Tier);
            Assert.Equal(ECardSize.Small, card.Size);
            Assert.Equal(0, card.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1));
        }
    }

    [Fact(DisplayName = "Bug1_EmergencyFallback_WhenLevelUpsNull_CapsSkillTierByDayAndLevel")]
    public void Bug1_EmergencyFallback_WhenLevelUpsNull_CapsSkillTierByDayAndLevel()
    {
        // 1. 极端异常（levelUps == null）下 Day 1 Lv2：全 8 英雄 100% 严格限于 Bronze，绝不再发 Silver/Gold/Diamond 越阶技能
        foreach (var hero in AllHeroes)
        {
            int seeds = hero == EHero.Mak ? 20 : 3;
            for (int s = 0; s < seeds; s++)
            {
                var run = new RunState
                {
                    RunId = $"bug1_fallback_d1_{hero}_{s}",
                    GameModeId = Fx.Pool.DefaultGameModeId,
                    Hero = hero,
                    Day = 1,
                    Hour = 4,
                    RngSeed = 5000 + (int)hero * 100 + s,
                };
                var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
                var ps = new PlayerState("p", hero.ToString(), hero.ToString(), 500, 20, 15, 6) { Level = 2, Day = 1 };

                shop.DealLevelUpChoices(2, levelUps: null, playerState: ps);
                Assert.Equal(ERunState.LevelUp, run.State);
                Assert.Equal(3, run.SelectionSet.Count);
                Assert.All(run.SelectionSet, id =>
                {
                    var card = run.Cards[id];
                    Assert.Equal(ECardType.Skill, card.Type);
                    Assert.Equal(ETier.Bronze, card.Tier);
                });
            }
        }

        // 2. Day 4 Lv4 极端兜底：最高不超过 Silver（绝不发 Gold/Diamond）
        {
            var run = new RunState
            {
                RunId = "bug1_fallback_d4_mak",
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = EHero.Mak,
                Day = 4,
                Hour = 2,
                RngSeed = 6060,
            };
            var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
            var ps = new PlayerState("p", "Mak", HeroNames.Mak, 700, 20, 15, 8) { Level = 4, Day = 4 };
            shop.DealLevelUpChoices(4, levelUps: null, playerState: ps);
            Assert.Equal(3, run.SelectionSet.Count);
            Assert.All(run.SelectionSet, id =>
            {
                var card = run.Cards[id];
                Assert.Equal(ECardType.Skill, card.Type);
                Assert.True(card.Tier <= ETier.Silver, $"Day 4 Lv4 兜底技能品阶不应超过 Silver，实际为 {card.Tier}");
            });
        }
    }

    // ── Bug 5-A：口香糖机连续购买拆包隔离与左右槽位稳定 ───────────────────────────

    [Fact(DisplayName = "Bug5A_GumballMachine_Buy1ThenBuy5_SplitsPackets_Spawns5_AndPreservesLeftBuy1RightBuy5Order")]
    public void Bug5A_GumballMachine_Buy1ThenBuy5_SplitsPackets_Spawns5_AndPreservesLeftBuy1RightBuy5Order()
    {
        var run = CreateDay3Run("bug5a_buy1_then_buy5", gold: 50, seed: 7777);
        var eng = CreateEngine(run);
        Assert.Null(eng.StartRun().Error);
        UnlockAllHandSlotsAndSetGold(run, 50);
        ClearPlayerItems(run);

        EnterGumballMachine(eng, run);

        // 初始货架严格为左 [Get a Gumball (10), 1g]、右 [Get 5 Gumballs (10), 5g]
        AssertShelfOrderAndPrices(run, (GetOneGumball10Id, 1), (GetFiveGumballs10Id, 5));

        int itemsBefore = CountOwnedItems(run);
        int goldBefore = GetGold(run);

        // 第 1 次点击左选项：买 1 个（10 -> 9）
        var buy1Outcome = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
        Assert.Null(buy1Outcome.Error);
        Assert.Equal(itemsBefore + 1, CountOwnedItems(run));
        Assert.Equal(goldBefore - 1, GetGold(run));

        // 验证拆包隔离：包 1 仅落地旧货架 CardDisposed + 1×CardSpawned（不混 CardDealt、不泄新货架）；包 2 仅落地 2×CardDealt 且严格左 1 右 5
        AssertSplitSpawnThenDeal(
            run,
            buy1Outcome,
            expectedSpawnCount: 1,
            expectedNewShelfTemplates: [(GetOneGumball9Id, 1), (GetFiveGumballs9Id, 5)]);

        // 第 2 次点击右选项：买 5 个（9 -> 4），必须实给 5 个且扣 5 金，不可被反置或只给 1 个！
        int itemsBeforeBuy5 = CountOwnedItems(run);
        int goldBeforeBuy5 = GetGold(run);
        var buy5Outcome = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[1]) });
        Assert.Null(buy5Outcome.Error);
        Assert.Equal(itemsBeforeBuy5 + 5, CountOwnedItems(run));
        Assert.Equal(goldBeforeBuy5 - 5, GetGold(run));

        AssertSplitSpawnThenDeal(
            run,
            buy5Outcome,
            expectedSpawnCount: 5,
            expectedNewShelfTemplates: [(GetOneGumball4Id, 1)]);

        // 继续买完剩余 4 -> 3 -> 2 -> 1 -> 0，确保每步拆包且最终干净离场
        var expectedChain = new[] { GetOneGumball3Id, GetOneGumball2Id, GetOneGumball1Id };
        foreach (string nextTpl in expectedChain)
        {
            int curItems = CountOwnedItems(run);
            var stepOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
            Assert.Null(stepOut.Error);
            Assert.Equal(curItems + 1, CountOwnedItems(run));
            AssertSplitSpawnThenDeal(run, stepOut, expectedSpawnCount: 1, expectedNewShelfTemplates: [(nextTpl, 1)]);
        }

        // 最后一颗（1 -> 0）正常产卡并退场（经 ExecutePostActionTransitionWithSplit 隔离）
        int itemsBeforeLast = CountOwnedItems(run);
        var lastOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
        Assert.Null(lastOut.Error);
        Assert.Equal(itemsBeforeLast + 1, CountOwnedItems(run));
        Assert.NotEqual(GumballMachineEventId, run.CurrentEncounterId);
    }

    [Fact(DisplayName = "Bug5A_GumballMachine_Buy5ThenBuy5_GivesExact10Items_AndStableLeftBuy1RightBuy5")]
    public void Bug5A_GumballMachine_Buy5ThenBuy5_GivesExact10Items_AndStableLeftBuy1RightBuy5()
    {
        var run = CreateDay3Run("bug5a_buy5_then_buy5", gold: 50, seed: 8888);
        var eng = CreateEngine(run);
        Assert.Null(eng.StartRun().Error);
        UnlockAllHandSlotsAndSetGold(run, 50);
        ClearPlayerItems(run);

        EnterGumballMachine(eng, run);
        AssertShelfOrderAndPrices(run, (GetOneGumball10Id, 1), (GetFiveGumballs10Id, 5));

        // 第一次买 5 个（10 -> 5），新货架仍必须保持左 [Get a Gumball (5), 1g]、右 [Get 5 Gumballs (5), 5g]
        var first5 = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[1]) });
        Assert.Null(first5.Error);
        Assert.Equal(5, CountOwnedItems(run));
        Assert.Equal(45, GetGold(run));
        AssertSplitSpawnThenDeal(
            run,
            first5,
            expectedSpawnCount: 5,
            expectedNewShelfTemplates: [(GetOneGumball5Id, 1), (GetFiveGumballs5Id, 5)]);

        // 第二次再买 5 个（5 -> 0），实给第 6..10 个并结束事件
        var second5 = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[1]) });
        Assert.Null(second5.Error);
        Assert.Equal(10, CountOwnedItems(run));
        Assert.Equal(40, GetGold(run));
        Assert.NotEqual(GumballMachineEventId, run.CurrentEncounterId);
    }

    // ── Bug 5-B：手牌+仓库剩余空间不足时的溢出折卖与零卖价等比退费 ────────────────

    [Fact(DisplayName = "Bug5B_GumballMachine_TightBoardSpace_OverflowNeverSilentlyDrainsGold_AndSplitsCleanly")]
    public void Bug5B_GumballMachine_TightBoardSpace_OverflowNeverSilentlyDrainsGold_AndSplitsCleanly()
    {
        var run = CreateDay3Run("bug5b_tight_space", gold: 30, seed: 4242);
        var eng = CreateEngine(run);
        Assert.Null(eng.StartRun().Error);
        UnlockAllHandSlotsAndSetGold(run, 30);

        // 将手牌与仓库填至总计仅剩 2 个空位（Hand 10/10 满 + Stash 8/10 -> 恰好 2 格空位）
        FillBoardLeavingExactFreeSlots(run, freeSlotsTotal: 2);
        Assert.Equal(2, CountTotalFreeSlots(run));

        EnterGumballMachine(eng, run);

        // 第 1 次买 1 个（1g）：落入倒数第 2 个空位 -> 仅剩 1 格空位，扣 1g -> 剩 29g
        var buy1 = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
        Assert.Null(buy1.Error);
        Assert.Equal(1, CountTotalFreeSlots(run));
        Assert.Equal(29, GetGold(run));
        AssertSplitSpawnThenDeal(run, buy1, expectedSpawnCount: 1, expectedNewShelfTemplates: [(GetOneGumball9Id, 1), (GetFiveGumballs9Id, 5)]);

        // 第 2 次点「买 5 个」（5g），此时仅剩 1 格空位：
        // 1 颗正常落入最后空位，其余 4 颗不得静默白吞并扣满 5g —— 至少返还 4g（若命中高卖价券则按权威卖价入账），实际净花 <= 1g！
        var buy5 = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[1]) });
        Assert.Null(buy5.Error);
        Assert.Equal(0, CountTotalFreeSlots(run));
        int goldAfterBuy5 = GetGold(run);
        Assert.True(goldAfterBuy5 >= 28, $"仅 1 空位买 5 颗不应白扣 5g，预期金币 >= 28，实际 {goldAfterBuy5}");
        AssertSplitSpawnThenDeal(run, buy5, expectedSpawnCount: 1, expectedNewShelfTemplates: [(GetOneGumball4Id, 1)]);

        // 第 3 次在 0 空位下点「买 1 个」（1g）：0 落位 + 1 溢出全额退回/折卖，绝不白扣金币
        int goldBeforeZeroSlot = GetGold(run);
        var buyAtFull = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
        Assert.Null(buyAtFull.Error);
        Assert.Equal(0, CountTotalFreeSlots(run));
        Assert.True(GetGold(run) >= goldBeforeZeroSlot, $"0 空位买 1 颗不应白亏金币：前={goldBeforeZeroSlot} 后={GetGold(run)}");
        Assert.Single(run.SelectionSet);
        Assert.Equal(GetOneGumball3Id, RunState.ResolveCoreTemplateId(run.Cards[run.SelectionSet[0]]));
    }

    [Fact(DisplayName = "Bug5B_PeerPaidAndFreeSpawnSteps_OverflowAutoSellAndZeroFreeGoldExploit")]
    public void Bug5B_PeerPaidAndFreeSpawnSteps_OverflowAutoSellAndZeroFreeGoldExploit()
    {
        // 1. 吃巧克力大赛 Deluxe Chocolate Bars（5g 生 5 根 SellPrice=0 银巧克力）：仅剩 2 格时落 2 根并退 3g（净花 2g）
        {
            var run = CreateDay3Run("bug5b_deluxe_choco", gold: 20, seed: 5151);
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);
            UnlockAllHandSlotsAndSetGold(run, 20);
            FillBoardLeavingExactFreeSlots(run, freeSlotsTotal: 2);

            var stepEntry = InjectDirectStep(run, DeluxeChocolateBarsStepId, buyPrice: 5);
            var res = ExecuteStepDirectly(run, stepEntry);
            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(0, CountTotalFreeSlots(run));
            Assert.Equal(18, GetGold(run)); // -5g + 3g 等比退费 = 18g
            Assert.Contains(res.ChangeLogs, log => log.StartsWith("OverflowPaidRefund:3/5:+3g", StringComparison.Ordinal));
        }

        // 2. 免费 0 卖价步骤 Basic Chocolate Bars（0g 生 2 根 SellPrice=0 铜巧克力）：0 空位下严禁刷金（净得 0g）
        {
            var run = CreateDay3Run("bug5b_basic_choco_no_exploit", gold: 10, seed: 5252);
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);
            UnlockAllHandSlotsAndSetGold(run, 10);
            FillBoardLeavingExactFreeSlots(run, freeSlotsTotal: 0);

            var stepEntry = InjectDirectStep(run, BasicChocolateBarsStepId, buyPrice: 0);
            var res = ExecuteStepDirectly(run, stepEntry);
            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(10, GetGold(run)); // 免费 0 卖价不可刷钱
        }

        // 3. 付费多卡步骤 Get 5 Gumballs (5)（S21 Regular Set 已删除，改为现存 5g 产出 5 卡步骤）：仅剩 1 空位时 1 张落位 + 4 张溢出走 OverflowAutoSell / 等比退费
        {
            var run = CreateDay3Run("bug5b_regular_set", gold: 20, seed: 5353);
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);
            UnlockAllHandSlotsAndSetGold(run, 20);
            FillBoardLeavingExactFreeSlots(run, freeSlotsTotal: 1);

            var stepEntry = InjectDirectStep(run, GetFiveGumballs5Id, buyPrice: 5);
            var res = ExecuteStepDirectly(run, stepEntry);
            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(0, CountTotalFreeSlots(run));
            Assert.Contains(res.ChangeLogs, log => log.StartsWith("OverflowAutoSell:", StringComparison.Ordinal));
            Assert.True(GetGold(run) > 15, $"Get 5 Gumballs (5) 溢出卡应走折卖/等比退费入账，预期金币 > 15，实际 {GetGold(run)}");
        }
    }

    [Fact(DisplayName = "Bug5A_AllDbStepsWithSpawnAndReplaceDeal_NeverMixCardSpawnedAndCardDealtInOneFrame")]
    public void Bug5A_AllDbStepsWithSpawnAndReplaceDeal_NeverMixCardSpawnedAndCardDealtInOneFrame()
    {
        // 全库巡检所有同时包含 TActionGameSpawnCards + TActionGameDealCards(Replace) 的 EncounterStep（应至少覆盖口香糖机 14 步及同类事件共 21 张）
        var mixedSteps = new List<BazaarCore.Models.CardTemplate>();
        foreach (var tpl in Fx.Repo.CardsById.Values.Where(c => c.Type == "EncounterStep" && c.Abilities != null))
        {
            bool hasSpawn = false;
            bool hasDealReplace = false;
            foreach (var ab in tpl.Abilities!.Values)
            {
                if (ab.Action == null) continue;
                string json = JsonSerializer.Serialize(ab.Action, GameDatabaseLoader.JsonOptions);
                if (json.Contains("TActionGameSpawnCards", StringComparison.Ordinal))
                    hasSpawn = true;
                if (json.Contains("TActionGameDealCards", StringComparison.Ordinal) &&
                    json.Contains("\"Replace\"", StringComparison.OrdinalIgnoreCase))
                    hasDealReplace = true;
            }
            if (hasSpawn && hasDealReplace)
                mixedSteps.Add(tpl);
        }

        Assert.True(mixedSteps.Count >= 14, $"应至少覆盖 14 张口香糖机步骤与同类事件，实际扫描到 {mixedSteps.Count} 张");

        // 逐一直接放入遭遇货架在 RunEngine 执行，验证凡同时产出 CardSpawned/PlayerSkillEquipped 与 CardDealt 的步骤一律被拆分为纯净双包
        int verifiedSplitCount = 0;
        foreach (var stepTpl in mixedSteps)
        {
            var run = CreateDay3Run("bug5_peer_" + stepTpl.Id[..8], gold: 100, seed: 9001);
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);
            UnlockAllHandSlotsAndSetGold(run, 100);
            ClearPlayerItems(run);

            run.State = ERunState.Encounter;
            run.CurrentEncounterId = GumballMachineEventId;
            run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = false,
                CanExit = true,
            };
            run.SelectionSet.Clear();

            var entry = InjectDirectStep(run, stepTpl.Id, buyPrice: 0);
            var outcome = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(entry.InstanceId) });
            if (outcome.Error != null)
                continue; // 需特定前提（如英雄/任务条件）的步骤跳过

            bool hasPreSplit = outcome.PreSplitGameSim != null;
            if (hasPreSplit)
            {
                Assert.DoesNotContain(outcome.PreSplitGameSim!.Events, e => e is GameSimEventCardDealt);
                var tailEvents = outcome.SecondaryGameSimEvents ?? outcome.Events;
                Assert.DoesNotContain(tailEvents, e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
                verifiedSplitCount++;
            }
            else
            {
                bool mixesInSingleFrame =
                    outcome.Events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped) &&
                    outcome.Events.Any(e => e is GameSimEventCardDealt);
                Assert.False(mixesInSingleFrame, $"步骤 {stepTpl.Id} ({stepTpl.InternalName}) 仍在单帧混发 CardSpawned 与 CardDealt！");
            }
        }

        Assert.True(verifiedSplitCount >= 14, $"至少全部 14 张口香糖机步骤应触发纯净双包拆分，实际触发 {verifiedSplitCount} 张");
    }

    // ── #20 闭环：挂起升级压栈与恢复弹栈保留 CurrentEncounterSeenTemplateIds ───────

    [Fact(DisplayName = "CarryOver20_SuspendedLevelUp_PreservesCurrentEncounterSeenTemplateIdsAcrossPushAndPop")]
    public void CarryOver20_SuspendedLevelUp_PreservesCurrentEncounterSeenTemplateIdsAcrossPushAndPop()
    {
        var run = new RunState
        {
            RunId = "carryover20_seen_ids",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 2,
            Hour = 2,
            RngSeed = 6060,
        };
        var eng = CreateEngine(run);
        Assert.Null(eng.StartRun().Error);

        Assert.Equal(ERunState.Choice, run.State);

        // 记录当前上下文已见模板集，并在手牌放置一张待售物品，预置 PendingLevelUp 后在 Choice 态卖卡触发 TryEnterSuspendedLevelUp
        const string seenA = "11111111-1111-1111-1111-111111111111";
        const string seenB = "22222222-2222-2222-2222-222222222222";
        run.CurrentEncounterSeenTemplateIds.Clear();
        run.CurrentEncounterSeenTemplateIds.Add(seenA);
        run.CurrentEncounterSeenTemplateIds.Add(seenB);

        var smallTpl = Fx.Repo.GetCard("6d6199b4-82a4-441d-9329-f4164737ac6b")!; // Red Gumball
        string sellItemId = "itm_sell_trigger_lv";
        var sellCore = new CardInstance(smallTpl, CardTier.Bronze, null, sellItemId);
        Assert.True(run.HandGrid.TryAddAuto(sellCore));
        run.Cards[sellItemId] = new RunState.CardEntry
        {
            InstanceId = sellItemId,
            TemplateId = Guid.Parse(smallTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = (EContainerSocketId)sellCore.StartSlot,
            CoreCard = sellCore,
        };

        run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, 8);
        run.PendingLevelUps = 1;
        var sellOut = eng.Handle(new SellCardCommand { InstanceId = new InstanceId(sellItemId) });
        Assert.Null(sellOut.Error);

        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.True(run.SuspendedStates.Count >= 1);
        var pushed = run.SuspendedStates.Peek();
        Assert.Contains(seenA, pushed.CurrentEncounterSeenTemplateIds);
        Assert.Contains(seenB, pushed.CurrentEncounterSeenTemplateIds);

        // 模拟在升级期间 CurrentEncounterSeenTemplateIds 被清空或改写
        run.CurrentEncounterSeenTemplateIds.Clear();
        run.CurrentEncounterSeenTemplateIds.Add("99999999-9999-9999-9999-999999999999");

        // 完成升级选卡并退出子奇遇，弹栈回到原 Encounter
        var pickLvOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) });
        Assert.Null(pickLvOut.Error);
        for (int guard = 0; guard < 5 && run.SuspendedStates.Count > 0; guard++)
        {
            if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.LevelUp)
                eng.Handle(new ExitCurrentStateCommand());
        }

        Assert.Empty(run.SuspendedStates);
        Assert.Contains(seenA, run.CurrentEncounterSeenTemplateIds);
        Assert.Contains(seenB, run.CurrentEncounterSeenTemplateIds);
        Assert.DoesNotContain("99999999-9999-9999-9999-999999999999", run.CurrentEncounterSeenTemplateIds);
    }

    [Fact(DisplayName = "Pygmalien_Lv5To6_CandyAndCoinCollector_AllTiersAndSpaceScenarios_WorkCleanly")]
    public void Pygmalien_Lv5To6_CandyAndCoinCollector_AllTiersAndSpaceScenarios_WorkCleanly()
    {
        const string candySilverId = "5b15c6d9-ce41-44d7-bb8a-6aebf60383cc";
        const string chocolateBarId = "1a3d4cde-333c-4936-b147-263d73f6d200";
        var tpl = Fx.Repo.GetCard(candySilverId);
        Assert.NotNull(tpl);

        // 1. 校验猪 5 升 6（TargetLv=6 -> DB Id=5）的升级表确含 Candy Collector (Silver)，且在资产白名单与简中翻译内
        var lv5Entry = Fx.LevelUps.GetEntryForTargetLevel(6);
        Assert.NotNull(lv5Entry);
        Assert.Contains(lv5Entry!.Groups, g => g.CardIds.Contains(candySilverId, StringComparer.OrdinalIgnoreCase));
        Assert.True(Fx.Pool.IsPlayerSpawnableId(candySilverId, allowGuidOnly: true));

        // 2. 校验猪 4 档 Candy Collector + 4 档 Coin Collector 均按预期品阶生成 5 件对应物品
        (string Id, ETier ExpectedTier)[] collectors =
        [
            ("b43b3aab-b64e-4a37-a3b1-e8143b626cf3", ETier.Bronze),
            ("5b15c6d9-ce41-44d7-bb8a-6aebf60383cc", ETier.Silver),
            ("1c35aafb-c4f0-48f1-8f73-523687366e26", ETier.Gold),
            ("680a72b5-0f42-42d8-a183-a3267651d77f", ETier.Diamond),
            ("4f5ce836-a555-4906-82d2-7bdb61fd3b55", ETier.Bronze),
            ("8ed16f5c-ee20-4cc9-acec-c84831701b6b", ETier.Silver),
            ("92b623d7-774e-4360-a196-0ada932138e9", ETier.Gold),
            ("d51be6d6-8cd6-4a82-8a00-fdf309166aac", ETier.Diamond),
        ];
        foreach (var (cid, expTier) in collectors)
        {
            var cTpl = Fx.Repo.GetCard(cid);
            Assert.NotNull(cTpl);
            var cRun = new RunState
            {
                RunId = "collector_" + cid[..8],
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = EHero.Pygmalien,
                Day = 5,
                Hour = 2,
                RngSeed = 5060,
            };
            var cEng = CreateEngine(cRun);
            Assert.Null(cEng.StartRun().Error);
            UnlockAllHandSlotsAndSetGold(cRun, 30);
            ClearPlayerItems(cRun);
            cRun.State = ERunState.LevelUp;
            cRun.SelectionSet.Clear();
            cRun.SelectionRules = new TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = true, CanExit = true };
            cRun.SelectionsMadeInCurrentContext = 0;
            cRun.CurrentMaxSelections = 1;

            var cShop = new ShopEngine(cRun, Fx.Pool, Fx.Repo);
            var cInst = new CardInstance(cTpl!, ShopEngine.ToCoreTier(expTier), null, "enc_col");
            var cEntry = cShop.CreateEntryFromCoreInstance(cInst, isFree: true, explicitInstanceId: "enc_col");
            cRun.Cards[cEntry.InstanceId] = cEntry;
            cRun.SelectionSet.Add(cEntry.InstanceId);

            var cOut = cEng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId("enc_col") });
            Assert.Null(cOut.Error);
            var owned = cRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item).ToList();
            Assert.Equal(5, owned.Count);
            Assert.All(owned, item => Assert.Equal(expTier, item.Tier));
        }

        // 3. 覆盖空盘/满手牌入仓库/恰好 5 格/仅剩 2 格/全满/已持钻石同类卡/重连恢复/万物附魔/无压栈直推 9 组真实场景
        var scenarios = new (string Name, int HandFill, int StashFill, bool PreOwnAll5, bool ResumeSnapshot, bool SuspendedChoice, CustomRunRuleSet? Rules)[]
        {
            ("EmptyBoard_SuspendedChoice", 0, 0, false, false, true, null),
            ("FullHand10_EmptyStash_SuspendedChoice", 10, 0, false, false, true, null),
            ("Hand8_Stash7_Exact5Free", 8, 7, false, false, true, null),
            ("FullHand10_Stash8_Only2Free", 10, 8, false, false, true, null),
            ("FullHand10_FullStash10_0Free", 10, 10, false, false, true, null),
            ("AlreadyOwnsAll5Candy_Diamond", 5, 0, true, false, true, null),
            ("SnapshotResumed_OnLevelUp", 6, 0, false, true, true, null),
            ("AllEnchanted_CrossHeroMayhem", 4, 0, false, false, true, new CustomRunRuleSet { SpecialModeId = ESpecialModeId.CrossHeroMayhem, MutatorIds = [MutatorCatalog.AllEnchanted] }),
            ("NoSuspended_AdvanceHour", 10, 0, false, false, false, null),
        };

        string[] candyIds = [chocolateBarId, "73998555-1f68-440b-b28f-84c0f9f07579", "acbddaec-41a7-452e-b4aa-357e75553d55", "6d6199b4-82a4-441d-9329-f4164737ac6b", "d0a15bf6-fc3a-47c5-84c5-7c34c6996598"];
        var dummyTpl = Fx.Repo.CardsById.Values.First(c => c.Type == "Item" && c.Size == "Small" && !candyIds.Contains(c.Id));

        foreach (var sc in scenarios)
        {
            var run = new RunState
            {
                RunId = "pyg_lv6_" + sc.Name,
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = EHero.Pygmalien,
                Day = 5,
                Hour = 2,
                RngSeed = 5060,
                CustomRules = sc.Rules?.CloneNormalized() ?? new CustomRunRuleSet(),
            };
            var eng = CreateEngine(run);
            Assert.Null(eng.StartRun().Error);
            UnlockAllHandSlotsAndSetGold(run, 30);
            ClearPlayerItems(run);

            for (int i = 0; i < sc.HandFill; i++)
            {
                var useTpl = sc.PreOwnAll5 && i < candyIds.Length ? Fx.Repo.GetCard(candyIds[i])! : dummyTpl;
                var tier = sc.PreOwnAll5 ? CardTier.Diamond : CardTier.Bronze;
                string iid = $"h_{i}";
                var ci = new CardInstance(useTpl, tier, null, iid) { StartSlot = i };
                Assert.True(run.HandGrid.TryPlaceOrShift(ci, i));
                run.Cards[iid] = new RunState.CardEntry { InstanceId = iid, TemplateId = Guid.Parse(useTpl.Id), Type = ECardType.Item, Size = ECardSize.Small, Tier = sc.PreOwnAll5 ? ETier.Diamond : ETier.Bronze, Owner = ECombatantId.Player, Section = EInventorySection.Hand, Socket = (EContainerSocketId)i, CoreCard = ci };
            }
            for (int i = 0; i < sc.StashFill; i++)
            {
                string iid = $"s_{i}";
                var ci = new CardInstance(dummyTpl, CardTier.Bronze, null, iid) { StartSlot = i };
                Assert.True(run.StashGrid.TryPlaceOrShift(ci, i));
                run.Cards[iid] = new RunState.CardEntry { InstanceId = iid, TemplateId = Guid.Parse(dummyTpl.Id), Type = ECardType.Item, Size = ECardSize.Small, Tier = ETier.Bronze, Owner = ECombatantId.Player, Section = EInventorySection.Stash, Socket = (EContainerSocketId)i, CoreCard = ci };
            }

            if (sc.SuspendedChoice)
            {
                run.SuspendedStates.Push(new SuspendedStateSnapshot
                {
                    State = ERunState.Choice,
                    SelectionSet = new List<string>(),
                    SelectionRules = new TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = true, CanExit = false },
                });
            }

            run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 6);
            run.State = ERunState.LevelUp;
            run.SelectionSet.Clear();
            run.SelectionRules = new TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = true, CanExit = true };
            run.SelectionsMadeInCurrentContext = 0;
            run.CurrentMaxSelections = 1;

            var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
            var inst = new CardInstance(tpl!, CardTier.Silver, null, "enc_candy_lv6");
            var entry = shop.CreateEntryFromCoreInstance(inst, isFree: true, explicitInstanceId: "enc_candy_lv6");
            run.Cards[entry.InstanceId] = entry;
            run.SelectionSet.Add(entry.InstanceId);

            if (sc.ResumeSnapshot)
            {
                string snap = RunSnapshotSerializer.Serialize(run, startSelectionDone: true, pendingLevelUp: false);
                run = RunSnapshotSerializer.Deserialize(snap, Fx.Repo)!;
                eng = CreateEngine(run);
            }

            int itemsBefore = CountOwnedItems(run);
            int expectedAdd = Math.Min(5, 20 - sc.HandFill - sc.StashFill);
            var outcome = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId("enc_candy_lv6") });
            Assert.Null(outcome.Error);

            int itemsAfter = CountOwnedItems(run);
            Assert.Equal(expectedAdd, itemsAfter - itemsBefore);

            var preEvs = outcome.PreSplitGameSim?.Events ?? outcome.Events;
            var spawnedEvs = preEvs.OfType<GameSimEventCardSpawned>().ToList();
            Assert.Equal(expectedAdd, spawnedEvs.Count);

            if (outcome.PreSplitGameSim != null)
            {
                foreach (var sp in spawnedEvs)
                {
                    Assert.True(outcome.PreSplitGameSim.Cards.TryGetValue(sp.InstanceId, out var wc));
                    Assert.Equal(ETier.Silver, wc!.Tier);
                }
            }

            // 验证售出生成的银级巧克力棒确实正确增加 +20 最大生命值
            if (sc.Name == "EmptyBoard_SuspendedChoice")
            {
                var choco = run.Cards.Values.FirstOrDefault(c =>
                    c.Owner == ECombatantId.Player &&
                    string.Equals(RunState.ResolveCoreTemplateId(c), chocolateBarId, StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(choco);
                int hpMaxBefore = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0);
                var sellOut = eng.Handle(new SellCardCommand { InstanceId = new InstanceId(choco!.InstanceId) });
                Assert.Null(sellOut.Error);
                int hpMaxAfter = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0);
                Assert.Equal(hpMaxBefore + 20, hpMaxAfter);
            }
        }
    }

    // ── 辅助方法 ──────────────────────────────────────────────────────────────────

    private static RunEngine CreateEngine(RunState run)
        => new(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, new PvpGhostPool());

    private static RunState CreateDay3Run(string runId, int gold, int seed) => new()
    {
        RunId = runId,
        GameModeId = Fx.Pool.DefaultGameModeId,
        Hero = EHero.Vanessa,
        Day = 3,
        Hour = 2,
        RngSeed = seed,
    };

    private static void UnlockAllHandSlotsAndSetGold(RunState run, int gold)
    {
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandSocketUnlockMask = run.UnlockedSlots;
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.StashGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
    }

    private static void ClearPlayerItems(RunState run)
    {
        var ownedItemIds = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            .Select(c => c.InstanceId)
            .ToList();
        foreach (string id in ownedItemIds)
            run.Cards.Remove(id);
        run.HandGrid.Cards.Clear();
        run.StashGrid.Cards.Clear();
    }

    private static void FillBoardLeavingExactFreeSlots(RunState run, int freeSlotsTotal)
    {
        ClearPlayerItems(run);
        var smallTpl = Fx.Repo.GetCard("6d6199b4-82a4-441d-9329-f4164737ac6b")!; // Red Gumball (Small, 1 slot)
        int totalCapacity = 20; // 10 Hand + 10 Stash
        int fillCount = Math.Clamp(totalCapacity - freeSlotsTotal, 0, totalCapacity);

        for (int i = 0; i < fillCount; i++)
        {
            bool inHand = i < 10;
            int slot = inHand ? i : i - 10;
            string instId = $"fill_{i}";
            var ci = new CardInstance(smallTpl, CardTier.Bronze, null, instId) { StartSlot = slot };
            if (inHand)
                Assert.True(run.HandGrid.TryPlaceOrShift(ci, slot));
            else
                Assert.True(run.StashGrid.TryPlaceOrShift(ci, slot));

            run.Cards[instId] = new RunState.CardEntry
            {
                InstanceId = instId,
                TemplateId = Guid.Parse(smallTpl.Id),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                Owner = ECombatantId.Player,
                Section = inHand ? EInventorySection.Hand : EInventorySection.Stash,
                Socket = (EContainerSocketId)slot,
                CoreCard = ci,
            };
        }
    }

    private static int CountTotalFreeSlots(RunState run)
        => run.HandGrid.CountFreeUnlockedSlots() + run.StashGrid.CountFreeUnlockedSlots();

    private static int CountOwnedItems(RunState run)
        => run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);

    private static int GetGold(RunState run)
        => run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);

    private static void EnterGumballMachine(RunEngine eng, RunState run)
    {
        var encCard = new RunState.CardEntry
        {
            InstanceId = "enc_gumball_" + Guid.NewGuid().ToString("N")[..6],
            TemplateId = Guid.Parse(GumballMachineEventId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
        };
        run.Cards[encCard.InstanceId] = encCard;
        run.SelectionSet.Add(encCard.InstanceId);

        var enterOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encCard.InstanceId) });
        Assert.Null(enterOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(GumballMachineEventId, run.CurrentEncounterId);
    }

    private static RunState.CardEntry InjectDirectStep(RunState run, string stepTemplateId, int buyPrice)
    {
        var coreTpl = Fx.Repo.GetCard(stepTemplateId)!;
        var entry = new RunState.CardEntry
        {
            InstanceId = "step_" + Guid.NewGuid().ToString("N")[..8],
            TemplateId = Guid.Parse(stepTemplateId),
            Type = ECardType.EncounterStep,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = ShopEngine.ParseTier(coreTpl.StartingTier),
        };
        if (buyPrice > 0)
            entry.Attributes[ECardAttributeType.BuyPrice] = buyPrice;
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Add(entry.InstanceId);
        return entry;
    }

    private static EncounterStepResult ExecuteStepDirectly(RunState run, RunState.CardEntry stepEntry)
    {
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
        var stepEngine = new EncounterStepEngine(run, Fx.Pool, Fx.Repo, shop);
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = false,
            CanExit = true,
        };
        return stepEngine.ExecuteStep(stepEntry);
    }

    private static void AssertLv2OfficialMilestones(RunState run, string context, bool allowCrossHeroInspired = false)
    {
        var cards = run.SelectionSet.Select(id => run.Cards[id]).ToList();
        var desc = string.Join(", ", cards.Select(c => $"{c.Type}:{c.Tier}:{Fx.Repo.GetCard(RunState.ResolveCoreTemplateId(c))?.InternalName ?? c.TemplateId.ToString()}"));
        int curLv = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);
        int maxAllowed = allowCrossHeroInspired ? 4 : 3;
        Assert.True(
            run.SelectionSet.Count >= 3 && run.SelectionSet.Count <= maxAllowed,
            $"[{context}] Level={curLv}, PendingLevelUps={run.PendingLevelUps}, 预期 3..{maxAllowed} 张 S21 Lv2 升级奖励，实际 {run.SelectionSet.Count} 张: [{desc}]");
        Assert.All(cards, c => Assert.Equal(ECardType.EncounterStep, c.Type));
        var tplIds = cards.Select(RunState.ResolveCoreTemplateId).ToList();
        bool hasEnchantedItemReward = tplIds.Contains(PipEnchantedItemRewardId, StringComparer.OrdinalIgnoreCase);
        bool hasPackage = tplIds.Any(id => Fx.Repo.GetCard(id)?.InternalName?.EndsWith("Package", StringComparison.OrdinalIgnoreCase) == true);
        bool hasSurpriseMe = tplIds.Any(id => Fx.Repo.GetCard(id)?.InternalName?.StartsWith("Pip - Surprise Me", StringComparison.OrdinalIgnoreCase) == true);
        Assert.True(
            hasEnchantedItemReward && hasPackage && hasSurpriseMe,
            $"[{context}] S21 Lv2 升级奖励必须包含 [Package, Pip - Enchanted Item Reward, Pip - Surprise Me]，实际为 [{desc}]");
    }

    private static void AssertShelfOrderAndPrices(RunState run, params (string TemplateId, int BuyPrice)[] expected)
    {
        Assert.Equal(expected.Length, run.SelectionSet.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            var entry = run.Cards[run.SelectionSet[i]];
            Assert.Equal(expected[i].TemplateId, RunState.ResolveCoreTemplateId(entry));
            Assert.Equal(expected[i].BuyPrice, entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1));
        }
    }

    private static void AssertSplitSpawnThenDeal(
        RunState run,
        RunEngine.Outcome outcome,
        int expectedSpawnCount,
        (string TemplateId, int BuyPrice)[] expectedNewShelfTemplates)
    {
        Assert.NotNull(outcome.PreSplitGameSim);
        Assert.NotNull(outcome.SecondaryGameSimEvents);
        Assert.NotEmpty(outcome.SecondaryGameSimEvents!);

        // 包 1：PreSplitGameSim
        var pkt1 = outcome.PreSplitGameSim!;
        Assert.Equal(expectedSpawnCount, pkt1.Events.Count(e => e is GameSimEventCardSpawned));
        Assert.DoesNotContain(pkt1.Events, e => e is GameSimEventCardDealt);
        Assert.Empty(pkt1.CurrentState?.SelectionSet ?? []);
        foreach (string newSelId in run.SelectionSet)
            Assert.False(pkt1.Cards.ContainsKey(newSelId), $"包 1 不得提前泄露新货架卡 {newSelId}");

        // 包 2：SecondaryGameSimEvents（按 GameServerEndpoints.cs:417 完全相同的 incremental: true 方式构包）
        var pkt2 = run.BuildFullGameSim(outcome.SecondaryGameSimEvents!, incremental: true);
        Assert.DoesNotContain(pkt2.Events, e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
        var dealtEvs = pkt2.Events.OfType<GameSimEventCardDealt>().ToList();
        Assert.Equal(expectedNewShelfTemplates.Length, dealtEvs.Count);
        Assert.Equal(expectedNewShelfTemplates.Length, pkt2.CurrentState?.SelectionSet?.Count ?? 0);

        for (int i = 0; i < expectedNewShelfTemplates.Length; i++)
        {
            string selId = pkt2.CurrentState!.SelectionSet[i];
            Assert.Equal(selId, dealtEvs[i].InstanceId);
            Assert.Equal(expectedNewShelfTemplates[i].TemplateId, dealtEvs[i].TemplateId);
            Assert.True(pkt2.Cards.TryGetValue(selId, out var wireCard), $"包 2 增量帧缺少新货架卡 {selId} 的完整 SimUpdateCard");
            Assert.True(
                wireCard!.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out var wireBpDelta),
                $"包 2 新货架卡 {selId} 缺少 BuyPrice 属性");
            Assert.Equal(EAttributeDeltaType.Update, wireBpDelta.DeltaType);
            Assert.Equal(expectedNewShelfTemplates[i].BuyPrice, wireBpDelta.Value);
        }

        AssertShelfOrderAndPrices(run, expectedNewShelfTemplates);
    }

    private static void AdvanceThroughOpeningStates(RunEngine eng, RunState run)
    {
        for (int guard = 0; guard < 20; guard++)
        {
            if (run.State == ERunState.Choice && run.PendingOpeningEventIds.Count == 0 && run.PendingHextechStage == 0)
                break;
            if (run.State == ERunState.LevelUp)
                break;
            if (run.SelectionSet.Count > 0)
            {
                string firstId = run.SelectionSet[0];
                var c = run.Cards[firstId];
                var r = c.Type switch
                {
                    ECardType.Skill => eng.Handle(new SelectSkillCommand { InstanceId = new InstanceId(firstId) }),
                    ECardType.Item => eng.Handle(new SelectItemCommand { InstanceId = new InstanceId(firstId) }),
                    _ => eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(firstId) }),
                };
                if (r.Error != null)
                    eng.Handle(new ExitCurrentStateCommand());
            }
            else if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
            {
                eng.Handle(new ExitCurrentStateCommand());
            }
            else
            {
                break;
            }
        }
    }
}
