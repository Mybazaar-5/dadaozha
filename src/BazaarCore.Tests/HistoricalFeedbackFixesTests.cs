using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// QQ 群历史版本反馈缺陷全链路回归与 4,622 历史态全库防回归门禁测试：
/// 1. 旅途石（Waystones）及全库 4,622 任务卡：未完成任务前严禁将任务奖励属性/中文【任务】文案泄漏到基础属性与提示词；
/// 2. 狞猫（Caracal）/ 假发柜（Wig Closet）及全库 35 类 Action / 4 类 Aura：TActionCardAddTagsRandom 必填 Tags/Value、
///    AbilityExecutor 空 Tags 兜底与 Value==0 护栏、每日随机加标签及按类型数光环真实执行；
/// 3. 升级数值同步与双端动态提示词：SetTier 升阶联动属性与光环重算、双生光环同步（弹弓/失落之刃/柠檬水摊/火龙瓜）、
///    Custom_8 防槽位耗尽（湮灭火炮/零件选择机器人）、全库 0 小数线协议截断与 0 青铜写死提示词。
/// </summary>
public sealed class HistoricalFeedbackFixesTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private static readonly Lazy<HistoricalCardCatalog> Catalog = new(() =>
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

    private static CardTemplate LoadHistoricalTemplate(GameDataRepository repo, HistoricalCardCatalog cat, string guid, string stateKey)
    {
        var baseCard = repo.GetCard(guid);
        Assert.NotNull(baseCard);
        Assert.True(cat.TryBuildPatch(guid, stateKey, out var patch) && patch != null, $"历史补丁加载失败: {guid}@{stateKey}");
        return patch!.ApplyToTemplate(baseCard!, HistoricalCardCatalog.SyntheticModId);
    }

    // ── 1. 旅途石（Waystones）与全库 4,622 任务奖励属性/文案隔离门禁 ────────────

    [Fact]
    public void Waystones_AndAll4622QuestRevisions_NeverLeakQuestRewardAttributesOrTooltips()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        const string waystonesId = "de82424c-91e7-41c1-8ed5-edb7408cfad3";
        foreach (var (stateKey, expectedCdByTier) in new (string, double[])[]
        {
            ("v59_12.0", [6000.0, 5000.0, 4000.0, 3000.0]),
            ("v72_14.0", [5000.0, 4000.0, 3000.0, 2000.0])
        })
        {
            var tpl = LoadHistoricalTemplate(repo, cat, waystonesId, stateKey);
            Assert.NotNull(tpl.Quests);
            Assert.True(tpl.Quests!.Count >= 1, $"旅途石 {stateKey} 应保留原生 Quests");

            var inst = new CardInstance(tpl, CardTier.Bronze, enchantment: null, instanceId: $"ws_{stateKey}");
            Assert.Equal(1000.0, inst.GetAttribute("HasteAmount"));
            Assert.Equal(expectedCdByTier[0], inst.GetAttribute("CooldownMax"));
            Assert.False(inst.HasAttribute("DamageAmount"), $"旅途石 {stateKey} 未完成任务前不应泄漏 DamageAmount");
            Assert.False(inst.HasAttribute("HealAmount"), $"旅途石 {stateKey} 未完成任务前不应泄漏 HealAmount");
            Assert.False(inst.HasAttribute("ShieldApplyAmount"), $"旅途石 {stateKey} 未完成任务前不应泄漏 ShieldApplyAmount");

            Assert.True(cat.TryBuildPatch(waystonesId, stateKey, out var wsPatch) && wsPatch != null);
            var wsTips = (wsPatch!.ActiveTooltipsZh ?? Enumerable.Empty<string>())
                .Concat(wsPatch.PassiveTooltipsZh ?? Enumerable.Empty<string>())
                .Concat(wsPatch.ActiveTooltipsEn ?? Enumerable.Empty<string>())
                .Concat(wsPatch.PassiveTooltipsEn ?? Enumerable.Empty<string>())
                .ToList();
            Assert.NotEmpty(wsTips);
            Assert.DoesNotContain(wsTips, t => t.Contains("【任务】", StringComparison.Ordinal) || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase));

            // 升阶验证：Bronze -> Silver -> Gold -> Diamond 冷却实时更新，且仍不泄漏任务奖励属性
            CardTier[] tiers = [CardTier.Bronze, CardTier.Silver, CardTier.Gold, CardTier.Diamond];
            for (int i = 1; i < tiers.Length; i++)
            {
                inst.SetTier(tiers[i]);
                Assert.Equal(expectedCdByTier[i], inst.GetAttribute("CooldownMax"));
                Assert.False(inst.HasAttribute("DamageAmount"));
                Assert.False(inst.HasAttribute("HealAmount"));
                Assert.False(inst.HasAttribute("ShieldApplyAmount"));
            }
        }

        // 纯任务历史态（如轨道抛光机 v30_5.0.0 / v39_8.0）不得继承 20.3 失效主动文案而渲染出 '?'
        const string polisherId = "d619c665-1d58-46e8-828f-6e7e36a86a7d";
        foreach (string sk in new[] { "v30_5.0.0", "v39_8.0" })
        {
            var polTpl = LoadHistoricalTemplate(repo, cat, polisherId, sk);
            Assert.NotNull(polTpl.Tiers);
            foreach (string tk in polTpl.Tiers!.Keys)
            {
                if (!Enum.TryParse<CardTier>(tk, true, out var ct)) continue;
                var polInst = new CardInstance(polTpl, ct, enchantment: null, instanceId: $"pol_{sk}_{ct}");
                foreach (var line in TooltipFormatter.FormatTooltips(polInst))
                    Assert.DoesNotContain('?', line);
            }
        }

        // 全库 4,622 历史态扫描：保留原生 Quests 时，严禁泄漏任务专属奖励属性或【任务】/Quest: 文案
        var leaks = new List<string>();
        foreach (var entry in cat.GetEntries())
        {
            var baseCard = repo.GetCard(entry.TemplateId);
            if (baseCard?.Quests == null || baseCard.Quests.Count == 0) continue;
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;

            var baseTierKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (baseCard.Tiers != null)
            {
                foreach (var td in baseCard.Tiers.Values)
                {
                    if (td.Attributes != null)
                    {
                        foreach (var ak in td.Attributes.Keys)
                            baseTierKeys.Add(ak);
                    }
                }
            }

            var questOnlyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var q in baseCard.Quests)
            {
                foreach (var qEnt in q.Entries)
                {
                    if (qEnt.Reward?.Tiers != null)
                    {
                        foreach (var td in qEnt.Reward.Tiers.Values)
                        {
                            if (td.Attributes != null)
                            {
                                foreach (var ak in td.Attributes.Keys)
                                {
                                    if (!baseTierKeys.Contains(ak))
                                        questOnlyKeys.Add(ak);
                                }
                            }
                        }
                    }
                }
            }

            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null) continue;
                if (patch.ClearQuests || patch.QuestsOverride != null) continue;

                if (questOnlyKeys.Count > 0 && patch.TierAttributeOverrides != null)
                {
                    foreach (var (tk, td) in patch.TierAttributeOverrides)
                    {
                        foreach (var ak in td.Keys)
                        {
                            if (questOnlyKeys.Contains(ak))
                                leaks.Add($"QUEST_ATTR_LEAK:{entry.TitleZh}({entry.TemplateId})@{rev.StateKey}.{tk}.{ak}");
                        }
                    }
                }

                foreach (var tip in (patch.ActiveTooltipsZh ?? Enumerable.Empty<string>())
                    .Concat(patch.PassiveTooltipsZh ?? Enumerable.Empty<string>())
                    .Concat(patch.ActiveTooltipsEn ?? Enumerable.Empty<string>())
                    .Concat(patch.PassiveTooltipsEn ?? Enumerable.Empty<string>()))
                {
                    if (tip.Contains("【任务】", StringComparison.Ordinal)
                        || tip.Contains("Quest:", StringComparison.OrdinalIgnoreCase))
                    {
                        leaks.Add($"QUEST_TIP_LEAK:{entry.TitleZh}({entry.TemplateId})@{rev.StateKey}:{tip}");
                    }
                }
            }
        }

        Assert.True(leaks.Count == 0, $"发现 {leaks.Count} 处任务奖励属性/提示词泄漏，前 10 项: {string.Join(" | ", leaks.Take(10))}");
    }

    // ── 2. 狞猫（Caracal）/ 假发柜（Wig Closet）与全库动作 AST 必填字段门禁 ──────

    [Fact]
    public void Caracal_WigCloset_AndAll4622Revisions_AddTagsRandomAndActionAstMandatoryFields()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        // 2.1 狞猫 v77_15.0 真实运行：每天开始时成功获得随机新类型（永不含 Tiny），且按类型数光环精准随品阶 5/10/20/40 倍增
        const string caracalId = "d5dd534c-68be-46df-9101-28be7ab3cb81";
        var caracalTpl = LoadHistoricalTemplate(repo, cat, caracalId, "v77_15.0");
        var caracalAddTagAb = caracalTpl.Abilities.Values.FirstOrDefault(a => a.Action?.Type == "TActionCardAddTagsRandom");
        Assert.NotNull(caracalAddTagAb);
        Assert.NotNull(caracalAddTagAb!.Action!.Tags);
        Assert.Equal(19, caracalAddTagAb.Action.Tags!.Count);
        Assert.DoesNotContain("Tiny", caracalAddTagAb.Action.Tags, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(caracalAddTagAb.Action.RawValueNode);

        var player = new PlayerState("triage_caracal", "P1", HeroNames.Vanessa, 1000);
        var caracal = new CardInstance(caracalTpl, CardTier.Bronze, enchantment: null, instanceId: "caracal_1");
        Assert.True(player.Hand.TryPlaceOrShift(caracal, 0));

        // 初始无双重底数污染
        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 1, 1, repo);
        var tagsDay0 = caracal.GetOfficialVisibleTags().ToHashSet(StringComparer.OrdinalIgnoreCase);
        double dmgDay0 = caracal.GetAttribute("DamageAmount");
        Assert.Equal(5.0, caracal.GetAttribute("Custom_0"));
        Assert.True(dmgDay0 > 0.0, "狞猫应按自身类型数量获得初始光环伤害");

        // 第 1 天开始：实际新增 1 个不同随机类型，伤害精确 +5（青铜档每类型 +5）
        OutOfCombatController.OnDayStarted(player, repo, new Random(2026));
        var tagsDay1 = caracal.GetOfficialVisibleTags().ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(tagsDay0.Count + 1, tagsDay1.Count);
        Assert.DoesNotContain("Tiny", tagsDay1, StringComparer.OrdinalIgnoreCase);
        double dmgDay1 = caracal.GetAttribute("DamageAmount");
        Assert.Equal(dmgDay0 + 5.0, dmgDay1);

        // 第 2 天开始：再增 1 个不重复新类型，伤害精确 +5
        OutOfCombatController.OnDayStarted(player, repo, new Random(2027));
        var tagsDay2 = caracal.GetOfficialVisibleTags().ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(tagsDay0.Count + 2, tagsDay2.Count);
        double dmgDay2 = caracal.GetAttribute("DamageAmount");
        Assert.Equal(dmgDay0 + 10.0, dmgDay2);

        // 真实升阶 Bronze -> Silver -> Gold -> Diamond：Custom_0 = 5/10/20/40，光环伤害精确 2x/4x/8x，且动态文案同步变化
        string bronzeTips = string.Join(" | ", TooltipFormatter.FormatTooltips(caracal));
        Assert.Contains("5", bronzeTips, StringComparison.Ordinal);

        caracal.SetTier(CardTier.Silver);
        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 3, 1, repo);
        Assert.Equal(10.0, caracal.GetAttribute("Custom_0"));
        Assert.Equal(dmgDay2 * 2.0, caracal.GetAttribute("DamageAmount"));

        caracal.SetTier(CardTier.Gold);
        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 3, 1, repo);
        Assert.Equal(20.0, caracal.GetAttribute("Custom_0"));
        Assert.Equal(dmgDay2 * 4.0, caracal.GetAttribute("DamageAmount"));

        caracal.SetTier(CardTier.Diamond);
        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 3, 1, repo);
        Assert.Equal(40.0, caracal.GetAttribute("Custom_0"));
        Assert.Equal(dmgDay2 * 8.0, caracal.GetAttribute("DamageAmount"));
        string diamondTips = string.Join(" | ", TooltipFormatter.FormatTooltips(caracal));
        Assert.Contains("40", diamondTips, StringComparison.Ordinal);

        // 2.2 假发柜 v89_17.0：TActionCardAddTagsRandom 带完整 19 标签池与 Value=3，升阶充能 1s -> 2s
        const string wigClosetId = "40079237-f48b-4e58-8e4d-f2f198a5d624";
        var wigTpl = LoadHistoricalTemplate(repo, cat, wigClosetId, "v89_17.0");
        var wigAddTagAb = wigTpl.Abilities.Values.FirstOrDefault(a => a.Action?.Type == "TActionCardAddTagsRandom");
        Assert.NotNull(wigAddTagAb);
        Assert.NotNull(wigAddTagAb!.Action!.Tags);
        Assert.Equal(19, wigAddTagAb.Action.Tags!.Count);
        var wigValueNode = wigAddTagAb.Action.GetValueNode(JsonSerializerOptions.Default);
        Assert.NotNull(wigValueNode);
        Assert.Equal(3.0, wigValueNode!.GetFixedNumericValue());
        var wigInst = new CardInstance(wigTpl, CardTier.Gold, enchantment: null, instanceId: "wig_1");
        Assert.Equal(1000.0, wigInst.GetAttribute("ChargeAmount"));
        wigInst.SetTier(CardTier.Diamond);
        Assert.Equal(2000.0, wigInst.GetAttribute("ChargeAmount"));

        // 2.3 AbilityExecutor TActionCardAddTagsRandom 缺省 Tags 自动回落官方 19 类型池，且 Value == 0 仍添加 0 个标签
        var fallbackTpl = new CardTemplate
        {
            Id = "test_add_tags_fallback",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string>(),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData { Attributes = new Dictionary<string, double> { ["CooldownMax"] = 4000 } }
            }
        };
        var pFallback = new PlayerState("triage_fb", "P1", HeroNames.Vanessa, 1000);
        var fbCard = new CardInstance(fallbackTpl, CardTier.Bronze, enchantment: null, instanceId: "fb_1");
        Assert.True(pFallback.Hand.TryPlaceOrShift(fbCard, 0));
        var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, pFallback, null, new Random(7)) { SelfCard = fbCard };

        var zeroNullTags = JsonSerializer.Deserialize<RuleNode>("""
        {
          "$type": "TActionCardAddTagsRandom",
          "Value": { "$type": "TFixedValue", "Value": 0 },
          "Target": { "$type": "TTargetCardSelf" }
        }
        """)!;
        AbilityExecutor.ExecuteAction(zeroNullTags, fbCard, ctx);
        Assert.Empty(fbCard.GetOfficialVisibleTags());

        var oneNullTags = JsonSerializer.Deserialize<RuleNode>("""
        {
          "$type": "TActionCardAddTagsRandom",
          "Value": { "$type": "TFixedValue", "Value": 1 },
          "Target": { "$type": "TTargetCardSelf" }
        }
        """)!;
        AbilityExecutor.ExecuteAction(oneNullTags, fbCard, ctx);
        var addedTags = fbCard.GetOfficialVisibleTags().ToList();
        Assert.Single(addedTags);
        Assert.DoesNotContain("Tiny", addedTags, StringComparer.OrdinalIgnoreCase);

        // 2.4 全库 4,622 历史态 AST 必填字段硬扫描
        var astIssues = new List<string>();
        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null) continue;

                void CheckActionNode(RuleNode? act, string loc)
                {
                    if (act == null) return;
                    if (act.Type == "TActionCardAddTagsRandom")
                    {
                        if (act.Tags == null || act.Tags.Count == 0)
                            astIssues.Add($"ADD_TAGS_RANDOM_NO_TAGS@{loc}");
                        else if (act.Tags.Contains("Tiny", StringComparer.OrdinalIgnoreCase))
                            astIssues.Add($"ADD_TAGS_RANDOM_TINY@{loc}");
                        if (act.RawValueNode == null)
                            astIssues.Add($"ADD_TAGS_RANDOM_NO_VALUE@{loc}");
                    }
                    else if (act.Type is "TActionCardAddTagsList" or "TAuraActionCardAddTagsList")
                    {
                        if (act.Tags == null || act.Tags.Count == 0)
                            astIssues.Add($"ADD_TAGS_LIST_EMPTY@{loc}");
                    }
                    else if (act.Type is "TActionCardModifyAttribute" or "TAuraActionCardModifyAttribute")
                    {
                        if (string.IsNullOrWhiteSpace(act.AttributeType) || string.IsNullOrWhiteSpace(act.Operation) || act.RawValueNode == null || act.Target == null)
                            astIssues.Add($"MOD_ATTR_INCOMPLETE@{loc}");
                    }
                }

                if (patch.AbilitiesOverride != null)
                {
                    foreach (var (ak, ab) in patch.AbilitiesOverride)
                        CheckActionNode(ab.Action, $"{entry.TemplateId}@{rev.StateKey}.Ab[{ak}]");
                }
                if (patch.AurasOverride != null)
                {
                    foreach (var (auk, au) in patch.AurasOverride)
                        CheckActionNode(au.Action, $"{entry.TemplateId}@{rev.StateKey}.Au[{auk}]");
                }
                if (patch.EnchantmentOverrides != null)
                {
                    foreach (var (ek, ed) in patch.EnchantmentOverrides)
                    {
                        if (ed.Abilities != null)
                        {
                            foreach (var (ak, ab) in ed.Abilities)
                                CheckActionNode(ab.Action, $"{entry.TemplateId}@{rev.StateKey}.Ench[{ek}].Ab[{ak}]");
                        }
                        if (ed.Auras != null)
                        {
                            foreach (var (auk, au) in ed.Auras)
                                CheckActionNode(au.Action, $"{entry.TemplateId}@{rev.StateKey}.Ench[{ek}].Au[{auk}]");
                        }
                    }
                }
            }
        }

        Assert.True(astIssues.Count == 0, $"全库 4,622 动作/光环 AST 发现 {astIssues.Count} 处必填字段缺陷，前 10 项: {string.Join(" | ", astIssues.Take(10))}");
    }

    // ── 3. 升阶数值同步、双生光环、槽位防耗尽与全库 0 线协议小数截断门禁 ─────────

    [Fact]
    public void TierUpgradeScaling_IconicCards_AndFull4622Sweep_ZeroBronzeLockInOrFractionalWireLoss()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        // 3.1 猎鹰 v59_12.0：伤害 20/40/60/80、加速 2s/3s/4s/5s、暴击光环 Custom_0 20/30/40/50
        var hawk = new CardInstance(LoadHistoricalTemplate(repo, cat, "0941d7dd-1264-42c5-b334-6cc5d694571b", "v59_12.0"), CardTier.Bronze, null, "hawk_1");
        double[] hawkDmg = [20, 40, 60, 80];
        double[] hawkHaste = [2000, 3000, 4000, 5000];
        double[] hawkCrit = [20, 30, 40, 50];
        CardTier[] allFour = [CardTier.Bronze, CardTier.Silver, CardTier.Gold, CardTier.Diamond];
        for (int i = 0; i < 4; i++)
        {
            if (i > 0) hawk.SetTier(allFour[i]);
            Assert.Equal(hawkDmg[i], hawk.GetAttribute("DamageAmount"));
            Assert.Equal(hawkHaste[i], hawk.GetAttribute("HasteAmount"));
            Assert.Equal(hawkCrit[i], hawk.GetAttribute("Custom_0"));
        }

        // 3.2 仿生手臂 v72_14.0：白银/黄金/钻石 Custom_0 50/75/100，且左侧摆 2 件物品时实算伤害 100/150/200
        var pBionic = new PlayerState("triage_bionic", "P1", HeroNames.Dooley, 1000, unlockedHandSlots: 10);
        var fillerTpl = repo.GetCard("54f957f2-9522-486b-a7c6-bb234f74846c") ?? repo.AlwaysSpawnableItems[0];
        Assert.True(pBionic.Hand.TryPlaceOrShift(new CardInstance(fillerTpl, CardTier.Bronze, null, "left_1"), 0));
        Assert.True(pBionic.Hand.TryPlaceOrShift(new CardInstance(fillerTpl, CardTier.Bronze, null, "left_2"), 2));
        var arm = new CardInstance(LoadHistoricalTemplate(repo, cat, "e2d2ba81-18d9-42a4-bbcb-39d1a183e807", "v72_14.0"), CardTier.Silver, null, "arm_1");
        Assert.True(pBionic.Hand.TryPlaceOrShift(arm, 4));

        AuraEngine.RecalculateAuras(pBionic, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(50.0, arm.GetAttribute("Custom_0"));
        Assert.Equal(100.0, arm.GetAttribute("DamageAmount"));

        arm.SetTier(CardTier.Gold);
        AuraEngine.RecalculateAuras(pBionic, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(75.0, arm.GetAttribute("Custom_0"));
        Assert.Equal(150.0, arm.GetAttribute("DamageAmount"));

        arm.SetTier(CardTier.Diamond);
        AuraEngine.RecalculateAuras(pBionic, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(100.0, arm.GetAttribute("Custom_0"));
        Assert.Equal(200.0, arm.GetAttribute("DamageAmount"));

        // 3.3 冰锥 / 贝塔射线 / 灯光无人机 / 羽毛：防折叠、目标数与百分比链完整保留
        var icicle = new CardInstance(LoadHistoricalTemplate(repo, cat, "e21985a8-fe05-4142-ab65-93c110545ec3", "v5_1.0.0"), CardTier.Bronze, null, "ice_1");
        Assert.Equal(3000.0, icicle.GetAttribute("FreezeAmount"));
        icicle.SetTier(CardTier.Diamond);
        Assert.Equal(6000.0, icicle.GetAttribute("FreezeAmount"));

        var betaRay = new CardInstance(LoadHistoricalTemplate(repo, cat, "e7cc828b-4a2b-4207-9a6a-c955553c632d", "v5_1.0.0"), CardTier.Gold, null, "beta_1");
        Assert.Equal(1.0, betaRay.GetAttribute("FreezeTargets"));
        Assert.Equal(1000.0, betaRay.GetAttribute("FreezeAmount"));
        betaRay.SetTier(CardTier.Diamond);
        Assert.Equal(2.0, betaRay.GetAttribute("FreezeTargets"));
        Assert.Equal(1000.0, betaRay.GetAttribute("FreezeAmount"));

        var drone = new CardInstance(LoadHistoricalTemplate(repo, cat, "6941b9f1-e905-438a-a943-fe0b26786f62", "v92_17.2"), CardTier.Bronze, null, "drone_1");
        Assert.Equal(50.0, drone.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(1000.0, drone.GetAttribute("SlowAmount"));
        drone.SetTier(CardTier.Diamond);
        Assert.Equal(400.0, drone.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(4000.0, drone.GetAttribute("SlowAmount"));

        var feather = new CardInstance(LoadHistoricalTemplate(repo, cat, "55f11b65-77fa-4d70-9250-8a40d03961ad", "v5_1.0.0"), CardTier.Bronze, null, "fea_1");
        Assert.Equal(2.0, feather.GetAttribute("Custom_0"));
        feather.SetTier(CardTier.Diamond);
        Assert.Equal(8.0, feather.GetAttribute("Custom_0"));
        Assert.Contains("8%", string.Join(" | ", TooltipFormatter.FormatTooltips(feather)), StringComparison.Ordinal);

        // 3.4 双生光环同步验真：弹弓 / 失落之刃 / 柠檬水摊 / 火龙瓜
        var slingshot = new CardInstance(LoadHistoricalTemplate(repo, cat, "0fc3f9d6-01ce-4793-8ece-b0e05ef6441e", "v5_1.0.0"), CardTier.Bronze, null, "sling_1");
        Assert.Equal(1.0, slingshot.GetAttribute("Custom_0"));
        Assert.Equal(1.0, slingshot.GetAttribute("Custom_1"));
        slingshot.SetTier(CardTier.Diamond);
        Assert.Equal(4.0, slingshot.GetAttribute("Custom_0"));
        Assert.Equal(4.0, slingshot.GetAttribute("Custom_1"));

        var lostBlade = new CardInstance(LoadHistoricalTemplate(repo, cat, "b2b2665e-6614-412b-8e49-dfa62fa5fe49", "v59_12.0"), CardTier.Silver, null, "lb_1");
        Assert.Equal(10.0, lostBlade.GetAttribute("Custom_1"));
        Assert.Equal(10.0, lostBlade.GetAttribute("Custom_2"));
        lostBlade.SetTier(CardTier.Diamond);
        Assert.Equal(20.0, lostBlade.GetAttribute("Custom_1"));
        Assert.Equal(20.0, lostBlade.GetAttribute("Custom_2"));

        var lemonade = new CardInstance(LoadHistoricalTemplate(repo, cat, "832afbee-fdb4-47e2-b4ac-0206b8955816", "v5_1.0.0"), CardTier.Silver, null, "lem_1");
        Assert.Equal(5.0, lemonade.GetAttribute("Custom_0"));
        Assert.Equal(5.0, lemonade.GetAttribute("Custom_1"));
        lemonade.SetTier(CardTier.Diamond);
        Assert.Equal(15.0, lemonade.GetAttribute("Custom_0"));
        Assert.Equal(15.0, lemonade.GetAttribute("Custom_1"));

        var dragonmelon = new CardInstance(LoadHistoricalTemplate(repo, cat, "82edae84-1f2a-4154-9273-b7274be2cf92", "v39_8.0"), CardTier.Silver, null, "dm_1");
        Assert.Equal(10.0, dragonmelon.GetAttribute("Custom_0"));
        Assert.Equal(10.0, dragonmelon.GetAttribute("Custom_1"));
        Assert.Equal(10.0, dragonmelon.GetAttribute("Custom_2"));
        dragonmelon.SetTier(CardTier.Diamond);
        Assert.Equal(30.0, dragonmelon.GetAttribute("Custom_0"));
        Assert.Equal(20.0, dragonmelon.GetAttribute("Custom_1"));
        Assert.Equal(30.0, dragonmelon.GetAttribute("Custom_2"));

        // 3.5 Custom_8 计数器防低位槽耗尽 + 线协议整型安全（湮灭火炮 / 零件选择机器人 / 项圈 / 寒霜图腾）
        var oblivion = new CardInstance(LoadHistoricalTemplate(repo, cat, "9131ed9a-ec14-4426-a811-ed2dc5e21eb7", "v39_8.0"), CardTier.Gold, null, "ob_1");
        Assert.Equal(25.0, oblivion.GetAttribute("Custom_0"));
        oblivion.SetTier(CardTier.Diamond);
        Assert.Equal(50.0, oblivion.GetAttribute("Custom_0"));

        var partPicker = new CardInstance(LoadHistoricalTemplate(repo, cat, "c47744c9-d3bd-42ba-ae49-5fbff2f5d785", "v45_9.0"), CardTier.Gold, null, "pp_1");
        Assert.Equal(500.0, partPicker.GetAttribute("Custom_0"));
        partPicker.SetTier(CardTier.Diamond);
        Assert.Equal(1000.0, partPicker.GetAttribute("Custom_0"));

        var choker = new CardInstance(LoadHistoricalTemplate(repo, cat, "e070f897-18e6-4846-b744-01f96e906b1e", "v89_17.0"), CardTier.Silver, null, "chk_1");
        Assert.Equal(3.0, choker.GetAttribute("Custom_1"));
        choker.SetTier(CardTier.Diamond);
        Assert.Equal(5.0, choker.GetAttribute("Custom_1"));

        var frostTotem = new CardInstance(LoadHistoricalTemplate(repo, cat, "1d2e3f4a-5b6c-7d8e-9f0a-1b2c3d4e5f6a", "v30_5.0.0"), CardTier.Bronze, null, "ft_1");
        Assert.Equal(1.0, frostTotem.GetAttribute("FreezeTargets"));
        Assert.Equal(500.0, frostTotem.GetAttribute("FreezeAmount"));

        // 3.6 全库 4,622 历史态不变量硬扫描：0 非整数线协议截断、0 成长属性折叠为常量、0 纯青铜静态写死提示词
        string[] primaryScalingKeys =
        [
            "DamageAmount", "ShieldApplyAmount", "BurnApplyAmount", "PoisonApplyAmount",
            "HealAmount", "RegenApplyAmount", "HasteAmount", "SlowAmount", "FreezeAmount",
            "CooldownMax", "AmmoMax", "CritChance"
        ];
        var violations = new List<string>();
        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null) continue;

                var tao = patch.TierAttributeOverrides;
                if (tao != null)
                {
                    foreach (var (tk, td) in tao)
                    {
                        foreach (var (ak, av) in td)
                        {
                            if (Math.Abs(av - Math.Round(av)) > 1e-6)
                                violations.Add($"FRACTIONAL_WIRE_ATTR:{entry.TitleZh}@{rev.StateKey}.{tk}.{ak}={av}");
                        }
                    }

                    if (rev.Tiers.Count >= 2 && tao.Count >= 2)
                    {
                        foreach (var ak in primaryScalingKeys)
                        {
                            var revVals = rev.Tiers.Values
                                .Where(ts => ts.Attributes.ContainsKey(ak))
                                .Select(ts => ts.Attributes[ak])
                                .ToList();
                            var patchVals = tao.Values
                                .Where(td => td.ContainsKey(ak))
                                .Select(td => td[ak])
                                .ToList();
                            if (revVals.Count >= 2 && revVals.Distinct().Count() >= 2
                                && patchVals.Count >= 2 && patchVals.Distinct().Count() == 1)
                            {
                                violations.Add($"COLLAPSED_SCALING_ATTR:{entry.TitleZh}@{rev.StateKey}.{ak}");
                            }
                        }
                    }
                }

                // 若各品阶中文文案变化，则 Patch 中文文案必须含动态占位符 `{attr.` 或显式多品阶进度 `/`（严禁锁死青铜单值）
                if (rev.Tiers.Count >= 2)
                {
                    var distinctTierTips = rev.Tiers.Values
                        .Select(ts => string.Join("|", ts.ActiveTooltipsZh.Concat(ts.PassiveTooltipsZh)))
                        .Distinct(StringComparer.Ordinal)
                        .Count();
                    if (distinctTierTips >= 2)
                    {
                        var patchTips = (patch.ActiveTooltipsZh ?? Enumerable.Empty<string>())
                            .Concat(patch.PassiveTooltipsZh ?? Enumerable.Empty<string>())
                            .ToList();
                        if (patchTips.Count > 0 && !patchTips.Any(t => t.Contains('{') || t.Contains('/')))
                        {
                            violations.Add($"BRONZE_LOCKED_TIP:{entry.TitleZh}@{rev.StateKey}:{patchTips[0]}");
                        }
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, $"全库 4,622 升阶与线协议门禁发现 {violations.Count} 处违规，前 10 项: {string.Join(" | ", violations.Take(10))}");
    }

    // ── 4. Mod 工坊克隆非青铜起步原版卡（含「被绑架的牛」）直通 10 关铁闸门禁 ──

    [Fact]
    public void WorkshopClone_AbductedCow_AndNonBronzeVanillaCards_PassAllTenValidationGates()
    {
        var repo = Repo.Value;
        var loc = repo.Localization;

        // 覆盖群友点名的「被绑架的牛」（白银起步 + TActionCardTransformDestroyed + 牛肉干 SpawnContext + Aura 8/9）
        // 以及 6 张典型白银/黄金/钻石/传奇起步原版卡，同时显式注入旧版工坊自动定价误生成的空 Bronze 阶验证双端自愈。
        (string Guid, string Slug)[] vanillaTargets =
        [
            ("03f90f0b-088f-453d-bbf7-ebb5e777afe2", "abducted_cow_custom"),
            ("e6451368-8fdf-48ae-8369-cb09cca48749", "railgun_custom"),
            ("d903dda8-9c30-4325-a727-c885ad972025", "crook_custom"),
            ("fc01f3c3-5562-4616-aa12-005834d6647f", "skyscraper_custom"),
            ("e2d2ba81-18d9-42a4-bbcb-39d1a183e807", "bionic_arm_custom"),
            ("b2b2665e-6614-412b-8e49-dfa62fa5fe49", "lost_blade_custom"),
            ("82edae84-1f2a-4154-9273-b7274be2cf92", "dragonmelon_custom")
        ];

        const string modId = "triage-clone-check";
        var pkg = new ModPackage
        {
            Manifest = new ModManifest
            {
                Id = modId,
                Name = "工坊克隆验收包",
                Version = "1.0.0",
                Author = "triage"
            },
            RootDirectory = Path.Combine(Path.GetTempPath(), "bazaar_triage_clone_test")
        };

        foreach (var (guid, slug) in vanillaTargets)
        {
            var card = repo.GetCard(guid);
            Assert.NotNull(card);

            string titleZh = loc?.GetLocalizedTitle(card!) ?? card!.DisplayTitle;
            var activeTips = new List<string>();
            var passiveTips = new List<string>();
            if (card!.Localization?.Tooltips != null)
            {
                foreach (var tip in card.Localization.Tooltips)
                {
                    string txt = loc?.GetLocalizedText(tip.Content) ?? tip.Content?.Text ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(txt)) continue;
                    if (string.Equals(tip.TooltipType, "Passive", StringComparison.OrdinalIgnoreCase))
                        passiveTips.Add(txt);
                    else
                        activeTips.Add(txt);
                }
            }

            var tiers = card.Tiers != null
                ? card.Tiers.ToDictionary(
                    kv => kv.Key,
                    kv => new TierData
                    {
                        Attributes = new Dictionary<string, double>(kv.Value.Attributes, StringComparer.OrdinalIgnoreCase),
                        AbilityIds = new List<string>(kv.Value.AbilityIds),
                        AuraIds = new List<string>(kv.Value.AuraIds),
                        TooltipIds = new List<int>(kv.Value.TooltipIds)
                    },
                    StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase);

            // 模拟旧版工坊 applyStandardPricesToCard 误注入的仅含买卖价的空 Bronze 阶（低于 StartingTier）
            if (!tiers.ContainsKey("Bronze"))
            {
                tiers["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["BuyPrice"] = 4,
                        ["SellPrice"] = 2
                    },
                    AbilityIds = card.Abilities.Keys.ToList(),
                    AuraIds = card.Auras.Keys.ToList()
                };
            }

            var draft = new CustomCardDefinition
            {
                CustomId = $"{modId}:{slug}",
                Type = card.Type,
                Size = card.Size,
                StartingTier = card.StartingTier,
                SpawningEligibility = string.IsNullOrWhiteSpace(card.SpawningEligibility) ? "Always" : card.SpawningEligibility!,
                Heroes = card.Heroes.Count > 0 ? new List<string>(card.Heroes) : [HeroNames.Common],
                Tags = card.Tags.Where(CardTagContract.IsOfficialVisibleCardTag).ToList(),
                HiddenTags = new List<string>(card.HiddenTags),
                TitleZh = $"{titleZh}（改）",
                TitleEn = $"{card.InternalName} Custom",
                DescZh = $"基于原版「{titleZh}」克隆测试。",
                ActiveTooltipsZh = activeTips,
                PassiveTooltipsZh = passiveTips,
                Attributes = card.Attributes != null ? new Dictionary<string, double>(card.Attributes, StringComparer.OrdinalIgnoreCase) : null,
                Tiers = tiers,
                Enchantments = card.Enchantments,
                Abilities = new Dictionary<string, AbilityDefinition>(card.Abilities),
                Auras = new Dictionary<string, AuraDefinition>(card.Auras),
                Quests = card.Quests
            };
            draft.NormalizeTierBindings();
            pkg.Cards.Add(draft);
        }

        // 验证「被绑架的牛」克隆模板自动丢弃空 Bronze 阶、保留白银~传奇阶与 TActionCardTransformDestroyed，且 0 '?' 渲染
        var cowTpl = pkg.Cards[0].ToCardTemplate(modId);
        Assert.NotNull(cowTpl.Tiers);
        Assert.False(cowTpl.Tiers!.ContainsKey("Bronze"), "白银起步克隆卡不应被仅含买卖价的空 Bronze 阶污染");
        Assert.True(cowTpl.Tiers.ContainsKey("Silver") && cowTpl.Tiers.ContainsKey("Gold") && cowTpl.Tiers.ContainsKey("Diamond"));
        Assert.Contains(cowTpl.Abilities.Values, a => a.Action?.Type == "TActionCardTransformDestroyed");

        foreach (var (tier, expectedChargeSec) in new (CardTier, string)[]
        {
            (CardTier.Silver, "3"),
            (CardTier.Gold, "4"),
            (CardTier.Diamond, "5")
        })
        {
            var inst = new CardInstance(cowTpl, tier, enchantment: null, instanceId: $"cow_{tier}");
            var tips = TooltipFormatter.FormatTooltips(inst);
            Assert.NotEmpty(tips);
            foreach (var line in tips)
                Assert.DoesNotContain('?', line);
            string joined = string.Join(" | ", tips);
            Assert.Contains(expectedChargeSec, joined, StringComparison.Ordinal);
            Assert.Contains("2", joined, StringComparison.Ordinal);
        }

        // 全 10 关铁闸（静态 1~8 + 动态 10 场真战斗压测 9 + 隔离回归 10）必须 0 阻断错误通过！
        var report = ModValidator.RunTenGateValidation(
            pkg,
            allContextPackages: null,
            baseRepo: repo,
            combatMatches: 10,
            combatSeed: 20261216,
            runDynamicGates: true);
        var errors = report.Gates
            .SelectMany(g => g.Issues)
            .Where(i => i.Severity == ModValidationSeverity.Error)
            .Select(i => $"[G{i.GateId}:{i.Code}] {i.Message}")
            .ToList();
        Assert.True(report.Passed && errors.Count == 0,
            $"克隆非青铜起步卡（含被绑架的牛）10 关铁闸失败（{errors.Count} 错）：{string.Join(" | ", errors.Take(10))}");
    }

    // ── 5. 创意工坊变形/生成目标卡可视化选择器产出 JSON、三阶段自定义变形链（含 GuidOnly）与标签随机池全链路验证 ──

    [Fact]
    public void WorkshopTransform_ThreeStageCustomCardChain_AndTagPool_PassTenGates()
    {
        var repo = Repo.Value;
        const string modId = "triage-transform-chain";
        const string phase1Id = $"{modId}:sukuna_p1";
        const string phase2Id = $"{modId}:sukuna_p2";
        const string phase3Id = $"{modId}:sukuna_p3";
        const string spawnerId = $"{modId}:jerky_spawner";
        const string vanillaJerkyId = "bf480fe7-530e-4a33-b494-1cb9a841f996";

        var opts = GameDatabaseLoader.JsonOptions;

        // 1) 严格按照 studio-v14.js compileBuilderToRuleObject + buildSpawnContextRuleNode 产出的 JSON 结构反序列化
        var p1DestroyTransformAb = JsonSerializer.Deserialize<AbilityDefinition>($$"""
        {
          "id": "0",
          "activeIn": "HandOnly",
          "priority": "Medium",
          "trigger": {
            "$type": "TTriggerOnBeforeCardDestroyed",
            "subject": { "$type": "TTargetCardSelf" }
          },
          "action": {
            "$type": "TActionCardTransformDestroyed",
            "target": { "$type": "TTargetCardSelf" },
            "spawnContext": {
              "$type": "TSpawnContextQuery",
              "groups": [
                {
                  "$type": "TSpawnGroup",
                  "filters": [
                    { "$type": "TSpawnFilterIdList", "ids": ["{{phase2Id}}"] }
                  ],
                  "selectionMethod": "Random"
                }
              ],
              "selectionMethod": "Sequential",
              "limit": { "$type": "TFixedValue", "value": 1 },
              "behaviors": [
                { "$type": "TSpawnBehaviorAllowDuplicates", "allowDuplicates": true },
                { "$type": "TSpawnBehaviorIgnoreHero", "ignoreHero": true },
                { "$type": "TSpawnBehaviorInheritTier", "inherits": true },
                { "$type": "TSpawnBehaviorInheritEnchantment", "inherits": false }
              ]
            },
            "duration": { "$type": "TDeterminantDuration", "durationType": "UntilEndOfCombat" }
          }
        }
        """, opts)!;

        var p2DamageAb = JsonSerializer.Deserialize<AbilityDefinition>("""
        {
          "id": "0",
          "activeIn": "HandOnly",
          "priority": "Medium",
          "trigger": { "$type": "TTriggerOnCardFired" },
          "action": {
            "$type": "TActionPlayerDamage",
            "target": { "$type": "TTargetPlayerRelative", "targetMode": "Opponent" }
          }
        }
        """, opts)!;

        var p2DestroyTransformAb = JsonSerializer.Deserialize<AbilityDefinition>($$"""
        {
          "id": "1",
          "activeIn": "HandOnly",
          "priority": "Medium",
          "trigger": {
            "$type": "TTriggerOnBeforeCardDestroyed",
            "subject": { "$type": "TTargetCardSelf" }
          },
          "action": {
            "$type": "TActionCardTransformDestroyed",
            "target": { "$type": "TTargetCardSelf" },
            "spawnContext": {
              "$type": "TSpawnContextQuery",
              "groups": [
                {
                  "$type": "TSpawnGroup",
                  "filters": [
                    { "$type": "TSpawnFilterIdList", "ids": ["{{phase3Id}}"] }
                  ],
                  "selectionMethod": "Random"
                }
              ],
              "selectionMethod": "Sequential",
              "limit": { "$type": "TFixedValue", "value": 1 },
              "behaviors": [
                { "$type": "TSpawnBehaviorAllowDuplicates", "allowDuplicates": true },
                { "$type": "TSpawnBehaviorIgnoreHero", "ignoreHero": true },
                { "$type": "TSpawnBehaviorInheritTier", "inherits": true },
                { "$type": "TSpawnBehaviorInheritEnchantment", "inherits": false }
              ]
            },
            "duration": { "$type": "TDeterminantDuration", "durationType": "UntilEndOfCombat" }
          }
        }
        """, opts)!;

        // 阶段 3 发射时变形为“小型药水”随机池（验证 TSpawnFilterQuery + 单节点 ConstraintAnd 结构）
        var p3TagPoolTransformAb = JsonSerializer.Deserialize<AbilityDefinition>("""
        {
          "id": "0",
          "activeIn": "HandOnly",
          "priority": "Medium",
          "trigger": { "$type": "TTriggerOnCardFired" },
          "action": {
            "$type": "TActionCardTransform",
            "target": { "$type": "TTargetCardSelf" },
            "spawnContext": {
              "$type": "TSpawnContextQuery",
              "groups": [
                {
                  "$type": "TSpawnGroup",
                  "filters": [
                    {
                      "$type": "TSpawnFilterQuery",
                      "constraints": {
                        "$type": "ConstraintAnd",
                        "constraints": [
                          { "$type": "ConstraintCardType", "types": ["Item"], "isNot": false },
                          { "$type": "ConstraintTag", "tags": ["Potion"], "isNot": false },
                          { "$type": "ConstraintSize", "sizes": ["Small"], "isNot": false }
                        ]
                      }
                    }
                  ],
                  "selectionMethod": "Random"
                }
              ],
              "selectionMethod": "Sequential",
              "limit": { "$type": "TFixedValue", "value": 1 },
              "behaviors": [
                { "$type": "TSpawnBehaviorAllowDuplicates", "allowDuplicates": true },
                { "$type": "TSpawnBehaviorIgnoreHero", "ignoreHero": true },
                { "$type": "TSpawnBehaviorInheritTier", "inherits": true },
                { "$type": "TSpawnBehaviorInheritEnchantment", "inherits": false }
              ]
            },
            "duration": { "$type": "TDeterminantDuration", "durationType": "UntilEndOfCombat" }
          }
        }
        """, opts)!;

        // 每日开始生成 Custom_0 张原版「牛肉干」（验证 TActionGameSpawnCards + targetPlayer + Custom_0 动态数量）
        var jerkySpawnAb = JsonSerializer.Deserialize<AbilityDefinition>($$"""
        {
          "id": "0",
          "activeIn": "HandAndStash",
          "priority": "Medium",
          "trigger": { "$type": "TTriggerOnDayStarted" },
          "action": {
            "$type": "TActionGameSpawnCards",
            "targetPlayer": { "$type": "TTargetPlayerRelative", "targetMode": "Self" },
            "spawnContext": {
              "$type": "TSpawnContextQuery",
              "groups": [
                {
                  "$type": "TSpawnGroup",
                  "filters": [
                    { "$type": "TSpawnFilterIdList", "ids": ["{{vanillaJerkyId}}"] }
                  ],
                  "selectionMethod": "Random"
                }
              ],
              "selectionMethod": "Sequential",
              "limit": {
                "$type": "TReferenceValueCardAttribute",
                "attributeType": "Custom_0",
                "target": { "$type": "TTargetCardSelf" }
              },
              "behaviors": [
                { "$type": "TSpawnBehaviorAllowDuplicates", "allowDuplicates": true },
                { "$type": "TSpawnBehaviorIgnoreHero", "ignoreHero": true },
                { "$type": "TSpawnBehaviorInheritTier", "inherits": false },
                { "$type": "TSpawnBehaviorInheritEnchantment", "inherits": false }
              ]
            }
          }
        }
        """, opts)!;

        // 断言工坊 JSON 零未知属性，且 TSpawnFilterQuery 正确落入 GetSingleConstraint（ConstraintAnd -> 3 子约束）
        foreach (var ab in new[] { p1DestroyTransformAb, p2DestroyTransformAb, p3TagPoolTransformAb, jerkySpawnAb })
        {
            Assert.NotNull(ab.Action);
            Assert.True(ab.Action!.ExtensionData == null || ab.Action.ExtensionData.Count == 0,
                $"工坊动作节点存在未识别字段: {ab.Action.Type}");
            Assert.NotNull(ab.Action.SpawnContext);
            Assert.True(ab.Action.SpawnContext!.ExtensionData == null || ab.Action.SpawnContext.ExtensionData.Count == 0,
                $"工坊 SpawnContext 存在未识别字段: {ab.Action.Type}");
        }
        var qFilter = p3TagPoolTransformAb.Action!.SpawnContext!.Groups![0].Filters![0];
        var singleCons = qFilter.GetSingleConstraint(opts);
        Assert.NotNull(singleCons);
        Assert.Equal("ConstraintAnd", singleCons!.Type);
        Assert.Equal(3, singleCons.GetConstraintList(opts).Count);

        static Dictionary<string, TierData> BuildSimpleTiers(bool startSilver, double[] dmgs, double[]? custom0 = null)
        {
            string[] names = startSilver ? ["Silver", "Gold", "Diamond", "Legendary"] : ["Bronze", "Silver", "Gold", "Diamond"];
            double[] buy = startSilver ? [8, 16, 32, 48] : [4, 8, 16, 32];
            var dict = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Length; i++)
            {
                var attrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["BuyPrice"] = buy[i],
                    ["SellPrice"] = buy[i] / 2.0,
                    ["CooldownMax"] = 4000
                };
                if (dmgs.Length > i && dmgs[i] > 0) attrs["DamageAmount"] = dmgs[i];
                if (custom0 != null && custom0.Length > i) attrs["Custom_0"] = custom0[i];
                dict[names[i]] = new TierData { Attributes = attrs };
            }
            return dict;
        }

        var cardP1 = new CustomCardDefinition
        {
            CustomId = phase1Id,
            Type = "Item",
            Size = "Medium",
            StartingTier = "Silver",
            SpawningEligibility = "Always",
            Heroes = [HeroNames.Vanessa],
            Tags = ["Weapon"],
            TitleZh = "咒灵之器·一阶段",
            TitleEn = "Cursed Vessel I",
            DescZh = "被摧毁后在本场战斗中变形为二阶段。",
            ActiveTooltipsZh = ["造成 {attr.DamageAmount} 点伤害。"],
            PassiveTooltipsZh = ["当此物品被摧毁时，变形为「咒灵之器·二阶段」。"],
            Tiers = BuildSimpleTiers(startSilver: true, dmgs: [20, 40, 60, 90]),
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = p1DestroyTransformAb, ["1"] = p2DamageAb }
        };
        cardP1.NormalizeTierBindings();

        var cardP2 = new CustomCardDefinition
        {
            CustomId = phase2Id,
            Type = "Item",
            Size = "Medium",
            StartingTier = "Silver",
            SpawningEligibility = "GuidOnly",
            Heroes = [HeroNames.Vanessa],
            Tags = ["Weapon"],
            TitleZh = "咒灵之器·二阶段",
            TitleEn = "Cursed Vessel II",
            DescZh = "仅可由一阶段变形获得；再被摧毁时进入三阶段。",
            ActiveTooltipsZh = ["造成 {attr.DamageAmount} 点伤害。"],
            PassiveTooltipsZh = ["当此物品被摧毁时，变形为「咒灵之器·三阶段」。"],
            Tiers = BuildSimpleTiers(startSilver: true, dmgs: [40, 80, 120, 180]),
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = p2DamageAb, ["1"] = p2DestroyTransformAb }
        };
        cardP2.NormalizeTierBindings();

        var cardP3 = new CustomCardDefinition
        {
            CustomId = phase3Id,
            Type = "Item",
            Size = "Medium",
            StartingTier = "Silver",
            SpawningEligibility = "GuidOnly",
            Heroes = [HeroNames.Vanessa],
            Tags = ["Weapon"],
            TitleZh = "咒灵之器·三阶段",
            TitleEn = "Cursed Vessel III",
            DescZh = "触发后变形为 1 件随机小型药水。",
            ActiveTooltipsZh = ["将自身变形为 1 件随机小型药水。"],
            Tiers = BuildSimpleTiers(startSilver: true, dmgs: [60, 120, 180, 240]),
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = p3TagPoolTransformAb }
        };
        cardP3.NormalizeTierBindings();

        var cardSpawner = new CustomCardDefinition
        {
            CustomId = spawnerId,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            SpawningEligibility = "Always",
            Heroes = [HeroNames.Vanessa],
            Tags = ["Food"],
            TitleZh = "便携肉干盒",
            TitleEn = "Jerky Box",
            DescZh = "每天开始时生成若干份牛肉干。",
            PassiveTooltipsZh = ["每天开始时，获得 {attr.Custom_0} 份牛肉干。"],
            Tiers = BuildSimpleTiers(startSilver: false, dmgs: [], custom0: [1, 2, 3, 4]),
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = jerkySpawnAb }
        };
        cardSpawner.NormalizeTierBindings();

        var pkg = new ModPackage
        {
            Manifest = new ModManifest
            {
                Id = modId,
                Name = "三阶段变形与生卡链路测试",
                Version = "1.0.0",
                Author = "triage"
            },
            RootDirectory = Path.Combine(Path.GetTempPath(), "bazaar_triage_transform_chain_test"),
            Cards = { cardP1, cardP2, cardP3, cardSpawner }
        };

        // 2) 真引擎运行时行为验收（覆盖 SpawnQueryEngine 放行 IsCustomModCard 与 TSpawnFilterQuery.ConstraintAnd 严格约束）
        var overlayRepo = repo.CreateWithOverlay(additionalCards: pkg.Cards.Select(c => c.ToCardTemplate(modId)));
        var player = new PlayerState("triage_tr_p1", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var opp = new PlayerState("triage_tr_p2", "P2", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);

        var instP1 = new CardInstance(overlayRepo.GetCard(phase1Id)!, CardTier.Gold, enchantment: null, instanceId: "sk_p1");
        Assert.True(player.Hand.TryPlaceOrShift(instP1, 0));
        var combatCtx = new RuleExecutionContext(overlayRepo, RuleScope.InCombat, player, opp, new Random(20261217)) { SelfCard = instP1 };

        // 2.1 一阶段 -> 二阶段（GuidOnly 自定义卡 + 继承 Gold 品阶）
        instP1.IsDisabled = true;
        AbilityExecutor.ExecuteAction(p1DestroyTransformAb.Action!, instP1, combatCtx);
        Assert.True(instP1.IsTransformed, "一阶段执行 TActionCardTransformDestroyed 后应成功变形");
        var instP2 = player.Hand.Cards.FirstOrDefault(c => string.Equals(c.Template.Id, phase2Id, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(instP2);
        Assert.Equal(CardTier.Gold, instP2!.Tier);

        // 2.2 二阶段 -> 三阶段（连续链式变形）
        instP2.IsDisabled = true;
        combatCtx = combatCtx.WithCards(instP2, instP2, instP2);
        AbilityExecutor.ExecuteAction(p2DestroyTransformAb.Action!, instP2, combatCtx);
        Assert.True(instP2.IsTransformed, "二阶段执行 TActionCardTransformDestroyed 后应继续变形为三阶段");
        var instP3 = player.Hand.Cards.FirstOrDefault(c => string.Equals(c.Template.Id, phase3Id, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(instP3);
        Assert.Equal(CardTier.Gold, instP3!.Tier);

        // 2.3 三阶段 -> TSpawnFilterQuery（小型 + 药水随机池）
        combatCtx = combatCtx.WithCards(instP3, instP3, instP3);
        AbilityExecutor.ExecuteAction(p3TagPoolTransformAb.Action!, instP3, combatCtx);
        Assert.True(instP3.IsTransformed, "三阶段执行标签+尺寸随机池变形后应成功替换");
        var potionCard = player.Hand.Cards.FirstOrDefault(c => !string.Equals(c.Template.Id, phase3Id, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(potionCard);
        Assert.Equal("Item", potionCard!.Template.Type);
        Assert.Equal("Small", potionCard.Template.Size);
        Assert.Contains("Potion", potionCard.Template.Tags, StringComparer.OrdinalIgnoreCase);

        // 2.4 局外 TActionGameSpawnCards 生成 Custom_0（白银=2）张原版牛肉干
        var pSpawn = new PlayerState("triage_sp_p1", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var instSpawner = new CardInstance(overlayRepo.GetCard(spawnerId)!, CardTier.Silver, enchantment: null, instanceId: "jk_box");
        Assert.True(pSpawn.Hand.TryPlaceOrShift(instSpawner, 0));
        var oocCtx = new RuleExecutionContext(overlayRepo, RuleScope.OutOfCombat, pSpawn, null, new Random(20261217)) { SelfCard = instSpawner };
        AbilityExecutor.ExecuteAction(jerkySpawnAb.Action!, instSpawner, oocCtx);
        int jerkyCount = pSpawn.Hand.Cards.Concat(pSpawn.Stash.Cards)
            .Count(c => string.Equals(c.Template.Id, vanillaJerkyId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, jerkyCount);

        // 3) 全 10 关铁闸门禁（静态 1~8 + 动态 10 场真战斗压测 9 + 隔离回归 10）0 错误通过
        var report = ModValidator.RunTenGateValidation(
            pkg,
            allContextPackages: null,
            baseRepo: repo,
            combatMatches: 10,
            combatSeed: 20261217,
            runDynamicGates: true);
        var errors = report.Gates
            .SelectMany(g => g.Issues)
            .Where(i => i.Severity == ModValidationSeverity.Error)
            .Select(i => $"[G{i.GateId}:{i.Code}] {i.Message}")
            .ToList();
        Assert.True(report.Passed && errors.Count == 0,
            $"工坊三阶段变形链与标签随机池 10 关铁闸失败（{errors.Count} 错）：{string.Join(" | ", errors.Take(10))}");
    }
}
