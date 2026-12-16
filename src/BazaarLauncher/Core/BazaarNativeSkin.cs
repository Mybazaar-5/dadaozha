using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.UI;

namespace BazaarLauncher.Core;

/// <summary>
/// 大巴扎原生 UI 视觉皮肤与官方轻量贴图只读缓存中枢（巴扎++ 暖棕皮革羊皮纸金边系）：
/// - 同步烘焙 9-slice 微颗粒暖棕皮革底板、古铜金属边框、按钮板、选中金边与渐隐装饰分割线，确保任意时刻零 null、零白块；
/// - 幂等通过独立 Addressables 异步只读加载本机 7 张官方 UI 贴图与 8 名英雄头像（严格绕过 AssetLoader._assetCache 零污染），
///   全部打 DontUnloadUnusedAsset 防止切场景丢失；
/// - 任意贴图加载失败均自动静默降级至程序化烘焙素材，绝不抛 NRE。
/// </summary>
public static class BazaarNativeSkin
{
    // ── 巴扎++ 官方暖棕羊皮纸金边 + 静谧真卡墙色板 ─────────────────────────────

    public static readonly Color ColBackdrop = new(14f / 255f, 10f / 255f, 7f / 255f, 0.96f);
    public static readonly Color ColPanelDark = new(20f / 255f, 15f / 255f, 11f / 255f, 0.98f);
    public static readonly Color ColPanelSurface = new(29f / 255f, 22f / 255f, 16f / 255f, 0.98f);
    public static readonly Color ColCalmCardWall = new(19f / 255f, 17f / 255f, 16f / 255f, 1.00f);
    public static readonly Color ColInputWell = new(15f / 255f, 11f / 255f, 8f / 255f, 0.99f);
    public static readonly Color ColButtonNormal = new(38f / 255f, 28f / 255f, 19f / 255f, 1.00f);
    public static readonly Color ColButtonHover = new(56f / 255f, 42f / 255f, 27f / 255f, 1.00f);
    public static readonly Color ColButtonSelected = new(74f / 255f, 56f / 255f, 30f / 255f, 1.00f);
    public static readonly Color ColPrimaryGold = new(158f / 255f, 112f / 255f, 38f / 255f, 1.00f);
    public static readonly Color ColPrimaryGoldHover = new(196f / 255f, 144f / 255f, 54f / 255f, 1.00f);
    public static readonly Color ColInk = new(245f / 255f, 227f / 255f, 186f / 255f, 1.00f);
    public static readonly Color ColInkBright = new(255f / 255f, 245f / 255f, 214f / 255f, 1.00f);
    public static readonly Color ColInkMuted = new(176f / 255f, 161f / 255f, 135f / 255f, 1.00f);
    public static readonly Color ColAccentGold = new(219f / 255f, 168f / 255f, 76f / 255f, 1.00f);
    public static readonly Color ColRuleGold = new(148f / 255f, 110f / 255f, 51f / 255f, 0.72f);
    public static readonly Color ColScrimLight = new(8f / 255f, 6f / 255f, 5f / 255f, 0.74f);
    public static readonly Color ColEnabledBg = new(24f / 255f, 68f / 255f, 44f / 255f, 0.96f);
    public static readonly Color ColEnabledText = new(158f / 255f, 218f / 255f, 146f / 255f, 1.00f);
    public static readonly Color ColDangerBg = new(92f / 255f, 28f / 255f, 26f / 255f, 1.00f);
    public static readonly Color ColDangerText = new(242f / 255f, 122f / 255f, 102f / 255f, 1.00f);

    // ── 品阶与英雄色板 ───────────────────────────────────────────────────────

    public static Color GetTierColor(int tier) => tier switch
    {
        0 => new Color(205f / 255f, 136f / 255f, 82f / 255f, 1f),   // Bronze 铜
        1 => new Color(206f / 255f, 218f / 255f, 230f / 255f, 1f),  // Silver 银
        2 => new Color(245f / 255f, 198f / 255f, 72f / 255f, 1f),   // Gold 金
        3 => new Color(118f / 255f, 224f / 255f, 250f / 255f, 1f),  // Diamond 钻
        4 => new Color(255f / 255f, 152f / 255f, 64f / 255f, 1f),   // Legendary 传奇
        _ => ColAccentGold,
    };

    public static Color GetHeroColor(EHero hero) => hero switch
    {
        EHero.Vanessa => new Color(214f / 255f, 78f / 255f, 70f / 255f, 1f),    // 瓦内莎红
        EHero.Pygmalien => new Color(76f / 255f, 146f / 255f, 216f / 255f, 1f), // 皮格蓝
        EHero.Dooley => new Color(230f / 255f, 166f / 255f, 56f / 255f, 1f),    // 杜利琥珀
        EHero.Mak => new Color(98f / 255f, 194f / 255f, 102f / 255f, 1f),       // 马克毒绿
        EHero.Jules => new Color(172f / 255f, 108f / 255f, 214f / 255f, 1f),    // 朱尔斯紫
        EHero.Stelle => new Color(242f / 255f, 206f / 255f, 82f / 255f, 1f),    // 斯黛尔金黄
        EHero.Karnok => new Color(72f / 255f, 186f / 255f, 198f / 255f, 1f),    // 卡诺克青
        EHero.Hero8 => new Color(62f / 255f, 204f / 255f, 162f / 255f, 1f),     // 双龙碧青
        _ => new Color(192f / 255f, 154f / 255f, 84f / 255f, 1f),               // 通用暗金
    };

    // ── 官方贴图 Addressables 清单（经本机 catalog.bin 逐项验真） ───────────────

    private enum NativeUiSlot
    {
        PanelFrame = 0,
        BrownPlate = 1,
        BluePlate = 2,
        Divider = 3,
        CloseIcon = 4,
        SearchIcon = 5,
        DropdownIcon = 6,
    }

    private readonly struct NativeAssetSpec
    {
        public readonly NativeUiSlot Slot;
        public readonly string FullPath;
        public readonly string ShortName;
        public readonly bool RequireNineSlice;
        public readonly float FallbackBorderRatio;

        public NativeAssetSpec(NativeUiSlot slot, string fullPath, string shortName, bool requireNineSlice, float fallbackBorderRatio = 0.25f)
        {
            Slot = slot;
            FullPath = fullPath;
            ShortName = shortName;
            RequireNineSlice = requireNineSlice;
            FallbackBorderRatio = fallbackBorderRatio;
        }
    }

