using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Enchantments;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Cards.Skill;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Tooltips;
using BazaarLauncher.Core;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.Historical;

/// <summary>
/// 右侧单实例高保真历史卡牌预览舞台（纯 2D 原版管线，0 3D CardController / 0 CardVFXController 粒子残留）：
/// - 左侧卡面槽常驻至多 4 枚 2D 原版壳体（Small / Medium / Large CardPreviewItem + CardPreviewSkill），
///   通过独立 Addressables 句柄实例化（零污染 AssetLoader._assetCache），并强制 _showTooltips = false；
/// - 补强 A（同 ArtKey 切版/品阶/13 附魔/闪卡零闪烁快路径）：就地写材质关键字、品阶边框与 2D 数值宝石，绝不触发 Show(false) 闪黑；
/// - 补强 B（跨 ArtKey 独立材质 LRU 管线）：先瞬时展示 L1 缩略图作 0ms 占位，再由 HistoricalPreviewThumbPipeline.LoadStageMaterialAsync 异步升格为高保真 URP 材质；
/// - 右侧详情槽常驻 1 枚脱管原版 CardTooltipController（绝不入 SequenceProcessor），过 Start() 1 帧后完成硬化
///   （禁锁卡/置空 _positioningStrategy 防漂移/退订全局 Quest 事件/禁 overrideSorting），每次刷新强制走
///   CardTooltipTypeHandler.RenderCardContents(..., refreshCardData: true) + ToggleCanvasGroup(true)，根治首帧隐身与 Item↔Skill 串 UI；
/// - 附魔 100% 按原版纯净样式展示，无任何灰字来源提示。
/// </summary>
internal sealed class HistoricalPreviewStage : IDisposable
{
    private enum StageSlotKind
    {
        SmallItem = 0,
        MediumItem = 1,
        LargeItem = 2,
        Skill = 3,
    }

    private sealed class PreviewShellHost
    {
        public StageSlotKind Kind;
        public GameObject RootGo;
        public Component PreviewComp;
        public RawImage CardImage;
        public Component GemGroup;
        public Shader CardShader;
        public ETier? LoadedFrameTier;
        public Task LoadTask;
        public bool LoadFailed;
        public AsyncOperationHandle<GameObject> PrefabHandle;
        public bool HasPrefabHandle;
    }

    // ── 原版 16 种附魔着色器关键字表（同步 docs/recon/src/TheBazaar.Utilities.Shaders/CardArtShaderVariables.cs）──
    private static readonly Dictionary<EEnchantmentType, string> EnchantmentShaderKeywords = new()
    {
        [EEnchantmentType.Golden] = "_ENCHANTMENTSTATUS_GOLDEN",
        [EEnchantmentType.Radiant] = "_ENCHANTMENTSTATUS_PRISMATIC",
        [EEnchantmentType.Icy] = "_ENCHANTMENTSTATUS_ICY",
        [EEnchantmentType.Ethereal] = "_ENCHANTMENTSTATUS_SHINY",
        [EEnchantmentType.Turbo] = "_ENCHANTMENTSTATUS_TURBO",
        [EEnchantmentType.Fiery] = "_ENCHANTMENTSTATUS_FIERY",
        [EEnchantmentType.Shiny] = "_ENCHANTMENTSTATUS_DAZZLING",
        [EEnchantmentType.Deadly] = "_ENCHANTMENTSTATUS_DANGEROUS",
        [EEnchantmentType.Tiny] = "_ENCHANTMENTSTATUS_TINY",
        [EEnchantmentType.Mystical] = "_ENCHANTMENTSTATUS_MYSTICAL",
        [EEnchantmentType.Toxic] = "_ENCHANTMENTSTATUS_TOXIC",
        [EEnchantmentType.Restorative] = "_ENCHANTMENTSTATUS_RESTORATIVE",
        [EEnchantmentType.Obsidian] = "_ENCHANTMENTSTATUS_OBSIDIAN",
        [EEnchantmentType.Shielded] = "_ENCHANTMENTSTATUS_TEMPERED",
        [EEnchantmentType.Heavy] = "_ENCHANTMENTSTATUS_HEAVY",
        [EEnchantmentType.Mossy] = "_ENCHANTMENTSTATUS_MOSSY",
    };

    private const string PremiumShaderKeyword = "_ISPREMIUM_ON";
    private const string UnenchantedShaderKeyword = "_ENCHANTMENTSTATUS_UNENCHANTED";
    private const string TinyShaderKeyword = "_ISTINY_ON";

    // ── 反射缓存（首次初始化一次，热路径零查找）──────────────────────────────
    private static bool _reflectionReady;
    private static Type _assetLoaderType;
    private static FieldInfo _alSmallCardUiRefField;
    private static FieldInfo _alMediumCardUiRefField;
    private static FieldInfo _alLargeCardUiRefField;
    private static FieldInfo _alSkillUiRefField;

    private static Type _previewBaseType;
    private static FieldInfo _pbCardImageField;
    private static FieldInfo _pbShowTooltipsField;
    private static FieldInfo _pbCardDataField;
    private static FieldInfo _pbClientCardField;
    private static FieldInfo _pbEnchantmentTypeField;
    private static FieldInfo _pbCardMaterialField;
    private static FieldInfo _pbCurrentTierField;
    private static MethodInfo _pbShowMethod;
    private static MethodInfo _pbLoadFrameMethod;

    private static Type _previewItemType;
    private static FieldInfo _piCardShaderField;
    private static FieldInfo _piGemGroupField;
    private static MethodInfo _gemGroupInitMethod;

    private static Type _cardShaderVarsType;
    private static MethodInfo _applyEnchantmentShaderMethod;

    private static Type _tooltipParentType;
    private static FieldInfo _tpCardTooltipModelField;
    private static PropertyInfo _nscAssetRefProp;

    private static Type _cardTooltipCtrlType;
    private static Type _cardTooltipDataType;
    private static ConstructorInfo _cardTooltipDataCtor3;
    private static ConstructorInfo _cardTooltipDataCtor2;
    private static MethodInfo _ttcSetLockEnabledMethod;
    private static FieldInfo _ttcLockSubField;
    private static FieldInfo _ttcPositioningStrategyField;
    private static FieldInfo _ttcCardTypeHandlerField;
    private static FieldInfo _ttcRootCanvasCompField;
    private static PropertyInfo _ttcCanvasHiderProp;
    private static PropertyInfo _ttcCurrentTooltipDataProp;
    private static FieldInfo _ttcNestedTooltipField;
    private static FieldInfo _ttcLockModeContainerField;
    private static FieldInfo _ttcLockModeCanvasField;
    private static FieldInfo _ttcHeroLevelCompField;
    private static FieldInfo _ttcPvpOppCompField;
    private static PropertyInfo _ttcLegendTrayProp;
    private static PropertyInfo _ttcLegendCompProp;
    private static FieldInfo _ttcLegendRendererField;
    private static MethodInfo _legendRendererHideAllMethod;
    private static FieldInfo _btcTooltipCanvasGroupField;
    private static FieldInfo _btcRectTransformField;
    private static FieldInfo _btcHeaderTextField;
    private static FieldInfo _btcStandardScaleField;
    private static FieldInfo _btcZoomScaleField;
    private static MethodInfo _btcToggleCanvasGroupMethod;
    private static FieldInfo _ttcHeroIconCtrlField;
    private static FieldInfo _ttcRootCanvasTransformField;
    private static FieldInfo _ttcCanvasContentRtField;
    private static MethodInfo _ttcOnQuestsCompletedMethod;
    private static MethodInfo _ttcOnQuestsUpdatedMethod;
    private static MethodInfo _handlerRenderCardContentsMethod;

    // 严禁写入 <= 0 数值的宝石展示属性（防止附魔 Delta 为 0 时在卡面挂出 "0" 灼烧/剧毒等幽灵宝石）
    private static readonly HashSet<ECardAttributeType> PositiveOnlyGemAttributes = new()
    {
        ECardAttributeType.DamageAmount,
        ECardAttributeType.HealAmount,
        ECardAttributeType.ShieldApplyAmount,
        ECardAttributeType.BurnApplyAmount,
        ECardAttributeType.PoisonApplyAmount,
        ECardAttributeType.RegenApplyAmount,
        ECardAttributeType.JoyApplyAmount,
        ECardAttributeType.Freeze,
        ECardAttributeType.Slow,
        ECardAttributeType.Haste,
        ECardAttributeType.CritChance,
        ECardAttributeType.AmmoMax,
        ECardAttributeType.Ammo,
        ECardAttributeType.Multicast,
        ECardAttributeType.Lifesteal,
        ECardAttributeType.CooldownMax,
    };

    private static Type _eventsType;
    private static FieldInfo _evQuestCompletedField;
    private static FieldInfo _evQuestUpdatedField;

    private static readonly Regex FloatTokenRegex = new(@"(\d+(?:\.\d+)?)", RegexOptions.Compiled);

    // ── 实例状态 ─────────────────────────────────────────────────────────────
    private RectTransform _cardSlotRoot;
    private RectTransform _tooltipViewportRoot;
    private RectTransform _tooltipContentRoot;
    private ScrollRect _tooltipScrollRect;
    private HistoricalPreviewThumbPipeline _thumbs;
    private TMP_FontAsset _font;

    // 0ms 瞬时占位卡面（在 2D 壳体/高清材质就绪前或回退时展示，绝不闪黑）
    private GameObject _placeholderCardRoot;
    private Image _placeholderFrameImg;
    private RawImage _placeholderArtImg;

    // 首帧兜底文字详情（脱管原生 CardTooltipController 过 Start() 1 帧硬化后即永久隐藏）
    private GameObject _fallbackDetailRoot;
    private Image _fallbackDetailBg;
    private Image _fallbackDetailFrame;
    private TMP_Text _fallbackTitleText;
    private TMP_Text _fallbackMetaText;
    private TMP_Text _fallbackBodyText;

    // 4 枚常驻 2D 卡面原版壳体池
    private readonly PreviewShellHost[] _shells = new PreviewShellHost[4];
    private PreviewShellHost _activeShell;
    private Material _activeStageMaterial;
    private StageArtHandle _activeStageArtHandle;
    private string _activeArtKey = string.Empty;
    private bool _activeIsSkill;
    private CancellationTokenSource _stageLoadCts;
    private int _stageRequestSeq;

    // 1 枚脱管原版 CardTooltipController
    private AsyncOperationHandle<GameObject> _tooltipPrefabHandle;
    private bool _hasTooltipPrefabHandle;
    private GameObject _detachedTooltipGo;
    private Component _detachedTooltipCtrl;
    private bool _tooltipLoading;
    private bool _tooltipHardened;
    private bool _tooltipLoadFailed;
    private bool _tooltipActiveStartSettled;
    private bool _tooltipStartSettleQueued;
    private object _pendingTooltipData;
    private HistoricalCardDetail _lastDetail;
    private HistoricalRevisionDto _lastRevision;
    private ETier _lastTier = ETier.Bronze;
    private EEnchantmentType? _lastEnchantment;
    private bool _lastIsFoil;

    private bool _disposed;
    private string _lastTooltipBoundsInfo = "uninitialized";
    private readonly Vector3[] _worldCornersScratch = new Vector3[4];

    public event Action<Dictionary<EHero, Sprite>> OnHeroIconsHarvested;

    // ── 只读遥测属性（供 GameDriver openhistory(status) 验收）────────────────
    public bool IsDetachedTooltipReady => _tooltipHardened && _detachedTooltipCtrl != null;
    public string LastTooltipBoundsInfo => _lastTooltipBoundsInfo;
    public bool IsStageCardVisible =>
        (_activeShell != null && _activeShell.RootGo != null && _activeShell.RootGo.activeInHierarchy)
        || (_placeholderCardRoot != null && _placeholderCardRoot.activeInHierarchy);
    public string ActiveArtKey => _activeArtKey ?? string.Empty;
    public string ActiveSlotKindName => _activeShell != null ? _activeShell.Kind.ToString() : "Placeholder";

    public void Initialize(
        RectTransform cardSlotRoot,
        RectTransform tooltipViewportRoot,
        RectTransform tooltipContentRoot,
        ScrollRect tooltipScrollRect,
        HistoricalPreviewThumbPipeline thumbs,
        TMP_FontAsset font)
    {
        EnsureReflection();

        _cardSlotRoot = cardSlotRoot;
        _tooltipViewportRoot = tooltipViewportRoot;
        _tooltipContentRoot = tooltipContentRoot;
        _tooltipScrollRect = tooltipScrollRect;
        _thumbs = thumbs ?? HistoricalPreviewThumbPipeline.Instance;
        _font = font;

        for (int i = 0; i < 4; i++)
        {
            _shells[i] = new PreviewShellHost { Kind = (StageSlotKind)i };
        }

        BuildPlaceholderCard();
        BuildFallbackDetailCard();
        EnsureDetachedTooltipLoading();
    }

