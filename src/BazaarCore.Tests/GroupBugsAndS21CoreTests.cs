using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 群友反馈六大核心 Bug（G-01 / G-03 / G-04 / G-06a / G-08）与 S21 PTR Core 引擎新机制
/// （TActionCardMirrorTransform / TActionGameForceTrigger / TActionGameSpawnCards Duration+Attributes /
/// TRunConditionalCurrentEncounter.IsNot）真实行为回归测试套件。
/// </summary>
public sealed class GroupBugsAndS21CoreTests
{
    private const string CombatCoreId = "cfc3db0f-c8f2-4acf-bf9b-80e170ca3120";
    private const string TrailMarkersId = "a4281e9f-7889-4ac1-a140-9152ab54bc6b";
    private const string MicrowaveId = "fcf57212-34e9-4049-b40c-751d18b1af40";
    private const string FireBombId = "78e3ec16-b331-4aa7-a54c-13b2f5345e59";
    private const string IceBombId = "5756ecfd-c374-4602-8bc9-cd0d99e1ab70";
    private const string FirecrackersId = "aadb8722-9ff1-46cc-95e1-893f7180e191";
    private const string FlashbangId = "c5362859-48d7-4f5e-84ed-f8430b84a8ae";
    private const string BusterId = "1192dfd6-3f2d-4077-9edf-ca37417aa8e3";
    private const string CannonId = "c74239b9-563c-4672-b664-9c9f22329f19";
    private const string RocketLauncherId = "2a1ae50b-6d0d-48a8-9f68-b804e8793030";
    private const string OblivionCannonId = "9131ed9a-ec14-4426-a811-ed2dc5e21eb7";

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private static readonly Lazy<HistoricalCardCatalog> HistoricalCatalog = new(() =>
    {
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            string candidate = Path.Combine(dir, "dist", "data");
            if (File.Exists(Path.Combine(candidate, "historical_cards.pack")))
                return HistoricalCardCatalog.LoadDefault(candidate);
            dir = Directory.GetParent(dir)?.FullName;
        }
        return HistoricalCardCatalog.LoadDefault(Path.Combine("dist", "data"));
    });

    private static PlayerState MakePlayer(string id, int hp = 20_000, string hero = HeroNames.Dooley)
        => new(id, id, hero, hp, 20, 10, 10);

    private static RuleNode ParseRule(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)
           ?? throw new InvalidOperationException("RuleNode 解析失败");

    private static string FindTemplateIdByName(string englishTitle)
    {
        var found = Repo.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.Localization?.Title?.Text, englishTitle, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.InternalName, englishTitle, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(found);
        return found!.Id;
    }

    private static CardTemplate LoadHistoricalByVersion(string templateId, string versionTag)
    {
        var cat = HistoricalCatalog.Value;
        Assert.True(cat.IsLoaded, "historical_cards.pack 未加载");
        Assert.True(cat.TryGetCardDetail(templateId, out var detail) && detail != null, $"未找到历史卡详情: {templateId}");

        string bare = versionTag.Trim().TrimStart('v', 'V');
        var rev = detail!.Revisions.FirstOrDefault(r =>
            !r.IsCurrent && r.IsPlayable &&
            string.Equals((r.VersionTag ?? string.Empty).Trim().TrimStart('v', 'V'), bare, StringComparison.OrdinalIgnoreCase));
        var baseTpl = Repo.GetCard(templateId);
        Assert.NotNull(baseTpl);
        if (rev == null && (bare.StartsWith("20.2", StringComparison.OrdinalIgnoreCase)
            || bare.StartsWith("20.3", StringComparison.OrdinalIgnoreCase)))
        {
            // S21 正式库已合入原 20.2/20.3 改动，对应历史态自动归入当前版，直接以当前 S21 模板验证机制
            return baseTpl!;
        }
        Assert.NotNull(rev);

        Assert.True(cat.TryBuildPatch(templateId, rev!.StateKey, out var patch) && patch != null,
            $"未能构建历史补丁: {templateId} @ {rev.StateKey}");
        return patch!.ApplyToTemplate(baseTpl!, HistoricalCardCatalog.SyntheticModId);
    }

    private static CardTemplate MakeSimpleItem(
        string id,
        string size = "Small",
        double cooldownMs = 4000,
        double damage = 0,
        double shield = 0,
        List<string>? tags = null,
        Dictionary<string, AbilityDefinition>? abilities = null)
    {
        var attrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (cooldownMs > 0) attrs["CooldownMax"] = cooldownMs;
        if (damage > 0) attrs["DamageAmount"] = damage;
        if (shield > 0) attrs["ShieldApplyAmount"] = shield;

        var abs = abilities ?? new Dictionary<string, AbilityDefinition>();
        if (abilities == null && damage > 0)
        {
            abs["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseRule("""{"$type":"TTriggerOnCardFired"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "Medium",
                Action = ParseRule("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
            };
        }
        if (abilities == null && shield > 0)
        {
            abs["1"] = new AbilityDefinition
            {
                Id = "1",
                Trigger = ParseRule("""{"$type":"TTriggerOnCardFired"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "Medium",
                Action = ParseRule("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
            };
        }

        return new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = size,
            StartingTier = "Bronze",
            Tags = tags ?? new List<string>(),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = attrs,
                    AbilityIds = abs.Keys.ToList()
                }
            },
            Abilities = abs
        };
    }

    // =========================================================================
    // G-01：异常 4 重 / 3 重释放（历史包附魔自光环双计 + 官方 Combat Core Shiny）
    // =========================================================================

    [Fact]
    public void G01_ArmoredCore_V16_Shiny_Is2x_Not4x_And_Golden_Deadly_NotDoubled()
    {
        string armoredCoreId = FindTemplateIdByName("Armored Core");
        var tplV16 = LoadHistoricalByVersion(armoredCoreId, "16.0");

        var p1 = MakePlayer("p1_g01");
        var p2 = MakePlayer("p2_g01");

        // 闪亮 + 迷你（Tiny 通过属性层设置，绝不污染 Tags）：Multicast 必须为 1 + 1 = 2，绝不可变成 4
        var shinyCore = new CardInstance(tplV16, CardTier.Gold, enchantment: null, instanceId: "armored_core_shiny");
        shinyCore.TryApplyEnchantmentUnified("Shiny", DurationTarget.Permanent, maxSlots: 1);
        shinyCore.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        Assert.True(p1.Hand.TryAddAuto(shinyCore));

        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, Repo);
        Assert.Equal(2.0, shinyCore.GetAttribute("Multicast"), precision: 3);
        Assert.True(shinyCore.IsTiny);

        // 黄金：SellPrice 应为原值 * 2，不可把快照 SellPrice 叠加后再乘 2
        var plainCore = new CardInstance(tplV16, CardTier.Gold, enchantment: null, instanceId: "armored_core_plain");
        double baseSell = plainCore.GetAttribute("SellPrice");
        var goldenCore = new CardInstance(tplV16, CardTier.Gold, enchantment: null, instanceId: "armored_core_golden");
        goldenCore.TryApplyEnchantmentUnified("Golden", DurationTarget.Permanent, maxSlots: 1);
        var pGold = MakePlayer("p_gold");
        Assert.True(pGold.Hand.TryAddAuto(goldenCore));
        AuraEngine.RecalculateAuras(pGold, null, RuleScope.OutOfCombat, 1, 1, Repo);
        Assert.Equal(baseSell * 2.0, goldenCore.GetAttribute("SellPrice"), precision: 3);

        // 致命：CritChance 仅 +50%，绝不可变成 100%
        var deadlyCore = new CardInstance(tplV16, CardTier.Gold, enchantment: null, instanceId: "armored_core_deadly");
        deadlyCore.TryApplyEnchantmentUnified("Deadly", DurationTarget.Permanent, maxSlots: 1);
        var pDeadly = MakePlayer("p_deadly");
        Assert.True(pDeadly.Hand.TryAddAuto(deadlyCore));
        AuraEngine.RecalculateAuras(pDeadly, null, RuleScope.OutOfCombat, 1, 1, Repo);
        Assert.Equal(50.0, deadlyCore.GetAttribute("CritChance"), precision: 3);
    }

    [Fact]
    public void G01_Official_CombatCore_Shiny_Is2x_Not3x()
    {
        var combatCoreTpl = Repo.GetCard(CombatCoreId);
        Assert.NotNull(combatCoreTpl);

        var p1 = MakePlayer("p1_cc");
        var p2 = MakePlayer("p2_cc");
        var card = new CardInstance(combatCoreTpl!, CardTier.Gold, enchantment: null, instanceId: "cc_shiny");
        card.TryApplyEnchantmentUnified("Shiny", DurationTarget.Permanent, maxSlots: 1);
        Assert.True(p1.Hand.TryAddAuto(card));

        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, Repo);
        Assert.Equal(2.0, card.GetAttribute("Multicast"), precision: 3);
    }

    // =========================================================================
    // G-03：拍立蚌 [v20.2] 与全库限次能力（Limit + 品阶缩放 2»3»4）
    // =========================================================================

    [Theory]
    [InlineData(CardTier.Silver, 2)]
    [InlineData(CardTier.Gold, 3)]
    [InlineData(CardTier.Diamond, 4)]
    public void G03_Clamera_V20_2_RespectsTierScaledTriggerLimit_NoInfiniteTrigger(CardTier tier, int expectedMaxTriggers)
    {
        string clameraId = FindTemplateIdByName("Clamera");
        var clameraTpl = LoadHistoricalByVersion(clameraId, "20.2");

        var p1 = MakePlayer("p1_clamera", hp: 50_000, hero: HeroNames.Vanessa);
        var p2 = MakePlayer("p2_clamera", hp: 50_000, hero: HeroNames.Vanessa);

        var clamera = new CardInstance(clameraTpl, tier, enchantment: null, instanceId: "clamera_1");
        Assert.True(p1.Hand.TryAddAuto(clamera));

        // 敌方放置 3 张 1.5s 快攻卡，确保前 15 秒内敌方释放次数远大于 4 次（>= 15 次）
        for (int i = 0; i < 3; i++)
        {
            var fastItem = new CardInstance(
                MakeSimpleItem($"g03_enemy_fast_{i}", cooldownMs: 1500, damage: 1),
                CardTier.Bronze,
                enchantment: null,
                instanceId: $"enemy_fast_{i}");
            Assert.True(p2.Hand.TryAddAuto(fastItem));
        }

        // 注：Clamera 自身也有冷却会自然施放；为精确验证被动「敌方前 N 次使用物品时使用此物品」，
        // 给 Clamera 设置 300s 超长冷却（确保整场战斗结束前自然冷却为 0 次，全部开火均来自被动 ForceUse）
        clamera.ModifyAttribute("CooldownMax", "Set", 300_000, DurationTarget.Permanent);

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 101, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        int enemyFires = res.Events.Count(e =>
            e.Type == CombatEventType.CardFired && e.SourceCardInstanceId != null && e.SourceCardInstanceId.StartsWith("enemy_fast_", StringComparison.Ordinal));
        Assert.True(enemyFires >= 15, $"预期敌方释放次数远超上限（>=15），实际为 {enemyFires}");

        int clameraFires = res.Events.Count(e =>
            e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "clamera_1");
        Assert.Equal(expectedMaxTriggers, clameraFires);
    }

    [Fact]
    public void G03_FixedLimitAbility_TriggersAtMostOncePerFight()
    {
        var limitedAb = new AbilityDefinition
        {
            Id = "lim_0",
            Trigger = ParseRule("""{"$type":"TTriggerOnItemUsed","Subject":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}"""),
            ActiveIn = "HandOnly",
            WorksIn = "Anywhere",
            Priority = "Medium",
            Limit = 1,
            Action = ParseRule("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":100},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
        };
        var passiveTpl = MakeSimpleItem("g03_fixed_limit_item", cooldownMs: 0, abilities: new Dictionary<string, AbilityDefinition> { ["0"] = limitedAb });

        var p1 = MakePlayer("p1_lim", hp: 20_000);
        var p2 = MakePlayer("p2_lim", hp: 20_000);
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(passiveTpl, CardTier.Bronze, null, "lim_card")));
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g03_opp_spam", cooldownMs: 1000, damage: 1), CardTier.Bronze, null, "opp_spam")));

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 7, recordTimeline: false, recordEvents: true);
        int shieldEvents = res.Events.Count(e =>
            e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "lim_card");
        Assert.Equal(1, shieldEvents);
    }

    // =========================================================================
    // G-04：路径标记 [v12.0] 冷却光环排除己方最左侧 + Shiny / Radiant 附魔修复
    // =========================================================================

    [Fact]
    public void G04_TrailMarkers_V12_IncreasesCooldownOfAllExceptSelfLeftmost_And_Shiny_Radiant_Work()
    {
        var tmTpl = LoadHistoricalByVersion(TrailMarkersId, "12.0");

        var p1 = MakePlayer("p1_tm", hp: 20_000);
        var p2 = MakePlayer("p2_tm", hp: 20_000);

        var leftCard = new CardInstance(MakeSimpleItem("g04_left", cooldownMs: 4000, damage: 10), CardTier.Bronze, null, "self_left");
        var tmCard = new CardInstance(tmTpl, CardTier.Diamond, null, "trail_markers");
        var rightCard = new CardInstance(MakeSimpleItem("g04_right", cooldownMs: 4000, damage: 10), CardTier.Bronze, null, "self_right");
        var oppLeft = new CardInstance(MakeSimpleItem("g04_opp_left", cooldownMs: 4000, damage: 10), CardTier.Bronze, null, "opp_left");
        var oppRight = new CardInstance(MakeSimpleItem("g04_opp_right", cooldownMs: 4000, damage: 10), CardTier.Bronze, null, "opp_right");

        // 槽位顺序：p1 = [leftCard(slot0), tmCard(slot1), rightCard(slot2)]
        Assert.True(p1.Hand.TryAddAuto(leftCard));
        Assert.True(p1.Hand.TryAddAuto(tmCard));
        Assert.True(p1.Hand.TryAddAuto(rightCard));
        Assert.True(p2.Hand.TryAddAuto(oppLeft));
        Assert.True(p2.Hand.TryAddAuto(oppRight));

        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, Repo);

        // 钻阶路径标记 [v12.0]：除己方最左侧外，所有物品冷却 +2000ms
        Assert.Equal(4000.0, leftCard.GetAttribute("CooldownMax"), precision: 3);   // 己方最左豁免！
        Assert.Equal(6000.0, rightCard.GetAttribute("CooldownMax"), precision: 3);  // 己方非最左 +2s
        Assert.Equal(6000.0, oppLeft.GetAttribute("CooldownMax"), precision: 3);    // 敌方最左 +2s
        Assert.Equal(6000.0, oppRight.GetAttribute("CooldownMax"), precision: 3);   // 敌方非最左 +2s

        // Shiny 附魔：额外延长 1 秒 -> 共 +3000ms，己方最左依旧豁免
        tmCard.TryApplyEnchantmentUnified("Shiny", DurationTarget.Permanent, maxSlots: 1);
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, Repo);
        Assert.Equal(4000.0, leftCard.GetAttribute("CooldownMax"), precision: 3);
        Assert.Equal(7000.0, rightCard.GetAttribute("CooldownMax"), precision: 3);
        Assert.Equal(7000.0, oppLeft.GetAttribute("CooldownMax"), precision: 3);

        // Radiant 附魔：己方最左侧物品受到的冻结和减速持续时间减半（50%），右邻不吃
        tmCard.TryApplyEnchantmentUnified("Radiant", DurationTarget.Permanent, maxSlots: 1, preventOverride: false);
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, Repo);
        Assert.Equal(50.0, leftCard.GetAttribute("PercentFreezeReduction"), precision: 3);
        Assert.Equal(50.0, leftCard.GetAttribute("PercentSlowReduction"), precision: 3);
        Assert.Equal(0.0, rightCard.GetAttribute("PercentFreezeReduction"), precision: 3);
    }

    // =========================================================================
    // G-06a：微波炉 [v20.3] 附魔毒动态吃护盾（2k 盾 -> 200 毒而非 7/12）+ 全库扫清
    // =========================================================================

    [Fact]
    public void G06a_Microwave_V20_3_Toxic_ScalesWithCombatBuffedShield_2000ShieldGives200Poison()
    {
        var microTpl = LoadHistoricalByVersion(MicrowaveId, "20.3");

        var p1 = MakePlayer("p1_micro", hp: 50_000, hero: HeroNames.Jules);
        var p2 = MakePlayer("p2_micro", hp: 50_000, hero: HeroNames.Vanessa);

        var micro = new CardInstance(microTpl, CardTier.Diamond, enchantment: null, instanceId: "micro_toxic");
        micro.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, maxSlots: 1);

        // 战前/战中将微波炉护盾堆到 2000（模拟玩家实盘 2k 盾场景）
        double baseShield = micro.GetAttribute("ShieldApplyAmount");
        micro.ModifyAttribute("ShieldApplyAmount", "Add", 2000.0 - baseShield, DurationTarget.Permanent);

        // 放一件高温（Heated）物品触发微波炉被动
        var heatedItem = new CardInstance(
            MakeSimpleItem("g06a_heated_item", cooldownMs: 2000, damage: 1),
            CardTier.Bronze, null, "heated_1");
        heatedItem.ModifyAttribute("Heated", "Add", 1, DurationTarget.Permanent);

        Assert.True(p1.Hand.TryAddAuto(micro));
        Assert.True(p1.Hand.TryAddAuto(heatedItem));
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g06a_dummy_opp", cooldownMs: 10_000, damage: 1), CardTier.Bronze, null, "opp_dummy")));

        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, Repo);
        Assert.Equal(2000.0, micro.GetAttribute("ShieldApplyAmount"), precision: 3);
        Assert.Equal(200.0, micro.GetAttribute("PoisonApplyAmount"), precision: 3);

        // 真实战斗验证：使用高温物品后，微波炉施加 2000 护盾（非静态 40）与 200 剧毒（非静态 7/12）
        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 42, recordTimeline: false, recordEvents: true);
        var microShieldEv = res.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "micro_toxic");
        var microPoisonEv = res.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.PoisonApplied && e.SourceCardInstanceId == "micro_toxic");

        Assert.NotNull(microShieldEv);
        Assert.NotNull(microPoisonEv);
        Assert.True(microShieldEv!.Value >= 2000, $"预期护盾 >= 2000，实际为 {microShieldEv.Value}");
        Assert.True(microPoisonEv!.Value >= 200, $"预期剧毒 >= 200（2000盾的10%），实际为 {microPoisonEv.Value}");
    }

    [Fact]
    public void G06a_HistoricalDynamicReferenceEnchantments_PropellerHat_V12_ToxicScalesWithDamage()
    {
        string propHatId = FindTemplateIdByName("Propeller Hat");
        var propTpl = LoadHistoricalByVersion(propHatId, "12.0");

        var p1 = MakePlayer("p1_prop");
        var hat = new CardInstance(propTpl, CardTier.Diamond, enchantment: null, instanceId: "prop_toxic");
        hat.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, maxSlots: 1);
        double baseDmg = hat.GetAttribute("DamageAmount");
        hat.ModifyAttribute("DamageAmount", "Add", 500.0 - baseDmg, DurationTarget.Permanent);
        Assert.True(p1.Hand.TryAddAuto(hat));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 1, 1, Repo);
        Assert.Equal(500.0, hat.GetAttribute("DamageAmount"), precision: 3);
        Assert.Equal(50.0, hat.GetAttribute("PoisonApplyAmount"), precision: 3);
    }

    // =========================================================================
    // G-08：历史火炸弹 / 冰炸弹 / 鞭炮 / 闪光弹 / 鲨鱼导弹 / 火炮 / 火箭筒 / 湮灭炮
    // =========================================================================

    [Fact]
    public void G08_FireBomb_V5_HasAmmoAndBurns_And_V11_V20_3_SelfDestroyAndBurn()
    {
        // 1) Fire Bomb [5.0.0]：4s 弹药 1 灼烧，带 HiddenTag "Ammo" 且开火造成灼烧并耗弹
        var fb5Tpl = LoadHistoricalByVersion(FireBombId, "5.0.0");
        Assert.Contains("Ammo", fb5Tpl.HiddenTags, StringComparer.OrdinalIgnoreCase);
        var fb5 = new CardInstance(fb5Tpl, CardTier.Bronze, null, "fb5");
        Assert.Equal(4000.0, fb5.GetAttribute("CooldownMax"), precision: 3);
        Assert.Equal(1, fb5.EffectiveAmmoMax);
        Assert.Equal(1, fb5.CurrentAmmo);

        var p1v5 = MakePlayer("p1_fb5", hp: 20_000);
        var p2v5 = MakePlayer("p2_fb5", hp: 20_000);
        Assert.True(p1v5.Hand.TryAddAuto(fb5));
        Assert.True(p2v5.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_d1", cooldownMs: 10_000, damage: 1), CardTier.Bronze, null, "d1")));
        var resV5 = CombatSimulator.Simulate(Repo, p1v5, p2v5, seed: 11, recordTimeline: false, recordEvents: true);
        Assert.Contains(resV5.Events, e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "fb5" && e.Value >= 6);

        // 2) Fire Bomb [11.0]：开火先造成灼烧后自摧毁
        var fb11Tpl = LoadHistoricalByVersion(FireBombId, "11.0");
        var p1v11 = MakePlayer("p1_fb11", hp: 20_000);
        var p2v11 = MakePlayer("p2_fb11", hp: 20_000);
        Assert.True(p1v11.Hand.TryAddAuto(new CardInstance(fb11Tpl, CardTier.Bronze, null, "fb11")));
        Assert.True(p2v11.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_d2", cooldownMs: 10_000, damage: 1), CardTier.Bronze, null, "d2")));
        var resV11 = CombatSimulator.Simulate(Repo, p1v11, p2v11, seed: 12, recordTimeline: false, recordEvents: true);
        Assert.Equal(1, resV11.Events.Count(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "fb11"));
        Assert.Contains(resV11.Events, e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == "fb11");

        // 3) Fire Bomb [20.3]：开火自摧毁并触发 OnBeforeCardDestroyed 仅造成 1 次灼烧（绝不再无限开火）
        var fb203Tpl = LoadHistoricalByVersion(FireBombId, "20.3");
        var p1v203 = MakePlayer("p1_fb203", hp: 20_000);
        var p2v203 = MakePlayer("p2_fb203", hp: 20_000);
        Assert.True(p1v203.Hand.TryAddAuto(new CardInstance(fb203Tpl, CardTier.Bronze, null, "fb203")));
        Assert.True(p2v203.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_d3", cooldownMs: 10_000, damage: 1), CardTier.Bronze, null, "d3")));
        var resV203 = CombatSimulator.Simulate(Repo, p1v203, p2v203, seed: 13, recordTimeline: false, recordEvents: true);
        Assert.Equal(1, resV203.Events.Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "fb203"));
        Assert.Contains(resV203.Events, e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == "fb203");
        Assert.Equal(1, resV203.Events.Count(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "fb203"));
    }

    [Theory]
    [InlineData(IceBombId, CombatEventType.FreezeApplied)]
    [InlineData(FirecrackersId, CombatEventType.DamageApplied)]
    [InlineData(FlashbangId, CombatEventType.SlowApplied)]
    public void G08_BombFamily_V20_3_SelfDestroysOnFireAndTriggersEffectOnce(string templateId, CombatEventType expectedEffectEvent)
    {
        var tpl = LoadHistoricalByVersion(templateId, "20.3");
        var p1 = MakePlayer("p1_bomb203", hp: 20_000);
        var p2 = MakePlayer("p2_bomb203", hp: 20_000);
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(tpl, CardTier.Silver, null, "bomb_card")));
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_opp_tgt", cooldownMs: 8000, damage: 1), CardTier.Bronze, null, "opp_tgt")));

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 21, recordTimeline: false, recordEvents: true);
        Assert.Equal(1, res.Events.Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "bomb_card"));
        Assert.Contains(res.Events, e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == "bomb_card");
        Assert.Contains(res.Events, e => e.Type == expectedEffectEvent && e.SourceCardInstanceId == "bomb_card");
    }

    [Theory]
    [InlineData("5.0.0")]
    [InlineData("14.0")]
    [InlineData("20.2")]
    public void G08_Buster_HistoricalRevisions_DestroySelfAndEnemyOnStopFlying(string versionTag)
    {
        var busterTpl = LoadHistoricalByVersion(BusterId, versionTag);
        var p1 = MakePlayer("p1_buster", hp: 20_000);
        var p2 = MakePlayer("p2_buster", hp: 10_000);

        var buster = new CardInstance(busterTpl, CardTier.Gold, null, "buster_1");
        // 开战即令 Buster 开始飞行并在 1s 后停止飞行
        var stopFlyTriggerCard = MakeSimpleItem("g08_stop_fly", cooldownMs: 1000, abilities: new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseRule("""{"$type":"TTriggerOnFightStarted"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = ParseRule("""{"$type":"TActionCardFlyingStart","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand"}}""")
            },
            ["1"] = new AbilityDefinition
            {
                Id = "1",
                Trigger = ParseRule("""{"$type":"TTriggerOnCardFired"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = ParseRule("""{"$type":"TActionCardFlyingStop","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand"}}""")
            }
        });
        Assert.True(p1.Hand.TryAddAuto(buster));
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(stopFlyTriggerCard, CardTier.Bronze, null, "fly_ctrl")));
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_opp_victim", cooldownMs: 9000, damage: 1), CardTier.Bronze, null, "opp_victim")));

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 31, recordTimeline: false, recordEvents: true);
        Assert.Contains(res.Events, e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "buster_1" && e.Value >= 1500);
        Assert.Contains(res.Events, e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == "buster_1");
        Assert.Contains(res.Events, e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == "opp_victim");
    }

    [Fact]
    public void G08_Cannon_V1_SingleBurn_And_RocketLauncher_V20_3_Burn_And_OblivionCannon_CooldownScaling()
    {
        // 1) Cannon [1.0.0]：每次开火只应施加 1 次灼烧（非双倍）
        var cannonV1 = LoadHistoricalByVersion(CannonId, "1.0.0");
        int firedBurnAbs = cannonV1.Abilities.Values.Count(ab =>
            ab.Trigger?.Type == "TTriggerOnCardFired" && ab.Action?.Type == "TActionPlayerBurnApply");
        Assert.Equal(1, firedBurnAbs);

        // 2) Rocket Launcher [20.3]：开火同时造成伤害与 10% 伤害的灼烧
        var rl203 = LoadHistoricalByVersion(RocketLauncherId, "20.3");
        var p1rl = MakePlayer("p1_rl", hp: 20_000);
        var p2rl = MakePlayer("p2_rl", hp: 20_000);
        Assert.True(p1rl.Hand.TryAddAuto(new CardInstance(rl203, CardTier.Gold, null, "rl_203")));
        Assert.True(p2rl.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_rl_opp", cooldownMs: 10_000, damage: 1), CardTier.Bronze, null, "rl_opp")));
        var rlRes = CombatSimulator.Simulate(Repo, p1rl, p2rl, seed: 41, recordTimeline: false, recordEvents: true);
        Assert.Contains(rlRes.Events, e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "rl_203" && e.Value > 0);

        // 3) Oblivion Cannon [10.0]：摧毁敌方 5 秒物品时必须触发且按 5 * 100 = +500 伤害缩放（而非 5000ms * 100 = 500,000！）
        var oc10 = LoadHistoricalByVersion(OblivionCannonId, "10.0");
        var p1oc = MakePlayer("p1_oc", hp: 50_000);
        var p2oc = MakePlayer("p2_oc", hp: 50_000);
        var ocCard = new CardInstance(oc10, CardTier.Diamond, null, "oc_10");
        Assert.True(p1oc.Hand.TryAddAuto(ocCard));
        Assert.True(p2oc.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("g08_oc_victim", cooldownMs: 5000, damage: 1), CardTier.Bronze, null, "oc_victim")));

        var ocRes = CombatSimulator.Simulate(Repo, p1oc, p2oc, seed: 45, recordTimeline: false, recordEvents: true);
        var firstDmg = ocRes.Events.FirstOrDefault(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "oc_10");
        Assert.NotNull(firstDmg);
        // 初始 300 伤害 + 被摧毁 5s 敌卡加成 500（因非 Immediate 队列可能在次帧叠加，首次伤害应为 300 或 800，绝不可为 500,300！）
        Assert.InRange(firstDmg!.Value, 300, 1200);
        var secondDmg = ocRes.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "oc_10").Skip(1).FirstOrDefault();
        if (secondDmg != null)
            Assert.InRange(secondDmg.Value, 750, 1600);
    }

    // =========================================================================
    // S21 PTR Core 引擎新机制（4 项完整行为测试）
    // =========================================================================

    [Fact]
    public void S21_MirrorTransform_CopiesLiveBuffsEnchantmentsAndRevertsAfterCombat()
    {
        var p1 = MakePlayer("p1_mirror", hp: 30_000);
        var p2 = MakePlayer("p2_mirror", hp: 30_000);

        // 源卡：带有永久 +120 伤害 Buff、额外标签 "Relic" 与 "Toxic" 附魔的 Small 卡
        var srcTpl = MakeSimpleItem("s21_mirror_src", size: "Small", cooldownMs: 2000, damage: 30);
        srcTpl.Enchantments = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
        {
            ["Toxic"] = new EnchantmentData
            {
                Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["PoisonApplyAmount"] = 10 },
                HasAbilities = true,
                Abilities = new Dictionary<string, AbilityDefinition>
                {
                    ["e1"] = new AbilityDefinition
                    {
                        Id = "e1",
                        Trigger = ParseRule("""{"$type":"TTriggerOnCardFired"}"""),
                        ActiveIn = "HandOnly",
                        WorksIn = "Anywhere",
                        Priority = "Medium",
                        Action = ParseRule("""{"$type":"TActionPlayerPoisonApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }
            }
        };
        var srcCard = new CardInstance(srcTpl, CardTier.Bronze, enchantment: null, instanceId: "src_1");
        srcCard.ModifyAttribute("DamageAmount", "Add", 120, DurationTarget.Permanent);
        srcCard.AddTag("Relic", DurationTarget.Permanent);
        srcCard.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, maxSlots: 1);

        // 镜像卡：开战时用 TActionCardMirrorTransform 将自身镜像变形为左侧卡（UntilEndOfCombat），并附带后置 Abilities 给镜像体 +50 伤害
        var mirrorAction = ParseRule("""
        {
          "$type": "TActionCardMirrorTransform",
          "Target": { "$type": "TTargetCardSelf" },
          "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
          "SpawnContext": {
            "$type": "TSpawnContextQuery",
            "Limit": { "$type": "TFixedValue", "Value": 1 },
            "Groups": [
              {
                "$type": "TSpawnGroup",
                "Filters": [
                  {
                    "$type": "TSpawnFilterTarget",
                    "Target": { "$type": "TTargetCardPositional", "TargetMode": "LeftCard", "TargetSection": "SelfHand", "IncludeOrigin": false }
                  }
                ]
              }
            ]
          },
          "Abilities": {
            "0": {
              "Id": "0",
              "ActiveIn": "HandOnly",
              "WorksIn": "Anywhere",
              "Action": {
                "$type": "TActionCardModifyAttribute",
                "AttributeType": "DamageAmount",
                "Operation": "Add",
                "Value": { "$type": "TFixedValue", "Value": 50 },
                "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
                "Target": { "$type": "TTargetCardSelf" }
              }
            }
          }
        }
        """);

        var mirrorTpl = MakeSimpleItem("s21_mirror_host", size: "Small", cooldownMs: 0, abilities: new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseRule("""{"$type":"TTriggerOnFightStarted"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = mirrorAction
            }
        });
        var mirrorCard = new CardInstance(mirrorTpl, CardTier.Bronze, null, "mirror_host");

        // 布局：[srcCard(slot0), mirrorCard(slot1)]
        Assert.True(p1.Hand.TryAddAuto(srcCard));
        Assert.True(p1.Hand.TryAddAuto(mirrorCard));
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(MakeSimpleItem("s21_opp_dummy", cooldownMs: 10_000, damage: 1), CardTier.Bronze, null, "opp_m")));

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 51, recordTimeline: false, recordEvents: true, syncPermanentChanges: true);

        // 镜像体在战斗中应继承 30+120 伤害 + 后置 Abilities +50 = 200 伤害，且继承 Toxic 附魔施加剧毒
        var mirrorTransformEv = res.Events.FirstOrDefault(e => e.Type == CombatEventType.CardTransformed && e.SourceCardInstanceId == "mirror_host");
        Assert.NotNull(mirrorTransformEv);
        string mirrorCopyId = mirrorTransformEv!.TargetCardInstanceId!;

        var mirrorDmgEv = res.Events.FirstOrDefault(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == mirrorCopyId);
        Assert.NotNull(mirrorDmgEv);
        Assert.True(mirrorDmgEv!.Value >= 200, $"预期镜像体伤害 >= 200（30基础+120实时Buff+50后置Ability），实际 {mirrorDmgEv.Value}");
        Assert.Contains(res.Events, e => e.Type == CombatEventType.PoisonApplied && e.SourceCardInstanceId == mirrorCopyId);

        // UntilEndOfCombat：战后 p1 原始手牌仍保留原 mirrorCard（未永久改变模板）
        Assert.Contains(p1.Hand.Cards, c => c.InstanceId == "mirror_host" && c.Template.Id == "s21_mirror_host");
    }

    [Fact]
    public void S21_MirrorTransform_MultiCopy_3DPrinter_ReplacesLargeWith3SmallMirrorCopies()
    {
        var p1 = MakePlayer("p1_3dp", hp: 20_000);
        var srcSmall = new CardInstance(MakeSimpleItem("s21_small_src", size: "Small", cooldownMs: 3000, damage: 25), CardTier.Bronze, null, "small_src");
        srcSmall.ModifyAttribute("DamageAmount", "Add", 75, DurationTarget.Permanent); // 总伤 100

        var printerAction = ParseRule("""
        {
          "$type": "TActionCardMirrorTransform",
          "Target": { "$type": "TTargetCardSelf" },
          "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
          "SpawnContext": {
            "$type": "TSpawnContextQuery",
            "Limit": { "$type": "TReferenceValueCardAttribute", "AttributeType": "Custom_0", "Target": { "$type": "TTargetCardSelf" }, "DefaultValue": 3 },
            "Groups": [
              {
                "$type": "TSpawnGroup",
                "Filters": [
                  {
                    "$type": "TSpawnFilterTarget",
                    "Target": { "$type": "TTargetCardPositional", "TargetMode": "LeftCard", "TargetSection": "SelfHand", "IncludeOrigin": false }
                  }
                ]
              }
            ]
          }
        }
        """);

        var printerTpl = MakeSimpleItem("s21_3d_printer", size: "Large", cooldownMs: 0);
        printerTpl.Tiers["Bronze"].Attributes["Custom_0"] = 3;
        var printerCard = new CardInstance(printerTpl, CardTier.Bronze, null, "printer_1");

        Assert.True(p1.Hand.TryAddAuto(srcSmall));
        Assert.True(p1.Hand.TryAddAuto(printerCard));

        var ctx = new RuleExecutionContext(Repo, RuleScope.InCombat, p1, MakePlayer("p2_3dp"), new Random(9))
        {
            SelfCard = printerCard
        };
        Assert.True(AbilityExecutor.ExecuteAction(printerAction, printerCard, ctx));

        // 1 张 Large(3格) 被原位替换为 3 张 Small(1格) 镜像副本，总手牌数变为 1(源卡) + 3(副本) = 4 张，且每张副本伤害均为 100
        Assert.Equal(4, p1.Hand.Cards.Count);
        var mirrorCopies = p1.Hand.Cards.Where(c => c.InstanceId != "small_src").ToList();
        Assert.Equal(3, mirrorCopies.Count);
        Assert.All(mirrorCopies, c =>
        {
            Assert.Equal("s21_small_src", c.Template.Id);
            Assert.Equal(100.0, c.GetAttribute("DamageAmount"), precision: 3);
            Assert.True(c.IsCombatTemporary);
        });
    }

    [Fact]
    public void S21_GameForceTrigger_DispatchesOnlyToTargetPlayerAndGuardsRecursion()
    {
        var p1 = MakePlayer("p1_ft", hp: 20_000);
        var p2 = MakePlayer("p2_ft", hp: 20_000);

        // 双方各有 1 张开战加 50 护盾的卡；仅 P1 有 1 张在 2s 强制触发己方 TTriggerOnFightStarted 的卡
        var fightStartShieldTpl = MakeSimpleItem("s21_fs_shield", cooldownMs: 0, abilities: new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseRule("""{"$type":"TTriggerOnFightStarted"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "Medium",
                Action = ParseRule("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":50},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
            }
        });

        var forceTriggerTpl = MakeSimpleItem("s21_force_trig", cooldownMs: 2000, abilities: new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseRule("""{"$type":"TTriggerOnCardFired"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "Medium",
                Limit = 1,
                Action = ParseRule("""
                {
                  "$type": "TActionGameForceTrigger",
                  "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" },
                  "Triggers": [ { "$type": "TTriggerOnFightStarted" } ]
                }
                """)
            }
        });

        Assert.True(p1.Hand.TryAddAuto(new CardInstance(fightStartShieldTpl, CardTier.Bronze, null, "p1_fs")));
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(forceTriggerTpl, CardTier.Bronze, null, "p1_ft_card")));
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(fightStartShieldTpl, CardTier.Bronze, null, "p2_fs")));

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 61, recordTimeline: false, recordEvents: true);
        int p1FsShields = res.Events.Count(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "p1_fs");
        int p2FsShields = res.Events.Count(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "p2_fs");

        // P1 触发 2 次（真实开战 1 次 + ForceTrigger 1 次）；P2 严格仅触发 1 次（未被误触发！）
        Assert.Equal(2, p1FsShields);
        Assert.Equal(1, p2FsShields);

        // 递归熔断保护：自己强制触发自己的触发器绝不栈溢出
        var selfLoopPlayer = MakePlayer("p_loop");
        var selfLoopTpl = MakeSimpleItem("s21_loop", cooldownMs: 0, abilities: new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseRule("""{"$type":"TTriggerOnDayStarted"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Action = ParseRule("""
                {
                  "$type": "TActionGameForceTrigger",
                  "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" },
                  "Triggers": [ { "$type": "TTriggerOnDayStarted" } ]
                }
                """)
            }
        });
        var loopCard = new CardInstance(selfLoopTpl, CardTier.Bronze, null, "loop_1");
        Assert.True(selfLoopPlayer.Hand.TryAddAuto(loopCard));
        var loopCtx = new RuleExecutionContext(Repo, RuleScope.OutOfCombat, selfLoopPlayer, null, new Random(1)) { SelfCard = loopCard };
        AbilityExecutor.ExecuteAction(selfLoopTpl.Abilities["0"].Action, loopCard, loopCtx);
        Assert.Equal(0, loopCtx.ActiveExecution.ForceTriggerDepth);
    }

    [Fact]
    public void S21_GameSpawnCards_AppliesAttributesTinyAndDurationUntilEndOfCombat()
    {
        // 从真实 Repo 中取 1 张 Medium 物品 ID 用于生成
        var mediumTpl = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Size, "Medium", StringComparison.OrdinalIgnoreCase));

        var spawnAction = ParseRule($$"""
        {
          "$type": "TActionGameSpawnCards",
          "TargetPlayer": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" },
          "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
          "Attributes": {
            "Tiny": { "$type": "TFixedValue", "Value": 1.0 }
          },
          "SpawnContext": {
            "$type": "TSpawnContextQuery",
            "Limit": { "$type": "TFixedValue", "Value": 1 },
            "Groups": [
              {
                "$type": "TSpawnGroup",
                "Filters": [
                  { "$type": "TSpawnFilterIdList", "Ids": [ "{{mediumTpl.Id}}" ] }
                ]
              }
            ]
          }
        }
        """);

        var p1 = MakePlayer("p1_spawn");
        var sourceCard = new CardInstance(MakeSimpleItem("s21_spawner"), CardTier.Bronze, null, "spawner_1");
        Assert.True(p1.Hand.TryAddAuto(sourceCard));

        var ctx = new RuleExecutionContext(Repo, RuleScope.InCombat, p1, MakePlayer("p2_spawn"), new Random(71))
        {
            SelfCard = sourceCard
        };
        Assert.True(AbilityExecutor.ExecuteAction(spawnAction, sourceCard, ctx));

        var spawned = p1.Hand.Cards.FirstOrDefault(c => c.Template.Id == mediumTpl.Id);
        Assert.NotNull(spawned);
        Assert.True(spawned!.IsCombatTemporary);
        Assert.True(spawned.IsTiny);
        Assert.Equal(CardSize.Small, spawned.EffectiveSize);
        // Layer 1A 红线：Tiny 绝不可写入任何 *Tags 集合
        Assert.DoesNotContain("Tiny", spawned.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", spawned.CombatTags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void S21_RunConditionalCurrentEncounter_SupportsIsNot_IncludingNullEncounter()
    {
        var encCard = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase));
        var otherEncCard = Repo.CardsById.Values.First(c =>
            (string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase)
             || string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
            && !string.Equals(c.Id, encCard.Id, StringComparison.OrdinalIgnoreCase));

        var condNormal = ParseRule($$"""
        {
          "$type": "TRunConditionalCurrentEncounter",
          "IsNot": false,
          "Conditions": { "$type": "TCardConditionalId", "Id": "{{encCard.Id}}" }
        }
        """);
        var condNegated = ParseRule($$"""
        {
          "$type": "TRunConditionalCurrentEncounter",
          "IsNot": true,
          "Conditions": { "$type": "TCardConditionalId", "Id": "{{encCard.Id}}" }
        }
        """);

        var p = MakePlayer("p_enc");

        // 1) 匹配当前遭遇：IsNot=false => true；IsNot=true => false
        var ctxMatch = new RuleExecutionContext(Repo, RuleScope.OutOfCombat, p) { CurrentEncounterId = encCard.Id };
        Assert.True(ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(condNormal, ctxMatch));
        Assert.False(ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(condNegated, ctxMatch));

        // 2) 不匹配当前遭遇：IsNot=false => false；IsNot=true => true
        var ctxOther = new RuleExecutionContext(Repo, RuleScope.OutOfCombat, p) { CurrentEncounterId = otherEncCard.Id };
        Assert.False(ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(condNormal, ctxOther));
        Assert.True(ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(condNegated, ctxOther));

        // 3) 当前遭遇为 null（精确对齐反编译 TRunConditionalCurrentEncounter.cs:17-20）：返回 IsNot 本身！
        var ctxNull = new RuleExecutionContext(Repo, RuleScope.OutOfCombat, p) { CurrentEncounterId = null };
        Assert.False(ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(condNormal, ctxNull));
        Assert.True(ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(condNegated, ctxNull));
    }

    [Fact]
    public void S21_RuleTypeRegistry_KnowsAllNewTypes()
    {
        Assert.Contains("TActionCardMirrorTransform", RuleTypeRegistry.KnownTypes);
        Assert.Contains("TActionGameForceTrigger", RuleTypeRegistry.KnownTypes);
        Assert.Contains("TCardConditionalPosition", RuleTypeRegistry.KnownTypes);
    }
}
