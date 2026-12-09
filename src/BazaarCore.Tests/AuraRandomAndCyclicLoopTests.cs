using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 光环底层机制回归测试：
/// 1. 3 张 TTargetCardRandom 光环卡（Billboard / Showcase Deadly / Ferocious Bite）官方对齐与 Ferocious Bite 禁冷却目标读值修正；
/// 2. 显式 TargetCount 真随机目标光环与 TRangeValue 光环的独立确定性种子粘性锁定（零污染主 RNG、跨 Pass 零震荡、失效确定性重选）；
/// 3. 成环光环（左脚踩右脚：双炽焰鸡农炮+护盾火爪、双护盾鸡农炮、双护盾巨爪）的局外单轮步进、战内 50ms 步进、同帧幂等、999999 精准封顶与拆环清零；
/// 4. 正常收敛型光环（Q08 / Belt+PawnShop+DoubleWhammy）零退化一步算准、无尽 200 万血零误钳，以及军师多线程 CloneForCombat 并发隔离。
/// </summary>
public sealed class AuraRandomAndCyclicLoopTests
{
    private const string BillboardId = "18e2e46f-6419-44b3-80fa-11b13bc7b831";
    private const string FerociousBiteId = "4e5bc2ed-7d12-444a-9547-5b92db6c7618";
    private const string ShowcaseId = "ff16ffda-dee0-40db-a14c-302d35ee3b2d";
    private const string ChickenCannonId = "d5dd20ef-31ad-4eb7-af8d-3a42eb3008d3";
    private const string FireClawId = "e3070870-881c-497d-879f-2d91e962e0e2";
    private const string ColossalClawId = "6840ec1d-f9fc-443c-a7f8-4b9e6cbf0313";
    private const string ArmoredCoreId = "88ca9279-a62c-4bdb-ba2c-06871a7c5b7d";

    private static GameDataRepository Repo => TestInfrastructure.SharedGameDataFixture.Shared.Repo;

    private static PlayerState CreatePlayer(string id = "p1", string hero = "Vanessa", int hp = 3000)
        => new(id, id, hero, initialHealthMax: hp, initialPrestige: 20, initialGold: 10, unlockedHandSlots: 10);

    private static CardInstance MakeSyntheticItem(
        string id,
        int cooldownMs,
        int width = 1,
        string[]? tags = null,
        string[]? hiddenTags = null,
        Dictionary<string, double>? attrs = null,
        Dictionary<string, AuraDefinition>? auras = null)
    {
        string size = width switch { 3 => "Large", 2 => "Medium", _ => "Small" };
        var baseAttrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["CooldownMax"] = cooldownMs,
            ["Multicast"] = 1,
            ["SellPrice"] = 2,
            ["DamageAmount"] = 10,
            ["CritChance"] = 0
        };
        if (attrs != null)
        {
            foreach (var (k, v) in attrs)
                baseAttrs[k] = v;
        }

