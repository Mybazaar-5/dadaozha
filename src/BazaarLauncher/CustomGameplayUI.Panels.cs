using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BazaarLauncher;

/// <summary>
/// D6-P2-07：零 Unity 依赖的锦标赛成员只读规则与 Mod 同步摘要格式化纯 .NET 内核。
/// 覆盖 Wave 2-3 倍率（敌方强度/商店价格）、突变词条、禁用遭遇统计及逐 Mod 同步状态，可供纯 .NET 8 单元测试直测。
/// </summary>
public static class LobbyMemberRulesSummaryFormatter
{
    public static string FormatSummary(
        string specialMode,
        string preset,
        IEnumerable<string> mutators,
        IEnumerable<string> bannedEncounterIds,
        IEnumerable<(string ModId, string Status)> modSyncStatuses,
        double enemyStatMult,
        double shopPriceMult)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append("模式: ").Append(string.IsNullOrWhiteSpace(specialMode) ? "Standard" : specialMode.Trim());
        sb.Append(" | 预设: ").Append(string.IsNullOrWhiteSpace(preset) ? "PureOfficial" : preset.Trim());
        sb.Append(" | 敌方倍率: ").Append(enemyStatMult.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)).Append('x');
        sb.Append(" | 商店价格: ").Append(shopPriceMult.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)).Append('x');

        var mutList = mutators?.Where(m => !string.IsNullOrWhiteSpace(m)).ToList() ?? new List<string>();
        if (mutList.Count > 0)
            sb.Append("\n词条: ").Append(string.Join("、", mutList));

        var bannedList = bannedEncounterIds?.Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();
        sb.Append("\n禁用遭遇: ").Append(bannedList.Count).Append(" 项");

        var modList = modSyncStatuses?.Where(m => !string.IsNullOrWhiteSpace(m.ModId)).ToList() ?? new List<(string ModId, string Status)>();
        if (modList.Count > 0)
        {
            sb.Append("\n房间 Mod: ");
            for (int i = 0; i < modList.Count; i++)
            {
                if (i > 0) sb.Append(" | ");
                sb.Append(modList[i].ModId).Append('[').Append(string.IsNullOrWhiteSpace(modList[i].Status) ? "未知" : modList[i].Status).Append(']');
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// 零 Unity UI 依赖的侧边浮窗贴边收纳几何与状态转换纯 .NET 内核：
/// 统一约束不同分辨率/缩放下的安全纵向范围、2D 自由拖动吸边、推边收纳/划出展开手势与半隐透明度，便于纯 .NET 单测验证。
/// </summary>
public static class HudEdgeDockMath
{
    public const float TuckedWidth = 46f;
    public const float TuckedHeight = 98f;
    public const float TuckedEdgeMargin = 0f;
    public const float ExpandedEdgeMargin = 8f;
    public const float TopSafeMargin = 76f;
    public const float BottomSafeMargin = 52f;
    public const float ShareButtonReserveHeight = 34f;
    public const float IdleTuckedAlpha = 0.88f;
    public const float IdleExpandedAlpha = 0.96f;
    public const float ActiveAlpha = 0.99f;
    public const float AutoTuckIdleSeconds = 6.0f;
    public const float DragStartThresholdPx = 6f;
    public const float PullOutExpandDistance = 42f;
    public const float EdgePushTuckThreshold = 26f;
    public const float EdgePushOverscrollPx = 44f;
    public const float EdgePushStrongOutwardDelta = 48f;
    public const float SnapAnimDurationSeconds = 0.16f;

    public static (float MinY, float MaxY) ComputeSafeYRange(float safeHeight, float widgetHeight, float extraBottomReserve = 0f)
    {
        float effectiveH = safeHeight > 200f ? safeHeight : 1080f;
        float halfSafeH = effectiveH * 0.5f;
        float halfWidgetH = Math.Max(20f, widgetHeight * 0.5f);
        float maxY = halfSafeH - TopSafeMargin - halfWidgetH;
        float minY = -halfSafeH + BottomSafeMargin + Math.Max(0f, extraBottomReserve) + halfWidgetH;
        if (minY > maxY)
        {
            float mid = (minY + maxY) * 0.5f;
            return (mid, mid);
        }
        return (minY, maxY);
    }

    public static float ClampOffsetY(float offsetY, float safeHeight, float widgetHeight, float extraBottomReserve = 0f)
    {
        if (float.IsNaN(offsetY) || float.IsInfinity(offsetY)) offsetY = 60f;
        var (minY, maxY) = ComputeSafeYRange(safeHeight, widgetHeight, extraBottomReserve);
        if (offsetY < minY) return minY;
        if (offsetY > maxY) return maxY;
        return offsetY;
    }

    /// <summary>
    /// 解析 2D 拖动松手后的最终停靠边、收纳态与安全 Y 偏移：
    /// - 中心 X 小于 0 自动吸附左侧，大于等于 0 自动吸附右侧；
    /// - 展开态向贴靠边缘推进（指针距边 &lt;= 22px，或同侧外推 &gt;= 28px 且距边 &lt;= 38px）自动收纳为极窄耳标；
    /// - 收纳态向屏幕内划出 &gt;= 42px（同侧且指针距边 &gt;= 36px）自动展开卡片；跨屏拖到对侧保持收纳态贴对侧边。
    /// </summary>
    public static (bool NextDockLeft, bool NextCollapsed, float NextOffsetY) ResolveDragRelease(
        float safeWidth,
        float safeHeight,
        float widgetHeight,
        bool startDockLeft,
        bool startCollapsed,
        float centerLocalX,
        float pointerLocalX,
        float pointerDeltaX,
        float rawOffsetY,
        float extraBottomReserve = 0f)
    {
        float effectiveW = safeWidth > 200f ? safeWidth : 1920f;
        float halfW = effectiveW * 0.5f;
        bool nextDockLeft = centerLocalX < 0f;
        float distFromSnappedEdge = nextDockLeft
            ? (pointerLocalX - (-halfW))
            : (halfW - pointerLocalX);

        bool nextCollapsed;
        if (startCollapsed)
        {
            float inwardDelta = startDockLeft ? pointerDeltaX : -pointerDeltaX;
            bool pulledOutOnSameSide = (nextDockLeft == startDockLeft)
                && inwardDelta >= PullOutExpandDistance
                && distFromSnappedEdge >= 36f;
            nextCollapsed = !pulledOutOnSameSide;
        }
        else
        {
            float outwardDelta = startDockLeft ? -pointerDeltaX : pointerDeltaX;
            bool pushedToEdge = distFromSnappedEdge <= EdgePushTuckThreshold
                || (nextDockLeft == startDockLeft && outwardDelta >= EdgePushStrongOutwardDelta)
                || (nextDockLeft == startDockLeft && outwardDelta >= 24f && distFromSnappedEdge <= 96f);
            nextCollapsed = pushedToEdge;
        }

        float targetH = nextCollapsed ? TuckedHeight : Math.Max(TuckedHeight, widgetHeight);
        float targetBottomReserve = nextCollapsed ? 0f : extraBottomReserve;
        float clampedY = ClampOffsetY(rawOffsetY, safeHeight, targetH, targetBottomReserve);
        return (nextDockLeft, nextCollapsed, clampedY);
    }

    public static float ComputeTargetAlpha(bool collapsed, bool hovered, bool dragging)
    {
        if (dragging || hovered) return ActiveAlpha;
        return collapsed ? IdleTuckedAlpha : IdleExpandedAlpha;
    }

    public static float ComputeSnapStartX(float safeWidth, float nextWidgetWidth, bool nextDockLeft, float centerLocalX)
    {
        float effectiveW = safeWidth > 200f ? safeWidth : 1920f;
        float halfW = effectiveW * 0.5f;
        float maxTravel = Math.Max(0f, effectiveW - nextWidgetWidth);
        if (nextDockLeft)
        {
            float raw = halfW + centerLocalX - nextWidgetWidth * 0.5f;
            return Math.Max(0f, Math.Min(maxTravel, raw));
        }
        else
        {
            float raw = centerLocalX + nextWidgetWidth * 0.5f - halfW;
            return Math.Min(0f, Math.Max(-maxTravel, raw));
        }
    }
}

/// <summary>
/// CustomGameplayUI 原生 uGUI 界面装配与零每帧开销刷新逻辑：
/// - 全部控件基于 UnityEngine.UI + TextMeshProUGUI 构建；
/// - 弹窗闭合时 _modalPanelRoot.SetActive(false)，不触发任何布局、字符串拼接或 GC；
/// - HUD 胶囊、局内只读徽章与战斗倍速芯片仅在状态键变更时增量更新。
/// </summary>
internal sealed partial class CustomGameplayUI
{
    private sealed class RuleEditorWidgets
    {
        public bool IsTournament;
        public Func<CustomRunRuleSet> GetRules;
        public Func<RuleEditorBuffer> GetBuf;
        public NativeUguiFactory.ToggleHandle MonsterLootToggle;
        public NativeUguiFactory.ToggleHandle MirrorLootToggle;

        public TMP_InputField GoldInput;
        public TMP_InputField IncomeInput;
        public TMP_InputField ExpInput;
        public TMP_InputField PrestigeInput;
        public TMP_InputField HealthInput;

        public TMP_InputField ItemSearchInput;
        public NativeUguiFactory.ToggleHandle ItemHeroOnlyToggle;
        public readonly NativeUguiFactory.ButtonHandle[] ItemTierButtons = new NativeUguiFactory.ButtonHandle[Tiers.Length];
        public TextMeshProUGUI ItemEnchantLabel;
        public Transform ItemMatchesContainer;
        public Transform SelectedItemsContainer;
        public TextMeshProUGUI SelectedItemsHeader;

        public TMP_InputField SkillSearchInput;
        public NativeUguiFactory.ToggleHandle SkillHeroOnlyToggle;
        public readonly NativeUguiFactory.ButtonHandle[] SkillTierButtons = new NativeUguiFactory.ButtonHandle[Tiers.Length];
        public Transform SkillMatchesContainer;
        public Transform SelectedSkillsContainer;
        public TextMeshProUGUI SelectedSkillsHeader;

        public Transform MultipliersGroupContainer;
        public readonly Dictionary<string, (Slider Slider, TextMeshProUGUI ValLabel)> MultiplierControls =
            new(StringComparer.OrdinalIgnoreCase);
        public string BuiltCategoriesFingerprint = "";
        public string BuiltItemMatchesFingerprint = "";
        public string BuiltSkillMatchesFingerprint = "";
        public string BuiltSelectedItemsFingerprint = "";
        public string BuiltSelectedSkillsFingerprint = "";

        // D6-P1-01/02/03 & Wave173：三区块平铺模式选择器（核心玩法 / 独立叠加开关 / 自由爽玩调节）与高级折叠控件
        public Action OnEdited;
        public TextMeshProUGUI ActiveModePresetLabel;
        public TextMeshProUGUI CoreModeBadgeLabel;
        public TextMeshProUGUI FlavorSectionBadgeLabel;
        public GameObject FlavorLockedBannerGo;
        public TextMeshProUGUI FlavorLockedBannerText;
        public TextMeshProUGUI PresetCustomHintLabel;
        public Toggle TogEndlessMode;
        public TextMeshProUGUI EndlessModeHintLabel;
        public GameObject EndlessMaxDayInlineWrap;
        public NativeUguiFactory.ToggleHandle PromptTendencyLayer2Toggle;
        public readonly List<(string ModeId, string LabelZh, string ShortDescZh, NativeUguiFactory.ButtonHandle Btn)> QuickModeButtons = new();
        public readonly List<(string PresetId, string LabelZh, string ShortDescZh, NativeUguiFactory.ButtonHandle Btn)> PresetButtons = new();
        public GameObject AdvancedRulesContainer;
        public NativeUguiFactory.ButtonHandle AdvancedRulesToggleBtn;
        public bool AdvancedRulesExpanded;
        public GameObject DailyRecipeCardGo;
        public Image DailyRecipeCardBg;
        public Image DailyRecipeCardBorder;
        public TextMeshProUGUI DailyRecipeHeaderText;
        public TextMeshProUGUI DailyRecipeCountdownText;
        public TextMeshProUGUI DailyRecipeMetaText;
        public TextMeshProUGUI DailyRecipeMutatorsText;
        public NativeUguiFactory.ButtonHandle DailyRecipeSwitchBtn;
        public TMP_InputField ArchetypeWeightInput;
        public TMP_InputField ArchetypeCapInput;
        public TMP_InputField EndlessMaxDayInput;
        public GameObject EndlessMaxDayCellGo;
        public TextMeshProUGUI EndlessMaxDayCellLabel;
        public TMP_InputField CrossHeroBiasInput;
        public GameObject CrossHeroBiasCellGo;
        public TextMeshProUGUI CrossHeroBiasCellLabel;
        public TMP_InputField BossRushWavesInput;
        public GameObject BossRushWavesCellGo;
        public TextMeshProUGUI BossRushWavesCellLabel;
        public NativeUguiFactory.ToggleHandle BossRushPvpToggle;
        public NativeUguiFactory.ToggleHandle SandboxRerollToggle;
        public NativeUguiFactory.ToggleHandle SandboxZeroPriceToggle;
        public TMP_InputField ShopHighTierInput;
        public TMP_InputField ShopPriceMultInput;
        public TMP_InputField LootBonusChoicesInput;
        public TMP_InputField LootTierBonusInput;
        public TMP_InputField EnemyStatMultInput;
        public NativeUguiFactory.ToggleHandle DisableFatesReviveToggle;
        public TMP_InputField FixedSeedInput;
        public TextMeshProUGUI MutatorsHeaderLabel;
        public Transform MutatorsContainer;
        public string BuiltMutatorsFingerprint = "";
        public GameObject HextechOverviewCardGo;
        public TextMeshProUGUI HextechOverviewText;
        public GameObject RandomTagsConfigCardGo;
        public TextMeshProUGUI RandomTagsSummaryText;
        public GameObject AllMiniConfigCardGo;
        public TextMeshProUGUI AllMiniSummaryText;
        public NativeUguiFactory.ButtonHandle AllMiniStepDownBtn;
        public NativeUguiFactory.ButtonHandle AllMiniForceSmallBtn;
        public NativeUguiFactory.ToggleHandle AllowMultiplePartnerPortalsToggle;
        public TextMeshProUGUI OfficialEventsHeaderLabel;
        public Transform OfficialEventsContainer;
        public string BuiltOfficialEventsFingerprint = "";
    }

    private sealed class ArchetypeGridWidgets
    {
        public Func<CustomRunRuleSet> GetRules;
        public bool IsPersonalSharedCard;
        public NativeUguiFactory.ToggleHandle PromptBeforeRunToggle;
        public NativeUguiFactory.ButtonHandle ClearBtn;
        public NativeUguiFactory.ButtonHandle LockNowBtn;
        public TextMeshProUGUI HeaderText;
        public TextMeshProUGUI DescText;
        public Transform GridContainer;
        public readonly List<(ArchetypeCatalogEntry Entry, NativeUguiFactory.ButtonHandle Btn)> Buttons = new();
        public string BuiltFingerprint = "";
    }

    private sealed class PresetSlotWidgets
    {
        public int SlotIndex;
        public TMP_InputField NameInput;
        public TextMeshProUGUI SummaryText;
        public NativeUguiFactory.ButtonHandle SaveBtn;
        public NativeUguiFactory.ButtonHandle LoadBtn;
        public NativeUguiFactory.ButtonHandle ClearBtn;
    }

    private readonly NativeUguiFactory _ui = new();

    private GameObject _uiRootGo;
    private Canvas _hudCanvas;
    private GraphicRaycaster _hudRaycaster;
    private RectTransform _safeViewportRoot;
    private Canvas _modalCanvas;
    private GraphicRaycaster _modalRaycaster;
    private RectTransform _modalWindowRt;
    private Camera _cachedMainCam;
    private bool? _cachedCircleGlyphsSupported;

    private int _lastViewportScreenW = -1;
    private int _lastViewportScreenH = -1;
    private Rect _lastViewportCamRect = new(-1f, -1f, -1f, -1f);
    private Rect _lastLetterBoxRect = new(-1f, -1f, -1f, -1f);
    private static bool _letterBoxTypeChecked;
    private static Func<Rect> _letterBoxScreenRectGetter;

    // 规则胶囊双态配色（激活态翠绿高亮描边 vs 官方标准稳重灰蓝）
    private static readonly Color ColRuleActiveBg = new(0.05f, 0.22f, 0.15f, 0.96f);
    private static readonly Color ColRuleActiveHoverBg = new(0.08f, 0.30f, 0.20f, 0.98f);
    private static readonly Color ColRuleActiveBorder = new(0.24f, 0.88f, 0.56f, 1f);
    private static readonly Color ColRuleActiveDot = new(0.32f, 0.98f, 0.64f, 1f);
    private static readonly Color ColRuleActiveTitle = new(0.78f, 1.0f, 0.88f, 1f);
    private static readonly Color ColRuleActiveSub = new(0.56f, 0.95f, 0.74f, 1f);

    private static readonly Color ColRuleVanillaBg = new(0.11f, 0.12f, 0.18f, 0.95f);
    private static readonly Color ColRuleVanillaHoverBg = new(0.18f, 0.17f, 0.25f, 0.98f);
    private static readonly Color ColRuleVanillaBorder = new(0.78f, 0.65f, 0.30f, 0.94f);
    private static readonly Color ColRuleVanillaDot = new(0.94f, 0.78f, 0.32f, 1.0f);
    private static readonly Color ColRuleVanillaTitle = new(0.98f, 0.93f, 0.78f, 1f);
    private static readonly Color ColRuleVanillaSub = new(0.82f, 0.80f, 0.76f, 1f);

    // ── HUD 常驻轻量组件（侧边贴边停靠设置浮窗：极窄半露收纳耳标 / 展开规则卡 + 战斗倍速芯片） ──
    private NativeUguiFactory.ButtonHandle _menuRulePillBtn;
    private Image _pillStatusDot;
    private TextMeshProUGUI _pillSubText;
    private NativeUguiFactory.ButtonHandle _menuToggleCollapseBtn;
    private NativeUguiFactory.ButtonHandle _menuSideBtn;
    private CanvasGroup _menuDockCanvasGroup;
    private HudEdgeDragBehavior _menuDockDrag;

    private NativeUguiFactory.ButtonHandle _menuShareBtn;   // 主菜单展开态侧边卡下方：「分享码」（导入朋友的 / 分享自己的）
    private NativeUguiFactory.ButtonHandle _inRunShareBtn;  // 局内展开态侧边卡下方：「分享这局」（收起态隐藏，零遮挡卡牌）
    private NativeUguiFactory.ButtonHandle _inRunQuickResetBtn; // 局内侧边常驻「刷新」快捷钮（轻点 L1 无感刷新 / 长按 1.1s L2 无缝重进）
    private CanvasGroup _inRunQuickResetCg;
    private HudQuickResetPressBehavior _inRunQuickResetPress;
    private bool _inRunQuickResetHovered;
    private GameObject _inRunBadgeGo;
    private RectTransform _inRunBadgeRt;
    private Button _inRunBadgeBtn;
    private Image _inRunBadgeBg;
    private Image _inRunBadgeBorder;
    private Image _inRunBadgeDot;
    private TextMeshProUGUI _inRunBadgeText;
    private TextMeshProUGUI _inRunBadgeSubText;
    private NativeUguiFactory.ButtonHandle _inRunToggleCollapseBtn;
    private NativeUguiFactory.ButtonHandle _inRunSideBtn;
    private CanvasGroup _inRunDockCanvasGroup;
    private HudEdgeDragBehavior _inRunDockDrag;
    private NativeUguiFactory.ButtonHandle _btnModalDockToggle;

    // 侧边浮窗贴边收纳动态交互态（悬停高亮 / 空闲自动半隐贴边 / 松手平滑吸边动画）
    private static BepInEx.Configuration.ConfigEntry<bool> _hudDockAutoTuckIdleEntry;
    private static bool _hudDockAutoTuckIdleBound;
    private static bool _hudDockAutoTuckIdleFallback = true;
    private bool _menuIdleAutoTucked;
    private bool _inRunIdleAutoTucked;
    private float _dockLastInteractTime;
    private bool _menuShareHovered;
    private bool _inRunShareHovered;
    private bool _dockSnapAnimActive;
    private RectTransform _dockSnapAnimRt;
    private bool _dockSnapAnimIsInRun;
    private bool _dockSnapAnimDockLeft;
    private float _dockSnapAnimStartTime;
    private float _dockSnapAnimStartX;
    private float _dockSnapAnimTargetX;

    private sealed class HudDockHoverProxy : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        internal Action<bool> OnHoverChanged;
        public void OnPointerEnter(PointerEventData eventData) => OnHoverChanged?.Invoke(true);
        public void OnPointerExit(PointerEventData eventData) => OnHoverChanged?.Invoke(false);
        private void OnDisable() => OnHoverChanged?.Invoke(false);
    }

    private sealed class HudQuickResetPressBehavior : MonoBehaviour,
        IPointerEnterHandler, IPointerExitHandler, IPointerDownHandler, IPointerUpHandler
    {
        internal Action<bool> OnHoverChanged;
        internal Action OnShortClick;
        internal Action OnLongPress;
        internal Action<bool, float> OnHoldVisualChanged;

        private bool _pressing;
        private bool _longPressFired;
        private float _pressStartUnscaled;

        public void OnPointerEnter(PointerEventData eventData) => OnHoverChanged?.Invoke(true);

        public void OnPointerExit(PointerEventData eventData)
        {
            OnHoverChanged?.Invoke(false);
            if (_pressing)
            {
                _pressing = false;
                _longPressFired = false;
                OnHoldVisualChanged?.Invoke(false, 0f);
            }
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (eventData != null && eventData.button != PointerEventData.InputButton.Left) return;
            _pressing = true;
            _longPressFired = false;
            _pressStartUnscaled = Time.unscaledTime;
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (!_pressing) return;
            bool firedLong = _longPressFired;
            _pressing = false;
            _longPressFired = false;
            OnHoldVisualChanged?.Invoke(false, 0f);
            if (!firedLong && (eventData == null || eventData.button == PointerEventData.InputButton.Left))
            {
                OnShortClick?.Invoke();
            }
        }

        private void Update()
        {
            if (!_pressing || _longPressFired) return;
            float elapsed = Time.unscaledTime - _pressStartUnscaled;
            float threshold = BazaarLauncher.Modules.VisualQuickResetPolicy.LongPressThresholdSeconds;
            if (elapsed >= threshold)
            {
                _longPressFired = true;
                _pressing = false;
                OnHoldVisualChanged?.Invoke(false, 0f);
                OnLongPress?.Invoke();
            }
            else if (elapsed >= 0.30f)
            {
                OnHoldVisualChanged?.Invoke(true, Mathf.Clamp01(elapsed / threshold));
            }
        }

        private void OnDisable()
        {
            _pressing = false;
            _longPressFired = false;
            OnHoverChanged?.Invoke(false);
            OnHoldVisualChanged?.Invoke(false, 0f);
        }
    }

    private sealed class HudEdgeDragBehavior : MonoBehaviour,
        IBeginDragHandler, IDragHandler, IEndDragHandler,
        IPointerEnterHandler, IPointerExitHandler, IPointerClickHandler
    {
        private Vector2 _startPointerScreen;
        private Vector2 _startPointerLocal;
        private Vector2 _startAnchoredPos;
        private bool _startDockLeft;
        private bool _startCollapsed;
        private bool _dragging;
        private bool _hovered;
        internal float LastDragEndTime = -10f;
        internal RectTransform SafeViewportRoot;
        internal Func<bool> GetStartDockLeft;
        internal Func<bool> GetStartCollapsed;
        internal Action OnDragStarted;
        internal Action<Vector2, float> OnDragMoved;
        internal Action<float, float, float, float, bool, bool> OnDragFinished;
        internal Action OnRightClickToggle;
        internal Action<bool> OnHoverChanged;

        internal bool IsDragging => _dragging;
        internal bool IsHovered => _hovered;
        internal bool WasRecentlyDragged() => _dragging || (Time.unscaledTime - LastDragEndTime) < 0.16f;

        private void OnDisable()
        {
            bool wasHovered = _hovered;
            _dragging = false;
            _hovered = false;
            if (wasHovered) OnHoverChanged?.Invoke(false);
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            _hovered = true;
            OnHoverChanged?.Invoke(true);
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            _hovered = false;
            OnHoverChanged?.Invoke(false);
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData == null) return;
            if (eventData.button == PointerEventData.InputButton.Right && !WasRecentlyDragged())
            {
                OnRightClickToggle?.Invoke();
            }
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData == null) return;
            var rt = transform as RectTransform;
            _startPointerScreen = eventData.position;
            _startAnchoredPos = rt != null ? rt.anchoredPosition : Vector2.zero;
            _startDockLeft = GetStartDockLeft != null && GetStartDockLeft();
            _startCollapsed = GetStartCollapsed != null && GetStartCollapsed();
            if (SafeViewportRoot != null)
            {
                RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    SafeViewportRoot, eventData.position, eventData.pressEventCamera, out _startPointerLocal);
            }
            else
            {
                _startPointerLocal = eventData.position;
            }
            _dragging = false;
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData == null) return;
            var rt = transform as RectTransform;
            if (rt == null) return;

            Vector2 screenDelta = eventData.position - _startPointerScreen;
            if (!_dragging)
            {
                if (screenDelta.sqrMagnitude < HudEdgeDockMath.DragStartThresholdPx * HudEdgeDockMath.DragStartThresholdPx)
                    return;
                _dragging = true;
                OnDragStarted?.Invoke();
            }

            Vector2 localDelta;
            if (SafeViewportRoot != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(
                SafeViewportRoot, eventData.position, eventData.pressEventCamera, out var curLocal))
            {
                localDelta = curLocal - _startPointerLocal;
            }
            else
            {
                var canvas = GetComponentInParent<Canvas>();
                float scale = canvas != null && canvas.scaleFactor > 0.01f ? canvas.scaleFactor : 1f;
                localDelta = screenDelta / scale;
            }

            float safeW = SafeViewportRoot != null && SafeViewportRoot.rect.width > 200f ? SafeViewportRoot.rect.width : 1920f;
            float safeH = SafeViewportRoot != null && SafeViewportRoot.rect.height > 200f ? SafeViewportRoot.rect.height : 1080f;
            float w = Mathf.Max(HudEdgeDockMath.TuckedWidth, rt.sizeDelta.x);
            float h = Mathf.Max(HudEdgeDockMath.TuckedHeight, rt.sizeDelta.y);
            float maxTravelX = Mathf.Max(0f, safeW - w);
            float overscroll = _startCollapsed ? 0f : HudEdgeDockMath.EdgePushOverscrollPx;

            float nextX = _startAnchoredPos.x + localDelta.x;
            nextX = _startDockLeft
                ? Mathf.Clamp(nextX, -overscroll, maxTravelX + overscroll)
                : Mathf.Clamp(nextX, -maxTravelX - overscroll, overscroll);
            float nextY = HudEdgeDockMath.ClampOffsetY(_startAnchoredPos.y + localDelta.y, safeH, h);

            float centerLocalX = _startDockLeft
                ? (-safeW * 0.5f + nextX + w * 0.5f)
                : (safeW * 0.5f + nextX - w * 0.5f);

            OnDragMoved?.Invoke(new Vector2(nextX, nextY), centerLocalX);
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            if (!_dragging) return;
            _dragging = false;
            LastDragEndTime = Time.unscaledTime;

            var rt = transform as RectTransform;
            float safeW = SafeViewportRoot != null && SafeViewportRoot.rect.width > 200f ? SafeViewportRoot.rect.width : 1920f;
            float w = rt != null ? Mathf.Max(HudEdgeDockMath.TuckedWidth, rt.sizeDelta.x) : HudEdgeDockMath.TuckedWidth;
            Vector2 curPos = rt != null ? rt.anchoredPosition : _startAnchoredPos;
            float centerLocalX = _startDockLeft
                ? (-safeW * 0.5f + curPos.x + w * 0.5f)
                : (safeW * 0.5f + curPos.x - w * 0.5f);

            Vector2 endLocal = _startPointerLocal;
            if (eventData != null && SafeViewportRoot != null)
            {
                RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    SafeViewportRoot, eventData.position, eventData.pressEventCamera, out endLocal);
            }
            float pointerDeltaX = endLocal.x - _startPointerLocal.x;
            OnDragFinished?.Invoke(centerLocalX, endLocal.x, pointerDeltaX, curPos.y, _startDockLeft, _startCollapsed);
        }
    }

    private GameObject _speedChipGo;
    private RectTransform _speedChipRt;
    private readonly NativeUguiFactory.ButtonHandle[] _speedChipButtons = new NativeUguiFactory.ButtonHandle[5];
    private static readonly float[] SpeedChipValues = { 0.5f, 1f, 2f, 3f, 5f };

    private GameObject _tourneyWaitBannerGo;
    private RectTransform _tourneyWaitBannerRt;
    private Image _tourneyWaitBannerDot;
    private TextMeshProUGUI _tourneyWaitTitleText;
    private TextMeshProUGUI _tourneyWaitSubText;
    private string _lastTourneyWaitKey = "";

    // ── 主配置模态面板 ──────────────────────────────────────────────────────
    private GameObject _modalPanelRoot;
    private Image _overviewLampBg;
    private Image _overviewLampBorder;
    private Image _overviewLampDot;
    private TextMeshProUGUI _overviewLampTitle;
    private TextMeshProUGUI _overviewLampDetail;
    private NativeUguiFactory.ButtonHandle _btnResetAllOfficial;
    private TextMeshProUGUI _headerAccountText;

    private NativeUguiFactory.ButtonHandle _tabNormalBtn;
    private NativeUguiFactory.ButtonHandle _tabTournamentBtn;
    private NativeUguiFactory.ButtonHandle _btnRefreshCatalog;

    private NativeUguiFactory.ScrollViewHandle _mainScroll;
    private GameObject _normalTabContainer;
    private GameObject _tournamentTabContainer;

    private GameObject _normalActiveRunBannerGo;
    private TextMeshProUGUI _normalActiveRunBannerTitle;
    private TextMeshProUGUI _normalActiveRunBannerDetail;
    private ArchetypeGridWidgets _normalArchetypeGrid;
    private RuleEditorWidgets _normalWidgets;
    private NativeUguiFactory.ButtonHandle _btnSaveNormal;
    private NativeUguiFactory.ButtonHandle _btnSaveNormalBottom;
    private bool _normalDirty;
    private int _normalEditSeq;

    // 锦标赛 Tab 控件（顶部含个人流派倾向共享卡，房主与所有队员共同可见）
    private ArchetypeGridWidgets _tourneyPersonalArchetypeGrid;
    private TextMeshProUGUI _presetMemoryStatusText;
    private readonly PresetSlotWidgets[] _presetSlots = new PresetSlotWidgets[TournamentPresetStore.SlotCount];
    private GameObject _tourneyNoLobbyCard;
    private GameObject _tourneyLobbyActiveCard;
    private TextMeshProUGUI _tourneyLobbyHeaderText;
    private NativeUguiFactory.ButtonHandle _btnSaveLobbyHeader;
    private GameObject _tourneyHostBody;
    private GameObject _tourneyMemberBody;
    private NativeUguiFactory.ButtonHandle _btnCap8;
    private NativeUguiFactory.ButtonHandle _btnCap10;
    private TextMeshProUGUI _tourneyHostMembersText;
    private NativeUguiFactory.ToggleHandle _togBotLock;
    private NativeUguiFactory.ToggleHandle _togMatch4;
    private NativeUguiFactory.ToggleHandle _togLastHuman;
    private NativeUguiFactory.ToggleHandle _togAllowTendency;
    private RuleEditorWidgets _lobbyWidgets;
    private NativeUguiFactory.ButtonHandle _btnSaveLobbyBottom;
    private TextMeshProUGUI _tourneyMemberSummaryText;

    private TextMeshProUGUI _bottomStatusText;

    // ── 全模式统一开局流派倾向确认弹窗（Day 1 Hour 1 仅此一次确认锁定）────
    private GameObject _preRunPromptRoot;
    private TextMeshProUGUI _openingPromptTitleText;
    private TextMeshProUGUI _openingPromptSubText;
    private ArchetypeGridWidgets _preRunArchetypeGrid;
    private NativeUguiFactory.ToggleHandle _preRunPromptAutoToggle;

    // ── 问题日志上报结果置顶弹窗（sortingOrder = 545，F8 顶栏与原生设置页共用） ──
    private Canvas _diagResultCanvas;
    private GraphicRaycaster _diagResultRaycaster;
    private GameObject _diagResultRoot;
    private TextMeshProUGUI _diagResultTitleText;
    private GameObject _diagResultCodeCard;
    private TextMeshProUGUI _diagResultCodeText;
    private TextMeshProUGUI _diagResultBodyText;
    private TextMeshProUGUI _diagResultPathText;
    private NativeUguiFactory.ButtonHandle _diagResultCopyCodeBtn;
    private NativeUguiFactory.ButtonHandle _diagResultCopyLogBtn;
    private NativeUguiFactory.ButtonHandle _diagResultExportLocalBtn;
    private string _diagResultIncidentCode = "";
    private string _diagResultBundleText = "";
    private bool _diagResultBuilt;

    // ── 增量脏检查缓存（零无效刷新） ────────────────────────────────────────
    private string _lastPillKey = "";
    private string _lastInRunBadgeKey = "";
    private int _lastSpeedTenths = -1;
    private UiTab? _lastModalTab;
    private bool _hudBuilt;
    private bool _modalBuilt;
    private bool _preRunBuilt;

    private void EnsureHudBuilt()
    {
        if (_hudBuilt && _hudCanvas != null && _safeViewportRoot != null) return;
        _hudBuilt = true;

        if (_uiRootGo == null)
        {
            _uiRootGo = new GameObject("BazaarNativeUguiRoot");
            DontDestroyOnLoad(_uiRootGo);
        }

        _hudCanvas = _ui.CreateOverlayCanvas("BazaarHudCanvas", _uiRootGo.transform, sortingOrder: 420);
        _hudRaycaster = _hudCanvas.GetComponent<GraphicRaycaster>();

        // 在非 16:9 窗口（如 1386x1368 上下黑边）下严格内缩到真实主画面区域，避免 HUD 掉入黑边遮罩
        var safeGo = new GameObject("SafeViewportRoot", typeof(RectTransform));
        safeGo.transform.SetParent(_hudCanvas.transform, worldPositionStays: false);
        _safeViewportRoot = (RectTransform)safeGo.transform;
        _safeViewportRoot.pivot = new Vector2(0.5f, 0.5f);
        NativeUguiFactory.StretchFill(_safeViewportRoot);
        UpdateSafeViewportRootIfNeeded(force: true);

        // 1. 主菜单 / 英雄选择页 / 卡牌图鉴 侧边贴边停靠设置浮窗（贴屏幕右侧/左侧中段，支持极窄贴边耳标与 2D 拖动吸边）
        _menuRulePillBtn = _ui.CreateButton(
            "MenuRuleStatusPill",
            _safeViewportRoot,
            "",
            13.5f,
            NativeUguiFactory.ColDefaultPillBg,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColDefaultPillText,
            OnMenuPillClicked,
            borderColor: NativeUguiFactory.ColDefaultPillBorder,
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.MidlineLeft,
            padH: 10,
            padV: 6);

        var pillRt = (RectTransform)_menuRulePillBtn.Root.transform;
        pillRt.anchorMin = new Vector2(1f, 0.5f);
        pillRt.anchorMax = new Vector2(1f, 0.5f);
        pillRt.pivot = new Vector2(1f, 0.5f);
        pillRt.anchoredPosition = new Vector2(-6f, 60f);
        pillRt.sizeDelta = new Vector2(264f, 88f);
        _menuDockCanvasGroup = _menuRulePillBtn.Root.AddComponent<CanvasGroup>();
        _menuDockCanvasGroup.alpha = HudEdgeDockMath.ActiveAlpha;
        _menuDockDrag = _menuRulePillBtn.Root.AddComponent<HudEdgeDragBehavior>();
        _menuDockDrag.SafeViewportRoot = _safeViewportRoot;
        _menuDockDrag.GetStartDockLeft = IsHudDockedLeft;
        _menuDockDrag.GetStartCollapsed = () => IsEffectiveHudDockCollapsed(isInRun: false);
        _menuDockDrag.OnDragStarted = () => OnHudDockDragStarted(isInRun: false);
        _menuDockDrag.OnDragMoved = (pos, _) => OnHudDockDragged2D(isInRun: false, pos);
        _menuDockDrag.OnDragFinished = (cx, px, dx, y, sLeft, sCol) => OnHudDockDragFinished(isInRun: false, cx, px, dx, y, sLeft, sCol);
        _menuDockDrag.OnRightClickToggle = () => ToggleHudDockCollapsed(isInRun: false);
        _menuDockDrag.OnHoverChanged = h => OnHudDockHoverChanged(isInRun: false, h);

        // 左侧双态圆灯
        var pillDotGo = new GameObject("StatusDot", typeof(RectTransform));
        pillDotGo.transform.SetParent(_menuRulePillBtn.Root.transform, worldPositionStays: false);
        var pdrt = (RectTransform)pillDotGo.transform;
        pdrt.anchorMin = new Vector2(0f, 1f);
        pdrt.anchorMax = new Vector2(0f, 1f);
        pdrt.pivot = new Vector2(0.5f, 0.5f);
        pdrt.anchoredPosition = new Vector2(14f, -17f);
        pdrt.sizeDelta = new Vector2(10f, 10f);
        _pillStatusDot = pillDotGo.AddComponent<Image>();
        _pillStatusDot.sprite = _ui.CircleSprite;
        _pillStatusDot.color = NativeUguiFactory.ColDefaultPillBorder;
        _pillStatusDot.raycastTarget = false;

        // 主标题
        var pTitleRt = _menuRulePillBtn.Label.rectTransform;
        pTitleRt.anchorMin = new Vector2(0f, 0f);
        pTitleRt.anchorMax = new Vector2(1f, 1f);
        pTitleRt.offsetMin = new Vector2(26f, 44f);
        pTitleRt.offsetMax = new Vector2(-72f, -4f);
        _menuRulePillBtn.Label.alignment = TextAlignmentOptions.MidlineLeft;
        _menuRulePillBtn.Label.textWrappingMode = TextWrappingModes.NoWrap;
        _menuRulePillBtn.Label.overflowMode = TextOverflowModes.Ellipsis;

        // 副行摘要
        _pillSubText = _ui.CreateText(
            "SubSummary",
            _menuRulePillBtn.Root.transform,
            "",
            11.5f,
            NativeUguiFactory.ColMuted,
            FontStyles.Normal,
            TextAlignmentOptions.TopLeft,
            wrap: true,
            raycastTarget: false);
        _pillSubText.overflowMode = TextOverflowModes.Ellipsis;
        var pSubRt = _pillSubText.rectTransform;
        pSubRt.anchorMin = new Vector2(0f, 0f);
        pSubRt.anchorMax = new Vector2(1f, 1f);
        pSubRt.offsetMin = new Vector2(12f, 8f);
        pSubRt.offsetMax = new Vector2(-10f, -34f);

        // 主菜单侧边卡顶部微控按钮：贴左/贴右切换 & 收起/展开
        _menuSideBtn = _ui.CreateButton(
            "MenuDockSideBtn",
            _menuRulePillBtn.Root.transform,
            "贴左",
            10.5f,
            new Color(0.14f, 0.18f, 0.24f, 0.92f),
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            ToggleHudDockSide,
            borderColor: new Color(0.42f, 0.48f, 0.56f, 0.7f),
            fontStyle: FontStyles.Normal,
            align: TextAlignmentOptions.Center,
            padH: 2,
            padV: 1);
        var msbRt = (RectTransform)_menuSideBtn.Root.transform;
        msbRt.anchorMin = new Vector2(1f, 1f);
        msbRt.anchorMax = new Vector2(1f, 1f);
        msbRt.pivot = new Vector2(1f, 1f);
        msbRt.anchoredPosition = new Vector2(-30f, -5f);
        msbRt.sizeDelta = new Vector2(38f, 20f);

        _menuToggleCollapseBtn = _ui.CreateButton(
            "MenuDockCollapseBtn",
            _menuRulePillBtn.Root.transform,
            ">",
            11f,
            new Color(0.14f, 0.18f, 0.24f, 0.92f),
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => ToggleHudDockCollapsed(isInRun: false),
            borderColor: new Color(0.42f, 0.48f, 0.56f, 0.7f),
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.Center,
            padH: 2,
            padV: 1);
        var mtcRt = (RectTransform)_menuToggleCollapseBtn.Root.transform;
        mtcRt.anchorMin = new Vector2(1f, 1f);
        mtcRt.anchorMax = new Vector2(1f, 1f);
        mtcRt.pivot = new Vector2(1f, 1f);
        mtcRt.anchoredPosition = new Vector2(-5f, -5f);
        mtcRt.sizeDelta = new Vector2(22f, 20f);

        // 2. 局内侧边贴边停靠规则浮标（默认收起为 44×112 超窄贴边耳标，彻底避开顶部与中央卡牌/商店/技能区；点击直接开 F8，点箭头展开摘要/分享/切边，支持上下拖动）
        // 注意：Button 使用 ColorTint 叠乘 targetGraphic.color，因此背景 Image 必须保持 Color.white
        _inRunBadgeGo = _ui.CreateBox("InRunRuleMiniBadge", _safeViewportRoot, Color.white, rounded: true, raycastTarget: true);
        _inRunBadgeBg = _inRunBadgeGo.GetComponent<Image>();
        _inRunBadgeBtn = _inRunBadgeGo.AddComponent<Button>();
        _inRunBadgeBtn.targetGraphic = _inRunBadgeBg;
        _inRunBadgeBtn.onClick.AddListener(OnInRunRuleBadgeClicked);
        ApplyInRunPillButtonColors(_inRunBadgeBtn, ColRuleVanillaBg, ColRuleVanillaHoverBg);
        _inRunBadgeBorder = _ui.AddOutlineOverlay(_inRunBadgeGo.transform, ColRuleVanillaBorder);
        _inRunBadgeRt = (RectTransform)_inRunBadgeGo.transform;
        _inRunBadgeRt.anchorMin = new Vector2(1f, 0.5f);
        _inRunBadgeRt.anchorMax = new Vector2(1f, 0.5f);
        _inRunBadgeRt.pivot = new Vector2(1f, 0.5f);
        _inRunBadgeRt.anchoredPosition = new Vector2(0f, 60f);
        _inRunBadgeRt.sizeDelta = new Vector2(HudEdgeDockMath.TuckedWidth, HudEdgeDockMath.TuckedHeight);
        _inRunDockCanvasGroup = _inRunBadgeGo.AddComponent<CanvasGroup>();
        _inRunDockCanvasGroup.alpha = HudEdgeDockMath.IdleTuckedAlpha;
        _inRunDockDrag = _inRunBadgeGo.AddComponent<HudEdgeDragBehavior>();
        _inRunDockDrag.SafeViewportRoot = _safeViewportRoot;
        _inRunDockDrag.GetStartDockLeft = IsHudDockedLeft;
        _inRunDockDrag.GetStartCollapsed = () => IsEffectiveHudDockCollapsed(isInRun: true);
        _inRunDockDrag.OnDragStarted = () => OnHudDockDragStarted(isInRun: true);
        _inRunDockDrag.OnDragMoved = (pos, _) => OnHudDockDragged2D(isInRun: true, pos);
        _inRunDockDrag.OnDragFinished = (cx, px, dx, y, sLeft, sCol) => OnHudDockDragFinished(isInRun: true, cx, px, dx, y, sLeft, sCol);
        _inRunDockDrag.OnRightClickToggle = () => ToggleHudDockCollapsed(isInRun: true);
        _inRunDockDrag.OnHoverChanged = h => OnHudDockHoverChanged(isInRun: true, h);

        var ibDotGo = new GameObject("Dot", typeof(RectTransform));
        ibDotGo.transform.SetParent(_inRunBadgeGo.transform, worldPositionStays: false);
        var ibdrt = (RectTransform)ibDotGo.transform;
        ibdrt.anchorMin = new Vector2(0.5f, 1f);
        ibdrt.anchorMax = new Vector2(0.5f, 1f);
        ibdrt.pivot = new Vector2(0.5f, 0.5f);
        ibdrt.anchoredPosition = new Vector2(0f, -14f);
        ibdrt.sizeDelta = new Vector2(10f, 10f);
        _inRunBadgeDot = ibDotGo.AddComponent<Image>();
        _inRunBadgeDot.sprite = _ui.CircleSprite;
        _inRunBadgeDot.color = ColRuleVanillaDot;
        _inRunBadgeDot.raycastTarget = false;

        _inRunBadgeText = _ui.CreateText(
            "Text",
            _inRunBadgeGo.transform,
            "",
            12.5f,
            ColRuleVanillaTitle,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: true,
            raycastTarget: false);
        _inRunBadgeText.overflowMode = TextOverflowModes.Ellipsis;
        var ibtrt = _inRunBadgeText.rectTransform;
        ibtrt.anchorMin = Vector2.zero;
        ibtrt.anchorMax = Vector2.one;
        ibtrt.offsetMin = new Vector2(2f, 26f);
        ibtrt.offsetMax = new Vector2(-2f, -22f);

        _inRunBadgeSubText = _ui.CreateText(
            "SubSummary",
            _inRunBadgeGo.transform,
            "",
            11.5f,
            ColRuleActiveSub,
            FontStyles.Normal,
            TextAlignmentOptions.TopLeft,
            wrap: true,
            raycastTarget: false);
        _inRunBadgeSubText.overflowMode = TextOverflowModes.Ellipsis;
        var ibsrt = _inRunBadgeSubText.rectTransform;
        ibsrt.anchorMin = new Vector2(0f, 0f);
        ibsrt.anchorMax = new Vector2(1f, 1f);
        ibsrt.offsetMin = new Vector2(12f, 6f);
        ibsrt.offsetMax = new Vector2(-10f, -32f);
        _inRunBadgeSubText.gameObject.SetActive(false);

        _inRunSideBtn = _ui.CreateButton(
            "InRunDockSideBtn",
            _inRunBadgeGo.transform,
            "贴左",
            10.5f,
            new Color(0.14f, 0.18f, 0.24f, 0.92f),
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            ToggleHudDockSide,
            borderColor: new Color(0.42f, 0.48f, 0.56f, 0.7f),
            fontStyle: FontStyles.Normal,
            align: TextAlignmentOptions.Center,
            padH: 2,
            padV: 1);
        var isbRt = (RectTransform)_inRunSideBtn.Root.transform;
        isbRt.anchorMin = new Vector2(1f, 1f);
        isbRt.anchorMax = new Vector2(1f, 1f);
        isbRt.pivot = new Vector2(1f, 1f);
        isbRt.anchoredPosition = new Vector2(-30f, -5f);
        isbRt.sizeDelta = new Vector2(38f, 20f);
        _inRunSideBtn.Root.SetActive(false);

        _inRunToggleCollapseBtn = _ui.CreateButton(
            "InRunDockCollapseBtn",
            _inRunBadgeGo.transform,
            "<",
            11f,
            new Color(0.14f, 0.18f, 0.24f, 0.92f),
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => ToggleHudDockCollapsed(isInRun: true),
            borderColor: new Color(0.42f, 0.48f, 0.56f, 0.7f),
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.Center,
            padH: 2,
            padV: 1);
        var itcRt = (RectTransform)_inRunToggleCollapseBtn.Root.transform;
        itcRt.anchorMin = new Vector2(0f, 0f);
        itcRt.anchorMax = new Vector2(1f, 0f);
        itcRt.pivot = new Vector2(0.5f, 0f);
        itcRt.anchoredPosition = new Vector2(0f, 3f);
        itcRt.sizeDelta = new Vector2(-8f, 22f);

        _inRunBadgeGo.SetActive(false);

        // 主菜单「分享码」：仅在侧边卡展开时紧贴侧边卡正下方显示（收起时隐藏，零遮挡图鉴卡牌）
        _menuShareBtn = _ui.CreateButton(
            "MenuShareCodeBtn",
            _safeViewportRoot,
            "分享码：导入 / 分享",
            12.5f,
            NativeUguiFactory.ColDefaultPillBg,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColDefaultPillText,
            () => SpOpenImportPopup(fromHud: true),
            borderColor: NativeUguiFactory.ColDefaultPillBorder,
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.Center,
            padH: 10,
            padV: 3);
        var msRt = (RectTransform)_menuShareBtn.Root.transform;
        msRt.anchorMin = new Vector2(1f, 0.5f);
        msRt.anchorMax = new Vector2(1f, 0.5f);
        msRt.pivot = new Vector2(1f, 1f);
        msRt.sizeDelta = new Vector2(170f, 28f);
        var menuShareHover = _menuShareBtn.Root.AddComponent<HudDockHoverProxy>();
        menuShareHover.OnHoverChanged = h =>
        {
            _menuShareHovered = h;
            if (h) _dockLastInteractTime = Time.unscaledTime;
        };
        _menuShareBtn.Root.SetActive(false);

        // 局内「分享这局」：仅在侧边卡展开且非战斗/非锦标赛时紧贴侧边卡下方显示（默认收起态隐藏，绝不悬在卡牌上方）
        _inRunShareBtn = _ui.CreateButton(
            "InRunShareBtn",
            _safeViewportRoot,
            "分享这局",
            12f,
            NativeUguiFactory.ColDefaultPillBg,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColDefaultPillText,
            () => SpOpenExportPopup("active", null),
            borderColor: NativeUguiFactory.ColDefaultPillBorder,
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.Center,
            padH: 8,
            padV: 2);
        var isRt = (RectTransform)_inRunShareBtn.Root.transform;
        isRt.anchorMin = new Vector2(1f, 0.5f);
        isRt.anchorMax = new Vector2(1f, 0.5f);
        isRt.pivot = new Vector2(1f, 1f);
        isRt.sizeDelta = new Vector2(104f, 26f);
        var inRunShareHover = _inRunShareBtn.Root.AddComponent<HudDockHoverProxy>();
        inRunShareHover.OnHoverChanged = h =>
        {
            _inRunShareHovered = h;
            if (h) _dockLastInteractTime = Time.unscaledTime;
        };
        _inRunShareBtn.Root.SetActive(false);

        // 局内侧边常驻「刷新」微型快捷按钮：贴在 F8 侧边耳标正上方，轻点 L1 无感刷新（<300ms），长按 1.1s L2 无缝重进
        _inRunQuickResetBtn = _ui.CreateButton(
            "InRunQuickResetBtn",
            _safeViewportRoot,
            "刷新",
            12f,
            ColRuleVanillaBg,
            ColRuleVanillaHoverBg,
            NativeUguiFactory.ColGold,
            null,
            borderColor: ColRuleVanillaBorder,
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.Center,
            padH: 4,
            padV: 2);
        var qrRt = (RectTransform)_inRunQuickResetBtn.Root.transform;
        qrRt.anchorMin = new Vector2(1f, 0.5f);
        qrRt.anchorMax = new Vector2(1f, 0.5f);
        qrRt.pivot = new Vector2(1f, 0f);
        qrRt.sizeDelta = new Vector2(HudEdgeDockMath.TuckedWidth, 38f);
        _inRunQuickResetCg = _inRunQuickResetBtn.Root.AddComponent<CanvasGroup>();
        _inRunQuickResetPress = _inRunQuickResetBtn.Root.AddComponent<HudQuickResetPressBehavior>();
        _inRunQuickResetPress.OnHoverChanged = h =>
        {
            _inRunQuickResetHovered = h;
            if (h) _dockLastInteractTime = Time.unscaledTime;
        };
        _inRunQuickResetPress.OnShortClick = () =>
        {
            BazaarLauncher.Modules.VisualQuickResetModule.Instance?.TriggerL1QuickReset("side_btn");
        };
        _inRunQuickResetPress.OnLongPress = () =>
        {
            BazaarLauncher.Modules.VisualQuickResetModule.Instance?.TriggerL2DeepReenter("side_btn_longpress");
        };
        _inRunQuickResetPress.OnHoldVisualChanged = (holding, progress) =>
        {
            UpdateQuickResetButtonLabel(holding, progress);
        };
        _inRunQuickResetBtn.Root.SetActive(false);

        // 3. 战斗界面右上角轻量倍速切换小芯片（规则浮窗移到侧边后，倍速条直接上移贴顶栏齿轮旁，不压卡牌）
        _speedChipGo = _ui.CreateBox("CombatSpeedChip", _safeViewportRoot, NativeUguiFactory.ColPanelBg, rounded: true, raycastTarget: true);
        _ui.AddOutlineOverlay(_speedChipGo.transform, NativeUguiFactory.ColGoldDim);
        _speedChipRt = (RectTransform)_speedChipGo.transform;
        _speedChipRt.anchorMin = new Vector2(1f, 1f);
        _speedChipRt.anchorMax = new Vector2(1f, 1f);
        _speedChipRt.pivot = new Vector2(1f, 1f);
        _speedChipRt.anchoredPosition = new Vector2(-132f, -10f);
        _speedChipRt.sizeDelta = new Vector2(304f, 30f);

        var scRow = _speedChipGo.AddComponent<HorizontalLayoutGroup>();
        scRow.padding = new RectOffset(8, 6, 4, 4);
        scRow.spacing = 4f;
        scRow.childAlignment = TextAnchor.MiddleCenter;
        scRow.childControlWidth = true;
        scRow.childControlHeight = true;
        scRow.childForceExpandWidth = false;

        var scTitle = _ui.CreateText("Tag", _speedChipGo.transform, "倍速", 13f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
        NativeUguiFactory.SetLayout(scTitle.gameObject, minW: 36f, prefW: 36f, minH: 24f);

        for (int i = 0; i < SpeedChipValues.Length; i++)
        {
            float spd = SpeedChipValues[i];
            string chipLbl = spd < 0.99f ? "0.5x" : $"{spd:0}x";
            var btn = _ui.CreateButton(
                "Btn" + chipLbl,
                _speedChipGo.transform,
                chipLbl,
                13f,
                NativeUguiFactory.ColBtnNormal,
                NativeUguiFactory.ColBtnHover,
                NativeUguiFactory.ColCream,
                () => OnCombatSpeedChipClicked(spd),
                borderColor: new Color(0.45f, 0.38f, 0.22f, 0.8f),
                fontStyle: FontStyles.Bold,
                padH: 4,
                padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 44f, prefW: 48f, flexW: 1f, minH: 24f, prefH: 26f);
            _speedChipButtons[i] = btn;
        }
        _speedChipGo.SetActive(false);

        // 4. 锦标赛非战斗阶段 PvP 同步等待横幅（紧邻只读小徽章下方，仅等待对手时显示）
        _tourneyWaitBannerGo = _ui.CreateBox("TourneyWaitBanner", _safeViewportRoot, NativeUguiFactory.ColPanelBg, rounded: true, raycastTarget: false);
        _ui.AddOutlineOverlay(_tourneyWaitBannerGo.transform, NativeUguiFactory.ColGold);
        _tourneyWaitBannerRt = (RectTransform)_tourneyWaitBannerGo.transform;
        _tourneyWaitBannerRt.anchorMin = new Vector2(1f, 1f);
        _tourneyWaitBannerRt.anchorMax = new Vector2(1f, 1f);
        _tourneyWaitBannerRt.pivot = new Vector2(1f, 1f);
        _tourneyWaitBannerRt.anchoredPosition = new Vector2(-132f, -50f);
        _tourneyWaitBannerRt.sizeDelta = new Vector2(316f, 52f);

        var wbDotGo = new GameObject("Dot", typeof(RectTransform));
        wbDotGo.transform.SetParent(_tourneyWaitBannerGo.transform, worldPositionStays: false);
        var wbdrt = (RectTransform)wbDotGo.transform;
        wbdrt.anchorMin = new Vector2(0f, 0.5f);
        wbdrt.anchorMax = new Vector2(0f, 0.5f);
        wbdrt.pivot = new Vector2(0.5f, 0.5f);
        wbdrt.anchoredPosition = new Vector2(16f, 0f);
        wbdrt.sizeDelta = new Vector2(10f, 10f);
        _tourneyWaitBannerDot = wbDotGo.AddComponent<Image>();
        _tourneyWaitBannerDot.sprite = _ui.CircleSprite;
        _tourneyWaitBannerDot.color = NativeUguiFactory.ColGold;
        _tourneyWaitBannerDot.raycastTarget = false;

        _tourneyWaitTitleText = _ui.CreateText(
            "Title",
            _tourneyWaitBannerGo.transform,
            "",
            13f,
            NativeUguiFactory.ColGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: false,
            raycastTarget: false);
        _tourneyWaitTitleText.overflowMode = TextOverflowModes.Ellipsis;
        var wtrt = _tourneyWaitTitleText.rectTransform;
        wtrt.anchorMin = new Vector2(0f, 0.5f);
        wtrt.anchorMax = new Vector2(1f, 1f);
        wtrt.offsetMin = new Vector2(28f, 0f);
        wtrt.offsetMax = new Vector2(-10f, -4f);

        _tourneyWaitSubText = _ui.CreateText(
            "Sub",
            _tourneyWaitBannerGo.transform,
            "",
            11.5f,
            NativeUguiFactory.ColCream,
            FontStyles.Normal,
            TextAlignmentOptions.MidlineLeft,
            wrap: false,
            raycastTarget: false);
        _tourneyWaitSubText.overflowMode = TextOverflowModes.Ellipsis;
        var wsrt = _tourneyWaitSubText.rectTransform;
        wsrt.anchorMin = new Vector2(0f, 0f);
        wsrt.anchorMax = new Vector2(1f, 0.5f);
        wsrt.offsetMin = new Vector2(28f, 4f);
        wsrt.offsetMax = new Vector2(-10f, 0f);
        _tourneyWaitBannerGo.SetActive(false);

        // 4. 局内底部技能栏旁「+N · 全部技能」快捷入口按钮（Wave173 海量技能栏溢出样式优化）
        BuildSkillOverflowHudEntryButton();
    }

    private void EnsureModalBuilt()
    {
        if (_modalBuilt && _modalPanelRoot != null) return;
        _modalBuilt = true;
        EnsureHudBuilt();

        _modalCanvas = _ui.CreateOverlayCanvas("BazaarCustomRulesModalCanvas", _uiRootGo.transform, sortingOrder: 500);
        _modalRaycaster = _modalCanvas.GetComponent<GraphicRaycaster>();
        _modalCanvas.enabled = false;
        if (_modalRaycaster != null) _modalRaycaster.enabled = false;

        _modalPanelRoot = new GameObject("ModalRoot", typeof(RectTransform));
        _modalPanelRoot.transform.SetParent(_modalCanvas.transform, worldPositionStays: false);
        NativeUguiFactory.StretchFill((RectTransform)_modalPanelRoot.transform);

        // 背景遮罩作为 MainWindow 同级兄弟节点，防止窗口内点击事件冒泡误关闭
        var backdropGo = _ui.CreateBox("Backdrop", _modalPanelRoot.transform, NativeUguiFactory.ColBackdrop, rounded: false, raycastTarget: true);
        NativeUguiFactory.StretchFill((RectTransform)backdropGo.transform);
        var backdropBtn = backdropGo.AddComponent<Button>();
        backdropBtn.transition = Selectable.Transition.None;
        backdropBtn.onClick.AddListener(ClosePanel);

        // 中央暗金主卡片
        var win = _ui.CreateCard(
            "MainWindow",
            _modalPanelRoot.transform,
            NativeUguiFactory.ColPanelBg,
            NativeUguiFactory.ColGold,
            padH: 14,
            padV: 12,
            spacing: 8f);
        var wrt = (RectTransform)win.transform;
        _modalWindowRt = wrt;
        wrt.anchorMin = new Vector2(0.5f, 0.5f);
        wrt.anchorMax = new Vector2(0.5f, 0.5f);
        wrt.pivot = new Vector2(0.5f, 0.5f);
        wrt.sizeDelta = new Vector2(1260f, 880f);
        FitModalWindowToSafeViewport();
        // 阻止点击卡片内部穿透到背景遮罩
        win.GetComponent<Image>().raycastTarget = true;

        BuildModalHeader(win.transform);
        BuildModalTabBar(win.transform);

        _mainScroll = _ui.CreateScrollView("MainScroll", win.transform);
        NativeUguiFactory.SetLayout(_mainScroll.Root, flexH: 1f, minH: 240f);

        _normalTabContainer = _ui.CreateVerticalGroup("NormalTabContainer", _mainScroll.Content, spacing: 10f);
        BuildNormalTabBody(_normalTabContainer.transform);

        _tournamentTabContainer = _ui.CreateVerticalGroup("TournamentTabContainer", _mainScroll.Content, spacing: 10f);
        BuildTournamentTabBody(_tournamentTabContainer.transform);

        BuildExtendedTabs(_mainScroll.Content);

        BuildBottomStatusBar(win.transform);

        _modalPanelRoot.SetActive(false);
    }

    private void BuildModalHeader(Transform parent)
    {
        var bar = _ui.CreateCard("TopHeader", parent, NativeUguiFactory.ColHeaderBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 7, spacing: 6f);
        NativeUguiFactory.SetLayout(bar, minH: 66f);

        var row = _ui.CreateHorizontalRow("HeaderRow", bar.transform, spacing: 7f);

        var title = _ui.CreateText("Title", row.transform, "大盗扎 · 控制台", 17.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        title.enableAutoSizing = true;
        title.fontSizeMin = 14f;
        title.fontSizeMax = 17.5f;
        NativeUguiFactory.SetLayout(title.gameObject, minW: 146f, prefW: 162f, minH: 36f);

        // 显眼【总览状态灯】（高度给足 50px，避免中文粗体行高超过半高被 TMP Ellipsis 整行裁切）
        var lamp = _ui.CreateBox("OverviewStatusLamp", row.transform, NativeUguiFactory.ColDefaultPillBg, rounded: true, raycastTarget: false);
        _overviewLampBg = lamp.GetComponent<Image>();
        _overviewLampBorder = _ui.AddOutlineOverlay(lamp.transform, NativeUguiFactory.ColDefaultPillBorder);
        NativeUguiFactory.SetLayout(lamp, minW: 210f, flexW: 1f, minH: 48f, prefH: 50f);

        var dotGo = new GameObject("Dot", typeof(RectTransform));
        dotGo.transform.SetParent(lamp.transform, worldPositionStays: false);
        var drt = (RectTransform)dotGo.transform;
        drt.anchorMin = new Vector2(0f, 0.5f);
        drt.anchorMax = new Vector2(0f, 0.5f);
        drt.pivot = new Vector2(0.5f, 0.5f);
        drt.anchoredPosition = new Vector2(18f, 0f);
        drt.sizeDelta = new Vector2(12f, 12f);
        _overviewLampDot = dotGo.AddComponent<Image>();
        _overviewLampDot.sprite = _ui.CircleSprite;
        _overviewLampDot.color = NativeUguiFactory.ColDefaultPillBorder;
        _overviewLampDot.raycastTarget = false;

        _overviewLampTitle = _ui.CreateText("LampTitle", lamp.transform, "官方标准规则", 13.5f, NativeUguiFactory.ColDefaultPillText, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        var ltrt = _overviewLampTitle.rectTransform;
        ltrt.anchorMin = new Vector2(0f, 0.48f);
        ltrt.anchorMax = new Vector2(1f, 1f);
        ltrt.offsetMin = new Vector2(34f, 0f);
        ltrt.offsetMax = new Vector2(-10f, -2f);

        _overviewLampDetail = _ui.CreateText("LampDetail", lamp.transform, "未开启任何自定义", 11.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: false);
        var ldrt = _overviewLampDetail.rectTransform;
        ldrt.anchorMin = new Vector2(0f, 0f);
        ldrt.anchorMax = new Vector2(1f, 0.48f);
        ldrt.offsetMin = new Vector2(34f, 2f);
        ldrt.offsetMax = new Vector2(-10f, 0f);

        // 显眼【恢复官方默认】按钮
        _btnResetAllOfficial = _ui.CreateButton(
            "BtnResetAllOfficial",
            row.transform,
            "恢复官方默认",
            12.5f,
            NativeUguiFactory.ColDangerBg,
            new Color(0.56f, 0.16f, 0.18f, 1f),
            NativeUguiFactory.ColCream,
            OnOneClickResetOfficialClicked,
            borderColor: NativeUguiFactory.ColDangerBorder,
            fontStyle: FontStyles.Bold,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(_btnResetAllOfficial.Root, minW: 112f, prefW: 120f, minH: 36f, prefH: 38f);

        _headerAccountText = _ui.CreateText("AccountInfo", row.transform, "", 12.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(_headerAccountText.gameObject, minW: 80f, prefW: 100f, minH: 34f);

        // 右上常驻 5 键（与 Android 浮窗顶栏 1:1 对齐）：[上报] [大厅] [贴边/回球] [设置] [收起]
        var btnUploadDiag = _ui.CreateButton(
            "BtnHeaderUploadDiag",
            row.transform,
            "上报",
            12.8f,
            new Color(0.08f, 0.37f, 0.26f, 1f),
            new Color(0.12f, 0.49f, 0.35f, 1f),
            new Color(0.93f, 0.99f, 0.96f, 1f),
            UploadDiagnosticReportToServer,
            borderColor: NativeUguiFactory.ColEmeraldText,
            fontStyle: FontStyles.Bold,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(btnUploadDiag.Root, minW: 58f, prefW: 64f, minH: 36f, prefH: 38f);

        var btnReturnLobby = _ui.CreateButton(
            "BtnHeaderReturnLobby",
            row.transform,
            "大厅",
            12.8f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            ReturnToMainMenuFromF8,
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(btnReturnLobby.Root, minW: 58f, prefW: 64f, minH: 36f, prefH: 38f);

        _btnModalDockToggle = _ui.CreateButton(
            "BtnModalDockToggle",
            row.transform,
            "贴边",
            12.8f,
            new Color(0.16f, 0.14f, 0.09f, 1f),
            new Color(0.25f, 0.21f, 0.13f, 1f),
            NativeUguiFactory.ColGold,
            OnModalDockToggleClicked,
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(_btnModalDockToggle.Root, minW: 58f, prefW: 64f, minH: 36f, prefH: 38f);

        var btnSettings = _ui.CreateButton(
            "BtnHeaderSettings",
            row.transform,
            "设置",
            12.8f,
            new Color(0.15f, 0.19f, 0.26f, 1f),
            new Color(0.22f, 0.28f, 0.38f, 1f),
            NativeUguiFactory.ColGold,
            () => OpenNativeGameSettings(scrollToDadaozha: true),
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(btnSettings.Root, minW: 58f, prefW: 64f, minH: 36f, prefH: 38f);

        var btnClose = _ui.CreateButton(
            "BtnClose",
            row.transform,
            "收起",
            12.8f,
            new Color(0.37f, 0.11f, 0.11f, 1f),
            new Color(0.49f, 0.16f, 0.16f, 1f),
            new Color(0.99f, 0.65f, 0.65f, 1f),
            ClosePanel,
            borderColor: NativeUguiFactory.ColDangerBorder,
            fontStyle: FontStyles.Bold,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(btnClose.Root, minW: 58f, prefW: 64f, minH: 36f, prefH: 38f);

        RefreshModalDockToggleVisual();
    }

    private void OpenNativeGameSettings() => OpenNativeGameSettings(scrollToDadaozha: true);

    private void OpenNativeGameSettings(bool scrollToDadaozha)
    {
        ClosePanel();
        BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
        {
            try
            {
                var popupType = AccessTools.TypeByName("TheBazaar.PopupManager");
                if (popupType == null) return;

                object pm = null;
                var servicesType = AccessTools.TypeByName("TheBazaar.AppFramework.Services");
                if (servicesType != null)
                {
                    var getM = servicesType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                    if (getM != null)
                    {
                        try { pm = getM.MakeGenericMethod(popupType).Invoke(null, null); } catch { }
                    }
                }
                pm ??= UnityEngine.Object.FindFirstObjectByType(popupType);
                if (pm != null)
                {
                    var showM = popupType.GetMethod("ShowSettings", BindingFlags.Public | BindingFlags.Instance);
                    showM?.Invoke(pm, new object[] { null });
                    if (scrollToDadaozha && this != null && isActiveAndEnabled)
                    {
                        StartCoroutine(SelectDadaozhaTabWhenOptionsReady());
                    }
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("OpenNativeGameSettings: " + ex.Message);
            }
        });
    }

    private System.Collections.IEnumerator SelectDadaozhaTabWhenOptionsReady()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            yield return null;
            if (TrySelectDadaozhaOptionsTabOnce())
            {
                yield break;
            }
        }
    }

    private static bool TrySelectDadaozhaOptionsTabOnce()
    {
        try
        {
            Type optType = GameInspector.FindTypeSafe("OptionsDialogController", "TheBazaar.OptionsDialogController");
            Component optDialog = optType != null
                ? UnityEngine.Object.FindFirstObjectByType(optType, FindObjectsInactive.Include) as Component
                : null;
            if (optDialog == null || !optDialog.gameObject.activeInHierarchy) return false;

            const string navName = BazaarLauncher.Modules.NativeOptionsDadaozhaSection.NavButtonGoName;
            Transform navTr = null;
            Transform[] allTr = optDialog.GetComponentsInChildren<Transform>(includeInactive: true);
            for (int i = 0; i < allTr.Length; i++)
            {
                if (allTr[i] != null && string.Equals(allTr[i].name, navName, StringComparison.Ordinal))
                {
                    navTr = allTr[i];
                    break;
                }
            }
            if (navTr == null) return false;

            if (navTr.TryGetComponent<Toggle>(out var navToggle))
            {
                navToggle.isOn = true;
            }

            Type spyType = GameInspector.FindTypeSafe("TheBazaar.UI.Components.ScrollSpyController", "ScrollSpyController");
            Component scrollSpy = spyType != null ? optDialog.GetComponentInChildren(spyType, includeInactive: true) : null;
            if (scrollSpy != null && spyType != null)
            {
                FieldInfo entriesFi = spyType.GetField("_entries", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (entriesFi?.GetValue(scrollSpy) is Array entries && entries.Length > 0)
                {
                    MethodInfo scrollToM = spyType.GetMethod(
                        "ScrollToSection",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null,
                        new[] { typeof(int), typeof(bool) },
                        null);
                    scrollToM?.Invoke(scrollSpy, new object[] { entries.Length - 1, true });
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void BuildModalTabBar(Transform parent)
    {
        var row = _ui.CreateHorizontalRow("TabBar", parent, spacing: 6f);
        NativeUguiFactory.SetLayout(row, minH: 36f);

        // 双端 100% 同构扁平 4 栏：模式玩法 · 沙盒发卡 · Mod · 社交（同名、同位、同序）
        _tabNormalBtn = _ui.CreateButton(
            "TabNormal",
            row.transform,
            "模式玩法",
            14f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () => SwitchTab(UiTab.Normal),
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_tabNormalBtn.Root, minW: 120f, prefW: 132f, minH: 36f, prefH: 36f);

        _tabSandboxBtn = _ui.CreateButton(
            "TabSandbox",
            row.transform,
            "沙盒发卡",
            14f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => SwitchTab(UiTab.Sandbox),
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_tabSandboxBtn.Root, minW: 120f, prefW: 132f, minH: 36f, prefH: 36f);

        _tabWorkshopBtn = _ui.CreateButton(
            "TabWorkshop",
            row.transform,
            "Mod",
            14f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => SwitchTab(UiTab.Workshop),
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_tabWorkshopBtn.Root, minW: 108f, prefW: 120f, minH: 36f, prefH: 36f);

        _tabSocialBtn = _ui.CreateButton(
            "TabSocial",
            row.transform,
            "社交",
            14f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => SwitchTab(UiTab.Social),
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_tabSocialBtn.Root, minW: 108f, prefW: 120f, minH: 36f, prefH: 36f);

        // 动态锦标赛房规页签：仅在已加入锦标赛房间或锦标赛对局内浮现，告别常驻空页霸屏
        _tabTournamentBtn = _ui.CreateButton(
            "TabTournament",
            row.transform,
            "锦标赛房规",
            13.5f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColGold,
            () => SwitchTab(UiTab.Tournament),
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_tabTournamentBtn.Root, minW: 118f, prefW: 126f, minH: 36f, prefH: 36f);
        _tabTournamentBtn.Root.SetActive(false);

        var spacer = new GameObject("Spacer", typeof(RectTransform));
        spacer.transform.SetParent(row.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(spacer, flexW: 1f);

        _btnRefreshCatalog = _ui.CreateButton(
            "BtnRefresh",
            row.transform,
            "刷新",
            13.5f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            OnRefreshClicked,
            borderColor: NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(_btnRefreshCatalog.Root, minW: 72f, prefW: 78f, minH: 34f, prefH: 36f);
    }

    private void BuildNormalTabBody(Transform parent)
    {
        // 顶部快捷操作条
        var bar = _ui.CreateCard("NormalActionBar", parent, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 8);
        var row = _ui.CreateHorizontalRow("Row", bar.transform, spacing: 8f);
        var info = _ui.CreateText("Info", row.transform, "玩法模式与规则（修改后下局生效 · 更多设置见 ESC → 设置 → 大盗扎）", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(info.gameObject, flexW: 1f, minH: 30f);

        var btnStd = _ui.CreateButton(
            "BtnStd",
            row.transform,
            "恢复标准默认",
            13f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () =>
            {
                _normalRules.ResetToStandardValues(preserveArchetypeAndLobbyFlags: false);
                _normalBuf.SyncFromRules(_normalRules);
                _normalDirty = true;
                _normalEditSeq++;
                SetStatus("已恢复标准默认草稿，点击「保存配置」或关闭面板将自动保存（下局生效）。", isError: false);
                RefreshModalContentsIfOpen();
            });
        NativeUguiFactory.SetLayout(btnStd.Root, minW: 126f, prefW: 136f, minH: 32f);

        _btnSaveNormal = _ui.CreateButton(
            "BtnSaveNormal",
            row.transform,
            "保存配置（下局生效）",
            13.5f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () => SaveNormalRulesAsync(autoTriggered: false),
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_btnSaveNormal.Root, minW: 176f, prefW: 186f, minH: 32f);

        // 局内只读横幅：当局进行中时区分「本局生效规则」与「下方下局配置」
        _normalActiveRunBannerGo = _ui.CreateCard("ActiveRunAuthorityBanner", parent, ColRuleActiveBg, ColRuleActiveBorder, padH: 12, padV: 8, spacing: 4f);
        _normalActiveRunBannerTitle = _ui.CreateText("Title", _normalActiveRunBannerGo.transform, "本局生效规则（下方修改将在下局生效）", 14f, ColRuleActiveTitle, FontStyles.Bold);
        _normalActiveRunBannerDetail = _ui.CreateText("Detail", _normalActiveRunBannerGo.transform, "", 12.5f, NativeUguiFactory.ColCream, wrap: true);
        _normalActiveRunBannerGo.SetActive(false);

        // 首屏高亮 5 核心主模式 + 独立无尽 + 3 套预设 + 折叠更多娱乐模式 + 折叠进阶规则/流派/种子编排
        _normalWidgets = BuildRuleEditorSections(
            parent,
            isTournament: false,
            () => _normalRules,
            () => _normalBuf,
            onEdited: MarkNormalRulesDirtyAndRefresh);
    }

    private void BuildTournamentTabBody(Transform parent)
    {
        // 0. 房主与所有参赛成员共享的「个人流派倾向」卡（全模式同一套开局一次锁定规则，不写入房间公共规则）
        _tourneyPersonalArchetypeGrid = BuildArchetypeTendencyCard(
            parent,
            () => _normalRules,
            isPreRunPrompt: false,
            isPersonalSharedCard: true);

        // 1. 锦标赛房主规则本地持久化 & 3 槽位预设模板卡片
        var presetCard = _ui.CreateCard("TourneyPresetCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 8f);
        var pHeader = _ui.CreateHorizontalRow("PresetHeader", presetCard.transform, spacing: 8f);
        var pTitle = _ui.CreateText("Title", pHeader.transform, "房主规则方案（自动记忆 · 3 个方案槽）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(pTitle.gameObject, flexW: 1f, minH: 28f);

        var btnLoadLast = _ui.CreateButton(
            "BtnLoadLast",
            pHeader.transform,
            "加载上次记忆规则",
            13.5f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            OnLoadLastTournamentRulesClicked,
            borderColor: NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnLoadLast.Root, minW: 162f, prefW: 168f, minH: 30f);

        var btnResetTourney = _ui.CreateButton(
            "BtnResetTourney",
            pHeader.transform,
            "恢复锦标赛默认",
            13.5f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            OnResetTournamentOnlyClicked,
            borderColor: NativeUguiFactory.ColDangerBorder);
        NativeUguiFactory.SetLayout(btnResetTourney.Root, minW: 132f, prefW: 140f, minH: 30f);

        _presetMemoryStatusText = _ui.CreateText("MemoryStatus", presetCard.transform, "", 13f, NativeUguiFactory.ColMuted);
        NativeUguiFactory.SetLayout(_presetMemoryStatusText.gameObject, minH: 22f);

        for (int i = 0; i < TournamentPresetStore.SlotCount; i++)
        {
            int slotIdx = i;
            var slotRow = _ui.CreateCard($"PresetSlot_{i}", presetCard.transform, NativeUguiFactory.ColSubCardBg, null, padH: 10, padV: 6, spacing: 4f);
            var h = _ui.CreateHorizontalRow("Row", slotRow.transform, spacing: 8f);

            var tag = _ui.CreateText("Tag", h.transform, $"槽位 {i + 1}", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
            NativeUguiFactory.SetLayout(tag.gameObject, minW: 52f, prefW: 54f, minH: 28f);

            var nameIn = _ui.CreateInputField("SlotName", h.transform, "输入预设名称...", $"预设方案 {i + 1}", fontSize: 13.5f, charLimit: 24);
            NativeUguiFactory.SetLayout(nameIn.gameObject, minW: 180f, prefW: 190f, minH: 28f);
            nameIn.onEndEdit.AddListener(v =>
            {
                TournamentPresetStore.RenamePresetSlot(slotIdx, v);
                RefreshPresetSlotsUi();
            });

            var sumTxt = _ui.CreateText("Summary", h.transform, "（空槽位）", 13f, NativeUguiFactory.ColMuted, wrap: false);
            NativeUguiFactory.SetLayout(sumTxt.gameObject, minW: 260f, flexW: 1f, minH: 28f);

            var btnSaveSlot = _ui.CreateButton(
                "BtnSaveSlot",
                h.transform,
                "存入当前",
                13f,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover,
                Color.white,
                () => OnSaveTournamentPresetSlot(slotIdx),
                fontStyle: FontStyles.Bold);
            NativeUguiFactory.SetLayout(btnSaveSlot.Root, minW: 88f, prefW: 92f, minH: 28f);

            var btnLoadSlot = _ui.CreateButton(
                "BtnLoadSlot",
                h.transform,
                "载入并应用",
                13f,
                NativeUguiFactory.ColBtnNormal,
                NativeUguiFactory.ColBtnHover,
                NativeUguiFactory.ColCream,
                () => OnLoadTournamentPresetSlot(slotIdx));
            NativeUguiFactory.SetLayout(btnLoadSlot.Root, minW: 96f, prefW: 102f, minH: 28f);

            var btnClearSlot = _ui.CreateButton(
                "BtnClearSlot",
                h.transform,
                "清空",
                13f,
                NativeUguiFactory.ColBtnNormal,
                NativeUguiFactory.ColBtnHover,
                NativeUguiFactory.ColMuted,
                () => OnClearTournamentPresetSlot(slotIdx));
            NativeUguiFactory.SetLayout(btnClearSlot.Root, minW: 60f, prefW: 64f, minH: 28f);

            _presetSlots[i] = new PresetSlotWidgets
            {
                SlotIndex = i,
                NameInput = nameIn,
                SummaryText = sumTxt,
                SaveBtn = btnSaveSlot,
                LoadBtn = btnLoadSlot,
                ClearBtn = btnClearSlot,
            };
        }

        // 2. 未进入房间引导卡片
        _tourneyNoLobbyCard = _ui.CreateCard("TourneyNoLobbyCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 12, spacing: 8f);
        _ui.CreateText("Title", _tourneyNoLobbyCard.transform, "未检测到当前锦标赛房间", 16f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _ui.CreateText("Desc", _tourneyNoLobbyCard.transform,
            "请先在游戏主界面选择「锦标赛」创建房间或通过房间码加入。房主建房/入厅时将自动加载最近记忆规则并同步到全房。",
            14f, NativeUguiFactory.ColCream);
        var detectBtn = _ui.CreateButton(
            "BtnDetectLobby",
            _tourneyNoLobbyCard.transform,
            "立即检测所在锦标赛房间",
            14f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () => RefreshTournamentLobbyAsync(forceOverwriteHostDraft: true),
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(detectBtn.Root, minW: 224f, prefW: 230f, minH: 34f);

        // 3. 房间详情与房主编辑 / 成员只读公示区
        _tourneyLobbyActiveCard = _ui.CreateVerticalGroup("TourneyLobbyActive", parent, spacing: 8f);

        var infoBar = _ui.CreateCard("LobbyInfoBar", _tourneyLobbyActiveCard.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 8);
        var infoRow = _ui.CreateHorizontalRow("Row", infoBar.transform, spacing: 8f);
        _tourneyLobbyHeaderText = _ui.CreateText("LobbyHeader", infoRow.transform, "", 14.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(_tourneyLobbyHeaderText.gameObject, flexW: 1f, minH: 30f);

        _btnSaveLobbyHeader = _ui.CreateButton(
            "BtnSaveLobbyHeader",
            infoRow.transform,
            "保存并广播规则到全房",
            14f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            SaveLobbyRulesAsync,
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_btnSaveLobbyHeader.Root, minW: 214f, prefW: 220f, minH: 32f);

        // 房间本场 Mod 横幅（房主与所有成员均可见，支持一键同步/全部下载到本地）
        BuildTournamentRoomModBanner(_tourneyLobbyActiveCard.transform);

        // 房主编辑体
        _tourneyHostBody = _ui.CreateVerticalGroup("TourneyHostBody", _tourneyLobbyActiveCard.transform, spacing: 8f);
        BuildTournamentHostControls(_tourneyHostBody.transform);
        _lobbyWidgets = BuildRuleEditorSections(
            _tourneyHostBody.transform,
            isTournament: true,
            () => _lobbyRules,
            () => _lobbyBuf,
            onEdited: () =>
            {
                _lobbyDirty = true;
                RefreshSummaryIndicators();
            });

        var bottomSaveRow = _ui.CreateHorizontalRow("BottomSaveRow", _tourneyHostBody.transform, spacing: 8f);
        var sp = new GameObject("Spacer", typeof(RectTransform));
        sp.transform.SetParent(bottomSaveRow.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(sp, flexW: 1f);
        _btnSaveLobbyBottom = _ui.CreateButton(
            "BtnSaveLobbyBottom",
            bottomSaveRow.transform,
            "保存并广播规则到全房",
            15f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            SaveLobbyRulesAsync,
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_btnSaveLobbyBottom.Root, minW: 236f, prefW: 244f, minH: 38f);

        // 成员只读公示体
        _tourneyMemberBody = _ui.CreateCard("TourneyMemberBody", _tourneyLobbyActiveCard.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 12, spacing: 6f);
        _ui.CreateText("NoticeTitle", _tourneyMemberBody.transform, "《本场锦标赛房主规则公示》（每 2.5 秒自动同步，仅房主可修改）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _tourneyMemberSummaryText = _ui.CreateText("MemberSummary", _tourneyMemberBody.transform, "", 14f, NativeUguiFactory.ColCream);
        NativeUguiFactory.SetLayout(_tourneyMemberSummaryText.gameObject, minH: 120f);
        var memberActionRow = _ui.CreateHorizontalRow("MemberModActions", _tourneyMemberBody.transform, spacing: 8f);
        var btnRetrySync = _ui.CreateButton("RetrySyncRoomMods", memberActionRow.transform, "重试同步房间 Mod", 13.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () => SyncCurrentLobbyRequiredModsAsync(force: true));
        NativeUguiFactory.SetLayout(btnRetrySync.Root, minW: 156f, prefW: 170f, minH: 30f);
    }

    private void BuildTournamentHostControls(Transform parent)
    {
        var capCard = _ui.CreateCard("LobbyCapCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 6f);
        _ui.CreateText("Title", capCard.transform, "房主大厅容量与机器人管理", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);

        var row = _ui.CreateHorizontalRow("CapAndBots", capCard.transform, spacing: 6f);
        var capLbl = _ui.CreateText("CapLbl", row.transform, "赛制容量：", 14f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(capLbl.gameObject, minW: 78f, prefW: 80f, minH: 30f);

        _btnCap8 = _ui.CreateButton("Cap8", row.transform, "8人标准", 13.5f, NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
        {
            _lobbyRules.PlayerCap = 8;
            _lobbyDirty = true;
            RefreshModalContentsIfOpen();
        }, fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_btnCap8.Root, minW: 96f, prefW: 102f, minH: 30f);

        _btnCap10 = _ui.CreateButton("Cap10", row.transform, "10人缓冲", 13.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            _lobbyRules.PlayerCap = 10;
            _lobbyDirty = true;
            RefreshModalContentsIfOpen();
        }, fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_btnCap10.Root, minW: 96f, prefW: 102f, minH: 30f);

        // D6-P1-02：补齐 2..16 人数微调按钮（不限制为 8/10 死值）
        var btnCapDec = _ui.CreateButton("CapDec", row.transform, "-1人", 12.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            _lobbyRules.PlayerCap = Math.Clamp(_lobbyRules.PlayerCap - 1, 2, 16);
            _lobbyDirty = true;
            RefreshModalContentsIfOpen();
        }, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnCapDec.Root, minW: 48f, prefW: 52f, minH: 30f);

        var btnCapInc = _ui.CreateButton("CapInc", row.transform, "+1人", 12.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            _lobbyRules.PlayerCap = Math.Clamp(_lobbyRules.PlayerCap + 1, 2, 16);
            _lobbyDirty = true;
            RefreshModalContentsIfOpen();
        }, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnCapInc.Root, minW: 48f, prefW: 52f, minH: 30f);

        var botLbl = _ui.CreateText("BotLbl", row.transform, "   机器人：", 14f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(botLbl.gameObject, minW: 86f, prefW: 88f, minH: 30f);

        void AddBotBtn(string label, string action, bool primary = false, float width = 94f)
        {
            var b = _ui.CreateButton(
                "Bot_" + action,
                row.transform,
                label,
                13.5f,
                primary ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                primary ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover,
                primary ? Color.white : NativeUguiFactory.ColCream,
                () => SendLobbyBotActionAsync(action),
                fontStyle: primary ? FontStyles.Bold : FontStyles.Normal);
            NativeUguiFactory.SetLayout(b.Root, minW: width, prefW: width + 4f, minH: 30f);
        }

        AddBotBtn("+1 机器人", "add");
        AddBotBtn("一键补满", "fill", primary: true, width: 104f);
        AddBotBtn("-1 机器人", "remove");
        AddBotBtn("清空机器人", "clear", width: 102f);

        _tourneyHostMembersText = _ui.CreateText("Members", capCard.transform, "", 13f, NativeUguiFactory.ColMuted);

        var swCard = _ui.CreateCard("TourneyCoreSwitches", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 6f);
        _ui.CreateText("Title", swCard.transform, "锦标赛核心赛制开关", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);

        _togBotLock = _ui.CreateToggle("BotLock", swCard.transform, "机器人保留 1 点声望不淘汰", true, v =>
        {
            _lobbyRules.BotNonLethalPrestigeLock = v;
            _lobbyDirty = true;
            RefreshSummaryIndicators();
        });
        _togMatch4 = _ui.CreateToggle("Match4", swCard.transform, "4 轮内必匹配真人对手", true, v =>
        {
            _lobbyRules.HumanMatchEvery4Rounds = v;
            _lobbyDirty = true;
            RefreshSummaryIndicators();
        });
        _togLastHuman = _ui.CreateToggle("LastHuman", swCard.transform, "最后存活真人获胜", true, v =>
        {
            _lobbyRules.LastHumanStandingMode = v;
            _lobbyDirty = true;
            RefreshSummaryIndicators();
        });
        _togAllowTendency = _ui.CreateToggle("AllowTendency", swCard.transform, "允许自选流派倾向（最多 3 项）", true, v =>
        {
            _lobbyRules.AllowTendencySelection = v;
            _lobbyDirty = true;
            RefreshSummaryIndicators();
        });

        // 房主选择本房使用的社区/服务器 Mod
        BuildTournamentHostModPickerCard(parent);
    }

    // ── 共享规则区块构建器（流派倾向 / 野怪 / 开局数值 / 固定卡牌 / 事件倍率）──

    private ArchetypeGridWidgets BuildArchetypeTendencyCard(
        Transform parent, Func<CustomRunRuleSet> getRules, bool isPreRunPrompt, bool isPersonalSharedCard = false)
    {
        var card = _ui.CreateCard("ArchetypeCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 6f);
        var w = new ArchetypeGridWidgets { GetRules = getRules, IsPersonalSharedCard = isPersonalSharedCard };

        var top = _ui.CreateHorizontalRow("Header", card.transform, spacing: 8f);
        w.HeaderText = _ui.CreateText("Title", top.transform, "流派倾向多选（0-3 项）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(w.HeaderText.gameObject, flexW: 1f, minH: 26f);

        if (!isPreRunPrompt)
        {
            w.LockNowBtn = _ui.CreateButton("BtnLockOpeningArch", top.transform, "确认锁定本局", 13f,
                NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                {
                    var r = getRules();
                    LockOpeningTendencyOnActiveRunAsync(r?.SelectedArchetypeMask ?? 0UL, closePromptAfter: true);
                }, fontStyle: FontStyles.Bold);
            NativeUguiFactory.SetLayout(w.LockNowBtn.Root, minW: 118f, prefW: 124f, minH: 26f);
            w.LockNowBtn.Root.SetActive(false);
        }

        w.ClearBtn = _ui.CreateButton("BtnClearArch", top.transform, "清空倾向", 13f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            var r = getRules();
            if (r != null) r.SelectedArchetypeMask = 0UL;
            if (!isPreRunPrompt && !IsOpeningEditableInRun())
            {
                SchedulePersonalTendencySync();
            }
            RefreshArchetypeGrid(w, getRules());
            RefreshSummaryIndicators();
        });
        NativeUguiFactory.SetLayout(w.ClearBtn.Root, minW: 88f, prefW: 92f, minH: 26f);

        w.DescText = _ui.CreateText("Desc", card.transform,
            isPersonalSharedCard
                ? "仅对自己生效，对应流派出现概率提升（进局第 1 小时后锁定）。"
                : "对应流派出现概率提升（进局第 1 小时后锁定）。",
            13f, NativeUguiFactory.ColMuted);

        if (!isPreRunPrompt)
        {
            w.PromptBeforeRunToggle = _ui.CreateToggle("PromptBeforeRun", card.transform,
                "开局自动弹窗选择流派倾向",
                true,
                v =>
                {
                    var r = getRules();
                    if (r != null) r.PromptTendencyBeforeRun = v;
                    if (_normalRules != null)
                    {
                        _normalRules.PromptTendencyBeforeRun = v;
                        _normalBuf?.SyncFromRules(_normalRules);
                        PersistMigratedDefaultRulesAsync(_normalRules.Clone());
                    }
                    SyncPromptBeforeRunToggles(v);
                },
                fontSize: 13.5f);
        }

        var gridGo = new GameObject("Grid", typeof(RectTransform));
        gridGo.transform.SetParent(card.transform, worldPositionStays: false);
        var glg = gridGo.AddComponent<GridLayoutGroup>();
        glg.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
        glg.constraintCount = 3;
        glg.cellSize = new Vector2(isPreRunPrompt ? 364f : 382f, 48f);
        glg.spacing = new Vector2(8f, 6f);
        glg.childAlignment = TextAnchor.UpperLeft;
        w.GridContainer = gridGo.transform;

        return w;
    }

    private RuleEditorWidgets BuildRuleEditorSections(
        Transform parent,
        bool isTournament,
        Func<CustomRunRuleSet> getRules,
        Func<RuleEditorBuffer> getBuf,
        Action onEdited)
    {
        var w = new RuleEditorWidgets
        {
            IsTournament = isTournament,
            GetRules = getRules,
            GetBuf = getBuf,
            OnEdited = onEdited,
            AdvancedRulesExpanded = isTournament,
        };

        // 首屏三区块直观平铺：区块 1 核心玩法(10选1) + 区块 2 独立叠加开关(无尽/野怪自选/流派弹窗) + 区块 3 自由爽玩调节(快捷资源档+玩法词条)
        BuildModeSelectionTopCard(parent, w, getRules, getBuf, onEdited);

        // 折叠开关：更多高级自定义（仅收纳低频精细调参，首屏已完整暴露全部核心玩法、叠加开关与爽玩词条）
        var advToggleBar = _ui.CreateCard("AdvancedRulesFoldHeader", parent, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 10, padV: 6, spacing: 4f);
        var advToggleRow = _ui.CreateHorizontalRow("Row", advToggleBar.transform, spacing: 8f);
        w.AdvancedRulesToggleBtn = _ui.CreateButton(
            "BtnToggleAdvancedRules",
            advToggleRow.transform,
            w.AdvancedRulesExpanded
                ? "▾ 收起更多高级自定义（种子 / 流派倾向 / 精细数值 / 开局发牌 / 初始活动 / 事件倍率）"
                : "▸ 更多高级自定义（种子 / 流派倾向 / 精细数值 / 开局发牌 / 初始活动 / 事件倍率）",
            13.2f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColGold,
            () =>
            {
                w.AdvancedRulesExpanded = !w.AdvancedRulesExpanded;
                if (w.AdvancedRulesContainer != null) w.AdvancedRulesContainer.SetActive(w.AdvancedRulesExpanded);
                UpdateFoldButtonLabels(w, getRules());
                if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            },
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold,
            align: TextAlignmentOptions.MidlineLeft,
            padH: 10,
            padV: 4);
        NativeUguiFactory.SetLayout(w.AdvancedRulesToggleBtn.Root, flexW: 1f, minH: 30f);

        w.AdvancedRulesContainer = _ui.CreateVerticalGroup("AdvancedRulesContainer", parent, spacing: 8f);
        Transform advParent = w.AdvancedRulesContainer.transform;

        if (!isTournament)
        {
            BuildSeedPlannerCard(advParent);
            _normalArchetypeGrid = BuildArchetypeTendencyCard(advParent, () => _normalRules, isPreRunPrompt: false);
        }

        // 2. 开局精细数值微调
        var statsCard = _ui.CreateCard("StartingStatsCard", advParent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 6f);
        var sHeader = _ui.CreateHorizontalRow("Header", statsCard.transform, spacing: 8f);
        var sTitle = _ui.CreateText("Title", sHeader.transform, "开局数值预设", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(sTitle.gameObject, flexW: 1f, minH: 26f);

        var btnResetStats = _ui.CreateButton("BtnResetStats", sHeader.transform, "恢复全部默认规则", 13f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                var r = getRules();
                var b = getBuf();
                if (r != null)
                {
                    // D6-P1-02：统一调用 ResetToDefaults()，杜绝部分字段漏清零导致隐形倍率/词条残留
                    r.ResetToDefaults();
                    b?.SyncFromRules(r);
                    if (!isTournament)
                    {
                        Modules.NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(r.SpecialModeId, r.PresetId);
                    }
                }
                SyncEditorWidgets(w, getRules(), getBuf());
                onEdited?.Invoke();
            });
        NativeUguiFactory.SetLayout(btnResetStats.Root, minW: 168f, prefW: 176f, minH: 26f);

        var statsRow = _ui.CreateHorizontalRow("StatsRow", statsCard.transform, spacing: 8f);
        // 上下限与服务端 CloneNormalized 及编排台一致（血量/金币支持到 100 万，收入 10 万，经验 2000，声望 999）
        w.GoldInput = BuildStatCell(statsRow.transform, "初始金币", 0, 1_000_000, 5, () => getRules().StartingGold, v =>
        {
            getRules().StartingGold = v;
            getBuf().GoldText = v.ToString();
        }, onEdited);
        w.IncomeInput = BuildStatCell(statsRow.transform, "初始收入", 0, 100_000, 1, () => getRules().StartingIncome, v =>
        {
            getRules().StartingIncome = v;
            getBuf().IncomeText = v.ToString();
        }, onEdited);
        w.ExpInput = BuildStatCell(statsRow.transform, "初始经验", 0, 2_000, 1, () => getRules().StartingExperience, v =>
        {
            var r = getRules();
            r.StartingExperience = v;
            getBuf().ExperienceText = v.ToString();
            // 高初始经验会在 Day 1 开局即升级并解锁更多手牌槽位，实时刷新下方固定物品槽位容量提示
            RebuildSelectedCards(w, isSkill: false, r, onEdited);
        }, onEdited);
        w.PrestigeInput = BuildStatCell(statsRow.transform, "初始声望", 1, 999, 5, () => getRules().StartingPrestige, v =>
        {
            getRules().StartingPrestige = v;
            getBuf().PrestigeText = v.ToString();
        }, onEdited);
        w.HealthInput = BuildStatCell(statsRow.transform, "最大生命", 50, 1_000_000, 50, () => getRules().StartingHealth, v =>
        {
            getRules().StartingHealth = v;
            getBuf().HealthText = v.ToString();
        }, onEdited);

        // 3. 开局固定物品与固定技能（中文检索）
        var cardsCard = _ui.CreateCard("StartingCardsCard", advParent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 8f);
        _ui.CreateText("Title", cardsCard.transform, "开局固定物品与固定技能（中文检索）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);

        var splitRow = _ui.CreateHorizontalRow("SplitCols", cardsCard.transform, spacing: 12f);
        splitRow.GetComponent<HorizontalLayoutGroup>().childAlignment = TextAnchor.UpperLeft;

        // 左列：物品
        var leftCol = _ui.CreateCard("ItemCol", splitRow.transform, NativeUguiFactory.ColSubCardBg, null, padH: 10, padV: 8, spacing: 6f);
        NativeUguiFactory.SetLayout(leftCol, minW: 540f, flexW: 1f);
        var itemHdrRow = _ui.CreateHorizontalRow("HdrRow", leftCol.transform, spacing: 6f);
        w.SelectedItemsHeader = _ui.CreateText("Hdr", itemHdrRow.transform, "开局固定物品（已选 0 件）", 14.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(w.SelectedItemsHeader.gameObject, minW: 200f, flexW: 1f, minH: 24f);
        var btnClearAllItems = _ui.CreateButton("ClrAllItems", itemHdrRow.transform, "清空全部", 12f,
            NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream, () =>
            {
                var liveRules = w.GetRules();
                if (liveRules == null) return;
                liveRules.EnsureCollections();
                if (liveRules.StartingItems.Count == 0) return;
                liveRules.StartingItems.Clear();
                RebuildSelectedCards(w, isSkill: false, liveRules, onEdited);
                onEdited?.Invoke();
                LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            }, borderColor: NativeUguiFactory.ColDangerBorder, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(btnClearAllItems.Root, minW: 68f, prefW: 72f, minH: 24f);

        var itemSearchRow = _ui.CreateHorizontalRow("SearchRow", leftCol.transform, spacing: 6f);
        w.ItemSearchInput = _ui.CreateInputField("ItemSearch", itemSearchRow.transform, "输入中文名或ID检索物品...", "", 13.5f, 40);
        NativeUguiFactory.SetLayout(w.ItemSearchInput.gameObject, minW: 260f, flexW: 1f, minH: 28f);
        w.ItemSearchInput.onValueChanged.AddListener(val =>
        {
            getBuf().ItemSearch = val ?? "";
            RebuildCardMatches(w, isSkill: false, getRules(), getBuf(), onEdited);
        });
        w.ItemHeroOnlyToggle = _ui.CreateToggle("ItemHeroOnly", itemSearchRow.transform, "仅当前英雄/通用", true, val =>
        {
            getBuf().ItemHeroFilterOnly = val;
            RebuildCardMatches(w, isSkill: false, getRules(), getBuf(), onEdited);
        }, fontSize: 13f);
        NativeUguiFactory.SetLayout(w.ItemHeroOnlyToggle.Root, minW: 158f, prefW: 162f, minH: 28f);

        var itemTierRow = _ui.CreateHorizontalRow("TierRow", leftCol.transform, spacing: 4f);
        var itLbl = _ui.CreateText("Lbl", itemTierRow.transform, "品质：", 13.5f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(itLbl.gameObject, minW: 46f, prefW: 46f, minH: 26f);
        for (int t = 0; t < Tiers.Length; t++)
        {
            int tierIdx = t;
            var tb = _ui.CreateButton("Tier_" + Tiers[t], itemTierRow.transform, TranslateTierZh(Tiers[t]), 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    getBuf().ItemTierIdx = tierIdx;
                    RefreshTierButtons(w.ItemTierButtons, tierIdx);
                }, padH: 6, padV: 2);
            NativeUguiFactory.SetLayout(tb.Root, minW: 88f, flexW: 1f, minH: 26f);
            w.ItemTierButtons[t] = tb;
        }

        var enchRow = _ui.CreateHorizontalRow("EnchRow", leftCol.transform, spacing: 6f);
        var eLbl = _ui.CreateText("Lbl", enchRow.transform, "附魔：", 13.5f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(eLbl.gameObject, minW: 46f, prefW: 46f, minH: 26f);
        var btnPrevE = _ui.CreateButton("PrevE", enchRow.transform, "<", 13f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            var b = getBuf();
            b.ItemEnchantIdx = (b.ItemEnchantIdx - 1 + Enchantments.Length) % Enchantments.Length;
            w.ItemEnchantLabel.text = GetEnchantDisplayZh(b.ItemEnchantIdx);
        }, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnPrevE.Root, minW: 32f, prefW: 34f, minH: 26f);

        w.ItemEnchantLabel = _ui.CreateText("EnchVal", enchRow.transform, GetEnchantDisplayZh(0), 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
        NativeUguiFactory.SetLayout(w.ItemEnchantLabel.gameObject, minW: 150f, flexW: 1f, minH: 26f);

        var btnNextE = _ui.CreateButton("NextE", enchRow.transform, ">", 13f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            var b = getBuf();
            b.ItemEnchantIdx = (b.ItemEnchantIdx + 1) % Enchantments.Length;
            w.ItemEnchantLabel.text = GetEnchantDisplayZh(b.ItemEnchantIdx);
        }, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnNextE.Root, minW: 32f, prefW: 34f, minH: 26f);

        var btnClearE = _ui.CreateButton("ClrE", enchRow.transform, "清除附魔", 12.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            getBuf().ItemEnchantIdx = 0;
            w.ItemEnchantLabel.text = GetEnchantDisplayZh(0);
        }, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(btnClearE.Root, minW: 80f, prefW: 84f, minH: 26f);

        var itemMatchesGo = _ui.CreateVerticalGroup("ItemMatches", leftCol.transform, spacing: 4f);
        w.ItemMatchesContainer = itemMatchesGo.transform;
        var selItemsGo = _ui.CreateVerticalGroup("SelectedItems", leftCol.transform, spacing: 4f);
        w.SelectedItemsContainer = selItemsGo.transform;

        // 右列：技能
        var rightCol = _ui.CreateCard("SkillCol", splitRow.transform, NativeUguiFactory.ColSubCardBg, null, padH: 10, padV: 8, spacing: 6f);
        NativeUguiFactory.SetLayout(rightCol, minW: 540f, flexW: 1f);
        var skillHdrRow = _ui.CreateHorizontalRow("HdrRow", rightCol.transform, spacing: 6f);
        w.SelectedSkillsHeader = _ui.CreateText("Hdr", skillHdrRow.transform, "开局固定技能（已选 0 个）", 14.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(w.SelectedSkillsHeader.gameObject, minW: 200f, flexW: 1f, minH: 24f);
        var btnClearAllSkills = _ui.CreateButton("ClrAllSkills", skillHdrRow.transform, "清空全部", 12f,
            NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream, () =>
            {
                var liveRules = w.GetRules();
                if (liveRules == null) return;
                liveRules.EnsureCollections();
                if (liveRules.StartingSkills.Count == 0) return;
                liveRules.StartingSkills.Clear();
                RebuildSelectedCards(w, isSkill: true, liveRules, onEdited);
                onEdited?.Invoke();
                LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            }, borderColor: NativeUguiFactory.ColDangerBorder, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(btnClearAllSkills.Root, minW: 68f, prefW: 72f, minH: 24f);

        var skillSearchRow = _ui.CreateHorizontalRow("SearchRow", rightCol.transform, spacing: 6f);
        w.SkillSearchInput = _ui.CreateInputField("SkillSearch", skillSearchRow.transform, "输入中文名或ID检索技能...", "", 13.5f, 40);
        NativeUguiFactory.SetLayout(w.SkillSearchInput.gameObject, minW: 260f, flexW: 1f, minH: 28f);
        w.SkillSearchInput.onValueChanged.AddListener(val =>
        {
            getBuf().SkillSearch = val ?? "";
            RebuildCardMatches(w, isSkill: true, getRules(), getBuf(), onEdited);
        });
        w.SkillHeroOnlyToggle = _ui.CreateToggle("SkillHeroOnly", skillSearchRow.transform, "仅当前英雄/通用", true, val =>
        {
            getBuf().SkillHeroFilterOnly = val;
            RebuildCardMatches(w, isSkill: true, getRules(), getBuf(), onEdited);
        }, fontSize: 13f);
        NativeUguiFactory.SetLayout(w.SkillHeroOnlyToggle.Root, minW: 158f, prefW: 162f, minH: 28f);

        var skillTierRow = _ui.CreateHorizontalRow("TierRow", rightCol.transform, spacing: 4f);
        var stLbl = _ui.CreateText("Lbl", skillTierRow.transform, "品质：", 13.5f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(stLbl.gameObject, minW: 46f, prefW: 46f, minH: 26f);
        for (int t = 0; t < Tiers.Length; t++)
        {
            int tierIdx = t;
            var tb = _ui.CreateButton("Tier_" + Tiers[t], skillTierRow.transform, TranslateTierZh(Tiers[t]), 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    getBuf().SkillTierIdx = tierIdx;
                    RefreshTierButtons(w.SkillTierButtons, tierIdx);
                }, padH: 6, padV: 2);
            NativeUguiFactory.SetLayout(tb.Root, minW: 88f, flexW: 1f, minH: 26f);
            w.SkillTierButtons[t] = tb;
        }

        var skillMatchesGo = _ui.CreateVerticalGroup("SkillMatches", rightCol.transform, spacing: 4f);
        w.SkillMatchesContainer = skillMatchesGo.transform;
        var selSkillsGo = _ui.CreateVerticalGroup("SelectedSkills", rightCol.transform, spacing: 4f);
        w.SelectedSkillsContainer = selSkillsGo.transform;

        // 4. 全局事件分类倍率（0x ~ 5x）
        var multCard = _ui.CreateCard("MultipliersCard", advParent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 6f);
        var mHeader = _ui.CreateHorizontalRow("Header", multCard.transform, spacing: 8f);
        var mTitle = _ui.CreateText("Title", mHeader.transform, "事件出现概率倍率（0x 关闭 ~ 5x）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(mTitle.gameObject, flexW: 1f, minH: 26f);

        var btnResetMults = _ui.CreateButton("BtnResetMults", mHeader.transform, "全部恢复 1.0x", 13f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                var r = getRules();
                if (r != null)
                {
                    r.EnsureCollections();
                    foreach (var cat in GetActiveCategories())
                    {
                        r.EncounterCategoryMultipliers[cat.Key] = 1.0;
                    }
                    SyncMultipliersUi(w, r);
                    onEdited?.Invoke();
                }
            });
        NativeUguiFactory.SetLayout(btnResetMults.Root, minW: 126f, prefW: 132f, minH: 26f);

        var multBody = _ui.CreateVerticalGroup("MultGroups", multCard.transform, spacing: 6f);
        w.MultipliersGroupContainer = multBody.transform;

        // 5. 进阶经济/掉率/模式专参、官方活动初始与动态肉鸽词条
        BuildWave23AdvancedControlsCard(advParent, w, getRules, getBuf, onEdited);

        w.AdvancedRulesContainer.SetActive(w.AdvancedRulesExpanded);
        return w;
    }

    internal string GetCurrentNormalCombinedModeSummaryZh()
        => FormatCombinedModeSummaryZh(_normalRules);

    private void BuildModeSelectionTopCard(
        Transform parent,
        RuleEditorWidgets w,
        Func<CustomRunRuleSet> getRules,
        Func<RuleEditorBuffer> getBuf,
        Action onEdited)
    {
        w.QuickModeButtons.Clear();
        w.PresetButtons.Clear();

        // ── 顶部实时组合总览条（一眼确认最终生效组合，零误解）──
        var summaryBar = _ui.CreateCard("ModeCombinationSummaryBar", parent, NativeUguiFactory.ColAmberBg, NativeUguiFactory.ColGold, padH: 12, padV: 8, spacing: 4f);
        var sumRow = _ui.CreateHorizontalRow("SumRow", summaryBar.transform, spacing: 8f);
        var sumTag = _ui.CreateText("SumTag", sumRow.transform, w.IsTournament ? "当前房规组合：" : "下局生效组合：", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(sumTag.gameObject, minW: 104f, prefW: 108f, minH: 24f);
        w.ActiveModePresetLabel = _ui.CreateText("ActiveMode", sumRow.transform, "标准经典 · 原版平衡", 14f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: true);
        NativeUguiFactory.SetLayout(w.ActiveModePresetLabel.gameObject, flexW: 1f, minH: 24f);

        // ═══════════════════════════════════════════════════════════════════════
        // 区块 1：核心玩法（单选 · 10 选 1 平铺 2×5，绝不折叠藏匿）
        // ═══════════════════════════════════════════════════════════════════════
        var coreCard = _ui.CreateCard("Section1CoreModeCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGold, padH: 12, padV: 10, spacing: 7f);
        var coreHdr = _ui.CreateHorizontalRow("Header", coreCard.transform, spacing: 8f);
        var coreTitle = _ui.CreateText("Title", coreHdr.transform, "1. 核心玩法（单选）", 15.2f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(coreTitle.gameObject, flexW: 1f, minH: 24f);
        w.CoreModeBadgeLabel = _ui.CreateText("CoreBadge", coreHdr.transform, "当前：标准经典", 12.8f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(w.CoreModeBadgeLabel.gameObject, minW: 140f, prefW: 210f, minH: 24f);

        _ui.CreateText("CoreSubtitle", coreCard.transform,
            "决定本局主规则，每次只选一个；切换核心玩法时，下方已开启的叠加开关与爽玩调节会自动保留。",
            12.2f, NativeUguiFactory.ColMuted, wrap: true);

        void AddCoreModeCardButton(Transform rowParent, string modeId, string titleZh, string shortDescZh, int idxTag)
        {
            string initialLabel = $"<b>{titleZh}</b>\n<size=11><color=#C8C0B4>{shortDescZh}</color></size>";
            var btn = _ui.CreateButton("ModeBtn_" + idxTag + "_" + modeId, rowParent, initialLabel, 13f,
                NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    if (w.IsTournament && IsTournamentIncompatibleMode(modeId))
                    {
                        string blockMsg = $"锦标赛不支持「{titleZh}」（仅支持标准经典 / 海克斯强化 / 跨职业大乱斗 / 全员迷你 / 多重附魔 / 随机标签 / 随机尺寸）。";
                        SetStatus(blockMsg, isError: true);
                        ShowToastBanner(blockMsg, isError: true);
                        return;
                    }
                    var r = getRules();
                    if (r == null) return;
                    r.EnsureCollections();
                    int prevMutCount = r.MutatorIds.Count;
                    r.ApplyCoreModeSelection(modeId);
                    int afterMutCount = r.MutatorIds.Count;
                    string combined = FormatCombinedModeSummaryZh(r);
                    if (!w.IsTournament)
                    {
                        Modules.NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(r.SpecialModeId, r.PresetId);
                        if (prevMutCount > 0 && afterMutCount == 0)
                            SetStatus($"已选核心玩法「{titleZh}」（每日同种子使用官方固定配方，已清空自选词条；保存或关窗后生效）", isError: false);
                        else
                            SetStatus($"已选核心玩法「{titleZh}」 · 当前组合：{combined}（保存或关窗后下局生效）", isError: false);
                    }
                    else
                    {
                        SetStatus($"已更新锦标赛房规为「{combined}」（点击「保存并广播」同步全房）", isError: false);
                    }
                    SyncEditorWidgets(w, r, getBuf());
                    onEdited?.Invoke();
                    if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                }, borderColor: NativeUguiFactory.ColGoldDim, align: TextAlignmentOptions.Center, padH: 6, padV: 6);
            if (btn.Label != null)
            {
                btn.Label.enableAutoSizing = true;
                btn.Label.fontSizeMin = 10.5f;
                btn.Label.fontSizeMax = 13.5f;
                btn.Label.textWrappingMode = TextWrappingModes.Normal;
            }
            NativeUguiFactory.SetLayout(btn.Root, minW: 112f, flexW: 1f, minH: 52f, prefH: 54f);
            w.QuickModeButtons.Add((modeId, titleZh, shortDescZh, btn));
        }

        var coreRow1 = _ui.CreateHorizontalRow("CoreModesRow1", coreCard.transform, spacing: 6f);
        var coreRow2 = _ui.CreateHorizontalRow("CoreModesRow2", coreCard.transform, spacing: 6f);
        for (int i = 0; i < SelectableTenCoreModes.Length; i++)
        {
            var m = SelectableTenCoreModes[i];
            Transform targetRow = i < 5 ? coreRow1.transform : coreRow2.transform;
            AddCoreModeCardButton(targetRow, m.ModeId, m.TitleZh, m.ShortDescZh, i);
        }

        // 按需 0 占位专属参数区（仅选中对应核心玩法时紧贴卡片底部展开）
        w.HextechOverviewCardGo = _ui.CreateCard("HextechOverviewCard", coreCard.transform, NativeUguiFactory.ColAmberBg, NativeUguiFactory.ColGold, padH: 10, padV: 7, spacing: 3f);
        w.HextechOverviewText = _ui.CreateText("HextechDesc", w.HextechOverviewCardGo.transform,
            "第 1 / 4 / 7 天触发白银 / 黄金 / 棱彩三选一海克斯强化，可与无尽模式、爽玩调节与词条自由叠加。",
            12.2f, NativeUguiFactory.ColCream, wrap: true);
        w.HextechOverviewCardGo.SetActive(false);

        w.RandomTagsConfigCardGo = _ui.CreateCard("RandomTagsConfigCard", coreCard.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 10, padV: 7, spacing: 4f);
        w.RandomTagsSummaryText = _ui.CreateText("RandomTagsSummary", w.RandomTagsConfigCardGo.transform,
            "保留物品原标签，每局额外随机增加 1~3 个玩法标签。",
            12f, NativeUguiFactory.ColCream, wrap: true);
        var rtPresetRow = _ui.CreateHorizontalRow("RandomTagPresetRow", w.RandomTagsConfigCardGo.transform, spacing: 4f);
        var rtPresets = new (string Label, int W1, int W2, int W3)[]
        {
            ("默认均衡", 34, 33, 33),
            ("纯单标签", 100, 0, 0),
            ("纯双标签", 0, 100, 0),
            ("纯三标签", 0, 0, 100),
            ("偏少标签", 50, 35, 15),
        };
        for (int pi = 0; pi < rtPresets.Length; pi++)
        {
            var preset = rtPresets[pi];
            var pBtn = _ui.CreateButton("RtPreset_" + pi, rtPresetRow.transform, preset.Label, 11.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    var r = getRules();
                    if (r == null) return;
                    r.EnsureCollections();
                    r.RandomTagWeights.Weight1 = preset.W1;
                    r.RandomTagWeights.Weight2 = preset.W2;
                    r.RandomTagWeights.Weight3 = preset.W3;
                    r.RandomTagWeights.NormalizeInPlace();
                    SyncEditorWidgets(w, r, getBuf());
                    onEdited?.Invoke();
                }, borderColor: NativeUguiFactory.ColGoldDim, padH: 4, padV: 2);
            NativeUguiFactory.SetLayout(pBtn.Root, minW: 68f, flexW: 1f, minH: 25f);
        }
        w.RandomTagsConfigCardGo.SetActive(false);

        w.AllMiniConfigCardGo = _ui.CreateCard("AllMiniConfigCard", coreCard.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 10, padV: 7, spacing: 4f);
        w.AllMiniSummaryText = _ui.CreateText("AllMiniSummary", w.AllMiniConfigCardGo.transform,
            "缩小物品占地格数（价格不变）：可选缩小 1 阶，或全部缩为 1 格。",
            12f, NativeUguiFactory.ColCream, wrap: true);
        var miniBtnRow = _ui.CreateHorizontalRow("AllMiniPolicyRow", w.AllMiniConfigCardGo.transform, spacing: 6f);
        w.AllMiniStepDownBtn = _ui.CreateButton("BtnAllMiniStepDown", miniBtnRow.transform, "缩小 1 阶（大→中、中→小）", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                var r = getRules();
                if (r == null) return;
                r.AllMiniSizePolicy = "StepDown";
                SyncEditorWidgets(w, r, getBuf());
                onEdited?.Invoke();
            }, borderColor: NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(w.AllMiniStepDownBtn.Root, flexW: 1f, minH: 28f);
        w.AllMiniForceSmallBtn = _ui.CreateButton("BtnAllMiniForceSmall", miniBtnRow.transform, "全部缩为 1 格", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                var r = getRules();
                if (r == null) return;
                r.AllMiniSizePolicy = "ForceSmall";
                SyncEditorWidgets(w, r, getBuf());
                onEdited?.Invoke();
            }, borderColor: NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(w.AllMiniForceSmallBtn.Root, flexW: 1f, minH: 28f);
        w.AllMiniConfigCardGo.SetActive(false);

        if (w.IsTournament)
        {
            _ui.CreateText("TourneyModeNotice", coreCard.transform,
                "锦标赛提示：沙盒实验室、Boss 车轮战与每日同种子不适用多人同步赛制，已自动禁用。",
                12f, new Color(0.96f, 0.72f, 0.42f, 1f), wrap: true);
        }
        else
        {
            w.DailyRecipeCardGo = _ui.CreateCard("DailyChallengeRecipeCard", coreCard.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 10, padV: 8, spacing: 4f);
            w.DailyRecipeCardBg = w.DailyRecipeCardGo.GetComponent<Image>();
            w.DailyRecipeCardBorder = w.DailyRecipeCardGo.transform.Find("Outline")?.GetComponent<Image>();

            var dHdr = _ui.CreateHorizontalRow("Header", w.DailyRecipeCardGo.transform, spacing: 8f);
            w.DailyRecipeHeaderText = _ui.CreateText("Title", dHdr.transform, "每日同种子 · 今日配方", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
            NativeUguiFactory.SetLayout(w.DailyRecipeHeaderText.gameObject, flexW: 1f, minH: 24f);
            w.DailyRecipeCountdownText = _ui.CreateText("Countdown", dHdr.transform, "", 12.5f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, TextAlignmentOptions.MidlineRight, wrap: false);
            NativeUguiFactory.SetLayout(w.DailyRecipeCountdownText.gameObject, minW: 136f, prefW: 156f, minH: 24f);
            w.DailyRecipeSwitchBtn = _ui.CreateButton("BtnSwitchDaily", dHdr.transform, "切至每日同种子", 12f,
                NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                {
                    var r = getRules();
                    if (r == null) return;
                    r.ApplyCoreModeSelection("DailyChallenge");
                    Modules.NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(r.SpecialModeId, r.PresetId);
                    SetStatus("已切换下局玩法为「每日同种子」（保存或关窗后下局生效）", isError: false);
                    SyncEditorWidgets(w, r, getBuf());
                    onEdited?.Invoke();
                }, borderColor: NativeUguiFactory.ColGold, fontStyle: FontStyles.Bold, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(w.DailyRecipeSwitchBtn.Root, minW: 104f, prefW: 118f, minH: 24f);

            w.DailyRecipeMetaText = _ui.CreateText("Meta", w.DailyRecipeCardGo.transform, "", 12.5f, NativeUguiFactory.ColCream, wrap: true);
            w.DailyRecipeMutatorsText = _ui.CreateText("Mutators", w.DailyRecipeCardGo.transform, "", 12f, NativeUguiFactory.ColMuted, wrap: true);
            w.DailyRecipeCardGo.SetActive(false);
        }

        // ═══════════════════════════════════════════════════════════════════════
        // 区块 2：独立叠加开关（可与任意核心玩法自由叠加，无镜像开关）
        // ═══════════════════════════════════════════════════════════════════════
        var overlayCard = _ui.CreateCard("Section2OverlaySwitchesCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 7f);
        var ovHdr = _ui.CreateHorizontalRow("Header", overlayCard.transform, spacing: 8f);
        var ovTitle = _ui.CreateText("Title", ovHdr.transform, "2. 独立叠加开关", 15.2f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(ovTitle.gameObject, flexW: 1f, minH: 24f);
        var ovTag = _ui.CreateText("Tag", ovHdr.transform, "可与任意核心玩法自由叠加", 12.2f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(ovTag.gameObject, minW: 170f, prefW: 210f, minH: 24f);

        // 叠加项 1：无尽模式 + 同行直出最大天数调节
        var endlessRow = _ui.CreateHorizontalRow("Layer2EndlessRow", overlayCard.transform, spacing: 8f);
        var endlessToggle = _ui.CreateToggle("TogEndlessMode", endlessRow.transform,
            "开启无尽模式（10 胜后继续挑战）", false, v =>
            {
                var r = getRules();
                if (r == null) return;
                if (!CustomRunRuleSet.ModeAllowsEndless(r.SpecialModeId))
                {
                    if (w.TogEndlessMode != null) w.TogEndlessMode.SetIsOnWithoutNotify(false);
                    ShowToastBanner("每日同种子与沙盒实验室不支持叠加无尽模式。", isError: true);
                    return;
                }
                r.IsEndless = v;
                if (!v && string.Equals(r.SpecialModeId, "EndlessTower", StringComparison.OrdinalIgnoreCase))
                    r.SpecialModeId = "Standard";
                if (!w.IsTournament)
                    Modules.NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(r.SpecialModeId, r.PresetId);
                SyncEditorWidgets(w, r, getBuf());
                onEdited?.Invoke();
                if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            }, fontSize: 13.5f);
        w.TogEndlessMode = endlessToggle.Toggle;
        NativeUguiFactory.SetLayout(endlessToggle.Root, flexW: 1f, minH: 28f);

        // 同行无尽最大天数紧凑控制（11~99）
        w.EndlessMaxDayInlineWrap = _ui.CreateHorizontalRow("EndlessMaxDayInline", endlessRow.transform, spacing: 4f);
        NativeUguiFactory.SetLayout(w.EndlessMaxDayInlineWrap, minW: 215f, prefW: 225f, minH: 28f);
        var eMaxLbl = _ui.CreateText("Lbl", w.EndlessMaxDayInlineWrap.transform, "最多天数：", 12f, NativeUguiFactory.ColGold, wrap: false);
        NativeUguiFactory.SetLayout(eMaxLbl.gameObject, minW: 66f, prefW: 68f, minH: 26f);
        TMP_InputField inlineEndlessInput = null;
        var btnEndMinus = _ui.CreateButton("EndMinus", w.EndlessMaxDayInlineWrap.transform, "-", 13.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            var r = getRules();
            if (r == null) return;
            int next = Math.Clamp(r.EndlessMaxDay - 5, 11, 99);
            r.EndlessMaxDay = next;
            inlineEndlessInput?.SetTextWithoutNotify(next.ToString());
            SyncEditorWidgets(w, r, getBuf());
            onEdited?.Invoke();
        }, fontStyle: FontStyles.Bold, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnEndMinus.Root, minW: 26f, prefW: 26f, minH: 26f);
        inlineEndlessInput = _ui.CreateInputField("EndlessMaxDayVal", w.EndlessMaxDayInlineWrap.transform, "99", "99", 12.5f, 3, TMP_InputField.ContentType.IntegerNumber);
        NativeUguiFactory.SetLayout(inlineEndlessInput.gameObject, minW: 48f, prefW: 54f, minH: 26f);
        inlineEndlessInput.onEndEdit.AddListener(txt =>
        {
            var r = getRules();
            if (r == null) return;
            if (int.TryParse(txt?.Trim(), out int parsed))
            {
                r.EndlessMaxDay = Math.Clamp(parsed, 11, 99);
            }
            inlineEndlessInput.SetTextWithoutNotify(r.EndlessMaxDay.ToString());
            SyncEditorWidgets(w, r, getBuf());
            onEdited?.Invoke();
        });
        var btnEndPlus = _ui.CreateButton("EndPlus", w.EndlessMaxDayInlineWrap.transform, "+", 13.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            var r = getRules();
            if (r == null) return;
            int next = Math.Clamp(r.EndlessMaxDay + 5, 11, 99);
            r.EndlessMaxDay = next;
            inlineEndlessInput?.SetTextWithoutNotify(next.ToString());
            SyncEditorWidgets(w, r, getBuf());
            onEdited?.Invoke();
        }, fontStyle: FontStyles.Bold, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnEndPlus.Root, minW: 26f, prefW: 26f, minH: 26f);
        w.EndlessMaxDayInput = inlineEndlessInput;
        w.EndlessMaxDayCellGo = w.EndlessMaxDayInlineWrap;
        w.EndlessMaxDayCellLabel = eMaxLbl;

        w.EndlessModeHintLabel = _ui.CreateText("EndlessHint", endlessRow.transform, "", 12f, NativeUguiFactory.ColMuted, align: TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(w.EndlessModeHintLabel.gameObject, minW: 132f, prefW: 164f, minH: 26f);

        // 叠加项 2 & 3：野怪战利品全池自选 + 开局自动弹窗选流派倾向（一眼可见，无需翻折叠）
        var quickOverlayRow = _ui.CreateHorizontalRow("Layer2QuickSwitchesRow", overlayCard.transform, spacing: 14f);
        w.MonsterLootToggle = _ui.CreateToggle(
            "MonsterLootToggle",
            quickOverlayRow.transform,
            "击败野怪后从全部掉落中自选 1 件（关闭则随机掉落）",
            true,
            v =>
            {
                var r = getRules();
                if (r != null) r.MonsterLootChooseOne = v;
                onEdited?.Invoke();
            },
            fontSize: 13f);
        NativeUguiFactory.SetLayout(w.MonsterLootToggle.Root, flexW: 1f, minH: 26f);

        if (!w.IsTournament)
        {
            w.PromptTendencyLayer2Toggle = _ui.CreateToggle(
                "PromptTendencyLayer2",
                quickOverlayRow.transform,
                "开局自动弹窗选流派倾向",
                true,
                v =>
                {
                    var r = getRules();
                    if (r != null) r.PromptTendencyBeforeRun = v;
                    if (_normalRules != null)
                    {
                        _normalRules.PromptTendencyBeforeRun = v;
                        _normalBuf?.SyncFromRules(_normalRules);
                        PersistMigratedDefaultRulesAsync(_normalRules.Clone());
                    }
                    SyncPromptBeforeRunToggles(v);
                },
                fontSize: 13f);
            NativeUguiFactory.SetLayout(w.PromptTendencyLayer2Toggle.Root, minW: 215f, prefW: 230f, minH: 26f);
        }

        // 叠加项 4：夺舍镜像（与野怪战利品全池自选同级，支持多选叠加）
        var mirrorLootRow = _ui.CreateHorizontalRow("Layer2MirrorLootRow", overlayCard.transform, spacing: 10f);
        w.MirrorLootToggle = _ui.CreateToggle(
            "MirrorLootToggle",
            mirrorLootRow.transform,
            "夺舍镜像（击败镜像对手后可挑对方战利品）",
            false,
            v =>
            {
                var r = getRules();
                if (r != null)
                {
                    r.MirrorLootEnabled = v;
                    r.RefreshPowerFlag();
                }
                onEdited?.Invoke();
            },
            fontSize: 13f);
        NativeUguiFactory.SetLayout(w.MirrorLootToggle.Root, flexW: 1f, minH: 26f);

        // ═══════════════════════════════════════════════════════════════════════
        // 区块 3：自由爽玩调节（可叠加，绝不把上方核心玩法切回标准经典！）
        // ═══════════════════════════════════════════════════════════════════════
        var flavorCard = _ui.CreateCard("Section3FlavorAdjustCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 8f);
        var flHdr = _ui.CreateHorizontalRow("Header", flavorCard.transform, spacing: 8f);
        var flTitle = _ui.CreateText("Title", flHdr.transform, "3. 自由爽玩调节（可叠加）", 15.2f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(flTitle.gameObject, flexW: 1f, minH: 24f);
        w.FlavorSectionBadgeLabel = _ui.CreateText("FlavorBadge", flHdr.transform, "原版平衡", 12.6f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(w.FlavorSectionBadgeLabel.gameObject, minW: 150f, prefW: 240f, minH: 24f);

        _ui.CreateText("FlavorSubtitle", flavorCard.transform,
            "下方开局节奏档位与玩法词条都会直接叠加在你选好的核心玩法上，不会改回标准经典。",
            12.2f, NativeUguiFactory.ColMuted, wrap: true);

        // 每日同种子 / 沙盒状态提示条（按需显示）
        w.FlavorLockedBannerGo = _ui.CreateCard("FlavorLockedBanner", flavorCard.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 10, padV: 6, spacing: 2f);
        w.FlavorLockedBannerText = _ui.CreateText("BannerText", w.FlavorLockedBannerGo.transform, "", 12.2f, new Color(0.98f, 0.80f, 0.45f, 1f), wrap: true);
        w.FlavorLockedBannerGo.SetActive(false);

        // 3A：快捷资源节奏档位（单选档位，严格保留核心玩法、无尽与已选词条！）
        var presetHdrRow = _ui.CreateHorizontalRow("PresetHdrRow", flavorCard.transform, spacing: 8f);
        var presetSubTitle = _ui.CreateText("PresetSubTitle", presetHdrRow.transform, "开局资源与掉率档位（只改数值，保留上方核心玩法）：", 12.8f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(presetSubTitle.gameObject, flexW: 1f, minH: 22f);
        w.PresetCustomHintLabel = _ui.CreateText("PresetCustomHint", presetHdrRow.transform, "", 11.8f, new Color(0.98f, 0.84f, 0.46f, 1f), align: TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(w.PresetCustomHintLabel.gameObject, minW: 180f, prefW: 260f, minH: 22f);

        var presetRow = _ui.CreateHorizontalRow("ThreePresetsRow", flavorCard.transform, spacing: 8f);
        for (int pi = 0; pi < ResourceFlavorPresets.Length; pi++)
        {
            var pr = ResourceFlavorPresets[pi];
            string initBtnLabel = $"<b>{pr.TitleZh}</b>\n<size=11><color=#C8C0B4>{pr.ShortDescZh}</color></size>";
            var pBtn = _ui.CreateButton("PresetBtn_" + pr.PresetId, presetRow.transform, initBtnLabel, 12.8f,
                NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    var r = getRules();
                    if (r == null) return;
                    if (!r.ApplyFlavorPresetKeepingCoreMode(pr.PresetId))
                    {
                        string curModeZh = GetModeDisplayZh(r.SpecialModeId, r.PresetId);
                        string tip = string.Equals(r.SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase)
                            ? "每日同种子固定使用今日官方配方，暂不支持叠加开局资源档位。"
                            : $"「{curModeZh}」已自带专属开局资源，无需套用常规资源档位（可直接勾选下方词条或在高级区自由微调）。";
                        SetStatus(tip, isError: false);
                        ShowToastBanner(tip, isError: false);
                        return;
                    }
                    string combined = FormatCombinedModeSummaryZh(r);
                    if (!w.IsTournament)
                    {
                        Modules.NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(r.SpecialModeId, r.PresetId);
                        SetStatus($"已叠加「{pr.TitleZh}」 · 当前组合：{combined}（保存或关窗后下局生效）", isError: false);
                    }
                    else
                    {
                        SetStatus($"已叠加锦标赛节奏档「{pr.TitleZh}」 · 当前组合：{combined}（点击「保存并广播」同步全房）", isError: false);
                    }
                    SyncEditorWidgets(w, r, getBuf());
                    onEdited?.Invoke();
                }, borderColor: NativeUguiFactory.ColGoldDim, align: TextAlignmentOptions.Center, padH: 8, padV: 6);
            if (pBtn.Label != null)
            {
                pBtn.Label.enableAutoSizing = true;
                pBtn.Label.fontSizeMin = 10.5f;
                pBtn.Label.fontSizeMax = 13f;
                pBtn.Label.textWrappingMode = TextWrappingModes.Normal;
            }
            NativeUguiFactory.SetLayout(pBtn.Root, minW: 150f, flexW: 1f, minH: 52f, prefH: 56f);
            w.PresetButtons.Add((pr.PresetId, pr.TitleZh, pr.ShortDescZh, pBtn));
        }

        // 3B：玩法词条（多选叠加，直接平铺展开，附一键清空）
        var mutHdrRow = _ui.CreateHorizontalRow("MutatorsHdrRow", flavorCard.transform, spacing: 8f);
        w.MutatorsHeaderLabel = _ui.CreateText("MutTitle", mutHdrRow.transform, "玩法词条（多选叠加，同组自动替换）", 13f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(w.MutatorsHeaderLabel.gameObject, flexW: 1f, minH: 24f);
        var btnClearMut = _ui.CreateButton("BtnClearMutators", mutHdrRow.transform, "清空已选词条", 11.8f,
            NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream, () =>
            {
                var r = w.GetRules();
                if (r == null) return;
                r.EnsureCollections();
                if (r.MutatorIds.Count == 0) return;
                r.MutatorIds.Clear();
                r.RefreshPowerFlag();
                if (!w.IsTournament)
                    Modules.NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(r.SpecialModeId, r.PresetId);
                SyncEditorWidgets(w, r, getBuf());
                onEdited?.Invoke();
                if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            }, borderColor: NativeUguiFactory.ColDangerBorder, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnClearMut.Root, minW: 96f, prefW: 104f, minH: 24f);

        var mutBox = _ui.CreateVerticalGroup("MutatorsBox", flavorCard.transform, spacing: 5f);
        w.MutatorsContainer = mutBox.transform;
    }

    private void UpdateFoldButtonLabels(RuleEditorWidgets w, CustomRunRuleSet rules)
    {
        if (w == null) return;
        if (w.AdvancedRulesToggleBtn?.Label != null)
        {
            string arrow = w.AdvancedRulesExpanded ? "▾ 收起" : "▸ 展开";
            int evCount = rules?.StartingOfficialEventIds?.Count ?? 0;
            int cardCount = (rules?.StartingItems?.Count ?? 0) + (rules?.StartingSkills?.Count ?? 0);
            var badges = new List<string>(2);
            if (cardCount > 0) badges.Add($"{cardCount} 张开局卡");
            if (evCount > 0) badges.Add($"{evCount} 项初始活动");
            string badge = badges.Count > 0 ? $" · 已配 {string.Join(" / ", badges)}" : "";
            w.AdvancedRulesToggleBtn.Label.text = $"{arrow}更多高级自定义（种子 / 流派倾向 / 精细数值 / 开局发牌 / 初始活动 / 事件倍率）{badge}";
        }
    }

    private void BuildWave23AdvancedControlsCard(
        Transform parent,
        RuleEditorWidgets w,
        Func<CustomRunRuleSet> getRules,
        Func<RuleEditorBuffer> getBuf,
        Action onEdited)
    {
        var card = _ui.CreateCard("Wave23AdvancedCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 10, spacing: 6f);
        var hdr = _ui.CreateHorizontalRow("Header", card.transform, spacing: 8f);
        var title = _ui.CreateText("Title", hdr.transform, "经济掉率微调 / 模式专属参数 / 官方活动初始", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 24f);

        // 第一行数值：经济与掉率（商店高阶概率 / 商店价格倍率 / 野怪额外选 / 野怪品阶加成 / 敌人数值倍率）
        var econRow = _ui.CreateHorizontalRow("EconRow", card.transform, spacing: 6f);
        w.ShopHighTierInput = BuildDoubleStatCell(econRow.transform, "高阶率加成%", 0.0, 100.0, 5.0, "0.#", () => getRules().ShopHighTierBonusPct, v => getRules().ShopHighTierBonusPct = v, onEdited);
        w.ShopPriceMultInput = BuildDoubleStatCell(econRow.transform, "商店价格倍率", 0.1, 5.0, 0.1, "0.##", () => getRules().ShopPriceMultiplier, v => getRules().ShopPriceMultiplier = v, onEdited);
        w.LootBonusChoicesInput = BuildStatCell(econRow.transform, "野怪额外选", 0, 5, 1, () => getRules().MonsterLootBonusChoices, v => getRules().MonsterLootBonusChoices = v, onEdited);
        w.LootTierBonusInput = BuildStatCell(econRow.transform, "战利品升阶", 0, 3, 1, () => getRules().MonsterLootTierBonus, v => getRules().MonsterLootTierBonus = v, onEdited);
        w.EnemyStatMultInput = BuildDoubleStatCell(econRow.transform, "敌人强度倍率", 0.25, 10.0, 0.1, "0.##", () => getRules().EnemyStatMultiplier, v => getRules().EnemyStatMultiplier = v, onEdited);

        // 第二行数值：模式专参 & 流派权重（无尽最大天数已上提至区块 2 无尽开关同行）
        var modeNumRow = _ui.CreateHorizontalRow("ModeNumRow", card.transform, spacing: 6f);
        w.CrossHeroBiasInput = BuildDoubleStatCell(modeNumRow.transform, "[仅跨职业] 本职业权重", 0.0, 1.0, 0.05, "0.##", () => getRules().CrossHeroOwnHeroBias, v => getRules().CrossHeroOwnHeroBias = v, onEdited);
        CaptureStatCellWidgets(w.CrossHeroBiasInput, out w.CrossHeroBiasCellGo, out w.CrossHeroBiasCellLabel);

        w.BossRushWavesInput = BuildStatCell(modeNumRow.transform, "[仅Boss车轮] 总波次", 1, 50, 1, () => getRules().BossRushTotalWaves, v => getRules().BossRushTotalWaves = v, onEdited);
        CaptureStatCellWidgets(w.BossRushWavesInput, out w.BossRushWavesCellGo, out w.BossRushWavesCellLabel);

        w.ArchetypeWeightInput = BuildDoubleStatCell(modeNumRow.transform, "流派权重倍率", 0.0, 10.0, 0.5, "0.#", () => getRules().ArchetypeWeightMultiplier, v => getRules().ArchetypeWeightMultiplier = v, onEdited);
        w.ArchetypeCapInput = BuildDoubleStatCell(modeNumRow.transform, "多流派上限", 0.0, 10.0, 0.5, "0.#", () => getRules().ArchetypeMultiMatchCap, v => getRules().ArchetypeMultiMatchCap = v, onEdited);

        // 第三行开关与固定种子
        var flagRow = _ui.CreateHorizontalRow("ModeFlagsRow", card.transform, spacing: 8f);
        w.DisableFatesReviveToggle = _ui.CreateToggle("TogNoRevive", flagRow.transform, "禁用命运复活", false, v => { getRules().DisableFatesRevive = v; onEdited?.Invoke(); }, fontSize: 12.5f);
        w.BossRushPvpToggle = _ui.CreateToggle("TogBossPvp", flagRow.transform, "[仅Boss车轮] 含里程碑PvP", true, v => { getRules().BossRushIncludeMilestonePvp = v; onEdited?.Invoke(); }, fontSize: 12.5f);
        w.SandboxRerollToggle = _ui.CreateToggle("TogSbReroll", flagRow.transform, "[仅沙盒] 免费无限刷新", true, v => { getRules().SandboxFreeInfiniteReroll = v; onEdited?.Invoke(); }, fontSize: 12.5f);
        w.SandboxZeroPriceToggle = _ui.CreateToggle("TogSbZero", flagRow.transform, "[仅沙盒] 0金商店", false, v => { getRules().SandboxZeroShopPrice = v; onEdited?.Invoke(); }, fontSize: 12.5f);

        // 个人规则页的种子改到顶部「种子与每日对手」卡片里填（支持数字、文字和种子码）；这个整数框只留给锦标赛房间规则
        if (w.IsTournament)
        {
            w.FixedSeedInput = _ui.CreateInputField("FixedSeed", flagRow.transform, "固定种子(可空)", "", 12.5f, 12, TMP_InputField.ContentType.IntegerNumber);
            NativeUguiFactory.SetLayout(w.FixedSeedInput.gameObject, minW: 128f, prefW: 140f, minH: 26f);
            w.FixedSeedInput.onEndEdit.AddListener(txt =>
            {
                var r = getRules();
                if (r == null) return;
                r.FixedRunSeed = int.TryParse(txt?.Trim(), out int s) ? s : (int?)null;
                onEdited?.Invoke();
            });
        }

        _ui.CreateText("ModeScopeHint", card.transform,
            w.IsTournament
                ? "带模式标注的选项仅在对应模式下生效，需点击「保存并广播」同步全房。"
                : "带模式标注的选项仅在对应模式下生效，修改后下局生效。",
            11.8f, NativeUguiFactory.ColMuted, wrap: true);

        // 需求2：官方活动初始（支持多选自由杂交，最多 8 项）+ 多搭档传送门杂交开关
        var evCard = _ui.CreateCard("OfficialEventsCard", card.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 10, padV: 8, spacing: 5f);
        var evHdr = _ui.CreateHorizontalRow("EvHdr", evCard.transform, spacing: 8f);
        w.OfficialEventsHeaderLabel = _ui.CreateText("EvTitle", evHdr.transform,
            $"官方活动初始（多选自由杂交 · 已选 0/{MaxOfficialStartingEvents}）",
            13f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(w.OfficialEventsHeaderLabel.gameObject, flexW: 1f, minH: 24f);

        var btnClearEv = _ui.CreateButton("ClrOfficialEv", evHdr.transform, "清空已选", 12f,
            NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream, () =>
            {
                var r = w.GetRules();
                if (r == null) return;
                r.EnsureCollections();
                if (r.StartingOfficialEventIds.Count == 0) return;
                r.StartingOfficialEventIds.Clear();
                r.RefreshPowerFlag();
                if (w.OnEdited != null) w.OnEdited();
                else if (w.IsTournament) { _lobbyDirty = true; RefreshSummaryIndicators(); }
                else MarkNormalRulesDirtyAndRefresh();
                SyncWave23AdvancedControlsUi(w, r);
                if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            }, borderColor: NativeUguiFactory.ColDangerBorder, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnClearEv.Root, minW: 76f, prefW: 82f, minH: 24f);

        var evOptRow = _ui.CreateHorizontalRow("EvOptRow", evCard.transform, spacing: 8f);
        w.AllowMultiplePartnerPortalsToggle = _ui.CreateToggle(
            "TogMultiPartnerPortals",
            evOptRow.transform,
            "允许同时开启多个搭档传送门",
            false,
            v =>
            {
                var r = getRules();
                if (r == null) return;
                if (string.Equals(r.SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase))
                {
                    w.AllowMultiplePartnerPortalsToggle?.Toggle?.SetIsOnWithoutNotify(false);
                    ShowToastBanner("每日挑战模式使用统一官方公平规则，不可开启杂交多搭档传送门。", isError: true, seconds: 2.5f);
                    return;
                }
                r.AllowMultiplePartnerPortals = v;
                r.RefreshPowerFlag();
                onEdited?.Invoke();
                SyncWave23AdvancedControlsUi(w, r);
            },
            fontSize: 12.2f);
        NativeUguiFactory.SetLayout(w.AllowMultiplePartnerPortalsToggle.Root, flexW: 1f, minH: 24f);

        var evBox = _ui.CreateVerticalGroup("OfficialEventsBox", evCard.transform, spacing: 5f);
        w.OfficialEventsContainer = evBox.transform;
    }

    private static void CaptureStatCellWidgets(TMP_InputField input, out GameObject cellGo, out TextMeshProUGUI labelTxt)
    {
        cellGo = null;
        labelTxt = null;
        if (input == null) return;
        var rowTr = input.transform.parent;
        var cellTr = rowTr != null ? rowTr.parent : null;
        if (cellTr == null) return;
        cellGo = cellTr.gameObject;
        labelTxt = cellTr.Find("Label")?.GetComponent<TextMeshProUGUI>();
    }

    private TMP_InputField BuildDoubleStatCell(
        Transform parent,
        string label,
        double min,
        double max,
        double step,
        string fmt,
        Func<double> getter,
        Action<double> setter,
        Action onEdited)
    {
        var cell = _ui.CreateCard("DStat_" + label, parent, NativeUguiFactory.ColSubCardBg, null, padH: 6, padV: 5, spacing: 3f);
        NativeUguiFactory.SetLayout(cell, minW: 160f, flexW: 1f);
        _ui.CreateText("Label", cell.transform, label, 12f, NativeUguiFactory.ColMuted, wrap: false);

        var row = _ui.CreateHorizontalRow("InputRow", cell.transform, spacing: 3f);
        TMP_InputField input = null;

        var btnMinus = _ui.CreateButton("Minus", row.transform, "-", 14f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            double next = Math.Round(Math.Clamp(getter() - step, min, max), 2);
            setter(next);
            if (input != null) input.SetTextWithoutNotify(next.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture));
            onEdited?.Invoke();
        }, fontStyle: FontStyles.Bold, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnMinus.Root, minW: 26f, prefW: 26f, minH: 26f);

        input = _ui.CreateInputField("Val", row.transform, "", getter().ToString(fmt, System.Globalization.CultureInfo.InvariantCulture), 13f, 8);
        NativeUguiFactory.SetLayout(input.gameObject, minW: 60f, flexW: 1f, minH: 26f);
        input.onValueChanged.AddListener(txt =>
        {
            if (double.TryParse(txt?.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double parsed)
                && parsed >= min && parsed <= max)
            {
                double rounded = Math.Round(parsed, 2);
                if (Math.Abs(rounded - getter()) > 1e-6)
                {
                    setter(rounded);
                    onEdited?.Invoke();
                }
            }
        });
        input.onEndEdit.AddListener(txt =>
        {
            double cur = getter();
            if (double.TryParse(txt?.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
            {
                double clamped = Math.Round(Math.Clamp(parsed, min, max), 2);
                setter(clamped);
                input.SetTextWithoutNotify(clamped.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                input.SetTextWithoutNotify(cur.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture));
            }
            onEdited?.Invoke();
        });

        var btnPlus = _ui.CreateButton("Plus", row.transform, "+", 14f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            double next = Math.Round(Math.Clamp(getter() + step, min, max), 2);
            setter(next);
            if (input != null) input.SetTextWithoutNotify(next.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture));
            onEdited?.Invoke();
        }, fontStyle: FontStyles.Bold, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnPlus.Root, minW: 26f, prefW: 26f, minH: 26f);

        return input;
    }

    private TMP_InputField BuildStatCell(
        Transform parent,
        string label,
        int min,
        int max,
        int step,
        Func<int> getter,
        Action<int> setter,
        Action onEdited)
    {
        var cell = _ui.CreateCard("Stat_" + label, parent, NativeUguiFactory.ColSubCardBg, null, padH: 8, padV: 6, spacing: 4f);
        NativeUguiFactory.SetLayout(cell, minW: 180f, flexW: 1f);
        _ui.CreateText("Label", cell.transform, label, 13f, NativeUguiFactory.ColMuted, wrap: false);

        var row = _ui.CreateHorizontalRow("InputRow", cell.transform, spacing: 4f);
        TMP_InputField input = null;

        var btnMinus = _ui.CreateButton("Minus", row.transform, "-", 15f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            int next = Mathf.Clamp(getter() - step, min, max);
            setter(next);
            if (input != null) input.SetTextWithoutNotify(next.ToString());
            onEdited?.Invoke();
        }, fontStyle: FontStyles.Bold, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnMinus.Root, minW: 30f, prefW: 30f, minH: 28f);

        int charLimit = Math.Max(6, Math.Max(min.ToString().Length, max.ToString().Length) + 1);
        input = _ui.CreateInputField("Val", row.transform, "", getter().ToString(), 14f, charLimit, TMP_InputField.ContentType.IntegerNumber);
        NativeUguiFactory.SetLayout(input.gameObject, minW: 72f, flexW: 1f, minH: 28f);
        input.onValueChanged.AddListener(txt =>
        {
            if (int.TryParse(txt?.Trim(), out int parsed) && parsed >= min && parsed <= max && parsed != getter())
            {
                setter(parsed);
                onEdited?.Invoke();
            }
        });
        input.onEndEdit.AddListener(txt =>
        {
            int cur = getter();
            if (int.TryParse(txt?.Trim(), out int parsed))
            {
                int clamped = Mathf.Clamp(parsed, min, max);
                setter(clamped);
                input.SetTextWithoutNotify(clamped.ToString());
            }
            else
            {
                input.SetTextWithoutNotify(cur.ToString());
            }
            onEdited?.Invoke();
        });

        var btnPlus = _ui.CreateButton("Plus", row.transform, "+", 15f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            int next = Mathf.Clamp(getter() + step, min, max);
            setter(next);
            if (input != null) input.SetTextWithoutNotify(next.ToString());
            onEdited?.Invoke();
        }, fontStyle: FontStyles.Bold, padH: 4, padV: 2);
        NativeUguiFactory.SetLayout(btnPlus.Root, minW: 30f, prefW: 30f, minH: 28f);

        return input;
    }

    private void BuildBottomStatusBar(Transform parent)
    {
        var bar = _ui.CreateCard("BottomBar", parent, NativeUguiFactory.ColHeaderBg, null, padH: 12, padV: 6);
        NativeUguiFactory.SetLayout(bar, minH: 36f);
        var row = _ui.CreateHorizontalRow("Row", bar.transform, spacing: 8f);
        _bottomStatusText = _ui.CreateText("Status", row.transform, "", 13f, NativeUguiFactory.ColMuted, wrap: false);
        NativeUguiFactory.SetLayout(_bottomStatusText.gameObject, minW: 200f, flexW: 1f, minH: 24f);

        _btnSaveNormalBottom = _ui.CreateButton(
            "BtnSaveNormalBottom",
            row.transform,
            "保存并应用配置",
            12.5f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () => SaveNormalRulesAsync(autoTriggered: false),
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold,
            padH: 10,
            padV: 2);
        NativeUguiFactory.SetLayout(_btnSaveNormalBottom.Root, minW: 136f, prefW: 146f, minH: 26f);

        var hotkey = _ui.CreateText("Hotkey", row.transform, "更多设置见 ESC → 设置 → 大盗扎 · 按 F8 收起", 12f, NativeUguiFactory.ColMuted, align: TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(hotkey.gameObject, minW: 320f, prefW: 360f, minH: 24f);
    }

    private void EnsurePreRunPromptBuilt()
    {
        if (_preRunBuilt && _preRunPromptRoot != null) return;
        _preRunBuilt = true;
        EnsureModalBuilt();

        _preRunPromptRoot = _ui.CreateBox("PreRunPromptRoot", _modalCanvas.transform, NativeUguiFactory.ColBackdrop, rounded: false, raycastTarget: true);
        NativeUguiFactory.StretchFill((RectTransform)_preRunPromptRoot.transform);

        var card = _ui.CreateCard("PreRunCard", _preRunPromptRoot.transform, NativeUguiFactory.ColPanelBg, NativeUguiFactory.ColGold, padH: 16, padV: 14, spacing: 10f);
        var crt = (RectTransform)card.transform;
        crt.anchorMin = new Vector2(0.5f, 0.5f);
        crt.anchorMax = new Vector2(0.5f, 0.5f);
        crt.pivot = new Vector2(0.5f, 0.5f);
        crt.sizeDelta = new Vector2(1220f, 620f);

        _openingPromptTitleText = _ui.CreateText("Title", card.transform, "选择本局流派倾向（第 1 小时后锁定）", 18f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _openingPromptSubText = _ui.CreateText("Sub", card.transform, "确认后或离开第 1 小时将自动锁定，本局内不可再改。", 13f, NativeUguiFactory.ColMuted);

        var scroll = _ui.CreateScrollView("PreRunScroll", card.transform);
        NativeUguiFactory.SetLayout(scroll.Root, flexH: 1f, minH: 240f);
        _preRunArchetypeGrid = BuildArchetypeTendencyCard(scroll.Content, () => _openingPromptDraftRules, isPreRunPrompt: true);

        _preRunPromptAutoToggle = _ui.CreateToggle("PreRunAutoPromptToggle", card.transform,
            "开局自动弹出此窗口",
            _normalRules?.PromptTendencyBeforeRun ?? true,
            v =>
            {
                if (_openingPromptDraftRules != null) _openingPromptDraftRules.PromptTendencyBeforeRun = v;
                if (_normalRules != null)
                {
                    _normalRules.PromptTendencyBeforeRun = v;
                    _normalBuf?.SyncFromRules(_normalRules);
                    PersistMigratedDefaultRulesAsync(_normalRules.Clone());
                }
                SyncPromptBeforeRunToggles(v);
            },
            fontSize: 13f);

        var btnRow = _ui.CreateHorizontalRow("BtnRow", card.transform, spacing: 10f);
        var btnCancel = _ui.CreateButton("BtnCancel", btnRow.transform, "暂不锁定（先看事件）", 13.5f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, DismissOpeningPromptOnly);
        NativeUguiFactory.SetLayout(btnCancel.Root, minW: 164f, prefW: 172f, minH: 36f);

        var sp = new GameObject("Spacer", typeof(RectTransform));
        sp.transform.SetParent(btnRow.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(sp, flexW: 1f);

        var btnSkip = _ui.CreateButton("BtnSkip", btnRow.transform, "不选倾向并锁定 (0项)", 14f, NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
        {
            LockOpeningTendencyOnActiveRunAsync(0UL, closePromptAfter: true);
        });
        NativeUguiFactory.SetLayout(btnSkip.Root, minW: 184f, prefW: 192f, minH: 36f);

        var btnConfirm = _ui.CreateButton("BtnConfirm", btnRow.transform, "确认锁定本局倾向", 14.5f, NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
        {
            LockOpeningTendencyOnActiveRunAsync(_openingPromptDraftRules.SelectedArchetypeMask, closePromptAfter: true);
        }, borderColor: NativeUguiFactory.ColGold, fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(btnConfirm.Root, minW: 188f, prefW: 196f, minH: 36f);

        _preRunPromptRoot.SetActive(false);
    }

    private void SyncPromptBeforeRunToggles(bool enabled)
    {
        if (_normalWidgets?.PromptTendencyLayer2Toggle?.Toggle != null)
        {
            _normalWidgets.PromptTendencyLayer2Toggle.Toggle.SetIsOnWithoutNotify(enabled);
        }
        if (_normalArchetypeGrid?.PromptBeforeRunToggle?.Toggle != null)
        {
            _normalArchetypeGrid.PromptBeforeRunToggle.Toggle.SetIsOnWithoutNotify(enabled);
        }
        if (_tourneyPersonalArchetypeGrid?.PromptBeforeRunToggle?.Toggle != null)
        {
            _tourneyPersonalArchetypeGrid.PromptBeforeRunToggle.Toggle.SetIsOnWithoutNotify(enabled);
        }
        if (_preRunPromptAutoToggle?.Toggle != null)
        {
            _preRunPromptAutoToggle.Toggle.SetIsOnWithoutNotify(enabled);
        }
    }

    private void RefreshOpeningPromptVisuals()
    {
        if (!_preRunBuilt || _preRunPromptRoot == null) return;
        if (_openingPromptTitleText != null)
        {
            string modeLabel = IsActiveRunTournamentMode() ? "锦标赛" : "常规/排位";
            _openingPromptTitleText.text = $"[{modeLabel}] {FormatHeroZh(DetectCurrentHero())} · 开局流派倾向确认（本局仅此 1 次，确认后途中不可修改）";
        }
        if (_preRunPromptAutoToggle?.Toggle != null)
        {
            _preRunPromptAutoToggle.Toggle.SetIsOnWithoutNotify(_normalRules?.PromptTendencyBeforeRun ?? true);
        }
        RefreshArchetypeGrid(_preRunArchetypeGrid, _openingPromptDraftRules);
    }

    // ── 事件驱动增量刷新（仅在状态变化或界面打开时调用，绝不每帧执行）────────

    private void UpdateSafeViewportRootIfNeeded(bool force = false)
    {
        if (_safeViewportRoot == null) return;

        int sw = Screen.width;
        int sh = Screen.height;
        if (_cachedMainCam == null || !_cachedMainCam.isActiveAndEnabled)
        {
            _cachedMainCam = Camera.main;
        }
        Rect camRect = _cachedMainCam != null ? _cachedMainCam.rect : new Rect(0f, 0f, 1f, 1f);
        Rect lbRect = TryReadLetterBoxScreenRect();

        if (!force
            && sw == _lastViewportScreenW
            && sh == _lastViewportScreenH
            && RectApproximatelyEqual(camRect, _lastViewportCamRect)
            && RectApproximatelyEqual(lbRect, _lastLetterBoxRect))
        {
            return;
        }

        _lastViewportScreenW = sw;
        _lastViewportScreenH = sh;
        _lastViewportCamRect = camRect;
        _lastLetterBoxRect = lbRect;

        Rect safeRect;
        if (IsNormalizedCropRect(lbRect))
        {
            // 优先对齐游戏原生 LetterBoxManager.CurrentScreenRect，确保 16:9 / 16:10 / 超宽屏 / 窄窗一致贴边
            safeRect = ClampNormalizedRect(lbRect);
        }
        else if (IsNormalizedCropRect(camRect))
        {
            safeRect = ClampNormalizedRect(camRect);
        }
        else
        {
            safeRect = ComputeGameViewportSafeRect(sw, sh);
        }

        _safeViewportRoot.anchorMin = new Vector2(safeRect.xMin, safeRect.yMin);
        _safeViewportRoot.anchorMax = new Vector2(safeRect.xMax, safeRect.yMax);
        _safeViewportRoot.offsetMin = Vector2.zero;
        _safeViewportRoot.offsetMax = Vector2.zero;

        // 分辨率/安全区变更时同步钳制模态主窗大小并刷新胶囊自适应宽度（D4-P1-11）
        FitModalWindowToSafeViewport();
        _lastPillKey = "";
        _lastInRunBadgeKey = "";
        _nextHudSyncTime = 0f;
    }

    private void FitModalWindowToSafeViewport()
    {
        if (_modalWindowRt == null || _modalCanvas == null) return;
        try
        {
            float scaleFactor = _modalCanvas.scaleFactor > 0.01f ? _modalCanvas.scaleFactor : 1f;
            float logicalW = Screen.width / scaleFactor;
            float logicalH = Screen.height / scaleFactor;
            if (logicalW < 100f || logicalH < 100f) return;

            float clampedW = Mathf.Clamp(logicalW * 0.92f, 760f, 1260f);
            float clampedH = Mathf.Clamp(logicalH * 0.90f, 520f, 880f);
            _modalWindowRt.sizeDelta = new Vector2(clampedW, clampedH);
        }
        catch { }
    }

    private static bool RectApproximatelyEqual(Rect a, Rect b)
        => Mathf.Abs(a.x - b.x) < 0.0005f
           && Mathf.Abs(a.y - b.y) < 0.0005f
           && Mathf.Abs(a.width - b.width) < 0.0005f
           && Mathf.Abs(a.height - b.height) < 0.0005f;

    private static bool IsNormalizedCropRect(Rect r)
        => r.width > 0.05f && r.height > 0.05f
           && (Mathf.Abs(r.xMin) > 0.001f
               || Mathf.Abs(r.yMin) > 0.001f
               || Mathf.Abs(r.xMax - 1f) > 0.001f
               || Mathf.Abs(r.yMax - 1f) > 0.001f);

    private static Rect ClampNormalizedRect(Rect r)
    {
        float xMin = Mathf.Clamp01(r.xMin);
        float yMin = Mathf.Clamp01(r.yMin);
        float xMax = Mathf.Clamp01(r.xMax);
        float yMax = Mathf.Clamp01(r.yMax);
        return new Rect(xMin, yMin, Mathf.Max(0.05f, xMax - xMin), Mathf.Max(0.05f, yMax - yMin));
    }

    private static Rect TryReadLetterBoxScreenRect()
    {
        try
        {
            if (!_letterBoxTypeChecked)
            {
                _letterBoxTypeChecked = true;
                var lbType = AccessTools.TypeByName("TheBazaar.UI.LetterBoxManager");
                var prop = lbType?.GetProperty("CurrentScreenRect", BindingFlags.Public | BindingFlags.Static);
                if (prop != null && prop.PropertyType == typeof(Rect) && prop.GetMethod != null)
                {
                    _letterBoxScreenRectGetter = (Func<Rect>)Delegate.CreateDelegate(typeof(Func<Rect>), prop.GetMethod);
                }
            }
            if (_letterBoxScreenRectGetter != null)
            {
                Rect r = _letterBoxScreenRectGetter();
                if (r.width > 0.05f && r.height > 0.05f) return r;
            }
        }
        catch { }
        return new Rect(0f, 0f, 1f, 1f);
    }

    private static Rect ComputeGameViewportSafeRect(int screenW, int screenH)
    {
        if (screenW <= 0 || screenH <= 0)
        {
            return new Rect(0f, 0f, 1f, 1f);
        }

        // 对齐游戏原生 LetterBoxManager 支持区间 [16:10, 21:9]：16:9 与 16:10 均全幅匹配真实边栏，仅更窄或更宽窗口启用对称内缩
        const float minAspect = 16f / 10f;
        const float maxAspect = 21f / 9f;
        float windowAspect = (float)screenW / screenH;
        if (windowAspect < minAspect - 0.001f)
        {
            float h = windowAspect / minAspect;
            float ym = (1f - h) * 0.5f;
            return new Rect(0f, ym, 1f, h);
        }
        if (windowAspect > maxAspect + 0.001f)
        {
            float w = maxAspect / windowAspect;
            float xm = (1f - w) * 0.5f;
            return new Rect(xm, 0f, w, 1f);
        }
        return new Rect(0f, 0f, 1f, 1f);
    }

    private static void ApplyInRunPillButtonColors(Button btn, Color normalBg, Color hoverBg)
    {
        if (btn == null) return;
        NativeUguiFactory.ApplyButtonColors(btn, normalBg, hoverBg);
        var cb = btn.colors;
        // 战斗期间保持胶囊显色不变，不随 interactable=false 灰暗化
        cb.disabledColor = normalBg;
        btn.colors = cb;
    }

    private float ResolveSafeViewportCanvasWidth()
    {
        if (_safeViewportRoot != null && _safeViewportRoot.rect.width > 200f)
        {
            return _safeViewportRoot.rect.width;
        }
        if (_hudCanvas != null)
        {
            var crt = (RectTransform)_hudCanvas.transform;
            if (crt.rect.width > 200f) return crt.rect.width;
        }
        return 1920f;
    }

    private float ResolveSafeViewportCanvasHeight()
    {
        if (_safeViewportRoot != null && _safeViewportRoot.rect.height > 200f)
        {
            return _safeViewportRoot.rect.height;
        }
        if (_hudCanvas != null)
        {
            var crt = (RectTransform)_hudCanvas.transform;
            if (crt.rect.height > 200f) return crt.rect.height;
        }
        return 1080f;
    }

    private bool HasCircleIndicatorGlyphs()
    {
        if (_cachedCircleGlyphsSupported.HasValue && _ui.HasVerifiedChineseFont)
        {
            return _cachedCircleGlyphsSupported.Value;
        }
        var font = _ui.Font;
        if (font == null) return false;
        try
        {
            bool ok = font.HasCharacter('\u25CF', searchFallbacks: true, tryAddCharacter: true)
                   && font.HasCharacter('\u25CB', searchFallbacks: true, tryAddCharacter: true);
            if (_ui.HasVerifiedChineseFont)
            {
                _cachedCircleGlyphsSupported = ok;
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPostOpeningRunAppState(string appState)
    {
        if (string.IsNullOrEmpty(appState)) return false;
        return string.Equals(appState, "EncounterState", StringComparison.Ordinal)
            || string.Equals(appState, "PedestalState", StringComparison.Ordinal)
            || string.Equals(appState, "LootState", StringComparison.Ordinal)
            || string.Equals(appState, "LevelUpState", StringComparison.Ordinal)
            || string.Equals(appState, "CombatState", StringComparison.Ordinal)
            || string.Equals(appState, "PVPCombatState", StringComparison.Ordinal)
            || string.Equals(appState, "ReplayState", StringComparison.Ordinal)
            || string.Equals(appState, "TournamentPvpChoiceState", StringComparison.Ordinal)
            || string.Equals(appState, "TournamentWaitingRoomState", StringComparison.Ordinal)
            || string.Equals(appState, "EndRunVictoryState", StringComparison.Ordinal)
            || string.Equals(appState, "EndRunDefeatState", StringComparison.Ordinal);
    }

    private static string ReadCurrentRunWindowInfo(out uint day, out uint hour, out string appState)
    {
        day = 0;
        hour = 0;
        appState = GameInspector.GetAppStateName();
        var run = GameInspector.GetDataRun();
        if (run == null) return "";
        try
        {
            day = Convert.ToUInt32(GameInspector.GetMember(run, "Day") ?? 0u);
            hour = Convert.ToUInt32(GameInspector.GetMember(run, "Hour") ?? 0u);
            string id = GameInspector.GetMember(run, "RunId")?.ToString()
                ?? GameInspector.GetMember(run, "Id")?.ToString();
            if (!string.IsNullOrEmpty(id)) return id;
            int objIdentity = RuntimeHelpers.GetHashCode(run);
            return $"{objIdentity}|{GameInspector.GetMember(run, "Hero")}|{GameInspector.GetMember(run, "PlayMode")}";
        }
        catch
        {
            return "";
        }
    }

    private bool IsOpeningEditableInRun()
    {
        string scene = GameInspector.GetActiveSceneName();
        if (GameInspector.IsMainMenuSceneName(scene)) return false;
        ReadCurrentRunWindowInfo(out uint day, out uint hour, out string appState);
        if (!GameInspector.IsActiveInRunState(scene, appState)) return false;
        if (_activeRunTendencyLocked || !_activeRunAllowTendency) return false;
        return day == 1 && hour == 1 && string.Equals(appState, "ChoiceState", StringComparison.Ordinal);
    }

    private bool IsPersonalTendencyLockedInActiveRun()
    {
        string scene = GameInspector.GetActiveSceneName();
        if (GameInspector.IsMainMenuSceneName(scene)) return false;
        string appState = GameInspector.GetAppStateName();
        if (!GameInspector.IsActiveInRunState(scene, appState)) return false;
        return !IsOpeningEditableInRun();
    }

    private void RefreshHudOverlays(bool force = false)
    {
        EnsureHudBuilt();
        if (force)
        {
            UpdateSafeViewportRootIfNeeded(force: true);
        }
        if (!_ui.HasNativeChineseFont && (force || Time.unscaledTime >= _nextNativeFontCheckTime))
        {
            _nextNativeFontCheckTime = Time.unscaledTime + 2.0f;
            if (_ui.RefreshNativeAssetsIfNeeded(forceRescan: false))
            {
                _cachedCircleGlyphsSupported = null;
            }
        }

        string activeScene = GameInspector.GetActiveSceneName();
        bool inMainMenu = GameInspector.IsMainMenuSceneName(activeScene);
        bool inCombat = IsInActiveCombatPlayback();
        bool inRun = !inMainMenu && GameInspector.IsActiveInRunState(activeScene, GameInspector.GetAppStateName());
        bool hasGlyphs = HasCircleIndicatorGlyphs();
        float safeW = ResolveSafeViewportCanvasWidth();
        float safeH = ResolveSafeViewportCanvasHeight();
        int safeWidthBucket = Mathf.RoundToInt(safeW);
        int safeHeightBucket = Mathf.RoundToInt(safeH);

        if (inRun)
        {
            string runKey = ReadCurrentRunWindowInfo(out uint day, out uint hour, out string appState);
            // 注意：进入 Gameplay 场景初期有 ~120ms 处于 StartRunAppState/null 过渡态，仅在真正离开首小时 ChoiceState 后才视为离开开场窗口
            bool leftOpeningWindow = day > 1 || hour > 1 || IsPostOpeningRunAppState(appState);
            bool newlyLocked = false;
            if (leftOpeningWindow)
            {
                if (!_activeRunTendencyLocked)
                {
                    _activeRunTendencyLocked = true;
                    newlyLocked = true;
                }
                if (_showPreRunPrompt) DismissOpeningPromptOnly();
            }

            bool readyToFetchOpeningState = day == 1 && hour == 1 && string.Equals(appState, "ChoiceState", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(runKey)
                && !string.Equals(_activeRunFetchedId, runKey, StringComparison.OrdinalIgnoreCase)
                && !_activeRunFetchInFlight
                && Time.unscaledTime >= _nextActiveRunRetryTime
                && (readyToFetchOpeningState || leftOpeningWindow))
            {
                _activeRunFetchedId = runKey;
                _activeRunTendencyLocked = leftOpeningWindow;
                _activeRunAllowTendency = true;
                FetchActiveRunTendencyStateAsync(runKey);
            }
            if (newlyLocked && _isOpen)
            {
                RefreshModalContentsIfOpen();
            }
        }
        else if (_showPreRunPrompt)
        {
            DismissOpeningPromptOnly();
        }

        // 1. 主菜单 / 英雄选择页 / 锦标赛大厅 规则状态胶囊
        bool showPill = inMainMenu && !inCombat && !_isOpen && !_showPreRunPrompt;
        if (_menuRulePillBtn != null && _menuRulePillBtn.Root.activeSelf != showPill)
        {
            _menuRulePillBtn.Root.SetActive(showPill);
        }

        bool dockLeft = IsHudDockedLeft();
        bool menuCollapsed = IsEffectiveHudDockCollapsed(isInRun: false);
        bool inRunCollapsed = IsEffectiveHudDockCollapsed(isInRun: true);
        bool menuDragging = _menuDockDrag != null && _menuDockDrag.IsDragging;
        bool inRunDragging = _inRunDockDrag != null && _inRunDockDrag.IsDragging;
        float dockOffsetY = GetHudDockOffsetY();
        int dockOffsetYBucket = Mathf.RoundToInt(dockOffsetY);

        bool tourneyContext = showPill && IsTournamentUiContext();
        bool showMenuShare = showPill && !tourneyContext && !menuCollapsed && !menuDragging;
        if (showPill && !menuDragging)
        {
            var targetRules = ResolveHudDisplayRules(tourneyContext);
            var sum = SummarizeRules(targetRules, tourneyContext);
            string key = $"{tourneyContext}|{sum.IsCustomActive}|{sum.ActiveCount}|{sum.SummaryText}|{_isOpen}|{hasGlyphs}|{_ui.HasVerifiedChineseFont}|{safeWidthBucket}|{safeHeightBucket}|{dockLeft}|{menuCollapsed}|{dockOffsetYBucket}|{showMenuShare}";
            if (force || !string.Equals(_lastPillKey, key, StringComparison.Ordinal))
            {
                _lastPillKey = key;
                ApplyDualStatePillVisuals(sum, tourneyContext, hasGlyphs, safeW, safeH, dockLeft, menuCollapsed, dockOffsetY, showMenuShare);
            }
        }

        // 1b. 主菜单「分享码」按钮：仅在侧边卡展开且未拖动时紧贴侧边卡正下方显示（收起或锦标赛大厅时隐藏）
        if (_menuShareBtn != null)
        {
            if (_menuShareBtn.Root.activeSelf != showMenuShare) _menuShareBtn.Root.SetActive(showMenuShare);
            if (showMenuShare)
            {
                var pr = (RectTransform)_menuRulePillBtn.Root.transform;
                var sr = (RectTransform)_menuShareBtn.Root.transform;
                PositionShareButtonUnderSideDock(sr, pr, dockLeft);
            }
        }

        // 2. 局内侧边贴边停靠规则浮标（默认收起为 18×76 极窄半露贴边耳标，零遮挡卡牌/商店/技能/详情）
        bool showInRunBadge = inRun && !_isOpen;
        if (_inRunBadgeGo != null && _inRunBadgeGo.activeSelf != showInRunBadge)
        {
            _inRunBadgeGo.SetActive(showInRunBadge);
        }

        bool isTourneyRun = inRun && IsActiveRunTournamentMode();
        bool showRunShare = showInRunBadge && !inRunCollapsed && !inCombat && !isTourneyRun && !inRunDragging;
        if (showInRunBadge && !inRunDragging)
        {
            var displayRules = ResolveInRunDisplayRules(isTourneyRun);
            var sum = SummarizeInRunDisplayRules(isTourneyRun);
            ReadCurrentRunProgress(out int runDay, out int runVictories);
            string mutKey = displayRules?.MutatorIds != null && displayRules.MutatorIds.Count > 0
                ? string.Join(",", displayRules.MutatorIds)
                : "";
            string hexKey = _activeRunHextechIds.Count > 0
                ? string.Join(",", _activeRunHextechIds)
                : "";
            string evKey = _activeRunOpeningEventIds.Count > 0
                ? string.Join(",", _activeRunOpeningEventIds)
                : (displayRules?.StartingOfficialEventIds != null && displayRules.StartingOfficialEventIds.Count > 0
                    ? string.Join(",", displayRules.StartingOfficialEventIds)
                    : "");
            string partnerKey = _activeRunPartnerHeroes.Count > 0
                ? string.Join(",", _activeRunPartnerHeroes)
                : "";
            string key = $"{isTourneyRun}|{sum.IsCustomActive}|{sum.ActiveCount}|{sum.SummaryText}|{inCombat}|{hasGlyphs}|{_ui.HasVerifiedChineseFont}|{safeWidthBucket}|{safeHeightBucket}|{_activeRunTendencyLocked}|{_activeRunRules != null}|{_activeRunIsCustomRuleRun}|{dockLeft}|{inRunCollapsed}|{dockOffsetYBucket}|{showRunShare}|{displayRules?.SpecialModeId}|{displayRules?.PresetId}|{mutKey}|{hexKey}|{_activeRunHextechDetails.Count}|{_activeRunHextechStageIndex}|{evKey}|{partnerKey}|{displayRules?.AllowMultiplePartnerPortals}|{runDay}|{runVictories}|{_activeRunBossRushWavesCleared}|{_activeRunStartNoticeZh}|{_activeRunSeedText}|{_activeRunPinnedLineupName}|{_catalogLoaded}";
            if (force || !string.Equals(_lastInRunBadgeKey, key, StringComparison.Ordinal))
            {
                _lastInRunBadgeKey = key;
                ApplyInRunBadgeVisuals(displayRules, sum, isTourneyRun, inCombat, hasGlyphs, safeW, safeH, dockLeft, inRunCollapsed, dockOffsetY, runDay, runVictories, showRunShare);
            }
        }

        // 2b. 局内「分享这局」按钮：仅在侧边卡展开且非战斗/非锦标赛/未拖动时紧贴侧边卡正下方显示
        if (_inRunShareBtn != null)
        {
            if (_inRunShareBtn.Root.activeSelf != showRunShare) _inRunShareBtn.Root.SetActive(showRunShare);
            if (showRunShare && _inRunBadgeRt != null)
            {
                var sr = (RectTransform)_inRunShareBtn.Root.transform;
                PositionShareButtonUnderSideDock(sr, _inRunBadgeRt, dockLeft);
            }
        }

        // 2c. 局内侧边常驻「刷新」快捷按钮：紧贴侧边耳标/卡片正上方，一眼可见一步直达（不与下方分享钮冲突）
        bool showQuickReset = showInRunBadge && !inRunDragging
            && BazaarLauncher.Modules.VisualQuickResetModule.IsSideButtonEnabled();
        if (_inRunQuickResetBtn != null)
        {
            if (_inRunQuickResetBtn.Root.activeSelf != showQuickReset)
            {
                _inRunQuickResetBtn.Root.SetActive(showQuickReset);
            }
            if (showQuickReset && _inRunBadgeRt != null)
            {
                var qrt = (RectTransform)_inRunQuickResetBtn.Root.transform;
                ApplyDockRoundedSprites(_inRunQuickResetBtn.Background, _inRunQuickResetBtn.Border, dockLeft, useEdgeTab: inRunCollapsed);
                qrt.sizeDelta = inRunCollapsed
                    ? new Vector2(HudEdgeDockMath.TuckedWidth, 38f)
                    : new Vector2(126f, 26f);
                UpdateQuickResetButtonLabel(holding: false, progress: 0f, collapsedOverride: inRunCollapsed);
                PositionQuickResetButtonAboveSideDock(qrt, _inRunBadgeRt, dockLeft);
            }
        }

        // 规则浮标已迁至屏幕侧边，战斗倍速条与锦标赛等待横幅统一贴右上角设置齿轮旁顶栏（y=-10），不侵入卡牌区
        const float topBarY = -10f;
        if (_speedChipRt != null)
        {
            var pos = _speedChipRt.anchoredPosition;
            if (Mathf.Abs(pos.y - topBarY) > 0.5f)
            {
                _speedChipRt.anchoredPosition = new Vector2(pos.x, topBarY);
            }
        }
        if (_tourneyWaitBannerRt != null)
        {
            var pos = _tourneyWaitBannerRt.anchoredPosition;
            if (Mathf.Abs(pos.y - topBarY) > 0.5f)
            {
                _tourneyWaitBannerRt.anchoredPosition = new Vector2(pos.x, topBarY);
            }
        }

        // 3. 战斗界面右上角倍速切换小芯片（0.5x / 1x / 2x / 3x / 5x）
        bool showSpeedChip = inCombat && !_isOpen;
        if (_speedChipGo != null && _speedChipGo.activeSelf != showSpeedChip)
        {
            _speedChipGo.SetActive(showSpeedChip);
        }
        if (showSpeedChip)
        {
            float eff = CombatPatch.GetDisplayCombatSpeed();
            int effTenths = Mathf.RoundToInt(eff * 10f);
            if (force || _lastSpeedTenths != effTenths)
            {
                _lastSpeedTenths = effTenths;
                for (int i = 0; i < _speedChipButtons.Length; i++)
                {
                    float v = SpeedChipValues[i];
                    bool active = Mathf.Abs(eff - v) < 0.2f;
                    var btn = _speedChipButtons[i];
                    NativeUguiFactory.ApplyButtonColors(
                        btn.Button,
                        active ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                        active ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
                    btn.Label.color = active ? Color.white : NativeUguiFactory.ColCream;
                    if (btn.Border != null)
                    {
                        btn.Border.color = active ? NativeUguiFactory.ColGold : new Color(0.45f, 0.38f, 0.22f, 0.7f);
                    }
                }
            }
        }

        // 4. 锦标赛多真人回合等待对手同步横幅（CanStartPvp == false / WaitingForOtherPlayers / 错误提示拦截）
        string waitTitle = "", waitSub = "";
        bool hasUrgentTimer = false;
        bool showTourneyWait = inRun && !inCombat && !_isOpen && isTourneyRun
            && TryBuildTourneyWaitBannerText(out waitTitle, out waitSub, out hasUrgentTimer);
        if (_tourneyWaitBannerGo != null && _tourneyWaitBannerGo.activeSelf != showTourneyWait)
        {
            _tourneyWaitBannerGo.SetActive(showTourneyWait);
        }
        if (showTourneyWait && _tourneyWaitTitleText != null && _tourneyWaitSubText != null)
        {
            string wkey = $"{waitTitle}|{waitSub}|{hasUrgentTimer}";
            if (force || !string.Equals(_lastTourneyWaitKey, wkey, StringComparison.Ordinal))
            {
                _lastTourneyWaitKey = wkey;
                _tourneyWaitTitleText.text = waitTitle;
                _tourneyWaitSubText.text = waitSub;
                if (_tourneyWaitBannerDot != null)
                {
                    _tourneyWaitBannerDot.color = hasUrgentTimer
                        ? NativeUguiFactory.ColEmeraldText
                        : NativeUguiFactory.ColGold;
                }
            }
        }

        // 4b. 局内底部技能栏旁「+N · 全部技能」快捷入口按钮（Wave173 海量技能栏溢出样式优化）
        RefreshSkillOverflowHudEntry(inRun, inCombat, safeW, safeH);
        bool showSkillOverflow = _skillOverflowEntryBtn?.Root != null && _skillOverflowEntryBtn.Root.activeSelf;

        // 5. 隐藏画布与射线检测彻底休眠（消除空转 Overdraw 与 EventSystem 射线扫描损耗）
        if (_hudCanvas != null)
        {
            // P1-49：将活跃 Toast 与技能总览入口纳入 anyHud，避免弹窗打开或主菜单关闭胶囊时被定时 RefreshHudOverlays 误熄灭
            bool showToast = _toastGo != null && _toastGo.activeSelf;
            bool anyHud = showPill || showInRunBadge || showSpeedChip || showTourneyWait || showToast || showSkillOverflow;
            if (_hudCanvas.enabled != anyHud) _hudCanvas.enabled = anyHud;
            if (_hudRaycaster != null)
            {
                // 侧边耳标收起/展开/上下拖动与底部全部技能入口按钮在局内始终保持可点击
                bool needHudRay = showPill || showInRunBadge || showSpeedChip || showSkillOverflow;
                if (_hudRaycaster.enabled != needHudRay) _hudRaycaster.enabled = needHudRay;
            }
        }
        if (_modalCanvas != null)
        {
            bool needModal = _isOpen || _showPreRunPrompt;
            if (_modalCanvas.enabled != needModal) _modalCanvas.enabled = needModal;
            if (_modalRaycaster != null && _modalRaycaster.enabled != needModal) _modalRaycaster.enabled = needModal;
        }
    }

    private CustomRunRuleSet ResolveInRunDisplayRules(bool isTourneyRun)
    {
        // P1-15：在活跃局中优先展示服务端 /custom-rules/me/active-run-tendency 下发的权威 SQLite 活跃局规则 _activeRunRules，
        // 不再误读大厅可变 _normalRules，彻底根治冷重启续玩后右上角 HUD 退回灰色「官方标准规则 (F8)」
        var baseRules = _activeRunRules != null
            ? _activeRunRules
            : (isTourneyRun ? (_currentLobby?.Rules ?? _lobbyRules) : _normalRules);
        var display = baseRules != null ? baseRules.Clone() : new CustomRunRuleSet();
        if (!_activeRunAllowTendency)
        {
            display.SelectedArchetypeMask = 0UL;
        }
        else if (_activeRunTendencyLocked)
        {
            display.SelectedArchetypeMask = _activeRunLockedMask;
        }
        else
        {
            display.SelectedArchetypeMask = _activeRunRules != null
                ? _activeRunRules.SelectedArchetypeMask
                : (_normalRules?.SelectedArchetypeMask ?? 0UL);
        }
        return display;
    }

    /// <summary>P1-15：统一汇总局内权威展示规则；若服务端显式标注 isCustomRuleRun=true（例如仅勾选本局 Mod 列表）则兜底点亮自定义规则状态。</summary>
    private RuleActivationSummary SummarizeInRunDisplayRules(bool isTourneyRun)
    {
        var baseRules = _activeRunRules != null
            ? _activeRunRules
            : (isTourneyRun ? (_currentLobby?.Rules ?? _lobbyRules) : _normalRules);

        ulong effectiveMask;
        if (!_activeRunAllowTendency)
        {
            effectiveMask = 0UL;
        }
        else if (_activeRunTendencyLocked)
        {
            effectiveMask = _activeRunLockedMask;
        }
        else
        {
            effectiveMask = _activeRunRules != null
                ? _activeRunRules.SelectedArchetypeMask
                : (_normalRules?.SelectedArchetypeMask ?? 0UL);
        }

        // 若目标规则集的流派掩码与有效掩码一致，直接只读汇总，彻底免除周期性 baseRules.Clone() 深拷贝堆分配
        var effectiveDisplayRules = (baseRules != null && baseRules.SelectedArchetypeMask == effectiveMask)
            ? baseRules
            : ResolveInRunDisplayRules(isTourneyRun);
        var sum = SummarizeRules(effectiveDisplayRules, isTourneyRun);
        if (!sum.IsCustomActive && _activeRunRules != null && _activeRunIsCustomRuleRun)
        {
            int modCount = _activeRunRules.SelectedModIds?.Count ?? 0;
            string fallbackSummary = modCount > 0 ? $"本局 Mod×{modCount}" : "自定义规则";
            return new RuleActivationSummary(true, true, Math.Max(1, modCount), fallbackSummary);
        }
        return sum;
    }

    private static BepInEx.Configuration.ConfigEntry<bool> EnsureAutoTuckConfigEntry()
    {
        if (_hudDockAutoTuckIdleBound) return _hudDockAutoTuckIdleEntry;
        var cfg = BazaarLauncherPlugin.HudDockSide?.ConfigFile;
        if (cfg == null) return null;
        _hudDockAutoTuckIdleBound = true;
        try
        {
            _hudDockAutoTuckIdleEntry = cfg.Bind(
                "UI",
                "HudDockAutoTuckIdle",
                false,
                "展开侧边浮窗后空闲 6 秒（鼠标未悬停时）自动收纳为侧边 F8 入口按钮（默认关闭，保持清晰常驻）。");
        }
        catch
        {
            _hudDockAutoTuckIdleEntry = null;
        }
        return _hudDockAutoTuckIdleEntry;
    }

    private static bool IsHudDockedLeft()
        => string.Equals(BazaarLauncherPlugin.HudDockSide?.Value, "Left", StringComparison.OrdinalIgnoreCase);

    private static bool IsHudDockCollapsed(bool isInRun)
        => isInRun
            ? (BazaarLauncherPlugin.HudDockInRunCollapsed?.Value ?? true)
            : (BazaarLauncherPlugin.HudDockMenuCollapsed?.Value ?? false);

    private bool IsEffectiveHudDockCollapsed(bool isInRun)
        => IsHudDockCollapsed(isInRun) || (isInRun ? _inRunIdleAutoTucked : _menuIdleAutoTucked);

    private static bool IsHudDockAutoTuckIdleEnabled()
    {
        var entry = EnsureAutoTuckConfigEntry();
        return entry != null ? entry.Value : _hudDockAutoTuckIdleFallback;
    }

    private void SetHudDockAutoTuckIdle(bool enabled)
    {
        _hudDockAutoTuckIdleFallback = enabled;
        var entry = EnsureAutoTuckConfigEntry();
        if (entry != null)
        {
            entry.Value = enabled;
            try { entry.ConfigFile?.Save(); } catch { }
        }
        if (!enabled)
        {
            _menuIdleAutoTucked = false;
            _inRunIdleAutoTucked = false;
        }
        _dockLastInteractTime = Time.unscaledTime;
        RefreshHudOverlays(force: true);
        RefreshModalDockToggleVisual();
    }

    private float GetHudDockOffsetY(float widgetHeight = HudEdgeDockMath.TuckedHeight, float extraBottomReserve = 0f)
    {
        float raw = BazaarLauncherPlugin.HudDockOffsetY?.Value ?? 60f;
        return HudEdgeDockMath.ClampOffsetY(raw, ResolveSafeViewportCanvasHeight(), widgetHeight, extraBottomReserve);
    }

    private static void SaveHudDockConfig()
    {
        try { BazaarLauncherPlugin.HudDockSide?.ConfigFile?.Save(); } catch { }
    }

    private void SetHudDockSide(bool dockLeft)
    {
        if (BazaarLauncherPlugin.HudDockSide != null)
        {
            BazaarLauncherPlugin.HudDockSide.Value = dockLeft ? "Left" : "Right";
            SaveHudDockConfig();
        }
        _dockSnapAnimActive = false;
        _dockLastInteractTime = Time.unscaledTime;
        RefreshHudOverlays(force: true);
        RefreshModalDockToggleVisual();
    }

    private void ToggleHudDockSide() => SetHudDockSide(!IsHudDockedLeft());

    private void SetHudDockCollapsed(bool isInRun, bool collapsed, bool persist)
    {
        if (isInRun)
        {
            _inRunIdleAutoTucked = false;
            if (persist && BazaarLauncherPlugin.HudDockInRunCollapsed != null)
            {
                BazaarLauncherPlugin.HudDockInRunCollapsed.Value = collapsed;
                SaveHudDockConfig();
            }
            else if (!persist)
            {
                _inRunIdleAutoTucked = collapsed;
            }
        }
        else
        {
            _menuIdleAutoTucked = false;
            if (persist && BazaarLauncherPlugin.HudDockMenuCollapsed != null)
            {
                BazaarLauncherPlugin.HudDockMenuCollapsed.Value = collapsed;
                SaveHudDockConfig();
            }
            else if (!persist)
            {
                _menuIdleAutoTucked = collapsed;
            }
        }
        _dockSnapAnimActive = false;
        _dockLastInteractTime = Time.unscaledTime;
        RefreshHudOverlays(force: true);
        RefreshModalDockToggleVisual();
    }

    private void ToggleHudDockCollapsed(bool isInRun)
    {
        bool nextCollapsed = !IsEffectiveHudDockCollapsed(isInRun);
        SetHudDockCollapsed(isInRun, nextCollapsed, persist: true);
    }

    private void ResetHudDockPosition()
    {
        if (BazaarLauncherPlugin.HudDockSide != null) BazaarLauncherPlugin.HudDockSide.Value = "Right";
        if (BazaarLauncherPlugin.HudDockOffsetY != null) BazaarLauncherPlugin.HudDockOffsetY.Value = 60f;
        if (BazaarLauncherPlugin.HudDockInRunCollapsed != null) BazaarLauncherPlugin.HudDockInRunCollapsed.Value = true;
        if (BazaarLauncherPlugin.HudDockMenuCollapsed != null) BazaarLauncherPlugin.HudDockMenuCollapsed.Value = false;
        SaveHudDockConfig();
        _menuIdleAutoTucked = false;
        _inRunIdleAutoTucked = false;
        _dockSnapAnimActive = false;
        _dockLastInteractTime = Time.unscaledTime;
        RefreshHudOverlays(force: true);
        RefreshModalDockToggleVisual();
    }

    private bool IsActiveHudContextInRun()
    {
        string scene = GameInspector.GetActiveSceneName();
        return !GameInspector.IsMainMenuSceneName(scene)
            && GameInspector.IsActiveInRunState(scene, GameInspector.GetAppStateName());
    }

    private void EnsureDiagResultDialogBuilt()
    {
        if (_diagResultBuilt && _diagResultRoot != null && _diagResultCanvas != null) return;
        _diagResultBuilt = true;
        EnsureHudBuilt();

        // sortingOrder = 545：高于 F8 主面板(500)、原版设置弹窗与二级弹窗(535)，低于顶部 Toast(560)
        _diagResultCanvas = _ui.CreateOverlayCanvas("BazaarDiagResultDialogCanvas", _uiRootGo.transform, sortingOrder: 545);
        _diagResultRaycaster = _diagResultCanvas.GetComponent<GraphicRaycaster>();
        _diagResultCanvas.enabled = false;
        if (_diagResultRaycaster != null) _diagResultRaycaster.enabled = false;

        _diagResultRoot = new GameObject("DiagResultDialogRoot", typeof(RectTransform));
        _diagResultRoot.transform.SetParent(_diagResultCanvas.transform, worldPositionStays: false);
        NativeUguiFactory.StretchFill((RectTransform)_diagResultRoot.transform);

        var backdrop = _ui.CreateBox("Backdrop", _diagResultRoot.transform, NativeUguiFactory.ColBackdrop, rounded: false, raycastTarget: true);
        NativeUguiFactory.StretchFill((RectTransform)backdrop.transform);
        var backdropBtn = backdrop.AddComponent<Button>();
        backdropBtn.transition = Selectable.Transition.None;
        backdropBtn.onClick.AddListener(CloseDiagnosticUploadResultDialog);

        var card = _ui.CreateCard(
            "DiagResultCard",
            _diagResultRoot.transform,
            NativeUguiFactory.ColPanelBg,
            NativeUguiFactory.ColGold,
            padH: 20,
            padV: 18,
            spacing: 12f);
        var crt = (RectTransform)card.transform;
        crt.anchorMin = new Vector2(0.5f, 0.5f);
        crt.anchorMax = new Vector2(0.5f, 0.5f);
        crt.pivot = new Vector2(0.5f, 0.5f);
        crt.sizeDelta = new Vector2(560f, 310f);
        card.GetComponent<Image>().raycastTarget = true;

        _diagResultTitleText = _ui.CreateText("Title", card.transform, "上传成功", 20f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
        NativeUguiFactory.SetLayout(_diagResultTitleText.gameObject, minH: 30f);

        _diagResultCodeCard = _ui.CreateCard(
            "IncidentCodeCard",
            card.transform,
            new Color(0.05f, 0.24f, 0.16f, 0.98f),
            NativeUguiFactory.ColEmeraldText,
            padH: 14,
            padV: 12,
            spacing: 4f);
        NativeUguiFactory.SetLayout(_diagResultCodeCard, minH: 64f);

        _diagResultCodeText = _ui.CreateText("IncidentCodeText", _diagResultCodeCard.transform, "", 22f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
        _diagResultCodeText.enableAutoSizing = true;
        _diagResultCodeText.fontSizeMin = 16f;
        _diagResultCodeText.fontSizeMax = 24f;
        NativeUguiFactory.SetLayout(_diagResultCodeText.gameObject, minH: 38f);

        _diagResultBodyText = _ui.CreateText("BodyText", card.transform, "", 14f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.Center, wrap: true);
        NativeUguiFactory.SetLayout(_diagResultBodyText.gameObject, minH: 42f, flexH: 1f);

        _diagResultPathText = _ui.CreateText("PathText", card.transform, "", 11.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.Center, wrap: true);
        NativeUguiFactory.SetLayout(_diagResultPathText.gameObject, minH: 22f);
        _diagResultPathText.gameObject.SetActive(false);

        var btnRow = _ui.CreateHorizontalRow("BtnRow", card.transform, spacing: 10f);
        NativeUguiFactory.SetLayout(btnRow, minH: 40f);

        _diagResultCopyCodeBtn = _ui.CreateButton(
            "BtnDiagResultCopyCode",
            btnRow.transform,
            "复制单号",
            14f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () =>
            {
                if (!string.IsNullOrWhiteSpace(_diagResultIncidentCode))
                {
                    try { GUIUtility.systemCopyBuffer = _diagResultIncidentCode; } catch { }
                    ShowToastBanner($"已复制单号：{_diagResultIncidentCode}");
                }
            },
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_diagResultCopyCodeBtn.Root, minW: 112f, flexW: 1f, minH: 38f);

        _diagResultCopyLogBtn = _ui.CreateButton(
            "BtnDiagResultCopyLog",
            btnRow.transform,
            "复制日志",
            14f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () =>
            {
                if (!string.IsNullOrEmpty(_diagResultBundleText))
                {
                    try { GUIUtility.systemCopyBuffer = _diagResultBundleText; } catch { }
                    ShowToastBanner("已复制问题日志到剪贴板");
                }
            },
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_diagResultCopyLogBtn.Root, minW: 112f, flexW: 1f, minH: 38f);

        _diagResultExportLocalBtn = _ui.CreateButton(
            "BtnDiagResultExportLocal",
            btnRow.transform,
            "导出本地日志",
            14f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            ExportDiagnosticReportToDisk,
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(_diagResultExportLocalBtn.Root, minW: 124f, flexW: 1f, minH: 38f);

        var btnDone = _ui.CreateButton(
            "BtnDiagResultDone",
            btnRow.transform,
            "完成",
            14f,
            new Color(0.08f, 0.37f, 0.26f, 1f),
            new Color(0.12f, 0.49f, 0.35f, 1f),
            Color.white,
            CloseDiagnosticUploadResultDialog,
            borderColor: NativeUguiFactory.ColEmeraldText,
            fontStyle: FontStyles.Bold);
        NativeUguiFactory.SetLayout(btnDone.Root, minW: 96f, flexW: 0.9f, minH: 38f);

        _diagResultRoot.SetActive(false);
    }

    internal void ShowDiagnosticUploadResultDialog(BazaarLauncher.Core.PcDiagnosticsBundler.DiagnosticUploadResult result)
    {
        if (result == null) return;
        EnsureDiagResultDialogBuilt();
        if (_diagResultRoot == null || _diagResultCanvas == null) return;

        _diagResultIncidentCode = result.IncidentCode ?? string.Empty;
        _diagResultBundleText = result.BundleText ?? string.Empty;

        bool hasCode = result.UploadedToCloud && !string.IsNullOrWhiteSpace(_diagResultIncidentCode);
        bool hasLog = !string.IsNullOrEmpty(_diagResultBundleText);
        bool hasPath = !string.IsNullOrWhiteSpace(result.LocalSavedPath);

        if (result.UploadedToCloud)
        {
            _diagResultTitleText.text = "上传成功";
            _diagResultTitleText.color = NativeUguiFactory.ColEmeraldText;
            _diagResultCodeCard.SetActive(hasCode);
            if (hasCode)
            {
                _diagResultCodeText.text = $"反馈单号：{_diagResultIncidentCode}（已自动复制）";
                _diagResultBodyText.text = "把反馈单号发到 QQ 群即可方便排查问题。";
            }
            else
            {
                _diagResultBodyText.text = "问题日志已上传成功。";
            }
            _diagResultPathText.gameObject.SetActive(false);
            _diagResultCopyCodeBtn.Root.SetActive(hasCode);
            _diagResultCopyLogBtn.Root.SetActive(false);
            _diagResultExportLocalBtn.Root.SetActive(true);
        }
        else
        {
            _diagResultTitleText.text = hasPath ? "已保存到本地" : "上传未完成";
            _diagResultTitleText.color = NativeUguiFactory.ColGold;
            _diagResultCodeCard.SetActive(false);
            _diagResultBodyText.text = hasPath || hasLog
                ? "暂时无法连接反馈服务器，问题日志已自动保存到本地并复制，直接发送反馈即可。"
                : (string.IsNullOrWhiteSpace(result.DisplayMessage) ? "暂时无法连接反馈服务器，请稍后重试。" : result.DisplayMessage);
            _diagResultPathText.gameObject.SetActive(hasPath);
            if (hasPath)
            {
                _diagResultPathText.text = "保存位置：" + result.LocalSavedPath;
            }
            _diagResultCopyCodeBtn.Root.SetActive(false);
            _diagResultCopyLogBtn.Root.SetActive(hasLog);
            _diagResultExportLocalBtn.Root.SetActive(false);
        }

        _diagResultCanvas.enabled = true;
        if (_diagResultRaycaster != null) _diagResultRaycaster.enabled = true;
        _diagResultRoot.SetActive(true);
        LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)_diagResultRoot.transform);
    }

    internal void CloseDiagnosticUploadResultDialog()
    {
        if (_diagResultRoot != null) _diagResultRoot.SetActive(false);
        if (_diagResultCanvas != null) _diagResultCanvas.enabled = false;
        if (_diagResultRaycaster != null) _diagResultRaycaster.enabled = false;
    }

    private void OnModalDockToggleClicked()
    {
        bool inRun = IsActiveHudContextInRun();
        bool nextCollapsed = !IsEffectiveHudDockCollapsed(inRun);
        SetHudDockCollapsed(inRun, nextCollapsed, persist: true);
        SetStatus(nextCollapsed
            ? "已切换为贴边收纳（点击侧边按钮可展开）"
            : "已切换为展开浮窗（拖至边缘或点「贴边」可收纳）", isError: false);
        RefreshStatusBarUi();
    }

    private void RefreshModalDockToggleVisual()
    {
        if (_btnModalDockToggle == null) return;
        bool inRun = IsActiveHudContextInRun();
        bool collapsed = IsEffectiveHudDockCollapsed(inRun);
        _btnModalDockToggle.Label.text = collapsed ? "回球" : "贴边";
        NativeUguiFactory.ApplyButtonColors(
            _btnModalDockToggle.Button,
            collapsed ? NativeUguiFactory.ColCustomPillBg : new Color(0.16f, 0.14f, 0.09f, 1f),
            collapsed ? NativeUguiFactory.ColGoldBtnHover : new Color(0.25f, 0.21f, 0.13f, 1f));
        if (_btnModalDockToggle.Border != null)
        {
            _btnModalDockToggle.Border.color = collapsed ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim;
        }
        _btnModalDockToggle.Label.color = collapsed ? NativeUguiFactory.ColEmeraldText : NativeUguiFactory.ColGold;
    }

    private void OnHudDockHoverChanged(bool isInRun, bool hovered)
    {
        _ = isInRun;
        if (hovered)
        {
            _dockLastInteractTime = Time.unscaledTime;
        }
    }

    private void OnHudDockDragStarted(bool isInRun)
    {
        _dockSnapAnimActive = false;
        _dockLastInteractTime = Time.unscaledTime;
        // 拖动期间临时隐藏下方分享按钮并恢复全圆角，视觉平滑跟手
        if (isInRun)
        {
            if (_inRunShareBtn?.Root != null && _inRunShareBtn.Root.activeSelf)
                _inRunShareBtn.Root.SetActive(false);
            if (_inRunQuickResetBtn?.Root != null && _inRunQuickResetBtn.Root.activeSelf)
                _inRunQuickResetBtn.Root.SetActive(false);
            ApplyDockRoundedSprites(_inRunBadgeBg, _inRunBadgeBorder, dockLeft: false, useEdgeTab: false);
            if (_inRunDockCanvasGroup != null) _inRunDockCanvasGroup.alpha = HudEdgeDockMath.ActiveAlpha;
        }
        else
        {
            if (_menuShareBtn?.Root != null && _menuShareBtn.Root.activeSelf)
                _menuShareBtn.Root.SetActive(false);
            ApplyDockRoundedSprites(_menuRulePillBtn?.Background, _menuRulePillBtn?.Border, dockLeft: false, useEdgeTab: false);
            if (_menuDockCanvasGroup != null) _menuDockCanvasGroup.alpha = HudEdgeDockMath.ActiveAlpha;
        }
    }

    private void OnHudDockDragged2D(bool isInRun, Vector2 anchoredPos)
    {
        _dockLastInteractTime = Time.unscaledTime;
        RectTransform rt = isInRun
            ? _inRunBadgeRt
            : (_menuRulePillBtn?.Root != null ? (RectTransform)_menuRulePillBtn.Root.transform : null);
        if (rt != null)
        {
            rt.anchoredPosition = anchoredPos;
            // 展开卡片被推入左右屏边过冲区时给予轻微半透明提示，直观反馈“松手即贴边收纳”
            CanvasGroup cg = isInRun ? _inRunDockCanvasGroup : _menuDockCanvasGroup;
            if (cg != null && !IsEffectiveHudDockCollapsed(isInRun))
            {
                bool dockLeft = IsHudDockedLeft();
                float safeW = ResolveSafeViewportCanvasWidth();
                float maxTravel = Mathf.Max(0f, safeW - rt.sizeDelta.x);
                bool inPushTuckZone = dockLeft
                    ? (anchoredPos.x < -8f || anchoredPos.x > maxTravel + 8f)
                    : (anchoredPos.x > 8f || anchoredPos.x < -maxTravel - 8f);
                cg.alpha = inPushTuckZone ? 0.68f : HudEdgeDockMath.ActiveAlpha;
            }
        }
    }

    private void OnHudDockDragFinished(
        bool isInRun,
        float centerLocalX,
        float pointerLocalX,
        float pointerDeltaX,
        float finalOffsetY,
        bool startDockLeft,
        bool startCollapsed)
    {
        float safeW = ResolveSafeViewportCanvasWidth();
        float safeH = ResolveSafeViewportCanvasHeight();
        RectTransform rt = isInRun
            ? _inRunBadgeRt
            : (_menuRulePillBtn?.Root != null ? (RectTransform)_menuRulePillBtn.Root.transform : null);
        float curH = rt != null ? rt.sizeDelta.y : HudEdgeDockMath.TuckedHeight;
        float shareReserve = !isInRun || (!IsInActiveCombatPlayback() && !IsActiveRunTournamentMode())
            ? HudEdgeDockMath.ShareButtonReserveHeight
            : 0f;

        var (nextDockLeft, nextCollapsed, clampedY) = HudEdgeDockMath.ResolveDragRelease(
            safeW,
            safeH,
            curH,
            startDockLeft,
            startCollapsed,
            centerLocalX,
            pointerLocalX,
            pointerDeltaX,
            finalOffsetY,
            shareReserve);

        if (BazaarLauncherPlugin.HudDockSide != null)
            BazaarLauncherPlugin.HudDockSide.Value = nextDockLeft ? "Left" : "Right";
        if (BazaarLauncherPlugin.HudDockOffsetY != null)
            BazaarLauncherPlugin.HudDockOffsetY.Value = clampedY;
        if (isInRun)
        {
            _inRunIdleAutoTucked = false;
            if (BazaarLauncherPlugin.HudDockInRunCollapsed != null)
                BazaarLauncherPlugin.HudDockInRunCollapsed.Value = nextCollapsed;
        }
        else
        {
            _menuIdleAutoTucked = false;
            if (BazaarLauncherPlugin.HudDockMenuCollapsed != null)
                BazaarLauncherPlugin.HudDockMenuCollapsed.Value = nextCollapsed;
        }
        SaveHudDockConfig();
        _dockLastInteractTime = Time.unscaledTime;

        RefreshHudOverlays(force: true);
        RefreshModalDockToggleVisual();

        // 从当前水平中心位置平滑缓动吸附到目标屏幕边缘（纯垂直拖动几乎无横向距离时直接跳过动画）
        if (rt != null && rt.gameObject.activeSelf)
        {
            float targetX = nextCollapsed
                ? HudEdgeDockMath.TuckedEdgeMargin
                : (nextDockLeft ? HudEdgeDockMath.ExpandedEdgeMargin : -HudEdgeDockMath.ExpandedEdgeMargin);
            float startX = HudEdgeDockMath.ComputeSnapStartX(safeW, rt.sizeDelta.x, nextDockLeft, centerLocalX);
            if (Mathf.Abs(startX - targetX) > 2f)
            {
                rt.anchoredPosition = new Vector2(startX, rt.anchoredPosition.y);
                var shareBtn = isInRun ? _inRunShareBtn : _menuShareBtn;
                if (shareBtn?.Root != null && shareBtn.Root.activeSelf)
                {
                    PositionShareButtonUnderSideDock((RectTransform)shareBtn.Root.transform, rt, nextDockLeft);
                }
                if (isInRun && _inRunQuickResetBtn?.Root != null && _inRunQuickResetBtn.Root.activeSelf)
                {
                    PositionQuickResetButtonAboveSideDock((RectTransform)_inRunQuickResetBtn.Root.transform, rt, nextDockLeft);
                }
                _dockSnapAnimActive = true;
                _dockSnapAnimRt = rt;
                _dockSnapAnimIsInRun = isInRun;
                _dockSnapAnimDockLeft = nextDockLeft;
                _dockSnapAnimStartTime = Time.unscaledTime;
                _dockSnapAnimStartX = startX;
                _dockSnapAnimTargetX = targetX;
            }
        }
    }

    private void TickHudDockVisuals(float now)
    {
        if (!_hudBuilt || _isOpen) return;

        bool menuActive = _menuRulePillBtn?.Root != null && _menuRulePillBtn.Root.activeSelf;
        bool inRunActive = _inRunBadgeGo != null && _inRunBadgeGo.activeSelf;
        if (!menuActive && !inRunActive)
        {
            _dockSnapAnimActive = false;
            return;
        }

        // 1. 松手吸边 0.16s 三次缓出平滑动画
        if (_dockSnapAnimActive)
        {
            if (_dockSnapAnimRt == null || !_dockSnapAnimRt.gameObject.activeSelf)
            {
                _dockSnapAnimActive = false;
            }
            else
            {
                float t = Mathf.Clamp01((now - _dockSnapAnimStartTime) / HudEdgeDockMath.SnapAnimDurationSeconds);
                float ease = 1f - (1f - t) * (1f - t) * (1f - t);
                float x = Mathf.Lerp(_dockSnapAnimStartX, _dockSnapAnimTargetX, ease);
                _dockSnapAnimRt.anchoredPosition = new Vector2(x, _dockSnapAnimRt.anchoredPosition.y);

                var shareBtn = _dockSnapAnimIsInRun ? _inRunShareBtn : _menuShareBtn;
                if (shareBtn?.Root != null && shareBtn.Root.activeSelf)
                {
                    PositionShareButtonUnderSideDock((RectTransform)shareBtn.Root.transform, _dockSnapAnimRt, _dockSnapAnimDockLeft);
                }
                if (_dockSnapAnimIsInRun && _inRunQuickResetBtn?.Root != null && _inRunQuickResetBtn.Root.activeSelf)
                {
                    PositionQuickResetButtonAboveSideDock((RectTransform)_inRunQuickResetBtn.Root.transform, _dockSnapAnimRt, _dockSnapAnimDockLeft);
                }

                if (t >= 1f)
                {
                    _dockSnapAnimActive = false;
                }
            }
        }

        // 2. 平滑透明度过渡（收纳态空闲淡半透明 0.42f，悬停/拖动立刻提亮 0.98f）
        if (menuActive && _menuDockCanvasGroup != null)
        {
            bool collapsed = IsEffectiveHudDockCollapsed(isInRun: false);
            bool hovered = (_menuDockDrag != null && _menuDockDrag.IsHovered) || _menuShareHovered;
            bool dragging = _menuDockDrag != null && _menuDockDrag.IsDragging;
            if (!dragging)
            {
                float targetAlpha = HudEdgeDockMath.ComputeTargetAlpha(collapsed, hovered, dragging: false);
                if (Mathf.Abs(_menuDockCanvasGroup.alpha - targetAlpha) > 0.005f)
                {
                    _menuDockCanvasGroup.alpha = Mathf.MoveTowards(_menuDockCanvasGroup.alpha, targetAlpha, Time.unscaledDeltaTime * 5.2f);
                }
            }

            if (!collapsed && !hovered && !dragging && IsHudDockAutoTuckIdleEnabled()
                && (now - _dockLastInteractTime) >= HudEdgeDockMath.AutoTuckIdleSeconds)
            {
                _menuIdleAutoTucked = true;
                RefreshHudOverlays(force: true);
            }
        }

        if (inRunActive && _inRunDockCanvasGroup != null)
        {
            bool collapsed = IsEffectiveHudDockCollapsed(isInRun: true);
            bool hovered = (_inRunDockDrag != null && _inRunDockDrag.IsHovered) || _inRunShareHovered || _inRunQuickResetHovered;
            bool dragging = _inRunDockDrag != null && _inRunDockDrag.IsDragging;
            if (!dragging)
            {
                float targetAlpha = HudEdgeDockMath.ComputeTargetAlpha(collapsed, hovered, dragging: false);
                if (Mathf.Abs(_inRunDockCanvasGroup.alpha - targetAlpha) > 0.005f)
                {
                    _inRunDockCanvasGroup.alpha = Mathf.MoveTowards(_inRunDockCanvasGroup.alpha, targetAlpha, Time.unscaledDeltaTime * 5.2f);
                }
                if (_inRunQuickResetCg != null && _inRunQuickResetBtn?.Root != null && _inRunQuickResetBtn.Root.activeSelf)
                {
                    float qrTargetAlpha = IsInActiveCombatPlayback()
                        ? (_inRunQuickResetHovered ? 0.72f : 0.45f)
                        : targetAlpha;
                    if (Mathf.Abs(_inRunQuickResetCg.alpha - qrTargetAlpha) > 0.005f)
                    {
                        _inRunQuickResetCg.alpha = Mathf.MoveTowards(_inRunQuickResetCg.alpha, qrTargetAlpha, Time.unscaledDeltaTime * 5.2f);
                    }
                }
            }

            if (!collapsed && !hovered && !dragging && IsHudDockAutoTuckIdleEnabled()
                && (now - _dockLastInteractTime) >= HudEdgeDockMath.AutoTuckIdleSeconds)
            {
                _inRunIdleAutoTucked = true;
                RefreshHudOverlays(force: true);
            }
        }
    }

    private void ApplyDockRoundedSprites(Image bgImg, Image borderImg, bool dockLeft, bool useEdgeTab)
    {
        if (bgImg != null)
        {
            Sprite targetBg = useEdgeTab
                ? (dockLeft ? _ui.LeftEdgeTabSprite : _ui.RightEdgeTabSprite)
                : _ui.RoundedSprite;
            if (targetBg != null && bgImg.sprite != targetBg)
            {
                bgImg.sprite = targetBg;
                bgImg.type = Image.Type.Sliced;
            }
        }
        if (borderImg != null)
        {
            Sprite targetBorder = useEdgeTab
                ? (dockLeft ? _ui.LeftEdgeTabBorderSprite : _ui.RightEdgeTabBorderSprite)
                : _ui.BorderSprite;
            if (targetBorder != null && borderImg.sprite != targetBorder)
            {
                borderImg.sprite = targetBorder;
                borderImg.type = Image.Type.Sliced;
            }
        }
    }

    private void ApplySideDockAnchor(RectTransform rt, bool dockLeft, float offsetY, bool collapsed)
    {
        if (_dockSnapAnimActive && _dockSnapAnimRt == rt)
        {
            _dockSnapAnimActive = false;
        }
        float ax = dockLeft ? 0f : 1f;
        float marginX = collapsed
            ? HudEdgeDockMath.TuckedEdgeMargin
            : (dockLeft ? HudEdgeDockMath.ExpandedEdgeMargin : -HudEdgeDockMath.ExpandedEdgeMargin);
        rt.anchorMin = new Vector2(ax, 0.5f);
        rt.anchorMax = new Vector2(ax, 0.5f);
        rt.pivot = new Vector2(ax, 0.5f);
        rt.anchoredPosition = new Vector2(marginX, offsetY);
    }

    private static void PositionShareButtonUnderSideDock(RectTransform shareRt, RectTransform dockRt, bool dockLeft)
    {
        float ax = dockLeft ? 0f : 1f;
        shareRt.anchorMin = new Vector2(ax, 0.5f);
        shareRt.anchorMax = new Vector2(ax, 0.5f);
        shareRt.pivot = new Vector2(ax, 1f);
        var want = new Vector2(dockRt.anchoredPosition.x, dockRt.anchoredPosition.y - dockRt.sizeDelta.y * 0.5f - 5f);
        if ((shareRt.anchoredPosition - want).sqrMagnitude > 0.25f)
        {
            shareRt.anchoredPosition = want;
        }
    }

    private static void PositionQuickResetButtonAboveSideDock(RectTransform qrRt, RectTransform dockRt, bool dockLeft)
    {
        float ax = dockLeft ? 0f : 1f;
        qrRt.anchorMin = new Vector2(ax, 0.5f);
        qrRt.anchorMax = new Vector2(ax, 0.5f);
        qrRt.pivot = new Vector2(ax, 0f);
        var want = new Vector2(dockRt.anchoredPosition.x, dockRt.anchoredPosition.y + dockRt.sizeDelta.y * 0.5f + 5f);
        if ((qrRt.anchoredPosition - want).sqrMagnitude > 0.25f)
        {
            qrRt.anchoredPosition = want;
        }
    }

    private void UpdateQuickResetButtonLabel(bool holding, float progress, bool? collapsedOverride = null)
    {
        if (_inRunQuickResetBtn?.Label == null) return;
        bool collapsed = collapsedOverride ?? IsEffectiveHudDockCollapsed(isInRun: true);
        if (holding)
        {
            int pct = Mathf.Clamp(Mathf.RoundToInt(progress * 100f), 1, 99);
            _inRunQuickResetBtn.Label.fontSize = collapsed ? 11f : 11.8f;
            _inRunQuickResetBtn.Label.color = new Color(1f, 0.78f, 0.36f, 1f);
            _inRunQuickResetBtn.Label.text = collapsed ? $"重进\n{pct}%" : $"长按重进 {pct}%";
            return;
        }

        string hk = BazaarLauncher.Modules.VisualQuickResetModule.GetConfiguredHotkey();
        bool hasHk = !string.Equals(hk, "None", StringComparison.Ordinal);
        _inRunQuickResetBtn.Label.color = NativeUguiFactory.ColGold;
        if (collapsed)
        {
            _inRunQuickResetBtn.Label.fontSize = hasHk ? 11f : 12f;
            _inRunQuickResetBtn.Label.text = hasHk ? $"{hk}\n刷新" : "刷新";
        }
        else
        {
            _inRunQuickResetBtn.Label.fontSize = 11.8f;
            _inRunQuickResetBtn.Label.text = hasHk ? $"无感刷新 ({hk})" : "无感刷新画面";
        }
    }

    private static void LayoutSideDockControls(
        NativeUguiFactory.ButtonHandle sideBtn,
        NativeUguiFactory.ButtonHandle toggleBtn,
        bool dockLeft,
        bool collapsed)
    {
        if (sideBtn != null)
        {
            sideBtn.Root.SetActive(!collapsed);
            if (!collapsed)
            {
                sideBtn.Label.text = dockLeft ? "贴右" : "贴左";
                var sRt = (RectTransform)sideBtn.Root.transform;
                sRt.anchorMin = new Vector2(1f, 1f);
                sRt.anchorMax = new Vector2(1f, 1f);
                sRt.pivot = new Vector2(1f, 1f);
                sRt.anchoredPosition = new Vector2(-49f, -5f);
                sRt.sizeDelta = new Vector2(36f, 20f);
            }
        }

        if (toggleBtn != null)
        {
            // 贴边收纳态（46×98 清晰 F8 入口按钮）由整体按钮直接承担点击展开，隐藏子按钮避免窄热区重叠
            toggleBtn.Root.SetActive(!collapsed);
            if (!collapsed)
            {
                toggleBtn.Label.text = dockLeft ? "<收起" : "收起>";
                toggleBtn.Label.fontSize = 10.5f;
                var tRt = (RectTransform)toggleBtn.Root.transform;
                tRt.anchorMin = new Vector2(1f, 1f);
                tRt.anchorMax = new Vector2(1f, 1f);
                tRt.pivot = new Vector2(1f, 1f);
                tRt.anchoredPosition = new Vector2(-5f, -5f);
                tRt.sizeDelta = new Vector2(40f, 20f);
            }
        }
    }

    private void ReadCurrentRunProgress(out int day, out int victories)
    {
        day = _activeRunServerDay > 0u ? (int)_activeRunServerDay : 1;
        victories = _activeRunServerVictories ?? 0;
        try
        {
            var run = GameInspector.GetDataRun();
            if (run != null)
            {
                object rawDay = GameInspector.GetMember(run, "Day");
                if (rawDay != null)
                {
                    int parsedDay = Convert.ToInt32(rawDay);
                    if (parsedDay > 0) day = parsedDay;
                }
                object rawVic = GameInspector.GetMember(run, "Victories");
                if (rawVic != null)
                {
                    int parsedVic = Convert.ToInt32(rawVic);
                    if (parsedVic >= 0) victories = parsedVic;
                }
            }
        }
        catch { }
    }

    private string BuildInRunExpandedDetailText(CustomRunRuleSet displayRules, RuleActivationSummary sum, bool isTourneyRun, int runDay, int runVictories)
    {
        var sb = new System.Text.StringBuilder(512);
        displayRules ??= new CustomRunRuleSet();
        displayRules.EnsureCollections();

        string modeZh = GetModeDisplayZh(displayRules.SpecialModeId, displayRules.PresetId);
        string presetZh = GetPresetDisplayZh(displayRules.PresetId);
        string modeLine = string.Equals(modeZh, presetZh, StringComparison.Ordinal)
            ? modeZh
            : $"{modeZh} · {presetZh}";
        string sourceTag = _activeRunRules != null ? "本局已锁定" : "正在同步当局规则";
        sb.Append($"<color=#FDE68A>[{sourceTag}]</color> {modeLine}");
        if (!string.IsNullOrWhiteSpace(_activeRunSeedText))
            sb.Append($"  |  种子 {_activeRunSeedText}");
        if (!string.IsNullOrWhiteSpace(_activeRunPinnedLineupName))
            sb.Append($"  |  对手「{Truncate(_activeRunPinnedLineupName, 12)}」");

        // 无尽爬塔：实时展示层数、胜场、高层动态倍率与里程碑
        if (string.Equals(displayRules.SpecialModeId, "EndlessTower", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("\n<color=#FCD34D>");
            sb.Append(BuildEndlessProgressDetailZh(runDay, displayRules.EndlessMaxDay, runVictories));
            sb.Append("</color>");
        }
        // Boss 车轮战：实时展示当前波次、目标波次、首领倍率与超时终局风险
        else if (string.Equals(displayRules.SpecialModeId, "BossRush", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("\n<color=#FCD34D>");
            sb.Append(BuildBossRushProgressDetailZh(
                runDay,
                displayRules.BossRushTotalWaves,
                runVictories,
                displayRules.BossRushIncludeMilestonePvp,
                _activeRunBossRushWavesCleared));
            sb.Append("</color>");
        }

        // 海克斯强化：展示当前海克斯阶段与已选银/金/棱彩强化明细
        bool isHextechRun = string.Equals(displayRules.SpecialModeId, "HextechAugments", StringComparison.OrdinalIgnoreCase)
            || _activeRunHextechDetails.Count > 0
            || _activeRunHextechIds.Count > 0;
        if (isHextechRun)
        {
            int pickedCount = Math.Max(_activeRunHextechDetails.Count, _activeRunHextechIds.Count);
            sb.Append($"\n<color=#C4B5FD>海克斯强化（阶段 {_activeRunHextechStageIndex} · 已选 {pickedCount} 项）：</color>");
            if (_activeRunHextechDetails.Count > 0)
            {
                for (int i = 0; i < _activeRunHextechDetails.Count; i++)
                {
                    var hx = _activeRunHextechDetails[i];
                    if (hx == null) continue;
                    string tierColor = string.Equals(hx.Tier, "Prismatic", StringComparison.OrdinalIgnoreCase)
                        ? "#F0ABFC"
                        : (string.Equals(hx.Tier, "Gold", StringComparison.OrdinalIgnoreCase) ? "#FCD34D" : "#E5E7EB");
                    string tierTag = !string.IsNullOrWhiteSpace(hx.TierZh) ? hx.TierZh : hx.Tier;
                    string name = !string.IsNullOrWhiteSpace(hx.NameZh) ? hx.NameZh : hx.Id;
                    string desc = !string.IsNullOrWhiteSpace(hx.DescZh) ? $"：{Truncate(hx.DescZh, 36)}" : "";
                    sb.Append($"\n<color={tierColor}>- [{tierTag}] {name}</color><color=#D6D3CD>{desc}</color>");
                }
            }
            else if (_activeRunHextechIds.Count > 0)
            {
                sb.Append("\n<color=#E5E7EB>- ").Append(string.Join("、", _activeRunHextechIds)).Append("</color>");
            }
            else
            {
                sb.Append("\n<color=#D6D3CD>- 等待首个海克斯三选一奇遇触发</color>");
            }
        }

        // 官方活动初始与杂交搭档英雄明细
        var activeEvIds = _activeRunOpeningEventIds.Count > 0
            ? _activeRunOpeningEventIds
            : displayRules.StartingOfficialEventIds;
        if (activeEvIds != null && activeEvIds.Count > 0)
        {
            var evNames = new List<string>(activeEvIds.Count);
            for (int i = 0; i < activeEvIds.Count; i++)
            {
                string eid = activeEvIds[i];
                if (string.IsNullOrWhiteSpace(eid)) continue;
                var meta = FindOfficialStartingEventMetadata(eid, _catalog);
                evNames.Add(meta != null && !string.IsNullOrWhiteSpace(meta.NameZh) ? meta.NameZh : eid);
            }
            if (evNames.Count > 0)
            {
                sb.Append($"\n<color=#93C5FD>官方活动初始（{evNames.Count}）：</color><color=#E5E7EB>{string.Join("、", evNames)}</color>");
            }
        }
        if (_activeRunPartnerHeroes.Count > 0)
        {
            var pNames = new List<string>(_activeRunPartnerHeroes.Count);
            for (int i = 0; i < _activeRunPartnerHeroes.Count; i++)
            {
                pNames.Add(FormatHeroZh(_activeRunPartnerHeroes[i]));
            }
            sb.Append($"\n<color=#A7F3D0>杂交搭档英雄：</color><color=#E5E7EB>{string.Join("、", pNames)}</color>");
        }

        // 生效词条明细：逐条展示中文名、积分倍率与完整中文效果（血色黑市特别醒目标红提示扣血代价）
        if (displayRules.MutatorIds.Count > 0)
        {
            sb.Append($"\n<color=#86EFAC>本局生效词条（{displayRules.MutatorIds.Count}）：</color>");
            for (int i = 0; i < displayRules.MutatorIds.Count; i++)
            {
                string mutId = displayRules.MutatorIds[i];
                if (string.IsNullOrWhiteSpace(mutId)) continue;
                var meta = FindMutatorMetadata(mutId, _catalog);
                bool isBloodMarket = string.Equals(mutId, "blood_market", StringComparison.OrdinalIgnoreCase);
                string name = meta != null && !string.IsNullOrWhiteSpace(meta.NameZh) ? meta.NameZh : mutId;
                if (string.Equals(mutId, "all_enchanted", StringComparison.OrdinalIgnoreCase))
                {
                    int slotCap = Math.Clamp(displayRules.AllEnchantedMaxSlots <= 0 ? 2 : displayRules.AllEnchantedMaxSlots, 1, 5);
                    name = $"{name}·{slotCap}槽";
                }
                string delta = meta != null ? FormatMutatorScoreDelta(meta.ScoreMultiplierDelta) : "";
                string desc = meta?.DescZh ?? "";
                string nameColor = isBloodMarket ? "#FCA5A5" : "#FDE68A";
                string descColor = isBloodMarket ? "#FECACA" : "#D6D3CD";
                string head = string.IsNullOrEmpty(delta) ? name : $"{name}({delta})";
                if (!string.IsNullOrEmpty(desc))
                {
                    sb.Append($"\n<color={nameColor}>- {head}</color>：<color={descColor}>{desc}</color>");
                }
                else
                {
                    sb.Append($"\n<color={nameColor}>- {head}</color>");
                }
            }
        }

        // 消费并保留展示来自 active-run-tendency 的一次性开局降级/溢出提示 startToastZh
        if (!string.IsNullOrWhiteSpace(_activeRunStartNoticeZh))
        {
            sb.Append($"\n<color=#FBBF24>[开局提示] {_activeRunStartNoticeZh}</color>");
        }

        if (sum.IsCustomActive && !string.IsNullOrWhiteSpace(sum.SummaryText))
        {
            sb.Append($"\n<size=10.8><color=#A7F3D0>规则总览：{Truncate(sum.SummaryText, 44)}</color></size>");
        }
        else if (!sum.IsCustomActive)
        {
            sb.Append("\n当前为经典官方标准规则");
        }

        string footer = isTourneyRun
            ? "点击打开 F8 · 拖动吸边 / 右键贴边收纳"
            : "点击打开 F8（下局生效）· 拖动吸边 / 右键贴边收纳";
        sb.Append($"\n<size=10.5><color=#9CA3AF>{footer}</color></size>");
        return sb.ToString();
    }

    private void ApplyInRunBadgeVisuals(
        CustomRunRuleSet displayRules,
        RuleActivationSummary sum,
        bool isTourneyRun,
        bool inCombat,
        bool hasGlyphs,
        float safeW,
        float safeH,
        bool dockLeft,
        bool collapsed,
        float offsetY,
        int runDay,
        int runVictories,
        bool showRunShare)
    {
        if (_inRunBadgeGo == null || _inRunBadgeRt == null) return;
        _ = hasGlyphs;

        // 贴边收纳态始终允许点击展开规则卡（含战斗期间）；展开态战斗中仍屏蔽打开 F8 弹窗
        if (_inRunBadgeBg != null) _inRunBadgeBg.raycastTarget = true;
        if (_inRunBadgeBtn != null) _inRunBadgeBtn.interactable = collapsed || !inCombat;

        Color bg = sum.IsCustomActive ? ColRuleActiveBg : ColRuleVanillaBg;
        Color hoverBg = sum.IsCustomActive ? ColRuleActiveHoverBg : ColRuleVanillaHoverBg;
        Color border = sum.IsCustomActive ? ColRuleActiveBorder : ColRuleVanillaBorder;
        Color dot = sum.IsCustomActive ? ColRuleActiveDot : ColRuleVanillaDot;
        Color titleCol = sum.IsCustomActive ? ColRuleActiveTitle : ColRuleVanillaTitle;
        Color subCol = sum.IsCustomActive ? ColRuleActiveSub : ColRuleVanillaSub;

        if (_inRunBadgeBg != null) _inRunBadgeBg.color = Color.white;
        ApplyDockRoundedSprites(_inRunBadgeBg, _inRunBadgeBorder, dockLeft, useEdgeTab: collapsed);
        if (_inRunBadgeBtn != null) ApplyInRunPillButtonColors(_inRunBadgeBtn, bg, hoverBg);
        if (_inRunBadgeBorder != null) _inRunBadgeBorder.color = border;
        if (_inRunBadgeDot != null)
        {
            _inRunBadgeDot.gameObject.SetActive(true);
            _inRunBadgeDot.color = dot;
        }

        LayoutSideDockControls(_inRunSideBtn, _inRunToggleCollapseBtn, dockLeft, collapsed);

        string modePrefix = isTourneyRun ? "[赛]" : "";
        string specialMode = displayRules?.SpecialModeId ?? "Standard";
        string modeZh = GetModeDisplayZh(specialMode, displayRules?.PresetId);

        if (collapsed)
        {
            float clampedY = HudEdgeDockMath.ClampOffsetY(offsetY, safeH, HudEdgeDockMath.TuckedHeight);
            ApplySideDockAnchor(_inRunBadgeRt, dockLeft, clampedY, collapsed: true);
            _inRunBadgeRt.sizeDelta = new Vector2(HudEdgeDockMath.TuckedWidth, HudEdgeDockMath.TuckedHeight);

            if (_inRunBadgeDot != null)
            {
                var drt = _inRunBadgeDot.rectTransform;
                drt.anchorMin = new Vector2(0.5f, 1f);
                drt.anchorMax = new Vector2(0.5f, 1f);
                drt.pivot = new Vector2(0.5f, 0.5f);
                drt.anchoredPosition = new Vector2(0f, -13f);
                drt.sizeDelta = new Vector2(8f, 8f);
            }

            var trt = _inRunBadgeText.rectTransform;
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(2f, 6f);
            trt.offsetMax = new Vector2(-2f, -22f);
            _inRunBadgeText.alignment = TextAlignmentOptions.Center;
            _inRunBadgeText.textWrappingMode = TextWrappingModes.NoWrap;
            _inRunBadgeText.fontSize = 12.5f;
            _inRunBadgeText.lineSpacing = 4f;
            _inRunBadgeText.color = titleCol;
            string tabTag = sum.IsCustomActive ? "规则" : "菜单";
            _inRunBadgeText.text = $"F8\n{tabTag}\n{(dockLeft ? ">" : "<")}";

            if (_inRunBadgeSubText != null) _inRunBadgeSubText.gameObject.SetActive(false);
        }
        else
        {
            float maxCardW = Mathf.Clamp(safeW * 0.22f, 276f, 348f);

            if (_inRunBadgeDot != null)
            {
                var drt = _inRunBadgeDot.rectTransform;
                drt.anchorMin = new Vector2(0f, 1f);
                drt.anchorMax = new Vector2(0f, 1f);
                drt.pivot = new Vector2(0.5f, 0.5f);
                drt.anchoredPosition = new Vector2(14f, -16f);
                drt.sizeDelta = new Vector2(10f, 10f);
            }

            var trt = _inRunBadgeText.rectTransform;
            trt.anchorMin = new Vector2(0f, 1f);
            trt.anchorMax = new Vector2(1f, 1f);
            trt.pivot = new Vector2(0.5f, 1f);
            trt.anchoredPosition = Vector2.zero;
            trt.offsetMin = new Vector2(26f, -30f);
            trt.offsetMax = new Vector2(-90f, -4f);
            _inRunBadgeText.alignment = TextAlignmentOptions.MidlineLeft;
            _inRunBadgeText.textWrappingMode = TextWrappingModes.NoWrap;
            _inRunBadgeText.fontSize = 13f;
            _inRunBadgeText.color = titleCol;
            _inRunBadgeText.text = sum.IsCustomActive
                ? $"{modePrefix}{modeZh} (F8)"
                : $"{modePrefix}经典官方 (F8)";

            float cardH = sum.IsCustomActive ? 104f : 72f;
            if (_inRunBadgeSubText != null)
            {
                var srt = _inRunBadgeSubText.rectTransform;
                srt.anchorMin = Vector2.zero;
                srt.anchorMax = Vector2.one;
                srt.offsetMin = new Vector2(12f, 8f);
                srt.offsetMax = new Vector2(-10f, -30f);
                _inRunBadgeSubText.color = subCol;
                _inRunBadgeSubText.fontSize = 11.5f;
                _inRunBadgeSubText.textWrappingMode = TextWrappingModes.Normal;
                _inRunBadgeSubText.overflowMode = TextOverflowModes.Ellipsis;
                string detailText = BuildInRunExpandedDetailText(displayRules, sum, isTourneyRun, runDay, runVictories);
                _inRunBadgeSubText.text = detailText;
                _inRunBadgeSubText.gameObject.SetActive(true);

                try
                {
                    Vector2 pref = _inRunBadgeSubText.GetPreferredValues(detailText, maxCardW - 22f, 0f);
                    if (pref.y > 10f)
                    {
                        cardH = Mathf.Clamp(pref.y + 42f, 76f, 380f);
                    }
                }
                catch { }
            }

            float extraBottom = showRunShare ? HudEdgeDockMath.ShareButtonReserveHeight : 0f;
            float clampedY = HudEdgeDockMath.ClampOffsetY(offsetY, safeH, cardH, extraBottom);
            ApplySideDockAnchor(_inRunBadgeRt, dockLeft, clampedY, collapsed: false);
            _inRunBadgeRt.sizeDelta = new Vector2(maxCardW, cardH);
        }
    }

    private void ApplyDualStatePillVisuals(
        RuleActivationSummary sum,
        bool isTourney,
        bool hasGlyphs,
        float safeW,
        float safeH,
        bool dockLeft,
        bool collapsed,
        float offsetY,
        bool showMenuShare)
    {
        if (_menuRulePillBtn == null) return;
        _ = hasGlyphs;

        var pillRt = (RectTransform)_menuRulePillBtn.Root.transform;
        ApplyDockRoundedSprites(_menuRulePillBtn.Background, _menuRulePillBtn.Border, dockLeft, useEdgeTab: collapsed);
        LayoutSideDockControls(_menuSideBtn, _menuToggleCollapseBtn, dockLeft, collapsed);

        Color bg = sum.IsCustomActive ? ColRuleActiveBg : ColRuleVanillaBg;
        Color hoverBg = sum.IsCustomActive ? ColRuleActiveHoverBg : ColRuleVanillaHoverBg;
        Color border = sum.IsCustomActive ? ColRuleActiveBorder : ColRuleVanillaBorder;
        Color dot = sum.IsCustomActive ? ColRuleActiveDot : ColRuleVanillaDot;
        Color titleCol = sum.IsCustomActive ? ColRuleActiveTitle : ColRuleVanillaTitle;
        Color subCol = sum.IsCustomActive ? ColRuleActiveSub : ColRuleVanillaSub;

        NativeUguiFactory.ApplyButtonColors(_menuRulePillBtn.Button, bg, hoverBg);
        _menuRulePillBtn.Border.color = border;
        _pillStatusDot.gameObject.SetActive(true);
        _pillStatusDot.color = dot;
        _menuRulePillBtn.Label.color = titleCol;

        string modePrefix = isTourney ? "[赛]" : "";
        if (collapsed)
        {
            float clampedY = HudEdgeDockMath.ClampOffsetY(offsetY, safeH, HudEdgeDockMath.TuckedHeight);
            ApplySideDockAnchor(pillRt, dockLeft, clampedY, collapsed: true);
            pillRt.sizeDelta = new Vector2(HudEdgeDockMath.TuckedWidth, HudEdgeDockMath.TuckedHeight);

            var drt = _pillStatusDot.rectTransform;
            drt.anchorMin = new Vector2(0.5f, 1f);
            drt.anchorMax = new Vector2(0.5f, 1f);
            drt.pivot = new Vector2(0.5f, 0.5f);
            drt.anchoredPosition = new Vector2(0f, -13f);
            drt.sizeDelta = new Vector2(8f, 8f);

            var pTitleRt = _menuRulePillBtn.Label.rectTransform;
            pTitleRt.anchorMin = Vector2.zero;
            pTitleRt.anchorMax = Vector2.one;
            pTitleRt.offsetMin = new Vector2(2f, 6f);
            pTitleRt.offsetMax = new Vector2(-2f, -22f);
            _menuRulePillBtn.Label.alignment = TextAlignmentOptions.Center;
            _menuRulePillBtn.Label.textWrappingMode = TextWrappingModes.NoWrap;
            _menuRulePillBtn.Label.fontSize = 12.5f;
            _menuRulePillBtn.Label.lineSpacing = 4f;
            string tabTag = sum.IsCustomActive ? "规则" : "菜单";
            _menuRulePillBtn.Label.text = $"F8\n{tabTag}\n{(dockLeft ? ">" : "<")}";

            _pillSubText.gameObject.SetActive(false);
        }
        else
        {
            float targetW = Mathf.Clamp(safeW * 0.16f, 244f, 272f);
            const float cardH = 88f;
            float extraBottom = showMenuShare ? HudEdgeDockMath.ShareButtonReserveHeight : 0f;
            float clampedY = HudEdgeDockMath.ClampOffsetY(offsetY, safeH, cardH, extraBottom);
            ApplySideDockAnchor(pillRt, dockLeft, clampedY, collapsed: false);
            pillRt.sizeDelta = new Vector2(targetW, cardH);

            var drt = _pillStatusDot.rectTransform;
            drt.anchorMin = new Vector2(0f, 1f);
            drt.anchorMax = new Vector2(0f, 1f);
            drt.pivot = new Vector2(0.5f, 0.5f);
            drt.anchoredPosition = new Vector2(14f, -16f);
            drt.sizeDelta = new Vector2(10f, 10f);

            var pTitleRt = _menuRulePillBtn.Label.rectTransform;
            pTitleRt.anchorMin = new Vector2(0f, 1f);
            pTitleRt.anchorMax = new Vector2(1f, 1f);
            pTitleRt.pivot = new Vector2(0.5f, 1f);
            pTitleRt.anchoredPosition = Vector2.zero;
            pTitleRt.offsetMin = new Vector2(26f, -30f);
            pTitleRt.offsetMax = new Vector2(-90f, -4f);
            _menuRulePillBtn.Label.alignment = TextAlignmentOptions.MidlineLeft;
            _menuRulePillBtn.Label.textWrappingMode = TextWrappingModes.NoWrap;
            _menuRulePillBtn.Label.fontSize = 13.5f;
            _menuRulePillBtn.Label.text = sum.IsCustomActive
                ? $"{modePrefix}自定义规则 (F8)"
                : $"{modePrefix}官方标准 (F8)";

            var pSubRt = _pillSubText.rectTransform;
            pSubRt.anchorMin = Vector2.zero;
            pSubRt.anchorMax = Vector2.one;
            pSubRt.offsetMin = new Vector2(12f, 6f);
            pSubRt.offsetMax = new Vector2(-10f, -32f);
            _pillSubText.color = subCol;
            _pillSubText.text = sum.IsCustomActive
                ? $"已启 {sum.ActiveCount} 项 · {Truncate(sum.SummaryText, 28)}\n点击打开 F8 · 拖动吸边 / 右键贴边"
                : "当前官方标准规则\n点击打开 F8 · 拖动吸边 / 右键贴边";
            _pillSubText.gameObject.SetActive(true);
        }
    }

    private void RefreshModalContentsIfOpen()
    {
        if (!_isOpen || _modalPanelRoot == null || !_modalPanelRoot.activeSelf) return;

        _ui.RefreshNativeAssetsIfNeeded(forceRescan: false);

        string userLabel = string.IsNullOrEmpty(NameAuth.CurrentUsername) ? "未登录" : NameAuth.CurrentUsername;
        _headerAccountText.text = $"{userLabel} | {FormatHeroZh(DetectCurrentHero())}";

        RefreshSummaryIndicators();
        RefreshTabButtonsVisual();
        RefreshModalDockToggleVisual();

        bool tabChanged = _lastModalTab != _activeTab;
        _lastModalTab = _activeTab;
        _normalTabContainer.SetActive(_activeTab == UiTab.Normal);
        _tournamentTabContainer.SetActive(_activeTab == UiTab.Tournament);
        UpdateExtendedTabsVisibility();

        bool layoutDirty = tabChanged;
        if (_activeTab == UiTab.Normal)
        {
            layoutDirty |= RefreshNormalActiveRunBanner();
            layoutDirty |= RefreshArchetypeGrid(_normalArchetypeGrid, _normalRules);
            layoutDirty |= SyncEditorWidgets(_normalWidgets, _normalRules, _normalBuf);
            layoutDirty |= SpRefreshUi();
        }
        else if (_activeTab == UiTab.Tournament)
        {
            RefreshTournamentTabUi();
            layoutDirty = true;
        }
        else
        {
            layoutDirty = true;
        }

        RefreshNormalSaveButtonsVisual();
        RefreshStatusBarUi();
        if (layoutDirty && _mainScroll?.Content != null)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
        }
    }

    private bool RefreshNormalActiveRunBanner()
    {
        if (_normalActiveRunBannerGo == null) return false;
        string scene = GameInspector.GetActiveSceneName();
        bool inRun = !GameInspector.IsMainMenuSceneName(scene)
            && GameInspector.IsActiveInRunState(scene, GameInspector.GetAppStateName());
        bool shouldShow = inRun && _activeRunRules != null;
        bool visibilityChanged = _normalActiveRunBannerGo.activeSelf != shouldShow;
        if (visibilityChanged)
        {
            _normalActiveRunBannerGo.SetActive(shouldShow);
        }
        if (!shouldShow) return visibilityChanged;

        ReadCurrentRunProgress(out int runDay, out int runVictories);
        bool isTourneyRun = IsActiveRunTournamentMode();
        var displayRules = ResolveInRunDisplayRules(isTourneyRun);
        var sum = SummarizeInRunDisplayRules(isTourneyRun);
        string modeZh = GetModeDisplayZh(displayRules.SpecialModeId, displayRules.PresetId);
        string presetZh = GetPresetDisplayZh(displayRules.PresetId);
        string modeLine = string.Equals(modeZh, presetZh, StringComparison.Ordinal) ? modeZh : $"{modeZh} · {presetZh}";

        if (_normalActiveRunBannerTitle != null)
        {
            _normalActiveRunBannerTitle.text = $"本局规则：{modeLine}（下方修改将在下局生效）";
        }
        if (_normalActiveRunBannerDetail != null)
        {
            _normalActiveRunBannerDetail.text = BuildInRunExpandedDetailText(displayRules, sum, isTourneyRun, runDay, runVictories);
        }
        return true;
    }

    private void MarkNormalRulesDirtyAndRefresh()
    {
        _normalDirty = true;
        _normalEditSeq++;
        RefreshNormalSaveButtonsVisual();
        RefreshSummaryIndicators();
    }

    private void RefreshNormalSaveButtonsVisual()
    {
        bool showBottom = _activeTab == UiTab.Normal;
        if (_btnSaveNormalBottom?.Root != null && _btnSaveNormalBottom.Root.activeSelf != showBottom)
        {
            _btnSaveNormalBottom.Root.SetActive(showBottom);
        }

        var dirtyBg = new Color(0.76f, 0.42f, 0.08f, 1f);
        var dirtyHover = new Color(0.88f, 0.50f, 0.12f, 1f);
        var dirtyBorder = new Color(1.0f, 0.78f, 0.28f, 1f);

        void ApplyBtn(NativeUguiFactory.ButtonHandle btn, bool isDirty, string cleanText, string dirtyText)
        {
            if (btn == null) return;
            btn.Button.interactable = !_isBusy;
            btn.Label.text = isDirty ? dirtyText : cleanText;
            NativeUguiFactory.ApplyButtonColors(
                btn.Button,
                isDirty ? dirtyBg : NativeUguiFactory.ColGoldBtn,
                isDirty ? dirtyHover : NativeUguiFactory.ColGoldBtnHover);
            if (btn.Border != null) btn.Border.color = isDirty ? dirtyBorder : NativeUguiFactory.ColGold;
        }

        ApplyBtn(_btnSaveNormal, _normalDirty, "保存配置（下局生效）", "[未存] 保存改动（下局生效）");
        ApplyBtn(_btnSaveNormalBottom, _normalDirty, "保存配置（下局生效）", "[未存] 保存改动（下局生效）");
        ApplyBtn(_btnSaveLobbyHeader, _lobbyDirty, "保存并广播规则到全房", "[未存] 保存并广播未存改动");
        ApplyBtn(_btnSaveLobbyBottom, _lobbyDirty, "保存并广播规则到全房", "[未存] 保存并广播未存改动");
    }

    private void RefreshSummaryIndicators()
    {
        if (_modalBuilt && _modalPanelRoot != null && _modalPanelRoot.activeSelf)
        {
            bool isTourney = _activeTab == UiTab.Tournament;
            var activeRules = isTourney ? _lobbyRules : _normalRules;
            var sum = SummarizeRules(activeRules, isTourney);

            if (sum.IsCustomActive)
            {
                _overviewLampBg.color = ColRuleActiveBg;
                _overviewLampBorder.color = ColRuleActiveBorder;
                _overviewLampDot.color = ColRuleActiveDot;
                _overviewLampTitle.color = ColRuleActiveTitle;
                _overviewLampTitle.text = isTourney
                    ? $"锦标赛自定义规则（已开启 {sum.ActiveCount} 项）"
                    : $"下局自定义规则（已开启 {sum.ActiveCount} 项 · 下局生效）";
                _overviewLampDetail.color = ColRuleActiveSub;
                _overviewLampDetail.text = sum.IsPowerModified
                    ? $"{sum.SummaryText} · 自定义规则局"
                    : $"{sum.SummaryText} · 仅调整概率";
            }
            else
            {
                _overviewLampBg.color = ColRuleVanillaBg;
                _overviewLampBorder.color = ColRuleVanillaBorder;
                _overviewLampDot.color = ColRuleVanillaDot;
                _overviewLampTitle.color = ColRuleVanillaTitle;
                _overviewLampTitle.text = "官方标准规则";
                _overviewLampDetail.color = ColRuleVanillaSub;
                _overviewLampDetail.text = "未开启自定义修改";
            }
        }
        RefreshHudOverlays(force: true);
    }

    private static void StyleTab(NativeUguiFactory.ButtonHandle btn, bool active)
    {
        if (btn == null) return;
        NativeUguiFactory.ApplyButtonColors(
            btn.Button,
            active ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
            active ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
        btn.Label.color = active ? Color.white : NativeUguiFactory.ColCream;
        if (btn.Border != null)
        {
            btn.Border.color = active ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim;
        }
    }

    private bool ShouldShowTournamentTab()
        => _currentLobby != null || IsActiveRunTournamentMode();

    private void RefreshTabButtonsVisual()
    {
        bool showTourney = ShouldShowTournamentTab();
        if (_tabTournamentBtn?.Root != null && _tabTournamentBtn.Root.activeSelf != showTourney)
        {
            _tabTournamentBtn.Root.SetActive(showTourney);
        }
        if (!showTourney && _activeTab == UiTab.Tournament)
        {
            _activeTab = UiTab.Normal;
        }
        StyleTab(_tabNormalBtn, _activeTab == UiTab.Normal);
        StyleTab(_tabSandboxBtn, _activeTab == UiTab.Sandbox);
        StyleTab(_tabWorkshopBtn, _activeTab == UiTab.Workshop);
        StyleTab(_tabSocialBtn, _activeTab == UiTab.Social);
        StyleTab(_tabTournamentBtn, _activeTab == UiTab.Tournament);
    }

    private void RefreshTournamentTabUi()
    {
        RefreshArchetypeGrid(_tourneyPersonalArchetypeGrid, _normalRules);
        RefreshPresetSlotsUi();

        bool hasLobby = _currentLobby != null;
        _tourneyNoLobbyCard.SetActive(!hasLobby);
        _tourneyLobbyActiveCard.SetActive(hasLobby);
        if (!hasLobby) return;

        bool isHost = IsLocalPlayerLobbyHost(_currentLobby);
        int memberCount = _currentLobby.Members?.Count ?? 0;
        int botCount = _currentLobby.Members?.Count(m => m.IsAi) ?? 0;

        _tourneyLobbyHeaderText.text =
            $"房间「{_currentLobby.Name}」| 房间码：{_currentLobby.Code} | 身份：{(isHost ? "房主（可编辑）" : "成员（只读公示）")} | 人数：{memberCount}/{_currentLobby.PlayerCap}（含 {botCount} AI）";
        _btnSaveLobbyHeader.Root.SetActive(isHost);
        _btnSaveLobbyHeader.Button.interactable = !_isBusy;

        _tourneyHostBody.SetActive(isHost);
        _tourneyMemberBody.SetActive(!isHost);
        RefreshTournamentRoomModsUi();
        if (isHost && Core.ModContentSyncClient.Instance.GetCommunityModsSnapshot().Count == 0 && !_communityFetchInFlight)
        {
            RefreshCommunityModsAsync(force: false);
        }

        if (isHost)
        {
            bool cap10 = _lobbyRules.PlayerCap == 10;
            NativeUguiFactory.ApplyButtonColors(_btnCap8.Button,
                !cap10 ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                !cap10 ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
            _btnCap8.Label.color = !cap10 ? Color.white : NativeUguiFactory.ColCream;

            NativeUguiFactory.ApplyButtonColors(_btnCap10.Button,
                cap10 ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                cap10 ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
            _btnCap10.Label.color = cap10 ? Color.white : NativeUguiFactory.ColCream;

            _tourneyHostMembersText.text = FormatMembersStrip(_currentLobby);

            _togBotLock.Toggle.SetIsOnWithoutNotify(_lobbyRules.BotNonLethalPrestigeLock);
            _togMatch4.Toggle.SetIsOnWithoutNotify(_lobbyRules.HumanMatchEvery4Rounds);
            _togLastHuman.Toggle.SetIsOnWithoutNotify(_lobbyRules.LastHumanStandingMode);
            _togAllowTendency.Toggle.SetIsOnWithoutNotify(_lobbyRules.AllowTendencySelection);

            SyncEditorWidgets(_lobbyWidgets, _lobbyRules, _lobbyBuf);
            _btnSaveLobbyBottom.Button.interactable = !_isBusy;
        }
        else
        {
            var r = (_currentLobby.Rules ?? _lobbyRules).Clone();
            var sum = SummarizeRules(r, isTournament: true);
            string badge = sum.IsPowerModified ? "[娱乐局] 自定义娱乐对局（超模隔离）" : "[标准局] 标准合规对局";
            string members = FormatMembersStrip(_currentLobby);

            var sb = new System.Text.StringBuilder(512);
            sb.AppendLine($"赛制规模：{(r.PlayerCap == 10 ? "10人缓冲赛制" : "8人标准赛制")}（上限 {r.PlayerCap} 人）   |   {badge}");
            if (!string.IsNullOrEmpty(members)) sb.AppendLine(members);
            sb.AppendLine();
            sb.AppendLine($"- 机器人锁1声望不致死：{(r.BotNonLethalPrestigeLock ? "[开启]" : "[关闭]")}");
            sb.AppendLine($"- 全随机+4轮内必遇真人：{(r.HumanMatchEvery4Rounds ? "[开启]" : "[关闭]")}");
            sb.AppendLine($"- 真人决战到底吃鸡：{(r.LastHumanStandingMode ? "[开启]" : "[关闭]")}");
            sb.AppendLine($"- 野怪掉落全池任选1件：{(r.MonsterLootChooseOne ? "[默认开启]" : "[关闭(原版单掉)]")}");
            sb.AppendLine($"- 夺舍镜像：{(r.MirrorLootEnabled ? "[开启]" : "[关闭]")}");
            sb.AppendLine($"- 允许选手自选0-3流派：{(r.AllowTendencySelection ? "[开启]" : "[关闭]")}");
            sb.AppendLine($"- 开局数值：金币 {r.StartingGold} / 收入 {r.StartingIncome} / 经验 {r.StartingExperience} / 声望 {r.StartingPrestige} / 生命 {r.StartingHealth}");

            if (r.StartingItems.Count > 0)
            {
                sb.AppendLine("- 开局固定物品：" + string.Join("、", r.StartingItems.Select(x =>
                {
                    string ench = string.IsNullOrEmpty(x.Enchantment) ? "" : $"·{FindEnchantLabel(x.Enchantment)}";
                    return $"{ResolveItemName(x.TemplateId)}（{TranslateTierZh(x.Tier)}{ench}）";
                })));
            }
            if (r.StartingSkills.Count > 0)
            {
                sb.AppendLine("- 开局固定技能：" + string.Join("、", r.StartingSkills.Select(x => $"{ResolveSkillName(x.TemplateId)}（{TranslateTierZh(x.Tier)}）")));
            }

            var multDiffs = r.EncounterCategoryMultipliers
                .Where(kv => Math.Abs(kv.Value - 1.0) > 0.01)
                .Select(kv => $"{ResolveEncounterCategoryNameZh(kv.Key)}={kv.Value:F1}x")
                .ToList();
            if (multDiffs.Count > 0)
            {
                sb.AppendLine("- 事件倍率调整：" + string.Join("，", multDiffs));
            }
            var modStatuses = new List<(string ModId, string Status)>();
            if (_currentLobby.RequiredMods != null && _currentLobby.RequiredMods.Count > 0)
            {
                foreach (var m in _currentLobby.RequiredMods)
                {
                    string display = string.IsNullOrWhiteSpace(m.Name) ? m.ModId : $"{m.Name}({m.ModId})";
                    modStatuses.Add((display, m.AvailableOnServer ? "服务端就绪" : "服务端缺失"));
                }
            }
            else if (r.SelectedModIds != null && r.SelectedModIds.Count > 0)
            {
                foreach (var id in r.SelectedModIds)
                    modStatuses.Add((id, "待同步"));
            }

            // 将锦标赛房间词条 ID 映射为中文名与完整效果描述，彻底消除英文 ID 裸显
            var mutatorDisplayList = (r.MutatorIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => FormatMutatorDisplayWithDescZh(id, _catalog))
                .ToList();

            sb.AppendLine();
            sb.AppendLine(LobbyMemberRulesSummaryFormatter.FormatSummary(
                GetModeDisplayZh(r.SpecialModeId, r.PresetId),
                GetPresetDisplayZh(r.PresetId),
                mutatorDisplayList,
                r.BannedEncounterIds,
                modStatuses,
                r.EnemyStatMultiplier,
                r.ShopPriceMultiplier));
            if (Math.Abs(r.ShopHighTierBonusPct) > 0.01 || r.MonsterLootBonusChoices != 0 || r.MonsterLootTierBonus != 0)
            {
                sb.AppendLine($"- 商店高阶率加成：{r.ShopHighTierBonusPct:+0.#;-0.#;0}% | 野怪额外选项：+{r.MonsterLootBonusChoices} | 野怪品阶加成：+{r.MonsterLootTierBonus}");
            }
            _tourneyMemberSummaryText.text = sb.ToString();
        }
    }

    private void RefreshPresetSlotsUi()
    {
        var store = TournamentPresetStore.LoadSnapshot();
        if (_presetMemoryStatusText != null)
        {
            if (store.LastTournamentRules != null)
            {
                var memSum = SummarizeRules(store.LastTournamentRules, isTournament: true);
                _presetMemoryStatusText.text =
                    $"自动记忆状态：已保存上次房主规则（{(memSum.IsCustomActive ? memSum.SummaryText : "官方默认")}） · 配置文件：{TournamentPresetStore.FilePath}";
                _presetMemoryStatusText.color = NativeUguiFactory.ColEmeraldText;
            }
            else
            {
                _presetMemoryStatusText.text =
                    $"自动记忆状态：尚无历史记忆（首次保存锦标赛规则后自动写入 {TournamentPresetStore.FilePath}）";
                _presetMemoryStatusText.color = NativeUguiFactory.ColMuted;
            }
        }

        for (int i = 0; i < TournamentPresetStore.SlotCount && i < store.Presets.Count; i++)
        {
            var slot = store.Presets[i];
            var w = _presetSlots[i];
            if (w == null) continue;

            if (!w.NameInput.isFocused)
            {
                w.NameInput.SetTextWithoutNotify(slot.Name ?? $"预设方案 {i + 1}");
            }

            bool hasData = slot.Rules != null;
            if (hasData)
            {
                var sum = SummarizeRules(slot.Rules, isTournament: true);
                w.SummaryText.text = sum.IsCustomActive ? $"[自定义] {sum.SummaryText}" : "[默认] 官方默认配置";
                w.SummaryText.color = sum.IsCustomActive ? NativeUguiFactory.ColCustomPillText : NativeUguiFactory.ColDefaultPillText;
            }
            else
            {
                w.SummaryText.text = "（空槽位 — 可点击「存入当前」保存当前锦标赛规则）";
                w.SummaryText.color = NativeUguiFactory.ColMuted;
            }

            w.LoadBtn.Button.interactable = hasData && !_isBusy;
            w.ClearBtn.Button.interactable = hasData && !_isBusy;
            w.SaveBtn.Button.interactable = !_isBusy;
        }
    }

    private bool RefreshArchetypeGrid(ArchetypeGridWidgets w, CustomRunRuleSet rules)
    {
        if (w == null || rules == null) return false;

        string hero = DetectCurrentHero();
        bool isOpeningWindow = w != _preRunArchetypeGrid && IsOpeningEditableInRun();
        bool lockedInRun = w != _preRunArchetypeGrid && IsPersonalTendencyLockedInActiveRun();
        bool tourneyDisallowed = w.IsPersonalSharedCard && _currentLobby?.Rules != null && !_currentLobby.Rules.AllowTendencySelection;
        bool editable = !lockedInRun && !tourneyDisallowed;
        ulong effectiveMask = lockedInRun
            ? (_activeRunAllowTendency ? _activeRunLockedMask : 0UL)
            : rules.SelectedArchetypeMask;
        int selectedCount = CountBits(effectiveMask);

        string prefix = w.IsPersonalSharedCard ? "我的流派倾向" : "流派倾向多选";
        string lockTag = lockedInRun
            ? " [已锁定 · 途中不可改]"
            : (tourneyDisallowed ? " [房主已禁自选]" : (isOpeningWindow ? " [开场待锁定]" : ""));
        w.HeaderText.text = $"{prefix}{lockTag}（0-3 项，已选 {selectedCount}/3 · {FormatHeroZh(hero)}）";

        if (w.LockNowBtn != null)
        {
            w.LockNowBtn.Root.SetActive(isOpeningWindow && _activeRunAllowTendency);
            w.LockNowBtn.Button.interactable = !_isBusy;
        }
        if (w.ClearBtn != null)
        {
            w.ClearBtn.Button.interactable = editable && !_isBusy;
        }
        if (w.PromptBeforeRunToggle != null)
        {
            w.PromptBeforeRunToggle.Toggle.SetIsOnWithoutNotify(rules.PromptTendencyBeforeRun);
        }

        string fp = _catalog.Archetypes == null
            ? "empty"
            : $"{_catalog.Archetypes.Count}:{string.Join(",", _catalog.Archetypes.Select(a => a.Key))}";

        bool rebuilt = false;
        if (!string.Equals(w.BuiltFingerprint, fp, StringComparison.Ordinal))
        {
            rebuilt = true;
            w.BuiltFingerprint = fp;
            ClearChildren(w.GridContainer);
            w.Buttons.Clear();

            if (_catalog.Archetypes != null)
            {
                foreach (var arch in _catalog.Archetypes)
                {
                    var captured = arch;
                    var btn = _ui.CreateButton(
                        "Arch_" + arch.Key,
                        w.GridContainer,
                        arch.NameZh,
                        13f,
                        NativeUguiFactory.ColSubCardBg,
                        NativeUguiFactory.ColBtnHover,
                        NativeUguiFactory.ColCream,
                        () => OnArchetypeChipClicked(captured, w.GetRules(), w),
                        borderColor: NativeUguiFactory.ColGoldDim,
                        align: TextAlignmentOptions.MidlineLeft,
                        padH: 10,
                        padV: 4);
                    w.Buttons.Add((arch, btn));
                }
            }
        }

        foreach (var (arch, btn) in w.Buttons)
        {
            int count = arch.GetHeroCount(hero);
            ulong bitMask = (arch.Bit >= 0 && arch.Bit < 64) ? (1UL << arch.Bit) : 0UL;
            bool isSelected = bitMask != 0UL && (effectiveMask & bitMask) != 0UL;
            bool zeroCards = count <= 0;

            btn.Button.interactable = editable && (!zeroCards || isSelected) && bitMask != 0UL;
            string mark = isSelected ? "[已选] " : "";
            string cardTag = zeroCards ? "(0张 置灰)" : $"({count}张可用)";
            btn.Label.text = $"{mark}{arch.NameZh} {cardTag}\n<size=11><color=#ADA498>{Truncate(arch.DescZh, 22)}</color></size>";

            if ((zeroCards && !isSelected) || (!editable && !isSelected))
            {
                NativeUguiFactory.ApplyButtonColors(btn.Button, NativeUguiFactory.ColBtnDisabled, NativeUguiFactory.ColBtnDisabled);
                btn.Label.color = new Color(0.50f, 0.50f, 0.54f, 1f);
                if (btn.Border != null) btn.Border.color = new Color(0.25f, 0.25f, 0.28f, 0.6f);
            }
            else if (isSelected)
            {
                NativeUguiFactory.ApplyButtonColors(btn.Button, NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover);
                btn.Label.color = Color.white;
                if (btn.Border != null) btn.Border.color = NativeUguiFactory.ColGold;
            }
            else
            {
                NativeUguiFactory.ApplyButtonColors(btn.Button, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColBtnHover);
                btn.Label.color = NativeUguiFactory.ColCream;
                if (btn.Border != null) btn.Border.color = new Color(0.45f, 0.39f, 0.25f, 0.7f);
            }
        }
        return rebuilt;
    }

    private bool SyncEditorWidgets(RuleEditorWidgets w, CustomRunRuleSet rules, RuleEditorBuffer buf)
    {
        if (w == null || rules == null) return false;
        rules.EnsureCollections();

        w.MonsterLootToggle.Toggle.SetIsOnWithoutNotify(rules.MonsterLootChooseOne);
        w.MirrorLootToggle?.Toggle?.SetIsOnWithoutNotify(rules.MirrorLootEnabled);
        w.PromptTendencyLayer2Toggle?.Toggle?.SetIsOnWithoutNotify(rules.PromptTendencyBeforeRun);
        SyncStatsInputs(w, rules, buf);

        w.ItemHeroOnlyToggle.Toggle.SetIsOnWithoutNotify(buf.ItemHeroFilterOnly);
        w.SkillHeroOnlyToggle.Toggle.SetIsOnWithoutNotify(buf.SkillHeroFilterOnly);
        if (!w.ItemSearchInput.isFocused) w.ItemSearchInput.SetTextWithoutNotify(buf.ItemSearch ?? "");
        if (!w.SkillSearchInput.isFocused) w.SkillSearchInput.SetTextWithoutNotify(buf.SkillSearch ?? "");
        w.ItemEnchantLabel.text = GetEnchantDisplayZh(buf.ItemEnchantIdx);

        for (int t = 0; t < Tiers.Length; t++)
        {
            string tierZh = TranslateTierZh(Tiers[t]);
            if (w.ItemTierButtons[t]?.Label != null && !string.Equals(w.ItemTierButtons[t].Label.text, tierZh, StringComparison.Ordinal))
                w.ItemTierButtons[t].Label.text = tierZh;
            if (w.SkillTierButtons[t]?.Label != null && !string.Equals(w.SkillTierButtons[t].Label.text, tierZh, StringComparison.Ordinal))
                w.SkillTierButtons[t].Label.text = tierZh;
        }

        RefreshTierButtons(w.ItemTierButtons, buf.ItemTierIdx);
        RefreshTierButtons(w.SkillTierButtons, buf.SkillTierIdx);

        Action onAnyEdited = () =>
        {
            if (w.IsTournament) _lobbyDirty = true;
            else
            {
                _normalDirty = true;
                _normalEditSeq++;
            }
            RefreshNormalSaveButtonsVisual();
            RefreshSummaryIndicators();
        };

        bool changed = false;
        changed |= RebuildCardMatches(w, isSkill: false, rules, buf, onAnyEdited);
        changed |= RebuildCardMatches(w, isSkill: true, rules, buf, onAnyEdited);
        changed |= RebuildSelectedCards(w, isSkill: false, rules, onAnyEdited);
        changed |= RebuildSelectedCards(w, isSkill: true, rules, onAnyEdited);

        string prevCatFp = w.BuiltCategoriesFingerprint;
        EnsureMultiplierRowsBuilt(w, w.GetRules, onAnyEdited);
        changed |= !string.Equals(prevCatFp, w.BuiltCategoriesFingerprint, StringComparison.Ordinal);
        SyncMultipliersUi(w, rules);
        changed |= SyncWave23AdvancedControlsUi(w, rules);
        return changed;
    }

    private static void ApplyModeScopedControlState(GameObject root, bool isActive, TextMeshProUGUI labelTxt = null, string activeLabel = null, string inactiveLabel = null)
    {
        if (root == null) return;
        var cg = root.GetComponent<CanvasGroup>() ?? root.AddComponent<CanvasGroup>();
        cg.alpha = isActive ? 1f : 0.42f;
        cg.interactable = isActive;
        if (labelTxt != null)
        {
            labelTxt.color = isActive ? NativeUguiFactory.ColGold : NativeUguiFactory.ColMuted;
            if (!string.IsNullOrEmpty(activeLabel) && !string.IsNullOrEmpty(inactiveLabel))
            {
                string want = isActive ? activeLabel : inactiveLabel;
                if (!string.Equals(labelTxt.text, want, StringComparison.Ordinal))
                    labelTxt.text = want;
            }
        }
    }

    private void RefreshDailyRecipeCountdownIfOpen()
    {
        if (!_isOpen || _activeTab != UiTab.Normal || _normalWidgets?.DailyRecipeCountdownText == null) return;
        if (_normalWidgets.DailyRecipeCardGo == null || !_normalWidgets.DailyRecipeCardGo.activeSelf) return;
        if (_catalog?.DailyChallengeInfo == null) return;
        long rem = GetDailyChallengeRemainingSeconds();
        _normalWidgets.DailyRecipeCountdownText.text = $"距重置：{FormatCountdownZh(rem)}";
    }

    private bool SyncDailyChallengeRecipeCard(RuleEditorWidgets w, CustomRunRuleSet rules)
    {
        if (w?.DailyRecipeCardGo == null) return false;
        var info = _catalog?.DailyChallengeInfo;
        bool isDailySelected = string.Equals(rules?.SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase);
        bool shouldShow = info != null && !w.IsTournament && isDailySelected;
        bool changed = w.DailyRecipeCardGo.activeSelf != shouldShow;
        if (changed) w.DailyRecipeCardGo.SetActive(shouldShow);
        if (!shouldShow) return changed;
        if (w.DailyRecipeCardBg != null)
        {
            w.DailyRecipeCardBg.color = isDailySelected ? NativeUguiFactory.ColAmberBg : NativeUguiFactory.ColSubCardBg;
        }
        if (w.DailyRecipeCardBorder != null)
        {
            w.DailyRecipeCardBorder.color = isDailySelected ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim;
        }
        if (w.DailyRecipeSwitchBtn?.Root != null)
        {
            w.DailyRecipeSwitchBtn.Root.SetActive(!isDailySelected);
        }

        string dateKey = string.IsNullOrWhiteSpace(info.DateKey) ? "今日" : info.DateKey.Trim();
        if (w.DailyRecipeHeaderText != null)
        {
            w.DailyRecipeHeaderText.text = isDailySelected
                ? $"每日同种子挑战 · 今日配方（{dateKey} · 当前已选中）"
                : $"每日同种子挑战 · 今日配方（{dateKey}）";
        }
        if (w.DailyRecipeCountdownText != null)
        {
            w.DailyRecipeCountdownText.text = $"距重置：{FormatCountdownZh(GetDailyChallengeRemainingSeconds())}";
        }
        if (w.DailyRecipeMetaText != null)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string heroZh = string.IsNullOrWhiteSpace(info.FeaturedHero) ? "任意英雄" : FormatHeroZh(info.FeaturedHero);
            w.DailyRecipeMetaText.text = $"种子码：{info.GetDisplaySeedText()}  |  推荐英雄：{heroZh}  |  今日积分倍率：{info.ScoreMultiplier.ToString("0.##", inv)}x（全服同种子，下局开局自动刷新为今日配方）";
        }
        if (w.DailyRecipeMutatorsText != null)
        {
            var sb = new System.Text.StringBuilder(256);
            if (info.MutatorDetails != null && info.MutatorDetails.Count > 0)
            {
                sb.Append("今日词条组合：");
                for (int i = 0; i < info.MutatorDetails.Count; i++)
                {
                    var d = info.MutatorDetails[i];
                    if (d == null) continue;
                    var fallbackMeta = FindMutatorMetadata(d.Id, _catalog);
                    string name = !string.IsNullOrWhiteSpace(d.NameZh) ? d.NameZh : (fallbackMeta?.NameZh ?? d.Id);
                    string desc = !string.IsNullOrWhiteSpace(d.DescZh) ? d.DescZh : (fallbackMeta?.DescZh ?? "");
                    bool isPos = d.IsPositive ?? fallbackMeta?.IsPositive ?? (d.ScoreMultiplierDelta <= 0);
                    string tag = isPos ? "<color=#6EE7B7>[正面]</color>" : "<color=#FCA5A5>[负面]</color>";
                    string delta = FormatMutatorScoreDelta(d.ScoreMultiplierDelta);
                    sb.Append($"\n- <color=#FDE68A>{name}</color> {tag} <color=#FCD34D>[{delta}]</color>");
                    if (!string.IsNullOrEmpty(desc)) sb.Append($"：{desc}");
                }
            }
            else if (info.MutatorIds != null && info.MutatorIds.Count > 0)
            {
                sb.Append("今日词条组合：");
                for (int i = 0; i < info.MutatorIds.Count; i++)
                {
                    sb.Append("\n- ").Append(FormatMutatorDisplayWithDescZh(info.MutatorIds[i], _catalog));
                }
            }
            else
            {
                sb.Append("今日无附加突变词条。");
            }
            w.DailyRecipeMutatorsText.text = sb.ToString();
        }
        return changed;
    }

    private bool SyncWave23AdvancedControlsUi(RuleEditorWidgets w, CustomRunRuleSet rules)
    {
        if (w == null || rules == null) return false;
        rules.EnsureCollections();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool layoutChanged = false;

        string curMode = string.IsNullOrWhiteSpace(rules.SpecialModeId) ? "Standard" : rules.SpecialModeId.Trim();
        string curPreset = string.IsNullOrWhiteSpace(rules.PresetId) ? "PureOfficial" : rules.PresetId.Trim();
        string normalizedCurMode = CustomRunRuleSet.NormalizeUiPrimaryModeId(curMode);
        bool allowsEndless = CustomRunRuleSet.ModeAllowsEndless(normalizedCurMode);
        bool allowsResourcePresets = CustomRunRuleSet.ModeAllowsResourcePresets(normalizedCurMode);
        bool allowsFlavorAdjust = CustomRunRuleSet.ModeAllowsFlavorAdjustments(normalizedCurMode);

        if (w.ActiveModePresetLabel != null)
        {
            string combined = FormatCombinedModeSummaryZh(rules);
            string suffix = w.IsTournament ? "" : "（保存或关窗后下局生效）";
            w.ActiveModePresetLabel.text = $"{combined}{suffix}";
        }
        if (w.CoreModeBadgeLabel != null)
        {
            w.CoreModeBadgeLabel.text = $"当前：{GetModeDisplayZh(normalizedCurMode, curPreset)}";
        }
        if (w.FlavorSectionBadgeLabel != null)
        {
            if (!allowsFlavorAdjust)
            {
                w.FlavorSectionBadgeLabel.text = "每日同种子锁定公式";
            }
            else if (!allowsResourcePresets)
            {
                w.FlavorSectionBadgeLabel.text = rules.MutatorIds.Count > 0
                    ? $"沙盒资源 · {rules.MutatorIds.Count} 条词条"
                    : "沙盒自带 999 金";
            }
            else
            {
                string presetZh = GetPresetDisplayZh(curPreset);
                w.FlavorSectionBadgeLabel.text = rules.MutatorIds.Count > 0
                    ? $"{presetZh} · {rules.MutatorIds.Count} 条词条"
                    : presetZh;
            }
        }
        if (w.TogEndlessMode != null)
        {
            w.TogEndlessMode.interactable = allowsEndless;
            w.TogEndlessMode.SetIsOnWithoutNotify(allowsEndless && rules.IsEndlessEnabled);
            if (w.EndlessModeHintLabel != null)
            {
                w.EndlessModeHintLabel.text = !allowsEndless
                    ? "当前玩法不支持无尽"
                    : (rules.IsEndlessEnabled ? "已开启 · 独立无尽榜" : "未开启 · 常规 10 胜");
            }
        }
        if (w.EndlessMaxDayInlineWrap != null)
        {
            bool showInlineMaxDay = allowsEndless && rules.IsEndlessEnabled;
            if (w.EndlessMaxDayInlineWrap.activeSelf != showInlineMaxDay)
            {
                w.EndlessMaxDayInlineWrap.SetActive(showInlineMaxDay);
                layoutChanged = true;
            }
        }

        // 1. 同步区块 1 全部 10 个核心玩法平铺卡片（清晰选中金底白字 + [已选]，锦标赛冲突模式自动禁用）
        for (int i = 0; i < w.QuickModeButtons.Count; i++)
        {
            var qb = w.QuickModeButtons[i];
            if (qb.Btn?.Button == null) continue;
            bool tourneyBlocked = w.IsTournament && IsTournamentIncompatibleMode(qb.ModeId);
            bool selected = !tourneyBlocked && string.Equals(normalizedCurMode, qb.ModeId, StringComparison.OrdinalIgnoreCase);

            qb.Btn.Button.interactable = !tourneyBlocked;
            if (tourneyBlocked)
            {
                NativeUguiFactory.ApplyButtonColors(qb.Btn.Button, NativeUguiFactory.ColBtnDisabled, NativeUguiFactory.ColBtnDisabled);
                qb.Btn.Label.color = new Color(0.55f, 0.55f, 0.58f, 1f);
                qb.Btn.Label.text = $"<b>{qb.LabelZh}</b> <size=10.5>(赛禁)</size>\n<size=10.5><color=#7A7880>{qb.ShortDescZh}</color></size>";
                if (qb.Btn.Border != null) qb.Btn.Border.color = new Color(0.28f, 0.28f, 0.32f, 0.65f);
            }
            else if (selected)
            {
                NativeUguiFactory.ApplyButtonColors(qb.Btn.Button, NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover);
                qb.Btn.Label.color = Color.white;
                qb.Btn.Label.text = $"<b>[已选] {qb.LabelZh}</b>\n<size=10.8><color=#FFF4D2>{qb.ShortDescZh}</color></size>";
                if (qb.Btn.Border != null) qb.Btn.Border.color = NativeUguiFactory.ColGold;
            }
            else
            {
                NativeUguiFactory.ApplyButtonColors(qb.Btn.Button, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColBtnHover);
                qb.Btn.Label.color = NativeUguiFactory.ColCream;
                qb.Btn.Label.text = $"<b>{qb.LabelZh}</b>\n<size=10.8><color=#BFB8AB>{qb.ShortDescZh}</color></size>";
                if (qb.Btn.Border != null) qb.Btn.Border.color = NativeUguiFactory.ColGoldDim;
            }
        }

        // 同步区块 3 提示条与 3 档快捷资源节奏卡（高亮不再绑定 Standard，适用于全部 8 个常规/特色核心玩法！）
        if (w.FlavorLockedBannerGo != null && w.FlavorLockedBannerText != null)
        {
            bool showBanner = !allowsResourcePresets;
            if (w.FlavorLockedBannerGo.activeSelf != showBanner)
            {
                w.FlavorLockedBannerGo.SetActive(showBanner);
                layoutChanged = true;
            }
            if (showBanner)
            {
                w.FlavorLockedBannerText.text = !allowsFlavorAdjust
                    ? "当前选择了「每日同种子」，固定使用今日官方统一配方，暂不叠加下方节奏档位与自选词条。"
                    : "当前选择了「沙盒实验室」，自带 999 金与无限刷新；下方玩法词条仍可自由多选叠加。";
            }
        }
        if (w.PresetCustomHintLabel != null)
        {
            w.PresetCustomHintLabel.text = allowsResourcePresets && string.Equals(curPreset, "Custom", StringComparison.OrdinalIgnoreCase)
                ? "当前为自定义微调数值（点下方档位可一键套用）"
                : string.Empty;
        }
        for (int pi = 0; pi < w.PresetButtons.Count; pi++)
        {
            var pb = w.PresetButtons[pi];
            if (pb.Btn?.Button == null) continue;
            bool activePreset = allowsResourcePresets
                && string.Equals(curPreset, pb.PresetId, StringComparison.OrdinalIgnoreCase);

            pb.Btn.Button.interactable = allowsResourcePresets;
            if (!allowsResourcePresets)
            {
                NativeUguiFactory.ApplyButtonColors(pb.Btn.Button, NativeUguiFactory.ColBtnDisabled, NativeUguiFactory.ColBtnDisabled);
                pb.Btn.Label.color = new Color(0.55f, 0.55f, 0.58f, 1f);
                pb.Btn.Label.text = $"<b>{pb.LabelZh}</b>\n<size=10.8><color=#7A7880>{pb.ShortDescZh}</color></size>";
                if (pb.Btn.Border != null) pb.Btn.Border.color = new Color(0.28f, 0.28f, 0.32f, 0.65f);
            }
            else if (activePreset)
            {
                NativeUguiFactory.ApplyButtonColors(pb.Btn.Button, NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover);
                pb.Btn.Label.color = Color.white;
                pb.Btn.Label.text = $"<b>[已选] {pb.LabelZh}</b>\n<size=10.8><color=#FFF4D2>{pb.ShortDescZh}</color></size>";
                if (pb.Btn.Border != null) pb.Btn.Border.color = NativeUguiFactory.ColGold;
            }
            else
            {
                NativeUguiFactory.ApplyButtonColors(pb.Btn.Button, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColBtnHover);
                pb.Btn.Label.color = NativeUguiFactory.ColCream;
                pb.Btn.Label.text = $"<b>{pb.LabelZh}</b>\n<size=10.8><color=#BFB8AB>{pb.ShortDescZh}</color></size>";
                if (pb.Btn.Border != null) pb.Btn.Border.color = NativeUguiFactory.ColGoldDim;
            }
        }
        UpdateFoldButtonLabels(w, rules);

        // 2. 同步每日同种子挑战今日配方展示卡
        layoutChanged |= SyncDailyChallengeRecipeCard(w, rules);

        // 3. 同步数值输入与模式专属参数归属置灰状态
        if (w.ShopHighTierInput != null && !w.ShopHighTierInput.isFocused)
            w.ShopHighTierInput.SetTextWithoutNotify(rules.ShopHighTierBonusPct.ToString("0.#", inv));
        if (w.ShopPriceMultInput != null && !w.ShopPriceMultInput.isFocused)
            w.ShopPriceMultInput.SetTextWithoutNotify(rules.ShopPriceMultiplier.ToString("0.##", inv));
        if (w.LootBonusChoicesInput != null && !w.LootBonusChoicesInput.isFocused)
            w.LootBonusChoicesInput.SetTextWithoutNotify(rules.MonsterLootBonusChoices.ToString(inv));
        if (w.LootTierBonusInput != null && !w.LootTierBonusInput.isFocused)
            w.LootTierBonusInput.SetTextWithoutNotify(rules.MonsterLootTierBonus.ToString(inv));
        if (w.EnemyStatMultInput != null && !w.EnemyStatMultInput.isFocused)
            w.EnemyStatMultInput.SetTextWithoutNotify(rules.EnemyStatMultiplier.ToString("0.##", inv));
        if (w.EndlessMaxDayInput != null && !w.EndlessMaxDayInput.isFocused)
            w.EndlessMaxDayInput.SetTextWithoutNotify(rules.EndlessMaxDay.ToString(inv));
        if (w.CrossHeroBiasInput != null && !w.CrossHeroBiasInput.isFocused)
            w.CrossHeroBiasInput.SetTextWithoutNotify(rules.CrossHeroOwnHeroBias.ToString("0.##", inv));
        if (w.BossRushWavesInput != null && !w.BossRushWavesInput.isFocused)
            w.BossRushWavesInput.SetTextWithoutNotify(rules.BossRushTotalWaves.ToString(inv));
        if (w.ArchetypeWeightInput != null && !w.ArchetypeWeightInput.isFocused)
            w.ArchetypeWeightInput.SetTextWithoutNotify(rules.ArchetypeWeightMultiplier.ToString("0.#", inv));
        if (w.ArchetypeCapInput != null && !w.ArchetypeCapInput.isFocused)
            w.ArchetypeCapInput.SetTextWithoutNotify(rules.ArchetypeMultiMatchCap.ToString("0.#", inv));
        if (w.FixedSeedInput != null && !w.FixedSeedInput.isFocused)
            w.FixedSeedInput.SetTextWithoutNotify(rules.FixedRunSeed.HasValue ? rules.FixedRunSeed.Value.ToString(inv) : string.Empty);

        w.DisableFatesReviveToggle?.Toggle?.SetIsOnWithoutNotify(rules.DisableFatesRevive);
        w.BossRushPvpToggle?.Toggle?.SetIsOnWithoutNotify(rules.BossRushIncludeMilestonePvp);
        w.SandboxRerollToggle?.Toggle?.SetIsOnWithoutNotify(rules.SandboxFreeInfiniteReroll);
        w.SandboxZeroPriceToggle?.Toggle?.SetIsOnWithoutNotify(rules.SandboxZeroShopPrice);
        w.AllowMultiplePartnerPortalsToggle?.Toggle?.SetIsOnWithoutNotify(rules.AllowMultiplePartnerPortals);

        bool isEndlessMode = rules.IsEndlessEnabled;
        bool isCrossHeroMode = string.Equals(curMode, "CrossHeroMayhem", StringComparison.OrdinalIgnoreCase);
        bool isBossRushMode = string.Equals(curMode, "BossRush", StringComparison.OrdinalIgnoreCase);
        bool isSandboxMode = string.Equals(curMode, "SandboxLab", StringComparison.OrdinalIgnoreCase);
        bool isHextechMode = string.Equals(curMode, "HextechAugments", StringComparison.OrdinalIgnoreCase);
        bool isDailyMode = string.Equals(curMode, "DailyChallenge", StringComparison.OrdinalIgnoreCase);

        if (w.AllowMultiplePartnerPortalsToggle?.Toggle != null)
        {
            w.AllowMultiplePartnerPortalsToggle.Toggle.interactable = !isDailyMode;
            if (isDailyMode)
            {
                w.AllowMultiplePartnerPortalsToggle.Toggle.SetIsOnWithoutNotify(false);
            }
            if (w.AllowMultiplePartnerPortalsToggle.Label != null)
            {
                w.AllowMultiplePartnerPortalsToggle.Label.color = isDailyMode
                    ? NativeUguiFactory.ColMuted
                    : NativeUguiFactory.ColCream;
            }
        }

        if (w.HextechOverviewCardGo != null)
        {
            if (w.HextechOverviewCardGo.activeSelf != isHextechMode)
            {
                w.HextechOverviewCardGo.SetActive(isHextechMode);
                layoutChanged = true;
            }
            if (isHextechMode && w.HextechOverviewText != null)
            {
                int poolCnt = _catalog?.HextechAugments?.Count ?? 0;
                string poolInfo = poolCnt > 0 ? $"当前强化池共 {poolCnt} 枚白银/黄金/棱彩海克斯" : "包含白银/黄金/棱彩多阶段三选一强化";
                w.HextechOverviewText.text = $"海克斯强化模式已选：{poolInfo}，可叠加自选肉鸽词条与官方活动初始，计入专属「海克斯强化榜」（独立于标准镜像池）。";
            }
        }

        bool isRandomTagsMode = string.Equals(curMode, "RandomTags", StringComparison.OrdinalIgnoreCase);
        if (w.RandomTagsConfigCardGo != null)
        {
            if (w.RandomTagsConfigCardGo.activeSelf != isRandomTagsMode)
            {
                w.RandomTagsConfigCardGo.SetActive(isRandomTagsMode);
                layoutChanged = true;
            }
            if (isRandomTagsMode && w.RandomTagsSummaryText != null)
            {
                rules.RandomTagWeights ??= new RandomTagCountWeightsDto();
                w.RandomTagsSummaryText.text = $"随机标签模式 · {rules.RandomTagWeights.FormatSummaryZh()}";
            }
        }

        bool isAllMiniMode = string.Equals(curMode, "AllMini", StringComparison.OrdinalIgnoreCase);
        if (w.AllMiniConfigCardGo != null)
        {
            if (w.AllMiniConfigCardGo.activeSelf != isAllMiniMode)
            {
                w.AllMiniConfigCardGo.SetActive(isAllMiniMode);
                layoutChanged = true;
            }
            if (isAllMiniMode)
            {
                bool isForceSmall = string.Equals(rules.AllMiniSizePolicy, "ForceSmall", StringComparison.OrdinalIgnoreCase);
                if (w.AllMiniSummaryText != null)
                {
                    w.AllMiniSummaryText.text = isForceSmall
                        ? "全员迷你：当前为「全部缩为 1 格」（原价不变，对手同步强化）。"
                        : "全员迷你：当前为「缩小 1 阶」（大→中、中→小，原价不变）。";
                }
                if (w.AllMiniStepDownBtn?.Button != null)
                    NativeUguiFactory.ApplyButtonColors(w.AllMiniStepDownBtn.Button,
                        !isForceSmall ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                        !isForceSmall ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
                if (w.AllMiniForceSmallBtn?.Button != null)
                    NativeUguiFactory.ApplyButtonColors(w.AllMiniForceSmallBtn.Button,
                        isForceSmall ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                        isForceSmall ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
            }
        }

        ApplyModeScopedControlState(w.CrossHeroBiasCellGo, isCrossHeroMode, w.CrossHeroBiasCellLabel, "[仅跨职业] 本职业权重", "[仅跨职业·未激活] 本职业权重");
        ApplyModeScopedControlState(w.BossRushWavesCellGo, isBossRushMode, w.BossRushWavesCellLabel, "[仅Boss车轮] 总波次", "[仅Boss车轮·未激活] 总波次");
        ApplyModeScopedControlState(w.BossRushPvpToggle?.Root, isBossRushMode, w.BossRushPvpToggle?.Label, "[仅Boss车轮] 含里程碑PvP", "[仅Boss车轮·未激活] 含里程碑PvP");
        ApplyModeScopedControlState(w.SandboxRerollToggle?.Root, isSandboxMode, w.SandboxRerollToggle?.Label, "[仅沙盒] 免费无限刷新", "[仅沙盒·未激活] 免费无限刷新");
        ApplyModeScopedControlState(w.SandboxZeroPriceToggle?.Root, isSandboxMode, w.SandboxZeroPriceToggle?.Label, "[仅沙盒] 0金商店", "[仅沙盒·未激活] 0金商店");

        // 3b. 同步官方活动初始（多选杂交，最多 8 项）
        var evList = _catalog?.OfficialStartingEvents;
        int evCount = rules.StartingOfficialEventIds.Count;
        if (w.OfficialEventsHeaderLabel != null)
        {
            string dailyTip = isDailyMode ? "（提示：每日挑战模式将清空自定义官方活动初始）" : "";
            string hybridTip = rules.AllowMultiplePartnerPortals ? " · 多搭档传送门已开" : "";
            w.OfficialEventsHeaderLabel.text =
                $"官方活动与奇遇保底（多选自由杂交 · 已选 {evCount}/{MaxOfficialStartingEvents}{hybridTip}）{dailyTip}";
        }
        if (w.OfficialEventsContainer != null)
        {
            string evFp = $"{_catalogLoaded}|{evList?.Count ?? 0}|{isDailyMode}|{string.Join(",", rules.StartingOfficialEventIds)}";
            if (!string.Equals(evFp, w.BuiltOfficialEventsFingerprint, StringComparison.Ordinal))
            {
                w.BuiltOfficialEventsFingerprint = evFp;
                layoutChanged = true;
                ClearChildren(w.OfficialEventsContainer);
                if (evList == null || evList.Count == 0)
                {
                    _ui.CreateText("EvEmpty", w.OfficialEventsContainer,
                        "等待服务端规则目录（/custom-rules/catalog）下发官方活动初始清单后即可自由勾选杂交。",
                        12f, NativeUguiFactory.ColMuted, wrap: true);
                }
                else
                {
                    var validEvents = new List<OfficialStartingEventCatalogItem>(evList.Count);
                    for (int i = 0; i < evList.Count; i++)
                    {
                        if (evList[i] != null && !string.IsNullOrWhiteSpace(evList[i].Id))
                            validEvents.Add(evList[i]);
                    }
                    bool reachedEvCap = rules.StartingOfficialEventIds.Count >= MaxOfficialStartingEvents;
                    GameObject evRow = null;
                    for (int i = 0; i < validEvents.Count; i++)
                    {
                        if (i % 2 == 0)
                        {
                            evRow = _ui.CreateHorizontalRow("EvRow_" + (i / 2), w.OfficialEventsContainer, spacing: 6f);
                        }
                        var ev = validEvents[i];
                        bool selected = rules.StartingOfficialEventIds.Exists(id => string.Equals(id, ev.Id, StringComparison.OrdinalIgnoreCase));
                        bool blocked = isDailyMode || (!selected && reachedEvCap);
                        string catZh = !string.IsNullOrWhiteSpace(ev.CategoryZh)
                            ? ev.CategoryZh
                            : (string.Equals(ev.Category, "seasonal", StringComparison.OrdinalIgnoreCase) ? "赛季活动"
                                : (string.Equals(ev.Category, "rare_event", StringComparison.OrdinalIgnoreCase) ? "稀有事件" : "开局事件"));
                        string catColor = string.Equals(ev.Category, "seasonal", StringComparison.OrdinalIgnoreCase)
                            ? "#FCD34D"
                            : (string.Equals(ev.Category, "rare_event", StringComparison.OrdinalIgnoreCase) ? "#C4B5FD" : "#93C5FD");
                        string nameZh = !string.IsNullOrWhiteSpace(ev.NameZh) ? ev.NameZh : ev.Id;
                        string descZh = !string.IsNullOrWhiteSpace(ev.DescZh) ? ev.DescZh : "（官方活动保底效果）";
                        string dayTag = ev.TriggerDay > 1 ? $"第{ev.TriggerDay}天" : "开局";
                        string dayColor = ev.TriggerDay > 1 ? "#6EE7B7" : "#FDE68A";
                        string selMark = selected ? "[已选] " : "";
                        string descCol = selected ? "#F5EFE4" : (blocked ? "#7F7A74" : "#C4BCB0");
                        string btnText = $"{selMark}<b>{nameZh}</b>  <color={dayColor}>[{dayTag}]</color> <color={catColor}>[{catZh}]</color>\n<size=11.2><color={descCol}>{descZh}</color></size>";

                        Color bgCol = selected ? NativeUguiFactory.ColGoldBtn
                            : (blocked ? NativeUguiFactory.ColBtnDisabled : NativeUguiFactory.ColCardBg);
                        Color hoverCol = selected ? NativeUguiFactory.ColGoldBtnHover
                            : (blocked ? NativeUguiFactory.ColBtnDisabled : NativeUguiFactory.ColBtnHover);
                        Color borderCol = selected ? NativeUguiFactory.ColGold : new Color(0.42f, 0.36f, 0.24f, 0.72f);
                        Color txtCol = selected ? Color.white : (blocked ? new Color(0.55f, 0.54f, 0.56f, 1f) : NativeUguiFactory.ColCream);

                        var capturedEv = ev;
                        var btn = _ui.CreateButton("OffEv_" + ev.Id, evRow.transform, btnText, 12.2f,
                            bgCol, hoverCol, txtCol, () =>
                            {
                                var r = w.GetRules();
                                if (r == null) return;
                                if (string.Equals(r.SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase))
                                {
                                    ShowToastBanner("每日挑战模式禁止携带自定义官方活动初始，请先切换其他模式。", isError: true);
                                    return;
                                }
                                r.EnsureCollections();
                                int idx = r.StartingOfficialEventIds.FindIndex(id => string.Equals(id, capturedEv.Id, StringComparison.OrdinalIgnoreCase));
                                if (idx >= 0)
                                {
                                    r.StartingOfficialEventIds.RemoveAt(idx);
                                }
                                else
                                {
                                    if (r.StartingOfficialEventIds.Count >= MaxOfficialStartingEvents)
                                    {
                                        string capMsg = $"最多只能同时选择 {MaxOfficialStartingEvents} 项官方活动初始，请先取消一项后再选。";
                                        SetStatus(capMsg, isError: true);
                                        ShowToastBanner(capMsg, isError: true);
                                        return;
                                    }
                                    r.StartingOfficialEventIds.Add(capturedEv.Id);
                                }
                                r.RefreshPowerFlag();
                                if (w.OnEdited != null) w.OnEdited();
                                else if (w.IsTournament) { _lobbyDirty = true; RefreshSummaryIndicators(); }
                                else MarkNormalRulesDirtyAndRefresh();
                                SyncWave23AdvancedControlsUi(w, r);
                                if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                            }, borderColor: borderCol, align: TextAlignmentOptions.TopLeft, padH: 9, padV: 5);
                        NativeUguiFactory.SetLayout(btn.Root, minW: 260f, flexW: 1f, minH: 54f, prefH: 58f);
                    }
                    if (validEvents.Count % 2 == 1 && evRow != null)
                    {
                        var spacer = new GameObject("EvSpacer", typeof(RectTransform));
                        spacer.transform.SetParent(evRow.transform, false);
                        NativeUguiFactory.SetLayout(spacer, minW: 260f, flexW: 1f, minH: 54f);
                    }
                }
            }
        }

        // 4. 同步动态肉鸽突变词条卡片（遵循服务端 catalog.maxMutators 动态上限，默认 16，彻底解除旧 4 条限制）
        int maxMutators = ResolveMaxSelectedMutators(_catalog);
        var mutList = (_catalog?.Mutators != null && _catalog.Mutators.Count > 0)
            ? _catalog.Mutators
            : FallbackOfficialMutators;

        double totalDelta = 0.0;
        for (int k = 0; k < rules.MutatorIds.Count; k++)
        {
            var meta = FindMutatorMetadata(rules.MutatorIds[k], _catalog);
            if (meta != null) totalDelta += meta.ScoreMultiplierDelta;
        }
        bool modeBlocksSelfMutators = !CustomRunRuleSet.ModeAllowsFlavorAdjustments(normalizedCurMode);
        if (w.MutatorsHeaderLabel != null)
        {
            string capTip = rules.MutatorIds.Count >= maxMutators
                ? " · 已达上限，请先取消一项再改选"
                : " · 同组自动替换";
            string ignoreTip = modeBlocksSelfMutators
                ? "（每日同种子使用固定官方配方，暂不叠加自选词条）"
                : string.Empty;
            w.MutatorsHeaderLabel.text =
                $"玩法词条（多选叠加 · 已选 {rules.MutatorIds.Count}/{maxMutators} · 倍率 {FormatMutatorScoreDelta(totalDelta)}{capTip}）{ignoreTip}";
        }

        if (w.MutatorsContainer == null) return layoutChanged;
        int allEnchantedSlots = Math.Clamp(rules.AllEnchantedMaxSlots <= 0 ? 2 : rules.AllEnchantedMaxSlots, 1, 5);
        string fp = $"{_catalogLoaded}|{mutList.Count}|{maxMutators}|{curMode}|{allEnchantedSlots}|{string.Join(",", rules.MutatorIds)}";
        if (string.Equals(fp, w.BuiltMutatorsFingerprint, StringComparison.Ordinal)) return layoutChanged;
        w.BuiltMutatorsFingerprint = fp;

        ClearChildren(w.MutatorsContainer);
        if (mutList == null || mutList.Count == 0)
        {
            _ui.CreateText("MutEmpty", w.MutatorsContainer, "待拉取服务端规则目录后展示可选肉鸽词条。", 12f, NativeUguiFactory.ColMuted);
            return true;
        }

        var validMutators = new List<MutatorCatalogItem>(mutList.Count);
        for (int i = 0; i < mutList.Count; i++)
        {
            if (mutList[i] != null && !string.IsNullOrWhiteSpace(mutList[i].Id))
                validMutators.Add(mutList[i]);
        }

        bool reachedCap = rules.MutatorIds.Count >= maxMutators;
        bool allEnchantedSelected = rules.MutatorIds.Exists(id => string.Equals(id, "all_enchanted", StringComparison.OrdinalIgnoreCase));
        GameObject curRow = null;
        bool rowHasAllEnchanted = false;
        for (int i = 0; i < validMutators.Count; i++)
        {
            if (i % 2 == 0)
            {
                curRow = _ui.CreateHorizontalRow("MutRow_" + (i / 2), w.MutatorsContainer, spacing: 6f);
                rowHasAllEnchanted = false;
            }
            var m = validMutators[i];
            bool isAllEnchantedMut = string.Equals(m.Id, "all_enchanted", StringComparison.OrdinalIgnoreCase);
            if (isAllEnchantedMut) rowHasAllEnchanted = true;
            bool selected = rules.MutatorIds.Exists(id => string.Equals(id, m.Id, StringComparison.OrdinalIgnoreCase));
            bool sharesConflictWithSelected = !selected && !string.IsNullOrWhiteSpace(m.ConflictGroup)
                && rules.MutatorIds.Exists(id =>
                {
                    var other = FindMutatorMetadata(id, _catalog);
                    return other != null && string.Equals(other.ConflictGroup, m.ConflictGroup, StringComparison.OrdinalIgnoreCase);
                });
            bool blockedByCap = modeBlocksSelfMutators || (!selected && reachedCap && !sharesConflictWithSelected);

            bool isPos = m.IsPositive ?? (m.ScoreMultiplierDelta <= 0.0);
            string nameZh = string.IsNullOrWhiteSpace(m.NameZh) ? m.Id : m.NameZh;
            string descZh = string.IsNullOrWhiteSpace(m.DescZh) ? "（暂无说明）" : m.DescZh;
            string deltaStr = FormatMutatorScoreDelta(m.ScoreMultiplierDelta);
            string polarityTag = isPos
                ? "<color=#6EE7B7>[正面]</color>"
                : "<color=#FCA5A5>[负面]</color>";
            string groupZh = TranslateConflictGroupZh(m.ConflictGroup);
            string groupTag = string.IsNullOrEmpty(groupZh) ? "" : $" <color=#93C5FD>[冲突:{groupZh}]</color>";
            string modTag = string.Equals(m.Source, "mod", StringComparison.OrdinalIgnoreCase) ? " <color=#C4B5FD>[Mod]</color>" : "";
            string selMark = selected ? "[已选] " : "";
            string descColor = selected ? "#F5EFE4" : (blockedByCap ? "#7F7A74" : "#C4BCB0");
            string labelText = $"{selMark}<b>{nameZh}</b>  {polarityTag}  <color=#FCD34D>[{deltaStr}]</color>{groupTag}{modTag}\n<size=11.5><color={descColor}>{descZh}</color></size>";

            Color bgCol = selected ? NativeUguiFactory.ColGoldBtn
                : (blockedByCap ? NativeUguiFactory.ColBtnDisabled : NativeUguiFactory.ColSubCardBg);
            Color hoverCol = selected ? NativeUguiFactory.ColGoldBtnHover
                : (blockedByCap ? NativeUguiFactory.ColBtnDisabled : NativeUguiFactory.ColBtnHover);
            Color borderCol = selected ? NativeUguiFactory.ColGold
                : (sharesConflictWithSelected ? new Color(0.85f, 0.58f, 0.24f, 0.8f) : new Color(0.42f, 0.36f, 0.24f, 0.72f));
            Color txtCol = selected ? Color.white : (blockedByCap ? new Color(0.55f, 0.54f, 0.56f, 1f) : NativeUguiFactory.ColCream);

            var capturedMut = m;
            var btn = _ui.CreateButton("Mut_" + m.Id, curRow.transform,
                labelText,
                12.5f,
                bgCol,
                hoverCol,
                txtCol,
                () =>
                {
                    var r = w.GetRules();
                    if (r == null) return;
                    if (!CustomRunRuleSet.ModeAllowsFlavorAdjustments(r.SpecialModeId))
                    {
                        string lockMsg = "每日同种子固定使用今日官方配方，无法叠加自选词条。";
                        SetStatus(lockMsg, isError: false);
                        ShowToastBanner(lockMsg, isError: false);
                        return;
                    }
                    r.EnsureCollections();
                    int idx = r.MutatorIds.FindIndex(id => string.Equals(id, capturedMut.Id, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        r.MutatorIds.RemoveAt(idx);
                    }
                    else
                    {
                        var replacedNames = new List<string>();
                        if (!string.IsNullOrWhiteSpace(capturedMut.ConflictGroup))
                        {
                            for (int k = r.MutatorIds.Count - 1; k >= 0; k--)
                            {
                                var other = FindMutatorMetadata(r.MutatorIds[k], _catalog);
                                if (other != null && string.Equals(other.ConflictGroup, capturedMut.ConflictGroup, StringComparison.OrdinalIgnoreCase))
                                {
                                    replacedNames.Add(string.IsNullOrWhiteSpace(other.NameZh) ? other.Id : other.NameZh);
                                    r.MutatorIds.RemoveAt(k);
                                }
                            }
                        }

                        int liveCap = ResolveMaxSelectedMutators(_catalog);
                        if (r.MutatorIds.Count >= liveCap)
                        {
                            string capMsg = $"最多只能同时启用 {liveCap} 条肉鸽词条，请先取消一项后再选。";
                            SetStatus(capMsg, isError: true);
                            ShowToastBanner(capMsg, isError: true);
                            return;
                        }

                        r.MutatorIds.Add(capturedMut.Id);
                        if (replacedNames.Count > 0)
                        {
                            string curName = string.IsNullOrWhiteSpace(capturedMut.NameZh) ? capturedMut.Id : capturedMut.NameZh;
                            SetStatus($"已启用「{curName}」，自动替换同冲突组词条「{string.Join("、", replacedNames)}」（下局生效）", isError: false);
                        }
                    }

                    r.RefreshPowerFlag();
                    // 修复普通模式勾选/取消词条漏标 _normalDirty 导致关窗丢保存的 Bug：统一触发所属页签 onEdited 回调
                    if (w.OnEdited != null)
                    {
                        w.OnEdited();
                    }
                    else if (w.IsTournament)
                    {
                        _lobbyDirty = true;
                        RefreshSummaryIndicators();
                    }
                    else
                    {
                        MarkNormalRulesDirtyAndRefresh();
                    }
                    SyncWave23AdvancedControlsUi(w, r);
                    if (_mainScroll?.Content != null)
                    {
                        LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                    }
                },
                borderColor: borderCol,
                align: TextAlignmentOptions.TopLeft,
                padH: 10,
                padV: 6);
            NativeUguiFactory.SetLayout(btn.Root, minW: 260f, flexW: 1f, minH: 64f, prefH: 68f);

            // 若当前行包含「万物附魔」，紧贴该行下方渲染轻巧的「万物附魔槽上限（1~5）」选择器
            bool isEndOfRow = (i % 2 == 1) || (i == validMutators.Count - 1);
            if (isEndOfRow && rowHasAllEnchanted)
            {
                if (i % 2 == 0 && curRow != null)
                {
                    var spacerEarly = new GameObject("MutRowSpacer", typeof(RectTransform));
                    spacerEarly.transform.SetParent(curRow.transform, worldPositionStays: false);
                    NativeUguiFactory.SetLayout(spacerEarly, minW: 260f, flexW: 1f, minH: 64f, prefH: 68f);
                }

                var slotCard = _ui.CreateCard(
                    "AllEnchantedMaxSlotsBar",
                    w.MutatorsContainer,
                    NativeUguiFactory.ColSubCardBg,
                    allEnchantedSelected ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim,
                    padH: 10,
                    padV: 5,
                    spacing: 4f);
                var slotRow = _ui.CreateHorizontalRow("SlotRow", slotCard.transform, spacing: 6f);
                string slotTitle = allEnchantedSelected
                    ? $"万物附魔槽上限（每件物品最多 {allEnchantedSlots} 个附魔）"
                    : "万物附魔槽上限（勾选「万物附魔」后生效）";
                var slotLbl = _ui.CreateText(
                    "SlotLbl",
                    slotRow.transform,
                    slotTitle,
                    12f,
                    allEnchantedSelected ? NativeUguiFactory.ColGold : NativeUguiFactory.ColMuted,
                    allEnchantedSelected ? FontStyles.Bold : FontStyles.Normal,
                    wrap: false);
                NativeUguiFactory.SetLayout(slotLbl.gameObject, flexW: 1f, minH: 24f);

                for (int slotVal = 1; slotVal <= 5; slotVal++)
                {
                    int capturedSlot = slotVal;
                    bool isCurSlot = allEnchantedSlots == capturedSlot;
                    Color sBg = isCurSlot
                        ? (allEnchantedSelected ? NativeUguiFactory.ColGoldBtn : new Color(0.36f, 0.28f, 0.14f, 0.92f))
                        : (modeBlocksSelfMutators ? NativeUguiFactory.ColBtnDisabled : NativeUguiFactory.ColBtnNormal);
                    Color sHover = isCurSlot
                        ? NativeUguiFactory.ColGoldBtnHover
                        : (modeBlocksSelfMutators ? NativeUguiFactory.ColBtnDisabled : NativeUguiFactory.ColBtnHover);
                    Color sBorder = isCurSlot ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim;
                    Color sTxt = isCurSlot ? Color.white : (modeBlocksSelfMutators ? NativeUguiFactory.ColMuted : NativeUguiFactory.ColCream);

                    var sBtn = _ui.CreateButton(
                        "BtnAllEnchSlot_" + capturedSlot,
                        slotRow.transform,
                        $"{capturedSlot} 槽",
                        12f,
                        sBg,
                        sHover,
                        sTxt,
                        () =>
                        {
                            var r = w.GetRules();
                            if (r == null) return;
                            if (!CustomRunRuleSet.ModeAllowsFlavorAdjustments(r.SpecialModeId))
                            {
                                ShowToastBanner("每日同种子固定使用今日官方配方，无法调节词条参数。", isError: false);
                                return;
                            }
                            r.EnsureCollections();
                            r.AllEnchantedMaxSlots = capturedSlot;
                            if (!r.MutatorIds.Exists(id => string.Equals(id, "all_enchanted", StringComparison.OrdinalIgnoreCase)))
                            {
                                int liveCap = ResolveMaxSelectedMutators(_catalog);
                                if (r.MutatorIds.Count < liveCap)
                                {
                                    r.MutatorIds.Add("all_enchanted");
                                }
                            }
                            r.RefreshPowerFlag();
                            if (w.OnEdited != null) w.OnEdited();
                            else if (w.IsTournament) { _lobbyDirty = true; RefreshSummaryIndicators(); }
                            else MarkNormalRulesDirtyAndRefresh();
                            SyncWave23AdvancedControlsUi(w, r);
                            if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                        },
                        borderColor: sBorder,
                        fontStyle: isCurSlot ? FontStyles.Bold : FontStyles.Normal,
                        padH: 6,
                        padV: 2);
                    NativeUguiFactory.SetLayout(sBtn.Root, minW: 44f, prefW: 48f, minH: 24f);
                }
            }
        }

        // 若总词条数为奇数且末行未在上面提前补占位，在末行补透明占位避免单张卡片拉满整行宽度
        if (validMutators.Count % 2 == 1 && curRow != null && !rowHasAllEnchanted)
        {
            var spacer = new GameObject("MutRowSpacer", typeof(RectTransform));
            spacer.transform.SetParent(curRow.transform, worldPositionStays: false);
            NativeUguiFactory.SetLayout(spacer, minW: 260f, flexW: 1f, minH: 64f, prefH: 68f);
        }

        return true;
    }

    private static void SyncStatsInputs(RuleEditorWidgets w, CustomRunRuleSet rules, RuleEditorBuffer buf)
    {
        if (w == null || rules == null) return;
        buf?.SyncFromRules(rules);
        if (!w.GoldInput.isFocused) w.GoldInput.SetTextWithoutNotify(rules.StartingGold.ToString());
        if (!w.IncomeInput.isFocused) w.IncomeInput.SetTextWithoutNotify(rules.StartingIncome.ToString());
        if (!w.ExpInput.isFocused) w.ExpInput.SetTextWithoutNotify(rules.StartingExperience.ToString());
        if (!w.PrestigeInput.isFocused) w.PrestigeInput.SetTextWithoutNotify(rules.StartingPrestige.ToString());
        if (!w.HealthInput.isFocused) w.HealthInput.SetTextWithoutNotify(rules.StartingHealth.ToString());
    }

    private static void RefreshTierButtons(NativeUguiFactory.ButtonHandle[] buttons, int activeIdx)
    {
        for (int i = 0; i < buttons.Length; i++)
        {
            var b = buttons[i];
            if (b == null) continue;
            bool on = i == activeIdx;
            NativeUguiFactory.ApplyButtonColors(b.Button,
                on ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                on ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
            b.Label.color = on ? Color.white : NativeUguiFactory.ColCream;
        }
    }

    private bool RebuildCardMatches(
        RuleEditorWidgets w, bool isSkill, CustomRunRuleSet rules, RuleEditorBuffer buf, Action onChanged)
    {
        string hero = DetectCurrentHero();
        var source = isSkill ? _catalog.Skills : _catalog.Items;
        string query = isSkill ? buf.SkillSearch : buf.ItemSearch;
        bool heroOnly = isSkill ? buf.SkillHeroFilterOnly : buf.ItemHeroFilterOnly;

        string fp = $"{_catalogLoaded}|{source?.Count ?? 0}|{(heroOnly ? hero : "*")}|{query ?? ""}";
        string prevFp = isSkill ? w.BuiltSkillMatchesFingerprint : w.BuiltItemMatchesFingerprint;
        if (string.Equals(prevFp, fp, StringComparison.Ordinal))
        {
            return false;
        }
        if (isSkill) w.BuiltSkillMatchesFingerprint = fp;
        else w.BuiltItemMatchesFingerprint = fp;

        Transform container = isSkill ? w.SkillMatchesContainer : w.ItemMatchesContainer;
        ClearChildren(container);

        var matches = FilterCatalog(source, query, heroOnly ? hero : null, 8);
        if (matches.Count == 0)
        {
            _ui.CreateText("Empty", container, _catalogLoaded ? "无匹配结果（尝试清空搜索或取消仅当前英雄过滤）" : "目录加载中...", 12.5f, NativeUguiFactory.ColMuted);
            return true;
        }

        foreach (var entry in matches)
        {
            var cap = entry;
            var row = _ui.CreateHorizontalRow("Match", container, spacing: 6f);
            string heroZh = FormatHeroListZh(cap.Hero);
            string tierZh = TranslateTierZh(cap.StartingTier);
            string tag = isSkill
                ? $"{heroZh} · {tierZh}"
                : $"{heroZh} · {TranslateSizeZh(cap.Size)} · {tierZh}";
            var lbl = _ui.CreateText("Name", row.transform, $"{cap.NameZh} [{tag}]", 13f, NativeUguiFactory.ColCream, wrap: false);
            NativeUguiFactory.SetLayout(lbl.gameObject, flexW: 1f, minH: 24f);

            var addBtn = _ui.CreateButton("Add", row.transform, "+ 添加", 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
                {
                    // 关键修复：严禁在按钮闭包里捕获入参 rules！保存/同步后会替换为新 _normalRules 实例，必须每次经 w.GetRules() 取实时对象
                    var liveRules = w.GetRules();
                    if (liveRules == null) return;
                    liveRules.EnsureCollections();
                    if (isSkill)
                    {
                        string rawTier = Tiers[Math.Clamp(buf.SkillTierIdx, 0, Tiers.Length - 1)];
                        string selectedTier = ClampTierToAtLeastStartingTier(rawTier, cap.StartingTier);
                        string selectedTierZh = TranslateTierZh(selectedTier);
                        // P1-44：技能按 TemplateId 去重，避免重复添加同一技能导致客户端 SkillPresentationManager._skillProxyLookup 抛键冲突异常
                        var existing = liveRules.StartingSkills.FirstOrDefault(
                            s => s != null && string.Equals(s.TemplateId, cap.Id, StringComparison.OrdinalIgnoreCase));
                        if (existing != null)
                        {
                            existing.Tier = selectedTier;
                            SetStatus($"技能「{cap.NameZh}」已在开局技能列表中，已更新为 {selectedTierZh} 品质（同技能不可重复添加）。", isError: false);
                            ShowToastBanner($"已更新开局技能「{cap.NameZh}」为 {selectedTierZh}（自动去重）");
                        }
                        else
                        {
                            liveRules.StartingSkills.Add(new StartingSkillRule
                            {
                                TemplateId = cap.Id,
                                Tier = selectedTier,
                            });
                        }
                    }
                    else
                    {
                        string rawTier = Tiers[Math.Clamp(buf.ItemTierIdx, 0, Tiers.Length - 1)];
                        string selectedTier = ClampTierToAtLeastStartingTier(rawTier, cap.StartingTier);
                        string ench = Enchantments[Math.Clamp(buf.ItemEnchantIdx, 0, Enchantments.Length - 1)].Key;
                        liveRules.StartingItems.Add(new StartingItemRule
                        {
                            TemplateId = cap.Id,
                            Tier = selectedTier,
                            Enchantment = string.IsNullOrEmpty(ench) ? null : ench,
                        });
                    }
                    RebuildSelectedCards(w, isSkill, liveRules, onChanged);
                    onChanged?.Invoke();
                    LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                }, fontStyle: FontStyles.Bold, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(addBtn.Root, minW: 70f, prefW: 74f, minH: 24f);
        }
        return true;
    }

    /// <summary>
    /// 添加开局固定物品/技能时，将用户当前选中的品质钳制为不低于卡牌的官方起步品质（如传奇技能「吃了你！」、钻石技能「卡诺克之怒」），
    /// 确保界面展示品质与服务端局内实际实例化品质完全一致，避免传奇卡被错误降阶或显示为青铜。
    /// </summary>
    private static string ClampTierToAtLeastStartingTier(string selectedTier, string startingTier)
    {
        if (string.IsNullOrWhiteSpace(startingTier))
            return string.IsNullOrWhiteSpace(selectedTier) ? Tiers[0] : selectedTier;

        int selIdx = Array.FindIndex(Tiers, t => string.Equals(t, selectedTier, StringComparison.OrdinalIgnoreCase));
        int startIdx = Array.FindIndex(Tiers, t => string.Equals(t, startingTier, StringComparison.OrdinalIgnoreCase));
        if (startIdx < 0)
            return selIdx >= 0 ? Tiers[selIdx] : Tiers[0];
        if (selIdx < 0 || selIdx < startIdx)
            return Tiers[startIdx];
        return Tiers[selIdx];
    }

    private static void DeduplicateStartingSkillsInPlace(CustomRunRuleSet rules)
    {
        if (rules?.StartingSkills == null || rules.StartingSkills.Count <= 1) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rules.StartingSkills.Count;)
        {
            var entry = rules.StartingSkills[i];
            if (entry == null || string.IsNullOrWhiteSpace(entry.TemplateId) || !seen.Add(entry.TemplateId.Trim()))
            {
                rules.StartingSkills.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }
    }

    private bool RebuildSelectedCards(RuleEditorWidgets w, bool isSkill, CustomRunRuleSet rules, Action onChanged)
    {
        rules.EnsureCollections();
        string fp;
        if (isSkill)
        {
            DeduplicateStartingSkillsInPlace(rules);
            fp = $"{_catalogLoaded}|{rules.StartingSkills.Count}:{string.Join(",", rules.StartingSkills.Select(s => $"{s.TemplateId}/{s.Tier}"))}";
            if (string.Equals(w.BuiltSelectedSkillsFingerprint, fp, StringComparison.Ordinal))
            {
                w.SelectedSkillsHeader.text = $"开局固定技能（已选 {rules.StartingSkills.Count} 个）";
                return false;
            }
            w.BuiltSelectedSkillsFingerprint = fp;
        }
        else
        {
            int handCap = ResolveInitialHandCapacity(rules);
            int totalItemSlots = 0;
            for (int i = 0; i < rules.StartingItems.Count; i++)
            {
                var stItem = rules.StartingItems[i];
                totalItemSlots += ResolveEffectiveItemSlotWidth(stItem?.TemplateId, stItem?.Enchantment);
            }
            string itemsHeaderText = FormatStartingItemsHeader(rules.StartingItems.Count, totalItemSlots, handCap);

            fp = $"{_catalogLoaded}|{handCap}|{rules.StartingItems.Count}|{totalItemSlots}:{string.Join(",", rules.StartingItems.Select(s => $"{s.TemplateId}/{s.Tier}/{s.Enchantment ?? ""}"))}";
            if (string.Equals(w.BuiltSelectedItemsFingerprint, fp, StringComparison.Ordinal))
            {
                w.SelectedItemsHeader.text = itemsHeaderText;
                return false;
            }
            w.BuiltSelectedItemsFingerprint = fp;
        }

        Transform container = isSkill ? w.SelectedSkillsContainer : w.SelectedItemsContainer;
        ClearChildren(container);

        if (isSkill)
        {
            w.SelectedSkillsHeader.text = $"开局固定技能（已选 {rules.StartingSkills.Count} 个）";
            if (rules.StartingSkills.Count == 0) return true;
            _ui.CreateText("Lbl", container, "已配置的开局技能：", 12.5f, NativeUguiFactory.ColMuted);

            for (int i = 0; i < rules.StartingSkills.Count; i++)
            {
                int idx = i;
                var sk = rules.StartingSkills[i];
                var row = _ui.CreateHorizontalRow("SelSkill", container, spacing: 6f);
                var lbl = _ui.CreateText("Name", row.transform, $"- {ResolveSkillName(sk.TemplateId)}（{TranslateTierZh(sk.Tier)}）", 13f, NativeUguiFactory.ColGold, wrap: false);
                NativeUguiFactory.SetLayout(lbl.gameObject, flexW: 1f, minH: 24f);

                var rmBtn = _ui.CreateButton("Remove", row.transform, "移除", 12.5f,
                    NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream, () =>
                    {
                        var liveRules = w.GetRules();
                        if (liveRules == null) return;
                        liveRules.EnsureCollections();
                        if (idx >= 0 && idx < liveRules.StartingSkills.Count)
                        {
                            liveRules.StartingSkills.RemoveAt(idx);
                            RebuildSelectedCards(w, isSkill: true, liveRules, onChanged);
                            onChanged?.Invoke();
                            LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                        }
                    }, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(rmBtn.Root, minW: 58f, prefW: 60f, minH: 24f);
            }
        }
        else
        {
            int handCap = ResolveInitialHandCapacity(rules);
            int maxTotalSlots = handCap + 10;
            int totalItemSlots = 0;
            for (int i = 0; i < rules.StartingItems.Count; i++)
            {
                var stItem = rules.StartingItems[i];
                totalItemSlots += ResolveEffectiveItemSlotWidth(stItem?.TemplateId, stItem?.Enchantment);
            }
            w.SelectedItemsHeader.text = FormatStartingItemsHeader(rules.StartingItems.Count, totalItemSlots, handCap);
            if (rules.StartingItems.Count == 0) return true;

            if (totalItemSlots > maxTotalSlots)
            {
                _ui.CreateText("CapWarn", container,
                    $"提示：已选物品共占 {totalItemSlots} 格，超过开局最大容量（手牌 {handCap} 格 + 背包 10 格 = {maxTotalSlots} 格），超出部分开局将被服务端丢弃。",
                    12f, new Color(1f, 0.48f, 0.44f, 1f), wrap: true);
            }
            else if (totalItemSlots > handCap)
            {
                _ui.CreateText("CapInfo", container,
                    $"提示：开局手牌解锁 {handCap} 格，当前共占 {totalItemSlots} 格，超出 {handCap} 格的物品会自动放入背包（打开背包可查看/拖动/卖出）。",
                    12f, NativeUguiFactory.ColGold, wrap: true);
            }

            _ui.CreateText("Lbl", container, "已配置的开局物品：", 12.5f, NativeUguiFactory.ColMuted);

            for (int i = 0; i < rules.StartingItems.Count; i++)
            {
                int idx = i;
                var st = rules.StartingItems[i];
                int baseSlotW = ResolveItemSlotWidth(st?.TemplateId);
                int slotW = ResolveEffectiveItemSlotWidth(st?.TemplateId, st?.Enchantment);
                string slotTag = slotW < baseSlotW ? $"{slotW}格←{baseSlotW}格" : $"{slotW}格";
                string enchTag = string.IsNullOrEmpty(st.Enchantment) ? "" : $" [{FindEnchantLabel(st.Enchantment)}]";
                var row = _ui.CreateHorizontalRow("SelItem", container, spacing: 6f);
                var lbl = _ui.CreateText("Name", row.transform, $"- {ResolveItemName(st.TemplateId)}（{TranslateTierZh(st.Tier)} · {slotTag}）{enchTag}", 13f, NativeUguiFactory.ColGold, wrap: false);
                NativeUguiFactory.SetLayout(lbl.gameObject, flexW: 1f, minH: 24f);

                var rmBtn = _ui.CreateButton("Remove", row.transform, "移除", 12.5f,
                    NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream, () =>
                    {
                        var liveRules = w.GetRules();
                        if (liveRules == null) return;
                        liveRules.EnsureCollections();
                        if (idx >= 0 && idx < liveRules.StartingItems.Count)
                        {
                            liveRules.StartingItems.RemoveAt(idx);
                            RebuildSelectedCards(w, isSkill: false, liveRules, onChanged);
                            onChanged?.Invoke();
                            LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
                        }
                    }, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(rmBtn.Root, minW: 58f, prefW: 60f, minH: 24f);
            }
        }
        return true;
    }

    private static int ResolveInitialHandCapacity(CustomRunRuleSet rules)
    {
        int cap = 4;
        if (rules != null)
        {
            if (string.Equals(rules.SpecialModeId, "SandboxLab", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rules.SpecialModeId, "Sandbox", StringComparison.OrdinalIgnoreCase))
            {
                return 10;
            }
            if (rules.MutatorIds != null && rules.MutatorIds.Any(m => string.Equals(m, "golden_start", StringComparison.OrdinalIgnoreCase)))
            {
                cap = Math.Max(cap, 8);
            }
            // 与服务端 RunEngine.ApplyStartingStats + GrantExperienceToList 对齐：每 8 经验升 1 级，2/3/4+ 级分别解锁 6/8/10 格手牌
            int startLevel = 1 + (Math.Max(0, rules.StartingExperience) / 8);
            int levelCap = startLevel >= 4 ? 10 : (startLevel == 3 ? 8 : (startLevel == 2 ? 6 : 4));
            cap = Math.Max(cap, levelCap);
        }
        return cap;
    }

    private static string FormatStartingItemsHeader(int itemCount, int totalSlots, int handCap)
    {
        int maxTotal = handCap + 10;
        if (itemCount <= 0)
            return $"开局固定物品（已选 0 件 · 开局手牌 {handCap} 格 + 背包 10 格）";
        if (totalSlots > maxTotal)
            return $"开局固定物品（已选 {itemCount} 件 · 占 {totalSlots}/{maxTotal} 格，超出上限将丢弃）";
        if (totalSlots > handCap)
            return $"开局固定物品（已选 {itemCount} 件 · 占 {totalSlots}/{maxTotal} 格，超出 {handCap} 格入背包）";
        return $"开局固定物品（已选 {itemCount} 件 · 占 {totalSlots}/{maxTotal} 格）";
    }

    private List<EncounterCategoryEntry> GetActiveCategories()
        => (_catalog.EncounterCategories != null && _catalog.EncounterCategories.Count > 0)
            ? _catalog.EncounterCategories
            : FallbackEncounterCategories;

    private void EnsureMultiplierRowsBuilt(RuleEditorWidgets w, Func<CustomRunRuleSet> getRules, Action onChanged)
    {
        var categories = GetActiveCategories();
        string fp = string.Join(",", categories.Select(c => c.Key));
        if (string.Equals(w.BuiltCategoriesFingerprint, fp, StringComparison.Ordinal)) return;

        w.BuiltCategoriesFingerprint = fp;
        ClearChildren(w.MultipliersGroupContainer);
        w.MultiplierControls.Clear();

        foreach (var group in categories.GroupBy(c => string.IsNullOrWhiteSpace(c.GroupZh) ? "其他" : c.GroupZh))
        {
            var gCard = _ui.CreateCard("Group_" + group.Key, w.MultipliersGroupContainer, NativeUguiFactory.ColSubCardBg, null, padH: 10, padV: 8, spacing: 5f);
            _ui.CreateText("GroupTitle", gCard.transform, $"· {group.Key}", 14f, NativeUguiFactory.ColGold, FontStyles.Bold);

            foreach (var cat in group)
            {
                var capCat = cat;
                var row = _ui.CreateHorizontalRow("Cat_" + cat.Key, gCard.transform, spacing: 8f);

                var nameLbl = _ui.CreateText("Name", row.transform, cat.NameZh, 13.5f, NativeUguiFactory.ColCream, wrap: false);
                NativeUguiFactory.SetLayout(nameLbl.gameObject, minW: 230f, prefW: 240f, minH: 26f);

                TextMeshProUGUI valLbl = null;
                Slider slider = null;

                slider = _ui.CreateSlider("Slider", row.transform, 0f, 5f, (float)cat.DefaultMult, rawVal =>
                {
                    double snapped = Math.Round(rawVal * 10.0) / 10.0;
                    var r = getRules();
                    if (r != null)
                    {
                        r.EnsureCollections();
                        r.EncounterCategoryMultipliers[capCat.Key] = snapped;
                    }
                    UpdateMultiplierLabel(valLbl, snapped);
                    onChanged?.Invoke();
                });
                NativeUguiFactory.SetLayout(slider.gameObject, minW: 320f, flexW: 1f, minH: 26f);

                valLbl = _ui.CreateText("Val", row.transform, $"{cat.DefaultMult:F1}x", 13.5f, NativeUguiFactory.ColMuted, wrap: false);
                NativeUguiFactory.SetLayout(valLbl.gameObject, minW: 118f, prefW: 122f, minH: 26f);

                var btn0 = _ui.CreateButton("Btn0", row.transform, "禁用 0x", 12.5f,
                    NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                    {
                        var r = getRules();
                        if (r != null)
                        {
                            r.EnsureCollections();
                            r.EncounterCategoryMultipliers[capCat.Key] = 0.0;
                        }
                        slider.SetValueWithoutNotify(0f);
                        UpdateMultiplierLabel(valLbl, 0.0);
                        onChanged?.Invoke();
                    }, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(btn0.Root, minW: 72f, prefW: 74f, minH: 24f);

                var btn1 = _ui.CreateButton("Btn1", row.transform, "标准 1x", 12.5f,
                    NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                    {
                        var r = getRules();
                        if (r != null)
                        {
                            r.EnsureCollections();
                            r.EncounterCategoryMultipliers[capCat.Key] = 1.0;
                        }
                        slider.SetValueWithoutNotify(1f);
                        UpdateMultiplierLabel(valLbl, 1.0);
                        onChanged?.Invoke();
                    }, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(btn1.Root, minW: 72f, prefW: 74f, minH: 24f);

                w.MultiplierControls[cat.Key] = (slider, valLbl);
            }
        }
    }

    private void SyncMultipliersUi(RuleEditorWidgets w, CustomRunRuleSet rules)
    {
        if (w == null || rules == null) return;
        rules.EnsureCollections();
        foreach (var cat in GetActiveCategories())
        {
            if (!w.MultiplierControls.TryGetValue(cat.Key, out var pair)) continue;
            double cur = rules.EncounterCategoryMultipliers.TryGetValue(cat.Key, out double mv) ? mv : cat.DefaultMult;
            pair.Slider.SetValueWithoutNotify((float)cur);
            UpdateMultiplierLabel(pair.ValLabel, cur);
        }
    }

    private static void UpdateMultiplierLabel(TextMeshProUGUI lbl, double val)
    {
        if (lbl == null) return;
        lbl.text = val <= 0.01 ? "0.0x（已禁用）" : $"{val:F1}x";
        lbl.color = Math.Abs(val - 1.0) > 0.01 ? NativeUguiFactory.ColGold : NativeUguiFactory.ColMuted;
    }

    private void RefreshStatusBarUi()
    {
        if (_bottomStatusText == null) return;
        _bottomStatusText.text = _statusIsError ? $"[警告] {_statusMessage}" : $"[状态] {_statusMessage}";
        _bottomStatusText.color = _statusIsError ? NativeUguiFactory.ColErrorText : NativeUguiFactory.ColMuted;
    }

    // ── UI 事件回调 ─────────────────────────────────────────────────────────

    private void OnMenuPillClicked()
    {
        if (_menuDockDrag != null && _menuDockDrag.WasRecentlyDragged()) return;
        if (IsEffectiveHudDockCollapsed(isInRun: false))
        {
            SetHudDockCollapsed(isInRun: false, collapsed: false, persist: true);
            return;
        }
        if (IsTournamentUiContext())
        {
            _activeTab = UiTab.Tournament;
        }
        OpenPanel();
    }

    private void OnInRunRuleBadgeClicked()
    {
        if (_inRunDockDrag != null && _inRunDockDrag.WasRecentlyDragged()) return;
        if (IsEffectiveHudDockCollapsed(isInRun: true))
        {
            SetHudDockCollapsed(isInRun: true, collapsed: false, persist: true);
            return;
        }
        if (IsInActiveCombatPlayback()) return;
        _activeTab = IsActiveRunTournamentMode() ? UiTab.Tournament : UiTab.Normal;
        ToggleOpen();
    }

    private void OnCombatSpeedChipClicked(float speed)
    {
        CombatPatch.SetManualUiSpeed(speed);
        RefreshHudOverlays(force: true);
    }

    private void SwitchTab(UiTab tab)
    {
        if (tab == UiTab.Performance)
        {
            OpenNativeGameSettings();
            ShowToastBanner("请前往「ESC → 设置 → 大盗扎」调整设置", isError: false, seconds: 3.2f);
            return;
        }
        if (tab == UiTab.Tournament && !ShouldShowTournamentTab())
        {
            tab = UiTab.Normal;
        }
        _activeTab = tab;
        if (tab == UiTab.Tournament)
        {
            _nextLobbyPollTime = 0f;
            RefreshTournamentLobbyAsync(forceOverwriteHostDraft: false);
        }
        RefreshModalContentsIfOpen();
    }

    private void OnRefreshClicked()
    {
        if (_activeTab == UiTab.Tournament)
        {
            RefreshTournamentLobbyAsync(forceOverwriteHostDraft: true);
        }
        else if (_activeTab == UiTab.Sandbox)
        {
            RefreshSandboxTabUi();
            StartInitialBackgroundFetch();
        }
        else if (_activeTab == UiTab.Workshop)
        {
            BazaarLauncher.Core.ModContentSyncClient.Instance.TriggerFullSyncInBackground(forceDownload: false);
            RefreshWorkshopTabUi();
        }
        else if (_activeTab == UiTab.Social)
        {
            RefreshSocialTabData();
        }
        else
        {
            StartInitialBackgroundFetch();
        }
    }

    private void OnOneClickResetOfficialClicked()
    {
        if (_activeTab == UiTab.Tournament)
        {
            TournamentPresetStore.ResetAllToOfficialDefault();
            _lobbyRules.ResetToStandardValues(preserveArchetypeAndLobbyFlags: false);
            _lobbyBuf.SyncFromRules(_lobbyRules);
            _lobbyDirty = false;
            if (_currentLobby != null && IsLocalPlayerLobbyHost(_currentLobby))
            {
                SaveLobbyRulesAsync();
            }
            else
            {
                SetStatus("已一键恢复锦标赛官方默认规则并更新本地记忆！", isError: false);
                RefreshModalContentsIfOpen();
            }
        }
        else
        {
            _normalRules.ResetToStandardValues(preserveArchetypeAndLobbyFlags: false);
            _normalBuf.SyncFromRules(_normalRules);
            ResetNormalRulesAsync();
        }
    }

    private void OnLoadLastTournamentRulesClicked()
    {
        var last = TournamentPresetStore.GetLastTournamentRules();
        if (last == null)
        {
            SetStatus("本地尚无历史锦标赛记忆规则。", isError: true);
            RefreshStatusBarUi();
            return;
        }
        _lobbyRules = last;
        _lobbyBuf.SyncFromRules(_lobbyRules);
        _lobbyDirty = true;
        SetStatus("已加载上次记忆的锦标赛规则草稿（房主点击「保存并广播」后全房生效）。", isError: false);
        RefreshModalContentsIfOpen();
    }

    private void OnResetTournamentOnlyClicked()
    {
        _lobbyRules.ResetToStandardValues(preserveArchetypeAndLobbyFlags: false);
        _lobbyBuf.SyncFromRules(_lobbyRules);
        TournamentPresetStore.ResetAllToOfficialDefault();
        _lobbyDirty = true;
        SetStatus("已重置锦标赛草稿与默认记忆为官方标准规则。", isError: false);
        RefreshModalContentsIfOpen();
    }

    private void OnSaveTournamentPresetSlot(int slotIndex)
    {
        string slotName = _presetSlots[slotIndex]?.NameInput?.text;
        TournamentPresetStore.SavePresetSlot(slotIndex, slotName, _lobbyRules);
        SetStatus($"已将当前锦标赛规则存入「{slotName}」（槽位 {slotIndex + 1}）！", isError: false);
        RefreshModalContentsIfOpen();
    }

    private void OnLoadTournamentPresetSlot(int slotIndex)
    {
        var loaded = TournamentPresetStore.LoadPresetSlotRules(slotIndex);
        if (loaded == null)
        {
            SetStatus($"槽位 {slotIndex + 1} 为空，请先存入规则。", isError: true);
            RefreshStatusBarUi();
            return;
        }
        _lobbyRules = loaded;
        _lobbyBuf.SyncFromRules(_lobbyRules);
        _lobbyDirty = true;
        TournamentPresetStore.SaveLastTournamentRules(_lobbyRules);

        if (_currentLobby != null && IsLocalPlayerLobbyHost(_currentLobby))
        {
            SaveLobbyRulesAsync();
        }
        else
        {
            SetStatus($"已加载预设槽位 {slotIndex + 1} 到当前锦标赛草稿！", isError: false);
            RefreshModalContentsIfOpen();
        }
    }

    private void OnClearTournamentPresetSlot(int slotIndex)
    {
        TournamentPresetStore.ClearPresetSlot(slotIndex);
        SetStatus($"已清空预设槽位 {slotIndex + 1}。", isError: false);
        RefreshModalContentsIfOpen();
    }

    private void OnArchetypeChipClicked(ArchetypeCatalogEntry arch, CustomRunRuleSet rules, ArchetypeGridWidgets w)
    {
        if (arch == null || rules == null) return;
        if (w != _preRunArchetypeGrid && IsPersonalTendencyLockedInActiveRun())
        {
            SetStatus("本局流派倾向已锁定，严禁对局途中修改！", isError: true);
            RefreshStatusBarUi();
            return;
        }
        if (w != null && w.IsPersonalSharedCard && _currentLobby?.Rules != null && !_currentLobby.Rules.AllowTendencySelection)
        {
            SetStatus("当前锦标赛房主已关闭流派倾向自选。", isError: true);
            RefreshStatusBarUi();
            return;
        }

        ulong bitMask = (arch.Bit >= 0 && arch.Bit < 64) ? (1UL << arch.Bit) : 0UL;
        if (bitMask == 0UL) return;

        bool isSelected = (rules.SelectedArchetypeMask & bitMask) != 0UL;
        int selectedCount = CountBits(rules.SelectedArchetypeMask);
        if (isSelected)
        {
            rules.SelectedArchetypeMask &= ~bitMask;
        }
        else if (selectedCount < 3)
        {
            rules.SelectedArchetypeMask |= bitMask;
        }
        else
        {
            SetStatus("最多只能同时选择 3 个流派倾向！请先取消一项。", isError: true);
            RefreshStatusBarUi();
            return;
        }

        if (w != null && w.IsPersonalSharedCard && !IsOpeningEditableInRun())
        {
            SchedulePersonalTendencySync();
        }
        else if (w == _normalArchetypeGrid)
        {
            _normalDirty = true;
            _normalEditSeq++;
            RefreshNormalSaveButtonsVisual();
        }
        RefreshArchetypeGrid(w, rules);
        RefreshSummaryIndicators();
    }

    private static string FormatMembersStrip(LobbyDetailSnapshot lobby)
    {
        if (lobby?.Members == null || lobby.Members.Count == 0) return "";
        string hostAid = NameAuth.NormalizeAccountId(lobby.HostAccountId);
        var parts = lobby.Members.Select(m =>
        {
            string tag = m.IsAi ? "[AI]" : (NameAuth.NormalizeAccountId(m.AccountId) == hostAid ? "[房主]" : "[真人]");
            return $"{tag}{m.Username}";
        });
        return "当前成员：" + string.Join("  ·  ", parts);
    }

    private static void ClearChildren(Transform parent)
    {
        if (parent == null) return;
        for (int i = parent.childCount - 1; i >= 0; i--)
        {
            UnityEngine.Object.Destroy(parent.GetChild(i).gameObject);
        }
    }

    private static TourneyStatusSnapshot ResolveCurrentTourneyStatus()
    {
        if (_latestTourneyStatus != null) return _latestTourneyStatus;
        try
        {
            _cachedTssType ??= AccessTools.TypeByName("Networking.TournamentStatusService");
            if (_cachedTssType == null) return null;
            _tssCurrentStatusProp ??= _cachedTssType.GetProperty("CurrentStatus", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            UnityEngine.Object tssObj = null;
            if (_cachedTssObj == null || !_cachedTssObj.TryGetTarget(out tssObj) || tssObj == null)
            {
                float now = Time.unscaledTime;
                if (now < _nextTssLookupTime) return null;
                _nextTssLookupTime = now + 5.0f;
                tssObj = UnityEngine.Object.FindFirstObjectByType(_cachedTssType);
                _cachedTssObj = tssObj != null ? new WeakReference<UnityEngine.Object>(tssObj) : null;
            }

            if (tssObj == null) return null;
            var dto = _tssCurrentStatusProp?.GetValue(tssObj);
            if (dto == null) return null;
            _latestTourneyStatus = ReadTourneyStatusSnapshot(dto);
            return _latestTourneyStatus;
        }
        catch
        {
            return null;
        }
    }

    private static DateTime GetServerOrUtcNow()
    {
        try
        {
            if (!_dataCurrentServerTimeChecked)
            {
                _dataCurrentServerTimeChecked = true;
                var cstType = AccessTools.TypeByName("TheBazaar.Data");
                _dataCurrentServerTimeProp = cstType?.GetProperty("CurrentServerTime", BindingFlags.Public | BindingFlags.Static);
            }
            var cstObj = _dataCurrentServerTimeProp?.GetValue(null);
            if (cstObj != null)
            {
                _serverTimeProp ??= cstObj.GetType().GetProperty("ServerTime", BindingFlags.Public | BindingFlags.Instance);
                if (_serverTimeProp != null && _serverTimeProp.GetValue(cstObj) is DateTime dt)
                {
                    return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
                }
            }
        }
        catch { }
        return DateTime.UtcNow;
    }

    private static bool TryBuildTourneyWaitBannerText(out string title, out string sub, out bool hasUrgentTimer)
    {
        title = "";
        sub = "";
        hasUrgentTimer = false;

        var status = ResolveCurrentTourneyStatus();
        bool hasRecentErr = Time.unscaledTime < _tourneyWaitErrorUntil && !string.IsNullOrEmpty(_tourneyWaitErrorNotice);

        uint runHour = 0;
        uint runDay = 0;
        try
        {
            var run = GameInspector.GetDataRun();
            if (run != null)
            {
                runHour = Convert.ToUInt32(GameInspector.GetMember(run, "Hour") ?? 0u);
                runDay = Convert.ToUInt32(GameInspector.GetMember(run, "Day") ?? 0u);
            }
        }
        catch { }

        string appState = GameInspector.GetAppStateName();
        if (status != null)
        {
            bool waitingPhase = !status.CanStartPvp
                && (status.WaitingForOtherPlayers
                    || status.WaitingForHumanDayStart
                    || runHour >= 6
                    || string.Equals(appState, "TournamentPvpChoiceState", StringComparison.Ordinal)
                    || string.Equals(status.Phase, "WaitingRoom", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(status.Phase, "DayWaiting", StringComparison.OrdinalIgnoreCase)
                    || hasRecentErr);

            if (!waitingPhase) return false;

            int active = Math.Max(status.ActivePlayers, 0);
            int ready = Math.Clamp(status.ReadyPlayers, 0, Math.Max(active, status.ReadyPlayers));
            uint day = status.CurrentDay > 0 ? status.CurrentDay : runDay;

            string countdownText = "";
            if (status.DeadlineAt.HasValue)
            {
                var utcDeadline = status.DeadlineAt.Value.Kind == DateTimeKind.Utc
                    ? status.DeadlineAt.Value
                    : status.DeadlineAt.Value.ToUniversalTime();
                var rem = utcDeadline - GetServerOrUtcNow();
                int totalSec = Math.Max(0, (int)Math.Ceiling(rem.TotalSeconds));
                hasUrgentTimer = totalSec > 0 && totalSec <= 15;
                countdownText = totalSec >= 60
                    ? $"{totalSec / 60:00}:{totalSec % 60:00}"
                    : $"{totalSec}秒";
            }

            if (status.WaitingForHumanDayStart)
            {
                title = $"等待选手同步第 {Math.Max(1u, day)} 天";
            }
            else if (runHour >= 6 || string.Equals(appState, "TournamentPvpChoiceState", StringComparison.Ordinal) || status.WaitingForOtherPlayers)
            {
                title = "等待对手到达第 6 小时";
            }
            else
            {
                title = "等待锦标赛 PvP 就位";
            }

            var parts = new List<string>(3);
            if (active > 0) parts.Add($"已就绪 {ready}/{active}");
            if (!string.IsNullOrEmpty(countdownText)) parts.Add($"倒计时 {countdownText}");
            if (!string.IsNullOrWhiteSpace(status.AssignedOpponentUsername))
            {
                parts.Add($"对手 {status.AssignedOpponentUsername}");
            }
            else if (hasRecentErr)
            {
                parts.Add("非卡顿，请稍候");
            }
            sub = parts.Count > 0 ? string.Join(" · ", parts) : "正在等待其余选手完成当前回合...";
            return true;
        }

        if (hasRecentErr)
        {
            title = "等待锦标赛 PvP 同步";
            sub = _tourneyWaitErrorNotice;
            return true;
        }

        return false;
    }
}
