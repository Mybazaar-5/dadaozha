using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using BazaarLauncher.Modules.DesktopR16;
using BazaarModSdk;
using BepInEx.Configuration;
using HarmonyLib;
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
/// 层 B 原版设置页「大盗扎」左侧页签注入与 1:1 原版 Prefab 克隆设置构建器：
///   - 在 TheBazaar.UI.Components.ScrollSpyController.Awake Prefix 阶段克隆原版左侧 NavButtonRoot（文案「大盗扎」），
///     精准插在「客服」下方、红色「退至桌面」（ExitButton）正上方，并追加进 _entries 实现无缝滚动联动与高亮；
///   - 右侧 SectionRoot 保持 100% 全透明底图，直接从父级 OptionsDialogController 实例提取原版真实运行的
///     大节标题 / Toggle 复选框行 / TMP_Dropdown 下拉行 / Button 动作按钮模板做 1:1 克隆（在非激活暂存节点内剥离
///     LocalizableTextComponent、LocalizedTMPDropdown 与旧事件监听，保留原版鎏金质感、点击音效与选中态动画）；
///   - 严格按双端统一 4 分组 + 黑匣子诊断呈现：1. 画面与性能 / 2. 节奏与减负 / 3. 预览与军师 / 4. 藏品与显示 / 黑匣子诊断；
///   - 全程事件驱动（OnEnable 按需拉取服务端全闪卡与本地段位状态），严禁每帧 Update 轮询。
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

    // ── 原版设置页暖金暗蓝视觉调色板（全透明底，仅用于兜底及极细分隔线/状态字）──
    private static readonly Color ColNativeTitleGold = new(0.95f, 0.83f, 0.56f, 1f);
    private static readonly Color ColNativeGroupGold = new(0.92f, 0.76f, 0.42f, 1f);
    private static readonly Color ColNativeLabelWarm = new(0.95f, 0.88f, 0.75f, 1f);
    private static readonly Color ColNativeHintMuted = new(0.84f, 0.79f, 0.70f, 0.96f);
    private static readonly Color ColNativeDivider = new(0.84f, 0.68f, 0.34f, 0.26f);
    private static readonly Color ColNativeSuccess = new(0.50f, 0.94f, 0.66f, 1f);
    private static readonly Color ColNativeError = new(1.00f, 0.56f, 0.52f, 1f);
    private static readonly Color ColFallbackBtnBg = new(0.07f, 0.14f, 0.25f, 0.90f);
    private static readonly Color ColFallbackBtnHover = new(0.13f, 0.24f, 0.40f, 0.96f);
    private static readonly Color ColFallbackBtnActive = new(0.32f, 0.24f, 0.09f, 0.94f);
    private static readonly Color ColFallbackBoxBg = new(0.05f, 0.10f, 0.19f, 0.88f);

    // ── 反射缓存（字段名 100% 对齐反编译 OptionsDialogController / LocalizedTMPDropdown / SoundUIEmitter）──
    private static bool _reflectionInitialized;
    private static FieldInfo _optExitButtonField;
    private static FieldInfo _optLanguageHeaderField;
    private static FieldInfo _optFrameRateDropdownField;
    private static FieldInfo _optLanguageSettingField;
    private static FieldInfo _optResolutionDropdownField;
    private static FieldInfo _optContactSupportButtonField;
    private static FieldInfo _optTermsButtonField;
    private static FieldInfo _optPrivacyButtonField;
    private static FieldInfo _optChangeUsernameButtonField;
    private static FieldInfo _optResetTutorialField;
    private static FieldInfo[] _optToggleFields;
    private static FieldInfo _localizedDropdownOptionsField;
    private static FieldInfo _soundEmitterSelectableField;
    private static FieldInfo _bazaarButtonTextField;
    private static FieldInfo _bazaarButtonHoldToClickTextField;
    private static MethodInfo _bazaarToggleSetSelectedMethod;
    private static MethodInfo _bazaarButtonSetInteractableMethod;
    private static MethodInfo _bazaarButtonSetUnInteractableMethod;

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
            return "共 1,241 张闪卡";
        }
        if (state.UnlockAllFoilCardSkins)
        {
            string modeHint = state.AutoEquipAllFoilSkins ? "已全解锁并自动装备" : "已全解锁";
            return $"当前已拥有 {state.OwnedFoilCardSkins} / {state.TotalFoilCardSkins} 张闪卡 · {modeHint}";
        }
        if (state.AutoEquipAllFoilSkins)
        {
            return $"当前已拥有 {state.OwnedFoilCardSkins} / {state.TotalFoilCardSkins} 张闪卡 · 自动装备已拥有闪卡";
        }
        return $"当前已拥有 {state.OwnedFoilCardSkins} / {state.TotalFoilCardSkins} 张闪卡";
    }

    internal static string FormatLocalRankSubtitle(LocalRankStateDto state)
    {
        if (state == null || !state.Ok)
        {
            return "当前段位：读取中...";
        }
        string label = string.IsNullOrWhiteSpace(state.Label)
            ? $"段位 {state.Tier}-{state.Division} ({state.RankPoints}星)"
            : state.Label.Trim();
        string vis = state.DisplayEnabled ? "展示中" : "已隐藏";
        return $"当前段位：{label} · {vis}";
    }

    /// <summary>
    /// 计算左侧「大盗扎」导航按钮应插入的 SiblingIndex：
    /// 始终紧跟在最后一个 ScrollSpyEntry（「客服」或已有第三方扩展页签）下方，且严格位于红色「退至桌面」（ExitButton）正上方。
    /// </summary>
    internal static int ComputeNavInsertSiblingIndex(int lastEntryNavIndex, int exitButtonIndex, int currentChildCount)
    {
        if (currentChildCount <= 1) return 0;
        int maxIndex = currentChildCount - 1;
        int target;
        if (exitButtonIndex >= 0)
        {
            target = lastEntryNavIndex >= 0
                ? Math.Min(lastEntryNavIndex + 1, exitButtonIndex)
                : exitButtonIndex;
        }
        else if (lastEntryNavIndex >= 0)
        {
            target = lastEntryNavIndex + 1;
        }
        else
        {
            target = maxIndex;
        }
        if (target < 0) return 0;
        if (target > maxIndex) return maxIndex;
        return target;
    }

    internal static bool IsInsideOptionsDialog(Component scrollSpy)
    {
        return FindOptionsDialogController(scrollSpy) != null;
    }

    private static Component FindOptionsDialogController(Component scrollSpy)
    {
        if (scrollSpy == null) return null;
        Transform cur = scrollSpy.transform;
        int depth = 0;
        while (cur != null && depth < 12)
        {
            var comps = cur.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null && string.Equals(comps[i].GetType().Name, "OptionsDialogController", StringComparison.Ordinal))
                {
                    return comps[i];
                }
            }
            cur = cur.parent;
            depth++;
        }
        return null;
    }

    internal static FieldInfo FindOptionalLegacyField(Type t, string fieldName)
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

    private static void EnsureReflectionInitialized()
    {
        if (_reflectionInitialized) return;
        _reflectionInitialized = true;

        try
        {
            Type optType = GameInspector.FindTypeSafe("OptionsDialogController");
            if (optType != null)
            {
                _optExitButtonField = AccessTools.Field(optType, "ExitButton");
                _optLanguageHeaderField = AccessTools.Field(optType, "_languageHeader");
                _optFrameRateDropdownField = AccessTools.Field(optType, "FrameRateDropdown");
                _optLanguageSettingField = AccessTools.Field(optType, "_languageSetting");
                _optResolutionDropdownField = AccessTools.Field(optType, "ResolutionDropdown");
                _optContactSupportButtonField = AccessTools.Field(optType, "ContactSupportButton");
                _optTermsButtonField = AccessTools.Field(optType, "TermsButton");
                _optPrivacyButtonField = AccessTools.Field(optType, "PrivacyButton");
                _optChangeUsernameButtonField = AccessTools.Field(optType, "_changeUsernameButton");
                // S20 旧版按钮（S21 PTR 已移除 ResetTutorial）
                _optResetTutorialField = FindOptionalLegacyField(optType, "ResetTutorial");

                var toggleFields = new List<FieldInfo>(14);
                void AddToggleField(FieldInfo fi)
                {
                    if (fi != null) toggleFields.Add(fi);
                }
                AddToggleField(AccessTools.Field(optType, "_keywordLegend"));
                AddToggleField(AccessTools.Field(optType, "_fastForwardFirstFight"));
                AddToggleField(AccessTools.Field(optType, "_anonymousModeToggle"));
                AddToggleField(AccessTools.Field(optType, "_hideOpponentNamesToggle"));
                AddToggleField(AccessTools.Field(optType, "_hidePrestigeCountToggle"));
                AddToggleField(AccessTools.Field(optType, "WindowedModeToggle"));
                AddToggleField(AccessTools.Field(optType, "VSyncToggle"));
                AddToggleField(AccessTools.Field(optType, "SkipVideoToggle"));
                AddToggleField(AccessTools.Field(optType, "DisableCameraShakeToggle"));
                AddToggleField(AccessTools.Field(optType, "MotionSensitivityToggle"));
                // S21 PTR 将原 _inGameClock 拆分为 12h / 24h / 关闭三态开关，同步兼容旧版 S20
                AddToggleField(AccessTools.Field(optType, "_inGameClockTwelveHourToggle"));
                AddToggleField(AccessTools.Field(optType, "_inGameClockTwentyFourHourToggle"));
                AddToggleField(AccessTools.Field(optType, "_inGameClockDisabledToggle"));
                AddToggleField(FindOptionalLegacyField(optType, "_inGameClock"));
                _optToggleFields = toggleFields.ToArray();
            }

            Type localizedDdType = GameInspector.FindTypeSafe("TheBazaar.UIScripts.LocalizedTMPDropdown");
            if (localizedDdType != null)
            {
                _localizedDropdownOptionsField = AccessTools.Field(localizedDdType, "m_LocalizedOptions");
            }

            Type soundEmitterType = GameInspector.FindTypeSafe("TheBazaar.SoundUIEmitter");
            if (soundEmitterType != null)
            {
                _soundEmitterSelectableField = AccessTools.Field(soundEmitterType, "selectable");
            }

            Type bazaarToggleType = GameInspector.FindTypeSafe("TheBazaar.UI.Components.BazaarToggleController");
            if (bazaarToggleType != null)
            {
                _bazaarToggleSetSelectedMethod = AccessTools.Method(bazaarToggleType, "SetSelected", new[] { typeof(bool) });
            }

            Type bazaarButtonType = GameInspector.FindTypeSafe("BazaarButtonController");
            if (bazaarButtonType != null)
            {
                _bazaarButtonTextField = AccessTools.Field(bazaarButtonType, "ButtonText");
                _bazaarButtonHoldToClickTextField = AccessTools.Field(bazaarButtonType, "HoldToClickText");
                _bazaarButtonSetInteractableMethod = AccessTools.Method(bazaarButtonType, "SetInteractable", Type.EmptyTypes);
                _bazaarButtonSetUnInteractableMethod = AccessTools.Method(bazaarButtonType, "SetUnInteractable", Type.EmptyTypes);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeOptions] 反射缓存初始化异常（将自动降级兜底）: " + ex.Message);
        }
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
        Component optionsDialog = FindOptionsDialogController(scrollSpy);
        if (optionsDialog == null)
        {
            return false;
        }

        if (entriesField.GetValue(scrollSpy) is not Array oldEntries || oldEntries.Length == 0)
        {
            return false;
        }

        Type entryElemType = oldEntries.GetType().GetElementType();
        if (entryElemType == null) return false;

        EnsureReflectionInitialized();

        RectTransform templateNav = null;
        RectTransform templateSection = null;
        var existingSections = new List<RectTransform>(oldEntries.Length);
        var existingNavs = new List<RectTransform>(oldEntries.Length);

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
            if (navRt != null) existingNavs.Add(navRt);
            if (secRt != null) existingSections.Add(secRt);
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

        // 先提取原版各真实运行模板（克隆前提取，绝不污染原版节点）
        TMP_FontAsset fallbackCjkFont = ResolvePreferredCjkFont(scrollSpy);
        NativeOptionsTemplates templates = ExtractNativeTemplates(optionsDialog, existingSections, templateSection, fallbackCjkFont);

        // 计算左侧导航栏插入位置：紧跟最后一个原版导航项（「客服」），且严格位于红色「退至桌面」（ExitButton）正上方
        Transform navParent = templateNav.parent;
        int lastEntryNavIndex = FindMaxSiblingIndexUnderParent(existingNavs, navParent);
        int exitButtonIndex = FindExitButtonSiblingIndex(optionsDialog, navParent);

        // 1. 克隆原版左侧导航 Toggle（文案「大盗扎」）
        GameObject navStage = CreateInactiveStagingRoot(navParent, "__DadaozhaNavStage");
        GameObject clonedNavGo = UnityEngine.Object.Instantiate(templateNav.gameObject, navStage.transform, worldPositionStays: false);
        clonedNavGo.name = NavButtonGoName;
        StripInterferingVanillaScripts(clonedNavGo, keepToggle: true, keepButton: false, keepDropdown: false);

        var navTexts = clonedNavGo.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        for (int i = 0; i < navTexts.Length; i++)
        {
            var t = navTexts[i];
            if (t == null) continue;
            EnsureChineseFontSupport(t, fallbackCjkFont, NavTabDisplayTitle);
            t.text = NavTabDisplayTitle;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Ellipsis;
        }

        if (clonedNavGo.TryGetComponent<Toggle>(out var navToggle))
        {
            navToggle.onValueChanged = new Toggle.ToggleEvent();
            navToggle.group = null;
            navToggle.SetIsOnWithoutNotify(false);
        }
        else
        {
            DestroyObjectImmediateSafe(clonedNavGo);
            DestroyObjectImmediateSafe(navStage);
            return false;
        }

        clonedNavGo.transform.SetParent(navParent, worldPositionStays: false);
        DestroyObjectImmediateSafe(navStage);
        int navInsertIndex = ComputeNavInsertSiblingIndex(lastEntryNavIndex, exitButtonIndex, navParent.childCount);
        clonedNavGo.transform.SetSiblingIndex(navInsertIndex);
        clonedNavGo.SetActive(true);
        trackSpawned?.Invoke(clonedNavGo);

        // 插入第 7+ 项后按左侧容器可用高度等比微调间距与按钮高度，防止底部红色「退至桌面」被挤出底边分割线外
        FitLeftNavItemsInsideContainer(navParent);

        // 2. 克隆原版右侧 SectionRoot 容器（100% 全透明背景，无任何土黄实心块）并填充 4+1 分组设置
        Transform secParent = templateSection.parent;
        int lastEntrySecIndex = FindMaxSiblingIndexUnderParent(existingSections, secParent);

        GameObject clonedSecGo = new GameObject(SectionGoName, typeof(RectTransform));
        clonedSecGo.transform.SetParent(secParent, worldPositionStays: false);
        int secInsertIndex = lastEntrySecIndex >= 0
            ? Mathf.Clamp(lastEntrySecIndex + 1, 0, secParent.childCount - 1)
            : secParent.childCount - 1;
        clonedSecGo.transform.SetSiblingIndex(secInsertIndex);
        trackSpawned?.Invoke(clonedSecGo);

        var secRtNew = (RectTransform)clonedSecGo.transform;
        secRtNew.anchorMin = templateSection.anchorMin;
        secRtNew.anchorMax = templateSection.anchorMax;
        secRtNew.pivot = templateSection.pivot;
        secRtNew.anchoredPosition = Vector2.zero;
        secRtNew.localScale = Vector3.one;
        float sectionPreferredWidth = templateSection.rect.width > 240f ? templateSection.rect.width : 920f;
        secRtNew.sizeDelta = new Vector2(sectionPreferredWidth, 640f);

        var vlg = clonedSecGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(templates.SectionPadLeft, templates.SectionPadRight, Math.Max(templates.SectionPadTop, 16), Math.Max(templates.SectionPadBottom, 48));
        vlg.spacing = Mathf.Clamp(templates.SectionSpacing, 18f, 34f);
        vlg.childAlignment = TextAnchor.UpperLeft;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var csf = clonedSecGo.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var controller = clonedSecGo.AddComponent<DadaozhaOptionsSectionController>();
        controller.Initialize(templates);

        // 3. 将新 ScrollSpyEntry 追加到原版 _entries 数组（在 ScrollSpyController.Awake 构建 _sectionSelectActions 之前！）
        Array newEntries = Array.CreateInstance(entryElemType, oldEntries.Length + 1);
        Array.Copy(oldEntries, newEntries, oldEntries.Length);
        object newEntry = Activator.CreateInstance(entryElemType);
        navBtnField.SetValue(newEntry, clonedNavGo.GetComponent<RectTransform>());
        sectionRootField.SetValue(newEntry, secRtNew);
        newEntries.SetValue(newEntry, oldEntries.Length);
        entriesField.SetValue(scrollSpy, newEntries);

        if (navParent is RectTransform navParentRt)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(navParentRt);
        }
        if (secParent is RectTransform secParentRt)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(secParentRt);
        }

        BazaarLauncherPlugin.Log?.LogInfo(
            $"[NativeOptions] 已无缝注入原版设置左侧「大盗扎」页签（SiblingIndex={navInsertIndex}, ExitIndex={exitButtonIndex}）与 1:1 原版克隆控件"
            + $"（RefLabel={templates.ReferenceLabelFontSize:F1}, BoxSize={templates.ToggleBoxSize:F1}, Header={templates.SectionHeaderTemplate != null}, Toggle={templates.ToggleRowTemplate != null}, Dropdown={templates.DropdownControlTemplate != null}, Button={templates.ButtonTemplate != null}）。");
        return true;
    }

    private static void FitLeftNavItemsInsideContainer(Transform navParent)
    {
        if (navParent == null) return;
        try
        {
            var activeItems = new List<RectTransform>(navParent.childCount);
            for (int i = 0; i < navParent.childCount; i++)
            {
                Transform ch = navParent.GetChild(i);
                if (ch != null && ch.gameObject.activeSelf && ch is RectTransform crt)
                {
                    activeItems.Add(crt);
                }
            }
            if (activeItems.Count < 7) return;

            var navVlg = navParent.GetComponent<VerticalLayoutGroup>();
            float origSpacing = navVlg != null ? navVlg.spacing : 12f;
            float spacing = origSpacing > 0.5f ? Mathf.Max(4f, origSpacing * 0.6f) : origSpacing;
            int padTop = 0;
            int padBottom = 0;
            if (navVlg != null)
            {
                navVlg.spacing = spacing;
                if (navVlg.padding != null)
                {
                    padTop = navVlg.padding.top;
                    padBottom = navVlg.padding.bottom;
                }
            }

            // 以原版导航按钮真实高度（高分 Canvas 坐标系下通常约 140~180 单位）为基准，严禁使用 52~70f 硬像素上限压扁按钮；
            // 按注入前 N-1 项原始总高与容器可用高度取较小值，仅做约 10%~22% 的温和等比微调，让全部 8 项优雅铺满不溢出且零重叠。
            float maxOrigItemH = 0f;
            float sumAllRawH = 0f;
            for (int i = 0; i < activeItems.Count; i++)
            {
                float ih = MeasureNativeHeight(activeItems[i].gameObject, 120f);
                if (ih > maxOrigItemH) maxOrigItemH = ih;
                sumAllRawH += ih;
            }
            if (maxOrigItemH < 20f) return;

            int origCount = Math.Max(1, activeItems.Count - 1);
            float avgItemH = sumAllRawH / activeItems.Count;
            float origBudgetH = padTop + padBottom + origCount * avgItemH + Math.Max(0, origCount - 1) * origSpacing;

            float availH = 0f;
            if (navParent is RectTransform navRt && navRt.rect.height > 120f)
            {
                availH = navRt.rect.height;
            }
            else if (navParent.parent is RectTransform pRt && pRt.rect.height > 120f)
            {
                availH = pRt.rect.height;
            }
            float strictBudgetH = availH > 120f ? Mathf.Min(availH - 8f, origBudgetH) : origBudgetH;

            float usableH = Mathf.Max(maxOrigItemH * activeItems.Count * 0.78f, strictBudgetH - padTop - padBottom - spacing * (activeItems.Count - 1));
            float targetH = Mathf.Clamp(Mathf.Floor(usableH / activeItems.Count), maxOrigItemH * 0.78f, maxOrigItemH);
            if (maxOrigItemH > targetH + 0.5f)
            {
                for (int i = 0; i < activeItems.Count; i++)
                {
                    RectTransform rt = activeItems[i];
                    float curH = MeasureNativeHeight(rt.gameObject, targetH);
                    if (curH <= targetH + 0.5f) continue;

                    var le = rt.GetComponent<LayoutElement>() ?? rt.gameObject.AddComponent<LayoutElement>();
                    if (le.minHeight > targetH) le.minHeight = targetH;
                    le.preferredHeight = targetH;
                    Vector2 sd = rt.sizeDelta;
                    if (sd.y > targetH)
                    {
                        rt.sizeDelta = new Vector2(sd.x, targetH);
                    }
                }
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[NativeOptions] 左侧导航栏自适配微调：items={activeItems.Count}, maxOrigH={maxOrigItemH:F1} -> targetH={targetH:F1}, spacing={origSpacing:F1}->{spacing:F1}, availH={availH:F1}");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeOptions] 左侧导航栏自适配微调异常（已忽略）: " + ex.Message);
        }
    }

    private static int FindMaxSiblingIndexUnderParent(List<RectTransform> items, Transform parent)
    {
        int maxIdx = -1;
        if (items == null || parent == null) return maxIdx;
        for (int i = 0; i < items.Count; i++)
        {
            Transform cur = FindDirectChildUnderParent(items[i], parent);
            if (cur != null)
            {
                int idx = cur.GetSiblingIndex();
                if (idx > maxIdx) maxIdx = idx;
            }
        }
        return maxIdx;
    }

    private static int FindExitButtonSiblingIndex(Component optionsDialog, Transform navParent)
    {
        if (navParent == null) return -1;

        // 1. 优先直接通过 OptionsDialogController.ExitButton 字段定位
        if (optionsDialog != null && _optExitButtonField != null)
        {
            try
            {
                if (_optExitButtonField.GetValue(optionsDialog) is Component exitComp && exitComp != null)
                {
                    Transform directChild = FindDirectChildUnderParent(exitComp.transform, navParent);
                    if (directChild != null)
                    {
                        return directChild.GetSiblingIndex();
                    }
                }
            }
            catch { }
        }

        // 2. 兜底按节点名匹配 Exit / Quit 按钮（严格只认非大盗扎节点）
        for (int i = 0; i < navParent.childCount; i++)
        {
            Transform ch = navParent.GetChild(i);
            if (ch == null || string.Equals(ch.name, NavButtonGoName, StringComparison.Ordinal)) continue;
            string n = ch.name ?? string.Empty;
            if (n.IndexOf("Exit", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Quit", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static Transform FindDirectChildUnderParent(Transform target, Transform expectedParent)
    {
        if (target == null || expectedParent == null) return null;
        Transform cur = target;
        int depth = 0;
        while (cur != null && depth < 12)
        {
            if (cur.parent == expectedParent)
            {
                return cur;
            }
            cur = cur.parent;
            depth++;
        }
        return null;
    }

    // ── 原版真实运行 Prefab 模板提取 ─────────────────────────────────────────

    private sealed class NativeOptionsTemplates
    {
        public TMP_FontAsset FallbackCjkFont;
        public GameObject SectionHeaderTemplate;
        public float MainHeaderFontSize = 60f;
        public Color MainHeaderColor = ColNativeTitleGold;
        public GameObject ToggleRowTemplate;
        public float ToggleBoxSize = 64f;
        public float ToggleRowHeight = 76f;
        public GameObject DropdownRowTemplate;
        public TMP_Dropdown DropdownControlTemplate;
        public float DropdownRowHeight = 76f;
        public GameObject ButtonTemplate;
        public float ButtonHeight = 64f;
        public TMP_Text SampleLabelStyle;
        public float ReferenceLabelFontSize = 48f;
        public float LabelFontSize = 36f;
        public Color LabelColor = ColNativeLabelWarm;
        public int SectionPadLeft = 12;
        public int SectionPadRight = 24;
        public int SectionPadTop = 16;
        public int SectionPadBottom = 48;
        public float SectionSpacing = 22f;
    }

    private static NativeOptionsTemplates ExtractNativeTemplates(
        Component optionsDialog,
        List<RectTransform> existingSections,
        RectTransform templateSection,
        TMP_FontAsset fallbackCjkFont)
    {
        var t = new NativeOptionsTemplates
        {
            FallbackCjkFont = fallbackCjkFont,
        };

        var sectionSet = new HashSet<Transform>();
        if (existingSections != null)
        {
            for (int i = 0; i < existingSections.Count; i++)
            {
                if (existingSections[i] != null) sectionSet.Add(existingSections[i]);
            }
        }
        if (templateSection != null)
        {
            sectionSet.Add(templateSection);
            if (templateSection.parent != null) sectionSet.Add(templateSection.parent);

            var vlg = templateSection.GetComponent<VerticalLayoutGroup>();
            if (vlg != null)
            {
                t.SectionPadLeft = Mathf.Clamp(vlg.padding.left, 0, 48);
                t.SectionPadRight = Mathf.Clamp(vlg.padding.right, 12, 48);
                t.SectionPadTop = Mathf.Clamp(vlg.padding.top, 8, 40);
                t.SectionPadBottom = Mathf.Clamp(vlg.padding.bottom, 24, 72);
                if (vlg.spacing > 4f) t.SectionSpacing = Mathf.Clamp(vlg.spacing, 16f, 34f);
            }
        }

        // 1. 提取原版大节标题模板（扫描已有 SectionRoot 中不属于按钮/开关/下拉框的最大字号 TMP_Text）
        TMP_Text bestHeaderTmp = FindBestSectionHeaderText(existingSections);
        if (bestHeaderTmp == null && optionsDialog != null && _optLanguageHeaderField != null)
        {
            bestHeaderTmp = GetFieldSafe<TMP_Text>(optionsDialog, _optLanguageHeaderField);
        }
        if (bestHeaderTmp != null)
        {
            t.SectionHeaderTemplate = ResolveStandaloneTextRow(bestHeaderTmp, sectionSet);
            if (bestHeaderTmp.fontSize >= 24f) t.MainHeaderFontSize = bestHeaderTmp.fontSize;
            t.MainHeaderColor = bestHeaderTmp.color.a > 0.1f ? bestHeaderTmp.color : ColNativeTitleGold;
        }

        // 2. 提取原版下拉选择框模板（优先 FrameRateDropdown -> _languageSetting -> ResolutionDropdown）
        //    先于 Toggle 提取，以原版下拉行外标签的真实高分 Canvas 字号（如 56~72f）与粗体暖金样式作为全页唯一字号参考锚点！
        TMP_Dropdown bestDropdown = FindPreferredDropdownTemplate(optionsDialog);
        if (bestDropdown != null)
        {
            t.DropdownControlTemplate = bestDropdown;
            Transform ddParent = bestDropdown.transform.parent;
            if (IsDedicatedDropdownRowWrapper(ddParent, bestDropdown.transform, sectionSet))
            {
                t.DropdownRowTemplate = ddParent.gameObject;
                t.DropdownRowHeight = Mathf.Max(MeasureNativeHeight(ddParent.gameObject, 76f), 62f);

                TMP_Text ddOuterLbl = FindDropdownOuterLabel(ddParent.gameObject, bestDropdown.transform);
                if (ddOuterLbl != null)
                {
                    t.SampleLabelStyle = ddOuterLbl;
                    if (ddOuterLbl.fontSize >= 20f)
                    {
                        t.ReferenceLabelFontSize = ddOuterLbl.fontSize;
                        t.LabelFontSize = Mathf.Max(ddOuterLbl.fontSize * 0.75f, 34f);
                    }
                    if (ddOuterLbl.color.a > 0.1f) t.LabelColor = ddOuterLbl.color;
                }
            }
            else
            {
                t.DropdownRowHeight = Mathf.Max(MeasureNativeHeight(bestDropdown.gameObject, 68f), 60f);
            }
        }

        // 3. 提取原版金色勾选框 Toggle 模板（直接取 Toggle 节点本身保原比例，绝不复用其内部隐藏 TMP_Text）
        Toggle bestToggle = FindPreferredToggleTemplate(optionsDialog);
        if (bestToggle != null)
        {
            t.ToggleRowTemplate = bestToggle.gameObject;
            t.ToggleBoxSize = Mathf.Max(MeasureNativeHeight(bestToggle.gameObject, 64f), 48f);
            t.ToggleRowHeight = Mathf.Max(t.ToggleBoxSize + 12f, t.ReferenceLabelFontSize * 1.35f);

            if (t.SampleLabelStyle == null)
            {
                TMP_Text activeLbl = FindPrimaryToggleLabel(ResolveToggleRowTemplate(bestToggle, sectionSet), bestToggle);
                if (activeLbl != null && activeLbl.gameObject.activeInHierarchy)
                {
                    t.SampleLabelStyle = activeLbl;
                    if (activeLbl.fontSize >= 20f)
                    {
                        t.ReferenceLabelFontSize = activeLbl.fontSize;
                        t.LabelFontSize = Mathf.Max(activeLbl.fontSize * 0.75f, 34f);
                    }
                    if (activeLbl.color.a > 0.1f) t.LabelColor = activeLbl.color;
                }
            }
        }

        // 4. 提取原版动作按钮模板（优先 ContactSupportButton -> TermsButton -> PrivacyButton -> _changeUsernameButton -> ResetTutorial）
        Button bestButton = FindPreferredButtonTemplate(optionsDialog);
        if (bestButton != null)
        {
            t.ButtonTemplate = bestButton.gameObject;
            t.ButtonHeight = Mathf.Max(MeasureNativeHeight(bestButton.gameObject, 64f), 58f);
        }

        return t;
    }

    private static TMP_Text FindBestSectionHeaderText(List<RectTransform> sections)
    {
        if (sections == null) return null;
        TMP_Text best = null;
        float bestScore = -1f;
        for (int s = 0; s < sections.Count; s++)
        {
            RectTransform sec = sections[s];
            if (sec == null) continue;
            var texts = sec.GetComponentsInChildren<TMP_Text>(includeInactive: true);
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text cand = texts[i];
                if (cand == null) continue;
                if (cand.GetComponentInParent<Selectable>(includeInactive: true) != null) continue;
                float score = cand.fontSize + (cand.gameObject.activeInHierarchy ? 100f : 0f);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = cand;
                }
            }
        }
        return best;
    }

    private static GameObject ResolveStandaloneTextRow(TMP_Text tmp, HashSet<Transform> forbiddenParents)
    {
        if (tmp == null) return null;
        Transform parent = tmp.transform.parent;
        if (parent != null && !forbiddenParents.Contains(parent))
        {
            var sels = parent.GetComponentsInChildren<Selectable>(includeInactive: true);
            var texts = parent.GetComponentsInChildren<TMP_Text>(includeInactive: true);
            if (sels.Length == 0 && texts.Length == 1)
            {
                return parent.gameObject;
            }
        }
        return tmp.gameObject;
    }

    private static Toggle FindPreferredToggleTemplate(Component optionsDialog)
    {
        if (optionsDialog == null || _optToggleFields == null) return null;
        Toggle firstAny = null;
        Toggle firstWithLabel = null;
        for (int i = 0; i < _optToggleFields.Length; i++)
        {
            var tog = GetFieldSafe<Toggle>(optionsDialog, _optToggleFields[i]);
            if (tog == null) continue;
            firstAny ??= tog;
            bool hasLabel = tog.GetComponentInChildren<TMP_Text>(includeInactive: true) != null;
            if (hasLabel)
            {
                firstWithLabel ??= tog;
                if (tog.gameObject.activeInHierarchy)
                {
                    return tog;
                }
            }
        }
        return firstWithLabel ?? firstAny;
    }

    private static GameObject ResolveToggleRowTemplate(Toggle toggle, HashSet<Transform> forbiddenParents)
    {
        if (toggle == null) return null;
        if (toggle.GetComponentInChildren<TMP_Text>(includeInactive: true) != null)
        {
            return toggle.gameObject;
        }
        // 沿父链最多上溯 2 层寻找仅包含当前单 Toggle 且自带 TMP_Text 的行包装节点
        Transform cur = toggle.transform.parent;
        for (int depth = 0; cur != null && depth < 2; depth++)
        {
            if (forbiddenParents.Contains(cur)) break;
            var sels = cur.GetComponentsInChildren<Selectable>(includeInactive: true);
            if (sels.Length == 1 && cur.GetComponentInChildren<TMP_Text>(includeInactive: true) != null)
            {
                return cur.gameObject;
            }
            cur = cur.parent;
        }
        return toggle.gameObject;
    }

    private static TMP_Text FindDropdownOuterLabel(GameObject rowGo, Transform dropdownTransform)
    {
        if (rowGo == null || dropdownTransform == null) return null;
        var texts = rowGo.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        TMP_Text best = null;
        for (int i = 0; i < texts.Length; i++)
        {
            TMP_Text txt = texts[i];
            if (txt == null || txt.transform.IsChildOf(dropdownTransform)) continue;
            if (best == null || txt.fontSize > best.fontSize) best = txt;
        }
        return best;
    }

    private static TMP_Dropdown FindPreferredDropdownTemplate(Component optionsDialog)
    {
        if (optionsDialog == null) return null;
        FieldInfo[] candidates =
        {
            _optFrameRateDropdownField,
            _optLanguageSettingField,
            _optResolutionDropdownField,
        };
        TMP_Dropdown firstAny = null;
        for (int i = 0; i < candidates.Length; i++)
        {
            var dd = GetFieldSafe<TMP_Dropdown>(optionsDialog, candidates[i]);
            if (dd == null || dd.template == null) continue;
            firstAny ??= dd;
            if (dd.gameObject.activeInHierarchy)
            {
                return dd;
            }
        }
        return firstAny;
    }

    private static bool IsDedicatedDropdownRowWrapper(Transform candidateParent, Transform dropdownTransform, HashSet<Transform> forbiddenParents)
    {
        if (candidateParent == null || dropdownTransform == null || forbiddenParents.Contains(candidateParent))
        {
            return false;
        }

        // 检查除 dropdown 子树外是否存在其他 Selectable（若有则说明这是整个分节容器而非单行包装器）
        var allSelectables = candidateParent.GetComponentsInChildren<Selectable>(includeInactive: true);
        for (int i = 0; i < allSelectables.Length; i++)
        {
            Selectable s = allSelectables[i];
            if (s == null) continue;
            if (!s.transform.IsChildOf(dropdownTransform))
            {
                return false;
            }
        }

        // 必须至少包含一个位于 dropdown 外部的行标签 TMP_Text
        var allTexts = candidateParent.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        for (int i = 0; i < allTexts.Length; i++)
        {
            TMP_Text txt = allTexts[i];
            if (txt != null && !txt.transform.IsChildOf(dropdownTransform))
            {
                return true;
            }
        }
        return false;
    }

    private static Button FindPreferredButtonTemplate(Component optionsDialog)
    {
        if (optionsDialog == null) return null;
        FieldInfo[] candidates =
        {
            _optContactSupportButtonField,
            _optTermsButtonField,
            _optPrivacyButtonField,
            _optChangeUsernameButtonField,
            _optResetTutorialField,
        };
        Button firstAny = null;
        for (int i = 0; i < candidates.Length; i++)
        {
            var btn = GetFieldSafe<Button>(optionsDialog, candidates[i]);
            if (btn == null) continue;
            firstAny ??= btn;
            if (btn.gameObject.activeInHierarchy)
            {
                return btn;
            }
        }
        return firstAny;
    }

    private static T GetFieldSafe<T>(object target, FieldInfo fi) where T : class
    {
        if (target == null || fi == null) return null;
        try { return fi.GetValue(target) as T; }
        catch { return null; }
    }

    private static float MeasureNativeHeight(GameObject go, float fallback)
    {
        if (go == null) return fallback;
        float h = 0f;
        var le = go.GetComponent<LayoutElement>();
        if (le != null)
        {
            if (le.preferredHeight > 1f) h = Math.Max(h, le.preferredHeight);
            if (le.minHeight > 1f) h = Math.Max(h, le.minHeight);
        }
        if (go.transform is RectTransform rt)
        {
            if (rt.rect.height > 1f) h = Math.Max(h, rt.rect.height);
            if (rt.sizeDelta.y > 1f) h = Math.Max(h, rt.sizeDelta.y);
            float pref = LayoutUtility.GetPreferredHeight(rt);
            if (pref > 1f) h = Math.Max(h, pref);
        }
        return h > 10f ? h : fallback;
    }

    private static TMP_Text FindPrimaryToggleLabel(GameObject rowGo, Toggle toggle)
    {
        if (rowGo == null) return null;
        var texts = rowGo.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        TMP_Text best = null;
        for (int i = 0; i < texts.Length; i++)
        {
            TMP_Text t = texts[i];
            if (t == null) continue;
            if (toggle != null && toggle.graphic != null && t.transform == toggle.graphic.transform) continue;
            if (best == null || t.fontSize > best.fontSize) best = t;
        }
        return best;
    }

    private static TMP_FontAsset ResolvePreferredCjkFont(Component context)
    {
        TMP_FontAsset font = CustomGameplayUI.Instance?.GetActiveUiFont();
        if (font != null && FontSupportsChinese(font, "大盗扎设置性能")) return font;
        if (context != null)
        {
            var texts = context.GetComponentsInChildren<TMP_Text>(includeInactive: true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] != null && texts[i].font != null && FontSupportsChinese(texts[i].font, "大盗扎设置性能"))
                {
                    return texts[i].font;
                }
            }
        }
        return font ?? TMP_Settings.defaultFontAsset;
    }

    private static bool FontSupportsChinese(TMP_FontAsset font, string probeText)
    {
        if (font == null) return false;
        string sample = string.IsNullOrEmpty(probeText) ? "大盗扎设置" : probeText;
        try
        {
            int checkedCjk = 0;
            for (int i = 0; i < sample.Length && checkedCjk < 6; i++)
            {
                char c = sample[i];
                if (c >= '\u4E00' && c <= '\u9FFF')
                {
                    checkedCjk++;
                    if (!font.HasCharacter(c, searchFallbacks: true, tryAddCharacter: true))
                    {
                        return false;
                    }
                }
            }
            return checkedCjk > 0 || font.HasCharacter('大', searchFallbacks: true, tryAddCharacter: true);
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureChineseFontSupport(TMP_Text textComp, TMP_FontAsset fallbackCjkFont, string sampleText)
    {
        if (textComp == null) return;
        // 若原版字体链（含 Noto 回退表）已支持中文，则保留原版字体与材质（完整继承描边/阴影/衬线质感）
        if (textComp.font != null && FontSupportsChinese(textComp.font, sampleText))
        {
            return;
        }
        if (fallbackCjkFont != null)
        {
            textComp.font = fallbackCjkFont;
        }
    }

    private static GameObject CreateInactiveStagingRoot(Transform parent, string name)
    {
        var stage = new GameObject(name, typeof(RectTransform));
        stage.SetActive(false);
        stage.transform.SetParent(parent, worldPositionStays: false);
        return stage;
    }

    private static void DestroyObjectImmediateSafe(UnityEngine.Object obj)
    {
        if (obj == null) return;
        try { UnityEngine.Object.DestroyImmediate(obj); }
        catch { try { UnityEngine.Object.Destroy(obj); } catch { } }
    }

    private static void StripInterferingVanillaScripts(GameObject root, bool keepToggle, bool keepButton, bool keepDropdown)
    {
        if (root == null) return;
        var mbs = root.GetComponentsInChildren<MonoBehaviour>(includeInactive: true);
        for (int i = 0; i < mbs.Length; i++)
        {
            var mb = mbs[i];
            if (mb == null) continue;
            Type t = mb.GetType();
            string fullName = t.FullName ?? t.Name;

            // 永远保留 UGUI 基础渲染与布局组件
            if (mb is Graphic || mb is LayoutGroup || mb is LayoutElement || mb is ContentSizeFitter || mb is Mask || mb is RectMask2D || mb is ScrollRect || mb is Scrollbar)
            {
                continue;
            }

            // 保留原版通用交互反馈（悬浮/选中过渡与原生点击音效）
            if (fullName.EndsWith(".BazaarSelectableGraphics", StringComparison.Ordinal)
                || string.Equals(t.Name, "BazaarSelectableGraphics", StringComparison.Ordinal)
                || fullName.EndsWith(".SoundUIEmitter", StringComparison.Ordinal)
                || string.Equals(t.Name, "SoundUIEmitter", StringComparison.Ordinal))
            {
                continue;
            }

            // Selectable 家族按需保留（注意 TMP_Dropdown 模板项内部含 Toggle，故 keepDropdown 时一并保留 Toggle）
            if (mb is Selectable)
            {
                if (mb is TMP_Dropdown)
                {
                    if (!keepDropdown) DestroyComponentImmediateSafe(mb);
                    continue;
                }
                if (mb is Toggle)
                {
                    if (!keepToggle && !keepDropdown) DestroyComponentImmediateSafe(mb);
                    continue;
                }
                if (mb is Button)
                {
                    if (!keepButton) DestroyComponentImmediateSafe(mb);
                    continue;
                }
                continue;
            }

            // 保留 UGUI / TMPro / SoftMask 基础组件，避免破坏下拉列表模板项或软遮罩
            if (fullName.StartsWith("TMPro.", StringComparison.Ordinal)
                || fullName.StartsWith("Coffee.", StringComparison.Ordinal))
            {
                continue;
            }

            // 剥离原版多语言覆盖器、悬停词条、旧导航高亮与业务脚本（绝不污染原版回调）
            if (fullName.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0
                || fullName.IndexOf("ButtonCustom", StringComparison.OrdinalIgnoreCase) >= 0
                || fullName.IndexOf("ScrollSpyNavToggleVisual", StringComparison.OrdinalIgnoreCase) >= 0
                || fullName.IndexOf("UICueActivator", StringComparison.OrdinalIgnoreCase) >= 0
                || !fullName.StartsWith("UnityEngine.", StringComparison.Ordinal))
            {
                DestroyComponentImmediateSafe(mb);
            }
        }
    }

    private static void DestroyComponentImmediateSafe(MonoBehaviour mb)
    {
        if (mb == null) return;
        try
        {
            mb.enabled = false;
            UnityEngine.Object.DestroyImmediate(mb);
        }
        catch
        {
            try { UnityEngine.Object.Destroy(mb); } catch { }
        }
    }

    // ── 控制器内部控件引用句柄 ────────────────────────────────────────────────

    private sealed class NativeToggleRef
    {
        public GameObject Root;
        public Toggle Toggle;
        public TMP_Text Label;
        public TMP_Text FallbackCheckText;

        public void SetValueWithoutNotify(bool val)
        {
            if (Toggle == null) return;
            Toggle.SetIsOnWithoutNotify(val);
            if (_bazaarToggleSetSelectedMethod != null && string.Equals(Toggle.GetType().Name, "BazaarToggleController", StringComparison.Ordinal))
            {
                try { _bazaarToggleSetSelectedMethod.Invoke(Toggle, new object[] { val }); }
                catch { }
            }
            if (FallbackCheckText != null)
            {
                FallbackCheckText.enabled = val;
            }
        }
    }

    private sealed class NativeDropdownRef
    {
        public GameObject Root;
        public TMP_Dropdown Dropdown;
        public Action<int> FallbackSelectIndex;

        public void SetIndexWithoutNotify(int index)
        {
            if (Dropdown != null)
            {
                if (Dropdown.options == null || Dropdown.options.Count == 0) return;
                int clamped = Mathf.Clamp(index, 0, Dropdown.options.Count - 1);
                Dropdown.SetValueWithoutNotify(clamped);
                Dropdown.RefreshShownValue();
                return;
            }
            FallbackSelectIndex?.Invoke(index);
        }
    }

    private sealed class NativeButtonRef
    {
        public GameObject Root;
        public Button Button;
        public TMP_Text Label;

        public void SetInteractable(bool enabled)
        {
            if (Button == null) return;
            if (string.Equals(Button.GetType().Name, "BazaarButtonController", StringComparison.Ordinal))
            {
                MethodInfo m = enabled ? _bazaarButtonSetInteractableMethod : _bazaarButtonSetUnInteractableMethod;
                if (m != null)
                {
                    try { m.Invoke(Button, null); return; }
                    catch { }
                }
            }
            Button.interactable = enabled;
        }
    }

    /// <summary>
    /// 挂载于原版设置右侧「大盗扎」SectionRoot 的纯事件驱动控制器（100% 全透明底，零 Update 轮询）。
    /// </summary>
    private sealed class DadaozhaOptionsSectionController : MonoBehaviour
    {
        private NativeOptionsTemplates _tpl;
        private GameObject _stagingRoot;
        private readonly List<Action> _refreshers = new();

        private GameObject _advancedPerfBody;
        private NativeButtonRef _advancedPerfToggleBtn;
        private bool _advancedPerfExpanded;

        // 远程状态控件（全闪卡 + 本地段位）
        private NativeToggleRef _togUnlockAllFoil;
        private NativeToggleRef _togAutoEquipFoil;
        private TMP_Text _lblFoilStatus;
        private FoilSkinsStateDto _foilState = new();
        private bool _foilSyncBusy;

        private NativeToggleRef _togLocalRankDisplay;
        private TMP_Text _lblLocalRankStatus;
        private LocalRankStateDto _rankState = new();
        private bool _rankSyncBusy;

        // 底部黑匣子诊断控件
        private NativeButtonRef _btnUploadDiag;
        private NativeButtonRef _btnExportDiag;
        private TMP_Text _lblDiagStatus;
        private bool _diagBusy;

        private bool _built;

        internal void Initialize(NativeOptionsTemplates templates)
        {
            if (_built) return;
            _built = true;
            _tpl = templates ?? new NativeOptionsTemplates();

            // 创建非激活暂存容器：所有原版 Prefab 克隆与剥离在非激活状态下完成，彻底杜绝原版 OnEnable/LocalizableTextComponent 抢跑
            _stagingRoot = CreateInactiveStagingRoot(transform, "__DadaozhaCloneStage");

            try
            {
                var root = transform;

                // 顶部主标题（1:1 克隆原版大节标题，100% 透明底）
                CreateSectionHeader(root, NavTabDisplayTitle, isMainTitle: true);
                CreateHintText(root, "DadaozhaHeaderSub",
                    "设置自动保存 · 玩法模式 / 沙盒 / Mod 请按 F8",
                    ColNativeHintMuted);

                BuildGroup1GraphicsAndPerf(root);
                BuildGroup2PaceAndQol(root);
                BuildGroup3PreviewAndAdvisor(root);
                BuildGroup4CollectionAndDisplay(root);
                BuildQuickDiagnosticsFooter(root);

                RefreshLocalControls();
            }
            finally
            {
                if (_stagingRoot != null)
                {
                    DestroyObjectImmediateSafe(_stagingRoot);
                    _stagingRoot = null;
                }
            }
        }

        private void OnEnable()
        {
            if (!_built) return;
            RefreshLocalControls();
            FetchRemoteAccountStatesAsync();
        }

        // ── 分组 1：画面与性能 ────────────────────────────────────────────────

        private void BuildGroup1GraphicsAndPerf(Transform parent)
        {
            Transform grp = CreateTransparentGroup(parent, "Group_GraphicsPerf", UnifiedGroupTitles[0], withTopDivider: true);

            // 帧率优先
            AddToggle(grp, "帧率优先（防止自动降帧）",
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

            // 独立锁帧（1:1 原版 TMP_Dropdown）
            (int Fps, string Label)[] fpsOpts =
            {
                (0, "自动 (跟随显示器)"),
                (60, "60 FPS"),
                (120, "120 FPS"),
                (144, "144 FPS"),
                (240, "240 FPS"),
            };
            AddDropdown(grp, "FpsLockDropdown", "帧率上限", fpsOpts,
                () => FrameRateGuard.GetConfiguredMaxForegroundFps(),
                fps =>
                {
                    FrameRateGuard.SetMaxForegroundFps(fps);
                    RefreshLocalControls();
                });

            // 画面与性能开关
            AddToggle(grp, "关闭弹窗背景模糊",
                () => PerfOptimizerModule.OptBlurDownsampleOrSkip,
                val =>
                {
                    PerfOptimizerModule.OptBlurDownsampleOrSkip = val;
                    PerfOptimizerModule.Instance?.ApplyQualityTweaksNow();
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                });

            AddToggle(grp, "战斗特效节流（减少后期掉帧）",
                () => PerfOptimizerModule.OptVfxThrottle,
                val =>
                {
                    PerfOptimizerModule.OptVfxThrottle = val;
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                });

            AddToggle(grp, "显示帧率与延迟（FPS / Ping）",
                () => PerfOptimizerModule.ShowPerfHudOverlay,
                val =>
                {
                    PerfOptimizerModule.ShowPerfHudOverlay = val;
                    PerfOptimizerModule.Instance?.SaveConfigToStore();
                });

            // 高级性能选项按钮行（1:1 原版动作按钮）
            Transform advRow = CreateTransparentActionRow(grp, "AdvPerfHeaderRow");
            _advancedPerfToggleBtn = CreateNativeButton(advRow, "BtnToggleAdvPerf", "[+] 高级性能选项", () =>
            {
                _advancedPerfExpanded = !_advancedPerfExpanded;
                if (_advancedPerfBody != null) _advancedPerfBody.SetActive(_advancedPerfExpanded);
                if (_advancedPerfToggleBtn?.Label != null)
                {
                    _advancedPerfToggleBtn.Label.text = _advancedPerfExpanded
                        ? "[-] 收起高级性能选项"
                        : "[+] 高级性能选项";
                }
                RebuildSectionLayout();
            }, flexW: 1.55f);

            CreateNativeButton(advRow, "BtnGentleGc", "清理内存", () =>
            {
                PerfOptimizerModule.Instance?.TriggerManualGentleCleanup();
                CustomGameplayUI.Instance?.ShowToastBanner("已清理缓存内存");
            }, flexW: 0.9f);

            CreateNativeButton(advRow, "BtnNativeVisualReset", "画面重置", () =>
            {
                VisualQuickResetModule.Instance?.TriggerL1QuickReset("native_options");
                CustomGameplayUI.Instance?.ShowToastBanner("已重置游戏画面");
            }, flexW: 0.9f);

            // 折叠的高级性能区（透明缩进容器，无实心底色）
            _advancedPerfBody = CreateTransparentVerticalContainer(grp, "AdvPerfBody", padLeft: 32, padTop: 8, padBottom: 8, spacing: 14f);
            (string Id, string Label)[] presets =
            {
                ("Balanced", "均衡流畅 (推荐)"),
                ("UltraLow", "低配省显存"),
                ("Official", "原版默认"),
            };
            AddDropdown(_advancedPerfBody.transform, "PerfPresetDropdown", "性能档位", presets,
                () => PerfOptimizerModule.ActiveProfileName ?? "Balanced",
                id =>
                {
                    PerfOptimizerModule.Instance?.ApplyProfile(id, persist: true);
                    RefreshLocalControls();
                },
                StringComparer.OrdinalIgnoreCase);

            AddPerfOptToggle(_advancedPerfBody.transform, "跟随显示器刷新率",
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
            AddPerfOptToggle(_advancedPerfBody.transform, "高倍速战斗画面平滑", () => PerfOptimizerModule.OptCombatHighSpeedSmooth, v => PerfOptimizerModule.OptCombatHighSpeedSmooth = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "切换场景自动释放多余缓存", () => PerfOptimizerModule.OptAssetLoaderCacheAndLru, v => PerfOptimizerModule.OptAssetLoaderCacheAndLru = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "卡牌详情排版优化", () => PerfOptimizerModule.OptTooltipLayoutThrottle, v => PerfOptimizerModule.OptTooltipLayoutThrottle = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "卡牌拖拽流畅优化", () => PerfOptimizerModule.OptDragHoverGuard, v => PerfOptimizerModule.OptDragHoverGuard = v);
            AddPerfOptToggle(_advancedPerfBody.transform, "减少战斗中内存回收卡顿", () => PerfOptimizerModule.OptSceneIncrementalGc, v =>
            {
                PerfOptimizerModule.OptSceneIncrementalGc = v;
                PerfOptimizerModule.OptMuteVerboseAppLogger = v;
            });

            _advancedPerfBody.SetActive(false);
        }

        // ── 分组 2：节奏与减负 ───────────────────────────────────────────────

        private void BuildGroup2PaceAndQol(Transform parent)
        {
            Transform grp = CreateTransparentGroup(parent, "Group_PaceQol", UnifiedGroupTitles[1], withTopDivider: true);

            // 战斗倍速记忆（1:1 原版 TMP_Dropdown）
            (int Val, string Label)[] combatOpts =
            {
                (0, "每次重置"),
                (1, "1× 原速"),
                (2, "2× 倍速"),
                (3, "3× 倍速"),
                (5, "5× 倍速"),
            };
            AddDropdown(grp, "CombatSpeedDropdown", "战斗倍速记忆", combatOpts,
                () => CombatPatch.GetRememberedCombatSpeed(),
                val =>
                {
                    CombatPatch.SetRememberedCombatSpeed(val);
                    RefreshLocalControls();
                });

            // 局外过场加速（1:1 原版 TMP_Dropdown）
            (int Val, string Label)[] outOpts =
            {
                (1, "1× 原速"),
                (2, "2× 轻快"),
                (4, "4× 疾速"),
                (6, "6× 极速"),
            };
            AddDropdown(grp, "OutSpeedDropdown", "局外过场加速", outOpts,
                () => TimeScaleScopeManager.GetConfiguredOutOfCombatSpeed(),
                val =>
                {
                    if (BazaarLauncherPlugin.OutOfCombatSpeedMultiplier != null)
                    {
                        BazaarLauncherPlugin.OutOfCombatSpeedMultiplier.Value = val;
                        try { BazaarLauncherPlugin.OutOfCombatSpeedMultiplier.ConfigFile?.Save(); } catch { }
                    }
                    QoLConvenienceModule.Instance?.ApplyHotSettingsOnMainThread();
                    RefreshLocalControls();
                });

            AddQoLToggle(grp, "打野战后自动跳过", () => BazaarLauncherPlugin.AutoSkipPvePostCombat);
            AddQoLToggle(grp, "关闭英雄与商人闲聊语音", () => BazaarLauncherPlugin.MuteIdleVoice);
            AddQoLToggle(grp, "关闭十天票过渡白闪", () => BazaarLauncherPlugin.SkipTinyWorldFlash);
            AddQoLToggle(grp, "跳过 PvP 开战过场动画", () => BazaarLauncherPlugin.SkipPvpVsIntro);
            AddQoLToggle(grp, "跳过发牌揭幕特效", () => BazaarLauncherPlugin.SkipBoardRevealEffect);
            AddQoLToggle(grp, "极速开箱（快进与一键全开）", () => BazaarLauncherPlugin.FastChestOpening);
            AddQoLToggle(grp, "主大厅右键排除随机英雄", () => BazaarLauncherPlugin.HeroRandomExclude);
        }

        // ── 分组 3：预览与军师 ────────────────────────────────────────────────

        private void BuildGroup3PreviewAndAdvisor(Transform parent)
        {
            Transform grp = CreateTransparentGroup(parent, "Group_PreviewAdvisor", UnifiedGroupTitles[2], withTopDivider: true);

            // Code178-R8：野怪原版预览与左右独立样式（金框 / 翠栏 / 铜章 / 棱格 / 简报）
            AddToggle(grp, "恢复原版野怪预览",
                Desktop.GetOriginalMonsterPreview,
                Desktop.SetOriginalMonsterPreview);

            var stylePresetOpts = new (int Value, string Label)[Desktop.StylePresetNames.Length];
            for (int i = 0; i < Desktop.StylePresetNames.Length; i++)
            {
                stylePresetOpts[i] = (i, Desktop.StylePresetNames[i]);
            }
            AddDropdown(grp, "AdvisorPreset178", "军师样式", stylePresetOpts,
                () => Desktop.GetStylePreset(right: false),
                n => Desktop.SetStylePreset(right: false, n));
            AddDropdown(grp, "DetailPreset178", "详情样式", stylePresetOpts,
                () => Desktop.GetStylePreset(right: true),
                n => Desktop.SetStylePreset(right: true, n));

            // 优化简体中文翻译
            AddToggle(grp, "优化简体中文翻译",
                IsL10nOverlayEnabled,
                val =>
                {
                    BazaarLauncherPlugin.Host?.SetModuleEnabled("bazaar.l10n.overlay", val);
                    CustomGameplayUI.Instance?.ShowToastBanner(val ? "已启用优化简体中文翻译" : "已关闭优化简体中文翻译");
                });

            // 军师助手总开关 + 7 项分开关
            AddAdvisorToggle(grp, "开启局内军师助手", () => BazaarLauncherPlugin.AdvisorHudEnabled);
            AddAdvisorToggle(grp, "显示野怪胜率与任务提示", () => BazaarLauncherPlugin.AdvisorShowMonsterWinRate);
            AddAdvisorToggle(grp, "显示事件详情预览", () => BazaarLauncherPlugin.AdvisorShowEventPreview);
            AddAdvisorToggle(grp, "显示背包物品提醒", () => BazaarLauncherPlugin.AdvisorShowStashDigest);
            AddAdvisorToggle(grp, "显示伤害与防御曲线", () => BazaarLauncherPlugin.AdvisorShowCurvePanel);
            AddAdvisorToggle(grp, "悬停预览购买提升", () => BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve);
            AddToggle(grp, "右下角战斗计时与倍速栏",
                CombatAdvisorHudModule.GetCombatControlPanelEnabled,
                CombatAdvisorHudModule.SetCombatControlPanelEnabled);
            AddAdvisorToggle(grp, "卡牌详情显示触发统计", () => BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain);

            Transform resetRow = CreateTransparentActionRow(grp, "AdvisorResetRow");
            CreateNativeButton(resetRow, "BtnResetHudPos", "重置浮窗位置", () =>
            {
                CombatAdvisorHudModule.ResetAllHudPositions();
                CustomGameplayUI.Instance?.ShowToastBanner("已重置浮窗位置");
            }, flexW: 1f);
        }

        // ── 分组 4：藏品与显示 ────────────────────────────────────────────────

        private void BuildGroup4CollectionAndDisplay(Transform parent)
        {
            Transform grp = CreateTransparentGroup(parent, "Group_CollectionDisplay", UnifiedGroupTitles[3], withTopDivider: true);

            _togUnlockAllFoil = CreateNativeToggle(grp, "TogUnlockAllFoil",
                "解锁全部闪卡",
                false,
                OnUnlockAllFoilToggled);

            _togAutoEquipFoil = CreateNativeToggle(grp, "TogAutoEquipFoil",
                "自动装备已拥有闪卡",
                false,
                OnAutoEquipFoilToggled);

            _lblFoilStatus = CreateHintText(grp, "FoilStatus", FormatFoilSkinsSubtitle(null), ColNativeHintMuted);

            _togLocalRankDisplay = CreateNativeToggle(grp, "TogLocalRankDisplay",
                "显示本地段位",
                true,
                OnLocalRankDisplayToggled);

            _lblLocalRankStatus = CreateHintText(grp, "LocalRankStatus", FormatLocalRankSubtitle(null), ColNativeHintMuted);
        }

        // ── 问题反馈（纯事件驱动，复用 PcDiagnosticsBundler） ──────────────

        private void BuildQuickDiagnosticsFooter(Transform parent)
        {
            Transform grp = CreateTransparentGroup(parent, "Group_QuickDiagnostics", "问题反馈", withTopDivider: true);

            Transform btnRow = CreateTransparentActionRow(grp, "QuickDiagRow");
            _btnUploadDiag = CreateNativeButton(btnRow, "BtnNativeUploadDiag", "上报日志", OnUploadDiagnosticsClicked, flexW: 1.35f);
            _btnExportDiag = CreateNativeButton(btnRow, "BtnNativeExportDiag", "导出本地日志", OnExportDiagnosticsClicked, flexW: 1f);

            _lblDiagStatus = CreateHintText(grp, "QuickDiagStatus",
                "遇到卡顿或异常时，可一键上传日志方便排查（不含个人隐私）。",
                ColNativeHintMuted);
        }

        // ── 1:1 原版 Prefab 克隆与透明容器构建原语 ────────────────────────────

        private Transform CreateTransparentGroup(Transform parent, string name, string title, bool withTopDivider)
        {
            if (withTopDivider)
            {
                CreateSubtleDivider(parent);
            }
            GameObject grp = CreateTransparentVerticalContainer(parent, name, padLeft: 0, padTop: 6, padBottom: 10, spacing: 16f);
            CreateSectionHeader(grp.transform, title, isMainTitle: false);
            return grp.transform;
        }

        private static GameObject CreateTransparentVerticalContainer(Transform parent, string name, int padLeft, int padTop, int padBottom, float spacing)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, worldPositionStays: false);
            var vlg = go.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(padLeft, 0, padTop, padBottom);
            vlg.spacing = spacing;
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
            return go;
        }

        private Transform CreateTransparentActionRow(Transform parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, worldPositionStays: false);
            var hlg = go.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 20f;
            hlg.padding = new RectOffset(0, 0, 6, 4);
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = false;

            float rowH = Mathf.Max(_tpl.ButtonHeight, 60f) + 10f;
            var le = go.AddComponent<LayoutElement>();
            le.minHeight = rowH;
            le.preferredHeight = rowH;
            return go.transform;
        }

        private static void CreateSubtleDivider(Transform parent)
        {
            var wrapper = new GameObject("SectionDivider", typeof(RectTransform));
            wrapper.transform.SetParent(parent, worldPositionStays: false);
            var le = wrapper.AddComponent<LayoutElement>();
            le.minHeight = 14f;
            le.preferredHeight = 14f;
            le.flexibleWidth = 1f;

            var line = new GameObject("Hairline", typeof(RectTransform));
            line.transform.SetParent(wrapper.transform, worldPositionStays: false);
            var rt = (RectTransform)line.transform;
            rt.anchorMin = new Vector2(0f, 0.5f);
            rt.anchorMax = new Vector2(1f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = new Vector2(0f, -1f);
            rt.offsetMax = new Vector2(0f, 1f);

            var img = line.AddComponent<Image>();
            img.color = ColNativeDivider;
            img.raycastTarget = false;
        }

        private TMP_Text CreateSectionHeader(Transform parent, string title, bool isMainTitle)
        {
            // 按高分 Canvas 原版下拉行外标签实测字号（_tpl.ReferenceLabelFontSize）等比派生，绝不用 32f/48f 硬上限压小
            float refSize = _tpl.ReferenceLabelFontSize > 20f ? _tpl.ReferenceLabelFontSize : 48f;
            float targetSize = isMainTitle
                ? Mathf.Max(refSize * 1.25f, 56f)
                : Mathf.Max(refSize * 0.90f, 40f);
            float minH = Mathf.Max(targetSize * 1.38f, isMainTitle ? 78f : 56f);
            Color targetColor = isMainTitle ? ColNativeTitleGold : ColNativeGroupGold;

            if (_tpl.SectionHeaderTemplate != null && _stagingRoot != null)
            {
                GameObject clone = UnityEngine.Object.Instantiate(_tpl.SectionHeaderTemplate, _stagingRoot.transform, worldPositionStays: false);
                clone.name = isMainTitle ? "Header_Main" : "Header_" + title;
                StripInterferingVanillaScripts(clone, keepToggle: false, keepButton: false, keepDropdown: false);
                ClearOpaqueBackgroundImages(clone);

                TMP_Text tmp = clone.GetComponentInChildren<TMP_Text>(includeInactive: true);
                if (tmp != null)
                {
                    EnsureChineseFontSupport(tmp, _tpl.FallbackCjkFont, title);
                    tmp.enableAutoSizing = false;
                    tmp.fontStyle = FontStyles.Bold;
                    tmp.text = title;
                    tmp.fontSize = targetSize;
                    tmp.color = targetColor;
                    tmp.alignment = TextAlignmentOptions.MidlineLeft;
                    tmp.textWrappingMode = TextWrappingModes.NoWrap;
                    tmp.overflowMode = TextOverflowModes.Overflow;
                    tmp.raycastTarget = false;

                    // 确保标题文本节点拉满行宽，避免窄框裁切或偏窄居中
                    if (tmp.gameObject != clone && tmp.rectTransform != null)
                    {
                        tmp.rectTransform.anchorMin = Vector2.zero;
                        tmp.rectTransform.anchorMax = Vector2.one;
                        tmp.rectTransform.offsetMin = Vector2.zero;
                        tmp.rectTransform.offsetMax = Vector2.zero;
                    }

                    var csf = clone.GetComponent<ContentSizeFitter>();
                    if (csf != null) DestroyComponentImmediateSafe(csf);
                    var tmpCsf = tmp.GetComponent<ContentSizeFitter>();
                    if (tmpCsf != null) DestroyComponentImmediateSafe(tmpCsf);

                    var le = clone.GetComponent<LayoutElement>() ?? clone.AddComponent<LayoutElement>();
                    le.minHeight = minH;
                    le.preferredHeight = minH;
                    le.preferredWidth = -1f;
                    le.flexibleWidth = 1f;

                    clone.transform.SetParent(parent, worldPositionStays: false);
                    clone.SetActive(true);
                    return tmp;
                }
                DestroyObjectImmediateSafe(clone);
            }

            // 原版高分比例兜底标题（全透明底 + 粗体暖金大字）
            var go = new GameObject(isMainTitle ? "Header_Main" : "Header_" + title, typeof(RectTransform));
            go.transform.SetParent(parent, worldPositionStays: false);
            var fbTmp = go.AddComponent<TextMeshProUGUI>();
            CopyFallbackTextStyle(fbTmp, targetSize, targetColor, FontStyles.Bold);
            fbTmp.enableAutoSizing = false;
            fbTmp.text = title;
            fbTmp.alignment = TextAlignmentOptions.MidlineLeft;
            fbTmp.textWrappingMode = TextWrappingModes.NoWrap;
            fbTmp.overflowMode = TextOverflowModes.Overflow;
            fbTmp.raycastTarget = false;

            var fbLe = go.AddComponent<LayoutElement>();
            fbLe.minHeight = minH;
            fbLe.preferredHeight = minH;
            fbLe.flexibleWidth = 1f;
            return fbTmp;
        }

        private TMP_Text CreateHintText(Transform parent, string name, string text, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, worldPositionStays: false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            float refSize = _tpl.ReferenceLabelFontSize > 20f ? _tpl.ReferenceLabelFontSize : 48f;
            float hintSize = Mathf.Max(refSize * 0.55f, 24f);
            CopyFallbackTextStyle(tmp, hintSize, color, FontStyles.Normal);
            tmp.enableAutoSizing = false;
            tmp.text = text ?? string.Empty;
            tmp.alignment = TextAlignmentOptions.TopLeft;
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.raycastTarget = false;

            var le = go.AddComponent<LayoutElement>();
            le.minHeight = Mathf.Max(hintSize * 1.55f, 36f);
            le.flexibleWidth = 1f;
            return tmp;
        }

        private NativeToggleRef CreateNativeToggle(Transform parent, string name, string label, bool initialValue, Action<bool> onChanged)
        {
            if (_tpl.ToggleRowTemplate != null && _stagingRoot != null)
            {
                GameObject clone = UnityEngine.Object.Instantiate(_tpl.ToggleRowTemplate, _stagingRoot.transform, worldPositionStays: false);
                clone.name = "NativeCheckbox";
                StripInterferingVanillaScripts(clone, keepToggle: true, keepButton: false, keepDropdown: false);

                Toggle toggle = clone.GetComponentInChildren<Toggle>(includeInactive: true);
                if (toggle != null)
                {
                    toggle.onValueChanged = new Toggle.ToggleEvent();
                    toggle.group = null;
                    toggle.SetIsOnWithoutNotify(initialValue);

                    // 彻底根治原版 Toggle 内部隐藏 TMP_Text 吞字：不复用克隆体内部任何未知 TMP_Text，
                    // 将除 toggle.graphic 之外的内部文本全部清空隐藏，无条件采用透明 HorizontalLayoutGroup 行容器。
                    var innerTexts = clone.GetComponentsInChildren<TMP_Text>(includeInactive: true);
                    for (int i = 0; i < innerTexts.Length; i++)
                    {
                        TMP_Text other = innerTexts[i];
                        if (other == null) continue;
                        if (toggle.graphic != null && other.transform == toggle.graphic.transform) continue;
                        other.text = string.Empty;
                        other.gameObject.SetActive(false);
                    }

                    float refSize = _tpl.ReferenceLabelFontSize > 20f ? _tpl.ReferenceLabelFontSize : 48f;
                    float boxSize = Mathf.Clamp(MeasureNativeHeight(clone, _tpl.ToggleBoxSize), 48f, Mathf.Max(refSize * 1.45f, 96f));
                    float labelSize = Mathf.Max(refSize * 0.75f, 34f);
                    float rowH = Mathf.Max(boxSize + 12f, refSize * 1.35f);

                    var row = new GameObject(name, typeof(RectTransform));
                    row.transform.SetParent(parent, worldPositionStays: false);
                    var hlg = row.AddComponent<HorizontalLayoutGroup>();
                    hlg.spacing = 22f;
                    hlg.padding = new RectOffset(0, 8, 4, 4);
                    hlg.childAlignment = TextAnchor.MiddleLeft;
                    hlg.childControlWidth = true;
                    hlg.childControlHeight = true;
                    hlg.childForceExpandWidth = false;
                    hlg.childForceExpandHeight = false;

                    var rowLe = row.AddComponent<LayoutElement>();
                    rowLe.minHeight = rowH;
                    rowLe.preferredHeight = -1f;
                    rowLe.flexibleWidth = 1f;

                    var cloneCsf = clone.GetComponent<ContentSizeFitter>();
                    if (cloneCsf != null) DestroyComponentImmediateSafe(cloneCsf);
                    clone.transform.SetParent(row.transform, worldPositionStays: false);
                    clone.transform.localScale = Vector3.one;
                    var boxLe = clone.GetComponent<LayoutElement>() ?? clone.AddComponent<LayoutElement>();
                    boxLe.minWidth = boxSize;
                    boxLe.preferredWidth = boxSize;
                    boxLe.minHeight = boxSize;
                    boxLe.preferredHeight = boxSize;
                    boxLe.flexibleWidth = 0f;
                    boxLe.flexibleHeight = 0f;
                    clone.SetActive(true);

                    var lblGo = new GameObject("Label", typeof(RectTransform));
                    lblGo.transform.SetParent(row.transform, worldPositionStays: false);
                    var lblTmp = lblGo.AddComponent<TextMeshProUGUI>();
                    CopyFallbackTextStyle(lblTmp, labelSize, ColNativeLabelWarm, FontStyles.Normal);
                    lblTmp.enableAutoSizing = false;
                    lblTmp.text = label;
                    lblTmp.alignment = TextAlignmentOptions.MidlineLeft;
                    lblTmp.textWrappingMode = TextWrappingModes.Normal;
                    lblTmp.overflowMode = TextOverflowModes.Overflow;
                    lblTmp.raycastTarget = false;

                    var lblLe = lblGo.AddComponent<LayoutElement>();
                    lblLe.minWidth = 400f;
                    lblLe.flexibleWidth = 1f;
                    lblLe.minHeight = Mathf.Max(boxSize, labelSize * 1.35f);
                    lblGo.SetActive(true);
                    row.SetActive(true);

                    var handle = new NativeToggleRef
                    {
                        Root = row,
                        Toggle = toggle,
                        Label = lblTmp,
                    };
                    handle.SetValueWithoutNotify(initialValue);
                    if (onChanged != null)
                    {
                        toggle.onValueChanged.AddListener(v => onChanged(v));
                    }
                    return handle;
                }
                DestroyObjectImmediateSafe(clone);
            }

            return CreateFallbackToggle(parent, name, label, initialValue, onChanged);
        }

        private NativeToggleRef CreateFallbackToggle(Transform parent, string name, string label, bool initialValue, Action<bool> onChanged)
        {
            var row = new GameObject(name, typeof(RectTransform));
            row.transform.SetParent(parent, worldPositionStays: false);
            var hlg = row.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 18f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            var rowLe = row.AddComponent<LayoutElement>();
            rowLe.minHeight = 60f;
            rowLe.flexibleWidth = 1f;

            var toggle = row.AddComponent<Toggle>();

            // 46x46 原版比例鎏金暗蓝复选框（外框用四边描边或底框，绝不使用无 Sprite 的实心大色块）
            var boxFrame = new GameObject("BoxFrame", typeof(RectTransform));
            boxFrame.transform.SetParent(row.transform, worldPositionStays: false);
            var frameImg = boxFrame.AddComponent<Image>();
            frameImg.color = ColNativeGroupGold;
            var boxLe = boxFrame.AddComponent<LayoutElement>();
            boxLe.minWidth = 44f;
            boxLe.preferredWidth = 44f;
            boxLe.minHeight = 44f;
            boxLe.preferredHeight = 44f;

            var boxInner = new GameObject("BoxInner", typeof(RectTransform));
            boxInner.transform.SetParent(boxFrame.transform, worldPositionStays: false);
            var innerRt = (RectTransform)boxInner.transform;
            innerRt.anchorMin = Vector2.zero;
            innerRt.anchorMax = Vector2.one;
            innerRt.offsetMin = new Vector2(3f, 3f);
            innerRt.offsetMax = new Vector2(-3f, -3f);
            var innerImg = boxInner.AddComponent<Image>();
            innerImg.color = ColFallbackBoxBg;
            innerImg.raycastTarget = false;

            var checkGo = new GameObject("Checkmark", typeof(RectTransform));
            checkGo.transform.SetParent(boxInner.transform, worldPositionStays: false);
            var checkRt = (RectTransform)checkGo.transform;
            checkRt.anchorMin = Vector2.zero;
            checkRt.anchorMax = Vector2.one;
            checkRt.offsetMin = Vector2.zero;
            checkRt.offsetMax = Vector2.zero;
            var checkTmp = checkGo.AddComponent<TextMeshProUGUI>();
            CopyFallbackTextStyle(checkTmp, 30f, ColNativeTitleGold, FontStyles.Bold);
            checkTmp.text = "✓";
            checkTmp.alignment = TextAlignmentOptions.Center;
            checkTmp.raycastTarget = false;

            var lblGo = new GameObject("Label", typeof(RectTransform));
            lblGo.transform.SetParent(row.transform, worldPositionStays: false);
            var lblTmp = lblGo.AddComponent<TextMeshProUGUI>();
            CopyFallbackTextStyle(lblTmp, Mathf.Clamp(_tpl.LabelFontSize, 26f, 30f), _tpl.LabelColor, FontStyles.Normal);
            lblTmp.text = label;
            lblTmp.alignment = TextAlignmentOptions.MidlineLeft;
            lblTmp.textWrappingMode = TextWrappingModes.Normal;
            lblTmp.overflowMode = TextOverflowModes.Ellipsis;
            var lblLe = lblGo.AddComponent<LayoutElement>();
            lblLe.flexibleWidth = 1f;
            lblLe.minHeight = 52f;

            toggle.targetGraphic = frameImg;
            toggle.graphic = checkTmp;
            toggle.SetIsOnWithoutNotify(initialValue);
            checkTmp.enabled = initialValue;

            if (onChanged != null)
            {
                toggle.onValueChanged.AddListener(v =>
                {
                    checkTmp.enabled = v;
                    onChanged(v);
                });
            }

            return new NativeToggleRef
            {
                Root = row,
                Toggle = toggle,
                Label = lblTmp,
                FallbackCheckText = checkTmp,
            };
        }

        private NativeDropdownRef CreateNativeDropdown(
            Transform parent,
            string name,
            string label,
            string[] optionLabels,
            int initialIndex,
            Action<int> onChanged)
        {
            if (_stagingRoot != null && (_tpl.DropdownRowTemplate != null || _tpl.DropdownControlTemplate != null))
            {
                GameObject rowGo = null;
                TMP_Dropdown clonedDd = null;

                if (_tpl.DropdownRowTemplate != null)
                {
                    rowGo = UnityEngine.Object.Instantiate(_tpl.DropdownRowTemplate, _stagingRoot.transform, worldPositionStays: false);
                    rowGo.name = name;
                    StripInterferingVanillaScripts(rowGo, keepToggle: false, keepButton: false, keepDropdown: true);
                    clonedDd = rowGo.GetComponentInChildren<TMP_Dropdown>(includeInactive: true);
                    if (clonedDd != null)
                    {
                        clonedDd = NormalizeToPureTmpDropdown(clonedDd);
                        ConfigureDropdownRowOuterLabels(rowGo, clonedDd.transform, label);
                    }
                }
                else if (_tpl.DropdownControlTemplate != null)
                {
                    rowGo = new GameObject(name, typeof(RectTransform));
                    rowGo.transform.SetParent(_stagingRoot.transform, worldPositionStays: false);
                    var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
                    hlg.spacing = 20f;
                    hlg.childAlignment = TextAnchor.MiddleLeft;
                    hlg.childControlWidth = true;
                    hlg.childControlHeight = true;
                    hlg.childForceExpandWidth = false;
                    hlg.childForceExpandHeight = false;

                    var lblGo = new GameObject("Label", typeof(RectTransform));
                    lblGo.transform.SetParent(rowGo.transform, worldPositionStays: false);
                    var lblTmp = lblGo.AddComponent<TextMeshProUGUI>();
                    CopyFallbackTextStyle(lblTmp, Mathf.Clamp(_tpl.LabelFontSize, 26f, 30f), _tpl.LabelColor, FontStyles.Bold);
                    lblTmp.text = label;
                    lblTmp.alignment = TextAlignmentOptions.MidlineLeft;
                    lblTmp.textWrappingMode = TextWrappingModes.NoWrap;
                    lblTmp.overflowMode = TextOverflowModes.Ellipsis;
                    var lblLe = lblGo.AddComponent<LayoutElement>();
                    lblLe.minWidth = 220f;
                    lblLe.flexibleWidth = 1f;
                    lblLe.minHeight = 56f;

                    GameObject ddClone = UnityEngine.Object.Instantiate(_tpl.DropdownControlTemplate.gameObject, rowGo.transform, worldPositionStays: false);
                    ddClone.name = "Dropdown";
                    StripInterferingVanillaScripts(ddClone, keepToggle: false, keepButton: false, keepDropdown: true);
                    clonedDd = ddClone.GetComponent<TMP_Dropdown>();
                    if (clonedDd != null)
                    {
                        clonedDd = NormalizeToPureTmpDropdown(clonedDd);
                    }
                    var ddLe = ddClone.GetComponent<LayoutElement>() ?? ddClone.AddComponent<LayoutElement>();
                    ddLe.minWidth = 360f;
                    ddLe.preferredWidth = 420f;
                    ddLe.minHeight = Mathf.Max(_tpl.DropdownRowHeight, 62f);
                    ddLe.preferredHeight = Mathf.Max(_tpl.DropdownRowHeight, 62f);
                }

                if (rowGo != null && clonedDd != null)
                {
                    ConfigureClonedDropdownControl(clonedDd, optionLabels, initialIndex);

                    float rowH = Mathf.Max(_tpl.DropdownRowHeight, 68f);
                    var le = rowGo.GetComponent<LayoutElement>() ?? rowGo.AddComponent<LayoutElement>();
                    le.minHeight = rowH;
                    if (rowGo.GetComponent<LayoutGroup>() == null)
                    {
                        le.preferredHeight = rowH;
                    }
                    le.preferredWidth = -1f;
                    le.flexibleWidth = 1f;

                    rowGo.transform.SetParent(parent, worldPositionStays: false);
                    rowGo.SetActive(true);
                    if (clonedDd.template != null)
                    {
                        clonedDd.template.gameObject.SetActive(false);
                    }
                    clonedDd.RefreshShownValue();

                    if (onChanged != null)
                    {
                        clonedDd.onValueChanged.AddListener(idx => onChanged(idx));
                    }

                    return new NativeDropdownRef
                    {
                        Root = rowGo,
                        Dropdown = clonedDd,
                    };
                }

                if (rowGo != null) DestroyObjectImmediateSafe(rowGo);
            }

            return CreateFallbackSegmentedSelector(parent, name, label, optionLabels, initialIndex, onChanged);
        }

        /// <summary>
        /// 若克隆自原版 LocalizedTMPDropdown，则剥离并替换为纯 TMP_Dropdown（完整保留视觉/模板/音效引用），
        /// 彻底杜绝 LocalizedTMPDropdown.Start() 用原版 m_LocalizedOptions 清空并覆写自定义选项。
        /// </summary>
        private static TMP_Dropdown NormalizeToPureTmpDropdown(TMP_Dropdown source)
        {
            if (source == null || source.GetType() == typeof(TMP_Dropdown))
            {
                return source;
            }

            // 先清空私有 m_LocalizedOptions 防御任何残余回调
            if (_localizedDropdownOptionsField != null)
            {
                try { _localizedDropdownOptionsField.SetValue(source, null); }
                catch { }
            }

            GameObject go = source.gameObject;
            RectTransform tpl = source.template;
            TMP_Text capText = source.captionText;
            Image capImg = source.captionImage;
            Graphic placeholder = source.placeholder;
            TMP_Text itemText = source.itemText;
            Image itemImg = source.itemImage;
            float fadeSpeed = source.alphaFadeSpeed;
            Graphic targetGraphic = source.targetGraphic;
            Selectable.Transition transition = source.transition;
            ColorBlock colors = source.colors;
            SpriteState spriteState = source.spriteState;
            AnimationTriggers animTriggers = source.animationTriggers;
            Navigation navigation = source.navigation;
            bool interactable = source.interactable;

            DestroyComponentImmediateSafe(source);
            TMP_Dropdown pure = go.AddComponent<TMP_Dropdown>();
            pure.template = tpl;
            pure.captionText = capText;
            pure.captionImage = capImg;
            pure.placeholder = placeholder;
            pure.itemText = itemText;
            pure.itemImage = itemImg;
            pure.alphaFadeSpeed = fadeSpeed;
            pure.targetGraphic = targetGraphic;
            pure.transition = transition;
            pure.colors = colors;
            pure.spriteState = spriteState;
            pure.animationTriggers = animTriggers;
            pure.navigation = navigation;
            pure.interactable = interactable;

            // 若节点上带 SoundUIEmitter，同步刷新其 selectable 字段指向新的纯 TMP_Dropdown
            if (_soundEmitterSelectableField != null)
            {
                var mbs = go.GetComponents<MonoBehaviour>();
                for (int i = 0; i < mbs.Length; i++)
                {
                    if (mbs[i] != null && string.Equals(mbs[i].GetType().Name, "SoundUIEmitter", StringComparison.Ordinal))
                    {
                        try { _soundEmitterSelectableField.SetValue(mbs[i], pure); }
                        catch { }
                    }
                }
            }

            return pure;
        }

        private void ConfigureDropdownRowOuterLabels(GameObject rowGo, Transform dropdownTransform, string label)
        {
            var texts = rowGo.GetComponentsInChildren<TMP_Text>(includeInactive: true);
            bool setPrimary = false;
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text t = texts[i];
                if (t == null || t.transform.IsChildOf(dropdownTransform)) continue;
                if (!setPrimary)
                {
                    setPrimary = true;
                    EnsureChineseFontSupport(t, _tpl.FallbackCjkFont, label);
                    t.text = label;
                    if (t.fontSize < 22f) t.fontSize = Mathf.Clamp(_tpl.LabelFontSize, 26f, 30f);
                    t.textWrappingMode = TextWrappingModes.NoWrap;
                    t.overflowMode = TextOverflowModes.Overflow;
                }
                else
                {
                    t.text = string.Empty;
                }
            }
        }

        private void ConfigureClonedDropdownControl(TMP_Dropdown dd, string[] optionLabels, int initialIndex)
        {
            string probeText = optionLabels != null && optionLabels.Length > 0
                ? string.Join("", optionLabels)
                : "自动帧率倍速预设";

            dd.onValueChanged = new TMP_Dropdown.DropdownEvent();
            dd.ClearOptions();

            var optData = new List<TMP_Dropdown.OptionData>(optionLabels.Length);
            for (int i = 0; i < optionLabels.Length; i++)
            {
                optData.Add(new TMP_Dropdown.OptionData(optionLabels[i] ?? string.Empty));
            }
            dd.AddOptions(optData);

            // 确保标题与下拉列表模板内全部 TMP_Text 均具备中文字形支持且无方框
            var allTexts = dd.GetComponentsInChildren<TMP_Text>(includeInactive: true);
            for (int i = 0; i < allTexts.Length; i++)
            {
                TMP_Text t = allTexts[i];
                if (t == null) continue;
                EnsureChineseFontSupport(t, _tpl.FallbackCjkFont, probeText);
                if (t.fontSize < 20f) t.fontSize = 26f;
                t.textWrappingMode = TextWrappingModes.NoWrap;
                t.overflowMode = TextOverflowModes.Ellipsis;
            }
            if (dd.captionText != null) EnsureChineseFontSupport(dd.captionText, _tpl.FallbackCjkFont, probeText);
            if (dd.itemText != null) EnsureChineseFontSupport(dd.itemText, _tpl.FallbackCjkFont, probeText);

            if (dd.template != null)
            {
                StripInterferingVanillaScripts(dd.template.gameObject, keepToggle: true, keepButton: false, keepDropdown: false);
                dd.template.gameObject.SetActive(false);
            }

            int clamped = optionLabels.Length > 0 ? Mathf.Clamp(initialIndex, 0, optionLabels.Length - 1) : 0;
            dd.SetValueWithoutNotify(clamped);
            dd.RefreshShownValue();
        }

        private NativeDropdownRef CreateFallbackSegmentedSelector(
            Transform parent,
            string name,
            string label,
            string[] optionLabels,
            int initialIndex,
            Action<int> onChanged)
        {
            var row = new GameObject(name, typeof(RectTransform));
            row.transform.SetParent(parent, worldPositionStays: false);
            var hlg = row.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 12f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            var rowLe = row.AddComponent<LayoutElement>();
            rowLe.minHeight = 62f;
            rowLe.preferredHeight = 62f;
            rowLe.flexibleWidth = 1f;

            var lblGo = new GameObject("Label", typeof(RectTransform));
            lblGo.transform.SetParent(row.transform, worldPositionStays: false);
            var lblTmp = lblGo.AddComponent<TextMeshProUGUI>();
            CopyFallbackTextStyle(lblTmp, Mathf.Clamp(_tpl.LabelFontSize, 26f, 30f), _tpl.LabelColor, FontStyles.Bold);
            lblTmp.text = label;
            lblTmp.alignment = TextAlignmentOptions.MidlineLeft;
            lblTmp.textWrappingMode = TextWrappingModes.NoWrap;
            var lblLe = lblGo.AddComponent<LayoutElement>();
            lblLe.minWidth = 200f;
            lblLe.preferredWidth = 220f;
            lblLe.minHeight = 54f;

            var imgs = new Image[optionLabels.Length];
            var txts = new TMP_Text[optionLabels.Length];

            void ApplySelectedVisual(int activeIdx)
            {
                for (int i = 0; i < optionLabels.Length; i++)
                {
                    bool active = i == activeIdx;
                    if (imgs[i] != null) imgs[i].color = active ? ColFallbackBtnActive : ColFallbackBtnBg;
                    if (txts[i] != null)
                    {
                        txts[i].color = active ? ColNativeTitleGold : ColNativeLabelWarm;
                        txts[i].fontStyle = active ? FontStyles.Bold : FontStyles.Normal;
                    }
                }
            }

            for (int i = 0; i < optionLabels.Length; i++)
            {
                int capturedIdx = i;
                var bGo = new GameObject("Opt_" + i, typeof(RectTransform));
                bGo.transform.SetParent(row.transform, worldPositionStays: false);
                var img = bGo.AddComponent<Image>();
                img.color = ColFallbackBtnBg;
                var btn = bGo.AddComponent<Button>();
                btn.targetGraphic = img;
                var bLe = bGo.AddComponent<LayoutElement>();
                bLe.flexibleWidth = 1f;
                bLe.minHeight = 54f;
                bLe.preferredHeight = 54f;

                var tGo = new GameObject("Text", typeof(RectTransform));
                tGo.transform.SetParent(bGo.transform, worldPositionStays: false);
                var trt = (RectTransform)tGo.transform;
                trt.anchorMin = Vector2.zero;
                trt.anchorMax = Vector2.one;
                trt.offsetMin = new Vector2(8f, 4f);
                trt.offsetMax = new Vector2(-8f, -4f);
                var txt = tGo.AddComponent<TextMeshProUGUI>();
                CopyFallbackTextStyle(txt, 22f, ColNativeLabelWarm, FontStyles.Normal);
                txt.text = optionLabels[i];
                txt.alignment = TextAlignmentOptions.Center;
                txt.enableAutoSizing = true;
                txt.fontSizeMin = 18f;
                txt.fontSizeMax = 24f;
                txt.textWrappingMode = TextWrappingModes.NoWrap;
                txt.raycastTarget = false;

                imgs[i] = img;
                txts[i] = txt;
                btn.onClick.AddListener(() =>
                {
                    ApplySelectedVisual(capturedIdx);
                    onChanged?.Invoke(capturedIdx);
                });
            }

            ApplySelectedVisual(initialIndex);
            return new NativeDropdownRef
            {
                Root = row,
                FallbackSelectIndex = ApplySelectedVisual,
            };
        }

        private NativeButtonRef CreateNativeButton(Transform parent, string name, string label, Action onClick, float flexW = 1f)
        {
            float btnH = Mathf.Clamp(_tpl.ButtonHeight, 60f, 88f);

            if (_tpl.ButtonTemplate != null && _stagingRoot != null)
            {
                GameObject clone = UnityEngine.Object.Instantiate(_tpl.ButtonTemplate, _stagingRoot.transform, worldPositionStays: false);
                clone.name = name;
                StripInterferingVanillaScripts(clone, keepToggle: false, keepButton: true, keepDropdown: false);

                Button btn = clone.GetComponentInChildren<Button>(includeInactive: true);
                if (btn != null)
                {
                    btn.onClick = new Button.ButtonClickedEvent();
                    btn.interactable = true;

                    var csf = clone.GetComponent<ContentSizeFitter>();
                    if (csf != null) DestroyComponentImmediateSafe(csf);

                    TMP_Text lbl = FindPrimaryButtonLabel(clone, btn);
                    if (lbl != null)
                    {
                        EnsureChineseFontSupport(lbl, _tpl.FallbackCjkFont, label);
                        lbl.text = label;
                        float maxSize = Mathf.Clamp(lbl.fontSize > 1f ? lbl.fontSize : 28f, 24f, 32f);
                        lbl.enableAutoSizing = true;
                        lbl.fontSizeMin = 18f;
                        lbl.fontSizeMax = maxSize;
                        lbl.textWrappingMode = TextWrappingModes.NoWrap;
                        lbl.overflowMode = TextOverflowModes.Ellipsis;
                    }

                    var le = clone.GetComponent<LayoutElement>() ?? clone.AddComponent<LayoutElement>();
                    le.minHeight = btnH;
                    le.preferredHeight = btnH;
                    le.minWidth = 180f;
                    le.preferredWidth = -1f;
                    le.flexibleWidth = flexW;

                    clone.transform.SetParent(parent, worldPositionStays: false);
                    clone.SetActive(true);

                    if (onClick != null)
                    {
                        btn.onClick.AddListener(() => onClick());
                    }

                    return new NativeButtonRef
                    {
                        Root = clone,
                        Button = btn,
                        Label = lbl,
                    };
                }
                DestroyObjectImmediateSafe(clone);
            }

            // 原版同比例深蓝鎏金兜底按钮（绝不使用土黄实心大块）
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, worldPositionStays: false);
            var borderImg = go.AddComponent<Image>();
            borderImg.color = ColNativeGroupGold;

            var innerGo = new GameObject("Fill", typeof(RectTransform));
            innerGo.transform.SetParent(go.transform, worldPositionStays: false);
            var irt = (RectTransform)innerGo.transform;
            irt.anchorMin = Vector2.zero;
            irt.anchorMax = Vector2.one;
            irt.offsetMin = new Vector2(2f, 2f);
            irt.offsetMax = new Vector2(-2f, -2f);
            var fillImg = innerGo.AddComponent<Image>();
            fillImg.color = ColFallbackBtnBg;

            var fbBtn = go.AddComponent<Button>();
            fbBtn.targetGraphic = fillImg;
            var cb = fbBtn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.25f, 1.25f, 1.25f, 1f);
            cb.pressedColor = new Color(0.85f, 0.85f, 0.85f, 1f);
            cb.selectedColor = ColFallbackBtnHover;
            fbBtn.colors = cb;
            if (onClick != null) fbBtn.onClick.AddListener(() => onClick());

            var txtGo = new GameObject("Label", typeof(RectTransform));
            txtGo.transform.SetParent(innerGo.transform, worldPositionStays: false);
            var trt = (RectTransform)txtGo.transform;
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(14f, 6f);
            trt.offsetMax = new Vector2(-14f, -6f);
            var txt = txtGo.AddComponent<TextMeshProUGUI>();
            CopyFallbackTextStyle(txt, 26f, ColNativeTitleGold, FontStyles.Bold);
            txt.text = label;
            txt.alignment = TextAlignmentOptions.Center;
            txt.enableAutoSizing = true;
            txt.fontSizeMin = 18f;
            txt.fontSizeMax = 28f;
            txt.textWrappingMode = TextWrappingModes.NoWrap;
            txt.raycastTarget = false;

            var fbLe = go.AddComponent<LayoutElement>();
            fbLe.minHeight = btnH;
            fbLe.preferredHeight = btnH;
            fbLe.minWidth = 180f;
            fbLe.flexibleWidth = flexW;

            return new NativeButtonRef
            {
                Root = go,
                Button = fbBtn,
                Label = txt,
            };
        }

        private static TMP_Text FindPrimaryButtonLabel(GameObject clone, Button btn)
        {
            if (btn != null && _bazaarButtonTextField != null && string.Equals(btn.GetType().Name, "BazaarButtonController", StringComparison.Ordinal))
            {
                var explicitText = GetFieldSafe<TMP_Text>(btn, _bazaarButtonTextField);
                if (explicitText != null) return explicitText;
            }

            TMP_Text holdText = (btn != null && _bazaarButtonHoldToClickTextField != null && string.Equals(btn.GetType().Name, "BazaarButtonController", StringComparison.Ordinal))
                ? GetFieldSafe<TMP_Text>(btn, _bazaarButtonHoldToClickTextField)
                : null;

            var texts = clone.GetComponentsInChildren<TMP_Text>(includeInactive: true);
            TMP_Text fallback = null;
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text t = texts[i];
                if (t == null || t == holdText) continue;
                if (t.name.IndexOf("Hold", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (t.gameObject.activeSelf) return t;
                fallback ??= t;
            }
            return fallback;
        }

        private static void ExpandLabelRectIfUnconstrained(TMP_Text lbl)
        {
            if (lbl == null) return;
            RectTransform rt = lbl.rectTransform;
            if (rt == null || rt.parent == null) return;

            if (rt.parent.GetComponent<LayoutGroup>() != null)
            {
                var le = lbl.GetComponent<LayoutElement>() ?? lbl.gameObject.AddComponent<LayoutElement>();
                le.flexibleWidth = 1f;
                le.preferredWidth = -1f;
                return;
            }

            // 非 LayoutGroup 的原版 Toggle 预制体：若标签右侧未锚定拉伸到行尾，则延展右边界防止中文截断
            if (rt.anchorMax.x < 0.95f)
            {
                float leftOffset = rt.offsetMin.x;
                float minX = rt.anchorMin.x;
                rt.anchorMin = new Vector2(minX, 0f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.offsetMin = new Vector2(leftOffset, 0f);
                rt.offsetMax = new Vector2(-12f, 0f);
                lbl.alignment = TextAlignmentOptions.MidlineLeft;
            }
        }

        private static void ClearOpaqueBackgroundImages(GameObject root)
        {
            if (root == null) return;
            var imgs = root.GetComponentsInChildren<Image>(includeInactive: true);
            for (int i = 0; i < imgs.Length; i++)
            {
                if (imgs[i] == null) continue;
                imgs[i].color = Color.clear;
                imgs[i].enabled = false;
                imgs[i].raycastTarget = false;
            }
        }

        private void CopyFallbackTextStyle(TMP_Text target, float fontSize, Color color, FontStyles style)
        {
            if (target == null) return;
            TMP_FontAsset sampleFont = _tpl.SampleLabelStyle != null ? _tpl.SampleLabelStyle.font : null;
            if (sampleFont != null && FontSupportsChinese(sampleFont, "大盗扎设置性能"))
            {
                target.font = sampleFont;
                if (_tpl.SampleLabelStyle.fontSharedMaterial != null)
                {
                    target.fontSharedMaterial = _tpl.SampleLabelStyle.fontSharedMaterial;
                }
            }
            else if (_tpl.FallbackCjkFont != null)
            {
                target.font = _tpl.FallbackCjkFont;
            }
            target.enableAutoSizing = false;
            target.fontSize = fontSize;
            target.color = color;
            target.fontStyle = style;
        }

        // ── 业务绑定辅助方法 ──────────────────────────────────────────────────

        private void AddToggle(Transform parent, string label, Func<bool> getter, Action<bool> setter)
        {
            var th = CreateNativeToggle(parent, "NatOpt_" + label.GetHashCode(), label, getter(), val =>
            {
                setter(val);
                RefreshLocalControls();
            });
            _refreshers.Add(() => th?.SetValueWithoutNotify(getter()));
        }

        private void AddDropdown<T>(
            Transform parent,
            string name,
            string label,
            (T Value, string Label)[] options,
            Func<T> getter,
            Action<T> setter,
            IEqualityComparer<T> comparer = null)
        {
            var cmp = comparer ?? EqualityComparer<T>.Default;
            string[] labels = new string[options.Length];
            for (int i = 0; i < options.Length; i++) labels[i] = options[i].Label;

            int ResolveIndex()
            {
                T cur = getter();
                for (int i = 0; i < options.Length; i++)
                {
                    if (cmp.Equals(options[i].Value, cur)) return i;
                }
                return 0;
            }

            var ddRef = CreateNativeDropdown(parent, name, label, labels, ResolveIndex(), idx =>
            {
                if (idx >= 0 && idx < options.Length)
                {
                    setter(options[idx].Value);
                }
            });
            _refreshers.Add(() => ddRef?.SetIndexWithoutNotify(ResolveIndex()));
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

        // ── 黑匣子诊断与服务端全闪卡 / 本地段位异步同步 ──────────────────────

        private void SetQuickDiagBusy(bool busy, string statusText, Color statusColor)
        {
            _diagBusy = busy;
            _btnUploadDiag?.SetInteractable(!busy);
            _btnExportDiag?.SetInteractable(!busy);
            if (_lblDiagStatus != null)
            {
                _lblDiagStatus.text = statusText;
                _lblDiagStatus.color = statusColor;
            }
            RebuildSectionLayout();
        }

        private void OnUploadDiagnosticsClicked()
        {
            if (_diagBusy) return;
            SetQuickDiagBusy(true, "正在上传问题日志，请稍候...", ColNativeGroupGold);
            PcDiagnosticsBundler.UploadBundleReportAsync(result =>
            {
                if (this == null || gameObject == null) return;
                bool ok = result != null && result.Ok;
                string msg = result?.DisplayMessage ?? "上传未完成";
                SetQuickDiagBusy(false, msg, ok ? ColNativeSuccess : ColNativeError);
                CustomGameplayUI.Instance?.ShowDiagnosticUploadResultDialog(result);
            });
        }

        private void OnExportDiagnosticsClicked()
        {
            if (_diagBusy) return;
            SetQuickDiagBusy(true, "正在导出本地日志，请稍候...", ColNativeGroupGold);
            PcDiagnosticsBundler.ExportBundleToDiskAsync((ok, msg) =>
            {
                if (this == null || gameObject == null) return;
                SetQuickDiagBusy(false, msg, ok ? ColNativeSuccess : ColNativeError);
                CustomGameplayUI.Instance?.ShowToastBanner(ok ? "日志已导出并复制到剪贴板" : msg, isError: !ok);
            });
        }

        private void OnUnlockAllFoilToggled(bool val)
        {
            if (_foilSyncBusy) return;
            PostFoilSkinsStateAsync(val, _foilState.AutoEquipAllFoilSkins, changedUnlock: true);
        }

        private void OnAutoEquipFoilToggled(bool val)
        {
            if (_foilSyncBusy) return;
            PostFoilSkinsStateAsync(_foilState.UnlockAllFoilCardSkins, val, changedUnlock: false);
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

        private void PostFoilSkinsStateAsync(bool unlockAll, bool autoEquip, bool changedUnlock)
        {
            _foilSyncBusy = true;
            if (_lblFoilStatus != null) _lblFoilStatus.text = "正在保存闪卡设置...";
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
                        string toast = changedUnlock
                            ? (next.UnlockAllFoilCardSkins
                                ? (next.AutoEquipAllFoilSkins ? "已解锁并自动装备全部闪卡（重新进局生效）" : "已开启解锁全部闪卡")
                                : (next.AutoEquipAllFoilSkins ? "已关闭解锁全部闪卡，仅自动装备已拥有闪卡" : "已关闭解锁全部闪卡"))
                            : (next.AutoEquipAllFoilSkins
                                ? (next.UnlockAllFoilCardSkins ? "已解锁并自动装备全部闪卡（重新进局生效）" : "已开启自动装备已拥有闪卡（重新进局生效）")
                                : (next.UnlockAllFoilCardSkins ? "已关闭自动装备闪卡（保留全部闪卡解锁）" : "已关闭自动装备闪卡"));
                        CustomGameplayUI.Instance?.ShowToastBanner(toast);
                    }
                    else
                    {
                        ApplyFoilUiFromState();
                        if (_lblFoilStatus != null) _lblFoilStatus.text = "保存闪卡设置失败：" + (resp.Error ?? "请确认已连接服务器");
                    }
                });
            });
        }

        private void PostLocalRankDisplayAsync(bool displayEnabled)
        {
            _rankSyncBusy = true;
            if (_lblLocalRankStatus != null) _lblLocalRankStatus.text = "正在保存段位显示设置...";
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
                        RefreshVanillaClientRankCacheOnMain();
                        CustomGameplayUI.Instance?.ShowToastBanner(
                            next.DisplayEnabled ? "已开启本地段位显示" : "已隐藏本地段位显示");
                    }
                    else
                    {
                        ApplyRankUiFromState();
                        if (_lblLocalRankStatus != null) _lblLocalRankStatus.text = "保存段位设置失败：" + (resp.Error ?? "请确认已连接服务器");
                    }
                });
            });
        }

        private void ApplyFoilUiFromState()
        {
            _togUnlockAllFoil?.SetValueWithoutNotify(_foilState.UnlockAllFoilCardSkins);
            _togAutoEquipFoil?.SetValueWithoutNotify(_foilState.AutoEquipAllFoilSkins);
            if (_lblFoilStatus != null) _lblFoilStatus.text = FormatFoilSkinsSubtitle(_foilState);
        }

        private void ApplyRankUiFromState()
        {
            _togLocalRankDisplay?.SetValueWithoutNotify(_rankState.DisplayEnabled);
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
            if (_advancedPerfBody != null && _advancedPerfBody.activeSelf && _advancedPerfBody.transform is RectTransform advRt)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(advRt);
            }
            if (transform is RectTransform rt)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
                if (rt.parent is RectTransform prt)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
                }
            }
        }

        /// <summary>
        /// B144：切换本地段位展示开关后，在 Unity 主线程安全反射触发原版 <c>Data.DataProvider.GetPlayerRank()</c>
        /// 与 <c>GetPlayerProfileCareer()</c> 重拉 <c>/api/PlayerRanks/me</c> 同步刷新 <c>ClientCache.Rank</c> / <c>ClientCache.Career</c>，
        /// 完成后即时重绘活跃的 <c>MainMenuBaseView.UpdateHeroBanner()</c>（零轮询、零 Rule D 违规）。
        /// </summary>
        private static void RefreshVanillaClientRankCacheOnMain()
        {
            _ = RefreshVanillaClientRankCacheAsync();
        }

        private static async Task RefreshVanillaClientRankCacheAsync()
        {
            try
            {
                const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                Type dataType = GameInspector.FindTypeSafe("TheBazaar.Data", "Data");
                object dataProvider = dataType?.GetProperty("DataProvider", anyStatic)?.GetValue(null);
                if (dataProvider == null)
                    return;

                Type dpType = dataProvider.GetType();
                Task rankTask = null;
                var getRankMethod = dpType.GetMethod("GetPlayerRank", anyInst);
                if (getRankMethod != null)
                {
                    var ps = getRankMethod.GetParameters();
                    object[] args = ps.Length == 1 ? new object[] { null } : Array.Empty<object>();
                    rankTask = getRankMethod.Invoke(dataProvider, args) as Task;
                }

                Task careerTask = null;
                var getCareerMethod = dpType.GetMethod("GetPlayerProfileCareer", anyInst, null, Type.EmptyTypes, null);
                if (getCareerMethod != null)
                {
                    careerTask = getCareerMethod.Invoke(dataProvider, null) as Task;
                }

                if (rankTask != null)
                {
                    try { await rankTask; } catch { }
                }
                if (careerTask != null)
                {
                    try { await careerTask; } catch { }
                }

                // 兼容触发 ClientCache.Rank.FlushIfDirty()（若存在）并在主线程即时刷新主菜单段位横幅
                MainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        Type cacheType = GameInspector.FindTypeSafe("TheBazaar.ClientCache", "ClientCache");
                        // S20 旧版 ClientCache.Rank（S21 PTR 中已移除并迁入 AccountSummary/SDK）
                        object rankObs = FindOptionalLegacyField(cacheType, "Rank")?.GetValue(null);
                        rankObs?.GetType().GetMethod("FlushIfDirty", anyInst, null, Type.EmptyTypes, null)?.Invoke(rankObs, null);

                        Type mmType = GameInspector.FindTypeSafe("TheBazaar.UI.MainMenu.MainMenuBaseView", "MainMenuBaseView");
                        if (mmType != null)
                        {
                            var updateBanner = mmType.GetMethod("UpdateHeroBanner", anyInst, null, Type.EmptyTypes, null);
                            if (updateBanner != null)
                            {
                                var views = UnityEngine.Object.FindObjectsByType(mmType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                                if (views != null)
                                {
                                    for (int i = 0; i < views.Length; i++)
                                    {
                                        if (views[i] != null)
                                        {
                                            try { updateBanner.Invoke(views[i], null); } catch { }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                });
            }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("NativeOptionsDadaozhaSection.RefreshVanillaClientRankCache", ex);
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
    }
}
