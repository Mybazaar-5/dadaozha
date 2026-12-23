using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using TheBazaar.Tooltips;
using TheBazaar.UI.Tooltips;
using TheBazaar.Utilities;
using BazaarLauncher.Core;

namespace BazaarLauncher;

/// <summary>
/// PC 野怪预览重复词条图例（如 7 条重复“灼烧”）与副 Tooltip 残留旧 _tray 行根治补丁：
/// 1. 单入口 Harmony Prefix 拦截 LegendTooltipComponent.DrawLegendTooltips：
///    - 当次保序去重非空 (Title, Description)；
///    - append == true 时先将 _spawnedLegendRows 中当前 IsVisible == true 的行纳入已见键；
///    - 若 append == true 且去重后为空，按 returnTooltips 标志安全归还对象池一次并跳过原方法，防止误清已有可见行；
/// 2. 轻量清理副 Tooltip 在走 primaryTooltipController 追加分支或关闭时未清的自身 _tray 残留行，避免白板卡左侧露出旧词条。
/// </summary>
internal static partial class CompatAuditPatch
{
    private static FieldInfo _legendSpawnedRowsField;
    private static FieldInfo _legendRendererTrayField;
    private static FieldInfo _legendRendererControllerField;
    private static MethodInfo _cardTooltipGetDisplayModeMethod;
    private static FieldInfo _cardTooltipDisplayModeField;
    private static FieldInfo _tpcSecondaryCtrlField;
    private static int _legendTooltipDedupedCount;
    private static int _legendSecondaryTrayClearedCount;