    /// <summary>
    /// 渲染指定卡牌的指定历史版本、品阶、附魔与闪卡状态：
    /// - 同 ArtKey：补强 A 零闪黑快路径（<2ms 就地变材质关键字/品阶框/2D宝石/详情框）；
    /// - 跨 ArtKey：补强 B 先 0ms 缩略图占位，再由 PreviewStageMaterialLru 异步升格高清 URP 材质；
    /// - 详情框：过 Start() 硬化后强制走 RenderCardContents(..., refreshCardData: true) + ToggleCanvasGroup(true)。
    /// </summary>
    public void Render(
        HistoricalCardDetail detail,
        HistoricalRevisionDto revision,
        ETier tier,
        EEnchantmentType? enchantment,
        bool isFoil)
    {
        if (_disposed || detail == null || revision == null) return;

        _lastDetail = detail;
        _lastRevision = revision;
        _lastTier = tier;
        _lastEnchantment = detail.CardType == 1 ? null : enchantment;
        _lastIsFoil = isFoil;

        bool isSkill = detail.CardType == 1;
        bool useZh = LocalizationOverlayModule.IsCurrentLocaleChinese;

        // 1. 直接构造合成 TCardItem/TCardSkill 与 ItemCard/SkillCard（绕过 DTOUtils.CreateCard 20.3 回绑）
        var (syntheticTemplate, syntheticCard, previewTag) = BuildSyntheticCardAndTemplate(
            detail, revision, tier, _lastEnchantment, useZh);

        object tooltipData = CreateSyntheticTooltipData(syntheticCard, syntheticTemplate, previewTag);

        // 2. 右侧详情舞台即时刷新（脱管原生 CardTooltipController 优先，首帧未就绪时由兜底详情无缝承接）
        UpdateFallbackDetailText(detail, revision, tier, _lastEnchantment, useZh);
        if (_tooltipHardened && _detachedTooltipCtrl != null && tooltipData != null)
        {
            RenderEmbeddedTooltip(tooltipData);
        }
        else
        {
            _pendingTooltipData = tooltipData;
            if (_fallbackDetailRoot != null) _fallbackDetailRoot.SetActive(true);
            EnsureDetachedTooltipLoading();
        }

        // 3. 左侧 2D 真卡舞台刷新（区分同 ArtKey 快路径 vs 跨 ArtKey 独立材质 LRU 路径）
        StageSlotKind targetKind = ResolveSlotKind(isSkill, syntheticCard.Size);
        PreviewShellHost targetHost = _shells[(int)targetKind];
        string artKey = detail.ArtKey ?? string.Empty;

        bool sameArtFastPath =
            _activeShell == targetHost
            && targetHost.PreviewComp != null
            && string.Equals(_activeArtKey, artKey, StringComparison.OrdinalIgnoreCase)
            && _activeIsSkill == isSkill
            && (isSkill ? (targetHost.CardImage != null && targetHost.CardImage.texture != null) : _activeStageMaterial != null);

        if (sameArtFastPath)
        {
            ApplyInPlaceSameArtFastPath(targetHost, syntheticTemplate, syntheticCard, tier, _lastEnchantment, isFoil, isSkill);
            return;
        }

        BeginCrossArtLoad(targetHost, artKey, isSkill, syntheticTemplate, syntheticCard, tier, _lastEnchantment, isFoil, previewTag);
    }

    public void OnCompendiumClosed()
    {
        CancelPendingStageLoad();
        ReleaseActiveStageArtHandleOnly();
        _activeArtKey = string.Empty;
        _pendingTooltipData = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelPendingStageLoad();
        ReleaseActiveStageArtHandleOnly();
        DestroyActiveStageMaterial();

        for (int i = 0; i < _shells.Length; i++)
        {
            var sh = _shells[i];
            if (sh == null) continue;
            if (sh.PreviewComp != null)
            {
                HistoricalPreviewRegistry.Unmark(sh.PreviewComp);
            }
            if (sh.RootGo != null)
            {
                try { UnityEngine.Object.Destroy(sh.RootGo); } catch { }
                sh.RootGo = null;
            }
            if (sh.HasPrefabHandle && sh.PrefabHandle.IsValid())
            {
                try { Addressables.Release(sh.PrefabHandle); } catch { }
            }
            sh.HasPrefabHandle = false;
            sh.PreviewComp = null;
        }

        if (_detachedTooltipCtrl != null)
        {
            UnsubscribeDetachedTooltipQuestEvents(_detachedTooltipCtrl);
            DisposeDetachedTooltipLockSub(_detachedTooltipCtrl);
        }
        if (_detachedTooltipGo != null)
        {
            try { UnityEngine.Object.Destroy(_detachedTooltipGo); } catch { }
            _detachedTooltipGo = null;
            _detachedTooltipCtrl = null;
        }
        _tooltipHardened = false;
        _tooltipActiveStartSettled = false;
        _tooltipStartSettleQueued = false;
        if (_hasTooltipPrefabHandle && _tooltipPrefabHandle.IsValid())
        {
            try { Addressables.Release(_tooltipPrefabHandle); } catch { }
            _hasTooltipPrefabHandle = false;
        }
        if (_placeholderCardRoot != null)
        {
            try { UnityEngine.Object.Destroy(_placeholderCardRoot); } catch { }
            _placeholderCardRoot = null;
        }
        if (_fallbackDetailRoot != null)
        {
            try { UnityEngine.Object.Destroy(_fallbackDetailRoot); } catch { }
            _fallbackDetailRoot = null;
        }
    }

    // ── 补强 A：同 ArtKey 零闪黑就地快路径 ────────────────────────────────────

    private void ApplyInPlaceSameArtFastPath(
        PreviewShellHost host,
        TCardBase syntheticTemplate,
        Card syntheticCard,
        ETier tier,
        EEnchantmentType? enchantment,
        bool isFoil,
        bool isSkill)
    {
        try
        {
            SetOnlyActiveShell(host);
            if (_placeholderCardRoot != null) _placeholderCardRoot.SetActive(false);

            _pbCardDataField?.SetValue(host.PreviewComp, syntheticTemplate);
            _pbClientCardField?.SetValue(host.PreviewComp, syntheticCard);
            _pbEnchantmentTypeField?.SetValue(host.PreviewComp, enchantment);

            if (!isSkill && _activeStageMaterial != null)
            {
                ApplyMaterialKeywords(_activeStageMaterial, enchantment, isFoil);
                if (host.CardImage != null)
                {
                    host.CardImage.texture = null;
                    host.CardImage.material = _activeStageMaterial;
                }
            }

            if (host.LoadedFrameTier != tier)
            {
                _ = LoadShellFrameSafeAsync(host, tier, _stageLoadCts?.Token ?? CancellationToken.None);
            }

            RefreshShellGems(host, syntheticCard);
            InvokePreviewShow(host.PreviewComp, true);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[HistoricalPreviewStage] 同卡快路径回退: " + ex.Message);
        }
    }

    // ── 补强 B：跨 ArtKey 独立材质 LRU + 0ms 缩略图无缝占位 ──────────────────

    private void BeginCrossArtLoad(
        PreviewShellHost host,
        string artKey,
        bool isSkill,
        TCardBase syntheticTemplate,
        Card syntheticCard,
        ETier tier,
        EEnchantmentType? enchantment,
        bool isFoil,
        HistoricalPreviewTag previewTag)
    {
        CancelPendingStageLoad();
        int reqSeq = ++_stageRequestSeq;
        _stageLoadCts = new CancellationTokenSource();
        CancellationToken ct = _stageLoadCts.Token;

        // 0ms 瞬时占位：优先从 L1 缩略图缓存取现成卡图，绝不闪黑
        Texture2D cachedThumb = !string.IsNullOrEmpty(artKey) ? _thumbs?.TryGetCachedThumb(artKey) : null;
        ShowPlaceholderCard(syntheticCard.Size, isSkill, tier, cachedThumb);

        if (cachedThumb == null && !string.IsNullOrEmpty(artKey) && _thumbs != null)
        {
            _thumbs.RequestThumb(
                artKey,
                isSkill,
                tex =>
                {
                    if (_disposed || reqSeq != _stageRequestSeq || tex == null) return;
                    if (_placeholderCardRoot != null && _placeholderCardRoot.activeSelf && _placeholderArtImg != null)
                    {
                        _placeholderArtImg.texture = tex;
                        _placeholderArtImg.color = Color.white;
                    }
                },
                () => !_disposed && reqSeq == _stageRequestSeq);
        }

        _ = LoadCrossArtAsync(host, reqSeq, artKey, isSkill, syntheticTemplate, syntheticCard, tier, enchantment, isFoil, previewTag, ct);
    }

