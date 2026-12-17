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
/// v17.7 Core 机制与历史卡定向行为回归测试：
/// 1. 椰子流星索（Coconut Bolas）通过 PercentCooldownReduction / FlatCooldownReduction / 限时修饰过期降至 1.0s 时，
///    正确联动派发派生属性 CooldownMax(Loss) 的 TTriggerOnCardAttributeChanged 并自毁；
/// 2. 老版雪灵（Snow Wisp）4 个历史版本及同类冻结/减速/加速/充能历史卡均绑定 {attr.*Amount} 占位符且保留目标数量数字；
/// 3. 模式配置新增 MirrorLootEnabled（夺舍镜像，默认 false）与 AllEnchantedMaxSlots（万物附魔槽上限 1..5，默认 2）
///    的序列化往返、归一化钳制、预设偏离判定与 100% 向后兼容契约。
/// </summary>
public sealed class V177CoreMechanismTests
{
    private const string CoconutBolasTemplateId = "933b4fd4-8dba-406e-b34d-7efd6e2edb35";
    private const string SnowWispTemplateId = "fb56565d-1635-4199-84b1-8ccb4d97bb85";
    private const string FrozenSecretsTemplateId = "1252064a-3bf4-478e-9326-946677ecc8b3";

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

    private static PlayerState MakePlayer(string id, int hp = 20_000, string hero = HeroNames.Vanessa)
        => new(id, id, hero, hp, 20, 10, 10);

    // =========================================================================
    // 1. 椰子流星索（Coconut Bolas）冷却降至 1.0s 触发派生 CooldownMax(Loss) 自毁
    // =========================================================================

