using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BazaarHub.Services;

public sealed record HubCommunityModItem(
    string ModId,
    string Name,
    string Version,
    string Author,
    string UploaderName,
    string Description,
    int CustomCardCount,
    int CustomEventCount,
    int AssetCount,
    int DownloadCount,
    bool IsServerDefault,
    bool IsInCommunityStore,
    string DownloadUrl,
    bool IsVisualOnly = false,
    bool IsLocalInstalled = false);

public sealed record HubFoilSkinsState(
    bool UnlockAllFoilCardSkins,
    bool AutoEquipAllFoilSkins,
    int TotalFoilCardSkins,
    int OwnedFoilCardSkins);

/// <summary>
/// BazaarHub 社区 Mod 客户端：拉取服务器社区 Mod 列表、安全下载解压到本地 BepInEx\mods\、以及打包上传本地 Mod。
/// 全量接入 SafePathAndZipGuard 防路径穿越、Linux 反斜杠目录崩溃、危险扩展名 Fail-Closed 与 Zip Bomb。
/// </summary>
public sealed class CommunityModClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public CommunityModClient(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsClient = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            _ownsClient = true;
        }
    }

    public async Task<(bool Ok, List<HubCommunityModItem> Mods, string Message)> FetchListAsync(
        string serverBase,
        string? playerName = null,
        CancellationToken ct = default)
    {
        string normalized = NormalizeBase(serverBase);
        if (string.IsNullOrEmpty(normalized))
            return (false, new List<HubCommunityModItem>(), "请先选择有效的服务器地址");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{normalized}/api/community/mods");
            string encodedName = EncodeHeaderPlayerName(playerName);
            if (!string.IsNullOrEmpty(encodedName))
                req.Headers.TryAddWithoutValidation("X-Player-Name", encodedName);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<HubCommunityModItem>(), $"获取失败（HTTP {(int)resp.StatusCode}）");

            var list = new List<HubCommunityModItem>();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("mods", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    string modId = GetStr(el, "modId");
                    if (string.IsNullOrWhiteSpace(modId)) continue;
                    list.Add(new HubCommunityModItem(
                        ModId: modId,
                        Name: GetStr(el, "name", modId),
                        Version: GetStr(el, "version", "1.0.0"),
                        Author: GetStr(el, "author"),
                        UploaderName: GetStr(el, "uploaderName"),
                        Description: GetStr(el, "description"),
                        CustomCardCount: GetInt(el, "customCardCount"),
                        CustomEventCount: GetInt(el, "customEventCount"),
                        AssetCount: GetInt(el, "assetCount"),
                        DownloadCount: GetInt(el, "downloadCount"),
                        IsServerDefault: GetBool(el, "isServerDefault"),
                        IsInCommunityStore: GetBool(el, "isInCommunityStore"),
                        DownloadUrl: GetStr(el, "downloadUrl"),
                        IsVisualOnly: GetBool(el, "isVisualOnly")));
                }
            }
            // 纯视觉换肤包优先置顶展示，便于玩家在「Mod 与换肤」一眼找到
            list.Sort((a, b) =>
            {
                int vCmp = b.IsVisualOnly.CompareTo(a.IsVisualOnly);
                if (vCmp != 0) return vCmp;
                int sCmp = b.IsServerDefault.CompareTo(a.IsServerDefault);
                if (sCmp != 0) return sCmp;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return (true, list, $"已获取到 {list.Count} 个可用 Mod");
        }
        catch (Exception ex)
        {
            return (false, new List<HubCommunityModItem>(), $"连接服务器失败：{ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message, string? SavedDir)> DownloadToLocalAsync(
        string serverBase,
        string modId,
        string gameDir,
        CancellationToken ct = default)
    {
        string normalized = NormalizeBase(serverBase);
        if (string.IsNullOrEmpty(normalized) || string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(gameDir))
            return (false, "参数不完整", null);

        string cleanId = modId.Trim();
        if (!SafePathAndZipGuard.IsValidModId(cleanId))
        {
            return (false, $"非法的 Mod ID（已拦截路径穿越风险）：{cleanId}", null);
        }

        try
        {
            using var resp = await _http.GetAsync(
                $"{normalized}/api/community/mods/{Uri.EscapeDataString(cleanId)}/download",
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, $"下载失败（HTTP {(int)resp.StatusCode}）", null);

            byte[] zipBytes = await SafePathAndZipGuard.ReadHttpContentWithLimitAsync(
                resp.Content,
                SafePathAndZipGuard.MaxCommunityZipBytes,
                ct).ConfigureAwait(false);
            if (zipBytes.Length == 0)
                return (false, "下载到的文件为空", null);

            string modsDir = Path.Combine(gameDir, "BepInEx", "mods");
            Directory.CreateDirectory(modsDir);

            // 先安全校验并原子解压（Fail-Closed：非法 ZIP / 危险扩展名 / Zip Bomb 绝不写入归档目录）
            string targetDir = SafePathAndZipGuard.ExtractModZipSafely(zipBytes, modsDir, cleanId);

            string archiveDir = Path.Combine(gameDir, "BepInEx", "config", "BazaarModCache", "downloads");
            Directory.CreateDirectory(archiveDir);
            string archivePath = SafePathAndZipGuard.ResolveSafeChildPath(archiveDir, $"{cleanId}.bazaarmod.zip");
            string tmpArchive = $"{archivePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tmpArchive, zipBytes, ct).ConfigureAwait(false);
                File.Move(tmpArchive, archivePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpArchive)) File.Delete(tmpArchive); } catch { }
                throw;
            }

            return (true, $"已下载并保存到 {targetDir}", targetDir);
        }
        catch (Exception ex)
        {
            return (false, $"下载失败：{ex.Message}", null);
        }
    }

    public async Task<(bool Ok, string Message)> UploadModAsync(
        string serverBase,
        string localPathOrDir,
        string playerName,
        CancellationToken ct = default)
    {
        string normalized = NormalizeBase(serverBase);
        if (string.IsNullOrEmpty(normalized))
            return (false, "请先选择有效的服务器地址");

        try
        {
            byte[] zipBytes;
            string fileName;
            if (Directory.Exists(localPathOrDir))
            {
                string manifestPath = Path.Combine(localPathOrDir, "mod.json");
                if (!File.Exists(manifestPath))
                    return (false, "所选文件夹内缺少 mod.json");
                string modId = ReadModId(manifestPath, Path.GetFileName(localPathOrDir));
                if (!SafePathAndZipGuard.IsValidModId(modId))
                    return (false, $"Mod ID 不合法（仅允许字母、数字、点、下划线、连字符，且不得含 .. 或系统保留名）：{modId}");
                zipBytes = PackFolderToZip(localPathOrDir, modId);
                fileName = $"{modId}.bazaarmod.zip";
            }
            else if (File.Exists(localPathOrDir))
            {
                zipBytes = await File.ReadAllBytesAsync(localPathOrDir, ct).ConfigureAwait(false);
                fileName = Path.GetFileName(localPathOrDir);
            }
            else
            {
                return (false, "找不到指定的文件或文件夹");
            }

            if (zipBytes.Length > 10 * 1024 * 1024)
                return (false, "文件超过 10 MB 上传限制");

            using var form = new MultipartFormDataContent();
            var content = new ByteArrayContent(zipBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            form.Add(content, "file", fileName);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{normalized}/api/community/mods/upload")
            {
                Content = form
            };
            string encodedUploader = EncodeHeaderPlayerName(playerName, Environment.UserName);
            if (!string.IsNullOrEmpty(encodedUploader))
                req.Headers.TryAddWithoutValidation("X-Player-Name", encodedUploader);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(body);
                bool ok = resp.IsSuccessStatusCode && (!doc.RootElement.TryGetProperty("ok", out var okEl) || okEl.GetBoolean());
                string msg = GetStr(doc.RootElement, "messageZh");
                if (string.IsNullOrWhiteSpace(msg)) msg = GetStr(doc.RootElement, "error");
                if (string.IsNullOrWhiteSpace(msg)) msg = ok ? "上传成功" : $"上传失败（HTTP {(int)resp.StatusCode}）";
                return (ok, msg);
            }
            catch
            {
                return (resp.IsSuccessStatusCode, resp.IsSuccessStatusCode ? "上传成功" : $"上传失败（HTTP {(int)resp.StatusCode}）");
            }
        }
        catch (Exception ex)
        {
            return (false, $"上传出错：{ex.Message}");
        }
    }

    /// <summary>扫描本地游戏目录下已解压安装的 Mod（BepInEx\mods\*），供离线浏览与本地卸载。</summary>
    public static List<HubCommunityModItem> ScanLocalInstalledMods(string? gameDir)
    {
        var result = new List<HubCommunityModItem>();
        if (string.IsNullOrWhiteSpace(gameDir)) return result;
        string modsDir = Path.Combine(gameDir, "BepInEx", "mods");
        if (!Directory.Exists(modsDir)) return result;

        foreach (string dir in Directory.EnumerateDirectories(modsDir))
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(folderName) || !SafePathAndZipGuard.IsValidModId(folderName))
                continue;

            string modId = folderName;
            string name = folderName;
            string version = "local";
            string author = "本地安装";
            string desc = "本地已安装 Mod";
            bool isVisualOnly = false;

            string manifestPath = Path.Combine(dir, "mod.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                    var root = doc.RootElement;
                    string id = GetStr(root, "id");
                    if (!string.IsNullOrWhiteSpace(id) && SafePathAndZipGuard.IsValidModId(id.Trim()))
                        modId = id.Trim();
                    name = GetStr(root, "name", modId);
                    version = GetStr(root, "version", "local");
                    author = GetStr(root, "author", "本地安装");
                    desc = GetStr(root, "description", desc);
                    isVisualOnly = GetBool(root, "isVisualOnly");
                }
                catch
                {
                    // 忽略损坏的 mod.json，仍允许用户查看与卸载该本地目录
                }
            }

            result.Add(new HubCommunityModItem(
                ModId: modId,
                Name: name,
                Version: version,
                Author: author,
                UploaderName: author,
                Description: desc,
                CustomCardCount: 0,
                CustomEventCount: 0,
                AssetCount: 0,
                DownloadCount: 0,
                IsServerDefault: false,
                IsInCommunityStore: false,
                DownloadUrl: string.Empty,
                IsVisualOnly: isVisualOnly,
                IsLocalInstalled: true));
        }

        result.Sort((a, b) =>
        {
            int vCmp = b.IsVisualOnly.CompareTo(a.IsVisualOnly);
            if (vCmp != 0) return vCmp;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }

    /// <summary>
    /// 合并服务端列表与本地 BepInEx\mods\ 目录（纯视觉换肤包置顶，去重并标注本地安装状态）。
    /// </summary>
    public static List<HubCommunityModItem> MergeServerAndLocalMods(
        IReadOnlyList<HubCommunityModItem>? serverMods,
        IReadOnlyList<HubCommunityModItem>? localMods)
    {
        var localById = new Dictionary<string, HubCommunityModItem>(StringComparer.OrdinalIgnoreCase);
        if (localMods != null)
        {
            foreach (var lm in localMods)
            {
                if (!string.IsNullOrWhiteSpace(lm.ModId))
                    localById[lm.ModId] = lm;
            }
        }

        var merged = new List<HubCommunityModItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (serverMods != null)
        {
            foreach (var sm in serverMods)
            {
                if (string.IsNullOrWhiteSpace(sm.ModId) || !seen.Add(sm.ModId)) continue;
                bool installedLocally = localById.TryGetValue(sm.ModId, out var localMatch);
                bool visual = sm.IsVisualOnly || (localMatch?.IsVisualOnly == true);
                merged.Add(sm with { IsVisualOnly = visual, IsLocalInstalled = installedLocally });
            }
        }
        foreach (var kv in localById)
        {
            if (seen.Add(kv.Key))
                merged.Add(kv.Value);
        }

        merged.Sort((a, b) =>
        {
            int vCmp = b.IsVisualOnly.CompareTo(a.IsVisualOnly);
            if (vCmp != 0) return vCmp;
            int sCmp = b.IsServerDefault.CompareTo(a.IsServerDefault);
            if (sCmp != 0) return sCmp;
            int lCmp = b.IsLocalInstalled.CompareTo(a.IsLocalInstalled);
            if (lCmp != 0) return lCmp;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return merged;
    }

    /// <summary>
    /// 安全删除卸载本地及/或服务端 Mod：
    /// 1. 强校验 ModId 拦截路径穿越；
    /// 2. 清理本地 BepInEx\mods\{modId} 与下载缓存包；
    /// 3. 若配置了服务端地址，联动调用 DELETE /api/workshop/mods/{modId}（只读服 403/405 优雅降级）。
    /// </summary>
    public async Task<(bool Ok, bool DeletedLocal, bool DeletedServer, string Message)> DeleteModAsync(
        string? serverBase,
        string modId,
        string? gameDir,
        string? playerName = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return (false, false, false, "Mod ID 不能为空");

        string cleanId = modId.Trim();
        if (!SafePathAndZipGuard.IsValidModId(cleanId))
            return (false, false, false, $"非法的 Mod ID（已拦截路径穿越风险）：{cleanId}");

        bool deletedLocal = false;
        var notes = new List<string>();

        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            try
            {
                string modsDir = Path.Combine(gameDir, "BepInEx", "mods");
                if (Directory.Exists(modsDir))
                {
                    string targetDir = SafePathAndZipGuard.ResolveSafeChildPath(modsDir, cleanId);
                    if (Directory.Exists(targetDir))
                    {
                        Directory.Delete(targetDir, recursive: true);
                        deletedLocal = true;
                    }
                }

                string downloadsDir = Path.Combine(gameDir, "BepInEx", "config", "BazaarModCache", "downloads");
                if (Directory.Exists(downloadsDir))
                {
                    string archivePath = SafePathAndZipGuard.ResolveSafeChildPath(downloadsDir, $"{cleanId}.bazaarmod.zip");
                    if (File.Exists(archivePath))
                    {
                        File.Delete(archivePath);
                        deletedLocal = true;
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add($"本地文件清理异常：{ex.Message}");
            }
        }

        if (deletedLocal) notes.Add("已清理本地 Mod 目录与缓存");

        bool deletedServer = false;
        string normalized = NormalizeBase(serverBase ?? string.Empty);
        if (!string.IsNullOrEmpty(normalized))
        {
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Delete,
                    $"{normalized}/api/workshop/mods/{Uri.EscapeDataString(cleanId)}");
                string encodedName = EncodeHeaderPlayerName(playerName);
                if (!string.IsNullOrEmpty(encodedName))
                    req.Headers.TryAddWithoutValidation("X-Player-Name", encodedName);

                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    deletedServer = true;
                    notes.Add("服务端已删除卸载");
                }
                else if ((int)resp.StatusCode == 404)
                {
                    if (!deletedLocal) notes.Add("服务端未找到该 Mod");
                }
                else if ((int)resp.StatusCode == 403 || (int)resp.StatusCode == 405)
                {
                    notes.Add("服务端为只读/无删除权限（仅完成本地清理）");
                }
                else
                {
                    notes.Add($"服务端返回 HTTP {(int)resp.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                notes.Add($"服务端请求失败：{ex.Message}");
            }
        }

        bool ok = deletedLocal || deletedServer;
        string summary = notes.Count > 0 ? string.Join("；", notes) : "未找到可删除的本地或服务端 Mod";
        return (ok, deletedLocal, deletedServer, summary);
    }

    public async Task<(bool Ok, HubFoilSkinsState? State, string Message)> FetchFoilSkinsAsync(
        string serverBase,
        string? playerName,
        CancellationToken ct = default)
    {
        string normalized = NormalizeBase(serverBase);
        if (string.IsNullOrEmpty(normalized))
            return (false, null, "未连接服务端");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{normalized}/api/account/foil-skins");
            string encodedName = EncodeHeaderPlayerName(playerName);
            if (!string.IsNullOrEmpty(encodedName))
                req.Headers.TryAddWithoutValidation("X-Player-Name", encodedName);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"读取闪卡状态失败（HTTP {(int)resp.StatusCode}）");
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var state = new HubFoilSkinsState(
                UnlockAllFoilCardSkins: GetBool(root, "unlockAllFoilCardSkins"),
                AutoEquipAllFoilSkins: GetBool(root, "autoEquipAllFoilSkins"),
                TotalFoilCardSkins: GetInt(root, "totalFoilCardSkins"),
                OwnedFoilCardSkins: GetInt(root, "ownedFoilCardSkins"));
            return (true, state, "已同步全闪卡开关状态");
        }
        catch (Exception ex)
        {
            return (false, null, $"读取闪卡状态异常：{ex.Message}");
        }
    }

    public async Task<(bool Ok, HubFoilSkinsState? State, string Message)> UpdateFoilSkinsAsync(
        string serverBase,
        string? playerName,
        bool unlockAll,
        bool autoEquipAll,
        CancellationToken ct = default)
    {
        string normalized = NormalizeBase(serverBase);
        if (string.IsNullOrEmpty(normalized))
            return (false, null, "请先选择有效的服务器地址");
        try
        {
            string json = JsonSerializer.Serialize(new
            {
                unlockAllFoilCardSkins = unlockAll,
                autoEquipAllFoilSkins = autoEquipAll
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{normalized}/api/account/foil-skins")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            string encodedName = EncodeHeaderPlayerName(playerName);
            if (!string.IsNullOrEmpty(encodedName))
                req.Headers.TryAddWithoutValidation("X-Player-Name", encodedName);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"保存闪卡设置失败（HTTP {(int)resp.StatusCode}）");
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var state = new HubFoilSkinsState(
                UnlockAllFoilCardSkins: GetBool(root, "unlockAllFoilCardSkins"),
                AutoEquipAllFoilSkins: GetBool(root, "autoEquipAllFoilSkins"),
                TotalFoilCardSkins: GetInt(root, "totalFoilCardSkins"),
                OwnedFoilCardSkins: GetInt(root, "ownedFoilCardSkins"));
            string statusMsg = (state.UnlockAllFoilCardSkins, state.AutoEquipAllFoilSkins) switch
            {
                (true, true) => "已开启全部闪卡解锁并自动装备",
                (true, false) => "已解锁全部闪卡（未自动装备，可前往藏品手动挑选）",
                (false, true) => "已开启自动装备已拥有闪卡",
                _ => "已关闭全闪卡批量开关（保留原有开箱记录）",
            };
            return (true, state, statusMsg);
        }
        catch (Exception ex)
        {
            return (false, null, $"保存闪卡设置异常：{ex.Message}");
        }
    }

    private static string NormalizeBase(string url) => (url ?? string.Empty).Trim().TrimEnd('/');

    private static string EncodeHeaderPlayerName(string? playerName, string? fallback = null)
    {
        string raw = string.IsNullOrWhiteSpace(playerName)
            ? (fallback ?? string.Empty).Trim()
            : playerName.Trim();
        return string.IsNullOrEmpty(raw) ? string.Empty : Uri.EscapeDataString(raw);
    }

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

    private static int GetInt(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.TryGetInt32(out int n) ? n : 0;

    private static bool GetBool(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) && v.GetBoolean();

    private static string ReadModId(string manifestPath, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                string? id = idEl.GetString();
                if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            }
        }
        catch { }
        return fallback;
    }

    private static byte[] PackFolderToZip(string sourceDir, string modId)
    {
        if (!SafePathAndZipGuard.IsValidModId(modId))
            throw new InvalidOperationException($"非法的 Mod ID：{modId}");

        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                if (rel.StartsWith(".", StringComparison.Ordinal)
                    || rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/__pycache__/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (SafePathAndZipGuard.IsForbiddenExtension(rel))
                    continue;
                var entry = archive.CreateEntry($"{modId}/{rel}", CompressionLevel.Optimal);
                using var es = entry.Open();
                using var fs = File.OpenRead(file);
                fs.CopyTo(es);
            }
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