    private static void PatchLegendTooltipFix(SafeHarmonyPatcher patcher)
    {
        try
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var legendCompType = typeof(LegendTooltipComponent);
            _legendSpawnedRowsField = legendCompType.GetField("_spawnedLegendRows", anyInst);

            var drawLegendMethod = AccessTools.Method(
                legendCompType,
                nameof(LegendTooltipComponent.DrawLegendTooltips),
                new[] { typeof(List<LegendTooltip>).MakeByRefType(), typeof(bool), typeof(bool) });
            if (drawLegendMethod != null)
            {
                patcher.TryPatchMethod(
                    drawLegendMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LegendTooltipDrawPrefix)),
                    optional: true,
                    label: "Compat.LegendTooltip.DrawLegendTooltips");
            }

            var legendRendererType = typeof(LegendRenderer);
            _legendRendererTrayField = legendRendererType.GetField("_tray", anyInst);
            _legendRendererControllerField = legendRendererType.GetField("_controller", anyInst);
            _cardTooltipGetDisplayModeMethod = typeof(CardTooltipController).GetMethod("GetDisplayMode", anyInst, null, Type.EmptyTypes, null)
                ?? typeof(BaseTooltipController).GetMethod("GetDisplayMode", anyInst, null, Type.EmptyTypes, null);
            _cardTooltipDisplayModeField = typeof(BaseTooltipController).GetField("_displayMode", anyInst);

            var renderLegendMethod = AccessTools.Method(
                legendRendererType,
                nameof(LegendRenderer.RenderLegend),
                new[] { typeof(List<LegendTooltip>).MakeByRefType(), typeof(CardTooltipController), typeof(bool) });
            if (renderLegendMethod != null)
            {
                patcher.TryPatchMethod(
                    renderLegendMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LegendRendererRenderLegendPostfix)),
                    optional: true,
                    label: "Compat.LegendTooltip.LegendRenderer.RenderLegend");
            }

            var tooltipParentType = typeof(TooltipParentComponent);
            _tpcSecondaryCtrlField = tooltipParentType.GetField("_secondaryCardTooltipController", anyInst);

            var hideSecondaryMethod = AccessTools.Method(
                tooltipParentType,
                nameof(TooltipParentComponent.HideSecondaryCardTooltipController),
                Type.EmptyTypes);
            if (hideSecondaryMethod != null)
            {
                patcher.TryPatchMethod(
                    hideSecondaryMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TooltipParentHideSecondaryPrefix)),
                    optional: true,
                    label: "Compat.LegendTooltip.HideSecondaryCardTooltipController");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchLegendTooltipFix: " + ex.Message);
        }
    }

    private static bool LegendTooltipDrawPrefix(
        LegendTooltipComponent __instance,
        ref List<LegendTooltip> tooltips,
        bool append,
        bool returnTooltips)
    {
        try
        {
            if (__instance == null) return true;

            if (tooltips == null || tooltips.Count == 0)
            {
                if (append)
                {
                    if (returnTooltips && tooltips != null)
                    {
                        TooltipPools.ReturnLegendTooltips(tooltips);
                    }
                    return false;
                }
                return true;
            }

            var seen = new HashSet<(string Title, string Description)>();

            if (append && _legendSpawnedRowsField?.GetValue(__instance) is List<LegendTooltipRowComponent> existingRows)
            {
                for (int i = 0; i < existingRows.Count; i++)
                {
                    var row = existingRows[i];
                    if (row == null || !row.IsVisible) continue;
                    string existingTitle = row.TitleText != null ? (row.TitleText.text ?? string.Empty).Trim() : string.Empty;
                    string existingDesc = row.DescriptionText != null ? (row.DescriptionText.text ?? string.Empty).Trim() : string.Empty;
                    if (existingTitle.Length > 0 || existingDesc.Length > 0)
                    {
                        seen.Add((existingTitle, existingDesc));
                    }
                }
            }

            int beforeCount = tooltips.Count;
            int writeIdx = 0;
            for (int i = 0; i < tooltips.Count; i++)
            {
                var item = tooltips[i];
                string title = (item.Title ?? string.Empty).Trim();
                string desc = (item.Description ?? string.Empty).Trim();
                if (title.Length > 0 || desc.Length > 0)
                {
                    if (!seen.Add((title, desc))) continue;
                }
                if (writeIdx != i)
                {
                    tooltips[writeIdx] = item;
                }
                writeIdx++;
            }

            if (writeIdx < beforeCount)
            {
                tooltips.RemoveRange(writeIdx, beforeCount - writeIdx);
                Interlocked.Add(ref _legendTooltipDedupedCount, beforeCount - writeIdx);
            }

            if (append && tooltips.Count == 0)
            {
                if (returnTooltips)
                {
                    TooltipPools.ReturnLegendTooltips(tooltips);
                }
                return false;
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CompatAuditPatch.LegendTooltipDrawPrefix", ex);
        }

        return true;
    }

    private static void LegendRendererRenderLegendPostfix(
        LegendRenderer __instance,
        CardTooltipController primaryTooltipController,
        bool keywordLegendEnabled)
    {
        try
        {
            if (__instance == null) return;
            // 21.1 LegendRenderer.RenderLegend 仅当 _controller.GetDisplayMode() == SecondaryUpgradeTooltip 时走主卡托盘分支；
            // 非升级副卡走自身 _tray 分支，严禁在非 SecondaryUpgradeTooltip 模式下误清副卡自身 _tray。
            bool isSecondaryUpgradeMode = IsLegendRendererSecondaryUpgradeMode(__instance);
            if (ClientLifecycleDecisionMath.ShouldClearSecondaryLegendTrayAfterRender(
                    hasPrimaryTooltipController: primaryTooltipController != null,
                    hasPrimaryLegendTray: primaryTooltipController?.LegendTooltipTrayComponent != null,
                    keywordLegendEnabled: keywordLegendEnabled,
                    isSecondaryUpgradeDisplayMode: isSecondaryUpgradeMode)
                && _legendRendererTrayField?.GetValue(__instance) is LegendTooltipComponent tray
                && tray != null)
            {
                if (ClearLegendTooltipRows(tray))
                {
                    Interlocked.Increment(ref _legendSecondaryTrayClearedCount);
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CompatAuditPatch.LegendRendererRenderLegendPostfix", ex);
        }
    }

    private static bool IsLegendRendererSecondaryUpgradeMode(LegendRenderer renderer)
    {
        try
        {
            object ctrl = _legendRendererControllerField?.GetValue(renderer);
            if (ctrl == null) return false;
            object modeObj = _cardTooltipGetDisplayModeMethod != null
                ? _cardTooltipGetDisplayModeMethod.Invoke(ctrl, null)
                : _cardTooltipDisplayModeField?.GetValue(ctrl);
            return modeObj != null && string.Equals(modeObj.ToString(), "SecondaryUpgradeTooltip", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void TooltipParentHideSecondaryPrefix(TooltipParentComponent __instance)
    {
        try
        {
            if (__instance == null) return;
            if (_tpcSecondaryCtrlField?.GetValue(__instance) is CardTooltipController secCtrl && secCtrl != null)
            {
                if (ClearLegendTooltipRows(secCtrl.LegendTooltipTrayComponent))
                {
                    Interlocked.Increment(ref _legendSecondaryTrayClearedCount);
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CompatAuditPatch.TooltipParentHideSecondaryPrefix", ex);
        }
    }

    private static bool ClearLegendTooltipRows(LegendTooltipComponent comp)
    {
        if (comp == null) return false;
        bool clearedAny = false;
        if (_legendSpawnedRowsField?.GetValue(comp) is List<LegendTooltipRowComponent> rows)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row != null && row.IsVisible)
                {
                    row.Hide();
                    clearedAny = true;
                }
            }
        }
        comp.Hide();
        return clearedAny;
    }
}
