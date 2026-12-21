using System;
using System.Collections.Generic;
using System.Linq;
using BazaarLauncher.Core;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

/// <summary>
/// 野怪预览放大头像交互触发器：带连点保护与防拖拽误触校验，复用同一开战动作。
/// </summary>
internal sealed class Portrait178 : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IDragHandler
{
    public float enabledAt;
    public Action go;
    Vector2 start;
    bool held;
    float since;

    public void OnPointerDown(PointerEventData e)
    {
        start = e.position;
        since = Time.unscaledTime;
        held = since >= enabledAt && e.button == PointerEventData.InputButton.Left;
    }

    public void OnDrag(PointerEventData e)
    {
        held = false;
    }

    public void OnPointerUp(PointerEventData e)
    {
        bool ok = held;
        held = false;
        if (ok
            && Time.unscaledTime - since < .48f
            && (start - e.position).sqrMagnitude < 36f
            && RectTransformUtility.RectangleContainsScreenPoint((RectTransform)transform, e.position, e.pressEventCamera))
        {
            go?.Invoke();
        }
    }

    void OnDisable()
    {
        held = false;
    }
}

/// <summary>
/// PC 背包容量深底金边六边形角标底板（纯顶点绘制，无额外贴图依赖）。
/// </summary>
internal sealed class CapacityPlate178 : MaskableGraphic
{
    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();
        var r = GetPixelAdjustedRect();
        for (int i = 0; i < 2; i++)
        {
            float pad = i * .055f * r.height;
            float x = r.xMin + pad;
            float y = r.yMin + pad;
            float b = r.xMax - pad;
            float t = r.yMax - pad;
            float m = r.center.y;
            float c = (t - y) / 2f;
            Color32 ink = i == 0 ? new Color32(222, 160, 78, 255) : new Color32(40, 22, 11, 249);
            foreach (var pt in new[]
            {
                new Vector2(x, m),
                new Vector2(x + c, t),
                new Vector2(b - c, t),
                new Vector2(b, m),
                new Vector2(b - c, y),
                new Vector2(x + c, y)
            })
            {
                vh.AddVert(pt, ink, Vector2.zero);
            }
            for (int j = 1; j < 5; j++)
            {
                vh.AddTriangle(i * 6, i * 6 + j, i * 6 + j + 1);
            }
        }
    }
}

internal sealed partial class Desktop
{
    internal const string OriginalMonsterPrefKey = "ddz.pc5.original178";

    static Type _boardType178;
    int _errors178;

    // ── 原版设置页与外部模块的强类型配置桥接 ──────────────────────────────────

    internal static bool GetOriginalMonsterPreview()
        => PlayerPrefs.GetInt(OriginalMonsterPrefKey, 0) == 1;

    internal static void SetOriginalMonsterPreview(bool enabled)
    {
        PlayerPrefs.SetInt(OriginalMonsterPrefKey, enabled ? 1 : 0);
        PlayerPrefs.Save();
        if (enabled)
        {
            DismissMonsterPreviewIfOpen();
        }
    }

    internal static void DismissMonsterPreviewIfOpen()
    {
        if (self != null && self.actions5)
        {
            self.End5(false);
        }
    }

    internal static int GetStylePreset(bool right)
        => Mathf.Clamp(PlayerPrefs.GetInt(right ? "ddz.right14" : "ddz.left14", 0), 0, 4);

    internal static void SetStylePreset(bool right, int index)
    {
        int clamped = Mathf.Clamp(index, 0, 4);
        if (self != null)
        {
            self.Save14(right, clamped);
        }
        else
        {
            PlayerPrefs.SetInt(right ? "ddz.right14" : "ddz.left14", clamped);
            PlayerPrefs.Save();
        }
    }

    // ── 反射与坐标投影工具 ────────────────────────────────────────────────────

    static object Get178(object o, string n)
    {
        if (o == null) return null;
        Type type = o as Type ?? o.GetType();
        object target = o is Type ? null : o;
        return type.GetField(n, flags)?.GetValue(target) ?? type.GetProperty(n, flags)?.GetValue(target);
    }

    static object Board178
    {
        get
        {
            _boardType178 ??= GameInspector.FindTypeSafe("BoardManager");
            return Get178(_boardType178?.BaseType, "Instance");
        }
    }

