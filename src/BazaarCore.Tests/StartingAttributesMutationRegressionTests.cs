using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// 专题一（初始属性与分层同步 SA-01 ~ SA-07 &amp; DoubleEconomy）完整回归测试套件。
/// 覆盖自定义起始属性（Income 10 / 0 / 25、Gold/Health/Prestige/Experience）、
/// 沙盒与买卡/融合/技能/作弊/重启/变形祭坛基础层收敛、缺 LastDerived 外部写入吸收与 mult==0 自定义兜底、
/// 首次光环防负基值、触底 0 防虚增与负乘区归零、战后永久增量 + OnFightEnded 防双算与 syncBoardDiffs:false 保鲜、
/// PlayerState 构造参数兼容、ShopEngine/EncounterStepEngine 临时 PlayerState 分层同步、
/// StartingIncome==0 含读档往返边界以及 DeclarativeGameModeHook / DoubleEconomy 防双算。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class StartingAttributesMutationRegressionTests
{
    private const string InvestInYourselfEncounterId = "f6430efe-8452-475b-8c8f-5d789b914a3f";
    private const string AtmItemId = "c926fac8-f9ba-4430-a01a-a71a32c501c7";
    private const string SignetRingItemId = "c9beb35d-e6c6-4e3a-ad2c-1d64db11be07";
    private const string OldBarrelItemId = "0585aba6-aee3-47f6-bd83-a29c56dc1fb1";

    private readonly ITestOutputHelper _out;

    public StartingAttributesMutationRegressionTests(ITestOutputHelper output) => _out = output;

    private static (RunState Run, RunEngine Engine) CreateAndStartRun(
        CustomRunRuleSet rules,
        EHero hero = EHero.Vanessa,
        int seed = 77001,
        ModRuntimeContext? modRuntimeContext = null,
        ServerModHost.RunModContext? runModContext = null)
    {
        var run = new RunState
        {
            RunId = "start_attr_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = SharedGameDataFixture.Shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules.CloneNormalized(),
            RngSeed = seed,
        };
        var engine = new RunEngine(
            run,
            SharedGameDataFixture.Shared.Pool,
            SharedGameDataFixture.Shared.CreateMonstersCopy(),
            SharedGameDataFixture.Shared.LevelUps,
            SharedGameDataFixture.Shared.Mode,
            SharedGameDataFixture.Shared.Repo,
            new PvpGhostPool(),
            archetypeIndex: SharedGameDataFixture.Shared.ArchetypeIndex,
            modRuntimeContext: modRuntimeContext,
            runModContext: runModContext);
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        return (run, engine);
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string templateId)
    {
        var poolTpl = SharedGameDataFixture.Shared.Pool.Get(templateId);
        var coreTpl = SharedGameDataFixture.Shared.Repo.GetCard(templateId);
        var entry = new RunState.CardEntry
        {
            InstanceId = "enc_" + Guid.NewGuid().ToString("N")[..8],
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ShopEngine.ParseTier(poolTpl?.StartingTier ?? coreTpl?.StartingTier),
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.State = ERunState.Choice;
        run.CurrentEncounterId = null;
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(entry.InstanceId);
        return entry;
    }

    private static RunState.CardEntry InjectShopCard(
        RunState run,
        string templateId,
        ETier tier = ETier.Bronze,
        int buyPrice = 4,
        ECardType cardType = ECardType.Item)
    {
        var poolTpl = SharedGameDataFixture.Shared.Pool.Get(templateId);
        var coreTpl = SharedGameDataFixture.Shared.Repo.GetCard(templateId)!;
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, "shp_" + Guid.NewGuid().ToString("N")[..8]);
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = cardType,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Owner = null,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, SharedGameDataFixture.Shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        entry.Attributes[ECardAttributeType.BuyPrice] = buyPrice;
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "shop_test";
        run.SelectionRules = new TSelectionContextRules { CanSelectMultiple = true, SelectionIsFree = false, CanExit = true };
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(entry.InstanceId);
        return entry;
    }

    private static RunState.CardEntry InjectSimpleMonsterCombat(RunState run)
    {
        var monsterCore = SharedGameDataFixture.Shared.Repo.CardsById.Values
            .First(c => c.Type == "CombatEncounter" && !string.IsNullOrEmpty(SharedGameDataFixture.Shared.Pool.Get(c.Id)?.MonsterTemplateId));
        var monsterEnc = SharedGameDataFixture.Shared.Pool.Get(monsterCore.Id)!;
        var cEntry = new RunState.CardEntry
        {
            InstanceId = "cmb_" + Guid.NewGuid().ToString("N")[..8],
            TemplateId = Guid.Parse(monsterEnc.Id),
            Type = ECardType.CombatEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(cEntry, monsterEnc, SharedGameDataFixture.Shared.Repo.GetCard(monsterEnc.Id));
        run.State = ERunState.Choice;
        run.Hour = 3;
        run.Cards[cEntry.InstanceId] = cEntry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(cEntry.InstanceId);
        return cEntry;
    }

    private static RuleNode ParseRuleNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json)!;

    [Fact]
    public void StartingIncome10_AllStandardPathsAndHeroes_PreservesCustomBase()
    {
        // 1. 商店购买青铜 ATM（购买触发 +1 Income）
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 10, StartingGold = 50 }, seed: 77101);
            var atmEntry = InjectShopCard(run, AtmItemId, ETier.Bronze, buyPrice: 4);
            var o = engine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(atmEntry.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_3 }
            });
            Assert.Null(o.Error);
            Assert.Equal(11, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(11.0, run.BasePlayerAttributes["Income"]);
        }

        // 2. 购买/移入背包/出售青铜 Signet Ring（+1 Income 光环）
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 10, StartingGold = 50 }, seed: 77102);
            var ringEntry = InjectShopCard(run, SignetRingItemId, ETier.Bronze, buyPrice: 4);
            Assert.Null(engine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(ringEntry.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_3 }
            }).Error);
            Assert.Equal(11, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(10.0, run.BasePlayerAttributes["Income"]);

            Assert.Null(engine.Handle(new MoveItemCommand
            {
                InstanceId = new InstanceId(ringEntry.InstanceId),
                Section = EInventorySection.Stash,
                TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_0 }
            }).Error);
            Assert.Equal(11, run.PlayerAttributes[EPlayerAttributeType.Income]);

            Assert.Null(engine.Handle(new SellCardCommand { InstanceId = new InstanceId(ringEntry.InstanceId) }).Error);
            Assert.Equal(10, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(10.0, run.BasePlayerAttributes["Income"]);
        }

        // 3. PvE 战斗中 Old Barrel 触发永久 +2 Income，战后同步与后续 +1 保持一致
        {
            var barrelTpl = SharedGameDataFixture.Shared.Repo.GetCard(OldBarrelItemId)!;
            var rules = new CustomRunRuleSet
            {
                StartingIncome = 10,
                StartingHealth = 1000,
                StartingItems = new List<PresetCardSpec> { new() { TemplateId = barrelTpl.Id, Tier = "Gold" } }
            };
            var (run, engine) = CreateAndStartRun(rules, seed: 77103);
            var cEntry = InjectSimpleMonsterCombat(run);
            var oCombat = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(cEntry.InstanceId) });
            Assert.Null(oCombat.Error);
            Assert.NotNull(oCombat.Combat);
            int postCombatIncome = run.PlayerAttributes[EPlayerAttributeType.Income];
            Assert.True(postCombatIncome >= 10);
            Assert.Equal((double)postCombatIncome, run.BasePlayerAttributes["Income"]);

            var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            Assert.Equal(postCombatIncome + 1, run.PlayerAttributes[EPlayerAttributeType.Income]);
        }

        // 4. 存档往返 + 旧存档缺失 BasePlayerAttributes 迁移后 +1 Income
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 10 }, seed: 77104);
            string json = RunSnapshotSerializer.Serialize(run, startSelectionDone: engine.StartSelectionDone, pendingLevelUp: run.PendingLevelUp);
            var node = JsonNode.Parse(json)!.AsObject();
            node.Remove("BasePlayerAttributes");
            string legacyJson = node.ToJsonString();

            Assert.True(RunSnapshotSerializer.TryDeserialize(legacyJson, SharedGameDataFixture.Shared.Repo, out var restored, out _));
            var restoredEngine = new RunEngine(
                restored!,
                SharedGameDataFixture.Shared.Pool,
                SharedGameDataFixture.Shared.CreateMonstersCopy(),
                SharedGameDataFixture.Shared.LevelUps,
                SharedGameDataFixture.Shared.Mode,
                SharedGameDataFixture.Shared.Repo,
                new PvpGhostPool());
            var enc = InjectChoiceEncounter(restored!, InvestInYourselfEncounterId);
            Assert.Null(restoredEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            Assert.Equal(11, restored!.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(11.0, restored.BasePlayerAttributes["Income"]);
        }

        // 5. 全 8 英雄开局 StartingIncome = 10 后 +1 -> 11
        foreach (var hero in new[] { EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Mak, EHero.Stelle, EHero.Jules, EHero.Karnok, EHero.Hero8 })
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 10 }, hero: hero, seed: 77200 + (int)hero);
            Assert.Equal(10, run.PlayerAttributes[EPlayerAttributeType.Income]);
            var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            Assert.Equal(11, run.PlayerAttributes[EPlayerAttributeType.Income]);
        }

        // 6. Hour 5 -> Hour 6 推进后 +1 -> 11
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 10, StartingGold = 15 }, seed: 77106);
            run.Day = 1;
            run.Hour = 5;
            var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            Assert.Equal(11, run.PlayerAttributes[EPlayerAttributeType.Income]);
        }
    }

    [Fact]
    public void StartingIncome_ZeroAndTwentyFive_MutationsAndSA06Boundaries()
    {
        // A. StartingIncome = 0：全链路不夹紧为 1，也不被锦标赛 AI / 快照序列化重置回 5
        {
            var rulesZero = new CustomRunRuleSet { StartingIncome = 0, StartingGold = 20 };
            var (run, engine) = CreateAndStartRun(rulesZero, seed: 77301);
            Assert.Equal(0, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(0.0, run.BasePlayerAttributes["Income"]);

            // SA-06: BuildLockedPvpBoardSnapshot 不应把 0 夹紧为 1
            var buildLockedMethod = typeof(RunEngine).GetMethod("BuildLockedPvpBoardSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var lockedBoard = Assert.IsType<LockedPvpBoard>(buildLockedMethod.Invoke(engine, null));
            Assert.Equal(0, lockedBoard.Income);

            // SA-06: BuildPlayerStateFromLockedBoard 降级保底分支不应把 0 夹紧为 1
            var corruptedBoard = lockedBoard with { RunSnapshotJson = "{invalid-json" };
            var buildFromLockedMethod = typeof(RunEngine).GetMethod("BuildPlayerStateFromLockedBoard", BindingFlags.Instance | BindingFlags.NonPublic)!;
            object?[] args = { corruptedBoard, "opponent", "opp_", null, null };
            var fallbackPs = Assert.IsType<PlayerState>(buildFromLockedMethod.Invoke(engine, args));
            Assert.Equal(0, fallbackPs.Income);

            // SA-06: ApplyTournamentRulesToAiBot 在 StartingIncome == 0 时必须同步为 0（而非跳过保留默认 5）
            var aiBot = new PlayerState("ai", "AI", "Vanessa", 300, 20, 15, unlockedHandSlots: 10, initialIncome: 5);
            var applyAiMethod = typeof(RunEngine).GetMethod("ApplyTournamentRulesToAiBot", BindingFlags.Instance | BindingFlags.NonPublic)!;
            applyAiMethod.Invoke(engine, new object?[] { aiBot, rulesZero });
            Assert.Equal(0, aiBot.Income);

            // SA-06 (审计新增): RunSnapshotSerializer 对手 OpponentAttributes[Income] == 0 读档往返不强行覆写为 5
            run.OpponentAttributes = RunState.CreateDefaultCombatantAttributes(300, 300, prestige: 20, level: 1, gold: 10, income: 0);
            string snapJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: engine.StartSelectionDone);
            Assert.True(RunSnapshotSerializer.TryDeserialize(snapJson, SharedGameDataFixture.Shared.Repo, out var restoredOppZero, out _));
            Assert.Equal(0, restoredOppZero!.OpponentAttributes[EPlayerAttributeType.Income]);

            // SA-06: StartingIncome = 0 跨天发薪不误发金币，随后 +1 精确变 1
            run.Day = 1;
            run.Hour = 6;
            var dayEvents = new List<IGameSimEvent>();
            var advanceDayMethod = typeof(RunEngine).GetMethod("AdvanceHourOrDay", BindingFlags.Instance | BindingFlags.NonPublic)!;
            advanceDayMethod.Invoke(engine, new object[] { dayEvents, true });
            Assert.Equal(20, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.DoesNotContain(dayEvents, e => e is GameSimEventPlayerIncomeGained);

            var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            Assert.Equal(1, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(1.0, run.BasePlayerAttributes["Income"]);
        }

        // B. StartingIncome = 25：+1 变 26，跨天发薪精确发放 26 金币
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 25, StartingGold = 10 }, seed: 77302);
            Assert.Equal(25, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(25.0, run.BasePlayerAttributes["Income"]);

            var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            Assert.Equal(26, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(26.0, run.BasePlayerAttributes["Income"]);

            run.Day = 1;
            run.Hour = 6;
            int goldBeforeDay = run.PlayerAttributes[EPlayerAttributeType.Gold];
            var dayEvents = new List<IGameSimEvent>();
            var advanceDayMethod = typeof(RunEngine).GetMethod("AdvanceHourOrDay", BindingFlags.Instance | BindingFlags.NonPublic)!;
            advanceDayMethod.Invoke(engine, new object[] { dayEvents, true });
            Assert.Equal(goldBeforeDay + 26, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.Contains(dayEvents, e => e is GameSimEventPlayerIncomeGained { Amount: 26 });
        }
    }

    [Fact]
    public void AllStartingAttributes_CustomValues_PreservedAcrossStartAndMutations()
    {
        var rules = new CustomRunRuleSet
        {
            StartingHealth = 550,
            StartingGold = 40,
            StartingIncome = 12,
            StartingPrestige = 30,
            StartingExperience = 4,
        };
        var (run, engine) = CreateAndStartRun(rules, seed: 77401);

        Assert.Equal(550, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
        Assert.Equal(550, run.PlayerAttributes[EPlayerAttributeType.Health]);
        Assert.Equal(40, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(12, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Equal(30, run.PlayerAttributes[EPlayerAttributeType.Prestige]);
        Assert.Equal(4, run.PlayerAttributes[EPlayerAttributeType.Experience]);

        Assert.Equal(550.0, run.BasePlayerAttributes["HealthMax"]);
        Assert.Equal(550.0, run.BasePlayerAttributes["Health"]);
        Assert.Equal(40.0, run.BasePlayerAttributes["Gold"]);
        Assert.Equal(12.0, run.BasePlayerAttributes["Income"]);
        Assert.Equal(30.0, run.BasePlayerAttributes["Prestige"]);
        Assert.Equal(4.0, run.BasePlayerAttributes["Experience"]);

        var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
        Assert.Equal(13, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Equal(550, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
        Assert.Equal(550, run.PlayerAttributes[EPlayerAttributeType.Health]);
        Assert.Equal(40, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(30, run.PlayerAttributes[EPlayerAttributeType.Prestige]);
    }

    [Fact]
    public void SA01_SandboxApplyStats_WithIncomeAndHealthMaxAura_UpdatesBaseLayerCleanly()
    {
        var goldenSafeTpl = SharedGameDataFixture.Shared.Repo.CardsById.Values
            .FirstOrDefault(c => c.Type == "Item" && string.Equals(c.InternalName, "Golden Safe", StringComparison.OrdinalIgnoreCase));
        var rules = new CustomRunRuleSet
        {
            StartingIncome = 5,
            StartingGold = 15,
            StartingHealth = 300,
            StartingItems = goldenSafeTpl != null
                ? new List<PresetCardSpec> { new() { TemplateId = goldenSafeTpl.Id, Tier = "Bronze" } }
                : new List<PresetCardSpec>()
        };
        var (run, engine) = CreateAndStartRun(rules, seed: 77501);
        run.PlayerAuraAdd["Income"] = 3.0;
        run.PlayerAuraAdd["Gold"] = 5.0;
        run.PlayerAuraAdd["HealthMax"] = 100.0;
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.HealthMax);
        Assert.Equal(8, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Equal(20, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(400, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);

        // 清空 LastDerived 模拟最苛刻的缓存缺失场景，经 SandboxEngineService.ApplyStatsToRun 修改全属性
        run.LastDerivedPlayerAttributes.Clear();
        var applyStatsMethod = typeof(SandboxEngineService).GetMethod("ApplyStatsToRun", BindingFlags.Static | BindingFlags.NonPublic)!;
        applyStatsMethod.Invoke(null, new object[]
        {
            run,
            new SandboxSetStatsRequest(
                Gold: 25,
                Income: 10,
                HealthMax: 800,
                Prestige: 35,
                Level: 3,
                Experience: 5)
        });

        Assert.Equal(10.0, run.BasePlayerAttributes["Income"]);
        Assert.Equal(13, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Equal(25.0, run.BasePlayerAttributes["Gold"]);
        Assert.Equal(30, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        // 先设 HealthMax（800 基础 + 100 光环 = 900 有效上限），再将 Health 对齐有效上限 900，不截断也不残血
        Assert.Equal(800.0, run.BasePlayerAttributes["HealthMax"]);
        Assert.Equal(900, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
        Assert.Equal(900.0, run.BasePlayerAttributes["Health"]);
        Assert.Equal(900, run.PlayerAttributes[EPlayerAttributeType.Health]);
        Assert.Equal(35.0, run.BasePlayerAttributes["Prestige"]);
        Assert.Equal(3.0, run.BasePlayerAttributes["Level"]);
        Assert.Equal(5.0, run.BasePlayerAttributes["Experience"]);

        // 经过 SyncAfterExternalMutation 后基础值保持稳定，不再回落为 5 或错算为 7
        var syncEvents = new List<IGameSimEvent>();
        engine.SyncAfterExternalMutation(syncEvents);
        Assert.Equal(10.0, run.BasePlayerAttributes["Income"]);
        Assert.Equal(800.0, run.BasePlayerAttributes["HealthMax"]);

        // 随后 +1 Income 精确从基础 10 升至 11
        var enc = InjectChoiceEncounter(run, InvestInYourselfEncounterId);
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
        Assert.Equal(11.0, run.BasePlayerAttributes["Income"]);
        _out.WriteLine($"[SA-01 Sandbox] BaseInc={run.BasePlayerAttributes["Income"]}, ShownInc={run.PlayerAttributes[EPlayerAttributeType.Income]}");
    }

    [Fact]
    public void SA01_BuyCardSkillFuseCheatRestartAndTransformPedestal_PreservesBaseLayerAndDefaultKeys()
    {
        var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingGold = 20, StartingIncome = 10, StartingPrestige = 20 }, seed: 77502);

        // 1. 带 +5 Gold 光环时买卡、二合一融合、买技能均只扣减基础层 Gold，绝不把光环烘烤进基础层
        run.PlayerAuraAdd["Gold"] = 5.0;
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
        Assert.Equal(20.0, run.BasePlayerAttributes["Gold"]);
        Assert.Equal(25, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        var simpleItem = SharedGameDataFixture.Shared.Repo.CardsById.Values
            .First(c => c.Type == "Item"
                     && c.Size == "Small"
                     && c.StartingTier == "Bronze"
                     && SharedGameDataFixture.Shared.Pool.IsPlayerSpawnableId(c.Id)
                     && c.Abilities.Count == 0
                     && c.Auras.Count == 0);

        var shopItem1 = InjectShopCard(run, simpleItem.Id, ETier.Bronze, buyPrice: 4);
        Assert.Null(engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shopItem1.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_3 }
        }).Error);
        Assert.Equal(16.0, run.BasePlayerAttributes["Gold"]);

        run.PlayerAuraAdd["Gold"] = 5.0;
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
        var shopItem2 = InjectShopCard(run, simpleItem.Id, ETier.Bronze, buyPrice: 4);
        Assert.Null(engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shopItem2.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_4 }
        }).Error);
        Assert.Equal(12.0, run.BasePlayerAttributes["Gold"]);

        run.PlayerAuraAdd["Gold"] = 5.0;
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
        var simpleSkill = SharedGameDataFixture.Shared.Repo.CardsById.Values
            .First(c => c.Type == "Skill"
                     && c.StartingTier == "Bronze"
                     && SharedGameDataFixture.Shared.Pool.IsPlayerSpawnableId(c.Id)
                     && c.Auras.Count == 0);
        var shopSkill = InjectShopCard(run, simpleSkill.Id, ETier.Bronze, buyPrice: 4, cardType: ECardType.Skill);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(shopSkill.InstanceId) }).Error);
        Assert.Equal(8.0, run.BasePlayerAttributes["Gold"]);

        // 2. 作弊指令（OnCheat gold / prestige）更新 BasePlayerAttributes
        run.PlayerAuraAdd["Gold"] = 5.0;
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
        Assert.Null(engine.Handle(new CheatCommand { Args = new List<string> { "gold", "50" } }).Error);
        Assert.Equal(50.0, run.BasePlayerAttributes["Gold"]);
        Assert.Equal(55, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        Assert.Null(engine.Handle(new CheatCommand { Args = new List<string> { "prestige", "18" } }).Error);
        Assert.Equal(18.0, run.BasePlayerAttributes["Prestige"]);
        Assert.Equal(18, run.PlayerAttributes[EPlayerAttributeType.Prestige]);

        // 3. 变形祭坛（TryApplyTransformPedestal）：带 +3 Income 当日修饰层且缺 LastDerived 时，祭坛 +2 Income 精准写入基础层
        run.PlayerDayAdd["Income"] = 3.0;
        run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
        run.LastDerivedPlayerAttributes.Clear();
        Assert.Equal(10.0, run.BasePlayerAttributes["Income"]);
        Assert.Equal(13, run.PlayerAttributes[EPlayerAttributeType.Income]);

        var ownedEntry = run.Cards.Values.First(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
        var behaviorNode = new RuleNode
        {
            Type = "TPedestalBehaviorTransform",
            SpawnContext = ParseRuleNode($$"""
            {
              "$type": "TSpawnContextQuery",
              "SelectionMethod": "Sequential",
              "Limit": { "$type": "TFixedValue", "Value": 1 },
              "Groups": [
                {
                  "$type": "TSpawnGroup",
                  "Limit": { "$type": "TFixedValue", "Value": 1 },
                  "Filters": [
                    { "$type": "TSpawnFilterIdList", "Ids": ["{{AtmItemId}}"] }
                  ]
                }
              ]
            }
            """),
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["inc_bonus"] = new AbilityDefinition
                {
                    Action = ParseRuleNode("""
                    {
                      "$type": "TActionPlayerModifyAttribute",
                      "AttributeType": "Income",
                      "Operation": "Add",
                      "Value": { "$type": "TFixedValue", "Value": 2 },
                      "Target": { "$type": "TTargetPlayerAbsolute", "TargetMode": "Self" }
                    }
                    """)
                }
            }
        };
        var pedestalMethod = typeof(RunEngine).GetMethod("TryApplyTransformPedestal", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pedOutcome = new RunEngine.Outcome();
        bool transformed = (bool)pedestalMethod.Invoke(engine, new object?[] { ownedEntry, ownedEntry.CoreCard!, behaviorNode, pedOutcome })!;
        Assert.True(transformed);
        Assert.Equal(12.0, run.BasePlayerAttributes["Income"]);
        Assert.Equal(15, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Contains(pedOutcome.Events, e => e is GameSimEventPlayerIncomeGained { Amount: 2 });

        // 4. OnCheat("restart")（审计新增）：重启后 15 项客户端默认属性键完整存在，不丢失 Shield/Joy/Burn/Poison/RageMax 等
        Assert.Null(engine.Handle(new CheatCommand { Args = new List<string> { "restart" } }).Error);
        var expectedDefaultKeys = new[]
        {
            EPlayerAttributeType.Health, EPlayerAttributeType.HealthMax, EPlayerAttributeType.Shield,
            EPlayerAttributeType.Joy, EPlayerAttributeType.Burn, EPlayerAttributeType.Poison,
            EPlayerAttributeType.HealthRegen, EPlayerAttributeType.Rage, EPlayerAttributeType.RageMax,
            EPlayerAttributeType.Tempo, EPlayerAttributeType.Gold, EPlayerAttributeType.Income,
            EPlayerAttributeType.Prestige, EPlayerAttributeType.Level, EPlayerAttributeType.Experience,
        };
        foreach (var k in expectedDefaultKeys)
            Assert.True(run.PlayerAttributes.ContainsKey(k), $"OnCheat(\"restart\") 后缺失默认玩家属性键 {k}");
        Assert.Equal(10, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Equal(20, run.PlayerAttributes[EPlayerAttributeType.Gold]);
    }

    [Fact]
    public void SA02_LayeredSyncEdges_MissingLastDerived_Fallback_FirstAura_ClampedZero_NegativeAdditiveMult()
    {
        // A. 缺 LastDerivedPlayerAttributes 且存在修饰层时，ApplyLayeredPlayerStateTo 吸收外部直写而非静默丢弃
        {
            var run = new RunState { CustomRules = new CustomRunRuleSet { StartingIncome = 5 } };
            run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 5);
            run.PlayerAuraAdd["Income"] = 3.0;
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
            Assert.Equal(8, run.PlayerAttributes[EPlayerAttributeType.Income]);

            run.LastDerivedPlayerAttributes.Clear();
            run.PlayerAttributes[EPlayerAttributeType.Income] = 10;

            var ps = new PlayerState("p1", "Player", "Vanessa");
            run.ApplyLayeredPlayerStateTo(ps);
            Assert.Equal(7.0, run.BasePlayerAttributes["Income"]);
            Assert.Equal(10.0, ps.GetAttribute("Income"));
        }

        // B. 缺 LastDerivedPlayerAttributes 且存在修饰层时，AdjustBasePlayerAttribute 先吸收外部直写再叠加增量
        {
            var run = new RunState { CustomRules = new CustomRunRuleSet { StartingIncome = 5 } };
            run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 5);
            run.PlayerAuraAdd["Income"] = 3.0;
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
            run.LastDerivedPlayerAttributes.Clear();
            run.PlayerAttributes[EPlayerAttributeType.Income] = 10;

            int afterPlusOne = run.AdjustBasePlayerAttribute(EPlayerAttributeType.Income, 1);
            Assert.Equal(8.0, run.BasePlayerAttributes["Income"]);
            Assert.Equal(11, afterPlusOne);
            Assert.Equal(11, run.PlayerAttributes[EPlayerAttributeType.Income]);
        }

        // C. BasePlayerAttributes 缺失且 effectiveMult == 0 时，ResolveFallbackBaseAttribute 尊重 CustomRules.Starting*（含 10 与 0）
        foreach (int startInc in new[] { 10, 0 })
        {
            var run = new RunState
            {
                CustomRules = new CustomRunRuleSet
                {
                    StartingIncome = startInc,
                    StartingHealth = 450,
                    StartingPrestige = 25,
                    StartingGold = 30,
                    StartingExperience = 4,
                }
            };
            run.BasePlayerAttributes.Clear();
            run.LastDerivedPlayerAttributes.Clear();

            foreach (var key in new[] { "Income", "HealthMax", "Prestige", "Gold", "Experience" })
                run.PlayerHourMult[key] = 0.0;

            var ps = new PlayerState("p1", "Player", "Vanessa");
            run.ApplyLayeredPlayerStateTo(ps);

            Assert.Equal((double)startInc, run.BasePlayerAttributes["Income"]);
            Assert.Equal(450.0, run.BasePlayerAttributes["HealthMax"]);
            Assert.Equal(25.0, run.BasePlayerAttributes["Prestige"]);
            Assert.Equal(30.0, run.BasePlayerAttributes["Gold"]);
            Assert.Equal(4.0, run.BasePlayerAttributes["Experience"]);
        }

        // D. (审计新增) !hasShown 首次挂光环（RerollCostModifier = -1，且 PlayerAttributes 尚无该键）绝不反推出 +1 抵消首次光环
        {
            var run = new RunState();
            run.PlayerAttributes.Remove(EPlayerAttributeType.RerollCostModifier);
            run.BasePlayerAttributes.Remove("RerollCostModifier");
            run.PlayerAuraAdd["RerollCostModifier"] = -1.0;

            var ps = new PlayerState("p1", "Player", "Vanessa");
            run.ApplyLayeredPlayerStateTo(ps);

            Assert.Equal(0.0, run.BasePlayerAttributes["RerollCostModifier"]);
            Assert.Equal(-1.0, ps.GetAttribute("RerollCostModifier"));
        }

        // E. (审计新增) 负向减益令 Gold 展示触底 0 后，反复 ApplyLayeredPlayerStateTo 绝不虚增 BasePlayerAttributes["Gold"]
        {
            var run = new RunState();
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 5);
            run.PlayerDayAdd["Gold"] = -20.0;
            int eff = run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
            Assert.Equal(0, eff);
            Assert.Equal(0, run.LastDerivedPlayerAttributes[EPlayerAttributeType.Gold]);

            for (int i = 0; i < 3; i++)
            {
                var ps = new PlayerState("p1", "Player", "Vanessa");
                run.ApplyLayeredPlayerStateTo(ps);
                Assert.Equal(5.0, run.BasePlayerAttributes["Gold"]);
                Assert.Equal(0, run.LastDerivedPlayerAttributes[EPlayerAttributeType.Gold]);
            }
        }

        // F. (审计新增) 负向加算乘区 AdditiveMult < -1.0 时统一归零不翻号（与 PlayerState.GetAttribute 一致）
        {
            var run = new RunState();
            run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 10);
            run.PlayerHourAdditiveMult["Income"] = -1.5;
            int eff = run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
            Assert.Equal(0, eff);

            var ps = new PlayerState("p1", "Player", "Vanessa");
            run.ApplyLayeredPlayerStateTo(ps);
            Assert.Equal(0.0, ps.GetAttribute("Income"));
            Assert.Equal(10.0, run.BasePlayerAttributes["Income"]);
        }
    }

    [Fact]
    public void SA03_PostCombatPermanentSync_OnFightEnded_GoldAuraIsolation_AndSyncBoardDiffsFalse()
    {
        // A. 战中永久增量 + OnFightEnded 同属性修改：刷新 CoreBuildBaseSnapshots 后绝不双算战中增量
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 10 }, seed: 77601);
            var buildCoreMethod = typeof(RunEngine).GetMethod("BuildCorePlayerFromRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var p1Core = Assert.IsType<PlayerState>(buildCoreMethod.Invoke(engine, null));
            Assert.Equal(10.0, p1Core.Attributes["Income"]);

            var permSync = new PostCombatPermanentSyncResult
            {
                PlayerAttributeDeltas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Income"] = 6.0,
                }
            };
            var combatEvents = new List<IGameSimEvent>();
            engine.ApplyPostCombatPermanentSync(p1Core, permSync, combatEvents);
            Assert.Equal(16.0, run.BasePlayerAttributes["Income"]);
            Assert.Equal(16.0, p1Core.Attributes["Income"]);

            // SA-03 核心步骤：战后、OnFightEnded 之前刷新基线快照
            run.RefreshCoreBuildBaseSnapshot(p1Core);

            // 模拟 OnFightEnded 又使 Income +2（p1Core.Attributes["Income"] 从 16 -> 18）
            p1Core.Attributes["Income"] = 18.0;
            var fightEndedBatch = new OutOfCombatBatchResult();
            fightEndedBatch.PlayerAttributeChanges.Add(new OutOfCombatPlayerAttributeChange
            {
                Attribute = "Income",
                PreviousValue = 16.0,
                CurrentValue = 18.0,
            });
            fightEndedBatch.PlayerAttributeDeltas["Income"] = 2.0;

            var applyBatchMethod = typeof(RunEngine).GetMethod("ApplyOutOfCombatBatch", BindingFlags.Instance | BindingFlags.NonPublic)!;
            applyBatchMethod.Invoke(engine, new object?[] { p1Core, fightEndedBatch, combatEvents, null, false, EExperienceType.Combat });

            Assert.Equal(18.0, run.BasePlayerAttributes["Income"]);
            Assert.Equal(18, run.PlayerAttributes[EPlayerAttributeType.Income]);
        }

        // B. 战前带有 Gold 修饰层时，战后同步 p1Core.Attributes["Gold"] 取自 BasePlayerAttributes，绝不将光环烘烤进基础层
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingGold = 20, StartingHealth = 1200 }, seed: 77602);
            run.PlayerAuraAdd["Gold"] = 5.0;
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
            Assert.Equal(20.0, run.BasePlayerAttributes["Gold"]);
            Assert.Equal(25, run.PlayerAttributes[EPlayerAttributeType.Gold]);

            var cEntry = InjectSimpleMonsterCombat(run);
            var monsterTpl = SharedGameDataFixture.Shared.Repo.GetCard(cEntry.TemplateId.ToString());
            int expectedCombatGoldReward = monsterTpl?.RewardCombatGold ?? 0;

            var oCombat = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(cEntry.InstanceId) });
            Assert.Null(oCombat.Error);

            run.PlayerAuraAdd.Remove("Gold");
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Gold);
            Assert.True(
                run.BasePlayerAttributes["Gold"] <= 20 + expectedCombatGoldReward,
                $"战后基础金币 {run.BasePlayerAttributes["Gold"]} 不应被战前 +5 Gold 光环污染（预期 <= {20 + expectedCombatGoldReward}）");
        }

        // C. (审计新增) ApplyOutOfCombatBatchWithDirty(..., syncBoardDiffs: false) 含当日修饰层且批次内直接升级加血时，
        // 绝不能用旧 ps 回刷带修饰层的 HealthMax/Income 并把最新 Health 错误下钳回旧上限
        {
            var (run, engine) = CreateAndStartRun(new CustomRunRuleSet { StartingHealth = 300, StartingIncome = 10 }, seed: 77603);
            run.PlayerDayAdd["HealthMax"] = 50.0;
            run.PlayerDayAdd["Income"] = 3.0;
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.HealthMax);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
            Assert.Equal(350, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
            Assert.Equal(350, run.PlayerAttributes[EPlayerAttributeType.Health]);
            Assert.Equal(13, run.PlayerAttributes[EPlayerAttributeType.Income]);

            var buildCoreMethod = typeof(RunEngine).GetMethod("BuildCorePlayerFromRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var ps = Assert.IsType<PlayerState>(buildCoreMethod.Invoke(engine, null));

            // 构造一个带 Level +1 的手工批次（会走 ApplyDirectLevelUps 提升 _run.BasePlayerAttributes["HealthMax"]，但未修改旧 ps.Attributes["HealthMax"]）
            var batch = new OutOfCombatBatchResult();
            batch.PlayerAttributeChanges.Add(new OutOfCombatPlayerAttributeChange
            {
                Attribute = "Level",
                PreviousValue = 1.0,
                CurrentValue = 2.0,
            });
            batch.PlayerAttributeChanges.Add(new OutOfCombatPlayerAttributeChange
            {
                Attribute = "Income",
                PreviousValue = 13.0,
                CurrentValue = 15.0,
            });

            var evs = new List<IGameSimEvent>();
            var applyBatchMethod = typeof(RunEngine).GetMethod("ApplyOutOfCombatBatch", BindingFlags.Instance | BindingFlags.NonPublic)!;
            applyBatchMethod.Invoke(engine, new object?[] { ps, batch, evs, null, false, EExperienceType.Item });

            // 升级带来基础 HealthMax 增加（至少 > 300），syncBoardDiffs:false 收尾不应被旧 ps 回刷为 350，且 Health 精确对齐新有效上限
            Assert.True(run.BasePlayerAttributes["HealthMax"] > 300.0);
            Assert.Equal((int)Math.Round(run.BasePlayerAttributes["HealthMax"] + 50.0), run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
            Assert.Equal(run.PlayerAttributes[EPlayerAttributeType.HealthMax], run.PlayerAttributes[EPlayerAttributeType.Health]);
            Assert.Equal(12.0, run.BasePlayerAttributes["Income"]);
            Assert.Equal(15, run.PlayerAttributes[EPlayerAttributeType.Income]);
        }
    }

    [Fact]
    public void SA04_PlayerStateConstructorInitialIncomeAndSandboxSlotMask()
    {
        // 1. 旧 3~7 参默认构造 100% 兼容
        var defaultPs = new PlayerState("p0", "Default", "Vanessa");
        Assert.Equal(GameDefaults.StartingHealth, defaultPs.HealthMax);
        Assert.Equal(GameDefaults.StartingPrestige, defaultPs.Prestige);
        Assert.Equal(10, defaultPs.Gold);
        Assert.Equal(GameDefaults.StartingIncome, defaultPs.Income);
        Assert.Equal(GameDefaults.InitialUnlockedSlotsMask, defaultPs.Hand.UnlockedMask);

        // 2. 新第 8 可选参数 initialIncome 独立生效（含 0 与 12），绝不污染 unlockedHandSlots
        var zeroIncPs = new PlayerState("p_zero", "Zero", "Vanessa", 300, 20, 15, unlockedHandSlots: 10, initialIncome: 0);
        Assert.Equal(0, zeroIncPs.Income);
        Assert.Equal(1023, zeroIncPs.Hand.UnlockedMask);

        var customPs = new PlayerState("p1", "Custom", "Jules", 500, 25, 30, unlockedHandSlots: 10, initialIncome: 12);
        Assert.Equal(12, customPs.Income);
        Assert.Equal(1023, customPs.Hand.UnlockedMask);

        // 3. SandboxEngineService.BuildPlayerStateSnapshotForSandbox 不再将 income 错传为 unlockedHandSlots
        var buildSandboxPsMethod = typeof(SandboxEngineService).GetMethod("BuildPlayerStateSnapshotForSandbox", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (int testIncome in new[] { 0, 12 })
        {
            var run = new RunState
            {
                Hero = EHero.Vanessa,
                UnlockedSlots = 0, // 刻意置 0，验证构造后掩码不被 income 错算
                CustomRules = new CustomRunRuleSet { StartingIncome = testIncome }
            };
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 1000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 1000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 99);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 999);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Income, testIncome);

            var ps = Assert.IsType<PlayerState>(buildSandboxPsMethod.Invoke(
                null,
                new object[] { run, SharedGameDataFixture.Shared.Repo, "player", "沙盒玩家", "" }));
            Assert.Equal(testIncome, ps.Income);
            Assert.Equal(1023, ps.Hand.UnlockedMask);
        }
    }

    [Fact]
    public void SA05_ShopShelfPreviewAndEncounterStepFallback_SyncLayeredAttributes()
    {
        // A. ShopEngine.ApplyLocalShelfAuraAndSync：货架预览 PlayerState 必须经 ApplyLayeredPlayerStateTo 同步 Day/Hour/Custom_* 分层
        {
            var (run, _) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 15, StartingGold = 30 }, seed: 77701);
            run.PlayerDayAdd["Income"] = 5.0;
            run.RecomputeDerivedPlayerAttribute(EPlayerAttributeType.Income);
            Assert.Equal(20, run.PlayerAttributes[EPlayerAttributeType.Income]);

            var previewTpl = new CardTemplate
            {
                Id = "11111111-2222-3333-4444-555555555555",
                Type = "Item",
                InternalName = "SA05_IncomeScalingPreviewSword",
                StartingTier = "Bronze",
                Size = "Small",
                Attributes = new Dictionary<string, double> { ["DamageAmount"] = 10 },
                Auras = new Dictionary<string, AuraDefinition>
                {
                    ["scale_by_income"] = new AuraDefinition
                    {
                        Id = "scale_by_income",
                        Action = ParseRuleNode("""
                        {
                          "$type": "TAuraActionCardModifyAttribute",
                          "AttributeType": "DamageAmount",
                          "Operation": "Add",
                          "Target": { "$type": "TTargetCardSelf" },
                          "Value": {
                            "$type": "TReferenceValuePlayerAttribute",
                            "AttributeType": "Income",
                            "Target": { "$type": "TTargetPlayerAbsolute", "TargetMode": "Self" }
                          }
                        }
                        """)
                    }
                }
            };
            var previewInst = new CardInstance(previewTpl, CardTier.Bronze, null, "sa05_preview_01");
            var entry = new RunState.CardEntry
            {
                InstanceId = previewInst.InstanceId,
                TemplateId = Guid.Parse(previewTpl.Id),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                CoreCard = previewInst,
            };

            var shop = new ShopEngine(run, SharedGameDataFixture.Shared.Pool, SharedGameDataFixture.Shared.Repo, run.CustomRules, SharedGameDataFixture.Shared.ArchetypeIndex);
            var previewMethod = typeof(ShopEngine).GetMethod("ApplyLocalShelfAuraAndSync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            previewMethod.Invoke(shop, new object[] { entry, previewInst, false });

            // 10 (基础伤害) + 20 (分层同步后有效 Income = 15 + DayAdd 5) = 30
            Assert.Equal(30, entry.Attributes[ECardAttributeType.DamageAmount]);
        }

        // B. EncounterStepEngine.ApplyDealtCardsToSelection 在 playerState == null 且 evalCtx == null 时复用分层同步 PlayerState
        {
            var (run, _) = CreateAndStartRun(new CustomRunRuleSet { StartingIncome = 18, StartingGold = 50 }, seed: 77702);
            var shop = new ShopEngine(run, SharedGameDataFixture.Shared.Pool, SharedGameDataFixture.Shared.Repo, run.CustomRules, SharedGameDataFixture.Shared.ArchetypeIndex);
            var stepEngine = new EncounterStepEngine(run, SharedGameDataFixture.Shared.Pool, SharedGameDataFixture.Shared.Repo, shop, new RunRandom(run));

            var baseTpl = SharedGameDataFixture.Shared.Repo.CardsById.Values
                .First(c => c.Type == "Item" && SharedGameDataFixture.Shared.Pool.IsPlayerSpawnableId(c.Id));
            var gatedTpl = new CardTemplate
            {
                Id = baseTpl.Id,
                Type = baseTpl.Type,
                InternalName = baseTpl.InternalName,
                StartingTier = baseTpl.StartingTier,
                Size = baseTpl.Size,
                SelectionRequirements = ParseRuleNode("""
                {
                  "$type": "TPrerequisitePlayerAttribute",
                  "AttributeType": "Income",
                  "Comparison": "GreaterThanOrEqual",
                  "ComparisonValue": { "$type": "TFixedValue", "Value": 15 }
                }
                """)
            };
            var dealtCard = new CardInstance(gatedTpl, CardTier.Bronze, null, "sa05_gated_01");
            var stepResult = new EncounterStepResult();

            var applyDealtMethod = typeof(EncounterStepEngine).GetMethod("ApplyDealtCardsToSelection", BindingFlags.Instance | BindingFlags.NonPublic)!;
            applyDealtMethod.Invoke(stepEngine, new object?[]
            {
                new List<CardInstance> { dealtCard },
                "Replace",
                null,
                stepResult,
                null, // playerState == null -> 触发 SA-05 兜底分支
                false,
                null,
                null, // evalCtx == null
                null,
                new Random(77702),
            });

            // 兜底同步后读取到真实 Income=18 >= 15，该卡成功上货架（旧裸 PlayerState Income=5 会误杀）
            Assert.Contains(run.SelectionSet, id => run.Cards.TryGetValue(id, out var ce) && ce.TemplateId == Guid.Parse(baseTpl.Id));
        }
    }

    [Fact]
    public void SA07_DeclarativeGameModeHookAndDoubleEconomy_NoDoubleStacking()
    {
        var modeDef = new CustomModeDefinition
        {
            ModeId = "sa07-pack:custom_turbo",
            NameZh = "SA07 防双算测试模式",
            RuleOverrides = new CustomRunRuleSet
            {
                StartingGold = 25,
                StartingIncome = 10,
                StartingHealth = 450,
                StartingPrestige = 25,
                ShopPriceMultiplier = 0.8,
                EndlessMaxDay = 15,
            },
            MutatorIds = new List<string>()
        };
        var hook = new DeclarativeGameModeHook(modeDef);

        // 1. 单独调用 OnRunSetup（兼容既有契约）
        {
            var adjOnly = new GameModeRunSetupAdjustment();
            hook.OnRunSetup(adjOnly, new CustomRunRuleSet());
            Assert.Equal(10, adjOnly.StartingGoldDelta);
            Assert.Equal(5, adjOnly.StartingIncomeDelta);
            Assert.Equal(150, adjOnly.StartingHealthDelta);
            Assert.Equal(0.8, adjOnly.ShopPriceMultiplier, precision: 3);
            Assert.Equal(15, adjOnly.MaxDaysOverride);
        }

        // 2. 先 OnRunInitializing 再 OnRunSetup（同一 rules 实例）：零双算、零平方
        {
            var rules = new CustomRunRuleSet { CustomModeId = modeDef.ModeId };
            hook.OnRunInitializing(rules, new GameModeData());
            Assert.Equal(25, rules.StartingGold);
            Assert.Equal(10, rules.StartingIncome);
            Assert.Equal(450, rules.StartingHealth);
            Assert.Equal(25, rules.StartingPrestige);
            Assert.Equal(0.8, rules.ShopPriceMultiplier, precision: 3);

            var adjAfterInit = new GameModeRunSetupAdjustment();
            hook.OnRunSetup(adjAfterInit, rules);
            Assert.Equal(0, adjAfterInit.StartingGoldDelta);
            Assert.Equal(0, adjAfterInit.StartingIncomeDelta);
            Assert.Equal(0, adjAfterInit.StartingHealthDelta);
            Assert.Equal(1.0, adjAfterInit.ShopPriceMultiplier, precision: 3);
            Assert.Equal(15, adjAfterInit.MaxDaysOverride);
        }

        // 3. 先 OnRunInitializing -> CloneNormalized 新引用 -> RunEngine.StartRun() 再次触发 OnRunSetup：零双算、零平方
        {
            var shared = SharedGameDataFixture.Shared;
            var rules = new CustomRunRuleSet { CustomModeId = modeDef.ModeId };
            hook.OnRunInitializing(rules, new GameModeData());
            var clonedRules = rules.CloneNormalized();

            var runtimeCtx = new ModRuntimeContext(
                ActionHandlers: FrozenDictionary<string, ICustomActionHandler>.Empty,
                TriggerHandlers: FrozenDictionary<string, ICustomTriggerHandler>.Empty,
                ModeHooks: new Dictionary<string, IGameModeHook>(StringComparer.OrdinalIgnoreCase)
                {
                    [hook.ModeId] = hook,
                }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                PipelineInterceptors: Array.Empty<ICombatPipelineInterceptor>(),
                MechanicsById: FrozenDictionary<string, MechanicDefinition>.Empty,
                CustomMutatorsById: FrozenDictionary<string, MutatorMetadata>.Empty,
                CustomModesById: new Dictionary<string, CustomModeDefinition>(StringComparer.OrdinalIgnoreCase)
                {
                    [modeDef.ModeId] = modeDef,
                }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));

            var runModCtx = new ServerModHost.RunModContext(
                ContextKey: "sa07_ctx",
                Repository: shared.Repo,
                Pool: shared.Pool,
                Monsters: shared.CreateMonstersCopy(),
                ArchetypeIndex: shared.ArchetypeIndex,
                VisualBindingsByCustomId: FrozenDictionary<string, CustomCardVisualBinding>.Empty,
                ActiveModIds: new[] { "sa07-pack" },
                IsolatedRegistry: null,
                RuntimeContext: runtimeCtx,
                EffectiveModSetHash: "sa07_hash");

            var (run, _) = CreateAndStartRun(clonedRules, seed: 77801, modRuntimeContext: runtimeCtx, runModContext: runModCtx);
            Assert.Equal(25, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.Equal(10, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(450, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
            Assert.Equal(450, run.PlayerAttributes[EPlayerAttributeType.Health]);
            Assert.Equal(25, run.PlayerAttributes[EPlayerAttributeType.Prestige]);
            Assert.Equal(0.8, run.CustomRules.ShopPriceMultiplier, precision: 3);
        }

        // 4. DoubleEconomy 裁决校验：开局初始金币与初始收入 ×2，跨天实发严格等于面板显示的收入（不再二次 ×2 变 4x）
        {
            var deRules = new CustomRunRuleSet
            {
                StartingGold = 15,
                StartingIncome = 10,
                MutatorIds = new List<string> { MutatorCatalog.DoubleEconomy },
            };
            var (run, engine) = CreateAndStartRun(deRules, seed: 77802);
            Assert.Equal(30, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.Equal(20, run.PlayerAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(20.0, run.BasePlayerAttributes["Income"]);

            run.Day = 1;
            run.Hour = 6;
            int goldBeforeDay = run.PlayerAttributes[EPlayerAttributeType.Gold];
            var dayEvents = new List<IGameSimEvent>();
            var advanceDayMethod = typeof(RunEngine).GetMethod("AdvanceHourOrDay", BindingFlags.Instance | BindingFlags.NonPublic)!;
            advanceDayMethod.Invoke(engine, new object[] { dayEvents, true });

            // 面板收入 20 -> 跨天精确发 20 金币（30 + 20 = 50），绝不再二次乘 2 发 40 变 70
            Assert.Equal(goldBeforeDay + 20, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.Contains(dayEvents, e => e is GameSimEventPlayerIncomeGained { Amount: 20 });
        }
    }
}