    private static readonly NativeAssetSpec[] NativeUiAssets =
    {
        new(NativeUiSlot.PanelFrame,   "Assets/TheBazaar/Art/UI/Buttons/Btn_Rectangle/Btn_Rct_Frame_S_TUI.png",                 "Btn_Rct_Frame_S_TUI.png",                 requireNineSlice: true,  fallbackBorderRatio: 0.28f),
        new(NativeUiSlot.BrownPlate,   "Assets/TheBazaar/Art/UI/Buttons/Btn_Rectangle/Btn_Rct_Brown_S_Center_Active_TUI.png",   "Btn_Rct_Brown_S_Center_Active_TUI.png",   requireNineSlice: true,  fallbackBorderRatio: 0.26f),
        new(NativeUiSlot.BluePlate,    "Assets/TheBazaar/Art/UI/Buttons/Btn_Rectangle/Btn_Rct_Blue_S_Center_Active_TUI.png",    "Btn_Rct_Blue_S_Center_Active_TUI.png",    requireNineSlice: true,  fallbackBorderRatio: 0.26f),
        new(NativeUiSlot.Divider,      "Assets/TheBazaar/Art/UI/Buttons/Btn_MatchHistory/Btn_MatchHistory_Run_Common_Divider_TUI.png", "Btn_MatchHistory_Run_Common_Divider_TUI.png", requireNineSlice: false, fallbackBorderRatio: 0f),
        new(NativeUiSlot.CloseIcon,    "Assets/TheBazaar/Art/UI/Icons/Icon_RingBtn_X_TUI.png",                                  "Icon_RingBtn_X_TUI.png",                  requireNineSlice: false, fallbackBorderRatio: 0f),
        new(NativeUiSlot.SearchIcon,   "Assets/TheBazaar/Art/UI/Icons/Icon_RingBtn_Search_TUI.png",                             "Icon_RingBtn_Search_TUI.png",             requireNineSlice: false, fallbackBorderRatio: 0f),
        new(NativeUiSlot.DropdownIcon, "Assets/TheBazaar/Art/UI/Icons/Menus/Icon_Menu_Dropdown_02_TUI.png",                     "Icon_Menu_Dropdown_02_TUI.png",           requireNineSlice: false, fallbackBorderRatio: 0f),
    };

    // ── 烘焙降级素材与已加载原生素材 ─────────────────────────────────────────

    private static Sprite _bakedPanelFrame;
    private static Sprite _bakedBrownPlate;
    private static Sprite _bakedSelectedPlate;
    private static Sprite _bakedPrimaryGoldPlate;
    private static Sprite _bakedBluePlate;
    private static Sprite _bakedLeatherGround;
    private static Sprite _bakedLeatherTintable;
    private static Sprite _bakedButtonTintable;
    private static Sprite _bakedGoldEdge;
    private static Sprite _bakedDivider;

    private static Sprite _nativePanelFrame;
    private static Sprite _nativeBrownPlate;
    private static Sprite _nativeBluePlate;
    private static Sprite _nativeDivider;
    private static Sprite _nativeCloseIcon;
    private static Sprite _nativeSearchIcon;
    private static Sprite _nativeDropdownIcon;

    private static readonly List<AsyncOperationHandle> RetainedHandles = new(24);
    private static readonly List<UnityEngine.Object> RetainedWrappers = new(16);
    private static readonly object StateLock = new();

    private static int _generation;
    private static int _skinNotifyPending;
    private static bool _nativeLoadDispatched;
    private static bool _nativeLoadInFlight;

    // 英雄头像缓存（绕过 AssetLoader._assetCache）
    private static readonly Dictionary<EHero, Sprite> HeroPortraitCache = new(12);
    private static readonly HashSet<EHero> HeroPortraitMissing = new();
    private static readonly Dictionary<EHero, List<Action<Sprite>>> HeroPortraitWaiters = new(12);

    // HeroManager 反射缓存（仅调用只读 out AssetReferenceSprite 重载，严禁调用触碰 AssetLoader 的异步重载）
    private static bool _heroReflectionReady;
    private static MethodInfo _servicesGetHeroManagerMethod;
    private static MethodInfo _heroMgrGetSmallRefMethod;
    private static MethodInfo _heroMgrGetMetalRefMethod;
    private static FieldInfo _heroMgrDataObjectsField;
    private static PropertyInfo _heroSoHeroProp;
    private static PropertyInfo _heroSoPortraitThumbProp;
    private static PropertyInfo _heroSoMetalThumbProp;

    // ── 公开只读属性与事件 ───────────────────────────────────────────────────

    public static int Generation => Volatile.Read(ref _generation);

    public static event Action OnSkinUpdated;

    public static Sprite PanelFrameSprite
    {
        get
        {
            EnsureInitialized();
            return IsAlive(_nativePanelFrame) ? _nativePanelFrame : _bakedPanelFrame;
        }
    }

    public static Sprite BrownPlateSprite
    {
        get
        {
            EnsureInitialized();
            return IsAlive(_nativeBrownPlate) ? _nativeBrownPlate : _bakedBrownPlate;
        }
    }

    public static Sprite BluePlateSprite
    {
        get
        {
            EnsureInitialized();
            return IsAlive(_nativeBluePlate) ? _nativeBluePlate : _bakedBluePlate;
        }
    }

    public static Sprite LeatherGroundSprite
    {
        get
        {
            EnsureInitialized();
            return _bakedLeatherGround;
        }
    }

    public static Sprite GoldEdgeSprite
    {
        get
        {
            EnsureInitialized();
            return _bakedGoldEdge;
        }
    }

    public static Sprite DividerSprite
    {
        get
        {
            EnsureInitialized();
            return IsAlive(_nativeDivider) ? _nativeDivider : _bakedDivider;
        }
    }

    public static Sprite CloseIconSprite => IsAlive(_nativeCloseIcon) ? _nativeCloseIcon : null;
    public static Sprite SearchIconSprite => IsAlive(_nativeSearchIcon) ? _nativeSearchIcon : null;
    public static Sprite DropdownIconSprite => IsAlive(_nativeDropdownIcon) ? _nativeDropdownIcon : null;

    public static bool HasNativeFrame => IsAlive(_nativePanelFrame);
    public static bool HasNativeBrownPlate => IsAlive(_nativeBrownPlate);
    public static bool HasNativeDivider => IsAlive(_nativeDivider);

    /// <summary>内部复用：高明度中性微颗粒皮革 9-slice（供任意深暖底色染色不二次发黑）。</summary>
    internal static Sprite LeatherTintableSprite
    {
        get
        {
            EnsureInitialized();
            return _bakedLeatherTintable;
        }
    }

    /// <summary>内部复用：高明度中性微浮雕皮革按钮 9-slice（供金/红/绿/棕按钮着色不发灰）。</summary>
    internal static Sprite ButtonTintableSprite
    {
        get
        {
            EnsureInitialized();
            return _bakedButtonTintable;
        }
    }

    /// <summary>内部复用：烘焙鎏金主按钮 9-slice。</summary>
    internal static Sprite PrimaryGoldPlateSprite
    {
        get
        {
            EnsureInitialized();
            return _bakedPrimaryGoldPlate;
        }
    }

    // ── 初始化与异步加载入口 ────────────────────────────────────────────────