    static RectTransform Rect178(string name, Transform p, Vector2 center, Vector2 size)
    {
        var o = new GameObject(name, typeof(RectTransform));
        if (p) o.layer = p.gameObject.layer;
        var r = (RectTransform)o.transform;
        r.SetParent(p, false);
        r.anchorMin = r.anchorMax = center;
        r.sizeDelta = size;
        r.anchoredPosition = Vector2.zero;
        return r;
    }

    static TMP_Text Text178(Transform p, TMP_Text source, float size)
    {
        var r = Rect178("Caption", p, new Vector2(.5f, .5f), ((RectTransform)p).sizeDelta);
        var t = r.gameObject.AddComponent<TextMeshProUGUI>();
        t.font = source.font;
        t.fontSize = size;
        t.alignment = TextAlignmentOptions.Center;
        t.color = new Color32(255, 222, 151, 255);
        t.raycastTarget = false;
        t.textWrappingMode = TextWrappingModes.NoWrap;
        return t;
    }

    static void Paint178(RectTransform r, Color32 c, bool hit = false)
    {
        var im = r.gameObject.AddComponent<Image>();
        im.color = c;
        im.raycastTarget = hit;
    }

    static Vector2 Point6(RectTransform root, Camera cam, Vector3 world)
    {
        var canvas = root.GetComponentInParent<Canvas>();
        var ui = canvas && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
        RectTransformUtility.ScreenPointToLocalPointInRectangle(root, cam.WorldToScreenPoint(world), ui, out var local);
        return local - new Vector2(root.rect.center.x, root.rect.yMin);
    }

    // 按棋盘镜头、技能槽与背包锚点将提示区及落点精准投影到画布（自动适配宽屏留黑）
    static bool Geometry6(RectTransform root, out Vector2 middle, out Vector2 span, out Vector2 stash)
    {
        middle = span = stash = default;
        var cam = Camera.main;
        var board = Board178;
        if (!cam || board == null
            || Get178(board, "playerSkillSockets") is not Array slots
            || Get178(board, "playerStashAnchor") is not Transform anchor
            || !anchor)
        {
            return false;
        }
        var low = new Vector2(float.MaxValue, float.MaxValue);
        var high = -low;
        foreach (Component slot in slots)
        {
            if (!slot) continue;
            var p = Point6(root, cam, slot.transform.position);
            low = Vector2.Min(low, p);
            high = Vector2.Max(high, p);
        }
        middle = (low + high) * .5f;
        span = high - low;
        stash = Point6(root, cam, anchor.position);
        return span.x > root.rect.height * .14f
            && span.y > 0f
            && middle.y > 0f
            && middle.y < root.rect.height * .35f;
    }

    bool Place6(RectTransform root, bool sell)
    {
        if (!Geometry6(root, out var mid, out var extent, out _)) return false;
        float unit = extent.x / 274f;
        Vector2 size = new Vector2(476f, 108f) * unit;
        if (sell)
        {
            var zone = Get178(Board178, "defaultSellZone");
            if (Get178(zone, "visuals") is GameObject vis && vis && !vis.activeInHierarchy) return false;
            size = new Vector2(784f, 140f) * unit;
            mid.y = root.rect.height - mid.y - 9f * unit;
            if (Get178(zone, "collider") is BoxCollider col && col && col.enabled)
            {
                var bounds = col.bounds;
                var cam = Camera.main;
                if (cam)
                {
                    var a = Point6(root, cam, bounds.min);
                    var b = Point6(root, cam, bounds.max);
                    float width = Mathf.Abs(a.x - b.x);
                    if (width > unit * 550f && width < unit * 950f)
                    {
                        size.x = width;
                        mid.x = (a.x + b.x) / 2f;
                    }
                }
            }
        }
        area178.sizeDelta = size;
        area178.anchoredPosition = mid;
        hint178.rectTransform.sizeDelta = size;
        hint178.fontSize = 22f * unit;
        money178.rectTransform.sizeDelta = Vector2.one * (26f * unit);
        return true;
    }

    // ── 野怪放大头像开战入口 + 0.36s 连点保护 + 屏幕坐标对齐 ──────────────────

    GameObject wild178;
    RectTransform face178;
    bool settled178;
    float ready178;
    Button fight178;

