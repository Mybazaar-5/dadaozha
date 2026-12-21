using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

/// <summary>每个分区单网格非交互绘制器，全部尺寸直接跟随当前 Canvas 缩放。</summary>
internal sealed class Zone13 : MaskableGraphic
{
    public int mode;
    public bool option, indexed;

    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();
        Rect r = rectTransform.rect;
        float x = r.xMin, y = r.yMin, w = r.width, h = r.height;
        if (w < 20 || h < 20) return;
        Color tint(float a) => new Color(color.r, color.g, color.b, a * color.a);
        void quad(float l, float b, float width, float height, Color c, float inset = 0)
        {
            int k = vh.currentVertCount;
            vh.AddVert(new Vector2(x + l, y + b), c, Vector2.zero);
            vh.AddVert(new Vector2(x + l + inset, y + b + height), c, Vector2.zero);
            vh.AddVert(new Vector2(x + l + width - inset, y + b + height), c, Vector2.zero);
            vh.AddVert(new Vector2(x + l + width, y + b), c, Vector2.zero);
            vh.AddTriangle(k, k + 1, k + 2);
            vh.AddTriangle(k, k + 2, k + 3);
        }
        void frame(float p, float cut, Color c)
        {
            float span = w - 2 * p;
            quad(p + cut, p, span - 2 * cut, cut, c, -cut);
            quad(p, p + cut, span, h - 2 * (p + cut), c);
            quad(p, h - p - cut, span, cut, c, cut);
        }
        var dark = new Color(.088f, .049f, .025f, .96f);
        void jewel(float a, float b)
        {
            quad(a, b - 4, 0, 4, tint(.98f), -4);
            quad(a - 4, b, 8, 4, tint(.98f), 4);
        }
        float head = option ? 36 : 28;
        if (mode == 16 || mode == 17)
        {
            frame(0, 10, new Color(.13f, .06f, .018f, .98f));
            frame(2, 9, tint(.98f));
            frame(3.5f, 8, new Color(.25f, .12f, .033f, 1));
            frame(5, 7, mode == 16 ? new Color(.95f, .62f, .17f, 1) : dark);
            quad(5, h * .5f, w - 10, h * .5f - 5, new Color(1, .89f, .59f, mode == 16 ? .38f : .05f), 7);
            quad(14, h - 7, w - 28, 2, new Color(1, .92f, .68f, .52f));
            jewel(17, h * .5f);
            jewel(w - 17, h * .5f);
            return;
        }
        if (mode == 0)
        {
            frame(0, 7, tint(.65f));
            frame(1.35f, 6, dark);
            quad(5, h - head, w - 10, head - 4, tint(.12f));
            quad(9, h - head, w - 18, 1, tint(.36f));
        }
        else if (mode == 1)
        {
            quad(0, 0, w, h, tint(.085f));
            quad(0, 0, 3, h, tint(.97f));
            quad(3, 0, w - 3, 1, tint(.35f));
            quad(3, h - 1, w - 3, 1, tint(.38f));
            if (option && indexed) { quad(3, 0, 40, h, tint(.08f)); quad(43, 5, 1, h - 10, tint(.27f)); }
            else quad(3, h - head, w - 3, head, tint(.08f));
        }
        else if (mode == 2)
        {
            frame(0, 3, tint(.48f));
            frame(1, 2, dark);
            quad(1, h - head, w - 2, head - 1, tint(.22f));
            quad(0, h - head, w, 1, tint(.63f));
            if (!option) { jewel(13, h - 14); jewel(w - 13, h - 14); }
        }
        else if (mode == 3)
        {
            frame(0, 9, tint(.45f));
            frame(1, 8, dark);
            quad(10, h - 2, w - 20, 2, tint(.92f));
            quad(10, 0, w - 20, 1, tint(.57f));
            if (option && indexed) { quad(44, 8, 1, h - 16, tint(.42f)); }
            else { quad(12, h - 28, w - 24, 1, tint(.3f)); jewel(w - 15, h - 15); }
        }
        else
        {
            if (option)
            {
                quad(0, 0, w, 1, tint(.61f));
                quad(0, 0, w, h, tint(.052f));
                if (indexed) quad(42, 7, 1, h - 14, tint(.42f));
            }
            else
            {
                quad(0, 0, w, 1, tint(.55f));
            }
        }
    }
}

