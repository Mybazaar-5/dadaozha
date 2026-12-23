using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave183 Core 战斗与海克斯专项行为单测：
/// 1. 黄金海克斯「速成宗师（hex_g_quest_master）」减半计算边界、局外/局内双域推进、原版客户端打勾进度拉齐、已有 5/8 存量任务即时收口及敌我严格隔离；
/// 2. 棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」Core 常量、摘要聚合与触发判定契约；
/// 3. 马克「病毒（Virus）」战中转化己方原料（Reagent）即时加 Custom_9 驱动曲颈瓶/燃烧釜光环、战后 SyncPermanentChangesBack 回传、防双计与敌我/标签隔离，以及战中 Gold Gained（Custom_3）统一收口；
/// 4. 全量 93 枚海克斯 0 枚空壳未接线审计。
/// </summary>
public sealed class Wave183_HextechAndReagentTransformTests
{
    private const string VirusId = "020a0ec0-21e6-41af-899f-063573ba9ca5";
    private const string ChunkOfLeadId = "ef20ec33-7990-41b8-8d8e-47514b503612";
    private const string RetortId = "c2cc691a-8f35-43be-8951-c65911b08865";
    private const string CalcinatorId = "3e3bda1d-81ba-4719-8772-417d8b834e99";
    private const string IdolOfDecayId = "8a9b0c1d-2e3f-4a5b-6c7d-8e9f0a1b2c3d";
    private const string KukriWeaponId = "03b1fd16-6b0d-4847-a76f-6c586f7c5958";

    private static readonly Lazy<GameDataRepository> SharedRepo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    private static CardInstance MakeCard(GameDataRepository repo, string id, CardTier? tier = null, string? instanceId = null)
    {
        var tpl = repo.GetCard(id) ?? throw new InvalidOperationException($"未找到模板 {id}");
        return new CardInstance(tpl, tier, instanceId: instanceId);
    }

