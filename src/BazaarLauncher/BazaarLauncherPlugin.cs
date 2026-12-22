using System;
using BazaarLauncher.Core;
using BazaarLauncher.Modules;
using BazaarLauncher.Modules.DesktopR16;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace BazaarLauncher;

/// <summary>
/// 《The Bazaar》BazaarModKit 客户端模块化宿主入口（重构修复 P0-2 / P0-6 / P2-5）：
///   - 保持全部既有 BepInEx 配置键与默认 ServerBase 兼容；
///   - 通过 ModuleHost 崩溃隔离沙箱逐一装载 14 个内置模块（每模块独立 SafeHarmonyPatcher + 熔断保护 + 耗时统计）；
///   - 自动扫描 BepInEx/plugins/BazaarMods/*.dll 与 BepInEx/mods/ 热加载外部第三方 IBazaarClientMod 扩展；
///   - OnDestroy 统一回收全部 Harmony 补丁、HTTP 取消令牌与运行时宿主对象，零僵尸补丁泄漏。
/// </summary>
[BepInPlugin(Guid, "BazaarLauncher", "18.1")]
public sealed class BazaarLauncherPlugin : BaseUnityPlugin
{
    public const string Guid = "local.thebazaar.bazaarlauncher";

    /// <summary>权威插件版本号（从程序集元数据与 [BepInPlugin] 动态解析，随构建版本自动同步，零硬编码漂移）。</summary>
    public static string PluginVersion { get; } = ResolveAuthoritativePluginVersion();

