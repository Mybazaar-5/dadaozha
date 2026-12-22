using System.Text.Json;
using System.Text.RegularExpressions;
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
        CardTier[] tiers = [CardTier.Bronze, CardTier.Silver, CardTier.Gold, CardTier.Diamond];

        // 基准对齐 seq=110 (20.1) 后，原 14.0~20.1 (seq 72..110) 归入 current，v111_20.2 成为可玩未来态
        var baseWaystones = repo.GetCard(waystonesId);
        Assert.NotNull(baseWaystones);
        Assert.NotNull(baseWaystones!.Quests);
        Assert.True(baseWaystones.Quests!.Count >= 1, "旅途石 current 基准应保留原生 Quests");
        var baseInst = new CardInstance(baseWaystones, CardTier.Bronze, enchantment: null, instanceId: "ws_current");
        Assert.Equal(1000.0, baseInst.GetAttribute("HasteAmount"));
        double[] expectedCurrentCd = [6000.0, 5000.0, 4000.0, 3000.0];
        for (int i = 0; i < tiers.Length; i++)
        {
            if (i > 0) baseInst.SetTier(tiers[i]);
            Assert.Equal(expectedCurrentCd[i], baseInst.GetAttribute("CooldownMax"));
            Assert.False(baseInst.HasAttribute("DamageAmount"), "旅途石 current 未完成任务前不应泄漏 DamageAmount");
            Assert.False(baseInst.HasAttribute("HealAmount"), "旅途石 current 未完成任务前不应泄漏 HealAmount");
            Assert.False(baseInst.HasAttribute("ShieldApplyAmount"), "旅途石 current 未完成任务前不应泄漏 ShieldApplyAmount");
        }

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

        // 3.2 仿生手臂（原 20.3 重做版已合入 S21 current）：白银/黄金/钻石 Custom_0 40/80/160，且左侧摆 2 件物品时实算伤害 80/160/320
        var pBionic = new PlayerState("triage_bionic", "P1", HeroNames.Dooley, 1000, unlockedHandSlots: 10);
        var fillerTpl = repo.GetCard("54f957f2-9522-486b-a7c6-bb234f74846c") ?? repo.AlwaysSpawnableItems[0];
        Assert.True(pBionic.Hand.TryPlaceOrShift(new CardInstance(fillerTpl, CardTier.Bronze, null, "left_1"), 0));
        Assert.True(pBionic.Hand.TryPlaceOrShift(new CardInstance(fillerTpl, CardTier.Bronze, null, "left_2"), 2));
        var armTpl = repo.GetCard("e2d2ba81-18d9-42a4-bbcb-39d1a183e807");
        Assert.NotNull(armTpl);
        var arm = new CardInstance(armTpl!, CardTier.Silver, null, "arm_1");
        Assert.True(pBionic.Hand.TryPlaceOrShift(arm, 4));

        AuraEngine.RecalculateAuras(pBionic, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(40.0, arm.GetAttribute("Custom_0"));
        Assert.Equal(80.0, arm.GetAttribute("DamageAmount"));

        arm.SetTier(CardTier.Gold);
        AuraEngine.RecalculateAuras(pBionic, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(80.0, arm.GetAttribute("Custom_0"));
        Assert.Equal(160.0, arm.GetAttribute("DamageAmount"));

        arm.SetTier(CardTier.Diamond);
        AuraEngine.RecalculateAuras(pBionic, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(160.0, arm.GetAttribute("Custom_0"));
        Assert.Equal(320.0, arm.GetAttribute("DamageAmount"));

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

        // Choker (e070f897) 原 20.3 版本已合入 S21 current（银/金/钻 Custom_1 为 3/4/5）
        var choker = new CardInstance(repo.GetCard("e070f897-18e6-4846-b744-01f96e906b1e")!, CardTier.Silver, null, "chk_1");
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

    // ── 6. 历史图鉴「当前版」与本地 GameData.db 全库 1,909 卡零错位 + 20.3 官服新版可执行门禁 ──

    [Fact]
    public void HistoricalBaselineAlignment_All1909CardsZeroDrift_AndFuture203Playable()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);
        Assert.Equal(1909, cat.CardCount);

        // 6.1 全库 1,909 张卡硬断言：每张卡有且仅有 1 个 IsCurrent=true（StateKey=="current"），
        // 且其起始品阶、尺寸、起始品阶冷却与本地 dist/data/GameData.db 100% 零错位
        var driftIssues = new List<string>();
        int futurePlayableCount = 0;

        foreach (var entry in cat.GetEntries())
        {
            Assert.True(cat.TryGetCardDetail(entry.TemplateId, out var detail) && detail != null);
            var baseCard = repo.GetCard(entry.TemplateId);
            Assert.NotNull(baseCard);

            var currentRevs = detail!.Revisions.Where(r => r.IsCurrent).ToList();
            if (currentRevs.Count != 1)
            {
                driftIssues.Add($"CURRENT_COUNT_{currentRevs.Count}:{entry.TitleZh}({entry.TemplateId})");
                continue;
            }
            var cur = currentRevs[0];
            if (!string.Equals(cur.StateKey, "current", StringComparison.OrdinalIgnoreCase))
                driftIssues.Add($"BAD_CUR_KEY:{entry.TitleZh}:{cur.StateKey}");
            if (!string.Equals(cur.StartingTier, baseCard!.StartingTier, StringComparison.OrdinalIgnoreCase))
                driftIssues.Add($"TIER_DRIFT:{entry.TitleZh}:hist={cur.StartingTier}!=db={baseCard.StartingTier}");
            if (!string.Equals(cur.Size, baseCard.Size, StringComparison.OrdinalIgnoreCase))
                driftIssues.Add($"SIZE_DRIFT:{entry.TitleZh}:hist={cur.Size}!=db={baseCard.Size}");

            string baseStartTier = string.IsNullOrWhiteSpace(baseCard.StartingTier) ? "Bronze" : baseCard.StartingTier;
            if (baseCard.Tiers != null
                && baseCard.Tiers.TryGetValue(baseStartTier, out var dbTier)
                && dbTier.Attributes.TryGetValue("CooldownMax", out double dbCd)
                && cur.Tiers.TryGetValue(baseStartTier, out var histTier)
                && histTier.Attributes.TryGetValue("CooldownMax", out double histCd)
                && Math.Abs(dbCd - histCd) > 1.0)
            {
                driftIssues.Add($"CD_DRIFT:{entry.TitleZh}:hist={histCd}!=db={dbCd}");
            }

            foreach (var rev in detail.Revisions)
            {
                if (!rev.IsCurrent && rev.FirstSeq > cur.LastSeq)
                {
                    futurePlayableCount++;
                    if (!rev.IsPlayable || !cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var fp) || fp == null)
                        driftIssues.Add($"FUTURE_UNPLAYABLE:{entry.TitleZh}@{rev.StateKey}");
                }
            }
        }

        Assert.True(driftIssues.Count == 0,
            $"历史图鉴当前版与 GameData.db 发现 {driftIssues.Count} 处错位，前 10 项: {string.Join(" | ", driftIssues.Take(10))}");
        // S21 正式库本身已是最新真源（seq=116），故不再存在晚于本地基线的未来版本，v20.0 成为经典旧版预设
        Assert.Equal(0, futurePlayableCount);

        // 6.2 经典大版本预设（如 v20.0）全部非空有效
        var preset200 = cat.ResolvePresetOverrides("20.0");
        Assert.NotNull(preset200);
        Assert.True(preset200!.Count >= 150, $"预期 v20.0 预设含 >= 150 张卡，实际 {preset200.Count}");
        const string microwaveId = "fcf57212-34e9-4049-b40c-751d18b1af40";
        Assert.True(preset200.TryGetValue(microwaveId, out var microOldStateKey));
        Assert.False(string.IsNullOrWhiteSpace(microOldStateKey));

        // 6.3 群友实报「微波炉」：S21 current 已合入白银 3s 重做版且真战斗可执行 TActionCardHeat，旧版 v89_17.0 仍保留为可勾选青铜历史态
        Assert.True(cat.TryGetCardDetail(microwaveId, out var microDetail) && microDetail != null);
        var microCur = microDetail!.Revisions.Single(r => r.IsCurrent);
        Assert.Equal("Silver", microCur.StartingTier);
        var microOldRev = microDetail.Revisions.Single(r => r.StateKey == "v89_17.0");
        Assert.False(microOldRev.IsCurrent);
        Assert.Equal("Bronze", microOldRev.StartingTier);

        var micro203Tpl = repo.GetCard(microwaveId)!;
        Assert.Equal("Silver", micro203Tpl.StartingTier);
        Assert.NotNull(micro203Tpl.Tiers);
        Assert.False(micro203Tpl.Tiers!.ContainsKey("Bronze"));
        Assert.Contains(micro203Tpl.Abilities.Values, a => a.Action?.Type == "TActionCardCharge");
        Assert.Contains(micro203Tpl.Abilities.Values, a =>
            a.Action?.Type == "TActionCardHeat"
            || (a.Action?.Type == "TActionCardModifyAttribute"
                && string.Equals(a.Action?.AttributeType, "Heated", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(micro203Tpl.Abilities.Values, a => a.Action?.Type == "TActionPlayerShieldApply");

        var microInst = new CardInstance(micro203Tpl, CardTier.Silver, enchantment: null, instanceId: "micro_203");
        // S21 微波炉实数据：白银 5s / 10 护盾，钻石 3s / 40 护盾
        Assert.Equal(5000.0, microInst.GetAttribute("CooldownMax"));
        Assert.Equal(1000.0, microInst.GetAttribute("ChargeAmount"));
        Assert.Equal(10.0, microInst.GetAttribute("ShieldApplyAmount"));
        var tipsSilver = TooltipFormatter.FormatTooltips(microInst);
        Assert.All(tipsSilver, line => Assert.DoesNotContain('?', line));
        Assert.Contains("10", string.Join(" | ", tipsSilver), StringComparison.Ordinal);

        microInst.SetTier(CardTier.Diamond);
        Assert.Equal(3000.0, microInst.GetAttribute("CooldownMax"));
        Assert.Equal(40.0, microInst.GetAttribute("ShieldApplyAmount"));
        var tipsDiamond = TooltipFormatter.FormatTooltips(microInst);
        Assert.All(tipsDiamond, line => Assert.DoesNotContain('?', line));
        Assert.Contains("40", string.Join(" | ", tipsDiamond), StringComparison.Ordinal);

        // 真战斗执行微波炉 20.3 的 TActionCardHeat：使相邻物品真实进入 Heated 状态
        var pMicro = new PlayerState("triage_micro", "P1", HeroNames.Jules, 1000, unlockedHandSlots: 10);
        var neighborTpl = repo.GetCard("54f957f2-9522-486b-a7c6-bb234f74846c") ?? repo.AlwaysSpawnableItems[0];
        var neighbor = new CardInstance(neighborTpl, CardTier.Bronze, enchantment: null, instanceId: "micro_nb");
        Assert.True(pMicro.Hand.TryPlaceOrShift(neighbor, 0));
        Assert.True(pMicro.Hand.TryPlaceOrShift(microInst, 2));
        Assert.False(neighbor.Heated);
        var heatAb = micro203Tpl.Abilities.Values.First(a =>
            a.Action?.Type == "TActionCardHeat"
            || (a.Action?.Type == "TActionCardModifyAttribute"
                && string.Equals(a.Action?.AttributeType, "Heated", StringComparison.OrdinalIgnoreCase)));
        var microCtx = new RuleExecutionContext(repo, RuleScope.InCombat, pMicro, null, new Random(20261217)) { SelfCard = microInst };
        AbilityExecutor.ExecuteAction(heatAb.Action!, microInst, microCtx);
        Assert.True(neighbor.Heated || neighbor.GetAttribute("Heated") > 0,
            "S21 微波炉执行加热动作后相邻物品应真实获得高温（Heated）状态");
    }

    // ── 7. 投矛器 [v10.0] 及全库 4,622 历史态动态缩放光环 0 退化门禁 ──────────

    [Fact]
    public void HistoricalScalingAuras_AtlatlAndAll4622States_NeverDegradeToFixedConstant()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        // 7.1 群友 v17.4 实报：投矛器（Atlatl）[v10.0] 及全部 5 个历史态按每 2 点伤害缩短 1% 冷却，106 伤害实际缩至 5.64s（而非退化为 1% → 11.88s）
        const string atlatlId = "b2681448-9dec-47c7-bb4f-58c51830735d";
        foreach (string sk in new[] { "v5_1.0.0", "v16_3.0.0", "v30_5.0.0", "v39_8.0", "v50_10.0" })
        {
            var tpl = LoadHistoricalTemplate(repo, cat, atlatlId, sk);
            var cdAura = tpl.Auras.Values.FirstOrDefault(a =>
                string.Equals(a.Action?.AttributeType, "PercentCooldownReduction", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(cdAura);
            var valNode = cdAura!.Action!.GetValueNode(GameDatabaseLoader.JsonOptions);
            Assert.NotNull(valNode);
            Assert.Equal("TReferenceValueCardAttribute", valNode!.Type);
            Assert.Equal("DamageAmount", valNode.AttributeType);
            Assert.NotNull(valNode.Modifier);
            Assert.Equal("Divide", valNode.Modifier!.ModifyMode);
        }

        var atlatl10Tpl = LoadHistoricalTemplate(repo, cat, atlatlId, "v50_10.0");
        var pAtlatl = new PlayerState("triage_atlatl", "P1", HeroNames.Pygmalien, 1000, unlockedHandSlots: 10);
        var atlatl = new CardInstance(atlatl10Tpl, CardTier.Silver, enchantment: null, instanceId: "atlatl_v10");
        Assert.True(pAtlatl.Hand.TryPlaceOrShift(atlatl, 0));
        AuraEngine.RecalculateAuras(pAtlatl, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(10.0, atlatl.GetAttribute("PercentCooldownReduction"));
        Assert.Equal(10800.0, atlatl.GetAttribute("CooldownMax")); // 20 伤害 → 10% 缩减 → 12000 * 0.9 = 10800ms

        // 复现玩家截图 106 伤害场景：应缩短 53% 冷却 → 5640ms（5.6s），绝非旧 Bug 的 11880ms（11.9s）
        atlatl.ModifyAttribute("DamageAmount", "Add", 86.0, permanent: true);
        AuraEngine.RecalculateAuras(pAtlatl, null, RuleScope.OutOfCombat, 2, 1, repo);
        Assert.Equal(53.0, atlatl.GetAttribute("PercentCooldownReduction"));
        Assert.Equal(5640.0, atlatl.GetAttribute("CooldownMax"));

        // 7.2 广告牌 v5_1.0.0：每 1 点价值缩短 1% 冷却
        var billboardTpl = LoadHistoricalTemplate(repo, cat, "18e2e46f-6419-44b3-80fa-11b13bc7b831", "v5_1.0.0");
        var pBill = new PlayerState("triage_billboard", "P1", HeroNames.Pygmalien, 1000, unlockedHandSlots: 10);
        var billboard = new CardInstance(billboardTpl, CardTier.Gold, enchantment: null, instanceId: "bill_v5");
        Assert.True(pBill.Hand.TryPlaceOrShift(billboard, 0));
        AuraEngine.RecalculateAuras(pBill, null, RuleScope.OutOfCombat, 5, 1, repo);
        double billSell0 = billboard.GetAttribute("SellPrice");
        Assert.Equal(billSell0, billboard.GetAttribute("PercentCooldownReduction"));
        billboard.ModifyAttribute("SellPrice", "Add", 18.0, permanent: true);
        AuraEngine.RecalculateAuras(pBill, null, RuleScope.OutOfCombat, 5, 1, repo);
        Assert.Equal(billSell0 + 18.0, billboard.GetAttribute("PercentCooldownReduction"));

        // 7.3 前置相邻计数（含牛津逗号列表）：远古标本 v54_11.0 每相邻水系/伙伴/遗物 -1s；黄油 v39_8.0 每相邻工具/食物 +1 多重
        var specimenTpl = LoadHistoricalTemplate(repo, cat, "a9c521c5-9f13-4bef-9866-671113e973b2", "v54_11.0");
        var pSpec = new PlayerState("triage_spec", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var friendCard = new CardInstance(repo.GetCard("00ab28d4-c3d2-420e-ba71-b88bc29f4834")!, CardTier.Bronze, null, "spec_friend");
        var specimen = new CardInstance(specimenTpl, CardTier.Gold, null, "spec_v54");
        var relicCard = new CardInstance(repo.GetCard("02859d88-e334-45a9-8483-597d744cb7c7")!, CardTier.Bronze, null, "spec_relic");
        Assert.True(pSpec.Hand.TryPlaceOrShift(specimen, 1));
        AuraEngine.RecalculateAuras(pSpec, null, RuleScope.OutOfCombat, 6, 1, repo);
        Assert.Equal(5000.0, specimen.GetAttribute("CooldownMax"));
        Assert.True(pSpec.Hand.TryPlaceOrShift(friendCard, 0));
        Assert.True(pSpec.Hand.TryPlaceOrShift(relicCard, 2));
        AuraEngine.RecalculateAuras(pSpec, null, RuleScope.OutOfCombat, 6, 1, repo);
        Assert.Equal(2000.0, specimen.GetAttribute("FlatCooldownReduction"));
        Assert.Equal(3000.0, specimen.GetAttribute("CooldownMax"));

        var butterTpl = LoadHistoricalTemplate(repo, cat, "63356fed-efeb-461b-a57d-e9d61c821bc8", "v39_8.0");
        var pButter = new PlayerState("triage_butter", "P1", HeroNames.Jules, 1000, unlockedHandSlots: 10);
        var toolCard = new CardInstance(repo.GetCard("004cb876-1ed2-4a4b-88d4-475cea76a03d")!, CardTier.Bronze, null, "but_tool");
        var butter = new CardInstance(butterTpl, CardTier.Bronze, null, "butter_v39");
        var foodCard = new CardInstance(repo.GetCard("08cf3497-3b38-48d6-bcbd-95c532397894")!, CardTier.Silver, null, "but_food");
        Assert.True(pButter.Hand.TryPlaceOrShift(toolCard, 0));
        Assert.True(pButter.Hand.TryPlaceOrShift(butter, 1));
        Assert.True(pButter.Hand.TryPlaceOrShift(foodCard, 2));
        AuraEngine.RecalculateAuras(pButter, null, RuleScope.OutOfCombat, 4, 1, repo);
        Assert.Equal(3.0, butter.GetAttribute("Multicast"));

        // 7.4 多分类存在各 +1 多重：旗舰 v5_1.0.0（Tool/Property/Friend/Ammo 4 分类各 +1，且全部 Target=Self、同分类不重复叠）
        var flagshipTpl = LoadHistoricalTemplate(repo, cat, "865a673a-beae-4f5c-b04a-dd3fd026bc6d", "v5_1.0.0");
        Assert.Equal(4, flagshipTpl.Auras.Count);
        Assert.All(flagshipTpl.Auras.Values, a => Assert.Equal("TTargetCardSelf", a.Action?.Target?.Type));
        var pFlag = new PlayerState("triage_flag", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var flagship = new CardInstance(flagshipTpl, CardTier.Silver, null, "flag_v5");
        Assert.True(pFlag.Hand.TryPlaceOrShift(flagship, 0));
        AuraEngine.RecalculateAuras(pFlag, null, RuleScope.OutOfCombat, 5, 1, repo);
        Assert.Equal(1.0, flagship.GetAttribute("Multicast"));
        Assert.True(pFlag.Hand.TryPlaceOrShift(new CardInstance(repo.GetCard("004cb876-1ed2-4a4b-88d4-475cea76a03d")!, CardTier.Bronze, null, "fl_tool1"), 3));
        Assert.True(pFlag.Hand.TryPlaceOrShift(new CardInstance(repo.GetCard("004cb876-1ed2-4a4b-88d4-475cea76a03d")!, CardTier.Bronze, null, "fl_tool2"), 4));
        AuraEngine.RecalculateAuras(pFlag, null, RuleScope.OutOfCombat, 5, 1, repo);
        Assert.Equal(2.0, flagship.GetAttribute("Multicast")); // 2 张 Tool 只按 1 类计 +1
        Assert.True(pFlag.Hand.TryPlaceOrShift(new CardInstance(repo.GetCard("0152f1f7-1efd-40de-8de3-fdf936d793ed")!, CardTier.Bronze, null, "fl_prop"), 5));
        Assert.True(pFlag.Hand.TryPlaceOrShift(new CardInstance(repo.GetCard("00ab28d4-c3d2-420e-ba71-b88bc29f4834")!, CardTier.Bronze, null, "fl_friend"), 6));
        Assert.True(pFlag.Hand.TryPlaceOrShift(new CardInstance(repo.GetCard("0fc3f9d6-01ce-4793-8ece-b0e05ef6441e")!, CardTier.Bronze, null, "fl_ammo"), 7));
        AuraEngine.RecalculateAuras(pFlag, null, RuleScope.OutOfCombat, 5, 1, repo);
        Assert.Equal(5.0, flagship.GetAttribute("Multicast")); // 4 类齐全 → 1 + 4 = 5

        // 7.5 饭团机 v102_19.0 & 负能阻断目镜 v102_19.0：0 假 SellPrice 光环，最高价值物品每 10 点 +1 多重
        var riceTpl = LoadHistoricalTemplate(repo, cat, "6508a7c7-c5f1-445a-a822-da9c2ed10455", "v102_19.0");
        var badbTpl = LoadHistoricalTemplate(repo, cat, "f049db80-1976-4767-8016-4680c8c56a9f", "v102_19.0");
        Assert.Single(riceTpl.Auras);
        Assert.Single(badbTpl.Auras);
        Assert.DoesNotContain(riceTpl.Auras.Values, a => string.Equals(a.Action?.AttributeType, "SellPrice", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(badbTpl.Auras.Values, a => string.Equals(a.Action?.AttributeType, "SellPrice", StringComparison.OrdinalIgnoreCase));

        var pRice = new PlayerState("triage_rice", "P1", HeroNames.Pygmalien, 1000, unlockedHandSlots: 10);
        var rice = new CardInstance(riceTpl, CardTier.Silver, null, "rice_v102");
        var highValCard = new CardInstance(repo.GetCard("0152f1f7-1efd-40de-8de3-fdf936d793ed")!, CardTier.Bronze, null, "rice_hv");
        highValCard.ModifyAttribute("SellPrice", "Set", 30.0, permanent: true);
        Assert.True(pRice.Hand.TryPlaceOrShift(rice, 0));
        Assert.True(pRice.Hand.TryPlaceOrShift(highValCard, 2));
        AuraEngine.RecalculateAuras(pRice, null, RuleScope.OutOfCombat, 7, 1, repo);
        Assert.Equal(4.0, rice.GetAttribute("Multicast")); // 基础 1 + 30/10 = 4

        // 7.6 食蕉臂 右（原 20.2 版本已合入 S21 current）：敌方每损失 20% 生命值阶梯 +1 多重
        var banTpl = repo.GetCard("9fadfce7-c118-48a2-81ea-0d64e3e16756")!;
        Assert.Equal(4, banTpl.Auras.Count);
        var pBan = new PlayerState("triage_ban_p1", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var oppBan = new PlayerState("triage_ban_p2", "P2", HeroNames.Pygmalien, 1000, unlockedHandSlots: 10);
        var banInst = new CardInstance(banTpl, CardTier.Legendary, null, "ban_202");
        Assert.True(pBan.Hand.TryPlaceOrShift(banInst, 0));
        AuraEngine.RecalculateAuras(pBan, oppBan, RuleScope.InCombat, 10, 1, repo);
        double banFullHpMulti = banInst.GetAttribute("Multicast");
        oppBan.CurrentHealth = 500; // 损失 50% → 命中 <=0.8 与 <=0.6 两条 (+2)
        AuraEngine.RecalculateAuras(pBan, oppBan, RuleScope.InCombat, 10, 1, repo);
        Assert.Equal(banFullHpMulti + 2.0, banInst.GetAttribute("Multicast"));
        oppBan.CurrentHealth = 150; // 损失 85% → 命中全部 4 条 (+4)
        AuraEngine.RecalculateAuras(pBan, oppBan, RuleScope.InCombat, 10, 1, repo);
        Assert.Equal(banFullHpMulti + 4.0, banInst.GetAttribute("Multicast"));

        // 7.7 简易板甲 v5_1.0.0：每 4/3/2 金币给护盾物品 +1 护盾，随品阶除数缩放
        var plateTpl = LoadHistoricalTemplate(repo, cat, "1d0b3080-14a8-41c5-9449-9b48f46d4726", "v5_1.0.0");
        var pPlate = new PlayerState("triage_plate", "P1", HeroNames.Pygmalien, 1000, unlockedHandSlots: 10) { Gold = 40 };
        var plate = new CardInstance(plateTpl, CardTier.Silver, null, "plate_v5");
        var shieldItem = new CardInstance(repo.GetCard("02d7a406-a6eb-4b46-8975-1f69b0fde428")!, CardTier.Bronze, null, "plate_sh");
        Assert.True(pPlate.Hand.TryPlaceOrShift(plate, 0));
        Assert.True(pPlate.Hand.TryPlaceOrShift(shieldItem, 2));
        AuraEngine.RecalculateAuras(pPlate, null, RuleScope.OutOfCombat, 5, 1, repo);
        Assert.Equal(35.0, shieldItem.GetAttribute("ShieldApplyAmount")); // 25 + 40/4 = 35
        plate.SetTier(CardTier.Diamond);
        AuraEngine.RecalculateAuras(pPlate, null, RuleScope.OutOfCombat, 5, 1, repo);
        Assert.Equal(45.0, shieldItem.GetAttribute("ShieldApplyAmount")); // 25 + 40/2 = 45

        // 7.8 全库 4,622 可玩历史态永久门禁：禁止任何 HistAura_* 动态缩放句式退化为无前置死常数 TFixedValue
        var degraded = new List<string>();
        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch?.AurasOverride == null) continue;
                foreach (var (aid, au) in patch.AurasOverride)
                {
                    if (au?.InternalName == null || !au.InternalName.StartsWith("HistAura_", StringComparison.Ordinal))
                        continue;
                    string desc = au.InternalDescription ?? string.Empty;
                    if (!desc.Contains("for every", StringComparison.OrdinalIgnoreCase)
                        && !desc.Contains("for each", StringComparison.OrdinalIgnoreCase)
                        && !desc.Contains("per ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var vNode = au.Action?.GetValueNode(GameDatabaseLoader.JsonOptions);
                    if (vNode == null || !string.Equals(vNode.Type, "TFixedValue", StringComparison.Ordinal))
                        continue;
                    int multiPrereqGroup = patch.AurasOverride.Values.Count(o =>
                        o != null
                        && string.Equals(o.InternalDescription, desc, StringComparison.Ordinal)
                        && o.Prerequisites is { Count: > 0 });
                    if (multiPrereqGroup >= 2)
                        continue;
                    degraded.Add($"{entry.TitleZh}({entry.TemplateId})@{rev.StateKey}[{aid}]:{desc}");
                }
            }
        }
        Assert.True(degraded.Count == 0,
            $"全库扫描发现 {degraded.Count} 条动态光环退化为死常数 TFixedValue：{string.Join(" | ", degraded.Take(10))}");
    }

    // ── 8. 自由落体模拟器 [v18.0] 飞行切换与全库 4,622 态 "this and adjacent" / "start or stop Flying" 门禁 ──

    [Fact]
    public void HistoricalFlyingToggle_AndThisAndAdjacent_NeverDropSelfOrStopFlying()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        // 8.1 群友 v17.5 实报（B240）：自由落体模拟器 [v18.0]（"This and adjacent items start or stop Flying"）
        //     必须编译为 TActionCardFlyingToggle + TTargetCardPositional(Neighbor, IncludeOrigin=true)，
        //     真战斗中第 1 次触发同时让自身与左右相邻物品起飞、第 2 次触发同时让三者降落，且不影响非相邻物品。
        const string freefallId = "62b6d48b-90e5-41a8-8fa1-aa6ba11a7303";
        var freefallTpl = LoadHistoricalTemplate(repo, cat, freefallId, "v95_18.0");
        Assert.True(freefallTpl.Abilities.TryGetValue("0", out var ffAb) && ffAb?.Action != null);
        Assert.Equal("TActionCardFlyingToggle", ffAb!.Action!.Type);
        Assert.Equal("TTargetCardPositional", ffAb.Action.Target?.Type);
        Assert.Equal("Neighbor", ffAb.Action.Target?.TargetMode);
        Assert.True(ffAb.Action.Target?.IncludeOrigin == true, "自由落体模拟器 v18.0 必须设置 IncludeOrigin=true 以包含自身");

        var pFly = new PlayerState("triage_freefall", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var leftNb = new CardInstance(repo.GetCard("004cb876-1ed2-4a4b-88d4-475cea76a03d")!, CardTier.Bronze, null, "ff_left");
        var freefall = new CardInstance(freefallTpl, CardTier.Bronze, null, "ff_self");
        var rightNb = new CardInstance(repo.GetCard("00ab28d4-c3d2-420e-ba71-b88bc29f4834")!, CardTier.Bronze, null, "ff_right");
        var farCard = new CardInstance(repo.GetCard("0152f1f7-1efd-40de-8de3-fdf936d793ed")!, CardTier.Bronze, null, "ff_far");
        Assert.True(pFly.Hand.TryPlaceOrShift(leftNb, 0));
        Assert.True(pFly.Hand.TryPlaceOrShift(freefall, 1)); // Medium 占 1..2 槽
        Assert.True(pFly.Hand.TryPlaceOrShift(rightNb, 3));
        Assert.True(pFly.Hand.TryPlaceOrShift(farCard, 5));

        Assert.False(leftNb.IsFlying);
        Assert.False(freefall.IsFlying);
        Assert.False(rightNb.IsFlying);
        Assert.False(farCard.IsFlying);

        var flyCtx = new RuleExecutionContext(repo, RuleScope.InCombat, pFly, null, new Random(20261218)) { SelfCard = freefall };
        // 第 1 次触发：自身与左右相邻物品全部开始飞行（非相邻保持未飞）
        AbilityExecutor.ExecuteAction(ffAb.Action!, freefall, flyCtx);
        Assert.True(freefall.IsFlying, "自由落体模拟器第 1 次触发后自身应开始飞行");
        Assert.True(leftNb.IsFlying, "自由落体模拟器第 1 次触发后左邻物品应开始飞行");
        Assert.True(rightNb.IsFlying, "自由落体模拟器第 1 次触发后右邻物品应开始飞行");
        Assert.False(farCard.IsFlying, "非相邻物品不应被自由落体模拟器影响");

        // 第 2 次触发：自身与左右相邻物品全部停止飞行
        AbilityExecutor.ExecuteAction(ffAb.Action!, freefall, flyCtx);
        Assert.False(freefall.IsFlying, "自由落体模拟器第 2 次触发后自身应停止飞行");
        Assert.False(leftNb.IsFlying, "自由落体模拟器第 2 次触发后左邻物品应停止飞行");
        Assert.False(rightNb.IsFlying, "自由落体模拟器第 2 次触发后右邻物品应停止飞行");
        Assert.False(farCard.IsFlying);

        // 8.2 磁力护盾（MagShield）全部 3 个历史态："Your other items start or stop Flying" 必须编译为 TActionCardFlyingToggle
        const string magShieldId = "c8e95316-8a46-43cd-8fc7-09ce609e8b38";
        foreach (string sk in new[] { "v30_5.0.0", "v35_7.0", "v66_13.0" })
        {
            var magTpl = LoadHistoricalTemplate(repo, cat, magShieldId, sk);
            Assert.True(magTpl.Abilities.TryGetValue("0", out var magAb) && magAb?.Action != null);
            Assert.Equal("TActionCardFlyingToggle", magAb!.Action!.Type);
        }

        // 8.3 全库其余 4 张 "this and adjacent" 历史卡（Gamma Ray / Omega Ray / Kusarigama / Ulu Knife）共 15 态均须 IncludeOrigin=true
        var thisAndAdjChecks = new (string Guid, string[] States)[]
        {
            ("0229faa7-2eec-4746-9134-ade4f3aebe45", ["v5_1.0.0", "v30_5.0.0", "v32_6.0", "v66_13.0"]),  // Gamma Ray
            ("c1c4f8fc-548d-4ae6-bfca-1c7ea2aca212", ["v5_1.0.0", "v30_5.0.0", "v32_6.0", "v66_13.0"]),  // Omega Ray
            ("cae6a187-7e4e-40fb-989b-4b84d59bda24", ["v16_3.0.0", "v26_4.0.0h3", "v32_6.0", "v59_12.0"]), // Kusarigama
            ("e01e1043-3417-40f6-953e-d6a7357f2168", ["v39_8.0", "v41_8.0h2", "v54_11.0"])                // Ulu Knife
        };
        foreach (var (gid, states) in thisAndAdjChecks)
        {
            foreach (string sk in states)
            {
                var tpl = LoadHistoricalTemplate(repo, cat, gid, sk);
                Assert.True(tpl.Abilities.TryGetValue("1", out var ab1) && ab1?.Action?.Target != null, $"{gid}@{sk} 缺少 Ab[1] 目标");
                Assert.Equal("TTargetCardPositional", ab1!.Action!.Target!.Type);
                Assert.Equal("Neighbor", ab1.Action.Target.TargetMode);
                Assert.True(ab1.Action.Target.IncludeOrigin == true, $"{gid}@{sk} 的 'this and adjacent' 必须设置 IncludeOrigin=true");
            }
        }

        // 真战斗执行乌鲁刀（Ulu Knife）v39_8.0 被动：触发后自身与左右相邻物品同步获得 +10 暴击率，非相邻不变
        var uluTpl = LoadHistoricalTemplate(repo, cat, "e01e1043-3417-40f6-953e-d6a7357f2168", "v39_8.0");
        var pUlu = new PlayerState("triage_ulu", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        var uluLeft = new CardInstance(repo.GetCard("004cb876-1ed2-4a4b-88d4-475cea76a03d")!, CardTier.Bronze, null, "ulu_l");
        var uluSelf = new CardInstance(uluTpl, CardTier.Bronze, null, "ulu_s");
        var uluRight = new CardInstance(repo.GetCard("00ab28d4-c3d2-420e-ba71-b88bc29f4834")!, CardTier.Bronze, null, "ulu_r");
        var uluFar = new CardInstance(repo.GetCard("0152f1f7-1efd-40de-8de3-fdf936d793ed")!, CardTier.Bronze, null, "ulu_f");
        Assert.True(pUlu.Hand.TryPlaceOrShift(uluLeft, 0));
        Assert.True(pUlu.Hand.TryPlaceOrShift(uluSelf, 1));
        Assert.True(pUlu.Hand.TryPlaceOrShift(uluRight, 2));
        Assert.True(pUlu.Hand.TryPlaceOrShift(uluFar, 4));

        double cL0 = uluLeft.GetAttribute("CritChance");
        double cS0 = uluSelf.GetAttribute("CritChance");
        double cR0 = uluRight.GetAttribute("CritChance");
        double cF0 = uluFar.GetAttribute("CritChance");
        var uluCtx = new RuleExecutionContext(repo, RuleScope.InCombat, pUlu, null, new Random(20261218)) { SelfCard = uluSelf };
        AbilityExecutor.ExecuteAction(uluTpl.Abilities["1"].Action!, uluSelf, uluCtx);
        Assert.Equal(cL0 + 10.0, uluLeft.GetAttribute("CritChance"));
        Assert.Equal(cS0 + 10.0, uluSelf.GetAttribute("CritChance"));
        Assert.Equal(cR0 + 10.0, uluRight.GetAttribute("CritChance"));
        Assert.Equal(cF0, uluFar.GetAttribute("CritChance"));

        // 8.4 降落伞（Parachute）全 6 态（含防跨卡误借 Daggerwing 伤害的 v72/v89）与匕首翼（Daggerwing）2 态：
        //     "When your items start or stop Flying" 必须编译为 TTriggerOr([StartedFlying, StoppedFlying])
        const string parachuteId = "0eda3b66-76dc-4a45-b3b7-5bb12d26c655";
        foreach (string sk in new[] { "v30_5.0.0", "v31_5.1", "v35_7.0", "v66_13.0", "v72_14.0", "v89_17.0" })
        {
            var pTpl = LoadHistoricalTemplate(repo, cat, parachuteId, sk);
            Assert.True(pTpl.Abilities.TryGetValue("0", out var pAb0) && pAb0?.Trigger != null && pAb0.Action != null);
            Assert.Equal("TTriggerOr", pAb0!.Trigger!.Type);
            var subTypes = (pAb0.Trigger.Triggers ?? []).Select(t => t.Type ?? string.Empty).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("TTriggerOnCardStartedFlying", subTypes);
            Assert.Contains("TTriggerOnCardStoppedFlying", subTypes);
            Assert.Equal("RegenApplyAmount", pAb0.Action!.AttributeType);
        }

        const string daggerwingId = "2ed1cf1e-8b89-490d-8ae8-7ea0662a4334";
        foreach (string sk in new[] { "v30_5.0.0", "v39_8.0" })
        {
            var dTpl = LoadHistoricalTemplate(repo, cat, daggerwingId, sk);
            Assert.True(dTpl.Abilities.TryGetValue("1", out var dAb1) && dAb1?.Trigger != null);
            Assert.Equal("TTriggerOr", dAb1!.Trigger!.Type);
            var subTypes = (dAb1.Trigger.Triggers ?? []).Select(t => t.Type ?? string.Empty).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("TTriggerOnCardStartedFlying", subTypes);
            Assert.Contains("TTriggerOnCardStoppedFlying", subTypes);
        }

        // 8.5 全库 4,622 可玩历史态永久门禁：
        //     0 条 "start or stop flying" 动作漏编译为 TActionCardFlyingToggle；
        //     0 条 "when ... start or stop flying" 触发器缺失双向 TTriggerOr；
        //     0 条 "this/it and adjacent" 历史动作或光环丢失 IncludeOrigin=true。
        var triggerPrefixRegex = new Regex(@"^(?:when|at|if|the first)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var thisAndAdjRegex = new Regex(@"\b(?:this(?:\s+item)?|it(?:self)?)\s+and\s+adjacent\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static void CollectActionTypes(RuleNode? node, HashSet<string> types)
        {
            if (node == null) return;
            if (!string.IsNullOrEmpty(node.Type)) types.Add(node.Type);
            if (node.Actions != null)
            {
                foreach (var sub in node.Actions) CollectActionTypes(sub, types);
            }
        }

        static void CollectPositionalTargets(RuleNode? node, List<RuleNode> targets)
        {
            if (node == null) return;
            if (string.Equals(node.Type, "TTargetCardPositional", StringComparison.Ordinal))
                targets.Add(node);
            if (node.Target != null) CollectPositionalTargets(node.Target, targets);
            if (node.Actions != null)
            {
                foreach (var sub in node.Actions) CollectPositionalTargets(sub, targets);
            }
        }

        var violations = new List<string>();
        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null) continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null) continue;

                if (patch.AbilitiesOverride != null)
                {
                    foreach (var (aid, ab) in patch.AbilitiesOverride)
                    {
                        if (ab == null) continue;
                        string desc = (ab.InternalDescription ?? string.Empty).ToLowerInvariant();
                        int commaIdx = desc.IndexOf(',');
                        string head = commaIdx >= 0 ? desc[..commaIdx] : string.Empty;
                        string body = (commaIdx >= 0 && triggerPrefixRegex.IsMatch(desc)) ? desc[(commaIdx + 1)..] : desc;

                        if (body.Contains("start", StringComparison.Ordinal)
                            && body.Contains("stop", StringComparison.Ordinal)
                            && body.Contains("flying", StringComparison.Ordinal))
                        {
                            var actTypes = new HashSet<string>(StringComparer.Ordinal);
                            CollectActionTypes(ab.Action, actTypes);
                            if (!actTypes.Contains("TActionCardFlyingToggle"))
                                violations.Add($"FLY_ACT:{entry.TitleZh}@{rev.StateKey}[{aid}]");
                        }

                        if (head.Contains("start", StringComparison.Ordinal)
                            && head.Contains("stop", StringComparison.Ordinal)
                            && head.Contains("flying", StringComparison.Ordinal))
                        {
                            bool okTrig = string.Equals(ab.Trigger?.Type, "TTriggerOr", StringComparison.Ordinal)
                                && (ab.Trigger?.Triggers?.Any(t => t.Type == "TTriggerOnCardStartedFlying") ?? false)
                                && (ab.Trigger?.Triggers?.Any(t => t.Type == "TTriggerOnCardStoppedFlying") ?? false);
                            if (!okTrig)
                                violations.Add($"FLY_TRIG:{entry.TitleZh}@{rev.StateKey}[{aid}]");
                        }

                        if (thisAndAdjRegex.IsMatch(body)
                            && (ab.InternalName ?? string.Empty).StartsWith("HistAbility_", StringComparison.Ordinal))
                        {
                            var posTargets = new List<RuleNode>();
                            CollectPositionalTargets(ab.Action, posTargets);
                            if (posTargets.Count == 0 || posTargets.Any(t => t.IncludeOrigin != true))
                                violations.Add($"THIS_ADJ_AB:{entry.TitleZh}@{rev.StateKey}[{aid}]");
                        }
                    }
                }

                if (patch.AurasOverride != null)
                {
                    foreach (var (aid, au) in patch.AurasOverride)
                    {
                        if (au == null) continue;
                        string desc = au.InternalDescription ?? string.Empty;
                        if (thisAndAdjRegex.IsMatch(desc))
                        {
                            var posTargets = new List<RuleNode>();
                            CollectPositionalTargets(au.Action, posTargets);
                            if (posTargets.Count == 0 || posTargets.Any(t => t.IncludeOrigin != true))
                                violations.Add($"THIS_ADJ_AU:{entry.TitleZh}@{rev.StateKey}[{aid}]");
                        }
                    }
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"全库 4,622 飞行切换与 'this and adjacent' 门禁发现 {violations.Count} 处违规：{string.Join(" | ", violations.Take(10))}");
    }

    // ── 9. BUG-N05：烧钱炉（Money Furnace）13.0 三任务重做版 + 全库非任务历史态零任务串味门禁 ──

    [Fact]
    public void MoneyFurnace13_0_ThreeQuests_AndFullDbHistoricalQuestHygiene()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        const string moneyFurnaceId = "7153afb9-c4c6-4449-8d70-d1b88fc86c1a";
        const string spareChangeId = "f212afe2-08d1-40e3-978b-762d345bc7e5";
        const string valpakId = "e3b894b0-a078-4b1d-8793-ac6459a8361a";
        const string econSeminarId = "9d0370fc-f091-4483-9e18-bde61a02212f";
        const string briefcaseId = "0c99ece6-4aa5-40ac-a663-dc81df03a694";

        Assert.True(cat.TryGetCardDetail(moneyFurnaceId, out var mfDetail) && mfDetail != null);

        // 9.1 烧钱炉早于 13.0 的三个非任务历史态（v16_3.0.0 / v25_4.0.0h2 / v39_8.0）：
        //     图鉴 Tiers 与补丁文案均严禁被 14.0+/20.3 任务文案串味，且 Patch.ClearQuests=true 同步剥离 Quests 与 HiddenTags["Quest"]
        foreach (string sk in new[] { "v16_3.0.0", "v25_4.0.0h2", "v39_8.0" })
        {
            var rev = mfDetail!.Revisions.FirstOrDefault(r => string.Equals(r.StateKey, sk, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(rev);
            foreach (var ts in rev!.Tiers.Values)
            {
                var allRevTips = ts.ActiveTooltipsZh.Concat(ts.PassiveTooltipsZh)
                    .Concat(ts.ActiveTooltipsEn).Concat(ts.PassiveTooltipsEn);
                Assert.DoesNotContain(allRevTips, t =>
                    t.Contains("【任务】", StringComparison.Ordinal)
                    || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase)
                    || t.Contains("大巴扎嘉年华", StringComparison.Ordinal)
                    || t.Contains("5位商人", StringComparison.Ordinal)
                    || t.Contains("BazaarCON", StringComparison.OrdinalIgnoreCase)
                    || t.Contains("5 Merchants", StringComparison.OrdinalIgnoreCase));
            }

            Assert.True(cat.TryBuildPatch(moneyFurnaceId, sk, out var patch) && patch != null);
            Assert.True(patch!.ClearQuests, $"烧钱炉 {sk} 为非任务早期版，必须显式 ClearQuests=true");
            Assert.Null(patch.QuestsOverride);

            var tpl = LoadHistoricalTemplate(repo, cat, moneyFurnaceId, sk);
            Assert.Null(tpl.Quests);
            Assert.DoesNotContain("Quest", tpl.HiddenTags, StringComparer.OrdinalIgnoreCase);

            // 隔离加载进 ModRegistry 后 VisualBinding.ClearQuests 必须透传为 true
            var pkg = cat.BuildVirtualModPackage(new Dictionary<string, string> { [moneyFurnaceId] = sk }, repo);
            Assert.NotNull(pkg);
            var isoReg = ModRegistry.CreateIsolated(repo);
            var rep = isoReg.LoadPackages(new[] { pkg! }, $"<mf-{sk}>");
            Assert.False(rep.HasErrors, $"烧钱炉 {sk} 虚拟包加载报错: {string.Join("; ", rep.Issues.Select(i => i.Message))}");
            Assert.True(isoReg.VisualBindingsByCustomId.TryGetValue(moneyFurnaceId, out var vb) && vb != null && vb.ClearQuests);
        }

        // v25_4.0.0h2 与 v39_8.0 的「造成灼烧，等量于此物品价值」光环必须真实工作（BurnApplyAmount == SellPrice）
        foreach (string sk in new[] { "v25_4.0.0h2", "v39_8.0" })
        {
            var oldMfTpl = LoadHistoricalTemplate(repo, cat, moneyFurnaceId, sk);
            var pOld = new PlayerState($"triage_mf_{sk}", "P1", HeroNames.Pygmalien, 1000, unlockedHandSlots: 10);
            var oldMf = new CardInstance(oldMfTpl, CardTier.Silver, null, $"mf_{sk}");
            Assert.True(pOld.Hand.TryPlaceOrShift(oldMf, 0));
            AuraEngine.RecalculateAuras(pOld, null, RuleScope.OutOfCombat, 4, 1, repo);
            Assert.True(oldMf.GetAttribute("BurnApplyAmount") >= oldMf.GetAttribute("SellPrice") && oldMf.GetAttribute("BurnApplyAmount") > 0,
                $"烧钱炉 {sk} 灼烧光环应同步自身价值，实际 Burn={oldMf.GetAttribute("BurnApplyAmount")}, SellPrice={oldMf.GetAttribute("SellPrice")}");
        }

        // 9.2 烧钱炉 13.0 三任务重做态（v66_13.0）：
        //     - 图鉴 Tiers 精确展示 13.0 三条任务（达到 300+ 价值 -> -3s 冷却、瓦尔帕克、经济研讨会），绝无 20.3 大巴扎嘉年华/5 商人串味
        //     - Patch.QuestsOverride 包含完整 3 条可执行 QuestDefinition，满足 300+ 价值后局外与战斗 CooldownMax 均真实由 7000ms 降至 4000ms
        var mf13Rev = mfDetail!.Revisions.FirstOrDefault(r => string.Equals(r.StateKey, "v66_13.0", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(mf13Rev);
        Assert.Equal("Bronze", mf13Rev!.StartingTier);
        var mf13BronzeTipsZh = mf13Rev.Tiers["Bronze"].ActiveTooltipsZh.Concat(mf13Rev.Tiers["Bronze"].PassiveTooltipsZh).ToList();
        var mf13BronzeTipsEn = mf13Rev.Tiers["Bronze"].ActiveTooltipsEn.Concat(mf13Rev.Tiers["Bronze"].PassiveTooltipsEn).ToList();
        Assert.Contains(mf13BronzeTipsZh, t => t.Contains("300", StringComparison.Ordinal) && t.Contains("冷却", StringComparison.Ordinal));
        Assert.Contains(mf13BronzeTipsZh, t => t.Contains("瓦尔帕克", StringComparison.Ordinal));
        Assert.Contains(mf13BronzeTipsZh, t => t.Contains("经济研讨会", StringComparison.Ordinal));
        Assert.DoesNotContain(mf13BronzeTipsZh, t => t.Contains("大巴扎嘉年华", StringComparison.Ordinal) || t.Contains("5位商人", StringComparison.Ordinal));
        Assert.Contains(mf13BronzeTipsEn, t => t.Contains("300+", StringComparison.Ordinal) && t.Contains("Cooldown", StringComparison.OrdinalIgnoreCase));

        Assert.True(cat.TryBuildPatch(moneyFurnaceId, "v66_13.0", out var mf13Patch) && mf13Patch != null);
        Assert.False(mf13Patch!.ClearQuests);
        Assert.NotNull(mf13Patch.QuestsOverride);
        Assert.Equal(3, mf13Patch.QuestsOverride!.Count);

        var mf13Pkg = cat.BuildVirtualModPackage(new Dictionary<string, string> { [moneyFurnaceId] = "v66_13.0" }, repo);
        Assert.NotNull(mf13Pkg);
        var mf13Reg = ModRegistry.CreateIsolated(repo);
        var mf13Report = mf13Reg.LoadPackages(new[] { mf13Pkg! }, "<mf-13.0>");
        Assert.False(mf13Report.HasErrors, $"烧钱炉 13.0 虚拟包加载报错: {string.Join("; ", mf13Report.Issues.Select(i => $"{i.Code}:{i.Message}"))}");

        var mf13Repo = mf13Reg.ActiveRepository;
        var mf13Tpl = mf13Repo.GetCard(moneyFurnaceId);
        Assert.NotNull(mf13Tpl);
        Assert.NotNull(mf13Tpl!.Quests);
        Assert.Equal(3, mf13Tpl.Quests!.Count);
        Assert.Contains("Quest", mf13Tpl.HiddenTags, StringComparer.OrdinalIgnoreCase);

        // 真实局外执行：初始 7000ms，出售零钱加价值；当价值跨越 300 时任务自动完成，CooldownMax 实时缩短 3000ms -> 4000ms
        var p13 = new PlayerState("triage_mf13", "P1", HeroNames.Pygmalien, 2000, unlockedHandSlots: 10) { Gold = 10 };
        var mf13 = new CardInstance(mf13Tpl, CardTier.Bronze, null, "mf13_inst");
        Assert.True(p13.Hand.TryPlaceOrShift(mf13, 0));
        AuraEngine.RecalculateAuras(p13, null, RuleScope.OutOfCombat, 5, 1, mf13Repo);
        Assert.Equal(7000.0, mf13.GetAttribute("CooldownMax"));
        Assert.Equal(2.0, mf13.GetAttribute("Custom_0"));

        // 中文 TooltipFormatter 渲染 0 '?' 且展示三条 13.0 中文任务
        var mf13FormattedTips = TooltipFormatter.FormatTooltips(mf13, localization: mf13Reg.ActiveLocalization);
        Assert.NotEmpty(mf13FormattedTips);
        foreach (var line in mf13FormattedTips)
            Assert.DoesNotContain('?', line);
        Assert.Contains(mf13FormattedTips, t => t.Contains("300", StringComparison.Ordinal) && t.Contains("冷却", StringComparison.Ordinal));
        Assert.Contains(mf13FormattedTips, t => t.Contains("瓦尔帕克", StringComparison.Ordinal));
        Assert.Contains(mf13FormattedTips, t => t.Contains("经济研讨会", StringComparison.Ordinal));

        // 零钱在场时价值被光环置 0；售出零钱使烧钱炉 +2 价值（未达 300 时不减 CD）
        var scTpl = mf13Repo.GetCard(spareChangeId)!;
        var sc1 = new CardInstance(scTpl, CardTier.Bronze, null, "sc_1");
        Assert.True(p13.Hand.TryPlaceOrShift(sc1, 2));
        AuraEngine.RecalculateAuras(p13, null, RuleScope.OutOfCombat, 5, 1, mf13Repo);
        Assert.Equal(0.0, sc1.GetAttribute("SellPrice"));
        double valBeforeSell = mf13.GetAttribute("SellPrice");
        OutOfCombatController.OnCardSoldOrConsumed(p13, sc1, mf13Repo, new Random(2026));
        Assert.Equal(valBeforeSell + 2.0, mf13.GetAttribute("SellPrice"));
        Assert.Equal(7000.0, mf13.GetAttribute("CooldownMax"));

        // 模拟价值推进到 298 后再售 1 张零钱跨越 300 阈值 -> 300+ 价值任务立即完成，FlatCooldownReduction = 3000 -> CooldownMax = 4000ms
        mf13.ModifyAttribute("SellPrice", "Add", 298.0 - mf13.GetAttribute("SellPrice"), DurationTarget.Permanent);
        var sc2 = new CardInstance(scTpl, CardTier.Bronze, null, "sc_2");
        Assert.True(p13.Hand.TryPlaceOrShift(sc2, 2));
        OutOfCombatController.OnCardSoldOrConsumed(p13, sc2, mf13Repo, new Random(2027));
        Assert.True(mf13.GetAttribute("SellPrice") >= 300.0);
        Assert.True(mf13.IsQuestCompleted("Quest_1"), "烧钱炉 13.0 价值达到 300+ 后 Quest_1 必须立即完成");
        Assert.Equal(3000.0, mf13.GetAttribute("FlatCooldownReduction"));
        Assert.Equal(4000.0, mf13.GetAttribute("CooldownMax"));

        // 访问瓦尔帕克 + 参加经济研讨会两条任务同样真实推进并叠加出售零钱 +2 金币奖励
        var valpakCard = new CardInstance(mf13Repo.GetCard(valpakId)!, CardTier.Bronze, null, "enc_valpak");
        var seminarCard = new CardInstance(mf13Repo.GetCard(econSeminarId)!, CardTier.Bronze, null, "enc_seminar");
        OutOfCombatController.OnEncounterSelected(p13, valpakCard, mf13Repo, new Random(2028));
        OutOfCombatController.OnEncounterSelected(p13, seminarCard, mf13Repo, new Random(2029));
        Assert.True(mf13.IsQuestCompleted("Quest_4"), "访问瓦尔帕克后 Quest_4 应完成");
        Assert.True(mf13.IsQuestCompleted("Quest_3"), "参加经济研讨会后 Quest_3 应完成");

        double goldBefore = p13.Gold;
        var sc3 = new CardInstance(scTpl, CardTier.Bronze, null, "sc_3");
        Assert.True(p13.Hand.TryPlaceOrShift(sc3, 2));
        OutOfCombatController.OnCardSoldOrConsumed(p13, sc3, mf13Repo, new Random(2030));
        Assert.Equal(goldBefore + 2.0, p13.Gold);

        // 真战斗验证：已完成 300+ 价值任务的烧钱炉 13.0 在 CombatSimulator 中首轮精确于 ~4.0s 触发（而非 7.0s）
        var dummyOpp = new PlayerState("triage_mf13_opp", "Opp", HeroNames.Vanessa, 5000, unlockedHandSlots: 10);
        var simResult = CombatSimulator.Simulate(mf13Repo, p13, dummyOpp, seed: 20261216, combatType: "PVP", recordTimeline: false, recordEvents: true);
        var firstFire = simResult.Events.FirstOrDefault(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "mf13_inst");
        Assert.NotNull(firstFire);
        Assert.InRange(firstFire!.TimeMs, 3900, 4100);

        // 9.3 烧钱炉 current (S21) 与原生 GameData.db 一致（经济研讨会/大巴扎嘉年华 + 5 商人任务）
        var mfCurRev = mfDetail.Revisions.FirstOrDefault(r => r.IsCurrent);
        Assert.NotNull(mfCurRev);
        var mfCurEn = mfCurRev!.Tiers["Bronze"].PassiveTooltipsEn;
        Assert.Contains(mfCurEn, t => t.Contains("Economic Seminar", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mfCurEn, t => t.Contains("5 Merchants", StringComparison.OrdinalIgnoreCase));

        // 9.4 公文包（Briefcase）13.0 五任务重做态校验（对照官方 Patch Notes 实锤）
        Assert.True(cat.TryBuildPatch(briefcaseId, "v66_13.0", out var bc13Patch) && bc13Patch != null);
        Assert.NotNull(bc13Patch!.QuestsOverride);
        Assert.Equal(5, bc13Patch.QuestsOverride!.Count);

        // 9.5 全库横扫：全部 10 张早期无任务被源库 20.3 任务污染的卡牌全部零串味，且所有含任务卡的 ClearQuests/current 均无泄漏
        var knownNonQuestStates = new (string Guid, string[] StateKeys, bool ExpectClearQuests)[]
        {
            (moneyFurnaceId, ["v16_3.0.0", "v25_4.0.0h2", "v39_8.0"], true),
            ("6965d291-610d-46b7-a10d-83578b0e1981", ["v5_1.0.0"], true),                              // Dog
            ("6ada601b-88a5-4eaf-8813-805bd51c7f9b", ["v5_1.0.0"], true),                              // Regal Blade
            ("aff2d8f4-528a-4229-8175-8901fcadcb70", ["v5_1.0.0", "v10_1.0.1"], true),                 // Silk Scarf
            ("a167bf66-e29e-43d2-b30e-a480600c992d", ["v5_1.0.0"], true),                              // Scrap Metal
            ("08d9f6b5-c5ab-4e5b-8c1e-9a5edebb8618", ["v5_1.0.0", "v59_12.0"], true),                  // Pinata
            ("15a2cf7d-4e08-4358-8bd1-730919719023", ["v5_1.0.0"], true),                              // Safe
            ("03842226-6605-466f-9ea3-a8a2dbea67e1", ["v30_5.0.0", "v72_14.0"], true),                 // Atlas
            ("3c7807ef-0993-4b33-8a34-441f7cde0666", ["v72_14.0", "v77_15.0", "v81_15.2"], true),      // Recycling Truck
            ("dab80323-ad8e-4874-a333-0c4e50a55b2a", ["v5_1.0.0", "v12_2.0.0", "v35_7.0", "v66_13.0", "v77_15.0"], true) // Sword Cane (S21 current 已新增 3 条原生任务，早期历史态仍无任务)
        };
        var hygieneViolations = new List<string>();
        foreach (var (gid, states, expectClear) in knownNonQuestStates)
        {
            if (!cat.TryGetCardDetail(gid, out var det) || det == null)
            {
                hygieneViolations.Add($"MISSING_DETAIL:{gid}");
                continue;
            }
            foreach (string sk in states)
            {
                var rev = det.Revisions.FirstOrDefault(r => string.Equals(r.StateKey, sk, StringComparison.OrdinalIgnoreCase));
                if (rev == null)
                {
                    hygieneViolations.Add($"MISSING_REV:{det.TitleZh}({gid})@{sk}");
                    continue;
                }
                foreach (var ts in rev.Tiers.Values)
                {
                    var tips = ts.ActiveTooltipsZh.Concat(ts.PassiveTooltipsZh)
                        .Concat(ts.ActiveTooltipsEn).Concat(ts.PassiveTooltipsEn);
                    if (tips.Any(t => t.Contains("【任务】", StringComparison.Ordinal) || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase)))
                        hygieneViolations.Add($"TIER_QUEST_LEAK:{det.TitleZh}@{sk}");
                }
                if (!rev.IsCurrent)
                {
                    if (!cat.TryBuildPatch(gid, sk, out var p) || p == null)
                    {
                        hygieneViolations.Add($"MISSING_PATCH:{det.TitleZh}@{sk}");
                        continue;
                    }
                    if (expectClear && !p.ClearQuests)
                        hygieneViolations.Add($"MISSING_CLEAR_QUESTS:{det.TitleZh}@{sk}");
                    var ptips = (p.ActiveTooltipsZh ?? Enumerable.Empty<string>())
                        .Concat(p.PassiveTooltipsZh ?? Enumerable.Empty<string>())
                        .Concat(p.ActiveTooltipsEn ?? Enumerable.Empty<string>())
                        .Concat(p.PassiveTooltipsEn ?? Enumerable.Empty<string>());
                    if (ptips.Any(t => t.Contains("【任务】", StringComparison.Ordinal) || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase)))
                        hygieneViolations.Add($"PATCH_QUEST_LEAK:{det.TitleZh}@{sk}");
                }
            }
        }

        // 全库 1,909 卡通用任务一致性门禁：
        // 1) 凡 GameData.db current 无 Quests 的卡，其 current 态严禁残留【任务】/Quest: 文案；
        // 2) 凡 Patch.ClearQuests=true 的历史态，其 Tiers 与 Patch 文案均严禁残留【任务】/Quest: 文案；
        // 3) 凡 Patch.QuestsOverride != null 的历史态，其 ApplyToTemplate 产出必须通过 0 '?' 渲染且 Patch 基础文案不重复叠加【任务】行。
        foreach (var entry in cat.GetEntries())
        {
            var baseCard = repo.GetCard(entry.TemplateId);
            if (baseCard == null || !cat.TryGetCardDetail(entry.TemplateId, out var det) || det == null)
                continue;
            bool gdHasQ = baseCard.Quests is { Count: > 0 };
            foreach (var rev in det.Revisions)
            {
                if (rev.IsCurrent && !gdHasQ)
                {
                    foreach (var ts in rev.Tiers.Values)
                    {
                        var tips = ts.ActiveTooltipsZh.Concat(ts.PassiveTooltipsZh)
                            .Concat(ts.ActiveTooltipsEn).Concat(ts.PassiveTooltipsEn);
                        if (tips.Any(t => t.Contains("【任务】", StringComparison.Ordinal) || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase)))
                            hygieneViolations.Add($"CURRENT_NO_QUEST_LEAK:{entry.TitleZh}({entry.TemplateId})");
                    }
                }
                else if (!rev.IsCurrent && cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var p) && p != null)
                {
                    if (p.ClearQuests)
                    {
                        foreach (var ts in rev.Tiers.Values)
                        {
                            var tips = ts.ActiveTooltipsZh.Concat(ts.PassiveTooltipsZh)
                                .Concat(ts.ActiveTooltipsEn).Concat(ts.PassiveTooltipsEn);
                            if (tips.Any(t => t.Contains("【任务】", StringComparison.Ordinal) || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase)))
                                hygieneViolations.Add($"CLEARED_TIER_LEAK:{entry.TitleZh}@{rev.StateKey}");
                        }
                    }
                    if (p.QuestsOverride is { Count: > 0 })
                    {
                        var ptips = (p.ActiveTooltipsZh ?? Enumerable.Empty<string>())
                            .Concat(p.PassiveTooltipsZh ?? Enumerable.Empty<string>())
                            .Concat(p.ActiveTooltipsEn ?? Enumerable.Empty<string>())
                            .Concat(p.PassiveTooltipsEn ?? Enumerable.Empty<string>());
                        if (ptips.Any(t => t.Contains("【任务】", StringComparison.Ordinal) || t.Contains("Quest:", StringComparison.OrdinalIgnoreCase)))
                            hygieneViolations.Add($"QOVERRIDE_DUP_TIP:{entry.TitleZh}@{rev.StateKey}");

                        var tpl = p.ApplyToTemplate(baseCard, HistoricalCardCatalog.SyntheticModId);
                        if (tpl.Quests == null || tpl.Quests.Count != p.QuestsOverride.Count)
                            hygieneViolations.Add($"QOVERRIDE_APPLY_COUNT:{entry.TitleZh}@{rev.StateKey}");
                        var startTier = TierHelper.ParseTier(tpl.StartingTier);
                        var inst = new CardInstance(tpl, startTier, null, $"qov_{entry.TemplateId}_{rev.StateKey}");
                        foreach (var line in TooltipFormatter.FormatTooltips(inst, localization: repo.Localization))
                        {
                            if (line.Contains('?'))
                                hygieneViolations.Add($"QOVERRIDE_QMARK:{entry.TitleZh}@{rev.StateKey}:{line}");
                        }
                    }
                }
            }
        }

        Assert.True(hygieneViolations.Count == 0,
            $"全库历史任务一致性门禁发现 {hygieneViolations.Count} 处违规，前 10 项: {string.Join(" | ", hygieneViolations.Take(10))}");
    }

    // ── 10. BUG-N09：符文阔剑（Runic Claymore）/ 冲撞气球（Ramming Balloon）/ 火箭发射器等纯公式历史态零幽灵底伤 + 跨卡百分比精准回填 + 全库废弃战斗属性清理门禁 ──

    [Fact]
    public void RunicClaymoreAndRammingBalloon_FormulaRevisions_NoGhostBaseDamage_AndFullDbHygiene()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        const string runicClaymoreId = "94a184be-98f2-4a65-8334-e15deff2c082";
        const string rammingBalloonId = "971373e2-a513-4c66-b4b3-c03c86de70ce";
        const string rocketLauncherId = "2a1ae50b-6d0d-48a8-9f68-b804e8793030";

        // 10.1 符文阔剑 v59_12.0（15% 最大生命值）：HealthMax = 100,000 时 Gold & Diamond 伤害均精确等于 15,000（而非 15,300 / 15,600）
        foreach (string sk in new[] { "v59_12.0", "v63_12.0-mar9", "v72_14.0", "v77_15.0" })
        {
            var rcTpl = LoadHistoricalTemplate(repo, cat, runicClaymoreId, sk);
            foreach (var tier in new[] { CardTier.Gold, CardTier.Diamond })
            {
                var p = new PlayerState($"triage_rc_{sk}_{tier}", "P1", HeroNames.Mak, 100_000, unlockedHandSlots: 10);
                var card = new CardInstance(rcTpl, tier, null, $"rc_{sk}_{tier}");
                Assert.True(p.Hand.TryPlaceOrShift(card, 0));
                AuraEngine.RecalculateAuras(p, null, RuleScope.OutOfCombat, 10, 1, repo);
                Assert.Equal(15_000.0, card.GetAttribute("DamageAmount"));
            }
        }

        // 真实战斗验证：符文阔剑 v59_12.0（Diamond, HealthMax = 100,000, CritChance = 0）首击精确造成 15,000 伤害
        {
            var rc12Tpl = LoadHistoricalTemplate(repo, cat, runicClaymoreId, "v59_12.0");
            var pSelf = new PlayerState("triage_rc12_sim", "P1", HeroNames.Mak, 100_000, unlockedHandSlots: 10);
            var rcCard = new CardInstance(rc12Tpl, CardTier.Diamond, null, "rc12_sim_inst");
            Assert.True(pSelf.Hand.TryPlaceOrShift(rcCard, 0));
            var pOpp = new PlayerState("triage_rc12_opp", "Opp", HeroNames.Pygmalien, 50_000, unlockedHandSlots: 10);
            var sim = CombatSimulator.Simulate(repo, pSelf, pOpp, seed: 20261216, combatType: "PVP", recordTimeline: false, recordEvents: true);
            var firstHit = sim.Events.FirstOrDefault(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "rc12_sim_inst");
            Assert.NotNull(firstHit);
            Assert.Equal(15_000.0, firstHit!.Value);
        }

        // 10.2 符文阔剑 v88_16.2（10% 最大生命值）：系数精准为 0.10 且无 300/600 幽灵底伤 -> HealthMax = 100,000 时精确等于 10,000
        {
            var rc162Tpl = LoadHistoricalTemplate(repo, cat, runicClaymoreId, "v88_16.2");
            var p = new PlayerState("triage_rc162", "P1", HeroNames.Mak, 100_000, unlockedHandSlots: 10);
            var card = new CardInstance(rc162Tpl, CardTier.Diamond, null, "rc_162_inst");
            Assert.True(p.Hand.TryPlaceOrShift(card, 0));
            AuraEngine.RecalculateAuras(p, null, RuleScope.OutOfCombat, 10, 1, repo);
            Assert.Equal(10_000.0, card.GetAttribute("DamageAmount"));
        }

        // 10.3 反向守卫：符文阔剑 v111_20.2（Deal 300/600 Damage + 5x Crit Chance）必须保留固定底伤 300 / 600，不被误清
        {
            var rc202Tpl = LoadHistoricalTemplate(repo, cat, runicClaymoreId, "v111_20.2");
            var pGold = new PlayerState("triage_rc202_g", "P1", HeroNames.Mak, 1000, unlockedHandSlots: 10);
            var cGold = new CardInstance(rc202Tpl, CardTier.Gold, null, "rc_202_g");
            Assert.True(pGold.Hand.TryPlaceOrShift(cGold, 0));
            AuraEngine.RecalculateAuras(pGold, null, RuleScope.OutOfCombat, 10, 1, repo);
            Assert.Equal(300.0, cGold.GetAttribute("DamageAmount"));

            var pDia = new PlayerState("triage_rc202_d", "P1", HeroNames.Mak, 1000, unlockedHandSlots: 10);
            var cDia = new CardInstance(rc202Tpl, CardTier.Diamond, null, "rc_202_d");
            Assert.True(pDia.Hand.TryPlaceOrShift(cDia, 0));
            AuraEngine.RecalculateAuras(pDia, null, RuleScope.OutOfCombat, 10, 1, repo);
            Assert.Equal(600.0, cDia.GetAttribute("DamageAmount"));
        }

        // 10.4 冲撞气球（Ramming Balloon）v30_5.0.0 / v35_7.0 / v45_9.0（Deal Damage equal to your Shield）：无 +50 幽灵底伤
        foreach (string sk in new[] { "v30_5.0.0", "v35_7.0", "v45_9.0" })
        {
            var rbTpl = LoadHistoricalTemplate(repo, cat, rammingBalloonId, sk);
            var p = new PlayerState($"triage_rb_{sk}", "P1", HeroNames.Stelle, 2000, unlockedHandSlots: 10) { Shield = 400 };
            var card = new CardInstance(rbTpl, CardTier.Silver, null, $"rb_{sk}");
            Assert.True(p.Hand.TryPlaceOrShift(card, 0));
            AuraEngine.RecalculateAuras(p, null, RuleScope.InCombat, 5, 1, repo);
            Assert.Equal(400.0, card.GetAttribute("DamageAmount"));

            p.Shield = 0;
            AuraEngine.RecalculateAuras(p, null, RuleScope.InCombat, 5, 1, repo);
            Assert.Equal(0.0, card.GetAttribute("DamageAmount"));
        }

        // 10.5 火箭发射器（Rocket Launcher）v114_20.3（Deal 8 Damage | Burn equal to 10% of this item's Damage）：无 +8 幽灵底灼烧
        if (repo.GetCard(rocketLauncherId) != null && cat.TryBuildPatch(rocketLauncherId, "v114_20.3", out _))
        {
            var rlTpl = LoadHistoricalTemplate(repo, cat, rocketLauncherId, "v114_20.3");
            var p = new PlayerState("triage_rl_203", "P1", HeroNames.Dooley, 2000, unlockedHandSlots: 10);
            var card = new CardInstance(rlTpl, CardTier.Bronze, null, "rl_203");
            Assert.True(p.Hand.TryPlaceOrShift(card, 0));
            card.ModifyAttribute("DamageAmount", "Add", 92.0, DurationTarget.Permanent); // 8 + 92 = 100
            AuraEngine.RecalculateAuras(p, null, RuleScope.OutOfCombat, 5, 1, repo);
            Assert.Equal(10.0, card.GetAttribute("BurnApplyAmount"));
        }

        // 10.6 全库门禁：所有 L2 历史态若存在自光环动态写入某输出属性且未在 tierAttributeOverrides 声明固定底值，则原版正数底值必须被 removeAttributes 清除（零幽灵叠加）
        var combatAttrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DamageAmount", "ShieldApplyAmount", "BurnApplyAmount",
            "PoisonApplyAmount", "HealAmount", "RegenApplyAmount",
            "HasteAmount", "SlowAmount", "FreezeAmount", "ChargeAmount",
        };
        var ghostViolations = new List<string>();
        foreach (var entry in cat.GetEntries())
        {
            var baseCard = repo.GetCard(entry.TemplateId);
            if (baseCard == null || !cat.TryGetCardDetail(entry.TemplateId, out var det) || det == null)
                continue;

            var gdPosCombat = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (baseCard.Attributes != null)
            {
                foreach (var (ak, av) in baseCard.Attributes)
                    if (combatAttrs.Contains(ak) && av > 0) gdPosCombat.Add(ak);
            }
            if (baseCard.Tiers != null)
            {
                foreach (var td in baseCard.Tiers.Values)
                {
                    if (td?.Attributes == null) continue;
                    foreach (var (ak, av) in td.Attributes)
                        if (combatAttrs.Contains(ak) && av > 0) gdPosCombat.Add(ak);
                }
            }
            if (gdPosCombat.Count == 0)
                continue;

            foreach (var rev in det.Revisions)
            {
                if (rev.IsCurrent || !cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null)
                    continue;
                if (patch.AbilitiesOverride == null && patch.AurasOverride == null)
                    continue;

                var remSet = new HashSet<string>(patch.RemoveAttributes ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                var patchSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (patch.TierAttributeOverrides != null)
                {
                    foreach (var td in patch.TierAttributeOverrides.Values)
                    {
                        if (td == null) continue;
                        foreach (var (ak, av) in td)
                            if (av > 0) patchSet.Add(ak);
                    }
                }

                var effAuras = patch.AurasOverride ?? baseCard.Auras;
                if (effAuras == null) continue;
                foreach (var au in effAuras.Values)
                {
                    var act = au?.Action;
                    if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(act.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
                        continue;
                    string? attr = act.AttributeType;
                    if (string.IsNullOrEmpty(attr) || !gdPosCombat.Contains(attr))
                        continue;
                    if (!patchSet.Contains(attr) && !remSet.Contains(attr))
                        ghostViolations.Add($"{entry.TitleEn}@{rev.StateKey}:{attr}");
                }
            }
        }

        Assert.True(ghostViolations.Count == 0,
            $"全库纯公式自光环历史态发现 {ghostViolations.Count} 处幽灵固定底值残留: {string.Join(" | ", ghostViolations.Take(12))}");
    }
}
