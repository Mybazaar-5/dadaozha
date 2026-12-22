using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using BazaarLauncher.Core;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace BazaarLauncher;

/// <summary>
/// 原生 Unity uGUI 构建与视觉资产管理（大巴扎官方暖棕皮革 + 羊皮纸金边风）：
/// - 复用游戏内置中文字体 TMP_FontAsset（含 NotoSans / NotoSerif 回退链）与原生 UI 材质；
/// - 联动 BazaarNativeSkin 统一暖棕皮革底板、官方金属金框、按钮板与渐隐分割线（贴图异步到达后自动重绘，0 白块、0 NRE）；
/// - 仅在初始化时一次性烘焙并缓存 9-slice 圆角/贴边耳标/圆点/勾选 Sprite，隐藏面板时 0 GC、0 布局重算；
/// - 所有控件均采用事件驱动（Button.onClick / Toggle.onValueChanged / Slider.onValueChanged / TMP_InputField.onEndEdit）。
/// </summary>
internal sealed class NativeUguiFactory
{
    // ── 大巴扎官方暖棕羊皮纸金边调色板（全面对齐 BazaarNativeSkin） ─────────
    internal static readonly Color ColBackdrop = BazaarNativeSkin.ColScrimLight;
    internal static readonly Color ColPanelBg = BazaarNativeSkin.ColPanelDark;
    internal static readonly Color ColHeaderBg = new(36f / 255f, 25f / 255f, 16f / 255f, 0.99f);
    internal static readonly Color ColCardBg = BazaarNativeSkin.ColPanelSurface;
    internal static readonly Color ColSubCardBg = new(40f / 255f, 30f / 255f, 21f / 255f, 0.98f);
    internal static readonly Color ColAmberBg = new(54f / 255f, 37f / 255f, 18f / 255f, 0.96f);
    internal static readonly Color ColInputBg = BazaarNativeSkin.ColInputWell;

    internal static readonly Color ColGold = BazaarNativeSkin.ColAccentGold;
    internal static readonly Color ColGoldDim = new(166f / 255f, 124f / 255f, 56f / 255f, 0.92f);
    internal static readonly Color ColGoldBtn = BazaarNativeSkin.ColPrimaryGold;
    internal static readonly Color ColGoldBtnHover = BazaarNativeSkin.ColPrimaryGoldHover;
    internal static readonly Color ColCream = BazaarNativeSkin.ColInk;
    internal static readonly Color ColMuted = BazaarNativeSkin.ColInkMuted;

    internal static readonly Color ColBtnNormal = BazaarNativeSkin.ColButtonNormal;
    internal static readonly Color ColBtnHover = BazaarNativeSkin.ColButtonHover;
    internal static readonly Color ColBtnDisabled = new(26f / 255f, 21f / 255f, 17f / 255f, 0.85f);

    // 规则启用双态配色：默认暖褐古铜 vs 自定义翠绿鎏金
    internal static readonly Color ColDefaultPillBg = new(34f / 255f, 27f / 255f, 21f / 255f, 0.95f);
    internal static readonly Color ColDefaultPillBorder = new(132f / 255f, 102f / 255f, 58f / 255f, 0.88f);
    internal static readonly Color ColDefaultPillText = new(226f / 255f, 210f / 255f, 178f / 255f, 1f);

    internal static readonly Color ColCustomPillBg = BazaarNativeSkin.ColEnabledBg;
    internal static readonly Color ColCustomPillBorder = BazaarNativeSkin.ColAccentGold;
    internal static readonly Color ColCustomPillText = BazaarNativeSkin.ColInkBright;
    internal static readonly Color ColEmeraldText = BazaarNativeSkin.ColEnabledText;
    internal static readonly Color ColDangerBg = BazaarNativeSkin.ColDangerBg;
    internal static readonly Color ColDangerBorder = new(196f / 255f, 76f / 255f, 64f / 255f, 1f);
    internal static readonly Color ColErrorText = BazaarNativeSkin.ColDangerText;

    private TMP_FontAsset _font;
    private bool _hasVerifiedChineseFont;
    private bool _hasNativeChineseFont;
    private UnityEngine.Font _osSystemFont;
    private TMP_FontAsset _osFallbackFont;
    private Material _uiMaterial;
    private Texture2D _texRounded;
    private Texture2D _texBorder;
    private Texture2D _texLeftEdgeTab;
    private Texture2D _texLeftEdgeTabBorder;
    private Texture2D _texRightEdgeTab;
    private Texture2D _texRightEdgeTabBorder;
    private Texture2D _texCircle;
    private Texture2D _texCheck;

    internal Sprite RoundedSprite { get; private set; }
    internal Sprite BorderSprite { get; private set; }
    internal Sprite LeftEdgeTabSprite { get; private set; }
    internal Sprite LeftEdgeTabBorderSprite { get; private set; }
    internal Sprite RightEdgeTabSprite { get; private set; }
    internal Sprite RightEdgeTabBorderSprite { get; private set; }
    internal Sprite CircleSprite { get; private set; }
    internal Sprite CheckSprite { get; private set; }

    private readonly List<TMP_Text> _trackedTexts = new(256);

    // 异步原生贴图就绪后自动重绘注册表（隐藏/销毁自动剔除，零泄漏）
    private bool _skinEventSubscribed;
    private readonly List<TrackedOutlineEntry> _trackedOutlines = new(64);
    private readonly List<TrackedButtonEntry> _trackedButtons = new(96);
    private readonly List<TrackedDividerEntry> _trackedDividers = new(32);
    private readonly List<TrackedIconButtonEntry> _trackedIconButtons = new(32);

    // 跟踪每个 Button 最近一次由 ApplyButtonColors 指定的逻辑色，避免贴图异步到达重绘时覆盖动态选中态
    private sealed class LogicalButtonColors
    {
        public Color NormalBg;
        public Color HoverBg;
    }

    private static readonly ConditionalWeakTable<Button, LogicalButtonColors> LogicalButtonColorMap = new();

    private struct TrackedOutlineEntry
    {
        public Image Image;
        public Color BorderColor;
    }

    private struct TrackedButtonEntry
    {
        public Button Button;
        public Color NormalBg;
        public Color HoverBg;
    }

    private struct TrackedDividerEntry
    {
        public Image Image;
        public float Alpha;
    }

    private struct TrackedIconButtonEntry
    {
        public Image Plate;
        public Image Icon;
        public TextMeshProUGUI FallbackLabel;
        public Func<Sprite> IconProvider;
        public Color IconTint;
        public bool IsPrimaryGold;
        public bool IsSelected;
    }

    // 反射缓存：避免每次轮询原生 NotoFontFallbackRuntime 时重复遍历程序集与成员
    private static bool _notoReflectionInitialized;
    private static System.Reflection.FieldInfo[] _notoFields;
    private static System.Reflection.PropertyInfo[] _notoProps;

    internal TMP_FontAsset Font => _font;
    internal bool HasVerifiedChineseFont => _hasVerifiedChineseFont;
    internal bool HasNativeChineseFont => _hasNativeChineseFont;

    internal void EnsureInitialized()
    {
        BazaarNativeSkin.EnsureInitialized();
        BazaarNativeSkin.EnsureRequested();
        if (!_skinEventSubscribed)
        {
            BazaarNativeSkin.OnSkinUpdated += OnNativeSkinUpdated;
            _skinEventSubscribed = true;
        }
        if (RoundedSprite == null)
        {
            BuildSprites();
        }
        RefreshNativeAssetsIfNeeded();
    }

