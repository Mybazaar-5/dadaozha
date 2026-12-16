using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.Historical;

/// <summary>
/// 巴扎++ 级纯净原版 2D 实体卡陈列墙虚拟化网格：
/// 1. 彻底拆除冷蓝外框与底部 52px 文字栏，卡面直接悬浮在温和暗褐炭墙面（BazaarNativeSkin.ColCalmCardWall）之上；
/// 2. 纯数学 1 / 2 / 3 格变宽货架排布（Small=1 格 / Medium=2 格 / Large=3 格 / Skill=2 格 1:1 圆徽），
///    0 LayoutGroup、0 SpaceElement、0 AspectRatioFitter、纯 RectTransform.anchoredPosition；
/// 3. 池化至多 32 个真·原版 2D 实体卡壳体（独立 Addressables 实例化 + _showTooltips=false + 5 阶金属边框 +
///    每帧冷装配预算 &lt;= 3.5ms），壳体未就绪或异常时 0ms 无底盒金属框 L1 缩略图无缝占位与自动降级；
/// 4. 不悬停 100% 纯净卡面；悬停平滑微放大（1.0 -> 1.07，自休眠帧泵 0 Update 轮询，0 SetAsLastSibling）
///    + 柔和古铜金光晕 + 底部轻浮半透明暗皮革铭牌（卡名 + N版）；已启用历史版右上角贴精致鎏金版本角标（如 v12.0）；
/// 5. 暖棕古铜金细轨滚动条，完整支持 OnEntryClicked / OnEntryHovered / IsInputBlocked 及全部既有签名。
/// </summary>
public sealed class HistoricalVirtualizedCardGrid : IDisposable
{
    public event Action<int> OnEntrySelected;
    public event Action<int, Rect> OnEntryClicked;
    public event Action<int, Rect> OnEntryHovered;

    /// <summary>可选外部版本角标格式化回调（返回如 "v12.0"）；未设时自动读取 HistoricalCardIndexStore 选中版本。</summary>
    public Func<string, string> GetEnabledVersionBadgeFn { get; set; }

    /// <summary>大舞台展开时设为 true：冻结网格悬停缩放与点击，自动复位已悬停卡并发送 (-1, default)。</summary>
    public bool IsInputBlocked
    {
        get => _isInputBlocked;
        set
        {
            if (_isInputBlocked == value) return;
            _isInputBlocked = value;
            if (value)
            {
                ClearHoverStateForBlock();
            }
        }
    }

    // ── 货架排布与池化硬参数 ─────────────────────────────────────────────────
    private const int MinPoolCells = 24;
    private const int MaxPoolCells = 40;
    private const int MaxVanillaShellInstances = 32;
    private const int MaxColdShellInstantiatesPerFrame = 3;
    private const int MaxColdFrameInstantiatesPerFrame = 4;
    private const double MaxColdBindBudgetMs = 3.5;

    private const float TargetUnitWidth = 128f;
    private const float MinUnitWidth = 94f;
    private const float MaxUnitWidth = 148f;
    private const float MinRowHeight = 192f;
    private const float MaxRowHeight = 256f;
    private const float GapX = 16f;
    private const float GapY = 20f;
    private const float PadX = 22f;
    private const float PadY = 18f;
    private const float ScrollbarWidth = 7f;
    private const float ScrollbarGap = 6f;
    private const float HoverScaleTarget = 1.07f;
    private const float HoverScaleSpeed = 16f;
    private static readonly Vector2 OffscreenParkPos = new(-10000f, 10000f);

    // 零分配字符串缓存（版本号角标 / 已启用版本标签）
    private static readonly string[] s_versionBadges = BuildVersionBadgeTable(64);
    private static readonly Dictionary<string, string> s_stateKeyBadgeCache = new(64, StringComparer.OrdinalIgnoreCase);

    // 原版 2D 实体卡壳体反射缓存（仅初始化一次，零热路径查找）
    private static bool _shellReflReady;
    private static Type _previewBaseType;
    private static FieldInfo _pbCardImageField;
    private static FieldInfo _pbFrameContainerField;
    private static FieldInfo _pbShowTooltipsField;
    private static Type _previewItemType;
    private static FieldInfo _piGemGroupField;

    private static string[] BuildVersionBadgeTable(int max)
    {
        var arr = new string[max];
        for (int i = 0; i < max; i++) arr[i] = i + "版";
        return arr;
    }

    private sealed class VanillaShellInstance
    {
        public HistoricalCardShellKind Kind;
        public GameObject RootGo;
        public RectTransform RootRect;
        public Component PreviewComp;
        public RawImage CardImage;
        public Transform FrameContainer;
        public readonly GameObject[] TierFrames = new GameObject[5];
        public int ActiveTierFrame = -1;
        public int OwnerPoolSlot = -1;
    }

    private sealed class GridCellView
    {
        public int PoolSlot;
        public RectTransform RootRect;
        public Image HitAreaImg;
        public Button ClickButton;
        public CellHoverRelay HoverRelay;

        // 中心锚点缩放根（承接 1.0 -> 1.07 丝滑放大）
        public RectTransform ScaleRoot;
        public float CurrentScale = 1f;
        public float TargetScale = 1f;

        // 居中贴合卡面尺寸的展示框（物品为 1/2/3 格卡幅，技能为 1:1 圆形）
        public RectTransform CardFrameRect;

        // 无底盒金属框 L1 瞬时占位 / 降级层
        public GameObject FallbackRoot;
        public RawImage FallbackArtImage;
        public Image FallbackMetalFrame;
        public Image FallbackSkillRing;

        // 真·原版 2D 实体卡壳体挂载点
        public RectTransform VanillaMountRect;
        public VanillaShellInstance AttachedShell;
        public bool ShellUpgradeQueued;

        // 悬停/选中柔和古铜金光晕描边
        public Image HoverGlowImage;

        // 悬停底部轻浮半透明暗皮革铭牌（不悬停隐藏，保证卡面 100% 干净）
        public GameObject HoverPlaqueGo;
        public Image HoverPlaqueBg;
        public Image HoverPlaqueTopRule;
        public TextMeshProUGUI HoverTitleText;
        public TextMeshProUGUI HoverVerText;

        // 已启用历史版本右上角精致鎏金角标（如 v12.0）
        public GameObject EnabledBadgeGo;
        public RectTransform EnabledBadgeRect;
        public Image EnabledBadgeBg;
        public Image EnabledBadgeEdge;
        public TextMeshProUGUI EnabledBadgeText;

        // 绑定与差量刷新状态
        public int BoundFilteredPos = -1;
        public int BoundEntryIndex = -1;
        public string BoundTemplateId = string.Empty;
        public string BoundArtKey = string.Empty;
        public string BoundTitle = string.Empty;
        public string BoundEnabledBadge = string.Empty;
        public HistoricalCardShellKind BoundKind = HistoricalCardShellKind.MediumItem;
        public byte BoundTier = 255;
        public byte BoundVersionCount = 255;
        public bool BoundEnabled;
        public bool BoundSelected;
        public bool IsParked = true;
        public bool IsHovered;
        public uint BindEpoch;
        public Texture2D BoundThumbTex;
    }

    private sealed class CellHoverRelay : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public HistoricalVirtualizedCardGrid Owner;
        public int PoolSlot;

