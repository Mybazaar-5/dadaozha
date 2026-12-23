using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using BazaarCore.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using HarmonyLib;
using TheBazaar;
using TheBazaar.Game.CardFrames;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher;

/// <summary>
/// BUG-N06：多附魔小型/迷你物品（及中型 5..7 枚、大型 7 枚）顶部多属性宝石双排居中紧凑布局补丁（PC 端）。
/// 与 Android 端（bazaar_compat_patches.hpp）100% 共享 CardGemLayoutMath 纯数学公式与四处权威刷新挂点：
///   1. 绝不隐藏任何活跃属性宝石，全部数值清晰可见；
///   2. 仅在超出单行容量（Small/Tiny &gt;= 3、Medium &gt;= 5、Large &gt;= 7）时临时停用 HorizontalLayoutGroup 并排成上下两排居中紧凑阵型；
///   3. 当可见宝石回落单行可容纳数量或对象池复用到更宽卡时，干净恢复 HorizontalLayoutGroup 状态、原版缩放与布局位置，零池化污染、零 Update 轮询看门狗。
/// </summary>
internal static partial class CompatAuditPatch
{
    private sealed class GemGroupLayoutBaseline
    {
        public bool OrigHlgEnabled = true;
        public float DefaultSpacing;
        public bool HasDefaultSpacing;
        public bool IsMultiRowApplied;
        public int LastSlotWidth;
        public int LastVisibleCount;
        public readonly Dictionary<int, Vector3> ChildBaselineScales = new();
        public readonly Dictionary<int, Vector3> ChildBaselinePositions = new();
    }

    private static readonly Dictionary<int, GemGroupLayoutBaseline> _gemGroupLayoutStates = new();
    private static readonly List<CardGemControllerBase> _gemScratchOrdered = new(8);

    private static FieldInfo _gemBaseHlgField;
    private static FieldInfo _gemBaseVisibleDictField;
    private static FieldInfo _gemBaseUseMultiRowField;
    private static FieldInfo _gemBaseSmallCardRowRulesField;
    private static FieldInfo _gemSmallRowRuleGemCountField;
    private static PropertyInfo _gemBaseHasMultipleRowsProp;
    private static PropertyInfo _gemBaseBottomRowZOffsetProp;
    private static FieldInfo _gemCtrlArrayField;
    private static FieldInfo _gemSpriteArrayField;
    private static MethodInfo _gemCtrlSetGemSizeMethod;
    private static FieldInfo _itemCtrlVisualsFieldForGem;
    private static int _cardGemTwoRowAppliedCount;

    internal static void ClearCardGemLayoutCaches()
    {
        _gemGroupLayoutStates.Clear();
    }