    private static CardInstance MakePoisonItem(string id)
    {
        return new CardInstance(new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            HiddenTags = ["Poison"]
        });
    }

    private static CardInstance MakeSyntheticQuestItem(
        string id,
        int target,
        string triggerType,
        int cooldownMs = 2000,
        bool isCombatScoped = false)
    {
        var entry = new QuestEntry
        {
            AttributeType = "Quest_1",
            Target = target,
            Trigger = new RuleNode { Type = triggerType },
            Update = new QuestUpdate
            {
                Value = JsonSerializer.Deserialize<RuleNode>("""{"$type":"TFixedValue","Value":1.0}""", GameDatabaseLoader.JsonOptions),
                Duration = isCombatScoped
                    ? new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" }
                    : null
            },
            Reward = new QuestReward
            {
                Attributes = new Dictionary<string, double> { ["DamageAmount"] = 50.0 }
            }
        };

        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["CooldownMax"] = cooldownMs,
                        ["Multicast"] = 1,
                        ["DamageAmount"] = 1
                    }
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    ActiveIn = "HandOnly",
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerDamage",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                    }
                }
            },
            Quests =
            [
                new QuestDefinition
                {
                    Entries = [entry]
                }
            ]
        };

        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    // =========================================================================
    // 1. 黄金海克斯「速成宗师（hex_g_quest_master）」
    // =========================================================================

    [Theory]
    [InlineData(8, true, 4)]
    [InlineData(5, true, 2)]
    [InlineData(4, true, 2)]
    [InlineData(3, true, 1)]
    [InlineData(2, true, 1)]
    [InlineData(1, true, 1)]
    [InlineData(0, true, 1)]
    [InlineData(8, false, 8)]
    [InlineData(5, false, 5)]
    [InlineData(1, false, 1)]
    public void QuestMaster_GetEffectiveQuestTarget_ShouldHalveFloorWithMinimumOne(int baseTarget, bool hasQuestMaster, int expected)
    {
        Assert.Equal(expected, HextechQuestHelper.GetEffectiveQuestTarget(baseTarget, hasQuestMaster));
        Assert.Equal((double)expected, HextechQuestHelper.GetEffectiveQuestTarget((double)baseTarget, hasQuestMaster));
    }

    [Fact]
    public void QuestMaster_OutOfCombat_IdolOfDecay_CompletesAt4AndSyncsProgressToOriginalTarget8()
    {
        var repo = SharedRepo.Value;

        // 对照组：未持有速成宗师，买 4 张毒物品仅 4/8，未完成
        var normalPlayer = new PlayerState("p-normal", "Normal", HeroNames.Mak, 500, 20, 50, 10);
        var normalIdol = MakeCard(repo, IdolOfDecayId, CardTier.Bronze, "idol-normal");
        Assert.True(normalPlayer.Hand.TryAddAuto(normalIdol));
        for (int i = 0; i < 4; i++)
        {
            OutOfCombatController.OnItemPurchased(normalPlayer, MakePoisonItem($"p_norm_{i}"), repo, new Random(100 + i));
        }
        Assert.False(normalIdol.IsQuestCompleted("Quest_1"));
        Assert.Equal(4.0, normalIdol.GetQuestProgress("Quest_1"));

        // 实验组：通过虚拟海克斯技能卡持有速成宗师（与真实局内 Skills 装载一致）
        var qmPlayer = new PlayerState("p-qm", "QuestMaster", HeroNames.Mak, 500, 20, 50, 10);
        var qmSkillTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(HextechQuestHelper.QuestMasterId);
        Assert.NotNull(qmSkillTpl);
        qmPlayer.Skills.Add(new CardInstance(qmSkillTpl!, instanceId: "hex_qm_skill"));

        var qmIdol = MakeCard(repo, IdolOfDecayId, CardTier.Bronze, "idol-qm");
        Assert.True(qmPlayer.Hand.TryAddAuto(qmIdol));

        // 买前 3 张毒物品：进度 3/4，尚未完成，Tooltip 显示减半目标 4
        for (int i = 0; i < 3; i++)
        {
            OutOfCombatController.OnItemPurchased(qmPlayer, MakePoisonItem($"p_qm_{i}"), repo, new Random(200 + i));
        }
        Assert.False(qmIdol.IsQuestCompleted("Quest_1"));
        Assert.Equal(3.0, qmIdol.GetQuestProgress("Quest_1"));

        var tooltipCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, qmPlayer);
        var tipsBefore = TooltipFormatter.FormatTooltips(qmIdol, tooltipCtx);
        Assert.Contains(tipsBefore, line => line.Contains("(3/4)", StringComparison.Ordinal) || line.Contains("3/4", StringComparison.Ordinal));
        Assert.True(TooltipFormatter.TryFindNonRepeatableQuestTarget(qmIdol.Template, "Quest_1", hasQuestMaster: true, out double halvedTarget));
        Assert.Equal(4.0, halvedTarget);

        // 买第 4 张毒物品：立刻完成，且 QuestProgress["Quest_1"] 同步推进至原始模板 Target 8（驱动原版客户端 UI 立即打勾）
        var batch4 = OutOfCombatController.OnItemPurchased(qmPlayer, MakePoisonItem("p_qm_3"), repo, new Random(204));
        Assert.True(qmIdol.IsQuestCompleted("Quest_1"));
        Assert.Equal(8.0, qmIdol.GetQuestProgress("Quest_1"));
        Assert.Contains(qmIdol, batch4.QuestCompletedCards);
        Assert.Contains(qmIdol.ActiveAbilities, ab => string.Equals(ab.Id, "q1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void QuestMaster_OddAndUnitTargets_ShouldCompleteAtFloorHalfMinOne()
    {
        var repo = SharedRepo.Value;
        var player = new PlayerState("p-odd", "Odd", HeroNames.Mak, 500, 20, 50, 10);
        player.ActiveHextechIds.Add(HextechQuestHelper.QuestMasterId);

        var target5Card = MakeSyntheticQuestItem("q_target_5", target: 5, triggerType: "TTriggerOnCardPurchased");
        var target1Card = MakeSyntheticQuestItem("q_target_1", target: 1, triggerType: "TTriggerOnCardPurchased");
        Assert.True(player.Hand.TryAddAuto(target5Card));
        Assert.True(player.Hand.TryAddAuto(target1Card));

        // 购卡 1 次：Target=1 (eff=1) 完成并同步进度为 1；Target=5 (eff=2) 仍为 1 未完成
        OutOfCombatController.OnItemPurchased(player, target1Card, repo, new Random(301));
        Assert.True(target1Card.IsQuestCompleted("Quest_1"));
        Assert.Equal(1.0, target1Card.GetQuestProgress("Quest_1"));
        Assert.False(target5Card.IsQuestCompleted("Quest_1"));
        Assert.Equal(0.0, target5Card.GetQuestProgress("Quest_1")); // 触发源是 target1Card，target5Card 的 Trigger 无 Subject 仅匹配自身

        // 让 target5Card 自身推进 2 次：第 1 次 1/2 未完成，第 2 次 2>=2 立即完成并同步进度到原始目标 5
        OutOfCombatController.OnItemPurchased(player, target5Card, repo, new Random(302));
        Assert.False(target5Card.IsQuestCompleted("Quest_1"));
        Assert.Equal(1.0, target5Card.GetQuestProgress("Quest_1"));

        OutOfCombatController.OnItemPurchased(player, target5Card, repo, new Random(303));
        Assert.True(target5Card.IsQuestCompleted("Quest_1"));
        Assert.Equal(5.0, target5Card.GetQuestProgress("Quest_1"));
    }

    [Fact]
    public void QuestMaster_ReconcileOnAcquisition_CompletesPreexisting5Of8InHandAnd4Of8InStashImmediately()
    {
        var repo = SharedRepo.Value;
        var player = new PlayerState("p-reconcile", "Reconcile", HeroNames.Mak, 500, 20, 50, 10);

        // 模拟群友场景：选到速成宗师前，手牌已有 5/8 的腐朽圣像，背包已有 4/8 与 3/8 的腐朽圣像
        var handIdol5 = MakeCard(repo, IdolOfDecayId, CardTier.Bronze, "idol-hand-5");
        handIdol5.QuestProgress["Quest_1"] = 5;
        var stashIdol4 = MakeCard(repo, IdolOfDecayId, CardTier.Bronze, "idol-stash-4");
        stashIdol4.QuestProgress["Quest_1"] = 4;
        var stashIdol3 = MakeCard(repo, IdolOfDecayId, CardTier.Bronze, "idol-stash-3");
        stashIdol3.QuestProgress["Quest_1"] = 3;

        Assert.True(player.Hand.TryAddAuto(handIdol5));
        Assert.True(player.Stash.TryAddAuto(stashIdol4));
        Assert.True(player.Stash.TryAddAuto(stashIdol3));

        // 未持有速成宗师时调用必须零副作用
        var noopBatch = OutOfCombatController.ReconcileQuestsForQuestMaster(player, repo, new Random(400));
        Assert.Empty(noopBatch.QuestCompletedCards);
        Assert.False(handIdol5.IsQuestCompleted("Quest_1"));

        // 刚选到速成宗师那一瞬间调用 ReconcileQuestsForQuestMaster
        player.ActiveHextechIds.Add(HextechQuestHelper.QuestMasterId);
        var batch = OutOfCombatController.ReconcileQuestsForQuestMaster(player, repo, new Random(401));

        // 5/8 与 4/8 立刻完成，进度同步至原目标 8，并激活奖励能力 q1
        Assert.True(handIdol5.IsQuestCompleted("Quest_1"));
        Assert.Equal(8.0, handIdol5.GetQuestProgress("Quest_1"));
        Assert.Contains(handIdol5.ActiveAbilities, ab => string.Equals(ab.Id, "q1", StringComparison.OrdinalIgnoreCase));

        Assert.True(stashIdol4.IsQuestCompleted("Quest_1"));
        Assert.Equal(8.0, stashIdol4.GetQuestProgress("Quest_1"));
        Assert.Contains(stashIdol4.ActiveAbilities, ab => string.Equals(ab.Id, "q1", StringComparison.OrdinalIgnoreCase));

        // 3/8 未达减半需求 4，不得提前完成
        Assert.False(stashIdol3.IsQuestCompleted("Quest_1"));
        Assert.Equal(3.0, stashIdol3.GetQuestProgress("Quest_1"));

        Assert.Contains(handIdol5, batch.QuestCompletedCards);
        Assert.Contains(stashIdol4, batch.QuestCompletedCards);
        Assert.DoesNotContain(stashIdol3, batch.QuestCompletedCards);
        Assert.Equal(2, batch.QuestLogs.Count(l => l.Completed));
    }

    [Fact]
    public void QuestMaster_InCombat_HalvesOnlyHolderSideAndNeverPollutesOpponent()
    {
        var repo = SharedRepo.Value;

        // 构造双方镜像盘面：各自携带 1 张 2000ms 开火、Target=4（触发自身 TTriggerOnCardFired 推进 +1）的任务物品，
        // 加上 1 张 5000ms 斩杀卡保证在双方各开火 2 次（t=2000ms, 4000ms）后于 t=5000ms 结束战斗
        static CardInstance MakeFinisher(string id)
        {
            return new CardInstance(new CardTemplate
            {
                Id = id,
                InternalName = id,
                Type = "Item",
                Size = "Small",
                StartingTier = "Bronze",
                Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Bronze"] = new TierData
                    {
                        Attributes = new Dictionary<string, double>
                        {
                            ["CooldownMax"] = 5000,
                            ["Multicast"] = 1,
                            ["DamageAmount"] = 9999
                        }
                    }
                },
                Abilities = new Dictionary<string, AbilityDefinition>
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                        ActiveIn = "HandOnly",
                        Action = new RuleNode
                        {
                            Type = "TActionPlayerDamage",
                            Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                        }
                    }
                }
            }, CardTier.Bronze, instanceId: id);
        }

        // 场景 A：仅 P1 持有速成宗师 -> P1 在 2 次开火后完成（进度推进至原目标 4），P2 仍为 2/4 未完成
        var p1 = new PlayerState("player", "P1", HeroNames.Mak, 5000, 20, 10, 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Mak, 5000, 20, 10, 10);
        var p1Quest = MakeSyntheticQuestItem("p1_combat_quest", target: 4, triggerType: "TTriggerOnCardFired", cooldownMs: 2000);
        var p2Quest = MakeSyntheticQuestItem("p2_combat_quest", target: 4, triggerType: "TTriggerOnCardFired", cooldownMs: 2000);
        Assert.True(p1.Hand.TryAddAuto(p1Quest));
        Assert.True(p1.Hand.TryAddAuto(MakeFinisher("p1_finisher")));
        Assert.True(p2.Hand.TryAddAuto(p2Quest));

        var modP1Only = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HextechQuestHelper.QuestMasterId }
        };
        var resA = CombatSimulator.Simulate(repo, p1, p2, seed: 777, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: true, modifiers: modP1Only);

        Assert.True(p1Quest.IsQuestCompleted("Quest_1"));
        Assert.Equal(4.0, p1Quest.GetQuestProgress("Quest_1"));
        var simP2CardA = resA.SimPlayer2!.Hand.Cards.Single(c => c.InstanceId == "p2_combat_quest");
        Assert.False(simP2CardA.IsQuestCompleted("Quest_1"));
        Assert.Equal(2.0, simP2CardA.GetQuestProgress("Quest_1"));

        // 场景 B：仅 P2 持有速成宗师 -> P2 完成（进度拉齐至 4），P1 保持 2/4 未完成
        var p1B = new PlayerState("player", "P1B", HeroNames.Mak, 5000, 20, 10, 10);
        var p2B = new PlayerState("opponent", "P2B", HeroNames.Mak, 5000, 20, 10, 10);
        var p1QuestB = MakeSyntheticQuestItem("p1b_combat_quest", target: 4, triggerType: "TTriggerOnCardFired", cooldownMs: 2000);
        var p2QuestB = MakeSyntheticQuestItem("p2b_combat_quest", target: 4, triggerType: "TTriggerOnCardFired", cooldownMs: 2000);
        Assert.True(p1B.Hand.TryAddAuto(p1QuestB));
        Assert.True(p1B.Hand.TryAddAuto(MakeFinisher("p1b_finisher")));
        Assert.True(p2B.Hand.TryAddAuto(p2QuestB));

        var modP2Only = new CombatModifiers
        {
            P2HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HextechQuestHelper.QuestMasterId }
        };
        var resB = CombatSimulator.Simulate(repo, p1B, p2B, seed: 778, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: true, modifiers: modP2Only);

        Assert.False(p1QuestB.IsQuestCompleted("Quest_1"));
        Assert.Equal(2.0, p1QuestB.GetQuestProgress("Quest_1"));
        var simP2CardB = resB.SimPlayer2!.Hand.Cards.Single(c => c.InstanceId == "p2b_combat_quest");
        Assert.True(simP2CardB.IsQuestCompleted("Quest_1"));
        Assert.Equal(4.0, simP2CardB.GetQuestProgress("Quest_1"));
    }

    // =========================================================================
    // 2. 棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」Core 支撑
    // =========================================================================

    [Fact]
    public void BulkWholesale_ConstantsSummaryAndRollContract_ShouldMatchSpec()
    {
        Assert.Equal(0.35, HextechAugmentCatalog.BulkWholesaleChance, precision: 6);
        Assert.Equal(2, HextechAugmentCatalog.BulkWholesaleDailyLimit);

        var summary = HextechAugmentCatalog.ResolveSummary([HextechAugmentCatalog.BulkWholesaleId]);
        Assert.True(summary.HasBulkWholesale);
        Assert.Equal(0.35, summary.BulkWholesaleChance, precision: 6);
        Assert.Equal(2, summary.BulkWholesaleDailyLimit);
        Assert.False(summary.HasQuestMaster);

        var emptySummary = HextechAugmentCatalog.ResolveSummary([]);
        Assert.False(emptySummary.HasBulkWholesale);
        Assert.Equal(0.0, emptySummary.BulkWholesaleChance);
        Assert.Equal(0, emptySummary.BulkWholesaleDailyLimit);

        string[] owned = [HextechAugmentCatalog.BulkWholesaleId];
        Assert.True(HextechAugmentCatalog.CanTriggerBulkWholesale(owned, triggeredTodayCount: 0, hasStashSpace: true));
        Assert.True(HextechAugmentCatalog.CanTriggerBulkWholesale(owned, triggeredTodayCount: 1, hasStashSpace: true));
        // 达到每日上限 2 次或背包满时绝不触发
        Assert.False(HextechAugmentCatalog.CanTriggerBulkWholesale(owned, triggeredTodayCount: 2, hasStashSpace: true));
        Assert.False(HextechAugmentCatalog.CanTriggerBulkWholesale(owned, triggeredTodayCount: 0, hasStashSpace: false));
        Assert.False(HextechAugmentCatalog.CanTriggerBulkWholesale([], triggeredTodayCount: 0, hasStashSpace: true));

        // 满包时不消费随机数
        var rngA = new Random(12345);
        var rngB = new Random(12345);
        Assert.False(HextechAugmentCatalog.TryRollBulkWholesaleTrigger(owned, triggeredTodayCount: 0, hasStashSpace: false, rngA));
        Assert.Equal(rngB.NextDouble(), rngA.NextDouble(), precision: 12);

        // 10000 次采样频率稳定在 35% ± 3%
        var rng = new Random(20261223);
        int hits = 0;
        const int trials = 10_000;
        for (int i = 0; i < trials; i++)
        {
            if (HextechAugmentCatalog.TryRollBulkWholesaleTrigger(owned, triggeredTodayCount: 0, hasStashSpace: true, rng))
                hits++;
        }
        double rate = hits / (double)trials;
        Assert.InRange(rate, 0.32, 0.38);
    }

    // =========================================================================
    // 3. 马克「病毒（Virus）」战中转化己方原料永久加 Custom_9 & 战中 Gold Gained
    // =========================================================================

    [Fact]
    public void VirusCombatTransform_PlayerReagent_ShouldImmediatelyBoostRetortAndCalcinatorAndSyncCustom9()
    {
        var repo = SharedRepo.Value;

        // P1：银曲颈瓶（Retort, Custom_0=4, 基础 10 毒, 6000ms）+ 银燃烧釜（Calcinator, Custom_0=4, 基础 10 烧, 6000ms）+ 铅块（Chunk of Lead, Small Reagent）
        var p1 = new PlayerState("player", "Mak", HeroNames.Mak, 8000, 20, 10, 10);
        var retort = MakeCard(repo, RetortId, CardTier.Silver, "p1_retort");
        var calcinator = MakeCard(repo, CalcinatorId, CardTier.Silver, "p1_calcinator");
        var lead = MakeCard(repo, ChunkOfLeadId, CardTier.Bronze, "p1_lead");
        Assert.True(p1.Hand.TryAddAuto(retort));
        Assert.True(p1.Hand.TryAddAuto(calcinator));
        Assert.True(p1.Hand.TryAddAuto(lead));

        // P2：钻石病毒（Virus, 5000ms）—— 将在 t=5000ms 抢先于 t=6000ms 把 P1 唯一的 Small 物品铅块临时变形为 Virus
        var p2 = new PlayerState("opponent", "EnemyVirus", HeroNames.Dooley, 8000, 20, 10, 10);
        var enemyVirus = MakeCard(repo, VirusId, CardTier.Diamond, "p2_virus");
        Assert.True(p2.Hand.TryAddAuto(enemyVirus));

        var result = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 42,
            combatType: "PVP",
            recordTimeline: false,
            recordEvents: true,
            syncPermanentChanges: false);

        // 1) 确认战中发生了铅块被 Virus 变形为 Virus（CardTransformed.Detail 格式为 "{oldInstanceId}->{newTemplateId}"）
        Assert.Contains(result.Events, e =>
            e.Type == CombatEventType.CardTransformed
            && e.Detail != null
            && e.Detail.StartsWith("p1_lead->", StringComparison.Ordinal));

        // 2) 战中 t=6000ms 首次开火的曲颈瓶与燃烧釜应已立刻享受到 Custom_9=+1 带来的 +4 毒/+4 烧加成（10 -> 14）
        var firstRetortPoison = result.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.PoisonApplied
            && string.Equals(e.SourceCardInstanceId, "p1_retort", StringComparison.Ordinal));
        Assert.NotNull(firstRetortPoison);
        Assert.Equal(14.0, firstRetortPoison!.Value);

        var firstCalcinatorBurn = result.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.BurnApplied
            && string.Equals(e.SourceCardInstanceId, "p1_calcinator", StringComparison.Ordinal));
        Assert.NotNull(firstCalcinatorBurn);
        Assert.Equal(14.0, firstCalcinatorBurn!.Value);

        // 3) 战后 SyncPermanentChangesBack 准确回传 Custom_9 增量，并落盘回 originalP1
        Assert.NotNull(result.PostCombatPermanentSync);
        Assert.Equal(1, result.PostCombatPermanentSync!.PlayerReagentsTransformedDelta);
        Assert.Equal(1.0, result.PostCombatPermanentSync.PlayerAttributeDeltas.GetValueOrDefault("Custom_9", 0));

        var appliedSync = CombatSimulator.SyncPermanentChangesBack(result, p1);
        Assert.Equal(1, appliedSync.PlayerReagentsTransformedDelta);
        Assert.Equal(1.0, p1.Attributes.GetValueOrDefault("Custom_9", 0));

        // 战后局外重算光环：曲颈瓶与燃烧釜面板毒/烧永久维持在 14
        OutOfCombatController.RecalculateOutOfCombatAuras(p1, repo);
        Assert.Equal(14.0, retort.GetAttribute("PoisonApplyAmount"));
        Assert.Equal(14.0, calcinator.GetAttribute("BurnApplyAmount"));
    }

    [Fact]
    public void VirusCombatTransform_WhenOfficialPlayerEffectsPreInjected_MustNotDoubleCountCustom9()
    {
        var repo = SharedRepo.Value;

        var p1 = new PlayerState("player", "Mak", HeroNames.Mak, 8000, 20, 10, 10);
        // 预先通过局外接口注入全套官方 PlayerEffects（包含 142058d9 Reagents Transformed），再进战斗绝不得双计
        OutOfCombatController.InjectOfficialPlayerEffects(p1, repo, includeTournamentMode: false, includeHeroRunStartSpawners: false);
        Assert.True(p1.Hand.TryAddAuto(MakeCard(repo, ChunkOfLeadId, CardTier.Bronze, "p1_lead_dedup")));

        var p2 = new PlayerState("opponent", "EnemyVirus", HeroNames.Dooley, 8000, 20, 10, 10);
        Assert.True(p2.Hand.TryAddAuto(MakeCard(repo, VirusId, CardTier.Diamond, "p2_virus_dedup")));

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 43, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: true);

        Assert.NotNull(result.PostCombatPermanentSync);
        Assert.Equal(1, result.PostCombatPermanentSync!.PlayerReagentsTransformedDelta);
        Assert.Equal(1.0, p1.Attributes.GetValueOrDefault("Custom_9", 0));
    }

    [Fact]
    public void VirusCombatTransform_NonReagentOrOpponentReagent_MustNotIncrementPlayerCustom9()
    {
        var repo = SharedRepo.Value;

        // 场景 A：敌方 Virus 转化 P1 的非 Reagent 小型物品（Kukri）-> P1 Custom_9 必须仍为 0
        var p1NonReagent = new PlayerState("player", "P1", HeroNames.Mak, 8000, 20, 10, 10);
        Assert.True(p1NonReagent.Hand.TryAddAuto(MakeCard(repo, KukriWeaponId, CardTier.Bronze, "p1_kukri")));
        var p2Virus = new PlayerState("opponent", "P2", HeroNames.Dooley, 8000, 20, 10, 10);
        Assert.True(p2Virus.Hand.TryAddAuto(MakeCard(repo, VirusId, CardTier.Diamond, "p2_v1")));

        var resA = CombatSimulator.Simulate(repo, p1NonReagent, p2Virus, seed: 51, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: true);
        Assert.Contains(resA.Events, e =>
            e.Type == CombatEventType.CardTransformed
            && e.Detail != null
            && e.Detail.StartsWith("p1_kukri->", StringComparison.Ordinal));
        Assert.Equal(0, resA.PostCombatPermanentSync!.PlayerReagentsTransformedDelta);
        Assert.Equal(0.0, p1NonReagent.Attributes.GetValueOrDefault("Custom_9", 0));

        // 场景 B：己方 Virus 转化敌方（P2）的铅块（Chunk of Lead）-> P1 Custom_9 必须仍为 0，仅 P2 自身 Custom_9 增加
        var p1Virus = new PlayerState("player", "P1", HeroNames.Dooley, 8000, 20, 10, 10);
        Assert.True(p1Virus.Hand.TryAddAuto(MakeCard(repo, VirusId, CardTier.Diamond, "p1_v2")));
        var p2Lead = new PlayerState("opponent", "P2", HeroNames.Mak, 8000, 20, 10, 10);
        Assert.True(p2Lead.Hand.TryAddAuto(MakeCard(repo, ChunkOfLeadId, CardTier.Bronze, "p2_lead")));

        var resB = CombatSimulator.Simulate(repo, p1Virus, p2Lead, seed: 52, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: true);
        Assert.Contains(resB.Events, e =>
            e.Type == CombatEventType.CardTransformed
            && e.Detail != null
            && e.Detail.StartsWith("p2_lead->", StringComparison.Ordinal));
        Assert.Equal(0, resB.PostCombatPermanentSync!.PlayerReagentsTransformedDelta);
        Assert.Equal(0.0, p1Virus.Attributes.GetValueOrDefault("Custom_9", 0));
        Assert.Equal(1.0, resB.SimPlayer2!.Attributes.GetValueOrDefault("Custom_9", 0));
    }

    [Fact]
    public void InCombatGoldGain_ShouldAutoTrackCustom3WithoutDoubleCounting()
    {
        var repo = SharedRepo.Value;

        var p1 = new PlayerState("player", "P1", HeroNames.Pygmalien, 2000, 20, 10, 10);
        // 预先注入官方 PlayerEffects 测试去重
        OutOfCombatController.InjectOfficialPlayerEffects(p1, repo, includeTournamentMode: false, includeHeroRunStartSpawners: false);

        var goldCard = new CardInstance(new CardTemplate
        {
            Id = "test_combat_gold_gain",
            InternalName = "TestCombatGoldGain",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["CooldownMax"] = 2000,
                        ["Multicast"] = 1,
                        ["DamageAmount"] = 5000
                    }
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    ActiveIn = "HandOnly",
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerModifyAttribute",
                        AttributeType = "Gold",
                        Operation = "Add",
                        RawValueNode = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["$type"] = "TFixedValue", ["Value"] = 7.0 }),
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Self" }
                    }
                },
                ["1"] = new AbilityDefinition
                {
                    Id = "1",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    ActiveIn = "HandOnly",
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerDamage",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                    }
                }
            }
        }, CardTier.Bronze, instanceId: "gold_card");
        Assert.True(p1.Hand.TryAddAuto(goldCard));

        var p2 = new PlayerState("opponent", "Dummy", HeroNames.Vanessa, 1000, 20, 10, 10);
        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 61, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: true);

        Assert.NotNull(res.PostCombatPermanentSync);
        Assert.Equal(7.0, res.PostCombatPermanentSync!.PlayerAttributeDeltas.GetValueOrDefault("Gold", 0));
        Assert.Equal(7, res.PostCombatPermanentSync.PlayerGoldGainedDelta);
        Assert.Equal(7.0, p1.Attributes.GetValueOrDefault("Custom_3", 0));
    }

    // =========================================================================
    // 4. 全量 93 枚海克斯 0 枚空壳未接线审计
    // =========================================================================

    [Fact]
    public void All93HextechAugments_MustHaveZeroUnwiredShells()
    {
        var all = HextechAugmentCatalog.All;
        Assert.Equal(93, all.Count);

        string repoRoot = FindRepoRoot();
        var prodSourceFiles = Directory.EnumerateFiles(Path.Combine(repoRoot, "src", "BazaarCore"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(repoRoot, "src", "BazaarServer"), "*.cs", SearchOption.AllDirectories))
            .Where(path => !string.Equals(Path.GetFileName(path), "CustomRuleModels.cs", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string combinedCorpus = string.Join("\n", prodSourceFiles.Select(File.ReadAllText));

        var unwired = new List<string>();
        foreach (var aug in all)
        {
            var summary = HextechAugmentCatalog.ResolveSummary([aug.Id]);
            bool hasSummaryEffect =
                Math.Abs(summary.ShopPriceMultiplier - 1.0) > 1e-6
                || summary.ShopRerollCostDelta != 0
                || summary.FreeFirstShopReroll
                || summary.ShopHighTierBonusPct > 0
                || summary.MonsterLootBonusChoices > 0
                || summary.MonsterLootTierBonus > 0
                || Math.Abs(summary.EventAndPedestalWeightMultiplier - 1.0) > 1e-6
                || summary.ShopEnchantChance > 0
                || summary.ExtraEnchantmentSlots > 0
                || summary.OpponentRandomBonusEnchantment
                || summary.ExtraCrossHeroShopItems > 0
                || summary.CombatWinBonusGold > 0
                || summary.CooldownReductionPct > 0
                || summary.MinCooldownFloorMs < 1000
                || Math.Abs(summary.DamageAndDotMultiplier - 1.0) > 1e-6
                || Math.Abs(summary.HealthMultiplier - 1.0) > 1e-6
                || Math.Abs(summary.ShieldAndRegenMultiplier - 1.0) > 1e-6
                || summary.BonusCritChance > 0
                || summary.CritPercentMultiplierOverride.HasValue
                || summary.BonusMulticast > 0
                || summary.SandstormOffsetMs != 0
                || summary.PeriodicFreezeIntervalMs > 0
                || summary.PeriodicAllItemsChargeMs > 0
                || summary.HasQuestMaster
                || summary.HasBulkWholesale;

            bool hasInstantEffect =
                aug.InstantGold != 0
                || aug.InstantIncome != 0
                || aug.InstantMaxHealth != 0
                || aug.InstantExperience != 0
                || aug.InstantLevelUp != 0
                || aug.InstantPrestige != 0
                || aug.InstantUnlockSlots > 0
                || aug.InstantUnlockAllSlots
                || aug.InstantCrossHeroItems > 0
                || aug.InstantEnchantedGoldItems > 0
                || aug.InstantTriggerPartnerPortal;

            bool hasDirectCodeRef = combinedCorpus.Contains(aug.Id, StringComparison.OrdinalIgnoreCase);

            if (!hasSummaryEffect && !hasInstantEffect && !hasDirectCodeRef)
            {
                unwired.Add($"{aug.Id} ({aug.NameZh})");
            }
        }

        Assert.True(unwired.Count == 0, $"发现未接线的空壳海克斯：{string.Join(", ", unwired)}");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能从测试目录向上定位 Bazaar.sln 仓库根目录");
    }
}