    private async Task LoadCrossArtAsync(
        PreviewShellHost host,
        int reqSeq,
        string artKey,
        bool isSkill,
        TCardBase syntheticTemplate,
        Card syntheticCard,
        ETier tier,
        EEnchantmentType? enchantment,
        bool isFoil,
        HistoricalPreviewTag previewTag,
        CancellationToken ct)
    {
        try
        {
            // 1. 懒加载对应尺寸的 2D 原版壳体（共享无取消 LoadTask，彻底根治首开并发竞态停在 Placeholder）
            if (host.PreviewComp == null && !host.LoadFailed)
            {
                await EnsureShellInstantiatedAsync(host);
            }
            if (_disposed || ct.IsCancellationRequested || reqSeq != _stageRequestSeq) return;

            if (host.PreviewComp == null)
            {
                // 壳体不可用时保留 2D 缩略图占位，零空指针
                return;
            }

            // 2. 通过独立 PreviewStageMaterialLru 加载高保真原版材质/技能贴图（绕过 AssetLoader._assetCache）
            StageArtHandle artHandle = null;
            if (!string.IsNullOrEmpty(artKey) && _thumbs != null)
            {
                artHandle = await _thumbs.LoadStageMaterialAsync(artKey, isSkill, ct);
            }
            if (_disposed || ct.IsCancellationRequested || reqSeq != _stageRequestSeq)
            {
                artHandle?.Release();
                return;
            }

            // 3. 切入主线程应用材质、边框与 2D 数值宝石
            SetOnlyActiveShell(host);
            HistoricalPreviewRegistry.Mark(host.PreviewComp, previewTag);

            _pbCardDataField?.SetValue(host.PreviewComp, syntheticTemplate);
            _pbClientCardField?.SetValue(host.PreviewComp, syntheticCard);
            _pbEnchantmentTypeField?.SetValue(host.PreviewComp, enchantment);

            ReleaseActiveStageArtHandleOnly();
            _activeStageArtHandle = artHandle;
            _activeArtKey = artKey;
            _activeIsSkill = isSkill;

            bool artApplied = false;
            if (!isSkill && artHandle != null && artHandle.IsValid && artHandle.Material != null)
            {
                DestroyActiveStageMaterial();
                _activeStageMaterial = new Material(artHandle.Material);
                if (host.CardShader != null)
                {
                    _activeStageMaterial.shader = host.CardShader;
                }
                ApplyMaterialKeywords(_activeStageMaterial, enchantment, isFoil);
                _pbCardMaterialField?.SetValue(host.PreviewComp, _activeStageMaterial);
                if (host.CardImage != null)
                {
                    host.CardImage.texture = null;
                    host.CardImage.material = _activeStageMaterial;
                    host.CardImage.color = Color.white;
                    artApplied = true;
                }
            }
            else if (artHandle != null && artHandle.IsValid && artHandle.Texture != null)
            {
                DestroyActiveStageMaterial();
                _pbCardMaterialField?.SetValue(host.PreviewComp, null);
                if (host.CardImage != null)
                {
                    host.CardImage.material = null;
                    host.CardImage.texture = artHandle.Texture;
                    host.CardImage.color = Color.white;
                    artApplied = true;
                }
            }

            if (!artApplied)
            {
                Texture2D thumb = _thumbs?.TryGetCachedThumb(artKey);
                if (thumb != null && host.CardImage != null)
                {
                    DestroyActiveStageMaterial();
                    host.CardImage.material = null;
                    host.CardImage.texture = thumb;
                    host.CardImage.color = Color.white;
                    artApplied = true;
                }
            }

            await LoadShellFrameSafeAsync(host, tier, ct);
            if (_disposed || ct.IsCancellationRequested || reqSeq != _stageRequestSeq) return;

            RefreshShellGems(host, syntheticCard);
            InvokePreviewShow(host.PreviewComp, true);

            if (artApplied && _placeholderCardRoot != null)
            {
                _placeholderCardRoot.SetActive(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[HistoricalPreviewStage] 跨卡加载异常（已回退占位图）: " + ex.Message);
        }
    }

    private Task EnsureShellInstantiatedAsync(PreviewShellHost host)
    {
        if (host.PreviewComp != null || host.LoadFailed || _cardSlotRoot == null)
            return Task.CompletedTask;
        if (host.LoadTask != null)
            return host.LoadTask;

        host.LoadTask = InstantiateShellCoreAsync(host);
        return host.LoadTask;
    }

    private async Task InstantiateShellCoreAsync(PreviewShellHost host)
    {
        try
        {
            AssetReference assetRef = ResolveVanillaCardUiAssetRef(host.Kind);
            if (assetRef == null || !assetRef.RuntimeKeyIsValid())
            {
                host.LoadFailed = true;
                return;
            }

            AsyncOperationHandle<GameObject> handle = Addressables.LoadAssetAsync<GameObject>(assetRef);
            host.PrefabHandle = handle;
            host.HasPrefabHandle = true;

            GameObject prefab = await handle.Task;
            if (_disposed || prefab == null)
            {
                if (prefab == null) host.LoadFailed = true;
                return;
            }

            GameObject go = UnityEngine.Object.Instantiate(prefab, _cardSlotRoot, worldPositionStays: false);
            go.name = "StageCardShell_" + host.Kind;
            go.layer = _cardSlotRoot.gameObject.layer;

            // 禁用原版 AspectRatioFitter 防止与舞台居中尺寸框互相覆盖
            var arf = go.GetComponent<AspectRatioFitter>();
            if (arf != null) arf.enabled = false;

            if (go.transform is RectTransform rt)
            {
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.anchoredPosition = Vector2.zero;
                rt.localScale = Vector3.one;
                rt.sizeDelta = GetStageCardDimensions(host.Kind);
            }

            Component previewComp = _previewBaseType != null ? go.GetComponent(_previewBaseType) : null;
            if (previewComp == null)
            {
                UnityEngine.Object.Destroy(go);
                host.LoadFailed = true;
                return;
            }

            // 强制禁用 _showTooltips：彻底禁止触发全局共享 TooltipParentComponent.ShowCardTooltipController
            _pbShowTooltipsField?.SetValue(previewComp, false);
            HistoricalPreviewRegistry.Mark(previewComp, new HistoricalPreviewTag("stage_shell", host.Kind.ToString(), string.Empty, true));

            host.RootGo = go;
            host.PreviewComp = previewComp;
            host.CardImage = _pbCardImageField?.GetValue(previewComp) as RawImage;
            if (_previewItemType != null && _previewItemType.IsInstanceOfType(previewComp))
            {
                host.CardShader = _piCardShaderField?.GetValue(previewComp) as Shader;
                host.GemGroup = _piGemGroupField?.GetValue(previewComp) as Component;
            }

            // 关闭壳体内部非必需射线检测避免阻挡滚动
            if (host.CardImage != null) host.CardImage.raycastTarget = false;
            go.SetActive(false);
        }
        catch (Exception ex)
        {
            host.LoadFailed = true;
            BazaarLauncherPlugin.Log?.LogWarning($"[HistoricalPreviewStage] 2D 壳体 {host.Kind} 加载失败: {ex.Message}");
        }
    }

    private async Task LoadShellFrameSafeAsync(PreviewShellHost host, ETier tier, CancellationToken ct)
    {
        if (host?.PreviewComp == null || _pbLoadFrameMethod == null) return;
        try
        {
            if (host.LoadedFrameTier == tier) return;
            object taskObj = _pbLoadFrameMethod.Invoke(host.PreviewComp, new object[] { tier, true, ct });
            if (taskObj is Task t)
            {
                await t;
            }
            if (!ct.IsCancellationRequested)
            {
                host.LoadedFrameTier = tier;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[HistoricalPreviewStage] 载入品阶边框异常: " + ex.Message);
        }
    }

    private void RefreshShellGems(PreviewShellHost host, Card syntheticCard)
    {
        if (host?.GemGroup == null || _gemGroupInitMethod == null || syntheticCard == null) return;
        try
        {
            _gemGroupInitMethod.Invoke(host.GemGroup, new object[] { syntheticCard, null, true });
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[HistoricalPreviewStage] 刷新 2D 宝石异常: " + ex.Message);
        }
    }

    private void SetOnlyActiveShell(PreviewShellHost active)
    {
        _activeShell = active;
        for (int i = 0; i < _shells.Length; i++)
        {
            var sh = _shells[i];
            if (sh?.RootGo != null)
            {
                sh.RootGo.SetActive(ReferenceEquals(sh, active));
            }
        }
    }

    private static Vector2 GetStageCardDimensions(StageSlotKind kind) => kind switch
    {
        // 通透检视大舞台 1.25x 霸气比例，让原版 2D 实体卡面、附魔着色器流光与数值宝石成为绝对视觉焦点
        StageSlotKind.SmallItem => new Vector2(184f, 368f),
        StageSlotKind.MediumItem => new Vector2(256f, 340f),
        StageSlotKind.LargeItem => new Vector2(346f, 232f),
        StageSlotKind.Skill => new Vector2(252f, 252f),
        _ => new Vector2(256f, 340f),
    };

    // ── 脱管原生 CardTooltipController（修订 7-1 完整硬化链）────────────────────

    private void EnsureDetachedTooltipLoading()
    {
        if (_tooltipHardened || _tooltipLoading || _tooltipLoadFailed || _tooltipContentRoot == null) return;
        _tooltipLoading = true;
        _ = LoadAndHardenDetachedTooltipAsync();
    }

    private async Task LoadAndHardenDetachedTooltipAsync()
    {
        try
        {
            AssetReference prefabRef = ResolveVanillaCardTooltipAssetRef();
            if (prefabRef == null || !prefabRef.RuntimeKeyIsValid())
            {
                _tooltipLoadFailed = true;
                return;
            }

            AsyncOperationHandle<GameObject> handle = Addressables.LoadAssetAsync<GameObject>(prefabRef);
            _tooltipPrefabHandle = handle;
            _hasTooltipPrefabHandle = true;

            GameObject prefab = await handle.Task;
            if (_disposed || prefab == null)
            {
                if (prefab == null) _tooltipLoadFailed = true;
                return;
            }

            // 绝不注册进 Data.SequenceProcessor！完全脱管实例化于右侧舞台滚动容器内
            _detachedTooltipGo = UnityEngine.Object.Instantiate(prefab, _tooltipContentRoot, worldPositionStays: false);
            _detachedTooltipGo.name = "DetachedHistoricalCardTooltip";
            _detachedTooltipGo.layer = _tooltipContentRoot.gameObject.layer;

            _detachedTooltipCtrl = _cardTooltipCtrlType != null
                ? _detachedTooltipGo.GetComponentInChildren(_cardTooltipCtrlType, includeInactive: true)
                : null;
            if (_detachedTooltipCtrl == null)
            {
                UnityEngine.Object.Destroy(_detachedTooltipGo);
                _detachedTooltipGo = null;
                _tooltipLoadFailed = true;
                return;
            }

            // 严格等待 1 帧让 CardTooltipController.Start():872 执行完毕，避免 Start() 把 alpha 打回 0
            MainThreadDispatcher.EnqueueNextFrame(() =>
            {
                if (_disposed || _detachedTooltipCtrl == null) return;
                HardenDetachedTooltipController();
                if (_pendingTooltipData != null)
                {
                    object pending = _pendingTooltipData;
                    _pendingTooltipData = null;
                    RenderEmbeddedTooltip(pending);
                }
            });
        }
        catch (Exception ex)
        {
            _tooltipLoadFailed = true;
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalPreviewStage] 脱管 CardTooltipController 初始化失败（已保底使用兜底详情卡）: " + ex.Message);
        }
        finally
        {
            _tooltipLoading = false;
        }
    }

    private void HardenDetachedTooltipController()
    {
        if (_tooltipHardened || _detachedTooltipCtrl == null) return;
        try
        {
            // 1. 禁锁卡模式并释放 Gameplay.LockTooltip 订阅
            _ttcSetLockEnabledMethod?.Invoke(_detachedTooltipCtrl, new object[] { false });
            DisposeDetachedTooltipLockSub(_detachedTooltipCtrl);

            // 2. 置空 _positioningStrategy：利用 LateUpdate:884 空安全彻底禁用每帧坐标漂移
            _ttcPositioningStrategyField?.SetValue(_detachedTooltipCtrl, null);

            // 3. 退订全局 Quest 事件（CardTooltipController.cs:1085-1086）防局内任务更新污染图鉴
            UnsubscribeDetachedTooltipQuestEvents(_detachedTooltipCtrl);

            // 3.5 从原版 TooltipHeroIconController 采摘全套英雄原生图标，回传给左侧英雄轨
            HarvestHeroIconsFromDetachedTooltip(_detachedTooltipCtrl);

            // 4. 彻底剥离 WorldSpace 子 Canvas / CanvasScaler / GraphicRaycaster / CanvasHiderComponent，
            //    让脱管详情卡直接并入 RightStageCanvas 渲染并受 RectMask2D 100% 稳定裁切（根治整块黑框隐身）
            FlattenDetachedTooltipCanvasesAndTransforms();

            // 5. 隐藏锁卡容器与非卡牌子视图
            if (_ttcLockModeContainerField?.GetValue(_detachedTooltipCtrl) is GameObject lockGo && lockGo != null)
                lockGo.SetActive(false);
            if (_ttcLockModeCanvasField?.GetValue(_detachedTooltipCtrl) is Canvas lockCanvas && lockCanvas != null)
                lockCanvas.enabled = false;
            InvokeHideIfPresent(_ttcHeroLevelCompField?.GetValue(_detachedTooltipCtrl));
            InvokeHideIfPresent(_ttcPvpOppCompField?.GetValue(_detachedTooltipCtrl));
            ForceHideLegendOverlays(_detachedTooltipCtrl);

            // 重置平台缩微缩放（原版桌面端为 3D WorldSpace 设极小 scale）
            _btcStandardScaleField?.SetValue(_detachedTooltipCtrl, Vector3.one);
            _btcZoomScaleField?.SetValue(_detachedTooltipCtrl, Vector3.one);

            _tooltipHardened = true;
            _lastTooltipBoundsInfo = "hardened_waiting_render";
        }
        catch (Exception ex)
        {
            _lastTooltipBoundsInfo = "harden_error:" + ex.Message;
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalPreviewStage] 脱管 CardTooltipController 硬化异常: " + ex.Message);
        }
    }

    private void FlattenDetachedTooltipCanvasesAndTransforms()
    {
        if (_detachedTooltipGo == null) return;

        // 按依赖顺序移除冗余 Canvas 组件族（先移除依赖 Canvas 的组件，再移除 Canvas 本体）
        var hiderType = GameInspector.FindTypeSafe("TheBazaar.CanvasHiderComponent", "CanvasHiderComponent");
        if (hiderType != null)
        {
            var hiders = _detachedTooltipGo.GetComponentsInChildren(hiderType, includeInactive: true);
            for (int i = 0; i < hiders.Length; i++)
            {
                if (hiders[i] != null) SafeDestroyComponent(hiders[i]);
            }
        }
        try { _ttcCanvasHiderProp?.SetValue(_detachedTooltipCtrl, null); } catch { }

        var raycasters = _detachedTooltipGo.GetComponentsInChildren<GraphicRaycaster>(includeInactive: true);
        for (int i = 0; i < raycasters.Length; i++)
        {
            if (raycasters[i] != null) SafeDestroyComponent(raycasters[i]);
        }

        var scalers = _detachedTooltipGo.GetComponentsInChildren<CanvasScaler>(includeInactive: true);
        for (int i = 0; i < scalers.Length; i++)
        {
            if (scalers[i] != null) SafeDestroyComponent(scalers[i]);
        }

        var nestedCanvases = _detachedTooltipGo.GetComponentsInChildren<Canvas>(includeInactive: true);
        for (int i = 0; i < nestedCanvases.Length; i++)
        {
            var c = nestedCanvases[i];
            if (c == null) continue;
            c.overrideSorting = false;
            SafeDestroyComponent(c);
        }
        try { _ttcRootCanvasCompField?.SetValue(_detachedTooltipCtrl, null); } catch { }

        // 将从根到内容面板沿途的 3D WorldSpace 缩微 scale / 异常 Z 偏移全量归零并对齐至顶部居中
        ResetTransformChainToOverlay(_detachedTooltipGo.transform, ResolvePrimaryTooltipContentRect());
    }

    private void ResetTransformChainToOverlay(Transform rootTransform, RectTransform contentRt)
    {
        if (rootTransform == null) return;

        var chain = new List<Transform>(8);
        if (contentRt != null)
        {
            Transform cur = contentRt;
            while (cur != null)
            {
                chain.Add(cur);
                if (cur == rootTransform) break;
                cur = cur.parent;
            }
        }
        if (chain.Count == 0 || chain[chain.Count - 1] != rootTransform)
        {
            chain.Add(rootTransform);
        }
        if (_detachedTooltipCtrl != null && !chain.Contains(_detachedTooltipCtrl.transform))
        {
            chain.Add(_detachedTooltipCtrl.transform);
        }
        if (_ttcRootCanvasTransformField?.GetValue(_detachedTooltipCtrl) is Transform rcTf && rcTf != null && !chain.Contains(rcTf))
        {
            chain.Add(rcTf);
        }

        for (int i = 0; i < chain.Count; i++)
        {
            Transform tf = chain[i];
            if (tf == null) continue;
            if (!tf.gameObject.activeSelf) tf.gameObject.SetActive(true);
            tf.localRotation = Quaternion.identity;
            tf.localScale = Vector3.one;
            if (tf is RectTransform rt)
            {
                rt.anchorMin = new Vector2(0.5f, 1f);
                rt.anchorMax = new Vector2(0.5f, 1f);
                rt.pivot = new Vector2(0.5f, 1f);
                rt.anchoredPosition3D = Vector3.zero;
            }
            else
            {
                tf.localPosition = Vector3.zero;
            }
        }
    }

    private RectTransform ResolvePrimaryTooltipContentRect()
    {
        if (_detachedTooltipCtrl == null) return _detachedTooltipGo != null ? _detachedTooltipGo.transform as RectTransform : null;
        if (_ttcCanvasContentRtField?.GetValue(_detachedTooltipCtrl) is RectTransform ccRt && ccRt != null)
            return ccRt;
        if (_btcTooltipCanvasGroupField?.GetValue(_detachedTooltipCtrl) is CanvasGroup cg && cg != null && cg.transform is RectTransform cgRt)
            return cgRt;
        if (_btcRectTransformField?.GetValue(_detachedTooltipCtrl) is RectTransform tipRt && tipRt != null)
            return tipRt;
        return _detachedTooltipCtrl.transform as RectTransform;
    }

    private static void SafeDestroyComponent(UnityEngine.Object comp)
    {
        if (comp == null) return;
        try { UnityEngine.Object.DestroyImmediate(comp); }
        catch
        {
            try { UnityEngine.Object.Destroy(comp); } catch { }
        }
    }

    private void HarvestHeroIconsFromDetachedTooltip(Component ctrl)
    {
        if (ctrl == null) return;
        try
        {
            object heroIconCtrl = _ttcHeroIconCtrlField?.GetValue(ctrl);
            if (heroIconCtrl == null) return;
            var iconsField = AccessTools.Field(heroIconCtrl.GetType(), "heroIcons");
            if (iconsField?.GetValue(heroIconCtrl) is Array arr && arr.Length > 0)
            {
                var harvested = new Dictionary<EHero, Sprite>(arr.Length);
                FieldInfo heroNameFi = null;
                FieldInfo heroIconFi = null;
                for (int i = 0; i < arr.Length; i++)
                {
                    object elem = arr.GetValue(i);
                    if (elem == null) continue;
                    heroNameFi ??= elem.GetType().GetField("heroName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    heroIconFi ??= elem.GetType().GetField("heroIcon", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (heroNameFi?.GetValue(elem) is EHero h && heroIconFi?.GetValue(elem) is Sprite sp && sp != null)
                    {
                        harvested[h] = sp;
                    }
                }
                if (harvested.Count > 0)
                {
                    OnHeroIconsHarvested?.Invoke(harvested);
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalPreviewStage.HarvestHeroIcons", ex);
        }
    }

    /// <summary>
    /// 修订 7-1 唯一安全刷新链（加强版）：
    /// 扁平化至 RightStageCanvas 坐标系 -> RenderCardContents(..., refreshCardData: true) ->
    /// 全链 CanvasGroup alpha=1 -> 实测世界投影宽高与可见文本数 -> 若 0 像素自动回退美化兜底卡，绝不出现空白黑框。
    /// </summary>
    private void RenderEmbeddedTooltip(object tooltipData)
    {
        if (_detachedTooltipCtrl == null || tooltipData == null) return;
        try
        {
            if (_fallbackDetailRoot != null) _fallbackDetailRoot.SetActive(false);
            if (_detachedTooltipGo != null && !_detachedTooltipGo.activeSelf) _detachedTooltipGo.SetActive(true);

            InvokeHideIfPresent(_ttcNestedTooltipField?.GetValue(_detachedTooltipCtrl));

            // 写入 CurrentTooltipData（private setter）
            _ttcCurrentTooltipDataProp?.SetValue(_detachedTooltipCtrl, tooltipData);

            // 核心：强制走 refreshCardData: true，确保 SetupCardData 同步刷新 _currentCard、cardType 与 AssignTooltipFrame
            object handler = _ttcCardTypeHandlerField?.GetValue(_detachedTooltipCtrl);
            if (handler != null && _handlerRenderCardContentsMethod != null)
            {
                _handlerRenderCardContentsMethod.Invoke(handler, new object[] { _detachedTooltipCtrl, tooltipData, true });
            }

            ApplyDetachedTooltipVisibilityAndLayout(reApplyLockAndStrategy: false);

            // 根治首次激活检视弹窗时 Unity 延后执行 CardTooltipController.Start() 将 CanvasGroup.alpha 打回 0 的隐身 Bug：
            // 仅在首次 activeInHierarchy 渲染后做一次性两帧落定（覆盖任意 ScriptExecutionOrder），落定后置 _tooltipActiveStartSettled = true，零常驻轮询
            if (!_tooltipActiveStartSettled
                && !_tooltipStartSettleQueued
                && _detachedTooltipGo != null
                && _detachedTooltipGo.activeInHierarchy)
            {
                _tooltipStartSettleQueued = true;
                MainThreadDispatcher.EnqueueNextFrame(() => SettleDetachedTooltipAfterFirstActiveStart(pass: 0));
            }
        }
        catch (Exception ex)
        {
            _lastTooltipBoundsInfo = "fallback:ex=" + ex.GetType().Name + ":" + ex.Message;
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalPreviewStage] 脱管详情框渲染异常（自动回退兜底详情）: " + ex.Message);
            ActivateFallbackDetailPanel();
        }
    }

    private void SettleDetachedTooltipAfterFirstActiveStart(int pass)
    {
        if (_disposed || _detachedTooltipCtrl == null || _detachedTooltipGo == null)
        {
            _tooltipStartSettleQueued = false;
            return;
        }

        // 若中途弹窗被关闭，释放排队标记，待下次真正激活时再完成首次 Start() 落定
        if (!_detachedTooltipGo.activeInHierarchy)
        {
            _tooltipStartSettleQueued = false;
            return;
        }

        try
        {
            ApplyDetachedTooltipVisibilityAndLayout(reApplyLockAndStrategy: true);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalPreviewStage.SettleAfterStart", ex);
        }

        if (pass == 0)
        {
            MainThreadDispatcher.EnqueueNextFrame(() => SettleDetachedTooltipAfterFirstActiveStart(pass: 1));
            return;
        }

        _tooltipActiveStartSettled = true;
        _tooltipStartSettleQueued = false;
    }

    private void ApplyDetachedTooltipVisibilityAndLayout(bool reApplyLockAndStrategy)
    {
        if (_detachedTooltipCtrl == null || _detachedTooltipGo == null) return;

        if (reApplyLockAndStrategy)
        {
            // 防止 CardTooltipController.Start() 在首次激活时恢复位移策略、锁卡容器或桌面端缩微缩放
            try { _ttcPositioningStrategyField?.SetValue(_detachedTooltipCtrl, null); } catch { }
            try { _btcStandardScaleField?.SetValue(_detachedTooltipCtrl, Vector3.one); } catch { }
            try { _btcZoomScaleField?.SetValue(_detachedTooltipCtrl, Vector3.one); } catch { }
            if (_ttcLockModeContainerField?.GetValue(_detachedTooltipCtrl) is GameObject lockGo && lockGo != null && lockGo.activeSelf)
                lockGo.SetActive(false);
            if (_ttcLockModeCanvasField?.GetValue(_detachedTooltipCtrl) is Canvas lockCanvas && lockCanvas != null && lockCanvas.enabled)
                lockCanvas.enabled = false;
        }

        // RenderCardUI(L87) 每次都会重新调用 _legendRenderer.RenderLegend 激活外部关键词托盘/底部图例，
        // 此处立刻强力收起并停用其 GameObject，彻底杜绝右上角巨大残影与底部溢出覆盖底栏按钮！
        ForceHideLegendOverlays(_detachedTooltipCtrl);

        // 显式确保主详情面板 CanvasGroup alpha=1，且透传滚轮射线给右侧舞台 ScrollRect
        _btcToggleCanvasGroupMethod?.Invoke(_detachedTooltipCtrl, new object[] { true });
        var allGroups = _detachedTooltipGo.GetComponentsInChildren<CanvasGroup>(includeInactive: false);
        for (int i = 0; i < allGroups.Length; i++)
        {
            if (allGroups[i] == null) continue;
            allGroups[i].alpha = 1f;
            allGroups[i].interactable = false;
            allGroups[i].blocksRaycasts = false;
        }

        // 强制全部可见 Graphic 接受 RectMask2D 裁切（根治原版 Prefab 中 maskable=false 的 TMP/Image 越界盖住上下控件）
        EnforceTooltipRectMaskClipping();

        // 清除沿途 3D 缩微与偏移，并按宽高双维度联合适配缩放：
        // 原版顶部标签条（大型/科技/武器）上探约 74px，底部售价条下探约 54px，左侧冷却表盘外探约 52px
        RectTransform panelRt = ResolvePrimaryTooltipContentRect();
        ResetTransformChainToOverlay(_detachedTooltipGo.transform, panelRt);

        if (panelRt == null)
        {
            _lastTooltipBoundsInfo = "fallback:no_panel_rt";
            ActivateFallbackDetailPanel();
            return;
        }

        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(panelRt);

        float availW = _tooltipViewportRoot != null && _tooltipViewportRoot.rect.width > 120f
            ? _tooltipViewportRoot.rect.width
            : 560f;
        float availH = _tooltipViewportRoot != null && _tooltipViewportRoot.rect.height > 120f
            ? _tooltipViewportRoot.rect.height
            : 520f;
        float rawW = Mathf.Max(panelRt.rect.width, LayoutUtility.GetPreferredWidth(panelRt), 360f);
        float rawH = Mathf.Max(panelRt.rect.height, LayoutUtility.GetPreferredHeight(panelRt), 260f);

        const float topProtrudeUnscaled = 74f;
        const float bottomProtrudeUnscaled = 54f;
        float scaleByW = (availW - 76f) / rawW;
        float scaleByH = (availH - 28f) / (rawH + topProtrudeUnscaled + bottomProtrudeUnscaled);
        float scale = Mathf.Clamp(Mathf.Min(scaleByW, scaleByH), 0.50f, 0.84f);

        float topPad = topProtrudeUnscaled * scale + 12f;
        float bottomPad = bottomProtrudeUnscaled * scale + 16f;
        float totalVisualH = topPad + rawH * scale + bottomPad;

        // 短卡在右侧舞台内做柔和垂直居中，与左侧 2D 实体卡自然呼应；高卡自动紧贴顶部安全边距零裁切
        float extraCenterY = Mathf.Max(0f, (availH - totalVisualH) * 0.42f);
        float anchorY = -(topPad + extraCenterY);

        panelRt.localScale = new Vector3(scale, scale, 1f);
        panelRt.anchoredPosition3D = new Vector3(32f, anchorY, 0f);

        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(panelRt);

        // 重建后再次核实 TMP 换行后的真实高度，必要时二次收紧缩放确保底栏售价条不被裁出视口
        float finalRawH = Mathf.Max(panelRt.rect.height, LayoutUtility.GetPreferredHeight(panelRt), rawH);
        if (finalRawH > rawH + 16f)
        {
            float adjScaleByH = (availH - 28f) / (finalRawH + topProtrudeUnscaled + bottomProtrudeUnscaled);
            float adjScale = Mathf.Clamp(Mathf.Min(scaleByW, adjScaleByH), 0.50f, 0.84f);
            if (adjScale < scale - 0.01f)
            {
                scale = adjScale;
                topPad = topProtrudeUnscaled * scale + 12f;
                bottomPad = bottomProtrudeUnscaled * scale + 16f;
                totalVisualH = topPad + finalRawH * scale + bottomPad;
                extraCenterY = Mathf.Max(0f, (availH - totalVisualH) * 0.42f);
                anchorY = -(topPad + extraCenterY);
                panelRt.localScale = new Vector3(scale, scale, 1f);
                panelRt.anchoredPosition3D = new Vector3(32f, anchorY, 0f);
                Canvas.ForceUpdateCanvases();
            }
        }

        if (_tooltipContentRoot != null)
        {
            float contentH = Mathf.Max(availH, topPad + finalRawH * scale + bottomPad);
            _tooltipContentRoot.sizeDelta = new Vector2(_tooltipContentRoot.sizeDelta.x, contentH);
        }
        if (_tooltipScrollRect != null)
        {
            _tooltipScrollRect.verticalNormalizedPosition = 1f;
        }

        // 实时像素边界与可见文本自检（0 像素防黑框熔断）
        VerifyTooltipVisibilityOrFallback(panelRt, scale);
    }

    private void ForceHideLegendOverlays(Component ctrl)
    {
        if (ctrl == null) return;
        try
        {
            object legendRenderer = _ttcLegendRendererField?.GetValue(ctrl);
            if (legendRenderer != null)
            {
                _legendRendererHideAllMethod ??= legendRenderer.GetType().GetMethod("HideAll", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _legendRendererHideAllMethod?.Invoke(legendRenderer, null);
            }
        }
        catch { }

        ForceDisableSubComponent(_ttcLegendTrayProp?.GetValue(ctrl));
        ForceDisableSubComponent(_ttcLegendCompProp?.GetValue(ctrl));
        ForceDisableSubComponent(_ttcNestedTooltipField?.GetValue(ctrl));
    }

    private static void ForceDisableSubComponent(object obj)
    {
        if (obj == null) return;
        InvokeHideIfPresent(obj);
        if (obj is Component comp && comp != null && comp.gameObject != null)
        {
            if (comp.gameObject.activeSelf) comp.gameObject.SetActive(false);
        }
        else if (obj is GameObject go && go != null)
        {
            if (go.activeSelf) go.SetActive(false);
        }
    }

    private void EnforceTooltipRectMaskClipping()
    {
        if (_detachedTooltipGo == null) return;
        try
        {
            // 若原版动态生成的子项带出了嵌套 Canvas，一律剥离防止绕过 RectMask2D
            var extraCanvases = _detachedTooltipGo.GetComponentsInChildren<Canvas>(includeInactive: false);
            for (int i = 0; i < extraCanvases.Length; i++)
            {
                var c = extraCanvases[i];
                if (c == null) continue;
                var gr = c.GetComponent<GraphicRaycaster>();
                if (gr != null) SafeDestroyComponent(gr);
                var cs = c.GetComponent<CanvasScaler>();
                if (cs != null) SafeDestroyComponent(cs);
                SafeDestroyComponent(c);
            }

            var graphics = _detachedTooltipGo.GetComponentsInChildren<MaskableGraphic>(includeInactive: false);
            for (int i = 0; i < graphics.Length; i++)
            {
                var g = graphics[i];
                if (g == null) continue;
                if (!g.maskable)
                {
                    g.maskable = true;
                }
                g.RecalculateMasking();
            }
        }
        catch { }
    }

    private void VerifyTooltipVisibilityOrFallback(RectTransform panelRt, float appliedScale)
    {
        string hdr = string.Empty;
        try
        {
            if (_btcHeaderTextField?.GetValue(_detachedTooltipCtrl) is TMP_Text hdrTmp && hdrTmp != null)
            {
                hdr = hdrTmp.text ?? string.Empty;
            }
        }
        catch { }

        float effAlpha = 1f;
        if (_btcTooltipCanvasGroupField?.GetValue(_detachedTooltipCtrl) is CanvasGroup cg && cg != null)
        {
            effAlpha = cg.alpha;
        }

        int visibleTmps = 0;
        int visibleImgs = 0;
        var tmps = _detachedTooltipGo.GetComponentsInChildren<TMP_Text>(includeInactive: false);
        for (int i = 0; i < tmps.Length; i++)
        {
            var t = tmps[i];
            if (t != null && t.enabled && t.color.a > 0.05f && !string.IsNullOrWhiteSpace(t.text))
            {
                visibleTmps++;
            }
        }
        var imgs = _detachedTooltipGo.GetComponentsInChildren<Image>(includeInactive: false);
        for (int i = 0; i < imgs.Length; i++)
        {
            var im = imgs[i];
            if (im != null && im.enabled && im.color.a > 0.05f)
            {
                visibleImgs++;
            }
        }

        panelRt.GetWorldCorners(_worldCornersScratch);
        float worldW = Mathf.Abs(_worldCornersScratch[2].x - _worldCornersScratch[0].x);
        float worldH = Mathf.Abs(_worldCornersScratch[2].y - _worldCornersScratch[0].y);
        float rectW = panelRt.rect.width;
        float rectH = panelRt.rect.height;

        bool looksInvisible = effAlpha < 0.5f || visibleTmps == 0 || (rectW < 40f && worldW < 40f) || (rectH < 40f && worldH < 40f);
        _lastTooltipBoundsInfo =
            $"native={(looksInvisible ? "FALLBACK" : "OK")}|hdr={hdr}|rect={rectW:F0}x{rectH:F0}|world={worldW:F0}x{worldH:F0}|scale={appliedScale:F2}|alpha={effAlpha:F2}|tmpVis={visibleTmps}|imgVis={visibleImgs}";

        if (looksInvisible)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalPreviewStage] 脱管原生详情框自检不可见，自动切至本体风兜底卡: " + _lastTooltipBoundsInfo);
            ActivateFallbackDetailPanel();
        }
    }

    private void ActivateFallbackDetailPanel()
    {
        if (_detachedTooltipGo != null) _detachedTooltipGo.SetActive(false);
        if (_fallbackDetailRoot != null)
        {
            _fallbackDetailRoot.SetActive(true);
            if (_fallbackDetailRoot.transform is RectTransform frt)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(frt);
                if (_tooltipContentRoot != null)
                {
                    float minH = _tooltipViewportRoot != null && _tooltipViewportRoot.rect.height > 100f
                        ? _tooltipViewportRoot.rect.height
                        : 420f;
                    _tooltipContentRoot.sizeDelta = new Vector2(_tooltipContentRoot.sizeDelta.x, Mathf.Max(minH, frt.rect.height + 24f));
                }
            }
        }
    }

    // ── 合成历史 TCardItem / TCardSkill + ItemCard / SkillCard 工厂 ──────────

    private static (TCardBase Template, Card Instance, HistoricalPreviewTag Tag) BuildSyntheticCardAndTemplate(
        HistoricalCardDetail detail,
        HistoricalRevisionDto rev,
        ETier selectedTier,
        EEnchantmentType? selectedEnchantment,
        bool useZh)
    {
        Guid tplGuid = Guid.TryParse(detail.TemplateId, out var parsedGuid) ? parsedGuid : Guid.Empty;
        bool isSkill = detail.CardType == 1;
        ETier startingTier = ParseTier(rev.StartingTier);
        ECardSize size = isSkill ? ECardSize.Small : ParseSize(rev.Size);

        var heroes = new HashSet<EHero>();
        if (detail.Heroes != null)
        {
            for (int i = 0; i < detail.Heroes.Count; i++)
            {
                if (TryParseHero(detail.Heroes[i], out var h)) heroes.Add(h);
            }
        }
        if (heroes.Count == 0) heroes.Add(EHero.Common);

        // Layer 1 标签防火墙：仅纳入官方 ECardTag，严禁写入 "Tiny"
        var tags = new HashSet<ECardTag>();
        if (rev.Tags != null)
        {
            for (int i = 0; i < rev.Tags.Count; i++)
            {
                string raw = rev.Tags[i]?.Trim();
                if (string.IsNullOrEmpty(raw) || string.Equals(raw, "Tiny", StringComparison.OrdinalIgnoreCase)) continue;
                if (Enum.TryParse<ECardTag>(raw, ignoreCase: true, out var et))
                {
                    tags.Add(et);
                }
            }
        }

        string titleText = useZh
            ? (!string.IsNullOrWhiteSpace(rev.TitleZh) ? rev.TitleZh : detail.TitleZh)
            : (!string.IsNullOrWhiteSpace(rev.TitleEn) ? rev.TitleEn : detail.TitleEn);
        if (string.IsNullOrWhiteSpace(titleText))
            titleText = !string.IsNullOrWhiteSpace(detail.TitleZh) ? detail.TitleZh : detail.TitleEn;

        // 构造 TTooltip（全部采用空 Key + Prerequisites = null，防 20.3 词典覆盖与主大厅 Data.Run == null NRE）
        var allTooltips = new List<TTooltip>();
        var tiersDict = new Dictionary<ETier, TCardTier>();
        var orderedTiers = new[] { ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond, ETier.Legendary };

        // 基础回退属性（解析 CooldownText / AmmoText / MulticastText / CritText 保底）
        var baseFallbackAttrs = ParseTextFallbackAttributes(rev);

        foreach (ETier t in orderedTiers)
        {
            if (rev.Tiers == null || !rev.Tiers.TryGetValue(t.ToString(), out var tierDto) || tierDto == null)
                continue;

            var attrs = new Dictionary<ECardAttributeType, int>(baseFallbackAttrs);
            if (tierDto.Attributes != null)
            {
                foreach (var kv in tierDto.Attributes)
                {
                    if (Enum.TryParse<ECardAttributeType>(kv.Key, ignoreCase: true, out var attrType))
                    {
                        int v = (int)Math.Round(kv.Value);
                        if (v <= 0 && PositiveOnlyGemAttributes.Contains(attrType)) continue;
                        attrs[attrType] = v;
                    }
                }
            }

            var tooltipIds = new List<int>();
            List<string> activeLines = PickLocalizedLines(useZh, tierDto.ActiveTooltipsZh, tierDto.ActiveTooltipsEn);
            for (int i = 0; i < activeLines.Count; i++)
            {
                string line = SanitizeTooltipText(activeLines[i]);
                if (string.IsNullOrEmpty(line)) continue;
                tooltipIds.Add(allTooltips.Count);
                allTooltips.Add(new TTooltip
                {
                    TooltipType = ETooltipType.Active,
                    Prerequisites = null,
                    Content = new TLocalizableText { Key = string.Empty, Text = line },
                });
            }

            List<string> passiveLines = PickLocalizedLines(useZh, tierDto.PassiveTooltipsZh, tierDto.PassiveTooltipsEn);
            for (int i = 0; i < passiveLines.Count; i++)
            {
                string line = SanitizeTooltipText(passiveLines[i]);
                if (string.IsNullOrEmpty(line)) continue;
                tooltipIds.Add(allTooltips.Count);
                allTooltips.Add(new TTooltip
                {
                    TooltipType = ETooltipType.Passive,
                    Prerequisites = null,
                    Content = new TLocalizableText { Key = string.Empty, Text = line },
                });
            }

            tiersDict[t] = new TCardTier
            {
                Attributes = attrs,
                TooltipIds = tooltipIds,
            };
        }

        // 修订 7-2 & 10-3 铁律：Legendary 卡强制保障 ('Diamond', 'Legendary') 双键，兼容 CardTooltipData.cs:651 映射
        if (tiersDict.TryGetValue(ETier.Legendary, out var legTier) && !tiersDict.ContainsKey(ETier.Diamond))
        {
            tiersDict[ETier.Diamond] = legTier;
        }
        else if (startingTier == ETier.Legendary && tiersDict.TryGetValue(ETier.Diamond, out var diaTier) && !tiersDict.ContainsKey(ETier.Legendary))
        {
            tiersDict[ETier.Legendary] = diaTier;
        }

        // 若某历史态恰好缺少选中品阶，回退到最接近的有效品阶
        ETier effectiveTier = selectedTier;
        if (tiersDict.Count > 0 && !tiersDict.ContainsKey(effectiveTier))
        {
            effectiveTier = FindNearestAvailableTier(tiersDict, selectedTier);
        }

        var loc = new TCardLocalization
        {
            Title = new TLocalizableText { Key = string.Empty, Text = titleText ?? string.Empty },
            Tooltips = allTooltips,
        };

        // 构造附魔表（纯原生风格，0 温和灰字提示）
        Dictionary<EEnchantmentType, TEnchantment> enchDict = null;
        if (!isSkill && rev.Enchantments != null && rev.Enchantments.Count > 0)
        {
            enchDict = new Dictionary<EEnchantmentType, TEnchantment>();
            foreach (var kv in rev.Enchantments)
            {
                if (!Enum.TryParse<EEnchantmentType>(kv.Key, ignoreCase: true, out var enchType) || kv.Value == null)
                    continue;

                var eAttrs = new Dictionary<ECardAttributeType, int>();
                if (kv.Value.AttributeDelta != null)
                {
                    foreach (var akv in kv.Value.AttributeDelta)
                    {
                        if (Enum.TryParse<ECardAttributeType>(akv.Key, ignoreCase: true, out var ea))
                        {
                            int v = (int)Math.Round(akv.Value);
                            if (v <= 0 && PositiveOnlyGemAttributes.Contains(ea)) continue;
                            eAttrs[ea] = v;
                        }
                    }
                }

                string enchText = useZh
                    ? (!string.IsNullOrWhiteSpace(kv.Value.TooltipZh) ? kv.Value.TooltipZh : kv.Value.TooltipEn)
                    : (!string.IsNullOrWhiteSpace(kv.Value.TooltipEn) ? kv.Value.TooltipEn : kv.Value.TooltipZh);

                var eTooltips = new List<TTooltip>();
                if (!string.IsNullOrWhiteSpace(enchText))
                {
                    string[] split = enchText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int s = 0; s < split.Length; s++)
                    {
                        string cleaned = SanitizeTooltipText(split[s]);
                        if (string.IsNullOrEmpty(cleaned)) continue;
                        eTooltips.Add(new TTooltip
                        {
                            TooltipType = ETooltipType.Passive,
                            Prerequisites = null,
                            Content = new TLocalizableText { Key = string.Empty, Text = cleaned },
                        });
                    }
                }

                enchDict[enchType] = new TEnchantment
                {
                    Attributes = eAttrs,
                    Localization = new TEnchantmentLocalization { Tooltips = eTooltips },
                };
            }
        }

        TCardBase tpl = isSkill
            ? new TCardSkill
            {
                Id = tplGuid,
                Version = rev.VersionTag ?? "1.0.0",
                InternalName = detail.TitleEn ?? string.Empty,
                StartingTier = startingTier,
                Size = ECardSize.Small,
                Type = ECardType.Skill,
                Heroes = heroes,
                Tags = tags,
                ArtKey = detail.ArtKey ?? string.Empty,
                Localization = loc,
                Tiers = tiersDict,
            }
            : new TCardItem
            {
                Id = tplGuid,
                Version = rev.VersionTag ?? "1.0.0",
                InternalName = detail.TitleEn ?? string.Empty,
                StartingTier = startingTier,
                Size = size,
                Type = ECardType.Item,
                Heroes = heroes,
                Tags = tags,
                ArtKey = detail.ArtKey ?? string.Empty,
                Localization = loc,
                Tiers = tiersDict,
                Enchantments = enchDict,
                Quests = null,
            };

        // 合并当前选中品阶属性 + 附魔属性增量（同时记录起始品阶快照供比例派生附魔按当前品阶动态重算）
        var startTierAttrs = BuildResolvedTierAttributes(orderedTiers, tiersDict, baseFallbackAttrs, startingTier);
        var curTierAttrs = BuildResolvedTierAttributes(orderedTiers, tiersDict, baseFallbackAttrs, effectiveTier);
        var cardAttrs = new Dictionary<ECardAttributeType, int>(curTierAttrs);

        if (!isSkill && selectedEnchantment.HasValue && enchDict != null
            && enchDict.TryGetValue(selectedEnchantment.Value, out var selEnch) && selEnch?.Attributes != null)
        {
            HistoricalEnchantDto selEnchDto = null;
            rev.Enchantments?.TryGetValue(selectedEnchantment.Value.ToString(), out selEnchDto);

            var scaledAttrs = new Dictionary<ECardAttributeType, int>(selEnch.Attributes.Count);
            foreach (var kv in selEnch.Attributes)
            {
                if (kv.Value <= 0 && PositiveOnlyGemAttributes.Contains(kv.Key)) continue;
                int resolvedVal = ResolveScaledEnchantmentPreviewAttr(
                    kv.Key,
                    kv.Value,
                    selEnchDto,
                    startTierAttrs,
                    curTierAttrs);
                if (resolvedVal <= 0 && PositiveOnlyGemAttributes.Contains(kv.Key)) continue;
                scaledAttrs[kv.Key] = resolvedVal;
                cardAttrs[kv.Key] = resolvedVal;
            }
            // 同步就地更新合成模板的附魔属性表（TEnchantment.Attributes 为 init-only，不可替换引用）
            selEnch.Attributes.Clear();
            foreach (var skv in scaledAttrs)
            {
                selEnch.Attributes[skv.Key] = skv.Value;
            }
        }
        // 最终清洗：彻底禁止 <= 0 的宝石属性流入 ItemCard.Attributes
        var removeZeroKeys = new List<ECardAttributeType>();
        foreach (var kv in cardAttrs)
        {
            if (kv.Value <= 0 && PositiveOnlyGemAttributes.Contains(kv.Key))
            {
                removeZeroKeys.Add(kv.Key);
            }
        }
        for (int i = 0; i < removeZeroKeys.Count; i++)
        {
            cardAttrs.Remove(removeZeroKeys[i]);
        }

        // 修订 7-2：直接 new ItemCard / SkillCard，彻底绕过 DTOUtils.CreateCard 回绑 20.3 模板！
        string synthInstId = $"hist-preview-{detail.TemplateId}-{rev.StateKey}-{effectiveTier}-{selectedEnchantment?.ToString() ?? "none"}";
        Card card = isSkill
            ? new SkillCard
            {
                InstanceId = new InstanceId(synthInstId),
                TemplateId = tplGuid,
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = effectiveTier,
                Tags = new HashSet<ECardTag>(tags),
                Heroes = new HashSet<EHero>(heroes),
                Attributes = cardAttrs,
                Owner = null,
                Template = tpl,
            }
            : new ItemCard
            {
                InstanceId = new InstanceId(synthInstId),
                TemplateId = tplGuid,
                Type = ECardType.Item,
                Size = size,
                Tier = effectiveTier,
                Tags = new HashSet<ECardTag>(tags),
                Heroes = new HashSet<EHero>(heroes),
                Attributes = cardAttrs,
                Owner = null,
                Template = tpl,
                Enchantment = selectedEnchantment,
            };

        var tag = new HistoricalPreviewTag(
            detail.TemplateId ?? string.Empty,
            rev.StateKey ?? string.Empty,
            rev.VersionTag ?? string.Empty,
            clearQuests: true);

        HistoricalPreviewRegistry.Mark(card, tag);
        HistoricalPreviewRegistry.Mark(tpl, tag);

        return (tpl, card, tag);
    }

