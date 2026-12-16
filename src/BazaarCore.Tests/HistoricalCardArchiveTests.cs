using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Accounts;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 1.0.0+ 历史版本图鉴全链路 5 关硬门禁测试：
/// - 契约校验：CustomRunRuleSet 序列化/隔离、RunContentSelection 指纹、HistoricalCardCatalog 加载与预设解析；
/// - Gate 1：全量 4,622 个 1.0.0+ 可玩历史态的 RuleTypeRegistry / CardTagContract / Hero8 / Legendary 双键 / Tooltip 0 "?" 真渲染；
/// - Gate 2：全量可玩历史物品 × 全支持附魔通过 CardInstance.TryApplyEnchantmentUnified（1 槽与 3 槽多附魔）0 NRE；
/// - Gate 3：起始品质升降（458 卡）防越界裁剪、Eagle Sigil 尺寸变换、ClearQuests 任务清除、升阶/融合及 ModRegistry 虚拟包加载；
/// - Gate 4：全量 4,622 个可玩历史态打包进真实 CombatSimulator 确定性战斗压测（0 异常 / 0 NaN / 0 级联风暴 / 预算合规）；
/// - Gate 5：11 张经典历史版本卡牌（武士刀/河豚/病毒/轨道炮/蜥蜴/曲柄杖/广告牌/投矛器/鹰之符印/万剑之王/采掘工具）数值与实战行为断言。
/// </summary>
public sealed class HistoricalCardArchiveTests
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

    private static readonly string[] ForbiddenGrayHintTokens =
    [
        "未披露", "参考邻近", "通则合成", "回推待核"
    ];

    // ── 公共契约、旧存档兼容与幽灵池/排行榜隔离 ─────────────────────────────

    [Fact]
    public void Contract_CustomRunRuleSet_RunContentSelection_And_CatalogBasics()
    {
        // 1. 老存档 JSON（不含 historicalCardOverrides / historicalPresetId）100% 向后兼容
        var legacyRules = JsonSerializer.Deserialize<CustomRunRuleSet>("""{"schemaVersion":2}""");
        Assert.NotNull(legacyRules);
        Assert.Null(legacyRules!.HistoricalCardOverrides);
        Assert.Null(legacyRules.HistoricalPresetId);
        Assert.False(legacyRules.IsNonStandardRun);
        Assert.False(legacyRules.ShouldIsolateFromStandardGhostPool);
        Assert.False(legacyRules.ShouldSkipOfficialLeaderboard);
        Assert.Equal(RunContentSelection.Empty, RunContentSelection.FromRules(legacyRules));

        // 2. 空表与 "current" 在 CloneNormalized 中自动归 null
        var onlyCurrent = new CustomRunRuleSet
        {
            HistoricalPresetId = "v1.0.0",
            HistoricalCardOverrides = new Dictionary<string, string>
            {
                ["54f957f2-9522-486b-a7c6-bb234f74846c"] = "current",
                ["  "] = "v5_1.0.0"
            }
        }.CloneNormalized();
        Assert.Null(onlyCurrent.HistoricalCardOverrides);
        Assert.Null(onlyCurrent.HistoricalPresetId);
        Assert.False(onlyCurrent.IsNonStandardRun);

        // 3. 含历史覆写时强制隔离标准幽灵池与官方公平榜，且指纹与字典插入顺序无关
        var rulesA = new CustomRunRuleSet
        {
            HistoricalPresetId = " v1.0.0 ",
            HistoricalCardOverrides = new Dictionary<string, string>
            {
                ["91766035-9d5c-49df-b6b1-25ff7328af5b"] = "v5_1.0.0",
                ["54f957f2-9522-486b-a7c6-bb234f74846c"] = "v5_1.0.0"
            }
        }.CloneNormalized();
        var rulesB = new CustomRunRuleSet
        {
            HistoricalPresetId = "v1.0.0",
            HistoricalCardOverrides = new Dictionary<string, string>
            {
                ["54f957f2-9522-486b-a7c6-bb234f74846c"] = "v5_1.0.0",
                ["91766035-9d5c-49df-b6b1-25ff7328af5b"] = "v5_1.0.0"
            }
        }.CloneNormalized();

        Assert.True(rulesA.IsNonStandardRun);
        Assert.True(rulesA.ShouldIsolateFromStandardGhostPool);
        Assert.True(rulesA.ShouldSkipOfficialLeaderboard);

        var selA = RunContentSelection.FromRules(rulesA);
        var selB = RunContentSelection.FromRules(rulesB);
        Assert.True(selA.HasHistoricalOverrides);
        Assert.Equal(12, selA.HistoricalFingerprint.Length);
        Assert.Equal(selA.HistoricalFingerprint, selB.HistoricalFingerprint);
        Assert.Equal(string.Empty, RunContentSelection.Empty.HistoricalFingerprint);
        Assert.False(RunContentSelection.FromModIds(new[] { "demo-mod" }).HasHistoricalOverrides);

        // 4. 目录缺失时安全返回空实例不抛异常
        var missingCatalog = HistoricalCardCatalog.LoadDefault(Path.Combine(Path.GetTempPath(), "nonexistent_hist_dir_" + Guid.NewGuid().ToString("N")));
        Assert.False(missingCatalog.IsLoaded);
        Assert.Equal(0, missingCatalog.CardCount);

        // 5. 正式加载 dist/data/historical_cards.pack
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded, "未能定位 dist/data/historical_cards.pack，请先运行 tools/build_historical_cards_db.py。");
        Assert.Equal(1909, cat.CardCount);
        Assert.True(cat.PlayableStateCount >= 4600, $"预期 1.0.0+ 全量可玩历史态 >= 4600，实际 {cat.PlayableStateCount}");
        Assert.Equal(64, cat.PackSha256.Length);
        Assert.NotNull(cat.BuildIndexDto());
        Assert.NotNull(cat.BuildCardDetailDto("54f957f2-9522-486b-a7c6-bb234f74846c"));

        var v1Preset = cat.ResolvePresetOverrides("v1.0.0");
        Assert.NotNull(v1Preset);
        Assert.True(v1Preset!.Count > 500);

        // HeroMask 过滤（Vanessa = 1u << 2 = 4）
        var vanessaOnly = cat.ResolvePresetOverrides("1.0.0", heroMaskFilter: 1u << 2);
        Assert.NotNull(vanessaOnly);
        Assert.True(vanessaOnly!.Count > 50 && vanessaOnly.Count < v1Preset.Count);
    }

    // ── Gate 1: 全量 4,622 态静态宪法、规则白名单、双键与 Tooltip 0 "?" 真渲染 ──

    [Fact]
    public void Gate1_AllPlayableHistoricalStates_PassSchemaTagFirewallRuleRegistryAndTooltipRender()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        int totalChecked = 0;
        int legendaryChecked = 0;
        var unknownTypes = new List<string>();
        var violations = new List<string>();

        foreach (var entry in cat.GetEntries())
        {
            Assert.True(cat.TryGetCardDetail(entry.TemplateId, out var detail) && detail != null);
            var baseCard = repo.GetCard(entry.TemplateId);
            Assert.NotNull(baseCard);

            foreach (var rev in detail!.Revisions)
            {
                if (rev.IsCurrent) continue;
                totalChecked++;

                Assert.True(rev.IsPlayable, $"历史态 {entry.TemplateId}@{rev.StateKey} 必须全部编译可玩");
                Assert.True(cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) && patch != null,
                    $"TryBuildPatch 失败: {entry.TemplateId}@{rev.StateKey}");
                Assert.True(patch!.HasAnyMutation);

                var patched = patch.ApplyToTemplate(baseCard!, HistoricalCardCatalog.SyntheticModId);

                // 1. RuleTypeRegistry.KnownTypes + AbilityExecutor.IsKnownTriggerType 双白名单全扫
                CollectUnknownRuleTypes(patched.Abilities, $"{entry.TemplateId}@{rev.StateKey}.Abilities", unknownTypes);
                CollectUnknownRuleTypes(patched.Auras, $"{entry.TemplateId}@{rev.StateKey}.Auras", unknownTypes);
                CollectUnknownRuleTypes(patched.Quests, $"{entry.TemplateId}@{rev.StateKey}.Quests", unknownTypes);
                CollectUnknownRuleTypes(patched.Enchantments, $"{entry.TemplateId}@{rev.StateKey}.Enchantments", unknownTypes);
                foreach (var (abk, ab) in patched.Abilities)
                    CheckTriggerKnown(ab?.Trigger, $"{entry.TemplateId}@{rev.StateKey}.Ab.{abk}", violations);
                if (patched.Enchantments != null)
                {
                    foreach (var (ek, ed) in patched.Enchantments)
                    {
                        if (ed?.Abilities == null) continue;
                        foreach (var (abk, ab) in ed.Abilities)
                            CheckTriggerKnown(ab?.Trigger, $"{entry.TemplateId}@{rev.StateKey}.Ench.{ek}.{abk}", violations);
                    }
                }

                // 2. 标签/属性双轨防火墙（0 "Tiny"，全落官方 30 ECardTag）
                foreach (var tag in patched.Tags)
                {
                    if (string.Equals(tag, "Tiny", StringComparison.OrdinalIgnoreCase)
                        || !CardTagContract.IsOfficialVisibleCardTag(tag))
                    {
                        violations.Add($"ILLEGAL_TAG:{entry.TemplateId}@{rev.StateKey}:{tag}");
                    }
                }

                // 3. 英雄归一化（严禁 "The Dragons" 泄漏）
                foreach (var h in patched.Heroes)
                {
                    if (string.Equals(h, "The Dragons", StringComparison.OrdinalIgnoreCase))
                        violations.Add($"UNNORMALIZED_HERO:{entry.TemplateId}@{rev.StateKey}");
                }

                // 4. StartingTier 剪枝与 Legendary ('Diamond','Legendary') 双键不变量
                Assert.NotNull(patched.Tiers);
                Assert.True(patched.Tiers!.Count > 0, $"Tiers 为空: {entry.TemplateId}@{rev.StateKey}");
                var startTier = TierHelper.ParseTier(patched.StartingTier);
                if (startTier == CardTier.Legendary)
                {
                    legendaryChecked++;
                    if (!patched.Tiers.ContainsKey("Diamond") || !patched.Tiers.ContainsKey("Legendary"))
                        violations.Add($"LEGENDARY_DUAL_KEY_MISSING:{entry.TemplateId}@{rev.StateKey}");
                }
                else
                {
                    foreach (var tk in patched.Tiers.Keys)
                    {
                        if (TierHelper.ParseTier(tk) < startTier)
                            violations.Add($"STALE_LOW_TIER:{entry.TemplateId}@{rev.StateKey}:{tk}<{startTier}");
                    }
                }

                // 5. Tooltip 逐品阶真渲染（0 半角 "?"、0 灰字提示、0 未披露）
                foreach (var tk in patched.Tiers.Keys)
                {
                    if (!Enum.TryParse<CardTier>(tk, true, out var ct)) continue;
                    var inst = new CardInstance(patched, ct, enchantment: null, instanceId: $"g1_{entry.TemplateId}_{ct}");
                    var rendered = TooltipFormatter.FormatTooltips(inst);
                    foreach (var line in rendered)
                    {
                        if (line.Contains('?'))
                            violations.Add($"UNRESOLVED_QMARK:{entry.TemplateId}@{rev.StateKey}@{ct}:{line}");
                        for (int gi = 0; gi < ForbiddenGrayHintTokens.Length; gi++)
                        {
                            if (line.Contains(ForbiddenGrayHintTokens[gi], StringComparison.Ordinal))
                                violations.Add($"GRAY_HINT_LEAK:{entry.TemplateId}@{rev.StateKey}:{ForbiddenGrayHintTokens[gi]}");
                        }
                    }
                }

                // 6. 附魔纯净文案检查（0 未披露、0 灰字）
                foreach (var (ek, eo) in rev.Enchantments)
                {
                    for (int gi = 0; gi < ForbiddenGrayHintTokens.Length; gi++)
                    {
                        if ((eo.TooltipZh?.Contains(ForbiddenGrayHintTokens[gi], StringComparison.Ordinal) ?? false)
                            || (eo.TooltipEn?.Contains(ForbiddenGrayHintTokens[gi], StringComparison.Ordinal) ?? false))
                        {
                            violations.Add($"ENCH_GRAY_LEAK:{entry.TemplateId}@{rev.StateKey}.{ek}:{ForbiddenGrayHintTokens[gi]}");
                        }
                    }
                }
            }
        }

        Assert.Equal(cat.PlayableStateCount, totalChecked);
        Assert.True(legendaryChecked > 0);
        Assert.True(unknownTypes.Count == 0, $"发现 {unknownTypes.Count} 个未知 RuleType，前 5 项: {string.Join("; ", unknownTypes.Take(5))}");
        Assert.True(violations.Count == 0, $"发现 {violations.Count} 项 Gate 1 违规，前 10 项: {string.Join("; ", violations.Take(10))}");
    }

    // ── Gate 2: 全量历史物品 × 全部支持附魔 1 槽 & 3 槽统一写入 0 NRE ───────────

    [Fact]
    public void Gate2_AllPlayableItemRevisions_EnchantmentsUnifiedApply_ZeroNre()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        int itemStatesTested = 0;
        int enchApplicationsTested = 0;
        var failures = new List<string>();

        foreach (var entry in cat.GetEntries())
        {
            if (entry.CardType != 0) continue; // 仅物品有附魔
            var baseCard = repo.GetCard(entry.TemplateId);
            if (baseCard == null || !cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null)
                continue;

            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null)
                    continue;

                var patched = patch.ApplyToTemplate(baseCard, HistoricalCardCatalog.SyntheticModId);
                itemStatesTested++;
                if (patched.Enchantments == null || patched.Enchantments.Count == 0)
                    continue;

                var startTier = SpawnQueryEngine.ClampToSupportedTier(patched, patched.DefaultTier);
                var enchKeys = patched.Enchantments.Keys.ToList();

                // 1) 单槽逐一全扫
                foreach (var ek in enchKeys)
                {
                    var inst = new CardInstance(patched, startTier, enchantment: null, instanceId: $"g2_{entry.TemplateId}_{ek}");
                    var res = inst.TryApplyEnchantmentUnified(ek, DurationTarget.Permanent, maxSlots: 1);
                    enchApplicationsTested++;
                    if (!res.Applied)
                    {
                        failures.Add($"APPLY_FAIL:{entry.TemplateId}@{rev.StateKey}.{ek}:{res.RejectedReason}");
                        continue;
                    }
                    if (inst.GetAllTags().Any(t => string.Equals(t, "Tiny", StringComparison.OrdinalIgnoreCase)))
                        failures.Add($"TINY_IN_TAGS:{entry.TemplateId}@{rev.StateKey}.{ek}");

                    string summary = TooltipFormatter.FormatEnchantmentSummary(patched, ek, startTier);
                    if (string.IsNullOrWhiteSpace(summary))
                        failures.Add($"EMPTY_ENCH_TIP:{entry.TemplateId}@{rev.StateKey}.{ek}");
                }

                // 2) 多附魔 3 槽叠加验真（取前 2 个支持附魔）
                if (enchKeys.Count >= 2)
                {
                    var multiInst = new CardInstance(patched, startTier, enchantment: null, instanceId: $"g2m_{entry.TemplateId}");
                    var r1 = multiInst.TryApplyEnchantmentUnified(enchKeys[0], DurationTarget.Permanent, maxSlots: 3);
                    var r2 = multiInst.TryApplyEnchantmentUnified(enchKeys[1], DurationTarget.Permanent, maxSlots: 3);
                    if (!r1.Applied || !r2.Applied || multiInst.GetAllEnchantments().Count < 2)
                        failures.Add($"MULTI_SLOT_FAIL:{entry.TemplateId}@{rev.StateKey}");
                }
            }
        }

        Assert.True(itemStatesTested > 3500, $"预期测试历史物品态 > 3500，实际 {itemStatesTested}");
        Assert.True(enchApplicationsTested > 40000, $"预期测试附魔写入 > 40000 次，实际 {enchApplicationsTested}");
        Assert.True(failures.Count == 0, $"Gate 2 附魔失败 {failures.Count} 项，前 10 项: {string.Join("; ", failures.Take(10))}");
    }

    // ── Gate 3: 起始品质升降、Eagle Sigil 尺寸、ClearQuests、升阶融合与虚拟包加载 ──

    [Fact]
    public void Gate3_StartingTierChanges_EagleSigilSize_ClearQuests_UpgradeFusionAndRegistryOverlay()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        int tierChangedCount = 0;

        // 1. 全扫所有起始品质发生变化的历史态：验证 ClampToSupportedTier、CanUpgrade/TryUpgrade 与 MergeFromFusedCard
        foreach (var entry in cat.GetEntries())
        {
            var baseCard = repo.GetCard(entry.TemplateId);
            if (baseCard == null || !cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null)
                continue;

            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                if (string.Equals(rev.StartingTier, baseCard.StartingTier, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) || patch == null)
                    continue;

                tierChangedCount++;
                var patched = patch.ApplyToTemplate(baseCard, HistoricalCardCatalog.SyntheticModId);
                var expectedStart = TierHelper.ParseTier(rev.StartingTier);
                var clampedBronze = SpawnQueryEngine.ClampToSupportedTier(patched, CardTier.Bronze);
                if (expectedStart != CardTier.Legendary)
                    Assert.True(clampedBronze >= expectedStart, $"{entry.TemplateId}@{rev.StateKey} Bronze 未钳制至 {expectedStart}");

                var inst1 = new CardInstance(patched, clampedBronze, null, $"g3a_{entry.TemplateId}");
                var inst2 = new CardInstance(patched, clampedBronze, null, $"g3b_{entry.TemplateId}");
                if (inst1.CanUpgrade())
                {
                    Assert.True(inst1.TryUpgrade());
                    Assert.True(inst1.Tier > clampedBronze);
                }
                inst2.MergeFromFusedCard(inst1);
            }
        }
        Assert.True(tierChangedCount >= 400, $"预期覆盖 >= 400 个品质变化态，实际 {tierChangedCount}");

        // 2. Eagle Sigil 12.0 尺寸 Small -> Medium 回溯 + ModRegistry 隔离加载验证
        const string eagleSigilId = "5b4b3685-aa1d-477e-aed5-805813faa2b2";
        var eaglePkg = cat.BuildVirtualModPackage(
            new Dictionary<string, string> { [eagleSigilId] = "v59_12.0" },
            repo);
        Assert.NotNull(eaglePkg);
        Assert.Equal(HistoricalCardCatalog.SyntheticModId, eaglePkg!.Manifest.Id);
        Assert.Equal(10, eaglePkg.Manifest.LoadOrder);
        Assert.True(eaglePkg.Manifest.AffectsGhostPool);
        Assert.StartsWith("hist:", eaglePkg.PackageHash, StringComparison.Ordinal);

        var isolatedReg = ModRegistry.CreateIsolated(repo);
        var loadReport = isolatedReg.LoadPackages(new[] { eaglePkg }, "<hist-test>");
        Assert.False(loadReport.HasErrors, $"Eagle Sigil 虚拟包加载报错: {string.Join("; ", loadReport.Issues.Select(i => $"{i.Code}:{i.Message}"))}");
        var eagleTpl = isolatedReg.ActiveRepository.GetCard(eagleSigilId);
        Assert.NotNull(eagleTpl);
        Assert.Equal("Small", eagleTpl!.Size);
        Assert.Equal(CardSize.Small, eagleTpl.CardSize);
        Assert.True(isolatedReg.VisualBindingsByCustomId.TryGetValue(eagleSigilId, out var eagleBinding));
        Assert.Equal("Small", eagleBinding!.Size);
        Assert.Equal("v12.0", eagleBinding.VersionBadge);

        // 3. ClearQuests=true 清除原版任务卡（Dog）并自动透传至 VisualBinding.ClearQuests
        var dogBase = repo.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.InternalName, "Dog", StringComparison.OrdinalIgnoreCase) && c.Quests is { Count: > 0 });
        Assert.NotNull(dogBase);
        var clearQuestPkg = new ModPackage
        {
            Manifest = new ModManifest
            {
                Id = HistoricalCardCatalog.SyntheticModId,
                Name = "QuestClearTest",
                Version = "1.0.0",
                Scope = "multiplayer-safe",
                AffectsGhostPool = true,
                LoadOrder = 10
            },
            RootDirectory = string.Empty,
            PackageHash = "hist:questclear00"
        };
        clearQuestPkg.Patches.Add(new CardPatchDefinition
        {
            TargetTemplateId = dogBase!.Id,
            ClearQuests = true,
            VersionBadge = "v1.0.0",
            ReplaceTags = true,
            AddTags = new List<string> { "Weapon", "Tiny" } // 同时验证 "Tiny" 被 CardTagContract 防火墙硬拦
        });
        ModLoader.BuildVisualBindings(clearQuestPkg);
        var qReg = ModRegistry.CreateIsolated(repo);
        var qReport = qReg.LoadPackages(new[] { clearQuestPkg }, "<quest-clear-test>");
        Assert.False(qReport.HasErrors, string.Join("; ", qReport.Issues.Select(i => i.Message)));
        var dogPatched = qReg.ActiveRepository.GetCard(dogBase.Id);
        Assert.NotNull(dogPatched);
        Assert.Null(dogPatched!.Quests);
        Assert.DoesNotContain("Quest", dogPatched.HiddenTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", dogPatched.Tags, StringComparer.OrdinalIgnoreCase);
        Assert.True(qReg.VisualBindingsByCustomId.TryGetValue(dogBase.Id, out var dogBinding));
        Assert.True(dogBinding!.ClearQuests);
        Assert.True(dogBinding.ReplaceTags);
        Assert.DoesNotContain("Tiny", dogBinding.Tags, StringComparer.OrdinalIgnoreCase);

        // 4. 一键套用 v1.0.0 整包大版本预设通过完整 ModRegistry 校验（0 Error）
        var v1Overrides = cat.ResolvePresetOverrides("v1.0.0");
        Assert.NotNull(v1Overrides);
        var v1Pkg = cat.BuildVirtualModPackage(v1Overrides, repo);
        Assert.NotNull(v1Pkg);
        var v1Reg = ModRegistry.CreateIsolated(repo);
        var v1Report = v1Reg.LoadPackages(new[] { v1Pkg! }, "<hist-v1.0.0>");
        Assert.False(v1Report.HasErrors,
            $"v1.0.0 整包校验存在 Error: {string.Join(" | ", v1Report.Issues.Where(i => i.Severity == ModValidationSeverity.Error).Take(10).Select(i => $"{i.Code}({i.TargetId}):{i.Message}"))}");
        Assert.True(v1Reg.VisualBindingsByCustomId.Count >= v1Pkg!.Patches.Count);

        // 5. 全库全部 4,622 个历史态分波通过 ModValidator.ValidateAndSort 0 Error 强校验（避免同卡多版在同包冲突，按修订槽位分波）
        var waveBuckets = new List<Dictionary<string, string>>();
        foreach (var entry in cat.GetEntries())
        {
            if (!cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null)
                continue;
            int slot = 0;
            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                while (waveBuckets.Count <= slot)
                    waveBuckets.Add(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                waveBuckets[slot][entry.TemplateId] = rev.StateKey;
                slot++;
            }
        }
        int totalValidatedStates = 0;
        var allModErrors = new List<string>();
        for (int wi = 0; wi < waveBuckets.Count; wi++)
        {
            var wavePkg = cat.BuildVirtualModPackage(waveBuckets[wi], repo);
            if (wavePkg == null) continue;
            totalValidatedStates += wavePkg.Patches.Count;
            var (_, issues, rejectedIds) = ModValidator.ValidateAndSort(new[] { wavePkg }, repo);
            foreach (var iss in issues.Where(i => i.Severity == ModValidationSeverity.Error))
                allModErrors.Add($"W{wi}:{iss.Code}({iss.TargetId}):{iss.Message}");
            if (rejectedIds.Count > 0 && allModErrors.Count == 0)
                allModErrors.Add($"W{wi}:REJECTED({string.Join(",", rejectedIds)})");
        }
        Assert.Equal(cat.PlayableStateCount, totalValidatedStates);
        Assert.True(allModErrors.Count == 0,
            $"全量 4,622 态 ModValidator 存在 {allModErrors.Count} 处 Error，前 10 项: {string.Join(" | ", allModErrors.Take(10))}");
    }

    // ── Gate 4: 全量 4,622 个历史态真实 CombatSimulator 确定性压测 ──────────────

    [Fact]
    public void Gate4_All4622PlayableHistoricalStates_DeterministicCombatSimulatorStressGate()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        // 收集全部 4,622 个已编译的历史模板（区分 Item / Skill）
        var allHistItems = new List<(string Key, CardTemplate Tpl)>(4000);
        var allHistSkills = new List<(string Key, CardTemplate Tpl)>(1000);

        foreach (var entry in cat.GetEntries())
        {
            var baseCard = repo.GetCard(entry.TemplateId);
            if (baseCard == null || !cat.TryGetCardDetail(entry.TemplateId, out var detail) || detail == null)
                continue;
            foreach (var rev in detail.Revisions)
            {
                if (rev.IsCurrent) continue;
                Assert.True(cat.TryBuildPatch(entry.TemplateId, rev.StateKey, out var patch) && patch != null);
                var patched = patch!.ApplyToTemplate(baseCard, HistoricalCardCatalog.SyntheticModId);
                string key = $"{entry.TemplateId}@{rev.StateKey}";
                if (string.Equals(patched.Type, "Skill", StringComparison.OrdinalIgnoreCase))
                    allHistSkills.Add((key, patched));
                else
                    allHistItems.Add((key, patched));
            }
        }

        int totalStates = allHistItems.Count + allHistSkills.Count;
        Assert.Equal(cat.PlayableStateCount, totalStates);

        // 将全部 4,622 个历史态无遗漏分批编组进真实双侧对抗赛（每场双侧各放满 <=10 格物品 + 最多 4 技能，P1/P2 轮换附魔与高低阶）
        int itemCursor = 0;
        int skillCursor = 0;
        int matchIdx = 0;
        int testedCount = 0;
        var chainScratch = new Dictionary<string, int>(64, StringComparer.Ordinal);
        string[] heroes = HeroNames.PlayableHeroes;
        var failures = new List<string>();

        while (itemCursor < allHistItems.Count || skillCursor < allHistSkills.Count)
        {
            matchIdx++;
            int seed = 20260402 + matchIdx * 131;
            bool highTier = (matchIdx % 2 == 0);
            bool recordTl = matchIdx <= 12;

            var p1 = new PlayerState($"hp1_{matchIdx}", "HistP1", heroes[matchIdx % heroes.Length], 1200);
            var p2 = new PlayerState($"hp2_{matchIdx}", "HistP2", heroes[(matchIdx + 3) % heroes.Length], 1200);
            p1.Gold = 25;
            p2.Gold = 25;
            p1.Attributes["Day"] = 6;
            p2.Attributes["Day"] = 6;
            p1.Attributes["Level"] = 7;
            p2.Attributes["Level"] = 7;

            var matchBatchKeys = new List<string>(24);

            void FillSide(PlayerState side, string prefix)
            {
                int usedSlots = 0;
                int localSeq = 0;
                // 塞物品（每张严格消费游标，直到满格或耗尽）
                while (itemCursor < allHistItems.Count && usedSlots < 10)
                {
                    var (k, tpl) = allHistItems[itemCursor];
                    int sz = (int)tpl.CardSize;
                    if (usedSlots + sz > 10)
                    {
                        if (usedSlots == 0)
                            sz = Math.Min(sz, 10);
                        else
                            break;
                    }
                    itemCursor++;
                    var tier = PickHistoricalTier(tpl, highTier);
                    string? ench = null;
                    if (localSeq == 0 && tpl.Enchantments is { Count: > 0 })
                    {
                        var eks = tpl.Enchantments.Keys.ToList();
                        ench = eks[(matchIdx + localSeq) % eks.Count];
                    }
                    var inst = new CardInstance(tpl, tier, ench, $"{prefix}_i_{localSeq++}");
                    if (side.Hand.TryPlaceOrShift(inst, usedSlots))
                    {
                        usedSlots += (int)tpl.CardSize;
                        testedCount++;
                        matchBatchKeys.Add(k);
                    }
                    else
                    {
                        // 放不下时回退游标留给下一场
                        itemCursor--;
                        break;
                    }
                }
                // 塞技能（每侧最多 4 个）
                int skAdded = 0;
                while (skillCursor < allHistSkills.Count && skAdded < 4)
                {
                    var (k, tpl) = allHistSkills[skillCursor++];
                    var tier = PickHistoricalTier(tpl, highTier);
                    side.Skills.Add(new CardInstance(tpl, tier, null, $"{prefix}_s_{skAdded++}"));
                    testedCount++;
                    matchBatchKeys.Add(k);
                }
            }

            FillSide(p1, "p1");
            FillSide(p2, "p2");

            // 若对手侧为空（尾部收尾场），放入 1 件标准武器保底确保真实交战
            if (p2.Hand.Cards.Count == 0 && repo.AlwaysSpawnableItems.Count > 0)
            {
                var filler = repo.AlwaysSpawnableItems[matchIdx % repo.AlwaysSpawnableItems.Count];
                p2.Hand.TryPlaceOrShift(new CardInstance(filler, filler.DefaultTier, null, $"fill_{matchIdx}"), 0);
            }

            try
            {
                var result = CombatSimulator.Simulate(
                    repo,
                    p1,
                    p2,
                    seed: seed,
                    combatType: "PVP",
                    recordTimeline: recordTl,
                    recordEvents: true,
                    syncPermanentChanges: recordTl);

                if (!double.IsFinite(result.Player1TotalDamageDealt)
                    || !double.IsFinite(result.Player2TotalDamageDealt)
                    || !double.IsFinite(result.Player1TotalShieldGained)
                    || !double.IsFinite(result.Player2TotalShieldGained))
                {
                    failures.Add($"NAN_STAT@match#{matchIdx}({string.Join(",", matchBatchKeys.Take(3))})");
                }

                var metrics = ModCombatStressTester.AnalyzeDeterministicMetrics(result, chainScratch);
                if (metrics.TotalEvents > ModCombatStressTester.MaxDeterministicEventsPerMatch)
                    failures.Add($"EVENT_STORM({metrics.TotalEvents})@match#{matchIdx}({string.Join(",", matchBatchKeys.Take(3))})");
                if (metrics.CardFires > ModCombatStressTester.MaxDeterministicCardFiresPerMatch)
                    failures.Add($"FIRE_STORM({metrics.CardFires})@match#{matchIdx}({string.Join(",", matchBatchKeys.Take(3))})");
                if (metrics.CascadeCapTicks >= ModCombatStressTester.MaxDeterministicCascadeCapTicksPerMatch)
                    failures.Add($"CASCADE_CAP({metrics.CascadeCapTicks})@match#{matchIdx}({string.Join(",", matchBatchKeys.Take(3))})");
            }
            catch (Exception ex)
            {
                failures.Add($"EXCEPTION@{ex.GetType().Name}:{ex.Message}@match#{matchIdx}({string.Join(",", matchBatchKeys.Take(3))})");
            }
        }

        Assert.Equal(totalStates, testedCount);
        Assert.True(failures.Count == 0, $"Gate 4 战斗压测发现 {failures.Count} 处失败，前 10 项: {string.Join(" | ", failures.Take(10))}");
    }

    // ── Gate 5: 11 张经典历史老卡精准数值、机制与实战行为断言 ──────────────────

    [Fact]
    public void Gate5_ClassicIconicHistoricalCards_ExactStatsAndCombatBehavior()
    {
        var repo = Repo.Value;
        var cat = Catalog.Value;
        Assert.True(cat.IsLoaded);

        CardTemplate LoadHist(string guid, string stateKey)
        {
            var baseCard = repo.GetCard(guid);
            Assert.NotNull(baseCard);
            Assert.True(cat.TryBuildPatch(guid, stateKey, out var patch) && patch != null, $"加载失败: {guid}@{stateKey}");
            return patch!.ApplyToTemplate(baseCard!, HistoricalCardCatalog.SyntheticModId);
        }

        // 1. 武士刀 1.0.0：青铜 5 伤 2.0s CD，开火造成伤害
        var katana = LoadHist("54f957f2-9522-486b-a7c6-bb234f74846c", "v5_1.0.0");
        Assert.Equal("Bronze", katana.StartingTier);
        var katanaInst = new CardInstance(katana, CardTier.Bronze, null, "kat_1");
        Assert.Equal(5.0, katanaInst.GetAttribute("DamageAmount"));
        Assert.Equal(2000.0, katanaInst.GetAttribute("CooldownMax"));
        var katRes = RunQuickDuel(repo, katanaInst);
        Assert.True(katRes.Player1TotalDamageDealt >= 15.0, $"武士刀 1.0.0 实战未正常造成伤害: {katRes.Player1TotalDamageDealt}");

        // 2. 河豚 1.0.0：白银 10 毒 10.0s CD，实战施加剧毒
        var puffer = LoadHist("91766035-9d5c-49df-b6b1-25ff7328af5b", "v5_1.0.0");
        Assert.Equal("Silver", puffer.StartingTier);
        var pufferInst = new CardInstance(puffer, CardTier.Silver, null, "puf_1");
        Assert.Equal(10.0, pufferInst.GetAttribute("PoisonApplyAmount"));
        Assert.Equal(10000.0, pufferInst.GetAttribute("CooldownMax"));
        var pufRes = RunQuickDuel(repo, pufferInst);
        Assert.Contains(pufRes.Events, e => e.Type == CombatEventType.PoisonApplied);

        // 3. 病毒 1.0.0：白银 1 毒 12s CD + 摧毁小型物重做，实战正常执行
        var virus = LoadHist("020a0ec0-21e6-41af-899f-063573ba9ca5", "v5_1.0.0");
        Assert.Equal("Silver", virus.StartingTier);
        var virusInst = new CardInstance(virus, CardTier.Silver, null, "vir_1");
        Assert.Equal(1.0, virusInst.GetAttribute("PoisonApplyAmount"));
        Assert.Equal(12000.0, virusInst.GetAttribute("CooldownMax"));
        var virRes = RunQuickDuel(repo, virusInst);
        Assert.Contains(virRes.Events, e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "vir_1");

        // 4. 轨道炮 1.0.0：白银 300 伤 11s CD（现版黄金），实战单发 >= 300 伤害
        var railgun = LoadHist("e6451368-8fdf-48ae-8369-cb09cca48749", "v5_1.0.0");
        Assert.Equal("Silver", railgun.StartingTier);
        var railInst = new CardInstance(railgun, CardTier.Silver, null, "rail_1");
        Assert.Equal(300.0, railInst.GetAttribute("DamageAmount"));
        Assert.Equal(11000.0, railInst.GetAttribute("CooldownMax"));
        var railRes = RunQuickDuel(repo, railInst);
        Assert.True(railRes.Player1TotalDamageDealt >= 300.0, $"轨道炮 1.0.0 伤害异常: {railRes.Player1TotalDamageDealt}");

        // 5. 显示屏蜥蜴 1.0.0：青铜 6 毒 9s CD
        var lizard = LoadHist("b263ef6f-02a9-449b-b9c5-74ec0e6cbfc9", "v5_1.0.0");
        Assert.Equal("Bronze", lizard.StartingTier);
        var lizInst = new CardInstance(lizard, CardTier.Bronze, null, "liz_1");
        Assert.Equal(6.0, lizInst.GetAttribute("PoisonApplyAmount"));
        Assert.Equal(9000.0, lizInst.GetAttribute("CooldownMax"));

        // 6. 曲柄杖 1.0.0：白银 16 伤 6s CD + 中型武器光环
        var crook = LoadHist("d903dda8-9c30-4325-a727-c885ad972025", "v5_1.0.0");
        Assert.Equal("Silver", crook.StartingTier);
        Assert.True(crook.Auras.Count >= 1);
        var crookInst = new CardInstance(crook, CardTier.Silver, null, "crk_1");
        Assert.Equal(16.0, crookInst.GetAttribute("DamageAmount"));
        Assert.Equal(6000.0, crookInst.GetAttribute("CooldownMax"));

        // 7. 广告牌 1.0.0：黄金 200 护盾 7s CD，实战提供护盾
        var billboard = LoadHist("18e2e46f-6419-44b3-80fa-11b13bc7b831", "v5_1.0.0");
        Assert.Equal("Gold", billboard.StartingTier);
        var bbInst = new CardInstance(billboard, CardTier.Gold, null, "bb_1");
        Assert.Equal(200.0, bbInst.GetAttribute("ShieldApplyAmount"));
        Assert.Equal(7000.0, bbInst.GetAttribute("CooldownMax"));
        var bbRes = RunQuickDuel(repo, bbInst);
        Assert.True(bbRes.Player1TotalShieldGained >= 200.0, $"广告牌 1.0.0 护盾异常: {bbRes.Player1TotalShieldGained}");

        // 8. 投矛器 1.0.0：青铜 20 伤 11s CD + 冷却缩减光环
        var atlatl = LoadHist("b2681448-9dec-47c7-bb4f-58c51830735d", "v5_1.0.0");
        Assert.Equal("Bronze", atlatl.StartingTier);
        Assert.True(atlatl.Auras.Count >= 1);
        var atlInst = new CardInstance(atlatl, CardTier.Bronze, null, "atl_1");
        Assert.Equal(20.0, atlInst.GetAttribute("DamageAmount"));
        Assert.Equal(11000.0, atlInst.GetAttribute("CooldownMax"));

        // 9. 鹰之符印 12.0：白银、尺寸 Small（20.3 为 Medium）
        var eagle = LoadHist("5b4b3685-aa1d-477e-aed5-805813faa2b2", "v59_12.0");
        Assert.Equal("Small", eagle.Size);
        Assert.Equal(CardSize.Small, eagle.CardSize);
        Assert.Equal(2, eagle.Abilities.Count);

        // 10. 万剑之王 3.0.0：传奇双键 ('Diamond','Legendary')，100 伤 7s CD
        var sos = LoadHist("e5af5b7c-2e8f-4135-8e14-8d1ea71908de", "v16_3.0.0");
        Assert.Equal("Legendary", sos.StartingTier);
        Assert.NotNull(sos.Tiers);
        Assert.True(sos.Tiers!.ContainsKey("Diamond") && sos.Tiers.ContainsKey("Legendary"));
        var sosInst = new CardInstance(sos, CardTier.Legendary, null, "sos_1");
        Assert.Equal(100.0, sosInst.GetAttribute("DamageAmount"));
        Assert.Equal(7000.0, sosInst.GetAttribute("CooldownMax"));

        // 11. 采掘工具 3.0.0：白银 1s 充能 6s CD
        var exc = LoadHist("3f4a5b6c-7d8e-9f0a-1b2c-3d4e5f6a7b8c", "v16_3.0.0");
        Assert.Equal("Silver", exc.StartingTier);
        var excInst = new CardInstance(exc, CardTier.Silver, null, "exc_1");
        Assert.Equal(1000.0, excInst.GetAttribute("ChargeAmount"));
        Assert.Equal(6000.0, excInst.GetAttribute("CooldownMax"));
    }

    // ── 辅助工具 ───────────────────────────────────────────────────────────────

    private static CombatResult RunQuickDuel(GameDataRepository repo, CardInstance p1Item)
    {
        var p1 = new PlayerState("iconic_p1", "P1", HeroNames.Vanessa, 1000);
        var p2 = new PlayerState("iconic_p2", "P2", HeroNames.Pygmalien, 1000);
        Assert.True(p1.Hand.TryPlaceOrShift(p1Item, 0));
        // 给对手放 1 张原版卡避免空阵
        var oppItem = repo.GetCard("54f957f2-9522-486b-a7c6-bb234f74846c") ?? repo.AlwaysSpawnableItems[0];
        p2.Hand.TryPlaceOrShift(new CardInstance(oppItem, oppItem.DefaultTier, null, "opp_1"), 0);
        return CombatSimulator.Simulate(repo, p1, p2, seed: 10001, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false);
    }

    private static CardTier PickHistoricalTier(CardTemplate tpl, bool highest)
    {
        if (tpl.Tiers == null || tpl.Tiers.Count == 0)
            return tpl.DefaultTier;
        var valid = tpl.Tiers.Keys
            .Select(k => Enum.TryParse<CardTier>(k, true, out var ct) ? (CardTier?)ct : null)
            .Where(ct => ct.HasValue)
            .Select(ct => ct!.Value)
            .OrderBy(ct => ct)
            .ToList();
        if (valid.Count == 0)
            return tpl.DefaultTier;
        return highest ? valid[^1] : valid[0];
    }

    private static void CheckTriggerKnown(RuleNode? trigger, string path, List<string> sink)
    {
        if (trigger == null || string.IsNullOrEmpty(trigger.Type)) return;
        if (!AbilityExecutor.IsKnownTriggerType(trigger.Type))
            sink.Add($"UNSUPPORTED_TRIGGER:{trigger.Type}@{path}");
        if (string.Equals(trigger.Type, "TTriggerOr", StringComparison.Ordinal) && trigger.Triggers != null)
        {
            for (int i = 0; i < trigger.Triggers.Count; i++)
                CheckTriggerKnown(trigger.Triggers[i], $"{path}.Or[{i}]", sink);
        }
    }

    private static void CollectUnknownRuleTypes(object? root, string path, List<string> sink)
    {
        if (root == null) return;
        string json = JsonSerializer.Serialize(root);
        using var doc = JsonDocument.Parse(json);
        WalkJsonForTypes(doc.RootElement, path, sink);
    }

    private static void WalkJsonForTypes(JsonElement el, string path, List<string> sink)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Name == "$type" && prop.Value.ValueKind == JsonValueKind.String)
                {
                    string t = prop.Value.GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(t) && !RuleTypeRegistry.KnownTypes.Contains(t))
                        sink.Add($"{t}@{path}");
                }
                else
                {
                    WalkJsonForTypes(prop.Value, $"{path}.{prop.Name}", sink);
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var item in el.EnumerateArray())
                WalkJsonForTypes(item, $"{path}[{idx++}]", sink);
        }
    }

    // ── GET /api/mods/history/pack 流式分发与强 ETag 304 行为单测 ────────────────

    [Fact]
    public async Task HistoryPackEndpoint_Returns200WithBzPackBytesAndSupportsRange()
    {
        await RunWithModEndpointsHostAsync(async (http, modHost) =>
        {
            Assert.True(modHost.HistoricalCatalog.IsLoaded);
            string diskPackPath = modHost.HistoricalCatalog.ResolvedPackPath;
            Assert.False(string.IsNullOrWhiteSpace(diskPackPath));
            Assert.True(File.Exists(diskPackPath));

            byte[] expectedDiskBytes = await File.ReadAllBytesAsync(diskPackPath);
            string expectedSha = Convert.ToHexString(SHA256.HashData(expectedDiskBytes)).ToLowerInvariant();
            Assert.Equal(expectedSha, modHost.HistoricalCatalog.PackSha256, ignoreCase: true);

            // 1. 全量流式下载 200：校验 Content-Type / ETag / X-Historical-Pack-Sha256 / BZHP0001 头 / SHA-256 一致
            using (var resp = await http.GetAsync("/api/mods/history/pack"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("application/octet-stream", resp.Content.Headers.ContentType?.MediaType);
                Assert.NotNull(resp.Headers.ETag);
                Assert.Equal($"\"hist-pack-{expectedSha}\"", resp.Headers.ETag!.Tag);
                Assert.True(resp.Headers.TryGetValues("X-Historical-Pack-Sha256", out var shaHeaderValues));
                Assert.Equal(expectedSha, shaHeaderValues!.First(), ignoreCase: true);

                byte[] body = await resp.Content.ReadAsByteArrayAsync();
                Assert.Equal(expectedDiskBytes.Length, body.Length);
                Assert.True(body.Length > 32);
                Assert.Equal("BZHP0001", Encoding.ASCII.GetString(body, 0, 8));
                Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());
            }

            // 2. Range 断点续传校验：bytes=0-7 返回 206 Partial Content 且前 8 字节为 BZHP0001
            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/api/mods/history/pack");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 7);
            using (var rangeResp = await http.SendAsync(rangeReq))
            {
                Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
                byte[] headerSlice = await rangeResp.Content.ReadAsByteArrayAsync();
                Assert.Equal(8, headerSlice.Length);
                Assert.Equal("BZHP0001", Encoding.ASCII.GetString(headerSlice));
            }
        });
    }

    [Fact]
    public async Task HistoryPackEndpoint_Returns304OnMatchingEtag_And200OnMismatchedEtag()
    {
        await RunWithModEndpointsHostAsync(async (http, modHost) =>
        {
            Assert.True(modHost.HistoricalCatalog.IsLoaded);
            long expectedBytesLength = new FileInfo(modHost.HistoricalCatalog.ResolvedPackPath).Length;

            EntityTagHeaderValue? etag;
            using (var firstResp = await http.GetAsync("/api/mods/history/pack"))
            {
                Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
                etag = firstResp.Headers.ETag;
                Assert.NotNull(etag);
            }

            // 1. 携带匹配的强 ETag（If-None-Match）必须命中 304 Not Modified 且返回空响应体
            using (var req304 = new HttpRequestMessage(HttpMethod.Get, "/api/mods/history/pack"))
            {
                req304.Headers.IfNoneMatch.Add(etag!);
                using var resp304 = await http.SendAsync(req304);
                Assert.Equal(HttpStatusCode.NotModified, resp304.StatusCode);
                Assert.Equal(etag!.Tag, resp304.Headers.ETag?.Tag);
                byte[] emptyBody = await resp304.Content.ReadAsByteArrayAsync();
                Assert.Empty(emptyBody);
            }

            // 2. 携带过期/不匹配的 ETag 时必须回落 200 并返回完整合法数据包
            using (var req200 = new HttpRequestMessage(HttpMethod.Get, "/api/mods/history/pack"))
            {
                req200.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"hist-pack-stale-mismatch\""));
                using var resp200 = await http.SendAsync(req200);
                Assert.Equal(HttpStatusCode.OK, resp200.StatusCode);
                byte[] fullBody = await resp200.Content.ReadAsByteArrayAsync();
                Assert.Equal(expectedBytesLength, fullBody.Length);
                Assert.Equal("BZHP0001", Encoding.ASCII.GetString(fullBody, 0, 8));
            }
        });
    }

    private static async Task RunWithModEndpointsHostAsync(Func<HttpClient, ServerModHost, Task> body)
    {
        var fx = SharedGameDataFixture.Shared;
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_hist_pack_ep_{Guid.NewGuid():N}");
        string tempState = Path.Combine(tempRoot, "state");
        string tempModsDir = Path.Combine(tempRoot, "mods");
        Directory.CreateDirectory(tempState);
        Directory.CreateDirectory(tempModsDir);

        Persistence? db = null;
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            db = new Persistence(Path.Combine(tempState, "state.db"));
            var accounts = new AccountStore(db);
            var modHost = new ServerModHost(
                fx.Repo,
                fx.DataDir,
                tempState,
                fx.CreateValidCardIdsCopy(),
                modsRootOverride: tempModsDir);

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(accounts);
            builder.Services.AddSingleton(new SessionStore());
            builder.Services.AddSingleton(modHost);

            app = builder.Build();
            ModEndpoints.Map(app);
            await app.StartAsync();

            string baseUrl = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };

            await body(http, modHost);
        }
        finally
        {
            http?.Dispose();
            if (app != null)
            {
                try { await app.StopAsync(); } catch { }
                try { await app.DisposeAsync(); } catch { }
            }
            db?.Dispose();
            try { SqliteConnection.ClearAllPools(); } catch { }
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }
}
