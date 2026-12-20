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
/// PC 游戏本体级全屏嵌入式「历史图鉴」主视图（巴扎++ 原版融合架构）：
/// - 0 处冷蓝网页色，全面接入 BazaarNativeSkin（暖棕皮革 + 原版金属金框 + 原版饰纹分割线 + 静谧深褐炭真卡墙）；
/// - 4 层物理隔离 Sub-Canvas（LeftFilterRailCanvas / CardWallCanvas / InspectionModalCanvas / OverlayDrawersAndToastCanvas）；
/// - 左侧 22% 窄筛选栏 + 右侧 78% 纯净真卡陈列墙 + 点击卡牌弹出半透明通透暗幕检视大舞台；
/// - 大舞台顶部原版「历史版本切换胶片轴」+ 精简对比芯片，中央通透悬浮放大 2D 真卡与脱管原生 CardTooltipController，
///   底部 5 阶原版色 + 13 附魔纯净芯片（0 灰字提示）+ 整屏唯一鎏金主按钮；
/// - 严守 Rule D/H/J/M 与空闲 0 Update 轮询（仅在搜索防抖与 Toast 展示时按需启动轻量协程）。
/// </summary>
internal sealed class HistoricalCompendiumView : IDisposable
{
    private readonly struct HeroRailSpec
    {
        public readonly string Key;
        public readonly string DisplayZh;
        public readonly string ShortGlyph;
        public readonly EHero? HeroEnum;
        public readonly uint MaskBit;

        public HeroRailSpec(string key, string displayZh, string shortGlyph, EHero? heroEnum, uint maskBit)
        {
            Key = key;
            DisplayZh = displayZh;
            ShortGlyph = shortGlyph;
            HeroEnum = heroEnum;
            MaskBit = maskBit;
        }
    }

