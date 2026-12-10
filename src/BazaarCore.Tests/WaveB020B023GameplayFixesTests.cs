using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Data;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave B020/B022/B023 + #28/#29 玩法机制、事件与战斗核心专项回归测试：
/// - B022 服务端侧：海克斯虚拟技能载体（sys_hextech:*）严禁被 Grandmaster / TSpawnFilterUpgrade / TActionCardUpgrade / CanCardUpgrade 误当成可升级技能
/// - #28：全息投影仪（Hologram Projector）+ 冰片（Icicle）开战变形动态补触（左右位置均按优先级与从左到右生效）+ 开战附魔新增 TTriggerOnFightStarted 触类旁通
/// - #29：马克再生任务（Life Conduit）及同族三兄弟（Idol of Decay / Eternal Torch）Quest_2（75+ 阈值）战中累加、战中光环与局外光环全链路闭环 + 战后持久化
/// - B023：重弩（Heavy Crossbow）及全库弹药武器战中扣弹（5->4->...->0 停火）与协议帧 ECardAttributeType.Ammo 实时下发验收
/// - B020：持有白银海克斯「幸运四叶草」（hex_s_lucky_clover）从打野 2 选进入 Lv2 升级并选「附魔小型」（Shiny!）全链路状态机与购卡任务回归
/// </summary>
[Collection("GlobalStaticState")]
public sealed class WaveB020B023GameplayFixesTests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private const string GrandmasterId = "12fb92f0-b76c-4493-85eb-47a6d18bdf5f";
    private const string HologramProjectorId = "1d354dcf-8736-4bab-9dc1-7d9054d6c4d4";
    private const string IcicleId = "e21985a8-fe05-4142-ab65-93c110545ec3";
    private const string LifeConduitId = "7f8e9d2c-1a3b-4c5d-6e7f-8a9b0c1d2e3f";
    private const string IdolOfDecayId = "8a9b0c1d-2e3f-4a5b-6c7d-8e9f0a1b2c3d";
    private const string EternalTorchId = "9b0c1d2e-3f4a-5b6c-7d8e-9f0a1b2c3d4e";
    private const string HeavyCrossbowId = "7a7e373f-bbbb-4085-94a8-07b4a45f9065";
    private const string ShinyLevelUpStepId = "e286d583-65b1-4fc3-b76e-c182c5c34604";
    private const string RegalBladeId = "6ada601b-88a5-4eaf-8813-805bd51c7f9b";
    private const string HaladieId = "a490a838-37ed-4812-88fa-9e9a88d2eb8d";
    private const string SpareChangeId = "f212afe2-08d1-40e3-978b-762d345bc7e5";

    private static RuleNode FixedValueNode(double val)
        => JsonSerializer.Deserialize<RuleNode>(
            $"{{\"$type\":\"TFixedValue\",\"Value\":{val.ToString(CultureInfo.InvariantCulture)}}}",
            GameDatabaseLoader.JsonOptions)!;

    private static (RunState Run, RunEngine Engine) CreateStartedEngine(
        EHero hero = EHero.Pygmalien,
        int seed = 9601,
        int startingGold = 100)
    {
        var run = new RunState
        {
            RunId = $"wave_b020_b023_{seed}",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            RngSeed = seed,
            CustomRules = new CustomRunRuleSet { StartingGold = startingGold },
        };
        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts);
        engine.StartRun();
        if (run.State == ERunState.Encounter && run.SelectionSet.Count > 0)
        {
            var starterId = run.SelectionSet.First();
            Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(starterId) }).Error);
        }
        Assert.Null(engine.Handle(new CheatCommand { Args = ["slots"] }).Error);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        EInventorySection section,
        int slot,
        ETier tier,
        string? enchantment = null)
    {
        var coreTpl = Fx.Repo.GetCard(templateId)!;
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), enchantment, instanceId: $"wb_{run.NextInstanceSeq++:X4}")
        {
            AttachedStandardPrices = Fx.Repo.GameMode.StandardPrices,
        };
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = section == EInventorySection.Stash ? 1023 : run.UnlockedSlots;
        Assert.True(grid.TryPlaceOrShift(core, slot), $"无法放置 {coreTpl.InternalName} 到 {section}:{slot}");
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Enchantment = string.IsNullOrEmpty(enchantment) ? null : Enum.Parse<EEnchantmentType>(enchantment, ignoreCase: true),
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)core.StartSlot,
            State = ECardState.Alive,
        };
        entry.BindAlignedCoreCard(core);
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[entry.InstanceId] = entry;
        return entry;
    }

    private static CardInstance MakeDummyActiveItem(string id, int cooldownMs = 6000)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["CooldownMax"] = cooldownMs,
                        ["Multicast"] = 1,
                        ["DamageAmount"] = 5
                    },
                    AbilityIds = ["0"]
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerDamage",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                    }
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    // =========================================================================
    // 1. B022 服务端侧：海克斯虚拟技能载体不参与 Grandmaster / 升阶抽取与升级动作
    // =========================================================================

    [Fact]
    public void B022_HextechVirtualSkills_ShouldNeverBeSelectedForGrandmasterOrSkillUpgrade()
    {
        var repo = Fx.Repo;
        var gmTpl = repo.GetCard(GrandmasterId)!;
        var hexLuckyTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate("hex_s_lucky_clover")!;
        var hexPrismaticTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate("hex_p_infinite_wealth")!;

        // 找一个真实可升级的白银技能
        var realSkillTpl = repo.AllSkills.First(c =>
            c.Tiers != null
            && c.Tiers.ContainsKey("Silver")
            && c.Tiers.ContainsKey("Gold")
            && Fx.Pool.IsPlayerSpawnableId(c.Id, allowGuidOnly: true));

        // 1) 玩家持有 2 海克斯 + 1 真实白银技能：TSpawnFilterUpgrade（Grandmaster）必须 100% 抽出真实技能，绝不抽出 sys_hextech:*
        var player = new PlayerState("p_b022", "Pyg", HeroNames.Pygmalien, 500, 10, 50, 5);
        var hex1 = new CardInstance(hexLuckyTpl, CardTier.Silver, instanceId: "skl_hex_1");
        var hex2 = new CardInstance(hexPrismaticTpl, CardTier.Diamond, instanceId: "skl_hex_2");
        var realSkill = new CardInstance(realSkillTpl, CardTier.Silver, instanceId: "skl_real_1");
        player.Skills.Add(hex1);
        player.Skills.Add(hex2);
        player.Skills.Add(realSkill);

        var gmSpawnCtx = gmTpl.SelectionContext!.SpawnContext!;
        for (int seed = 1; seed <= 30; seed++)
        {
            var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, player, null, new Random(seed))
            {
                CurrentDay = 5,
                CurrentHour = 2,
                CurrentEncounterId = GrandmasterId
            };
            var spawned = SpawnQueryEngine.SpawnCards(gmSpawnCtx, ctx);
            Assert.NotEmpty(spawned);
            Assert.All(spawned, c =>
            {
                Assert.False(HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(c.Template.Id, out _),
                    $"Grandmaster 不得抽出海克斯虚拟技能：{c.Template.Id}");
                Assert.Equal(realSkillTpl.Id, c.Template.Id);
            });
        }

        // 2) 玩家仅持有 2 海克斯 + 0 真实技能：Grandmaster 升级抽牌必须返回空（绝不抽出海克斯）
        var onlyHexPlayer = new PlayerState("p_b022_onlyhex", "Pyg", HeroNames.Pygmalien, 500, 10, 50, 5);
        onlyHexPlayer.Skills.Add(new CardInstance(hexLuckyTpl, CardTier.Silver, instanceId: "skl_hex_only_1"));
        onlyHexPlayer.Skills.Add(new CardInstance(hexPrismaticTpl, CardTier.Diamond, instanceId: "skl_hex_only_2"));
        var onlyHexCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, onlyHexPlayer, null, new Random(42))
        {
            CurrentDay = 5,
            CurrentHour = 2,
            CurrentEncounterId = GrandmasterId
        };
        var spawnedOnlyHex = SpawnQueryEngine.SpawnCards(gmSpawnCtx, onlyHexCtx);
        Assert.Empty(spawnedOnlyHex);

        // 3) TActionCardUpgrade（随机升级一个自身技能）必须跳过海克斯虚拟技能，100% 升级真实技能
        var randomUpgradeSkillAction = new RuleNode
        {
            Type = "TActionCardUpgrade",
            Target = new RuleNode
            {
                Type = "TTargetCardRandom",
                TargetSection = "SelfSkills",
                ExcludeSelf = false
            }
        };
        for (int seed = 1; seed <= 20; seed++)
        {
            var pUpg = new PlayerState("p_b022_upg", "Pyg", HeroNames.Pygmalien, 500, 10, 50, 5);
            var h1 = new CardInstance(hexLuckyTpl, CardTier.Silver, instanceId: "skl_h1");
            var h2 = new CardInstance(hexPrismaticTpl, CardTier.Silver, instanceId: "skl_h2");
            var rs = new CardInstance(realSkillTpl, CardTier.Silver, instanceId: "skl_rs");
            pUpg.Skills.Add(h1);
            pUpg.Skills.Add(h2);
            pUpg.Skills.Add(rs);
            var uCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, pUpg, null, new Random(seed));
            AbilityExecutor.ExecuteAction(randomUpgradeSkillAction, rs, uCtx);
            Assert.Equal(CardTier.Silver, h1.Tier);
            Assert.Equal(CardTier.Silver, h2.Tier);
            Assert.Equal(CardTier.Gold, rs.Tier);
        }
    }

    // =========================================================================
    // 2. #28：全息投影仪（Hologram Projector）+ 冰片（Icicle）开战变形联动 + 广义开战附魔
    // =========================================================================

    [Theory]
    [InlineData(true)]   // Hologram Projector 在左（Slot 0），Icicle 在右（Slot 1）
    [InlineData(false)]  // Icicle 在左（Slot 0），Hologram Projector 在右（Slot 1）
    public void Issue28_HologramProjector_Plus_Icicle_ShouldTriggerBothStartOfFightFreezes(bool projectorOnLeft)
    {
        var repo = Fx.Repo;
        var holoTpl = repo.GetCard(HologramProjectorId)!;
        var icicleTpl = repo.GetCard(IcicleId)!;

        var p1 = new PlayerState("p1_holo", "Dooley", HeroNames.Dooley, 2000, 10, 0, unlockedHandSlots: 10);
        var holo = new CardInstance(holoTpl, CardTier.Gold, instanceId: "p1_holo_card");
        var icicle = new CardInstance(icicleTpl, CardTier.Silver, instanceId: "p1_icicle_card");
        if (projectorOnLeft)
        {
            Assert.True(p1.Hand.TryPlaceOrShift(holo, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(icicle, 1));
            Assert.True(holo.StartSlot < icicle.StartSlot);
        }
        else
        {
            Assert.True(p1.Hand.TryPlaceOrShift(icicle, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(holo, 1));
            Assert.True(icicle.StartSlot < holo.StartSlot);
        }

        var p2 = new PlayerState("p2_target", "Enemy", HeroNames.Vanessa, 2000, 10, 0, unlockedHandSlots: 10);
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyActiveItem("opp_1"), 0));
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyActiveItem("opp_2"), 1));
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyActiveItem("opp_3"), 2));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 2801, recordTimeline: false, recordEvents: true);

        // 全息投影仪必须在 t=0 变形为冰片
        var t0Transforms = res.Events.Where(e => e.TimeMs == 0 && e.Type == CombatEventType.CardTransformed).ToList();
        Assert.Single(t0Transforms);

        // t=0 必须产生 2 次冻结事件（原冰片 + 变形出的新冰片各自触发一次 TTriggerOnFightStarted）
        var t0Freezes = res.Events.Where(e => e.TimeMs == 0 && e.Type == CombatEventType.FreezeApplied).ToList();
        Assert.Equal(2, t0Freezes.Count);
        Assert.Equal(2, t0Freezes.Select(f => f.SourceCardInstanceId).Distinct().Count());

        // 严格验证从左到右触发顺序：全息投影仪在左时新冰片先冻结，原冰片在左时原冰片先冻结
        if (projectorOnLeft)
        {
            Assert.NotEqual("p1_icicle_card", t0Freezes[0].SourceCardInstanceId);
            Assert.Equal("p1_icicle_card", t0Freezes[1].SourceCardInstanceId);
        }
        else
        {
            Assert.Equal("p1_icicle_card", t0Freezes[0].SourceCardInstanceId);
            Assert.NotEqual("p1_icicle_card", t0Freezes[1].SourceCardInstanceId);
        }
    }

    [Fact]
    public void Issue28_Generalized_StartOfFightEnchantmentAddedByImmediateAbility_ShouldTriggerItsFightStartEffect()
    {
        var repo = Fx.Repo;
        // 寻找一个自带 Icy 附魔且该 Icy 附魔具备 TTriggerOnFightStarted 冻结能力的真实卡牌（如 Cloche Hat / Holsters）
        var enchantTargetTpl = repo.AllItems.First(c =>
            c.Enchantments != null
            && c.Enchantments.TryGetValue("Icy", out var icy)
            && icy.Abilities != null
            && icy.Abilities.Values.Any(a => a.Trigger?.Type == "TTriggerOnFightStarted" && a.Action?.Type == "TActionCardFreeze"));

        // 合成一个 Immediate 开战附魔卡，在 t=0 给右侧物品赋予 Icy 附魔
        var enchanterTpl = new CardTemplate
        {
            Id = "test_immediate_icy_enchanter",
            InternalName = "TestImmediateIcyEnchanter",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData { AbilityIds = ["0"] }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Immediate",
                    Trigger = new RuleNode { Type = "TTriggerOnFightStarted" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardEnchant",
                        Enchantment = "Icy",
                        Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
                        Target = new RuleNode
                        {
                            Type = "TTargetCardSection",
                            TargetSection = "SelfHand",
                            ExcludeSelf = true
                        }
                    }
                }
            }
        };

        var p1 = new PlayerState("p1_ench_fs", "Dooley", HeroNames.Dooley, 2000, 10, 0, unlockedHandSlots: 10);
        Assert.True(p1.Hand.TryPlaceOrShift(new CardInstance(enchanterTpl, CardTier.Bronze, instanceId: "p1_enchanter"), 0));
        Assert.True(p1.Hand.TryPlaceOrShift(new CardInstance(enchantTargetTpl, enchantTargetTpl.DefaultTier, instanceId: "p1_target_item"), 1));

        var p2 = new PlayerState("p2_ench_fs", "Enemy", HeroNames.Vanessa, 2000, 10, 0, unlockedHandSlots: 10);
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyActiveItem("opp_a"), 0));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 2802, recordTimeline: false, recordEvents: true);
        var t0Freezes = res.Events.Where(e => e.TimeMs == 0 && e.Type == CombatEventType.FreezeApplied).ToList();
        Assert.NotEmpty(t0Freezes);
        Assert.Contains(t0Freezes, f => f.SourceCardInstanceId == "p1_target_item");
    }

    // =========================================================================
    // 3. #29：马克再生任务（Life Conduit）及同族三兄弟第二阶段任务全链路验证
    // =========================================================================

    [Fact]
    public void Issue29_LifeConduit_Quest2_ShouldCompleteInCombat_ByDirectScalingAndByAura_AndPersist()
    {
        var repo = Fx.Repo;
        var conduitTpl = repo.GetCard(LifeConduitId)!;

        // 场景 A：Life Conduit 已完成 Quest_1（每次 Regen +Custom_0），靠战中频繁触发 Regen 突破 75 RegenApplyAmount
        var p1 = new PlayerState("p1_lc_direct", "Mak", HeroNames.Mak, 10000, 10, 0, unlockedHandSlots: 10);
        var conduit = new CardInstance(conduitTpl, CardTier.Diamond, instanceId: "p1_conduit"); // Diamond Custom_0 = 8，只需 9 次 Regen 即达 80
        conduit.CompletedQuests.Add("Quest_1");
        conduit.QuestProgress["Quest_1"] = 8;
        conduit.RebuildTierAndEnchantmentData();
        Assert.True(p1.Hand.TryPlaceOrShift(conduit, 0));

        // 放一个每 1s 触发一次 Regen 的高速辅助件，确保战中多次触发 q1
        var fastRegenTpl = new CardTemplate
        {
            Id = "test_fast_regen",
            InternalName = "TestFastRegen",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["CooldownMax"] = 1000,
                        ["Multicast"] = 1,
                        ["RegenApplyAmount"] = 5
                    },
                    AbilityIds = ["0"]
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerRegenApply",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Self" }
                    }
                }
            }
        };
        Assert.True(p1.Hand.TryPlaceOrShift(new CardInstance(fastRegenTpl, CardTier.Bronze, instanceId: "p1_regen_bot"), 2));

        var p2 = new PlayerState("p2_dummy", "Dummy", HeroNames.Vanessa, 20000, 10, 0, 5);
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyActiveItem("opp_slow", cooldownMs: 10000), 0));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 2901, recordTimeline: true, recordEvents: true);
        Assert.Contains(res.Events, e => e.Type == CombatEventType.QuestCompleted && e.SourceCardInstanceId == "p1_conduit" && e.Detail == "Quest_2");

        // 战中完成 Quest_2 后，时间轴末期 Life Conduit 必须即时刷出 Multicast = 2
        Assert.Contains(res.Timeline, tf => tf.Cards.Any(c => c.InstanceId == "p1_conduit" && c.Multicast >= 2));

        var permSync = CombatSimulator.SyncPermanentChangesBack(res, p1);
        Assert.Contains("Quest_2", conduit.CompletedQuests);
        Assert.True(conduit.QuestProgress.GetValueOrDefault("Quest_2", 0) >= 1);
        Assert.Contains(permSync.UpdatedCards, d => d.InstanceId == "p1_conduit" && d.NewlyCompletedQuests.Contains("Quest_2"));

        // 场景 B：未完成 Quest_1 时，通过光环（TAuraActionCardModifyAttribute +80 RegenApplyAmount）在战中与局外均应触发 Quest_2 并获得 +1 Multicast
        var regenAuraSkillTpl = new CardTemplate
        {
            Id = "test_regen_aura_80",
            InternalName = "TestRegenAura80",
            Type = "Skill",
            Size = "Medium",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData { AuraIds = ["0"] }
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "RegenApplyAmount",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand" }
                    }
                }
            }
        };
        regenAuraSkillTpl.Auras["0"].Action = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TAuraActionCardModifyAttribute","AttributeType":"RegenApplyAmount","Operation":"Add","Value":{"$type":"TFixedValue","Value":80.0},"Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand"}}""",
            GameDatabaseLoader.JsonOptions)!;

        // B1. 战中光环触发
        var p1Aura = new PlayerState("p1_lc_aura", "Mak", HeroNames.Mak, 5000, 10, 0, unlockedHandSlots: 10);
        var conduitAura = new CardInstance(conduitTpl, CardTier.Bronze, instanceId: "p1_conduit_aura");
        Assert.True(p1Aura.Hand.TryPlaceOrShift(conduitAura, 0));
        p1Aura.Skills.Add(new CardInstance(regenAuraSkillTpl, CardTier.Bronze, instanceId: "p1_aura_skl"));
        var resAura = CombatSimulator.Simulate(repo, p1Aura, p2, seed: 2902, recordTimeline: true, recordEvents: true);
        CombatSimulator.SyncPermanentChangesBack(resAura, p1Aura);
        Assert.Contains("Quest_2", conduitAura.CompletedQuests);
        Assert.Contains(resAura.Timeline, tf => tf.Cards.Any(c => c.InstanceId == "p1_conduit_aura" && c.Multicast >= 2));

        // B2. 局外光环触发（OutOfCombatController.RecalculateOutOfCombatAuras）
        var pOoc = new PlayerState("p_ooc_lc", "Mak", HeroNames.Mak, 500, 10, 50, 5);
        var conduitOoc = new CardInstance(conduitTpl, CardTier.Bronze, instanceId: "ooc_conduit");
        Assert.True(pOoc.Hand.TryPlaceOrShift(conduitOoc, 0));
        pOoc.Skills.Add(new CardInstance(regenAuraSkillTpl, CardTier.Bronze, instanceId: "ooc_aura_skl"));
        var oocBatch = OutOfCombatController.RecalculateOutOfCombatAuras(pOoc, repo);
        Assert.Contains("Quest_2", conduitOoc.CompletedQuests);
        Assert.Contains(conduitOoc, oocBatch.QuestCompletedCards);
        Assert.Equal(2, (int)Math.Round(conduitOoc.GetAttribute("Multicast")));
    }

    [Theory]
    [InlineData(IdolOfDecayId, "PoisonApplyAmount")]
    [InlineData(EternalTorchId, "BurnApplyAmount")]
    public void Issue29_Generalized_IdolOfDecay_And_EternalTorch_Quest2_ShouldCompleteViaAura(string templateId, string attrName)
    {
        var repo = Fx.Repo;
        var tpl = repo.GetCard(templateId)!;
        var auraAction = JsonSerializer.Deserialize<RuleNode>(
            $"{{\"$type\":\"TAuraActionCardModifyAttribute\",\"AttributeType\":\"{attrName}\",\"Operation\":\"Add\",\"Value\":{{\"$type\":\"TFixedValue\",\"Value\":80.0}},\"Target\":{{\"$type\":\"TTargetCardSection\",\"TargetSection\":\"SelfHand\"}}}}",
            GameDatabaseLoader.JsonOptions)!;
        var auraSkillTpl = new CardTemplate
        {
            Id = $"test_aura_{attrName}",
            InternalName = $"TestAura_{attrName}",
            Type = "Skill",
            Size = "Medium",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData> { ["Bronze"] = new TierData { AuraIds = ["0"] } },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Action = auraAction
                }
            }
        };

        var player = new PlayerState("p_sibling_q2", "Mak", HeroNames.Mak, 500, 10, 50, 5);
        var relic = new CardInstance(tpl, tpl.DefaultTier, instanceId: "relic_card");
        Assert.True(player.Hand.TryPlaceOrShift(relic, 0));
        player.Skills.Add(new CardInstance(auraSkillTpl, CardTier.Bronze, instanceId: "aura_skl"));

        OutOfCombatController.RecalculateOutOfCombatAuras(player, repo);
        Assert.Contains("Quest_2", relic.CompletedQuests);
        Assert.Equal(2, (int)Math.Round(relic.GetAttribute("Multicast")));
    }

    // =========================================================================
    // 4. B023：重弩（Heavy Crossbow）弹药消耗与协议帧下发验证
    // =========================================================================

    [Fact]
    public void B023_HeavyCrossbow_ShouldConsumeAmmoEachFire_StopAtZero_AndEmitWireAmmoUpdates()
    {
        var repo = Fx.Repo;
        var crossbowTpl = repo.GetCard(HeavyCrossbowId)!;

        var p1 = new PlayerState("p1_xbow", "Karnok", HeroNames.Karnok, 20000, 10, 0, unlockedHandSlots: 10);
        var xbow = new CardInstance(crossbowTpl, CardTier.Gold, instanceId: "itm_xbow");
        Assert.Equal(5, xbow.EffectiveAmmoMax);
        Assert.True(p1.Hand.TryPlaceOrShift(xbow, 0));

        var p2 = new PlayerState("p2_xbow_tgt", "Enemy", HeroNames.Vanessa, 20000, 10, 0, unlockedHandSlots: 10);
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyActiveItem("opp_dummy", cooldownMs: 10000), 0));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 2301, recordTimeline: true, recordEvents: true);

        // 重弩 Gold 冷却 5s、AmmoMax=5：必须且仅开火 5 次，第 5 次耗尽弹药后停火
        var xbowFires = res.Events.Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "itm_xbow").ToList();
        Assert.Equal(5, xbowFires.Count);

        // 检查协议转换器（CombatSimConverter）在战中帧发射的 ECardAttributeType.Ammo 递减序列（4 -> 3 -> 2 -> 1 -> 0）
        var xbowEntry = new RunState.CardEntry
        {
            InstanceId = "itm_xbow",
            TemplateId = Guid.Parse(HeavyCrossbowId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            State = ECardState.Alive,
        };
        xbowEntry.BindAlignedCoreCard(xbow);
        RunState.PopulateMetaFromTemplate(xbowEntry, Fx.Pool.Get(HeavyCrossbowId), crossbowTpl);
        xbowEntry.Attributes[ECardAttributeType.AmmoMax] = 5;
        xbowEntry.Attributes[ECardAttributeType.Ammo] = 5;

        var p1Map = new Dictionary<string, CardInstance> { ["itm_xbow"] = xbow };
        var p2Map = new Dictionary<string, CardInstance>();
        var wireSim = CombatSimConverter.ToCombatSim(res, repo, p1Map, p2Map, [xbowEntry], []);

        var xbowId = new InstanceId("itm_xbow");
        var midCombatAmmoSeq = new List<int>();
        // 排除末帧战后恢复清理（最后 1 帧会把弹药回满为 5）
        for (int fi = 0; fi < wireSim.Frames.Count - 1; fi++)
        {
            var frame = wireSim.Frames[fi];
            if (frame.CardUpdates != null && frame.CardUpdates.TryGetValue(xbowId, out var cu) && cu.Attributes != null)
            {
                foreach (var (attrType, attrUpd) in cu.Attributes)
                {
                    if (attrType == ECardAttributeType.Ammo)
                        midCombatAmmoSeq.Add(attrUpd.CurrentValue);
                }
            }
        }
        Assert.Equal([4, 3, 2, 1, 0], midCombatAmmoSeq);
    }

    // =========================================================================
    // 5. B020：幸运四叶草 + 打野 2 选进入 Lv2 升级选择「附魔小型」（Shiny!）+ 皇室之刃任务
    // =========================================================================

    [Fact]
    public void B020_LuckyClover_LootToLevel2_ShinyStep_ShouldDealSinglePickAndGiveEnchantedItem()
    {
        var (run, engine) = CreateStartedEngine(EHero.Pygmalien, seed: 2020, startingGold: 50);

        // 装备白银海克斯「幸运四叶草」（MonsterLootBonusChoices = 1）
        run.CustomRules.MonsterLootBonusChoices = 1;
        run.ActiveHextechIds.Add("hex_s_lucky_clover");

        var haladie = AddOwnedItem(run, HaladieId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        var regalBlade = AddOwnedItem(run, RegalBladeId, EInventorySection.Hand, slot: 2, tier: ETier.Bronze);
        Assert.Equal(0, regalBlade.CoreCard!.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 模拟从打野 2 选（CanSelectMultiple=true, CurrentMaxSelections=2）过渡到 Level 2 LevelUp
        run.PendingLevelUps = 1;
        run.State = ERunState.Loot;
        run.SelectionsMadeInCurrentContext = 1;
        run.CurrentMaxSelections = 2;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = true,
            SelectionIsFree = true,
            CanExit = true,
        };
        run.SelectionSet.Clear();

        var lootCoinTpl = Fx.Repo.GetCard(SpareChangeId)!;
        var lootCoinCore = new CardInstance(lootCoinTpl, CardTier.Silver, instanceId: "itm_loot_coin");
        var lootCoinEntry = new RunState.CardEntry
        {
            InstanceId = "itm_loot_coin",
            TemplateId = Guid.Parse(SpareChangeId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
            Owner = null,
            IsFreeCandidate = true,
            State = ECardState.Alive,
        };
        lootCoinEntry.BindAlignedCoreCard(lootCoinCore);
        RunState.PopulateMetaFromTemplate(lootCoinEntry, Fx.Pool.Get(SpareChangeId), lootCoinTpl);
        run.Cards[lootCoinEntry.InstanceId] = lootCoinEntry;
        run.SelectionSet.Add(lootCoinEntry.InstanceId);

        // 选完第 2 件战利品后必须自动退出 Loot 并进入 LevelUp（CanSelectMultiple=false, CurrentMaxSelections=1）
        var lootOut = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId("itm_loot_coin"), Section = EInventorySection.Hand });
        Assert.Null(lootOut.Error);
        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.False(run.SelectionRules.CanSelectMultiple);
        Assert.Equal(1, run.CurrentMaxSelections);

        // 在 LevelUp 中放上「附魔小型」（Shiny!）步骤卡并点选
        foreach (var oldSid in run.SelectionSet.ToList())
            run.Cards.Remove(oldSid);
        run.SelectionSet.Clear();

        var shinyTpl = Fx.Repo.GetCard(ShinyLevelUpStepId)!;
        var shinyCore = new CardInstance(shinyTpl, CardTier.Bronze, instanceId: "stp_shiny_test");
        var shinyEntry = new RunState.CardEntry
        {
            InstanceId = "stp_shiny_test",
            TemplateId = Guid.Parse(ShinyLevelUpStepId),
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            IsFreeCandidate = true,
            State = ECardState.Alive,
        };
        shinyEntry.BindAlignedCoreCard(shinyCore);
        RunState.PopulateMetaFromTemplate(shinyEntry, Fx.Pool.Get(ShinyLevelUpStepId), shinyTpl);
        run.Cards[shinyEntry.InstanceId] = shinyEntry;
        run.SelectionSet.Add(shinyEntry.InstanceId);

        // 1. 选择「附魔小型」（Shiny!）
        var stepOut = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId("stp_shiny_test") });
        Assert.Null(stepOut.Error);
        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.False(run.SelectionRules.CanSelectMultiple);
        Assert.True(run.SelectionRules.SelectionIsFree);
        Assert.Equal(1, run.CurrentMaxSelections);
        Assert.Equal(3, run.SelectionSet.Count);

        var dealtIds = run.SelectionSet.ToList();
        var pickedId = dealtIds[0];
        var pickedCard = run.Cards[pickedId];
        bool pickedIsWeapon = pickedCard.CoreCard?.HasTag("Weapon") == true;
        int ownedCountBefore = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);

        // 2. 选择其中第 1 件附魔小型物品
        var pickOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(pickedId),
            Section = EInventorySection.Hand
        });
        Assert.Null(pickOut.Error);

        // 必须立即离开 LevelUp，绝不要求再选一次
        Assert.NotEqual(ERunState.LevelUp, run.State);
        Assert.DoesNotContain(pickedId, run.SelectionSet);
        Assert.True(run.Cards.ContainsKey(pickedId) && run.Cards[pickedId].Owner == ECombatantId.Player,
            "选中的附魔小型物品必须真实进入玩家手牌（或融合升阶）");
        Assert.Equal(ownedCountBefore + 1, run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item));
        if (pickedIsWeapon)
            Assert.Equal(1, regalBlade.CoreCard!.QuestProgress.GetValueOrDefault("Quest_1", 0));
    }

    // =========================================================================
    // 6. #525–#527：常规 PvE 三选一严格排除事件独占怪（Aleppa Tantius）与远征首领（Bananniboss）
    // =========================================================================

    [Fact]
    public void Wave525_RegularPvEMonsterPool_ShouldExcludeEventAndExpeditionExclusiveBosses_WhilePreservingExplicitPaths()
    {
        const string aleppaTantiusId = "b988bbe5-35cf-445e-bea5-ec54b8daf54a";
        const string banannibossAlwaysId = "2048fa32-9254-4858-8ec4-ad2815977e0b";
        const string banannibossExpeditionId = "1a3f7d6a-3f24-42dc-ba27-9d4bf199d0b8";
        const string familyReunionId = "d0697c4c-2b63-4505-a946-d396493ac8a6";

        var aleppaTpl = Fx.Pool.Get(aleppaTantiusId);
        var bananniBaseTpl = Fx.Pool.Get(banannibossAlwaysId);
        var bananniExpTpl = Fx.Pool.Get(banannibossExpeditionId);
        Assert.NotNull(aleppaTpl);
        Assert.NotNull(bananniBaseTpl);
        Assert.NotNull(bananniExpTpl);

        // 1. 机制层判定：事件独占怪与远征同 MonsterTemplateId 基础卡必须被拦截，但常规 Day 9..12+ 高阶怪不得误杀
        Assert.True(MonsterPool.IsEventOrExpeditionExclusiveCombatEncounter(aleppaTpl, Fx.Pool));
        Assert.True(MonsterPool.IsEventOrExpeditionExclusiveCombatEncounter(bananniBaseTpl, Fx.Pool));
        Assert.False(MonsterPool.IsPlayableCombatEncounter(aleppaTpl, Fx.Pool, Fx.Repo, requireAlwaysSpawning: true));
        Assert.False(MonsterPool.IsPlayableCombatEncounter(bananniBaseTpl, Fx.Pool, Fx.Repo, requireAlwaysSpawning: true));

        // 显式事件 / BossRush / 远征路径（requireAlwaysSpawning: false）仍必须放行
        Assert.True(MonsterPool.IsPlayableCombatEncounter(aleppaTpl, Fx.Pool, Fx.Repo, requireAlwaysSpawning: false));
        Assert.True(MonsterPool.IsPlayableCombatEncounter(bananniBaseTpl, Fx.Pool, Fx.Repo, requireAlwaysSpawning: false));
        Assert.True(MonsterPool.IsPlayableCombatEncounter(bananniExpTpl, Fx.Pool, Fx.Repo, requireAlwaysSpawning: false));

        string[] regularLateBosses =
        [
            "a44c3d18-8968-4956-b3a2-5cbf3b4c12c2", // Yerdan (Day 9)
            "265d1068-e90d-49c4-8013-ed2e856ead8f", // Property Baron (Day 11/12+)
            "96349563-bfb5-46ef-8dff-dbf1ff0d4196", // Eight Arm Davvy (Day 11)
            "fb2e242e-daf3-4771-bede-21b3adf03739", // Awakened District (Day 12+)
            "8f73d2d6-6071-4464-bb19-8e0783de4df0", // Lord Arken (Day 12+)
            "20863550-960f-4713-99eb-2ff2e4cfb3ef", // Morguloth (Day 12+)
            "568d3090-6703-4c42-bd65-ba50f883e869", // Void Golem (Day 12+)
        ];
        foreach (string id in regularLateBosses)
        {
            var tpl = Fx.Pool.Get(id);
            Assert.NotNull(tpl);
            Assert.False(MonsterPool.IsEventOrExpeditionExclusiveCombatEncounter(tpl, Fx.Pool),
                $"常规高阶野怪 {tpl!.InternalName} 不得被误判为事件/远征独占");
            Assert.True(MonsterPool.IsPlayableCombatEncounter(tpl, Fx.Pool, Fx.Repo, requireAlwaysSpawning: true));
        }

        // 2. 全库可实战常规野怪回退池必须排除事件/远征独占怪，且与所有远征 GuidOnly 首领零 MonsterTemplateId 碰撞
        var regularPool = MonsterPool.CollectPlayableCombatEncounters(Fx.Pool, Fx.Repo);
        Assert.Equal(134, regularPool.Count);
        Assert.DoesNotContain(regularPool, c => c.Id.Equals(aleppaTantiusId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(regularPool, c => c.Id.Equals(banannibossAlwaysId, StringComparison.OrdinalIgnoreCase));

        var expeditionMtids = Fx.Pool.OfType("CombatEncounter")
            .Where(c => !string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase) &&
                        c.InternalName.Contains("Expedition", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(c.MonsterTemplateId))
            .Select(c => c.MonsterTemplateId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(regularPool, c => expeditionMtids.Contains(c.MonsterTemplateId));

        // 3. Day 1..15 常规 PvE 三选一高频抽样：绝不再刷出 Aleppa Tantius / Bananniboss
        var rng = new Random(52501);
        for (int day = 1; day <= 15; day++)
        {
            for (int i = 0; i < 60; i++)
            {
                var picks = OfficialDaySchedule.SelectDayMonsters(day, 3, Fx.Pool, Fx.Repo, rng);
                Assert.Equal(3, picks.Count);
                Assert.DoesNotContain(picks, c => c.Id.Equals(aleppaTantiusId, StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(picks, c => c.Id.Equals(banannibossAlwaysId, StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(picks, c => c.Id.Equals(banannibossExpeditionId, StringComparison.OrdinalIgnoreCase));
            }
        }

        // 4. 端到端验证：Day 10 微型世界远征结束后推进到 Day 11/12 Hour 3 常规 PvE 三选一，必须干净退出替换集且不混入 Bananniboss / Aleppa Tantius
        var (run, engine) = CreateStartedEngine(EHero.Stelle, seed: 52502, startingGold: 50);
        run.Day = 10;
        run.Hour = 5;
        run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
        run.ActiveExpeditionId = CardPool.TinyWorldExpeditionRoomId;

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
        // 切至 Day 11 Hour 1：必须清空远征替换集
        run.Day = 11;
        run.Hour = 1;
        shop.DealHourEncounters();
        Assert.Null(run.ActiveReplacementSetId);
        Assert.Null(run.ActiveExpeditionId);

        foreach (uint checkDay in new uint[] { 9, 11, 12, 13 })
        {
            for (int iter = 0; iter < 20; iter++)
            {
                run.Day = checkDay;
                run.Hour = 3;
                shop.DealHourEncounters();
                var dealtIds = run.SelectionSet
                    .Select(sid => run.Cards[sid].TemplateId.ToString())
                    .ToList();
                Assert.Equal(3, dealtIds.Count);
                Assert.DoesNotContain(aleppaTantiusId, dealtIds, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(banannibossAlwaysId, dealtIds, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(banannibossExpeditionId, dealtIds, StringComparer.OrdinalIgnoreCase);
            }
        }

        // 5. 确认 Stelle 显式进入 Family Reunion 事件时，仍可正常刷出 Aleppa Tantius 战斗选项
        var familyReunionTpl = Fx.Pool.Get(familyReunionId);
        Assert.NotNull(familyReunionTpl);
        run.Day = 9;
        run.Hour = 2;
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        var frEntry = new RunState.CardEntry
        {
            InstanceId = "evt_family_reunion",
            TemplateId = Guid.Parse(familyReunionId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = null,
            IsFreeCandidate = true,
            State = ECardState.Alive,
        };
        RunState.PopulateMetaFromTemplate(frEntry, familyReunionTpl, Fx.Repo.GetCard(familyReunionId));
        run.Cards[frEntry.InstanceId] = frEntry;
        run.SelectionSet.Add(frEntry.InstanceId);

        var enterFr = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId("evt_family_reunion") });
        Assert.Null(enterFr.Error);
        var frOptionTemplateIds = run.SelectionSet
            .Select(sid => run.Cards[sid].TemplateId.ToString())
            .ToList();
        Assert.Contains(aleppaTantiusId, frOptionTemplateIds, StringComparer.OrdinalIgnoreCase);
    }
}
