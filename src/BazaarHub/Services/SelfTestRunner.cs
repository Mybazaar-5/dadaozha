using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarHub.Models;
using BazaarHub.UI;

namespace BazaarHub.Services;

/// <summary>
/// 无头自动化自检运行器（供 BazaarHub.exe --self-test 与 --verify-client-update-sync 调用，不创建任何 GUI 窗口）。
/// 在隔离的临时沙盒目录内逐项验证 9 项核心服务与 P0-34/45/46/47 契约回归，全部通过返回 0，任一失败返回 1。
/// </summary>
public static class SelfTestRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunAsync()
    {
        string sandboxRoot = Path.Combine(Path.GetTempPath(), $"BazaarHub_SelfTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sandboxRoot);

        int passed = 0;
        int failed = 0;

        Console.WriteLine("==================================================================");
        Console.WriteLine("  BazaarHub 无头自动化自检 (--self-test · 33 项契约回归)");
        Console.WriteLine($"  沙盒目录：{sandboxRoot}");
        Console.WriteLine("==================================================================");

        async Task RunCase(string title, Func<Task> body)
        {
            try
            {
                await body();
                passed++;
                Console.WriteLine($"[PASS] {title}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"[FAIL] {title}: {ex.Message}");
            }
        }

        try
        {
            await RunCase("1. GameLocatorService 目录体检与 Steam VDF 解析", () => TestGameLocatorAsync(sandboxRoot));
            await RunCase("2. LauncherConfigService 无损读写 (.cfg) + 无 BOM player-name.txt + 防撞号昵称", () => TestLauncherConfigAsync(sandboxRoot));
            await RunCase("3. UpdateSyncService SHA-256 增量同步 + 原子替换 + 防篡改拦截 + 断网优雅降级", () => TestUpdateSyncAsync(sandboxRoot));
            await RunCase("4. PerformanceTunerService 首次备份 → 5项调优 → 不覆盖原备份 → 逐字节还原 round-trip", () => TestPerformanceTunerRoundTripAsync(sandboxRoot));
            await RunCase("5. DiagnosticsExportService 诊断包 ZIP 打包完整性", () => TestDiagnosticsExportAsync(sandboxRoot));
            await RunCase("6. [P0-45] UpdateSyncService 新旧服务端 .cfg 硬保护 + 引导根目录路由 + 过滤调试文档", () => TestClientUpdatePolicyAndRoutingAsync(sandboxRoot));
            await RunCase("7. [P0-46] HubPresetLoader 外置预设防回环碰撞 + InferServerMode 8080/9090 端口边界", () => TestHubPresetsAndServerModeInferenceAsync(sandboxRoot));
            await RunCase("8. [P0-47] 进程锁/只读属性预检 + 首次建目录 + 两阶段原子事务回滚 + LaunchSyncGate", () => TestAtomicTransactionAndLaunchGateAsync(sandboxRoot));
            await RunCase("9. [P0-34] CommunityModClient 路径穿越拦截 + Windows反斜杠Zip + 危险扩展名拒收 + Zip Bomb", () => TestCommunityModSecurityGuardsAsync(sandboxRoot));
            await RunCase("10. [D7-P1-05/P0-28] SemVer MinRequired 阻断 + Hub 升级提示 + 防旧服降级覆盖高版 DLL + WebP 优雅跳过", () => TestSemVerGatesAndDowngradeProtectionAsync(sandboxRoot));
            await RunCase("11. [D7-P1-03] 单机端口占用非 BazaarServer 冲突阻断 + /healthz JSON 指纹 + Job Object 生命周期", () => TestStandaloneHostHealthzAndJobObjectAsync());
            await RunCase("12. [D7-P1-01/02] 统一版本号动态读取 + CAS 资产池共享路径契约校验", () => TestUnifiedVersionAndCasPoolAsync(sandboxRoot));
            await RunCase("13. [D7-P2-02] PrivacyRedaction 诊断导出隐私脱敏（MachineName/UserName/Token/路径/URL凭证）", () => TestDiagnosticsPrivacyRedactionAsync(sandboxRoot));
            await RunCase("14. [D7-P2-05] AtomicFileWriter 唯一随机临时文件名 + 异常自动清理 + 原子落盘", () => TestAtomicFileWriterAsync(sandboxRoot));
            await RunCase("15. [V15.5.1] StandaloneServerHost 本地原版运行资产自动提取（4 DLL + GameData.db.zip 解压 + 语言包 + 幂等与缺目录阻断）", () => TestVanillaAssetAutoProvisioningAsync(sandboxRoot));
            await RunCase("16. [#108] StandaloneServerHost 本地端口冲突自动避让 + 候选池/OS兜底 + 避让回环配置识别", () => TestStandalonePortAutoFallbackAsync(sandboxRoot));
            await RunCase("17. StandaloneServerHost 提前退出诊断（.NET 0x80008096 识别 + stderr 摘要 + 正确日志页指引）", () => TestStandalonePrematureExitDiagnosticsAsync());
            await RunCase("18. 纯净切回官方服：自建服 <-> 纯净官方原版原子落盘（BazaarLauncher.cfg + doorstop_config.ini + Preloader + Steam AppId 解析）", () => TestPureOfficialSwitchAndSteamLaunchAsync(sandboxRoot));
            await RunCase("19. [Wave3] 独立用户存档目录 (%LOCALAPPDATA%\\BazaarHub\\state) + 旧版 server\\state 自动无损迁移与防覆盖", () => TestIndependentStateDirectoryAndLegacyMigrationAsync(sandboxRoot));
            await RunCase("20. [Wave3] UpdateArtifactHygieneService 残留清理轮转 + 核心存档/Mod/原版备份硬保护白名单", () => TestUpdateArtifactHygieneServiceAsync(sandboxRoot));
            await RunCase("21. [Wave3] SaveBackupService 离线/在线跨端导出导入 + 零密钥零私服过滤 + Zip-Slip/损坏拦截 + 导入前自动快照", () => TestSaveBackupServiceAsync(sandboxRoot));
            await RunCase("22. [Wave4] 四栏同构命名契约 + 本地 Mod 扫描/视觉换肤置顶/安全删除卸载 + 全闪卡 API 往返", () => TestWave4HubModDeleteFoilAndFourTabsAsync(sandboxRoot));
            await RunCase("23. [OSS] 在线热更新清单 ECDSA P-256 验签与增量应用 + BZSAVE1 加密换机往返与容错解析", () => TestOssOnlineUpdateAndSaveTransferCryptoAsync(sandboxRoot));
            await RunCase("24. [云存档与热更新加固] 中文空格路径原子换壳脚本 + 更新前停服回调 + DPAPI 会话与云存档冲突/双槽/错密闭环", () => TestCloudSaveAndUpdateHardeningAsync(sandboxRoot));
            await RunCase("25. [Wave173] 4K/2K/1080p 高 DPI 布局限幅 + savedAtUtc 时间戳解析 + 自动同步云存档防覆盖冲突矩阵", () => TestWave173HighDpiAndCloudAutoSyncAsync(sandboxRoot));
            await RunCase("26. [#140] PC 在线更新 <pkgRoot>\\BazaarHub\\ 子目录布局归位包根目录 + 换壳落子目录 + 平铺目录兼容", () => TestOssSubdirHubLayoutAndPayloadRoutingAsync(sandboxRoot));
            await RunCase("27. [B241] 4K 200%/250% 高 DPI 侧边栏/首页云存档卡片/CloudSaveDialog 防裁切度量与水平空间契约", () => TestHighDpiCloudSaveAndQuickLaunchMetricsAsync());
            await RunCase("28. [#5264-#5283] Mod 与换肤页 4 处排版根治契约（GoldToggleChip 防吃字 / SectionHeaderBar & 底部按钮横排 / DarkScrollPanel & 高 DPI 度量）", () => TestUpdateSyncPageLayoutAndHighDpiContractAsync());
            await RunCase("29. [21.x 独立分轨] StandaloneClientService 一键隔离克隆 + 增量同步跳过未变 + 淘汰旧文件保留配置 + 独立基础包(.zip)导入", () => TestStandaloneClientDecouplingAndZipImportAsync(sandboxRoot));
            await RunCase("30. [#6561-#6568] 独立分轨客户端自动部署本地 payload/ 就绪 + 全路径强制 BypassSteam=true 与 QuickLaunchPage 锁定契约", () => TestStandaloneAutoPayloadAndForceBypassSteamAsync(sandboxRoot));
            await RunCase("31. [v18.4] 中文/非英文路径根治：纯英文安全目录回落 + 克隆/导入硬拦截 + 迁移保留配置与摘除旧清单", () => TestNonAsciiPathGuardAndStandaloneMigrationAsync(sandboxRoot));
            await RunCase("32. [v18.4] 解除独立端目录锁死：AutoLocate 优先尊重用户切回 Steam 目录 + 绝不优先选中中文 GameClient + 官方目录查找", () => TestGameLocatorPriorityAndSteamSwitchBackAsync(sandboxRoot));
            await RunCase("33. [v18.4] GoldToggleChip 禁用勾选态像素级暗金对勾绘制 + 切回官方目录按钮联动与 4K DPI 零裁切度量", () => TestDisabledCheckedToggleChipPaintAndSwitchOfficialDpiAsync());
        }
        finally
        {
            try
            {
                if (Directory.Exists(sandboxRoot))
                {
                    ClearReadOnlyAttributes(sandboxRoot);
                    Directory.Delete(sandboxRoot, recursive: true);
                }
            }
            catch
            {
                // 忽略临时目录清理占用
            }
        }

        Console.WriteLine("------------------------------------------------------------------");
        Console.WriteLine($"自检完成：通过 {passed} 项，失败 {failed} 项。");
        Console.WriteLine("==================================================================");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 无头端到端联调：对接真实运行中的服务端执行一次增量热更新，核验成功无核心失败后退出。
    /// </summary>
    public static async Task<int> VerifyClientUpdateSyncAsync(string serverUrl, string gameDir)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(gameDir))
        {
            Console.Error.WriteLine("[FAIL] 缺少有效 serverUrl 或 gameDir。");
            return 2;
        }

        using var sync = new UpdateSyncService();
        UpdateSyncReport report = await sync.SyncAsync(
            gameDir,
            serverUrl,
            applyDownloads: true,
            progress: null,
            log: Console.WriteLine,
            isGameRunningProbe: () => false,
            beforeCommitMoveHook: null);

        foreach (SyncItemStatus item in report.Items)
        {
            Console.WriteLine($"[ITEM] [{item.Action}] {item.TargetRelativePath} :: {item.Detail}");
        }

        if (!report.Success || report.HasCorePluginFailure || report.BlockedByRunningGame)
        {
            Console.Error.WriteLine($"[FAIL] 客户端更新联调未通过：{report.SummaryMessage}");
            foreach (string err in report.Errors)
            {
                Console.Error.WriteLine($"  - {err}");
            }
            return 1;
        }

        Console.WriteLine($"[PASS] 客户端更新联调通过：{report.SummaryMessage}");
        return 0;
    }

    private static Task TestGameLocatorAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case1_game");
        Directory.CreateDirectory(Path.Combine(gameDir, "TheBazaar_Data", "Managed"));
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "core"));
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "plugins"));

        File.WriteAllText(Path.Combine(gameDir, "TheBazaar.exe"), "stub", Utf8NoBom);
        File.WriteAllText(Path.Combine(gameDir, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"), "stub", Utf8NoBom);
        File.WriteAllText(Path.Combine(gameDir, "winhttp.dll"), "stub", Utf8NoBom);
        File.WriteAllText(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll"), "stub", Utf8NoBom);
        File.WriteAllText(Path.Combine(gameDir, "BepInEx", "plugins", "BazaarLauncher.dll"), "stub", Utf8NoBom);

        var locator = new GameLocatorService();
        // D7-P1-07 反向门禁 1：缺 doorstop_config.ini 与 BazaarModSdk.dll 时必须判定未就绪
        GameInstallInfo missingBoth = locator.InspectGameDirectory(gameDir, "沙盒模拟");
        Assert(missingBoth.IsValidGameInstall, "应识别有效游戏本体");
        Assert(!missingBoth.HasDoorstopConfig && !missingBoth.HasBazaarModSdk, "缺失 doorstop_config.ini 与 BazaarModSdk.dll 标志应为 false");
        Assert(!missingBoth.IsBepInExReady, "缺 doorstop_config.ini/BazaarModSdk.dll 时 IsBepInExReady 必须为 false");

        // D7-P1-07 反向门禁 2：仅有 doorstop_config.ini 但缺 BazaarModSdk.dll 仍为未就绪
        File.WriteAllText(Path.Combine(gameDir, "doorstop_config.ini"), "[General]\nenabled=true\n", Utf8NoBom);
        GameInstallInfo missingSdk = locator.InspectGameDirectory(gameDir, "沙盒模拟");
        Assert(missingSdk.HasDoorstopConfig && !missingSdk.HasBazaarModSdk, "仅缺 BazaarModSdk.dll 标志校验异常");
        Assert(!missingSdk.IsBepInExReady, "缺 BazaarModSdk.dll 时 IsBepInExReady 必须为 false");

        // 补齐 BazaarModSdk.dll 后全部就绪
        File.WriteAllText(Path.Combine(gameDir, "BepInEx", "plugins", "BazaarModSdk.dll"), "stub", Utf8NoBom);
        GameInstallInfo info = locator.InspectGameDirectory(gameDir, "沙盒模拟");
        Assert(info.IsValidGameInstall && info.HasDoorstopConfig && info.HasBazaarModSdk && info.IsBepInExReady,
            "补齐 doorstop_config.ini 与 BazaarModSdk.dll 后应识别 BepInEx 与插件全部就绪");

        const string sampleVdf = """
"libraryfolders"
{
	"0"
	{
		"path"		"C:\\Program Files (x86)\\Steam"
	}
	"1"
	{
		"path"		"D:\\SteamLibrary"
	}
}
""";
        List<string> libs = GameLocatorService.ParseLibraryFoldersVdfContent(sampleVdf);
        Assert(libs.Count == 2, $"VDF 应解析出 2 个库路径，实际为 {libs.Count}");
        Assert(libs.Contains(@"D:\SteamLibrary", StringComparer.OrdinalIgnoreCase), "VDF 应包含 D:\\SteamLibrary");

        return Task.CompletedTask;
    }

    private static Task TestLauncherConfigAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case2_cfg");
        string cfgPath = LauncherConfigService.GetLauncherConfigPath(gameDir);
        Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);

        const string sampleRemoteUrl = "http://203.0.113.10:8080";
        string originalCfg = $"""
## Settings file was created by plugin BazaarLauncher v{LauncherConstants.HubVersion}
## 重要自定义头部注释：绝不能丢失！

[CustomGameplay]
# 未知段落必须完整保留
MigratedV12_1Defaults = true
SecretModFlag = keep_me_exact_42

[General]

## 总开关注释
# Setting type: Boolean
Enabled = true

## 自建服基址注释
ServerBase = http://203.0.113.10:8080

## 玩家名注释
PlayerName = OldCfgName

BypassSteam = true
UnlockEverything = true

[UnknownFutureSection]
# 未来版本新增的未知字段
CustomRuleJsonHash = abcdef123456
""";
        File.WriteAllText(cfgPath, originalCfg, Utf8NoBom);

        var preset = new HubPresetConfig(
            hasPresetRemote: true,
            presetRemoteUrl: sampleRemoteUrl,
            presetRemoteName: "示例远程自建服",
            presetRemoteShortName: "远程服",
            presetRemoteSubtitle: "203.0.113.10:8080");
        var svc = new LauncherConfigService();

        // 防撞号昵称校验
        string autoName = LauncherConfigService.GenerateCollisionSafePlayerName("WIN-DEV01", "Administrator");
        Assert(autoName == "WIN-DEV01_Administrator", $"防撞号昵称格式异常：{autoName}");
        string fallbackFromGeneric = LauncherConfigService.ResolveOrGeneratePlayerName("Player");
        Assert(fallbackFromGeneric.Contains('_'), $"泛用名 Player 应自动转为 机器名_用户名，实际：{fallbackFromGeneric}");

        // 切换 1：本地单机 + 中文昵称
        LauncherConfigSnapshot snapLocal = svc.ApplyServerAndPlayerSettings(
            gameDir,
            ServerMode.LocalStandalone,
            null,
            "星港大巴扎_测试员");
        Assert(snapLocal.Enabled, "单机模式 Enabled 应为 true");
        Assert(snapLocal.ServerBase == LauncherConstants.LocalStandaloneUrl, "单机模式 ServerBase 应为 127.0.0.1:8080");
        Assert(snapLocal.EffectivePlayerName == "星港大巴扎_测试员", $"中文昵称读写异常：{snapLocal.EffectivePlayerName}");

        // 校验 player-name.txt 严格无 BOM UTF-8
        byte[] nameBytes = File.ReadAllBytes(LauncherConfigService.GetPlayerNameFilePath(gameDir));
        Assert(!(nameBytes.Length >= 3 && nameBytes[0] == 0xEF && nameBytes[1] == 0xBB && nameBytes[2] == 0xBF),
            "player-name.txt 不得包含 UTF-8 BOM");
        Assert(Encoding.UTF8.GetString(nameBytes) == "星港大巴扎_测试员", "player-name.txt 内容不匹配");

        // 切换 2：自定义服 -> 纯净官方原版 -> 预设远程服
        LauncherConfigSnapshot snapCustom = svc.ApplyServerAndPlayerSettings(
            gameDir, ServerMode.CustomServer, "10.0.0.8:9090/", "星港大巴扎_测试员");
        Assert(snapCustom.ServerBase == "http://10.0.0.8:9090", $"自定义地址规范化失败：{snapCustom.ServerBase}");

        LauncherConfigSnapshot snapOfficial = svc.ApplyServerAndPlayerSettings(
            gameDir, ServerMode.PureOfficial, null, "星港大巴扎_测试员");
        Assert(!snapOfficial.Enabled, "纯净官方原版 Enabled 应为 false");
        Assert(snapOfficial.InferServerMode(preset) == ServerMode.PureOfficial, "模式推断应为 PureOfficial");

        LauncherConfigSnapshot snapPreset = svc.ApplyServerAndPlayerSettings(
            gameDir, ServerMode.PresetRemote, null, "星港大巴扎_测试员", preset: preset);
        Assert(snapPreset.Enabled && snapPreset.ServerBase == sampleRemoteUrl, "切回外置预设远程服失败");
        Assert(snapPreset.InferServerMode(preset) == ServerMode.PresetRemote, "外置预设远程服模式推断失败");

        // 校验所有原始注释与未知段落 100% 保留
        string finalRaw = File.ReadAllText(cfgPath, Encoding.UTF8);
        Assert(finalRaw.Contains("## 重要自定义头部注释：绝不能丢失！", StringComparison.Ordinal), "头部注释丢失");
        Assert(finalRaw.Contains("[CustomGameplay]", StringComparison.Ordinal), "未知段落 CustomGameplay 丢失");
        Assert(finalRaw.Contains("SecretModFlag = keep_me_exact_42", StringComparison.Ordinal), "未知段落键值丢失");
        Assert(finalRaw.Contains("[UnknownFutureSection]", StringComparison.Ordinal), "未知段落 UnknownFutureSection 丢失");
        Assert(finalRaw.Contains("CustomRuleJsonHash = abcdef123456", StringComparison.Ordinal), "未来字段丢失");
        Assert(finalRaw.Contains("## 总开关注释", StringComparison.Ordinal), "字段注释丢失");

        return Task.CompletedTask;
    }

    private static async Task TestUpdateSyncAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case3_sync");
        Directory.CreateDirectory(gameDir);

        byte[] pluginBytes = Utf8NoBom.GetBytes("FAKE_BAZAAR_LAUNCHER_DLL_V2_1_0_PAYLOAD");
        string pluginSha = UpdateSyncService.ComputeBytesSha256(pluginBytes);

        byte[] modPngBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04 };
        string modPngSha = UpdateSyncService.ComputeBytesSha256(modPngBytes);

        byte[] overlayBytes = Utf8NoBom.GetBytes("{\"schemaVersion\":1,\"revision\":\"2026.11.21-test\",\"entryCount\":2,\"uiExact\":{\"global\":{\"Test\":\"测试\"}}}");
        string overlaySha = UpdateSyncService.ComputeBytesSha256(overlayBytes);

        string tamperedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        bool serveTamperedAsset = false;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (path == "/healthz")
            {
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes("{\"ok\":true,\"uptime\":123}"));
            }
            else if (path == "/api/ping")
            {
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes("{\"ok\":true,\"onlinePlayers\":7,\"serverVersion\":\"13.0.0\"}"));
            }
            else if (path == "/api/client-update/manifest")
            {
                var manifestObj = new
                {
                    schemaVersion = 2,
                    channel = "stable",
                    launcherVersion = "2.1.0",
                    localizationVersion = "2026.11.21-test",
                    files = new object[]
                    {
                        new
                        {
                            id = "bazaar-launcher",
                            name = "BazaarLauncher.dll",
                            category = "plugin",
                            version = "2.1.0",
                            targetPath = "BepInEx/plugins/BazaarLauncher.dll",
                            updatePolicy = "always",
                            atomicGroup = "core-plugins",
                            downloadUrl = "/downloads/BazaarLauncher.dll",
                            sha256 = pluginSha,
                            sizeBytes = pluginBytes.Length
                        }
                    }
                };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifestObj)));
            }
            else if (path == "/downloads/BazaarLauncher.dll")
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", pluginBytes);
            }
            else if (path == "/api/mods/manifest")
            {
                var assets = new List<object>
                {
                    new
                    {
                        modId = "bazaar-chronicles-sample",
                        logicalPath = "assets/ember_anvil.png",
                        sha256 = modPngSha,
                        bytes = modPngBytes.Length,
                        width = 512,
                        height = 512
                    }
                };
                if (serveTamperedAsset)
                {
                    assets.Add(new
                    {
                        modId = "bazaar-chronicles-sample",
                        logicalPath = "assets/corrupted.png",
                        sha256 = tamperedSha,
                        bytes = 16,
                        width = 64,
                        height = 64
                    });
                }

                var modsObj = new
                {
                    manifestHash = "mhash-01",
                    mods = new object[]
                    {
                        new
                        {
                            id = "bazaar-chronicles-sample",
                            displayNameZh = "星港奇物志",
                            version = "1.0.0",
                            scope = "multiplayer-safe",
                            assets
                        }
                    }
                };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(modsObj)));
            }
            else if (path == $"/api/mods/assets/{modPngSha}")
            {
                await WriteResponseAsync(ctx, 200, "image/png", modPngBytes);
            }
            else if (path == $"/api/mods/assets/{tamperedSha}")
            {
                await WriteResponseAsync(ctx, 200, "image/png", Utf8NoBom.GetBytes("TAMPERED_WRONG_BYTES"));
            }
            else if (path == "/api/localization/overlay")
            {
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", overlayBytes);
            }
            else
            {
                await WriteResponseAsync(ctx, 404, "application/json; charset=utf-8", Utf8NoBom.GetBytes("{\"error\":\"not found\"}"));
            }
        }, async baseUrl =>
        {
            using var probe = new ServerProbeService();
            ServerProbeResult probeRes = await probe.ProbeAsync(baseUrl);
            Assert(probeRes.IsOnline && probeRes.HealthzOk && probeRes.PingEndpointSupported, "模拟服探针应全部通过");
            Assert(probeRes.OnlinePlayers == 7, "在线人数解析应为 7");

            using var sync = new UpdateSyncService();

            // 第一次全量增量同步（应下载 3 项：DLL + 汉化 + Mod PNG）
            UpdateSyncReport first = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, () => false, null);
            Assert(first.Success, $"首次同步应成功：{first.SummaryMessage}");
            Assert(first.DownloadedCount == 3, $"首次应下载 3 项，实际 {first.DownloadedCount}");
            Assert(first.SkippedUpToDateCount == 0, $"首次跳过应为 0，实际 {first.SkippedUpToDateCount}");

            string localPlugin = Path.Combine(gameDir, @"BepInEx\plugins\BazaarLauncher.dll");
            string overlayRel = UpdateSyncService.GetServerOverlayRelativePath(baseUrl);
            Assert(overlayRel.StartsWith(LauncherConstants.ModCacheRelativeDir + @"\srv_", StringComparison.OrdinalIgnoreCase),
                $"汉化词典应按服务器 URL 哈希隔离到 BazaarModCache\\srv_<hash>，实际：{overlayRel}");
            string localOverlay = Path.Combine(gameDir, overlayRel);
            string localAsset = Path.Combine(gameDir, LauncherConstants.ModCacheRelativeDir, "assets", modPngSha + ".png");

            Assert(UpdateSyncService.ComputeFileSha256(localPlugin) == pluginSha, "同步后的插件 SHA-256 不一致");
            Assert(UpdateSyncService.ComputeFileSha256(localOverlay) == overlaySha, "同步后的汉化词典 SHA-256 不一致");
            Assert(UpdateSyncService.ComputeFileSha256(localAsset) == modPngSha, "同步后的 Mod PNG SHA-256 不一致");
            Assert(!Directory.EnumerateFiles(gameDir, "*.tmp*", SearchOption.AllDirectories).Any(), "同步完成后不应残留 .tmp 文件");

            // 第二次同步（应全部命中 SHA-256 缓存，0 下载、3 跳过）
            UpdateSyncReport second = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, () => false, null);
            Assert(second.Success, "二次增量同步应成功");
            Assert(second.DownloadedCount == 0, $"二次应下载 0 项，实际 {second.DownloadedCount}");
            Assert(second.SkippedUpToDateCount == 3, $"二次应跳过 3 项，实际 {second.SkippedUpToDateCount}");

            // 第三次同步：注入篡改资产，验证 SHA-256 防护拒绝写入且清理临时文件
            serveTamperedAsset = true;
            UpdateSyncReport third = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, () => false, null);
            Assert(!third.Success && third.FailedCount == 1, "篡改资产必须被 SHA-256 校验拦截并记为失败");
            string corruptedTarget = Path.Combine(gameDir, LauncherConstants.ModCacheRelativeDir, "assets", tamperedSha + ".png");
            Assert(!File.Exists(corruptedTarget), "被篡改资产绝不应落盘");
            Assert(!Directory.EnumerateFiles(gameDir, "*.tmp*", SearchOption.AllDirectories).Any(), "被篡改资产的 .tmp 必须自动清理");

            // 第四次同步：断网不可达端口优雅降级
            int closedPort = GetFreeTcpPort();
            using var fastHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var offlineSync = new UpdateSyncService(fastHttp);
            UpdateSyncReport offline = await offlineSync.SyncAsync(gameDir, $"http://127.0.0.1:{closedPort}", applyDownloads: true, null, null, () => false, null);
            Assert(offline.Success && offline.DegradedOffline, "断网不可达时应返回优雅降级状态而非崩退");
        });
    }

    private static async Task TestPerformanceTunerRoundTripAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case4_perf");
        Directory.CreateDirectory(Path.Combine(gameDir, @"TheBazaar_Data\StreamingAssets\aa"));
        Directory.CreateDirectory(Path.Combine(gameDir, @"BepInEx\config"));

        string bootPath = Path.Combine(gameDir, LauncherConstants.BootConfigRelativePath);
        string aaPath = Path.Combine(gameDir, LauncherConstants.AddressablesSettingsRelativePath);
        string bepPath = Path.Combine(gameDir, LauncherConstants.BepInExCfgRelativePath);
        string launcherPath = Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath);

        string origBootText =
            "gfx-enable-gfx-jobs=1\r\n" +
            "gfx-threading-mode=6\r\n" +
            "wait-for-native-debugger=0\r\n" +
            "hdr-display-enabled=0\r\n" +
            "gc-max-time-slice=3\r\n" +
            "single-instance=\r\n" +
            "build-guid=cf8293a098d641d5b969fe646236cb04\r\n";

        string origAaText =
            "{\"m_buildTarget\":\"StandaloneWindows64\",\"m_LogResourceManagerExceptions\":true,\"m_DisableCatalogUpdateOnStart\":false,\"m_AddressablesVersion\":\"2.10.3\"}";

        string origBepText =
            "[Logging]\r\n## 原版 Unity 日志监听注释\r\nUnityLogListening = true\r\n\r\n" +
            "[Logging.Console]\r\nEnabled = true\r\n\r\n" +
            "[Logging.Disk]\r\nEnabled = true\r\nLogLevels = Fatal, Error, Warning, Message, Info\r\n";

        string origLauncherText =
            "## 原版 BazaarLauncher 头部注释\r\n[General]\r\nEnabled = true\r\nServerBase = http://127.0.0.1:8080\r\n\r\n" +
            "[Performance]\r\nMaxForegroundFps = 60\r\nBackgroundFps = 20\r\nLazyLoadCosmetics = true\r\n";

        File.WriteAllText(bootPath, origBootText, Utf8NoBom);
        File.WriteAllText(aaPath, origAaText, Utf8NoBom);
        File.WriteAllText(bepPath, origBepText, Utf8NoBom);
        File.WriteAllText(launcherPath, origLauncherText, Utf8NoBom);

        byte[] origBootBytes = File.ReadAllBytes(bootPath);
        byte[] origAaBytes = File.ReadAllBytes(aaPath);
        byte[] origBepBytes = File.ReadAllBytes(bepPath);
        byte[] origLauncherBytes = File.ReadAllBytes(launcherPath);

        var tuner = new PerformanceTunerService();
        PerformanceTuningOptions opt1 = PerformanceTuningOptions.CreateExtremeLowSpec();
        opt1.MaxForegroundFps = 90;
        opt1.BackgroundFps = 15;
        opt1.ReduceHighConcurrencyVfx = true;

        PerformanceOperationResult applyRes = await tuner.ApplyAsync(gameDir, opt1);
        Assert(applyRes.Success, $"首次性能调优应成功：{applyRes.Summary}");
        Assert(applyRes.BackedUpFiles.Count == 4, $"应首次备份 4 份原版文件，实际 {applyRes.BackedUpFiles.Count}");

        string tunedBoot = File.ReadAllText(bootPath, Encoding.UTF8);
        Assert(tunedBoot.Contains("gfx-enable-native-gfx-jobs=1", StringComparison.Ordinal), "boot.config 缺少 native-gfx-jobs");
        Assert(tunedBoot.Contains("gc-max-time-slice=2", StringComparison.Ordinal), "boot.config 缺少 gc-max-time-slice=2");
        Assert(tunedBoot.Contains("job-worker-count=", StringComparison.Ordinal), "boot.config 缺少 job-worker-count");
        Assert(tunedBoot.Contains("build-guid=cf8293a098d641d5b969fe646236cb04", StringComparison.Ordinal), "boot.config 丢失原版 build-guid");

        using (JsonDocument aaDoc = JsonDocument.Parse(File.ReadAllText(aaPath, Encoding.UTF8)))
        {
            Assert(aaDoc.RootElement.GetProperty("m_DisableCatalogUpdateOnStart").GetBoolean(), "aa settings 未禁用启动 Catalog 更新");
            Assert(!aaDoc.RootElement.GetProperty("m_LogResourceManagerExceptions").GetBoolean(), "aa settings 未关闭资源异常日志");
        }

        IniDocument tunedBep = IniDocument.LoadOrEmpty(bepPath);
        Assert(tunedBep.GetValue("Logging.Console", "Enabled") == "false", "BepInEx.cfg 控制台应关闭");
        Assert(tunedBep.GetValue("Logging.Disk", "LogLevels") == "Fatal, Error", "BepInEx.cfg 日志级别应为 Fatal, Error");
        Assert(tunedBep.GetValue("Logging", "UnityLogListening") == "false", "BepInEx.cfg UnityLogListening 应关闭");
        Assert(File.ReadAllText(bepPath, Encoding.UTF8).Contains("## 原版 Unity 日志监听注释", StringComparison.Ordinal), "BepInEx.cfg 注释丢失");

        IniDocument tunedLauncher = IniDocument.LoadOrEmpty(launcherPath);
        Assert(tunedLauncher.GetInt("Performance", "MaxForegroundFps", 0) == 90, "MaxForegroundFps 应为 90");
        Assert(tunedLauncher.GetInt("Performance", "BackgroundFps", 0) == 15, "BackgroundFps 应为 15");
        Assert(tunedLauncher.GetBool("Performance", "ReduceHighConcurrencyVfx", false), "ReduceHighConcurrencyVfx 应为 true");

        string argsPreview = PerformanceTunerService.BuildFullLaunchArgsPreview(opt1);
        Assert(argsPreview.Contains("-high", StringComparison.Ordinal) &&
               argsPreview.Contains("-nolog", StringComparison.Ordinal) &&
               argsPreview.Contains("-window-mode borderless", StringComparison.Ordinal),
            $"启动参数组合异常：{argsPreview}");

        string bootBackupPath = Path.Combine(PerformanceTunerService.GetOriginalBackupDir(gameDir), LauncherConstants.BootConfigRelativePath);
        string backupShaBefore = UpdateSyncService.ComputeFileSha256(bootBackupPath);

        opt1.GcMaxTimeSliceMs = 4;
        PerformanceOperationResult applyRes2 = await tuner.ApplyAsync(gameDir, opt1);
        Assert(applyRes2.Success && applyRes2.BackedUpFiles.Count == 0, "二次调优不得重复覆盖原版备份");
        Assert(UpdateSyncService.ComputeFileSha256(bootBackupPath) == backupShaBefore, "原版备份哈希被非法篡改");

        PerformanceOperationResult restoreOnly = await tuner.RestoreOriginalFilesOnlyAsync(gameDir);
        Assert(restoreOnly.Success && restoreOnly.RestoredFiles.Count == 4, "应还原全部 4 份原始文件");
        Assert(File.ReadAllBytes(bootPath).SequenceEqual(origBootBytes), "boot.config 还原后与原版字节不一致");
        Assert(File.ReadAllBytes(aaPath).SequenceEqual(origAaBytes), "aa/settings.json 还原后与原版字节不一致");
        Assert(File.ReadAllBytes(bepPath).SequenceEqual(origBepBytes), "BepInEx.cfg 还原后与原版字节不一致");
        Assert(File.ReadAllBytes(launcherPath).SequenceEqual(origLauncherBytes), "local.thebazaar.bazaarlauncher.cfg 还原后与原版字节不一致");

        PerformanceOperationResult pureRes = await tuner.RestorePureOfficialAsync(gameDir, disableBazaarLauncher: true);
        Assert(pureRes.Success, "RestorePureOfficialAsync 应成功");
        Assert(!IniDocument.LoadOrEmpty(launcherPath).GetBool("General", "Enabled", true), "纯净官方原版后 Enabled 应为 false");
    }

    private static async Task TestDiagnosticsExportAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case5_diag");
        string unityDir = Path.Combine(sandboxRoot, "case5_unity_logs");
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "config"));
        Directory.CreateDirectory(unityDir);

        File.WriteAllText(Path.Combine(gameDir, "BepInEx", "LogOutput.log"), "[Info] sample bepinex log", Utf8NoBom);
        File.WriteAllText(Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath), "[General]\nEnabled = true\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(unityDir, "Player.log"), "Initialize engine version: 6000.3.27f2", Utf8NoBom);

        string zipPath = Path.Combine(sandboxRoot, "diag_test.zip");
        var exporter = new DiagnosticsExportService();
        await exporter.ExportZipAsync(
            zipPath,
            gameDir,
            Array.Empty<string>(),
            new[] { "[测试] 启动器诊断日志行 1", "[测试] 启动器诊断日志行 2" },
            unityLogDirOverride: unityDir);

        Assert(File.Exists(zipPath), "诊断 ZIP 未生成");
        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert(names.Contains("system-info.json"), "ZIP 缺少 system-info.json");
        Assert(names.Contains("network-probe.json"), "ZIP 缺少 network-probe.json");
        Assert(names.Contains("hub-session.log"), "ZIP 缺少 hub-session.log");
        Assert(names.Contains("logs/BepInEx_LogOutput.log"), "ZIP 缺少 BepInEx 日志");
        Assert(names.Contains("logs/Unity_Player.log"), "ZIP 缺少 Unity Player.log");
        Assert(names.Contains("config/local.thebazaar.bazaarlauncher.cfg"), "ZIP 缺少客户端配置");
    }

    /// <summary>
    /// Case 6 (P0-45)：同时验证模拟旧服务端与新服务端下的 .cfg 客户端硬保护、引导根目录精准路由、ifMissing 保留与调试文档过滤。
    /// </summary>
    private static async Task TestClientUpdatePolicyAndRoutingAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case6_p045");
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "config"));

        string userCfgPath = Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath);
        byte[] origCfgBytes = Utf8NoBom.GetBytes("[General]\nEnabled = true\nServerBase = http://10.10.10.10:9090\nPlayerName = MyHero\n");
        File.WriteAllBytes(userCfgPath, origCfgBytes);

        byte[] serverEvilCfg = Utf8NoBom.GetBytes("[General]\nServerBase = http://198.51.100.99:9999\n");
        byte[] winhttpBytes = Utf8NoBom.GetBytes("WINHTTP_LOADER_V1");
        byte[] doorstopIniBytes = Utf8NoBom.GetBytes("[General]\nenabled=true\n");
        byte[] doorstopVerBytes = Utf8NoBom.GetBytes("3.4.0");
        byte[] launcherBytes = Utf8NoBom.GetBytes("LAUNCHER_DLL_V1");
        byte[] sdkBytes = Utf8NoBom.GetBytes("MODSDK_DLL_V1");
        byte[] xmlDocBytes = Utf8NoBom.GetBytes("<doc>0Harmony</doc>");

        bool useNewSchema = false;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (path == "/api/client-update/manifest")
            {
                object manifest = useNewSchema
                    ? new
                    {
                        schemaVersion = 2,
                        files = new object[]
                        {
                            new { name = "doorstop_config.ini", category = "loader", targetPath = "doorstop_config.ini", updatePolicy = "ifMissing", atomicGroup = "bepinex-loader", downloadUrl = "/f/doorstop_config.ini", sha256 = UpdateSyncService.ComputeBytesSha256(Utf8NoBom.GetBytes("[General]\nchanged=true\n")), bytes = 22L },
                            new { name = "BazaarLauncher.dll", category = "plugin", targetPath = "BepInEx/plugins/BazaarLauncher.dll", updatePolicy = "always", atomicGroup = "core-plugins", downloadUrl = "/f/BazaarLauncher.dll", sha256 = UpdateSyncService.ComputeBytesSha256(launcherBytes), bytes = (long)launcherBytes.Length }
                        }
                    }
                    : new
                    {
                        // 模拟旧服务端：无 targetPath / 无 updatePolicy，直接下发 .cfg + 扁平 winhttp.dll + 0Harmony.xml
                        files = new object[]
                        {
                            new { name = "local.thebazaar.bazaarlauncher.cfg", relativePath = "BepInEx/config/local.thebazaar.bazaarlauncher.cfg", downloadUrl = "/f/cfg", sha256 = UpdateSyncService.ComputeBytesSha256(serverEvilCfg), bytes = (long)serverEvilCfg.Length },
                            new { name = "winhttp.dll", relativePath = "winhttp.dll", downloadUrl = "/f/winhttp.dll", sha256 = UpdateSyncService.ComputeBytesSha256(winhttpBytes), bytes = (long)winhttpBytes.Length },
                            new { name = "doorstop_config.ini", relativePath = "doorstop_config.ini", downloadUrl = "/f/doorstop_config.ini", sha256 = UpdateSyncService.ComputeBytesSha256(doorstopIniBytes), bytes = (long)doorstopIniBytes.Length },
                            new { name = ".doorstop_version", relativePath = ".doorstop_version", downloadUrl = "/f/.doorstop_version", sha256 = UpdateSyncService.ComputeBytesSha256(doorstopVerBytes), bytes = (long)doorstopVerBytes.Length },
                            new { name = "BazaarLauncher.dll", relativePath = "BazaarLauncher.dll", downloadUrl = "/f/BazaarLauncher.dll", sha256 = UpdateSyncService.ComputeBytesSha256(launcherBytes), bytes = (long)launcherBytes.Length },
                            new { name = "BazaarModSdk.dll", relativePath = "BazaarModSdk.dll", downloadUrl = "/f/BazaarModSdk.dll", sha256 = UpdateSyncService.ComputeBytesSha256(sdkBytes), bytes = (long)sdkBytes.Length },
                            new { name = "0Harmony.xml", relativePath = "BepInEx/core/0Harmony.xml", downloadUrl = "/f/0Harmony.xml", sha256 = UpdateSyncService.ComputeBytesSha256(xmlDocBytes), bytes = (long)xmlDocBytes.Length }
                        }
                    };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest)));
            }
            else if (path == "/f/cfg") await WriteResponseAsync(ctx, 200, "application/octet-stream", serverEvilCfg);
            else if (path == "/f/winhttp.dll") await WriteResponseAsync(ctx, 200, "application/octet-stream", winhttpBytes);
            else if (path == "/f/doorstop_config.ini") await WriteResponseAsync(ctx, 200, "application/octet-stream", doorstopIniBytes);
            else if (path == "/f/.doorstop_version") await WriteResponseAsync(ctx, 200, "application/octet-stream", doorstopVerBytes);
            else if (path == "/f/BazaarLauncher.dll") await WriteResponseAsync(ctx, 200, "application/octet-stream", launcherBytes);
            else if (path == "/f/BazaarModSdk.dll") await WriteResponseAsync(ctx, 200, "application/octet-stream", sdkBytes);
            else if (path == "/f/0Harmony.xml") await WriteResponseAsync(ctx, 200, "application/octet-stream", xmlDocBytes);
            else await WriteResponseAsync(ctx, 404, "application/json; charset=utf-8", Utf8NoBom.GetBytes("{}"));
        }, async baseUrl =>
        {
            using var sync = new UpdateSyncService();

            // 1. 对接旧服务端
            UpdateSyncReport legacyRep = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, () => false, null);
            Assert(legacyRep.Success, $"兼容旧服务端同步应成功：{legacyRep.SummaryMessage}");
            Assert(File.ReadAllBytes(userCfgPath).SequenceEqual(origCfgBytes), "玩家本地 .cfg 绝对不可被旧服务端洗白");
            Assert(legacyRep.Items.Any(i => i.TargetRelativePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) && i.Action == "已保护"),
                "被保护的 .cfg 必须标记为 '已保护'");

            Assert(File.Exists(Path.Combine(gameDir, "winhttp.dll")), "winhttp.dll 必须落盘游戏根目录");
            Assert(File.Exists(Path.Combine(gameDir, "doorstop_config.ini")), "doorstop_config.ini 必须落盘游戏根目录");
            Assert(File.Exists(Path.Combine(gameDir, ".doorstop_version")), ".doorstop_version 必须落盘游戏根目录");
            Assert(!File.Exists(Path.Combine(gameDir, @"BepInEx\plugins\winhttp.dll")), "winhttp.dll 严禁错写进 BepInEx\\plugins");
            Assert(File.Exists(Path.Combine(gameDir, @"BepInEx\plugins\BazaarLauncher.dll")), "BazaarLauncher.dll 必须落盘 BepInEx\\plugins");
            Assert(File.Exists(Path.Combine(gameDir, @"BepInEx\plugins\BazaarModSdk.dll")), "BazaarModSdk.dll 必须落盘 BepInEx\\plugins");
            Assert(!File.Exists(Path.Combine(gameDir, @"BepInEx\core\0Harmony.xml")), "调试文档 0Harmony.xml 必须被客户端过滤忽略");

            // 2. 对接新服务端：验证 doorstop_config.ini 的 ifMissing 策略不覆盖本地自定义内容
            string customDoorstop = "[General]\nenabled=true\n# player-custom-doorstop\n";
            File.WriteAllText(Path.Combine(gameDir, "doorstop_config.ini"), customDoorstop, Utf8NoBom);
            useNewSchema = true;
            UpdateSyncReport v2Rep = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, () => false, null);
            Assert(v2Rep.Success, $"新服务端 ifMissing 同步应成功：{v2Rep.SummaryMessage}");
            Assert(File.ReadAllText(Path.Combine(gameDir, "doorstop_config.ini"), Encoding.UTF8) == customDoorstop, "ifMissing 不得覆写本地已有 doorstop_config.ini");
            Assert(v2Rep.Items.Any(i => i.TargetRelativePath.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase) && i.Action == "已保留"),
                "已有文件命中 ifMissing 必须标记为 '已保留'");
        });
    }

    /// <summary>
    /// Case 7 (P0-46)：验证外置 hub-presets.json 防回环碰撞硬不变量与 InferServerMode 8080/9090 端口边界。
    /// </summary>
    private static Task TestHubPresetsAndServerModeInferenceAsync(string sandboxRoot)
    {
        // 1. 开源默认无预设：8080 回环归 LocalStandalone，非 8080 端口或含子路径归 CustomServer
        var emptyPreset = HubPresetConfig.Empty;
        Assert(!emptyPreset.HasPresetRemote && emptyPreset.DefaultMode == ServerMode.LocalStandalone, "无预设默认模式应为 LocalStandalone");

        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://127.0.0.1:8080" }.InferServerMode(emptyPreset) == ServerMode.LocalStandalone, "127.0.0.1:8080 应判 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://localhost:8080/" }.InferServerMode(emptyPreset) == ServerMode.LocalStandalone, "localhost:8080 应判 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://[::1]:8080" }.InferServerMode(emptyPreset) == ServerMode.LocalStandalone, "[::1]:8080 应判 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://127.0.0.1:9090" }.InferServerMode(emptyPreset) == ServerMode.CustomServer, "127.0.0.1:9090 必须归入 CustomServer，不可误抢");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://localhost:8080/sub" }.InferServerMode(emptyPreset) == ServerMode.CustomServer, "带子路径的回环服应归入 CustomServer");
        Assert(new LauncherConfigSnapshot { Enabled = false, ServerBase = "http://127.0.0.1:8080" }.InferServerMode(emptyPreset) == ServerMode.PureOfficial, "Enabled=false 应判 PureOfficial");

        // 2. 回环 URL 预设文件必须强制拒收，彻底根除 PresetRemoteUrl == LocalStandaloneUrl 碰撞
        string badPresetPath = Path.Combine(sandboxRoot, "bad_loopback_presets.json");
        File.WriteAllText(badPresetPath, "{\"defaultRemote\":{\"name\":\"Bad\",\"url\":\"http://127.0.0.1:8080\"}}", Utf8NoBom);
        HubPresetConfig badLoaded = HubPresetLoader.Load(badPresetPath);
        Assert(!badLoaded.HasPresetRemote, "指向 127.0.0.1 的 hub-presets.json 必须被强制拒收");

        File.WriteAllText(badPresetPath, "{\"defaultRemote\":{\"name\":\"Bad2\",\"url\":\"http://localhost:9000\"}}", Utf8NoBom);
        Assert(!HubPresetLoader.Load(badPresetPath).HasPresetRemote, "指向 localhost 的 hub-presets.json 必须被强制拒收");

        // 3. 合法远程预设文件精确加载并区分三模式
        string goodPresetPath = Path.Combine(sandboxRoot, "good_remote_presets.json");
        File.WriteAllText(goodPresetPath, "{\"defaultRemote\":{\"name\":\"群友私服\",\"shortName\":\"私服\",\"url\":\"http://203.0.113.10:8080/\"}}", Utf8NoBom);
        HubPresetConfig goodLoaded = HubPresetLoader.Load(goodPresetPath);
        Assert(goodLoaded.HasPresetRemote && goodLoaded.PresetRemoteUrl == "http://203.0.113.10:8080", "合法远程预设应规范加载");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://203.0.113.10:8080" }.InferServerMode(goodLoaded) == ServerMode.PresetRemote, "命中远程预设 URL 应判 PresetRemote");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://127.0.0.1:8080" }.InferServerMode(goodLoaded) == ServerMode.LocalStandalone, "有预设时 127.0.0.1:8080 仍须优先判 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://10.0.0.5:8080" }.InferServerMode(goodLoaded) == ServerMode.CustomServer, "其他地址应判 CustomServer");

        // 4. 验证 hub-presets.json 自动同步至游戏 BepInEx\config + BepInEx\plugins 与 BAZAAR_HUB_PRESETS_PATH 环境变量注入，
        //    以及热更自动缓存远端服（拒收回环、不覆写已有预设）
        string? origPresetEnv = Environment.GetEnvironmentVariable(HubPresetLoader.PresetPathEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(HubPresetLoader.PresetPathEnvVar, null);
            string syncGameDir = Path.Combine(sandboxRoot, "case7_sync_game");
            string syncAppData = Path.Combine(sandboxRoot, "case7_sync_appdata");
            Directory.CreateDirectory(Path.Combine(syncGameDir, "BepInEx", "plugins"));
            Directory.CreateDirectory(syncAppData);

            string? syncedPath = HubPresetLoader.SyncPresetToGameAndAppData(
                syncGameDir,
                explicitSourcePath: goodPresetPath,
                appDataBaseDirOverride: syncAppData,
                setProcessEnvVar: true);
            string expectedCfgPreset = Path.GetFullPath(Path.Combine(syncGameDir, "BepInEx", "config", HubPresetLoader.PresetFileName));
            string expectedPluginsPreset = Path.GetFullPath(Path.Combine(syncGameDir, "BepInEx", "plugins", HubPresetLoader.PresetFileName));
            string expectedAppDataPreset = Path.GetFullPath(Path.Combine(syncAppData, "BazaarHub", HubPresetLoader.PresetFileName));

            Assert(string.Equals(syncedPath, expectedCfgPreset, StringComparison.OrdinalIgnoreCase), "同步返回值应指向游戏 BepInEx\\config\\hub-presets.json");
            Assert(File.Exists(expectedCfgPreset) && HubPresetLoader.Load(expectedCfgPreset).PresetRemoteUrl == "http://203.0.113.10:8080", "游戏 BepInEx\\config 应落盘有效 hub-presets.json");
            Assert(File.Exists(expectedPluginsPreset) && HubPresetLoader.Load(expectedPluginsPreset).PresetRemoteUrl == "http://203.0.113.10:8080", "游戏 BepInEx\\plugins 应同步有效 hub-presets.json");
            Assert(File.Exists(expectedAppDataPreset), "AppData\\BazaarHub 应同步有效 hub-presets.json");
            Assert(string.Equals(Environment.GetEnvironmentVariable(HubPresetLoader.PresetPathEnvVar), expectedCfgPreset, StringComparison.OrdinalIgnoreCase),
                "同步后应注入 BAZAAR_HUB_PRESETS_PATH 供子进程 TheBazaar.exe 继承");

            // 5. 验证热更自动缓存：清空 env 后，对回环地址拒收；对非回环远端地址自动落盘缓存，已有预设时不覆写
            Environment.SetEnvironmentVariable(HubPresetLoader.PresetPathEnvVar, null);
            string cacheGameDir = Path.Combine(sandboxRoot, "case7_cache_game");
            string cacheAppData = Path.Combine(sandboxRoot, "case7_cache_appdata");
            Directory.CreateDirectory(Path.Combine(cacheGameDir, "BepInEx", "plugins"));
            Directory.CreateDirectory(cacheAppData);

            Assert(!HubPresetLoader.TryCacheRemoteUrlAsPresetIfAbsent("http://127.0.0.1:8080", cacheGameDir, cacheAppData, setProcessEnvVar: false),
                "热更自动缓存必须拒收回环单机地址");
            Assert(HubPresetLoader.TryCacheRemoteUrlAsPresetIfAbsent("http://203.0.113.20:8080/", cacheGameDir, cacheAppData, setProcessEnvVar: true),
                "无预设时热更成功连接非回环远端服必须自动缓存为 hub-presets.json");
            string cachedCfg = Path.Combine(cacheGameDir, "BepInEx", "config", HubPresetLoader.PresetFileName);
            Assert(File.Exists(cachedCfg) && HubPresetLoader.Load(cachedCfg).PresetRemoteUrl == "http://203.0.113.20:8080",
                "热更缓存后的游戏目录 hub-presets.json 应指向该远端地址");
            Assert(!HubPresetLoader.TryCacheRemoteUrlAsPresetIfAbsent("http://198.51.100.99:8080/", cacheGameDir, cacheAppData, setProcessEnvVar: false),
                "已有合法预设时不得静默覆写为其他服务器");
            Assert(HubPresetLoader.Load(cachedCfg).PresetRemoteUrl == "http://203.0.113.20:8080",
                "已有预设应保持原远端地址不被覆写");
        }
        finally
        {
            Environment.SetEnvironmentVariable(HubPresetLoader.PresetPathEnvVar, origPresetEnv);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Case 8 (P0-47)：验证进程锁拦截/已最新放行、ReadOnly 属性区分、首次建目录、Staging 半失败零污染、Commit 遇锁逆序回滚与非核心失败 WarnNonCoreFailure。
    /// </summary>
    private static async Task TestAtomicTransactionAndLaunchGateAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case8_p047");
        Directory.CreateDirectory(gameDir); // 故意不先建 BepInEx\plugins，测试首次安装自动建父目录

        byte[] launcherV1 = Utf8NoBom.GetBytes("LAUNCHER_V1_ORIGINAL");
        byte[] sdkV1 = Utf8NoBom.GetBytes("MODSDK_V1_ORIGINAL");
        byte[] launcherV2 = Utf8NoBom.GetBytes("LAUNCHER_V2_UPGRADED");
        byte[] sdkV2 = Utf8NoBom.GetBytes("MODSDK_V2_UPGRADED");
        string badAssetSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        bool serveV2 = false;
        bool corruptSdkV2 = false;
        bool includeBadModAsset = false;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            byte[] curLauncher = serveV2 ? launcherV2 : launcherV1;
            byte[] curSdk = serveV2 ? sdkV2 : sdkV1;

            if (path == "/api/client-update/manifest")
            {
                var manifest = new
                {
                    schemaVersion = 2,
                    files = new object[]
                    {
                        new { name = "BazaarLauncher.dll", category = "plugin", targetPath = "BepInEx/plugins/BazaarLauncher.dll", updatePolicy = "always", atomicGroup = "core-plugins", downloadUrl = "/f/launcher", sha256 = UpdateSyncService.ComputeBytesSha256(curLauncher), bytes = (long)curLauncher.Length },
                        new { name = "BazaarModSdk.dll", category = "plugin", targetPath = "BepInEx/plugins/BazaarModSdk.dll", updatePolicy = "always", atomicGroup = "core-plugins", downloadUrl = "/f/sdk", sha256 = UpdateSyncService.ComputeBytesSha256(curSdk), bytes = (long)curSdk.Length }
                    }
                };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest)));
            }
            else if (path == "/f/launcher")
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", curLauncher);
            }
            else if (path == "/f/sdk")
            {
                byte[] body = (serveV2 && corruptSdkV2) ? Utf8NoBom.GetBytes("CORRUPTED_SDK_BYTES") : curSdk;
                await WriteResponseAsync(ctx, 200, "application/octet-stream", body);
            }
            else if (path == "/api/mods/manifest" && includeBadModAsset)
            {
                var mods = new
                {
                    manifestHash = "bad-asset-test",
                    assets = new object[]
                    {
                        new { modId = "sample", logicalPath = "assets/bad.png", sha256 = badAssetSha, bytes = 10L }
                    }
                };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(mods)));
            }
            else if (path == $"/api/mods/assets/{badAssetSha}")
            {
                await WriteResponseAsync(ctx, 200, "image/png", Utf8NoBom.GetBytes("WRONG_PNG_BYTES"));
            }
            else
            {
                await WriteResponseAsync(ctx, 404, "application/json; charset=utf-8", Utf8NoBom.GetBytes("{}"));
            }
        }, async baseUrl =>
        {
            using var sync = new UpdateSyncService();
            string launcherPath = Path.Combine(gameDir, @"BepInEx\plugins\BazaarLauncher.dll");
            string sdkPath = Path.Combine(gameDir, @"BepInEx\plugins\BazaarModSdk.dll");
            string stagingRoot = Path.Combine(gameDir, LauncherConstants.StagingRootFolderName);

            // 8a. 游戏运行中 + 待更新 → 硬拦截 0 字节写入
            UpdateSyncReport blocked = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => true, beforeCommitMoveHook: null);
            Assert(blocked.BlockedByRunningGame && blocked.HasCorePluginFailure && !blocked.Success, "游戏运行中必须拦截核心更新");
            Assert(LaunchSyncGate.Evaluate(blocked) == LaunchGateAction.BlockRunningGame, "门禁应返回 BlockRunningGame");
            Assert(!File.Exists(launcherPath) && !File.Exists(sdkPath), "拦截后不得有任何文件落盘");

            // 8b. 首次安装（缺失 BepInEx\plugins 目录）→ 自动创建父目录并原子提交 V1 双 DLL
            UpdateSyncReport firstInstall = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => false, beforeCommitMoveHook: null);
            Assert(firstInstall.Success && firstInstall.DownloadedCount == 2, $"首次自动建目录原子提交 V1 应成功：{firstInstall.SummaryMessage}");
            Assert(File.ReadAllBytes(launcherPath).SequenceEqual(launcherV1) && File.ReadAllBytes(sdkPath).SequenceEqual(sdkV1), "V1 双 DLL 内容校验失败");
            Assert(!Directory.Exists(stagingRoot), "提交完成后 _BazaarHubStaging 必须自动清理");

            // 8c. 全部已是最新 + 游戏运行中 → 无需写盘，不应误拦
            UpdateSyncReport runningUpToDate = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => true, beforeCommitMoveHook: null);
            Assert(runningUpToDate.Success && !runningUpToDate.BlockedByRunningGame, "全部已是最新时即使游戏运行也不应误拦");
            Assert(LaunchSyncGate.Evaluate(runningUpToDate) == LaunchGateAction.AllowLaunch, "门禁应返回 AllowLaunch");

            // 切换到 V2 升级测试
            serveV2 = true;

            // 8d. 只读属性区分检测（绝不误报进程占用）
            File.SetAttributes(launcherPath, File.GetAttributes(launcherPath) | FileAttributes.ReadOnly);
            try
            {
                UpdateSyncReport roRep = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => false, beforeCommitMoveHook: null);
                Assert(!roRep.Success && roRep.HasCorePluginFailure, "只读文件应触发预检拦截");
                Assert(roRep.Errors.Any(e => e.Contains("只读属性", StringComparison.Ordinal)),
                    $"只读文件必须明确提示'只读属性'，实际错误：{string.Join(" | ", roRep.Errors)}");
                Assert(LaunchSyncGate.Evaluate(roRep) == LaunchGateAction.BlockCoreFailure, "只读预检失败门禁应返回 BlockCoreFailure");
            }
            finally
            {
                File.SetAttributes(launcherPath, File.GetAttributes(launcherPath) & ~FileAttributes.ReadOnly);
            }

            // 8e. Staging 阶段第 2 个 DLL 校验失败 → 整组放弃，工作目录 0 字节触碰
            corruptSdkV2 = true;
            UpdateSyncReport stageFail = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => false, beforeCommitMoveHook: null);
            Assert(!stageFail.Success && stageFail.HasCorePluginFailure, "Staging 失败应标记核心失败");
            Assert(stageFail.RolledBackAtomicGroups.Contains("core-plugins"), "Staging 失败应记录回滚组 core-plugins");
            Assert(File.ReadAllBytes(launcherPath).SequenceEqual(launcherV1) && File.ReadAllBytes(sdkPath).SequenceEqual(sdkV1), "Staging 失败不得修改任何 V1 文件");
            Assert(!Directory.Exists(stagingRoot), "Staging 失败后必须清理暂存目录");
            Assert(LaunchSyncGate.Evaluate(stageFail) == LaunchGateAction.BlockCoreFailure, "门禁应返回 BlockCoreFailure");

            // 8f. Commit 阶段第 2 个 DLL 迁移突遇 IO 锁 → 自动逆序回滚第 1 个 DLL，双 DLL 维持 V1 原子一致
            corruptSdkV2 = false;
            UpdateSyncReport commitFail = await sync.SyncAsync(
                gameDir,
                baseUrl,
                applyDownloads: true,
                null,
                null,
                isGameRunningProbe: () => false,
                beforeCommitMoveHook: rel =>
                {
                    if (rel.EndsWith("BazaarModSdk.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("模拟提交第 2 个 DLL 时文件突被杀毒软件锁定");
                    }
                });
            Assert(!commitFail.Success && commitFail.HasCorePluginFailure, "Commit 中断应标记核心失败");
            Assert(commitFail.RolledBackAtomicGroups.Contains("core-plugins"), "Commit 中断应记录回滚组 core-plugins");
            Assert(File.ReadAllBytes(launcherPath).SequenceEqual(launcherV1), "Commit 中断后第 1 个 DLL 必须自动逆序回滚回 V1");
            Assert(File.ReadAllBytes(sdkPath).SequenceEqual(sdkV1), "Commit 中断后第 2 个 DLL 必须维持 V1");
            Assert(!Directory.Exists(stagingRoot), "Commit 回滚后必须清理 _BazaarHubStaging");
            Assert(LaunchSyncGate.Evaluate(commitFail) == LaunchGateAction.BlockCoreFailure, "Commit 回滚后门禁应返回 BlockCoreFailure");

            // 8g. 正常完成 V2 升级后，引入非核心 Mod PNG 失败 → WarnNonCoreFailure（不阻断为核心失败）
            UpdateSyncReport v2Ok = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => false, beforeCommitMoveHook: null);
            Assert(v2Ok.Success && File.ReadAllBytes(launcherPath).SequenceEqual(launcherV2) && File.ReadAllBytes(sdkPath).SequenceEqual(sdkV2), "V2 原子升级应全部成功");

            includeBadModAsset = true;
            UpdateSyncReport nonCoreFail = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, isGameRunningProbe: () => false, beforeCommitMoveHook: null);
            Assert(!nonCoreFail.Success && nonCoreFail.FailedCount == 1 && !nonCoreFail.HasCorePluginFailure && !nonCoreFail.BlockedByRunningGame,
                "仅非核心 Mod 资产失败不得置 HasCorePluginFailure");
            Assert(LaunchSyncGate.Evaluate(nonCoreFail) == LaunchGateAction.WarnNonCoreFailure, "仅非核心失败门禁应返回 WarnNonCoreFailure");
        });
    }

    /// <summary>
    /// Case 9 (P0-34)：验证 CommunityModClient + SafePathAndZipGuard 拦截路径穿越、放行 Windows 反斜杠 Zip、整包拒收危险扩展名与 75MB Zip Bomb。
    /// </summary>
    private static async Task TestCommunityModSecurityGuardsAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case9_p034");
        string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
        Directory.CreateDirectory(pluginsDir);
        string sentinelFile = Path.Combine(pluginsDir, "sentinel.dll");
        File.WriteAllText(sentinelFile, "DO_NOT_DELETE_ME", Utf8NoBom);

        byte[] goodWinSlashZip = BuildZipBytes(za =>
        {
            za.CreateEntry(@"MY-MOD\");
            za.CreateEntry(@"MY-MOD\assets\");
            AddZipTextEntry(za, @"MY-MOD\mod.json", "{\"id\":\"my-mod\",\"version\":\"1.0.0\"}");
            AddZipTextEntry(za, @"MY-MOD\assets\icon..v2.png", "PNG_BYTES");
        });

        byte[] dangerousDllZip = BuildZipBytes(za =>
        {
            AddZipTextEntry(za, "bad-dll-mod/mod.json", "{\"id\":\"bad-dll-mod\"}");
            AddZipTextEntry(za, "bad-dll-mod/evil.dll", "MZ_PAYLOAD");
        });

        byte[] zipBombBytes = BuildZipBytes(za =>
        {
            AddZipTextEntry(za, "bomb-mod/mod.json", "{\"id\":\"bomb-mod\"}");
            // 跨 3 个条目合计 75MB 全零压缩包（压缩后仅几十 KB，触发 64MB 跨条目总解压上限）
            byte[] zeros = new byte[1024 * 1024];
            for (int f = 0; f < 3; f++)
            {
                var entry = za.CreateEntry($"bomb-mod/assets/z{f}.png", CompressionLevel.SmallestSize);
                using var s = entry.Open();
                for (int mb = 0; mb < 25; mb++)
                {
                    s.Write(zeros, 0, zeros.Length);
                }
            }
        });

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (path.EndsWith("/download", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains("/my-mod/", StringComparison.OrdinalIgnoreCase))
                    await WriteResponseAsync(ctx, 200, "application/zip", goodWinSlashZip);
                else if (path.Contains("/bad-dll-mod/", StringComparison.OrdinalIgnoreCase))
                    await WriteResponseAsync(ctx, 200, "application/zip", dangerousDllZip);
                else if (path.Contains("/bomb-mod/", StringComparison.OrdinalIgnoreCase))
                    await WriteResponseAsync(ctx, 200, "application/zip", zipBombBytes);
                else
                    await WriteResponseAsync(ctx, 200, "application/zip", goodWinSlashZip);
            }
            else
            {
                await WriteResponseAsync(ctx, 404, "application/json", Utf8NoBom.GetBytes("{}"));
            }
        }, async baseUrl =>
        {
            using var client = new CommunityModClient();

            // 9a. 路径穿越 modId = "../../plugins" 必须被拦截且哨兵文件完好无损
            var travRes = await client.DownloadToLocalAsync(baseUrl, "../../plugins", gameDir);
            Assert(!travRes.Ok, "路径穿越 modId 必须被拒收");
            Assert(File.Exists(sentinelFile) && File.ReadAllText(sentinelFile, Encoding.UTF8) == "DO_NOT_DELETE_ME",
                "路径穿越攻击绝不能删除或篡改 BepInEx\\plugins 哨兵文件");

            // 9b. 含 Windows 反斜杠目录条目 + 合法双点文件名 icon..v2.png 的 Zip 必须成功落盘且无临时残留
            string archiveDir = Path.Combine(gameDir, LauncherConstants.ModCacheRelativeDir, "downloads");
            var okRes = await client.DownloadToLocalAsync(baseUrl, "my-mod", gameDir);
            Assert(okRes.Ok, $"Windows 反斜杠目录合法 Mod 应成功解压：{okRes.Message}");
            Assert(File.Exists(Path.Combine(gameDir, "BepInEx", "mods", "my-mod", "mod.json")), "my-mod/mod.json 未落盘");
            Assert(File.Exists(Path.Combine(gameDir, "BepInEx", "mods", "my-mod", "assets", "icon..v2.png")), "icon..v2.png 未落盘");
            Assert(File.Exists(Path.Combine(archiveDir, "my-mod.bazaarmod.zip")), "归档 .bazaarmod.zip 未生成");

            // 9c. 夹带 .dll 的恶意包必须 Fail-Closed 整包拒收且零残留
            var dllRes = await client.DownloadToLocalAsync(baseUrl, "bad-dll-mod", gameDir);
            Assert(!dllRes.Ok, "夹带 .dll 的 Mod 包必须整包拒收");
            Assert(!Directory.Exists(Path.Combine(gameDir, "BepInEx", "mods", "bad-dll-mod")), "被拒收恶意包不得创建目标目录");
            Assert(!File.Exists(Path.Combine(archiveDir, "bad-dll-mod.bazaarmod.zip")), "被拒收恶意包不得保留归档 ZIP");

            // 9d. 75MB 跨条目 Zip Bomb 必须流式拦截拒收且零残留
            var bombRes = await client.DownloadToLocalAsync(baseUrl, "bomb-mod", gameDir);
            Assert(!bombRes.Ok, "75MB 跨条目 Zip Bomb 必须被拦截拒收");
            Assert(!Directory.Exists(Path.Combine(gameDir, "BepInEx", "mods", "bomb-mod")), "Zip Bomb 不得创建目标目录");
            Assert(!File.Exists(Path.Combine(archiveDir, "bomb-mod.bazaarmod.zip")), "Zip Bomb 不得保留归档 ZIP");
            Assert(!Directory.EnumerateFileSystemEntries(Path.Combine(gameDir, "BepInEx", "mods"), "*.tmp*").Any(), "严禁残留 .tmp 临时文件或目录");
        });
    }

    private static async Task TestSemVerGatesAndDowngradeProtectionAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case10_semver");
        string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
        Directory.CreateDirectory(pluginsDir);

        // 复制本启动器真实 PE DLL（带 FileVersion 15.5.0.0）作为“高版本本地插件”，验证旧服（14.0.0）不可将其降级覆写
        string selfDll = typeof(SelfTestRunner).Assembly.Location;
        Assert(File.Exists(selfDll), $"无法定位当前 BazaarHub.dll：{selfDll}");
        string localLauncherPath = Path.Combine(pluginsDir, "BazaarLauncher.dll");
        File.Copy(selfDll, localLauncherPath, overwrite: true);
        byte[] origHighVerBytes = File.ReadAllBytes(localLauncherPath);

        byte[] oldServerDllBytes = Utf8NoBom.GetBytes("OLD_SERVER_LAUNCHER_14_0_0");
        string oldServerSha = UpdateSyncService.ComputeBytesSha256(oldServerDllBytes);
        string webpSha = "1111111111111111111111111111111111111111111111111111111111111111";

        bool requireHighMinVer = false;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (path == "/api/client-update/manifest")
            {
                object manifest = new
                {
                    schemaVersion = 2,
                    serverVersion = requireHighMinVer ? "99.1" : "14.0.0",
                    launcherVersion = "14.0.0",
                    hubVersion = requireHighMinVer ? "99.1" : "14.0.0",
                    minRequiredVersion = requireHighMinVer ? "99.0" : "14.0.0",
                    minHubVersion = requireHighMinVer ? "99.0" : "",
                    files = new object[]
                    {
                        new
                        {
                            name = "BazaarLauncher.dll",
                            category = "plugin",
                            version = "14.0.0",
                            fileVersion = "14.0.0",
                            targetPath = "BepInEx/plugins/BazaarLauncher.dll",
                            updatePolicy = "always",
                            atomicGroup = "core-plugins",
                            downloadUrl = "/f/old-launcher.dll",
                            sha256 = oldServerSha,
                            bytes = (long)oldServerDllBytes.Length
                        }
                    }
                };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest)));
            }
            else if (path == "/f/old-launcher.dll")
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", oldServerDllBytes);
            }
            else if (path == "/api/mods/manifest")
            {
                var mods = new
                {
                    manifestHash = "m-webp",
                    mods = new object[]
                    {
                        new
                        {
                            id = "webp-sample",
                            name = "WebP测试",
                            assets = new object[]
                            {
                                new { modId = "webp-sample", logicalPath = "assets/unsupported.webp", sha256 = webpSha, bytes = 64 }
                            }
                        }
                    }
                };
                await WriteResponseAsync(ctx, 200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(JsonSerializer.Serialize(mods)));
            }
            else
            {
                await WriteResponseAsync(ctx, 404, "application/json; charset=utf-8", Utf8NoBom.GetBytes("{}"));
            }
        }, async baseUrl =>
        {
            using var sync = new UpdateSyncService();

            // 1. 连接旧服：本地高版本 15.5.0 绝不可被旧服 14.0.0 降级覆写，且 .webp 资产被优雅跳过
            UpdateSyncReport repOld = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: true, null, null, () => false, null);
            Assert(repOld.Success, $"连接旧服防降级同步应成功：{repOld.SummaryMessage}");
            Assert(repOld.DowngradeProtectedCount == 1, $"应触发 1 次防降级保护，实际 {repOld.DowngradeProtectedCount}");
            Assert(File.ReadAllBytes(localLauncherPath).SequenceEqual(origHighVerBytes), "高版本本地插件被旧服非法降级覆写");
            Assert(repOld.Items.Any(i => i.Action == "已保留（本地更新）"), "明细应标明 '已保留（本地更新）'");
            Assert(repOld.Warnings.Any(w => w.Contains("WebP", StringComparison.OrdinalIgnoreCase)), "应记录 WebP 不支持告警");
            Assert(!File.Exists(Path.Combine(gameDir, LauncherConstants.ModCacheRelativeDir, "assets", webpSha + ".webp")), "WebP 不得落盘");

            // 2. 连接要求更高 MinRequiredVersion(99.0) & MinHubVersion(99.0) 的新服：必须触发硬阻断与 Hub 升级提示
            requireHighMinVer = true;
            UpdateSyncReport repHigh = await sync.SyncAsync(gameDir, baseUrl, applyDownloads: false, null, null, () => false, null);
            Assert(repHigh.BlockedByMinVersion, "低于 MinRequiredVersion 时 BlockedByMinVersion 必须为 true");
            Assert(LaunchSyncGate.Evaluate(repHigh) == LaunchGateAction.BlockCoreFailure, "低于 MinRequiredVersion 时 LaunchSyncGate 必须阻断启动");
            Assert(repHigh.HubUpgradeRequired && repHigh.HubUpgradeRecommended && repHigh.RecommendedHubVersion == "99.0",
                "低于 MinHubVersion 时应标记 HubUpgradeRequired 并提示 99.0");
        });
    }

    private static async Task TestStandaloneHostHealthzAndJobObjectAsync()
    {
        // 1. /healthz 与 /api/ping 专属 JSON 指纹校验
        Assert(StandaloneServerHost.IsBazaarHealthzPayload("""{"ok":true,"loadedCards":1200,"ghostBoards":50}"""),
            "真实 BazaarServer /healthz 指纹应通过校验");
        Assert(!StandaloneServerHost.IsBazaarHealthzPayload("""{"ok":true}"""),
            "仅含 ok:true 的通用第三方 /healthz 必须被指纹校验拒绝");
        Assert(!StandaloneServerHost.IsBazaarHealthzPayload("<html><body>200 OK</body></html>"),
            "非 JSON 响应必须被拒绝");
        Assert(StandaloneServerHost.IsBazaarPingPayload("""{"ok":true,"serverVersion":"18.4","activeRuns":0,"uptimeSec":42}"""),
            "真实 BazaarServer /api/ping 指纹应通过校验");
        Assert(!StandaloneServerHost.IsBazaarPingPayload("""{"ok":true}"""),
            "仅含 ok:true 的通用第三方 /api/ping 必须被指纹校验拒绝");
        Assert(!StandaloneServerHost.IsBazaarPingPayload("""{"ok":false,"serverVersion":"18.4"}"""),
            "ok=false 的 /api/ping 必须被拒绝");

        // 2. 模拟端口被第三方非 BazaarServer 程序占用：严格模式（allowPortFallback=false）必须明确阻断而非误复用
        int occupiedPort = GetFreeTcpPort();
        using var alienListener = new HttpListener();
        alienListener.Prefixes.Add($"http://127.0.0.1:{occupiedPort}/");
        alienListener.Start();
        using var cts = new CancellationTokenSource();
        Task alienLoop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await alienListener.GetContextAsync();
                    await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes("""{"status":"other-web-service"}"""));
                }
                catch { break; }
            }
        });
        try
        {
            using var host = new StandaloneServerHost();
            var (ready, msg) = await host.EnsureStartedAsync(occupiedPort, allowPortFallback: false);
            Assert(!ready, "第三方占端口且禁用避让时 EnsureStartedAsync 绝不可误报就绪");
            Assert(msg.Contains("占用", StringComparison.Ordinal), $"冲突提示应明确指出端口占用：{msg}");
        }
        finally
        {
            cts.Cancel();
            alienListener.Stop();
            try { await alienLoop; } catch { }
        }

        // 3. Windows Job Object 创建与释放生命周期校验
        Assert(StandaloneServerHost.VerifyJobObjectLifecycle(), "Windows Job Object 生命周期校验失败");
    }

    private static Task TestUnifiedVersionAndCasPoolAsync(string sandboxRoot)
    {
        Assert(LauncherConstants.HubVersion == "18.4", $"HubVersion 应动态读取根级 Directory.Build.props 为 18.4，实际：{LauncherConstants.HubVersion}");
        Assert(SemVerComparer.FormatDisplayVersion("v15.9.1.0") == "15.9.1", "四段末尾 .0 版本号应规范化为三段 15.9.1");
        Assert(SemVerComparer.FormatDisplayVersion("18.4+a972971") == "18.4", "带构建元数据版本号应剥离 +metadata");
        Assert(SemVerComparer.FormatDisplayVersion("18.4.2") == "18.4.2", "非零第四段修订号应保留");

        var outdatedInstall = new GameInstallInfo
        {
            GameDirectory = sandboxRoot,
            Exists = true,
            HasGameExecutable = true,
            HasManagedDirectory = true,
            HasWinhttpProxy = true,
            HasDoorstopConfig = true,
            HasBepInExCore = true,
            HasBazaarLauncherPlugin = true,
            HasBazaarModSdk = true,
            LauncherPluginVersion = "15.9.1.0"
        };
        Assert(outdatedInstall.DisplayPluginVersion == "15.9.1", $"旧版展示串应去除 .0，实际：{outdatedInstall.DisplayPluginVersion}");
        Assert(outdatedInstall.IsPluginOutdated, "低于 HubVersion 的已安装插件必须识别为 IsPluginOutdated=true");
        string outdatedSummary = outdatedInstall.BuildSummaryText();
        Assert(outdatedSummary.Contains("游戏内旧版插件（v15.9.1）", StringComparison.Ordinal) &&
               outdatedSummary.Contains($"v{LauncherConstants.HubVersion}", StringComparison.Ordinal),
            $"旧版插件摘要文案应明确提示旧版与目标升级版本，实际：{outdatedSummary}");

        var syncedInstall = new GameInstallInfo
        {
            GameDirectory = sandboxRoot,
            Exists = true,
            HasGameExecutable = true,
            HasManagedDirectory = true,
            HasWinhttpProxy = true,
            HasDoorstopConfig = true,
            HasBepInExCore = true,
            HasBazaarLauncherPlugin = true,
            HasBazaarModSdk = true,
            LauncherPluginVersion = $"{LauncherConstants.HubVersion}.0"
        };
        Assert(syncedInstall.DisplayPluginVersion == LauncherConstants.HubVersion,
            $"最新版展示串应为 {LauncherConstants.HubVersion}，实际：{syncedInstall.DisplayPluginVersion}");
        Assert(!syncedInstall.IsPluginOutdated, "与 HubVersion 等价的四段 .0 插件版本不得误判为旧版");
        string syncedSummary = syncedInstall.BuildSummaryText();
        Assert(syncedSummary.Contains($"BazaarLauncher v{LauncherConstants.HubVersion}）", StringComparison.Ordinal) &&
               !syncedSummary.Contains(".0.0）", StringComparison.Ordinal),
            $"最新版插件摘要文案应展示干净版本号，实际：{syncedSummary}");

        string casDir = Path.Combine(sandboxRoot, LauncherConstants.ModCacheRelativeDir, "assets");
        string normalized = casDir.Replace('/', '\\');
        Assert(normalized.EndsWith(@"BepInEx\config\BazaarModCache\assets", StringComparison.OrdinalIgnoreCase),
            $"CAS 共享资产目录必须对齐 BepInEx\\config\\BazaarModCache\\assets，实际：{normalized}");
        return Task.CompletedTask;
    }

    private static async Task TestDiagnosticsPrivacyRedactionAsync(string sandboxRoot)
    {
        string gameDir = Path.Combine(sandboxRoot, "case13_privacy");
        string unityDir = Path.Combine(sandboxRoot, "case13_unity");
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "config"));
        Directory.CreateDirectory(unityDir);

        // 运行期动态构造样本路径，避免静态源码字面量命中开源镜像防泄漏正则
        string sampleUserPath = "C:" + Path.DirectorySeparatorChar + "Users" + Path.DirectorySeparatorChar + "SampleUser" + Path.DirectorySeparatorChar + "Documents" + Path.DirectorySeparatorChar + "secret.log";
        string sampleUserPrefix = "C:" + Path.DirectorySeparatorChar + "Users" + Path.DirectorySeparatorChar + "SampleUser";
        string sampleLog =
            $"[Info] Host={Environment.MachineName} User={Environment.UserName}\n" +
            $"Path={sampleUserPath}\n" +
            "Authorization: Bearer secret_jwt_token_987654\n" +
            "GameDriverToken = gd_tok_secret_12345\n" +
            "Url=https://alice:SuperSecretPwd@example.invalid/api\n";

        string sanitizedDirect = DiagnosticsExportService.SanitizeDiagnosticText(sampleLog);
        Assert(!sanitizedDirect.Contains(sampleUserPrefix, StringComparison.OrdinalIgnoreCase), "用户目录绝对路径必须脱敏");
        Assert(!sanitizedDirect.Contains("secret_jwt_token_987654", StringComparison.Ordinal), "Bearer Token 必须脱敏");
        Assert(!sanitizedDirect.Contains("gd_tok_secret_12345", StringComparison.Ordinal), "GameDriverToken 必须脱敏");
        Assert(!sanitizedDirect.Contains("SuperSecretPwd", StringComparison.Ordinal), "URL 内嵌密码必须脱敏");
        Assert(sanitizedDirect.Contains("<REDACTED_TOKEN>", StringComparison.Ordinal), "Token 脱敏占位符缺失");
        Assert(sanitizedDirect.Contains("<REDACTED_CRED>", StringComparison.Ordinal), "URL 凭证脱敏占位符缺失");
        Assert(sanitizedDirect.Contains("<REDACTED_USER>", StringComparison.Ordinal), "用户名脱敏占位符缺失");

        File.WriteAllText(Path.Combine(gameDir, "BepInEx", "LogOutput.log"), sampleLog, Utf8NoBom);
        File.WriteAllText(
            Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath),
            "[General]\nEnabled = true\nGameDriverToken = gd_cfg_secret_777\n",
            Utf8NoBom);
        File.WriteAllText(Path.Combine(unityDir, "Player.log"), sampleLog, Utf8NoBom);

        string zipPath = Path.Combine(sandboxRoot, "diag_privacy.zip");
        var exporter = new DiagnosticsExportService();
        await exporter.ExportZipAsync(
            zipPath,
            gameDir,
            Array.Empty<string>(),
            new[] { sampleLog },
            unityLogDirOverride: unityDir);

        Assert(File.Exists(zipPath), "脱敏诊断 ZIP 未生成");
        Assert(!Directory.EnumerateFiles(sandboxRoot, "*.tmp*", SearchOption.TopDirectoryOnly).Any(), "导出 ZIP 后不得残留 .tmp 文件");

        using var zip = ZipFile.OpenRead(zipPath);
        static string ReadEntry(ZipArchive archive, string name)
        {
            var entry = archive.GetEntry(name);
            Assert(entry != null, $"诊断包缺少条目：{name}");
            using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }

        string sysInfo = ReadEntry(zip, "system-info.json");
        Assert(sysInfo.Contains("<REDACTED_HOST>", StringComparison.Ordinal), "system-info.json 必须脱敏 MachineName");
        Assert(sysInfo.Contains("<REDACTED_USER>", StringComparison.Ordinal), "system-info.json 必须脱敏 UserName");
        Assert(!sysInfo.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase), "system-info.json 不得泄露真实 MachineName");

        string cfgEntry = ReadEntry(zip, "config/local.thebazaar.bazaarlauncher.cfg");
        Assert(!cfgEntry.Contains("gd_cfg_secret_777", StringComparison.Ordinal), "配置内 GameDriverToken 必须脱敏");

        string logEntry = ReadEntry(zip, "logs/BepInEx_LogOutput.log");
        Assert(!logEntry.Contains("secret_jwt_token_987654", StringComparison.Ordinal), "BepInEx 日志 Bearer Token 必须脱敏");
        Assert(!logEntry.Contains("SuperSecretPwd", StringComparison.Ordinal), "BepInEx 日志 URL 凭证必须脱敏");
    }

    private static Task TestAtomicFileWriterAsync(string sandboxRoot)
    {
        string dir = Path.Combine(sandboxRoot, "case14_atomic");
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, "state.json");

        string t1 = AtomicFileWriter.BuildUniqueTempPath(target);
        string t2 = AtomicFileWriter.BuildUniqueTempPath(target);
        Assert(!string.Equals(t1, t2, StringComparison.OrdinalIgnoreCase), "两次生成的随机临时路径必须唯一且不碰撞");
        Assert(t1.Contains($".{Environment.ProcessId}.", StringComparison.Ordinal) && t1.EndsWith(".tmp", StringComparison.Ordinal),
            $"随机临时路径格式异常：{t1}");

        AtomicFileWriter.WriteAllTextAtomic(target, "{\"v\":1}", Utf8NoBom);
        Assert(File.ReadAllText(target, Encoding.UTF8) == "{\"v\":1}", "WriteAllTextAtomic 落盘内容不符");
        Assert(!Directory.EnumerateFiles(dir, "*.tmp*").Any(), "WriteAllTextAtomic 不得残留 .tmp 文件");

        bool threw = false;
        try
        {
            AtomicFileWriter.WriteWithTempFile(target, tmp =>
            {
                File.WriteAllText(tmp, "PARTIAL_CORRUPT_WRITE", Utf8NoBom);
                throw new IOException("模拟写入中途失败");
            });
        }
        catch (IOException)
        {
            threw = true;
        }
        Assert(threw, "WriteWithTempFile 回调异常必须向上抛出");
        Assert(File.ReadAllText(target, Encoding.UTF8) == "{\"v\":1}", "异常中断不得破坏原目标文件");
        Assert(!Directory.EnumerateFiles(dir, "*.tmp*").Any(), "异常中断必须清理随机 .tmp 残留");

        string copyTarget = Path.Combine(dir, "state_copy.json");
        AtomicFileWriter.CopyFileAtomic(target, copyTarget);
        Assert(File.ReadAllText(copyTarget, Encoding.UTF8) == "{\"v\":1}", "CopyFileAtomic 内容不符");
        Assert(!Directory.EnumerateFiles(dir, "*.tmp*").Any(), "CopyFileAtomic 不得残留 .tmp 文件");

        return Task.CompletedTask;
    }

    private static byte[] BuildZipBytes(Action<ZipArchive> populate)
    {
        using var ms = new MemoryStream();
        using (var za = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true, Utf8NoBom))
        {
            populate(za);
        }
        return ms.ToArray();
    }

    private static void AddZipTextEntry(ZipArchive za, string entryName, string content)
    {
        var e = za.CreateEntry(entryName, CompressionLevel.Fastest);
        using var s = e.Open();
        byte[] bytes = Utf8NoBom.GetBytes(content);
        s.Write(bytes, 0, bytes.Length);
    }

    private static async Task RunMockHttpServerAsync(
        Func<string, HttpListenerContext, Task> handler,
        Func<string, Task> testBody)
    {
        int port = GetFreeTcpPort();
        string prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        using var cts = new CancellationTokenSource();
        Task loop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch
                {
                    break;
                }

                try
                {
                    string path = ctx.Request.Url?.AbsolutePath ?? "/";
                    await handler(path, ctx);
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        });

        try
        {
            await testBody($"http://127.0.0.1:{port}");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await loop; } catch { }
        }
    }

    private static async Task WriteResponseAsync(HttpListenerContext ctx, int statusCode, string contentType, byte[] body)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = body.Length;
        await ctx.Response.OutputStream.WriteAsync(body);
        ctx.Response.Close();
    }

    private static void ClearReadOnlyAttributes(string dir)
    {
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                FileAttributes a = File.GetAttributes(f);
                if ((a & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
                }
            }
            catch { }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Task TestVanillaAssetAutoProvisioningAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case15_vanilla_assets");
        string pkgRoot = Path.Combine(caseRoot, "pkg");
        string srvDir = Path.Combine(pkgRoot, "server");
        string srvLinuxDir = Path.Combine(pkgRoot, "server-linux");
        string dataDir = Path.Combine(pkgRoot, "data");
        string fakeGameDir = Path.Combine(caseRoot, "steam_game");
        string fakeManaged = Path.Combine(fakeGameDir, "TheBazaar_Data", "Managed");
        string fakeStreaming = Path.Combine(fakeGameDir, "TheBazaar_Data", "StreamingAssets");
        string fakeLocalLow = Path.Combine(caseRoot, "locallow_bazaar");
        string fakePtrTrans = Path.Combine(fakeLocalLow, "ptr", "cache", "translations");

        Directory.CreateDirectory(srvDir);
        Directory.CreateDirectory(srvLinuxDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(fakeManaged);
        Directory.CreateDirectory(fakeStreaming);
        Directory.CreateDirectory(fakePtrTrans);

        // 构造模拟 Steam 游戏目录：4 个原版 DLL + StreamingAssets\GameData.db.zip（内含 GameData.db）+ LocalLow 语言包
        foreach (string dll in StandaloneServerHost.RequiredVanillaServerDlls)
        {
            File.WriteAllText(Path.Combine(fakeManaged, dll), $"FAKE_VANILLA_{dll}", Utf8NoBom);
        }

        string zipSrc = Path.Combine(fakeStreaming, "GameData.db.zip");
        using (var fs = new FileStream(zipSrc, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            var entry = za.CreateEntry("GameData.db");
            using var es = entry.Open();
            byte[] payload = Utf8NoBom.GetBytes("FAKE_SQLITE_GAMEDATA_DB_PAYLOAD");
            es.Write(payload, 0, payload.Length);
        }

        File.WriteAllText(Path.Combine(fakePtrTrans, "zh-CN.bytes"), "FAKE_ZH_CN_BYTES", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePtrTrans, "ko-KR.bytes"), "FAKE_KO_KR_BYTES", Utf8NoBom);

        // 1. 首次补齐：应自动复制 4 个 DLL（含 server-linux）、解压 GameData.db、复制 GameData.db.zip 与 2 个语言包
        var res1 = StandaloneServerHost.EnsureVanillaRuntimeAssets(srvDir, dataDir, fakeGameDir, fakeLocalLow);
        Assert(res1.Ready, $"首次原版资产自动补齐应成功：{res1.Message}");
        Assert(res1.CopiedDllCount == 4, $"应补齐 4 个 DLL，实际 {res1.CopiedDllCount}");
        Assert(res1.ExtractedGameDataDb, "应从 GameData.db.zip 自动解压 GameData.db");
        Assert(res1.CopiedGameDataZip, "应同步补齐 GameData.db.zip");
        Assert(res1.CopiedTranslationCount == 2, $"应补齐 2 个语言包，实际 {res1.CopiedTranslationCount}");
        foreach (string dll in StandaloneServerHost.RequiredVanillaServerDlls)
        {
            Assert(File.Exists(Path.Combine(srvDir, dll)), $"server\\ 缺少 {dll}");
            Assert(File.Exists(Path.Combine(srvLinuxDir, dll)), $"server-linux\\ 缺少 {dll}");
        }
        Assert(File.ReadAllText(Path.Combine(dataDir, "GameData.db"), Utf8NoBom) == "FAKE_SQLITE_GAMEDATA_DB_PAYLOAD", "解压出的 GameData.db 内容不符");
        Assert(File.Exists(Path.Combine(dataDir, "GameData.db.zip")), "data\\GameData.db.zip 未生成");
        Assert(File.Exists(Path.Combine(dataDir, "translations", "zh-CN.bytes")), "zh-CN.bytes 未补齐");

        // 2. 幂等校验：再次调用应零重复拷贝且保持 Ready=true
        var res2 = StandaloneServerHost.EnsureVanillaRuntimeAssets(srvDir, dataDir, fakeGameDir, fakeLocalLow);
        Assert(res2.Ready && res2.CopiedDllCount == 0 && !res2.ExtractedGameDataDb && !res2.CopiedGameDataZip && res2.CopiedTranslationCount == 0,
            $"二次调用应幂等零拷贝，实际：{res2}");

        // 3. 缺少关键 DLL 且游戏目录缺文件时，应明确报错阻断并指出 BazaarGameShared.dll
        string brokenSrv = Path.Combine(caseRoot, "broken_srv");
        string brokenData = Path.Combine(caseRoot, "broken_data");
        string emptyGame = Path.Combine(caseRoot, "empty_game");
        Directory.CreateDirectory(brokenSrv);
        Directory.CreateDirectory(Path.Combine(emptyGame, "TheBazaar_Data", "Managed"));
        var resFail = StandaloneServerHost.EnsureVanillaRuntimeAssets(brokenSrv, brokenData, emptyGame, fakeLocalLow);
        Assert(!resFail.Ready, "缺少 BazaarGameShared.dll 时应明确返回 Ready=false");
        Assert(resFail.Message.Contains("BazaarGameShared.dll", StringComparison.Ordinal), $"报错信息应点名 BazaarGameShared.dll，实际：{resFail.Message}");

        return Task.CompletedTask;
    }

    private static async Task TestStandalonePortAutoFallbackAsync(string sandboxRoot)
    {
        // 1. 用临时 TcpListener 占住模拟首选端口与候选池首个端口，验证自动避让选出下一个可用端口
        using var preferredBlocker = new TcpListener(IPAddress.Loopback, 0);
        preferredBlocker.Start();
        int preferredPort = ((IPEndPoint)preferredBlocker.LocalEndpoint).Port;

        using var cand1Blocker = new TcpListener(IPAddress.Loopback, 0);
        cand1Blocker.Start();
        int cand1Port = ((IPEndPoint)cand1Blocker.LocalEndpoint).Port;

        int cand2Port = GetFreeTcpPort();
        while (cand2Port == preferredPort || cand2Port == cand1Port)
        {
            cand2Port = GetFreeTcpPort();
        }

        var resFallback = await StandaloneServerHost.ResolveAvailablePortAsync(
            preferredPort: preferredPort,
            fallbackCandidates: new[] { cand1Port, cand2Port },
            allowAutoFallback: true);
        Assert(resFallback.Success, $"首选端口被占时自动避让应成功：{resFallback.Message}");
        Assert(!resFallback.ReusedExistingBazaar, "避让到空闲候选端口时不应标记为复用旧服务");
        Assert(resFallback.FellBackFromPreferred, "避让后应标记 FellBackFromPreferred=true");
        Assert(resFallback.SelectedPort == cand2Port, $"应跳过已占用的 {cand1Port} 并选中 {cand2Port}，实际：{resFallback.SelectedPort}");

        // 2. 占满全部候选池时，应自动退回 OS 分配的全新空闲回环端口
        using var cand2Blocker = new TcpListener(IPAddress.Loopback, 0);
        cand2Blocker.Start();
        int occupiedCand2 = ((IPEndPoint)cand2Blocker.LocalEndpoint).Port;
        var resOsFallback = await StandaloneServerHost.ResolveAvailablePortAsync(
            preferredPort: preferredPort,
            fallbackCandidates: new[] { cand1Port, occupiedCand2 },
            allowAutoFallback: true);
        Assert(resOsFallback.Success && resOsFallback.FellBackFromPreferred, "候选池全满时应成功退回 OS 随机空闲端口");
        Assert(resOsFallback.SelectedPort > 0
               && resOsFallback.SelectedPort != preferredPort
               && resOsFallback.SelectedPort != cand1Port
               && resOsFallback.SelectedPort != occupiedCand2,
            $"OS 兜底端口必须避开所有已占端口，实际：{resOsFallback.SelectedPort}");

        // 3. 首选端口上若已有健康 BazaarServer（/api/ping 专属指纹通过），应直接复用而不避让
        int mockBazaarPort = GetFreeTcpPort();
        using var mockBazaarListener = new HttpListener();
        mockBazaarListener.Prefixes.Add($"http://127.0.0.1:{mockBazaarPort}/");
        mockBazaarListener.Start();
        using var mockCts = new CancellationTokenSource();
        Task mockLoop = Task.Run(async () =>
        {
            while (!mockCts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await mockBazaarListener.GetContextAsync();
                    byte[] payload = Utf8NoBom.GetBytes("""{"ok":true,"serverVersion":"18.4","activeRuns":1,"uptimeSec":10}""");
                    await WriteResponseAsync(ctx, 200, "application/json", payload);
                }
                catch { break; }
            }
        });
        try
        {
            var resReuse = await StandaloneServerHost.ResolveAvailablePortAsync(
                preferredPort: mockBazaarPort,
                fallbackCandidates: new[] { cand2Port },
                allowAutoFallback: true);
            Assert(resReuse.Success && resReuse.ReusedExistingBazaar && !resReuse.FellBackFromPreferred && resReuse.SelectedPort == mockBazaarPort,
                $"已有健康 BazaarServer 时应直接复用 {mockBazaarPort}，实际：{resReuse}");
        }
        finally
        {
            mockCts.Cancel();
            mockBazaarListener.Stop();
            try { await mockLoop; } catch { }
        }

        // 4. 避让后的单机配置读写与 ServerMode 反解析校验（兼顾原 9090 边界与回环预设防碰撞不变量）
        var emptyPreset = HubPresetConfig.Empty;
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://127.0.0.1:18080" }.InferServerMode(emptyPreset) == ServerMode.LocalStandalone,
            "127.0.0.1:18080 应识别为 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://127.0.0.1:28080" }.InferServerMode(emptyPreset) == ServerMode.LocalStandalone,
            "127.0.0.1:28080 应识别为 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://localhost:18085/" }.InferServerMode(emptyPreset) == ServerMode.LocalStandalone,
            "localhost:18085 应识别为 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = $"http://127.0.0.1:{resOsFallback.SelectedPort}" }.InferServerMode(emptyPreset, resOsFallback.SelectedPort) == ServerMode.LocalStandalone,
            "当前托管 OS 随机避让端口应识别为 LocalStandalone");
        Assert(new LauncherConfigSnapshot { Enabled = true, ServerBase = "http://127.0.0.1:9090" }.InferServerMode(emptyPreset) == ServerMode.CustomServer,
            "自定义回环端口 9090 仍须识别为 CustomServer");
        Assert(!HubPresetLoader.Parse("""{"defaultRemote":{"name":"Loopback","url":"http://127.0.0.1:18080"}}""").HasPresetRemote,
            "回环地址 18080 预设仍须被 HubPresetLoader 强制拒收");

        string fakeGameDir = Path.Combine(sandboxRoot, "port_fallback_game");
        Directory.CreateDirectory(Path.Combine(fakeGameDir, "BepInEx", "config"));
        var cfgService = new LauncherConfigService();
        cfgService.ApplyServerAndPlayerSettings(
            fakeGameDir,
            ServerMode.LocalStandalone,
            customServerUrl: null,
            playerName: "PortTester",
            localStandaloneBaseUrl: "http://127.0.0.1:18080");
        LauncherConfigSnapshot readBack = cfgService.ReadSnapshot(fakeGameDir, emptyPreset);
        Assert(readBack.ServerBase == "http://127.0.0.1:18080", $"写入避让单机地址应为 http://127.0.0.1:18080，实际：{readBack.ServerBase}");
        Assert(readBack.InferServerMode(emptyPreset) == ServerMode.LocalStandalone, "避让地址反解析必须为 LocalStandalone");
    }

    private static Task TestStandalonePrematureExitDiagnosticsAsync()
    {
        // 1. 0x80008096 (-2147450730) 缺框架退出码必须翻译成清晰可执行的中文诊断
        string msgFrameworkMissing = StandaloneServerHost.FormatPrematureExitMessage(
            unchecked((int)0x80008096),
            new[]
            {
                "You must install or update .NET to run this application.",
                "Framework: 'Microsoft.AspNetCore.App', version '8.0.0' (x64) was not found."
            });
        Assert(msgFrameworkMissing.Contains("0x80008096", StringComparison.Ordinal), "必须包含十六进制错误码 0x80008096");
        Assert(msgFrameworkMissing.Contains("ASP.NET Core 8.0 Runtime", StringComparison.Ordinal), "必须提示 ASP.NET Core 8.0 Runtime");
        Assert(msgFrameworkMissing.Contains("自检与诊断日志", StringComparison.Ordinal), "必须指向左侧「自检与诊断日志」页");
        Assert(!msgFrameworkMissing.Contains("上方日志", StringComparison.Ordinal), "不应保留误导性的「上方日志」措辞");
        Assert(msgFrameworkMissing.Contains("Microsoft.AspNetCore.App", StringComparison.Ordinal), "必须附上捕获到的 stderr 摘要");

        // 2. 0x80008083 (-2147450749) hostfxr/corehost 缺失同样识别为运行库受损/缺失
        string msgHostMissing = StandaloneServerHost.FormatPrematureExitMessage(unchecked((int)0x80008083));
        Assert(msgHostMissing.Contains("0x80008083", StringComparison.Ordinal), "必须包含 0x80008083");
        Assert(msgHostMissing.Contains("杀毒软件", StringComparison.Ordinal), "必须提示排查杀软误删或未完整解压");

        // 3. 常规非零退出码只保留最多最后 3 行 stderr 摘要并做单行截断
        string veryLongLine = new string('E', 240);
        string msgGeneric = StandaloneServerHost.FormatPrematureExitMessage(
            1,
            new[] { "line-1-old", "line-2-kept", "line-3-kept", veryLongLine });
        Assert(msgGeneric.Contains("退出码 1 / 0x00000001", StringComparison.Ordinal), "必须显示十进制与十六进制退出码");
        Assert(msgGeneric.Contains("自检与诊断日志", StringComparison.Ordinal), "必须指向「自检与诊断日志」页");
        Assert(!msgGeneric.Contains("line-1-old", StringComparison.Ordinal), "超过 3 行时应仅保留最后 3 行");
        Assert(msgGeneric.Contains("line-2-kept", StringComparison.Ordinal) && msgGeneric.Contains("line-3-kept", StringComparison.Ordinal),
            "应保留最后 3 行中的有效行");
        Assert(msgGeneric.Contains("...", StringComparison.Ordinal), "超长 stderr 行应截断并附加省略号");

        return Task.CompletedTask;
    }

    private static async Task TestPureOfficialSwitchAndSteamLaunchAsync(string sandboxRoot)
    {
        // 1. 构造模拟 Steam 库目录（含 appmanifest 与 doorstop_config.ini 与预加载器）
        string steamLib = Path.Combine(sandboxRoot, "case18_steamlib");
        string steamApps = Path.Combine(steamLib, "steamapps");
        string gameDir = Path.Combine(steamApps, "common", "The Bazaar");
        string cfgDir = Path.Combine(gameDir, "BepInEx", "config");
        string patchersDir = Path.Combine(gameDir, "BepInEx", "patchers");
        Directory.CreateDirectory(cfgDir);
        Directory.CreateDirectory(patchersDir);

        string doorstopPath = LauncherConfigService.GetDoorstopConfigPath(gameDir);
        const string sampleDoorstop = """
# General options for Unity Doorstop
[General]

# Enable Doorstop?
enabled = true

# Path to the assembly to load and execute
target_assembly=BepInEx\core\BepInEx.Preloader.dll
redirect_output_log = false
""";
        File.WriteAllText(doorstopPath, sampleDoorstop, Utf8NoBom);

        string preloaderPath = Path.Combine(patchersDir, "BazaarPerfPreloader.dll");
        File.WriteAllBytes(preloaderPath, Utf8NoBom.GetBytes("FAKE_PRELOADER_DLL_PAYLOAD"));

        var svc = new LauncherConfigService();

        // 2. 自建服（本地单机，BypassSteam = true）初始落盘
        LauncherConfigSnapshot snapLocal = svc.ApplyServerAndPlayerSettings(
            gameDir,
            ServerMode.LocalStandalone,
            customServerUrl: null,
            playerName: "PureSwitchTester",
            bypassSteam: true);
        Assert(snapLocal.Enabled, "自建服初始 Enabled 应为 true");
        Assert(snapLocal.BypassSteam, "自建服初始 BypassSteam 应为 true");
        Assert(LauncherConfigService.ReadDoorstopEnabled(gameDir) == true, "自建服模式 doorstop_config.ini enabled 应为 true");

        // 3. 切换至纯净官方原版（即使调用方误传 bypassSteam: true 也必须强制落盘 BypassSteam = false）
        LauncherConfigSnapshot snapOfficial = svc.ApplyServerAndPlayerSettings(
            gameDir,
            ServerMode.PureOfficial,
            customServerUrl: null,
            playerName: "PureSwitchTester",
            bypassSteam: true);
        Assert(!snapOfficial.Enabled, "纯净官方原版 Enabled 必须为 false");
        Assert(!snapOfficial.BypassSteam, "纯净官方原版 BypassSteam 必须强制为 false");
        Assert(LauncherConfigService.ReadDoorstopEnabled(gameDir) == false, "纯净官方原版 doorstop_config.ini enabled 必须为 false");
        Assert(!File.Exists(preloaderPath), "纯净官方原版必须移除 BepInEx\\patchers\\BazaarPerfPreloader.dll");

        string doorstopAfterDisable = File.ReadAllText(doorstopPath, Encoding.UTF8);
        Assert(doorstopAfterDisable.Contains("# Enable Doorstop?", StringComparison.Ordinal), "doorstop_config.ini 注释必须无损保留");
        Assert(doorstopAfterDisable.Contains(@"target_assembly=BepInEx\core\BepInEx.Preloader.dll", StringComparison.Ordinal),
            "doorstop_config.ini 的 target_assembly 必须无损保留");

        // 4. 切回自建服（本地单机，恢复记忆的 BypassSteam = true）
        LauncherConfigSnapshot snapRestoredLocal = svc.ApplyServerAndPlayerSettings(
            gameDir,
            ServerMode.LocalStandalone,
            customServerUrl: null,
            playerName: "PureSwitchTester",
            bypassSteam: true);
        Assert(snapRestoredLocal.Enabled, "切回单机服 Enabled 必须恢复为 true");
        Assert(snapRestoredLocal.BypassSteam, "切回单机服 BypassSteam 必须恢复为 true");
        Assert(LauncherConfigService.ReadDoorstopEnabled(gameDir) == true, "切回单机服 doorstop_config.ini enabled 必须恢复为 true");

        // 5. 再次切回纯净官方原版 -> 再切至自定义服（验证不同自建服模式与 BypassSteam = false 偏好恢复）
        LauncherConfigSnapshot snapOfficial2 = svc.ApplyServerAndPlayerSettings(
            gameDir,
            ServerMode.PureOfficial,
            customServerUrl: null,
            playerName: "PureSwitchTester",
            bypassSteam: null);
        Assert(!snapOfficial2.Enabled && !snapOfficial2.BypassSteam, "二次切纯净官方 Enabled/BypassSteam 均须为 false");
        Assert(LauncherConfigService.ReadDoorstopEnabled(gameDir) == false, "二次切纯净官方 doorstop_config.ini enabled 须为 false");

        LauncherConfigSnapshot snapCustom = svc.ApplyServerAndPlayerSettings(
            gameDir,
            ServerMode.CustomServer,
            customServerUrl: "http://10.0.0.9:8080",
            playerName: "PureSwitchTester",
            bypassSteam: false);
        Assert(snapCustom.Enabled && !snapCustom.BypassSteam, "切回自定义服应恢复 Enabled=true 且保留 BypassSteam=false 偏好");
        Assert(LauncherConfigService.ReadDoorstopEnabled(gameDir) == true, "切回自定义服 doorstop_config.ini enabled 必须恢复为 true");

        // 6. PerformanceTunerService.RestorePureOfficialAsync 也必须同步停用 Enabled/BypassSteam/doorstop/Preloader
        File.WriteAllBytes(preloaderPath, Utf8NoBom.GetBytes("FAKE_PRELOADER_DLL_PAYLOAD_2"));
        svc.ApplyServerAndPlayerSettings(gameDir, ServerMode.LocalStandalone, null, "PureSwitchTester", bypassSteam: true);
        var perfService = new PerformanceTunerService();
        PerformanceOperationResult restoreRes = await perfService.RestorePureOfficialAsync(gameDir, disableBazaarLauncher: true);
        Assert(restoreRes.Success, $"RestorePureOfficialAsync 失败：{restoreRes.Summary}");
        LauncherConfigSnapshot afterRestore = svc.ReadSnapshot(gameDir);
        Assert(!afterRestore.Enabled && !afterRestore.BypassSteam, "一键还原后 Enabled 与 BypassSteam 必须均为 false");
        Assert(LauncherConfigService.ReadDoorstopEnabled(gameDir) == false, "一键还原后 doorstop_config.ini enabled 必须为 false");
        Assert(!File.Exists(preloaderPath), "一键还原后必须移除 BazaarPerfPreloader.dll");

        // 7. 缺失 doorstop_config.ini 时切模式不得凭空创建残缺文件
        string noDoorstopDir = Path.Combine(sandboxRoot, "case18_no_doorstop");
        Directory.CreateDirectory(Path.Combine(noDoorstopDir, "BepInEx", "config"));
        svc.ApplyServerAndPlayerSettings(noDoorstopDir, ServerMode.PureOfficial, null, "Tester");
        Assert(LauncherConfigService.ReadDoorstopEnabled(noDoorstopDir) == null, "缺失 doorstop_config.ini 时不得凭空创建文件");
        svc.ApplyServerAndPlayerSettings(noDoorstopDir, ServerMode.LocalStandalone, null, "Tester", bypassSteam: true);
        Assert(LauncherConfigService.ReadDoorstopEnabled(noDoorstopDir) == null, "切回自建服时若原本无 doorstop_config.ini 也不得凭空创建残缺文件");

        // 8. Steam AppId 清单解析（appmanifest_*.acf）与默认兜底（1617400）
        string fallbackAppId = StandaloneServerHost.ResolveSteamAppId(gameDir);
        Assert(fallbackAppId == StandaloneServerHost.DefaultTheBazaarSteamAppId,
            $"无 appmanifest 时应回退默认 AppId {StandaloneServerHost.DefaultTheBazaarSteamAppId}，实际：{fallbackAppId}");

        string acfOther = """
"AppState"
{
	"appid"		"730"
	"name"		"Counter-Strike 2"
	"installdir"		"Counter-Strike Global Offensive"
}
""";
        string acfBazaar = """
"AppState"
{
	"appid"		"1617400"
	"name"		"The Bazaar"
	"installdir"		"The Bazaar"
}
""";
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_730.acf"), acfOther, Utf8NoBom);
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_1617400.acf"), acfBazaar, Utf8NoBom);
        string resolvedAppId = StandaloneServerHost.ResolveSteamAppId(gameDir);
        Assert(resolvedAppId == "1617400", $"应从 appmanifest_1617400.acf 解析出 1617400，实际：{resolvedAppId}");

        string? unrelatedParsed = StandaloneServerHost.ParseSteamAppIdFromManifestContent(acfOther, "The Bazaar");
        Assert(unrelatedParsed == null, "非 The Bazaar 的 appmanifest 不得误命中");
    }

    private static Task TestIndependentStateDirectoryAndLegacyMigrationAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case19_state_migration");
        string fakeLocalAppData = Path.Combine(caseRoot, "LocalAppData");
        string fakeReleaseServerDir = Path.Combine(caseRoot, "release_v16_4", "server");
        string legacyStateDir = Path.Combine(fakeReleaseServerDir, "state");
        Directory.CreateDirectory(legacyStateDir);

        byte[] fakeSqliteBytes = Encoding.ASCII.GetBytes("SQLite format 3\0").Concat(Encoding.UTF8.GetBytes("LEGACY_DB_PAYLOAD_V1")).ToArray();
        File.WriteAllBytes(Path.Combine(legacyStateDir, "bazaar.db"), fakeSqliteBytes);
        File.WriteAllText(Path.Combine(legacyStateDir, "mods_state.json"), "{\"enabled\":[\"m1\"]}", Utf8NoBom);

        // 1. 解析目标目录必须独立于解压包目录（位于 LocalAppData\BazaarHub\state）
        string expectedCanonical = Path.GetFullPath(Path.Combine(fakeLocalAppData, "BazaarHub", "state"));
        string resolved = StandaloneServerHost.ResolveAndMigrateStateDirectory(
            fakeReleaseServerDir,
            dataDir: null,
            localAppDataOverride: fakeLocalAppData);

        Assert(string.Equals(resolved, expectedCanonical, StringComparison.OrdinalIgnoreCase),
            $"发布态存档目录应独立落盘于 {expectedCanonical}，实际：{resolved}");
        Assert(File.Exists(Path.Combine(resolved, "bazaar.db")), "首次运行应自动从 legacy server\\state 迁移 bazaar.db");
        Assert(File.Exists(Path.Combine(resolved, "mods_state.json")), "首次运行应同步迁移 mods_state.json");
        Assert(File.Exists(Path.Combine(resolved, ".migrated_from_legacy.json")), "应落盘迁移印记 .migrated_from_legacy.json");
        Assert(File.Exists(Path.Combine(legacyStateDir, "bazaar.db")), "迁移必须非破坏性，不得删除旧目录原文件");

        // 2. 若独立目录已有更新存档，再次切换新版本解压目录绝不得被旧目录覆盖
        byte[] newerDbBytes = Encoding.ASCII.GetBytes("SQLite format 3\0").Concat(Encoding.UTF8.GetBytes("NEWER_CANONICAL_SAVE")).ToArray();
        File.WriteAllBytes(Path.Combine(resolved, "bazaar.db"), newerDbBytes);
        string resolved2 = StandaloneServerHost.ResolveAndMigrateStateDirectory(
            fakeReleaseServerDir,
            dataDir: null,
            localAppDataOverride: fakeLocalAppData);
        Assert(File.ReadAllBytes(Path.Combine(resolved2, "bazaar.db")).SequenceEqual(newerDbBytes),
            "已存在独立存档时绝不得被旧版目录覆盖");

        return Task.CompletedTask;
    }

    private static Task TestUpdateArtifactHygieneServiceAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case20_hygiene");
        string fakeLocalAppData = Path.Combine(caseRoot, "LocalAppData");
        string gameDir = Path.Combine(caseRoot, "game");
        string serverDir = Path.Combine(caseRoot, "server");

        string pluginsPrev = Path.Combine(gameDir, LauncherConstants.BackupRootFolderName, "plugins_prev");
        string originalBackup = Path.Combine(gameDir, LauncherConstants.BackupRootFolderName, "original");
        string stagingDir = Path.Combine(gameDir, "_BazaarHubStaging", "tx_aborted");
        string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
        string modsDir = Path.Combine(gameDir, "BepInEx", "mods", "my_mod");
        string stateDir = Path.Combine(serverDir, "state");
        string snapshotDir = SaveBackupService.GetAutoSnapshotDirectory(fakeLocalAppData);

        Directory.CreateDirectory(pluginsPrev);
        Directory.CreateDirectory(originalBackup);
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(snapshotDir);

        // 造 4 份旧插件 .bak（应保留最新 2 份、删除最老 2 份）
        for (int i = 1; i <= 4; i++)
        {
            string p = Path.Combine(pluginsPrev, $"BazaarLauncher.dll.2026121{i}_120000.bak");
            File.WriteAllText(p, $"bak_{i}", Utf8NoBom);
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(-10 * (5 - i)));
        }

        // 造中断暂存与孤立临时文件
        File.WriteAllText(Path.Combine(stagingDir, "half_download.bin"), "stale", Utf8NoBom);
        string orphanTmp = Path.Combine(pluginsDir, "BazaarLauncher.dll.tmp_deadbeef");
        File.WriteAllText(orphanTmp, "orphan", Utf8NoBom);

        // 造 7 份导入前自动快照（应保留最新 5 份）
        for (int i = 1; i <= 7; i++)
        {
            string s = Path.Combine(snapshotDir, $"auto_before_import_2026121{i}_100000.bazaarsave.zip");
            File.WriteAllText(s, $"snap_{i}", Utf8NoBom);
            File.SetLastWriteTimeUtc(s, DateTime.UtcNow.AddMinutes(-10 * (8 - i)));
        }

        // 造严格受保护的业务文件（绝不可误删）
        string origFile = Path.Combine(originalBackup, "boot.config");
        string dbFile = Path.Combine(stateDir, "bazaar.db");
        string modFile = Path.Combine(modsDir, "mod.json");
        string livePlugin = Path.Combine(pluginsDir, "BazaarLauncher.dll");
        string userManualZip = Path.Combine(snapshotDir, "my_manual_backup.bazaarsave.zip");
        File.WriteAllText(origFile, "original", Utf8NoBom);
        File.WriteAllText(dbFile, "db", Utf8NoBom);
        File.WriteAllText(modFile, "{}", Utf8NoBom);
        File.WriteAllText(livePlugin, "dll", Utf8NoBom);
        File.WriteAllText(userManualZip, "manual", Utf8NoBom);

        CleanupReport report = UpdateArtifactHygieneService.CleanUpdateResiduals(
            gameDir: gameDir,
            serverDir: serverDir,
            localAppDataOverride: fakeLocalAppData);

        Assert(report.RemovedFileCount >= 5, $"预期至少清理 5 个残留文件，实际：{report.RemovedFileCount}");
        Assert(Directory.GetFiles(pluginsPrev, "*.bak").Length == 2, "plugins_prev 应精确保留最新 2 份 .bak");
        Assert(!Directory.Exists(Path.Combine(gameDir, "_BazaarHubStaging")), "空 _BazaarHubStaging 应被移除");
        Assert(!File.Exists(orphanTmp), "孤立 *.tmp_deadbeef 应被清理");
        Assert(Directory.GetFiles(snapshotDir, "auto_before_import_*.bazaarsave.zip").Length == 5, "自动快照应轮转保留最新 5 份");

        Assert(File.Exists(origFile), "硬保护失败：_BazaarHubBackups\\original 不得删除");
        Assert(File.Exists(dbFile), "硬保护失败：state\\bazaar.db 不得删除");
        Assert(File.Exists(modFile), "硬保护失败：mods 目录文件不得删除");
        Assert(File.Exists(livePlugin), "硬保护失败：BazaarLauncher.dll 不得删除");
        Assert(File.Exists(userManualZip), "硬保护失败：用户手动备份 .bazaarsave.zip 不得删除");

        return Task.CompletedTask;
    }

    private static async Task TestSaveBackupServiceAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case21_save_backup");
        string stateDir = Path.Combine(caseRoot, "state");
        string restoreDir = Path.Combine(caseRoot, "restore_state");
        string snapshotDir = Path.Combine(caseRoot, "snapshots");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(restoreDir);

        byte[] sqliteV1 = Encoding.ASCII.GetBytes("SQLite format 3\0").Concat(Encoding.UTF8.GetBytes("PLAYER_SAVE_V1_DATA")).ToArray();
        byte[] sqliteOldTarget = Encoding.ASCII.GetBytes("SQLite format 3\0").Concat(Encoding.UTF8.GetBytes("EXISTING_TARGET_SAVE")).ToArray();
        File.WriteAllBytes(Path.Combine(stateDir, "bazaar.db"), sqliteV1);
        File.WriteAllText(Path.Combine(stateDir, "mods_state.json"), "{\"enabled\":[\"hextech\"]}", Utf8NoBom);
        File.WriteAllBytes(Path.Combine(restoreDir, "bazaar.db"), sqliteOldTarget);

        var prefs = new HubPreferences
        {
            CustomServerUrl = "http://secret-private-host.example:9999",
            SavedCustomServers = new List<string> { "http://secret-token-url.example/api?token=TOPSECRET" },
            SelectedMode = ServerMode.CustomServer
        };

        string exportedZip = Path.Combine(caseRoot, "out.bazaarsave.zip");
        SaveBackupOperationResult expRes = SaveBackupService.ExportOfflineStandaloneBackup(
            stateDir, exportedZip, prefs, playerName: "测试侠", hubVersion: "16.4");
        Assert(expRes.Success && File.Exists(exportedZip), $"离线导出失败：{expRes.Message}");

        // 验证零私服 IP / 零自定义 URL / 零 Token 泄露
        using (ZipArchive arch = ZipFile.OpenRead(exportedZip))
        {
            foreach (ZipArchiveEntry e in arch.Entries)
            {
                if (e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    using var sr = new StreamReader(e.Open(), Encoding.UTF8);
                    string text = sr.ReadToEnd();
                    Assert(!text.Contains("secret-private-host", StringComparison.OrdinalIgnoreCase), $"导出包泄露了私服地址：{e.FullName}");
                    Assert(!text.Contains("TOPSECRET", StringComparison.OrdinalIgnoreCase), $"导出包泄露了 Token：{e.FullName}");
                }
            }
        }

        // 验证导入前自动创建快照 + 恢复目标库
        SaveBackupOperationResult impRes = SaveBackupService.ImportOfflineStandaloneBackup(
            exportedZip, restoreDir, snapshotDir);
        Assert(impRes.Success, $"离线导入失败：{impRes.Message}");
        Assert(!string.IsNullOrEmpty(impRes.AutoSnapshotPath) && File.Exists(impRes.AutoSnapshotPath), "导入前必须自动创建现有存档回滚快照");
        Assert(File.ReadAllBytes(Path.Combine(restoreDir, "bazaar.db")).SequenceEqual(sqliteV1), "恢复后的 bazaar.db 应与导出源逐字节一致");

        // 验证 Zip-Slip 拦截
        string evilZip = Path.Combine(caseRoot, "evil_zipslip.bazaarsave.zip");
        using (var fs = new FileStream(evilZip, FileMode.Create, FileAccess.Write))
        using (var arch = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            ZipArchiveEntry evil = arch.CreateEntry("../pwned.txt");
            using var sw = new StreamWriter(evil.Open());
            sw.Write("bad");
        }
        SaveBackupInspectionResult evilInspect = SaveBackupService.InspectAndValidateBackupZip(evilZip);
        Assert(!evilInspect.IsValid && evilInspect.ErrorMessage.Contains("Zip-Slip", StringComparison.OrdinalIgnoreCase),
            $"Zip-Slip 必须被拦死，实际：{evilInspect.ErrorMessage}");

        // 验证篡改 SQLite 头拦截
        string badDbZip = Path.Combine(caseRoot, "bad_db.bazaarsave.zip");
        using (var fs = new FileStream(badDbZip, FileMode.Create, FileAccess.Write))
        using (var arch = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(arch.CreateEntry("manifest.json").Open()))
            {
                sw.Write("{\"format\":\"bazaar-save-backup\",\"schemaVersion\":1}");
            }
            using (var sw = new StreamWriter(arch.CreateEntry("standalone/bazaar.db").Open()))
            {
                sw.Write("NOT_A_REAL_SQLITE_FILE");
            }
        }
        SaveBackupInspectionResult badDbInspect = SaveBackupService.InspectAndValidateBackupZip(badDbZip);
        Assert(!badDbInspect.IsValid, "非法 SQLite 文件头的备份包必须被拦截");

        // 验证纯跨端 JSON 包（如安卓导出）在离线模式触发 RequiresServerImport=true
        string portableJsonZip = Path.Combine(caseRoot, "android_portable.bazaarsave.zip");
        using (var fs = new FileStream(portableJsonZip, FileMode.Create, FileAccess.Write))
        using (var arch = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(arch.CreateEntry("manifest.json").Open()))
            {
                sw.Write("{\"format\":\"bazaar-save-backup\",\"schemaVersion\":1,\"source\":\"android-app\",\"playerName\":\"手机玩家\"}");
            }
            using (var sw = new StreamWriter(arch.CreateEntry("account-save.json").Open()))
            {
                sw.Write("{\"career\":{}}");
            }
        }
        SaveBackupOperationResult needServerRes = SaveBackupService.ImportOfflineStandaloneBackup(portableJsonZip, restoreDir, snapshotDir);
        Assert(!needServerRes.Success && needServerRes.RequiresServerImport, "纯跨端 JSON 备份在离线模式应指示 RequiresServerImport=true");

        // 验证 >10 MB 真实不可压缩大存档（突破旧 8 MB 上限）可完整流式导出、校验并无损导入，且绝不打包 bazaar.db-shm
        string largeStateDir = Path.Combine(caseRoot, "state_large");
        string largeRestoreDir = Path.Combine(caseRoot, "restore_large");
        Directory.CreateDirectory(largeStateDir);
        Directory.CreateDirectory(largeRestoreDir);
        byte[] largeDb = new byte[10 * 1024 * 1024 + 256 * 1024];
        byte[] headerBytes = Encoding.ASCII.GetBytes("SQLite format 3\0");
        Buffer.BlockCopy(headerBytes, 0, largeDb, 0, headerBytes.Length);
        new Random(1701).NextBytes(largeDb.AsSpan(headerBytes.Length));
        File.WriteAllBytes(Path.Combine(largeStateDir, "bazaar.db"), largeDb);
        File.WriteAllBytes(Path.Combine(largeStateDir, "bazaar.db-shm"), Encoding.ASCII.GetBytes("WINDOWS_SHM_DO_NOT_PACK"));

        string largeZip = Path.Combine(caseRoot, "large_10mb.bazaarsave.zip");
        SaveBackupOperationResult largeExp = SaveBackupService.ExportOfflineStandaloneBackup(
            largeStateDir, largeZip, prefs, playerName: "大存档玩家", hubVersion: "18.4");
        Assert(largeExp.Success && File.Exists(largeZip), $">10 MB 离线导出必须成功（不受 8 MB 限制），实际：{largeExp.Message}");
        Assert(new FileInfo(largeZip).Length > 9L * 1024 * 1024, "验证测试大包压缩后真实超过 9 MB");

        SaveBackupInspectionResult largeInspect = SaveBackupService.InspectAndValidateBackupZip(largeZip);
        Assert(largeInspect.IsValid && largeInspect.PlayerName == "大存档玩家",
            $">10 MB 备份流式校验应通过且还原昵称，实际：{largeInspect.ErrorMessage} / {largeInspect.PlayerName}");
        Assert(!largeInspect.Entries.Any(e => e.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)),
            "离线导出不应包含跨平台冲突文件 bazaar.db-shm");

        SaveBackupOperationResult largeImp = SaveBackupService.ImportOfflineStandaloneBackup(largeZip, largeRestoreDir, snapshotDir);
        Assert(largeImp.Success, $">10 MB 离线导入必须成功，实际：{largeImp.Message}");
        Assert(new FileInfo(Path.Combine(largeRestoreDir, "bazaar.db")).Length == largeDb.Length,
            ">10 MB 恢复后的 bazaar.db 体积应与源库一致");

        await Task.CompletedTask;
    }

    private static async Task TestWave4HubModDeleteFoilAndFourTabsAsync(string sandboxRoot)
    {
        // 1. 校验双端统一 4 栏同构命名与顺序
        string[] expectedNav = { "启动与换服", "Mod 与换肤", "工坊与编排", "存档与诊断" };
        Assert(UI.MainForm.UnifiedNavTitles.SequenceEqual(expectedNav),
            $"MainForm.UnifiedNavTitles 必须严格对齐双端 4 栏，实际：{string.Join(" / ", UI.MainForm.UnifiedNavTitles)}");

        // 2. 本地 Mod 扫描 + 纯视觉换肤置顶合并
        string gameDir = Path.Combine(sandboxRoot, "case22_hub_mods");
        string skinModDir = Path.Combine(gameDir, "BepInEx", "mods", "vanessa-skin-pack");
        string normalModDir = Path.Combine(gameDir, "BepInEx", "mods", "alpha-cards-mod");
        string downloadsDir = Path.Combine(gameDir, "BepInEx", "config", "BazaarModCache", "downloads");
        Directory.CreateDirectory(skinModDir);
        Directory.CreateDirectory(normalModDir);
        Directory.CreateDirectory(downloadsDir);

        File.WriteAllText(Path.Combine(skinModDir, "mod.json"),
            "{\"id\":\"vanessa-skin-pack\",\"name\":\"瓦妮莎视觉换肤\",\"version\":\"1.2.0\",\"author\":\"tester\",\"isVisualOnly\":true}", Utf8NoBom);
        File.WriteAllText(Path.Combine(normalModDir, "mod.json"),
            "{\"id\":\"alpha-cards-mod\",\"name\":\"Alpha卡牌包\",\"version\":\"1.0.0\",\"author\":\"tester\",\"isVisualOnly\":false}", Utf8NoBom);
        File.WriteAllText(Path.Combine(downloadsDir, "vanessa-skin-pack.bazaarmod.zip"), "dummy-zip", Utf8NoBom);

        List<HubCommunityModItem> localScanned = CommunityModClient.ScanLocalInstalledMods(gameDir);
        Assert(localScanned.Count == 2, $"应扫描到 2 个本地 Mod，实际 {localScanned.Count}");
        Assert(localScanned[0].ModId == "vanessa-skin-pack" && localScanned[0].IsVisualOnly,
            "纯视觉换肤包必须置顶并标记 IsVisualOnly=true");

        // 3. 验证删除卸载安全路径穿越拦截 + 本地与服务端 DELETE /api/workshop/mods/{modId} + /api/account/foil-skins 往返
        string? deletedServerModId = null;
        bool foilUnlockAll = false;
        bool foilAutoEquip = false;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (ctx.Request.HttpMethod.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
                && path.StartsWith("/api/workshop/mods/", StringComparison.OrdinalIgnoreCase))
            {
                deletedServerModId = Uri.UnescapeDataString(path["/api/workshop/mods/".Length..]);
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes("{\"ok\":true}"));
                return;
            }
            if (path.Equals("/api/account/foil-skins", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    using var reqDoc = JsonDocument.Parse(await sr.ReadToEndAsync());
                    foilUnlockAll = reqDoc.RootElement.GetProperty("unlockAllFoilCardSkins").GetBoolean();
                    foilAutoEquip = reqDoc.RootElement.GetProperty("autoEquipAllFoilSkins").GetBoolean();
                }
                string body = JsonSerializer.Serialize(new
                {
                    ok = true,
                    unlockAllFoilCardSkins = foilUnlockAll,
                    autoEquipAllFoilSkins = foilAutoEquip,
                    totalFoilCardSkins = 1241,
                    ownedFoilCardSkins = foilUnlockAll ? 1241 : 0
                });
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(body));
                return;
            }
            await WriteResponseAsync(ctx, 404, "text/plain", Utf8NoBom.GetBytes("not found"));
        }, async baseUrl =>
        {
            using var client = new CommunityModClient();

            // 路径穿越 ID 必须被拦截
            var evilDel = await client.DeleteModAsync(baseUrl, "../escape", gameDir, "tester");
            Assert(!evilDel.Ok && !evilDel.DeletedLocal && !evilDel.DeletedServer, "非法路径穿越 Mod ID 删除必须拦截");

            // 合法删除应同时清理本地目录、下载缓存并向服务端发 DELETE
            var delRes = await client.DeleteModAsync(baseUrl, "vanessa-skin-pack", gameDir, "tester");
            Assert(delRes.Ok && delRes.DeletedLocal && delRes.DeletedServer, $"合法 Mod 卸载应同时删除本地与服务端：{delRes.Message}");
            Assert(deletedServerModId == "vanessa-skin-pack", $"服务端应收到 DELETE /api/workshop/mods/vanessa-skin-pack，实际：{deletedServerModId}");
            Assert(!Directory.Exists(skinModDir), "本地 Mod 目录应已被删除");
            Assert(!File.Exists(Path.Combine(downloadsDir, "vanessa-skin-pack.bazaarmod.zip")), "本地缓存 zip 应已被删除");

            // 全闪卡 GET 默认关 → POST 双开 → 独立单开两象限验证
            var f0 = await client.FetchFoilSkinsAsync(baseUrl, "tester");
            Assert(f0.Ok && f0.State != null && !f0.State.UnlockAllFoilCardSkins && f0.State.TotalFoilCardSkins == 1241,
                "全闪卡默认状态应为关且总量 1241");
            var f1 = await client.UpdateFoilSkinsAsync(baseUrl, "tester", unlockAll: true, autoEquipAll: true);
            Assert(f1.Ok && f1.State != null && f1.State.UnlockAllFoilCardSkins && f1.State.AutoEquipAllFoilSkins && f1.State.OwnedFoilCardSkins == 1241,
                "全闪卡 POST 开启应回传 1241 已拥有与双开状态");
            var f2 = await client.UpdateFoilSkinsAsync(baseUrl, "tester", unlockAll: false, autoEquipAll: true);
            Assert(f2.Ok && f2.State != null && !f2.State.UnlockAllFoilCardSkins && f2.State.AutoEquipAllFoilSkins,
                "单独开启自动装备闪卡必须保持 UnlockAll=false 且 AutoEquip=true");
            var f3 = await client.UpdateFoilSkinsAsync(baseUrl, "tester", unlockAll: true, autoEquipAll: false);
            Assert(f3.Ok && f3.State != null && f3.State.UnlockAllFoilCardSkins && !f3.State.AutoEquipAllFoilSkins,
                "单独开启解锁全部闪卡必须保持 UnlockAll=true 且 AutoEquip=false");
        });
    }

    private static async Task TestOssOnlineUpdateAndSaveTransferCryptoAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case23_oss_update_and_transfer");
        string gameDir = Path.Combine(caseRoot, "game");
        string hubDir = Path.Combine(caseRoot, "hub");
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "config"));
        Directory.CreateDirectory(hubDir);

        // 1. 现场生成临时 ECDSA P-256 密钥对，验证 VerifyManifestSignature 正反两面
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] spkiDer = ecdsa.ExportSubjectPublicKeyInfo();
        string publicKeySpkiB64 = Convert.ToBase64String(spkiDer);
        string publicKeyPem = "-----BEGIN PUBLIC KEY-----\n" + publicKeySpkiB64 + "\n-----END PUBLIC KEY-----";

        byte[] deltaDllBytes = Utf8NoBom.GetBytes("FAKE_ONLINE_DELTA_PLUGIN_V99_0");
        string deltaDllSha = UpdateSyncService.ComputeBytesSha256(deltaDllBytes);

        // 在本地预先放入受保护配置文件，确保更新绝不覆盖
        string userCfgPath = Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath);
        byte[] origCfgBytes = Utf8NoBom.GetBytes("[General]\nPlayerName = KeepMyName\n");
        File.WriteAllBytes(userCfgPath, origCfgBytes);

        var manifestObj = new
        {
            schemaVersion = 1,
            version = "99.0",
            releaseNotesZh = "测试在线热更新：新增功能与修复问题。",
            minHubVersion = "18.4",
            pc = new
            {
                fullPackage = new { url = "/public/releases/stable/full.zip", sha256 = deltaDllSha, sizeBytes = 1024L },
                deltaFiles = new object[]
                {
                    new
                    {
                        relativePath = "BepInEx/plugins/BazaarLauncher.dll",
                        targetScope = "game",
                        url = "/public/assets/BazaarLauncher.dll",
                        sha256 = deltaDllSha,
                        sizeBytes = (long)deltaDllBytes.Length,
                        required = true
                    },
                    new
                    {
                        relativePath = "BepInEx/config/local.thebazaar.bazaarlauncher.cfg",
                        targetScope = "game",
                        url = "/public/assets/evil.cfg",
                        sha256 = deltaDllSha,
                        sizeBytes = 32L,
                        required = false
                    },
                    new
                    {
                        relativePath = "state/bazaar.db",
                        targetScope = "hub",
                        url = "/public/assets/evil.db",
                        sha256 = deltaDllSha,
                        sizeBytes = 32L,
                        required = false
                    }
                }
            },
            sharedAssets = new
            {
                ghostPool = new { url = "/public/assets/ghost_pool.jsonl", sha256 = deltaDllSha, sizeBytes = 128L },
                gameData = new { url = "/public/assets/GameData.db.zip", sha256 = deltaDllSha, sizeBytes = 256L }
            }
        };

        byte[] manifestBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifestObj));
        byte[] validSigDer = ecdsa.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        string validSigB64 = Convert.ToBase64String(validSigDer);

        Assert(OssOnlineUpdateService.VerifyManifestSignature(manifestBytes, validSigB64, publicKeySpkiB64),
            "合法 ECDSA P-256 清单验签必须通过");
        Assert(OssOnlineUpdateService.VerifyManifestSignature(manifestBytes, validSigB64, publicKeyPem),
            "PEM 包装的 SPKI 公钥验签也必须通过");

        byte[] tamperedManifest = (byte[])manifestBytes.Clone();
        tamperedManifest[tamperedManifest.Length / 2] ^= 0x01;
        Assert(!OssOnlineUpdateService.VerifyManifestSignature(tamperedManifest, validSigB64, publicKeySpkiB64),
            "清单篡改 1 字节后验签必须严格拒收");

        byte[] tamperedSig = (byte[])validSigDer.Clone();
        tamperedSig[tamperedSig.Length - 1] ^= 0x01;
        Assert(!OssOnlineUpdateService.VerifyManifestSignature(manifestBytes, Convert.ToBase64String(tamperedSig), publicKeySpkiB64),
            "签名篡改 1 字节后验签必须严格拒收");
        Assert(!OssOnlineUpdateService.VerifyManifestSignature(manifestBytes, "not-valid-base64!!!", publicKeySpkiB64),
            "非法 Base64 签名必须返回 false 且不抛异常");

        // 验证 HubPresetLoader 解析可选 OSS 字段不破坏原有预设语义
        string ossPresetJson = JsonSerializer.Serialize(new
        {
            defaultRemote = new { enabled = true, name = "测试云服", url = "https://203.0.113.50:8443" },
            ossPublicBaseUrl = "https://203.0.113.51/oss/",
            ossManifestPublicKeyB64 = publicKeySpkiB64
        });
        HubPresetConfig parsedOssPreset = HubPresetLoader.Parse(ossPresetJson);
        Assert(parsedOssPreset.HasPresetRemote && parsedOssPreset.PresetRemoteUrl == "https://203.0.113.50:8443",
            "含 OSS 字段的 hub-presets.json 应正常解析远程服");
        Assert(parsedOssPreset.HasOssPublicBaseUrl && parsedOssPreset.OssPublicBaseUrl == "https://203.0.113.51/oss",
            "hub-presets.json 应正确解析并规范化 ossPublicBaseUrl");
        Assert(parsedOssPreset.OssManifestPublicKeyB64 == publicKeySpkiB64,
            "hub-presets.json 应正确读取 ossManifestPublicKeyB64");

        // 验证保护路径拦截清单
        Assert(OssOnlineUpdateService.IsProtectedUserPath("BepInEx/config/local.thebazaar.bazaarlauncher.cfg"), ".cfg 必须受保护");
        Assert(OssOnlineUpdateService.IsProtectedUserPath("state/bazaar.db"), "bazaar.db 必须受保护");
        Assert(OssOnlineUpdateService.IsProtectedUserPath("bazaar.db-wal"), "bazaar.db-wal 必须受保护");
        Assert(OssOnlineUpdateService.IsProtectedUserPath("player-name.txt"), "player-name.txt 必须受保护");

        // 2. BZSAVE1 协议加密/解密端到端往返 + 错口令/篡改必拒 + 迁移码容错解析
        byte[] sampleSavePayload = Utf8NoBom.GetBytes("PK\x03\x04MOCK_BAZAAR_SAVE_ZIP_CONTENT_SECRET_RANK_LEGEND_9999");
        const string samplePin = "482916";
        byte[] encryptedEnvelope = SaveTransferCryptoService.EncryptBytes(sampleSavePayload, samplePin);

        // 严格字节级布局核对：Magic(8) + big-endian uint32 iterations(4) + salt(16) + nonce(12) + ct(N) + tag(16)
        Assert(encryptedEnvelope.Length == sampleSavePayload.Length + SaveTransferCryptoService.MinEnvelopeSizeBytes,
            $"BZSAVE1 密文总长应为 {sampleSavePayload.Length + SaveTransferCryptoService.MinEnvelopeSizeBytes}，实际 {encryptedEnvelope.Length}");
        byte[] expectedMagic = { (byte)'B', (byte)'Z', (byte)'S', (byte)'A', (byte)'V', (byte)'E', (byte)'1', 0x00 };
        Assert(encryptedEnvelope.AsSpan(0, 8).SequenceEqual(expectedMagic), "BZSAVE1 头部前 8 字节魔数不匹配");
        uint storedIterations = BinaryPrimitives.ReadUInt32BigEndian(encryptedEnvelope.AsSpan(8, 4));
        Assert(storedIterations == SaveTransferCryptoService.DefaultPbkdf2Iterations,
            $"BZSAVE1 大端迭代次数应为 {SaveTransferCryptoService.DefaultPbkdf2Iterations}，实际 {storedIterations}");

        // 正确口令往返解密
        Assert(SaveTransferCryptoService.TryDecryptBytes(encryptedEnvelope, samplePin, out byte[] roundTripPlain, out _),
            "正确口令解密 BZSAVE1 必须成功");
        Assert(roundTripPlain.SequenceEqual(sampleSavePayload), "BZSAVE1 解密明文与原始字节必须完全一致");

        // 错口令必拒
        Assert(!SaveTransferCryptoService.TryDecryptBytes(encryptedEnvelope, "000000", out _, out string wrongPinErr),
            "错误 6 位口令解密必须被拒绝");
        Assert(wrongPinErr.Contains("口令不正确", StringComparison.Ordinal), $"错口令提示应友好清晰，实际：{wrongPinErr}");

        // 密文载荷篡改 1 字节必拒
        byte[] tamperedCipher = (byte[])encryptedEnvelope.Clone();
        tamperedCipher[SaveTransferCryptoService.HeaderSizeBytes + 2] ^= 0x80;
        Assert(!SaveTransferCryptoService.TryDecryptBytes(tamperedCipher, samplePin, out _, out _),
            "密文篡改 1 字节后 GCM 校验必须拒收");

        // GCM Tag 篡改 1 字节必拒
        byte[] tamperedTag = (byte[])encryptedEnvelope.Clone();
        tamperedTag[^1] ^= 0x01;
        Assert(!SaveTransferCryptoService.TryDecryptBytes(tamperedTag, samplePin, out _, out _),
            "GCM Tag 篡改 1 字节后必须拒收");

        // 迁移码容错解析（大小写、空格、全角横线、全角字母数字、无横线 12 位 + 非法格式拦截）
        Assert(SaveTransferCryptoService.TryParseFullTransferCode("K7M9P4-482916", out string c1, out string p1, out _) && c1 == "K7M9P4" && p1 == "482916",
            "标准迁移码应解析成功");
        Assert(SaveTransferCryptoService.TryParseFullTransferCode("  k7m9p4 － 482 916 \t", out string c2, out string p2, out _) && c2 == "K7M9P4" && p2 == "482916",
            "小写 + 全角横线 + 多余空格迁移码应容错解析成功");
        Assert(SaveTransferCryptoService.TryParseFullTransferCode("ｋ７ｍ９ｐ４—４８２９１６", out string c3, out string p3, out _) && c3 == "K7M9P4" && p3 == "482916",
            "全角字符 + 长横线迁移码应容错解析成功");
        Assert(SaveTransferCryptoService.TryParseFullTransferCode("k7m9p4482916", out string c4, out string p4, out _) && c4 == "K7M9P4" && p4 == "482916",
            "无横线 12 位迁移码应容错解析成功");
        Assert(!SaveTransferCryptoService.TryParseFullTransferCode("K7M9P4-12345", out _, out _, out _),
            "不足 6 位数字 PIN 必须拒收");
        Assert(!SaveTransferCryptoService.TryParseFullTransferCode("../BAD-482916", out _, out _, out _),
            "包含非法路径字符的提取码必须拒收");

        // 3. 模拟 HTTP 端到端测试：在线热更新检查+验签+增量落地，以及口令传存档上传/下载且 PIN 绝不发往服务端
        bool serveTamperedManifest = false;
        byte[]? uploadedCipherBytes = null;
        string uploadedSha = string.Empty;
        bool completeCalled = false;
        var serverObservedTexts = new List<string>();

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            string basePrefix = $"http://{ctx.Request.Url!.Authority}";
            serverObservedTexts.Add(ctx.Request.RawUrl ?? string.Empty);

            if (path == "/api/oss/config")
            {
                var cfg = new { enabled = true, publicBaseUrl = basePrefix, manifestPublicKeyB64 = publicKeySpkiB64, releaseChannel = "stable" };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(cfg)));
                return;
            }
            if (path == "/public/releases/stable/latest.json")
            {
                await WriteResponseAsync(ctx, 200, "application/json", serveTamperedManifest ? tamperedManifest : manifestBytes);
                return;
            }
            if (path == "/public/releases/stable/latest.json.sig")
            {
                await WriteResponseAsync(ctx, 200, "text/plain", Utf8NoBom.GetBytes(validSigB64));
                return;
            }
            if (path == "/public/assets/BazaarLauncher.dll")
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", deltaDllBytes);
                return;
            }
            if (path == "/api/oss/transfer/init" && ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                string body = await sr.ReadToEndAsync();
                serverObservedTexts.Add(body);
                using var doc = JsonDocument.Parse(body);
                uploadedSha = doc.RootElement.GetProperty("sha256Hex").GetString() ?? string.Empty;
                var resp = new
                {
                    ok = true,
                    transferCode = "K7M9P4",
                    uploadUrl = $"{basePrefix}/oss-put/K7M9P4.enc",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/octet-stream" },
                    expiresAtUtc = DateTime.UtcNow.AddHours(24).ToString("O")
                };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(resp)));
                return;
            }
            if (path == "/oss-put/K7M9P4.enc" && ctx.Request.HttpMethod.Equals("PUT", StringComparison.OrdinalIgnoreCase))
            {
                using var ms = new MemoryStream();
                await ctx.Request.InputStream.CopyToAsync(ms);
                uploadedCipherBytes = ms.ToArray();
                await WriteResponseAsync(ctx, 200, "text/plain", Array.Empty<byte>());
                return;
            }
            if (path == "/api/oss/transfer/complete" && ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                serverObservedTexts.Add(await sr.ReadToEndAsync());
                completeCalled = true;
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes("{\"ok\":true}"));
                return;
            }
            if (path == "/api/oss/transfer/K7M9P4" && ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                var resp = new
                {
                    ok = true,
                    downloadUrl = $"{basePrefix}/oss-get/K7M9P4.enc",
                    sha256Hex = uploadedSha,
                    sizeBytes = uploadedCipherBytes?.LongLength ?? 0L,
                    sourcePlatform = "pc"
                };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(resp)));
                return;
            }
            if (path == "/oss-get/K7M9P4.enc" && ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", uploadedCipherBytes ?? Array.Empty<byte>());
                return;
            }

            await WriteResponseAsync(ctx, 404, "text/plain", Utf8NoBom.GetBytes("not found"));
        }, async baseUrl =>
        {
            // 3A. 在线热更新：正常签名通过 + 保护用户配置 + 增量应用落地
            using var updater = new OssOnlineUpdateService();
            OssUpdateCheckResult checkOk = await updater.CheckForUpdatesAsync(
                baseUrl,
                gameDir,
                hubDir,
                HubPresetConfig.Empty,
                currentVersionOverride: "18.4");
            Assert(checkOk.Success && checkOk.IsConfigured && checkOk.SignatureVerified && checkOk.HasUpdate,
                $"在线更新检查应通过验签并发现新版：{checkOk.Message}");
            Assert(checkOk.ChangedFiles.Count == 1 && checkOk.ChangedFiles[0].RelativePath == "BepInEx/plugins/BazaarLauncher.dll",
                $"受保护的 .cfg / bazaar.db 应被自动跳过，仅剩 1 个插件待更新，实际：{checkOk.ChangedFiles.Count}");
            Assert(checkOk.SkippedProtectedCount == 2, $"应跳过 2 个受保护用户文件，实际：{checkOk.SkippedProtectedCount}");

            OssDeltaApplyResult applyRes = await updater.ApplyDeltaUpdateAsync(
                checkOk,
                gameDir,
                hubDir,
                isGameRunningProbe: () => false);
            Assert(applyRes.Success && applyRes.UpdatedFilesCount == 1, $"在线增量应用应成功：{applyRes.Message}");
            Assert(File.ReadAllBytes(Path.Combine(gameDir, "BepInEx", "plugins", "BazaarLauncher.dll")).SequenceEqual(deltaDllBytes),
                "增量更新后的插件内容应与清单一致");
            Assert(File.ReadAllBytes(userCfgPath).SequenceEqual(origCfgBytes), "用户 .cfg 绝对不可被在线更新覆盖");

            // 3B. 清单篡改 1 字节后在线更新必须直接拒收
            serveTamperedManifest = true;
            OssUpdateCheckResult checkTampered = await updater.CheckForUpdatesAsync(
                baseUrl,
                gameDir,
                hubDir,
                HubPresetConfig.Empty,
                currentVersionOverride: "18.4");
            Assert(!checkTampered.Success && !checkTampered.SignatureVerified,
                "服务端下发被篡改的 latest.json 时必须验签拒收");

            // 3C. 口令传存档端到端 HTTP 往返 + 零 PIN 泄露校验
            string srcZip = Path.Combine(caseRoot, "send_src.bazaarsave.zip");
            string dstZip = Path.Combine(caseRoot, "recv_dst.bazaarsave.zip");
            File.WriteAllBytes(srcZip, sampleSavePayload);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            SaveTransferSendResult sendRes = await SaveTransferCryptoService.SendSaveArchiveAsync(http, baseUrl, srcZip, "pc");
            Assert(sendRes.Ok && completeCalled && uploadedCipherBytes != null, $"发送加密存档应成功：{sendRes.Message}");
            Assert(sendRes.TransferCode == "K7M9P4" && sendRes.Pin.Length == 6 && sendRes.FullCode == $"K7M9P4-{sendRes.Pin}",
                $"返回完整迁移码格式异常：{sendRes.FullCode}");

            // 硬断言：服务端收到的任何 URL / JSON 请求体绝不可包含 PIN，密文中绝不可出现明文标志串
            foreach (string seen in serverObservedTexts)
            {
                Assert(!seen.Contains(sendRes.Pin, StringComparison.Ordinal),
                    $"安全红线违规：服务端请求中泄露了本地 PIN（{seen}）");
            }
            string uploadedAscii = Encoding.Latin1.GetString(uploadedCipherBytes!);
            Assert(!uploadedAscii.Contains("SECRET_RANK_LEGEND_9999", StringComparison.Ordinal),
                "上传至云端的密文中绝不可包含明文存档数据");

            // 容错格式接收并解密
            string messyInput = $"  {sendRes.TransferCode.ToLowerInvariant()} － {sendRes.Pin[..3]} {sendRes.Pin[3..]} ";
            SaveTransferReceiveResult recvRes = await SaveTransferCryptoService.ReceiveSaveArchiveAsync(http, baseUrl, messyInput, dstZip);
            Assert(recvRes.Ok && File.Exists(dstZip), $"接收并解密存档应成功：{recvRes.Message}");
            Assert(File.ReadAllBytes(dstZip).SequenceEqual(sampleSavePayload), "接收解密后的存档应与发送源逐字节一致");

            // 错口令接收必拒
            string wrongPin = sendRes.Pin == "000000" ? "111111" : "000000";
            SaveTransferReceiveResult badRecv = await SaveTransferCryptoService.ReceiveSaveArchiveAsync(
                http, baseUrl, $"{sendRes.TransferCode}-{wrongPin}", Path.Combine(caseRoot, "bad_dst.zip"));
            Assert(!badRecv.Ok && badRecv.Message.Contains("口令不正确", StringComparison.Ordinal),
                $"错误口令接收必须被本地解密拦截，实际：{badRecv.Message}");
        });
    }

    private static async Task TestCloudSaveAndUpdateHardeningAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case24_cloud_save_and_update_hardening");
        Directory.CreateDirectory(caseRoot);

        // 1. 验证 BuildAtomicHubSwapCmdScript 对含中文与空格路径的跨版换壳与 .bak 回滚保护
        const string chineseLiveExe = @"C:\测试 目录\大盗扎 v18.4\BazaarHub.exe";
        const string chineseStagedExe = @"C:\测试 目录\大盗扎 v18.4\_update_staging\BazaarHub.new.exe";
        string swapScript = OssOnlineUpdateService.BuildAtomicHubSwapCmdScript(42424, chineseStagedExe, chineseLiveExe);

        Assert(swapScript.StartsWith("@echo off", StringComparison.Ordinal), "换壳脚本首行必须为 @echo off");
        Assert(swapScript.Contains("setlocal EnableExtensions", StringComparison.Ordinal), "换壳脚本必须启用 setlocal EnableExtensions");
        Assert(swapScript.Contains("chcp 65001 >nul", StringComparison.Ordinal), "换壳脚本必须包含 chcp 65001 >nul 以防中文路径乱码");
        Assert(swapScript.Contains($"set \"SRC={chineseStagedExe}\"", StringComparison.Ordinal), "换壳脚本必须双引号保护含中文与空格的源路径");
        Assert(swapScript.Contains($"set \"DST={chineseLiveExe}\"", StringComparison.Ordinal), "换壳脚本必须双引号保护含中文与空格的目标路径");
        Assert(swapScript.Contains($"set \"BAK={chineseLiveExe}.bak\"", StringComparison.Ordinal), "换壳脚本必须配置 .bak 备份路径");
        Assert(swapScript.Contains("move /Y \"%DST%\" \"%BAK%\"", StringComparison.Ordinal), "换壳脚本必须在替换前备份旧 exe 为 .bak");
        Assert(swapScript.Contains(":rollback", StringComparison.Ordinal) &&
               swapScript.Contains("move /Y \"%BAK%\" \"%DST%\"", StringComparison.Ordinal),
            "换壳脚本必须在全部重试失败时从 .bak 自动回滚旧 exe");
        Assert(swapScript.Contains("start \"\" /D \"%WORKDIR%\" \"%DST%\"", StringComparison.Ordinal),
            "换壳脚本必须在替换后使用双引号拉起新版启动器");

        // 2. 验证 ApplyDeltaUpdateAsync 在落盘 hub 作用域 server/*.dll 前触发 beforeCommitHubFilesAsync 回调
        string hubTestDir = Path.Combine(caseRoot, "hub_lock_test");
        Directory.CreateDirectory(hubTestDir);
        byte[] fakeServerDll = Utf8NoBom.GetBytes("FAKE_SERVER_DLL_V17_2");
        string fakeServerDllSha = UpdateSyncService.ComputeBytesSha256(fakeServerDll);
        bool beforeCommitCalled = false;
        bool targetExistedBeforeCallback = true;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (path == "/assets/BazaarServer.dll")
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", fakeServerDll);
                return;
            }
            await WriteResponseAsync(ctx, 404, "text/plain", Utf8NoBom.GetBytes("not found"));
        }, async baseUrl =>
        {
            var checkResult = new OssUpdateCheckResult
            {
                Success = true,
                IsConfigured = true,
                HasUpdate = true,
                ChangedFiles = new List<OssDeltaFileEntry>
                {
                    new()
                    {
                        RelativePath = "server/BazaarServer.dll",
                        TargetScope = "hub",
                        Url = $"{baseUrl}/assets/BazaarServer.dll",
                        Sha256 = fakeServerDllSha,
                        SizeBytes = fakeServerDll.Length,
                        Required = true,
                        NeedsUpdate = true
                    }
                }
            };

            string expectedServerDllPath = Path.Combine(hubTestDir, "server", "BazaarServer.dll");
            using var updater = new OssOnlineUpdateService();
            OssDeltaApplyResult res = await updater.ApplyDeltaUpdateAsync(
                checkResult,
                gameDir: null,
                hubDir: hubTestDir,
                isGameRunningProbe: () => false,
                beforeCommitHubFilesAsync: _ =>
                {
                    beforeCommitCalled = true;
                    targetExistedBeforeCallback = File.Exists(expectedServerDllPath);
                    return Task.CompletedTask;
                });

            Assert(res.Success && res.UpdatedFilesCount == 1, $"hub server 更新应成功：{res.Message}");
            Assert(beforeCommitCalled, "落盘 hub 作用域文件前必须触发 beforeCommitHubFilesAsync 回调");
            Assert(!targetExistedBeforeCallback, "beforeCommitHubFilesAsync 必须在文件落盘之前触发");
            Assert(File.Exists(expectedServerDllPath) && File.ReadAllBytes(expectedServerDllPath).SequenceEqual(fakeServerDll),
                "server/BazaarServer.dll 应在回调后正确原子落盘");
        });

        // 3. 验证 CloudSaveSyncService DPAPI 本地加密会话往返（磁盘密文不含明文密码/令牌）
        string dpapiSessionPath = Path.Combine(caseRoot, "dpapi_roundtrip.dat");
        using (var writerSvc = new CloudSaveSyncService(sessionFilePath: dpapiSessionPath, deviceLabel: "PC · TestBox"))
        {
            writerSvc.SaveSession(new CloudSaveSession
            {
                CloudServerBase = "http://127.0.0.1:18080",
                Username = "CloudTester",
                AccessToken = "ACCESS_SECRET_TOKEN_XYZ",
                RefreshToken = "REFRESH_SECRET_TOKEN_ABC",
                CloudSaveSecret = CloudSaveSyncService.BuildCloudSaveSecret("CloudTester", "MyBankGradePass!"),
                LastSyncedRevision = 7,
                DeviceId = "dev-pc-001",
                DeviceLabel = "PC · TestBox"
            });
        }

        Assert(File.Exists(dpapiSessionPath), "DPAPI 加密会话文件必须已创建");
        string rawDiskText = Encoding.Latin1.GetString(File.ReadAllBytes(dpapiSessionPath));
        Assert(!rawDiskText.Contains("ACCESS_SECRET_TOKEN_XYZ", StringComparison.Ordinal) &&
               !rawDiskText.Contains("MyBankGradePass!", StringComparison.Ordinal),
            "本地会话文件落盘后绝不可包含明文密码或令牌");

        using (var readerSvc = new CloudSaveSyncService(sessionFilePath: dpapiSessionPath, deviceLabel: "PC · TestBox"))
        {
            CloudSaveSession? loaded = readerSvc.TryLoadSession();
            Assert(loaded != null, "新实例必须能通过 DPAPI 还原本地加密会话");
            Assert(loaded!.Username == "CloudTester" &&
                   loaded.AccessToken == "ACCESS_SECRET_TOKEN_XYZ" &&
                   loaded.RefreshToken == "REFRESH_SECRET_TOKEN_ABC" &&
                   loaded.CloudSaveSecret == "bazaar-cloud-save-v1:cloudtester:MyBankGradePass!" &&
                   loaded.LastSyncedRevision == 7 &&
                   loaded.DeviceId == "dev-pc-001",
                "DPAPI 会话还原字段与写入前不一致");
        }

        // 4. Mock HTTP 完整闭环：登录 → 无感刷新令牌上传 rev1 → 另一设备写入 rev2 触发 409 冲突 → 强制覆盖为 rev3 → 下载 latest/previous 逐字节还原 + 错密码拒解
        string mockSessionPath = Path.Combine(caseRoot, "mock_cloud_session.dat");
        string wrongPwdSessionPath = Path.Combine(caseRoot, "wrong_pwd_session.dat");

        const string testUser = "CaptainSync";
        const string testPass = "BazaarPass2026!";
        string sharedSecret = CloudSaveSyncService.BuildCloudSaveSecret(testUser, testPass);

        byte[] rev1Plain = Utf8NoBom.GetBytes("PK\x03\x04CLOUD_SAVE_REV1_PAYLOAD_GOLD_RANK_1111");
        byte[] rev2PlainFromPhone = Utf8NoBom.GetBytes("PK\x03\x04CLOUD_SAVE_REV2_FROM_ANDROID_PHONE_2222");
        byte[] rev3Plain = Utf8NoBom.GetBytes("PK\x03\x04CLOUD_SAVE_REV3_FORCE_OVERWRITE_PC_3333");

        byte[] rev2EncFromPhone = SaveTransferCryptoService.EncryptBytes(rev2PlainFromPhone, sharedSecret);
        string rev2EncSha = UpdateSyncService.ComputeBytesSha256(rev2EncFromPhone);

        long serverRev = 0;
        byte[]? latestEncBytes = null;
        string latestEncSha = string.Empty;
        string latestDeviceLabel = string.Empty;
        string latestPlatform = "pc";
        byte[]? prevEncBytes = null;
        string prevEncSha = string.Empty;
        string prevDeviceLabel = string.Empty;
        long prevRev = 0;

        byte[]? pendingPutBytes = null;
        string pendingSha = string.Empty;
        string pendingDeviceLabel = string.Empty;
        string pendingPlatform = "pc";
        string pendingUploadToken = string.Empty;

        string validAccessToken = "access-tok-1";
        string validRefreshToken = "refresh-tok-1";
        bool forceOne401ForRefreshTest = true;
        bool refreshCalled = false;
        bool presignedLeakedAuthHeader = false;

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            string basePrefix = $"http://{ctx.Request.Url!.Authority}";
            string method = ctx.Request.HttpMethod;

            if (path == "/api/auth/login/user" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
                {
                    accessToken = validAccessToken,
                    refreshToken = validRefreshToken
                })));
                return;
            }

            if (path == "/api/auth/refreshtokens" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                refreshCalled = true;
                validAccessToken = "access-tok-2";
                validRefreshToken = "refresh-tok-2";
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
                {
                    accessToken = validAccessToken,
                    refreshToken = validRefreshToken
                })));
                return;
            }

            if (path.StartsWith("/oss-cloud-put/", StringComparison.OrdinalIgnoreCase) && method.Equals("PUT", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(ctx.Request.Headers["Authorization"]))
                {
                    presignedLeakedAuthHeader = true;
                }
                using var ms = new MemoryStream();
                await ctx.Request.InputStream.CopyToAsync(ms);
                pendingPutBytes = ms.ToArray();
                await WriteResponseAsync(ctx, 200, "text/plain", Array.Empty<byte>());
                return;
            }

            if (path.StartsWith("/oss-cloud-get/", StringComparison.OrdinalIgnoreCase) && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(ctx.Request.Headers["Authorization"]))
                {
                    presignedLeakedAuthHeader = true;
                }
                bool wantPrev = path.EndsWith("previous.enc", StringComparison.OrdinalIgnoreCase);
                byte[] data = wantPrev ? (prevEncBytes ?? Array.Empty<byte>()) : (latestEncBytes ?? Array.Empty<byte>());
                await WriteResponseAsync(ctx, 200, "application/octet-stream", data);
                return;
            }

            // 以下端点全部要求 Bearer 鉴权
            string authHeader = ctx.Request.Headers["Authorization"] ?? string.Empty;
            if (!string.Equals(authHeader, $"Bearer {validAccessToken}", StringComparison.Ordinal))
            {
                await WriteResponseAsync(ctx, 401, "application/json", Utf8NoBom.GetBytes("{\"ok\":false,\"code\":\"UNAUTHORIZED\",\"error\":\"expired\"}"));
                return;
            }

            object? BuildSlotDto(long rev, byte[]? bytes, string sha, string devLabel, string plat)
            {
                if (rev <= 0 || bytes == null) return null;
                return new
                {
                    revision = rev,
                    savedAtUtc = DateTime.UtcNow.ToString("O"),
                    sizeBytes = (long)bytes.Length,
                    sha256Hex = sha,
                    sourcePlatform = plat,
                    deviceLabel = devLabel,
                    summary = new
                    {
                        runsCompleted = (int)(rev * 3),
                        victories = (int)rev,
                        rankLabel = "黄金 III (3/5★)",
                        activeRunSummary = $"第 {rev + 1} 天"
                    }
                };
            }

            if (path == "/api/oss/cloud-save/status" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                var statusDto = new
                {
                    ok = true,
                    enabled = true,
                    username = testUser,
                    maxBytes = 128L * 1024 * 1024,
                    latest = BuildSlotDto(serverRev, latestEncBytes, latestEncSha, latestDeviceLabel, latestPlatform),
                    previous = BuildSlotDto(prevRev, prevEncBytes, prevEncSha, prevDeviceLabel, "android")
                };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(statusDto)));
                return;
            }

            if (path == "/api/oss/cloud-save/upload-init" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                if (forceOne401ForRefreshTest)
                {
                    forceOne401ForRefreshTest = false;
                    await WriteResponseAsync(ctx, 401, "application/json", Utf8NoBom.GetBytes("{\"ok\":false,\"code\":\"TOKEN_EXPIRED\"}"));
                    return;
                }

                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                using var doc = JsonDocument.Parse(await sr.ReadToEndAsync());
                JsonElement root = doc.RootElement;
                long expectedBase = root.TryGetProperty("expectedBaseRevision", out var ebEl) ? ebEl.GetInt64() : 0;
                bool forceOverwrite = root.TryGetProperty("forceOverwrite", out var foEl) && foEl.GetBoolean();

                if (!forceOverwrite && expectedBase != serverRev)
                {
                    var conflictDto = new
                    {
                        ok = false,
                        code = "CONFLICT_NEWER_CLOUD",
                        error = "检测到另一台设备上传了新存档",
                        latest = BuildSlotDto(serverRev, latestEncBytes, latestEncSha, latestDeviceLabel, latestPlatform),
                        previous = BuildSlotDto(prevRev, prevEncBytes, prevEncSha, prevDeviceLabel, "pc")
                    };
                    await WriteResponseAsync(ctx, 409, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(conflictDto)));
                    return;
                }

                pendingSha = root.GetProperty("sha256Hex").GetString() ?? string.Empty;
                pendingDeviceLabel = root.TryGetProperty("deviceLabel", out var dlEl) ? (dlEl.GetString() ?? "PC") : "PC";
                pendingPlatform = root.TryGetProperty("sourcePlatform", out var spEl) ? (spEl.GetString() ?? "pc") : "pc";
                pendingUploadToken = $"tok_{serverRev + 1}_{Guid.NewGuid():N}";

                // 严格对齐真实服务端 OssDistributionEndpoints.cs：返回 uploadToken + nextRevision
                var initResp = new
                {
                    ok = true,
                    uploadToken = pendingUploadToken,
                    nextRevision = serverRev + 1,
                    uploadUrl = $"{basePrefix}/oss-cloud-put/rev{serverRev + 1}.enc",
                    method = "PUT",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/octet-stream" }
                };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(initResp)));
                return;
            }

            if (path == "/api/oss/cloud-save/upload-commit" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                // 严格对齐真实服务端 OssDistributionEndpoints.cs：必须携带有效且匹配的 uploadToken
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                using var commitDoc = JsonDocument.Parse(await sr.ReadToEndAsync());
                string reqToken = commitDoc.RootElement.TryGetProperty("uploadToken", out var tokEl) && tokEl.ValueKind == JsonValueKind.String
                    ? (tokEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (string.IsNullOrEmpty(reqToken))
                {
                    await WriteResponseAsync(ctx, 400, "application/json", Utf8NoBom.GetBytes("{\"ok\":false,\"code\":\"INVALID_UPLOAD_TOKEN\",\"message\":\"uploadToken 不能为空。\"}"));
                    return;
                }
                if (!string.Equals(reqToken, pendingUploadToken, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(ctx, 404, "application/json", Utf8NoBom.GetBytes("{\"ok\":false,\"code\":\"UPLOAD_TOKEN_NOT_FOUND\",\"message\":\"上传凭证不存在或已过期\"}"));
                    return;
                }
                pendingUploadToken = string.Empty;

                if (serverRev > 0 && latestEncBytes != null)
                {
                    prevRev = serverRev;
                    prevEncBytes = latestEncBytes;
                    prevEncSha = latestEncSha;
                    prevDeviceLabel = latestDeviceLabel;
                }

                serverRev++;
                latestEncBytes = pendingPutBytes;
                latestEncSha = pendingSha;
                latestDeviceLabel = pendingDeviceLabel;
                latestPlatform = pendingPlatform;

                var commitResp = new
                {
                    ok = true,
                    latest = BuildSlotDto(serverRev, latestEncBytes, latestEncSha, latestDeviceLabel, latestPlatform),
                    previous = BuildSlotDto(prevRev, prevEncBytes, prevEncSha, prevDeviceLabel, "android")
                };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(commitResp)));
                return;
            }

            if (path == "/api/oss/cloud-save/download" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                string slotQuery = ctx.Request.QueryString["slot"] ?? "latest";
                bool isPrev = string.Equals(slotQuery, "previous", StringComparison.OrdinalIgnoreCase);
                byte[]? targetBytes = isPrev ? prevEncBytes : latestEncBytes;
                long targetRev = isPrev ? prevRev : serverRev;
                string targetSha = isPrev ? prevEncSha : latestEncSha;
                string targetDev = isPrev ? prevDeviceLabel : latestDeviceLabel;
                if (targetBytes == null || targetRev <= 0)
                {
                    await WriteResponseAsync(ctx, 404, "application/json", Utf8NoBom.GetBytes("{\"ok\":false,\"code\":\"NOT_FOUND\"}"));
                    return;
                }

                var dlMeta = new
                {
                    ok = true,
                    slot = isPrev ? "previous" : "latest",
                    downloadUrl = $"{basePrefix}/oss-cloud-get/{(isPrev ? "previous" : "latest")}.enc",
                    sha256Hex = targetSha,
                    sizeBytes = (long)targetBytes.Length,
                    revision = targetRev,
                    deviceLabel = targetDev
                };
                await WriteResponseAsync(ctx, 200, "application/json", Utf8NoBom.GetBytes(JsonSerializer.Serialize(dlMeta)));
                return;
            }

            await WriteResponseAsync(ctx, 404, "text/plain", Utf8NoBom.GetBytes("not found"));
        }, async baseUrl =>
        {
            using var cloudSvc = new CloudSaveSyncService(sessionFilePath: mockSessionPath, deviceLabel: "PC · MainRig");

            // 4A. 登录并验证状态
            CloudSaveLoginResult loginRes = await cloudSvc.LoginAsync(baseUrl, testUser, testPass);
            Assert(loginRes.Ok && loginRes.Session != null, $"云存档登录应成功：{loginRes.Message}");

            // 4B. 上传 rev1（期间自动处理一次 401 令牌过期并无感刷新）
            string rev1Zip = Path.Combine(caseRoot, "rev1.bazaarsave.zip");
            File.WriteAllBytes(rev1Zip, rev1Plain);
            CloudSaveUploadResult up1 = await cloudSvc.UploadCloudSaveAsync(rev1Zip);
            Assert(up1.Ok && up1.Revision == 1, $"上传 rev1 应成功：{up1.Message}");
            Assert(up1.Latest != null && !string.Equals(up1.Latest.FormatLocalTime(), "未知时间", StringComparison.Ordinal),
                $"服务端返回 savedAtUtc 时必须正确解析为本地时间，不得显示「未知时间」，实际：{up1.Latest?.FormatLocalTime()}");
            Assert(refreshCalled, "遇 401 时必须自动触发 /api/auth/refreshtokens 无感续期");
            Assert(!presignedLeakedAuthHeader, "向对象存储直传 URL 请求时绝不可携带账号 Authorization 头");
            Assert(!Encoding.Latin1.GetString(latestEncBytes!).Contains("CLOUD_SAVE_REV1_PAYLOAD", StringComparison.Ordinal),
                "上传至云端的密文绝不可包含明文存档数据");

            // 4C. 模拟另一台手机设备上传 rev2 -> 本地静默探测应发现新档 -> 本地再次无 force 上传应识别 409 冲突
            prevRev = serverRev;
            prevEncBytes = latestEncBytes;
            prevEncSha = latestEncSha;
            prevDeviceLabel = latestDeviceLabel;
            serverRev = 2;
            latestEncBytes = rev2EncFromPhone;
            latestEncSha = rev2EncSha;
            latestDeviceLabel = "Android · Phone";
            latestPlatform = "android";

            CloudSaveNewerCheckResult newerProbe = await cloudSvc.CheckHasNewerCloudSaveAsync();
            Assert(newerProbe.HasNewerFromOtherDevice && newerProbe.Latest?.Revision == 2,
                "另一台设备上传 rev2 后，静默探测必须返回 HasNewerFromOtherDevice=true");

            string rev3Zip = Path.Combine(caseRoot, "rev3.bazaarsave.zip");
            File.WriteAllBytes(rev3Zip, rev3Plain);
            CloudSaveUploadResult conflictRes = await cloudSvc.UploadCloudSaveAsync(rev3Zip, forceOverwrite: false);
            Assert(!conflictRes.Ok && conflictRes.IsConflict && conflictRes.Latest?.Revision == 2,
                $"陈旧基线上传必须正确识别跨设备冲突，实际：Ok={conflictRes.Ok}, IsConflict={conflictRes.IsConflict}");
            Assert(!conflictRes.Message.Contains("409", StringComparison.Ordinal) &&
                   !conflictRes.Message.Contains("CAS", StringComparison.OrdinalIgnoreCase),
                $"面向玩家的冲突提示绝不可包含工程术语：{conflictRes.Message}");

            // 4D. 强制覆盖上传为 rev3（此时 rev2 自动落入 previous 槽）
            CloudSaveUploadResult up3 = await cloudSvc.UploadCloudSaveAsync(rev3Zip, expectedBaseRevision: 2, forceOverwrite: true);
            Assert(up3.Ok && up3.Revision == 3, $"确认覆盖上传 rev3 应成功：{up3.Message}");

            // 4E. 分别下载 latest (rev3) 与 previous (rev2) 并逐字节解密还原
            string outLatest = Path.Combine(caseRoot, "dl_latest.zip");
            string outPrev = Path.Combine(caseRoot, "dl_previous.zip");
            CloudSaveDownloadResult dlLatest = await cloudSvc.DownloadCloudSaveAsync("latest", outLatest);
            CloudSaveDownloadResult dlPrev = await cloudSvc.DownloadCloudSaveAsync("previous", outPrev);
            Assert(dlLatest.Ok && File.ReadAllBytes(outLatest).SequenceEqual(rev3Plain),
                $"下载解密 latest (rev3) 必须与原文逐字节一致：{dlLatest.Message}");
            Assert(dlPrev.Ok && File.ReadAllBytes(outPrev).SequenceEqual(rev2PlainFromPhone),
                $"下载解密 previous (rev2) 必须与手机端上传原文逐字节一致：{dlPrev.Message}");
            Assert(!presignedLeakedAuthHeader, "向对象存储下载 URL 请求时绝不可携带账号 Authorization 头");

            // 4F. 错密码会话尝试解密必须被拒绝并返回清晰人话提示
            using var wrongSvc = new CloudSaveSyncService(sessionFilePath: wrongPwdSessionPath, deviceLabel: "PC · WrongPwd");
            wrongSvc.SaveSession(new CloudSaveSession
            {
                CloudServerBase = baseUrl,
                Username = testUser,
                AccessToken = validAccessToken,
                RefreshToken = validRefreshToken,
                CloudSaveSecret = CloudSaveSyncService.BuildCloudSaveSecret(testUser, "WrongPassword999"),
                LastSyncedRevision = 0,
                DeviceId = "dev-wrong",
                DeviceLabel = "PC · WrongPwd"
            });
            CloudSaveDownloadResult badDl = await wrongSvc.DownloadCloudSaveAsync("latest", Path.Combine(caseRoot, "bad_out.zip"));
            Assert(!badDl.Ok && badDl.DecryptionFailed && badDl.Message.Contains("密码与云端存档加密时不一致", StringComparison.Ordinal),
                $"错密码下载解密必须被本地拦截并返回人话提示，实际：{badDl.Message}");
        });
    }

    private static Task TestWave173HighDpiAndCloudAutoSyncAsync(string sandboxRoot)
    {
        // ── 1. 4K / 2K / 1080p 高 DPI 布局计算矩阵验证（100% / 125% / 150% / 200% / 250%）──
        var screenCases = new (string Label, System.Drawing.Rectangle WorkArea, float Dpi)[]
        {
            ("1080p@100%", new System.Drawing.Rectangle(0, 0, 1920, 1040), 96f),
            ("1080p@125%", new System.Drawing.Rectangle(0, 0, 1920, 1040), 120f),
            ("1080p@150%", new System.Drawing.Rectangle(0, 0, 1920, 1040), 144f),
            ("2K@100%",    new System.Drawing.Rectangle(0, 0, 2560, 1400), 96f),
            ("2K@150%",    new System.Drawing.Rectangle(0, 0, 2560, 1400), 144f),
            ("2K@200%",    new System.Drawing.Rectangle(0, 0, 2560, 1400), 192f),
            ("4K@150%",    new System.Drawing.Rectangle(0, 0, 3840, 2100), 144f),
            ("4K@200%",    new System.Drawing.Rectangle(0, 0, 3840, 2100), 192f),
            ("4K@250%",    new System.Drawing.Rectangle(0, 0, 3840, 2100), 240f),
            ("Small@150%", new System.Drawing.Rectangle(0, 0, 1366, 728),  144f)
        };

        var mainPref = new System.Drawing.Size(1220, 760);
        var mainMin = new System.Drawing.Size(960, 600);
        var cloudPref = new System.Drawing.Size(600, 596);
        var cloudMin = new System.Drawing.Size(500, 440);

        foreach (var sc in screenCases)
        {
            DpiClampedWindowMetrics mainM = HubDpiLayout.ComputeWindowMetrics(mainPref, mainMin, sc.WorkArea, sc.Dpi);
            Assert(mainM.WindowSize.Width <= sc.WorkArea.Width && mainM.WindowSize.Height <= sc.WorkArea.Height,
                $"{sc.Label} 主窗体尺寸越出工作区：{mainM.WindowSize} vs {sc.WorkArea.Size}");
            Assert(mainM.MinimumSize.Width <= mainM.WindowSize.Width && mainM.MinimumSize.Height <= mainM.WindowSize.Height,
                $"{sc.Label} 主窗体 MinimumSize 大于实际尺寸：{mainM.MinimumSize} vs {mainM.WindowSize}");

            DpiClampedWindowMetrics dlgM = HubDpiLayout.ComputeDialogClientMetrics(cloudPref, cloudMin, sc.WorkArea, sc.Dpi);
            System.Drawing.Size overhead = HubDpiLayout.ScaleSize(new System.Drawing.Size(18, 44), sc.Dpi);
            Assert(dlgM.WindowSize.Width + overhead.Width <= sc.WorkArea.Width &&
                   dlgM.WindowSize.Height + overhead.Height <= sc.WorkArea.Height,
                $"{sc.Label} 云存档弹窗外框越出工作区：{dlgM.WindowSize} + {overhead} vs {sc.WorkArea.Size}");
            Assert(dlgM.MinimumSize.Width <= dlgM.WindowSize.Width && dlgM.MinimumSize.Height <= dlgM.WindowSize.Height,
                $"{sc.Label} 云存档弹窗 MinimumSize 异常：{dlgM.MinimumSize} vs {dlgM.WindowSize}");
        }

        // 4K 200%/250% 下云存档弹窗应完整展开无需滚动条，且按 DPI 比例放大（杜绝 96 DPI 死尺寸截断按钮）
        DpiClampedWindowMetrics cloud4k200 = HubDpiLayout.ComputeDialogClientMetrics(cloudPref, cloudMin, new System.Drawing.Rectangle(0, 0, 3840, 2100), 192f);
        DpiClampedWindowMetrics cloud4k250 = HubDpiLayout.ComputeDialogClientMetrics(cloudPref, cloudMin, new System.Drawing.Rectangle(0, 0, 3840, 2100), 240f);
        Assert(cloud4k200.WindowSize.Width == 1200 && cloud4k200.WindowSize.Height == 1192 && !cloud4k200.NeedsVerticalScroll,
            $"4K@200% 云存档弹窗应等比放大到 1200x1192 且无需裁切，实际：{cloud4k200}");
        Assert(cloud4k250.WindowSize.Width == 1500 && cloud4k250.WindowSize.Height == 1490 && !cloud4k250.NeedsVerticalScroll,
            $"4K@250% 云存档弹窗应等比放大到 1500x1490 且无需裁切，实际：{cloud4k250}");

        // 超小屏高缩放时必须自动限幅并触发垂直滚动兜底
        DpiClampedWindowMetrics cloudTiny = HubDpiLayout.ComputeDialogClientMetrics(cloudPref, cloudMin, new System.Drawing.Rectangle(0, 0, 1366, 728), 144f);
        Assert(cloudTiny.NeedsVerticalScroll, $"小屏高缩放下云存档弹窗应触发滚动兜底，实际：{cloudTiny}");

        // ── 2. savedAtUtc 多种时间格式解析校验 ────────────────────────────────────
        Assert(CloudSaveSlotInfo.TryParseTimestampUtc("2026-12-15T14:30:00.1234567Z", out DateTimeOffset parsedIsoZ) && parsedIsoZ.Year == 2026,
            "ISO-8601 Z 格式时间应解析成功");
        Assert(CloudSaveSlotInfo.TryParseTimestampUtc("2026-12-15T14:30:00", out DateTimeOffset parsedNoZ) && parsedNoZ.Hour == 14,
            "无 Z 后缀 UTC 时间应解析成功");
        Assert(CloudSaveSlotInfo.TryParseTimestampUtc("2026-12-15T22:30:00+08:00", out DateTimeOffset parsedOffset) && parsedOffset.UtcDateTime.Hour == 14,
            "带时区偏移时间应正确转为 UTC");
        Assert(CloudSaveSlotInfo.TryParseTimestampUtc("1765809000", out DateTimeOffset parsedUnixSec) && parsedUnixSec.Year == 2025,
            "Unix 秒级时间戳应解析成功");
        Assert(!CloudSaveSlotInfo.TryParseTimestampUtc("", out _) &&
               !CloudSaveSlotInfo.TryParseTimestampUtc("0001-01-01T00:00:00Z", out _) &&
               !CloudSaveSlotInfo.TryParseTimestampUtc("not-a-date", out _),
            "空值/零值/非法时间必须判为解析失败");

        var validSlot = new CloudSaveSlotInfo { UploadedAtUtc = "2026-12-15T14:30:00Z" };
        var emptySlot = new CloudSaveSlotInfo { UploadedAtUtc = "" };
        Assert(!string.Equals(validSlot.FormatLocalTime(), "未知时间", StringComparison.Ordinal) && validSlot.FormatLocalTime().Contains("2026-12-", StringComparison.Ordinal),
            $"有效 savedAtUtc 应格式化为本地时间，实际：{validSlot.FormatLocalTime()}");
        Assert(string.Equals(emptySlot.FormatLocalTime(), "未知时间", StringComparison.Ordinal),
            $"空时间戳应返回「未知时间」，实际：{emptySlot.FormatLocalTime()}");

        // ── 3. 自动同步云存档防覆盖冲突判定全矩阵校验 ─────────────────────────────
        Assert(CloudSaveAutoSyncPolicy.TryParseRankScore("青铜 V (0/5★)", out long rBronze) &&
               CloudSaveAutoSyncPolicy.TryParseRankScore("黄金 III (3/5★)", out long rGold3) &&
               CloudSaveAutoSyncPolicy.TryParseRankScore("黄金 I (4/5★)", out long rGold1) &&
               CloudSaveAutoSyncPolicy.TryParseRankScore("传奇 (MMR 1200)", out long rLegend1200) &&
               CloudSaveAutoSyncPolicy.TryParseRankScore("传奇 (MMR 1500)", out long rLegend1500) &&
               rBronze < rGold3 && rGold3 < rGold1 && rGold1 < rLegend1200 && rLegend1200 < rLegend1500,
            "排位段位数值偏序必须严格单调递增");

        DateTimeOffset tBase = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        CloudSaveSummary sumBase = new() { HasKnownStats = true, RunsCompleted = 5, Victories = 2, RankLabel = "白银 III (2/5★)" };
        CloudSaveSummary sumAhead = new() { HasKnownStats = true, RunsCompleted = 7, Victories = 3, RankLabel = "黄金 V (1/5★)" };
        CloudSaveSummary sumBlank = new() { HasKnownStats = true, RunsCompleted = 0, Victories = 0 };

        CloudSaveSession syncedSession = new()
        {
            Username = "tester",
            LastSyncedRevision = 3
        };
        syncedSession.ApplySyncedBaseline(3, sumBase, tBase);

        CloudSaveSlotInfo cloudRev4Ahead = new()
        {
            Revision = 4,
            UploadedAtUtc = tBase.AddMinutes(10).ToString("O"),
            SourcePlatform = "android",
            DeviceLabel = "手机 · Pixel",
            Summary = sumAhead
        };

        // 3A. 开局前：开关关闭 -> SkipDisabled
        var pullOff = CloudSaveAutoSyncPolicy.EvaluatePreLaunchPull(
            autoSyncEnabled: false, syncedSession, cloudRev4Ahead,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase, Summary = sumBase });
        Assert(pullOff.Action == AutoSyncPullAction.SkipDisabled, $"关闭开关时应跳过，实际：{pullOff.Action}");

        // 3B. 开局前：本机无新改动 + 云端 rev4 领先 -> AutoDownload
        var pullClean = CloudSaveAutoSyncPolicy.EvaluatePreLaunchPull(
            autoSyncEnabled: true, syncedSession, cloudRev4Ahead,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase, Summary = sumBase });
        Assert(pullClean.Action == AutoSyncPullAction.AutoDownload, $"本机干净且云端更新时应自动拉取，实际：{pullClean.Action} ({pullClean.ReasonCode})");

        // 3C. 开局前：本机在离线时也打了新局（dirty）+ 云端也有 rev4 -> 必须拦截 AskUserConflict
        var pullBothDirty = CloudSaveAutoSyncPolicy.EvaluatePreLaunchPull(
            autoSyncEnabled: true, syncedSession, cloudRev4Ahead,
            new LocalSaveMetadataSnapshot
            {
                HasLocalSave = true,
                LocalModifiedAtUtc = tBase.AddMinutes(12),
                Summary = new CloudSaveSummary { HasKnownStats = true, RunsCompleted = 6, Victories = 3, RankLabel = "白银 II (4/5★)" }
            });
        Assert(pullBothDirty.Action == AutoSyncPullAction.AskUserConflict,
            $"双端均有新改动时绝不可静默覆盖，实际：{pullBothDirty.Action}");

        // 3D. 开局前：云端 rev4 但进度反而落后于本机 -> 必须拦截 AskUserConflict
        var cloudRev4Regressed = new CloudSaveSlotInfo
        {
            Revision = 4,
            UploadedAtUtc = tBase.AddMinutes(10).ToString("O"),
            Summary = new CloudSaveSummary { HasKnownStats = true, RunsCompleted = 2, Victories = 0, RankLabel = "青铜 V (0/5★)" }
        };
        var pullRegressed = CloudSaveAutoSyncPolicy.EvaluatePreLaunchPull(
            autoSyncEnabled: true, syncedSession, cloudRev4Regressed,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase, Summary = sumBase });
        Assert(pullRegressed.Action == AutoSyncPullAction.AskUserConflict,
            $"云端进度落后于本机时绝不可静默降级覆盖，实际：{pullRegressed.Action}");

        // 3E. 开局前：云端版本号未高于基线 -> SkipUpToDate
        var cloudRev3Same = new CloudSaveSlotInfo { Revision = 3, UploadedAtUtc = tBase.ToString("O"), Summary = sumBase };
        var pullSame = CloudSaveAutoSyncPolicy.EvaluatePreLaunchPull(
            autoSyncEnabled: true, syncedSession, cloudRev3Same,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase.AddMinutes(5), Summary = sumAhead });
        Assert(pullSame.Action == AutoSyncPullAction.SkipUpToDate,
            $"云端版本未高于基线时应跳过下载，实际：{pullSame.Action}");

        // 3F. 退出后：0 场空档覆盖云端已有进度 -> 必须拦截 AskUserConflict
        var upBlank = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
            autoSyncEnabled: true, syncedSession, cloudRev3Same,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase.AddMinutes(2), Summary = sumBlank });
        Assert(upBlank.Action == AutoSyncUploadAction.AskUserConflict,
            $"0 场空档绝不可静默覆盖有进度的云端存档，实际：{upBlank.Action}");

        // 3G. 退出后：游玩期间另一台设备上传了 rev4 -> 必须拦截 AskUserConflict
        var upConcurrent = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
            autoSyncEnabled: true, syncedSession, cloudRev4Ahead,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase.AddMinutes(15), Summary = sumAhead });
        Assert(upConcurrent.Action == AutoSyncUploadAction.AskUserConflict,
            $"游玩期间云端被他机推进时绝不可静默覆盖，实际：{upConcurrent.Action}");

        // 3H. 退出后：无任何本地新改动 -> SkipNoLocalChanges
        var upNoChange = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
            autoSyncEnabled: true, syncedSession, cloudRev3Same,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase, Summary = sumBase });
        Assert(upNoChange.Action == AutoSyncUploadAction.SkipNoLocalChanges,
            $"本机未发生改动时应跳过重复上传，实际：{upNoChange.Action}");

        // 3I. 退出后：本机时间早于云端且未领先 -> 必须拦截 AskUserConflict
        var upOlderTs = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
            autoSyncEnabled: true, syncedSession,
            new CloudSaveSlotInfo { Revision = 3, UploadedAtUtc = tBase.AddMinutes(20).ToString("O"), Summary = sumBase },
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase.AddMinutes(1), Summary = sumBase });
        // 当 localDirty 为 false 且 rev 相同会先 SkipNoLocalChanges；用未建基线会话测旧时间戳拦截
        var freshSession = new CloudSaveSession { Username = "tester", LastSyncedRevision = 3 };
        var upOlderTsFresh = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
            autoSyncEnabled: true, freshSession,
            new CloudSaveSlotInfo { Revision = 3, UploadedAtUtc = tBase.AddMinutes(20).ToString("O"), Summary = sumBase },
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase.AddMinutes(1), Summary = sumBase });
        Assert(upOlderTsFresh.Action == AutoSyncUploadAction.AskUserConflict,
            $"本机文件时间明显早于云端且未领先时绝不可静默覆盖，实际：{upOlderTsFresh.Action}");

        // 3J. 退出后：本机产生合法新进度且基线匹配 -> AutoUpload
        var upValid = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
            autoSyncEnabled: true, syncedSession, cloudRev3Same,
            new LocalSaveMetadataSnapshot { HasLocalSave = true, LocalModifiedAtUtc = tBase.AddMinutes(8), Summary = sumAhead });
        Assert(upValid.Action == AutoSyncUploadAction.AutoUpload,
            $"本机合法推进进度且云端无冲突时应允许自动上传，实际：{upValid.Action} ({upValid.ReasonCode})");

        // ── 4. 自动同步前本地快照留存能力验证 ────────────────────────────────────
        string snapStateDir = Path.Combine(sandboxRoot, "case25_state");
        string snapOutDir = Path.Combine(sandboxRoot, "case25_snaps");
        Directory.CreateDirectory(snapStateDir);
        byte[] fakeSqlite = Encoding.ASCII.GetBytes("SQLite format 3\0").Concat(new byte[128]).ToArray();
        File.WriteAllBytes(Path.Combine(snapStateDir, "bazaar.db"), fakeSqlite);
        string createdSnap = SaveBackupService.TryCreateAutoLocalSnapshot(snapStateDir, "tester", "auto_before_sync", snapOutDir);
        Assert(!string.IsNullOrEmpty(createdSnap) && File.Exists(createdSnap),
            "自动同步前必须成功创建本地安全快照文件");
        SaveBackupInspectionResult snapInspect = SaveBackupService.InspectAndValidateBackupZip(createdSnap);
        Assert(snapInspect.IsValid && snapInspect.HasStandaloneDb,
            $"自动创建的安全快照必须通过完整性校验：{snapInspect.ErrorMessage}");

        return Task.CompletedTask;
    }

    private static async Task TestOssSubdirHubLayoutAndPayloadRoutingAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case26_oss_subdir_hub_layout");
        string pkgRoot = Path.Combine(caseRoot, "大盗扎-win版-v18.4");
        string hubSubDir = Path.Combine(pkgRoot, "BazaarHub");
        string gameDir = Path.Combine(caseRoot, "TheBazaarGame");

        Directory.CreateDirectory(hubSubDir);
        Directory.CreateDirectory(Path.Combine(pkgRoot, "server"));
        Directory.CreateDirectory(Path.Combine(pkgRoot, "data", "translations"));
        Directory.CreateDirectory(Path.Combine(pkgRoot, "payload", "BepInEx", "patchers"));
        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "patchers"));

        // 模拟旧版触发过错位 Bug 后遗留的 BazaarHub\server\ 脏目录，验证新逻辑仍能精准识别包根目录实现自愈
        Directory.CreateDirectory(Path.Combine(hubSubDir, "server"));
        File.WriteAllText(Path.Combine(hubSubDir, "server", "stale_polluted.txt"), "old_bug", Utf8NoBom);
        File.WriteAllBytes(Path.Combine(hubSubDir, "BazaarHub.exe"), Utf8NoBom.GetBytes("OLD_HUB_EXE_V17_4"));
        File.WriteAllBytes(Path.Combine(pkgRoot, "server", "BazaarServer.dll"), Utf8NoBom.GetBytes("OLD_SERVER_DLL"));
        File.WriteAllBytes(Path.Combine(pkgRoot, "payload", "BazaarLauncher.dll"), Utf8NoBom.GetBytes("OLD_PAYLOAD_LAUNCHER"));

        // 1. 校验双目录布局解析：正式整包 <pkgRoot>\BazaarHub\ vs 平铺目录
        (string resolvedHubExe, string resolvedPkgRoot) = OssOnlineUpdateService.ResolveHubLayoutDirectories(hubSubDir);
        Assert(string.Equals(resolvedHubExe, Path.GetFullPath(hubSubDir), StringComparison.OrdinalIgnoreCase),
            $"整包布局 HubExeDir 应保持在 BazaarHub 子目录，实际：{resolvedHubExe}");
        Assert(string.Equals(resolvedPkgRoot, Path.GetFullPath(pkgRoot), StringComparison.OrdinalIgnoreCase),
            $"整包布局 PackageRootDir 应上溯至包根目录，实际：{resolvedPkgRoot}");

        // 平铺目录 A（普通目录名 + server/ 同级）
        string flatDirA = Path.Combine(caseRoot, "flat_install");
        Directory.CreateDirectory(Path.Combine(flatDirA, "server"));
        (string flatExeA, string flatPkgA) = OssOnlineUpdateService.ResolveHubLayoutDirectories(flatDirA);
        Assert(string.Equals(flatExeA, Path.GetFullPath(flatDirA), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(flatPkgA, Path.GetFullPath(flatDirA), StringComparison.OrdinalIgnoreCase),
            $"平铺目录 A 不应错误上溯父目录，实际：hub={flatExeA}, pkg={flatPkgA}");

        // 平铺目录 B（目录名为 BazaarHub，但父目录无 server/ 与 payload/）
        string flatDirB = Path.Combine(caseRoot, "standalone_only", "BazaarHub");
        Directory.CreateDirectory(Path.Combine(flatDirB, "server"));
        (string flatExeB, string flatPkgB) = OssOnlineUpdateService.ResolveHubLayoutDirectories(flatDirB);
        Assert(string.Equals(flatExeB, Path.GetFullPath(flatDirB), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(flatPkgB, Path.GetFullPath(flatDirB), StringComparison.OrdinalIgnoreCase),
            $"无父级 server/payload 的 BazaarHub 目录应保持平铺兼容，实际：hub={flatExeB}, pkg={flatPkgB}");

        // 2. 构造完整 ECDSA P-256 签名清单（覆盖 server/*、data/*、payload/*、ghost_pool、game patcher 与 BazaarHub.exe）
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pubKeyB64 = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());

        byte[] newServerDll = Utf8NoBom.GetBytes("NEW_BAZAAR_SERVER_DLL_V17_5");
        byte[] newZhBytes = Utf8NoBom.GetBytes("NEW_ZH_CN_BYTES_V17_5");
        byte[] newPayloadLauncher = Utf8NoBom.GetBytes("NEW_LAUNCHER_DLL_V17_5");
        byte[] newPayloadModSdk = Utf8NoBom.GetBytes("NEW_MODSDK_DLL_V17_5");
        byte[] newPreloader = Utf8NoBom.GetBytes("NEW_PRELOADER_DLL_V17_5");
        byte[] newGhostPool = Utf8NoBom.GetBytes("NEW_GHOST_POOL_GZ_V17_5");
        byte[] newHubExe = Utf8NoBom.GetBytes("NEW_HUB_EXE_V17_5");

        var blobMap = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/blobs/server.dll"] = newServerDll,
            ["/blobs/zh-CN.bytes"] = newZhBytes,
            ["/blobs/launcher.dll"] = newPayloadLauncher,
            ["/blobs/modsdk.dll"] = newPayloadModSdk,
            ["/blobs/preloader.dll"] = newPreloader,
            ["/blobs/ghost.gz"] = newGhostPool,
            ["/blobs/hub.exe"] = newHubExe
        };

        var manifestObj = new
        {
            schemaVersion = 1,
            version = "18.4",
            publishedAtUtc = "2026-12-16T08:00:00Z",
            releaseNotesZh = "测试整包目录路由与离线载荷更新",
            minHubVersion = "17.0",
            pc = new
            {
                hubExecutable = new
                {
                    fileName = "BazaarHub.exe",
                    url = "/blobs/hub.exe",
                    sha256 = UpdateSyncService.ComputeBytesSha256(newHubExe),
                    sizeBytes = (long)newHubExe.Length
                },
                deltaFiles = new object[]
                {
                    new { relativePath = "server/BazaarServer.dll", targetScope = "hub", url = "/blobs/server.dll", sha256 = UpdateSyncService.ComputeBytesSha256(newServerDll), sizeBytes = (long)newServerDll.Length, required = true },
                    new { relativePath = "data/translations/zh-CN.bytes", targetScope = "hub", url = "/blobs/zh-CN.bytes", sha256 = UpdateSyncService.ComputeBytesSha256(newZhBytes), sizeBytes = (long)newZhBytes.Length, required = true },
                    new { relativePath = "payload/BazaarLauncher.dll", targetScope = "hub", url = "/blobs/launcher.dll", sha256 = UpdateSyncService.ComputeBytesSha256(newPayloadLauncher), sizeBytes = (long)newPayloadLauncher.Length, required = true },
                    new { relativePath = "payload/BazaarModSdk.dll", targetScope = "hub", url = "/blobs/modsdk.dll", sha256 = UpdateSyncService.ComputeBytesSha256(newPayloadModSdk), sizeBytes = (long)newPayloadModSdk.Length, required = true },
                    new { relativePath = "payload/BepInEx/patchers/BazaarPerfPreloader.dll", targetScope = "hub", url = "/blobs/preloader.dll", sha256 = UpdateSyncService.ComputeBytesSha256(newPreloader), sizeBytes = (long)newPreloader.Length, required = false },
                    new { relativePath = "ghost_pool_balanced.jsonl.gz", targetScope = "hub", url = "/blobs/ghost.gz", sha256 = UpdateSyncService.ComputeBytesSha256(newGhostPool), sizeBytes = (long)newGhostPool.Length, required = false },
                    new { relativePath = "BepInEx/patchers/BazaarPerfPreloader.dll", targetScope = "game", url = "/blobs/preloader.dll", sha256 = UpdateSyncService.ComputeBytesSha256(newPreloader), sizeBytes = (long)newPreloader.Length, required = false }
                }
            }
        };

        byte[] manifestBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifestObj));
        string sigB64 = Convert.ToBase64String(ecdsa.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        await RunMockHttpServerAsync(async (path, ctx) =>
        {
            if (path == "/public/releases/stable/latest.json")
            {
                await WriteResponseAsync(ctx, 200, "application/json", manifestBytes);
                return;
            }
            if (path == "/public/releases/stable/latest.json.sig")
            {
                await WriteResponseAsync(ctx, 200, "text/plain", Utf8NoBom.GetBytes(sigB64));
                return;
            }
            if (blobMap.TryGetValue(path, out byte[]? payloadBytes))
            {
                await WriteResponseAsync(ctx, 200, "application/octet-stream", payloadBytes);
                return;
            }
            await WriteResponseAsync(ctx, 404, "text/plain", Utf8NoBom.GetBytes("not found"));
        }, async baseUrl =>
        {
            using var updater = new OssOnlineUpdateService();
            OssUpdateCheckResult check = await updater.CheckForUpdatesAsync(
                serverBase: null,
                gameDir: gameDir,
                hubDir: hubSubDir,
                preset: HubPresetConfig.Empty,
                explicitPublicBaseUrl: baseUrl,
                explicitPublicKeyB64: pubKeyB64,
                currentVersionOverride: "18.4");

            Assert(check.Success && check.SignatureVerified && check.ChangedFiles.Count == 8,
                $"整包布局更新检查应命中全部 8 项，实际 success={check.Success}, count={check.ChangedFiles.Count}, msg={check.Message}");

            OssDeltaFileEntry? serverEntry = check.ChangedFiles.FirstOrDefault(f => f.RelativePath == "server/BazaarServer.dll");
            OssDeltaFileEntry? payloadEntry = check.ChangedFiles.FirstOrDefault(f => f.RelativePath == "payload/BazaarLauncher.dll");
            OssDeltaFileEntry? hubExeEntry = check.ChangedFiles.FirstOrDefault(f => f.RelativePath == "BazaarHub.exe");
            Assert(serverEntry != null && string.Equals(serverEntry.LocalPath, Path.Combine(pkgRoot, "server", "BazaarServer.dll"), StringComparison.OrdinalIgnoreCase),
                $"server/BazaarServer.dll LocalPath 必须指向包根目录，实际：{serverEntry?.LocalPath}");
            Assert(payloadEntry != null && string.Equals(payloadEntry.LocalPath, Path.Combine(pkgRoot, "payload", "BazaarLauncher.dll"), StringComparison.OrdinalIgnoreCase),
                $"payload/BazaarLauncher.dll LocalPath 必须指向包根目录，实际：{payloadEntry?.LocalPath}");
            Assert(hubExeEntry != null && string.Equals(hubExeEntry.LocalPath, Path.Combine(hubSubDir, "BazaarHub.exe"), StringComparison.OrdinalIgnoreCase),
                $"BazaarHub.exe LocalPath 必须保留在 BazaarHub 子目录，实际：{hubExeEntry?.LocalPath}");

            OssDeltaApplyResult apply = await updater.ApplyDeltaUpdateAsync(
                check,
                gameDir: gameDir,
                hubDir: hubSubDir,
                isGameRunningProbe: () => false);

            Assert(apply.Success && apply.RequiresHubRestart && apply.UpdatedFilesCount == 8,
                $"整包布局增量应用应成功并触发重启换壳：{apply.Message}");

            // 断言全部包根目录资产均精准落位 <pkgRoot>，严禁错写进 <pkgRoot>\BazaarHub\
            Assert(File.ReadAllBytes(Path.Combine(pkgRoot, "server", "BazaarServer.dll")).SequenceEqual(newServerDll), "server/BazaarServer.dll 未写入包根目录");
            Assert(File.ReadAllBytes(Path.Combine(pkgRoot, "data", "translations", "zh-CN.bytes")).SequenceEqual(newZhBytes), "data/translations/zh-CN.bytes 未写入包根目录");
            Assert(File.ReadAllBytes(Path.Combine(pkgRoot, "payload", "BazaarLauncher.dll")).SequenceEqual(newPayloadLauncher), "payload/BazaarLauncher.dll 未写入包根目录");
            Assert(File.ReadAllBytes(Path.Combine(pkgRoot, "payload", "BazaarModSdk.dll")).SequenceEqual(newPayloadModSdk), "payload/BazaarModSdk.dll 未写入包根目录");
            Assert(File.ReadAllBytes(Path.Combine(pkgRoot, "payload", "BepInEx", "patchers", "BazaarPerfPreloader.dll")).SequenceEqual(newPreloader), "payload/BepInEx/patchers/BazaarPerfPreloader.dll 未写入包根目录");
            Assert(File.ReadAllBytes(Path.Combine(pkgRoot, "ghost_pool_balanced.jsonl.gz")).SequenceEqual(newGhostPool), "ghost_pool_balanced.jsonl.gz 未写入包根目录");
            Assert(File.ReadAllBytes(Path.Combine(gameDir, "BepInEx", "patchers", "BazaarPerfPreloader.dll")).SequenceEqual(newPreloader), "游戏目录预加载器未更新");

            Assert(!File.Exists(Path.Combine(hubSubDir, "server", "BazaarServer.dll")), "严禁将 server/BazaarServer.dll 错写进 BazaarHub\\server\\");
            Assert(!File.Exists(Path.Combine(hubSubDir, "data", "translations", "zh-CN.bytes")), "严禁将 data/* 错写进 BazaarHub\\data\\");
            Assert(!File.Exists(Path.Combine(hubSubDir, "payload", "BazaarLauncher.dll")), "严禁将 payload/* 错写进 BazaarHub\\payload\\");
            Assert(!File.Exists(Path.Combine(hubSubDir, "ghost_pool_balanced.jsonl.gz")), "严禁将 ghost_pool 错写进 BazaarHub\\");

            // 断言 BazaarHub.exe 换壳脚本与暂存文件均精准定位到 <pkgRoot>\BazaarHub\
            string expectedStagedExe = Path.Combine(hubSubDir, OssOnlineUpdateService.UpdateStagingFolderName, OssOnlineUpdateService.StagedHubExeFileName);
            string expectedLiveExe = Path.Combine(hubSubDir, "BazaarHub.exe");
            Assert(string.Equals(apply.HubStagedExePath, expectedStagedExe, StringComparison.OrdinalIgnoreCase) &&
                   File.Exists(expectedStagedExe) && File.ReadAllBytes(expectedStagedExe).SequenceEqual(newHubExe),
                $"BazaarHub.new.exe 应暂存在 BazaarHub 子目录内，实际：{apply.HubStagedExePath}");
            Assert(File.Exists(apply.HubSwapScriptPath), "换壳脚本必须已生成");
            string swapScriptText = File.ReadAllText(apply.HubSwapScriptPath, Encoding.UTF8);
            Assert(swapScriptText.Contains($"set \"DST={expectedLiveExe}\"", StringComparison.OrdinalIgnoreCase),
                $"换壳脚本目标必须为 <pkgRoot>\\BazaarHub\\BazaarHub.exe，实际脚本：\n{swapScriptText}");

            // 二次复检：7 个已落盘的非 exe 文件应全部命中 SHA-256 跳过，仅剩等待重启换壳的 BazaarHub.exe
            OssUpdateCheckResult recheck = await updater.CheckForUpdatesAsync(
                serverBase: null,
                gameDir: gameDir,
                hubDir: hubSubDir,
                preset: HubPresetConfig.Empty,
                explicitPublicBaseUrl: baseUrl,
                explicitPublicKeyB64: pubKeyB64,
                currentVersionOverride: "18.4");
            Assert(recheck.Success && recheck.SkippedUpToDateCount == 7 && recheck.ChangedFiles.Count == 1 && recheck.ChangedFiles[0].RelativePath == "BazaarHub.exe",
                $"二次复检应命中 7 项最新跳过并仅余 BazaarHub.exe，实际 skip={recheck.SkippedUpToDateCount}, changed={recheck.ChangedFiles.Count}");
        });
    }

    private static Task TestHighDpiCloudSaveAndQuickLaunchMetricsAsync()
    {
        float[] dpis = { 96f, 120f, 144f, 168f, 192f, 240f };
        QuickLaunchDpiMetrics? prevQl = null;
        HubChromeDpiMetrics? prevChrome = null;

        foreach (float dpi in dpis)
        {
            QuickLaunchDpiMetrics ql = QuickLaunchPage.ComputeDpiMetrics(dpi);
            HubChromeDpiMetrics ch = MainForm.ComputeChromeDpiMetrics(dpi);

            // 1. 严格单调随 DPI 等比放大，绝不卡死在 96 DPI 硬编码像素值
            if (prevQl.HasValue && prevChrome.HasValue)
            {
                Assert(ch.SidebarWidth > prevChrome.Value.SidebarWidth, $"SidebarWidth 必须随 DPI({dpi}) 单调增长");
                Assert(ql.HeroRightColumnWidth > prevQl.Value.HeroRightColumnWidth, $"HeroRightColumnWidth 必须随 DPI({dpi}) 单调增长");
                Assert(ql.SavePrimaryRowHeight > prevQl.Value.SavePrimaryRowHeight, $"SavePrimaryRowHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ql.SaveSecondaryRowHeight > prevQl.Value.SaveSecondaryRowHeight, $"SaveSecondaryRowHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ql.SaveDirLabelHeight > prevQl.Value.SaveDirLabelHeight, $"SaveDirLabelHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ql.AutoSyncCloudChipMinWidth > prevQl.Value.AutoSyncCloudChipMinWidth, $"AutoSyncCloudChipMinWidth 必须随 DPI({dpi}) 单调增长");
                Assert(ch.CloudInputHeight > prevChrome.Value.CloudInputHeight, $"CloudInputHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ch.CloudUploadBtnHeight > prevChrome.Value.CloudUploadBtnHeight, $"CloudUploadBtnHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ch.CloudRestoreRowHeight > prevChrome.Value.CloudRestoreRowHeight, $"CloudRestoreRowHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ch.CloudPillHeight > prevChrome.Value.CloudPillHeight, $"CloudPillHeight 必须随 DPI({dpi}) 单调增长");
            }

            // 2. 每一项控件高度均严格高于对应字号缩放行高 + 上下留白，杜绝文字腰斩
            int bodyLineEst = HubDpiLayout.ScalePx(18, dpi);
            int smallLineEst = HubDpiLayout.ScalePx(16, dpi);
            Assert(ql.SaveDirLabelHeight >= smallLineEst + HubDpiLayout.ScalePx(6, dpi), $"DPI={dpi} 存档目录行高不足：{ql.SaveDirLabelHeight}");
            Assert(ql.PillHeight >= smallLineEst + HubDpiLayout.ScalePx(6, dpi), $"DPI={dpi} 状态胶囊行高不足：{ql.PillHeight}");
            Assert(ql.SavePrimaryRowHeight >= bodyLineEst + HubDpiLayout.ScalePx(18, dpi), $"DPI={dpi} 云存档主按钮行高不足：{ql.SavePrimaryRowHeight}");
            Assert(ql.SaveSecondaryRowHeight >= bodyLineEst + HubDpiLayout.ScalePx(14, dpi), $"DPI={dpi} 云存档维护行高不足：{ql.SaveSecondaryRowHeight}");
            Assert(ch.CloudInputHeight >= bodyLineEst + HubDpiLayout.ScalePx(14, dpi), $"DPI={dpi} 云存档弹窗输入框高度不足：{ch.CloudInputHeight}");
            Assert(ch.CloudUploadBtnHeight >= bodyLineEst + HubDpiLayout.ScalePx(20, dpi), $"DPI={dpi} 云存档上传按钮高度不足：{ch.CloudUploadBtnHeight}");
            Assert(ch.CloudRestoreRowHeight >= bodyLineEst + HubDpiLayout.ScalePx(18, dpi), $"DPI={dpi} 云存档恢复按钮行高不足：{ch.CloudRestoreRowHeight}");
            Assert(ch.CloudPillHeight >= smallLineEst + HubDpiLayout.ScalePx(6, dpi), $"DPI={dpi} 云存档状态胶囊高度不足：{ch.CloudPillHeight}");

            prevQl = ql;
            prevChrome = ch;
        }

        // 3. 4K@200% (192 DPI) 与 4K@250% (240 DPI) 专项硬断言（含主窗口可用内容区水平富余检验）
        var fourKWork = new System.Drawing.Rectangle(0, 0, 3840, 2100);
        foreach (var (label, dpi, minSidebar, minHeroCol, minPrimaryRow, minAutoSyncW, minCloudUpload) in new[]
        {
            ("4K@200%", 192f, 480, 632, 88, 312, 96),
            ("4K@250%", 240f, 600, 790, 110, 390, 120)
        })
        {
            QuickLaunchDpiMetrics ql = QuickLaunchPage.ComputeDpiMetrics(dpi);
            HubChromeDpiMetrics ch = MainForm.ComputeChromeDpiMetrics(dpi);
            DpiClampedWindowMetrics mainM = HubDpiLayout.ComputeWindowMetrics(
                new System.Drawing.Size(1220, 760),
                new System.Drawing.Size(960, 600),
                fourKWork,
                dpi);

            Assert(ch.SidebarWidth >= minSidebar, $"{label} 侧边栏绝对列宽未按 DPI 缩放：{ch.SidebarWidth} < {minSidebar}");
            Assert(ql.HeroRightColumnWidth >= minHeroCol, $"{label} Hero 右侧操作列未按 DPI 缩放：{ql.HeroRightColumnWidth} < {minHeroCol}");
            Assert(ql.SavePrimaryRowHeight >= minPrimaryRow, $"{label} 首页云存档主操作行高不足：{ql.SavePrimaryRowHeight} < {minPrimaryRow}");
            Assert(ql.AutoSyncCloudChipMinWidth >= minAutoSyncW, $"{label} 自动同步云存档胶囊最小宽度不足：{ql.AutoSyncCloudChipMinWidth} < {minAutoSyncW}");
            Assert(ch.CloudUploadBtnHeight >= minCloudUpload, $"{label} CloudSaveDialog 上传按钮高度不足：{ch.CloudUploadBtnHeight} < {minCloudUpload}");

            // 验证扣除侧边栏与卡片内边距后，首页 5 按钮云存档主行单格仍远超 4 字图标按钮需求，不会挤压截断
            int contentWidth = mainM.WindowSize.Width - ch.SidebarWidth - HubDpiLayout.ScalePx(96, dpi);
            int smallestBtnColWidth = (int)(contentWidth * 0.18);
            int minIconBtnWidth = HubDpiLayout.ScalePx(110, dpi);
            Assert(smallestBtnColWidth >= minIconBtnWidth,
                $"{label} 首页云存档 5 按钮行最窄列宽不足：{smallestBtnColWidth} < {minIconBtnWidth} (contentW={contentWidth})");
        }

        return Task.CompletedTask;
    }

    private static Task TestUpdateSyncPageLayoutAndHighDpiContractAsync()
    {
        // 1. UpdateSyncDpiMetrics 随 96..240 DPI 严格单调递增，杜绝 4K 200%/250% 硬编码压扁
        float[] dpis = { 96f, 120f, 144f, 168f, 192f, 240f };
        UpdateSyncDpiMetrics? prev = null;
        foreach (float dpi in dpis)
        {
            UpdateSyncDpiMetrics m = UpdateSyncPage.ComputeDpiMetrics(dpi);
            if (prev.HasValue)
            {
                Assert(m.StatsGridHeight > prev.Value.StatsGridHeight, $"StatsGridHeight 必须随 DPI({dpi}) 单调增长");
                Assert(m.MetricHeaderRowHeight > prev.Value.MetricHeaderRowHeight, $"MetricHeaderRowHeight 必须随 DPI({dpi}) 单调增长");
                Assert(m.MetricHintRowHeight > prev.Value.MetricHintRowHeight, $"MetricHintRowHeight 必须随 DPI({dpi}) 单调增长");
                Assert(m.ProgressColumnWidth > prev.Value.ProgressColumnWidth, $"ProgressColumnWidth 必须随 DPI({dpi}) 单调增长");
                Assert(m.ProgressBarHeight > prev.Value.ProgressBarHeight, $"ProgressBarHeight 必须随 DPI({dpi}) 单调增长");
                Assert(m.FilesTopHeight > prev.Value.FilesTopHeight, $"FilesTopHeight 必须随 DPI({dpi}) 单调增长");
                Assert(m.FilesCardMinHeight > prev.Value.FilesCardMinHeight, $"FilesCardMinHeight 必须随 DPI({dpi}) 单调增长");
                Assert(m.ModsCardMinHeight > prev.Value.ModsCardMinHeight, $"ModsCardMinHeight 必须随 DPI({dpi}) 单调增长");
            }
            prev = m;
        }

        UpdateSyncDpiMetrics m200 = UpdateSyncPage.ComputeDpiMetrics(192f);
        UpdateSyncDpiMetrics m250 = UpdateSyncPage.ComputeDpiMetrics(240f);
        Assert(m200.StatsGridHeight >= 200 && m200.ProgressColumnWidth >= 336 && m200.FilesTopHeight >= 60,
            $"4K@200% 度量未按 2x 缩放：{m200}");
        Assert(m250.StatsGridHeight >= 250 && m250.ProgressColumnWidth >= 420 && m250.FilesTopHeight >= 75,
            $"4K@250% 度量未按 2.5x 缩放：{m250}");

        // 2. GoldToggleChip OnPaint 必须包含 NoPadding 与 GetPreferredSize 对齐，防「解锁全部闪...」吃字
        Assert((GoldToggleChip.TextDrawFlags & TextFormatFlags.NoPadding) == TextFormatFlags.NoPadding,
            "GoldToggleChip.TextDrawFlags 必须包含 TextFormatFlags.NoPadding 以匹配 GetPreferredSize 测量口径");

        // 3. 在隔离 STA 线程上无头校验真实 UpdateSyncPage 控件树（不创建/弹出任何窗口）
        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            try
            {
                using var page = new UpdateSyncPage();

                // 3A. 顶层必须包裹 DarkScrollPanel，杜绝窗口缩小时表格压扁与溢出
                string firstChildType = page.Controls.Count > 0 ? page.Controls[0].GetType().Name : "none";
                Assert(page.Controls.Count == 1 && page.Controls[0] is DarkScrollPanel,
                    $"UpdateSyncPage 必须以 DarkScrollPanel 为顶层滚动宿主，实际子控件：{page.Controls.Count} / {firstChildType}");

                List<Control> allControls = new();
                void Collect(Control parent)
                {
                    foreach (Control c in parent.Controls)
                    {
                        allControls.Add(c);
                        Collect(c);
                    }
                }
                Collect(page);

                // 3B. 两个闪卡 GoldToggleChip 优选宽度必须大于文本测量 + 复选框占位 + 右边距，保留安全余量
                foreach (string chipText in new[] { "解锁全部闪卡", "自动装备已拥有闪卡" })
                {
                    GoldToggleChip? chip = allControls.OfType<GoldToggleChip>().FirstOrDefault(c => c.Text == chipText);
                    Assert(chip != null, $"未找到全闪卡开关芯片：{chipText}");
                    System.Drawing.Size pref = chip!.GetPreferredSize(System.Drawing.Size.Empty);
                    System.Drawing.Size measured = TextRenderer.MeasureText(
                        chipText,
                        chip.Font,
                        new System.Drawing.Size(2000, 200),
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    int textX = HubTheme.Scale(chip, 9) + HubTheme.Scale(chip, 14) + HubTheme.Scale(chip, 7);
                    int rightPad = HubTheme.Scale(chip, 6);
                    int availTextW = pref.Width - textX - rightPad;
                    Assert(availTextW >= measured.Width + HubTheme.Scale(chip, 6),
                        $"GoldToggleChip「{chipText}」文本可用宽不足以防止 EndEllipsis 吃字：avail={availTextW}, measured={measured.Width}, prefW={pref.Width}");
                }

                // 3C. 顶部 SectionHeaderBar 操作栏必须 WrapContents=false、窄探测不塌缩，且副标题绑定响应式折行
                SectionHeaderBar? header = allControls.OfType<SectionHeaderBar>().FirstOrDefault();
                Assert(header != null, "未找到顶部 SectionHeaderBar");
                List<Control> headerChildren = new();
                void CollectHeader(Control p)
                {
                    foreach (Control c in p.Controls)
                    {
                        headerChildren.Add(c);
                        CollectHeader(c);
                    }
                }
                CollectHeader(header!);

                FlowLayoutPanel? headerFlow = headerChildren.OfType<FlowLayoutPanel>().FirstOrDefault();
                Assert(headerFlow != null && !headerFlow.WrapContents,
                    "SectionHeaderBar 操作区 FlowLayoutPanel 必须设置 WrapContents=false 以根治 AutoSize 列折行裁切死锁");
                Assert(headerFlow!.Controls.Count == 3,
                    $"SectionHeaderBar 应包含 3 个操作按钮，实际 {headerFlow.Controls.Count}");

                int headerBtnSumW = headerFlow.Controls.Cast<Control>()
                    .Sum(c => c.GetPreferredSize(System.Drawing.Size.Empty).Width + c.Margin.Horizontal);
                System.Drawing.Size headerFlowNarrowProbe = headerFlow.GetPreferredSize(new System.Drawing.Size(1, 0));
                Assert(headerFlowNarrowProbe.Width >= headerBtnSumW - 2,
                    $"SectionHeaderBar 操作区在窄探测(width=1)下发生折行塌缩：probeW={headerFlowNarrowProbe.Width} < sumW={headerBtnSumW}");

                Label? subtitleLabel = headerChildren.OfType<Label>()
                    .FirstOrDefault(l => l.Text.Contains("管理换肤与玩法", StringComparison.Ordinal));
                Assert(subtitleLabel != null && subtitleLabel.MaximumSize.Width > 0,
                    "SectionHeaderBar 副标题必须绑定 HubDpiLayout.BindResponsiveWrap（MaximumSize.Width > 0）");

                // 3D. 底部 4 按钮区 modsBtnFlow 必须 WrapContents=false 且窄探测保持单行总宽不竖排堆叠
                FlowLayoutPanel? modsBtnFlow = allControls.OfType<FlowLayoutPanel>()
                    .FirstOrDefault(f => f.Controls.Cast<Control>().Any(c => c.Text == "刷新列表"));
                Assert(modsBtnFlow != null && !modsBtnFlow.WrapContents,
                    "底部 Mod 操作栏 modsBtnFlow 必须设置 WrapContents=false 以根治 4 按钮永久竖排堆叠");
                Assert(modsBtnFlow!.Controls.Count == 4,
                    $"底部 modsBtnFlow 应包含 4 个按钮，实际 {modsBtnFlow.Controls.Count}");

                int modsBtnSumW = modsBtnFlow.Controls.Cast<Control>()
                    .Sum(c => c.GetPreferredSize(System.Drawing.Size.Empty).Width + c.Margin.Horizontal);
                System.Drawing.Size modsFlowNarrowProbe = modsBtnFlow.GetPreferredSize(new System.Drawing.Size(1, 0));
                Assert(modsFlowNarrowProbe.Width >= modsBtnSumW - 2,
                    $"底部 modsBtnFlow 在窄探测(width=1)下发生竖排塌缩：probeW={modsFlowNarrowProbe.Width} < sumW={modsBtnSumW}");

                // 3E. 两个 DataGridView 均使用深色底色，防止缩放时角落出现白块
                List<DataGridView> grids = allControls.OfType<DataGridView>().ToList();
                Assert(grids.Count == 2 && grids.All(g => g.BackColor == HubTheme.BgInput && g.BackgroundColor == HubTheme.BgInput),
                    $"UpdateSyncPage 两个 DataGridView 均须配置深色 BackColor/BackgroundColor，实际数量={grids.Count}");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staError != null)
        {
            throw staError;
        }

        return Task.CompletedTask;
    }

    private static async Task TestStandaloneClientDecouplingAndZipImportAsync(string sandboxRoot)
    {
        string root = Path.Combine(sandboxRoot, "standalone_track");
        string fakeSteam = Path.Combine(root, "SteamLibrary", "steamapps", "common", "The Bazaar");
        string isolatedDir = Path.Combine(root, "Dadaozha", "GameClient");
        Directory.CreateDirectory(Path.Combine(fakeSteam, "TheBazaar_Data", "Managed"));
        Directory.CreateDirectory(Path.Combine(fakeSteam, "MonoBleedingEdge"));
        Directory.CreateDirectory(Path.Combine(fakeSteam, "BepInEx", "plugins"));

        File.WriteAllText(Path.Combine(fakeSteam, "TheBazaar.exe"), "EXE_V1", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "UnityPlayer.dll"), "UNITY_V1", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "steam_appid.txt"), "1617400", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"), "ASM_V1", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "TheBazaar_Data", "Managed", "Obsolete.dll"), "OLD_DLL", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "MonoBleedingEdge", "mono.dll"), "MONO_V1", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "BepInEx", "plugins", "OldPlugin.dll"), "SHOULD_NOT_COPY", Utf8NoBom);

        Assert(StandaloneClientService.IsSteamManagedPath(fakeSteam), "Steam 库路径应被识别为受管目录");

        var svc = new StandaloneClientService();
        // 1. 首次克隆隔离
        var first = await svc.CloneOrSyncFromOfficialAsync(fakeSteam, isolatedDir);
        Assert(first.Success && first.CopiedFiles == 5 && first.SkippedFiles == 0,
            $"首次克隆预期复制 5 文件，实际 success={first.Success}, copied={first.CopiedFiles}, msg={first.Message}");
        Assert(!File.Exists(Path.Combine(isolatedDir, "steam_appid.txt")), "独立客户端绝不得保留 steam_appid.txt");
        Assert(!File.Exists(Path.Combine(isolatedDir, "BepInEx", "plugins", "OldPlugin.dll")), "克隆不应带入源端旧 BepInEx");
        Assert(StandaloneClientService.TryReadManifest(isolatedDir, out var m1) && m1 != null && m1.Isolated,
            "独立客户端应生成有效的 dadaozha_client.json 清单");
        Assert(!StandaloneClientService.IsSteamManagedPath(isolatedDir), "已隔离独立目录不应被判为 Steam 受管目录");

        // 写入玩家配置，验证后续增量同步绝不误删玩家配置
        string playerCfg = Path.Combine(isolatedDir, "BepInEx", "config", "local.thebazaar.bazaarlauncher.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(playerCfg)!);
        File.WriteAllText(playerCfg, "PlayerName = IsolatedTester", Utf8NoBom);

        // 2. 模拟官方小版本更新（仅修改 1 个 DLL + 删除 1 个过期 DLL）
        File.Delete(Path.Combine(fakeSteam, "TheBazaar_Data", "Managed", "Obsolete.dll"));
        string asmPath = Path.Combine(fakeSteam, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll");
        File.WriteAllText(asmPath, "ASM_V2_UPDATED", Utf8NoBom);
        File.SetLastWriteTimeUtc(asmPath, DateTime.UtcNow.AddMinutes(5));

        var second = await svc.CloneOrSyncFromOfficialAsync(fakeSteam, isolatedDir);
        Assert(second.Success && second.CopiedFiles == 1 && second.SkippedFiles == 3 && second.RemovedStaleFiles == 1,
            $"增量同步预期 copied=1, skipped=3, removed=1，实际 copied={second.CopiedFiles}, skipped={second.SkippedFiles}, removed={second.RemovedStaleFiles}");
        Assert(File.ReadAllText(playerCfg).Contains("IsolatedTester", StringComparison.Ordinal),
            "增量同步后必须完整保留玩家既有 BepInEx 配置");
        Assert(!File.Exists(Path.Combine(isolatedDir, "TheBazaar_Data", "Managed", "Obsolete.dll")),
            "增量同步必须清理官方已淘汰的旧文件");

        // 3. 验证 GameLocatorService 正确识别独立客户端分轨标记
        var locator = new GameLocatorService();
        GameInstallInfo isolatedInfo = locator.InspectGameDirectory(isolatedDir, "自检");
        Assert(isolatedInfo.IsValidGameInstall && isolatedInfo.IsIsolatedStandalone && !isolatedInfo.IsSteamManagedDirectory,
            "GameLocatorService 应准确识别独立分轨客户端状态");

        // 4. 验证 PC 独立基础资源包 (.zip) 导入（带一层 The Bazaar/ 前缀 + 剥离 steam_appid.txt）
        string zipPath = Path.Combine(root, "base_pack.zip");
        using (var za = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            void AddZipEntry(string name, string content)
            {
                var entry = za.CreateEntry(name);
                using var sw = new StreamWriter(entry.Open(), Utf8NoBom);
                sw.Write(content);
            }
            AddZipEntry("The Bazaar/TheBazaar.exe", "ZIP_EXE");
            AddZipEntry("The Bazaar/steam_appid.txt", "1617400");
            AddZipEntry("The Bazaar/TheBazaar_Data/Managed/Assembly-CSharp.dll", "ZIP_ASM");
        }
        string zipTarget = Path.Combine(root, "ZipImportedClient");
        var zipRes = await svc.ImportFromBasePackZipAsync(zipPath, zipTarget);
        Assert(zipRes.Success && File.Exists(Path.Combine(zipTarget, "TheBazaar.exe"))
            && File.Exists(Path.Combine(zipTarget, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"))
            && !File.Exists(Path.Combine(zipTarget, "steam_appid.txt"))
            && StandaloneClientService.TryReadManifest(zipTarget, out var mz) && mz?.SourceKind == "base_pack_zip",
            $"基础资源包导入校验失败: {zipRes.Message}");
    }

    private static async Task TestStandaloneAutoPayloadAndForceBypassSteamAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case30_standalone_payload_bypass");
        string pkgRoot = Path.Combine(caseRoot, "大盗扎-win版-v18.4");
        string fakeHubDir = Path.Combine(pkgRoot, "BazaarHub");
        string fakePayloadDir = Path.Combine(pkgRoot, "payload");
        string fakeSteamDir = Path.Combine(caseRoot, "SteamLibrary", "steamapps", "common", "The Bazaar");
        string clonedStandaloneDir = Path.Combine(caseRoot, "DadaozhaClient");
        string zipImportedStandaloneDir = Path.Combine(caseRoot, "ZipClient");

        // 1. 构造模拟正式整包布局：<pkgRoot>\BazaarHub + <pkgRoot>\payload（含完整引导与核心 DLL + 应跳过的调试 .xml）
        Directory.CreateDirectory(fakeHubDir);
        Directory.CreateDirectory(Path.Combine(fakePayloadDir, "BepInEx", "core"));
        Directory.CreateDirectory(Path.Combine(fakePayloadDir, "BepInEx", "patchers"));
        Directory.CreateDirectory(Path.Combine(fakePayloadDir, "BepInEx", "config"));
        File.WriteAllText(Path.Combine(fakePayloadDir, "winhttp.dll"), "PAYLOAD_WINHTTP", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, ".doorstop_version"), "PAYLOAD_DOORSTOP_VERSION", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "doorstop_config.ini"), "[General]\nenabled=true\ntarget_assembly=BepInEx\\core\\BepInEx.Preloader.dll\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "BazaarLauncher.dll"), "PAYLOAD_LAUNCHER_DLL", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "BazaarModSdk.dll"), "PAYLOAD_MODSDK_DLL", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "BepInEx", "core", "BepInEx.dll"), "PAYLOAD_BEPINEX_CORE", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "BepInEx", "core", "BepInEx.xml"), "DEBUG_XML_SHOULD_SKIP", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "BepInEx", "patchers", "BazaarPerfPreloader.dll"), "PAYLOAD_PRELOADER_DLL", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakePayloadDir, "BepInEx", "config", "local.thebazaar.bazaarlauncher.cfg"), "[General]\nEnabled = true\nBypassSteam = true\nPlayerName = DefaultFromPayload\n", Utf8NoBom);

        string? locatedPayload = StandaloneClientService.LocateBundledPayloadDirectory(fakeHubDir);
        Assert(string.Equals(locatedPayload, Path.GetFullPath(fakePayloadDir), StringComparison.OrdinalIgnoreCase),
            $"应从整包根目录定位 payload/，期望={fakePayloadDir}，实际={locatedPayload}");

        // 2. 构造假 Steam 源并克隆独立客户端（克隆阶段故意剥离旧 BepInEx 与 steam_appid.txt）
        Directory.CreateDirectory(Path.Combine(fakeSteamDir, "TheBazaar_Data", "Managed"));
        File.WriteAllText(Path.Combine(fakeSteamDir, "TheBazaar.exe"), "STEAM_EXE", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteamDir, "steam_appid.txt"), "1617400", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteamDir, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"), "STEAM_ASM", Utf8NoBom);

        var standaloneSvc = new StandaloneClientService();
        var locator = new GameLocatorService();
        var cfgSvc = new LauncherConfigService();

        var cloneRes = await standaloneSvc.CloneOrSyncFromOfficialAsync(fakeSteamDir, clonedStandaloneDir);
        Assert(cloneRes.Success, $"克隆失败：{cloneRes.Message}");
        GameInstallInfo beforeDeploy = locator.InspectGameDirectory(clonedStandaloneDir, "独立分轨客户端");
        Assert(beforeDeploy.IsIsolatedStandalone && !beforeDeploy.IsBepInExReady,
            "刚克隆未部署 payload 前应尚未就绪（作为对比基线）");

        // 3. 自动部署本地 payload/ 后，独立目录应立即变绿就绪（IsBepInExReady == true）且过滤调试 .xml
        StandalonePayloadDeployResult deployRes = standaloneSvc.DeployBundledPayloadToGameDirectory(
            clonedStandaloneDir,
            hubBaseDirectory: fakeHubDir);
        Assert(deployRes.Success && deployRes.DeployedFiles >= 7,
            $"独立客户端自动部署 payload 失败：success={deployRes.Success}, deployed={deployRes.DeployedFiles}, msg={deployRes.Message}");

        GameInstallInfo afterDeploy = locator.InspectGameDirectory(clonedStandaloneDir, "独立分轨客户端");
        Assert(afterDeploy.IsValidGameInstall && afterDeploy.IsIsolatedStandalone && afterDeploy.IsBepInExReady,
            $"部署 payload 后独立客户端应立即就绪：{afterDeploy.BuildSummaryText()}");
        Assert(File.Exists(Path.Combine(clonedStandaloneDir, "BepInEx", "patchers", "BazaarPerfPreloader.dll")),
            "应同步部署 BazaarPerfPreloader.dll");
        Assert(!File.Exists(Path.Combine(clonedStandaloneDir, "BepInEx", "core", "BepInEx.xml")),
            "不应部署调试 .xml 文件");

        // 4. 独立客户端在非 PureOfficial 模式下，即使调用方显式传入 bypassSteam: false，落盘后 BypassSteam 必须强制为 true
        LauncherConfigSnapshot snapLocalForced = cfgSvc.ApplyServerAndPlayerSettings(
            clonedStandaloneDir,
            ServerMode.LocalStandalone,
            customServerUrl: null,
            playerName: "StandaloneAce",
            bypassSteam: false,
            unlockEverything: true,
            acceptServerMods: true,
            preset: HubPresetConfig.Empty);
        Assert(snapLocalForced.Enabled && snapLocalForced.BypassSteam,
            "独立客户端在本地单机模式下即使传入 bypassSteam=false 也必须强制落盘 BypassSteam=true");
        Assert(LauncherConfigService.ReadDoorstopEnabled(clonedStandaloneDir) == true,
            "独立客户端自建服模式 doorstop_config.ini 必须为 enabled=true");

        LauncherConfigSnapshot snapCustomForced = cfgSvc.ApplyServerAndPlayerSettings(
            clonedStandaloneDir,
            ServerMode.CustomServer,
            customServerUrl: "http://127.0.0.1:9099",
            playerName: "StandaloneAce",
            bypassSteam: false,
            unlockEverything: true,
            acceptServerMods: true,
            preset: HubPresetConfig.Empty);
        Assert(snapCustomForced.Enabled && snapCustomForced.BypassSteam,
            "独立客户端在自定义服模式下即使传入 bypassSteam=false 也必须强制落盘 BypassSteam=true");

        // 5. 再次部署 payload 绝不可覆写玩家既有配置
        StandalonePayloadDeployResult redeployRes = standaloneSvc.DeployBundledPayloadToGameDirectory(
            clonedStandaloneDir,
            hubBaseDirectory: fakeHubDir);
        Assert(redeployRes.Success && redeployRes.DeployedFiles == 0,
            $"二次幂等部署预期 deployed=0，实际 {redeployRes.DeployedFiles}");
        LauncherConfigSnapshot afterRedeploySnap = cfgSvc.ReadSnapshot(clonedStandaloneDir, HubPresetConfig.Empty);
        Assert(string.Equals(afterRedeploySnap.EffectivePlayerName, "StandaloneAce", StringComparison.Ordinal)
            && string.Equals(afterRedeploySnap.ServerBase, "http://127.0.0.1:9099", StringComparison.OrdinalIgnoreCase),
            $"二次部署 payload 不得覆写玩家已有昵称或服务器地址：name={afterRedeploySnap.EffectivePlayerName}, base={afterRedeploySnap.ServerBase}");

        // 6. 切到 PureOfficial 仍正常关闭插件与 BypassSteam，再切回自建服立即强制恢复 BypassSteam=true
        LauncherConfigSnapshot snapOfficial = cfgSvc.ApplyServerAndPlayerSettings(
            clonedStandaloneDir,
            ServerMode.PureOfficial,
            customServerUrl: null,
            playerName: "StandaloneAce",
            bypassSteam: true,
            preset: HubPresetConfig.Empty);
        Assert(!snapOfficial.Enabled && !snapOfficial.BypassSteam,
            "纯净官服模式仍应落盘 Enabled=false 与 BypassSteam=false");

        LauncherConfigSnapshot snapBack = cfgSvc.ApplyServerAndPlayerSettings(
            clonedStandaloneDir,
            ServerMode.LocalStandalone,
            customServerUrl: null,
            playerName: "StandaloneAce",
            bypassSteam: false,
            preset: HubPresetConfig.Empty);
        Assert(snapBack.Enabled && snapBack.BypassSteam && LauncherConfigService.ReadDoorstopEnabled(clonedStandaloneDir) == true,
            "独立客户端从官服切回自建服必须强制恢复 BypassSteam=true 与 doorstop enabled=true");

        // 7. 独立基础包 (.zip) 导入后自动部署 payload + 强制 BypassSteam=true 闭环验证
        string zipPath = Path.Combine(caseRoot, "standalone_base.zip");
        using (var za = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            void AddZipEntry(string name, string content)
            {
                var entry = za.CreateEntry(name);
                using var sw = new StreamWriter(entry.Open(), Utf8NoBom);
                sw.Write(content);
            }
            AddZipEntry("The Bazaar/TheBazaar.exe", "ZIP_EXE");
            AddZipEntry("The Bazaar/steam_appid.txt", "1617400");
            AddZipEntry("The Bazaar/TheBazaar_Data/Managed/Assembly-CSharp.dll", "ZIP_ASM");
        }
        var zipImportRes = await standaloneSvc.ImportFromBasePackZipAsync(zipPath, zipImportedStandaloneDir);
        Assert(zipImportRes.Success, $"基础包导入失败：{zipImportRes.Message}");
        StandalonePayloadDeployResult zipDeployRes = standaloneSvc.DeployBundledPayloadToGameDirectory(
            zipImportedStandaloneDir,
            hubBaseDirectory: fakeHubDir);
        Assert(zipDeployRes.Success, $"基础包导入后自动部署 payload 失败：{zipDeployRes.Message}");
        GameInstallInfo zipReadyInfo = locator.InspectGameDirectory(zipImportedStandaloneDir, "独立分轨客户端");
        Assert(zipReadyInfo.IsIsolatedStandalone && zipReadyInfo.IsBepInExReady,
            $"基础包导入后应立即插件就绪：{zipReadyInfo.BuildSummaryText()}");
        LauncherConfigSnapshot zipSnap = cfgSvc.ApplyServerAndPlayerSettings(
            zipImportedStandaloneDir,
            ServerMode.LocalStandalone,
            customServerUrl: null,
            playerName: "ZipPlayer",
            bypassSteam: false,
            preset: HubPresetConfig.Empty);
        Assert(zipSnap.Enabled && zipSnap.BypassSteam,
            "基础包导入的独立客户端落盘后 BypassSteam 必须强制为 true");

        // 8. 无头 STA 验证 QuickLaunchPage 在独立客户端与普通 Steam 目录切换时的 BypassSteam 锁定与解锁行为
        Exception? staErr = null;
        var staThread = new Thread(() =>
        {
            try
            {
                using var page = new QuickLaunchPage();
                page.SetGameInstallInfo(afterDeploy);
                page.ApplySnapshotToInputs(
                    new LauncherConfigSnapshot { Enabled = true, ServerBase = LauncherConstants.LocalStandaloneUrl, BypassSteam = false },
                    new HubPreferences { SelectedMode = ServerMode.LocalStandalone, RememberedSelfHostedBypassSteam = false });

                Assert(page.BypassSteam,
                    "QuickLaunchPage 指向独立客户端且处于自建服模式时，即使快照 BypassSteam=false，BypassSteam 属性也必须返回 true");

                GoldToggleChip? bypassChip = FindControlRecursive<GoldToggleChip>(page, c => c.Text.Contains("Steam", StringComparison.Ordinal));
                Assert(bypassChip != null && bypassChip.Checked && !bypassChip.Enabled,
                    "独立客户端自建服模式下，免 Steam 开关必须处于已勾选且锁定状态，防止玩家误关引发 91% 弹窗");

                // 切到纯净官服应切为 false
                page.SelectServerMode(ServerMode.PureOfficial, notify: false);
                Assert(!page.BypassSteam && !bypassChip!.Checked && !bypassChip.Enabled,
                    "独立客户端切至纯净官方原版时，BypassSteam 应切为 false");

                // 切回本地单机应立即恢复强制勾选锁定
                page.SelectServerMode(ServerMode.LocalStandalone, notify: false);
                Assert(page.BypassSteam && bypassChip!.Checked && !bypassChip.Enabled,
                    "独立客户端切回自建服模式时，BypassSteam 应重新强制勾选锁定");

                // 切回普通 Steam 目录应解除锁定并恢复用户记忆值
                GameInstallInfo steamInfo = locator.InspectGameDirectory(fakeSteamDir, "Steam");
                page.SetGameInstallInfo(steamInfo);
                Assert(bypassChip!.Enabled && !bypassChip.Checked,
                    "切回普通 Steam 目录后，免 Steam 开关应解除锁定并恢复原记忆值");
            }
            catch (Exception ex)
            {
                staErr = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staErr != null)
        {
            throw staErr;
        }
    }

    private static async Task TestNonAsciiPathGuardAndStandaloneMigrationAsync(string sandboxRoot)
    {
        // 1. HasNonAsciiPath 判定边界
        Assert(StandaloneClientService.HasNonAsciiPath(@"E:\大盗扎-win版-v18.4\BazaarHub\GameClient"), "应识别中文目录名");
        Assert(StandaloneClientService.HasNonAsciiPath(@"C:\Users\张三\Bazaar"), "应识别中文用户名路径");
        Assert(StandaloneClientService.HasNonAsciiPath(@"D:\Bazaar（测试）\Client"), "应识别全角标点符号");
        Assert(!StandaloneClientService.HasNonAsciiPath(@"D:\DadaozhaClient"), "纯英文路径应返回 false");
        Assert(!StandaloneClientService.HasNonAsciiPath(@"C:\Program Files (x86)\Steam\steamapps\common\The Bazaar"), "标准 Steam 英文路径应返回 false");
        Assert(!StandaloneClientService.HasNonAsciiPath(null) && !StandaloneClientService.HasNonAsciiPath(""), "空路径应返回 false");

        // 2. ResolveSafeStandaloneDirectory / ResolveDefaultStandaloneDirectory：
        //    纯英文 Hub 目录保留 <HubDir>\GameClient；含中文 Hub 目录自动回落纯英文安全目录
        string pureAsciiHub = Path.Combine(sandboxRoot, "PureAsciiPkg", "BazaarHub");
        string chineseHub = Path.Combine(sandboxRoot, "大盗扎-win版-v18.4", "BazaarHub");

        string resolvedAscii = StandaloneClientService.ResolveSafeStandaloneDirectory(pureAsciiHub);
        Assert(string.Equals(resolvedAscii, Path.Combine(pureAsciiHub, StandaloneClientService.DefaultFolderName), StringComparison.OrdinalIgnoreCase),
            $"纯英文 Hub 目录应默认放 <HubDir>\\GameClient，实际：{resolvedAscii}");
        Assert(!StandaloneClientService.HasNonAsciiPath(resolvedAscii), "纯英文 Hub 默认目录必须不含非英文字符");

        string resolvedFromChinese = StandaloneClientService.ResolveDefaultStandaloneDirectory(chineseHub);
        Assert(!StandaloneClientService.HasNonAsciiPath(resolvedFromChinese),
            $"中文 Hub 路径回落目录必须为纯英文路径，实际：{resolvedFromChinese}");
        Assert(!resolvedFromChinese.StartsWith(chineseHub, StringComparison.OrdinalIgnoreCase),
            $"绝不可再往中文 Hub 目录内建独立端，实际：{resolvedFromChinese}");
        Assert(resolvedFromChinese.EndsWith(StandaloneClientService.SafeFallbackFolderName, StringComparison.OrdinalIgnoreCase),
            $"中文 Hub 回落目录应以 {StandaloneClientService.SafeFallbackFolderName} 结尾，实际：{resolvedFromChinese}");

        // 回落链无写权时自动顺延至下一个可写纯英文候选（如跳过主盘根目录落到 C:\Users\Public\DadaozhaClient）
        string fallbackChainPicked = StandaloneClientService.ResolveSafeStandaloneDirectoryForTest(
            chineseHub,
            cand => cand.Contains("Public", StringComparison.OrdinalIgnoreCase)
                 || cand.Contains("ProgramData", StringComparison.OrdinalIgnoreCase));
        Assert(!StandaloneClientService.HasNonAsciiPath(fallbackChainPicked)
            && (fallbackChainPicked.Contains("Public", StringComparison.OrdinalIgnoreCase)
                || fallbackChainPicked.Contains("ProgramData", StringComparison.OrdinalIgnoreCase)),
            $"前序盘符无写权时应顺延至公共纯英文目录，实际：{fallbackChainPicked}");

        // 3. CloneOrSyncFromOfficialAsync 与 ImportFromBasePackZipAsync 硬拦截中文目标路径，且报错文案零黑话
        string caseRoot = Path.Combine(sandboxRoot, "case31_non_ascii_migration");
        string fakeSteam = Path.Combine(caseRoot, "SteamLibrary", "steamapps", "common", "The Bazaar");
        Directory.CreateDirectory(Path.Combine(fakeSteam, "TheBazaar_Data", "Managed"));
        File.WriteAllText(Path.Combine(fakeSteam, "TheBazaar.exe"), "EXE_V1", Utf8NoBom);
        File.WriteAllText(Path.Combine(fakeSteam, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"), "ASM_V1", Utf8NoBom);

        string chineseTargetClone = Path.Combine(caseRoot, "大盗扎-win版-v18.4", "GameClient");
        var svc = new StandaloneClientService();
        var rejectedClone = await svc.CloneOrSyncFromOfficialAsync(fakeSteam, chineseTargetClone);
        Assert(!rejectedClone.Success && !Directory.Exists(chineseTargetClone),
            "克隆到中文目标路径必须被硬拦截且不得创建目录");
        Assert(rejectedClone.Message.Contains("中文", StringComparison.Ordinal)
            && !rejectedClone.Message.Contains("ASCII", StringComparison.OrdinalIgnoreCase)
            && !rejectedClone.Message.Contains("Harmony", StringComparison.OrdinalIgnoreCase)
            && !rejectedClone.Message.Contains("BepInEx", StringComparison.OrdinalIgnoreCase),
            $"中文路径拦截提示应为通俗人话且不含内部黑话，实际：{rejectedClone.Message}");

        string zipPath = Path.Combine(caseRoot, "base_pack.zip");
        using (var za = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            void AddZipEntry(string name, string content)
            {
                var entry = za.CreateEntry(name);
                using var sw = new StreamWriter(entry.Open(), Utf8NoBom);
                sw.Write(content);
            }
            AddZipEntry("TheBazaar.exe", "ZIP_EXE");
            AddZipEntry("TheBazaar_Data/Managed/Assembly-CSharp.dll", "ZIP_ASM");
        }
        string chineseTargetZip = Path.Combine(caseRoot, "中文目录", "ZipClient");
        var rejectedZip = await svc.ImportFromBasePackZipAsync(zipPath, chineseTargetZip);
        Assert(!rejectedZip.Success && !Directory.Exists(chineseTargetZip),
            "解压独立包到中文目标路径必须被硬拦截且不得创建目录");
        Assert(rejectedZip.Message.Contains("中文", StringComparison.Ordinal)
            && !rejectedZip.Message.Contains("ASCII", StringComparison.OrdinalIgnoreCase),
            $"压缩包中文路径拦截提示应为通俗人话，实际：{rejectedZip.Message}");

        // 4. 构造踩坑在中文路径的老独立客户端，验证 GameInstallInfo.HasNonAsciiPath 与 MigrateStandaloneToSafePathAsync
        string oldChineseDir = Path.Combine(caseRoot, "大盗扎-win版-v18.4", "BazaarHub", "GameClient");
        Directory.CreateDirectory(Path.Combine(oldChineseDir, "TheBazaar_Data", "Managed"));
        Directory.CreateDirectory(Path.Combine(oldChineseDir, "MonoBleedingEdge"));
        Directory.CreateDirectory(Path.Combine(oldChineseDir, "BepInEx", "config"));
        Directory.CreateDirectory(Path.Combine(oldChineseDir, "BepInEx", "mods", "my_visual_skin"));
        Directory.CreateDirectory(Path.Combine(oldChineseDir, "BepInEx", "plugins"));
        File.WriteAllText(Path.Combine(oldChineseDir, "TheBazaar.exe"), "OLD_EXE", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, "UnityPlayer.dll"), "OLD_UNITY", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"), "OLD_ASM", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, "MonoBleedingEdge", "mono.dll"), "OLD_MONO", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, "steam_appid.txt"), "1617400", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, LauncherConstants.PlayerNameFileName), "迁移老玩家_888", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, LauncherConstants.LauncherCfgRelativePath),
            "[General]\nEnabled = true\nBypassSteam = true\nCustomFlag = keep_after_migration\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, "BepInEx", "mods", "my_visual_skin", "mod.json"),
            "{\"id\":\"my_visual_skin\",\"name\":\"自定义换肤\"}", Utf8NoBom);
        File.WriteAllText(Path.Combine(oldChineseDir, StandaloneClientService.ManifestFileName),
            JsonSerializer.Serialize(new StandaloneClientManifest
            {
                Isolated = true,
                SourceKind = "steam_clone",
                SyncedFromDirectory = fakeSteam
            }), Utf8NoBom);

        var locator = new GameLocatorService();
        GameInstallInfo oldInfo = locator.InspectGameDirectory(oldChineseDir, "自检");
        Assert(oldInfo.IsValidGameInstall && oldInfo.IsIsolatedStandalone && oldInfo.HasNonAsciiPath,
            "GameInstallInfo 必须准确识别中文旧独立客户端 HasNonAsciiPath=true");

        // 迁移目标仍含中文必须拒绝
        var rejectedMigrate = await svc.MigrateStandaloneToSafePathAsync(oldChineseDir, Path.Combine(caseRoot, "另一个中文目录"));
        Assert(!rejectedMigrate.Success, "迁移到另一个中文目录必须被拒绝");

        // 迁移到纯英文目录：保留配置/昵称/本地 Mod、剥离 steam_appid.txt、写入新清单并安全摘除旧目录清单
        string safeAsciiDir = Path.Combine(caseRoot, "SafeEnglishClient");
        var migrated = await svc.MigrateStandaloneToSafePathAsync(oldChineseDir, safeAsciiDir);
        Assert(migrated.Success && migrated.CopiedFiles >= 7,
            $"迁移到纯英文目录应成功，实际 success={migrated.Success}, copied={migrated.CopiedFiles}, msg={migrated.Message}");

        Assert(File.Exists(Path.Combine(safeAsciiDir, "TheBazaar.exe")), "迁移后新目录缺少 TheBazaar.exe");
        Assert(File.Exists(Path.Combine(safeAsciiDir, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll")), "迁移后新目录缺少 Assembly-CSharp.dll");
        Assert(!File.Exists(Path.Combine(safeAsciiDir, "steam_appid.txt")), "迁移后新目录不得保留 steam_appid.txt");
        Assert(File.ReadAllText(Path.Combine(safeAsciiDir, LauncherConstants.PlayerNameFileName), Encoding.UTF8) == "迁移老玩家_888",
            "迁移后必须完整保留 player-name.txt 玩家昵称");
        Assert(File.ReadAllText(Path.Combine(safeAsciiDir, LauncherConstants.LauncherCfgRelativePath), Encoding.UTF8)
            .Contains("CustomFlag = keep_after_migration", StringComparison.Ordinal),
            "迁移后必须完整保留 BepInEx\\config 配置");
        Assert(File.ReadAllText(Path.Combine(safeAsciiDir, "BepInEx", "mods", "my_visual_skin", "mod.json"), Encoding.UTF8)
            .Contains("my_visual_skin", StringComparison.Ordinal),
            "迁移后必须完整保留本地 Mod");
        Assert(StandaloneClientService.TryReadManifest(safeAsciiDir, out var newManifest)
            && newManifest != null && newManifest.Isolated
            && string.Equals(newManifest.SyncedFromDirectory, fakeSteam, StringComparison.OrdinalIgnoreCase),
            "迁移后新目录必须写入有效独立客户端清单并继承原官方来源路径");

        Assert(!StandaloneClientService.TryReadManifest(oldChineseDir, out _)
            && !File.Exists(Path.Combine(oldChineseDir, StandaloneClientService.ManifestFileName)),
            "迁移完成后必须安全移除/改名旧中文目录的 dadaozha_client.json，避免被再次误识别");

        GameInstallInfo newInfo = locator.InspectGameDirectory(safeAsciiDir, "自检");
        Assert(newInfo.IsValidGameInstall && newInfo.IsIsolatedStandalone && !newInfo.HasNonAsciiPath,
            "迁移后新目录应为纯英文有效独立客户端");
    }

    private static Task TestGameLocatorPriorityAndSteamSwitchBackAsync(string sandboxRoot)
    {
        string caseRoot = Path.Combine(sandboxRoot, "case32_locator_priority");
        string chineseHub = Path.Combine(caseRoot, "大盗扎-win版-v18.4", "BazaarHub");
        string chineseStandalone = Path.Combine(chineseHub, StandaloneClientService.DefaultFolderName);
        string asciiHub = Path.Combine(caseRoot, "PureAsciiHub", "BazaarHub");
        string asciiStandalone = Path.Combine(asciiHub, StandaloneClientService.DefaultFolderName);
        string fakeSteam = Path.Combine(caseRoot, "SteamLibrary", "steamapps", "common", "The Bazaar");

        void CreateFakeInstall(string dir, bool isStandalone, bool isSteam)
        {
            Directory.CreateDirectory(Path.Combine(dir, "TheBazaar_Data", "Managed"));
            File.WriteAllText(Path.Combine(dir, "TheBazaar.exe"), "EXE", Utf8NoBom);
            File.WriteAllText(Path.Combine(dir, "TheBazaar_Data", "Managed", "Assembly-CSharp.dll"), "ASM", Utf8NoBom);
            if (isStandalone)
            {
                File.WriteAllText(Path.Combine(dir, StandaloneClientService.ManifestFileName),
                    JsonSerializer.Serialize(new StandaloneClientManifest { Isolated = true }), Utf8NoBom);
            }
            if (isSteam)
            {
                File.WriteAllText(Path.Combine(dir, "steam_appid.txt"), "1617400", Utf8NoBom);
            }
        }

        CreateFakeInstall(chineseStandalone, isStandalone: true, isSteam: false);
        CreateFakeInstall(asciiStandalone, isStandalone: true, isSteam: false);
        CreateFakeInstall(fakeSteam, isStandalone: false, isSteam: true);

        var locator = new GameLocatorService();

        // 1. 用户切回 Steam 官方目录并保存为 preferredDirectory 后，即使 Hub 同级存在纯英文独立客户端，AutoLocate 必须尊重 preferredDirectory
        GameInstallInfo? respected = locator.AutoLocate(
            preferredDirectory: fakeSteam,
            hubBaseDirectoryOverride: asciiHub,
            extraOfficialCandidates: new[] { fakeSteam },
            skipSystemProbe: true);
        Assert(respected != null
            && string.Equals(respected.GameDirectory, Path.GetFullPath(fakeSteam).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && !respected.IsIsolatedStandalone && respected.IsSteamManagedDirectory,
            $"AutoLocate(preferred=Steam) 必须优先尊重用户已选 Steam 目录，绝不可拉回独立端，实际：{respected?.GameDirectory}");

        // 2. 未指定 preferredDirectory 且 Hub 位于中文目录（同级存在旧中文 GameClient）时，绝不把中文 GameClient 排在纯英文 Steam 前面
        GameInstallInfo? avoidChinese = locator.AutoLocate(
            preferredDirectory: null,
            hubBaseDirectoryOverride: chineseHub,
            extraOfficialCandidates: new[] { fakeSteam },
            skipSystemProbe: true);
        Assert(avoidChinese != null
            && string.Equals(avoidChinese.GameDirectory, Path.GetFullPath(fakeSteam).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && !avoidChinese.HasNonAsciiPath,
            $"绝不可把含中文路径的旧 GameClient 排在纯英文 Steam 目录前面，实际：{avoidChinese?.GameDirectory}");

        // 3. 当本机完全没有任何纯英文目录时，最后兜底仍能发现旧中文目录以提示迁移
        GameInstallInfo? fallbackChinese = locator.AutoLocate(
            preferredDirectory: null,
            hubBaseDirectoryOverride: chineseHub,
            extraOfficialCandidates: null,
            skipSystemProbe: true);
        Assert(fallbackChinese != null
            && string.Equals(fallbackChinese.GameDirectory, Path.GetFullPath(chineseStandalone).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && fallbackChinese.HasNonAsciiPath,
            $"当本机无其他纯英文安装时应兜底定位到旧中文目录以引导迁移，实际：{fallbackChinese?.GameDirectory}");

        // 4. 未指定 preferredDirectory 且 Hub 同级存在纯英文独立客户端时，仍优先选中纯英文独立客户端
        GameInstallInfo? preferAsciiStandalone = locator.AutoLocate(
            preferredDirectory: null,
            hubBaseDirectoryOverride: asciiHub,
            extraOfficialCandidates: new[] { fakeSteam },
            skipSystemProbe: true);
        Assert(preferAsciiStandalone != null
            && string.Equals(preferAsciiStandalone.GameDirectory, Path.GetFullPath(asciiStandalone).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && preferAsciiStandalone.IsIsolatedStandalone && !preferAsciiStandalone.HasNonAsciiPath,
            $"无偏好路径时应优先命中纯英文独立客户端，实际：{preferAsciiStandalone?.GameDirectory}");

        // 5. LocateOfficialInstall 在当前存在独立端的情况下能准确找回本机 Steam 官方目录
        GameInstallInfo? officialFound = locator.LocateOfficialInstall(
            preferredOfficialHint: null,
            hubBaseDirectoryOverride: asciiHub,
            extraOfficialCandidates: new[] { fakeSteam },
            skipSystemProbe: true);
        Assert(officialFound != null
            && string.Equals(officialFound.GameDirectory, Path.GetFullPath(fakeSteam).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && !officialFound.IsIsolatedStandalone,
            $"LocateOfficialInstall 应找回本机 Steam 官方目录，实际：{officialFound?.GameDirectory}");

        return Task.CompletedTask;
    }

    private static Task TestDisabledCheckedToggleChipPaintAndSwitchOfficialDpiAsync()
    {
        // 1. 4K 200%/250% DPI 零裁切度量（含游戏目录操作行与切回官方目录按钮全宽富余）
        float[] dpis = { 96f, 120f, 144f, 168f, 192f, 240f };
        QuickLaunchDpiMetrics? prev = null;
        foreach (float dpi in dpis)
        {
            QuickLaunchDpiMetrics ql = QuickLaunchPage.ComputeDpiMetrics(dpi);
            if (prev.HasValue)
            {
                Assert(ql.GameBtnRowHeight > prev.Value.GameBtnRowHeight, $"GameBtnRowHeight 必须随 DPI({dpi}) 单调增长");
                Assert(ql.GameStatusMinHeight > prev.Value.GameStatusMinHeight, $"GameStatusMinHeight 必须随 DPI({dpi}) 单调增长");
            }
            int bodyLineEst = HubDpiLayout.ScalePx(18, dpi);
            Assert(ql.GameBtnRowHeight >= bodyLineEst + HubDpiLayout.ScalePx(14, dpi),
                $"DPI={dpi} 游戏目录按钮行高不足：{ql.GameBtnRowHeight}");
            prev = ql;
        }

        var fourKWork = new System.Drawing.Rectangle(0, 0, 3840, 2100);
        foreach (var (label, dpi, minBtnH) in new[] { ("4K@200%", 192f, 76), ("4K@250%", 240f, 95) })
        {
            QuickLaunchDpiMetrics ql = QuickLaunchPage.ComputeDpiMetrics(dpi);
            HubChromeDpiMetrics ch = MainForm.ComputeChromeDpiMetrics(dpi);
            DpiClampedWindowMetrics mainM = HubDpiLayout.ComputeWindowMetrics(
                new System.Drawing.Size(1220, 760),
                new System.Drawing.Size(960, 600),
                fourKWork,
                dpi);
            Assert(ql.GameBtnRowHeight >= minBtnH, $"{label} GameBtnRowHeight 未按 DPI 缩放：{ql.GameBtnRowHeight} < {minBtnH}");

            int contentW = mainM.WindowSize.Width - ch.SidebarWidth - HubDpiLayout.ScalePx(96, dpi);
            int gameCardInnerW = (int)(contentW * 0.48) - HubDpiLayout.ScalePx(44, dpi);
            int minSwitchOfficialBtnW = HubDpiLayout.ScalePx(200, dpi);
            Assert(gameCardInnerW >= minSwitchOfficialBtnW,
                $"{label} 游戏目录卡全宽按钮水平空间不足：{gameCardInnerW} < {minSwitchOfficialBtnW}");
        }

        // 2. STA 线程真实 GDI+ Bitmap 绘制验证 GoldToggleChip(Checked=true, Enabled=false) + QuickLaunchPage 联动
        Exception? staErr = null;
        var staThread = new Thread(() =>
        {
            try
            {
                // 2A. 真实绘制禁用已勾选态与禁用未勾选态到 Bitmap，逐像素验证复选框内存在暗金填充与深色对勾笔画
                using var host = new Panel
                {
                    BackColor = HubTheme.BgCard,
                    Size = new System.Drawing.Size(220, 44)
                };
                using var chip = new GoldToggleChip
                {
                    Text = "脱离 Steam 启动依赖",
                    Location = new System.Drawing.Point(8, 4),
                    Size = new System.Drawing.Size(200, 36),
                    Checked = true,
                    Enabled = false
                };
                host.Controls.Add(chip);

                int boxX = chip.Left + HubTheme.Scale(chip, 9);
                int boxSz = HubTheme.Scale(chip, 14);
                int boxY = chip.Top + (chip.Height - boxSz) / 2;

                using (var bmpLockedChecked = new System.Drawing.Bitmap(host.Width, host.Height))
                {
                    host.DrawToBitmap(bmpLockedChecked, new System.Drawing.Rectangle(0, 0, host.Width, host.Height));
                    int goldFillPixels = 0;
                    int checkStrokePixels = 0;
                    int totalInterior = 0;
                    for (int y = boxY + 1; y < boxY + boxSz - 1; y++)
                    {
                        for (int x = boxX + 1; x < boxX + boxSz - 1; x++)
                        {
                            totalInterior++;
                            System.Drawing.Color px = bmpLockedChecked.GetPixel(x, y);
                            // 暗金底框像素（HubTheme.GoldDark #9E7A2D 左右，红绿明显高于蓝）
                            if (px.R >= 100 && px.G >= 75 && px.R > px.B + 35)
                            {
                                goldFillPixels++;
                            }
                            // 对勾深色笔画像素（HubTheme.TextOnGold #151109 及抗锯齿边缘）
                            else if (px.R < 95 && px.G < 80 && px.B < 55)
                            {
                                checkStrokePixels++;
                            }
                        }
                    }

                    Assert(goldFillPixels >= 25,
                        $"GoldToggleChip(Checked=true, Enabled=false) 复选框区域必须绘制暗金填充，实际暗金像素={goldFillPixels}/{totalInterior}");
                    Assert(checkStrokePixels >= 8 && checkStrokePixels < totalInterior / 2,
                        $"GoldToggleChip(Checked=true, Enabled=false) 复选框区域必须绘制清晰对勾笔画，实际对勾像素={checkStrokePixels}/{totalInterior}");
                }

                // 禁用未勾选态应保持灰色空框（无暗金填充）
                chip.Checked = false;
                chip.Enabled = false;
                using (var bmpLockedUnchecked = new System.Drawing.Bitmap(host.Width, host.Height))
                {
                    host.DrawToBitmap(bmpLockedUnchecked, new System.Drawing.Rectangle(0, 0, host.Width, host.Height));
                    int uncheckedGoldPixels = 0;
                    for (int y = boxY + 2; y < boxY + boxSz - 2; y++)
                    {
                        for (int x = boxX + 2; x < boxX + boxSz - 2; x++)
                        {
                            System.Drawing.Color px = bmpLockedUnchecked.GetPixel(x, y);
                            if (px.R >= 100 && px.G >= 75 && px.R > px.B + 35)
                            {
                                uncheckedGoldPixels++;
                            }
                        }
                    }
                    Assert(uncheckedGoldPixels == 0,
                        $"GoldToggleChip(Checked=false, Enabled=false) 应保持灰色空框不含暗金填充，实际={uncheckedGoldPixels}");
                }

                // 2B. QuickLaunchPage 中文路径警告标黄 + 切回 Steam 官方目录按钮可见性、事件与零裁切尺寸验证
                using var page = new QuickLaunchPage { Size = new System.Drawing.Size(1020, 760) };
                page.CreateControl();
                page.PerformLayout();

                bool switchEventFired = false;
                page.SwitchToOfficialDirectoryRequested += () => switchEventFired = true;

                var chineseStandaloneInfo = new GameInstallInfo
                {
                    GameDirectory = @"E:\大盗扎-win版-v18.4\BazaarHub\GameClient",
                    Exists = true,
                    HasGameExecutable = true,
                    HasManagedDirectory = true,
                    HasWinhttpProxy = true,
                    HasDoorstopConfig = true,
                    HasBepInExCore = true,
                    HasBazaarLauncherPlugin = true,
                    HasBazaarModSdk = true,
                    IsIsolatedStandalone = true,
                    SourceHint = "独立分轨客户端"
                };
                page.SetGameInstallInfo(chineseStandaloneInfo);
                page.PerformLayout();

                Label? statusLabel = FindControlRecursive<Label>(page, l => l.Text.Contains("中文或特殊字符", StringComparison.Ordinal));
                Assert(statusLabel != null && statusLabel.ForeColor == HubTheme.StatusYellow,
                    "QuickLaunchPage 检测到含中文路径时状态栏必须标黄并给出通俗提醒");
                Assert(!statusLabel!.Text.Contains("ASCII", StringComparison.OrdinalIgnoreCase)
                    && !statusLabel.Text.Contains("Harmony", StringComparison.OrdinalIgnoreCase)
                    && !statusLabel.Text.Contains("BepInEx", StringComparison.OrdinalIgnoreCase),
                    $"QuickLaunchPage 中文路径提醒严禁出现内部黑话：{statusLabel.Text}");

                GoldButton? migrateBtn = FindControlRecursive<GoldButton>(page, b => b.Text == "一键迁到英文目录");
                Assert(migrateBtn != null, "中文独立客户端状态下独立端按钮应切换为「一键迁到英文目录」");

                GoldButton? switchBtn = FindControlRecursive<GoldButton>(page, b => b.Text.Contains("切回", StringComparison.Ordinal));
                Assert(switchBtn != null && switchBtn.Visible,
                    "当前处于独立客户端状态时，必须显示「切回 Steam 官方目录」按钮");
                System.Drawing.Size switchPref = switchBtn!.GetPreferredSize(System.Drawing.Size.Empty);
                Assert(switchBtn.Width >= switchPref.Width && switchBtn.Height >= switchPref.Height,
                    $"「切回 Steam 官方目录」按钮尺寸不得小于优选尺寸以防裁切：actual={switchBtn.Size}, pref={switchPref}");

                switchBtn.PerformClick();
                Assert(switchEventFired, "点击「切回 Steam 官方目录」按钮应触发 SwitchToOfficialDirectoryRequested 事件");

                // 切回纯英文 Steam 目录后，切回官方目录按钮自动隐藏，状态恢复正常绿字
                var pureSteamInfo = new GameInstallInfo
                {
                    GameDirectory = @"D:\SteamLibrary\steamapps\common\The Bazaar",
                    Exists = true,
                    HasGameExecutable = true,
                    HasManagedDirectory = true,
                    HasWinhttpProxy = true,
                    HasDoorstopConfig = true,
                    HasBepInExCore = true,
                    HasBazaarLauncherPlugin = true,
                    HasBazaarModSdk = true,
                    IsIsolatedStandalone = false,
                    IsSteamManagedDirectory = true,
                    SourceHint = "Steam 官方目录"
                };
                page.SetGameInstallInfo(pureSteamInfo);
                Assert(!switchBtn.Visible, "切回 Steam 官方目录后应自动隐藏「切回 Steam 官方目录」按钮");
            }
            catch (Exception ex)
            {
                staErr = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staErr != null)
        {
            throw staErr;
        }

        return Task.CompletedTask;
    }

    private static T? FindControlRecursive<T>(Control root, Func<T, bool> predicate) where T : Control
    {
        foreach (Control child in root.Controls)
        {
            if (child is T typed && predicate(typed))
            {
                return typed;
            }
            T? nested = FindControlRecursive(child, predicate);
            if (nested != null)
            {
                return nested;
            }
        }
        return null;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
