using System.Text.RegularExpressions;
using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>
/// 更新残留与历史备份安全清理报告。
/// </summary>
public sealed class CleanupReport
{
    public int RemovedFileCount { get; set; }
    public int RemovedDirectoryCount { get; set; }
    public long FreedBytes { get; set; }
    public int SkippedProtectedCount { get; set; }
    public List<string> Details { get; } = new();
    public string SummaryMessage { get; set; } = string.Empty;
}

/// <summary>
/// PC 端更新残留与过期备份自动治理服务：
/// - 自动轮转 _BazaarHubBackups\plugins_prev\*.bak（每个 DLL 仅保留最近 2 份）
/// - 自动清理残存的 _BazaarHubStaging 临时目录与中断下载遗留的 *.tmp_* / *.tmp.<hex> 文件
/// - 自动轮转 %LOCALAPPDATA%\BazaarHub\save-snapshots\auto_before_import_*.bazaarsave.zip（最多保留最近 5 份）
/// - 强硬保护白名单：绝不触碰 _BazaarHubBackups\original、用户独立存档目录 state、Mod 目录、配置文件与游戏本体文件。
/// </summary>
public static class UpdateArtifactHygieneService
{
    public const int DefaultKeepPluginBackupsPerFile = 2;
    public const int DefaultKeepAutoSaveSnapshots = 5;

    private static readonly Regex OrphanTempFileRegex = new(
        @"(\.tmp_[0-9a-fA-F]{6,32}|\.[0-9a-fA-F]{8,32}\.tmp|\.tmp\.[0-9a-fA-F]{6,32}|\.migrate_[0-9a-fA-F]{8,32}\.tmp)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PluginPrevBakRegex = new(
        @"^(?<base>.+?)\.(?<stamp>\d{8}_\d{6})(?:\.\d+)?\.bak$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 严禁清理的核心保护路径判定：任何用户存档、Mod、原始备份或关键配置文件均永久受保护。
    /// </summary>
    public static bool IsProtectedPath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return true;
        }

        string normalized = fullPath.Replace('/', '\\');
        string fileName = Path.GetFileName(normalized);
        string ext = Path.GetExtension(fileName);