    private static readonly ECardAttributeType[] PrimaryScaleSourceAttrs =
    {
        ECardAttributeType.DamageAmount,
        ECardAttributeType.ShieldApplyAmount,
        ECardAttributeType.HealAmount,
        ECardAttributeType.BurnApplyAmount,
        ECardAttributeType.PoisonApplyAmount,
        ECardAttributeType.RegenApplyAmount,
    };

    private static Dictionary<ECardAttributeType, int> BuildResolvedTierAttributes(
        ETier[] orderedTiers,
        Dictionary<ETier, TCardTier> tiersDict,
        Dictionary<ECardAttributeType, int> baseFallbackAttrs,
        ETier targetTier)
    {
        var map = new Dictionary<ECardAttributeType, int>(baseFallbackAttrs);
        foreach (ETier t in orderedTiers)
        {
            if (t > targetTier) break;
            if (tiersDict.TryGetValue(t, out var tt) && tt?.Attributes != null)
            {
                foreach (var kv in tt.Attributes) map[kv.Key] = kv.Value;
            }
        }
        if (tiersDict.TryGetValue(targetTier, out var exactTier) && exactTier?.Attributes != null)
        {
            foreach (var kv in exactTier.Attributes) map[kv.Key] = kv.Value;
        }
        return map;
    }

