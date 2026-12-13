using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BazaarHub.Models;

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
        Console.WriteLine("  BazaarHub 无头自动化自检 (--self-test · 22 项契约回归)");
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
        Assert(StandaloneServerHost.IsBazaarPingPayload("""{"ok":true,"serverVersion":"16.9","activeRuns":0,"uptimeSec":42}"""),
            "真实 BazaarServer /api/ping 指纹应通过校验");
        Assert(!StandaloneServerHost.IsBazaarPingPayload("""{"ok":true}"""),
            "仅含 ok:true 的通用第三方 /api/ping 必须被指纹校验拒绝");
        Assert(!StandaloneServerHost.IsBazaarPingPayload("""{"ok":false,"serverVersion":"16.9"}"""),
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
        Assert(LauncherConstants.HubVersion == "16.9", $"HubVersion 应动态读取根级 Directory.Build.props 为 16.9，实际：{LauncherConstants.HubVersion}");
        Assert(SemVerComparer.FormatDisplayVersion("v15.9.1.0") == "15.9.1", "四段末尾 .0 版本号应规范化为三段 15.9.1");
        Assert(SemVerComparer.FormatDisplayVersion("16.9+a972971") == "16.9", "带构建元数据版本号应剥离 +metadata");
        Assert(SemVerComparer.FormatDisplayVersion("16.9.2") == "16.9.2", "非零第四段修订号应保留");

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
                    byte[] payload = Utf8NoBom.GetBytes("""{"ok":true,"serverVersion":"16.9","activeRuns":1,"uptimeSec":10}""");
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

            // 全闪卡 GET 默认关 → POST 开启 → GET 验证
            var f0 = await client.FetchFoilSkinsAsync(baseUrl, "tester");
            Assert(f0.Ok && f0.State != null && !f0.State.UnlockAllFoilCardSkins && f0.State.TotalFoilCardSkins == 1241,
                "全闪卡默认状态应为关且总量 1241");
            var f1 = await client.UpdateFoilSkinsAsync(baseUrl, "tester", unlockAll: true, autoEquipAll: true);
            Assert(f1.Ok && f1.State != null && f1.State.UnlockAllFoilCardSkins && f1.State.AutoEquipAllFoilSkins && f1.State.OwnedFoilCardSkins == 1241,
                "全闪卡 POST 开启应回传 1241 已拥有与双开状态");
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
