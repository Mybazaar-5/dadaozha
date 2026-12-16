using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BazaarBattleService.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using HarmonyLib;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.Assets.Scripts.Core.Data.Tooltip;
using TheBazaar.Extensions;
using TheBazaar.Game.Cards;
using TheBazaar.Localization;
using TheBazaar.Managers;
using TheBazaar.Tooltips;
using TheBazaar.UI.Tooltips;
using TheBazaar.Utilities;
using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

public static partial class VanillaRuntimeHotpathPatches
{
    // ── 1. 战斗 50ms Tick：visibleCardGems 单一真相源（绝不污染 _cachedAttributes） + Cooldown 局部更新 ──
    private static AccessTools.FieldRef<CardGemGroupBase, Dictionary<ECardAttributeType, CardGemControllerBase>> s_gemGroupVisibleGemsField;
    private static Action<CardController> s_cardUpdateTooltipCooldownDelegate;

    [ThreadStatic]
    private static bool s_inCooldownAttributeTick;

    // ── 2. CardController.UpdateTooltip* 零监听早退委托字段 ────────────────────────
    private static AccessTools.FieldRef<CardController, Delegate> s_cardTooltipActiveEvtField;
    private static AccessTools.FieldRef<CardController, Delegate> s_cardTooltipPassiveEvtField;
    private static AccessTools.FieldRef<CardController, Delegate> s_cardTooltipAmmoEvtField;
    private static AccessTools.FieldRef<CardController, Delegate> s_cardTooltipCooldownEvtField;

    // ── 3. BazaarVFXManagerSO O(1) 索引与预排序缓存 ─────────────────────────────────
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionToProjectile>> s_vfxByActionField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionToTieredProjectile>> s_vfxTiersByActionField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionToCardAttribute>> s_vfxByCardAttrField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.DirectionalEffect>> s_vfxDirectionalField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.TransformVFX>> s_vfxTransformField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionOverrides>> s_vfxOverridesField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.EnchantCardFX>> s_vfxEnchantField;
    private static AccessTools.FieldRef<BazaarVFXManagerSO, AssetReference> s_vfxFallbackEnchantField;
    private static Func<AssetReference, Task<string>> s_addressableGetPrimaryKeyDelegate;
    private static readonly ConditionalWeakTable<BazaarVFXManagerSO, VfxLookupIndex> s_vfxIndexCache = new();
    private static readonly HashSet<ActionType> s_vfxIgnoredActionSet = new(BazaarVFXManagerSO.IgnoredActions);

    private sealed class VfxLookupIndex
    {
        public readonly Dictionary<ActionType, AssetReference> ByAction = new();
        public readonly Dictionary<ActionType, TieredVfxEntry> ByActionTiered = new();
        public readonly Dictionary<ActionType, CardAttrVfxEntry> ByActionAttr = new();
        public readonly Dictionary<EEnchantmentType, EnchantVfxEntry> ByEnchant = new();
        public readonly Dictionary<BazaarVFXManagerSO.CardDirection, DirVfxEntry> ByDirection = new();
        public readonly Dictionary<AssetReference, SizeVfxEntry> TransformByProjectile = new();
        public SizeVfxEntry FirstTransformLoop;
        public SizeVfxEntry FirstTransformEnd;
        public AssetReference FallbackEnchant;
        public readonly Dictionary<AssetReference, string> ResolvedPrimaryKeys = new();
    }

    private sealed class TieredVfxEntry
    {
        public BazaarVFXManagerSO.ActionToTieredProjectile.ProjectileWithTier[] SortedAsc;
        public AssetReference FirstFallback;
    }

    private sealed class CardAttrVfxEntry
    {
        public bool HasItems;
        public readonly Dictionary<ECardSize, AssetReference> BySize = new();
        public readonly Dictionary<int, AssetReference> BySizeTier = new();
        public AssetReference FirstFallback;
    }

    private sealed class EnchantVfxEntry
    {
        public readonly Dictionary<ECardSize, AssetReference> BySize = new();
    }

    private sealed class DirVfxEntry
    {
        public readonly Dictionary<int, AssetReference> BySizeTier = new();
        public AssetReference FirstFallback;
    }

    private sealed class SizeVfxEntry
    {
        public readonly Dictionary<ECardSize, AssetReference> BySize = new();
        public AssetReference FirstFallback;
    }

    // ── 4. Tooltip 管线（TagController / Positioning / Legend / AlphaRewriter / TMPTrueHeight / NestedTooltip） ──
    private static AccessTools.FieldRef<DesktopTooltipPositioningStrategy, List<UIPositioner.Side>> s_desktopAllowedSidesField;
    private static AccessTools.FieldRef<DesktopTooltipPositioningStrategy, Action<CardTooltipController>> s_desktopOnCompleteField;
    private static Func<DesktopTooltipPositioningStrategy, CardTooltipController, CardTooltipController, UIPositioner.Side, bool> s_desktopTryManualDelegate;
    private static Action<DesktopTooltipPositioningStrategy, CardTooltipController, CardTooltipController> s_desktopForceRightDelegate;
    private static readonly WaitForEndOfFrame s_waitForEndOfFrame = new();

    private static Action<CardTooltipData, List<LegendTooltip>> s_appendSocketLegendsDelegate;
    private static readonly Dictionary<LegendCacheKey, LegendTooltip[]> s_legendKeywordCache = new();
    private const int MaxLegendCacheEntries = 512;

    [ThreadStatic]
    private static int s_legendPreSocketCount;

