using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Models;

namespace BazaarCore.Runtime;

/// <summary>
/// Phase 1A / 1B 局级确定性元数据覆写框架（RandomTags / RandomSize / AllMini 共享底座）。
/// 按 (RunSeed, TemplateId) 整局锁定，保证二合一融合、种子局与锦标赛 100% 确定性复现。
/// </summary>
public sealed class RunMetadataOverrides
{
    /// <summary>
    /// RandomTags 官方 19 种玩法标签候选池（排除带业务副作用的 Loot 与 Reagent，等权无放回抽取）。
    /// </summary>
    public static readonly IReadOnlyList<string> RandomTagsPool = new[]
    {
        "Weapon", "Tool", "Tech", "Friend", "Relic", "Apparel", "Food",
        "Property", "Aquatic", "Toy", "Vehicle", "Dragon", "Instrument",
        "Potion", "Drone", "Trap", "Dinosaur", "Ray", "Core"
    };

    /// <summary>常用商店专卖标签保底列表（每局针对当前英雄池做极低限保底，防专卖商死架）。</summary>
    private static readonly string[] CoreMerchantGuaranteeTags =
    {
        "Weapon", "Tool", "Tech", "Friend", "Relic", "Apparel", "Food",
        "Property", "Aquatic", "Toy", "Vehicle"
    };

    public ESpecialModeId PrimaryMode { get; }
    public int RunSeed { get; }
    public EAllMiniSizePolicy AllMiniPolicy { get; }
    public RandomTagCountWeights TagWeights { get; }

    /// <summary>RandomTags 局级映射：TemplateId -> 原版基础标签 + 额外追加 1..3 个随机玩法标签（仅含原版 Tags.Count > 0 的物品）。</summary>
    public IReadOnlyDictionary<string, List<string>> RunTagsMap => _runTagsMap;
    private readonly Dictionary<string, List<string>> _runTagsMap = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>RandomSize 局级映射：TemplateId -> 随机物理尺寸（维持英雄池 Small/Medium/Large 比例保底）。</summary>
    public IReadOnlyDictionary<string, CardSize> RunSizeMap => _runSizeMap;
    private readonly Dictionary<string, CardSize> _runSizeMap = new(StringComparer.OrdinalIgnoreCase);

    public bool HasTagOverrides => PrimaryMode == ESpecialModeId.RandomTags && _runTagsMap.Count > 0;
    public bool HasSizeOverrides => PrimaryMode == ESpecialModeId.RandomSize && _runSizeMap.Count > 0;
    public bool IsAllMini => PrimaryMode == ESpecialModeId.AllMini;
    public bool HasAnyOverride => HasTagOverrides || HasSizeOverrides || IsAllMini;

    public RunMetadataOverrides(
        ESpecialModeId primaryMode,
        int runSeed,
        IEnumerable<CardTemplate> allTemplates,
        string? hero = null,
        EAllMiniSizePolicy allMiniPolicy = EAllMiniSizePolicy.StepDown,
        RandomTagCountWeights? tagWeights = null)
    {
        PrimaryMode = primaryMode;
        RunSeed = runSeed;
        AllMiniPolicy = allMiniPolicy;
        TagWeights = (tagWeights ?? new RandomTagCountWeights()).NormalizedCopy();

        if (primaryMode == ESpecialModeId.RandomTags)
            BuildRunTagsMap(allTemplates, hero);
        else if (primaryMode == ESpecialModeId.RandomSize)
            BuildRunSizeMap(allTemplates, hero);
    }

    public static RunMetadataOverrides? CreateIfApplicable(
        CustomRunRuleSet? rules,
        int runSeed,
        IEnumerable<CardTemplate> allTemplates,
        string? hero = null)
    {
        if (rules == null) return null;
        var primary = rules.CanonicalPrimaryMode;
        if (primary is not (ESpecialModeId.RandomTags or ESpecialModeId.RandomSize or ESpecialModeId.AllMini))
            return null;
        return new RunMetadataOverrides(primary, runSeed, allTemplates, hero, rules.AllMiniSizePolicy, rules.RandomTagWeights);
    }

