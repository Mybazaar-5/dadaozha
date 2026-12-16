using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BazaarLauncher.Modules;
using BazaarModSdk;
using BepInEx;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace BazaarLauncher.Core;

/// <summary>
/// 零常态开销的 PC 轻量一键诊断打包与可选手动上报服务（单包严格脱敏且 ≤ 256 KB）：
///   - 平时 0 弹窗、0 刷盘、0 后台轮询；
///   - 仅在玩家显式点击「一键打包诊断包」或「手动上报诊断包」时按需采集：
///       1) GPU / Graphics API / OS / 分辨率 / 插件与 Preloader 状态；
///       2) 性能遥测与模块健康/补丁明细；
///       3) Unity Error/Exception/Assert 内存环形缓冲（去重最多 80 条）与 DiagLog 节流记录；
///       4) 64KB Mmap 抗崩溃飞行环与 BepInEx\LogOutput.log 尾部报错摘录（最多读取尾部 64 KB）；
///       5) 目标服务端 GET /api/diagnostics/incident-snapshot?format=text&amp;combats=20（完整活局盘面/背包/技能/多附魔/光环/货架 + 最近 20 盘完整实战战斗日志 + FlightRecorder）与 /api/diagnostics/bundle 兜底快照。
/// </summary>
internal static class PcDiagnosticsBundler
{
    internal const string EmbeddedDefaultRemoteMetadataKey = "BazaarDefaultRemoteUrl";
    private const string PresetFileName = "hub-presets.json";
    private const int MaxBundleUtf8Bytes = 256 * 1024;
    private const int PlainUploadByteThreshold = 240 * 1024;
    private const int MaxBepInExTailReadBytes = 64 * 1024;
    private const int MaxBepInExErrorLines = 60;
    private const int MaxIncidentSnapshotChars = 180_000;
    private const int MaxServerBundleChars = 28_000;
    private const int MaxServerBundleCharsWithIncident = 10_000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static int _exportInFlight;
    private static int _uploadInFlight;

    internal sealed class DiagnosticUploadResult
    {
        public bool Ok;
        public bool UploadedToCloud;
        public string IncidentCode = string.Empty;
        public string DisplayMessage = string.Empty;
        public string LocalSavedPath = string.Empty;
        public string BundleText = string.Empty;
        public int BundleKb;
    }

    internal sealed class MainThreadSnapshot
    {
        public DateTime GeneratedUtc;
        public string PluginVersion;
        public string Os;
        public string Cpu;
        public int RamMb;
        public string GpuName;
        public string GpuApi;
        public string GpuDriverVersion;
        public int VramMb;
        public string Resolution;
        public string ServerBase;
        public string SceneName;
        public string AppStateName;
        public string RunStateName;
        public int PreloaderMask;
        public int HotpathPatchCount;
        public PerformanceSnapshot Perf;
        public IReadOnlyList<ModHealthSnapshot> Modules;
        public Dictionary<string, int> CompatStats;
    }

    internal static MainThreadSnapshot CaptureMainThreadSnapshot()
    {
        string pluginVer = ResolvePluginVersion();
        string runStateName = string.Empty;
        try
        {
            var ds = GameInspector.GetDataCurrentState();
            runStateName = ds != null ? (GameInspector.GetMember(ds, "StateName")?.ToString() ?? string.Empty) : string.Empty;
        }
        catch { }

        return new MainThreadSnapshot
        {
            GeneratedUtc = DateTime.UtcNow,
            PluginVersion = pluginVer,
            Os = SafeSystemInfo(() => SystemInfo.operatingSystem),
            Cpu = SafeSystemInfo(() => $"{SystemInfo.processorType} ({SystemInfo.processorCount} cores)"),
            RamMb = SafeSystemInfoInt(() => SystemInfo.systemMemorySize),
            GpuName = SafeSystemInfo(() => SystemInfo.graphicsDeviceName),
            GpuApi = SafeSystemInfo(() => SystemInfo.graphicsDeviceType.ToString()),
            GpuDriverVersion = SafeSystemInfo(() => SystemInfo.graphicsDeviceVersion),
            VramMb = SafeSystemInfoInt(() => SystemInfo.graphicsMemorySize),
            Resolution = $"{Screen.width}x{Screen.height} (fs={Screen.fullScreenMode})",
            ServerBase = NameAuth.GetServerBaseUrl(),
            SceneName = GameInspector.GetActiveSceneName(),
            AppStateName = GameInspector.GetAppStateName(),
            RunStateName = runStateName,
            PreloaderMask = VanillaRuntimeHotpathPatches.DetectedPreloaderMask,
            HotpathPatchCount = VanillaRuntimeHotpathPatches.AppliedPatchCount,
            Perf = PerfOptimizerModule.Instance?.GetLatestSnapshot(),
            Modules = BazaarLauncherPlugin.Host?.GetHealthSnapshots() ?? Array.Empty<ModHealthSnapshot>(),
            CompatStats = CompatAuditPatch.GetSuppressedStats(),
        };
    }

