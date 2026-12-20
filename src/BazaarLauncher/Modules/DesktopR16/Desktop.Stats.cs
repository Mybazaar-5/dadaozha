using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    static double N(object x, string k, double missing = 0) => Get(x, k) is IConvertible v ? v.ToDouble(null) : missing;
    static string Safe5(object x) => Regex.Replace(x?.ToString() ?? "", "<[^>]+>", "").Trim();
    static IEnumerable<object> List5(object x, string k) => (Get(x, k) as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>();

    static double At5(object b, string k, int sec)
    {
        var c = Get(b, k + "Curve") as float[];
        int step = (int)N(b, "StepMs");
        if (step <= 0 || c == null || c.Length == 0) return double.NaN;
        return c[Math.Min((sec * 1000 - 1) / step, c.Length - 1)];
    }

    static string Tip5(object b, string id)
    {
        var card = List5(b, "Cards").FirstOrDefault(x => id != "" && Equals(Get(x, "InstanceId"), id));
        if (card == null) return "";
        double first = N(card, "FirstCastMs", -1), count = N(card, "CastCount"), sec = N(b, "DurationMs") / 1000;
        var lines = new List<string>();
        if (first >= 0 && count > 0) lines.Add(first == 0 ? "开场触发" : $"首次触发 {first / 1000:0.#}秒");
        if (count > 0 && sec > 0)
        {
            var duration = $"前{sec:0.#}秒共{count:0.#}次";
            if (lines.Count > 0) lines[0] += "    " + duration;
            else lines.Add(duration);
        }
        if (count > 1 && sec > 0) lines.Add($"平均每 {sec / count:0.##} 秒触发一次");
        foreach (bool give in new[] { true, false })
        {
            foreach (var e in List5(b, "SynergyEdges").OrderByDescending(x => N(x, "Count")))
            {
                bool a = Equals(Get(e, "SourceId"), id), z = Equals(Get(e, "TargetId"), id);
                if (give ? !a : (!z || a)) continue;
                string eff = Get(e, "EffectType")?.ToString() switch
                {
                    "Haste" => "加速",
                    "Charge" => "充能",
                    "Freeze" => "冻结",
                    "Slow" => "减速",
                    _ => ""
                };
                var target = Safe5(Get(e, give ? "TargetName" : "SourceName"));
                double n = N(e, "Count"), ms = N(e, "DurationMs");
                if (eff == "" || target.Length == 0 || n < .1) continue;
                lines.Add("<color=#81DEDA>" + (give ? (z ? "自身" : "给「" + target + "」") : "「" + target + "」为本卡") + eff + (ms > 0 ? $"共 {ms / 1000:0.#} 秒" : $"共 {n:0.#} 次") + "</color>");
            }
        }
        return string.Join("\n", lines);
    }

    internal static void ApplyTooltipTriggerSummaryOverride(object board, string instanceId, ref string result)
    {
        try
        {
            if (self == null || string.IsNullOrEmpty(instanceId)) return;
            var s = Tip5(board, instanceId);
            if (s != "") result = s;
        }
        catch (Exception ex)
        {
            Error(ex);
        }
    }

    static readonly string[] tickets =
    {
        "5bd0a69d-420c-4cd0-93ec-07582c688a5b",
        "77c8ef2d-62c8-4214-993d-648915c93e83",
        "24dc340b-bb3d-4c9b-8715-a807c0c06a8c"
    };

    static string Schedule(object state)
    {
        int d = (int)N(state, "Day"), h = (int)N(state, "Hour"), max = (int)N(runData, "HoursInADay", 6);
        if (d < 1 || h < 1) return "";
        var p = Get(Get(runData, "Run"), "Player");
        string line = $"第{d}天 · 第{h}小时";
        var clock = runData?.Assembly.GetType("TheBazaar.ClockViewController");
        var cap = N(Get(Get(clock, "Instance"), "prestigeBarController"), "prestigeMax");
        var attr = p?.GetType().GetMethods(flags).FirstOrDefault(m => m.Name == "GetAttributeValue" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "EPlayerAttributeType");
        if (cap > 0 && attr != null && attr.Invoke(p, new[] { Enum.Parse(attr.GetParameters()[0].ParameterType, "Prestige") }) is IConvertible val)
            line += "<pos=52%>声望  " + val.ToInt32(null) + "/" + cap;
        string SlotName(int j) => j == max ? "对手" : j == 3 ? "野怪" : "商店和遭遇";
        var slots = new List<string>();
        if (h == max) slots.Add("明天第1小时 " + SlotName(1));
        for (int i = h + 1; i <= max && max <= 12; i++)
        {
            int start = i;
            while (i < max && SlotName(i + 1) == SlotName(i)) i++;
            string when = start + (start < i ? "–" + i : "") + "时";
            string kind = SlotName(i);
            slots.Add("<color=#CFA972>" + when + "</color>  " + kind);
        }
        line = self.Agenda12(line, slots);
        var own = List5(Get(state, "Board"), "Cards")
            .Concat(List5(state, "Candidates").Where(c => Equals(Get(c, "CandidateType"), "StashItem")))
            .Concat(List5(Get(state, "StashDigest"), "Items"));
        var ids = new HashSet<string>(own.Select(x => Get(x, "TemplateId")?.ToString()));
        if (InvokeOn(Get(Get(p, "Stash"), "Container"), "GetSocketableList") is IEnumerable stash)
            foreach (var x in stash) ids.Add(Get(x, "TemplateId")?.ToString());
        for (int i = 0; i < 3; i++)
        {
            if (ids.Contains(tickets[i]))
            {
                int due = new[] { 6, 9, 10 }[i];
                if (h == 1 && (d == due || d > 10)) continue;
                line += "\n持票探险 · " + new[] { "坠落地点", "神庙", "微缩世界" }[i] + "  " + (d < due ? "第" + due + "天" : d <= 10 ? "第11天起候选" : "明天候选") + " 第1小时";
            }
        }
        return line;
    }

    TMP_Text damage11, defense11, focus11;
    GameObject totals11, dayRule11, focusRule11;

    void Render11(object board, int win)
    {
        string Kpi(string label, string key, string color)
        {
            double n = At5(board, key, win);
            string value = double.IsNaN(n) ? "—" : n.ToString("0");
            return Main12(label, value, color);
        }
        damage11.text = Kpi("总伤害", "TotalDamage", "#FF9878");
        defense11.text = Kpi("总防御", "TotalDefense", "#71E6CD");
        string report = Stats(board, win, hoverId);
        int cut = report.IndexOf("<color=#FF99CE>单卡明细", StringComparison.Ordinal);
        body5.text = Details12(board, win);
        focus11.text = cut < 0 ? "" : report.Substring(cut).Replace("单卡明细   ", "");
        if (cut >= 0)
        {
            var hint = showHint15 ? Tip5(board, hoverId) : "";
            if (hint != "") focus11.text += "\n<size=93%><color=#F3D59D>" + hint + "</color></size>";
        }
        focus11.gameObject.SetActive(cut >= 0);
        Show13();
    }

    static string Stats(object b, int sec, string id)
    {
        if (b == null) return "等待棋盘数据";
        var lines = new List<string>();
        var a = At5(b, "TotalDamage", 5);
        var z = At5(b, "TotalDamage", 10);
        var total = At5(b, "TotalDamage", sec);

        double hp = N(self?.statsModule == null ? null : Get(self.statsModule, "_latestState"), "TargetDummyHealth");
        double kill = N(b, "KillTimeMs") / 1000;
        lines.Add("靶血量  " + (hp > 0 ? hp.ToString("0") : "—") + "<pos=52%>斩杀  " + (kill > 0 ? kill.ToString("0.#") + " 秒" : "未达"));
        if (!double.IsNaN(total)) lines.Add($"<size=90%><color=#E0C19A>前5秒  {a:0}<pos=32%>前10秒  {z:0}<pos=69%>秒伤  {total / sec:0}</color></size>");
        var keys = new[] { "DirectDamage", "BurnDamage", "PoisonDamage", "Shield", "EffectiveHeal", "EffectiveRegen", "EffectiveLifesteal", "HealthMaxGain" };
        var names = new[] { "直伤", "灼烧", "剧毒", "护盾", "治疗", "生命再生", "吸血", "生命上限" };
        for (int j = 0; j < 2; j++)
        {
            var group = new List<string>();
            for (int k = j == 0 ? 0 : 3; k < (j == 0 ? 3 : 8); k++)
            {
                var v = At5(b, keys[k], sec);
                if (v > 0) group.Add(names[k] + " " + v.ToString("0"));
            }
            for (int i = 0; i < group.Count; i += 2)
                lines.Add("<color=" + (j == 0 ? "#FFAD8C" : "#8EE3CE") + ">" + string.Join("<pos=52%>", group.Skip(i).Take(2)) + "</color>");
        }
        var card = List5(b, "Cards").FirstOrDefault(x => !string.IsNullOrEmpty(id) && Equals(Get(x, "InstanceId"), id) && Get(x, "IsSkill") is not true);
        if (card != null)
        {
            lines.Add("<color=#FF99CE>单卡明细   " + Safe5(Get(card, "Name")) + "</color>");
            bool any = false;
            foreach (string k in new[] { "Damage", "Defense" })
            {
                var n = N(card, sec == 60 ? k : k + sec, double.NaN);
                if (double.IsNaN(n)) { lines.Add("本机服务未提供分时数据，请切至60秒"); any = true; break; }
                if (n <= 0) continue;
                var sum = At5(b, "Total" + k, sec);
                string kind = k == "Damage" ? "伤害" : "防御";
                lines.Add((k == "Damage" ? "本卡直伤" : "本卡防御") + n.ToString(" 0") + (sum > 0 ? "<pos=52%>占总" + kind + " " + (n / sum < .0005 ? "<0.1%" : (100 * n / sum).ToString("0.#") + "%") : ""));
                any = true;
            }
            if (!any) lines.Add("本卡直伤 0    本卡防御 0");
        }
        return string.Join("\n", lines);
    }

    object banner5;

    void Banner5()
    {
        if (statsModule == null || hover7 != null) return;
        var p = Get(statsModule, "_activePreview");
        if (p != null && (Safe5(Get(p, "ActionNote")).StartsWith("选择事件") || Safe5(Get(p, "CandidateType")).Contains("Event")) && N(p, "DeltaDamage") == 0 && N(p, "DeltaDefense") == 0 && N(p, "DeltaKillTimeMs") == 0)
        {
            if (Get(statsModule, "_previewBannerGo") is GameObject block && block && block.activeSelf) block.SetActive(false);
            return;
        }
        if (p == banner5 && Get(statsModule, "_previewBannerTitleText") is TMP_Text existing && existing && existing.text.StartsWith("预览 ")) return;
        banner5 = p;
        if (p == null || Get(p, "Ok") is not true || Get(p, "ActionKind")?.ToString() is "CannotFit" or "NoCombatEffect") return;
        if (Get(statsModule, "_previewBannerTitleText") is not TMP_Text title || !title || Get(statsModule, "_previewBannerDetailText") is not TMP_Text text || !text) return;
        string name = Safe5(Get(p, "CandidateName"));
        if (name == "") return;
        double sec = N(p, "HorizonSec"), a = N(p, "DeltaDamage"), b = N(p, "DeltaDefense"), d = N(p, "DeltaKillTimeMs");
        title.text = "预览 " + name + (sec > 0 ? "    " + sec + "秒变化" : "");
        var note = Safe5(Get(p, "ActionNote")).Replace("」上阵「", "」\n上阵「");
        string delta = Math.Round(a) == 0 && Math.Round(b) == 0 ? "伤防不变" : $"伤害 {a:+0;-0;0}    防御 {b:+0;-0;0}";
        double old = N(p, "BaselineKillTimeMs"), next = N(p, "PreviewKillTimeMs");
        if (old > 0 && next > 0) delta += "    斩杀" + (Math.Abs(d) < 50 ? "不变" : (d < 0 ? "提前 " : "延后 ") + (Math.Abs(d) / 1000).ToString("0.#") + "秒");
        else if (next > 0) delta += "    斩杀 " + (next / 1000).ToString("0.#") + "秒";
        else if (old > 0) delta += "    未在时限内斩杀";
        text.text = Join(delta, note);
    }

    bool showHint15;
    object statsModule, statsState;
    int statsWin;
    string hoverId, statsId;
    TMP_Text date5, body5;
    GameObject root5;
    float refresh5, gap5;

    void Mount5(object m)
    {
        var go = Get(m, "_curvePanelGo") as GameObject;
        var font = Get(m, "_curveKpiDmgText") as TMP_Text;
        if (!go || !font || go == root5) return;
        var bar = go.transform.Find("HeaderBar");
        var row = go.transform.Find("CtrlRow1");
        var chartBox = go.transform.Find("ChartBox");
        if (!bar || !row || !chartBox) return;

        Debug.Log("[PC-R16] mount " + go.name + " children=" + go.transform.childCount);
        root5 = go;
        statsModule = m;
        statsState = null;
        statsWin = -1;
        banner5 = null;
        TMP_Text Make(string name, int order, float size)
        {
            var g = Node(name, go.transform);
            g.transform.SetSiblingIndex(order);
            var t = g.AddComponent<TextMeshProUGUI>();
            t.font = font.font;
            t.fontSharedMaterial = font.fontSharedMaterial;
            t.fontSize = size;
            t.color = new Color(1, .88f, .72f);
            t.raycastTarget = false;
            t.textWrappingMode = TextWrappingModes.Normal;
            t.alignment = TextAlignmentOptions.Left;
            return t;
        }
        // 保留原版面板的底板、透明度、顶栏和控件样式
        var meta = bar.Find("Meta");
        if (meta) meta.gameObject.SetActive(false);
        var hint = go.transform.Find("CtrlRow3/ChipTooltipHint");
        if (hint) { hint.SetParent(bar, false); hint.SetSiblingIndex(bar.childCount - 2); }
        var heading = bar.Find("Title")?.GetComponent<TMP_Text>();
        if (heading) { var le = heading.GetComponent<LayoutElement>() ?? heading.gameObject.AddComponent<LayoutElement>(); le.flexibleWidth = 1; }
        go.transform.Find("CtrlRow3")?.gameObject.SetActive(false);
        go.transform.Find("EnchantmentPreviewDrawer")?.gameObject.SetActive(false);
        date5 = Make("Schedule5", bar.GetSiblingIndex() + 1, 16);
        date5.color = new Color(1, .8f, .47f);
        foreach (var line in new[] { bar, row })
        {
            var group = line.GetComponent<HorizontalLayoutGroup>();
            if (group) { group.childControlHeight = true; group.childForceExpandHeight = false; group.childAlignment = TextAnchor.MiddleLeft; }
            foreach (Transform child in line)
            {
                if (!child.GetComponent<Button>()) continue;
                var buttonSize = child.GetComponent<LayoutElement>() ?? child.gameObject.AddComponent<LayoutElement>();
                buttonSize.minHeight = buttonSize.preferredHeight = 29;
                buttonSize.flexibleHeight = 0;
                buttonSize.layoutPriority = 10;
            }
        }
        var label = Make("RangeLabel", go.transform.childCount, 15);
        label.transform.SetParent(row, false);
        label.transform.SetAsFirstSibling();
        label.text = "统计时长";
        label.alignment = TextAlignmentOptions.MidlineLeft;
        label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1;

        body5 = Make("Details5", chartBox.GetSiblingIndex(), 17);
        GameObject Rule(string key, Transform before)
        {
            var line = Node(key, go.transform);
            line.transform.SetSiblingIndex(before.GetSiblingIndex());
            var im = line.AddComponent<Image>();
            im.raycastTarget = false;
            im.color = new Color(.93f, .69f, .32f, .43f);
            line.AddComponent<LayoutElement>().preferredHeight = 1;
            return line;
        }
        dayRule11 = Rule("ScheduleDivider", row);
        totals11 = Node("BattleTotals", go.transform);
        totals11.transform.SetSiblingIndex(body5.transform.GetSiblingIndex());
        var pair = totals11.AddComponent<HorizontalLayoutGroup>();
        pair.childAlignment = TextAnchor.MiddleCenter;
        pair.childForceExpandWidth = false;
        pair.childForceExpandHeight = false;
        TMP_Text Score(string key)
        {
            var t = Make(key, go.transform.childCount, 16);
            t.transform.SetParent(totals11.transform, false);
            t.alignment = TextAlignmentOptions.Center;
            var le = t.gameObject.AddComponent<LayoutElement>();
            le.minWidth = le.preferredWidth = 0;
            le.flexibleWidth = 1;
            return t;
        }
        damage11 = Score("Damage");
        var mid = Node("CenterLine", totals11.transform);
        var stroke = mid.AddComponent<Image>();
        stroke.raycastTarget = false;
        stroke.color = new Color(.93f, .69f, .32f, .38f);
        var ml = mid.AddComponent<LayoutElement>();
        ml.preferredWidth = 1;
        ml.preferredHeight = 40;
        defense11 = Score("Defense");
        focus11 = Make("SingleCard", body5.transform.GetSiblingIndex() + 1, 17);
        focusRule11 = Rule("FocusDivider", focus11.transform);
        Install12(bar, row, font);
        density10 = -1;
        nativeStack = go.GetComponent<VerticalLayoutGroup>();
        if (nativeStack) { var pad = nativeStack.padding; oldPad = new RectOffset(pad.left, pad.right, pad.top, pad.bottom); oldGap = nativeStack.spacing; }
        foreach (string key in new[] { "_previewBannerTitleText", "_previewBannerDetailText" })
        {
            if (Get(m, key) is TMP_Text text && text)
            {
                text.enableAutoSizing = false;
                text.fontSize = key.Contains("Title") ? 19 : 17;
                text.lineSpacing = 8;
                text.textWrappingMode = TextWrappingModes.Normal;
                text.overflowMode = TextOverflowModes.Overflow;
            }
        }
        StatsMode();
    }

    // 保留原 360 高度面板顶部位置与用户拖拽偏移，并在贴近底部图例时自适应缩放
    RectTransform fitRoot16;
    Vector3 natural16, applied16;

    void PinHeader7()
    {
        if (!root5 || !(root5.transform.parent is RectTransform hostRt) || hostRt.rect.height <= 0) return;
        var rt = (RectTransform)root5.transform;
        if (lastHeight10 != hostRt.rect.height) Space10();
        float floor16 = 45;
        if (!charts && primary && primary.gameObject.activeInHierarchy && Get(primary, "IsLocked") is not true)
        {
            foreach (string prop in new[] { "LegendTooltipTrayComponent", "LegendTooltipComponent" })
            {
                var legend = Get(primary, prop) as Component;
                if (!legend || !legend.gameObject.activeInHierarchy || !(legend.transform is RectTransform lt)) continue;
                var src = lt.GetComponentInParent<Canvas>();
                var dest = hostRt.GetComponentInParent<Canvas>();
                if (!src || !dest) continue;
                var p = RectTransformUtility.WorldToScreenPoint(src.renderMode == RenderMode.ScreenSpaceOverlay ? null : src.worldCamera, lt.TransformPoint(new Vector3(lt.rect.xMin, lt.rect.yMax, 0)));
                if (p.x < 0 || p.x > Screen.width * .26f || p.y < 1 || p.y > Screen.height * .55f) continue;
                if (RectTransformUtility.ScreenPointToLocalPointInRectangle(hostRt, p, dest.renderMode == RenderMode.ScreenSpaceOverlay ? null : dest.worldCamera, out var pt))
                    floor16 = Mathf.Max(floor16, pt.y - hostRt.rect.yMin + 18 - rt.anchoredPosition.y);
            }
        }
        if (fitRoot16 != rt || rt.localScale != applied16)
        {
            fitRoot16 = rt;
            natural16 = rt.localScale;
        }
        float full = rt.rect.height * natural16.y;
        float cap = hostRt.rect.height * .97f - floor16;
        float fit = charts || floor16 <= 45 || full < 1 ? 1 : Mathf.Clamp(cap / full, .75f, 1f);
        applied16 = new Vector3(natural16.x * fit, natural16.y * fit, natural16.z);
        if (rt.localScale != applied16) rt.localScale = applied16;
        float y = charts ? .5f : .5f + Math.Min(.47f, Math.Max(200f, full * fit + floor16 - hostRt.rect.height * .5f) / hostRt.rect.height);
        if (rt.anchorMin.y != y)
        {
            rt.anchorMin = new Vector2(rt.anchorMin.x, y);
            rt.anchorMax = new Vector2(rt.anchorMax.x, y);
            rt.pivot = new Vector2(0, charts ? .5f : 1f);
        }
    }

    VerticalLayoutGroup nativeStack;
    RectOffset oldPad;
    float oldGap;
    int density10 = -1;
    float lastHeight10;

    void Space10()
    {
        var rt = root5.transform.parent as RectTransform;
        float h = rt && rt.rect.height > 0 ? rt.rect.height : 1080;
        lastHeight10 = h;
        int rows = (focus11.text ?? "").Split('\n').Length + (body5.text ?? "").Split('\n').Length + (date5.text ?? "").Split('\n').Length;
        int mode = charts ? 0 : h < 840 || rows > 13 ? 1 : 2;
        if (mode == density10) return;
        density10 = mode;
        bool roomy = mode == 2;
        if (nativeStack)
        {
            nativeStack.padding = charts ? oldPad : roomy ? new RectOffset(13, 13, 12, 13) : new RectOffset(13, 13, 10, 12);
            nativeStack.spacing = charts ? oldGap : roomy ? 10 : 6;
        }
        focus11.lineSpacing = roomy ? 17 : 6;
        body5.lineSpacing = roomy ? 30 : 14;
        date5.lineSpacing = roomy ? 31 : 13;
    }

    void StatsMode()
    {
        foreach (var k in new[] { "KpiRow", "HeaderBar/Meta", "ChartBox", "CtrlRow2", "Legend", "ControlStats" })
            root5.transform.Find(k)?.gameObject.SetActive(charts);
        var controls = root5.transform.Find("CtrlRow1");
        if (controls)
        {
            foreach (Transform c in controls)
            {
                if (c.name.StartsWith("Mode_") || c.name == "Spacer") c.gameObject.SetActive(charts);
                if (c.name == "RangeLabel") c.gameObject.SetActive(!charts);
                if (c.name.StartsWith("Win_") && c.GetComponent<LayoutElement>() is LayoutElement le) le.flexibleWidth = charts ? 0 : 1;
            }
        }
        cycle12.transform.parent.gameObject.SetActive(!charts);
        detail14.transform.parent.gameObject.SetActive(!charts);
        graph12.SetActive(!charts && style12 == 3);
        totals11.SetActive(!charts);
        bool show = !charts && !string.IsNullOrEmpty(focus11.text);
        Show13();
        focus11.gameObject.SetActive(show);
        body5.gameObject.SetActive(!charts);
        date5.gameObject.SetActive(!charts);
        Space10();
    }

    void UpdateStats()
    {
        if (hoverId == statsId && Time.unscaledTime < refresh5) return;
        if (!root5 || !root5.activeInHierarchy)
        {
            refresh5 = Time.unscaledTime + .16f;
            Mount5(Get(advisor, "Instance"));
            if (!root5 || !root5.activeInHierarchy) return;
        }
        refresh5 = Time.unscaledTime + .12f;
        Find8();
        PinHeader7();
        Banner5();
        object s = Get(statsModule, "_latestState");
        int win = (int)Call(advisor, "GetConfiguredWindowSeconds");
        bool hints = Call(advisor, "IsTooltipTriggerChainFeatureEnabled") is true;
        if (hints != showHint15) { showHint15 = hints; statsId = null; statsState = null; }
        if (s == statsState && win == statsWin && hoverId == statsId && body5.gameObject.activeSelf != charts) return;
        if (!charts && hoverId != null && hoverId == statsId && !string.IsNullOrEmpty(focus11.text) && !List5(Get(s, "Board"), "Cards").Any(x => Equals(Get(x, "InstanceId"), hoverId)))
        {
            if (gap5 <= 0) gap5 = Time.unscaledTime + .30f;
            if (Time.unscaledTime < gap5) return;
        }
        gap5 = 0;
        StatsMode();
        if (!charts)
        {
            date5.text = Schedule(s);
            Render11(Get(s, "Board"), win);
            Space10();
        }
        statsState = s;
        statsWin = win;
        statsId = hoverId;
    }
}