    private static string ResolveAuthoritativePluginVersion()
    {
        try
        {
            if (typeof(BazaarLauncherPlugin).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is System.Reflection.AssemblyInformationalVersionAttribute[] attrs && attrs.Length > 0
                && !string.IsNullOrWhiteSpace(attrs[0].InformationalVersion))
            {
                return attrs[0].InformationalVersion.Split('+')[0];
            }
            if (Attribute.GetCustomAttribute(typeof(BazaarLauncherPlugin), typeof(BepInPlugin)) is BepInPlugin meta
                && meta.Version != null)
            {
                return meta.Version.ToString(3);
            }
            return typeof(BazaarLauncherPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
        catch
        {
            return "0.0.0";
        }
    }

    internal static ManualLogSource Log;
    internal static ModuleHost Host { get; private set; }

    internal static ConfigEntry<bool> Enabled;
    internal static ConfigEntry<string> ServerBase;
    internal static ConfigEntry<bool> AcceptServerMods;
    internal static ConfigEntry<string> PlayerName;
    internal static ConfigEntry<bool> BypassSteam;
    internal static ConfigEntry<bool> UnlockEverything;
    internal static ConfigEntry<bool> DumpTraffic;
    internal static ConfigEntry<string> DumpDir;
    internal static ConfigEntry<bool> FastForwardFirstFight;
    internal static ConfigEntry<bool> FastForwardUserExplicitlySet;
    internal static ConfigEntry<int> RememberCombatSpeed;
    internal static ConfigEntry<int> OutOfCombatSpeedMultiplier;

    // 7 项独立可控、实时热生效的「视听减负」开关
    internal static ConfigEntry<bool> AutoSkipPvePostCombat;
    internal static ConfigEntry<bool> MuteIdleVoice;
    internal static ConfigEntry<bool> SkipTinyWorldFlash;
    internal static ConfigEntry<bool> SkipPvpVsIntro;
    internal static ConfigEntry<bool> SkipBoardRevealEffect;
    internal static ConfigEntry<bool> FastChestOpening;
    internal static ConfigEntry<bool> HeroRandomExclude;
    internal static ConfigEntry<string> VisualQuickResetHotkey;
    internal static ConfigEntry<bool> VisualQuickResetShowSideButton;

    // 局内军师 HUD 配置（供 Wave 2 CombatAdvisorHudModule 直接读取并由「体验与性能」卡片统一绑定）
    internal static ConfigEntry<bool> AdvisorHudEnabled;
    internal static ConfigEntry<bool> AdvisorShowMonsterWinRate;
    internal static ConfigEntry<bool> AdvisorShowEventPreview;
    internal static ConfigEntry<bool> AdvisorShowStashDigest;
    internal static ConfigEntry<bool> AdvisorShowCurvePanel;
    internal static ConfigEntry<bool> AdvisorShowHoverPreviewCurve;
    internal static ConfigEntry<bool> AdvisorShowTooltipTriggerChain;
    internal static ConfigEntry<string> AdvisorToggleHotkey;
    internal static ConfigEntry<float> AdvisorPanelOpacity;
    internal static ConfigEntry<int> AdvisorFontSizeMode;
    internal static ConfigEntry<bool> AdvisorCurveLogScale;
    internal static ConfigEntry<int> AdvisorCurveWindowSeconds;
    internal static ConfigEntry<float> AdvisorMonsterBadgeOffsetX;
    internal static ConfigEntry<float> AdvisorMonsterBadgeOffsetY;
    internal static ConfigEntry<float> AdvisorStashDigestOffsetX;
    internal static ConfigEntry<float> AdvisorStashDigestOffsetY;
    internal static ConfigEntry<float> AdvisorCurvePanelOffsetX;
    internal static ConfigEntry<float> AdvisorCurvePanelOffsetY;
    private static int _advisorHudConfigVersion;
    internal static int AdvisorHudConfigVersion => System.Threading.Volatile.Read(ref _advisorHudConfigVersion);

    internal static void NotifyAdvisorHudConfigChanged()
    {
        System.Threading.Interlocked.Increment(ref _advisorHudConfigVersion);
        if (AdvisorShowEventPreview != null && !AdvisorShowEventPreview.Value)
        {
            Desktop.OnHostDismissEncounterPreview();
        }
        try { AdvisorHudEnabled?.ConfigFile?.Save(); } catch { }
    }

    internal static void ResetAdvisorHudOffsets()
    {
        if (AdvisorMonsterBadgeOffsetX != null) AdvisorMonsterBadgeOffsetX.Value = 0f;
        if (AdvisorMonsterBadgeOffsetY != null) AdvisorMonsterBadgeOffsetY.Value = 0f;
        if (AdvisorStashDigestOffsetX != null) AdvisorStashDigestOffsetX.Value = 0f;
        if (AdvisorStashDigestOffsetY != null) AdvisorStashDigestOffsetY.Value = 0f;
        if (AdvisorCurvePanelOffsetX != null) AdvisorCurvePanelOffsetX.Value = 0f;
        if (AdvisorCurvePanelOffsetY != null) AdvisorCurvePanelOffsetY.Value = 0f;
        NotifyAdvisorHudConfigChanged();
    }
    internal static ConfigEntry<int> MaxForegroundFps;
    internal static ConfigEntry<bool> FrameRatePriority;
    internal static ConfigEntry<bool> AlignFramePacingToDisplay;
    internal static ConfigEntry<int> MenuFpsLimit;
    internal static ConfigEntry<int> BackgroundFps;
    internal static ConfigEntry<bool> LazyLoadCosmetics;
    internal static ConfigEntry<bool> ReduceHighConcurrencyVfx { get; private set; }
    internal static ConfigEntry<bool> MigratedV12_1Defaults;

    // 侧边设置浮窗停靠配置（默认贴屏幕右侧中段，局内默认收起为超窄耳标，彻底避免遮挡卡牌界面）
    internal static ConfigEntry<string> HudDockSide;
    internal static ConfigEntry<bool> HudDockInRunCollapsed;
    internal static ConfigEntry<bool> HudDockMenuCollapsed;
    internal static ConfigEntry<float> HudDockOffsetY;

    // 诊断与安全配置（默认安全关闭，彻底修复 P0-2 / P1-5）
    internal static ConfigEntry<bool> EnableGameDriver;
    internal static ConfigEntry<int> GameDriverPort;
    internal static ConfigEntry<bool> RequireGameDriverToken;
    internal static ConfigEntry<string> GameDriverToken;
    internal static ConfigEntry<bool> EnableCombatAudit;
    internal static ConfigEntry<bool> StrictBareClientAuditMode { get; private set; }

    internal static bool IsStrictBareClientAuditModeActive()
    {
        bool cfg = StrictBareClientAuditMode != null && StrictBareClientAuditMode.Value;
        string env = Environment.GetEnvironmentVariable(BareClientAuditPolicy.EnvVarName);
        return BareClientAuditPolicy.IsStrictAuditEnabled(cfg, env);
    }

    private void Awake()
    {
        Log = Logger;

        BindAllConfigEntries();

        if (!Enabled.Value)
        {
            Log.LogInfo("BazaarLauncher 已通过配置关闭，将完全按官方原版行为运行。");
            return;
        }

        FlightRingBuffer.InitializeAtStartup();
        HttpClientHub.ResetForStartup();
        DiagLog.InstallUnityErrorCapture();
        ModEventBus.BindMainThread();
        StartupR11.Install();
        R12.Install();
        MainThreadDispatcher.EnsureInstalled();

        Host = new ModuleHost();

        // 1. 优先实例化并注入核心宿主服务（UI 嵌入、卡图覆盖、四层本地化、性能遥测），供所有模块与第三方 Mod 使用
        var perfModule = new PerfOptimizerModule();
        var visualModule = new CustomContentVisualModule();
        var l10nModule = new LocalizationOverlayModule();
        var nativeUiModule = new NativeMenuEmbedModule();

        Host.Telemetry = perfModule;
        Host.VisualRegistry = visualModule;
        Host.LocalizationRegistry = l10nModule;
        Host.UiHost = nativeUiModule;

        // 2. 按职责顺序在独立崩溃隔离沙箱中加载全部 14 个内置模块（任一模块异常绝不拖垮其他模块）
        Host.RegisterAndLoad(new NetworkRedirectModule(), enabledOverride: true);
        Host.RegisterAndLoad(new OfflineAuthModule(), enabledOverride: true);
        Host.RegisterAndLoad(l10nModule);
        Host.RegisterAndLoad(perfModule);
        Host.RegisterAndLoad(visualModule);
        Host.RegisterAndLoad(nativeUiModule);
        Host.RegisterAndLoad(new CollectionUnlockModule(), enabledOverride: UnlockEverything.Value);
        bool strictBareAudit = IsStrictBareClientAuditModeActive();
        bool? compatSelfHealingOverride = BareClientAuditPolicy.ShouldInstallCompatSelfHealingPatches(strictBareAudit)
            ? (bool?)null
            : false;

        Host.RegisterAndLoad(new CombatSyncModule());
        Host.RegisterAndLoad(new QoLConvenienceModule());
        Host.RegisterAndLoad(new VisualQuickResetModule());
        Host.RegisterAndLoad(new CombatAdvisorHudModule());
        Host.RegisterAndLoad(new RealmStageOverlayModule());
        Host.RegisterAndLoad(new ArenaAndReportBridgeModule());
        Host.RegisterAndLoad(new CompatGameSimModule(), enabledOverride: compatSelfHealingOverride);
        Host.RegisterAndLoad(new CompatHintEnchantModule(), enabledOverride: compatSelfHealingOverride);
        Host.RegisterAndLoad(new CompatEncounterAssetModule(), enabledOverride: compatSelfHealingOverride);
        Host.RegisterAndLoad(new WorkshopUiModule());
        Host.RegisterAndLoad(new DiagInspectorModule());
        Host.RegisterAndLoad(new DiagGameDriverModule(), enabledOverride: GameDriver.ShouldAutoEnable());
        Host.RegisterAndLoad(new DiagTrafficDumpModule(), enabledOverride: DumpTraffic.Value);
        Host.RegisterAndLoad(new DiagBareClientAuditModule(), enabledOverride: BareClientAuditPolicy.ShouldInstallBareAuditObserver(strictBareAudit));

        // 3. 扫描并热加载 BepInEx/plugins/BazaarMods/*.dll 与 BepInEx/mods/ 下的第三方扩展 Mod
        int extCount = Host.DiscoverAndLoadExternalMods();

        // 4. 异步预拉取服务端 Mod 清单、PNG 资产缓存与四层中文词典
        ModContentSyncClient.Instance.TriggerFullSyncInBackground(forceDownload: false);

        string pluginVer = typeof(BazaarLauncherPlugin).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is System.Reflection.AssemblyInformationalVersionAttribute[] attrs && attrs.Length > 0
            ? attrs[0].InformationalVersion.Split('+')[0]
            : (typeof(BazaarLauncherPlugin).Assembly.GetName().Version?.ToString(3) ?? "18.1");
        Log.LogInfo(
            $"BazaarLauncher {pluginVer} (BazaarModKit) 启动就绪 -> {ServerBase.Value} | 玩家={PlayerIdentity.ResolveName()} | 外部扩展={extCount}");
        Desktop.Handle(0, this);
    }

    private void OnDestroy()
    {
        Desktop.Handle(9, this);
        try { DiagLog.UninstallUnityErrorCapture(); } catch { }
        try { Host?.ShutdownAll(); } catch { }
        try { BareClientAuditRuntime.Shutdown(); } catch { }
        try { CardBadgeArtLibrary.ReleaseAllOnMain(); } catch { }
        try { CompatAuditPatch.ReleasePrivateCjkFontOnMain(); } catch { }
        try { HttpClientHub.Shutdown(); } catch { }
        try { MainThreadDispatcher.Shutdown(); } catch { }
        Host = null;
    }

    private void BindAllConfigEntries()
    {
        Enabled = Config.Bind("General", "Enabled", true,
            "总开关。false = 完全按原版行为运行（连官方服）。");
        // D4-P2-6：清除硬编码私服公网 IP，默认指向本地回环自建服（联机地址由用户配置或 BazaarHub 写入）
        ServerBase = Config.Bind("General", "ServerBase", "http://127.0.0.1:8080",
            "自建服基址。默认 http://127.0.0.1:8080，联机可由配置或 BazaarHub 覆盖。");
        AcceptServerMods = Config.Bind("General", "AcceptServerMods", true,
            "是否允许接收当前服务器下发的 Mod 贴图与文案（关闭后不加载服务器下发的 Mod 资源）。");
        PlayerName = Config.Bind("General", "PlayerName", "",
            "玩家名（账号名）。留空则读游戏目录 player-name.txt，再退回系统用户名。");
        BypassSteam = Config.Bind("General", "BypassSteam", true,
            "摘掉 Steam 依赖：不需要 Steam 客户端与正版票据。");
        UnlockEverything = Config.Bind("General", "UnlockEverything", true,
            "解锁全部英雄 / 皮肤 / 藏品 / 赛季奖励。");

        FastForwardFirstFight = Config.Bind("Combat", "FastForwardFirstFight", true,
            "首场战斗（Day 1）默认开启 3x 加速；在游戏选项中手动关闭后将同步记忆。");
        FastForwardUserExplicitlySet = Config.Bind("Combat", "FastForwardUserExplicitlySet", false,
            "内部标记：玩家是否已在游戏选项中显式修改过首战加速开关。");
        RememberCombatSpeed = Config.Bind("Combat", "RememberCombatSpeed", 0,
            "记住战斗倍速（0 = 每次按默认/首战规则重置，1 / 2 / 3 / 5 = 记住指定倍速并在每场开战自动应用；开启记忆后点击战斗倍速芯片会自动更新）。");

        OutOfCombatSpeedMultiplier = Config.Bind("QoL", "OutOfCombatSpeedMultiplier", 1,
            "局外非战斗过场精细加速倍率（1 / 2 / 4 / 6；商店/选事件/拖拽/Tooltip/Picker 等待输入期间恒为 1x，仅在过场/发牌/新的一天演出期间按需提速）。");
        AutoSkipPvePostCombat = Config.Bind("QoL", "AutoSkipPvePostCombat", false,
            "PvE 战后自动触发继续/SKIP（仅限 PvE 非终局；主动点击回放或战后详情将立即取消当次自动跳过）。");
        MuteIdleVoice = Config.Bind("QoL", "MuteIdleVoice", false,
            "STFU 屏蔽闲置语音：拦截英雄/商人闲置发呆计时与自动闲聊播报。");
        SkipTinyWorldFlash = Config.Bind("QoL", "SkipTinyWorldFlash", false,
            "跳过十天票微缩世界跃迁刺眼白闪转场（仅匹配微缩世界跃迁，不影响其他必要转场）。");
        SkipPvpVsIntro = Config.Bind("QoL", "SkipPvpVsIntro", false,
            "跳过/极速快进 PvP VS 过场动画，直接进入战斗就绪。");
        SkipBoardRevealEffect = Config.Bind("QoL", "SkipBoardRevealEffect", false,
            "移除棋盘发牌与揭幕冗余特效，卡牌与棋盘即时可见无残留遮罩。");
        FastChestOpening = Config.Bind("QoL", "FastChestOpening", false,
            "极速开箱体验（默认关闭=100%原版）：开启后 8x 快进开箱与重复转钻动画、自动拉杆连开、3D 场景内置单开/十连/一键全开汇总浮条、局后宝箱/挑战加速，并实时热同步新获卡牌皮肤。");
        HeroRandomExclude = Config.Bind("QoL", "HeroRandomExclude", true,
            "在主大厅英雄选择界面支持右键/紧凑角标排除随机英雄，并与服务端 ExcludedRandomHeroes 同步。");
        VisualQuickResetHotkey = Config.Bind("QoL", "VisualQuickResetHotkey", "F5",
            "局内一键无感刷新画面（清空脏对象池并原位重建纯净视图）快捷键（F5 / F7 / F9 / None）。");
        VisualQuickResetShowSideButton = Config.Bind("QoL", "VisualQuickResetShowSideButton", true,
            "局内侧边停靠耳标旁显示超紧凑「刷新」快捷按钮（轻点 L1 无感刷新，长按 1.1 秒 L2 深度无缝重进）。");

        AdvisorHudEnabled = Config.Bind("AdvisorHud", "Enabled", true,
            "局内军师 HUD 总开关（控制野怪胜率徽标、背包摘要、伤害/防御曲线、悬停预览曲线与 Tooltip 触发链）。");
        AdvisorShowMonsterWinRate = Config.Bind("AdvisorHud", "ShowMonsterWinRate", true,
            "显示野怪三选一战前胜率徽标（支持 + 追加采样、开背包自动淡出与战后冻结回顾）。");
        AdvisorShowEventPreview = Config.Bind("AdvisorHud", "ShowEventPreview", true,
            "悬停事件时在右侧显示详情。内容较长时，可在事件头像或详情栏上滚动。");
        AdvisorShowStashDigest = Config.Bind("AdvisorHud", "ShowStashDigest", true,
            "背包关闭时在背包锚点旁显示实时摘要条（装配线拆解/加密货币估值/持有任务/包裹商人提醒）。");
        AdvisorShowCurvePanel = Config.Bind("AdvisorHud", "ShowCurvePanel", true,
            "显示左侧暗金伤害/防御曲线与斩杀线面板。");
        AdvisorShowHoverPreviewCurve = Config.Bind("AdvisorHud", "ShowHoverPreviewCurve", true,
            "悬停商店/技能/融合/附魔/事件候选时在曲线面板叠加第 4 条紫红预览曲线与差值。");
        AdvisorShowTooltipTriggerChain = Config.Bind("AdvisorHud", "ShowTooltipTriggerChain", true,
            "在原生卡牌 Tooltip 尾部追加 0-X 秒实战触发次数与主要充能/加速/减速联动摘要。");
        AdvisorToggleHotkey = Config.Bind("AdvisorHud", "ToggleHotkey", "F6",
            "展开/收起局内军师曲线面板的快捷键（如 F6 / F7 / Tab / None）。");
        AdvisorPanelOpacity = Config.Bind("AdvisorHud", "PanelOpacity", 0.90f,
            "局内军师曲线面板背景不透明度（0.30 - 1.00）。");
        AdvisorFontSizeMode = Config.Bind("AdvisorHud", "FontSizeMode", 1,
            "局内军师 HUD 字号档位（0 = 紧凑小字，1 = 标准，2 = 大字清晰）。");
        AdvisorCurveLogScale = Config.Bind("AdvisorHud", "CurveLogScale", false,
            "局内军师曲线纵轴是否默认采用对数（Log）刻度。");
        AdvisorCurveWindowSeconds = Config.Bind("AdvisorHud", "CurveWindowSeconds", 30,
            "局内军师曲线与 Tooltip 触发链默认观察时间窗口（秒，1-60）。");
        AdvisorMonsterBadgeOffsetX = Config.Bind("AdvisorHud", "MonsterBadgeOffsetX", 0f,
            "野怪胜率徽标自定义拖拽 X 偏移（像素）。");
        AdvisorMonsterBadgeOffsetY = Config.Bind("AdvisorHud", "MonsterBadgeOffsetY", 0f,
            "野怪胜率徽标自定义拖拽 Y 偏移（像素）。");
        AdvisorStashDigestOffsetX = Config.Bind("AdvisorHud", "StashDigestOffsetX", 0f,
            "背包摘要条自定义拖拽 X 偏移（像素）。");
        AdvisorStashDigestOffsetY = Config.Bind("AdvisorHud", "StashDigestOffsetY", 0f,
            "背包摘要条自定义拖拽 Y 偏移（像素）。");
        AdvisorCurvePanelOffsetX = Config.Bind("AdvisorHud", "CurvePanelOffsetX", 0f,
            "军师曲线面板自定义拖拽 X 偏移（像素）。");
        AdvisorCurvePanelOffsetY = Config.Bind("AdvisorHud", "CurvePanelOffsetY", 0f,
            "军师曲线面板自定义拖拽 Y 偏移（像素）。");

        MaxForegroundFps = Config.Bind("Performance", "MaxForegroundFps", 0,
            "前台游玩帧率上限（0 = 自动对齐显示器刷新率并开启硬件 VSync 消除 3:2 抖动；也可手动指定 60/120/144 等刷新率整数倍）。");
        FrameRatePriority = Config.Bind("Performance", "FrameRatePriority", true,
            "帧率优先：关闭原版 PerformanceController 动态降帧（DynamicFrameCapping），防止运行中误降锁 30 FPS。");
        AlignFramePacingToDisplay = Config.Bind("Performance", "AlignFramePacingToDisplay", true,
            "自动对齐显示器刷新率与硬件 VSync（在 60Hz 屏幕下消除 90 FPS 等非整数倍锁帧引发的 3:2 抖动，前台常驻 1ms 系统时钟精度）。");
        MenuFpsLimit = Config.Bind("Performance", "MenuFpsLimit", 60,
            "主大厅界面省电帧率上限（0 = 跟随前台上限）。");
        BackgroundFps = Config.Bind("Performance", "BackgroundFps", 20,
            "游戏窗口失去焦点切到后台时的降频帧率（默认 20 FPS 释放 GPU，0 = 不降频）。");
        LazyLoadCosmetics = Config.Bind("Performance", "LazyLoadCosmetics", true,
            "按需懒加载藏品：启动时仅加载当前穿戴装扮，跳过未穿戴 3D 藏品全量预加载，打开藏品柜时按需加载。");
        ReduceHighConcurrencyVfx = Config.Bind("Performance", "ReduceHighConcurrencyVfx", false,
            "高并发战斗特效节流开关（降低大场面粒子开销，与 F8 性能设置及 BazaarHub 共享配置键）。");
        MigratedV12_1Defaults = Config.Bind("CustomGameplay", "MigratedV12_1Defaults", false,
            "内部标记：是否已完成 V12.1 野怪多选一与开局倾向默认生效迁移。");

        HudDockSide = Config.Bind("UI", "HudDockSide", "Right",
            "自定义规则设置浮窗贴边方向：Right（屏幕右侧边缘，默认）或 Left（屏幕左侧边缘）。");
        HudDockInRunCollapsed = Config.Bind("UI", "HudDockInRunCollapsed", true,
            "局内设置浮窗是否默认收起为超窄侧边耳标（不遮挡卡牌、技能与商店界面；点击耳标可直接打开 F8 或展开快捷卡片）。");
        HudDockMenuCollapsed = Config.Bind("UI", "HudDockMenuCollapsed", false,
            "主菜单设置浮窗是否收起为超窄侧边耳标（默认展开贴右侧边，浏览卡牌图鉴时可一键收起）。");
        HudDockOffsetY = Config.Bind("UI", "HudDockOffsetY", 60f,
            "侧边设置浮窗沿屏幕侧边的纵向偏移像素（支持直接按住上下拖动调整）。");

        EnableGameDriver = Config.Bind("Diagnostics", "EnableGameDriver", false,
            "是否开启本地 HTTP 自动化驱动控制面（默认关闭保障生产安全；设置环境变量 BAZAAR_DRIVER_ENABLE=1 亦可临时启用）。");
        GameDriverPort = Config.Bind("Diagnostics", "GameDriverPort", 27182,
            "本地 HTTP 自动化驱动监听端口（仅绑定 127.0.0.1）。");
        RequireGameDriverToken = Config.Bind("Diagnostics", "RequireGameDriverToken", false,
            "启用驱动服务时是否强制随机生成并校验 X-Bazaar-Token（写入 BepInEx/config/bazaar_driver.token）。");
        GameDriverToken = Config.Bind("Diagnostics", "GameDriverToken", "",
            "可选固定驱动访问 Token；非空时所有本地驱动请求必须携带 X-Bazaar-Token 或 Authorization: Bearer。");
        EnableCombatAudit = Config.Bind("Diagnostics", "EnableCombatAudit", false,
            "是否记录每场战斗全帧触发明细审计（默认关闭以消除生产进战 GC 开销）。");
        StrictBareClientAuditMode = Config.Bind("Diagnostics", "StrictBareClientAuditMode", false,
            "严格裸协议黑匣子观测模式：开启后禁用 CompatAuditPatch/H-7 全部翻牌/解锁/自愈看门狗，仅做只读黑匣子采集并异步写入 logs/bare_client_audit.jsonl（默认关闭，正常玩家零开销）。");

        DumpTraffic = Config.Bind("Debug", "DumpTraffic", false,
            "把 /sessions、/commands 的原始字节落盘（差分测试用）。");
        DumpDir = Config.Bind("Debug", "DumpDir", "",
            "抓包输出目录。");
    }

    // ── 运行时切换服务器地址与接收开关 ────────────────────────────────────────

    internal static bool TrySwitchServerBase(string rawUrl, out string normalizedUrl, out string error)
    {
        normalizedUrl = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "服务器地址不能为空";
            return false;
        }
        string trimmed = rawUrl.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "服务器地址格式不正确（示例：http://127.0.0.1:8080）";
            return false;
        }

        normalizedUrl = trimmed;
        // P0-29 & D4-P1-6：先捕获旧服地址，严格按 6 步有序事务执行热切服（绝不先覆盖地址导致误删新服缓存）
        string oldServerBase = ServerBase?.Value ?? string.Empty;

        if (ServerBase != null)
        {
            ServerBase.Value = normalizedUrl;
            try { ServerBase.ConfigFile?.Save(); }
            catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] 保存 ServerBase 配置失败: " + ex.Message); }
        }
        if (Enabled != null && !Enabled.Value)
        {
            Enabled.Value = true;
            try { Enabled.ConfigFile?.Save(); }
            catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] 保存 Enabled 配置失败: " + ex.Message); }
        }

        // 完整热切服事务：1) 重设游戏原生 TheBazaar.Config 五大端点；2) 清空旧服 JWT/原生 Token 缓存并重签；
        // 3) 按 oldServerBase 删旧服缓存并推进 SyncGeneration 取消旧任务再同步新服；4) 重置 CustomGameplayUI 远端状态与 SSE。
        try { ApplyUrls(GameInspector.FindTypeSafe("TheBazaar.Config")); }
        catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] ApplyUrls 失败: " + ex.Message); }

        try { NameAuth.OnServerChanged(); }
        catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] NameAuth.OnServerChanged 失败: " + ex.Message); }

        try { ModContentSyncClient.Instance.OnServerChanged(oldServerBase); }
        catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] ModContentSyncClient.OnServerChanged 失败: " + ex.Message); }

        try { VanillaRuntimeHotpathPatches.TryTriggerStaticDataRefreshAsync("server-switch"); }
        catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] TryTriggerStaticDataRefreshAsync 失败: " + ex.Message); }

        MainThreadDispatcher.Enqueue(() =>
        {
            try { CustomGameplayUI.Instance?.OnServerBaseSwitched(); }
            catch (Exception ex) { Log?.LogWarning("[TrySwitchServerBase] OnServerBaseSwitched 失败: " + ex.Message); }
        });
        return true;
    }

    internal static void SetAcceptServerMods(bool accept)
    {
        if (AcceptServerMods != null)
        {
            AcceptServerMods.Value = accept;
            try { AcceptServerMods.ConfigFile?.Save(); } catch { }
        }
        if (!accept)
        {
            ModContentSyncClient.Instance.ClearThirdPartyServerModsKeepSystemActive();
            ModContentSyncClient.Instance.TriggerActiveBindingsSyncInBackground();
        }
        else
        {
            ModContentSyncClient.Instance.TriggerFullSyncInBackground(forceDownload: false);
        }
    }

    // ── URL 覆盖（由 Core.NetworkRedirectModule 沙箱化调用）───────────────────

    internal static void ApplyServerUrlPatches(SafeHarmonyPatcher patcher)
    {
        var t = AccessTools.TypeByName("TheBazaar.Config");
        if (t == null)
        {
            Log?.LogError("未找到 TheBazaar.Config，游戏结构可能已变更。");
            return;
        }

        patcher.TryPatch(
            t,
            "SetupCommandArgs",
            postfix: AccessTools.Method(typeof(BazaarLauncherPlugin), nameof(AfterSetupCommandArgs)),
            label: "TheBazaar.Config.SetupCommandArgs");

        ApplyUrls(t);
    }

    private static void AfterSetupCommandArgs()
    {
        try
        {
            ApplyUrls(GameInspector.FindTypeSafe("TheBazaar.Config"));
        }
        catch (Exception ex)
        {
            Log?.LogWarning("[BazaarLauncher] AfterSetupCommandArgs 异常已拦截: " + ex.Message);
        }
    }

    private static void ApplyUrls(Type t)
    {
        if (t == null) return;
        string baseUrl = (ServerBase?.Value ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;

        foreach (var prop in new[] { "SocketURL", "DataURL", "MaintenanceDataURL" })
        {
            SetStatic(t, prop, baseUrl);
        }
        // S20 旧版静态属性回退（S21 PTR 中 NetURL 已移除、TournamentURL 改为计算属性并由 BazaarSdkV2Bridge 劫持 ServerAddresses.For 重定向）
        TrySetOptionalLegacyStatic(t, "NetURL", baseUrl);
        TrySetOptionalLegacyStatic(t, "TournamentURL", baseUrl);
        Log?.LogInfo($"服务器端点已重定向 -> {baseUrl}");
    }

    private static void SetStatic(Type t, string prop, string value)
    {
        var p = AccessTools.Property(t, prop);
        if (p != null && p.CanWrite) { p.SetValue(null, value); return; }
        AccessTools.Field(t, "<" + prop + ">k__BackingField")?.SetValue(null, value);
    }

    private static void TrySetOptionalLegacyStatic(Type t, string prop, string value)
    {
        var p = AccessTools.Property(t, prop);
        if (p != null && p.CanWrite) { p.SetValue(null, value); return; }
        string backingName = "<" + prop + ">k__BackingField";
        foreach (var fi in t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
        {
            if (string.Equals(fi.Name, backingName, StringComparison.Ordinal))
            {
                fi.SetValue(null, value);
                return;
            }
        }
    }
}
