using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using BepInEx;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarLauncher.Modules.Historical
{
    /// <summary>
    /// 千卡虚拟网格常驻轻量检索条目（全库 1,909 条常驻仅占 ~0.4 MB，支持 0 分配毫秒级筛选）。
    /// </summary>
    public struct CardSearchEntry
    {
        public string TemplateId;
        public string ArtKey;
        public string TitleZh;
        public string TitleEn;
        public string SearchFolded;
        public uint HeroMask;
        public ulong TagMaskLo;
        public ulong TagMaskHi;
        public byte CardType; /*0=Item,1=Skill*/
        public byte Size; /*0=Small,1=Medium,2=Large*/
        public byte LatestTier; /*0=Bronze..4=Legendary*/
        public byte VersionCount;
        public bool HasHistory;
        public string PrimaryHero;
    }

    public sealed class HistoricalTierDto
    {
        public Dictionary<string, double> Attributes = new(StringComparer.OrdinalIgnoreCase);
        public List<string> ActiveTooltipsZh = new();
        public List<string> PassiveTooltipsZh = new();
        public List<string> ActiveTooltipsEn = new();
        public List<string> PassiveTooltipsEn = new();
    }

    public sealed class HistoricalEnchantDto
    {
        public string Name = "";
        public string NameZh = "";
        public string TooltipZh = "";
        public string TooltipEn = "";
        public Dictionary<string, double> AttributeDelta = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class HistoricalDiffItem
    {
        public string Label = "";
        public string Before = "";
        public string After = "";
        public string Kind = "neutral"; /*buff|nerf|rework|neutral*/
    }

    public sealed class HistoricalDiffLine
    {
        public string Text = "";
        public string Kind = "same"; /*same|added|removed|changed*/
    }

    public sealed class HistoricalRevisionDto
    {
        public string StateKey = "";
        public string VersionTag = "";
        public string VersionRange = "";
        public int FirstSeq;
        public int LastSeq;
        public bool IsCurrent;
        public bool IsRework;
        public string StartingTier = "Bronze";
        public string Size = "Small";
        public List<string> Tags = new();
        public string TitleZh = "";
        public string TitleEn = "";
        public string CooldownText = "";
        public string AmmoText = "";
        public string MulticastText = "";
        public string CritText = "";
        public Dictionary<string, HistoricalTierDto> Tiers = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HistoricalEnchantDto> Enchantments = new(StringComparer.OrdinalIgnoreCase);
        public List<HistoricalDiffItem> DiffSummary = new();
        public List<HistoricalDiffLine> DiffCurrentLines = new();
        public List<HistoricalDiffLine> DiffHistoryLines = new();
    }

    public sealed class HistoricalCardDetail
    {
        public string TemplateId = "";
        public string ArtKey = "";
        public byte CardType;
        public string TitleZh = "";
        public string TitleEn = "";
        public List<string> Heroes = new();
        public List<HistoricalRevisionDto> Revisions = new();
    }

    public sealed class HistoricalVersionPresetDto
    {
        public string VersionTag = "";
        public string Label = "";
        public string Date = "";
        public int ChangedCardCount;
        public Dictionary<string, string> Overrides = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 历史版本卡库只读索引与按需详情存储（零外部原生依赖，直接从 historical_cards.pack 分段 Deflate 读取）：
    /// - 冷加载 1,909 条检索索引 &lt; 10ms，0 SQLite/P/Invoke 冲突；
    /// - 单卡历史详情与 13 附魔按 O(1) 文件偏移按需加载并配 64 容量 LRU 缓存；
    /// - 0 B GC Alloc 筛选引擎，支持中英文、拼音首字母、全拼、曾用名与多词空格交集检索；
    /// - 启用状态持久化至 BepInEx/config/historical_selections.json。
    /// </summary>
    public sealed class HistoricalCardIndexStore
    {
        private const string PackFileName = "historical_cards.pack";
        private const string SelectionFileName = "historical_selections.json";
        private const int DetailLruCapacity = 64;
        private static readonly byte[] ExpectedMagic = Encoding.ASCII.GetBytes("BZHP0001");

        private static readonly HistoricalCardIndexStore _instance = new();
        public static HistoricalCardIndexStore Instance => _instance;

        private readonly struct TocLocation
        {
            public readonly long Offset;
            public readonly int Length;

            public TocLocation(long offset, int length)
            {
                Offset = offset;
                Length = length;
            }
        }

        private sealed class LruNodeValue
        {
            public readonly string Key;
            public readonly HistoricalCardDetail Detail;

            public LruNodeValue(string key, HistoricalCardDetail detail)
            {
                Key = key;
                Detail = detail;
            }
        }

        private readonly object _gate = new();
        private bool _isLoaded;
        private string _packPath = string.Empty;
        private string _lastLoadError = string.Empty;
        private CardSearchEntry[] _entries = Array.Empty<CardSearchEntry>();
        private Dictionary<string, int> _entryIndexById = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, TocLocation> _detailToc = new(StringComparer.OrdinalIgnoreCase);
        private List<HistoricalVersionPresetDto> _presets = new();
        private ReadOnlyCollection<HistoricalVersionPresetDto> _presetsReadOnly;

        // 64 容量单卡详情 LRU 缓存
        private readonly Dictionary<string, LinkedListNode<LruNodeValue>> _detailLruMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<LruNodeValue> _detailLruOrder = new();

        // 当前已启用历史版本映射（TemplateId -> StateKey）
        private readonly Dictionary<string, string> _activeSelections = new(StringComparer.OrdinalIgnoreCase);
        private readonly ReadOnlyDictionary<string, string> _activeSelectionsReadOnly;

        // 服务端双向同步与沙盒局热切状态
        private const long MaxPackDownloadBytes = 64L * 1024L * 1024L;
        private bool _isDownloadingPack;
        private readonly List<Action<bool, string>> _pendingPackDownloadCallbacks = new();
        private string _activePresetId;
        private bool _serverSynced;
        private bool _isServerSandboxRun;
        private int _activeRunLockedCount;
        private bool _lastAppliedToActiveRun;
        private string _lastSyncHintMessage = string.Empty;
        private long _localMutationEpoch;

        /// <summary>可选外部沙盒局探测回调（与服务端 isSandboxRun 取并集决定 applyImmediately）。</summary>
        public Func<bool> LocalSandboxDetector;

        public event Action SelectionsChanged;

        private HistoricalCardIndexStore()
        {
            _presetsReadOnly = _presets.AsReadOnly();
            _activeSelectionsReadOnly = new ReadOnlyDictionary<string, string>(_activeSelections);
        }

        public bool IsLoaded
        {
            get
            {
                lock (_gate) return _isLoaded;
            }
        }

        public CardSearchEntry[] Entries => _entries;

        public string ResolvedPackPath => _packPath;

        public string LastLoadError => _lastLoadError;

        public bool IsDownloadingPack
        {
            get
            {
                lock (_gate) return _isDownloadingPack;
            }
        }

        public IReadOnlyDictionary<string, string> ActiveSelections => _activeSelectionsReadOnly;

        public int EnabledCount
        {
            get
            {
                lock (_gate) return _activeSelections.Count;
            }
        }

        public string ActivePresetId
        {
            get { lock (_gate) return _activePresetId; }
        }

        public bool ServerSynced
        {
            get { lock (_gate) return _serverSynced; }
        }

        public bool IsServerSandboxRun
        {
            get { lock (_gate) return _isServerSandboxRun; }
        }

        public int ActiveRunLockedCount
        {
            get { lock (_gate) return _activeRunLockedCount; }
        }

        public bool LastAppliedToActiveRun
        {
            get { lock (_gate) return _lastAppliedToActiveRun; }
        }

        public string LastSyncHintMessage
        {
            get { lock (_gate) return _lastSyncHintMessage; }
        }

        /// <summary>将 EHero 枚举映射为 HeroMask 位（严格对齐 1u &lt;&lt; (int)EHero）。</summary>
        public static uint GetHeroMaskBit(EHero hero)
        {
            int idx = (int)hero;
            return idx >= 0 && idx < 31 ? (1u << idx) : 0u;
        }

        /// <summary>将英雄内部名或中文别名映射为 HeroMask 位。</summary>
        public static uint GetHeroMaskBit(string heroName)
        {
            if (string.IsNullOrWhiteSpace(heroName)) return 0u;
            string clean = heroName.Trim();
            if (clean.Equals("Common", StringComparison.OrdinalIgnoreCase) || clean == "通用")
                return GetHeroMaskBit(EHero.Common);
            if (clean.Equals("Pygmalien", StringComparison.OrdinalIgnoreCase) || clean == "皮格马利翁" || clean == "皮格")
                return GetHeroMaskBit(EHero.Pygmalien);
            if (clean.Equals("Vanessa", StringComparison.OrdinalIgnoreCase) || clean == "瓦内莎")
                return GetHeroMaskBit(EHero.Vanessa);
            if (clean.Equals("Stelle", StringComparison.OrdinalIgnoreCase) || clean == "斯黛尔")
                return GetHeroMaskBit(EHero.Stelle);
            if (clean.Equals("Jules", StringComparison.OrdinalIgnoreCase) || clean == "朱尔斯")
                return GetHeroMaskBit(EHero.Jules);
            if (clean.Equals("Dooley", StringComparison.OrdinalIgnoreCase) || clean == "杜利")
                return GetHeroMaskBit(EHero.Dooley);
            if (clean.Equals("Mak", StringComparison.OrdinalIgnoreCase) || clean == "马克")
                return GetHeroMaskBit(EHero.Mak);
            if (clean.Equals("Karnok", StringComparison.OrdinalIgnoreCase) || clean == "卡诺克")
                return GetHeroMaskBit(EHero.Karnok);
            if (clean.Equals("Hero8", StringComparison.OrdinalIgnoreCase)
                || clean.Equals("The Dragons", StringComparison.OrdinalIgnoreCase)
                || clean.Equals("Dragons", StringComparison.OrdinalIgnoreCase)
                || clean == "双龙")
                return GetHeroMaskBit(EHero.Hero8);
            if (Enum.TryParse<EHero>(clean, true, out var parsed))
                return GetHeroMaskBit(parsed);
            return 0u;
        }

        /// <summary>确保历史卡库轻量索引与预设已就绪（幂等、线程安全）。</summary>
        public bool EnsureLoaded()
        {
            if (_isLoaded) return true;
            lock (_gate)
            {
                if (_isLoaded) return true;
                try
                {
                    string packPath = ResolvePackPath();
                    if (string.IsNullOrEmpty(packPath) || !File.Exists(packPath))
                    {
                        _lastLoadError = "未找到历史版本数据包 historical_cards.pack";
                        BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] {_lastLoadError}");
                        return false;
                    }

                    LoadPackIndexLocked(packPath);
                    _packPath = packPath;
                    LoadSelectionsFromDiskLocked();
                    _isLoaded = true;
                    _lastLoadError = string.Empty;
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[HistoricalCardIndexStore] 已加载历史卡库索引: cards={_entries.Length}, presets={_presets.Count}, enabled={_activeSelections.Count}, path={packPath}");
                    return true;
                }
                catch (Exception ex)
                {
                    _lastLoadError = ex.Message;
                    BazaarLauncherPlugin.Log?.LogError($"[HistoricalCardIndexStore] 加载历史卡库失败: {ex}");
                    return false;
                }
            }
        }

        /// <summary>
        /// 确保历史版本数据包已就绪；若本地尚未存在 historical_cards.pack，则在后台从服务端
        /// GET /api/mods/history/pack 自动下载、校验 BZHP0001 文件头后原子写入 BepInEx/config/historical_cards.pack
        /// 并完成加载。并发调用会自动合并，所有回调统一经 MainThreadDispatcher 派发回主线程。
        /// </summary>
        public void EnsureLoadedOrDownloadAsync(string serverBaseUrl = null, Action<bool, string> onCompleted = null)
        {
            if (EnsureLoaded())
            {
                if (onCompleted != null)
                {
                    MainThreadDispatcher.Enqueue(() => InvokeDownloadCallbackSafe(onCompleted, true, "历史版本图鉴已就绪"));
                }
                return;
            }

            lock (_gate)
            {
                if (_isLoaded)
                {
                    if (onCompleted != null)
                    {
                        MainThreadDispatcher.Enqueue(() => InvokeDownloadCallbackSafe(onCompleted, true, "历史版本图鉴已就绪"));
                    }
                    return;
                }

                if (onCompleted != null)
                {
                    _pendingPackDownloadCallbacks.Add(onCompleted);
                }

                if (_isDownloadingPack)
                {
                    return;
                }

                _isDownloadingPack = true;
            }

            string effectiveBase = ResolveDownloadServerBaseUrl(serverBaseUrl);
            if (string.IsNullOrEmpty(effectiveBase))
            {
                CompletePackDownload(false, "尚未连接服务器，暂时无法下载历史版本数据包", loadedNow: false);
                return;
            }

            Task.Run(() => DownloadAndLoadPackCoreAsync(effectiveBase));
        }

        private async Task DownloadAndLoadPackCoreAsync(string baseUrl)
        {
            string tmpPath = string.Empty;
            try
            {
                string packUrl = baseUrl + "/api/mods/history/pack";
                string targetPath = ResolvePackWriteTargetPath();
                string targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                tmpPath = targetPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";

                using var linked = HttpClientHub.CreateLinkedCts();
                using var req = new HttpRequestMessage(HttpMethod.Get, packUrl);
                NameAuth.ApplyAuthHeaders(req);

                BazaarLauncherPlugin.Log?.LogInfo($"[HistoricalCardIndexStore] 本地缺少历史数据包，开始从服务端下载: {packUrl}");

                using var resp = await HttpClientHub.DownloadClient
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                    .ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    string userMsg = resp.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? "当前服务器暂未提供历史版本数据包"
                        : "下载历史版本数据包失败，请稍后重试";
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[HistoricalCardIndexStore] 服务端历史数据包下载失败: HTTP {(int)resp.StatusCode} ({packUrl})");
                    CompletePackDownload(false, userMsg, loadedNow: false);
                    return;
                }

                long? contentLength = resp.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > MaxPackDownloadBytes)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[HistoricalCardIndexStore] 历史数据包体积超限: {contentLength.Value} bytes");
                    CompletePackDownload(false, "历史版本数据包校验未通过，请稍后重试", loadedNow: false);
                    return;
                }

                byte[] headerBytes = new byte[ExpectedMagic.Length];
                int headerFilled = 0;
                long totalBytes = 0;

                using (var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: false))
                {
                    byte[] buffer = new byte[81920];
                    while (true)
                    {
                        int read = await netStream.ReadAsync(buffer, 0, buffer.Length, linked.Token).ConfigureAwait(false);
                        if (read <= 0)
                            break;

                        totalBytes += read;
                        if (totalBytes > MaxPackDownloadBytes)
                        {
                            BazaarLauncherPlugin.Log?.LogWarning(
                                $"[HistoricalCardIndexStore] 下载历史数据包超过最大体积限制 ({MaxPackDownloadBytes} bytes)");
                            CompletePackDownload(false, "历史版本数据包校验未通过，请稍后重试", loadedNow: false);
                            return;
                        }

                        if (headerFilled < headerBytes.Length)
                        {
                            int copyLen = Math.Min(headerBytes.Length - headerFilled, read);
                            Buffer.BlockCopy(buffer, 0, headerBytes, headerFilled, copyLen);
                            headerFilled += copyLen;
                        }

                        fs.Write(buffer, 0, read);
                    }
                    fs.Flush();
                }

                if (totalBytes < 32 || headerFilled < ExpectedMagic.Length || !IsValidPackMagic(headerBytes))
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[HistoricalCardIndexStore] 下载的历史数据包头校验失败: bytes={totalBytes}");
                    CompletePackDownload(false, "历史版本数据包校验未通过，请稍后重试", loadedNow: false);
                    return;
                }

                if (File.Exists(targetPath))
                {
                    File.Copy(tmpPath, targetPath, overwrite: true);
                    TryDeleteFileQuietly(tmpPath);
                }
                else
                {
                    File.Move(tmpPath, targetPath);
                }
                tmpPath = string.Empty;

                bool loaded = EnsureLoaded() || TryLoadPackFromSpecificPath(targetPath);
                if (!loaded)
                {
                    CompletePackDownload(false, "历史版本数据包解析失败，请稍后重试", loadedNow: false);
                    return;
                }

                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[HistoricalCardIndexStore] 历史数据包自动下载并加载成功: bytes={totalBytes}, path={targetPath}");
                CompletePackDownload(true, "历史版本数据包已同步完成", loadedNow: true);
            }
            catch (OperationCanceledException)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[HistoricalCardIndexStore] 历史数据包下载超时或已取消");
                CompletePackDownload(false, "下载历史版本数据包超时，请稍后重试", loadedNow: false);
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] 历史数据包下载异常: {ex.Message}");
                CompletePackDownload(false, "无法连接服务器获取历史版本数据包，请稍后重试", loadedNow: false);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tmpPath))
                {
                    TryDeleteFileQuietly(tmpPath);
                }
            }
        }

        private bool TryLoadPackFromSpecificPath(string packPath)
        {
            if (string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath))
                return false;

            lock (_gate)
            {
                if (_isLoaded) return true;
                try
                {
                    string fullPath = Path.GetFullPath(packPath);
                    LoadPackIndexLocked(fullPath);
                    _packPath = fullPath;
                    LoadSelectionsFromDiskLocked();
                    _isLoaded = true;
                    _lastLoadError = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    _lastLoadError = ex.Message;
                    BazaarLauncherPlugin.Log?.LogError($"[HistoricalCardIndexStore] 加载历史卡库失败: {ex}");
                    return false;
                }
            }
        }

        private void CompletePackDownload(bool ok, string message, bool loadedNow)
        {
            Action<bool, string>[] callbacks;
            lock (_gate)
            {
                _isDownloadingPack = false;
                if (!ok && !string.IsNullOrWhiteSpace(message))
                {
                    _lastLoadError = message;
                }
                callbacks = _pendingPackDownloadCallbacks.Count > 0
                    ? _pendingPackDownloadCallbacks.ToArray()
                    : Array.Empty<Action<bool, string>>();
                _pendingPackDownloadCallbacks.Clear();
            }

            if (!loadedNow && callbacks.Length == 0)
                return;

            MainThreadDispatcher.Enqueue(() =>
            {
                if (loadedNow)
                {
                    NotifySelectionsChangedSafe();
                }

                for (int i = 0; i < callbacks.Length; i++)
                {
                    InvokeDownloadCallbackSafe(callbacks[i], ok, message);
                }
            });
        }

        private static void InvokeDownloadCallbackSafe(Action<bool, string> callback, bool ok, string message)
        {
            if (callback == null) return;
            try
            {
                callback(ok, message ?? string.Empty);
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] 历史数据包下载回调异常: {ex.Message}");
            }
        }

        private static string ResolveDownloadServerBaseUrl(string serverBaseUrl)
        {
            string raw = string.IsNullOrWhiteSpace(serverBaseUrl)
                ? NameAuth.GetServerBaseUrl()
                : serverBaseUrl;
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            string trimmed = raw.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri))
                return string.Empty;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
            return trimmed;
        }

        private static string ResolvePackWriteTargetPath()
        {
            string cfgDir = null;
            try { cfgDir = Paths.ConfigPath; } catch { }
            if (string.IsNullOrWhiteSpace(cfgDir))
                cfgDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? ".", "BepInEx", "config");
            return Path.GetFullPath(Path.Combine(cfgDir, PackFileName));
        }

        private static bool IsValidPackMagic(byte[] header)
        {
            if (header == null || header.Length < ExpectedMagic.Length)
                return false;
            for (int i = 0; i < ExpectedMagic.Length; i++)
            {
                if (header[i] != ExpectedMagic[i])
                    return false;
            }
            return true;
        }

        private static void TryDeleteFileQuietly(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 零分配毫秒级多维筛选（支持多词空格交集检索 + 英雄位掩码 + 物品/技能 + 尺寸位掩码 + 仅看有变动 + 仅看已启用）。
        /// </summary>
        public int Filter(
            string query,
            uint heroMask,
            int categoryFilter,
            byte sizeMask,
            bool onlyChanged,
            bool onlyEnabled,
            int[] outIndices)
        {
            if (outIndices == null || outIndices.Length == 0)
                return 0;
            if (!_isLoaded && !EnsureLoaded())
                return 0;

            CardSearchEntry[] entries = _entries;
            int total = entries.Length;
            int cap = outIndices.Length;
            bool hasQuery = !string.IsNullOrWhiteSpace(query);
            int matched = 0;

            lock (_gate)
            {
                for (int i = 0; i < total; i++)
                {
                    ref readonly CardSearchEntry e = ref entries[i];

                    if (heroMask != 0u && (e.HeroMask & heroMask) == 0u)
                        continue;

                    if (categoryFilter >= 0 && e.CardType != (byte)categoryFilter)
                        continue;

                    if (sizeMask != 0)
                    {
                        int bit = 1 << e.Size;
                        if ((sizeMask & bit) == 0)
                            continue;
                    }

                    if (onlyChanged && !e.HasHistory)
                        continue;

                    if (onlyEnabled && !_activeSelections.ContainsKey(e.TemplateId))
                        continue;

                    if (hasQuery && !MatchesAllQueryTokensZeroAlloc(e.SearchFolded, query))
                        continue;

                    outIndices[matched++] = i;
                    if (matched >= cap)
                        break;
                }
            }

            return matched;
        }

        /// <summary>按模板 GUID 按需加载单卡历史详情（内置 64 容量 O(1) LRU 缓存）。</summary>
        public HistoricalCardDetail GetDetail(string templateId)
        {
            if (string.IsNullOrWhiteSpace(templateId))
                return null;
            if (!_isLoaded && !EnsureLoaded())
                return null;

            string key = templateId.Trim();
            TocLocation loc;
            string packPath;

            lock (_gate)
            {
                if (_detailLruMap.TryGetValue(key, out var existingNode))
                {
                    if (!ReferenceEquals(_detailLruOrder.First, existingNode))
                    {
                        _detailLruOrder.Remove(existingNode);
                        _detailLruOrder.AddFirst(existingNode);
                    }
                    return existingNode.Value.Detail;
                }

                if (!_detailToc.TryGetValue(key, out loc))
                    return null;
                packPath = _packPath;
            }

            HistoricalCardDetail detail = null;
            try
            {
                byte[] compBytes = new byte[loc.Length];
                using (var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    fs.Seek(loc.Offset, SeekOrigin.Begin);
                    ReadExactly(fs, compBytes, 0, loc.Length);
                }

                string json = DecompressRawDeflateUtf8(compBytes);
                detail = JsonConvert.DeserializeObject<HistoricalCardDetail>(json);
                NormalizeDetailAfterDeserialize(detail);
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] 读取单卡历史详情失败 ({key}): {ex.Message}");
                return null;
            }

            if (detail == null)
                return null;

            lock (_gate)
            {
                if (_detailLruMap.TryGetValue(key, out var raceNode))
                    return raceNode.Value.Detail;

                var node = new LinkedListNode<LruNodeValue>(new LruNodeValue(key, detail));
                _detailLruOrder.AddFirst(node);
                _detailLruMap[key] = node;

                while (_detailLruOrder.Count > DetailLruCapacity)
                {
                    var oldest = _detailLruOrder.Last;
                    if (oldest == null) break;
                    _detailLruOrder.RemoveLast();
                    _detailLruMap.Remove(oldest.Value.Key);
                }
            }

            return detail;
        }

        public IReadOnlyList<HistoricalVersionPresetDto> GetVersionPresets()
        {
            if (!_isLoaded)
                EnsureLoaded();
            return _presetsReadOnly;
        }

        public bool IsEnabled(string templateId)
        {
            if (string.IsNullOrWhiteSpace(templateId)) return false;
            lock (_gate) return _activeSelections.ContainsKey(templateId.Trim());
        }

        public string GetSelectedStateKey(string templateId)
        {
            if (string.IsNullOrWhiteSpace(templateId)) return null;
            lock (_gate)
            {
                return _activeSelections.TryGetValue(templateId.Trim(), out string key) ? key : null;
            }
        }

        public void SetSelection(string templateId, string stateKey)
        {
            if (string.IsNullOrWhiteSpace(templateId)) return;
            string tid = templateId.Trim();
            string cleanKey = stateKey == null ? string.Empty : stateKey.Trim();

            if (string.IsNullOrEmpty(cleanKey) || cleanKey.Equals("current", StringComparison.OrdinalIgnoreCase))
            {
                ClearSelection(tid);
                return;
            }

            bool changed = false;
            Dictionary<string, string> snapshot = null;
            long mutationEpoch = 0;
            lock (_gate)
            {
                if (!_activeSelections.TryGetValue(tid, out string existing)
                    || !string.Equals(existing, cleanKey, StringComparison.OrdinalIgnoreCase))
                {
                    _activeSelections[tid] = cleanKey;
                    _activePresetId = null;
                    _lastAppliedToActiveRun = false;
                    _lastSyncHintMessage = string.Empty;
                    mutationEpoch = ++_localMutationEpoch;
                    SaveSelectionsToDiskLocked();
                    snapshot = new Dictionary<string, string>(_activeSelections, StringComparer.OrdinalIgnoreCase);
                    changed = true;
                }
            }

            if (changed)
            {
                NotifySelectionsChangedSafe();
                PushSelectionMutationAsync(snapshot, presetId: null, applyPresetVersion: null, heroMask: 0u, clearAll: false, mutationEpoch: mutationEpoch);
            }
        }

        public void ClearSelection(string templateId)
        {
            if (string.IsNullOrWhiteSpace(templateId)) return;
            string tid = templateId.Trim();
            bool changed = false;
            Dictionary<string, string> snapshot = null;
            long mutationEpoch = 0;

            lock (_gate)
            {
                if (_activeSelections.Remove(tid))
                {
                    _activePresetId = null;
                    _lastAppliedToActiveRun = false;
                    _lastSyncHintMessage = string.Empty;
                    mutationEpoch = ++_localMutationEpoch;
                    SaveSelectionsToDiskLocked();
                    snapshot = new Dictionary<string, string>(_activeSelections, StringComparer.OrdinalIgnoreCase);
                    changed = true;
                }
            }

            if (changed)
            {
                NotifySelectionsChangedSafe();
                PushSelectionMutationAsync(snapshot, presetId: null, applyPresetVersion: null, heroMask: 0u, clearAll: false, mutationEpoch: mutationEpoch);
            }
        }

        /// <summary>
        /// 一键套用大版本预设（heroMaskFilter == 0 全英雄生效；非 0 时仅针对匹配英雄套用，不影响其他英雄已选配置）。
        /// </summary>
        public void ApplyPreset(string versionTag, uint heroMaskFilter = 0)
        {
            if (string.IsNullOrWhiteSpace(versionTag)) return;
            if (!_isLoaded && !EnsureLoaded()) return;

            string targetTag = versionTag.Trim();
            bool changed = false;
            Dictionary<string, string> snapshot = null;
            string nextPresetId = null;
            long mutationEpoch = 0;

            lock (_gate)
            {
                HistoricalVersionPresetDto preset = null;
                for (int i = 0; i < _presets.Count; i++)
                {
                    if (string.Equals(_presets[i].VersionTag, targetTag, StringComparison.OrdinalIgnoreCase))
                    {
                        preset = _presets[i];
                        break;
                    }
                }
                if (preset == null)
                    return;

                if (heroMaskFilter == 0u)
                {
                    _activeSelections.Clear();
                    if (preset.Overrides != null)
                    {
                        foreach (var kv in preset.Overrides)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                                _activeSelections[kv.Key.Trim()] = kv.Value.Trim();
                        }
                    }
                    _activePresetId = preset.VersionTag;
                    _lastAppliedToActiveRun = false;
                    _lastSyncHintMessage = string.Empty;
                    mutationEpoch = ++_localMutationEpoch;
                    SaveSelectionsToDiskLocked();
                    snapshot = new Dictionary<string, string>(_activeSelections, StringComparer.OrdinalIgnoreCase);
                    nextPresetId = _activePresetId;
                    changed = true;
                }
                else
                {
                    // 先清除同英雄筛选范围内的旧选，再写入该预设下对应英雄的覆写项
                    var toRemove = new List<string>();
                    foreach (var kv in _activeSelections)
                    {
                        if (_entryIndexById.TryGetValue(kv.Key, out int idx)
                            && (_entries[idx].HeroMask & heroMaskFilter) != 0u)
                        {
                            toRemove.Add(kv.Key);
                        }
                    }
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        _activeSelections.Remove(toRemove[i]);
                        changed = true;
                    }

                    if (preset.Overrides != null)
                    {
                        foreach (var kv in preset.Overrides)
                        {
                            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                                continue;
                            string tid = kv.Key.Trim();
                            if (_entryIndexById.TryGetValue(tid, out int idx)
                                && (_entries[idx].HeroMask & heroMaskFilter) != 0u)
                            {
                                _activeSelections[tid] = kv.Value.Trim();
                                changed = true;
                            }
                        }
                    }

                    if (changed)
                    {
                        _activePresetId = null;
                        _lastAppliedToActiveRun = false;
                        _lastSyncHintMessage = string.Empty;
                        mutationEpoch = ++_localMutationEpoch;
                        SaveSelectionsToDiskLocked();
                        snapshot = new Dictionary<string, string>(_activeSelections, StringComparer.OrdinalIgnoreCase);
                        nextPresetId = null;
                    }
                }
            }

            if (changed)
            {
                NotifySelectionsChangedSafe();
                PushSelectionMutationAsync(snapshot, presetId: nextPresetId, applyPresetVersion: targetTag, heroMask: heroMaskFilter, clearAll: false, mutationEpoch: mutationEpoch);
            }
        }

        public void ClearAllSelections()
        {
            bool changed = false;
            long mutationEpoch = 0;
            lock (_gate)
            {
                if (_activeSelections.Count > 0 || !string.IsNullOrEmpty(_activePresetId))
                {
                    _activeSelections.Clear();
                    _activePresetId = null;
                    _lastAppliedToActiveRun = false;
                    _lastSyncHintMessage = string.Empty;
                    mutationEpoch = ++_localMutationEpoch;
                    SaveSelectionsToDiskLocked();
                    changed = true;
                }
            }

            if (changed)
            {
                NotifySelectionsChangedSafe();
                PushSelectionMutationAsync(
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    presetId: null,
                    applyPresetVersion: null,
                    heroMask: 0u,
                    clearAll: true,
                    mutationEpoch: mutationEpoch);
            }
        }

        /// <summary>
        /// 异步从服务端 GET /api/mods/history/selection 拉取最新历史卡选配与对局锁定/沙盒状态；
        /// 断网或离线时静默回退本地 historical_selections.json，绝不阻塞 UI。
        /// </summary>
        public Task SyncFromServerAsync(CancellationToken ct = default)
        {
            long startEpoch;
            lock (_gate) startEpoch = _localMutationEpoch;

            return Task.Run(async () =>
            {
                try
                {
                    var resp = await ModContentSyncClient.Instance
                        .SendHistorySelectionRequestAsync(HttpMethod.Get, null, ct)
                        .ConfigureAwait(false);
                    if (resp == null) return;

                    bool isSandbox = (bool?)(resp["isSandboxRun"] ?? resp["IsSandboxRun"]) ?? false;
                    int lockedCount = 0;
                    if (resp["activeRunLockedOverrides"] is JObject lockedObj) lockedCount = lockedObj.Count;
                    string serverPreset = ((string)(resp["presetId"] ?? resp["PresetId"]))?.Trim();
                    if (string.IsNullOrEmpty(serverPreset)) serverPreset = null;

                    var serverMap = ParseOverridesObject(resp["overrides"] as JObject);
                    bool changed = false;

                    lock (_gate)
                    {
                        _serverSynced = true;
                        _isServerSandboxRun = isSandbox;
                        _activeRunLockedCount = lockedCount;

                        // 若拉取期间玩家未进行新的本地点击，则以服务端权威状态对齐本地映射
                        if (_localMutationEpoch == startEpoch && serverMap != null)
                        {
                            if (!DictionariesEqualIgnoreCase(_activeSelections, serverMap)
                                || !string.Equals(_activePresetId ?? string.Empty, serverPreset ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                            {
                                _activeSelections.Clear();
                                foreach (var kv in serverMap) _activeSelections[kv.Key] = kv.Value;
                                _activePresetId = serverPreset;
                                SaveSelectionsToDiskLocked();
                                changed = true;
                            }
                            else
                            {
                                changed = true; // 刷新沙盒/锁局状态显示
                            }
                        }
                        else
                        {
                            changed = true;
                        }
                    }

                    if (changed)
                    {
                        MainThreadDispatcher.Enqueue(NotifySelectionsChangedSafe);
                    }
                }
                catch (Exception ex)
                {
                    DiagLog.SwallowOnce("HistoricalCardIndexStore.SyncFromServer", ex);
                }
            }, ct);
        }

        private bool ShouldRequestImmediateApply()
        {
            lock (_gate)
            {
                if (_isServerSandboxRun) return true;
            }
            try
            {
                return LocalSandboxDetector != null && LocalSandboxDetector();
            }
            catch
            {
                return false;
            }
        }

        private void PushSelectionMutationAsync(
            Dictionary<string, string> overridesSnapshot,
            string presetId,
            string applyPresetVersion,
            uint heroMask,
            bool clearAll,
            long mutationEpoch)
        {
            bool applyImmediately = ShouldRequestImmediateApply();
            var payload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["overrides"] = overridesSnapshot ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                ["presetId"] = presetId,
                ["clearAll"] = clearAll,
                ["applyImmediately"] = applyImmediately,
            };
            if (!string.IsNullOrWhiteSpace(applyPresetVersion))
            {
                payload["applyPresetVersion"] = applyPresetVersion;
                payload["heroMask"] = heroMask;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var resp = await ModContentSyncClient.Instance
                        .SendHistorySelectionRequestAsync(HttpMethod.Put, payload)
                        .ConfigureAwait(false);
                    if (resp == null) return;

                    bool ok = (bool?)(resp["ok"] ?? resp["Ok"]) ?? true;
                    bool appliedNow = (bool?)(resp["appliedToActiveRun"] ?? resp["AppliedToActiveRun"]) ?? false;
                    string serverMsg = ((string)(resp["message"] ?? resp["Message"]))?.Trim() ?? string.Empty;
                    string serverPreset = ((string)(resp["presetId"] ?? resp["PresetId"]))?.Trim();
                    if (string.IsNullOrEmpty(serverPreset)) serverPreset = null;
                    var serverMap = ParseOverridesObject(resp["overrides"] as JObject);

                    lock (_gate)
                    {
                        _serverSynced = true;
                        if (_localMutationEpoch == mutationEpoch)
                        {
                            _lastAppliedToActiveRun = appliedNow;
                            _lastSyncHintMessage = appliedNow
                                ? "已在当前沙盒局立即生效"
                                : (!string.IsNullOrEmpty(serverMsg) ? serverMsg : string.Empty);

                            if (ok && serverMap != null && !DictionariesEqualIgnoreCase(_activeSelections, serverMap))
                            {
                                _activeSelections.Clear();
                                foreach (var kv in serverMap) _activeSelections[kv.Key] = kv.Value;
                                _activePresetId = serverPreset;
                                SaveSelectionsToDiskLocked();
                            }
                            else if (ok)
                            {
                                _activePresetId = serverPreset;
                            }
                        }
                    }

                    if (appliedNow)
                    {
                        // 沙盒局原子热切成功：立即清 ETag 并强拉 /api/mods/active-bindings 刷新局内文案/角标/尺寸/任务
                        await ModContentSyncClient.Instance.ForceResyncActiveBindingsAfterMutationAsync().ConfigureAwait(false);
                    }

                    MainThreadDispatcher.Enqueue(NotifySelectionsChangedSafe);
                }
                catch (Exception ex)
                {
                    DiagLog.SwallowOnce("HistoricalCardIndexStore.PushSelection", ex);
                }
            });
        }

        private static Dictionary<string, string> ParseOverridesObject(JObject obj)
        {
            if (obj == null) return null;
            var map = new Dictionary<string, string>(obj.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var prop in obj.Properties())
            {
                string k = prop.Name?.Trim();
                string v = prop.Value?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                {
                    map[k] = v;
                }
            }
            return map;
        }

        private static bool DictionariesEqualIgnoreCase(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out string bv) || !string.Equals(kv.Value, bv, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        // ── 内部二进制解包与持久化 ────────────────────────────────────────────

        private void LoadPackIndexLocked(string packPath)
        {
            using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            byte[] magic = br.ReadBytes(8);
            if (magic.Length != 8)
                throw new InvalidDataException("historical_cards.pack 文件头长度不足。");
            for (int i = 0; i < 8; i++)
            {
                if (magic[i] != ExpectedMagic[i])
                    throw new InvalidDataException("historical_cards.pack 魔数不匹配。");
            }

            uint idxCompLen = br.ReadUInt32();
            uint presetsCompLen = br.ReadUInt32();
            uint detailCount = br.ReadUInt32();
            ulong tocOffset = br.ReadUInt64();

            byte[] idxBytes = new byte[idxCompLen];
            ReadExactly(fs, idxBytes, 0, (int)idxCompLen);
            byte[] presetsBytes = new byte[presetsCompLen];
            ReadExactly(fs, presetsBytes, 0, (int)presetsCompLen);

            string idxJson = DecompressRawDeflateUtf8(idxBytes);
            var parsedEntries = JsonConvert.DeserializeObject<CardSearchEntry[]>(idxJson) ?? Array.Empty<CardSearchEntry>();
            var entryMap = new Dictionary<string, int>(parsedEntries.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < parsedEntries.Length; i++)
            {
                if (parsedEntries[i].TemplateId == null) parsedEntries[i].TemplateId = string.Empty;
                if (parsedEntries[i].ArtKey == null) parsedEntries[i].ArtKey = string.Empty;
                if (parsedEntries[i].TitleZh == null) parsedEntries[i].TitleZh = string.Empty;
                if (parsedEntries[i].TitleEn == null) parsedEntries[i].TitleEn = string.Empty;
                if (parsedEntries[i].SearchFolded == null) parsedEntries[i].SearchFolded = string.Empty;
                if (parsedEntries[i].PrimaryHero == null) parsedEntries[i].PrimaryHero = "Common";
                if (parsedEntries[i].TemplateId.Length > 0)
                    entryMap[parsedEntries[i].TemplateId] = i;
            }

            string presetsJson = DecompressRawDeflateUtf8(presetsBytes);
            var parsedPresets = JsonConvert.DeserializeObject<List<HistoricalVersionPresetDto>>(presetsJson) ?? new List<HistoricalVersionPresetDto>();
            for (int i = 0; i < parsedPresets.Count; i++)
            {
                var p = parsedPresets[i];
                if (p.Overrides == null)
                    p.Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                else if (p.Overrides.Comparer != StringComparer.OrdinalIgnoreCase)
                    p.Overrides = new Dictionary<string, string>(p.Overrides, StringComparer.OrdinalIgnoreCase);
            }

            fs.Seek((long)tocOffset, SeekOrigin.Begin);
            uint tocCompLen = br.ReadUInt32();
            byte[] tocCompBytes = new byte[tocCompLen];
            ReadExactly(fs, tocCompBytes, 0, (int)tocCompLen);
            byte[] tocRaw = DecompressRawDeflateBytes(tocCompBytes);

            var toc = new Dictionary<string, TocLocation>((int)detailCount, StringComparer.OrdinalIgnoreCase);
            using (var ms = new MemoryStream(tocRaw, writable: false))
            using (var tbr = new BinaryReader(ms, Encoding.ASCII, leaveOpen: false))
            {
                for (uint i = 0; i < detailCount; i++)
                {
                    byte idLen = tbr.ReadByte();
                    byte[] idBytes = tbr.ReadBytes(idLen);
                    ulong off = tbr.ReadUInt64();
                    uint clen = tbr.ReadUInt32();
                    string tid = Encoding.ASCII.GetString(idBytes);
                    toc[tid] = new TocLocation((long)off, (int)clen);
                }
            }

            _entries = parsedEntries;
            _entryIndexById = entryMap;
            _presets = parsedPresets;
            _presetsReadOnly = _presets.AsReadOnly();
            _detailToc = toc;
        }

        private static void NormalizeDetailAfterDeserialize(HistoricalCardDetail detail)
        {
            if (detail == null) return;
            detail.Heroes ??= new List<string>();
            detail.Revisions ??= new List<HistoricalRevisionDto>();
            for (int i = 0; i < detail.Revisions.Count; i++)
            {
                var rev = detail.Revisions[i];
                if (rev == null) continue;
                rev.Tags ??= new List<string>();
                rev.DiffSummary ??= new List<HistoricalDiffItem>();
                rev.DiffCurrentLines ??= new List<HistoricalDiffLine>();
                rev.DiffHistoryLines ??= new List<HistoricalDiffLine>();

                if (rev.Tiers == null)
                    rev.Tiers = new Dictionary<string, HistoricalTierDto>(StringComparer.OrdinalIgnoreCase);
                else if (rev.Tiers.Comparer != StringComparer.OrdinalIgnoreCase)
                    rev.Tiers = new Dictionary<string, HistoricalTierDto>(rev.Tiers, StringComparer.OrdinalIgnoreCase);

                foreach (var td in rev.Tiers.Values)
                {
                    if (td == null) continue;
                    if (td.Attributes == null)
                        td.Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    else if (td.Attributes.Comparer != StringComparer.OrdinalIgnoreCase)
                        td.Attributes = new Dictionary<string, double>(td.Attributes, StringComparer.OrdinalIgnoreCase);
                    td.ActiveTooltipsZh ??= new List<string>();
                    td.PassiveTooltipsZh ??= new List<string>();
                    td.ActiveTooltipsEn ??= new List<string>();
                    td.PassiveTooltipsEn ??= new List<string>();
                }

                if (rev.Enchantments == null)
                    rev.Enchantments = new Dictionary<string, HistoricalEnchantDto>(StringComparer.OrdinalIgnoreCase);
                else if (rev.Enchantments.Comparer != StringComparer.OrdinalIgnoreCase)
                    rev.Enchantments = new Dictionary<string, HistoricalEnchantDto>(rev.Enchantments, StringComparer.OrdinalIgnoreCase);

                foreach (var en in rev.Enchantments.Values)
                {
                    if (en == null) continue;
                    if (en.AttributeDelta == null)
                        en.AttributeDelta = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    else if (en.AttributeDelta.Comparer != StringComparer.OrdinalIgnoreCase)
                        en.AttributeDelta = new Dictionary<string, double>(en.AttributeDelta, StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        private static string ResolvePackPath()
        {
            string envPath = Environment.GetEnvironmentVariable("BAZAAR_HISTORICAL_PACK");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
                return Path.GetFullPath(envPath);

            var candidates = new List<string>(10);
            try
            {
                if (!string.IsNullOrWhiteSpace(Paths.ConfigPath))
                    candidates.Add(Path.Combine(Paths.ConfigPath, PackFileName));
                if (!string.IsNullOrWhiteSpace(Paths.PluginPath))
                    candidates.Add(Path.Combine(Paths.PluginPath, PackFileName));
                if (!string.IsNullOrWhiteSpace(Paths.BepInExRootPath))
                {
                    candidates.Add(Path.Combine(Paths.BepInExRootPath, "data", PackFileName));
                    candidates.Add(Path.Combine(Paths.BepInExRootPath, "config", PackFileName));
                }
                if (!string.IsNullOrWhiteSpace(Paths.GameRootPath))
                {
                    candidates.Add(Path.Combine(Paths.GameRootPath, "data", PackFileName));
                    candidates.Add(Path.Combine(Paths.GameRootPath, "dist", "data", PackFileName));
                }
            }
            catch
            {
                // 单元测试或非 BepInEx 宿主环境忽略 Paths 异常
            }

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                candidates.Add(Path.Combine(baseDir, "BepInEx", "config", PackFileName));
                candidates.Add(Path.Combine(baseDir, "dist", "data", PackFileName));
            }

            try
            {
                string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string cur = asmDir;
                for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
                {
                    candidates.Add(Path.Combine(cur, PackFileName));
                    candidates.Add(Path.Combine(cur, "dist", "data", PackFileName));
                    cur = Directory.GetParent(cur)?.FullName;
                }
            }
            catch
            {
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                string p = candidates[i];
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    return Path.GetFullPath(p);
            }
            return string.Empty;
        }

        private static string ResolveSelectionFilePath()
        {
            string cfgDir = null;
            try { cfgDir = Paths.ConfigPath; } catch { }
            if (string.IsNullOrWhiteSpace(cfgDir))
                cfgDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? ".", "BepInEx", "config");
            return Path.Combine(cfgDir, SelectionFileName);
        }

        private void LoadSelectionsFromDiskLocked()
        {
            try
            {
                string path = ResolveSelectionFilePath();
                if (!File.Exists(path)) return;
                string json = File.ReadAllText(path, Encoding.UTF8);
                var parsed = JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
                if (parsed == null) return;
                _activeSelections.Clear();
                foreach (var kv in parsed)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    string tid = kv.Key.Trim();
                    string sk = kv.Value.Trim();
                    if (!sk.Equals("current", StringComparison.OrdinalIgnoreCase) && _detailToc.ContainsKey(tid))
                        _activeSelections[tid] = sk;
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] 读取已启用历史版本配置失败（已忽略）: {ex.Message}");
            }
        }

        private void SaveSelectionsToDiskLocked()
        {
            try
            {
                string path = ResolveSelectionFilePath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                string json = JsonConvert.SerializeObject(_activeSelections, Formatting.Indented);
                File.WriteAllText(tmp, json, Encoding.UTF8);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] 保存已启用历史版本配置失败（已忽略）: {ex.Message}");
            }
        }

        private void NotifySelectionsChangedSafe()
        {
            var handler = SelectionsChanged;
            if (handler == null) return;
            try { handler.Invoke(); }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalCardIndexStore] SelectionsChanged 回调异常: {ex.Message}");
            }
        }

        /// <summary>零堆分配多词交集子串匹配（haystack 已为小写，按空白切分 query 且所有词均须命中）。</summary>
        private static bool MatchesAllQueryTokensZeroAlloc(string haystackLower, string query)
        {
            if (string.IsNullOrEmpty(haystackLower))
                return false;
            int qLen = query.Length;
            int pos = 0;
            while (pos < qLen)
            {
                while (pos < qLen && char.IsWhiteSpace(query[pos]))
                    pos++;
                if (pos >= qLen)
                    break;
                int start = pos;
                while (pos < qLen && !char.IsWhiteSpace(query[pos]))
                    pos++;
                int tokLen = pos - start;
                if (!ContainsSliceIgnoreCaseZeroAlloc(haystackLower, query, start, tokLen))
                    return false;
            }
            return true;
        }

        private static bool ContainsSliceIgnoreCaseZeroAlloc(string haystackLower, string query, int qStart, int qLen)
        {
            int hLen = haystackLower.Length;
            if (qLen <= 0) return true;
            if (qLen > hLen) return false;

            char firstLower = char.ToLowerInvariant(query[qStart]);
            int maxStart = hLen - qLen;
            for (int i = 0; i <= maxStart; i++)
            {
                if (haystackLower[i] != firstLower)
                    continue;
                int j = 1;
                for (; j < qLen; j++)
                {
                    if (haystackLower[i + j] != char.ToLowerInvariant(query[qStart + j]))
                        break;
                }
                if (j == qLen)
                    return true;
            }
            return false;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
        {
            int readTotal = 0;
            while (readTotal < count)
            {
                int n = stream.Read(buffer, offset + readTotal, count - readTotal);
                if (n <= 0)
                    throw new EndOfStreamException("读取 historical_cards.pack 时遇到意外文件尾。");
                readTotal += n;
            }
        }

        private static byte[] DecompressRawDeflateBytes(byte[] compressed)
        {
            using var msIn = new MemoryStream(compressed, writable: false);
            using var ds = new DeflateStream(msIn, CompressionMode.Decompress, leaveOpen: false);
            using var msOut = new MemoryStream(compressed.Length * 3);
            ds.CopyTo(msOut);
            return msOut.ToArray();
        }

        private static string DecompressRawDeflateUtf8(byte[] compressed)
        {
            byte[] raw = DecompressRawDeflateBytes(compressed);
            return Encoding.UTF8.GetString(raw);
        }
    }
}