    private static readonly HeroRailSpec[] HeroSpecs =
    {
        new("All", "全部", "全", null, 0u),
        new("Vanessa", "瓦内莎", "瓦", EHero.Vanessa, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Vanessa)),
        new("Pygmalien", "皮格", "皮", EHero.Pygmalien, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Pygmalien)),
        new("Dooley", "杜利", "杜", EHero.Dooley, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Dooley)),
        new("Mak", "马克", "马", EHero.Mak, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Mak)),
        new("Stelle", "斯黛尔", "斯", EHero.Stelle, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Stelle)),
        new("Jules", "朱尔斯", "朱", EHero.Jules, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Jules)),
        new("Karnok", "卡诺克", "卡", EHero.Karnok, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Karnok)),
        new("Hero8", "双龙", "龙", EHero.Hero8, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Hero8)),
        new("Common", "通用", "通", EHero.Common, HistoricalCardIndexStore.GetHeroMaskBit(EHero.Common)),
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
        new(null, "", "无附魔", new Color(0.76f, 0.68f, 0.56f, 1f)),
        new(EEnchantmentType.Fiery, "Fiery", "炽烈", new Color(0.96f, 0.44f, 0.22f, 1f)),
        new(EEnchantmentType.Toxic, "Toxic", "剧毒", new Color(0.46f, 0.86f, 0.36f, 1f)),
        new(EEnchantmentType.Heavy, "Heavy", "沉重", new Color(0.78f, 0.58f, 0.36f, 1f)),
        new(EEnchantmentType.Icy, "Icy", "寒冰", new Color(0.46f, 0.86f, 0.96f, 1f)),
        new(EEnchantmentType.Turbo, "Turbo", "迅捷", new Color(0.36f, 0.88f, 0.78f, 1f)),
        new(EEnchantmentType.Shielded, "Shielded", "护盾", new Color(0.94f, 0.78f, 0.36f, 1f)),
        new(EEnchantmentType.Restorative, "Restorative", "恢复", new Color(0.50f, 0.88f, 0.54f, 1f)),
        new(EEnchantmentType.Deadly, "Deadly", "致命", new Color(0.94f, 0.34f, 0.38f, 1f)),
        new(EEnchantmentType.Radiant, "Radiant", "辉耀", new Color(0.98f, 0.92f, 0.60f, 1f)),
        new(EEnchantmentType.Obsidian, "Obsidian", "黑曜石", new Color(0.72f, 0.48f, 0.90f, 1f)),
        new(EEnchantmentType.Shiny, "Shiny", "闪耀", new Color(0.62f, 0.84f, 0.98f, 1f)),
        new(EEnchantmentType.Golden, "Golden", "黄金", new Color(0.98f, 0.82f, 0.30f, 1f)),
        new(EEnchantmentType.Mossy, "Mossy", "青苔", new Color(0.52f, 0.78f, 0.44f, 1f)),
        new(EEnchantmentType.Ethereal, "Ethereal", "空灵", new Color(0.78f, 0.76f, 0.92f, 1f)),
        new(EEnchantmentType.Mystical, "Mystical", "神秘", new Color(0.82f, 0.54f, 0.92f, 1f)),
        new(EEnchantmentType.Tiny, "Tiny", "微缩", new Color(0.86f, 0.70f, 0.88f, 1f)),
    };

    private static readonly ETier[] AllTiers =
    {
        ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond, ETier.Legendary
    };

    // 柔和红绿 Diff 色（与暖棕羊皮纸基底和谐相融，0 冷蓝）
    private static readonly Color ColDiffAddedBg = new(0.11f, 0.25f, 0.14f, 0.92f);
    private static readonly Color ColDiffAddedText = new(0.64f, 0.93f, 0.60f, 1.00f);
    private static readonly Color ColDiffRemovedBg = new(0.32f, 0.12f, 0.11f, 0.92f);
    private static readonly Color ColDiffRemovedText = new(0.97f, 0.56f, 0.50f, 1.00f);
    private static readonly Color ColDiffChangedBg = new(0.31f, 0.22f, 0.10f, 0.92f);
    private static readonly Color ColDiffChangedText = new(0.97f, 0.82f, 0.44f, 1.00f);
    private static readonly Color ColDiffSameBg = new(0.11f, 0.085f, 0.065f, 0.66f);

    private sealed class HeroBadgeSlot
    {
        public HeroRailSpec Spec;
        public Button Button;
        public Image BgImage;
        public Image BorderImage;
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
        public bool IsActive;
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

    // ── 原生音效与英雄头像共享缓存 ────────────────────────────────────────────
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
    private readonly Action _onRequestRetryPack;
    private readonly Func<string> _resolveApplyHintText;

    private TMP_FontAsset _font;
    private Texture2D _texCircle;
    private Texture2D _texSoftGlow;
    private Sprite _spriteCircle;
    private Sprite _spriteSoftGlow;

    // 皮肤变更热刷记录
    private readonly List<(Image Bg, Image Frame, Color Tint, float Ppu)> _skinnedPanels = new(12);
    private readonly List<(Image Img, float Alpha)> _skinnedDividers = new(8);
    private Image _railCloseIconImg;
    private TextMeshProUGUI _railCloseFallbackTxt;
    private Image _searchIconImg;
    private Image _presetDropdownIconImg;
    private Image _modalCloseIconImg;
    private TextMeshProUGUI _modalCloseFallbackTxt;

    // 根画布与 4 独立 Sub-Canvas
    private GameObject _rootGo;
    private Canvas _rootCanvas;
    private CanvasGroup _rootCanvasGroup;
    private RectTransform _mainFrameRect;
    private RectTransform _leftRailRoot;
    private RectTransform _cardWallRoot;
    private RectTransform _inspectCanvasRoot;
    private RectTransform _overlayRoot;

    // 左侧 22% 窄筛选栏控件
    private TextMeshProUGUI _railSubtitleText;
    private TMP_InputField _searchInput;
    private GameObject _searchClearBtnGo;
    private readonly List<HeroBadgeSlot> _heroSlots = new(10);
    private readonly List<PillButtonSlot> _categorySlots = new(3);
    private readonly List<PillButtonSlot> _sizeSlots = new(3);
    private PillButtonSlot _onlyChangedSlot;
    private PillButtonSlot _onlyEnabledSlot;
    private Button _presetDrawerBtn;
    private Image _presetDrawerBtnBg;
    private TextMeshProUGUI _presetDrawerBtnText;
    private Button _clearAllBtn;
    private Image _clearAllBtnBg;
    private TextMeshProUGUI _clearAllBtnText;
    private TextMeshProUGUI _railHintText;
    private bool _heroPortraitsKickstarted;

    // 右侧 78% 纯净真卡墙控件
    private TextMeshProUGUI _wallSummaryText;
    private Button _enabledDrawerBtn;
    private Image _enabledDrawerBtnBg;
    private TextMeshProUGUI _enabledDrawerBtnText;
    private HistoricalVirtualizedCardGrid _grid;
    private GameObject _emptyStateGo;
    private GameObject _loadingOverlayGo;
    private TextMeshProUGUI _loadingOverlayText;
    private GameObject _errorOverlayGo;
    private TextMeshProUGUI _errorOverlayText;

    // 半透明通透暗幕检视大舞台控件
    private GameObject _inspectModalGo;
    private CanvasGroup _inspectModalGroup;
    private RectTransform _inspectStageFrameRect;
    private HistoricalPreviewStage _stage;
    private Button _prevVersionBtn;
    private Button _nextVersionBtn;
    private ScrollRect _timelineScroll;
    private RectTransform _timelineContent;
    private readonly List<TimelinePillSlot> _timelineSlots = new(16);
    private TextMeshProUGUI _stageSubtitleText;
    private RectTransform _diffChipsRowRoot;
    private PillButtonSlot _foilToggleSlot;
    private Button _compareToggleBtn;
    private Image _compareToggleBg;
    private TextMeshProUGUI _compareToggleText;

    // 大舞台双模式容器（通透真卡舞台 vs 红绿并排 Diff）
    private GameObject _previewModeRoot;
    private GameObject _compareModeRoot;
    private RectTransform _stageCardSlotRect;
    private ScrollRect _stageTooltipScroll;
    private RectTransform _stageTooltipViewport;
    private RectTransform _stageTooltipContent;

    // 红绿并排 Diff 视图控件
    private TextMeshProUGUI _compareHeaderText;
    private RectTransform _compareSummaryChipsRoot;
    private TextMeshProUGUI _compareHistoryTitleText;
    private TextMeshProUGUI _compareCurrentTitleText;
    private RectTransform _compareHistoryContent;
    private RectTransform _compareCurrentContent;
    private ScrollRect _compareHistoryScroll;
    private ScrollRect _compareCurrentScroll;
    private GameObject _compareSameNoticeGo;

    // 大舞台底部操作条：5 阶原版色 + 13 附魔纯净区 + 整屏唯一鎏金主按钮
    private readonly List<TierButtonSlot> _tierSlots = new(5);
    private RectTransform _enchantScrollContent;
    private GameObject _enchantScrollGo;
    private GameObject _skillNoEnchantNoticeGo;
    private readonly List<EnchantChipSlot> _enchantSlots = new(18);
    private TextMeshProUGUI _applyStatusMainText;
    private TextMeshProUGUI _applyStatusSubText;
    private Button _primaryActionBtn;
    private Image _primaryActionBg;
    private Image _primaryActionBorder;
    private TextMeshProUGUI _primaryActionText;

    // 暖棕金边浮层抽屉 + 顶部 Toast 横幅（挂载于 OverlayDrawersAndToastCanvas，0 SetAsLastSibling）
    private GameObject _drawerBackdropGo;
    private GameObject _presetDrawerGo;
    private RectTransform _presetListContent;
    private GameObject _enabledDrawerGo;
    private RectTransform _enabledListContent;
    private TextMeshProUGUI _enabledDrawerHeaderText;
    private GameObject _toastBannerGo;
    private CanvasGroup _toastBannerGroup;
    private Image _toastBannerBg;
    private Image _toastBannerBorder;
    private TextMeshProUGUI _toastBannerText;

    // 筛选与检视状态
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
    private bool _isInspectModalOpen;
    private int _lastClickHandledFrame = -1;

    // 协程与动画句柄
    private Coroutine _searchDebounceCo;
    private Coroutine _toastCo;
    private string _pendingSearchText = string.Empty;
    private bool _suppressSearchEvent;
    private Tween _openFadeTween;
    private Tween _openScaleTween;
    private Tween _inspectFadeTween;
    private Tween _inspectScaleTween;
    private bool _isVisible;
    private bool _isPackDownloading;
    private bool _disposed;

    public bool IsVisible => _isVisible && !_disposed && _rootGo != null && _rootGo.activeSelf;
    public bool IsInspectModalOpen => _isInspectModalOpen && _inspectModalGo != null && _inspectModalGo.activeSelf;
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
        Action onRequestRetryPack,
        Func<string> resolveApplyHintText)
    {
        _coroutineHost = coroutineHost;
        _store = store ?? HistoricalCardIndexStore.Instance;
        _thumbs = thumbs ?? HistoricalPreviewThumbPipeline.Instance;
        _onRequestClose = onRequestClose;
        _onRequestRetryPack = onRequestRetryPack;
        _resolveApplyHintText = resolveApplyHintText;

        _store.SelectionsChanged += HandleSelectionsChanged;
        BazaarNativeSkin.OnSkinUpdated += HandleNativeSkinUpdated;
    }

    // ── 生命周期：懒构建 / 显示 / 隐藏 / 销毁 ─────────────────────────────────

    public void EnsureBuilt()
    {
        if (_rootGo != null || _disposed) return;

        BazaarNativeSkin.EnsureInitialized();
        BazaarNativeSkin.EnsureRequested();

        _font = ResolveBestUiFont();
        BuildUtilitySprites();
        BuildRootAndSubCanvases();
        BuildLeftFilterRail();
        BuildRightCardWall();
        BuildInspectionModalOverlay();
        BuildOverlayDrawersAndToast();

        RefreshAllNativeSkinWidgets();
        _rootGo.SetActive(false);
    }

    public void Show(uint? initialHeroMask = null, string initialTemplateIdOrQuery = null, bool openInspectIfTarget = true)
    {
        if (_disposed) return;

        BazaarNativeSkin.EnsureInitialized();
        BazaarNativeSkin.EnsureRequested();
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
        CloseInspectionModal(playSound: false);

        _rootGo.SetActive(true);
        _isVisible = true;

        PlayOpenAnimation();
        KickstartHeroPortraitsIfNeeded();
        SyncAllFilterVisuals();

        if (_store.IsLoaded)
        {
            SetPackLoadingState(isLoading: false, errorMessage: null);
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: string.IsNullOrWhiteSpace(initialTemplateIdOrQuery));

            if (!string.IsNullOrWhiteSpace(initialTemplateIdOrQuery))
            {
                SelectCardByTemplateIdOrQuery(initialTemplateIdOrQuery, openModal: openInspectIfTarget);
            }
        }
        else
        {
            SetPackLoadingState(isLoading: true, errorMessage: null);
        }

        RefreshApplyHintText();
        RefreshEnabledSummaryUi();
    }

    public void SetPackLoadingState(bool isLoading, string errorMessage)
    {
        _isPackDownloading = isLoading;
        if (_loadingOverlayGo != null)
        {
            _loadingOverlayGo.SetActive(isLoading);
            if (isLoading && _loadingOverlayText != null)
            {
                _loadingOverlayText.text = "正在准备历史版本图鉴资料，请稍候...";
            }
        }

        bool hasError = !isLoading && !string.IsNullOrWhiteSpace(errorMessage);
        if ((isLoading || hasError) && _emptyStateGo != null)
        {
            _emptyStateGo.SetActive(false);
        }
        if (_errorOverlayGo != null)
        {
            _errorOverlayGo.SetActive(hasError);
            if (hasError && _errorOverlayText != null)
            {
                _errorOverlayText.text = errorMessage;
            }
        }
        if (hasError)
        {
            ShowToast(errorMessage, isError: true, durationSec: 4.5f);
        }
        if (!isLoading && !hasError && _store.IsLoaded)
        {
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: true);
            RefreshEnabledSummaryUi();
        }
    }

    public void ShowToast(string message, bool isError = false, float durationSec = 3.2f)
    {
        if (_disposed || _toastBannerGo == null || string.IsNullOrWhiteSpace(message)) return;
        StopToastRoutine();

        _toastBannerText.text = message.Trim();
        _toastBannerBg.color = isError ? BazaarNativeSkin.ColDangerBg : BazaarNativeSkin.ColPanelSurface;
        _toastBannerBorder.color = isError ? BazaarNativeSkin.ColDangerText : BazaarNativeSkin.ColAccentGold;
        _toastBannerText.color = isError ? BazaarNativeSkin.ColDangerText : BazaarNativeSkin.ColInkBright;
        _toastBannerGo.SetActive(true);
        if (_toastBannerGroup != null) _toastBannerGroup.alpha = 1f;

        if (_coroutineHost != null && _coroutineHost.isActiveAndEnabled)
        {
            _toastCo = _coroutineHost.StartCoroutine(ToastAutoHideRoutine(Mathf.Clamp(durationSec, 1.5f, 8f)));
        }
    }

    private IEnumerator ToastAutoHideRoutine(float seconds)
    {
        yield return new WaitForSecondsRealtime(seconds);
        _toastCo = null;
        if (_toastBannerGo != null) _toastBannerGo.SetActive(false);
    }

    private void StopToastRoutine()
    {
        if (_toastCo != null && _coroutineHost != null)
        {
            try { _coroutineHost.StopCoroutine(_toastCo); } catch { }
        }
        _toastCo = null;
    }

    public void Hide()
    {
        if (_disposed || _rootGo == null) return;

        CloseDrawers();
        CloseInspectionModal(playSound: false);
        BlurSearchInput();
        StopSearchDebounce();
        StopToastRoutine();
        KillOpenTweens();
        KillInspectTweens();
        if (_toastBannerGo != null) _toastBannerGo.SetActive(false);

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
        try { BazaarNativeSkin.OnSkinUpdated -= HandleNativeSkinUpdated; } catch { }
        StopSearchDebounce();
        StopToastRoutine();
        KillOpenTweens();
        KillInspectTweens();

        try { _stage?.Dispose(); } catch { }
        _stage = null;

        try { _grid?.Dispose(); } catch { }
        _grid = null;

        if (_rootGo != null)
        {
            try { UnityEngine.Object.Destroy(_rootGo); } catch { }
            _rootGo = null;
        }

        DestroySpriteAndTexture(ref _spriteCircle, ref _texCircle);
        DestroySpriteAndTexture(ref _spriteSoftGlow, ref _texSoftGlow);
    }

    // ── ESC / 大舞台 / 快捷键控制辅助 ─────────────────────────────────────────

    public void BlurSearchInput()
    {
        if (_searchInput == null) return;
        try
        {
            if (_searchInput.isFocused) _searchInput.DeactivateInputField();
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
        SyncGridInputBlockState();
        UpdateDrawerButtonHighlights();
        return closed;
    }

    public bool OpenInspectionModalForFirstOrSelected(string optionalCardQuery = null)
    {
        if (!string.IsNullOrWhiteSpace(optionalCardQuery))
        {
            return SelectCardByTemplateIdOrQuery(optionalCardQuery, openModal: true);
        }
        if (!string.IsNullOrEmpty(_selectedTemplateId) && IsTemplateInCurrentFiltered(_selectedTemplateId))
        {
            OpenInspectionModalForTemplate(_selectedTemplateId, preserveRevision: false);
            return true;
        }
        if (_filteredCount > 0)
        {
            SelectEntryByRawIndex(_filteredIndices[0], openModal: true);
            return true;
        }
        return false;
    }

    public bool CloseInspectionModal(bool playSound = true)
    {
        if (!_isInspectModalOpen && (_inspectModalGo == null || !_inspectModalGo.activeSelf))
        {
            SyncGridInputBlockState();
            return false;
        }

        if (playSound) PlayNativeClickSfx();
        KillInspectTweens();
        _isInspectModalOpen = false;
        if (_inspectModalGo != null) _inspectModalGo.SetActive(false);
        SyncGridInputBlockState();
        return true;
    }

    private void SyncGridInputBlockState()
    {
        if (_grid != null)
        {
            _grid.IsInputBlocked = _isInspectModalOpen || HasAnyDrawerOpen;
        }
    }

    public void StepRevision(int delta)
    {
        if (!_isInspectModalOpen || _currentDetail == null || _currentDetail.Revisions == null || _currentDetail.Revisions.Count <= 1) return;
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
        SelectEntryByRawIndex(_filteredIndices[nextPos], openModal: _isInspectModalOpen);
        _grid?.SelectAndScrollTo(_selectedTemplateId);
    }

    // ── 编程式驱动接口（100% 兼容 GameDriver op="openhistory" 自动化验收）───────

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

    public bool SelectCardByTemplateIdOrQuery(string target, bool openModal = true)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        _store.EnsureLoaded();
        var entries = _store.Entries;
        if (entries == null || entries.Length == 0) return false;

        string clean = target.Trim();
        int matchedIdx = -1;

        for (int i = 0; i < entries.Length; i++)
        {
            if (string.Equals(entries[i].TemplateId, clean, StringComparison.OrdinalIgnoreCase))
            {
                matchedIdx = i;
                break;
            }
        }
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

        SelectEntryByRawIndex(matchedIdx, openModal: openModal);
        _grid?.SelectAndScrollTo(tid);
        return true;
    }

    public bool SelectRevisionByTagOrIndex(string versionTagOrIndex)
    {
        if (!_isInspectModalOpen) OpenInspectionModalForFirstOrSelected();
        if (_currentDetail == null || _currentDetail.Revisions == null || _currentDetail.Revisions.Count == 0)
            return false;
        if (string.IsNullOrWhiteSpace(versionTagOrIndex)) return false;

        string clean = versionTagOrIndex.Trim();
        var revs = _currentDetail.Revisions;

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

        for (int i = 0; i < revs.Count; i++)
        {
            if (string.Equals(revs[i].VersionTag, clean, StringComparison.OrdinalIgnoreCase)
                || string.Equals(revs[i].StateKey, clean, StringComparison.OrdinalIgnoreCase))
            {
                SelectRevisionIndex(i, playSound: false);
                return true;
            }
        }
        for (int i = 0; i < revs.Count; i++)
        {
            if ((revs[i].VersionTag != null && revs[i].VersionTag.StartsWith(clean, StringComparison.OrdinalIgnoreCase))
                || (revs[i].VersionRange != null && revs[i].VersionRange.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                SelectRevisionIndex(i, playSound: false);
                return true;
            }
        }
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
        if (!_isInspectModalOpen) OpenInspectionModalForFirstOrSelected();
        if (string.IsNullOrWhiteSpace(tierName)) return false;
        SelectTier(HistoricalPreviewStage.ParseTier(tierName), playSound: false);
        return true;
    }

    public bool SelectEnchantmentByName(string enchantName)
    {
        if (!_isInspectModalOpen) OpenInspectionModalForFirstOrSelected();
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
        if (enabled && !_isInspectModalOpen) OpenInspectionModalForFirstOrSelected();
        _isCompareMode = enabled;
        ApplyCompareModeVisuals();
        if (_isCompareMode) RebuildCompareDiffPanels();
    }

    public void ToggleEnableCurrentRevision()
    {
        if (!_isInspectModalOpen) OpenInspectionModalForFirstOrSelected();
        OnPrimaryActionClicked();
    }

    public void SetNormalizedScrollY(float y)
    {
        _grid?.SetNormalizedScrollY(y);
    }

    public Dictionary<string, object> BuildTelemetrySnapshot()
    {
        var rev = GetCurrentRevision();
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["visible"] = IsVisible,
            ["isInspectModalOpen"] = IsInspectModalOpen,
            ["isDownloadingPack"] = _isPackDownloading,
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
            ["skinHasNativeFrame"] = BazaarNativeSkin.HasNativeFrame,
            ["skinHasNativeBrownPlate"] = BazaarNativeSkin.HasNativeBrownPlate,
            ["skinHasNativeDivider"] = BazaarNativeSkin.HasNativeDivider,
            ["gridPoolSize"] = _grid?.PoolSize ?? 0,
            ["gridActiveCells"] = _grid?.ActiveCellCount ?? 0,
            ["gridRecycleCount"] = _grid?.RecycleCount ?? 0L,
            ["gridPeakScrollMs"] = _grid?.PeakScrollMs ?? 0.0,
            ["gridTelemetry"] = _grid?.GetPerfTelemetry() ?? string.Empty,
            ["thumbTelemetry"] = _thumbs?.GetPerfSummary() ?? string.Empty,
        };
    }

    // ── UI 搭建 1：根画布与 4 层隔离 Sub-Canvas（暖棕羊皮纸金边美学）────────────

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

        // 全屏深暖棕暗幕底（0 冷蓝）
        var backdropGo = CreateUiObject("WarmBackdrop", _rootGo.transform);
        StretchFill(backdropGo);
        var backdropImg = backdropGo.AddComponent<Image>();
        backdropImg.color = BazaarNativeSkin.ColBackdrop;
        backdropImg.raycastTarget = true;

        // 主壳体（16:9 / 21:9 均优雅留微边）
        var mainFrameGo = CreateUiObject("MainFrame", _rootGo.transform);
        _mainFrameRect = mainFrameGo.GetComponent<RectTransform>();
        _mainFrameRect.anchorMin = new Vector2(0.016f, 0.024f);
        _mainFrameRect.anchorMax = new Vector2(0.984f, 0.976f);
        _mainFrameRect.offsetMin = Vector2.zero;
        _mainFrameRect.offsetMax = Vector2.zero;

        var frameBg = mainFrameGo.AddComponent<Image>();
        frameBg.raycastTarget = true;
        var frameOverlay = CreateFrameOverlay(mainFrameGo.transform, "OuterGoldFrame");
        RegisterSkinnedPanel(frameBg, frameOverlay, BazaarNativeSkin.ColCalmCardWall, framePpu: 2.0f);

        // 子画布 1：右侧 78% 宽幅纯净真卡墙
        var wallGo = CreateSubCanvasObject("CardWallCanvas", mainFrameGo.transform);
        _cardWallRoot = wallGo.GetComponent<RectTransform>();
        _cardWallRoot.anchorMin = new Vector2(0.22f, 0f);
        _cardWallRoot.anchorMax = new Vector2(1f, 1f);
        _cardWallRoot.offsetMin = new Vector2(0f, 6f);
        _cardWallRoot.offsetMax = new Vector2(-6f, -6f);

        // 子画布 2：左侧 22% 暖棕皮革窄筛选栏
        var railGo = CreateSubCanvasObject("LeftFilterRailCanvas", mainFrameGo.transform);
        _leftRailRoot = railGo.GetComponent<RectTransform>();
        _leftRailRoot.anchorMin = new Vector2(0f, 0f);
        _leftRailRoot.anchorMax = new Vector2(0.22f, 1f);
        _leftRailRoot.offsetMin = new Vector2(6f, 6f);
        _leftRailRoot.offsetMax = new Vector2(0f, -6f);

        // 子画布 3：半透明通透暗幕检视大舞台（位于卡墙与筛选栏之上，0 SetAsLastSibling）
        var inspectGo = CreateSubCanvasObject("InspectionModalCanvas", _rootGo.transform);
        _inspectCanvasRoot = StretchFill(inspectGo);

        // 子画布 4：浮层抽屉与顶部 Toast（位于最末位自然盖住所有下方界面）
        var overlayGo = CreateSubCanvasObject("OverlayDrawersAndToastCanvas", _rootGo.transform);
        _overlayRoot = StretchFill(overlayGo);
    }

    private static GameObject CreateSubCanvasObject(string name, Transform parent)
    {
        var go = CreateUiObject(name, parent);
        var subCanvas = go.AddComponent<Canvas>();
        subCanvas.overrideSorting = false;
        subCanvas.pixelPerfect = false;
        go.AddComponent<GraphicRaycaster>();
        return go;
    }

    // ── UI 搭建 2：左侧 22% 窄筛选栏（暖棕皮革 + 金属金边 + 原版英雄头像矩阵）──

    private void BuildLeftFilterRail()
    {
        var railBg = _leftRailRoot.gameObject.AddComponent<Image>();
        railBg.raycastTarget = true;
        var railFrame = CreateFrameOverlay(_leftRailRoot, "RailGoldFrame");
        RegisterSkinnedPanel(railBg, railFrame, BazaarNativeSkin.ColPanelDark, framePpu: 2.2f);

        // 右缘细古铜金垂线分隔卡墙
        var rightEdgeGo = CreateUiObject("RightSeparator", _leftRailRoot);
        var reRt = rightEdgeGo.GetComponent<RectTransform>();
        reRt.anchorMin = new Vector2(1f, 0f);
        reRt.anchorMax = new Vector2(1f, 1f);
        reRt.pivot = new Vector2(1f, 0.5f);
        reRt.sizeDelta = new Vector2(2f, -24f);
        var reImg = rightEdgeGo.AddComponent<Image>();
        reImg.color = BazaarNativeSkin.ColRuleGold;
        reImg.raycastTarget = false;

        // 外层安全垂直滚动区（1080p 一屏完全显示无需滚动，小分辨率优雅不裁切）
        var scrollGo = CreateUiObject("RailScroll", _leftRailRoot);
        var scrollRt = scrollGo.GetComponent<RectTransform>();
        scrollRt.anchorMin = Vector2.zero;
        scrollRt.anchorMax = Vector2.one;
        scrollRt.offsetMin = new Vector2(14f, 14f);
        scrollRt.offsetMax = new Vector2(-14f, -14f);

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

        var col = contentGo.AddComponent<VerticalLayoutGroup>();
        col.spacing = 10f;
        col.padding = new RectOffset(2, 2, 2, 8);
        col.childAlignment = TextAnchor.UpperCenter;
        col.childControlWidth = true;
        col.childControlHeight = true;
        col.childForceExpandWidth = true;
        col.childForceExpandHeight = false;

        var csf = contentGo.AddComponent<ContentSizeFitter>();
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var sr = scrollGo.AddComponent<ScrollRect>();
        sr.viewport = vpRt;
        sr.content = contentRt;
        sr.horizontal = false;
        sr.vertical = true;
        sr.movementType = ScrollRect.MovementType.Clamped;
        sr.scrollSensitivity = 32f;

        // 1. 顶头栏：标题「历史图鉴」+ 副计数 + 原版圆形关闭键
        var titleRow = CreateUiObject("TitleRow", contentGo.transform);
        AddLayoutElement(titleRow, minH: 52f, prefH: 52f, flexH: 0f);
        var titleHlg = titleRow.AddComponent<HorizontalLayoutGroup>();
        titleHlg.spacing = 8f;
        titleHlg.childAlignment = TextAnchor.MiddleLeft;
        titleHlg.childControlWidth = true;
        titleHlg.childControlHeight = true;
        titleHlg.childForceExpandWidth = false;
        titleHlg.childForceExpandHeight = true;

        var titleColGo = CreateUiObject("TitleCol", titleRow.transform);
        AddLayoutElement(titleColGo, flexW: 1f);
        var titleVlg = titleColGo.AddComponent<VerticalLayoutGroup>();
        titleVlg.spacing = 2f;
        titleVlg.childAlignment = TextAnchor.MiddleLeft;
        titleVlg.childControlWidth = true;
        titleVlg.childControlHeight = true;

        var mainTitle = CreateText("Title", titleColGo.transform, "历史图鉴", 24f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(mainTitle.gameObject, prefH: 30f);
        mainTitle.textWrappingMode = TextWrappingModes.NoWrap;

        _railSubtitleText = CreateText("SubCount", titleColGo.transform, "1.0.0+ 全版本卡库", 13f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(_railSubtitleText.gameObject, prefH: 18f);
        _railSubtitleText.textWrappingMode = TextWrappingModes.NoWrap;

        CreateNativeCloseButton(titleRow.transform, "RailCloseBtn", 40f, out _railCloseIconImg, out _railCloseFallbackTxt, () =>
        {
            PlayNativeClickSfx();
            _onRequestClose?.Invoke();
        });

        CreateNativeDivider(contentGo.transform);

        // 2. 原版放大镜凹陷搜索框
        BuildSearchWell(contentGo.transform);

        // 3. 原版英雄头像徽章矩阵（5 列 x 2 行）
        var heroHdr = CreateText("HeroHdr", contentGo.transform, "英雄筛选", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(heroHdr.gameObject, prefH: 20f, flexH: 0f);

        var heroGridGo = CreateUiObject("HeroBadgeMatrix", contentGo.transform);
        AddLayoutElement(heroGridGo, minH: 146f, prefH: 146f, flexH: 0f);
        var hGlg = heroGridGo.AddComponent<GridLayoutGroup>();
        hGlg.cellSize = new Vector2(66f, 68f);
        hGlg.spacing = new Vector2(6f, 6f);
        hGlg.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
        hGlg.constraintCount = 5;
        hGlg.childAlignment = TextAnchor.UpperCenter;

        for (int i = 0; i < HeroSpecs.Length; i++)
        {
            _heroSlots.Add(CreateHeroBadgeSlot(heroGridGo.transform, HeroSpecs[i]));
        }

        CreateNativeDivider(contentGo.transform);

        // 4. 类别分段（全部 / 物品 / 技能）
        var catHdr = CreateText("CatHdr", contentGo.transform, "卡牌类别", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(catHdr.gameObject, prefH: 20f, flexH: 0f);

        var catRow = CreateHorizontalStrip("CategoryRow", contentGo.transform, 36f, 6f);
        AddCategoryPill(catRow.transform, "all", "全部", -1);
        AddCategoryPill(catRow.transform, "item", "物品", 0);
        AddCategoryPill(catRow.transform, "skill", "技能", 1);

        // 5. 占格尺寸（小 S / 中 M / 大 L）
        var sizeHdr = CreateText("SizeHdr", contentGo.transform, "占格尺寸", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(sizeHdr.gameObject, prefH: 20f, flexH: 0f);

        var sizeRow = CreateHorizontalStrip("SizeRow", contentGo.transform, 36f, 6f);
        AddSizePill(sizeRow.transform, "S", "小 (S)", 1);
        AddSizePill(sizeRow.transform, "M", "中 (M)", 2);
        AddSizePill(sizeRow.transform, "L", "大 (L)", 4);

        // 6. 状态过滤开关（仅看变动 / 仅看已启用）
        var toggleRow = CreateHorizontalStrip("ToggleRow", contentGo.transform, 36f, 6f);
        _onlyChangedSlot = CreateFlexPillSlot("OnlyChangedBtn", toggleRow.transform, "only_changed", "仅看有改动", () =>
        {
            PlayNativeClickSfx();
            _onlyChanged = !_onlyChanged;
            SyncTopFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: true);
        });
        _onlyEnabledSlot = CreateFlexPillSlot("OnlyEnabledBtn", toggleRow.transform, "only_enabled", "仅看已启用", () =>
        {
            PlayNativeClickSfx();
            _onlyEnabled = !_onlyEnabled;
            SyncHeroRailVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });

        CreateNativeDivider(contentGo.transform);

        // 7. 历史大版本预设快捷区 + 清空覆盖
        var presetHdr = CreateText("PresetHdr", contentGo.transform, "大版本一键套用", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(presetHdr.gameObject, prefH: 20f, flexH: 0f);

        var presetRow = CreateHorizontalStrip("PresetRow", contentGo.transform, 40f, 8f);
        BuildPresetDropdownButton(presetRow.transform);

        var clearGo = CreateUiObject("ClearAllOverridesBtn", presetRow.transform);
        AddLayoutElement(clearGo, minW: 86f, prefW: 86f, flexW: 0f);
        _clearAllBtnBg = clearGo.AddComponent<Image>();
        BazaarNativeSkin.ApplyButtonPlate(_clearAllBtnBg, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
        _clearAllBtnBg.color = BazaarNativeSkin.ColDangerBg;
        var clearBorder = CreateGoldBorder(clearGo.transform, BazaarNativeSkin.ColRuleGold);
        clearBorder.color = new Color(BazaarNativeSkin.ColDangerText.r, BazaarNativeSkin.ColDangerText.g, BazaarNativeSkin.ColDangerText.b, 0.55f);
        _clearAllBtnText = CreateText("Label", clearGo.transform, "清空覆盖", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColDangerText, TextAlignmentOptions.Center);
        StretchFill(_clearAllBtnText.gameObject);
        _clearAllBtnText.raycastTarget = false;
        _clearAllBtn = clearGo.AddComponent<Button>();
        _clearAllBtn.targetGraphic = _clearAllBtnBg;
        _clearAllBtn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            _store.ClearAllSelections();
            ShowToast("已恢复全部卡牌为当前版本", isError: false, durationSec: 2.4f);
        });

        // 8. 底部玩家生效提示
        _railHintText = CreateText("RailApplyHint", contentGo.transform, "配置自动保存，下局开战生效", 12.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.TopLeft);
        AddLayoutElement(_railHintText.gameObject, minH: 34f, prefH: 34f, flexH: 0f);
        _railHintText.textWrappingMode = TextWrappingModes.Normal;
    }

    private void BuildSearchWell(Transform parent)
    {
        var boxGo = CreateUiObject("SearchWell", parent);
        AddLayoutElement(boxGo, minH: 40f, prefH: 40f, flexH: 0f);

        var bg = boxGo.AddComponent<Image>();
        bg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        bg.type = Image.Type.Sliced;
        bg.color = BazaarNativeSkin.ColInputWell;

        CreateGoldBorder(boxGo.transform, BazaarNativeSkin.ColRuleGold);

        // 左侧原版放大镜图标（贴图未就绪时自动隐藏零占位）
        var iconGo = CreateUiObject("SearchIcon", boxGo.transform);
        var iconRt = iconGo.GetComponent<RectTransform>();
        iconRt.anchorMin = new Vector2(0f, 0.5f);
        iconRt.anchorMax = new Vector2(0f, 0.5f);
        iconRt.pivot = new Vector2(0f, 0.5f);
        iconRt.anchoredPosition = new Vector2(10f, 0f);
        iconRt.sizeDelta = new Vector2(18f, 18f);
        _searchIconImg = iconGo.AddComponent<Image>();
        _searchIconImg.preserveAspect = true;
        _searchIconImg.color = BazaarNativeSkin.ColAccentGold;
        _searchIconImg.raycastTarget = false;

        var textAreaGo = CreateUiObject("TextArea", boxGo.transform);
        var textAreaRt = textAreaGo.GetComponent<RectTransform>();
        textAreaRt.anchorMin = Vector2.zero;
        textAreaRt.anchorMax = Vector2.one;
        textAreaRt.offsetMin = new Vector2(34f, 4f);
        textAreaRt.offsetMax = new Vector2(-34f, -4f);
        textAreaGo.AddComponent<RectMask2D>();

        var placeholderTmp = CreateText("Placeholder", textAreaGo.transform, "搜索卡名 / 拼音 / 曾用名...", 14.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(placeholderTmp.gameObject);
        placeholderTmp.textWrappingMode = TextWrappingModes.NoWrap;
        placeholderTmp.overflowMode = TextOverflowModes.Ellipsis;
        placeholderTmp.raycastTarget = false;

        var inputTmp = CreateText("Text", textAreaGo.transform, string.Empty, 14.5f, FontStyles.Normal, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.MidlineLeft);
        StretchFill(inputTmp.gameObject);
        inputTmp.textWrappingMode = TextWrappingModes.NoWrap;
        inputTmp.raycastTarget = false;

        _searchInput = boxGo.AddComponent<TMP_InputField>();
        _searchInput.textViewport = textAreaRt;
        _searchInput.textComponent = inputTmp;
        _searchInput.placeholder = placeholderTmp;
        _searchInput.lineType = TMP_InputField.LineType.SingleLine;
        _searchInput.caretColor = BazaarNativeSkin.ColAccentGold;
        _searchInput.selectionColor = new Color(BazaarNativeSkin.ColAccentGold.r, BazaarNativeSkin.ColAccentGold.g, BazaarNativeSkin.ColAccentGold.b, 0.28f);
        _searchInput.onValueChanged.AddListener(OnSearchInputChanged);

        var clearBtnGo = CreateUiObject("ClearSearchBtn", boxGo.transform);
        var clearRt = clearBtnGo.GetComponent<RectTransform>();
        clearRt.anchorMin = new Vector2(1f, 0.5f);
        clearRt.anchorMax = new Vector2(1f, 0.5f);
        clearRt.pivot = new Vector2(1f, 0.5f);
        clearRt.anchoredPosition = new Vector2(-7f, 0f);
        clearRt.sizeDelta = new Vector2(24f, 24f);
        var clearBg = clearBtnGo.AddComponent<Image>();
        clearBg.sprite = _spriteCircle;
        clearBg.color = BazaarNativeSkin.ColButtonHover;
        var clearBtn = clearBtnGo.AddComponent<Button>();
        clearBtn.targetGraphic = clearBg;
        clearBtn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            SetSearchQuery(string.Empty);
        });
        var clearTxt = CreateText("X", clearBtnGo.transform, "X", 12.5f, FontStyles.Bold, BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
        StretchFill(clearTxt.gameObject);
        clearTxt.raycastTarget = false;
        _searchClearBtnGo = clearBtnGo;
        _searchClearBtnGo.SetActive(false);
    }

    private void BuildPresetDropdownButton(Transform parent)
    {
        var go = CreateUiObject("PresetDrawerBtn", parent);
        AddLayoutElement(go, minW: 120f, flexW: 1f);

        _presetDrawerBtnBg = go.AddComponent<Image>();
        BazaarNativeSkin.ApplyButtonPlate(_presetDrawerBtnBg, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
        CreateGoldBorder(go.transform, BazaarNativeSkin.ColRuleGold);

        var hlg = go.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(12, 10, 4, 4);
        hlg.spacing = 6f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;

        _presetDrawerBtnText = CreateText("Label", go.transform, "选择历史大版本", 14f, FontStyles.Bold, BazaarNativeSkin.ColInk, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(_presetDrawerBtnText.gameObject, flexW: 1f);
        _presetDrawerBtnText.textWrappingMode = TextWrappingModes.NoWrap;
        _presetDrawerBtnText.overflowMode = TextOverflowModes.Ellipsis;
        _presetDrawerBtnText.raycastTarget = false;

        var arrowGo = CreateUiObject("DropdownIcon", go.transform);
        AddLayoutElement(arrowGo, minW: 16f, prefW: 16f, flexW: 0f);
        _presetDropdownIconImg = arrowGo.AddComponent<Image>();
        _presetDropdownIconImg.preserveAspect = true;
        _presetDropdownIconImg.color = BazaarNativeSkin.ColAccentGold;
        _presetDropdownIconImg.raycastTarget = false;

        _presetDrawerBtn = go.AddComponent<Button>();
        _presetDrawerBtn.targetGraphic = _presetDrawerBtnBg;
        _presetDrawerBtn.onClick.AddListener(() => ToggleDrawer(isPreset: true));
    }

    private HeroBadgeSlot CreateHeroBadgeSlot(Transform parent, HeroRailSpec spec)
    {
        Color accent = spec.HeroEnum.HasValue ? BazaarNativeSkin.GetHeroColor(spec.HeroEnum.Value) : BazaarNativeSkin.ColAccentGold;

        var go = CreateUiObject("Hero_" + spec.Key, parent);
        var bg = go.AddComponent<Image>();
        bg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        bg.type = Image.Type.Sliced;
        bg.color = BazaarNativeSkin.ColButtonNormal;

        var borderImg = CreateGoldBorder(go.transform, new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.35f));

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        btn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            _heroMask = spec.MaskBit;
            SyncHeroRailVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });

        var ringGo = CreateUiObject("Ring", go.transform);
        var ringRt = ringGo.GetComponent<RectTransform>();
        ringRt.anchorMin = new Vector2(0.5f, 1f);
        ringRt.anchorMax = new Vector2(0.5f, 1f);
        ringRt.pivot = new Vector2(0.5f, 1f);
        ringRt.anchoredPosition = new Vector2(0f, -5f);
        ringRt.sizeDelta = new Vector2(40f, 40f);
        var ringImg = ringGo.AddComponent<Image>();
        ringImg.sprite = _spriteCircle;
        ringImg.color = new Color(accent.r, accent.g, accent.b, 0.65f);
        ringImg.raycastTarget = false;

        var innerGo = CreateUiObject("PortraitWell", ringGo.transform);
        var innerRt = innerGo.GetComponent<RectTransform>();
        innerRt.anchorMin = Vector2.zero;
        innerRt.anchorMax = Vector2.one;
        innerRt.offsetMin = new Vector2(2.5f, 2.5f);
        innerRt.offsetMax = new Vector2(-2.5f, -2.5f);
        var innerImg = innerGo.AddComponent<Image>();
        innerImg.sprite = _spriteCircle;
        innerImg.color = new Color(accent.r * 0.24f, accent.g * 0.22f, accent.b * 0.20f, 1f);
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

        var glyphTxt = CreateText("Glyph", innerGo.transform, spec.ShortGlyph, 16.5f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.Center);
        StretchFill(glyphTxt.gameObject);
        glyphTxt.raycastTarget = false;

        var labelTxt = CreateText("Label", go.transform, spec.DisplayZh, 12f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.Center);
        var lRt = labelTxt.GetComponent<RectTransform>();
        lRt.anchorMin = new Vector2(0f, 0f);
        lRt.anchorMax = new Vector2(1f, 0f);
        lRt.pivot = new Vector2(0.5f, 0f);
        lRt.offsetMin = new Vector2(2f, 3f);
        lRt.offsetMax = new Vector2(-2f, 20f);
        labelTxt.textWrappingMode = TextWrappingModes.NoWrap;
        labelTxt.overflowMode = TextOverflowModes.Ellipsis;
        labelTxt.raycastTarget = false;

        return new HeroBadgeSlot
        {
            Spec = spec,
            Button = btn,
            BgImage = bg,
            BorderImage = borderImg,
            RingImage = ringImg,
            PortraitImage = portraitImg,
            GlyphText = glyphTxt,
            LabelText = labelTxt,
        };
    }

    private void AddCategoryPill(Transform parent, string key, string label, int filterVal)
    {
        var slot = CreateFlexPillSlot("Cat_" + key, parent, key, label, () =>
        {
            PlayNativeClickSfx();
            _categoryFilter = filterVal;
            SyncTopFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });
        _categorySlots.Add(slot);
    }

    private void AddSizePill(Transform parent, string key, string label, byte bit)
    {
        var slot = CreateFlexPillSlot("Size_" + key, parent, key, label, () =>
        {
            PlayNativeClickSfx();
            _sizeMask ^= bit;
            SyncTopFilterVisuals();
            ApplyFilterAndRefreshGrid(preserveCurrentSelection: false);
        });
        _sizeSlots.Add(slot);
    }

    // ── UI 搭建 3：右侧 78% 宽幅纯净真卡墙 ────────────────────────────────────

    private void BuildRightCardWall()
    {
        var wallBg = _cardWallRoot.gameObject.AddComponent<Image>();
        wallBg.color = BazaarNativeSkin.ColCalmCardWall;
        wallBg.raycastTarget = true;

        // 顶部极简信息条（46px）
        var topInfoGo = CreateUiObject("WallHeader", _cardWallRoot);
        var topRt = topInfoGo.GetComponent<RectTransform>();
        topRt.anchorMin = new Vector2(0f, 1f);
        topRt.anchorMax = new Vector2(1f, 1f);
        topRt.pivot = new Vector2(0.5f, 1f);
        topRt.offsetMin = new Vector2(16f, -50f);
        topRt.offsetMax = new Vector2(-16f, -4f);

        var hlg = topInfoGo.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(4, 4, 4, 4);
        hlg.spacing = 12f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;

        var sumGo = CreateUiObject("SummaryWrap", topInfoGo.transform);
        AddLayoutElement(sumGo, flexW: 1f);
        _wallSummaryText = CreateText("Txt", sumGo.transform, "全部英雄  |  共 0 张  |  点击任意卡牌检视历史版本", 14.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(_wallSummaryText.gameObject);
        _wallSummaryText.textWrappingMode = TextWrappingModes.NoWrap;
        _wallSummaryText.overflowMode = TextOverflowModes.Ellipsis;
        _wallSummaryText.raycastTarget = false;

        _enabledDrawerBtn = CreateCompactNativeButton(
            "EnabledListBtn",
            topInfoGo.transform,
            "已启用 0 张",
            128f,
            out _enabledDrawerBtnBg,
            out _,
            out _enabledDrawerBtnText,
            () => ToggleDrawer(isPreset: false));

        // 顶条下方淡金装饰分割线
        var divGo = CreateUiObject("WallHeaderDivider", _cardWallRoot);
        var divRt = divGo.GetComponent<RectTransform>();
        divRt.anchorMin = new Vector2(0f, 1f);
        divRt.anchorMax = new Vector2(1f, 1f);
        divRt.pivot = new Vector2(0.5f, 1f);
        divRt.offsetMin = new Vector2(16f, -54f);
        divRt.offsetMax = new Vector2(-16f, -50f);
        var divImg = divGo.AddComponent<Image>();
        divImg.raycastTarget = false;
        RegisterSkinnedDivider(divImg, 0.55f);

        // 主体：全权托管给纯净真卡虚拟化陈列墙
        var hostGo = CreateUiObject("PureCardWallHost", _cardWallRoot);
        var hostRt = hostGo.GetComponent<RectTransform>();
        hostRt.anchorMin = Vector2.zero;
        hostRt.anchorMax = Vector2.one;
        hostRt.offsetMin = new Vector2(12f, 10f);
        hostRt.offsetMax = new Vector2(-12f, -58f);

        _grid = new HistoricalVirtualizedCardGrid();
        _grid.Initialize(hostRt, _thumbs, _font);
        _grid.OnEntryClicked += OnGridCardClicked;
        _grid.OnEntrySelected += OnGridEntrySelectedFallback;

        // 覆盖态 1：筛选 0 命中空态
        _emptyStateGo = CreateWallStateOverlay("EmptyStateOverlay", hostRt,
            "没有找到符合条件的卡牌", "重置筛选条件", isPrimaryBtn: false, out _, () =>
            {
                PlayNativeClickSfx();
                ResetAllFilters();
            });
        _emptyStateGo.SetActive(false);

        // 覆盖态 2：缺包下载加载中
        _loadingOverlayGo = CreateWallStateOverlay("LoadingPackOverlay", hostRt,
            "正在准备历史版本图鉴资料，请稍候...", null, isPrimaryBtn: false, out _loadingOverlayText, null);
        _loadingOverlayGo.SetActive(false);

        // 覆盖态 3：加载失败重试卡
        _errorOverlayGo = CreateWallStateOverlay("ErrorPackOverlay", hostRt,
            "历史图鉴资料暂时未能就绪，请重试", "重新加载", isPrimaryBtn: true, out _errorOverlayText, () =>
            {
                PlayNativeClickSfx();
                _onRequestRetryPack?.Invoke();
            });
        _errorOverlayGo.SetActive(false);
    }

    private GameObject CreateWallStateOverlay(
        string name,
        Transform parent,
        string defaultMsg,
        string buttonLabel,
        bool isPrimaryBtn,
        out TextMeshProUGUI msgText,
        Action onButtonClick)
    {
        var go = CreateUiObject(name, parent);
        StretchFill(go);

        var cardGo = CreateUiObject("Box", go.transform);
        var cardRt = cardGo.GetComponent<RectTransform>();
        cardRt.anchorMin = new Vector2(0.5f, 0.5f);
        cardRt.anchorMax = new Vector2(0.5f, 0.5f);
        cardRt.pivot = new Vector2(0.5f, 0.5f);
        cardRt.sizeDelta = new Vector2(440f, 152f);

        var bg = cardGo.AddComponent<Image>();
        var frame = CreateFrameOverlay(cardGo.transform, "Frame");
        RegisterSkinnedPanel(bg, frame, BazaarNativeSkin.ColPanelSurface, framePpu: 2.2f);

        var vlg = cardGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(24, 24, 22, 20);
        vlg.spacing = 14f;
        vlg.childAlignment = TextAnchor.MiddleCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = false;
        vlg.childForceExpandWidth = true;

        msgText = CreateText("Msg", cardGo.transform, defaultMsg, 16.5f, FontStyles.Normal, BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
        msgText.GetComponent<RectTransform>().sizeDelta = new Vector2(380f, 48f);
        msgText.textWrappingMode = TextWrappingModes.Normal;

        if (!string.IsNullOrEmpty(buttonLabel))
        {
            var btnWrap = CreateUiObject("BtnWrap", cardGo.transform);
            btnWrap.GetComponent<RectTransform>().sizeDelta = new Vector2(160f, 40f);
            var btnBg = btnWrap.AddComponent<Image>();
            BazaarNativeSkin.ApplyButtonPlate(btnBg, isPrimaryGold: isPrimaryBtn, isSelected: false, ppu: 2.4f);
            CreateGoldBorder(btnWrap.transform, isPrimaryBtn ? BazaarNativeSkin.ColAccentGold : BazaarNativeSkin.ColRuleGold);
            var btnTxt = CreateText("Txt", btnWrap.transform, buttonLabel, 14.5f, FontStyles.Bold,
                isPrimaryBtn ? BazaarNativeSkin.ColInkBright : BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
            StretchFill(btnTxt.gameObject);
            btnTxt.raycastTarget = false;
            var btn = btnWrap.AddComponent<Button>();
            btn.targetGraphic = btnBg;
            if (onButtonClick != null) btn.onClick.AddListener(() => onButtonClick());
        }

        return go;
    }

    // ── UI 搭建 4：半透明通透暗幕检视大舞台（点击任意卡牌浮现）────────────────

    private void BuildInspectionModalOverlay()
    {
        _inspectModalGo = CreateUiObject("InspectionModalRoot", _inspectCanvasRoot);
        StretchFill(_inspectModalGo);
        _inspectModalGroup = _inspectModalGo.AddComponent<CanvasGroup>();
        _inspectModalGroup.alpha = 1f;

        // 半透明通透暗幕（底层五彩实体卡墙隐约可见；点击暗幕空白处直接关闭大舞台）
        var scrimGo = CreateUiObject("TranslucentScrim", _inspectModalGo.transform);
        StretchFill(scrimGo);
        var scrimImg = scrimGo.AddComponent<Image>();
        scrimImg.color = BazaarNativeSkin.ColScrimLight;
        var scrimBtn = scrimGo.AddComponent<Button>();
        scrimBtn.transition = Selectable.Transition.None;
        scrimBtn.onClick.AddListener(() => CloseInspectionModal(playSound: true));

        // 中央大舞台自由容器（不套漆黑重壳！顶部胶片轴与底部操作条精致收框，中段完全通透悬浮）
        var stageFrameGo = CreateUiObject("InspectionStageFrame", _inspectModalGo.transform);
        _inspectStageFrameRect = stageFrameGo.GetComponent<RectTransform>();
        _inspectStageFrameRect.anchorMin = new Vector2(0.085f, 0.045f);
        _inspectStageFrameRect.anchorMax = new Vector2(0.915f, 0.955f);
        _inspectStageFrameRect.offsetMin = Vector2.zero;
        _inspectStageFrameRect.offsetMax = Vector2.zero;

        // 柔和径向暖光晕（衬托真卡与 Tooltip 层次，绝无黑盒感）
        var haloGo = CreateUiObject("WarmAmbientHalo", stageFrameGo.transform);
        var haloRt = haloGo.GetComponent<RectTransform>();
        haloRt.anchorMin = new Vector2(0.05f, 0.14f);
        haloRt.anchorMax = new Vector2(0.95f, 0.88f);
        haloRt.offsetMin = Vector2.zero;
        haloRt.offsetMax = Vector2.zero;
        var haloImg = haloGo.AddComponent<Image>();
        haloImg.sprite = _spriteSoftGlow;
        haloImg.color = new Color(0.16f, 0.11f, 0.07f, 0.56f);
        haloImg.raycastTarget = false;

        var mainCol = stageFrameGo.AddComponent<VerticalLayoutGroup>();
        mainCol.spacing = 10f;
        mainCol.childAlignment = TextAnchor.UpperCenter;
        mainCol.childControlWidth = true;
        mainCol.childControlHeight = true;
        mainCol.childForceExpandWidth = true;
        mainCol.childForceExpandHeight = false;

        BuildModalVersionFilmstripBar(stageFrameGo.transform);
        BuildModalCenterFloatingStage(stageFrameGo.transform);
        BuildModalBottomControlBar(stageFrameGo.transform);

        // 初始化右侧/居中 2D 真卡与脱管原生 Tooltip 舞台
        _stage = new HistoricalPreviewStage();
        _stage.OnHeroIconsHarvested += ApplyHarvestedHeroIcons;
        _stage.Initialize(
            _stageCardSlotRect,
            _stageTooltipViewport,
            _stageTooltipContent,
            _stageTooltipScroll,
            _thumbs,
            _font);

        _inspectModalGo.SetActive(false);
    }

    private void BuildModalVersionFilmstripBar(Transform parent)
    {
        var barGo = CreateUiObject("VersionFilmstripBar", parent);
        AddLayoutElement(barGo, minH: 82f, prefH: 82f, flexH: 0f);

        var bg = barGo.AddComponent<Image>();
        bg.raycastTarget = true; // 点击胶片条不穿透到底层关闭暗幕
        var frame = CreateFrameOverlay(barGo.transform, "Frame");
        RegisterSkinnedPanel(bg, frame, BazaarNativeSkin.ColPanelDark, framePpu: 2.2f);

        var vlg = barGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(14, 14, 8, 8);
        vlg.spacing = 6f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        // 第 1 行：[<] + 横向历史版本胶片轴 + [>] + [对比差异] + [原版关闭圆键]
        var row1 = CreateHorizontalStrip("FilmstripRow1", barGo.transform, 36f, 8f);
        _prevVersionBtn = CreateCompactNativeButton("PrevVerBtn", row1.transform, "<", 34f, out _, out _, out _, () => StepRevision(-1));

        var scrollGo = CreateUiObject("TimelineScroll", row1.transform);
        AddLayoutElement(scrollGo, minW: 180f, flexW: 1f);
        var scrollBg = scrollGo.AddComponent<Image>();
        scrollBg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        scrollBg.type = Image.Type.Sliced;
        scrollBg.color = BazaarNativeSkin.ColInputWell;
        CreateGoldBorder(scrollGo.transform, BazaarNativeSkin.ColRuleGold);

        var vpGo = CreateUiObject("Viewport", scrollGo.transform);
        var vpRt = vpGo.GetComponent<RectTransform>();
        vpRt.anchorMin = Vector2.zero;
        vpRt.anchorMax = Vector2.one;
        vpRt.offsetMin = new Vector2(5f, 3f);
        vpRt.offsetMax = new Vector2(-5f, -3f);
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
        _timelineContent.sizeDelta = Vector2.zero;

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

        _nextVersionBtn = CreateCompactNativeButton("NextVerBtn", row1.transform, ">", 34f, out _, out _, out _, () => StepRevision(+1));

        _compareToggleBtn = CreateCompactNativeButton(
            "CompareToggleBtn",
            row1.transform,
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

        CreateNativeCloseButton(row1.transform, "ModalCloseBtn", 36f, out _modalCloseIconImg, out _modalCloseFallbackTxt, () =>
        {
            CloseInspectionModal(playSound: true);
        });

        // 第 2 行：卡名/版本区间 + 精简改动对比芯片 + 闪卡开关
        var row2 = CreateHorizontalStrip("FilmstripRow2", barGo.transform, 26f, 8f);
        var subGo = CreateUiObject("StageSubtitle", row2.transform);
        AddLayoutElement(subGo, minW: 200f, prefW: 340f, flexW: 0.6f);
        _stageSubtitleText = CreateText("Txt", subGo.transform, "", 13.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(_stageSubtitleText.gameObject);
        _stageSubtitleText.overflowMode = TextOverflowModes.Ellipsis;
        _stageSubtitleText.textWrappingMode = TextWrappingModes.NoWrap;
        _stageSubtitleText.raycastTarget = false;

        var chipsRowGo = CreateUiObject("InlineDiffChips", row2.transform);
        AddLayoutElement(chipsRowGo, minW: 160f, flexW: 1f);
        _diffChipsRowRoot = chipsRowGo.GetComponent<RectTransform>();
        var cHlg = chipsRowGo.AddComponent<HorizontalLayoutGroup>();
        cHlg.spacing = 6f;
        cHlg.childAlignment = TextAnchor.MiddleRight;
        cHlg.childControlWidth = true;
        cHlg.childControlHeight = false;
        cHlg.childForceExpandWidth = false;
        cHlg.childForceExpandHeight = false;

        _foilToggleSlot = CreateFixedPillSlot("FoilBtn", row2.transform, "foil", "闪卡: 关", 78f, () =>
        {
            PlayNativeClickSfx();
            _isFoil = !_isFoil;
            if (_foilToggleSlot?.LabelText != null)
            {
                _foilToggleSlot.LabelText.text = _isFoil ? "闪卡: 开" : "闪卡: 关";
            }
            UpdatePillActive(_foilToggleSlot, _isFoil);
            RenderCurrentStageSelection();
        });
    }

    private void BuildModalCenterFloatingStage(Transform parent)
    {
        var centerGo = CreateUiObject("CenterFloatingStage", parent);
        AddLayoutElement(centerGo, minH: 360f, prefH: 560f, flexH: 1f);

        // ── 模式 A：完全通透无黑盒的真卡 + 原版 CardTooltipController 悬浮舞台 ──
        _previewModeRoot = CreateUiObject("PreviewModeRoot", centerGo.transform);
        StretchFill(_previewModeRoot);

        // 左侧 44%：无黑盒透明展台，原版 2D 放大实体卡直接悬浮于暖暗幕光晕上
        var cardWellGo = CreateUiObject("FloatingCardSlot", _previewModeRoot.transform);
        var cardWellRt = cardWellGo.GetComponent<RectTransform>();
        cardWellRt.anchorMin = new Vector2(0f, 0f);
        cardWellRt.anchorMax = new Vector2(0.44f, 1f);
        cardWellRt.offsetMin = Vector2.zero;
        cardWellRt.offsetMax = new Vector2(-8f, 0f);

        var cardSlotGo = CreateUiObject("CardPreviewSlot", cardWellGo.transform);
        _stageCardSlotRect = cardSlotGo.GetComponent<RectTransform>();
        _stageCardSlotRect.anchorMin = new Vector2(0.03f, 0.03f);
        _stageCardSlotRect.anchorMax = new Vector2(0.97f, 0.97f);
        _stageCardSlotRect.offsetMin = Vector2.zero;
        _stageCardSlotRect.offsetMax = Vector2.zero;

        // 右侧 56%：无黑盒透明滚动视口，原版 CardTooltipController 直接悬浮呈现
        var tipWellGo = CreateUiObject("FloatingTooltipWell", _previewModeRoot.transform);
        var tipWellRt = tipWellGo.GetComponent<RectTransform>();
        tipWellRt.anchorMin = new Vector2(0.44f, 0f);
        tipWellRt.anchorMax = new Vector2(1f, 1f);
        tipWellRt.offsetMin = new Vector2(8f, 0f);
        tipWellRt.offsetMax = Vector2.zero;

        var tipVpGo = CreateUiObject("Viewport", tipWellGo.transform);
        _stageTooltipViewport = tipVpGo.GetComponent<RectTransform>();
        _stageTooltipViewport.anchorMin = Vector2.zero;
        _stageTooltipViewport.anchorMax = Vector2.one;
        _stageTooltipViewport.offsetMin = new Vector2(4f, 4f);
        _stageTooltipViewport.offsetMax = new Vector2(-4f, -4f);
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
        _stageTooltipContent.sizeDelta = new Vector2(0f, 520f);
        // 严禁挂载 VerticalLayoutGroup/ContentSizeFitter，以免压扁脱管原生 Tooltip

        _stageTooltipScroll = tipWellGo.AddComponent<ScrollRect>();
        _stageTooltipScroll.viewport = _stageTooltipViewport;
        _stageTooltipScroll.content = _stageTooltipContent;
        _stageTooltipScroll.horizontal = false;
        _stageTooltipScroll.vertical = true;
        _stageTooltipScroll.movementType = ScrollRect.MovementType.Clamped;
        _stageTooltipScroll.scrollSensitivity = 36f;

        // ── 模式 B：暖棕羊皮纸红绿并排差异对比视图 ────────────────────────────
        BuildCompareModeArea(centerGo.transform);
    }

    private void BuildCompareModeArea(Transform parent)
    {
        _compareModeRoot = CreateUiObject("CompareModeRoot", parent);
        StretchFill(_compareModeRoot);

        var bg = _compareModeRoot.AddComponent<Image>();
        bg.raycastTarget = true;
        var frame = CreateFrameOverlay(_compareModeRoot.transform, "Frame");
        RegisterSkinnedPanel(bg, frame, BazaarNativeSkin.ColPanelDark, framePpu: 2.2f);

        var vlg = _compareModeRoot.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(16, 16, 12, 12);
        vlg.spacing = 8f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var hdrGo = CreateUiObject("CompareHeader", _compareModeRoot.transform);
        AddLayoutElement(hdrGo, minH: 26f, prefH: 26f, flexH: 0f);
        _compareHeaderText = CreateText("Txt", hdrGo.transform, "历史版本对比", 16.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        StretchFill(_compareHeaderText.gameObject);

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

        _compareSameNoticeGo = CreateUiObject("SameVersionNotice", _compareModeRoot.transform);
        AddLayoutElement(_compareSameNoticeGo, minH: 32f, prefH: 32f, flexH: 0f);
        var noticeBg = _compareSameNoticeGo.AddComponent<Image>();
        noticeBg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        noticeBg.type = Image.Type.Sliced;
        noticeBg.color = ColDiffChangedBg;
        var noticeTxt = CreateText("Txt", _compareSameNoticeGo.transform,
            "当前查看的即为最新版本，切换上方其他历史版本可查看红绿差异对比", 13.5f, FontStyles.Normal, ColDiffChangedText, TextAlignmentOptions.Center);
        StretchFill(noticeTxt.gameObject);
        _compareSameNoticeGo.SetActive(false);

        var colsGo = CreateUiObject("CompareColumns", _compareModeRoot.transform);
        AddLayoutElement(colsGo, minH: 200f, flexH: 1f);
        var colsHlg = colsGo.AddComponent<HorizontalLayoutGroup>();
        colsHlg.spacing = 12f;
        colsHlg.childAlignment = TextAnchor.UpperCenter;
        colsHlg.childControlWidth = true;
        colsHlg.childControlHeight = true;
        colsHlg.childForceExpandWidth = true;
        colsHlg.childForceExpandHeight = true;

        BuildSingleCompareColumn(colsGo.transform, "HistoryCol", "历史版本", ColDiffChangedText,
            out _compareHistoryTitleText, out _compareHistoryScroll, out _compareHistoryContent);
        BuildSingleCompareColumn(colsGo.transform, "CurrentCol", "当前版本", BazaarNativeSkin.ColEnabledText,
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
        colBg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        colBg.type = Image.Type.Sliced;
        colBg.color = BazaarNativeSkin.ColInputWell;
        CreateGoldBorder(colGo.transform, BazaarNativeSkin.ColRuleGold);

        var vlg = colGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(10, 10, 10, 10);
        vlg.spacing = 6f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var titleGo = CreateUiObject("ColTitle", colGo.transform);
        AddLayoutElement(titleGo, minH: 24f, prefH: 24f, flexH: 0f);
        titleText = CreateText("Txt", titleGo.transform, defaultTitle, 15f, FontStyles.Bold, titleColor, TextAlignmentOptions.MidlineLeft);
        StretchFill(titleText.gameObject);

        var scrollGo = CreateUiObject("Scroll", colGo.transform);
        AddLayoutElement(scrollGo, minH: 140f, flexH: 1f);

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

    private void BuildModalBottomControlBar(Transform parent)
    {
        var barGo = CreateUiObject("ModalBottomBar", parent);
        AddLayoutElement(barGo, minH: 124f, prefH: 124f, flexH: 0f);

        var bg = barGo.AddComponent<Image>();
        bg.raycastTarget = true;
        var frame = CreateFrameOverlay(barGo.transform, "Frame");
        RegisterSkinnedPanel(bg, frame, BazaarNativeSkin.ColPanelDark, framePpu: 2.2f);

        var vlg = barGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(14, 14, 10, 10);
        vlg.spacing = 7f;
        vlg.childAlignment = TextAnchor.UpperCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        // 上排（满宽行）：「附魔预览（仅看效果）」整行铺开全部 14 枚紧凑胶囊，1080p 下 100% 同屏可见、0 截断（窄屏可横向滚）
        var enchRow = CreateHorizontalStrip("EnchantPreviewRow", barGo.transform, 38f, 10f);

        var enchLbl = CreateText("EnchLbl", enchRow.transform, "附魔预览（仅看效果）", 13f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        enchLbl.textWrappingMode = TextWrappingModes.NoWrap;
        AddLayoutElement(enchLbl.gameObject, minW: 138f, prefW: 140f, flexW: 0f);

        var enchArea = CreateUiObject("EnchantArea", enchRow.transform);
        AddLayoutElement(enchArea, minW: 240f, flexW: 1f);

        _enchantScrollGo = CreateUiObject("EnchantScroll", enchArea.transform);
        StretchFill(_enchantScrollGo);
        var eVp = CreateUiObject("Viewport", _enchantScrollGo.transform);
        var eVpRt = StretchFill(eVp);
        eVp.AddComponent<RectMask2D>();
        var eVpImg = eVp.AddComponent<Image>();
        eVpImg.color = Color.clear;
        eVpImg.raycastTarget = true;

        var eContent = CreateUiObject("Content", eVp.transform);
        _enchantScrollContent = eContent.GetComponent<RectTransform>();
        _enchantScrollContent.anchorMin = new Vector2(0f, 0f);
        _enchantScrollContent.anchorMax = new Vector2(0f, 1f);
        _enchantScrollContent.pivot = new Vector2(0f, 0.5f);
        _enchantScrollContent.anchoredPosition = Vector2.zero;
        _enchantScrollContent.sizeDelta = Vector2.zero;

        var eHlg = eContent.AddComponent<HorizontalLayoutGroup>();
        eHlg.spacing = 5f;
        eHlg.padding = new RectOffset(2, 6, 3, 3);
        eHlg.childAlignment = TextAnchor.MiddleLeft;
        eHlg.childControlWidth = true;
        eHlg.childControlHeight = true;
        eHlg.childForceExpandWidth = false;
        eHlg.childForceExpandHeight = true;

        var eCsf = eContent.AddComponent<ContentSizeFitter>();
        eCsf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;

        var eSr = _enchantScrollGo.AddComponent<ScrollRect>();
        eSr.viewport = eVpRt;
        eSr.content = _enchantScrollContent;
        eSr.horizontal = true;
        eSr.vertical = false;
        eSr.movementType = ScrollRect.MovementType.Clamped;
        eSr.scrollSensitivity = 32f;

        for (int i = 0; i < EnchantOrder.Length; i++)
        {
            _enchantSlots.Add(CreateEnchantChip(_enchantScrollContent, EnchantOrder[i]));
        }

        _skillNoEnchantNoticeGo = CreateUiObject("SkillNoEnchantNotice", enchArea.transform);
        StretchFill(_skillNoEnchantNoticeGo);
        var snTxt = CreateText("Txt", _skillNoEnchantNoticeGo.transform, "技能卡不可附魔", 13.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        StretchFill(snTxt.gameObject);
        _skillNoEnchantNoticeGo.SetActive(false);

        CreateNativeDivider(barGo.transform, height: 6f, alpha: 0.62f);

        // 下排：左侧「品阶预览」5 阶原版宝石 + 竖隔线 + 中部状态说明 + 右侧整屏唯一鎏金主按钮
        var actionRow = CreateHorizontalStrip("TierAndActionRow", barGo.transform, 46f, 10f);

        var tierLbl = CreateText("TierLbl", actionRow.transform, "品阶预览", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        tierLbl.textWrappingMode = TextWrappingModes.NoWrap;
        AddLayoutElement(tierLbl.gameObject, minW: 64f, prefW: 64f, flexW: 0f);

        for (int i = 0; i < AllTiers.Length; i++)
        {
            _tierSlots.Add(CreateTierButtonSlot(actionRow.transform, AllTiers[i]));
        }

        // 古铜金细竖隔线
        var vSep = CreateUiObject("VSep", actionRow.transform);
        AddLayoutElement(vSep, minW: 1f, prefW: 1f, flexW: 0f);
        var vSepImg = vSep.AddComponent<Image>();
        vSepImg.color = BazaarNativeSkin.ColRuleGold;
        vSepImg.raycastTarget = false;

        var infoGo = CreateUiObject("StatusInfo", actionRow.transform);
        AddLayoutElement(infoGo, minW: 160f, flexW: 1f);
        var infoVlg = infoGo.AddComponent<VerticalLayoutGroup>();
        infoVlg.spacing = 2f;
        infoVlg.childAlignment = TextAnchor.MiddleLeft;
        infoVlg.childControlWidth = true;
        infoVlg.childControlHeight = true;

        _applyStatusMainText = CreateText("MainStatus", infoGo.transform, "当前使用最新版本", 15f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(_applyStatusMainText.gameObject, prefH: 22f);
        _applyStatusMainText.textWrappingMode = TextWrappingModes.NoWrap;
        _applyStatusMainText.overflowMode = TextOverflowModes.Ellipsis;

        _applyStatusSubText = CreateText("SubStatus", infoGo.transform, "配置自动保存，下局开战生效", 12.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(_applyStatusSubText.gameObject, prefH: 18f);
        _applyStatusSubText.textWrappingMode = TextWrappingModes.NoWrap;
        _applyStatusSubText.overflowMode = TextOverflowModes.Ellipsis;

        // 整屏唯一鎏金主按钮
        var btnGo = CreateUiObject("PrimaryGoldActionBtn", actionRow.transform);
        AddLayoutElement(btnGo, minW: 236f, prefW: 268f, flexW: 0f);
        _primaryActionBg = btnGo.AddComponent<Image>();
        BazaarNativeSkin.ApplyButtonPlate(_primaryActionBg, isPrimaryGold: true, isSelected: false, ppu: 2.2f);
        _primaryActionBorder = CreateGoldBorder(btnGo.transform, BazaarNativeSkin.ColAccentGold);

        _primaryActionText = CreateText("Label", btnGo.transform, "当前版生效中", 16f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.Center);
        StretchFill(_primaryActionText.gameObject);
        _primaryActionText.raycastTarget = false;

        _primaryActionBtn = btnGo.AddComponent<Button>();
        _primaryActionBtn.targetGraphic = _primaryActionBg;
        _primaryActionBtn.onClick.AddListener(OnPrimaryActionClicked);
    }

    private TierButtonSlot CreateTierButtonSlot(Transform parent, ETier tier)
    {
        Color tc = BazaarNativeSkin.GetTierColor((int)tier);
        string display = HistoricalPreviewStage.GetTierDisplayZh(tier);

        var go = CreateUiObject("Tier_" + tier, parent);
        AddLayoutElement(go, minW: 66f, prefW: 70f, flexW: 0f);

        var bg = go.AddComponent<Image>();
        BazaarNativeSkin.ApplyButtonPlate(bg, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
        var borderImg = CreateGoldBorder(go.transform, new Color(tc.r, tc.g, tc.b, 0.45f));

        var innerHlg = go.AddComponent<HorizontalLayoutGroup>();
        innerHlg.padding = new RectOffset(7, 7, 4, 4);
        innerHlg.spacing = 5f;
        innerHlg.childAlignment = TextAnchor.MiddleCenter;
        innerHlg.childControlWidth = false;
        innerHlg.childControlHeight = false;

        var gemGo = CreateUiObject("Gem", go.transform);
        gemGo.GetComponent<RectTransform>().sizeDelta = new Vector2(9f, 9f);
        var gemImg = gemGo.AddComponent<Image>();
        gemImg.sprite = _spriteCircle;
        gemImg.color = tc;
        gemImg.raycastTarget = false;

        var txt = CreateText("Label", go.transform, display, 13.5f, FontStyles.Bold, BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
        txt.GetComponent<RectTransform>().sizeDelta = new Vector2(36f, 22f);
        txt.raycastTarget = false;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        ETier captured = tier;
        btn.onClick.AddListener(() => SelectTier(captured, playSound: true));

        return new TierButtonSlot
        {
            Tier = tier,
            Button = btn,
            BgImage = bg,
            BorderImage = borderImg,
            GemDot = gemImg,
            LabelText = txt,
        };
    }

    private EnchantChipSlot CreateEnchantChip(Transform parent, EnchantChipSpec spec)
    {
        bool isThreeChar = !string.IsNullOrEmpty(spec.DisplayZh) && spec.DisplayZh.Length >= 3;
        float w = isThreeChar ? 78f : 64f;
        var go = CreateUiObject("Ench_" + (spec.Type.HasValue ? spec.Key : "None"), parent);
        AddLayoutElement(go, minW: w, prefW: w, flexW: 0f);

        var bg = go.AddComponent<Image>();
        BazaarNativeSkin.ApplyButtonPlate(bg, isPrimaryGold: false, isSelected: false, ppu: 2.6f);
        var borderImg = CreateGoldBorder(go.transform, new Color(spec.AccentColor.r, spec.AccentColor.g, spec.AccentColor.b, 0.42f));

        var hlg = go.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(6, 6, 3, 3);
        hlg.spacing = 4f;
        hlg.childAlignment = TextAnchor.MiddleCenter;
        hlg.childControlWidth = false;
        hlg.childControlHeight = false;

        var dotGo = CreateUiObject("Dot", go.transform);
        dotGo.GetComponent<RectTransform>().sizeDelta = new Vector2(8f, 8f);
        var dotImg = dotGo.AddComponent<Image>();
        dotImg.sprite = _spriteCircle;
        dotImg.color = spec.AccentColor;
        dotImg.raycastTarget = false;

        var txt = CreateText("Label", go.transform, spec.DisplayZh, 12.5f, FontStyles.Normal, BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
        txt.GetComponent<RectTransform>().sizeDelta = new Vector2(isThreeChar ? 48f : 36f, 22f);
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

    // ── UI 搭建 5：暖棕金边双抽屉 + 顶部 Toast 横幅 ───────────────────────────

    private void BuildOverlayDrawersAndToast()
    {
        _drawerBackdropGo = CreateUiObject("DrawerBackdrop", _overlayRoot);
        StretchFill(_drawerBackdropGo);
        var bdImg = _drawerBackdropGo.AddComponent<Image>();
        bdImg.color = new Color(0.03f, 0.02f, 0.015f, 0.48f);
        var bdBtn = _drawerBackdropGo.AddComponent<Button>();
        bdBtn.transition = Selectable.Transition.None;
        bdBtn.onClick.AddListener(() =>
        {
            PlayNativeClickSfx();
            CloseDrawers();
        });
        _drawerBackdropGo.SetActive(false);

        // 抽屉 A：一键套用历史大版本（停靠左栏旁）
        _presetDrawerGo = CreateUiObject("PresetDrawer", _overlayRoot);
        var prRt = _presetDrawerGo.GetComponent<RectTransform>();
        prRt.anchorMin = new Vector2(0.22f, 0.5f);
        prRt.anchorMax = new Vector2(0.22f, 0.5f);
        prRt.pivot = new Vector2(0f, 0.5f);
        prRt.anchoredPosition = new Vector2(18f, 0f);
        prRt.sizeDelta = new Vector2(400f, 560f);
        StyleDrawerFrame(_presetDrawerGo);

        var pVlg = _presetDrawerGo.AddComponent<VerticalLayoutGroup>();
        pVlg.padding = new RectOffset(16, 16, 14, 14);
        pVlg.spacing = 8f;
        pVlg.childAlignment = TextAnchor.UpperCenter;
        pVlg.childControlWidth = true;
        pVlg.childControlHeight = true;
        pVlg.childForceExpandWidth = true;
        pVlg.childForceExpandHeight = false;

        var pHdr = CreateHorizontalStrip("Header", _presetDrawerGo.transform, 32f, 8f);
        var pTitleTxt = CreateText("Title", pHdr.transform, "选择历史大版本", 16.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(pTitleTxt.gameObject, flexW: 1f);
        CreateCompactNativeButton("RestoreAllPresetBtn", pHdr.transform, "恢复全部当前版", 118f, out _, out _, out _, () =>
        {
            PlayNativeClickSfx();
            _store.ClearAllSelections();
            CloseDrawers();
        });
        CreateNativeDivider(_presetDrawerGo.transform, height: 6f);
        _presetListContent = CreateDrawerScrollList(_presetDrawerGo.transform);
        _presetDrawerGo.SetActive(false);

        // 抽屉 B：已启用历史卡清单（停靠右上角）
        _enabledDrawerGo = CreateUiObject("EnabledListDrawer", _overlayRoot);
        var enRt = _enabledDrawerGo.GetComponent<RectTransform>();
        enRt.anchorMin = new Vector2(1f, 1f);
        enRt.anchorMax = new Vector2(1f, 1f);
        enRt.pivot = new Vector2(1f, 1f);
        enRt.anchoredPosition = new Vector2(-28f, -74f);
        enRt.sizeDelta = new Vector2(420f, 540f);
        StyleDrawerFrame(_enabledDrawerGo);

        var eVlg = _enabledDrawerGo.AddComponent<VerticalLayoutGroup>();
        eVlg.padding = new RectOffset(16, 16, 14, 14);
        eVlg.spacing = 8f;
        eVlg.childAlignment = TextAnchor.UpperCenter;
        eVlg.childControlWidth = true;
        eVlg.childControlHeight = true;
        eVlg.childForceExpandWidth = true;
        eVlg.childForceExpandHeight = false;

        var eHdr = CreateHorizontalStrip("Header", _enabledDrawerGo.transform, 32f, 8f);
        _enabledDrawerHeaderText = CreateText("Title", eHdr.transform, "已启用历史版本 (0)", 16.5f, FontStyles.Bold, BazaarNativeSkin.ColEnabledText, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(_enabledDrawerHeaderText.gameObject, flexW: 1f);
        CreateCompactNativeButton("ClearAllEnabledBtn", eHdr.transform, "全部恢复当前版", 118f, out _, out _, out _, () =>
        {
            PlayNativeClickSfx();
            _store.ClearAllSelections();
            RebuildEnabledDrawerItems();
        });
        CreateNativeDivider(_enabledDrawerGo.transform, height: 6f);
        _enabledListContent = CreateDrawerScrollList(_enabledDrawerGo.transform);
        _enabledDrawerGo.SetActive(false);

        // 顶部居中 Toast 横幅（缺包报错/热切反馈绝不静默吞错）
        _toastBannerGo = CreateUiObject("ToastBanner", _overlayRoot);
        var tRt = _toastBannerGo.GetComponent<RectTransform>();
        tRt.anchorMin = new Vector2(0.5f, 1f);
        tRt.anchorMax = new Vector2(0.5f, 1f);
        tRt.pivot = new Vector2(0.5f, 1f);
        tRt.anchoredPosition = new Vector2(0f, -20f);
        tRt.sizeDelta = new Vector2(540f, 44f);
        _toastBannerGroup = _toastBannerGo.AddComponent<CanvasGroup>();
        _toastBannerGroup.blocksRaycasts = false;
        _toastBannerBg = _toastBannerGo.AddComponent<Image>();
        _toastBannerBg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        _toastBannerBg.type = Image.Type.Sliced;
        _toastBannerBg.color = BazaarNativeSkin.ColPanelSurface;
        _toastBannerBorder = CreateGoldBorder(_toastBannerGo.transform, BazaarNativeSkin.ColAccentGold);
        _toastBannerText = CreateText("Txt", _toastBannerGo.transform, "", 14.5f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.Center);
        var ttRt = StretchFill(_toastBannerText.gameObject);
        ttRt.offsetMin = new Vector2(14f, 4f);
        ttRt.offsetMax = new Vector2(-14f, -4f);
        _toastBannerText.raycastTarget = false;
        _toastBannerGo.SetActive(false);
    }

    private void StyleDrawerFrame(GameObject drawerGo)
    {
        var bg = drawerGo.AddComponent<Image>();
        bg.raycastTarget = true;
        var frame = CreateFrameOverlay(drawerGo.transform, "Frame");
        RegisterSkinnedPanel(bg, frame, BazaarNativeSkin.ColPanelSurface, framePpu: 2.2f);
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

    // ── 核心交互：检索防抖、点卡弹通透大舞台、版本/品阶/附魔/对比切换 ──────────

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
            if (_searchClearBtnGo != null) _searchClearBtnGo.SetActive(!string.IsNullOrEmpty(value));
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

    private void ApplyFilterAndRefreshGrid(bool preserveCurrentSelection)
    {
        var entries = _store.Entries ?? Array.Empty<CardSearchEntry>();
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

        UpdateWallHeaderSummary();
        if (_emptyStateGo != null)
        {
            _emptyStateGo.SetActive(_store.IsLoaded && !_isPackDownloading && _filteredCount == 0);
        }

        bool keepExisting = preserveCurrentSelection
            && !string.IsNullOrEmpty(_selectedTemplateId)
            && IsTemplateInCurrentFiltered(_selectedTemplateId);
        if (!keepExisting && _filteredCount > 0)
        {
            int firstIdx = _filteredIndices[0];
            if (firstIdx >= 0 && firstIdx < entries.Length)
            {
                _selectedTemplateId = entries[firstIdx].TemplateId;
            }
        }

        _grid?.SetFilteredData(entries, _filteredIndices, _filteredCount, _store.IsEnabled, _selectedTemplateId);
    }

    private void UpdateWallHeaderSummary()
    {
        int total = _store.Entries?.Length ?? 0;
        if (_railSubtitleText != null)
        {
            _railSubtitleText.text = total > 0 ? $"收录 {total} 张  |  筛选命中 {_filteredCount} 张" : "1.0.0+ 全版本卡库";
        }
        if (_wallSummaryText != null)
        {
            string heroName = _heroMask == 0u ? "全部英雄" : GetCurrentHeroDisplayName();
            string presetHint = !string.IsNullOrWhiteSpace(_store.ActivePresetId)
                ? $"  |  当前预设 {_store.ActivePresetId}"
                : string.Empty;
            _wallSummaryText.text = $"{heroName}  |  共 {_filteredCount} 张{presetHint}  |  点击卡牌检视历史版本";
        }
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

    private void OnGridCardClicked(int rawEntryIndex, Rect _)
    {
        _lastClickHandledFrame = Time.frameCount;
        PlayNativeClickSfx();
        SelectEntryByRawIndex(rawEntryIndex, openModal: true);
    }

    private void OnGridEntrySelectedFallback(int rawEntryIndex)
    {
        if (Time.frameCount == _lastClickHandledFrame) return;
        PlayNativeClickSfx();
        SelectEntryByRawIndex(rawEntryIndex, openModal: true);
    }

    private void SelectEntryByRawIndex(int rawEntryIndex, bool openModal)
    {
        var entries = _store.Entries;
        if (entries == null || rawEntryIndex < 0 || rawEntryIndex >= entries.Length) return;

        string tid = entries[rawEntryIndex].TemplateId;
        if (string.IsNullOrEmpty(tid)) return;

        _selectedTemplateId = tid;
        _grid?.RefreshVisualStates(_store.IsEnabled, _selectedTemplateId);

        if (openModal)
        {
            OpenInspectionModalForTemplate(tid, preserveRevision: false);
        }
    }

    private void OpenInspectionModalForTemplate(string templateId, bool preserveRevision)
    {
        if (string.IsNullOrEmpty(templateId) || _inspectModalGo == null) return;

        CloseDrawers();
        bool wasClosed = !_isInspectModalOpen || !_inspectModalGo.activeSelf;
        _isInspectModalOpen = true;
        _inspectModalGo.SetActive(true);
        SyncGridInputBlockState();

        if (wasClosed)
        {
            PlayInspectOpenAnimation();
        }

        LoadAndRenderCard(templateId, preserveRevision);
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
        if (tier < HistoricalPreviewStage.ParseTier(rev.StartingTier)) return;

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

        if (_isCompareMode) RebuildCompareDiffPanels();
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
        return _currentDetail.Revisions[Mathf.Clamp(_selectedRevisionIndex, 0, _currentDetail.Revisions.Count - 1)];
    }

    private static ETier EnsureTierValidForRevision(ETier current, HistoricalRevisionDto rev, bool resetToStarting)
    {
        ETier start = HistoricalPreviewStage.ParseTier(rev?.StartingTier);
        return (resetToStarting || current < start) ? start : current;
    }

    private static bool RevisionHasEnchantment(HistoricalRevisionDto rev, EEnchantmentType enchant)
        => rev?.Enchantments != null && rev.Enchantments.ContainsKey(enchant.ToString());

    // ── 大舞台控件刷新：胶片轴 / 副标题 / 品阶 / 附魔 / Diff / 唯一鎏金主按钮 ──

    private void RebuildTimelinePills()
    {
        for (int i = 0; i < _timelineSlots.Count; i++)
        {
            if (_timelineSlots[i].RootGo != null) UnityEngine.Object.Destroy(_timelineSlots[i].RootGo);
        }
        _timelineSlots.Clear();

        if (_currentDetail?.Revisions == null || _timelineContent == null) return;
        var revs = _currentDetail.Revisions;

        for (int i = 0; i < revs.Count; i++)
        {
            var rev = revs[i];
            int capturedIdx = i;

            var go = CreateUiObject("Ver_" + i, _timelineContent);
            string tagText = FormatTimelineLabel(rev);
            float estW = 24f;
            for (int c = 0; c < tagText.Length; c++) estW += tagText[c] > 127 ? 14f : 8.2f;
            float pillW = Mathf.Clamp(estW, 66f, 158f);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(pillW, 28f);
            AddLayoutElement(go, minW: pillW, prefW: pillW, flexW: 0f);

            var bg = go.AddComponent<Image>();
            BazaarNativeSkin.ApplyButtonPlate(bg, isPrimaryGold: false, isSelected: false, ppu: 2.6f);
            var borderImg = CreateGoldBorder(go.transform, BazaarNativeSkin.ColRuleGold);

            var lbl = CreateText("Label", go.transform, tagText, 13f, FontStyles.Bold, BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
            StretchFill(lbl.gameObject);
            lbl.raycastTarget = false;

            var dotGo = CreateUiObject("EnabledDot", go.transform);
            var dotRt = dotGo.GetComponent<RectTransform>();
            dotRt.anchorMin = new Vector2(1f, 1f);
            dotRt.anchorMax = new Vector2(1f, 1f);
            dotRt.pivot = new Vector2(1f, 1f);
            dotRt.anchoredPosition = new Vector2(-4f, -4f);
            dotRt.sizeDelta = new Vector2(7f, 7f);
            var dotImg = dotGo.AddComponent<Image>();
            dotImg.sprite = _spriteCircle;
            dotImg.color = BazaarNativeSkin.ColEnabledText;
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
        if (rev.IsCurrent) return tag.Contains("当前") ? tag : (tag + " 当前");
        if (rev.IsRework) return tag.Contains("重做") ? tag : (tag + " 重做");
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
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: true, ppu: 2.6f);
                if (isEnabled) slot.BgImage.color = BazaarNativeSkin.ColEnabledBg;
                slot.BorderImage.color = isEnabled ? BazaarNativeSkin.ColEnabledText : BazaarNativeSkin.ColAccentGold;
                slot.LabelText.color = isEnabled ? BazaarNativeSkin.ColEnabledText : BazaarNativeSkin.ColInkBright;
            }
            else if (isEnabled)
            {
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: false, ppu: 2.6f);
                slot.BgImage.color = BazaarNativeSkin.ColEnabledBg;
                slot.BorderImage.color = BazaarNativeSkin.ColEnabledText;
                slot.LabelText.color = BazaarNativeSkin.ColEnabledText;
            }
            else
            {
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: false, ppu: 2.6f);
                slot.BorderImage.color = new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.40f);
                slot.LabelText.color = BazaarNativeSkin.ColInkMuted;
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
            Color tc = BazaarNativeSkin.GetTierColor((int)slot.Tier);

            slot.Button.interactable = allowed;
            if (!allowed)
            {
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
                slot.BgImage.color = new Color(0.11f, 0.085f, 0.065f, 0.50f);
                slot.BorderImage.color = new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.18f);
                slot.GemDot.color = new Color(tc.r, tc.g, tc.b, 0.25f);
                slot.LabelText.color = new Color(BazaarNativeSkin.ColInkMuted.r, BazaarNativeSkin.ColInkMuted.g, BazaarNativeSkin.ColInkMuted.b, 0.45f);
            }
            else if (selected)
            {
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: true, ppu: 2.4f);
                slot.BgImage.color = new Color(tc.r * 0.34f + 0.08f, tc.g * 0.28f + 0.06f, tc.b * 0.22f + 0.04f, 1f);
                slot.BorderImage.color = tc;
                slot.GemDot.color = tc;
                slot.LabelText.color = BazaarNativeSkin.ColInkBright;
            }
            else
            {
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
                slot.BorderImage.color = new Color(tc.r, tc.g, tc.b, 0.45f);
                slot.GemDot.color = tc;
                slot.LabelText.color = BazaarNativeSkin.ColInk;
            }
        }
    }

    private void UpdateEnchantmentVisuals()
    {
        bool isSkill = _currentDetail != null && _currentDetail.CardType == 1;
        if (_enchantScrollGo != null) _enchantScrollGo.SetActive(!isSkill);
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
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: true, ppu: 2.6f);
                slot.BgImage.color = new Color(ac.r * 0.30f + 0.08f, ac.g * 0.26f + 0.06f, ac.b * 0.24f + 0.05f, 1f);
                slot.BorderImage.color = ac;
                slot.LabelText.color = BazaarNativeSkin.ColInkBright;
            }
            else
            {
                BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: false, ppu: 2.6f);
                slot.BorderImage.color = new Color(ac.r, ac.g, ac.b, 0.36f);
                slot.LabelText.color = BazaarNativeSkin.ColInk;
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
            var txt = CreateText("NoDiff", _diffChipsRowRoot, msg, 12.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineRight);
            AddLayoutElement(txt.gameObject, prefW: 220f, prefH: 22f);
            return;
        }

        int shown = Mathf.Min(3, rev.DiffSummary.Count);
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

        float estW = 18f;
        for (int i = 0; i < text.Length; i++) estW += text[i] > 127 ? 13.5f : 7.8f;
        float w = Mathf.Clamp(estW, 70f, 224f);

        var chipGo = CreateUiObject("DiffChip", parent);
        chipGo.GetComponent<RectTransform>().sizeDelta = new Vector2(w, 24f);
        AddLayoutElement(chipGo, minW: w, prefW: w, flexW: 0f, minH: 24f, prefH: 24f, flexH: 0f);

        var bg = chipGo.AddComponent<Image>();
        bg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        bg.type = Image.Type.Sliced;
        bg.color = bgCol;

        var txt = CreateText("Txt", chipGo.transform, text, 12f, FontStyles.Bold, txtCol, TextAlignmentOptions.Center);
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
            _ => (BazaarNativeSkin.ColButtonNormal, BazaarNativeSkin.ColInk),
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
            BazaarNativeSkin.ApplyButtonPlate(_compareToggleBg, isPrimaryGold: false, isSelected: _isCompareMode, ppu: 2.4f);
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

        if (_compareHeaderText != null) _compareHeaderText.text = $"{title}  |  {histHeading}  VS  {currHeading}";
        if (_compareHistoryTitleText != null) _compareHistoryTitleText.text = histHeading;
        if (_compareCurrentTitleText != null) _compareCurrentTitleText.text = currHeading;
        if (_compareSameNoticeGo != null) _compareSameNoticeGo.SetActive(rev.IsCurrent);

        if (_compareSummaryChipsRoot != null && rev.DiffSummary != null)
        {
            int count = Mathf.Min(4, rev.DiffSummary.Count);
            for (int i = 0; i < count; i++) CreateDiffChip(_compareSummaryChipsRoot, rev.DiffSummary[i]);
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

        if (fallbackRev?.Tiers != null && fallbackRev.Tiers.Count > 0)
        {
            if (!fallbackRev.Tiers.TryGetValue(_selectedTier.ToString(), out var tierDto))
            {
                foreach (var kv in fallbackRev.Tiers) { tierDto = kv.Value; break; }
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
            _ => (ColDiffSameBg, BazaarNativeSkin.ColInk, ""),
        };

        var rowGo = CreateUiObject("DiffLine", parent);
        var bg = rowGo.AddComponent<Image>();
        bg.sprite = BazaarNativeSkin.LeatherGroundSprite;
        bg.type = Image.Type.Sliced;
        bg.color = bgCol;

        var vlg = rowGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(10, 10, 6, 6);
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;

        var txt = CreateText("Txt", rowGo.transform, prefix + text, 14f, FontStyles.Normal, txtCol, TextAlignmentOptions.TopLeft);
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
                BazaarNativeSkin.ApplyButtonPlate(_primaryActionBg, isPrimaryGold: true, isSelected: false, ppu: 2.2f);
                _primaryActionBorder.color = BazaarNativeSkin.ColAccentGold;
                _primaryActionText.color = BazaarNativeSkin.ColInkBright;
                _primaryActionText.text = "恢复当前版本";
                if (_applyStatusMainText != null) _applyStatusMainText.text = "该卡已启用其他历史版本";
            }
            else
            {
                _primaryActionBtn.interactable = false;
                BazaarNativeSkin.ApplyButtonPlate(_primaryActionBg, isPrimaryGold: false, isSelected: false, ppu: 2.2f);
                _primaryActionBorder.color = new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.35f);
                _primaryActionText.color = BazaarNativeSkin.ColInkMuted;
                _primaryActionText.text = "当前版生效中";
                if (_applyStatusMainText != null) _applyStatusMainText.text = "当前使用最新版本";
            }
        }
        else if (isViewingEnabled)
        {
            _primaryActionBtn.interactable = true;
            BazaarNativeSkin.ApplyButtonPlate(_primaryActionBg, isPrimaryGold: false, isSelected: true, ppu: 2.2f);
            _primaryActionBg.color = BazaarNativeSkin.ColEnabledBg;
            _primaryActionBorder.color = BazaarNativeSkin.ColEnabledText;
            _primaryActionText.color = BazaarNativeSkin.ColEnabledText;
            _primaryActionText.text = $"已启用 {rev.VersionTag} · 恢复当前版";
            if (_applyStatusMainText != null) _applyStatusMainText.text = $"已启用历史版本 {rev.VersionTag}";
        }
        else
        {
            // 整屏唯一鎏金主按钮
            _primaryActionBtn.interactable = true;
            BazaarNativeSkin.ApplyButtonPlate(_primaryActionBg, isPrimaryGold: true, isSelected: false, ppu: 2.2f);
            _primaryActionBorder.color = BazaarNativeSkin.ColAccentGold;
            _primaryActionText.color = BazaarNativeSkin.ColInkBright;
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
        string hint = null;
        try { hint = _resolveApplyHintText?.Invoke(); } catch { }
        string resolved = string.IsNullOrWhiteSpace(hint) ? "配置自动保存，下局开战生效" : hint;
        if (_applyStatusSubText != null) _applyStatusSubText.text = resolved;
        if (_railHintText != null) _railHintText.text = resolved;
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
        UpdateWallHeaderSummary();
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
            BazaarNativeSkin.ApplyButtonPlate(_enabledDrawerBtnBg, isPrimaryGold: false, isSelected: n > 0, ppu: 2.4f);
            if (n > 0) _enabledDrawerBtnBg.color = BazaarNativeSkin.ColEnabledBg;
        }
        if (_enabledDrawerBtnText != null)
        {
            _enabledDrawerBtnText.color = n > 0 ? BazaarNativeSkin.ColEnabledText : BazaarNativeSkin.ColInk;
        }
        if (_clearAllBtn != null)
        {
            _clearAllBtn.interactable = n > 0;
            if (_clearAllBtnBg != null)
                _clearAllBtnBg.color = n > 0 ? BazaarNativeSkin.ColDangerBg : new Color(0.16f, 0.12f, 0.09f, 0.72f);
            if (_clearAllBtnText != null)
                _clearAllBtnText.color = n > 0 ? BazaarNativeSkin.ColDangerText : BazaarNativeSkin.ColInkMuted;
        }
        if (_presetDrawerBtnText != null)
        {
            _presetDrawerBtnText.text = !string.IsNullOrWhiteSpace(_store.ActivePresetId)
                ? $"当前预设: {_store.ActivePresetId}"
                : "选择历史大版本";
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
        SyncGridInputBlockState();
        UpdateDrawerButtonHighlights();
    }

    private void UpdateDrawerButtonHighlights()
    {
        if (_presetDrawerBtnBg != null)
        {
            bool open = _presetDrawerGo != null && _presetDrawerGo.activeSelf;
            BazaarNativeSkin.ApplyButtonPlate(_presetDrawerBtnBg, isPrimaryGold: false, isSelected: open, ppu: 2.4f);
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
            var empty = CreateText("Empty", _presetListContent, "暂无可用大版本预设", 14f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.Center);
            AddLayoutElement(empty.gameObject, prefH: 40f);
            return;
        }

        string scopeHint = _heroMask == 0u ? "全部英雄" : GetCurrentHeroDisplayName();
        var scopeNotice = CreateText("ScopeNotice", _presetListContent,
            $"将按当前筛选范围（{scopeHint}）批量切换对应历史版本", 12.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
        AddLayoutElement(scopeNotice.gameObject, prefH: 22f);

        for (int i = 0; i < presets.Count; i++)
        {
            var preset = presets[i];
            if (preset == null) continue;
            string capturedTag = preset.VersionTag;

            var rowGo = CreateUiObject("Preset_" + i, _presetListContent);
            AddLayoutElement(rowGo, prefH: 52f);

            var bg = rowGo.AddComponent<Image>();
            BazaarNativeSkin.ApplyButtonPlate(bg, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
            CreateGoldBorder(rowGo.transform, BazaarNativeSkin.ColRuleGold);

            var btn = rowGo.AddComponent<Button>();
            btn.targetGraphic = bg;
            btn.onClick.AddListener(() =>
            {
                PlayNativeClickSfx();
                _store.ApplyPreset(capturedTag, _heroMask);
                CloseDrawers();
                ShowToast($"已套用历史版本 {capturedTag}", isError: false, durationSec: 2.5f);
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
            var t1 = CreateText("T1", leftGo.transform, label, 14.5f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.MidlineLeft);
            t1.raycastTarget = false;
            string sub = string.IsNullOrWhiteSpace(preset.Date)
                ? $"含 {preset.ChangedCardCount} 张历史差异卡"
                : $"{preset.Date}  |  含 {preset.ChangedCardCount} 张差异卡";
            var t2 = CreateText("T2", leftGo.transform, sub, 12f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.MidlineLeft);
            t2.raycastTarget = false;

            var applyTxt = CreateText("Apply", rowGo.transform, "套用", 13.5f, FontStyles.Bold, BazaarNativeSkin.ColAccentGold, TextAlignmentOptions.MidlineRight);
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
            var empty = CreateText("Empty", _enabledListContent,
                "尚未启用任何历史版本卡牌\n点击卡墙任意卡牌并在检视大舞台点击「启用此版本」即可添加", 13.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted, TextAlignmentOptions.Center);
            AddLayoutElement(empty.gameObject, prefH: 64f);
            return;
        }

        var entries = _store.Entries;
        var entryLookup = new Dictionary<string, CardSearchEntry>(entries.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            if (!string.IsNullOrEmpty(entries[i].TemplateId)) entryLookup[entries[i].TemplateId] = entries[i];
        }

        foreach (var kv in active)
        {
            string tid = kv.Key;
            string cardName = entryLookup.TryGetValue(tid, out var ce)
                ? (!string.IsNullOrWhiteSpace(ce.TitleZh) ? ce.TitleZh : ce.TitleEn)
                : tid;

            var rowGo = CreateUiObject("Enabled_" + tid, _enabledListContent);
            AddLayoutElement(rowGo, prefH: 44f);

            var bg = rowGo.AddComponent<Image>();
            BazaarNativeSkin.ApplyButtonPlate(bg, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
            CreateGoldBorder(rowGo.transform, BazaarNativeSkin.ColRuleGold);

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
                SelectCardByTemplateIdOrQuery(tid, openModal: true);
            });

            var nameTxt = CreateText("Name", jumpBtnGo.transform, cardName, 14f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.MidlineLeft);
            StretchFill(nameTxt.gameObject);
            nameTxt.overflowMode = TextOverflowModes.Ellipsis;
            nameTxt.textWrappingMode = TextWrappingModes.NoWrap;

            CreateCompactNativeButton("RemoveBtn", rowGo.transform, "恢复", 58f, out _, out _, out _, () =>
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

    // ── 筛选按钮视觉同步与原生贴图热更新 ──────────────────────────────────────

    private void SyncAllFilterVisuals()
    {
        SyncTopFilterVisuals();
        SyncHeroRailVisuals();
    }

    private void SyncTopFilterVisuals()
    {
        int[] catVals = { -1, 0, 1 };
        for (int i = 0; i < _categorySlots.Count && i < catVals.Length; i++)
            UpdatePillActive(_categorySlots[i], _categoryFilter == catVals[i]);

        byte[] sizeBits = { 1, 2, 4 };
        for (int i = 0; i < _sizeSlots.Count && i < sizeBits.Length; i++)
            UpdatePillActive(_sizeSlots[i], (_sizeMask & sizeBits[i]) != 0);

        UpdatePillActive(_onlyChangedSlot, _onlyChanged);
    }

    private void SyncHeroRailVisuals()
    {
        for (int i = 0; i < _heroSlots.Count; i++)
        {
            var slot = _heroSlots[i];
            bool selected = slot.Spec.MaskBit == _heroMask;
            Color accent = slot.Spec.HeroEnum.HasValue
                ? (s_heroColorCache.TryGetValue(slot.Spec.HeroEnum.Value, out var hc) ? hc : BazaarNativeSkin.GetHeroColor(slot.Spec.HeroEnum.Value))
                : BazaarNativeSkin.ColAccentGold;

            slot.BgImage.color = selected ? BazaarNativeSkin.ColButtonSelected : BazaarNativeSkin.ColButtonNormal;
            slot.BorderImage.color = selected ? BazaarNativeSkin.ColAccentGold : new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.30f);
            slot.RingImage.color = selected ? accent : new Color(accent.r, accent.g, accent.b, 0.55f);
            slot.LabelText.color = selected ? BazaarNativeSkin.ColInkBright : BazaarNativeSkin.ColInkMuted;
            slot.LabelText.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
        }

        UpdatePillActive(_onlyEnabledSlot, _onlyEnabled, isEmerald: true);
    }

    private static void UpdatePillActive(PillButtonSlot slot, bool active, bool isEmerald = false)
    {
        if (slot == null) return;
        slot.IsActive = active;
        BazaarNativeSkin.ApplyButtonPlate(slot.BgImage, isPrimaryGold: false, isSelected: active, ppu: 2.4f);
        if (active && isEmerald)
        {
            slot.BgImage.color = BazaarNativeSkin.ColEnabledBg;
            slot.BorderImage.color = BazaarNativeSkin.ColEnabledText;
            slot.LabelText.color = BazaarNativeSkin.ColEnabledText;
        }
        else if (active)
        {
            slot.BorderImage.color = BazaarNativeSkin.ColAccentGold;
            slot.LabelText.color = BazaarNativeSkin.ColInkBright;
        }
        else
        {
            slot.BorderImage.color = new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.42f);
            slot.LabelText.color = BazaarNativeSkin.ColInkMuted;
        }
    }

    private void HandleNativeSkinUpdated()
    {
        if (_disposed || _rootGo == null) return;
        MainThreadDispatcher.Enqueue(RefreshAllNativeSkinWidgets);
    }

    private void RefreshAllNativeSkinWidgets()
    {
        if (_disposed || _rootGo == null) return;

        for (int i = 0; i < _skinnedPanels.Count; i++)
        {
            var p = _skinnedPanels[i];
            if (p.Bg != null) BazaarNativeSkin.ApplyLeatherPanel(p.Bg, p.Frame, p.Tint, p.Ppu);
        }
        for (int i = 0; i < _skinnedDividers.Count; i++)
        {
            var d = _skinnedDividers[i];
            if (d.Img != null) BazaarNativeSkin.ApplyDivider(d.Img, d.Alpha);
        }

        ApplyIconSpriteOrFallback(_railCloseIconImg, _railCloseFallbackTxt, BazaarNativeSkin.CloseIconSprite);
        ApplyIconSpriteOrFallback(_modalCloseIconImg, _modalCloseFallbackTxt, BazaarNativeSkin.CloseIconSprite);

        if (_searchIconImg != null)
        {
            Sprite sp = BazaarNativeSkin.SearchIconSprite;
            _searchIconImg.sprite = sp;
            _searchIconImg.enabled = sp != null;
        }
        if (_presetDropdownIconImg != null)
        {
            Sprite sp = BazaarNativeSkin.DropdownIconSprite;
            _presetDropdownIconImg.sprite = sp;
            _presetDropdownIconImg.enabled = sp != null;
        }

        SyncAllFilterVisuals();
        RefreshEnabledSummaryUi();
        UpdateTimelinePillVisuals();
        UpdateTierVisuals();
        UpdateEnchantmentVisuals();
        UpdatePrimaryActionButton();
        ApplyCompareModeVisuals();
        _stage?.RefreshSkin();
    }

    private static void ApplyIconSpriteOrFallback(Image iconImg, TextMeshProUGUI fallbackTxt, Sprite nativeSprite)
    {
        if (iconImg != null)
        {
            iconImg.sprite = nativeSprite;
            iconImg.enabled = nativeSprite != null;
        }
        if (fallbackTxt != null)
        {
            fallbackTxt.gameObject.SetActive(nativeSprite == null);
        }
    }

    // ── 原生英雄头像加载（优先 BazaarNativeSkin.RequestHeroPortrait + HeroManager/Tooltip 兜底）──

    private int CountLoadedHeroPortraits()
    {
        int n = 0;
        for (int i = 0; i < _heroSlots.Count; i++)
            if (_heroSlots[i].SpriteLoaded) n++;
        return n;
    }

    private void ApplyHarvestedHeroIcons(Dictionary<EHero, Sprite> harvested)
    {
        if (_disposed || harvested == null || harvested.Count == 0) return;
        foreach (var kv in harvested)
        {
            if (kv.Value != null && !s_heroSpriteCache.ContainsKey(kv.Key))
                s_heroSpriteCache[kv.Key] = kv.Value;
        }
        for (int i = 0; i < _heroSlots.Count; i++)
        {
            var slot = _heroSlots[i];
            if (!slot.Spec.HeroEnum.HasValue || slot.SpriteLoaded) continue;
            if (s_heroSpriteCache.TryGetValue(slot.Spec.HeroEnum.Value, out var sp) && sp != null)
                ApplyHeroPortraitToSlot(slot, sp);
        }
    }

    private void KickstartHeroPortraitsIfNeeded()
    {
        // 1. 优先通过统一皮肤契约 BazaarNativeSkin.RequestHeroPortrait 只读拉取官方英雄头像
        for (int i = 0; i < _heroSlots.Count; i++)
        {
            var slot = _heroSlots[i];
            if (!slot.Spec.HeroEnum.HasValue || slot.SpriteLoaded) continue;
            EHero hero = slot.Spec.HeroEnum.Value;

            if (s_heroSpriteCache.TryGetValue(hero, out var cached) && cached != null)
            {
                ApplyHeroPortraitToSlot(slot, cached);
                continue;
            }

            HeroBadgeSlot capturedSlot = slot;
            BazaarNativeSkin.RequestHeroPortrait(hero, sp =>
            {
                if (_disposed || sp == null) return;
                s_heroSpriteCache[hero] = sp;
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (!_disposed) ApplyHeroPortraitToSlot(capturedSlot, sp);
                });
            });
        }

        HarvestSceneTooltipHeroIconsImmediate();
        if (_heroPortraitsKickstarted) return;
        _heroPortraitsKickstarted = true;
        _ = LoadHeroPortraitsFallbackAsync();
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
                        collected[h] = sp;
                }
                if (collected.Count >= 6) break;
            }
            if (collected.Count > 0) ApplyHarvestedHeroIcons(collected);
        }
        catch { }
    }

    private async Task LoadHeroPortraitsFallbackAsync()
    {
        try
        {
            Type heroMgrType = GameInspector.FindTypeSafe("TheBazaar.HeroManager", "HeroManager");
            object heroMgr = ResolveServiceInstance(heroMgrType);
            if (heroMgr == null && heroMgrType != null)
                heroMgr = UnityEngine.Object.FindFirstObjectByType(heroMgrType, FindObjectsInactive.Include);

            MethodInfo getSmallImgMethod = heroMgrType?.GetMethod("GetHeroSmallImage", new[] { typeof(EHero) });
            MethodInfo getHeroColorMethod = heroMgrType?.GetMethod("GetHeroColor", new[] { typeof(EHero) });
            // S20 旧版缓存字典（S21 PTR 中 HeroManager 已移除 _smallHeroSprites，改由 _heroDataObjects + GetHeroSmallImage 提供）
            FieldInfo smallDictField = FindOptionalLegacyField(heroMgrType, "_smallHeroSprites");
            FieldInfo heroDataArrField = heroMgrType != null ? AccessTools.Field(heroMgrType, "_heroDataObjects") : null;

            if (heroMgr != null && smallDictField?.GetValue(heroMgr) is Dictionary<EHero, Sprite> cachedDict)
            {
                foreach (var kv in cachedDict)
                    if (kv.Value != null) s_heroSpriteCache[kv.Key] = kv.Value;
            }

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
                            s_heroColorCache[hero] = c;
                    }
                    catch { }
                }

                if (s_heroSpriteCache.TryGetValue(hero, out var cachedSprite) && cachedSprite != null && !slot.SpriteLoaded)
                    ApplyHeroPortraitToSlot(slot, cachedSprite);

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
                            }
                        }
                    }
                    catch { }
                }
            }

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
                    if (heroEnumProp?.GetValue(so) is not EHero h || s_heroSpriteCache.ContainsKey(h)) continue;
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
                                    if (_heroSlots[s].Spec.HeroEnum == h) ApplyHeroPortraitToSlot(_heroSlots[s], sp);
                            }
                        }
                        catch { }
                    }
                }
            }

            if (!_disposed) SyncHeroRailVisuals();
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendiumView.LoadHeroPortraits", ex);
        }
    }

    private static void ApplyHeroPortraitToSlot(HeroBadgeSlot slot, Sprite sprite)
    {
        if (slot == null || sprite == null || slot.PortraitImage == null) return;
        slot.PortraitImage.sprite = sprite;
        slot.PortraitImage.enabled = true;
        if (slot.GlyphText != null) slot.GlyphText.gameObject.SetActive(false);
        slot.SpriteLoaded = true;
    }

    // ── 原生音效与开窗/大舞台平滑动画 ─────────────────────────────────────────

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
            _mainFrameRect.localScale = new Vector3(0.98f, 0.98f, 1f);
            _openScaleTween = _mainFrameRect.DOScale(Vector3.one, 0.18f).SetEase(Ease.OutCubic).SetUpdate(true);
        }
    }

    private void PlayInspectOpenAnimation()
    {
        KillInspectTweens();
        if (_inspectModalGroup != null)
        {
            _inspectModalGroup.alpha = 0f;
            _inspectFadeTween = _inspectModalGroup.DOFade(1f, 0.14f).SetEase(Ease.OutQuad).SetUpdate(true);
        }
        if (_inspectStageFrameRect != null)
        {
            _inspectStageFrameRect.localScale = new Vector3(0.955f, 0.955f, 1f);
            _inspectScaleTween = _inspectStageFrameRect.DOScale(Vector3.one, 0.17f).SetEase(Ease.OutCubic).SetUpdate(true);
        }
    }

    private void KillOpenTweens()
    {
        try { _openFadeTween?.Kill(); } catch { }
        try { _openScaleTween?.Kill(); } catch { }
        _openFadeTween = null;
        _openScaleTween = null;
    }

    private void KillInspectTweens()
    {
        try { _inspectFadeTween?.Kill(); } catch { }
        try { _inspectScaleTween?.Kill(); } catch { }
        _inspectFadeTween = null;
        _inspectScaleTween = null;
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
        catch { return null; }
    }

    // ── 原版风格控件构建器与工具方法 ──────────────────────────────────────────

    private TMP_FontAsset ResolveBestUiFont()
        => CustomGameplayUI.Instance?.GetActiveUiFont() ?? TMP_Settings.defaultFontAsset;

    private void RefreshFontIfUpgraded()
    {
        TMP_FontAsset latest = ResolveBestUiFont();
        if (latest == null || latest == _font || _rootGo == null) return;
        _font = latest;
        var texts = _rootGo.GetComponentsInChildren<TextMeshProUGUI>(includeInactive: true);
        for (int i = 0; i < texts.Length; i++)
            if (texts[i] != null) texts[i].font = _font;
    }

    private void RegisterSkinnedPanel(Image bg, Image frame, Color tint, float framePpu)
    {
        _skinnedPanels.Add((bg, frame, tint, framePpu));
        BazaarNativeSkin.ApplyLeatherPanel(bg, frame, tint, framePpu);
    }

    private void RegisterSkinnedDivider(Image img, float alpha)
    {
        _skinnedDividers.Add((img, alpha));
        BazaarNativeSkin.ApplyDivider(img, alpha);
    }

    private static Image CreateFrameOverlay(Transform parent, string name)
    {
        var go = CreateUiObject(name, parent);
        StretchFill(go);
        var le = go.AddComponent<LayoutElement>();
        le.ignoreLayout = true;
        var img = go.AddComponent<Image>();
        img.raycastTarget = false;
        return img;
    }

    private static Image CreateGoldBorder(Transform parent, Color color)
    {
        var go = CreateUiObject("Border", parent);
        StretchFill(go);
        var le = go.AddComponent<LayoutElement>();
        le.ignoreLayout = true;
        var img = go.AddComponent<Image>();
        img.sprite = BazaarNativeSkin.GoldEdgeSprite;
        img.type = Image.Type.Sliced;
        img.color = color;
        img.raycastTarget = false;
        return img;
    }

    private void CreateNativeDivider(Transform parent, float height = 8f, float alpha = 0.72f)
    {
        var go = CreateUiObject("NativeDivider", parent);
        AddLayoutElement(go, minH: height, prefH: height, flexH: 0f);
        var img = go.AddComponent<Image>();
        img.raycastTarget = false;
        RegisterSkinnedDivider(img, alpha);
    }

    private void CreateNativeCloseButton(
        Transform parent,
        string name,
        float size,
        out Image iconImg,
        out TextMeshProUGUI fallbackTxt,
        Action onClick)
    {
        var go = CreateUiObject(name, parent);
        AddLayoutElement(go, minW: size, prefW: size, flexW: 0f, minH: size, prefH: size, flexH: 0f);

        var bg = go.AddComponent<Image>();
        bg.sprite = _spriteCircle;
        bg.color = BazaarNativeSkin.ColButtonNormal;

        var ring = CreateUiObject("Ring", go.transform);
        StretchFill(ring);
        var ringImg = ring.AddComponent<Image>();
        ringImg.sprite = BazaarNativeSkin.GoldEdgeSprite;
        ringImg.type = Image.Type.Sliced;
        ringImg.color = BazaarNativeSkin.ColRuleGold;
        ringImg.raycastTarget = false;

        var iconGo = CreateUiObject("Icon", go.transform);
        var iconRt = iconGo.GetComponent<RectTransform>();
        iconRt.anchorMin = new Vector2(0.16f, 0.16f);
        iconRt.anchorMax = new Vector2(0.84f, 0.84f);
        iconRt.offsetMin = Vector2.zero;
        iconRt.offsetMax = Vector2.zero;
        iconImg = iconGo.AddComponent<Image>();
        iconImg.preserveAspect = true;
        iconImg.color = BazaarNativeSkin.ColInkBright;
        iconImg.raycastTarget = false;

        fallbackTxt = CreateText("FallbackX", go.transform, "X", 15f, FontStyles.Bold, BazaarNativeSkin.ColInkBright, TextAlignmentOptions.Center);
        StretchFill(fallbackTxt.gameObject);
        fallbackTxt.raycastTarget = false;

        ApplyIconSpriteOrFallback(iconImg, fallbackTxt, BazaarNativeSkin.CloseIconSprite);

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        if (onClick != null) btn.onClick.AddListener(() => onClick());
    }

    private static GameObject CreateHorizontalStrip(string name, Transform parent, float height, float spacing)
    {
        var go = CreateUiObject(name, parent);
        AddLayoutElement(go, minH: height, prefH: height, flexH: 0f);
        var hlg = go.AddComponent<HorizontalLayoutGroup>();
        hlg.spacing = spacing;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;
        return go;
    }

    private PillButtonSlot CreateFlexPillSlot(string name, Transform parent, string key, string label, Action onClick)
    {
        var btn = CreateCompactNativeButton(name, parent, label, 0f, out var bg, out var border, out var txt, onClick);
        AddLayoutElement(btn.gameObject, minW: 54f, flexW: 1f);
        return new PillButtonSlot { Key = key, Button = btn, BgImage = bg, BorderImage = border, LabelText = txt };
    }

    private PillButtonSlot CreateFixedPillSlot(string name, Transform parent, string key, string label, float width, Action onClick)
    {
        var btn = CreateCompactNativeButton(name, parent, label, width, out var bg, out var border, out var txt, onClick);
        return new PillButtonSlot { Key = key, Button = btn, BgImage = bg, BorderImage = border, LabelText = txt };
    }

    private Button CreateCompactNativeButton(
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
        if (width > 0f) AddLayoutElement(go, minW: width, prefW: width, flexW: 0f);

        bgImg = go.AddComponent<Image>();
        BazaarNativeSkin.ApplyButtonPlate(bgImg, isPrimaryGold: false, isSelected: false, ppu: 2.4f);
        borderImg = CreateGoldBorder(go.transform, new Color(BazaarNativeSkin.ColRuleGold.r, BazaarNativeSkin.ColRuleGold.g, BazaarNativeSkin.ColRuleGold.b, 0.45f));

        labelTxt = CreateText("Label", go.transform, label, 13.5f, FontStyles.Bold, BazaarNativeSkin.ColInk, TextAlignmentOptions.Center);
        StretchFill(labelTxt.gameObject);
        labelTxt.textWrappingMode = TextWrappingModes.NoWrap;
        labelTxt.overflowMode = TextOverflowModes.Ellipsis;
        labelTxt.raycastTarget = false;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bgImg;
        if (onClick != null) btn.onClick.AddListener(() => onClick());
        return btn;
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

    private void BuildUtilitySprites()
    {
        _texCircle = CreateCircleTexture(32);
        _spriteCircle = Sprite.Create(_texCircle, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f);

        _texSoftGlow = CreateRadialGlowTexture(64);
        _spriteSoftGlow = Sprite.Create(_texSoftGlow, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);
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

    private static Texture2D CreateRadialGlowTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave,
        };
        var pixels = new Color32[size * size];
        float center = size * 0.5f;
        for (int y = 0; y < size; y++)
        {
            float ny = ((y + 0.5f) - center) / center;
            for (int x = 0; x < size; x++)
            {
                float nx = ((x + 0.5f) - center) / center;
                float d = Mathf.Clamp01(Mathf.Sqrt(nx * nx + ny * ny));
                float falloff = Mathf.Pow(1f - d, 1.8f);
                byte a = (byte)Mathf.RoundToInt(falloff * 255f);
                pixels[y * size + x] = new Color32(255, 255, 255, a);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static void DestroySpriteAndTexture(ref Sprite sprite, ref Texture2D tex)
    {
        if (sprite != null) { try { UnityEngine.Object.Destroy(sprite); } catch { } sprite = null; }
        if (tex != null) { try { UnityEngine.Object.Destroy(tex); } catch { } tex = null; }
    }

    private static FieldInfo FindOptionalLegacyField(Type t, string fieldName)
    {
        if (t == null || string.IsNullOrEmpty(fieldName)) return null;
        for (Type cur = t; cur != null; cur = cur.BaseType)
        {
            foreach (var fi in cur.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (string.Equals(fi.Name, fieldName, StringComparison.Ordinal))
                    return fi;
            }
        }
        return null;
    }
}
