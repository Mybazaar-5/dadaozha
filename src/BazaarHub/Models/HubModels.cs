using System.Reflection;
using BazaarHub.Services;

namespace BazaarHub.Models;

/// <summary>
/// 服务器连接模式枚举（保留 0..3 整数值向后兼容既有 hub-settings.json）。
/// </summary>
public enum ServerMode
{
    /// <summary>可选外置预设远程服（仅当同级或用户目录存在有效 hub-presets.json 时启用）。</summary>
    PresetRemote = 0,

    /// <summary>本地单机离线版（http://127.0.0.1:8080，开源默认首选）。</summary>
    LocalStandalone = 1,

    /// <summary>玩家自定义自建服地址。</summary>
    CustomServer = 2,

    /// <summary>纯净官方原版（设置 Enabled=false，不走自建服）。</summary>
    PureOfficial = 3
}

/// <summary>
/// 游戏安装目录体检结果。
/// </summary>
public sealed class GameInstallInfo
{
    public string GameDirectory { get; init; } = string.Empty;
    public bool Exists { get; init; }
    public bool HasGameExecutable { get; init; }
    public bool HasManagedDirectory { get; init; }
    public bool HasWinhttpProxy { get; init; }
    public bool HasDoorstopConfig { get; init; }
    public bool HasBepInExCore { get; init; }
    public bool HasBazaarLauncherPlugin { get; init; }
    public bool HasBazaarModSdk { get; init; }
    public bool HasBootConfig { get; init; }
    public bool HasAddressablesSettings { get; init; }
    public string? LauncherPluginVersion { get; init; }
    public string SourceHint { get; init; } = string.Empty;
    /// <summary>是否为已隔离 Steam 自动更新的独立客户端目录（存在 dadaozha_client.json）。</summary>
    public bool IsIsolatedStandalone { get; init; }
    /// <summary>是否位于 Steam 库受管路径下（存在被 Steam 自动更新覆盖的风险）。</summary>
    public bool IsSteamManagedDirectory { get; init; }
    /// <summary>独立客户端分轨清单（非独立客户端时为 null）。</summary>
    public StandaloneClientManifest? StandaloneManifest { get; init; }

    /// <summary>核心本体文件是否完整。</summary>
    public bool IsValidGameInstall => Exists && HasGameExecutable && HasManagedDirectory;

    /// <summary>游戏目录路径是否包含中文或其他非英文字符（可能导致游戏内补丁加载异常）。</summary>
    public bool HasNonAsciiPath => StandaloneClientService.HasNonAsciiPath(GameDirectory);

    /// <summary>规范化展示的已安装客户端插件版本号（去除四段末尾 .0 与 +metadata）。</summary>
    public string? DisplayPluginVersion
    {
        get
        {
            string formatted = SemVerComparer.FormatDisplayVersion(LauncherPluginVersion);
            return string.IsNullOrWhiteSpace(formatted) ? null : formatted;
        }
    }

    /// <summary>BepInEx 引导与核心自建服插件是否完整就绪（D7-P1-07：补检 doorstop_config.ini 与 BazaarModSdk.dll）。</summary>
    public bool IsBepInExReady =>
        HasWinhttpProxy &&
        HasDoorstopConfig &&
        HasBepInExCore &&
        HasBazaarLauncherPlugin &&
        HasBazaarModSdk;

    /// <summary>游戏目录中已安装的 BazaarLauncher.dll 版本是否低于当前 BazaarHub 版本（待同步升级）。</summary>
    public bool IsPluginOutdated =>
        IsBepInExReady &&
        !string.IsNullOrWhiteSpace(LauncherPluginVersion) &&
        SemVerComparer.IsLessThan(LauncherPluginVersion, LauncherConstants.HubVersion);

