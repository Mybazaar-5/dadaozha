using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using DG.Tweening;
using FMODUnity;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.Historical;

/// <summary>
/// PC 游戏本体级全屏嵌入式「历史图鉴」主视图（对标巴扎++原生融合体验）：
/// - 3 层独立子 Canvas 物理隔离（TopAndHeroChromeCanvas / CenterGridCanvas / RightStageCanvas），
///   杜绝滑动或切卡脏链波及外层与相邻面板；
/// - 严守 Rule D 原生融合规范（全屏独立分层画布、自研暗金矢量描边、零层级越界）；
/// - 0 空闲 Update 轮询（仅在搜索输入防抖或滚动压测时按需启动轻量协程）；
/// - 附魔芯片 100% 原版纯净展示，绝无任何灰字来源提示；
/// - 全部玩家可见文案采用极简人话，零工程术语。
/// </summary>
internal sealed class HistoricalCompendiumView : IDisposable
{
    // ── 英雄元数据定义（顺序贴合玩家高频直觉，HeroMask 严格对齐 1u << (int)EHero）──
    private readonly struct HeroRailSpec
    {
        public readonly string Key;
        public readonly string DisplayZh;
        public readonly string ShortGlyph;
        public readonly EHero? HeroEnum;
        public readonly uint MaskBit;
        public readonly Color AccentColor;

        public HeroRailSpec(string key, string displayZh, string shortGlyph, EHero? heroEnum, uint maskBit, Color accentColor)
        {
            Key = key;
            DisplayZh = displayZh;
            ShortGlyph = shortGlyph;
            HeroEnum = heroEnum;
            MaskBit = maskBit;
            AccentColor = accentColor;
        }
    }