    void Face178(GameObject a)
    {
        if (!a || a == wild178) return;
        var go = a.transform.Find("Fight")?.GetComponent<Button>();
        var sample = a.GetComponentInChildren<TMP_Text>(true);
        if (!go || !sample) return;
        wild178 = a;
        var root = (RectTransform)a.transform.parent;
        if (!root) return;
        float h = root.rect.height;
        var r = Rect178("Portrait178", a.transform, new Vector2(.5f, .5f), new Vector2(.57f * h, .49f * h));
        r.position = root.TransformPoint(new Vector3(root.rect.center.x - h * .254f, root.rect.center.y + h * .13f, 0f));
        Paint178(r, new Color32(0, 0, 0, 0), true);
        var band = Rect178("Confirm", r, new Vector2(.5f, .108f), new Vector2(h * .395f, h * .058f));
        Paint178(band, new Color32(37, 17, 6, 224));
        var gold = new Color32(236, 185, 105, 255);
        Paint178(Rect178("Edge", band, new Vector2(.5f, 0f), new Vector2(.395f * h, 2f)), gold);
        foreach (int i in new[] { -1, 1 })
        {
            var blade = Rect178("Blade", band, new Vector2(.15f, .5f), new Vector2(.003f * h, .037f * h));
            blade.localEulerAngles = new Vector3(0f, 0f, i * 45f);
            Paint178(blade, gold);
            Paint178(Rect178("Guard", blade, new Vector2(.5f, .23f), new Vector2(.017f * h, .003f * h)), gold);
        }
        Text178(band, sample, .0265f * h).text = "　 点击头像进入战斗";
        go.interactable = false;
        float time = Time.unscaledTime + .36f;
        var click = r.gameObject.AddComponent<Portrait178>();
        click.enabledAt = time;
        click.go = () =>
        {
            if (a && a == wild178 && a.activeInHierarchy && go && go.IsInteractable() && Time.unscaledTime >= time)
            {
                go.onClick.Invoke();
            }
        };
        ready178 = time;
        fight178 = go;
        face178 = r;
        settled178 = false;
    }

    void Align178()
    {
        if (settled178 || !face178 || Time.unscaledTime < ready178 - .08f) return;
        var c = encounter5;
        var canvas = Get178(tip5, "LockModeCanvas") as Canvas;
        if (!c || !canvas || !canvas.worldCamera || !face178.parent || !face178.parent.parent) return;
        var root = (RectTransform)face178.parent.parent;
        var pix = canvas.worldCamera.WorldToScreenPoint(c.transform.position);
        float dx = (pix.x - Screen.width * .5f) / Screen.height;
        if (dx > -.38f && dx < -.11f)
        {
            face178.position = root.TransformPoint(new Vector3(root.rect.center.x + dx * root.rect.height, root.rect.center.y + .13f * root.rect.height, 0f));
        }
        if (Time.unscaledTime >= ready178)
        {
            settled178 = true;
            Debug.Log("[Extra178] portrait dx=" + dx);
        }
    }

    // ── 背包容量角标 + 过场/隐藏联动（Ready8） ────────────────────────────────

    TMP_Text bag178;
    GameObject back178;
    float nextCap178;
    Behaviour toy8;
    MeshRenderer[] slots8;

    bool Ready8()
    {
        if (runData == null
            || Get178(Get178(runData, "NewDayTransitionController"), "IsActive") is true
            || Get178(Get178(runData, "TransitionIn"), "IsProcessing") is true
            || Get178(Get178(runData, "TransitionOut"), "IsProcessing") is true
            || (Get178(Get178(runData, "LoadingScreenController"), "FadeAlpha") is float alpha && alpha > .01f))
        {
            return false;
        }
        var model = Get178(Board178, "activeStorageToy") as Behaviour;
        if (!model || !model.isActiveAndEnabled) return false;
        if (toy8 != model || slots8 == null)
        {
            toy8 = model;
            slots8 = Get178(model, "storageSlots") as MeshRenderer[];
            nextCap178 = 0f;
        }
        if (slots8 != null)
        {
            foreach (var r in slots8)
            {
                if (r && r.isVisible) return true;
            }
        }
        return false;
    }

