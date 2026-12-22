using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

/// <summary>
/// PC 端局内增强运行时（原 R16Desktop 原生融合版）：
/// 统筹离线图鉴数据包加载、军师面板五套样式与时段统计、事件候选规则匹配、右键升级/附魔预览、野怪单击预览与智能整理。
/// </summary>
internal sealed partial class Desktop : MonoBehaviour
{
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    internal static Desktop self;
    static Type advisor, auth;
    static Assembly host;
    static readonly object _zipLock = new object();
    bool _shutdownDone;

    internal static bool IsActive => self != null;

    internal static object Get(object v, string k)
    {
        if (v == null) return null;
        var t = v as Type ?? v.GetType();
        return t.GetField(k, flags)?.GetValue(v) ?? t.GetProperty(k, flags)?.GetValue(v);
    }

    static void Set(object v, string k, object val)
    {
        v?.GetType().GetField(k, flags)?.SetValue(v, val);
    }

    static object Call(Type t, string key, params object[] p)
    {
        return t?.GetMethod(key, flags)?.Invoke(null, p);
    }

    static int errors;
    static void Error(Exception e)
    {
        if (errors++ < 6) Debug.LogWarning("[PC-R16] " + e);
    }

    static volatile JObject events, cards;
    static ZipArchive zip;