    public static void EnsureInitialized()
    {
        if (IsAlive(_bakedLeatherGround)
            && IsAlive(_bakedLeatherTintable)
            && IsAlive(_bakedButtonTintable)
            && IsAlive(_bakedPanelFrame)
            && IsAlive(_bakedBrownPlate)
            && IsAlive(_bakedSelectedPlate)
            && IsAlive(_bakedPrimaryGoldPlate)
            && IsAlive(_bakedBluePlate)
            && IsAlive(_bakedGoldEdge)
            && IsAlive(_bakedDivider))
        {
            return;
        }

        try
        {
            BakeAllProceduralSprites();
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarNativeSkin.EnsureInitialized", ex);
        }
    }

    public static void EnsureRequested()
    {
        EnsureInitialized();

        lock (StateLock)
        {
            if (_nativeLoadDispatched || _nativeLoadInFlight)
            {
                return;
            }
            if (!HasActiveResourceLocators())
            {
                // Addressables 尚未就绪时暂不锁死，待后续调用再次触发
                return;
            }
            _nativeLoadInFlight = true;
        }

        _ = LoadNativeUiAssetsAsync();
    }

    // ── 统一视觉应用辅助 API ────────────────────────────────────────────────

    public static void ApplyLeatherPanel(Image bg, Image frameOverlay = null, Color? tint = null, float framePpu = 2.2f)
    {
        EnsureInitialized();

        if (bg != null)
        {
            if (!tint.HasValue || (tint.Value.r + tint.Value.g + tint.Value.b) > 2.4f)
            {
                bg.sprite = LeatherGroundSprite;
                bg.color = tint ?? new Color(1f, 1f, 1f, 0.98f);
            }
            else
            {
                bg.sprite = LeatherTintableSprite;
                bg.color = tint.Value;
            }
            bg.type = Image.Type.Sliced;
            bg.pixelsPerUnitMultiplier = 1f;
        }

        if (frameOverlay != null)
        {
            Sprite frame = PanelFrameSprite;
            frameOverlay.sprite = frame;
            frameOverlay.type = Image.Type.Sliced;
            frameOverlay.pixelsPerUnitMultiplier = HasNativeFrame
                ? (framePpu > 0.05f ? framePpu : 2.2f)
                : 1f;
            frameOverlay.color = HasNativeFrame
                ? new Color(1f, 0.96f, 0.88f, 0.96f)
                : Color.white;
            frameOverlay.raycastTarget = false;
        }
    }

    public static void ApplyButtonPlate(Image bg, bool isPrimaryGold = false, bool isSelected = false, float ppu = 2.4f)
    {
        EnsureInitialized();
        if (bg == null) return;

        float safePpu = ppu > 0.05f ? ppu : 2.4f;
        if (isPrimaryGold)
        {
            bg.sprite = _bakedPrimaryGoldPlate;
            bg.type = Image.Type.Sliced;
            bg.pixelsPerUnitMultiplier = 1f;
            bg.color = Color.white;
            return;
        }

        if (isSelected)
        {
            if (HasNativeBrownPlate)
            {
                bg.sprite = BrownPlateSprite;
                bg.type = Image.Type.Sliced;
                bg.pixelsPerUnitMultiplier = safePpu;
                bg.color = new Color(1.00f, 0.90f, 0.66f, 1.00f);
            }
            else
            {
                bg.sprite = _bakedSelectedPlate;
                bg.type = Image.Type.Sliced;
                bg.pixelsPerUnitMultiplier = 1f;
                bg.color = Color.white;
            }
            return;
        }

        if (HasNativeBrownPlate)
        {
            bg.sprite = BrownPlateSprite;
            bg.type = Image.Type.Sliced;
            bg.pixelsPerUnitMultiplier = safePpu;
            bg.color = new Color(0.86f, 0.80f, 0.74f, 1.00f);
        }
        else
        {
            bg.sprite = _bakedBrownPlate;
            bg.type = Image.Type.Sliced;
            bg.pixelsPerUnitMultiplier = 1f;
            bg.color = Color.white;
        }
    }

    public static void ApplyDivider(Image img, float alpha = 0.72f)
    {
        EnsureInitialized();
        if (img == null) return;

        Sprite sp = DividerSprite;
        float a = Mathf.Clamp01(alpha);
        img.sprite = sp;
        img.type = (sp != null && sp.border.sqrMagnitude > 0.01f) ? Image.Type.Sliced : Image.Type.Simple;
        img.preserveAspect = false;
        img.color = HasNativeDivider
            ? new Color(1f, 0.93f, 0.78f, a)
            : new Color(1f, 1f, 1f, a);
        img.raycastTarget = false;
    }

    // ── 官方英雄头像只读异步加载（零污染 AssetLoader._assetCache） ──────────

    public static void RequestHeroPortrait(EHero hero, Action<Sprite> onReady)
    {
        if (hero == EHero.Common)
        {
            Sprite cachedCommon = null;
            lock (StateLock)
            {
                if (HeroPortraitCache.TryGetValue(hero, out var c) && IsAlive(c))
                {
                    cachedCommon = c;
                }
            }
            InvokeCallbackSafe(onReady, cachedCommon);
            return;
        }

        bool startLoad = false;
        Sprite cachedHit = null;
        bool knownMissing = false;

        lock (StateLock)
        {
            if (HeroPortraitCache.TryGetValue(hero, out var c) && IsAlive(c))
            {
                cachedHit = c;
            }
            else if (HeroPortraitMissing.Contains(hero))
            {
                knownMissing = true;
            }
            else
            {
                if (!HeroPortraitWaiters.TryGetValue(hero, out var waiters))
                {
                    waiters = new List<Action<Sprite>>(2);
                    HeroPortraitWaiters[hero] = waiters;
                    startLoad = true;
                }
                if (onReady != null)
                {
                    waiters.Add(onReady);
                }
            }
        }

        if (cachedHit != null)
        {
            InvokeCallbackSafe(onReady, cachedHit);
            return;
        }
        if (knownMissing)
        {
            InvokeCallbackSafe(onReady, null);
            return;
        }

        if (startLoad)
        {
            _ = LoadHeroPortraitInternalAsync(hero);
        }
    }

    /// <summary>可选缓存写入（如外部已从独立只读途径获得有效头像 Sprite 时可共享）。</summary>
    internal static void SeedHeroPortraitCache(EHero hero, Sprite sprite)
    {
        if (!IsAlive(sprite)) return;
        lock (StateLock)
        {
            if (!HeroPortraitCache.ContainsKey(hero) || !IsAlive(HeroPortraitCache[hero]))
            {
                HeroPortraitCache[hero] = sprite;
                HeroPortraitMissing.Remove(hero);
            }
        }
    }

    // ── 内部异步加载实现 ────────────────────────────────────────────────────

