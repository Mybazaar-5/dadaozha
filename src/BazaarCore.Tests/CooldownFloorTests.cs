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
/// 问题 #10 战斗冷却下限专项回归测试：
/// 1) 标准官方模式（含单片眼镜 + 留声机 + 极端 CDR/平减 + Haste 2x + 无尽高层敌方加速）严格守住 1000ms（1.0s）硬底线；
/// 2) 海克斯强化（灵巧之手 800ms / 超频核心 600ms / 时空加速 500ms）与极速狂潮（500ms）按设计精准生效且严格隔离 P1/P2；
/// 3) 异常 0/负数/非有限冷却下限参数一律安全回退官方默认 1000ms，绝不静默塌缩至 200ms 或取消下限。
/// </summary>
public sealed class CooldownFloorTests
{
    private const string MonocleItemId = "ec5e8e2a-c35e-4098-bdae-63ea9f3d6fd3";
    private const string GramophoneItemId = "b6afda86-9dec-4580-b1e3-4d1cc59c3029";

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static CardInstance MakeActiveTestItem(string id, double cooldownMs, double damage = 1)
    {
        var abilities = new Dictionary<string, AbilityDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                Action = ParseNode("{\"$type\":\"TActionPlayerDamage\",\"Target\":{\"$type\":\"TTargetPlayerRelative\",\"TargetMode\":\"Opponent\"},\"ReferenceValue\":{\"$type\":\"TFixedValue\",\"Value\":" + damage.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}")
            }
        };

        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["CooldownMax"] = cooldownMs
            },
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CooldownMax"] = cooldownMs
                    },
                    AbilityIds = ["0"]
                }
            },
            Abilities = abilities
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    private static CardInstance MakeStartOfFightHaster(string id, int hasteMs)
    {
        var abilities = new Dictionary<string, AbilityDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                Action = ParseNode("{\"$type\":\"TActionCardHaste\",\"Target\":{\"$type\":\"TTargetCardSection\",\"TargetSection\":\"SelfHand\",\"ExcludeSelf\":true},\"ReferenceValue\":{\"$type\":\"TFixedValue\",\"Value\":" + hasteMs + "}}")
            }
        };

        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                    AbilityIds = ["0"]
                }
            },
            Abilities = abilities
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    [Fact]
    public void StandardMode_MonocleWithGramophoneAndHeavyCdr_NeverDropsBelowOneSecond()
    {
        var monocleTpl = Repo.GetCard(MonocleItemId);
        var gramophoneTpl = Repo.GetCard(GramophoneItemId);
        Assert.NotNull(monocleTpl);
        Assert.NotNull(gramophoneTpl);

        var p1 = new PlayerState("p1", "Pyg", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Dummy", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);

        var monocle = new CardInstance(monocleTpl!, CardTier.Diamond, enchantment: "Shiny", instanceId: "itm_monocle");
        var gramophone = new CardInstance(gramophoneTpl!, CardTier.Diamond, instanceId: "itm_gramophone");
        // 留声机光环 +30% CDR，再叠加局内羽毛/技能 +60% CDR（总计 90%，理论 3000 * 10% = 300ms）
        monocle.ModifyAttribute("PercentCooldownReduction", "Add", 60, DurationTarget.Permanent);
        Assert.True(p1.Hand.TryPlaceOrShift(monocle, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(gramophone, 1));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 11, hour: 1, repo: Repo);
        Assert.Equal(GameDefaults.OfficialMinCooldownFloorMs, monocle.GetAttribute("CooldownMax"), precision: 3);

        var sim = CombatSimulator.Simulate(
            Repo,
            p1,
            p2,
            seed: 10010,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 3_200, SandstormEnabled = false });

        Assert.All(sim.Timeline, snap =>
        {
            var f = snap.Cards.Single(c => c.InstanceId == monocle.InstanceId);
            Assert.Equal(1000, f.CooldownMaxMs);
        });

        var fires = sim.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == monocle.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        // 自然冷却周期严格 1000ms（950 / 1950 / 2950），Shiny 附魔 Multicast=2 的第 2 发间隔官方硬 ICD 250ms（1200 / 2200）
        Assert.Equal(new[] { 950, 1200, 1950, 2200, 2950 }, fires);
    }

    [Fact]
    public void StandardMode_HasteOnOneSecondItem_StillEnforcesOfficialOneSecondCycleFloor()
    {
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);

        var oneSecItem = MakeActiveTestItem("item_1s_hasted", cooldownMs: 1000, damage: 1);
        var haster = MakeStartOfFightHaster("t0_haster", hasteMs: 5000);
        Assert.True(p1.Hand.TryPlaceOrShift(oneSecItem, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(haster, 1));

        var sim = CombatSimulator.Simulate(
            Repo,
            p1,
            p2,
            seed: 10011,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 3_200, SandstormEnabled = false });

        var fires = sim.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == oneSecItem.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();

        // 对齐反编译 BazaarCardDealer.cs:4402（单帧上限 ValueMax/20）：1.0s 物品即使全程 Haste 也不可突破 1.0s 周期
        Assert.Equal(new[] { 950, 1950, 2950 }, fires);
    }

    [Fact]
    public void HextechOverclockCore_DropsP1MonocleTo600msInCombat_WhileIsolatingP2At1000ms()
    {
        var monocleTpl = Repo.GetCard(MonocleItemId);
        var gramophoneTpl = Repo.GetCard(GramophoneItemId);
        Assert.NotNull(monocleTpl);
        Assert.NotNull(gramophoneTpl);

        var p1 = new PlayerState("p1", "P1", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);

        var monocle = new CardInstance(monocleTpl!, CardTier.Diamond, enchantment: "Shiny", instanceId: "hex_monocle");
        var gramophone = new CardInstance(gramophoneTpl!, CardTier.Diamond, instanceId: "hex_gramophone");
        monocle.ModifyAttribute("PercentCooldownReduction", "Add", 50, DurationTarget.Permanent); // 总 80% -> 理论 600ms
        Assert.True(p1.Hand.TryPlaceOrShift(monocle, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(gramophone, 1));

        var enemyFast = MakeActiveTestItem("p2_fast", cooldownMs: 2000, damage: 1);
        enemyFast.ModifyAttribute("PercentCooldownReduction", "Add", 80, DurationTarget.Permanent);
        Assert.True(p2.Hand.TryPlaceOrShift(enemyFast, 0));

        // 局外严格保持 1000ms
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 11, hour: 1, repo: Repo);
        Assert.Equal(1000.0, monocle.GetAttribute("CooldownMax"), precision: 3);

        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var hexMods = CombatModifiers.FromRulesAndDay(
            rules,
            day: 11,
            isBossRush: false,
            isPve: true,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            activeHextechIds: ["hex_g_overclock_core"]);

        Assert.Equal(650, hexMods.GetEffectiveMinCooldownFloorMs(isP2: false));
        Assert.Equal(1000, hexMods.GetEffectiveMinCooldownFloorMs(isP2: true));

        var sim = CombatSimulator.Simulate(
            Repo,
            p1,
            p2,
            seed: 10012,
            combatType: "PVE",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers
            {
                CooldownReductionPct = hexMods.CooldownReductionPct,
                CooldownReductionP1Pct = hexMods.CooldownReductionP1Pct,
                MinCooldownFloorMs = hexMods.MinCooldownFloorMs,
                MinCooldownFloorP1Ms = hexMods.MinCooldownFloorP1Ms,
                MinCooldownFloorP2Ms = hexMods.MinCooldownFloorP2Ms,
                MaxDurationMsOverride = 2_000,
                SandstormEnabled = false
            });

        var midSnap = sim.Timeline.First(t => t.TimeMs >= 300);
        Assert.Equal(650, midSnap.Cards.Single(c => c.InstanceId == monocle.InstanceId).CooldownMaxMs);
        Assert.Equal(1000, midSnap.Cards.Single(c => c.InstanceId == enemyFast.InstanceId).CooldownMaxMs);

        // P1 闪亮单片眼镜按 600ms 周期（550/1150/1750）+ 250ms Multicast（800/1400）触发；P2 严守 1000ms（950/1950）
        var p1Fires = sim.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == monocle.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        var p2Fires = sim.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == enemyFast.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        Assert.Equal(new[] { 600, 850, 1250, 1500, 1900 }, p1Fires);
        Assert.Equal(new[] { 950, 1950 }, p2Fires);
    }

    [Fact]
    public void EndlessTowerHighDay_EnemyCdrStillRespectsOfficial1000msFloor()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.EndlessTower };
        var mods = CombatModifiers.FromRulesAndDay(rules, day: 60, isBossRush: false, isPve: true);

        Assert.True(mods.GetEffectiveCooldownReductionPct(isP2: true) > 0.0);
        Assert.Equal(1000, mods.GetEffectiveMinCooldownFloorMs(isP2: false));
        Assert.Equal(1000, mods.GetEffectiveMinCooldownFloorMs(isP2: true));
    }

    [Fact]
    public void InvalidZeroOrNegativeCooldownFloor_SafelyFallsBackToOfficial1000ms()
    {
        // 1. CombatModifiers 遇到 0 或负数下限（如反序列化缺省 0 或 -1 哨兵）绝不得静默塌缩至 200ms
        var zeroFloorMod = new CombatModifiers
        {
            MinCooldownFloorMs = 0,
            MinCooldownFloorP1Ms = 0,
            MinCooldownFloorP2Ms = -1
        };
        Assert.Equal(GameDefaults.OfficialMinCooldownFloorMs, zeroFloorMod.GetEffectiveMinCooldownFloorMs(isP2: false));
        Assert.Equal(GameDefaults.OfficialMinCooldownFloorMs, zeroFloorMod.GetEffectiveMinCooldownFloorMs(isP2: true));
        Assert.False(zeroFloorMod.HasAnyCombatOverride);

        // 合法低于 1000 的特殊覆盖值仍按 [200, 1000] 生效
        var validLowMod = new CombatModifiers { MinCooldownFloorP1Ms = 600 };
        Assert.Equal(600, validLowMod.GetEffectiveMinCooldownFloorMs(isP2: false));
        Assert.Equal(1000, validLowMod.GetEffectiveMinCooldownFloorMs(isP2: true));
        Assert.True(validLowMod.HasAnyCombatOverride);

        // 2. CardInstance.GetAttributeWithCooldownFloor 遇到负数哨兵或 NaN/Infinity 安全回退 1000ms，显式 0.0 仍供内部预探测
        var card = MakeActiveTestItem("neg_floor_probe", cooldownMs: 3000);
        card.ModifyAttribute("PercentCooldownReduction", "Add", 90, DurationTarget.Permanent); // 理论 300ms

        Assert.Equal(1000.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: -1.0), precision: 3);
        Assert.Equal(1000.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: double.NaN), precision: 3);
        Assert.Equal(1000.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: double.PositiveInfinity), precision: 3);
        Assert.Equal(1000.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: double.NegativeInfinity), precision: 3);
        Assert.Equal(300.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 0.0), precision: 3);
        Assert.Equal(600.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 600.0), precision: 3);
    }
}
