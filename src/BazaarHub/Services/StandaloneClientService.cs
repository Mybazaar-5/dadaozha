using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>
/// 独立客户端分轨清单（保存在独立游戏目录根路径 dadaozha_client.json）。
/// 记录当前独立客户端所对应的官方底包版本与同步来源，用于隔离 Steam 自动更新，
/// 并在未来需要同步官方新版本内容时支持可控增量更新。
/// </summary>
public sealed class StandaloneClientManifest
{
    public int SchemaVersion { get; set; } = 1;
    public bool Isolated { get; set; } = true;
    public string Track { get; set; } = "standalone";
    public string TargetClientVersion { get; set; } = LauncherConstants.TargetOfficialClientVersion;
    public string TargetSteamBuildId { get; set; } = LauncherConstants.TargetOfficialSteamBuildId;
    public string SourceKind { get; set; } = "steam_clone";
    public string SyncedFromDirectory { get; set; } = string.Empty;
    public string SyncedAtUtc { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
}

/// <summary>
/// 独立客户端创建、增量同步或压缩包导入的结果摘要。
/// </summary>
public sealed class StandaloneClientOperationResult
{
    public bool Success { get; init; }
    public string TargetDirectory { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int CopiedFiles { get; init; }
    public int SkippedFiles { get; init; }
    public int RemovedStaleFiles { get; init; }
    public long CopiedBytes { get; init; }
    public StandaloneClientManifest? Manifest { get; init; }
}

/// <summary>
/// 本地内置插件包（payload/）同步部署至独立客户端的结果摘要。
/// </summary>
public sealed class StandalonePayloadDeployResult
{
    public bool Success { get; init; }
    public string PayloadSourceDirectory { get; init; } = string.Empty;
    public int DeployedFiles { get; init; }
    public int SkippedUpToDateFiles { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// PC 独立客户端彻底分轨服务：
/// 1. 支持从本机已安装的 Steam 官方客户端一键克隆/增量同步至独立目录（默认启动器同级 GameClient）；
/// 2. 支持从离线 PC 基础资源包（.zip）一键解压部署，无需安装 Steam；
/// 3. 自动剔除 steam_appid.txt、BepInEx 与临时备份，确保独立目录彻底脱离 Steam 自动更新干扰，
///    同时保留玩家既有 BepInEx 配置、昵称与本地存档，后续官方大版本更新时可一键只同步变更文件。
/// </summary>
public sealed class StandaloneClientService
{
    public const string ManifestFileName = "dadaozha_client.json";
    public const string DefaultFolderName = "GameClient";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>需要纳入克隆与可控增量同步的官方游戏核心根文件。</summary>
    private static readonly string[] CoreRootFiles =
    {
        "TheBazaar.exe",
        "UnityPlayer.dll",
        "UnityCrashHandler64.exe",
        "baselib.dll",
        "GameAssembly.dll"
    };

    /// <summary>需要纳入克隆与可控增量同步的官方游戏核心子目录。</summary>
    private static readonly string[] CoreSubDirectories =
    {
        "MonoBleedingEdge",
        "TheBazaar_Data"
    };

    /// <summary>绝不从源目录带入独立客户端的目录名（保留独立端自己的插件、备份与暂存）。</summary>
    private static readonly HashSet<string> ExcludedRootDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx",
        LauncherConstants.BackupRootFolderName,
        LauncherConstants.StagingRootFolderName,
        "Logs"
    };

    /// <summary>绝不带入独立客户端的根文件名（剥离 Steam 绑定与旧注入入口，插件由启动器重新安装）。</summary>
    private static readonly HashSet<string> ExcludedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam_appid.txt",
        "winhttp.dll",
        "doorstop_config.ini",
        ManifestFileName
    };