        public void OnPointerEnter(PointerEventData eventData) => Owner?.OnCellHoverChanged(PoolSlot, true);
        public void OnPointerExit(PointerEventData eventData) => Owner?.OnCellHoverChanged(PoolSlot, false);
    }

    private sealed class GridViewportWatcher : MonoBehaviour
    {
        public HistoricalVirtualizedCardGrid Owner;

        private void OnRectTransformDimensionsChange() => Owner?.OnViewportResized();
        private void OnDestroy() => Owner?.OnHostDestroyed();
    }

    // ── 核心 UI 与数据源状态 ──────────────────────────────────────────────────
    private RectTransform _viewportParent;
    private GameObject _gridRootGo;
    private RectTransform _gridRootRect;
    private Canvas _gridRootCanvas;
    private ScrollRect _scrollRect;
    private RectTransform _viewportRect;
    private RectTransform _contentRect;
    private Image _scrollbarTrackImg;
    private Image _scrollbarHandleImg;
    private GridViewportWatcher _watcher;
    private HistoricalPreviewThumbPipeline _thumbs;
    private TMP_FontAsset _font;

    // 轻程序化圆角/技能圆环/技能柔金光晕精灵（与暖棕墙面无缝融合，Dispose 统一销毁）
    private Texture2D _texPill;
    private Texture2D _texSkillRing;
    private Texture2D _texSkillGlow;
    private Sprite _spritePill;
    private Sprite _spriteSkillRing;
    private Sprite _spriteSkillGlow;

    // 固定槽位池与原版 2D 壳体分型池（严禁 _live/_tracked 命名，100% 遵守 Rule M）
    private GridCellView[] _cellPool = Array.Empty<GridCellView>();
    private readonly Dictionary<int, int> _filteredPosToPoolSlot = new(48);
    private readonly Stack<int> _freePoolSlots = new(MaxPoolCells);
    private readonly List<int> _recyclePosScratch = new(48);
    private readonly Vector3[] _worldCornersScratch = new Vector3[4];

    private readonly Stack<VanillaShellInstance>[] _shellFreePools =
    {
        new Stack<VanillaShellInstance>(16),
        new Stack<VanillaShellInstance>(16),
        new Stack<VanillaShellInstance>(12),
        new Stack<VanillaShellInstance>(12),
    };
    private readonly List<VanillaShellInstance> _allShellInstances = new(MaxVanillaShellInstances);
    private readonly Queue<int> _pendingShellUpgradeSlots = new(32);
    private RectTransform _shellParkRoot;

    // 变宽货架几何预计算表（O(N) 重建，O(1) 滚动区间映射，零 GC）
    private int[] _itemRow = new int[2048];
    private int[] _itemColStart = new int[2048];
    private byte[] _itemSpan = new byte[2048];
    private int[] _rowStartIdx = new int[2049];
    private int _totalRows;

    // 外部过滤数据视图
    private CardSearchEntry[] _allEntries = Array.Empty<CardSearchEntry>();
    private int[] _filteredIndices = Array.Empty<int>();
    private int _filteredCount;
    private Func<string, bool> _isEnabledFn;
    private string _selectedTemplateId = string.Empty;

    // 几何布局快照
    private float _lastViewportWidth = -1f;
    private float _lastViewportHeight = -1f;
    private int _unitColumns = 9;
    private float _unitWidth = TargetUnitWidth;
    private float _rowHeight = 240f;
    private float _rowStride = 260f;
    private int _visibleRows = 4;
    private int _lastFirstRow = -1;
    private int _lastEndRow = -1;
    private float _lastScrollPosY;
    private float _lastScrollTime = -1f;
    private int _hoveredPoolSlot = -1;
    private bool _suppressScrollCallback;
    private bool _isInputBlocked;
    private bool _framePumpScheduled;
    private bool _skinSubscribed;
    private bool _initialized;
    private bool _disposed;

    // 性能遥测（完全兼容既有属性 + 扩展原版壳体遥测）
    public int PoolSize => _cellPool.Length;
    public int ActiveCellCount => _filteredPosToPoolSlot.Count;
    public int FilteredCount => _filteredCount;
    public int VanillaShellPoolCount => _allShellInstances.Count;
    public int ActiveVanillaShellCount
    {
        get
        {
            int active = 0;
            for (int i = 0; i < _cellPool.Length; i++)
            {
                if (_cellPool[i] != null && !_cellPool[i].IsParked && _cellPool[i].AttachedShell != null) active++;
            }
            return active;
        }
    }
    public long RecycleCount { get; private set; }
    public long ScrollEventCount { get; private set; }
    public double LastScrollMs { get; private set; }
    public double PeakScrollMs { get; private set; }

    // ── 公开契约方法（100% 兼容 Phase 1 + #70 契约 B）─────────────────────────

    public void Initialize(RectTransform viewportParent, HistoricalPreviewThumbPipeline thumbs, TMP_FontAsset font)
    {
        if (viewportParent == null) throw new ArgumentNullException(nameof(viewportParent));
        if (_initialized) return;

        BazaarNativeSkin.EnsureInitialized();
        BazaarNativeSkin.EnsureRequested();
        EnsureShellReflection();

        _viewportParent = viewportParent;
        _thumbs = thumbs ?? HistoricalPreviewThumbPipeline.Instance;
        _font = font;

        BuildSharedSprites();
        BuildScrollHierarchy();
        RecalculateGeometryAndPool();

        if (!_skinSubscribed)
        {
            BazaarNativeSkin.OnSkinUpdated += OnNativeSkinUpdated;
            _skinSubscribed = true;
        }

        // 预先异步暖机 4 个原版 2D 实体卡壳体 Prefab（各至多加载 1 次，零污染 AssetLoader）
        PrewarmVanillaShellPrefabs();

        _initialized = true;
    }

    public void SetFilteredData(
        CardSearchEntry[] all,
        int[] filteredIndices,
        int count,
        Func<string, bool> isEnabledFn,
        string selectedTemplateId)
    {
        if (!_initialized || _disposed) return;

        _allEntries = all ?? Array.Empty<CardSearchEntry>();
        _filteredIndices = filteredIndices ?? Array.Empty<int>();
        _filteredCount = Math.Max(0, Math.Min(count, _filteredIndices.Length));
        if (isEnabledFn != null) _isEnabledFn = isEnabledFn;
        _selectedTemplateId = selectedTemplateId ?? string.Empty;

        ClearHoverStateInternal(notify: true);
        RecalculateGeometryAndPool();
        RebuildShelfLayout();
        UpdateContentHeight();

        // 筛选结果变更时复位至顶部并全量重绑当前可视范围
        _suppressScrollCallback = true;
        try
        {
            _contentRect.anchoredPosition = Vector2.zero;
            if (_scrollRect != null)
            {
                _scrollRect.velocity = Vector2.zero;
                _scrollRect.verticalNormalizedPosition = 1f;
            }
        }
        finally
        {
            _suppressScrollCallback = false;
        }

        _lastScrollPosY = 0f;
        _lastScrollTime = Time.unscaledTime;
        _lastFirstRow = -1;
        _lastEndRow = -1;
        UpdateVisibleRange(forceRebind: true);
    }

    /// <summary>契约 B 兼容别名：等价于 SetFilteredData。</summary>
    public void SetFilteredEntries(
        CardSearchEntry[] all,
        int[] filteredIndices,
        int count,
        Func<string, bool> isEnabledFn = null,
        string selectedTemplateId = "")
    {
        SetFilteredData(all, filteredIndices, count, isEnabledFn ?? _isEnabledFn, selectedTemplateId ?? _selectedTemplateId);
    }

    public void RefreshVisualStates(Func<string, bool> isEnabledFn, string selectedTemplateId)
    {
        if (!_initialized || _disposed) return;

        if (isEnabledFn != null) _isEnabledFn = isEnabledFn;
        if (selectedTemplateId != null) _selectedTemplateId = selectedTemplateId;

        for (int i = 0; i < _cellPool.Length; i++)
        {
            GridCellView cell = _cellPool[i];
            if (cell == null || cell.IsParked || cell.BoundFilteredPos < 0) continue;

            bool enabled = _isEnabledFn != null && _isEnabledFn(cell.BoundTemplateId);
            bool selected = !string.IsNullOrEmpty(_selectedTemplateId)
                && string.Equals(cell.BoundTemplateId, _selectedTemplateId, StringComparison.OrdinalIgnoreCase);
            string badge = enabled ? ResolveEnabledVersionBadge(cell.BoundTemplateId) : string.Empty;

            if (enabled != cell.BoundEnabled
                || selected != cell.BoundSelected
                || !string.Equals(badge, cell.BoundEnabledBadge, StringComparison.Ordinal))
            {
                cell.BoundEnabled = enabled;
                cell.BoundSelected = selected;
                cell.BoundEnabledBadge = badge;
                ApplyCellOverlays(cell);
            }

            // 关窗重开场景兜底：若槽位因 OnCompendiumClosed 解绑了纹理，重新绑定 0ms L1 或触发异步回填
            if (cell.BoundThumbTex == null && (uint)cell.BoundEntryIndex < (uint)_allEntries.Length)
            {
                ref readonly CardSearchEntry entry = ref _allEntries[cell.BoundEntryIndex];
                if (!string.IsNullOrEmpty(entry.ArtKey))
                {
                    BindCellThumb(cell, entry.ArtKey, entry.CardType == 1, entry.PrimaryHero);
                }
            }
        }
    }

    /// <summary>契约 B 兼容别名：刷新所有可见卡的已启用鎏金角标状态。</summary>
    public void RefreshEnabledStates(Func<string, bool> isEnabledFn = null)
    {
        RefreshVisualStates(isEnabledFn ?? _isEnabledFn, _selectedTemplateId);
    }

    /// <summary>契约 B 兼容别名：按 _allEntries 索引同步选中态。</summary>
    public void SetSelectedEntryIndex(int entryIndex)
    {
        if (!_initialized || _disposed) return;
        string tid = (uint)entryIndex < (uint)_allEntries.Length
            ? (_allEntries[entryIndex].TemplateId ?? string.Empty)
            : string.Empty;
        RefreshVisualStates(_isEnabledFn, tid);
    }

    public void SelectAndScrollTo(string templateId)
    {
        if (!_initialized || _disposed || string.IsNullOrEmpty(templateId)) return;

        _selectedTemplateId = templateId;
        int foundFilteredPos = -1;
        for (int i = 0; i < _filteredCount; i++)
        {
            int entryIdx = _filteredIndices[i];
            if ((uint)entryIdx < (uint)_allEntries.Length
                && string.Equals(_allEntries[entryIdx].TemplateId, templateId, StringComparison.OrdinalIgnoreCase))
            {
                foundFilteredPos = i;
                break;
            }
        }

        if (foundFilteredPos >= 0 && foundFilteredPos < _itemRow.Length)
        {
            int targetRow = _itemRow[foundFilteredPos];
            float viewH = GetViewportHeight();
            float contentH = _contentRect.sizeDelta.y;
            float maxScroll = Mathf.Max(0f, contentH - viewH);
            float desiredY = Mathf.Clamp(targetRow * _rowStride - (viewH - _rowHeight) * 0.35f, 0f, maxScroll);

            _suppressScrollCallback = true;
            try
            {
                _contentRect.anchoredPosition = new Vector2(0f, desiredY);
                if (_scrollRect != null) _scrollRect.velocity = Vector2.zero;
            }
            finally
            {
                _suppressScrollCallback = false;
            }

            _lastScrollPosY = desiredY;
            _lastFirstRow = -1;
            _lastEndRow = -1;
            UpdateVisibleRange(forceRebind: false);
        }

        RefreshVisualStates(_isEnabledFn, _selectedTemplateId);
    }

    /// <summary>设定归一化纵向滚动位置（y: 0=顶部，1=底部），供 scrollbench 与定位调用。</summary>
    public void SetNormalizedScrollY(float y)
    {
        if (!_initialized || _disposed || _contentRect == null) return;

        float clamped = Mathf.Clamp01(y);
        float maxScroll = Mathf.Max(0f, _contentRect.sizeDelta.y - GetViewportHeight());
        float targetY = clamped * maxScroll;
        float now = Time.unscaledTime;
        float dt = Math.Max(0.016f, now - _lastScrollTime);
        float velocity = Math.Abs(targetY - _lastScrollPosY) / dt;

        _suppressScrollCallback = true;
        try
        {
            _contentRect.anchoredPosition = new Vector2(0f, targetY);
            if (_scrollRect != null)
            {
                _scrollRect.velocity = Vector2.zero;
                _scrollRect.verticalNormalizedPosition = 1f - clamped;
            }
        }
        finally
        {
            _suppressScrollCallback = false;
        }

        _thumbs?.NotifyScrollVelocity(velocity);
        _lastScrollPosY = targetY;
        _lastScrollTime = now;
        UpdateVisibleRange(forceRebind: false);
    }

    /// <summary>契约 B 兼容别名：响应外层布局变化，安全重算变宽货架并刷新可见槽位。</summary>
    public void RefreshViewportLayout()
    {
        if (!_initialized || _disposed) return;
        _lastViewportWidth = -1f;
        _lastViewportHeight = -1f;
        OnViewportResized();
    }

    /// <summary>契约 B 兼容别名：推进一帧平滑缩放与原版壳体冷装配预算（即使不手动调用也会由自休眠帧泵自动驱动）。</summary>
    public void Tick()
    {
        if (!_initialized || _disposed) return;
        StepHoverScaleAnimations(Mathf.Clamp(Time.unscaledDeltaTime, 0.004f, 0.05f));
        PumpColdShellUpgrades();
    }

    public void OnCompendiumClosed()
    {
        if (!_initialized || _disposed) return;

        ClearHoverStateInternal(notify: false);
        _pendingShellUpgradeSlots.Clear();

        // 递增全部池化槽位世代并解绑纹理引用，确保无悬空 Texture2D 引用阻碍分帧销毁
        for (int i = 0; i < _cellPool.Length; i++)
        {
            GridCellView cell = _cellPool[i];
            if (cell == null) continue;
            cell.BindEpoch++;
            cell.ShellUpgradeQueued = false;
            cell.BoundThumbTex = null;
            cell.BoundArtKey = string.Empty;
            cell.CurrentScale = 1f;
            cell.TargetScale = 1f;
            if (cell.ScaleRoot != null) cell.ScaleRoot.localScale = Vector3.one;
            if (cell.FallbackArtImage != null) cell.FallbackArtImage.texture = null;
            if (cell.AttachedShell?.CardImage != null) cell.AttachedShell.CardImage.texture = null;
        }
        _thumbs?.OnCompendiumClosed();
    }

    public string GetPerfTelemetry()
    {
        string thumbPerf = _thumbs != null ? _thumbs.GetPerfSummary() : "Thumbs=null";
        return string.Format(
            CultureInfo.InvariantCulture,
            "Grid[Pool={0}, Active={1}, VanillaShells={2}/{3}, Filtered={4}, UnitCols={5}, Rows={6}, Recycles={7}, ScrollEvts={8}, Last={9:F2}ms, Peak={10:F2}ms] | {11}",
            _cellPool.Length,
            _filteredPosToPoolSlot.Count,
            ActiveVanillaShellCount,
            _allShellInstances.Count,
            _filteredCount,
            _unitColumns,
            _totalRows,
            RecycleCount,
            ScrollEventCount,
            LastScrollMs,
            PeakScrollMs,
            thumbPerf);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_skinSubscribed)
        {
            BazaarNativeSkin.OnSkinUpdated -= OnNativeSkinUpdated;
            _skinSubscribed = false;
        }
        if (_scrollRect != null)
        {
            _scrollRect.onValueChanged.RemoveListener(OnScrollValueChanged);
        }

        // 注销原版壳体 Registry 标记并销毁全部壳体实例
        for (int i = 0; i < _allShellInstances.Count; i++)
        {
            var sh = _allShellInstances[i];
            if (sh == null) continue;
            if (sh.PreviewComp != null) HistoricalPreviewRegistry.Unmark(sh.PreviewComp);
            if (sh.RootGo != null)
            {
                try { UnityEngine.Object.Destroy(sh.RootGo); } catch { }
                sh.RootGo = null;
            }
        }
        _allShellInstances.Clear();
        for (int k = 0; k < _shellFreePools.Length; k++) _shellFreePools[k].Clear();
        _pendingShellUpgradeSlots.Clear();

        if (_gridRootGo != null)
        {
            try { UnityEngine.Object.Destroy(_gridRootGo); } catch { }
            _gridRootGo = null;
        }

        DestroySharedSprites();
    }

    // ── 层级构建（独立子 Canvas + RectMask2D，0 LayoutGroup / 0 Mask）─────────

    private void BuildScrollHierarchy()
    {
        _gridRootGo = new GameObject("HistoricalVirtualizedGridRoot", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
        _gridRootGo.transform.SetParent(_viewportParent, false);
        _gridRootRect = _gridRootGo.GetComponent<RectTransform>();
        _gridRootRect.anchorMin = Vector2.zero;
        _gridRootRect.anchorMax = Vector2.one;
        _gridRootRect.offsetMin = Vector2.zero;
        _gridRootRect.offsetMax = Vector2.zero;

        // 独立子 Canvas 隔离滚动重建脏链，不覆盖外层排序
        _gridRootCanvas = _gridRootGo.GetComponent<Canvas>();
        _gridRootCanvas.overrideSorting = false;
        _gridRootCanvas.pixelPerfect = false;

        _watcher = _gridRootGo.AddComponent<GridViewportWatcher>();
        _watcher.Owner = this;

        // 离屏隐藏壳体停泊节点（避免在 Content 下残留未激活壳体影响布局或遍历）
        var parkGo = new GameObject("VanillaShellPark", typeof(RectTransform));
        parkGo.transform.SetParent(_gridRootRect, false);
        _shellParkRoot = parkGo.GetComponent<RectTransform>();
        _shellParkRoot.anchoredPosition = OffscreenParkPos;
        parkGo.SetActive(false);

        // ScrollRect 宿主
        var scrollGo = new GameObject("ScrollView", typeof(RectTransform), typeof(ScrollRect));
        scrollGo.transform.SetParent(_gridRootRect, false);
        var scrollRt = scrollGo.GetComponent<RectTransform>();
        scrollRt.anchorMin = Vector2.zero;
        scrollRt.anchorMax = Vector2.one;
        scrollRt.offsetMin = Vector2.zero;
        scrollRt.offsetMax = new Vector2(-(ScrollbarWidth + ScrollbarGap), 0f);

        // Viewport（使用 RectMask2D 零模板缓冲开销裁切，底色完全透明让温和褐炭墙面透出）
        var vpGo = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D), typeof(Image));
        vpGo.transform.SetParent(scrollRt, false);
        _viewportRect = vpGo.GetComponent<RectTransform>();
        _viewportRect.anchorMin = Vector2.zero;
        _viewportRect.anchorMax = Vector2.one;
        _viewportRect.offsetMin = Vector2.zero;
        _viewportRect.offsetMax = Vector2.zero;
        var vpImg = vpGo.GetComponent<Image>();
        vpImg.color = new Color(0f, 0f, 0f, 0.001f);
        vpImg.raycastTarget = true;

        // Content（顶部拉伸，仅调整 height，不挂任何 LayoutGroup/ContentSizeFitter）
        var contentGo = new GameObject("Content", typeof(RectTransform));
        contentGo.transform.SetParent(_viewportRect, false);
        _contentRect = contentGo.GetComponent<RectTransform>();
        _contentRect.anchorMin = new Vector2(0f, 1f);
        _contentRect.anchorMax = new Vector2(1f, 1f);
        _contentRect.pivot = new Vector2(0.5f, 1f);
        _contentRect.anchoredPosition = Vector2.zero;
        _contentRect.sizeDelta = new Vector2(0f, 100f);

        // 右侧暖棕古铜金细轨滚动条
        Scrollbar scrollbar = BuildVerticalScrollbar(_gridRootRect);

        _scrollRect = scrollGo.GetComponent<ScrollRect>();
        _scrollRect.viewport = _viewportRect;
        _scrollRect.content = _contentRect;
        _scrollRect.horizontal = false;
        _scrollRect.vertical = true;
        _scrollRect.movementType = ScrollRect.MovementType.Elastic;
        _scrollRect.elasticity = 0.08f;
        _scrollRect.inertia = true;
        _scrollRect.decelerationRate = 0.12f;
        _scrollRect.scrollSensitivity = 52f;
        _scrollRect.verticalScrollbar = scrollbar;
        _scrollRect.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;
        _scrollRect.onValueChanged.AddListener(OnScrollValueChanged);
    }

    private Scrollbar BuildVerticalScrollbar(RectTransform parent)
    {
        var sbGo = new GameObject("VerticalScrollbar", typeof(RectTransform), typeof(Image), typeof(Scrollbar));
        sbGo.transform.SetParent(parent, false);
        var sbRt = sbGo.GetComponent<RectTransform>();
        sbRt.anchorMin = new Vector2(1f, 0f);
        sbRt.anchorMax = new Vector2(1f, 1f);
        sbRt.pivot = new Vector2(1f, 0.5f);
        sbRt.sizeDelta = new Vector2(ScrollbarWidth, -18f);
        sbRt.anchoredPosition = new Vector2(-2f, 0f);

        _scrollbarTrackImg = sbGo.GetComponent<Image>();
        _scrollbarTrackImg.sprite = _spritePill;
        _scrollbarTrackImg.type = Image.Type.Sliced;
        _scrollbarTrackImg.color = WithAlpha(BazaarNativeSkin.ColInputWell, 0.78f);

        var slideAreaGo = new GameObject("SlidingArea", typeof(RectTransform));
        slideAreaGo.transform.SetParent(sbRt, false);
        var slideRt = slideAreaGo.GetComponent<RectTransform>();
        slideRt.anchorMin = Vector2.zero;
        slideRt.anchorMax = Vector2.one;
        slideRt.offsetMin = Vector2.zero;
        slideRt.offsetMax = Vector2.zero;

        var handleGo = new GameObject("Handle", typeof(RectTransform), typeof(Image));
        handleGo.transform.SetParent(slideRt, false);
        var handleRt = handleGo.GetComponent<RectTransform>();
        handleRt.anchorMin = Vector2.zero;
        handleRt.anchorMax = Vector2.one;
        handleRt.offsetMin = Vector2.zero;
        handleRt.offsetMax = Vector2.zero;

        _scrollbarHandleImg = handleGo.GetComponent<Image>();
        _scrollbarHandleImg.sprite = _spritePill;
        _scrollbarHandleImg.type = Image.Type.Sliced;
        _scrollbarHandleImg.color = BazaarNativeSkin.ColRuleGold;

        var sb = sbGo.GetComponent<Scrollbar>();
        sb.handleRect = handleRt;
        sb.targetGraphic = _scrollbarHandleImg;
        sb.direction = Scrollbar.Direction.BottomToTop;
        var cb = sb.colors;
        cb.normalColor = BazaarNativeSkin.ColRuleGold;
        cb.highlightedColor = BazaarNativeSkin.ColAccentGold;
        cb.pressedColor = BazaarNativeSkin.ColInkBright;
        cb.selectedColor = BazaarNativeSkin.ColAccentGold;
        cb.fadeDuration = 0.08f;
        sb.colors = cb;
        return sb;
    }

    // ── 变宽货架几何重算与建池（1/2/3 格精确对齐，0 GC）───────────────────────

    private void OnViewportResized()
    {
        if (!_initialized || _disposed || _viewportRect == null) return;
        float w = _viewportRect.rect.width;
        float h = _viewportRect.rect.height;
        if (w < 64f || h < 64f) return;
        if (Mathf.Abs(w - _lastViewportWidth) < 2f && Mathf.Abs(h - _lastViewportHeight) < 2f) return;

        RecalculateGeometryAndPool();
        RebuildShelfLayout();
        UpdateContentHeight();
        _lastFirstRow = -1;
        _lastEndRow = -1;
        UpdateVisibleRange(forceRebind: true);
    }

    private void OnHostDestroyed()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_skinSubscribed)
            {
                BazaarNativeSkin.OnSkinUpdated -= OnNativeSkinUpdated;
                _skinSubscribed = false;
            }
            for (int i = 0; i < _allShellInstances.Count; i++)
            {
                if (_allShellInstances[i]?.PreviewComp != null)
                {
                    HistoricalPreviewRegistry.Unmark(_allShellInstances[i].PreviewComp);
                }
            }
            _allShellInstances.Clear();
            DestroySharedSprites();
        }
    }

    private float GetViewportWidth()
    {
        float w = _viewportRect != null ? _viewportRect.rect.width : 0f;
        return w > 64f ? w : 1420f;
    }

    private float GetViewportHeight()
    {
        float h = _viewportRect != null ? _viewportRect.rect.height : 0f;
        return h > 64f ? h : 920f;
    }

    private void RecalculateGeometryAndPool()
    {
        float viewW = GetViewportWidth();
        float viewH = GetViewportHeight();
        _lastViewportWidth = viewW;
        _lastViewportHeight = viewH;

        float availW = Mathf.Max(360f, viewW - PadX * 2f);
        // 基准 1 格列数（6..9 格，宽屏 1920x1080 右侧 78% 墙面通常落 9 格，Small=1/Medium=2/Large=3 严丝合缝）
        _unitColumns = Mathf.Clamp(Mathf.FloorToInt((availW + GapX) / (TargetUnitWidth + GapX)), 6, 9);
        _unitWidth = Mathf.Clamp(Mathf.Floor((availW - (_unitColumns - 1) * GapX) / _unitColumns), MinUnitWidth, MaxUnitWidth);
        _rowHeight = Mathf.Clamp(Mathf.Round(_unitWidth * 1.94f), MinRowHeight, MaxRowHeight);
        _rowStride = _rowHeight + GapY;
        _visibleRows = Mathf.Max(2, Mathf.CeilToInt(viewH / _rowStride));

        // 兼顾常规混排（~24-30 张）与全小卡筛选（至多 36-40 张），恒定轻量复用不爆池
        int desiredPool = Mathf.Clamp((_visibleRows + 1) * _unitColumns, MinPoolCells, MaxPoolCells);
        EnsurePoolSize(desiredPool);
    }

    private void RebuildShelfLayout()
    {
        int n = _filteredCount;
        if (n <= 0)
        {
            _totalRows = 0;
            _rowStartIdx[0] = 0;
            return;
        }

        if (_itemRow.Length < n)
        {
            int cap = Math.Max(n + 256, _itemRow.Length * 2);
            _itemRow = new int[cap];
            _itemColStart = new int[cap];
            _itemSpan = new byte[cap];
            _rowStartIdx = new int[cap + 1];
        }

        int row = 0;
        int col = 0;
        _rowStartIdx[0] = 0;

        for (int i = 0; i < n; i++)
        {
            int entryIdx = _filteredIndices[i];
            byte span = 2;
            if ((uint)entryIdx < (uint)_allEntries.Length)
            {
                span = GetCardSlotSpan(_allEntries[entryIdx]);
            }
            if (span > _unitColumns) span = (byte)_unitColumns;

            if (col > 0 && col + span > _unitColumns)
            {
                row++;
                col = 0;
                _rowStartIdx[row] = i;
            }

            _itemRow[i] = row;
            _itemColStart[i] = col;
            _itemSpan[i] = span;
            col += span;
        }

        _totalRows = row + 1;
        _rowStartIdx[_totalRows] = n;
    }

    private static byte GetCardSlotSpan(in CardSearchEntry entry)
    {
        if (entry.CardType == 1) return 2; // 技能 1:1 圆徽占 2 格宽度居中展示
        return entry.Size switch
        {
            0 => 1, // Small = 1 格
            2 => 3, // Large = 3 格
            _ => 2, // Medium = 2 格
        };
    }

    private static HistoricalCardShellKind ResolveShellKind(in CardSearchEntry entry)
    {
        if (entry.CardType == 1) return HistoricalCardShellKind.Skill;
        return entry.Size switch
        {
            0 => HistoricalCardShellKind.SmallItem,
            2 => HistoricalCardShellKind.LargeItem,
            _ => HistoricalCardShellKind.MediumItem,
        };
    }

    private float ComputeSlotWidth(byte span) => span * _unitWidth + (span - 1) * GapX;

    private Vector2 ComputeCardVisualDimensions(HistoricalCardShellKind kind, float slotW)
    {
        switch (kind)
        {
            case HistoricalCardShellKind.SmallItem:
            {
                // 精准 1:2 小卡幅
                float w = Mathf.Min(slotW, Mathf.Floor(_rowHeight * 0.52f));
                return new Vector2(w, _rowHeight);
            }
            case HistoricalCardShellKind.MediumItem:
            {
                // 精准 2 格中卡幅（略收于 slotW 保持黄金比例不拉胖）
                float w = Mathf.Min(slotW, Mathf.Floor(_rowHeight * 1.00f));
                return new Vector2(w, _rowHeight);
            }
            case HistoricalCardShellKind.LargeItem:
            {
                // 精准 3 格大卡幅（3:2 霸气实体宽幅）
                float w = Mathf.Min(slotW, Mathf.Floor(_rowHeight * 1.52f));
                return new Vector2(w, _rowHeight);
            }
            default:
            {
                // 技能 1:1 圆形徽章
                float side = Mathf.Floor(Mathf.Min(slotW, _rowHeight) * 0.88f);
                return new Vector2(side, side);
            }
        }
    }

    private void EnsurePoolSize(int desiredCount)
    {
        if (_cellPool.Length >= desiredCount) return;

        int oldLen = _cellPool.Length;
        var next = new GridCellView[desiredCount];
        Array.Copy(_cellPool, next, oldLen);
        for (int i = oldLen; i < desiredCount; i++)
        {
            next[i] = CreatePooledCell(i);
            _freePoolSlots.Push(i);
        }
        _cellPool = next;
    }

    private GridCellView CreatePooledCell(int poolSlot)
    {
        var cell = new GridCellView { PoolSlot = poolSlot };

        // 1. 纯透明根定位与点击命中容器（彻底无外框冷蓝底盒！）
        var rootGo = new GameObject("CardCell_" + poolSlot, typeof(RectTransform), typeof(Image), typeof(Button));
        rootGo.transform.SetParent(_contentRect, false);
        var rootRt = rootGo.GetComponent<RectTransform>();
        rootRt.anchorMin = new Vector2(0f, 1f);
        rootRt.anchorMax = new Vector2(0f, 1f);
        rootRt.pivot = new Vector2(0f, 1f);
        rootRt.sizeDelta = new Vector2(_unitWidth * 2f, _rowHeight);
        rootRt.anchoredPosition = OffscreenParkPos;

        var hitImg = rootGo.GetComponent<Image>();
        hitImg.color = Color.clear; // 完全透明：仅接管射线点击与悬停
        hitImg.raycastTarget = false;

        var btn = rootGo.GetComponent<Button>();
        btn.transition = Selectable.Transition.None;
        btn.interactable = false;
        int capturedSlot = poolSlot;
        btn.onClick.AddListener(() => OnCellClicked(capturedSlot));

        var hover = rootGo.AddComponent<CellHoverRelay>();
        hover.Owner = this;
        hover.PoolSlot = poolSlot;

        // 2. 中心缩放容器（悬停时平滑 1.0 -> 1.07）
        var scaleGo = new GameObject("ScaleRoot", typeof(RectTransform));
        scaleGo.transform.SetParent(rootRt, false);
        var scaleRt = scaleGo.GetComponent<RectTransform>();
        scaleRt.anchorMin = Vector2.zero;
        scaleRt.anchorMax = Vector2.one;
        scaleRt.pivot = new Vector2(0.5f, 0.5f);
        scaleRt.offsetMin = Vector2.zero;
        scaleRt.offsetMax = Vector2.zero;

        // 3. 居中实体卡幅框（精确匹配 Small/Medium/Large/Skill 原版比例）
        var cardFrameGo = new GameObject("CardFrame", typeof(RectTransform));
        cardFrameGo.transform.SetParent(scaleRt, false);
        var cardFrameRt = cardFrameGo.GetComponent<RectTransform>();
        cardFrameRt.anchorMin = new Vector2(0.5f, 0.5f);
        cardFrameRt.anchorMax = new Vector2(0.5f, 0.5f);
        cardFrameRt.pivot = new Vector2(0.5f, 0.5f);
        cardFrameRt.anchoredPosition = Vector2.zero;
        cardFrameRt.sizeDelta = new Vector2(_unitWidth * 2f, _rowHeight);

        // 4. 柔和古铜金光晕描边（放在卡幅外扩 5px，悬停/选中时柔和亮起）
        var glowGo = new GameObject("HoverGlow", typeof(RectTransform), typeof(Image));
        glowGo.transform.SetParent(cardFrameRt, false);
        var glowRt = glowGo.GetComponent<RectTransform>();
        glowRt.anchorMin = Vector2.zero;
        glowRt.anchorMax = Vector2.one;
        glowRt.offsetMin = new Vector2(-5f, -5f);
        glowRt.offsetMax = new Vector2(5f, 5f);
        var glowImg = glowGo.GetComponent<Image>();
        glowImg.sprite = BazaarNativeSkin.GoldEdgeSprite;
        glowImg.type = Image.Type.Sliced;
        glowImg.pixelsPerUnitMultiplier = 2.0f;
        glowImg.color = Color.clear;
        glowImg.raycastTarget = false;
        glowGo.SetActive(false);

        // 5. 无底盒金属框 L1 瞬时占位 / 降级层（原版 2D 壳体未就绪时 0ms 瞬时展示）
        var fbRootGo = new GameObject("FallbackCard", typeof(RectTransform));
        fbRootGo.transform.SetParent(cardFrameRt, false);
        var fbRootRt = fbRootGo.GetComponent<RectTransform>();
        fbRootRt.anchorMin = Vector2.zero;
        fbRootRt.anchorMax = Vector2.one;
        fbRootRt.offsetMin = Vector2.zero;
        fbRootRt.offsetMax = Vector2.zero;

        var fbArtGo = new GameObject("Art", typeof(RectTransform), typeof(RawImage));
        fbArtGo.transform.SetParent(fbRootRt, false);
        var fbArtRt = fbArtGo.GetComponent<RectTransform>();
        fbArtRt.anchorMin = Vector2.zero;
        fbArtRt.anchorMax = Vector2.one;
        fbArtRt.offsetMin = new Vector2(4f, 4f);
        fbArtRt.offsetMax = new Vector2(-4f, -4f);
        var fbArtImg = fbArtGo.GetComponent<RawImage>();
        fbArtImg.material = null;
        fbArtImg.color = BazaarNativeSkin.ColPanelDark;
        fbArtImg.raycastTarget = false;

        var fbFrameGo = new GameObject("MetalFrame", typeof(RectTransform), typeof(Image));
        fbFrameGo.transform.SetParent(fbRootRt, false);
        var fbFrameRt = fbFrameGo.GetComponent<RectTransform>();
        fbFrameRt.anchorMin = Vector2.zero;
        fbFrameRt.anchorMax = Vector2.one;
        fbFrameRt.offsetMin = Vector2.zero;
        fbFrameRt.offsetMax = Vector2.zero;
        var fbFrameImg = fbFrameGo.GetComponent<Image>();
        fbFrameImg.sprite = BazaarNativeSkin.PanelFrameSprite;
        fbFrameImg.type = Image.Type.Sliced;
        fbFrameImg.pixelsPerUnitMultiplier = 2.2f;
        fbFrameImg.color = BazaarNativeSkin.GetTierColor(0);
        fbFrameImg.raycastTarget = false;

        var fbRingGo = new GameObject("SkillRing", typeof(RectTransform), typeof(Image));
        fbRingGo.transform.SetParent(fbRootRt, false);
        var fbRingRt = fbRingGo.GetComponent<RectTransform>();
        fbRingRt.anchorMin = Vector2.zero;
        fbRingRt.anchorMax = Vector2.one;
        fbRingRt.offsetMin = new Vector2(-1f, -1f);
        fbRingRt.offsetMax = new Vector2(1f, 1f);
        var fbRingImg = fbRingGo.GetComponent<Image>();
        fbRingImg.sprite = _spriteSkillRing;
        fbRingImg.color = Color.white;
        fbRingImg.raycastTarget = false;
        fbRingGo.SetActive(false);

        // 6. 真·原版 2D 实体卡壳体挂载层（与 CardFrame 1:1 重合）
        var mountGo = new GameObject("VanillaShellMount", typeof(RectTransform));
        mountGo.transform.SetParent(cardFrameRt, false);
        var mountRt = mountGo.GetComponent<RectTransform>();
        mountRt.anchorMin = Vector2.zero;
        mountRt.anchorMax = Vector2.one;
        mountRt.offsetMin = Vector2.zero;
        mountRt.offsetMax = Vector2.zero;

        // 7. 悬停底部轻浮半透明暗皮革铭牌（常态关闭，保持卡面 100% 纯净！）
        var plaqueGo = new GameObject("HoverPlaque", typeof(RectTransform), typeof(Image));
        plaqueGo.transform.SetParent(cardFrameRt, false);
        var plaqueRt = plaqueGo.GetComponent<RectTransform>();
        plaqueRt.anchorMin = new Vector2(0f, 0f);
        plaqueRt.anchorMax = new Vector2(1f, 0f);
        plaqueRt.pivot = new Vector2(0.5f, 0f);
        plaqueRt.offsetMin = new Vector2(5f, 5f);
        plaqueRt.offsetMax = new Vector2(-5f, 38f);
        var plaqueBg = plaqueGo.GetComponent<Image>();
        plaqueBg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        plaqueBg.type = Image.Type.Sliced;
        plaqueBg.color = WithAlpha(BazaarNativeSkin.ColPanelDark, 0.90f);
        plaqueBg.raycastTarget = false;

        var topRuleGo = new GameObject("TopRule", typeof(RectTransform), typeof(Image));
        topRuleGo.transform.SetParent(plaqueRt, false);
        var topRuleRt = topRuleGo.GetComponent<RectTransform>();
        topRuleRt.anchorMin = new Vector2(0f, 1f);
        topRuleRt.anchorMax = new Vector2(1f, 1f);
        topRuleRt.pivot = new Vector2(0.5f, 1f);
        topRuleRt.offsetMin = new Vector2(4f, -1.5f);
        topRuleRt.offsetMax = new Vector2(-4f, 0f);
        var topRuleImg = topRuleGo.GetComponent<Image>();
        topRuleImg.sprite = BazaarNativeSkin.DividerSprite;
        topRuleImg.color = WithAlpha(BazaarNativeSkin.ColAccentGold, 0.78f);
        topRuleImg.raycastTarget = false;

        var titleGo = new GameObject("Title", typeof(RectTransform));
        titleGo.transform.SetParent(plaqueRt, false);
        var titleRt = titleGo.GetComponent<RectTransform>();
        titleRt.anchorMin = Vector2.zero;
        titleRt.anchorMax = Vector2.one;
        titleRt.offsetMin = new Vector2(7f, 2f);
        titleRt.offsetMax = new Vector2(-42f, -3f);
        var titleTmp = titleGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) titleTmp.font = _font;
        titleTmp.fontSize = 13f;
        titleTmp.fontStyle = FontStyles.Bold;
        titleTmp.color = BazaarNativeSkin.ColInkBright;
        titleTmp.alignment = TextAlignmentOptions.MidlineLeft;
        titleTmp.textWrappingMode = TextWrappingModes.NoWrap;
        titleTmp.overflowMode = TextOverflowModes.Ellipsis;
        titleTmp.richText = false;
        titleTmp.raycastTarget = false;

        var verGo = new GameObject("VerTag", typeof(RectTransform));
        verGo.transform.SetParent(plaqueRt, false);
        var verRt = verGo.GetComponent<RectTransform>();
        verRt.anchorMin = new Vector2(1f, 0f);
        verRt.anchorMax = new Vector2(1f, 1f);
        verRt.pivot = new Vector2(1f, 0.5f);
        verRt.offsetMin = new Vector2(-40f, 2f);
        verRt.offsetMax = new Vector2(-6f, -3f);
        var verTmp = verGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) verTmp.font = _font;
        verTmp.fontSize = 11f;
        verTmp.fontStyle = FontStyles.Bold;
        verTmp.color = BazaarNativeSkin.ColAccentGold;
        verTmp.alignment = TextAlignmentOptions.MidlineRight;
        verTmp.textWrappingMode = TextWrappingModes.NoWrap;
        verTmp.overflowMode = TextOverflowModes.Overflow;
        verTmp.richText = false;
        verTmp.raycastTarget = false;
        plaqueGo.SetActive(false);

        // 8. 已启用历史版本右上角精致鎏金角标（如 v12.0）
        var badgeGo = new GameObject("EnabledVersionBadge", typeof(RectTransform), typeof(Image));
        badgeGo.transform.SetParent(cardFrameRt, false);
        var badgeRt = badgeGo.GetComponent<RectTransform>();
        badgeRt.anchorMin = new Vector2(1f, 1f);
        badgeRt.anchorMax = new Vector2(1f, 1f);
        badgeRt.pivot = new Vector2(1f, 1f);
        badgeRt.anchoredPosition = new Vector2(-6f, -6f);
        badgeRt.sizeDelta = new Vector2(52f, 22f);
        var badgeBg = badgeGo.GetComponent<Image>();
        badgeBg.sprite = _spritePill;
        badgeBg.type = Image.Type.Sliced;
        badgeBg.color = BazaarNativeSkin.ColPrimaryGold;
        badgeBg.raycastTarget = false;

        var badgeEdgeGo = new GameObject("GoldRim", typeof(RectTransform), typeof(Image));
        badgeEdgeGo.transform.SetParent(badgeRt, false);
        var badgeEdgeRt = badgeEdgeGo.GetComponent<RectTransform>();
        badgeEdgeRt.anchorMin = Vector2.zero;
        badgeEdgeRt.anchorMax = Vector2.one;
        badgeEdgeRt.offsetMin = Vector2.zero;
        badgeEdgeRt.offsetMax = Vector2.zero;
        var badgeEdgeImg = badgeEdgeGo.GetComponent<Image>();
        badgeEdgeImg.sprite = BazaarNativeSkin.GoldEdgeSprite;
        badgeEdgeImg.type = Image.Type.Sliced;
        badgeEdgeImg.pixelsPerUnitMultiplier = 2.8f;
        badgeEdgeImg.color = BazaarNativeSkin.ColInkBright;
        badgeEdgeImg.raycastTarget = false;

        var badgeTxtGo = new GameObject("Text", typeof(RectTransform));
        badgeTxtGo.transform.SetParent(badgeRt, false);
        var badgeTxtRt = badgeTxtGo.GetComponent<RectTransform>();
        badgeTxtRt.anchorMin = Vector2.zero;
        badgeTxtRt.anchorMax = Vector2.one;
        badgeTxtRt.offsetMin = new Vector2(5f, 0f);
        badgeTxtRt.offsetMax = new Vector2(-5f, 0f);
        var badgeTmp = badgeTxtGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) badgeTmp.font = _font;
        badgeTmp.fontSize = 11f;
        badgeTmp.fontStyle = FontStyles.Bold;
        badgeTmp.color = BazaarNativeSkin.ColInkBright;
        badgeTmp.alignment = TextAlignmentOptions.Center;
        badgeTmp.textWrappingMode = TextWrappingModes.NoWrap;
        badgeTmp.overflowMode = TextOverflowModes.Ellipsis;
        badgeTmp.richText = false;
        badgeTmp.raycastTarget = false;
        badgeGo.SetActive(false);

        cell.RootRect = rootRt;
        cell.HitAreaImg = hitImg;
        cell.ClickButton = btn;
        cell.HoverRelay = hover;
        cell.ScaleRoot = scaleRt;
        cell.CardFrameRect = cardFrameRt;
        cell.FallbackRoot = fbRootGo;
        cell.FallbackArtImage = fbArtImg;
        cell.FallbackMetalFrame = fbFrameImg;
        cell.FallbackSkillRing = fbRingImg;
        cell.VanillaMountRect = mountRt;
        cell.HoverGlowImage = glowImg;
        cell.HoverPlaqueGo = plaqueGo;
        cell.HoverPlaqueBg = plaqueBg;
        cell.HoverPlaqueTopRule = topRuleImg;
        cell.HoverTitleText = titleTmp;
        cell.HoverVerText = verTmp;
        cell.EnabledBadgeGo = badgeGo;
        cell.EnabledBadgeRect = badgeRt;
        cell.EnabledBadgeBg = badgeBg;
        cell.EnabledBadgeEdge = badgeEdgeImg;
        cell.EnabledBadgeText = badgeTmp;
        return cell;
    }

    private void UpdateContentHeight()
    {
        float contentH = _totalRows > 0
            ? (PadY * 2f + _totalRows * _rowHeight + (_totalRows - 1) * GapY)
            : GetViewportHeight();
        contentH = Mathf.Max(contentH, GetViewportHeight());
        _contentRect.sizeDelta = new Vector2(0f, contentH);
    }

    // ── 事件驱动虚拟化核心（O(1) 行映射，0 Update 轮询，0 GC）────────────────

    private void OnScrollValueChanged(Vector2 _)
    {
        if (_suppressScrollCallback || !_initialized || _disposed) return;

        ScrollEventCount++;
        float curY = _contentRect.anchoredPosition.y;
        float now = Time.unscaledTime;
        float dt = Math.Max(0.008f, now - _lastScrollTime);
        float velPx = Math.Abs(curY - _lastScrollPosY) / dt;
        _lastScrollPosY = curY;
        _lastScrollTime = now;

        _thumbs?.NotifyScrollVelocity(velPx);
        UpdateVisibleRange(forceRebind: false);
    }

    private void UpdateVisibleRange(bool forceRebind)
    {
        long t0 = Stopwatch.GetTimestamp();

        if (_totalRows <= 0 || _filteredCount <= 0)
        {
            ParkAllCells();
            _lastFirstRow = -1;
            _lastEndRow = -1;
            RecordScrollTiming(t0);
            return;
        }

        float scrollY = Mathf.Max(0f, _contentRect.anchoredPosition.y);
        float viewH = GetViewportHeight();

        // 上下各留 1 行预载（视口外平顺衔接）
        int firstRow = Mathf.Clamp(Mathf.FloorToInt((scrollY - PadY) / _rowStride) - 1, 0, _totalRows - 1);
        int endRow = Mathf.Clamp(Mathf.CeilToInt((scrollY + viewH - PadY) / _rowStride) + 1, firstRow, _totalRows - 1);

        if (!forceRebind && firstRow == _lastFirstRow && endRow == _lastEndRow)
        {
            RecordScrollTiming(t0);
            return;
        }

        _lastFirstRow = firstRow;
        _lastEndRow = endRow;

        int startIdx = _rowStartIdx[firstRow];
        int endIdx = Math.Min(_filteredCount - 1, _rowStartIdx[endRow + 1] - 1);

        // 1. 回收越界槽位（同时把原版 2D 壳体归还到对应尺寸分型池，供新进视口卡 0ms 领用）
        _recyclePosScratch.Clear();
        foreach (var kv in _filteredPosToPoolSlot)
        {
            if (forceRebind || kv.Key < startIdx || kv.Key > endIdx)
            {
                _recyclePosScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _recyclePosScratch.Count; i++)
        {
            int oldPos = _recyclePosScratch[i];
            if (_filteredPosToPoolSlot.TryGetValue(oldPos, out int slot))
            {
                _filteredPosToPoolSlot.Remove(oldPos);
                ParkCell(_cellPool[slot]);
                _freePoolSlots.Push(slot);
                RecycleCount++;
            }
        }
        _recyclePosScratch.Clear();

        // 2. 为新进入视口的每个位置分配池槽并按货架坐标精准定位
        for (int pos = startIdx; pos <= endIdx; pos++)
        {
            if (_filteredPosToPoolSlot.ContainsKey(pos)) continue;
            if (_freePoolSlots.Count == 0) break;

            int slot = _freePoolSlots.Pop();
            GridCellView cell = _cellPool[slot];
            _filteredPosToPoolSlot[pos] = slot;
            BindCell(cell, pos);
        }

        RecordScrollTiming(t0);
    }

    private void ParkAllCells()
    {
        if (_filteredPosToPoolSlot.Count == 0) return;
        _recyclePosScratch.Clear();
        foreach (var kv in _filteredPosToPoolSlot) _recyclePosScratch.Add(kv.Key);
        for (int i = 0; i < _recyclePosScratch.Count; i++)
        {
            int pos = _recyclePosScratch[i];
            int slot = _filteredPosToPoolSlot[pos];
            _filteredPosToPoolSlot.Remove(pos);
            ParkCell(_cellPool[slot]);
            _freePoolSlots.Push(slot);
        }
        _recyclePosScratch.Clear();
    }

    private void ParkCell(GridCellView cell)
    {
        if (cell == null) return;
        if (_hoveredPoolSlot == cell.PoolSlot)
        {
            _hoveredPoolSlot = -1;
            OnEntryHovered?.Invoke(-1, default);
        }

        DetachShellToPool(cell);

        cell.BindEpoch++;
        cell.ShellUpgradeQueued = false;
        cell.BoundFilteredPos = -1;
        cell.BoundEntryIndex = -1;
        cell.BoundTemplateId = string.Empty;
        cell.BoundArtKey = string.Empty;
        cell.BoundThumbTex = null;
        cell.IsHovered = false;
        cell.IsParked = true;
        cell.CurrentScale = 1f;
        cell.TargetScale = 1f;
        cell.ScaleRoot.localScale = Vector3.one;
        cell.RootRect.anchoredPosition = OffscreenParkPos;
        cell.HitAreaImg.raycastTarget = false;
        cell.ClickButton.interactable = false;
        cell.FallbackArtImage.texture = null;
        if (cell.HoverPlaqueGo.activeSelf) cell.HoverPlaqueGo.SetActive(false);
        if (cell.HoverGlowImage.gameObject.activeSelf) cell.HoverGlowImage.gameObject.SetActive(false);
        if (cell.EnabledBadgeGo.activeSelf) cell.EnabledBadgeGo.SetActive(false);
    }

    private void BindCell(GridCellView cell, int filteredPos)
    {
        int entryIndex = _filteredIndices[filteredPos];
        if ((uint)entryIndex >= (uint)_allEntries.Length)
        {
            ParkCell(cell);
            return;
        }

        ref readonly CardSearchEntry entry = ref _allEntries[entryIndex];
        int row = _itemRow[filteredPos];
        int colStart = _itemColStart[filteredPos];
        byte span = _itemSpan[filteredPos];
        HistoricalCardShellKind kind = ResolveShellKind(in entry);
        byte tier = (byte)Math.Min((int)entry.LatestTier, 4);

        cell.BindEpoch++;
        cell.IsParked = false;
        cell.IsHovered = false;
        cell.CurrentScale = 1f;
        cell.TargetScale = 1f;
        cell.ScaleRoot.localScale = Vector3.one;
        cell.BoundFilteredPos = filteredPos;
        cell.BoundEntryIndex = entryIndex;
        cell.BoundTemplateId = entry.TemplateId ?? string.Empty;
        cell.BoundKind = kind;
        cell.BoundTier = tier;

        // 1. 纯数学绝对坐标 + 变宽货架尺寸（0 LayoutRebuilder / 0 SetSiblingIndex）
        float slotW = ComputeSlotWidth(span);
        float x = PadX + colStart * (_unitWidth + GapX);
        float y = -(PadY + row * _rowStride);
        cell.RootRect.anchoredPosition = new Vector2(x, y);
        cell.RootRect.sizeDelta = new Vector2(slotW, _rowHeight);
        cell.CardFrameRect.sizeDelta = ComputeCardVisualDimensions(kind, slotW);
        cell.HitAreaImg.raycastTarget = true;
        cell.ClickButton.interactable = true;

        // 2. 配置无底盒金属框占位样式与悬停光晕形态（技能用圆形古铜环/圆形光晕，物品用矩形金属框/矩形金边）
        bool isSkill = kind == HistoricalCardShellKind.Skill;
        Color tierCol = BazaarNativeSkin.GetTierColor(tier);
        cell.FallbackMetalFrame.color = tierCol;
        if (cell.FallbackMetalFrame.gameObject.activeSelf == isSkill)
        {
            cell.FallbackMetalFrame.gameObject.SetActive(!isSkill);
        }
        if (cell.FallbackSkillRing.gameObject.activeSelf != isSkill)
        {
            cell.FallbackSkillRing.gameObject.SetActive(isSkill);
        }
        if (isSkill)
        {
            cell.HoverGlowImage.sprite = _spriteSkillGlow;
            cell.HoverGlowImage.type = Image.Type.Simple;
        }
        else
        {
            cell.HoverGlowImage.sprite = BazaarNativeSkin.GoldEdgeSprite;
            cell.HoverGlowImage.type = Image.Type.Sliced;
            cell.HoverGlowImage.pixelsPerUnitMultiplier = 2.0f;
        }

        // 3. 悬停铭牌数据差量更新（常态隐藏，悬停即秒现，0 TMP 冗余重建）
        string title = !string.IsNullOrEmpty(entry.TitleZh) ? entry.TitleZh : (entry.TitleEn ?? string.Empty);
        if (!string.Equals(cell.BoundTitle, title, StringComparison.Ordinal))
        {
            cell.BoundTitle = title;
            cell.HoverTitleText.SetText(title);
        }

        byte verCnt = entry.HasHistory && entry.VersionCount > 1 ? entry.VersionCount : (byte)0;
        if (cell.BoundVersionCount != verCnt)
        {
            cell.BoundVersionCount = verCnt;
            if (verCnt > 1)
            {
                string vBadge = verCnt < s_versionBadges.Length ? s_versionBadges[verCnt] : (verCnt + "版");
                cell.HoverVerText.SetText(vBadge);
                if (!cell.HoverVerText.gameObject.activeSelf) cell.HoverVerText.gameObject.SetActive(true);
            }
            else if (cell.HoverVerText.gameObject.activeSelf)
            {
                cell.HoverVerText.gameObject.SetActive(false);
            }
        }

        // 4. 选中态与已启用版本鎏金角标
        cell.BoundEnabled = _isEnabledFn != null && _isEnabledFn(cell.BoundTemplateId);
        cell.BoundSelected = !string.IsNullOrEmpty(_selectedTemplateId)
            && string.Equals(cell.BoundTemplateId, _selectedTemplateId, StringComparison.OrdinalIgnoreCase);
        cell.BoundEnabledBadge = cell.BoundEnabled ? ResolveEnabledVersionBadge(cell.BoundTemplateId) : string.Empty;
        ApplyCellOverlays(cell);

        // 5. 0ms L1 缩略图即时绑定（未命中按世代异步回填）
        BindCellThumb(cell, entry.ArtKey ?? string.Empty, isSkill, entry.PrimaryHero);

        // 6. 优先 0ms 从同尺寸壳体池领用真·原版 2D 实体卡壳体；池空则入每帧 <=3.5ms 冷装配队列
        if (!TryAttachPooledShellImmediate(cell, kind, (ETier)tier))
        {
            if (!cell.FallbackRoot.activeSelf) cell.FallbackRoot.SetActive(true);
            EnqueueColdShellUpgrade(cell);
        }
    }

    private void BindCellThumb(GridCellView cell, string artKey, bool isSkill, string primaryHero)
    {
        cell.BoundArtKey = artKey;
        Texture2D cached = _thumbs != null ? _thumbs.TryGetCachedThumb(artKey) : null;
        cell.BoundThumbTex = cached;

        if (cached != null)
        {
            cell.FallbackArtImage.texture = cached;
            cell.FallbackArtImage.color = Color.white;
            if (cell.AttachedShell?.CardImage != null)
            {
                cell.AttachedShell.CardImage.material = null;
                cell.AttachedShell.CardImage.texture = cached;
                cell.AttachedShell.CardImage.color = Color.white;
            }
            return;
        }

        Color tint = GetWarmHeroPlaceholderTint(primaryHero);
        cell.FallbackArtImage.texture = null;
        cell.FallbackArtImage.color = tint;
        if (cell.AttachedShell?.CardImage != null)
        {
            cell.AttachedShell.CardImage.material = null;
            cell.AttachedShell.CardImage.texture = null;
            cell.AttachedShell.CardImage.color = tint;
        }

        if (_thumbs != null && !string.IsNullOrEmpty(artKey))
        {
            uint capturedEpoch = cell.BindEpoch;
            GridCellView capturedCell = cell;
            _thumbs.RequestThumb(
                artKey,
                isSkill,
                tex =>
                {
                    if (_disposed || capturedCell.BindEpoch != capturedEpoch || tex == null) return;
                    capturedCell.BoundThumbTex = tex;
                    if (capturedCell.FallbackArtImage != null)
                    {
                        capturedCell.FallbackArtImage.texture = tex;
                        capturedCell.FallbackArtImage.color = Color.white;
                    }
                    if (capturedCell.AttachedShell?.CardImage != null)
                    {
                        capturedCell.AttachedShell.CardImage.material = null;
                        capturedCell.AttachedShell.CardImage.texture = tex;
                        capturedCell.AttachedShell.CardImage.color = Color.white;
                    }
                },
                () => !_disposed && !capturedCell.IsParked && capturedCell.BindEpoch == capturedEpoch);
        }
    }

    // ── 真·原版 2D 实体卡壳体池与每帧 <= 3.5ms 冷装配引擎 ─────────────────────

    private void PrewarmVanillaShellPrefabs()
    {
        if (_thumbs == null) return;
        for (int k = 0; k < 4; k++)
        {
            HistoricalCardShellKind kind = (HistoricalCardShellKind)k;
            _thumbs.RequestVanillaShellPrefab(kind, prefab =>
            {
                if (_disposed || prefab == null) return;
                // 壳体预制体到位后，把在屏仍处于占位态的对应尺寸卡推进分帧升级
                for (int i = 0; i < _cellPool.Length; i++)
                {
                    var cell = _cellPool[i];
                    if (cell != null && !cell.IsParked && cell.AttachedShell == null && cell.BoundKind == kind)
                    {
                        EnqueueColdShellUpgrade(cell);
                    }
                }
            });
        }
    }

    private bool TryAttachPooledShellImmediate(GridCellView cell, HistoricalCardShellKind kind, ETier tier)
    {
        if (cell.AttachedShell != null)
        {
            if (cell.AttachedShell.Kind == kind)
            {
                SyncAttachedShellVisual(cell, cell.AttachedShell, tier);
                return true;
            }
            DetachShellToPool(cell);
        }

        Stack<VanillaShellInstance> free = _shellFreePools[(int)kind];
        while (free.Count > 0)
        {
            VanillaShellInstance inst = free.Pop();
            if (inst == null || inst.RootGo == null) continue;
            MountShellOnCell(cell, inst, tier);
            return true;
        }
        return false;
    }

    private void EnqueueColdShellUpgrade(GridCellView cell)
    {
        if (cell == null || cell.IsParked || cell.ShellUpgradeQueued) return;
        cell.ShellUpgradeQueued = true;
        _pendingShellUpgradeSlots.Enqueue(cell.PoolSlot);
        EnsureFramePumpScheduled();
    }

    private void PumpColdShellUpgrades()
    {
        if (_pendingShellUpgradeSlots.Count == 0 || _thumbs == null) return;
        if (_thumbs.IsFlingDeferred) return; // 高速甩屏时暂缓冷实例化，保持 60fps 零毛刺

        long t0 = Stopwatch.GetTimestamp();
        int createdShells = 0;
        int createdFrames = 0;
        int scanCap = _pendingShellUpgradeSlots.Count;

        for (int step = 0; step < scanCap && _pendingShellUpgradeSlots.Count > 0; step++)
        {
            if (createdShells >= MaxColdShellInstantiatesPerFrame
                || createdFrames >= MaxColdFrameInstantiatesPerFrame
                || ElapsedMsSince(t0) >= MaxColdBindBudgetMs)
            {
                break;
            }

            int slot = _pendingShellUpgradeSlots.Dequeue();
            if ((uint)slot >= (uint)_cellPool.Length) continue;
            GridCellView cell = _cellPool[slot];
            if (cell == null) continue;
            cell.ShellUpgradeQueued = false;
            if (cell.IsParked) continue;

            HistoricalCardShellKind kind = cell.BoundKind;
            ETier tier = (ETier)Math.Min((int)cell.BoundTier, 4);

            // 若已有壳体，仅补装对应品阶金属边框
            if (cell.AttachedShell != null && cell.AttachedShell.Kind == kind)
            {
                if (TryEnsureShellTierFrame(cell, cell.AttachedShell, tier, ref createdFrames))
                {
                    SyncAttachedShellVisual(cell, cell.AttachedShell, tier);
                }
                continue;
            }

            // 先尝试 O(1) 池内领用
            if (TryAttachPooledShellImmediate(cell, kind, tier))
            {
                continue;
            }

            // 壳体池达 32 上限时，直接保留无底盒金属框占位（0 泄漏、0 超预算）
            if (_allShellInstances.Count >= MaxVanillaShellInstances)
            {
                continue;
            }

            GameObject prefab = _thumbs.TryGetCachedShellPrefab(kind);
            if (prefab == null)
            {
                // 尚未就绪：确保触发一次异步预制体加载，等回调再唤醒
                _thumbs.RequestVanillaShellPrefab(kind, loaded =>
                {
                    if (!_disposed && loaded != null && !cell.IsParked && cell.AttachedShell == null && cell.BoundKind == kind)
                    {
                        EnqueueColdShellUpgrade(cell);
                    }
                });
                continue;
            }

            VanillaShellInstance inst = InstantiateVanillaShellSafe(kind, prefab);
            if (inst != null)
            {
                createdShells++;
                MountShellOnCell(cell, inst, tier);
                TryEnsureShellTierFrame(cell, inst, tier, ref createdFrames);
            }
        }
    }

    private VanillaShellInstance InstantiateVanillaShellSafe(HistoricalCardShellKind kind, GameObject prefab)
    {
        if (prefab == null || _shellParkRoot == null) return null;
        try
        {
            GameObject go = UnityEngine.Object.Instantiate(prefab, _shellParkRoot, worldPositionStays: false);
            go.name = "WallVanillaShell_" + kind + "_" + _allShellInstances.Count;
            go.layer = _gridRootGo != null ? _gridRootGo.layer : 5;

            var arf = go.GetComponent<AspectRatioFitter>();
            if (arf != null) arf.enabled = false;

            var rt = go.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
                rt.localScale = Vector3.one;
                rt.localPosition = new Vector3(rt.localPosition.x, rt.localPosition.y, 0f);
            }

            Component previewComp = _previewBaseType != null ? go.GetComponent(_previewBaseType) : null;
            if (previewComp == null)
            {
                UnityEngine.Object.Destroy(go);
                return null;
            }

            // 强制禁用原版全局悬停弹窗，打标直通覆盖层/视觉钩子
            _pbShowTooltipsField?.SetValue(previewComp, false);
            HistoricalPreviewRegistry.Mark(previewComp, new HistoricalPreviewTag("wall_shell", kind.ToString(), string.Empty, true));

            RawImage cardImg = _pbCardImageField?.GetValue(previewComp) as RawImage;
            Transform frameContainer = _pbFrameContainerField?.GetValue(previewComp) as Transform;
            if (cardImg == null)
            {
                HistoricalPreviewRegistry.Unmark(previewComp);
                UnityEngine.Object.Destroy(go);
                return null;
            }

            // 陈列墙卡面隐藏 2D 数值宝石组（保持卡画极致纯净，点击进入大舞台再展示完整动态宝石）
            if (_previewItemType != null && _previewItemType.IsInstanceOfType(previewComp) && _piGemGroupField != null)
            {
                if (_piGemGroupField.GetValue(previewComp) is Component gemComp && gemComp != null)
                {
                    gemComp.gameObject.SetActive(false);
                }
            }

            DisableChildRaycastsAndSorting(go);
            cardImg.material = null;
            cardImg.texture = null;
            cardImg.gameObject.SetActive(true);
            if (frameContainer != null) frameContainer.gameObject.SetActive(true);

            var inst = new VanillaShellInstance
            {
                Kind = kind,
                RootGo = go,
                RootRect = rt,
                PreviewComp = previewComp,
                CardImage = cardImg,
                FrameContainer = frameContainer,
                ActiveTierFrame = -1,
                OwnerPoolSlot = -1,
            };
            _allShellInstances.Add(inst);
            return inst;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalGrid.InstantiateShell", ex);
            return null;
        }
    }

    private void MountShellOnCell(GridCellView cell, VanillaShellInstance inst, ETier tier)
    {
        if (cell == null || inst == null || inst.RootGo == null) return;
        inst.OwnerPoolSlot = cell.PoolSlot;
        cell.AttachedShell = inst;

        inst.RootGo.transform.SetParent(cell.VanillaMountRect, worldPositionStays: false);
        if (inst.RootRect != null)
        {
            inst.RootRect.anchorMin = Vector2.zero;
            inst.RootRect.anchorMax = Vector2.one;
            inst.RootRect.pivot = new Vector2(0.5f, 0.5f);
            inst.RootRect.offsetMin = Vector2.zero;
            inst.RootRect.offsetMax = Vector2.zero;
            inst.RootRect.localScale = Vector3.one;
            inst.RootRect.localPosition = new Vector3(inst.RootRect.localPosition.x, inst.RootRect.localPosition.y, 0f);
        }
        inst.RootGo.SetActive(true);

        SyncAttachedShellVisual(cell, inst, tier);
    }

    private void SyncAttachedShellVisual(GridCellView cell, VanillaShellInstance inst, ETier tier)
    {
        if (cell == null || inst == null || inst.CardImage == null) return;

        // 贴图：立刻绑定已有的 0ms L1 缩略图，无闪黑
        if (cell.BoundThumbTex != null)
        {
            inst.CardImage.material = null;
            inst.CardImage.texture = cell.BoundThumbTex;
            inst.CardImage.color = Color.white;
        }
        else
        {
            inst.CardImage.material = null;
            inst.CardImage.texture = null;
            inst.CardImage.color = cell.FallbackArtImage != null ? cell.FallbackArtImage.color : BazaarNativeSkin.ColPanelDark;
        }

        int tierIdx = Math.Clamp((int)tier, 0, 4);
        bool hasFrame = inst.TierFrames[tierIdx] != null;
        if (hasFrame)
        {
            ActivateOnlyTierFrame(inst, tierIdx);
            if (cell.FallbackRoot.activeSelf) cell.FallbackRoot.SetActive(false);
        }
        else
        {
            // 该品阶金属框尚未在本壳体实例化：先尝试 0ms 缓存或走冷装配队列，同时先切去旧品阶框避免错阶
            ActivateOnlyTierFrame(inst, -1);
            int dummy = 0;
            if (_thumbs != null && _thumbs.TryGetCachedTierFramePrefab(inst.Kind, tier) != null)
            {
                if (TryEnsureShellTierFrame(cell, inst, tier, ref dummy))
                {
                    ActivateOnlyTierFrame(inst, tierIdx);
                    if (cell.FallbackRoot.activeSelf) cell.FallbackRoot.SetActive(false);
                    return;
                }
            }
            else if (_thumbs != null)
            {
                uint capturedEpoch = cell.BindEpoch;
                _thumbs.RequestVanillaTierFramePrefab(inst.Kind, tier, loadedFrame =>
                {
                    if (_disposed || loadedFrame == null || cell.IsParked || cell.BindEpoch != capturedEpoch) return;
                    if (cell.AttachedShell == inst) EnqueueColdShellUpgrade(cell);
                });
            }

            // 边框异步未就绪前，由无底盒金属占位层无缝托底（绝不出现裸图无框）
            if (!cell.FallbackRoot.activeSelf) cell.FallbackRoot.SetActive(true);
        }
    }

    private bool TryEnsureShellTierFrame(GridCellView cell, VanillaShellInstance inst, ETier tier, ref int createdFrames)
    {
        if (inst == null || inst.FrameContainer == null || _thumbs == null) return false;
        int tierIdx = Math.Clamp((int)tier, 0, 4);
        if (inst.TierFrames[tierIdx] != null)
        {
            ActivateOnlyTierFrame(inst, tierIdx);
            if (cell.FallbackRoot.activeSelf) cell.FallbackRoot.SetActive(false);
            return true;
        }

        GameObject framePrefab = _thumbs.TryGetCachedTierFramePrefab(inst.Kind, tier);
        if (framePrefab == null)
        {
            uint capturedEpoch = cell.BindEpoch;
            _thumbs.RequestVanillaTierFramePrefab(inst.Kind, tier, loadedFrame =>
            {
                if (_disposed || loadedFrame == null || cell.IsParked || cell.BindEpoch != capturedEpoch) return;
                if (cell.AttachedShell == inst) EnqueueColdShellUpgrade(cell);
            });
            return false;
        }

        try
        {
            GameObject fgo = UnityEngine.Object.Instantiate(framePrefab, inst.FrameContainer, worldPositionStays: false);
            fgo.name = "TierFrame_" + tier;
            fgo.layer = inst.RootGo.layer;
            if (fgo.transform is RectTransform frt)
            {
                frt.anchorMin = Vector2.zero;
                frt.anchorMax = Vector2.one;
                frt.offsetMin = Vector2.zero;
                frt.offsetMax = Vector2.zero;
                frt.localScale = Vector3.one;
                frt.localPosition = new Vector3(frt.localPosition.x, frt.localPosition.y, 0f);
            }
            DisableChildRaycastsAndSorting(fgo);
            inst.TierFrames[tierIdx] = fgo;
            createdFrames++;
            ActivateOnlyTierFrame(inst, tierIdx);
            if (cell.FallbackRoot.activeSelf) cell.FallbackRoot.SetActive(false);
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalGrid.InstantiateFrame", ex);
            return false;
        }
    }

    private static void ActivateOnlyTierFrame(VanillaShellInstance inst, int activeIdx)
    {
        if (inst == null) return;
        inst.ActiveTierFrame = activeIdx;
        for (int i = 0; i < inst.TierFrames.Length; i++)
        {
            GameObject f = inst.TierFrames[i];
            if (f != null)
            {
                bool shouldShow = i == activeIdx;
                if (f.activeSelf != shouldShow) f.SetActive(shouldShow);
            }
        }
    }

    private void DetachShellToPool(GridCellView cell)
    {
        if (cell == null || cell.AttachedShell == null) return;
        VanillaShellInstance inst = cell.AttachedShell;
        cell.AttachedShell = null;
        inst.OwnerPoolSlot = -1;

        if (inst.RootGo != null && _shellParkRoot != null)
        {
            if (inst.CardImage != null) inst.CardImage.texture = null;
            inst.RootGo.SetActive(false);
            inst.RootGo.transform.SetParent(_shellParkRoot, worldPositionStays: false);
            _shellFreePools[(int)inst.Kind].Push(inst);
        }
    }

    private static void DisableChildRaycastsAndSorting(GameObject root)
    {
        if (root == null) return;
        Graphic[] graphics = root.GetComponentsInChildren<Graphic>(includeInactive: true);
        for (int i = 0; i < graphics.Length; i++)
        {
            if (graphics[i] != null) graphics[i].raycastTarget = false;
        }
        Canvas[] canvases = root.GetComponentsInChildren<Canvas>(includeInactive: true);
        for (int i = 0; i < canvases.Length; i++)
        {
            if (canvases[i] != null) canvases[i].overrideSorting = false;
        }
    }

    // ── 悬停、点击、鎏金角标与自休眠动画泵（0 Update 轮询）─────────────────

    private void ApplyCellOverlays(GridCellView cell)
    {
        if (cell == null) return;

        // 1. 已启用历史版本右上角鎏金角标（常态优雅可见）
        if (cell.BoundEnabled)
        {
            string txt = string.IsNullOrEmpty(cell.BoundEnabledBadge) ? "已启用" : cell.BoundEnabledBadge;
            cell.EnabledBadgeText.SetText(txt);
            float badgeW = Mathf.Clamp(txt.Length * 7.6f + 16f, 44f, 76f);
            cell.EnabledBadgeRect.sizeDelta = new Vector2(badgeW, 22f);
            if (!cell.EnabledBadgeGo.activeSelf) cell.EnabledBadgeGo.SetActive(true);
        }
        else if (cell.EnabledBadgeGo.activeSelf)
        {
            cell.EnabledBadgeGo.SetActive(false);
        }

        // 2. 柔和古铜金光晕描边（悬停高亮，选中柔光，常态隐去保纯净）
        bool hoverActive = cell.IsHovered && !_isInputBlocked;
        if (hoverActive)
        {
            cell.HoverGlowImage.color = BazaarNativeSkin.ColAccentGold;
            if (!cell.HoverGlowImage.gameObject.activeSelf) cell.HoverGlowImage.gameObject.SetActive(true);
        }
        else if (cell.BoundSelected)
        {
            cell.HoverGlowImage.color = WithAlpha(BazaarNativeSkin.ColAccentGold, 0.72f);
            if (!cell.HoverGlowImage.gameObject.activeSelf) cell.HoverGlowImage.gameObject.SetActive(true);
        }
        else if (cell.HoverGlowImage.gameObject.activeSelf)
        {
            cell.HoverGlowImage.gameObject.SetActive(false);
        }

        // 3. 底部轻浮半透明暗皮革铭牌（仅悬停时显示，不悬停 100% 干净）
        if (cell.HoverPlaqueGo.activeSelf != hoverActive)
        {
            cell.HoverPlaqueGo.SetActive(hoverActive);
        }

        // 4. 中心微放大目标值（1.0 -> 1.07）
        float targetScale = hoverActive ? HoverScaleTarget : 1f;
        if (Mathf.Abs(cell.TargetScale - targetScale) > 0.0005f)
        {
            cell.TargetScale = targetScale;
            EnsureFramePumpScheduled();
        }
    }

    private void OnCellHoverChanged(int poolSlot, bool hovered)
    {
        if (_disposed || (uint)poolSlot >= (uint)_cellPool.Length) return;
        GridCellView cell = _cellPool[poolSlot];
        if (cell == null || cell.IsParked) return;

        if (_isInputBlocked)
        {
            if (cell.IsHovered)
            {
                cell.IsHovered = false;
                ApplyCellOverlays(cell);
            }
            return;
        }

        if (cell.IsHovered == hovered) return;
        cell.IsHovered = hovered;
        ApplyCellOverlays(cell);

        if (hovered)
        {
            if (_hoveredPoolSlot >= 0 && _hoveredPoolSlot != poolSlot && _hoveredPoolSlot < _cellPool.Length)
            {
                var prev = _cellPool[_hoveredPoolSlot];
                if (prev != null && prev.IsHovered)
                {
                    prev.IsHovered = false;
                    ApplyCellOverlays(prev);
                }
            }
            _hoveredPoolSlot = poolSlot;
            OnEntryHovered?.Invoke(cell.BoundEntryIndex, ComputeCellScreenRect(cell.CardFrameRect));
        }
        else if (_hoveredPoolSlot == poolSlot)
        {
            _hoveredPoolSlot = -1;
            OnEntryHovered?.Invoke(-1, default);
        }
    }

    private void OnCellClicked(int poolSlot)
    {
        if (_disposed || _isInputBlocked || (uint)poolSlot >= (uint)_cellPool.Length) return;
        GridCellView cell = _cellPool[poolSlot];
        if (cell == null || cell.IsParked || cell.BoundEntryIndex < 0) return;

        _selectedTemplateId = cell.BoundTemplateId;
        RefreshVisualStates(_isEnabledFn, _selectedTemplateId);

        // 优先派发 OnEntryClicked 再派发 OnEntrySelected，确保同帧消费方去重（避免双开/双音效）
        Rect screenRect = ComputeCellScreenRect(cell.CardFrameRect);
        OnEntryClicked?.Invoke(cell.BoundEntryIndex, screenRect);
        OnEntrySelected?.Invoke(cell.BoundEntryIndex);
    }

    private void ClearHoverStateForBlock()
    {
        ClearHoverStateInternal(notify: true);
    }

    private void ClearHoverStateInternal(bool notify)
    {
        bool hadHover = _hoveredPoolSlot >= 0;
        _hoveredPoolSlot = -1;
        for (int i = 0; i < _cellPool.Length; i++)
        {
            var cell = _cellPool[i];
            if (cell == null) continue;
            if (cell.IsHovered || Mathf.Abs(cell.TargetScale - 1f) > 0.0005f)
            {
                cell.IsHovered = false;
                ApplyCellOverlays(cell);
            }
        }
        if (notify && hadHover)
        {
            OnEntryHovered?.Invoke(-1, default);
        }
    }

    private void EnsureFramePumpScheduled()
    {
        if (_disposed || _framePumpScheduled) return;
        _framePumpScheduled = true;
        MainThreadDispatcher.EnqueueNextFrame(RunSelfSuspendingFramePump);
    }

    private void RunSelfSuspendingFramePump()
    {
        _framePumpScheduled = false;
        if (_disposed) return;

        bool anyAnim = StepHoverScaleAnimations(Mathf.Clamp(Time.unscaledDeltaTime, 0.004f, 0.05f));
        PumpColdShellUpgrades();

        if (anyAnim || _pendingShellUpgradeSlots.Count > 0)
        {
            EnsureFramePumpScheduled();
        }
    }

    private bool StepHoverScaleAnimations(float dt)
    {
        bool anyPending = false;
        float t = 1f - Mathf.Exp(-HoverScaleSpeed * dt);
        for (int i = 0; i < _cellPool.Length; i++)
        {
            GridCellView cell = _cellPool[i];
            if (cell == null || cell.IsParked) continue;
            float diff = cell.TargetScale - cell.CurrentScale;
            if (Mathf.Abs(diff) <= 0.001f)
            {
                if (cell.CurrentScale != cell.TargetScale)
                {
                    cell.CurrentScale = cell.TargetScale;
                    cell.ScaleRoot.localScale = new Vector3(cell.CurrentScale, cell.CurrentScale, 1f);
                }
                continue;
            }

            cell.CurrentScale += diff * t;
            if (Mathf.Abs(cell.TargetScale - cell.CurrentScale) <= 0.0015f)
            {
                cell.CurrentScale = cell.TargetScale;
            }
            else
            {
                anyPending = true;
            }
            cell.ScaleRoot.localScale = new Vector3(cell.CurrentScale, cell.CurrentScale, 1f);
        }
        return anyPending;
    }

    private void OnNativeSkinUpdated()
    {
        if (_disposed || !_initialized) return;
        if (_scrollbarTrackImg != null) _scrollbarTrackImg.color = WithAlpha(BazaarNativeSkin.ColInputWell, 0.78f);
        if (_scrollbarHandleImg != null) _scrollbarHandleImg.color = BazaarNativeSkin.ColRuleGold;

        Sprite frameSpr = BazaarNativeSkin.PanelFrameSprite;
        Sprite goldEdgeSpr = BazaarNativeSkin.GoldEdgeSprite;
        Sprite leatherSpr = BazaarNativeSkin.LeatherGroundSprite;
        Sprite divSpr = BazaarNativeSkin.DividerSprite;

        for (int i = 0; i < _cellPool.Length; i++)
        {
            var cell = _cellPool[i];
            if (cell == null) continue;
            if (cell.FallbackMetalFrame != null) cell.FallbackMetalFrame.sprite = frameSpr;
            if (cell.HoverGlowImage != null && cell.BoundKind != HistoricalCardShellKind.Skill)
            {
                cell.HoverGlowImage.sprite = goldEdgeSpr;
            }
            if (cell.HoverPlaqueBg != null) cell.HoverPlaqueBg.sprite = leatherSpr;
            if (cell.HoverPlaqueTopRule != null) cell.HoverPlaqueTopRule.sprite = divSpr;
            if (cell.EnabledBadgeEdge != null) cell.EnabledBadgeEdge.sprite = goldEdgeSpr;
        }
    }

    private Rect ComputeCellScreenRect(RectTransform rt)
    {
        if (rt == null) return default;
        rt.GetWorldCorners(_worldCornersScratch);
        Canvas rootCanvas = _gridRootCanvas != null ? _gridRootCanvas.rootCanvas : null;
        Camera cam = (rootCanvas != null && rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
            ? rootCanvas.worldCamera
            : null;

        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;
        for (int i = 0; i < 4; i++)
        {
            Vector2 sp = RectTransformUtility.WorldToScreenPoint(cam, _worldCornersScratch[i]);
            if (sp.x < minX) minX = sp.x;
            if (sp.y < minY) minY = sp.y;
            if (sp.x > maxX) maxX = sp.x;
            if (sp.y > maxY) maxY = sp.y;
        }
        return Rect.MinMaxRect(minX, minY, maxX, maxY);
    }

    private string ResolveEnabledVersionBadge(string templateId)
    {
        if (string.IsNullOrEmpty(templateId)) return "已启用";
        try
        {
            if (GetEnabledVersionBadgeFn != null)
            {
                string custom = GetEnabledVersionBadgeFn(templateId);
                if (!string.IsNullOrWhiteSpace(custom)) return NormalizeVersionBadge(custom);
            }
        }
        catch { }

        string stateKey = HistoricalCardIndexStore.Instance.GetSelectedStateKey(templateId);
        if (string.IsNullOrWhiteSpace(stateKey)) return "已启用";
        return FormatStateKeyToVersionBadge(stateKey);
    }

    private static string FormatStateKeyToVersionBadge(string stateKey)
    {
        if (s_stateKeyBadgeCache.TryGetValue(stateKey, out string cached)) return cached;

        string raw = stateKey.Trim();
        // 形如 "v59_12.0" / "v5_1.0.0" -> 剥离序数前缀得到 "v12.0" / "v1.0.0"
        int us = raw.IndexOf('_');
        string ver = (us > 0 && us + 1 < raw.Length) ? raw.Substring(us + 1) : raw;
        string result = NormalizeVersionBadge(ver);
        if (s_stateKeyBadgeCache.Count > 256) s_stateKeyBadgeCache.Clear();
        s_stateKeyBadgeCache[stateKey] = result;
        return result;
    }

    private static string NormalizeVersionBadge(string raw)
    {
        string s = (raw ?? string.Empty).Trim();
        if (s.Length == 0) return "已启用";
        if (s.Length > 10) s = s.Substring(0, 10);
        if (char.IsDigit(s[0])) return "v" + s;
        return s;
    }

    private static Color GetWarmHeroPlaceholderTint(string hero)
    {
        EHero eh = ParseHeroForTint(hero);
        Color hc = BazaarNativeSkin.GetHeroColor(eh);
        // 混合进深暖褐底色，绝不出现冷蓝或刺眼亮块
        return Color.Lerp(BazaarNativeSkin.ColPanelDark, hc, 0.24f);
    }

    private static EHero ParseHeroForTint(string hero)
    {
        if (string.IsNullOrWhiteSpace(hero)) return EHero.Common;
        if (hero.Equals("Vanessa", StringComparison.OrdinalIgnoreCase)) return EHero.Vanessa;
        if (hero.Equals("Pygmalien", StringComparison.OrdinalIgnoreCase)) return EHero.Pygmalien;
        if (hero.Equals("Dooley", StringComparison.OrdinalIgnoreCase)) return EHero.Dooley;
        if (hero.Equals("Mak", StringComparison.OrdinalIgnoreCase)) return EHero.Mak;
        if (hero.Equals("Stelle", StringComparison.OrdinalIgnoreCase)) return EHero.Stelle;
        if (hero.Equals("Jules", StringComparison.OrdinalIgnoreCase)) return EHero.Jules;
        if (hero.Equals("Karnok", StringComparison.OrdinalIgnoreCase)) return EHero.Karnok;
        if (hero.Equals("Hero8", StringComparison.OrdinalIgnoreCase)
            || hero.Equals("The Dragons", StringComparison.OrdinalIgnoreCase)
            || hero.Equals("TheDragons", StringComparison.OrdinalIgnoreCase)) return EHero.Hero8;
        return EHero.Common;
    }

    private static Color WithAlpha(Color c, float a) => new(c.r, c.g, c.b, a);

    private static double ElapsedMsSince(long startTs) =>
        (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;

    private void RecordScrollTiming(long startTs)
    {
        double ms = ElapsedMsSince(startTs);
        LastScrollMs = ms;
        if (ms > PeakScrollMs) PeakScrollMs = ms;
    }

    private static void EnsureShellReflection()
    {
        if (_shellReflReady) return;
        _shellReflReady = true;
        try
        {
            _previewBaseType = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewBase");
            if (_previewBaseType != null)
            {
                _pbCardImageField = AccessTools.Field(_previewBaseType, "_cardImage");
                _pbFrameContainerField = AccessTools.Field(_previewBaseType, "_frameContainer");
                _pbShowTooltipsField = AccessTools.Field(_previewBaseType, "_showTooltips");
            }
            _previewItemType = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewItem");
            if (_previewItemType != null)
            {
                _piGemGroupField = AccessTools.Field(_previewItemType, "_gemGroupController");
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalGrid.ShellRefl", ex);
        }
    }

    // ── 一次性轻精灵烘焙（胶囊 + 暖暗炭古铜技能圆环）──────────────────────────

    private void BuildSharedSprites()
    {
        _texPill = BakeRoundedRectTexture(24, 11);
        _spritePill = Sprite.Create(_texPill, new Rect(0, 0, 24, 24), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(11, 11, 11, 11));
        _spritePill.hideFlags = HideFlags.HideAndDontSave;

        _texSkillRing = BakeSkillCircleFrameTexture(64);
        _spriteSkillRing = Sprite.Create(_texSkillRing, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);
        _spriteSkillRing.hideFlags = HideFlags.HideAndDontSave;

        _texSkillGlow = BakeSkillCircleGlowTexture(64);
        _spriteSkillGlow = Sprite.Create(_texSkillGlow, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);
        _spriteSkillGlow.hideFlags = HideFlags.HideAndDontSave;
    }

    private static Texture2D BakeRoundedRectTexture(int size, float radius)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false, linear: false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };

        Color32[] px = new Color32[size * size];
        float half = (size - 1) * 0.5f;
        float innerHalf = half - radius;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = Mathf.Max(0f, Mathf.Abs(x - half) - innerHalf);
                float dy = Mathf.Max(0f, Mathf.Abs(y - half) - innerHalf);
                float dist = Mathf.Sqrt(dx * dx + dy * dy) - radius;
                float alpha = Mathf.Clamp01(0.5f - dist);
                px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }
        }

        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeSkillCircleFrameTexture(int size)
    {
        // 圆外柔和融入温和暗褐炭墙面（ColCalmCardWall: 19,17,16）+ 圆周 3px 古铜鎏金圈，无需 Stencil Mask
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false, linear: false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };

        Color32[] px = new Color32[size * size];
        float c = (size - 1) * 0.5f;
        float rOuter = c - 1.5f;
        float rInner = rOuter - 3.0f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Mathf.Sqrt(dx * dx + dy * dy);

                if (r <= rInner)
                {
                    px[y * size + x] = new Color32(0, 0, 0, 0);
                }
                else if (r <= rOuter)
                {
                    float edge = Mathf.Clamp01((r - rInner) * 1.2f) * Mathf.Clamp01((rOuter - r) * 1.4f + 0.55f);
                    px[y * size + x] = new Color32(219, 168, 76, (byte)Mathf.RoundToInt(edge * 245f));
                }
                else
                {
                    float fade = Mathf.Clamp01((r - rOuter) * 1.6f);
                    px[y * size + x] = new Color32(19, 17, 16, (byte)Mathf.RoundToInt(fade * 255f));
                }
            }
        }

        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeSkillCircleGlowTexture(int size)
    {
        // 技能卡悬停柔和环形古铜光晕（圆外透明渐隐、圆周柔和亮金，贴合圆形技能徽章）
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false, linear: false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };

        Color32[] px = new Color32[size * size];
        float c = (size - 1) * 0.5f;
        float rMid = c - 3.5f;
        float halfBand = 3.2f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float d = Mathf.Abs(r - rMid);
                float alpha = d >= halfBand ? 0f : Mathf.Pow(1f - d / halfBand, 1.35f);
                px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 245f));
            }
        }

        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private void DestroySharedSprites()
    {
        DestroyUnityObj(ref _spritePill);
        DestroyUnityObj(ref _spriteSkillRing);
        DestroyUnityObj(ref _spriteSkillGlow);
        DestroyUnityObj(ref _texPill);
        DestroyUnityObj(ref _texSkillRing);
        DestroyUnityObj(ref _texSkillGlow);
    }

    private static void DestroyUnityObj<T>(ref T obj) where T : UnityEngine.Object
    {
        if (obj != null)
        {
            try { UnityEngine.Object.Destroy(obj); } catch { }
            obj = null;
        }
    }
}
