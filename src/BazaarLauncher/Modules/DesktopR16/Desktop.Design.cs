using System;
using System.Collections.Generic;
using System.Linq;
using BazaarLauncher.Modules.Historical;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    int right14;
    TMP_Text detail14;
    internal static readonly string[] StylePresetNames = { "金框", "翠栏", "铜章", "棱格", "简报" };
    static readonly string[] hues14 = { "#FFD48B", "#83E1D4", "#FFC481", "#F0BB70", "#E8CC94" };
    string Gold14 => hues14[right14];

    void Label14()
    {
        if (detail14)
        {
            detail14.text = "详情 " + (char)('A' + right14);
            detail14.color = Tone12(Gold14);
        }
    }

    void Save14(bool side, int n)
    {
        PlayerPrefs.SetInt(side ? "ddz.right14" : "ddz.left14", n);
        PlayerPrefs.Save();
        if (side) { right14 = n; rendered7 = null; Label14(); menuKey14 = null; }
        else Switch12(n);
    }

    Component pointed14;

    internal static void OnHostCardHoverEnter(object ctrlObj, bool isSkillProxy)
    {
        try
        {
            if (!self || isSkillProxy || ctrlObj is not Component c || !c) return;
            var card = Get(c, "CardData");
            if (card?.GetType().Name != "ItemCard") return;
            self.lost16 = null;
            self.pointed14 = c;
            self.hoverId = Get(card, "InstanceId")?.ToString();
            self.refresh5 = 0;
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    internal static void OnHostCardHoverExit(object ctrlObj)
    {
        if (self && self.pointed14 == ctrlObj as Component)
        {
            self.pointed14 = null;
            self.hoverId = null;
            self.refresh5 = 0;
        }
    }

    GameObject menu14;
    string menuKey14;
    bool up14, ench14;

    static RectTransform Rect14(GameObject g, float x, float y, float w, float h)
    {
        var r = (RectTransform)g.transform;
        r.anchorMin = r.anchorMax = r.pivot = new Vector2(0, 1);
        r.anchoredPosition = new Vector2(x, -y);
        r.sizeDelta = new Vector2(w, h);
        return r;
    }

    internal TMP_Text Text14(Transform p, string s, float px)
    {
        var t = Node("Label", p).AddComponent<TextMeshProUGUI>();
        if (date5) t.font = date5.font;
        Type8(t, px);
        t.text = s;
        t.raycastTarget = false;
        t.alignment = TextAlignmentOptions.MidlineLeft;
        t.textWrappingMode = TextWrappingModes.Normal;
        return t;
    }

    internal RectTransform slot15;
    internal object state15;
    int from15, to15 = -1;

    static int Next15(string[] tiers, int at)
    {
        if (at < 0 || at >= tiers.Length) return -1;
        int pos = Array.IndexOf(order, tiers[at]);
        if (pos < 0) return -1;
        for (int j = pos + 1; j < order.Length; j++)
        {
            int i = Array.IndexOf(tiers, order[j]);
            if (i >= 0) return i;
        }
        return -1;
    }

    void Clear15()
    {
        if (menu14) menu14.SetActive(false);
        if (slot15) slot15.gameObject.SetActive(false);
        menuKey14 = null;
        state15 = null;
        to15 = -1;
    }

    void Tick14(object mod)
    {
        if (actions5 || !tooltip || !tooltip.gameObject.activeInHierarchy || lastId == null || Get(tooltip, "IsLocked") is not true)
        {
            Clear15();
            return;
        }
        hoverId = null;
        var panel = Get(tooltip, "_lockVariantPanel");
        var state = Get(tooltip, "_lockPreviewState");
        var drop = Get(panel, "_tierDropdown") as TMP_Dropdown;
        var canvas = Get(mod, "_hudCanvas") as Canvas;
        if (state == null || !canvas || !drop) { Clear15(); return; }
        var rt = (RectTransform)canvas.transform;
        bool fresh = state != state15;
        if (fresh || menuKey14 == null || !menu14 || !slot15 || drop.value != lastIndex15 || rt.rect.size != size15)
        {
            var tiers = List5(panel, "_currentTierOptions").Select(x => Get(x, "Tier")?.ToString()).ToArray();
            int at = drop.value;
            if (fresh)
            {
                Clear15();
                state15 = state;
                if (up14 && Next15(tiers, at) is int dest && dest >= 0)
                {
                    from15 = at;
                    to15 = dest;
                    drop.value = dest;
                    at = drop.value;
                }
            }
            if (to15 >= 0 && at != to15) { up14 = false; to15 = -1; }
            bool applied = to15 >= 0;
            int next = applied ? from15 : Next15(tiers, at);
            string grade = at >= 0 && at < tiers.Length ? tiers[at] : lastTier;
            string selectedStateKey = HistoricalCardIndexStore.Instance?.GetSelectedStateKey(lastId);
            var v = Variant(lastId, selectedStateKey);
            var fx = v == null ? new List<string>() : Effects(v, grade);
            var entry = InvokeOn(mod, "GetOrCreateTooltipFooter", tooltip);
            if (Get(entry, "LayoutParent") is not RectTransform parent || !parent) return;
            if (!slot15 || slot15.parent != parent)
            {
                if (slot15) Destroy(slot15.gameObject);
                slot15 = (RectTransform)Node("PreviewRow15", parent).transform;
                var le = slot15.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 72;
                le.flexibleWidth = 1;
            }
            slot15.gameObject.SetActive(next >= 0 || fx.Count > 0);
            if (menu14) { menu14.SetActive(false); Destroy(menu14); }
            menu14 = Node("Options15", rt);
            var m = Rect14(menu14, 0, 0, 460, 66);
            void Toggle(int i, string label, bool on, bool can)
            {
                float x = 14 + i * 222;
                var row = Node("Toggle", m);
                Rect14(row, x, 6, 210, 52);
                var bg = row.AddComponent<Image>();
                bg.color = right14 == 1 ? Tone12(Gold14, on ? .26f : .09f) : Color.clear;
                if (right14 == 1 || right14 == 3)
                {
                    var tab = Node("Trim", row.transform);
                    if (right14 == 1) Rect14(tab, 0, 1, 5, 50);
                    else Rect14(tab, 6, 49, 198, on ? 4 : 1);
                    tab.AddComponent<Image>().color = Tone12(Gold14, on ? .96f : .43f);
                }
                var b = row.AddComponent<Button>();
                b.targetGraphic = bg;
                b.interactable = can;
                b.onClick.AddListener(() =>
                {
                    if (state != state15 || !drop || drop.value != at || !tooltip || Get(tooltip, "IsLocked") is not true) return;
                    menuKey14 = null;
                    if (i == 1) { ench14 = !ench14; return; }
                    up14 = !applied;
                    from15 = at;
                    to15 = applied ? -1 : next;
                    drop.value = next;
                });
                var t = Text14(row.transform, label, 25);
                t.color = can ? cream8 : Color.gray;
                Rect14(t.gameObject, right14 == 2 ? 86 : right14 == 1 ? 15 : 9, 0, 121, 52);
                if (right14 == 3 || right14 == 4)
                {
                    bool plain = right14 == 4;
                    var seal = Node("Seal", row.transform);
                    Rect14(seal, plain ? 134 : 153, plain ? 0 : 7, plain ? 68 : 38, plain ? 52 : 38);
                    if (!plain)
                    {
                        var badge = seal.AddComponent<Medal12>();
                        badge.form = on && can ? 2 : 3;
                        badge.color = can ? Tone12(Gold14) : Color.gray;
                        badge.raycastTarget = false;
                    }
                    var mark = Text14(seal.transform, !can ? "—" : plain ? (on ? "已开" : "已关") : (on ? "开" : "关"), plain ? 21 : 19);
                    mark.alignment = TextAlignmentOptions.Midline;
                    mark.color = !can ? Color.gray : on && !plain ? Tone12("#301907") : on ? Tone12("#87ECCE") : Tone12("#CFB894");
                    Rect14(mark.gameObject, 0, 0, plain ? 68 : 38, plain ? 52 : 38);
                    return;
                }
                var track = Node("Switch", row.transform);
                Rect14(track, right14 == 2 ? 7 : 130, 9, 69, 34);
                var im = track.AddComponent<Image>();
                im.sprite = (drop.targetGraphic as Image)?.sprite;
                im.type = Image.Type.Sliced;
                im.color = Color.white;
                var fill = Node("Inset", track.transform);
                Rect14(fill, 3, 3, 63, 28);
                fill.AddComponent<Image>().color = on && can ? Tone12("#167365") : Tone12("#3E2B20");
                var knob = Node("Thumb", track.transform);
                Rect14(knob, on && can ? 37 : 3, 3, 29, 28);
                var thumb = knob.AddComponent<Image>();
                thumb.color = can ? (on ? Tone12("#FFE198") : Tone12("#B99D79")) : Color.gray;
                var bevel = Node("Edge", knob.transform);
                Rect14(bevel, 0, 0, 29, 28);
                var edge = bevel.AddComponent<Image>();
                edge.sprite = im.sprite;
                edge.type = Image.Type.Sliced;
                edge.fillCenter = false;
            }
            Toggle(0, "升级预览", applied, next >= 0);
            Toggle(1, "附魔预览", ench14, fx.Count > 0);
            if (rule8 && rule8.sprite)
            {
                var line = Node("Divider", m);
                Rect14(line, 10, 0, 440, 5);
                var img = line.AddComponent<Image>();
                img.sprite = rule8.sprite;
                img.raycastTarget = false;
            }
            if (ench14 && fx.Count > 0)
            {
                var card = Node("Enchantments", m);
                var cr = Rect14(card, 480, 0, 455, 600);
                card.AddComponent<Image>();
                Surface8(cr);
                var view = Node("Details", cr);
                var scroll = view.AddComponent<ScrollRect>();
                scroll.horizontal = false;
                scroll.scrollSensitivity = 38;
                scroll.movementType = ScrollRect.MovementType.Clamped;
                view.AddComponent<Image>().color = Color.clear;
                view.AddComponent<RectMask2D>();
                var copy = Text14(view.transform, string.Join(right14 == 2 ? "\n\n" : "\n", fx.Select(x => right14 == 3 ? "◆ " + x : right14 == 1 ? x.Replace("</color>  ", "</color><pos=20%>") : x)), 20);
                copy.lineSpacing = right14 == 4 ? 9 : right14 == 2 ? 4 : 21;
                copy.alignment = right14 == 2 ? TextAlignmentOptions.Top : TextAlignmentOptions.TopLeft;
                float h = copy.GetPreferredValues(copy.text, 407, Mathf.Infinity).y + 10, vis = Mathf.Min(852, h);
                scroll.viewport = Rect14(view, 24, 25, 407, vis);
                scroll.content = Rect14(copy.gameObject, 0, 0, 407, h);
                cr.sizeDelta = new Vector2(455, vis + 50);
                if (h > vis + .5f)
                {
                    var track16 = Node("ScrollRail", cr);
                    Rect14(track16, 435, 25, 4, vis);
                    var rail = track16.AddComponent<Image>();
                    rail.color = new Color(1f, .75f, .38f, .2f);
                    rail.raycastTarget = false;
                    var handle16 = Node("ScrollPosition", track16.transform);
                    float length = Mathf.Clamp(vis * vis / h, 28, vis);
                    var thumb16 = Rect14(handle16, 0, 0, 4, length);
                    var dot = handle16.AddComponent<Image>();
                    dot.color = Tone12("#DFB46C");
                    dot.raycastTarget = false;
                    scroll.onValueChanged.AddListener(pos =>
                    {
                        if (thumb16) thumb16.anchoredPosition = new Vector2(0, -(vis - length) * (1 - Mathf.Clamp01(pos.y)));
                    });
                }
            }
            menuKey14 = lastId;
            lastIndex15 = at;
            size15 = rt.rect.size;
        }
        Place15(canvas, rt, drop.IsExpanded || ((Get(panel, "_enchantmentDropdown") as TMP_Dropdown)?.IsExpanded ?? false));
    }

    int lastIndex15;
    Vector2 size15;
    readonly Vector3[] corners15 = new Vector3[4];

    void Place15(Canvas hud, RectTransform rt, bool choosing)
    {
        var source = slot15.GetComponentInParent<Canvas>();
        if (!source || !slot15.gameObject.activeInHierarchy || slot15.rect.width < 10) { menu14.SetActive(false); return; }
        menu14.SetActive(true);
        slot15.GetWorldCorners(corners15);
        Vector2 Local(Vector3 world)
        {
            var screen = RectTransformUtility.WorldToScreenPoint(source.renderMode == RenderMode.ScreenSpaceOverlay ? null : source.worldCamera, world);
            RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, screen, hud.renderMode == RenderMode.ScreenSpaceOverlay ? null : hud.worldCamera, out var p);
            return p - new Vector2(rt.rect.xMin, rt.rect.yMax);
        }
        var a = Local(corners15[1]);
        var b = Local(corners15[3]);
        float scale = Mathf.Min((b.x - a.x) / 460, (a.y - b.y) / 66);
        if (scale <= 0) { menu14.SetActive(false); return; }
        var m = (RectTransform)menu14.transform;
        m.localScale = new Vector3(scale, scale, 1);
        m.anchoredPosition = (a + b) * .5f - new Vector2(230, -33) * scale;
        if (m.Find("Enchantments") is RectTransform extra)
        {
            if (extra.gameObject.activeSelf == choosing) extra.gameObject.SetActive(!choosing);
            if (choosing) return;
            // 避让原版冷却圆标和下拉菜单点击热区
            float width = rt.rect.width / scale, height = rt.rect.height / scale, origin = m.anchoredPosition.x / scale;
            float remaining = width - origin - 478 - 16;
            bool leftRail16 = remaining < 455 * .88f;
            float avail = leftRail16 ? origin - 105 : remaining;
            float top = leftRail16 ? 148 : 18, bottom = leftRail16 ? 116 : 18;
            float k = Mathf.Min(1, Mathf.Min(avail / 455, (height - top - bottom) / extra.rect.height));
            if (k <= 0) { extra.gameObject.SetActive(false); return; }
            float y = Mathf.Clamp((height - extra.rect.height * k) * .5f, top, Mathf.Max(top, height - bottom - extra.rect.height * k));
            extra.localScale = Vector3.one * k;
            extra.anchoredPosition = new Vector2(leftRail16 ? 22 - origin : 478, -m.anchoredPosition.y / scale - y);
        }
    }
}