    /// <summary>
    /// 按当前预览品阶的主属性动态重算比例派生附魔值（例如轨道炮 1.0.0 白银 300 伤害 -> 黄金 450 伤害，
    /// 炽焰 10% 伤害灼烧由 30 自动重算为 45；静态固定值附魔严格保持不变）。
    /// </summary>
    private static int ResolveScaledEnchantmentPreviewAttr(
        ECardAttributeType attr,
        int rawStartVal,
        HistoricalEnchantDto enchDto,
        Dictionary<ECardAttributeType, int> startTierAttrs,
        Dictionary<ECardAttributeType, int> curTierAttrs)
    {
        if (rawStartVal <= 0 || enchDto == null || startTierAttrs == null || curTierAttrs == null)
            return rawStartVal;

        // 仅对数值型主效果宝石做动态比例缩放，固定机制（暴击/多重/减速/冰冻/加速/冷却）严禁盲目放大
        if (attr != ECardAttributeType.BurnApplyAmount
            && attr != ECardAttributeType.PoisonApplyAmount
            && attr != ECardAttributeType.ShieldApplyAmount
            && attr != ECardAttributeType.HealAmount
            && attr != ECardAttributeType.DamageAmount
            && attr != ECardAttributeType.RegenApplyAmount)
        {
            return rawStartVal;
        }

        string tip = ((enchDto.TooltipZh ?? string.Empty) + " " + (enchDto.TooltipEn ?? string.Empty)).ToLowerInvariant();
        bool hasTenPercent = tip.Contains("10%");
        bool hasFiftyPercent = tip.Contains("50%") || tip.Contains("一半") || tip.Contains("half");
        bool hasDouble = tip.Contains("双倍") || tip.Contains("两倍") || tip.Contains("翻倍") || tip.Contains("double");
        bool hasEqualRef = tip.Contains("等于") || tip.Contains("等同") || tip.Contains("等量") || tip.Contains("equal to") || tip.Contains("equal");
        if (!hasTenPercent && !hasFiftyPercent && !hasDouble && !hasEqualRef)
        {
            return rawStartVal;
        }

        // 按附魔文案优先推测源属性，其次按起始品阶比例关系精确匹配
        ECardAttributeType? matchedSource = TryMatchScaleSourceAttr(
            tip,
            rawStartVal,
            hasTenPercent,
            hasFiftyPercent,
            hasDouble,
            hasEqualRef,
            startTierAttrs);

        if (!matchedSource.HasValue) return rawStartVal;
        if (!startTierAttrs.TryGetValue(matchedSource.Value, out int startSrc) || startSrc <= 0) return rawStartVal;
        if (!curTierAttrs.TryGetValue(matchedSource.Value, out int curSrc) || curSrc <= 0 || curSrc == startSrc)
            return rawStartVal;

        if (hasTenPercent && Math.Abs(rawStartVal - Math.Round(startSrc * 0.1)) <= 1)
        {
            return Math.Max(1, (int)Math.Round(curSrc * 0.1));
        }
        if (hasFiftyPercent && Math.Abs(rawStartVal - Math.Round(startSrc * 0.5)) <= 1)
        {
            return Math.Max(1, (int)Math.Round(curSrc * 0.5));
        }
        if (hasDouble && Math.Abs(rawStartVal - startSrc * 2) <= 2)
        {
            return Math.Max(1, curSrc * 2);
        }
        if (hasEqualRef && !hasTenPercent && !hasFiftyPercent && Math.Abs(rawStartVal - startSrc) <= 2)
        {
            return Math.Max(1, curSrc);
        }

        double ratio = (double)curSrc / startSrc;
        return Math.Max(1, (int)Math.Round(rawStartVal * ratio));
    }

