using System.Diagnostics;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 17.9 战斗内核、海克斯、历史卡光环与狂怒触发器专项行为回归测试（严格红→绿）：
/// 1. Bug E (BUG-4WL6)：棱彩海克斯「天穹锻炉」（hex_p_sky_forge）发射 CardUpgraded 事件、同步重算新阶属性/光环并派发 TTriggerOnCardUpgraded，且 0.5s 全局冷却窗不吞计数；
/// 2. Bug I：版本乱战「图书馆 [v1.0.0] / [v3.0.0h5]」（含闪耀附魔）正确为非武器物品减 CD，并全历史库横扫清理全部 non-* 矛盾/反转条件；
/// 3. Bug K (BUG-CAHL)：版本乱战白银「巨鹰 [v20.3]」未进怒回血、进怒改为造成伤害、放飞 2 件物品；全历史库 13 处「While you are Enraged」改判 Enraged 而非 Rage；以及 Core 全套 Rage 触发器对齐原版。
/// 4. Bug A：Day 41 150 技能×2 + 10 三附魔物品×2 镜像终战模拟性能回归与零语义漂移守卫。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave179_CombatHextechRageLibraryTests
{
    private readonly ITestOutputHelper _output;

    public Wave179_CombatHextechRageLibraryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private const string LibraryTemplateId = "cc25c553-c676-4b7b-a6a0-509da0512614";
    private const string LifeConduitTemplateId = "7f8e9d2c-1a3b-4c5d-6e7f-8a9b0c1d2e3f";
    private const string KatanaTemplateId = "54f957f2-9522-486b-a7c6-bb234f74846c";
    private const string GreatEagleTemplateId = "e69fe274-6cdf-484e-887c-cc431ad999d8";
    private const string GiantSlingTemplateId = "d458042a-bbfa-4ac9-86cf-5a709ac814ae";
    private const string InspiredRageTemplateId = "0beccea0-bb9b-444b-b063-bf6aeadaddc8";
    private const string QuickFixTemplateId = "63c3c74e-8a01-44cf-a629-2b12aa842264";

    private static readonly Lazy<HistoricalCardCatalog> HistoricalCatalog = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "dist", "data");
            if (File.Exists(Path.Combine(candidate, "historical_cards.pack")))
                return HistoricalCardCatalog.LoadDefault(candidate);
            dir = dir.Parent;
        }
        return HistoricalCardCatalog.LoadDefault(Path.Combine("dist", "data"));
    });

    private static CardTemplate LoadHistoricalTemplate(string templateId, string stateKey)
    {
        var cat = HistoricalCatalog.Value;
        Assert.True(cat.IsLoaded, "historical_cards.pack 必须已加载");
        var baseTpl = Repo.GetCard(templateId);
        Assert.NotNull(baseTpl);
        bool ok = cat.TryBuildPatch(templateId, stateKey, out var patch);
        if ((!ok || patch == null) && string.Equals(stateKey, "v114_20.3", StringComparison.OrdinalIgnoreCase))
        {
            // S21 本地基线已包含 20.3 重做版，v114_20.3 已归入 current，直接返回 S21 当前模板验证机制
            return baseTpl!;
        }
        Assert.True(ok && patch != null, $"未能加载历史卡补丁: {templateId} / {stateKey}");
        return patch!.ApplyToTemplate(baseTpl!, HistoricalCardCatalog.SyntheticModId);
    }

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static PlayerState MakePlayer(string id, int hp = 20_000, string hero = "Vanessa")
        => new(id, id, hero, hp, 20, 10, 10);

    private static CombatModifiers MakeHextechMods(IEnumerable<string>? p1Hex = null, IEnumerable<string>? p2Hex = null)
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        return CombatModifiers.FromRulesAndDay(
            rules,
            day: 7,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: null,
            customMutators: null,
            activeHextechIds: p1Hex?.ToList(),
            p2HextechIds: p2Hex?.ToList());
    }

    private static CardInstance AddHextechVirtualSkill(PlayerState player, string hexId)
    {
        var tpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(hexId);
        Assert.NotNull(tpl);
        var inst = new CardInstance(tpl!, CardTier.Gold, null, $"skill_{hexId}_{player.Skills.Count}");
        player.Skills.Add(inst);
        return inst;
    }

    private static CardInstance MakeTieredWeapon(
        string id,
        int cooldownMs,
        double bronzeDmg,
        double silverDmg,
        double goldDmg,
        double diamondDmg,
        int ammoMax = 0,
        string? instanceId = null,
        Dictionary<string, AbilityDefinition>? extraAbilities = null,
        Dictionary<string, AuraDefinition>? silverPlusAuras = null)
    {
        var abilities = new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "Medium",
                Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
            }
        };
        var abIds = new List<string> { "0" };
        if (extraAbilities != null)
        {
            foreach (var (k, v) in extraAbilities)
            {
                abilities[k] = v;
                abIds.Add(k);
            }
        }

        var auras = silverPlusAuras ?? new Dictionary<string, AuraDefinition>();
        var silverAuraIds = auras.Keys.ToList();

        Dictionary<string, double> MakeAttrs(double dmg)
        {
            var d = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["CooldownMax"] = cooldownMs,
                ["Multicast"] = 1,
                ["DamageAmount"] = dmg,
                ["BuyPrice"] = 4,
                ["SellPrice"] = 2
            };
            if (ammoMax > 0) d["AmmoMax"] = ammoMax;
            return d;
        }

        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Weapon" },
            HiddenTags = new List<string> { "Damage" },
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData { Attributes = MakeAttrs(bronzeDmg), AbilityIds = new List<string>(abIds), AuraIds = new List<string>() },
                ["Silver"] = new TierData { Attributes = MakeAttrs(silverDmg), AbilityIds = new List<string>(abIds), AuraIds = new List<string>(silverAuraIds) },
                ["Gold"] = new TierData { Attributes = MakeAttrs(goldDmg), AbilityIds = new List<string>(abIds), AuraIds = new List<string>(silverAuraIds) },
                ["Diamond"] = new TierData { Attributes = MakeAttrs(diamondDmg), AbilityIds = new List<string>(abIds), AuraIds = new List<string>(silverAuraIds) },
            },
            Abilities = abilities,
            Auras = auras,
            Enchantments = new Dictionary<string, EnchantmentData>()
        };
        return new CardInstance(tpl, CardTier.Bronze, null, instanceId ?? $"inst_{id}");
    }

    // =========================================================================
    // 1. Bug E (BUG-4WL6)：天穹锻炉（hex_p_sky_forge）战斗中临时升阶事件、属性/光环同步与防吞计数
    // =========================================================================

    [Fact]
    public void BugE_SkyForge_EmitsCardUpgradedEvents_RecalculatesTierAttributesAndAuras_AndDispatchesUpgradedTrigger()
    {
        var p1 = MakePlayer("p1_skyforge", hp: 20_000);
        var p2 = MakePlayer("p2_skyforge", hp: 50_000);

        var skyForgeSkill = AddHextechVirtualSkill(p1, "hex_p_sky_forge");

        // 单件青铜快速武器（1.0s CD），阶数伤害：铜 10 -> 银 25 -> 金 60 -> 钻 120；
        // 且达到白银阶后解锁额外自身光环 +100 DamageAmount，检验升阶后新阶光环立即重算生效。
        var silverAura = new Dictionary<string, AuraDefinition>
        {
            ["a1"] = new AuraDefinition
            {
                Id = "a1",
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Action = ParseNode("""
                {
                  "$type": "TAuraActionCardModifyAttribute",
                  "AttributeType": "DamageAmount",
                  "Operation": "Add",
                  "Value": {"$type": "TFixedValue", "Value": 100.0},
                  "Target": {"$type": "TTargetCardSelf"}
                }
                """)
            }
        };

        var weapon = MakeTieredWeapon(
            "test_skyforge_blade",
            cooldownMs: 1000,
            bronzeDmg: 10,
            silverDmg: 25,
            goldDmg: 60,
            diamondDmg: 120,
            instanceId: "sf_blade",
            silverPlusAuras: silverAura);
        Assert.True(p1.Hand.TryAddAuto(weapon));

        // 挂载一个监听 TTriggerOnCardUpgraded 的被动道具（无 CD，不参与主动物品触发计数，只验升阶事件派发）
        var listenerTpl = new CardTemplate
        {
            Id = "test_upgrade_listener",
            InternalName = "UpgradeListener",
            Type = "Item",
            Size = "Small",
            StartingTier = "Diamond",
            Tags = new List<string> { "Relic" },
            Tiers = new Dictionary<string, TierData>
            {
                ["Diamond"] = new TierData
                {
                    Attributes = new Dictionary<string, double> { ["ShieldApplyAmount"] = 30 },
                    AbilityIds = new List<string> { "0" }
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = ParseNode("""
                    {
                      "$type": "TTriggerOnCardUpgraded",
                      "Subject": {"$type": "TTargetCardSection", "TargetSection": "SelfHand", "ExcludeSelf": false}
                    }
                    """),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""
                    {
                      "$type": "TActionPlayerShieldApply",
                      "Target": {"$type": "TTargetPlayerRelative", "TargetMode": "Self"}
                    }
                    """)
                }
            },
            Auras = new Dictionary<string, AuraDefinition>(),
            Enchantments = new Dictionary<string, EnchantmentData>()
        };
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(listenerTpl, CardTier.Diamond, null, "sf_listener")));

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17901, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: ["hex_p_sky_forge"]));

        // 1. 必须真实发出 3 次 CardUpgraded 战斗事件（铜->银->金->钻），客户端据此渲染升阶动画与边框！
        var upgradeEvents = res.Events
            .Where(e => e.Type == CombatEventType.CardUpgraded && e.TargetCardInstanceId == "sf_blade")
            .OrderBy(e => e.TimeMs)
            .ToList();
        Assert.Equal(3, upgradeEvents.Count);
        Assert.Equal("Silver", upgradeEvents[0].Detail);
        Assert.Equal("Gold", upgradeEvents[1].Detail);
        Assert.Equal("Diamond", upgradeEvents[2].Detail);
        Assert.All(upgradeEvents, e =>
        {
            Assert.Equal("TActionCardUpgrade", e.ActionType);
            Assert.Equal(skyForgeSkill.InstanceId, e.SourceCardInstanceId);
            Assert.True(e.IsSkillSource);
        });

        // 2. 升阶后基础属性（25/60/120）与白银阶解锁的光环（+100 伤害）必须即时重算生效（钻石时 120 + 100 = 220）
        var lastBladeFrame = res.Timeline
            .SelectMany(t => t.Cards)
            .Where(c => c.InstanceId == "sf_blade")
            .LastOrDefault();
        Assert.NotNull(lastBladeFrame);
        Assert.True(lastBladeFrame!.DamageAmount >= 220, $"升至钻石后应生效 120 基础 + 100 银阶解锁光环 = 220，实际={lastBladeFrame.DamageAmount}");

        // 3. TTriggerOnCardUpgraded 监听器必须响应 3 次（每次 +30 护盾）
        int listenerShieldEvents = res.Events.Count(e =>
            e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "sf_listener");
        Assert.Equal(3, listenerShieldEvents);

        // 4. 临时升阶不得污染战外原卡品阶
        Assert.Equal(CardTier.Bronze, weapon.Tier);
    }

    [Fact]
    public void BugE_SkyForge_DoesNotSwallowTriggerCount_DuringHalfSecondCooldownWindow()
    {
        var p1 = MakePlayer("p1_skyforge_burst", hp: 20_000);
        var p2 = MakePlayer("p2_skyforge_burst", hp: 50_000);
        AddHextechVirtualSkill(p1, "hex_p_sky_forge");

        // 5 件 2000ms CD（1 弹药）在 t=2000ms 同帧齐射 -> 累计 5 次触发 -> 第 1 次升阶（冷却至 t=2500ms）
        for (int i = 0; i < 5; i++)
        {
            Assert.True(p1.Hand.TryAddAuto(MakeTieredWeapon(
                $"sf_wave1_{i}", cooldownMs: 2000, bronzeDmg: 5, silverDmg: 10, goldDmg: 20, diamondDmg: 40,
                ammoMax: 1, instanceId: $"sf_w1_{i}")));
        }
        // 4 件 2200ms CD（1 弹药）+ 1 件 2200ms CD（2 弹药）：
        // 在 t=2200ms（仍在 [2000, 2500) 冷却窗内！）累计到第 10 次触发；随后第 11 次触发在 t=4400ms（冷却窗已过）。
        // 旧实现 `% 5 == 0 && timeMs >= nextMs` 会永久吞掉第 10 次触发导致全场仅升 1 阶；
        // 修复后必须保留蓄能并在 t=4400ms 正常完成第 2 次升阶！
        for (int i = 0; i < 4; i++)
        {
            Assert.True(p1.Hand.TryAddAuto(MakeTieredWeapon(
                $"sf_wave2_{i}", cooldownMs: 2200, bronzeDmg: 5, silverDmg: 10, goldDmg: 20, diamondDmg: 40,
                ammoMax: 1, instanceId: $"sf_w2_{i}")));
        }
        Assert.True(p1.Hand.TryAddAuto(MakeTieredWeapon(
            "sf_wave2_extra", cooldownMs: 2200, bronzeDmg: 5, silverDmg: 10, goldDmg: 20, diamondDmg: 40,
            ammoMax: 2, instanceId: "sf_w2_extra")));

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17902, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: ["hex_p_sky_forge"]));

        var upgradeEvents = res.Events
            .Where(e => e.Type == CombatEventType.CardUpgraded)
            .OrderBy(e => e.TimeMs)
            .ToList();
        Assert.Equal(2, upgradeEvents.Count);
        Assert.True(upgradeEvents[1].TimeMs - upgradeEvents[0].TimeMs >= 500, "两次升阶之间仍须遵守 0.5s 全局冷却");
    }

    // =========================================================================
    // 2. Bug I：版本乱战「图书馆 [v1.0.0] / [v3.0.0h5]」减 CD + 全历史库 non-* 矛盾/反转横扫
    // =========================================================================

    [Fact]
    public void BugI_HistoricalLibrary_V100_AndV300h5_ReduceNonWeaponCooldown_AndShinyAddsExtraSecond()
    {
        var libV100Tpl = LoadHistoricalTemplate(LibraryTemplateId, "v5_1.0.0");
        var libV300h5Tpl = LoadHistoricalTemplate(LibraryTemplateId, "v21_3.0.0h5");
        var lifeConduitTpl = Repo.GetCard(LifeConduitTemplateId);
        var katanaTpl = Repo.GetCard(KatanaTemplateId);
        Assert.NotNull(lifeConduitTpl);
        Assert.NotNull(katanaTpl);

        // A. 钻石图书馆 [v1.0.0]（无附魔）：己方非武器（生命导体 5.0s）减 2.0s -> 3.0s；武器（太刀 2.0s）加 2.0s -> 4.0s
        var p1 = MakePlayer("p1_lib_v100", hp: 1000, hero: "Mak");
        var lib = new CardInstance(libV100Tpl, CardTier.Diamond, null, "lib_v100");
        var conduit = new CardInstance(lifeConduitTpl!, CardTier.Gold, null, "life_conduit");
        var katana = new CardInstance(katanaTpl!, CardTier.Gold, null, "katana");
        Assert.True(p1.Hand.TryAddAuto(lib));
        Assert.True(p1.Hand.TryAddAuto(conduit));
        Assert.True(p1.Hand.TryAddAuto(katana));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 5, 1, Repo);
        Assert.Equal(3000.0, conduit.GetAttribute("CooldownMax"), precision: 1);
        Assert.Equal(4000.0, katana.GetAttribute("CooldownMax"), precision: 1);

        // 进战 Frame 0 同样必须生效 3000ms / 4000ms
        var p2 = MakePlayer("p2_lib_v100", hp: 2000);
        var sim = CombatSimulator.Simulate(Repo, p1, p2, seed: 17903, recordTimeline: true, recordEvents: false, syncPermanentChanges: false);
        var f0Conduit = sim.Timeline[0].Cards.First(c => c.InstanceId == "life_conduit");
        var f0Katana = sim.Timeline[0].Cards.First(c => c.InstanceId == "katana");
        Assert.Equal(3000, f0Conduit.CooldownMaxMs);
        Assert.Equal(4000, f0Katana.CooldownMaxMs);

        // B. 闪耀钻石图书馆 [v1.0.0]（与玩家群截图一致，+1s 延长和缩短）：非武器 5.0s - 3.0s = 2.0s；武器 2.0s + 3.0s = 5.0s
        var p1Shiny = MakePlayer("p1_lib_shiny", hp: 1000, hero: "Mak");
        var libShiny = new CardInstance(libV100Tpl, CardTier.Diamond, "Shiny", "lib_v100_shiny");
        var conduitShiny = new CardInstance(lifeConduitTpl!, CardTier.Gold, null, "life_conduit_shiny");
        var katanaShiny = new CardInstance(katanaTpl!, CardTier.Gold, null, "katana_shiny");
        Assert.True(p1Shiny.Hand.TryAddAuto(libShiny));
        Assert.True(p1Shiny.Hand.TryAddAuto(conduitShiny));
        Assert.True(p1Shiny.Hand.TryAddAuto(katanaShiny));

        AuraEngine.RecalculateAuras(p1Shiny, null, RuleScope.OutOfCombat, 5, 1, Repo);
        Assert.Equal(2000.0, conduitShiny.GetAttribute("CooldownMax"), precision: 1);
        Assert.Equal(5000.0, katanaShiny.GetAttribute("CooldownMax"), precision: 1);

        // C. 图书馆 [v3.0.0h5] 同样不能被矛盾条件阻塞（黄金阶非武器 -1.0s -> 4.0s）
        var p1V3 = MakePlayer("p1_lib_v300h5", hp: 1000, hero: "Mak");
        Assert.True(p1V3.Hand.TryAddAuto(new CardInstance(libV300h5Tpl, CardTier.Gold, null, "lib_v300h5")));
        var conduitV3 = new CardInstance(lifeConduitTpl!, CardTier.Gold, null, "life_conduit_v3");
        Assert.True(p1V3.Hand.TryAddAuto(conduitV3));
        AuraEngine.RecalculateAuras(p1V3, null, RuleScope.OutOfCombat, 5, 1, Repo);
        Assert.Equal(4000.0, conduitV3.GetAttribute("CooldownMax"), precision: 1);
    }

    [Fact]
    public void BugI_AllPlayableHistoricalStates_ZeroContradictoryConditions_AndNonTagSemanticsVerified()
    {
        var cat = HistoricalCatalog.Value;
        Assert.True(cat.IsLoaded, "historical_cards.pack 必须已加载");

        var contradictions = new List<string>();
        void InspectNode(RuleNode? node, string label)
        {
            if (node == null) return;
            if (string.Equals(node.Type, "TCardConditionalAnd", StringComparison.Ordinal))
            {
                var tagPos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var tagNeg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sub in node.GetConditionList(GameDatabaseLoader.JsonOptions))
                {
                    if (string.Equals(sub.Type, "TCardConditionalTag", StringComparison.Ordinal) && sub.Tags != null)
                    {
                        if (string.Equals(sub.Operator, "None", StringComparison.OrdinalIgnoreCase))
                            foreach (var t in sub.Tags) tagNeg.Add(t);
                        else
                            foreach (var t in sub.Tags) tagPos.Add(t);
                    }
                }
                tagPos.IntersectWith(tagNeg);
                if (tagPos.Count > 0)
                    contradictions.Add($"{label}: Tag contradiction [{string.Join(",", tagPos)}]");
            }

            InspectNode(node.GetSingleCondition(GameDatabaseLoader.JsonOptions), label);
            foreach (var sub in node.GetConditionList(GameDatabaseLoader.JsonOptions))
                InspectNode(sub, label);
            InspectNode(node.Target, label);
            InspectNode(node.Subject, label);
            InspectNode(node.Source, label);
            if (node.Actions != null)
                foreach (var a in node.Actions) InspectNode(a, label);
            if (node.Triggers != null)
                foreach (var tr in node.Triggers) InspectNode(tr, label);
        }

        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev == null || rev.IsCurrent || !rev.IsPlayable) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null) continue;

                if (patch.AurasOverride != null)
                    foreach (var (ak, au) in patch.AurasOverride)
                        InspectNode(au?.Action, $"{entry.TitleEn} [{rev.VersionTag}] au.{ak}");
                if (patch.AbilitiesOverride != null)
                    foreach (var (ak, ab) in patch.AbilitiesOverride)
                    {
                        InspectNode(ab?.Trigger, $"{entry.TitleEn} [{rev.VersionTag}] ab.{ak}.Trigger");
                        InspectNode(ab?.Action, $"{entry.TitleEn} [{rev.VersionTag}] ab.{ak}.Action");
                    }
            }
        }

        Assert.True(contradictions.Count == 0, $"全历史库仍存在矛盾 AND 条件({contradictions.Count}):\n" + string.Join("\n", contradictions.Take(20)));

        // 代表性行为验收：Quick Fix [v1.0.0]（非武器 >10s CD 减 1s/2s）
        var quickFixTpl = LoadHistoricalTemplate(QuickFixTemplateId, "v5_1.0.0");
        var p1 = MakePlayer("p1_quickfix", hp: 2000);
        p1.Skills.Add(new CardInstance(quickFixTpl, CardTier.Gold, null, "quickfix_v100"));
        var slowRelic = MakeTieredWeapon("slow_relic_12s", 12000, 10, 20, 30, 40, instanceId: "slow_relic");
        slowRelic.Template.Tags.Clear();
        slowRelic.Template.Tags.Add("Relic");
        slowRelic.RebuildTierAndEnchantmentData();
        var slowWeapon = MakeTieredWeapon("slow_weapon_12s", 12000, 10, 20, 30, 40, instanceId: "slow_weapon");
        Assert.True(p1.Hand.TryAddAuto(slowRelic));
        Assert.True(p1.Hand.TryAddAuto(slowWeapon));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 5, 1, Repo);
        Assert.True(slowRelic.GetAttribute("CooldownMax") < 12000.0, $"Quick Fix [v1.0.0] 应缩短非武器长 CD 物品冷却，实际={slowRelic.GetAttribute("CooldownMax")}");
        Assert.Equal(12000.0, slowWeapon.GetAttribute("CooldownMax"), precision: 1);
    }

    // =========================================================================
    // 3. Bug K (BUG-CAHL)：巨鹰 [v20.3] 进怒改造成伤害 + 全历史库 While Enraged + Core 全 Rage 触发器
    // =========================================================================

    [Fact]
    public void BugK_HistoricalGreatEagle_V203_HealsBeforeEnrage_DealsDamageInsteadWhileEnraged_AndFliesTwoItems()
    {
        var eagleTpl = LoadHistoricalTemplate(GreatEagleTemplateId, "v114_20.3");

        // 构造一个已处于飞行态的小型主动道具（1.0s CD，不做其他输出，仅用于触发巨鹰被动）
        static CardInstance MakeFlyingTriggerItem(string id, int cdMs, bool startFlying)
        {
            var attrs = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["CooldownMax"] = cdMs,
                ["Multicast"] = 1
            };
            if (startFlying) attrs["Flying"] = 1;
            var tpl = new CardTemplate
            {
                Id = id,
                InternalName = id,
                Type = "Item",
                Size = "Small",
                StartingTier = "Bronze",
                Tags = new List<string> { "Relic" },
                Tiers = new Dictionary<string, TierData>
                {
                    ["Bronze"] = new TierData { Attributes = attrs, AbilityIds = new List<string>() }
                },
                Abilities = new Dictionary<string, AbilityDefinition>(),
                Auras = new Dictionary<string, AuraDefinition>(),
                Enchantments = new Dictionary<string, EnchantmentData>()
            };
            return new CardInstance(tpl, CardTier.Bronze, null, id);
        }

        // 构造一个 0.5s 触发即给己方 +100 Rage（瞬间进怒 5s）的单次弹药道具
        static CardInstance MakeInstantEnrageItem(string id, int cdMs)
        {
            var tpl = new CardTemplate
            {
                Id = id,
                InternalName = id,
                Type = "Item",
                Size = "Small",
                StartingTier = "Bronze",
                Tags = new List<string> { "Relic" },
                Tiers = new Dictionary<string, TierData>
                {
                    ["Bronze"] = new TierData
                    {
                        Attributes = new Dictionary<string, double>
                        {
                            ["CooldownMax"] = cdMs,
                            ["Multicast"] = 1,
                            ["AmmoMax"] = 1,
                            ["RageApplyAmount"] = 100
                        },
                        AbilityIds = new List<string> { "0" }
                    }
                },
                Abilities = new Dictionary<string, AbilityDefinition>
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        ActiveIn = "HandOnly",
                        WorksIn = "Anywhere",
                        Priority = "High",
                        Action = ParseNode("""{"$type":"TActionPlayerRageApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                    }
                },
                Auras = new Dictionary<string, AuraDefinition>(),
                Enchantments = new Dictionary<string, EnchantmentData>()
            };
            return new CardInstance(tpl, CardTier.Bronze, null, id);
        }

        // 场景 A：未进怒时使用飞行物品（t=1000ms），巨鹰 [v20.3] 必须治疗 50 且 0 伤害；
        //        随后 t=1500ms 触发进怒（持续至 t=6500ms），t=2000ms 再次使用飞行物品时，巨鹰必须造成 50 伤害且不再治疗！
        var p1 = MakePlayer("p1_eagle_v203", hp: 5000, hero: "Karnok");
        var p2 = MakePlayer("p2_eagle_v203", hp: 5000, hero: "Mak");
        var eagle = new CardInstance(eagleTpl, CardTier.Silver, null, "eagle_v203");
        var flyer = MakeFlyingTriggerItem("flyer_1s", cdMs: 1000, startFlying: true);
        var enrager = MakeInstantEnrageItem("enrager_1500", cdMs: 1500);
        Assert.True(p1.Hand.TryAddAuto(eagle));
        Assert.True(p1.Hand.TryAddAuto(flyer));
        Assert.True(p1.Hand.TryAddAuto(enrager));

        var sim = CombatSimulator.Simulate(Repo, p1, p2, seed: 17904, recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        // 校验进怒前（t < 1500ms）：巨鹰因 t=1000ms 飞行物品触发而治疗 50，不造成伤害
        var preEnrageHeals = sim.Events.Where(e =>
            e.Type == CombatEventType.HealApplied && e.SourceCardInstanceId == "eagle_v203" && e.TimeMs < 1500).ToList();
        var preEnrageDmgs = sim.Events.Where(e =>
            e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "eagle_v203" && e.TimeMs < 1500).ToList();
        Assert.True(preEnrageHeals.Count >= 1 && preEnrageHeals[0].Value >= 50, "未进怒时使用飞行物品应由巨鹰治疗 50");
        Assert.Empty(preEnrageDmgs);

        // 校验进怒期间（1500ms < t < 6000ms）：使用飞行物品时，巨鹰必须改为造成 50 伤害且不治疗！
        var duringEnrageDmgs = sim.Events.Where(e =>
            e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "eagle_v203" && e.TimeMs > 1500 && e.TimeMs < 6000).ToList();
        var duringEnrageHeals = sim.Events.Where(e =>
            e.Type == CombatEventType.HealApplied && e.SourceCardInstanceId == "eagle_v203" && e.TimeMs > 1500 && e.TimeMs < 6000).ToList();
        Assert.True(duringEnrageDmgs.Count >= 2, $"进怒期间使用飞行物品时巨鹰 [v20.3] 必须造成伤害，实际伤害次数={duringEnrageDmgs.Count}");
        Assert.All(duringEnrageDmgs, e => Assert.True(e.Value >= 50, $"白银巨鹰 [v20.3] 进怒单次伤害应为 50，实际={e.Value}"));
        Assert.Empty(duringEnrageHeals);

        // 场景 B：白银巨鹰 [v20.3] 主动触发“2 items start Flying”必须精准让 2 件物品起飞（而非缺 FlyingTargets 退化为 1）
        var p1Fly = MakePlayer("p1_eagle_fly", hp: 5000, hero: "Karnok");
        var p2Fly = MakePlayer("p2_eagle_fly", hp: 5000, hero: "Mak");
        Assert.True(p1Fly.Hand.TryAddAuto(new CardInstance(eagleTpl, CardTier.Silver, null, "eagle_fly")));
        for (int i = 0; i < 3; i++)
            Assert.True(p1Fly.Hand.TryAddAuto(MakeFlyingTriggerItem($"ground_{i}", cdMs: 20_000, startFlying: false)));

        var simFly = CombatSimulator.Simulate(Repo, p1Fly, p2Fly, seed: 17905, recordTimeline: false, recordEvents: true, syncPermanentChanges: false);
        int firstCastFlyingStarts = simFly.Events.Count(e =>
            e.Type == CombatEventType.FlyingChanged
            && e.SourceCardInstanceId == "eagle_fly"
            && e.TimeMs <= 3100
            && e.Value > 0);
        Assert.Equal(2, firstCastFlyingStarts);
    }

    [Fact]
    public void BugK_HistoricalWhileEnragedStates_CheckEnragedNotRage_AndAuditAllPlayableStates()
    {
        var cat = HistoricalCatalog.Value;
        Assert.True(cat.IsLoaded, "historical_cards.pack 必须已加载");

        // 1. Giant Sling [v12.0]："While you are Enraged, this deals five times Damage"
        //    Rage=30 但未进怒时应保持 1 倍伤害；进怒后（Rage=0, Enraged=1）才应 5 倍伤害！
        var slingTpl = LoadHistoricalTemplate(GiantSlingTemplateId, "v59_12.0");
        var p1 = MakePlayer("p1_sling", hp: 5000, hero: "Karnok");
        var sling = new CardInstance(slingTpl, CardTier.Silver, null, "sling_v12");
        Assert.True(p1.Hand.TryAddAuto(sling));
        double baseDmg = sling.BaseAttributes["DamageAmount"];

        p1.Rage = 30;
        p1.EnragedRemainingMs = 0;
        p1.CombatAdd.Remove("Enraged");
        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 5, 1, Repo);
        Assert.Equal(baseDmg, sling.GetAttribute("DamageAmount"), precision: 1);

        p1.Rage = 0;
        p1.EnragedRemainingMs = 5000;
        p1.CombatAdd["Enraged"] = 1.0;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, 5, 1, Repo);
        Assert.Equal(baseDmg * 5.0, sling.GetAttribute("DamageAmount"), precision: 1);

        // 2. Inspired Rage [v20.3]："While you are Enraged, your items' Cooldowns are reduced by 5%"
        var inspTpl = LoadHistoricalTemplate(InspiredRageTemplateId, "v114_20.3");
        var p1Insp = MakePlayer("p1_insp", hp: 5000, hero: "Karnok");
        p1Insp.Skills.Add(new CardInstance(inspTpl, CardTier.Silver, null, "insp_v203"));
        var probe = MakeTieredWeapon("insp_probe", 4000, 10, 20, 30, 40, instanceId: "insp_probe");
        Assert.True(p1Insp.Hand.TryAddAuto(probe));

        p1Insp.Rage = 40;
        p1Insp.EnragedRemainingMs = 0;
        p1Insp.CombatAdd.Remove("Enraged");
        AuraEngine.RecalculateAuras(p1Insp, null, RuleScope.InCombat, 5, 1, Repo);
        Assert.Equal(4000.0, probe.GetAttribute("CooldownMax"), precision: 1);

        p1Insp.Rage = 0;
        p1Insp.EnragedRemainingMs = 5000;
        p1Insp.CombatAdd["Enraged"] = 1.0;
        AuraEngine.RecalculateAuras(p1Insp, null, RuleScope.InCombat, 5, 1, Repo);
        Assert.Equal(3800.0, probe.GetAttribute("CooldownMax"), precision: 1);

        // 3. 全历史库横扫：零容忍任何把 "While/If you are Enraged" 错编成 TPlayerConditionalAttribute(Attribute="Rage") 的节点
        var badEnragedPrereqs = new List<string>();
        void CheckPrereqNode(RuleNode? n, string label)
        {
            if (n == null) return;
            if (string.Equals(n.Type, "TPlayerConditionalAttribute", StringComparison.Ordinal)
                && string.Equals(n.Attribute, "Rage", StringComparison.OrdinalIgnoreCase))
            {
                badEnragedPrereqs.Add(label);
            }
            CheckPrereqNode(n.GetSingleCondition(GameDatabaseLoader.JsonOptions), label);
            foreach (var c in n.GetConditionList(GameDatabaseLoader.JsonOptions)) CheckPrereqNode(c, label);
            CheckPrereqNode(n.Subject, label);
        }

        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev == null || rev.IsCurrent || !rev.IsPlayable) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null) continue;
                if (patch.AurasOverride != null)
                    foreach (var (ak, au) in patch.AurasOverride)
                        if (au?.Prerequisites != null)
                            foreach (var pr in au.Prerequisites)
                                CheckPrereqNode(pr, $"{entry.TitleEn} [{rev.VersionTag}] au.{ak}");
                if (patch.AbilitiesOverride != null)
                    foreach (var (ak, ab) in patch.AbilitiesOverride)
                        if (ab?.Prerequisites != null)
                            foreach (var pr in ab.Prerequisites)
                                CheckPrereqNode(pr, $"{entry.TitleEn} [{rev.VersionTag}] ab.{ak}");
            }
        }

        Assert.True(badEnragedPrereqs.Count == 0, $"仍有历史卡将 Enraged 条件错编为 Attribute=Rage({badEnragedPrereqs.Count}): " + string.Join(", ", badEnragedPrereqs));
    }

    [Fact]
    public void BugK_CoreEngine_AllOfficialRageTriggers_AndModifyAttributeRage_AlignedWithOfficial()
    {
        // 验证 Core AbilityExecutor 对全套官方 Rage 触发器（TTriggerOnPlayerRaged / TTriggerOnCardPerformedRage /
        // TTriggerOnPlayerRagedWhileEnraged / TTriggerOnPlayerEnraged(带 Source 过滤)）及 TActionPlayerModifyAttribute("Rage") 进怒收敛全部对齐原版
        var p1 = MakePlayer("p1_rage_core", hp: 5000, hero: "Karnok");
        var p2 = MakePlayer("p2_rage_core", hp: 5000, hero: "Mak");

        // 道具 1（Weapon）：t=1000ms 给己方 +60 Rage（TActionPlayerRageApply），t=2000ms 再次 +60 Rage 触发进怒，t=3000ms 狂怒中再 +60 Rage
        var rageWeapon = MakeTieredWeapon("rage_source_weapon", 1000, 1, 1, 1, 1, instanceId: "rage_wpn");
        rageWeapon.Template.Tiers["Bronze"].Attributes["RageApplyAmount"] = 60;
        rageWeapon.Template.Abilities["1"] = new AbilityDefinition
        {
            Id = "1",
            Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
            ActiveIn = "HandOnly",
            WorksIn = "Anywhere",
            Priority = "High",
            Action = ParseNode("""{"$type":"TActionPlayerRageApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
        };
        rageWeapon.Template.Tiers["Bronze"].AbilityIds.Add("1");
        rageWeapon.RebuildTierAndEnchantmentData();
        Assert.True(p1.Hand.TryAddAuto(rageWeapon));

        // 监听器：分别监听 TTriggerOnPlayerRaged（+10 盾）、TTriggerOnCardPerformedRage（+20 盾）、
        //        TTriggerOnPlayerRagedWhileEnraged（+30 盾）、TTriggerOnPlayerEnraged(Source=Weapon -> +40 盾；Source=Food -> +99 盾不应触发)
        var listenerTpl = new CardTemplate
        {
            Id = "rage_trigger_probe",
            InternalName = "RageTriggerProbe",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Relic" },
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double> { ["ShieldApplyAmount"] = 10 },
                    AbilityIds = new List<string> { "on_player_raged", "on_card_perf_rage", "on_raged_while_enraged", "on_enraged_wpn_src", "on_enraged_food_src" }
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["on_player_raged"] = new AbilityDefinition
                {
                    Id = "on_player_raged",
                    Trigger = ParseNode("""{"$type":"TTriggerOnPlayerRaged","Subject":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}"""),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":10},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                },
                ["on_card_perf_rage"] = new AbilityDefinition
                {
                    Id = "on_card_perf_rage",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardPerformedRage","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":false}}"""),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":20},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                },
                ["on_raged_while_enraged"] = new AbilityDefinition
                {
                    Id = "on_raged_while_enraged",
                    Trigger = ParseNode("""{"$type":"TTriggerOnPlayerRagedWhileEnraged","Subject":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}"""),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":30},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                },
                ["on_enraged_wpn_src"] = new AbilityDefinition
                {
                    Id = "on_enraged_wpn_src",
                    Trigger = ParseNode("""{"$type":"TTriggerOnPlayerEnraged","Subject":{"$type":"TTargetPlayerRelative","TargetMode":"Self"},"Source":{"$type":"TTargetCardSection","TargetSection":"SelfHand","Conditions":{"$type":"TCardConditionalTag","Tags":["Weapon"],"Operator":"Any"}}}"""),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":40},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                },
                ["on_enraged_food_src"] = new AbilityDefinition
                {
                    Id = "on_enraged_food_src",
                    Trigger = ParseNode("""{"$type":"TTriggerOnPlayerEnraged","Subject":{"$type":"TTargetPlayerRelative","TargetMode":"Self"},"Source":{"$type":"TTargetCardSection","TargetSection":"SelfHand","Conditions":{"$type":"TCardConditionalTag","Tags":["Food"],"Operator":"Any"}}}"""),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","ReferenceValue":{"$type":"TFixedValue","Value":99},"Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                }
            },
            Auras = new Dictionary<string, AuraDefinition>(),
            Enchantments = new Dictionary<string, EnchantmentData>()
        };
        Assert.True(p1.Hand.TryAddAuto(new CardInstance(listenerTpl, CardTier.Bronze, null, "rage_probe")));

        var sim = CombatSimulator.Simulate(Repo, p1, p2, seed: 17906, recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        Assert.Contains(sim.Events, e => e.Type == CombatEventType.ShieldApplied && e.AbilityId == "on_player_raged");
        Assert.Contains(sim.Events, e => e.Type == CombatEventType.ShieldApplied && e.AbilityId == "on_card_perf_rage");
        Assert.Contains(sim.Events, e => e.Type == CombatEventType.ShieldApplied && e.AbilityId == "on_raged_while_enraged");
        Assert.Contains(sim.Events, e => e.Type == CombatEventType.ShieldApplied && e.AbilityId == "on_enraged_wpn_src");
        Assert.DoesNotContain(sim.Events, e => e.Type == CombatEventType.ShieldApplied && e.AbilityId == "on_enraged_food_src");

        // 另验 TActionPlayerModifyAttribute("Rage", Add, 120) 同样正常触发进怒而非无限溢出 Rage
        var p1Mod = MakePlayer("p1_rage_mod", hp: 5000, hero: "Karnok");
        var p2Mod = MakePlayer("p2_rage_mod", hp: 5000, hero: "Mak");
        var modRageTpl = new CardTemplate
        {
            Id = "rage_mod_attr_card",
            InternalName = "RageModAttrCard",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Relic" },
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double> { ["CooldownMax"] = 1000, ["Multicast"] = 1, ["AmmoMax"] = 1 },
                    AbilityIds = new List<string> { "0" }
                }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = ParseNode("""
                    {
                      "$type": "TActionPlayerModifyAttribute",
                      "AttributeType": "Rage",
                      "Operation": "Add",
                      "Value": {"$type": "TFixedValue", "Value": 120.0},
                      "Target": {"$type": "TTargetPlayerRelative", "TargetMode": "Self"}
                    }
                    """)
                }
            },
            Auras = new Dictionary<string, AuraDefinition>(),
            Enchantments = new Dictionary<string, EnchantmentData>()
        };
        Assert.True(p1Mod.Hand.TryAddAuto(new CardInstance(modRageTpl, CardTier.Bronze, null, "rage_mod_card")));
        var simMod = CombatSimulator.Simulate(Repo, p1Mod, p2Mod, seed: 17907, recordTimeline: true, recordEvents: true, syncPermanentChanges: false);
        Assert.Contains(simMod.Events, e => e.Type == CombatEventType.PlayerEnraged && e.TargetPlayerId == p1Mod.PlayerId);
    }

    // =========================================================================
    // 4. Bug A（Day 41 150 技能×2 + 10 多附魔物品×2 镜像终战性能瓶颈剖析与收敛）
    // =========================================================================

    [Fact]
    public void BugA_Day41Mirror150Skills_PerfProfileAndBudget()
    {
        var fx = SharedGameDataFixture.Shared;
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string modsRoot = Path.Combine(repoRoot, "mods");
        string modDir = Path.Combine(modsRoot, "mirror-world");
        Assert.True(Directory.Exists(modDir), $"Missing mirror-world mod at {modDir}");

        var issues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(modDir, "mirror-world", issues);
        Assert.NotNull(pkg);
        var registry = ModRegistry.CreateIsolated(fx.Repo, fx.CreateValidCardIdsCopy());
        var loadReport = registry.LoadPackages([pkg!], modsRoot, fx.Repo, fx.CreateValidCardIdsCopy(), keepPreviousOnError: false);
        Assert.True(loadReport.Succeeded);
        var mergedRepo = registry.ActiveRepository;
        var mergedMechs = registry.MechanicsById;
        var encTpl = mergedRepo.GetCard("mirror-world:enc_mirror_boss");
        Assert.NotNull(encTpl);

        PlayerState BuildP1()
        {
            var p1 = PlayerStateFactory.Create("p1", "Day41Endless", "Vanessa", initialHealthMax: 50000, unlockedHandSlots: 10);
            var sampleItems = mergedRepo.CardsById.Values
                .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase)
                    && c.Tiers.ContainsKey("Diamond")
                    && c.Tiers["Diamond"].Attributes.GetValueOrDefault("CooldownMax", 0) is >= 2000 and <= 5000
                    && c.Enchantments is { Count: >= 3 })
                .Take(10)
                .ToList();
            for (int i = 0; i < sampleItems.Count; i++)
            {
                var enchNames = sampleItems[i].Enchantments!.Keys.Take(3).ToList();
                var inst = new CardInstance(sampleItems[i], CardTier.Diamond, enchNames[0], $"p1_d41_itm_{i}");
                foreach (string extra in enchNames.Skip(1))
                {
                    inst.PermanentExtraEnchantments.Add(extra);
                    inst.ExtraEnchantments.Add(extra);
                }
                Assert.True(p1.Hand.TryAddAuto(inst));
            }
            var sampleSkills = mergedRepo.CardsById.Values
                .Where(c => string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase)
                    && c.Tiers.Count > 0
                    && !c.Id.StartsWith("hex_", StringComparison.OrdinalIgnoreCase))
                .Take(150)
                .ToList();
            for (int i = 0; i < sampleSkills.Count; i++)
            {
                var tier = SpawnQueryEngine.ClampToSupportedTier(sampleSkills[i], CardTier.Diamond);
                p1.Skills.Add(new CardInstance(sampleSkills[i], tier, null, $"p1_d41_sk_{i}"));
            }
            p1.PrepareForCombat();
            return p1;
        }

        var p1 = BuildP1();
        var frozen = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(p1);
        var mirrorBoss = PlayerStateFactory.BuildDayStartMirrorBossPlayer(encTpl!, frozen, p1, mergedRepo);

        // 统计 150 技能中是否有 ReadsUnknown / ReadsTimeOrRandom 光环
        int unknownAuraCount = 0;
        int timeAuraCount = 0;
        int totalSkillAuras = 0;
        var unknownNames = new List<string>();
        foreach (var sk in p1.Skills)
        {
            foreach (var au in sk.ActiveAuras)
            {
                totalSkillAuras++;
                var meta = AuraEngine.GetCompiledMeta(au);
                if (meta.ReadsUnknown) { unknownAuraCount++; unknownNames.Add(sk.Template.InternalName); }
                if (meta.ReadsTimeOrRandom) timeAuraCount++;
            }
        }

        // 热身一次 JIT & 元数据缓存（独立轻量对局不污染计时）
        AuraEngine.RecalculateAuras(p1, mirrorBoss, RuleScope.OutOfCombat, 41, 1, mergedRepo);

        // 实测完整战报（recordTimeline=true, recordEvents=true）+ AuraPerfCounter
        var perf = new AuraEngine.AuraPerfCounter();
        AuraEngine.ActivePerfCounter = perf;
        CombatResult resFull;
        var swFull = Stopwatch.StartNew();
        try
        {
            resFull = CombatSimulator.Simulate(
                mergedRepo, p1, mirrorBoss, seed: 20261221, combatType: "PVE",
                recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
                modifiers: null, mechanicDefinitionsOverride: mergedMechs);
        }
        finally
        {
            swFull.Stop();
            AuraEngine.ActivePerfCounter = null;
        }
        double auraMs = perf.ElapsedStopwatchTicks * 1000.0 / Stopwatch.Frequency;

        // 对照测试：关闭 recordTimeline/recordEvents 的纯内核模拟耗时，拆解快照/事件与内核本身占比
        var p1B = BuildP1();
        var bossB = PlayerStateFactory.BuildDayStartMirrorBossPlayer(encTpl!, PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(p1B), p1B, mergedRepo);
        var perfNoEv = new AuraEngine.AuraPerfCounter();
        AuraEngine.ActivePerfCounter = perfNoEv;
        CombatResult resLight;
        var swLight = Stopwatch.StartNew();
        try
        {
            resLight = CombatSimulator.Simulate(
                mergedRepo, p1B, bossB, seed: 20261221, combatType: "PVE",
                recordTimeline: false, recordEvents: false, syncPermanentChanges: false,
                modifiers: null, mechanicDefinitionsOverride: mergedMechs);
        }
        finally
        {
            swLight.Stop();
            AuraEngine.ActivePerfCounter = null;
        }
        double auraNoEvMs = perfNoEv.ElapsedStopwatchTicks * 1000.0 / Stopwatch.Frequency;

        _output.WriteLine(
            $"[BugA-Profile] skillAuras={totalSkillAuras} unknown={unknownAuraCount}({string.Join(",", unknownNames.Take(5))}) time={timeAuraCount} | " +
            $"FULL: sim={swFull.ElapsedMilliseconds}ms, aura={auraMs:F1}ms (calls={perf.RecalcCalls}, nonEmpty={perf.NonEmptyRecalcCalls}, passes={perf.TotalPasses}, evals={perf.AppliedAurasEvaluated}), dur={resFull.DurationMs}ms, ev={resFull.Events.Count}, frames={resFull.Timeline.Count} | " +
            $"NO_EV: sim={swLight.ElapsedMilliseconds}ms, aura={auraNoEvMs:F1}ms (calls={perfNoEv.RecalcCalls}, passes={perfNoEv.TotalPasses}, evals={perfNoEv.AppliedAurasEvaluated})");

        // 确定性基线校验：开关录制必须得出完全一致的战斗结果，且相对优化前基线保持比特级零语义漂移
        Assert.Equal(resFull.DurationMs, resLight.DurationMs);
        Assert.Equal(resFull.WinnerPlayerId, resLight.WinnerPlayerId);
        Assert.Equal(resFull.Player1RemainingHp, resLight.Player1RemainingHp);
        Assert.Equal(resFull.Player2RemainingHp, resLight.Player2RemainingHp);
        Assert.Equal(20050, resFull.DurationMs);
        // S21 正式库技能与卡牌更新后的确定性事件总数基线（DurationMs=20050 与 Timeline=402 保持不变，且 full/light 比特级一致）
        Assert.Equal(15461, resFull.Events.Count);
        Assert.Equal(402, resFull.Timeline.Count);

        // 确定性硬计算量预算（防回归反弹，优化前基线 evals=493217；S21 卡池 10卡+150技能组合下 passes=3919 (2.57/call), evals=96912, sim~600ms）
        Assert.True(
            perf.TotalPasses <= 4500 && perf.AppliedAurasEvaluated <= 150_000 && swFull.ElapsedMilliseconds < 3000,
            $"光环增量缓存/拓扑收敛发生退化: passes={perf.TotalPasses} (<=4500), evals={perf.AppliedAurasEvaluated} (<=150000), sim={swFull.ElapsedMilliseconds}ms (<3000ms)");

        // 挂钟性能目标（单跑 Debug ~1119ms / Release ~400ms；在 2465 项全量并发争抢 CPU 下保留合理防抖上界 < 3000ms，较优化前 6280ms 降幅超 50%）
        Assert.True(
            swFull.ElapsedMilliseconds < 3000 && swLight.ElapsedMilliseconds < 2000,
            $"Day 41 150技能镜像终战模拟仍超预算: full={swFull.ElapsedMilliseconds}ms (aura={auraMs:F1}ms, calls={perf.RecalcCalls}), noEv={swLight.ElapsedMilliseconds}ms (aura={auraNoEvMs:F1}ms)");
    }
}