    private static async Task LoadNativeUiAssetsAsync()
    {
        bool anyLoaded = false;
        try
        {
            // 若个别路径在新版 Steam 客户端改了子目录，仅扫描一次 Locator.Keys 做后缀自愈
            Dictionary<string, IResourceLocation> suffixFallback = null;
            var missingForScan = new List<NativeAssetSpec>(NativeUiAssets.Length);
            var resolved = new List<(NativeAssetSpec Spec, IResourceLocation Loc, bool IsTexture2D)>(NativeUiAssets.Length);

            for (int i = 0; i < NativeUiAssets.Length; i++)
            {
                var spec = NativeUiAssets[i];
                if (TryLocateAsset(spec.FullPath, spec.ShortName, out var loc, out bool isTex))
                {
                    resolved.Add((spec, loc, isTex));
                }
                else
                {
                    missingForScan.Add(spec);
                }
            }

            if (missingForScan.Count > 0)
            {
                var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < missingForScan.Count; i++) wanted.Add(missingForScan[i].ShortName);
                suffixFallback = ScanLocatorsBySuffix(wanted);

                for (int i = 0; i < missingForScan.Count; i++)
                {
                    var spec = missingForScan[i];
                    if (suffixFallback.TryGetValue(spec.ShortName, out var loc) && loc != null)
                    {
                        bool isTex = loc.ResourceType == typeof(Texture2D);
                        resolved.Add((spec, loc, isTex));
                    }
                }
            }

            // 标记已派发，后续幂等不再重复扫描
            lock (StateLock)
            {
                _nativeLoadDispatched = true;
                _nativeLoadInFlight = false;
            }

            for (int i = 0; i < resolved.Count; i++)
            {
                var item = resolved[i];
                Sprite loaded = await LoadSingleUiSpriteAsync(item.Loc, item.IsTexture2D, item.Spec.RequireNineSlice, item.Spec.FallbackBorderRatio);
                if (!IsAlive(loaded)) continue;

                switch (item.Spec.Slot)
                {
                    case NativeUiSlot.PanelFrame:   _nativePanelFrame = loaded; break;
                    case NativeUiSlot.BrownPlate:   _nativeBrownPlate = loaded; break;
                    case NativeUiSlot.BluePlate:    _nativeBluePlate = loaded; break;
                    case NativeUiSlot.Divider:      _nativeDivider = loaded; break;
                    case NativeUiSlot.CloseIcon:    _nativeCloseIcon = loaded; break;
                    case NativeUiSlot.SearchIcon:   _nativeSearchIcon = loaded; break;
                    case NativeUiSlot.DropdownIcon: _nativeDropdownIcon = loaded; break;
                }
                anyLoaded = true;
            }

            if (anyLoaded)
            {
                Interlocked.Increment(ref _generation);
                ScheduleSkinUpdatedNotification();
            }
        }
        catch (Exception ex)
        {
            lock (StateLock)
            {
                _nativeLoadInFlight = false;
            }
            DiagLog.SwallowOnce("BazaarNativeSkin.LoadNativeUiAssets", ex);
        }
    }

    private static async Task<Sprite> LoadSingleUiSpriteAsync(
        IResourceLocation location,
        bool preferTexture2D,
        bool requireNineSlice,
        float fallbackBorderRatio)
    {
        if (location == null) return null;

        if (!preferTexture2D)
        {
            AsyncOperationHandle<Sprite> spriteHandle = default;
            try
            {
                spriteHandle = Addressables.LoadAssetAsync<Sprite>(location);
                Sprite sp = await spriteHandle.Task;
                if (spriteHandle.Status == AsyncOperationStatus.Succeeded && IsAlive(sp))
                {
                    MarkPersistent(sp);
                    RetainHandle((AsyncOperationHandle)spriteHandle);
                    return EnsureNineSliceIfNeeded(sp, requireNineSlice, fallbackBorderRatio);
                }
                ReleaseHandleSafe((AsyncOperationHandle)spriteHandle);
            }
            catch (Exception ex)
            {
                ReleaseHandleSafe((AsyncOperationHandle)spriteHandle);
                DiagLog.SwallowOnce("BazaarNativeSkin.LoadSprite", ex);
            }
        }

        // 回退按 Texture2D 读取并包装为持久 Sprite
        AsyncOperationHandle<Texture2D> texHandle = default;
        try
        {
            texHandle = Addressables.LoadAssetAsync<Texture2D>(location);
            Texture2D tex = await texHandle.Task;
            if (texHandle.Status == AsyncOperationStatus.Succeeded && IsAlive(tex))
            {
                tex.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                Vector4 border = requireNineSlice
                    ? ComputeFallbackBorder(tex.width, tex.height, fallbackBorderRatio)
                    : Vector4.zero;
                Sprite wrapped = Sprite.Create(
                    tex,
                    new Rect(0f, 0f, tex.width, tex.height),
                    new Vector2(0.5f, 0.5f),
                    100f,
                    0,
                    SpriteMeshType.FullRect,
                    border);
                wrapped.name = "BazaarSkinWrap_" + tex.name;
                wrapped.hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset;
                RetainHandle((AsyncOperationHandle)texHandle);
                RetainWrapper(wrapped);
                return wrapped;
            }
            ReleaseHandleSafe((AsyncOperationHandle)texHandle);
        }
        catch (Exception ex)
        {
            ReleaseHandleSafe((AsyncOperationHandle)texHandle);
            DiagLog.SwallowOnce("BazaarNativeSkin.LoadTexture2D", ex);
        }

        return null;
    }

    private static Sprite EnsureNineSliceIfNeeded(Sprite source, bool requireNineSlice, float borderRatio)
    {
        if (!requireNineSlice || !IsAlive(source) || source.border.sqrMagnitude > 0.01f)
        {
            return source;
        }
        if (!IsAlive(source.texture)) return source;

        try
        {
            Rect r = source.rect;
            Vector4 border = ComputeFallbackBorder(r.width, r.height, borderRatio);
            float ppu = source.pixelsPerUnit > 0.01f ? source.pixelsPerUnit : 100f;
            Sprite sliced = Sprite.Create(
                source.texture,
                r,
                new Vector2(0.5f, 0.5f),
                ppu,
                0,
                SpriteMeshType.FullRect,
                border);
            sliced.name = "BazaarSkin9S_" + source.name;
            sliced.hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset;
            RetainWrapper(sliced);
            return sliced;
        }
        catch
        {
            return source;
        }
    }

    private static Vector4 ComputeFallbackBorder(float width, float height, float ratio)
    {
        float bx = Mathf.Clamp(Mathf.Round(width * ratio), 6f, Mathf.Max(6f, width * 0.42f));
        float by = Mathf.Clamp(Mathf.Round(height * ratio), 6f, Mathf.Max(6f, height * 0.42f));
        return new Vector4(bx, by, bx, by);
    }

    private static async Task LoadHeroPortraitInternalAsync(EHero hero)
    {
        Sprite result = null;
        bool locatorsReady = HasActiveResourceLocators();

        try
        {
            // 1. 优先从官方 HeroManager 只读获取 AssetReferenceSprite（PortraitThumbnail / MetalPortraitThumbnail）
            //    严禁调用 HeroManager.GetHeroSmallImage(EHero) 异步重载（该重载会写入 AssetLoader._assetCache）
            AssetReferenceSprite heroRef = TryGetHeroPortraitRefReadOnly(hero);
            if (heroRef != null && heroRef.RuntimeKeyIsValid())
            {
                AsyncOperationHandle<Sprite> refHandle = default;
                try
                {
                    refHandle = Addressables.LoadAssetAsync<Sprite>(heroRef);
                    Sprite sp = await refHandle.Task;
                    if (refHandle.Status == AsyncOperationStatus.Succeeded && IsAlive(sp))
                    {
                        MarkPersistent(sp);
                        RetainHandle((AsyncOperationHandle)refHandle);
                        result = sp;
                    }
                    else
                    {
                        ReleaseHandleSafe((AsyncOperationHandle)refHandle);
                    }
                }
                catch
                {
                    ReleaseHandleSafe((AsyncOperationHandle)refHandle);
                }
            }

            // 2. 回退：直读 catalog.bin 已验真的 UI_Profile_Hero_<Hero>.png（独立 Addressables 句柄）
            if (!IsAlive(result) && locatorsReady)
            {
                string profileFile = GetOfficialProfileHeroFileName(hero);
                if (!string.IsNullOrEmpty(profileFile))
                {
                    string fullPath = "Assets/TheBazaar/Art/UI/PlayerProfile/" + profileFile;
                    if (TryLocateAsset(fullPath, profileFile, out var loc, out bool isTex))
                    {
                        result = await LoadSingleUiSpriteAsync(loc, isTex, requireNineSlice: false, fallbackBorderRatio: 0f);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarNativeSkin.LoadHeroPortrait." + hero, ex);
        }

        List<Action<Sprite>> callbacks = null;
        lock (StateLock)
        {
            if (IsAlive(result))
            {
                HeroPortraitCache[hero] = result;
                HeroPortraitMissing.Remove(hero);
            }
            else if (locatorsReady)
            {
                HeroPortraitMissing.Add(hero);
            }

            if (HeroPortraitWaiters.TryGetValue(hero, out var list))
            {
                callbacks = list;
                HeroPortraitWaiters.Remove(hero);
            }
        }

        if (callbacks == null || callbacks.Count == 0) return;

        Sprite finalSprite = IsAlive(result) ? result : null;
        MainThreadDispatcher.Enqueue(() =>
        {
            for (int i = 0; i < callbacks.Count; i++)
            {
                InvokeCallbackSafe(callbacks[i], finalSprite);
            }
        });
    }

    private static string GetOfficialProfileHeroFileName(EHero hero) => hero switch
    {
        EHero.Vanessa => "UI_Profile_Hero_Vanessa.png",
        EHero.Pygmalien => "UI_Profile_Hero_Pygmalien.png",
        EHero.Dooley => "UI_Profile_Hero_Dooley.png",
        EHero.Mak => "UI_Profile_Hero_Mak.png",
        EHero.Jules => "UI_Profile_Hero_Jules.png",
        EHero.Stelle => "UI_Profile_Hero_Stelle.png",
        EHero.Karnok => "UI_Profile_Hero_Karnok.png",
        EHero.Hero8 => "UI_Profile_Hero_TheDragons.png",
        _ => null,
    };

    private static AssetReferenceSprite TryGetHeroPortraitRefReadOnly(EHero hero)
    {
        try
        {
            EnsureHeroReflection();
            if (_servicesGetHeroManagerMethod == null) return null;

            object heroMgr = _servicesGetHeroManagerMethod.Invoke(null, null);
            if (heroMgr == null) return null;

            // 先调用 2 参数只读重载：bool GetHeroSmallImage(EHero, out AssetReferenceSprite)
            if (_heroMgrGetSmallRefMethod != null)
            {
                object[] args = { hero, null };
                if (_heroMgrGetSmallRefMethod.Invoke(heroMgr, args) is bool ok && ok && args[1] is AssetReferenceSprite ars && ars.RuntimeKeyIsValid())
                {
                    return ars;
                }
            }

            // 次选：bool GetHeroMetalImage(EHero, out AssetReferenceSprite)
            if (_heroMgrGetMetalRefMethod != null)
            {
                object[] args = { hero, null };
                if (_heroMgrGetMetalRefMethod.Invoke(heroMgr, args) is bool ok && ok && args[1] is AssetReferenceSprite ars && ars.RuntimeKeyIsValid())
                {
                    return ars;
                }
            }

            // 兜底直读 _heroDataObjects 中的 HeroSO.PortraitThumbnail（InitializeAsync 尚未跑完时依然可读）
            if (_heroMgrDataObjectsField?.GetValue(heroMgr) is Array heroSos && heroSos.Length > 0)
            {
                for (int i = 0; i < heroSos.Length; i++)
                {
                    object so = heroSos.GetValue(i);
                    if (so == null) continue;
                    _heroSoHeroProp ??= AccessTools.Property(so.GetType(), "Hero");
                    _heroSoPortraitThumbProp ??= AccessTools.Property(so.GetType(), "PortraitThumbnail");
                    _heroSoMetalThumbProp ??= AccessTools.Property(so.GetType(), "MetalPortraitThumbnail");

                    if (_heroSoHeroProp?.GetValue(so) is EHero h && h == hero)
                    {
                        if (_heroSoPortraitThumbProp?.GetValue(so) is AssetReferenceSprite pt && pt.RuntimeKeyIsValid())
                            return pt;
                        if (_heroSoMetalThumbProp?.GetValue(so) is AssetReferenceSprite mt && mt.RuntimeKeyIsValid())
                            return mt;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarNativeSkin.HeroManagerRef", ex);
        }
        return null;
    }

    private static void EnsureHeroReflection()
    {
        if (_heroReflectionReady) return;
        _heroReflectionReady = true;
        try
        {
            Type heroMgrType = AccessTools.TypeByName("TheBazaar.HeroManager");
            Type servicesType = AccessTools.TypeByName("TheBazaar.AppFramework.Services");
            if (heroMgrType == null || servicesType == null) return;

            var openGet = servicesType.GetMethod("Get", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (openGet != null && openGet.IsGenericMethodDefinition)
            {
                _servicesGetHeroManagerMethod = openGet.MakeGenericMethod(heroMgrType);
            }

            Type[] outRefSig = { typeof(EHero), typeof(AssetReferenceSprite).MakeByRefType() };
            _heroMgrGetSmallRefMethod = heroMgrType.GetMethod("GetHeroSmallImage", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, outRefSig, null);
            _heroMgrGetMetalRefMethod = heroMgrType.GetMethod("GetHeroMetalImage", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, outRefSig, null);
            _heroMgrDataObjectsField = AccessTools.Field(heroMgrType, "_heroDataObjects");
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarNativeSkin.HeroReflectionInit", ex);
        }
    }

    // ── Addressables 只读定位辅助 ───────────────────────────────────────────

    private static bool HasActiveResourceLocators()
    {
        try
        {
            var locators = Addressables.ResourceLocators;
            if (locators == null) return false;
            foreach (IResourceLocator loc in locators)
            {
                if (loc != null) return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryLocateAsset(string fullPath, string shortName, out IResourceLocation location, out bool isTexture2D)
    {
        location = null;
        isTexture2D = false;
        try
        {
            var locators = Addressables.ResourceLocators;
            if (locators == null) return false;

            foreach (IResourceLocator loc in locators)
            {
                if (loc == null) continue;
                if (TryLocateKeyOnLocator(loc, fullPath, out location, out isTexture2D)) return true;
                if (!string.Equals(fullPath, shortName, StringComparison.OrdinalIgnoreCase)
                    && TryLocateKeyOnLocator(loc, shortName, out location, out isTexture2D))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarNativeSkin.TryLocateAsset", ex);
        }
        return false;
    }

    private static bool TryLocateKeyOnLocator(IResourceLocator locator, string key, out IResourceLocation location, out bool isTexture2D)
    {
        location = null;
        isTexture2D = false;
        if (string.IsNullOrEmpty(key)) return false;

        if (locator.Locate(key, typeof(Sprite), out var spriteLocs) && spriteLocs != null && spriteLocs.Count > 0)
        {
            location = spriteLocs[0];
            isTexture2D = false;
            return true;
        }
        if (locator.Locate(key, typeof(Texture2D), out var texLocs) && texLocs != null && texLocs.Count > 0)
        {
            location = texLocs[0];
            isTexture2D = true;
            return true;
        }
        return false;
    }

    private static Dictionary<string, IResourceLocation> ScanLocatorsBySuffix(HashSet<string> wantedFileNames)
    {
        var found = new Dictionary<string, IResourceLocation>(StringComparer.OrdinalIgnoreCase);
        if (wantedFileNames == null || wantedFileNames.Count == 0) return found;

        try
        {
            var locators = Addressables.ResourceLocators;
            if (locators == null) return found;

            foreach (IResourceLocator loc in locators)
            {
                if (loc?.Keys == null) continue;
                foreach (object keyObj in loc.Keys)
                {
                    if (keyObj is not string ks || ks.Length < 8 || !ks.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int slash = ks.LastIndexOf('/');
                    string tail = slash >= 0 ? ks.Substring(slash + 1) : ks;
                    if (!wantedFileNames.Contains(tail) || found.ContainsKey(tail)) continue;

                    if (TryLocateKeyOnLocator(loc, ks, out var resLoc, out _))
                    {
                        found[tail] = resLoc;
                        if (found.Count >= wantedFileNames.Count) return found;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarNativeSkin.ScanSuffix", ex);
        }
        return found;
    }

    // ── 事件通知与句柄安全管理 ──────────────────────────────────────────────

    private static void ScheduleSkinUpdatedNotification()
    {
        if (Interlocked.Exchange(ref _skinNotifyPending, 1) != 0) return;

        MainThreadDispatcher.Enqueue(() =>
        {
            Interlocked.Exchange(ref _skinNotifyPending, 0);
            Action handlers = OnSkinUpdated;
            if (handlers == null) return;
            Delegate[] list = handlers.GetInvocationList();
            for (int i = 0; i < list.Length; i++)
            {
                try
                {
                    ((Action)list[i]).Invoke();
                }
                catch (Exception ex)
                {
                    DiagLog.SwallowOnce("BazaarNativeSkin.OnSkinUpdated", ex);
                }
            }
        });
    }

    private static void InvokeCallbackSafe(Action<Sprite> cb, Sprite sprite)
    {
        if (cb == null) return;
        try { cb(sprite); }
        catch (Exception ex) { DiagLog.SwallowOnce("BazaarNativeSkin.PortraitCallback", ex); }
    }

    private static void MarkPersistent(Sprite sp)
    {
        if (!IsAlive(sp)) return;
        try
        {
            sp.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            if (IsAlive(sp.texture))
            {
                sp.texture.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            }
        }
        catch { }
    }

    private static void RetainHandle(AsyncOperationHandle handle)
    {
        if (!handle.IsValid()) return;
        lock (StateLock)
        {
            RetainedHandles.Add(handle);
        }
    }

    private static void RetainWrapper(UnityEngine.Object obj)
    {
        if (obj == null) return;
        lock (StateLock)
        {
            RetainedWrappers.Add(obj);
        }
    }

    private static void ReleaseHandleSafe(AsyncOperationHandle handle)
    {
        try
        {
            if (handle.IsValid()) Addressables.Release(handle);
        }
        catch { }
    }

    private static bool IsAlive(UnityEngine.Object obj) => obj != null;

    // ── 程序化细皮革 / 古铜金框 / 按钮板 / 分割线 9-Slice 烘焙 ───────────────

    private static void BakeAllProceduralSprites()
    {
        const HideFlags persistFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset;

        // 1. 深暖棕微噪点皮革 9-slice 面板底（直用 Color.white 即呈深皮革质感）
        if (!IsAlive(_bakedLeatherGround))
        {
            Texture2D tex = BakeLeatherTexture(
                64, 10,
                centerColor: new Color(33f / 255f, 24f / 255f, 17f / 255f, 1f),
                edgeColor: new Color(21f / 255f, 15f / 255f, 11f / 255f, 1f),
                rimColor: new Color(68f / 255f, 50f / 255f, 30f / 255f, 0.55f),
                grainAmp: 0.045f,
                seed: 101);
            _bakedLeatherGround = CreatePersistentNineSlice(tex, 16, persistFlags, "BazaarSkin_LeatherGround");
        }

        // 2. 高明度可染色微噪点皮革 9-slice（供 ApplyLeatherPanel(tint) 与 NativeUguiFactory.CreateBox 使用）
        if (!IsAlive(_bakedLeatherTintable))
        {
            Texture2D tex = BakeLeatherTexture(
                64, 10,
                centerColor: new Color(0.99f, 0.98f, 0.96f, 1f),
                edgeColor: new Color(0.88f, 0.86f, 0.84f, 1f),
                rimColor: new Color(1.00f, 0.98f, 0.94f, 0.16f),
                grainAmp: 0.038f,
                seed: 202);
            _bakedLeatherTintable = CreatePersistentNineSlice(tex, 16, persistFlags, "BazaarSkin_LeatherTintable");
        }

        // 3. 高明度可染色微浮雕皮革按钮 9-slice（供 NativeUguiFactory.CreateButton / ApplyButtonColors 使用）
        if (!IsAlive(_bakedButtonTintable))
        {
            Texture2D tex = BakeBevelPlateTexture(
                64, 9,
                topColor: new Color(1.00f, 0.99f, 0.97f, 1f),
                midColor: new Color(0.94f, 0.92f, 0.90f, 1f),
                botColor: new Color(0.82f, 0.80f, 0.78f, 1f),
                rimTop: new Color(1.00f, 1.00f, 0.98f, 0.34f),
                rimBot: new Color(0.55f, 0.50f, 0.45f, 0.40f),
                grainAmp: 0.030f,
                seed: 303);
            _bakedButtonTintable = CreatePersistentNineSlice(tex, 14, persistFlags, "BazaarSkin_ButtonTintable");
        }

        // 4. 柔和古铜金属金框 9-slice（PanelFrameSprite 降级素材）
        if (!IsAlive(_bakedPanelFrame))
        {
            Texture2D tex = BakeMetallicFrameTexture(
                64, 10,
                outerShadow: new Color(12f / 255f, 8f / 255f, 5f / 255f, 0.92f),
                goldTop: new Color(224f / 255f, 178f / 255f, 92f / 255f, 0.96f),
                goldMid: new Color(168f / 255f, 126f / 255f, 58f / 255f, 0.94f),
                goldBot: new Color(114f / 255f, 82f / 255f, 36f / 255f, 0.92f),
                innerBevel: new Color(40f / 255f, 26f / 255f, 14f / 255f, 0.65f));
            _bakedPanelFrame = CreatePersistentNineSlice(tex, 16, persistFlags, "BazaarSkin_PanelFrame");
        }

        // 5. 暗棕皮革按钮板 9-slice（BrownPlateSprite 降级素材）
        if (!IsAlive(_bakedBrownPlate))
        {
            Texture2D tex = BakeBevelPlateTexture(
                64, 9,
                topColor: new Color(54f / 255f, 40f / 255f, 27f / 255f, 1f),
                midColor: new Color(40f / 255f, 29f / 255f, 20f / 255f, 1f),
                botColor: new Color(28f / 255f, 20f / 255f, 14f / 255f, 1f),
                rimTop: new Color(156f / 255f, 118f / 255f, 64f / 255f, 0.62f),
                rimBot: new Color(16f / 255f, 11f / 255f, 7f / 255f, 0.85f),
                grainAmp: 0.036f,
                seed: 404);
            _bakedBrownPlate = CreatePersistentNineSlice(tex, 14, persistFlags, "BazaarSkin_BrownPlate");
        }

        // 6. 选中态古铜亮边按钮板 9-slice
        if (!IsAlive(_bakedSelectedPlate))
        {
            Texture2D tex = BakeBevelPlateTexture(
                64, 9,
                topColor: new Color(96f / 255f, 73f / 255f, 39f / 255f, 1f),
                midColor: new Color(74f / 255f, 56f / 255f, 30f / 255f, 1f),
                botColor: new Color(52f / 255f, 38f / 255f, 20f / 255f, 1f),
                rimTop: new Color(230f / 255f, 182f / 255f, 86f / 255f, 0.88f),
                rimBot: new Color(98f / 255f, 68f / 255f, 28f / 255f, 0.85f),
                grainAmp: 0.032f,
                seed: 505);
            _bakedSelectedPlate = CreatePersistentNineSlice(tex, 14, persistFlags, "BazaarSkin_SelectedPlate");
        }

        // 7. 整屏唯一鎏金主按钮板 9-slice
        if (!IsAlive(_bakedPrimaryGoldPlate))
        {
            Texture2D tex = BakeBevelPlateTexture(
                64, 9,
                topColor: new Color(214f / 255f, 162f / 255f, 66f / 255f, 1f),
                midColor: new Color(166f / 255f, 118f / 255f, 40f / 255f, 1f),
                botColor: new Color(118f / 255f, 80f / 255f, 24f / 255f, 1f),
                rimTop: new Color(255f / 255f, 232f / 255f, 152f / 255f, 0.90f),
                rimBot: new Color(68f / 255f, 44f / 255f, 14f / 255f, 0.92f),
                grainAmp: 0.028f,
                seed: 606);
            _bakedPrimaryGoldPlate = CreatePersistentNineSlice(tex, 14, persistFlags, "BazaarSkin_PrimaryGoldPlate");
        }

        // 8. 深岩皮革板 9-slice（BluePlateSprite 降级素材）
        if (!IsAlive(_bakedBluePlate))
        {
            Texture2D tex = BakeBevelPlateTexture(
                64, 9,
                topColor: new Color(46f / 255f, 54f / 255f, 60f / 255f, 1f),
                midColor: new Color(33f / 255f, 39f / 255f, 44f / 255f, 1f),
                botColor: new Color(23f / 255f, 27f / 255f, 31f / 255f, 1f),
                rimTop: new Color(148f / 255f, 134f / 255f, 96f / 255f, 0.56f),
                rimBot: new Color(12f / 255f, 14f / 255f, 16f / 255f, 0.85f),
                grainAmp: 0.032f,
                seed: 707);
            _bakedBluePlate = CreatePersistentNineSlice(tex, 14, persistFlags, "BazaarSkin_BluePlate");
        }

        // 9. 柔和古铜金选中描边 9-slice（GoldEdgeSprite）
        if (!IsAlive(_bakedGoldEdge))
        {
            Texture2D tex = BakeGoldEdgeTexture(64, 10);
            _bakedGoldEdge = CreatePersistentNineSlice(tex, 14, persistFlags, "BazaarSkin_GoldEdge");
        }

        // 10. 两端渐隐古铜金装饰分割线（DividerSprite 降级素材）
        if (!IsAlive(_bakedDivider))
        {
            Texture2D tex = BakeDividerTexture(128, 8);
            RetainWrapper(tex);
            _bakedDivider = Sprite.Create(
                tex,
                new Rect(0f, 0f, 128f, 8f),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect,
                Vector4.zero);
            _bakedDivider.name = "BazaarSkin_Divider";
            _bakedDivider.hideFlags = persistFlags;
        }
    }

    private static Sprite CreatePersistentNineSlice(Texture2D tex, int border, HideFlags flags, string name)
    {
        RetainWrapper(tex);
        var sp = Sprite.Create(
            tex,
            new Rect(0f, 0f, tex.width, tex.height),
            new Vector2(0.5f, 0.5f),
            100f,
            0,
            SpriteMeshType.FullRect,
            new Vector4(border, border, border, border));
        sp.name = name;
        sp.hideFlags = flags;
        return sp;
    }

    private static float HashNoise(int x, int y, int seed)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263 + seed * 1442695041;
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= h >> 16;
            return ((h & 0xFFFF) / 32768f) - 1f; // [-1, +1]
        }
    }

    private static float LeatherGrain(int x, int y, int seed)
    {
        float fine = HashNoise(x, y, seed);
        float coarse = HashNoise(x >> 1, y >> 1, seed + 17);
        return fine * 0.55f + coarse * 0.45f;
    }

    private static float RoundedBoxSdf(float x, float y, int size, float radius)
    {
        float half = size * 0.5f;
        float innerHalf = half - radius;
        float px = Mathf.Abs((x + 0.5f) - half);
        float py = Mathf.Abs((y + 0.5f) - half);
        float qx = Mathf.Max(px - innerHalf, 0f);
        float qy = Mathf.Max(py - innerHalf, 0f);
        return Mathf.Sqrt(qx * qx + qy * qy) + Mathf.Min(Mathf.Max(px - innerHalf, py - innerHalf), 0f) - radius;
    }

    private static Texture2D BakeLeatherTexture(
        int size,
        float radius,
        Color centerColor,
        Color edgeColor,
        Color rimColor,
        float grainAmp,
        int seed)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };

        float half = size * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dist = RoundedBoxSdf(x, y, size, radius);
                float alpha = Mathf.Clamp01(0.5f - dist);
                if (alpha <= 0.001f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                float nx = ((x + 0.5f) - half) / half;
                float ny = ((y + 0.5f) - half) / half;
                float radial = Mathf.Clamp01(Mathf.Sqrt(nx * nx + ny * ny) * 0.88f);
                Color col = Color.Lerp(centerColor, edgeColor, radial);

                // 细皮革颗粒噪点
                float grain = 1f + LeatherGrain(x, y, seed) * grainAmp;
                col.r = Mathf.Clamp01(col.r * grain);
                col.g = Mathf.Clamp01(col.g * grain);
                col.b = Mathf.Clamp01(col.b * grain);

                // 1.5px 柔和内边缘倒角
                float inside = -dist;
                if (inside < 2.2f)
                {
                    float rimT = Mathf.Clamp01(1f - inside / 2.2f) * rimColor.a;
                    col.r = Mathf.Lerp(col.r, rimColor.r, rimT);
                    col.g = Mathf.Lerp(col.g, rimColor.g, rimT);
                    col.b = Mathf.Lerp(col.b, rimColor.b, rimT);
                }

                col.a = alpha;
                tex.SetPixel(x, y, col);
            }
        }

        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeBevelPlateTexture(
        int size,
        float radius,
        Color topColor,
        Color midColor,
        Color botColor,
        Color rimTop,
        Color rimBot,
        float grainAmp,
        int seed)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };

        for (int y = 0; y < size; y++)
        {
            float v = y / (float)(size - 1); // 0=bottom, 1=top
            Color grad = v >= 0.5f
                ? Color.Lerp(midColor, topColor, (v - 0.5f) * 2f)
                : Color.Lerp(botColor, midColor, v * 2f);

            for (int x = 0; x < size; x++)
            {
                float dist = RoundedBoxSdf(x, y, size, radius);
                float alpha = Mathf.Clamp01(0.5f - dist);
                if (alpha <= 0.001f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                float grain = 1f + LeatherGrain(x, y, seed) * grainAmp;
                Color col = new(
                    Mathf.Clamp01(grad.r * grain),
                    Mathf.Clamp01(grad.g * grain),
                    Mathf.Clamp01(grad.b * grain),
                    alpha);

                float inside = -dist;
                if (inside < 2.6f)
                {
                    Color rim = v >= 0.45f ? rimTop : rimBot;
                    float rimW = inside < 1.2f ? 0.9f : Mathf.Clamp01((2.6f - inside) / 1.4f) * 0.45f;
                    float mix = rimW * rim.a;
                    col.r = Mathf.Lerp(col.r, rim.r, mix);
                    col.g = Mathf.Lerp(col.g, rim.g, mix);
                    col.b = Mathf.Lerp(col.b, rim.b, mix);
                }

                tex.SetPixel(x, y, col);
            }
        }

        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeMetallicFrameTexture(
        int size,
        float radius,
        Color outerShadow,
        Color goldTop,
        Color goldMid,
        Color goldBot,
        Color innerBevel)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };

        for (int y = 0; y < size; y++)
        {
            float v = y / (float)(size - 1);
            Color gold = v >= 0.5f
                ? Color.Lerp(goldMid, goldTop, (v - 0.5f) * 2f)
                : Color.Lerp(goldBot, goldMid, v * 2f);

            for (int x = 0; x < size; x++)
            {
                float dist = RoundedBoxSdf(x, y, size, radius);
                float outerMask = Mathf.Clamp01(0.5f - dist);
                if (outerMask <= 0.001f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                float inside = -dist;
                if (inside > 5.0f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                Color col;
                if (inside < 1.0f)
                {
                    col = outerShadow;
                    col.a *= outerMask;
                }
                else if (inside < 3.2f)
                {
                    float shimmer = 1f + HashNoise(x, y, 808) * 0.035f;
                    float ridge = 1f - Mathf.Abs(inside - 2.0f) * 0.22f;
                    col = new Color(
                        Mathf.Clamp01(gold.r * shimmer * ridge),
                        Mathf.Clamp01(gold.g * shimmer * ridge),
                        Mathf.Clamp01(gold.b * shimmer * ridge),
                        gold.a);
                }
                else
                {
                    float fade = Mathf.Clamp01(1f - (inside - 3.2f) / 1.8f);
                    col = innerBevel;
                    col.a *= fade;
                }

                tex.SetPixel(x, y, col);
            }
        }

        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeGoldEdgeTexture(int size, float radius)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };

        Color edgeBright = new(246f / 255f, 204f / 255f, 108f / 255f, 1f);
        Color edgeGlow = new(219f / 255f, 168f / 255f, 76f / 255f, 1f);

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dist = RoundedBoxSdf(x, y, size, radius);
                float outerMask = Mathf.Clamp01(0.5f - dist);
                if (outerMask <= 0.001f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                float inside = -dist;
                if (inside > 7.0f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                if (inside <= 2.4f)
                {
                    float a = outerMask * 0.96f;
                    tex.SetPixel(x, y, new Color(edgeBright.r, edgeBright.g, edgeBright.b, a));
                }
                else
                {
                    float t = Mathf.Clamp01(1f - (inside - 2.4f) / 4.6f);
                    float glowA = t * t * 0.34f;
                    tex.SetPixel(x, y, new Color(edgeGlow.r, edgeGlow.g, edgeGlow.b, glowA));
                }
            }
        }

        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }

    private static Texture2D BakeDividerTexture(int width, int height)
    {
        var tex = new Texture2D(width, height, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave | HideFlags.DontUnloadUnusedAsset,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };

        float midX = (width - 1) * 0.5f;
        float midY = (height - 1) * 0.5f;

        for (int y = 0; y < height; y++)
        {
            float dy = Mathf.Abs(y - midY);
            for (int x = 0; x < width; x++)
            {
                float nx = Mathf.Abs(x - midX) / midX; // 0=center, 1=edge
                float horizFade = Mathf.SmoothStep(1f, 0f, nx);

                // 中央精致微菱形光点 + 细金线
                float diamondDist = (Mathf.Abs(x - midX) / 5.5f) + (dy / 2.2f);
                float diamond = Mathf.Clamp01(1f - diamondDist);
                float line = Mathf.Clamp01(1f - dy / 1.35f) * horizFade;
                float a = Mathf.Clamp01(Mathf.Max(line * 0.88f, diamond * 0.96f));

                if (a <= 0.002f)
                {
                    tex.SetPixel(x, y, Color.clear);
                    continue;
                }

                Color col = Color.Lerp(ColRuleGold, ColAccentGold, Mathf.Clamp01(diamond + (1f - nx) * 0.5f));
                tex.SetPixel(x, y, new Color(col.r, col.g, col.b, a));
            }
        }

        tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return tex;
    }
}