    void Capacity178(object mod, bool hide)
    {
        if (hide || !Ready8())
        {
            if (back178 && back178.activeSelf) back178.SetActive(false);
            nextCap178 = 0f;
            return;
        }
        if (Time.unscaledTime < nextCap178) return;
        nextCap178 = Time.unscaledTime + .4f;
        var canvas = Get178(mod, "_hudCanvas") as Canvas;
        var sample = Get178(mod, "_curveKpiDmgText") as TMP_Text;
        var box = Get178(Get178(Get178(Get178(runData, "Run"), "Player"), "Stash"), "Container");
        if (!canvas || !sample || box == null
            || InvokeOn(box, "GetUnlockedSockets") is not bool[] bits
            || InvokeOn(box, "CountEmptySockets") is not int free)
        {
            if (back178) back178.SetActive(false);
            return;
        }
        int total = bits.Count(x => x);
        var root = (RectTransform)canvas.transform;
        if (!Geometry6(root, out var mid, out var span, out var stash))
        {
            if (back178) back178.SetActive(false);
            return;
        }
        float u = span.x / 274f;
        if (!bag178)
        {
            var r = Rect178("StashCount178", root, new Vector2(.5f, 0f), new Vector2(100f, 34f) * u);
            r.gameObject.AddComponent<CapacityPlate178>().raycastTarget = false;
            bag178 = Text178(r, sample, 21f * u);
            bag178.fontStyle = FontStyles.Bold;
            back178 = r.gameObject;
        }
        var plate = (RectTransform)back178.transform;
        plate.sizeDelta = bag178.rectTransform.sizeDelta = new Vector2(100f, 34f) * u;
        bag178.fontSize = 21f * u;
        plate.anchoredPosition = new Vector2(stash.x - 6f * u, mid.y - 38f * u);
        back178.SetActive(total > 0 && free >= 0 && free <= total);
        string value = (total - free) + " / " + total;
        if (bag178.text != value) bag178.text = value;
    }

    // ── 事件详情点空白/说明/ESC 收起 ──────────────────────────────────────────

    object pressed178;
    string dismissed178;
    Vector2 last178;
    Vector2 start178;
    float when178;

