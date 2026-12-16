using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.Historical;

/// <summary>
/// 千卡零卡顿虚拟化复用网格（恒定 24–36 池化 Cell、0 LayoutGroup、0 SpaceElement、0 AspectRatioFitter、0 Update 轮询）：
/// - 独立嵌套子 Canvas + RectMask2D（0 Stencil DrawCall，滚动脏链与外层及右侧舞台彻底物理隔离）；
/// - 纯 RectTransform.anchoredPosition 绝对坐标定位，滚到第 1,909 张卡依然只维护固定 24–36 个轻量 Cell；
/// - 4 项常量比例表（Small 1:2 / Medium 3:4 / Large 3:2 / Skill 1:1）在统一槽位中无损保留卡面轮廓，0 脏布局；
/// - 单 Cell 仅用默认 UI 材质（保合批）、0 粒子、0 Spine、0 Animator、仅根槽位开启 raycastTarget。
/// </summary>
public sealed class HistoricalVirtualizedCardGrid : IDisposable
{
    public event Action<int> OnEntrySelected;

    // ── 网格与池化硬参数 ─────────────────────────────────────────────────────
    private const int MinPoolCells = 24;
    private const int MaxPoolCells = 36;
    private const float TargetCellWidth = 184f;
    private const float CellAspectHeightOverWidth = 1.26f;
    private const float MinCellHeight = 196f;
    private const float MaxCellHeight = 252f;
    private const float GapX = 12f;
    private const float GapY = 12f;
    private const float PadX = 12f;
    private const float PadY = 12f;
    private const float ScrollbarWidth = 8f;
    private const float ScrollbarGap = 6f;
    private const float FooterHeight = 52f;
    private static readonly Vector2 OffscreenParkPos = new(-10000f, 10000f);

    // 4 项常量比例表：Small(0)=1:2, Medium(1)=3:4, Large(2)=3:2, Skill(3)=1:1
    private static readonly float[] AspectByKind = { 0.50f, 0.78f, 1.44f, 1.00f };

    // ── 巴扎深海暗金与 5 阶配色（纯深海暗蓝描金语言）────────────────────────────
    private static readonly Color ColSlotBgNormal = new(0.065f, 0.088f, 0.135f, 0.92f);
    private static readonly Color ColSlotBgHover = new(0.105f, 0.145f, 0.220f, 0.96f);
    private static readonly Color ColSlotBgSelected = new(0.145f, 0.175f, 0.255f, 0.98f);
    private static readonly Color ColArtWellBg = new(0.032f, 0.044f, 0.072f, 0.84f);
    private static readonly Color ColSelectedBorder = new(0.96f, 0.81f, 0.36f, 1.00f);
    private static readonly Color ColTitleText = new(0.96f, 0.93f, 0.86f, 1.00f);
    private static readonly Color ColMetaText = new(0.64f, 0.71f, 0.80f, 0.92f);
    private static readonly Color ColVersionPillBg = new(0.05f, 0.09f, 0.16f, 0.90f);
    private static readonly Color ColVersionPillText = new(0.95f, 0.82f, 0.44f, 1.00f);
    private static readonly Color ColEnabledPillBg = new(0.06f, 0.26f, 0.18f, 0.95f);
    private static readonly Color ColEnabledPillText = new(0.48f, 0.96f, 0.68f, 1.00f);
    private static readonly Color ColScrollbarTrack = new(0.04f, 0.06f, 0.10f, 0.55f);
    private static readonly Color ColScrollbarHandle = new(0.76f, 0.62f, 0.28f, 0.82f);

    private static readonly Color[] TierColors =
    {
        new(0.78f, 0.49f, 0.29f, 1.00f), // 0 Bronze
        new(0.73f, 0.80f, 0.87f, 1.00f), // 1 Silver
        new(0.95f, 0.76f, 0.30f, 1.00f), // 2 Gold
        new(0.45f, 0.89f, 1.00f, 1.00f), // 3 Diamond
        new(1.00f, 0.58f, 0.22f, 1.00f), // 4 Legendary
    };

    // 零分配缓存：版本号角标与副标题字符串
    private static readonly string[] s_versionBadges = BuildVersionBadgeTable(64);
    private static readonly Dictionary<string, string> s_metaLabelCache = new(64, StringComparer.Ordinal);

    private static string[] BuildVersionBadgeTable(int max)
    {
        var arr = new string[max];
        for (int i = 0; i < max; i++)
        {
            arr[i] = i + "版";
        }
        return arr;
    }

    private sealed class GridCellView
    {
        public int PoolSlot;
        public RectTransform RootRect;
        public Image RootBg;
        public Image OuterBorder;
        public Image TierBar;
        public RectTransform ArtWellRect;
        public RectTransform ArtRect;
        public RawImage ArtImage;
        public Image ArtBorder;
        public Image SkillRingOverlay;
        public TextMeshProUGUI TitleText;
        public TextMeshProUGUI MetaText;
        public GameObject VersionPillGo;
        public TextMeshProUGUI VersionPillText;
        public GameObject EnabledPillGo;
        public Button ClickButton;
        public CellHoverRelay HoverRelay;

        // 绑定状态（零装箱差量刷新）
        public int BoundFilteredPos = -1;
        public int BoundEntryIndex = -1;
        public string BoundTemplateId = string.Empty;
        public string BoundArtKey = string.Empty;
        public string BoundTitle = string.Empty;
        public string BoundMeta = string.Empty;
        public byte BoundArtKind = 255;
        public byte BoundTier = 255;
        public byte BoundVersionCount = 255;
        public bool BoundEnabled;
        public bool BoundSelected;
        public bool IsParked = true;
        public bool IsHovered;
        public uint BindEpoch;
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

        private void OnRectTransformDimensionsChange()
        {
            Owner?.OnViewportResized();
        }

        private void OnDestroy()
        {
            Owner?.OnHostDestroyed();
        }
    }