    public string BuildSummaryText()
    {
        if (!IsValidGameInstall)
        {
            return "未检测到有效的《The Bazaar》游戏目录（缺少 TheBazaar.exe 或 TheBazaar_Data\\Managed）";
        }

        string? displayVer = DisplayPluginVersion;
        string pluginVer = string.IsNullOrWhiteSpace(displayVer)
            ? (HasBazaarLauncherPlugin ? "已安装" : "未安装")
            : $"v{displayVer}";

        string trackTag = IsIsolatedStandalone
            ? "独立客户端 · 已隔离 Steam 更新"
            : (IsSteamManagedDirectory ? "Steam 目录 · 建议一键分轨" : "本地目录");

        if (HasNonAsciiPath)
        {
            return $"当前目录路径包含中文或特殊字符（{trackTag}），可能导致无法进游戏，请迁到英文目录或切回 Steam";
        }

        if (IsBepInExReady)
        {
            if (IsPluginOutdated)
            {
                string targetVer = SemVerComparer.FormatDisplayVersion(LauncherConstants.HubVersion);
                return $"已定位游戏本体（{trackTag}）｜ 游戏内旧版插件（{pluginVer}），将更新至 v{targetVer}";
            }

            return $"已定位游戏本体（{trackTag}）｜ 已就绪（BazaarLauncher {pluginVer}）";
        }

        var missing = new List<string>();
        if (!HasWinhttpProxy) missing.Add("winhttp.dll");
        if (!HasDoorstopConfig) missing.Add("doorstop_config.ini");
        if (!HasBepInExCore) missing.Add("BepInEx.dll");
        if (!HasBazaarLauncherPlugin) missing.Add("BazaarLauncher.dll");
        if (!HasBazaarModSdk) missing.Add("BazaarModSdk.dll");
        return $"已定位游戏本体（{trackTag}）｜ 缺少启动组件（{string.Join(" / ", missing)}）";
    }
}

/// <summary>
/// 客户端自建服配置快照（对应 local.thebazaar.bazaarlauncher.cfg 与 player-name.txt）。
/// </summary>
public sealed class LauncherConfigSnapshot
{
    public bool Enabled { get; set; } = true;
    public string ServerBase { get; set; } = LauncherConstants.LocalStandaloneUrl;
    public bool AcceptServerMods { get; set; } = true;
    public string ConfigPlayerName { get; set; } = string.Empty;
    public string PlayerNameFileValue { get; set; } = string.Empty;
    public bool BypassSteam { get; set; } = true;
    public bool UnlockEverything { get; set; } = true;
    public bool FastForwardFirstFight { get; set; } = true;
    public int MaxForegroundFps { get; set; } = 60;
    public int BackgroundFps { get; set; } = 20;
    public bool LazyLoadCosmetics { get; set; } = true;
    public bool ReduceHighConcurrencyVfx { get; set; } = false;

    /// <summary>
    /// 按官方客户端约定解析当前生效昵称（cfg PlayerName > player-name.txt）。
    /// </summary>
    public string EffectivePlayerName =>
        !string.IsNullOrWhiteSpace(ConfigPlayerName)
            ? ConfigPlayerName.Trim()
            : PlayerNameFileValue.Trim();

    /// <summary>
    /// 推断当前对应的服务器模式（优先匹配本机单机回环及自动避让端口，彻底杜绝远程预设碰撞）。
    /// </summary>
    public ServerMode InferServerMode(HubPresetConfig? preset = null, int? activeStandalonePort = null)
    {
        if (!Enabled)
        {
            return ServerMode.PureOfficial;
        }

        string normalized = LauncherConfigService.NormalizeServerUrl(ServerBase);
        if (string.IsNullOrEmpty(normalized) || HubPresetLoader.IsLocalStandaloneEndpoint(normalized, activeStandalonePort))
        {
            return ServerMode.LocalStandalone;
        }

        HubPresetConfig activePreset = preset ?? HubPresetRegistry.Current;
        if (activePreset.HasPresetRemote &&
            string.Equals(normalized, activePreset.PresetRemoteUrl, StringComparison.OrdinalIgnoreCase))
        {
            return ServerMode.PresetRemote;
        }

        return ServerMode.CustomServer;
    }
}

