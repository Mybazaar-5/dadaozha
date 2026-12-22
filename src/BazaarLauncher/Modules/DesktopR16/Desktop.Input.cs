using System;
using System.Collections.Generic;
using System.Linq;
using BazaarLauncher.Core;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    SafeHarmonyPatcher _patcher;

    void Install5()
    {
        style12 = Mathf.Clamp(PlayerPrefs.GetInt("ddz.left14", 0), 0, 4);
        right14 = Mathf.Clamp(PlayerPrefs.GetInt("ddz.right14", 0), 0, 4);
        autoPack = Pref("pack");
        charts = Pref("chart");
        runData = AccessTools.TypeByName("TheBazaar.Data");
        var assembly = runData?.Assembly;
        app5 = assembly?.GetType("TheBazaar.AppState");
        baseCard = assembly?.GetType("CardController");

        _patcher = new SafeHarmonyPatcher("desktop.r16");

        var ptrParams = new[] { typeof(PointerEventData) };

        _patcher.TryPatch(
            "TheBazaar.UI.CardPreviewBase",
            "OnPointerEnter",
            parameterTypes: ptrParams,
            postfix: AccessTools.Method(typeof(Desktop), nameof(EnterWild16)),
            label: "DesktopR16.CardPreviewBase.OnPointerEnter");

        _patcher.TryPatch(
            "TheBazaar.UI.CardPreviewBase",
            "OnPointerExit",
            parameterTypes: ptrParams,
            postfix: AccessTools.Method(typeof(Desktop), nameof(LeaveWild16)),
            label: "DesktopR16.CardPreviewBase.OnPointerExit");

        _patcher.TryPatch(
            "TheBazaar.UI.RoosterNotification",
            "SetNumber",
            parameterTypes: new[] { typeof(int) },
            prefix: AccessTools.Method(typeof(Desktop), nameof(Badge5)),
            label: "DesktopR16.RoosterNotification.SetNumber");

        var hbType = assembly?.GetType("TheBazaar.HealthBarController");
        var hbParams4 = new[] { typeof(uint), typeof(uint), typeof(bool), typeof(bool) };
        var hbParams3 = new[] { typeof(uint), typeof(uint), typeof(bool) };
        var hbParams = hbType?.GetMethod("UpdateMaxHealth", flags, null, hbParams4, null) != null
            ? hbParams4
            : hbParams3;

        _patcher.TryPatch(
            "TheBazaar.HealthBarController",
            "UpdateMaxHealth",
            parameterTypes: hbParams,
            prefix: AccessTools.Method(typeof(Desktop), nameof(Health5)),
            label: "DesktopR16.HealthBarController.UpdateMaxHealth");

        // EncounterController.ProceedClick 已由 CompatAuditPatch.UpperAreaRootFix 唯一挂载并委托至 OnEncounterProceedClick；
        // ItemController.DoDrop（Code178-R8 快捷买入）统一由本 Patcher 托管，卸载自动释放。
        InitExtra178();
        _patcher.LogSummary("[DesktopR16] 补丁安装汇总");
    }

    void DisposePatcher()
    {
        var old = _patcher;
        _patcher = null;
        try { old?.Dispose(); } catch { }
    }

    static void Badge5(Component __instance, ref int __0)
    {
        if (__instance && __instance.transform.parent && __instance.transform.parent.name.StartsWith("BtnContainer_PrizePass", StringComparison.Ordinal))
            __0 = 0;
    }

    Component encounter5, tip5;
    object monsterCard5;
    GameObject actions5;
    float opened5;
    bool sent5;

    internal static bool OnEncounterProceedClick(Component encounterCtrl, PointerEventData eventData)
    {
        if (!self || eventData == null || eventData.button != PointerEventData.InputButton.Left) return true;
        try { return self.Preview5(encounterCtrl, eventData); }
        catch (Exception e) { Error(e); self.End5(false); return false; }
    }

    static bool Choose5(Component __instance, PointerEventData __0) => OnEncounterProceedClick(__instance, __0);

    bool Preview5(Component c, PointerEventData ev)
    {
        if (Pref("original178")) return true;
        var data = Get(c, "CurrentTooltipData");
        var card = Get(c, "CardData");
        if (card?.GetType().Name != "CombatEncounterCard" || data?.GetType().Name != "CardTooltipData" || Get(data, "Monster") == null || Get(data, "CardInstance") != card || !Selected5(card)) return true;
        if (actions5 || Time.unscaledTime < cooldown5 || pending16 == c) return false;
        if (Get(runData, "IsStorageOpen") is true || Get(c, "IsLockedToSocket") is true) return true;
        if (InvokeOn(c, "CanSelectEncounter") is not true) return false;
        if (Get(c, "IsCardVisible") is false) return false;
        check16 = new PointerEventData(EventSystem.current) { button = ev.button, position = ev.position, pointerId = ev.pointerId };
        pending16 = c;
        requested16 = card;
        expire16 = Time.unscaledTime + .85f;
        asked16 = false;
        Pump16();
        return false;
    }

    Component pending16;
    object requested16;
    float expire16;
    bool asked16;
    PointerEventData check16;

    void Pump16()
    {
        var c = pending16;
        var card = requested16;
        if (!c || !c.gameObject.activeInHierarchy || Time.unscaledTime >= expire16 || Get(c, "CardData") != card || !Selected5(card) || Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            pending16 = null;
            requested16 = null;
            check16 = null;
            return;
        }
        if (InvokeOn(c, "CanSelectEncounter") is not true || InvokeOn(c, "CanBeClicked", check16) is not true) return;
        var data = Get(c, "CurrentTooltipData");
        if (Get(data, "Monster") == null || Get(data, "CardInstance") != card) return;
        var tip = Get(c, "CardTooltipController") as Component;
        if (!tip || Get(Get(tip, "CurrentTooltipData"), "CardInstance") != card || !tip.gameObject.activeInHierarchy)
        {
            if (!asked16 && Get(tip, "IsLocked") is not true)
            {
                asked16 = true;
                AccessTools.Method(baseCard, "ShowTooltips", Type.EmptyTypes)?.Invoke(c, null);
            }
            return;
        }
        var mod = Get(advisor, "Instance");
        var canvas = Get(mod, "_hudCanvas") as Canvas;
        var font = Get(mod, "_curveKpiDmgText") as TMP_Text;
        if (!canvas || !canvas.isActiveAndEnabled || !font) return;
        pending16 = null;
        requested16 = null;
        check16 = null;
        if (Get(tip, "IsLocked") is not true) InvokeOn(tip, "LockTooltipToggle");
        if (Get(tip, "IsLocked") is not true) return;
        tip5 = tip;
        encounter5 = c;
        monsterCard5 = card;
        opened5 = Time.unscaledTime;
        sent5 = false;
        primary = tip;
        lastView = seenMonster = data;
        monsterStart = 0;
        triedMonster = false;
        actions5 = Node("WildPreview5", canvas.transform);
        var tr = (RectTransform)actions5.transform;
        tr.anchorMin = tr.anchorMax = tr.pivot = new Vector2(1, 0);
        tr.sizeDelta = new Vector2(238, 122);
        tr.anchoredPosition = new Vector2(-38, 54);

        for (int i = 0; i < 2; i++)
        {
            bool go = i == 0;
            var b = Node(go ? "Fight" : "Back", tr);
            var rect = (RectTransform)b.transform;
            rect.anchorMin = new Vector2(0, go ? .45f : 0);
            rect.anchorMax = new Vector2(1, go ? 1 : .45f);
            rect.offsetMin = new Vector2(5, 4);
            rect.offsetMax = new Vector2(-5, -4);
            var image = b.AddComponent<Zone13>();
            image.mode = go ? 16 : 17;
            image.color = go ? Tone12("#FFCE68") : Tone12("#BE9358");
            var btn = b.AddComponent<Button>();
            btn.targetGraphic = image;
            btn.onClick.AddListener(() => End5(go));
            var label = Node("Label", rect).AddComponent<TextMeshProUGUI>();
            label.font = font.font;
            Type8(label, go ? 25 : 20, true);
            label.alignment = TextAlignmentOptions.Center;
            label.color = go ? new Color(.16f, .08f, .015f) : Tone12("#FFE3B7");
            label.text = go ? "进入战斗" : "返回选择";
            label.raycastTarget = false;
            label.rectTransform.anchorMin = Vector2.zero;
            label.rectTransform.anchorMax = Vector2.one;
            label.rectTransform.offsetMin = label.rectTransform.offsetMax = Vector2.zero;
        }
    }

    float cooldown5;
    Component nested16;

    static void EnterWild16(Component __instance)
    {
        if (self && self.actions5) self.nested16 = __instance;
    }

    static void LeaveWild16(Component __instance)
    {
        if (self && self.nested16 == __instance) self.nested16 = null;
    }

    bool ReadingWild16() => nested16 && nested16.gameObject.activeInHierarchy;

    static bool Selected5(object card)
    {
        string id = Get(card, "InstanceId")?.ToString();
        return !string.IsNullOrEmpty(id) && List5(Get(runData, "CurrentState"), "SelectionSet").Any(v => string.Equals(v?.ToString(), id, StringComparison.OrdinalIgnoreCase));
    }

    bool Valid5() => tip5 && encounter5 && encounter5.gameObject.activeInHierarchy && Get(encounter5, "CardData") == monsterCard5 && Get(Get(tip5, "CurrentTooltipData"), "CardInstance") == monsterCard5 && Get(tip5, "IsLocked") is true;

    void End5(bool fight)
    {
        var t = tip5;
        var c = encounter5;
        var card = monsterCard5;
        nested16 = null;
        if (actions5) { masks5.Remove(actions5); actions5.SetActive(false); Destroy(actions5); }
        actions5 = null;
        bool valid = Valid5();
        tip5 = encounter5 = null;
        monsterCard5 = null;
        if (!valid) return;
        cooldown5 = Time.unscaledTime + .32f;
        InvokeOn(t, "OnLockExitClicked");
        if (!fight || sent5 || !Idle() || !c || Get(c, "CardData") != card || InvokeOn(c, "CanSelectEncounter") is not true) return;
        var key = Get(card, "InstanceId");
        var state = Get(app5, "CurrentState");
        if (state == null || key == null || !Selected5(card)) return;
        sent5 = true;
        InvokeOn(state, "SelectEncounterCommand", key);
    }

    readonly Dictionary<GameObject, CanvasGroup> masks5 = new Dictionary<GameObject, CanvasGroup>();

    void Mask5(object mod, string name, bool hide)
    {
        MaskObject6(Get(mod, name) as GameObject, hide);
    }

    void MaskObject6(GameObject go, bool hide)
    {
        if (!go) return;
        if (hide)
        {
            if (!masks5.ContainsKey(go))
            {
                var mask = go.AddComponent<CanvasGroup>();
                if (mask) { masks5[go] = mask; mask.blocksRaycasts = false; mask.interactable = false; mask.alpha = 0; }
            }
        }
        else if (masks5.TryGetValue(go, out var g))
        {
            masks5.Remove(go);
            if (g) { g.alpha = 1; g.blocksRaycasts = true; g.interactable = true; Destroy(g); }
        }
    }

    CanvasGroup reset6;
    float resetAlpha6;
    bool resetHits6, resetInput6;
    CanvasGroup dock6;
    float oldAlpha6;
    bool oldHits6, oldInput6;
    Type menu6;

    void Dock6(bool hide)
    {
        if (!hide && !dock6) return;
        if (hide && !dock6)
        {
            menu6 ??= typeof(CustomGameplayUI);
            var uiObj = Get(menu6, "Instance");
            if (Get(uiObj, "_isOpen") is true) return;
            dock6 = Get(uiObj, "_inRunDockCanvasGroup") as CanvasGroup;
            if (!dock6) return;
            oldAlpha6 = dock6.alpha;
            oldHits6 = dock6.blocksRaycasts;
            oldInput6 = dock6.interactable;
        }
        var owner = Get(menu6, "Instance");
        Mask5(Get(owner, "_inRunShareBtn"), "Root", hide);
        if (hide && !reset6)
        {
            reset6 = Get(owner, "_inRunQuickResetCg") as CanvasGroup;
            if (reset6) { resetAlpha6 = reset6.alpha; resetHits6 = reset6.blocksRaycasts; resetInput6 = reset6.interactable; }
        }
        if (reset6)
        {
            reset6.alpha = hide ? 0 : resetAlpha6;
            reset6.blocksRaycasts = !hide && resetHits6;
            reset6.interactable = !hide && resetInput6;
            if (!hide) reset6 = null;
        }
        if (hide) { dock6.alpha = 0; dock6.blocksRaycasts = false; dock6.interactable = false; }
        else { dock6.alpha = oldAlpha6; dock6.blocksRaycasts = oldHits6; dock6.interactable = oldInput6; dock6 = null; }
    }

    static bool EmptyStrip16(object preview)
    {
        return preview != null && N(preview, "DeltaDamage", double.NaN) == 0 && N(preview, "DeltaDefense", double.NaN) == 0 && N(preview, "DeltaKillTimeMs", double.NaN) == 0;
    }

    bool hiding5, hasDetail5, skipStrip16;
    Component popup16;
    Func<bool> settings16, dialogs16;
    float nextPopup16;
    bool wasModal16, checkedIntro16;
    Func<bool> intro16;

    bool InIntro16()
    {
        if (!checkedIntro16 && runData != null)
        {
            checkedIntro16 = true;
            var getter = runData.Assembly.GetType("SearchOpponentTransition")?.GetMethod("get_IsInTransition", flags);
            if (getter?.IsStatic == true) intro16 = Delegate.CreateDelegate(typeof(Func<bool>), getter, false) as Func<bool>;
        }
        return intro16?.Invoke() == true;
    }

    bool Modal16()
    {
        if (!popup16)
        {
            if (Time.unscaledTime < nextPopup16) return false;
            nextPopup16 = Time.unscaledTime + 1;
            var gi = runData?.Assembly.GetType("TheBazaar.GameInstance");
            popup16 = Get(Get(gi, "Instance"), "PopupManager") as Component;
            if (!popup16) return false;
            Func<bool> Bind(string name)
            {
                var getter = popup16.GetType().GetProperty(name, flags)?.GetGetMethod(true);
                return getter == null ? null : Delegate.CreateDelegate(typeof(Func<bool>), popup16, getter, false) as Func<bool>;
            }
            settings16 = Bind("IsSettingsOpen");
            dialogs16 = Bind("IsAnyPopupOpen");
        }
        return settings16?.Invoke() == true || dialogs16?.Invoke() == true;
    }

    float checkOver16, lostAt16;
    string lost16;

    void CheckHover16(object mod)
    {
        if (string.IsNullOrEmpty(hoverId) || Time.unscaledTime < checkOver16) return;
        checkOver16 = Time.unscaledTime + .1f;
        var id = hoverId;
        var c = pointed14;
        bool same = c && c.gameObject.activeInHierarchy && Get(Get(c, "CardData"), "InstanceId")?.ToString() == id;
        if (same && (Get(c, "IsDragging") is true || Get(c, "IsCursorOverCard") is not false || tooltip && Get(tooltip, "IsLocked") is true))
        {
            lost16 = null;
            return;
        }
        if (lost16 != id) { lost16 = id; lostAt16 = Time.unscaledTime; return; }
        if (Time.unscaledTime - lostAt16 < .22f) return;
        // 仅清理当前捕获项，防止新悬停已被覆盖时误清
        var sm = Get(mod, "_hoverSm");
        var captured = Get(sm, "HoveredInstanceId")?.ToString();
        if (hoverId != id) return;
        lost16 = null;
        hoverId = null;
        pointed14 = null;
        refresh5 = 0;
        if (captured == id && InvokeOn(sm, "OnHoverExit", id) is true) InvokeOn(mod, "CancelPreviewRequestAndClear");
    }

    void LateUpdate()
    {
        try { Pack5(); } catch (Exception ex) { until5 = 0; Error(ex); }
        try
        {
            if (pending16) Pump16();
            if (actions5 && (!Valid5() || Keyboard.current?.escapeKey.wasPressedThisFrame == true)) End5(false);
            var mod = Get(advisor, "Instance");
            if (mod != null)
            {
                CheckHover16(mod);
                Tick14(mod);
                R14.Watch(this);
                bool modal = Modal16() || InIntro16();
                if (modal || wasModal16)
                {
                    Mask5(mod, "_encounterPreviewGo", modal);
                    MaskObject6(menu14, modal);
                    wasModal16 = modal;
                }
                if (actions5) MaskObject6(actions5, modal || ReadingWild16());
                bool hide = modal || actions5 || menu14 && menu14.activeSelf;
                SyncEvent7(mod);
                TickExtra178(mod);
                bool detail = hide || tooltip && tooltip.gameObject.activeInHierarchy || Get(mod, "_encounterPreviewGo") is GameObject p && p && p.activeInHierarchy;
                if (detail || hasDetail5) Mask5(mod, "_combatControlGo", detail);
                Dock6(detail);
                hasDetail5 = detail;
                var skip = hide
                    || Get(mod, "_collapsedPreviewStripGo") is GameObject strip16 && strip16 && strip16.activeInHierarchy && EmptyStrip16(Get(mod, "_activePreview"))
                    || hover7 != null && eventSource7 && Get(mod, "_encounterPreviewGo") is GameObject evt16 && evt16 && evt16.activeInHierarchy;
                if (skip || skipStrip16) Mask5(mod, "_collapsedPreviewStripGo", skip);
                skipStrip16 = skip;
                if (hide || hiding5)
                {
                    Mask5(mod, "_previewBannerGo", hide);
                    Mask5(mod, "_curvePanelGo", hide);
                    Mask5(mod, "_collapsedEarGo", hide);
                    hiding5 = hide;
                }
            }
            UpdateStats();
        }
        catch (Exception e)
        {
            Error(e);
        }
    }
}
