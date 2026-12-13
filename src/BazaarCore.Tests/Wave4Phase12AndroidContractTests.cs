using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 4 Phase 1 + Phase 2 安卓端与 Web 端同构瘦身、手机止卡 4 刀、
/// 原版设置零 WebView 原生注入、HUD 四组件全自由拖拽与打野任务完成预览跨仓契约守卫。
/// </summary>
public sealed class Wave4Phase12AndroidContractTests
{
    private const string AndroidRoot = @".-android";

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BazaarSelfHosted.sln"))
                || Directory.Exists(Path.Combine(dir.FullName, "src", "BazaarServer")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return @".";
    }

    private static string ReadAndroidFile(params string[] parts)
    {
        var full = Path.Combine(new[] { AndroidRoot }.Concat(parts).ToArray());
        Assert.True(File.Exists(full), $"缺少安卓端文件：{full}");
        return File.ReadAllText(full);
    }

    [Fact]
    public void AndroidMobileLagFix_FourCuts_AndZeroIdleArenaPolling_Contract()
    {
        if (!Directory.Exists(AndroidRoot)) return;

        string overlayJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarInAppOverlay.java");
        string advisorJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarAdvisorClient.java");
        string proxyJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarLocalProxyService.java");

        // 1. 悬浮窗收起后 15s 快速销毁 WebView 释放 120-250MB Chromium 内存
        Assert.Contains("WEBVIEW_IDLE_DESTROY_MS = 15_000L", overlayJava);
        Assert.DoesNotContain("WEBVIEW_IDLE_DESTROY_MS = 90_000L", overlayJava);

        // 2. 外层微顶栏彻底移除重型 SPA 编排台/工坊 WebView 页签，最顶栏常驻「上报」与「大厅」直达入口
        Assert.DoesNotContain("btnTabPlanner", overlayJava);
        Assert.DoesNotContain("btnTabWorkshop", overlayJava);
        Assert.Contains("btnTopUploadDiag", overlayJava);
        Assert.Contains("btnTopOpenHall", overlayJava);
        Assert.Contains("promptAndUploadDiagnostics", overlayJava);
        Assert.Contains("openBootstrapHall(activity)", overlayJava);
        Assert.Contains("syncOverlayEnabledState", overlayJava);
        Assert.Contains("openNativeSettings", overlayJava);
        Assert.Contains("triggerVisualReset", overlayJava);
        Assert.Contains("openExternalModule", overlayJava);
        Assert.Contains("setOpenNativeSettingsListener", overlayJava);

        // 3. 彻底消灭每 3.5 秒无条件轮询 /api/arena/active：仅大厅有活跃任务时轮询，局内与空闲 0 轮询
        Assert.Contains("hasActiveArenaTask", advisorJava);
        Assert.Contains("notifyArenaTaskHintActive", advisorJava);
        Assert.Contains("arenaWakeLock.wait()", advisorJava);

        // 4. 同步解析 AdvisorMonsterDto.questPreviews
        Assert.Contains("MonsterQuestPreview", advisorJava);
        Assert.Contains("parseMonsterQuestPreviews", advisorJava);
        Assert.Contains("questPreviews", advisorJava);
        Assert.Contains("completionRatePct", advisorJava);
        Assert.Contains("likelyCompletes", advisorJava);

        // 5. 本地代理自动补注 /api/account/* 鉴权头（foil-skins / local-rank / save-backup）
        Assert.Contains("\"/api/account/\"", proxyJava);
    }

