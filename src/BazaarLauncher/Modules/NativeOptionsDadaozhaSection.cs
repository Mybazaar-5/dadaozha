using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using BazaarModSdk;
using BepInEx.Configuration;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// 服务端 /api/account/foil-skins 状态快照（纯托管，供原版设置页与单测共享）。
/// </summary>
internal sealed class FoilSkinsStateDto
{
    public bool Ok;
    public bool UnlockAllFoilCardSkins;
    public bool AutoEquipAllFoilSkins;
    public int TotalFoilCardSkins = 1241;
    public int OwnedFoilCardSkins;
}

/// <summary>
/// 服务端 /api/account/local-rank 状态快照（纯托管，供原版设置页与单测共享）。
/// </summary>
internal sealed class LocalRankStateDto
{
    public bool Ok;
    public int Tier;
    public int Division = 5;
    public int RankPoints;
    public int Rating = 1500;
    public bool DisplayEnabled = true;
    public string Label = string.Empty;
}

/// <summary>
/// 层 B 原版设置页「大盗扎」左侧页签注入与 4 分组设置构建器：
///   - 在 TheBazaar.UI.Components.ScrollSpyController.Awake Prefix 阶段克隆原版左侧 NavButtonRoot（文案「大盗扎」）
///     与右侧 SectionRoot 追加进 _entries，使原版滚动联动与高亮完全无缝工作；
///   - 严格按双端统一 4 分组呈现：1. 画面与性能 / 2. 节奏与减负 / 3. 预览与军师 / 4. 藏品与显示；
///   - 全程事件驱动（OnEnable 按需拉取服务端全闪卡与本地段位状态），零 Update 轮询看门狗。
/// </summary>
internal static class NativeOptionsDadaozhaSection
{
    internal const string NavButtonGoName = "BazaarDadaozhaNavBtn";
    internal const string SectionGoName = "BazaarDadaozhaSettingsSection";
    internal const string NavTabDisplayTitle = "大盗扎";

    internal static readonly string[] UnifiedGroupTitles =
    {
        "画面与性能",
        "节奏与减负",
        "预览与军师",
        "藏品与显示",
    };

    internal static FoilSkinsStateDto ParseFoilSkinsJson(string json)
    {
        var dto = new FoilSkinsStateDto();
        if (string.IsNullOrWhiteSpace(json)) return dto;
        try
        {
            var jo = JObject.Parse(json);
            dto.Ok = (bool?)(jo["ok"] ?? jo["Ok"]) ?? true;
            dto.UnlockAllFoilCardSkins = (bool?)(jo["unlockAllFoilCardSkins"] ?? jo["UnlockAllFoilCardSkins"]) ?? false;
            dto.AutoEquipAllFoilSkins = (bool?)(jo["autoEquipAllFoilSkins"] ?? jo["AutoEquipAllFoilSkins"]) ?? false;
            dto.TotalFoilCardSkins = (int?)(jo["totalFoilCardSkins"] ?? jo["TotalFoilCardSkins"]) ?? 1241;
            if (dto.TotalFoilCardSkins <= 0) dto.TotalFoilCardSkins = 1241;
            dto.OwnedFoilCardSkins = (int?)(jo["ownedFoilCardSkins"] ?? jo["OwnedFoilCardSkins"]) ?? 0;
        }
        catch { }
        return dto;
    }

    internal static LocalRankStateDto ParseLocalRankJson(string json)
    {
        var dto = new LocalRankStateDto();
        if (string.IsNullOrWhiteSpace(json)) return dto;
        try
        {
            var jo = JObject.Parse(json);
            dto.Ok = (bool?)(jo["ok"] ?? jo["Ok"]) ?? true;
            dto.Tier = (int?)(jo["tier"] ?? jo["Tier"]) ?? 0;
            dto.Division = (int?)(jo["division"] ?? jo["Division"]) ?? 5;
            dto.RankPoints = (int?)(jo["rankPoints"] ?? jo["RankPoints"]) ?? 0;
            dto.Rating = (int?)(jo["rating"] ?? jo["Rating"]) ?? 1500;
            dto.DisplayEnabled = (bool?)(jo["displayEnabled"] ?? jo["DisplayEnabled"]) ?? true;
            dto.Label = (string)(jo["label"] ?? jo["Label"]) ?? string.Empty;
        }
        catch { }
        return dto;
    }

    internal static string FormatFoilSkinsSubtitle(FoilSkinsStateDto state)
    {
        if (state == null || !state.Ok)
        {
            return "共 1,241 张闪卡（默认关，保留原版开箱乐趣；关闭后无损恢复原始已开出记录）";
        }
        string modeHint = state.UnlockAllFoilCardSkins
            ? (state.AutoEquipAllFoilSkins ? "已全解锁并自动装备" : "已临时全解锁，可手动或自动装备")
            : "默认关闭，保留原版开箱收集";
        return $"当前拥有 {state.OwnedFoilCardSkins} / {state.TotalFoilCardSkins} 张闪卡 · {modeHint}";
    }