internal sealed partial class Desktop
{
    Transform[] sections13;
    TMP_Text[] titles13;

    void Build13()
    {
        var contents = new[] { date5.transform, totals11.transform, body5.transform, graph12.transform, focus11.transform };
        sections13 = new Transform[5];
        titles13 = new TMP_Text[5];
        var names = new[] { "今日日程", "伤防总览", "战斗明细", "累计伤害", "单卡明细" };
        for (int i = 0; i < 5; i++)
        {
            var g = Node("Section" + i, root5.transform);
            sections13[i] = g.transform;
            g.AddComponent<Zone13>().raycastTarget = false;
            var layout = g.AddComponent<VerticalLayoutGroup>();
            layout.childForceExpandHeight = false;
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandWidth = true;
            var label = titles13[i] = Node("Caption", g.transform).AddComponent<TextMeshProUGUI>();
            label.font = date5.font;
            label.fontSharedMaterial = date5.fontSharedMaterial;
            label.fontSize = 15;
            label.text = names[i];
            label.raycastTarget = false;
            label.gameObject.AddComponent<LayoutElement>().preferredHeight = 26;
            contents[i].SetParent(g.transform, false);
        }
        dayRule11.SetActive(false);
        focusRule11.SetActive(false);
    }

    void Show13()
    {
        if (sections13 == null) return;
        for (int i = 0; i < 5; i++)
        {
            bool show = !charts && (i != 3 || style12 == 3) && (i != 4 || !string.IsNullOrEmpty(focus11.text));
            if (sections13[i].gameObject.activeSelf != show) sections13[i].gameObject.SetActive(show);
        }
    }

    void Arrange13()
    {
        var sectionOrder = new[] { 0, -1, 1, 2, 3, 4 };
        for (int i = sectionOrder.Length - 1; i >= 0; i--)
        {
            var t = sectionOrder[i] < 0 ? range12 : sections13[sectionOrder[i]];
            t.SetSiblingIndex(header12.GetSiblingIndex() + 1);
        }
        for (int i = 0; i < 5; i++)
        {
            var g = sections13[i];
            var mesh = g.GetComponent<Zone13>();
            mesh.mode = style12;
            string tone = i == 4 ? "#FF9AC7" : style12 == 1 ? new[] { "#FAD393", "#7AEFD3", "#9EC7F4", "#FFD490" }[i] : Accent12;
            mesh.color = Tone12(tone);
            mesh.SetVerticesDirty();
            var label = titles13[i];
            label.color = Tone12(tone);
            label.gameObject.SetActive(style12 != 4 || i == 4);
            label.fontStyle = style12 == 2 ? FontStyles.Bold : FontStyles.Normal;
            label.fontSize = style12 == 2 ? 17 : 15;
            label.alignment = style12 == 2 || style12 == 4 ? TextAlignmentOptions.Midline : TextAlignmentOptions.MidlineLeft;
            var stack = g.GetComponent<VerticalLayoutGroup>();
            stack.padding = new RectOffset(style12 == 1 ? 14 : 11, 10, 1, 9);
            stack.spacing = style12 == 4 ? 1 : style12 == 2 ? 8 : 5;
        }
        Show13();
        if (sections13 != null && sections13[0])
        {
            var first = sections13[0];
            first.Find("Caption")?.gameObject.SetActive(false);
            var mesh = first.GetComponent<Graphic>();
            if (mesh) mesh.enabled = false;
            if (first.GetComponent<VerticalLayoutGroup>() is VerticalLayoutGroup firstLayout)
                firstLayout.padding = new RectOffset(5, 5, 5, 4);
            if (date5)
            {
                date5.fontSize = 17.5f;
                date5.alignment = TextAlignmentOptions.Left;
            }
        }
    }
}