    [Fact]
    public void AndroidConsoleHtml_FlatFourTabs_SlimmedAndPcIsomorphic_Contract()
    {
        if (!Directory.Exists(AndroidRoot)) return;

        string html = ReadAndroidFile("assets", "bazaar_console.html");

        // 单层扁平 4 栏，与 PC F8 100% 同名、同位、同序
        int idxModes = html.IndexOf("data-pane=\"modes\">模式玩法<", StringComparison.Ordinal);
        int idxSandbox = html.IndexOf("data-pane=\"sandbox\">沙盒发卡<", StringComparison.Ordinal);
        int idxMods = html.IndexOf("data-pane=\"mods\">Mod<", StringComparison.Ordinal);
        int idxSocial = html.IndexOf("data-pane=\"social\">社交<", StringComparison.Ordinal);
        Assert.True(idxModes >= 0, "缺少一级栏位「模式玩法」");
        Assert.True(idxSandbox > idxModes, "「沙盒发卡」应位于第 2 栏");
        Assert.True(idxMods > idxSandbox, "「Mod」应位于第 3 栏");
        Assert.True(idxSocial > idxMods, "「社交」应位于第 4 栏");
        Assert.Equal(4, Regex.Matches(html, "class=\"subtab\\b").Count);

        // 彻底删除冗余入口、快捷投降、极速开箱大卡与首屏性能大卡
        Assert.DoesNotContain("quickSurrenderEnabled", html);
        Assert.DoesNotContain("局内快捷投降", html);
        Assert.DoesNotContain("surrenderConfirmModal", html);
        Assert.DoesNotContain("四模块直达", html);
        Assert.DoesNotContain("chestToolboxCard", html);
        Assert.DoesNotContain("移动性能与省电", html);
        Assert.DoesNotContain("7大玩法模式", html);
        Assert.DoesNotContain("7 大玩法模式", html);

        // 首屏 5 核心模式 + 独立无尽开关 + 折叠更多娱乐模式（兼容 compat_doctor Stage 5）
        Assert.Contains("CORE_MODE_ORDER", html);
        Assert.Contains("更多娱乐模式", html);
        Assert.Contains("RandomTags", html);
        Assert.Contains("RandomSize", html);
        Assert.Contains("AllMini", html);
        Assert.Contains("MultiEnchant", html);
        Assert.Contains("DailyChallenge", html);

        // Mod 栏补齐删除卸载 + 远程服只读标示 + 无 Mod 极简单行提示
        Assert.Contains("/api/workshop/mods/", html);
        Assert.Contains("\"DELETE\"", html);
        Assert.Contains("🗑️ 删除", html);
        Assert.Contains("远程服只读 · 不可删除", html);
        Assert.Contains("前往启动大厅 → Mod 与换肤导入", html);

        // 社交栏保持纯净（不含云端诊断上报按钮，上报与大厅已常驻悬浮窗最顶栏）+ 保留画面重置/回大厅/三期存档导出桥接
        Assert.Contains("画面重置", html);
        Assert.Contains("回大厅", html);
        Assert.Contains("设置 → 大盗扎", html);
        Assert.Contains("/api/account/save-backup/export", html);
        Assert.DoesNotContain("一键上报云端", html);
        Assert.DoesNotContain("startUploadDiagnosticReport", html);
        Assert.DoesNotContain("uploadDiagnosticReport", html);
    }