        var tpl = new CardTemplate
        {
            Id = id,
            Type = "Item",
            Size = size,
            StartingTier = "Bronze",
            Tags = tags != null ? [.. tags] : ["Weapon"],
            HiddenTags = hiddenTags != null ? [.. hiddenTags] : ["Damage"],
            Attributes = baseAttrs,
            Auras = auras ?? new Dictionary<string, AuraDefinition>(),
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(baseAttrs),
                    AuraIds = auras != null ? [.. auras.Keys] : []
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    private static CardInstance FindArmoredCore(GameDataRepository repo)
    {
        var tpl = repo.GetCard(ArmoredCoreId)!;
        return new CardInstance(tpl, CardTier.Silver, instanceId: "armored_core");
    }

    [Fact]
    public void ThreeOfficialRandomTargetAuras_PreserveOfficialSemantics_FixFerociousBite_AndNeverPolluteMainRng()
    {
        var repo = Repo;

        // 1) 编译期元数据守卫：3 张原版无 TargetCount 的 TTargetCardRandom 光环绝不误标 ReadsTimeOrRandom / HasExplicitRandomTarget
        var billboardTpl = repo.GetCard(BillboardId)!;
        var biteTpl = repo.GetCard(FerociousBiteId)!;
        var showcaseTpl = repo.GetCard(ShowcaseId)!;

        var bbMeta = AuraEngine.GetCompiledMeta(billboardTpl.Auras["2"]);
        var biteMeta = AuraEngine.GetCompiledMeta(biteTpl.Auras["0"]);
        var showcaseMeta = AuraEngine.GetCompiledMeta(showcaseTpl.Enchantments!["Deadly"].Auras["e1"]);

        Assert.False(bbMeta.ReadsTimeOrRandom);
        Assert.False(bbMeta.HasExplicitRandomTarget);
        Assert.False(biteMeta.ReadsTimeOrRandom);
        Assert.False(biteMeta.HasExplicitRandomTarget);
        Assert.True(biteMeta.UseMatchedTargetForPairedExtremeValue);
        Assert.False(showcaseMeta.ReadsTimeOrRandom);
        Assert.False(showcaseMeta.HasExplicitRandomTarget);

        // 2) Showcase Deadly：必须覆盖全部可暴击武器与护盾物品（+40% 暴击），且绝不消费战斗主 RNG
        var p1 = CreatePlayer("p1");
        var sc = new CardInstance(showcaseTpl, CardTier.Gold, enchantment: "Deadly", instanceId: "showcase_deadly");
        var w1 = MakeSyntheticItem("w1", 3000, tags: ["Weapon"], hiddenTags: ["Damage"], attrs: new() { ["CritChance"] = 10 });
        var w2 = MakeSyntheticItem("w2", 4000, tags: ["Weapon"], hiddenTags: ["Damage"], attrs: new() { ["CritChance"] = 15 });
        var s1 = MakeSyntheticItem("s1", 5000, tags: ["Apparel"], hiddenTags: ["Shield"], attrs: new() { ["ShieldApplyAmount"] = 20, ["CritChance"] = 5 });
        p1.Hand.TryPlaceOrShift(sc, 0);
        p1.Hand.TryPlaceOrShift(w1, 2);
        p1.Hand.TryPlaceOrShift(w2, 3);
        p1.Hand.TryPlaceOrShift(s1, 4);

        var mainRng = new Random(98765);
        var controlRng = new Random(98765);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 5, 1, repo, null, rng: mainRng);

        Assert.Equal(50, (int)w1.GetAttribute("CritChance"));
        Assert.Equal(55, (int)w2.GetAttribute("CritChance"));
        Assert.Equal(45, (int)s1.GetAttribute("CritChance"));
        Assert.Equal(controlRng.Next(), mainRng.Next()); // 战斗主 RNG 游标 0 污染

        // 3) Billboard：价值最低（含并列按最左侧确定性破平）物品 +1 Multicast
        var p2 = CreatePlayer("p2");
        var bb = new CardInstance(billboardTpl, CardTier.Gold, instanceId: "bb_1");
        var cheapLeft = MakeSyntheticItem("cheap_left", 3000, attrs: new() { ["SellPrice"] = 2 });
        var cheapRight = MakeSyntheticItem("cheap_right", 3000, attrs: new() { ["SellPrice"] = 2 });
        var pricey = MakeSyntheticItem("pricey", 3000, attrs: new() { ["SellPrice"] = 10 });
        p2.Hand.TryPlaceOrShift(bb, 0);
        p2.Hand.TryPlaceOrShift(cheapLeft, 3);
        p2.Hand.TryPlaceOrShift(cheapRight, 4);
        p2.Hand.TryPlaceOrShift(pricey, 5);

        AuraEngine.RecalculateAuras(p2, null, RuleScope.InCombat, 5, 1, repo, null, rng: mainRng);
        Assert.Equal(2, (int)cheapLeft.GetAttribute("Multicast"));
        Assert.Equal(1, (int)cheapRight.GetAttribute("Multicast"));
        Assert.Equal(1, (int)pricey.GetAttribute("Multicast"));
        Assert.Equal(controlRng.Next(), mainRng.Next());

        // 4) Ferocious Bite：当最慢武器不满足 CanCrit（例如有冷却的辅助型武器，无攻防暴击动作）时，
        // 必须把次慢可暴击武器自身 CritChance (35) 加给次慢武器，绝不错读最慢不可暴击武器的 CritChance (90)
        var p3 = CreatePlayer("p3");
        var bite = new CardInstance(biteTpl, CardTier.Diamond, instanceId: "bite_skill");
        var slowestNonCritWeapon = MakeSyntheticItem("slowest_non_crit", 9000, tags: ["Weapon"], hiddenTags: [], attrs: new()
        {
            ["DamageAmount"] = 0,
            ["CritChance"] = 90
        });
        var secondSlowest = MakeSyntheticItem("second_slowest", 6000, tags: ["Weapon"], attrs: new()
        {
            ["DamageAmount"] = 20,
            ["CritChance"] = 35
        });
        p3.Skills.Add(bite);
        p3.Hand.TryPlaceOrShift(slowestNonCritWeapon, 0);
        p3.Hand.TryPlaceOrShift(secondSlowest, 1);

        AuraEngine.RecalculateAuras(p3, null, RuleScope.InCombat, 5, 1, repo, null, rng: mainRng);
        Assert.Equal(0, (int)slowestNonCritWeapon.GetAttribute("DamageAmount"));
        Assert.Equal(55, (int)secondSlowest.GetAttribute("DamageAmount")); // 20 + 35（绝非 20 + 90）
        Assert.Equal(controlRng.Next(), mainRng.Next());
    }

