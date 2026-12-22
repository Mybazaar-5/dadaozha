using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Dataset;
using BazaarCore.Dataset.Simulation;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 工单 B001 回归测试：官方《The Bazaar》卡面数值面板 999,999 硬封顶全链路验收。
/// 覆盖：
/// 1. 全部核心卡面宝石/输出/价值/暴击/计数/自定义属性经 Add/Set/Multiply/AdditiveMultiply 读写精准封顶 999,999；
/// 2. 奶酪轮翻倍与限时修饰杜绝 10 亿隐形蓄水池，撞顶 999,999 后遭受 Subtract 立即真实扣减，到期撤回无损还原；
/// 3. 非成环光环、附魔隔离域（EnchantmentBaseAttributes / ApplyEnchantmentAuraAttribute）、二合一融合（MergeFromFusedCard）与 Mod 沙盒写入器统一封顶 999,999；
/// 4. 战斗模拟快照（含 CombatModifiers 玻璃大炮/泰坦/暴击倍率）卡面精准封顶 999,999，同时保留暴击突破输出（如 1,999,998）与玩家百万血量/护盾池不受误钳；
/// 5. 负向边界保护：冷却/毫秒控制/弹药/连发/飞行/节奏费用及 3 张官方探险事件卡（BuyPrice=9,999,999）与玩家级状态池绝不被 999,999 误钳；
/// 6. 成环光环（双炽焰鸡农炮 + 护盾火爪）撞顶 999,999 后仍准确触发自动停机短路并在拆环后清零；
/// 7. BoardSnapshotMapper 与 TooltipFormatter 导出/渲染遵循 999,999 卡面封顶。
/// </summary>
public sealed class CardAttributeCap999999Tests
{
    private const string CheeseWheelId = "45f5bb41-ced2-4f67-b30b-b43f422f1ac5";
    private const string ChickenCannonId = "d5dd20ef-31ad-4eb7-af8d-3a42eb3008d3";
    private const string FireClawId = "e3070870-881c-497d-879f-2d91e962e0e2";
    private const string TinyWorldExpeditionId = "42db3205-58d5-4cfe-b537-14091b518ff6";
    private const string TempleExpeditionId = "91287d25-7f63-4826-8c42-06ed1bf83213";
    private const string CrashSiteExpeditionId = "ead0a1ed-703e-445e-ba43-9a7df5d64f54";