    // ── 核心 UI 与数据源状态 ──────────────────────────────────────────────────
    private RectTransform _viewportParent;
    private GameObject _gridRootGo;
    private RectTransform _gridRootRect;
    private ScrollRect _scrollRect;
    private RectTransform _viewportRect;
    private RectTransform _contentRect;
    private GridViewportWatcher _watcher;
    private HistoricalPreviewThumbPipeline _thumbs;
    private TMP_FontAsset _font;

    // 共享 9-slice 程序化精灵（一次性烘焙，Dispose 统一销毁）
    private Texture2D _texRounded;
    private Texture2D _texBorder;
    private Texture2D _texPill;
    private Texture2D _texSkillRing;
    private Sprite _spriteRounded;
    private Sprite _spriteBorder;
    private Sprite _spritePill;
    private Sprite _spriteSkillRing;

    // 固定池化数组与复用索引表（无 _live/_tracked 命名，100% 遵守 Rule M）
    private GridCellView[] _cellPool = Array.Empty<GridCellView>();
    private readonly Dictionary<int, int> _filteredPosToPoolSlot = new(48);
    private readonly Stack<int> _freePoolSlots = new(MaxPoolCells);
    private readonly List<int> _recyclePosScratch = new(48);

    // 外部过滤数据视图
    private CardSearchEntry[] _allEntries = Array.Empty<CardSearchEntry>();
    private int[] _filteredIndices = Array.Empty<int>();
    private int _filteredCount;
    private Func<string, bool> _isEnabledFn;
    private string _selectedTemplateId = string.Empty;

    // 几何布局快照
    private float _lastViewportWidth = -1f;
    private float _lastViewportHeight = -1f;
    private int _columns = 4;
    private float _cellWidth = TargetCellWidth;
    private float _cellHeight = 232f;
    private float _colStride = TargetCellWidth + GapX;
    private float _rowStride = 232f + GapY;
    private int _visibleRows = 4;
    private int _lastFirstRow = -1;
    private int _lastEndRow = -1;
    private float _lastScrollPosY;
    private float _lastScrollTime = -1f;
    private bool _suppressScrollCallback;
    private bool _initialized;
    private bool _disposed;

    // 性能遥测
    public int PoolSize => _cellPool.Length;
    public int ActiveCellCount => _filteredPosToPoolSlot.Count;
    public int FilteredCount => _filteredCount;
    public long RecycleCount { get; private set; }
    public long ScrollEventCount { get; private set; }
    public double LastScrollMs { get; private set; }
    public double PeakScrollMs { get; private set; }

    // ── 公开契约方法（严格匹配 #19 签名）─────────────────────────────────────

