using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    MethodInfo _getCardMethod178;
    TMP_Text hint178;
    TMP_Text all178;
    RawImage money178;
    Texture2D coinTex178;
    RectTransform area178;
    float poll178;
    float until178;
    string[] batch178;
    string[] visibleIds178;
    object savedRun178;
    object armed178;
    bool waiting178;
    bool showTrade178;
    bool showTake178;

    object Player178 => Get178(Get178(runData, "Run"), "Player");
    object State178 => Get178(runData, "CurrentState");
    object Rules178 => Get178(State178, "SelectionContextRules");
    internal object Ctrl178(object c) => InvokeOn(Get178(runData, "CardAndSkillLookup"), "GetCardController", c);
    bool Room178(string side, object c) => InvokeOn(Get178(Get178(Player178, side), "Container"), "HasSpaceFor", c) is true;
    bool Hold178 => Get178(runData, "IsInCombat") is true
        || Get178(runData, "IsStorageOpen") is true
        || Get178(app5, "IsWaitingForServerResponse") is true
        || Get178(app5, "BlockInput") is true
        || Get178(app5, "IsSyncingRun") is true;

    string[] Ids178() => (Get178(State178, "SelectionSet") as IEnumerable)?.Cast<string>().ToArray();

    object Lookup178(string id)
    {
        if (runData == null || string.IsNullOrEmpty(id)) return null;
        _getCardMethod178 ??= runData.GetMethod("GetCard", flags, null, new[] { typeof(string) }, null);
        return _getCardMethod178?.Invoke(null, new object[] { id });
    }

    bool Paid178(object c) => c != null
        && Get178(c, "Section") == null
        && Get178(Rules178, "CanSelectMultiple") is true
        && Get178(Rules178, "SelectionIsFree") is false
        && Ids178()?.Any(id => Lookup178(id) == c) == true;

    void InitShop178()
    {
        _getCardMethod178 = runData?.GetMethod("GetCard", flags, null, new[] { typeof(string) }, null);
        _patcher?.TryPatch(
            "ItemController",
            "DoDrop",
            parameterTypes: Type.EmptyTypes,
            prefix: AccessTools.Method(typeof(Desktop), nameof(Drop178)),
            label: "DesktopR16.ItemController.DoDrop");
    }

    static bool Drop178(object __instance, ref bool __result)
    {
        bool sent = false;
        try
        {
            if (self == null) return true;
            var c = Get178(__instance, "CardData");
            if (c == null
                || self.armed178 != c
                || !self.hint178
                || !self.hint178.gameObject.activeInHierarchy
                || Mouse.current == null
                || !RectTransformUtility.RectangleContainsScreenPoint(self.area178, Mouse.current.position.ReadValue())
                || self.Hold178
                || !self.Paid178(c)
                || Get178(Board178, "AllowInteraction") is not true)
            {
                return true;
            }
            var a = Get178(app5, "CurrentState");
            if (a == null) return true;
            var m = a.GetType().GetMethods(flags).Single(x => x.Name == "BuyItemCommand" && x.GetParameters().Length == 3);
            if (!self.Room178("Stash", c) && !self.Room178("Hand", c)) return true;
            var dest = Enum.Parse(m.GetParameters()[1].ParameterType, self.Room178("Stash", c) ? "Stash" : "Hand");
            self.armed178 = null;
            sent = true;
            __result = m.Invoke(a, new[] { c, dest, (object)true }) is true;
            return false;
        }
        catch (Exception e)
        {
            Debug.LogWarning(e);
            return !sent;
        }
    }

    static string Price178(object c, string key)
    {
        var m = c?.GetType().GetMethods(flags)
            .FirstOrDefault(x => x.Name == "GetAttributeValue" && x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType.IsEnum);
        return m?.Invoke(c, new[] { Enum.Parse(m.GetParameters()[0].ParameterType, key) })?.ToString();
    }

    Texture2D LoadCoinTexture178()
    {
        if (coinTex178 != null) return coinTex178;
        using var s = typeof(Desktop).Assembly.GetManifestResourceStream("coin.png");
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var tex = new Texture2D(2, 2);
        tex.LoadImage(ms.ToArray());
        coinTex178 = tex;
        return coinTex178;
    }

    void Shop178(object mod, bool hide)
    {
        if (!hide && Get178(baseCard, "DraggedCard") == null && armed178 == null && Time.unscaledTime < poll178 && !showTrade178)
            return;
        showTrade178 = showTake178 = false;
        try
        {
            Scan178(mod, hide);
        }
        finally
        {
            if (hint178 && area178 && area178.gameObject.activeSelf != showTrade178)
                area178.gameObject.SetActive(showTrade178);
            if (all178 && all178.transform.parent && all178.transform.parent.gameObject.activeSelf != showTake178)
                all178.transform.parent.gameObject.SetActive(showTake178);
        }
    }

    void Scan178(object mod, bool hide)
    {
        var drag = Get178(baseCard, "DraggedCard");
        float now = Time.unscaledTime;
        if (!hide && drag == null && armed178 == null && now < poll178) return;
        poll178 = now + .14f;
        armed178 = null;

        if (hide || runData == null || Player178 == null || now > until178 || savedRun178 != Get178(runData, "Run") || drag != null)
            batch178 = null;
        if (hide || runData == null || Player178 == null || Get178(runData, "IsInCombat") is true) return;
        if ((drag == null || Get178(drag, "Section") == null) && Hold178) return;

        var cv = Get178(mod, "_hudCanvas") as Canvas;
        var sample = Get178(mod, "_curveKpiDmgText") as TMP_Text;
        if (!cv || !sample) return;
        var root = (RectTransform)cv.transform;
        float h = root.rect.height;

        if (drag != null)
        {
            var ctl = Ctrl178(drag);
            if (Get178(ctl, "IsDragging") is not true) return;
            bool sell = Get178(drag, "Section") != null && Get178(ctl, "IsSellable") is true;
            if (!sell && !Paid178(drag)) return;
            if (!hint178)
            {
                area178 = Rect178("Trade178", root, new Vector2(.5f, 0f), new Vector2(.71f * h, .137f * h));
                Paint178(area178, new Color32(33, 32, 32, 201));
                foreach (float y in new[] { 0f, 1f })
                {
                    var edge = Rect178("Edge", area178, new Vector2(.5f, y), new Vector2(0f, 2f));
                    edge.anchorMin = new Vector2(0f, y);
                    edge.anchorMax = new Vector2(1f, y);
                    Paint178(edge, new Color32(234, 182, 102, 255));
                }
                hint178 = Text178(area178, sample, .029f * h);
                var icon = Rect178("Coin", area178, new Vector2(.5f, .5f), Vector2.one * (.034f * h));
                money178 = icon.gameObject.AddComponent<RawImage>();
                money178.raycastTarget = false;
                money178.texture = LoadCoinTexture178();
            }
            if (!Place6(root, sell)) return;
            var price = Price178(drag, sell ? "SellPrice" : "BuyPrice");
            hint178.text = (sell ? "拖至此处出售" : "拖至此处快捷买入")
                + (price == null ? "" : (sell ? "，可得 " : "，花费 ") + price);
            bool full = !sell && !Room178("Stash", drag) && !Room178("Hand", drag);
            if (full) hint178.text = "空间不足";
            money178.enabled = !full && price != null && money178.texture != null;
            money178.rectTransform.anchoredPosition = new Vector2(hint178.preferredWidth * .5f + .8f * hint178.fontSize, 0f);
            showTrade178 = true;
            if (!sell && !full) armed178 = drag;
            return;
        }

        if (Get178(Rules178, "CanSelectMultiple") is not true || Get178(Rules178, "SelectionIsFree") is not true)
        {
            batch178 = null;
            return;
        }
        var list = Ids178();
        if (list == null || list.Length < 1 || list.Length > 32 || (batch178 == null && list.Length < 2)) return;

        object first = null;
        object controller = null;
        foreach (var id in list)
        {
            var c = Lookup178(id);
            if (c?.GetType().Name != "ItemCard" || Get178(c, "Section") != null) return;
            var ctrl = Ctrl178(c);
            if (Get178(ctrl, "CardData") != c
                || Get178(ctrl, "IsCardVisible") is not true
                || InvokeOn(ctrl, "IsFreeSelection") is not true)
            {
                return;
            }
            first ??= c;
            controller ??= ctrl;
        }

        if (batch178 == null)
        {
            if (!all178)
            {
                var r = Rect178("Take178", root, new Vector2(.5f, 0f), new Vector2(.155f * h, .064f * h));
                r.anchoredPosition = new Vector2(-.307f * h, .876f * h);
                Paint178(r, new Color32(100, 50, 13, 248), true);
                all178 = Text178(r, sample, .028f * h);
                all178.text = "全部收取";
                r.gameObject.AddComponent<Button>().onClick.AddListener(() =>
                {
                    if (batch178 == null && visibleIds178 != null && Ids178()?.SequenceEqual(visibleIds178) == true)
                    {
                        batch178 = visibleIds178;
                        savedRun178 = Get178(runData, "Run");
                        waiting178 = false;
                        until178 = Time.unscaledTime + 5f;
                        poll178 = 0f;
                    }
                });
            }
            visibleIds178 = list;
            showTake178 = true;
            return;
        }

        if (waiting178 && batch178.SequenceEqual(list)) return;
        if (waiting178) batch178 = batch178.Skip(1).ToArray();
        if (!batch178.SequenceEqual(list) || (!Room178("Stash", first) && !Room178("Hand", first)))
        {
            batch178 = null;
            return;
        }
        waiting178 = true;
        until178 = now + 5f;
        poll178 = now + .38f;
        if (InvokeOn(controller, "TryProxyClick") is not true) batch178 = null;
    }

    void CleanupShop178()
    {
        armed178 = null;
        batch178 = null;
        visibleIds178 = null;
        savedRun178 = null;
        if (area178)
        {
            try { Destroy(area178.gameObject); } catch { }
            area178 = null;
            hint178 = null;
            money178 = null;
        }
        if (all178 && all178.transform.parent)
        {
            try { Destroy(all178.transform.parent.gameObject); } catch { }
            all178 = null;
        }
        if (coinTex178)
        {
            try { Destroy(coinTex178); } catch { }
            coinTex178 = null;
        }
    }
}