    [Fact]
    public void ExplicitRandomTargetAndRangeValueAuras_UseStickyIndependentSeed_FreezeAcrossPasses_AndReRollOnTargetLoss()
    {
        var repo = Repo;
        var randomTargetAura = JsonSerializer.Deserialize<AuraDefinition>("""
        {
          "Id": "rand_target_1",
          "ActiveIn": "HandOnly",
          "WorksIn": "Anywhere",
          "Action": {
            "$type": "TAuraActionCardModifyAttribute",
            "AttributeType": "DamageAmount",
            "Operation": "Add",
            "Value": { "$type": "TFixedValue", "Value": 25.0 },
            "Target": {
              "$type": "TTargetCardRandom",
              "ExcludeSelf": true,
              "TargetSection": "SelfHand",
              "TargetCount": { "$type": "TFixedValue", "Value": 1.0 }
            }
          }
        }
        """, GameDatabaseLoader.JsonOptions)!;

        var rangeValueAura = JsonSerializer.Deserialize<AuraDefinition>("""
        {
          "Id": "range_val_1",
          "ActiveIn": "HandOnly",
          "WorksIn": "Anywhere",
          "Action": {
            "$type": "TAuraActionCardModifyAttribute",
            "AttributeType": "DamageAmount",
            "Operation": "Add",
            "Value": { "$type": "TRangeValue", "MinValue": 10.0, "MaxValue": 50.0 },
            "Target": { "$type": "TTargetCardSelf" }
          }
        }
        """, GameDatabaseLoader.JsonOptions)!;

        Assert.True(AuraEngine.GetCompiledMeta(randomTargetAura).HasExplicitRandomTarget);
        Assert.True(AuraEngine.GetCompiledMeta(rangeValueAura).ReadsTimeOrRandom);

        var p1 = CreatePlayer("p1");
        var source = MakeSyntheticItem("src_rand", 4000, auras: new()
        {
            ["rand_target_1"] = randomTargetAura,
            ["range_val_1"] = rangeValueAura
        });
        var c1 = MakeSyntheticItem("cand_a", 3000, attrs: new() { ["DamageAmount"] = 10 });
        var c2 = MakeSyntheticItem("cand_b", 3000, attrs: new() { ["DamageAmount"] = 10 });
        var c3 = MakeSyntheticItem("cand_c", 3000, attrs: new() { ["DamageAmount"] = 10 });
        p1.Hand.TryPlaceOrShift(source, 0);
        p1.Hand.TryPlaceOrShift(c1, 1);
        p1.Hand.TryPlaceOrShift(c2, 2);
        p1.Hand.TryPlaceOrShift(c3, 3);

        var mainRng = new Random(424242);
        var controlRng = new Random(424242);
        int auraSeed = AuraEngine.DeriveDeterministicAuraSeed(777);
        var lockState = new AuraEngine.AuraRandomLockState();

        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 3, 2, repo, null,
            rng: mainRng, auraRandomSeed: auraSeed, randomLockState: lockState);