    private static ECardAttributeType? TryMatchScaleSourceAttr(
        string tipLower,
        int rawStartVal,
        bool hasTenPercent,
        bool hasFiftyPercent,
        bool hasDouble,
        bool hasEqualRef,
        Dictionary<ECardAttributeType, int> startTierAttrs)
    {
        // 先检查在起始阶与 rawStartVal 形成精确倍数关系的主属性（0.1x / 0.5x / 1x / 2x）
        for (int i = 0; i < PrimaryScaleSourceAttrs.Length; i++)
        {
            ECardAttributeType cand = PrimaryScaleSourceAttrs[i];
            if (!startTierAttrs.TryGetValue(cand, out int sv) || sv <= 0) continue;

            if (hasTenPercent && Math.Abs(rawStartVal - Math.Round(sv * 0.1)) <= 1) return cand;
            if (hasFiftyPercent && Math.Abs(rawStartVal - Math.Round(sv * 0.5)) <= 1) return cand;
            if (hasDouble && Math.Abs(rawStartVal - sv * 2) <= 2) return cand;
            if (hasEqualRef && !hasTenPercent && !hasFiftyPercent && Math.Abs(rawStartVal - sv) <= 2) return cand;
        }

        // 回退按文案明确提及的源属性词匹配
        if ((tipLower.Contains("伤害") || tipLower.Contains("damage")) && startTierAttrs.TryGetValue(ECardAttributeType.DamageAmount, out int d) && d > 0)
            return ECardAttributeType.DamageAmount;
        if ((tipLower.Contains("护盾") || tipLower.Contains("shield")) && startTierAttrs.TryGetValue(ECardAttributeType.ShieldApplyAmount, out int s) && s > 0)
            return ECardAttributeType.ShieldApplyAmount;
        if ((tipLower.Contains("治疗") || tipLower.Contains("heal")) && startTierAttrs.TryGetValue(ECardAttributeType.HealAmount, out int h) && h > 0)
            return ECardAttributeType.HealAmount;
        if ((tipLower.Contains("灼烧") || tipLower.Contains("burn")) && startTierAttrs.TryGetValue(ECardAttributeType.BurnApplyAmount, out int b) && b > 0)
            return ECardAttributeType.BurnApplyAmount;
        if ((tipLower.Contains("剧毒") || tipLower.Contains("poison")) && startTierAttrs.TryGetValue(ECardAttributeType.PoisonApplyAmount, out int p) && p > 0)
            return ECardAttributeType.PoisonApplyAmount;

        return null;
    }

    private static object CreateSyntheticTooltipData(Card syntheticCard, TCardBase syntheticTemplate, HistoricalPreviewTag tag)
    {
        if (_cardTooltipDataType == null || syntheticCard == null || syntheticTemplate == null) return null;
        try
        {
            object td = _cardTooltipDataCtor3 != null
                ? _cardTooltipDataCtor3.Invoke(new object[] { syntheticCard, syntheticTemplate, null })
                : _cardTooltipDataCtor2?.Invoke(new object[] { syntheticCard, syntheticTemplate });
            if (td != null && tag != null)
            {
                HistoricalPreviewRegistry.Mark(td, tag);
            }
            return td;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[HistoricalPreviewStage] 构造 CardTooltipData 异常: " + ex.Message);
            return null;
        }
    }

