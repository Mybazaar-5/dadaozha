using System.Text.RegularExpressions;
using BazaarCore.Runtime;

namespace BazaarCore.Models;

/// <summary>
/// 镜渊倒转仪（Polarity Inverter）实例级永久方向反转统一工具：
/// 1) 判定物品是否具备左右/最左/最右方向语义（避免对无关卡牌打标记）；
/// 2) 使用占位符两段式原子互换中文与英文方向文案（严格排除“左右”等非方向复合词）；
/// 3) 为反转后的卡牌标题幂等追加 &lt;color=#7DD3FC&gt;[镜反]&lt;/color&gt; 标识。
/// </summary>
public static class CardDirectionTextReverser
{
    public const string ReversedTitlePrefix = "<color=#7DD3FC>[镜反]</color>";

    private static readonly HashSet<string> DirectionalTargetModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "LeftCard",
        "RightCard",
        "AllLeftCards",
        "AllRightCards",
        "AllLeft",
        "AllRight",
        "LeftMostCard",
        "RightMostCard",
        "LeftMost",
        "RightMost"
    };

    // 中文按“长词优先”排列，排除“左右”非方向复合词（如“大约 3 秒左右”）
    private static readonly (string Left, string Right)[] ZhDirectionalPairs =
    [
        ("最左侧", "最右侧"),
        ("最左边", "最右边"),
        ("最左方", "最右方"),
        ("最左", "最右"),
        ("左相邻", "右相邻"),
        ("左侧", "右侧"),
        ("左边", "右边"),
        ("左方", "右方"),
        ("左邻", "右邻"),
        ("向左", "向右"),
    ];

    private static readonly Regex EnLeftmostRegex = new(@"\bleftmost\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EnRightmostRegex = new(@"\brightmost\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EnLeftRegex = new(@"\bleft\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EnRightRegex = new(@"\bright\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ZhCompoundLeftRightRegex = new(@"左右", RegexOptions.Compiled);

    /// <summary>判断某张物品实例是否具备左右/最左/最右方向语义（检查其模板能力、光环与当前生效附魔）。</summary>
    public static bool HasDirectionalSemantics(CardInstance? card)
    {
        if (card?.Template == null) return false;
        if (HasDirectionalSemantics(card.Template, card.GetAllEnchantments()))
            return true;
        return false;
    }

    /// <summary>判断某张卡牌模板是否具备左右/最左/最右方向语义。</summary>
    public static bool HasDirectionalSemantics(CardTemplate? template, IEnumerable<string>? activeEnchantments = null)
    {
        if (template == null) return false;

        foreach (var ab in template.Abilities.Values)
        {
            if (RuleNodeHasDirectionalMode(ab.Trigger) || RuleNodeHasDirectionalMode(ab.Action))
                return true;
            if (ab.Prerequisites != null)
            {
                for (int i = 0; i < ab.Prerequisites.Count; i++)
                {
                    if (RuleNodeHasDirectionalMode(ab.Prerequisites[i]))
                        return true;
                }
            }
        }

        foreach (var au in template.Auras.Values)
        {
            if (RuleNodeHasDirectionalMode(au.Action))
                return true;
            if (au.Prerequisites != null)
            {
                for (int i = 0; i < au.Prerequisites.Count; i++)
                {
                    if (RuleNodeHasDirectionalMode(au.Prerequisites[i]))
                        return true;
                }
            }
        }

        if (template.Enchantments != null)
        {
            IEnumerable<EnchantmentData> enchsToCheck = activeEnchantments != null
                ? activeEnchantments
                    .Where(e => !string.IsNullOrWhiteSpace(e) && template.Enchantments.ContainsKey(e))
                    .Select(e => template.Enchantments[e])
                : template.Enchantments.Values;

            foreach (var ench in enchsToCheck)
            {
                foreach (var ab in ench.Abilities.Values)
                {
                    if (RuleNodeHasDirectionalMode(ab.Trigger) || RuleNodeHasDirectionalMode(ab.Action))
                        return true;
                }
                foreach (var au in ench.Auras.Values)
                {
                    if (RuleNodeHasDirectionalMode(au.Action))
                        return true;
                }
            }
        }

        return false;
    }

    private static bool RuleNodeHasDirectionalMode(RuleNode? node)
    {
        if (node == null) return false;
        if (!string.IsNullOrEmpty(node.TargetMode) && DirectionalTargetModes.Contains(node.TargetMode))
            return true;
        if (RuleNodeHasDirectionalMode(node.Target)) return true;
        if (RuleNodeHasDirectionalMode(node.Subject)) return true;
        if (RuleNodeHasDirectionalMode(node.SubjectOther)) return true;
        if (RuleNodeHasDirectionalMode(node.Source)) return true;
        if (RuleNodeHasDirectionalMode(node.ReferenceValue)) return true;
        if (node.Actions != null)
        {
            for (int i = 0; i < node.Actions.Count; i++)
            {
                if (RuleNodeHasDirectionalMode(node.Actions[i]))
                    return true;
            }
        }
        return false;
    }

    /// <summary>幂等为标题前置 &lt;color=#7DD3FC&gt;[镜反]&lt;/color&gt; 标识。</summary>
    public static string FormatReversedTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return ReversedTitlePrefix;
        if (title.Contains("[镜反]", StringComparison.Ordinal))
            return title;
        return ReversedTitlePrefix + title;
    }

    /// <summary>
    /// 占位符两段式原子互换中英文左右方向词（避免“左->右”后二次误换回“左”），
    /// 并保护“左右”等非方向复合词不被误改。
    /// </summary>
    public static string SwapDirectionalText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;

        string s = text;

        // 0. 保护“左右”复合词
        const string compoundGuard = "\uE000ZH_LR_GUARD\uE001";
        bool hasCompound = s.Contains("左右", StringComparison.Ordinal);
        if (hasCompound)
            s = ZhCompoundLeftRightRegex.Replace(s, compoundGuard);

        // 1. 中文两段式原子互换（长词优先）
        for (int i = 0; i < ZhDirectionalPairs.Length; i++)
        {
            var (l, r) = ZhDirectionalPairs[i];
            string tokL = $"\uE010ZHL_{i}\uE011";
            string tokR = $"\uE010ZHR_{i}\uE011";
            if (s.Contains(l, StringComparison.Ordinal))
                s = s.Replace(l, tokL, StringComparison.Ordinal);
            if (s.Contains(r, StringComparison.Ordinal))
                s = s.Replace(r, tokR, StringComparison.Ordinal);
        }
        for (int i = 0; i < ZhDirectionalPairs.Length; i++)
        {
            var (l, r) = ZhDirectionalPairs[i];
            string tokL = $"\uE010ZHL_{i}\uE011";
            string tokR = $"\uE010ZHR_{i}\uE011";
            if (s.Contains(tokL, StringComparison.Ordinal))
                s = s.Replace(tokL, r, StringComparison.Ordinal);
            if (s.Contains(tokR, StringComparison.Ordinal))
                s = s.Replace(tokR, l, StringComparison.Ordinal);
        }

        // 2. 英文两段式原子互换（保留大小写风格：Left -> Right, LEFT -> RIGHT, left -> right）
        s = SwapEnglishPair(s, EnLeftmostRegex, EnRightmostRegex, "leftmost", "rightmost", "\uE020EN_LM\uE021", "\uE020EN_RM\uE021");
        s = SwapEnglishPair(s, EnLeftRegex, EnRightRegex, "left", "right", "\uE020EN_L\uE021", "\uE020EN_R\uE021");

        // 3. 还原“左右”复合词
        if (hasCompound)
            s = s.Replace(compoundGuard, "左右", StringComparison.Ordinal);

        return s;
    }

    private static string SwapEnglishPair(
        string input,
        Regex leftRegex,
        Regex rightRegex,
        string leftLower,
        string rightLower,
        string tokPrefixL,
        string tokPrefixR)
    {
        var captured = new List<(string Token, string Replacement)>();
        string s = leftRegex.Replace(input, m =>
        {
            string tok = $"{tokPrefixL}{captured.Count}\uE022";
            captured.Add((tok, MatchCase(m.Value, rightLower)));
            return tok;
        });
        s = rightRegex.Replace(s, m =>
        {
            string tok = $"{tokPrefixR}{captured.Count}\uE022";
            captured.Add((tok, MatchCase(m.Value, leftLower)));
            return tok;
        });
        for (int i = 0; i < captured.Count; i++)
            s = s.Replace(captured[i].Token, captured[i].Replacement, StringComparison.Ordinal);
        return s;
    }

    private static string MatchCase(string sample, string targetLower)
    {
        if (string.IsNullOrEmpty(sample)) return targetLower;
        if (sample.All(c => !char.IsLetter(c) || char.IsUpper(c)))
            return targetLower.ToUpperInvariant();
        if (char.IsUpper(sample[0]))
            return char.ToUpperInvariant(targetLower[0]) + targetLower[1..];
        return targetLower;
    }
}
