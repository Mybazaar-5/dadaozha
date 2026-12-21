using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BazaarLauncher.Core;
using BazaarModSdk;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// PC 端零侵入「领域舞台表现层」独立 UGUI 模块：
/// - 0 新增 Harmony 挂点，绝不触碰原版 EncounterPicker / 槽位 / 协程 / 状态机；
/// - 仅创建 1 个独立的 ScreenSpaceOverlay 轻量 Canvas（sortingOrder 严格低于原版设置页与 Tooltip，无 GraphicRaycaster，全部节点 raycastTarget=false）；
/// - 每次切出对局（!inRun / MainMenuScene / 切服 / 登出）或对应效果消失时，立刻 100% SetActive(false) 清零隐藏，绝不残留；
/// - 5 种舞台效果全部采用纯代码程序化烘焙纹理，零外部资源依赖，暗金《大巴扎》质感：
///   1. UpperYellowFog（上半区 0%~54.5% 浓郁金黄多层飘动浓雾盲打 + 底部柔云羽化 + 顶部暗金横幅）
///   2. BlindBoxCards（低频 0.2s Camera.main 投影货架卡世界坐标，贴合盖上暗金神秘卡背：尺寸徽章 + 等阶边框 + 售价）
///   3. BoardLockedChains（手牌区边缘暗金锁链封条与解锁提示标签）
///   4. OpeningLagOverlay（进战瞬间 1 秒复古半透明「同步中 (0.0 FPS)...」倒计时小窗，到期淡出消失）
///   5. RetroSepiaFilter（四周极淡复古暖棕泛黄暗角，不遮挡中央卡牌清晰度）
/// </summary>
internal sealed class RealmStageOverlayModule : IBazaarClientMod
{
    public const string EffectUpperYellowFog = "UpperYellowFog";
    public const string EffectBlindBoxCards = "BlindBoxCards";
    public const string EffectBoardLockedChains = "BoardLockedChains";
    public const string EffectOpeningLagOverlay = "OpeningLagOverlay";
    public const string EffectRetroSepiaFilter = "RetroSepiaFilter";

    // sortingOrder = 5：位于 3D 棋盘与货架卡之上，严格低于原生设置弹窗/Tooltip、主 HUD(420)、军师(440)、F8(500) 与 Toast(560)
    private const int OverlaySortingOrder = 5;
    private const int BlindBoxPoolSize = 12;
    private const float InRunProbeIntervalSec = 0.20f;
    private const float BlindBoxAnchorScanIntervalSec = 0.20f;
    private const float PosDiffThresholdSqr = 0.25f;
    private const float LagFadeOutDurationSec = 0.18f;

    internal static RealmStageOverlayModule Instance { get; private set; }

    public ModManifest Manifest { get; } = new()
    {
        Id = "bazaar.realm.stage.overlay",
        Name = "领域舞台表现层",
        Version = BazaarLauncherPlugin.PluginVersion,
        Author = "BazaarLauncher",
        Description = "零侵入独立 UGUI 领域舞台表现层（黄雾盲打、盲盒卡背、手牌封条、开战卡顿气泡与旧时光暗角）。",
        IsBuiltIn = true,
        DefaultEnabled = true,
    };

    // ── 只读反射缓存（零全场景扫描，复用 Data.CardAndSkillLookup / CardControllerToBoardTarget）──
    private static bool _reflectionReady;
    private static PropertyInfo _dataIsInCombatProp;
    private static PropertyInfo _dataIsStorageOpenProp;
    private static PropertyInfo _dataCardAndSkillLookupProp;
    private static PropertyInfo _dataCardCtrlToBoardTargetProp;
    private static PropertyInfo _lookupCardCtrlDictProp;
    private static PropertyInfo _cardCtrlCardDataProp;
    private static PropertyInfo _cardCtrlIsVisibleProp;
    private static PropertyInfo _boardMgrInstanceProp;

    private sealed class BlindBoxAnchorScratchItem
    {
        public Component Controller;
        public string InstanceId;
        public Vector3 WorldCenter;
        public Vector3 WorldMin;
        public Vector3 WorldMax;
        public bool HasWorldBounds;
    }

    private sealed class BlindBoxCardOverlaySlot
    {
        public GameObject Root;
        public RectTransform Rect;
        public Image BorderImage;
        public Image InnerBorderImage;
        public RawImage PatternImage;
        public TextMeshProUGUI SizeBadgeText;
        public TextMeshProUGUI CenterMarkText;
        public TextMeshProUGUI TierLabelText;
        public TextMeshProUGUI PriceText;
        public Vector2 LastPos;
        public Vector2 LastSize;
        public bool HasGeometry;
        public string LastRenderedKey;
    }

    private sealed class StageOverlayTicker : MonoBehaviour
    {
        internal RealmStageOverlayModule Owner;

        private void Update()
        {
            Owner?.OnTickMainThread();
        }
    }

    private readonly NativeUguiFactory _ui = new();
    private volatile bool _moduleActive;
    private volatile bool _snapshotDirty = true;
    private ModContentSyncClient.RealmStageSnapshot _pendingSnapshot = ModContentSyncClient.RealmStageSnapshot.Empty;

    private GameObject _rootGo;
    private StageOverlayTicker _ticker;
    private Canvas _overlayCanvas;
    private RectTransform _canvasRt;
    private GameObject _canvasGo;

    // 5 层舞台 UI 节点
    private GameObject _sepiaLayerGo;
    private GameObject _yellowFogLayerGo;
    private RawImage _fogDriftA;
    private RawImage _fogDriftB;
    private RawImage _fogDriftC;
    private TextMeshProUGUI _fogBannerText;
    private string _lastFogBannerText = string.Empty;

    private GameObject _blindBoxLayerGo;
    private GameObject _blindBoxTopHintGo;
    private readonly BlindBoxCardOverlaySlot[] _blindBoxSlots = new BlindBoxCardOverlaySlot[BlindBoxPoolSize];

    private GameObject _chainsLayerGo;
    private TextMeshProUGUI _chainsBannerText;
    private string _lastChainsBannerText = string.Empty;

    private GameObject _lagOverlayGo;
    private CanvasGroup _lagCanvasGroup;
    private Image _lagProgressFill;
    private TextMeshProUGUI _lagTitleText;
    private TextMeshProUGUI _lagCountdownText;

    // 程序化纹理资源（统一追踪并在卸载时彻底 Destroy 零泄漏）
    private Texture2D _texSepiaVignette;
    private Texture2D _texYellowFogBase;
    private Texture2D _texYellowFogWisp;
    private Texture2D _texBlindBoxPattern;
    private Texture2D _texChainStrip;
    private Sprite _sprChainStrip;

    // 运行态只读追踪（纯轻量值类型与 *Scratch 临时帧缓冲）
    private bool _wasInRun;
    private bool _cachedInRun;
    private bool _lastInCombat;
    private int _lastAuthGeneration = -1;
    private float _nextInRunProbeTime;
    private float _nextBlindBoxScanTime;
    private Camera _cachedMainCam;

    // 1 秒开战卡顿气泡状态（每场战斗仅播一次，时间一到立刻淡出并隐藏）
    private bool _lagBurstPlaying;
    private bool _lagBurstConsumedForCurrentCombat;
    private float _lagBurstStartTime;
    private float _lagBurstDurationSec = 1.0f;

    private readonly List<BlindBoxAnchorScratchItem> _blindBoxAnchorsScratch = new(16);
    private readonly HashSet<int> _blindBoxSeenCompIdsScratch = new(16);

    // ── IBazaarClientMod 生命周期 ───────────────────────────────────────────

    public void OnLoad(IModContext context)
    {
        Instance = this;
        EnsureReflectionHandles();
    }

    public void OnEnable()
    {
        _moduleActive = true;
        EnsureReflectionHandles();
        _pendingSnapshot = ModContentSyncClient.CurrentRealmStage;
        _snapshotDirty = true;
        _lastAuthGeneration = NameAuth.AuthGeneration;

        ModContentSyncClient.RealmStageChanged += OnRealmStageChanged;
        SceneManager.activeSceneChanged += OnActiveSceneChanged;

        MainThreadDispatcher.Enqueue(() =>
        {
            if (!_moduleActive) return;
            EnsureTickerInstalled();
            ApplyOverlayVisibilityAndState(forceRefresh: true);
        });

        BazaarLauncherPlugin.Log?.LogInfo("[RealmStageOverlay] 独立领域舞台表现层已就绪（0 Harmony 挂点，零侵入模式）。");
    }

    public void OnDisable()
    {
        _moduleActive = false;
        ModContentSyncClient.RealmStageChanged -= OnRealmStageChanged;
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;

        _pendingSnapshot = ModContentSyncClient.RealmStageSnapshot.Empty;
        _snapshotDirty = false;
        _wasInRun = false;
        _cachedInRun = false;
        _lastInCombat = false;
        ResetLagBurstState();

        MainThreadDispatcher.Enqueue(DestroyAllUiAndTexturesOnMainThread);
    }

    public void OnUnload()
    {
        OnDisable();
        if (Instance == this) Instance = null;
    }

