using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed class Medal12 : MaskableGraphic
{
    public int form;

    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();
        var area = rectTransform.rect;
        var mid = area.center;
        void Face(float radius, Color tint)
        {
            int n = form == 1 || form == 2 ? 4 : form == 3 ? 6 : 48, first = vh.currentVertCount;
            vh.AddVert(mid, tint, Vector2.zero);
            for (int i = 0; i < n; i++)
            {
                float a = i * 2 * Mathf.PI / n + (form == 2 ? Mathf.PI / 4 : 0);
                if (form == 2 && i == 0) radius *= 1.26f;
                vh.AddVert(mid + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius, tint, Vector2.zero);
            }
            for (int i = 0; i < n; i++) vh.AddTriangle(first, first + 1 + (i + 1) % n, first + 1 + i);
        }
        Face(area.width * .5f, color);
        if (form != 4 && form != 2) Face(area.width * .5f - 1.6f, new Color(.115f, .068f, .04f));
    }
}

internal sealed partial class Desktop
{
    // 窗口缩放重绘样式时保留原始文本，避免重复套色
    sealed class Source12 { public string source, drawn; }
    readonly ConditionalWeakTable<TMP_Text, Source12> originals12 = new ConditionalWeakTable<TMP_Text, Source12>();

    internal string Read12(TMP_Text t)
    {
        var saved = originals12.GetOrCreateValue(t);
        if (saved.source == null || t.text != saved.drawn) saved.source = t.text ?? "";
        return saved.source;
    }

    internal void Draw12(TMP_Text t, string s) { originals12.GetOrCreateValue(t).drawn = t.text = s; }

    static readonly Regex amount12 = new Regex(@"<[^>]+>|[+-]?\d+(?:\.\d+)?%?");

    string Amounts12(string s, bool active)
    {
        if (!active) return s;
        int tint = 0;
        return amount12.Replace(s, m =>
        {
            string v = m.Value;
            if (v.StartsWith("<"))
            {
                if (v.StartsWith("<color=")) tint++;
                if (v == "</color>") tint--;
                return v;
            }
            if (tint != 0) return v;
            return Ink12(v, right14 == 4 ? "#FFF3CE" : v.EndsWith("%") ? "#F2CD87" : Gold14);
        });
    }

    void Choice12(Transform row, int st, bool airy)
    {
        var title = row.Find("Title")?.GetComponent<TMP_Text>();
        var desc = row.Find("Desc")?.GetComponent<TMP_Text>();
        if (!title) return;
        bool disabled = st < 0;
        string raw = Read12(title);
        var m = Regex.Match(raw, @"^(\d{1,2})  (.+)$");
        bool numbered = m.Success;
        string label = numbered ? m.Groups[2].Value : raw;
        int number = numbered ? int.Parse(m.Groups[1].Value) : 0;
        bool emblem = numbered;
        var edge = row.Find("ChoiceFrame13");
        if (!edge)
        {
            var node = Node("ChoiceFrame13", row);
            edge = node.transform;
            edge.SetAsFirstSibling();
            node.AddComponent<LayoutElement>().ignoreLayout = true;
            node.AddComponent<Zone13>().raycastTarget = false;
        }
        var rect = (RectTransform)edge;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        var border = edge.GetComponent<Zone13>();
        border.option = true;
        border.mode = right14;
        border.indexed = numbered;
        border.color = disabled ? Tone12("#988E82", .65f) : Tone12(st == 0 ? "#D2BE95" : Gold14);
        border.SetVerticesDirty();
        var tone = disabled ? "#9C9083" : st == 0 ? "#D8BD94" : Gold14;
        var medal = row.Find("Medal12");
        if (!medal)
        {
            var g = Node("Medal12", row);
            medal = g.transform;
            g.AddComponent<LayoutElement>().ignoreLayout = true;
            g.AddComponent<Medal12>().raycastTarget = false;
            var n = Node("Index", medal).AddComponent<TextMeshProUGUI>();
            n.raycastTarget = false;
            n.alignment = TextAlignmentOptions.Midline;
            var r = n.rectTransform;
            r.anchorMin = Vector2.zero;
            r.anchorMax = Vector2.one;
            r.offsetMin = r.offsetMax = Vector2.zero;
        }
        medal.gameObject.SetActive(emblem);
        if (emblem)
        {
            var mr = (RectTransform)medal;
            mr.anchorMin = mr.anchorMax = Vector2.up;
            mr.pivot = Vector2.up;
            mr.sizeDelta = new Vector2(28, 28);
            mr.anchoredPosition = new Vector2(8, right14 == 0 || right14 == 2 ? -4 : -7);
            var badge = medal.GetComponent<Medal12>();
            badge.form = 0;
            badge.color = Tone12(tone);
            badge.SetVerticesDirty();
            var num = medal.Find("Index").GetComponent<TMP_Text>();
            num.font = title.font;
            num.fontSharedMaterial = title.fontSharedMaterial;
            Type8(num, 15);
            num.color = right14 == 4 || right14 == 2 ? Tone12("#261504") : Tone12(tone);
            num.text = number.ToString();
        }
        var group = row.GetComponent<VerticalLayoutGroup>();
        if (group)
        {
            group.padding = new RectOffset(emblem ? (right14 == 0 || right14 == 2 ? 45 : 53) : 13, 10, 8, 10);
            group.spacing = right14 == 0 || right14 == 2 ? 12 : 5;
        }
        Type8(title, 18, true);
        title.color = Tone12(tone);
        title.alignment = right14 == 2 ? TextAlignmentOptions.Center : TextAlignmentOptions.Left;
        Draw12(title, label);
        if (desc)
        {
            Type8(desc, 15);
            desc.margin = emblem && (right14 == 0 || right14 == 2) ? new Vector4(-31, 0, 0, 0) : Vector4.zero;
            desc.color = disabled ? Tone12("#A59B93") : cream8;
            desc.alignment = title.alignment;
            desc.lineSpacing = right14 == 4 ? 6 : airy ? 21 : 10;
            string s = Read12(desc);
            if (st == 1 && !s.Contains("#7DDEAA")) s = s.Replace("已满足", "<color=#7DDEAA>已满足</color>");
            Draw12(desc, Amounts12(s, !disabled));
        }
        R14.Row(this, row, st);
    }
}
