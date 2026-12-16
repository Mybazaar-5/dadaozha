using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using BazaarBattleService.Models;
using BazaarGameClient.Domain.Hints;
using BazaarGameClient.Domain.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Enchantments;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Effect.Actions;
using BazaarGameShared.Domain.Effect.AuraActions;
using BazaarGameShared.Domain.Effect.Trigger;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Targeting;
using DG.Tweening;
using HarmonyLib;
using Scripts.Gameplay.Environment.Board.Hint.CardHint;
using Scripts.UI.Tweens;
using TheBazaar;
using TheBazaar.UI.Tooltips;
using TheBazaar.Utilities;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace BazaarLauncher.Modules;

public static partial class VanillaRuntimeHotpathPatches
{
    // ── 拖拽与提示热路径：一次性绑定的非公开成员访问器（热路径 0 反射） ──────────────
    private static AccessTools.FieldRef<ItemController, Collider[]> s_itemCollidersField;
    private static AccessTools.FieldRef<ItemController, bool> s_itemHoveringStorageField;
    private static AccessTools.FieldRef<ItemController, ItemMovementSettings> s_itemMovementSettingsField;
    private static AccessTools.FieldRef<ItemController, Vector3> s_itemPositionOffsetField;
    private static AccessTools.FieldRef<ItemController, float> s_itemCardTiltAngleField;
    private static AccessTools.FieldRef<ItemController, float> s_itemCardTiltSpeedField;
    private static Func<ItemController, bool> s_itemCanPreviewMoveDelegate;
    private static Func<ItemController, Vector3, bool> s_itemPreviewMoveDelegate;
    private static Func<CardController, Vector3> s_cardGetDestinationOffsetDelegate;
    private static Func<CardController, Vector3> s_cardGetTooltipOffsetDelegate;
    private static AccessTools.FieldRef<CardController, Camera> s_cardMainCameraField;
    private static AccessTools.FieldRef<BoardManager, Dictionary<InstanceId, Hint>> s_boardHintHighlightsField;
    private static AccessTools.FieldRef<TooltipLockProgressFollower, GameObject> s_lockProgressObjField;
    private static AccessTools.FieldRef<MouseMover, RectTransform> s_mouseMoverMainRectField;
    private static AccessTools.FieldRef<MouseMover, RectTransform> s_mouseMoverRectField;
    private static AccessTools.FieldRef<MouseMover, bool> s_mouseMoverActiveField;
    private static AccessTools.FieldRef<CardHintInfo, Vector3> s_cardHintZoomScaleField;
    private static AccessTools.FieldRef<ClockHintInfo, CanvasGroup> s_clockHintCanvasGroupField;
    private static AccessTools.FieldRef<ClockHintInfo, RectTransform> s_clockHintRectField;
    private static AccessTools.FieldRef<ClockHintInfo, Vector3> s_clockHintZoomScaleField;
    private static AccessTools.FieldRef<ClockHintInfo, bool> s_clockHintFadingInField;
    private static AccessTools.FieldRef<ClockHintInfo, bool> s_clockHintFadingOutField;

    // ── 拖拽物理 / 槽位复用缓冲区（仅主线程使用，0 堆分配） ────────────────────────
    private static readonly List<ItemSocketController> s_dragValidSocketsBuf = new(16);
    private static readonly EContainerSocketId[][] s_socketArrayPoolByLen = InitSocketArrayPool();
    private static readonly int s_maxContainerSocketId = Enum.GetValues(typeof(EContainerSocketId)).Length - 1;
    private static readonly Vector3[] s_hintCornersBuf = new Vector3[4];
    private static readonly WaitForSeconds s_waitPointOneSec = new(0.1f);

    // ── 拖拽 Hint / Hover 状态去重缓存（Preloader 缺失时的零反射回退） ───────────────
    private static int s_lastDragHintItemId;
    private static int s_lastDragHintBoardSection = -1;
    private static int s_lastDragHintSection = -1;
    private static int s_lastDragHintSocket = int.MinValue;

    private static int s_lastDragHoverItemId;
    private static int s_lastDragHoverSection = -1;
    private static ulong s_lastDragHoverMask;
    private static int s_lastDragHoverCount = -1;
    private static bool s_lastSellZoneHovered;

    private static readonly HashSet<int> s_hoverDisplacedFallback = new();

    // ── HighlightCards 复用缓冲区（主线程，0 LINQ 分配） ───────────────────────────
    private static readonly HashSet<InstanceId> s_highlightIncomingIds = new();
    private static readonly List<Card> s_highlightToRemove = new(16);
    private static readonly HashSet<int> s_optimizedSkillProxyIds = new();

    // ── ListHintsOptimized 线程安全复用缓冲（支持重入回退，主线程与测试线程均安全） ───
    private static readonly Hint[] s_emptyHintArray = Array.Empty<Hint>();

    [ThreadStatic]
    private static HintScratch s_hintScratch;

    private sealed class HintScratch
    {
        public bool InUse;
        public readonly HashSet<ICard> Seen = new();
        public readonly List<TCardAbility> MyAbilities = new(16);
        public readonly List<TCardAura> CardAuras = new(8);
        public readonly List<TCardAbility> CardAbilities = new(16);
        public readonly List<Card> AllCardsList = new(64);
    }

    private static EContainerSocketId[][] InitSocketArrayPool()
    {
        var arr = new EContainerSocketId[16][];
        arr[0] = Array.Empty<EContainerSocketId>();
        for (int i = 1; i < arr.Length; i++)
        {
            arr[i] = new EContainerSocketId[i];
        }
        return arr;
    }

