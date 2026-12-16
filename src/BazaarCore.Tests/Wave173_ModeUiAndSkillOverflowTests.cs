using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarCore.Models;
using BazaarCore.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave173 PC 客户端 UI 重构、模式三区块正交叠加、海量技能栏溢出总览、侧信道抗抖动与译名/缺字回归行为测试。
/// </summary>
public sealed class Wave173_ModeUiAndSkillOverflowTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private readonly Wave2CLauncherAssemblyFixture _fx;

    public Wave173_ModeUiAndSkillOverflowTests(Wave2CLauncherAssemblyFixture fx) => _fx = fx;

    private static string RepoRoot => TestDataLocator.ResolveRepoRoot();

    private static string ReadRepoFile(params string[] segments)
    {
        string path = Path.Combine(new[] { RepoRoot }.Concat(segments).ToArray());
        Assert.True(File.Exists(path), $"预期源码文件不存在：{path}");
        return File.ReadAllText(path, Encoding.UTF8);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 1. 模式选择彻底重构：3 区块正交叠加，绝不因点「爽玩增强」莫名切回标准经典
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void GameModeCatalog_SelectablePrimaryModes_AreTenFlatModes_WithoutLegacyAliasesOrMirrorToggle()
    {
        var selectable = GameModeCatalog.SelectablePrimaryModes;
        Assert.Equal(10, selectable.Count);
        Assert.All(selectable, d =>
        {
            Assert.False(d.IsLegacyAlias);
            Assert.True(d.IsImplementedInGameplay);
        });

        var expectedOrder = new[]
        {
            ESpecialModeId.Standard,
            ESpecialModeId.HextechAugments,
            ESpecialModeId.CrossHeroMayhem,
            ESpecialModeId.BossRush,
            ESpecialModeId.SandboxLab,
            ESpecialModeId.AllMini,
            ESpecialModeId.MultiEnchant,
            ESpecialModeId.RandomTags,
            ESpecialModeId.RandomSize,
            ESpecialModeId.DailyChallenge,
        };
        Assert.Equal(expectedOrder, selectable.Select(d => d.ModeId).ToArray());
        Assert.Equal(5, GameModeCatalog.FeaturedLobbyModes.Count);
        Assert.Equal(40, GameModeCatalog.SkillBoardVisibleCap);
        Assert.Equal(12, GameModeCatalog.SkillOverviewQuickEntryThreshold);

        Assert.True(GameModeCatalog.ModeAllowsEndless(ESpecialModeId.HextechAugments));
        Assert.False(GameModeCatalog.ModeAllowsEndless(ESpecialModeId.DailyChallenge));
        Assert.False(GameModeCatalog.ModeAllowsEndless(ESpecialModeId.SandboxLab));

        Assert.True(GameModeCatalog.ModeAllowsFlavorAdjustments(ESpecialModeId.HextechAugments));
        Assert.True(GameModeCatalog.ModeAllowsFlavorAdjustments(ESpecialModeId.SandboxLab));
        Assert.False(GameModeCatalog.ModeAllowsFlavorAdjustments(ESpecialModeId.DailyChallenge));

        Assert.True(GameModeCatalog.ModeAllowsResourcePresets(ESpecialModeId.HextechAugments));
        Assert.False(GameModeCatalog.ModeAllowsResourcePresets(ESpecialModeId.DailyChallenge));
        Assert.False(GameModeCatalog.ModeAllowsResourcePresets(ESpecialModeId.SandboxLab));

        // 组合摘要文案验证
        var combinedRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            IsEndless = true,
            PresetId = EGameModePreset.EnhancedFun,
            MutatorIds = new List<string> { "double_gold", "fast_shops" },
        };
        string summary = GameModeCatalog.ResolveModeFlavorDisplaySummaryZh(combinedRules);
        Assert.Contains("海克斯强化", summary);
        Assert.Contains("无尽", summary);
        Assert.Contains("爽玩增强", summary);
        Assert.Contains("2 条词条", summary);
    }

    [Fact]
    public void ClientRuleSet_SelectingHextechThenEnhancedFun_NeverRevertsToStandard_AndPreservesEndlessAndMutators()
    {
        Type clientRuleType = _fx.LauncherAssembly.GetType("BazaarLauncher.CustomRunRuleSet", throwOnError: true)!;
        object rules = Activator.CreateInstance(clientRuleType)!;

        PropertyInfo specialModeProp = clientRuleType.GetProperty("SpecialModeId")!;
        PropertyInfo presetProp = clientRuleType.GetProperty("PresetId")!;
        PropertyInfo endlessProp = clientRuleType.GetProperty("IsEndless")!;
        PropertyInfo goldProp = clientRuleType.GetProperty("StartingGold")!;
        PropertyInfo healthProp = clientRuleType.GetProperty("StartingHealth")!;
        PropertyInfo lootBonusProp = clientRuleType.GetProperty("MonsterLootBonusChoices")!;
        PropertyInfo mutatorsProp = clientRuleType.GetProperty("MutatorIds")!;

        MethodInfo applyCoreMode = clientRuleType.GetMethod("ApplyCoreModeSelection", BindingFlags.Public | BindingFlags.Instance)!;
        MethodInfo applyFlavor = clientRuleType.GetMethod("ApplyFlavorPresetKeepingCoreMode", BindingFlags.Public | BindingFlags.Instance)!;
        Assert.NotNull(applyCoreMode);
        Assert.NotNull(applyFlavor);

        // 1. 选「海克斯强化」+ 开「无尽」+ 勾 2 条词条
        applyCoreMode.Invoke(rules, new object[] { "HextechAugments" });
        endlessProp.SetValue(rules, true);
        var mutList = (List<string>)mutatorsProp.GetValue(rules)!;
        mutList.Add("mut_alpha");
        mutList.Add("mut_beta");

        // 2. 点击「爽玩增强」→ 绝对不能切回 Standard，且必须保留无尽与已选词条
        bool appliedEnhanced = (bool)applyFlavor.Invoke(rules, new object[] { "EnhancedFun" })!;
        Assert.True(appliedEnhanced);
        Assert.Equal("HextechAugments", (string)specialModeProp.GetValue(rules)!);
        Assert.Equal("EnhancedFun", (string)presetProp.GetValue(rules)!);
        Assert.True((bool)endlessProp.GetValue(rules)!);
        Assert.Equal(25, (int)goldProp.GetValue(rules)!);
        Assert.Equal(350, (int)healthProp.GetValue(rules)!);
        Assert.Equal(1, (int)lootBonusProp.GetValue(rules)!);
        Assert.Equal(2, ((List<string>)mutatorsProp.GetValue(rules)!).Count);

        // 3. 切换核心玩法到「多重附魔」→ 保留无尽 + 爽玩增强 + 2 条词条
        applyCoreMode.Invoke(rules, new object[] { "MultiEnchant" });
        Assert.Equal("MultiEnchant", (string)specialModeProp.GetValue(rules)!);
        Assert.Equal("EnhancedFun", (string)presetProp.GetValue(rules)!);
        Assert.True((bool)endlessProp.GetValue(rules)!);
        Assert.Equal(25, (int)goldProp.GetValue(rules)!);
        Assert.Equal(2, ((List<string>)mutatorsProp.GetValue(rules)!).Count);

        // 4. 切换至「每日同种子」后，再点「爽玩增强」应返回 false 且绝不偷偷切回 Standard
        applyCoreMode.Invoke(rules, new object[] { "DailyChallenge" });
        Assert.Equal("DailyChallenge", (string)specialModeProp.GetValue(rules)!);
        Assert.False((bool)endlessProp.GetValue(rules)!);
        Assert.Empty((List<string>)mutatorsProp.GetValue(rules)!);

        bool dailyRejected = (bool)applyFlavor.Invoke(rules, new object[] { "EnhancedFun" })!;
        Assert.False(dailyRejected);
        Assert.Equal("DailyChallenge", (string)specialModeProp.GetValue(rules)!);

        // 5. 从「沙盒实验室」(999 金)切回「海克斯强化」，沙盒 999 金被恢复为合理常规数值
        applyCoreMode.Invoke(rules, new object[] { "SandboxLab" });
        Assert.Equal(999, (int)goldProp.GetValue(rules)!);
        Assert.False((bool)applyFlavor.Invoke(rules, new object[] { "EnhancedFun" })!);
        Assert.Equal("SandboxLab", (string)specialModeProp.GetValue(rules)!);

        applyCoreMode.Invoke(rules, new object[] { "HextechAugments" });
        Assert.Equal("HextechAugments", (string)specialModeProp.GetValue(rules)!);
        Assert.Equal(15, (int)goldProp.GetValue(rules)!);
    }

    [Fact]
    public void PcModeUiLayout_UsesThreeClearFlatSections_NoHiddenMoreModesFold_AndNoMirrorToggle()
    {
        string panelsSrc = ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.Panels.cs");

        Assert.Contains("Section1CoreModeCard", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("Section2OverlaySwitchesCard", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("Section3FlavorAdjustCard", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("1. 核心玩法（单选）", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("2. 独立叠加开关", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("3. 自由爽玩调节（可叠加）", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("ApplyCoreModeSelection", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("ApplyFlavorPresetKeepingCoreMode", panelsSrc, StringComparison.Ordinal);

        // 彻底消灭隐藏更多模式折叠与强切 Standard 的旧坑
        Assert.DoesNotContain("BtnToggleMoreModes", panelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyLocalPresetDefaults(pr.PresetId, \"Standard\")", panelsSrc, StringComparison.Ordinal);

        // 群主明令：镜像是 Mod，不做可选开关（剥离注释后校验真实运行代码与玩家文案）
        string panelsCodeNoComments = System.Text.RegularExpressions.Regex.Replace(
            panelsSrc,
            @"(?m)//.*$|/\*[\s\S]*?\*/",
            string.Empty);
        Assert.DoesNotContain("开启镜像模式", panelsCodeNoComments, StringComparison.Ordinal);
        Assert.DoesNotContain("镜像开关", panelsCodeNoComments, StringComparison.Ordinal);
        Assert.DoesNotContain("TogMirror", panelsCodeNoComments, StringComparison.OrdinalIgnoreCase);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 2. 海量技能栏超出显示样式优化（PC 侧纯托管逻辑与契约）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void SkillOverflowPolicy_ComputesBadgeThresholds_Filtering_Sorting_AndPaginationCorrectly()
    {
        Type uiType = _fx.LauncherAssembly.GetType("BazaarLauncher.CustomGameplayUI", throwOnError: true)!;
        int visibleCap = (int)uiType.GetField("SkillBoardVisibleCap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        int quickThreshold = (int)uiType.GetField("SkillOverviewQuickEntryThreshold", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        Assert.Equal(GameModeCatalog.SkillBoardVisibleCap, visibleCap);
        Assert.Equal(GameModeCatalog.SkillOverviewQuickEntryThreshold, quickThreshold);

        MethodInfo computeBadge = uiType.GetMethod("ComputeSkillOverflowBadgeState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        Type badgeType = computeBadge.ReturnType;
        FieldInfo fTotal = badgeType.GetField("TotalSkills")!;
        FieldInfo fVisible = badgeType.GetField("VisibleOnBoardCount")!;
        FieldInfo fOverflow = badgeType.GetField("OverflowCount")!;
        FieldInfo fShow = badgeType.GetField("ShouldShowButton")!;
        FieldInfo fAlert = badgeType.GetField("IsOverflowAlert")!;
        FieldInfo fLabel = badgeType.GetField("ButtonLabel")!;

        // 11 个技能：不打扰盘面，不显示按钮
        object b11 = computeBadge.Invoke(null, new object[] { 11 })!;
        Assert.False((bool)fShow.GetValue(b11)!);
        Assert.Equal(0, (int)fOverflow.GetValue(b11)!);

        // 24 个技能：显示紧凑入口，未溢出
        object b24 = computeBadge.Invoke(null, new object[] { 24 })!;
        Assert.True((bool)fShow.GetValue(b24)!);
        Assert.False((bool)fAlert.GetValue(b24)!);
        Assert.Equal(24, (int)fVisible.GetValue(b24)!);
        Assert.Equal("全部技能 (24)", (string)fLabel.GetValue(b24)!);

        // 68 个技能：盘面封顶 40，亮出醒目 +28 · 全部技能
        object b68 = computeBadge.Invoke(null, new object[] { 68 })!;
        Assert.True((bool)fShow.GetValue(b68)!);
        Assert.True((bool)fAlert.GetValue(b68)!);
        Assert.Equal(68, (int)fTotal.GetValue(b68)!);
        Assert.Equal(40, (int)fVisible.GetValue(b68)!);
        Assert.Equal(28, (int)fOverflow.GetValue(b68)!);
        Assert.Equal("+28 · 全部技能", (string)fLabel.GetValue(b68)!);

        // 过滤、排序与分页行为验证
        Type itemType = uiType.GetNestedType("SkillOverviewItemModel", BindingFlags.Public | BindingFlags.NonPublic)!;
        Type listType = typeof(List<>).MakeGenericType(itemType);
        var list = (IList)Activator.CreateInstance(listType)!;

        object MakeSkill(string title, string desc, string tier, int rank, bool overflow, int order)
        {
            object obj = Activator.CreateInstance(itemType)!;
            itemType.GetField("TitleZh")!.SetValue(obj, title);
            itemType.GetField("DescriptionZh")!.SetValue(obj, desc);
            itemType.GetField("TierKey")!.SetValue(obj, tier);
            itemType.GetField("TierRank")!.SetValue(obj, rank);
            itemType.GetField("IsOverflowSlot")!.SetValue(obj, overflow);
            itemType.GetField("BoardOrder")!.SetValue(obj, order);
            return obj;
        }

        list.Add(MakeSkill("微风加速", "战斗开始时极速", "Bronze", 1, false, 0));
        list.Add(MakeSkill("棱彩星爆", "所有武器暴击+20%", "Legendary", 5, true, 41));
        list.Add(MakeSkill("烈焰之心", "每次灼烧额外伤害", "Gold", 3, true, 42));

        MethodInfo filterSort = uiType.GetMethod("FilterAndSortSkillOverviewItems", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var allSorted = (IList)filterSort.Invoke(null, new object[] { list, "All", "" })!;
        Assert.Equal(3, allSorted.Count);
        Assert.Equal("棱彩星爆", (string)itemType.GetField("TitleZh")!.GetValue(allSorted[0])!);
        Assert.Equal("烈焰之心", (string)itemType.GetField("TitleZh")!.GetValue(allSorted[1])!);

        var overflowOnly = (IList)filterSort.Invoke(null, new object[] { list, "Overflow", "" })!;
        Assert.Equal(2, overflowOnly.Count);

        var searchBurn = (IList)filterSort.Invoke(null, new object[] { list, "All", "灼烧" })!;
        Assert.Single(searchBurn);
        Assert.Equal("烈焰之心", (string)itemType.GetField("TitleZh")!.GetValue(searchBurn[0])!);

        // 分页切片验证（68 项每页 24 → 3 页：24 / 24 / 20）
        MethodInfo pageSlice = uiType.GetMethod("ComputeSkillOverviewPageSlice", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var sliceLast = ((int ClampedPage, int TotalPages, int StartIndex, int Count))pageSlice.Invoke(null, new object[] { 68, 99, 24 })!;
        Assert.Equal((2, 3, 48, 20), sliceLast);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 3. Bug-08：缺字修复（「粘」字零残留）+ ModContentSyncClient 侧信道容错与指数退避重试
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void UiStrings_HaveZeroMissingPasteGlyphAndZeroUnsupportedCheckmark()
    {
        string[] files =
        {
            ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.Panels.cs"),
            ReadRepoFile("src", "BazaarLauncher", "Core", "PcDiagnosticsBundler.cs"),
            ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.CommunityAndServer.cs"),
            ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.SeedPlanner.cs"),
        };
        foreach (string src in files)
        {
            Assert.DoesNotContain("粘贴", src, StringComparison.Ordinal);
            Assert.DoesNotContain("可直接粘贴反馈", src, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("✓ ", files[0], StringComparison.Ordinal);
    }

    private sealed class LocalLauncherServerScope : IDisposable
    {
        private readonly FieldInfo _serverBaseField;
        private readonly object? _oldServerBase;
        private readonly FieldInfo _userField;
        private readonly object? _oldUser;
        private readonly FieldInfo _aidField;
        private readonly object? _oldAid;
        private readonly FieldInfo _tokenField;
        private readonly object? _oldToken;
        private readonly FieldInfo _ignoreCacheField;
        private readonly object? _oldIgnoreCache;
        private readonly string _tempDir;

        public LocalLauncherServerScope(Assembly launcherAsm, string serverBaseUrl, string username)
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"wave173_sync_cfg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            string tempCfgPath = Path.Combine(_tempDir, "test_launcher.cfg");

            Type pluginType = launcherAsm.GetType("BazaarLauncher.BazaarLauncherPlugin", throwOnError: true)!;
            _serverBaseField = pluginType.GetField("ServerBase", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
            Assert.NotNull(_serverBaseField);
            _oldServerBase = _serverBaseField.GetValue(null);

            Assembly bepAsm = _serverBaseField.FieldType.Assembly;
            Type configFileType = bepAsm.GetType("BepInEx.Configuration.ConfigFile", throwOnError: true)!;
            object cfgFile = Activator.CreateInstance(configFileType, new object[] { tempCfgPath, false })!;
            MethodInfo bindStringMethod = configFileType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(m => m.Name == "Bind"
                    && m.IsGenericMethodDefinition
                    && m.GetParameters().Length == 4
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && m.GetParameters()[3].ParameterType == typeof(string))
                .MakeGenericMethod(typeof(string));

            object boundEntry = bindStringMethod.Invoke(cfgFile, new object[] { "General", "ServerBase", serverBaseUrl, "wave173-test" })!;
            _serverBaseField.SetValue(null, boundEntry);

            Type nameAuthType = launcherAsm.GetType("BazaarLauncher.NameAuth", throwOnError: true)!;
            _userField = nameAuthType.GetField("_currentUsername", BindingFlags.NonPublic | BindingFlags.Static)!;
            _aidField = nameAuthType.GetField("_currentAccountId", BindingFlags.NonPublic | BindingFlags.Static)!;
            _tokenField = nameAuthType.GetField("_currentAccessToken", BindingFlags.NonPublic | BindingFlags.Static)!;
            _ignoreCacheField = nameAuthType.GetField("_ignoreGameCachedAuthUntilRelogin", BindingFlags.NonPublic | BindingFlags.Static)!;

            _oldUser = _userField.GetValue(null);
            _oldAid = _aidField.GetValue(null);
            _oldToken = _tokenField.GetValue(null);
            _oldIgnoreCache = _ignoreCacheField.GetValue(null);

            _userField.SetValue(null, username);
            _aidField.SetValue(null, string.Empty);
            _tokenField.SetValue(null, string.Empty);
            _ignoreCacheField.SetValue(null, false);
        }

        public void Dispose()
        {
            try { _serverBaseField.SetValue(null, _oldServerBase); } catch { }
            try { _userField.SetValue(null, _oldUser); } catch { }
            try { _aidField.SetValue(null, _oldAid); } catch { }
            try { _tokenField.SetValue(null, _oldToken); } catch { }
            try { _ignoreCacheField.SetValue(null, _oldIgnoreCache); } catch { }
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ModContentSyncClient_ActiveBindingsFailure_PreservesMultiEnchantCache_AndRetriesWithExponentialBackoff()
    {
        Type syncType = _fx.LauncherAssembly.GetType("BazaarLauncher.Core.ModContentSyncClient", throwOnError: true)!;

        // 1. 纯托管指数退避算法验证
        MethodInfo computeDelay = syncType.GetMethod("ComputeActiveBindingsRetryDelayMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo shouldRetry = syncType.GetMethod("ShouldRetryActiveBindingsFailure", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(500, (int)computeDelay.Invoke(null, new object[] { 1, 500, 8000 })!);
        Assert.Equal(1000, (int)computeDelay.Invoke(null, new object[] { 2, 500, 8000 })!);
        Assert.Equal(2000, (int)computeDelay.Invoke(null, new object[] { 3, 500, 8000 })!);
        Assert.Equal(4000, (int)computeDelay.Invoke(null, new object[] { 4, 500, 8000 })!);
        Assert.Equal(8000, (int)computeDelay.Invoke(null, new object[] { 5, 500, 8000 })!);
        Assert.Equal(8000, (int)computeDelay.Invoke(null, new object[] { 8, 500, 8000 })!);

        Assert.True((bool)shouldRetry.Invoke(null, new object[] { 0, false })!);
        Assert.True((bool)shouldRetry.Invoke(null, new object[] { 503, false })!);
        Assert.True((bool)shouldRetry.Invoke(null, new object[] { 429, false })!);
        Assert.False((bool)shouldRetry.Invoke(null, new object[] { 404, false })!);
        Assert.False((bool)shouldRetry.Invoke(null, new object[] { 503, true })!);

        // 2. 真实 HTTP 端到端测试：200 首拉 → 503 抖动保缓存并自动指数退避重试 → 200 恢复更新 → 缺 extraEnchantments 字段保缓存
        int callNum = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();

        app.MapGet("/api/mods/active-bindings", (HttpContext ctx) =>
        {
            int n = Interlocked.Increment(ref callNum);
            if (n == 1)
            {
                return Results.Json(new
                {
                    ok = true,
                    revision = "rev-1",
                    maxEnchantmentSlots = 8,
                    bindings = new Dictionary<string, object>(),
                    extraEnchantments = new Dictionary<string, object>
                    {
                        ["itm_katana_01"] = new
                        {
                            all = new[] { "Fiery", "Toxic" },
                            allZh = new[] { "炽焰", "毒素" },
                            titlePrefixRich = "炽焰 · 毒素",
                            extraLinesZh = new[] { "毒素：施加 4 层中毒" },
                        }
                    }
                });
            }
            if (n == 2)
            {
                // 模拟公网瞬时抖动 503
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            if (n == 3)
            {
                // 自动指数退避重试命中后恢复，并下发最新 3 附魔
                return Results.Json(new
                {
                    ok = true,
                    revision = "rev-2",
                    maxEnchantmentSlots = 8,
                    bindings = new Dictionary<string, object>(),
                    extraEnchantments = new Dictionary<string, object>
                    {
                        ["itm_katana_01"] = new
                        {
                            all = new[] { "Fiery", "Toxic", "Deadly" },
                            allZh = new[] { "炽焰", "毒素", "致命" },
                            titlePrefixRich = "炽焰 · 毒素 · 致命",
                            extraLinesZh = new[] { "毒素：施加 4 层中毒", "致命：+50% 暴击率" },
                        }
                    }
                });
            }
            // 第 4 次：模拟缺少 extraEnchantments 字段的降级包 → 不得清空已有缓存
            return Results.Json(new
            {
                ok = true,
                revision = "rev-3",
                bindings = new Dictionary<string, object>()
            });
        });

        await app.StartAsync();
        string baseUrl = app.Urls.First();

        using var scope = new LocalLauncherServerScope(_fx.LauncherAssembly, baseUrl, "wave173_tester");

        object syncInst = syncType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        PropertyInfo baseDelayProp = syncType.GetProperty("ActiveBindingsRetryBaseDelayMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        PropertyInfo maxDelayProp = syncType.GetProperty("ActiveBindingsRetryMaxDelayMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo syncActiveAsync = syncType.GetMethod("SyncActiveBindingsAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo tryGetMulti = syncType.GetMethod("TryGetMultiEnchantment", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo onReturnMain = syncType.GetMethod("OnReturnedToMainMenu", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

        int prevBaseDelay = (int)baseDelayProp.GetValue(syncInst)!;
        int prevMaxDelay = (int)maxDelayProp.GetValue(syncInst)!;
        try
        {
            onReturnMain.Invoke(syncInst, null);
            baseDelayProp.SetValue(syncInst, 30);
            maxDelayProp.SetValue(syncInst, 120);

            // 首次 200：写入 2 附魔缓存
            await (Task)syncActiveAsync.Invoke(syncInst, new object?[] { null, CancellationToken.None, null, null })!;
            object?[] args1 = { "itm_katana_01", null };
            Assert.True((bool)tryGetMulti.Invoke(null, args1)!);
            Assert.Equal("炽焰 · 毒素", (string)args1[1]!.GetType().GetField("TitlePrefixRich")!.GetValue(args1[1])!);

            // 第二次 503：缓存立即可见未清空，且自动退避重试拉到第 3 次 200 的 3 附魔
            await (Task)syncActiveAsync.Invoke(syncInst, new object?[] { null, CancellationToken.None, null, null })!;
            object?[] argsAfterFail = { "itm_katana_01", null };
            Assert.True((bool)tryGetMulti.Invoke(null, argsAfterFail)!);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string latestPrefix = string.Empty;
            while (sw.ElapsedMilliseconds < 3000)
            {
                object?[] probe = { "itm_katana_01", null };
                if ((bool)tryGetMulti.Invoke(null, probe)!)
                {
                    latestPrefix = (string)probe[1]!.GetType().GetField("TitlePrefixRich")!.GetValue(probe[1])!;
                    if (latestPrefix == "炽焰 · 毒素 · 致命") break;
                }
                await Task.Delay(30);
            }
            Assert.Equal("炽焰 · 毒素 · 致命", latestPrefix);
            Assert.True(Volatile.Read(ref callNum) >= 3);

            // 第四次返回缺少 extraEnchantments 字段的 JSON：仍保留 3 附魔缓存
            await (Task)syncActiveAsync.Invoke(syncInst, new object?[] { null, CancellationToken.None, null, null })!;
            object?[] argsAfterMissing = { "itm_katana_01", null };
            Assert.True((bool)tryGetMulti.Invoke(null, argsAfterMissing)!);
            Assert.Equal("炽焰 · 毒素 · 致命", (string)argsAfterMissing[1]!.GetType().GetField("TitlePrefixRich")!.GetValue(argsAfterMissing[1])!);
        }
        finally
        {
            onReturnMain.Invoke(syncInst, null);
            baseDelayProp.SetValue(syncInst, prevBaseDelay);
            maxDelayProp.SetValue(syncInst, prevMaxDelay);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 4. Bug-14：PC 侧暴击倍率残英修复（纯数字暴击率不再拼出 Crit Dmg）+ 辉耀/长青译名核验
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void CombatPatch_FormatCritDamageTooltipText_UsesChineseForNumericAndRichTextUnderChineseLocale()
    {
        Type combatPatchType = _fx.LauncherAssembly.GetType("BazaarLauncher.CombatPatch", throwOnError: true)!;
        MethodInfo fmt = combatPatchType.GetMethod("FormatCritDamageTooltipText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.NotNull(fmt);

        // 纯数字 "50%" 在中文界面不再误判英文输出 Crit Dmg
        Assert.Equal("50%（爆伤 250%）", (string)fmt.Invoke(null, new object[] { "50%", 250, true })!);
        // 带 TMP 富文本标签 "<color=#FFD700>100%</color>" 不把 color 误判为英文单词
        Assert.Equal("<color=#FFD700>100%</color>（爆伤 300%）", (string)fmt.Invoke(null, new object[] { "<color=#FFD700>100%</color>", 300, true })!);
        // 空文本在中文界面返回中文爆伤
        Assert.Equal("爆伤：225%", (string)fmt.Invoke(null, new object[] { "", 225, true })!);
        // 英文界面正常保留英文
        Assert.Equal("50% (Crit Dmg 250%)", (string)fmt.Invoke(null, new object[] { "50%", 250, false })!);
        // 幂等不重复追加
        Assert.Equal("50%（爆伤 250%）", (string)fmt.Invoke(null, new object[] { "50%（爆伤 250%）", 250, true })!);

        // PC 附魔译名表严格对齐 辉耀 / 长青（无旧译名 圣光 / 苔藓）
        string modelsSrc = ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.Models.cs");
        Assert.Contains("(\"Radiant\", \"辉耀\")", modelsSrc, StringComparison.Ordinal);
        Assert.Contains("(\"Mossy\", \"长青\")", modelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("(\"Radiant\", \"圣光\")", modelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("(\"Mossy\", \"苔藓\")", modelsSrc, StringComparison.Ordinal);
    }
}
