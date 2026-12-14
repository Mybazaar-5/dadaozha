using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>
/// 外置可选节点预设（hub-presets.json）的不可变配置快照。
/// 开源默认态（无 hub-presets.json）恒为 Empty：不硬编码任何私人远程服务器地址，默认首选本地单机模式。
/// </summary>
public sealed class HubPresetConfig
{
    public static HubPresetConfig Empty { get; } = new(
        hasPresetRemote: false,
        presetRemoteUrl: string.Empty,
        presetRemoteName: "预设远程服",
        presetRemoteShortName: "远程服",
        presetRemoteSubtitle: "未配置外置预设节点");

    public bool HasPresetRemote { get; }
    public string PresetRemoteUrl { get; }
    public string PresetRemoteName { get; }
    public string PresetRemoteShortName { get; }
    public string PresetRemoteSubtitle { get; }
    public string OssPublicBaseUrl { get; }
    public string OssManifestPublicKeyB64 { get; }
    public bool HasOssPublicBaseUrl => !string.IsNullOrWhiteSpace(OssPublicBaseUrl);

    public ServerMode DefaultMode => HasPresetRemote ? ServerMode.PresetRemote : ServerMode.LocalStandalone;

    public HubPresetConfig(
        bool hasPresetRemote,
        string presetRemoteUrl,
        string presetRemoteName,
        string presetRemoteShortName,
        string presetRemoteSubtitle,
        string? ossPublicBaseUrl = null,
        string? ossManifestPublicKeyB64 = null)
    {
        HasPresetRemote = hasPresetRemote;
        PresetRemoteUrl = presetRemoteUrl;
        PresetRemoteName = presetRemoteName;
        PresetRemoteShortName = presetRemoteShortName;
        PresetRemoteSubtitle = presetRemoteSubtitle;
        OssPublicBaseUrl = ossPublicBaseUrl?.Trim() ?? string.Empty;
        OssManifestPublicKeyB64 = ossManifestPublicKeyB64?.Trim() ?? string.Empty;
    }
}

/// <summary>
/// 外置可选 hub-presets.json 加载器（P0-46 根治核心）：
/// 1. 彻底废除发版脚本对 .cs 源码的硬编码字符串替换；
/// 2. 防碰撞硬不变量：凡指向回环地址（127.0.0.1 / localhost / ::1 / 0.0.0.0）的远程预设一律拒收，
///    从数学上根除 PresetRemoteUrl == LocalStandaloneUrl 碰撞。
/// </summary>
public static class HubPresetLoader
{
    public const string PresetFileName = "hub-presets.json";
    public const string PresetPathEnvVar = "BAZAAR_HUB_PRESETS_PATH";
    public const string EmbeddedDefaultRemoteMetadataKey = "BazaarDefaultRemoteUrl";
    public const string EmbeddedDefaultOssPublicUrlMetadataKey = "BazaarDefaultOssPublicUrl";
    public const string EmbeddedOssManifestPublicKeyMetadataKey = "BazaarOssManifestPublicKeyB64";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 读取构建期写入当前程序集的 AssemblyMetadata("BazaarDefaultRemoteUrl")（Git 源码与公开编译默认空串，100% 零泄露；
    /// 私域正式包通过 -p:BazaarDefaultRemoteUrl=... 注入，自动拒收回环与非法 URL）。
    /// </summary>
    public static string ReadEmbeddedDefaultRemoteUrl(Assembly? assembly = null)
    {
        string raw = ReadEmbeddedMetadataValue(EmbeddedDefaultRemoteMetadataKey, assembly);
        return NormalizeValidRemoteUrl(raw);
    }

    /// <summary>
    /// 读取构建期写入当前程序集的 AssemblyMetadata("BazaarDefaultOssPublicUrl")（默认空串，自动拒收回环与非法 URL）。
    /// </summary>
    public static string ReadEmbeddedDefaultOssPublicUrl(Assembly? assembly = null)
    {
        string raw = ReadEmbeddedMetadataValue(EmbeddedDefaultOssPublicUrlMetadataKey, assembly);
        return NormalizeValidRemoteUrl(raw);
    }