    // ── 占位卡面与首帧兜底详情（绝不黑框 / 绝不空白）────────────────────────────

    private void BuildPlaceholderCard()
    {
        if (_cardSlotRoot == null) return;
        BazaarNativeSkin.EnsureInitialized();

        _placeholderCardRoot = new GameObject("StagePlaceholderCard", typeof(RectTransform), typeof(Image));
        _placeholderCardRoot.transform.SetParent(_cardSlotRoot, false);
        _placeholderCardRoot.layer = _cardSlotRoot.gameObject.layer;

        var rt = (RectTransform)_placeholderCardRoot.transform;
        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(256f, 340f);

        _placeholderFrameImg = _placeholderCardRoot.GetComponent<Image>();
        _placeholderFrameImg.sprite = BazaarNativeSkin.GoldEdgeSprite;
        _placeholderFrameImg.type = Image.Type.Sliced;
        _placeholderFrameImg.color = BazaarNativeSkin.ColAccentGold;
        _placeholderFrameImg.raycastTarget = false;

        var artGo = new GameObject("ThumbArt", typeof(RectTransform), typeof(RawImage));
        artGo.transform.SetParent(_placeholderCardRoot.transform, false);
        artGo.layer = _placeholderCardRoot.layer;
        var artRt = (RectTransform)artGo.transform;
        artRt.anchorMin = Vector2.zero;
        artRt.anchorMax = Vector2.one;
        artRt.offsetMin = new Vector2(5f, 5f);
        artRt.offsetMax = new Vector2(-5f, -5f);

        _placeholderArtImg = artGo.GetComponent<RawImage>();
        _placeholderArtImg.color = BazaarNativeSkin.ColPanelDark;
        _placeholderArtImg.raycastTarget = false;
        _placeholderCardRoot.SetActive(false);
    }

    private void ShowPlaceholderCard(ECardSize size, bool isSkill, ETier tier, Texture2D thumb)
    {
        if (_placeholderCardRoot == null) return;
        SetOnlyActiveShell(null);
        var rt = (RectTransform)_placeholderCardRoot.transform;
        rt.sizeDelta = GetStageCardDimensions(ResolveSlotKind(isSkill, size));

        if (_placeholderFrameImg != null)
        {
            _placeholderFrameImg.color = GetTierFrameColor(tier);
        }
        if (_placeholderArtImg != null)
        {
            _placeholderArtImg.texture = thumb;
            _placeholderArtImg.color = thumb != null ? Color.white : BazaarNativeSkin.ColPanelDark;
        }
        _placeholderCardRoot.SetActive(true);
    }