    internal bool RefreshNativeAssetsIfNeeded(bool forceRescan = false)
    {
        // 已锁定经过验证的原生中文字库与材质时直接返回，零额外扫描
        if (_hasVerifiedChineseFont && _hasNativeChineseFont && _font != null && _uiMaterial != null)
        {
            return false;
        }

        TMP_FontAsset nextFont = _font;
        bool nextVerified = _hasVerifiedChineseFont && _font != null;
        bool nextNative = _hasNativeChineseFont && _font != null;

        if (!_hasVerifiedChineseFont || !_hasNativeChineseFont || forceRescan || _font == null)
        {
            // 若当前已有私有 OS 回退字体，仅轻量探测原生 Noto 是否异步加载完成，避免重复探测磁盘字体
            if (_hasVerifiedChineseFont && !_hasNativeChineseFont && _font != null && !forceRescan)
            {
                TMP_FontAsset nativeReady = TryResolveNativeChineseFontOnly();
                if (nativeReady != null)
                {
                    nextFont = nativeReady;
                    nextVerified = true;
                    nextNative = true;
                }
            }
            else
            {
                nextFont = ResolveChineseFont(out nextVerified, out nextNative);
            }
        }

        Material nextMat = (_uiMaterial != null && !forceRescan) ? _uiMaterial : ResolveNativeUiMaterial();
        bool changed = false;

        if (nextFont != null && (nextFont != _font || (nextVerified && !_hasVerifiedChineseFont)))
        {
            _font = nextFont;
            changed = true;
        }
        if (nextFont != null)
        {
            _hasVerifiedChineseFont = nextVerified;
            _hasNativeChineseFont = nextNative;
        }
        else
        {
            _hasVerifiedChineseFont = false;
            _hasNativeChineseFont = false;
        }

        if (nextMat != null && nextMat != _uiMaterial)
        {
            _uiMaterial = nextMat;
        }

        if (changed && _font != null)
        {
            for (int i = _trackedTexts.Count - 1; i >= 0; i--)
            {
                var t = _trackedTexts[i];
                if (t == null)
                {
                    _trackedTexts.RemoveAt(i);
                    continue;
                }
                t.font = _font;
                t.SetAllDirty();
            }

            // 原生 Noto 就绪并完成替换后，先将全场景所有仍引用临时私有 OS 字体的外部 TMP_Text（如主菜单模式栏/竞技场按钮/军师面板）
            // 一并迁移至新字体，再回收旧图集显存，根治进入主大厅 2 秒后外部按钮文字因旧字库被销毁而凭空消失（#6305）。
            if (_hasNativeChineseFont && _osFallbackFont != null && _font != _osFallbackFont)
            {
                var oldFallback = _osFallbackFont;
                _osFallbackFont = null;
                try
                {
                    var allTexts = Resources.FindObjectsOfTypeAll<TMP_Text>();
                    if (allTexts != null)
                    {
                        for (int i = 0; i < allTexts.Length; i++)
                        {
                            var ext = allTexts[i];
                            if (ext != null && ext.font == oldFallback)
                            {
                                ext.font = _font;
                                ext.SetAllDirty();
                            }
                        }
                    }
                }
                catch { }
                DestroyDynamicFontSafe(oldFallback);
            }
        }
        return changed;
    }

    internal void Dispose()
    {
        // P1-2 修复：严禁触碰或篡改原版 TMP_Settings.defaultFontAsset / fallbackFontAssets，仅彻底回收自身创建的资源与动态图集显存
        var osMat = _osFallbackFont != null ? _osFallbackFont.material : null;
        if (_osFallbackFont != null)
        {
            try
            {
                var atlases = _osFallbackFont.atlasTextures;
                if (atlases != null)
                {
                    for (int i = 0; i < atlases.Length; i++)
                    {
                        DestroyObj(atlases[i]);
                    }
                }
            }
            catch { }
        }

        DestroyObj(RoundedSprite);
        DestroyObj(BorderSprite);
        DestroyObj(LeftEdgeTabSprite);
        DestroyObj(LeftEdgeTabBorderSprite);
        DestroyObj(RightEdgeTabSprite);
        DestroyObj(RightEdgeTabBorderSprite);
        DestroyObj(CircleSprite);
        DestroyObj(CheckSprite);
        DestroyObj(_texRounded);
        DestroyObj(_texBorder);
        DestroyObj(_texLeftEdgeTab);
        DestroyObj(_texLeftEdgeTabBorder);
        DestroyObj(_texRightEdgeTab);
        DestroyObj(_texRightEdgeTabBorder);
        DestroyObj(_texCircle);
        DestroyObj(_texCheck);
        DestroyObj(_osFallbackFont);
        DestroyObj(osMat);
        DestroyObj(_osSystemFont);
        RoundedSprite = null;
        BorderSprite = null;
        LeftEdgeTabSprite = null;
        LeftEdgeTabBorderSprite = null;
        RightEdgeTabSprite = null;
        RightEdgeTabBorderSprite = null;
        CircleSprite = null;
        CheckSprite = null;
        _texRounded = null;
        _texBorder = null;
        _texLeftEdgeTab = null;
        _texLeftEdgeTabBorder = null;
        _texRightEdgeTab = null;
        _texRightEdgeTabBorder = null;
        _texCircle = null;
        _texCheck = null;
        _osFallbackFont = null;
        _osSystemFont = null;
        _font = null;
        _hasVerifiedChineseFont = false;
        _hasNativeChineseFont = false;
        _trackedTexts.Clear();
        if (_skinEventSubscribed)
        {
            BazaarNativeSkin.OnSkinUpdated -= OnNativeSkinUpdated;
            _skinEventSubscribed = false;
        }
        _trackedOutlines.Clear();
        _trackedButtons.Clear();
        _trackedDividers.Clear();
        _trackedIconButtons.Clear();
    }

    private void OnNativeSkinUpdated()
    {
        for (int i = _trackedOutlines.Count - 1; i >= 0; i--)
        {
            var e = _trackedOutlines[i];
            if (e.Image == null)
            {
                _trackedOutlines.RemoveAt(i);
                continue;
            }
            ApplyNativeOutlineVisual(e.Image, e.BorderColor);
        }

        for (int i = _trackedButtons.Count - 1; i >= 0; i--)
        {
            var e = _trackedButtons[i];
            if (e.Button == null)
            {
                _trackedButtons.RemoveAt(i);
                continue;
            }
            if (LogicalButtonColorMap.TryGetValue(e.Button, out var live))
            {
                ApplyButtonColors(e.Button, live.NormalBg, live.HoverBg);
            }
            else
            {
                ApplyButtonColors(e.Button, e.NormalBg, e.HoverBg);
            }
        }

        for (int i = _trackedDividers.Count - 1; i >= 0; i--)
        {
            var e = _trackedDividers[i];
            if (e.Image == null)
            {
                _trackedDividers.RemoveAt(i);
                continue;
            }
            BazaarNativeSkin.ApplyDivider(e.Image, e.Alpha);
        }

        for (int i = _trackedIconButtons.Count - 1; i >= 0; i--)
        {
            var e = _trackedIconButtons[i];
            if (e.Plate == null)
            {
                _trackedIconButtons.RemoveAt(i);
                continue;
            }
            BazaarNativeSkin.ApplyButtonPlate(e.Plate, e.IsPrimaryGold, e.IsSelected, ppu: 2.6f);
            RefreshIconButtonGlyph(e.Icon, e.FallbackLabel, e.IconProvider?.Invoke(), e.IconTint);
        }
    }

    private static void DestroyObj(UnityEngine.Object obj)
    {
        if (obj != null) UnityEngine.Object.Destroy(obj);
    }

    // ── 字体与原生 UI 材质采集 ──────────────────────────────────────────────

    private static readonly string[] ChineseFontNameHints =
    {
        "SC", "CN", "Hans", "Chinese", "CJK", "Noto", "SourceHan",
    };

