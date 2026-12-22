using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    internal Component tooltip, source5;
    string lastId, lastTier;

    void Clear() { tooltip = null; }

    static readonly string[] order = { "Bronze", "Silver", "Gold", "Diamond", "Legendary" };
    static readonly string[] cn = { "青铜", "白银", "黄金", "钻石", "传说" };

    static GameObject Node(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.layer = parent.gameObject.layer;
        go.transform.SetParent(parent, false);
        return go;
    }

    static string Tint(string name) => name switch
    {
        "致命" => "FF5D51",
        "炽焰" => "FF9E47",
        "寒冰" => "5BD9FF",
        "毒素" => "51DE89",
        "疾速" => "51E5D7",
        "黑曜石" => "ED71B1",
        "回复" => "8AEC80",
        _ => "F6C57A"
    };

    static List<string> Effects(JToken card, string grade)
    {
        var lines = new List<string>();
        if (card[1] is JObject map)
        {
            foreach (var p in map.Properties())
            {
                var effect = Str(p.Value[grade]);
                if (string.IsNullOrWhiteSpace(effect) || effect.Contains("…")) continue;
                string name = p.Name.Split('·')[0];
                lines.Add("<color=#" + Tint(name) + ">" + name + "</color>  " + effect);
            }
        }
        return lines;
    }

    static JToken Variant(string id, string version)
    {
        if (string.IsNullOrEmpty(version)) version = "current";
        var data = Asset("details/" + id + ".json");
        if (data == null) return version == "current" ? cards?[id] : null;
        if (JObject.Parse(Encoding.UTF8.GetString(data))[version] is not JArray v || v.Count < 3)
            return version == "current" ? cards?[id] : null;
        var names = new JObject();
        if (v[2] is JObject all)
        {
            foreach (var pair in all.Properties())
            {
                foreach (var line in Arr(pair.Value))
                {
                    var a = Str(line).Split(new[] { '　' }, 2);
                    if (a.Length != 2) continue;
                    if (names[a[0]] == null) names[a[0]] = new JObject();
                    names[a[0]][pair.Name] = a[1];
                }
            }
        }
        return new JArray(v[1], names);
    }

    void ShowItem(Component ctrl)
    {
        if (!ctrl || cards == null || (bool)Call(advisor, "IsSecondaryTooltipController", ctrl)) return;
        source5 = tooltip = ctrl;
        hoverId = null;
        lastId = null;
        var obj = Call(advisor, "ReadTooltipCurrentCard", ctrl) ?? Get(Get(ctrl, "CurrentTooltipData"), "CardInstance");
        Acquire8(ctrl);
        BindEvent7(ctrl, obj);
        if (obj?.GetType().Name == "ItemCard")
        {
            hoverId = Get(obj, "InstanceId")?.ToString();
            var id = Get(obj, "TemplateId")?.ToString()?.ToLowerInvariant();
            if (id != null && cards[id] != null)
            {
                lastId = id;
                lastTier = Get(obj, "Tier")?.ToString();
            }
        }
        if ((bool)Call(advisor, "IsTooltipControllerLocked", ctrl))
        {
            hoverId = null;
            changedAt = 0;
            oldItem = null;
            return;
        }
        Follow(ctrl, obj);
    }

    void Update()
    {
        try { Guard(); }
        catch (Exception ex) { changedAt = 0; seenMonster = null; Error(ex); }
    }
}