    [Fact]
    public void CoconutBolas_PercentCooldownReduction_Reaches1s_SelfDestroysOn7thFire()
    {
        var bolasTpl = Repo.GetCard(CoconutBolasTemplateId);
        Assert.NotNull(bolasTpl);

        var p1 = MakePlayer("p1_bolas", hp: 20_000);
        var p2 = MakePlayer("p2_bolas", hp: 20_000);

        var bolas = new CardInstance(bolasTpl!, CardTier.Diamond, enchantment: null, instanceId: "bolas_1");
        Assert.Equal(3000.0, bolas.GetAttribute("CooldownMax"), precision: 3);
        Assert.True(p1.Hand.TryAddAuto(bolas));

        // 敌方放置无伤害占位卡，确保双方存活至流星索自然完成 7 次开火（约 14.7s < 沙暴 30s）
        var dummyTpl = new CardTemplate
        {
            Id = "v177_dummy_target",
            InternalName = "Dummy Target",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData { Attributes = new Dictionary<string, double> { ["CooldownMax"] = 10000 } }
            }
        };
        Assert.True(p2.Hand.TryAddAuto(new CardInstance(dummyTpl, CardTier.Bronze, null, "dummy_opp")));

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17701, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        var firedEvents = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == bolas.InstanceId)
            .ToList();
        var destroyEvent = res.Events
            .FirstOrDefault(e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == bolas.InstanceId);

        // 3000ms 每次 -10% 冷却：第 6 次后 1200ms，第 7 次后 900ms 钳至 1000ms -> 派生 CooldownMax(Loss) -> 立即自毁，绝不开第 8 枪
        Assert.Equal(7, firedEvents.Count);
        Assert.NotNull(destroyEvent);
        Assert.InRange(destroyEvent!.TimeMs, firedEvents[^1].TimeMs, firedEvents[^1].TimeMs + 250);
    }

    [Fact]
    public void CoconutBolas_TimedCooldownDebuffExpiry_DropsEffectiveCooldownTo1s_SelfDestroys()
    {
        var bolasTpl = Repo.GetCard(CoconutBolasTemplateId);
        Assert.NotNull(bolasTpl);

        var p1 = MakePlayer("p1_bolas_timed", hp: 20_000);
        var p2 = MakePlayer("p2_bolas_timed", hp: 20_000);

        // 永久 70% 减 CD（静态即 1000ms），但开战 t=0 施加限时 500ms 的 -40% 减 CD 使有效冷却抬高至 2100ms（Gain 不应自毁）；
        // 至 t=500ms 限时修饰过期回落 2100 -> 1000ms（Loss），ProcessTimedExpiries 对称补发派生 CooldownMax(Loss) 于首次开火前触发自毁
        var bolas = new CardInstance(bolasTpl!, CardTier.Diamond, enchantment: null, instanceId: "bolas_timed");
        bolas.PermanentAdd["PercentCooldownReduction"] = 70.0;
        Assert.True(p1.Hand.TryAddAuto(bolas));

        var debuffAbility = JsonSerializer.Deserialize<AbilityDefinition>(
            """
            {
              "Id": "0",
              "Trigger": { "$type": "TTriggerOnFightStarted" },
              "ActiveIn": "HandOnly",
              "WorksIn": "Anywhere",
              "Priority": "Immediate",
              "Action": {
                "$type": "TActionCardModifyAttribute",
                "AttributeType": "PercentCooldownReduction",
                "Operation": "Subtract",
                "Value": { "$type": "TFixedValue", "Value": 40.0 },
                "Duration": { "$type": "TCombatDuration", "DurationInMs": 500 },
                "Target": { "$type": "TTargetCardSection", "TargetSection": "SelfHand", "ExcludeSelf": true }
              }
            }
            """,
            GameDatabaseLoader.JsonOptions)!;

        var helperTpl = new CardTemplate
        {
            Id = "v177_timed_cdr_debuff_helper",
            InternalName = "Timed CDR Helper",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData { AbilityIds = new List<string> { "0" } }
            },
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = debuffAbility }
        };
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(helperTpl, CardTier.Bronze, null, "timed_helper")));

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17702, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        var firedEvents = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == bolas.InstanceId)
            .ToList();
        var destroyEvent = res.Events
            .FirstOrDefault(e => e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == bolas.InstanceId);

        Assert.Empty(firedEvents);
        Assert.NotNull(destroyEvent);
        Assert.InRange(destroyEvent!.TimeMs, 500, 750);
    }

    // =========================================================================
    // 2. 老版雪灵（Snow Wisp）与历史卡包冻结/减速/加速/充能占位符动态绑定回归
    // =========================================================================

    [Fact]
    public void SnowWisp_All4HistoricalVersions_BindFreezeAmountPlaceholder_PreservingTargetCount()
    {
        var cat = HistoricalCatalog.Value;
        Assert.True(cat.IsLoaded, "historical_cards.pack 必须可正常加载");

        string[] snowWispStates = ["v59_12.0", "v66_13.0", "v72_14.0", "v89_17.0"];
        foreach (string stateKey in snowWispStates)
        {
            Assert.True(cat.TryBuildPatch(SnowWispTemplateId, stateKey, out var patch) && patch != null,
                $"未能构建雪灵历史态 {stateKey}");

            string zhAll = string.Join("\n", patch!.ActiveTooltipsZh ?? Enumerable.Empty<string>());
            string enAll = string.Join("\n", patch.ActiveTooltipsEn ?? Enumerable.Empty<string>());

            Assert.Contains("{attr.FreezeAmount}", zhAll, StringComparison.Ordinal);
            Assert.Contains("1件物品", zhAll, StringComparison.Ordinal);
            Assert.DoesNotContain("1秒", zhAll, StringComparison.Ordinal);

            Assert.Contains("{attr.FreezeAmount}", enAll, StringComparison.Ordinal);
            Assert.Contains("1 item(s)", enAll, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("1 second", enAll, StringComparison.OrdinalIgnoreCase);
        }

        // 抽验同类多词条/标签定语场景（冻结秘密 v105_19.3：不得被“冻结物品”抢注，精确绑定 ChargeAmount）
        Assert.True(cat.TryBuildPatch(FrozenSecretsTemplateId, "v105_19.3", out var fsPatch) && fsPatch != null);
        string fsZh = string.Join("\n", fsPatch!.PassiveTooltipsZh ?? Enumerable.Empty<string>());
        string fsEn = string.Join("\n", fsPatch.PassiveTooltipsEn ?? Enumerable.Empty<string>());
        Assert.Contains("{attr.ChargeAmount}", fsZh, StringComparison.Ordinal);
        Assert.DoesNotContain("{attr.FreezeAmount}", fsZh, StringComparison.Ordinal);
        Assert.Contains("{attr.ChargeAmount}", fsEn, StringComparison.Ordinal);
        Assert.DoesNotContain("{attr.FreezeAmount}", fsEn, StringComparison.Ordinal);
    }

    // =========================================================================
    // 3. 模式配置新增 MirrorLootEnabled 与 AllEnchantedMaxSlots 零副作用契约
    // =========================================================================

    [Fact]
    public void CustomRunRuleSet_MirrorLootEnabled_SerializationNormalizationAndPresetIsolation()
    {
        // 默认值为 false，完全零副作用（不偏离 PureOfficial，不触发自定义强度隔离）
        var def = new CustomRunRuleSet();
        Assert.False(def.MirrorLootEnabled);
        Assert.False(def.IsCustomPowerModified());
        Assert.False(def.HasCustomPresetModifiers);
        Assert.Equal(EGameModePreset.PureOfficial, def.ResolveEffectivePresetId());
        Assert.Null(GameModeCatalog.ResolveIsolationSkipReason(def));

        // 旧版 JSON 缺省字段反序列化保持 100% 向后兼容默认值
        var fromLegacyJson = JsonSerializer.Deserialize<CustomRunRuleSet>("{}");
        Assert.NotNull(fromLegacyJson);
        Assert.False(fromLegacyJson!.MirrorLootEnabled);
        Assert.Equal(2, fromLegacyJson.AllEnchantedMaxSlots);

        // 开启夺舍镜像并序列化往返 + CloneNormalized 保留 + 与野怪战利品自选可叠加
        var enabled = new CustomRunRuleSet
        {
            MonsterLootChooseOne = true,
            MirrorLootEnabled = true
        };
        string json = JsonSerializer.Serialize(enabled);
        Assert.Contains("\"mirrorLootEnabled\":true", json, StringComparison.Ordinal);
        var roundTripped = JsonSerializer.Deserialize<CustomRunRuleSet>(json)!.CloneNormalized();

        Assert.True(roundTripped.MonsterLootChooseOne);
        Assert.True(roundTripped.MirrorLootEnabled);
        Assert.True(roundTripped.IsCustomPowerModified());
        Assert.True(roundTripped.HasCustomPresetModifiers);
        Assert.True(roundTripped.DeviatesFromPreset(EGameModePreset.PureOfficial));
        Assert.Equal(EGameModePreset.Custom, roundTripped.ResolveEffectivePresetId());
        Assert.Equal("mirror_loot", GameModeCatalog.ResolveIsolationSkipReason(roundTripped));
    }

    [Fact]
    public void CustomRunRuleSet_AllEnchantedMaxSlots_Range1To5_Default2BackwardCompatible()
    {
        var armoryIds = new[] { "hex_p_prismatic_armory" };

        // 1) 未启用万物附魔时，即使调整 AllEnchantedMaxSlots 也必须 0 副作用（维持基础 1 槽 / 海克斯 +1 = 2 槽）
        var noMutator = new CustomRunRuleSet { AllEnchantedMaxSlots = 5 }.CloneNormalized();
        Assert.Equal(5, noMutator.AllEnchantedMaxSlots);
        Assert.Equal(1, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(noMutator, Array.Empty<string>()));
        Assert.Equal(2, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(noMutator, armoryIds));
        Assert.False(noMutator.DeviatesFromPreset(EGameModePreset.PureOfficial));

        // 2) 启用万物附魔且保持默认值 2：100% 兼容既有单测契约（单开 2 槽，叠加棱彩军械库 3 槽）
        var defaultAllEnch = new CustomRunRuleSet
        {
            MutatorIds = new List<string> { MutatorCatalog.AllEnchanted }
        }.CloneNormalized();
        Assert.Equal(2, defaultAllEnch.AllEnchantedMaxSlots);
        Assert.Equal(2, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(defaultAllEnch, Array.Empty<string>()));
        Assert.Equal(3, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(defaultAllEnch, armoryIds));

        // 3) 合法范围 1..5 精确生效，越界输入严格钳制在 [1, 5]；叠加海克斯加槽不被旧上限 3 误截断
        Assert.Equal(1, new CustomRunRuleSet { AllEnchantedMaxSlots = 0 }.CloneNormalized().AllEnchantedMaxSlots);
        Assert.Equal(1, new CustomRunRuleSet { AllEnchantedMaxSlots = -5 }.CloneNormalized().AllEnchantedMaxSlots);
        Assert.Equal(5, new CustomRunRuleSet { AllEnchantedMaxSlots = 99 }.CloneNormalized().AllEnchantedMaxSlots);

        for (int configured = 1; configured <= 5; configured++)
        {
            var rules = new CustomRunRuleSet
            {
                MutatorIds = new List<string> { MutatorCatalog.AllEnchanted },
                AllEnchantedMaxSlots = configured
            };
            string json = JsonSerializer.Serialize(rules);
            Assert.Contains($"\"allEnchantedMaxSlots\":{configured}", json, StringComparison.Ordinal);
            var loaded = JsonSerializer.Deserialize<CustomRunRuleSet>(json)!.CloneNormalized();
            Assert.Equal(configured, loaded.AllEnchantedMaxSlots);
            Assert.Equal(configured, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(loaded, Array.Empty<string>()));
            Assert.Equal(configured + 1, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(loaded, armoryIds));
        }

        // 4) 端到端实测 CardInstance 在 4 槽上限下共存 4 种附魔，第 5 种附魔按 FIFO 挤出最旧附魔
        var fourSlotRules = new CustomRunRuleSet
        {
            MutatorIds = new List<string> { MutatorCatalog.AllEnchanted },
            AllEnchantedMaxSlots = 4
        };
        int maxSlots = HextechAugmentCatalog.ComputeMaxEnchantmentSlots(fourSlotRules, Array.Empty<string>());
        Assert.Equal(4, maxSlots);

        var tpl = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.Enchantments != null
            && new[] { "Fiery", "Toxic", "Shielded", "Restorative", "Obsidian" }.All(e => c.Enchantments.ContainsKey(e)));
        var card = new CardInstance(tpl, CardTier.Gold, enchantment: null, instanceId: "v177_4slot_card");
        foreach (string ench in new[] { "Fiery", "Toxic", "Shielded", "Restorative" })
            card.ApplyEnchantmentWithSlotLimit(ench, DurationTarget.Permanent, preventOverride: false, maxSlots: maxSlots);
        Assert.Equal(4, card.GetAllEnchantments().Count);

        card.ApplyEnchantmentWithSlotLimit("Obsidian", DurationTarget.Permanent, preventOverride: false, maxSlots: maxSlots);
        Assert.Equal(4, card.GetAllEnchantments().Count);
        Assert.True(card.HasEnchantment("Obsidian"));
        Assert.False(card.HasEnchantment("Fiery"));

        // 5) MultiEnchant 仍返回 UnlimitedEnchantmentSlots
        var multiMode = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant };
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(multiMode, null));
    }
}