    private TMP_FontAsset ResolveChineseFont(out bool isVerifiedChinese, out bool isNativeChinese)
    {
        isVerifiedChinese = false;
        isNativeChinese = false;

        try
        {
            // P1-2 修复：彻底废除全场景 FindObjectsByType / FindObjectsOfTypeAll 扫描，
            // 直接零开销读取原版 NotoFontFallbackRuntime 已加载的中文字库，且校验确含中文字形后再复用（英文模式/异步回退表未就绪时回退私有 OS 字体）。
            TMP_FontAsset notoFont = TryGetNativeNotoFontAsset();
            if (notoFont != null && FontSupportsChineseReadOnly(notoFont))
            {
                isVerifiedChinese = true;
                isNativeChinese = true;
                return notoFont;
            }

            // 2. 检查原版 TMP 默认字体本身（仅只读探测，tryAddCharacter=false 不触发额外 SDF 烘焙）
            var defFont = TMP_Settings.defaultFontAsset;
            if (defFont != null && FontSupportsChineseReadOnly(defFont))
            {
                isVerifiedChinese = true;
                isNativeChinese = true;
                return defFont;
            }

            // 3. 若原版 Noto 字库尚未加载完成，使用完全隔离的自建私有 OS 动态中文字体（绝不挂入原版全局回退表）
            var osPrivateFont = GetOrCreateOsChineseFontAsset();
            if (osPrivateFont != null)
            {
                isVerifiedChinese = true;
                isNativeChinese = false;
                return osPrivateFont;
            }

            if (defFont != null)
            {
                return defFont;
            }
        }
        catch { }
        return null;
    }

    private static TMP_FontAsset TryResolveNativeChineseFontOnly()
    {
        try
        {
            TMP_FontAsset notoFont = TryGetNativeNotoFontAsset();
            if (notoFont != null && FontSupportsChineseReadOnly(notoFont))
            {
                return notoFont;
            }
            var defFont = TMP_Settings.defaultFontAsset;
            if (defFont != null && FontSupportsChineseReadOnly(defFont))
            {
                return defFont;
            }
        }
        catch { }
        return null;
    }