    /// <summary>
    /// 读取构建期写入当前程序集的 AssemblyMetadata("BazaarOssManifestPublicKeyB64")（默认空串）。
    /// </summary>
    public static string ReadEmbeddedOssManifestPublicKeyB64(Assembly? assembly = null)
    {
        return ReadEmbeddedMetadataValue(EmbeddedOssManifestPublicKeyMetadataKey, assembly);
    }

    private static string ReadEmbeddedMetadataValue(string key, Assembly? assembly = null)
    {
        try
        {
            Assembly targetAsm = assembly ?? typeof(HubPresetLoader).Assembly;
            foreach (AssemblyMetadataAttribute attr in targetAsm.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(attr.Key, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(attr.Value))
                {
                    return attr.Value.Trim();
                }
            }
        }
        catch
        {
            // 忽略反射异常，优雅降级
        }
        return string.Empty;
    }

    public static HubPresetConfig CreateEmbeddedFallbackConfig(
        string? rawRemoteUrl,
        string? rawOssPublicBaseUrl = null,
        string? rawOssManifestPublicKeyB64 = null)
    {
        string normalized = NormalizeValidRemoteUrl(rawRemoteUrl);
        string normalizedOss = NormalizeValidRemoteUrl(rawOssPublicBaseUrl);
        string ossKey = rawOssManifestPublicKeyB64?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(normalized))
        {
            if (string.IsNullOrEmpty(normalizedOss) && string.IsNullOrEmpty(ossKey))
                return HubPresetConfig.Empty;

            return new HubPresetConfig(
                hasPresetRemote: false,
                presetRemoteUrl: string.Empty,
                presetRemoteName: "预设远程服",
                presetRemoteShortName: "远程服",
                presetRemoteSubtitle: "未配置外置预设节点",
                ossPublicBaseUrl: normalizedOss,
                ossManifestPublicKeyB64: ossKey);
        }