    internal static string FormatLocalRankSubtitle(LocalRankStateDto state)
    {
        if (state == null || !state.Ok)
        {
            return "本地段位进度（标准/排位结算自动升降星；关闭仅隐藏展示不丢失累计进度）";
        }
        string label = string.IsNullOrWhiteSpace(state.Label)
            ? $"段位 {state.Tier}-{state.Division} ({state.RankPoints}星)"
            : state.Label.Trim();
        string vis = state.DisplayEnabled ? "展示中" : "已隐藏（后台继续累计）";
        return $"当前段位：{label} · {vis}";
    }

    internal static bool IsInsideOptionsDialog(Component scrollSpy)
    {
        if (scrollSpy == null) return false;
        Transform cur = scrollSpy.transform;
        int depth = 0;
        while (cur != null && depth < 12)
        {
            var comps = cur.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null && string.Equals(comps[i].GetType().Name, "OptionsDialogController", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            cur = cur.parent;
            depth++;
        }
        return false;
    }

    internal static bool TryInjectIntoScrollSpy(
        Component scrollSpy,
        FieldInfo entriesField,
        FieldInfo navBtnField,
        FieldInfo sectionRootField,
        Action<GameObject> trackSpawned)
    {
        if (scrollSpy == null || entriesField == null || navBtnField == null || sectionRootField == null)
        {
            return false;
        }
        if (!IsInsideOptionsDialog(scrollSpy))
        {
            return false;
        }

        if (entriesField.GetValue(scrollSpy) is not Array oldEntries || oldEntries.Length == 0)
        {
            return false;
        }

        Type entryElemType = oldEntries.GetType().GetElementType();
        if (entryElemType == null) return false;

        RectTransform templateNav = null;
        RectTransform templateSection = null;

        for (int i = 0; i < oldEntries.Length; i++)
        {
            object entryObj = oldEntries.GetValue(i);
            if (entryObj == null) continue;
            var navRt = navBtnField.GetValue(entryObj) as RectTransform;
            var secRt = sectionRootField.GetValue(entryObj) as RectTransform;
            if ((navRt != null && navRt.name == NavButtonGoName) || (secRt != null && secRt.name == SectionGoName))
            {
                return true; // 已注入，幂等返回
            }
            if (navRt != null && secRt != null)
            {
                templateNav = navRt;
                templateSection = secRt;
            }
        }

        if (templateNav == null || templateSection == null || templateNav.parent == null || templateSection.parent == null)
        {
            return false;
        }

        // 1. 克隆原版左侧导航 Toggle（文案「大盗扎」）
        GameObject clonedNavGo = UnityEngine.Object.Instantiate(templateNav.gameObject, templateNav.parent, worldPositionStays: false);
        clonedNavGo.name = NavButtonGoName;
        clonedNavGo.SetActive(true);
        clonedNavGo.transform.SetAsLastSibling();
        trackSpawned?.Invoke(clonedNavGo);

        StripInterferingVanillaScripts(clonedNavGo, keepToggle: true);

        TMP_FontAsset activeFont = ResolvePreferredFont(scrollSpy);
        var navTexts = clonedNavGo.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        for (int i = 0; i < navTexts.Length; i++)
        {
            var t = navTexts[i];
            if (t == null) continue;
            if (activeFont != null) t.font = activeFont;
            t.text = NavTabDisplayTitle;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Ellipsis;
        }

        if (clonedNavGo.TryGetComponent<Toggle>(out var navToggle))
        {
            navToggle.onValueChanged = new Toggle.ToggleEvent();
            navToggle.SetIsOnWithoutNotify(false);
        }
        else
        {
            UnityEngine.Object.Destroy(clonedNavGo);
            return false;
        }

        // 2. 克隆原版右侧 SectionRoot 容器并填充 4 分组设置控件
        GameObject clonedSecGo = UnityEngine.Object.Instantiate(templateSection.gameObject, templateSection.parent, worldPositionStays: false);
        clonedSecGo.name = SectionGoName;
        clonedSecGo.SetActive(true);
        clonedSecGo.transform.SetAsLastSibling();
        trackSpawned?.Invoke(clonedSecGo);

        // 在清空原版克隆子节点前提取参考样式（不引用原版绑定，彻底防串台）
        float sectionPreferredWidth = templateSection.rect.width > 240f ? templateSection.rect.width : 640f;
        DestroyAllChildrenImmediateSafe(clonedSecGo.transform);
        StripInterferingVanillaScripts(clonedSecGo, keepToggle: false);

        var vlg = clonedSecGo.GetComponent<VerticalLayoutGroup>() ?? clonedSecGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(14, 14, 14, 24);
        vlg.spacing = 10f;
        vlg.childAlignment = TextAnchor.UpperLeft;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var csf = clonedSecGo.GetComponent<ContentSizeFitter>() ?? clonedSecGo.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var secRtNew = clonedSecGo.GetComponent<RectTransform>();
        if (secRtNew != null && secRtNew.sizeDelta.x < 100f)
        {
            secRtNew.sizeDelta = new Vector2(sectionPreferredWidth, 640f);
        }

        var controller = clonedSecGo.AddComponent<DadaozhaOptionsSectionController>();
        controller.Initialize(activeFont);

        // 3. 将新 ScrollSpyEntry 追加到原版 _entries 数组（在 ScrollSpyController.Awake 构建 _sectionSelectActions 之前！）
        Array newEntries = Array.CreateInstance(entryElemType, oldEntries.Length + 1);
        Array.Copy(oldEntries, newEntries, oldEntries.Length);
        object newEntry = Activator.CreateInstance(entryElemType);
        navBtnField.SetValue(newEntry, clonedNavGo.GetComponent<RectTransform>());
        sectionRootField.SetValue(newEntry, secRtNew);
        newEntries.SetValue(newEntry, oldEntries.Length);
        entriesField.SetValue(scrollSpy, newEntries);

        if (templateNav.parent is RectTransform navParentRt)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(navParentRt);
        }
        if (templateSection.parent is RectTransform secParentRt)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(secParentRt);
        }

