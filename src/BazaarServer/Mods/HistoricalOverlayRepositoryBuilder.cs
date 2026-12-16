using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;

namespace BazaarServer.Mods;

/// <summary>
/// 轻量有界 LRU 缓存（非活体弱引用容器，由外部锁保护，满容时仅淘汰最久未使用条目，消除整表 Clear 引发的缓存雪崩）。
/// </summary>
internal sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
    private readonly LinkedList<(TKey Key, TValue Value)> _order = new();

    public BoundedLruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        _capacity = Math.Max(1, capacity);
        _map = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>(_capacity, comparer);
    }

    public int Count => _map.Count;
    public int Capacity => _capacity;

    public bool TryGet(TKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out var node))
        {
            if (!ReferenceEquals(_order.First, node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
            }
            value = node.Value.Value;
            return true;
        }
        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        if (_map.TryGetValue(key, out var existing))
        {
            existing.Value = (key, value);
            if (!ReferenceEquals(_order.First, existing))
            {
                _order.Remove(existing);
                _order.AddFirst(existing);
            }
            return;
        }

        while (_map.Count >= _capacity && _order.Last != null)
        {
            var oldest = _order.Last;
            _order.RemoveLast();
            _map.Remove(oldest.Value.Key);
        }

        var node = _order.AddFirst((key, value));
        _map[key] = node;
    }

    public void InvalidateAll()
    {
        _map.Clear();
        _order.Clear();
    }
}

/// <summary>
/// 历史版本卡库浅克隆叠加仓库构建器（Layer 1 零借壳原位覆写 + 32 槽有界 LRU）：
/// - 仅对本局选中的 K 张历史覆写模板执行 <see cref="CardPatchDefinition.ApplyToTemplate"/> 浅克隆；
/// - 其余 3,400+ 张未改原版模板及全部只读元表 100% 零拷贝共享 <c>BaseRepository</c> 引用；
/// - 绝不写磁盘临时包、绝不触碰动态 <c>/GameData.db.zip</c> 零借壳通道。
/// </summary>
public sealed class HistoricalOverlayRepositoryBuilder
{
    public const int DefaultCacheCapacity = 32;

    private readonly object _gate = new();
    private readonly GameDataRepository _baseRepository;
    private readonly HistoricalCardCatalog _catalog;
    private readonly BoundedLruCache<string, GameDataRepository> _overlayRepoLru;

    public HistoricalOverlayRepositoryBuilder(
        GameDataRepository baseRepository,
        HistoricalCardCatalog catalog,
        int cacheCapacity = DefaultCacheCapacity)
    {
        _baseRepository = baseRepository ?? throw new ArgumentNullException(nameof(baseRepository));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _overlayRepoLru = new BoundedLruCache<string, GameDataRepository>(
            Math.Max(1, cacheCapacity),
            StringComparer.OrdinalIgnoreCase);
    }

    public int CachedCount
    {
        get
        {
            lock (_gate) return _overlayRepoLru.Count;
        }
    }

    public int Capacity => _overlayRepoLru.Capacity;

    /// <summary>
    /// 按历史覆写映射构建或复用轻量浅克隆 <see cref="GameDataRepository"/>；
    /// 无有效覆写时直接零分配返回 <c>BaseRepository</c>。
    /// </summary>
    public GameDataRepository BuildOrGet(
        IReadOnlyDictionary<string, string>? overrides,
        ILocalizationStore? localizationOverride = null)
    {
        if (overrides == null || overrides.Count == 0 || !_catalog.IsLoaded)
        {
            if (localizationOverride != null && !ReferenceEquals(localizationOverride, _baseRepository.Localization))
                return ModValidator.BuildLightweightOverlayRepository(_baseRepository, null, null, localizationOverride);
            return _baseRepository;
        }

        string fingerprint = ComputeHistoricalFingerprint(overrides);
        if (string.IsNullOrEmpty(fingerprint))
            return _baseRepository;

        string locKey = localizationOverride is OverlayLocalizationStore ovLoc
            ? ovLoc.MergedOverlaySha256
            : (localizationOverride != null && !ReferenceEquals(localizationOverride, _baseRepository.Localization)
                ? localizationOverride.GetHashCode().ToString("X8")
                : "base");
        string cacheKey = $"{fingerprint}|{locKey}";

        lock (_gate)
        {
            if (_overlayRepoLru.TryGet(cacheKey, out var cached))
                return cached;
        }

        var patchedCards = new List<CardTemplate>(overrides.Count);
        foreach (var kv in overrides.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            string tid = kv.Key?.Trim() ?? string.Empty;
            string stateKey = kv.Value?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(tid) || string.IsNullOrEmpty(stateKey))
                continue;

            var baseTpl = _baseRepository.GetCard(tid);
            if (baseTpl == null)
                continue;

            if (!_catalog.TryBuildPatch(tid, stateKey, out var patch) || patch == null)
                continue;

            var patched = patch.ApplyToTemplate(baseTpl, HistoricalCardCatalog.SyntheticModId);
            if (patched != null)
                patchedCards.Add(patched);
        }

        var built = patchedCards.Count == 0
            ? (localizationOverride != null && !ReferenceEquals(localizationOverride, _baseRepository.Localization)
                ? ModValidator.BuildLightweightOverlayRepository(_baseRepository, null, null, localizationOverride)
                : _baseRepository)
            : ModValidator.BuildLightweightOverlayRepository(
                _baseRepository,
                patchedCards,
                additionalMonsters: null,
                localizationOverride: localizationOverride ?? _baseRepository.Localization);

        lock (_gate)
        {
            _overlayRepoLru.Set(cacheKey, built);
        }
        return built;
    }

    /// <summary>清空 32 槽浅克隆仓库缓存（用于全局热重载或词典刷新）。</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _overlayRepoLru.InvalidateAll();
        }
    }

    /// <summary>
    /// 直接委托 <see cref="RunContentSelection.ComputeHistoricalFingerprint"/>（单一真源，保证 12 位小写 hex 确定性指纹零漂移）。
    /// </summary>
    public static string ComputeHistoricalFingerprint(IReadOnlyDictionary<string, string>? overrides)
        => RunContentSelection.ComputeHistoricalFingerprint(overrides);
}
