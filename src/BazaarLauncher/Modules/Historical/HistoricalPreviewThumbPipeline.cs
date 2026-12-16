using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using HarmonyLib;
using CardTierFrameSO = TheBazaar.CardTierFrameSO;
using TheBazaar.Assets.Scripts.ScriptableObjectsScripts;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace BazaarLauncher.Modules.Historical;

/// <summary>原版 2D 实体卡墙壳体类型（对应 AssetLoader 的 4 份 UI Prefab）。</summary>
public enum HistoricalCardShellKind
{
    SmallItem = 0,
    MediumItem = 1,
    LargeItem = 2,
    Skill = 3,
}

/// <summary>
/// 主舞台高保真资产租约句柄（顶层公开类型，幂等 Release/Dispose）。
/// 持有期间保证对应 Addressables 源材质/贴图句柄不会被舞台 LRU 提前释放；
/// 物品卡提供源共享 Material（供舞台克隆私有实例调附魔关键字）及主插画 Texture，技能卡提供源 Texture。
/// </summary>
public sealed class StageArtHandle : IDisposable
{
    private readonly Action _releaseCallback;
    private int _released;

    public string ArtKey { get; }
    public bool IsSkill { get; }
    public Material Material { get; }
    public Texture Texture { get; }
    public bool IsValid => Volatile.Read(ref _released) == 0 && (Material != null || Texture != null);

    internal StageArtHandle(string artKey, bool isSkill, Material material, Texture texture, Action releaseCallback)
    {
        ArtKey = artKey ?? string.Empty;
        IsSkill = isSkill;
        Material = material;
        Texture = texture;
        _releaseCallback = releaseCallback;
    }

    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            try
            {
                _releaseCallback?.Invoke();
            }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("StageArtHandle.Release", ex);
            }
        }
    }

    public void Dispose() => Release();
}

/// <summary>
/// PC 端专用千卡历史图鉴有界异步卡图与舞台资产管线（严守 v17.2 架构宪法与修订 8-1/8-2）：
/// 1. 100% 独立于原版 AssetLoader._assetCache（零粉卡红线，绝不修改/释放原版 InRun 句柄）；
/// 2. 列表网格仅消费 256px 扁平 2D 缩略图 LRU（256 条 / 48 MB，UltraLow 档自动减半至 128 条 / 20 MB）；
/// 3. 冷提取路径严格对齐 rt.graphicsFormat + D3D11/Vulkan Y-Flip（SystemInfo.graphicsUVStartsAtTop）+ CopyTextureSupport.RTToTexture 兜底，
///    并通过持有引用租约的 thumbTex 发起 AsyncGPUReadback 后台编码落盘（≤ 30 MB 磁盘微缩缓存），二次浏览 0 英雄 Bundle 挂载；
/// 4. 英雄 Bundle 短期暂存窗（≤ 2 英雄包，每包仅钉 1 个句柄，2.5s 空闲自动 Addressables.Release）彻底根除巨型英雄包钉死显存；
/// 5. 右侧单实例主舞台走独立 16 条 PreviewStageMaterialLru（≤ 56 MB 估算），与网格缩略图彻底解耦；
/// 6. 自休眠主线程帧预算泵（每帧提交 ≤ 3 张且 ≤ 2.0 ms，甩屏 |v| >= 2400 px/s 暂缓冷载，空闲 0 CPU）；
/// 7. 关窗执行 15s 热重开宽限窗 + 8 贴图/帧、4 句柄/帧平滑分帧释放（0 Resources.UnloadUnusedAssets STW 冻结）。
/// </summary>
public sealed class HistoricalPreviewThumbPipeline : IDisposable
{
    public static HistoricalPreviewThumbPipeline Instance { get; } = new();

    // ── PC 量化硬预算常量 ────────────────────────────────────────────────────
    private const int MaxThumbEdgePx = 256;
    private const int MinThumbEdgePx = 32;
    private const int BalancedMaxThumbEntries = 256;
    private const long BalancedThumbVramBudgetBytes = 48L * 1024L * 1024L;
    private const int UltraLowMaxThumbEntries = 128;
    private const long UltraLowThumbVramBudgetBytes = 20L * 1024L * 1024L;
    private const int WarmRetentionThumbCountBalanced = 64;
    private const int WarmRetentionThumbCountUltraLow = 32;

    private const int StageMaterialLruCapacity = 16;
    private const int MaxConcurrentAddressablesExtractions = 4;
    private const int MaxColdLaunchesPerFrame = 2;
    private const int MaxDiskLaunchesPerFrame = 4;
    private const int MaxCommitsPerFrame = 3;
    private const double MaxFrameCommitBudgetMs = 2.0;

    private const int MaxStagedHeroBuckets = 2;
    private const float StagingBucketIdleTtlSec = 2.5f;

    private const float FlingDeferEnterVelocityPx = 2400f;
    private const float FlingDeferResumeVelocityPx = 1800f;
    private const float FlingSettleDelaySec = 0.06f;

    private const float WarmReopenGraceSec = 15.0f;
    private const int DestroyThumbsPerFrame = 8;
    private const int ReleaseHandlesPerFrame = 4;

    private const int MaxPendingDiskWrites = 8;
    private const long MaxDiskCacheBytes = 30L * 1024L * 1024L;
    private const int MaxRetryFailCount = 2;
    private const int ThumbCacheSchemaVersion = 2;

    private static readonly int MainTexPropId = Shader.PropertyToID("_MainTex");

    private sealed class ThumbEntry
    {
        public string ArtKey;
        public Texture2D Texture;
        public long EstimatedBytes;
        public int RefCount; // 仅供 AsyncGPUReadback 在途保护，避免写盘读回前被驱逐销毁
        public long LastAccessTick;
    }

    private sealed class PendingThumbRequest
    {
        public string ArtKey;
        public bool IsSkill;
        public long SessionGen;
        public Func<bool> IsStillValid;
    }

    private sealed class WaiterRecord
    {
        public Action<Texture2D> Callback;
        public Func<bool> IsStillValid;
        public long SessionGen;
    }

    private sealed class PendingCommitJob
    {
        public string ArtKey;
        public bool IsSkill;
        public long SessionGen;
        public byte[] DiskBytes;
        public Texture SourceGpuTex;
        public string HeroBucket;
        public AsyncOperationHandle? PrimaryHandle;
        public AsyncOperationHandle? SecondaryHandle;
    }

    private sealed class StagingBucket
    {
        public string BucketKey;
        public AsyncOperationHandle? PrimaryHandle;
        public AsyncOperationHandle? SecondaryHandle;
        public float ExpireAtUnscaledTime;
        public long LastTouchTick;
    }

    private sealed class StageEntry
    {
        public string CacheKey;
        public string ArtKey;
        public bool IsSkill;
        public Material Material;
        public Texture Texture;
        public AsyncOperationHandle? PrimaryHandle;
        public AsyncOperationHandle? SecondaryHandle;
        public int RefCount;
        public long LastAccessTick;
        public bool Released;
    }

    private struct FailBackoffState
    {
        public int FailCount;
        public float NextRetryTime;
    }

    private readonly struct ShaderSlotScore
    {
        public readonly int PropId;
        public readonly int Score;
        public ShaderSlotScore(int propId, int score) { PropId = propId; Score = score; }
    }