        BazaarLauncherPlugin.Log?.LogInfo("[NativeOptions] 已通过 ScrollSpyController.Awake 无缝注入原版设置左侧「大盗扎」页签与 4 分组设置。");
        return true;
    }

    private static TMP_FontAsset ResolvePreferredFont(Component context)
    {
        TMP_FontAsset font = CustomGameplayUI.Instance?.GetActiveUiFont();
        if (font != null) return font;
        TMP_Text sample = context != null ? context.GetComponentInChildren<TMP_Text>(includeInactive: true) : null;
        return (sample != null ? sample.font : null) ?? TMP_Settings.defaultFontAsset;
    }

    private static void DestroyAllChildrenImmediateSafe(Transform parent)
    {
        if (parent == null) return;
        for (int i = parent.childCount - 1; i >= 0; i--)
        {
            Transform ch = parent.GetChild(i);
            if (ch == null) continue;
            ch.SetParent(null, false);
            UnityEngine.Object.Destroy(ch.gameObject);
        }
    }

    private static void StripInterferingVanillaScripts(GameObject root, bool keepToggle)
    {
        if (root == null) return;
        var mbs = root.GetComponentsInChildren<MonoBehaviour>(includeInactive: true);
        for (int i = 0; i < mbs.Length; i++)
        {
            var mb = mbs[i];
            if (mb == null) continue;
            Type t = mb.GetType();
            string fullName = t.FullName ?? t.Name;
            if (mb is Graphic || mb is Selectable || mb is LayoutGroup || mb is LayoutElement || mb is ContentSizeFitter || mb is Mask || mb is RectMask2D)
            {
                if (!keepToggle && mb is Toggle)
                {
                    UnityEngine.Object.Destroy(mb);
                }
                continue;
            }
            // 剥离原版多语言覆盖器、ButtonCustom 与旧 ScrollSpyNavToggleVisual（原版 EnsureNavToggleGroup 会按新实例重新挂载）
            if (fullName.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0
                || fullName.IndexOf("ButtonCustom", StringComparison.OrdinalIgnoreCase) >= 0
                || fullName.IndexOf("ScrollSpyNavToggleVisual", StringComparison.OrdinalIgnoreCase) >= 0
                || !fullName.StartsWith("UnityEngine.", StringComparison.Ordinal))
            {
                UnityEngine.Object.Destroy(mb);
            }
        }
    }

    /// <summary>
    /// 挂载于原版设置右侧「大盗扎」SectionRoot 的纯事件驱动控制器（零 Update 轮询）。
    /// </summary>
    private sealed class DadaozhaOptionsSectionController : MonoBehaviour
    {
        private NativeUguiFactory _ui;
        private readonly List<Action> _refreshers = new();
        private GameObject _advancedPerfBody;
        private NativeUguiFactory.ButtonHandle _advancedPerfToggleBtn;
        private bool _advancedPerfExpanded;

        // 远程状态控件（全闪卡 + 本地段位）
        private NativeUguiFactory.ToggleHandle _togUnlockAllFoil;
        private NativeUguiFactory.ToggleHandle _togAutoEquipFoil;
        private TextMeshProUGUI _lblFoilStatus;
        private FoilSkinsStateDto _foilState = new();
        private bool _foilSyncBusy;

        private NativeUguiFactory.ToggleHandle _togLocalRankDisplay;
        private TextMeshProUGUI _lblLocalRankStatus;
        private LocalRankStateDto _rankState = new();
        private bool _rankSyncBusy;

        private bool _built;

        internal void Initialize(TMP_FontAsset preferredFont)
        {
            if (_built) return;
            _built = true;

            _ui = new NativeUguiFactory();
            _ui.RefreshNativeAssetsIfNeeded(forceRescan: false);

            var root = transform;

            // 顶部标题栏
            var headerCard = _ui.CreateCard("DadaozhaHeader", root, NativeUguiFactory.ColHeaderBg, NativeUguiFactory.ColGold, padH: 14, padV: 10, spacing: 4f);
            _ui.CreateText("Title", headerCard.transform, "大盗扎自建服设置", 19f, NativeUguiFactory.ColGold, FontStyles.Bold);
            _ui.CreateText("Sub", headerCard.transform,
                "所有偏好实时保存热生效（与安卓端同构 4 分组）；模式切换 / 沙盒 / Mod / 社交请按 F8 打开。",
                12.5f, NativeUguiFactory.ColCream, wrap: true);

            BuildGroup1GraphicsAndPerf(root);
            BuildGroup2PaceAndQol(root);
            BuildGroup3PreviewAndAdvisor(root);
            BuildGroup4CollectionAndDisplay(root);

            RefreshLocalControls();
        }

        private void OnEnable()
        {
            if (!_built) return;
            RefreshLocalControls();
            FetchRemoteAccountStatesAsync();
        }

        private void OnDestroy()
        {
            _ui?.Dispose();
            _ui = null;
        }

        // ── 分组 1：画面与性能 ────────────────────────────────────────────────

        private void BuildGroup1GraphicsAndPerf(Transform parent)
        {
            var card = _ui.CreateCard("Group_GraphicsPerf", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 7f);
            _ui.CreateText("Title", card.transform, "1. 画面与性能", 16f, NativeUguiFactory.ColGold, FontStyles.Bold);

            // 帧率优先（关闭原版动态降帧）
            AddToggle(card.transform, "帧率优先（关闭原版动态降帧，防止误锁 30 FPS）",
                () => BazaarLauncherPlugin.FrameRatePriority?.Value ?? true,
                val =>
                {
                    if (BazaarLauncherPlugin.FrameRatePriority != null)
                    {
                        BazaarLauncherPlugin.FrameRatePriority.Value = val;
                        try { BazaarLauncherPlugin.FrameRatePriority.ConfigFile?.Save(); } catch { }
                    }
                    PerfOptimizerModule.OptFixNegativeFpsBug = val;
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                    FrameRateGuard.EnforceNow(forceApplyForeground: true);
                });

            // 独立锁帧分段选择
            var fpsRow = _ui.CreateHorizontalRow("FpsLockRow", card.transform, spacing: 6f);
            var fpsLbl = _ui.CreateText("Lbl", fpsRow.transform, "独立锁帧：", 13.5f, NativeUguiFactory.ColCream, FontStyles.Bold, wrap: false);
            NativeUguiFactory.SetLayout(fpsLbl.gameObject, minW: 88f, prefW: 94f, minH: 28f);

            (int Fps, string Label)[] fpsOpts =
            {
                (0, "自动(显示器)"),
                (60, "60 FPS"),
                (120, "120 FPS"),
                (144, "144 FPS"),
                (240, "240 FPS"),
            };
            for (int i = 0; i < fpsOpts.Length; i++)
            {
                var opt = fpsOpts[i];
                var btn = _ui.CreateButton("OptFps_" + opt.Fps, fpsRow.transform, opt.Label, 12.2f,
                    NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                    {
                        FrameRateGuard.SetMaxForegroundFps(opt.Fps);
                        RefreshLocalControls();
                    }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
                NativeUguiFactory.SetLayout(btn.Root, minW: 72f, flexW: 1f, minH: 28f);
                _refreshers.Add(() => StyleChip(btn, FrameRateGuard.GetConfiguredMaxForegroundFps() == opt.Fps));
            }

            // 底层引擎简明开关
            AddToggle(card.transform, "跳过全屏弹窗高斯模糊（大幅降低核显 / 笔记本 GPU 占用）",
                () => PerfOptimizerModule.OptBlurDownsampleOrSkip,
                val =>
                {
                    PerfOptimizerModule.OptBlurDownsampleOrSkip = val;
                    PerfOptimizerModule.Instance?.ApplyQualityTweaksNow();
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                });

            AddToggle(card.transform, "战斗高并发特效与飘字安全节流（防止后期连发流掉帧）",
                () => PerfOptimizerModule.OptVfxThrottle,
                val =>
                {
                    PerfOptimizerModule.OptVfxThrottle = val;
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                });

            AddToggle(card.transform, "左上角显示轻量实时性能角标 HUD（FPS / 帧时间）",
                () => PerfOptimizerModule.ShowPerfHudOverlay,
                val =>
                {
                    PerfOptimizerModule.ShowPerfHudOverlay = val;
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                });

            // 高级引擎性能项（默认折叠，保持最优默认）
            var advRow = _ui.CreateHorizontalRow("AdvPerfHeaderRow", card.transform, spacing: 8f);
            _advancedPerfToggleBtn = _ui.CreateButton("BtnToggleAdvPerf", advRow.transform, "▸ 展开高级底层引擎性能项（默认已最优）", 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
                {
                    _advancedPerfExpanded = !_advancedPerfExpanded;
                    if (_advancedPerfBody != null) _advancedPerfBody.SetActive(_advancedPerfExpanded);
                    if (_advancedPerfToggleBtn?.Label != null)
                    {
                        _advancedPerfToggleBtn.Label.text = _advancedPerfExpanded
                            ? "▾ 收起高级底层引擎性能项"
                            : "▸ 展开高级底层引擎性能项（默认已最优）";
                    }
                    RebuildSectionLayout();
                }, NativeUguiFactory.ColGoldDim, padH: 10, padV: 3);
            NativeUguiFactory.SetLayout(_advancedPerfToggleBtn.Root, flexW: 1f, minH: 28f);

            var btnGentleGc = _ui.CreateButton("BtnGentleGc", advRow.transform, "温和回收内存", 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    PerfOptimizerModule.Instance?.TriggerManualGentleCleanup();
                    CustomGameplayUI.Instance?.ShowToastBanner("已触发非战斗安全增量 GC 与冷纹理回收");
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 3);
            NativeUguiFactory.SetLayout(btnGentleGc.Root, minW: 106f, prefW: 112f, minH: 28f);

            _advancedPerfBody = _ui.CreateCard("AdvPerfBody", card.transform, NativeUguiFactory.ColSubCardBg, null, padH: 10, padV: 8, spacing: 5f);
            var presetRow = _ui.CreateHorizontalRow("PerfPresetRow", _advancedPerfBody.transform, spacing: 6f);
            (string Id, string Name)[] presets = { ("Balanced", "均衡流畅 (推荐)"), ("UltraLow", "极致低配省显存"), ("Official", "原版默认") };
            for (int i = 0; i < presets.Length; i++)
            {
                var p = presets[i];
                var pBtn = _ui.CreateButton("PerfPreset_" + p.Id, presetRow.transform, p.Name, 12f,
                    NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
                    {
                        PerfOptimizerModule.Instance?.ApplyProfile(p.Id, persist: true);
                        RefreshLocalControls();
                    }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
                NativeUguiFactory.SetLayout(pBtn.Root, flexW: 1f, minH: 26f);
                _refreshers.Add(() => StyleChip(pBtn, string.Equals(PerfOptimizerModule.ActiveProfileName, p.Id, StringComparison.OrdinalIgnoreCase)));
            }

            AddPerfOptToggle(_advancedPerfBody.transform, "自动对齐显示器刷新率与硬件 VSync",
                () => BazaarLauncherPlugin.AlignFramePacingToDisplay?.Value ?? true,
                v =>
                {
                    if (BazaarLauncherPlugin.AlignFramePacingToDisplay != null)
                    {
                        BazaarLauncherPlugin.AlignFramePacingToDisplay.Value = v;
                        try { BazaarLauncherPlugin.AlignFramePacingToDisplay.ConfigFile?.Save(); } catch { }
                    }
                    FrameRateGuard.EnforceNow(forceApplyForeground: true);
                });
            AddPerfOptToggle(_advancedPerfBody.transform, "高倍速战斗读条丝滑插值", () => PerfOptimizerModule.OptCombatHighSpeedSmooth, v => PerfOptimizerModule.OptCombatHighSpeedSmooth = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "AssetLoader 缓存与切场景冷资产释放", () => PerfOptimizerModule.OptAssetLoaderCacheAndLru, v => PerfOptimizerModule.OptAssetLoaderCacheAndLru = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "Tooltip 同帧布局合并节流", () => PerfOptimizerModule.OptTooltipLayoutThrottle, v => PerfOptimizerModule.OptTooltipLayoutThrottle = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "拖拽悬停去重与补间守卫", () => PerfOptimizerModule.OptDragHoverGuard, v => PerfOptimizerModule.OptDragHoverGuard = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "战斗 1.5ms 增量 GC 护航", () => PerfOptimizerModule.OptSceneIncrementalGc, v =>
            {
                PerfOptimizerModule.OptSceneIncrementalGc = v;
                PerfOptimizerModule.OptMuteVerboseAppLogger = v;
            });

            _advancedPerfBody.SetActive(false);
        }

        // ── 分组 2：节奏与减负 ───────────────────────────────────────────────

        private void BuildGroup2PaceAndQol(Transform parent)
        {
            var card = _ui.CreateCard("Group_PaceQol", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
            _ui.CreateText("Title", card.transform, "2. 节奏与减负", 16f, NativeUguiFactory.ColGold, FontStyles.Bold);

            // 战斗倍速记忆
            var cRow = _ui.CreateHorizontalRow("CombatSpeedRow", card.transform, spacing: 5f);
            var cLbl = _ui.CreateText("Lbl", cRow.transform, "战斗倍速记忆：", 13.5f, NativeUguiFactory.ColCream, FontStyles.Bold, wrap: false);
            NativeUguiFactory.SetLayout(cLbl.gameObject, minW: 104f, prefW: 108f, minH: 28f);

            (int Val, string Text)[] cOpts = { (0, "每次重置"), (1, "1×"), (2, "2×"), (3, "3×"), (5, "5×") };
            for (int i = 0; i < cOpts.Length; i++)
            {
                var opt = cOpts[i];
                var btn = _ui.CreateButton("OptCSpd_" + opt.Val, cRow.transform, opt.Text, 12.2f,
                    NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                    {
                        CombatPatch.SetRememberedCombatSpeed(opt.Val);
                        RefreshLocalControls();
                    }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(btn.Root, minW: 54f, flexW: 1f, minH: 28f);
                _refreshers.Add(() => StyleChip(btn, CombatPatch.GetRememberedCombatSpeed() == opt.Val));
            }

            // 局外过场加速
            var oRow = _ui.CreateHorizontalRow("OutSpeedRow", card.transform, spacing: 5f);
            var oLbl = _ui.CreateText("Lbl", oRow.transform, "局外过场加速：", 13.5f, NativeUguiFactory.ColCream, FontStyles.Bold, wrap: false);
            NativeUguiFactory.SetLayout(oLbl.gameObject, minW: 104f, prefW: 108f, minH: 28f);

            (int Val, string Text)[] oOpts = { (1, "1× 原速"), (2, "2× 轻快"), (4, "4× 疾速"), (6, "6× 极速") };
            for (int i = 0; i < oOpts.Length; i++)
            {
                var opt = oOpts[i];
                var btn = _ui.CreateButton("OptOSpd_" + opt.Val, oRow.transform, opt.Text, 12.2f,
                    NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                    {
                        if (BazaarLauncherPlugin.OutOfCombatSpeedMultiplier != null)
                        {
                            BazaarLauncherPlugin.OutOfCombatSpeedMultiplier.Value = opt.Val;
                            try { BazaarLauncherPlugin.OutOfCombatSpeedMultiplier.ConfigFile?.Save(); } catch { }
                        }
                        QoLConvenienceModule.Instance?.ApplyHotSettingsOnMainThread();
                        RefreshLocalControls();
                    }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(btn.Root, minW: 68f, flexW: 1f, minH: 28f);
                _refreshers.Add(() => StyleChip(btn, TimeScaleScopeManager.GetConfiguredOutOfCombatSpeed() == opt.Val));
            }

            AddQoLToggle(card.transform, "PvE 战后自动跳过（主动点回放/战后详情立即取消）", () => BazaarLauncherPlugin.AutoSkipPvePostCombat);
            AddQoLToggle(card.transform, "屏蔽闲置语音（拦截英雄与商人发呆闲聊播报）", () => BazaarLauncherPlugin.MuteIdleVoice);
            AddQoLToggle(card.transform, "去十天票白闪（跳过微缩世界跃迁刺眼白闪）", () => BazaarLauncherPlugin.SkipTinyWorldFlash);
            AddQoLToggle(card.transform, "跳 PvP VS 过场动画（极速进入战斗）", () => BazaarLauncherPlugin.SkipPvpVsIntro);
            AddQoLToggle(card.transform, "去发牌揭幕特效（棋盘卡牌即刻清晰可见）", () => BazaarLauncherPlugin.SkipBoardRevealEffect);
            AddQoLToggle(card.transform, "极速开箱开关（8× 快进、自动拉杆与一键十连/全开汇总）", () => BazaarLauncherPlugin.FastChestOpening);
            AddQoLToggle(card.transform, "主大厅随机英雄右键排除（同步服务端排除名单）", () => BazaarLauncherPlugin.HeroRandomExclude);
        }

        // ── 分组 3：预览与军师 ────────────────────────────────────────────────

        private void BuildGroup3PreviewAndAdvisor(Transform parent)
        {
            var card = _ui.CreateCard("Group_PreviewAdvisor", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
            var hdr = _ui.CreateHorizontalRow("Hdr", card.transform, spacing: 8f);
            var title = _ui.CreateText("Title", hdr.transform, "3. 预览与军师", 16f, NativeUguiFactory.ColGold, FontStyles.Bold);
            NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 28f);

            var btnResetHud = _ui.CreateButton("BtnResetHudPos", hdr.transform, "一键重置 HUD 拖拽位置", 12.2f,
                NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                {
                    CombatAdvisorHudModule.ResetAllHudPositions();
                    CustomGameplayUI.Instance?.ShowToastBanner("已重置全部军师 HUD 拖拽位置至默认安全区");
                }, NativeUguiFactory.ColGold, FontStyles.Bold, padH: 10, padV: 3);
            NativeUguiFactory.SetLayout(btnResetHud.Root, minW: 168f, prefW: 178f, minH: 28f);

            // 优化简体中文翻译
            AddToggle(card.transform, "优化简体中文翻译（启用四层全链路汉化词典覆盖）",
                IsL10nOverlayEnabled,
                val =>
                {
                    BazaarLauncherPlugin.Host?.SetModuleEnabled("bazaar.l10n.overlay", val);
                    CustomGameplayUI.Instance?.ShowToastBanner(val ? "已启用优化简体中文翻译" : "已关闭优化简体中文翻译（恢复原版词典）");
                });

            // 军师 HUD 总开关 + 5 项分开关
            AddAdvisorToggle(card.transform, "军师 HUD 总开关（总控下方全部局内军师组件）", () => BazaarLauncherPlugin.AdvisorHudEnabled);
            AddAdvisorToggle(card.transform, "野怪微胶囊（极简单行胜率 + 打野任务完成 ⭐ 徽记，悬停/点击展开详版）", () => BazaarLauncherPlugin.AdvisorShowMonsterWinRate);
            AddAdvisorToggle(card.transform, "背包胶囊（关闭背包时实时提示装配线 / 变值货币 / 待上场卡）", () => BazaarLauncherPlugin.AdvisorShowStashDigest);
            AddAdvisorToggle(card.transform, "曲线面板（左侧暗金伤害/防御曲线与斩杀线）", () => BazaarLauncherPlugin.AdvisorShowCurvePanel);
            AddAdvisorToggle(card.transform, "悬停候选紫红预览曲线（对比商店/附魔/技能提升差值）", () => BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve);
            AddToggle(card.transform, "计时控速（右下角战斗计时器、暂停与 0.5×–5× 倍速栏）",
                CombatAdvisorHudModule.GetCombatControlPanelEnabled,
                CombatAdvisorHudModule.SetCombatControlPanelEnabled);
            AddAdvisorToggle(card.transform, "Tooltip 触发链（卡牌详情尾部显示实战触发次数与主要联动）", () => BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain);
        }

        // ── 分组 4：藏品与显示 ────────────────────────────────────────────────

        private void BuildGroup4CollectionAndDisplay(Transform parent)
        {
            var card = _ui.CreateCard("Group_CollectionDisplay", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
            _ui.CreateText("Title", card.transform, "4. 藏品与显示", 16f, NativeUguiFactory.ColGold, FontStyles.Bold);

            _togUnlockAllFoil = _ui.CreateToggle("TogUnlockAllFoil", card.transform,
                "一键解锁全闪卡（1,241 张，默认关）",
                false,
                OnUnlockAllFoilToggled,
                fontSize: 13.5f);

            _togAutoEquipFoil = _ui.CreateToggle("TogAutoEquipFoil", card.transform,
                "一键自动装备全闪卡（自动穿戴全部已解锁闪卡，保留单卡手选优先）",
                false,
                OnAutoEquipFoilToggled,
                fontSize: 13.5f);

            _lblFoilStatus = _ui.CreateText("FoilStatus", card.transform, FormatFoilSkinsSubtitle(null), 12f, NativeUguiFactory.ColMuted, wrap: true);

            _togLocalRankDisplay = _ui.CreateToggle("TogLocalRankDisplay", card.transform,
                "本地段位展示（标准/排位结算自动升降星，关闭仅隐藏不丢进度）",
                true,
                OnLocalRankDisplayToggled,
                fontSize: 13.5f);

            _lblLocalRankStatus = _ui.CreateText("LocalRankStatus", card.transform, FormatLocalRankSubtitle(null), 12f, NativeUguiFactory.ColMuted, wrap: true);
        }

        private void OnUnlockAllFoilToggled(bool val)
        {
            if (_foilSyncBusy) return;
            bool nextAutoEquip = val && _foilState.AutoEquipAllFoilSkins;
            PostFoilSkinsStateAsync(val, nextAutoEquip);
        }

        private void OnAutoEquipFoilToggled(bool val)
        {
            if (_foilSyncBusy) return;
            bool nextUnlock = val || _foilState.UnlockAllFoilCardSkins;
            PostFoilSkinsStateAsync(nextUnlock, val);
        }

        private void OnLocalRankDisplayToggled(bool val)
        {
            if (_rankSyncBusy) return;
            PostLocalRankDisplayAsync(val);
        }

        private void FetchRemoteAccountStatesAsync()
        {
            _ = Task.Run(async () =>
            {
                var foilTask = NameAuth.GetJsonAsync("/api/account/foil-skins", HttpClientHub.ShutdownToken);
                var rankTask = NameAuth.GetJsonAsync("/api/account/local-rank", HttpClientHub.ShutdownToken);
                await Task.WhenAll(foilTask, rankTask).ConfigureAwait(false);

                var foilResp = foilTask.Result;
                var rankResp = rankTask.Result;
                FoilSkinsStateDto parsedFoil = foilResp.Ok ? ParseFoilSkinsJson(foilResp.Body) : null;
                LocalRankStateDto parsedRank = rankResp.Ok ? ParseLocalRankJson(rankResp.Body) : null;

                MainThreadDispatcher.Enqueue(() =>
                {
                    if (this == null || gameObject == null) return;
                    if (parsedFoil != null)
                    {
                        _foilState = parsedFoil;
                        ApplyFoilUiFromState();
                    }
                    if (parsedRank != null)
                    {
                        _rankState = parsedRank;
                        ApplyRankUiFromState();
                    }
                });
            });
        }

        private void PostFoilSkinsStateAsync(bool unlockAll, bool autoEquip)
        {
            _foilSyncBusy = true;
            if (_lblFoilStatus != null) _lblFoilStatus.text = "正在同步全闪卡开关至服务端...";
            _ = Task.Run(async () =>
            {
                var resp = await NameAuth.PostJsonAsync(
                    "/api/account/foil-skins",
                    new { unlockAllFoilCardSkins = unlockAll, autoEquipAllFoilSkins = autoEquip },
                    HttpClientHub.ShutdownToken).ConfigureAwait(false);

                FoilSkinsStateDto next = resp.Ok ? ParseFoilSkinsJson(resp.Body) : null;
                MainThreadDispatcher.Enqueue(() =>
                {
                    _foilSyncBusy = false;
                    if (this == null || gameObject == null) return;
                    if (next != null && next.Ok)
                    {
                        _foilState = next;
                        ApplyFoilUiFromState();
                        CustomGameplayUI.Instance?.ShowToastBanner(
                            next.UnlockAllFoilCardSkins
                                ? (next.AutoEquipAllFoilSkins ? "已解锁并自动装备全 1,241 张闪卡（重进局/换装生效）" : "已开启全 1,241 张闪卡解锁")
                                : "已关闭全闪卡解锁，已恢复原版开箱闪卡记录");
                    }
                    else
                    {
                        ApplyFoilUiFromState();
                        if (_lblFoilStatus != null) _lblFoilStatus.text = "同步全闪卡失败：" + (resp.Error ?? "请确认已连接自建服");
                    }
                });
            });
        }

        private void PostLocalRankDisplayAsync(bool displayEnabled)
        {
            _rankSyncBusy = true;
            if (_lblLocalRankStatus != null) _lblLocalRankStatus.text = "正在同步本地段位展示开关...";
            _ = Task.Run(async () =>
            {
                var resp = await NameAuth.PostJsonAsync(
                    "/api/account/local-rank",
                    new { displayEnabled },
                    HttpClientHub.ShutdownToken).ConfigureAwait(false);

                LocalRankStateDto next = resp.Ok ? ParseLocalRankJson(resp.Body) : null;
                MainThreadDispatcher.Enqueue(() =>
                {
                    _rankSyncBusy = false;
                    if (this == null || gameObject == null) return;
                    if (next != null && next.Ok)
                    {
                        _rankState = next;
                        ApplyRankUiFromState();
                        CustomGameplayUI.Instance?.ShowToastBanner(
                            next.DisplayEnabled ? "已开启本地段位展示" : "已隐藏本地段位展示（后台继续累计）");
                    }
                    else
                    {
                        ApplyRankUiFromState();
                        if (_lblLocalRankStatus != null) _lblLocalRankStatus.text = "同步本地段位失败：" + (resp.Error ?? "请确认已连接自建服");
                    }
                });
            });
        }

        private void ApplyFoilUiFromState()
        {
            _togUnlockAllFoil?.Toggle?.SetIsOnWithoutNotify(_foilState.UnlockAllFoilCardSkins);
            _togAutoEquipFoil?.Toggle?.SetIsOnWithoutNotify(_foilState.AutoEquipAllFoilSkins);
            if (_lblFoilStatus != null) _lblFoilStatus.text = FormatFoilSkinsSubtitle(_foilState);
        }

        private void ApplyRankUiFromState()
        {
            _togLocalRankDisplay?.Toggle?.SetIsOnWithoutNotify(_rankState.DisplayEnabled);
            if (_lblLocalRankStatus != null) _lblLocalRankStatus.text = FormatLocalRankSubtitle(_rankState);
        }

        private void RefreshLocalControls()
        {
            for (int i = 0; i < _refreshers.Count; i++)
            {
                try { _refreshers[i](); } catch { }
            }
            ApplyFoilUiFromState();
            ApplyRankUiFromState();
        }

        private void RebuildSectionLayout()
        {
            if (transform is RectTransform rt)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
                if (rt.parent is RectTransform prt)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
                }
            }
        }

        private static bool IsL10nOverlayEnabled()
        {
            var snaps = BazaarLauncherPlugin.Host?.GetHealthSnapshots();
            if (snaps != null)
            {
                foreach (var s in snaps)
                {
                    if (string.Equals(s.ModId, "bazaar.l10n.overlay", StringComparison.OrdinalIgnoreCase))
                    {
                        return s.Enabled;
                    }
                }
            }
            return LocalizationOverlayModule.Instance != null;
        }

        private void AddToggle(Transform parent, string label, Func<bool> getter, Action<bool> setter)
        {
            var th = _ui.CreateToggle("NatOpt_" + label.GetHashCode(), parent, label, getter(), val =>
            {
                setter(val);
                RefreshLocalControls();
            }, fontSize: 13.5f);
            _refreshers.Add(() => th.Toggle?.SetIsOnWithoutNotify(getter()));
        }

        private void AddPerfOptToggle(Transform parent, string label, Func<bool> getter, Action<bool> setter)
        {
            AddToggle(parent, label, getter, val =>
            {
                setter(val);
                PerfOptimizerModule.Instance?.ApplyQualityTweaksNow();
                PerfOptimizerModule.Instance?.SaveConfigToStore();
            });
        }

        private void AddQoLToggle(Transform parent, string label, Func<ConfigEntry<bool>> accessor)
        {
            AddToggle(parent, label, () => accessor()?.Value ?? false, val =>
            {
                var entry = accessor();
                if (entry != null)
                {
                    entry.Value = val;
                    try { entry.ConfigFile?.Save(); } catch { }
                }
                QoLConvenienceModule.Instance?.ApplyHotSettingsOnMainThread();
            });
        }

        private void AddAdvisorToggle(Transform parent, string label, Func<ConfigEntry<bool>> accessor)
        {
            AddToggle(parent, label, () => accessor()?.Value ?? true, val =>
            {
                var entry = accessor();
                if (entry != null)
                {
                    entry.Value = val;
                    BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                }
            });
        }

        private static void StyleChip(NativeUguiFactory.ButtonHandle btn, bool active)
        {
            if (btn?.Button == null) return;
            NativeUguiFactory.ApplyButtonColors(
                btn.Button,
                active ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
                active ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
            if (btn.Border != null) btn.Border.color = active ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim;
            if (btn.Label != null)
            {
                btn.Label.color = active ? Color.white : NativeUguiFactory.ColCream;
                btn.Label.fontStyle = active ? FontStyles.Bold : FontStyles.Normal;
            }
        }
    }
}
