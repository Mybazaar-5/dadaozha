using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 战斗跨阵营全局优先级归并、分区稳定排序、次帧连锁与 Immediate 特权（方案 2-B / 3-A）
/// 以及 20 FPS 成环光环步进与军师多线程并发隔离专项回归测试套件。
/// </summary>
public sealed class CombatPriorityAndChainTimingTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private const string ParachuteId = "0eda3b66-76dc-4a45-b3b7-5bb12d26c655";
    private const string HangGliderId = "e58f2534-e50e-49da-acdf-5bb270d77a3c";
    private const string SlumberingPrimordialId = "9b739ba9-9278-45cb-9635-9ae48ac942c7";
    private const string ArtificialHeartId = "f40d7225-0671-4eab-a399-0dae3e6e5c7a";
    private const string FieryRebirthId = "09c59ebf-d2f9-4862-9c30-396b9ddfdd89";
    private const string BoxOfFireworksId = "6f65b541-ec4e-4475-8ca1-fa8546aa2477";
    private const string GrabinatorId = "bd46ceff-a181-49f2-ac60-a769a062cb6d";
    private const string FlambergeId = "8938035e-be96-4827-bd34-7258253bd942";
    private const string ChickenCannonId = "d5dd20ef-31ad-4eb7-af8d-3a42eb3008d3";
    private const string FireClawId = "e3070870-881c-497d-879f-2d91e962e0e2";

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)
           ?? throw new InvalidOperationException($"RuleNode 反序列化失败: {json}");

    private static PlayerState CreatePlayer(string id, string hero = HeroNames.Vanessa, int hp = 5000)
        => new(id, id, hero, initialHealthMax: hp, initialPrestige: 20, initialGold: 10, unlockedHandSlots: 10);

    private static CardInstance CreateRealCard(string templateId, CardTier? tier = null, string? enchantment = null, string? instanceId = null)
    {
        var tpl = Repo.Value.GetCard(templateId)
                  ?? throw new InvalidOperationException($"未找到模板 {templateId}");
        return new CardInstance(tpl, tier, enchantment, instanceId);
    }

    private static CardInstance CreateSyntheticCard(
        string id,
        string type,
        Dictionary<string, AbilityDefinition> abilities,
        Dictionary<string, double>? attrs = null,
        List<string>? tags = null,
        string? instanceId = null,
        int startSlot = -1)
    {
        var tierAttrs = attrs != null ? new Dictionary<string, double>(attrs) : new Dictionary<string, double>();
        var tpl = new CardTemplate
        {
            TypeDiscriminator = type switch
            {
                "Skill" => "TCardSkill",
                "PlayerEffect" => "TCardPlayerEffect",
                "SocketEffect" => "TCardSocketEffect",
                _ => "TCardItem"
            },
            Id = id,
            InternalName = id,
            Type = type,
            Size = "Small",
            StartingTier = "Silver",
            Tags = tags ?? new List<string>(),
            Attributes = tierAttrs,
            Abilities = abilities,
            Tiers = new Dictionary<string, TierData>
            {
                ["Silver"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(tierAttrs),
                    AbilityIds = abilities.Keys.ToList()
                }
            }
        };
        var inst = new CardInstance(tpl, CardTier.Silver, null, instanceId ?? id);
        if (startSlot >= 0) inst.StartSlot = startSlot;
        return inst;
    }

    // =========================================================================
    // 1. 跨阵营队列优先级不倒挂（P1 Lowest vs P2 Highest）
    // =========================================================================

    [Fact]
    public void CrossSideQueuedPriority_NeverInverts_HighestAlwaysBeatsLowestAcrossSeeds()
    {
        var repo = Repo.Value;

        // 分别选取 IsP1FirstForTick(seed, 1000) == true 与 false 的种子，验证两者均严格 P2 Highest 先于 P1 Lowest 出队
        int seedP1First = Enumerable.Range(1, 500).First(s => CombatSimulator.IsP1FirstForTick(s, 1000));
        int seedP2First = Enumerable.Range(1, 500).First(s => !CombatSimulator.IsP1FirstForTick(s, 1000));

        foreach (int seed in new[] { seedP1First, seedP2First })
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);

            // t=950ms P1 开火触发双方各自的非 Immediate 被动（同帧入队，次帧 t=1000ms 出队）
            var driver = CreateSyntheticCard(
                "driver", "Item",
                attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1, ["DamageAmount"] = 1 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                });
            var p1Lowest = CreateSyntheticCard(
                "p1_lowest", "Item",
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Lowest",
                        Trigger = ParseNode("""{"$type":"TTriggerOnItemUsed","Subject":{"$type":"TTargetCardSection","TargetSection":"AllHands"}}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":11},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                });
            var p2Highest = CreateSyntheticCard(
                "p2_highest", "Item",
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Highest",
                        Trigger = ParseNode("""{"$type":"TTriggerOnItemUsed","Subject":{"$type":"TTargetCardSection","TargetSection":"AllHands"}}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":22},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                });

            Assert.True(p1.Hand.TryPlaceOrShift(driver, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(p1Lowest, 1));
            Assert.True(p2.Hand.TryPlaceOrShift(p2Highest, 0));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: seed, recordEvents: true);
            var t1000Dmgs = res.Events
                .Where(e => e.TimeMs == 1000 && e.Type == CombatEventType.DamageApplied)
                .ToList();

            Assert.Equal(2, t1000Dmgs.Count);
            Assert.Equal(p2Highest.InstanceId, t1000Dmgs[0].SourceCardInstanceId);
            Assert.Equal(p1Lowest.InstanceId, t1000Dmgs[1].SourceCardInstanceId);
        }
    }

    // =========================================================================
    // 2. 跨阵营同步触发优先级不倒挂 & 同级 64 种子公平破平
    // =========================================================================

    [Fact]
    public void CrossSideSyncTriggers_PriorityNeverInverts_AndSameTierBreaksTiesFairlyAcross64Seeds()
    {
        var repo = Repo.Value;

        // (A) 跨阵营不同优先级：TTriggerOnFightStarted 中 P1 Low 必晚于 P2 High
        for (int seed = 1; seed <= 12; seed++)
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);
            p1.Hand.TryAddAuto(CreateSyntheticCard("p1_low", "Item", new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Low",
                    Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":7},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            }));
            p2.Hand.TryAddAuto(CreateSyntheticCard("p2_high", "Item", new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "High",
                    Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":9},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            }));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: seed, recordEvents: true);
            var t0Dmgs = res.Events.Where(e => e.TimeMs == 0 && e.Type == CombatEventType.DamageApplied).ToList();
            Assert.Equal(2, t0Dmgs.Count);
            Assert.Equal("p2_high", t0Dmgs[0].SourceCardInstanceId);
            Assert.Equal("p1_low", t0Dmgs[1].SourceCardInstanceId);
        }

        // (B) 双侧同 Priority(Medium) 跨 64 种子：先手率均衡且同种子 100% 比特级复现
        int p1FirstCount = 0;
        for (int seed = 1; seed <= 64; seed++)
        {
            PlayerState MakeSide(string id)
            {
                var p = CreatePlayer(id, HeroNames.Vanessa, 5000);
                p.Hand.TryAddAuto(CreateSyntheticCard(id + "_med", "Item", new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":5},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }));
                return p;
            }

            var r1 = CombatSimulator.Simulate(repo, MakeSide("p1"), MakeSide("p2"), seed: seed, recordEvents: true);
            var r2 = CombatSimulator.Simulate(repo, MakeSide("p1"), MakeSide("p2"), seed: seed, recordEvents: true);
            var first1 = r1.Events.First(e => e.TimeMs == 0 && e.Type == CombatEventType.DamageApplied).SourceCardInstanceId;
            var first2 = r2.Events.First(e => e.TimeMs == 0 && e.Type == CombatEventType.DamageApplied).SourceCardInstanceId;
            Assert.Equal(first1, first2);
            if (first1 == "p1_med") p1FirstCount++;
        }

        Assert.InRange(p1FirstCount, 20, 44);
    }

    // =========================================================================
    // 3. TTriggerOnPlayerDied 跨阵营隔离：对手 Artificial Heart 不被 savingCard 拦截
    // =========================================================================

    [Fact]
    public void OnPlayerDied_CrossSideIsolation_ArtificialHeartNotBlockedBySubjectSavingCard()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 2000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 100);

        // P1 持有真实 Artificial Heart（当任意敌方/濒死触发时，Ab[3] Immediate 扣自身 10% MaxHP 并清毒/烧/回血）
        var artificialHeart = CreateRealCard(ArtificialHeartId, CardTier.Legendary, instanceId: "p1_art_heart");
        var p1Nuker = CreateSyntheticCard(
            "p1_nuker", "Item",
            attrs: new() { ["CooldownMax"] = 1000, ["DamageAmount"] = 150 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });
        Assert.True(p1.Hand.TryPlaceOrShift(artificialHeart, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(p1Nuker, 2));

        // P2 持有 2 张限次复活技能：第 1 次濒死只消费第 1 张，第 2 张留到第 2 次濒死
        var rev1 = CreateRealCard(FieryRebirthId, CardTier.Diamond, instanceId: "p2_rev_1");
        var rev2 = CreateRealCard(FieryRebirthId, CardTier.Diamond, instanceId: "p2_rev_2");
        p2.Skills.Add(rev1);
        p2.Skills.Add(rev2);

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 303, recordTimeline: true, recordEvents: true);

        // P2 的两张 Fiery Rebirth 应分别在两次濒死（950ms 与 1950ms）按序消耗，绝不同帧双消耗
        var p2Revives = res.Events
            .Where(e => e.Type == CombatEventType.HealApplied && e.TargetPlayerId == "p2" && (e.SourceCardInstanceId == "p2_rev_1" || e.SourceCardInstanceId == "p2_rev_2"))
            .ToList();
        Assert.Equal(2, p2Revives.Count);
        Assert.NotEqual(p2Revives[0].TimeMs, p2Revives[1].TimeMs);
        Assert.Equal("p2_rev_1", p2Revives[0].SourceCardInstanceId);
        Assert.Equal("p2_rev_2", p2Revives[1].SourceCardInstanceId);

        // 同时 P1 的 Artificial Heart 不受 P2 savingCard 截断影响，正常扣减 P1 MaxHP
        var snap1000 = res.Timeline.First(t => t.TimeMs == 1000);
        Assert.True(snap1000.P1MaxHp < 2000, $"P1 Artificial Heart 应在 P2 濒死时正常触发扣减 MaxHP，实际={snap1000.P1MaxHp}");
    }

    // =========================================================================
    // 4. TTriggerOnBeforeCardDestroyed 跨阵营合并：Grabinator(Immediate) 先于 Box of Fireworks(Medium) 且变形延后
    // =========================================================================

    [Fact]
    public void OnBeforeCardDestroyed_CrossSideMerged_GrabinatorImmediateRunsBeforeBoxOfFireworksMedium_AndTransformsDefer()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
        var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);

        // Box of Fireworks (Medium, TTriggerOnBeforeCardDestroyed: Burn=Medium, TransformDestroyed=Highest)
        // Grabinator (Gold, TTriggerOnCardFired 摧毁对手 Medium 物品；TTriggerOnBeforeCardDestroyed Source=Self: Immediate/Highest 递增 + Immediate Transform)
        var fireworks = CreateRealCard(BoxOfFireworksId, CardTier.Silver, instanceId: "p1_fireworks");
        var grabinator = CreateRealCard(GrabinatorId, CardTier.Gold, instanceId: "p2_grabinator");
        // 开局冻结 P1 Box of Fireworks，确保由 P2 Grabinator 亲手开火摧毁它（满足 Grabinator Trigger.Source = Self）
        var p2Freezer = CreateSyntheticCard(
            "p2_freeze_bof", "Item",
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "High",
                    Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                    Action = ParseNode("""{"$type":"TActionCardFreeze","ReferenceValue":{"$type":"TFixedValue","Value":15000},"Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                }
            });

        Assert.True(p1.Hand.TryPlaceOrShift(fireworks, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(grabinator, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(p2Freezer, 2));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 404, recordEvents: true);

        int grabinatorCounterIdx = res.Events.FindIndex(e =>
            e.Type == CombatEventType.CardAttributeModified
            && e.TargetCardInstanceId == grabinator.InstanceId
            && e.Detail == "Custom_0");
        int fireworksBurnIdx = res.Events.FindIndex(e =>
            e.Type == CombatEventType.BurnApplied
            && e.SourceCardInstanceId == fireworks.InstanceId);
        int fireworksTransformIdx = res.Events.FindIndex(e =>
            e.Type == CombatEventType.CardTransformed
            && (e.SourceCardInstanceId == fireworks.InstanceId || (e.Detail?.StartsWith(fireworks.InstanceId + "->", StringComparison.Ordinal) ?? false)));
        int grabinatorTransformIdx = res.Events.FindIndex(e =>
            e.Type == CombatEventType.CardTransformed
            && (e.SourceCardInstanceId == grabinator.InstanceId || (e.Detail?.StartsWith(grabinator.InstanceId + "->", StringComparison.Ordinal) ?? false)));

        Assert.True(grabinatorCounterIdx >= 0, "P2 Grabinator 应捕捉自身摧毁 P1 物品并递增 Custom_0");
        Assert.True(fireworksBurnIdx >= 0, "P1 Box of Fireworks 应在被毁前成功打出 Medium Burn 亡语");
        Assert.True(fireworksTransformIdx >= 0, "P1 Box of Fireworks 应触发毁前变形");
        Assert.True(grabinatorTransformIdx >= 0, "P2 Grabinator 应触发毁前变形");
        // 跨阵营归并：P2 Grabinator Immediate 计数必先于 P1 Box of Fireworks Medium Burn；且双方变形统一延后至非变形动作之后执行
        Assert.True(grabinatorCounterIdx < fireworksBurnIdx,
            $"跨阵营归并后 P2 Grabinator Immediate 计数({grabinatorCounterIdx}) 必须先于 P1 Box of Fireworks Medium Burn({fireworksBurnIdx}) 执行");
        Assert.True(fireworksBurnIdx < fireworksTransformIdx && fireworksBurnIdx < grabinatorTransformIdx,
            $"双方变形({fireworksTransformIdx},{grabinatorTransformIdx}) 均应延后至非变形亡语 Burn({fireworksBurnIdx}) 之后执行");
    }

    // =========================================================================
    // 5. 同优先级分区稳定排序不混排（同步 + 队列 + 局外 OutOfCombatController）
    // =========================================================================

    [Fact]
    public void ZoneOrdering_NoInterleaving_SyncQueuedAndOutOfCombat()
    {
        var repo = Repo.Value;

        CardInstance MakeProbe(string type, string instId, string triggerType, int dmgVal, int slot = -1, string activeIn = "HandAndStash")
        {
            return CreateSyntheticCard(
                instId, type,
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = activeIn,
                        Priority = "Medium",
                        Trigger = ParseNode($$$"""{"$type":"{{{triggerType}}}","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfHand"}}"""),
                        Action = ParseNode($$$"""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":{{{dmgVal}}}},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                },
                instanceId: instId,
                startSlot: slot);
        }

        // (A) 战斗同步路径（TTriggerOnFightStarted）与次帧队列路径（TTriggerOnItemUsed）
        foreach (bool testQueuePath in new[] { false, true })
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);
            string trig = testQueuePath ? "TTriggerOnItemUsed" : "TTriggerOnFightStarted";

            var pe = MakeProbe("PlayerEffect", "z_pe", trig, 1);
            var hand2 = MakeProbe("Item", "a_hand_slot2", trig, 2, slot: 2);
            var hand0 = MakeProbe("Item", "z_hand_slot0", trig, 3, slot: 0);
            // 故意让先加入的技能拥有字典序更大的 InstanceId ("z_skill_first" > "a_skill_second")
            var skillFirst = MakeProbe("Skill", "z_skill_first", trig, 4);
            var skillSecond = MakeProbe("Skill", "a_skill_second", trig, 5);
            var sock1 = MakeProbe("SocketEffect", "m_sock_slot1", trig, 6, slot: 1);
            var stash0 = MakeProbe("Item", "0_stash_slot0", trig, 7, slot: 0, activeIn: "HandAndStash");

            p1.PlayerEffects.Add(pe);
            // 故意乱序追加 Hand 验证按 StartSlot 排序
            p1.Hand.Cards.Add(hand2);
            p1.Hand.Cards.Add(hand0);
            p1.Skills.Add(skillFirst);
            p1.Skills.Add(skillSecond);
            p1.SocketEffects.Add(sock1);
            p1.Stash.Cards.Add(stash0);

            if (testQueuePath)
            {
                var driver = CreateSyntheticCard(
                    "driver_slot9", "Item",
                    attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 },
                    abilities: new()
                    {
                        ["0"] = new AbilityDefinition
                        {
                            Id = "0",
                            ActiveIn = "HandOnly",
                            Priority = "Medium",
                            Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                            Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":1},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                        }
                    },
                    instanceId: "driver_slot9",
                    startSlot: 9);
                p1.Hand.Cards.Add(driver);
            }

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 505, recordEvents: true);
            if (!testQueuePath)
            {
                // 同步路径（t=0）：PlayerEffect 排在最前，随后 Hand(slot 0,2) -> Skill(按列表序 z 再 a) -> SocketEffect -> Stash
                var orderedSources = res.Events
                    .Where(e => e.TimeMs == 0 && e.Type == CombatEventType.DamageApplied)
                    .Select(e => e.SourceCardInstanceId)
                    .ToList();
                Assert.Equal(
                    new[] { "z_pe", "z_hand_slot0", "a_hand_slot2", "z_skill_first", "a_skill_second", "m_sock_slot1", "0_stash_slot0" },
                    orderedSources);
            }
            else
            {
                // 次帧队列路径：PlayerEffect 享系统级同步豁免于 t=950ms 执行；其余非 Immediate 被动在 t=1000ms 严格按分区与槽位/列表序出队
                Assert.Contains(res.Events, e => e.TimeMs == 950 && e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "z_pe");
                var queuedSources = res.Events
                    .Where(e => e.TimeMs == 1000 && e.Type == CombatEventType.DamageApplied)
                    .Select(e => e.SourceCardInstanceId)
                    .ToList();
                Assert.Equal(
                    new[] { "z_hand_slot0", "a_hand_slot2", "z_skill_first", "a_skill_second", "m_sock_slot1", "0_stash_slot0" },
                    queuedSources);
            }
        }

        // (B) 局外 OutOfCombatController 分区与槽位保序
        {
            var oocPlayer = CreatePlayer("ooc_p1", HeroNames.Vanessa, 500);
            CardInstance MakeOocGoldProbe(string type, string id, int slot = -1)
                => CreateSyntheticCard(
                    id, type,
                    abilities: new()
                    {
                        ["0"] = new AbilityDefinition
                        {
                            Id = "0",
                            ActiveIn = "HandAndStash",
                            Priority = "Medium",
                            Trigger = ParseNode("""{"$type":"TTriggerOnDayStarted"}"""),
                            Action = ParseNode("""{"$type":"TActionPlayerModifyAttribute","AttributeType":"Gold","Operation":"Add","Value":{"$type":"TFixedValue","Value":1},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                        }
                    },
                    instanceId: id,
                    startSlot: slot);

            oocPlayer.PlayerEffects.Add(MakeOocGoldProbe("PlayerEffect", "ooc_pe"));
            // 故意乱序插入 Hand/SocketEffect/Stash，验证保序读取
            oocPlayer.Hand.Cards.Add(MakeOocGoldProbe("Item", "ooc_hand_2", slot: 2));
            oocPlayer.Hand.Cards.Add(MakeOocGoldProbe("Item", "ooc_hand_0", slot: 0));
            oocPlayer.Skills.Add(MakeOocGoldProbe("Skill", "ooc_skill_z"));
            oocPlayer.Skills.Add(MakeOocGoldProbe("Skill", "ooc_skill_a"));
            oocPlayer.SocketEffects.Add(MakeOocGoldProbe("SocketEffect", "ooc_sock_3", slot: 3));
            oocPlayer.SocketEffects.Add(MakeOocGoldProbe("SocketEffect", "ooc_sock_1", slot: 1));
            oocPlayer.Stash.Cards.Add(MakeOocGoldProbe("Item", "ooc_stash_4", slot: 4));
            oocPlayer.Stash.Cards.Add(MakeOocGoldProbe("Item", "ooc_stash_0", slot: 0));

            var oocRes = OutOfCombatController.OnDayStarted(oocPlayer, repo, new Random(506));
            var names = oocRes.TriggeredAbilityLogs.Select(l => l.Split(':')[0]).ToList();
            Assert.Equal(
                new[] { "ooc_pe", "ooc_hand_0", "ooc_hand_2", "ooc_skill_z", "ooc_skill_a", "ooc_sock_1", "ooc_sock_3", "ooc_stash_0", "ooc_stash_4" },
                names);
        }
    }

    // =========================================================================
    // 6. ResolvePrimaryFiredAbility 取所有 TTriggerOnCardFired 中的最高优先级
    // =========================================================================

    [Fact]
    public void ResolvePrimaryFiredAbility_UsesHighestPriorityOnCardFiredAbility()
    {
        var repo = Repo.Value;

        // 选取 IsP1FirstForTick(seed, 950) == false 的种子，确保 P1 不会因阵营破平侥幸先手
        int seedP2Favored = Enumerable.Range(1, 500).First(s => !CombatSimulator.IsP1FirstForTick(s, 950));

        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);

        // P1 卡：Ab[0]=Low, Ab[1]=Immediate（旧代码误取 Ab[0] Low 导致输给对手 High）
        var multiPrioCard = CreateSyntheticCard(
            "p1_low_then_imm", "Item",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1, ["DamageAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Low",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":5},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                },
                ["1"] = new AbilityDefinition
                {
                    Id = "1",
                    ActiveIn = "HandOnly",
                    Priority = "Immediate",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });

        // P2 卡：High 优先级同帧就绪
        var oppHighCard = CreateSyntheticCard(
            "p2_high_fire", "Item",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1, ["DamageAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "High",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });

        Assert.True(p1.Hand.TryPlaceOrShift(multiPrioCard, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(oppHighCard, 0));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: seedP2Favored, recordEvents: true);
        var t950Fires = res.Events.Where(e => e.TimeMs == 950 && e.Type == CombatEventType.CardFired).ToList();
        Assert.Equal(2, t950Fires.Count);
        Assert.Equal(multiPrioCard.InstanceId, t950Fires[0].SourceCardInstanceId);
        Assert.Equal(oppHighCard.InstanceId, t950Fires[1].SourceCardInstanceId);
    }

    // =========================================================================
    // 7. 真实 Parachute (Immediate) + Hang Glider (Medium)：同帧停飞 + 次帧出伤 + 250ms ICD
    // =========================================================================

    [Fact]
    public void ParachuteImmediate_And_HangGliderMedium_ExactSameTickStopAndNextTickIcdDamage()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Stelle, 5000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);

        var parachute = CreateRealCard(ParachuteId, CardTier.Silver, instanceId: "real_parachute");
        var hangGlider = CreateRealCard(HangGliderId, CardTier.Silver, instanceId: "real_hang_glider");

        // 额外放 3 件会在 t=950ms 同时起飞的小物品，验证 Parachute (Immediate) 在同帧 t=950ms 无视 250ms ICD 将全部起飞物品立刻停飞，
        // 而 Hang Glider (Medium) 的停飞出伤严格延后到次帧起按 250ms ICD 依次结算（1000 / 1250 / 1500ms）！
        var flyerA = CreateSyntheticCard("flyer_a", "Item", new(), attrs: new() { ["CooldownMax"] = 60000 });
        var flyerB = CreateSyntheticCard("flyer_b", "Item", new(), attrs: new() { ["CooldownMax"] = 60000 });
        var flyerC = CreateSyntheticCard("flyer_c", "Item", new(), attrs: new() { ["CooldownMax"] = 60000 });
        var multiLauncher = CreateSyntheticCard(
            "multi_launcher", "Item",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""
                        {
                          "$type":"TActionAnd",
                          "Actions":[
                            {"$type":"TActionCardFlyingStart","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","Conditions":{"$type":"TCardConditionalId","Id":"flyer_a","IsNot":false}}},
                            {"$type":"TActionCardFlyingStart","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","Conditions":{"$type":"TCardConditionalId","Id":"flyer_b","IsNot":false}}},
                            {"$type":"TActionCardFlyingStart","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","Conditions":{"$type":"TCardConditionalId","Id":"flyer_c","IsNot":false}}}
                          ]
                        }
                        """)
                }
            });

        Assert.True(p1.Hand.TryAddAuto(parachute));
        Assert.True(p1.Hand.TryAddAuto(hangGlider));
        Assert.True(p1.Hand.TryAddAuto(flyerA));
        Assert.True(p1.Hand.TryAddAuto(flyerB));
        Assert.True(p1.Hand.TryAddAuto(flyerC));
        Assert.True(p1.Hand.TryAddAuto(multiLauncher));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 707, recordTimeline: true, recordEvents: true);

        // 1. Parachute 为 Immediate：t=950ms 帧内 3 件物品起飞瞬间全部被降落伞当帧立刻停飞（无视 250ms ICD）
        var snap950 = res.Timeline.First(t => t.TimeMs == 950);
        Assert.False(snap950.Cards.First(c => c.InstanceId == flyerA.InstanceId).IsFlying);
        Assert.False(snap950.Cards.First(c => c.InstanceId == flyerB.InstanceId).IsFlying);
        Assert.False(snap950.Cards.First(c => c.InstanceId == flyerC.InstanceId).IsFlying);

        // 2. Hang Glider 停飞出伤（Ab[1]）为 Medium：绝不在 t=950ms 同帧偷跑，而是严格从次帧 1000ms 起按 250ms ICD 分步打出（1000 / 1250 / 1500ms）
        var gliderDmgs = res.Events
            .Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == hangGlider.InstanceId && e.TimeMs < 2000)
            .Select(e => e.TimeMs)
            .ToList();
        Assert.Equal(new[] { 1000, 1250, 1500 }, gliderDmgs);
    }

    // =========================================================================
    // 8. 真实 Slumbering Primordial（克总，方案 2-B）：Low 加攻次帧按低优先级且免 ICD，Low 自充次帧且受 250ms ICD
    // =========================================================================

    [Fact]
    public void SlumberingPrimordial_LowStatGainNextTickBypassesIcd_WhileLowChargeObeys250msIcd()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);

        var primordial = CreateRealCard(SlumberingPrimordialId, CardTier.Gold, instanceId: "real_primordial");
        double initialDmg = primordial.GetAttribute("DamageAmount");
        double perTriggerGain = primordial.GetAttribute("Custom_0");
        Assert.True(perTriggerGain > 0);

        // 放一个同帧监听 Burn 的 Medium 探针（加盾），验证次帧 t=1000ms 时 Medium 探针先于克总 Low 加攻执行
        var medBurnProbe = CreateSyntheticCard(
            "med_burn_probe", "Item",
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardPerformedBurn","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfBoard"}}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":13},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                }
            });

        // 1000ms 开火连续施加 3 次同类 Burn（S21 克总将自充拆分为 Ab[4](Poison)/Ab[5](Freeze)/Ab[6](Burn)，
        // 同类 3 次 Burn 验证克总同帧不抢跑、次帧免 ICD 全额加 3*Custom_0，且单一自充能力 Ab[6] 按 250ms ICD 串行）
        var statusDriver = CreateSyntheticCard(
            "status_driver", "Item",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""
                        {
                          "$type":"TActionAnd",
                          "Actions":[
                            {"$type":"TActionPlayerBurnApply","ReferenceValue":{"$type":"TFixedValue","Value":2},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}},
                            {"$type":"TActionPlayerBurnApply","ReferenceValue":{"$type":"TFixedValue","Value":2},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}},
                            {"$type":"TActionPlayerBurnApply","ReferenceValue":{"$type":"TFixedValue","Value":2},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}
                          ]
                        }
                        """)
                }
            });

        Assert.True(p1.Hand.TryPlaceOrShift(primordial, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(medBurnProbe, 3));
        Assert.True(p1.Hand.TryPlaceOrShift(statusDriver, 4));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 808, recordTimeline: true, recordEvents: true);

        // 1. t=950ms 当帧：克总 Low 加攻绝不偷跑，伤害维持初始值
        var snap950 = res.Timeline.First(t => t.TimeMs == 950);
        Assert.Equal((int)Math.Round(initialDmg), snap950.Cards.First(c => c.InstanceId == primordial.InstanceId).DamageAmount);

        // 2. 次帧 t=1000ms：克总 3 次加攻（3 Burn）按方案 2-B 免 250ms ICD 一次全叠，且排在 Medium 探针之后
        var snap1000 = res.Timeline.First(t => t.TimeMs == 1000);
        Assert.Equal((int)Math.Round(initialDmg + perTriggerGain * 3), snap1000.Cards.First(c => c.InstanceId == primordial.InstanceId).DamageAmount);

        int medShieldIdx = res.Events.FindIndex(e => e.TimeMs == 1000 && e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == medBurnProbe.InstanceId);
        int lowDmgGainIdx = res.Events.FindIndex(e => e.TimeMs == 1000 && e.Type == CombatEventType.CardAttributeModified && e.TargetCardInstanceId == primordial.InstanceId && e.Detail == "DamageAmount");
        Assert.True(medShieldIdx >= 0 && lowDmgGainIdx >= 0 && medShieldIdx < lowDmgGainIdx,
            $"次帧 t=1000ms 中 Medium 探针({medShieldIdx}) 应严格先于克总 Low 加攻({lowDmgGainIdx}) 结算");

        // 3. 克总 Burn 自充（S21 Ab[6], Low）仍严格受 250ms ICD 串行限制（1000 / 1250 / 1500ms）
        var chargeTimes = res.Events
            .Where(e => e.Type == CombatEventType.ChargeApplied && e.SourceCardInstanceId == primordial.InstanceId && e.TimeMs < 2000)
            .Select(e => e.TimeMs)
            .ToList();
        Assert.Equal(new[] { 1000, 1250, 1500 }, chargeTimes);
    }

    // =========================================================================
    // 9. 非 Immediate 多跳连锁严格逐帧阶梯推进（杜绝同帧人造立即优先级）
    // =========================================================================

    [Fact]
    public void NonImmediateMultiHopChain_StepsStrictlyOneTickPerHop_NoArtificialSameTickCascade()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);

        // t=950ms: Driver 开火 (Use) ->
        // t=1000ms: HopA (Medium, OnItemUsed -> Shield) ->
        // t=1050ms: HopB (Medium, OnCardPerformedShield -> Burn) ->
        // t=1100ms: HopC (Low, OnCardPerformedBurn -> Poison)
        var driver = CreateSyntheticCard("chain_driver", "Item", new()
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Priority = "Medium",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":1},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
            }
        }, attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 });

        var hopA = CreateSyntheticCard("hop_a", "Item", new()
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Priority = "Medium",
                Trigger = ParseNode("""{"$type":"TTriggerOnItemUsed","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfHand"}}"""),
                Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":5},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
            }
        });

        var hopB = CreateSyntheticCard("hop_b", "Item", new()
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Priority = "Medium",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardPerformedShield","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfBoard"}}"""),
                Action = ParseNode("""{"$type":"TActionPlayerBurnApply","ReferenceValue":{"$type":"TFixedValue","Value":3},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
            }
        });

        var hopC = CreateSyntheticCard("hop_c", "Item", new()
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Priority = "Low",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardPerformedBurn","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfBoard"}}"""),
                Action = ParseNode("""{"$type":"TActionPlayerPoisonApply","ReferenceValue":{"$type":"TFixedValue","Value":2},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
            }
        });

        Assert.True(p1.Hand.TryPlaceOrShift(driver, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(hopA, 1));
        Assert.True(p1.Hand.TryPlaceOrShift(hopB, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(hopC, 3));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 909, recordEvents: true);
        var fireTime = res.Events.First(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == driver.InstanceId).TimeMs;
        var hopATime = res.Events.First(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == hopA.InstanceId).TimeMs;
        var hopBTime = res.Events.First(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == hopB.InstanceId).TimeMs;
        var hopCTime = res.Events.First(e => e.Type == CombatEventType.PoisonApplied && e.SourceCardInstanceId == hopC.InstanceId).TimeMs;

        Assert.Equal(950, fireTime);
        Assert.Equal(1000, hopATime);
        Assert.Equal(1050, hopBTime);
        Assert.Equal(1100, hopCTime);
    }

    // =========================================================================
    // 10. 真 Immediate 数值成长卡（真实 Flamberge）：仍享有同帧结算 + 无视 250ms ICD 特权
    // =========================================================================

    [Fact]
    public void TrueImmediateStatGain_Flamberge_ExecutesSameTickAndBypasses250msIcd()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 5000);

        // 真实 Flamberge：Ab[1] (TTriggerOnPlayerDamaged -> CritChance Add, Priority=Immediate)
        var flamberge = CreateRealCard(FlambergeId, CardTier.Legendary, instanceId: "real_flamberge");
        double baseCrit = flamberge.GetAttribute("CritChance");
        Assert.True(p1.Hand.TryPlaceOrShift(flamberge, 0));

        // 对手 3 把 1000ms 武器于 t=950ms 同帧打中 P1 3 次 -> Flamberge (Immediate) 应在 t=950ms 当帧连续触发 3 次（无视 250ms ICD）
        for (int i = 0; i < 3; i++)
        {
            p2.Hand.TryAddAuto(CreateSyntheticCard($"opp_hit_{i}", "Item", new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","ReferenceValue":{"$type":"TFixedValue","Value":5},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            }, attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 }));
        }

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 1010, recordTimeline: true, recordEvents: true);
        var t950CritGains = res.Events
            .Where(e => e.TimeMs == 950 && e.Type == CombatEventType.CardAttributeModified && e.TargetCardInstanceId == flamberge.InstanceId && e.Detail == "CritChance")
            .ToList();

        Assert.Equal(3, t950CritGains.Count);
        var snap950 = res.Timeline.First(t => t.TimeMs == 950).Cards.First(c => c.InstanceId == flamberge.InstanceId);
        Assert.True(snap950.CritChance > (int)Math.Round(baseCrit),
            $"Flamberge (Immediate) 应在 t=950ms 当帧立即完成暴击成长，实际={snap950.CritChance}, base={baseCrit}");
    }

    // =========================================================================
    // 11. 战中 20 FPS 双炽焰鸡农炮 + 护盾火爪每帧互踩直至 999999 停机
    // =========================================================================

    [Fact]
    public void CombatCyclicAuras_20FpsStep_TwoFieryChickenCannonsAndShieldedFireClaw_SymmetricUntil999999Cap()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 500_000);
        var p2 = CreatePlayer("p2", HeroNames.Pygmalien, 500_000);

        // [Fiery Chicken Cannon (slots 0-1)] [Shielded Fire Claw (slots 2-3)] [Fiery Chicken Cannon (slots 4-5)]
        var leftCannon = CreateRealCard(ChickenCannonId, CardTier.Diamond, enchantment: "Fiery", instanceId: "left_cannon");
        var fireClaw = CreateRealCard(FireClawId, CardTier.Diamond, enchantment: "Shielded", instanceId: "mid_fire_claw");
        var rightCannon = CreateRealCard(ChickenCannonId, CardTier.Diamond, enchantment: "Fiery", instanceId: "right_cannon");

        Assert.True(p1.Hand.TryPlaceOrShift(leftCannon, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(fireClaw, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(rightCannon, 4));

        // 限制模拟时长 4000ms（80 帧），检查前期逐帧对称增长与触顶 999999 后停机不溢出
        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 1111, combatType: "PVP",
            recordTimeline: true, recordEvents: false,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 4000, SandstormEnabled = false });

        var f0 = res.Timeline.First(t => t.TimeMs == 0);
        var f50 = res.Timeline.First(t => t.TimeMs == 50);
        var f100 = res.Timeline.First(t => t.TimeMs == 100);
        var fLast = res.Timeline[^1];

        int left0 = f0.Cards.First(c => c.InstanceId == "left_cannon").DamageAmount;
        int right0 = f0.Cards.First(c => c.InstanceId == "right_cannon").DamageAmount;
        int clawSh0 = f0.Cards.First(c => c.InstanceId == "mid_fire_claw").ShieldApplyAmount;

        int left50 = f50.Cards.First(c => c.InstanceId == "left_cannon").DamageAmount;
        int right50 = f50.Cards.First(c => c.InstanceId == "right_cannon").DamageAmount;
        int clawSh50 = f50.Cards.First(c => c.InstanceId == "mid_fire_claw").ShieldApplyAmount;

        int left100 = f100.Cards.First(c => c.InstanceId == "left_cannon").DamageAmount;
        int right100 = f100.Cards.First(c => c.InstanceId == "right_cannon").DamageAmount;
        int clawShLast = fLast.Cards.First(c => c.InstanceId == "mid_fire_claw").ShieldApplyAmount;
        int leftLast = fLast.Cards.First(c => c.InstanceId == "left_cannon").DamageAmount;
        int rightLast = fLast.Cards.First(c => c.InstanceId == "right_cannon").DamageAmount;

        // 1. 左右两把鸡农炮每帧 100% 对称
        Assert.Equal(left0, right0);
        Assert.Equal(left50, right50);
        Assert.Equal(left100, right100);
        Assert.Equal(leftLast, rightLast);

        // 2. 每 50ms 帧严格增长（20 FPS 互踩）
        Assert.True(left50 > left0, $"50ms 应较 0ms 增长：left0={left0}, left50={left50}");
        Assert.True(left100 > left50, $"100ms 应较 50ms 增长：left50={left50}, left100={left100}");
        Assert.True(clawSh50 > clawSh0, $"火爪护盾 50ms 应较 0ms 增长：clawSh0={clawSh0}, clawSh50={clawSh50}");

        // 3. 面板上限精准封顶 999999，不溢出且不爆数
        Assert.True(clawShLast <= 999_999, $"火爪护盾不得超过 999999，实际={clawShLast}");
        Assert.True(leftLast <= 999_999, $"鸡农炮伤害不得超过 999999，实际={leftLast}");
        Assert.True(clawShLast >= 1000, $"成环持续增长后火爪护盾应显著飙升，实际={clawShLast}");

        // 4. 高基线战中速撞顶验证：确认在 20 FPS 战斗模拟内稳定封顶 999999 不溢出
        var pCap1 = CreatePlayer("pcap1", HeroNames.Vanessa, 5_000_000);
        var pCap2 = CreatePlayer("pcap2", HeroNames.Pygmalien, 5_000_000);
        var capLeft = CreateRealCard(ChickenCannonId, CardTier.Diamond, enchantment: "Fiery", instanceId: "cap_left");
        var capClaw = CreateRealCard(FireClawId, CardTier.Diamond, enchantment: "Shielded", instanceId: "cap_claw");
        var capRight = CreateRealCard(ChickenCannonId, CardTier.Diamond, enchantment: "Fiery", instanceId: "cap_right");
        capClaw.PermanentAdd["BurnApplyAmount"] = 250_000;
        pCap1.Hand.TryPlaceOrShift(capLeft, 0);
        pCap1.Hand.TryPlaceOrShift(capClaw, 2);
        pCap1.Hand.TryPlaceOrShift(capRight, 4);

        var capRes = CombatSimulator.Simulate(
            repo, pCap1, pCap2, seed: 1112, combatType: "PVP",
            recordTimeline: true, recordEvents: false,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 1000, SandstormEnabled = false });
        var capLast = capRes.Timeline[^1];
        Assert.Equal(999_999, capLast.Cards.First(c => c.InstanceId == "cap_claw").ShieldApplyAmount);
        Assert.Equal(999_999, capLast.Cards.First(c => c.InstanceId == "cap_left").DamageAmount);
        Assert.Equal(999_999, capLast.Cards.First(c => c.InstanceId == "cap_right").DamageAmount);
    }

    // =========================================================================
    // 12. 军师多线程 AnalyzeBoard 并发压测（含成环光环盘面，零异常零污染）
    // =========================================================================

    [Fact]
    public void AdvisorAnalyzeBoard_MultiThreadedCyclicBoard_ZeroExceptionsAndNoMutationOfOriginalBoard()
    {
        var repo = Repo.Value;
        var playerBoard = CreatePlayer("advisor_p1", HeroNames.Vanessa, 2500);

        var leftCannon = CreateRealCard(ChickenCannonId, CardTier.Diamond, enchantment: "Fiery", instanceId: "adv_left_cannon");
        var fireClaw = CreateRealCard(FireClawId, CardTier.Diamond, enchantment: "Shielded", instanceId: "adv_fire_claw");
        var rightCannon = CreateRealCard(ChickenCannonId, CardTier.Diamond, enchantment: "Fiery", instanceId: "adv_right_cannon");

        Assert.True(playerBoard.Hand.TryPlaceOrShift(leftCannon, 0));
        Assert.True(playerBoard.Hand.TryPlaceOrShift(fireClaw, 2));
        Assert.True(playerBoard.Hand.TryPlaceOrShift(rightCannon, 4));

        AuraEngine.RecalculateAuras(playerBoard, null, RuleScope.OutOfCombat, 10, 1, repo);
        double origLeftDmg = leftCannon.GetAttribute("DamageAmount");
        double origClawShield = fireClaw.GetAttribute("ShieldApplyAmount");

        // 多线程并发跑 4 路 AnalyzeBoard（每路 12 样本，合计 48 场并行成环战斗模拟）
        var results = new BoardAnalysisResult[4];
        Parallel.For(0, 4, idx =>
        {
            results[idx] = CombatAnalyticsEngine.AnalyzeBoard(
                repo,
                playerBoard,
                new BoardAnalysisOptions
                {
                    SampleCount = 12,
                    MaxDegreeOfParallelism = 4,
                    HorizonMs = 15_000,
                    BaseSeed = 1200 + idx * 100,
                    CombatType = "PVP"
                });
        });

        foreach (var r in results)
        {
            Assert.NotNull(r);
            Assert.Equal(12, r.SampleCount);
            Assert.NotEmpty(r.TotalDamageCurve);
            double peakDmg = r.TotalDamageCurve[^1];
            Assert.True(peakDmg > 0, $"成环鸡农炮+火爪盘面应产生正伤害曲线，实际={peakDmg}");
            Assert.False(double.IsNaN(peakDmg) || double.IsInfinity(peakDmg));
        }

        // 原始 playerBoard 未被并发模拟污染
        Assert.Equal(origLeftDmg, leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(origClawShield, fireClaw.GetAttribute("ShieldApplyAmount"));
    }
}
