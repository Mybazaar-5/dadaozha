using System.Collections;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BazaarCore.Models;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 4 Phase 1 + Phase 2 PC 端（BazaarLauncher + BazaarHub）全量单元与契约回归测试：
///   1. 诊断包 2 处真实异常根治（SkillPresentation Template==null 过滤 + CardController.UpdateTooltipCooldown Cooldown 键守卫）；
///   2. 层 B：原版设置 ScrollSpyController.Awake 无缝注入「大盗扎」左侧页签、4 分组契约、闪卡/本地段位 DTO 与帧率优先开关；
///   3. 层 C：PC F8 扁平 4 栏 + 主大厅 5 核心模式 100% 同构、Mod 快捷删除、社交指引与零快捷投降残留；
///   4. 层 C+：军师 HUD 野怪单行微胶囊、questPreviews 解析与金色 ⭐任务 徽记、详版浮泡格式化与 ResetAllHudPositions；
///   5. 层 A：BazaarHub 4 栏同构、/workshop &amp; /planner 外部浏览器跳转、本地/服务端 Mod 删除卸载与全闪卡联动。
/// </summary>
public sealed class Wave4Phase12PcTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private readonly Wave2CLauncherAssemblyFixture _fx;

    public Wave4Phase12PcTests(Wave2CLauncherAssemblyFixture fx) => _fx = fx;

    private static string RepoRoot => TestDataLocator.ResolveRepoRoot();

    private static string ReadRepoFile(params string[] segments)
    {
        string path = Path.Combine(new[] { RepoRoot }.Concat(segments).ToArray());
        Assert.True(File.Exists(path), $"预期源码文件不存在：{path}");
        return File.ReadAllText(path, Encoding.UTF8);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 1. 诊断包 2 处真实异常清零（SkillPresentation + CardController.UpdateTooltipCooldown）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void CompatAuditPatch_TooltipCooldownGuard_BlocksMissingKeysAndAllowsValidDict()
    {
        Type patchType = _fx.LauncherAssembly.GetType("BazaarLauncher.CompatAuditPatch", throwOnError: true)!;
        MethodInfo? guardMethod = patchType.GetMethod(
            "ShouldAllowTooltipCooldownUpdate",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(guardMethod);

        // null 字典必须安全早退（返回 false）
        Assert.False((bool)guardMethod!.Invoke(null, new object?[] { null })!);

        // 从方法参数泛型 IDictionary<ECardAttributeType, int> 动态解析真实枚举类型并测试所有边界
        Type dictInterface = guardMethod.GetParameters()[0].ParameterType;
        Type attrEnumType = dictInterface.GetGenericArguments()[0];
        Type concreteDictType = typeof(Dictionary<,>).MakeGenericType(attrEnumType, typeof(int));

        object cooldownEnum = Enum.Parse(attrEnumType, "Cooldown");
        object cooldownMaxEnum = Enum.Parse(attrEnumType, "CooldownMax");

        var emptyDict = (IDictionary)Activator.CreateInstance(concreteDictType)!;
        Assert.False((bool)guardMethod.Invoke(null, new object[] { emptyDict })!);

        var onlyCooldown = (IDictionary)Activator.CreateInstance(concreteDictType)!;
        onlyCooldown.Add(cooldownEnum, 4000);
        Assert.False((bool)guardMethod.Invoke(null, new object[] { onlyCooldown })!);

        var onlyCooldownMax = (IDictionary)Activator.CreateInstance(concreteDictType)!;
        onlyCooldownMax.Add(cooldownMaxEnum, 4000);
        Assert.False((bool)guardMethod.Invoke(null, new object[] { onlyCooldownMax })!);

        var validDict = (IDictionary)Activator.CreateInstance(concreteDictType)!;
        validDict.Add(cooldownEnum, 4000);
        validDict.Add(cooldownMaxEnum, 4000);
        Assert.True((bool)guardMethod.Invoke(null, new object[] { validDict })!);
    }

    [Fact]
    public void CompatAuditPatch_SourceContract_GuardsNullSkillTemplateAndTooltipCooldown()
    {
        string gameSimSrc = ReadRepoFile("src", "BazaarLauncher", "CompatAuditPatch.GameSim.cs");
        string mainSrc = ReadRepoFile("src", "BazaarLauncher", "CompatAuditPatch.cs");

        Assert.Contains("Compat.GameSim.CardController.UpdateTooltipCooldown", gameSimSrc, StringComparison.Ordinal);
        Assert.Contains("PatchCardTooltipCooldownGuard(patcher)", mainSrc, StringComparison.Ordinal);
        Assert.Contains("\"UpdateTooltipCooldown\"", gameSimSrc, StringComparison.Ordinal);
        Assert.Contains("GameInspector.GetMember(sk, \"Template\") == null", gameSimSrc, StringComparison.Ordinal);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 2. 层 B：原版设置 ScrollSpyController.Awake 无缝注入 + 4 分组 + 闪卡/段位 DTO
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void NativeOptionsDadaozhaSection_UnifiedGroupsAndJsonParsers_WorkCorrectly()
    {
        Type secType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.NativeOptionsDadaozhaSection", throwOnError: true)!;
        FieldInfo? groupsField = secType.GetField("UnifiedGroupTitles", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(groupsField);
        var groups = (string[])groupsField!.GetValue(null)!;
        Assert.Equal(new[] { "画面与性能", "节奏与减负", "预览与军师", "藏品与显示" }, groups);

        // 验证 /api/account/foil-skins JSON 解析与副标题格式化
        MethodInfo? parseFoil = secType.GetMethod("ParseFoilSkinsJson", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo? fmtFoil = secType.GetMethod("FormatFoilSkinsSubtitle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(parseFoil);
        Assert.NotNull(fmtFoil);

        object foilDefault = parseFoil!.Invoke(null, new object?[] { "" })!;
        Assert.False((bool)foilDefault.GetType().GetField("UnlockAllFoilCardSkins")!.GetValue(foilDefault)!);
        Assert.Equal(1241, (int)foilDefault.GetType().GetField("TotalFoilCardSkins")!.GetValue(foilDefault)!);

        object foilParsed = parseFoil.Invoke(null, new object?[]
        {
            "{\"unlockAllFoilCardSkins\":true,\"autoEquipAllFoilSkins\":true,\"totalFoilCardSkins\":1241,\"ownedFoilCardSkins\":1241}"
        })!;
        Assert.True((bool)foilParsed.GetType().GetField("UnlockAllFoilCardSkins")!.GetValue(foilParsed)!);
        Assert.True((bool)foilParsed.GetType().GetField("AutoEquipAllFoilSkins")!.GetValue(foilParsed)!);
        string foilSub = (string)fmtFoil!.Invoke(null, new object[] { foilParsed })!;
        Assert.Contains("1241 / 1241", foilSub, StringComparison.Ordinal);
        Assert.Contains("已全解锁并自动装备", foilSub, StringComparison.Ordinal);

        // 验证 /api/account/local-rank JSON 解析与副标题格式化
        MethodInfo? parseRank = secType.GetMethod("ParseLocalRankJson", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo? fmtRank = secType.GetMethod("FormatLocalRankSubtitle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(parseRank);
        Assert.NotNull(fmtRank);

        object rankParsed = parseRank!.Invoke(null, new object?[]
        {
            "{\"tier\":3,\"division\":2,\"rankPoints\":65,\"rating\":1820,\"displayEnabled\":true,\"label\":\"钻石 II · 1820分\"}"
        })!;
        Assert.True((bool)rankParsed.GetType().GetField("DisplayEnabled")!.GetValue(rankParsed)!);
        Assert.Equal(3, (int)rankParsed.GetType().GetField("Tier")!.GetValue(rankParsed)!);
        string rankSub = (string)fmtRank!.Invoke(null, new object[] { rankParsed })!;
        Assert.Contains("钻石 II · 1820分", rankSub, StringComparison.Ordinal);
        Assert.Contains("展示中", rankSub, StringComparison.Ordinal);

        // 畸形 JSON 不得抛异常
        object badRank = parseRank.Invoke(null, new object?[] { "{broken-json" })!;
        Assert.NotNull(badRank);
    }

    [Fact]
    public void NativeOptionsInjection_Contracts_ScrollSpyPrefix_FrameRatePriority_ZeroUpdateLoop()
    {
        Type pluginType = _fx.LauncherAssembly.GetType("BazaarLauncher.BazaarLauncherPlugin", throwOnError: true)!;
        Assert.NotNull(pluginType.GetField("FrameRatePriority", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));

        string embedSrc = ReadRepoFile("src", "BazaarLauncher", "Modules", "NativeMenuEmbedModule.cs");
        string sectionSrc = ReadRepoFile("src", "BazaarLauncher", "Modules", "NativeOptionsDadaozhaSection.cs");
        string perfFallbackSrc = ReadRepoFile("src", "BazaarLauncher", "Modules", "VanillaRuntimeHotpathPatches.FallbacksAndEnv.cs");

        Assert.Contains("TheBazaar.UI.Components.ScrollSpyController", embedSrc, StringComparison.Ordinal);
        Assert.Contains("ScrollSpyControllerAwakePrefix", embedSrc, StringComparison.Ordinal);
        Assert.Contains("HarmonyPriority(Priority.High)", embedSrc, StringComparison.Ordinal);
        Assert.Contains("HasNativeDadaozhaOptionsSection", embedSrc, StringComparison.Ordinal);

        Assert.Contains("/api/account/foil-skins", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("/api/account/local-rank", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("ResetAllHudPositions()", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("PcDiagnosticsBundler.UploadBundleReportAsync", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("PcDiagnosticsBundler.ExportBundleToDiskAsync", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("FrameRatePriority", perfFallbackSrc, StringComparison.Ordinal);

        // 严禁在原版设置页控制器挂每帧 Update() 轮询
        Assert.DoesNotContain("void Update()", sectionSrc, StringComparison.Ordinal);

        // 严禁在原版设置页使用 NativeUguiFactory.CreateCard（杜绝土黄实心块与蚂蚁字回归）或把左侧页签排在退至桌面之后
        Assert.DoesNotContain("CreateCard(", sectionSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("clonedNavGo.transform.SetAsLastSibling()", sectionSrc, StringComparison.Ordinal);

        // 必须从 OptionsDialogController 实例提取原版真实 Prefab 模板并处理 LocalizedTMPDropdown
        Assert.Contains("OptionsDialogController", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("ExitButton", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("FrameRateDropdown", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("ContactSupportButton", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("_keywordLegend", sectionSrc, StringComparison.Ordinal);
        Assert.Contains("LocalizedTMPDropdown", sectionSrc, StringComparison.Ordinal);

        // 校验左侧导航按钮插入位次：紧跟「客服」且严格位于红色「退至桌面」正上方
        Type secType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.NativeOptionsDadaozhaSection", throwOnError: true)!;
        MethodInfo? computeNavIdx = secType.GetMethod("ComputeNavInsertSiblingIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(computeNavIdx);
        // 标准 PC：0..6(客服), 7(退至桌面), 克隆后共 9 项 -> 插到索引 7（客服下方、退至桌面正上方）
        Assert.Equal(7, (int)computeNavIdx!.Invoke(null, new object[] { 6, 7, 9 })!);
        // 含第三方扩展页签：0..6(客服), 7(BPP), 8(退至桌面), 克隆后共 10 项 -> 插到索引 8（退至桌面正上方）
        Assert.Equal(8, (int)computeNavIdx.Invoke(null, new object[] { 7, 8, 10 })!);
        // 移动端/无退至桌面：0..6(客服), exit=-1, 克隆后共 8 项 -> 插到索引 7（客服下方）
        Assert.Equal(7, (int)computeNavIdx.Invoke(null, new object[] { 6, -1, 8 })!);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 3. 层 C+：军师 HUD 紧凑野怪微胶囊 + 打野任务徽记 + 详版浮泡 + 重置拖拽坐标
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AdvisorHudCore_ParsesQuestPreviews_AndFormatsCompactPillAndPopover()
    {
        Type coreType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.AdvisorHudCore", throwOnError: true)!;
        Type hudModuleType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.CombatAdvisorHudModule", throwOnError: true)!;
        Assert.NotNull(hudModuleType.GetMethod("ResetAllHudPositions", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));

        const string sampleJson = """
        {
          "ok": true,
          "inRun": true,
          "inMonsterChoice": true,
          "day": 4,
          "hour": 5,
          "monsters": [
            {
              "encounterInstanceId": "enc_0",
              "templateId": "m_dragon",
              "name": "火龙幼崽",
              "winRate": 0.96,
              "wins": 48,
              "losses": 2,
              "draws": 0,
              "avgDurationMs": 6000,
              "avgPlayerHpRemaining": 320,
              "samples": 50,
              "questPreviews": [
                {
                  "cardInstanceId": "c1",
                  "cardTemplateId": "t1",
                  "cardName": "永恒火炬",
                  "questKey": "burn_total",
                  "questLabel": "灼烧达标",
                  "completionRatePct": 94.0,
                  "currentValue": 40,
                  "projectedValue": 84,
                  "targetValue": 75,
                  "likelyCompletes": true
                }
              ]
            },
            {
              "encounterInstanceId": "enc_1",
              "templateId": "m_slime",
              "name": "绿史莱姆",
              "winRate": 0.80,
              "wins": 16,
              "losses": 4,
              "draws": 0,
              "avgDurationMs": 9800,
              "avgPlayerHpRemaining": 180,
              "samples": 20,
              "questPreviews": [
                {
                  "cardInstanceId": "c2",
                  "cardTemplateId": "t2",
                  "cardName": "蓄能核心",
                  "questKey": "charge",
                  "questLabel": "充能",
                  "completionRatePct": 30.0,
                  "currentValue": 10,
                  "projectedValue": 20,
                  "targetValue": 50,
                  "likelyCompletes": false
                }
              ]
            }
          ]
        }
        """;

        MethodInfo parseState = coreType.GetMethod("ParseStateJson", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        object? state = parseState.Invoke(null, new object[] { sampleJson });
        Assert.NotNull(state);

        var monsters = (IList)state!.GetType().GetField("Monsters")!.GetValue(state)!;
        Assert.Equal(2, monsters.Count);

        object m0 = monsters[0]!;
        object m1 = monsters[1]!;

        MethodInfo hasQuest = coreType.GetMethod("HasLikelyCompletingQuest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo fmtCompact = coreType.GetMethod("FormatMonsterCompactPillText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo fmtQuestLine = coreType.GetMethod("FormatMonsterQuestPreviewLine", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo fmtPopover = coreType.GetMethod("FormatMonsterDetailPopoverText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo sigMethod = coreType.GetMethod("ComputeMonsterQuestSignature", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        // 槽 0：任务预计完成 → 紧凑微胶囊亮起金色 · ⭐任务
        Assert.True((bool)hasQuest.Invoke(null, new[] { m0 })!);
        string compact0 = (string)fmtCompact.Invoke(null, new object[] { m0, false })!;
        Assert.Equal("96% · 6s · ⭐任务", compact0);
        string compact0Rich = (string)fmtCompact.Invoke(null, new object[] { m0, true })!;
        Assert.Contains("<color=#FCD34D>⭐任务</color>", compact0Rich, StringComparison.Ordinal);

        var q0List = (IList)m0.GetType().GetField("QuestPreviews")!.GetValue(m0)!;
        Assert.Single(q0List);
        string questLine = (string)fmtQuestLine.Invoke(null, new[] { q0List[0]! })!;
        Assert.Equal("⭐ 永恒火炬：94% 完成（预计 84/75）", questLine);

        string popover0 = (string)fmtPopover.Invoke(null, new[] { m0 })!;
        Assert.Contains("火龙幼崽", popover0, StringComparison.Ordinal);
        Assert.Contains("96% (48:2)", popover0, StringComparison.Ordinal);
        Assert.Contains("余血 320", popover0, StringComparison.Ordinal);
        Assert.Contains("⭐ 永恒火炬：94% 完成（预计 84/75）", popover0, StringComparison.Ordinal);

        // 槽 1：无任务预计完成 → 极简单行微胶囊，不亮金标
        Assert.False((bool)hasQuest.Invoke(null, new[] { m1 })!);
        string compact1 = (string)fmtCompact.Invoke(null, new object[] { m1, false })!;
        Assert.Equal("80% · 9.8s", compact1);

        // 签名不同，确保 UI 增量脏检查可精确触发重绘
        string sig0 = (string)sigMethod.Invoke(null, new[] { m0 })!;
        string sig1 = (string)sigMethod.Invoke(null, new[] { m1 })!;
        Assert.NotEqual(sig0, sig1);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 4. 彻底清除「局内快捷投降」+ 层 C PC F8 与主大厅 100% 同构瘦身契约
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void PcLauncher_EliminatesQuickSurrender_AcrossAssemblyAndAllSourceFiles()
    {
        Type pluginType = _fx.LauncherAssembly.GetType("BazaarLauncher.BazaarLauncherPlugin", throwOnError: true)!;
        Assert.Null(pluginType.GetProperty("QuickSurrenderButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));
        Assert.Null(pluginType.GetField("QuickSurrenderButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));

        string launcherDir = Path.Combine(RepoRoot, "src", "BazaarLauncher");
        foreach (string csFile in Directory.EnumerateFiles(launcherDir, "*.cs", SearchOption.AllDirectories))
        {
            string src = File.ReadAllText(csFile, Encoding.UTF8);
            Assert.DoesNotContain("QuickSurrenderButton", src, StringComparison.Ordinal);
            Assert.DoesNotContain("快捷投降", src, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PcF8AndMainLobby_MatchUnifiedFourTabsAndFiveCoreModesContract()
    {
        Type uiType = _fx.LauncherAssembly.GetType("BazaarLauncher.CustomGameplayUI", throwOnError: true)!;
        FieldInfo? tabsField = uiType.GetField("UnifiedF8TabTitles", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? modesField = uiType.GetField("CoreFiveModeIds", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        PropertyInfo? perfVisProp = uiType.GetProperty("IsPerformanceTabVisible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Type? tabEnum = uiType.GetNestedType("UiTab", BindingFlags.Public | BindingFlags.NonPublic);

        Assert.NotNull(tabsField);
        Assert.NotNull(modesField);
        Assert.NotNull(perfVisProp);
        Assert.NotNull(tabEnum);

        Assert.Equal(new[] { "模式玩法", "沙盒发卡", "Mod", "社交" }, (string[])tabsField!.GetValue(null)!);
        Assert.Equal(new[] { "Standard", "HextechAugments", "CrossHeroMayhem", "BossRush", "SandboxLab" }, (string[])modesField!.GetValue(null)!);
        Assert.False((bool)perfVisProp!.GetValue(null)!);
        Assert.True(Enum.IsDefined(tabEnum!, "Sandbox"));

        string panelsSrc = ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.Panels.cs");
        string extSrc = ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.ExtendedTabs.cs");
        string embedSrc = ReadRepoFile("src", "BazaarLauncher", "Modules", "NativeMenuEmbedModule.cs");

        // F8 最顶栏右侧 5 键与 Android 1:1 对齐：[上报] [大厅] [贴边/回球] [设置] [收起]，扁平 4 栏 + 动态锦标赛 Tab + 去除旧性能大页签与百宝箱大卡
        Assert.Contains("\"模式玩法\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"沙盒发卡\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"Mod\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"社交\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("ShouldShowTournamentTab()", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderUploadDiag", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("UploadDiagnosticReportToServer", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderReturnLobby", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnModalDockToggle", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnHeaderSettings", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("BtnClose", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("ExportDiagnosticReportToDisk", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"上报\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"大厅\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"贴边\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"设置\"", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("\"收起\"", panelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnHeaderExportDiag", panelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildMainMenuCosmeticsToolbox", panelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_tabPerformanceBtn", panelsSrc, StringComparison.Ordinal);

        // 沙盒发卡一级页签 + Mod 快捷删除 + 空态单行指引 + 社交页纯净无诊断上报按钮
        Assert.Contains("BuildSandboxGrantTab", extSrc, StringComparison.Ordinal);
        Assert.Contains("/api/workshop/mods/", extSrc, StringComparison.Ordinal);
        Assert.Contains("NameAuth.DeleteJsonAsync", extSrc, StringComparison.Ordinal);
        Assert.Contains("暂未安装 Mod · 请前往 Hub → Mod 与换肤 安装或导入", extSrc, StringComparison.Ordinal);
        Assert.Contains("纯视觉换肤", extSrc, StringComparison.Ordinal);
        Assert.Contains("ESC → 设置 → 大盗扎", extSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnUploadDiag", extSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnExportDiag", extSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildPerformanceAndDiagnosticsTab", extSrc, StringComparison.Ordinal);

        // 主大厅右下角模式条精简为 5 核心主模式（无每日挑战/随机标签/全员迷你等按钮轰炸）
        Assert.Contains("标准经典", embedSrc, StringComparison.Ordinal);
        Assert.Contains("海克斯强化", embedSrc, StringComparison.Ordinal);
        Assert.Contains("跨职业大乱斗", embedSrc, StringComparison.Ordinal);
        Assert.Contains("Boss车轮战", embedSrc, StringComparison.Ordinal);
        Assert.Contains("沙盒实验室", embedSrc, StringComparison.Ordinal);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 5. 层 A：PC BazaarHub 4 栏同构、外跳 /workshop & /planner、Mod 删除与全闪卡联动
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void BazaarHub_MatchesIsomorphicFourTabs_WorkshopPlanner_ModDelete_AndZeroLegacyCopy()
    {
        string mainFormSrc = ReadRepoFile("src", "BazaarHub", "UI", "MainForm.cs");
        string syncPageSrc = ReadRepoFile("src", "BazaarHub", "UI", "UpdateSyncPage.cs");
        string diagPageSrc = ReadRepoFile("src", "BazaarHub", "UI", "DiagnosticsPage.cs");
        string workshopPageSrc = ReadRepoFile("src", "BazaarHub", "UI", "WorkshopAndPlannerPage.cs");
        string modClientSrc = ReadRepoFile("src", "BazaarHub", "Services", "CommunityModClient.cs");
        string selfTestSrc = ReadRepoFile("src", "BazaarHub", "Services", "SelfTestRunner.cs");

        // 严格对齐双端 4 栏同构命名，且移除第 5 独立侧栏按钮 _navPerf
        Assert.Contains("\"启动与换服\"", mainFormSrc, StringComparison.Ordinal);
        Assert.Contains("\"Mod 与换肤\"", mainFormSrc, StringComparison.Ordinal);
        Assert.Contains("\"工坊与编排\"", mainFormSrc, StringComparison.Ordinal);
        Assert.Contains("\"存档与诊断\"", mainFormSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_navPerf", mainFormSrc, StringComparison.Ordinal);
        Assert.Contains("/workshop/", mainFormSrc, StringComparison.Ordinal);
        Assert.Contains("/planner/", mainFormSrc, StringComparison.Ordinal);

        // 工坊与编排页双入口
        Assert.Contains("创意工坊编辑器", workshopPageSrc, StringComparison.Ordinal);
        Assert.Contains("种子与每日对手编排台", workshopPageSrc, StringComparison.Ordinal);
        Assert.Contains("/workshop", workshopPageSrc, StringComparison.Ordinal);
        Assert.Contains("/planner", workshopPageSrc, StringComparison.Ordinal);

        // Mod 与换肤页：视觉换肤高亮 + 删除卸载 + 全闪卡联动
        Assert.Contains("\"Mod 与换肤\"", syncPageSrc, StringComparison.Ordinal);
        Assert.Contains("DeleteCommunityModRequested", syncPageSrc, StringComparison.Ordinal);
        Assert.Contains("删除卸载 Mod", syncPageSrc, StringComparison.Ordinal);
        Assert.Contains("纯视觉换肤", syncPageSrc, StringComparison.Ordinal);
        Assert.Contains("解锁全部闪卡", syncPageSrc, StringComparison.Ordinal);
        Assert.Contains("DeleteModAsync", modClientSrc, StringComparison.Ordinal);
        Assert.Contains("/api/workshop/mods/", modClientSrc, StringComparison.Ordinal);
        Assert.Contains("/api/account/foil-skins", modClientSrc, StringComparison.Ordinal);
        Assert.Contains("ScanLocalInstalledMods", modClientSrc, StringComparison.Ordinal);

        // 存档与诊断页：整合独立保档、残留清理与本体性能调优二级切入
        Assert.Contains("\"存档与诊断\"", diagPageSrc, StringComparison.Ordinal);
        Assert.Contains("导出存档 (.bazaarsave.zip)", diagPageSrc, StringComparison.Ordinal);
        Assert.Contains("清理更新残留", diagPageSrc, StringComparison.Ordinal);
        Assert.Contains("本体性能调优", diagPageSrc, StringComparison.Ordinal);

        // 22 项自检覆盖 + 绝不回归三期已消除的误导文案
        Assert.Contains("TestWave4HubModDeleteFoilAndFourTabsAsync", selfTestSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("更新与 Mod 同步", mainFormSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("更新与 Mod 增量同步", syncPageSrc, StringComparison.Ordinal);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 6. B144 本地段位全链路（EnhancedFun 正常结算 + 三处 /career SeasonRanks 与 /api/PlayerRanks/me 同源）
    //    及 S029 PC HoverPreviewStateMachine 背包开合边沿清理
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task LocalRank_B144_EnhancedFunAndModesEligible_AndCareerSeasonRanksMatchesPlayerRanksMe()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_b144_rank_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "bazaar.db");

        try
        {
            var shared = SharedGameDataFixture.Shared;
            using var db = new Persistence(dbPath);
            using var accounts = new AccountStore(db);
            var sessions = new SessionStore();
            var plannerSessions = new PlannerSessionStore();
            var acc = accounts.GetOrCreateByName("EnhancedFunRankHero");

            // 1. 验证本地段位资格判定：放行 EnhancedFun / ExtremeRoguelike / Hextech / BossRush，仍严拦沙盒/竞技场/作弊数值/主动放弃
            var enhancedRules = PresetCatalog.Create(EGameModePreset.EnhancedFun, ESpecialModeId.Standard);
            Assert.True(enhancedRules.ShouldSkipOfficialLeaderboard, "EnhancedFun 仍必须跳过官方公平排行榜，严禁误伤正式榜");
            Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_enh", CustomRules = enhancedRules }, isConceded: false));
            Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_ext", CustomRules = PresetCatalog.Create(EGameModePreset.ExtremeRoguelike) }, isConceded: false));
            Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_hex", CustomRules = PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.HextechAugments) }, isConceded: false));
            Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_boss", CustomRules = PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.BossRush) }, isConceded: false));
            Assert.False(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_sbx", CustomRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.SandboxLab } }, isConceded: false));
            Assert.False(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "arena_1", CustomRules = new CustomRunRuleSet() }, isConceded: false));
            Assert.False(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_cheat", CustomRules = new CustomRunRuleSet { StartingGold = 999 } }, isConceded: false));
            Assert.False(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_concede", CustomRules = enhancedRules }, isConceded: true));

            // 2. 真实通过 RunEngine.BuildCompleteRunResult 结算一场 EnhancedFun 10 胜对局 -> 正常 +3★（Bronze V 3★）
            var buildResultMethod = typeof(RunEngine).GetMethod("BuildCompleteRunResult", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(buildResultMethod);

            var enhRun = new RunState
            {
                RunId = "run_b144_enhanced_10w",
                AccountId = acc.AccountId.ToString("D"),
                Username = acc.Username,
                GameModeId = shared.Pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Ranked,
                Day = 10,
                Hour = 6,
                Victories = 10,
                Defeats = 0,
                State = ERunState.EndRunVictory,
                CustomRules = enhancedRules,
            };
            var enhEngine = new RunEngine(
                enhRun,
                shared.Pool,
                shared.Monsters,
                shared.LevelUps,
                shared.Mode,
                shared.Repo,
                new PvpGhostPool(),
                accounts: accounts,
                db: db);
            buildResultMethod!.Invoke(enhEngine, [true, false, 10]);

            var afterEnh = accounts.GetLocalRankSnapshot(acc);
            Assert.Equal(0, afterEnh.Tier);
            Assert.Equal(5, afterEnh.Division);
            Assert.Equal(3, afterEnh.RankPoints);

            // 3. 启动轻量 HTTP 端到端校验：三处 /career 的 SeasonRanks 非空且与 /api/PlayerRanks/me 100% 一致
            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(accounts);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton(plannerSessions);
            builder.Services.AddSingleton(shared.Repo);

            await using var app = builder.Build();
            TempoNetEndpoints.Map(app);
            AccountPreferencesEndpoints.Map(app);
            await app.StartAsync();

            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First().TrimEnd('/')) };

            int expectedSeasonId;
            int expectedRank;
            int expectedDivision;
            int expectedPoints;
            int expectedRating;

            using (var meRankReq = new HttpRequestMessage(HttpMethod.Get, "/api/PlayerRanks/me"))
            {
                meRankReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acc.AccessToken);
                var resp = await http.SendAsync(meRankReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                expectedSeasonId = doc.RootElement.GetProperty("SeasonID").GetInt32();
                expectedRank = doc.RootElement.GetProperty("Rank").GetInt32();
                expectedDivision = doc.RootElement.GetProperty("Division").GetInt32();
                expectedPoints = doc.RootElement.GetProperty("RankPoints").GetInt32();
                expectedRating = doc.RootElement.GetProperty("Rating").GetInt32();
                Assert.Equal(0, expectedRank);
                Assert.Equal(5, expectedDivision);
                Assert.Equal(3, expectedPoints);
            }

            string seasonKey = expectedSeasonId.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // 3a. GET /api/PlayerProfiles/me/career
            using (var c1Req = new HttpRequestMessage(HttpMethod.Get, "/api/PlayerProfiles/me/career"))
            {
                c1Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acc.AccessToken);
                var resp = await http.SendAsync(c1Req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var sr = doc.RootElement.GetProperty("SeasonRanks");
                Assert.True(sr.TryGetProperty(seasonKey, out var entry), $"/me/career SeasonRanks 缺少当前赛季键 {seasonKey}");
                Assert.Equal(expectedRank, entry.GetProperty("Rank").GetInt32());
                Assert.Equal(expectedDivision, entry.GetProperty("Division").GetInt32());
                Assert.Equal(expectedPoints, entry.GetProperty("RankPoints").GetInt32());
                Assert.Equal(expectedRating, entry.GetProperty("Rating").GetInt32());
            }

            // 3b. GET /api/PlayerProfiles/{accountId}/career
            using (var c2Resp = await http.GetAsync($"/api/PlayerProfiles/{acc.AccountId:D}/career"))
            {
                Assert.Equal(HttpStatusCode.OK, c2Resp.StatusCode);
                using var doc = JsonDocument.Parse(await c2Resp.Content.ReadAsStringAsync());
                var sr = doc.RootElement.GetProperty("seasonRanks");
                Assert.True(sr.TryGetProperty(seasonKey, out var entry), $"/{acc.AccountId:D}/career seasonRanks 缺少当前赛季键 {seasonKey}");
                Assert.Equal(expectedRank, entry.GetProperty("Rank").GetInt32());
                Assert.Equal(expectedDivision, entry.GetProperty("Division").GetInt32());
                Assert.Equal(expectedPoints, entry.GetProperty("RankPoints").GetInt32());
                Assert.Equal(expectedRating, entry.GetProperty("Rating").GetInt32());
            }

            // 3c. GET /api/PlayerProfiles/career?userName=...
            using (var c3Resp = await http.GetAsync($"/api/PlayerProfiles/career?userName={Uri.EscapeDataString(acc.Username)}"))
            {
                Assert.Equal(HttpStatusCode.OK, c3Resp.StatusCode);
                using var doc = JsonDocument.Parse(await c3Resp.Content.ReadAsStringAsync());
                var sr = doc.RootElement.GetProperty("seasonRanks");
                Assert.True(sr.TryGetProperty(seasonKey, out var entry), $"/career?userName= seasonRanks 缺少当前赛季键 {seasonKey}");
                Assert.Equal(expectedRank, entry.GetProperty("Rank").GetInt32());
                Assert.Equal(expectedDivision, entry.GetProperty("Division").GetInt32());
                Assert.Equal(expectedPoints, entry.GetProperty("RankPoints").GetInt32());
                Assert.Equal(expectedRating, entry.GetProperty("Rating").GetInt32());
            }

            // 3d. 关闭本地段位展示后，/career SeasonRanks 隐藏为空且不抹除累计进度
            accounts.UpdateLocalRankSettings(acc, displayEnabled: false);
            using (var hiddenReq = new HttpRequestMessage(HttpMethod.Get, "/api/PlayerProfiles/me/career"))
            {
                hiddenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acc.AccessToken);
                var resp = await http.SendAsync(hiddenReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var sr = doc.RootElement.GetProperty("SeasonRanks");
                Assert.Empty(sr.EnumerateObject());
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HoverPreviewStateMachine_StorageEdgeMismatch_ClearsStalePreviewSymmetrically()
    {
        Type smType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.HoverPreviewStateMachine", throwOnError: true)!;
        object sm = Activator.CreateInstance(
            smType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object[] { 120L },
            culture: null)!;

        MethodInfo onEnter = smType.GetMethod("OnHoverEnter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        MethodInfo clearMismatch = smType.GetMethod("ClearIfStorageEdgeMismatch", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        PropertyInfo hoveredTypeProp = smType.GetProperty("HoveredCandidateType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        PropertyInfo hasHoverProp = smType.GetProperty("HasHover", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        // 1. 悬停商店物品：关背包态保持，打开背包立即清理
        onEnter.Invoke(sm, new object[] { "shop_card_1", "ShopItem", "", -1, 1000L });
        Assert.Equal("ShopItem", (string)hoveredTypeProp.GetValue(sm)!);
        Assert.False((bool)clearMismatch.Invoke(sm, new object[] { false })!);
        Assert.True((bool)hasHoverProp.GetValue(sm)!);
        Assert.True((bool)clearMismatch.Invoke(sm, new object[] { true })!);
        Assert.False((bool)hasHoverProp.GetValue(sm)!);
        Assert.Equal(string.Empty, (string)hoveredTypeProp.GetValue(sm)!);

        // 2. 悬停背包物品：开背包态保持，关闭背包立即清理
        onEnter.Invoke(sm, new object[] { "stash_card_1", "StashItem", "", -1, 2000L });
        Assert.Equal("StashItem", (string)hoveredTypeProp.GetValue(sm)!);
        Assert.False((bool)clearMismatch.Invoke(sm, new object[] { true })!);
        Assert.True((bool)hasHoverProp.GetValue(sm)!);
        Assert.True((bool)clearMismatch.Invoke(sm, new object[] { false })!);
        Assert.False((bool)hasHoverProp.GetValue(sm)!);
        Assert.Equal(string.Empty, (string)hoveredTypeProp.GetValue(sm)!);
    }
}