    /// <summary>
    /// 解析推荐的默认独立客户端目录（优先启动器所在目录的 GameClient，保证绿色便携且不碰 Steam 目录）。
    /// </summary>
    public static string ResolveDefaultStandaloneDirectory(string? hubBaseDirectory = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(hubBaseDirectory)
            ? AppContext.BaseDirectory
            : hubBaseDirectory;
        baseDir = Path.GetFullPath(baseDir).TrimEnd('\\', '/');
        return Path.Combine(baseDir, DefaultFolderName);
    }

    /// <summary>判断给定目录是否位于 Steam 库受管路径下（存在被 Steam 自动更新覆盖的风险）。</summary>
    public static bool IsSteamManagedPath(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;
        string normalized = Path.GetFullPath(directoryPath).TrimEnd('\\', '/');
        if (TryReadManifest(normalized, out var m) && m != null && m.Isolated)
        {
            return false;
        }
        return normalized.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@"/steamapps/common/", StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(normalized, "steam_appid.txt"));
    }

    /// <summary>读取目录内的独立客户端分轨清单（若不存在或非法返回 false）。</summary>
    public static bool TryReadManifest(string? directoryPath, out StandaloneClientManifest? manifest)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;
        try
        {
            string path = Path.Combine(directoryPath, ManifestFileName);
            if (!File.Exists(path)) return false;
            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<StandaloneClientManifest>(json, JsonOpts);
            if (parsed != null && parsed.Isolated)
            {
                manifest = parsed;
                return true;
            }
        }
        catch
        {
            // 忽略损坏清单，按普通目录处理
        }
        return false;
    }

    /// <summary>校验独立目录与源目录不能为同一目录或父子嵌套目录。</summary>
    public static bool IsSameOrNestedPath(string pathA, string pathB)
    {
        string a = Path.GetFullPath(pathA).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        string b = Path.GetFullPath(pathB).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase)
            || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 统一判定是否必须强制启用免 Steam 启动（BypassSteam = true）：
    /// 只要是已剥离 steam_appid.txt 的独立客户端且非「纯净官方原版」模式，必须强制开启免 Steam，
    /// 彻底杜绝进入 Loading 91% 时弹出「无法通过 Steam 验证身份」。
    /// </summary>
    public static bool ShouldForceBypassSteam(bool isIsolatedStandalone, ServerMode mode) =>
        isIsolatedStandalone && mode != ServerMode.PureOfficial;

    /// <summary>按目录分轨清单与当前模式判定是否必须强制启用免 Steam 启动。</summary>
    public static bool ShouldForceBypassSteam(string? gameDir, ServerMode mode) =>
        mode != ServerMode.PureOfficial && TryReadManifest(gameDir, out _);