        // 绝不触碰原始本体还原备份目录
        if (normalized.Contains(@"\_BazaarHubBackups\original\", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(@"\_BazaarHubBackups\original", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 绝不触碰任何独立存档目录（state）与用户 Mod 目录
        if (ContainsPathSegment(normalized, "state") ||
            ContainsPathSegment(normalized, "mods"))
        {
            return true;
        }

        // 绝不触碰数据库、配置、预设、核心引导 DLL（除非文件名明确命中孤立临时后缀）
        bool isOrphanTmp = OrphanTempFileRegex.IsMatch(fileName);
        if (!isOrphanTmp)
        {
            if (ext.Equals(".db", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".db-wal", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".db-shm", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".ini", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (fileName.Equals("player-name.txt", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("hub-settings.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("hub-presets.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("mods_state.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("GameData.db", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 用户手动导出的 .bazaarsave.zip 永久受保护，只有 save-snapshots 内的 auto_before_import_* 允许轮转
        if (fileName.EndsWith(".bazaarsave.zip", StringComparison.OrdinalIgnoreCase))
        {
            bool isAutoSnapshot =
                ContainsPathSegment(normalized, "save-snapshots") &&
                fileName.StartsWith("auto_before_import_", StringComparison.OrdinalIgnoreCase);
            if (!isAutoSnapshot)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 轮转 _BazaarHubBackups\plugins_prev 下的旧版插件 .bak 备份，每个原始 DLL 仅保留最新 N 份。
    /// </summary>
    public static int PrunePreviousPluginBackups(
        string? gameDir,
        int keepPerFile = DefaultKeepPluginBackupsPerFile,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            return 0;
        }

        int keep = Math.Max(1, keepPerFile);
        string prevDir = Path.Combine(gameDir, LauncherConstants.BackupRootFolderName, "plugins_prev");
        if (!Directory.Exists(prevDir))
        {
            return 0;
        }

        int removed = 0;
        long freed = 0;
        try
        {
            var groups = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(prevDir, "*.bak", SearchOption.TopDirectoryOnly))
            {
                if (IsProtectedPath(file)) continue;
                var fi = new FileInfo(file);
                Match m = PluginPrevBakRegex.Match(fi.Name);
                string key = m.Success ? m.Groups["base"].Value : fi.Name;
                if (!groups.TryGetValue(key, out List<FileInfo>? list))
                {
                    list = new List<FileInfo>();
                    groups[key] = list;
                }
                list.Add(fi);
            }

            foreach (KeyValuePair<string, List<FileInfo>> kv in groups)
            {
                if (kv.Value.Count <= keep) continue;

                List<FileInfo> ordered = kv.Value
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                for (int i = keep; i < ordered.Count; i++)
                {
                    FileInfo victim = ordered[i];
                    try
                    {
                        long len = victim.Length;
                        victim.Delete();
                        removed++;
                        freed += len;
                    }
                    catch
                    {
                        // 占用或权限异常静默跳过
                    }
                }
            }
        }
        catch
        {
            // 清理不应阻断主流程
        }

        if (removed > 0)
        {
            log?.Invoke($"[清理] 已轮转旧版插件备份 {removed} 份（释放 {FormatBytes(freed)}，每个组件保留最新 {keep} 份）。");
        }

        return removed;
    }

    /// <summary>
    /// 统一清理 PC 端更新/同步残留（过期插件备份、中断的暂存目录、孤立 .tmp 文件与超量导入前自动快照）。
    /// </summary>
    public static CleanupReport CleanUpdateResiduals(
        string? gameDir,
        string? serverDir = null,
        string? dataDir = null,
        string? localAppDataOverride = null,
        int keepPluginBackupsPerFile = DefaultKeepPluginBackupsPerFile,
        int keepAutoSaveSnapshots = DefaultKeepAutoSaveSnapshots,
        bool includeStaleStaging = true,
        Action<string>? log = null)
    {
        var report = new CleanupReport();

        // 1. 轮转 _BazaarHubBackups\plugins_prev\*.bak
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            CleanPluginPrevBackupsIntoReport(gameDir, keepPluginBackupsPerFile, report);

            // 2. 清理残存 _BazaarHubStaging（仅在非同步中途）
            if (includeStaleStaging)
            {
                string stagingDir = Path.Combine(gameDir, "_BazaarHubStaging");
                CleanDirectoryContentsSafely(stagingDir, report, removeRootIfEmpty: true);
            }

            // 3. 扫描游戏插件/配置/缓存目录中的孤立 .tmp 临时文件
            string[] gameScanDirs =
            {
                gameDir,
                Path.Combine(gameDir, "BepInEx", "plugins"),
                Path.Combine(gameDir, "BepInEx", "config"),
                Path.Combine(gameDir, "BepInEx", "cache")
            };
            foreach (string dir in gameScanDirs)
            {
                CleanOrphanTempFilesInDirectory(dir, report);
            }
        }

        // 4. 清理单机服务端/数据目录遗留的孤立 .tmp 文件（绝不进入 state / mods）
        if (!string.IsNullOrWhiteSpace(serverDir))
        {
            CleanOrphanTempFilesInDirectory(serverDir, report);
        }
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            CleanOrphanTempFilesInDirectory(dataDir, report);
            string translationsDir = Path.Combine(dataDir, "translations");
            CleanOrphanTempFilesInDirectory(translationsDir, report);
        }

        // 5. 轮转 %LOCALAPPDATA%\BazaarHub\save-snapshots\auto_before_import_*.bazaarsave.zip
        string snapshotDir = SaveBackupService.GetAutoSnapshotDirectory(localAppDataOverride);
        RotateAutoSaveSnapshotsIntoReport(snapshotDir, keepAutoSaveSnapshots, report);

        report.SummaryMessage = (report.RemovedFileCount == 0 && report.RemovedDirectoryCount == 0)
            ? "未发现可清理的更新残留或过期临时文件，目录已保持整洁（用户存档与原始备份均受保护）。"
            : $"清理完成：共移除 {report.RemovedFileCount} 个残留文件、{report.RemovedDirectoryCount} 个临时目录，释放 {FormatBytes(report.FreedBytes)}（用户存档、Mod 与原始备份未受任何影响）。";

        log?.Invoke($"[清理] {report.SummaryMessage}");
        return report;
    }

    private static void CleanPluginPrevBackupsIntoReport(string gameDir, int keepPerFile, CleanupReport report)
    {
        int keep = Math.Max(1, keepPerFile);
        string prevDir = Path.Combine(gameDir, LauncherConstants.BackupRootFolderName, "plugins_prev");
        if (!Directory.Exists(prevDir)) return;

        try
        {
            var groups = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(prevDir, "*.bak", SearchOption.TopDirectoryOnly))
            {
                if (IsProtectedPath(file))
                {
                    report.SkippedProtectedCount++;
                    continue;
                }

                var fi = new FileInfo(file);
                Match m = PluginPrevBakRegex.Match(fi.Name);
                string key = m.Success ? m.Groups["base"].Value : fi.Name;
                if (!groups.TryGetValue(key, out List<FileInfo>? list))
                {
                    list = new List<FileInfo>();
                    groups[key] = list;
                }
                list.Add(fi);
            }

            foreach (KeyValuePair<string, List<FileInfo>> kv in groups)
            {
                if (kv.Value.Count <= keep) continue;

                List<FileInfo> ordered = kv.Value
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                for (int i = keep; i < ordered.Count; i++)
                {
                    TryDeleteFileIntoReport(ordered[i].FullName, "旧版插件备份", report);
                }
            }
        }
        catch
        {
            // 忽略目录枚举异常
        }
    }

    private static void CleanDirectoryContentsSafely(string rootDir, CleanupReport report, bool removeRootIfEmpty)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return;
        if (IsProtectedPath(rootDir))
        {
            report.SkippedProtectedCount++;
            return;
        }

        try
        {
            foreach (string file in Directory.GetFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                if (IsProtectedPath(file))
                {
                    report.SkippedProtectedCount++;
                    continue;
                }
                TryDeleteFileIntoReport(file, "中断更新暂存文件", report);
            }

            List<string> subDirs = Directory.GetDirectories(rootDir, "*", SearchOption.AllDirectories)
                .OrderByDescending(d => d.Length)
                .ToList();

            foreach (string sub in subDirs)
            {
                if (IsProtectedPath(sub)) continue;
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(sub).Any())
                    {
                        Directory.Delete(sub, recursive: false);
                        report.RemovedDirectoryCount++;
                    }
                }
                catch { }
            }

            if (removeRootIfEmpty && !Directory.EnumerateFileSystemEntries(rootDir).Any())
            {
                Directory.Delete(rootDir, recursive: false);
                report.RemovedDirectoryCount++;
                report.Details.Add($"已移除空暂存目录：{rootDir}");
            }
        }
        catch
        {
            // 忽略异常
        }
    }

    private static void CleanOrphanTempFilesInDirectory(string dir, CleanupReport report)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        if (IsProtectedPath(dir))
        {
            report.SkippedProtectedCount++;
            return;
        }

        try
        {
            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                if (!OrphanTempFileRegex.IsMatch(name))
                {
                    continue;
                }

                if (IsProtectedPath(file))
                {
                    report.SkippedProtectedCount++;
                    continue;
                }

                TryDeleteFileIntoReport(file, "孤立临时文件", report);
            }
        }
        catch
        {
            // 忽略权限或占用异常
        }
    }

    private static void RotateAutoSaveSnapshotsIntoReport(string snapshotDir, int keepSnapshots, CleanupReport report)
    {
        if (string.IsNullOrWhiteSpace(snapshotDir) || !Directory.Exists(snapshotDir)) return;
        int keep = Math.Max(1, keepSnapshots);

        try
        {
            List<FileInfo> files = Directory.GetFiles(snapshotDir, "auto_before_import_*.bazaarsave.zip", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = keep; i < files.Count; i++)
            {
                TryDeleteFileIntoReport(files[i].FullName, "超量自动保护快照", report);
            }
        }
        catch
        {
            // 忽略异常
        }
    }

    private static void TryDeleteFileIntoReport(string filePath, string category, CleanupReport report)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists) return;
            long len = fi.Length;
            fi.Delete();
            report.RemovedFileCount++;
            report.FreedBytes += len;
            report.Details.Add($"[{category}] {fi.Name} ({FormatBytes(len)})");
        }
        catch
        {
            // 占用或权限问题不阻断
        }
    }

    private static bool ContainsPathSegment(string normalizedBackslashPath, string segment)
    {
        string token = "\\" + segment + "\\";
        if (normalizedBackslashPath.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return normalizedBackslashPath.EndsWith("\\" + segment, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