    private static void PatchCardGemLayout(SafeHarmonyPatcher patcher)
    {
        try
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var gemBaseType = typeof(CardGemGroupBase);
            var gemCtrlGroupType = typeof(CardGemGroupController);
            var gemSpriteGroupType = typeof(CardGemSpriteGroupController);
            var gemCtrlType = typeof(CardGemController);

            _gemBaseHlgField = gemBaseType.GetField("_horizontalLayoutGroup", anyInst);
            _gemBaseVisibleDictField = gemBaseType.GetField("visibleCardGems", anyInst);
            _gemBaseUseMultiRowField = gemBaseType.GetField("_useMultiRowLayout", anyInst);
            _gemBaseSmallCardRowRulesField = gemBaseType.GetField("_smallCardRowRules", anyInst);
            _gemSmallRowRuleGemCountField = _gemBaseSmallCardRowRulesField?.FieldType.GetElementType()?.GetField("GemCount", anyInst);
            _gemBaseHasMultipleRowsProp = gemBaseType.GetProperty("HasMultipleGemRows", anyInst);
            _gemBaseBottomRowZOffsetProp = gemBaseType.GetProperty("BottomRowZOffset", anyInst);
            _gemCtrlArrayField = gemCtrlGroupType.GetField("GemControllers", anyInst);
            _gemSpriteArrayField = gemSpriteGroupType.GetField("_spriteGemControllers", anyInst)
                ?? gemSpriteGroupType.GetField("GemControllers", anyInst);
            _gemCtrlSetGemSizeMethod = gemCtrlType.GetMethod(
                "SetGemSize",
                anyInst,
                null,
                new[] { typeof(CardGemController.GemVisualSettingType) },
                null);

            var itemCtrlType = GameInspector.FindTypeSafe("ItemController");
            _itemCtrlVisualsFieldForGem = itemCtrlType?.GetField("visualsController", anyInst);

            // 21.1 唯一挂点收敛：仅挂接基类 CardGemGroupBase.InitializeGems(bool) 与 UpdateGem(ECardAttributeType, bool)，
            // 统一覆盖 3D CardGemGroupController 与 2D CardGemSpriteGroupController（删除 20.x 子类重复查找与排除分支）
            var baseInitMi = AccessTools.Method(gemBaseType, nameof(CardGemGroupBase.InitializeGems), new[] { typeof(bool) });
            if (baseInitMi != null)
            {
                patcher.TryPatchMethod(
                    baseInitMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardGemGroupBaseInitializeGemsPostfix)),
                    optional: true,
                    label: "BugN06.CardGemGroupBase.InitializeGems");
            }

            var baseUpdateGemMi = AccessTools.Method(
                gemBaseType,
                nameof(CardGemGroupBase.UpdateGem),
                new[] { typeof(ECardAttributeType), typeof(bool) });
            if (baseUpdateGemMi != null)
            {
                patcher.TryPatchMethod(
                    baseUpdateGemMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardGemGroupBaseUpdateGemPostfix)),
                    optional: true,
                    label: "BugN06.CardGemGroupBase.UpdateGem");
            }

            // 3D 卡面 CardGemGroupController.ProcessEffects()：覆盖战后临时属性全清（4 -> 0 枚宝石）时即时恢复 HLG
            var ctrlProcessEffectsMi = AccessTools.Method(gemCtrlGroupType, nameof(CardGemGroupController.ProcessEffects), Type.EmptyTypes);
            if (ctrlProcessEffectsMi != null)
            {
                patcher.TryPatchMethod(
                    ctrlProcessEffectsMi,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardGemGroupControllerProcessEffectsPostfix)),
                    optional: true,
                    label: "BugN06.CardGemGroupController.ProcessEffects");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchCardGemLayout: " + ex.Message);
        }
    }

    private static void CardGemGroupBaseInitializeGemsPostfix(CardGemGroupBase __instance)
    {
        if (__instance == null) return;
        TryApplyOrRestoreCardGemLayout(__instance, isUpdateGemFastPath: false);
    }

    private static void CardGemGroupBaseUpdateGemPostfix(CardGemGroupBase __instance)
    {
        if (__instance == null) return;
        TryApplyOrRestoreCardGemLayout(__instance, isUpdateGemFastPath: true);
    }

    private static void CardGemGroupControllerProcessEffectsPostfix(CardGemGroupController __instance)
    {
        if (__instance == null) return;
        try
        {
            if (_gemBaseVisibleDictField?.GetValue(__instance) is Dictionary<ECardAttributeType, CardGemControllerBase> vis
                && vis.Count == 0
                && _gemGroupLayoutStates.TryGetValue(__instance.GetInstanceID(), out var state)
                && state.IsMultiRowApplied)
            {
                var hlg = _gemBaseHlgField?.GetValue(__instance) as HorizontalLayoutGroup;
                RestoreCardGemSingleRowLayout(__instance, hlg, state, resetAllChildrenDefault: true);
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("CompatAuditPatch:CardGemProcessEffects", diagEx); }
    }

    private static void TryApplyOrRestoreCardGemLayout(CardGemGroupBase group, bool isUpdateGemFastPath)
    {
        try
        {
            if (group == null || !group) return;

            var hlg = _gemBaseHlgField?.GetValue(group) as HorizontalLayoutGroup;
            if (hlg == null || !hlg) return;

            var visibleDict = _gemBaseVisibleDictField?.GetValue(group) as Dictionary<ECardAttributeType, CardGemControllerBase>;
            int visibleCount = visibleDict?.Count ?? 0;

            int groupId = group.GetInstanceID();
            bool hasState = _gemGroupLayoutStates.TryGetValue(groupId, out var state);

            int slotWidth = ResolveCardSlotWidthForGemGroup(group);

            // 21.1 原生 _useMultiRowLayout 让权：原版已开启原生多排布局且宝石数在原版覆盖范围内时直接让权，
            // 绝不覆写原版 ArrangeGemsMultiRow / BottomRowZOffset
            if (ShouldYieldToVanillaMultiRowGemLayoutRuntime(group, slotWidth, visibleCount))
            {
                if (hasState)
                {
                    state.IsMultiRowApplied = false;
                    state.LastSlotWidth = slotWidth;
                    state.LastVisibleCount = visibleCount;
                }
                return;
            }

            bool needTwoRows = CardGemLayoutMath.ShouldUseTwoRowLayout(slotWidth, visibleCount);

            if (isUpdateGemFastPath)
            {
                if (!needTwoRows && (!hasState || !state.IsMultiRowApplied))
                {
                    return;
                }
                if (needTwoRows
                    && hasState
                    && state.IsMultiRowApplied
                    && state.LastSlotWidth == slotWidth
                    && state.LastVisibleCount == visibleCount
                    && !hlg.enabled)
                {
                    return;
                }
            }

            if (!needTwoRows)
            {
                if (hasState && state.IsMultiRowApplied)
                {
                    RestoreCardGemSingleRowLayout(group, hlg, state, resetAllChildrenDefault: visibleCount == 0);
                }
                if (hasState)
                {
                    state.LastSlotWidth = slotWidth;
                    state.LastVisibleCount = visibleCount;
                }
                return;
            }

            if (!hasState)
            {
                state = new GemGroupLayoutBaseline
                {
                    OrigHlgEnabled = hlg.enabled,
                };
                _gemGroupLayoutStates[groupId] = state;
            }

            // 收集并按原版 UpdateGemDisplay 排好的 siblingIndex 顺序排序可见宝石（100% 保留全部属性）
            _gemScratchOrdered.Clear();
            if (visibleDict != null)
            {
                foreach (var kv in visibleDict)
                {
                    if (kv.Value != null && kv.Value)
                    {
                        _gemScratchOrdered.Add(kv.Value);
                    }
                }
            }
            if (_gemScratchOrdered.Count <= 0)
            {
                if (state.IsMultiRowApplied)
                {
                    RestoreCardGemSingleRowLayout(group, hlg, state, resetAllChildrenDefault: true);
                }
                return;
            }

            _gemScratchOrdered.Sort(CompareGemBySiblingIndex);

            bool is3DGroup = group is CardGemGroupController;
            float defaultSpacing = state.HasDefaultSpacing ? state.DefaultSpacing : hlg.spacing;

            if (is3DGroup)
            {
                // 关键：在 3D 组上先通过原版 SetGemSize(Default) 复位文字与节点基准缩放，彻底消除 Small(3 枚)/Medium(5-6 枚) 非等比文字拉伸残留并拿到精确默认间距
                float probedSpacing = 0f;
                bool gotSpacing = false;
                for (int i = 0; i < _gemScratchOrdered.Count; i++)
                {
                    if (_gemScratchOrdered[i] is CardGemController g3d && _gemCtrlSetGemSizeMethod != null)
                    {
                        object ret = _gemCtrlSetGemSizeMethod.Invoke(g3d, new object[] { CardGemController.GemVisualSettingType.Default });
                        if (ret is float f && !float.IsNaN(f) && !float.IsInfinity(f))
                        {
                            probedSpacing = f;
                            gotSpacing = true;
                        }
                    }
                }
                if (gotSpacing)
                {
                    defaultSpacing = probedSpacing;
                    state.DefaultSpacing = probedSpacing;
                    state.HasDefaultSpacing = true;
                }
            }
            else if (!state.HasDefaultSpacing)
            {
                state.DefaultSpacing = hlg.spacing;
                state.HasDefaultSpacing = true;
            }

            // 捕获全部宝石槽位（含当前隐藏槽位）的初始基线缩放与局部坐标（尤其 3D XZ 平面下 localPosition.y/z 不会被 HLG 自动复位，必须显式存档供还原）
            CaptureAllChildBaselines(group, state);
            for (int i = 0; i < _gemScratchOrdered.Count; i++)
            {
                CaptureSingleChildBaseline(_gemScratchOrdered[i], state);
            }

            // 测量单枚宝石在当前坐标系（3D XZ 世界空间 / 2D XY 像素空间）中的自然宽与高
            // 注意：3D 组的 RectTransform.rect.height 属于 XY 平面占位，并非 3D 宝石体 Z 轴高度，传 0f 由 CardGemLayoutMath 按实测高宽比稳定推导
            MeasureGemRectDimensions(_gemScratchOrdered[0], hlg, out float rawGemW, out float measuredRawH);
            float rawGemH = is3DGroup ? 0f : measuredRawH;

            var plan = CardGemLayoutMath.ComputeLayout(
                slotWidth,
                _gemScratchOrdered.Count,
                rawGemW,
                rawGemH,
                defaultSpacing);

            if (!plan.IsMultiRow || plan.Placements.Length != _gemScratchOrdered.Count)
            {
                if (state.IsMultiRowApplied)
                {
                    RestoreCardGemSingleRowLayout(group, hlg, state, resetAllChildrenDefault: false);
                }
                return;
            }

            // 停用 HorizontalLayoutGroup 防止帧末 Canvas 重建覆写双排坐标
            if (hlg.enabled)
            {
                hlg.enabled = false;
            }

            Transform groupTr = hlg.transform;
            RectTransform groupRt = groupTr as RectTransform;
            float centerX = 0f;
            float base2DY = 0f;
            if (groupRt != null)
            {
                Rect gr = groupRt.rect;
                centerX = gr.x + gr.width * 0.5f;
                if (!is3DGroup)
                {
                    base2DY = CardGemLayoutMath.ComputeBaselineCenterY(
                        gr.y,
                        gr.height,
                        (int)hlg.childAlignment,
                        plan.EffectiveGemHeight);
                }
            }
            // 3D XZ 平面屏面向上符号校准（标准朝向 groupTr.forward.z > 0 -> +1f，防父节点绕 X/Y 翻转）
            float screenUpZSign = (is3DGroup && groupTr != null && Vector3.Dot(groupTr.forward, Vector3.forward) < 0f) ? -1f : 1f;

            for (int i = 0; i < _gemScratchOrdered.Count; i++)
            {
                var gem = _gemScratchOrdered[i];
                var slot = plan.Placements[i];
                int childId = gem.GetInstanceID();
                Vector3 baseScale = state.ChildBaselineScales.TryGetValue(childId, out var bs) ? bs : Vector3.one;
                Transform tr = gem.transform;
                Vector3 basePos = state.ChildBaselinePositions.TryGetValue(childId, out var bp) ? bp : tr.localPosition;

                float rectCenterX = 0f;
                float rectCenterY = 0f;
                if (tr is RectTransform gemRt)
                {
                    Rect r = gemRt.rect;
                    rectCenterX = r.x + r.width * 0.5f;
                    rectCenterY = r.y + r.height * 0.5f;
                }

                var projected = CardGemLayoutMath.ProjectPlacementToLocalTransform(
                    slot,
                    is3DXzPlane: is3DGroup,
                    baseScaleX: baseScale.x,
                    baseScaleY: baseScale.y,
                    baseScaleZ: baseScale.z,
                    baselinePosY: basePos.y,
                    baselinePosZ: basePos.z,
                    centerX: centerX,
                    base2DY: base2DY,
                    rectCenterX: rectCenterX,
                    rectCenterY: rectCenterY,
                    screenUpZSign: screenUpZSign);

                tr.localScale = new Vector3(projected.ScaleX, projected.ScaleY, projected.ScaleZ);
                tr.localPosition = new Vector3(projected.PosX, projected.PosY, projected.PosZ);
            }

            state.IsMultiRowApplied = true;
            state.LastSlotWidth = slotWidth;
            state.LastVisibleCount = _gemScratchOrdered.Count;

            int applied = Interlocked.Increment(ref _cardGemTwoRowAppliedCount);
            if (applied <= 6 || (applied % 50) == 0)
            {
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[BUG-N06][CardGemLayout] 已切换双排紧凑布局 (type={group.GetType().Name}, slots={slotWidth}, gems={plan.VisibleGemCount}, rows={plan.TopRowCount}+{plan.BottomRowCount}, scale={plan.UniformScale:F2}, count={applied})");
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("CompatAuditPatch:TryApplyCardGemLayout", diagEx); }
        finally
        {
            _gemScratchOrdered.Clear();
        }
    }

    private static void CaptureSingleChildBaseline(CardGemControllerBase gem, GemGroupLayoutBaseline state)
    {
        if (gem == null || !gem || state == null) return;
        int childId = gem.GetInstanceID();
        Transform tr = gem.transform;
        if (!state.ChildBaselineScales.ContainsKey(childId))
        {
            Vector3 baseScale = tr.localScale;
            if (Mathf.Abs(baseScale.x) < 0.01f) baseScale.x = 1f;
            if (Mathf.Abs(baseScale.y) < 0.01f) baseScale.y = 1f;
            if (Mathf.Abs(baseScale.z) < 0.01f) baseScale.z = 1f;
            state.ChildBaselineScales[childId] = baseScale;
        }
        if (!state.ChildBaselinePositions.ContainsKey(childId))
        {
            state.ChildBaselinePositions[childId] = tr.localPosition;
        }
    }

    private static void CaptureAllChildBaselines(CardGemGroupBase group, GemGroupLayoutBaseline state)
    {
        if (group == null || !group || state == null) return;
        if (group is CardGemGroupController)
        {
            if (_gemCtrlArrayField?.GetValue(group) is CardGemController[] arr)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    CaptureSingleChildBaseline(arr[i], state);
                }
            }
        }
        else if (group is CardGemSpriteGroupController)
        {
            if (_gemSpriteArrayField?.GetValue(group) is CardGemSpriteController[] arr)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    CaptureSingleChildBaseline(arr[i], state);
                }
            }
        }
    }

    private static void RestoreCardGemSingleRowLayout(
        CardGemGroupBase group,
        HorizontalLayoutGroup hlg,
        GemGroupLayoutBaseline state,
        bool resetAllChildrenDefault)
    {
        if (group == null || !group || state == null) return;

        if (group is CardGemGroupController)
        {
            // 1) 显式还原全部 3D 宝石槽位的基线 localPosition.y / localPosition.z（HLG 重启后不会自动重置 Z，防池化复用 Z 漂移）
            // 2) 对隐藏或全清节点通过 SetGemSize(Default) 恢复默认缩放与文字比例（可见节点已由原版 UpdateGemSizes 写好）
            if (_gemCtrlArrayField?.GetValue(group) is CardGemController[] arr)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    var g = arr[i];
                    if (g == null || !g) continue;
                    int cid = g.GetInstanceID();
                    if (state.ChildBaselinePositions.TryGetValue(cid, out var bp))
                    {
                        Vector3 lp = g.transform.localPosition;
                        lp.y = bp.y;
                        lp.z = bp.z;
                        g.transform.localPosition = lp;
                    }
                    if (_gemCtrlSetGemSizeMethod != null && (resetAllChildrenDefault || !g.gameObject.activeSelf))
                    {
                        _gemCtrlSetGemSizeMethod.Invoke(g, new object[] { CardGemController.GemVisualSettingType.Default });
                    }
                }
            }
        }
        else if (group is CardGemSpriteGroupController)
        {
            if (_gemSpriteArrayField?.GetValue(group) is CardGemSpriteController[] arr)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    var g = arr[i];
                    if (g == null || !g) continue;
                    int cid = g.GetInstanceID();
                    Vector3 origScale = state.ChildBaselineScales.TryGetValue(cid, out var bs) ? bs : Vector3.one;
                    g.transform.localScale = origScale;
                    if (state.ChildBaselinePositions.TryGetValue(cid, out var bp))
                    {
                        Vector3 lp = g.transform.localPosition;
                        lp.y = bp.y;
                        lp.z = bp.z;
                        g.transform.localPosition = lp;
                    }
                }
            }
            if (hlg != null && hlg && state.HasDefaultSpacing)
            {
                hlg.spacing = state.DefaultSpacing;
            }
        }

        if (hlg != null && hlg)
        {
            hlg.enabled = state.OrigHlgEnabled;
            if (hlg.transform is RectTransform groupRt && groupRt.gameObject.activeInHierarchy)
            {
                LayoutRebuilder.MarkLayoutForRebuild(groupRt);
                LayoutRebuilder.ForceRebuildLayoutImmediate(groupRt);
            }
        }

        state.IsMultiRowApplied = false;
    }

    private static int ResolveCardSlotWidthForGemGroup(CardGemGroupBase group)
    {
        Card card = group.CardData;
        int cardSize = card != null ? (int)card.Size : 1;
        int visualSize = 0;
        bool isTiny = false;
        int templateSize = 0;

        if (card != null)
        {
            if (card.Attributes != null
                && card.Attributes.TryGetValue(ECardAttributeType.Tiny, out int tinyVal)
                && tinyVal > 0)
            {
                isTiny = true;
            }
            if (card.Template != null)
            {
                templateSize = (int)card.Template.Size;
            }
        }

        // 若挂载于 ItemController / RecapItemVisualController 下，读取物理渲染卡框尺寸作保守校验
        Transform cur = group.transform;
        for (int hop = 0; hop < 4 && cur != null; hop++)
        {
            var visuals = cur.GetComponent<ItemVisualsController>();
            if (visuals != null)
            {
                visualSize = (int)visuals.GetCardSize();
                break;
            }
            if (_itemCtrlVisualsFieldForGem != null)
            {
                var itemCtrl = cur.GetComponent(_itemCtrlVisualsFieldForGem.DeclaringType);
                if (itemCtrl != null && _itemCtrlVisualsFieldForGem.GetValue(itemCtrl) is ItemVisualsController iv && iv != null)
                {
                    visualSize = (int)iv.GetCardSize();
                    break;
                }
            }
            cur = cur.parent;
        }

        return CardGemLayoutMath.ResolveEffectiveSlotWidth(cardSize, visualSize, isTiny, templateSize);
    }

    private static void MeasureGemRectDimensions(
        CardGemControllerBase sampleGem,
        HorizontalLayoutGroup hlg,
        out float rawW,
        out float rawH)
    {
        rawW = 0f;
        rawH = 0f;
        if (sampleGem == null || !sampleGem) return;

        if (sampleGem.transform is RectTransform rt)
        {
            Rect r = rt.rect;
            rawW = Mathf.Abs(r.width);
            rawH = Mathf.Abs(r.height);
        }

        if (rawW <= 0.001f || (hlg != null && hlg.childControlWidth))
        {
            var le = sampleGem.GetComponent<LayoutElement>();
            if (le != null)
            {
                if (le.preferredWidth > 0.001f) rawW = le.preferredWidth;
                else if (rawW <= 0.001f && le.minWidth > 0.001f) rawW = le.minWidth;

                if (le.preferredHeight > 0.001f && (rawH <= 0.001f || (hlg != null && hlg.childControlHeight)))
                {
                    rawH = le.preferredHeight;
                }
            }
        }
    }

    private static bool ShouldYieldToVanillaMultiRowGemLayoutRuntime(CardGemGroupBase group, int slotWidth, int visibleCount)
    {
        if (group == null || _gemBaseUseMultiRowField == null) return false;
        try
        {
            if (_gemBaseUseMultiRowField.GetValue(group) is not bool useMultiRow || !useMultiRow)
                return false;

            bool hasMultipleRows = false;
            if (_gemBaseHasMultipleRowsProp?.GetValue(group) is bool hm)
            {
                hasMultipleRows = hm;
            }
            else if (_gemBaseBottomRowZOffsetProp?.GetValue(group) is float zOff)
            {
                hasMultipleRows = zOff < 0f;
            }

            bool hasSmallRules = false;
            bool matchesSmallRule = false;
            if (_gemBaseSmallCardRowRulesField?.GetValue(group) is Array rulesArr && rulesArr.Length > 0)
            {
                hasSmallRules = true;
                if (slotWidth <= 1 && _gemSmallRowRuleGemCountField != null)
                {
                    for (int i = 0; i < rulesArr.Length; i++)
                    {
                        object ruleObj = rulesArr.GetValue(i);
                        if (ruleObj != null && _gemSmallRowRuleGemCountField.GetValue(ruleObj) is int rc && rc == visibleCount)
                        {
                            matchesSmallRule = true;
                            break;
                        }
                    }
                }
            }

            return ClientLifecycleDecisionMath.ShouldYieldToVanillaMultiRowGemLayout(
                useMultiRowLayout: true,
                hasMultipleGemRows: hasMultipleRows,
                hasSmallCardRowRules: hasSmallRules,
                matchesSmallCardRowRule: matchesSmallRule,
                slotWidth: slotWidth,
                visibleGemCount: visibleCount);
        }
        catch
        {
            return false;
        }
    }

    private static int CompareGemBySiblingIndex(CardGemControllerBase a, CardGemControllerBase b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null || !a) return 1;
        if (b == null || !b) return -1;
        return a.transform.GetSiblingIndex().CompareTo(b.transform.GetSiblingIndex());
    }
}
