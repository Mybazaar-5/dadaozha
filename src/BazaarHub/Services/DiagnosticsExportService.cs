using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BazaarHub.Models;
using Microsoft.Win32;

namespace BazaarHub.Services;

/// <summary>
/// 排错诊断包导出与轻量一键诊断打包服务（平时零常态开销、零打扰，按需脱敏采集）。
/// 支持：
///   1. 轻量精简诊断包（&lt; 140 KB 纯文本）：GPU/OS/插件与 Hub 版本 + 游戏内 Unity 异常环形缓冲 + BepInEx/Unity 尾部报错 + 服务端 /api/diagnostics/bundle；
///   2. 完整 ZIP 排错包：含上述精简诊断包、系统硬件/GPU、网络测速、全部日志与脱敏配置；
///   3. 玩家显式点击后的手动上报（POST /api/diagnostics/report）。
/// </summary>
public sealed class DiagnosticsExportService
{
    private const int MaxCompactBundleUtf8Bytes = 256 * 1024;
    private const int PlainUploadByteThreshold = 240 * 1024;
    private const int MaxIncidentSnapshotChars = 180_000;
    private const int MaxTailReadBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 按需读取本机 Windows 显卡型号与驱动版本（零 WMI/COM 依赖，耗时 &lt; 1ms）。
    /// </summary>
    public static List<string> DetectGpuSummary()
    {
        var gpus = new List<string>();
        if (!OperatingSystem.IsWindows()) return gpus;

        try
        {
            const string displayClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? baseKey = Registry.LocalMachine.OpenSubKey(displayClassPath);
            if (baseKey == null) return gpus;

            foreach (string subName in baseKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !char.IsDigit(subName[0])) continue;
                try
                {
                    using RegistryKey? adapterKey = baseKey.OpenSubKey(subName);
                    if (adapterKey == null) continue;
                    string? desc = adapterKey.GetValue("DriverDesc") as string
                        ?? adapterKey.GetValue("HardwareInformation.AdapterString") as string;
                    if (string.IsNullOrWhiteSpace(desc)) continue;
                    string? drv = adapterKey.GetValue("DriverVersion") as string;
                    string line = string.IsNullOrWhiteSpace(drv) ? desc.Trim() : $"{desc.Trim()} (Driver {drv.Trim()})";
                    if (!gpus.Contains(line, StringComparer.OrdinalIgnoreCase))
                    {
                        gpus.Add(line);
                    }
                }
                catch { }
            }
        }
        catch { }