    /// <summary>在游戏内一键导出问题日志至本地配置目录（全异步，不卡主线程）。</summary>
    internal static void ExportBundleToDiskAsync(Action<bool, string> onCompletedOnMain)
    {
        if (Interlocked.CompareExchange(ref _exportInFlight, 1, 0) != 0)
        {
            onCompletedOnMain?.Invoke(false, "正在导出问题日志，请稍候...");
            return;
        }

        MainThreadSnapshot snap = CaptureMainThreadSnapshot();
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = HttpClientHub.CreateLinkedCts();
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                var incidentTask = TryFetchIncidentSnapshotTextAsync(snap.ServerBase, cts.Token);
                var bundleTask = TryFetchServerBundleAsync(snap.ServerBase, cts.Token);
                await Task.WhenAll(incidentTask, bundleTask).ConfigureAwait(false);
                string incidentSnapshot = incidentTask.Result;
                string serverBundle = bundleTask.Result;
                string bundleText = BuildDesensitizedBundleText(snap, serverBundle, incidentSnapshot);

                string outPath = SaveBundleToConfigDisk(bundleText, out int kb);
                MainThreadDispatcher.Enqueue(() =>
                {
                    try { GUIUtility.systemCopyBuffer = bundleText; } catch { }
                    onCompletedOnMain?.Invoke(true, $"问题日志已保存到本地并复制（{kb} KB）：{outPath}");
                });
            }
            catch (Exception ex)
            {
                string err = ex.Message;
                MainThreadDispatcher.Enqueue(() => onCompletedOnMain?.Invoke(false, "导出问题日志失败：" + err));
            }
            finally
            {
                Interlocked.Exchange(ref _exportInFlight, 0);
            }
        });
    }

    /// <summary>
    /// 读取构建期注入在程序集元数据中的默认云端反馈地址（公开源码与 GitHub 编译恒为空串，100% 零泄露；
    /// 仅私域正式包编译时传入 -p:BazaarDefaultRemoteUrl=...，确保纯单机也能免配置一键直传）。
    /// </summary>
    internal static string ReadEmbeddedDefaultRemoteUrl(Assembly assembly = null)
    {
        try
        {
            Assembly targetAsm = assembly ?? typeof(PcDiagnosticsBundler).Assembly;
            foreach (var attr in targetAsm.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(attr.Key, EmbeddedDefaultRemoteMetadataKey, StringComparison.OrdinalIgnoreCase))
                {
                    string normalized = TryNormalizeValidRemoteUrl(attr.Value);
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        return normalized;
                    }
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private static bool TryReadExternalPreset(out bool explicitlyDisabled, out string normalizedUrl)
    {
        explicitlyDisabled = false;
        normalizedUrl = string.Empty;
        foreach (string path in EnumeratePresetCandidatePaths())
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) continue;
                var root = JObject.Parse(json);
                var remote = root.GetValue("defaultRemote", StringComparison.OrdinalIgnoreCase) as JObject;
                if (remote == null) continue;

                JToken enabledTok = remote.GetValue("enabled", StringComparison.OrdinalIgnoreCase);
                if (enabledTok != null && enabledTok.Type == JTokenType.Boolean && !enabledTok.Value<bool>())
                {
                    explicitlyDisabled = true;
                    return true;
                }

                string rawUrl = remote.GetValue("url", StringComparison.OrdinalIgnoreCase)?.Value<string>() ?? string.Empty;
                string valid = TryNormalizeValidRemoteUrl(rawUrl);
                if (!string.IsNullOrEmpty(valid))
                {
                    normalizedUrl = valid;
                    return true;
                }
            }
            catch
            {
                // 忽略损坏的外置预设文件，优雅降级
            }
        }
        return false;
    }

    /// <summary>
    /// 零硬编码探测默认云端反馈基址：
    /// ① 外置预设文件（显式 enabled == false 时严格尊重禁用）；
    /// ② 构建期程序集元数据 AssemblyMetadata("BazaarDefaultRemoteUrl")（非空且非回环）。
    /// </summary>
    internal static string ResolvePresetRemoteReportUrl()
    {
        if (TryReadExternalPreset(out bool explicitlyDisabled, out string externalUrl))
        {
            return explicitlyDisabled ? string.Empty : externalUrl;
        }
        return ReadEmbeddedDefaultRemoteUrl();
    }

    internal static bool HasPresetRemoteReportTarget() => !string.IsNullOrEmpty(ResolvePresetRemoteReportUrl());

    /// <summary>
    /// 纯函数优先级解析器（便于全矩阵单元测试，无文件系统/Unity 依赖）：
    /// ① 外置预设文件（若显式 enabled == false 则尊重禁用，直接返回空串）；
    /// ② 当前程序集构建期注入的 AssemblyMetadata("BazaarDefaultRemoteUrl")（非空且非回环）；
    /// ③ 活跃远端服务器 URL / 启动器已保存远端地址 / 本地已保存服务器列表。
    /// </summary>
    internal static string ResolveEffectiveRemoteReportUrlCore(
        bool hasExternalPreset,
        bool externalPresetEnabled,
        string externalPresetUrl,
        string embeddedDefaultRemoteUrl,
        string activeServerBase,
        string hubSettingsCustomUrl,
        string savedProfileUrl)
    {
        if (hasExternalPreset)
        {
            if (!externalPresetEnabled)
            {
                return string.Empty;
            }
            string normalizedExternal = TryNormalizeValidRemoteUrl(externalPresetUrl);
            if (!string.IsNullOrEmpty(normalizedExternal))
            {
                return normalizedExternal;
            }
        }

        string normalizedEmbedded = TryNormalizeValidRemoteUrl(embeddedDefaultRemoteUrl);
        if (!string.IsNullOrEmpty(normalizedEmbedded))
        {
            return normalizedEmbedded;
        }

        string normalizedActive = TryNormalizeValidRemoteUrl(activeServerBase);
        if (!string.IsNullOrEmpty(normalizedActive))
        {
            return normalizedActive;
        }

        string normalizedHubCustom = TryNormalizeValidRemoteUrl(hubSettingsCustomUrl);
        if (!string.IsNullOrEmpty(normalizedHubCustom))
        {
            return normalizedHubCustom;
        }

        return TryNormalizeValidRemoteUrl(savedProfileUrl);
    }

    /// <summary>
    /// 解析生效的云端反馈基址（对齐安卓免配置直传）：
    /// ① 外置预设文件（若显式 enabled == false 尊重禁用）；
    /// ② 构建期程序集元数据注入的默认云端地址；
    /// ③ 当前活跃远端服 / 启动器设置中的远端地址 / 已保存远端服列表。
    /// </summary>
    internal static string ResolveEffectiveRemoteReportUrl(string activeServerBase = null)
    {
        bool hasExternal = TryReadExternalPreset(out bool explicitlyDisabled, out string externalUrl);
        string embedded = ReadEmbeddedDefaultRemoteUrl();
        string rawActive = !string.IsNullOrWhiteSpace(activeServerBase)
            ? activeServerBase
            : NameAuth.GetServerBaseUrl();
        string hubCustom = ResolveHubSettingsRemoteUrl();
        string savedProfile = ResolveSavedRemoteProfileUrl();
        return ResolveEffectiveRemoteReportUrlCore(
            hasExternalPreset: hasExternal,
            externalPresetEnabled: !explicitlyDisabled,
            externalPresetUrl: externalUrl,
            embeddedDefaultRemoteUrl: embedded,
            activeServerBase: rawActive,
            hubSettingsCustomUrl: hubCustom,
            savedProfileUrl: savedProfile);
    }

    internal static bool HasEffectiveRemoteReportTarget()
        => !string.IsNullOrEmpty(ResolveEffectiveRemoteReportUrl());

    internal static string GetEffectiveRemoteTargetDisplaySummary()
    {
        string target = ResolveEffectiveRemoteReportUrl();
        if (string.IsNullOrEmpty(target))
        {
            return "当前将自动保存本地问题日志并复制，直接发送反馈即可";
        }
        return "问题反馈已就绪（上传后自动生成反馈单号）";
    }

    private static string ResolveHubSettingsRemoteUrl()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData)) return string.Empty;
            string settingsPath = Path.Combine(localAppData, "BazaarHub", "hub-settings.json");
            if (!File.Exists(settingsPath)) return string.Empty;
            string json = File.ReadAllText(settingsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json)) return string.Empty;
            var root = JObject.Parse(json);
            string customUrl = root.GetValue("customServerUrl", StringComparison.OrdinalIgnoreCase)?.Value<string>() ?? string.Empty;
            return TryNormalizeValidRemoteUrl(customUrl);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ResolveSavedRemoteProfileUrl()
    {
        try
        {
            var profiles = ServerProfileStore.LoadAll();
            if (profiles == null || profiles.Count == 0) return string.Empty;
            for (int i = 0; i < profiles.Count; i++)
            {
                string candidate = TryNormalizeValidRemoteUrl(profiles[i]?.Url);
                if (!string.IsNullOrEmpty(candidate))
                {
                    return candidate;
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private static string TryNormalizeValidRemoteUrl(string rawUrl)
    {
        string clean = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(clean)) return string.Empty;
        if (!Uri.TryCreate(clean, UriKind.Absolute, out Uri uri)) return string.Empty;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return string.Empty;
        if (IsLoopbackOrAnyHost(uri.Host)) return string.Empty;
        return clean;
    }

    private static IEnumerable<string> EnumeratePresetCandidatePaths()
    {
        string envPath = Environment.GetEnvironmentVariable("BAZAAR_HUB_PRESETS_PATH");
        if (!string.IsNullOrWhiteSpace(envPath)) yield return envPath;

        string cfgDir = Paths.ConfigPath;
        if (!string.IsNullOrWhiteSpace(cfgDir))
        {
            yield return Path.Combine(cfgDir, PresetFileName);
        }

        string pluginsDir = Paths.PluginPath;
        if (!string.IsNullOrWhiteSpace(pluginsDir))
        {
            yield return Path.Combine(pluginsDir, PresetFileName);
        }

        string gameRoot = Paths.GameRootPath;
        if (!string.IsNullOrWhiteSpace(gameRoot))
        {
            yield return Path.Combine(gameRoot, "BepInEx", "config", PresetFileName);
            yield return Path.Combine(gameRoot, "BepInEx", "plugins", PresetFileName);
            yield return Path.Combine(gameRoot, PresetFileName);
            string parentDir = Path.GetDirectoryName(gameRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                yield return Path.Combine(parentDir, PresetFileName);
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "BazaarHub", PresetFileName);
        }
    }

    private static bool IsLoopbackOrAnyHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        string clean = host.Trim().Trim('[', ']');
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "::", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (IPAddress.TryParse(clean, out IPAddress ip))
        {
            return IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip);
        }
        return false;
    }

    /// <summary>
    /// 仅当玩家显式点击上报时，将问题日志提交至云端反馈接口 POST /api/diagnostics/report：
    ///   - 采集仍走当前活跃 ServerBase 的服务端快照；
    ///   - 无法连接或未配置云端地址时自动降级为本地落盘并复制到剪贴板；
    ///   - 全部玩家可见文案采用极简玩家人话，零工程黑话。
    /// </summary>
    internal static void UploadBundleReportAsync(Action<bool, string> onCompletedOnMain)
    {
        UploadBundleReportAsync(result =>
        {
            onCompletedOnMain?.Invoke(result != null && result.Ok, result?.DisplayMessage ?? string.Empty);
        });
    }

    internal static void UploadBundleReportAsync(Action<DiagnosticUploadResult> onCompletedOnMain)
    {
        if (Interlocked.CompareExchange(ref _uploadInFlight, 1, 0) != 0)
        {
            onCompletedOnMain?.Invoke(new DiagnosticUploadResult
            {
                Ok = false,
                UploadedToCloud = false,
                DisplayMessage = "正在上传问题日志，请稍候...",
            });
            return;
        }

        MainThreadSnapshot snap = CaptureMainThreadSnapshot();
        string presetRemote = ResolveEffectiveRemoteReportUrl(snap.ServerBase);

        _ = Task.Run(async () =>
        {
            string bundleText = string.Empty;
            try
            {
                using var cts = HttpClientHub.CreateLinkedCts();
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var incidentTask = TryFetchIncidentSnapshotTextAsync(snap.ServerBase, cts.Token);
                var bundleTask = TryFetchServerBundleAsync(snap.ServerBase, cts.Token);
                await Task.WhenAll(incidentTask, bundleTask).ConfigureAwait(false);
                string incidentSnapshot = incidentTask.Result;
                string serverBundle = bundleTask.Result;
                bundleText = BuildDesensitizedBundleText(snap, serverBundle, incidentSnapshot);

                if (string.IsNullOrWhiteSpace(presetRemote))
                {
                    string savedPath = SaveBundleToConfigDisk(bundleText, out int kb);
                    var offlineRes = new DiagnosticUploadResult
                    {
                        Ok = false,
                        UploadedToCloud = false,
                        LocalSavedPath = savedPath,
                        BundleText = bundleText,
                        BundleKb = kb,
                        DisplayMessage = "暂时无法连接反馈服务器，问题日志已自动保存到本地并复制",
                    };
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        try { GUIUtility.systemCopyBuffer = bundleText; } catch { }
                        onCompletedOnMain?.Invoke(offlineRes);
                    });
                    return;
                }

                var payload = new
                {
                    client = "pc-launcher",
                    appVersion = snap.PluginVersion,
                    device = SanitizeText($"{snap.GpuName} ({snap.GpuApi}) | {snap.Os}"),
                    generatedAtUtc = snap.GeneratedUtc.ToString("O"),
                    bundleText = bundleText,
                };
                string json = JsonConvert.SerializeObject(payload);
                string url = presetRemote.TrimEnd('/') + "/api/diagnostics/report";

                // 严格不携带任何本服/第三方服 Authorization/Token 请求头；超 240 KB 自动 gzip 压缩（服务端原生支持至 1.5 MB）
                byte[] jsonUtf8 = Utf8NoBom.GetBytes(json);
                HttpContent reqContent;
                if (jsonUtf8.Length > PlainUploadByteThreshold)
                {
                    using var ms = new MemoryStream();
                    using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                    {
                        gz.Write(jsonUtf8, 0, jsonUtf8.Length);
                    }
                    var gzContent = new ByteArrayContent(ms.ToArray());
                    gzContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                    gzContent.Headers.ContentEncoding.Add("gzip");
                    reqContent = gzContent;
                }
                else
                {
                    reqContent = new StringContent(json, Utf8NoBom, "application/json");
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = reqContent,
                };

                using var resp = await HttpClientHub.SharedClient.SendAsync(req, cts.Token).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string savedPath = SaveBundleToConfigDisk(bundleText, out int kb);
                    var failRes = new DiagnosticUploadResult
                    {
                        Ok = false,
                        UploadedToCloud = false,
                        LocalSavedPath = savedPath,
                        BundleText = bundleText,
                        BundleKb = kb,
                        DisplayMessage = $"暂时无法连接反馈服务器（HTTP {(int)resp.StatusCode}），问题日志已自动保存到本地并复制",
                    };
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        try { GUIUtility.systemCopyBuffer = bundleText; } catch { }
                        onCompletedOnMain?.Invoke(failRes);
                    });
                    return;
                }

                string reportId = string.Empty;
                string incidentCode = string.Empty;
                try
                {
                    var jo = JObject.Parse(body);
                    incidentCode = (string)jo["incidentCode"] ?? string.Empty;
                    reportId = (string)(jo["reportId"] ?? jo["id"]) ?? string.Empty;
                }
                catch { }

                string displayCode = !string.IsNullOrWhiteSpace(incidentCode) ? incidentCode.Trim() : reportId.Trim();
                int bundleKb = Math.Max(1, (Utf8NoBom.GetByteCount(bundleText) + 1023) / 1024);
                string okMsg = string.IsNullOrWhiteSpace(displayCode)
                    ? "上传成功，问题日志已提交"
                    : $"上传成功 · 反馈单号：{displayCode}（已复制）";
                var okRes = new DiagnosticUploadResult
                {
                    Ok = true,
                    UploadedToCloud = true,
                    IncidentCode = displayCode,
                    DisplayMessage = okMsg,
                    BundleText = bundleText,
                    BundleKb = bundleKb,
                };
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (!string.IsNullOrWhiteSpace(displayCode))
                    {
                        try { GUIUtility.systemCopyBuffer = displayCode; } catch { }
                    }
                    onCompletedOnMain?.Invoke(okRes);
                });
            }
            catch (Exception)
            {
                string savedPath = string.Empty;
                int kb = 0;
                if (!string.IsNullOrEmpty(bundleText))
                {
                    try
                    {
                        savedPath = SaveBundleToConfigDisk(bundleText, out kb);
                    }
                    catch { }
                }
                string errMsg = !string.IsNullOrEmpty(bundleText)
                    ? "暂时无法连接反馈服务器，问题日志已自动保存到本地并复制"
                    : "暂时无法连接反馈服务器，请稍后重试";
                var errRes = new DiagnosticUploadResult
                {
                    Ok = false,
                    UploadedToCloud = false,
                    LocalSavedPath = savedPath,
                    BundleText = bundleText,
                    BundleKb = kb,
                    DisplayMessage = errMsg,
                };
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (!string.IsNullOrEmpty(bundleText))
                    {
                        try { GUIUtility.systemCopyBuffer = bundleText; } catch { }
                    }
                    onCompletedOnMain?.Invoke(errRes);
                });
            }
            finally
            {
                Interlocked.Exchange(ref _uploadInFlight, 0);
            }
        });
    }

    private static string SaveBundleToConfigDisk(string bundleText, out int kb)
    {
        string cfgDir = Paths.ConfigPath;
        if (string.IsNullOrWhiteSpace(cfgDir))
        {
            cfgDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "config");
        }
        Directory.CreateDirectory(cfgDir);

        string outPath = Path.Combine(cfgDir, "bazaar_pc_diag_bundle.txt");
        string legacyPath = Path.Combine(cfgDir, "bazaar_diag_report.txt");
        byte[] utf8 = Utf8NoBom.GetBytes(bundleText ?? string.Empty);
        File.WriteAllBytes(outPath, utf8);
        try { File.WriteAllBytes(legacyPath, utf8); } catch { }
        kb = Math.Max(1, (utf8.Length + 1023) / 1024);
        return outPath;
    }

    internal static string BuildDesensitizedBundleText(MainThreadSnapshot snap, string serverBundleJson)
        => BuildDesensitizedBundleText(snap, serverBundleJson, incidentSnapshotText: null);

    internal static string BuildDesensitizedBundleText(MainThreadSnapshot snap, string serverBundleJson, string incidentSnapshotText)
    {
        var sb = new StringBuilder(8192);
        sb.AppendLine("=== The Bazaar PC 轻量化诊断包 (自动脱敏) ===");
        sb.AppendLine($"GeneratedAtUtc: {snap.GeneratedUtc:O}");
        sb.AppendLine($"PluginVersion: BazaarLauncher v{snap.PluginVersion} | PreloaderMask=0x{snap.PreloaderMask:X2} | HotpathPatches={snap.HotpathPatchCount}");
        sb.AppendLine($"OS: {snap.Os}");
        sb.AppendLine($"CPU: {snap.Cpu} | RAM: {snap.RamMb} MB");
        sb.AppendLine($"GPU: {snap.GpuName} | API: {snap.GpuApi} | VRAM: {snap.VramMb} MB | Driver: {snap.GpuDriverVersion}");
        sb.AppendLine($"Display: {snap.Resolution}");
        sb.AppendLine($"Server: {snap.ServerBase}");
        sb.AppendLine($"Context: Scene={snap.SceneName} | AppState={snap.AppStateName} | RunState={snap.RunStateName}");

        if (snap.Perf != null)
        {
            sb.AppendLine($"Perf: FPS={snap.Perf.Fps:0.0} | 1%Low={snap.Perf.OnePercentLowFps:0.0} | FrameMs={snap.Perf.FrameTimeMs:0.00} | HeapMB={snap.Perf.ManagedHeapMb:0.0} | PingMs={snap.Perf.PingMs} | Profile={snap.Perf.ActiveProfile} | CustomTex={snap.Perf.CachedCustomTextures}({snap.Perf.CachedCustomTextureVramMb:0.00}MB)");
        }
        sb.AppendLine($"CloudGuard: Allowed={CloudGuard.AllowedCount}, Blocked={CloudGuard.BlockedExternalCount} | L10n: Rev={LocalizationOverlayModule.Instance?.OverlayRevision}, Entries={LocalizationOverlayModule.Instance?.OverlayEntryCount}");
        sb.AppendLine();

        // 1. Unity Error/Exception/Assert 环形缓冲
        var unityErrors = DiagLog.GetUnityErrorSnapshot();
        sb.AppendLine($"--- Unity Error/Exception 环形缓冲 (累计 {DiagLog.TotalUnityErrorsCaptured}, 去重保留 {unityErrors.Length}) ---");
        if (unityErrors.Length == 0)
        {
            sb.AppendLine("(无错误/异常记录)");
        }
        else
        {
            for (int i = 0; i < unityErrors.Length; i++)
            {
                var e = unityErrors[i];
                sb.AppendLine($"[{e.LastUtc:HH:mm:ss}] [{e.Level}] (x{e.Count}) {e.Message}");
                if (!string.IsNullOrEmpty(e.StackHead))
                {
                    sb.AppendLine("    " + e.StackHead.Replace("\r\n", " | ").Replace("\n", " | "));
                }
            }
        }
        sb.AppendLine();

        // 2. DiagLog 节流吞异常摘要
        var swallowed = DiagLog.GetRecentSwallowedSnapshot();
        sb.AppendLine($"--- DiagLog 节流异常摘要 (累计 {DiagLog.TotalSwallowedCount}, 最近 {swallowed.Length} 条) ---");
        for (int i = 0; i < swallowed.Length; i++)
        {
            sb.AppendLine(swallowed[i]);
        }
        sb.AppendLine();

        // 3. 模块健康与 Harmony 补丁明细
        sb.AppendLine("--- 模块健康与 Harmony 补丁 ---");
        if (snap.Modules != null)
        {
            for (int i = 0; i < snap.Modules.Count; i++)
            {
                var m = snap.Modules[i];
                sb.AppendLine($"[{m.Category}] {m.ModId} | State={m.State} | En={m.Enabled} | Patch={m.PatchSucceeded}/{m.PatchAttempted}(Deg={m.PatchDegraded}) | Faults={m.FaultCount} | Err={m.LastError}");
            }
        }
        sb.AppendLine();

        // 3b. 兼容审计拦截统计与第三方 BepInEx 插件清单
        if (snap.CompatStats != null && snap.CompatStats.Count > 0)
        {
            sb.AppendLine("--- 兼容审计拦截统计 (CompatStats) ---");
            foreach (var kv in snap.CompatStats)
            {
                sb.AppendLine($"  {kv.Key}: {kv.Value}");
            }
            sb.AppendLine();
        }
        try
        {
            var plugins = BepInEx.Bootstrap.Chainloader.PluginInfos;
            if (plugins != null && plugins.Count > 0)
            {
                sb.AppendLine($"--- 已加载 BepInEx 插件清单 ({plugins.Count}) ---");
                foreach (var kv in plugins)
                {
                    var meta = kv.Value?.Metadata;
                    sb.AppendLine($"  {kv.Key} | Name={meta?.Name} | Ver={meta?.Version}");
                }
                sb.AppendLine();
            }
        }
        catch { }

        // 3c. 64KB Mmap 抗崩溃飞行环（当前局尾部 + 上一局冻结现场）
        string ringTail = FlightRingBuffer.ReadTailText(8000);
        if (!string.IsNullOrWhiteSpace(ringTail))
        {
            sb.AppendLine("--- 64KB Mmap 飞行环尾部 (bazaar_flight_ring.bin) ---");
            sb.AppendLine(ringTail);
            sb.AppendLine();
        }
        string prevFrozen = FlightRingBuffer.ReadLatestFrozenSessionSummary(4000);
        if (!string.IsNullOrWhiteSpace(prevFrozen))
        {
            sb.AppendLine("--- 上一局启动冻结现场 (prev_crash_bundle) ---");
            sb.AppendLine(prevFrozen);
            sb.AppendLine();
        }

        // 4. BepInEx\LogOutput.log 尾部报错摘录
        var bepErrors = ExtractBepInExTailErrors();
        sb.AppendLine($"--- BepInEx/LogOutput.log 尾部报错/告警摘录 ({bepErrors.Count} 行) ---");
        if (bepErrors.Count == 0)
        {
            sb.AppendLine("(无尾部报错)");
        }
        else
        {
            for (int i = 0; i < bepErrors.Count; i++)
            {
                sb.AppendLine(bepErrors[i]);
            }
        }
        sb.AppendLine();

        // 5. 服务端全要素实战黑匣子快照（活局盘面/背包/技能/多附魔/光环/货架 + 最近 20 盘战斗实战日志 + FlightRecorder）
        bool hasIncident = !string.IsNullOrWhiteSpace(incidentSnapshotText)
            && !incidentSnapshotText.StartsWith("(HTTP ", StringComparison.Ordinal)
            && !incidentSnapshotText.StartsWith("(拉取跳过:", StringComparison.Ordinal);
        sb.AppendLine("--- 服务端全要素实战黑匣子快照 (/api/diagnostics/incident-snapshot, 活局+近20盘实战) ---");
        if (string.IsNullOrWhiteSpace(incidentSnapshotText))
        {
            sb.AppendLine("(未获取到服务端实战快照或当前服务端版本不支持)");
        }
        else if (incidentSnapshotText.Length > MaxIncidentSnapshotChars)
        {
            sb.AppendLine(incidentSnapshotText.Substring(0, MaxIncidentSnapshotChars));
            sb.AppendLine("...(incident snapshot truncated)");
        }
        else
        {
            sb.AppendLine(incidentSnapshotText.TrimEnd());
        }
        sb.AppendLine();

        // 6. 服务端 /api/diagnostics/bundle 补充快照（旧服务端兜底 + 内存/GC 指标）
        int bundleCharCap = hasIncident ? MaxServerBundleCharsWithIncident : MaxServerBundleChars;
        sb.AppendLine("--- 服务端 /api/diagnostics/bundle 补充快照 ---");
        if (string.IsNullOrWhiteSpace(serverBundleJson))
        {
            sb.AppendLine("(未获取到服务端诊断快照或服务端离线)");
        }
        else if (serverBundleJson.Length > bundleCharCap)
        {
            sb.AppendLine(serverBundleJson.Substring(0, bundleCharCap));
            sb.AppendLine("...(server bundle truncated)");
        }
        else
        {
            sb.AppendLine(serverBundleJson);
        }

        string clean = SanitizeText(sb.ToString());
        return TruncateUtf8ToBudget(clean, MaxBundleUtf8Bytes);
    }

    private static async Task<string> TryFetchIncidentSnapshotTextAsync(string serverBase, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverBase)) return string.Empty;
        try
        {
            string url = serverBase.TrimEnd('/') + "/api/diagnostics/incident-snapshot?format=text&combats=20&maxBytes=180000";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            NameAuth.ApplyAuthHeaders(req);
            using var resp = await HttpClientHub.SharedClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return $"(HTTP {(int)resp.StatusCode})";
            }
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"(拉取跳过: {ex.GetType().Name})";
        }
    }

    private static async Task<string> TryFetchServerBundleAsync(string serverBase, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverBase)) return string.Empty;
        try
        {
            string url = serverBase.TrimEnd('/') + "/api/diagnostics/bundle";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            NameAuth.ApplyAuthHeaders(req);
            using var resp = await HttpClientHub.SharedClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return $"(HTTP {(int)resp.StatusCode})";
            }
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"(拉取跳过: {ex.GetType().Name})";
        }
    }

    private static List<string> ExtractBepInExTailErrors()
    {
        var result = new List<string>(MaxBepInExErrorLines);
        try
        {
            string bepRoot = Paths.BepInExRootPath;
            if (string.IsNullOrWhiteSpace(bepRoot))
            {
                bepRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx");
            }
            string logPath = Path.Combine(bepRoot, "LogOutput.log");
            if (!File.Exists(logPath)) return result;

            string tail;
            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                int toRead = (int)Math.Min(len, MaxBepInExTailReadBytes);
                if (len > toRead) fs.Seek(len - toRead, SeekOrigin.Begin);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                tail = Encoding.UTF8.GetString(buf, 0, read);
            }

            string[] lines = tail.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.IndexOf("[Error", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("[Fatal", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("[Warning", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (result.Count >= MaxBepInExErrorLines)
                    {
                        result.RemoveAt(0);
                    }
                    result.Add(line.Length <= 300 ? line : line.Substring(0, 300) + "...");
                }
            }
        }
        catch { }
        return result;
    }

    internal static string SanitizeText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        string text = raw;

        try
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                text = text.Replace(userProfile, "<USER_HOME>");
                text = text.Replace(userProfile.Replace('\\', '/'), "<USER_HOME>");
            }
        }
        catch { }

        text = Regex.Replace(text, @"(?i)([A-Z]:[\\/]+Users[\\/]+)([^\\/\s""'<>|]+)", "$1<REDACTED_USER>");
        text = Regex.Replace(text, @"(?i)(/home/|/Users/)([^/\s""'<>|]+)", "$1<REDACTED_USER>");
        text = Regex.Replace(text, @"(?i)(https?://)([^/\s:@""']+):([^/\s@""']+)@", "$1<REDACTED_CRED>@");
        text = Regex.Replace(text, @"(?i)(Bearer\s+)(?!\[REDACTED\]|<REDACTED_TOKEN>)([A-Za-z0-9\-._~+/=]{6,})", "$1<REDACTED_TOKEN>");
        text = Regex.Replace(text, @"(?i)((?:GameDriverToken|AccessToken|RefreshToken|AuthToken|X-Workshop-Token|X-Planner-Session|Authorization|Password|PasswordHash|AuthSecret|AuthSecretHash|Secret)\s*[:=]\s*""?)(?!\[REDACTED|<REDACTED_)([^""\r\n,;]+)", "$1<REDACTED_TOKEN>");
        text = Regex.Replace(text, @"(?i)(?:\$2[aby]\$\d{2}\$[./A-Za-z0-9]{20,}|pbkdf2(?::sha\d+)?\$[^\s"",;]+|argon2(?:id|i|d)?\$[^\s"",;]+)", "<REDACTED_HASH>");
        text = Regex.Replace(text, @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", "<REDACTED_EMAIL>");
        text = Regex.Replace(text, @"(?i)(?<!Driver\s)(?<!Version\s)(?<!v)(?<![\d\.])(?!(?:127\.0\.0\.1|0\.0\.0\.0)(?![\d\.]))(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\d\.])", "<REDACTED_IP>");

        try
        {
            string machine = Environment.MachineName;
            if (!string.IsNullOrWhiteSpace(machine) && machine.Length >= 3)
            {
                text = Regex.Replace(text, Regex.Escape(machine), "<REDACTED_HOST>", RegexOptions.IgnoreCase);
            }
            string user = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(user) && user.Length >= 3)
            {
                text = Regex.Replace(text, Regex.Escape(user), "<REDACTED_USER>", RegexOptions.IgnoreCase);
            }
        }
        catch { }

        return text;
    }

    private static string TruncateUtf8ToBudget(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        byte[] bytes = Utf8NoBom.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;

        const string suffix = "\n...(truncated to <=256KB budget)";
        int budget = Math.Max(256, maxBytes - Utf8NoBom.GetByteCount(suffix));
        int cut = budget;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }
        return Utf8NoBom.GetString(bytes, 0, cut) + suffix;
    }

    private static string ResolvePluginVersion()
    {
        try
        {
            if (typeof(BazaarLauncherPlugin).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is System.Reflection.AssemblyInformationalVersionAttribute[] attrs && attrs.Length > 0)
            {
                return attrs[0].InformationalVersion.Split('+')[0];
            }
            return typeof(BazaarLauncherPlugin).Assembly.GetName().Version?.ToString(3) ?? BazaarLauncherPlugin.PluginVersion;
        }
        catch
        {
            return BazaarLauncherPlugin.PluginVersion;
        }
    }

    private static string SafeSystemInfo(Func<string> getter)
    {
        try { return getter() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static int SafeSystemInfoInt(Func<int> getter)
    {
        try { return getter(); }
        catch { return 0; }
    }
}