    /// <summary>将当前局级元数据覆写应用到新生成/入局的卡牌实例。</summary>
    public void ApplyToCard(CardInstance? card)
    {
        if (card == null) return;
        if (!string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            return;

        switch (PrimaryMode)
        {
            case ESpecialModeId.RandomTags:
                if (_runTagsMap.TryGetValue(card.Template.Id, out var tags) && tags.Count > 0)
                    card.BaseTagsOverride = new List<string>(tags);
                break;

            case ESpecialModeId.RandomSize:
                if (_runSizeMap.TryGetValue(card.Template.Id, out var sz))
                    card.SizeOverride = sz;
                break;

            case ESpecialModeId.AllMini:
                ApplyAllMiniToCard(card, AllMiniPolicy);
                break;
        }
    }

    /// <summary>
    /// 对单张物品卡施加全员迷你口径（StepDown 降 1 阶 Tiny / ForceSmall 强制全 1 格 Small）。
    /// 对齐原版口径：原模板已是 Small 的物品本身即为 1 格，绝不写入 Tiny 属性，
    /// 避免官方客户端 ItemController.ApplyIsTinyVisual() 误开启 _ISTINY_ON 着色器导致 1:2 竖图卡面被拉伸。
    /// </summary>
    public static void ApplyAllMiniToCard(CardInstance? card, EAllMiniSizePolicy policy)
    {
        if (card == null || !string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            return;
        if (card.Template.CardSize == CardSize.Small)
            return;
        if (policy == EAllMiniSizePolicy.ForceSmall)
        {
            card.SizeOverride = CardSize.Small;
            if (!card.IsTiny)
                card.ModifyAttribute("Tiny", "Add", 1, BazaarCore.Engine.DurationTarget.Permanent);
        }
        else
        {
            if (!card.IsTiny)
                card.ModifyAttribute("Tiny", "Add", 1, BazaarCore.Engine.DurationTarget.Permanent);
        }
    }

    /// <summary>供商店/事件 ConstraintTag 筛选使用的有效标签解析器。</summary>
    public IReadOnlyList<string> ResolveEffectiveTags(CardTemplate template)
    {
        if (PrimaryMode == ESpecialModeId.RandomTags
            && string.Equals(template.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && _runTagsMap.TryGetValue(template.Id, out var tags))
        {
            return tags;
        }
        return template.Tags;
    }

    /// <summary>
    /// 供商店/事件 ConstraintSize 与货架 10 格排布使用的有效尺寸解析器。
    /// 注意：AllMini 模式下商店 ConstraintSize 必须保留原模板 Size（防止大/中件专卖商如 Pol 刷空死架）。
    /// </summary>
    public CardSize ResolveEffectiveSizeForShopConstraint(CardTemplate template)
    {
        if (PrimaryMode == ESpecialModeId.RandomSize
            && string.Equals(template.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && _runSizeMap.TryGetValue(template.Id, out var sz))
        {
            return sz;
        }
        return template.CardSize;
    }

    /// <summary>供货架物理占格计算使用的有效槽位宽度。</summary>
    public int ResolveEffectiveSlotWidth(CardTemplate template)
    {
        if (!string.Equals(template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            return template.CardSize.SlotCount();
        if (PrimaryMode == ESpecialModeId.RandomSize && _runSizeMap.TryGetValue(template.Id, out var sz))
            return sz.SlotCount();
        if (PrimaryMode == ESpecialModeId.AllMini)
        {
            if (AllMiniPolicy == EAllMiniSizePolicy.ForceSmall) return 1;
            return template.CardSize == CardSize.Large ? 2 : 1;
        }
        return template.CardSize.SlotCount();
    }

    /// <summary>供 CardPool.CardTemplate 等轻量结构使用的有效标签解析重载。</summary>
    public IReadOnlyList<string> ResolveEffectiveTags(string templateId, IReadOnlyList<string> fallbackTags)
    {
        if (PrimaryMode == ESpecialModeId.RandomTags
            && !string.IsNullOrEmpty(templateId)
            && _runTagsMap.TryGetValue(templateId, out var tags))
        {
            return tags;
        }
        return fallbackTags;
    }

    /// <summary>供 CardPool.CardTemplate 等轻量结构使用的有效尺寸约束解析重载。</summary>
    public string ResolveEffectiveSizeForShopConstraint(string templateId, string fallbackSize)
    {
        if (PrimaryMode == ESpecialModeId.RandomSize
            && !string.IsNullOrEmpty(templateId)
            && _runSizeMap.TryGetValue(templateId, out var size))
        {
            return size.ToString();
        }
        return fallbackSize;
    }

    /// <summary>供 CardPool.CardTemplate 等轻量结构使用的有效占格宽度解析重载。</summary>
    public int ResolveEffectiveSlotWidth(string templateId, string fallbackSize)
    {
        int baseWidth = fallbackSize.Equals("Large", StringComparison.OrdinalIgnoreCase) ? 3
            : (fallbackSize.Equals("Medium", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
        if (PrimaryMode == ESpecialModeId.RandomSize
            && !string.IsNullOrEmpty(templateId)
            && _runSizeMap.TryGetValue(templateId, out var sz))
        {
            return sz.SlotCount();
        }
        if (PrimaryMode == ESpecialModeId.AllMini)
        {
            if (AllMiniPolicy == EAllMiniSizePolicy.ForceSmall)
                return 1;
            return baseWidth >= 3 ? 2 : 1;
        }
        return baseWidth;
    }

    private void BuildRunTagsMap(IEnumerable<CardTemplate> allTemplates, string? hero)
    {
        var items = allTemplates
            .Where(t => string.Equals(t.Type, "Item", StringComparison.OrdinalIgnoreCase)
                        && t.Tags != null && t.Tags.Count > 0)
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ToList();

        var (p1, p2, _) = TagWeights.GetNormalizedProbabilities();
        int poolCount = RandomTagsPool.Count;
        var origTagCounts = new Dictionary<string, int>(items.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var tpl in items)
        {
            // 先完整保留原版可见标签（去重保序），再从剩余候选池无放回额外追加 k 个玩法标签
            var chosen = new List<string>(tpl.Tags.Count + 3);
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < tpl.Tags.Count; i++)
            {
                var origTag = tpl.Tags[i];
                if (!string.IsNullOrWhiteSpace(origTag) && existing.Add(origTag))
                    chosen.Add(origTag);
            }
            origTagCounts[tpl.Id] = chosen.Count;

            ulong h = HashSeedTemplate(RunSeed, tpl.Id, 0x54414753u); // "TAGS"
            double rCount = NextUnitDouble(ref h);
            int k = rCount < p1 ? 1 : (rCount < p1 + p2 ? 2 : 3);

            var available = new List<string>(poolCount);
            for (int i = 0; i < poolCount; i++)
            {
                var candTag = RandomTagsPool[i];
                if (!existing.Contains(candTag))
                    available.Add(candTag);
            }

            int addCount = Math.Min(k, available.Count);
            for (int i = 0; i < addCount; i++)
            {
                int rem = available.Count - i;
                int pick = i + (int)(NextUInt64(ref h) % (ulong)rem);
                (available[i], available[pick]) = (available[pick], available[i]);
                chosen.Add(available[i]);
            }
            _runTagsMap[tpl.Id] = chosen;
        }

        // 商店专卖标签极低限保底（至少 3 张归属当前英雄或公共池的物品带该标签，防专卖商刷空）
        var heroPool = items
            .Where(t => IsItemAvailableForHero(t, hero))
            .ToList();
        if (heroPool.Count >= 12)
        {
            const int minPerTag = 3;
            foreach (var tag in CoreMerchantGuaranteeTags)
            {
                int cur = 0;
                for (int i = 0; i < heroPool.Count; i++)
                {
                    if (_runTagsMap[heroPool[i].Id].Contains(tag, StringComparer.OrdinalIgnoreCase))
                        cur++;
                }
                if (cur >= minPerTag) continue;

                ulong h = HashSeedTemplate(RunSeed, tag, 0x47554152u); // "GUAR"
                int start = (int)(NextUInt64(ref h) % (ulong)heroPool.Count);
                for (int step = 0; step < heroPool.Count && cur < minPerTag; step++)
                {
                    var cand = heroPool[(start + step) % heroPool.Count];
                    var list = _runTagsMap[cand.Id];
                    if (list.Contains(tag, StringComparer.OrdinalIgnoreCase)) continue;
                    // 仅替换最后一条追加的随机标签，绝不覆写原版基础标签
                    int origCnt = origTagCounts.GetValueOrDefault(cand.Id, 0);
                    if (list.Count > origCnt)
                        list[list.Count - 1] = tag;
                    else
                        list.Add(tag);
                    cur++;
                }
            }
        }
    }

    private void BuildRunSizeMap(IEnumerable<CardTemplate> allTemplates, string? hero)
    {
        var items = allTemplates
            .Where(t => string.Equals(t.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ToList();

        // 目标比例：44% Small / 41% Medium / 15% Large
        foreach (var tpl in items)
        {
            ulong h = HashSeedTemplate(RunSeed, tpl.Id, 0x53495A45u); // "SIZE"
            double r = NextUnitDouble(ref h);
            CardSize sz = r < 0.44 ? CardSize.Small : (r < 0.85 ? CardSize.Medium : CardSize.Large);
            _runSizeMap[tpl.Id] = sz;
        }

        // 英雄池比例保底：确保当前英雄可刷池内 S/M/L 各至少占比 >= 10% 且 >= 3 张（防 Pol 等尺寸专卖商抽空）
        var heroPool = items
            .Where(t => IsItemAvailableForHero(t, hero))
            .ToList();
        if (heroPool.Count >= 9)
        {
            int minFloor = Math.Max(3, (int)Math.Floor(heroPool.Count * 0.10));
            EnsureSizeFloor(heroPool, CardSize.Small, minFloor);
            EnsureSizeFloor(heroPool, CardSize.Medium, minFloor);
            EnsureSizeFloor(heroPool, CardSize.Large, minFloor);
        }
    }

    private void EnsureSizeFloor(List<CardTemplate> heroPool, CardSize targetSize, int minFloor)
    {
        int count = 0;
        for (int i = 0; i < heroPool.Count; i++)
        {
            if (_runSizeMap[heroPool[i].Id] == targetSize) count++;
        }
        if (count >= minFloor) return;

        // 从当前数量最多的尺寸桶中确定性迁移
        var counts = new Dictionary<CardSize, int>
        {
            [CardSize.Small] = heroPool.Count(t => _runSizeMap[t.Id] == CardSize.Small),
            [CardSize.Medium] = heroPool.Count(t => _runSizeMap[t.Id] == CardSize.Medium),
            [CardSize.Large] = heroPool.Count(t => _runSizeMap[t.Id] == CardSize.Large),
        };

        ulong h = HashSeedTemplate(RunSeed, targetSize.ToString(), 0x464C4F52u); // "FLOR"
        int start = (int)(NextUInt64(ref h) % (ulong)heroPool.Count);
        for (int step = 0; step < heroPool.Count && count < minFloor; step++)
        {
            var cand = heroPool[(start + step) % heroPool.Count];
            var curSz = _runSizeMap[cand.Id];
            if (curSz == targetSize) continue;
            if (counts[curSz] <= minFloor) continue;
            _runSizeMap[cand.Id] = targetSize;
            counts[curSz]--;
            counts[targetSize]++;
            count++;
        }
    }

    private static bool IsItemAvailableForHero(CardTemplate tpl, string? hero)
    {
        if (tpl.Heroes == null || tpl.Heroes.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(hero)) return true;
        for (int i = 0; i < tpl.Heroes.Count; i++)
        {
            var h = tpl.Heroes[i];
            if (string.Equals(h, hero, StringComparison.OrdinalIgnoreCase)
                || string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static ulong HashSeedTemplate(int seed, string key, uint salt)
    {
        ulong h = 14695981039346656037UL ^ (ulong)(uint)seed ^ ((ulong)salt << 32);
        for (int i = 0; i < key.Length; i++)
        {
            h ^= key[i];
            h *= 1099511628211UL;
        }
        return SplitMix64(h);
    }

    private static ulong SplitMix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    private static ulong NextUInt64(ref ulong state)
    {
        state = SplitMix64(state);
        return state;
    }

    private static double NextUnitDouble(ref ulong state)
    {
        ulong v = NextUInt64(ref state);
        return (v >> 11) * (1.0 / (1UL << 53));
    }
}
