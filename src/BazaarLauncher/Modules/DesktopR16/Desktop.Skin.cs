using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules.DesktopR16;

/// <summary>填充原版中空九宫格 Tooltip 边框底色，保留原版斜角镶边。</summary>
internal sealed class TooltipPaper8 : MaskableGraphic
{
    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();
        var r = rectTransform.rect;
        float l = r.xMin + 2, b = r.yMin + 2, t = r.yMax - 2, h = r.xMax - 2;
        float cut = Mathf.Min(20, (t - b) * .3f);
        Color32 top = new Color(.226f, .114f, .047f, .97f), baseInk = new Color(.075f, .038f, .015f, .974f);
        void Row(float y, float dx, Color32 tint)
        {
            int i = vh.currentVertCount;
            vh.AddVert(new Vector3(l + dx, y), tint, Vector2.zero);
            vh.AddVert(new Vector3(h - dx, y), tint, Vector2.one);
            if (i > 0)
            {
                vh.AddTriangle(i - 2, i, i + 1);
                vh.AddTriangle(i - 2, i + 1, i - 1);
            }
        }
        Row(b, cut, baseInk);
        Row(b + cut, 0, baseInk);
        Row(Mathf.Max(b + cut, t - 155), 0, new Color(.107f, .057f, .022f, .966f));
        Row(t - cut, 0, top);
        Row(t, cut, top);
    }
}

internal sealed partial class Desktop
{
    static readonly Color cream8 = new Color(1, .86f, .68f), gold8 = new Color(1, .77f, .39f);
    internal TMP_Text head8, copy8;
    internal Image frame8, rule8;
    bool looked8;

    static object Base8(Component src, string key)
    {
        for (var t = src.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(key, flags | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(src);
        }
        return null;
    }

    static Component FirstNonNullComponent8(object candidate)
    {
        if (candidate is Component single) return single ? single : null;
        if (candidate is System.Array arr)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr.GetValue(i) is Component c && c)
                    return c;
            }
        }
        return null;
    }

    void Acquire8(Component c)
    {
        if (!c || head8 && copy8 && frame8 && rule8 || c.GetType().Name != "CardTooltipController") return;
        head8 = Base8(c, "headerText") as TMP_Text;
        frame8 = Base8(c, "backgroundImage") as Image;
        rule8 = Base8(c, "dividerImage") as Image;
        // 21.1 已删除单字段 passiveEffectText，改为 passiveEffectObjects[] / activeEffectObjects[]
        var passive = FirstNonNullComponent8(Base8(c, "passiveEffectObjects"))
            ?? FirstNonNullComponent8(Base8(c, "activeEffectObjects"))
            ?? Base8(c, "passiveEffectText") as Component;
        copy8 = passive ? Base8(passive, "textObject") as TMP_Text : null;
        if (!copy8 && passive) copy8 = passive.GetComponentInChildren<TMP_Text>(true);
        Debug.Log($"[PC-R16] skin {head8?.font?.name} {copy8?.font?.name} frame={frame8?.sprite?.name} {frame8?.type} divider={rule8?.sprite?.name}");
    }

    void Find8()
    {
        if (looked8 || !root5 || !root5.activeInHierarchy || head8) return;
        looked8 = true;
        var t = runData?.Assembly.GetType("TheBazaar.UI.Tooltips.CardTooltipController");
        if (t != null)
        {
            foreach (Component c in Resources.FindObjectsOfTypeAll(t))
            {
                if (c && c.gameObject.scene.IsValid())
                {
                    Acquire8(c);
                    if (head8 && copy8) break;
                }
            }
        }
    }

    internal static TMP_FontAsset ResolveCjkSafeFont8(TMP_FontAsset candidate)
    {
        try
        {
            if (candidate != null
                && candidate.HasCharacter('军', searchFallbacks: true, tryAddCharacter: true)
                && candidate.HasCharacter('伤', searchFallbacks: true, tryAddCharacter: true))
            {
                return candidate;
            }
        }
        catch { }

        TMP_FontAsset cjk = CustomGameplayUI.Instance?.GetActiveUiFont();
        if (cjk != null)
        {
            if (candidate != null)
            {
                try
                {
                    if (candidate.fallbackFontAssetTable == null)
                        candidate.fallbackFontAssetTable = new System.Collections.Generic.List<TMP_FontAsset>();
                    if (!candidate.fallbackFontAssetTable.Contains(cjk))
                        candidate.fallbackFontAssetTable.Add(cjk);
                    if (candidate.HasCharacter('军', searchFallbacks: true, tryAddCharacter: true))
                        return candidate;
                }
                catch { }
            }
            return cjk;
        }
        return candidate;
    }

    void Type8(TMP_Text t, float px, bool title = false)
    {
        if (!t) return;
        var sample = title ? head8 : copy8;
        if (sample && sample.font)
        {
            var safeFont = ResolveCjkSafeFont8(sample.font);
            if (safeFont != null)
            {
                t.font = safeFont;
                if (safeFont == sample.font && sample.fontSharedMaterial)
                    t.fontSharedMaterial = sample.fontSharedMaterial;
            }
        }
        t.enableAutoSizing = false;
        t.fontSize = px;
        t.richText = true;
        t.fontStyle = FontStyles.Normal;
        t.color = cream8;
    }

    static void Flat8(Transform tr)
    {
        if (!tr) return;
        foreach (var img in tr.GetComponentsInChildren<Image>(true))
        {
            if (img.transform == tr) img.color = Color.clear;
            else if (img.transform.parent == tr && img.name.Contains("Outline")) img.enabled = false;
        }
    }

    void Surface8(Transform tr)
    {
        var im = tr.GetComponent<Image>();
        if (!im) return;
        Flat8(tr);
        if (frame8 && frame8.sprite && frame8.sprite.border.sqrMagnitude > 0)
        {
            if (!tr.Find("Parchment8"))
            {
                var paper = Node("Parchment8", tr);
                var pr = (RectTransform)paper.transform;
                pr.SetAsFirstSibling();
                pr.anchorMin = Vector2.zero;
                pr.anchorMax = Vector2.one;
                pr.offsetMin = pr.offsetMax = Vector2.zero;
                paper.AddComponent<LayoutElement>().ignoreLayout = true;
                paper.AddComponent<TooltipPaper8>().raycastTarget = false;
            }
            im.sprite = frame8.sprite;
            im.type = Image.Type.Sliced;
            im.pixelsPerUnitMultiplier = 1.4f;
            im.color = Color.white;
        }
        else im.color = new Color(.105f, .056f, .028f, .965f);
    }

    void Line8(Transform parent, Transform before, string key)
    {
        if (!before) return;
        var line = parent.Find(key);
        if (!line)
        {
            var node = Node(key, parent);
            line = node.transform;
            line.SetSiblingIndex(before.GetSiblingIndex());
            node.AddComponent<LayoutElement>().preferredHeight = 5;
            node.AddComponent<Image>().raycastTarget = false;
        }
        var img = line.GetComponent<Image>();
        if (rule8 && rule8.sprite)
        {
            img.sprite = rule8.sprite;
            img.type = rule8.sprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple;
            img.color = Color.white;
        }
        else
        {
            img.color = new Color(.86f, .55f, .25f, .55f);
            line.GetComponent<LayoutElement>().preferredHeight = 1;
        }
    }
}
