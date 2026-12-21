using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Domain.Tooltips;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave v17.9 三项群反馈真 Bug 的红→绿行为回归测试：
/// 1. Bug G（BUG-8V9C）：灵魂缝合双同卡（两张卷云之羽，仅其一与风筝缝合）严格实例隔离，
///    同模板未缝合副本 100% 保持原卡名与原词条零污染，缝合卡自身零裸露 attr.* 占位符；
/// 2. Bug B（船骸 Shipwreck 多重附魔文案消失）：服务端全库空 Abilities 卡多附魔文案完备性 +
///    PC 端新版 CardTooltipData.GetCurrentTooltipEntriesOfType 唯一根入口挂钩验证（修复 GetPassiveTooltipBlock 绕过旧钩子）；
/// 3. Bug C（#6151 闪卡双开关不能单独开）：解锁全部闪卡与自动装备闪卡 100% 独立保存、备份往返、四象限生效与 Hub UI 解耦。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Wave179_GraftEnchantFoilTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private const string CirrusFeatherId = "5c32e9bb-bf6e-43e7-ae62-494bc250c553";
    private const string KiteId = "80d4de6b-33f5-492c-85f5-f20d14241c5a";
    private const string ShipwreckId = "ea887c05-b3e9-4a3c-abc6-0181bdf6bc5a";

    private readonly Wave2CLauncherAssemblyFixture _launcherFx;

    private static SharedGameDataFixture.SharedGameDataSnapshot SharedFx => SharedGameDataFixture.Shared;
    private static string RepoRoot => TestDataLocator.ResolveRepoRoot();

    public Wave179_GraftEnchantFoilTests(Wave2CLauncherAssemblyFixture launcherFx)
    {
        _launcherFx = launcherFx;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 1. Bug G（BUG-8V9C）：灵魂缝合实例级隔离 + 零 attr.* 占位符泄露
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void BugG_ServerGraftedBinding_IsInstanceOnly_NoVanillaStandaloneTemplateId_AndProvidesAttrFallbacks()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"w179_bugg_srv_{Guid.NewGuid():N}");
        string tempState = Path.Combine(tempRoot, "state");
        string tempMods = Path.Combine(tempRoot, "mods");
        Directory.CreateDirectory(tempState);
        Directory.CreateDirectory(tempMods);
        try
        {
            var modHost = new ServerModHost(
                SharedFx.Repo,
                SharedFx.DataDir,
                tempState,
                SharedFx.CreateValidCardIdsCopy(),
                modsRootOverride: tempMods);

            var featherTpl = SharedFx.Repo.GetCard(CirrusFeatherId)!;
            var kiteTpl = SharedFx.Repo.GetCard(KiteId)!;
            Assert.NotNull(featherTpl);
            Assert.NotNull(kiteTpl);

            var run = new RunState
            {
                RunId = "run_bugg_dual_feather",
                Hero = EHero.Stelle,
                Day = 9,
                Hour = 1,
                State = ERunState.Choice,
            };

            // 1) 右侧卷云之羽：与风筝灵魂缝合（变异催化剂）
            var graftedCore = new CardInstance(featherTpl, CardTier.Diamond, "Shiny", "itm_feather_grafted");
            var graftedData = graftedCore.ApplyGraftedSoul(
                kiteTpl,
                GraftedCardData.RecipeMutantCatalyst,
                maxEnchantSlots: 2,
                donorTier: CardTier.Diamond);
            var graftedEntry = new RunState.CardEntry
            {
                InstanceId = graftedCore.InstanceId,
                TemplateId = Guid.Parse(CirrusFeatherId),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_7,
                Enchantment = EEnchantmentType.Shiny,
                GraftedData = graftedData,
            };
            graftedEntry.BindAlignedCoreCard(graftedCore);
            run.Cards[graftedEntry.InstanceId] = graftedEntry;

            // 2) 左侧未缝合的同模板卷云之羽
            var plainCore = new CardInstance(featherTpl, CardTier.Diamond, "Shiny", "itm_feather_plain");
            var plainEntry = new RunState.CardEntry
            {
                InstanceId = plainCore.InstanceId,
                TemplateId = Guid.Parse(CirrusFeatherId),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_0,
                Enchantment = EEnchantmentType.Shiny,
            };
            plainEntry.BindAlignedCoreCard(plainCore);
            run.Cards[plainEntry.InstanceId] = plainEntry;

            // 3) 反向镜渊倒转仪实例 & 4) 以卷云之羽(含 Custom_0)为供体的缝合卡，验证供体 Custom_* 不泄露/不串台
            var revCore = new CardInstance(kiteTpl, CardTier.Gold, null, "itm_kite_reversed")
            {
                IsDirectionReversed = true,
            };
            var revEntry = new RunState.CardEntry
            {
                InstanceId = revCore.InstanceId,
                TemplateId = Guid.Parse(KiteId),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Gold,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Stash,
                Socket = EContainerSocketId.Socket_0,
            };
            revEntry.BindAlignedCoreCard(revCore);
            run.Cards[revEntry.InstanceId] = revEntry;

            var kiteHostCore = new CardInstance(kiteTpl, CardTier.Gold, null, "itm_kite_grafted_feather");
            var kiteGraftedData = kiteHostCore.ApplyGraftedSoul(
                featherTpl,
                GraftedCardData.RecipeDualCore,
                maxEnchantSlots: 2,
                donorTier: CardTier.Diamond);
            var kiteHostEntry = new RunState.CardEntry
            {
                InstanceId = kiteHostCore.InstanceId,
                TemplateId = Guid.Parse(KiteId),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Gold,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Stash,
                Socket = EContainerSocketId.Socket_2,
                GraftedData = kiteGraftedData,
            };
            kiteHostEntry.BindAlignedCoreCard(kiteHostCore);
            run.Cards[kiteHostEntry.InstanceId] = kiteHostEntry;

            var bindings = modHost.CollectActiveVisualBindings(run);

            // 未缝合的同模板卷云之羽绝不能出现在实例绑定中
            Assert.False(bindings.ContainsKey("itm_feather_plain"), "未缝合的同模板卷云之羽不应生成任何缝合覆写绑定");
            Assert.True(bindings.TryGetValue("itm_feather_grafted", out var gBind));
            Assert.NotNull(gBind);

            // 实例专属标记：CustomCardVisualBinding 必须声明 InstanceOnly=true 且不得将原版模板 UUID 填入 StandaloneTemplateId
            PropertyInfo? instOnlyProp = typeof(CustomCardVisualBinding).GetProperty("InstanceOnly", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(instOnlyProp);
            Assert.True((bool)instOnlyProp!.GetValue(gBind)!, "缝合绑定必须标记 InstanceOnly=true，阻断双端写入模板桶");
            Assert.True(string.IsNullOrEmpty(gBind!.StandaloneTemplateId),
                $"原版卡缝合实例绝不可将原版 TemplateId 写入 StandaloneTemplateId，否则会污染同模板未缝合副本，实际={gBind.StandaloneTemplateId}");

            // 镜渊倒转仪同样必须标记 InstanceOnly=true 且清空 StandaloneTemplateId
            Assert.True(bindings.TryGetValue("itm_kite_reversed", out var rBind));
            Assert.True((bool)instOnlyProp.GetValue(rBind)!, "镜渊倒转实例必须标记 InstanceOnly=true");
            Assert.True(string.IsNullOrEmpty(rBind!.StandaloneTemplateId), "镜渊倒转实例不得写入原版 StandaloneTemplateId");

            // 缝合卡自身所有 {attr.*} 占位符必须在 TierAttributes 中具备有效兜底值（防客户端缺属性裸露 attr.*）
            Assert.NotNull(gBind.TierAttributes);
            Assert.True(gBind.TierAttributes!.TryGetValue("Diamond", out var gDiamondAttrs) && gDiamondAttrs != null,
                "缝合卡绑定必须携带当前品阶 TierAttributes 兜底数值表");
            foreach (string line in gBind.ActiveTooltipsZh.Concat(gBind.PassiveTooltipsZh))
            {
                foreach (Match m in Regex.Matches(line, @"\{attr\.([A-Za-z0-9_]+)\}"))
                {
                    string attrName = m.Groups[1].Value;
                    Assert.True(gDiamondAttrs!.ContainsKey(attrName),
                        $"缝合卡词条 \"{line}\" 引用了 {{attr.{attrName}}}，但 TierAttributes 缺少对应兜底数值！");
                }
            }

            // 以含 Custom_0 的卷云之羽作为供体时，供体词条不得遗留未解析的 {attr.Custom_0}（ApplyGraftedSoul 跳过 Custom_*）
            Assert.True(bindings.TryGetValue("itm_kite_grafted_feather", out var kBind));
            foreach (string line in kBind!.ActiveTooltipsZh.Concat(kBind.PassiveTooltipsZh))
            {
                Assert.DoesNotContain("{attr.Custom_", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("{ability.", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("{aura.", line, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugG_PcLocalizationOverlay_InstanceScopedOverride_NeverPollutesUngraftedSameTemplateSibling()
    {
        Type l10nType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Modules.LocalizationOverlayModule", throwOnError: true)!;
        Type ovType = _launcherFx.ModSdkAssembly.GetType("BazaarModSdk.CardTextOverride", throwOnError: true)!;

        object l10n = Activator.CreateInstance(l10nType)!;
        MethodInfo regCard = l10nType.GetMethod("RegisterCardTextOverride", BindingFlags.Public | BindingFlags.Instance)!;
        MethodInfo tryResolve = l10nType.GetMethod("TryResolveCardMetadata", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo mergeForTest = l10nType.GetMethod("MergeCardOverridesForTest", BindingFlags.NonPublic | BindingFlags.Static)!;

        // 模拟一条带 InstanceId 且同时带原版 TemplateId 与 IsPatchOverride=true 的缝合实例覆写
        object graftedOv = Activator.CreateInstance(ovType)!;
        ovType.GetProperty("ModId")!.SetValue(graftedOv, "wonderland-expeditions");
        ovType.GetProperty("Locale")!.SetValue(graftedOv, "zh-CN");
        ovType.GetProperty("InstanceId")!.SetValue(graftedOv, "itm_feather_grafted");
        ovType.GetProperty("CustomCardId")!.SetValue(graftedOv, CirrusFeatherId);
        ovType.GetProperty("TemplateId")!.SetValue(graftedOv, CirrusFeatherId);
        ovType.GetProperty("IsPatchOverride")!.SetValue(graftedOv, true);
        ovType.GetProperty("Priority")!.SetValue(graftedOv, 500);
        ovType.GetProperty("Title")!.SetValue(graftedOv, "【缝合】卷云之羽 × 风筝");
        ovType.GetProperty("ActiveTooltips")!.SetValue(graftedOv, new[] { "此物品停止飞行", "〔缝合主动〕{attr.FlyingTargets}件小型物品开始飞行" });
        ovType.GetProperty("PassiveTooltips")!.SetValue(graftedOv, new[] { "〔缝合被动〕当有小型物品开始飞行时，充能该物品{attr.ChargeAmount}秒" });

        using var handle = (IDisposable)regCard.Invoke(l10n, new[] { graftedOv })!;

        // 1) 缝合卡自身（匹配 InstanceId）必须命中
        object?[] argsGrafted = { "itm_feather_grafted", null, CirrusFeatherId, null };
        bool hitGrafted = (bool)tryResolve.Invoke(l10n, argsGrafted)!;
        Assert.True(hitGrafted);
        Assert.Equal("【缝合】卷云之羽 × 风筝", ovType.GetProperty("Title")!.GetValue(argsGrafted[3]));

        // 2) 同模板的另一张未缝合卷云之羽：绝不可被缝合卡覆写污染！
        object?[] argsPlain = { "itm_feather_plain", null, CirrusFeatherId, null };
        bool hitPlain = (bool)tryResolve.Invoke(l10n, argsPlain)!;
        Assert.False(hitPlain, "同模板未缝合副本绝不可通过 TemplateId 桶误命中另一实例的缝合 CardTextOverride！");
        Assert.Null(argsPlain[3]);

        // 3) MergeCardOverrides 存在同模板原位 Patch + 另一实例缝合覆写时，未缝合副本只能命中模板 Patch
        object tplPatch = Activator.CreateInstance(ovType)!;
        ovType.GetProperty("ModId")!.SetValue(tplPatch, "historical-balance");
        ovType.GetProperty("Locale")!.SetValue(tplPatch, "zh-CN");
        ovType.GetProperty("TemplateId")!.SetValue(tplPatch, CirrusFeatherId);
        ovType.GetProperty("IsPatchOverride")!.SetValue(tplPatch, true);
        ovType.GetProperty("Priority")!.SetValue(tplPatch, 100);
        ovType.GetProperty("Title")!.SetValue(tplPatch, "卷云之羽");

        Array arr = Array.CreateInstance(ovType, 2);
        arr.SetValue(graftedOv, 0);
        arr.SetValue(tplPatch, 1);

        object? mergedPlain = mergeForTest.Invoke(null, new object?[] { arr, "itm_feather_plain", null, CirrusFeatherId });
        Assert.NotNull(mergedPlain);
        Assert.Equal("卷云之羽", ovType.GetProperty("Title")!.GetValue(mergedPlain));
        Assert.Null(ovType.GetProperty("ActiveTooltips")!.GetValue(mergedPlain));
    }

    [Fact]
    public async Task BugG_PcModContentSyncClient_ActiveInstanceOnlyBinding_DoesNotWriteTemplateIdToVisualOrText()
    {
        Type syncType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Core.ModContentSyncClient", throwOnError: true)!;
        object syncInst = syncType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        MethodInfo extractMethod = syncType.GetMethod("ExtractBindingObjectAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ps = extractMethod.GetParameters();

        Type jObjectType = ps[0].ParameterType;
        MethodInfo parseMethod = jObjectType.GetMethod("Parse", new[] { typeof(string) })!;
        object bo = parseMethod.Invoke(null, new object[]
        {
            $$"""
            {
              "instanceId": "itm_feather_grafted",
              "customId": "{{CirrusFeatherId}}",
              "modId": "wonderland-expeditions",
              "standaloneTemplateId": "{{CirrusFeatherId}}",
              "baseVisualTemplateId": "{{CirrusFeatherId}}",
              "cardType": "Item",
              "size": "Small",
              "titleZh": "【缝合】卷云之羽 × 风筝",
              "activeTooltipsZh": ["此物品停止飞行", "〔缝合主动〕{attr.FlyingTargets}件小型物品开始飞行"],
              "isPatchOverride": true,
              "instanceOnly": true,
              "flipArtHorizontal": true
            }
            """
        })!;

        object shaCache = Activator.CreateInstance(ps[3].ParameterType)!;
        object contents = Activator.CreateInstance(ps[4].ParameterType)!;
        IList visuals = (IList)Activator.CreateInstance(ps[5].ParameterType)!;
        IList texts = (IList)Activator.CreateInstance(ps[6].ParameterType)!;

        await (Task)extractMethod.Invoke(syncInst, new object?[]
        {
            bo, "itm_feather_grafted", true, shaCache, contents, visuals, texts, false, CancellationToken.None
        })!;

        Assert.Single(texts);
        object textOv = texts[0]!;
        Assert.Equal("itm_feather_grafted", textOv.GetType().GetProperty("InstanceId")!.GetValue(textOv));
        Assert.Null(textOv.GetType().GetProperty("TemplateId")!.GetValue(textOv));

        Assert.Single(visuals);
        object visOv = visuals[0]!;
        Assert.Equal("itm_feather_grafted", visOv.GetType().GetProperty("InstanceId")!.GetValue(visOv));
        Assert.Null(visOv.GetType().GetProperty("TemplateId")!.GetValue(visOv));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 2. Bug B（沉船 / 船骸 Shipwreck 多重附魔后附魔文案消失）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void BugB_ServerMultiEnchantSideband_ShipwreckAndAllEmptyAbilityItems_ProduceFullLocalizedExtraLines()
    {
        var repo = SharedFx.Repo;
        var shipwreckTpl = repo.GetCard(ShipwreckId)!;
        Assert.NotNull(shipwreckTpl);

        var run = new RunState
        {
            RunId = "run_bugb_shipwreck",
            Hero = EHero.Dooley,
            Day = 10,
            Hour = 2,
            State = ERunState.Choice,
            CustomRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant }.CloneNormalized(),
        };

        var core = new CardInstance(shipwreckTpl, CardTier.Diamond, null, "itm_shipwreck_1");
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(ShipwreckId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        entry.BindAlignedCoreCard(core);
        run.Cards[entry.InstanceId] = entry;

        // 依次附魔 致命 -> 冰霜 -> 疾速，复现截图：Turbo 为主附魔，Icy/Deadly 在副槽，标题「冰霜 · 疾速 · 致命」
        Assert.True(EnchantmentConvergenceHub.ApplyToEntry(run, entry, "Deadly").Applied);
        Assert.True(EnchantmentConvergenceHub.ApplyToEntry(run, entry, "Icy").Applied);
        Assert.True(EnchantmentConvergenceHub.ApplyToEntry(run, entry, "Turbo").Applied);
        Assert.Equal("Turbo", core.Enchantment);

        MethodInfo buildSideband = typeof(ModEndpoints).GetMethod(
            "BuildMultiEnchantmentSideband",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.NotNull(buildSideband);

        var sideband = (IDictionary)buildSideband.Invoke(null, new object?[]
        {
            run,
            CardInstance.UnlimitedEnchantmentSlots,
            repo.Localization
        })!;

        Assert.True(sideband.Contains("itm_shipwreck_1"));
        object dto = sideband["itm_shipwreck_1"]!;
        string titlePrefix = (string)dto.GetType().GetProperty("TitlePrefixRich")!.GetValue(dto)!;
        var extraLines = (List<string>)dto.GetType().GetProperty("ExtraLinesZh")!.GetValue(dto)!;

        Assert.Contains("冰霜", titlePrefix);
        Assert.Contains("疾速", titlePrefix);
        Assert.Contains("致命", titlePrefix);
        Assert.Contains(extraLines, l => l.Contains("附魔效果（3）", StringComparison.Ordinal));
        Assert.Contains(extraLines, l => l.Contains("【冰霜】", StringComparison.Ordinal) && l.Contains("0.5", StringComparison.Ordinal));
        Assert.Contains(extraLines, l => l.Contains("【致命】", StringComparison.Ordinal) && l.Contains("50", StringComparison.Ordinal));
        Assert.All(extraLines, l =>
        {
            Assert.DoesNotContain("{ability.", l, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{aura.", l, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{attr.", l, StringComparison.OrdinalIgnoreCase);
        });

        // 全库横扫所有 Abilities 为空但带 >= 3 种附魔的物品（覆盖全部 46 张与 Shipwreck 同结构卡牌）
        var emptyAbilityItems = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && (c.Abilities == null || c.Abilities.Count == 0)
                && c.Enchantments != null
                && c.Enchantments.Keys.Count(k => !string.Equals(k, "Tiny", StringComparison.OrdinalIgnoreCase)) >= 3)
            .ToList();
        Assert.True(emptyAbilityItems.Count >= 30, $"预期至少扫描 30 张空 Abilities 附魔卡，实际={emptyAbilityItems.Count}");

        foreach (var tpl in emptyAbilityItems)
        {
            var enchs = tpl.Enchantments!.Keys
                .Where(k => !string.Equals(k, "Tiny", StringComparison.OrdinalIgnoreCase))
                .Take(3)
                .ToList();
            var ci = new CardInstance(tpl, CardTier.Diamond, null, $"sweep_{tpl.Id}");
            foreach (var e in enchs)
                ci.TryApplyEnchantmentUnified(e, DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);

            foreach (var e in enchs)
            {
                var lines = TooltipFormatter.FormatEnchantmentTooltipsForInstance(ci, e, repo.Localization);
                Assert.NotEmpty(lines);
                foreach (var ln in lines)
                {
                    Assert.DoesNotContain("{ability.", ln, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("{aura.", ln, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("{attr.", ln, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    private sealed class FakeItemCardForTooltip
    {
        public string InstanceId { get; init; } = string.Empty;
        public string TemplateId { get; init; } = string.Empty;
        public string Enchantment { get; init; } = "Turbo";
        public string Tier { get; init; } = "Diamond";
    }

    private sealed class FakeNewCardTooltipData
    {
        public FakeItemCardForTooltip CardInstance { get; init; } = new();
        public List<TTooltip> GetCurrentTooltipEntriesOfType(ETooltipType tooltipType) => new();
        public List<TLocalizableText> GetCurrentTooltipsOfType(ETooltipType tooltipType) => new();
    }

    private sealed class FakeLegacyCardTooltipData
    {
        public FakeItemCardForTooltip CardInstance { get; init; } = new();
        public List<TLocalizableText> GetCurrentTooltipsOfType(ETooltipType tooltipType) => new();
    }

    [Fact]
    public void BugB_PcLocalizationOverlay_HooksGetCurrentTooltipEntriesOfType_AndAppendsShipwreckMultiEnchantPassives()
    {
        Type l10nType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Modules.LocalizationOverlayModule", throwOnError: true)!;
        Type syncType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Core.ModContentSyncClient", throwOnError: true)!;
        Type multiEntryType = syncType.GetNestedType("MultiEnchantmentEntry", BindingFlags.Public | BindingFlags.NonPublic)!;

        // 1) 必须存在新版原版 GetCurrentTooltipEntriesOfType 唯一根入口挂钩及选择器
        MethodInfo? entriesPostfix = l10nType.GetMethod(
            "CardTooltipGetTooltipEntriesOfTypePostfix",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(entriesPostfix);

        MethodInfo? preferEntriesMethod = l10nType.GetMethod(
            "ShouldPreferTooltipEntriesHook",
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(preferEntriesMethod);
        Assert.True((bool)preferEntriesMethod!.Invoke(null, new object[] { typeof(FakeNewCardTooltipData), typeof(ETooltipType) })!,
            "存在 GetCurrentTooltipEntriesOfType(ETooltipType) 时必须优先将其作为唯一根入口，彻底修复新版 GetPassiveTooltipBlock() 绕过旧钩子");
        Assert.False((bool)preferEntriesMethod.Invoke(null, new object[] { typeof(FakeLegacyCardTooltipData), typeof(ETooltipType) })!,
            "老版客户端无 GetCurrentTooltipEntriesOfType 时应回退挂钩 GetCurrentTooltipsOfType");

        // 2) 直接以船骸（3 重附魔：冰霜 · 疾速 · 致命，主附魔疾速）的真实 List<TTooltip> 驱动 Postfix，
        //    验证所有额外附魔行（── 附魔效果（3）── / 【冰霜】 / 【致命】）就地追加到原 List<TTooltip> 且 0 重复！
        object l10nInst = Activator.CreateInstance(l10nType)!;
        PropertyInfo instProp = l10nType.GetProperty("Instance", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        FieldInfo cardInstPropField = l10nType.GetField("_tooltipCardInstanceProp", BindingFlags.NonPublic | BindingFlags.Static)!;
        FieldInfo getCardInstField = l10nType.GetField("_getTooltipCardInstance", BindingFlags.NonPublic | BindingFlags.Static)!;
        FieldInfo multiMapField = syncType.GetField("_multiEnchantments", BindingFlags.NonPublic | BindingFlags.Static)!;

        object? prevInst = instProp.GetValue(null);
        object? prevProp = cardInstPropField.GetValue(null);
        object? prevGetter = getCardInstField.GetValue(null);
        object? prevMultiMap = multiMapField.GetValue(null);

        try
        {
            instProp.SetValue(null, l10nInst);
            cardInstPropField.SetValue(null, typeof(FakeNewCardTooltipData).GetProperty(nameof(FakeNewCardTooltipData.CardInstance)));
            getCardInstField.SetValue(null, null);

            object me = Activator.CreateInstance(multiEntryType)!;
            multiEntryType.GetField("All")!.SetValue(me, new[] { "Icy", "Turbo", "Deadly" });
            multiEntryType.GetField("AllZh")!.SetValue(me, new[] { "冰霜", "疾速", "致命" });
            multiEntryType.GetField("TitlePrefixRich")!.SetValue(me, "<color=#66D9FF>冰霜</color> · <color=#6CE5E8>疾速</color> · <color=#FF5C77>致命</color>");
            multiEntryType.GetField("ExtraLinesZh")!.SetValue(me, new[]
            {
                "<color=#9FB2C8>── 附魔效果（3）──</color>",
                "<color=#66D9FF>【冰霜】</color>使用水系物品时，冻结一件物品0.5秒",
                "<color=#FF5C77>【致命】</color>己方水系物品+50%暴击率",
            });

            var mapType = typeof(Dictionary<,>).MakeGenericType(typeof(string), multiEntryType);
            var map = (IDictionary)Activator.CreateInstance(mapType, new object[] { StringComparer.Ordinal })!;
            map["itm_shipwreck_1"] = me;
            multiMapField.SetValue(null, map);

            var tooltipData = new FakeNewCardTooltipData
            {
                CardInstance = new FakeItemCardForTooltip
                {
                    InstanceId = "itm_shipwreck_1",
                    TemplateId = ShipwreckId,
                    Enchantment = "Turbo",
                    Tier = "Diamond",
                }
            };

            var passiveList = new List<TTooltip>
            {
                new() { Content = new TLocalizableText { Text = "己方水系物品+1多重释放" }, TooltipType = ETooltipType.Passive },
                new() { Content = new TLocalizableText { Text = "使用水系物品时，加速一件物品1秒" }, TooltipType = ETooltipType.Passive },
            };

            object?[] invokeArgs = { tooltipData, ETooltipType.Passive, passiveList };
            entriesPostfix!.Invoke(null, invokeArgs);

            var renderedTexts = passiveList.Select(t => t.Content?.Text ?? string.Empty).ToList();
            Assert.Equal(5, renderedTexts.Count);
            Assert.Contains(renderedTexts, s => s.Contains("己方水系物品+1多重释放", StringComparison.Ordinal));
            Assert.Contains(renderedTexts, s => s.Contains("加速一件物品1秒", StringComparison.Ordinal));
            Assert.Contains(renderedTexts, s => s.Contains("── 附魔效果（3）──", StringComparison.Ordinal));
            Assert.Contains(renderedTexts, s => s.Contains("【冰霜】", StringComparison.Ordinal) && s.Contains("0.5", StringComparison.Ordinal));
            Assert.Contains(renderedTexts, s => s.Contains("【致命】", StringComparison.Ordinal) && s.Contains("50%", StringComparison.Ordinal));
            Assert.All(passiveList, t => Assert.Equal(ETooltipType.Passive, t.TooltipType));
        }
        finally
        {
            instProp.SetValue(null, prevInst);
            cardInstPropField.SetValue(null, prevProp);
            getCardInstField.SetValue(null, prevGetter);
            multiMapField.SetValue(null, prevMultiMap);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 3. Bug C（#6151）：解锁全部闪卡与自动装备闪卡 100% 独立开关
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void BugC_ServerFoilSwitches_PersistIndependently_SurviveBackup_AndApplyFourQuadrants()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"w179_bugc_foil_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string dbPath = Path.Combine(tempRoot, "foil_independent.db");
        string stateDir = Path.Combine(tempRoot, "state");
        Directory.CreateDirectory(stateDir);

        try
        {
            const string skin1 = "29af3aaf-b014-be64-59c7-eb5cafba6cfd";
            const string skin2 = "3766432c-8012-0b64-b90f-90bf01b17d84";
            string norm1 = AccountStore.NormalizeCollectibleId(skin1);
            string norm2 = AccountStore.NormalizeCollectibleId(skin2);

            using (var db = new Persistence(dbPath))
            using (var accounts = new AccountStore(db))
            {
                var acc = accounts.GetOrCreateByName("FoilIndependentUser");
                accounts.GrantOwnedCollectibles(acc, [skin1, skin2]);
                accounts.EquipCollectible(acc, "Vanessa", skin2, "card_skin");

                // 象限 A：仅开启「自动装备闪卡」（不开启解锁全部闪卡）
                var prefAutoOnly = accounts.UpdateFoilSkinPreferences(
                    acc,
                    unlockAllFoilCardSkins: false,
                    autoEquipAllFoilSkins: true);
                Assert.False(prefAutoOnly.UnlockAllFoilCardSkins, "单独开启自动装备闪卡不得强制打开解锁全部闪卡");
                Assert.True(prefAutoOnly.AutoEquipAllFoilSkins, "关闭解锁全部闪卡不得强行清零自动装备闪卡");

                // 未解锁全闪卡时，已拥有闪卡数仍为真实开出的 2 张，不偷开未解锁闪卡
                var (totalA, ownedA, openedA) = TempoNetEndpoints.GetFoilCardSkinCounts(acc, accounts, SharedFx.Repo);
                Assert.Equal(1241, totalA);
                Assert.Equal(2, ownedA);
                Assert.Equal(2, openedA);

                // 但配装会自动装备玩家已真实拥有的 2 张闪卡，且手工配装 skin2 保持第 0 位最高优先
                var autoOnlyLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, SharedFx.Repo);
                var vanessaAutoOnly = autoOnlyLoadout.loadouts.Single(l => l.heroId == "Vanessa");
                Assert.Equal(2, vanessaAutoOnly.cardSkinIds.Length);
                Assert.Equal(norm2, vanessaAutoOnly.cardSkinIds[0]);
                Assert.Contains(norm1, vanessaAutoOnly.cardSkinIds);

                // 象限 B：仅开启「解锁全部闪卡」（关闭自动装备）
                var prefUnlockOnly = accounts.UpdateFoilSkinPreferences(
                    acc,
                    unlockAllFoilCardSkins: true,
                    autoEquipAllFoilSkins: false);
                Assert.True(prefUnlockOnly.UnlockAllFoilCardSkins);
                Assert.False(prefUnlockOnly.AutoEquipAllFoilSkins);

                var (_, ownedB, _) = TempoNetEndpoints.GetFoilCardSkinCounts(acc, accounts, SharedFx.Repo);
                Assert.Equal(1241, ownedB);
                var unlockOnlyLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, SharedFx.Repo);
                var vanessaUnlockOnly = unlockOnlyLoadout.loadouts.Single(l => l.heroId == "Vanessa");
                Assert.Single(vanessaUnlockOnly.cardSkinIds);
                Assert.Equal(norm2, vanessaUnlockOnly.cardSkinIds[0]);

                // 象限 C -> 独立关闭 unlock，必须保留 autoEquip=true
                accounts.UpdateFoilSkinPreferences(acc, autoEquipAllFoilSkins: true);
                var prefBoth = accounts.GetFoilSkinPreferences(acc);
                Assert.True(prefBoth.UnlockAllFoilCardSkins);
                Assert.True(prefBoth.AutoEquipAllFoilSkins);

                var prefAfterUnlockOff = accounts.UpdateFoilSkinPreferences(acc, unlockAllFoilCardSkins: false);
                Assert.False(prefAfterUnlockOff.UnlockAllFoilCardSkins);
                Assert.True(prefAfterUnlockOff.AutoEquipAllFoilSkins, "单独关闭解锁全部闪卡时必须保留自动装备闪卡开关状态");

                // 备份导出导入往返同样保留 (unlock=false, autoEquip=true)
                var rules = new PlayerRuleStore(db, modHost: null);
                var backupSvc = new AccountSaveBackupService(db, accounts, rules);
                var exported = backupSvc.ExportAccountBackupZip(acc, sourcePlatform: "test");
                var target = accounts.GetOrCreateByName("FoilImportUser");
                var imp = backupSvc.ImportAccountBackupZip(target, exported.ZipBytes, stateDir: stateDir);
                Assert.True(imp.Ok, imp.Message);

                var importedPref = accounts.GetFoilSkinPreferences(target);
                Assert.False(importedPref.UnlockAllFoilCardSkins);
                Assert.True(importedPref.AutoEquipAllFoilSkins, "存档备份导出导入往返不得把 (unlock=false, autoEquip=true) 清零");
            }

            // 重开 SQLite 验证磁盘持久化后 (unlock=false, autoEquip=true) 不被 Normalize 清零
            using (var db2 = new Persistence(dbPath))
            using (var accounts2 = new AccountStore(db2))
            {
                var reloaded = accounts2.FindByUsername("FoilIndependentUser");
                Assert.NotNull(reloaded);
                var reloadedPref = accounts2.GetFoilSkinPreferences(reloaded!);
                Assert.False(reloadedPref.UnlockAllFoilCardSkins);
                Assert.True(reloadedPref.AutoEquipAllFoilSkins, "重启重载账号后 (unlock=false, autoEquip=true) 必须保持独立状态");
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugC_PcHubUpdateSyncPage_FoilToggleHandlers_DoNotForceToggleEachOther()
    {
        string pagePath = Path.Combine(RepoRoot, "src", "BazaarHub", "UI", "UpdateSyncPage.cs");
        string src = File.ReadAllText(pagePath);

        int idxStart = src.IndexOf("_chkUnlockAllFoil.CheckedChanged", StringComparison.Ordinal);
        Assert.True(idxStart >= 0, "未找到 _chkUnlockAllFoil.CheckedChanged");
        int idxEnd = src.IndexOf("_lblFoilStatus =", idxStart, StringComparison.Ordinal);
        Assert.True(idxEnd > idxStart, "未找到 _lblFoilStatus 初始化锚点");
        string toggleBlock = src.Substring(idxStart, idxEnd - idxStart);

        Assert.DoesNotContain("_chkAutoEquipFoil.Checked = false", toggleBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("_chkUnlockAllFoil.Checked = true", toggleBlock, StringComparison.Ordinal);
    }
}