    private void OnRealmStageChanged(ModContentSyncClient.RealmStageSnapshot snapshot)
    {
        _pendingSnapshot = snapshot ?? ModContentSyncClient.RealmStageSnapshot.Empty;
        _snapshotDirty = true;
        if (!_moduleActive) return;
        MainThreadDispatcher.Enqueue(() =>
        {
            if (!_moduleActive) return;
            ApplyOverlayVisibilityAndState(forceRefresh: true);
        });
    }

    private void OnActiveSceneChanged(Scene prev, Scene next)
    {
        _cachedMainCam = null;
        _nextInRunProbeTime = 0f;
        _nextBlindBoxScanTime = 0f;
        _lastInCombat = false;
        ResetLagBurstState();

        string sceneName = next.name ?? string.Empty;
        if (sceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("HeroSelect", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("Login", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            _wasInRun = false;
            _cachedInRun = false;
            HideAllStageEffectsImmediate();
            ModContentSyncClient.Instance.ClearRealmStageSnapshot("scene-" + sceneName);
        }
    }

    // ── 主线程轻量驱动循环 ──────────────────────────────────────────────────

    private void OnTickMainThread()
    {
        if (!_moduleActive) return;

        float now = Time.unscaledTime;

        // 切服或重登检测：立即清空旧舞台表现层状态，防跨服/跨号残留
        int authGen = NameAuth.AuthGeneration;
        if (_lastAuthGeneration != authGen)
        {
            _lastAuthGeneration = authGen;
            ResetLagBurstState();
            HideAllStageEffectsImmediate();
            ModContentSyncClient.Instance.ClearRealmStageSnapshot("auth-changed");
            return;
        }

        // 低频 0.20s 探测是否在活跃对局内（场景切换时立即置 0 强探）
        if (now >= _nextInRunProbeTime || _snapshotDirty)
        {
            _nextInRunProbeTime = now + InRunProbeIntervalSec;
            _cachedInRun = IsInActiveRunSafe();
        }

        if (_cachedInRun != _wasInRun)
        {
            _wasInRun = _cachedInRun;
            if (!_cachedInRun)
            {
                _lastInCombat = false;
                ResetLagBurstState();
                HideAllStageEffectsImmediate();
                ModContentSyncClient.Instance.ClearRealmStageSnapshot("exit-run");
                return;
            }
            _snapshotDirty = true;
        }

        if (!_cachedInRun)
        {
            if (_canvasGo != null && _canvasGo.activeSelf)
            {
                HideAllStageEffectsImmediate();
            }
            return;
        }

        var snap = _pendingSnapshot ?? ModContentSyncClient.RealmStageSnapshot.Empty;
        if (snap.IsEmpty)
        {
            _snapshotDirty = false;
            ResetLagBurstState();
            if (_canvasGo != null && _canvasGo.activeSelf)
            {
                HideAllStageEffectsImmediate();
            }
            return;
        }

        // 若原生设置弹窗 / 模态对话框 / F8 弹窗 / 新一天过场打开，立即隐藏表现层绝不遮挡
        if (IsModalOrSettingsBlockingOverlay())
        {
            if (_canvasGo != null && _canvasGo.activeSelf)
            {
                _canvasGo.SetActive(false);
            }
            return;
        }

        EnsureOverlayCanvasBuilt();
        if (_canvasGo == null) return;

        if (_snapshotDirty || !_canvasGo.activeSelf)
        {
            ApplyOverlayVisibilityAndState(forceRefresh: false);
        }

        // 1. 黄雾多层反向缓慢飘动（仅在 UpperYellowFog 激活可见时更新 UV）
        if (_yellowFogLayerGo != null && _yellowFogLayerGo.activeSelf)
        {
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            if (_fogDriftA != null)
            {
                Rect uv = _fogDriftA.uvRect;
                uv.x = (uv.x + dt * 0.016f) % 1f;
                _fogDriftA.uvRect = uv;
            }
            if (_fogDriftB != null)
            {
                Rect uv = _fogDriftB.uvRect;
                uv.x = (uv.x - dt * 0.010f + 1f) % 1f;
                _fogDriftB.uvRect = uv;
            }
            if (_fogDriftC != null)
            {
                Rect uv = _fogDriftC.uvRect;
                uv.x = (uv.x + dt * 0.006f) % 1f;
                _fogDriftC.uvRect = uv;
            }
        }

        // 2. 进战边沿检测 & 1 秒开战卡顿气泡演出
        bool inCombat = ReadIsInCombatSafe();
        bool enteredCombatEdge = inCombat && !_lastInCombat;
        if (!inCombat && _lastInCombat)
        {
            ResetLagBurstState();
        }
        _lastInCombat = inCombat;

        bool hasLagEffect = snap.HasEffect(EffectOpeningLagOverlay);
        if (hasLagEffect)
        {
            if ((enteredCombatEdge || (inCombat && !_lagBurstConsumedForCurrentCombat && !_lagBurstPlaying))
                && !_lagBurstConsumedForCurrentCombat)
            {
                int burstMs = snap.OpeningLagBurstMs > 0 ? snap.OpeningLagBurstMs : 1000;
                _lagBurstDurationSec = Mathf.Clamp(burstMs / 1000f, 0.35f, 3.0f);
                _lagBurstStartTime = now;
                _lagBurstPlaying = true;
                _lagBurstConsumedForCurrentCombat = true;
            }
            TickOpeningLagOverlay(now);
        }
        else if (_lagOverlayGo != null && _lagOverlayGo.activeSelf)
        {
            ResetLagBurstState();
            _lagOverlayGo.SetActive(false);
        }

        // 3. 盲盒背面遮罩（仅在 BlindBoxCards 激活、非战斗、背包关闭时以 0.2s 节流投影货架卡坐标）
        bool hasBlindBox = snap.HasEffect(EffectBlindBoxCards) && snap.BlindBoxInstanceIds.Count > 0;
        if (hasBlindBox && !inCombat && !ReadIsStorageOpenSafe())
        {
            if (_blindBoxLayerGo != null && !_blindBoxLayerGo.activeSelf)
            {
                _blindBoxLayerGo.SetActive(true);
            }
            if (now >= _nextBlindBoxScanTime)
            {
                _nextBlindBoxScanTime = now + BlindBoxAnchorScanIntervalSec;
                RefreshBlindBoxOverlays(snap);
            }
        }
        else if (_blindBoxLayerGo != null && _blindBoxLayerGo.activeSelf)
        {
            HideAllBlindBoxSlots();
            _blindBoxLayerGo.SetActive(false);
        }
    }

    private void ApplyOverlayVisibilityAndState(bool forceRefresh)
    {
        _snapshotDirty = false;
        var snap = _pendingSnapshot ?? ModContentSyncClient.RealmStageSnapshot.Empty;

        if (!_cachedInRun || snap.IsEmpty || IsModalOrSettingsBlockingOverlay())
        {
            HideAllStageEffectsImmediate();
            return;
        }

        EnsureOverlayCanvasBuilt();
        if (_canvasGo == null) return;

        bool wantSepia = snap.HasEffect(EffectRetroSepiaFilter);
        bool wantFog = snap.HasEffect(EffectUpperYellowFog);
        bool wantBlindBox = snap.HasEffect(EffectBlindBoxCards) && snap.BlindBoxInstanceIds.Count > 0;
        bool wantChains = snap.HasEffect(EffectBoardLockedChains) || snap.HandLockedUntilPvp;
        bool wantLag = snap.HasEffect(EffectOpeningLagOverlay);

        bool anyEffect = wantSepia || wantFog || wantBlindBox || wantChains || wantLag;
        if (!anyEffect)
        {
            HideAllStageEffectsImmediate();
            return;
        }

        if (!_canvasGo.activeSelf) _canvasGo.SetActive(true);

        // 1. 旧时光泛黄暗角
        if (_sepiaLayerGo != null && _sepiaLayerGo.activeSelf != wantSepia)
        {
            _sepiaLayerGo.SetActive(wantSepia);
        }

        // 2. 上半区流动金黄迷雾
        if (_yellowFogLayerGo != null)
        {
            if (_yellowFogLayerGo.activeSelf != wantFog)
            {
                _yellowFogLayerGo.SetActive(wantFog);
            }
            if (wantFog && _fogBannerText != null)
            {
                string banner = !string.IsNullOrWhiteSpace(snap.StageBannerZh)
                    ? snap.StageBannerZh
                    : "黄雾弥漫 · 上半区盲打中";
                if (!string.Equals(_lastFogBannerText, banner, StringComparison.Ordinal))
                {
                    _lastFogBannerText = banner;
                    _fogBannerText.text = banner;
                }
            }
        }

        // 3. 手牌焊死暗金锁链封条
        if (_chainsLayerGo != null)
        {
            if (_chainsLayerGo.activeSelf != wantChains)
            {
                _chainsLayerGo.SetActive(wantChains);
            }
            if (wantChains && _chainsBannerText != null)
            {
                string lockBanner = !string.IsNullOrWhiteSpace(snap.HandLockedBannerZh)
                    ? snap.HandLockedBannerZh
                    : "手牌已焊死 · 完成今日对决后解锁";
                if (!string.Equals(_lastChainsBannerText, lockBanner, StringComparison.Ordinal))
                {
                    _lastChainsBannerText = lockBanner;
                    _chainsBannerText.text = lockBanner;
                }
            }
        }

        // 4. 盲盒背面遮罩（非战斗且关背包时立刻刷新）
        if (_blindBoxLayerGo != null)
        {
            bool showBlindNow = wantBlindBox && !ReadIsInCombatSafe() && !ReadIsStorageOpenSafe();
            if (_blindBoxLayerGo.activeSelf != showBlindNow)
            {
                _blindBoxLayerGo.SetActive(showBlindNow);
            }
            if (showBlindNow)
            {
                _nextBlindBoxScanTime = 0f;
                if (forceRefresh) RefreshBlindBoxOverlays(snap);
            }
            else
            {
                HideAllBlindBoxSlots();
            }
        }

        // 5. 开战卡顿气泡（非激活期立刻关闭）
        if (!wantLag && _lagOverlayGo != null && _lagOverlayGo.activeSelf)
        {
            ResetLagBurstState();
            _lagOverlayGo.SetActive(false);
        }
    }

    private void TickOpeningLagOverlay(float now)
    {
        if (_lagOverlayGo == null) return;
        if (!_lagBurstPlaying)
        {
            if (_lagOverlayGo.activeSelf) _lagOverlayGo.SetActive(false);
            return;
        }

        float elapsed = now - _lagBurstStartTime;
        float totalWithFade = _lagBurstDurationSec + LagFadeOutDurationSec;
        if (elapsed >= totalWithFade)
        {
            _lagBurstPlaying = false;
            if (_lagOverlayGo.activeSelf) _lagOverlayGo.SetActive(false);
            return;
        }

        if (!_lagOverlayGo.activeSelf) _lagOverlayGo.SetActive(true);

        float remain = Mathf.Max(0f, _lagBurstDurationSec - elapsed);
        float fill = _lagBurstDurationSec > 0.01f ? Mathf.Clamp01(remain / _lagBurstDurationSec) : 0f;
        if (_lagProgressFill != null)
        {
            _lagProgressFill.fillAmount = fill;
        }
        if (_lagCountdownText != null)
        {
            _lagCountdownText.text = remain > 0.01f ? $"{remain:0.0}s" : "0.0s";
        }
        if (_lagCanvasGroup != null)
        {
            if (elapsed <= _lagBurstDurationSec)
            {
                _lagCanvasGroup.alpha = 1f;
            }
            else
            {
                float fadeT = Mathf.Clamp01((elapsed - _lagBurstDurationSec) / LagFadeOutDurationSec);
                _lagCanvasGroup.alpha = 1f - fadeT;
            }
        }
    }

    private void ResetLagBurstState()
    {
        _lagBurstPlaying = false;
        _lagBurstConsumedForCurrentCombat = false;
        _lagBurstStartTime = 0f;
        if (_lagCanvasGroup != null) _lagCanvasGroup.alpha = 1f;
        if (_lagOverlayGo != null && _lagOverlayGo.activeSelf) _lagOverlayGo.SetActive(false);
    }

    private void HideAllStageEffectsImmediate()
    {
        HideAllBlindBoxSlots();
        if (_sepiaLayerGo != null && _sepiaLayerGo.activeSelf) _sepiaLayerGo.SetActive(false);
        if (_yellowFogLayerGo != null && _yellowFogLayerGo.activeSelf) _yellowFogLayerGo.SetActive(false);
        if (_blindBoxLayerGo != null && _blindBoxLayerGo.activeSelf) _blindBoxLayerGo.SetActive(false);
        if (_chainsLayerGo != null && _chainsLayerGo.activeSelf) _chainsLayerGo.SetActive(false);
        if (_lagOverlayGo != null && _lagOverlayGo.activeSelf) _lagOverlayGo.SetActive(false);
        if (_canvasGo != null && _canvasGo.activeSelf) _canvasGo.SetActive(false);
    }

    // ── 盲盒货架卡世界坐标投影（0.2s 低频，零全场景扫描）────────────────────

    private void RefreshBlindBoxOverlays(ModContentSyncClient.RealmStageSnapshot snap)
    {
        if (snap == null || snap.BlindBoxInstanceIds.Count == 0 || _canvasRt == null)
        {
            HideAllBlindBoxSlots();
            return;
        }

        Camera cam = GetMainCameraSafe();
        if (cam == null)
        {
            HideAllBlindBoxSlots();
            return;
        }

        CollectBlindBoxCardAnchors(snap);

        if (_blindBoxTopHintGo != null)
        {
            bool showHint = snap.BlindBoxInstanceIds.Count > 0;
            if (_blindBoxTopHintGo.activeSelf != showHint)
            {
                _blindBoxTopHintGo.SetActive(showHint);
            }
        }

        int used = 0;
        for (int i = 0; i < _blindBoxAnchorsScratch.Count && used < BlindBoxPoolSize; i++)
        {
            var anchor = _blindBoxAnchorsScratch[i];
            if (anchor.Controller == null || !anchor.Controller.gameObject.activeInHierarchy) continue;
            if (!TryProjectWorldToCanvas(cam, anchor.WorldCenter, out Vector2 centerPt)) continue;

            snap.TryGetBlindBoxHint(anchor.InstanceId, out var hint);
            string sizeToken = hint?.Size ?? "Medium";
            string tierToken = hint?.Tier ?? "Bronze";
            int buyPrice = hint?.BuyPrice ?? 0;

            Vector2 cardSizePx = ComputeBlindBoxCardCanvasSize(cam, anchor, sizeToken);
            BindBlindBoxSlot(used, anchor.InstanceId, centerPt, cardSizePx, sizeToken, tierToken, buyPrice);
            used++;
        }

        for (int i = used; i < BlindBoxPoolSize; i++)
        {
            var slot = _blindBoxSlots[i];
            if (slot?.Root != null && slot.Root.activeSelf)
            {
                slot.Root.SetActive(false);
            }
        }
    }

    private Vector2 ComputeBlindBoxCardCanvasSize(Camera cam, BlindBoxAnchorScratchItem anchor, string sizeToken)
    {
        float fallbackW = sizeToken switch
        {
            "Small" => 116f,
            "Large" => 318f,
            _ => 216f,
        };
        const float fallbackH = 228f;

        if (anchor.HasWorldBounds
            && TryProjectWorldToCanvas(cam, anchor.WorldMin, out Vector2 pMin)
            && TryProjectWorldToCanvas(cam, anchor.WorldMax, out Vector2 pMax))
        {
            float projW = Mathf.Abs(pMax.x - pMin.x);
            float projH = Mathf.Abs(pMax.y - pMin.y);
            if (projW >= 56f && projW <= 560f && projH >= 80f && projH <= 460f)
            {
                // 略外扩 6% 完整盖住卡面艺术图与原版边框边缘，绝不露底
                return new Vector2(projW * 1.06f, projH * 1.06f);
            }
        }
        return new Vector2(fallbackW, fallbackH);
    }

    private void BindBlindBoxSlot(
        int slotIndex,
        string instanceId,
        Vector2 centerPos,
        Vector2 sizePx,
        string sizeToken,
        string tierToken,
        int buyPrice)
    {
        var slot = _blindBoxSlots[slotIndex];
        if (slot?.Root == null || slot.Rect == null) return;

        if (!slot.HasGeometry
            || (slot.LastPos - centerPos).sqrMagnitude > PosDiffThresholdSqr
            || (slot.LastSize - sizePx).sqrMagnitude > PosDiffThresholdSqr)
        {
            slot.Rect.anchoredPosition = centerPos;
            slot.Rect.sizeDelta = sizePx;
            slot.LastPos = centerPos;
            slot.LastSize = sizePx;
            slot.HasGeometry = true;
        }

        string renderKey = $"{instanceId}|{sizeToken}|{tierToken}|{buyPrice}";
        if (!string.Equals(slot.LastRenderedKey, renderKey, StringComparison.Ordinal))
        {
            slot.LastRenderedKey = renderKey;
            int tierIndex = TierTokenToIndex(tierToken);
            Color tierColor = BazaarNativeSkin.GetTierColor(tierIndex);

            if (slot.BorderImage != null) slot.BorderImage.color = tierColor;
            if (slot.InnerBorderImage != null)
            {
                slot.InnerBorderImage.color = new Color(tierColor.r, tierColor.g, tierColor.b, 0.46f);
            }

            if (slot.SizeBadgeText != null)
            {
                slot.SizeBadgeText.text = sizeToken switch
                {
                    "Small" => "1格 · 小",
                    "Large" => "3格 · 大",
                    _ => "2格 · 中",
                };
            }

            if (slot.CenterMarkText != null)
            {
                slot.CenterMarkText.color = tierColor;
                slot.CenterMarkText.fontSize = string.Equals(sizeToken, "Small", StringComparison.OrdinalIgnoreCase) ? 44f : 56f;
            }

            if (slot.TierLabelText != null)
            {
                string tierZh = tierToken switch
                {
                    "Silver" => "白银盲盒",
                    "Gold" => "黄金盲盒",
                    "Diamond" => "钻石盲盒",
                    "Legendary" => "传奇盲盒",
                    _ => "青铜盲盒",
                };
                slot.TierLabelText.text = tierZh;
                slot.TierLabelText.color = tierColor;
            }

            if (slot.PriceText != null)
            {
                slot.PriceText.text = buyPrice > 0 ? $"{buyPrice} 金币" : "点击购入";
            }
        }

        if (!slot.Root.activeSelf) slot.Root.SetActive(true);
    }

    private void HideAllBlindBoxSlots()
    {
        if (_blindBoxTopHintGo != null && _blindBoxTopHintGo.activeSelf)
        {
            _blindBoxTopHintGo.SetActive(false);
        }
        for (int i = 0; i < BlindBoxPoolSize; i++)
        {
            var slot = _blindBoxSlots[i];
            if (slot?.Root != null && slot.Root.activeSelf)
            {
                slot.Root.SetActive(false);
            }
        }
    }

    private void CollectBlindBoxCardAnchors(ModContentSyncClient.RealmStageSnapshot snap)
    {
        _blindBoxAnchorsScratch.Clear();
        _blindBoxSeenCompIdsScratch.Clear();

        try
        {
            object lookup = _dataCardAndSkillLookupProp?.GetValue(null);
            if (lookup != null && _lookupCardCtrlDictProp?.GetValue(lookup) is IDictionary dict)
            {
                foreach (DictionaryEntry kv in dict)
                {
                    TryCollectBlindBoxController(kv.Value, kv.Key, snap);
                }
            }

            if (_dataCardCtrlToBoardTargetProp?.GetValue(null) is IDictionary map)
            {
                foreach (DictionaryEntry kv in map)
                {
                    TryCollectBlindBoxController(kv.Key, null, snap);
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("RealmStageOverlay.CollectBlindBoxCardAnchors", ex);
        }
    }

    private void TryCollectBlindBoxController(object ctrlObj, object fallbackCardObj, ModContentSyncClient.RealmStageSnapshot snap)
    {
        if (ctrlObj is not Component comp || comp == null || !comp.gameObject.activeInHierarchy) return;
        int compId = comp.GetInstanceID();
        if (!_blindBoxSeenCompIdsScratch.Add(compId)) return;

        try
        {
            if (_cardCtrlIsVisibleProp != null && _cardCtrlIsVisibleProp.GetValue(comp) is bool vis && !vis)
            {
                return;
            }
        }
        catch { }

        object cardData = ReadCardControllerCardData(ctrlObj) ?? fallbackCardObj;
        if (cardData == null) return;

        string instId = GameInspector.GetMember(cardData, "InstanceId")?.ToString()?.Trim();
        if (string.IsNullOrEmpty(instId) || !snap.IsBlindBoxInstance(instId)) return;

        Vector3 center = comp.transform.position;
        Vector3 min = center;
        Vector3 max = center;
        bool hasBounds = false;

        try
        {
            var renderers = comp.GetComponentsInChildren<Renderer>(includeInactive: false);
            if (renderers != null && renderers.Length > 0)
            {
                Bounds combined = default;
                bool initialized = false;
                for (int i = 0; i < renderers.Length; i++)
                {
                    var r = renderers[i];
                    if (r == null || !r.enabled) continue;
                    // 跳过粒子等超大 VFX 包围盒，仅贴合卡面网格/精灵本体
                    if (r is ParticleSystemRenderer) continue;
                    var b = r.bounds;
                    if (b.size.sqrMagnitude < 0.0001f || b.size.x > 12f || b.size.y > 12f) continue;
                    if (!initialized)
                    {
                        combined = b;
                        initialized = true;
                    }
                    else
                    {
                        combined.Encapsulate(b);
                    }
                }
                if (initialized)
                {
                    center = combined.center;
                    min = combined.min;
                    max = combined.max;
                    hasBounds = true;
                }
            }
        }
        catch { }

        _blindBoxAnchorsScratch.Add(new BlindBoxAnchorScratchItem
        {
            Controller = comp,
            InstanceId = instId,
            WorldCenter = center,
            WorldMin = min,
            WorldMax = max,
            HasWorldBounds = hasBounds,
        });
    }

    // ── 独立 UGUI Canvas 与 5 层舞台 UI 构建 ────────────────────────────────

    private void EnsureTickerInstalled()
    {
        if (_rootGo != null) return;
        _rootGo = new GameObject("BazaarRealmStageOverlayHost");
        UnityEngine.Object.DontDestroyOnLoad(_rootGo);
        _ticker = _rootGo.AddComponent<StageOverlayTicker>();
        _ticker.Owner = this;
    }

    private void EnsureOverlayCanvasBuilt()
    {
        EnsureTickerInstalled();
        if (_canvasGo != null) return;

        _ui.EnsureInitialized();
        BazaarNativeSkin.EnsureInitialized();
        EnsureProceduralTexturesBaked();

        _canvasGo = new GameObject("BazaarRealmStageOverlayCanvas", typeof(RectTransform));
        _canvasGo.transform.SetParent(_rootGo.transform, worldPositionStays: false);

        _overlayCanvas = _canvasGo.AddComponent<Canvas>();
        _overlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _overlayCanvas.sortingOrder = OverlaySortingOrder;
        _overlayCanvas.pixelPerfect = false;

        var scaler = _canvasGo.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        // 刻意不添加 GraphicRaycaster：整套舞台表现层 100% 透传鼠标悬停、拖拽与点击！
        _canvasRt = (RectTransform)_canvasGo.transform;

        BuildSepiaVignetteLayer(_canvasGo.transform);
        BuildUpperYellowFogLayer(_canvasGo.transform);
        BuildBlindBoxLayer(_canvasGo.transform);
        BuildBoardLockedChainsLayer(_canvasGo.transform);
        BuildOpeningLagOverlayLayer(_canvasGo.transform);

        HideAllStageEffectsImmediate();
    }

    private void BuildSepiaVignetteLayer(Transform parent)
    {
        _sepiaLayerGo = new GameObject("RetroSepiaVignette", typeof(RectTransform));
        _sepiaLayerGo.transform.SetParent(parent, worldPositionStays: false);
        StretchFull((RectTransform)_sepiaLayerGo.transform);

        var img = _sepiaLayerGo.AddComponent<RawImage>();
        img.texture = _texSepiaVignette;
        img.color = Color.white;
        img.raycastTarget = false;
        _sepiaLayerGo.SetActive(false);
    }

    private void BuildUpperYellowFogLayer(Transform parent)
    {
        _yellowFogLayerGo = new GameObject("UpperYellowFogLayer", typeof(RectTransform));
        _yellowFogLayerGo.transform.SetParent(parent, worldPositionStays: false);
        StretchFull((RectTransform)_yellowFogLayerGo.transform);

        // 主浓雾幕：覆盖屏幕上 0% ~ 54.5% 高度（anchorMin.y = 0.455, anchorMax.y = 1.0），浓郁金黄盲打遮蔽 + 底部柔和云浪羽化
        var baseFogGo = new GameObject("YellowFogBase", typeof(RectTransform));
        baseFogGo.transform.SetParent(_yellowFogLayerGo.transform, worldPositionStays: false);
        var baseRt = (RectTransform)baseFogGo.transform;
        baseRt.anchorMin = new Vector2(0f, 0.455f);
        baseRt.anchorMax = new Vector2(1f, 1f);
        baseRt.offsetMin = Vector2.zero;
        baseRt.offsetMax = Vector2.zero;
        var baseImg = baseFogGo.AddComponent<RawImage>();
        baseImg.texture = _texYellowFogBase;
        baseImg.color = Color.white;
        baseImg.raycastTarget = false;

        // 流动云岚层 1（向右慢飘：厚重亮金浓雾云团）
        var driftAGo = new GameObject("YellowFogDriftA", typeof(RectTransform));
        driftAGo.transform.SetParent(_yellowFogLayerGo.transform, worldPositionStays: false);
        var driftARt = (RectTransform)driftAGo.transform;
        driftARt.anchorMin = new Vector2(0f, 0.46f);
        driftARt.anchorMax = new Vector2(1f, 1f);
        driftARt.offsetMin = Vector2.zero;
        driftARt.offsetMax = Vector2.zero;
        _fogDriftA = driftAGo.AddComponent<RawImage>();
        _fogDriftA.texture = _texYellowFogWisp;
        _fogDriftA.color = new Color(1.00f, 0.88f, 0.34f, 0.58f);
        _fogDriftA.uvRect = new Rect(0f, 0f, 1.55f, 1f);
        _fogDriftA.raycastTarget = false;

        // 流动云岚层 2（向左慢飘：浓郁金琥珀翻涌雾浪，增强厚重立体遮蔽）
        var driftBGo = new GameObject("YellowFogDriftB", typeof(RectTransform));
        driftBGo.transform.SetParent(_yellowFogLayerGo.transform, worldPositionStays: false);
        var driftBRt = (RectTransform)driftBGo.transform;
        driftBRt.anchorMin = new Vector2(0f, 0.47f);
        driftBRt.anchorMax = new Vector2(1f, 1f);
        driftBRt.offsetMin = Vector2.zero;
        driftBRt.offsetMax = Vector2.zero;
        _fogDriftB = driftBGo.AddComponent<RawImage>();
        _fogDriftB.texture = _texYellowFogWisp;
        _fogDriftB.color = new Color(0.92f, 0.67f, 0.12f, 0.52f);
        _fogDriftB.uvRect = new Rect(0.37f, 0f, 2.15f, 1f);
        _fogDriftB.raycastTarget = false;

        // 流动云岚层 3（极慢向右飘移：宽幅暖金雾霭光带，营造朦胧大气纵深）
        var driftCGo = new GameObject("YellowFogDriftC", typeof(RectTransform));
        driftCGo.transform.SetParent(_yellowFogLayerGo.transform, worldPositionStays: false);
        var driftCRt = (RectTransform)driftCGo.transform;
        driftCRt.anchorMin = new Vector2(0f, 0.465f);
        driftCRt.anchorMax = new Vector2(1f, 1f);
        driftCRt.offsetMin = Vector2.zero;
        driftCRt.offsetMax = Vector2.zero;
        _fogDriftC = driftCGo.AddComponent<RawImage>();
        _fogDriftC.texture = _texYellowFogWisp;
        _fogDriftC.color = new Color(1.00f, 0.92f, 0.48f, 0.34f);
        _fogDriftC.uvRect = new Rect(0.19f, 0f, 1.15f, 1f);
        _fogDriftC.raycastTarget = false;

        // 顶部高对比暗金横幅（严格压在全部浓雾层之上，保证文案清晰可读）
        var bannerGo = CreateDarkGoldBanner(
            "YellowFogBanner",
            _yellowFogLayerGo.transform,
            anchorMin: new Vector2(0.5f, 1f),
            anchorMax: new Vector2(0.5f, 1f),
            pivot: new Vector2(0.5f, 1f),
            anchoredPos: new Vector2(0f, -14f),
            size: new Vector2(420f, 38f),
            defaultText: "黄雾弥漫 · 上半区盲打中",
            fontSize: 18f,
            out _fogBannerText);
        bannerGo.SetActive(true);

        _yellowFogLayerGo.SetActive(false);
    }

    private void BuildBlindBoxLayer(Transform parent)
    {
        _blindBoxLayerGo = new GameObject("BlindBoxCardsLayer", typeof(RectTransform));
        _blindBoxLayerGo.transform.SetParent(parent, worldPositionStays: false);
        StretchFull((RectTransform)_blindBoxLayerGo.transform);

        _blindBoxTopHintGo = CreateDarkGoldBanner(
            "BlindBoxTopHint",
            _blindBoxLayerGo.transform,
            anchorMin: new Vector2(0.5f, 1f),
            anchorMax: new Vector2(0.5f, 1f),
            pivot: new Vector2(0.5f, 1f),
            anchoredPos: new Vector2(0f, -58f),
            size: new Vector2(460f, 34f),
            defaultText: "盲盒商店 · 仅见尺寸与品阶，买下后翻正揭晓",
            fontSize: 16f,
            out _);
        _blindBoxTopHintGo.SetActive(false);

        for (int i = 0; i < BlindBoxPoolSize; i++)
        {
            _blindBoxSlots[i] = BuildBlindBoxSlot($"BlindBoxCardBack_{i}", _blindBoxLayerGo.transform);
        }

        _blindBoxLayerGo.SetActive(false);
    }

    private BlindBoxCardOverlaySlot BuildBlindBoxSlot(string name, Transform parent)
    {
        var root = new GameObject(name, typeof(RectTransform));
        root.transform.SetParent(parent, worldPositionStays: false);
        var rt = (RectTransform)root.transform;
        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.sizeDelta = new Vector2(200f, 228f);

        // 暗金神秘卡背纹样底图
        var patternGo = new GameObject("CardBackPattern", typeof(RectTransform));
        patternGo.transform.SetParent(root.transform, worldPositionStays: false);
        StretchFull((RectTransform)patternGo.transform);
        var patternImg = patternGo.AddComponent<RawImage>();
        patternImg.texture = _texBlindBoxPattern;
        patternImg.color = Color.white;
        patternImg.raycastTarget = false;

        // 外圈等阶金属边框
        var borderGo = new GameObject("TierOuterBorder", typeof(RectTransform));
        borderGo.transform.SetParent(root.transform, worldPositionStays: false);
        StretchFull((RectTransform)borderGo.transform);
        var borderImg = borderGo.AddComponent<Image>();
        borderImg.sprite = BazaarNativeSkin.GoldEdgeSprite ?? BazaarNativeSkin.PanelFrameSprite;
        borderImg.type = Image.Type.Sliced;
        borderImg.color = BazaarNativeSkin.ColAccentGold;
        borderImg.raycastTarget = false;

        // 内圈细金描边
        var innerGo = new GameObject("TierInnerBorder", typeof(RectTransform));
        innerGo.transform.SetParent(root.transform, worldPositionStays: false);
        var innerRt = (RectTransform)innerGo.transform;
        innerRt.anchorMin = Vector2.zero;
        innerRt.anchorMax = Vector2.one;
        innerRt.offsetMin = new Vector2(8f, 8f);
        innerRt.offsetMax = new Vector2(-8f, -8f);
        var innerImg = innerGo.AddComponent<Image>();
        innerImg.sprite = BazaarNativeSkin.GoldEdgeSprite ?? BazaarNativeSkin.PanelFrameSprite;
        innerImg.type = Image.Type.Sliced;
        innerImg.color = new Color(0.86f, 0.66f, 0.30f, 0.46f);
        innerImg.raycastTarget = false;

        // 顶部尺寸徽章胶囊
        var sizePillGo = new GameObject("SizeBadge", typeof(RectTransform));
        sizePillGo.transform.SetParent(root.transform, worldPositionStays: false);
        var sizePillRt = (RectTransform)sizePillGo.transform;
        sizePillRt.anchorMin = new Vector2(0.08f, 1f);
        sizePillRt.anchorMax = new Vector2(0.92f, 1f);
        sizePillRt.pivot = new Vector2(0.5f, 1f);
        sizePillRt.anchoredPosition = new Vector2(0f, -12f);
        sizePillRt.sizeDelta = new Vector2(0f, 26f);
        var sizePillBg = sizePillGo.AddComponent<Image>();
        sizePillBg.sprite = BazaarNativeSkin.LeatherTintableSprite;
        sizePillBg.type = Image.Type.Sliced;
        sizePillBg.color = new Color(0.09f, 0.06f, 0.04f, 0.92f);
        sizePillBg.raycastTarget = false;

        var sizeTxt = _ui.CreateText(
            "SizeText",
            sizePillGo.transform,
            "2格 · 中",
            14f,
            BazaarNativeSkin.ColInkBright,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        StretchFull(sizeTxt.rectTransform);

        // 中央神秘问号纹章
        var markTxt = _ui.CreateText(
            "MysteryMark",
            root.transform,
            "？",
            52f,
            BazaarNativeSkin.ColAccentGold,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        var markRt = markTxt.rectTransform;
        markRt.anchorMin = new Vector2(0f, 0.42f);
        markRt.anchorMax = new Vector2(1f, 0.78f);
        markRt.offsetMin = Vector2.zero;
        markRt.offsetMax = Vector2.zero;

        // 中下等阶标签
        var tierTxt = _ui.CreateText(
            "TierLabel",
            root.transform,
            "青铜盲盒",
            15f,
            BazaarNativeSkin.ColAccentGold,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        var tierRt = tierTxt.rectTransform;
        tierRt.anchorMin = new Vector2(0.06f, 0.24f);
        tierRt.anchorMax = new Vector2(0.94f, 0.42f);
        tierRt.offsetMin = Vector2.zero;
        tierRt.offsetMax = Vector2.zero;

        // 底部售价胶囊
        var pricePillGo = new GameObject("PriceBadge", typeof(RectTransform));
        pricePillGo.transform.SetParent(root.transform, worldPositionStays: false);
        var pricePillRt = (RectTransform)pricePillGo.transform;
        pricePillRt.anchorMin = new Vector2(0.10f, 0f);
        pricePillRt.anchorMax = new Vector2(0.90f, 0f);
        pricePillRt.pivot = new Vector2(0.5f, 0f);
        pricePillRt.anchoredPosition = new Vector2(0f, 12f);
        pricePillRt.sizeDelta = new Vector2(0f, 28f);
        var pricePillBg = pricePillGo.AddComponent<Image>();
        pricePillBg.sprite = BazaarNativeSkin.LeatherTintableSprite;
        pricePillBg.type = Image.Type.Sliced;
        pricePillBg.color = new Color(0.14f, 0.09f, 0.04f, 0.94f);
        pricePillBg.raycastTarget = false;

        var priceTxt = _ui.CreateText(
            "PriceText",
            pricePillGo.transform,
            "点击购入",
            15f,
            new Color(1.00f, 0.85f, 0.36f, 1f),
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        StretchFull(priceTxt.rectTransform);

        root.SetActive(false);
        return new BlindBoxCardOverlaySlot
        {
            Root = root,
            Rect = rt,
            BorderImage = borderImg,
            InnerBorderImage = innerImg,
            PatternImage = patternImg,
            SizeBadgeText = sizeTxt,
            CenterMarkText = markTxt,
            TierLabelText = tierTxt,
            PriceText = priceTxt,
        };
    }

    private void BuildBoardLockedChainsLayer(Transform parent)
    {
        _chainsLayerGo = new GameObject("BoardLockedChainsLayer", typeof(RectTransform));
        _chainsLayerGo.transform.SetParent(parent, worldPositionStays: false);
        StretchFull((RectTransform)_chainsLayerGo.transform);

        // 手牌区下缘精致暗金锁链细条（平铺链环纹理，不遮挡卡面关键数值）
        var stripGo = new GameObject("ChainStrip", typeof(RectTransform));
        stripGo.transform.SetParent(_chainsLayerGo.transform, worldPositionStays: false);
        var stripRt = (RectTransform)stripGo.transform;
        stripRt.anchorMin = new Vector2(0.15f, 0.036f);
        stripRt.anchorMax = new Vector2(0.85f, 0.036f);
        stripRt.pivot = new Vector2(0.5f, 0.5f);
        stripRt.anchoredPosition = Vector2.zero;
        stripRt.sizeDelta = new Vector2(0f, 18f);

        var stripImg = stripGo.AddComponent<Image>();
        stripImg.sprite = _sprChainStrip;
        stripImg.type = Image.Type.Tiled;
        stripImg.color = new Color(0.95f, 0.82f, 0.52f, 0.86f);
        stripImg.raycastTarget = false;

        // 居中暗金封条标签
        CreateDarkGoldBanner(
            "HandLockedBanner",
            _chainsLayerGo.transform,
            anchorMin: new Vector2(0.5f, 0.036f),
            anchorMax: new Vector2(0.5f, 0.036f),
            pivot: new Vector2(0.5f, 0.5f),
            anchoredPos: Vector2.zero,
            size: new Vector2(430f, 34f),
            defaultText: "手牌已焊死 · 完成今日对决后解锁",
            fontSize: 16f,
            out _chainsBannerText);

        _chainsLayerGo.SetActive(false);
    }

    private void BuildOpeningLagOverlayLayer(Transform parent)
    {
        _lagOverlayGo = new GameObject("OpeningLagOverlay", typeof(RectTransform));
        _lagOverlayGo.transform.SetParent(parent, worldPositionStays: false);
        var rt = (RectTransform)_lagOverlayGo.transform;
        rt.anchorMin = new Vector2(0.5f, 0.74f);
        rt.anchorMax = new Vector2(0.5f, 0.74f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(340f, 76f);

        _lagCanvasGroup = _lagOverlayGo.AddComponent<CanvasGroup>();
        _lagCanvasGroup.alpha = 1f;
        _lagCanvasGroup.blocksRaycasts = false;
        _lagCanvasGroup.interactable = false;

        var bg = _lagOverlayGo.AddComponent<Image>();
        bg.sprite = BazaarNativeSkin.LeatherTintableSprite;
        bg.type = Image.Type.Sliced;
        bg.color = new Color(0.10f, 0.07f, 0.05f, 0.88f);
        bg.raycastTarget = false;

        var frameGo = new GameObject("Frame", typeof(RectTransform));
        frameGo.transform.SetParent(_lagOverlayGo.transform, worldPositionStays: false);
        StretchFull((RectTransform)frameGo.transform);
        var frameImg = frameGo.AddComponent<Image>();
        frameImg.sprite = BazaarNativeSkin.GoldEdgeSprite ?? BazaarNativeSkin.PanelFrameSprite;
        frameImg.type = Image.Type.Sliced;
        frameImg.color = new Color(0.88f, 0.68f, 0.30f, 0.90f);
        frameImg.raycastTarget = false;

        _lagTitleText = _ui.CreateText(
            "LagTitle",
            _lagOverlayGo.transform,
            "同步中 (0.0 FPS)...",
            18f,
            BazaarNativeSkin.ColInkBright,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: false,
            raycastTarget: false);
        var titleRt = _lagTitleText.rectTransform;
        titleRt.anchorMin = new Vector2(0f, 0.44f);
        titleRt.anchorMax = new Vector2(0.75f, 0.92f);
        titleRt.offsetMin = new Vector2(18f, 0f);
        titleRt.offsetMax = new Vector2(-4f, -4f);

        _lagCountdownText = _ui.CreateText(
            "LagCountdown",
            _lagOverlayGo.transform,
            "1.0s",
            16f,
            BazaarNativeSkin.ColAccentGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineRight,
            wrap: false,
            raycastTarget: false);
        var cdRt = _lagCountdownText.rectTransform;
        cdRt.anchorMin = new Vector2(0.72f, 0.44f);
        cdRt.anchorMax = new Vector2(1f, 0.92f);
        cdRt.offsetMin = new Vector2(4f, 0f);
        cdRt.offsetMax = new Vector2(-18f, -4f);

        // 复古倒计时进度条底槽
        var barBgGo = new GameObject("ProgressTrack", typeof(RectTransform));
        barBgGo.transform.SetParent(_lagOverlayGo.transform, worldPositionStays: false);
        var barBgRt = (RectTransform)barBgGo.transform;
        barBgRt.anchorMin = new Vector2(0f, 0.16f);
        barBgRt.anchorMax = new Vector2(1f, 0.34f);
        barBgRt.offsetMin = new Vector2(18f, 0f);
        barBgRt.offsetMax = new Vector2(-18f, 0f);
        var barBgImg = barBgGo.AddComponent<Image>();
        barBgImg.color = new Color(0.05f, 0.03f, 0.02f, 0.92f);
        barBgImg.raycastTarget = false;

        var barFillGo = new GameObject("ProgressFill", typeof(RectTransform));
        barFillGo.transform.SetParent(barBgGo.transform, worldPositionStays: false);
        StretchFull((RectTransform)barFillGo.transform);
        _lagProgressFill = barFillGo.AddComponent<Image>();
        _lagProgressFill.sprite = BazaarNativeSkin.LeatherTintableSprite;
        _lagProgressFill.type = Image.Type.Filled;
        _lagProgressFill.fillMethod = Image.FillMethod.Horizontal;
        _lagProgressFill.fillOrigin = (int)Image.OriginHorizontal.Left;
        _lagProgressFill.fillAmount = 1f;
        _lagProgressFill.color = new Color(0.92f, 0.72f, 0.28f, 0.95f);
        _lagProgressFill.raycastTarget = false;

        _lagOverlayGo.SetActive(false);
    }

    private GameObject CreateDarkGoldBanner(
        string name,
        Transform parent,
        Vector2 anchorMin,
        Vector2 anchorMax,
        Vector2 pivot,
        Vector2 anchoredPos,
        Vector2 size,
        string defaultText,
        float fontSize,
        out TextMeshProUGUI label)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = (RectTransform)go.transform;
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = pivot;
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = size;

        var bg = go.AddComponent<Image>();
        bg.sprite = BazaarNativeSkin.LeatherTintableSprite;
        bg.type = Image.Type.Sliced;
        bg.color = new Color(0.10f, 0.07f, 0.04f, 0.92f);
        bg.raycastTarget = false;

        var edgeGo = new GameObject("GoldBorder", typeof(RectTransform));
        edgeGo.transform.SetParent(go.transform, worldPositionStays: false);
        StretchFull((RectTransform)edgeGo.transform);
        var edge = edgeGo.AddComponent<Image>();
        edge.sprite = BazaarNativeSkin.GoldEdgeSprite ?? BazaarNativeSkin.PanelFrameSprite;
        edge.type = Image.Type.Sliced;
        edge.color = new Color(0.94f, 0.74f, 0.30f, 0.94f);
        edge.raycastTarget = false;

        label = _ui.CreateText(
            "Label",
            go.transform,
            defaultText,
            fontSize,
            BazaarNativeSkin.ColInkBright,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        var lrt = label.rectTransform;
        lrt.anchorMin = Vector2.zero;
        lrt.anchorMax = Vector2.one;
        lrt.offsetMin = new Vector2(12f, 2f);
        lrt.offsetMax = new Vector2(-12f, -2f);
        return go;
    }

    private static void StretchFull(RectTransform rt)
    {
        if (rt == null) return;
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }

    // ── 纯代码程序化纹理烘焙（零外部资源依赖）──────────────────────────────

    private void EnsureProceduralTexturesBaked()
    {
        if (_texSepiaVignette == null) _texSepiaVignette = BakeSepiaVignetteTexture();
        if (_texYellowFogBase == null) _texYellowFogBase = BakeUpperYellowFogBaseTexture();
        if (_texYellowFogWisp == null) _texYellowFogWisp = BakeYellowFogWispTexture();
        if (_texBlindBoxPattern == null) _texBlindBoxPattern = BakeBlindBoxPatternTexture();
        if (_texChainStrip == null)
        {
            _texChainStrip = BakeChainStripTexture();
            _sprChainStrip = Sprite.Create(
                _texChainStrip,
                new Rect(0f, 0f, _texChainStrip.width, _texChainStrip.height),
                new Vector2(0.5f, 0.5f),
                100f);
            _sprChainStrip.hideFlags = HideFlags.DontUnloadUnusedAsset;
        }
    }

    /// <summary>烘焙四周极淡复古暖棕暗角纹理（中心 100% 透明不遮挡卡牌清晰度）。</summary>
    private static Texture2D BakeSepiaVignetteTexture()
    {
        const int w = 256;
        const int h = 256;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.DontUnloadUnusedAsset,
        };
        var pixels = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            float ny = (y / (float)(h - 1)) * 2f - 1f;
            for (int x = 0; x < w; x++)
            {
                float nx = (x / (float)(w - 1)) * 2f - 1f;
                // 略扁椭圆，优先保持中央卡排区域通透清晰
                float dist = Mathf.Sqrt(nx * nx * 0.85f + ny * ny * 1.05f);
                float edge = SmoothStep01(0.62f, 1.32f, dist);
                float alpha = edge * edge * 0.42f;
                byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 255f), 0, 255);
                // 复古羊皮纸暖棕暗角
                pixels[y * w + x] = new Color32(94, 62, 24, a);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    /// <summary>
    /// 烘焙高饱和浓郁金黄浓雾底幕纹理（0%~54.5% 上半区）：
    /// - 饱满金琥珀/姜黄主色（RGB 218..255, 155..220, 24..72），告别发灰发淡，真正笼罩上半区对手/商店/事件；
    /// - 主体浓度达 0.965，中心战斗焦点仅微降至 ~0.86，既保持浓厚盲打朦胧感，又让强烈战斗闪光与伤害数字隐约透出；
    /// - 底部 y=0..0.16 采用柔和云浪曲线羽化至全透明，彻底消除硬横切边且对己方下半区手牌 0 遮挡；
    /// - 右上角原版按钮小区域（u>0.87, v>0.82）温和减薄，保证顶部按钮清晰可辨。
    /// </summary>
    private static Texture2D BakeUpperYellowFogBaseTexture()
    {
        const int w = 512;
        const int h = 256;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.DontUnloadUnusedAsset,
        };
        var pixels = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            float v = y / (float)(h - 1); // 0 = 下缘(屏幕 45.5% 处), 1 = 顶缘(屏幕 100%)
            for (int x = 0; x < w; x++)
            {
                float u = x / (float)(w - 1);

                // 三层 fBm 云团扰动 + 柔和斜向金光岚纹，塑造立体朦胧雾海
                float n1 = ValueNoise2D(u * 5.2f, v * 3.6f);
                float n2 = ValueNoise2D(u * 11.4f + 3.1f, v * 8.2f + 1.7f);
                float n3 = ValueNoise2D(u * 23.0f + 7.4f, v * 16.5f + 5.3f);
                float cloud = n1 * 0.56f + n2 * 0.30f + n3 * 0.14f;

                // 斜向柔光烟雾带（模拟金色雾霭中的光束层次）
                float rayPhase = (u * 2.4f - v * 0.9f) * Mathf.PI * 2f;
                float rayGlow = (0.5f + 0.5f * Mathf.Sin(rayPhase + n1 * 2.2f)) * SmoothStep01(0.18f, 0.85f, v);

                // 底部云浪柔和羽化：v=0..0.05 几乎全透明（护住己方手牌顶缘），v=0.18 以上迅速进入浓雾主体
                float edgeWave = (cloud - 0.5f) * 0.085f;
                float bottomEdge = SmoothStep01(0.015f + edgeWave, 0.185f + edgeWave, v);

                // 中心战斗焦点仅适度微透（0.86~0.965），彻底遮住商店/事件细节，仅透出强烈战斗火花与浮字
                float dx = (u - 0.5f) * 2.15f;
                float dy = (v - 0.42f) * 2.25f;
                float centerProx = Mathf.Exp(-(dx * dx + dy * dy) * 1.85f);
                float baseAlpha = Mathf.Lerp(0.968f, 0.860f, centerProx * 0.88f);

                // 右上角原版搜索/设置按钮区柔和减薄，保持按钮清晰
                float trU = SmoothStep01(0.86f, 0.97f, u);
                float trV = SmoothStep01(0.80f, 0.95f, v);
                float topRightRelief = trU * trV;
                baseAlpha = Mathf.Lerp(baseAlpha, 0.64f, topRightRelief * 0.82f);

                float finalAlpha = Mathf.Clamp01(bottomEdge * (baseAlpha + (cloud - 0.5f) * 0.055f));

                // 高饱和浓郁金黄调色板：深金琥珀(218,155,24) -> 饱满姜金(242,190,42) -> 暖亮雾金(255,220,82)
                float warmT = Mathf.Clamp01(0.24f + cloud * 0.48f + rayGlow * 0.24f + (1f - v) * 0.10f);
                float rF = warmT < 0.55f
                    ? Mathf.Lerp(218f, 242f, warmT / 0.55f)
                    : Mathf.Lerp(242f, 255f, (warmT - 0.55f) / 0.45f);
                float gF = warmT < 0.55f
                    ? Mathf.Lerp(155f, 190f, warmT / 0.55f)
                    : Mathf.Lerp(190f, 220f, (warmT - 0.55f) / 0.45f);
                float bF = warmT < 0.55f
                    ? Mathf.Lerp(24f, 42f, warmT / 0.55f)
                    : Mathf.Lerp(42f, 82f, (warmT - 0.55f) / 0.45f);

                byte r = (byte)Mathf.Clamp(Mathf.RoundToInt(rF), 0, 255);
                byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(gF), 0, 255);
                byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(bF), 0, 255);
                byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(finalAlpha * 255f), 0, 255);
                pixels[y * w + x] = new Color32(r, g, b, a);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    /// <summary>烘焙高密度三八度水平无缝循环浓雾云团纹理，用于多层反向漂移朦胧遮蔽。</summary>
    private static Texture2D BakeYellowFogWispTexture()
    {
        const int w = 512;
        const int h = 256;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false)
        {
            wrapModeU = TextureWrapMode.Repeat,
            wrapModeV = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.DontUnloadUnusedAsset,
        };
        var pixels = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            float v = y / (float)(h - 1);
            // 底部 0..0.24 丝滑归零防横切边，顶部保留厚重云层
            float vFade = SmoothStep01(0.03f, 0.25f, v) * (1f - SmoothStep01(0.92f, 1.0f, v) * 0.14f);
            for (int x = 0; x < w; x++)
            {
                float u = x / (float)w; // [0, 1) 周期无缝
                float n1 = PeriodicNoiseX(u, v * 3.2f, 4);
                float n2 = PeriodicNoiseX(u + 0.27f, v * 6.8f + 2.3f, 8);
                float n3 = PeriodicNoiseX(u + 0.61f, v * 13.5f + 5.1f, 16);
                float wisp = Mathf.Clamp01(n1 * 0.55f + n2 * 0.30f + n3 * 0.15f);
                float alpha = SmoothStep01(0.22f, 0.80f, wisp) * vFade;

                // 浓郁金黄云团（高纯度暖金，低蓝通道避免发白）
                byte r = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(238f, 255f, wisp)), 0, 255);
                byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(184f, 224f, wisp)), 0, 255);
                byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(40f, 96f, wisp)), 0, 255);
                byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 238f), 0, 255);
                pixels[y * w + x] = new Color32(r, g, b, a);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    /// <summary>烘焙暗金羊皮纸神秘卡背底纹（深暖棕底 + 细菱格暗金纹 + 中央径向微光）。</summary>
    private static Texture2D BakeBlindBoxPatternTexture()
    {
        const int w = 128;
        const int h = 160;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.DontUnloadUnusedAsset,
        };
        var pixels = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            float v = y / (float)(h - 1);
            float dy = (v - 0.5f) * 2f;
            for (int x = 0; x < w; x++)
            {
                float u = x / (float)(w - 1);
                float dx = (u - 0.5f) * 2f;
                float radial = Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy) * 0.78f);

                // 菱形暗金网格暗纹
                float d1 = Mathf.Abs(((u * 8f + v * 10f) % 1f) - 0.5f);
                float d2 = Mathf.Abs(((u * 8f - v * 10f + 16f) % 1f) - 0.5f);
                float diamondLine = (d1 < 0.045f || d2 < 0.045f) ? 1f : 0f;

                float rF = 24f + radial * 34f + diamondLine * 22f;
                float gF = 17f + radial * 24f + diamondLine * 16f;
                float bF = 12f + radial * 12f + diamondLine * 7f;
                pixels[y * w + x] = new Color32(
                    (byte)Mathf.Clamp(Mathf.RoundToInt(rF), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(gF), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(bF), 0, 255),
                    246);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    /// <summary>烘焙水平平铺暗金金属锁链纹样，用于手牌焊死封条。</summary>
    private static Texture2D BakeChainStripTexture()
    {
        const int w = 64;
        const int h = 24;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false)
        {
            wrapModeU = TextureWrapMode.Repeat,
            wrapModeV = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.DontUnloadUnusedAsset,
        };
        var pixels = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            float cy = (y - (h - 1) * 0.5f) / (h * 0.5f); // [-1, 1]
            for (int x = 0; x < w; x++)
            {
                // 交替双环（外椭环 + 水平扣轴）
                float phase = (x % 32) / 32f * 2f - 1f; // [-1, 1]
                float ringDist = Mathf.Sqrt(phase * phase * 0.85f + cy * cy * 1.45f);
                bool inRing = ringDist >= 0.46f && ringDist <= 0.88f;
                bool inBar = Mathf.Abs(cy) <= 0.22f && (Mathf.Abs(phase) >= 0.52f);

                if (inRing || inBar)
                {
                    float sheen = Mathf.Clamp01(1f - Mathf.Abs(cy + 0.18f) * 1.15f);
                    byte r = (byte)Mathf.RoundToInt(Mathf.Lerp(134f, 224f, sheen));
                    byte g = (byte)Mathf.RoundToInt(Mathf.Lerp(96f, 178f, sheen));
                    byte b = (byte)Mathf.RoundToInt(Mathf.Lerp(42f, 88f, sheen));
                    pixels[y * w + x] = new Color32(r, g, b, 235);
                }
                else
                {
                    // 极淡底托阴影线
                    byte bgA = Mathf.Abs(cy) < 0.25f ? (byte)70 : (byte)0;
                    pixels[y * w + x] = new Color32(28, 18, 10, bgA);
                }
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static float SmoothStep01(float edge0, float edge1, float x)
    {
        if (Mathf.Approximately(edge0, edge1)) return x >= edge1 ? 1f : 0f;
        float t = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
        return t * t * (3f - 2f * t);
    }

    private static float Hash2D(int ix, int iy)
    {
        unchecked
        {
            uint h = (uint)(ix * 374761393 + iy * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777215f;
        }
    }

    private static float ValueNoise2D(float x, float y)
    {
        int x0 = Mathf.FloorToInt(x);
        int y0 = Mathf.FloorToInt(y);
        float fx = x - x0;
        float fy = y - y0;
        float ux = fx * fx * (3f - 2f * fx);
        float uy = fy * fy * (3f - 2f * fy);
        float a = Hash2D(x0, y0);
        float b = Hash2D(x0 + 1, y0);
        float c = Hash2D(x0, y0 + 1);
        float d = Hash2D(x0 + 1, y0 + 1);
        return Mathf.Lerp(Mathf.Lerp(a, b, ux), Mathf.Lerp(c, d, ux), uy);
    }

    private static float PeriodicNoiseX(float u01, float y, int periodX)
    {
        float x = u01 * periodX;
        int x0 = Mathf.FloorToInt(x);
        int y0 = Mathf.FloorToInt(y);
        float fx = x - x0;
        float fy = y - y0;
        float ux = fx * fx * (3f - 2f * fx);
        float uy = fy * fy * (3f - 2f * fy);
        int ix0 = ((x0 % periodX) + periodX) % periodX;
        int ix1 = (ix0 + 1) % periodX;
        float a = Hash2D(ix0, y0);
        float b = Hash2D(ix1, y0);
        float c = Hash2D(ix0, y0 + 1);
        float d = Hash2D(ix1, y0 + 1);
        return Mathf.Lerp(Mathf.Lerp(a, b, ux), Mathf.Lerp(c, d, ux), uy);
    }

    private static int TierTokenToIndex(string tierToken)
    {
        if (string.IsNullOrWhiteSpace(tierToken)) return 0;
        if (tierToken.Equals("Silver", StringComparison.OrdinalIgnoreCase)) return 1;
        if (tierToken.Equals("Gold", StringComparison.OrdinalIgnoreCase)) return 2;
        if (tierToken.Equals("Diamond", StringComparison.OrdinalIgnoreCase)) return 3;
        if (tierToken.Equals("Legendary", StringComparison.OrdinalIgnoreCase)) return 4;
        return 0;
    }

    // ── 安全销毁清理（OnDisable / OnUnload）──────────────────────────────────

    private void DestroyAllUiAndTexturesOnMainThread()
    {
        if (_rootGo != null)
        {
            UnityEngine.Object.Destroy(_rootGo);
            _rootGo = null;
            _ticker = null;
            _canvasGo = null;
            _overlayCanvas = null;
            _canvasRt = null;
            _sepiaLayerGo = null;
            _yellowFogLayerGo = null;
            _fogDriftA = null;
            _fogDriftB = null;
            _fogDriftC = null;
            _fogBannerText = null;
            _blindBoxLayerGo = null;
            _blindBoxTopHintGo = null;
            _chainsLayerGo = null;
            _chainsBannerText = null;
            _lagOverlayGo = null;
            _lagCanvasGroup = null;
            _lagProgressFill = null;
            _lagTitleText = null;
            _lagCountdownText = null;
            for (int i = 0; i < BlindBoxPoolSize; i++) _blindBoxSlots[i] = null;
        }

        DestroyUnityObjectSafe(ref _sprChainStrip);
        DestroyUnityObjectSafe(ref _texChainStrip);
        DestroyUnityObjectSafe(ref _texBlindBoxPattern);
        DestroyUnityObjectSafe(ref _texYellowFogWisp);
        DestroyUnityObjectSafe(ref _texYellowFogBase);
        DestroyUnityObjectSafe(ref _texSepiaVignette);
    }

    private static void DestroyUnityObjectSafe<T>(ref T obj) where T : UnityEngine.Object
    {
        var old = obj;
        obj = null;
        if (old != null)
        {
            try { UnityEngine.Object.Destroy(old); } catch { }
        }
    }

    // ── 原版状态只读辅助（纯只读，绝不写任何原版状态机）─────────────────────

    private static void EnsureReflectionHandles()
    {
        if (_reflectionReady) return;
        _reflectionReady = true;
        try
        {
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            Type dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType != null)
            {
                _dataIsInCombatProp = dataType.GetProperty("IsInCombat", anyStatic);
                _dataIsStorageOpenProp = dataType.GetProperty("IsStorageOpen", anyStatic);
                _dataCardAndSkillLookupProp = dataType.GetProperty("CardAndSkillLookup", anyStatic);
                _dataCardCtrlToBoardTargetProp = dataType.GetProperty("CardControllerToBoardTarget", anyStatic);
            }

            Type lookupType = GameInspector.FindTypeSafe("TheBazaar.Tooltips.CardAndSkillLookup");
            if (lookupType != null)
            {
                _lookupCardCtrlDictProp = lookupType.GetProperty("CardControllerDictionary", anyInst);
            }

            Type cardCtrlType = GameInspector.FindTypeSafe("CardController");
            if (cardCtrlType != null)
            {
                _cardCtrlCardDataProp = cardCtrlType.GetProperty("CardData", anyInst);
                _cardCtrlIsVisibleProp = cardCtrlType.GetProperty("IsCardVisible", anyInst);
            }

            Type boardMgrType = GameInspector.FindTypeSafe("BoardManager");
            if (boardMgrType != null)
            {
                _boardMgrInstanceProp = boardMgrType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("RealmStageOverlay.EnsureReflectionHandles", ex);
        }
    }

    private static bool IsInActiveRunSafe()
    {
        try
        {
            if (ClientLifecycleTruth.IsAuthoritativeMainMenu()) return false;
            if (!GameInspector.IsActiveInRunState(GameInspector.GetActiveSceneName(), GameInspector.GetAppStateName()))
            {
                return false;
            }
            return GameInspector.GetDataRun() != null && GameInspector.GetDataCurrentState() != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadIsInCombatSafe()
    {
        try
        {
            return _dataIsInCombatProp?.GetValue(null) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadIsStorageOpenSafe()
    {
        try
        {
            return _dataIsStorageOpenProp?.GetValue(null) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsModalOrSettingsBlockingOverlay()
    {
        try
        {
            if (CustomGameplayUI.Instance != null
                && (CustomGameplayUI.Instance.IsModalPanelOpen || CustomGameplayUI.Instance.IsSkillOverviewOpen))
            {
                return true;
            }
        }
        catch { }

        try
        {
            object bmObj = _boardMgrInstanceProp?.GetValue(null);
            if (bmObj is BoardManager bm && bm != null && (bm.DialogOpen || bm.IsRecapViewOpen))
            {
                return true;
            }
        }
        catch { }

        try
        {
            var nd = TheBazaar.Data.NewDayTransitionController;
            if (nd != null && nd.IsActive) return true;
        }
        catch { }

        try
        {
            TheBazaar.PopupManager pm = TheBazaar.AppFramework.Services.Get<TheBazaar.PopupManager>();
            if (pm != null && (pm.IsAnyPopupOpen || pm.IsSettingsOpen))
            {
                return true;
            }
        }
        catch { }

        return false;
    }

    private static object ReadCardControllerCardData(object ctrlObj)
    {
        if (ctrlObj == null) return null;
        try
        {
            if (_cardCtrlCardDataProp != null)
            {
                return _cardCtrlCardDataProp.GetValue(ctrlObj);
            }
        }
        catch { }
        return null;
    }

    private Camera GetMainCameraSafe()
    {
        if (_cachedMainCam != null && _cachedMainCam.isActiveAndEnabled) return _cachedMainCam;
        _cachedMainCam = Camera.main;
        return _cachedMainCam;
    }

    private bool TryProjectWorldToCanvas(Camera cam, Vector3 worldPos, out Vector2 canvasLocalPos)
    {
        canvasLocalPos = Vector2.zero;
        if (cam == null || _canvasRt == null) return false;
        if (float.IsNaN(worldPos.x) || float.IsNaN(worldPos.y) || float.IsNaN(worldPos.z)
            || float.IsInfinity(worldPos.x) || float.IsInfinity(worldPos.y) || float.IsInfinity(worldPos.z))
        {
            return false;
        }
        Vector3 sp = cam.WorldToScreenPoint(worldPos);
        if (sp.z <= 0.1f || float.IsNaN(sp.x) || float.IsNaN(sp.y) || float.IsInfinity(sp.x) || float.IsInfinity(sp.y))
        {
            return false;
        }
        return RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRt, new Vector2(sp.x, sp.y), null, out canvasLocalPos);
    }
}
