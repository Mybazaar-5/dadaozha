using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    int style12;
    TMP_Text cycle12;
    Transform range12, header12;
    GameObject graph12;
    Image[] fills12;
    TMP_Text[] captions12;

    string Accent12 => new[] { "#FFD48B", "#83E1D4", "#FFC481", "#F0BB70", "#E8CC94" }[style12];
    static string Ink12(string s, string hex) => "<color=" + hex + ">" + s + "</color>";
    static string Dim12(string s) => Ink12(s, "#CDB798");
    static string Num12(string s) => Ink12(s, "#FFF1D3");
    static string Pair12(string a, string b) => a + "<pos=52%>" + b;
    static string Field12(string a, string b) => Dim12(a) + "  " + Num12(b);
    static Color Tone12(string v, float a = 1)
    {
        ColorUtility.TryParseHtmlString(v, out var c);
        c.a = a;
        return c;
    }

    void Install12(Transform bar, Transform row, TMP_Text sample)
    {
        range12 = row;
        header12 = bar;
        var g = Node("LayoutChoice", bar);
        g.transform.SetSiblingIndex(bar.Find("Title").GetSiblingIndex() + 1);
        var sz = g.AddComponent<LayoutElement>();
        sz.preferredWidth = sz.minWidth = 55;
        sz.preferredHeight = 28;
        var bg = g.AddComponent<Image>();
        bg.color = new Color(.9f, .66f, .29f, .15f);
        var b = g.AddComponent<Button>();
        b.targetGraphic = bg;
        b.onClick.AddListener(() => Save14(false, (style12 + 1) % 5));
        TMP_Text Label(Transform p, string name, float size)
        {
            var node = Node(name, p);
            var t = node.AddComponent<TextMeshProUGUI>();
            t.font = sample.font;
            t.fontSharedMaterial = sample.fontSharedMaterial;
            t.fontSize = size;
            t.alignment = TextAlignmentOptions.Center;
            t.raycastTarget = false;
            var r = t.rectTransform;
            r.anchorMin = Vector2.zero;
            r.anchorMax = Vector2.one;
            r.offsetMin = r.offsetMax = Vector2.zero;
            return t;
        }
        cycle12 = Label(g.transform, "Name", 13);
        var right = Node("DetailChoice", bar);
        right.transform.SetSiblingIndex(g.transform.GetSiblingIndex() + 1);
        var le = right.AddComponent<LayoutElement>();
        le.preferredWidth = le.minWidth = 51;
        le.preferredHeight = 28;
        var btn = right.AddComponent<Button>();
        btn.targetGraphic = right.AddComponent<Image>();
        btn.targetGraphic.color = bg.color;
        btn.onClick.AddListener(() => Save14(true, (right14 + 1) % 5));
        detail14 = Label(right.transform, "Name", 13);
        graph12 = Node("DamageByTime", root5.transform);
        graph12.AddComponent<LayoutElement>().preferredHeight = 77;
        fills12 = new Image[3];
        captions12 = new TMP_Text[3];
        for (int i = 0; i < 3; i++)
        {
            var t = captions12[i] = Label(graph12.transform, "Time" + i, 15);
            t.alignment = TextAlignmentOptions.MidlineLeft;
            var r = t.rectTransform;
            r.anchorMin = new Vector2(0, 1);
            r.offsetMin = new Vector2(0, -25 * i - 24);
            r.offsetMax = new Vector2(0, -25 * i);
            var track = Node("Track", graph12.transform);
            var img = track.AddComponent<Image>();
            img.color = new Color(.95f, .8f, .55f, .12f);
            img.raycastTarget = false;
            r = img.rectTransform;
            r.anchorMin = new Vector2(.23f, 1);
            r.anchorMax = new Vector2(.75f, 1);
            r.offsetMin = new Vector2(0, -25 * i - 15);
            r.offsetMax = new Vector2(0, -25 * i - 9);
            fills12[i] = Node("Progress", track.transform).AddComponent<Image>();
            fills12[i].raycastTarget = false;
            fills12[i].color = Tone12(new[] { "#D68747", "#E9A652", "#FFE099" }[i]);
        }
        Build13();
        Arrange12();
    }

    void Switch12(int mode)
    {
        style12 = mode;
        statsWin = -1;
        density10 = -1;
        refresh5 = 0;
        rendered7 = null;
        if (root5 && cycle12) { Arrange12(); UpdateStats(); }
    }

    void Arrange12()
    {
        Label14();
        cycle12.text = "军师 " + (char)('A' + style12);
        cycle12.color = Tone12(Accent12);
        Arrange13();
        graph12.SetActive(style12 == 3 && !charts);
        totals11.GetComponent<HorizontalLayoutGroup>().spacing = style12 == 1 ? 5 : 0;
        foreach (var t in new[] { damage11, defense11 })
        {
            var im = t.transform.Find("Tint");
            if (!im)
            {
                var bg = Node("Tint", t.transform);
                im = bg.transform;
                var r = (RectTransform)im;
                r.anchorMin = Vector2.zero;
                r.anchorMax = Vector2.one;
                r.offsetMin = r.offsetMax = Vector2.zero;
                bg.AddComponent<Image>().raycastTarget = false;
            }
            im.GetComponent<Image>().color = Tone12(t == damage11 ? "#FF7541" : "#24CCAF", style12 == 1 ? .22f : style12 == 2 ? .08f : 0);
            t.margin = style12 == 1 ? new Vector4(3, 7, 3, 7) : Vector4.zero;
        }
        totals11.transform.Find("CenterLine").gameObject.SetActive(style12 != 1 && style12 != 4);
        date5.alignment = style12 == 2 ? TextAlignmentOptions.Center : TextAlignmentOptions.Left;
        body5.fontSize = style12 == 4 ? 16 : 16.5f;
        dayRule11.GetComponent<Image>().color = Tone12(Accent12, .42f);
    }

    string Agenda12(string heading, List<string> slots)
    {
        string title = Ink12("<size=113%>" + heading + "</size>", Accent12);
        if (slots.Count == 0) return title;
        if (style12 == 2)
        {
            var lines = new List<string>();
            for (int i = 0; i < slots.Count; i += 2) lines.Add(string.Join("    ·    ", slots.Skip(i).Take(2)));
            return title.Replace("<pos=52%>", "    |    ") + "\n<size=94%>" + string.Join("\n", lines) + "</size>";
        }
        if (style12 == 0)
        {
            for (int i = 0; i < slots.Count; i++)
            {
                string row = slots[i].Replace("</color>  ", "</color><pos=42%>");
                if (i == 0) row = Ink12(row, "#FFF0BE");
                title += "\n" + (style12 == 4 ? "<size=94%>" + row + "</size>" : row);
            }
            return title;
        }
        for (int i = 0; i < slots.Count; i += 2) title += "\n<size=94%>" + string.Join("<pos=52%>", slots.Skip(i).Take(2)) + "</size>";
        return title;
    }

    string Main12(string label, string value, string hue)
    {
        string v = Ink12(value, hue);
        int size = value.Length > 8 ? 110 : value.Length > 6 ? 133 : style12 == 2 ? 218 : 177;
        if (style12 == 3) return "<size=155%>" + v + "</size>\n" + Dim12("◆ " + label);
        if (style12 == 4 || style12 == 0) return Dim12(label) + "  <size=" + (value.Length > 5 ? 100 : 138) + "%>" + v + "</size>";
        string big = "<size=" + size + "%>" + v + "</size>";
        return style12 == 2 ? big + "\n" + Dim12(label) : Dim12(label) + "\n" + big;
    }

    string Details12(object b, int sec)
    {
        if (b == null) return "等待棋盘数据";
        string F(double n) => double.IsNaN(n) ? "—" : n.ToString("0");
        double hp = N(Get(statsModule, "_latestState"), "TargetDummyHealth"), kill = N(b, "KillTimeMs") / 1000;
        double a = At5(b, "TotalDamage", 5), z = At5(b, "TotalDamage", 10), all = At5(b, "TotalDamage", sec);
        var rows = new List<string>();
        string target = Field12("靶血量", hp > 0 ? F(hp) : "—"), time = Field12("斩杀", kill > 0 ? kill.ToString("0.#") + " 秒" : "未达");
        var details = new List<string>();
        var keys = new[] { "DirectDamage", "BurnDamage", "PoisonDamage", "Shield", "EffectiveHeal", "EffectiveRegen", "EffectiveLifesteal", "HealthMaxGain" };
        var labels = new[] { "直伤", "灼烧", "剧毒", "护盾", "治疗", "生命再生", "吸血", "生命上限" };
        for (int i = 0; i < keys.Length; i++)
        {
            var n = At5(b, keys[i], sec);
            if (n > 0) details.Add(Dim12(labels[i]) + "  " + Ink12(F(n), i < 3 ? "#FFBA91" : "#85DFDA"));
        }
        rows.Add(Pair12(target, time));
        if (style12 == 3)
        {
            int i = 0;
            foreach (double x in new[] { a, z, all })
            {
                var fill = fills12[i].rectTransform;
                fill.anchorMin = Vector2.zero;
                fill.anchorMax = new Vector2(all > 0 && !double.IsNaN(x) ? Mathf.Clamp01((float)(x / all)) : 0, 1);
                fill.offsetMin = fill.offsetMax = Vector2.zero;
                captions12[i].text = Dim12("前" + (i == 0 ? 5 : i == 1 ? 10 : sec) + "秒") + "<pos=79%>" + Num12(F(x));
                i++;
            }
            rows.Add(Field12("平均秒伤", F(all / sec)));
        }
        else if (style12 == 0 || style12 == 4)
        {
            rows.Add(Pair12(Field12("前5秒", F(a)), Field12("前10秒", F(z))));
            rows.Add(Field12("平均秒伤", F(all / sec)));
        }
        else rows.Add("<size=91%>" + Field12("前5秒", F(a)) + "<pos=32%>" + Field12("前10秒", F(z)) + "<pos=70%>" + Field12("秒伤", F(all / sec)) + "</size>");

        if (style12 == 4 && details.Count <= 4)
        {
            rows.Clear();
            string Row(string key, string value) => Dim12(key) + "<pos=70%>" + Num12(value);
            rows.Add(Row("靶血量", hp > 0 ? F(hp) : "—"));
            rows.Add(Row("斩杀时间", kill > 0 ? kill.ToString("0.#") + " 秒" : "未达"));
            rows.Add(Row("前 5 秒伤害", F(a)));
            rows.Add(Row("前 10 秒伤害", F(z)));
            rows.Add(Row("平均秒伤", F(all / sec)));
            for (int i = 0; i < keys.Length; i++)
            {
                var amount = At5(b, keys[i], sec);
                if (amount > 0) rows.Add(Row(labels[i], F(amount)));
            }
            return string.Join("\n", rows);
        }
        for (int i = 0; i < details.Count; i += 2) rows.Add(string.Join("<pos=52%>", details.Skip(i).Take(2)));
        return string.Join("\n", rows);
    }
}