    [Fact]
    public void AndroidLayerA_BootstrapHall_FourIsomorphicModules_Contract()
    {
        if (!Directory.Exists(AndroidRoot)) return;

        string hallJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarBootstrapActivity.java");

        // 与 PC BazaarHub 100% 同名同序 4 大模块
        int m1 = hallJava.IndexOf("\"启动与换服\"", StringComparison.Ordinal);
        int m2 = hallJava.IndexOf("\"Mod 与换肤\"", StringComparison.Ordinal);
        int m3 = hallJava.IndexOf("\"工坊与编排\"", StringComparison.Ordinal);
        int m4 = hallJava.IndexOf("\"存档与诊断\"", StringComparison.Ordinal);
        Assert.True(m1 >= 0, "启动大厅缺少模块 1：启动与换服");
        Assert.True(m2 > m1, "模块 2「Mod 与换肤」应在「启动与换服」之后");
        Assert.True(m3 > m2, "模块 3「工坊与编排」应在「Mod 与换肤」之后");
        Assert.True(m4 > m3, "模块 4「存档与诊断」应在「工坊与编排」之后");

        // Mod 导入/启停/删除 + 全闪卡开关 + 系统浏览器打开工坊/编排 + 黑匣子云端上报 + Wave 3 存档恢复
        Assert.Contains("REQ_PICK_MOD_SAF", hallJava);
        Assert.Contains("/api/workshop/mods/import", hallJava);
        Assert.Contains("/api/workshop/mods/", hallJava);
        Assert.Contains("/api/account/foil-skins", hallJava);
        Assert.Contains("1,241 张", hallJava);
        Assert.Contains("BazaarDiagnostics.uploadDiagnosticReport", hallJava);
        Assert.Contains("REQ_PICK_SAVE_SAF", hallJava);
        Assert.Contains("probeColdStartRecoveryBannerAsync", hallJava);
    }

    [Fact]
    public void AndroidLayerB_VanillaSettingsInjection_AndNativePerf_Contract()
    {
        if (!Directory.Exists(AndroidRoot)) return;

        string settingsDialogJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarNativeSettingsDialog.java");
        string bridgeJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarModSyncBridge.java");
        string qolHpp = ReadAndroidFile("native-hook", "bazaar_qol_fusion.hpp");
        string perfHpp = ReadAndroidFile("native-hook", "bazaar_mobile_perf.hpp");
        string smoothHpp = ReadAndroidFile("native-hook", "bazaar_android_smooth.hpp");
        string bridgeCpp = ReadAndroidFile("native-hook", "bazaar_mod_bridge.cpp");

        // 零 WebView 纯原生弹窗，4 分组与 PC 100% 同名同序，无快捷投降
        Assert.DoesNotContain("android.webkit.WebView", settingsDialogJava);
        int g1 = settingsDialogJava.IndexOf("\"1. 画面与性能\"", StringComparison.Ordinal);
        int g2 = settingsDialogJava.IndexOf("\"2. 节奏与减负\"", StringComparison.Ordinal);
        int g3 = settingsDialogJava.IndexOf("\"3. 预览与军师\"", StringComparison.Ordinal);
        int g4 = settingsDialogJava.IndexOf("\"4. 藏品与显示\"", StringComparison.Ordinal);
        Assert.True(g1 >= 0 && g2 > g1 && g3 > g2 && g4 > g3, "原生设置 4 分组必须按 1→2→3→4 顺序存在");
        Assert.DoesNotContain("quickSurrender", settingsDialogJava);
        Assert.DoesNotContain("快捷投降", settingsDialogJava);
        Assert.Contains("帧率优先", settingsDialogJava);
        Assert.Contains("clearAllHudDragPositions", settingsDialogJava);
        Assert.Contains("/api/account/foil-skins", settingsDialogJava);
        Assert.Contains("/api/account/local-rank", settingsDialogJava);

        // 底部第 5 组兜底区：黑匣子一键云端上报 + 返回启动大厅（禁 CLEAR_TOP）+ 显示局内悬浮球防失联开关
        Assert.Contains("\"5. 快捷诊断与大厅\"", settingsDialogJava);
        Assert.Contains("BazaarDiagnostics.uploadDiagnosticReport", settingsDialogJava);
        Assert.Contains("/api/diagnostics/incident-snapshot?format=text&combats=20", settingsDialogJava);
        Assert.Contains("open_hall", settingsDialogJava);
        Assert.DoesNotContain("FLAG_ACTIVITY_CLEAR_TOP", settingsDialogJava);
        Assert.Contains("BazaarConfig.isOverlayEnabled", settingsDialogJava);
        Assert.Contains("BazaarConfig.setOverlayEnabled", settingsDialogJava);
        Assert.Contains("syncOverlayEnabledState", settingsDialogJava);

        // 原版设置左侧「大盗扎」页签 IL2CPP 注入 + 零裸 DobbyHook + 零 #132 违规
        Assert.Contains("ScrollSpyController", qolHpp);
        Assert.Contains("OptionsDialogController", qolHpp);
        Assert.Contains("Fusion.ScrollSpyController.Awake", qolHpp);
        Assert.Contains("Fusion.OptionsDialogController.Awake", qolHpp);
        Assert.Contains("onNativeOpenSettingsDialog", qolHpp);
        Assert.Contains("onNativeOpenSettingsDialog", bridgeJava);
        Assert.DoesNotContain("DobbyHook(", qolHpp);
        Assert.DoesNotContain("il2cpp_field_set_value(", qolHpp);

        // BPP 帧率优先（禁 DynamicFrameCapping）+ 4 档渲染比例（100/80/67/50）
        Assert.Contains("SetFrameRatePriorityFromJni", smoothHpp);
        Assert.Contains("g_frameRatePriorityEnabled", smoothHpp);
        Assert.Contains("SanitizeRenderScalePct", perfHpp);
        Assert.Contains("UpdatePerfConfigExFromJni", perfHpp);
        Assert.Contains("nativeUpdatePerfConfigEx", bridgeCpp);
        Assert.Contains("nativeUpdatePerfConfigEx", bridgeJava);
    }