    private readonly struct LegendCacheKey : IEquatable<LegendCacheKey>
    {
        public readonly Guid TemplateId;
        public readonly int Tier;
        public readonly int Enchantment;
        public readonly int MultiEnchantHash;
        public readonly bool UseNumberFont;
        public readonly bool KeywordLegend;
        public readonly int AttrPresenceHash;
        public readonly string LanguageCode;

        public LegendCacheKey(Guid templateId, int tier, int enchantment, int multiEnchantHash, bool useNumberFont, bool keywordLegend, int attrPresenceHash, string languageCode)
        {
            TemplateId = templateId;
            Tier = tier;
            Enchantment = enchantment;
            MultiEnchantHash = multiEnchantHash;
            UseNumberFont = useNumberFont;
            KeywordLegend = keywordLegend;
            AttrPresenceHash = attrPresenceHash;
            LanguageCode = languageCode ?? string.Empty;
        }

        public bool Equals(LegendCacheKey other) =>
            TemplateId == other.TemplateId
            && Tier == other.Tier
            && Enchantment == other.Enchantment
            && MultiEnchantHash == other.MultiEnchantHash
            && UseNumberFont == other.UseNumberFont
            && KeywordLegend == other.KeywordLegend
            && AttrPresenceHash == other.AttrPresenceHash
            && string.Equals(LanguageCode, other.LanguageCode, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is LegendCacheKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = TemplateId.GetHashCode();
                h = (h * 397) ^ Tier;
                h = (h * 397) ^ Enchantment;
                h = (h * 397) ^ MultiEnchantHash;
                h = (h * 397) ^ (UseNumberFont ? 1 : 0);
                h = (h * 397) ^ (KeywordLegend ? 2 : 0);
                h = (h * 397) ^ AttrPresenceHash;
                h = (h * 397) ^ (LanguageCode?.GetHashCode() ?? 0);
                return h;
            }
        }
    }

    private struct TmpTrueHeightCacheEntry
    {
        public string Text;
        public float FontSize;
        public float RectWidth;
        public int FontAssetId;
        public FontStyles FontStyle;
        public float CalculatedHeight;
    }

    private static AccessTools.FieldRef<TMPTrueHeight, TMP_Text> s_tmpTrueHeightTextField;
    private static AccessTools.FieldRef<TMPTrueHeight, float> s_tmpTrueHeightValField;
    private static readonly Dictionary<int, TmpTrueHeightCacheEntry> s_tmpHeightCache = new();
    private const int MaxTmpHeightCacheEntries = 512;

    private struct NestedMoveThrottleState
    {
        public Vector2 LastPos;
        public int LastFrame;
        public bool HasPos;
    }

    private static readonly ConditionalWeakTable<NestedTooltipService, NestedMoveThrottleStateBox> s_nestedMoveThrottle = new();

    private sealed class NestedMoveThrottleStateBox
    {
        public NestedMoveThrottleState State;
    }

    // ── 5. CardController / SubscriptionMonitor 悬停监听器泄漏根治 ───────────────────
    private static AccessTools.FieldRef<CardController, bool> s_cardWantsToShowTooltipsField;
    private static Action<CardController, bool> s_cardSetIsCursorOverCardDelegate;
    private static Action<CardController, PointerEventData> s_cardSelectWithEventDelegate;
    private static Action<CardController> s_cardOnTooltipUnblockedDelegate;
    private static object s_tooltipUnblockedEventInstance;
    private static Action<object, Action, MonoBehaviour> s_eventAddListenerDelegate;
    private static Action<object, Action> s_eventRemoveListenerDelegate;
    private static readonly Action s_globalTooltipUnblockedAction = OnGlobalTooltipUnblocked;
    private static readonly HashSet<CardController> s_tooltipUnblockedWaiters = new();
    private static readonly List<CardController> s_tooltipUnblockedDispatchBuf = new(16);

    // ── 6. 多附魔侧带即时主线程视图与 Tooltip 刷新委托 ───────────────────────────
    private static AccessTools.FieldRef<TooltipParentComponent, CardTooltipController> s_tpPrimaryTooltipField;
    private static AccessTools.FieldRef<TooltipParentComponent, CardTooltipController> s_tpSecondaryTooltipField;
    private static Action<CardTooltipController, CardTooltipData> s_tooltipApplyPreviewDelegate;
    private static Action<CardController> s_cardRefreshFullTooltipDelegate;

    private static void InstallCombatAndUiPatches()
    {
        // 1. 战斗 50ms Tick：visibleCardGems 单一真相源 Transpiler（Preloader 未生效时兜底）+ Cooldown 局部 Tooltip 更新
        s_gemGroupVisibleGemsField = TryBindFieldRef<CardGemGroupBase, Dictionary<ECardAttributeType, CardGemControllerBase>>("visibleCardGems");
        s_cardUpdateTooltipCooldownDelegate = TryBindMethodDelegate<Action<CardController>>(typeof(CardController), "UpdateTooltipCooldown", Type.EmptyTypes);

        MethodInfo onAttrChangedMi = AccessTools.Method(typeof(ItemController), "OnCardAttributeChanged", new[] { typeof(CardAttributeChangedEvent) });
        if (onAttrChangedMi != null)
        {
            if (!HasPreloaderFlag(PreloaderFlagItemAttrCache))
            {
                // 仅将 L586 的 GemController.InitializeGems() 替换为 InitializeGemsIfNeeded(gemCtrl, evt)
                // 严格不碰 _cachedAttributes，Lifesteal(0↔1) 双向放行，其余 7 种 Gem 以 visibleCardGems.ContainsKey 为单一真相源
                PatchMethodSafe(
                    onAttrChangedMi,
                    transpiler: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemOnCardAttributeChangedTranspiler)),
                    label: "Combat.ItemController.OnCardAttributeChanged(GemFilterFallback)");
            }

            if (s_cardUpdateTooltipCooldownDelegate != null)
            {
                // Cooldown 50ms Tick 悬停仅更新冷却进度条，不触发整卡文本重建（与 Preloader 完全正交兼容）
                PatchMethodSafe(
                    onAttrChangedMi,
                    prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemOnAttrCooldownFlagPrefix)),
                    postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemOnAttrCooldownFlagPostfix)),
                    label: "Combat.ItemController.OnCardAttributeChanged(CooldownScope)");

                PatchMethodSafe(
                    AccessTools.Method(typeof(CardController), "RefreshFullTooltip", Type.EmptyTypes),
                    prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardRefreshFullTooltipCooldownPrefix)),
                    label: "Combat.CardController.RefreshFullTooltip(CooldownLocalOnly)");
            }
        }

        // 2. CardController.UpdateTooltipActiveEffect/PassiveEffect/Ammo/Cooldown 零监听早退
        s_cardTooltipActiveEvtField = TryBindEventBackingField<CardController>("OnTooltipActiveEffectUpdated");
        s_cardTooltipPassiveEvtField = TryBindEventBackingField<CardController>("OnTooltipPassiveEffectUpdated");
        s_cardTooltipAmmoEvtField = TryBindEventBackingField<CardController>("OnTooltipAmmoUpdated");
        s_cardTooltipCooldownEvtField = TryBindEventBackingField<CardController>("OnTooltipCooldownUpdated");

        if (s_cardTooltipActiveEvtField != null)
            PatchMethodSafe(AccessTools.Method(typeof(CardController), "UpdateTooltipActiveEffect", Type.EmptyTypes), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardUpdateTooltipActivePrefix)), label: "Combat.CardController.UpdateTooltipActiveEffect");
        if (s_cardTooltipPassiveEvtField != null)
            PatchMethodSafe(AccessTools.Method(typeof(CardController), "UpdateTooltipPassiveEffect", Type.EmptyTypes), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardUpdateTooltipPassivePrefix)), label: "Combat.CardController.UpdateTooltipPassiveEffect");
        if (s_cardTooltipAmmoEvtField != null)
            PatchMethodSafe(AccessTools.Method(typeof(CardController), "UpdateTooltipAmmo", Type.EmptyTypes), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardUpdateTooltipAmmoPrefix)), label: "Combat.CardController.UpdateTooltipAmmo");
        if (s_cardTooltipCooldownEvtField != null)
            PatchMethodSafe(AccessTools.Method(typeof(CardController), "UpdateTooltipCooldown", Type.EmptyTypes), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardUpdateTooltipCooldownPrefix)), label: "Combat.CardController.UpdateTooltipCooldown");

        // 3. BazaarVFXManagerSO 12 个查表方法 O(1) 缓存
        s_vfxByActionField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionToProjectile>>("_projectilesByActionMap");
        s_vfxTiersByActionField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionToTieredProjectile>>("_projectileTiersByActionMap");
        s_vfxByCardAttrField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionToCardAttribute>>("_projectilesByCardAttributeMap");
        s_vfxDirectionalField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.DirectionalEffect>>("_directionalEffectsMap");
        s_vfxTransformField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.TransformVFX>>("_transformVFX");
        s_vfxOverridesField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.ActionOverrides>>("_actionOverrides");
        s_vfxEnchantField = TryBindFieldRef<BazaarVFXManagerSO, List<BazaarVFXManagerSO.EnchantCardFX>>("_combatEnchantVFX");
        s_vfxFallbackEnchantField = TryBindFieldRef<BazaarVFXManagerSO, AssetReference>("_fallbackCombatEnchantVFX");
        s_addressableGetPrimaryKeyDelegate = TryBindMethodDelegate<Func<AssetReference, Task<string>>>(
            typeof(AddressableUtility), "GetPrimaryKey", new[] { typeof(AssetReference) });

        if (s_vfxByActionField != null && s_vfxTiersByActionField != null && s_vfxByCardAttrField != null)
        {
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetVFX", new[] { typeof(ActionType) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetByActionPrefix)), label: "Vfx.GetVFX(ActionType)");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetVFX", new[] { typeof(ECardSize), typeof(ActionType) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetBySizeActionPrefix)), label: "Vfx.GetVFX(Size,Action)");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetVFX", new[] { typeof(ActionType), typeof(int) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetByActionTierPrefix)), label: "Vfx.GetVFX(Action,Tier)");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetVFX", new[] { typeof(ECardSize), typeof(ETier), typeof(ActionType) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetBySizeTierActionPrefix)), label: "Vfx.GetVFX(Size,Tier,Action)");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetCombatEnchantVFX", new[] { typeof(EEnchantmentType), typeof(ECardSize) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetCombatEnchantPrefix)), label: "Vfx.GetCombatEnchantVFX");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetDirectionalVFX", new[] { typeof(BazaarVFXManagerSO.CardDirection), typeof(ECardSize), typeof(ETier) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetDirectionalPrefix)), label: "Vfx.GetDirectionalVFX");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetTransformVFX", new[] { typeof(AssetReference), typeof(ECardSize) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetTransformPrefix)), label: "Vfx.GetTransformVFX");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetTransformLoopVFX", new[] { typeof(ECardSize) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetTransformLoopPrefix)), label: "Vfx.GetTransformLoopVFX(Size)");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetTransformEndVFX", new[] { typeof(ECardSize) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetTransformEndPrefix)), label: "Vfx.GetTransformEndVFX");
            PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "IsActionAttributeMapped", new[] { typeof(ActionType) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxIsActionAttrMappedPrefix)), label: "Vfx.IsActionAttributeMapped");
            if (s_addressableGetPrimaryKeyDelegate != null)
            {
                PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetActionOverrideVFX", new[] { typeof(ActionType), typeof(ECardSize), typeof(string) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetActionOverridePrefix)), label: "Vfx.GetActionOverrideVFX");
                PatchMethodSafe(AccessTools.Method(typeof(BazaarVFXManagerSO), "GetTransformLoopVFX", new[] { typeof(ECardSize), typeof(CardProjectileInfo) }), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VfxGetTransformLoopWithInfoPrefix)), label: "Vfx.GetTransformLoopVFX(Size,Info)");
            }
        }

        // 4. TooltipTagController.InitTooltipTag 异步状态机 Transpiler：移除循环内逐个标签 ForceRebuildLayout，保留末尾单次父级布局重建
        InstallTooltipTagInitTranspiler();

        // 5. DesktopTooltipPositioningStrategy.SecondaryPositioningCoroutine 去除全局 Canvas.ForceUpdateCanvases 与 WaitForSeconds 分配
        s_desktopAllowedSidesField = TryBindFieldRef<DesktopTooltipPositioningStrategy, List<UIPositioner.Side>>("ALLOWED_OVERFLOW_SIDES");
        s_desktopOnCompleteField = TryBindFieldRef<DesktopTooltipPositioningStrategy, Action<CardTooltipController>>("OnPositioningComplete");
        s_desktopTryManualDelegate = TryBindMethodDelegate<Func<DesktopTooltipPositioningStrategy, CardTooltipController, CardTooltipController, UIPositioner.Side, bool>>(
            typeof(DesktopTooltipPositioningStrategy), "TryManualPositioning", new[] { typeof(CardTooltipController), typeof(CardTooltipController), typeof(UIPositioner.Side) });
        s_desktopForceRightDelegate = TryBindMethodDelegate<Action<DesktopTooltipPositioningStrategy, CardTooltipController, CardTooltipController>>(
            typeof(DesktopTooltipPositioningStrategy), "ForceRightSidePositioning", new[] { typeof(CardTooltipController), typeof(CardTooltipController) });

        if (s_desktopAllowedSidesField != null && s_desktopTryManualDelegate != null && s_desktopForceRightDelegate != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(DesktopTooltipPositioningStrategy), "SecondaryPositioningCoroutine", new[] { typeof(CardTooltipController), typeof(CardTooltipController) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(DesktopSecondaryPositioningPrefix)),
                priority: Priority.LowerThanNormal,
                label: "UI.DesktopTooltipPositioningStrategy.SecondaryPositioningCoroutine");
        }

        // 6. CardTooltipData.GetLegendTooltips 池安全词条图例缓存（切语言/切场景自动失效）
        s_appendSocketLegendsDelegate = TryBindMethodDelegate<Action<CardTooltipData, List<LegendTooltip>>>(
            typeof(CardTooltipData), "AppendSocketEffectLegendTooltips", new[] { typeof(List<LegendTooltip>) });
        if (s_appendSocketLegendsDelegate != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(CardTooltipData), "AppendSocketEffectLegendTooltips", new[] { typeof(List<LegendTooltip>) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardTooltipRecordPreSocketCountPrefix)),
                label: "UI.CardTooltipData.AppendSocketEffectLegendTooltips.Marker");

            PatchMethodSafe(
                AccessTools.Method(typeof(CardTooltipData), "GetLegendTooltips", new[] { typeof(bool) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardTooltipGetLegendTooltipsPrefix)),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardTooltipGetLegendTooltipsPostfix)),
                label: "UI.CardTooltipData.GetLegendTooltips");

            LocalizationService.LocaleChanged -= OnLocaleChangedClearTooltipCaches;
            LocalizationService.LocaleChanged += OnLocaleChangedClearTooltipCaches;
        }

        // 7. AlphaRewriter.Rewrite 无 color 标签零正则早退
        PatchMethodSafe(
            AccessTools.Method(typeof(AlphaRewriter), "Rewrite", new[] { typeof(string), typeof(byte), typeof(byte) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(AlphaRewriterFastExitPrefix)),
            label: "UI.AlphaRewriter.Rewrite");

        // 8. TMPTrueHeight.CalculateLayoutInputVertical 同态跳过 ForceMeshUpdate
        s_tmpTrueHeightTextField = TryBindFieldRef<TMPTrueHeight, TMP_Text>("_tmpText");
        s_tmpTrueHeightValField = TryBindFieldRef<TMPTrueHeight, float>("_calculatedHeight");
        if (s_tmpTrueHeightTextField != null && s_tmpTrueHeightValField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(TMPTrueHeight), "CalculateLayoutInputVertical", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(TmpTrueHeightPrefix)),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(TmpTrueHeightPostfix)),
                label: "UI.TMPTrueHeight.CalculateLayoutInputVertical");
        }

        // 9. NestedTooltipService.OnPointerMove 微移节流
        PatchMethodSafe(
            AccessTools.Method(typeof(NestedTooltipService), "OnPointerMove", new[] { typeof(PointerEventData) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(NestedTooltipOnPointerMovePrefix)),
            label: "UI.NestedTooltipService.OnPointerMove");
        var resetNestedThrottle = AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(NestedTooltipResetThrottlePostfix));
        PatchMethodSafe(AccessTools.Method(typeof(NestedTooltipService), "Initialize", new[] { typeof(CardTooltipController), typeof(NestedTooltipController) }), postfix: resetNestedThrottle, label: "UI.NestedTooltipService.Initialize.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(NestedTooltipService), "OnPointerExit", new[] { typeof(PointerEventData) }), postfix: resetNestedThrottle, label: "UI.NestedTooltipService.OnPointerExit.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(NestedTooltipService), "HideNestedTooltip", Type.EmptyTypes), postfix: resetNestedThrottle, label: "UI.NestedTooltipService.HideNestedTooltip.Reset");

        // 10. BoardManager.SpawnCard O(1) 目标检查 Transpiler（彻底消除每次生成卡牌全表重建 CardToBoardTargetDictionary）
        InstallSpawnCardTranspiler();

        // 11. CardController.OnPointerEnter / SubscriptionMonitor 悬停泄漏根治
        InstallCardHoverSubscriptionLeakFix();

        // 12. 多附魔侧带实时补拉与活跃 Tooltip 轻量刷新（被动 Postfix，不触碰 layer3_parity_manifest 锁定类）
        s_tpPrimaryTooltipField = TryBindFieldRef<TooltipParentComponent, CardTooltipController>("_cardTooltipController");
        s_tpSecondaryTooltipField = TryBindFieldRef<TooltipParentComponent, CardTooltipController>("_secondaryCardTooltipController");
        s_tooltipApplyPreviewDelegate = TryBindMethodDelegate<Action<CardTooltipController, CardTooltipData>>(
            typeof(CardTooltipController), "ApplyPreviewTooltip", new[] { typeof(CardTooltipData) });
        s_cardRefreshFullTooltipDelegate = TryBindMethodDelegate<Action<CardController>>(
            typeof(CardController), "RefreshFullTooltip", Type.EmptyTypes);

        MethodInfo onCardEnchantedMi = AccessTools.Method(
            typeof(EnchantManager), "OnCardEnchanted", new[] { typeof(GameSimEventCardEnchanted) });
        if (onCardEnchantedMi != null)
        {
            PatchMethodSafe(
                onCardEnchantedMi,
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(EnchantManagerOnCardEnchantedPostfix)),
                label: "UI.EnchantManager.OnCardEnchanted.MultiEnchantSync");
        }
    }

    private static AccessTools.FieldRef<TInstance, Delegate> TryBindEventBackingField<TInstance>(string fieldName)
    {
        try
        {
            FieldInfo fi = AccessTools.Field(typeof(TInstance), fieldName);
            if (fi == null || !typeof(Delegate).IsAssignableFrom(fi.FieldType))
            {
                return null;
            }
            return AccessTools.FieldRefAccess<TInstance, Delegate>(fi);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 供外部词典热重载、Mod 内容刷新或语言切换后主动清空 Tooltip 图例与文本高度缓存。
    /// </summary>
    public static void InvalidateTooltipCaches()
    {
        s_legendKeywordCache.Clear();
        s_tmpHeightCache.Clear();
    }

    /// <summary>
    /// #355 漏洞 5 根治：多附魔侧带在主线程落地变更或返主大厅清空后，立即失效 Legend/TMP 高度缓存，
    /// 并对当前正在展示的主/副 CardTooltipController 与已悬停卡牌执行轻量就地重绘（零 Update 轮询）。
    /// </summary>
    public static void RefreshMultiEnchantmentViewsOnMainThread()
    {
        InvalidateTooltipCaches();

        try
        {
            TooltipParentComponent tp = Data.TooltipParentComponent;
            if (tp != null && s_tooltipApplyPreviewDelegate != null)
            {
                if (s_tpPrimaryTooltipField != null)
                {
                    TryRefreshLiveCardTooltipController(s_tpPrimaryTooltipField(tp));
                }
                if (s_tpSecondaryTooltipField != null)
                {
                    TryRefreshLiveCardTooltipController(s_tpSecondaryTooltipField(tp));
                }
            }

            if (s_cardRefreshFullTooltipDelegate != null && s_tooltipUnblockedWaiters.Count > 0)
            {
                foreach (CardController ctrl in s_tooltipUnblockedWaiters)
                {
                    if (ctrl != null && ctrl.CardData != null && ctrl.IsCursorOverCard)
                    {
                        s_cardRefreshFullTooltipDelegate(ctrl);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RefreshMultiEnchantmentViewsOnMainThread), ex);
        }
    }

    private static void TryRefreshLiveCardTooltipController(CardTooltipController ctrl)
    {
        if (ctrl == null || s_tooltipApplyPreviewDelegate == null) return;
        if (ctrl.gameObject == null || !ctrl.gameObject.activeInHierarchy || !ctrl.HasShown) return;
        if (ctrl.IsLegendTrayOnlyMode) return;
        if (ctrl.CurrentTooltipData is CardTooltipData td && td.CardInstance != null)
        {
            s_tooltipApplyPreviewDelegate(ctrl, td);
        }
    }

    private static void EnchantManagerOnCardEnchantedPostfix(GameSimEventCardEnchanted data)
    {
        try
        {
            global::BazaarLauncher.Core.ModContentSyncClient.Instance.NotifyCardEnchantedObserved(data?.InstanceId);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(EnchantManagerOnCardEnchantedPostfix), ex);
        }
    }

    private static void OnLocaleChangedClearTooltipCaches()
    {
        InvalidateTooltipCaches();
    }

    private static void ResetCombatAndUiTransientCaches()
    {
        InvalidateTooltipCaches();
        s_tooltipUnblockedWaiters.Clear();
        s_tooltipUnblockedDispatchBuf.Clear();
        EnsureGlobalTooltipUnblockedListenerRegistered();
    }

    private static void CleanupCombatAndUiState()
    {
        try
        {
            LocalizationService.LocaleChanged -= OnLocaleChangedClearTooltipCaches;
        }
        catch
        {
            // 忽略退订异常
        }
        try
        {
            if (s_tooltipUnblockedEventInstance != null && s_eventRemoveListenerDelegate != null)
            {
                s_eventRemoveListenerDelegate(s_tooltipUnblockedEventInstance, s_globalTooltipUnblockedAction);
            }
        }
        catch
        {
            // 忽略退订异常
        }
        s_legendKeywordCache.Clear();
        s_tmpHeightCache.Clear();
        s_tooltipUnblockedWaiters.Clear();
        s_tooltipUnblockedDispatchBuf.Clear();
        s_tooltipUnblockedEventInstance = null;
        s_eventAddListenerDelegate = null;
        s_eventRemoveListenerDelegate = null;
    }

    // ── 1. 战斗 50ms Tick 优化实现 ──────────────────────────────────────────────────

    /// <summary>0=非Gem属性跳过；1=7种数值Gem按 visibleCardGems 去重；2=Lifesteal始终放行以完整保留0↔1红紫变色。</summary>
    private static int GetGemAttributeKind(ECardAttributeType attr)
    {
        return attr switch
        {
            ECardAttributeType.BurnApplyAmount
            or ECardAttributeType.PoisonApplyAmount
            or ECardAttributeType.DamageAmount
            or ECardAttributeType.HealAmount
            or ECardAttributeType.JoyApplyAmount
            or ECardAttributeType.ShieldApplyAmount
            or ECardAttributeType.RegenApplyAmount => 1,
            ECardAttributeType.Lifesteal => 2,
            _ => 0,
        };
    }

    private static void InitializeGemsIfNeeded(CardGemGroupController gemCtrl, bool ignoreTimescale, CardAttributeChangedEvent evt)
    {
        if (gemCtrl == null || evt == null) return;
        ECardAttributeType attr = evt.Update.AttributeType;
        int kind = GetGemAttributeKind(attr);
        if (kind == 0)
        {
            return;
        }

        if (kind == 1 && s_gemGroupVisibleGemsField != null)
        {
            Dictionary<ECardAttributeType, CardGemControllerBase> visible = s_gemGroupVisibleGemsField(gemCtrl);
            if (visible != null && visible.ContainsKey(attr))
            {
                return;
            }
        }

        gemCtrl.InitializeGems(ignoreTimescale);
    }

    private static IEnumerable<CodeInstruction> ItemOnCardAttributeChangedTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        // 原版 CardGemGroupBase/CardGemGroupController.InitializeGems 签名为 void InitializeGems(bool ignoreTimescale = false)
        MethodInfo initGemsCtrlMi = AccessTools.Method(typeof(CardGemGroupController), nameof(CardGemGroupController.InitializeGems), new[] { typeof(bool) });
        MethodInfo initGemsBaseMi = AccessTools.Method(typeof(CardGemGroupBase), nameof(CardGemGroupBase.InitializeGems), new[] { typeof(bool) });
        MethodInfo helperMi = AccessTools.Method(
            typeof(VanillaRuntimeHotpathPatches),
            nameof(InitializeGemsIfNeeded),
            new[] { typeof(CardGemGroupController), typeof(bool), typeof(CardAttributeChangedEvent) });
        var list = new List<CodeInstruction>(instructions);
        if ((initGemsCtrlMi == null && initGemsBaseMi == null) || helperMi == null)
        {
            return list;
        }

        for (int i = 0; i < list.Count; i++)
        {
            if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                && list[i].operand is MethodInfo mi
                && (Equals(mi, initGemsCtrlMi) || Equals(mi, initGemsBaseMi)))
            {
                // 调用前栈顶为 [gemCtrl, bool ignoreTimescale]；原地改 ldarg.1 追加 evt -> [gemCtrl, bool, evt] 后调 static helper，100% 栈平衡
                list[i].opcode = OpCodes.Ldarg_1;
                list[i].operand = null;
                list.Insert(i + 1, new CodeInstruction(OpCodes.Call, helperMi));
                break;
            }
        }

        return list;
    }

    private static void ItemOnAttrCooldownFlagPrefix(CardAttributeChangedEvent evt)
    {
        if (evt != null && evt.Update.AttributeType == ECardAttributeType.Cooldown)
        {
            s_inCooldownAttributeTick = true;
        }
    }

    private static void ItemOnAttrCooldownFlagPostfix()
    {
        s_inCooldownAttributeTick = false;
    }

    private static bool CardRefreshFullTooltipCooldownPrefix(CardController __instance)
    {
        if (!s_inCooldownAttributeTick || __instance == null)
        {
            return true;
        }

        s_cardUpdateTooltipCooldownDelegate?.Invoke(__instance);
        return false;
    }

    // ── 2. CardController.UpdateTooltip* 零监听早退实现 ─────────────────────────────

    private static bool CardUpdateTooltipActivePrefix(CardController __instance) =>
        __instance == null || s_cardTooltipActiveEvtField(__instance) != null;

    private static bool CardUpdateTooltipPassivePrefix(CardController __instance) =>
        __instance == null || s_cardTooltipPassiveEvtField(__instance) != null;

    private static bool CardUpdateTooltipAmmoPrefix(CardController __instance) =>
        __instance == null || s_cardTooltipAmmoEvtField(__instance) != null;

    private static bool CardUpdateTooltipCooldownPrefix(CardController __instance) =>
        __instance == null || s_cardTooltipCooldownEvtField(__instance) != null;

    // ── 3. BazaarVFXManagerSO O(1) 缓存实现 ─────────────────────────────────────────

    private static int PackSizeTier(ECardSize size, ETier tier) => (((int)size) << 16) | ((int)tier & 0xFFFF);

    private static VfxLookupIndex GetOrBuildVfxIndex(BazaarVFXManagerSO so)
    {
        if (s_vfxIndexCache.TryGetValue(so, out VfxLookupIndex idx))
        {
            return idx;
        }

        idx = new VfxLookupIndex();
        if (s_vfxFallbackEnchantField != null)
        {
            idx.FallbackEnchant = s_vfxFallbackEnchantField(so);
        }

        var byAction = s_vfxByActionField(so);
        if (byAction != null)
        {
            for (int i = 0; i < byAction.Count; i++)
            {
                var e = byAction[i];
                if (e != null && !idx.ByAction.ContainsKey(e.ActionType))
                {
                    idx.ByAction[e.ActionType] = e.Projectile;
                }
            }
        }

        var tiered = s_vfxTiersByActionField(so);
        if (tiered != null)
        {
            for (int i = 0; i < tiered.Count; i++)
            {
                var e = tiered[i];
                if (e == null || e.Items == null || e.Items.Count == 0 || idx.ByActionTiered.ContainsKey(e.ActionType)) continue;
                int itemCount = e.Items.Count;
                var indexed = new (BazaarVFXManagerSO.ActionToTieredProjectile.ProjectileWithTier Item, int Index)[itemCount];
                for (int j = 0; j < itemCount; j++)
                {
                    indexed[j] = (e.Items[j], j);
                }
                // 稳定排序（同 TierValue 保留原列表下标次序，与原版 LINQ OrderBy 100% 稳定等价）
                Array.Sort(indexed, static (a, b) =>
                {
                    int cmp = a.Item.TierValue.CompareTo(b.Item.TierValue);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });
                var sorted = new BazaarVFXManagerSO.ActionToTieredProjectile.ProjectileWithTier[itemCount];
                for (int j = 0; j < itemCount; j++)
                {
                    sorted[j] = indexed[j].Item;
                }
                idx.ByActionTiered[e.ActionType] = new TieredVfxEntry
                {
                    SortedAsc = sorted,
                    FirstFallback = e.Items[0].Projectile,
                };
            }
        }

        var byAttr = s_vfxByCardAttrField(so);
        if (byAttr != null)
        {
            for (int i = 0; i < byAttr.Count; i++)
            {
                var e = byAttr[i];
                if (e == null || idx.ByActionAttr.ContainsKey(e.ActionType)) continue;
                var group = new CardAttrVfxEntry();
                if (e.Items != null && e.Items.Count > 0)
                {
                    group.HasItems = true;
                    group.FirstFallback = e.Items[0].Projectile;
                    for (int j = 0; j < e.Items.Count; j++)
                    {
                        var it = e.Items[j];
                        if (it == null) continue;
                        if (!group.BySize.ContainsKey(it.Size)) group.BySize[it.Size] = it.Projectile;
                        int key = PackSizeTier(it.Size, it.Tier);
                        if (!group.BySizeTier.ContainsKey(key)) group.BySizeTier[key] = it.Projectile;
                    }
                }
                idx.ByActionAttr[e.ActionType] = group;
            }
        }

        var enchants = s_vfxEnchantField?.Invoke(so);
        if (enchants != null)
        {
            for (int i = 0; i < enchants.Count; i++)
            {
                var e = enchants[i];
                if (e == null || e.Items == null || e.Items.Count == 0 || idx.ByEnchant.ContainsKey(e.EnchantmentType)) continue;
                var group = new EnchantVfxEntry();
                for (int j = 0; j < e.Items.Count; j++)
                {
                    var it = e.Items[j];
                    if (it != null && !group.BySize.ContainsKey(it.Size)) group.BySize[it.Size] = it.Projectile;
                }
                idx.ByEnchant[e.EnchantmentType] = group;
            }
        }

        var dirs = s_vfxDirectionalField?.Invoke(so);
        if (dirs != null)
        {
            for (int i = 0; i < dirs.Count; i++)
            {
                var e = dirs[i];
                if (e == null || e.Items == null || e.Items.Count == 0 || idx.ByDirection.ContainsKey(e.Direction)) continue;
                var group = new DirVfxEntry { FirstFallback = e.Items[0].Projectile };
                for (int j = 0; j < e.Items.Count; j++)
                {
                    var it = e.Items[j];
                    if (it == null) continue;
                    int key = PackSizeTier(it.Size, it.Tier);
                    if (!group.BySizeTier.ContainsKey(key)) group.BySizeTier[key] = it.Projectile;
                }
                idx.ByDirection[e.Direction] = group;
            }
        }

        var transforms = s_vfxTransformField?.Invoke(so);
        if (transforms != null)
        {
            for (int i = 0; i < transforms.Count; i++)
            {
                var t = transforms[i];
                if (t == null) continue;
                SizeVfxEntry loopEntry = BuildSizeEntry(t.LoopVFX);
                if (i == 0)
                {
                    idx.FirstTransformLoop = loopEntry;
                    idx.FirstTransformEnd = BuildSizeEntry(t.EndVFX);
                }
                if (t.Projectile != null && !idx.TransformByProjectile.ContainsKey(t.Projectile))
                {
                    idx.TransformByProjectile[t.Projectile] = loopEntry;
                }
            }
        }

        s_vfxIndexCache.Add(so, idx);
        return idx;
    }

    private static SizeVfxEntry BuildSizeEntry(List<BazaarVFXManagerSO.CardAttributeToProjectile> items)
    {
        if (items == null || items.Count == 0) return null;
        var entry = new SizeVfxEntry { FirstFallback = items[0].Projectile };
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it != null && !entry.BySize.ContainsKey(it.Size))
            {
                entry.BySize[it.Size] = it.Projectile;
            }
        }
        return entry;
    }

    private static bool VfxGetByActionPrefix(BazaarVFXManagerSO __instance, ActionType action, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (idx.ByAction.TryGetValue(action, out AssetReference proj))
        {
            __result = proj;
            return false;
        }
        if (!s_vfxIgnoredActionSet.Contains(action))
        {
            AppLogger.LogWarning($"No projectile found for {action} in BazaarVFXManagerSO", preciseTime: true);
        }
        __result = null;
        return false;
    }

    private static bool VfxGetBySizeActionPrefix(BazaarVFXManagerSO __instance, ECardSize size, ActionType action, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (!idx.ByActionAttr.TryGetValue(action, out CardAttrVfxEntry entry) || !entry.HasItems)
        {
            __result = null;
            return false;
        }
        __result = entry.BySize.TryGetValue(size, out AssetReference hit) ? (hit ?? entry.FirstFallback) : entry.FirstFallback;
        return false;
    }

    private static bool VfxGetByActionTierPrefix(BazaarVFXManagerSO __instance, ActionType action, int tierValue, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (!idx.ByActionTiered.TryGetValue(action, out TieredVfxEntry entry) || entry.SortedAsc == null || entry.SortedAsc.Length == 0)
        {
            __result = null;
            return false;
        }

        AssetReference best = null;
        var arr = entry.SortedAsc;
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i].TierValue > tierValue) break;
            best = arr[i].Projectile;
        }
        __result = best ?? entry.FirstFallback;
        return false;
    }

    private static bool VfxGetBySizeTierActionPrefix(BazaarVFXManagerSO __instance, ECardSize size, ETier tier, ActionType action, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (!idx.ByActionAttr.TryGetValue(action, out CardAttrVfxEntry entry) || !entry.HasItems)
        {
            __result = null;
            return false;
        }
        __result = entry.BySizeTier.TryGetValue(PackSizeTier(size, tier), out AssetReference hit) ? (hit ?? entry.FirstFallback) : entry.FirstFallback;
        return false;
    }

    private static bool VfxGetCombatEnchantPrefix(BazaarVFXManagerSO __instance, EEnchantmentType enchantmentType, ECardSize size, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (!idx.ByEnchant.TryGetValue(enchantmentType, out EnchantVfxEntry entry))
        {
            __result = null;
            return false;
        }
        __result = entry.BySize.TryGetValue(size, out AssetReference hit) ? (hit ?? idx.FallbackEnchant) : idx.FallbackEnchant;
        return false;
    }

    private static bool VfxGetDirectionalPrefix(BazaarVFXManagerSO __instance, BazaarVFXManagerSO.CardDirection direction, ECardSize size, ETier tier, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (!idx.ByDirection.TryGetValue(direction, out DirVfxEntry entry))
        {
            __result = null;
            return false;
        }
        __result = entry.BySizeTier.TryGetValue(PackSizeTier(size, tier), out AssetReference hit) ? (hit ?? entry.FirstFallback) : entry.FirstFallback;
        return false;
    }

    private static bool VfxGetTransformPrefix(BazaarVFXManagerSO __instance, AssetReference projectile, ECardSize size, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        if (projectile == null || !idx.TransformByProjectile.TryGetValue(projectile, out SizeVfxEntry entry) || entry == null)
        {
            __result = null;
            return false;
        }
        __result = entry.BySize.TryGetValue(size, out AssetReference hit) ? (hit ?? entry.FirstFallback) : entry.FirstFallback;
        return false;
    }

    private static bool VfxGetTransformLoopPrefix(BazaarVFXManagerSO __instance, ECardSize size, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        SizeVfxEntry entry = idx.FirstTransformLoop;
        __result = entry == null ? null : (entry.BySize.TryGetValue(size, out AssetReference hit) ? (hit ?? entry.FirstFallback) : entry.FirstFallback);
        return false;
    }

    private static bool VfxGetTransformEndPrefix(BazaarVFXManagerSO __instance, ECardSize size, ref AssetReference __result)
    {
        if (__instance == null) return true;
        VfxLookupIndex idx = GetOrBuildVfxIndex(__instance);
        SizeVfxEntry entry = idx.FirstTransformEnd;
        __result = entry == null ? null : (entry.BySize.TryGetValue(size, out AssetReference hit) ? (hit ?? entry.FirstFallback) : entry.FirstFallback);
        return false;
    }

    private static bool VfxIsActionAttrMappedPrefix(BazaarVFXManagerSO __instance, ActionType actionType, ref bool __result)
    {
        if (__instance == null) return true;
        __result = GetOrBuildVfxIndex(__instance).ByActionAttr.ContainsKey(actionType);
        return false;
    }

    private static bool VfxGetActionOverridePrefix(BazaarVFXManagerSO __instance, ActionType action, ECardSize size, string vfxOverride, ref Task<AssetReference> __result)
    {
        if (__instance == null || s_vfxOverridesField == null) return true;
        __result = VfxGetActionOverrideAsync(__instance, action, size, vfxOverride);
        return false;
    }

    private static async Task<AssetReference> VfxGetActionOverrideAsync(BazaarVFXManagerSO so, ActionType action, ECardSize size, string vfxOverride)
    {
        var overrides = s_vfxOverridesField(so);
        if (overrides == null || overrides.Count == 0) return null;
        VfxLookupIndex idx = GetOrBuildVfxIndex(so);

        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            if (ov == null || ov.ActionType != action || ov.Projectile == null) continue;
            string pk = await GetCachedPrimaryKeyAsync(idx, ov.Projectile);
            if (pk != vfxOverride) continue;
            if (ov.Items == null || ov.Items.Count == 0) return null;
            for (int j = 0; j < ov.Items.Count; j++)
            {
                if (ov.Items[j].Size == size) return ov.Items[j].Projectile ?? ov.Items[0].Projectile;
            }
            return ov.Items[0].Projectile;
        }
        return null;
    }

    private static bool VfxGetTransformLoopWithInfoPrefix(BazaarVFXManagerSO __instance, ECardSize size, CardProjectileInfo projectileInfo, ref Task<AssetReference> __result)
    {
        if (__instance == null || s_vfxTransformField == null || projectileInfo == null) return true;
        __result = VfxGetTransformLoopWithInfoAsync(__instance, size, projectileInfo);
        return false;
    }

    private static async Task<AssetReference> VfxGetTransformLoopWithInfoAsync(BazaarVFXManagerSO so, ECardSize size, CardProjectileInfo info)
    {
        var list = s_vfxTransformField(so);
        if (list == null || list.Count == 0) return null;
        VfxLookupIndex idx = GetOrBuildVfxIndex(so);
        string overrideKey = info.VFXOverrideKey;

        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t == null || t.Projectile == null) continue;
            string pk = await GetCachedPrimaryKeyAsync(idx, t.Projectile);
            if (pk != overrideKey) continue;
            if (t.LoopVFX == null || t.LoopVFX.Count == 0) continue;
            for (int j = 0; j < t.LoopVFX.Count; j++)
            {
                if (t.LoopVFX[j].Size == size) return t.LoopVFX[j].Projectile;
            }
            return t.LoopVFX[0].Projectile;
        }
        return null;
    }

    private static async Task<string> GetCachedPrimaryKeyAsync(VfxLookupIndex idx, AssetReference proj)
    {
        if (idx.ResolvedPrimaryKeys.TryGetValue(proj, out string cached))
        {
            return cached;
        }
        string pk = await s_addressableGetPrimaryKeyDelegate(proj);
        idx.ResolvedPrimaryKeys[proj] = pk;
        return pk;
    }

    // ── 4. TooltipTagController.InitTooltipTag 单次布局重建 Transpiler ──────────────

    private static void InstallTooltipTagInitTranspiler()
    {
        MethodInfo initMi = AccessTools.Method(
            typeof(TooltipTagController),
            nameof(TooltipTagController.InitTooltipTag),
            new[] { typeof(string), typeof(ECardType), typeof(List<string>), typeof(Sprite) });
        if (initMi == null) return;

        AsyncStateMachineAttribute attr = initMi.GetCustomAttribute<AsyncStateMachineAttribute>();
        MethodInfo moveNext = attr?.StateMachineType?.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance);
        if (moveNext == null) return;

        PatchMethodSafe(
            moveNext,
            transpiler: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(TooltipTagInitMoveNextTranspiler)),
            label: "UI.TooltipTagController.InitTooltipTag.MoveNext(SingleRebuild)");
    }

    private static IEnumerable<CodeInstruction> TooltipTagInitMoveNextTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        // 原版 InitTooltipTag 存在两处 ForceRebuildLayout(RectTransform)：第 1 处在 for 循环体内，第 2 处在函数末尾汇总。
        // 仅当精确找到 >= 2 处调用时才将第 1 处（循环内）替换为 Pop（丢弃栈顶 RectTransform），完整保留末尾汇总重建。
        int firstIdx = -1;
        int callCount = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if ((list[i].opcode == OpCodes.Call || list[i].opcode == OpCodes.Callvirt)
                && list[i].operand is MethodInfo mi
                && mi.IsStatic
                && string.Equals(mi.Name, "ForceRebuildLayout", StringComparison.Ordinal)
                && mi.GetParameters().Length == 1)
            {
                if (firstIdx < 0) firstIdx = i;
                callCount++;
            }
        }

        if (callCount >= 2 && firstIdx >= 0)
        {
            list[firstIdx].opcode = OpCodes.Pop;
            list[firstIdx].operand = null;
        }

        return list;
    }

    // ── 5. DesktopTooltipPositioningStrategy 消除全局 Canvas.ForceUpdateCanvases ────

    private static bool DesktopSecondaryPositioningPrefix(
        DesktopTooltipPositioningStrategy __instance,
        CardTooltipController controller,
        CardTooltipController primary,
        ref IEnumerator __result)
    {
        try
        {
            if (__instance == null) return true;
            __result = DesktopSecondaryPositioningFast(__instance, controller, primary);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(DesktopSecondaryPositioningPrefix), ex);
            return true;
        }
    }

    private static IEnumerator DesktopSecondaryPositioningFast(
        DesktopTooltipPositioningStrategy strategy,
        CardTooltipController controller,
        CardTooltipController primary)
    {
        if (controller == null || primary == null || controller.IsPositioningSecondaryTooltip)
        {
            yield break;
        }

        controller.SetPositioningSecondaryTooltip(isPositioning: true);
        try
        {
            yield return s_waitForEndOfFrame;
            if (controller == null || primary == null || !primary.gameObject.activeInHierarchy)
            {
                yield break;
            }

            // 仅对主/副两个局部 RectTransform 执行布局重建，移除全场景 Canvas.ForceUpdateCanvases()
            if (primary.PositioningRectTransform != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(primary.PositioningRectTransform);
            }
            if (controller.PositioningRectTransform != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(controller.PositioningRectTransform);
            }

            // 用单帧 yield return null 替代 new WaitForSeconds(0.01f) 堆分配与 10ms+ 人为等待
            yield return null;
            if (controller == null || primary == null || !primary.gameObject.activeInHierarchy)
            {
                yield break;
            }

            List<UIPositioner.Side> preferredSides = primary.IsOnPlayerBoard()
                ? controller.PreferredSideOrderPlayerBoard
                : controller.PreferredSideOrderNonPlayerBoard;
            List<UIPositioner.Side> allowedOverflow = s_desktopAllowedSidesField(strategy);

            UIPositioner.Side side = UIPositioner.PositionRectRelativeToAnother(
                controller.PositioningRectTransform,
                primary.PositioningRectTransform,
                controller.RootCanvasComponent,
                controller.SecondaryTooltipPositioningMargin,
                preferredSides,
                allowedOverflow);

            if (side != UIPositioner.Side.None)
            {
                controller.SetPositioningSide(side);
            }
            else
            {
                bool positioned = false;
                if (preferredSides != null)
                {
                    for (int i = 0; i < preferredSides.Count; i++)
                    {
                        UIPositioner.Side candidate = preferredSides[i];
                        if (s_desktopTryManualDelegate(strategy, controller, primary, candidate))
                        {
                            side = candidate;
                            positioned = true;
                            break;
                        }
                    }
                }

                if (!positioned)
                {
                    s_desktopForceRightDelegate(strategy, controller, primary);
                    side = UIPositioner.Side.Right;
                }
            }

            if (primary.SecondaryTooltipAnimator != null)
            {
                primary.SecondaryTooltipAnimator.ShowArrowsWithLayoutWait(side);
            }

            s_desktopOnCompleteField?.Invoke(strategy)?.Invoke(controller);
        }
        finally
        {
            if (controller != null)
            {
                controller.SetPositioningSecondaryTooltip(isPositioning: false);
            }
        }
    }

    // ── 6. CardTooltipData.GetLegendTooltips 池安全缓存实现 ─────────────────────────

    private static void CardTooltipRecordPreSocketCountPrefix(List<LegendTooltip> legendTooltips)
    {
        s_legendPreSocketCount = legendTooltips?.Count ?? 0;
    }

    /// <summary>
    /// 顺序无关属性签名：覆盖全部已存在键（含 0 值键）、非零态、Multicast>1 与 QuestCompletedCount/Quest_1..12 精确进度。
    /// </summary>
    private static int ComputeLegendAttrPresenceHash(Card card)
    {
        if (card?.Attributes == null || card.Attributes.Count == 0) return 0;
        unchecked
        {
            uint xorMix = 0u;
            uint sumMix = 0u;
            int count = 0;
            foreach (KeyValuePair<ECardAttributeType, int> kv in card.Attributes)
            {
                int keyInt = (int)kv.Key;
                int val = kv.Value;
                int stateTag;
                if (kv.Key == ECardAttributeType.QuestCompletedCount
                    || (keyInt >= (int)ECardAttributeType.Quest_1 && keyInt <= (int)ECardAttributeType.Quest_12))
                {
                    // 任务完成计数与各任务子进度直接纳入精确数值
                    stateTag = (val * 16777619) ^ 0x5A3C;
                }
                else if (kv.Key == ECardAttributeType.Multicast)
                {
                    stateTag = val > 1 ? 3 : (val != 0 ? 2 : 1);
                }
                else
                {
                    stateTag = val != 0 ? 2 : 1;
                }

                uint entry = (uint)((keyInt + 1) * 73856093) ^ (uint)(stateTag * 19349663);
                // SplitMix 混洗确保不同键异或/累加不互相抵消且完全与 Dictionary 遍历顺序无关
                entry ^= entry >> 16;
                entry *= 0x85EBCA6Bu;
                entry ^= entry >> 13;
                xorMix ^= entry;
                sumMix += entry;
                count++;
            }
            return (int)(xorMix ^ (sumMix * 0x9E3779B9u) ^ (uint)(count * 2654435761u));
        }
    }

    private static LegendCacheKey BuildLegendCacheKey(CardTooltipData data, bool useNumberFont)
    {
        Card card = data.CardInstance;
        int enchant = -1;
        if (card is ItemCard item && item.Enchantment.HasValue)
        {
            enchant = (int)item.Enchantment.Value;
        }
        int multiEnchantHash = 0;
        if (global::BazaarLauncher.Core.ModContentSyncClient.HasAnyMultiEnchantments
            && card.InstanceId != null
            && global::BazaarLauncher.Core.ModContentSyncClient.TryGetMultiEnchantment(card.InstanceId.ToString(), out var me)
            && me != null)
        {
            unchecked
            {
                int mh = 17;
                if (me.All != null && me.All.Length > 0)
                {
                    mh = (mh * 31) ^ me.All.Length;
                    for (int i = 0; i < me.All.Length; i++)
                        mh = (mh * 397) ^ (me.All[i]?.GetHashCode() ?? 0);
                }
                if (!string.IsNullOrEmpty(me.TitlePrefixRich))
                {
                    mh = (mh * 397) ^ me.TitlePrefixRich.GetHashCode();
                }
                if (me.ExtraLinesZh != null && me.ExtraLinesZh.Length > 0)
                {
                    mh = (mh * 31) ^ me.ExtraLinesZh.Length;
                    for (int i = 0; i < me.ExtraLinesZh.Length; i++)
                        mh = (mh * 397) ^ (me.ExtraLinesZh[i]?.GetHashCode() ?? 0);
                }
                multiEnchantHash = mh;
            }
        }

        return new LegendCacheKey(
            card.TemplateId,
            (int)card.Tier,
            enchant,
            multiEnchantHash,
            useNumberFont,
            PlayerPreferences.Data != null && PlayerPreferences.Data.KeywordLegend,
            ComputeLegendAttrPresenceHash(card),
            PlayerPreferences.Data?.LanguageCode);
    }

    private static bool CardTooltipGetLegendTooltipsPrefix(
        CardTooltipData __instance,
        bool useNumberFont,
        ref List<LegendTooltip> __result,
        out (LegendCacheKey Key, bool ShouldStore) __state)
    {
        __state = default;
        try
        {
            if (__instance == null || __instance.CardInstance == null) return true;

            // 历史图鉴合成预览卡 O(1) 隔离直通：跳过 s_legendKeywordCache 防止跨历史版本命中陈旧 20.3 关键词图例
            if (Historical.HistoricalPreviewRegistry.IsMarked(__instance)
                || Historical.HistoricalPreviewRegistry.IsMarked(__instance.CardInstance))
            {
                return true;
            }

            LegendCacheKey key = BuildLegendCacheKey(__instance, useNumberFont);
            if (s_legendKeywordCache.TryGetValue(key, out LegendTooltip[] cached))
            {
                // 严格从对象池借出新 List 拷贝，确保调用方 ReturnLegendTooltips 绝不污染缓存
                List<LegendTooltip> pooled = TooltipPools.GetLegendTooltips();
                for (int i = 0; i < cached.Length; i++)
                {
                    pooled.Add(cached[i]);
                }

                // 动态地块 SocketEffect 图例每次实时附加，永不陈旧
                s_appendSocketLegendsDelegate(__instance, pooled);
                __result = pooled;
                return false;
            }

            s_legendPreSocketCount = -1;
            __state = (key, true);
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardTooltipGetLegendTooltipsPrefix), ex);
            return true;
        }
    }

    private static void CardTooltipGetLegendTooltipsPostfix(
        List<LegendTooltip> __result,
        (LegendCacheKey Key, bool ShouldStore) __state)
    {
        if (!__state.ShouldStore || __result == null) return;
        try
        {
            int keywordCount = s_legendPreSocketCount >= 0 && s_legendPreSocketCount <= __result.Count
                ? s_legendPreSocketCount
                : __result.Count;

            if (s_legendKeywordCache.Count >= MaxLegendCacheEntries)
            {
                s_legendKeywordCache.Clear();
            }

            LegendTooltip[] snap = keywordCount == 0
                ? Array.Empty<LegendTooltip>()
                : new LegendTooltip[keywordCount];
            for (int i = 0; i < keywordCount; i++)
            {
                snap[i] = __result[i];
            }
            s_legendKeywordCache[__state.Key] = snap;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardTooltipGetLegendTooltipsPostfix), ex);
        }
    }

    // ── 7. AlphaRewriter.Rewrite 无 color 标签零正则早退 ───────────────────────────

    private static bool AlphaRewriterFastExitPrefix(string s, ref string __result)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOf("color", StringComparison.OrdinalIgnoreCase) < 0)
        {
            __result = s;
            return false;
        }
        return true;
    }

    // ── 8. TMPTrueHeight 缓存避免重复 ForceMeshUpdate ───────────────────────────────

    private static bool TmpTrueHeightPrefix(TMPTrueHeight __instance, out (int Id, bool Store) __state)
    {
        __state = default;
        try
        {
            if (__instance == null) return true;
            TMP_Text tmp = s_tmpTrueHeightTextField(__instance);
            if (tmp == null) return false;

            int id = __instance.GetInstanceID();
            string text = tmp.text;
            float fontSize = tmp.fontSize;
            float rectWidth = tmp.rectTransform != null ? tmp.rectTransform.rect.width : 0f;
            int fontAssetId = tmp.font != null ? tmp.font.GetInstanceID() : 0;
            FontStyles style = tmp.fontStyle;

            if (!tmp.havePropertiesChanged
                && s_tmpHeightCache.TryGetValue(id, out TmpTrueHeightCacheEntry prev)
                && string.Equals(prev.Text, text, StringComparison.Ordinal)
                && Mathf.Abs(prev.FontSize - fontSize) < 0.001f
                && Mathf.Abs(prev.RectWidth - rectWidth) < 0.05f
                && prev.FontAssetId == fontAssetId
                && prev.FontStyle == style)
            {
                s_tmpTrueHeightValField(__instance) = prev.CalculatedHeight;
                return false;
            }

            __state = (id, true);
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TmpTrueHeightPrefix), ex);
            return true;
        }
    }

    private static void TmpTrueHeightPostfix(TMPTrueHeight __instance, (int Id, bool Store) __state)
    {
        if (!__state.Store || __instance == null) return;
        try
        {
            TMP_Text tmp = s_tmpTrueHeightTextField(__instance);
            if (tmp == null) return;

            if (s_tmpHeightCache.Count >= MaxTmpHeightCacheEntries)
            {
                s_tmpHeightCache.Clear();
            }

            s_tmpHeightCache[__state.Id] = new TmpTrueHeightCacheEntry
            {
                Text = tmp.text,
                FontSize = tmp.fontSize,
                RectWidth = tmp.rectTransform != null ? tmp.rectTransform.rect.width : 0f,
                FontAssetId = tmp.font != null ? tmp.font.GetInstanceID() : 0,
                FontStyle = tmp.fontStyle,
                CalculatedHeight = s_tmpTrueHeightValField(__instance),
            };
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TmpTrueHeightPostfix), ex);
        }
    }

    // ── 9. NestedTooltipService.OnPointerMove 节流 ──────────────────────────────────

    private static bool NestedTooltipOnPointerMovePrefix(NestedTooltipService __instance, PointerEventData eventData)
    {
        try
        {
            if (__instance == null || eventData == null) return true;
            NestedMoveThrottleStateBox box = s_nestedMoveThrottle.GetOrCreateValue(__instance);
            int frame = Time.frameCount;
            Vector2 pos = eventData.position;

            if (box.State.HasPos
                && (frame - box.State.LastFrame) < 2
                && (pos - box.State.LastPos).sqrMagnitude < 4f)
            {
                return false;
            }

            box.State.LastPos = pos;
            box.State.LastFrame = frame;
            box.State.HasPos = true;
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(NestedTooltipOnPointerMovePrefix), ex);
            return true;
        }
    }

    private static void NestedTooltipResetThrottlePostfix(NestedTooltipService __instance)
    {
        if (__instance != null && s_nestedMoveThrottle.TryGetValue(__instance, out NestedMoveThrottleStateBox box))
        {
            box.State.HasPos = false;
        }
    }

    // ── 10. BoardManager.SpawnCard O(1) 目标检查 Transpiler ─────────────────────────

    private static void InstallSpawnCardTranspiler()
    {
        MethodInfo spawnCard = AccessTools.Method(typeof(BoardManager), "SpawnCard");
        if (spawnCard == null) return;

        AsyncStateMachineAttribute attr = spawnCard.GetCustomAttribute<AsyncStateMachineAttribute>();
        MethodInfo moveNext = attr?.StateMachineType?.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance);
        if (moveNext == null) return;

        PatchMethodSafe(
            moveNext,
            transpiler: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardSpawnCardMoveNextTranspiler)),
            label: "Board.SpawnCard.MoveNext(O1BoardTargetCheck)");
    }

    private static bool HasBoardTargetForCardFast(BoardManager board, Card card)
    {
        if (board == null || card == null || Data.CardAndSkillLookup == null || Data.CardControllerToBoardTarget == null)
        {
            return false;
        }
        CardController ctrl = Data.CardAndSkillLookup.GetCardController(card);
        return ctrl != null && Data.CardControllerToBoardTarget.ContainsKey(ctrl);
    }

    private static IEnumerable<CodeInstruction> BoardSpawnCardMoveNextTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo dictMethod = AccessTools.Method(typeof(BoardManager), nameof(BoardManager.CardToBoardTargetDictionary), Type.EmptyTypes);
        MethodInfo containsKeyMethod = AccessTools.Method(typeof(Dictionary<Card, EBoardTargets>), nameof(Dictionary<Card, EBoardTargets>.ContainsKey), new[] { typeof(Card) });
        MethodInfo fastHelper = AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HasBoardTargetForCardFast), new[] { typeof(BoardManager), typeof(Card) });

        var list = new List<CodeInstruction>(instructions);
        if (dictMethod == null || containsKeyMethod == null || fastHelper == null)
        {
            return list;
        }

        // 查找模式: call/callvirt BoardManager.CardToBoardTargetDictionary() -> (1~2条加载 card 指令) -> callvirt Dictionary.ContainsKey(Card)
        for (int i = 0; i < list.Count - 2; i++)
        {
            if ((list[i].opcode == OpCodes.Call || list[i].opcode == OpCodes.Callvirt)
                && Equals(list[i].operand, dictMethod))
            {
                for (int k = i + 1; k <= Math.Min(i + 4, list.Count - 1); k++)
                {
                    if ((list[k].opcode == OpCodes.Call || list[k].opcode == OpCodes.Callvirt)
                        && Equals(list[k].operand, containsKeyMethod))
                    {
                        // 保留栈顶 BoardManager 实例（去掉 CardToBoardTargetDictionary 调用），保留加载 card 指令，把 ContainsKey 替换为 static HasBoardTargetForCardFast(BoardManager, Card)
                        list[i].opcode = OpCodes.Nop;
                        list[i].operand = null;
                        list[k].opcode = OpCodes.Call;
                        list[k].operand = fastHelper;
                        break;
                    }
                }
            }
        }

        return list;
    }

    // ── 11. CardController.OnPointerEnter / SubscriptionMonitor 悬停泄漏根治 ─────────

    private static void InstallCardHoverSubscriptionLeakFix()
    {
        s_cardWantsToShowTooltipsField = TryBindFieldRef<CardController, bool>("_wantsToShowTooltips");
        s_cardSetIsCursorOverCardDelegate = TryBindMethodDelegate<Action<CardController, bool>>(
            typeof(CardController), "set_IsCursorOverCard", new[] { typeof(bool) });
        s_cardSelectWithEventDelegate = TryBindMethodDelegate<Action<CardController, PointerEventData>>(
            typeof(CardController), "Select", new[] { typeof(PointerEventData) });
        s_cardOnTooltipUnblockedDelegate = TryBindMethodDelegate<Action<CardController>>(
            typeof(CardController), "OnTooltipUnblocked", Type.EmptyTypes);

        Type eventsType = AccessTools.TypeByName("TheBazaar.Events");
        FieldInfo tooltipUnblockedField = eventsType?.GetField("TooltipUnblocked", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        s_tooltipUnblockedEventInstance = tooltipUnblockedField?.GetValue(null);

        // 直接使用非泛型 sealed Events.Event.AddListener(Action, subscriber: null) 与 RemoveListener(Action)
        // 严禁挂钩泛型基类 Events.Event<object>.Trigger（Mono 泛型共享会拦截战斗中所有 Event<T>.Trigger！）
        Type sealedEventType = s_tooltipUnblockedEventInstance?.GetType();
        MethodInfo addMi = sealedEventType?.GetMethod("AddListener", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Action), typeof(MonoBehaviour) }, null);
        MethodInfo removeMi = sealedEventType?.GetMethod("RemoveListener", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Action) }, null);
        MethodInfo removeAllMi = sealedEventType?.GetMethod("RemoveAllListeners", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);

        if (s_cardWantsToShowTooltipsField == null
            || s_cardSetIsCursorOverCardDelegate == null
            || s_cardSelectWithEventDelegate == null
            || s_cardOnTooltipUnblockedDelegate == null
            || s_tooltipUnblockedEventInstance == null
            || addMi == null
            || removeMi == null)
        {
            return;
        }

        s_eventAddListenerDelegate = (inst, act, sub) => addMi.Invoke(inst, new object[] { act, sub });
        s_eventRemoveListenerDelegate = (inst, act) => removeMi.Invoke(inst, new object[] { act });

        // 仅在 Install 时注册 1 次（subscriber: null，零 SubscriptionMonitor 泄漏，零热路径 Trigger 拦截开销）
        EnsureGlobalTooltipUnblockedListenerRegistered();

        PatchMethodSafe(
            AccessTools.Method(typeof(CardController), "OnPointerEnter", new[] { typeof(PointerEventData) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardOnPointerEnterNoLeakPrefix)),
            label: "Leak.CardController.OnPointerEnter");

        PatchMethodSafe(
            AccessTools.Method(typeof(CardController), "OnPointerExit", new[] { typeof(PointerEventData) }),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardUnregisterTooltipWaiterPostfix)),
            label: "Leak.CardController.OnPointerExit");

        PatchMethodSafe(
            AccessTools.Method(typeof(CardController), "OnDisable", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardOnDisableCleanupPostfix)),
            label: "Leak.CardController.OnDisable");

        // 非泛型 sealed Events.Event.RemoveAllListeners（冷路径）保活重注册
        if (removeAllMi != null && removeAllMi.DeclaringType == sealedEventType)
        {
            PatchMethodSafe(
                removeAllMi,
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(SealedEventRemoveAllListenersPostfix)),
                label: "Leak.Events.Event.RemoveAllListeners.KeepAlive");
        }
    }

    private static void EnsureGlobalTooltipUnblockedListenerRegistered()
    {
        if (!s_installed && s_harmony == null) return;
        if (s_tooltipUnblockedEventInstance == null || s_eventAddListenerDelegate == null) return;
        try
        {
            // Events.Event.AddListener 内部以 _wrappers.ContainsKey(action) 幂等去重
            s_eventAddListenerDelegate(s_tooltipUnblockedEventInstance, s_globalTooltipUnblockedAction, null);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(EnsureGlobalTooltipUnblockedListenerRegistered), ex);
        }
    }

    private static void SealedEventRemoveAllListenersPostfix(object __instance)
    {
        if (ReferenceEquals(__instance, s_tooltipUnblockedEventInstance))
        {
            EnsureGlobalTooltipUnblockedListenerRegistered();
        }
    }

    private static bool CardOnPointerEnterNoLeakPrefix(CardController __instance, PointerEventData data)
    {
        try
        {
            if (__instance == null) return true;
            // 不再每次悬停调用 Events.TooltipUnblocked.AddListener(OnTooltipUnblocked, this) 造成闭包装箱与 SubscriptionMonitor 永久累积
            s_tooltipUnblockedWaiters.Add(__instance);
            s_cardSetIsCursorOverCardDelegate(__instance, true);
            s_cardWantsToShowTooltipsField(__instance) = true;
            s_cardSelectWithEventDelegate(__instance, data);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardOnPointerEnterNoLeakPrefix), ex);
            return true;
        }
    }

    private static void CardUnregisterTooltipWaiterPostfix(CardController __instance)
    {
        if (__instance != null)
        {
            // 原版 OnPointerExit 刻意保留 _cardState 交由 CheckForDeselect 判外部点击归零，
            // 严禁在触控抬手触发的 OnPointerExit 路径清零 _cardState（否则首点抬手即失选、永远点不进事件/升级选项）。
            s_tooltipUnblockedWaiters.Remove(__instance);
        }
    }

    private static void CardOnDisableCleanupPostfix(CardController __instance)
    {
        if (__instance != null)
        {
            s_tooltipUnblockedWaiters.Remove(__instance);
            BazaarLauncher.Core.ClientLifecycleTruth.ReconcileCardPreviewStateOnExitOrDisable(__instance, forceReset: true);
        }
    }

    private static void OnGlobalTooltipUnblocked()
    {
        if (s_tooltipUnblockedWaiters.Count == 0)
        {
            return;
        }

        try
        {
            s_tooltipUnblockedDispatchBuf.Clear();
            foreach (CardController c in s_tooltipUnblockedWaiters)
            {
                if (c != null)
                {
                    s_tooltipUnblockedDispatchBuf.Add(c);
                }
            }

            // 清除已销毁的悬空引用
            if (s_tooltipUnblockedDispatchBuf.Count != s_tooltipUnblockedWaiters.Count)
            {
                s_tooltipUnblockedWaiters.Clear();
                for (int i = 0; i < s_tooltipUnblockedDispatchBuf.Count; i++)
                {
                    s_tooltipUnblockedWaiters.Add(s_tooltipUnblockedDispatchBuf[i]);
                }
            }

            for (int i = 0; i < s_tooltipUnblockedDispatchBuf.Count; i++)
            {
                CardController card = s_tooltipUnblockedDispatchBuf[i];
                if (card != null)
                {
                    s_cardOnTooltipUnblockedDelegate(card);
                }
            }
            s_tooltipUnblockedDispatchBuf.Clear();
        }
        catch (Exception ex)
        {
            s_tooltipUnblockedDispatchBuf.Clear();
            LogHookErrorThrottled(nameof(OnGlobalTooltipUnblocked), ex);
        }
    }
}