    private void BuildFallbackDetailCard()
    {
        if (_tooltipContentRoot == null) return;
        BazaarNativeSkin.EnsureInitialized();

        _fallbackDetailRoot = new GameObject("FallbackTooltipPanel", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
        _fallbackDetailRoot.transform.SetParent(_tooltipContentRoot, false);
        _fallbackDetailRoot.layer = _tooltipContentRoot.gameObject.layer;

        var rt = (RectTransform)_fallbackDetailRoot.transform;
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(1f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.offsetMin = new Vector2(10f, 0f);
        rt.offsetMax = new Vector2(-10f, -10f);

        _fallbackDetailBg = _fallbackDetailRoot.GetComponent<Image>();
        _fallbackDetailBg.raycastTarget = false;

        var frameGo = new GameObject("Frame", typeof(RectTransform), typeof(Image));
        frameGo.transform.SetParent(_fallbackDetailRoot.transform, false);
        frameGo.layer = _fallbackDetailRoot.layer;
        var frameRt = (RectTransform)frameGo.transform;
        frameRt.anchorMin = Vector2.zero;
        frameRt.anchorMax = Vector2.one;
        frameRt.offsetMin = Vector2.zero;
        frameRt.offsetMax = Vector2.zero;
        var frameLe = frameGo.AddComponent<LayoutElement>();
        frameLe.ignoreLayout = true;
        _fallbackDetailFrame = frameGo.GetComponent<Image>();
        _fallbackDetailFrame.raycastTarget = false;

        BazaarNativeSkin.ApplyLeatherPanel(_fallbackDetailBg, _fallbackDetailFrame, BazaarNativeSkin.ColPanelSurface, framePpu: 2.2f);

        var vlg = _fallbackDetailRoot.GetComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(20, 20, 18, 18);
        vlg.spacing = 8f;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var csf = _fallbackDetailRoot.GetComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        _fallbackTitleText = CreateFallbackTmp(_fallbackDetailRoot.transform, "Title", 22f, FontStyles.Bold, BazaarNativeSkin.ColInkBright);
        _fallbackMetaText = CreateFallbackTmp(_fallbackDetailRoot.transform, "Meta", 14.5f, FontStyles.Normal, BazaarNativeSkin.ColInkMuted);
        _fallbackBodyText = CreateFallbackTmp(_fallbackDetailRoot.transform, "Body", 16f, FontStyles.Normal, BazaarNativeSkin.ColInk);
        _fallbackDetailRoot.SetActive(false);
    }

    public void RefreshSkin()
    {
        if (_disposed) return;
        if (_fallbackDetailBg != null)
        {
            BazaarNativeSkin.ApplyLeatherPanel(_fallbackDetailBg, _fallbackDetailFrame, BazaarNativeSkin.ColPanelSurface, framePpu: 2.2f);
        }
        if (_placeholderFrameImg != null && BazaarNativeSkin.GoldEdgeSprite != null)
        {
            _placeholderFrameImg.sprite = BazaarNativeSkin.GoldEdgeSprite;
        }
    }

    private TMP_Text CreateFallbackTmp(Transform parent, string name, float size, FontStyles style, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        go.layer = parent.gameObject.layer;
        var tmp = go.AddComponent<TextMeshProUGUI>();
        if (_font != null) tmp.font = _font;
        tmp.fontSize = size;
        tmp.fontStyle = style;
        tmp.color = color;
        tmp.alignment = TextAlignmentOptions.TopLeft;
        tmp.textWrappingMode = TextWrappingModes.Normal;
        tmp.raycastTarget = false;
        return tmp;
    }

    private void UpdateFallbackDetailText(
        HistoricalCardDetail detail,
        HistoricalRevisionDto rev,
        ETier tier,
        EEnchantmentType? enchantment,
        bool useZh)
    {
        if (_fallbackTitleText == null) return;
        string title = useZh
            ? (!string.IsNullOrWhiteSpace(rev.TitleZh) ? rev.TitleZh : detail.TitleZh)
            : (!string.IsNullOrWhiteSpace(rev.TitleEn) ? rev.TitleEn : detail.TitleEn);

        if (enchantment.HasValue && rev.Enchantments != null
            && rev.Enchantments.TryGetValue(enchantment.Value.ToString(), out var eDto)
            && !string.IsNullOrWhiteSpace(eDto?.NameZh))
        {
            title = $"{(useZh ? eDto.NameZh : eDto.Name)} {title}";
        }
        _fallbackTitleText.text = title ?? string.Empty;

        string tagsStr = rev.Tags != null && rev.Tags.Count > 0 ? string.Join(" · ", rev.Tags) : (detail.CardType == 1 ? "技能" : "物品");
        string cdStr = !string.IsNullOrWhiteSpace(rev.CooldownText) ? $"  |  冷却 {rev.CooldownText}" : string.Empty;
        _fallbackMetaText.text = $"{GetTierDisplayZh(tier)}  ·  {GetSizeDisplayZh(rev.Size)}  ·  {tagsStr}{cdStr}";

        var sb = new System.Text.StringBuilder(256);
        if (rev.Tiers != null)
        {
            HistoricalTierDto td = null;
            if (!rev.Tiers.TryGetValue(tier.ToString(), out td))
            {
                foreach (var kv in rev.Tiers) { td = kv.Value; break; }
            }
            if (td != null)
            {
                var act = PickLocalizedLines(useZh, td.ActiveTooltipsZh, td.ActiveTooltipsEn);
                for (int i = 0; i < act.Count; i++) sb.Append("- ").AppendLine(act[i]);
                var pas = PickLocalizedLines(useZh, td.PassiveTooltipsZh, td.PassiveTooltipsEn);
                for (int i = 0; i < pas.Count; i++) sb.AppendLine(pas[i]);
            }
        }
        if (enchantment.HasValue && rev.Enchantments != null
            && rev.Enchantments.TryGetValue(enchantment.Value.ToString(), out var enchDto)
            && enchDto != null)
        {
            string eTip = useZh ? enchDto.TooltipZh : enchDto.TooltipEn;
            if (!string.IsNullOrWhiteSpace(eTip))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine(eTip);
            }
        }
        _fallbackBodyText.text = sb.ToString().Trim();
    }

    // ── 工具与清理辅助 ───────────────────────────────────────────────────────

    private void CancelPendingStageLoad()
    {
        if (_stageLoadCts != null)
        {
            try { _stageLoadCts.Cancel(); } catch { }
            try { _stageLoadCts.Dispose(); } catch { }
            _stageLoadCts = null;
        }
    }

    private void ReleaseActiveStageArtHandleOnly()
    {
        if (_activeStageArtHandle != null)
        {
            try { _activeStageArtHandle.Release(); } catch { }
            _activeStageArtHandle = null;
        }
    }

    private void DestroyActiveStageMaterial()
    {
        if (_activeStageMaterial != null)
        {
            try { UnityEngine.Object.Destroy(_activeStageMaterial); } catch { }
            _activeStageMaterial = null;
        }
    }

    private static void ApplyMaterialKeywords(Material mat, EEnchantmentType? enchantment, bool isFoil)
    {
        if (mat == null) return;
        mat.DisableKeyword(TinyShaderKeyword);
        if (isFoil) mat.EnableKeyword(PremiumShaderKeyword);
        else mat.DisableKeyword(PremiumShaderKeyword);

        if (_applyEnchantmentShaderMethod != null)
        {
            try
            {
                object[] args = { mat, enchantment };
                _applyEnchantmentShaderMethod.Invoke(null, args);
                return;
            }
            catch { }
        }

        mat.DisableKeyword(UnenchantedShaderKeyword);
        foreach (var kv in EnchantmentShaderKeywords)
        {
            mat.DisableKeyword(kv.Value);
        }
        if (enchantment.HasValue && EnchantmentShaderKeywords.TryGetValue(enchantment.Value, out string kw))
        {
            mat.EnableKeyword(kw);
        }
    }

    private static void InvokePreviewShow(Component previewComp, bool show)
    {
        if (previewComp == null || _pbShowMethod == null) return;
        try { _pbShowMethod.Invoke(previewComp, new object[] { show }); }
        catch { }
    }

    private static void DisposeDetachedTooltipLockSub(Component ctrl)
    {
        if (ctrl == null || _ttcLockSubField == null) return;
        try
        {
            if (_ttcLockSubField.GetValue(ctrl) is IDisposable disp)
            {
                disp.Dispose();
            }
            _ttcLockSubField.SetValue(ctrl, null);
        }
        catch { }
    }

    private static void UnsubscribeDetachedTooltipQuestEvents(Component ctrl)
    {
        if (ctrl == null) return;
        TryRemoveEventListener(_evQuestCompletedField, ctrl, _ttcOnQuestsCompletedMethod);
        TryRemoveEventListener(_evQuestUpdatedField, ctrl, _ttcOnQuestsUpdatedMethod);
    }

    private static void TryRemoveEventListener(FieldInfo eventField, Component target, MethodInfo callback)
    {
        if (eventField == null || target == null || callback == null) return;
        try
        {
            object evObj = eventField.GetValue(null);
            if (evObj == null) return;
            var cbParams = callback.GetParameters();
            if (cbParams.Length != 1) return;
            Type actionType = typeof(Action<>).MakeGenericType(cbParams[0].ParameterType);
            MethodInfo removeM = evObj.GetType().GetMethod(
                "RemoveListener",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new[] { actionType },
                null);
            if (removeM == null) return;
            Delegate del = Delegate.CreateDelegate(actionType, target, callback, throwOnBindFailure: false);
            if (del != null)
            {
                removeM.Invoke(evObj, new object[] { del });
            }
        }
        catch { }
    }

    private static void InvokeHideIfPresent(object obj)
    {
        if (obj == null) return;
        try
        {
            if (obj is Component c && c == null) return;
            var hideM = obj.GetType().GetMethod("Hide", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            hideM?.Invoke(obj, null);
        }
        catch { }
    }

    private static AssetReference ResolveVanillaCardUiAssetRef(StageSlotKind kind)
    {
        object assetLoader = ResolveAssetLoaderService();
        if (assetLoader == null) return null;
        FieldInfo fi = kind switch
        {
            StageSlotKind.SmallItem => _alSmallCardUiRefField,
            StageSlotKind.MediumItem => _alMediumCardUiRefField,
            StageSlotKind.LargeItem => _alLargeCardUiRefField,
            StageSlotKind.Skill => _alSkillUiRefField,
            _ => _alMediumCardUiRefField,
        };
        return fi?.GetValue(assetLoader) as AssetReference;
    }

    private static AssetReference ResolveVanillaCardTooltipAssetRef()
    {
        try
        {
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data", "Data");
            var tpProp = dataType?.GetProperty("TooltipParentComponent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object tp = tpProp?.GetValue(null);
            if (tp == null) return null;
            object model = _tpCardTooltipModelField?.GetValue(tp);
            if (model == null) return null;
            if (_nscAssetRefProp == null)
            {
                _nscAssetRefProp = model.GetType().GetProperty("NodeSequenceComponentAssetReference", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            return _nscAssetRefProp?.GetValue(model) as AssetReference;
        }
        catch
        {
            return null;
        }
    }

    private static object ResolveAssetLoaderService()
    {
        if (_assetLoaderType == null) return null;
        try
        {
            Type svcType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services", "Services");
            MethodInfo getGeneric = null;
            if (svcType != null)
            {
                var methods = svcType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == "Get" && methods[i].IsGenericMethodDefinition && methods[i].GetParameters().Length == 0)
                    {
                        getGeneric = methods[i];
                        break;
                    }
                }
            }
            if (getGeneric != null)
            {
                object svc = getGeneric.MakeGenericMethod(_assetLoaderType).Invoke(null, null);
                if (svc != null) return svc;
            }
            return UnityEngine.Object.FindFirstObjectByType(_assetLoaderType, FindObjectsInactive.Include);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<ECardAttributeType, int> ParseTextFallbackAttributes(HistoricalRevisionDto rev)
    {
        var map = new Dictionary<ECardAttributeType, int>();
        if (rev == null) return map;
        if (TryExtractFloat(rev.CooldownText, out float cdSec) && cdSec > 0f)
            map[ECardAttributeType.CooldownMax] = Mathf.RoundToInt(cdSec * 1000f);
        if (TryExtractFloat(rev.AmmoText, out float ammo) && ammo > 0f)
            map[ECardAttributeType.AmmoMax] = Mathf.RoundToInt(ammo);
        if (TryExtractFloat(rev.MulticastText, out float mc) && mc > 1f)
            map[ECardAttributeType.Multicast] = Mathf.RoundToInt(mc);
        if (TryExtractFloat(rev.CritText, out float crit) && crit > 0f)
            map[ECardAttributeType.CritChance] = Mathf.RoundToInt(crit);
        return map;
    }

    private static bool TryExtractFloat(string text, out float val)
    {
        val = 0f;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = FloatTokenRegex.Match(text);
        return m.Success && float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }

    private static List<string> PickLocalizedLines(bool useZh, List<string> zh, List<string> en)
    {
        if (useZh)
        {
            if (zh != null && zh.Count > 0) return zh;
            return en ?? new List<string>();
        }
        if (en != null && en.Count > 0) return en;
        return zh ?? new List<string>();
    }

    private static string SanitizeTooltipText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        // 若存在未解析的模板花括号占位符（历史合成卡 Abilities 为空），去除花括号防止 TooltipBuilder 报错
        if (s.IndexOf('{') >= 0 && s.IndexOf('}') > s.IndexOf('{'))
        {
            s = s.Replace("{", string.Empty).Replace("}", string.Empty);
        }
        return s;
    }

    private static StageSlotKind ResolveSlotKind(bool isSkill, ECardSize size)
    {
        if (isSkill) return StageSlotKind.Skill;
        return size switch
        {
            ECardSize.Small => StageSlotKind.SmallItem,
            ECardSize.Large => StageSlotKind.LargeItem,
            _ => StageSlotKind.MediumItem,
        };
    }

    internal static ETier ParseTier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ETier.Bronze;
        return Enum.TryParse<ETier>(raw.Trim(), ignoreCase: true, out var t) ? t : ETier.Bronze;
    }

    internal static ECardSize ParseSize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ECardSize.Medium;
        return Enum.TryParse<ECardSize>(raw.Trim(), ignoreCase: true, out var s) ? s : ECardSize.Medium;
    }

    internal static bool TryParseHero(string raw, out EHero hero)
    {
        hero = EHero.Common;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "The Dragons", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Dragons", StringComparison.OrdinalIgnoreCase))
        {
            hero = EHero.Hero8;
            return true;
        }
        return Enum.TryParse(trimmed, ignoreCase: true, out hero);
    }

    private static ETier FindNearestAvailableTier(Dictionary<ETier, TCardTier> tiers, ETier desired)
    {
        for (ETier t = desired; t <= ETier.Legendary; t++)
            if (tiers.ContainsKey(t)) return t;
        for (ETier t = desired; t >= ETier.Bronze; t--)
            if (tiers.ContainsKey(t)) return t;
        foreach (var k in tiers.Keys) return k;
        return ETier.Bronze;
    }

    internal static Color GetTierFrameColor(ETier tier) => BazaarNativeSkin.GetTierColor((int)tier);

    internal static string GetTierDisplayZh(ETier tier) => tier switch
    {
        ETier.Bronze => "青铜",
        ETier.Silver => "白银",
        ETier.Gold => "黄金",
        ETier.Diamond => "钻石",
        ETier.Legendary => "传奇",
        _ => "青铜",
    };

    internal static string GetSizeDisplayZh(string size) => (size ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "small" => "小型",
        "large" => "大型",
        _ => "中型",
    };

    private static void EnsureReflection()
    {
        if (_reflectionReady) return;
        _reflectionReady = true;

        try
        {
            _assetLoaderType = GameInspector.FindTypeSafe("AssetLoader", "TheBazaar.AssetLoader");
            if (_assetLoaderType != null)
            {
                _alSmallCardUiRefField = AccessTools.Field(_assetLoaderType, "SmallCardUIAssetRef");
                _alMediumCardUiRefField = AccessTools.Field(_assetLoaderType, "MediumCardUIAssetRef");
                _alLargeCardUiRefField = AccessTools.Field(_assetLoaderType, "LargeCardUIAssetRef");
                _alSkillUiRefField = AccessTools.Field(_assetLoaderType, "SkillUIAssetRef");
            }

            _previewBaseType = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewBase");
            if (_previewBaseType != null)
            {
                _pbCardImageField = AccessTools.Field(_previewBaseType, "_cardImage");
                _pbShowTooltipsField = AccessTools.Field(_previewBaseType, "_showTooltips");
                _pbCardDataField = AccessTools.Field(_previewBaseType, "_cardData");
                _pbClientCardField = AccessTools.Field(_previewBaseType, "_clientCard");
                _pbEnchantmentTypeField = AccessTools.Field(_previewBaseType, "_enchantmentType");
                _pbCardMaterialField = AccessTools.Field(_previewBaseType, "_cardMaterial");
                _pbCurrentTierField = AccessTools.Field(_previewBaseType, "_currentTier");
                _pbShowMethod = AccessTools.Method(_previewBaseType, "Show", new[] { typeof(bool) });
                _pbLoadFrameMethod = AccessTools.Method(_previewBaseType, "LoadFrame", new[] { typeof(ETier), typeof(bool), typeof(CancellationToken) });
            }

            _previewItemType = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewItem");
            if (_previewItemType != null)
            {
                _piCardShaderField = AccessTools.Field(_previewItemType, "_cardMaterialShader");
                _piGemGroupField = AccessTools.Field(_previewItemType, "_gemGroupController");
            }

            Type gemBaseType = GameInspector.FindTypeSafe("TheBazaar.CardGemGroupBase");
            if (gemBaseType != null)
            {
                _gemGroupInitMethod = AccessTools.Method(gemBaseType, "Initialize", new[] { typeof(Card), typeof(IEnumerable<ECardAttributeType>), typeof(bool) });
            }

            _cardShaderVarsType = GameInspector.FindTypeSafe("TheBazaar.Utilities.Shaders.CardArtShaderVariables");
            if (_cardShaderVarsType != null)
            {
                _applyEnchantmentShaderMethod = AccessTools.Method(
                    _cardShaderVarsType,
                    "ApplyEnchantment",
                    new[] { typeof(Material).MakeByRefType(), typeof(EEnchantmentType?) });
            }

            _tooltipParentType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.TooltipParentComponent");
            if (_tooltipParentType != null)
            {
                _tpCardTooltipModelField = AccessTools.Field(_tooltipParentType, "_cardTooltipDataModel");
            }

            _cardTooltipDataType = GameInspector.FindTypeSafe("TheBazaar.Tooltips.CardTooltipData");
            if (_cardTooltipDataType != null)
            {
                foreach (var c in _cardTooltipDataType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 3 && ps[0].ParameterType == typeof(Card)) _cardTooltipDataCtor3 = c;
                    else if (ps.Length == 2 && ps[0].ParameterType == typeof(Card)) _cardTooltipDataCtor2 = c;
                }
            }

            _cardTooltipCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipController");
            if (_cardTooltipCtrlType != null)
            {
                _ttcSetLockEnabledMethod = AccessTools.Method(_cardTooltipCtrlType, "SetLockEnabled", new[] { typeof(bool) });
                _ttcLockSubField = AccessTools.Field(_cardTooltipCtrlType, "_lockTooltipSub");
                _ttcPositioningStrategyField = AccessTools.Field(_cardTooltipCtrlType, "_positioningStrategy");
                _ttcCardTypeHandlerField = AccessTools.Field(_cardTooltipCtrlType, "_cardTooltipTypeHandler");
                _ttcRootCanvasCompField = AccessTools.Field(_cardTooltipCtrlType, "_rootCanvasComponent");
                _ttcCanvasHiderProp = AccessTools.Property(_cardTooltipCtrlType, "CanvasHiderComponent");
                _ttcCurrentTooltipDataProp = AccessTools.Property(_cardTooltipCtrlType, "CurrentTooltipData");
                _ttcNestedTooltipField = AccessTools.Field(_cardTooltipCtrlType, "nestedTooltipController");
                _ttcLockModeContainerField = AccessTools.Field(_cardTooltipCtrlType, "lockModeContainer");
                _ttcLockModeCanvasField = AccessTools.Field(_cardTooltipCtrlType, "lockModeCanvas");
                _ttcHeroLevelCompField = AccessTools.Field(_cardTooltipCtrlType, "_heroLevelTooltipViewComponent");
                _ttcPvpOppCompField = AccessTools.Field(_cardTooltipCtrlType, "_pvpOpponentTooltipViewComponent");
                _ttcLegendTrayProp = AccessTools.Property(_cardTooltipCtrlType, "LegendTooltipTrayComponent");
                _ttcLegendCompProp = AccessTools.Property(_cardTooltipCtrlType, "LegendTooltipComponent");
                _ttcLegendRendererField = AccessTools.Field(_cardTooltipCtrlType, "_legendRenderer");
                _ttcHeroIconCtrlField = AccessTools.Field(_cardTooltipCtrlType, "heroIconController");
                _ttcRootCanvasTransformField = AccessTools.Field(_cardTooltipCtrlType, "rootCanvas");
                _ttcCanvasContentRtField = AccessTools.Field(_cardTooltipCtrlType, "_canvasContentRectTransform");
                _ttcOnQuestsCompletedMethod = AccessTools.Method(_cardTooltipCtrlType, "OnQuestsCompleted");
                _ttcOnQuestsUpdatedMethod = AccessTools.Method(_cardTooltipCtrlType, "OnQuestsUpdated");

                Type baseTtcType = _cardTooltipCtrlType.BaseType;
                if (baseTtcType != null)
                {
                    _btcTooltipCanvasGroupField = AccessTools.Field(baseTtcType, "tooltipCanvasGroup");
                    _btcRectTransformField = AccessTools.Field(baseTtcType, "rectTransform");
                    _btcHeaderTextField = AccessTools.Field(baseTtcType, "headerText");
                    _btcStandardScaleField = AccessTools.Field(baseTtcType, "standardScale");
                    _btcZoomScaleField = AccessTools.Field(baseTtcType, "zoomScale");
                    _btcToggleCanvasGroupMethod = AccessTools.Method(baseTtcType, "ToggleCanvasGroup", new[] { typeof(bool) });
                }

                Type handlerType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipTypeHandler");
                if (handlerType != null && _cardTooltipDataType != null)
                {
                    _handlerRenderCardContentsMethod = AccessTools.Method(
                        handlerType,
                        "RenderCardContents",
                        new[] { _cardTooltipCtrlType, _cardTooltipDataType, typeof(bool) });
                }
            }

            _eventsType = GameInspector.FindTypeSafe("TheBazaar.Events", "Events");
            if (_eventsType != null)
            {
                _evQuestCompletedField = AccessTools.Field(_eventsType, "QuestCompletedEvent");
                _evQuestUpdatedField = AccessTools.Field(_eventsType, "QuestUpdatedEvent");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalPreviewStage] 反射缓存初始化异常: " + ex.Message);
        }
    }
}