        var allCands = new[] { c1, c2, c3 };
        var buffed = allCands.Where(c => (int)c.GetAttribute("DamageAmount") == 35).ToList();
        Assert.Single(buffed);
        var firstPicked = buffed[0];
        int firstRangeDamage = (int)source.GetAttribute("DamageAmount");
        Assert.InRange(firstRangeDamage, 20, 60);

        // 连续重算 10 次（模拟战斗中高频事件重算）：已锁定目标与随机值纹丝不动，且主 RNG 丝毫未被消费
        for (int i = 0; i < 10; i++)
        {
            AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 3, 2, repo, null,
                timeMs: i * 50, rng: mainRng, auraRandomSeed: auraSeed, randomLockState: lockState);
            Assert.Equal(35, (int)firstPicked.GetAttribute("DamageAmount"));
            Assert.Equal(firstRangeDamage, (int)source.GetAttribute("DamageAmount"));
        }
        for (int i = 0; i < 5; i++)
            Assert.Equal(controlRng.Next(), mainRng.Next());

        // 原锁定目标被摧毁：立刻重新确定性锁定到剩余存活候选之一
        firstPicked.IsDestroyed = true;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 3, 2, repo, null,
            timeMs: 550, rng: mainRng, auraRandomSeed: auraSeed, randomLockState: lockState);

        var remainingBuffed = allCands.Where(c => !c.IsDestroyed && (int)c.GetAttribute("DamageAmount") == 35).ToList();
        Assert.Single(remainingBuffed);
        Assert.NotSame(firstPicked, remainingBuffed[0]);

        // 边界回归：动态 TargetCount <= 0 时必须命中 0 个目标（清空 targets），绝不误作用全盘
        var zeroCountAura = JsonSerializer.Deserialize<AuraDefinition>("""
        {
          "Id": "rand_zero_target",
          "ActiveIn": "HandOnly",
          "WorksIn": "Anywhere",
          "Action": {
            "$type": "TAuraActionCardModifyAttribute",
            "AttributeType": "DamageAmount",
            "Operation": "Add",
            "Value": { "$type": "TFixedValue", "Value": 99.0 },
            "Target": {
              "$type": "TTargetCardRandom",
              "ExcludeSelf": true,
              "TargetSection": "SelfHand",
              "TargetCount": { "$type": "TFixedValue", "Value": 0.0 }
            }
          }
        }
        """, GameDatabaseLoader.JsonOptions)!;
        var pZero = CreatePlayer("p_zero");
        var srcZero = MakeSyntheticItem("src_zero", 4000, auras: new() { ["rand_zero_target"] = zeroCountAura });
        var z1 = MakeSyntheticItem("z1", 3000, attrs: new() { ["DamageAmount"] = 10 });
        var z2 = MakeSyntheticItem("z2", 3000, attrs: new() { ["DamageAmount"] = 10 });
        pZero.Hand.TryPlaceOrShift(srcZero, 0);
        pZero.Hand.TryPlaceOrShift(z1, 1);
        pZero.Hand.TryPlaceOrShift(z2, 2);
        AuraEngine.RecalculateAuras(pZero, null, RuleScope.InCombat, 3, 2, repo);
        Assert.Equal(10, (int)z1.GetAttribute("DamageAmount"));
        Assert.Equal(10, (int)z2.GetAttribute("DamageAmount"));
    }

    [Fact]
    public void CyclicAura_TwoFieryChickenCannonsAndShieldedFireClaw_StepsSymmetrically_CapsAt999999_AndResetsOnBreak()
    {
        var repo = Repo;
        var cannonTpl = repo.GetCard(ChickenCannonId)!;
        var clawTpl = repo.GetCard(FireClawId)!;

        var p1 = CreatePlayer("p1");
        var leftCannon = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_left");
        var fireClaw = new CardInstance(clawTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "fc_mid");
        var rightCannon = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_right");

        Assert.True(p1.Hand.TryPlaceOrShift(leftCannon, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(fireClaw, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(rightCannon, 4));

        // 第 1 次重算（冷启动摆盘成型）：面板完全自洽、左右 100% 对称
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.NotNull(p1.CyclicAuraRuntime);
        Assert.True(p1.CyclicAuraRuntime!.HasActiveCycle);
        Assert.True(p1.CyclicAuraRuntime.IsActivelyGrowing);
        Assert.Equal(10, (int)fireClaw.GetAttribute("BurnApplyAmount"));
        Assert.Equal(50, (int)fireClaw.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(50, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(5, (int)leftCannon.GetAttribute("BurnApplyAmount"));
        Assert.Equal(50, (int)rightCannon.GetAttribute("DamageAmount"));
        Assert.Equal(5, (int)rightCannon.GetAttribute("BurnApplyAmount"));

        // allowCyclicStep: false（同次操作的补弹二轮刷新）：严格幂等不误踩
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo, null, allowCyclicStep: false);
        Assert.Equal(10, (int)fireClaw.GetAttribute("BurnApplyAmount"));
        Assert.Equal(50, (int)leftCannon.GetAttribute("DamageAmount"));

        // 局外有动作更新（例：在远端空槽位放入一张无关 0 灼烧卡）：不断环且精确互踩 1 轮
        var unrelated = MakeSyntheticItem("far_misc", 5000, attrs: new() { ["DamageAmount"] = 5 });
        Assert.True(p1.Hand.TryPlaceOrShift(unrelated, 8));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.Equal(20, (int)fireClaw.GetAttribute("BurnApplyAmount"));
        Assert.Equal(100, (int)fireClaw.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(100, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(10, (int)leftCannon.GetAttribute("BurnApplyAmount"));
        Assert.Equal(100, (int)rightCannon.GetAttribute("DamageAmount"));
        Assert.Equal(10, (int)rightCannon.GetAttribute("BurnApplyAmount"));

        // 再操作 1 轮：30/150 对称配 150/15（彻底消除截图 150 盾配 100 伤的割裂）
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.Equal(30, (int)fireClaw.GetAttribute("BurnApplyAmount"));
        Assert.Equal(150, (int)fireClaw.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(150, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(15, (int)leftCannon.GetAttribute("BurnApplyAmount"));
        Assert.Equal(150, (int)rightCannon.GetAttribute("DamageAmount"));
        Assert.Equal(15, (int)rightCannon.GetAttribute("BurnApplyAmount"));

        // 整组三卡同步右移 1 格（0-2-4 -> 1-3-5）：依赖边不变，不断环并顺势推进 1 轮 -> 40/200
        p1.Hand.Cards.Remove(unrelated);
        leftCannon.StartSlot = 1;
        fireClaw.StartSlot = 3;
        rightCannon.StartSlot = 5;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.Equal(40, (int)fireClaw.GetAttribute("BurnApplyAmount"));
        Assert.Equal(200, (int)fireClaw.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(200, (int)leftCannon.GetAttribute("DamageAmount"));

        // 加速测试触顶 999999：给火爪临时增加高灼烧基线使环快速撞顶，验证精确封顶 999999 且停机短路
        fireClaw.PermanentAdd["BurnApplyAmount"] = 250_000;
        for (int step = 0; step < 30 && p1.CyclicAuraRuntime.IsActivelyGrowing; step++)
            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);

        Assert.Equal(999_999, (int)AuraEngine.CyclicAuraCap);
        Assert.Equal((int)AuraEngine.CyclicAuraCap, (int)fireClaw.GetAttribute("ShieldApplyAmount"));
        Assert.Equal((int)AuraEngine.CyclicAuraCap, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal((int)AuraEngine.CyclicAuraCap, (int)rightCannon.GetAttribute("DamageAmount"));
        Assert.True(fireClaw.GetAttribute("BurnApplyAmount") <= AuraEngine.CyclicAuraCap + 1e-6);
        Assert.False(p1.CyclicAuraRuntime.IsActivelyGrowing); // 全部撞顶后自动停机

        // 停机短路回归验证：撞顶停机后在不同 timeMs 再次调用 allowCyclicStep: true 重算，必须命中停机短路且 StepCount 纹丝不动
        int frozenStepCount = p1.CyclicAuraRuntime.StepCount;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo, null, timeMs: 100, allowCyclicStep: true);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo, null, timeMs: 250, allowCyclicStep: true);
        Assert.Equal(frozenStepCount, p1.CyclicAuraRuntime.StepCount);
        Assert.False(p1.CyclicAuraRuntime.IsActivelyGrowing);
        Assert.Equal((int)AuraEngine.CyclicAuraCap, (int)leftCannon.GetAttribute("DamageAmount"));

        // 拆环验收：撤下右鸡农炮（并还原测试用 PermanentAdd），立刻清零重置不残留 999999 假数值！
        fireClaw.PermanentAdd.Clear();
        p1.Hand.Cards.Remove(rightCannon);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.True(fireClaw.GetAttribute("ShieldApplyAmount") <= 100, $"拆环后火爪盾必须清零归位，实际 {fireClaw.GetAttribute("ShieldApplyAmount")}");
        Assert.True(leftCannon.GetAttribute("DamageAmount") <= 100, $"拆环后左炮伤必须清零归位，实际 {leftCannon.GetAttribute("DamageAmount")}");

        // 彻底拆掉火爪：环态清空，左炮归 0
        p1.Hand.Cards.Remove(fireClaw);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.False(p1.CyclicAuraRuntime.HasActiveCycle);
        Assert.Equal(0, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(0, (int)leftCannon.GetAttribute("BurnApplyAmount"));
    }

    [Fact]
    public void CyclicAura_Combat50msStepping_IsSameTickIdempotent_AndStopsAfterCap()
    {
        var repo = Repo;
        var cannonTpl = repo.GetCard(ChickenCannonId)!;
        var clawTpl = repo.GetCard(FireClawId)!;

        var p1 = CreatePlayer("p1");
        var p2 = CreatePlayer("p2");
        var leftCannon = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_l");
        var fireClaw = new CardInstance(clawTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "fc_m");
        var rightCannon = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_r");
        p1.Hand.TryPlaceOrShift(leftCannon, 0);
        p1.Hand.TryPlaceOrShift(fireClaw, 2);
        p1.Hand.TryPlaceOrShift(rightCannon, 4);

        // t=0 开战首算
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 10, 1, repo, null, timeMs: 0);
        Assert.True(AuraEngine.HasActiveGrowingCycle(p1, p2));
        Assert.Equal(50, (int)leftCannon.GetAttribute("DamageAmount"));

        // 同一帧 t=0 多次因其他事件触发重算：严禁同帧连踩！
        for (int i = 0; i < 5; i++)
            AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 10, 1, repo, null, timeMs: 0);
        Assert.Equal(50, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.False(AuraEngine.StepCombatCyclicAurasIfGrowing(p1, p2, 10, 1, repo, timeMs: 0));

        // t=50ms, 100ms, 150ms 每帧推进 1 轮
        Assert.True(AuraEngine.StepCombatCyclicAurasIfGrowing(p1, p2, 10, 1, repo, timeMs: 50));
        Assert.Equal(100, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(100, (int)rightCannon.GetAttribute("DamageAmount"));
        Assert.Equal(20, (int)fireClaw.GetAttribute("BurnApplyAmount"));

        Assert.True(AuraEngine.StepCombatCyclicAurasIfGrowing(p1, p2, 10, 1, repo, timeMs: 100));
        Assert.Equal(150, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(30, (int)fireClaw.GetAttribute("BurnApplyAmount"));

        Assert.True(AuraEngine.StepCombatCyclicAurasIfGrowing(p1, p2, 10, 1, repo, timeMs: 150));
        Assert.Equal(200, (int)leftCannon.GetAttribute("DamageAmount"));
        Assert.Equal(40, (int)fireClaw.GetAttribute("BurnApplyAmount"));

        // 战中左炮被摧毁：下帧立刻清零重置！
        leftCannon.IsDestroyed = true;
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 10, 1, repo, null, timeMs: 200);
        Assert.True(fireClaw.GetAttribute("ShieldApplyAmount") <= 100);
        Assert.True(rightCannon.GetAttribute("DamageAmount") <= 100);
    }

    [Fact]
    public void CyclicAura_TwoShieldedChickenCannons_And_TwoShieldedColossalClaws_GrowAndReset()
    {
        var repo = Repo;

        // 1) 双护盾鸡农炮相邻 + 左侧 30 盾核心
        var p1 = CreatePlayer("p1");
        var core = FindArmoredCore(repo);
        var cannonTpl = repo.GetCard(ChickenCannonId)!;
        var cc1 = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "scc_1");
        var cc2 = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "scc_2");
        p1.Hand.TryPlaceOrShift(core, 0);
        p1.Hand.TryPlaceOrShift(cc1, 2);
        p1.Hand.TryPlaceOrShift(cc2, 4);

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 8, 1, repo);
        Assert.True(p1.CyclicAuraRuntime?.HasActiveCycle == true);
        double d1 = cc1.GetAttribute("DamageAmount");
        for (int i = 0; i < 6; i++)
            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 8, 1, repo);
        Assert.True(cc1.GetAttribute("DamageAmount") > d1 + 50, "双护盾鸡农炮应持续互踩增长");
        Assert.True(cc2.GetAttribute("DamageAmount") > 50);

        // 2) 双护盾庞然巨钳 + 30 盾核心
        var p2 = CreatePlayer("p2");
        var core2 = FindArmoredCore(repo);
        var colossalTpl = repo.GetCard(ColossalClawId)!;
        var claw1 = new CardInstance(colossalTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "claw_1");
        var claw2 = new CardInstance(colossalTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "claw_2");
        p2.Hand.TryPlaceOrShift(core2, 0);
        p2.Hand.TryPlaceOrShift(claw1, 2);
        p2.Hand.TryPlaceOrShift(claw2, 5);

        AuraEngine.RecalculateAuras(p2, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.True(p2.CyclicAuraRuntime?.HasActiveCycle == true);
        Assert.Equal(30, (int)claw1.GetAttribute("DamageAmount"));
        Assert.Equal(30, (int)claw2.GetAttribute("DamageAmount"));

        AuraEngine.RecalculateAuras(p2, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.Equal(60, (int)claw1.GetAttribute("DamageAmount"));
        Assert.Equal(60, (int)claw2.GetAttribute("DamageAmount"));

        AuraEngine.RecalculateAuras(p2, null, RuleScope.OutOfCombat, 10, 1, repo);
        Assert.Equal(90, (int)claw1.GetAttribute("DamageAmount"));
        Assert.Equal(90, (int)claw2.GetAttribute("DamageAmount"));
    }

    [Fact]
    public void ConvergentAuras_And_Endless2MHealth_ZeroRegressionAndNoMisclamp()
    {
        var repo = Repo;

        // 1) Q08 无环组合：1 步精准算准 30/30，且绝不激活 CyclicAuraState
        var p1 = CreatePlayer("p1", "Dooley", 3000);
        var core = FindArmoredCore(repo);
        var claw = new CardInstance(repo.GetCard(ColossalClawId)!, CardTier.Diamond, enchantment: "Shielded", instanceId: "q08_claw");
        var chicken = new CardInstance(repo.GetCard(ChickenCannonId)!, CardTier.Silver, instanceId: "q08_chicken");
        p1.Hand.TryPlaceOrShift(core, 0);
        p1.Hand.TryPlaceOrShift(claw, 2);
        p1.Hand.TryPlaceOrShift(chicken, 5);

        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 1, 1, repo);
        Assert.Equal(30, (int)claw.GetAttribute("DamageAmount"));
        Assert.Equal(30, (int)claw.GetAttribute("ShieldApplyAmount"));
        Assert.False(AuraEngine.HasActiveGrowingCycle(p1));
        Assert.True(p1.CyclicAuraRuntime == null || !p1.CyclicAuraRuntime.HasActiveCycle);

        // 2) 无尽模式 200 万血量 + 成环光环共存：绝不误钳玩家 200 万血量！
        var endlessP = CreatePlayer("endless", "Pygmalien", 2_000_000);
        var cannonTpl = repo.GetCard(ChickenCannonId)!;
        var clawTpl = repo.GetCard(FireClawId)!;
        var ccL = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "e_cc_l");
        var fcM = new CardInstance(clawTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "e_fc_m");
        var ccR = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "e_cc_r");
        endlessP.Hand.TryPlaceOrShift(ccL, 0);
        endlessP.Hand.TryPlaceOrShift(fcM, 2);
        endlessP.Hand.TryPlaceOrShift(ccR, 4);

        AuraEngine.RecalculateAuras(endlessP, null, RuleScope.InCombat, 25, 1, repo);
        Assert.Equal(2_000_000, endlessP.HealthMax);
        for (int t = 1; t <= 5; t++)
            AuraEngine.StepCombatCyclicAurasIfGrowing(endlessP, null, 25, 1, repo, timeMs: t * 50);
        Assert.Equal(2_000_000, endlessP.HealthMax);
    }

    [Fact]
    public void ParallelCloneForCombat_IsolatesCyclicAndRandomAuraState_ZeroOriginalPollution()
    {
        var repo = Repo;
        var cannonTpl = repo.GetCard(ChickenCannonId)!;
        var clawTpl = repo.GetCard(FireClawId)!;

        var original = CreatePlayer("orig");
        var ccL = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "p_cc_l");
        var fcM = new CardInstance(clawTpl, CardTier.Diamond, enchantment: "Shielded", instanceId: "p_fc_m");
        var ccR = new CardInstance(cannonTpl, CardTier.Diamond, enchantment: "Fiery", instanceId: "p_cc_r");
        original.Hand.TryPlaceOrShift(ccL, 0);
        original.Hand.TryPlaceOrShift(fcM, 2);
        original.Hand.TryPlaceOrShift(ccR, 4);

        // 局外先踩 2 轮，记录原始基线
        AuraEngine.RecalculateAuras(original, null, RuleScope.OutOfCombat, 10, 1, repo);
        AuraEngine.RecalculateAuras(original, null, RuleScope.OutOfCombat, 10, 1, repo);
        int origBurnBefore = (int)fcM.GetAttribute("BurnApplyAmount");
        int origStepBefore = original.CyclicAuraRuntime!.StepCount;
        Assert.Equal(20, origBurnBefore);

        // 模拟军师 24 线程并发 CloneForCombat + 每场独立推进 10 帧
        var results = new int[24];
        Parallel.For(0, 24, i =>
        {
            var clone = original.CloneForCombat();
            Assert.Null(clone.CyclicAuraRuntime);
            Assert.Null(clone.RandomAuraLocks);

            int seed = AuraEngine.DeriveDeterministicAuraSeed(1000);
            AuraEngine.RecalculateAuras(clone, null, RuleScope.InCombat, 10, 1, repo, null, timeMs: 0, auraRandomSeed: seed);
            for (int tick = 1; tick <= 10; tick++)
                AuraEngine.StepCombatCyclicAurasIfGrowing(clone, null, 10, 1, repo, timeMs: tick * 50, auraRandomSeed: seed);

            var clonedClaw = clone.Hand.Cards.First(c => c.InstanceId == "p_fc_m");
            results[i] = (int)clonedClaw.GetAttribute("BurnApplyAmount");
        });

        // 所有并发副本结果完全一致（冷启动 10 + 10 帧每帧 +10 = 110），且原始盘面纹丝不动
        Assert.All(results, r => Assert.Equal(110, r));
        Assert.Equal(origBurnBefore, (int)fcM.GetAttribute("BurnApplyAmount"));
        Assert.Equal(origStepBefore, original.CyclicAuraRuntime.StepCount);
    }
}
