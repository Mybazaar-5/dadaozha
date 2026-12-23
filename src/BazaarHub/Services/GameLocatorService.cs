using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BazaarHub.Models;
using Microsoft.Win32;

namespace BazaarHub.Services;

/// <summary>
/// 《The Bazaar》游戏安装目录自动定位与完整性体检服务。
/// 依次结合：用户记忆路径、Windows 注册表、Steam libraryfolders.vdf 以及全本地固定盘符扫描。
/// </summary>
public sealed partial class GameLocatorService
{
    private const string GameFolderName = "The Bazaar";

    private static readonly string[] RelativeSteamSubPaths =
    {
        @"Program Files (x86)\Steam\steamapps\common\The Bazaar",
        @"Program Files\Steam\steamapps\common\The Bazaar",
        @"Steam\steamapps\common\The Bazaar",
        @"SteamLibrary\steamapps\common\The Bazaar",
        @"Games\Steam\steamapps\common\The Bazaar",
        @"Games\SteamLibrary\steamapps\common\The Bazaar",
        @"Games\The Bazaar",
        @"The Bazaar"
    };

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex("^\\s*\"\\d+\"\\s+\"([A-Za-z]:[^\"]+)\"", RegexOptions.Multiline | RegexOptions.Compiled)]
    private static partial Regex VdfLegacyPathRegex();

    /// <summary>
    /// 自动探测首个有效的游戏安装目录。
    /// </summary>
    public GameInstallInfo? AutoLocate(string? preferredDirectory = null)
        => AutoLocate(preferredDirectory, hubBaseDirectoryOverride: null, extraOfficialCandidates: null, skipSystemProbe: false);

    internal GameInstallInfo? AutoLocate(
        string? preferredDirectory,
        string? hubBaseDirectoryOverride,
        IEnumerable<string>? extraOfficialCandidates = null,
        bool skipSystemProbe = false)
    {
        foreach ((string candidate, string sourceHint) in EnumerateCandidates(
            preferredDirectory,
            hubBaseDirectoryOverride,
            extraOfficialCandidates,
            skipSystemProbe))
        {
            GameInstallInfo info = InspectGameDirectory(candidate, sourceHint);
            if (info.IsValidGameInstall)
            {
                return info;
            }
        }

        return null;
    }

    /// <summary>
    /// 枚举所有探测到的有效游戏安装目录（去重）。
    /// </summary>
    public List<GameInstallInfo> DiscoverAll(string? preferredDirectory = null)
        => DiscoverAll(preferredDirectory, hubBaseDirectoryOverride: null, extraOfficialCandidates: null, skipSystemProbe: false);

    internal List<GameInstallInfo> DiscoverAll(
        string? preferredDirectory,
        string? hubBaseDirectoryOverride,
        IEnumerable<string>? extraOfficialCandidates = null,
        bool skipSystemProbe = false)
    {
        var found = new List<GameInstallInfo>();
        foreach ((string candidate, string sourceHint) in EnumerateCandidates(
            preferredDirectory,
            hubBaseDirectoryOverride,
            extraOfficialCandidates,
            skipSystemProbe))
        {
            GameInstallInfo info = InspectGameDirectory(candidate, sourceHint);
            if (info.IsValidGameInstall)
            {
                found.Add(info);
            }
        }

        return found;
    }

    /// <summary>
    /// 定位本机已安装的官方 / Steam 游戏目录（排除独立分轨客户端，优先纯英文与 Steam 受管路径）。
    /// </summary>
    public GameInstallInfo? LocateOfficialInstall(string? preferredOfficialHint = null)
        => LocateOfficialInstall(preferredOfficialHint, hubBaseDirectoryOverride: null, extraOfficialCandidates: null, skipSystemProbe: false);

    internal GameInstallInfo? LocateOfficialInstall(
        string? preferredOfficialHint,
        string? hubBaseDirectoryOverride,
        IEnumerable<string>? extraOfficialCandidates = null,
        bool skipSystemProbe = false)
    {
        if (!string.IsNullOrWhiteSpace(preferredOfficialHint))
        {
            GameInstallInfo hinted = InspectGameDirectory(preferredOfficialHint, "官方客户端来源目录");
            if (hinted.IsValidGameInstall && !hinted.IsIsolatedStandalone && !hinted.HasNonAsciiPath)
            {
                return hinted;
            }
        }

        List<GameInstallInfo> all = DiscoverAll(
            preferredDirectory: null,
            hubBaseDirectoryOverride: hubBaseDirectoryOverride,
            extraOfficialCandidates: extraOfficialCandidates,
            skipSystemProbe: skipSystemProbe);

        return all
            .Where(x => x.IsValidGameInstall && !x.IsIsolatedStandalone)
            .OrderByDescending(x => !x.HasNonAsciiPath)
            .ThenByDescending(x => x.IsSteamManagedDirectory)
            .FirstOrDefault();
    }

    /// <summary>
    /// 对指定目录执行游戏本体与 BepInEx 插件完整性校验。
    /// </summary>
    public GameInstallInfo InspectGameDirectory(string directoryPath, string sourceHint = "手动指定")
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return new GameInstallInfo { SourceHint = sourceHint };
        }

        string normalized = NormalizeDirPath(directoryPath);
        bool exists = Directory.Exists(normalized);
        if (!exists)
        {
            return new GameInstallInfo
            {
                GameDirectory = normalized,
                Exists = false,
                SourceHint = sourceHint
            };
        }

        string exePath = Path.Combine(normalized, "TheBazaar.exe");
        string managedDir = Path.Combine(normalized, "TheBazaar_Data", "Managed");
        string winhttpPath = Path.Combine(normalized, "winhttp.dll");
        string doorstopPath = Path.Combine(normalized, "doorstop_config.ini");
        string bepCorePath = Path.Combine(normalized, "BepInEx", "core", "BepInEx.dll");
        string pluginPath = Path.Combine(normalized, LauncherConstants.PluginsRelativeDir, "BazaarLauncher.dll");
        string sdkPath = Path.Combine(normalized, LauncherConstants.PluginsRelativeDir, "BazaarModSdk.dll");
        string bootConfigPath = Path.Combine(normalized, LauncherConstants.BootConfigRelativePath);
        string aaSettingsPath = Path.Combine(normalized, LauncherConstants.AddressablesSettingsRelativePath);

        bool hasManaged = Directory.Exists(managedDir) &&
                          (File.Exists(Path.Combine(managedDir, "Assembly-CSharp.dll")) ||
                           Directory.EnumerateFiles(managedDir, "*.dll").Any());

        string? pluginVer = null;
        if (File.Exists(pluginPath))
        {
            try
            {
                FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(pluginPath);
                // 优先取 ProductVersion（三段 InformationalVersion），兼容四段 FileVersion 并去掉尾部 .0
                string? rawVer = !string.IsNullOrWhiteSpace(fvi.ProductVersion) && SemVerComparer.TryParse(fvi.ProductVersion, out _)
                    ? fvi.ProductVersion
                    : (!string.IsNullOrWhiteSpace(fvi.FileVersion) ? fvi.FileVersion : fvi.ProductVersion);
                string formatted = SemVerComparer.FormatDisplayVersion(rawVer);
                pluginVer = string.IsNullOrWhiteSpace(formatted) ? null : formatted;
            }
            catch
            {
                // 忽略读取版本号异常，文件存在即可识别
            }
        }

        bool isIsolatedStandalone = StandaloneClientService.TryReadManifest(normalized, out var standaloneManifest);
        bool isSteamManaged = !isIsolatedStandalone && StandaloneClientService.IsSteamManagedPath(normalized);

        return new GameInstallInfo
        {
            GameDirectory = normalized,
            Exists = true,
            HasGameExecutable = File.Exists(exePath),
            HasManagedDirectory = hasManaged,
            HasWinhttpProxy = File.Exists(winhttpPath),
            HasDoorstopConfig = File.Exists(doorstopPath),
            HasBepInExCore = File.Exists(bepCorePath),
            HasBazaarLauncherPlugin = File.Exists(pluginPath),
            HasBazaarModSdk = File.Exists(sdkPath),
            HasBootConfig = File.Exists(bootConfigPath),
            HasAddressablesSettings = File.Exists(aaSettingsPath),
            LauncherPluginVersion = pluginVer,
            SourceHint = isIsolatedStandalone ? "独立分轨客户端" : sourceHint,
            IsIsolatedStandalone = isIsolatedStandalone,
            IsSteamManagedDirectory = isSteamManaged,
            StandaloneManifest = standaloneManifest
        };
    }

    private IEnumerable<(string Path, string SourceHint)> EnumerateCandidates(
        string? preferredDirectory,
        string? hubBaseDirectoryOverride = null,
        IEnumerable<string>? extraOfficialCandidates = null,
        bool skipSystemProbe = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deferredNonAscii = new List<(string Path, string SourceHint)>();

        static string Clean(string path) => NormalizeDirPath(path);

        // 0. 用户已选/上次记住的路径始终享有最高优先级（防止切回 Steam 目录后被独立端强行拉回）
        if (!string.IsNullOrWhiteSpace(preferredDirectory))
        {
            string p = Clean(preferredDirectory);
            if (p.Length > 0 && seen.Add(p))
            {
                yield return (p, "上次记住的路径");
            }
        }

        // 1. 探测纯英文安全独立客户端候选（含推荐回落目录 <Drive>:\DadaozhaClient 与同级纯英文 GameClient）
        //    严禁把含中文/非英文字符的旧 GameClient 排在纯英文 Steam 目录前面！
        string rawBaseDir = string.IsNullOrWhiteSpace(hubBaseDirectoryOverride)
            ? AppContext.BaseDirectory
            : hubBaseDirectoryOverride;
        string baseDir = Clean(rawBaseDir);
        string parentDir = string.IsNullOrEmpty(baseDir) ? string.Empty : Clean(Path.GetDirectoryName(baseDir) ?? string.Empty);

        var standaloneProbeList = new List<string>();
        var standaloneProbeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddStandaloneProbe(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            string cleaned = Clean(dir);
            if (cleaned.Length > 0 && standaloneProbeSeen.Add(cleaned))
            {
                standaloneProbeList.Add(cleaned);
            }
        }

        if (!skipSystemProbe)
        {
            foreach (string safeDir in StandaloneClientService.EnumerateSafeStandaloneDirectories(baseDir))
            {
                AddStandaloneProbe(safeDir);
            }
        }

        string[] localStandaloneCandidates =
        {
            string.IsNullOrEmpty(baseDir) ? string.Empty : Clean(Path.Combine(baseDir, StandaloneClientService.DefaultFolderName)),
            string.IsNullOrEmpty(baseDir) ? string.Empty : Clean(Path.Combine(baseDir, GameFolderName)),
            string.IsNullOrEmpty(parentDir) ? string.Empty : Clean(Path.Combine(parentDir, StandaloneClientService.DefaultFolderName)),
            string.IsNullOrEmpty(parentDir) ? string.Empty : Clean(Path.Combine(parentDir, GameFolderName)),
            baseDir,
        };
        foreach (string localCand in localStandaloneCandidates)
        {
            AddStandaloneProbe(localCand);
        }

        foreach (string cand in standaloneProbeList)
        {
            if (!StandaloneClientService.TryReadManifest(cand, out _)) continue;
            if (!seen.Add(cand)) continue;

            if (!StandaloneClientService.HasNonAsciiPath(cand))
            {
                yield return (cand, "独立分轨客户端");
            }
            else
            {
                deferredNonAscii.Add((cand, "独立分轨客户端"));
            }
        }

        // 2. 纯英文同级绿色版目录（无清单）
        foreach (string localCand in localStandaloneCandidates)
        {
            if (localCand.Length == 0 || !seen.Add(localCand)) continue;

            if (!StandaloneClientService.HasNonAsciiPath(localCand))
            {
                yield return (localCand, "本地独立绿色版目录");
            }
            else
            {
                deferredNonAscii.Add((localCand, "本地独立绿色版目录"));
            }
        }

        // 3. 官方 / Steam 候选（纯英文优先产出，含中文目录统一降级到最后兜底）
        if (extraOfficialCandidates != null)
        {
            foreach (string extra in extraOfficialCandidates)
            {
                string cleaned = Clean(extra);
                if (cleaned.Length == 0 || !seen.Add(cleaned)) continue;
                if (!StandaloneClientService.HasNonAsciiPath(cleaned))
                {
                    yield return (cleaned, "Steam 官方目录");
                }
                else
                {
                    deferredNonAscii.Add((cleaned, "Steam 官方目录"));
                }
            }
        }

        if (!skipSystemProbe)
        {
            // 3A. 通过注册表读取 Steam 根目录并解析 libraryfolders.vdf
            foreach (string steamRoot in GetSteamRootsFromRegistry())
            {
                string direct = Clean(Path.Combine(steamRoot, "steamapps", "common", GameFolderName));
                if (direct.Length > 0 && seen.Add(direct))
                {
                    if (!StandaloneClientService.HasNonAsciiPath(direct))
                        yield return (direct, "Steam 注册表默认库");
                    else
                        deferredNonAscii.Add((direct, "Steam 注册表默认库"));
                }

                foreach (string libPath in ParseSteamLibraryFolders(steamRoot))
                {
                    string fromVdf = Clean(Path.Combine(libPath, "steamapps", "common", GameFolderName));
                    if (fromVdf.Length > 0 && seen.Add(fromVdf))
                    {
                        if (!StandaloneClientService.HasNonAsciiPath(fromVdf))
                            yield return (fromVdf, "Steam libraryfolders.vdf");
                        else
                            deferredNonAscii.Add((fromVdf, "Steam libraryfolders.vdf"));
                    }
                }
            }

            // 3B. 尝试读取 Steam 游戏卸载项注册表（AppId 或 DisplayName）
            foreach (string uninstallPath in GetInstallLocationsFromUninstallRegistry())
            {
                string clean = Clean(uninstallPath);
                if (clean.Length > 0 && seen.Add(clean))
                {
                    if (!StandaloneClientService.HasNonAsciiPath(clean))
                        yield return (clean, "Windows 安装注册表");
                    else
                        deferredNonAscii.Add((clean, "Windows 安装注册表"));
                }
            }

            // 3C. 遍历本机所有就绪固定磁盘的常见路径
            DriveInfo[] drives;
            try
            {
                drives = DriveInfo.GetDrives();
            }
            catch
            {
                drives = Array.Empty<DriveInfo>();
            }

            foreach (DriveInfo drive in drives)
            {
                if (drive.DriveType != DriveType.Fixed) continue;
                bool isReady;
                try
                {
                    isReady = drive.IsReady;
                }
                catch
                {
                    continue;
                }
                if (!isReady) continue;

                string root = drive.RootDirectory.FullName;
                foreach (string rel in RelativeSteamSubPaths)
                {
                    string cand = Clean(Path.Combine(root, rel));
                    if (cand.Length > 0 && seen.Add(cand))
                    {
                        if (!StandaloneClientService.HasNonAsciiPath(cand))
                            yield return (cand, $"全盘扫描 ({drive.Name.TrimEnd('\\')})");
                        else
                            deferredNonAscii.Add((cand, $"全盘扫描 ({drive.Name.TrimEnd('\\')})"));
                    }
                }
            }
        }

        // 4. 最后兜底：仅当本机完全找不到纯英文路径时，才返回含中文/非英文字符的旧目录（供界面告警与一键迁移）
        foreach (var item in deferredNonAscii)
        {
            yield return item;
        }
    }

    /// <summary>
    /// 从 Steam libraryfolders.vdf 中解析所有 Steam 库根目录（公开以便自检测试）。
    /// </summary>
    public static List<string> ParseLibraryFoldersVdfContent(string vdfContent)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in VdfPathRegex().Matches(vdfContent))
        {
            string raw = m.Groups[1].Value.Replace(@"\\", @"\").Replace('/', '\\').Trim();
            if (raw.Length > 0 && seen.Add(raw))
            {
                results.Add(raw);
            }
        }

        foreach (Match m in VdfLegacyPathRegex().Matches(vdfContent))
        {
            string raw = m.Groups[1].Value.Replace(@"\\", @"\").Replace('/', '\\').Trim();
            if (raw.Length > 0 && seen.Add(raw))
            {
                results.Add(raw);
            }
        }

        return results;
    }

    private static IEnumerable<string> ParseSteamLibraryFolders(string steamRoot)
    {
        string[] vdfCandidates =
        {
            Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            Path.Combine(steamRoot, "config", "libraryfolders.vdf")
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string vdf in vdfCandidates)
        {
            if (!File.Exists(vdf)) continue;
            string content;
            try
            {
                content = File.ReadAllText(vdf, Encoding.UTF8);
            }
            catch
            {
                continue;
            }

            foreach (string path in ParseLibraryFoldersVdfContent(content))
            {
                if (seen.Add(path))
                {
                    yield return path;
                }
            }
        }
    }

    private static IEnumerable<string> GetSteamRootsFromRegistry()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (RegistryHive Hive, string SubKey, string ValueName)[] probes =
        {
            (RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            (RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamExe"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
        };

        foreach ((RegistryHive hive, string subKey, string valueName) in probes)
        {
            string? raw = ReadRegistryString(hive, subKey, valueName);
            if (string.IsNullOrWhiteSpace(raw)) continue;

            string cleaned = raw.Replace('/', '\\').Trim();
            if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = Path.GetDirectoryName(cleaned) ?? string.Empty;
            }

            cleaned = NormalizeDirPath(cleaned);
            if (cleaned.Length > 0 && seen.Add(cleaned))
            {
                yield return cleaned;
            }
        }
    }

    private static IEnumerable<string> GetInstallLocationsFromUninstallRegistry()
    {
        var results = new List<string>();
        (RegistryHive Hive, string SubKey)[] roots =
        {
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach ((RegistryHive hive, string subKey) in roots)
        {
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using RegistryKey? uninstall = baseKey.OpenSubKey(subKey);
                if (uninstall == null) continue;

                foreach (string name in uninstall.GetSubKeyNames())
                {
                    using RegistryKey? entry = uninstall.OpenSubKey(name);
                    if (entry == null) continue;

                    string? displayName = entry.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName) ||
                        !displayName.Contains("Bazaar", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string? loc = entry.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc))
                    {
                        results.Add(loc);
                    }
                }
            }
            catch
            {
                // 忽略无权限访问的注册表分支
            }
        }

        return results;
    }

    private static string? ReadRegistryString(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using RegistryKey? key = baseKey.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeDirPath(string path)
    {
        return path.Replace('/', '\\').Trim().TrimEnd('\\');
    }
}