    private static TMP_FontAsset TryGetNativeNotoFontAsset()
    {
        try
        {
            if (!_notoReflectionInitialized)
            {
                _notoReflectionInitialized = true;
                var notoType = HarmonyLib.AccessTools.TypeByName("TheBazaar.Localization.NotoFontFallbackRuntime");
                if (notoType != null)
                {
                    const System.Reflection.BindingFlags flags =
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

                    var fList = new List<System.Reflection.FieldInfo>(4);
                    foreach (var fieldName in new[] { "_loadedSansPrimary", "_loadedSerifPrimary", "_sansPrimary", "_serifPrimary" })
                    {
                        var f = notoType.GetField(fieldName, flags);
                        if (f != null) fList.Add(f);
                    }
                    _notoFields = fList.ToArray();

                    var pList = new List<System.Reflection.PropertyInfo>(2);
                    foreach (var propName in new[] { "LoadedSansPrimary", "LoadedSerifPrimary" })
                    {
                        var p = notoType.GetProperty(propName, flags);
                        if (p != null) pList.Add(p);
                    }
                    _notoProps = pList.ToArray();
                }
            }

            if (_notoFields != null)
            {
                for (int i = 0; i < _notoFields.Length; i++)
                {
                    if (_notoFields[i].GetValue(null) is TMP_FontAsset fa && fa != null)
                    {
                        return fa;
                    }
                }
            }

            if (_notoProps != null)
            {
                for (int i = 0; i < _notoProps.Length; i++)
                {
                    if (_notoProps[i].GetValue(null) is TMP_FontAsset fa && fa != null)
                    {
                        return fa;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static bool FontSupportsChineseReadOnly(TMP_FontAsset font)
    {
        if (font == null) return false;
        try
        {
            return font.HasCharacter('规', searchFallbacks: true, tryAddCharacter: false)
                && font.HasCharacter('则', searchFallbacks: true, tryAddCharacter: false)
                && font.HasCharacter('戏', searchFallbacks: true, tryAddCharacter: false);
        }
        catch
        {
            return false;
        }
    }

    private TMP_FontAsset GetOrCreateOsChineseFontAsset()
    {
        if (_osFallbackFont != null)
        {
            return _osFallbackFont;
        }

        // 仅作为本插件私有 UI 独立字体，绝不写入 TMP_Settings.defaultFontAsset 或 TMP_Settings.fallbackFontAssets
        var candidates = CollectCandidateChineseFontPaths();
        foreach (string fontPath in candidates)
        {
            TMP_FontAsset tmpFont = null;
            try
            {
                // 使用 512x512 初始动态图集（启用 multi-atlas 按需扩展），大幅降低启动期 SDFAA 烘焙与显存占用，待原版 Noto 加载完毕后即自动切换并回收
                tmpFont = TMP_FontAsset.CreateFontAsset(
                    fontPath,
                    0,
                    32,
                    4,
                    GlyphRenderMode.SDFAA,
                    512,
                    512);

                if (tmpFont == null) continue;

                tmpFont.name = "BazaarPrivateChineseUiFont";
                tmpFont.hideFlags = HideFlags.HideAndDontSave;
                tmpFont.atlasPopulationMode = AtlasPopulationMode.Dynamic;
                tmpFont.isMultiAtlasTexturesEnabled = true;

                if (tmpFont.material == null || tmpFont.material.shader == null)
                {
                    Shader fallbackShader = TMP_Settings.defaultFontAsset?.material?.shader
                        ?? Shader.Find("TextMeshPro/Mobile/Distance Field")
                        ?? Shader.Find("TextMeshPro/Distance Field");
                    if (fallbackShader != null)
                    {
                        var mat = new Material(fallbackShader)
                        {
                            name = "BazaarPrivateChineseUiMat",
                            hideFlags = HideFlags.HideAndDontSave,
                        };
                        if (tmpFont.atlasTexture != null)
                        {
                            mat.SetTexture(ShaderUtilities.ID_MainTex, tmpFont.atlasTexture);
                        }
                        tmpFont.material = mat;
                    }
                }
                else
                {
                    tmpFont.material.hideFlags = HideFlags.HideAndDontSave;
                    if (tmpFont.atlasTexture != null && tmpFont.material.GetTexture(ShaderUtilities.ID_MainTex) == null)
                    {
                        tmpFont.material.SetTexture(ShaderUtilities.ID_MainTex, tmpFont.atlasTexture);
                    }
                }

                bool probeOk = tmpFont.HasCharacter('槽', searchFallbacks: false, tryAddCharacter: true)
                    && tmpFont.HasCharacter('键', searchFallbacks: false, tryAddCharacter: true);
                if (!probeOk)
                {
                    DestroyDynamicFontSafe(tmpFont);
                    continue;
                }

                _osFallbackFont = tmpFont;
                BazaarLauncherPlugin.Log?.LogInfo($"NativeUguiFactory: 已创建私有隔离中文字库 '{Path.GetFileName(fontPath)}'（未改动原版 TMP 回退表）");
                return _osFallbackFont;
            }
            catch (Exception ex)
            {
                DestroyDynamicFontSafe(tmpFont);
                BazaarLauncherPlugin.Log?.LogWarning($"NativeUguiFactory: 加载私有字体 '{fontPath}' 失败: {ex.Message}");
            }
        }

        return null;
    }

    private static void DestroyDynamicFontSafe(TMP_FontAsset font)
    {
        if (font == null) return;
        try
        {
            if (font.atlasTextures != null)
            {
                foreach (var tex in font.atlasTextures) DestroyObj(tex);
            }
            DestroyObj(font.material);
            DestroyObj(font);
        }
        catch { }
    }

    private static List<string> CollectCandidateChineseFontPaths()
    {
        var result = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path) && seen.Add(path))
                {
                    result.Add(path);
                }
            }
            catch { }
        }

        string fontsDir = "";
        try { fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts); }
        catch { }
        if (string.IsNullOrEmpty(fontsDir))
        {
            fontsDir = @"C:\Windows\Fonts";
        }

        foreach (string fileName in new[] { "msyh.ttc", "msyhbd.ttc", "msyh.ttf", "simhei.ttf", "Deng.ttf", "simsun.ttc", "msjh.ttc" })
        {
            TryAdd(Path.Combine(fontsDir, fileName));
        }

        try
        {
            var osPaths = UnityEngine.Font.GetPathsToOSFonts();
            if (osPaths != null)
            {
                foreach (string p in osPaths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    string fn = Path.GetFileName(p);
                    if (fn.IndexOf("msyh", StringComparison.OrdinalIgnoreCase) >= 0
                        || fn.IndexOf("simhei", StringComparison.OrdinalIgnoreCase) >= 0
                        || fn.IndexOf("deng", StringComparison.OrdinalIgnoreCase) >= 0
                        || fn.IndexOf("yahei", StringComparison.OrdinalIgnoreCase) >= 0
                        || fn.IndexOf("noto", StringComparison.OrdinalIgnoreCase) >= 0
                        || fn.IndexOf("pingfang", StringComparison.OrdinalIgnoreCase) >= 0
                        || fn.IndexOf("simsun", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        TryAdd(p);
                    }
                }
            }
        }
        catch { }

        return result;
    }

    private static Material ResolveNativeUiMaterial()
    {
        try
        {
            return Graphic.defaultGraphicMaterial;
        }
        catch
        {
            return null;
        }
    }

    // ── 一次性 9-slice 圆角贴图生成 ────────────────────────────────────────

    private void BuildSprites()
    {
        const int size = 32;
        const int radius = 8;

        _texRounded = CreateRoundedRectTexture(size, radius, borderWidth: 0, fill: true);
        RoundedSprite = Sprite.Create(_texRounded, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
            100f, 0, SpriteMeshType.FullRect, new Vector4(radius + 2, radius + 2, radius + 2, radius + 2));
        RoundedSprite.name = "NativeUgui_Rounded";
        RoundedSprite.hideFlags = HideFlags.HideAndDontSave;

        _texBorder = CreateRoundedRectTexture(size, radius, borderWidth: 2, fill: false);
        BorderSprite = Sprite.Create(_texBorder, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
            100f, 0, SpriteMeshType.FullRect, new Vector4(radius + 2, radius + 2, radius + 2, radius + 2));
        BorderSprite.name = "NativeUgui_Border";
        BorderSprite.hideFlags = HideFlags.HideAndDontSave;

        // 贴边收纳极窄半露耳标专用 9-slice 精灵：贴屏侧平直（无外侧废边线），内侧圆角（r=8）
        _texLeftEdgeTab = CreateEdgeTabTexture(size, radius, borderWidth: 0, fill: true, flatLeft: true);
        LeftEdgeTabSprite = Sprite.Create(_texLeftEdgeTab, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
            100f, 0, SpriteMeshType.FullRect, new Vector4(2, radius + 2, radius + 2, radius + 2));
        LeftEdgeTabSprite.name = "NativeUgui_LeftEdgeTab";
        LeftEdgeTabSprite.hideFlags = HideFlags.HideAndDontSave;

        _texLeftEdgeTabBorder = CreateEdgeTabTexture(size, radius, borderWidth: 2, fill: false, flatLeft: true);
        LeftEdgeTabBorderSprite = Sprite.Create(_texLeftEdgeTabBorder, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
            100f, 0, SpriteMeshType.FullRect, new Vector4(2, radius + 2, radius + 2, radius + 2));
        LeftEdgeTabBorderSprite.name = "NativeUgui_LeftEdgeTabBorder";
        LeftEdgeTabBorderSprite.hideFlags = HideFlags.HideAndDontSave;

        _texRightEdgeTab = CreateEdgeTabTexture(size, radius, borderWidth: 0, fill: true, flatLeft: false);
        RightEdgeTabSprite = Sprite.Create(_texRightEdgeTab, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
            100f, 0, SpriteMeshType.FullRect, new Vector4(radius + 2, radius + 2, 2, radius + 2));
        RightEdgeTabSprite.name = "NativeUgui_RightEdgeTab";
        RightEdgeTabSprite.hideFlags = HideFlags.HideAndDontSave;

        _texRightEdgeTabBorder = CreateEdgeTabTexture(size, radius, borderWidth: 2, fill: false, flatLeft: false);
        RightEdgeTabBorderSprite = Sprite.Create(_texRightEdgeTabBorder, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
            100f, 0, SpriteMeshType.FullRect, new Vector4(radius + 2, radius + 2, 2, radius + 2));
        RightEdgeTabBorderSprite.name = "NativeUgui_RightEdgeTabBorder";
        RightEdgeTabBorderSprite.hideFlags = HideFlags.HideAndDontSave;

        _texCircle = CreateCircleTexture(24);
        CircleSprite = Sprite.Create(_texCircle, new Rect(0, 0, 24, 24), new Vector2(0.5f, 0.5f), 100f);
        CircleSprite.name = "NativeUgui_Circle";
        CircleSprite.hideFlags = HideFlags.HideAndDontSave;

        _texCheck = CreateCheckmarkTexture(24);
        CheckSprite = Sprite.Create(_texCheck, new Rect(0, 0, 24, 24), new Vector2(0.5f, 0.5f), 100f);
        CheckSprite.name = "NativeUgui_Check";
        CheckSprite.hideFlags = HideFlags.HideAndDontSave;
    }

    private static Texture2D CreateRoundedRectTexture(int size, int radius, int borderWidth, bool fill)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };
        float half = size * 0.5f;
        float r = radius;
        float innerHalf = half - r;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = Mathf.Abs((x + 0.5f) - half);
                float py = Mathf.Abs((y + 0.5f) - half);
                float qx = Mathf.Max(px - innerHalf, 0f);
                float qy = Mathf.Max(py - innerHalf, 0f);
                float dist = Mathf.Sqrt(qx * qx + qy * qy) + Mathf.Min(Mathf.Max(px - innerHalf, py - innerHalf), 0f) - r;

