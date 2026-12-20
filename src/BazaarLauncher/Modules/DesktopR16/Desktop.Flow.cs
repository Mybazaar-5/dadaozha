using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    List<(string title, string body)> Steps(JObject s, string id, Bag bag)
    {
        var rows = new List<(string, string)>();
        if (s["hasActiveRun"]?.Value<bool>() != true) return rows;
        var opts = Rows(s["candidates"]).Where(c => Str(c["candidateType"]) == "EventOption").ToList();
        if (opts.Count == 0 || opts.Any(c => events["flow56"]?[Id(c)] is not JArray a || a.Count < 7 || !(bool)a[6])) return rows;
        var one = opts.FirstOrDefault(x => Id(x) == id);
        if (one != null) opts = new List<JToken> { one };
        else if (!opts.All(x => Arr(events["parents82"]?[Id(x)]).Any(k => Str(k) == id))) return rows;
        foreach (var c in opts)
        {
            string key = Id(c);
            var v = events["flow56"][key];
            string title = Str(v[0]), body = Str(v[1]);
            if (body == "") body = "悬停卡牌查看本局效果";
            if ((bool)v[4]) body = Join(body, Str(events["days"]?[Str(s["day"])]));
            int price = Num(c["price"], -1);
            if (price > 0) title += "    " + price + " 金币";
            else if (Num(v[2]) > 0) body = Join(body, price == 0 ? "本次免费" : "基础费用 " + v[2] + " 金币");
            if (events["refs59"]?[key] is JArray rf)
            {
                var r = events[Str(rf[0])];
                int ix = Num(rf[1]);
                body = Join(body, bag.Proof(r, ix, bag.Status(r[11][3][ix])));
            }
            rows.Add((title, body));
        }
        return rows;
    }
}