    // ── 主线程状态容器（严禁以 _live/_tracked 命名，100% 遵守 Rule M）────────
    private readonly Dictionary<string, ThumbEntry> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<WaiterRecord>> _thumbWaiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PendingThumbRequest> _pendingThumbStack = new(64);
    private readonly HashSet<string> _queuedOrInFlightKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<PendingCommitJob> _commitQueue = new(16);
    private readonly Dictionary<string, StagingBucket> _stagingBuckets = new(4, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StageEntry> _stageCache = new(24, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<StageEntry>> _stageInFlight = new(8, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FailBackoffState> _failBackoffs = new(32, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ShaderSlotScore[]> _shaderSlotsCache = new(16);
    private readonly Dictionary<string, bool> _addrLocateCache = new(256, StringComparer.OrdinalIgnoreCase);
    private readonly Queue<Texture2D> _staggeredDestroyQueue = new(64);
    private readonly Queue<AsyncOperationHandle> _staggeredReleaseQueue = new(32);

    // 复用临时排序缓冲（避免每帧 GC 分配）
    private readonly List<ThumbEntry> _evictThumbScratch = new(64);
    private readonly List<StageEntry> _evictStageScratch = new(24);
    private readonly List<string> _expiredBucketsScratch = new(4);

    // 跨线程后台同步状态
    private readonly object _bgCommitLock = new();
    private readonly Queue<PendingCommitJob> _bgDiskReadyQueue = new(16);
    private int _pendingDiskWriteCount;
    private int _diskPruneScheduled;
    private string _diskCacheDir;
    private bool _diskCacheReady;

    // 调度与统计计数器
    private long _sessionGeneration = 1;
    private long _accessClock;
    private long _thumbVramBytes;
    private int _activeAddressablesExtractions;
    private bool _pumpScheduled;
    private bool _disposed;

    // 甩屏速度节流状态
    private bool _isFlingDeferred;
    private float _lastVelocityTime = -10f;
    private float _lastScrollVelocityPx;

    // 关窗热重开宽限状态
    private float _warmGraceDeadline = -1f;
    private bool _addrLocateSawTrue;

    private sealed class VanillaPrefabSlot
    {
        public GameObject Prefab;
        public CardTierFrameSO TierFrameSO;
        public AsyncOperationHandle<GameObject> Handle;
        public bool HasHandle;
        public bool IsLoading;
        public bool LoadFailed;
        public readonly List<Action<GameObject>> Waiters = new(8);
    }

    // 原版 2D 壳体与品阶边框反射缓存（仅初始化一次，零热路径开销）
    private static bool _shellReflReady;
    private static Type _alType;
    private static FieldInfo _alSmallRefField;
    private static FieldInfo _alMediumRefField;
    private static FieldInfo _alLargeRefField;
    private static FieldInfo _alSkillRefField;
    private static Type _previewBaseType;
    private static FieldInfo _pbTierFrameSoField;

    // 独立 2D 壳体 Prefab（4 槽）与品阶金属边框 Prefab（4×5=20 槽）缓存，绝不污染 AssetLoader._assetCache
    private readonly VanillaPrefabSlot[] _shellPrefabs = new VanillaPrefabSlot[4];
    private readonly VanillaPrefabSlot[] _tierFramePrefabs = new VanillaPrefabSlot[20];

    // 遥测指标
    private long _statThumbMemHits;
    private long _statThumbDiskHits;
    private long _statThumbColdBakes;
    private long _statThumbCancelled;
    private long _statThumbFallbacks;
    private long _statStageHits;
    private long _statStageLoads;
    private long _statHandlesAcquired;
    private long _statHandlesReleased;
    private double _statPeakCommitMs;
    private int _statLastItemAlphaMin = -1;

    // 物品缩略图 GPU 写满不透明 Alpha 辅助材质（内置 UI/Default + ColorMask=Alpha，0 外部 Shader 依赖）
    private Material _opaqueAlphaFillMat;
    private bool _opaqueAlphaFillMatAttempted;
    private volatile bool _forceCpuAlphaFallback;

    private bool _diskCacheInitAttempted;

    public HistoricalPreviewThumbPipeline()
    {
        for (int i = 0; i < _shellPrefabs.Length; i++) _shellPrefabs[i] = new VanillaPrefabSlot();
        for (int i = 0; i < _tierFramePrefabs.Length; i++) _tierFramePrefabs[i] = new VanillaPrefabSlot();
    }

    /// <summary>当前是否处于高速甩屏暂缓冷载态（供实体卡墙同步暂缓新壳体冷装配）。</summary>
    public bool IsFlingDeferred => _isFlingDeferred;

    /// <summary>O(1) 同步查询已就绪的原版 2D 实体卡壳体 Prefab，未就绪返回 null。</summary>
    public GameObject TryGetCachedShellPrefab(HistoricalCardShellKind kind)
    {
        int idx = (int)kind;
        if ((uint)idx >= (uint)_shellPrefabs.Length) return null;
        return _shellPrefabs[idx]?.Prefab;
    }

    /// <summary>
    /// 异步只读加载原版 2D 实体卡壳体 Prefab（Small/Medium/Large/Skill，各至多加载 1 次，独立 Addressables 句柄零污染）。
    /// 失败时安全回调 onReady(null)，绝不抛异常。
    /// </summary>
    public void RequestVanillaShellPrefab(HistoricalCardShellKind kind, Action<GameObject> onReady)
    {
        int idx = (int)kind;
        if (_disposed || (uint)idx >= (uint)_shellPrefabs.Length)
        {
            SafeInvokeGameObjectCallback(onReady, null);
            return;
        }

        VanillaPrefabSlot slot = _shellPrefabs[idx];
        if (slot.Prefab != null)
        {
            SafeInvokeGameObjectCallback(onReady, slot.Prefab);
            return;
        }
        if (slot.LoadFailed)
        {
            SafeInvokeGameObjectCallback(onReady, null);
            return;
        }

        if (onReady != null) slot.Waiters.Add(onReady);
        if (slot.IsLoading) return;

        EnsureShellReflection();
        AssetReference assetRef = ResolveVanillaCardUiAssetRef(kind);
        if (assetRef == null || !assetRef.RuntimeKeyIsValid())
        {
            slot.LoadFailed = true;
            FlushVanillaPrefabWaiters(slot, null);
            return;
        }

        slot.IsLoading = true;
        try
        {
            AsyncOperationHandle<GameObject> handle = Addressables.LoadAssetAsync<GameObject>(assetRef);
            slot.Handle = handle;
            slot.HasHandle = true;
            _statHandlesAcquired++;

            handle.Completed += h =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    slot.IsLoading = false;
                    if (_disposed)
                    {
                        if (slot.HasHandle)
                        {
                            ReleaseHandleSafe((AsyncOperationHandle)slot.Handle);
                            slot.HasHandle = false;
                        }
                        slot.Waiters.Clear();
                        return;
                    }

                    if (h.Status == AsyncOperationStatus.Succeeded && h.Result != null)
                    {
                        slot.Prefab = h.Result;
                        slot.TierFrameSO = ExtractTierFrameSoFromPrefab(h.Result);
                        FlushVanillaPrefabWaiters(slot, slot.Prefab);
                    }
                    else
                    {
                        slot.LoadFailed = true;
                        if (slot.HasHandle)
                        {
                            ReleaseHandleSafe((AsyncOperationHandle)slot.Handle);
                            slot.HasHandle = false;
                        }
                        FlushVanillaPrefabWaiters(slot, null);
                    }
                });
            };
        }
        catch (Exception ex)
        {
            slot.IsLoading = false;
            slot.LoadFailed = true;
            DiagLog.SwallowOnce("HistoricalThumb.ShellPrefabLoad", ex);
            FlushVanillaPrefabWaiters(slot, null);
        }
    }

    /// <summary>O(1) 同步查询已就绪的原版 5 阶金属边框 Prefab，未就绪返回 null。</summary>
    public GameObject TryGetCachedTierFramePrefab(HistoricalCardShellKind kind, ETier tier)
    {
        int key = GetTierFrameSlotIndex(kind, tier);
        if ((uint)key >= (uint)_tierFramePrefabs.Length) return null;
        return _tierFramePrefabs[key]?.Prefab;
    }

    /// <summary>
    /// 异步只读加载原版 2D 品阶金属边框 Prefab（4 尺寸 × 5 品阶独立 Addressables 句柄，绝不调用 AssetLoader 或 PoolObject）。
    /// 若对应壳体 Prefab 尚未加载，会自动先触发壳体 Prefab 加载再链式提取 CardTierFrameSO。
    /// </summary>
    public void RequestVanillaTierFramePrefab(HistoricalCardShellKind kind, ETier tier, Action<GameObject> onReady)
    {
        int key = GetTierFrameSlotIndex(kind, tier);
        if (_disposed || (uint)key >= (uint)_tierFramePrefabs.Length)
        {
            SafeInvokeGameObjectCallback(onReady, null);
            return;
        }

        VanillaPrefabSlot frameSlot = _tierFramePrefabs[key];
        if (frameSlot.Prefab != null)
        {
            SafeInvokeGameObjectCallback(onReady, frameSlot.Prefab);
            return;
        }
        if (frameSlot.LoadFailed)
        {
            SafeInvokeGameObjectCallback(onReady, null);
            return;
        }

        VanillaPrefabSlot shellSlot = _shellPrefabs[(int)kind];
        if (shellSlot.TierFrameSO == null)
        {
            if (shellSlot.LoadFailed)
            {
                frameSlot.LoadFailed = true;
                SafeInvokeGameObjectCallback(onReady, null);
                return;
            }
            RequestVanillaShellPrefab(kind, prefab =>
            {
                if (_disposed || prefab == null || shellSlot.TierFrameSO == null)
                {
                    SafeInvokeGameObjectCallback(onReady, null);
                    return;
                }
                RequestVanillaTierFramePrefab(kind, tier, onReady);
            });
            return;
        }

        if (onReady != null) frameSlot.Waiters.Add(onReady);
        if (frameSlot.IsLoading) return;

        AssetReferenceGameObject frameRef = null;
        try
        {
            frameRef = shellSlot.TierFrameSO.GetAssetReferenceByRarity(tier);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.TierFrameRef", ex);
        }

        if (frameRef == null || !frameRef.RuntimeKeyIsValid())
        {
            frameSlot.LoadFailed = true;
            FlushVanillaPrefabWaiters(frameSlot, null);
            return;
        }

        frameSlot.IsLoading = true;
        try
        {
            AsyncOperationHandle<GameObject> handle = Addressables.LoadAssetAsync<GameObject>(frameRef);
            frameSlot.Handle = handle;
            frameSlot.HasHandle = true;
            _statHandlesAcquired++;

            handle.Completed += h =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    frameSlot.IsLoading = false;
                    if (_disposed)
                    {
                        if (frameSlot.HasHandle)
                        {
                            ReleaseHandleSafe((AsyncOperationHandle)frameSlot.Handle);
                            frameSlot.HasHandle = false;
                        }
                        frameSlot.Waiters.Clear();
                        return;
                    }

                    if (h.Status == AsyncOperationStatus.Succeeded && h.Result != null)
                    {
                        frameSlot.Prefab = h.Result;
                        FlushVanillaPrefabWaiters(frameSlot, frameSlot.Prefab);
                    }
                    else
                    {
                        frameSlot.LoadFailed = true;
                        if (frameSlot.HasHandle)
                        {
                            ReleaseHandleSafe((AsyncOperationHandle)frameSlot.Handle);
                            frameSlot.HasHandle = false;
                        }
                        FlushVanillaPrefabWaiters(frameSlot, null);
                    }
                });
            };
        }
        catch (Exception ex)
        {
            frameSlot.IsLoading = false;
            frameSlot.LoadFailed = true;
            DiagLog.SwallowOnce("HistoricalThumb.TierFrameLoad", ex);
            FlushVanillaPrefabWaiters(frameSlot, null);
        }
    }

    private static int GetTierFrameSlotIndex(HistoricalCardShellKind kind, ETier tier)
    {
        int k = Math.Clamp((int)kind, 0, 3);
        int t = Math.Clamp((int)tier, 0, 4);
        return k * 5 + t;
    }

    private static void FlushVanillaPrefabWaiters(VanillaPrefabSlot slot, GameObject prefab)
    {
        if (slot == null || slot.Waiters.Count == 0) return;
        var copy = slot.Waiters.ToArray();
        slot.Waiters.Clear();
        for (int i = 0; i < copy.Length; i++)
        {
            SafeInvokeGameObjectCallback(copy[i], prefab);
        }
    }

    private static void SafeInvokeGameObjectCallback(Action<GameObject> cb, GameObject go)
    {
        if (cb == null) return;
        try { cb(go); }
        catch (Exception ex) { DiagLog.SwallowOnce("HistoricalThumb.PrefabReadyCb", ex); }
    }

    private static void EnsureShellReflection()
    {
        if (_shellReflReady) return;
        _shellReflReady = true;
        try
        {
            _alType = GameInspector.FindTypeSafe("AssetLoader", "TheBazaar.AssetLoader");
            if (_alType != null)
            {
                _alSmallRefField = AccessTools.Field(_alType, "SmallCardUIAssetRef");
                _alMediumRefField = AccessTools.Field(_alType, "MediumCardUIAssetRef");
                _alLargeRefField = AccessTools.Field(_alType, "LargeCardUIAssetRef");
                _alSkillRefField = AccessTools.Field(_alType, "SkillUIAssetRef");
            }
            _previewBaseType = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewBase");
            if (_previewBaseType != null)
            {
                _pbTierFrameSoField = AccessTools.Field(_previewBaseType, "_cardTierFrameSO");
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.ShellRefl", ex);
        }
    }

    private static AssetReference ResolveVanillaCardUiAssetRef(HistoricalCardShellKind kind)
    {
        if (_alType == null) return null;
        try
        {
            object loader = ResolveAssetLoaderService();
            if (loader == null) return null;
            FieldInfo fi = kind switch
            {
                HistoricalCardShellKind.SmallItem => _alSmallRefField,
                HistoricalCardShellKind.MediumItem => _alMediumRefField,
                HistoricalCardShellKind.LargeItem => _alLargeRefField,
                HistoricalCardShellKind.Skill => _alSkillRefField,
                _ => _alMediumRefField,
            };
            return fi?.GetValue(loader) as AssetReference;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.ResolveShellRef", ex);
            return null;
        }
    }

    private static object ResolveAssetLoaderService()
    {
        if (_alType == null) return null;
        try
        {
            Type svcType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services", "Services");
            if (svcType != null)
            {
                var methods = svcType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == "Get" && methods[i].IsGenericMethodDefinition && methods[i].GetParameters().Length == 0)
                    {
                        object svc = methods[i].MakeGenericMethod(_alType).Invoke(null, null);
                        if (svc != null) return svc;
                        break;
                    }
                }
            }
            return UnityEngine.Object.FindFirstObjectByType(_alType, FindObjectsInactive.Include);
        }
        catch
        {
            return null;
        }
    }

    private static CardTierFrameSO ExtractTierFrameSoFromPrefab(GameObject prefab)
    {
        if (prefab == null || _previewBaseType == null || _pbTierFrameSoField == null) return null;
        try
        {
            Component comp = prefab.GetComponent(_previewBaseType);
            return comp != null ? (_pbTierFrameSoField.GetValue(comp) as CardTierFrameSO) : null;
        }
        catch
        {
            return null;
        }
    }

    private void EnsureDiskCacheInitializedOnMain()
    {
        if (_diskCacheInitAttempted) return;
        _diskCacheInitAttempted = true;
        InitDiskCacheDirectory();
    }

    // ── 公开契约方法（严格匹配 #19 签名）─────────────────────────────────────

    /// <summary>O(1) 同步查询内存缩略图 LRU，命中即刷新访问时钟，未命中返回 null。</summary>
    public Texture2D TryGetCachedThumb(string artKey)
    {
        if (string.IsNullOrWhiteSpace(artKey)) return null;
        if (_thumbCache.TryGetValue(artKey, out var entry))
        {
            if (entry.Texture != null)
            {
                entry.LastAccessTick = ++_accessClock;
                _statThumbMemHits++;
                return entry.Texture;
            }
            RemoveDeadThumbEntry(artKey, entry);
        }
        return null;
    }

    /// <summary>
    /// 请求网格 2D 缩略图：
    /// - 内存 LRU 命中立即同步回调（0ms）；
    /// - 未命中则按 ArtKey 合并请求并压入视口优先栈，由自休眠帧预算泵错峰加载；
    /// - 滚出视口时 isStillValid 返回 false，在启动 I/O 与回调交付前 O(1) 自动取消。
    /// </summary>
    public void RequestThumb(string artKey, bool isSkill, Action<Texture2D> onReady, Func<bool> isStillValid)
    {
        if (_disposed || onReady == null || string.IsNullOrWhiteSpace(artKey))
        {
            return;
        }
        if (string.Equals(artKey, "Invalid", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (isStillValid != null && !isStillValid())
        {
            _statThumbCancelled++;
            return;
        }

        // 重新进入活跃浏览态，取消关窗宽限排空计时
        _warmGraceDeadline = -1f;
        EnsureDiskCacheInitializedOnMain();

        // 1. L1 内存 LRU 零延迟直击
        Texture2D cached = TryGetCachedThumb(artKey);
        if (cached != null)
        {
            SafeInvokeThumbReady(onReady, cached);
            return;
        }

        // 2. L3-2 失败退避拦截（2s -> 6s -> 30s，最多重试 2 次）
        if (_failBackoffs.TryGetValue(artKey, out var backoff))
        {
            if (backoff.FailCount > MaxRetryFailCount || Time.unscaledTime < backoff.NextRetryTime)
            {
                return;
            }
        }

        long gen = _sessionGeneration;
        if (!_thumbWaiters.TryGetValue(artKey, out var waiters))
        {
            waiters = new List<WaiterRecord>(2);
            _thumbWaiters[artKey] = waiters;
        }
        waiters.Add(new WaiterRecord
        {
            Callback = onReady,
            IsStillValid = isStillValid,
            SessionGen = gen,
        });

        // 同键去重合并：若已排队或在途，仅挂载等待者即可
        if (!_queuedOrInFlightKeys.Add(artKey))
        {
            return;
        }

        _pendingThumbStack.Add(new PendingThumbRequest
        {
            ArtKey = artKey,
            IsSkill = isSkill,
            SessionGen = gen,
            IsStillValid = isStillValid,
        });

        EnsurePumpScheduled();
    }

    /// <summary>
    /// 右侧单实例主舞台专用高保真材质/贴图异步加载（独立 16 条 LRU，100% 绕过 AssetLoader._assetCache）。
    /// 调用方须在切卡或关窗时调用返回句柄的 Release() / Dispose()。
    /// </summary>
    public async Task<StageArtHandle> LoadStageMaterialAsync(string artKey, bool isSkill, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(artKey)
            || string.Equals(artKey, "Invalid", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        _warmGraceDeadline = -1f;
        string cacheKey = (isSkill ? "S:" : "I:") + artKey;

        // 1. 独立 16 条主舞台 LRU 命中（0ms）
        if (_stageCache.TryGetValue(cacheKey, out var existing) && !existing.Released
            && ((isSkill && existing.Texture != null) || (!isSkill && existing.Material != null)))
        {
            existing.LastAccessTick = ++_accessClock;
            existing.RefCount++;
            _statStageHits++;
            return CreateStageHandle(existing);
        }

        // 2. 同键并发合并
        if (!_stageInFlight.TryGetValue(cacheKey, out var loadTask))
        {
            loadTask = LoadStageEntryInternalAsync(cacheKey, artKey, isSkill);
            _stageInFlight[cacheKey] = loadTask;
        }

        StageEntry loaded;
        try
        {
            loaded = await loadTask;
        }
        finally
        {
            if (_stageInFlight.TryGetValue(cacheKey, out var cur) && ReferenceEquals(cur, loadTask))
            {
                _stageInFlight.Remove(cacheKey);
            }
        }

        if (loaded == null || loaded.Released || _disposed || ct.IsCancellationRequested)
        {
            return null;
        }

        loaded.LastAccessTick = ++_accessClock;
        loaded.RefCount++;
        return CreateStageHandle(loaded);
    }

    /// <summary>
    /// 接收网格滚动瞬时速度（px/s）：高速甩屏（>=2400 px/s）期间暂缓冷盘/Addressables 加载，
    /// 减速至 <1800 px/s 或停稳 60ms 后自动恢复，杜绝 1,909 卡猛拖触发加载风暴。
    /// </summary>
    public void NotifyScrollVelocity(float pxPerSec)
    {
        float absV = Mathf.Abs(pxPerSec);
        _lastScrollVelocityPx = absV;
        _lastVelocityTime = Time.unscaledTime;

        if (absV >= FlingDeferEnterVelocityPx)
        {
            _isFlingDeferred = true;
        }
        else if (_isFlingDeferred && absV < FlingDeferResumeVelocityPx)
        {
            _isFlingDeferred = false;
            if (_pendingThumbStack.Count > 0)
            {
                EnsurePumpScheduled();
            }
        }
    }

    /// <summary>
    /// 历史图鉴关闭时调用：
    /// - 立即取消未开始任务、释放英雄 Bundle 暂存句柄并置空在途等待；
    /// - 启动 15s 热重开宽限窗：立即分帧收缩至 64 张（UltraLow 32 张），15s 后按 8 贴图/帧 + 4 句柄/帧排空至零泄漏；
    /// - 绝不调用 Resources.UnloadUnusedAssets() 或 GC.Collect()，避免 STW 卡顿与局内粉卡。
    /// </summary>
    public void OnCompendiumClosed()
    {
        _sessionGeneration++;
        _isFlingDeferred = false;
        _pendingThumbStack.Clear();
        _thumbWaiters.Clear();
        _queuedOrInFlightKeys.Clear();

        // 立刻排空后台盘读完成但未提交的缓冲
        lock (_bgCommitLock)
        {
            _bgDiskReadyQueue.Clear();
        }

        // 立即释放未提交队列里可能挂着的 Addressables 句柄
        while (_commitQueue.Count > 0)
        {
            var job = _commitQueue.Dequeue();
            EnqueueHandleRelease(job.PrimaryHandle);
            EnqueueHandleRelease(job.SecondaryHandle);
        }

        // 立即释放 ≤ 2 个英雄包暂存窗句柄（不占任何后台 Bundle 引用）
        ReleaseAllStagingBucketsNow();

        // 收缩缩略图 LRU 至热重开水位，走 8 贴图/帧平滑销毁
        int warmCap = IsUltraLowProfile() ? WarmRetentionThumbCountUltraLow : WarmRetentionThumbCountBalanced;
        EvictThumbEntriesToLimit(warmCap, long.MaxValue, immediateDestroy: false);

        // 宽限期 15 秒后若仍未重开，平滑排空剩余全部缩略图与舞台 LRU 句柄
        _warmGraceDeadline = Time.unscaledTime + WarmReopenGraceSec;
        EnsurePumpScheduled();
    }

    /// <summary>插件热卸载/销毁时彻底同步回收全部自建贴图与 Addressables 句柄。</summary>
    public void DisposeAll()
    {
        _disposed = true;
        _sessionGeneration++;
        _warmGraceDeadline = -1f;
        _pendingThumbStack.Clear();
        _thumbWaiters.Clear();
        _queuedOrInFlightKeys.Clear();

        lock (_bgCommitLock)
        {
            _bgDiskReadyQueue.Clear();
        }

        while (_commitQueue.Count > 0)
        {
            var job = _commitQueue.Dequeue();
            ReleaseHandleSafe(job.PrimaryHandle);
            ReleaseHandleSafe(job.SecondaryHandle);
        }

        ReleaseAllStagingBucketsNow();

        foreach (var kv in _thumbCache)
        {
            if (kv.Value?.Texture != null)
            {
                try { UnityEngine.Object.Destroy(kv.Value.Texture); } catch { }
            }
        }
        _thumbCache.Clear();
        _thumbVramBytes = 0;

        while (_staggeredDestroyQueue.Count > 0)
        {
            var tex = _staggeredDestroyQueue.Dequeue();
            if (tex != null)
            {
                try { UnityEngine.Object.Destroy(tex); } catch { }
            }
        }

        foreach (var kv in _stageCache)
        {
            var e = kv.Value;
            if (e != null && !e.Released)
            {
                e.Released = true;
                ReleaseHandleSafe(e.SecondaryHandle);
                ReleaseHandleSafe(e.PrimaryHandle);
            }
        }
        _stageCache.Clear();
        _stageInFlight.Clear();

        while (_staggeredReleaseQueue.Count > 0)
        {
            ReleaseHandleSafe(_staggeredReleaseQueue.Dequeue());
        }

        ReleaseVanillaPrefabSlots(_tierFramePrefabs);
        ReleaseVanillaPrefabSlots(_shellPrefabs);

        if (_opaqueAlphaFillMat != null)
        {
            try { UnityEngine.Object.Destroy(_opaqueAlphaFillMat); } catch { }
            _opaqueAlphaFillMat = null;
        }
        _opaqueAlphaFillMatAttempted = false;

        _failBackoffs.Clear();
        _shaderSlotsCache.Clear();
        _addrLocateCache.Clear();
    }

    private void ReleaseVanillaPrefabSlots(VanillaPrefabSlot[] slots)
    {
        if (slots == null) return;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            if (s == null) continue;
            s.Waiters.Clear();
            s.Prefab = null;
            s.TierFrameSO = null;
            s.IsLoading = false;
            if (s.HasHandle)
            {
                ReleaseHandleSafe((AsyncOperationHandle)s.Handle);
                s.HasHandle = false;
            }
        }
    }

    public void Dispose() => DisposeAll();

    /// <summary>输出可供 scrollbench / 诊断面板展示的定量性能摘要。</summary>
    public string GetPerfSummary()
    {
        double vramMb = _thumbVramBytes / (1024.0 * 1024.0);
        int loadedShells = 0;
        for (int i = 0; i < _shellPrefabs.Length; i++)
            if (_shellPrefabs[i]?.Prefab != null) loadedShells++;
        int loadedFrames = 0;
        for (int i = 0; i < _tierFramePrefabs.Length; i++)
            if (_tierFramePrefabs[i]?.Prefab != null) loadedFrames++;

        return string.Format(
            CultureInfo.InvariantCulture,
            "ThumbLRU={0}/{1} ({2:F1}MB) | StageLRU={3}/{4} | StagingBundles={5}/{6} | VanillaUI(Shell={16}/4,Frame={17}/20) | Hits(Mem={7},Disk={8},Cold={9},Cancel={10},Fb={11}) | Handles(+{12}/-{13}) | PeakCommit={14:F2}ms | ItemAlphaMin={15}",
            _thumbCache.Count,
            GetMaxThumbEntries(),
            vramMb,
            _stageCache.Count,
            StageMaterialLruCapacity,
            _stagingBuckets.Count,
            MaxStagedHeroBuckets,
            _statThumbMemHits,
            _statThumbDiskHits,
            _statThumbColdBakes,
            _statThumbCancelled,
            _statThumbFallbacks,
            _statHandlesAcquired,
            _statHandlesReleased,
            _statPeakCommitMs,
            _statLastItemAlphaMin,
            loadedShells,
            loadedFrames);
    }

    // ── 自休眠主线程帧预算泵（队列空即停转，0 Update 轮询）───────────────────

    private void EnsurePumpScheduled()
    {
        if (_disposed || _pumpScheduled) return;
        _pumpScheduled = true;
        MainThreadDispatcher.EnqueueNextFrame(TickPumpOnMain);
    }

    private void TickPumpOnMain()
    {
        _pumpScheduled = false;
        if (_disposed) return;

        long frameStartTs = Stopwatch.GetTimestamp();
        float now = Time.unscaledTime;

        // 1. 转移后台盘读完成任务到主线程提交队列
        DrainBgDiskQueueToMain();

        // 2. 检查甩屏是否已停稳（60ms 无高速事件自动解除暂缓）
        if (_isFlingDeferred && (now - _lastVelocityTime >= FlingSettleDelaySec || _lastScrollVelocityPx < FlingDeferResumeVelocityPx))
        {
            _isFlingDeferred = false;
        }

        // 3. 分帧提交已就绪缩略图（≤ 3 张 且 ≤ 2.0 ms，至少处理 1 张防饿死）
        int committed = 0;
        while (_commitQueue.Count > 0)
        {
            var job = _commitQueue.Dequeue();
            ProcessCommitJobOnMain(job);
            committed++;

            double elapsedMs = ElapsedMsSince(frameStartTs);
            if (elapsedMs > _statPeakCommitMs) _statPeakCommitMs = elapsedMs;
            if (committed >= MaxCommitsPerFrame || elapsedMs >= MaxFrameCommitBudgetMs)
            {
                break;
            }
        }

        // 4. 在未处于高速甩屏态且剩余帧预算充裕时，按 LIFO（视口优先）发射新任务
        if (!_isFlingDeferred && _pendingThumbStack.Count > 0 && ElapsedMsSince(frameStartTs) < MaxFrameCommitBudgetMs)
        {
            DispatchPendingThumbRequests(frameStartTs);
        }

        // 5. 检查英雄 Bundle 2.5s 空闲暂存窗过期释放
        ExpireIdleStagingBuckets(now);

        // 6. 检查关窗 15s 宽限期到期全量排空
        if (_warmGraceDeadline > 0f && now >= _warmGraceDeadline)
        {
            _warmGraceDeadline = -1f;
            EvictThumbEntriesToLimit(0, 0, immediateDestroy: false);
            EvictStageEntriesToLimit(0);
        }

        // 7. 分帧执行贴图销毁（≤ 8/帧）与 Addressables 句柄释放（≤ 4/帧）
        int destroyed = 0;
        while (destroyed < DestroyThumbsPerFrame && _staggeredDestroyQueue.Count > 0)
        {
            var tex = _staggeredDestroyQueue.Dequeue();
            if (tex != null)
            {
                try { UnityEngine.Object.Destroy(tex); } catch { }
            }
            destroyed++;
        }

        int released = 0;
        while (released < ReleaseHandlesPerFrame && _staggeredReleaseQueue.Count > 0)
        {
            ReleaseHandleSafe(_staggeredReleaseQueue.Dequeue());
            released++;
        }

        // 8. 仅当仍有挂起工作或计时器时才预约下一帧；否则彻底自休眠（0 CPU）
        if (HasPendingPumpWork())
        {
            EnsurePumpScheduled();
        }
    }

    private bool HasPendingPumpWork()
    {
        if (_pendingThumbStack.Count > 0
            || _commitQueue.Count > 0
            || _staggeredDestroyQueue.Count > 0
            || _staggeredReleaseQueue.Count > 0
            || _stagingBuckets.Count > 0
            || _warmGraceDeadline > 0f
            || _activeAddressablesExtractions > 0)
        {
            return true;
        }

        lock (_bgCommitLock)
        {
            return _bgDiskReadyQueue.Count > 0;
        }
    }

    private void DispatchPendingThumbRequests(long frameStartTs)
    {
        int diskLaunched = 0;
        int coldLaunched = 0;

        while (_pendingThumbStack.Count > 0)
        {
            if (diskLaunched >= MaxDiskLaunchesPerFrame && coldLaunched >= MaxColdLaunchesPerFrame)
            {
                break;
            }
            if (ElapsedMsSince(frameStartTs) >= MaxFrameCommitBudgetMs)
            {
                break;
            }

            // LIFO：优先消费刚滚入视口的卡牌，避免先加载 200ms 前早已滚出的旧行
            int lastIdx = _pendingThumbStack.Count - 1;
            PendingThumbRequest req = _pendingThumbStack[lastIdx];
            _pendingThumbStack.RemoveAt(lastIdx);

            if (req.SessionGen != _sessionGeneration || !HasAnyValidWaiter(req.ArtKey, req.SessionGen))
            {
                DropDeadThumbRequest(req.ArtKey);
                _statThumbCancelled++;
                continue;
            }

            // 二次查 L1 内存（可能在等待期间已由其他路径填好）
            Texture2D hit = TryGetCachedThumb(req.ArtKey);
            if (hit != null)
            {
                CompleteThumbWaiters(req.ArtKey, hit, req.SessionGen);
                continue;
            }

            // 优先走磁盘微缩缓存通道（0 英雄 Bundle 挂载）
            string diskPath = TryGetExistingDiskThumbPath(req.ArtKey, req.IsSkill);
            if (diskPath != null)
            {
                if (diskLaunched >= MaxDiskLaunchesPerFrame)
                {
                    // 放回队首下帧再发
                    _pendingThumbStack.Insert(0, req);
                    break;
                }
                diskLaunched++;
                LaunchDiskThumbReadBackground(req.ArtKey, req.IsSkill, req.SessionGen, diskPath);
                continue;
            }

            // 冷提取走独立 Addressables 通道（并发上限 4，单帧新发 ≤ 2）
            if (coldLaunched >= MaxColdLaunchesPerFrame || _activeAddressablesExtractions >= MaxConcurrentAddressablesExtractions)
            {
                _pendingThumbStack.Insert(0, req);
                break;
            }

            coldLaunched++;
            LaunchColdAddressablesThumbExtraction(req.ArtKey, req.IsSkill, req.SessionGen);
        }
    }

    // ── 通道 A：磁盘微缩图异步读取 ────────────────────────────────────────────

    private void LaunchDiskThumbReadBackground(string artKey, bool isSkill, long gen, string diskPath)
    {
        _ = Task.Run(() =>
        {
            byte[] bytes = null;
            try
            {
                if (File.Exists(diskPath))
                {
                    bytes = File.ReadAllBytes(diskPath);
                    if (bytes != null && bytes.Length < 16)
                    {
                        bytes = null;
                    }
                }
            }
            catch
            {
                bytes = null;
            }

            lock (_bgCommitLock)
            {
                _bgDiskReadyQueue.Enqueue(new PendingCommitJob
                {
                    ArtKey = artKey,
                    IsSkill = isSkill,
                    SessionGen = gen,
                    DiskBytes = bytes,
                });
            }
            MainThreadDispatcher.EnqueueNextFrame(EnsurePumpScheduled);
        });
    }

    private void DrainBgDiskQueueToMain()
    {
        lock (_bgCommitLock)
        {
            while (_bgDiskReadyQueue.Count > 0)
            {
                _commitQueue.Enqueue(_bgDiskReadyQueue.Dequeue());
            }
        }
    }

    // ── 通道 B：冷 Addressables 独立提取（零 AssetLoader._assetCache 污染）────

    private void LaunchColdAddressablesThumbExtraction(string artKey, bool isSkill, long gen)
    {
        Type expectedType = isSkill ? typeof(Texture) : typeof(CardAssetDataSO);
        if (!DoesAddressableKeyExist(artKey, expectedType))
        {
            // 0 Addressables_Error：Catalog 中不存在该地址，直接记负缓存并结束等待
            RecordArtFailure(artKey, permanent: true);
            CompleteThumbWaiters(artKey, null, gen);
            return;
        }

        _activeAddressablesExtractions++;

        if (isSkill)
        {
            AsyncOperationHandle<Texture> texHandle = default;
            try
            {
                texHandle = Addressables.LoadAssetAsync<Texture>(artKey);
                _statHandlesAcquired++;
            }
            catch (Exception ex)
            {
                _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
                DiagLog.SwallowOnce("HistoricalThumb.SkillLoad", ex);
                RecordArtFailure(artKey, permanent: false);
                CompleteThumbWaiters(artKey, null, gen);
                return;
            }

            texHandle.Completed += h =>
            {
                AsyncOperationHandle rawH = h;
                MainThreadDispatcher.Enqueue(() =>
                {
                    _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
                    if (_disposed || gen != _sessionGeneration || !HasAnyValidWaiter(artKey, gen))
                    {
                        ReleaseHandleSafe(rawH);
                        DropDeadThumbRequest(artKey);
                        _statThumbCancelled++;
                        return;
                    }

                    if (h.Status != AsyncOperationStatus.Succeeded || h.Result == null)
                    {
                        ReleaseHandleSafe(rawH);
                        RecordArtFailure(artKey, permanent: false);
                        CompleteThumbWaiters(artKey, null, gen);
                        return;
                    }

                    _commitQueue.Enqueue(new PendingCommitJob
                    {
                        ArtKey = artKey,
                        IsSkill = true,
                        SessionGen = gen,
                        SourceGpuTex = h.Result,
                        HeroBucket = "SKILLS",
                        PrimaryHandle = rawH,
                    });
                    EnsurePumpScheduled();
                });
            };
            return;
        }

        // 物品两跳加载：ArtKey -> CardAssetDataSO -> cardMaterialReference -> Material
        AsyncOperationHandle<CardAssetDataSO> soHandle = default;
        try
        {
            soHandle = Addressables.LoadAssetAsync<CardAssetDataSO>(artKey);
            _statHandlesAcquired++;
        }
        catch (Exception ex)
        {
            _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
            DiagLog.SwallowOnce("HistoricalThumb.ItemSoLoad", ex);
            RecordArtFailure(artKey, permanent: false);
            CompleteThumbWaiters(artKey, null, gen);
            return;
        }

        soHandle.Completed += hSo =>
        {
            AsyncOperationHandle rawSo = hSo;
            MainThreadDispatcher.Enqueue(() =>
            {
                if (_disposed || gen != _sessionGeneration || !HasAnyValidWaiter(artKey, gen))
                {
                    _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
                    ReleaseHandleSafe(rawSo);
                    DropDeadThumbRequest(artKey);
                    _statThumbCancelled++;
                    return;
                }

                CardAssetDataSO so = hSo.Status == AsyncOperationStatus.Succeeded ? hSo.Result : null;
                if (so == null || so.cardMaterialReference == null || !so.cardMaterialReference.RuntimeKeyIsValid())
                {
                    _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
                    ReleaseHandleSafe(rawSo);
                    RecordArtFailure(artKey, permanent: so != null);
                    CompleteThumbWaiters(artKey, null, gen);
                    return;
                }

                AsyncOperationHandle<Material> matHandle = default;
                try
                {
                    matHandle = Addressables.LoadAssetAsync<Material>(so.cardMaterialReference);
                    _statHandlesAcquired++;
                }
                catch (Exception ex)
                {
                    _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
                    DiagLog.SwallowOnce("HistoricalThumb.ItemMatLoad", ex);
                    ReleaseHandleSafe(rawSo);
                    RecordArtFailure(artKey, permanent: false);
                    CompleteThumbWaiters(artKey, null, gen);
                    return;
                }

                matHandle.Completed += hMat =>
                {
                    AsyncOperationHandle rawMat = hMat;
                    MainThreadDispatcher.Enqueue(() =>
                    {
                        _activeAddressablesExtractions = Math.Max(0, _activeAddressablesExtractions - 1);
                        if (_disposed || gen != _sessionGeneration || !HasAnyValidWaiter(artKey, gen))
                        {
                            ReleaseHandleSafe(rawMat);
                            ReleaseHandleSafe(rawSo);
                            DropDeadThumbRequest(artKey);
                            _statThumbCancelled++;
                            return;
                        }

                        Material mat = hMat.Status == AsyncOperationStatus.Succeeded ? hMat.Result : null;
                        Texture primaryTex = mat != null ? TryExtractPrimaryArtTexture(mat) : null;
                        if (primaryTex == null)
                        {
                            ReleaseHandleSafe(rawMat);
                            ReleaseHandleSafe(rawSo);
                            RecordArtFailure(artKey, permanent: false);
                            CompleteThumbWaiters(artKey, null, gen);
                            return;
                        }

                        string bucket = InferHeroBucket(mat.name, so.name);
                        _commitQueue.Enqueue(new PendingCommitJob
                        {
                            ArtKey = artKey,
                            IsSkill = false,
                            SessionGen = gen,
                            SourceGpuTex = primaryTex,
                            HeroBucket = bucket,
                            PrimaryHandle = rawSo,
                            SecondaryHandle = rawMat,
                        });
                        EnsurePumpScheduled();
                    });
                };
            });
        };
    }

    // ── 主线程单帧提交（磁盘解码 或 GPU CopyTexture 零停顿降采样）─────────────

    private void ProcessCommitJobOnMain(PendingCommitJob job)
    {
        if (job == null) return;

        if (_disposed || job.SessionGen != _sessionGeneration)
        {
            EnqueueHandleRelease(job.SecondaryHandle);
            EnqueueHandleRelease(job.PrimaryHandle);
            DropDeadThumbRequest(job.ArtKey);
            return;
        }

        // 1. 磁盘缓存命中提交分支
        if (job.SourceGpuTex == null)
        {
            if (job.DiskBytes == null || job.DiskBytes.Length < 16)
            {
                // 磁盘文件损坏或读取失败：平滑降级转走冷 Addressables 提取
                if (HasAnyValidWaiter(job.ArtKey, job.SessionGen))
                {
                    LaunchColdAddressablesThumbExtraction(job.ArtKey, job.IsSkill, job.SessionGen);
                }
                else
                {
                    DropDeadThumbRequest(job.ArtKey);
                }
                return;
            }

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = "HistThumbDisk_" + ShortKey(job.ArtKey),
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };

            bool ok = false;
            try
            {
                ok = ImageConversion.LoadImage(tex, job.DiskBytes, markNonReadable: true);
            }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("HistoricalThumb.LoadDiskImage", ex);
            }

            if (!ok || tex.width < 8 || tex.height < 8)
            {
                UnityEngine.Object.Destroy(tex);
                if (HasAnyValidWaiter(job.ArtKey, job.SessionGen))
                {
                    LaunchColdAddressablesThumbExtraction(job.ArtKey, job.IsSkill, job.SessionGen);
                }
                else
                {
                    DropDeadThumbRequest(job.ArtKey);
                }
                return;
            }

            RegisterThumbEntry(job.ArtKey, tex);
            _statThumbDiskHits++;
            CompleteThumbWaiters(job.ArtKey, tex, job.SessionGen);
            return;
        }

        // 2. GPU 降采样烘焙分支（物品卡强制不透明 Alpha=1.0 + D3D11 正向行序对齐）
        Texture2D baked = null;
        bool usedCopyTexture = false;
        try
        {
            baked = BakeThumbTextureOnMain(job.SourceGpuTex, job.IsSkill, job.ArtKey, out usedCopyTexture);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.BakeGpu", ex);
            baked = null;
        }

        // 无论烘焙成败，源 Addressables 句柄立即移入 ≤ 2 英雄包短期暂存窗（或释放），绝不长驻
        StageOrReleaseExtractionHandles(job.HeroBucket, job.PrimaryHandle, job.SecondaryHandle);

        if (baked == null)
        {
            RecordArtFailure(job.ArtKey, permanent: false);
            CompleteThumbWaiters(job.ArtKey, null, job.SessionGen);
            return;
        }

        ThumbEntry entry = RegisterThumbEntry(job.ArtKey, baked);
        _statThumbColdBakes++;
        if (!usedCopyTexture) _statThumbFallbacks++;

        // 异步回写磁盘缓存（直接对持有租约的 thumbTex 发起 AsyncGPUReadback，0 临时 RT 拖留）
        if (entry != null && _diskCacheReady && SystemInfo.supportsAsyncGPUReadback)
        {
            TryScheduleAsyncDiskWriteback(entry, job.ArtKey, job.IsSkill);
        }

        CompleteThumbWaiters(job.ArtKey, baked, job.SessionGen);
    }

    /// <summary>
    /// 唯一安全 GPU 缩略图降采样与不透明 Alpha 合成实现：
    /// 1. Graphics.Blit(srcTex, rt)（不叠加额外手动 Y 翻转）由 Unity 渲染管线自动对齐 RT 与 D3D11 Texture2D
    ///    底行优先内存布局，确保 VRAM CopyTexture 渲染与 AsyncGPUReadback->EncodeArrayToJPG/PNG 落盘双双正向；
    /// 2. 原版物品卡 _MainTex (CF_*_D) 的 RGB 为完整插画而 Alpha 通道存特效/发光遮罩（大面积为 0），
    ///    直接给 UI RawImage 会透出深黑底仅留局部碎片：因此对物品卡追加一步内置 UI/Default (ColorMask=Alpha)
    ///    GPU 通道覆写将 Alpha 恒置 1.0（硬件屏蔽 RGB 不被改动，0 外部 Shader 依赖，~0.02ms 零停顿）；
    /// 3. 主路走 rt.graphicsFormat 强对齐 Texture2D + Graphics.CopyTexture 零停顿拷贝；
    ///    兜底路（不支持 RTToTexture 或 GPU Alpha 写通道不可用）走 ReadPixels + 强制像素 a=255 后 Apply。
    /// </summary>
    private Texture2D BakeThumbTextureOnMain(Texture srcTex, bool isSkill, string artKey, out bool usedCopyTexture)
    {
        usedCopyTexture = false;
        if (srcTex == null || srcTex.width <= 0 || srcTex.height <= 0) return null;

        float scale = Math.Min((float)MaxThumbEdgePx / srcTex.width, (float)MaxThumbEdgePx / srcTex.height);
        if (scale > 1f) scale = 1f;
        int dstW = Mathf.Clamp((Mathf.RoundToInt(srcTex.width * scale) + 3) & ~3, MinThumbEdgePx, MaxThumbEdgePx);
        int dstH = Mathf.Clamp((Mathf.RoundToInt(srcTex.height * scale) + 3) & ~3, MinThumbEdgePx, MaxThumbEdgePx);

        RenderTexture prevActive = RenderTexture.active;
        RenderTexture rt = null;
        try
        {
            try
            {
                var desc = new RenderTextureDescriptor(dstW, dstH, GraphicsFormat.R8G8B8A8_SRGB, 0)
                {
                    sRGB = true,
                    useMipMap = false,
                    autoGenerateMips = false,
                    msaaSamples = 1,
                };
                rt = RenderTexture.GetTemporary(desc);
            }
            catch
            {
                rt = RenderTexture.GetTemporary(dstW, dstH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            }

            if (rt == null) return null;
            rt.wrapMode = TextureWrapMode.Clamp;
            rt.filterMode = FilterMode.Bilinear;

            // Step 1: 完整拷贝源图 RGB 与缩放到 256px RT（不手动翻 Y，与 StashAssetDataSO/CardTextureCache 同源正向）
            Graphics.Blit(srcTex, rt);

            // Step 2: 物品卡强制将 Alpha 通道置为 1.0（技能卡保留原 Alpha）
            bool itemAlphaReadyOnGpu = isSkill;
            if (!isSkill && !_forceCpuAlphaFallback)
            {
                Material alphaMat = GetOrCreateOpaqueAlphaFillMaterial();
                itemAlphaReadyOnGpu = TryFillOpaqueAlphaOnMain(rt, alphaMat);
            }

            bool canCopy = (SystemInfo.copyTextureSupport & CopyTextureSupport.RTToTexture) != 0
                && itemAlphaReadyOnGpu;
            if (canCopy)
            {
                GraphicsFormat rtFmt = rt.graphicsFormat;
                var thumb = new Texture2D(dstW, dstH, rtFmt, TextureCreationFlags.None)
                {
                    name = "HistThumb_" + ShortKey(artKey),
                    hideFlags = HideFlags.HideAndDontSave,
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                };
                Graphics.CopyTexture(rt, 0, 0, thumb, 0, 0);
                usedCopyTexture = true;
                return thumb;
            }

            // 兜底路径：ReadPixels + 物品卡 CPU 强制 a=255（确保极端驱动下 0 黑底碎片）
            RenderTexture.active = rt;
            var thumbFallback = new Texture2D(dstW, dstH, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = "HistThumbFb_" + ShortKey(artKey),
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            thumbFallback.ReadPixels(new Rect(0, 0, dstW, dstH), 0, 0);
            if (!isSkill && !itemAlphaReadyOnGpu)
            {
                Color32[] pixels = thumbFallback.GetPixels32();
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i].a = 255;
                }
                thumbFallback.SetPixels32(pixels);
            }
            thumbFallback.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            return thumbFallback;
        }
        finally
        {
            RenderTexture.active = prevActive;
            if (rt != null)
            {
                RenderTexture.ReleaseTemporary(rt);
            }
        }
    }

    private Material GetOrCreateOpaqueAlphaFillMaterial()
    {
        if (_opaqueAlphaFillMat != null) return _opaqueAlphaFillMat;
        if (_opaqueAlphaFillMatAttempted) return null;
        _opaqueAlphaFillMatAttempted = true;

        try
        {
            Shader uiShader = Shader.Find("UI/Default") ?? Shader.Find("Hidden/UI/Default (SoftMaskable)");
            if (uiShader == null) return null;

            var mat = new Material(uiShader)
            {
                name = "HistThumbOpaqueAlphaFill",
                hideFlags = HideFlags.HideAndDontSave,
            };
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
            if (mat.HasProperty("_ColorMask")) mat.SetFloat("_ColorMask", (float)ColorWriteMask.Alpha);
            if (mat.HasProperty("_StencilComp")) mat.SetFloat("_StencilComp", (float)CompareFunction.Always);
            if (mat.HasProperty("_Stencil")) mat.SetFloat("_Stencil", 0f);
            if (mat.HasProperty("_StencilOp")) mat.SetFloat("_StencilOp", (float)StencilOp.Keep);
            if (mat.HasProperty("_StencilWriteMask")) mat.SetFloat("_StencilWriteMask", 0f);
            if (mat.HasProperty("_StencilReadMask")) mat.SetFloat("_StencilReadMask", 255f);
            if (mat.HasProperty("_UseUIAlphaClip")) mat.SetFloat("_UseUIAlphaClip", 0f);
            if (mat.HasProperty("_ClipRect")) mat.SetVector("_ClipRect", new Vector4(-100000f, -100000f, 100000f, 100000f));
            mat.DisableKeyword("UNITY_UI_CLIP_RECT");
            mat.DisableKeyword("UNITY_UI_ALPHACLIP");
            _opaqueAlphaFillMat = mat;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.AlphaFillMat", ex);
            _opaqueAlphaFillMat = null;
        }
        return _opaqueAlphaFillMat;
    }

    private static bool TryFillOpaqueAlphaOnMain(RenderTexture rt, Material alphaFillMat)
    {
        if (rt == null || alphaFillMat == null) return false;
        try
        {
            RenderTexture.active = rt;
            alphaFillMat.SetTexture(MainTexPropId, Texture2D.whiteTexture);
            GL.PushMatrix();
            try
            {
                GL.LoadOrtho();
                if (!alphaFillMat.SetPass(0))
                {
                    return false;
                }
                GL.Begin(GL.TRIANGLES);
                GL.Color(Color.white);
                GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0.1f);
                GL.TexCoord2(1f, 0f); GL.Vertex3(1f, 0f, 0.1f);
                GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0.1f);
                GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0.1f);
                GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0.1f);
                GL.TexCoord2(0f, 1f); GL.Vertex3(0f, 1f, 0.1f);
                GL.End();
                return true;
            }
            finally
            {
                GL.PopMatrix();
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.AlphaFillDraw", ex);
            return false;
        }
    }

    private void TryScheduleAsyncDiskWriteback(ThumbEntry entry, string artKey, bool isSkill)
    {
        if (entry == null || entry.Texture == null) return;
        if (Volatile.Read(ref _pendingDiskWriteCount) >= MaxPendingDiskWrites) return;

        string targetPath = BuildDiskThumbPath(artKey, isSkill);
        if (string.IsNullOrEmpty(targetPath) || File.Exists(targetPath)) return;

        int w = entry.Texture.width;
        int h = entry.Texture.height;
        entry.RefCount++; // 租约保护：读回结束前禁止 LRU 销毁该 Texture2D
        Interlocked.Increment(ref _pendingDiskWriteCount);

        try
        {
            AsyncGPUReadback.Request(entry.Texture, 0, GraphicsFormat.R8G8B8A8_SRGB, req =>
            {
                try
                {
                    if (_disposed || req.hasError)
                    {
                        Interlocked.Decrement(ref _pendingDiskWriteCount);
                        return;
                    }

                    byte[] rawCopy = req.GetData<byte>(0).ToArray();
                    if (rawCopy == null || rawCopy.Length < w * h * 4)
                    {
                        Interlocked.Decrement(ref _pendingDiskWriteCount);
                        return;
                    }

                    // 物品卡 Alpha 完整性抽样自检：若极端驱动忽略 UI/Default ColorMask=Alpha，立即切 CPU a=255 兜底
                    if (!isSkill && rawCopy.Length >= 16)
                    {
                        int centerIdx = ((h / 2) * w + (w / 2)) * 4 + 3;
                        int lastIdx = (w * h - 1) * 4 + 3;
                        int aMin = Math.Min(rawCopy[3], Math.Min(rawCopy[Math.Min(centerIdx, rawCopy.Length - 1)], rawCopy[Math.Min(lastIdx, rawCopy.Length - 1)]));
                        if (_statLastItemAlphaMin < 0 || aMin < _statLastItemAlphaMin)
                        {
                            _statLastItemAlphaMin = aMin;
                        }
                        if (aMin < 250 && !_forceCpuAlphaFallback)
                        {
                            _forceCpuAlphaFallback = true;
                            BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalThumb] 检测到 GPU Alpha 写通道未生效 (alpha={aMin})，自动切换 CPU 不透明 Alpha 兜底。");
                        }
                    }

                    _ = Task.Run(() =>
                    {
                        try
                        {
                            byte[] encoded = isSkill
                                ? ImageConversion.EncodeArrayToPNG(rawCopy, GraphicsFormat.R8G8B8A8_SRGB, (uint)w, (uint)h, 0)
                                : ImageConversion.EncodeArrayToJPG(rawCopy, GraphicsFormat.R8G8B8A8_SRGB, (uint)w, (uint)h, 0, 82);
                            if (encoded != null && encoded.Length >= 32)
                            {
                                string tmp = targetPath + ".tmp";
                                File.WriteAllBytes(tmp, encoded);
                                if (File.Exists(targetPath))
                                {
                                    File.Delete(targetPath);
                                }
                                File.Move(tmp, targetPath);
                                MaybePruneDiskCacheBackground();
                            }
                        }
                        catch (Exception ex)
                        {
                            DiagLog.SwallowOnce("HistoricalThumb.DiskWrite", ex);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _pendingDiskWriteCount);
                        }
                    });
                }
                catch (Exception ex)
                {
                    Interlocked.Decrement(ref _pendingDiskWriteCount);
                    DiagLog.SwallowOnce("HistoricalThumb.ReadbackCb", ex);
                }
                finally
                {
                    if (entry.RefCount > 0) entry.RefCount--;
                }
            });
        }
        catch (Exception ex)
        {
            if (entry.RefCount > 0) entry.RefCount--;
            Interlocked.Decrement(ref _pendingDiskWriteCount);
            DiagLog.SwallowOnce("HistoricalThumb.ReadbackReq", ex);
        }
    }

    // ── 主舞台独立 16 条材质 LRU 实现 ────────────────────────────────────────

    private async Task<StageEntry> LoadStageEntryInternalAsync(string cacheKey, string artKey, bool isSkill)
    {
        Type expectedType = isSkill ? typeof(Texture) : typeof(CardAssetDataSO);
        if (!DoesAddressableKeyExist(artKey, expectedType))
        {
            return null;
        }

        if (isSkill)
        {
            AsyncOperationHandle<Texture> texHandle = default;
            try
            {
                texHandle = Addressables.LoadAssetAsync<Texture>(artKey);
                _statHandlesAcquired++;
                await texHandle.Task;
                if (_disposed || texHandle.Status != AsyncOperationStatus.Succeeded || texHandle.Result == null)
                {
                    ReleaseHandleSafe((AsyncOperationHandle)texHandle);
                    return null;
                }

                var entry = new StageEntry
                {
                    CacheKey = cacheKey,
                    ArtKey = artKey,
                    IsSkill = true,
                    Material = null,
                    Texture = texHandle.Result,
                    PrimaryHandle = (AsyncOperationHandle)texHandle,
                    LastAccessTick = ++_accessClock,
                };
                RegisterStageEntry(entry);
                _statStageLoads++;
                return entry;
            }
            catch (Exception ex)
            {
                ReleaseHandleSafe((AsyncOperationHandle)texHandle);
                DiagLog.SwallowOnce("HistoricalStage.LoadSkill", ex);
                return null;
            }
        }

        AsyncOperationHandle<CardAssetDataSO> soHandle = default;
        AsyncOperationHandle<Material> matHandle = default;
        try
        {
            soHandle = Addressables.LoadAssetAsync<CardAssetDataSO>(artKey);
            _statHandlesAcquired++;
            await soHandle.Task;
            if (_disposed || soHandle.Status != AsyncOperationStatus.Succeeded || soHandle.Result == null
                || soHandle.Result.cardMaterialReference == null || !soHandle.Result.cardMaterialReference.RuntimeKeyIsValid())
            {
                ReleaseHandleSafe((AsyncOperationHandle)soHandle);
                return null;
            }

            matHandle = Addressables.LoadAssetAsync<Material>(soHandle.Result.cardMaterialReference);
            _statHandlesAcquired++;
            await matHandle.Task;
            if (_disposed || matHandle.Status != AsyncOperationStatus.Succeeded || matHandle.Result == null)
            {
                ReleaseHandleSafe((AsyncOperationHandle)matHandle);
                ReleaseHandleSafe((AsyncOperationHandle)soHandle);
                return null;
            }

            Texture primaryTex = TryExtractPrimaryArtTexture(matHandle.Result);
            var entry = new StageEntry
            {
                CacheKey = cacheKey,
                ArtKey = artKey,
                IsSkill = false,
                Material = matHandle.Result,
                Texture = primaryTex,
                PrimaryHandle = (AsyncOperationHandle)soHandle,
                SecondaryHandle = (AsyncOperationHandle)matHandle,
                LastAccessTick = ++_accessClock,
            };
            RegisterStageEntry(entry);
            _statStageLoads++;
            return entry;
        }
        catch (Exception ex)
        {
            ReleaseHandleSafe((AsyncOperationHandle)matHandle);
            ReleaseHandleSafe((AsyncOperationHandle)soHandle);
            DiagLog.SwallowOnce("HistoricalStage.LoadItem", ex);
            return null;
        }
    }

    private void RegisterStageEntry(StageEntry entry)
    {
        if (_stageCache.TryGetValue(entry.CacheKey, out var old) && !ReferenceEquals(old, entry))
        {
            if (old.RefCount <= 0 && !old.Released)
            {
                old.Released = true;
                EnqueueHandleRelease(old.SecondaryHandle);
                EnqueueHandleRelease(old.PrimaryHandle);
            }
        }
        _stageCache[entry.CacheKey] = entry;
        if (_stageCache.Count > StageMaterialLruCapacity)
        {
            EvictStageEntriesToLimit(StageMaterialLruCapacity);
        }
    }

    private StageArtHandle CreateStageHandle(StageEntry entry)
    {
        return new StageArtHandle(
            entry.ArtKey,
            entry.IsSkill,
            entry.Material,
            entry.Texture,
            () =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (entry.RefCount > 0) entry.RefCount--;
                    if (_stageCache.Count > StageMaterialLruCapacity)
                    {
                        EvictStageEntriesToLimit(StageMaterialLruCapacity);
                    }
                });
            });
    }

    private void EvictStageEntriesToLimit(int maxCount)
    {
        if (_stageCache.Count <= maxCount) return;

        _evictStageScratch.Clear();
        foreach (var kv in _stageCache)
        {
            if (kv.Value != null && kv.Value.RefCount <= 0)
            {
                _evictStageScratch.Add(kv.Value);
            }
        }
        if (_evictStageScratch.Count == 0) return;

        _evictStageScratch.Sort((a, b) => a.LastAccessTick.CompareTo(b.LastAccessTick));
        for (int i = 0; i < _evictStageScratch.Count && _stageCache.Count > maxCount; i++)
        {
            var victim = _evictStageScratch[i];
            _stageCache.Remove(victim.CacheKey);
            if (!victim.Released)
            {
                victim.Released = true;
                EnqueueHandleRelease(victim.SecondaryHandle);
                EnqueueHandleRelease(victim.PrimaryHandle);
            }
        }
        _evictStageScratch.Clear();
        EnsurePumpScheduled();
    }

    // ── 缩略图 LRU 注册与淘汰 ─────────────────────────────────────────────────

    private ThumbEntry RegisterThumbEntry(string artKey, Texture2D tex)
    {
        long estBytes = (long)tex.width * tex.height * 4L;
        if (_thumbCache.TryGetValue(artKey, out var prev))
        {
            RemoveDeadThumbEntry(artKey, prev);
        }

        var entry = new ThumbEntry
        {
            ArtKey = artKey,
            Texture = tex,
            EstimatedBytes = estBytes,
            RefCount = 0,
            LastAccessTick = ++_accessClock,
        };
        _thumbCache[artKey] = entry;
        _thumbVramBytes += estBytes;
        _failBackoffs.Remove(artKey);

        int maxEntries = GetMaxThumbEntries();
        long maxBytes = GetMaxThumbVramBytes();
        if (_thumbCache.Count > maxEntries || _thumbVramBytes > maxBytes)
        {
            EvictThumbEntriesToLimit(maxEntries, maxBytes, immediateDestroy: false);
        }
        return entry;
    }

    private void RemoveDeadThumbEntry(string artKey, ThumbEntry entry)
    {
        _thumbCache.Remove(artKey);
        if (entry != null)
        {
            _thumbVramBytes = Math.Max(0L, _thumbVramBytes - entry.EstimatedBytes);
            if (entry.Texture != null)
            {
                _staggeredDestroyQueue.Enqueue(entry.Texture);
                entry.Texture = null;
                EnsurePumpScheduled();
            }
        }
    }

    private void EvictThumbEntriesToLimit(int maxEntries, long maxBytes, bool immediateDestroy)
    {
        if (_thumbCache.Count <= maxEntries && _thumbVramBytes <= maxBytes) return;

        _evictThumbScratch.Clear();
        foreach (var kv in _thumbCache)
        {
            if (kv.Value != null && kv.Value.RefCount <= 0)
            {
                _evictThumbScratch.Add(kv.Value);
            }
        }
        if (_evictThumbScratch.Count == 0) return;

        _evictThumbScratch.Sort((a, b) => a.LastAccessTick.CompareTo(b.LastAccessTick));
        for (int i = 0; i < _evictThumbScratch.Count; i++)
        {
            if (_thumbCache.Count <= maxEntries && _thumbVramBytes <= maxBytes) break;
            var victim = _evictThumbScratch[i];
            _thumbCache.Remove(victim.ArtKey);
            _thumbVramBytes = Math.Max(0L, _thumbVramBytes - victim.EstimatedBytes);
            if (victim.Texture != null)
            {
                if (immediateDestroy)
                {
                    try { UnityEngine.Object.Destroy(victim.Texture); } catch { }
                }
                else
                {
                    _staggeredDestroyQueue.Enqueue(victim.Texture);
                }
                victim.Texture = null;
            }
        }
        _evictThumbScratch.Clear();
        if (_staggeredDestroyQueue.Count > 0)
        {
            EnsurePumpScheduled();
        }
    }

    // ── 英雄 Bundle 短期暂存窗（≤ 2 桶，每桶仅钉 1 对句柄，2.5s 自动释放）────

    private void StageOrReleaseExtractionHandles(string bucketKey, AsyncOperationHandle? primary, AsyncOperationHandle? secondary)
    {
        if (!primary.HasValue && !secondary.HasValue) return;
        string key = string.IsNullOrWhiteSpace(bucketKey) ? "OTHER" : bucketKey;

        if (_stagingBuckets.TryGetValue(key, out var existing))
        {
            // 释放同桶旧句柄对，始终仅保 1 对句柄维系当前正在滚阅的英雄 Bundle
            EnqueueHandleRelease(existing.SecondaryHandle);
            EnqueueHandleRelease(existing.PrimaryHandle);
            existing.PrimaryHandle = primary;
            existing.SecondaryHandle = secondary;
            existing.ExpireAtUnscaledTime = Time.unscaledTime + StagingBucketIdleTtlSec;
            existing.LastTouchTick = ++_accessClock;
            return;
        }

        // 超过 2 个英雄桶时立即淘汰最冷桶
        while (_stagingBuckets.Count >= MaxStagedHeroBuckets)
        {
            string oldestKey = null;
            long oldestTick = long.MaxValue;
            foreach (var kv in _stagingBuckets)
            {
                if (kv.Value.LastTouchTick < oldestTick)
                {
                    oldestTick = kv.Value.LastTouchTick;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey == null) break;
            var victim = _stagingBuckets[oldestKey];
            _stagingBuckets.Remove(oldestKey);
            EnqueueHandleRelease(victim.SecondaryHandle);
            EnqueueHandleRelease(victim.PrimaryHandle);
        }

        _stagingBuckets[key] = new StagingBucket
        {
            BucketKey = key,
            PrimaryHandle = primary,
            SecondaryHandle = secondary,
            ExpireAtUnscaledTime = Time.unscaledTime + StagingBucketIdleTtlSec,
            LastTouchTick = ++_accessClock,
        };
        EnsurePumpScheduled();
    }

    private void ExpireIdleStagingBuckets(float now)
    {
        if (_stagingBuckets.Count == 0) return;
        _expiredBucketsScratch.Clear();
        foreach (var kv in _stagingBuckets)
        {
            if (now >= kv.Value.ExpireAtUnscaledTime)
            {
                _expiredBucketsScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _expiredBucketsScratch.Count; i++)
        {
            string k = _expiredBucketsScratch[i];
            if (_stagingBuckets.TryGetValue(k, out var b))
            {
                _stagingBuckets.Remove(k);
                EnqueueHandleRelease(b.SecondaryHandle);
                EnqueueHandleRelease(b.PrimaryHandle);
            }
        }
        _expiredBucketsScratch.Clear();
    }

    private void ReleaseAllStagingBucketsNow()
    {
        foreach (var kv in _stagingBuckets)
        {
            EnqueueHandleRelease(kv.Value.SecondaryHandle);
            EnqueueHandleRelease(kv.Value.PrimaryHandle);
        }
        _stagingBuckets.Clear();
    }

    // ── 等待者交付、Catalog 查存在、Shader 主插画槽自省与工具辅助 ─────────────

    private bool HasAnyValidWaiter(string artKey, long expectedGen)
    {
        if (!_thumbWaiters.TryGetValue(artKey, out var list) || list.Count == 0) return false;
        for (int i = 0; i < list.Count; i++)
        {
            var w = list[i];
            if (w.SessionGen == expectedGen && (w.IsStillValid == null || w.IsStillValid()))
            {
                return true;
            }
        }
        return false;
    }

    private void DropDeadThumbRequest(string artKey)
    {
        if (string.IsNullOrEmpty(artKey)) return;
        _queuedOrInFlightKeys.Remove(artKey);
        _thumbWaiters.Remove(artKey);
    }

    private void CompleteThumbWaiters(string artKey, Texture2D tex, long expectedGen)
    {
        _queuedOrInFlightKeys.Remove(artKey);
        if (!_thumbWaiters.TryGetValue(artKey, out var waiters))
        {
            return;
        }
        _thumbWaiters.Remove(artKey);

        for (int i = 0; i < waiters.Count; i++)
        {
            var w = waiters[i];
            if (w.SessionGen != expectedGen) continue;
            if (w.IsStillValid != null && !w.IsStillValid())
            {
                _statThumbCancelled++;
                continue;
            }
            if (tex != null)
            {
                SafeInvokeThumbReady(w.Callback, tex);
            }
        }
    }

    private static void SafeInvokeThumbReady(Action<Texture2D> cb, Texture2D tex)
    {
        try
        {
            cb?.Invoke(tex);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.OnReady", ex);
        }
    }

    private void RecordArtFailure(string artKey, bool permanent)
    {
        _failBackoffs.TryGetValue(artKey, out var st);
        st.FailCount = permanent ? (MaxRetryFailCount + 1) : (st.FailCount + 1);
        float delay = st.FailCount <= 1 ? 2f : (st.FailCount == 2 ? 6f : 30f);
        st.NextRetryTime = Time.unscaledTime + delay;
        _failBackoffs[artKey] = st;
    }

    private bool DoesAddressableKeyExist(string address, Type assetType)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        if (_addrLocateCache.TryGetValue(address, out bool cached))
        {
            return cached;
        }

        bool found = false;
        try
        {
            var locators = Addressables.ResourceLocators;
            if (locators != null)
            {
                // 对齐原版 AssetLoader.cs:858，使用 typeof(UnityEngine.Object) 防止 Texture2D vs Texture 误判
                foreach (IResourceLocator loc in locators)
                {
                    if (loc != null && loc.Locate(address, typeof(UnityEngine.Object), out var locs)
                        && locs != null && locs.Count > 0)
                    {
                        found = true;
                        break;
                    }
                }
            }
        }
        catch
        {
            found = false;
        }

        if (found)
        {
            _addrLocateSawTrue = true;
            _addrLocateCache[address] = true;
        }
        else if (_addrLocateSawTrue)
        {
            if (_addrLocateCache.Count > 4096) _addrLocateCache.Clear();
            _addrLocateCache[address] = false;
        }
        return found;
    }

    private Texture TryExtractPrimaryArtTexture(Material mat)
    {
        if (mat == null || mat.shader == null) return null;
        Shader shader = mat.shader;
        int shaderId = shader.GetInstanceID();

        if (!_shaderSlotsCache.TryGetValue(shaderId, out ShaderSlotScore[] slots))
        {
            slots = BuildOrderedArtSlotsForShader(shader);
            _shaderSlotsCache[shaderId] = slots;
        }

        for (int i = 0; i < slots.Length; i++)
        {
            Texture t = mat.GetTexture(slots[i].PropId);
            if (t != null && t.width >= 16 && t.height >= 16)
            {
                return t;
            }
        }

        Texture main = mat.mainTexture;
        return (main != null && main.width >= 16 && main.height >= 16) ? main : null;
    }

    private static ShaderSlotScore[] BuildOrderedArtSlotsForShader(Shader shader)
    {
        int count = shader.GetPropertyCount();
        var list = new List<ShaderSlotScore>(8);
        for (int i = 0; i < count; i++)
        {
            if (shader.GetPropertyType(i) != ShaderPropertyType.Texture) continue;
            string propName = shader.GetPropertyName(i) ?? string.Empty;
            if (IsUtilityTextureSlot(propName)) continue;
            int score = ScorePrimaryArtSlot(propName);
            list.Add(new ShaderSlotScore(shader.GetPropertyNameId(i), score));
        }
        list.Sort((a, b) => b.Score.CompareTo(a.Score));
        return list.ToArray();
    }

    private static int ScorePrimaryArtSlot(string name)
    {
        if (string.Equals(name, "_BaseMap", StringComparison.OrdinalIgnoreCase)) return 100;
        if (string.Equals(name, "_MainTex", StringComparison.OrdinalIgnoreCase)) return 95;
        if (name.IndexOf("CardArt", StringComparison.OrdinalIgnoreCase) >= 0) return 90;
        if (name.IndexOf("Background", StringComparison.OrdinalIgnoreCase) >= 0) return 80;
        if (name.IndexOf("Illustration", StringComparison.OrdinalIgnoreCase) >= 0) return 75;
        if (name.IndexOf("Albedo", StringComparison.OrdinalIgnoreCase) >= 0) return 70;
        if (IsParallaxLayerSlot(name)) return 20;
        return 40;
    }

    private static bool IsParallaxLayerSlot(string name)
    {
        return name.IndexOf("Foreground", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Midground", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Parallax", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Layer1", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Layer2", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Layer3", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Character", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsUtilityTextureSlot(string name)
    {
        return name.IndexOf("Mask", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Noise", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Emission", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Enchant", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Foil", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Dissolve", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Sparkle", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Lut", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Stencil", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string InferHeroBucket(string matName, string soName)
    {
        // 原版材质命名形如 CF_S_VAN_YetiCrab / CF_M_PYG_Vineyard / CF_L_DRA_EquipmentVan
        string src = !string.IsNullOrEmpty(matName) ? matName : (soName ?? string.Empty);
        if (src.Length > 0)
        {
            string[] parts = src.Split('_');
            if (parts.Length >= 3 && parts[2].Length >= 2 && parts[2].Length <= 6)
            {
                return parts[2].ToUpperInvariant();
            }
        }
        return "OTHER";
    }

    private void EnqueueHandleRelease(AsyncOperationHandle? handle)
    {
        if (!handle.HasValue) return;
        _staggeredReleaseQueue.Enqueue(handle.Value);
        EnsurePumpScheduled();
    }

    private void ReleaseHandleSafe(AsyncOperationHandle? handle)
    {
        if (!handle.HasValue) return;
        var h = handle.Value;
        try
        {
            if (h.IsValid())
            {
                Addressables.Release(h);
                _statHandlesReleased++;
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalThumb.ReleaseHandle", ex);
        }
    }

    // ── 磁盘缓存目录与 30 MB 上限维护 ─────────────────────────────────────────

    private void InitDiskCacheDirectory()
    {
        try
        {
            string baseDir = Application.persistentDataPath;
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheBazaarSelfHosted");
            }
            _diskCacheDir = Path.Combine(baseDir, "BazaarHistoricalThumbs_v" + ThumbCacheSchemaVersion);
            Directory.CreateDirectory(_diskCacheDir);
            _diskCacheReady = true;

            // 后台清理历史 v1 倒置盘缓存目录，避免残留脏图占用磁盘
            string legacyV1Dir = Path.Combine(baseDir, "BazaarHistoricalThumbs_v1");
            if (Directory.Exists(legacyV1Dir))
            {
                _ = Task.Run(() =>
                {
                    try { Directory.Delete(legacyV1Dir, recursive: true); } catch { }
                });
            }
        }
        catch
        {
            _diskCacheReady = false;
            _diskCacheDir = null;
        }
    }

    private string TryGetExistingDiskThumbPath(string artKey, bool isSkill)
    {
        if (!_diskCacheReady) return null;
        string path = BuildDiskThumbPath(artKey, isSkill);
        return (!string.IsNullOrEmpty(path) && File.Exists(path)) ? path : null;
    }

    private string BuildDiskThumbPath(string artKey, bool isSkill)
    {
        if (!_diskCacheReady || string.IsNullOrEmpty(_diskCacheDir) || string.IsNullOrEmpty(artKey)) return null;
        string hash = ComputeShortSha256(artKey);
        return Path.Combine(_diskCacheDir, hash + (isSkill ? ".png" : ".jpg"));
    }

    private static string ComputeShortSha256(string input)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input.ToLowerInvariant()));
        var sb = new StringBuilder(24);
        for (int i = 0; i < 12; i++)
        {
            sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private void MaybePruneDiskCacheBackground()
    {
        if (!_diskCacheReady || Interlocked.CompareExchange(ref _diskPruneScheduled, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var dir = new DirectoryInfo(_diskCacheDir);
                if (!dir.Exists) return;
                FileInfo[] files = dir.GetFiles();
                long total = 0;
                for (int i = 0; i < files.Length; i++) total += files[i].Length;
                if (total <= MaxDiskCacheBytes) return;

                Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                long target = (MaxDiskCacheBytes * 4L) / 5L;
                for (int i = 0; i < files.Length && total > target; i++)
                {
                    try
                    {
                        long len = files[i].Length;
                        files[i].Delete();
                        total -= len;
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _diskPruneScheduled, 0);
            }
        });
    }

    private static bool IsUltraLowProfile() =>
        string.Equals(PerfOptimizerModule.ActiveProfileName, "UltraLow", StringComparison.OrdinalIgnoreCase);

    private static int GetMaxThumbEntries() =>
        IsUltraLowProfile() ? UltraLowMaxThumbEntries : BalancedMaxThumbEntries;

    private static long GetMaxThumbVramBytes() =>
        IsUltraLowProfile() ? UltraLowThumbVramBudgetBytes : BalancedThumbVramBudgetBytes;

    private static double ElapsedMsSince(long startTs) =>
        (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;

    private static string ShortKey(string key) =>
        string.IsNullOrEmpty(key) ? "empty" : (key.Length <= 8 ? key : key.Substring(0, 8));
}