                float alpha;
                if (fill)
                {
                    alpha = Mathf.Clamp01(0.5f - dist);
                }
                else
                {
                    float outerA = Mathf.Clamp01(0.5f - dist);
                    float innerA = Mathf.Clamp01(0.5f - (dist + borderWidth));
                    alpha = Mathf.Clamp01(outerA - innerA);
                }
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    /// <summary>
    /// 生成单侧平直、另一侧圆角的贴边耳标纹理（flatLeft=true 表示贴左屏边缘，仅右侧两角圆角且描边开放左侧）。
    /// </summary>
    private static Texture2D CreateEdgeTabTexture(int size, int radius, int borderWidth, bool fill, bool flatLeft)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };
        float r = radius;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = x + 0.5f;
                float py = y + 0.5f;

                float dLeft = -px;
                float dRight = px - size;
                float dBottom = -py;
                float dTop = py - size;

                bool inRoundedX = flatLeft ? (px > size - r) : (px < r);
                bool inRoundedY = (py < r) || (py > size - r);

                float dist;
                float distOpen;
                if (inRoundedX && inRoundedY)
                {
                    float cx = flatLeft ? (size - r) : r;
                    float cy = (py < r) ? r : (size - r);
                    float dx = px - cx;
                    float dy = py - cy;
                    dist = Mathf.Sqrt(dx * dx + dy * dy) - r;
                    distOpen = dist;
                }
                else
                {
                    dist = Mathf.Max(Mathf.Max(dLeft, dRight), Mathf.Max(dBottom, dTop));
                    float openLeft = flatLeft ? -100f : dLeft;
                    float openRight = flatLeft ? dRight : -100f;
                    distOpen = Mathf.Max(Mathf.Max(openLeft, openRight), Mathf.Max(dBottom, dTop));
                }

                float alpha;
                if (fill)
                {
                    alpha = Mathf.Clamp01(0.5f - dist);
                }
                else
                {
                    float outerA = Mathf.Clamp01(0.5f - dist);
                    float innerA = Mathf.Clamp01(0.5f - (distOpen + borderWidth));
                    alpha = Mathf.Clamp01(outerA - innerA);
                }
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D CreateCircleTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };
        float c = size * 0.5f;
        float r = c - 1.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x + 0.5f) - c;
                float dy = (y + 0.5f) - c;
                float dist = Mathf.Sqrt(dx * dx + dy * dy) - r;
                float a = Mathf.Clamp01(0.5f - dist);
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        }
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D CreateCheckmarkTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)(size - 1);
                float v = y / (float)(size - 1);
                // 两段勾选折线距离：(0.20, 0.52) -> (0.42, 0.28) -> (0.82, 0.74)
                float d1 = DistanceToSegment(u, v, 0.20f, 0.50f, 0.42f, 0.27f);
                float d2 = DistanceToSegment(u, v, 0.42f, 0.27f, 0.82f, 0.74f);
                float d = Mathf.Min(d1, d2);
                float a = Mathf.Clamp01(1f - Mathf.Max(0f, (d - 0.075f) * 28f));
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        }
        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static float DistanceToSegment(float px, float py, float ax, float ay, float bx, float by)
    {
        float vx = bx - ax;
        float vy = by - ay;
        float wx = px - ax;
        float wy = py - ay;
        float lenSq = vx * vx + vy * vy;
        float t = lenSq > 1e-6f ? Mathf.Clamp01((wx * vx + wy * vy) / lenSq) : 0f;
        float dx = px - (ax + t * vx);
        float dy = py - (ay + t * vy);
        return Mathf.Sqrt(dx * dx + dy * dy);
    }

    // ── Canvas 与容器原语 ─────────────────────────────────────────────────

    internal Canvas CreateOverlayCanvas(string name, Transform parent, int sortingOrder)
    {
        EnsureInitialized();
        var go = new GameObject(name);
        go.transform.SetParent(parent, worldPositionStays: false);

        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = sortingOrder;
        canvas.pixelPerfect = false;

        var scaler = go.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        var raycaster = go.AddComponent<GraphicRaycaster>();
        raycaster.ignoreReversedGraphics = true;
        raycaster.blockingObjects = GraphicRaycaster.BlockingObjects.None;
        return canvas;
    }

    internal GameObject CreateBox(string name, Transform parent, Color bgColor, bool rounded = true, bool raycastTarget = true)
    {
        BazaarNativeSkin.EnsureInitialized();
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var img = go.AddComponent<Image>();
        img.color = bgColor;
        img.raycastTarget = raycastTarget;
        if (_uiMaterial != null) img.material = _uiMaterial;
        if (rounded)
        {
            Sprite leather = BazaarNativeSkin.LeatherTintableSprite ?? RoundedSprite;
            if (leather != null)
            {
                img.sprite = leather;
                img.type = Image.Type.Sliced;
                img.pixelsPerUnitMultiplier = 1f;
            }
        }
        return go;
    }

    internal Image AddOutlineOverlay(Transform parent, Color borderColor)
    {
        return AddOutlineOverlayInternal(parent, borderColor, allowNativeFrame: true);
    }

    private Image AddOutlineOverlayInternal(Transform parent, Color borderColor, bool allowNativeFrame)
    {
        BazaarNativeSkin.EnsureInitialized();
        var go = new GameObject("Outline", typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = (RectTransform)go.transform;
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;

        // 严格脱离 VerticalLayoutGroup / HorizontalLayoutGroup 排版，避免在卡片顶部多占一行空槽位
        var le = go.AddComponent<LayoutElement>();
        le.ignoreLayout = true;

        var img = go.AddComponent<Image>();
        img.raycastTarget = false;
        if (_uiMaterial != null) img.material = _uiMaterial;

        if (allowNativeFrame && IsWarmMetallicBorderColor(borderColor))
        {
            ApplyNativeOutlineVisual(img, borderColor);
            if (_trackedOutlines.Count >= 256) PruneDeadOutlines();
            _trackedOutlines.Add(new TrackedOutlineEntry { Image = img, BorderColor = borderColor });
        }
        else
        {
            img.sprite = BorderSprite;
            img.type = Image.Type.Sliced;
            img.color = borderColor;
        }
        return img;
    }

    private static void ApplyNativeOutlineVisual(Image img, Color borderColor)
    {
        if (img == null) return;
        img.sprite = BazaarNativeSkin.PanelFrameSprite;
        img.type = Image.Type.Sliced;
        img.pixelsPerUnitMultiplier = BazaarNativeSkin.HasNativeFrame ? 2.4f : 1f;
        img.color = BazaarNativeSkin.HasNativeFrame
            ? new Color(1f, 0.96f, 0.88f, Mathf.Clamp01(borderColor.a))
            : new Color(1f, 1f, 1f, Mathf.Clamp01(borderColor.a));
    }

    private static bool IsWarmMetallicBorderColor(Color c)
    {
        // 金/古铜/暖褐边框升级为原版金属框；警示红/翠绿等功能语义色边框保留精确语义描边
        return c.r >= 0.42f && c.g >= 0.30f && c.r >= c.g && (c.r - c.b) >= 0.14f && !(c.r > 0.70f && c.g < 0.36f);
    }

    private void PruneDeadOutlines()
    {
        for (int i = _trackedOutlines.Count - 1; i >= 0; i--)
        {
            if (_trackedOutlines[i].Image == null) _trackedOutlines.RemoveAt(i);
        }
    }

    private void PruneDeadButtons()
    {
        for (int i = _trackedButtons.Count - 1; i >= 0; i--)
        {
            if (_trackedButtons[i].Button == null) _trackedButtons.RemoveAt(i);
        }
    }

    /// <summary>创建官方装饰分割线（优先使用原版 Btn_MatchHistory_Run_Common_Divider_TUI，未就绪自动降级渐隐金细线并在加载后自动升级）。</summary>
    internal Image CreateNativeDivider(string name, Transform parent, float height = 10f, float alpha = 0.72f)
    {
        EnsureInitialized();
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var img = go.AddComponent<Image>();
        if (_uiMaterial != null) img.material = _uiMaterial;
        BazaarNativeSkin.ApplyDivider(img, alpha);
        SetLayout(go, minH: height, prefH: height, flexW: 1f);

        if (_trackedDividers.Count >= 128)
        {
            for (int i = _trackedDividers.Count - 1; i >= 0; i--)
            {
                if (_trackedDividers[i].Image == null) _trackedDividers.RemoveAt(i);
            }
        }
        _trackedDividers.Add(new TrackedDividerEntry { Image = img, Alpha = alpha });
        return img;
    }

    /// <summary>创建官方图标方形按钮（支持静态 Sprite；若 Sprite 为空自动展示 fallbackGlyph）。</summary>
    internal ButtonHandle CreateNativeIconButton(
        string name,
        Transform parent,
        Sprite iconSprite,
        string fallbackGlyph,
        float size,
        UnityAction onClick,
        Color? iconTint = null,
        bool isPrimaryGold = false,
        bool isSelected = false)
    {
        return CreateNativeIconButton(
            name,
            parent,
            iconSprite != null ? () => iconSprite : (Func<Sprite>)null,
            fallbackGlyph,
            size,
            onClick,
            iconTint,
            isPrimaryGold,
            isSelected);
    }

    /// <summary>创建官方图标方形按钮（支持动态 Sprite 提供器，贴图异步到达后自动无缝替换回退字符并升级材质底板）。</summary>
    internal ButtonHandle CreateNativeIconButton(
        string name,
        Transform parent,
        Func<Sprite> iconProvider,
        string fallbackGlyph,
        float size,
        UnityAction onClick,
        Color? iconTint = null,
        bool isPrimaryGold = false,
        bool isSelected = false)
    {
        EnsureInitialized();
        float side = Mathf.Max(22f, size);
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var bg = go.AddComponent<Image>();
        bg.raycastTarget = true;
        if (_uiMaterial != null) bg.material = _uiMaterial;
        BazaarNativeSkin.ApplyButtonPlate(bg, isPrimaryGold, isSelected, ppu: 2.6f);
        SetLayout(go, minW: side, prefW: side, minH: side, prefH: side);

        Image border = null;
        if (isSelected)
        {
            var borderGo = new GameObject("SelectedEdge", typeof(RectTransform));
            borderGo.transform.SetParent(go.transform, worldPositionStays: false);
            StretchFill((RectTransform)borderGo.transform);
            var le = borderGo.AddComponent<LayoutElement>();
            le.ignoreLayout = true;
            border = borderGo.AddComponent<Image>();
            border.sprite = BazaarNativeSkin.GoldEdgeSprite;
            border.type = Image.Type.Sliced;
            border.color = Color.white;
            border.raycastTarget = false;
        }

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        var cb = btn.colors;
        cb.normalColor = Color.white;
        cb.highlightedColor = new Color(1.00f, 0.96f, 0.86f, 1f);
        cb.pressedColor = new Color(0.86f, 0.80f, 0.70f, 1f);
        cb.selectedColor = cb.highlightedColor;
        cb.disabledColor = new Color(0.52f, 0.48f, 0.44f, 0.78f);
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.08f;
        btn.colors = cb;
        if (onClick != null) btn.onClick.AddListener(onClick);

        Color tint = iconTint ?? (isPrimaryGold ? BazaarNativeSkin.ColInkBright : BazaarNativeSkin.ColInk);

        var iconGo = new GameObject("Icon", typeof(RectTransform));
        iconGo.transform.SetParent(go.transform, worldPositionStays: false);
        var irt = (RectTransform)iconGo.transform;
        float pad = Mathf.Clamp(side * 0.20f, 4f, 10f);
        irt.anchorMin = Vector2.zero;
        irt.anchorMax = Vector2.one;
        irt.offsetMin = new Vector2(pad, pad);
        irt.offsetMax = new Vector2(-pad, -pad);
        var iconImg = iconGo.AddComponent<Image>();
        iconImg.preserveAspect = true;
        iconImg.raycastTarget = false;
        if (_uiMaterial != null) iconImg.material = _uiMaterial;

        var lbl = CreateText(
            "Label",
            go.transform,
            fallbackGlyph ?? string.Empty,
            Mathf.Clamp(side * 0.50f, 12f, 22f),
            tint,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        StretchFill(lbl.rectTransform);

        RefreshIconButtonGlyph(iconImg, lbl, iconProvider?.Invoke(), tint);

        if (_trackedIconButtons.Count >= 128)
        {
            for (int i = _trackedIconButtons.Count - 1; i >= 0; i--)
            {
                if (_trackedIconButtons[i].Plate == null) _trackedIconButtons.RemoveAt(i);
            }
        }
        _trackedIconButtons.Add(new TrackedIconButtonEntry
        {
            Plate = bg,
            Icon = iconImg,
            FallbackLabel = lbl,
            IconProvider = iconProvider,
            IconTint = tint,
            IsPrimaryGold = isPrimaryGold,
            IsSelected = isSelected,
        });

        return new ButtonHandle
        {
            Root = go,
            Button = btn,
            Background = bg,
            Border = border,
            Label = lbl,
        };
    }

    private static void RefreshIconButtonGlyph(Image iconImg, TextMeshProUGUI fallbackLabel, Sprite sprite, Color tint)
    {
        bool hasSprite = sprite != null;
        if (iconImg != null)
        {
            iconImg.sprite = sprite;
            iconImg.color = tint;
            iconImg.enabled = hasSprite;
        }
        if (fallbackLabel != null)
        {
            fallbackLabel.enabled = !hasSprite;
        }
    }

    internal GameObject CreateCard(
        string name,
        Transform parent,
        Color bgColor,
        Color? borderColor = null,
        int padH = 12,
        int padV = 10,
        float spacing = 6f)
    {
        var card = CreateBox(name, parent, bgColor, rounded: true, raycastTarget: true);
        if (borderColor.HasValue)
        {
            AddOutlineOverlay(card.transform, borderColor.Value);
        }
        var vlg = card.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(padH, padH, padV, padV);
        vlg.spacing = spacing;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;
        return card;
    }

    internal GameObject CreateHorizontalRow(string name, Transform parent, float spacing = 8f, int padH = 0, int padV = 0)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var hlg = go.AddComponent<HorizontalLayoutGroup>();
        hlg.spacing = spacing;
        hlg.padding = new RectOffset(padH, padH, padV, padV);
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = false;
        return go;
    }

    internal GameObject CreateVerticalGroup(string name, Transform parent, float spacing = 6f, int padH = 0, int padV = 0)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var vlg = go.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = spacing;
        vlg.padding = new RectOffset(padH, padH, padV, padV);
        vlg.childAlignment = TextAnchor.UpperLeft;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;
        return go;
    }

    internal static LayoutElement SetLayout(GameObject go, float minW = -1f, float prefW = -1f, float flexW = -1f, float minH = -1f, float prefH = -1f, float flexH = -1f)
    {
        var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
        if (minW >= 0f) le.minWidth = minW;
        if (prefW >= 0f) le.preferredWidth = prefW;
        if (flexW >= 0f) le.flexibleWidth = flexW;
        if (minH >= 0f) le.minHeight = minH;
        if (prefH >= 0f) le.preferredHeight = prefH;
        if (flexH >= 0f) le.flexibleHeight = flexH;
        return le;
    }

    // ── TextMeshPro 文本与按钮 / 开关 / 输入框 / 滑条 ─────────────────────

    internal TextMeshProUGUI CreateText(
        string name,
        Transform parent,
        string text,
        float fontSize,
        Color color,
        FontStyles style = FontStyles.Normal,
        TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft,
        bool wrap = true,
        bool raycastTarget = false)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, worldPositionStays: false);
        var tmp = go.AddComponent<TextMeshProUGUI>();
        if (_font != null) tmp.font = _font;
        tmp.text = text ?? "";
        tmp.fontSize = fontSize;
        tmp.color = color;
        tmp.fontStyle = style;
        tmp.alignment = align;
        tmp.textWrappingMode = wrap ? TextWrappingModes.Normal : TextWrappingModes.NoWrap;
        tmp.overflowMode = TextOverflowModes.Ellipsis;
        tmp.raycastTarget = raycastTarget;
        if (_trackedTexts.Count >= 512)
        {
            PruneDeadTrackedTexts();
        }
        _trackedTexts.Add(tmp);
        return tmp;
    }

    internal void PruneDeadTrackedTexts()
    {
        for (int i = _trackedTexts.Count - 1; i >= 0; i--)
        {
            if (_trackedTexts[i] == null)
            {
                _trackedTexts.RemoveAt(i);
            }
        }
    }

    internal sealed class ButtonHandle
    {
        public GameObject Root;
        public Button Button;
        public Image Background;
        public Image Border;
        public TextMeshProUGUI Label;
    }

    internal ButtonHandle CreateButton(
        string name,
        Transform parent,
        string label,
        float fontSize,
        Color normalBg,
        Color hoverBg,
        Color textColor,
        UnityAction onClick,
        Color? borderColor = null,
        FontStyles fontStyle = FontStyles.Normal,
        TextAlignmentOptions align = TextAlignmentOptions.Center,
        int padH = 12,
        int padV = 4)
    {
        BazaarNativeSkin.EnsureInitialized();
        var go = CreateBox(name, parent, Color.white, rounded: true, raycastTarget: true);
        var bg = go.GetComponent<Image>();
        bg.color = Color.white;
        Sprite btnSprite = BazaarNativeSkin.ButtonTintableSprite ?? RoundedSprite;
        if (btnSprite != null)
        {
            bg.sprite = btnSprite;
            bg.type = Image.Type.Sliced;
            bg.pixelsPerUnitMultiplier = 1f;
        }

        Image border = null;
        if (borderColor.HasValue)
        {
            // 小型按钮描边使用锐利内边，避免重装饰大面板框挤压按钮文本
            border = AddOutlineOverlayInternal(go.transform, borderColor.Value, allowNativeFrame: false);
        }

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;
        ApplyButtonColors(btn, normalBg, hoverBg);
        if (onClick != null) btn.onClick.AddListener(onClick);

        if (_trackedButtons.Count >= 256) PruneDeadButtons();
        _trackedButtons.Add(new TrackedButtonEntry { Button = btn, NormalBg = normalBg, HoverBg = hoverBg });

        var txt = CreateText("Label", go.transform, label, fontSize, textColor, fontStyle, align, wrap: true, raycastTarget: false);
        var trt = txt.rectTransform;
        trt.anchorMin = Vector2.zero;
        trt.anchorMax = Vector2.one;
        trt.offsetMin = new Vector2(padH, padV);
        trt.offsetMax = new Vector2(-padH, -padV);

        return new ButtonHandle
        {
            Root = go,
            Button = btn,
            Background = bg,
            Border = border,
            Label = txt,
        };
    }

    internal static void ApplyButtonColors(Button btn, Color normalBg, Color hoverBg)
    {
        if (btn == null) return;

        var live = LogicalButtonColorMap.GetOrCreateValue(btn);
        live.NormalBg = normalBg;
        live.HoverBg = hoverBg;

        Color effectiveNormal = normalBg;
        Color effectiveHover = hoverBg;
        Color effectiveDisabled = ColBtnDisabled;

        if (btn.targetGraphic is Image bg && IsReplaceableButtonPlateSprite(bg.sprite))
        {
            if (BazaarNativeSkin.HasNativeBrownPlate && IsWarmNeutralButtonColor(normalBg))
            {
                bg.sprite = BazaarNativeSkin.BrownPlateSprite;
                bg.type = Image.Type.Sliced;
                bg.pixelsPerUnitMultiplier = 2.4f;
                effectiveNormal = LiftColorForNativeBrownPlate(normalBg, isHover: false);
                effectiveHover = LiftColorForNativeBrownPlate(hoverBg, isHover: true);
                effectiveDisabled = new Color(0.50f, 0.45f, 0.40f, 0.78f);
            }
            else
            {
                Sprite tintable = BazaarNativeSkin.ButtonTintableSprite;
                if (tintable != null)
                {
                    bg.sprite = tintable;
                    bg.type = Image.Type.Sliced;
                    bg.pixelsPerUnitMultiplier = 1f;
                }
            }
        }

        var cb = btn.colors;
        cb.normalColor = effectiveNormal;
        cb.highlightedColor = effectiveHover;
        cb.pressedColor = Color.Lerp(effectiveHover, Color.white, 0.14f);
        cb.selectedColor = effectiveHover;
        cb.disabledColor = effectiveDisabled;
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.08f;
        btn.colors = cb;
    }

    private static bool IsReplaceableButtonPlateSprite(Sprite sp)
    {
        if (sp == null) return false;
        if (sp == BazaarNativeSkin.ButtonTintableSprite
            || sp == BazaarNativeSkin.LeatherTintableSprite
            || sp == BazaarNativeSkin.BrownPlateSprite
            || sp == BazaarNativeSkin.PrimaryGoldPlateSprite)
        {
            return true;
        }
        string n = sp.name;
        return !string.IsNullOrEmpty(n)
            && (string.Equals(n, "NativeUgui_Rounded", StringComparison.Ordinal)
                || n.StartsWith("BazaarSkin_", StringComparison.Ordinal)
                || n.StartsWith("BazaarSkin9S_", StringComparison.Ordinal)
                || n.StartsWith("BazaarSkinWrap_", StringComparison.Ordinal));
    }

    private static bool IsWarmNeutralButtonColor(Color c)
    {
        // 常规暖褐按钮（ColBtnNormal / ColSubCardBg / ColCardBg）自动升格为原版棕色皮革板；
        // 鎏金主按钮、翠绿启用钮、警示红钮与禁用灰钮（a=0.85, r=0.102）保留精确语义着色
        if (c.a < 0.92f) return false;
        float maxC = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
        float minC = Mathf.Min(c.r, Mathf.Min(c.g, c.b));
        float sat = maxC > 0.001f ? (maxC - minC) / maxC : 0f;
        return c.r >= 0.11f && c.r <= 0.26f
            && c.g >= 0.08f && c.g <= 0.20f
            && c.b <= 0.16f
            && c.r >= c.g && c.g >= c.b
            && sat <= 0.62f;
    }

    private static Color LiftColorForNativeBrownPlate(Color c, bool isHover)
    {
        float a = Mathf.Clamp01(c.a);
        return isHover
            ? new Color(1.00f, 0.95f, 0.86f, a)
            : new Color(0.86f, 0.80f, 0.74f, a);
    }

    internal sealed class ToggleHandle
    {
        public GameObject Root;
        public Toggle Toggle;
        public Image BoxBg;
        public Image Checkmark;
        public TextMeshProUGUI Label;
    }

    internal ToggleHandle CreateToggle(
        string name,
        Transform parent,
        string label,
        bool initialValue,
        Action<bool> onChanged,
        float fontSize = 15f)
    {
        var row = CreateHorizontalRow(name, parent, spacing: 10f);
        var toggle = row.AddComponent<Toggle>();

        var boxGo = CreateBox("Box", row.transform, ColInputBg, rounded: true, raycastTarget: true);
        SetLayout(boxGo, minW: 24f, prefW: 24f, minH: 24f, prefH: 24f);
        AddOutlineOverlayInternal(boxGo.transform, ColGoldDim, allowNativeFrame: false);
        var boxImg = boxGo.GetComponent<Image>();

        var checkGo = new GameObject("Checkmark", typeof(RectTransform));
        checkGo.transform.SetParent(boxGo.transform, worldPositionStays: false);
        var crt = (RectTransform)checkGo.transform;
        crt.anchorMin = new Vector2(0.14f, 0.14f);
        crt.anchorMax = new Vector2(0.86f, 0.86f);
        crt.offsetMin = Vector2.zero;
        crt.offsetMax = Vector2.zero;
        var checkImg = checkGo.AddComponent<Image>();
        checkImg.sprite = CheckSprite;
        checkImg.color = ColGold;
        checkImg.raycastTarget = false;

        var txt = CreateText("Label", row.transform, label, fontSize, ColCream, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: true, raycastTarget: true);
        SetLayout(txt.gameObject, flexW: 1f, minH: 26f);

        toggle.targetGraphic = boxImg;
        toggle.graphic = checkImg;
        toggle.SetIsOnWithoutNotify(initialValue);
        if (onChanged != null)
        {
            toggle.onValueChanged.AddListener(v => onChanged(v));
        }

        return new ToggleHandle
        {
            Root = row,
            Toggle = toggle,
            BoxBg = boxImg,
            Checkmark = checkImg,
            Label = txt,
        };
    }

    internal TMP_InputField CreateInputField(
        string name,
        Transform parent,
        string placeholderText,
        string initialText,
        float fontSize = 15f,
        int charLimit = 48,
        TMP_InputField.ContentType contentType = TMP_InputField.ContentType.Standard)
    {
        var root = CreateBox(name, parent, ColInputBg, rounded: true, raycastTarget: true);
        AddOutlineOverlayInternal(root.transform, BazaarNativeSkin.ColRuleGold, allowNativeFrame: false);

        var viewport = new GameObject("Text Area", typeof(RectTransform));
        viewport.transform.SetParent(root.transform, worldPositionStays: false);
        var vrt = (RectTransform)viewport.transform;
        vrt.anchorMin = Vector2.zero;
        vrt.anchorMax = Vector2.one;
        vrt.offsetMin = new Vector2(8f, 3f);
        vrt.offsetMax = new Vector2(-8f, -3f);
        viewport.AddComponent<RectMask2D>();

        var ph = CreateText("Placeholder", viewport.transform, placeholderText ?? "", fontSize, ColMuted, FontStyles.Italic, TextAlignmentOptions.MidlineLeft, wrap: false, raycastTarget: false);
        StretchFill(ph.rectTransform);

        var txt = CreateText("Text", viewport.transform, initialText ?? "", fontSize, ColCream, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: false, raycastTarget: false);
        StretchFill(txt.rectTransform);

        var input = root.AddComponent<TMP_InputField>();
        input.targetGraphic = root.GetComponent<Image>();
        input.textViewport = vrt;
        input.textComponent = txt;
        input.placeholder = ph;
        input.characterLimit = charLimit;
        input.contentType = contentType;
        input.lineType = TMP_InputField.LineType.SingleLine;
        input.caretColor = ColGold;
        input.selectionColor = new Color(0.83f, 0.69f, 0.22f, 0.35f);
        input.SetTextWithoutNotify(initialText ?? "");
        return input;
    }

    internal Slider CreateSlider(string name, Transform parent, float min, float max, float value, Action<float> onChanged)
    {
        var root = new GameObject(name, typeof(RectTransform));
        root.transform.SetParent(parent, worldPositionStays: false);

        var bgGo = CreateBox("Background", root.transform, ColInputBg, rounded: true, raycastTarget: true);
        var bgRt = (RectTransform)bgGo.transform;
        bgRt.anchorMin = new Vector2(0f, 0.32f);
        bgRt.anchorMax = new Vector2(1f, 0.68f);
        bgRt.offsetMin = Vector2.zero;
        bgRt.offsetMax = Vector2.zero;

        var fillArea = new GameObject("Fill Area", typeof(RectTransform));
        fillArea.transform.SetParent(root.transform, worldPositionStays: false);
        var fart = (RectTransform)fillArea.transform;
        fart.anchorMin = new Vector2(0f, 0.32f);
        fart.anchorMax = new Vector2(1f, 0.68f);
        fart.offsetMin = new Vector2(4f, 0f);
        fart.offsetMax = new Vector2(-4f, 0f);

        var fillGo = CreateBox("Fill", fillArea.transform, ColGoldDim, rounded: true, raycastTarget: false);
        StretchFill((RectTransform)fillGo.transform);

        var handleArea = new GameObject("Handle Slide Area", typeof(RectTransform));
        handleArea.transform.SetParent(root.transform, worldPositionStays: false);
        var hart = (RectTransform)handleArea.transform;
        hart.anchorMin = Vector2.zero;
        hart.anchorMax = Vector2.one;
        hart.offsetMin = new Vector2(8f, 0f);
        hart.offsetMax = new Vector2(-8f, 0f);

        var handleGo = new GameObject("Handle", typeof(RectTransform));
        handleGo.transform.SetParent(handleArea.transform, worldPositionStays: false);
        var handleRt = (RectTransform)handleGo.transform;
        handleRt.sizeDelta = new Vector2(18f, 18f);
        var handleImg = handleGo.AddComponent<Image>();
        handleImg.sprite = CircleSprite;
        handleImg.color = ColGold;

        var slider = root.AddComponent<Slider>();
        slider.fillRect = (RectTransform)fillGo.transform;
        slider.handleRect = handleRt;
        slider.targetGraphic = handleImg;
        slider.direction = Slider.Direction.LeftToRight;
        slider.minValue = min;
        slider.maxValue = max;
        slider.SetValueWithoutNotify(value);
        if (onChanged != null)
        {
            slider.onValueChanged.AddListener(v => onChanged(v));
        }
        return slider;
    }

    internal sealed class ScrollViewHandle
    {
        public GameObject Root;
        public ScrollRect ScrollRect;
        public RectTransform Content;
    }

    internal ScrollViewHandle CreateScrollView(string name, Transform parent)
    {
        var root = new GameObject(name, typeof(RectTransform));
        root.transform.SetParent(parent, worldPositionStays: false);
        var rootImg = root.AddComponent<Image>();
        rootImg.color = new Color(0f, 0f, 0f, 0.01f);
        rootImg.raycastTarget = true;

        var viewport = new GameObject("Viewport", typeof(RectTransform));
        viewport.transform.SetParent(root.transform, worldPositionStays: false);
        var vrt = (RectTransform)viewport.transform;
        vrt.anchorMin = Vector2.zero;
        vrt.anchorMax = Vector2.one;
        vrt.offsetMin = Vector2.zero;
        vrt.offsetMax = new Vector2(-14f, 0f);
        viewport.AddComponent<RectMask2D>();

        var content = new GameObject("Content", typeof(RectTransform));
        content.transform.SetParent(viewport.transform, worldPositionStays: false);
        var crt = (RectTransform)content.transform;
        crt.anchorMin = new Vector2(0f, 1f);
        crt.anchorMax = new Vector2(1f, 1f);
        crt.pivot = new Vector2(0.5f, 1f);
        crt.offsetMin = new Vector2(0f, 0f);
        crt.offsetMax = new Vector2(0f, 0f);

        var vlg = content.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = 10f;
        vlg.padding = new RectOffset(4, 6, 4, 12);
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var csf = content.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        // 垂直滚动条（暖棕皮革槽 + 古铜金滑块）
        var sbGo = CreateBox("Scrollbar", root.transform, new Color(14f / 255f, 10f / 255f, 7f / 255f, 0.88f), rounded: true, raycastTarget: true);
        var sbrt = (RectTransform)sbGo.transform;
        sbrt.anchorMin = new Vector2(1f, 0f);
        sbrt.anchorMax = new Vector2(1f, 1f);
        sbrt.pivot = new Vector2(1f, 0.5f);
        sbrt.offsetMin = new Vector2(-10f, 2f);
        sbrt.offsetMax = new Vector2(-2f, -2f);

        var slidingArea = new GameObject("Sliding Area", typeof(RectTransform));
        slidingArea.transform.SetParent(sbGo.transform, worldPositionStays: false);
        StretchFill((RectTransform)slidingArea.transform);

        var handleGo = CreateBox("Handle", slidingArea.transform, ColGoldDim, rounded: true, raycastTarget: true);
        StretchFill((RectTransform)handleGo.transform);

        var scrollbar = sbGo.AddComponent<Scrollbar>();
        scrollbar.handleRect = (RectTransform)handleGo.transform;
        scrollbar.targetGraphic = handleGo.GetComponent<Image>();
        scrollbar.direction = Scrollbar.Direction.BottomToTop;

        var sr = root.AddComponent<ScrollRect>();
        sr.viewport = vrt;
        sr.content = crt;
        sr.horizontal = false;
        sr.vertical = true;
        sr.movementType = ScrollRect.MovementType.Clamped;
        sr.scrollSensitivity = 42f;
        sr.verticalScrollbar = scrollbar;
        sr.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHideAndExpandViewport;

        return new ScrollViewHandle
        {
            Root = root,
            ScrollRect = sr,
            Content = crt,
        };
    }

    internal static void StretchFill(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }
}