    private static readonly HeroRailSpec[] HeroSpecs =
    {
        new("All", "全部", "全", null, 0u, new Color(0.95f, 0.80f, 0.38f, 1f)),
        new("Vanessa", "瓦内莎", "瓦", EHero.Vanessa, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Vanessa), new Color(0.88f, 0.34f, 0.30f, 1f)),
        new("Pygmalien", "皮格", "皮", EHero.Pygmalien, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Pygmalien), new Color(0.94f, 0.72f, 0.28f, 1f)),
        new("Dooley", "杜利", "杜", EHero.Dooley, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Dooley), new Color(0.32f, 0.76f, 0.94f, 1f)),
        new("Mak", "马克", "马", EHero.Mak, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Mak), new Color(0.46f, 0.84f, 0.42f, 1f)),
        new("Stelle", "斯黛尔", "斯", EHero.Stelle, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Stelle), new Color(0.96f, 0.62f, 0.28f, 1f)),
        new("Jules", "朱尔斯", "朱", EHero.Jules, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Jules), new Color(0.84f, 0.48f, 0.86f, 1f)),
        new("Karnok", "卡诺克", "卡", EHero.Karnok, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Karnok), new Color(0.76f, 0.32f, 0.44f, 1f)),
        new("Hero8", "双龙", "龙", EHero.Hero8, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Hero8), new Color(0.96f, 0.48f, 0.36f, 1f)),
        new("Common", "通用", "通", EHero.Common, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Common), new Color(0.72f, 0.78f, 0.86f, 1f)),
    };

    private readonly struct EnchantChipSpec
    {
        public readonly EEnchantmentType? Type;
        public readonly string Key;
        public readonly string DisplayZh;
        public readonly Color AccentColor;

        public EnchantChipSpec(EEnchantmentType? type, string key, string displayZh, Color accentColor)
        {
            Type = type;
            Key = key;
            DisplayZh = displayZh;
            AccentColor = accentColor;
        }
    }

    private static readonly EnchantChipSpec[] EnchantOrder =
    {
        new(null, "", "无附魔", new Color(0.68f, 0.74f, 0.84f, 1f)),
        new(EEnchantmentType.Fiery, "Fiery", "炽烈", new Color(0.96f, 0.44f, 0.22f, 1f)),
        new(EEnchantmentType.Toxic, "Toxic", "剧毒", new Color(0.42f, 0.86f, 0.34f, 1f)),
        new(EEnchantmentType.Heavy, "Heavy", "沉重", new Color(0.74f, 0.56f, 0.36f, 1f)),
        new(EEnchantmentType.Icy, "Icy", "寒冰", new Color(0.40f, 0.86f, 0.98f, 1f)),
        new(EEnchantmentType.Turbo, "Turbo", "迅捷", new Color(0.32f, 0.92f, 0.82f, 1f)),
        new(EEnchantmentType.Shielded, "Shielded", "护盾", new Color(0.94f, 0.78f, 0.34f, 1f)),
        new(EEnchantmentType.Restorative, "Restorative", "恢复", new Color(0.46f, 0.92f, 0.58f, 1f)),
        new(EEnchantmentType.Deadly, "Deadly", "致命", new Color(0.94f, 0.32f, 0.40f, 1f)),
        new(EEnchantmentType.Radiant, "Radiant", "辉耀", new Color(0.98f, 0.94f, 0.62f, 1f)),
        new(EEnchantmentType.Obsidian, "Obsidian", "黑曜石", new Color(0.68f, 0.44f, 0.92f, 1f)),
        new(EEnchantmentType.Shiny, "Shiny", "闪耀", new Color(0.56f, 0.84f, 1.00f, 1f)),
        new(EEnchantmentType.Golden, "Golden", "黄金", new Color(0.98f, 0.82f, 0.28f, 1f)),
        new(EEnchantmentType.Mossy, "Mossy", "青苔", new Color(0.48f, 0.78f, 0.44f, 1f)),
        new(EEnchantmentType.Ethereal, "Ethereal", "空灵", new Color(0.70f, 0.76f, 0.98f, 1f)),
        new(EEnchantmentType.Mystical, "Mystical", "神秘", new Color(0.78f, 0.52f, 0.96f, 1f)),
        new(EEnchantmentType.Tiny, "Tiny", "微缩", new Color(0.84f, 0.68f, 0.94f, 1f)),
    };

    private static readonly ETier[] AllTiers =
    {
        ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond, ETier.Legendary
    };

    // ── 巴扎航海暗金视觉色板（严格对齐原版 Options 与虚拟网格，禁用泥黄色块）──
    private static readonly Color ColBackdrop = new(0.025f, 0.036f, 0.062f, 0.90f);
    private static readonly Color ColShellBg = new(0.048f, 0.068f, 0.112f, 0.97f);
    private static readonly Color ColTopBarBg = new(0.062f, 0.088f, 0.145f, 0.98f);
    private static readonly Color ColRailBg = new(0.042f, 0.060f, 0.100f, 0.95f);
    private static readonly Color ColGridWellBg = new(0.034f, 0.048f, 0.082f, 0.92f);
    private static readonly Color ColStageBg = new(0.056f, 0.078f, 0.128f, 0.96f);
    private static readonly Color ColSubPanelBg = new(0.038f, 0.054f, 0.092f, 0.90f);
    private static readonly Color ColCardPedestalBg = new(0.026f, 0.038f, 0.068f, 0.92f);
    private static readonly Color ColDrawerBg = new(0.054f, 0.076f, 0.128f, 0.99f);

    private static readonly Color ColGoldBorder = new(0.86f, 0.71f, 0.32f, 0.52f);
    private static readonly Color ColGoldBright = new(0.98f, 0.84f, 0.42f, 1.00f);
    private static readonly Color ColSubtleBorder = new(0.32f, 0.44f, 0.62f, 0.34f);
    private static readonly Color ColTextPrimary = new(0.96f, 0.93f, 0.86f, 1.00f);
    private static readonly Color ColTextMuted = new(0.66f, 0.74f, 0.84f, 0.92f);
    private static readonly Color ColTextDim = new(0.48f, 0.56f, 0.68f, 0.85f);

    private static readonly Color ColPillNormal = new(0.095f, 0.132f, 0.210f, 0.92f);
    private static readonly Color ColPillActive = new(0.240f, 0.215f, 0.115f, 0.98f);
    private static readonly Color ColPillEmerald = new(0.075f, 0.265f, 0.185f, 0.96f);
    private static readonly Color ColEmeraldBright = new(0.46f, 0.95f, 0.68f, 1.00f);
    private static readonly Color ColAmberBg = new(0.275f, 0.185f, 0.075f, 0.96f);
    private static readonly Color ColAmberText = new(0.99f, 0.78f, 0.36f, 1.00f);

    private static readonly Color ColDiffAddedBg = new(0.07f, 0.23f, 0.14f, 0.86f);
    private static readonly Color ColDiffAddedText = new(0.56f, 0.96f, 0.68f, 1.00f);
    private static readonly Color ColDiffRemovedBg = new(0.27f, 0.09f, 0.11f, 0.86f);
    private static readonly Color ColDiffRemovedText = new(0.99f, 0.60f, 0.62f, 1.00f);
    private static readonly Color ColDiffChangedBg = new(0.25f, 0.18f, 0.07f, 0.84f);
    private static readonly Color ColDiffChangedText = new(0.98f, 0.84f, 0.44f, 1.00f);
    private static readonly Color ColDiffSameBg = new(0.055f, 0.076f, 0.122f, 0.52f);

    private sealed class HeroRailButtonSlot
    {
        public HeroRailSpec Spec;
        public Button Button;
        public Image BgImage;
        public Image RingImage;
        public Image PortraitImage;
        public TextMeshProUGUI GlyphText;
        public TextMeshProUGUI LabelText;
        public bool SpriteLoaded;
    }

    private sealed class PillButtonSlot
    {
        public string Key;
        public Button Button;
        public Image BgImage;
        public Image BorderImage;
        public TextMeshProUGUI LabelText;
    }

    private sealed class TimelinePillSlot
    {
        public string StateKey;
        public string VersionTag;
        public int RevisionIndex;
        public GameObject RootGo;
        public Button Button;
        public Image BgImage;
        public Image BorderImage;
        public TextMeshProUGUI LabelText;
        public GameObject EnabledDotGo;
    }

    private sealed class TierButtonSlot
    {
        public ETier Tier;
        public Button Button;
        public Image BgImage;
        public Image BorderImage;
        public Image GemDot;
        public TextMeshProUGUI LabelText;
    }

    private sealed class EnchantChipSlot
    {
        public EnchantChipSpec Spec;
        public GameObject RootGo;
        public Button Button;
        public Image BgImage;
        public Image BorderImage;
        public Image ColorDot;
        public TextMeshProUGUI LabelText;
    }

    // ── 原生音效与英雄肖像静态缓存 ────────────────────────────────────────────
    private static bool _audioChecked;
    private static EventReference _cachedClickSfx;
    private static bool _hasCachedClickSfx;
    private static MethodInfo _sfxPlayOneShotMethod;
    private static PropertyInfo _soundMgrSfxPlayerProp;
    private static Type _soundMgrType;
    private static MethodInfo _servicesGetMethod;

    private static readonly Dictionary<EHero, Sprite> s_heroSpriteCache = new();
    private static readonly Dictionary<EHero, Color> s_heroColorCache = new();

    // ── 核心依赖与宿主 ────────────────────────────────────────────────────────
    private readonly MonoBehaviour _coroutineHost;
    private readonly HistoricalCardIndexStore _store;
    private readonly HistoricalPreviewThumbPipeline _thumbs;
    private readonly Action _onRequestClose;
    private readonly Func<string> _resolveApplyHintText;

    private TMP_FontAsset _font;

    // 程序化 9-slice 共享精灵（Dispose 时统一销毁）
    private Texture2D _texRounded;
    private Texture2D _texBorder;
    private Texture2D _texPill;
    private Texture2D _texCircle;
    private Sprite _spriteRounded;
    private Sprite _spriteBorder;
    private Sprite _spritePill;
    private Sprite _spriteCircle;

    // 根画布与 3 独立 Sub-Canvas
    private GameObject _rootGo;
    private Canvas _rootCanvas;
    private CanvasGroup _rootCanvasGroup;
    private RectTransform _mainFrameRect;
    private RectTransform _topAndHeroRoot;
    private RectTransform _centerGridRoot;
    private RectTransform _rightStageRoot;

    // 顶栏控件
    private Button _enabledDrawerBtn;
    private Image _enabledDrawerBtnBg;
    private TextMeshProUGUI _enabledDrawerBtnText;
    private TMP_InputField _searchInput;
    private GameObject _searchClearBtnGo;
    private readonly List<PillButtonSlot> _categorySlots = new(3);
    private readonly List<PillButtonSlot> _sizeSlots = new(3);
    private PillButtonSlot _onlyChangedSlot;
    private Button _presetDrawerBtn;
    private Image _presetDrawerBtnBg;
    private TextMeshProUGUI _presetDrawerBtnText;
    private TextMeshProUGUI _resultCountText;
    private Button _closeBtn;

    // 左侧英雄轨
    private readonly List<HeroRailButtonSlot> _heroSlots = new(12);
    private PillButtonSlot _onlyEnabledSlot;
    private bool _heroPortraitsKickstarted;

    // 中部虚拟化网格 + 空态
    private HistoricalVirtualizedCardGrid _grid;
    private GameObject _emptyStateGo;
    private TextMeshProUGUI _emptyStateText;

    // 右侧主舞台与控件
    private HistoricalPreviewStage _stage;
    private Button _prevVersionBtn;
    private Button _nextVersionBtn;
    private ScrollRect _timelineScroll;
    private RectTransform _timelineContent;
    private readonly List<TimelinePillSlot> _timelineSlots = new(16);
    private TextMeshProUGUI _stageSubtitleText;
    private PillButtonSlot _foilToggleSlot;

    // 舞台模式容器（真卡预览 vs 并排对比）
    private GameObject _previewModeRoot;
    private GameObject _compareModeRoot;
    private RectTransform _stageCardSlotRect;
    private ScrollRect _stageTooltipScroll;
    private RectTransform _stageTooltipViewport;
    private RectTransform _stageTooltipContent;

    // 并排红绿 Diff 视图控件
    private TextMeshProUGUI _compareHeaderText;
    private RectTransform _compareSummaryChipsRoot;
    private TextMeshProUGUI _compareHistoryTitleText;
    private TextMeshProUGUI _compareCurrentTitleText;
    private RectTransform _compareHistoryContent;
    private RectTransform _compareCurrentContent;
    private ScrollRect _compareHistoryScroll;
    private ScrollRect _compareCurrentScroll;
    private GameObject _compareSameNoticeGo;
    private TextMeshProUGUI _compareSameNoticeText;

    // 5 阶 + 13 附魔 + 差异栏 + 底部操作条
    private readonly List<TierButtonSlot> _tierSlots = new(5);
    private GameObject _enchantSectionGo;
    private RectTransform _enchantGridRoot;
    private GameObject _skillNoEnchantNoticeGo;
    private readonly List<EnchantChipSlot> _enchantSlots = new(18);
    private RectTransform _diffChipsRowRoot;
    private Button _compareToggleBtn;
    private Image _compareToggleBg;
    private TextMeshProUGUI _compareToggleText;
    private TextMeshProUGUI _applyStatusMainText;
    private TextMeshProUGUI _applyStatusSubText;
    private Button _primaryActionBtn;
    private Image _primaryActionBg;
    private Image _primaryActionBorder;
    private TextMeshProUGUI _primaryActionText;

    // 浮层抽屉（挂载于 TopAndHeroChromeCanvas 末位，不调用 SetAsLastSibling）
    private GameObject _drawerBackdropGo;
    private GameObject _presetDrawerGo;
    private RectTransform _presetListContent;
    private GameObject _enabledDrawerGo;
    private RectTransform _enabledListContent;
    private TextMeshProUGUI _enabledDrawerHeaderText;

    // 筛选与预览状态
    private int[] _filteredIndices = Array.Empty<int>();
    private int _filteredCount;
    private string _searchQuery = string.Empty;
    private uint _heroMask;
    private int _categoryFilter = -1; // -1=全部, 0=物品, 1=技能
    private byte _sizeMask; // 0=全部, bit0=S, bit1=M, bit2=L
    private bool _onlyChanged;
    private bool _onlyEnabled;

    private string _selectedTemplateId = string.Empty;
    private HistoricalCardDetail _currentDetail;
    private int _selectedRevisionIndex;
    private ETier _selectedTier = ETier.Bronze;
    private EEnchantmentType? _selectedEnchantment;
    private bool _isFoil;
    private bool _isCompareMode;

    // 防抖与动画协程状态
    private Coroutine _searchDebounceCo;
    private string _pendingSearchText = string.Empty;
    private bool _suppressSearchEvent;
    private Tween _openFadeTween;
    private Tween _openScaleTween;
    private bool _isVisible;
    private bool _disposed;

    public bool IsVisible => _isVisible && !_disposed && _rootGo != null && _rootGo.activeSelf;
    public bool IsSearchInputFocused => _searchInput != null && _searchInput.isFocused;
    public bool HasAnyDrawerOpen =>
        (_presetDrawerGo != null && _presetDrawerGo.activeSelf)
        || (_enabledDrawerGo != null && _enabledDrawerGo.activeSelf);
    public string SelectedTemplateId => _selectedTemplateId ?? string.Empty;
    public string ActiveVersionTag => GetCurrentRevision()?.VersionTag ?? string.Empty;
    public string ActiveTierName => _selectedTier.ToString();
    public string ActiveEnchantmentName => _selectedEnchantment.HasValue ? _selectedEnchantment.Value.ToString() : "None";
    public bool IsCompareMode => _isCompareMode;
    public int FilteredCount => _filteredCount;

    public HistoricalCompendiumView(
        MonoBehaviour coroutineHost,
        HistoricalCardIndexStore store,
        HistoricalPreviewThumbPipeline thumbs,
        Action onRequestClose,
        Func<string> resolveApplyHintText)
    {
        _coroutineHost = coroutineHost;
        _store = store ?? HistoricalCardIndexStore.Instance;
        _thumbs = thumbs ?? HistoricalPreviewThumbPipeline.Instance;
        _onRequestClose = onRequestClose;
        _resolveApplyHintText = resolveApplyHintText;

        _store.SelectionsChanged += HandleSelectionsChanged;
    }

    // ── 生命周期：懒构建 / 显示 / 隐藏 / 销毁 ─────────────────────────────────

    public void EnsureBuilt()
    {
        if (_rootGo != null || _disposed) return;

        _font = ResolveBestUiFont();
        BuildSharedSprites();
        BuildRootAndSubCanvases();
        BuildTopBar();
        BuildLeftHeroRail();
        BuildCenterGridPanel();
        BuildRightStagePanel();
        BuildOverlayDrawers();

        _rootGo.SetActive(false);
    }

    public void Show(uint? initialHeroMask = null, string initialTemplateIdOrQuery = null)
    {
        if (_disposed) return;

        _store.EnsureLoaded();
        EnsureBuilt();
        if (_rootGo == null) return;

        RefreshFontIfUpgraded();

        if (initialHeroMask.HasValue)
        {
            _heroMask = initialHeroMask.Value;
        }

        if (!string.IsNullOrWhiteSpace(initialTemplateIdOrQuery))
        {
            _searchQuery = string.Empty;
            SetSearchInputTextSilently(string.Empty);
        }

        CloseDrawers();
        _rootGo.SetActive(true);
        _isVisible = true;

        PlayOpenAnimation();
        KickstartHeroPortraitsIfNeeded();

        SyncAllFilterVisuals();
        bool alreadyRendered = ApplyFilterAndRefreshGrid(preserveCurrentSelection: string.IsNullOrWhiteSpace(initialTemplateIdOrQuery));

        if (!string.IsNullOrWhiteSpace(initialTemplateIdOrQuery))
        {
            SelectCardByTemplateIdOrQuery(initialTemplateIdOrQuery);
        }
        else if (!alreadyRendered)
        {
            if (string.IsNullOrEmpty(_selectedTemplateId) && _filteredCount > 0)
            {
                SelectEntryByRawIndex(_filteredIndices[0]);
            }
            else if (!string.IsNullOrEmpty(_selectedTemplateId))
            {
                LoadAndRenderCard(_selectedTemplateId, preserveRevision: true);
            }
        }

        RefreshApplyHintText();
        RefreshEnabledSummaryUi();
    }

    public void Hide()
    {
        if (_disposed || _rootGo == null) return;

        CloseDrawers();
        BlurSearchInput();
        StopSearchDebounce();
        KillOpenTweens();

        _isVisible = false;
        _rootGo.SetActive(false);

        _stage?.OnCompendiumClosed();
        _grid?.OnCompendiumClosed();
        _thumbs?.OnCompendiumClosed();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _store.SelectionsChanged -= HandleSelectionsChanged; } catch { }
        StopSearchDebounce();
        KillOpenTweens();

        try { _stage?.Dispose(); } catch { }
        _stage = null;

        try { _grid?.Dispose(); } catch { }
        _grid = null;

        if (_rootGo != null)
        {
            try { UnityEngine.Object.Destroy(_rootGo); } catch { }
            _rootGo = null;
        }

        DestroySpriteAndTexture(ref _spriteRounded, ref _texRounded);
        DestroySpriteAndTexture(ref _spriteBorder, ref _texBorder);
        DestroySpriteAndTexture(ref _spritePill, ref _texPill);
        DestroySpriteAndTexture(ref _spriteCircle, ref _texCircle);
    }

    // ── ESC / 交互控制辅助（供 HistoricalCompendiumModule 调用）─────────────────

    public void BlurSearchInput()
    {
        if (_searchInput == null) return;
        try
        {
            if (_searchInput.isFocused)
            {
                _searchInput.DeactivateInputField();
            }
            if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject == _searchInput.gameObject)
            {
                EventSystem.current.SetSelectedGameObject(null);
            }
        }
        catch { }
    }

    public bool CloseDrawers()
    {
        bool closed = false;
        if (_presetDrawerGo != null && _presetDrawerGo.activeSelf)
        {
            _presetDrawerGo.SetActive(false);
            closed = true;
        }
        if (_enabledDrawerGo != null && _enabledDrawerGo.activeSelf)
        {
            _enabledDrawerGo.SetActive(false);
            closed = true;
        }
        if (_drawerBackdropGo != null && _drawerBackdropGo.activeSelf)
        {
            _drawerBackdropGo.SetActive(false);
        }
        UpdateDrawerButtonHighlights();
        return closed;
    }

    public void StepRevision(int delta)
    {
        if (_currentDetail == null || _currentDetail.Revisions == null || _currentDetail.Revisions.Count <= 1) return;
        int next = Mathf.Clamp(_selectedRevisionIndex + delta, 0, _currentDetail.Revisions.Count - 1);
        if (next == _selectedRevisionIndex) return;
        SelectRevisionIndex(next, playSound: true);
    }

    public void StepCardSelection(int delta)
    {
        if (_filteredCount <= 0) return;
        int curPos = -1;
        var entries = _store.Entries;
        for (int i = 0; i < _filteredCount; i++)
        {
            int idx = _filteredIndices[i];
            if (idx >= 0 && idx < entries.Length
                && string.Equals(entries[idx].TemplateId, _selectedTemplateId, StringComparison.OrdinalIgnoreCase))
            {
                curPos = i;
                break;
            }
        }
        int nextPos = curPos < 0 ? 0 : Mathf.Clamp(curPos + delta, 0, _filteredCount - 1);
        if (nextPos == curPos) return;
        SelectEntryByRawIndex(_filteredIndices[nextPos]);
        _grid?.SelectAndScrollTo(_selectedTemplateId);
    }

    // ── 编程式驱动接口（供 GameDriver op="openhistory" 6 图自动化验证）──────────

    public void SetHeroFilter(string heroName)
    {
        uint nextMask = 0u;
        if (!string.IsNullOrWhiteSpace(heroName)
            && !heroName.Equals("All", StringComparison.OrdinalIgnoreCase)
            && heroName != "全部")
        {
            nextMask = HistoricalCardIndexStore.GetHeroMaskBit(heroName);
        }
        _heroMask = nextMask;
        SyncHeroRailVisuals();
        ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
    }

    public void SetSearchQuery(string query)
    {
        StopSearchDebounce();
        _searchQuery = query?.Trim() ?? string.Empty;
        SetSearchInputTextSilently(_searchQuery);
        ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
    }

    public void SetCategoryFilter(int categoryFilter)
    {
        _categoryFilter = categoryFilter is 0 or 1 ? categoryFilter : -1;
        SyncTopFilterVisuals();
        ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
    }

    public void SetOnlyChangedFilter(bool onlyChanged)
    {
        _onlyChanged = onlyChanged;
        SyncTopFilterVisuals();
        ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
    }

    public bool SelectCardByTemplateIdOrQuery(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        _store.EnsureLoaded();
        var entries = _store.Entries;
        if (entries == null || entries.Length == 0) return false;

        string clean = target.Trim();
        int matchedIdx = -1;

        // 1. 精确匹配 TemplateId
        for (int i = 0; i < entries.Length; i++)
        {
            if (string.Equals(entries[i].TemplateId, clean, StringComparison.OrdinalIgnoreCase))
            {
                matchedIdx = i;
                break;
            }
        }
        // 2. 精确匹配中文名 / 英文名
        if (matchedIdx < 0)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                if (string.Equals(entries[i].TitleZh, clean, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entries[i].TitleEn, clean, StringComparison.OrdinalIgnoreCase))
                {
                    matchedIdx = i;
                    break;
                }
            }
        }
        // 3. 子串包含匹配（中英名与折叠拼音键）
        if (matchedIdx < 0)
        {
            string lower = clean.ToLowerInvariant();
            for (int i = 0; i < entries.Length; i++)
            {
                if ((entries[i].TitleZh != null && entries[i].TitleZh.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (entries[i].TitleEn != null && entries[i].TitleEn.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (entries[i].SearchFolded != null && entries[i].SearchFolded.IndexOf(lower, StringComparison.Ordinal) >= 0))
                {
                    matchedIdx = i;
                    break;
                }
            }
        }

        if (matchedIdx < 0) return false;

        string tid = entries[matchedIdx].TemplateId;
        // 若目标卡不在当前筛选结果中，自动放宽筛选使其可见并高亮
        if (!IsIndexInCurrentFiltered(matchedIdx))
        {
            _heroMask = 0u;
            _categoryFilter = -1;
            _sizeMask = 0;
            _onlyChanged = false;
            _onlyEnabled = false;
            _searchQuery = string.Empty;
            SetSearchInputTextSilently(string.Empty);
            SyncAllFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        }

        SelectEntryByRawIndex(matchedIdx);
        _grid?.SelectAndScrollTo(tid);
        return true;
    }

    public bool SelectRevisionByTagOrIndex(string versionTagOrIndex)
    {
        if (_currentDetail == null || _currentDetail.Revisions == null || _currentDetail.Revisions.Count == 0)
            return false;
        if (string.IsNullOrWhiteSpace(versionTagOrIndex)) return false;

        string clean = versionTagOrIndex.Trim();
        var revs = _currentDetail.Revisions;

        // 快捷关键字：oldest / earliest / current / latest / prev / next
        if (clean.Equals("oldest", StringComparison.OrdinalIgnoreCase) || clean.Equals("earliest", StringComparison.OrdinalIgnoreCase))
        {
            SelectRevisionIndex(0, playSound: false);
            return true;
        }
        if (clean.Equals("current", StringComparison.OrdinalIgnoreCase) || clean.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            SelectRevisionIndex(revs.Count - 1, playSound: false);
            return true;
        }
        if (clean.Equals("prev", StringComparison.OrdinalIgnoreCase))
        {
            SelectRevisionIndex(Mathf.Max(0, _selectedRevisionIndex - 1), playSound: false);
            return true;
        }
        if (clean.Equals("next", StringComparison.OrdinalIgnoreCase))
        {
            SelectRevisionIndex(Mathf.Min(revs.Count - 1, _selectedRevisionIndex + 1), playSound: false);
            return true;
        }

        // 先精确匹配 VersionTag 或 StateKey
        for (int i = 0; i < revs.Count; i++)
        {
            if (string.Equals(revs[i].VersionTag, clean, StringComparison.OrdinalIgnoreCase)
                || string.Equals(revs[i].StateKey, clean, StringComparison.OrdinalIgnoreCase))
            {
                SelectRevisionIndex(i, playSound: false);
                return true;
            }
        }

        // 前缀/区间匹配（如 "1.0" 命中 "1.0.0"）
        for (int i = 0; i < revs.Count; i++)
        {
            if ((revs[i].VersionTag != null && revs[i].VersionTag.StartsWith(clean, StringComparison.OrdinalIgnoreCase))
                || (revs[i].VersionRange != null && revs[i].VersionRange.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                SelectRevisionIndex(i, playSound: false);
                return true;
            }
        }

        // 纯数字索引匹配
        if (int.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
            && idx >= 0 && idx < revs.Count)
        {
            SelectRevisionIndex(idx, playSound: false);
            return true;
        }

        return false;
    }

    public bool SelectTierByName(string tierName)
    {
        if (string.IsNullOrWhiteSpace(tierName)) return false;
        ETier tier = HistoricalPreviewStage.ParseTier(tierName);
        SelectTier(tier, playSound: false);
        return true;
    }

    public bool SelectEnchantmentByName(string enchantName)
    {
        if (string.IsNullOrWhiteSpace(enchantName)
            || enchantName.Equals("None", StringComparison.OrdinalIgnoreCase)
            || enchantName == "无"
            || enchantName == "无附魔")
        {
            SelectEnchantment(null, playSound: false);
            return true;
        }

        string clean = enchantName.Trim();
        for (int i = 0; i < EnchantOrder.Length; i++)
        {
            var spec = EnchantOrder[i];
            if (!spec.Type.HasValue) continue;
            if (string.Equals(spec.Key, clean, StringComparison.OrdinalIgnoreCase)
                || string.Equals(spec.DisplayZh, clean, StringComparison.OrdinalIgnoreCase))
            {
                SelectEnchantment(spec.Type, playSound: false);
                return true;
            }
        }

        if (Enum.TryParse<EEnchantmentType>(clean, true, out var parsed))
        {
            SelectEnchantment(parsed, playSound: false);
            return true;
        }
        return false;
    }

    public void SetCompareMode(bool enabled)
    {
        _isCompareMode = enabled;
        ApplyCompareModeVisuals();
        if (_isCompareMode)
        {
            RebuildCompareDiffPanels();
        }
    }

    public void ToggleEnableCurrentRevision()
    {
        OnPrimaryActionClicked();
    }

    public void SetNormalizedScrollY(float y)
    {
        _grid?.SetNormalizedScrollY(y);
    }

    public Dictionary<string, object> BuildTelemetrySnapshot()
    {
        var rev = GetCurrentRevision();
        var map = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["visible"] = IsVisible,
            ["indexLoaded"] = _store.IsLoaded,
            ["totalCards"] = _store.Entries?.Length ?? 0,
            ["filteredCards"] = _filteredCount,
            ["enabledCount"] = _store.EnabledCount,
            ["heroMask"] = _heroMask,
            ["searchQuery"] = _searchQuery ?? string.Empty,
            ["selectedTemplateId"] = _selectedTemplateId ?? string.Empty,
            ["selectedTitle"] = _currentDetail?.TitleZh ?? _currentDetail?.TitleEn ?? string.Empty,
            ["revisionCount"] = _currentDetail?.Revisions?.Count ?? 0,
            ["selectedRevisionIndex"] = _selectedRevisionIndex,
            ["activeVersionTag"] = rev?.VersionTag ?? string.Empty,
            ["activeVersionRange"] = rev?.VersionRange ?? string.Empty,
            ["activeTier"] = _selectedTier.ToString(),
            ["activeEnchantment"] = _selectedEnchantment.HasValue ? _selectedEnchantment.Value.ToString() : "None",
            ["isCompareMode"] = _isCompareMode,
            ["isStageCardVisible"] = _stage?.IsStageCardVisible ?? false,
            ["isDetachedTooltipReady"] = _stage?.IsDetachedTooltipReady ?? false,
            ["tooltipBoundsInfo"] = _stage?.LastTooltipBoundsInfo ?? "uninit",
            ["heroPortraitsLoaded"] = CountLoadedHeroPortraits(),
            ["activeSlotKind"] = _stage?.ActiveSlotKindName ?? "None",
            ["gridPoolSize"] = _grid?.PoolSize ?? 0,
            ["gridActiveCells"] = _grid?.ActiveCellCount ?? 0,
            ["gridRecycleCount"] = _grid?.RecycleCount ?? 0L,
            ["gridPeakScrollMs"] = _grid?.PeakScrollMs ?? 0.0,
            ["gridTelemetry"] = _grid?.GetPerfTelemetry() ?? string.Empty,
            ["thumbTelemetry"] = _thumbs?.GetPerfSummary() ?? string.Empty,
        };
        return map;
    }

    // ── UI 层次搭建：1. 根画布与 3 层隔离 Sub-Canvas ──────────────────────────

    private void BuildRootAndSubCanvases()
    {
        _rootGo = new GameObject("BazaarHistoricalCompendiumCanvas", typeof(RectTransform));
        UnityEngine.Object.DontDestroyOnLoad(_rootGo);

        _rootCanvas = _rootGo.AddComponent<Canvas>();
        _rootCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _rootCanvas.sortingOrder = 540;
        _rootCanvas.additionalShaderChannels = AdditionalCanvasShaderChannels.TexCoord1 | AdditionalCanvasShaderChannels.TexCoord2;

        var scaler = _rootGo.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        _rootGo.AddComponent<GraphicRaycaster>();
        _rootCanvasGroup = _rootGo.AddComponent<CanvasGroup>();
        _rootCanvasGroup.alpha = 1f;
        _rootCanvasGroup.interactable = true;
        _rootCanvasGroup.blocksRaycasts = true;

        // 全屏暗夜遮罩（阻断底层点击，保证全屏本体式沉浸感）
        var backdropGo = CreateUiObject("Backdrop", _rootGo.transform);
        var backdropRt = StretchFill(backdropGo);
        var backdropImg = backdropGo.AddComponent<Image>();
        backdropImg.color = ColBackdrop;
        backdropImg.raycastTarget = true;

        // 居中主壳体（在 16:9 / 21:9 均优雅留边，不贴屏边裁切）
        var mainFrameGo = CreateUiObject("MainFrame", _rootGo.transform);
        _mainFrameRect = mainFrameGo.GetComponent<RectTransform>();
        _mainFrameRect.anchorMin = new Vector2(0.022f, 0.032f);
        _mainFrameRect.anchorMax = new Vector2(0.978f, 0.968f);
        _mainFrameRect.offsetMin = Vector2.zero;
        _mainFrameRect.offsetMax = Vector2.zero;

        var frameBg = mainFrameGo.AddComponent<Image>();
        frameBg.sprite = _spriteRounded;
        frameBg.type = Image.Type.Sliced;
        frameBg.color = ColShellBg;
        frameBg.raycastTarget = true;

        // 复古暖金外细框装饰（不挡点击）
        var outerBorderGo = CreateUiObject("OuterGoldBorder", mainFrameGo.transform);
        StretchFill(outerBorderGo);
        var outerBorderImg = outerBorderGo.AddComponent<Image>();
        outerBorderImg.sprite = _spriteBorder;
        outerBorderImg.type = Image.Type.Sliced;
        outerBorderImg.color = ColGoldBorder;
        outerBorderImg.raycastTarget = false;

        // ── 子画布 2：中部千卡虚拟化网格（最先建，保证浮层抽屉渲染在其之上）──
        var centerGo = CreateSubCanvasObject("CenterGridCanvas", mainFrameGo.transform);
        _centerGridRoot = centerGo.GetComponent<RectTransform>();
        _centerGridRoot.anchorMin = new Vector2(0f, 0f);
        _centerGridRoot.anchorMax = new Vector2(0.555f, 1f);
        _centerGridRoot.offsetMin = new Vector2(124f, 14f);
        _centerGridRoot.offsetMax = new Vector2(-8f, -86f);

        // ── 子画布 3：右侧高保真真卡与版本舞台 ────────────────────────────────
        var rightGo = CreateSubCanvasObject("RightStageCanvas", mainFrameGo.transform);
        _rightStageRoot = rightGo.GetComponent<RectTransform>();
        _rightStageRoot.anchorMin = new Vector2(0.555f, 0f);
        _rightStageRoot.anchorMax = new Vector2(1f, 1f);
        _rightStageRoot.offsetMin = new Vector2(6f, 14f);
        _rightStageRoot.offsetMax = new Vector2(-14f, -86f);

        // ── 子画布 1：顶栏 + 左侧英雄竖轨 + 下拉抽屉（置于最后以自然覆盖下方内容，无需 SetAsLastSibling）──
        var chromeGo = CreateSubCanvasObject("TopAndHeroChromeCanvas", mainFrameGo.transform);
        _topAndHeroRoot = StretchFill(chromeGo);
    }

    private static GameObject CreateSubCanvasObject(string name, Transform parent)
    {
        var go = CreateUiObject(name, parent);
        var subCanvas = go.AddComponent<Canvas>();
        subCanvas.overrideSorting = false; // 同排序层，仅做网格脏链隔离
        subCanvas.pixelPerfect = false;
        go.AddComponent<GraphicRaycaster>();
        return go;
    }

    // ── UI 层次搭建：2. 顶栏（标题 / 已启用 / 搜索 / 筛选 / 大版本预设 / 关闭）──

    private void BuildTopBar()
    {
        var topBarGo = CreateUiObject("TopBar", _topAndHeroRoot);
        var topRt = topBarGo.GetComponent<RectTransform>();
        topRt.anchorMin = new Vector2(0f, 1f);
        topRt.anchorMax = new Vector2(1f, 1f);
        topRt.pivot = new Vector2(0.5f, 1f);
        topRt.offsetMin = new Vector2(14f, -76f);
        topRt.offsetMax = new Vector2(-14f, -10f);

        var topBg = topBarGo.AddComponent<Image>();
        topBg.sprite = _spriteRounded;
        topBg.type = Image.Type.Sliced;
        topBg.color = ColTopBarBg;
        topBg.raycastTarget = true;

        var topBorder = CreateUiObject("Border", topBarGo.transform);
        StretchFill(topBorder);
        var topBorderImg = topBorder.AddComponent<Image>();
        topBorderImg.sprite = _spriteBorder;
        topBorderImg.type = Image.Type.Sliced;
        topBorderImg.color = ColSubtleBorder;
        topBorderImg.raycastTarget = false;

        var rowLayout = topBarGo.AddComponent<HorizontalLayoutGroup>();
        rowLayout.padding = new RectOffset(14, 14, 11, 11);
        rowLayout.spacing = 8f;
        rowLayout.childAlignment = TextAnchor.MiddleLeft;
        rowLayout.childControlWidth = true;
        rowLayout.childControlHeight = true;
        rowLayout.childForceExpandWidth = false;
        rowLayout.childForceExpandHeight = true;

        // 1. 复古金菱形徽 + 标题
        var brandGo = CreateUiObject("BrandGroup", topBarGo.transform);
        AddLayoutElement(brandGo, minW: 126f, prefW: 126f, flexW: 0f);
        var brandLayout = brandGo.AddComponent<HorizontalLayoutGroup>();
        brandLayout.spacing = 8f;
        brandLayout.childAlignment = TextAnchor.MiddleLeft;
        brandLayout.childControlWidth = false;
        brandLayout.childControlHeight = false;

        var emblemGo = CreateUiObject("Emblem", brandGo.transform);
        var emblemRt = emblemGo.GetComponent<RectTransform>();
        emblemRt.sizeDelta = new Vector2(12f, 12f);
        emblemRt.localRotation = Quaternion.Euler(0f, 0f, 45f);
        var emblemImg = emblemGo.AddComponent<Image>();
        emblemImg.color = ColGoldBright;
        emblemImg.raycastTarget = false;

        var titleText = CreateText("Title", brandGo.transform, "历史图鉴", 22f, FontStyles.Bold, ColGoldBright, TextAlignmentOptions.MidlineLeft);
        titleText.GetComponent<RectTransform>().sizeDelta = new Vector2(102f, 36f);
        titleText.textWrappingMode = TextWrappingModes.NoWrap;

        // 2. 已启用清单入口胶囊
        _enabledDrawerBtn = CreateCompactPillButton(
            "EnabledListBtn",
            topBarGo.transform,
            "已启用 0 张",
            112f,
            out _enabledDrawerBtnBg,
            out _,
            out _enabledDrawerBtnText,
            () => ToggleDrawer(isPreset: false));

        // 3. 暗金内嵌式搜索框（弹性伸缩，确保 260-360px+ 单行舒展）
        var searchBoxGo = CreateUiObject("SearchBox", topBarGo.transform);
        var searchLe = AddLayoutElement(searchBoxGo, minW: 260f, prefW: 320f, flexW: 1f);
        searchLe.preferredHeight = 40f;
        var searchBg = searchBoxGo.AddComponent<Image>();
        searchBg.sprite = _spritePill;
        searchBg.type = Image.Type.Sliced;
        searchBg.color = ColSubPanelBg;

        var searchBorder = CreateUiObject("Border", searchBoxGo.transform);
        StretchFill(searchBorder);
        var sbImg = searchBorder.AddComponent<Image>();
        sbImg.sprite = _spriteBorder;
        sbImg.type = Image.Type.Sliced;
        sbImg.color = ColSubtleBorder;
        sbImg.raycastTarget = false;

        var textAreaGo = CreateUiObject("TextArea", searchBoxGo.transform);
        var textAreaRt = textAreaGo.GetComponent<RectTransform>();
        textAreaRt.anchorMin = Vector2.zero;
        textAreaRt.anchorMax = Vector2.one;
        textAreaRt.offsetMin = new Vector2(14f, 4f);
        textAreaRt.offsetMax = new Vector2(-34f, -4f);
        textAreaGo.AddComponent<RectMask2D>();

        var placeholderTmp = CreateText("Placeholder", textAreaGo.transform, "搜索卡名 / 拼音 / 曾用名...", 15f, FontStyles.Normal, ColTextDim, TextAlignmentOptions.MidlineLeft);
        StretchFill(placeholderTmp.gameObject);
        placeholderTmp.textWrappingMode = TextWrappingModes.NoWrap;
        placeholderTmp.overflowMode = TextOverflowModes.Ellipsis;
        placeholderTmp.raycastTarget = false;

        var inputTmp = CreateText("Text", textAreaGo.transform, string.Empty, 15f, FontStyles.Normal, ColTextPrimary, TextAlignmentOptions.MidlineLeft);
        StretchFill(inputTmp.gameObject);
        inputTmp.textWrappingMode = TextWrappingModes.NoWrap;
        inputTmp.raycastTarget = false;

        _searchInput = searchBoxGo.AddComponent<TMP_InputField>();
        _searchInput.textViewport = textAreaRt;
        _searchInput.textComponent = inputTmp;
        _searchInput.placeholder = placeholderTmp;
        _searchInput.lineType = TMP_InputField.LineType.SingleLine;
        _searchInput.caretColor = ColGoldBright;
        _searchInput.selectionColor = new Color(0.95f, 0.80f, 0.36f, 0.28f);
        _searchInput.onValueChanged.AddListener(OnSearchInputChanged);

        // 搜索框内清空按钮
        var clearBtnGo = CreateUiObject("ClearSearchBtn", searchBoxGo.transform);
        var clearRt = clearBtnGo.GetComponent<RectTransform>();
        clearRt.anchorMin = new Vector2(1f, 0.5f);
        clearRt.anchorMax = new Vector2(1f, 0.5f);
        clearRt.pivot = new Vector2(1f, 0.5f);
        clearRt.anchoredPosition = new Vector2(-6f, 0f);
        clearRt.sizeDelta = new Vector2(24f, 24f);
        var clearBg = clearBtnGo.AddComponent<Image>();
        clearBg.sprite = _spriteCircle;
        clearBg.color = new Color(0.20f, 0.26f, 0.38f, 0.85f);
        var clearBtn = clearBtnGo.AddComponent<Button>();
        clearBtn.targetGraphic = clearBg;
        clearBtn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            SetSearchQuery(string.Empty);
        });
        var clearTxt = CreateText("X", clearBtnGo.transform, "X", 13f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.Center);
        StretchFill(clearTxt.gameObject);
        clearTxt.raycastTarget = false;
        _searchClearBtnGo = clearBtnGo;
        _searchClearBtnGo.SetActive(false);

        // 4. 分类分段按钮：全部 / 物品 / 技能
        AddCategoryPill(topBarGo.transform, "all", "全部", -1, 54f);
        AddCategoryPill(topBarGo.transform, "item", "物品", 0, 54f);
        AddCategoryPill(topBarGo.transform, "skill", "技能", 1, 54f);

        // 视觉分隔细线（在 childControlWidth=true 下严格 1px）
        CreateVerticalDivider(topBarGo.transform);

        // 5. 尺寸快捷筛选：小 / 中 / 大
        AddSizePill(topBarGo.transform, "S", "小", 1, 38f);
        AddSizePill(topBarGo.transform, "M", "中", 2, 38f);
        AddSizePill(topBarGo.transform, "L", "大", 4, 38f);

        // 6. 仅看有改动开关
        _onlyChangedSlot = CreatePillSlot("OnlyChangedBtn", topBarGo.transform, "only_changed", "仅看有改动", 94f, () =>
        {
            PlayNativeClickSfx();
            _onlyChanged = !_onlyChanged;
            SyncTopFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: true);
        });

        CreateVerticalDivider(topBarGo.transform);

        // 7. 一键套用大版本抽屉入口
        _presetDrawerBtn = CreateCompactPillButton(
            "PresetBtn",
            topBarGo.transform,
            "套用版本",
            92f,
            out _presetDrawerBtnBg,
            out _,
            out _presetDrawerBtnText,
            () => ToggleDrawer(isPreset: true));

        // 8. 筛选结果计数
        var countGo = CreateUiObject("ResultCount", topBarGo.transform);
        AddLayoutElement(countGo, minW: 82f, prefW: 82f, flexW: 0f);
        _resultCountText = CreateText("CountTxt", countGo.transform, "共 0 张", 14f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.MidlineRight);
        StretchFill(_resultCountText.gameObject);
        _resultCountText.textWrappingMode = TextWrappingModes.NoWrap;
        _resultCountText.raycastTarget = false;

        // 9. 暗金关闭按钮（纯中文零缺字）
        var closeGo = CreateUiObject("CloseCompendiumBtn", topBarGo.transform);
        AddLayoutElement(closeGo, minW: 54f, prefW: 54f, flexW: 0f);
        var closeBg = closeGo.AddComponent<Image>();
        closeBg.sprite = _spritePill;
        closeBg.type = Image.Type.Sliced;
        closeBg.color = new Color(0.24f, 0.11f, 0.13f, 0.94f);
        var closeBorder = CreateUiObject("Border", closeGo.transform);
        StretchFill(closeBorder);
        var closeBorderImg = closeBorder.AddComponent<Image>();
        closeBorderImg.sprite = _spriteBorder;
        closeBorderImg.type = Image.Type.Sliced;
        closeBorderImg.color = new Color(0.86f, 0.42f, 0.44f, 0.68f);
        closeBorderImg.raycastTarget = false;
        _closeBtn = closeGo.AddComponent<Button>();
        _closeBtn.targetGraphic = closeBg;
        _closeBtn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            _onRequestClose?.Invoke();
        });
        var closeTxt = CreateText("Label", closeGo.transform, "关闭", 14f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.Center);
        StretchFill(closeTxt.gameObject);
        closeTxt.textWrappingMode = TextWrappingModes.NoWrap;
        closeTxt.raycastTarget = false;
    }

    private void AddCategoryPill(Transform parent, string key, string label, int filterVal, float width)
    {
        var slot = CreatePillSlot("Cat_" + key, parent, key, label, width, () =>
        {
            PlayNativeClickSfx();
            _categoryFilter = filterVal;
            SyncTopFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });
        _categorySlots.Add(slot);
    }

    private void AddSizePill(Transform parent, string key, string label, byte bit, float width)
    {
        var slot = CreatePillSlot("Size_" + key, parent, key, label, width, () =>
        {
            PlayNativeClickSfx();
            _sizeMask ^= bit;
            SyncTopFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });
        _sizeSlots.Add(slot);
    }

    // ── UI 层次搭建：3. 左侧原生英雄竖轨 ──────────────────────────────────────

    private void BuildLeftHeroRail()
    {
        var railGo = CreateUiObject("LeftHeroRail", _topAndHeroRoot);
        var railRt = railGo.GetComponent<RectTransform>();
        railRt.anchorMin = new Vector2(0f, 0f);
        railRt.anchorMax = new Vector2(0f, 1f);
        railRt.offsetMin = new Vector2(14f, 14f);
        railRt.offsetMax = new Vector2(116f, -86f);

        var railBg = railGo.AddComponent<Image>();
        railBg.sprite = _spriteRounded;
        railBg.type = Image.Type.Sliced;
        railBg.color = ColRailBg;

        var railBorder = CreateUiObject("Border", railGo.transform);
        StretchFill(railBorder);
        var railBorderImg = railBorder.AddComponent<Image>();
        railBorderImg.sprite = _spriteBorder;
        railBorderImg.type = Image.Type.Sliced;
        railBorderImg.color = ColSubtleBorder;
        railBorderImg.raycastTarget = false;

        // 上半部可滚动英雄肖像列表（适应多英雄与不同纵横比屏幕）
        var scrollGo = CreateUiObject("HeroScroll", railGo.transform);
        var scrollRt = scrollGo.GetComponent<RectTransform>();
        scrollRt.anchorMin = new Vector2(0f, 0f);
        scrollRt.anchorMax = new Vector2(1f, 1f);
        scrollRt.offsetMin = new Vector2(6f, 54f);
        scrollRt.offsetMax = new Vector2(-6f, -8f);

        var viewportGo = CreateUiObject("Viewport", scrollGo.transform);
        var viewportRt = StretchFill(viewportGo);
        viewportGo.AddComponent<RectMask2D>();
        var vpImg = viewportGo.AddComponent<Image>();
        vpImg.color = Color.clear;
        vpImg.raycastTarget = true;

        var contentGo = CreateUiObject("Content", viewportGo.transform);
        var contentRt = contentGo.GetComponent<RectTransform>();
        contentRt.anchorMin = new Vector2(0f, 1f);
        contentRt.anchorMax = new Vector2(1f, 1f);
        contentRt.pivot = new Vector2(0.5f, 1f);
        contentRt.anchoredPosition = Vector2.zero;
        contentRt.sizeDelta = Vector2.zero;

        var vlg = contentGo.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = 6f;
        vlg.padding = new RectOffset(2, 2, 2, 4);
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = false;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var csf = contentGo.AddComponent<ContentSizeFitter>();
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var scroll = scrollGo.AddComponent<ScrollRect>();
        scroll.viewport = viewportRt;
        scroll.content = contentRt;
        scroll.horizontal = false;
        scroll.vertical = true;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 36f;

        for (int i = 0; i < HeroSpecs.Length; i++)
        {
            var spec = HeroSpecs[i];
            var slot = CreateHeroRailButton(contentGo.transform, spec);
            _heroSlots.Add(slot);
        }

        // 底部独立「已启用」筛选切换按钮
        var bottomWrap = CreateUiObject("OnlyEnabledWrap", railGo.transform);
        var bwRt = bottomWrap.GetComponent<RectTransform>();
        bwRt.anchorMin = new Vector2(0f, 0f);
        bwRt.anchorMax = new Vector2(1f, 0f);
        bwRt.pivot = new Vector2(0.5f, 0f);
        bwRt.offsetMin = new Vector2(8f, 8f);
        bwRt.offsetMax = new Vector2(-8f, 46f);

        _onlyEnabledSlot = CreatePillSlot("OnlyEnabledBtn", bottomWrap.transform, "only_enabled", "仅已启用", 86f, () =>
        {
            PlayNativeClickSfx();
            _onlyEnabled = !_onlyEnabled;
            SyncHeroRailVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });
        StretchFill(_onlyEnabledSlot.Button.gameObject);
    }

    private HeroRailButtonSlot CreateHeroRailButton(Transform parent, HeroRailSpec spec)
    {
        var go = CreateUiObject("Hero_" + spec.Key, parent);
        var rt = go.GetComponent<RectTransform>();
        rt.sizeDelta = new Vector2(0f, 70f);
        AddLayoutElement(go, prefH: 70f);

        var bg = go.AddComponent<Image>();
        bg.sprite = _spriteRounded;
        bg.type = Image.Type.Sliced;
        bg.color = ColPillNormal;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        btn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            _heroMask = spec.MaskBit;
            SyncHeroRailVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });

        // 圆形肖像外环
        var ringGo = CreateUiObject("PortraitRing", go.transform);
        var ringRt = ringGo.GetComponent<RectTransform>();
        ringRt.anchorMin = new Vector2(0.5f, 1f);
        ringRt.anchorMax = new Vector2(0.5f, 1f);
        ringRt.pivot = new Vector2(0.5f, 1f);
        ringRt.anchoredPosition = new Vector2(0f, -6f);
        ringRt.sizeDelta = new Vector2(40f, 40f);
        var ringImg = ringGo.AddComponent<Image>();
        ringImg.sprite = _spriteCircle;
        ringImg.color = new Color(spec.AccentColor.r, spec.AccentColor.g, spec.AccentColor.b, 0.42f);
        ringImg.raycastTarget = false;

        // 圆形内衬与肖像图（加载完成前展示精致英雄首字徽）
        var innerGo = CreateUiObject("PortraitWell", ringGo.transform);
        var innerRt = innerGo.GetComponent<RectTransform>();
        innerRt.anchorMin = Vector2.zero;
        innerRt.anchorMax = Vector2.one;
        innerRt.offsetMin = new Vector2(3f, 3f);
        innerRt.offsetMax = new Vector2(-3f, -3f);
        var innerImg = innerGo.AddComponent<Image>();
        innerImg.sprite = _spriteCircle;
        innerImg.color = new Color(0.06f, 0.085f, 0.135f, 1f);
        innerImg.raycastTarget = false;

        var maskComp = innerGo.AddComponent<Mask>();
        maskComp.showMaskGraphic = true;

        var portraitGo = CreateUiObject("PortraitImg", innerGo.transform);
        StretchFill(portraitGo);
        var portraitImg = portraitGo.AddComponent<Image>();
        portraitImg.preserveAspect = true;
        portraitImg.color = Color.white;
        portraitImg.enabled = false;
        portraitImg.raycastTarget = false;

        var glyphTxt = CreateText("Glyph", innerGo.transform, spec.ShortGlyph, 17f, FontStyles.Bold, spec.AccentColor, TextAlignmentOptions.Center);
        StretchFill(glyphTxt.gameObject);
        glyphTxt.raycastTarget = false;

        var labelTxt = CreateText("Label", go.transform, spec.DisplayZh, 12.5f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.Center);
        var lRt = labelTxt.GetComponent<RectTransform>();
        lRt.anchorMin = new Vector2(0f, 0f);
        lRt.anchorMax = new Vector2(1f, 0f);
        lRt.pivot = new Vector2(0.5f, 0f);
        lRt.offsetMin = new Vector2(2f, 3f);
        lRt.offsetMax = new Vector2(-2f, 22f);
        labelTxt.textWrappingMode = TextWrappingModes.NoWrap;
        labelTxt.overflowMode = TextOverflowModes.Ellipsis;
        labelTxt.raycastTarget = false;

        return new HeroRailButtonSlot
        {
            Spec = spec,
            Button = btn,
            BgImage = bg,
            RingImage = ringImg,
            PortraitImage = portraitImg,
            GlyphText = glyphTxt,
            LabelText = labelTxt,
        };
    }

    // ── UI 层次搭建：4. 中部虚拟化千卡网格井 ──────────────────────────────────

    private void BuildCenterGridPanel()
    {
        var wellBg = _centerGridRoot.gameObject.AddComponent<Image>();
        wellBg.sprite = _spriteRounded;
        wellBg.type = Image.Type.Sliced;
        wellBg.color = ColGridWellBg;

        var wellBorder = CreateUiObject("Border", _centerGridRoot);
        StretchFill(wellBorder);
        var wbImg = wellBorder.AddComponent<Image>();
        wbImg.sprite = _spriteBorder;
        wbImg.type = Image.Type.Sliced;
        wbImg.color = ColSubtleBorder;
        wbImg.raycastTarget = false;

        var hostGo = CreateUiObject("GridViewportHost", _centerGridRoot);
        var hostRt = hostGo.GetComponent<RectTransform>();
        hostRt.anchorMin = Vector2.zero;
        hostRt.anchorMax = Vector2.one;
        hostRt.offsetMin = new Vector2(4f, 4f);
        hostRt.offsetMax = new Vector2(-4f, -4f);

        _grid = new HistoricalVirtualizedCardGrid();
        _grid.Initialize(hostRt, _thumbs, _font);
        _grid.OnEntrySelected += OnGridEntrySelected;

        // 空状态面板（0 命中时优雅提示）
        _emptyStateGo = CreateUiObject("EmptyState", _centerGridRoot);
        StretchFill(_emptyStateGo);
        var emptyLayout = _emptyStateGo.AddComponent<VerticalLayoutGroup>();
        emptyLayout.spacing = 14f;
        emptyLayout.childAlignment = TextAnchor.MiddleCenter;
        emptyLayout.childControlWidth = false;
        emptyLayout.childControlHeight = false;

        _emptyStateText = CreateText("EmptyMsg", _emptyStateGo.transform, "没有找到符合条件的卡牌", 18f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.Center);
        _emptyStateText.GetComponent<RectTransform>().sizeDelta = new Vector2(320f, 32f);

        CreateCompactPillButton("ResetFilterBtn", _emptyStateGo.transform, "重置筛选条件", 136f, out _, out _, out _, () =>
        {
            PlayNativeClickSfx();
            ResetAllFilters();
        });
        _emptyStateGo.SetActive(false);
    }

    // ── UI 层次搭建：5. 右侧高保真真卡舞台 + 版本时间轴 + 5 阶 + 13 附魔 + Diff ──

    private void BuildRightStagePanel()
    {
        var stageBg = _rightStageRoot.gameObject.AddComponent<Image>();
        stageBg.sprite = _spriteRounded;
        stageBg.type = Image.Type.Sliced;
        stageBg.color = ColStageBg;

        var stageBorder = CreateUiObject("Border", _rightStageRoot);
        StretchFill(stageBorder);
        var sbImg = stageBorder.AddComponent<Image>();
        sbImg.sprite = _spriteBorder;
        sbImg.type = Image.Type.Sliced;
        sbImg.color = ColGoldBorder;
        sbImg.raycastTarget = false;

        var innerGo = CreateUiObject("StageColumn", _rightStageRoot);
        var innerRt = innerGo.GetComponent<RectTransform>();
        innerRt.anchorMin = Vector2.zero;
        innerRt.anchorMax = Vector2.one;
        innerRt.offsetMin = new Vector2(14f, 12f);
        innerRt.offsetMax = new Vector2(-14f, -12f);

        var col = innerGo.AddComponent<VerticalLayoutGroup>();
        col.spacing = 8f;
        col.childAlignment = TextAnchor.UpperCenter;
        col.childControlWidth = true;
        col.childControlHeight = true;
        col.childForceExpandWidth = true;
        col.childForceExpandHeight = false;

        BuildTimelineHeader(innerGo.transform);
        BuildDualStageArea(innerGo.transform);
        BuildTierGemRow(innerGo.transform);
        BuildEnchantmentGridRow(innerGo.transform);
        BuildCompactDiffBar(innerGo.transform);
        BuildBottomActionBar(innerGo.transform);

        // 初始化右侧 2D 真卡与脱管原生详情舞台，并接收其采摘的原版英雄图标
        _stage = new HistoricalPreviewStage();
        _stage.OnHeroIconsHarvested += ApplyHarvestedHeroIcons;
        _stage.Initialize(
            _stageCardSlotRect,
            _stageTooltipViewport,
            _stageTooltipContent,
            _stageTooltipScroll,
            _thumbs,
            _font);
    }

    private void BuildTimelineHeader(Transform parent)
    {
        var headerGo = CreateUiObject("TimelineHeader", parent);
        AddLayoutElement(headerGo, minH: 68f, prefH: 68f);

        var vlg = headerGo.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = 5f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        // 第 1 行：[<] + 横向版本胶囊条 + [>]
        var row1 = CreateUiObject("VersionBarRow", headerGo.transform);
        AddLayoutElement(row1, minH: 38f, prefH: 38f);
        var hlg = row1.AddComponent<HorizontalLayoutGroup>();
        hlg.spacing = 6f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;

        _prevVersionBtn = CreateCompactPillButton("PrevVerBtn", row1.transform, "<", 34f, out _, out _, out _, () => StepRevision(-1));

        var scrollGo = CreateUiObject("TimelineScroll", row1.transform);
        AddLayoutElement(scrollGo, minW: 120f, flexW: 1f);
        var scrollBg = scrollGo.AddComponent<Image>();
        scrollBg.sprite = _spritePill;
        scrollBg.type = Image.Type.Sliced;
        scrollBg.color = ColSubPanelBg;

        var vpGo = CreateUiObject("Viewport", scrollGo.transform);
        var vpRt = vpGo.GetComponent<RectTransform>();
        vpRt.anchorMin = Vector2.zero;
        vpRt.anchorMax = Vector2.one;
        vpRt.offsetMin = new Vector2(4f, 3f);
        vpRt.offsetMax = new Vector2(-4f, -3f);
        vpGo.AddComponent<RectMask2D>();
        var vpImg = vpGo.AddComponent<Image>();
        vpImg.color = Color.clear;
        vpImg.raycastTarget = true;

        var contentGo = CreateUiObject("Content", vpGo.transform);
        _timelineContent = contentGo.GetComponent<RectTransform>();
        _timelineContent.anchorMin = new Vector2(0f, 0f);
        _timelineContent.anchorMax = new Vector2(0f, 1f);
        _timelineContent.pivot = new Vector2(0f, 0.5f);
        _timelineContent.anchoredPosition = Vector2.zero;
        _timelineContent.sizeDelta = new Vector2(0f, 0f);

        var tHlg = contentGo.AddComponent<HorizontalLayoutGroup>();
        tHlg.spacing = 6f;
        tHlg.padding = new RectOffset(4, 4, 0, 0);
        tHlg.childAlignment = TextAnchor.MiddleLeft;
        tHlg.childControlWidth = true;
        tHlg.childControlHeight = true;
        tHlg.childForceExpandWidth = false;
        tHlg.childForceExpandHeight = true;

        var tCsf = contentGo.AddComponent<ContentSizeFitter>();
        tCsf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;

        _timelineScroll = scrollGo.AddComponent<ScrollRect>();
        _timelineScroll.viewport = vpRt;
        _timelineScroll.content = _timelineContent;
        _timelineScroll.horizontal = true;
        _timelineScroll.vertical = false;
        _timelineScroll.movementType = ScrollRect.MovementType.Clamped;
        _timelineScroll.scrollSensitivity = 28f;

        _nextVersionBtn = CreateCompactPillButton("NextVerBtn", row1.transform, ">", 34f, out _, out _, out _, () => StepRevision(+1));

        // 第 2 行：版本跨度说明 + 右侧闪卡切换
        var row2 = CreateUiObject("VersionSubRow", headerGo.transform);
        AddLayoutElement(row2, minH: 24f, prefH: 24f);
        var hlg2 = row2.AddComponent<HorizontalLayoutGroup>();
        hlg2.spacing = 8f;
        hlg2.childAlignment = TextAnchor.MiddleLeft;
        hlg2.childControlWidth = true;
        hlg2.childControlHeight = true;
        hlg2.childForceExpandWidth = false;
        hlg2.childForceExpandHeight = true;

        var subGo = CreateUiObject("StageSubtitle", row2.transform);
        AddLayoutElement(subGo, minW: 120f, flexW: 1f);
        _stageSubtitleText = CreateText("Txt", subGo.transform, "选择一张卡牌查看历史版本", 13.5f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(_stageSubtitleText.gameObject);
        _stageSubtitleText.overflowMode = TextOverflowModes.Ellipsis;
        _stageSubtitleText.textWrappingMode = TextWrappingModes.NoWrap;
        _stageSubtitleText.raycastTarget = false;

        _foilToggleSlot = CreatePillSlot("FoilBtn", row2.transform, "foil", "闪卡: 关", 80f, () =>
        {
            PlayNativeClickSfx();
            _isFoil = !_isFoil;
            if (_foilToggleSlot?.LabelText != null)
            {
                _foilToggleSlot.LabelText.text = _isFoil ? "闪卡: 开" : "闪卡: 关";
            }
            UpdatePillActive(_foilToggleSlot, _isFoil, ColGoldBright);
            RenderCurrentStageSelection();
        });
    }

    private void BuildDualStageArea(Transform parent)
    {
        var stageContainer = CreateUiObject("DualStageArea", parent);
        AddLayoutElement(stageContainer, minH: 300f, prefH: 470f, flexH: 1f);

        // ── 模式 A：原版真卡 + 脱管原生详情并排舞台 ────────────────────────────
        _previewModeRoot = CreateUiObject("PreviewModeRoot", stageContainer.transform);
        StretchFill(_previewModeRoot);

        // 左侧 43%：2D 真卡展台
        var cardWellGo = CreateUiObject("CardPedestal", _previewModeRoot.transform);
        var cardWellRt = cardWellGo.GetComponent<RectTransform>();
        cardWellRt.anchorMin = new Vector2(0f, 0f);
        cardWellRt.anchorMax = new Vector2(0.43f, 1f);
        cardWellRt.offsetMin = Vector2.zero;
        cardWellRt.offsetMax = new Vector2(-5f, 0f);

        var pedBg = cardWellGo.AddComponent<Image>();
        pedBg.sprite = _spriteRounded;
        pedBg.type = Image.Type.Sliced;
        pedBg.color = ColCardPedestalBg;

        var pedBorder = CreateUiObject("Border", cardWellGo.transform);
        StretchFill(pedBorder);
        var pbImg = pedBorder.AddComponent<Image>();
        pbImg.sprite = _spriteBorder;
        pbImg.type = Image.Type.Sliced;
        pbImg.color = ColSubtleBorder;
        pbImg.raycastTarget = false;

        var cardSlotGo = CreateUiObject("CardPreviewSlot", cardWellGo.transform);
        _stageCardSlotRect = cardSlotGo.GetComponent<RectTransform>();
        _stageCardSlotRect.anchorMin = new Vector2(0.05f, 0.04f);
        _stageCardSlotRect.anchorMax = new Vector2(0.95f, 0.96f);
        _stageCardSlotRect.offsetMin = Vector2.zero;
        _stageCardSlotRect.offsetMax = Vector2.zero;

        // 右侧 57%：原生详情槽（可垂直滚动，绝不截断长多词条卡）
        var tipWellGo = CreateUiObject("TooltipWell", _previewModeRoot.transform);
        var tipWellRt = tipWellGo.GetComponent<RectTransform>();
        tipWellRt.anchorMin = new Vector2(0.43f, 0f);
        tipWellRt.anchorMax = new Vector2(1f, 1f);
        tipWellRt.offsetMin = new Vector2(5f, 0f);
        tipWellRt.offsetMax = Vector2.zero;

        var tipBg = tipWellGo.AddComponent<Image>();
        tipBg.sprite = _spriteRounded;
        tipBg.type = Image.Type.Sliced;
        tipBg.color = ColSubPanelBg;

        var tipBorder = CreateUiObject("Border", tipWellGo.transform);
        StretchFill(tipBorder);
        var tbImg = tipBorder.AddComponent<Image>();
        tbImg.sprite = _spriteBorder;
        tbImg.type = Image.Type.Sliced;
        tbImg.color = ColSubtleBorder;
        tbImg.raycastTarget = false;

        var tipVpGo = CreateUiObject("Viewport", tipWellGo.transform);
        _stageTooltipViewport = tipVpGo.GetComponent<RectTransform>();
        _stageTooltipViewport.anchorMin = Vector2.zero;
        _stageTooltipViewport.anchorMax = Vector2.one;
        _stageTooltipViewport.offsetMin = new Vector2(6f, 6f);
        _stageTooltipViewport.offsetMax = new Vector2(-6f, -6f);
        tipVpGo.AddComponent<RectMask2D>();
        var tipVpImg = tipVpGo.AddComponent<Image>();
        tipVpImg.color = Color.clear;
        tipVpImg.raycastTarget = true;

        var tipContentGo = CreateUiObject("Content", tipVpGo.transform);
        _stageTooltipContent = tipContentGo.GetComponent<RectTransform>();
        _stageTooltipContent.anchorMin = new Vector2(0f, 1f);
        _stageTooltipContent.anchorMax = new Vector2(1f, 1f);
        _stageTooltipContent.pivot = new Vector2(0.5f, 1f);
        _stageTooltipContent.anchoredPosition = Vector2.zero;
        _stageTooltipContent.sizeDelta = new Vector2(0f, 440f);
        // 严禁在此挂 VerticalLayoutGroup/ContentSizeFitter，以免把无 LayoutElement 的脱管原生 Tooltip 压扁为 0 高度！

        _stageTooltipScroll = tipWellGo.AddComponent<ScrollRect>();
        _stageTooltipScroll.viewport = _stageTooltipViewport;
        _stageTooltipScroll.content = _stageTooltipContent;
        _stageTooltipScroll.horizontal = false;
        _stageTooltipScroll.vertical = true;
        _stageTooltipScroll.movementType = ScrollRect.MovementType.Clamped;
        _stageTooltipScroll.scrollSensitivity = 36f;

        // ── 模式 B：红绿并排版本对比视图 ──────────────────────────────────────
        BuildCompareModeArea(stageContainer.transform);
    }

    private void BuildCompareModeArea(Transform parent)
    {
        _compareModeRoot = CreateUiObject("CompareModeRoot", parent);
        StretchFill(_compareModeRoot);

        var bg = _compareModeRoot.AddComponent<Image>();
        bg.sprite = _spriteRounded;
        bg.type = Image.Type.Sliced;
        bg.color = ColSubPanelBg;

        var border = CreateUiObject("Border", _compareModeRoot.transform);
        StretchFill(border);
        var bImg = border.AddComponent<Image>();
        bImg.sprite = _spriteBorder;
        bImg.type = Image.Type.Sliced;
        bImg.color = ColGoldBorder;
        bImg.raycastTarget = false;

        var vlg = _compareModeRoot.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(12, 12, 10, 10);
        vlg.spacing = 8f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        // 顶部对比标题（显式 flexH=0 防止被 VerticalLayoutGroup 拉伸）
        var hdrGo = CreateUiObject("CompareHeader", _compareModeRoot.transform);
        AddLayoutElement(hdrGo, minH: 26f, prefH: 26f, flexH: 0f);
        _compareHeaderText = CreateText("Txt", hdrGo.transform, "历史版本对比", 16f, FontStyles.Bold, ColGoldBright, TextAlignmentOptions.MidlineLeft);
        StretchFill(_compareHeaderText.gameObject);

        // 结构化改动徽章行（严锁 32px 单行紧凑胶囊，多余垂直空间 100% 归下方红绿明细栏）
        var chipsGo = CreateUiObject("CompareSummaryChips", _compareModeRoot.transform);
        chipsGo.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 32f);
        AddLayoutElement(chipsGo, minH: 32f, prefH: 32f, flexH: 0f);
        _compareSummaryChipsRoot = chipsGo.GetComponent<RectTransform>();
        var chipHlg = chipsGo.AddComponent<HorizontalLayoutGroup>();
        chipHlg.spacing = 6f;
        chipHlg.childAlignment = TextAnchor.MiddleLeft;
        chipHlg.childControlWidth = true;
        chipHlg.childControlHeight = false;
        chipHlg.childForceExpandWidth = false;
        chipHlg.childForceExpandHeight = false;

        // 同版本提示条（仅当所选版本即为当前版时显示，显式 flexH=0）
        _compareSameNoticeGo = CreateUiObject("SameVersionNotice", _compareModeRoot.transform);
        AddLayoutElement(_compareSameNoticeGo, minH: 32f, prefH: 32f, flexH: 0f);
        var noticeBg = _compareSameNoticeGo.AddComponent<Image>();
        noticeBg.sprite = _spritePill;
        noticeBg.type = Image.Type.Sliced;
        noticeBg.color = ColAmberBg;
        _compareSameNoticeText = CreateText("Txt", _compareSameNoticeGo.transform,
            "当前查看的即为最新版本，切换上方其他历史版本可查看红绿差异对比", 13.5f, FontStyles.Normal, ColAmberText, TextAlignmentOptions.Center);
        StretchFill(_compareSameNoticeText.gameObject);
        _compareSameNoticeGo.SetActive(false);

        // 双列主体（左：历史版本；右：当前版本）
        var colsGo = CreateUiObject("CompareColumns", _compareModeRoot.transform);
        AddLayoutElement(colsGo, minH: 180f, flexH: 1f);
        var colsHlg = colsGo.AddComponent<HorizontalLayoutGroup>();
        colsHlg.spacing = 10f;
        colsHlg.childAlignment = TextAnchor.UpperCenter;
        colsHlg.childControlWidth = true;
        colsHlg.childControlHeight = true;
        colsHlg.childForceExpandWidth = true;
        colsHlg.childForceExpandHeight = true;

        BuildSingleCompareColumn(colsGo.transform, "HistoryCol", "历史版本", ColAmberText,
            out _compareHistoryTitleText, out _compareHistoryScroll, out _compareHistoryContent);
        BuildSingleCompareColumn(colsGo.transform, "CurrentCol", "当前版本", ColEmeraldBright,
            out _compareCurrentTitleText, out _compareCurrentScroll, out _compareCurrentContent);

        _compareModeRoot.SetActive(false);
    }

    private void BuildSingleCompareColumn(
        Transform parent,
        string name,
        string defaultTitle,
        Color titleColor,
        out TextMeshProUGUI titleText,
        out ScrollRect scrollRect,
        out RectTransform contentRect)
    {
        var colGo = CreateUiObject(name, parent);
        var colBg = colGo.AddComponent<Image>();
        colBg.sprite = _spriteRounded;
        colBg.type = Image.Type.Sliced;
        colBg.color = ColCardPedestalBg;

        var colBorder = CreateUiObject("Border", colGo.transform);
        StretchFill(colBorder);
        var cbImg = colBorder.AddComponent<Image>();
        cbImg.sprite = _spriteBorder;
        cbImg.type = Image.Type.Sliced;
        cbImg.color = ColSubtleBorder;
        cbImg.raycastTarget = false;

        var vlg = colGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(8, 8, 8, 8);
        vlg.spacing = 6f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var titleGo = CreateUiObject("ColTitle", colGo.transform);
        AddLayoutElement(titleGo, minH: 24f, prefH: 24f);
        titleText = CreateText("Txt", titleGo.transform, defaultTitle, 14.5f, FontStyles.Bold, titleColor, TextAlignmentOptions.MidlineLeft);
        StretchFill(titleText.gameObject);

        var scrollGo = CreateUiObject("Scroll", colGo.transform);
        AddLayoutElement(scrollGo, minH: 120f, flexH: 1f);

        var vpGo = CreateUiObject("Viewport", scrollGo.transform);
        var vpRt = StretchFill(vpGo);
        vpGo.AddComponent<RectMask2D>();
        var vpImg = vpGo.AddComponent<Image>();
        vpImg.color = Color.clear;
        vpImg.raycastTarget = true;

        var contentGo = CreateUiObject("Content", vpGo.transform);
        contentRect = contentGo.GetComponent<RectTransform>();
        contentRect.anchorMin = new Vector2(0f, 1f);
        contentRect.anchorMax = new Vector2(1f, 1f);
        contentRect.pivot = new Vector2(0.5f, 1f);
        contentRect.anchoredPosition = Vector2.zero;
        contentRect.sizeDelta = Vector2.zero;

        var cVlg = contentGo.AddComponent<VerticalLayoutGroup>();
        cVlg.spacing = 5f;
        cVlg.padding = new RectOffset(2, 2, 2, 6);
        cVlg.childAlignment = TextAnchor.UpperLeft;
        cVlg.childControlWidth = true;
        cVlg.childControlHeight = true;
        cVlg.childForceExpandWidth = true;
        cVlg.childForceExpandHeight = false;

        var cCsf = contentGo.AddComponent<ContentSizeFitter>();
        cCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        scrollRect = scrollGo.AddComponent<ScrollRect>();
        scrollRect.viewport = vpRt;
        scrollRect.content = contentRect;
        scrollRect.horizontal = false;
        scrollRect.vertical = true;
        scrollRect.movementType = ScrollRect.MovementType.Clamped;
        scrollRect.scrollSensitivity = 32f;
    }

    private void BuildTierGemRow(Transform parent)
    {
        var rowGo = CreateUiObject("TierGemRow", parent);
        AddLayoutElement(rowGo, minH: 38f, prefH: 38f);

        var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
        hlg.spacing = 6f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;

        var lblGo = CreateUiObject("TierLabel", rowGo.transform);
        AddLayoutElement(lblGo, prefW: 44f);
        var lblTxt = CreateText("Txt", lblGo.transform, "品阶", 13.5f, FontStyles.Bold, ColTextMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(lblTxt.gameObject);

        for (int i = 0; i < AllTiers.Length; i++)
        {
            ETier tier = AllTiers[i];
            Color tierColor = HistoricalPreviewStage.GetTierFrameColor(tier);
            string display = HistoricalPreviewStage.GetTierDisplayZh(tier);

            var go = CreateUiObject("Tier_" + tier, rowGo.transform);
            AddLayoutElement(go, minW: 76f, flexW: 1f);

            var bg = go.AddComponent<Image>();
            bg.sprite = _spritePill;
            bg.type = Image.Type.Sliced;
            bg.color = ColPillNormal;

            var borderGo = CreateUiObject("Border", go.transform);
            StretchFill(borderGo);
            var borderImg = borderGo.AddComponent<Image>();
            borderImg.sprite = _spriteBorder;
            borderImg.type = Image.Type.Sliced;
            borderImg.color = ColSubtleBorder;
            borderImg.raycastTarget = false;

            var innerHlg = go.AddComponent<HorizontalLayoutGroup>();
            innerHlg.padding = new RectOffset(8, 8, 4, 4);
            innerHlg.spacing = 6f;
            innerHlg.childAlignment = TextAnchor.MiddleCenter;
            innerHlg.childControlWidth = false;
            innerHlg.childControlHeight = false;

            var gemGo = CreateUiObject("Gem", go.transform);
            gemGo.GetComponent<RectTransform>().sizeDelta = new Vector2(10f, 10f);
            var gemImg = gemGo.AddComponent<Image>();
            gemImg.sprite = _spriteCircle;
            gemImg.color = tierColor;
            gemImg.raycastTarget = false;

            var txt = CreateText("Label", go.transform, display, 14f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.Center);
            txt.GetComponent<RectTransform>().sizeDelta = new Vector2(44f, 24f);
            txt.raycastTarget = false;

            var btn = go.AddComponent<Button>();
            btn.targetGraphic = bg;
            ETier captured = tier;
            btn.onClick.AddListener(() => SelectTier(captured, playSound: true));

            _tierSlots.Add(new TierButtonSlot
            {
                Tier = tier,
                Button = btn,
                BgImage = bg,
                BorderImage = borderImg,
                GemDot = gemImg,
                LabelText = txt,
            });
        }
    }

    private void BuildEnchantmentGridRow(Transform parent)
    {
        _enchantSectionGo = CreateUiObject("EnchantSection", parent);
        AddLayoutElement(_enchantSectionGo, minH: 74f, prefH: 74f);

        var hlg = _enchantSectionGo.AddComponent<HorizontalLayoutGroup>();
        hlg.spacing = 6f;
        hlg.childAlignment = TextAnchor.UpperLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;

        var lblGo = CreateUiObject("EnchantLabel", _enchantSectionGo.transform);
        AddLayoutElement(lblGo, prefW: 44f);
        var lblTxt = CreateText("Txt", lblGo.transform, "附魔", 13.5f, FontStyles.Bold, ColTextMuted, TextAlignmentOptions.TopLeft);
        var lRt = StretchFill(lblTxt.gameObject);
        lRt.offsetMax = new Vector2(0f, -6f);

        var gridHolder = CreateUiObject("EnchantGridHolder", _enchantSectionGo.transform);
        AddLayoutElement(gridHolder, minW: 200f, flexW: 1f);

        // 2 行自适应 7 列芯片网格（所有 14 枚芯片 100% 干净排布，无溢出行）
        var gridGo = CreateUiObject("EnchantGrid", gridHolder.transform);
        _enchantGridRoot = StretchFill(gridGo);
        var glg = gridGo.AddComponent<GridLayoutGroup>();
        glg.cellSize = new Vector2(94f, 32f);
        glg.spacing = new Vector2(6f, 6f);
        glg.constraint = GridLayoutGroup.Constraint.FixedRowCount;
        glg.constraintCount = 2;
        glg.startAxis = GridLayoutGroup.Axis.Horizontal;
        glg.childAlignment = TextAnchor.UpperLeft;

        for (int i = 0; i < EnchantOrder.Length; i++)
        {
            var spec = EnchantOrder[i];
            var slot = CreateEnchantChip(gridGo.transform, spec);
            _enchantSlots.Add(slot);
        }

        // 技能卡无附魔的简洁单行说明
        _skillNoEnchantNoticeGo = CreateUiObject("SkillNoEnchantNotice", gridHolder.transform);
        StretchFill(_skillNoEnchantNoticeGo);
        var noticeBg = _skillNoEnchantNoticeGo.AddComponent<Image>();
        noticeBg.sprite = _spritePill;
        noticeBg.type = Image.Type.Sliced;
        noticeBg.color = ColSubPanelBg;
        var noticeTxt = CreateText("Txt", _skillNoEnchantNoticeGo.transform, "技能卡不可附魔", 13.5f, FontStyles.Normal, ColTextDim, TextAlignmentOptions.Center);
        StretchFill(noticeTxt.gameObject);
        _skillNoEnchantNoticeGo.SetActive(false);
    }

    private EnchantChipSlot CreateEnchantChip(Transform parent, EnchantChipSpec spec)
    {
        var go = CreateUiObject("Ench_" + (spec.Type.HasValue ? spec.Key : "None"), parent);

        var bg = go.AddComponent<Image>();
        bg.sprite = _spritePill;
        bg.type = Image.Type.Sliced;
        bg.color = ColPillNormal;

        var borderGo = CreateUiObject("Border", go.transform);
        StretchFill(borderGo);
        var borderImg = borderGo.AddComponent<Image>();
        borderImg.sprite = _spriteBorder;
        borderImg.type = Image.Type.Sliced;
        borderImg.color = ColSubtleBorder;
        borderImg.raycastTarget = false;

        var hlg = go.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(7, 6, 3, 3);
        hlg.spacing = 5f;
        hlg.childAlignment = TextAnchor.MiddleCenter;
        hlg.childControlWidth = false;
        hlg.childControlHeight = false;

        var dotGo = CreateUiObject("Dot", go.transform);
        dotGo.GetComponent<RectTransform>().sizeDelta = new Vector2(8f, 8f);
        var dotImg = dotGo.AddComponent<Image>();
        dotImg.sprite = _spriteCircle;
        dotImg.color = spec.AccentColor;
        dotImg.raycastTarget = false;

        var txt = CreateText("Label", go.transform, spec.DisplayZh, 13f, FontStyles.Normal, ColTextPrimary, TextAlignmentOptions.MidlineLeft);
        txt.GetComponent<RectTransform>().sizeDelta = new Vector2(60f, 22f);
        txt.textWrappingMode = TextWrappingModes.NoWrap;
        txt.overflowMode = TextOverflowModes.Ellipsis;
        txt.raycastTarget = false;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        EEnchantmentType? captured = spec.Type;
        btn.onClick.AddListener(() => SelectEnchantment(captured, playSound: true));

        return new EnchantChipSlot
        {
            Spec = spec,
            RootGo = go,
            Button = btn,
            BgImage = bg,
            BorderImage = borderImg,
            ColorDot = dotImg,
            LabelText = txt,
        };
    }

    private void BuildCompactDiffBar(Transform parent)
    {
        var rowGo = CreateUiObject("DiffSummaryBar", parent);
        AddLayoutElement(rowGo, minH: 38f, prefH: 38f);

        var bg = rowGo.AddComponent<Image>();
        bg.sprite = _spritePill;
        bg.type = Image.Type.Sliced;
        bg.color = ColSubPanelBg;

        var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(10, 8, 4, 4);
        hlg.spacing = 8f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;

        var chipsRowGo = CreateUiObject("ChipsRow", rowGo.transform);
        AddLayoutElement(chipsRowGo, minW: 120f, flexW: 1f);
        _diffChipsRowRoot = chipsRowGo.GetComponent<RectTransform>();
        var cHlg = chipsRowGo.AddComponent<HorizontalLayoutGroup>();
        cHlg.spacing = 6f;
        cHlg.childAlignment = TextAnchor.MiddleLeft;
        cHlg.childControlWidth = true;
        cHlg.childControlHeight = true;
        cHlg.childForceExpandWidth = false;
        cHlg.childForceExpandHeight = true;

        _compareToggleBtn = CreateCompactPillButton(
            "CompareToggleBtn",
            rowGo.transform,
            "对比差异",
            96f,
            out _compareToggleBg,
            out _,
            out _compareToggleText,
            () =>
            {
                PlayNativeClickSfx();
                SetCompareMode(!_isCompareMode);
            });
    }

    private void BuildBottomActionBar(Transform parent)
    {
        var barGo = CreateUiObject("BottomActionBar", parent);
        AddLayoutElement(barGo, minH: 60f, prefH: 60f);

        var bg = barGo.AddComponent<Image>();
        bg.sprite = _spriteRounded;
        bg.type = Image.Type.Sliced;
        bg.color = ColTopBarBg;

        var border = CreateUiObject("Border", barGo.transform);
        StretchFill(border);
        var bImg = border.AddComponent<Image>();
        bImg.sprite = _spriteBorder;
        bImg.type = Image.Type.Sliced;
        bImg.color = ColGoldBorder;
        bImg.raycastTarget = false;

        var hlg = barGo.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(14, 12, 8, 8);
        hlg.spacing = 12f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;

        // 左半：玩家人话状态说明
        var infoGo = CreateUiObject("StatusInfo", barGo.transform);
        AddLayoutElement(infoGo, minW: 180f, flexW: 1f);
        var vlg = infoGo.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = 2f;
        vlg.childAlignment = TextAnchor.MiddleLeft;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var mainTxtGo = CreateUiObject("MainStatus", infoGo.transform);
        AddLayoutElement(mainTxtGo, prefH: 22f);
        _applyStatusMainText = CreateText("Txt", mainTxtGo.transform, "当前使用最新版本", 14.5f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.MidlineLeft);
        StretchFill(_applyStatusMainText.gameObject);
        _applyStatusMainText.overflowMode = TextOverflowModes.Ellipsis;
        _applyStatusMainText.textWrappingMode = TextWrappingModes.NoWrap;

        var subTxtGo = CreateUiObject("SubStatus", infoGo.transform);
        AddLayoutElement(subTxtGo, prefH: 18f);
        _applyStatusSubText = CreateText("Txt", subTxtGo.transform, "配置自动保存，下局开战生效", 12.5f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(_applyStatusSubText.gameObject);
        _applyStatusSubText.overflowMode = TextOverflowModes.Ellipsis;
        _applyStatusSubText.textWrappingMode = TextWrappingModes.NoWrap;

        // 右半：复古流金主按钮
        var btnGo = CreateUiObject("PrimaryActionBtn", barGo.transform);
        AddLayoutElement(btnGo, minW: 210f, prefW: 236f);

        _primaryActionBg = btnGo.AddComponent<Image>();
        _primaryActionBg.sprite = _spritePill;
        _primaryActionBg.type = Image.Type.Sliced;
        _primaryActionBg.color = ColPillActive;

        var btnBorderGo = CreateUiObject("Border", btnGo.transform);
        StretchFill(btnBorderGo);
        _primaryActionBorder = btnBorderGo.AddComponent<Image>();
        _primaryActionBorder.sprite = _spriteBorder;
        _primaryActionBorder.type = Image.Type.Sliced;
        _primaryActionBorder.color = ColGoldBright;
        _primaryActionBorder.raycastTarget = false;

        _primaryActionText = CreateText("Label", btnGo.transform, "当前版生效中", 15.5f, FontStyles.Bold, ColGoldBright, TextAlignmentOptions.Center);
        StretchFill(_primaryActionText.gameObject);
        _primaryActionText.raycastTarget = false;

        _primaryActionBtn = btnGo.AddComponent<Button>();
        _primaryActionBtn.targetGraphic = _primaryActionBg;
        _primaryActionBtn.onClick.AddListener(OnPrimaryActionClicked);
    }

    // ── UI 层次搭建：6. 顶栏抽屉（套用大版本 / 已启用清单）────────────────────

    private void BuildOverlayDrawers()
    {
        // 点击空白处关闭抽屉的透明拦截层（置于 TopAndHeroChromeCanvas 末位，天然盖住下方控件）
        _drawerBackdropGo = CreateUiObject("DrawerBackdrop", _topAndHeroRoot);
        StretchFill(_drawerBackdropGo);
        var bdImg = _drawerBackdropGo.AddComponent<Image>();
        bdImg.color = new Color(0f, 0f, 0f, 0.35f);
        var bdBtn = _drawerBackdropGo.AddComponent<Button>();
        bdBtn.transition = Selectable.Transition.None;
        bdBtn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            CloseDrawers();
        });
        _drawerBackdropGo.SetActive(false);

        // 抽屉 A：一键套用大版本
        _presetDrawerGo = CreateUiObject("PresetDrawer", _topAndHeroRoot);
        var prRt = _presetDrawerGo.GetComponent<RectTransform>();
        prRt.anchorMin = new Vector2(1f, 1f);
        prRt.anchorMax = new Vector2(1f, 1f);
        prRt.pivot = new Vector2(1f, 1f);
        prRt.anchoredPosition = new Vector2(-116f, -82f);
        prRt.sizeDelta = new Vector2(380f, 520f);
        StyleDrawerFrame(_presetDrawerGo);

        var pVlg = _presetDrawerGo.AddComponent<VerticalLayoutGroup>();
        pVlg.padding = new RectOffset(14, 14, 12, 12);
        pVlg.spacing = 8f;
        pVlg.childAlignment = TextAnchor.UpperCenter;
        pVlg.childControlWidth = true;
        pVlg.childControlHeight = true;
        pVlg.childForceExpandWidth = true;
        pVlg.childForceExpandHeight = false;

        var pHdr = CreateUiObject("Header", _presetDrawerGo.transform);
        AddLayoutElement(pHdr, minH: 30f, prefH: 30f);
        var pHdrHlg = pHdr.AddComponent<HorizontalLayoutGroup>();
        pHdrHlg.childAlignment = TextAnchor.MiddleLeft;
        pHdrHlg.childControlWidth = true;
        pHdrHlg.childControlHeight = true;
        pHdrHlg.childForceExpandWidth = false;

        var pTitleGo = CreateUiObject("Title", pHdr.transform);
        AddLayoutElement(pTitleGo, flexW: 1f);
        var pTitleTxt = CreateText("Txt", pTitleGo.transform, "一键套用历史大版本", 16f, FontStyles.Bold, ColGoldBright, TextAlignmentOptions.MidlineLeft);
        StretchFill(pTitleTxt.gameObject);

        CreateCompactPillButton("RestoreAllPresetBtn", pHdr.transform, "恢复全部当前版", 118f, out _, out _, out _, () =>
        {
            PlayNativeClickSfx();
            _store.ClearAllSelections();
            CloseDrawers();
        });

        _presetListContent = CreateDrawerScrollList(_presetDrawerGo.transform);
        _presetDrawerGo.SetActive(false);

        // 抽屉 B：已启用历史卡清单
        _enabledDrawerGo = CreateUiObject("EnabledListDrawer", _topAndHeroRoot);
        var enRt = _enabledDrawerGo.GetComponent<RectTransform>();
        enRt.anchorMin = new Vector2(0f, 1f);
        enRt.anchorMax = new Vector2(0f, 1f);
        enRt.pivot = new Vector2(0f, 1f);
        enRt.anchoredPosition = new Vector2(148f, -82f);
        enRt.sizeDelta = new Vector2(410f, 520f);
        StyleDrawerFrame(_enabledDrawerGo);

        var eVlg = _enabledDrawerGo.AddComponent<VerticalLayoutGroup>();
        eVlg.padding = new RectOffset(14, 14, 12, 12);
        eVlg.spacing = 8f;
        eVlg.childAlignment = TextAnchor.UpperCenter;
        eVlg.childControlWidth = true;
        eVlg.childControlHeight = true;
        eVlg.childForceExpandWidth = true;
        eVlg.childForceExpandHeight = false;

        var eHdr = CreateUiObject("Header", _enabledDrawerGo.transform);
        AddLayoutElement(eHdr, minH: 30f, prefH: 30f);
        var eHdrHlg = eHdr.AddComponent<HorizontalLayoutGroup>();
        eHdrHlg.childAlignment = TextAnchor.MiddleLeft;
        eHdrHlg.childControlWidth = true;
        eHdrHlg.childControlHeight = true;
        eHdrHlg.childForceExpandWidth = false;

        var eTitleGo = CreateUiObject("Title", eHdr.transform);
        AddLayoutElement(eTitleGo, flexW: 1f);
        _enabledDrawerHeaderText = CreateText("Txt", eTitleGo.transform, "已启用历史版本 (0)", 16f, FontStyles.Bold, ColEmeraldBright, TextAlignmentOptions.MidlineLeft);
        StretchFill(_enabledDrawerHeaderText.gameObject);

        CreateCompactPillButton("ClearAllEnabledBtn", eHdr.transform, "全部恢复当前版", 118f, out _, out _, out _, () =>
        {
            PlayNativeClickSfx();
            _store.ClearAllSelections();
            RebuildEnabledDrawerItems();
        });

        _enabledListContent = CreateDrawerScrollList(_enabledDrawerGo.transform);
        _enabledDrawerGo.SetActive(false);
    }

    private void StyleDrawerFrame(GameObject drawerGo)
    {
        var bg = drawerGo.AddComponent<Image>();
        bg.sprite = _spriteRounded;
        bg.type = Image.Type.Sliced;
        bg.color = ColDrawerBg;

        var border = CreateUiObject("Border", drawerGo.transform);
        StretchFill(border);
        var bImg = border.AddComponent<Image>();
        bImg.sprite = _spriteBorder;
        bImg.type = Image.Type.Sliced;
        bImg.color = ColGoldBright;
        bImg.raycastTarget = false;
    }

    private RectTransform CreateDrawerScrollList(Transform drawerParent)
    {
        var scrollGo = CreateUiObject("Scroll", drawerParent);
        AddLayoutElement(scrollGo, minH: 180f, flexH: 1f);

        var vpGo = CreateUiObject("Viewport", scrollGo.transform);
        var vpRt = StretchFill(vpGo);
        vpGo.AddComponent<RectMask2D>();
        var vpImg = vpGo.AddComponent<Image>();
        vpImg.color = Color.clear;
        vpImg.raycastTarget = true;

        var contentGo = CreateUiObject("Content", vpGo.transform);
        var contentRt = contentGo.GetComponent<RectTransform>();
        contentRt.anchorMin = new Vector2(0f, 1f);
        contentRt.anchorMax = new Vector2(1f, 1f);
        contentRt.pivot = new Vector2(0.5f, 1f);
        contentRt.anchoredPosition = Vector2.zero;
        contentRt.sizeDelta = Vector2.zero;

        var vlg = contentGo.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = 6f;
        vlg.padding = new RectOffset(2, 2, 2, 4);
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = false;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var csf = contentGo.AddComponent<ContentSizeFitter>();
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var sr = scrollGo.AddComponent<ScrollRect>();
        sr.viewport = vpRt;
        sr.content = contentRt;
        sr.horizontal = false;
        sr.vertical = true;
        sr.movementType = ScrollRect.MovementType.Clamped;
        sr.scrollSensitivity = 36f;

        return contentRt;
    }

    // ── 核心交互与数据联动 ────────────────────────────────────────────────────

    private void OnSearchInputChanged(string raw)
    {
        if (_suppressSearchEvent) return;
        _pendingSearchText = raw ?? string.Empty;
        if (_searchClearBtnGo != null)
        {
            _searchClearBtnGo.SetActive(!string.IsNullOrEmpty(_pendingSearchText));
        }
        StopSearchDebounce();
        if (_coroutineHost != null && _coroutineHost.isActiveAndEnabled)
        {
            _searchDebounceCo = _coroutineHost.StartCoroutine(SearchDebounceRoutine());
        }
        else
        {
            _searchQuery = _pendingSearchText.Trim();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        }
    }

    private IEnumerator SearchDebounceRoutine()
    {
        yield return new WaitForSecondsRealtime(0.08f);
        _searchDebounceCo = null;
        _searchQuery = _pendingSearchText?.Trim() ?? string.Empty;
        ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
    }

    private void StopSearchDebounce()
    {
        if (_searchDebounceCo != null && _coroutineHost != null)
        {
            try { _coroutineHost.StopCoroutine(_searchDebounceCo); } catch { }
        }
        _searchDebounceCo = null;
    }

    private void SetSearchInputTextSilently(string value)
    {
        if (_searchInput == null) return;
        _suppressSearchEvent = true;
        try
        {
            _searchInput.text = value ?? string.Empty;
            if (_searchClearBtnGo != null)
            {
                _searchClearBtnGo.SetActive(!string.IsNullOrEmpty(value));
            }
        }
        finally
        {
            _suppressSearchEvent = false;
        }
    }

    private void ResetAllFilters()
    {
        _heroMask = 0u;
        _categoryFilter = -1;
        _sizeMask = 0;
        _onlyChanged = false;
        _onlyEnabled = false;
        _searchQuery = string.Empty;
        SetSearchInputTextSilently(string.Empty);
        SyncAllFilterVisuals();
        ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
    }

    private bool ApplyFilterAndRefreshGrid(bool preserveCurrentSelection)
    {
        var entries = _store.Entries;
        if (entries == null) entries = Array.Empty<CardSearchEntry>();

        if (_filteredIndices.Length < entries.Length)
        {
            _filteredIndices = new int[Mathf.Max(256, entries.Length)];
        }

        _filteredCount = _store.Filter(
            _searchQuery,
            _heroMask,
            _categoryFilter,
            _sizeMask,
            _onlyChanged,
            _onlyEnabled,
            _filteredIndices);

        if (_resultCountText != null)
        {
            _resultCountText.text = $"共 {_filteredCount} 张";
        }

        if (_emptyStateGo != null)
        {
            _emptyStateGo.SetActive(_filteredCount == 0);
        }

        // 若当前选中的卡不在新筛选集中，自动切到第一张（保留浏览连续性）
        bool keepExisting = preserveCurrentSelection && !string.IsNullOrEmpty(_selectedTemplateId) && IsTemplateInCurrentFiltered(_selectedTemplateId);
        if (!keepExisting && _filteredCount > 0)
        {
            int firstIdx = _filteredIndices[0];
            if (firstIdx >= 0 && firstIdx < entries.Length)
            {
                _selectedTemplateId = entries[firstIdx].TemplateId;
            }
        }

        _grid?.SetFilteredData(entries, _filteredIndices, _filteredCount, _store.IsEnabled, _selectedTemplateId);

        if (!keepExisting && _filteredCount > 0 && !string.IsNullOrEmpty(_selectedTemplateId))
        {
            LoadAndRenderCard(_selectedTemplateId, preserveRevision: false);
            return true;
        }
        return false;
    }

    private bool IsIndexInCurrentFiltered(int rawIdx)
    {
        for (int i = 0; i < _filteredCount; i++)
        {
            if (_filteredIndices[i] == rawIdx) return true;
        }
        return false;
    }

    private bool IsTemplateInCurrentFiltered(string templateId)
    {
        var entries = _store.Entries;
        if (entries == null) return false;
        for (int i = 0; i < _filteredCount; i++)
        {
            int idx = _filteredIndices[i];
            if (idx >= 0 && idx < entries.Length
                && string.Equals(entries[idx].TemplateId, templateId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void OnGridEntrySelected(int rawEntryIndex)
    {
        PlayNativeClickSfx();
        SelectEntryByRawIndex(rawEntryIndex);
    }

    private void SelectEntryByRawIndex(int rawEntryIndex)
    {
        var entries = _store.Entries;
        if (entries == null || rawEntryIndex < 0 || rawEntryIndex >= entries.Length) return;

        string tid = entries[rawEntryIndex].TemplateId;
        if (string.IsNullOrEmpty(tid)) return;

        _selectedTemplateId = tid;
        _grid?.RefreshVisualStates(_store.IsEnabled, _selectedTemplateId);
        LoadAndRenderCard(tid, preserveRevision: false);
    }

    private void LoadAndRenderCard(string templateId, bool preserveRevision)
    {
        var detail = _store.GetDetail(templateId);
        if (detail == null || detail.Revisions == null || detail.Revisions.Count == 0)
        {
            _currentDetail = null;
            if (_stageSubtitleText != null) _stageSubtitleText.text = "未能读取该卡的历史版本数据";
            return;
        }

        _currentDetail = detail;
        var revs = detail.Revisions;

        if (!preserveRevision || _selectedRevisionIndex < 0 || _selectedRevisionIndex >= revs.Count)
        {
            // 若玩家已启用某历史版本，默认定位至已启用版本；否则定位至最新版（若玩家正在“仅看有改动”，优先展示最新版方便直接向前对比）
            int targetIdx = revs.Count - 1;
            string enabledKey = _store.GetSelectedStateKey(templateId);
            if (!string.IsNullOrEmpty(enabledKey))
            {
                for (int i = 0; i < revs.Count; i++)
                {
                    if (string.Equals(revs[i].StateKey, enabledKey, StringComparison.OrdinalIgnoreCase))
                    {
                        targetIdx = i;
                        break;
                    }
                }
            }
            _selectedRevisionIndex = targetIdx;
        }

        // 重置品阶与附魔为当前版本合法默认值
        var rev = revs[_selectedRevisionIndex];
        _selectedTier = EnsureTierValidForRevision(_selectedTier, rev, resetToStarting: !preserveRevision);
        if (detail.CardType == 1)
        {
            _selectedEnchantment = null;
        }
        else if (_selectedEnchantment.HasValue && !RevisionHasEnchantment(rev, _selectedEnchantment.Value))
        {
            _selectedEnchantment = null;
        }

        RebuildTimelinePills();
        RefreshStageControlsAndRender();
    }

    private void SelectRevisionIndex(int index, bool playSound)
    {
        if (_currentDetail == null || _currentDetail.Revisions == null) return;
        int clamped = Mathf.Clamp(index, 0, _currentDetail.Revisions.Count - 1);
        if (playSound) PlayNativeClickSfx();

        _selectedRevisionIndex = clamped;
        var rev = _currentDetail.Revisions[_selectedRevisionIndex];
        _selectedTier = EnsureTierValidForRevision(_selectedTier, rev, resetToStarting: false);
        if (_selectedEnchantment.HasValue && !RevisionHasEnchantment(rev, _selectedEnchantment.Value))
        {
            _selectedEnchantment = null;
        }

        UpdateTimelinePillVisuals();
        RefreshStageControlsAndRender();
    }

    private void SelectTier(ETier tier, bool playSound)
    {
        var rev = GetCurrentRevision();
        if (rev == null) return;
        ETier minTier = HistoricalPreviewStage.ParseTier(rev.StartingTier);
        if (tier < minTier) return;

        if (playSound) PlayNativeClickSfx();
        _selectedTier = tier;
        UpdateTierVisuals();
        RenderCurrentStageSelection();
    }

    private void SelectEnchantment(EEnchantmentType? enchant, bool playSound)
    {
        if (_currentDetail == null || _currentDetail.CardType == 1) return;
        var rev = GetCurrentRevision();
        if (rev == null) return;
        if (enchant.HasValue && !RevisionHasEnchantment(rev, enchant.Value)) return;

        if (playSound) PlayNativeClickSfx();
        _selectedEnchantment = enchant;
        UpdateEnchantmentVisuals();
        RenderCurrentStageSelection();
    }

    private void RefreshStageControlsAndRender()
    {
        UpdateTimelinePillVisuals();
        UpdateStageSubtitle();
        UpdateTierVisuals();
        UpdateEnchantmentVisuals();
        RebuildCompactDiffChips();
        UpdatePrimaryActionButton();
        ApplyCompareModeVisuals();

        if (_isCompareMode)
        {
            RebuildCompareDiffPanels();
        }
        RenderCurrentStageSelection();
    }

    private void RenderCurrentStageSelection()
    {
        var rev = GetCurrentRevision();
        if (_stage == null || _currentDetail == null || rev == null) return;
        _stage.Render(_currentDetail, rev, _selectedTier, _currentDetail.CardType == 1 ? null : _selectedEnchantment, _isFoil);
    }

    private HistoricalRevisionDto GetCurrentRevision()
    {
        if (_currentDetail == null || _currentDetail.Revisions == null || _currentDetail.Revisions.Count == 0)
            return null;
        int idx = Mathf.Clamp(_selectedRevisionIndex, 0, _currentDetail.Revisions.Count - 1);
        return _currentDetail.Revisions[idx];
    }

    private static ETier EnsureTierValidForRevision(ETier current, HistoricalRevisionDto rev, bool resetToStarting)
    {
        ETier start = HistoricalPreviewStage.ParseTier(rev?.StartingTier);
        if (resetToStarting || current < start) return start;
        return current;
    }

    private static bool RevisionHasEnchantment(HistoricalRevisionDto rev, EEnchantmentType enchant)
    {
        if (rev == null || rev.Enchantments == null || rev.Enchantments.Count == 0) return false;
        return rev.Enchantments.ContainsKey(enchant.ToString());
    }

    // ── 右侧控件刷新：时间轴 / 副标题 / 品阶 / 附魔 / Diff / 底部操作 ─────────

    private void RebuildTimelinePills()
    {
        for (int i = 0; i < _timelineSlots.Count; i++)
        {
            if (_timelineSlots[i].RootGo != null)
            {
                UnityEngine.Object.Destroy(_timelineSlots[i].RootGo);
            }
        }
        _timelineSlots.Clear();

        if (_currentDetail == null || _currentDetail.Revisions == null || _timelineContent == null) return;
        var revs = _currentDetail.Revisions;

        for (int i = 0; i < revs.Count; i++)
        {
            var rev = revs[i];
            int capturedIdx = i;

            var go = CreateUiObject("Ver_" + i, _timelineContent);
            string tagText = FormatTimelineLabel(rev);
            float estW = 22f;
            for (int c = 0; c < tagText.Length; c++)
            {
                estW += tagText[c] > 127 ? 14f : 8.2f;
            }
            float pillW = Mathf.Clamp(estW, 64f, 156f);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(pillW, 30f);
            AddLayoutElement(go, minW: pillW, prefW: pillW, flexW: 0f);

            var bg = go.AddComponent<Image>();
            bg.sprite = _spritePill;
            bg.type = Image.Type.Sliced;
            bg.color = ColPillNormal;

            var borderGo = CreateUiObject("Border", go.transform);
            StretchFill(borderGo);
            var borderImg = borderGo.AddComponent<Image>();
            borderImg.sprite = _spriteBorder;
            borderImg.type = Image.Type.Sliced;
            borderImg.color = ColSubtleBorder;
            borderImg.raycastTarget = false;

            var lbl = CreateText("Label", go.transform, tagText, 13f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.Center);
            StretchFill(lbl.gameObject);
            lbl.raycastTarget = false;

            // 右上角翡翠小圆点（表示该历史版本已启用）
            var dotGo = CreateUiObject("EnabledDot", go.transform);
            var dotRt = dotGo.GetComponent<RectTransform>();
            dotRt.anchorMin = new Vector2(1f, 1f);
            dotRt.anchorMax = new Vector2(1f, 1f);
            dotRt.pivot = new Vector2(1f, 1f);
            dotRt.anchoredPosition = new Vector2(-4f, -4f);
            dotRt.sizeDelta = new Vector2(7f, 7f);
            var dotImg = dotGo.AddComponent<Image>();
            dotImg.sprite = _spriteCircle;
            dotImg.color = ColEmeraldBright;
            dotImg.raycastTarget = false;
            dotGo.SetActive(false);

            var btn = go.AddComponent<Button>();
            btn.targetGraphic = bg;
            btn.onClick.AddListener(() => SelectRevisionIndex(capturedIdx, playSound: true));

            _timelineSlots.Add(new TimelinePillSlot
            {
                StateKey = rev.StateKey ?? string.Empty,
                VersionTag = rev.VersionTag ?? string.Empty,
                RevisionIndex = i,
                RootGo = go,
                Button = btn,
                BgImage = bg,
                BorderImage = borderImg,
                LabelText = lbl,
                EnabledDotGo = dotGo,
            });
        }

        UpdateTimelinePillVisuals();
        if (_timelineScroll != null)
        {
            _timelineScroll.horizontalNormalizedPosition = revs.Count > 1 ? (float)_selectedRevisionIndex / (revs.Count - 1) : 0f;
        }
    }

    private static string FormatTimelineLabel(HistoricalRevisionDto rev)
    {
        if (rev == null) return "";
        string tag = string.IsNullOrWhiteSpace(rev.VersionTag) ? "历史" : rev.VersionTag.Trim();
        if (rev.IsCurrent)
        {
            return tag.Contains("当前") ? tag : (tag + " 当前");
        }
        if (rev.IsRework)
        {
            return tag.Contains("重做") ? tag : (tag + " 重做");
        }
        return tag;
    }

    private static string FormatVersionHeading(string prefix, string rawTag)
    {
        string tag = (rawTag ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(tag)) return prefix;
        if (tag.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) >= 0
            || (prefix.Contains("当前") && tag.Contains("当前")))
        {
            return tag;
        }
        return $"{prefix} {tag}";
    }

    private void UpdateTimelinePillVisuals()
    {
        string enabledKey = !string.IsNullOrEmpty(_selectedTemplateId)
            ? _store.GetSelectedStateKey(_selectedTemplateId)
            : string.Empty;

        for (int i = 0; i < _timelineSlots.Count; i++)
        {
            var slot = _timelineSlots[i];
            bool selected = i == _selectedRevisionIndex;
            bool isEnabled = !string.IsNullOrEmpty(enabledKey)
                && string.Equals(slot.StateKey, enabledKey, StringComparison.OrdinalIgnoreCase);

            if (slot.EnabledDotGo != null) slot.EnabledDotGo.SetActive(isEnabled);

            if (selected)
            {
                slot.BgImage.color = isEnabled ? ColPillEmerald : ColPillActive;
                slot.BorderImage.color = isEnabled ? ColEmeraldBright : ColGoldBright;
                slot.LabelText.color = isEnabled ? ColEmeraldBright : ColGoldBright;
            }
            else if (isEnabled)
            {
                slot.BgImage.color = new Color(0.06f, 0.20f, 0.14f, 0.92f);
                slot.BorderImage.color = ColEmeraldBright;
                slot.LabelText.color = ColEmeraldBright;
            }
            else
            {
                slot.BgImage.color = ColPillNormal;
                slot.BorderImage.color = ColSubtleBorder;
                slot.LabelText.color = ColTextMuted;
            }
        }

        int count = _timelineSlots.Count;
        if (_prevVersionBtn != null) _prevVersionBtn.interactable = count > 1 && _selectedRevisionIndex > 0;
        if (_nextVersionBtn != null) _nextVersionBtn.interactable = count > 1 && _selectedRevisionIndex < count - 1;
    }

    private void UpdateStageSubtitle()
    {
        if (_stageSubtitleText == null) return;
        var rev = GetCurrentRevision();
        if (_currentDetail == null || rev == null)
        {
            _stageSubtitleText.text = string.Empty;
            return;
        }

        string title = !string.IsNullOrWhiteSpace(rev.TitleZh) ? rev.TitleZh : (!string.IsNullOrWhiteSpace(rev.TitleEn) ? rev.TitleEn : _currentDetail.TitleZh);
        string typeZh = _currentDetail.CardType == 1 ? "技能" : "物品";
        string sizeZh = _currentDetail.CardType == 1 ? "" : " / " + HistoricalPreviewStage.GetSizeDisplayZh(rev.Size);
        string range = string.IsNullOrWhiteSpace(rev.VersionRange) ? rev.VersionTag : rev.VersionRange;
        bool rangeHasCurrent = !string.IsNullOrWhiteSpace(range) && range.Contains("当前");
        string reworkFlag = rev.IsRework ? " (重做)" : (rev.IsCurrent && !rangeHasCurrent ? " (当前)" : "");
        _stageSubtitleText.text = $"{title}  |  {typeZh}{sizeZh}  |  版本 {range}{reworkFlag}";
    }

    private void UpdateTierVisuals()
    {
        var rev = GetCurrentRevision();
        ETier minTier = HistoricalPreviewStage.ParseTier(rev?.StartingTier);

        for (int i = 0; i < _tierSlots.Count; i++)
        {
            var slot = _tierSlots[i];
            bool allowed = slot.Tier >= minTier;
            bool selected = slot.Tier == _selectedTier;
            Color tc = HistoricalPreviewStage.GetTierFrameColor(slot.Tier);

            slot.Button.interactable = allowed;
            if (!allowed)
            {
                slot.BgImage.color = new Color(0.05f, 0.065f, 0.10f, 0.50f);
                slot.BorderImage.color = new Color(0.25f, 0.30f, 0.40f, 0.22f);
                slot.GemDot.color = new Color(tc.r, tc.g, tc.b, 0.25f);
                slot.LabelText.color = ColTextDim;
            }
            else if (selected)
            {
                slot.BgImage.color = new Color(tc.r * 0.26f, tc.g * 0.24f, tc.b * 0.22f, 0.96f);
                slot.BorderImage.color = tc;
                slot.GemDot.color = tc;
                slot.LabelText.color = Color.white;
            }
            else
            {
                slot.BgImage.color = ColPillNormal;
                slot.BorderImage.color = new Color(tc.r, tc.g, tc.b, 0.40f);
                slot.GemDot.color = tc;
                slot.LabelText.color = ColTextPrimary;
            }
        }
    }

    private void UpdateEnchantmentVisuals()
    {
        bool isSkill = _currentDetail != null && _currentDetail.CardType == 1;
        if (_enchantGridRoot != null) _enchantGridRoot.gameObject.SetActive(!isSkill);
        if (_skillNoEnchantNoticeGo != null) _skillNoEnchantNoticeGo.SetActive(isSkill);
        if (isSkill) return;

        var rev = GetCurrentRevision();

        for (int i = 0; i < _enchantSlots.Count; i++)
        {
            var slot = _enchantSlots[i];
            bool present = !slot.Spec.Type.HasValue || RevisionHasEnchantment(rev, slot.Spec.Type.Value);
            slot.RootGo.SetActive(present);
            if (!present) continue;

            bool selected = slot.Spec.Type == _selectedEnchantment;
            Color ac = slot.Spec.AccentColor;

            // 100% 纯净原版附魔名称，严禁拼接任何来源灰字
            if (slot.Spec.Type.HasValue && rev?.Enchantments != null
                && rev.Enchantments.TryGetValue(slot.Spec.Key, out var dto)
                && dto != null && !string.IsNullOrWhiteSpace(dto.NameZh))
            {
                slot.LabelText.text = dto.NameZh;
            }
            else
            {
                slot.LabelText.text = slot.Spec.DisplayZh;
            }

            if (selected)
            {
                slot.BgImage.color = new Color(ac.r * 0.28f, ac.g * 0.26f, ac.b * 0.28f, 0.96f);
                slot.BorderImage.color = ac;
                slot.LabelText.color = Color.white;
            }
            else
            {
                slot.BgImage.color = ColPillNormal;
                slot.BorderImage.color = new Color(ac.r, ac.g, ac.b, 0.36f);
                slot.LabelText.color = ColTextPrimary;
            }
        }
    }

    private void RebuildCompactDiffChips()
    {
        if (_diffChipsRowRoot == null) return;
        ClearChildren(_diffChipsRowRoot);

        var rev = GetCurrentRevision();
        if (rev == null || rev.IsCurrent || rev.DiffSummary == null || rev.DiffSummary.Count == 0)
        {
            var msg = rev != null && rev.IsCurrent ? "当前查看的是最新版本" : "与当前版本关键属性一致";
            var txt = CreateText("NoDiff", _diffChipsRowRoot, msg, 13f, FontStyles.Normal, ColTextDim, TextAlignmentOptions.MidlineLeft);
            AddLayoutElement(txt.gameObject, prefW: 260f);
            return;
        }

        int shown = Mathf.Min(4, rev.DiffSummary.Count);
        for (int i = 0; i < shown; i++)
        {
            CreateDiffChip(_diffChipsRowRoot, rev.DiffSummary[i]);
        }
    }

    private void CreateDiffChip(Transform parent, HistoricalDiffItem item)
    {
        if (item == null) return;
        (Color bgCol, Color txtCol) = ResolveDiffItemColors(item.Kind);
        string text = string.IsNullOrWhiteSpace(item.Before) && string.IsNullOrWhiteSpace(item.After)
            ? item.Label
            : $"{item.Label} {item.Before}->{item.After}";

        // 按 CJK 全角与 ASCII 半角精确估算芯片所需宽度，杜绝截断半字与默认 100px 挤压
        float estW = 18f;
        for (int i = 0; i < text.Length; i++)
        {
            estW += text[i] > 127 ? 13.5f : 7.8f;
        }
        float w = Mathf.Clamp(estW, 70f, 224f);

        var chipGo = CreateUiObject("DiffChip", parent);
        chipGo.GetComponent<RectTransform>().sizeDelta = new Vector2(w, 26f);
        AddLayoutElement(chipGo, minW: w, prefW: w, flexW: 0f, minH: 26f, prefH: 26f);

        var bg = chipGo.AddComponent<Image>();
        bg.sprite = _spritePill;
        bg.type = Image.Type.Sliced;
        bg.color = bgCol;

        var txt = CreateText("Txt", chipGo.transform, text, 12.5f, FontStyles.Bold, txtCol, TextAlignmentOptions.Center);
        var txtRt = StretchFill(txt.gameObject);
        txtRt.offsetMin = new Vector2(6f, 0f);
        txtRt.offsetMax = new Vector2(-6f, 0f);
        txt.overflowMode = TextOverflowModes.Ellipsis;
        txt.textWrappingMode = TextWrappingModes.NoWrap;
    }

    private static (Color Bg, Color Text) ResolveDiffItemColors(string kind)
    {
        return (kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "buff" => (ColDiffAddedBg, ColDiffAddedText),
            "nerf" => (ColDiffRemovedBg, ColDiffRemovedText),
            "rework" => (ColDiffChangedBg, ColDiffChangedText),
            _ => (ColPillNormal, ColTextPrimary),
        };
    }

    private void ApplyCompareModeVisuals()
    {
        if (_previewModeRoot != null) _previewModeRoot.SetActive(!_isCompareMode);
        if (_compareModeRoot != null) _compareModeRoot.SetActive(_isCompareMode);

        if (_compareToggleText != null)
        {
            _compareToggleText.text = _isCompareMode ? "返回预览" : "对比差异";
        }
        if (_compareToggleBg != null)
        {
            _compareToggleBg.color = _isCompareMode ? ColPillActive : ColPillNormal;
        }
    }

    private void RebuildCompareDiffPanels()
    {
        if (_compareHistoryContent == null || _compareCurrentContent == null) return;
        ClearChildren(_compareHistoryContent);
        ClearChildren(_compareCurrentContent);
        if (_compareSummaryChipsRoot != null) ClearChildren(_compareSummaryChipsRoot);

        var rev = GetCurrentRevision();
        if (_currentDetail == null || rev == null) return;

        var latest = _currentDetail.Revisions[_currentDetail.Revisions.Count - 1];
        string title = !string.IsNullOrWhiteSpace(_currentDetail.TitleZh) ? _currentDetail.TitleZh : _currentDetail.TitleEn;
        string histHeading = FormatVersionHeading("历史版", rev.VersionTag);
        string currHeading = FormatVersionHeading("当前版", latest.VersionTag);

        if (_compareHeaderText != null)
        {
            _compareHeaderText.text = $"{title}  |  {histHeading}  VS  {currHeading}";
        }
        if (_compareHistoryTitleText != null)
        {
            _compareHistoryTitleText.text = histHeading;
        }
        if (_compareCurrentTitleText != null)
        {
            _compareCurrentTitleText.text = currHeading;
        }

        if (_compareSameNoticeGo != null)
        {
            _compareSameNoticeGo.SetActive(rev.IsCurrent);
        }

        if (_compareSummaryChipsRoot != null && rev.DiffSummary != null)
        {
            int count = Mathf.Min(4, rev.DiffSummary.Count);
            for (int i = 0; i < count; i++)
            {
                CreateDiffChip(_compareSummaryChipsRoot, rev.DiffSummary[i]);
            }
        }

        PopulateDiffLineList(_compareHistoryContent, rev.DiffHistoryLines, fallbackRev: rev);
        PopulateDiffLineList(_compareCurrentContent, rev.DiffCurrentLines, fallbackRev: latest);

        if (_compareHistoryScroll != null) _compareHistoryScroll.verticalNormalizedPosition = 1f;
        if (_compareCurrentScroll != null) _compareCurrentScroll.verticalNormalizedPosition = 1f;
    }

    private void PopulateDiffLineList(RectTransform container, List<HistoricalDiffLine> lines, HistoricalRevisionDto fallbackRev)
    {
        if (lines != null && lines.Count > 0)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line == null || string.IsNullOrWhiteSpace(line.Text)) continue;
                CreateDiffLineRow(container, line.Text, line.Kind);
            }
            return;
        }

        // 若该版本未生成差异行（例如当前版本本身），回退渲染当前品阶词条供对照阅读
        if (fallbackRev != null && fallbackRev.Tiers != null && fallbackRev.Tiers.Count > 0)
        {
            HistoricalTierDto tierDto = null;
            if (!fallbackRev.Tiers.TryGetValue(_selectedTier.ToString(), out tierDto))
            {
                foreach (var kv in fallbackRev.Tiers)
                {
                    tierDto = kv.Value;
                    break;
                }
            }
            if (tierDto != null)
            {
                for (int i = 0; i < tierDto.ActiveTooltipsZh.Count; i++)
                    CreateDiffLineRow(container, tierDto.ActiveTooltipsZh[i], "same");
                for (int i = 0; i < tierDto.PassiveTooltipsZh.Count; i++)
                    CreateDiffLineRow(container, tierDto.PassiveTooltipsZh[i], "same");
            }
        }
    }

    private void CreateDiffLineRow(Transform parent, string text, string kind)
    {
        string k = (kind ?? "same").Trim().ToLowerInvariant();
        (Color bgCol, Color txtCol, string prefix) = k switch
        {
            "added" => (ColDiffAddedBg, ColDiffAddedText, "+ "),
            "removed" => (ColDiffRemovedBg, ColDiffRemovedText, "- "),
            "changed" => (ColDiffChangedBg, ColDiffChangedText, "~ "),
            _ => (ColDiffSameBg, ColTextPrimary, ""),
        };

        var rowGo = CreateUiObject("DiffLine", parent);
        var bg = rowGo.AddComponent<Image>();
        bg.sprite = _spriteRounded;
        bg.type = Image.Type.Sliced;
        bg.color = bgCol;

        var vlg = rowGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(8, 8, 5, 5);
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;

        var txt = CreateText("Txt", rowGo.transform, prefix + text, 13.5f, FontStyles.Normal, txtCol, TextAlignmentOptions.TopLeft);
        txt.textWrappingMode = TextWrappingModes.Normal;
    }

    private void UpdatePrimaryActionButton()
    {
        var rev = GetCurrentRevision();
        if (_primaryActionBtn == null || _currentDetail == null || rev == null) return;

        string tid = _currentDetail.TemplateId;
        string enabledKey = _store.GetSelectedStateKey(tid);
        bool cardHasOverride = !string.IsNullOrEmpty(enabledKey);
        bool isViewingEnabled = cardHasOverride && string.Equals(enabledKey, rev.StateKey, StringComparison.OrdinalIgnoreCase);

        if (rev.IsCurrent)
        {
            if (cardHasOverride)
            {
                _primaryActionBtn.interactable = true;
                _primaryActionBg.color = ColAmberBg;
                _primaryActionBorder.color = ColAmberText;
                _primaryActionText.color = ColAmberText;
                _primaryActionText.text = "恢复为当前版";
                if (_applyStatusMainText != null) _applyStatusMainText.text = "该卡已启用其他历史版本";
            }
            else
            {
                _primaryActionBtn.interactable = false;
                _primaryActionBg.color = new Color(0.08f, 0.11f, 0.18f, 0.80f);
                _primaryActionBorder.color = ColSubtleBorder;
                _primaryActionText.color = ColTextDim;
                _primaryActionText.text = "当前版生效中";
                if (_applyStatusMainText != null) _applyStatusMainText.text = "当前使用最新版本";
            }
        }
        else if (isViewingEnabled)
        {
            _primaryActionBtn.interactable = true;
            _primaryActionBg.color = ColPillEmerald;
            _primaryActionBorder.color = ColEmeraldBright;
            _primaryActionText.color = ColEmeraldBright;
            _primaryActionText.text = $"已启用 {rev.VersionTag} · 恢复当前版";
            if (_applyStatusMainText != null) _applyStatusMainText.text = $"已启用历史版本 {rev.VersionTag}";
        }
        else
        {
            _primaryActionBtn.interactable = true;
            _primaryActionBg.color = ColPillActive;
            _primaryActionBorder.color = ColGoldBright;
            _primaryActionText.color = ColGoldBright;
            _primaryActionText.text = $"启用此版本 ({rev.VersionTag})";
            if (_applyStatusMainText != null)
            {
                _applyStatusMainText.text = cardHasOverride ? "该卡已启用另一历史版，点击可替换" : "预览中 · 点击右侧按钮即可启用";
            }
        }

        RefreshApplyHintText();
    }

    private void RefreshApplyHintText()
    {
        if (_applyStatusSubText == null) return;
        string hint = null;
        try { hint = _resolveApplyHintText?.Invoke(); } catch { }
        _applyStatusSubText.text = string.IsNullOrWhiteSpace(hint) ? "配置自动保存，下局开战生效" : hint;
    }

    private void OnPrimaryActionClicked()
    {
        var rev = GetCurrentRevision();
        if (_currentDetail == null || rev == null) return;
        PlayNativeClickSfx();

        string tid = _currentDetail.TemplateId;
        string enabledKey = _store.GetSelectedStateKey(tid);

        if (rev.IsCurrent || string.Equals(enabledKey, rev.StateKey, StringComparison.OrdinalIgnoreCase))
        {
            _store.ClearSelection(tid);
        }
        else
        {
            _store.SetSelection(tid, rev.StateKey);
        }
    }

    private void HandleSelectionsChanged()
    {
        if (_disposed || _rootGo == null) return;
        RefreshEnabledSummaryUi();
        UpdateTimelinePillVisuals();
        UpdatePrimaryActionButton();

        if (_onlyEnabled)
        {
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: true);
        }
        else
        {
            _grid?.RefreshVisualStates(_store.IsEnabled, _selectedTemplateId);
        }

        if (_enabledDrawerGo != null && _enabledDrawerGo.activeSelf)
        {
            RebuildEnabledDrawerItems();
        }
    }

    private void RefreshEnabledSummaryUi()
    {
        int n = _store.EnabledCount;
        if (_enabledDrawerBtnText != null)
        {
            _enabledDrawerBtnText.text = $"已启用 {n} 张";
        }
        if (_enabledDrawerBtnBg != null)
        {
            _enabledDrawerBtnBg.color = n > 0 ? ColPillEmerald : ColPillNormal;
        }
    }

    // ── 抽屉内容生成：大版本预设 & 已启用清单 ─────────────────────────────────

    private void ToggleDrawer(bool isPreset)
    {
        PlayNativeClickSfx();
        bool alreadyOpen = isPreset
            ? (_presetDrawerGo != null && _presetDrawerGo.activeSelf)
            : (_enabledDrawerGo != null && _enabledDrawerGo.activeSelf);

        CloseDrawers();
        if (alreadyOpen) return;

        if (_drawerBackdropGo != null) _drawerBackdropGo.SetActive(true);
        if (isPreset)
        {
            RebuildPresetDrawerItems();
            if (_presetDrawerGo != null) _presetDrawerGo.SetActive(true);
        }
        else
        {
            RebuildEnabledDrawerItems();
            if (_enabledDrawerGo != null) _enabledDrawerGo.SetActive(true);
        }
        UpdateDrawerButtonHighlights();
    }

    private void UpdateDrawerButtonHighlights()
    {
        if (_presetDrawerBtnBg != null)
        {
            bool open = _presetDrawerGo != null && _presetDrawerGo.activeSelf;
            _presetDrawerBtnBg.color = open ? ColPillActive : ColPillNormal;
        }
        RefreshEnabledSummaryUi();
    }

    private void RebuildPresetDrawerItems()
    {
        if (_presetListContent == null) return;
        ClearChildren(_presetListContent);

        var presets = _store.GetVersionPresets();
        if (presets == null || presets.Count == 0)
        {
            var empty = CreateText("Empty", _presetListContent, "暂无可用大版本预设", 14f, FontStyles.Normal, ColTextDim, TextAlignmentOptions.Center);
            AddLayoutElement(empty.gameObject, prefH: 40f);
            return;
        }

        string scopeHint = _heroMask == 0u ? "全部英雄" : GetCurrentHeroDisplayName();
        var scopeNotice = CreateText("ScopeNotice", _presetListContent,
            $"将按当前筛选范围（{scopeHint}）批量切换对应历史版本", 12.5f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(scopeNotice.gameObject, prefH: 22f);

        for (int i = 0; i < presets.Count; i++)
        {
            var preset = presets[i];
            if (preset == null) continue;
            string capturedTag = preset.VersionTag;

            var rowGo = CreateUiObject("Preset_" + i, _presetListContent);
            AddLayoutElement(rowGo, prefH: 50f);

            var bg = rowGo.AddComponent<Image>();
            bg.sprite = _spriteRounded;
            bg.type = Image.Type.Sliced;
            bg.color = ColPillNormal;

            var btn = rowGo.AddComponent<Button>();
            btn.targetGraphic = bg;
            btn.onClick.AddListener(() =>
            {
                PlayNativeClickSfx();
                _store.ApplyPreset(capturedTag, _heroMask);
                CloseDrawers();
            });

            var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(12, 12, 6, 6);
            hlg.spacing = 8f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;

            var leftGo = CreateUiObject("Info", rowGo.transform);
            AddLayoutElement(leftGo, flexW: 1f);
            var vlg = leftGo.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 2f;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;

            string label = string.IsNullOrWhiteSpace(preset.Label) ? preset.VersionTag : preset.Label;
            var t1 = CreateText("T1", leftGo.transform, label, 14.5f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.MidlineLeft);
            t1.raycastTarget = false;
            string sub = string.IsNullOrWhiteSpace(preset.Date)
                ? $"含 {preset.ChangedCardCount} 张历史差异卡"
                : $"{preset.Date}  ·  含 {preset.ChangedCardCount} 张差异卡";
            var t2 = CreateText("T2", leftGo.transform, sub, 12f, FontStyles.Normal, ColTextMuted, TextAlignmentOptions.MidlineLeft);
            t2.raycastTarget = false;

            var applyTxt = CreateText("Apply", rowGo.transform, "套用", 13.5f, FontStyles.Bold, ColGoldBright, TextAlignmentOptions.MidlineRight);
            AddLayoutElement(applyTxt.gameObject, prefW: 44f);
            applyTxt.raycastTarget = false;
        }
    }

    private void RebuildEnabledDrawerItems()
    {
        if (_enabledListContent == null) return;
        ClearChildren(_enabledListContent);

        var active = _store.ActiveSelections;
        int total = active?.Count ?? 0;
        if (_enabledDrawerHeaderText != null)
        {
            _enabledDrawerHeaderText.text = $"已启用历史版本 ({total})";
        }

        if (total == 0)
        {
            var empty = CreateText("Empty", _enabledListContent, "尚未启用任何历史版本卡牌\n在右侧挑选历史版本后点击「启用此版本」即可添加", 13.5f, FontStyles.Normal, ColTextDim, TextAlignmentOptions.Center);
            AddLayoutElement(empty.gameObject, prefH: 64f);
            return;
        }

        var entries = _store.Entries;
        var entryLookup = new Dictionary<string, CardSearchEntry>(entries.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            if (!string.IsNullOrEmpty(entries[i].TemplateId))
                entryLookup[entries[i].TemplateId] = entries[i];
        }

        foreach (var kv in active)
        {
            string tid = kv.Key;
            string stateKey = kv.Value;
            string cardName = entryLookup.TryGetValue(tid, out var ce)
                ? (!string.IsNullOrWhiteSpace(ce.TitleZh) ? ce.TitleZh : ce.TitleEn)
                : tid;

            var rowGo = CreateUiObject("Enabled_" + tid, _enabledListContent);
            AddLayoutElement(rowGo, prefH: 44f);

            var bg = rowGo.AddComponent<Image>();
            bg.sprite = _spriteRounded;
            bg.type = Image.Type.Sliced;
            bg.color = ColPillNormal;

            var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(10, 8, 5, 5);
            hlg.spacing = 8f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;

            var jumpBtnGo = CreateUiObject("JumpBtn", rowGo.transform);
            AddLayoutElement(jumpBtnGo, flexW: 1f);
            var jumpBg = jumpBtnGo.AddComponent<Image>();
            jumpBg.color = Color.clear;
            var jumpBtn = jumpBtnGo.AddComponent<Button>();
            jumpBtn.transition = Selectable.Transition.None;
            jumpBtn.onClick.AddListener(() =>
            {
                PlayNativeClickSfx();
                CloseDrawers();
                SelectCardByTemplateIdOrQuery(tid);
            });

            var nameTxt = CreateText("Name", jumpBtnGo.transform, cardName, 14f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.MidlineLeft);
            StretchFill(nameTxt.gameObject);
            nameTxt.overflowMode = TextOverflowModes.Ellipsis;
            nameTxt.textWrappingMode = TextWrappingModes.NoWrap;

            CreateCompactPillButton("RemoveBtn", rowGo.transform, "恢复", 58f, out _, out _, out _, () =>
            {
                PlayNativeClickSfx();
                _store.ClearSelection(tid);
            });
        }
    }

    private string GetCurrentHeroDisplayName()
    {
        for (int i = 0; i < HeroSpecs.Length; i++)
        {
            if (HeroSpecs[i].MaskBit == _heroMask) return HeroSpecs[i].DisplayZh;
        }
        return "所选英雄";
    }

    // ── 筛选按钮视觉同步 ──────────────────────────────────────────────────────

    private void SyncAllFilterVisuals()
    {
        SyncTopFilterVisuals();
        SyncHeroRailVisuals();
    }

    private void SyncTopFilterVisuals()
    {
        int[] catVals = { -1, 0, 1 };
        for (int i = 0; i < _categorySlots.Count && i < catVals.Length; i++)
        {
            UpdatePillActive(_categorySlots[i], _categoryFilter == catVals[i], ColGoldBright);
        }

        byte[] sizeBits = { 1, 2, 4 };
        for (int i = 0; i < _sizeSlots.Count && i < sizeBits.Length; i++)
        {
            UpdatePillActive(_sizeSlots[i], (_sizeMask & sizeBits[i]) != 0, ColGoldBright);
        }

        if (_onlyChangedSlot != null)
        {
            UpdatePillActive(_onlyChangedSlot, _onlyChanged, ColGoldBright);
        }
    }

    private void SyncHeroRailVisuals()
    {
        for (int i = 0; i < _heroSlots.Count; i++)
        {
            var slot = _heroSlots[i];
            bool selected = slot.Spec.MaskBit == _heroMask;
            Color accent = slot.Spec.HeroEnum.HasValue && s_heroColorCache.TryGetValue(slot.Spec.HeroEnum.Value, out var hc)
                ? hc
                : slot.Spec.AccentColor;

            slot.BgImage.color = selected ? ColPillActive : ColPillNormal;
            slot.RingImage.color = selected ? accent : new Color(accent.r, accent.g, accent.b, 0.38f);
            slot.LabelText.color = selected ? ColGoldBright : ColTextMuted;
            slot.LabelText.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
        }

        if (_onlyEnabledSlot != null)
        {
            UpdatePillActive(_onlyEnabledSlot, _onlyEnabled, ColEmeraldBright, activeBgOverride: ColPillEmerald);
        }
    }

    private static void UpdatePillActive(PillButtonSlot slot, bool active, Color accent, Color? activeBgOverride = null)
    {
        if (slot == null) return;
        slot.BgImage.color = active ? (activeBgOverride ?? ColPillActive) : ColPillNormal;
        slot.BorderImage.color = active ? accent : ColSubtleBorder;
        slot.LabelText.color = active ? accent : ColTextMuted;
    }

    // ── 原生英雄头像三轨填充（TooltipHeroIcon 0ms 瞬填 + HeroManager 高清肖像 + HeroSO 补载）──

    private int CountLoadedHeroPortraits()
    {
        int n = 0;
        for (int i = 0; i < _heroSlots.Count; i++)
        {
            if (_heroSlots[i].SpriteLoaded) n++;
        }
        return n;
    }

    private void ApplyHarvestedHeroIcons(Dictionary<EHero, Sprite> harvested)
    {
        if (_disposed || harvested == null || harvested.Count == 0) return;
        foreach (var kv in harvested)
        {
            if (kv.Value != null && !s_heroSpriteCache.ContainsKey(kv.Key))
            {
                s_heroSpriteCache[kv.Key] = kv.Value;
            }
        }
        for (int i = 0; i < _heroSlots.Count; i++)
        {
            var slot = _heroSlots[i];
            if (!slot.Spec.HeroEnum.HasValue || slot.SpriteLoaded) continue;
            if (s_heroSpriteCache.TryGetValue(slot.Spec.HeroEnum.Value, out var sp) && sp != null)
            {
                ApplyHeroPortraitToSlot(slot, sp);
            }
        }
    }

    private void HarvestSceneTooltipHeroIconsImmediate()
    {
        try
        {
            Type hicType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.TooltipHeroIconController", "TooltipHeroIconController");
            if (hicType == null) return;
            var comps = UnityEngine.Object.FindObjectsByType(hicType, FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (comps == null || comps.Length == 0) return;
            var iconsFi = AccessTools.Field(hicType, "heroIcons");
            if (iconsFi == null) return;

            var collected = new Dictionary<EHero, Sprite>();
            FieldInfo nameFi = null;
            FieldInfo spriteFi = null;
            for (int c = 0; c < comps.Length; c++)
            {
                if (comps[c] == null) continue;
                if (iconsFi.GetValue(comps[c]) is not Array arr || arr.Length == 0) continue;
                for (int i = 0; i < arr.Length; i++)
                {
                    object elem = arr.GetValue(i);
                    if (elem == null) continue;
                    nameFi ??= elem.GetType().GetField("heroName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    spriteFi ??= elem.GetType().GetField("heroIcon", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (nameFi?.GetValue(elem) is EHero h && spriteFi?.GetValue(elem) is Sprite sp && sp != null)
                    {
                        collected[h] = sp;
                    }
                }
                if (collected.Count >= 6) break;
            }
            if (collected.Count > 0) ApplyHarvestedHeroIcons(collected);
        }
        catch { }
    }

    private void KickstartHeroPortraitsIfNeeded()
    {
        HarvestSceneTooltipHeroIconsImmediate();
        if (_heroPortraitsKickstarted) return;
        _heroPortraitsKickstarted = true;
        _ = LoadHeroPortraitsAsync();
    }

    private async Task LoadHeroPortraitsAsync()
    {
        try
        {
            Type heroMgrType = GameInspector.FindTypeSafe("TheBazaar.HeroManager", "HeroManager");
            object heroMgr = ResolveServiceInstance(heroMgrType);
            if (heroMgr == null && heroMgrType != null)
            {
                heroMgr = UnityEngine.Object.FindFirstObjectByType(heroMgrType, FindObjectsInactive.Include);
            }

            MethodInfo getSmallImgMethod = heroMgrType?.GetMethod("GetHeroSmallImage", new[] { typeof(EHero) });
            MethodInfo getHeroColorMethod = heroMgrType?.GetMethod("GetHeroColor", new[] { typeof(EHero) });
            FieldInfo smallDictField = heroMgrType != null ? AccessTools.Field(heroMgrType, "_smallHeroSprites") : null;
            FieldInfo heroDataArrField = heroMgrType != null ? AccessTools.Field(heroMgrType, "_heroDataObjects") : null;

            // 1. 先直接读 HeroManager 内部已缓存的 _smallHeroSprites 字典（0ms 命中）
            if (heroMgr != null && smallDictField?.GetValue(heroMgr) is Dictionary<EHero, Sprite> cachedDict)
            {
                foreach (var kv in cachedDict)
                {
                    if (kv.Value != null) s_heroSpriteCache[kv.Key] = kv.Value;
                }
            }

            // 2. 逐英雄调用 GetHeroSmallImage(EHero) 拉取高清原版圆形肖像（优先覆盖图标徽章）
            for (int i = 0; i < _heroSlots.Count; i++)
            {
                if (_disposed) return;
                var slot = _heroSlots[i];
                if (!slot.Spec.HeroEnum.HasValue) continue;

                EHero hero = slot.Spec.HeroEnum.Value;

                if (getHeroColorMethod != null && heroMgr != null && !s_heroColorCache.ContainsKey(hero))
                {
                    try
                    {
                        if (getHeroColorMethod.Invoke(heroMgr, new object[] { hero }) is Color c && c.a > 0.1f)
                        {
                            s_heroColorCache[hero] = c;
                        }
                    }
                    catch { }
                }

                if (s_heroSpriteCache.TryGetValue(hero, out var cachedSprite) && cachedSprite != null && !slot.SpriteLoaded)
                {
                    ApplyHeroPortraitToSlot(slot, cachedSprite);
                }

                if (getSmallImgMethod != null && heroMgr != null)
                {
                    try
                    {
                        if (getSmallImgMethod.Invoke(heroMgr, new object[] { hero }) is Task<Sprite> task)
                        {
                            Sprite sprite = await task;
                            if (_disposed) return;
                            if (sprite != null)
                            {
                                s_heroSpriteCache[hero] = sprite;
                                ApplyHeroPortraitToSlot(slot, sprite);
                                continue;
                            }
                        }
                    }
                    catch { }
                }
            }

            // 3. 若仍有未命中槽位，从 _heroDataObjects 中读取 HeroSO.PortraitThumbnail 直接 Addressables 加载兜底
            if (heroMgr != null && heroDataArrField?.GetValue(heroMgr) is Array heroSos && heroSos.Length > 0)
            {
                PropertyInfo heroEnumProp = null;
                PropertyInfo thumbProp = null;
                for (int hIdx = 0; hIdx < heroSos.Length; hIdx++)
                {
                    if (_disposed) return;
                    object so = heroSos.GetValue(hIdx);
                    if (so == null) continue;
                    heroEnumProp ??= AccessTools.Property(so.GetType(), "Hero");
                    thumbProp ??= AccessTools.Property(so.GetType(), "PortraitThumbnail");
                    if (heroEnumProp?.GetValue(so) is not EHero h) continue;
                    if (s_heroSpriteCache.ContainsKey(h)) continue;
                    if (thumbProp?.GetValue(so) is AssetReferenceSprite ars && ars.RuntimeKeyIsValid())
                    {
                        try
                        {
                            var op = Addressables.LoadAssetAsync<Sprite>(ars);
                            Sprite sp = await op.Task;
                            if (_disposed) return;
                            if (sp != null)
                            {
                                s_heroSpriteCache[h] = sp;
                                for (int s = 0; s < _heroSlots.Count; s++)
                                {
                                    if (_heroSlots[s].Spec.HeroEnum == h) ApplyHeroPortraitToSlot(_heroSlots[s], sp);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            if (!_disposed)
            {
                SyncHeroRailVisuals();
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendiumView.LoadHeroPortraits", ex);
        }
    }

    private static void ApplyHeroPortraitToSlot(HeroRailButtonSlot slot, Sprite sprite)
    {
        if (slot == null || sprite == null || slot.PortraitImage == null) return;
        slot.PortraitImage.sprite = sprite;
        slot.PortraitImage.enabled = true;
        if (slot.GlyphText != null) slot.GlyphText.gameObject.SetActive(false);
        slot.SpriteLoaded = true;
    }

    // ── 原生音效与开窗动画 ────────────────────────────────────────────────────

    private void PlayOpenAnimation()
    {
        KillOpenTweens();
        if (_rootCanvasGroup != null)
        {
            _rootCanvasGroup.alpha = 0f;
            _openFadeTween = _rootCanvasGroup.DOFade(1f, 0.16f).SetEase(Ease.OutQuad).SetUpdate(true);
        }
        if (_mainFrameRect != null)
        {
            _mainFrameRect.localScale = new Vector3(0.975f, 0.975f, 1f);
            _openScaleTween = _mainFrameRect.DOScale(Vector3.one, 0.18f).SetEase(Ease.OutCubic).SetUpdate(true);
        }
    }

    private void KillOpenTweens()
    {
        try { _openFadeTween?.Kill(); } catch { }
        try { _openScaleTween?.Kill(); } catch { }
        _openFadeTween = null;
        _openScaleTween = null;
    }

    internal static void PlayNativeClickSfx()
    {
        try
        {
            if (!_audioChecked)
            {
                _audioChecked = true;
                var emitterType = GameInspector.FindTypeSafe("SoundUIEmitter");
                if (emitterType != null)
                {
                    var evField = AccessTools.Field(emitterType, "UIClickEvent");
                    var emitters = UnityEngine.Object.FindObjectsByType(emitterType, FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (evField != null && emitters != null)
                    {
                        for (int i = 0; i < emitters.Length; i++)
                        {
                            if (emitters[i] == null) continue;
                            if (evField.GetValue(emitters[i]) is EventReference ev && !ev.IsNull)
                            {
                                _cachedClickSfx = ev;
                                _hasCachedClickSfx = true;
                                break;
                            }
                        }
                    }
                }
                _soundMgrType = GameInspector.FindTypeSafe("SoundManager");
                _soundMgrSfxPlayerProp = _soundMgrType != null ? AccessTools.Property(_soundMgrType, "SFXPlayer") : null;
            }

            if (!_hasCachedClickSfx || _soundMgrType == null || _soundMgrSfxPlayerProp == null) return;
            object soundMgr = ResolveServiceInstance(_soundMgrType);
            if (soundMgr == null) return;
            object sfxPlayer = _soundMgrSfxPlayerProp.GetValue(soundMgr);
            if (sfxPlayer == null) return;

            _sfxPlayOneShotMethod ??= sfxPlayer.GetType().GetMethod("PlayOneShotSfx", new[] { typeof(EventReference), typeof(Vector3) });
            _sfxPlayOneShotMethod?.Invoke(sfxPlayer, new object[] { _cachedClickSfx, Vector3.zero });
        }
        catch { }
    }

    private static object ResolveServiceInstance(Type serviceType)
    {
        if (serviceType == null) return null;
        try
        {
            if (_servicesGetMethod == null)
            {
                var servicesType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services")
                    ?? GameInspector.FindTypeSafe("Services");
                if (servicesType != null)
                {
                    var methods = servicesType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        if (methods[i].Name == "Get" && methods[i].IsGenericMethodDefinition && methods[i].GetParameters().Length == 0)
                        {
                            _servicesGetMethod = methods[i];
                            break;
                        }
                    }
                }
            }
            return _servicesGetMethod?.MakeGenericMethod(serviceType).Invoke(null, null);
        }
        catch
        {
            return null;
        }
    }

    // ── 通用控件构建器与程序化 9-slice 精灵（零泥黄、零 CreateCard）─────────────

    private TMP_FontAsset ResolveBestUiFont()
    {
        return CustomGameplayUI.Instance?.GetActiveUiFont() ?? TMP_Settings.defaultFontAsset;
    }

    private void RefreshFontIfUpgraded()
    {
        TMP_FontAsset latest = ResolveBestUiFont();
        if (latest == null || latest == _font || _rootGo == null) return;
        _font = latest;
        var texts = _rootGo.GetComponentsInChildren<TextMeshProUGUI>(includeInactive: true);
        for (int i = 0; i < texts.Length; i++)
        {
            if (texts[i] != null) texts[i].font = _font;
        }
    }

    private PillButtonSlot CreatePillSlot(string name, Transform parent, string key, string label, float width, Action onClick)
    {
        var btn = CreateCompactPillButton(name, parent, label, width, out var bg, out var border, out var txt, onClick);
        return new PillButtonSlot
        {
            Key = key,
            Button = btn,
            BgImage = bg,
            BorderImage = border,
            LabelText = txt,
        };
    }

    private Button CreateCompactPillButton(
        string name,
        Transform parent,
        string label,
        float width,
        out Image bgImg,
        out Image borderImg,
        out TextMeshProUGUI labelTxt,
        Action onClick)
    {
        var go = CreateUiObject(name, parent);
        if (width > 0f)
        {
            AddLayoutElement(go, minW: width, prefW: width);
        }

        bgImg = go.AddComponent<Image>();
        bgImg.sprite = _spritePill;
        bgImg.type = Image.Type.Sliced;
        bgImg.color = ColPillNormal;

        var bGo = CreateUiObject("Border", go.transform);
        StretchFill(bGo);
        borderImg = bGo.AddComponent<Image>();
        borderImg.sprite = _spriteBorder;
        borderImg.type = Image.Type.Sliced;
        borderImg.color = ColSubtleBorder;
        borderImg.raycastTarget = false;

        labelTxt = CreateText("Label", go.transform, label, 13.5f, FontStyles.Bold, ColTextPrimary, TextAlignmentOptions.Center);
        StretchFill(labelTxt.gameObject);
        labelTxt.textWrappingMode = TextWrappingModes.NoWrap;
        labelTxt.overflowMode = TextOverflowModes.Ellipsis;
        labelTxt.raycastTarget = false;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bgImg;
        if (onClick != null) btn.onClick.AddListener(() => onClick());
        return btn;
    }

    private void CreateVerticalDivider(Transform parent)
    {
        var go = CreateUiObject("Divider", parent);
        go.GetComponent<RectTransform>().sizeDelta = new Vector2(1f, 26f);
        AddLayoutElement(go, minW: 1f, prefW: 1f, flexW: 0f);
        var img = go.AddComponent<Image>();
        img.color = ColSubtleBorder;
        img.raycastTarget = false;
    }

    private TextMeshProUGUI CreateText(string name, Transform parent, string text, float size, FontStyles style, Color color, TextAlignmentOptions align)
    {
        var go = CreateUiObject(name, parent);
        var tmp = go.AddComponent<TextMeshProUGUI>();
        if (_font != null) tmp.font = _font;
        tmp.text = text ?? string.Empty;
        tmp.fontSize = size;
        tmp.fontStyle = style;
        tmp.color = color;
        tmp.alignment = align;
        tmp.richText = true;
        return tmp;
    }

    private static GameObject CreateUiObject(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        go.layer = parent != null ? parent.gameObject.layer : 5;
        return go;
    }

    private static RectTransform StretchFill(GameObject go)
    {
        var rt = go.GetComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
        return rt;
    }

    private static LayoutElement AddLayoutElement(
        GameObject go,
        float minW = -1f,
        float prefW = -1f,
        float flexW = -1f,
        float minH = -1f,
        float prefH = -1f,
        float flexH = -1f)
    {
        var le = go.AddComponent<LayoutElement>();
        if (minW >= 0f) le.minWidth = minW;
        if (prefW >= 0f) le.preferredWidth = prefW;
        if (flexW >= 0f) le.flexibleWidth = flexW;
        if (minH >= 0f) le.minHeight = minH;
        if (prefH >= 0f) le.preferredHeight = prefH;
        if (flexH >= 0f) le.flexibleHeight = flexH;
        return le;
    }

    private static void ClearChildren(Transform parent)
    {
        if (parent == null) return;
        for (int i = parent.childCount - 1; i >= 0; i--)
        {
            var child = parent.GetChild(i);
            if (child != null) UnityEngine.Object.Destroy(child.gameObject);
        }
    }

    private void BuildSharedSprites()
    {
        _texRounded = CreateRoundedRectTexture(32, 32, 7f, fillOnly: true, borderPx: 0f);
        _spriteRounded = Sprite.Create(_texRounded, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(8, 8, 8, 8));

        _texBorder = CreateRoundedRectTexture(32, 32, 7f, fillOnly: false, borderPx: 1.6f);
        _spriteBorder = Sprite.Create(_texBorder, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(8, 8, 8, 8));

        _texPill = CreateRoundedRectTexture(32, 32, 10f, fillOnly: true, borderPx: 0f);
        _spritePill = Sprite.Create(_texPill, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(11, 11, 11, 11));

        _texCircle = CreateCircleTexture(32);
        _spriteCircle = Sprite.Create(_texCircle, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f);
    }

    private static Texture2D CreateRoundedRectTexture(int w, int h, float radius, bool fillOnly, float borderPx)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave,
        };
        var pixels = new Color32[w * h];
        float halfW = w * 0.5f;
        float halfH = h * 0.5f;
        float innerHalfW = halfW - radius;
        float innerHalfH = halfH - radius;

        for (int y = 0; y < h; y++)
        {
            float py = Mathf.Abs((y + 0.5f) - halfH) - innerHalfH;
            for (int x = 0; x < w; x++)
            {
                float px = Mathf.Abs((x + 0.5f) - halfW) - innerHalfW;
                float qx = Mathf.Max(px, 0f);
                float qy = Mathf.Max(py, 0f);
                float dist = Mathf.Sqrt(qx * qx + qy * qy) + Mathf.Min(Mathf.Max(px, py), 0f) - radius;

                float alpha;
                if (fillOnly)
                {
                    alpha = Mathf.Clamp01(0.5f - dist);
                }
                else
                {
                    float outer = Mathf.Clamp01(0.5f - dist);
                    float inner = Mathf.Clamp01(0.5f - (dist + borderPx));
                    alpha = Mathf.Clamp01(outer - inner);
                }

                byte a = (byte)Mathf.RoundToInt(alpha * 255f);
                pixels[y * w + x] = new Color32(255, 255, 255, a);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D CreateCircleTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave,
        };
        var pixels = new Color32[size * size];
        float center = size * 0.5f;
        float radius = center - 1f;

        for (int y = 0; y < size; y++)
        {
            float dy = (y + 0.5f) - center;
            for (int x = 0; x < size; x++)
            {
                float dx = (x + 0.5f) - center;
                float dist = Mathf.Sqrt(dx * dx + dy * dy) - radius;
                byte a = (byte)Mathf.RoundToInt(Mathf.Clamp01(0.5f - dist) * 255f);
                pixels[y * size + x] = new Color32(255, 255, 255, a);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static void DestroySpriteAndTexture(ref Sprite sprite, ref Texture2D tex)
    {
        if (sprite != null)
        {
            try { UnityEngine.Object.Destroy(sprite); } catch { }
            sprite = null;
        }
        if (tex != null)
        {
            try { UnityEngine.Object.Destroy(tex); } catch { }
            tex = null;
        }
    }
}