        return new HubPresetConfig(
            hasPresetRemote: true,
            presetRemoteUrl: normalized,
            presetRemoteName: "大盗扎官方云服",
            presetRemoteShortName: "云服",
            presetRemoteSubtitle: "官方云端节点",
            ossPublicBaseUrl: normalizedOss,
            ossManifestPublicKeyB64: ossKey);
    }

    public static bool IsPresetExplicitlyDisabled(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!TryGetPropertyIgnoreCase(root, "defaultRemote", out JsonElement remoteEl) ||
                remoteEl.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            return TryGetPropertyIgnoreCase(remoteEl, "enabled", out JsonElement enabledEl) &&
                   enabledEl.ValueKind == JsonValueKind.False;
        }
        catch
        {
            return false;
        }
    }

    public static HubPresetConfig Load(string? explicitPath = null)
    {
        foreach (string candidate in EnumerateCandidatePaths(explicitPath))
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                continue;

            try
            {
                string json = File.ReadAllText(candidate, Encoding.UTF8);
                if (IsPresetExplicitlyDisabled(json))
                {
                    return HubPresetConfig.Empty;
                }
                HubPresetConfig parsed = Parse(json);
                if (string.IsNullOrWhiteSpace(explicitPath))
                {
                    string mergedOssUrl = !string.IsNullOrEmpty(parsed.OssPublicBaseUrl)
                        ? parsed.OssPublicBaseUrl
                        : ReadEmbeddedDefaultOssPublicUrl();
                    string mergedOssKey = !string.IsNullOrEmpty(parsed.OssManifestPublicKeyB64)
                        ? parsed.OssManifestPublicKeyB64
                        : ReadEmbeddedOssManifestPublicKeyB64();
                    if (!string.Equals(mergedOssUrl, parsed.OssPublicBaseUrl, StringComparison.Ordinal) ||
                        !string.Equals(mergedOssKey, parsed.OssManifestPublicKeyB64, StringComparison.Ordinal))
                    {
                        parsed = new HubPresetConfig(
                            hasPresetRemote: parsed.HasPresetRemote,
                            presetRemoteUrl: parsed.PresetRemoteUrl,
                            presetRemoteName: parsed.PresetRemoteName,
                            presetRemoteShortName: parsed.PresetRemoteShortName,
                            presetRemoteSubtitle: parsed.PresetRemoteSubtitle,
                            ossPublicBaseUrl: mergedOssUrl,
                            ossManifestPublicKeyB64: mergedOssKey);
                    }
                }
                if (parsed.HasPresetRemote && string.IsNullOrWhiteSpace(explicitPath))
                {
                    TrySyncPresetToLocalAppData(candidate, json);
                }
                return parsed;
            }
            catch
            {
                // 损坏的外置预设文件优雅降级至开源默认态，绝不阻断启动器启动
                return HubPresetConfig.Empty;
            }
        }

        if (string.IsNullOrWhiteSpace(explicitPath))
        {
            string embedded = ReadEmbeddedDefaultRemoteUrl();
            string embeddedOssUrl = ReadEmbeddedDefaultOssPublicUrl();
            string embeddedOssKey = ReadEmbeddedOssManifestPublicKeyB64();
            if (!string.IsNullOrEmpty(embedded) ||
                !string.IsNullOrEmpty(embeddedOssUrl) ||
                !string.IsNullOrEmpty(embeddedOssKey))
            {
                return CreateEmbeddedFallbackConfig(embedded, embeddedOssUrl, embeddedOssKey);
            }
        }

        return HubPresetConfig.Empty;
    }

    /// <summary>
    /// 统一云端上报地址解析链（对齐 PcDiagnosticsBundler）：
    /// ① 外置 hub-presets.json（若显式 enabled == false 则严格尊重禁用，直接返回空）；
    /// ② 构建期程序集元数据 AssemblyMetadata("BazaarDefaultRemoteUrl")（非空且非回环）；
    /// ③ 当前活跃远端服 / 启动器自定义远端服地址。
    /// </summary>
    public static string ResolveEffectiveRemoteReportUrlCore(
        bool hasExternalPresetFile,
        bool externalPresetEnabled,
        string? externalPresetUrl,
        string? embeddedDefaultRemoteUrl,
        string? activeServerBase,
        string? customServerUrl)
    {
        if (hasExternalPresetFile)
        {
            if (!externalPresetEnabled)
            {
                return string.Empty;
            }
            string validExt = NormalizeValidRemoteUrl(externalPresetUrl);
            if (!string.IsNullOrEmpty(validExt))
            {
                return validExt;
            }
        }

        string validEmbedded = NormalizeValidRemoteUrl(embeddedDefaultRemoteUrl);
        if (!string.IsNullOrEmpty(validEmbedded))
        {
            return validEmbedded;
        }

        string validActive = NormalizeValidRemoteUrl(activeServerBase);
        if (!string.IsNullOrEmpty(validActive))
        {
            return validActive;
        }

        return NormalizeValidRemoteUrl(customServerUrl);
    }

    public static string? ResolveEffectiveRemoteReportUrl(
        HubPresetConfig? preset = null,
        string? activeServerBase = null,
        string? customServerUrl = null)
    {
        var (_, _, diskConfig, explicitlyDisabled) = TryLocateDiskPreset(explicitPath: null, appDataBaseDirOverride: null);
        bool hasExternal = explicitlyDisabled || diskConfig.HasPresetRemote;
        string? externalUrl = diskConfig.HasPresetRemote
            ? diskConfig.PresetRemoteUrl
            : (preset?.HasPresetRemote == true ? preset.PresetRemoteUrl : null);
        if (!hasExternal && preset?.HasPresetRemote == true)
        {
            hasExternal = true;
        }

        string resolved = ResolveEffectiveRemoteReportUrlCore(
            hasExternalPresetFile: hasExternal,
            externalPresetEnabled: !explicitlyDisabled,
            externalPresetUrl: externalUrl,
            embeddedDefaultRemoteUrl: ReadEmbeddedDefaultRemoteUrl(),
            activeServerBase: activeServerBase,
            customServerUrl: customServerUrl);
        return string.IsNullOrEmpty(resolved) ? null : resolved;
    }

    private static string NormalizeValidRemoteUrl(string? rawUrl)
    {
        string normalized = LauncherConfigService.NormalizeServerUrl(rawUrl);
        if (string.IsNullOrWhiteSpace(normalized))
            return string.Empty;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            IsLoopbackOrAnyHost(uri.Host))
        {
            return string.Empty;
        }
        return normalized;
    }

    /// <summary>
    /// 构造标准外置 hub-presets.json 内容（严禁指向回环地址；无有效远程地址时返回 null）。
    /// </summary>
    public static string? BuildPresetJson(
        string? remoteUrl,
        string? name = null,
        string? shortName = null,
        string? subtitle = null)
    {
        string normalized = LauncherConfigService.NormalizeServerUrl(remoteUrl);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            IsLoopbackOrAnyHost(uri.Host))
        {
            return null;
        }

        var payload = new
        {
            defaultRemote = new
            {
                enabled = true,
                name = string.IsNullOrWhiteSpace(name) ? "预设远程服" : name.Trim(),
                shortName = string.IsNullOrWhiteSpace(shortName) ? "远程服" : shortName.Trim(),
                subtitle = string.IsNullOrWhiteSpace(subtitle)
                    ? normalized.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
                                .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                    : subtitle.Trim(),
                url = normalized
            }
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private static (string? SourcePath, string? RawJson, HubPresetConfig Config, bool ExplicitlyDisabled) TryLocateDiskPreset(
        string? explicitPath,
        string? appDataBaseDirOverride)
    {
        foreach (string candidate in EnumerateCandidatePaths(explicitPath, appDataBaseDirOverride))
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                continue;
            try
            {
                string json = File.ReadAllText(candidate, Encoding.UTF8);
                if (IsPresetExplicitlyDisabled(json))
                {
                    return (Path.GetFullPath(candidate), json, HubPresetConfig.Empty, true);
                }
                HubPresetConfig parsed = Parse(json);
                if (parsed.HasPresetRemote)
                {
                    return (Path.GetFullPath(candidate), json, parsed, false);
                }
            }
            catch
            {
                // 跳过损坏文件继续回退下一候选位置
            }
        }
        return (null, null, HubPresetConfig.Empty, false);
    }

    /// <summary>
    /// 解析当前有效预设（外置 hub-presets.json 优先，显式 enabled == false 尊重禁用；
    /// 运行态外置缺失时自动回退程序集构建期注入的 BazaarDefaultRemoteUrl，不含回环地址）。
    /// </summary>
    public static (string? SourcePath, string? RawJson, HubPresetConfig Config) TryLocateEffectivePreset(
        string? explicitPath = null,
        string? appDataBaseDirOverride = null)
    {
        var (sourcePath, rawJson, parsed, explicitlyDisabled) = TryLocateDiskPreset(explicitPath, appDataBaseDirOverride);
        if (explicitlyDisabled)
        {
            return (null, null, HubPresetConfig.Empty);
        }
        if (parsed.HasPresetRemote)
        {
            return (sourcePath, rawJson, parsed);
        }

        if (string.IsNullOrWhiteSpace(explicitPath) && string.IsNullOrWhiteSpace(appDataBaseDirOverride))
        {
            string embedded = ReadEmbeddedDefaultRemoteUrl();
            if (!string.IsNullOrEmpty(embedded))
            {
                string? generated = BuildPresetJson(
                    embedded,
                    name: "大盗扎官方云服",
                    shortName: "云服",
                    subtitle: "官方云端节点");
                if (!string.IsNullOrWhiteSpace(generated))
                {
                    return (null, generated, Parse(generated));
                }
            }
        }

        return (null, null, HubPresetConfig.Empty);
    }

    /// <summary>
    /// 将当前有效 hub-presets.json 原子同步至 %LOCALAPPDATA%\BazaarHub\hub-presets.json、
    /// &lt;GameRoot&gt;\BepInEx\config\hub-presets.json 与 &lt;GameRoot&gt;\BepInEx\plugins\hub-presets.json，
    /// 并默认设置进程环境变量 BAZAAR_HUB_PRESETS_PATH 供子进程 TheBazaar.exe 自动继承。
    /// </summary>
    public static string? SyncPresetToGameAndAppData(
        string? gameDir,
        string? explicitSourcePath = null,
        string? fallbackRemoteUrl = null,
        string? appDataBaseDirOverride = null,
        bool setProcessEnvVar = true,
        Action<string>? log = null)
    {
        var (sourcePath, rawJson, parsed) = TryLocateEffectivePreset(explicitSourcePath, appDataBaseDirOverride);
        if (!parsed.HasPresetRemote && !string.IsNullOrWhiteSpace(fallbackRemoteUrl))
        {
            string? generated = BuildPresetJson(fallbackRemoteUrl);
            if (!string.IsNullOrWhiteSpace(generated))
            {
                rawJson = generated;
                parsed = Parse(generated);
            }
        }

        if (!parsed.HasPresetRemote || string.IsNullOrWhiteSpace(rawJson))
            return null;

        string? preferredEnvPath = null;
        string appDataRoot = !string.IsNullOrWhiteSpace(appDataBaseDirOverride)
            ? appDataBaseDirOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(appDataRoot))
        {
            string appDataTarget = Path.Combine(appDataRoot, "BazaarHub", PresetFileName);
            if (TryWritePresetIfChanged(appDataTarget, rawJson))
            {
                preferredEnvPath ??= Path.GetFullPath(appDataTarget);
            }
        }

        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            string cfgTarget = Path.Combine(gameDir, "BepInEx", "config", PresetFileName);
            if (TryWritePresetIfChanged(cfgTarget, rawJson))
            {
                // 游戏目录 BepInEx\config 下的预设优先作为 BAZAAR_HUB_PRESETS_PATH 传递给游戏进程
                preferredEnvPath = Path.GetFullPath(cfgTarget);
            }

            string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
            if (Directory.Exists(pluginsDir) || Directory.Exists(Path.Combine(gameDir, "BepInEx")))
            {
                string pluginsTarget = Path.Combine(pluginsDir, PresetFileName);
                TryWritePresetIfChanged(pluginsTarget, rawJson);
            }
        }

        preferredEnvPath ??= sourcePath;
        if (setProcessEnvVar && !string.IsNullOrWhiteSpace(preferredEnvPath))
        {
            try
            {
                Environment.SetEnvironmentVariable(PresetPathEnvVar, preferredEnvPath);
            }
            catch
            {
                // 忽略极端受限环境设置环境变量异常
            }
        }

        log?.Invoke("[预设同步] 已同步外置云服预设 hub-presets.json 至游戏目录与本地缓存（支持局内一键上报云端）。");
        return preferredEnvPath;
    }

    /// <summary>
    /// 当 UpdateSyncService 成功连上任意非回环远程服热更时：若本地尚无有效预设，
    /// 自动将该远端地址缓存为 hub-presets.json 并同步至游戏目录，让老包玩家热更后即可直接一键上报云端。
    /// 若本地已有合法预设文件，则不覆写已有预设，仅补齐游戏目录同步。
    /// </summary>
    public static bool TryCacheRemoteUrlAsPresetIfAbsent(
        string? remoteServerBase,
        string? gameDir = null,
        string? appDataBaseDirOverride = null,
        bool setProcessEnvVar = true,
        Action<string>? log = null)
    {
        var existing = TryLocateEffectivePreset(explicitPath: null, appDataBaseDirOverride: appDataBaseDirOverride);
        if (existing.Config.HasPresetRemote)
        {
            if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
            {
                SyncPresetToGameAndAppData(
                    gameDir,
                    explicitSourcePath: existing.SourcePath,
                    appDataBaseDirOverride: appDataBaseDirOverride,
                    setProcessEnvVar: setProcessEnvVar,
                    log: null);
            }
            return false;
        }

        string? json = BuildPresetJson(remoteServerBase, name: "大盗扎云服", shortName: "云服");
        if (string.IsNullOrWhiteSpace(json))
            return false;

        string? synced = SyncPresetToGameAndAppData(
            gameDir,
            explicitSourcePath: null,
            fallbackRemoteUrl: remoteServerBase,
            appDataBaseDirOverride: appDataBaseDirOverride,
            setProcessEnvVar: setProcessEnvVar,
            log: null);

        if (!string.IsNullOrWhiteSpace(synced))
        {
            HubPresetRegistry.Refresh();
            log?.Invoke("[预设缓存] 已将本次热更的远程服务器自动缓存为外置 hub-presets.json，后续单机/联机均可一键上报诊断包。");
            return true;
        }
        return false;
    }

    public static HubPresetConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return HubPresetConfig.Empty;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return HubPresetConfig.Empty;

            // 读取可选 OSS 在线更新源配置（支持顶层字段或 oss 嵌套对象，自动拒收回环 URL）
            string ossPublicBaseUrl = ExtractOssPublicBaseUrl(root);
            string ossManifestPublicKeyB64 = ExtractOssManifestPublicKeyB64(root);

            bool hasValidRemote = false;
            string normalizedUrl = string.Empty;
            string name = "预设远程服";
            string shortName = "远程服";
            string subtitle = "未配置外置预设节点";

            if (TryGetPropertyIgnoreCase(root, "defaultRemote", out JsonElement remoteEl) &&
                remoteEl.ValueKind == JsonValueKind.Object)
            {
                bool explicitlyDisabled = TryGetPropertyIgnoreCase(remoteEl, "enabled", out JsonElement enabledEl) &&
                                          enabledEl.ValueKind == JsonValueKind.False;
                if (!explicitlyDisabled)
                {
                    string rawUrl = GetString(remoteEl, "url");
                    string candidateUrl = NormalizeValidRemoteUrl(rawUrl);
                    // 防碰撞硬不变量：绝不允许远程预设指向本机回环或 0.0.0.0
                    if (!string.IsNullOrEmpty(candidateUrl))
                    {
                        hasValidRemote = true;
                        normalizedUrl = candidateUrl;

                        string parsedName = GetString(remoteEl, "name");
                        if (!string.IsNullOrWhiteSpace(parsedName)) name = parsedName.Trim();

                        string parsedShort = GetString(remoteEl, "shortName");
                        if (!string.IsNullOrWhiteSpace(parsedShort)) shortName = parsedShort.Trim();

                        string parsedSub = GetString(remoteEl, "subtitle");
                        subtitle = string.IsNullOrWhiteSpace(parsedSub)
                            ? normalizedUrl.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
                                           .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                            : parsedSub.Trim();
                    }
                }
            }

            if (!hasValidRemote &&
                string.IsNullOrEmpty(ossPublicBaseUrl) &&
                string.IsNullOrEmpty(ossManifestPublicKeyB64))
            {
                return HubPresetConfig.Empty;
            }

            return new HubPresetConfig(
                hasPresetRemote: hasValidRemote,
                presetRemoteUrl: normalizedUrl,
                presetRemoteName: name,
                presetRemoteShortName: shortName,
                presetRemoteSubtitle: subtitle,
                ossPublicBaseUrl: ossPublicBaseUrl,
                ossManifestPublicKeyB64: ossManifestPublicKeyB64);
        }
        catch
        {
            return HubPresetConfig.Empty;
        }
    }

    public static bool IsLoopbackOrAnyHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        string clean = host.Trim().Trim('[', ']');
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "::", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(clean, out IPAddress? ip))
        {
            return IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip);
        }

        return false;
    }

    /// <summary>
    /// 精确判定地址是否为本机单机托管端点（回环主机 127.0.0.1 / localhost / ::1 且路径为空或 /，
    /// 且端口为默认 8080、自动避让候选池 [18080, 28080, 18081..18099] 或当前托管生效端口）。
    /// 注意：不误抢占 127.0.0.1:9090 等玩家自定义本机端口。
    /// </summary>
    public static bool IsLocalStandaloneEndpoint(string? normalizedUrl, int? activeStandalonePort = null)
    {
        if (string.IsNullOrWhiteSpace(normalizedUrl))
            return false;

        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out Uri? uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        string cleanHost = uri.Host.Trim().Trim('[', ']');
        bool isLoopback = string.Equals(cleanHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
                          (IPAddress.TryParse(cleanHost, out IPAddress? ip) && IPAddress.IsLoopback(ip));
        if (!isLoopback)
            return false;

        int runtimeActivePort = activeStandalonePort ?? StandaloneServerHost.CurrentActiveStandalonePort;
        bool portMatched = StandaloneServerHost.IsStandaloneCandidatePort(uri.Port) ||
                           (runtimeActivePort > 0 && uri.Port == runtimeActivePort);
        if (!portMatched)
            return false;

        string path = uri.AbsolutePath.TrimEnd('/');
        return string.IsNullOrEmpty(path);
    }

    private static IEnumerable<string> EnumerateCandidatePaths(string? explicitPath, string? appDataBaseDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            yield return explicitPath;
            yield break;
        }

        string? envPath = Environment.GetEnvironmentVariable(PresetPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            yield return envPath;
        }

        if (string.IsNullOrWhiteSpace(appDataBaseDirOverride))
        {
            yield return Path.Combine(AppContext.BaseDirectory, PresetFileName);
        }

        string appData = !string.IsNullOrWhiteSpace(appDataBaseDirOverride)
            ? appDataBaseDirOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            yield return Path.Combine(appData, "BazaarHub", PresetFileName);
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryWritePresetIfChanged(string targetPath, string json)
    {
        try
        {
            string fullDst = Path.GetFullPath(targetPath);
            if (File.Exists(fullDst))
            {
                string existing = File.ReadAllText(fullDst, Encoding.UTF8);
                if (string.Equals(existing, json, StringComparison.Ordinal))
                    return true;
            }
            string? dir = Path.GetDirectoryName(fullDst);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = $"{fullDst}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, fullDst, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TrySyncPresetToLocalAppData(string sourcePath, string json)
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(appData)) return;
            string targetPath = Path.Combine(appData, "BazaarHub", PresetFileName);
            if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
                return;
            TryWritePresetIfChanged(targetPath, json);
        }
        catch
        {
            // 同步缓存失败静默忽略，绝不阻断 Hub 启动
        }
    }

    private static string ExtractOssPublicBaseUrl(JsonElement root)
    {
        string raw = GetString(root, "ossPublicBaseUrl");
        if (string.IsNullOrWhiteSpace(raw) &&
            TryGetPropertyIgnoreCase(root, "oss", out JsonElement ossEl) &&
            ossEl.ValueKind == JsonValueKind.Object)
        {
            raw = GetString(ossEl, "publicBaseUrl");
            if (string.IsNullOrWhiteSpace(raw))
                raw = GetString(ossEl, "ossPublicBaseUrl");
        }
        return NormalizeValidRemoteUrl(raw);
    }

    private static string ExtractOssManifestPublicKeyB64(JsonElement root)
    {
        string raw = GetString(root, "ossManifestPublicKeyB64");
        if (string.IsNullOrWhiteSpace(raw) &&
            TryGetPropertyIgnoreCase(root, "oss", out JsonElement ossEl) &&
            ossEl.ValueKind == JsonValueKind.Object)
        {
            raw = GetString(ossEl, "manifestPublicKeyB64");
            if (string.IsNullOrWhiteSpace(raw))
                raw = GetString(ossEl, "ossManifestPublicKeyB64");
        }
        return raw.Trim();
    }

    private static string GetString(JsonElement obj, string name)
    {
        return TryGetPropertyIgnoreCase(obj, name, out JsonElement val) && val.ValueKind == JsonValueKind.String
            ? (val.GetString() ?? string.Empty)
            : string.Empty;
    }
}

/// <summary>进程级当前外置预设入口（支持热更缓存新预设后实时刷新）。</summary>
public static class HubPresetRegistry
{
    private static readonly object Sync = new();
    private static HubPresetConfig? _current;

    public static HubPresetConfig Current
    {
        get
        {
            lock (Sync)
            {
                return _current ??= HubPresetLoader.Load();
            }
        }
    }

    public static HubPresetConfig Refresh()
    {
        lock (Sync)
        {
            _current = HubPresetLoader.Load();
            return _current;
        }
    }
}