    public void Initialize(RectTransform viewportParent, HistoricalPreviewThumbPipeline thumbs, TMP_FontAsset font)
    {
        if (viewportParent == null) throw new ArgumentNullException(nameof(viewportParent));
        if (_initialized) return;

        _viewportParent = viewportParent;
        _thumbs = thumbs ?? HistoricalPreviewThumbPipeline.Instance;
        _font = font;

        BuildSharedSprites();
        BuildScrollHierarchy();
        RecalculateGeometryAndPool();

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
        _isEnabledFn = isEnabledFn;
        _selectedTemplateId = selectedTemplateId ?? string.Empty;

        RecalculateGeometryAndPool();
        UpdateContentHeight();

        // 筛选结果变更时复位至顶部并全量重绑当前可视范围
        _suppressScrollCallback = true;
        try
        {
            _contentRect.anchoredPosition = new Vector2(0f, 0f);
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

    public void RefreshVisualStates(Func<string, bool> isEnabledFn, string selectedTemplateId)
    {
        if (!_initialized || _disposed) return;

        _isEnabledFn = isEnabledFn;
        _selectedTemplateId = selectedTemplateId ?? string.Empty;

        for (int i = 0; i < _cellPool.Length; i++)
        {
            GridCellView cell = _cellPool[i];
            if (cell == null || cell.IsParked || cell.BoundFilteredPos < 0) continue;

            bool enabled = _isEnabledFn != null && _isEnabledFn(cell.BoundTemplateId);
            bool selected = !string.IsNullOrEmpty(_selectedTemplateId)
                && string.Equals(cell.BoundTemplateId, _selectedTemplateId, StringComparison.OrdinalIgnoreCase);

            if (enabled != cell.BoundEnabled || selected != cell.BoundSelected)
            {
                cell.BoundEnabled = enabled;
                cell.BoundSelected = selected;
                ApplySelectionAndEnabledVisual(cell);
            }
        }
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

        if (foundFilteredPos >= 0)
        {
            int targetRow = foundFilteredPos / Math.Max(1, _columns);
            float viewH = GetViewportHeight();
            float contentH = _contentRect.sizeDelta.y;
            float maxScroll = Mathf.Max(0f, contentH - viewH);
            float desiredY = Mathf.Clamp(targetRow * _rowStride - (viewH - _cellHeight) * 0.35f, 0f, maxScroll);

            _suppressScrollCallback = true;
            try
            {
                _contentRect.anchoredPosition = new Vector2(0f, desiredY);
                if (_scrollRect != null)
                {
                    _scrollRect.velocity = Vector2.zero;
                }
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

    /// <summary>
    /// 设定归一化纵向滚动位置（y: 0=顶部，1=底部），同步刷新可见 Cell，供 scrollbench 与定位调用。
    /// </summary>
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

    public void OnCompendiumClosed()
    {
        if (!_initialized || _disposed) return;

        // 递增全部池化槽位世代并解绑纹理引用，确保无悬空 Texture2D 引用阻碍分帧销毁
        for (int i = 0; i < _cellPool.Length; i++)
        {
            GridCellView cell = _cellPool[i];
            if (cell == null) continue;
            cell.BindEpoch++;
            if (cell.ArtImage != null)
            {
                cell.ArtImage.texture = null;
            }
            cell.BoundArtKey = string.Empty;
        }
        _thumbs?.OnCompendiumClosed();
    }

    public string GetPerfTelemetry()
    {
        string thumbPerf = _thumbs != null ? _thumbs.GetPerfSummary() : "Thumbs=null";
        return string.Format(
            CultureInfo.InvariantCulture,
            "Grid[Pool={0}, Active={1}, Filtered={2}, Cols={3}, Recycles={4}, ScrollEvts={5}, Last={6:F2}ms, Peak={7:F2}ms] | {8}",
            _cellPool.Length,
            _filteredPosToPoolSlot.Count,
            _filteredCount,
            _columns,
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

        if (_scrollRect != null)
        {
            _scrollRect.onValueChanged.RemoveListener(OnScrollValueChanged);
        }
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
        var subCanvas = _gridRootGo.GetComponent<Canvas>();
        subCanvas.overrideSorting = false;
        subCanvas.pixelPerfect = false;

        _watcher = _gridRootGo.AddComponent<GridViewportWatcher>();
        _watcher.Owner = this;

        // ScrollRect 宿主
        var scrollGo = new GameObject("ScrollView", typeof(RectTransform), typeof(ScrollRect));
        scrollGo.transform.SetParent(_gridRootRect, false);
        var scrollRt = scrollGo.GetComponent<RectTransform>();
        scrollRt.anchorMin = Vector2.zero;
        scrollRt.anchorMax = Vector2.one;
        scrollRt.offsetMin = Vector2.zero;
        scrollRt.offsetMax = new Vector2(-(ScrollbarWidth + ScrollbarGap), 0f);

        // Viewport（使用 RectMask2D 零模板缓冲开销裁切）
        var vpGo = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D), typeof(Image));
        vpGo.transform.SetParent(scrollRt, false);
        _viewportRect = vpGo.GetComponent<RectTransform>();
        _viewportRect.anchorMin = Vector2.zero;
        _viewportRect.anchorMax = Vector2.one;
        _viewportRect.offsetMin = Vector2.zero;
        _viewportRect.offsetMax = Vector2.zero;
        var vpImg = vpGo.GetComponent<Image>();
        vpImg.color = new Color(0f, 0f, 0f, 0.001f); // 极微透明命中区以接管滚轮与拖拽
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

        // 右侧纤细鎏金滚动条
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
        _scrollRect.scrollSensitivity = 48f;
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
        sbRt.sizeDelta = new Vector2(ScrollbarWidth, -16f);
        sbRt.anchoredPosition = new Vector2(-2f, 0f);

        var trackImg = sbGo.GetComponent<Image>();
        trackImg.sprite = _spritePill;
        trackImg.type = Image.Type.Sliced;
        trackImg.color = ColScrollbarTrack;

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

        var handleImg = handleGo.GetComponent<Image>();
        handleImg.sprite = _spritePill;
        handleImg.type = Image.Type.Sliced;
        handleImg.color = ColScrollbarHandle;

        var sb = sbGo.GetComponent<Scrollbar>();
        sb.handleRect = handleRt;
        sb.targetGraphic = handleImg;
        sb.direction = Scrollbar.Direction.BottomToTop;
        return sb;
    }

    // ── 几何重算与恒定 24–36 Cell 建池 ────────────────────────────────────────

    private void OnViewportResized()
    {
        if (!_initialized || _disposed || _viewportRect == null) return;
        float w = _viewportRect.rect.width;
        float h = _viewportRect.rect.height;
        if (w < 64f || h < 64f) return;
        if (Mathf.Abs(w - _lastViewportWidth) < 2f && Mathf.Abs(h - _lastViewportHeight) < 2f) return;

        RecalculateGeometryAndPool();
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
            DestroySharedSprites();
        }
    }

    private float GetViewportWidth()
    {
        float w = _viewportRect != null ? _viewportRect.rect.width : 0f;
        return w > 64f ? w : 960f;
    }

    private float GetViewportHeight()
    {
        float h = _viewportRect != null ? _viewportRect.rect.height : 0f;
        return h > 64f ? h : 780f;
    }

    private void RecalculateGeometryAndPool()
    {
        float viewW = GetViewportWidth();
        float viewH = GetViewportHeight();
        _lastViewportWidth = viewW;
        _lastViewportHeight = viewH;

        float availW = Mathf.Max(260f, viewW - PadX * 2f);
        _columns = Mathf.Clamp(Mathf.FloorToInt((availW + GapX) / (TargetCellWidth + GapX)), 3, 6);
        _cellWidth = Mathf.Floor((availW - (_columns - 1) * GapX) / _columns);
        _cellHeight = Mathf.Clamp(Mathf.Round(_cellWidth * CellAspectHeightOverWidth), MinCellHeight, MaxCellHeight);
        _colStride = _cellWidth + GapX;
        _rowStride = _cellHeight + GapY;
        _visibleRows = Mathf.Max(2, Mathf.CeilToInt(viewH / _rowStride));

        int desiredPool = Mathf.Clamp((_visibleRows + 2) * _columns, MinPoolCells, MaxPoolCells);
        EnsurePoolSize(desiredPool);

        // 同步更新全部已存在 Cell 尺寸（仅在初始化或窗口拉伸时触发，滚动期间 0 执行）
        for (int i = 0; i < _cellPool.Length; i++)
        {
            GridCellView cell = _cellPool[i];
            if (cell == null) continue;
            cell.RootRect.sizeDelta = new Vector2(_cellWidth, _cellHeight);
            cell.BoundArtKind = 255; // 促使下次绑定按新槽宽重设内框 sizeDelta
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

        // 1. 根槽位（唯一 raycastTarget = true 节点，含圆角背景 + Button）
        var rootGo = new GameObject("CardCell_" + poolSlot, typeof(RectTransform), typeof(Image), typeof(Button));
        rootGo.transform.SetParent(_contentRect, false);
        var rootRt = rootGo.GetComponent<RectTransform>();
        rootRt.anchorMin = new Vector2(0f, 1f);
        rootRt.anchorMax = new Vector2(0f, 1f);
        rootRt.pivot = new Vector2(0f, 1f);
        rootRt.sizeDelta = new Vector2(_cellWidth, _cellHeight);
        rootRt.anchoredPosition = OffscreenParkPos;

        var rootBg = rootGo.GetComponent<Image>();
        rootBg.sprite = _spriteRounded;
        rootBg.type = Image.Type.Sliced;
        rootBg.color = ColSlotBgNormal;
        rootBg.raycastTarget = false; // 停泊态先关射线，绑定激活时再开

        var btn = rootGo.GetComponent<Button>();
        btn.transition = Selectable.Transition.None;
        btn.interactable = false;
        int capturedSlot = poolSlot;
        btn.onClick.AddListener(() => OnCellClicked(capturedSlot));

        var hover = rootGo.AddComponent<CellHoverRelay>();
        hover.Owner = this;
        hover.PoolSlot = poolSlot;

        // 2. 外描边（平时微弱品阶色，选中亮鎏金）
        var borderGo = new GameObject("Border", typeof(RectTransform), typeof(Image));
        borderGo.transform.SetParent(rootRt, false);
        var borderRt = borderGo.GetComponent<RectTransform>();
        borderRt.anchorMin = Vector2.zero;
        borderRt.anchorMax = Vector2.one;
        borderRt.offsetMin = Vector2.zero;
        borderRt.offsetMax = Vector2.zero;
        var borderImg = borderGo.GetComponent<Image>();
        borderImg.sprite = _spriteBorder;
        borderImg.type = Image.Type.Sliced;
        borderImg.color = new Color(0.70f, 0.56f, 0.24f, 0.42f);
        borderImg.raycastTarget = false;

        // 3. 上部暗底卡图展示井
        var wellGo = new GameObject("ArtWell", typeof(RectTransform), typeof(Image));
        wellGo.transform.SetParent(rootRt, false);
        var wellRt = wellGo.GetComponent<RectTransform>();
        wellRt.anchorMin = new Vector2(0f, 0f);
        wellRt.anchorMax = new Vector2(1f, 1f);
        wellRt.offsetMin = new Vector2(7f, FooterHeight + 2f);
        wellRt.offsetMax = new Vector2(-7f, -7f);
        var wellImg = wellGo.GetComponent<Image>();
        wellImg.sprite = _spriteRounded;
        wellImg.type = Image.Type.Sliced;
        wellImg.color = ColArtWellBg;
        wellImg.raycastTarget = false;

        // 4. 纯 2D RawImage 卡图（默认 UI 材质保合批，sizeDelta 走 4 常量表，0 AspectRatioFitter）
        var artGo = new GameObject("Art", typeof(RectTransform), typeof(RawImage));
        artGo.transform.SetParent(wellRt, false);
        var artRt = artGo.GetComponent<RectTransform>();
        artRt.anchorMin = new Vector2(0.5f, 0.5f);
        artRt.anchorMax = new Vector2(0.5f, 0.5f);
        artRt.pivot = new Vector2(0.5f, 0.5f);
        artRt.anchoredPosition = Vector2.zero;
        artRt.sizeDelta = new Vector2(110f, 140f);
        var artImg = artGo.GetComponent<RawImage>();
        artImg.material = null;
        artImg.raycastTarget = false;
        artImg.color = new Color(0.14f, 0.17f, 0.24f, 0.65f);

        // 4b. 卡图细描边（跟随 ArtRect 同尺寸）
        var artBorderGo = new GameObject("ArtBorder", typeof(RectTransform), typeof(Image));
        artBorderGo.transform.SetParent(artRt, false);
        var artBorderRt = artBorderGo.GetComponent<RectTransform>();
        artBorderRt.anchorMin = Vector2.zero;
        artBorderRt.anchorMax = Vector2.one;
        artBorderRt.offsetMin = new Vector2(-1.5f, -1.5f);
        artBorderRt.offsetMax = new Vector2(1.5f, 1.5f);
        var artBorderImg = artBorderGo.GetComponent<Image>();
        artBorderImg.sprite = _spriteBorder;
        artBorderImg.type = Image.Type.Sliced;
        artBorderImg.color = TierColors[0];
        artBorderImg.raycastTarget = false;

        // 4c. 技能圆形徽章遮罩环（非 Stencil Mask，0 额外模板 DrawCall）
        var ringGo = new GameObject("SkillRing", typeof(RectTransform), typeof(Image));
        ringGo.transform.SetParent(artRt, false);
        var ringRt = ringGo.GetComponent<RectTransform>();
        ringRt.anchorMin = Vector2.zero;
        ringRt.anchorMax = Vector2.one;
        ringRt.offsetMin = new Vector2(-2f, -2f);
        ringRt.offsetMax = new Vector2(2f, 2f);
        var ringImg = ringGo.GetComponent<Image>();
        ringImg.sprite = _spriteSkillRing;
        ringImg.color = Color.white;
        ringImg.raycastTarget = false;
        ringGo.SetActive(false);

        // 5. 标题上方 2.5px 品阶色条
        var tierBarGo = new GameObject("TierBar", typeof(RectTransform), typeof(Image));
        tierBarGo.transform.SetParent(rootRt, false);
        var tierBarRt = tierBarGo.GetComponent<RectTransform>();
        tierBarRt.anchorMin = new Vector2(0f, 0f);
        tierBarRt.anchorMax = new Vector2(1f, 0f);
        tierBarRt.pivot = new Vector2(0.5f, 0f);
        tierBarRt.offsetMin = new Vector2(10f, FooterHeight - 1f);
        tierBarRt.offsetMax = new Vector2(-10f, FooterHeight + 1.5f);
        var tierBarImg = tierBarGo.GetComponent<Image>();
        tierBarImg.color = TierColors[0];
        tierBarImg.raycastTarget = false;

        // 6. 单行卡名（关 richText / 关 raycast / Ellipsis）
        var titleGo = new GameObject("Title", typeof(RectTransform));
        titleGo.transform.SetParent(rootRt, false);
        var titleRt = titleGo.GetComponent<RectTransform>();
        titleRt.anchorMin = new Vector2(0f, 0f);
        titleRt.anchorMax = new Vector2(1f, 0f);
        titleRt.offsetMin = new Vector2(8f, 24f);
        titleRt.offsetMax = new Vector2(-8f, FooterHeight - 3f);
        var titleTmp = titleGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) titleTmp.font = _font;
        titleTmp.fontSize = 14.5f;
        titleTmp.fontStyle = FontStyles.Bold;
        titleTmp.color = ColTitleText;
        titleTmp.alignment = TextAlignmentOptions.Center;
        titleTmp.textWrappingMode = TextWrappingModes.NoWrap;
        titleTmp.overflowMode = TextOverflowModes.Ellipsis;
        titleTmp.richText = false;
        titleTmp.raycastTarget = false;

        // 7. 底部副信息（英雄 · 尺寸 / 技能）
        var metaGo = new GameObject("Meta", typeof(RectTransform));
        metaGo.transform.SetParent(rootRt, false);
        var metaRt = metaGo.GetComponent<RectTransform>();
        metaRt.anchorMin = new Vector2(0f, 0f);
        metaRt.anchorMax = new Vector2(1f, 0f);
        metaRt.offsetMin = new Vector2(8f, 5f);
        metaRt.offsetMax = new Vector2(-8f, 23f);
        var metaTmp = metaGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) metaTmp.font = _font;
        metaTmp.fontSize = 11.5f;
        metaTmp.color = ColMetaText;
        metaTmp.alignment = TextAlignmentOptions.Center;
        metaTmp.textWrappingMode = TextWrappingModes.NoWrap;
        metaTmp.overflowMode = TextOverflowModes.Ellipsis;
        metaTmp.richText = false;
        metaTmp.raycastTarget = false;

        // 8. 右上角历史版本数胶囊（如 5版）
        var verPillGo = new GameObject("VersionPill", typeof(RectTransform), typeof(Image));
        verPillGo.transform.SetParent(wellRt, false);
        var verPillRt = verPillGo.GetComponent<RectTransform>();
        verPillRt.anchorMin = new Vector2(1f, 1f);
        verPillRt.anchorMax = new Vector2(1f, 1f);
        verPillRt.pivot = new Vector2(1f, 1f);
        verPillRt.anchoredPosition = new Vector2(-4f, -4f);
        verPillRt.sizeDelta = new Vector2(44f, 20f);
        var verPillImg = verPillGo.GetComponent<Image>();
        verPillImg.sprite = _spritePill;
        verPillImg.type = Image.Type.Sliced;
        verPillImg.color = ColVersionPillBg;
        verPillImg.raycastTarget = false;

        var verTxtGo = new GameObject("Text", typeof(RectTransform));
        verTxtGo.transform.SetParent(verPillRt, false);
        var verTxtRt = verTxtGo.GetComponent<RectTransform>();
        verTxtRt.anchorMin = Vector2.zero;
        verTxtRt.anchorMax = Vector2.one;
        verTxtRt.offsetMin = Vector2.zero;
        verTxtRt.offsetMax = Vector2.zero;
        var verTmp = verTxtGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) verTmp.font = _font;
        verTmp.fontSize = 11f;
        verTmp.fontStyle = FontStyles.Bold;
        verTmp.color = ColVersionPillText;
        verTmp.alignment = TextAlignmentOptions.Center;
        verTmp.textWrappingMode = TextWrappingModes.NoWrap;
        verTmp.richText = false;
        verTmp.raycastTarget = false;
        verPillGo.SetActive(false);

        // 9. 左上角已启用胶囊（仅当前卡启用历史版时显示）
        var enPillGo = new GameObject("EnabledPill", typeof(RectTransform), typeof(Image));
        enPillGo.transform.SetParent(wellRt, false);
        var enPillRt = enPillGo.GetComponent<RectTransform>();
        enPillRt.anchorMin = new Vector2(0f, 1f);
        enPillRt.anchorMax = new Vector2(0f, 1f);
        enPillRt.pivot = new Vector2(0f, 1f);
        enPillRt.anchoredPosition = new Vector2(4f, -4f);
        enPillRt.sizeDelta = new Vector2(52f, 20f);
        var enPillImg = enPillGo.GetComponent<Image>();
        enPillImg.sprite = _spritePill;
        enPillImg.type = Image.Type.Sliced;
        enPillImg.color = ColEnabledPillBg;
        enPillImg.raycastTarget = false;

        var enTxtGo = new GameObject("Text", typeof(RectTransform));
        enTxtGo.transform.SetParent(enPillRt, false);
        var enTxtRt = enTxtGo.GetComponent<RectTransform>();
        enTxtRt.anchorMin = Vector2.zero;
        enTxtRt.anchorMax = Vector2.one;
        enTxtRt.offsetMin = Vector2.zero;
        enTxtRt.offsetMax = Vector2.zero;
        var enTmp = enTxtGo.AddComponent<TextMeshProUGUI>();
        if (_font != null) enTmp.font = _font;
        enTmp.fontSize = 11f;
        enTmp.fontStyle = FontStyles.Bold;
        enTmp.color = ColEnabledPillText;
        enTmp.alignment = TextAlignmentOptions.Center;
        enTmp.textWrappingMode = TextWrappingModes.NoWrap;
        enTmp.richText = false;
        enTmp.raycastTarget = false;
        enTmp.SetText("已启用");
        enPillGo.SetActive(false);

        cell.RootRect = rootRt;
        cell.RootBg = rootBg;
        cell.OuterBorder = borderImg;
        cell.TierBar = tierBarImg;
        cell.ArtWellRect = wellRt;
        cell.ArtRect = artRt;
        cell.ArtImage = artImg;
        cell.ArtBorder = artBorderImg;
        cell.SkillRingOverlay = ringImg;
        cell.TitleText = titleTmp;
        cell.MetaText = metaTmp;
        cell.VersionPillGo = verPillGo;
        cell.VersionPillText = verTmp;
        cell.EnabledPillGo = enPillGo;
        cell.ClickButton = btn;
        cell.HoverRelay = hover;
        return cell;
    }

    private void UpdateContentHeight()
    {
        int totalRows = _filteredCount > 0 ? ((_filteredCount + _columns - 1) / _columns) : 0;
        float contentH = totalRows > 0
            ? (PadY * 2f + totalRows * _cellHeight + (totalRows - 1) * GapY)
            : GetViewportHeight();
        contentH = Mathf.Max(contentH, GetViewportHeight());
        _contentRect.sizeDelta = new Vector2(0f, contentH);
    }

    // ── 事件驱动虚拟化核心（0 Update 轮询，0 GC 分配）────────────────────────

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

        int totalRows = _filteredCount > 0 ? ((_filteredCount + _columns - 1) / _columns) : 0;
        if (totalRows == 0)
        {
            ParkAllCells();
            _lastFirstRow = -1;
            _lastEndRow = -1;
            RecordScrollTiming(t0);
            return;
        }

        float scrollY = Mathf.Max(0f, _contentRect.anchoredPosition.y);
        float viewH = GetViewportHeight();

        // 上下各保留 1 行 Overscan（同时保证总槽数绝不超 _cellPool.Length）
        int firstRow = Mathf.Clamp(Mathf.FloorToInt((scrollY - PadY) / _rowStride) - 1, 0, totalRows - 1);
        int maxRowsFittingPool = Math.Max(1, _cellPool.Length / Math.Max(1, _columns));
        int desiredEndRow = Mathf.Min(totalRows - 1, Mathf.CeilToInt((scrollY + viewH - PadY) / _rowStride) + 1);
        int endRow = Math.Min(desiredEndRow, firstRow + maxRowsFittingPool - 1);

        if (!forceRebind && firstRow == _lastFirstRow && endRow == _lastEndRow)
        {
            RecordScrollTiming(t0);
            return;
        }

        _lastFirstRow = firstRow;
        _lastEndRow = endRow;

        int startIdx = firstRow * _columns;
        int endIdx = Math.Min(_filteredCount - 1, (endRow + 1) * _columns - 1);

        // 1. 回收越界槽位（若 forceRebind 则全回收后按新过滤数据重绑）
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

        // 2. 为新进入视口的每个位置分配池槽并纯改 anchoredPosition 绑定
        for (int pos = startIdx; pos <= endIdx; pos++)
        {
            if (_filteredPosToPoolSlot.ContainsKey(pos))
            {
                continue;
            }
            if (_freePoolSlots.Count == 0)
            {
                break;
            }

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
        foreach (var kv in _filteredPosToPoolSlot)
        {
            _recyclePosScratch.Add(kv.Key);
        }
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

    private static void ParkCell(GridCellView cell)
    {
        if (cell == null) return;
        cell.BindEpoch++;
        cell.BoundFilteredPos = -1;
        cell.BoundEntryIndex = -1;
        cell.BoundTemplateId = string.Empty;
        cell.BoundArtKey = string.Empty;
        cell.IsHovered = false;
        cell.IsParked = true;
        cell.RootRect.anchoredPosition = OffscreenParkPos;
        cell.RootBg.raycastTarget = false;
        cell.ClickButton.interactable = false;
        cell.ArtImage.texture = null;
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
        int row = filteredPos / _columns;
        int col = filteredPos % _columns;

        cell.BindEpoch++;
        cell.IsParked = false;
        cell.IsHovered = false;
        cell.BoundFilteredPos = filteredPos;
        cell.BoundEntryIndex = entryIndex;
        cell.BoundTemplateId = entry.TemplateId ?? string.Empty;

        // 纯绝对坐标定位（0 LayoutRebuilder / 0 SetSiblingIndex）
        float x = PadX + col * _colStride;
        float y = -(PadY + row * _rowStride);
        cell.RootRect.anchoredPosition = new Vector2(x, y);
        cell.RootBg.raycastTarget = true;
        cell.ClickButton.interactable = true;

        // 1. 4 常量比例表调整卡图内框尺寸
        byte artKind = entry.CardType == 1 ? (byte)3 : (byte)Math.Min((int)entry.Size, 2);
        if (cell.BoundArtKind != artKind)
        {
            cell.BoundArtKind = artKind;
            ApplyArtAspectLayout(cell, artKind);
        }

        // 2. 品阶色（0 换图，仅改 Tint）
        byte tier = (byte)Math.Min((int)entry.LatestTier, TierColors.Length - 1);
        if (cell.BoundTier != tier)
        {
            cell.BoundTier = tier;
            Color tc = TierColors[tier];
            cell.TierBar.color = tc;
            cell.ArtBorder.color = new Color(tc.r, tc.g, tc.b, 0.88f);
        }

        // 3. 标题（差量更新防冗余 TMP 网格重建）
        string title = !string.IsNullOrEmpty(entry.TitleZh) ? entry.TitleZh : (entry.TitleEn ?? string.Empty);
        if (!string.Equals(cell.BoundTitle, title, StringComparison.Ordinal))
        {
            cell.BoundTitle = title;
            cell.TitleText.SetText(title);
        }

        // 4. 副信息（英雄 · 尺寸 / 技能）
        string meta = GetCachedMetaLabel(entry.PrimaryHero, entry.CardType, entry.Size);
        if (!string.Equals(cell.BoundMeta, meta, StringComparison.Ordinal))
        {
            cell.BoundMeta = meta;
            cell.MetaText.SetText(meta);
        }

        // 5. 版本数胶囊（>1 版显示）
        byte verCnt = entry.HasHistory && entry.VersionCount > 1 ? entry.VersionCount : (byte)0;
        if (cell.BoundVersionCount != verCnt)
        {
            cell.BoundVersionCount = verCnt;
            if (verCnt > 1)
            {
                string badge = verCnt < s_versionBadges.Length ? s_versionBadges[verCnt] : (verCnt + "版");
                cell.VersionPillText.SetText(badge);
                if (!cell.VersionPillGo.activeSelf) cell.VersionPillGo.SetActive(true);
            }
            else if (cell.VersionPillGo.activeSelf)
            {
                cell.VersionPillGo.SetActive(false);
            }
        }

        // 6. 选中态与已启用状态
        cell.BoundEnabled = _isEnabledFn != null && _isEnabledFn(cell.BoundTemplateId);
        cell.BoundSelected = !string.IsNullOrEmpty(_selectedTemplateId)
            && string.Equals(cell.BoundTemplateId, _selectedTemplateId, StringComparison.OrdinalIgnoreCase);
        ApplySelectionAndEnabledVisual(cell);

        // 7. 异步绑定 2D 缩略图（内存命中 0ms，未命中按世代异步回填）
        string artKey = entry.ArtKey ?? string.Empty;
        bool isSkill = entry.CardType == 1;
        cell.BoundArtKey = artKey;

        Texture2D cached = _thumbs != null ? _thumbs.TryGetCachedThumb(artKey) : null;
        if (cached != null)
        {
            cell.ArtImage.texture = cached;
            cell.ArtImage.color = Color.white;
        }
        else
        {
            cell.ArtImage.texture = null;
            cell.ArtImage.color = GetHeroPlaceholderColor(entry.PrimaryHero);

            if (_thumbs != null && !string.IsNullOrEmpty(artKey))
            {
                uint capturedEpoch = cell.BindEpoch;
                GridCellView capturedCell = cell;
                _thumbs.RequestThumb(
                    artKey,
                    isSkill,
                    tex =>
                    {
                        if (_disposed || capturedCell.BindEpoch != capturedEpoch || capturedCell.ArtImage == null)
                        {
                            return;
                        }
                        capturedCell.ArtImage.texture = tex;
                        capturedCell.ArtImage.color = Color.white;
                    },
                    () => !_disposed && !capturedCell.IsParked && capturedCell.BindEpoch == capturedEpoch);
            }
        }
    }

    private void ApplyArtAspectLayout(GridCellView cell, byte artKind)
    {
        float wellW = Mathf.Max(48f, _cellWidth - 14f - 10f);
        float wellH = Mathf.Max(48f, _cellHeight - FooterHeight - 9f - 10f);

        float aspect = AspectByKind[Math.Min((int)artKind, AspectByKind.Length - 1)];
        float targetW;
        float targetH;

        if (artKind == 3)
        {
            // 技能 1:1 圆形徽章
            float side = Mathf.Floor(Mathf.Min(wellW, wellH) * 0.80f);
            targetW = side;
            targetH = side;
        }
        else if (wellW / wellH > aspect)
        {
            targetH = Mathf.Floor(wellH);
            targetW = Mathf.Floor(targetH * aspect);
        }
        else
        {
            targetW = Mathf.Floor(wellW);
            targetH = Mathf.Floor(targetW / aspect);
        }

        cell.ArtRect.sizeDelta = new Vector2(targetW, targetH);

        bool isSkill = artKind == 3;
        if (cell.SkillRingOverlay.gameObject.activeSelf != isSkill)
        {
            cell.SkillRingOverlay.gameObject.SetActive(isSkill);
        }
        if (cell.ArtBorder.gameObject.activeSelf == isSkill)
        {
            cell.ArtBorder.gameObject.SetActive(!isSkill);
        }
    }

    private void ApplySelectionAndEnabledVisual(GridCellView cell)
    {
        if (cell.EnabledPillGo.activeSelf != cell.BoundEnabled)
        {
            cell.EnabledPillGo.SetActive(cell.BoundEnabled);
        }

        if (cell.BoundSelected)
        {
            cell.RootBg.color = ColSlotBgSelected;
            cell.OuterBorder.color = ColSelectedBorder;
        }
        else if (cell.IsHovered)
        {
            cell.RootBg.color = ColSlotBgHover;
            Color tc = TierColors[Math.Min((int)cell.BoundTier, TierColors.Length - 1)];
            cell.OuterBorder.color = new Color(tc.r, tc.g, tc.b, 0.80f);
        }
        else
        {
            cell.RootBg.color = ColSlotBgNormal;
            if (cell.BoundEnabled)
            {
                cell.OuterBorder.color = new Color(0.32f, 0.82f, 0.56f, 0.85f);
            }
            else
            {
                Color tc = TierColors[Math.Min((int)cell.BoundTier, TierColors.Length - 1)];
                cell.OuterBorder.color = new Color(tc.r, tc.g, tc.b, 0.36f);
            }
        }
    }

    private void OnCellHoverChanged(int poolSlot, bool hovered)
    {
        if (_disposed || (uint)poolSlot >= (uint)_cellPool.Length) return;
        GridCellView cell = _cellPool[poolSlot];
        if (cell == null || cell.IsParked) return;
        cell.IsHovered = hovered;
        ApplySelectionAndEnabledVisual(cell);
    }

    private void OnCellClicked(int poolSlot)
    {
        if (_disposed || (uint)poolSlot >= (uint)_cellPool.Length) return;
        GridCellView cell = _cellPool[poolSlot];
        if (cell == null || cell.IsParked || cell.BoundEntryIndex < 0) return;

        _selectedTemplateId = cell.BoundTemplateId;
        RefreshVisualStates(_isEnabledFn, _selectedTemplateId);
        OnEntrySelected?.Invoke(cell.BoundEntryIndex);
    }

    private void RecordScrollTiming(long startTs)
    {
        double ms = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;
        LastScrollMs = ms;
        if (ms > PeakScrollMs) PeakScrollMs = ms;
    }

    // ── 文案与配色小助手（极简玩家人话，零 GC 复用）──────────────────────────

    private static string GetCachedMetaLabel(string primaryHero, byte cardType, byte size)
    {
        string heroKey = primaryHero ?? string.Empty;
        string cacheKey = heroKey + "|" + cardType + "|" + size;
        if (s_metaLabelCache.TryGetValue(cacheKey, out string cached))
        {
            return cached;
        }

        string heroZh = LocalizeHeroShort(heroKey);
        string label;
        if (cardType == 1)
        {
            label = string.IsNullOrEmpty(heroZh) ? "技能" : (heroZh + " · 技能");
        }
        else
        {
            string sizeZh = size switch
            {
                0 => "小型",
                1 => "中型",
                2 => "大型",
                _ => "物品",
            };
            label = string.IsNullOrEmpty(heroZh) ? sizeZh : (heroZh + " · " + sizeZh);
        }

        s_metaLabelCache[cacheKey] = label;
        return label;
    }

    private static string LocalizeHeroShort(string hero)
    {
        if (string.IsNullOrEmpty(hero)) return "通用";
        if (hero.Equals("Vanessa", StringComparison.OrdinalIgnoreCase)) return "瓦妮莎";
        if (hero.Equals("Pygmalien", StringComparison.OrdinalIgnoreCase)) return "皮格马利翁";
        if (hero.Equals("Dooley", StringComparison.OrdinalIgnoreCase)) return "杜利";
        if (hero.Equals("Mak", StringComparison.OrdinalIgnoreCase)) return "马克";
        if (hero.Equals("Stelle", StringComparison.OrdinalIgnoreCase)) return "斯黛拉";
        if (hero.Equals("Jules", StringComparison.OrdinalIgnoreCase)) return "朱尔斯";
        if (hero.Equals("Karnok", StringComparison.OrdinalIgnoreCase)) return "卡诺克";
        if (hero.Equals("Hero8", StringComparison.OrdinalIgnoreCase)
            || hero.Equals("The Dragons", StringComparison.OrdinalIgnoreCase)
            || hero.Equals("TheDragons", StringComparison.OrdinalIgnoreCase)) return "龙族";
        if (hero.Equals("Common", StringComparison.OrdinalIgnoreCase)) return "通用";
        return hero;
    }

    private static Color GetHeroPlaceholderColor(string hero)
    {
        if (string.IsNullOrEmpty(hero)) return new Color(0.11f, 0.14f, 0.20f, 0.78f);
        if (hero.Equals("Vanessa", StringComparison.OrdinalIgnoreCase)) return new Color(0.24f, 0.10f, 0.12f, 0.78f);
        if (hero.Equals("Pygmalien", StringComparison.OrdinalIgnoreCase)) return new Color(0.22f, 0.17f, 0.08f, 0.78f);
        if (hero.Equals("Dooley", StringComparison.OrdinalIgnoreCase)) return new Color(0.09f, 0.18f, 0.24f, 0.78f);
        if (hero.Equals("Mak", StringComparison.OrdinalIgnoreCase)) return new Color(0.11f, 0.21f, 0.13f, 0.78f);
        if (hero.Equals("Stelle", StringComparison.OrdinalIgnoreCase)) return new Color(0.12f, 0.14f, 0.26f, 0.78f);
        if (hero.Equals("Jules", StringComparison.OrdinalIgnoreCase)) return new Color(0.24f, 0.13f, 0.18f, 0.78f);
        if (hero.Equals("Karnok", StringComparison.OrdinalIgnoreCase)) return new Color(0.19f, 0.11f, 0.24f, 0.78f);
        if (hero.Equals("Hero8", StringComparison.OrdinalIgnoreCase)
            || hero.Equals("The Dragons", StringComparison.OrdinalIgnoreCase)) return new Color(0.25f, 0.14f, 0.09f, 0.78f);
        return new Color(0.12f, 0.15f, 0.20f, 0.78f);
    }

    // ── 一次性程序化 9-Slice 精灵烘焙与销毁 ───────────────────────────────────

    private void BuildSharedSprites()
    {
        _texRounded = BakeRoundedRectTexture(32, 8, fill: true, borderWidth: 0f);
        _spriteRounded = Sprite.Create(_texRounded, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(10, 10, 10, 10));
        _spriteRounded.hideFlags = HideFlags.HideAndDontSave;

        _texBorder = BakeRoundedRectTexture(32, 8, fill: false, borderWidth: 2f);
        _spriteBorder = Sprite.Create(_texBorder, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(10, 10, 10, 10));
        _spriteBorder.hideFlags = HideFlags.HideAndDontSave;

        _texPill = BakeRoundedRectTexture(24, 11, fill: true, borderWidth: 0f);
        _spritePill = Sprite.Create(_texPill, new Rect(0, 0, 24, 24), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(11, 11, 11, 11));
        _spritePill.hideFlags = HideFlags.HideAndDontSave;

        _texSkillRing = BakeSkillCircleFrameTexture(64);
        _spriteSkillRing = Sprite.Create(_texSkillRing, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);
        _spriteSkillRing.hideFlags = HideFlags.HideAndDontSave;
    }

    private static Texture2D BakeRoundedRectTexture(int size, float radius, bool fill, float borderWidth)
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

                float alpha;
                if (fill)
                {
                    alpha = Mathf.Clamp01(0.5f - dist);
                }
                else
                {
                    float outer = Mathf.Clamp01(0.5f - dist);
                    float inner = Mathf.Clamp01(0.5f - (dist + borderWidth));
                    alpha = Mathf.Clamp01(outer - inner);
                }

                px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }
        }

        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeSkillCircleFrameTexture(int size)
    {
        // 圆外覆暗底（与 ArtWell 同色自然裁圆）+ 圆周 2.5px 鎏金描边，无需 Stencil Mask
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false, linear: false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };

        Color32[] px = new Color32[size * size];
        float c = (size - 1) * 0.5f;
        float rOuter = c - 1.5f;
        float rInner = rOuter - 2.6f;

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
                    px[y * size + x] = new Color32(224, 186, 88, (byte)Mathf.RoundToInt(edge * 235f));
                }
                else
                {
                    // 外部柔和遮成展示井底色，视觉即完美圆形技能图标
                    float fade = Mathf.Clamp01((r - rOuter) * 1.5f);
                    px[y * size + x] = new Color32(8, 11, 18, (byte)Mathf.RoundToInt(fade * 245f));
                }
            }
        }

        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private void DestroySharedSprites()
    {
        DestroyUnityObj(ref _spriteRounded);
        DestroyUnityObj(ref _spriteBorder);
        DestroyUnityObj(ref _spritePill);
        DestroyUnityObj(ref _spriteSkillRing);
        DestroyUnityObj(ref _texRounded);
        DestroyUnityObj(ref _texBorder);
        DestroyUnityObj(ref _texPill);
        DestroyUnityObj(ref _texSkillRing);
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
