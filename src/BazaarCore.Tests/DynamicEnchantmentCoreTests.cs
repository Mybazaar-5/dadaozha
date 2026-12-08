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
/// #92 全库动态附魔（灵能扩散器 / 实验车库 / 绿幕 / 同步 PvP 无事件缓存 / 战中永久附魔）BazaarCore 核心回归测试。
/// </summary>
public sealed class DynamicEnchantmentCoreTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private const string SpiritDiffuserId = "1b79b3e5-5870-48f7-a877-add0721f9ab6";
    private const string ExperimentalGarageId = "d7cf3ee9-c62f-4832-a1cf-463a65043631";
    private const string GreenScreenId = "62c10400-15b2-4e82-9a14-e75077f4d1ef";

    private static CardTemplate FindEnchantableWeapon(GameDataRepository repo, int skip = 0)
    {
        return repo.AlwaysSpawnableItems
            .Where(c => c.CardSize == CardSize.Small
                && c.Enchantments is { Count: >= 6 }
                && c.Enchantments.ContainsKey("Heavy")
                && c.Enchantments.ContainsKey("Fiery")
                && c.Tiers != null
                && c.Tiers.Values.Any(t => t.Attributes.ContainsKey("CooldownMax"))
                && c.Auras.Count == 0)
            .Skip(skip)
            .First();
    }

    [Fact]
    public void SpiritDiffuser_InCombatTemporaryEnchant_RecordsTemporaryEnchantments_AndPreservesPreCombatNull()
    {
        var repo = Repo.Value;
        var diffuserTpl = repo.GetCard(SpiritDiffuserId);
        Assert.NotNull(diffuserTpl);

        var p1WeaponTpl = FindEnchantableWeapon(repo, 0);
        var p2WeaponTpl = FindEnchantableWeapon(repo, 1);

        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa) { Day = 5, Hour = 3 };
        p1.Attributes["HealthMax"] = 1200;
        p1.CurrentHealth = 1200;
        var diffuser = new CardInstance(diffuserTpl!, CardTier.Gold, instanceId: "p1_diffuser");
        var p1Weapon = new CardInstance(p1WeaponTpl, CardTier.Silver, instanceId: "p1_weapon");
        p1.Hand.TryPlaceAtFirstContiguousEmptySlot(diffuser);
        p1.Hand.TryPlaceAtFirstContiguousEmptySlot(p1Weapon);

        var p2 = new PlayerState("p2", "P2", HeroNames.Dooley) { Day = 5, Hour = 3 };
        p2.Attributes["HealthMax"] = 1200;
        p2.CurrentHealth = 1200;
        var p2Weapon = new CardInstance(p2WeaponTpl, CardTier.Silver, instanceId: "opp_weapon");
        p2.Hand.TryPlaceAtFirstContiguousEmptySlot(p2Weapon);

        var result = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 42,
            recordTimeline: false,
            recordEvents: true,
            syncPermanentChanges: true);

        // 战中两方武器均应被灵能扩散器施加临时附魔并记入 TemporaryEnchantments
        var p1Rec = result.TemporaryEnchantments.FirstOrDefault(r => r.OwnerPlayerId == "p1" && r.CardInstanceId == "p1_weapon");
        var p2Rec = result.TemporaryEnchantments.FirstOrDefault(r => r.OwnerPlayerId == "p2" && r.CardInstanceId == "opp_weapon");
        Assert.NotNull(p1Rec);
        Assert.Null(p1Rec!.PreCombatEnchantment);
        Assert.False(string.IsNullOrWhiteSpace(p1Rec.LastCombatEnchantment));

        Assert.NotNull(p2Rec);
        Assert.Null(p2Rec!.PreCombatEnchantment);
        Assert.False(string.IsNullOrWhiteSpace(p2Rec.LastCombatEnchantment));

        // 战后权威原卡保持无附魔（无残留）
        Assert.Null(p1Weapon.Enchantment);
        Assert.Null(p1Weapon.PermanentEnchantment);
        Assert.Null(p2Weapon.Enchantment);

        // 验证 recordEvents: false（同步 PvP 缓存命中路径）同样完整产出 TemporaryEnchantments
        var silentRes = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 42,
            recordTimeline: false,
            recordEvents: false,
            syncPermanentChanges: false);
        Assert.Contains(silentRes.TemporaryEnchantments, r => r.OwnerPlayerId == "p1" && r.CardInstanceId == "p1_weapon" && r.PreCombatEnchantment == null);
        Assert.Contains(silentRes.TemporaryEnchantments, r => r.OwnerPlayerId == "p2" && r.CardInstanceId == "opp_weapon" && r.PreCombatEnchantment == null);
    }

    [Fact]
    public void ExperimentalGarage_OverwritesPermanentEnchantAndEnchantsUnenchanted_ReportsExactPreCombatBaselines()
    {
        var repo = Repo.Value;
        var garageTpl = repo.GetCard(ExperimentalGarageId);
        Assert.NotNull(garageTpl);

        var w0 = FindEnchantableWeapon(repo, 0);
        var w1 = FindEnchantableWeapon(repo, 1);
        var w2 = FindEnchantableWeapon(repo, 2);

        // P1 持有 1 件永久 Heavy 附魔卡 + 2 件未附魔卡 + 实验车库
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10) { Day = 6, Hour = 4 };
        var p1Heavy = new CardInstance(w0, CardTier.Gold, enchantment: "Heavy", instanceId: "p1_heavy");
        var p1Plain1 = new CardInstance(w1, CardTier.Gold, instanceId: "p1_plain1");
        var p1Plain2 = new CardInstance(w2, CardTier.Gold, instanceId: "p1_plain2");
        var p1Garage = new CardInstance(garageTpl!, CardTier.Gold, instanceId: "p1_garage");
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(p1Heavy));
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(p1Plain1));
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(p1Plain2));
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(p1Garage));

        // P2 也持有实验车库（在开战时把 P1 已附魔的 p1Heavy 临时覆写为其他附魔！）
        var p2 = new PlayerState("p2", "P2", HeroNames.Dooley, initialHealthMax: 1500, unlockedHandSlots: 10) { Day = 6, Hour = 4 };
        var p2Garage = new CardInstance(garageTpl!, CardTier.Gold, instanceId: "opp_garage");
        Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(p2Garage));

        var result = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 99,
            recordTimeline: false,
            recordEvents: false,
            syncPermanentChanges: true);

        // P1 原本永久 Heavy 的卡被敌方车库临时覆写，战后 TemporaryEnchantments 必须指明回退至 "Heavy"
        var heavyRec = result.TemporaryEnchantments.FirstOrDefault(r => r.OwnerPlayerId == "p1" && r.CardInstanceId == "p1_heavy");
        Assert.NotNull(heavyRec);
        Assert.Equal("Heavy", heavyRec!.PreCombatEnchantment);
        Assert.NotEqual("Heavy", heavyRec.LastCombatEnchantment);

        // P1 原本未附魔的 2 张卡被己方车库临时附魔，战后必须指明回退至 null
        var plain1Rec = result.TemporaryEnchantments.FirstOrDefault(r => r.OwnerPlayerId == "p1" && r.CardInstanceId == "p1_plain1");
        var plain2Rec = result.TemporaryEnchantments.FirstOrDefault(r => r.OwnerPlayerId == "p1" && r.CardInstanceId == "p1_plain2");
        Assert.NotNull(plain1Rec);
        Assert.Null(plain1Rec!.PreCombatEnchantment);
        Assert.NotNull(plain2Rec);
        Assert.Null(plain2Rec!.PreCombatEnchantment);

        // 原卡持久状态 100% 保留 Heavy / null
        Assert.Equal("Heavy", p1Heavy.Enchantment);
        Assert.Equal("Heavy", p1Heavy.PermanentEnchantment);
        Assert.Null(p1Plain1.Enchantment);
        Assert.Null(p1Plain2.Enchantment);
    }

    [Fact]
    public void InCombatPermanentEnchant_IsSyncedPermanently_AndNotMarkedAsTemporaryRevert()
    {
        var repo = Repo.Value;
        var targetTpl = FindEnchantableWeapon(repo, 0);

        // 构造战中开场施加 Permanent Fiery 的合成卡
        var permEnchanterTpl = new CardTemplate
        {
            Id = "test_perm_enchanter",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "CombatOnly",
                    Trigger = new RuleNode { Type = "TTriggerOnFightStarted" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardEnchant",
                        Enchantment = "Fiery",
                        Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true }
                    }
                }
            }
        };

        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa) { Day = 2, Hour = 2 };
        p1.Attributes["HealthMax"] = 500;
        p1.CurrentHealth = 500;
        var enchanter = new CardInstance(permEnchanterTpl, CardTier.Bronze, instanceId: "p1_perm_src");
        var target = new CardInstance(targetTpl, CardTier.Bronze, instanceId: "p1_perm_tgt");
        p1.Hand.TryPlaceAtFirstContiguousEmptySlot(enchanter);
        p1.Hand.TryPlaceAtFirstContiguousEmptySlot(target);

        var p2 = new PlayerState("p2", "P2", HeroNames.Dooley) { Day = 2, Hour = 2 };
        p2.Attributes["HealthMax"] = 500;
        p2.CurrentHealth = 500;

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 11, recordTimeline: false, recordEvents: false, syncPermanentChanges: true);

        // 永久附魔应落入 PostCombatPermanentSync 且不误发 TemporaryEnchantments 回退
        Assert.Equal("Fiery", target.Enchantment);
        Assert.Equal("Fiery", target.PermanentEnchantment);
        Assert.DoesNotContain(res.TemporaryEnchantments, r => r.CardInstanceId == "p1_perm_tgt");
        Assert.NotNull(res.PostCombatPermanentSync);
        Assert.Contains(res.PostCombatPermanentSync!.UpdatedCards, u => u.InstanceId == "p1_perm_tgt" && u.EnchantmentChanged && u.NewEnchantment == "Fiery");
    }

    [Fact]
    public void TemporaryEnchantFollowedByTemporaryTransform_RecordsBothTransformAndEnchantReverts()
    {
        var repo = Repo.Value;
        var targetTpl = FindEnchantableWeapon(repo, 0);
        var replaceTpl = FindEnchantableWeapon(repo, 3);

        // 合成测试卡：开战先临时附魔 Fiery（High），再临时变形为另一把武器（Medium）——复现 Green Screen 链路
        var comboTpl = new CardTemplate
        {
            Id = "test_temp_enchant_then_transform",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "CombatOnly",
                    Priority = "High",
                    Trigger = new RuleNode { Type = "TTriggerOnFightStarted" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardEnchant",
                        Enchantment = "Fiery",
                        Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
                        Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true }
                    }
                },
                ["1"] = new()
                {
                    Id = "1",
                    ActiveIn = "HandOnly",
                    WorksIn = "CombatOnly",
                    Priority = "Medium",
                    Trigger = new RuleNode { Type = "TTriggerOnFightStarted" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardTransform",
                        Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
                        Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true },
                        SpawnContext = new RuleNode
                        {
                            Type = "TSpawnContextQuery",
                            Limit = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(1.0) },
                            Groups =
                            [
                                new RuleNode
                                {
                                    Type = "TSpawnGroup",
                                    Limit = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(1.0) },
                                    Filters =
                                    [
                                        new RuleNode { Type = "TSpawnFilterIdList", Ids = [replaceTpl.Id] }
                                    ]
                                }
                            ]
                        }
                    }
                }
            }
        };

        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa) { Day = 3, Hour = 3 };
        p1.Attributes["HealthMax"] = 600;
        p1.CurrentHealth = 600;
        var combo = new CardInstance(comboTpl, CardTier.Bronze, instanceId: "p1_combo");
        var origCard = new CardInstance(targetTpl, CardTier.Bronze, instanceId: "p1_orig");
        p1.Hand.TryPlaceAtFirstContiguousEmptySlot(combo);
        p1.Hand.TryPlaceAtFirstContiguousEmptySlot(origCard);

        var p2 = new PlayerState("p2", "P2", HeroNames.Dooley) { Day = 3, Hour = 3 };
        p2.Attributes["HealthMax"] = 600;
        p2.CurrentHealth = 600;

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 23, recordTimeline: false, recordEvents: false, syncPermanentChanges: true);

        Assert.Contains(res.TemporaryTransforms, t => t.OwnerPlayerId == "p1" && t.OriginalCardInstanceId == "p1_orig");
        Assert.Contains(res.TemporaryEnchantments, e => e.OwnerPlayerId == "p1" && e.CardInstanceId == "p1_orig" && e.PreCombatEnchantment == null && e.LastCombatEnchantment == "Fiery");
        Assert.Null(origCard.Enchantment);
    }

    [Fact]
    public void AbilityExecutor_OnBoardTopologyChanged_FiresImmediatelyOnAllEnchantPaths()
    {
        var repo = Repo.Value;
        var targetTpl = FindEnchantableWeapon(repo, 0);
        var p = new PlayerState("p1", "P1", HeroNames.Vanessa);
        var src = new CardInstance(targetTpl, CardTier.Bronze, enchantment: "Heavy", instanceId: "src");
        var tgt = new CardInstance(targetTpl, CardTier.Bronze, instanceId: "tgt");
        p.Hand.TryPlaceAtFirstContiguousEmptySlot(src);
        p.Hand.TryPlaceAtFirstContiguousEmptySlot(tgt);

        int topologyCount = 0;
        int enchantCount = 0;
        var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p, null, new Random(1))
        {
            SelfCard = src,
            OnCardEnchanted = (_, _) => enchantCount++,
            OnBoardTopologyChanged = (_, _) => topologyCount++
        };

        // 1. TActionCardEnchant
        var actEnchant = new RuleNode
        {
            Type = "TActionCardEnchant",
            Enchantment = "Fiery",
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true }
        };
        AbilityExecutor.ExecuteAction(actEnchant, src, ctx);
        Assert.Equal(1, enchantCount);
        Assert.Equal(1, topologyCount);

        // 2. TActionCardEnchantRandom
        var actRandom = new RuleNode
        {
            Type = "TActionCardEnchantRandom",
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true }
        };
        AbilityExecutor.ExecuteAction(actRandom, src, ctx);
        Assert.Equal(2, enchantCount);
        Assert.Equal(2, topologyCount);

        // 3. TActionCardEnchantRemove
        var actRemove = new RuleNode
        {
            Type = "TActionCardEnchantRemove",
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true }
        };
        AbilityExecutor.ExecuteAction(actRemove, src, ctx);
        Assert.Equal(3, enchantCount);
        Assert.Equal(3, topologyCount);

        // 4. TActionCardUpgrade 继承源卡 Heavy 附魔
        var actUpgrade = new RuleNode
        {
            Type = "TActionCardUpgrade",
            InheritEnchantment = true,
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true }
        };
        AbilityExecutor.ExecuteAction(actUpgrade, src, ctx);
        Assert.Equal("Heavy", tgt.Enchantment);
        Assert.Equal(4, enchantCount);
        Assert.Equal(4, topologyCount);
    }
}