    static byte[] Asset(string k)
    {
        if (string.IsNullOrEmpty(k)) return null;
        lock (_zipLock)
        {
            if (zip == null) return null;
            var a = zip.GetEntry(k);
            if (a == null) return null;
            using var stream = a.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
    }

    static void DisposeZip()
    {
        lock (_zipLock)
        {
            var old = zip;
            zip = null;
            try { old?.Dispose(); } catch { }
        }
    }

    static async Task Load()
    {
        try
        {
            await Task.Run(() =>
            {
                var stream = typeof(Desktop).Assembly.GetManifestResourceStream("web.zip");
                if (stream == null)
                {
                    Debug.LogWarning("[PC-R16] 未找到内嵌资源 web.zip，离线图鉴与事件库暂不可用。");
                    return;
                }
                var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                lock (_zipLock)
                {
                    var old = zip;
                    zip = archive;
                    try { old?.Dispose(); } catch { }
                }
                var eventsBytes = Asset("events");
                var guideBytes = Asset("guide");
                var cardsBytes = Asset("cards");
                if (eventsBytes != null) events = JObject.Parse(Encoding.UTF8.GetString(eventsBytes));
                if (guideBytes != null) guide = JObject.Parse(Encoding.UTF8.GetString(guideBytes));
                if (cardsBytes != null) cards = JObject.Parse(Encoding.UTF8.GetString(cardsBytes));
            }).ConfigureAwait(false);
            Debug.Log("[PC-R16] loaded " + (events?.Count ?? 0) + " / " + (cards?.Count ?? 0));
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    internal static void Handle(int code, object o)
    {
        try
        {
            if (code == 0)
            {
                if (self != null) return;
                host = typeof(BazaarLauncherPlugin).Assembly;
                advisor = typeof(CombatAdvisorHudModule);
                auth = typeof(NameAuth);
                var owner = new GameObject("DesktopRuntime7");
                DontDestroyOnLoad(owner);
                self = owner.AddComponent<Desktop>();
                self.Install5();
                _ = Load();
            }
            else if (self != null)
            {
                if (code == 1) self.ShowItem(o as Component);
                if (code == 2)
                {
                    if (self.source5 == o as Component) self.hoverId = null;
                    if (self.tooltip == o as Component) self.Clear();
                }
                if (code == 3) self.Prepare(o);
                if (code == 4) self.Decorate(o);
                if (code == 5) self.Mount(o);
                if (code == 6) self.SyncTab(o);
                if (code == 8) self.Mount5(o);
                if (code == 9)
                {
                    var cur = self;
                    self = null;
                    cur.ShutdownRuntime();
                    if (cur.gameObject) Destroy(cur.gameObject);
                }
            }
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    void ShutdownRuntime()
    {
        if (_shutdownDone) return;
        _shutdownDone = true;
        try { CleanupExtra178(); } catch { }
        try { StopWeb(); } catch { }
        try { DisposePatcher(); } catch { }
        try { DisposeZip(); } catch { }
        if (self == this) self = null;
    }

    void OnDestroy()
    {
        ShutdownRuntime();
    }

    static readonly JsonSerializerSettings settings = new JsonSerializerSettings
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };
    static JObject ToJson(object v) => v == null ? new JObject() : JObject.FromObject(v, JsonSerializer.Create(settings));
    static string Str(JToken x) => x == null ? "" : x.ToString();
    static int Num(JToken x, int fallback = 0) => int.TryParse(Str(x), out int v) ? v : fallback;
    static JArray Arr(JToken t) => t as JArray ?? new JArray();
    static IEnumerable<JToken> Rows(JToken t) => Arr(t).Where(x => x.Type == JTokenType.Object);
    static string Id(JToken t) => Str(t["templateId"]).ToLowerInvariant();

    sealed class Bag
    {
        public bool valid, missing;
        public int day;
        public string hero;
        public List<JToken> items = new List<JToken>(), skills = new List<JToken>();

        public Bag(JObject s)
        {
            hero = Str(s["hero"]);
            day = Num(s["day"]);
            var board = s["board"]?["cards"];
            valid = board is JArray && (bool?)s["hasActiveRun"] != false;
            if (!valid) return;
            var onBoard = new HashSet<string>();
            foreach (var x in Rows(board))
            {
                onBoard.Add(Str(x["instanceId"]));
                ((bool?)x["isSkill"] == true ? skills : items).Add(x);
            }
            var stash = s["stashDigest"];
            var seen = new HashSet<string>();
            void Add(JToken x)
            {
                var id = Str(x["instanceId"]);
                if (Id(x) != "" && id != "" && !onBoard.Contains(id) && seen.Add(id)) items.Add(x);
            }
            foreach (var c in Rows(s["candidates"]))
                if (new[] { "stashitem", "stash" }.Contains(Str(c["candidateType"]).ToLowerInvariant())) Add(c);
            foreach (var k in new[] { "items", "cards", "deployReminders", "currencyTrackers", "hints" })
                foreach (var x in Rows(stash?[k])) Add(x);
            missing = seen.Count < Num(stash?["stashCount"]);
        }

        public void Live()
        {
            var p = Get(Get(runData, "Run"), "Player");
            if (p == null) return;
            var all = new List<JToken>();
            foreach (var key in new[] { "Hand", "Stash" })
            {
                var inventory = Get(p, key);
                if ((InvokeOn(Get(inventory, "Container"), "GetSocketableList") ?? Get(inventory, "Items")) is not IList list || list.Count > 64) return;
                foreach (object x in list)
                {
                    string tid = Get(x, "TemplateId")?.ToString()?.ToLowerInvariant(), inst = Get(x, "InstanceId")?.ToString();
                    if (!Guid.TryParse(tid, out _) || string.IsNullOrEmpty(inst)) return;
                    var old = items.FirstOrDefault(v => Str(v["instanceId"]) == inst && Id(v) == tid);
                    var v = old?.DeepClone() as JObject ?? new JObject();
                    v["instanceId"] = inst;
                    v["templateId"] = tid;
                    v["tier"] = Get(x, "Tier")?.ToString();
                    all.Add(v);
                }
            }
            if (all.Select(x => Str(x["instanceId"])).Distinct().Count() != all.Count) return;
            items = all;
            missing = false;
        }

        static int Match(JToken v, JToken a)
        {
            string kind = Str(a[0]);
            if (kind == "all") return 1;
            if (kind == "And" || kind == "Or")
            {
                var sub = a.Skip(1).Select(x => Match(v, x));
                return kind == "And" ? sub.Min() : sub.Max();
            }
            bool tier = kind == "tier";
            var val = Str(v[tier ? "tier" : "templateId"]);
            if (val == "" || tier && char.IsDigit(val[0])) return 0;
            bool match = a.Skip(tier ? 2 : 1).Any(x => string.Equals(Str(x), val, StringComparison.OrdinalIgnoreCase));
            return (tier && (bool)a[1] ? !match : match) ? 1 : -1;
        }

        public int Status(JToken checks)
        {
            int result = 1;
            foreach (var a in checks)
            {
                string kind = Str(a[0]), op = Str(a[1]);
                int goal = Num(a[2]), n = 0;
                bool partial = false;
                if (kind == "day")
                {
                    if (day < 1) { result = 0; continue; }
                    n = day;
                }
                else
                {
                    if (!valid) { result = 0; continue; }
                    partial = kind == "items" && missing;
                    foreach (var c in kind == "items" ? items : skills)
                    {
                        int v = Match(c, a[3]);
                        if (v > 0) n++;
                        if (v == 0) partial = true;
                    }
                }
                int r = op == "GreaterThanOrEqual" ? (n >= goal ? 1 : partial ? 0 : -1)
                    : op == "LessThan" ? (n >= goal ? -1 : partial ? 0 : 1)
                    : op == "Equal" ? (n > goal ? -1 : partial ? 0 : n == goal ? 1 : -1) : 0;
                if (r < 0) return -1;
                if (r == 0) result = 0;
            }
            return result;
        }

        public string Proof(JToken r, int index, int status)
        {
            if (!valid || status != 1 || r.Count() < 12 || r[6][2] is not JObject names) return "";
            var check = Arr(r[11][3][index]).Where(q => Str(q[0]) == "items" && Str(q[1]) == "GreaterThanOrEqual" && Num(q[2]) > 0).ToList();
            var found = items.Where(x => check.Any(q => Match(x, q[3]) == 1)).Select(x => Str(names[Id(x)])).ToList();
            if (found.Count == 0 || found.Any(string.IsNullOrEmpty)) return "";
            var g = found.GroupBy(x => x).ToList();
            return "已满足（持有" + string.Join("、", g.Take(3).Select(x => x.Key + (x.Count() > 1 ? "×" + x.Count() : ""))) + (g.Count > 3 ? "等 " + found.Count + " 件" : "") + "）";
        }

        public string Tasks(JToken rows)
        {
            var lines = new List<string>();
            foreach (var t in Arr(rows))
            {
                var held = items.Where(v => Id(v) == Str(t[0])).ToArray();
                if (held.Length == 0) continue;
                string key = Str(t[1]);
                int inc = Num(t[3]), goal = Num(t[4]), now = -1;
                if (held.Length == 1)
                {
                    var v = held[0];
                    now = Num(v[key] ?? v["attributes"]?[key] ?? v["questProgress"]?[key], -1);
                }
                if (now >= goal) continue;
                lines.Add(Str(t[2]) + "  " + (now < 0 ? "+" + inc + " / 目标 " + goal : now + "/" + goal + " → " + Math.Min(goal, now + inc) + "/" + goal) + "\n达标奖励  " + Str(t[5]));
            }
            return string.Join("\n", lines);
        }
    }

    static string Summary(List<int> states, JToken spec)
    {
        int n = states.Count, met = states.Contains(0) ? -1 : states.Count(v => v == 1), cap = Num(spec[1]);
        string s = "共 " + n + " 项候选";
        if (met == 0) return s + "，目前没有符合条件的选项";
        bool limited = cap > 0 && (met < 0 ? n : met) > cap;
        if (met > 0 && met < n) s += "，符合条件 " + met + " 项";
        else if (met == n && limited) s += "，全部符合条件";
        if (limited)
        {
            string mode = Str(spec[0]);
            s += "，" + (met < 0 ? "从符合条件的选项中" : "") + (mode == "Sequential" ? "按顺序取前 " : mode == "Random" ? "随机出现 " : mode == "Mixed" ? "按组依次抽取，部分组内随机，最多 " : "最多出现 ") + cap + " 项";
        }
        else if (met < 0) s += "，仅限符合条件的选项";
        return s + ((bool)spec[2] ? "，可多选" : "，可选 1 项");
    }

    object lastEvent, lastState;
    internal string summary, summary12;
    List<int> states;
    static string Join(params string[] lines) => string.Join("\n", lines.Where(x => !string.IsNullOrWhiteSpace(x)));

    static readonly Dictionary<string, int> Gum = new Dictionary<string, int>
    {
        { "07a62f0e-1e52-4b1a-8b6d-cc8013aa5e57", 109 }, { "123a4887-9728-4215-a022-8728dc0b7710", 107 },
        { "256d8484-22e9-4676-8754-6c12fca602ef", 106 }, { "2bdbc51e-2632-428e-800c-159c5a75ae79", 110 },
        { "4b193f23-b1dc-4950-975f-3c4758d714a4", 108 }, { "4c2881da-1e0d-4eeb-9344-4b122d4eded2", 508 },
        { "51552e23-8750-475b-aab0-6fe305235349", 104 }, { "5d44b42e-8e87-48f5-97c5-1b72adc55cbe", 505 },
        { "623f2dc8-9ce0-4f05-9da2-368035c357ac", 101 }, { "8625d026-b600-47a7-b17d-1b3e4574c3b4", 105 },
        { "8e25c210-71dd-4975-aaa6-1a21b19e0cd2", 103 }, { "9e5b033d-1369-4235-ab2f-a85adf59ddf9", 507 },
        { "cd800282-fe07-4e3a-876e-852975eee4f7", 509 }, { "ddebeb8c-32f7-4826-b05b-37f7bb7e5343", 506 },
        { "f4668be5-11ae-4941-89e0-20deff2a6975", 510 }, { "fcdf98e1-d891-49d2-a42a-497ad7445822", 102 }
    };

    void Prepare(object mod)
    {
        if (!IsEventPreviewEnabled())
        {
            summary = null;
            lastEvent = null;
            return;
        }
        var dto = Get(mod, "_activeEncounterPreview");
        var state = Get(mod, "_latestState");
        if (dto == null || events == null || state == null) { summary = null; lastEvent = null; return; }
        if (dto == lastEvent && state == lastState) return;
        lastEvent = null;
        summary = null;
        states = null;
        var id = Get(dto, "TemplateId")?.ToString()?.ToLowerInvariant();
        if (string.IsNullOrEmpty(id)) return;
        Gum.TryGetValue(id, out int purchase);
        var lookup = events[purchase > 0 ? "af395a8a-f327-4ebf-96a3-58f6016976b7" : id] as JArray;
        var r = lookup;
        var s = ToJson(state);
        var bag = new Bag(s);
        if (bag.valid) bag.Live();
        if (Rows(s["monsters"]).Any(x => Id(x) == id)) return;
        var odds = Str(events["days"]?[bag.day.ToString()]).Replace("  ", " · ");
        var list = Get(dto, "Choices") as IList;
        if (list == null) list = (IList)Activator.CreateInstance(dto.GetType().GetField("Choices", flags).FieldType);
        var entries = new List<object>();
        var statuses = new List<int>();
        void Add(string title, string text, int status = 1)
        {
            object row = Activator.CreateInstance(list.GetType().GetGenericArguments()[0], true);
            Set(row, "Title", title);
            Set(row, "Description", text);
            entries.Add(row);
            statuses.Add(status);
        }
        string rules = "", desc = "";
        var step = Steps(s, id, bag);
        var more16 = events["flow56"]?[id];
        if (r == null && DetailedStep16(more16))
        {
            var choice = Rows(s["candidates"]).FirstOrDefault(x => Str(x["candidateType"]) == "EventOption" && Id(x) == id);
            int fee = choice == null ? -1 : Num(choice["price"], -1);
            var basis = Num(more16[2]);
            summary = fee > 0 ? "本次费用 " + fee + " 金币" : basis > 0 ? (fee == 0 ? "本次免费" : "基础费用 " + basis + " 金币") : "选项详情";
            Set(dto, "Title", Str(more16[0]));
            string[] parts = Str(more16[1]).Split(new[] { '\n' }, 2);
            Add(parts[0], parts[1]);
        }
        else if (step.Count > 0)
        {
            foreach (var item in step) Add((step.Count > 1 ? (entries.Count + 1) + "  " : "") + item.title, item.body);
            summary = "本次显示 " + step.Count + " 项";
        }
        else if (r == null) return;
        else if (r.Count > 12 && r[12] is JArray gift)
        {
            desc = Str(gift[0]);
            summary = Str(gift[2]);
            Add(Str(gift[3]), string.Join("\n", gift[4].Select(x => Str(x[0]) + "    " + Str(x[1]))));
        }
        else
        {
            desc = Str(r[1]);
            if (purchase > 0)
            {
                int qty = purchase / 100, stock = purchase % 100;
                desc = "两种买法共用库存";
                Add("获得 " + qty + " 颗口香糖球", "花费 " + qty + " 金币\n当前剩余 " + stock + " 颗，购买后剩余 " + (stock - qty) + " 颗");
                summary = "本次购买";
            }
            else if ((bool)r[8])
            {
                var groups = Arr(r[6][0]).Select(x => Str(x).Replace("@", odds == "" ? "当日概率暂不可用" : odds).Replace("↓", odds == "" || odds.Trim() == "青铜 100%" ? "" : "\n以上为初始概率，实际品质可能更低")).Where(x => x.Length > 0 && !x.Contains("@")).Distinct();
                rules = string.Join(" · ", r[2].Select(Str));
                var chance = string.Join("\n", groups);
                if (chance != "") Add("物品品质概率" + (bag.day > 0 ? " · 第 " + bag.day + " 天" : ""), chance);
                if (r[3].HasValues) Add("可能出售的物品示例", string.Join("、", r[3].Select(x => Str(x[0])).Where(x => x != "").Distinct().Take(14)));
                foreach (var rule in Arr(r[9]))
                    if (bag.day >= Num(rule[1]) && bag.skills.Any(c => Id(c) == Str(rule[0]))) Add("额外供货", Str(rule[2]));
                summary = "商店详情";
            }
            else if (id == "90e47f27-241c-4769-a6c6-a100d2a33421")
            {
                foreach (var x in r[3]) Add(Str(x[0]), Str(x[1]));
                summary = "共 8 种饮品，随机出现最多 5 种，可多选";
            }
            else if (r.Count > 11 && r[7].HasValues)
            {
                var spec = r[11];
                int ix = -1;
                foreach (var opt in r[7])
                {
                    ix++;
                    if (bag.hero != "" && opt[2].HasValues && !opt[2].Any(x => Str(x) == "Common" || Str(x) == bag.hero)) continue;
                    int ok = bag.Status(spec[3][ix]);
                    if (!opt[3].All(k => bag.items.Concat(bag.skills).Any(v => Id(v) == Str(k))) && !spec[3][ix].HasValues) ok = bag.valid && !bag.missing ? -1 : 0;
                    if (opt.Count() > 5 && ok < 0 || id.StartsWith("3212ade4-") && ok < 0) continue;
                    string detail = Str(opt[1]);
                    if ((bool)opt[4] && !detail.Contains("%")) detail = Join(detail, odds);
                    var proof = bag.Proof(r, ix, ok);
                    Add((entries.Count + 1) + "  " + Str(opt[0]) + (ok > 0 && proof == "" && (spec[3][ix].HasValues || opt[3].HasValues) ? "  已满足" : ""), Join(detail, proof, ok == 0 ? "条件待确认" : null, ok > 0 && opt.Count() > 5 ? bag.Tasks(opt[5]) : null), ok);
                }
                if (entries.Count == 0 && events["groups52"]?[id] == null) return;
                summary = id == "af395a8a-f327-4ebf-96a3-58f6016976b7" ? "购买方式" : Summary(statuses, spec);
            }
            else if (r[3].HasValues)
            {
                foreach (var x in r[3]) Add(Str(x[0]), Str(x[1]));
                summary = r.Count > 11 ? Summary(statuses, r[11]) : "可能选项";
            }
            else if (events["groups52"]?[id] == null && desc == "") return;

            if (events["groups52"]?[id] is JObject mix)
            {
                desc = Join(desc, Str(mix["heading"]), Str(mix["text"]));
                summary = Str(mix["options"]);
                if (entries.Count == 0)
                {
                    desc = Str(r[1]);
                    Add(Str(mix["heading"]), Str(mix["text"]));
                    summary = "遭遇范围";
                }
            }
            var tasks = bag.Tasks(r[10]);
            if (tasks != "") Add("任务联动", tasks);
            if (entries.Count == 0 && desc != "") { Add("效果", desc); desc = ""; summary = "事件详情"; }
        }
        if (entries.Count == 0) { summary = null; return; }
        list.Clear();
        foreach (var row in entries) list.Add(row);
        Set(dto, "Choices", list);
        Set(dto, "Ok", true);
        Set(dto, "Supported", true);
        if (string.IsNullOrWhiteSpace(Get(dto, "Title") as string)) Set(dto, "Title", r == null ? "当前选项" : Str(r[0]));
        Set(dto, "Description", desc);
        Set(dto, "TotalChoices", list.Count);
        Set(dto, "Rules", rules == "" ? new List<string>() : new List<string> { rules });
        Set(mod, "_lastRenderedEncounterPreviewKey", null);
        lastEvent = dto;
        lastState = state;
        states = statuses;
    }

    internal static bool OnHostApplyEncounterPreviewLayout(object mod)
    {
        try
        {
            if (!IsEventPreviewEnabled())
            {
                if (Get(mod, "_encounterPreviewGo") is GameObject panel && panel && panel.activeSelf)
                    panel.SetActive(false);
                return false;
            }
            if (!self || Get(mod, "_encounterPreviewRt") is not RectTransform rt || !rt) return true;
            self.Decorate(mod);
            return self.rendered7 != rt;
        }
        catch (Exception e)
        {
            Error(e);
            return true;
        }
    }

    RectTransform rendered7;
    internal Vector2 canvas7, dimensions7, position7;
    object event7;
    Transform choice7;
    float height7;

    void Decorate(object mod)
    {
        if (!IsEventPreviewEnabled())
        {
            if (Get(mod, "_encounterPreviewGo") is GameObject panelGo && panelGo && panelGo.activeSelf)
                R14.Visible(panelGo, false);
            return;
        }
        if (Get(mod, "_encounterPreviewRt") is not RectTransform panel || !panel || !panel.gameObject.activeInHierarchy) return;
        var root = Get(Get(mod, "_encounterPreviewScroll"), "Content") as RectTransform;
        if (!root || Get(mod, "_encounterPreviewScrollLayout") is not LayoutElement scroll || !scroll) return;
        var canvas = Get(mod, "_canvasRt") as RectTransform;
        var size = canvas && canvas.rect.width > 200 ? canvas.rect.size : new Vector2(1920, 1080);
        var current = Get(mod, "_activeEncounterPreview");
        var tail = root.childCount > 0 ? root.GetChild(root.childCount - 1) : null;
        bool custom = summary != null && states != null && lastEvent == current;
        if (rendered7 == panel && canvas7 == size && current == event7 && choice7 == tail && tail && (!custom || Get(mod, "_encounterPreviewChoicesHeaderText") is TMP_Text hh && hh.text == summary12))
        {
            if (panel.sizeDelta != dimensions7) panel.sizeDelta = dimensions7;
            if (panel.anchoredPosition != position7) panel.anchoredPosition = position7;
            if (scroll.preferredHeight != height7) scroll.preferredHeight = height7;
            return;
        }
        float width = Mathf.Clamp(Mathf.Min(size.x * .23f, (size.x - size.y * 1.085f) * .5f - 24), 310, 440);
        float limit = Mathf.Max(240, size.y - 184);
        panel.sizeDelta = new Vector2(width, limit);
        bool airy = size.y >= 860 && width >= 370;
        var layout = panel.GetComponent<VerticalLayoutGroup>();
        if (layout) { layout.padding = airy ? new RectOffset(22, 22, 20, 21) : new RectOffset(20, 20, 16, 18); layout.spacing = airy ? 10 : 8; }
        Surface8(panel);
        Flat8(panel.Find("HeaderBar"));
        Line8(panel, panel.Find("Description"), "NameRule8");
        void Style(TMP_Text t, float px)
        {
            if (!t) return;
            Type8(t, px, px > 21);
            t.lineSpacing = airy ? 29 : 12;
            t.enableAutoSizing = false;
            t.fontSize = px;
            t.textWrappingMode = TextWrappingModes.Normal;
            t.overflowMode = TextOverflowModes.Overflow;
            var l = t.GetComponent<LayoutElement>();
            if (l) { l.preferredHeight = -1; l.minHeight = -1; }
        }
        Style(Get(mod, "_encounterPreviewTitleText") as TMP_Text, 27);
        Style(Get(mod, "_encounterPreviewDescText") as TMP_Text, 16);
        Style(Get(mod, "_encounterPreviewRulesText") as TMP_Text, 15);
        if (Get(mod, "_encounterPreviewChoicesHeaderText") is TMP_Text h && h)
        {
            Style(h, 15);
            h.color = Tone12("#DCC29A");
            if (custom)
            {
                string line = summary ?? "";
                if (line.Length > 21)
                {
                    int split = line.IndexOf('，', line.Length / 3);
                    if (split > 0) line = line.Substring(0, split) + "\n" + line.Substring(split + 1);
                }
                h.text = summary12 = Amounts12(line, true);
            }
            h.alignment = right14 == 2 ? TextAlignmentOptions.Center : TextAlignmentOptions.Left;
        }
        if (Get(mod, "_encounterPreviewFooterText") is TMP_Text footer && footer) footer.gameObject.SetActive(false);
        if (Get(mod, "_encounterPreviewDescText") is TMP_Text intro && intro)
        {
            intro.alignment = right14 == 2 ? TextAlignmentOptions.Center : TextAlignmentOptions.Left;
            Draw12(intro, Amounts12(Read12(intro), true));
        }
        if (root.GetComponent<VerticalLayoutGroup>() is VerticalLayoutGroup list13) list13.spacing = airy ? 11 : 7;
        foreach (Transform row in root)
        {
            if (!row.gameObject.activeSelf || !row.name.StartsWith("Choice_")) continue;
            int st = custom && int.TryParse(row.name.Substring(7), out var ix) && ix >= 0 && ix < states.Count ? states[ix] : 2;
            Flat8(row);
            Choice12(row, st, airy);
        }
        scroll.flexibleHeight = 0;
        scroll.preferredHeight = 60;
        LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
        LayoutRebuilder.ForceRebuildLayoutImmediate(root);
        float fixedPart = LayoutUtility.GetPreferredHeight(panel) - 60;
        height7 = Mathf.Clamp(LayoutUtility.GetPreferredHeight(root) + 6, 60, Math.Max(60, limit - fixedPart));
        scroll.preferredHeight = height7;
        dimensions7 = new Vector2(width, fixedPart + height7);
        position7 = new Vector2(-14, dimensions7.y > size.y - 260 ? -26 : 0);
        panel.sizeDelta = dimensions7;
        panel.anchoredPosition = position7;
        R14.Header(this, panel);
        LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
        rendered7 = panel;
        canvas7 = size;
        event7 = current;
        choice7 = tail;
    }
}