    private static void InstallDragAndHintPatches()
    {
        // 1. 一次性绑定私有字段与方法委托
        s_itemCollidersField = TryBindFieldRef<ItemController, Collider[]>("colliders");
        s_itemHoveringStorageField = TryBindFieldRef<ItemController, bool>("hoveringStorage");
        s_itemMovementSettingsField = TryBindFieldRef<ItemController, ItemMovementSettings>("movementSettings");
        s_itemPositionOffsetField = TryBindFieldRef<ItemController, Vector3>("positionOffset");
        s_itemCardTiltAngleField = TryBindFieldRef<ItemController, float>("CardTiltAngle");
        s_itemCardTiltSpeedField = TryBindFieldRef<ItemController, float>("CardTiltSpeed");
        s_itemCanPreviewMoveDelegate = TryBindMethodDelegate<Func<ItemController, bool>>(typeof(ItemController), "CanPreviewMove", Type.EmptyTypes);
        s_itemPreviewMoveDelegate = TryBindMethodDelegate<Func<ItemController, Vector3, bool>>(typeof(ItemController), "PreviewMove", new[] { typeof(Vector3) });
        s_cardGetDestinationOffsetDelegate = TryBindMethodDelegate<Func<CardController, Vector3>>(typeof(CardController), "GetDestinationOffset", Type.EmptyTypes);
        s_cardGetTooltipOffsetDelegate = TryBindMethodDelegate<Func<CardController, Vector3>>(typeof(CardController), "get_TooltipOffset", Type.EmptyTypes);
        s_cardMainCameraField = TryBindFieldRef<CardController, Camera>("mainCamera");
        s_boardHintHighlightsField = TryBindFieldRef<BoardManager, Dictionary<InstanceId, Hint>>("_hintHighlights");
        s_lockProgressObjField = TryBindFieldRef<TooltipLockProgressFollower, GameObject>("lockProgressObject");
        s_mouseMoverMainRectField = TryBindFieldRef<MouseMover, RectTransform>("mainRect");
        s_mouseMoverRectField = TryBindFieldRef<MouseMover, RectTransform>("rect");
        s_mouseMoverActiveField = TryBindFieldRef<MouseMover, bool>("active");
        s_cardHintZoomScaleField = TryBindFieldRef<CardHintInfo, Vector3>("ZoomScale");
        s_clockHintCanvasGroupField = TryBindFieldRef<ClockHintInfo, CanvasGroup>("TextHintCanvasGroup");
        s_clockHintRectField = TryBindFieldRef<ClockHintInfo, RectTransform>("rectTransform");
        s_clockHintZoomScaleField = TryBindFieldRef<ClockHintInfo, Vector3>("ZoomScale");
        s_clockHintFadingInField = TryBindFieldRef<ClockHintInfo, bool>("isFadingIn");
        s_clockHintFadingOutField = TryBindFieldRef<ClockHintInfo, bool>("isFadingOut");

        // 2. ItemController.PreviewMove / OnDrag / 生命周期缓存复位
        // PreviewMove 设为 Priority.LowerThanNormal，确保 CompatAuditPatch.PedestalAndHints 先记录 _activeDraggingItem 与微位移短路
        if (s_itemCollidersField != null
            && s_itemHoveringStorageField != null
            && s_itemMovementSettingsField != null
            && s_itemCanPreviewMoveDelegate != null
            && s_cardGetDestinationOffsetDelegate != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(ItemController), "PreviewMove", new[] { typeof(Vector3) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemPreviewMovePrefix)),
                priority: Priority.LowerThanNormal,
                label: "Drag.ItemController.PreviewMove");
        }

        if (s_itemMovementSettingsField != null
            && s_itemPositionOffsetField != null
            && s_itemCanPreviewMoveDelegate != null
            && s_itemPreviewMoveDelegate != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(ItemController), "OnDrag", new[] { typeof(PointerEventData) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemOnDragPrefix)),
                label: "Drag.ItemController.OnDrag");
        }

        var resetHintPostfix = AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ResetDragCachesForTargetPostfix));
        PatchMethodSafe(AccessTools.Method(typeof(ItemController), "BeginMove", new[] { typeof(PointerEventData) }), postfix: resetHintPostfix, label: "Drag.ItemController.BeginMove.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(ItemController), "FinishMove", new[] { typeof(bool) }), postfix: resetHintPostfix, label: "Drag.ItemController.FinishMove.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(ItemController), "CancelDragFromSystemTransition", Type.EmptyTypes), postfix: resetHintPostfix, label: "Drag.ItemController.CancelDrag.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(CardController), "HideCardHints", Type.EmptyTypes), postfix: resetHintPostfix, label: "Drag.CardController.HideCardHints.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(BoardManager), "ClearCardHighlights", Type.EmptyTypes), postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardClearCardHighlightsResetPostfix)), label: "Drag.BoardManager.ClearCardHighlights.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(BoardManager), nameof(BoardManager.SetSellZoneHovered), new[] { typeof(bool) }), postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardSetSellZoneHoveredResetHintPostfix)), label: "Drag.BoardManager.SetSellZoneHovered.ResetHint");

        var itemOnDisable = AccessTools.Method(typeof(ItemController), "OnDisable", Type.EmptyTypes);
        if (itemOnDisable != null)
        {
            PatchMethodSafe(itemOnDisable, postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemOnDisablePostfix)), label: "Drag.ItemController.OnDisable.Reset");
        }
        var itemCleanup = AccessTools.Method(typeof(ItemController), "Cleanup", Type.EmptyTypes);
        if (itemCleanup != null)
        {
            PatchMethodSafe(itemCleanup, postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemOnDisablePostfix)), label: "Drag.ItemController.Cleanup.Reset");
        }

        // 3. BoardManager.HandleCardHovers / ResetAllHovers（LowerThanNormal 兼容 PerfOptimizerModule 旧前缀并彻底取代原版体）
        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "HandleCardHovers", new[] { typeof(ItemController), typeof(EContainerSocketId[]), typeof(BazaarBoard.ESections) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardHandleCardHoversPrefix)),
            priority: Priority.LowerThanNormal,
            label: "Drag.BoardManager.HandleCardHovers");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), "ResetAllHovers", new[] { typeof(ItemController) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardResetAllHoversPrefix)),
            priority: Priority.LowerThanNormal,
            label: "Drag.BoardManager.ResetAllHovers");

        // 4. HintService.ListHints & CardController.ShowCardHint 零 LINQ 重写（严格 Priority.LowerThanNormal，保证 CompatAuditPatch Prefix/Postfix 完整执行）
        PatchMethodSafe(
            AccessTools.Method(typeof(HintService), "ListHints", new[] { typeof(Card), typeof(IEnumerable<Card>), typeof(Run), typeof(EContainerSocketId?), typeof(EInventorySection?) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HintServiceListHintsPrefix)),
            priority: Priority.LowerThanNormal,
            label: "Hint.HintService.ListHints");

        PatchMethodSafe(
            AccessTools.Method(typeof(CardController), "ShowCardHint", new[] { typeof(EContainerSocketId?), typeof(BazaarBoard.ESections) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardControllerShowCardHintPrefix)),
            priority: Priority.LowerThanNormal,
            label: "Hint.CardController.ShowCardHint");

        // 5. BoardManager.HighlightCards 零 LINQ 重写
        if (s_boardHintHighlightsField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(BoardManager), "HighlightCards", new[] { typeof(List<Hint>), typeof(Card) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardHighlightCardsPrefix)),
                label: "Hint.BoardManager.HighlightCards");
        }

        // 6. Camera.main & LayerMask 高频点消除
        if (s_itemCardTiltAngleField != null && s_itemCardTiltSpeedField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(ItemController), "HandleTilt", new[] { typeof(PointerEventData) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemHandleTiltPrefix)),
                label: "Cam.ItemController.HandleTilt");
        }

        if (s_cardMainCameraField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(CardController), "HoverMove", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardHoverMovePrefix)),
                label: "Cam.CardController.HoverMove");
        }

        if (s_lockProgressObjField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(TooltipLockProgressFollower), "Update", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(TooltipLockProgressFollowerUpdatePrefix)),
                label: "Cam.TooltipLockProgressFollower.Update");
        }

        if (s_mouseMoverMainRectField != null && s_mouseMoverRectField != null && s_mouseMoverActiveField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(MouseMover), "Update", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(MouseMoverUpdatePrefix)),
                label: "Cam.MouseMover.Update");
        }

        if (s_cardHintZoomScaleField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(CardHintInfo), "FadeInTooltip", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardHintFadeInTooltipPrefix)),
                label: "Cam.CardHintInfo.FadeInTooltip");
        }

        if (s_clockHintCanvasGroupField != null
            && s_clockHintRectField != null
            && s_clockHintZoomScaleField != null
            && s_clockHintFadingInField != null
            && s_clockHintFadingOutField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(ClockHintInfo), "FadeInTooltip", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ClockHintFadeInTooltipPrefix)),
                label: "Cam.ClockHintInfo.FadeInTooltip");
        }
    }

    private static void ResetDragAndHintTransientCaches()
    {
        s_lastDragHintItemId = 0;
        s_lastDragHintBoardSection = -1;
        s_lastDragHintSection = -1;
        s_lastDragHintSocket = int.MinValue;

        s_lastDragHoverItemId = 0;
        s_lastDragHoverSection = -1;
        s_lastDragHoverMask = 0UL;
        s_lastDragHoverCount = -1;

        s_hoverDisplacedFallback.Clear();
        s_dragValidSocketsBuf.Clear();
        s_highlightIncomingIds.Clear();
        s_highlightToRemove.Clear();
    }

    private static void CleanupDragAndHintState()
    {
        ResetDragAndHintTransientCaches();
        s_optimizedSkillProxyIds.Clear();
    }

    private static void ResetDragCachesPostfix()
    {
        s_lastDragHintItemId = 0;
        s_lastDragHintBoardSection = -1;
        s_lastDragHintSection = -1;
        s_lastDragHintSocket = int.MinValue;
        s_lastDragHoverItemId = 0;
        s_lastDragHoverSection = -1;
        s_lastDragHoverMask = 0UL;
        s_lastDragHoverCount = -1;
        s_lastSellZoneHovered = false;
    }

    private static void ResetDragHintOnlyForAllItems()
    {
        s_lastDragHintItemId = 0;
        s_lastDragHintBoardSection = -1;
        s_lastDragHintSection = -1;
        s_lastDragHintSocket = int.MinValue;
        if (s_itemLastHintSocketField != null && Data.CardAndSkillLookup != null)
        {
            foreach (CardController cc in Data.CardAndSkillLookup.GetCardControllerCollection())
            {
                if (cc is ItemController item)
                {
                    s_itemLastHintSectionField(item) = -1;
                    s_itemLastHintSocketField(item) = int.MinValue;
                    s_itemLastHintFrameField(item) = 0;
                }
            }
        }
    }

    private static void BoardSetSellZoneHoveredResetHintPostfix(bool isHovered)
    {
        if (isHovered != s_lastSellZoneHovered)
        {
            s_lastSellZoneHovered = isHovered;
            // 进出卖牌区时 CompatAuditPatch 会切换高亮至真实 LeftSocketId，必须使拖拽槽位 Hint 缓存失效防旧高亮卡死
            ResetDragHintOnlyForAllItems();
        }
    }

    private static void ResetDragCachesForTargetPostfix(object __instance)
    {
        ResetDragCachesPostfix();
        if (__instance is ItemController item && s_itemLastHintSocketField != null)
        {
            s_itemLastHintSectionField(item) = -1;
            s_itemLastHintSocketField(item) = int.MinValue;
            s_itemLastHintFrameField(item) = 0;
        }
    }

    private static void BoardClearCardHighlightsResetPostfix()
    {
        ResetDragCachesPostfix();
        if (s_itemLastHintSocketField != null && Data.CardAndSkillLookup != null)
        {
            foreach (CardController cc in Data.CardAndSkillLookup.GetCardControllerCollection())
            {
                if (cc is ItemController item)
                {
                    s_itemLastHintSectionField(item) = -1;
                    s_itemLastHintSocketField(item) = int.MinValue;
                    s_itemLastHintFrameField(item) = 0;
                }
            }
        }
        // BUG-YEWW：兜底停播未登记在 _hintHighlights 中的残留联动绿框粒子（防对象池脏复用或移除先于清高亮漏停）
        BazaarLauncher.Core.ClientVfxAudioHygiene.StopAllResidualCardHintVfxOnBoard();
    }

    private static void ItemOnDisablePostfix(ItemController __instance)
    {
        if (__instance == null) return;
        int id = __instance.GetInstanceID();
        if (s_itemHoverDisplacedField != null)
        {
            s_itemHoverDisplacedField(__instance) = false;
        }
        else
        {
            s_hoverDisplacedFallback.Remove(id);
        }

        if (s_itemLastHintSocketField != null)
        {
            s_itemLastHintSectionField(__instance) = -1;
            s_itemLastHintSocketField(__instance) = int.MinValue;
            s_itemLastHintFrameField(__instance) = 0;
        }

        if (s_lastDragHintItemId == id || s_lastDragHoverItemId == id)
        {
            ResetDragCachesPostfix();
        }
    }

    // ── 1. ItemController.OnDrag & PreviewMove 零分配重写 ───────────────────────────

    private static bool ItemOnDragPrefix(ItemController __instance, PointerEventData pointerEventData)
    {
        try
        {
            if (__instance == null || pointerEventData == null) return true;
            if (!s_itemCanPreviewMoveDelegate(__instance))
            {
                return false;
            }

            Camera main = GetCachedMainCamera();
            if (main == null)
            {
                return false;
            }

            Ray ray = main.ScreenPointToRay(pointerEventData.position);
            float distance = Vector3.Distance(main.transform.position, __instance.transform.position);
            Vector3 point = ray.GetPoint(distance);
            ItemMovementSettings settings = s_itemMovementSettingsField(__instance);
            if (settings == null) return true;
            point.y = settings.DraggingYOffset;
            Vector3 worldPos = point + s_itemPositionOffsetField(__instance);

            // 严格通过 PreviewMove 委托调用，确保 CompatAuditPatch.PedestalAndHints 的 Prefix 始终记录 _activeDraggingItem 与微位移短路
            s_itemPreviewMoveDelegate(__instance, worldPos);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemOnDragPrefix), ex);
            return true;
        }
    }

    private static bool ItemPreviewMovePrefix(ItemController __instance, Vector3 worldPosition, ref bool __result)
    {
        try
        {
            if (__instance == null) return true;
            __result = ItemPreviewMoveCore(__instance, worldPosition);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemPreviewMovePrefix), ex);
            return true;
        }
    }

    private static bool ItemPreviewMoveCore(ItemController item, Vector3 worldPosition)
    {
        if (!s_itemCanPreviewMoveDelegate(item))
        {
            return false;
        }

        Transform tr = item.transform;
        tr.position = worldPosition;

        BoardManager board = Singleton<BoardManager>.Instance;
        if (board == null)
        {
            return false;
        }

        Camera main = GetCachedMainCamera();
        if (main == null || item.BoxCollider == null || item.CardData == null)
        {
            return false;
        }

        ItemMovementSettings settings = s_itemMovementSettingsField(item);
        Collider[] colliders = s_itemCollidersField(item);
        if (settings == null || colliders == null)
        {
            return false;
        }

        // 单次投影计算（替代原版 4 次 ProjectCardPositionOnCarpet + 4 次 Camera.main）
        Vector3 destOffset = s_cardGetDestinationOffsetDelegate(item);
        float deltaY = worldPosition.y - destOffset.y;
        Vector3 screenPos = main.WorldToScreenPoint(worldPosition);
        screenPos.z += deltaY;
        Vector3 carpetPos = main.ScreenToWorldPoint(screenPos);

        Vector3 fullExtents = item.BoxCollider.bounds.extents;
        Vector3 scaledExtents = fullExtents;
        scaledExtents.x *= settings.GetOverlapPercent(item.CardData.Size);

        int socketsMask = GetCachedSocketsMask();
        int inputMask = GetCachedInputMask();
        bool storageOpen = Data.IsStorageOpen;

        // 单次缩放盒体检测有效槽位，同时供 SellZone 判断与 Hover 槽位复用
        int socketHitCount = Physics.OverlapBoxNonAlloc(carpetPos, scaledExtents, colliders, Quaternion.identity, socketsMask);
        s_dragValidSocketsBuf.Clear();
        for (int i = 0; i < socketHitCount; i++)
        {
            Collider col = colliders[i];
            if (col != null
                && col.TryGetComponent<ItemSocketController>(out var sock)
                && sock.Section != BazaarBoard.ESections.Opponent
                && (sock.Section != BazaarBoard.ESections.Storage || storageOpen))
            {
                s_dragValidSocketsBuf.Add(sock);
            }
        }

        // 小规模原地插入排序（按 SocketNumber 升序，0 闭包分配）
        int validCount = s_dragValidSocketsBuf.Count;
        for (int i = 1; i < validCount; i++)
        {
            ItemSocketController key = s_dragValidSocketsBuf[i];
            int keyNum = (int)key.SocketNumber;
            int j = i - 1;
            while (j >= 0 && (int)s_dragValidSocketsBuf[j].SocketNumber > keyNum)
            {
                s_dragValidSocketsBuf[j + 1] = s_dragValidSocketsBuf[j];
                j--;
            }
            s_dragValidSocketsBuf[j + 1] = key;
        }

        // 卖牌区判定：与原版 100% 数学等价——仅当 validCount == 0 时才可能返回 true
        if (item.boardSection != BazaarBoard.ESections.Opponent)
        {
            bool sellZoneHovered = false;
            if (validCount == 0)
            {
                int sellHitCount = Physics.OverlapBoxNonAlloc(carpetPos, fullExtents, colliders, Quaternion.identity, socketsMask);
                for (int i = 0; i < sellHitCount; i++)
                {
                    Collider col = colliders[i];
                    if (col != null && col.TryGetComponent<SellzoneSocketController>(out _))
                    {
                        sellZoneHovered = true;
                        break;
                    }
                }
            }
            board.SetSellZoneHovered(sellZoneHovered);
        }

        // 储物箱判定：复用已投影 carpetPos 与缓存 Input 掩码
        ref bool hoveringStorageRef = ref s_itemHoveringStorageField(item);
        bool prevHoveringStorage = hoveringStorageRef;
        bool nowHoveringStorage = false;
        int inputHitCount = Physics.OverlapBoxNonAlloc(carpetPos, fullExtents, colliders, Quaternion.identity, inputMask);
        for (int i = 0; i < inputHitCount; i++)
        {
            Collider col = colliders[i];
            if (col != null && col.TryGetComponent<StorageToy>(out _))
            {
                nowHoveringStorage = true;
                break;
            }
        }
        hoveringStorageRef = nowHoveringStorage;

        if (prevHoveringStorage && !nowHoveringStorage && !storageOpen)
        {
            board.activeStorageToy?.CloseStorageToy();
        }
        else if (nowHoveringStorage && !prevHoveringStorage)
        {
            board.activeStorageToy?.OpenStorageToy();
        }

        // 最近分区 & 槽位过滤（等价于原版 GetNearbySocketsForCardHover，0 List/LINQ/ToArray 分配）
        BazaarBoard.ESections closestSection = item.boardSection;
        if (validCount > 0)
        {
            ItemSocketController closest = null;
            float bestSqr = float.MaxValue;
            for (int i = 0; i < validCount; i++)
            {
                ItemSocketController sock = s_dragValidSocketsBuf[i];
                float sqr = (worldPosition - sock.transform.position).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    closest = sock;
                }
            }
            if (closest != null)
            {
                closestSection = closest.Section;
            }

            // 原地压缩保留属于 closestSection 的槽位
            int writeIdx = 0;
            for (int i = 0; i < validCount; i++)
            {
                ItemSocketController sock = s_dragValidSocketsBuf[i];
                if (sock.Section == closestSection)
                {
                    s_dragValidSocketsBuf[writeIdx++] = sock;
                }
            }
            validCount = writeIdx;
        }

        // 若无重叠槽位，回退取所在区域最近的一个槽位（与原版 L1668-1684 完全一致）
        if (validCount == 0)
        {
            ItemSocketController[] fallbackSockets = (closestSection == BazaarBoard.ESections.Storage)
                ? board.playerStorageSockets
                : board.playerItemSockets;

            if (fallbackSockets != null && fallbackSockets.Length > 0)
            {
                ItemSocketController bestSock = null;
                float bestSqr = float.MaxValue;
                for (int i = 0; i < fallbackSockets.Length; i++)
                {
                    ItemSocketController sock = fallbackSockets[i];
                    if (sock == null) continue;
                    float sqr = (worldPosition - sock.transform.position).sqrMagnitude;
                    if (sqr < bestSqr)
                    {
                        bestSqr = sqr;
                        bestSock = sock;
                    }
                }
                if (bestSock != null)
                {
                    s_dragValidSocketsBuf.Clear();
                    s_dragValidSocketsBuf.Add(bestSock);
                    validCount = 1;
                }
            }
        }

        // 构造固定长度复用槽位数组 + 位掩码
        EContainerSocketId[] socketArr = validCount < s_socketArrayPoolByLen.Length
            ? s_socketArrayPoolByLen[validCount]
            : new EContainerSocketId[validCount];
        ulong socketMask = 0UL;
        for (int i = 0; i < validCount; i++)
        {
            EContainerSocketId sid = s_dragValidSocketsBuf[i].SocketNumber;
            socketArr[i] = sid;
            int bit = (int)sid;
            if ((uint)bit < 64u)
            {
                socketMask |= 1UL << bit;
            }
        }

        int itemId = item.GetInstanceID();

        // 仅当目标槽位或分区真正变化时才刷新 ShowCardHint，避免同槽位微移每帧重跑 HintService
        if (validCount > 0)
        {
            EContainerSocketId firstSocket = socketArr[0];
            int firstSocketInt = (int)firstSocket;
            int boardSecInt = (int)item.boardSection;
            int closestSecInt = (int)closestSection;

            bool hintChanged;
            if (s_itemLastHintSocketField != null)
            {
                int prevSec = s_itemLastHintSectionField(item);
                int prevSock = s_itemLastHintSocketField(item);
                int prevFrame = s_itemLastHintFrameField(item);
                int combinedSec = (boardSecInt << 8) | (closestSecInt & 0xFF);
                hintChanged = prevFrame == 0 || prevSec != combinedSec || prevSock != firstSocketInt;
                if (hintChanged)
                {
                    s_itemLastHintSectionField(item) = combinedSec;
                    s_itemLastHintSocketField(item) = firstSocketInt;
                    s_itemLastHintFrameField(item) = Time.frameCount;
                }
            }
            else
            {
                hintChanged = s_lastDragHintItemId != itemId
                    || s_lastDragHintBoardSection != boardSecInt
                    || s_lastDragHintSection != closestSecInt
                    || s_lastDragHintSocket != firstSocketInt;
                if (hintChanged)
                {
                    s_lastDragHintItemId = itemId;
                    s_lastDragHintBoardSection = boardSecInt;
                    s_lastDragHintSection = closestSecInt;
                    s_lastDragHintSocket = firstSocketInt;
                }
            }

            if (hintChanged)
            {
                item.ShowCardHint(firstSocket, item.boardSection);
            }
        }

        // 仅当悬停槽位集合或目标分区变化时才通知 BoardManager.HandleCardHovers
        int secInt = (int)closestSection;
        if (s_lastDragHoverItemId != itemId
            || s_lastDragHoverSection != secInt
            || s_lastDragHoverMask != socketMask
            || s_lastDragHoverCount != validCount)
        {
            s_lastDragHoverItemId = itemId;
            s_lastDragHoverSection = secInt;
            s_lastDragHoverMask = socketMask;
            s_lastDragHoverCount = validCount;
            board.HandleCardHovers(item, socketArr, closestSection);
        }

        return true;
    }

    // ── 2. BoardManager.HandleCardHovers / ResetAllHovers 零装箱与差量状态机 ────────

    private static bool BoardHandleCardHoversPrefix(
        ItemController draggingCard,
        EContainerSocketId[] sockets,
        BazaarBoard.ESections section)
    {
        try
        {
            var lookup = Data.CardAndSkillLookup;
            if (lookup == null || sockets == null) return true;

            ulong socketMask = 0UL;
            for (int i = 0; i < sockets.Length; i++)
            {
                int s = (int)sockets[i];
                if ((uint)s < 64u)
                {
                    socketMask |= 1UL << s;
                }
            }

            bool useNativeField = s_itemHoverDisplacedField != null;
            int maxSock = s_maxContainerSocketId;

            // 具体 Dictionary<Card, CardController>.ValueCollection 结构体枚举，0 装箱分配
            foreach (CardController value in lookup.GetCardControllerCollection())
            {
                if (value is not ItemController itemController
                    || itemController == null
                    || itemController.gameObject == null
                    || itemController.transform == null
                    || draggingCard == itemController)
                {
                    continue;
                }

                bool shouldHover = false;
                if (itemController.boardSection == section && socketMask != 0UL)
                {
                    Card cardData = itemController.CardData;
                    if (cardData != null && cardData.Section.HasValue && cardData.LeftSocketId.HasValue)
                    {
                        int left = (int)cardData.LeftSocketId.Value;
                        if ((uint)left < 64u && ((socketMask & (1UL << left)) != 0UL))
                        {
                            shouldHover = true;
                        }
                        else if (cardData.Size >= ECardSize.Medium)
                        {
                            int s1 = Math.Min(left + 1, maxSock);
                            if ((uint)s1 < 64u && ((socketMask & (1UL << s1)) != 0UL))
                            {
                                shouldHover = true;
                            }
                            else if (cardData.Size >= ECardSize.Large)
                            {
                                int s2 = Math.Min(left + 2, maxSock);
                                if ((uint)s2 < 64u && ((socketMask & (1UL << s2)) != 0UL))
                                {
                                    shouldHover = true;
                                }
                            }
                        }
                    }
                }

                if (useNativeField)
                {
                    ref bool displaced = ref s_itemHoverDisplacedField(itemController);
                    if (shouldHover)
                    {
                        if (!displaced)
                        {
                            displaced = true;
                            itemController.HoveredMove();
                        }
                    }
                    else if (displaced)
                    {
                        displaced = false;
                        itemController.MoveBack();
                    }
                }
                else
                {
                    int id = itemController.GetInstanceID();
                    if (shouldHover)
                    {
                        if (s_hoverDisplacedFallback.Add(id))
                        {
                            itemController.HoveredMove();
                        }
                    }
                    else if (s_hoverDisplacedFallback.Remove(id))
                    {
                        itemController.MoveBack();
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardHandleCardHoversPrefix), ex);
            return true;
        }
    }

    private static bool BoardResetAllHoversPrefix(ItemController draggingCard)
    {
        try
        {
            var lookup = Data.CardAndSkillLookup;
            if (lookup == null) return true;

            bool useNativeField = s_itemHoverDisplacedField != null;
            foreach (CardController value in lookup.GetCardControllerCollection())
            {
                if (value is ItemController itemController
                    && itemController != null
                    && itemController.gameObject != null
                    && itemController.transform != null
                    && draggingCard != itemController)
                {
                    if (useNativeField)
                    {
                        s_itemHoverDisplacedField(itemController) = false;
                    }
                    itemController.ResetPosition();
                }
            }

            if (!useNativeField)
            {
                s_hoverDisplacedFallback.Clear();
            }
            ResetDragCachesPostfix();
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardResetAllHoversPrefix), ex);
            return true;
        }
    }

    // ── 3. HintService.ListHints 100% 等价零 LINQ 重写（同时暴露给测试验证） ─────────

    private static bool HintServiceListHintsPrefix(
        Card me,
        IEnumerable<Card> allCards,
        Run run,
        EContainerSocketId? socketId,
        EInventorySection? section,
        ref IEnumerable<Hint> __result)
    {
        try
        {
            if (me == null || run == null || allCards == null || !me.SupportsHints() || me.Template == null)
            {
                __result = s_emptyHintArray;
                return false;
            }

            __result = ListHintsOptimized(me, allCards, run, socketId, section, skipSkillScanOnHighSkillDrag: CardController.IsAnyCardDragging);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(HintServiceListHintsPrefix), ex);
            return true;
        }
    }

    private static bool CardControllerShowCardHintPrefix(CardController __instance, EContainerSocketId? socketId, BazaarBoard.ESections section)
    {
        try
        {
            if (__instance == null) return true;
            BoardManager board = Singleton<BoardManager>.Instance;
            if (board == null || SearchOpponentTransition.IsInTransition || TooltipParentComponent.CardTooltipsBlocked)
            {
                return false;
            }

            Card cardData = __instance.CardData;
            if (cardData == null || !cardData.SupportsHints())
            {
                return false;
            }

            EInventorySection invSection = section switch
            {
                BazaarBoard.ESections.Player => EInventorySection.Hand,
                BazaarBoard.ESections.Storage => EInventorySection.Stash,
                _ => EInventorySection.Hand,
            };

            // 严格通过 HintService.ListHints 调用以完整保留 CompatAuditPatch 的 Prefix(同步 Tags/过滤) 与 Postfix(兼容性去重)
            IEnumerable<Hint> rawHints = HintService.ListHints(cardData, Data.Entities.Values, Data.Run, socketId, invSection);
            List<Hint> hints;
            if (rawHints is List<Hint> existingList)
            {
                hints = existingList;
            }
            else if (rawHints == null)
            {
                hints = new List<Hint>(0);
            }
            else
            {
                hints = new List<Hint>(8);
                foreach (Hint h in rawHints)
                {
                    hints.Add(h);
                }
            }

            board.HighlightCards(hints, cardData);
            board.ShowMusicNoteSpawnHints(cardData);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardControllerShowCardHintPrefix), ex);
            return true;
        }
    }

    /// <summary>
    /// 供 HintService.ListHints 补丁及随机等价性回归测试直接调用的零 LINQ 提示计算实现。
    /// 输出顺序、去重集合与临时 Placement 恢复语义与原版 HintService.ListHints 保持 100% 一致。
    /// </summary>
    public static List<Hint> ListHintsOptimized(
        Card me,
        IEnumerable<Card> allCards,
        Run run,
        EContainerSocketId? socketId,
        EInventorySection? section)
        => ListHintsOptimized(me, allCards, run, socketId, section, skipSkillScanOnHighSkillDrag: false);

    internal static List<Hint> ListHintsOptimized(
        Card me,
        IEnumerable<Card> allCards,
        Run run,
        EContainerSocketId? socketId,
        EInventorySection? section,
        bool skipSkillScanOnHighSkillDrag)
    {
        var result = new List<Hint>(8);
        if (me == null || run == null || allCards == null || !me.SupportsHints() || me.Template == null)
        {
            return result;
        }

        HintScratch scratch = s_hintScratch;
        if (scratch == null)
        {
            scratch = new HintScratch();
            s_hintScratch = scratch;
        }

        bool ownsScratch = !scratch.InUse;
        if (!ownsScratch)
        {
            scratch = new HintScratch();
        }
        else
        {
            scratch.InUse = true;
        }

        IPlayer origOwner = me.Owner;
        EInventorySection? origSection = me.Section;
        EContainerSocketId? origSocketId = me.LeftSocketId;

        try
        {
            TargetingContext myCtx = new TargetingContext(run, me);
            me.Owner = run.Player;
            me.Section = section;
            me.LeftSocketId = socketId;

            // 快照 allCards 到可索引列表，避免 4 阶段重复遍历可能装箱的 IEnumerable
            List<Card> allList = scratch.AllCardsList;
            allList.Clear();
            if (allCards is List<Card> concreteList)
            {
                for (int i = 0; i < concreteList.Count; i++)
                {
                    Card c = concreteList[i];
                    if (c != null) allList.Add(c);
                }
            }
            else if (allCards is Dictionary<InstanceId, Card>.ValueCollection entityValues)
            {
                foreach (Card c in entityValues)
                {
                    if (c != null) allList.Add(c);
                }
            }
            else
            {
                foreach (Card c in allCards)
                {
                    if (c != null) allList.Add(c);
                }
            }

            HashSet<ICard> seen = scratch.Seen;
            List<TCardAbility> myAbilities = scratch.MyAbilities;
            List<TCardAura> cardAuras = scratch.CardAuras;
            List<TCardAbility> cardAbilities = scratch.CardAbilities;

            // 预收集 me 的活跃技能（Phase 1 / 3 / 4 共用）
            FillActiveAbilities(me, myAbilities);

            // ── Phase 1: CardsThatIWillTarget -> HintType.Target ──────────────────
            seen.Clear();
            FillActiveAuras(me, cardAuras);
            for (int i = 0; i < cardAuras.Count; i++)
            {
                EmitSelfTargetHints(me, cardAuras[i], myCtx, seen, result);
            }
            for (int i = 0; i < myAbilities.Count; i++)
            {
                EmitSelfTargetHints(me, myAbilities[i], myCtx, seen, result);
            }
            if (TryGetActiveEnchantment(me, out TEnchantment myEnchant))
            {
                if (myEnchant.Abilities != null)
                {
                    foreach (TCardAbility enAbility in myEnchant.Abilities.Values)
                    {
                        EmitSelfTargetHints(me, enAbility, myCtx, seen, result);
                    }
                }
                if (myEnchant.Auras != null)
                {
                    foreach (TCardAura enAura in myEnchant.Auras.Values)
                    {
                        EmitSelfTargetHints(me, enAura, myCtx, seen, result);
                    }
                }
            }

            // 无尽高技能局实时拖拽期间跳过 40+ 技能的逐卡 GetTargets 扫描（完整保留物品邻接/摆位提示与悬停全技能提示）
            bool pruneSkillsForDrag = skipSkillScanOnHighSkillDrag && allList.Count > 45;

            // ── Phase 2: CardsThatWillTargetMe -> HintType.Trigger ────────────────
            seen.Clear();
            int allCount = allList.Count;
            for (int i = 0; i < allCount; i++)
            {
                Card card = allList[i];
                if (card == me || card.Template == null || !card.SupportsHints() || seen.Contains(card))
                {
                    continue;
                }
                if (pruneSkillsForDrag && card.Type == ECardType.Skill)
                {
                    continue;
                }

                TargetingContext cardCtx = new TargetingContext(run, card);
                if (CardTargetsMe(card, me, cardCtx, cardAuras, cardAbilities))
                {
                    seen.Add(card);
                    result.Add(new Hint(card, HintType.Trigger));
                }
            }

            // ── Phase 3: CardsThatIWillTrigger -> HintType.Trigger ────────────────
            // 严格保持原版外层 myAbilities、内层 allCards 顺序，确保首次命中次序完全一致
            seen.Clear();
            int myAbilityCount = myAbilities.Count;
            for (int a = 0; a < myAbilityCount; a++)
            {
                ITAction myAction = myAbilities[a].Action;
                if (myAction == null) continue;

                for (int i = 0; i < allCount; i++)
                {
                    Card card = allList[i];
                    if (card == me || card.Template == null || !card.SupportsHints() || seen.Contains(card))
                    {
                        continue;
                    }
                    if (pruneSkillsForDrag && card.Type == ECardType.Skill)
                    {
                        continue;
                    }

                    FillActiveAbilities(card, cardAbilities);
                    for (int ca = 0; ca < cardAbilities.Count; ca++)
                    {
                        if (IsActionMatchingTriggerFast(myAction, cardAbilities[ca].Trigger))
                        {
                            seen.Add(card);
                            result.Add(new Hint(card, HintType.Trigger));
                            break;
                        }
                    }
                }
            }

            // ── Phase 4: CardsThatWillTriggerMe -> HintType.Prerequisite ──────────
            seen.Clear();

            // 4a. first: myAbilities 的 Trigger.GetSubject() as TTargetCardBase
            bool hasTriggerOr = false;
            for (int a = 0; a < myAbilityCount; a++)
            {
                TTriggerBase trig = myAbilities[a].Trigger;
                if (trig is TTriggerOr)
                {
                    hasTriggerOr = true;
                }
                if (trig?.GetSubject() is TTargetCardBase subject)
                {
                    List<ICard> targets = subject.GetTargets(myCtx);
                    if (targets == null) continue;
                    for (int t = 0; t < targets.Count; t++)
                    {
                        if (targets[t] is Card card && !seen.Contains(card))
                        {
                            FillActiveAbilities(card, cardAbilities);
                            for (int ca = 0; ca < cardAbilities.Count; ca++)
                            {
                                if (IsActionMatchingTriggerFast(cardAbilities[ca].Action, trig))
                                {
                                    seen.Add(card);
                                    result.Add(new Hint(card, HintType.Prerequisite));
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // 4b. second: allCards 中 Skill 技能卡且 Action.Target 包含 me
            if (myAbilityCount > 0 && !pruneSkillsForDrag)
            {
                for (int i = 0; i < allCount; i++)
                {
                    Card card = allList[i];
                    if (card.Type != ECardType.Skill || card.Template == null || !card.SupportsHints() || seen.Contains(card))
                    {
                        continue;
                    }

                    FillActiveAbilities(card, cardAbilities);
                    TargetingContext? skillCtx = null;
                    bool matched = false;
                    for (int ca = 0; ca < cardAbilities.Count && !matched; ca++)
                    {
                        ITAction cardAction = cardAbilities[ca].Action;
                        if (cardAction is not TActionCardBase { Target: not null } cardActionBase)
                        {
                            continue;
                        }

                        for (int a = 0; a < myAbilityCount; a++)
                        {
                            if (!IsActionMatchingTriggerFast(cardAction, myAbilities[a].Trigger))
                            {
                                continue;
                            }

                            skillCtx ??= new TargetingContext(run, card);
                            List<ICard> actTargets = cardActionBase.Target.GetTargets(skillCtx.Value);
                            if (actTargets != null && ContainsCardRef(actTargets, me))
                            {
                                seen.Add(card);
                                result.Add(new Hint(card, HintType.Prerequisite));
                                matched = true;
                                break;
                            }
                        }
                    }
                }
            }

            // 4c. TTriggerOr 分支
            if (hasTriggerOr)
            {
                for (int a = 0; a < myAbilityCount; a++)
                {
                    if (myAbilities[a].Trigger is not TTriggerOr triggerOr)
                    {
                        continue;
                    }

                    IEnumerable<TTargetCardBase> cardSubjects = triggerOr.GetCardSubjects();
                    if (cardSubjects == null) continue;

                    foreach (TTargetCardBase subject in cardSubjects)
                    {
                        if (subject == null) continue;
                        List<ICard> targets = subject.GetTargets(myCtx);
                        if (targets == null) continue;

                        for (int t = 0; t < targets.Count; t++)
                        {
                            if (targets[t] is Card card && !seen.Contains(card))
                            {
                                FillActiveAbilities(card, cardAbilities);
                                for (int ca = 0; ca < cardAbilities.Count; ca++)
                                {
                                    if (IsActionMatchingTriggerFast(cardAbilities[ca].Action, triggerOr))
                                    {
                                        seen.Add(card);
                                        result.Add(new Hint(card, HintType.Prerequisite));
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            // 严格恢复 Placement（防止任何异常导致卡牌归属/槽位状态脏污）
            me.Owner = origOwner;
            me.Section = origSection;
            me.LeftSocketId = origSocketId;

            if (ownsScratch)
            {
                scratch.Seen.Clear();
                scratch.MyAbilities.Clear();
                scratch.CardAuras.Clear();
                scratch.CardAbilities.Clear();
                scratch.AllCardsList.Clear();
                scratch.InUse = false;
            }
        }

        return result;
    }

    private static void EmitSelfTargetHints(
        Card me,
        TCardAura aura,
        TargetingContext ctx,
        HashSet<ICard> seen,
        List<Hint> dst)
    {
        if (aura?.Action is not TAuraActionCardBase { Target: not null } actionBase) return;
        List<ICard> targets = actionBase.Target.GetTargets(ctx);
        if (targets == null) return;
        for (int i = 0; i < targets.Count; i++)
        {
            ICard t = targets[i];
            if (t != me && t is Card card && seen.Add(t))
            {
                dst.Add(new Hint(card, HintType.Target));
            }
        }
    }

    private static void EmitSelfTargetHints(
        Card me,
        TCardAbility ability,
        TargetingContext ctx,
        HashSet<ICard> seen,
        List<Hint> dst)
    {
        if (ability?.Action is not TActionCardBase { Target: not null } actionBase) return;
        List<ICard> targets = actionBase.Target.GetTargets(ctx);
        if (targets == null) return;
        for (int i = 0; i < targets.Count; i++)
        {
            ICard t = targets[i];
            if (t != me && t is Card card && seen.Add(t))
            {
                dst.Add(new Hint(card, HintType.Target));
            }
        }
    }

    private static bool CardTargetsMe(
        Card card,
        Card me,
        TargetingContext cardCtx,
        List<TCardAura> aurasBuf,
        List<TCardAbility> abilitiesBuf)
    {
        FillActiveAuras(card, aurasBuf);
        for (int i = 0; i < aurasBuf.Count; i++)
        {
            if (aurasBuf[i]?.Action is TAuraActionCardBase { Target: not null } auraAct
                && ContainsCardRef(auraAct.Target.GetTargets(cardCtx), me))
            {
                return true;
            }
        }

        FillActiveAbilities(card, abilitiesBuf);
        for (int i = 0; i < abilitiesBuf.Count; i++)
        {
            if (abilitiesBuf[i]?.Action is TActionCardBase { Target: not null } abAct
                && ContainsCardRef(abAct.Target.GetTargets(cardCtx), me))
            {
                return true;
            }
        }

        if (TryGetActiveEnchantment(card, out TEnchantment enchant))
        {
            if (enchant.Abilities != null)
            {
                foreach (TCardAbility enAb in enchant.Abilities.Values)
                {
                    if (enAb?.Action is TActionCardBase { Target: not null } abAct
                        && ContainsCardRef(abAct.Target.GetTargets(cardCtx), me))
                    {
                        return true;
                    }
                }
            }
            if (enchant.Auras != null)
            {
                foreach (TCardAura enAura in enchant.Auras.Values)
                {
                    if (enAura?.Action is TAuraActionCardBase { Target: not null } auraAct
                        && ContainsCardRef(auraAct.Target.GetTargets(cardCtx), me))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool ContainsCardRef(List<ICard> targets, Card targetCard)
    {
        if (targets == null) return false;
        for (int i = 0; i < targets.Count; i++)
        {
            if (ReferenceEquals(targets[i], targetCard) || Equals(targets[i], targetCard))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryGetActiveEnchantment(Card card, out TEnchantment enchantment)
    {
        enchantment = null;
        if (card is not ItemCard { Enchantment: var enchType } itemCard || !enchType.HasValue)
        {
            return false;
        }
        ReadOnlyDictionary<EEnchantmentType, TEnchantment> enchantments = itemCard.GetEnchantments();
        if (enchantments == null || enchantments.Count == 0)
        {
            return false;
        }
        return enchantments.TryGetValue(enchType.Value, out enchantment) && enchantment != null;
    }

    private static void FillActiveAuras(Card card, List<TCardAura> dst)
    {
        dst.Clear();
        ITCard template = card.Template;
        if (template?.Auras == null || template.Auras.Count == 0)
        {
            return;
        }
        TCardTier tier = card.GetCurrentTier();
        if (tier == null)
        {
            foreach (TCardAura aura in template.Auras.Values)
            {
                dst.Add(aura);
            }
        }
        else
        {
            var auraIds = tier.AuraIds;
            foreach (TCardAura aura in template.Auras.Values)
            {
                if (auraIds != null && auraIds.Contains(aura.Id))
                {
                    dst.Add(aura);
                }
            }
        }
    }

    private static void FillActiveAbilities(Card card, List<TCardAbility> dst)
    {
        dst.Clear();
        ITCard template = card.Template;
        if (template?.Abilities == null || template.Abilities.Count == 0)
        {
            return;
        }
        TCardTier tier = card.GetCurrentTier();
        if (tier == null)
        {
            foreach (TCardAbility ability in template.Abilities.Values)
            {
                dst.Add(ability);
            }
        }
        else
        {
            var abilityIds = tier.AbilityIds;
            foreach (TCardAbility ability in template.Abilities.Values)
            {
                if (abilityIds != null && abilityIds.Contains(ability.Id))
                {
                    dst.Add(ability);
                }
            }
        }
    }

    private static bool IsActionMatchingTriggerFast(ITAction action, TTriggerBase trigger)
    {
        if (action == null || trigger == null) return false;

        if ((action is TActionPlayerHeal && trigger is TTriggerOnCardPerformedHeal)
            || (action is TActionPlayerDamage && trigger is TTriggerOnCardPerformedDamage)
            || (action is TActionCardFreeze && trigger is TTriggerOnCardPerformedFreeze)
            || (action is TActionCardSlow && trigger is TTriggerOnCardPerformedSlow)
            || (action is TActionCardHaste && trigger is TTriggerOnCardPerformedHaste)
            || (action is TActionPlayerBurnApply && trigger is TTriggerOnCardPerformedBurn)
            || (action is TActionCardFlyingStart && trigger is TTriggerOnCardStartsFlying)
            || (action is TActionCardFlyingStop && trigger is TTriggerOnCardStopsFlying)
            || (action is TActionCardFlyingToggle && (trigger is TTriggerOnCardStartsFlying || trigger is TTriggerOnCardStopsFlying))
            || (action is TActionCardTransform && (trigger is TTriggerOnCardPerformedTransform || trigger is TTriggerOnCardAfterTransform))
            || (action is TActionCardTransformDestroyed && (trigger is TTriggerOnCardPerformedTransform || trigger is TTriggerOnCardAfterTransform))
            || (action is TActionCardCharge && trigger is TTriggerOnCardPerformedCharge)
            || (action is TActionPlayerPoisonApply && trigger is TTriggerOnCardPerformedPoison)
            || (action is TActionPlayerRageApply && (trigger is TTriggerOnCardPerformedRage || trigger is TTriggerOnPlayerRaged))
            || (action is TActionPlayerRegenApply && trigger is TTriggerOnCardPerformedRegen)
            || (action is TActionCardReload && trigger is TTriggerOnCardPerformedReload)
            || (action is TActionCardRepair && trigger is TTriggerOnCardRepaired)
            || (action is TActionPlayerShieldApply && trigger is TTriggerOnCardPerformedShield)
            || (action is TActionPlayerTempoApply && trigger is TTriggerOnCardPerformedTempo)
            || (action is TActionCardUpgrade && trigger is TTriggerOnCardUpgraded)
            || (action is TActionCardForceUse && (trigger is TTriggerOnItemUsed || trigger is TTriggerOnBeforeItemUsed))
            || (action is TActionCardDestroy && trigger is TTriggerOnCardPerformedDestruction)
            || (action is TActionCardDisable && trigger is TTriggerOnCardPerformedDestruction)
            || (action is TActionCardBeginSandstorm && trigger is TTriggerOnSandstorm))
        {
            return true;
        }

        if (action is TActionCardModifyAttribute modAttr
            && trigger is TTriggerOnCardAttributeChanged attrTrig
            && modAttr.AttributeType == attrTrig.AttributeChanged)
        {
            return true;
        }

        if (action is TActionAnd actionAnd && actionAnd.Actions != null)
        {
            var subActions = actionAnd.Actions;
            for (int i = 0; i < subActions.Count; i++)
            {
                if (IsActionMatchingTriggerFast(subActions[i], trigger))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // ── 4. BoardManager.HighlightCards 零 LINQ 重写 ─────────────────────────────────

    private static bool BoardHighlightCardsPrefix(BoardManager __instance, List<Hint> hints, Card hintTriggeringCard)
    {
        try
        {
            if (__instance == null || hints == null || hintTriggeringCard == null) return true;
            Dictionary<InstanceId, Hint> highlights = s_boardHintHighlightsField(__instance);
            if (highlights == null) return true;

            bool shownUpgradeTip = false;
            bool hasNonRandomUpgrade = hintTriggeringCard.HasNonRandomNonSelfTActionCardUpgrade();
            ETier? upgradeAllTier = hintTriggeringCard.HasUpgradeAllInPlayerHandTActionCardUpgrade();

            // BUG-YEWW 纵深防线：无主商店货架卡（Owner == null）、非存活卡、自指卡以及非手牌/背包物品严禁点亮联动绿框
            static bool IsEligibleHighlightTarget(Card c, Card triggeringCard)
            {
                if (c == null || ReferenceEquals(c, triggeringCard)) return false;
                if (c.Owner == null || c.State != ECardState.Alive) return false;
                if (c.Type == ECardType.Item && c.Section != EInventorySection.Hand && c.Section != EInventorySection.Stash)
                    return false;
                return true;
            }

            s_highlightIncomingIds.Clear();
            for (int i = 0; i < hints.Count; i++)
            {
                Card c = hints[i].Card;
                if (IsEligibleHighlightTarget(c, hintTriggeringCard))
                {
                    s_highlightIncomingIds.Add(c.InstanceId);
                }
            }

            s_highlightToRemove.Clear();
            foreach (KeyValuePair<InstanceId, Hint> kv in highlights)
            {
                if (!s_highlightIncomingIds.Contains(kv.Key))
                {
                    s_highlightToRemove.Add(kv.Value.Card);
                }
            }

            if (upgradeAllTier.HasValue)
            {
                hasNonRandomUpgrade = false;
                Data.TooltipParentComponent?.ShowUpgradePreviewOnAllPlayerCards(upgradeAllTier.Value);
            }

            for (int i = 0; i < s_highlightToRemove.Count; i++)
            {
                Card c = s_highlightToRemove[i];
                if (c != null)
                {
                    __instance.RemoveCardHighlight(c);
                }
            }
            s_highlightToRemove.Clear();

            var lookup = Data.CardAndSkillLookup;
            int maxSkillHints = CardController.IsAnyCardDragging ? 6 : 16;
            int skillHintsShown = 0;
            for (int i = 0; i < hints.Count; i++)
            {
                Hint hint = hints[i];
                Card c = hint.Card;
                if (!IsEligibleHighlightTarget(c, hintTriggeringCard) || highlights.ContainsKey(c.InstanceId))
                {
                    continue;
                }

                CardController cardController = lookup.GetCardController(c);
                if (cardController == null)
                {
                    if (skillHintsShown >= maxSkillHints)
                    {
                        continue;
                    }
                    var skillProxy = lookup.GetSkillProxyRenderer(c);
                    if (skillProxy != null)
                    {
                        skillProxy.ShowHint(hint);
                        skillHintsShown++;
                    }
                }
                else
                {
                    cardController.VFXController?.PlayHintEffectVFX(hint);
                }

                highlights[c.InstanceId] = hint;
                if (hasNonRandomUpgrade && !shownUpgradeTip && cardController != null && c.CanCardUpgrade())
                {
                    shownUpgradeTip = true;
                    Vector3 tipOffset = s_cardGetTooltipOffsetDelegate != null ? s_cardGetTooltipOffsetDelegate(cardController) : Vector3.zero;
                    Data.TooltipParentComponent?.DisplayUpgradeTooltips(cardController.transform, tipOffset, cardController.GetTooltipData());
                }
            }

            s_highlightIncomingIds.Clear();
            return false;
        }
        catch (Exception ex)
        {
            s_highlightIncomingIds.Clear();
            s_highlightToRemove.Clear();
            LogHookErrorThrottled(nameof(BoardHighlightCardsPrefix), ex);
            return true;
        }
    }

    /// <summary>
    /// 无尽高技能局常驻 3D 技能球（SkillProxyRenderer）渲染与动画降载：
    /// 1) 禁用全部子 MeshRenderer 实时投射/接收阴影（技能圆牌平贴技能槽底板，视觉零差异，100+ 技能直接砍半阴影 Pass）；
    /// 2) 当技能数 &gt; 16 且入场缩放就位后，关闭常年空转的 C++ Animator，消除每帧 100~150 个空闲状态机评估。
    /// 由 CustomContentVisualModule 既有 SkillUpdateIconPostfix 顺路调用（零重复 Harmony Hook）。
    /// </summary>
    internal static void OptimizeSkillProxyPresentation(Component skillHost)
    {
        try
        {
            if (skillHost == null || skillHost.GetType().Name != "SkillProxyRenderer") return;
            int id = skillHost.GetInstanceID();
            if (!s_optimizedSkillProxyIds.Add(id)) return;

            var renderers = skillHost.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null) continue;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }

            if (skillHost is MonoBehaviour mb && mb.isActiveAndEnabled)
            {
                var lookup = Data.CardAndSkillLookup;
                int totalSkills = lookup != null ? lookup.GetSkillProxyRendererCollection().Count : 0;
                if (totalSkills > 16)
                {
                    var anim = skillHost.GetComponent<Animator>();
                    if (anim != null && anim.enabled)
                    {
                        mb.StartCoroutine(SleepIdleSkillAnimatorCo(skillHost, anim));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(OptimizeSkillProxyPresentation), ex);
        }
    }

    private static IEnumerator SleepIdleSkillAnimatorCo(Component skillHost, Animator anim)
    {
        yield return new WaitForSecondsRealtime(1.2f);
        if (skillHost == null || anim == null) yield break;
        if (!skillHost.gameObject.activeInHierarchy) yield break;
        if (skillHost.transform.localScale.sqrMagnitude < 0.01f)
        {
            skillHost.transform.localScale = Vector3.one;
        }
        anim.enabled = false;
    }

    // ── 5. Camera.main & LayerMask 高频点消除 ───────────────────────────────────────

    private static bool ItemHandleTiltPrefix(ItemController __instance, PointerEventData pointerEventData)
    {
        try
        {
            if (__instance == null || pointerEventData == null) return false;
            Camera main = GetCachedMainCamera();
            if (main == null) return false;

            if (Physics.Raycast(main.ScreenPointToRay(pointerEventData.position), out RaycastHit hitInfo, float.PositiveInfinity, GetCachedInputMask()))
            {
                Transform tr = __instance.transform;
                Vector3 localPt = tr.InverseTransformPoint(hitInfo.point);
                Vector3 scale = tr.localScale;
                float halfX = scale.x * 0.5f;
                float halfZ = scale.z * 0.5f;
                if (Mathf.Approximately(halfX, 0f) || Mathf.Approximately(halfZ, 0f)) return false;

                float tiltAngle = s_itemCardTiltAngleField(__instance);
                float tiltSpeed = s_itemCardTiltSpeedField(__instance);
                float x = Mathf.Lerp(-tiltAngle, tiltAngle, localPt.z / halfZ);
                float z = Mathf.Lerp(tiltAngle, -tiltAngle, localPt.x / halfX);
                tr.localRotation = Quaternion.Lerp(tr.localRotation, Quaternion.Euler(x, 0f, z), Time.deltaTime * tiltSpeed);
            }
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemHandleTiltPrefix), ex);
            return true;
        }
    }

    private static void CardHoverMovePrefix(CardController __instance)
    {
        if (__instance == null) return;
        ref Camera cam = ref s_cardMainCameraField(__instance);
        if (cam == null || !cam.isActiveAndEnabled)
        {
            cam = GetCachedMainCamera();
        }
    }

    private static bool TooltipLockProgressFollowerUpdatePrefix(TooltipLockProgressFollower __instance)
    {
        try
        {
            if (__instance == null || __instance.parentCanvas == null) return false;
            Mouse mouse = Mouse.current;
            GameObject lockObj = s_lockProgressObjField(__instance);
            if (mouse == null || lockObj == null) return false;

            Camera main = GetCachedMainCamera();
            if (main == null) return false;

            RectTransformUtility.ScreenPointToLocalPointInRectangle(
                __instance.parentCanvas.transform as RectTransform,
                mouse.position.ReadValue(),
                main,
                out Vector2 localPoint);
            lockObj.transform.position = new Vector3(localPoint.x, 0f, localPoint.y);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TooltipLockProgressFollowerUpdatePrefix), ex);
            return true;
        }
    }

    private static bool MouseMoverUpdatePrefix(MouseMover __instance)
    {
        try
        {
            if (__instance == null || !s_mouseMoverActiveField(__instance)) return false;
            RectTransform mainRect = s_mouseMoverMainRectField(__instance);
            RectTransform rect = s_mouseMoverRectField(__instance);
            if (mainRect == null || rect == null) return false;

            if (TempoUIUtility.TryGetPointerScreenPosition(out Vector2 screenPos))
            {
                Camera main = GetCachedMainCamera();
                RectTransformUtility.ScreenPointToLocalPointInRectangle(mainRect, screenPos, main, out Vector2 localPoint);
                rect.anchoredPosition = localPoint;
                Rect r = mainRect.rect;
                float x = (r.width > 0f && localPoint.x / r.width > 0.3f) ? 1f : 0f;
                float y = (r.height > 0f && localPoint.y / r.height > 0.2f) ? 1f : 0f;
                rect.pivot = new Vector2(x, y);
            }
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(MouseMoverUpdatePrefix), ex);
            return true;
        }
    }

    private static bool CardHintFadeInTooltipPrefix(CardHintInfo __instance, ref IEnumerator __result)
    {
        try
        {
            if (__instance == null) return true;
            __result = CardHintFadeInTooltipFast(__instance);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardHintFadeInTooltipPrefix), ex);
            return true;
        }
    }

    private static IEnumerator CardHintFadeInTooltipFast(CardHintInfo info)
    {
        yield return s_waitPointOneSec;
        if (info == null) yield break;
        info.FadeIn();
        info.transform.DOScale(s_cardHintZoomScaleField(info) * info.ScaleRatio, 0.1f);
        yield return s_waitPointOneSec;
        if (info == null) yield break;
        ClampHintRectToViewport(info.rectTransform);
    }

    private static bool ClockHintFadeInTooltipPrefix(ClockHintInfo __instance)
    {
        try
        {
            if (__instance == null) return true;
            ref bool isFadingIn = ref s_clockHintFadingInField(__instance);
            if (isFadingIn) return false;

            ref bool isFadingOut = ref s_clockHintFadingOutField(__instance);
            CanvasGroup cg = s_clockHintCanvasGroupField(__instance);
            if (isFadingOut)
            {
                if (cg != null) DOTween.Kill(cg);
                DOTween.Kill(__instance.transform);
                isFadingOut = false;
            }

            isFadingIn = true;
            if (cg != null)
            {
                cg.DOFade(1f, TweenDefaultValues.DEFAULT_FADE_TIME * 0.25f).OnComplete(() =>
                {
                    if (__instance != null)
                    {
                        s_clockHintFadingInField(__instance) = false;
                    }
                });
            }

            __instance.transform.DOScale(s_clockHintZoomScaleField(__instance) * __instance.ScaleRatio, 0.1f);
            ClampHintRectToViewport(s_clockHintRectField(__instance));
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ClockHintFadeInTooltipPrefix), ex);
            return true;
        }
    }

    private static void ClampHintRectToViewport(RectTransform rt)
    {
        if (rt == null)
        {
            return;
        }

        Camera main = GetCachedMainCamera();
        if (main == null) return;

        float screenW = Screen.width;
        float screenH = Screen.height;
        if (screenW <= 0f || screenH <= 0f) return;

        Vector3 vp = main.WorldToViewportPoint(rt.position);
        Vector2 screenPos = new Vector2(vp.x * screenW, vp.y * screenH);
        rt.GetWorldCorners(s_hintCornersBuf);
        Vector3 vpMin = main.WorldToViewportPoint(s_hintCornersBuf[0]);
        Vector3 vpMax = main.WorldToViewportPoint(s_hintCornersBuf[2]);
        float boxHeight = (vpMax.y - vpMin.y) * screenH;

        if (boxHeight > screenPos.y)
        {
            float delta = boxHeight - screenPos.y;
            rt.position = main.ViewportToWorldPoint(new Vector3(vp.x, vp.y + delta / screenH, vp.z));
        }
        else if (vpMax.y > 1f)
        {
            float delta = vpMax.y - 1f;
            rt.position = main.ViewportToWorldPoint(new Vector3(vp.x, vp.y - delta, vp.z));
        }
    }
}