    /// <summary>
    /// 按正式整包布局（&lt;pkgRoot&gt;\BazaarHub\ + &lt;pkgRoot&gt;\payload\）、平铺布局与开发仓库布局依次定位本地自带插件包目录。
    /// </summary>
    public static string? LocateBundledPayloadDirectory(string? hubBaseDirectory = null)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string full = Path.GetFullPath(dir).TrimEnd('\\', '/');
                if (seen.Add(full))
                {
                    candidates.Add(full);
                }
            }
            catch
            {
                // 忽略非法路径
            }
        }

        (string hubExeDir, string packageRootDir) = OssOnlineUpdateService.ResolveHubLayoutDirectories(hubBaseDirectory);
        AddCandidate(Path.Combine(packageRootDir, "payload"));
        AddCandidate(Path.Combine(hubExeDir, "payload"));

        void AddAncestorCandidates(string? startDir)
        {
            if (string.IsNullOrWhiteSpace(startDir)) return;
            string cur;
            try { cur = Path.GetFullPath(startDir); }
            catch { return; }

            for (int depth = 0; depth < 7; depth++)
            {
                AddCandidate(Path.Combine(cur, "payload"));
                AddCandidate(Path.Combine(cur, "dist", "client", "payload"));
                AddCandidate(Path.Combine(cur, "dist", "TheBazaar-自建服客户端", "payload"));

                string? parent = Directory.GetParent(cur)?.FullName;
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                cur = parent;
            }
        }

        AddAncestorCandidates(string.IsNullOrWhiteSpace(hubBaseDirectory) ? AppContext.BaseDirectory : hubBaseDirectory);
        if (string.IsNullOrWhiteSpace(hubBaseDirectory))
        {
            AddAncestorCandidates(Environment.CurrentDirectory);
        }

        foreach (string cand in candidates)
        {
            if (IsValidBundledPayloadDirectory(cand))
            {
                return cand;
            }
        }

        return null;
    }

    private static bool IsValidBundledPayloadDirectory(string payloadDir)
    {
        if (string.IsNullOrWhiteSpace(payloadDir) || !Directory.Exists(payloadDir))
        {
            return false;
        }

        bool hasWinhttp = File.Exists(Path.Combine(payloadDir, "winhttp.dll"));
        bool hasDoorstop = File.Exists(Path.Combine(payloadDir, LauncherConstants.DoorstopConfigFileName));
        bool hasBepCore = File.Exists(Path.Combine(payloadDir, "BepInEx", "core", "BepInEx.dll"));
        bool hasLauncher = ResolvePayloadPluginSource(payloadDir, "BazaarLauncher.dll") != null;
        bool hasModSdk = ResolvePayloadPluginSource(payloadDir, "BazaarModSdk.dll") != null;
        return hasWinhttp && hasDoorstop && hasBepCore && hasLauncher && hasModSdk;
    }

    private static string? ResolvePayloadPluginSource(string payloadDir, string dllFileName)
    {
        string rootPath = Path.Combine(payloadDir, dllFileName);
        if (File.Exists(rootPath)) return rootPath;
        string pluginsPath = Path.Combine(payloadDir, "BepInEx", "plugins", dllFileName);
        if (File.Exists(pluginsPath)) return pluginsPath;
        return null;
    }

    /// <summary>
    /// 将启动器随附的本地 payload/（winhttp.dll、doorstop_config.ini、BepInEx/core、3 个核心 DLL 及可选数据文件）
    /// 自动同步部署到独立客户端目录：
    /// - 首次克隆/导入或检测到插件缺失/旧版时当场自动补齐；
    /// - 绝不覆盖玩家已有的 local.thebazaar.bazaarlauncher.cfg，且不降级已存在的新版插件 DLL。
    /// </summary>
    public StandalonePayloadDeployResult DeployBundledPayloadToGameDirectory(
        string targetGameDir,
        string? payloadSourceDirOverride = null,
        string? hubBaseDirectory = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(targetGameDir) || !Directory.Exists(targetGameDir))
        {
            return new StandalonePayloadDeployResult
            {
                Success = false,
                Message = "游戏目录不存在，无法部署插件。"
            };
        }

        string? payloadDir = !string.IsNullOrWhiteSpace(payloadSourceDirOverride)
            ? Path.GetFullPath(payloadSourceDirOverride).TrimEnd('\\', '/')
            : LocateBundledPayloadDirectory(hubBaseDirectory);

        if (string.IsNullOrWhiteSpace(payloadDir) || !IsValidBundledPayloadDirectory(payloadDir))
        {
            string msg = "未在启动器目录中找到完整的本地插件包（payload），将在启动游戏时自动补齐。";
            log?.Invoke($"[警告] {msg}");
            return new StandalonePayloadDeployResult
            {
                Success = false,
                PayloadSourceDirectory = payloadDir ?? string.Empty,
                Message = msg
            };
        }

        string dstRoot = Path.GetFullPath(targetGameDir).TrimEnd('\\', '/');
        int deployed = 0;
        int skipped = 0;
        var errors = new List<string>();

        static bool IsDebugArtifact(string fileName) =>
            fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase);

        void SyncFile(string srcPath, string relativeDstPath, bool onlyIfMissing, bool checkNoDowngrade)
        {
            if (!File.Exists(srcPath)) return;
            try
            {
                string dstPath = SafePathAndZipGuard.ResolveSafeChildPath(dstRoot, relativeDstPath);
                bool dstExists = File.Exists(dstPath);
                if (dstExists)
                {
                    if (onlyIfMissing && new FileInfo(dstPath).Length > 0)
                    {
                        skipped++;
                        return;
                    }

                    string srcSha = UpdateSyncService.ComputeFileSha256(srcPath);
                    string dstSha = UpdateSyncService.ComputeFileSha256(dstPath);
                    if (string.Equals(srcSha, dstSha, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped++;
                        return;
                    }

                    if (checkNoDowngrade && IsStrictlyOlderPeVersion(srcPath, dstPath))
                    {
                        skipped++;
                        return;
                    }
                }

                AtomicFileWriter.CopyFileAtomic(srcPath, dstPath);
                deployed++;
            }
            catch (Exception ex)
            {
                errors.Add($"{relativeDstPath}: {ex.Message}");
                log?.Invoke($"[警告] 部署插件文件 {relativeDstPath} 时跳过：{ex.Message}");
            }
        }

        // 1. 根目录引导文件（winhttp.dll / .doorstop_version / doorstop_config.ini）
        SyncFile(Path.Combine(payloadDir, "winhttp.dll"), "winhttp.dll", onlyIfMissing: false, checkNoDowngrade: false);
        SyncFile(Path.Combine(payloadDir, ".doorstop_version"), ".doorstop_version", onlyIfMissing: false, checkNoDowngrade: false);
        SyncFile(
            Path.Combine(payloadDir, LauncherConstants.DoorstopConfigFileName),
            LauncherConstants.DoorstopConfigFileName,
            onlyIfMissing: true,
            checkNoDowngrade: false);

        // 2. 核心插件（BazaarLauncher.dll / BazaarModSdk.dll → BepInEx\plugins\）
        string? srcLauncher = ResolvePayloadPluginSource(payloadDir, "BazaarLauncher.dll");
        if (!string.IsNullOrEmpty(srcLauncher))
        {
            SyncFile(srcLauncher, Path.Combine(LauncherConstants.PluginsRelativeDir, "BazaarLauncher.dll"), onlyIfMissing: false, checkNoDowngrade: true);
        }
        string? srcModSdk = ResolvePayloadPluginSource(payloadDir, "BazaarModSdk.dll");
        if (!string.IsNullOrEmpty(srcModSdk))
        {
            SyncFile(srcModSdk, Path.Combine(LauncherConstants.PluginsRelativeDir, "BazaarModSdk.dll"), onlyIfMissing: false, checkNoDowngrade: true);
        }

        // 3. BepInEx\core、BepInEx\patchers（含 BazaarPerfPreloader.dll）与 BepInEx\data
        foreach (string sub in new[] { "core", "patchers", "data" })
        {
            string srcSubDir = Path.Combine(payloadDir, "BepInEx", sub);
            if (!Directory.Exists(srcSubDir)) continue;
            foreach (string srcFile in Directory.EnumerateFiles(srcSubDir, "*", SearchOption.AllDirectories))
            {
                if (IsDebugArtifact(srcFile)) continue;
                string rel = Path.GetRelativePath(payloadDir, srcFile);
                SyncFile(srcFile, rel, onlyIfMissing: false, checkNoDowngrade: sub == "patchers");
            }
        }

        // 4. BepInEx\config（仅在缺失时补齐默认配置，绝不覆写玩家已有配置；预设文件 hub-presets.json 保持同步）
        string srcCfgDir = Path.Combine(payloadDir, "BepInEx", "config");
        if (Directory.Exists(srcCfgDir))
        {
            foreach (string srcFile in Directory.EnumerateFiles(srcCfgDir, "*", SearchOption.AllDirectories))
            {
                if (IsDebugArtifact(srcFile)) continue;
                string rel = Path.GetRelativePath(payloadDir, srcFile);
                bool isPreset = string.Equals(Path.GetFileName(srcFile), "hub-presets.json", StringComparison.OrdinalIgnoreCase);
                SyncFile(srcFile, rel, onlyIfMissing: !isPreset, checkNoDowngrade: false);
            }
        }

        var inspect = new GameLocatorService().InspectGameDirectory(dstRoot, "独立分轨客户端");
        bool ok = inspect.IsBepInExReady;
        string summary = ok
            ? (deployed > 0
                ? $"已自动部署启动插件（更新 {deployed} 个文件，跳过已最新 {skipped} 个）。"
                : $"启动插件已是最新（校验 {skipped} 个文件就绪）。")
            : $"插件部署未完全就绪（更新 {deployed} 个，异常 {errors.Count} 项）。";

        log?.Invoke(ok ? $"[独立客户端] {summary}" : $"[警告] {summary}");
        return new StandalonePayloadDeployResult
        {
            Success = ok,
            PayloadSourceDirectory = payloadDir,
            DeployedFiles = deployed,
            SkippedUpToDateFiles = skipped,
            Message = summary
        };
    }

    private static bool IsStrictlyOlderPeVersion(string candidatePath, string existingPath)
    {
        try
        {
            string? candVer = ReadDisplayPeVersion(candidatePath);
            string? existVer = ReadDisplayPeVersion(existingPath);
            if (string.IsNullOrWhiteSpace(existVer))
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(candVer))
            {
                return true;
            }
            return SemVerComparer.IsLessThan(candVer, existVer);
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadDisplayPeVersion(string path)
    {
        FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(path);
        string? raw = !string.IsNullOrWhiteSpace(fvi.ProductVersion) && SemVerComparer.TryParse(fvi.ProductVersion, out _)
            ? fvi.ProductVersion
            : (!string.IsNullOrWhiteSpace(fvi.FileVersion) ? fvi.FileVersion : fvi.ProductVersion);
        string formatted = SemVerComparer.FormatDisplayVersion(raw);
        return string.IsNullOrWhiteSpace(formatted) ? null : formatted;
    }

    /// <summary>
    /// 从官方 Steam 客户端目录一键克隆或增量差异同步到独立客户端目录。
    /// - 首次创建：完整复制官方核心运行文件并剥离 steam_appid.txt；
    /// - 后续同步官方新版本：按文件大小与修改时间跳过未变更文件，仅增量复制更新部分，并清理过期旧资产，
    ///   同时完整保留独立目录内的 BepInEx 配置、Mod 与玩家设置。
    /// </summary>
    public async Task<StandaloneClientOperationResult> CloneOrSyncFromOfficialAsync(
        string sourceOfficialDir,
        string targetStandaloneDir,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceOfficialDir) || !Directory.Exists(sourceOfficialDir))
        {
            return new StandaloneClientOperationResult
            {
                Success = false,
                Message = "未找到可用的官方客户端源目录，请先确认已安装官方《The Bazaar》客户端。"
            };
        }

        string srcRoot = Path.GetFullPath(sourceOfficialDir).TrimEnd('\\', '/');
        string dstRoot = Path.GetFullPath(targetStandaloneDir).TrimEnd('\\', '/');

        if (!File.Exists(Path.Combine(srcRoot, "TheBazaar.exe"))
            || !Directory.Exists(Path.Combine(srcRoot, "TheBazaar_Data", "Managed")))
        {
            return new StandaloneClientOperationResult
            {
                Success = false,
                Message = $"源目录不是完整的《The Bazaar》客户端：{srcRoot}"
            };
        }

        if (IsSameOrNestedPath(srcRoot, dstRoot))
        {
            return new StandaloneClientOperationResult
            {
                Success = false,
                Message = "独立客户端目录不能与官方源目录相同或互相嵌套，请选择单独的文件夹。"
            };
        }

        return await Task.Run(() =>
        {
            Directory.CreateDirectory(dstRoot);
            progress?.Report((2, "正在扫描官方客户端文件清单..."));

            // 1. 收集源端全部需要同步的核心文件（相对路径 -> 源 FileInfo）
            var sourceFiles = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (string rootFile in CoreRootFiles)
            {
                ct.ThrowIfCancellationRequested();
                string full = Path.Combine(srcRoot, rootFile);
                if (File.Exists(full))
                {
                    sourceFiles[rootFile] = new FileInfo(full);
                }
            }

            foreach (string subDir in CoreSubDirectories)
            {
                ct.ThrowIfCancellationRequested();
                string srcSub = Path.Combine(srcRoot, subDir);
                if (!Directory.Exists(srcSub)) continue;

                foreach (string fullPath in Directory.EnumerateFiles(srcSub, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = Path.GetRelativePath(srcRoot, fullPath);
                    if (rel.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                    sourceFiles[rel] = new FileInfo(fullPath);
                }
            }

            if (sourceFiles.Count == 0)
            {
                return new StandaloneClientOperationResult
                {
                    Success = false,
                    TargetDirectory = dstRoot,
                    Message = "源目录中未扫描到任何有效游戏文件。"
                };
            }

            long totalSourceBytes = 0;
            foreach (var fi in sourceFiles.Values) totalSourceBytes += fi.Length;

            // 2. 增量复制（未变更文件直接跳过，大幅缩短后续同步耗时）
            int copiedFiles = 0;
            int skippedFiles = 0;
            long copiedBytes = 0;
            long processedBytes = 0;
            int idx = 0;
            int totalCount = sourceFiles.Count;

            foreach (var (relPath, srcInfo) in sourceFiles)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                string dstPath = Path.Combine(dstRoot, relPath);
                string? dstParent = Path.GetDirectoryName(dstPath);
                if (!string.IsNullOrEmpty(dstParent))
                {
                    Directory.CreateDirectory(dstParent);
                }

                bool needCopy = true;
                if (File.Exists(dstPath))
                {
                    var dstInfo = new FileInfo(dstPath);
                    long timeDiffTicks = Math.Abs(dstInfo.LastWriteTimeUtc.Ticks - srcInfo.LastWriteTimeUtc.Ticks);
                    if (dstInfo.Length == srcInfo.Length && timeDiffTicks <= TimeSpan.FromSeconds(2).Ticks)
                    {
                        needCopy = false;
                    }
                }

                if (needCopy)
                {
                    string tmpPath = dstPath + ".tmp";
                    File.Copy(srcInfo.FullName, tmpPath, overwrite: true);
                    File.SetLastWriteTimeUtc(tmpPath, srcInfo.LastWriteTimeUtc);
                    File.Move(tmpPath, dstPath, overwrite: true);
                    copiedFiles++;
                    copiedBytes += srcInfo.Length;
                }
                else
                {
                    skippedFiles++;
                }

                processedBytes += srcInfo.Length;
                if (idx % 25 == 0 || idx == totalCount)
                {
                    int pct = totalSourceBytes > 0
                        ? Math.Clamp((int)(5 + (processedBytes * 88L / totalSourceBytes)), 5, 93)
                        : Math.Clamp(5 + (idx * 88 / totalCount), 5, 93);
                    progress?.Report((pct,
                        $"正在同步独立客户端 ({idx}/{totalCount}) · 已复制 {copiedFiles} 个，跳过未变动 {skippedFiles} 个..."));
                }
            }

            // 3. 清理核心子目录内已被新版本淘汰的陈旧文件（绝不触碰 BepInEx 与玩家配置）
            progress?.Report((95, "正在清理过期旧文件并解除 Steam 绑定..."));
            int removedStale = 0;
            foreach (string subDir in CoreSubDirectories)
            {
                string dstSub = Path.Combine(dstRoot, subDir);
                if (!Directory.Exists(dstSub)) continue;

                foreach (string dstFile in Directory.EnumerateFiles(dstSub, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = Path.GetRelativePath(dstRoot, dstFile);
                    if (!sourceFiles.ContainsKey(rel))
                    {
                        try
                        {
                            File.Delete(dstFile);
                            removedStale++;
                        }
                        catch
                        {
                            // 忽略占用文件
                        }
                    }
                }
            }

            // 4. 剥离 steam_appid.txt，彻底断开与 Steam 自动更新的关联
            RemoveSteamBindingFiles(dstRoot);

            // 5. 原子写入独立客户端分轨清单
            var manifest = new StandaloneClientManifest
            {
                SchemaVersion = 1,
                Isolated = true,
                Track = "standalone",
                TargetClientVersion = LauncherConstants.TargetOfficialClientVersion,
                TargetSteamBuildId = LauncherConstants.TargetOfficialSteamBuildId,
                SourceKind = "steam_clone",
                SyncedFromDirectory = srcRoot,
                SyncedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                FileCount = sourceFiles.Count,
                TotalBytes = totalSourceBytes
            };
            WriteManifestAtomic(dstRoot, manifest);

            progress?.Report((100, "独立客户端分轨准备完成"));
            string summary = skippedFiles > 0 && copiedFiles == 0
                ? $"独立客户端已是最新（核验 {skippedFiles} 个文件无变动，已隔离 Steam 自动更新）。"
                : $"独立客户端同步完成：复制 {copiedFiles} 个文件（{FormatBytes(copiedBytes)}），跳过未变动 {skippedFiles} 个，清理旧文件 {removedStale} 个。";

            return new StandaloneClientOperationResult
            {
                Success = true,
                TargetDirectory = dstRoot,
                Message = summary,
                CopiedFiles = copiedFiles,
                SkippedFiles = skippedFiles,
                RemovedStaleFiles = removedStale,
                CopiedBytes = copiedBytes,
                Manifest = manifest
            };
        }, ct);
    }

    /// <summary>
    /// 从 PC 独立基础资源包（.zip）一键解压导入独立客户端（无需安装 Steam）。
    /// 自动剥离顶层单目录包装（如 The Bazaar/ 或 GameClient/），防 Zip Slip 路径穿越，并写入分轨清单。
    /// </summary>
    public async Task<StandaloneClientOperationResult> ImportFromBasePackZipAsync(
        string zipFilePath,
        string targetStandaloneDir,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
        {
            return new StandaloneClientOperationResult
            {
                Success = false,
                Message = "未找到选择的 PC 基础资源包文件。"
            };
        }

        string dstRoot = Path.GetFullPath(targetStandaloneDir).TrimEnd('\\', '/');

        return await Task.Run(() =>
        {
            progress?.Report((2, "正在校验 PC 基础资源包结构..."));
            using var archive = ZipFile.OpenRead(zipFilePath);
            var fileEntries = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .ToList();

            if (fileEntries.Count == 0)
            {
                return new StandaloneClientOperationResult
                {
                    Success = false,
                    TargetDirectory = dstRoot,
                    Message = "所选压缩包为空，无法导入。"
                };
            }

            // 定位 TheBazaar.exe 所在的公共前缀（支持根目录直接放 TheBazaar.exe 或包内带一层 The Bazaar/ 目录）
            string stripPrefix = ResolveZipGameRootPrefix(fileEntries);
            bool hasExe = fileEntries.Any(e =>
                string.Equals(TrimZipPrefix(e.FullName, stripPrefix), "TheBazaar.exe", StringComparison.OrdinalIgnoreCase));
            bool hasManaged = fileEntries.Any(e =>
                TrimZipPrefix(e.FullName, stripPrefix).StartsWith("TheBazaar_Data/Managed/", StringComparison.OrdinalIgnoreCase));

            if (!hasExe || !hasManaged)
            {
                return new StandaloneClientOperationResult
                {
                    Success = false,
                    TargetDirectory = dstRoot,
                    Message = "所选压缩包不含完整的《The Bazaar》客户端（缺少 TheBazaar.exe 或 TheBazaar_Data/Managed）。"
                };
            }

            Directory.CreateDirectory(dstRoot);
            long totalUncompressed = fileEntries.Sum(e => Math.Max(0L, e.Length));
            long writtenBytes = 0;
            int extracted = 0;
            int skipped = 0;

            for (int i = 0; i < fileEntries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = fileEntries[i];
                string rel = TrimZipPrefix(entry.FullName, stripPrefix).Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rel)) continue;

                // 跳过排除项（steam_appid.txt、BepInEx 等由启动器独立管理）
                string topSegment = rel.Split(Path.DirectorySeparatorChar)[0];
                if (ExcludedRootFiles.Contains(rel) || ExcludedRootDirs.Contains(topSegment))
                {
                    skipped++;
                    continue;
                }

                string destFull = SafePathAndZipGuard.ResolveSafeChildPath(dstRoot, rel);
                string? destDir = Path.GetDirectoryName(destFull);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                string tmpPath = destFull + ".tmp";
                entry.ExtractToFile(tmpPath, overwrite: true);
                File.Move(tmpPath, destFull, overwrite: true);
                extracted++;
                writtenBytes += Math.Max(0L, entry.Length);

                if (i % 25 == 0 || i == fileEntries.Count - 1)
                {
                    int pct = totalUncompressed > 0
                        ? Math.Clamp((int)(5 + (writtenBytes * 90L / totalUncompressed)), 5, 95)
                        : Math.Clamp(5 + ((i + 1) * 90 / fileEntries.Count), 5, 95);
                    progress?.Report((pct, $"正在解压独立客户端 ({i + 1}/{fileEntries.Count})..."));
                }
            }

            RemoveSteamBindingFiles(dstRoot);

            var manifest = new StandaloneClientManifest
            {
                SchemaVersion = 1,
                Isolated = true,
                Track = "standalone",
                TargetClientVersion = LauncherConstants.TargetOfficialClientVersion,
                TargetSteamBuildId = LauncherConstants.TargetOfficialSteamBuildId,
                SourceKind = "base_pack_zip",
                SyncedFromDirectory = Path.GetFileName(zipFilePath),
                SyncedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                FileCount = extracted,
                TotalBytes = writtenBytes
            };
            WriteManifestAtomic(dstRoot, manifest);

            progress?.Report((100, "PC 基础资源包导入完成"));
            return new StandaloneClientOperationResult
            {
                Success = true,
                TargetDirectory = dstRoot,
                Message = $"独立客户端导入完成：共解压 {extracted} 个文件（{FormatBytes(writtenBytes)}），已脱离 Steam 独立运行。",
                CopiedFiles = extracted,
                SkippedFiles = skipped,
                CopiedBytes = writtenBytes,
                Manifest = manifest
            };
        }, ct);
    }

    private static string ResolveZipGameRootPrefix(List<ZipArchiveEntry> entries)
    {
        foreach (var e in entries)
        {
            string norm = e.FullName.Replace('\\', '/').TrimStart('/');
            if (norm.Equals("TheBazaar.exe", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            if (norm.EndsWith("/TheBazaar.exe", StringComparison.OrdinalIgnoreCase))
            {
                return norm[..^"TheBazaar.exe".Length];
            }
        }
        return string.Empty;
    }

    private static string TrimZipPrefix(string fullName, string prefix)
    {
        string norm = fullName.Replace('\\', '/').TrimStart('/');
        if (!string.IsNullOrEmpty(prefix) && norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return norm[prefix.Length..];
        }
        return norm;
    }

    private static void RemoveSteamBindingFiles(string targetDir)
    {
        try
        {
            string appIdFile = Path.Combine(targetDir, "steam_appid.txt");
            if (File.Exists(appIdFile))
            {
                File.Delete(appIdFile);
            }
        }
        catch
        {
            // 忽略只读或占用异常
        }
    }

    private static void WriteManifestAtomic(string targetDir, StandaloneClientManifest manifest)
    {
        string path = Path.Combine(targetDir, ManifestFileName);
        string json = JsonSerializer.Serialize(manifest, JsonOpts);
        AtomicFileWriter.WriteAllTextAtomic(path, json);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }
}