    void Event178(object mod, bool hide)
    {
        var p = Get178(mod, "_encounterPreviewGo") as GameObject;
        var mouse = Mouse.current;
        if (hide || !p || !p.activeInHierarchy || mouse == null)
        {
            pressed178 = null;
            return;
        }
        var dto = Get178(mod, "_activeEncounterPreview");
        var pos = mouse.position.ReadValue();
        if (dismissed178 != null)
        {
            if ((pos - last178).sqrMagnitude < 25f && dismissed178 == Get178(dto, "TemplateId")?.ToString())
            {
                p.SetActive(false);
                return;
            }
            dismissed178 = null;
        }
        bool inside = RectTransformUtility.RectangleContainsScreenPoint((RectTransform)p.transform, pos, null);
        if (mouse.leftButton.wasPressedThisFrame)
        {
            pressed178 = dto;
            start178 = pos;
            when178 = Time.unscaledTime;
            var sel = EventSystem.current?.currentSelectedGameObject;
            if (sel && sel.transform.IsChildOf(p.transform) && sel.GetComponentInParent<Selectable>())
            {
                pressed178 = null;
            }
            if (!inside && EventSystem.current)
            {
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = pos }, hits);
                if (hits.Exists(hit => hit.gameObject && hit.gameObject.GetComponentInParent<Selectable>()))
                {
                    pressed178 = null;
                }
            }
        }
        if ((start178 - pos).sqrMagnitude > 36f
            || Time.unscaledTime - when178 > .48f
            || mouse.scroll.ReadValue().sqrMagnitude > 0f)
        {
            pressed178 = null;
        }
        bool close = Keyboard.current?.escapeKey.wasPressedThisFrame == true
            || (mouse.leftButton.wasReleasedThisFrame && pressed178 != null && pressed178 == dto);
        if (mouse.leftButton.wasReleasedThisFrame) pressed178 = null;
        if (close)
        {
            var t = eventSource7;
            dismissed178 = Get178(dto, "TemplateId")?.ToString();
            last178 = pos;
            var parent = Get178(runData, "TooltipParentComponent");
            var tip = Get178(parent, "CardTooltipController");
            var shown = Get178(tip, "CurrentTooltipData");
            InvokeOn(mod, "DismissCurrentEncounterPreview");
            if (t && t.gameObject.activeInHierarchy && Get178(t, "IsLocked") is true) InvokeOn(t, "OnLockExitClicked");
            if (t && t.gameObject.activeInHierarchy && Get178(t, "IsDragging") is not true) InvokeOn(t, "ChangeStateAndDeselect");
            if (parent != null && Get178(tip, "CurrentTooltipData") == shown && Get178(tip, "IsNestedTooltipVisible") is not true)
            {
                if (tip != null) InvokeOn(tip, "HideInspectionBackgroundPublic");
                InvokeOn(parent, "HideCardTooltipController");
            }
        }
    }

    // ── 卡牌、物品与头像点空白收起 ────────────────────────────────────────────

    object item5;
    object tipParent5;
    Vector2 first5;
    float time5;

    void OutsideItem178(bool hide)
    {
        var mouse = Mouse.current;
        if (hide || mouse == null)
        {
            item5 = null;
            return;
        }
        var pos = mouse.position.ReadValue();
        if (mouse.leftButton.wasPressedThisFrame)
        {
            item5 = null;
            if (runData == null) return;
            tipParent5 = Get178(runData, "TooltipParentComponent");
            var tip = Get178(tipParent5, "CardTooltipController");
            var td = Get178(tip, "CurrentTooltipData");
            if (td == null) return;
            string cardTypeName = Get178(td, "CardInstance")?.GetType().Name;
            string tdTypeName = td.GetType().Name;
            if (cardTypeName != "EncounterCard"
                && cardTypeName != "ItemCard"
                && tdTypeName != "HeroLevelTooltipData"
                && tdTypeName != "PVPOpponentTooltipData"
                && Get178(td, "Monster") == null)
            {
                return;
            }
            if (EventSystem.current)
            {
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = pos }, hits);
                if (hits.Exists(hit => hit.gameObject && hit.gameObject.GetComponentInParent<Selectable>()))
                {
                    return;
                }
            }
            item5 = td;
            first5 = pos;
            time5 = Time.unscaledTime;
        }
        if (item5 == null) return;
        if ((pos - first5).sqrMagnitude > 36f
            || Time.unscaledTime - time5 > .48f
            || mouse.scroll.ReadValue().sqrMagnitude > 0f)
        {
            item5 = null;
            return;
        }
        if (!mouse.leftButton.wasReleasedThisFrame) return;
        var old = item5;
        item5 = null;
        var t = Get178(tipParent5, "CardTooltipController");
        if (t == null
            || Get178(t, "CurrentTooltipData") != old
            || Get178(tipParent5, "IsCardToCardTransitionActive") is true
            || Get178(t, "IsNestedTooltipVisible") is true)
        {
            return;
        }
        if (Get178(t, "IsLocked") is true) InvokeOn(t, "OnLockExitClicked");
        if (Get178(t, "CurrentTooltipData") == old || Get178(t, "CurrentTooltipData") == null)
        {
            InvokeOn(t, "HideInspectionBackgroundPublic");
            InvokeOn(tipParent5, "HideCardTooltipController");
        }
    }

    // ── 生命周期初始化、逐帧同步与卸载清理 ────────────────────────────────────

    void InitExtra178()
    {
        InitShop178();
        Debug.Log("[Extra178] installed");
    }

    void TickExtra178(object mod)
    {
        try
        {
            var a = actions5;
            Face178(a);
            if (a) Align178();
            if (a && a == wild178 && fight178 && Time.unscaledTime >= ready178 && !fight178.interactable)
            {
                fight178.interactable = true;
            }
            bool hide = a || wasModal16 || Get178(mod, "_wasInRun") is not true;
            Event178(mod, hide);
            Capacity178(mod, hide);
            OutsideItem178(hide);
            Shop178(mod, hide);
        }
        catch (Exception e)
        {
            if (_errors178++ < 4) Debug.LogWarning("[Extra178] " + e);
        }
    }

    void CleanupExtra178()
    {
        if (back178)
        {
            try { Destroy(back178); } catch { }
            back178 = null;
            bag178 = null;
        }
        toy8 = null;
        slots8 = null;
        wild178 = null;
        face178 = null;
        fight178 = null;
        pressed178 = null;
        item5 = null;
        tipParent5 = null;
        CleanupShop178();
    }
}
