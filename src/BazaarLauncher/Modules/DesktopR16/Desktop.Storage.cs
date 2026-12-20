using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    static Type runData, app5, baseCard;
    static bool autoPack, charts;

    static bool Pref(string name) => PlayerPrefs.GetInt("ddz.pc5." + name, 0) == 1;

    void Option(Transform parent, string key, string title, bool value, Action<bool> change)
    {
        Btn(parent, title + (value ? "  已开" : "  已关"), () =>
        {
            change(!value);
            PlayerPrefs.SetInt("ddz.pc5." + key, value ? 0 : 1);
            PlayerPrefs.Save();
            DrawGuide();
        }, value);
    }

    void Options5(Transform p)
    {
        for (int q = 0; q < 2; q++)
        {
            bool side = q == 1;
            var line = Row(p);
            for (int i = 0; i < 5; i++)
            {
                int n = i;
                Btn(line, (side ? "详情 " : "军师 ") + names14[n], () => { Save14(side, n); DrawGuide(); }, (side ? right14 : style12) == n);
            }
        }
        var row = Row(p);
        Option(row, "pack", "关闭背包时自动整理", autoPack, v => autoPack = v);
        Option(row, "chart", "原版军师曲线", charts, v => { charts = v; statsState = null; });
        Txt("自动整理按大、中、小向左排列。同尺寸保留原顺序。背包位置会影响物品效果时暂停，移出该物品后恢复。");
    }

    class Slot
    {
        public int pos, size;
        public string id;
        public object card, section;
        public IList cells;
    }

    static readonly HashSet<string> exclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "028d89ac-b4c4-4d3c-ba31-71b57aa33bed", "45defd20-6c4e-40a7-b2eb-4c4d2284eabd",
        "47c2b54e-188b-4ec8-83d6-db089eed0a40", "4bffc463-ad45-4042-9e5e-c3d86ea3836e",
        "55a80f10-8dac-42d8-9a29-ce1858c3792a", "55ef5f5c-0ffc-4598-a6bd-66d8235da56a",
        "77d06221-da32-4545-acb5-2976b2efa8de", "85a8c6f1-b74e-49f3-817b-680112b69ac0",
        "8c0cd7f5-d7ab-414b-825e-cc850b273aff", "a4b48bb6-180a-49fd-bb1c-c6beb372b6de",
        "a9bdf352-1c50-4cdb-a380-d94a0062df40", "ad80a892-eddc-4856-9a62-9e8f305dd922",
        "ae22e12a-b6a8-4199-bf1c-82bcbad8f395", "b6b210e5-0e56-4c82-9165-7f526dd5c9ea",
        "f04739ec-b829-46a6-b821-e153dc25e668", "f4a7f5d3-73d6-4f08-ab70-6b5ee3309005"
    };

    static bool Protected(string id, string effect)
    {
        return !Guid.TryParse(id, out _) || exclusions.Contains(id) ||
               id == "a21b1e80-c633-487b-9292-7552519198c8" && effect == "Golden" ||
               id == "ce6769db-f9a6-44a8-b915-afec472a2ea3" && effect == "Shiny";
    }

    static List<Slot> Slots(object player)
    {
        var bag = Get(Get(player, "Stash"), "Container");
        if (InvokeOn(bag, "GetSocketableList") is not IList all || all.Count == 0 || all.Count > 10) return null;
        var rows = new List<Slot>();
        var used = new HashSet<int>();
        foreach (object item in all)
        {
            var section = Get(item, "Section");
            var id = Get(item, "InstanceId")?.ToString();
            if (section?.ToString() != "Stash" || string.IsNullOrEmpty(id) || rows.Any(x => x.id == id) ||
                Protected(Get(item, "TemplateId")?.ToString()?.ToLowerInvariant(), Get(item, "Enchantment")?.ToString()))
                return null;
            if (InvokeOn(bag, "GetOccupiedSocketsFor", item) is not IList cells || cells.Count < 1 || cells.Count > 3) return null;
            int lo = 10, hi = -1;
            foreach (var cell in cells)
            {
                var k = cell.ToString();
                if (k.Length != 8 || !k.StartsWith("Socket_")) return null;
                int n = k[7] - '0';
                if (n < 0 || n > 9 || !used.Add(n)) return null;
                hi = Math.Max(hi, n);
                lo = Math.Min(lo, n);
            }
            if (hi - lo + 1 != cells.Count) return null;
            rows.Add(new Slot { id = id, pos = lo, size = cells.Count, card = item, cells = cells, section = section });
        }
        return rows.OrderBy(s => s.pos).ToList();
    }

    static int Plan(List<Slot> rows, ref List<Slot> goal, int last, out int dest)
    {
        dest = 0;
        goal ??= rows.OrderByDescending(r => r.size).ToList();
        if (goal.Count != rows.Count || goal.Any(g => !rows.Any(r => r.id == g.id && r.size == g.size))) return -2;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].id != goal[i].id || rows[i].pos != dest)
            {
                if (dest <= last) return dest == last ? -3 : -2;
                var goalId = goal[i].id;
                return rows.FindIndex(i, x => x.id == goalId);
            }
            dest += rows[i].size;
        }
        return -1;
    }

    bool opened;
    object who, state5;
    List<Slot> goal5;
    float until5, next5, quiet5;
    int target5, receipts;

    static bool Health5(object __instance, uint __0, uint __1, bool __2)
    {
        try
        {
            if (self && self.receipts > 0 && autoPack && Time.unscaledTime <= self.quiet5 && Get(Get(runData, "PlayerHealthBar"), "HealthBar") == __instance)
            {
                self.receipts--;
                if (__0 > 0 && __0 == __1 && __2 && Get(runData, "IsStorageOpen") is false && self.SameRun()) return false;
            }
        }
        catch (Exception ex)
        {
            Error(ex);
        }
        return true;
    }

    bool SameRun() => state5 != null && who != null && state5 == Get(app5, "CurrentState") && who == Get(Get(runData, "Run"), "Player");
    static bool Idle() => Get(app5, "IsWaitingForServerResponse") is false && Get(app5, "BlockInput") is false && Get(app5, "IsSyncingRun") is not true && Get(baseCard, "IsAnyCardDragging") is false;

    void Pack5()
    {
        if (!autoPack) { opened = false; until5 = 0; return; }
        float now = Time.unscaledTime;
        if (now < next5) return;
        next5 = now + .06f;
        if (Get(runData, "IsStorageOpen") is not bool open) return;
        if (open)
        {
            if (!opened) { who = Get(Get(runData, "Run"), "Player"); state5 = Get(app5, "CurrentState"); }
            opened = true;
            goal5 = null;
            receipts = 0;
            until5 = 0;
            target5 = -1;
            return;
        }
        if (opened) { opened = false; until5 = now + 2; next5 = now + .09f; return; }
        if (now >= until5) return;
        if (!SameRun() || Get(runData, "IsInCombat") is not false || state5.GetType().Name.Contains("Combat")) { until5 = 0; return; }
        if (!Idle()) return;
        var rows = Slots(who);
        if (target5 < 0) Debug.Log("[PC-R16] pack " + rows?.Count);
        if (rows == null) { until5 = 0; return; }
        int index = Plan(rows, ref goal5, target5, out int dest);
        if (index < 0) { if (index != -3) until5 = 0; return; }
        var r = rows[index];
        var t = r.cells.GetType();
        var move = app5.GetMethod("MoveCardCommand", flags, null, new[] { r.card.GetType(), t, r.section.GetType() }, null);
        if (move == null || !t.IsGenericType) { until5 = 0; return; }
        var cells = (IList)Activator.CreateInstance(t);
        for (int i = 0; i < r.size; i++) cells.Add(Enum.Parse(t.GetGenericArguments()[0], "Socket_" + (dest + i)));
        target5 = dest;
        receipts++;
        quiet5 = now + .7f;
        move.Invoke(state5, new[] { r.card, cells, r.section });
    }
}
