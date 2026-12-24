using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarServer.Data;
using BazaarServer.Game;

namespace BazaarServer.Mods;

/// <summary>
/// 服务端已发现 Mod 的综合运行态摘要（供 /api/mods/manifest 与管理接口输出）。
/// </summary>
public sealed record DiscoveredModStatus(
    string Id,
    string Name,
    string Version,
    string Author,
    string Description,
    string Scope,
    bool Enabled,
    bool Loaded,
    bool AffectsGhostPool,
    string PackageHash,
    int CustomCardCount,
    int CustomEventCount,
    int CustomMonsterCount,
    int CustomModeCount,
    int AssetCount,
    IReadOnlyList<ModValidationIssue> Issues,
    int CardPatchCount = 0,
    int CustomMechanicCount = 0,
    int CustomMutatorCount = 0,
    bool IsVisualOnly = false,
    int HeroPortraitCount = 0);

/// <summary>
/// 服务端 Mod 热加载主机：
/// - 自动定位 mods/ 目录与 custom_zh_overlay.json，构建四层 OverlayLocalizationStore；
/// - 驱动 BazaarCore.Mods.ModRegistry 完成拓扑校验、不可变仓库叠加、资产 SHA-256 索引与视觉载体映射；
/// - 支持运行时热重载（POST /api/mods/reload）与单 Mod 启停开关（POST /api/mods/{modId}/toggle），自动持久化启停状态并原子刷新活动 CardPool；
/// - 额外解析已启用 Mod 中的自定义突变词条（如 modes/custom_mutators.json），供规则目录统一暴露。
/// </summary>
public sealed class ServerModHost
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly GameDataRepository _rawBaseRepo;
    private readonly OverlayLocalizationStore _baseOverlayLocalization;
    private readonly GameDataRepository _baseRepoWithOverlay;
    private readonly IReadOnlySet<string> _validVisualWhitelist;
    private readonly ModRegistry _registry;
    private readonly string _dataRoot;
    private readonly string _modsRootDir;
    private volatile Dictionary<string, ModAssetEntry> _hextechIconAssetsBySha256 = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, ModAssetEntry> _discoveredAssetsBySha256 = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _stateFilePath;

    public const int IsolatedCacheCapacity = 32;

    private CardPool? _boundCardPool;
    private MonsterPoolStore? _boundMonsterStore;
    private CommunityModStore? _communityStore;
    private readonly HistoricalCardCatalog _historicalCatalog;
    private readonly HistoricalOverlayRepositoryBuilder _historicalOverlayBuilder;
    private readonly BoundedLruCache<string, RunModContext> _runModContextLru = new(IsolatedCacheCapacity, StringComparer.OrdinalIgnoreCase);
    private readonly BoundedLruCache<string, ModRegistry> _isolatedRegistryLru = new(IsolatedCacheCapacity, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _effectiveModSetHashCache = new(StringComparer.OrdinalIgnoreCase);
    private string _cachedDefaultEffectiveModSetHash = string.Empty;
    private volatile string _allKnownModContentFingerprint = string.Empty;

    /// <summary>当本地已发现 Mod 或社区 Mod 内容指纹发生变化时触发（用于通知 DynamicGameDataOverlayBuilder 刷新缓存）。</summary>
    public event Action? KnownModContentChanged;

    /// <summary>单局或锦标赛房间专用的独立 Mod 运行上下文（不影响服务器全局默认池；P0-18/P0-22/P0-30 契约完整导出）。</summary>
    public sealed record RunModContext(
        string ContextKey,
        GameDataRepository Repository,
        CardPool Pool,
        List<Data.MonsterTemplate> Monsters,
        CardArchetypeIndex ArchetypeIndex,
        IReadOnlyDictionary<string, CustomCardVisualBinding> VisualBindingsByCustomId,
        IReadOnlyList<string> ActiveModIds,
        ModRegistry? IsolatedRegistry = null,
        ModRuntimeContext? RuntimeContext = null,
        string EffectiveModSetHash = "")
    {
        private readonly ConcurrentDictionary<string, CustomCardVisualBinding> _transientBindings = new(StringComparer.OrdinalIgnoreCase);
        private int _visualBindingsRevision;

        public IReadOnlyDictionary<string, MutatorMetadata> CustomMutatorsById =>
            RuntimeContext?.EffectiveCustomMutatorsById ?? FrozenDictionary<string, MutatorMetadata>.Empty;

        public IReadOnlyDictionary<string, CustomModeDefinition> CustomModesById =>
            RuntimeContext?.EffectiveCustomModesById ?? FrozenDictionary<string, CustomModeDefinition>.Empty;

        public IReadOnlyDictionary<string, CustomReplacementSetDefinition> ReplacementSetsById =>
            RuntimeContext?.EffectiveReplacementSetsById ?? FrozenDictionary<string, CustomReplacementSetDefinition>.Empty;

        public int VisualBindingsRevision => Volatile.Read(ref _visualBindingsRevision);

        public bool TryGetGameModeHook(string? modeId, out IGameModeHook? hook)
        {
            if (!string.IsNullOrWhiteSpace(modeId) && RuntimeContext?.ModeHooks != null
                && RuntimeContext.ModeHooks.TryGetValue(modeId.Trim(), out var found))
            {
                hook = found;
                return true;
            }
            hook = null;
            return false;
        }

        public CustomMutatorRuleSummary ResolveMutatorRuleSummary(CustomRunRuleSet? rules)
            => MutatorCatalog.ResolveRuleSummary(rules?.MutatorIds, CustomMutatorsById);

        /// <summary>P0-19：供战中变形自定义卡回写临时视觉绑定并递增修订版本号。</summary>
        public void RegisterTransientVisualBinding(CustomCardVisualBinding binding)
        {
            if (binding == null || string.IsNullOrWhiteSpace(binding.CustomTemplateId)) return;
            _transientBindings[binding.CustomTemplateId.Trim()] = binding;
            Interlocked.Increment(ref _visualBindingsRevision);
        }

        public bool TryResolveVisualBinding(string? customId, out CustomCardVisualBinding? binding, string? instanceId = null)
        {
            if (!string.IsNullOrWhiteSpace(customId))
            {
                string key = customId.Trim();
                if (_transientBindings.TryGetValue(key, out var tb)
                    || VisualBindingsByCustomId.TryGetValue(key, out tb))
                {
                    binding = string.IsNullOrWhiteSpace(instanceId) ? tb : tb.BindToInstance(instanceId);
                    return true;
                }
            }
            binding = null;
            return false;
        }

        public IReadOnlyDictionary<string, CustomCardVisualBinding> GetMergedVisualCatalog()
        {
            if (_transientBindings.IsEmpty)
                return VisualBindingsByCustomId;
            var merged = new Dictionary<string, CustomCardVisualBinding>(VisualBindingsByCustomId, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in _transientBindings)
                merged[k] = v;
            return merged;
        }
    }

    private Dictionary<string, bool> _enabledOverrides = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyList<ModPackage> _discoveredPackages = Array.Empty<ModPackage>();
    private volatile IReadOnlyList<ModValidationIssue> _lastScanIssues = Array.Empty<ModValidationIssue>();
    private volatile IReadOnlyList<MutatorMetadata> _modCustomMutators = Array.Empty<MutatorMetadata>();

    public ServerModHost(
        GameDataRepository rawBaseRepo,
        string dataRoot,
        string stateDir,
        IReadOnlySet<string>? validVisualWhitelist = null,
        string? modsRootOverride = null,
        string? zhOverlayPathOverride = null,
        HistoricalCardCatalog? historicalCatalogOverride = null)
    {
        ArgumentNullException.ThrowIfNull(rawBaseRepo);
        _rawBaseRepo = rawBaseRepo;

        string? overlayPath = ResolveOverlayFilePath(dataRoot, zhOverlayPathOverride);
        _baseOverlayLocalization = new OverlayLocalizationStore(rawBaseRepo.Localization, overlayPath);
        _baseRepoWithOverlay = rawBaseRepo.CreateWithOverlay(localizationOverride: _baseOverlayLocalization);

        _validVisualWhitelist = validVisualWhitelist
            ?? new HashSet<string>(rawBaseRepo.CardsById.Keys, StringComparer.OrdinalIgnoreCase);
        // 仅主服务器全局注册表发布至静态 ModRuntimeHooks；按房隔离/校验沙盒一律使用 ModRegistry.CreateIsolated
        _registry = new ModRegistry(_baseRepoWithOverlay, _validVisualWhitelist, publishGlobalRuntimeHooks: true);

        _dataRoot = dataRoot;
        _modsRootDir = ResolveModsDirectory(dataRoot, modsRootOverride);
        _stateFilePath = Path.Combine(stateDir, "mods_state.json");
        _historicalCatalog = historicalCatalogOverride ?? HistoricalCardCatalog.LoadDefault(dataRoot);
        _historicalOverlayBuilder = new HistoricalOverlayRepositoryBuilder(_baseRepoWithOverlay, _historicalCatalog, IsolatedCacheCapacity);

        LoadHextechIconAssets();
        LoadEnabledStateFromDisk();
        Reload();
    }

    public string ModsRootDirectory => _modsRootDir;
    public string? OverlayFilePath => _baseOverlayLocalization.OverlayFilePath;
    public GameDataRepository BaseRepository => _baseRepoWithOverlay;
    public GameDataRepository ActiveRepository => _registry.ActiveRepository;
    public OverlayLocalizationStore ActiveLocalization => _registry.ActiveLocalization;
    public ModRegistry Registry => _registry;
    public ModLoadReport LastReport => _registry.LastReport;
    public string ModSetHash => _registry.ComputeModSetHash();
    public bool ForcesGhostPoolIsolation => _registry.ForcesGhostPoolIsolation;
    public IReadOnlyDictionary<string, CustomCardVisualBinding> VisualBindingsByCustomId => _registry.VisualBindingsByCustomId;
    public IReadOnlyList<MutatorMetadata> ModCustomMutators => _modCustomMutators;
    public IReadOnlySet<string> ValidVisualWhitelist => _validVisualWhitelist;
    public IReadOnlyList<ModPackage> DiscoveredPackages => _discoveredPackages;
    public int EnabledModCount => _registry.LoadedPackages.Count;
    public CommunityModStore? CommunityStore => _communityStore;
    /// <summary>1.0.0+ 历史版本卡库目录（只读内存查询与虚拟 ModPackage 构造；严禁注入动态 GameData.db.zip）。</summary>
    public HistoricalCardCatalog HistoricalCatalog => _historicalCatalog;
    /// <summary>32 槽有界 LRU 浅克隆历史叠加仓库构建器（仅克隆被覆写 K 张卡，未改 3,400+ 原版模板零拷贝共享）。</summary>
    public HistoricalOverlayRepositoryBuilder HistoricalOverlayBuilder => _historicalOverlayBuilder;
    /// <summary>覆盖全部已发现本地 Mod + 社区 Mod + 93 枚海克斯的稳定内容指纹（供 DynamicGameDataOverlayBuilder 缓存键使用）。</summary>
    public string AllKnownModContentFingerprint => _allKnownModContentFingerprint;

    /// <summary>返回全部已发现本地 Mod 与社区 Mod 的去重确定性快照（本地优先，按 LoadOrder / Id 升序）。</summary>
    public IReadOnlyList<ModPackage> GetAllKnownPackagesSnapshot()
    {
        ModPackage[] localSnap;
        CommunityModStore? community;
        lock (_gate)
        {
            localSnap = _discoveredPackages.ToArray();
            community = _communityStore;
        }

        var merged = new Dictionary<string, ModPackage>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < localSnap.Length; i++)
        {
            var pkg = localSnap[i];
            if (pkg?.Manifest != null && !string.IsNullOrWhiteSpace(pkg.Manifest.Id))
                merged[pkg.Manifest.Id.Trim()] = pkg;
        }

        if (community != null)
        {
            var communityPkgs = community.GetAllPackagesSnapshot();
            for (int i = 0; i < communityPkgs.Count; i++)
            {
                var pkg = communityPkgs[i];
                if (pkg?.Manifest != null && !string.IsNullOrWhiteSpace(pkg.Manifest.Id))
                    merged.TryAdd(pkg.Manifest.Id.Trim(), pkg);
            }
        }

        return merged.Values
            .OrderBy(p => p.Manifest.LoadOrder)
            .ThenBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>绑定社区 Mod 仓库，使按房间加载、实例绑定与 PNG 资产下载自动涵盖社区上传的 Mod。</summary>
    public void AttachCommunityStore(CommunityModStore communityStore)
    {
        lock (_gate)
        {
            _communityStore = communityStore;
            _runModContextLru.InvalidateAll();
            _isolatedRegistryLru.InvalidateAll();
            _historicalOverlayBuilder.Invalidate();
            _effectiveModSetHashCache.Clear();
            RefreshAllKnownModContentFingerprintLocked();
        }
        KnownModContentChanged?.Invoke();
    }

    /// <summary>清空按房/按局隔离 Mod 上下文缓存（在全局重载或社区 Mod 变动时调用）。</summary>
    public void InvalidateRunModContextCache()
    {
        lock (_gate)
        {
            _runModContextLru.InvalidateAll();
            _isolatedRegistryLru.InvalidateAll();
            _historicalOverlayBuilder.Invalidate();
            _effectiveModSetHashCache.Clear();
            RefreshAllKnownModContentFingerprintLocked();
        }
        KnownModContentChanged?.Invoke();
    }

    private void RefreshAllKnownModContentFingerprintLocked()
    {
        var sb = new StringBuilder(256);
        sb.Append("allmods:v1|hextech:").Append(HextechAugmentCatalog.All.Count).Append("|local:");
        foreach (var pkg in _discoveredPackages.OrderBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(pkg.Manifest.Id.Trim().ToLowerInvariant())
              .Append('@').Append(pkg.Manifest.Version.Trim())
              .Append('#').Append(pkg.PackageHash ?? string.Empty)
              .Append(';');
        }
        sb.Append("|community:").Append(_communityStore?.CommunityContentFingerprint ?? "none");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        _allKnownModContentFingerprint = Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>绑定运行期活动卡池与不可变野怪池快照存储，每次 Mod 热重载/启停后原子切换快照。</summary>
    public void BindPools(CardPool cardPool, MonsterPoolStore? monsterStore)
    {
        lock (_gate)
        {
            _boundCardPool = cardPool;
            _boundMonsterStore = monsterStore;
            SyncBoundPoolsLocked();
        }
    }

    /// <summary>向后兼容重载：内部包装为不可变 <see cref="MonsterPoolStore"/>，绝不再对调用方传入的 List 执行就地 Clear/AddRange。</summary>
    public void BindPools(CardPool cardPool, List<Data.MonsterTemplate>? monsters = null)
    {
        lock (_gate)
        {
            _boundCardPool = cardPool;
            _boundMonsterStore = monsters != null ? new MonsterPoolStore(monsters) : null;
            SyncBoundPoolsLocked();
        }
    }

    /// <summary>热重载 mods/ 目录与外挂中文词典 custom_zh_overlay.json，返回完整诊断报告。</summary>
    public ModLoadReport Reload()
    {
        ModLoadReport report;
        lock (_gate)
        {
            // 1. 先热刷新磁盘上的 custom_zh_overlay.json
            _baseOverlayLocalization.ReloadOverlay();

            // 2. 扫描 mods/ 目录发现全部 Mod 包（含当前禁用的），并兼容清洗旧已存 Mod 的 {ability.X}/{aura.X} 文案占位符
            var (scanned, scanIssues) = Directory.Exists(_modsRootDir)
                ? ModLoader.ScanDirectory(_modsRootDir)
                : (new List<ModPackage>(), new List<ModValidationIssue>());

            for (int i = 0; i < scanned.Count; i++)
                scanned[i].NormalizeAllCardTooltipPlaceholders();

            _discoveredPackages = scanned.ToArray();
            _lastScanIssues = scanIssues.ToArray();

            // 同步索引全部本地已发现 Mod 包资产（含 enabledByDefault=false、仅通过单局 selectedModIds 勾选的视觉皮肤 Mod）
            var discoveredAssets = new Dictionary<string, ModAssetEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkg in scanned)
            {
                if (pkg.AssetsByLogicalPath == null || pkg.AssetsByLogicalPath.Count == 0)
                    continue;
                foreach (var asset in pkg.AssetsByLogicalPath.Values)
                {
                    if (asset == null || string.IsNullOrWhiteSpace(asset.Sha256))
                        continue;
                    discoveredAssets.TryAdd(asset.Sha256.Trim(), asset);
                }
            }
            _discoveredAssetsBySha256 = discoveredAssets;

            // 3. 过滤出启用的 Mod 包交给 ModRegistry 拓扑校验并原子叠加
            var enabledPackages = new List<ModPackage>(scanned.Count);
            foreach (var pkg in scanned)
            {
                if (IsPackageEnabledLocked(pkg))
                    enabledPackages.Add(pkg);
            }

            report = _registry.LoadPackages(
                enabledPackages,
                sourceLabel: _modsRootDir,
                baseRepositoryOverride: _baseRepoWithOverlay,
                validVisualWhitelistOverride: _validVisualWhitelist,
                keepPreviousOnError: false);

            // 将扫描阶段告警合并进报告（防止禁用/损坏包静默消失）
            foreach (var issue in scanIssues)
            {
                if (!report.Issues.Contains(issue))
                    report.Issues.Add(issue);
            }

            // 4. 解析已加载 Mod 中的扩展自定义突变词条（如 modes/custom_mutators.json）
            _modCustomMutators = ExtractModCustomMutators(_registry.LoadedPackages);

            // 5. 同步刷新运行期 CardPool 与野怪池，并清空按房隔离缓存、有效 Mod 哈希缓存与动态库指纹
            _runModContextLru.InvalidateAll();
            _isolatedRegistryLru.InvalidateAll();
            _historicalOverlayBuilder.Invalidate();
            _effectiveModSetHashCache.Clear();
            Volatile.Write(ref _cachedDefaultEffectiveModSetHash, ComputeEffectiveModSetHashFromPackages(_registry.LoadedPackages));
            RefreshAllKnownModContentFingerprintLocked();
            SyncBoundPoolsLocked();

            Console.WriteLine(
                $"[ServerModHost] Mod 热加载完成: modsDir={_modsRootDir}, 发现={scanned.Count}, " +
                $"已启用加载={_registry.LoadedPackages.Count}, 自定义卡={report.TotalCustomCards}, " +
                $"自定义事件={report.TotalCustomEvents}, 资产={report.TotalAssets}, " +
                $"自定义词条={_modCustomMutators.Count}, modSetHash={report.ModSetHash[..Math.Min(12, report.ModSetHash.Length)]}");
        }

        KnownModContentChanged?.Invoke();
        return report;
    }

    /// <summary>运行时开启或关闭指定 Mod（enabled 为 null 时翻转当前状态），立即原子重载并持久化。</summary>
    public (bool Found, bool Enabled, ModLoadReport Report) ToggleMod(string modId, bool? enabled = null)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return (false, false, LastReport);

        lock (_gate)
        {
            var pkg = _discoveredPackages.FirstOrDefault(p =>
                string.Equals(p.Manifest.Id, modId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (pkg == null)
                return (false, false, LastReport);

            bool current = IsPackageEnabledLocked(pkg);
            bool next = enabled ?? !current;
            _enabledOverrides[pkg.Manifest.Id] = next;
            SaveEnabledStateToDiskLocked();

            var report = Reload();
            return (true, next, report);
        }
    }

    /// <summary>设置指定 Mod 启用状态并立刻执行磁盘重载（适用于工坊刚落盘的新 Mod 发布或安全删除后的状态清理）。</summary>
    public ModLoadReport SetModEnabledAndReload(string modId, bool enabled)
    {
        lock (_gate)
        {
            string clean = (modId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(clean))
            {
                _enabledOverrides[clean] = enabled;
                SaveEnabledStateToDiskLocked();
            }
            return Reload();
        }
    }

    /// <summary>移除指定 Mod 的启停覆写记录并执行热重载（删除草稿 Mod 时调用）。</summary>
    public ModLoadReport RemoveModStateAndReload(string modId)
    {
        lock (_gate)
        {
            string clean = (modId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(clean))
            {
                _enabledOverrides.Remove(clean);
                SaveEnabledStateToDiskLocked();
            }
            return Reload();
        }
    }

    /// <summary>获取全部已发现 Mod 的综合状态列表（含启用状态与告警）。</summary>
    public IReadOnlyList<DiscoveredModStatus> GetAllModStatuses()
    {
        lock (_gate)
        {
            var loadedSet = new HashSet<string>(
                _registry.LoadedPackages.Select(p => p.Manifest.Id),
                StringComparer.OrdinalIgnoreCase);
            var reportIssues = _registry.LastReport.Issues;

            var list = new List<DiscoveredModStatus>(_discoveredPackages.Count);
            foreach (var pkg in _discoveredPackages.OrderBy(p => p.Manifest.LoadOrder).ThenBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase))
            {
                string id = pkg.Manifest.Id;
                bool enabled = IsPackageEnabledLocked(pkg);
                bool loaded = loadedSet.Contains(id);
                var modIssues = reportIssues
                    .Where(i => string.Equals(i.ModId, id, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                list.Add(new DiscoveredModStatus(
                    Id: id,
                    Name: string.IsNullOrWhiteSpace(pkg.Manifest.Name) ? id : pkg.Manifest.Name,
                    Version: pkg.Manifest.Version,
                    Author: pkg.Manifest.Author,
                    Description: pkg.Manifest.Description,
                    Scope: pkg.Manifest.Scope,
                    Enabled: enabled,
                    Loaded: loaded,
                    AffectsGhostPool: pkg.Manifest.AffectsGhostPool,
                    PackageHash: pkg.PackageHash,
                    CustomCardCount: pkg.Cards.Count,
                    CustomEventCount: pkg.Events.Count,
                    CustomMonsterCount: pkg.Monsters.Count,
                    CustomModeCount: pkg.Modes.Count,
                    AssetCount: pkg.AssetsByLogicalPath.Count,
                    Issues: modIssues,
                    CardPatchCount: pkg.Patches.Count,
                    CustomMechanicCount: pkg.Mechanics.Count,
                    CustomMutatorCount: pkg.CustomMutators.Count,
                    IsVisualOnly: pkg.IsVisualOnly,
                    HeroPortraitCount: pkg.HeroPortraits.Count));
            }
            return list;
        }
    }

    public ModPackage? FindDiscoveredPackage(string? modId)
    {
        if (string.IsNullOrWhiteSpace(modId)) return null;
        string clean = modId.Trim();
        return _discoveredPackages.FirstOrDefault(p =>
            string.Equals(p.Manifest.Id, clean, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsModEnabled(string modId)
    {
        lock (_gate)
        {
            var pkg = FindDiscoveredPackage(modId);
            return pkg != null && IsPackageEnabledLocked(pkg);
        }
    }

    /// <summary>
    /// 按单局或锦标赛房间内容选择（Mod 列表 + 历史版本卡覆写）解析独立运行上下文（Layer 1 单点收口）：
    /// 递归展开所有选中 Mod 的依赖闭包（兼容全局已启用 + 社区仓库 + 本地目录），
    /// 并叠加内存中组装的轻量虚拟历史包（sys_historical_overlay，位于原版基线之上、普通玩法 Mod 之下），
    /// 统一交由 32 槽有界 LRU 缓存的隔离 <see cref="ModRegistry"/> 导出合并仓库、视觉绑定、词典、自定义词条/模式与运行时钩子，绝不污染全局。
    /// </summary>
    public RunModContext ResolveRunModContext(
        RunContentSelection? selection,
        CardPool defaultPool,
        List<Data.MonsterTemplate> defaultMonsters,
        CardArchetypeIndex defaultArchetypeIndex)
    {
        var effSelection = selection ?? RunContentSelection.Empty;
        lock (_gate)
        {
            var isoRegistry = ResolveEffectiveRegistryLocked(effSelection, out string cacheKey, out bool isDefaultGlobal);
            string effHash = ComputeEffectiveModSetHashFromRegistryLocked(effSelection, isoRegistry);

            if (isDefaultGlobal)
            {
                return new RunModContext(
                    ContextKey: "default",
                    Repository: ActiveRepository,
                    Pool: defaultPool,
                    Monsters: _boundMonsterStore?.SnapshotList() ?? defaultMonsters,
                    ArchetypeIndex: defaultArchetypeIndex,
                    VisualBindingsByCustomId: VisualBindingsByCustomId,
                    ActiveModIds: _registry.LoadedPackages.Select(p => p.Manifest.Id).ToList(),
                    IsolatedRegistry: null,
                    RuntimeContext: _registry.RuntimeContext,
                    EffectiveModSetHash: effHash);
            }

            if (_runModContextLru.TryGet(cacheKey, out var cached))
                return cached;

            var isoRepo = isoRegistry.ActiveRepository;
            var isoPool = defaultPool.CreateIsolatedOverlay(isoRepo, isoRegistry.VisualBindingsByCustomId);
            var isoMonsters = MonsterPool.FromRepository(isoRepo);
            var isoArchetypes = CardArchetypeIndex.Build(isoPool, isoRepo);

            var ctx = new RunModContext(
                ContextKey: cacheKey,
                Repository: isoRepo,
                Pool: isoPool,
                Monsters: isoMonsters,
                ArchetypeIndex: isoArchetypes,
                VisualBindingsByCustomId: isoRegistry.VisualBindingsByCustomId,
                ActiveModIds: isoRegistry.LoadedPackages.Select(p => p.Manifest.Id).ToList(),
                IsolatedRegistry: isoRegistry,
                RuntimeContext: isoRegistry.RuntimeContext,
                EffectiveModSetHash: effHash);

            _runModContextLru.Set(cacheKey, ctx);
            return ctx;
        }
    }

    /// <summary>向后兼容转发重载（旧单测与纯 Mod ID 场景）；服务端业务代码应统一使用 <see cref="RunContentSelection.FromRules"/>。</summary>
    public RunModContext ResolveRunModContext(
        IReadOnlyList<string>? selectedModIds,
        CardPool defaultPool,
        List<Data.MonsterTemplate> defaultMonsters,
        CardArchetypeIndex defaultArchetypeIndex)
        => ResolveRunModContext(RunContentSelection.FromModIds(selectedModIds), defaultPool, defaultMonsters, defaultArchetypeIndex);

    /// <summary>
    /// 双作用域同构解析有效 ModRegistry（全局已启用 + 递归展开 selectedModIds 依赖闭包 + 虚拟历史覆写包，32 槽有界 LRU 缓存）。
    /// </summary>
    public ModRegistry ResolveEffectiveRegistryForMods(RunContentSelection? selection)
    {
        lock (_gate)
        {
            return ResolveEffectiveRegistryLocked(selection ?? RunContentSelection.Empty, out _, out _);
        }
    }

    /// <summary>向后兼容转发重载（纯 Mod ID 列表）。</summary>
    public ModRegistry ResolveEffectiveRegistryForMods(IReadOnlyList<string>? selectedModIds)
        => ResolveEffectiveRegistryForMods(RunContentSelection.FromModIds(selectedModIds));

    /// <summary>
    /// 供观战端点与 /api/mods/active-bindings 使用的轻量只读 Mod/历史视图解析（零重建 CardPool/MonsterPool 开销，
    /// 优先复用已缓存 <see cref="RunModContext"/> 的瞬态绑定与修订版本号，EffectiveModSetHash 同步并入历史版本指纹）。
    /// </summary>
    public (ModRegistry Registry, GameDataRepository Repository, RunModContext? CachedContext, int TransientRevision, string EffectiveModSetHash) ResolveReadOnlyModView(
        RunContentSelection? selection)
    {
        var effSelection = selection ?? RunContentSelection.Empty;
        lock (_gate)
        {
            var isoRegistry = ResolveEffectiveRegistryLocked(effSelection, out string cacheKey, out bool isDefaultGlobal);
            string effHash = ComputeEffectiveModSetHashFromRegistryLocked(effSelection, isoRegistry);
            RunModContext? cachedCtx = null;
            if (!isDefaultGlobal)
                _runModContextLru.TryGet(cacheKey, out cachedCtx);
            int transientRev = cachedCtx?.VisualBindingsRevision ?? 0;
            var repo = isDefaultGlobal ? ActiveRepository : isoRegistry.ActiveRepository;
            return (isoRegistry, repo, cachedCtx, transientRev, effHash);
        }
    }

    /// <summary>向后兼容转发重载（纯 Mod ID 列表）。</summary>
    public (ModRegistry Registry, GameDataRepository Repository, RunModContext? CachedContext, int TransientRevision, string EffectiveModSetHash) ResolveReadOnlyModView(
        IReadOnlyList<string>? selectedModIds)
        => ResolveReadOnlyModView(RunContentSelection.FromModIds(selectedModIds));

    private ModRegistry ResolveEffectiveRegistryLocked(
        RunContentSelection selection,
        out string cacheKey,
        out bool isDefaultGlobal)
    {
        var selectedModIds = selection.SelectedModIds;
        bool hasHistorical = selection.HasHistoricalOverrides;
        ModPackage? histPkg = null;
        if (hasHistorical)
        {
            histPkg = _historicalCatalog.BuildVirtualModPackage(selection.HistoricalCardOverrides, _baseRepoWithOverlay);
            if (histPkg != null && histPkg.VisualBindingsByCustomId.Count == 0 && histPkg.Patches.Count > 0)
            {
                ModLoader.BuildVisualBindings(histPkg);
            }
        }

        if ((selectedModIds == null || selectedModIds.Count == 0) && histPkg == null)
        {
            cacheKey = "default";
            isDefaultGlobal = true;
            return _registry;
        }

        var closure = ResolveDependencyClosurePackagesLocked(selectedModIds);
        var globalIds = new HashSet<string>(_registry.LoadedPackages.Select(p => p.Manifest.Id), StringComparer.OrdinalIgnoreCase);
        bool hasAnyExtra = closure.Any(p => !globalIds.Contains(p.Manifest.Id));
        if (!hasAnyExtra && histPkg == null)
        {
            cacheKey = "default";
            isDefaultGlobal = true;
            return _registry;
        }

        isDefaultGlobal = false;
        string modClosureKey = string.Join(",",
            closure.OrderBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
                   .Select(p => $"{p.Manifest.Id}:{p.PackageHash}"));
        string histKeyPart = histPkg != null
            ? ("|hist:" + selection.HistoricalFingerprint)
            : string.Empty;
        cacheKey = ModSetHash + "|" + modClosureKey + histKeyPart;

        if (_isolatedRegistryLru.TryGet(cacheKey, out var cachedIso))
            return cachedIso;

        List<ModPackage> effectivePackages;
        if (histPkg != null)
        {
            effectivePackages = new List<ModPackage>(closure.Count + 1) { histPkg };
            for (int i = 0; i < closure.Count; i++)
            {
                var pkg = closure[i];
                if (!string.Equals(pkg.Manifest.Id, HistoricalCardCatalog.SyntheticModId, StringComparison.OrdinalIgnoreCase))
                    effectivePackages.Add(pkg);
            }
        }
        else
        {
            effectivePackages = closure;
        }

        for (int i = 0; i < effectivePackages.Count; i++)
        {
            var pkg = effectivePackages[i];
            if (pkg != null && !string.Equals(pkg.Manifest?.Id, HistoricalCardCatalog.SyntheticModId, StringComparison.OrdinalIgnoreCase))
                pkg.NormalizeAllCardTooltipPlaceholders();
        }

        // P0-17/P0-18：房间隔离注册表严禁触碰全局静态 ModRuntimeHooks，统一从隔离注册表导出绑定/词典/机制
        var isoRegistry = ModRegistry.CreateIsolated(_baseRepoWithOverlay, _validVisualWhitelist);
        isoRegistry.LoadPackages(
            effectivePackages,
            sourceLabel: histPkg != null ? "run-isolated-with-history" : "room-isolated",
            baseRepositoryOverride: _baseRepoWithOverlay,
            validVisualWhitelistOverride: _validVisualWhitelist,
            keepPreviousOnError: false);

        _isolatedRegistryLru.Set(cacheKey, isoRegistry);
        return isoRegistry;
    }

    private List<ModPackage> ResolveDependencyClosurePackagesLocked(IReadOnlyCollection<string>? selectedModIds)
    {
        var ordered = new List<ModPackage>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ModPackage? ResolveSingle(string id)
            => _communityStore?.ResolvePackage(id)
               ?? FindDiscoveredPackage(id)
               ?? _registry.LoadedPackages.FirstOrDefault(p => string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

        void Dfs(ModPackage pkg)
        {
            string pid = pkg.Manifest.Id.Trim();
            if (visited.Contains(pid) || !visiting.Add(pid)) return;
            if (pkg.Manifest.Dependencies is { Count: > 0 })
            {
                foreach (var depRaw in pkg.Manifest.Dependencies)
                {
                    if (string.IsNullOrWhiteSpace(depRaw)) continue;
                    var depPkg = ResolveSingle(depRaw.Trim());
                    if (depPkg != null) Dfs(depPkg);
                }
            }
            visiting.Remove(pid);
            if (visited.Add(pid))
                ordered.Add(pkg);
        }

        // 先载入全局已启用基线
        foreach (var gp in _registry.LoadedPackages)
            Dfs(gp);

        // 再递归展开本局/本房额外选中的 Mod 及其全部传递依赖
        if (selectedModIds != null)
        {
            foreach (var raw in selectedModIds)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var pkg = ResolveSingle(raw.Trim());
                if (pkg != null) Dfs(pkg);
            }
        }

        return ordered;
    }

    /// <summary>在 run.SyncRoot 锁保护下拷贝不可变内容选择快照（防御性拷贝 SelectedModIds 与历史覆写字典），供跨线程只读查询使用。</summary>
    internal static RunContentSelection CaptureContentSelectionSnapshot(RunState? run)
    {
        if (run == null) return RunContentSelection.Empty;
        lock (run.SyncRoot)
        {
            return CaptureContentSelectionSnapshotLocked(run);
        }
    }

    internal static RunContentSelection CaptureContentSelectionSnapshotLocked(RunState? run)
    {
        var rules = run?.CustomRules;
        if (rules == null) return RunContentSelection.Empty;
        string[]? mods = rules.SelectedModIds is { Count: > 0 }
            ? rules.SelectedModIds.ToArray()
            : null;
        var overrides = RunContentSelection.NormalizeOverrides(rules.HistoricalCardOverrides);
        string? presetId = overrides != null && !string.IsNullOrWhiteSpace(rules.HistoricalPresetId)
            ? rules.HistoricalPresetId.Trim()
            : null;
        if (mods == null && overrides == null && presetId == null)
            return RunContentSelection.Empty;
        return new RunContentSelection(mods, overrides, presetId);
    }

    /// <summary>
    /// P0-18：统一从目标对局的有效隔离 ModRegistry（含递归依赖、历史版本卡覆写与两阶段 Patch 合并）收集实例级视觉绑定，
    /// 并对每一条绑定（含社区 Mod、历史覆写与全局 Mod）一律调用 BindToInstance(instanceId)！
    /// 锁序纪律：先于 run.SyncRoot 外解析 effRegistry（仅占用 ServerModHost._gate），再单独持 run.SyncRoot 遍历 run 集合，杜绝嵌套锁死锁与并发 Collection was modified。
    /// </summary>
    public Dictionary<string, CustomCardVisualBinding> CollectActiveVisualBindings(RunState? run)
    {
        if (run == null) return new Dictionary<string, CustomCardVisualBinding>(StringComparer.Ordinal);
        var selection = CaptureContentSelectionSnapshot(run);
        var effRegistry = ResolveEffectiveRegistryForMods(selection);
        lock (run.SyncRoot)
        {
            return CollectActiveVisualBindingsLocked(run, effRegistry);
        }
    }

    /// <summary>在调用方已持有 <see cref="RunState.SyncRoot"/> 时收集当前对局实例级视觉绑定（内部绝不获取 <see cref="_gate"/>）。</summary>
    internal Dictionary<string, CustomCardVisualBinding> CollectActiveVisualBindingsLocked(
        RunState run,
        ModRegistry effRegistry)
    {
        var result = new Dictionary<string, CustomCardVisualBinding>(StringComparer.Ordinal);
        void TryAddInstanceBinding(string? instanceId, string? customId)
        {
            if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(customId))
                return;
            if (HextechAugmentCatalog.TryResolveVisualBinding(customId, out var hexBinding, instanceId) && hexBinding != null)
            {
                result[instanceId] = hexBinding;
                return;
            }
            if (customId.StartsWith("hist:", StringComparison.OrdinalIgnoreCase))
            {
                int atIdx = customId.IndexOf('@', 5);
                if (atIdx > 5 && atIdx + 1 < customId.Length)
                {
                    string histTid = customId[5..atIdx].Trim();
                    string histState = customId[(atIdx + 1)..].Trim();
                    var singleMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [histTid] = histState };
                    var singlePkg = _historicalCatalog.BuildVirtualModPackage(singleMap, _baseRepoWithOverlay);
                    if (singlePkg != null)
                    {
                        if (singlePkg.VisualBindingsByCustomId.Count == 0 && singlePkg.Patches.Count > 0)
                            ModLoader.BuildVisualBindings(singlePkg);
                        if (singlePkg.VisualBindingsByCustomId.TryGetValue(histTid, out var histBinding) && histBinding != null)
                        {
                            result[instanceId] = histBinding.BindToInstance(instanceId);
                            return;
                        }
                    }
                }
            }
            if (effRegistry.TryResolveVisualBinding(customId, out var binding, instanceId) && binding != null)
            {
                result[instanceId] = binding;
            }
        }

        foreach (var entry in run.Cards.Values)
        {
            // 对 Patch 原版卡（CustomCardId 为空但 TemplateId 被 Patch）同样支持解析视觉绑定
            string lookupId = !string.IsNullOrWhiteSpace(entry.CustomCardId)
                ? entry.CustomCardId!
                : entry.TemplateId.ToString();
            TryAddInstanceBinding(entry.InstanceId, lookupId);

            // Part A 镜渊倒转仪：仅对当前 IsDirectionReversed==true 的物品实例生成实例级方向文本互换 + FlipArtHorizontal=true
            // 严禁污染全局模板词典，确保背包与后续新购同名卡完全不受影响
            if (entry.CoreCard?.IsDirectionReversed == true)
            {
                result[entry.InstanceId] = BuildDirectionReversedBinding(
                    entry,
                    result.TryGetValue(entry.InstanceId, out var existingBinding) ? existingBinding : null);
            }

            // V4 禁忌卡牌灵魂缝合：仅对携带 GraftedData 的卡牌实例生成实例级紫金缝合标题与双段中文词条，零污染全局词典
            var grafted = entry.CoreCard?.GraftedData ?? entry.GraftedData;
            if (grafted != null)
            {
                result[entry.InstanceId] = BuildGraftedCardBinding(
                    entry,
                    grafted,
                    effRegistry.ActiveRepository,
                    result.TryGetValue(entry.InstanceId, out var existingGraftBase) ? existingGraftBase : null);
            }

            // V4 奇境动态预览步骤（三标签盲抽 / 三选一换位预览 / 摇号机动态费用 / 灵魂缝合成品预览）实例级文案覆写
            if (run.DynamicStepTextOverrides.TryGetValue(entry.InstanceId, out var dynStep) && dynStep != null)
            {
                result[entry.InstanceId] = ApplyDynamicStepTextOverride(
                    entry,
                    dynStep,
                    result.TryGetValue(entry.InstanceId, out var existingStepBase) ? existingStepBase : null);
            }
        }

        if (run.ActiveCombatOpponentCustomCardIds.Count > 0)
        {
            foreach (var (oppInstId, oppCustomId) in run.ActiveCombatOpponentCustomCardIds)
            {
                if (!result.ContainsKey(oppInstId))
                    TryAddInstanceBinding(oppInstId, oppCustomId);
            }
        }

        // V4 敌方缝合怪 Boss（如失控缝合体 #09）：为对手缝合实例同样生成实例级双段中文词条覆写
        if (run.ActiveCombatOpponentGraftedData.Count > 0)
        {
            foreach (var (oppInstId, oppGrafted) in run.ActiveCombatOpponentGraftedData)
            {
                if (string.IsNullOrWhiteSpace(oppInstId) || oppGrafted == null) continue;
                result[oppInstId] = BuildOpponentGraftedCardBinding(
                    oppInstId,
                    oppGrafted,
                    effRegistry.ActiveRepository,
                    result.TryGetValue(oppInstId, out var existingOppBinding) ? existingOppBinding : null);
            }
        }

        return result;
    }

    private static readonly Regex GraftAttrPlaceholderRegex = new(@"\{attr\.([A-Za-z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly HashSet<string> GraftDurationAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CooldownMax", "HasteAmount", "SlowAmount", "FreezeAmount", "ChargeAmount"
    };

    private CustomCardVisualBinding BuildGraftedCardBinding(
        RunState.CardEntry entry,
        GraftedCardData grafted,
        GameDataRepository effRepo,
        CustomCardVisualBinding? existing)
    {
        var tpl = entry.CoreCard?.Template ?? effRepo.GetCard(RunState.ResolveCoreTemplateId(entry));
        var b = existing != null
            ? existing.BindToInstance(entry.InstanceId)
            : new CustomCardVisualBinding
            {
                InstanceId = entry.InstanceId,
                CustomTemplateId = !string.IsNullOrWhiteSpace(entry.CustomCardId) ? entry.CustomCardId! : $"graft:{entry.InstanceId}",
                ModId = "wonderland-expeditions",
                StandaloneTemplateId = string.Empty,
                BaseVisualTemplateId = string.Empty,
                CardType = tpl?.Type ?? entry.Type.ToString(),
                Size = entry.Size.ToString(),
                VisualTarget = CustomCardVisualBinding.ResolveDefaultVisualTarget(tpl?.Type ?? entry.Type.ToString()),
                IsPatchOverride = true,
                IsCustomBorrowShell = false,
            };
        // 严格实例级隔离：绝不通过原版 TemplateId 污染场上/背包中的同模板未缝合副本
        b.InstanceId = entry.InstanceId;
        b.InstanceOnly = true;
        if (existing == null)
        {
            b.StandaloneTemplateId = string.Empty;
            b.BaseVisualTemplateId = string.Empty;
        }

        string hostTitleEn = !string.IsNullOrWhiteSpace(b.TitleEn)
            ? b.TitleEn!
            : (tpl?.Localization?.Title?.Text ?? tpl?.InternalName ?? b.CustomTemplateId);
        string hostTitleZh = !string.IsNullOrWhiteSpace(b.TitleZh)
            ? b.TitleZh
            : ResolveLocalizedTextOrFallback(tpl?.Localization?.Title?.Key, hostTitleEn);

        var donorTpl = !string.IsNullOrWhiteSpace(grafted.DonorTemplateId)
            ? effRepo.GetCard(grafted.DonorTemplateId)
            : null;
        string donorTitleEn = !string.IsNullOrWhiteSpace(grafted.DonorTitleEn)
            ? grafted.DonorTitleEn!
            : (donorTpl?.Localization?.Title?.Text ?? donorTpl?.InternalName ?? grafted.DonorTemplateId);
        string donorTitleZh = !string.IsNullOrWhiteSpace(grafted.DonorTitleZh)
            ? grafted.DonorTitleZh
            : ResolveLocalizedTextOrFallback(donorTpl?.Localization?.Title?.Key, donorTitleEn);

        b.TitleZh = $"【缝合】{hostTitleZh} × {donorTitleZh}";
        b.TitleEn = $"[Grafted] {hostTitleEn} x {donorTitleEn}";

        // 为客户端填充当前品阶有效属性回退表，防止非枚举属性或缝合新增属性出现裸露 attr.* 占位符
        var core = entry.CoreCard;
        string tierKey = (core?.Tier ?? CardTier.Bronze).ToString();
        b.TierAttributes ??= new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        if (!b.TierAttributes.TryGetValue(tierKey, out var tierAttrMap) || tierAttrMap == null)
        {
            tierAttrMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            b.TierAttributes[tierKey] = tierAttrMap;
        }
        PopulateTierAttributesFromCoreCard(core, grafted, tierAttrMap);

        // 确保主卡原有双语文案完整保留
        if (b.ActiveTooltipsZh.Count == 0 && b.PassiveTooltipsZh.Count == 0 && tpl?.Localization?.Tooltips is { Count: > 0 })
        {
            AppendLocalizedTemplateTooltips(tpl, b.ActiveTooltipsZh, b.PassiveTooltipsZh);
            ResolveHostGraftedTooltipLines(core, tierAttrMap, b.ActiveTooltipsZh);
            ResolveHostGraftedTooltipLines(core, tierAttrMap, b.PassiveTooltipsZh);
        }

        // 若主卡携带有效主附魔且尚未写入 EnchantTooltipsZh，补齐其本地化词条，避免覆盖原版被动区时丢失主附魔文案
        if (core != null
            && !string.IsNullOrWhiteSpace(core.Enchantment)
            && !string.Equals(core.Enchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
            && !b.EnchantTooltipsZh.ContainsKey(core.Enchantment))
        {
            var primaryEnchLines = TooltipFormatter.FormatEnchantmentTooltipsForInstance(core, core.Enchantment, _registry.ActiveLocalization);
            if (primaryEnchLines.Count > 0)
            {
                b.EnchantTooltipsZh[core.Enchantment] = primaryEnchLines;
            }
        }

        // 追加灵魂缝合副段中文摘要与供体词条（供体未迁入宿主的属性及 Custom_* 服务端直接插值，绝不泄露 attr.* 或串读宿主 Custom_*）
        string summaryLine = string.IsNullOrWhiteSpace(grafted.GraftedSummaryZh)
            ? $"【灵魂缝合·{donorTitleZh}】已融合供体属性、标签、附魔与主被动效果。"
            : $"【灵魂缝合·{donorTitleZh}】{grafted.GraftedSummaryZh}";
        b.PassiveTooltipsZh.Add(summaryLine);
        if (donorTpl?.Localization?.Tooltips is { Count: > 0 })
        {
            CardTier donorTier = core?.Tier ?? CardTier.Bronze;
            double attrScale = string.Equals(grafted.RecipeId, GraftedCardData.RecipeDualCore, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.75;
            var donorProbe = new CardInstance(donorTpl, donorTier);

            var donorActive = new List<string>();
            var donorPassive = new List<string>();
            AppendLocalizedTemplateTooltips(donorTpl, donorActive, donorPassive);
            ResolveDonorGraftedTooltipLines(core, donorProbe, attrScale, tierAttrMap, donorActive);
            ResolveDonorGraftedTooltipLines(core, donorProbe, attrScale, tierAttrMap, donorPassive);
            for (int i = 0; i < donorActive.Count; i++)
                b.ActiveTooltipsZh.Add($"〔缝合主动〕{donorActive[i]}");
            for (int i = 0; i < donorPassive.Count; i++)
                b.PassiveTooltipsZh.Add($"〔缝合被动〕{donorPassive[i]}");
        }

        b.DescZh = string.IsNullOrWhiteSpace(b.DescZh)
            ? summaryLine
            : $"{b.DescZh}\n{summaryLine}";
        return b;
    }

    private CustomCardVisualBinding BuildOpponentGraftedCardBinding(
        string oppInstId,
        GraftedCardData grafted,
        GameDataRepository effRepo,
        CustomCardVisualBinding? existing)
    {
        var b = existing != null
            ? existing.BindToInstance(oppInstId)
            : new CustomCardVisualBinding
            {
                InstanceId = oppInstId,
                CustomTemplateId = $"opp_graft:{oppInstId}",
                ModId = "wonderland-expeditions",
                StandaloneTemplateId = string.Empty,
                BaseVisualTemplateId = string.Empty,
                CardType = "Item",
                Size = "Medium",
                VisualTarget = "Item",
                IsPatchOverride = true,
                IsCustomBorrowShell = false,
            };
        b.InstanceId = oppInstId;
        b.InstanceOnly = true;

        var donorTpl = !string.IsNullOrWhiteSpace(grafted.DonorTemplateId)
            ? effRepo.GetCard(grafted.DonorTemplateId)
            : null;
        string donorTitleZh = !string.IsNullOrWhiteSpace(grafted.DonorTitleZh)
            ? grafted.DonorTitleZh
            : ResolveLocalizedTextOrFallback(donorTpl?.Localization?.Title?.Key, donorTpl?.InternalName ?? grafted.DonorTemplateId);
        string hostTitleZh = !string.IsNullOrWhiteSpace(b.TitleZh) ? b.TitleZh : "失控缝合体";
        if (!hostTitleZh.StartsWith("【缝合】", StringComparison.Ordinal))
            b.TitleZh = $"【缝合】{hostTitleZh} × {donorTitleZh}";

        string summaryLine = string.IsNullOrWhiteSpace(grafted.GraftedSummaryZh)
            ? $"【灵魂缝合·{donorTitleZh}】已吸收供体灵魂与效果。"
            : $"【灵魂缝合·{donorTitleZh}】{grafted.GraftedSummaryZh}";
        b.PassiveTooltipsZh.Add(summaryLine);
        if (donorTpl?.Localization?.Tooltips is { Count: > 0 })
        {
            CardTier donorTier = CardTier.Gold;
            double attrScale = string.Equals(grafted.RecipeId, GraftedCardData.RecipeDualCore, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.75;
            var donorProbe = new CardInstance(donorTpl, donorTier);

            b.TierAttributes ??= new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
            if (!b.TierAttributes.TryGetValue(donorTier.ToString(), out var tierAttrMap) || tierAttrMap == null)
            {
                tierAttrMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                b.TierAttributes[donorTier.ToString()] = tierAttrMap;
            }
            if (grafted.GraftedAttrBonuses != null)
            {
                foreach (var (k, v) in grafted.GraftedAttrBonuses)
                {
                    if (!string.IsNullOrWhiteSpace(k) && double.IsFinite(v))
                        tierAttrMap[k] = v;
                }
            }

            var donorActive = new List<string>();
            var donorPassive = new List<string>();
            AppendLocalizedTemplateTooltips(donorTpl, donorActive, donorPassive);
            ResolveDonorGraftedTooltipLines(null, donorProbe, attrScale, tierAttrMap, donorActive);
            ResolveDonorGraftedTooltipLines(null, donorProbe, attrScale, tierAttrMap, donorPassive);
            for (int i = 0; i < donorActive.Count; i++)
                b.ActiveTooltipsZh.Add($"〔缝合主动〕{donorActive[i]}");
            for (int i = 0; i < donorPassive.Count; i++)
                b.PassiveTooltipsZh.Add($"〔缝合被动〕{donorPassive[i]}");
        }
        b.DescZh = string.IsNullOrWhiteSpace(b.DescZh) ? summaryLine : $"{b.DescZh}\n{summaryLine}";
        return b;
    }

    private static void PopulateTierAttributesFromCoreCard(
        CardInstance? core,
        GraftedCardData? grafted,
        Dictionary<string, double> tierAttrMap)
    {
        if (core != null)
        {
            foreach (var key in core.BaseAttributes.Keys)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                double val = core.GetAttribute(key);
                if (double.IsFinite(val)) tierAttrMap[key] = val;
            }
            foreach (var key in core.PermanentAdd.Keys)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                double val = core.GetAttribute(key);
                if (double.IsFinite(val)) tierAttrMap[key] = val;
            }
        }
        if (grafted?.GraftedAttrBonuses != null)
        {
            foreach (var (key, bonus) in grafted.GraftedAttrBonuses)
            {
                if (string.IsNullOrWhiteSpace(key)
                    || key.StartsWith(CardInstance.GraftCustomAttrPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                double val = core != null ? core.GetAttribute(key) : bonus;
                if (double.IsFinite(val)) tierAttrMap[key] = val;
            }
        }
    }

    private static bool CoreCardHasAttributeKey(CardInstance? core, string attrName)
    {
        if (core == null || string.IsNullOrWhiteSpace(attrName)) return false;
        if (core.BaseAttributes.ContainsKey(attrName) || core.PermanentAdd.ContainsKey(attrName))
            return true;
        if (core.GraftedData?.GraftedAttrBonuses != null && core.GraftedData.GraftedAttrBonuses.ContainsKey(attrName))
            return true;
        return Math.Abs(core.GetAttribute(attrName)) > 1e-9;
    }

    private static string FormatGraftAttrValue(string attrName, double rawVal, bool forceDuration = false)
    {
        bool isDur = forceDuration || GraftDurationAttrNames.Contains(attrName);
        double disp = isDur && Math.Abs(rawVal) >= 100.0 ? rawVal / 1000.0 : rawVal;
        double rounded = Math.Round(disp, isDur ? 2 : 1);
        return rounded.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool LooksLikeDurationPlaceholderInTooltip(string line, Match match, string attrName, CardInstance donorProbe)
    {
        if (GraftDurationAttrNames.Contains(attrName)) return true;
        int end = match.Index + match.Length;
        if (end < line.Length)
        {
            string tail = line.Substring(end, Math.Min(12, line.Length - end)).TrimStart();
            if (tail.StartsWith("秒", StringComparison.Ordinal)
                || tail.StartsWith("second", StringComparison.OrdinalIgnoreCase)
                || (tail.StartsWith("s", StringComparison.OrdinalIgnoreCase)
                    && (tail.Length == 1 || !char.IsLetter(tail[1]))))
            {
                return true;
            }
        }
        // 兜底检查供体 Auras 是否直接用该 Custom_* 修改毫秒时长属性（如 Tree Club 的 FlatCooldownReduction）
        if (attrName.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var aura in donorProbe.ActiveAuras)
            {
                string? targetAttr = aura.Action?.AttributeType;
                string? refAttr = aura.Action?.GetValueNode(GameDatabaseLoader.JsonOptions)?.AttributeType
                    ?? aura.Action?.ReferenceValue?.AttributeType;
                if (!string.IsNullOrEmpty(targetAttr)
                    && (GraftDurationAttrNames.Contains(targetAttr)
                        || string.Equals(targetAttr, "FlatCooldownReduction", StringComparison.OrdinalIgnoreCase))
                    && string.Equals(refAttr, attrName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void ResolveHostGraftedTooltipLines(
        CardInstance? core,
        Dictionary<string, double> tierAttrMap,
        List<string> lines)
    {
        if (core == null || lines.Count == 0) return;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (string.IsNullOrEmpty(line) || line.IndexOf("{attr.", StringComparison.Ordinal) < 0) continue;
            foreach (Match m in GraftAttrPlaceholderRegex.Matches(line))
            {
                string attrName = m.Groups[1].Value;
                if (string.IsNullOrWhiteSpace(attrName)) continue;
                if (!tierAttrMap.ContainsKey(attrName))
                {
                    double val = core.GetAttribute(attrName);
                    if (double.IsFinite(val)) tierAttrMap[attrName] = val;
                }
            }
        }
    }

    private static void ResolveDonorGraftedTooltipLines(
        CardInstance? hostCore,
        CardInstance donorProbe,
        double attrScale,
        Dictionary<string, double> tierAttrMap,
        List<string> lines)
    {
        if (lines.Count == 0) return;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (string.IsNullOrEmpty(line) || line.IndexOf("{attr.", StringComparison.Ordinal) < 0) continue;
            lines[i] = GraftAttrPlaceholderRegex.Replace(line, m =>
            {
                string attrName = m.Groups[1].Value;
                if (string.IsNullOrWhiteSpace(attrName)) return m.Value;

                bool isCustomAttr = attrName.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase);
                bool hostHasAttr = !isCustomAttr && CoreCardHasAttributeKey(hostCore, attrName);
                if (hostHasAttr)
                {
                    double hostVal = hostCore!.GetAttribute(attrName);
                    if (double.IsFinite(hostVal) && !tierAttrMap.ContainsKey(attrName))
                        tierAttrMap[attrName] = hostVal;
                    return m.Value;
                }

                // 供体 Custom_* 或未迁入宿主的属性直接按供体真实数值插值，避免串读宿主 Custom_* 或裸露 attr.*
                double donorVal = donorProbe.GetAttribute(attrName);
                if (!isCustomAttr && Math.Abs(attrScale - 1.0) >= 1e-9 && Math.Abs(donorVal) > 1e-9)
                {
                    donorVal = Math.Abs(donorVal) >= 1.0
                        ? Math.Round(donorVal * attrScale)
                        : Math.Round(donorVal * attrScale, 3);
                }
                if (!double.IsFinite(donorVal)) donorVal = 0.0;
                if (!isCustomAttr && !tierAttrMap.ContainsKey(attrName))
                    tierAttrMap[attrName] = donorVal;
                bool forceDur = LooksLikeDurationPlaceholderInTooltip(line, m, attrName, donorProbe);
                return FormatGraftAttrValue(attrName, donorVal, forceDur);
            });
        }
    }

    private void AppendLocalizedTemplateTooltips(
        CardTemplate tpl,
        List<string> activeZh,
        List<string> passiveZh)
    {
        var tips = tpl.Localization?.Tooltips;
        if (tips == null || tips.Count == 0) return;
        for (int i = 0; i < tips.Count; i++)
        {
            var tip = tips[i];
            string rawEn = tip?.Content?.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawEn)) continue;
            string rawZh = ResolveLocalizedTextOrFallback(tip?.Content?.Key, rawEn);
            rawZh = CustomCardDefinition.NormalizeTooltipPlaceholdersForCard(
                rawZh, tpl.Abilities, tpl.Auras, tpl.Attributes, tpl.Tiers, tpl.Quests, tpl.Enchantments);
            if (string.Equals(tip?.TooltipType, "Active", StringComparison.OrdinalIgnoreCase))
                activeZh.Add(rawZh);
            else
                passiveZh.Add(rawZh);
        }
    }

    private CustomCardVisualBinding ApplyDynamicStepTextOverride(
        RunState.CardEntry entry,
        RunState.DynamicStepBindingOverride dyn,
        CustomCardVisualBinding? existing)
    {
        var b = existing != null
            ? existing.BindToInstance(entry.InstanceId)
            : new CustomCardVisualBinding
            {
                InstanceId = entry.InstanceId,
                CustomTemplateId = !string.IsNullOrWhiteSpace(entry.CustomCardId) ? entry.CustomCardId! : $"dynstep:{entry.InstanceId}",
                ModId = "wonderland-expeditions",
                StandaloneTemplateId = string.Empty,
                BaseVisualTemplateId = string.Empty,
                CardType = entry.Type.ToString(),
                Size = entry.Size.ToString(),
                VisualTarget = CustomCardVisualBinding.ResolveDefaultVisualTarget(entry.Type.ToString()),
                IsPatchOverride = true,
                IsCustomBorrowShell = false,
            };
        b.InstanceId = entry.InstanceId;
        b.InstanceOnly = true;

        if (!string.IsNullOrWhiteSpace(dyn.TitleZh)) b.TitleZh = dyn.TitleZh!;
        if (!string.IsNullOrWhiteSpace(dyn.TitleEn)) b.TitleEn = dyn.TitleEn;
        if (!string.IsNullOrWhiteSpace(dyn.DescZh))
        {
            b.DescZh = dyn.DescZh!;
            b.PassiveTooltipsZh = new List<string> { dyn.DescZh! };
        }
        if (dyn.ActiveTooltipsZh is { Count: > 0 })
            b.ActiveTooltipsZh = new List<string>(dyn.ActiveTooltipsZh);
        if (dyn.PassiveTooltipsZh is { Count: > 0 })
            b.PassiveTooltipsZh = new List<string>(dyn.PassiveTooltipsZh);
        return b;
    }

    private CustomCardVisualBinding BuildDirectionReversedBinding(
        RunState.CardEntry entry,
        CustomCardVisualBinding? existing)
    {
        var core = entry.CoreCard!;
        var tpl = core.Template;
        var b = existing != null
            ? existing.BindToInstance(entry.InstanceId)
            : new CustomCardVisualBinding
            {
                InstanceId = entry.InstanceId,
                CustomTemplateId = !string.IsNullOrWhiteSpace(entry.CustomCardId) ? entry.CustomCardId! : $"mirror:{entry.InstanceId}",
                ModId = "mirror-world",
                StandaloneTemplateId = string.Empty,
                BaseVisualTemplateId = string.Empty,
                CardType = tpl.Type,
                Size = tpl.Size,
                VisualTarget = CustomCardVisualBinding.ResolveDefaultVisualTarget(tpl.Type),
                IsPatchOverride = true,
                IsCustomBorrowShell = false,
            };
        b.InstanceId = entry.InstanceId;
        b.InstanceOnly = true;

        b.FlipArtHorizontal = true;

        // 中文标题与提示文本（优先已有绑定，其次模板与外挂词典）
        string baseTitleEn = !string.IsNullOrWhiteSpace(b.TitleEn)
            ? b.TitleEn!
            : (tpl.Localization?.Title?.Text ?? tpl.InternalName ?? tpl.Id);
        string baseTitleZh = !string.IsNullOrWhiteSpace(b.TitleZh)
            ? b.TitleZh
            : ResolveLocalizedTextOrFallback(tpl.Localization?.Title?.Key, baseTitleEn);

        b.TitleZh = CardDirectionTextReverser.FormatReversedTitle(CardDirectionTextReverser.SwapDirectionalText(baseTitleZh));
        b.TitleEn = CardDirectionTextReverser.FormatReversedTitle(CardDirectionTextReverser.SwapDirectionalText(baseTitleEn));

        string baseDescEn = !string.IsNullOrWhiteSpace(b.DescEn)
            ? b.DescEn!
            : (tpl.Localization?.Description?.Text ?? string.Empty);
        string baseDescZh = !string.IsNullOrWhiteSpace(b.DescZh)
            ? b.DescZh
            : ResolveLocalizedTextOrFallback(tpl.Localization?.Description?.Key, baseDescEn);
        if (!string.IsNullOrWhiteSpace(baseDescZh))
            b.DescZh = CardDirectionTextReverser.SwapDirectionalText(baseDescZh);
        if (!string.IsNullOrWhiteSpace(baseDescEn))
            b.DescEn = CardDirectionTextReverser.SwapDirectionalText(baseDescEn);

        if (b.ActiveTooltipsZh.Count == 0 && b.PassiveTooltipsZh.Count == 0 && tpl.Localization?.Tooltips is { Count: > 0 } tplTips)
        {
            var activeZh = new List<string>();
            var passiveZh = new List<string>();
            var activeEn = new List<string>();
            var passiveEn = new List<string>();
            for (int i = 0; i < tplTips.Count; i++)
            {
                var tip = tplTips[i];
                string rawEn = tip?.Content?.Text ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rawEn)) continue;
                string rawZh = ResolveLocalizedTextOrFallback(tip?.Content?.Key, rawEn);
                rawZh = CustomCardDefinition.NormalizeTooltipPlaceholdersForCard(
                    rawZh, tpl.Abilities, tpl.Auras, tpl.Attributes, tpl.Tiers, tpl.Quests, tpl.Enchantments);
                rawEn = CustomCardDefinition.NormalizeTooltipPlaceholdersForCard(
                    rawEn, tpl.Abilities, tpl.Auras, tpl.Attributes, tpl.Tiers, tpl.Quests, tpl.Enchantments);
                bool isActive = string.Equals(tip?.TooltipType, "Active", StringComparison.OrdinalIgnoreCase);
                if (isActive)
                {
                    activeZh.Add(CardDirectionTextReverser.SwapDirectionalText(rawZh));
                    activeEn.Add(CardDirectionTextReverser.SwapDirectionalText(rawEn));
                }
                else
                {
                    passiveZh.Add(CardDirectionTextReverser.SwapDirectionalText(rawZh));
                    passiveEn.Add(CardDirectionTextReverser.SwapDirectionalText(rawEn));
                }
            }
            b.ActiveTooltipsZh = activeZh;
            b.PassiveTooltipsZh = passiveZh;
            if (activeEn.Count > 0) b.ActiveTooltipsEn = activeEn;
            if (passiveEn.Count > 0) b.PassiveTooltipsEn = passiveEn;
        }
        else
        {
            b.ActiveTooltipsZh = b.ActiveTooltipsZh.Select(CardDirectionTextReverser.SwapDirectionalText).ToList();
            b.PassiveTooltipsZh = b.PassiveTooltipsZh.Select(CardDirectionTextReverser.SwapDirectionalText).ToList();
            if (b.ActiveTooltipsEn != null)
                b.ActiveTooltipsEn = b.ActiveTooltipsEn.Select(CardDirectionTextReverser.SwapDirectionalText).ToList();
            if (b.PassiveTooltipsEn != null)
                b.PassiveTooltipsEn = b.PassiveTooltipsEn.Select(CardDirectionTextReverser.SwapDirectionalText).ToList();
        }

        if (b.EnchantTooltipsZh.Count > 0)
        {
            var swappedEnch = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, list) in b.EnchantTooltipsZh)
                swappedEnch[k] = list.Select(CardDirectionTextReverser.SwapDirectionalText).ToList();
            b.EnchantTooltipsZh = swappedEnch;
        }

        return b;
    }

    private string ResolveLocalizedTextOrFallback(string? locKey, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(locKey) && _registry.ActiveLocalization.TryGetText(locKey, out var zh) && !string.IsNullOrWhiteSpace(zh))
            return zh;
        return fallback;
    }

    /// <summary>P0-18：按不可变内容选择快照导出全量模板级视觉目录（不接触可变 RunState）。</summary>
    public IReadOnlyDictionary<string, CustomCardVisualBinding> GetVisualCatalogForSelection(RunContentSelection? selection)
    {
        var modBindings = ResolveEffectiveRegistryForMods(selection ?? RunContentSelection.Empty).VisualBindingsByCustomId;
        var merged = new Dictionary<string, CustomCardVisualBinding>(
            modBindings.Count + HextechAugmentCatalog.AllVisualBindingsByCustomId.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (var kv in HextechAugmentCatalog.AllVisualBindingsByCustomId)
            merged[kv.Key] = kv.Value;
        foreach (var kv in modBindings)
            merged[kv.Key] = kv.Value;
        return merged;
    }

    /// <summary>P0-18：返回指定对局有效的全量模板级视觉目录（统一从递归依赖与历史版本覆写后的隔离 ModRegistry 导出，并自动合入内置系统海克斯绑定）。</summary>
    public IReadOnlyDictionary<string, CustomCardVisualBinding> GetVisualCatalogForRun(RunState? run)
        => GetVisualCatalogForSelection(CaptureContentSelectionSnapshot(run));

    /// <summary>按指定内容选择（Mod + 历史覆写）导出同构合并后的四层本地化词典。</summary>
    public MergedLocalizationExport ExportMergedLocalizationForMods(RunContentSelection? selection)
        => ResolveEffectiveRegistryForMods(selection).ExportMergedLocalization();

    /// <summary>向后兼容转发重载（纯 Mod ID 列表）。</summary>
    public MergedLocalizationExport ExportMergedLocalizationForMods(IReadOnlyList<string>? selectedModIds)
        => ExportMergedLocalizationForMods(RunContentSelection.FromModIds(selectedModIds));

    public MergedLocalizationExport ExportMergedLocalization() => _registry.ExportMergedLocalization();

    /// <summary>返回全局 + 指定内容选择的全部可用自定义突变词条。</summary>
    public IReadOnlyList<MutatorMetadata> GetAllAvailableMutators(RunContentSelection? selection)
    {
        var reg = ResolveEffectiveRegistryForMods(selection);
        return MutatorCatalog.GetAll(reg.CustomMutatorsById);
    }

    /// <summary>向后兼容转发重载（纯 Mod ID 列表）。</summary>
    public IReadOnlyList<MutatorMetadata> GetAllAvailableMutators(IReadOnlyList<string>? selectedModIds = null)
        => GetAllAvailableMutators(RunContentSelection.FromModIds(selectedModIds));

    /// <summary>P0-22：根据规则或显式模式 ID 解析已注册的自定义游戏模式定义。</summary>
    public CustomModeDefinition? ResolveActiveCustomMode(string? modeId, RunModContext? ctx = null)
    {
        if (string.IsNullOrWhiteSpace(modeId)) return null;
        string clean = modeId.Trim();
        if (ctx != null && ctx.CustomModesById.TryGetValue(clean, out var fromCtx))
            return fromCtx;
        return _registry.GetCustomMode(clean);
    }

    /// <summary>
    /// 规范化历史大版本预设幽灵池分区令牌：官方大版本预设返回 "hist:&lt;presetId&gt;"，自由散选返回 "hist:custom"。
    /// </summary>
    public static string ResolveHistoricalGhostPartitionToken(string? historicalPresetId)
    {
        if (string.IsNullOrWhiteSpace(historicalPresetId))
            return "hist:custom";

        var sb = new StringBuilder(historicalPresetId.Length);
        foreach (char ch in historicalPresetId.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-')
                sb.Append(ch);
        }
        string clean = sb.ToString().Trim('.', '_', '-');
        return string.IsNullOrEmpty(clean) ? "hist:custom" : $"hist:{clean}";
    }

    /// <summary>
    /// P0-30 单一权威纯函数（内容选择便捷重载）：计算对局有效幽灵池分区键。
    /// 任何非空历史覆写绝不进入 "standard"：官方预设进 "hist:&lt;presetId&gt;"，自由散选进 "hist:custom"。
    /// </summary>
    public static string ResolveEffectiveGhostPoolPartitionForSelection(
        RunContentSelection? selection,
        bool isCustomRule,
        ServerModHost? modHost)
    {
        var effSelection = selection ?? RunContentSelection.Empty;
        string rulePart = isCustomRule ? "custom" : "standard";
        string pureModHash12 = ComputeEffectiveModSetHashForSelection(RunContentSelection.FromModIds(effSelection.SelectedModIds), modHost);

        if (!effSelection.HasHistoricalOverrides)
        {
            if (string.IsNullOrEmpty(pureModHash12))
                return rulePart;
            return rulePart == "standard" ? $"mod:{pureModHash12}" : $"mod:{pureModHash12}+{rulePart}";
        }

        string histPart = ResolveHistoricalGhostPartitionToken(effSelection.HistoricalPresetId);
        if (string.IsNullOrEmpty(pureModHash12))
            return rulePart == "standard" ? histPart : $"{histPart}+{rulePart}";
        return rulePart == "standard"
            ? $"mod:{pureModHash12}+{histPart}"
            : $"mod:{pureModHash12}+{histPart}+{rulePart}";
    }

    /// <summary>
    /// P0-30 单一权威纯函数（便捷重载）：计算对局有效幽灵池分区键。
    /// 标准无玩法 Mod 局返回 "standard"；纯玩法 Mod 返回 "mod:&lt;hash12&gt;"；自定义规则+玩法 Mod 返回 "mod:&lt;hash12&gt;+custom"。
    /// </summary>
    public static string ResolveEffectiveGhostPoolPartition(
        IReadOnlyList<string>? selectedModIds,
        bool isCustomRule,
        ServerModHost? modHost)
        => ResolveEffectiveGhostPoolPartitionForSelection(RunContentSelection.FromModIds(selectedModIds), isCustomRule, modHost);

    /// <summary>
    /// P0-30 单一权威纯函数（完整内容选择入口）：统一结合 CustomRunRuleSet.ResolveGhostPoolPartition()、历史版本分级隔离、有效玩法 Mod 集哈希与局内自建卡标记。
    /// 任何非空历史覆写严禁入 "standard" 池：官方大版本预设入 "hist:&lt;presetId&gt;"，自由散选入 "hist:custom"。
    /// </summary>
    public static string ResolveEffectiveGhostPoolPartitionForSelection(
        CustomRunRuleSet? rules,
        RunContentSelection? selection,
        bool hasCustomCardInRun,
        ServerModHost? modHost)
    {
        var effSelection = selection ?? RunContentSelection.FromRules(rules);
        string rulePart;
        if (rules == null)
        {
            rulePart = "standard";
        }
        else if ((rules.SelectedModIds is { Count: > 0 })
            || (rules.HistoricalCardOverrides is { Count: > 0 })
            || !string.IsNullOrWhiteSpace(rules.HistoricalPresetId))
        {
            // P0-30 × P0-22：剥离 SelectedModIds 与历史覆写判定纯规则分区时必须保留单局隔离自定义突变词条，
            // 避免「玩法 Mod + 该 Mod 自定义词条」被无参 CloneNormalized() 洗空词条而误判为 "standard"
            IReadOnlyDictionary<string, MutatorMetadata>? effMutators = modHost != null
                ? modHost.ResolveEffectiveRegistryForMods(effSelection).CustomMutatorsById
                : null;
            var rulesWithoutMods = rules.CloneNormalized(effMutators, preserveUnregisteredMutators: true);
            rulesWithoutMods.SelectedModIds.Clear();
            rulesWithoutMods.HistoricalCardOverrides = null;
            rulesWithoutMods.HistoricalPresetId = null;
            rulePart = rulesWithoutMods.ResolveGhostPoolPartition();
        }
        else
        {
            rulePart = rules.ResolveGhostPoolPartition();
        }
        if (string.Equals(rulePart, "none", StringComparison.OrdinalIgnoreCase))
            return "none";

        string pureModHash12 = ComputeEffectiveModSetHashForSelection(RunContentSelection.FromModIds(effSelection.SelectedModIds), modHost);
        if (hasCustomCardInRun && string.IsNullOrEmpty(pureModHash12))
            return "none";

        if (!effSelection.HasHistoricalOverrides)
        {
            if (string.IsNullOrEmpty(pureModHash12))
                return rulePart;

            return string.Equals(rulePart, "standard", StringComparison.OrdinalIgnoreCase)
                ? $"mod:{pureModHash12}"
                : $"mod:{pureModHash12}+{rulePart}";
        }

        string histPart = ResolveHistoricalGhostPartitionToken(effSelection.HistoricalPresetId);
        if (string.IsNullOrEmpty(pureModHash12))
        {
            return string.Equals(rulePart, "standard", StringComparison.OrdinalIgnoreCase)
                ? histPart
                : $"{histPart}+{rulePart}";
        }

        return string.Equals(rulePart, "standard", StringComparison.OrdinalIgnoreCase)
            ? $"mod:{pureModHash12}+{histPart}"
            : $"mod:{pureModHash12}+{histPart}+{rulePart}";
    }

    /// <summary>向后兼容重载（自动合并 rules 中的 HistoricalCardOverrides 与 HistoricalPresetId）。</summary>
    public static string ResolveEffectiveGhostPoolPartition(
        CustomRunRuleSet? rules,
        IReadOnlyList<string>? selectedModIds,
        bool hasCustomCardInRun,
        ServerModHost? modHost)
    {
        var effSelection = new RunContentSelection(
            SelectedModIds: selectedModIds ?? rules?.SelectedModIds,
            HistoricalCardOverrides: rules?.HistoricalCardOverrides,
            HistoricalPresetId: rules?.HistoricalPresetId);
        return ResolveEffectiveGhostPoolPartitionForSelection(rules, effSelection, hasCustomCardInRun, modHost);
    }

    /// <summary>
    /// D3-P1-12 / P0-30：展开递归依赖闭包并纳入历史版本覆写指纹，求 12 位小写 hex 联合哈希；
    /// 无历史覆写时 100% 逐字节保持原版值（纯原版或仅 cosmetic 返回空串 ""）。
    /// </summary>
    public static string ComputeEffectiveModSetHashForSelection(
        RunContentSelection? selection,
        ServerModHost? modHost)
    {
        var effSelection = selection ?? RunContentSelection.Empty;
        var selectedModIds = effSelection.SelectedModIds;
        bool hasHistorical = effSelection.HasHistoricalOverrides;
        string histFp = hasHistorical ? effSelection.HistoricalFingerprint : string.Empty;

        if (modHost == null)
        {
            if ((selectedModIds == null || selectedModIds.Count == 0) && !hasHistorical)
                return string.Empty;

            var fallbackIds = (selectedModIds ?? Array.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (hasHistorical)
                fallbackIds.Add($"hist:{histFp}");
            if (fallbackIds.Count == 0) return string.Empty;
            byte[] fbHash = SHA256.HashData(Encoding.UTF8.GetBytes("bazaar-modset-ids:" + string.Join("|", fallbackIds)));
            return Convert.ToHexString(fbHash).ToLowerInvariant()[..12];
        }

        if ((selectedModIds == null || selectedModIds.Count == 0) && !hasHistorical)
            return Volatile.Read(ref modHost._cachedDefaultEffectiveModSetHash);

        string modPart = (selectedModIds == null || selectedModIds.Count == 0)
            ? string.Empty
            : (selectedModIds.Count == 1 ? (selectedModIds[0] ?? string.Empty) : string.Join("|", selectedModIds));
        string cacheKey = hasHistorical ? $"{modPart}|hist:{histFp}" : modPart;
        if (modHost._effectiveModSetHashCache.TryGetValue(cacheKey, out var cachedHash))
            return cachedHash;

        string computed;
        lock (modHost._gate)
        {
            var isoReg = modHost.ResolveEffectiveRegistryLocked(effSelection, out _, out _);
            computed = ComputeEffectiveModSetHashFromRegistryLocked(effSelection, isoReg);
        }
        if (modHost._effectiveModSetHashCache.Count >= 256)
            modHost._effectiveModSetHashCache.Clear();
        modHost._effectiveModSetHashCache[cacheKey] = computed;
        return computed;
    }

    /// <summary>向后兼容转发重载（纯 Mod ID 列表；不与 RunContentSelection 产生 null 字面量二义性）。</summary>
    public static string ComputeEffectiveModSetHash(
        IReadOnlyList<string>? selectedModIds,
        ServerModHost? modHost)
        => ComputeEffectiveModSetHashForSelection(RunContentSelection.FromModIds(selectedModIds), modHost);

    private static string ComputeEffectiveModSetHashFromRegistryLocked(
        RunContentSelection selection,
        ModRegistry isoRegistry)
    {
        string pkgHash = ComputeEffectiveModSetHashFromPackages(isoRegistry.LoadedPackages);
        if (!selection.HasHistoricalOverrides)
            return pkgHash;

        bool loadedHasHistPkg = isoRegistry.LoadedPackages.Any(p =>
            string.Equals(p.Manifest.Id, HistoricalCardCatalog.SyntheticModId, StringComparison.OrdinalIgnoreCase));
        if (loadedHasHistPkg)
            return pkgHash;

        // 兜底：若规则携带历史覆写但历史包未就绪（例如精简测试环境），仍把历史指纹并入联合哈希防止误判空串
        string raw = string.IsNullOrEmpty(pkgHash)
            ? $"hist:{selection.HistoricalFingerprint}"
            : $"{pkgHash}|hist:{selection.HistoricalFingerprint}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant()[..12];
    }

    internal static bool IsGameplayAffectingPackage(ModPackage pkg)
        => pkg != null && !pkg.IsVisualOnly;

    private static string ComputeEffectiveModSetHashFromPackages(IReadOnlyList<ModPackage> packages)
    {
        if (packages == null || packages.Count == 0) return string.Empty;
        var gameplayPkgs = packages
            .Where(IsGameplayAffectingPackage)
            .OrderBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (gameplayPkgs.Count == 0) return string.Empty;

        var sb = new StringBuilder(128);
        for (int i = 0; i < gameplayPkgs.Count; i++)
        {
            var p = gameplayPkgs[i];
            if (i > 0) sb.Append(';');
            sb.Append(p.Manifest.Id.Trim().ToLowerInvariant())
              .Append('@')
              .Append(p.Manifest.Version.Trim())
              .Append('#')
              .Append(p.PackageHash ?? string.Empty);
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant()[..12];
    }

    public bool TryResolveAssetBySha256(string? sha256, out ModAssetEntry? asset)
    {
        if (!string.IsNullOrWhiteSpace(sha256))
        {
            string cleanSha = sha256.Trim();
            if (_hextechIconAssetsBySha256.TryGetValue(cleanSha, out asset))
                return true;
            if (_registry.TryResolveAssetBySha256(cleanSha, out asset))
                return true;
            if (_communityStore != null && _communityStore.TryResolveAssetBySha256(cleanSha, out asset))
                return true;
            if (_discoveredAssetsBySha256.TryGetValue(cleanSha, out asset))
                return true;
        }
        asset = null;
        return false;
    }

    /// <summary>扫描 dataRoot/hextech_icons/*.png，注册进内容寻址资产表并同步至 HextechAugmentCatalog。</summary>
    public void LoadHextechIconAssets()
    {
        var bySha = new Dictionary<string, ModAssetEntry>(StringComparer.OrdinalIgnoreCase);
        var shaByAugId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string iconsDir = Path.Combine(_dataRoot, "hextech_icons");
            if (Directory.Exists(iconsDir))
            {
                foreach (string file in Directory.EnumerateFiles(iconsDir, "*.png", SearchOption.TopDirectoryOnly))
                {
                    string augId = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(augId)) continue;
                    byte[] bytes = File.ReadAllBytes(file);
                    if (bytes.Length < 32) continue;
                    string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    shaByAugId[augId] = sha;
                    bySha[sha] = new ModAssetEntry
                    {
                        ModId = HextechAugmentCatalog.VisualModId,
                        LogicalPath = $"hextech_icons/{augId}.png",
                        FullFilePath = file,
                        Sha256 = sha,
                        Bytes = bytes.Length,
                        Width = 256,
                        Height = 256,
                        ContentType = "image/png"
                    };
                }
            }
        }
        catch
        {
            // 忽略单个文件读盘异常，保持平滑降级
        }
        _hextechIconAssetsBySha256 = bySha;
        HextechAugmentCatalog.ConfigureIconSha256Map(shaByAugId);
    }

    // ── 内部工具方法 ────────────────────────────────────────────────────────

    private bool IsPackageEnabledLocked(ModPackage pkg)
    {
        if (_enabledOverrides.TryGetValue(pkg.Manifest.Id, out bool explicitFlag))
            return explicitFlag;
        return pkg.Manifest.EnabledByDefault;
    }

    private void SyncBoundPoolsLocked()
    {
        // Wave 4A #7：若 CardPool / MonsterPoolStore 已由同一 ActiveRepository（与 VisualBindings）构建，跳过启动期无意义重复建池
        var activeRepo = _registry.ActiveRepository;
        var visualBindings = _registry.VisualBindingsByCustomId;
        if (_boundCardPool != null && !_boundCardPool.IsSyncedWith(activeRepo, visualBindings))
        {
            _boundCardPool.ApplyRepositoryOverlay(activeRepo, visualBindings);
        }
        if (_boundMonsterStore != null && !_boundMonsterStore.IsSyncedWith(activeRepo))
        {
            var refreshed = MonsterPool.FromRepository(activeRepo);
            _boundMonsterStore.Replace(refreshed, activeRepo);
        }
    }

    private void LoadEnabledStateFromDisk()
    {
        try
        {
            if (!File.Exists(_stateFilePath)) return;
            string json = File.ReadAllText(_stateFilePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<Dictionary<string, bool>>(json, JsonOpts);
            if (doc != null)
                _enabledOverrides = new Dictionary<string, bool>(doc, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ServerModHost] 读取 mods_state.json 失败（将使用默认启停状态）: {ex.Message}");
        }
    }

    private void SaveEnabledStateToDiskLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_enabledOverrides, JsonOpts);
            File.WriteAllText(_stateFilePath, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ServerModHost] 保存 mods_state.json 失败（已忽略）: {ex.Message}");
        }
    }

    /// <summary>
    /// 汇总已加载 Mod 包中的全部自定义突变词条（P0-22 优先直接消费 ModLoader 解析进 ModPackage.CustomMutators 的完整定义，保留磁盘回退兼容）。
    /// </summary>
    private static IReadOnlyList<MutatorMetadata> ExtractModCustomMutators(IReadOnlyList<ModPackage> loadedPackages)
    {
        var list = new List<MutatorMetadata>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in loadedPackages)
        {
            if (pkg.CustomMutators.Count > 0)
            {
                foreach (var m in pkg.CustomMutators)
                {
                    if (m != null && !string.IsNullOrWhiteSpace(m.Id) && seen.Add(m.Id.Trim()))
                        list.Add(m);
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(pkg.RootDirectory)) continue;
            string modesDir = Path.Combine(pkg.RootDirectory, "modes");
            if (!Directory.Exists(modesDir)) continue;

            foreach (string file in Directory.GetFiles(modesDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    if (!doc.RootElement.TryGetProperty("mutators", out var mutsEl) ||
                        mutsEl.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var el in mutsEl.EnumerateArray())
                    {
                        string id = el.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "").Trim() : "";
                        if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;

                        string nameZh = el.TryGetProperty("nameZh", out var nEl) ? (nEl.GetString() ?? id) : id;
                        string descZh = el.TryGetProperty("descZh", out var dEl) && dEl.ValueKind == JsonValueKind.String
                            ? (dEl.GetString() ?? "")
                            : (el.TryGetProperty("descriptionZh", out var d2El) && d2El.ValueKind == JsonValueKind.String
                                ? (d2El.GetString() ?? "")
                                : "");
                        string? conflictGroup = el.TryGetProperty("conflictGroup", out var cgEl) && cgEl.ValueKind == JsonValueKind.String
                            ? cgEl.GetString()
                            : null;
                        double scoreDelta = el.TryGetProperty("scoreMultiplierDelta", out var sdEl) && sdEl.TryGetDouble(out var dVal)
                            ? dVal
                            : (el.TryGetProperty("difficultyDelta", out var ddEl) && ddEl.TryGetDouble(out var ddVal)
                                ? ddVal * 0.1
                                : 0.0);
                        bool isPositive = !el.TryGetProperty("isPositive", out var ipEl) || ipEl.ValueKind != JsonValueKind.False;
                        string hook = el.TryGetProperty("targetHook", out var hkEl) && hkEl.ValueKind == JsonValueKind.String
                            ? (hkEl.GetString() ?? "ModHook")
                            : (el.TryGetProperty("category", out var catEl) && catEl.ValueKind == JsonValueKind.String
                                ? $"Mod:{pkg.Manifest.Id}:{catEl.GetString()}"
                                : $"Mod:{pkg.Manifest.Id}");

                        Dictionary<string, double>? paramMap = null;
                        JsonElement paramsContainer = default;
                        bool hasParams = (el.TryGetProperty("parameters", out paramsContainer) && paramsContainer.ValueKind == JsonValueKind.Object)
                            || (el.TryGetProperty("rules", out paramsContainer) && paramsContainer.ValueKind == JsonValueKind.Object);
                        if (hasParams)
                        {
                            paramMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            foreach (var prop in paramsContainer.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var pv))
                                    paramMap[prop.Name] = pv;
                                else if (prop.Value.ValueKind == JsonValueKind.True)
                                    paramMap[prop.Name] = 1.0;
                                else if (prop.Value.ValueKind == JsonValueKind.False)
                                    paramMap[prop.Name] = 0.0;
                            }
                        }

                        list.Add(new MutatorMetadata(
                            Id: id,
                            NameZh: nameZh,
                            DescZh: descZh,
                            ConflictGroup: conflictGroup,
                            ScoreMultiplierDelta: scoreDelta,
                            IsPositive: isPositive,
                            TargetHook: hook,
                            Parameters: paramMap));
                    }
                }
                catch
                {
                    // 非词条格式的 mode json 由 ModLoader 常规加载，此处静默跳过
                }
            }
        }

        return list;
    }

    /// <summary>
    /// 判断给定 mods 根目录下是否至少包含 1 个合法 Mod 子目录（含 mod.json 或 manifest.json），
    /// 避免前置空目录（如空 data/mods 或空 server/mods）截胡外层真实内置样例目录（如 vanessa-anime-skin）。
    /// </summary>
    public static bool HasAnyValidModSubdirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;
        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name)
                    || name.StartsWith('.')
                    || name.StartsWith('_'))
                {
                    continue;
                }
                if (File.Exists(Path.Combine(subDir, "mod.json"))
                    || File.Exists(Path.Combine(subDir, "manifest.json")))
                {
                    return true;
                }
            }
        }
        catch
        {
            // 忽略无权限或瞬态目录枚举异常，回退到后续候选路径
        }
        return false;
    }

    public static string ResolveModsDirectory(string dataRoot, string? explicitOverride)
        => ResolveModsDirectory(
            dataRoot,
            explicitOverride,
            envModsOverride: Environment.GetEnvironmentVariable("BAZAAR_MODS"),
            currentDirOverride: Environment.CurrentDirectory,
            baseDirOverride: AppContext.BaseDirectory);

    /// <summary>
    /// 解析服务端 mods 根目录（两轮优选防空目录截胡）：
    /// 1. 若显式传入 explicitOverride 且目录已存在，直接尊重它（保障单元测试隔离空目录场景）；
    /// 2. 否则构造去重候选链，第一轮优先返回首个包含至少 1 个合法 Mod（mod.json / manifest.json）的目录；
    /// 3. 第二轮若全部候选目录均为空，再回退首个已存在目录；均不存在则回退默认路径。
    /// </summary>
    public static string ResolveModsDirectory(
        string dataRoot,
        string? explicitOverride,
        string? envModsOverride,
        string? currentDirOverride,
        string? baseDirOverride)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride) && Directory.Exists(explicitOverride))
            return Path.GetFullPath(explicitOverride);

        var rawCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            rawCandidates.Add(explicitOverride);

        if (!string.IsNullOrWhiteSpace(envModsOverride))
            rawCandidates.Add(envModsOverride);

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            rawCandidates.Add(Path.Combine(dataRoot, "mods"));
            string? p1 = Directory.GetParent(dataRoot)?.FullName;
            if (!string.IsNullOrEmpty(p1))
            {
                rawCandidates.Add(Path.Combine(p1, "mods"));
                string? p2 = Directory.GetParent(p1)?.FullName;
                if (!string.IsNullOrEmpty(p2))
                    rawCandidates.Add(Path.Combine(p2, "mods"));
            }
        }

        if (!string.IsNullOrWhiteSpace(currentDirOverride))
            rawCandidates.Add(Path.Combine(currentDirOverride, "mods"));
        if (!string.IsNullOrWhiteSpace(baseDirOverride))
            rawCandidates.Add(Path.Combine(baseDirOverride, "mods"));

        var candidates = new List<string>(rawCandidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in rawCandidates)
        {
            string full;
            try { full = Path.GetFullPath(dir); }
            catch { continue; }
            if (seen.Add(full))
                candidates.Add(full);
        }

        // 第一轮：优先命中包含至少 1 个真实 Mod 的目录，跳过空 data/mods 或空 server/mods
        foreach (string dir in candidates)
        {
            if (HasAnyValidModSubdirectory(dir))
                return dir;
        }

        // 第二轮：若所有候选目录均为空，回退首个已存在的目录
        foreach (string dir in candidates)
        {
            if (Directory.Exists(dir))
                return dir;
        }

        // 若尚未建立 mods/ 目录，优先尊重显式配置，否则指向数据目录同级 mods/
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return Path.GetFullPath(explicitOverride);
        if (!string.IsNullOrWhiteSpace(envModsOverride))
            return Path.GetFullPath(envModsOverride);

        string fallback = !string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(Directory.GetParent(dataRoot)?.FullName ?? dataRoot, "mods")
            : Path.Combine(currentDirOverride ?? Environment.CurrentDirectory, "mods");
        return Path.GetFullPath(fallback);
    }

    private static string? ResolveOverlayFilePath(string dataRoot, string? explicitOverride)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            candidates.Add(explicitOverride);

        string? envOverlay = Environment.GetEnvironmentVariable("BAZAAR_ZH_OVERLAY");
        if (!string.IsNullOrWhiteSpace(envOverlay))
            candidates.Add(envOverlay);

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            // 优先匹配 dist/data/translations/custom_zh_overlay.json（服务端部署标准路径）
            candidates.Add(Path.Combine(dataRoot, "translations", "custom_zh_overlay.json"));
            candidates.Add(Path.Combine(dataRoot, "custom_zh_overlay.json"));
            string? p1 = Directory.GetParent(dataRoot)?.FullName;
            if (!string.IsNullOrEmpty(p1))
            {
                candidates.Add(Path.Combine(p1, "translations", "custom_zh_overlay.json"));
                candidates.Add(Path.Combine(p1, "custom_zh_overlay.json"));
                candidates.Add(Path.Combine(p1, "tools", "data", "custom_zh_overlay.json"));
                string? p2 = Directory.GetParent(p1)?.FullName;
                if (!string.IsNullOrEmpty(p2))
                    candidates.Add(Path.Combine(p2, "tools", "data", "custom_zh_overlay.json"));
            }
        }

        candidates.Add(Path.Combine(Environment.CurrentDirectory, "tools", "data", "custom_zh_overlay.json"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "custom_zh_overlay.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "custom_zh_overlay.json"));

        foreach (string path in candidates)
        {
            if (File.Exists(path))
                return Path.GetFullPath(path);
        }
        return null;
    }
}