/// <summary>
/// 启动器自身用户偏好设置（保存在 %LocalAppData%\BazaarHub\hub-settings.json）。
/// </summary>
public sealed class HubPreferences
{
    public string LastGameDirectory { get; set; } = string.Empty;
    public ServerMode SelectedMode { get; set; } = ServerMode.LocalStandalone;
    public string CustomServerUrl { get; set; } = "http://127.0.0.1:8080";
    public List<string> SavedCustomServers { get; set; } = new();
    public bool AutoSyncBeforeLaunch { get; set; } = true;
    /// <summary>是否在启动游戏前自动拉取云端新档、退出游戏后自动上传本机最新进度（默认关闭，含严格冲突拦截与自动快照保护）。</summary>
    public bool AutoSyncCloudSave { get; set; } = false;
    /// <summary>用户在自建服模式下的「脱离 Steam 启动依赖」偏好（切入纯净官方原版置灰锁定为 false，切回自建服时自动恢复）。</summary>
    public bool RememberedSelfHostedBypassSteam { get; set; } = true;
    public PerformanceTuningOptions PerformanceOptions { get; set; } = PerformanceTuningOptions.CreateRecommended();
}

/// <summary>
/// 服务器健康与延迟探测结果。
/// </summary>
public sealed class ServerProbeResult
{
    public string ServerUrl { get; init; } = string.Empty;
    public bool IsOnline { get; init; }
    public bool HealthzOk { get; init; }
    public bool PingEndpointSupported { get; init; }
    public long LatencyMs { get; init; } = -1;
    public int? OnlinePlayers { get; init; }
    public int? ActiveRuns { get; init; }
    public int? ActiveLobbies { get; init; }
    public long? UptimeSeconds { get; init; }
    public string? ServerVersion { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// 全局常量与默认路径约定（零私人硬编码 IP）。
/// </summary>
public static class LauncherConstants
{
    private const string FallbackHubVersion = "18.3";
    public const string TargetOfficialClientVersion = "1.0.13638";
    public const string TargetOfficialSteamBuildId = "27551845";

    /// <summary>
    /// 启动器版本号（D7-P1-01：动态读取根级 Directory.Build.props 注入的 AssemblyInformationalVersion）。
    /// </summary>
    public static string HubVersion { get; } = ResolveHubVersion();

    private static string ResolveHubVersion()
    {
        try
        {
            string? info = typeof(LauncherConstants).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plusIdx = info.IndexOf('+');
                string clean = (plusIdx > 0 ? info[..plusIdx] : info).Trim();
                if (!string.IsNullOrWhiteSpace(clean))
                {
                    return clean;
                }
            }
        }
        catch
        {
            // 忽略反射异常回退默认版本号
        }
        return FallbackHubVersion;
    }

    public const string LocalStandaloneUrl = "http://127.0.0.1:8080";
    public const string DoorstopConfigFileName = "doorstop_config.ini";
    public const string LauncherCfgRelativePath = @"BepInEx\config\local.thebazaar.bazaarlauncher.cfg";
    public const string BepInExCfgRelativePath = @"BepInEx\config\BepInEx.cfg";
    public const string BootConfigRelativePath = @"TheBazaar_Data\boot.config";
    public const string AddressablesSettingsRelativePath = @"TheBazaar_Data\StreamingAssets\aa\settings.json";
    public const string PluginsRelativeDir = @"BepInEx\plugins";
    public const string ModCacheRelativeDir = @"BepInEx\config\BazaarModCache";
    public const string ZhOverlayRelativePath = @"BepInEx\config\custom_zh_overlay.json";
    public const string BackupRootFolderName = "_BazaarHubBackups";
    public const string StagingRootFolderName = "_BazaarHubStaging";
    public const string OriginalBackupSubFolder = "original";
    public const string PlayerNameFileName = "player-name.txt";
}
