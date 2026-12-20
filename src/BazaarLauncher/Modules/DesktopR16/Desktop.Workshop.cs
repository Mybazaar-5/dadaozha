using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BazaarLauncher.Modules.Historical;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    static volatile JObject guide;
    const int GuideTab = 87;
    object console, ui, tabButton;
    GameObject panel;
    int wishDay = 1;
    int section = 0, offset, heroIndex, level = 1, filter, epoch;
    JToken detail, record;
    JObject recent, live;
    string status = "";
    static readonly string[] heroNames = { "瓦内莎", "杜利", "皮格马利翁", "马克", "卡诺克", "朱尔斯", "斯黛尔", "双龙" };
    static readonly string[] heroCodes = { "Vanessa", "Dooley", "Pygmalien", "Mak", "Karnok", "Jules", "Stelle", "Hero8" };

    Color Paint(string name) => (Color)Get(ui.GetType(), name);
    Transform Row(Transform p) => ((GameObject)InvokeOn(ui, "CreateHorizontalRow", "GuideRow", p, 6f, 0, 0)).transform;

    object Btn(Transform p, string label, UnityAction click, bool hot = false, float width = 0)
    {
        var b = InvokeOn(ui, "CreateButton", "GuideButton", p, label, 14f, Paint(hot ? "ColGoldBtn" : "ColBtnNormal"), Paint(hot ? "ColGoldBtnHover" : "ColBtnHover"), Paint("ColCream"),
            (UnityAction)(() => { try { click(); } catch (Exception ex) { Error(ex); } }), Paint("ColGoldDim"), FontStyles.Bold, TextAlignmentOptions.Center, 6, 4);
        var root = (GameObject)Get(b, "Root");
        Call(ui.GetType(), "SetLayout", root, width > 0 ? width : 40f, width > 0 ? width : 60f, width > 0 ? 0f : 1f, 34f, 36f, -1f);
        return b;
    }

    void Txt(string text, bool title = false)
    {
        var t = (TMP_Text)InvokeOn(ui, "CreateText", "GuideText", panel.transform, text, title ? 20f : 18f, Paint(title ? "ColGold" : "ColCream"), title ? FontStyles.Bold : FontStyles.Normal, TextAlignmentOptions.Left, true, false);
        t.richText = false;
    }

    void Mount(object o)
    {
        var anchor = (GameObject)Get(o, "_normalTabContainer");
        if (!anchor || panel && console == o && panel.transform.parent == anchor.transform.parent) return;
        console = o;
        ui = Get(o, "_ui");
        var bar = ((GameObject)Get(Get(o, "_tabNormalBtn"), "Root")).transform.parent;
        panel = (GameObject)InvokeOn(ui, "CreateVerticalGroup", "GuideTab", anchor.transform.parent, 9f, 10, 8);
        panel.SetActive(false);
        tabButton = Btn(bar, "图鉴与攻略", () => InvokeOn(o, "SwitchTab", Enum.ToObject(Get(o, "_activeTab").GetType(), GuideTab)), false, 110);
        var button = ((GameObject)Get(tabButton, "Root")).transform;
        button.SetSiblingIndex(bar.Find("Spacer")?.GetSiblingIndex() ?? 3);
        SyncTab(o);
    }

    void SyncTab(object o)
    {
        if (console != o || !panel) return;
        bool active = Convert.ToInt32(Get(o, "_activeTab")) == GuideTab;
        if (active != panel.activeSelf)
        {
            panel.SetActive(active);
            if (active) DrawGuide();
        }
        Call(o.GetType(), "StyleTab", tabButton, active);
    }

    void HistoryAtlas()
    {
        var inst = HistoricalCompendiumModule.Instance;
        if (inst == null) { Txt("历史图鉴暂未加载"); return; }
        InvokeOn(console, "ClosePanel");
        inst.OpenFromMainMenu();
    }

    void SwitchGuide(int i)
    {
        keyword = "";
        section = i;
        offset = 0;
        detail = record = null;
        status = "";
        epoch++;
        DrawGuide();
    }

    string CardName(JToken id) => Str(guide?["C"]?[Str(id)]);

    void Pages(int count, int step)
    {
        if (count <= step) return;
        var nav = Row(panel.transform);
        Btn(nav, "上一页", () => { offset = Math.Max(0, offset - step); DrawGuide(); });
        Btn(nav, $"第 {offset / step + 1} / {(count + step - 1) / step} 页  ·  共 {count} 项", () => { offset = 0; DrawGuide(); });
        Btn(nav, "下一页", () => { if (offset + step < count) offset += step; DrawGuide(); });
    }

    async void ReadLocal(string op, string id = "")
    {
        int token = ++epoch;
        try
        {
            status = "正在读取本机记录…";
            DrawGuide();
            int http = 0;
            var data = await Query(op, id, x => http = x);
            if (token != epoch || !panel) return;
            status = "";
            if (data == null || op == "init" && data["cards"] == null)
                status = http == 401 || http == 403 ? "当前登录状态无法读取战报，请先登录游戏账号。"
                    : http == 404 ? "没有找到对应的战报。"
                    : op == "init" ? "未读取到棋盘，请进入对局再试。"
                    : "读取战报失败，请检查本机服务后重试。";
            if (op == "init") { live = data; var h = Array.IndexOf(heroCodes, Str(data?["hero"])); if (h >= 0) heroIndex = h; }
            if (op == "history") recent = data;
            if (op == "report") record = data;
            offset = 0;
            DrawGuide();
        }
        catch (Exception e)
        {
            Error(e);
            if (token == epoch && panel) { status = "读取失败，请稍后重试。"; DrawGuide(); }
        }
    }

    int poolPage16;
    bool keepScroll16;

    int Quality16(JToken e)
    {
        if (e["grade16"] != null) return (int)e["grade16"];
        var node = Arr(events?[Str(e["id"])]);
        if (node.Count <= 12) return 4;
        var reward = Arr(node[12]);
        var i = reward.Count > 1 && reward[1].Type == JTokenType.Integer ? (int)reward[1] : 4;
        return i >= 0 && i < 4 ? i : 4;
    }

    void Option16(string title, string value)
    {
        var box = (GameObject)InvokeOn(ui, "CreateCard", "Choice16", panel.transform, new Color(.18f, .088f, .04f, .72f), new Color(.81f, .57f, .27f, .41f), 14, 9, 4f);
        foreach (var part in new[] { title, value })
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            var label = (TMP_Text)InvokeOn(ui, "CreateText", "ChoiceLabel", box.transform, part, 18f, Paint(part == title ? "ColGold" : "ColCream"), part == title ? FontStyles.Bold : FontStyles.Normal, TextAlignmentOptions.Left, true, false);
            label.richText = false;
            label.textWrappingMode = TextWrappingModes.Normal;
            label.overflowMode = TextOverflowModes.Overflow;
        }
    }

    string keyword = "";

    void SearchGuide()
    {
        var row = Row(panel.transform);
        var input = (TMP_InputField)InvokeOn(ui, "CreateInputField", "GuideSearch", row, section == 1 ? "输入事件、商人或效果" : "输入卡牌名", keyword, 15f, 48, TMP_InputField.ContentType.Standard);
        Call(ui.GetType(), "SetLayout", input.gameObject, 120f, 200f, 1f, 34f, 36f, -1f);
        void Apply(string value) { keyword = value.Trim(); offset = 0; DrawGuide(); }
        input.onSubmit.AddListener(Apply);
        Btn(row, "搜索", () => Apply(input.text), true, 74);
        Btn(row, "清空", () => Apply(""), false, 74);
    }

    void DrawGuide()
    {
        var scroll = panel.GetComponentInParent<ScrollRect>();
        if (scroll) { scroll.StopMovement(); if (!keepScroll16) scroll.verticalNormalizedPosition = 1; }
        keepScroll16 = false;

        var p = panel.transform;
        for (int i = p.childCount - 1; i >= 0; i--) { var g = p.GetChild(i).gameObject; g.SetActive(false); Destroy(g); }
        var top = Row(p);

        var tabs = new[] { "卡牌图鉴", "商店与事件", "升级奖励", "阵容推荐", "对局复盘" };
        for (int i = 0; i < tabs.Length; i++) { int k = i; Btn(top, tabs[i], () => SwitchGuide(k), section == k); }
        if (cards == null || guide == null || events == null) { Btn(Row(p), "资料加载中，点击重试", DrawGuide); return; }
        var bar = Row(p);
        if (detail != null || record != null) Btn(bar, "返回列表", () => { detail = record = null; DrawGuide(); });
        Btn(bar, "在浏览器查看图文版  ↗", () => OpenTools(section));
        if (status != "") Txt(status);
        if (section == 1)
        {
            if (detail != null)
            {
                var variants = Rows(guide["E"]).Where(x => Str(x["n"]) == Str(detail["n"]) && (bool)x["shop"] == (bool)detail["shop"]).OrderBy(Quality16).ToList();
                Txt(Str(detail["n"]), true);
                if (variants.Count > 1)
                {
                    Transform choices = null;
                    int seq = 0;
                    foreach (var other in variants)
                    {
                        if (seq % 6 == 0) choices = Row(p);
                        int rank = Quality16(other);
                        seq++;
                        var text = rank < 4 && variants.Count(x => Quality16(x) == rank) == 1 ? new[] { "青铜", "白银", "黄金", "钻石" }[rank] : "分组 " + seq;
                        Btn(choices, text, () => { detail = other; poolPage16 = 0; DrawGuide(); }, Str(other["id"]) == Str(detail["id"]));
                    }
                }
                if (!string.IsNullOrWhiteSpace(Str(detail["d"]))) Txt(Str(detail["d"]));
                else if (!detail["pool"].HasValues && !detail["o"].HasValues) Txt("暂无固定效果说明，请以局内实际显示为准。");
                string eid = Str(detail["id"]);
                if (events["groups52"]?[eid] is JObject mix) { Txt(Str(mix["heading"]), true); Txt(Str(mix["text"])); }
                var options = Arr(detail["o"]).AsEnumerable();
                if (eid.StartsWith("3212ade4-"))
                {
                    Btn(bar, "前一天", () => { wishDay = Math.Max(1, wishDay - 1); DrawGuide(); });
                    Btn(bar, "后一天", () => { wishDay = Math.Min(20, wishDay + 1); DrawGuide(); });
                    Txt("第 " + wishDay + " 天    " + Str(events["days"]?[wishDay.ToString()]));
                    options = options.Where((x, n) => n == 0 || (n + 1) / 2 == Math.Min(10, wishDay));
                }
                foreach (var opt in options) Option16(Str(opt[0]), Str(opt[1]));
                var pool = Arr(detail["pool"]);
                if (pool.Count > 0)
                {
                    Txt((bool)detail["shop"] ? "可能供货 · 含限定物品，以本局为准" : "可能获得 · 实际范围以本局为准", true);
                    if (pool.Count > 36)
                    {
                        var pager = Row(p);
                        Btn(pager, "上一页", () => { poolPage16 = Math.Max(0, poolPage16 - 1); keepScroll16 = true; DrawGuide(); });
                        Btn(pager, $"第 {poolPage16 + 1} / {(pool.Count + 35) / 36} 页  ·  共 {pool.Count} 件", () => { poolPage16 = 0; DrawGuide(); });
                        Btn(pager, "下一页", () => { if ((poolPage16 + 1) * 36 < pool.Count) poolPage16++; keepScroll16 = true; DrawGuide(); });
                    }
                    Txt(string.Join("、", pool.Select(CardName).OrderBy(x => x, StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), false)).Skip(poolPage16 * 36).Take(36)));
                }
                return;
            }
            SearchGuide();
            var types = new[] { "全部", "商人", "事件" };
            for (int j = 0; j < 3; j++) { int f = j; Btn(bar, types[j], () => { filter = f; offset = 0; DrawGuide(); }, filter == f); }
            var list = Rows(guide["E"])
                .Where(e => Str(e["n"]) != "[奇遇事件模板]" && Str(e["n"]) != "生成测试")
                .Where(e => keyword.Length == 0 || Str(e["n"]).Contains(keyword) || Str(e["d"]).Contains(keyword) || Arr(e["o"]).Any(x => Str(x[0]).Contains(keyword) || Str(x[1]).Contains(keyword)))
                .Where(e => filter == 0 || (bool)e["shop"] == (filter == 1))
                .GroupBy(e => new { Name = Str(e["n"]), Shop = (bool)e["shop"] })
                .OrderBy(e => e.Key.Name, StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), false))
                .ToList();
            if (list.Count == 0) Txt("没有匹配的商人或事件");
            Pages(list.Count, 24);
            Transform r = null;
            int n = 0;
            foreach (var group in list.Skip(offset).Take(24))
            {
                if (n++ % 4 == 0) r = Row(p);
                var e = group.OrderBy(Quality16).First();
                string caption = group.Key.Name + (group.Count() > 1 ? "  ·  " + group.Count() + "组" : "");
                Btn(r, caption, () =>
                {
                    poolPage16 = 0;
                    detail = e;
                    wishDay = Math.Max(1, Math.Min(20, (int?)Get(Get(Get(advisor, "Instance"), "_latestState"), "Day") ?? 1));
                    DrawGuide();
                });
            }
        }
        else if (section == 2)
        {
            Btn(bar, "上一等级", () => { level = Math.Max(1, level - 1); DrawGuide(); });
            Btn(bar, "下一等级", () => { level = Math.Min(30, level + 1); DrawGuide(); });
            var l = guide["L"][level.ToString()];
            Txt($"等级 {level}    生命 +{l[0]}  ·  可能奖励", true);
            foreach (var x in l[1]) Txt($"{x[1]}    {x[2]}  {x[3]}");
        }
        else if (section == 3)
        {
            Btn(bar, "匹配当前棋盘", () => ReadLocal("init"));
            var h = Row(p);
            for (int j = 0; j < 8; j++) { int k = j; Btn(h, heroNames[k], () => { heroIndex = k; offset = 0; DrawGuide(); }, k == heroIndex); }
            var own = Rows(live?["cards"]).Select(Id).ToList();
            int Hits(JToken a) { var bag = new List<string>(own); return a.Count(x => bag.Remove(Str(x))); }
            var builds = Arr(guide["B"][heroCodes[heroIndex]]).GroupBy(x => string.Join(",", x[1].Select(Str))).Select(g => g.First()).OrderByDescending(x => Hits(x[1])).ToList();
            Txt("九胜样本" + (own.Count > 0 ? "    绿色为已上阵物品，按匹配数量排序" : ""), true);
            Pages(builds.Count, 5);
            if (builds.Count == 0) Txt("这位英雄暂无可用样本。");
            int place = offset;
            foreach (var b in builds.Skip(offset).Take(5))
            {
                var bag = new List<string>(own);
                var labels = new List<string>();
                int found = 0;
                foreach (var id in b[1])
                {
                    var value = Safe5(CardName(id));
                    if (value == "") value = "未知物品";
                    if (bag.Remove(Str(id))) { value = "<color=#85E5BD>" + value + "</color>"; found++; }
                    labels.Add(value);
                }
                var card = (GameObject)InvokeOn(ui, "CreateCard", "Sample16", p, new Color(.19f, .105f, .043f, .73f), new Color(.83f, .58f, .28f, .44f), 15, 10, 5f);
                var title = "阵容 " + (++place) + "     ·     第 " + b[0] + " 天" + (own.Count > 0 ? "     ·     已有 " + found + " / " + labels.Count + " 件" : "");
                var topLine = (TMP_Text)InvokeOn(ui, "CreateText", "SampleHeading", card.transform, title, 17f, Paint("ColGold"), FontStyles.Bold, TextAlignmentOptions.Left, true, false);
                topLine.richText = false;
                var list = (TMP_Text)InvokeOn(ui, "CreateText", "SampleItems", card.transform, string.Join("   <color=#B88A52>◆</color>   ", labels), 19f, Paint("ColCream"), FontStyles.Normal, TextAlignmentOptions.Left, true, false);
                list.richText = true;
                list.textWrappingMode = TextWrappingModes.Normal;
                list.overflowMode = TextOverflowModes.Overflow;
            }
        }
        else if (section == 4)
        {
            if (record != null)
            {
                var fights = Rows(record["days"]).ToList();
                if (fights.Count == 0) Txt("这局还没有可查看的战斗记录。");
                foreach (var d in fights)
                {
                    var enemy = Str(d["opponentName"]);
                    int code = Array.IndexOf(heroCodes, enemy);
                    if (code >= 0) enemy = heroNames[code];
                    var result = Str(d["result"]);
                    var msg = result == "win" ? "胜利" : result == "lose" ? "失败" : result == "draw" || result == "tie" ? "平局" : "";
                    var frame = (GameObject)InvokeOn(ui, "CreateCard", "Fight16", p, new Color(.19f, .105f, .043f, .73f), new Color(.83f, .58f, .28f, .44f), 15, 10, 6f);
                    void Line16(string line, string shade, bool bold)
                    {
                        var tx = (TMP_Text)InvokeOn(ui, "CreateText", "BattleLine", frame.transform, line, 18f, Paint(shade), bold ? FontStyles.Bold : FontStyles.Normal, TextAlignmentOptions.Left, true, false);
                        tx.richText = false;
                        tx.textWrappingMode = TextWrappingModes.Normal;
                        tx.overflowMode = TextOverflowModes.Overflow;
                    }
                    Line16($"第 {d["day"]} 天     ·     {enemy}      {msg}", "ColGold", true);
                    foreach (var side in new[] { "player", "opponent" })
                    {
                        var names = Rows(d[side + "Board"]?["items"]).OrderBy(x => Num(x["socket"])).Select(x => Str(guide["C"][Id(x)] ?? x["name"])).Where(v => v != "");
                        var items = string.Join("、", names);
                        Line16((side == "player" ? "我方    " : "对手    ") + (items.Length == 0 ? "暂无物品记录" : items), "ColCream", false);
                    }
                }
                return;
            }
            Btn(bar, "读取我的对局", () => ReadLocal("history"));
            string Time16(JToken val)
            {
                if (val?.Type != JTokenType.Date) return Str(val);
                var date = (DateTime)val;
                if (date.Kind == DateTimeKind.Utc) date = date.ToLocalTime();
                return date.ToString("yyyy-MM-dd HH:mm");
            }
            var runs = Rows(recent?["runs"]).ToList();
            Pages(runs.Count, 7);
            foreach (var a in runs.Skip(offset).Take(7))
                Btn(Row(p), $"{a["heroZh"] ?? a["hero"]}    {a["victories"]} 胜 {a["defeats"]} 负    第 {a["day"]} 天    {Time16(a["savedAt"])}", () => ReadLocal("report", Str(a["runId"])));
            if (runs.Count == 0 && status == "") Txt(recent == null ? "点击「读取我的对局」查看已保存的逐日战报。" : "当前账号还没有已保存的对局。");
        }
        else
        {
            if (detail == null) Options5(p);
            Btn(bar, "打开原版历史图鉴", HistoryAtlas, true);
            if (detail == null) SearchGuide();
            var all = ((JObject)guide["C"]).Properties().Where(x => cards[x.Name] != null && Str(x.Value).Contains(keyword)).OrderBy(x => Str(x.Value)).ToList();
            if (detail != null)
            {
                Txt(CardName(detail), true);
                foreach (var v in ((JObject)cards[Str(detail)][0]).Properties())
                {
                    var i = Array.IndexOf(order, v.Name);
                    Txt((i >= 0 ? cn[i] : v.Name) + "    " + string.Join("  ", v.Value.Select(Str)));
                }
                return;
            }
            if (all.Count == 0) Txt("没有匹配的物品");
            Pages(all.Count, 24);
            Transform r = null;
            int n = 0;
            foreach (var c in all.Skip(offset).Take(24))
            {
                if (n++ % 4 == 0) r = Row(p);
                Btn(r, Str(c.Value), () => { detail = c.Name; DrawGuide(); });
            }
        }
    }
}
