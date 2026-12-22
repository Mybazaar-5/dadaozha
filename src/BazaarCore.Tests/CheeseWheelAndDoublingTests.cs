using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Dataset.Simulation;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 奶酪轮（Cheese Wheel）及全库 TReferenceValueCardAttributeUnscaled / TReferenceValuePlayerAttributeUnscaled 翻倍与百分比缩放回归测试。
/// 验证 Unscaled 正确汇总全层加法净值（Base + PermanentAdd + HourAdd + DayAdd + CombatAdd + AuraAdd）并严格排除乘区缩放（AdditiveMult / PureMult），
/// 使 Add/Subtract + Unscaled 实现精确翻倍与复利缩放，同时保证永久属性修改与局外快照不烘焙临时/光环层。
/// </summary>
public sealed class CheeseWheelAndDoublingTests
{
    private const string CheeseWheelId = "45f5bb41-ced2-4f67-b30b-b43f422f1ac5";
    private const string AtlasStoneId = "c39eed44-0e6a-4720-9d70-817b737449ec";
    private const string BottledExplosionId = "c9140667-2263-4b58-b479-3fec3a3779ba";
    private const string RunicBladeId = "11a79e75-592d-4e39-8fb1-f8da7f3ae135";
    private const string FruitPressId = "4fa001c3-dba5-40fa-9674-b61912fa8d2e";
    private const string TorchId = "7206e518-ec85-4524-aa55-ce98fa2f3fad";
    private const string SpotlightId = "a739d8ca-0bb4-4be2-8c52-dc9d6bc23a05";
    private const string CausticSolventId = "b77984de-50e8-4fe6-a8c8-65939fba140e";
    private const string BillboardId = "18e2e46f-6419-44b3-80fa-11b13bc7b831";
    private const string SundererId = "dec20bd9-9c83-4fcb-a5d2-e71352ed78d5";
    private const string BigGunsId = "f380f03c-3c71-4cae-b423-43fa31a5c3a3";
    private const string OvenId = "16667da1-b904-4a3f-a1b5-a18fe4e6705a";
    private const string WindmillId = "ff06b63a-15ee-49be-80b1-5fb52b4e1616";
    private const string ShrinkingPotionId = "8d0795b4-92f2-4191-978a-b8989046b12f";
    private const string EatYouId = "7a4ecd53-fcde-4115-b448-4b71b838ae21";
    private const string BeltId = "4f8bc475-212c-49cf-b3e5-d1f971897a24";

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)
           ?? throw new InvalidOperationException("RuleNode 反序列化失败");

    private static PlayerState CreatePlayer(string id, string hero, int hp = 20000)
        => new(id, id, hero, hp, 20, 10, 10);

    private static CardInstance MakeCard(GameDataRepository repo, string templateId, CardTier? tier = null, string? enchantment = null, string? instanceId = null)
    {
        var tpl = repo.GetCard(templateId) ?? throw new InvalidOperationException($"未找到模板 {templateId}");
        return new CardInstance(tpl, tier, enchantment, instanceId);
    }

    private static CardInstance CreateFlatAuraSkill(string id, string targetTag, string attr, double amount)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Skill",
            Size = "Small",
            StartingTier = "Silver",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Silver"] = new()
                {
                    Attributes = new Dictionary<string, double>(),
                    AbilityIds = [],
                    AuraIds = ["0"]
                }
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Action = ParseNode($$"""
                    {
                      "$type": "TAuraActionCardModifyAttribute",
                      "AttributeType": "{{attr}}",
                      "Operation": "Add",
                      "Value": { "$type": "TFixedValue", "Value": {{amount}} },
                      "Target": {
                        "$type": "TTargetCardSection",
                        "TargetSection": "SelfHand",
                        "ExcludeSelf": true,
                        "Conditions": {
                          "$type": "TCardConditionalTag",
                          "Tags": ["{{targetTag}}"],
                          "Operator": "Any"
                        }
                      }
                    }
                    """)
                }
            }
        };
        return new CardInstance(tpl, CardTier.Silver, null, $"{id}_inst");
    }

    private static CardInstance CreateSyntheticItem(
        string id,
        Dictionary<string, double> attrs,
        List<string>? tags = null,
        List<string>? hiddenTags = null,
        Dictionary<string, AuraDefinition>? auras = null)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Silver",
            Tags = tags ?? [],
            HiddenTags = hiddenTags ?? [],
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Silver"] = new()
                {
                    Attributes = attrs,
                    AbilityIds = [],
                    AuraIds = auras?.Keys.ToList() ?? []
                }
            },
            Auras = auras ?? new Dictionary<string, AuraDefinition>()
        };
        return new CardInstance(tpl, CardTier.Silver, null, $"{id}_inst");
    }

    [Fact]
    public void CheeseWheel_BaseExponentialDoubling_ShouldDoubleShieldEachFire()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Jules, 50000);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 50000);

        var wheel = MakeCard(repo, CheeseWheelId, CardTier.Silver, instanceId: "cw_base");
        // 加速到 1000ms 便于在沙暴前连续开火多次，0% 暴击保证数值精确
        wheel.PermanentAdd["FlatCooldownReduction"] = 6000;
        p1.Hand.TryAddAuto(wheel);

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 42);
        var shields = res.Events
            .Where(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == wheel.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(5)
            .ToList();

        Assert.Equal(5, shields.Count);
        // 银阶基础 20；Ab[1] (High) 先翻倍再由 Ab[0] (Medium) 施盾：40 -> 80 -> 160 -> 320 -> 640（非退化的 40 -> 60 -> 80 -> 100 -> 120）
        Assert.Equal(new[] { 40, 80, 160, 320, 640 }, shields);
    }

    [Fact]
    public void CheeseWheel_WithFlatShieldAura_AndToxicEnchantment_ShouldDoubleCombinedShieldAndScalePoison()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Jules, 50000);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 50000);

        // 复现玩家截图构筑：金阶毒附魔奶酪轮（基础 20 盾）+ 平加 10 盾食物光环 -> 初始面板 30 盾 / 3 毒
        var wheel = MakeCard(repo, CheeseWheelId, CardTier.Gold, enchantment: "Toxic", instanceId: "cw_toxic");
        wheel.PermanentAdd["FlatCooldownReduction"] = 5000;
        p1.Hand.TryAddAuto(wheel);
        p1.Skills.Add(CreateFlatAuraSkill("food_flat_shield_10", "Food", "ShieldApplyAmount", 10));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 43);
        var shields = res.Events
            .Where(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == wheel.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();
        var poisons = res.Events
            .Where(e => e.Type == CombatEventType.PoisonApplied && e.SourceCardInstanceId == wheel.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();

        Assert.Equal(4, shields.Count);
        Assert.Equal(4, poisons.Count);
        // 含光环初始 30 盾每次严格翻倍：60 -> 120 -> 240 -> 480
        Assert.Equal(new[] { 60, 120, 240, 480 }, shields);
        // 毒附魔光环（10% 护盾）在 Ab[1] 与 Ab[e1] 间即时重算：6 -> 12 -> 24 -> 48
        Assert.Equal(new[] { 6, 12, 24, 48 }, poisons);
    }

    [Fact]
    public void CheeseWheel_WithShieldedEnchantment_MultiplyAura_ShouldDoubleNotTriple()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Jules, 50000);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 50000);

        // Shielded 附魔给自身 TAuraActionCardModifyAttribute(Multiply, ShieldApplyAmount, 2.0)：
        // Base 20 + FlatAura 10 = Unscaled 30，乘区 ×2 -> 初始展示 60 盾
        var wheel = MakeCard(repo, CheeseWheelId, CardTier.Gold, enchantment: "Shielded", instanceId: "cw_shielded");
        wheel.PermanentAdd["FlatCooldownReduction"] = 5000;
        p1.Hand.TryAddAuto(wheel);
        p1.Skills.Add(CreateFlatAuraSkill("food_flat_shield_10_m", "Food", "ShieldApplyAmount", 10));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 44);
        var shields = res.Events
            .Where(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == wheel.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();

        Assert.Equal(4, shields.Count);
        // 每次严格翻倍（60 -> 120 -> 240 -> 480），绝不把 ×2 乘区二次放大变成三倍（60 -> 180 -> 540）
        Assert.Equal(new[] { 120, 240, 480, 960 }, shields);
    }

    [Fact]
    public void CheeseWheel_WithOvenHeatedMulticast_ShouldDoubleOnEveryMulticastCast()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Jules, 50000);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 50000);

        // Oven 加热食物并为其他 Heated 物品提供 +1 Multicast（Multicast = 2）
        var oven = MakeCard(repo, OvenId, CardTier.Gold, instanceId: "oven_heat");
        oven.PermanentAdd["FlatCooldownReduction"] = 9000; // 1000ms 先加热
        var wheel = MakeCard(repo, CheeseWheelId, CardTier.Diamond, instanceId: "cw_heated");
        wheel.PermanentAdd["FlatCooldownReduction"] = 2500; // 2500ms（在 Oven 加热后开火）

        p1.Hand.TryAddAuto(oven);
        p1.Hand.TryAddAuto(wheel);

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 45);
        var shields = res.Events
            .Where(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == wheel.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();

        Assert.Equal(4, shields.Count);
        // 加热获得 +1 Multicast，同轮 2 次施放与次轮 2 次施放均连续翻倍：40 -> 80 -> 160 -> 320
        Assert.Equal(new[] { 40, 80, 160, 320 }, shields);
    }

    [Fact]
    public void CheeseWheel_RepeatedDoublingOverflowGuard_ShouldSaturateWithoutNaNOrInfinity()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Jules, 50000);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 50000);

        var wheel = MakeCard(repo, CheeseWheelId, CardTier.Silver, instanceId: "cw_cap");
        p1.Hand.TryAddAuto(wheel);
        var ab1 = wheel.ActiveAbilities.Single(a => a.Id == "1");
        var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1))
        {
            SelfCard = wheel,
            TriggerSourceCard = wheel
        };

        for (int i = 0; i < 40; i++)
            AbilityExecutor.ExecuteAction(ab1.Action, wheel, ctx);

        double finalUnscaled = wheel.GetAttributeUnscaled("ShieldApplyAmount");
        double finalShield = wheel.GetAttribute("ShieldApplyAmount");
        Assert.True(double.IsFinite(finalUnscaled));
        Assert.True(double.IsFinite(finalShield));
        Assert.Equal(SafeMath.CardAttributeCap, finalUnscaled);
        Assert.Equal(SafeMath.CardAttributeCap, SafeMath.ToSafeInt(finalShield));

        // 限时修饰叠加反复翻倍时 RecomputeCombatAttributeFromBaseline 同样不得写入 Infinity
        var timedWheel = MakeCard(repo, CheeseWheelId, CardTier.Silver, instanceId: "cw_timed_cap");
        timedWheel.ApplyTimedCombatModifier("ShieldApplyAmount", "Add", 500_000_000);
        timedWheel.ApplyTimedCombatModifier("ShieldApplyAmount", "Add", 900_000_000);
        Assert.True(double.IsFinite(timedWheel.CombatAdd["ShieldApplyAmount"]));
        Assert.Equal(SafeMath.CardAttributeCap, timedWheel.CombatAdd["ShieldApplyAmount"]);

        // PlayerState 永久层 / 非永久 Subtract / 限时重算对称饱和保护，同时豁免官方 -1e15 TempoGainCooldownMax 压制
        var satPlayer = CreatePlayer("sat_p", HeroNames.Pygmalien, 1000);
        satPlayer.ModifyAttribute("HealthMax", "Add", 2_000_000_000.0, DurationTarget.Permanent);
        Assert.Equal(SafeMath.DefaultCombatMax, satPlayer.GetPermanentAttribute("HealthMax"));
        satPlayer.ModifyAttribute("Custom_0", "Subtract", 2_000_000_000.0, DurationTarget.Combat);
        Assert.Equal(-SafeMath.DefaultCombatMax, satPlayer.CombatAdd["Custom_0"]);
        satPlayer.ModifyAttribute("TempoGainCooldownMax", "Set", -1e15, DurationTarget.Permanent);
        Assert.Equal(-1e15, satPlayer.GetPermanentAttribute("TempoGainCooldownMax"));
        Assert.Equal(-1e15, satPlayer.GetAttributeUnscaled("TempoGainCooldownMax"));
    }

    [Fact]
    public void DoublingDamageItems_AtlasStone_Obsidian_BottledExplosion_RunicBlade_MommaSaur_ShouldExponentiallyDouble()
    {
        var repo = Repo.Value;

        // 1. Atlas Stone（Medium, Base 40）+ Obsidian 附魔（×2 乘区光环 -> 初始 80）：开火应严格翻倍 160 -> 320 -> 640 -> 1280（绝不三倍）
        var p1 = CreatePlayer("p1", HeroNames.Pygmalien, 50000);
        var p2 = CreatePlayer("p2", HeroNames.Vanessa, 50000);
        var atlas = MakeCard(repo, AtlasStoneId, CardTier.Diamond, enchantment: "Obsidian", instanceId: "atlas_1");
        atlas.PermanentAdd["FlatCooldownReduction"] = 4000; // 1000ms
        p1.Hand.TryAddAuto(atlas);

        var atlasRes = CombatSimulator.Simulate(repo, p1, p2, seed: 51);
        var atlasHits = atlasRes.Events
            .Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == atlas.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();
        Assert.Equal(new[] { 160, 320, 640, 1280 }, atlasHits);

        // 1b. Momma-Saur（Large Weapon, Base 200）+ Big Guns（Large ×2 乘区光环 -> 初始 400）：两次触发翻倍 400 -> 800 -> 1600
        var mp1 = CreatePlayer("mp1", HeroNames.Dooley, 50000);
        var mp2 = CreatePlayer("mp2", HeroNames.Vanessa, 50000);
        var momma = MakeCard(repo, "d06e3d7d-24a9-4fec-a9a4-55a710484382", CardTier.Gold, instanceId: "momma_1");
        mp1.Hand.TryAddAuto(momma);
        mp1.Skills.Add(MakeCard(repo, BigGunsId, CardTier.Diamond, instanceId: "big_guns_1"));
        AuraEngine.RecalculateAuras(mp1, mp2, RuleScope.InCombat, 1, 1, repo);
        Assert.Equal(400, momma.GetAttribute("DamageAmount"));
        var mommaAb3 = momma.ActiveAbilities.Single(a => a.Id == "3");
        var mommaCtx = new RuleExecutionContext(repo, RuleScope.InCombat, mp1, mp2, new Random(1)) { SelfCard = momma };
        AbilityExecutor.ExecuteAction(mommaAb3.Action, momma, mommaCtx);
        Assert.Equal(800, momma.GetAttribute("DamageAmount"));
        AbilityExecutor.ExecuteAction(mommaAb3.Action, momma, mommaCtx);
        Assert.Equal(1600, momma.GetAttribute("DamageAmount"));

        // 2. Bottled Explosion（S21 Diamond Base 15，补足弹药）：30 -> 60 -> 120 -> 240
        var bp1 = CreatePlayer("bp1", HeroNames.Vanessa, 50000);
        var bp2 = CreatePlayer("bp2", HeroNames.Pygmalien, 50000);
        var bottle = MakeCard(repo, BottledExplosionId, CardTier.Diamond, instanceId: "bottle_1");
        bottle.PermanentAdd["AmmoMax"] = 10;
        bottle.RefillAmmoToMax();
        bottle.PermanentAdd["FlatCooldownReduction"] = 5000;
        bp1.Hand.TryAddAuto(bottle);

        var bottleRes = CombatSimulator.Simulate(repo, bp1, bp2, seed: 52);
        var bottleHits = bottleRes.Events
            .Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == bottle.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();
        Assert.Equal(new[] { 30, 60, 120, 240 }, bottleHits);

        // 3. Runic Blade（Base 20，100% 暴击）：暴击伤害严格指数翻倍 40 -> 80 -> 160 -> 320（修复旧版 40 -> 80 -> 120 线性退化）
        var rp1 = CreatePlayer("rp1", HeroNames.Vanessa, 50000);
        var rp2 = CreatePlayer("rp2", HeroNames.Pygmalien, 50000);
        var runic = MakeCard(repo, RunicBladeId, CardTier.Gold, instanceId: "runic_1");
        runic.PermanentAdd["CritChance"] = 100;
        runic.PermanentAdd["FlatCooldownReduction"] = 9000;
        rp1.Hand.TryAddAuto(runic);

        var runicRes = CombatSimulator.Simulate(repo, rp1, rp2, seed: 53);
        var runicHits = runicRes.Events
            .Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == runic.InstanceId)
            .Select(e => (int)Math.Round(e.Value))
            .Take(4)
            .ToList();
        Assert.Equal(new[] { 40, 80, 160, 320 }, runicHits);
    }

    [Fact]
    public void CrossDbCardUnscaledItems_Torch_FruitPress_Spotlight_CausticSolvent_Billboard_Sunderer_ShouldWorkCorrectly()
    {
        var repo = Repo.Value;

        // 1. Torch（Bronze Base Burn=4）+ 战中 Multiply ×2（模拟 Dragon Heart -> 显示 8）：
        //    两次 Enrage 翻倍应为 8 -> 16 -> 32（Unscaled: 4 -> 8 -> 16），不重复放大 CombatMult
        {
            var p1 = CreatePlayer("tp1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("tp2", HeroNames.Pygmalien, 5000);
            var torch = MakeCard(repo, TorchId, CardTier.Bronze, instanceId: "torch_1");
            p1.Hand.TryAddAuto(torch);
            torch.ModifyAttribute("BurnApplyAmount", "Multiply", 2.0, DurationTarget.Combat);
            Assert.Equal(8, torch.GetAttribute("BurnApplyAmount"));

            var ab1 = torch.ActiveAbilities.Single(a => a.Id == "1");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = torch };
            AbilityExecutor.ExecuteAction(ab1.Action, torch, ctx);
            Assert.Equal(16, torch.GetAttribute("BurnApplyAmount"));
            AbilityExecutor.ExecuteAction(ab1.Action, torch, ctx);
            Assert.Equal(32, torch.GetAttribute("BurnApplyAmount"));
        }

        // 2. Fruit Press（Silver Base Damage=10）：先因使用食物战中 +5 -> 15，再摧毁食物翻倍 -> 30 -> 60
        {
            var p1 = CreatePlayer("fp1", HeroNames.Jules, 5000);
            var p2 = CreatePlayer("fp2", HeroNames.Mak, 5000);
            var press = MakeCard(repo, FruitPressId, CardTier.Silver, instanceId: "press_1");
            p1.Hand.TryAddAuto(press);
            press.ModifyAttribute("DamageAmount", "Add", 5, DurationTarget.Combat);
            Assert.Equal(15, press.GetAttribute("DamageAmount"));

            var ab2 = press.ActiveAbilities.Single(a => a.Id == "2");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = press };
            AbilityExecutor.ExecuteAction(ab2.Action, press, ctx);
            Assert.Equal(30, press.GetAttribute("DamageAmount"));
            AbilityExecutor.ExecuteAction(ab2.Action, press, ctx);
            Assert.Equal(60, press.GetAttribute("DamageAmount"));
        }

        // 3. Spotlight 左侧为“纯光环供盾卡”（Base Shield=0, AuraAdd=100，如 Billboard/Spacescraper）：
        //    两次触发应精确翻倍 100 -> 200 -> 400（修复前 Unscaled 读到 0 完全无效）
        {
            var p1 = CreatePlayer("sp1", HeroNames.Pygmalien, 5000);
            var p2 = CreatePlayer("sp2", HeroNames.Vanessa, 5000);
            var auraShieldCard = CreateSyntheticItem(
                "aura_shield_only",
                new() { ["ShieldApplyAmount"] = 0 },
                hiddenTags: ["Shield"]);
            auraShieldCard.ApplyAuraAttribute("ShieldApplyAmount", "Add", 100);
            var spotlight = MakeCard(repo, SpotlightId, CardTier.Gold, instanceId: "spot_1");
            p1.Hand.TryAddAuto(auraShieldCard);
            p1.Hand.TryAddAuto(spotlight);

            var ab1 = spotlight.ActiveAbilities.Single(a => a.Id == "1");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = spotlight };
            AbilityExecutor.ExecuteAction(ab1.Action, spotlight, ctx);
            Assert.Equal(200, auraShieldCard.GetAttribute("ShieldApplyAmount"));
            AbilityExecutor.ExecuteAction(ab1.Action, spotlight, ctx);
            Assert.Equal(400, auraShieldCard.GetAttribute("ShieldApplyAmount"));
        }

        // 4. Caustic Solvent（Base Poison=3）带平加光环 +5 -> 显示 8：
        //    给其他毒卡 +8，同时自身 Ab[3]（Unscaled）也精确 +8 变 16，再触发一次变 32
        {
            var p1 = CreatePlayer("cp1", HeroNames.Mak, 5000);
            var p2 = CreatePlayer("cp2", HeroNames.Vanessa, 5000);
            var solvent = MakeCard(repo, CausticSolventId, CardTier.Silver, instanceId: "solvent_1");
            solvent.ApplyAuraAttribute("PoisonApplyAmount", "Add", 5);
            var allyPoison = CreateSyntheticItem("ally_poison", new() { ["PoisonApplyAmount"] = 2 }, hiddenTags: ["Poison"]);
            p1.Hand.TryAddAuto(solvent);
            p1.Hand.TryAddAuto(allyPoison);

            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = solvent };
            AbilityExecutor.ExecuteAction(solvent.ActiveAbilities.Single(a => a.Id == "2").Action, solvent, ctx);
            AbilityExecutor.ExecuteAction(solvent.ActiveAbilities.Single(a => a.Id == "3").Action, solvent, ctx);
            Assert.Equal(10, allyPoison.GetAttribute("PoisonApplyAmount")); // 2 + 8
            Assert.Equal(16, solvent.GetAttribute("PoisonApplyAmount"));    // 8 -> 16

            AbilityExecutor.ExecuteAction(solvent.ActiveAbilities.Single(a => a.Id == "3").Action, solvent, ctx);
            Assert.Equal(32, solvent.GetAttribute("PoisonApplyAmount"));    // 16 -> 32
        }

        // 5. Billboard（Gold Custom_1=20 -> +20% value）作用于 Golden 物品（Base SellPrice=10, AuraMult=2.0 -> 展示 20）：
        //    连续使用按复利增长 Unscaled 10 -> 12 -> 14 -> 17，展示 20 -> 24 -> 28 -> 34
        {
            var p1 = CreatePlayer("bb1", HeroNames.Pygmalien, 5000);
            var p2 = CreatePlayer("bb2", HeroNames.Vanessa, 5000);
            var billboard = MakeCard(repo, BillboardId, CardTier.Gold, instanceId: "bb_1");
            var goldenItem = CreateSyntheticItem("golden_val_10", new() { ["SellPrice"] = 10 });
            goldenItem.ApplyAuraAttribute("SellPrice", "Multiply", 2.0);
            p1.Hand.TryAddAuto(billboard);
            p1.Hand.TryAddAuto(goldenItem);

            var ab1 = billboard.ActiveAbilities.Single(a => a.Id == "1");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1))
            {
                SelfCard = billboard,
                TriggerSourceCard = goldenItem
            };

            AbilityExecutor.ExecuteAction(ab1.Action, billboard, ctx);
            Assert.Equal(24, goldenItem.GetAttribute("SellPrice")); // Unscaled 10 + round(2.0)=12 -> *2 = 24
            AbilityExecutor.ExecuteAction(ab1.Action, billboard, ctx);
            Assert.Equal(28, goldenItem.GetAttribute("SellPrice")); // Unscaled 12 + round(2.4)=14 -> *2 = 28
            AbilityExecutor.ExecuteAction(ab1.Action, billboard, ctx);
            Assert.Equal(34, goldenItem.GetAttribute("SellPrice")); // Unscaled 14 + round(2.8)=17 -> *2 = 34
        }

        // 6. Sunderer（敌方最高护盾卡失去 10% 护盾）：
        //    (a) 对战中已翻倍至 160 盾的奶酪轮精确扣除 16 -> 144；
        //    (b) 对纯光环供盾 500 的目标卡精确扣除 50 -> 450
        {
            var p1 = CreatePlayer("su1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("su2", HeroNames.Jules, 5000);
            var sunderer = MakeCard(repo, SundererId, CardTier.Silver, instanceId: "sunderer_1");
            var enemyWheel = MakeCard(repo, CheeseWheelId, CardTier.Silver, instanceId: "enemy_cw");
            enemyWheel.ModifyAttribute("ShieldApplyAmount", "Add", 140, DurationTarget.Combat); // 20 + 140 = 160
            p1.Hand.TryAddAuto(sunderer);
            p2.Hand.TryAddAuto(enemyWheel);

            var ab1 = sunderer.ActiveAbilities.Single(a => a.Id == "1");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1))
            {
                SelfCard = sunderer,
                TriggerSourceCard = sunderer
            };
            AbilityExecutor.ExecuteAction(ab1.Action, sunderer, ctx);
            Assert.Equal(144, enemyWheel.GetAttribute("ShieldApplyAmount"));

            // (b) 敌方新增纯光环 500 盾卡（最高护盾）
            var enemyAuraShield = CreateSyntheticItem("enemy_aura_500", new() { ["ShieldApplyAmount"] = 0 }, hiddenTags: ["Shield"]);
            enemyAuraShield.ApplyAuraAttribute("ShieldApplyAmount", "Add", 500);
            p2.Hand.TryAddAuto(enemyAuraShield);
            AbilityExecutor.ExecuteAction(ab1.Action, sunderer, ctx);
            Assert.Equal(450, enemyAuraShield.GetAttribute("ShieldApplyAmount"));
        }
    }

    [Fact]
    public void PlayerUnscaledRules_Windmill_ShrinkingPotion_EatYou_AndPermanentIsolation_ShouldBeExact()
    {
        var repo = Repo.Value;

        // 1. Windmill（沙暴开始时双倍 HealthMax）：Base 1000 + AuraAdd 500 + Belt(+100% AdditiveMultiply) -> 初始 3000 -> 翻倍为 6000
        {
            var p1 = CreatePlayer("wp1", HeroNames.Pygmalien, 1000);
            var p2 = CreatePlayer("wp2", HeroNames.Vanessa, 1000);
            var windmill = MakeCard(repo, WindmillId, CardTier.Gold, instanceId: "windmill_1");
            var belt = MakeCard(repo, BeltId, CardTier.Diamond, instanceId: "belt_1");
            p1.Hand.TryAddAuto(windmill);
            p1.Hand.TryAddAuto(belt);
            p1.ApplyAuraAttribute("HealthMax", "Add", 500);
            p1.ApplyAuraAttribute("HealthMax", "AdditiveMultiply", 1.0); // 模拟 +100% 血量光环
            Assert.Equal(3000, p1.HealthMax);

            var ab2 = windmill.ActiveAbilities.Single(a => a.Id == "2");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = windmill };
            AbilityExecutor.ExecuteAction(ab2.Action, windmill, ctx);

            Assert.Equal(6000, p1.HealthMax); // (1000 + 1500 + 500) * 2 = 6000，非 4000 亦非 9000
            // 永久底层绝不被污染
            Assert.Equal(1000, p1.GetPermanentAttribute("HealthMax"));
        }

        // 2. Shrinking Potion（Silver -10% 敌方 HealthMax）对带 Belt(+100%) 的敌人连打两次：2000 -> 1800 -> 1620
        {
            var p1 = CreatePlayer("sh1", HeroNames.Mak, 2000);
            var p2 = CreatePlayer("sh2", HeroNames.Pygmalien, 1000);
            p2.ApplyAuraAttribute("HealthMax", "AdditiveMultiply", 1.0); // 展示 2000
            var potion = MakeCard(repo, ShrinkingPotionId, CardTier.Silver, instanceId: "shrink_1");
            p1.Hand.TryAddAuto(potion);

            var ab0 = potion.ActiveAbilities.Single(a => a.Id == "0");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = potion };
            AbilityExecutor.ExecuteAction(ab0.Action, potion, ctx);
            Assert.Equal(1800, p2.HealthMax); // Unscaled 900 * 2
            AbilityExecutor.ExecuteAction(ab0.Action, potion, ctx);
            Assert.Equal(1620, p2.HealthMax); // Unscaled 810 * 2（复利 -10%，而非二次再减 100 变 1600）
        }

        // 3. Eat You!（摧毁物品 +10% Max Health）连续触发两次：1000 -> 1100 -> 1210
        {
            var p1 = CreatePlayer("ey1", HeroNames.Pygmalien, 1000);
            var p2 = CreatePlayer("ey2", HeroNames.Vanessa, 1000);
            var eatYou = MakeCard(repo, EatYouId, CardTier.Diamond, instanceId: "eat_you_1");
            p1.Skills.Add(eatYou);

            var ab1 = eatYou.ActiveAbilities.Single(a => a.Id == "1");
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(1)) { SelfCard = eatYou };
            AbilityExecutor.ExecuteAction(ab1.Action, eatYou, ctx);
            Assert.Equal(1100, p1.HealthMax);
            AbilityExecutor.ExecuteAction(ab1.Action, eatYou, ctx);
            Assert.Equal(1210, p1.HealthMax);
        }

        // 4. 永久写回层与局外快照隔离防线：
        //    玩家带 DayAdd(+100) + AuraAdd(+500) + AuraAdditiveMult(+1.0) 时执行 Permanent Add +100，
        //    永久 Attributes["HealthMax"] 必须精确变为 1100，绝不把 DayAdd / AuraAdd 烘焙进永久层；
        //    卡牌 GetPermanentAttributeBase 同样严格排除 DayAdd/CombatAdd/AuraAdd。
        {
            var ps = CreatePlayer("iso1", HeroNames.Pygmalien, 1000);
            ps.ModifyAttribute("HealthMax", "Add", 100, DurationTarget.Day);
            ps.ApplyAuraAttribute("HealthMax", "Add", 500);
            ps.ApplyAuraAttribute("HealthMax", "AdditiveMultiply", 1.0);
            Assert.Equal(1600, ps.GetAttributeUnscaled("HealthMax"));
            Assert.Equal(3200, ps.HealthMax);

            ps.ModifyAttribute("HealthMax", "Add", 100, DurationTarget.Permanent);
            Assert.Equal(1100, ps.GetPermanentAttribute("HealthMax"));
            Assert.Equal(1700, ps.GetAttributeUnscaled("HealthMax"));
            Assert.Equal(3400, ps.HealthMax);

            var card = MakeCard(repo, CheeseWheelId, CardTier.Silver, instanceId: "cw_iso");
            card.ModifyAttribute("ShieldApplyAmount", "Add", 10, DurationTarget.Permanent);
            card.ModifyAttribute("ShieldApplyAmount", "Add", 40, DurationTarget.Combat);
            card.ApplyAuraAttribute("ShieldApplyAmount", "Add", 15);
            card.ApplyAuraAttribute("ShieldApplyAmount", "Multiply", 2.0);
            Assert.Equal(30, card.GetPermanentAttributeBase("ShieldApplyAmount")); // 仅 Base(20) + Perm(10)
            Assert.Equal(85, card.GetAttributeUnscaled("ShieldApplyAmount"));      // 20 + 10 + 40 + 15
            Assert.Equal(170, card.GetAttribute("ShieldApplyAmount"));             // 85 * 2.0
        }
    }
}