        return gpus;
    }

    /// <summary>
    /// 按需向指定服务端拉取 GET /api/diagnostics/bundle 脱敏快照（超时 3 秒，离线或旧版服务端时静默降级）。
    /// </summary>
    public static async Task<string?> TryFetchServerDiagnosticsBundleAsync(string? serverBase, CancellationToken cancellationToken = default)
    {
        string normalized = LauncherConfigService.NormalizeServerUrl(serverBase);
        if (string.IsNullOrWhiteSpace(normalized)) return null;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"BazaarHub/{LauncherConstants.HubVersion}");
            using var resp = await http.GetAsync($"{normalized}/api/diagnostics/bundle", cancellationToken);
            if (!resp.IsSuccessStatusCode) return null;
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(body) ? null : SanitizeDiagnosticText(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 按需向指定服务端拉取 GET /api/diagnostics/incident-snapshot 全要素实战黑匣子快照（活局 + 最近 20 盘战斗日志，离线或旧服务端时静默降级）。
    /// </summary>
    public static async Task<string?> TryFetchServerIncidentSnapshotAsync(
        string? serverBase,
        string format = "text",
        int combats = 20,
        CancellationToken cancellationToken = default)
    {
        string normalized = LauncherConfigService.NormalizeServerUrl(serverBase);
        if (string.IsNullOrWhiteSpace(normalized)) return null;

        string safeFormat = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "text";
        int safeCombats = Math.Clamp(combats, 0, 20);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"BazaarHub/{LauncherConstants.HubVersion}");
            string url = $"{normalized}/api/diagnostics/incident-snapshot?format={safeFormat}&combats={safeCombats}&maxBytes=180000";
            using var resp = await http.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode) return null;
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(body) ? null : SanitizeDiagnosticText(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 生成轻量化、自动脱敏且严格 ≤ 256 KB 的纯文本 PC 诊断包（含 GPU/OS/插件版本、Unity 异常环、BepInEx 尾部报错、服务端全要素实战快照与最近 20 盘战斗日志）。
    /// </summary>
    public async Task<string> BuildCompactBundleTextAsync(
        string? gameDir,
        string? primaryServerUrl,
        IEnumerable<string> sessionLogs,
        string? unityLogDirOverride = null,
        string? preFetchedServerBundle = null,
        CancellationToken cancellationToken = default,
        string? preFetchedIncidentSnapshot = null)
    {
        var gpus = DetectGpuSummary();
        GameInstallInfo? installInfo = null;
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            installInfo = new GameLocatorService().InspectGameDirectory(gameDir, "轻量诊断");
        }

        string? unityLogDir = unityLogDirOverride ?? LocateUnityPlayerLogDirectory();
        Task<string?> bundleTask = preFetchedServerBundle != null
            ? Task.FromResult<string?>(preFetchedServerBundle)
            : TryFetchServerDiagnosticsBundleAsync(primaryServerUrl, cancellationToken);
        Task<string?> incidentTask = preFetchedIncidentSnapshot != null
            ? Task.FromResult<string?>(preFetchedIncidentSnapshot)
            : TryFetchServerIncidentSnapshotAsync(primaryServerUrl, "text", 20, cancellationToken);
        await Task.WhenAll(bundleTask, incidentTask);
        string? serverBundle = bundleTask.Result;
        string? incidentSnapshot = incidentTask.Result;

        var sb = new StringBuilder(8192);
        sb.AppendLine("=== The Bazaar PC 轻量化诊断包 (BazaarHub · 自动脱敏) ===");
        sb.AppendLine($"GeneratedAtUtc: {DateTime.UtcNow:O}");
        sb.AppendLine($"HubVersion: BazaarHub v{LauncherConstants.HubVersion} | DotNet: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}) | CPU Cores: {Environment.ProcessorCount}");
        sb.AppendLine($"GPU: {(gpus.Count > 0 ? string.Join(" ; ", gpus) : "(未检测到独立显示适配器)")}");
        sb.AppendLine($"GameInstall: Valid={installInfo?.IsValidGameInstall == true}, BepInExReady={installInfo?.IsBepInExReady == true}, PluginVersion={installInfo?.LauncherPluginVersion ?? "(未知)"}");
        sb.AppendLine($"TargetServer: {LauncherConfigService.NormalizeServerUrl(primaryServerUrl)}");
        sb.AppendLine();

        // 1. 若游戏内 BazaarLauncher 已导出含 Unity 异常环形缓冲的快照，优先摘录头部摘要
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            string inGameBundlePath = Path.Combine(gameDir, "BepInEx", "config", "bazaar_pc_diag_bundle.txt");
            if (File.Exists(inGameBundlePath))
            {
                try
                {
                    var fi = new FileInfo(inGameBundlePath);
                    if ((DateTime.UtcNow - fi.LastWriteTimeUtc).TotalHours <= 24)
                    {
                        string rawInGame = ReadAllTextShared(inGameBundlePath);
                        if (!string.IsNullOrWhiteSpace(rawInGame))
                        {
                            sb.AppendLine($"--- 游戏内 Unity 异常环快照 (bazaar_pc_diag_bundle.txt, {fi.LastWriteTimeUtc:O}) ---");
                            sb.AppendLine(rawInGame.Length <= 24_000 ? rawInGame : rawInGame[..24_000] + "\n...(truncated)");
                            sb.AppendLine();
                        }
                    }
                }
                catch { }
            }

            // 2. BepInEx\LogOutput.log 尾部报错/告警摘录
            var bepErrors = ExtractTailErrorLines(Path.Combine(gameDir, @"BepInEx\LogOutput.log"), maxLines: 60);
            sb.AppendLine($"--- BepInEx/LogOutput.log 尾部报错/告警 ({bepErrors.Count} 行) ---");
            if (bepErrors.Count == 0) sb.AppendLine("(无尾部报错)");
            else foreach (string line in bepErrors) sb.AppendLine(line);
            sb.AppendLine();
        }

        // 3. Unity Player.log 尾部异常摘录
        if (!string.IsNullOrWhiteSpace(unityLogDir) && Directory.Exists(unityLogDir))
        {
            var unityErrors = ExtractTailErrorLines(Path.Combine(unityLogDir, "Player.log"), maxLines: 50);
            sb.AppendLine($"--- Unity Player.log 尾部异常 ({unityErrors.Count} 行) ---");
            if (unityErrors.Count == 0) sb.AppendLine("(无尾部异常)");
            else foreach (string line in unityErrors) sb.AppendLine(line);
            sb.AppendLine();
        }

        // 4. 启动器会话尾部日志（最多 40 行）
        var recentHubLogs = sessionLogs.TakeLast(40).ToList();
        sb.AppendLine($"--- BazaarHub 会话尾部日志 ({recentHubLogs.Count} 行) ---");
        foreach (string line in recentHubLogs) sb.AppendLine(line);
        sb.AppendLine();

        // 5. 服务端全要素实战黑匣子快照（活局盘面/背包/技能/多附魔/光环/货架 + 最近 20 盘战斗实战日志）
        sb.AppendLine("--- 服务端全要素实战黑匣子快照 (/api/diagnostics/incident-snapshot, 活局+近20盘实战) ---");
        if (string.IsNullOrWhiteSpace(incidentSnapshot))
        {
            sb.AppendLine("(未获取到服务端实战快照或服务端离线/未授权)");
        }
        else
        {
            sb.AppendLine(incidentSnapshot.Length <= MaxIncidentSnapshotChars
                ? incidentSnapshot.TrimEnd()
                : incidentSnapshot[..MaxIncidentSnapshotChars] + "\n...(truncated)");
        }
        sb.AppendLine();

        // 6. 服务端 /api/diagnostics/bundle 补充快照
        int bundleLimit = string.IsNullOrWhiteSpace(incidentSnapshot) ? 28_000 : 10_000;
        sb.AppendLine("--- 服务端 /api/diagnostics/bundle 补充快照 ---");
        if (string.IsNullOrWhiteSpace(serverBundle))
        {
            sb.AppendLine("(未获取到服务端诊断快照或服务端离线)");
        }
        else
        {
            sb.AppendLine(serverBundle.Length <= bundleLimit ? serverBundle : serverBundle[..bundleLimit] + "\n...(truncated)");
        }

        string clean = SanitizeDiagnosticText(sb.ToString());
        return TruncateUtf8ToBudget(clean, MaxCompactBundleUtf8Bytes);
    }

    /// <summary>
    /// 解析官方外置预设云服上报端点（严格仅使用外置 hub-presets.json 中的 PresetRemoteUrl，
    /// 不发往玩家连接的第三方自建服，不发往回环地址，绝不硬编码任何私服 IP；开源无外置预设时返回 null）。
    /// </summary>
    public static string? ResolvePresetRemoteReportEndpoint(HubPresetConfig? preset = null)
    {
        HubPresetConfig activePreset = preset ?? HubPresetRegistry.Current;
        if (!activePreset.HasPresetRemote)
        {
            return null;
        }

        string normalized = LauncherConfigService.NormalizeServerUrl(activePreset.PresetRemoteUrl);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            HubPresetLoader.IsLoopbackOrAnyHost(uri.Host))
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    /// 仅在用户显式点击后，将脱敏后的精简诊断包（≤140 KB）提交至外置预设云服 POST /api/diagnostics/report
    /// （不携带任何账号 Authorization/Token 头，提交前强制剥离本机路径/凭据）。
    /// </summary>
    public static async Task<(bool Ok, string Message)> UploadDiagnosticReportAsync(
        string? remoteReportBase,
        string bundleText,
        CancellationToken cancellationToken = default)
    {
        string normalized = LauncherConfigService.NormalizeServerUrl(remoteReportBase);
        if (string.IsNullOrWhiteSpace(normalized) ||
            !Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            HubPresetLoader.IsLoopbackOrAnyHost(uri.Host))
        {
            return (false, "未配置有效的远端预设云服地址，无法远端上报诊断包。");
        }

        string clean = TruncateUtf8ToBudget(SanitizeDiagnosticText(bundleText), MaxCompactBundleUtf8Bytes);
        var gpus = DetectGpuSummary();
        string device = SanitizeDiagnosticText($"{(gpus.Count > 0 ? gpus[0] : "PC")} | {RuntimeInformation.OSDescription}");

        var payload = new
        {
            client = "pc-hub",
            appVersion = LauncherConstants.HubVersion,
            device,
            generatedAtUtc = DateTime.UtcNow.ToString("O"),
            bundleText = clean
        };

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"BazaarHub/{LauncherConstants.HubVersion}");
            string serialized = JsonSerializer.Serialize(payload, JsonOptions);
            byte[] utf8Bytes = Utf8NoBom.GetBytes(serialized);
            using HttpContent content = utf8Bytes.Length > PlainUploadByteThreshold
                ? BuildGzipJsonContent(utf8Bytes)
                : new StringContent(serialized, Utf8NoBom, "application/json");
            using var resp = await http.PostAsync($"{normalized}/api/diagnostics/report", content, cancellationToken);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);

            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"上报失败：HTTP {(int)resp.StatusCode}");
            }

            string? incidentCode = null;
            string? reportId = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("incidentCode", out JsonElement incProp) && incProp.ValueKind == JsonValueKind.String)
                {
                    incidentCode = incProp.GetString();
                }
                if (doc.RootElement.TryGetProperty("reportId", out JsonElement idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    reportId = idProp.GetString();
                }
            }
            catch { }

            string? displayCode = !string.IsNullOrWhiteSpace(incidentCode) ? incidentCode : reportId;
            return (true, string.IsNullOrWhiteSpace(displayCode)
                ? "脱敏诊断包已成功上报至预设云服。"
                : $"脱敏诊断包已成功上报至预设云服（报障短码：{displayCode}）。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"上报异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 查找 Unity Player.log 所在目录。
    /// </summary>
    public static string? LocateUnityPlayerLogDirectory()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localLow = Path.Combine(userProfile, "AppData", "LocalLow");
        if (!Directory.Exists(localLow)) return null;

        string[] directCandidates =
        {
            Path.Combine(localLow, "Tempo Storm", "The Bazaar"),
            Path.Combine(localLow, "Tempo Games", "The Bazaar"),
            Path.Combine(localLow, "Tempo", "The Bazaar"),
            Path.Combine(localLow, "The Bazaar")
        };

        foreach (string dir in directCandidates)
        {
            if (Directory.Exists(dir) &&
                (File.Exists(Path.Combine(dir, "Player.log")) || File.Exists(Path.Combine(dir, "Player-prev.log"))))
            {
                return dir;
            }
        }

        // 宽松扫描 LocalLow 下一级厂商目录中的 The Bazaar 子目录
        try
        {
            foreach (string companyDir in Directory.EnumerateDirectories(localLow))
            {
                string sub = Path.Combine(companyDir, "The Bazaar");
                if (Directory.Exists(sub) && File.Exists(Path.Combine(sub, "Player.log")))
                {
                    return sub;
                }
            }
        }
        catch
        {
            // 忽略无权限目录
        }

        return null;
    }

    /// <summary>
    /// 导出完整排错诊断 ZIP 包。
    /// </summary>
    public async Task<string> ExportZipAsync(
        string outputZipPath,
        string? gameDir,
        IEnumerable<string> probeUrls,
        IEnumerable<string> sessionLogs,
        string? unityLogDirOverride = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        string? outDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        log?.Invoke("[诊断] 正在收集网络测速结果...");
        var probeResults = new List<ServerProbeResult>();
        using (var probeService = new ServerProbeService())
        {
            foreach (string rawUrl in probeUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                probeResults.Add(await probeService.ProbeAsync(rawUrl, cancellationToken));
            }
        }

        GameInstallInfo? installInfo = null;
        var installedPlugins = new List<object>();
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            var locator = new GameLocatorService();
            installInfo = locator.InspectGameDirectory(gameDir, "诊断导出");

            string pluginsDir = Path.Combine(gameDir, LauncherConstants.PluginsRelativeDir);
            if (Directory.Exists(pluginsDir))
            {
                foreach (string dll in Directory.EnumerateFiles(pluginsDir, "*.dll", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(dll);
                    installedPlugins.Add(new
                    {
                        RelativePath = Path.GetRelativePath(pluginsDir, dll),
                        SizeBytes = fi.Length,
                        LastWriteTimeUtc = fi.LastWriteTimeUtc,
                        Sha256 = UpdateSyncService.ComputeFileSha256(dll)
                    });
                }
            }
        }

        string? unityLogDir = unityLogDirOverride ?? LocateUnityPlayerLogDirectory();
        var detectedGpus = DetectGpuSummary();

        // 优先从任一在线节点拉取一次服务端 /api/diagnostics/bundle 与 /api/diagnostics/incident-snapshot（离线或无节点时静默跳过）
        string? serverDiagBundle = null;
        string? incidentSnapshotText = null;
        string? incidentSnapshotJson = null;
        string? onlineServerUrl = probeResults.FirstOrDefault(p => p.IsOnline)?.ServerUrl;
        if (!string.IsNullOrWhiteSpace(onlineServerUrl))
        {
            log?.Invoke("[诊断] 正在拉取服务端全要素实战黑匣子快照 (/api/diagnostics/incident-snapshot & bundle)...");
            var tBundle = TryFetchServerDiagnosticsBundleAsync(onlineServerUrl, cancellationToken);
            var tIncText = TryFetchServerIncidentSnapshotAsync(onlineServerUrl, "text", 20, cancellationToken);
            var tIncJson = TryFetchServerIncidentSnapshotAsync(onlineServerUrl, "json", 20, cancellationToken);
            await Task.WhenAll(tBundle, tIncText, tIncJson);
            serverDiagBundle = tBundle.Result;
            incidentSnapshotText = tIncText.Result;
            incidentSnapshotJson = tIncJson.Result;
        }

        string compactBundle = await BuildCompactBundleTextAsync(
            gameDir,
            onlineServerUrl,
            sessionLogs,
            unityLogDirOverride: unityLogDir,
            preFetchedServerBundle: serverDiagBundle ?? string.Empty,
            cancellationToken: cancellationToken,
            preFetchedIncidentSnapshot: incidentSnapshotText ?? string.Empty);

        var systemInfo = new
        {
            ExportedAt = DateTimeOffset.Now,
            HubVersion = LauncherConstants.HubVersion,
            OsDescription = RuntimeInformation.OSDescription,
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            DotNetVersion = RuntimeInformation.FrameworkDescription,
            ProcessorCount = Environment.ProcessorCount,
            GpuAdapters = detectedGpus,
            // D7-P2-02：默认对本机主机名、操作系统用户名与本机用户路径脱敏，避免诊断包外传泄露隐私与鉴权凭据
            MachineName = "<REDACTED_HOST>",
            UserName = "<REDACTED_USER>",
            UnityPlayerLogDirectory = SanitizeDiagnosticText(unityLogDir ?? "(未找到)"),
            GameInstall = installInfo,
            InstalledPlugins = installedPlugins
        };

        AtomicFileWriter.WriteWithTempFile(outputZipPath, tmpZip =>
        {
            using var zip = ZipFile.Open(tmpZip, ZipArchiveMode.Create);
            WriteTextEntry(zip, "system-info.json", SanitizeDiagnosticText(JsonSerializer.Serialize(systemInfo, JsonOptions)));
            WriteTextEntry(zip, "network-probe.json", SanitizeDiagnosticText(JsonSerializer.Serialize(probeResults, JsonOptions)));
            WriteTextEntry(zip, "hub-session.log", SanitizeDiagnosticText(string.Join(Environment.NewLine, sessionLogs)));
            WriteTextEntry(zip, "quick-diagnostics-bundle.txt", compactBundle);
            if (!string.IsNullOrWhiteSpace(incidentSnapshotText))
            {
                WriteTextEntry(zip, "incident_snapshot.txt", incidentSnapshotText);
            }
            if (!string.IsNullOrWhiteSpace(incidentSnapshotJson))
            {
                WriteTextEntry(zip, "incident_snapshot.json", incidentSnapshotJson);
            }
            if (!string.IsNullOrWhiteSpace(serverDiagBundle))
            {
                WriteTextEntry(zip, "server-diagnostics-bundle.json", serverDiagBundle);
            }

            if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
            {
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, @"BepInEx\LogOutput.log"), "logs/BepInEx_LogOutput.log");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath), "config/local.thebazaar.bazaarlauncher.cfg");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.BepInExCfgRelativePath), "config/BepInEx.cfg");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.BootConfigRelativePath), "config/boot.config");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.AddressablesSettingsRelativePath), "config/aa_settings.json");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.PlayerNameFileName), "config/player-name.txt");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.BackupRootFolderName, "backup-manifest.json"), "config/backup-manifest.json");
                TryAddSanitizedTextEntry(zip, Path.Combine(gameDir, LauncherConstants.ModCacheRelativeDir, "manifest.local.json"), "config/mods-manifest.local.json");
            }

            if (!string.IsNullOrWhiteSpace(unityLogDir) && Directory.Exists(unityLogDir))
            {
                TryAddSanitizedTextEntry(zip, Path.Combine(unityLogDir, "Player.log"), "logs/Unity_Player.log");
                TryAddSanitizedTextEntry(zip, Path.Combine(unityLogDir, "Player-prev.log"), "logs/Unity_Player-prev.log");
            }
        });

        log?.Invoke($"[成功] 排错诊断包已生成（已脱敏）：{outputZipPath}");
        return outputZipPath;
    }

    /// <summary>
    /// D7-P2-02：统一脱敏诊断文本中的个人身份信息与鉴权令牌（MachineName / UserName / 用户目录路径 /
    /// GameDriverToken / Authorization Bearer / URL 内嵌凭据 / 密码字段）。
    /// </summary>
    public static string SanitizeDiagnosticText(string? raw, string? machineNameOverride = null, string? userNameOverride = null)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string text = raw;
        string user = userNameOverride ?? Environment.UserName;
        string machine = machineNameOverride ?? Environment.MachineName;

        // 1. 脱敏用户主目录与任意 Windows/Unix 用户目录路径
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            text = text.Replace(userProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
            text = text.Replace(userProfile.Replace('\\', '/'), "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
        }
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)([A-Z]:[\\/]+Users[\\/]+)([^\\/\s""'<>|]+)",
            "$1<REDACTED_USER>");
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)(/home/|/Users/)([^/\s""'<>|]+)",
            "$1<REDACTED_USER>");

        // 2. 脱敏 URL 内嵌用户名/密码 (scheme://user:pass@host)
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)(https?://)([^/\s:@""']+):([^/\s@""']+)@",
            "$1<REDACTED_CRED>@");

        // 3. 脱敏 Authorization / Bearer / GameDriverToken / X-Workshop-Token / 密码哈希 / 邮箱 / 非回环私服 IP
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)(Bearer\s+)(?!\[REDACTED\]|<REDACTED_TOKEN>)([A-Za-z0-9\-._~+/=]{6,})",
            "$1<REDACTED_TOKEN>");
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)((?:GameDriverToken|AccessToken|RefreshToken|AuthToken|X-Workshop-Token|BAZAAR_WORKSHOP_TOKEN|Authorization|Password|PasswordHash|AuthSecret|AuthSecretHash|Secret)\s*[:=]\s*""?)(?!\[REDACTED|<REDACTED_)([^""\r\n,;]+)",
            "$1<REDACTED_TOKEN>");
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)(?:\$2[aby]\$\d{2}\$[./A-Za-z0-9]{20,}|pbkdf2(?::sha\d+)?\$[^\s"",;]+|argon2(?:id|i|d)?\$[^\s"",;]+)",
            "<REDACTED_HASH>");
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
            "<REDACTED_EMAIL>");
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?i)(?<!Driver\s)(?<!Version\s)(?<!v)(?<![\d\.])(?!(?:127\.0\.0\.1|0\.0\.0\.0)(?![\d\.]))(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\d\.])",
            "<REDACTED_IP>");

        // 4. 脱敏精确本机用户名与主机名（仅长度 >= 3 时替换，避免误伤短词）
        if (!string.IsNullOrWhiteSpace(machine) && machine.Length >= 3)
            text = text.Replace(machine, "<REDACTED_HOST>", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 3)
            text = text.Replace(user, "<REDACTED_USER>", StringComparison.OrdinalIgnoreCase);

        return text;
    }

    private static void WriteTextEntry(ZipArchive zip, string entryName, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        byte[] bytes = Utf8NoBom.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void TryAddSanitizedTextEntry(ZipArchive zip, string sourcePath, string entryName)
    {
        if (!File.Exists(sourcePath)) return;
        try
        {
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(src, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string raw = reader.ReadToEnd();
            string clean = SanitizeDiagnosticText(raw);
            WriteTextEntry(zip, entryName, clean);
        }
        catch
        {
            // 单个文件不可读时不中断整个诊断包导出
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    private static List<string> ExtractTailErrorLines(string path, int maxLines)
    {
        var result = new List<string>(maxLines);
        if (!File.Exists(path)) return result;
        try
        {
            string tail;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                int toRead = (int)Math.Min(len, MaxTailReadBytes);
                if (len > toRead) fs.Seek(len - toRead, SeekOrigin.Begin);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                tail = Encoding.UTF8.GetString(buf, 0, read);
            }

            foreach (string line in tail.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Contains("[Error", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("[Fatal", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("[Warning", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Crash", StringComparison.OrdinalIgnoreCase))
                {
                    if (result.Count >= maxLines) result.RemoveAt(0);
                    result.Add(line.Length <= 300 ? line : line[..300] + "...");
                }
            }
        }
        catch { }
        return result;
    }

    private static ByteArrayContent BuildGzipJsonContent(byte[] utf8JsonBytes)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(utf8JsonBytes, 0, utf8JsonBytes.Length);
        }
        var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private static string TruncateUtf8ToBudget(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        byte[] bytes = Utf8NoBom.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;

        const string suffix = "\n...(truncated to <=256KB budget)";
        int budget = Math.Max(256, maxBytes - Utf8NoBom.GetByteCount(suffix));
        int cut = budget;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80) cut--;
        return Utf8NoBom.GetString(bytes, 0, cut) + suffix;
    }
}