    private static GameDataRepository Repo => TestInfrastructure.SharedGameDataFixture.Shared.Repo;

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)
           ?? throw new InvalidOperationException("RuleNode 反序列化失败");

    private static PlayerState CreatePlayer(string id, string hero = "Vanessa", int hp = 20_000)
        => new(id, id, hero, initialHealthMax: hp, initialPrestige: 20, initialGold: 15, unlockedHandSlots: 10);

    private static CardInstance MakeSyntheticItem(
        string id,
        int cooldownMs = 3000,
        Dictionary<string, double>? attrs = null,
        Dictionary<string, AbilityDefinition>? abilities = null,
        Dictionary<string, AuraDefinition>? auras = null,
        string[]? tags = null,
        string[]? hiddenTags = null,
        LocalizationBlock? localization = null)
    {
        var baseAttrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["CooldownMax"] = cooldownMs,
            ["Multicast"] = 1,
            ["SellPrice"] = 4,
            ["BuyPrice"] = 8
        };
        if (attrs != null)
        {
            foreach (var (k, v) in attrs)
                baseAttrs[k] = v;
        }

        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = tags != null ? [.. tags] : ["Weapon"],
            HiddenTags = hiddenTags != null ? [.. hiddenTags] : ["Damage"],
            Attributes = baseAttrs,
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(),
            Auras = auras ?? new Dictionary<string, AuraDefinition>(),
            Localization = localization,
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(baseAttrs, StringComparer.OrdinalIgnoreCase),
                    AbilityIds = abilities != null ? [.. abilities.Keys] : [],
                    AuraIds = auras != null ? [.. auras.Keys] : []
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    [Fact]
    public void CardAttributes_AllCoreNumericGemsAndValue_ClampAt999999_AcrossWriteReadAndMultiplyPaths()
    {
        var repo = Repo;
        string[] cappedNonNegativeAttrs =
        [
            "DamageAmount",
            "ShieldApplyAmount",
            "HealAmount",
            "BurnApplyAmount",
            "PoisonApplyAmount",
            "RegenApplyAmount",
            "JoyApplyAmount",
            "SellPrice",
            "BuyPrice",
            "CritChance",
            "Lifesteal"
        ];

        // 1. 合法边界值（999,998 与 999,999）必须完整保留不误减
        var boundaryCard = MakeSyntheticItem("boundary_card", attrs: new()
        {
            ["DamageAmount"] = 999_998,
            ["ShieldApplyAmount"] = 999_999
        });
        Assert.Equal(999_998, boundaryCard.GetAttribute("DamageAmount"));
        Assert.Equal(999_999, boundaryCard.GetAttribute("ShieldApplyAmount"));

        // 2. 全核心非负卡面属性经 Permanent / Day / Hour / Combat 的 Add、Set、Multiply、AdditiveMultiply 均精准封顶 999,999
        foreach (string attr in cappedNonNegativeAttrs)
        {
            var addCard = MakeSyntheticItem($"add_{attr}", attrs: new() { [attr] = 100 });
            addCard.ModifyAttribute(attr, "Add", 5_000_000, DurationTarget.Permanent);
            Assert.Equal(SafeMath.CardAttributeCap, addCard.GetAttribute(attr));
            Assert.Equal(SafeMath.CardAttributeCap, addCard.GetAttributeUnscaled(attr));
            Assert.Equal(SafeMath.CardAttributeCap, addCard.GetPermanentAttributeBase(attr));

            var setCard = MakeSyntheticItem($"set_{attr}", attrs: new() { [attr] = 100 });
            setCard.ModifyAttribute(attr, "Set", 10_000_000, DurationTarget.Combat);
            Assert.Equal(SafeMath.CardAttributeCap, setCard.GetAttribute(attr));
            Assert.Equal(SafeMath.CardAttributeCap, setCard.GetAttributeUnscaled(attr));

            var multCard = MakeSyntheticItem($"mult_{attr}", attrs: new() { [attr] = 100 });
            multCard.ModifyAttribute(attr, "Multiply", 1e9, DurationTarget.Combat);
            multCard.ModifyAttribute(attr, "Multiply", 1e9, DurationTarget.Day);
            Assert.True(double.IsFinite(multCard.CombatMult[attr]));
            Assert.Equal(SafeMath.CardAttributeCap, multCard.GetAttribute(attr));

            var addMultCard = MakeSyntheticItem($"addmult_{attr}", attrs: new() { [attr] = 100 });
            addMultCard.ModifyAttribute(attr, "AdditiveMultiply", 50_000, DurationTarget.Hour);
            Assert.Equal(SafeMath.CardAttributeCap, addMultCard.GetAttribute(attr));
        }

        // 3. 价格接口（普通 Item 的 GetBuyPrice / GetSellPrice）精准封顶 999,999
        var priceCard = MakeSyntheticItem("price_cap_item", attrs: new() { ["BuyPrice"] = 10, ["SellPrice"] = 10 });
        priceCard.CombatMult["BuyPrice"] = 1e12;
        priceCard.CombatMult["SellPrice"] = 1e12;
        Assert.Equal(SafeMath.CardAttributeCap, priceCard.GetBuyPrice(repo.GameMode.StandardPrices));
        Assert.Equal(SafeMath.CardAttributeCap, priceCard.GetSellPrice(repo.GameMode.StandardPrices));

        // 4. 允许负值的卡面属性（DamageCrit / Custom_0）在正负两侧对称封顶 ±999,999
        var signedCard = MakeSyntheticItem("signed_card", attrs: new() { ["DamageCrit"] = 0, ["Custom_0"] = 0 });
        signedCard.ModifyAttribute("DamageCrit", "Add", 5_000_000, DurationTarget.Combat);
        signedCard.ModifyAttribute("Custom_0", "Subtract", 5_000_000, DurationTarget.Combat);
        Assert.Equal(SafeMath.CardAttributeCap, signedCard.GetAttribute("DamageCrit"));
        Assert.Equal(-SafeMath.CardAttributeCap, signedCard.GetAttribute("Custom_0"));
        Assert.Equal(-SafeMath.CardAttributeCap, signedCard.GetAttributeUnscaled("Custom_0"));
    }

    [Fact]
    public void CardAttributeAdd_NoHiddenOverflowReservoir_SubtractImmediatelyReducesFrom999999()
    {
        var repo = Repo;
        var p1 = CreatePlayer("p1", HeroNames.Jules, 50_000);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 50_000);

        // 1. 奶酪轮反复翻倍 40 次：精准停在 999,999 而非 10 亿，且写层不囤积隐形蓄水池
        var wheelTpl = repo.GetCard(CheeseWheelId)!;
        var wheel = new CardInstance(wheelTpl, CardTier.Silver, instanceId: "cw_999999");
        p1.Hand.TryAddAuto(wheel);
        var ab1 = wheel.ActiveAbilities.Single(a => a.Id == "1");
        var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p1, p2, new Random(7))
        {
            SelfCard = wheel,
            TriggerSourceCard = wheel
        };

        for (int i = 0; i < 40; i++)
            AbilityExecutor.ExecuteAction(ab1.Action, wheel, ctx);

        Assert.Equal(SafeMath.CardAttributeCap, wheel.GetAttributeUnscaled("ShieldApplyAmount"));
        Assert.Equal(SafeMath.CardAttributeCap, wheel.GetAttribute("ShieldApplyAmount"));

        // 撞顶后遭受 Subtract 1,000 必须立即真实扣减为 998,999，而非纹丝不动停在 999,999
        wheel.ModifyAttribute("ShieldApplyAmount", "Subtract", 1_000, DurationTarget.Combat);
        Assert.Equal(998_999, wheel.GetAttribute("ShieldApplyAmount"));
        wheel.ModifyAttribute("ShieldApplyAmount", "Subtract", 998_999, DurationTarget.Combat);
        Assert.Equal(0, wheel.GetAttribute("ShieldApplyAmount"));

        // 2. 限时战斗修饰（ApplyTimedCombatModifier / RevertTimedCombatModifier）封顶 999,999 且到期无损还原
        var timedWheel = new CardInstance(wheelTpl, CardTier.Silver, instanceId: "cw_timed_999999");
        double baseShield = timedWheel.GetAttribute("ShieldApplyAmount");
        int t1 = timedWheel.ApplyTimedCombatModifier("ShieldApplyAmount", "Add", 500_000_000);
        int t2 = timedWheel.ApplyTimedCombatModifier("ShieldApplyAmount", "Add", 900_000_000);
        Assert.True(double.IsFinite(timedWheel.CombatAdd["ShieldApplyAmount"]));
        Assert.Equal(SafeMath.CardAttributeCap, timedWheel.CombatAdd["ShieldApplyAmount"]);
        Assert.Equal(SafeMath.CardAttributeCap, timedWheel.GetAttribute("ShieldApplyAmount"));

        Assert.True(timedWheel.RevertTimedCombatModifier(t2));
        Assert.True(timedWheel.RevertTimedCombatModifier(t1));
        Assert.Equal(baseShield, timedWheel.GetAttribute("ShieldApplyAmount"));
    }

    [Fact]
    public void NonCyclicAura_EnchantmentIsolatedDomain_Fusion_AndSandboxWriter_ClampAt999999()
    {
        var repo = Repo;
        var p1 = CreatePlayer("p1", HeroNames.Pygmalien, 50_000);

        // 1. 非成环光环（超大平加 + 乘算）推动武器伤害与卖价超过百万 -> 面板精准封顶 999,999；撤下光环后无损回落基线
        var weapon = MakeSyntheticItem("noncyclic_weapon", attrs: new()
        {
            ["DamageAmount"] = 500,
            ["SellPrice"] = 20
        });
        var hugeAuraSkill = MakeSyntheticItem("huge_aura_source", cooldownMs: 0, attrs: new(), auras: new()
        {
            ["0"] = new AuraDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Action = ParseNode("""
                {
                  "$type": "TAuraActionCardModifyAttribute",
                  "AttributeType": "DamageAmount",
                  "Operation": "Add",
                  "Value": { "$type": "TFixedValue", "Value": 5000000 },
                  "Target": { "$type": "TTargetCardSection", "TargetSection": "SelfHand", "ExcludeSelf": true }
                }
                """)
            },
            ["1"] = new AuraDefinition
            {
                Id = "1",
                ActiveIn = "HandOnly",
                Action = ParseNode("""
                {
                  "$type": "TAuraActionCardModifyAttribute",
                  "AttributeType": "SellPrice",
                  "Operation": "Multiply",
                  "Value": { "$type": "TFixedValue", "Value": 100000 },
                  "Target": { "$type": "TTargetCardSection", "TargetSection": "SelfHand", "ExcludeSelf": true }
                }
                """)
            }
        }, tags: ["Tool"], hiddenTags: []);

        Assert.True(p1.Hand.TryPlaceOrShift(weapon, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(hugeAuraSkill, 1));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);

        Assert.Equal(SafeMath.CardAttributeCap, weapon.GetAttribute("DamageAmount"));
        Assert.Equal(SafeMath.CardAttributeCap, weapon.GetSellPrice(repo.GameMode.StandardPrices));

        // 撤下光环后原卡持久值完好无损
        p1.Hand.Cards.Remove(hugeAuraSkill);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.Equal(500, weapon.GetAttribute("DamageAmount"));
        Assert.Equal(20, weapon.GetSellPrice(repo.GameMode.StandardPrices));

        // 2. 附魔隔离域（EnchantmentBaseAttributes + ApplyEnchantmentAuraAttribute）封顶 999,999
        var enchCard = MakeSyntheticItem("ench_iso_card", attrs: new() { ["DamageAmount"] = 50 });
        enchCard.EnchantmentBaseAttributes["DamageAmount"] = 500_000;
        enchCard.ApplyEnchantmentAuraAttribute("DamageAmount", "Multiply", 10.0);
        Assert.Equal(SafeMath.CardAttributeCap, enchCard.GetEnchantmentAttribute("DamageAmount"));

        // 3. 二合一融合（MergeFromFusedCard）叠加永久属性封顶 999,999
        var mainCard = MakeSyntheticItem("fuse_main", attrs: new() { ["DamageAmount"] = 10 });
        var consumedCard = MakeSyntheticItem("fuse_consumed", attrs: new() { ["DamageAmount"] = 10 });
        mainCard.ModifyAttribute("DamageAmount", "Add", 600_000, DurationTarget.Permanent);
        consumedCard.ModifyAttribute("DamageAmount", "Add", 600_000, DurationTarget.Permanent);
        mainCard.MergeFromFusedCard(consumedCard);
        Assert.Equal(SafeMath.CardAttributeCap, mainCard.PermanentAdd["DamageAmount"]);
        Assert.Equal(SafeMath.CardAttributeCap, mainCard.GetAttribute("DamageAmount"));

        // 4. Mod 沙盒写入器（MechanicSafeAttributeWriter）对齐 999,999（不再写入 1,000,000）
        var modCard = MakeSyntheticItem("mod_sandbox_card", attrs: new() { ["DamageAmount"] = 10 });
        var writeRes = MechanicSafeAttributeWriter.ApplyCardAttribute(modCard, "DamageAmount", "Set", 2_000_000, DurationTarget.Combat);
        Assert.True(writeRes.Applied);
        Assert.Equal(SafeMath.CardAttributeCap, writeRes.EffectiveAfter);
        Assert.Equal(SafeMath.CardAttributeCap, modCard.GetAttribute("DamageAmount"));
    }

    [Fact]
    public void CombatSimulation_CardSnapshotCapsAt999999_EvenWithModifiers_WhileCritOutputAndPlayerPoolsRemainUncappedAt999999()
    {
        var repo = Repo;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 500_000);
        var p2 = CreatePlayer("p2", HeroNames.Pygmalien, 2_000_000);

        // P1 武器初始 900,000 伤 + 100% 暴击，且在玻璃大炮 1.8x 战斗倍率下理论面板为 1,620,000 -> 卡面快照必须封顶 999,999
        var bigWeapon = MakeSyntheticItem(
            "big_weapon",
            cooldownMs: 1000,
            attrs: new()
            {
                ["DamageAmount"] = 900_000,
                ["CritChance"] = 100
            },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""
                    {
                      "$type": "TActionPlayerDamage",
                      "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Opponent" }
                    }
                    """)
                }
            });

        // P2 开战叠加 1,500,000 护盾池，验证玩家级百万血量与百万护盾池不被 999,999 误钳
        var bigShieldOpener = MakeSyntheticItem(
            "big_shield_opener",
            cooldownMs: 0,
            attrs: new(),
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                    Action = ParseNode("""
                    {
                      "$type": "TActionAnd",
                      "Actions": [
                        { "$type": "TActionPlayerShieldApply", "ReferenceValue": { "$type": "TFixedValue", "Value": 800000 }, "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" } },
                        { "$type": "TActionPlayerShieldApply", "ReferenceValue": { "$type": "TFixedValue", "Value": 800000 }, "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" } }
                      ]
                    }
                    """)
                }
            },
            tags: ["Apparel"],
            hiddenTags: ["Shield"]);

        p1.Hand.TryPlaceOrShift(bigWeapon, 0);
        p2.Hand.TryPlaceOrShift(bigShieldOpener, 0);

        var modifiers = new CombatModifiers
        {
            DamageAndDotMultiplierP1 = 1.80,
            BonusCritChanceP1 = 200,
            MaxDurationMsOverride = 2500
        };

        var result = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 2026,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: modifiers);

        Assert.NotEmpty(result.Timeline);
        var frame0 = result.Timeline[0];
        var weaponFrame = frame0.Cards.Single(c => c.InstanceId == "big_weapon");
        Assert.Equal(SafeMath.CardAttributeCap, weaponFrame.DamageAmount);
        Assert.True(weaponFrame.CritChance <= SafeMath.CardAttributeCap);

        // 玩家级高血量与累计护盾池严禁被卡面 999,999 压扁
        Assert.Equal(2_000_000, frame0.P2MaxHp);
        Assert.Equal(1_600_000, frame0.P2Shield);

        // 卡面基础 900,000（≤ 999,999）经 200% 暴击 × 1.80 词条可合法打出 > 999,999 的实际单次暴击伤害，且无溢出负值
        var hit = result.Events.FirstOrDefault(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "big_weapon");
        Assert.NotNull(hit);
        Assert.True(hit!.IsCrit);
        Assert.True(hit.Value > SafeMath.CardAttributeCap, $"暴击实发伤害应允许突破 999,999 卡面基础上限，实际={hit.Value}");
    }

    [Fact]
    public void ExemptStructuralTimeStatusAndExpeditionBuyPrice_AreNeverMisclampedBy999999()
    {
        var repo = Repo;

        // 1. 结构/时间/毫秒状态类卡面属性显式豁免 999,999，保留 DefaultCombatMax 防溢出
        string[] exemptAttrs =
        [
            "CooldownMax",
            "Cooldown",
            "FlatCooldownReduction",
            "PercentCooldownReduction",
            "CooldownDisabled",
            "Ammo",
            "AmmoMax",
            "Multicast",
            "Freeze",
            "Haste",
            "Slow",
            "FreezeAmount",
            "HasteAmount",
            "SlowAmount",
            "ChargeAmount",
            "Flying",
            "Tiny",
            "TempoCost"
        ];
        foreach (string attr in exemptAttrs)
            Assert.True(CardInstance.IsExemptFromCardAttributeCap(attr), $"{attr} 必须豁免 999,999 卡面封顶");

        var structCard = MakeSyntheticItem("struct_exempt", cooldownMs: 5000, attrs: new()
        {
            ["AmmoMax"] = 10,
            ["FreezeAmount"] = 100_000,
            ["Multicast"] = 2
        });
        structCard.CombatMult["AmmoMax"] = 1e6;
        structCard.ModifyAttribute("CooldownMax", "Set", 2_000_000, DurationTarget.Combat);
        structCard.ModifyAttribute("Freeze", "Add", 2_000_000, DurationTarget.Combat);
        structCard.ModifyAttribute("FreezeAmount", "Add", 2_000_000, DurationTarget.Combat);

        Assert.Equal(10_000_000, structCard.EffectiveAmmoMax);
        Assert.Equal(2_000_000, structCard.GetAttribute("CooldownMax"));
        Assert.Equal(2_000_000, structCard.FreezeMs);
        Assert.Equal(2_000_000, structCard.GetAttribute("Freeze"));
        Assert.Equal(2_100_000, structCard.GetAttribute("FreezeAmount"));

        // 2. 官方 3 张探险事件卡（EventEncounter 原生 BuyPrice = 9,999,999）严禁被压到 999,999 破坏门票门槛
        foreach (string expId in new[] { TinyWorldExpeditionId, TempleExpeditionId, CrashSiteExpeditionId })
        {
            var tpl = repo.GetCard(expId)!;
            var card = new CardInstance(tpl);
            Assert.Equal(9_999_999, (int)card.GetAttribute("BuyPrice"));
            Assert.Equal(9_999_999, card.GetBuyPrice(repo.GameMode.StandardPrices));
        }

        // 3. 玩家级属性（无尽百万血、百万金币、状态池与官方 -1e15 Tempo 压制）绝不受卡面 999,999 影响
        var p = CreatePlayer("endless_p", HeroNames.Pygmalien, 2_500_000);
        p.Gold = 1_500_000;
        p.ModifyAttribute("Shield", "Add", 2_000_000, DurationTarget.Combat);
        p.ModifyAttribute("Burn", "Add", 2_000_000, DurationTarget.Combat);
        p.ModifyAttribute("TempoGainCooldownMax", "Set", -1e15, DurationTarget.Permanent);

        Assert.Equal(2_500_000, p.HealthMax);
        Assert.Equal(1_500_000, p.Gold);
        Assert.Equal(2_000_000, p.Shield);
        Assert.Equal(2_000_000, p.Burn);
        Assert.Equal(-1e15, p.GetAttribute("TempoGainCooldownMax"));
    }

    [Fact]
    public void CyclicAura_StillReaches999999Cap_StopsGrowing_AndResetsCleanlyOnBreak()
    {
        var repo = Repo;
        var cannonTpl = repo.GetCard(ChickenCannonId)!;
        var clawTpl = repo.GetCard(FireClawId)!;

        var p1 = CreatePlayer("cyclic_p1");
        var leftCannon = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_l");
        var fireClaw = new CardInstance(clawTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "fc_m");
        var rightCannon = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_r");

        Assert.True(p1.Hand.TryPlaceOrShift(leftCannon, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(fireClaw, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(rightCannon, 4));

        // 提高火爪灼烧基线使成环步进快速撞顶 999,999，验证裁剪与自动停机短路完好
        // （S21 护盾火爪附魔提升至 5.0x，250,000 首拍即撞 999,999 顶而直接收敛；用 20,000 确保先入成环再于数步内撞顶）
        fireClaw.PermanentAdd["BurnApplyAmount"] = 20_000;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        for (int i = 0; i < 30 && p1.CyclicAuraRuntime!.IsActivelyGrowing; i++)
            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);

        Assert.Equal(SafeMath.CardAttributeCap, (int)fireClaw.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(SafeMath.CardAttributeCap, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(SafeMath.CardAttributeCap, (int)rightCannon.GetAttribute("DamageAmount"));
        Assert.False(p1.CyclicAuraRuntime!.IsActivelyGrowing);

        int frozenSteps = p1.CyclicAuraRuntime.StepCount;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo, null, timeMs: 100, allowCyclicStep: true);
        Assert.Equal(frozenSteps, p1.CyclicAuraRuntime.StepCount);

        // 拆环立即归位，不残留 999,999
        fireClaw.PermanentAdd.Clear();
        p1.Hand.Cards.Remove(rightCannon);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.True(fireClaw.GetAttribute("ShieldApplyAmount") <= 100);
        Assert.True(leftCannon.GetAttribute("DamageAmount") <= 100);
    }

    [Fact]
    public void BoardSnapshotMapper_AndTooltipFormatter_Respect999999CardCap()
    {
        var repo = Repo;
        var p1 = CreatePlayer("snap_p1", HeroNames.Vanessa, 5000);

        var card = MakeSyntheticItem(
            "tooltip_cap_card",
            attrs: new() { ["DamageAmount"] = 500 },
            localization: new LocalizationBlock
            {
                Title = new LocalizedText { Text = "Cap Test Sword" },
                Tooltips =
                [
                    new TooltipEntry
                    {
                        TooltipType = "Active",
                        Content = new LocalizedText { Text = "Deal {item.DamageAmount} damage." }
                    }
                ]
            });
        card.ModifyAttribute("DamageAmount", "Add", 500_000, DurationTarget.Permanent);
        card.ModifyAttribute("DamageAmount", "Multiply", 10.0, DurationTarget.Permanent);
        Assert.True(p1.Hand.TryPlaceOrShift(card, 0));

        // 1. TooltipFormatter 渲染应显示 999999，绝不显示 5005000 或 1000000000
        var tooltips = TooltipFormatter.FormatTooltips(card);
        Assert.Single(tooltips);
        Assert.Contains("999999", tooltips[0]);
        Assert.DoesNotContain("1000000000", tooltips[0]);

        // 2. BoardSnapshotMapper 导出的 PermanentAttributes 同样封顶 999,999
        var participant = new RunParticipantState
        {
            RunId = "cap_run_1",
            Hero = HeroNames.Vanessa,
            Persona = PersonaType.TempoAggro,
            Archetype = new ArchetypeDefinition { Id = "test_arch", Hero = HeroNames.Vanessa },
            PlayerState = p1,
            Rng = new Random(1)
        };
        var snapshot = BoardSnapshotMapper.ToSnapshot(participant, repo);
        var itemSnap = snapshot.Items.Single();
        Assert.Equal(SafeMath.CardAttributeCap, itemSnap.PermanentAttributes["DamageAmount"]);
    }
}