    [Fact]
    public void AndroidLayerCPlus_FusionHud_FreeDrag_AndQuestMicroCapsule_Contract()
    {
        if (!Directory.Exists(AndroidRoot)) return;

        string hudJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarFusionHudView.java");
        string cfgJava = ReadAndroidFile("launcher-java", "com", "bazaar", "selfhosted", "BazaarConfig.java");

        // 四组件全自由拖拽 + 坐标持久化 + 一键重置
        Assert.Contains("DRAG_KEY_CURVE_EAR", hudJava);
        Assert.Contains("DRAG_KEY_CURVE_PANEL", hudJava);
        Assert.Contains("DRAG_KEY_STASH_DIGEST", hudJava);
        Assert.Contains("DRAG_KEY_COMBAT_CONTROL", hudJava);
        Assert.Contains("DRAG_KEY_MONSTER_GROUP", hudJava);
        Assert.Contains("resetAllHudPositions", hudJava);
        Assert.Contains("getHudDragPos", cfgJava);
        Assert.Contains("setHudDragPos", cfgJava);
        Assert.Contains("clearAllHudDragPositions", cfgJava);
        Assert.Contains("getPerfRenderScalePct", cfgJava);
        Assert.Contains("isPerfFrameRatePriority", cfgJava);

        // 单行野怪微胶囊 + 任务完成金标与展开浮泡预测
        Assert.Contains("⭐任务", hudJava);
        Assert.Contains("questPreviews", hudJava);
        Assert.Contains("likelyCompletes", hudJava);
    }

    [Fact]
    public void WebPlanner_SecondaryScreenCopy_AndQuestPreview_Contract()
    {
        string repoRoot = ResolveRepoRoot();
        string plannerHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "wwwroot", "planner", "index.html"));
        string advisorJs = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "wwwroot", "planner", "advisor.js"));

        // 保留 PC 外部浏览器完整能力（advisor.js / btnSaveBackup / mod-advisor）
        Assert.Contains("advisor.js", plannerHtml);
        Assert.Contains("btnSaveBackup", plannerHtml);
        Assert.Contains("id=\"mod-advisor\"", plannerHtml);

        // 清理过时的「手机实时伴生」误导文案，引导局内优先原生 HUD，且支持展示任务完成预览
        Assert.DoesNotContain("手机实时伴生", plannerHtml);
        Assert.Contains("原生 HUD", plannerHtml);
        Assert.Contains("questPreviews", advisorJs);
        Assert.Contains("likelyCompletes", advisorJs);
    }
}
