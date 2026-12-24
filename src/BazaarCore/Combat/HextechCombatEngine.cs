using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Combat;

/// <summary>
/// 全库海克斯统一战斗结算引擎（四层统一收敛架构 H3 + H4 唯一实现点）：
/// - H3 <see cref="ApplyPreCombatAuras"/>：开战前一次性快照光环/词条合集/迷你幻镜复刻/尺寸折叠/弹药扩容/武器吸血等；
/// - H4 <see cref="HextechCombatRuntime"/>：战中事件钩子（全库统一阵营级全局 int[2] 冷却 0.25s/0.5s/1s，彻底取消单卡独立 ICD，禁用 Immediate 杜绝 0 帧递归）。
/// </summary>
public static class HextechCombatEngine
{
    private static readonly HashSet<string> NonShareableMetaTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "Small", "Medium", "Large", "Item", "Skill", "Monster", "Hero", "Common", "Neutral",
        "Bronze", "Silver", "Gold", "Diamond", "Legendary", "NonWeapon", "Loot", "Event",
        "Merchant", "Encounter", "Pygmalien", "Vanessa", "Dooley", "Mak", "Jules", "Stelle", "Karnok",
    };

    private static IEnumerable<string> GetLegalVisibleTags(CardInstance card)
    {
        foreach (var tag in card.GetAllTags())
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            if (NonShareableMetaTags.Contains(tag) || CardTagContract.IsAttributeBackedStatePseudoTag(tag)) continue;
            yield return tag;
        }
    }

    internal static bool IsWeapon(CardInstance c)
        => c.HasTag("Weapon") || c.GetAttribute("DamageAmount") > 0;

    internal static bool IsPotionOrConsumable(CardInstance c)
        => c.HasTag("Potion") || c.HasTag("Consumable") || c.HasTag("Food") || c.HasTag("Loot");

    internal static bool IsAmmoItem(CardInstance c)
        => c.GetAttribute("AmmoMax") > 0 || c.GetAttribute("Ammo") > 0 || c.HasTag("Ammo");

    internal static bool IsFlagshipTagged(CardInstance c)
        => c.HasTag("Tool") || c.HasTag("Aquatic") || c.HasTag("Tech");

    internal static int GetCardSizeWidth(CardInstance c)
        => c.SlotWidth;

    /// <summary>判断卡牌是否为棱彩海克斯「幻镜复刻（hex_p_mirror_cloner）」生成的战斗临时幻影。</summary>
    public static bool IsMirrorClonerPhantom(CardInstance? c)
        => c != null && c.InstanceId.StartsWith("hex_phantom_", StringComparison.Ordinal);

    /// <summary>判断指定阵营技能栏是否持有任意会在局外影响盘面缩格或冷却展示的海克斯虚拟技能卡（O(S) 零分配）。</summary>
    public static bool SideHasOutOfCombatHextechAura(PlayerState? side)
    {
        if (side == null || side.Skills.Count == 0) return false;
        for (int i = 0; i < side.Skills.Count; i++)
        {
            string? tplId = side.Skills[i]?.Template?.Id;
            if (!HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(tplId, out string hexId))
                continue;
            if (IsOutOfCombatCooldownOrFoldHextech(hexId))
                return true;
        }
        return false;
    }

    private static bool IsOutOfCombatCooldownOrFoldHextech(string hexId)
    {
        if (string.Equals(hexId, "hex_p_pocket_fold", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_s_light_pack", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_s_left_vanguard", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_s_lone_blade", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_g_vinyl_cadence", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_g_mirror_symmetry", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_g_giant_domain", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_g_sky_dominance", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_g_enchant_catalyst", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hexId, "hex_p_phantom_flagship", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var meta = HextechAugmentCatalog.TryGet(hexId);
        return meta != null && (meta.CooldownReductionPct > 1e-6 || meta.MinCooldownFloorMs < GameDefaults.OfficialMinCooldownFloorMs);
    }

    /// <summary>
    /// 局外（RuleScope.OutOfCombat）海克斯冷却缩减统一投影：
    /// 复用与战内 <see cref="ApplySidePreCombat"/> / <see cref="CombatModifiers"/> 完全一致的条件与全局减 CD 算法，
    /// 仅写入瞬态光环层（AuraMult["CooldownMax"] + AuraPostScaleCooldownMultiplier + AuraMinCooldownFloorMs），
    /// 每次 AuraEngine.ClearSide 自动重算，且严禁落盘或带入 CloneForCombat 避免与战内双算（根治 BUG-TXZ5 战外/战内冷却脱节）。
    /// </summary>
    public static void ApplyOutOfCombatHextechCooldownPreview(PlayerState? side)
    {
        if (side == null || side.Skills.Count == 0 || side.Hand.Cards.Count == 0)
            return;

        var activeIds = HextechAugmentCatalog.ExtractActiveIdsFromSkills(side.Skills);
        if (activeIds.Count == 0) return;

        var hexIds = new HashSet<string>(activeIds, StringComparer.OrdinalIgnoreCase);
        var summary = HextechAugmentCatalog.ResolveSummary(hexIds);
        bool hasGlobalCdr = summary.CooldownReductionPct > 1e-6;
        bool hasCustomFloor = summary.MinCooldownFloorMs is > 0 and < GameDefaults.OfficialMinCooldownFloorMs;
        bool hasConditionalCdr = hexIds.Contains("hex_s_light_pack")
            || hexIds.Contains("hex_s_left_vanguard")
            || hexIds.Contains("hex_s_lone_blade")
            || hexIds.Contains("hex_g_vinyl_cadence")
            || hexIds.Contains("hex_g_mirror_symmetry")
            || hexIds.Contains("hex_g_giant_domain")
            || hexIds.Contains("hex_g_sky_dominance")
            || hexIds.Contains("hex_g_enchant_catalyst")
            || hexIds.Contains("hex_p_phantom_flagship");
        if (!hasGlobalCdr && !hasCustomFloor && !hasConditionalCdr)
            return;

        var items = GetOrderedHandItems(side);
        if (items.Count == 0) return;

        // 1. 先按与战内完全相同的顺序投影条件减 CD 到 AuraMult["CooldownMax"]
        ApplyConditionalCooldownScaling(side, items, hexIds, isAuraLayer: true);

        // 2. 镜像对称：在全部条件减 CD 之后同步最左/最右更低冷却（使用 floorMs=0 无截断探测）
        if (hexIds.Contains("hex_g_mirror_symmetry") && items.Count >= 2)
        {
            ApplyMirrorSymmetryCooldown(items[0], items[^1], isAuraLayer: true);
        }

        // 3. 全局海克斯减 CD（CooldownReductionPct）与最低冷却下限（MinCooldownFloorMs）投影至瞬态后置缩放层，
        //    与 CombatSimulator.ComputeEffectiveCardCooldownMaxMs 数学 1:1 等价（不污染未带主动冷却的被动卡）
        double postScale = Math.Clamp(1.0 - summary.CooldownReductionPct, 0.0, 1.0);
        int? floorOverride = hasCustomFloor ? summary.MinCooldownFloorMs : null;
        for (int i = 0; i < items.Count; i++)
        {
            var c = items[i];
            if (c.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 1.0) <= 0.0)
                continue;
            bool changed = false;
            if (hasGlobalCdr && Math.Abs(c.AuraPostScaleCooldownMultiplier - postScale) > 1e-9)
            {
                c.AuraPostScaleCooldownMultiplier = postScale;
                changed = true;
            }
            if (floorOverride.HasValue && c.AuraMinCooldownFloorMs != floorOverride)
            {
                c.AuraMinCooldownFloorMs = floorOverride;
                changed = true;
            }
            if (changed) c.MarkAttributeDirty();
        }
    }

    private static bool IsCardEffectivelyFlying(CardInstance c)
        => c.IsFlying || c.GetAttribute("Flying") > 0;

    private static void ScaleCardCooldownInLayer(CardInstance c, double reductionPct, bool isAuraLayer)
    {
        if (reductionPct <= 1e-6) return;
        if (c.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 1.0) <= 0.0) return;
        double mult = Math.Clamp(1.0 - reductionPct, 0.25, 1.0);
        if (isAuraLayer)
            c.ApplyAuraAttribute("CooldownMax", "Multiply", mult);
        else
            c.ModifyAttribute("CooldownMax", "Multiply", mult, DurationTarget.Combat);
    }

    private static void ApplyConditionalCooldownScaling(
        PlayerState side,
        List<CardInstance> items,
        IReadOnlySet<string> hexIds,
        bool isAuraLayer)
    {
        // #11 hex_s_light_pack: 轻装简行（每空 1 格 CD -5%，最多计 3 格）
        if (hexIds.Contains("hex_s_light_pack"))
        {
            int unlockedSlots = Math.Clamp(System.Numerics.BitOperations.PopCount((uint)side.Hand.UnlockedMask), 1, 10);
            int usedSlots = items.Sum(GetCardSizeWidth);
            int emptySlots = Math.Clamp(unlockedSlots - usedSlots, 0, 3);
            if (emptySlots > 0)
            {
                double cdr = emptySlots * 0.05;
                for (int i = 0; i < items.Count; i++) ScaleCardCooldownInLayer(items[i], cdr, isAuraLayer);
            }
        }

        // #25 hex_s_left_vanguard: 左侧先锋（最左物品 CD -20%）
        if (hexIds.Contains("hex_s_left_vanguard"))
        {
            ScaleCardCooldownInLayer(items[0], 0.20, isAuraLayer);
        }

        // hex_s_lone_blade: 孤刃寂声（盘面仅装备 1 件武器时，该武器冷却 -15%）
        if (hexIds.Contains("hex_s_lone_blade"))
        {
            var weapons = items.Where(IsWeapon).ToList();
            if (weapons.Count == 1)
                ScaleCardCooldownInLayer(weapons[0], 0.15, isAuraLayer);
        }

        // hex_g_vinyl_cadence: 黑胶余韵（盘面最右侧 1 件物品冷却缩短 25%）
        if (hexIds.Contains("hex_g_vinyl_cadence"))
        {
            ScaleCardCooldownInLayer(items[^1], 0.25, isAuraLayer);
        }

        // #46 hex_g_giant_domain: 巨兽领域（盘面无小型物品时全物品 CD -10%）
        if (hexIds.Contains("hex_g_giant_domain") && !items.Any(c => GetCardSizeWidth(c) == 1))
        {
            for (int i = 0; i < items.Count; i++) ScaleCardCooldownInLayer(items[i], 0.10, isAuraLayer);
        }

        // #51 hex_g_sky_dominance: 制空权（处于 Flying 状态的物品 CD -25%）
        if (hexIds.Contains("hex_g_sky_dominance"))
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (IsCardEffectivelyFlying(items[i]))
                    ScaleCardCooldownInLayer(items[i], 0.25, isAuraLayer);
            }
        }

        // #54 hex_g_enchant_catalyst: 附魔催化（附魔物品 CD -15%）
        if (hexIds.Contains("hex_g_enchant_catalyst"))
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].NonTinyEnchantmentCount > 0)
                    ScaleCardCooldownInLayer(items[i], 0.15, isAuraLayer);
            }
        }

        // hex_p_phantom_flagship: 幽灵旗舰（工具/水生/科技物品冷却 -15%）
        if (hexIds.Contains("hex_p_phantom_flagship"))
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (IsFlagshipTagged(items[i]))
                    ScaleCardCooldownInLayer(items[i], 0.15, isAuraLayer);
            }
        }
    }

    private static void ApplyMirrorSymmetryCooldown(CardInstance left, CardInstance right, bool isAuraLayer)
    {
        if (left.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 1.0) <= 0.0
            || right.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 1.0) <= 0.0)
            return;

        double cdL = left.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 0.0);
        double cdR = right.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 0.0);
        if (cdL <= 1e-6 || cdR <= 1e-6) return;

        double minCd = Math.Min(cdL, cdR);
        if (cdL > minCd + 1e-6)
        {
            double ratio = minCd / cdL;
            if (isAuraLayer) left.ApplyAuraAttribute("CooldownMax", "Multiply", ratio);
            else left.ModifyAttribute("CooldownMax", "Multiply", ratio, DurationTarget.Combat);
        }
        else if (cdR > minCd + 1e-6)
        {
            double ratio = minCd / cdR;
            if (isAuraLayer) right.ApplyAuraAttribute("CooldownMax", "Multiply", ratio);
            else right.ModifyAttribute("CooldownMax", "Multiply", ratio, DurationTarget.Combat);
        }
    }

    /// <summary>判断指定阵营技能栏是否持有棱彩海克斯「折叠空间（hex_p_pocket_fold）」虚拟技能卡（O(S) 零分配）。</summary>
    public static bool SideHasPocketFoldSkill(PlayerState? side)
    {
        if (side == null || side.Skills.Count == 0) return false;
        for (int i = 0; i < side.Skills.Count; i++)
        {
            string? tplId = side.Skills[i]?.Template?.Id;
            if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(tplId, out string hexId)
                && string.Equals(hexId, "hex_p_pocket_fold", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 解析棱彩海克斯「折叠空间（hex_p_pocket_fold）」的目标物品（支持直接对 PlayerState 手牌 O(N) 零分配定位最右目标）。
    /// </summary>
    public static CardInstance? FindPocketFoldTarget(PlayerState? side)
    {
        if (side == null || side.Hand.Cards.Count == 0)
            return null;
        CardInstance? best = null;
        int bestSlot = int.MinValue;
        var cards = side.Hand.Cards;
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (!IsPocketFoldCandidate(c)) continue;
            if (best == null || c.StartSlot >= bestSlot)
            {
                best = c;
                bestSlot = c.StartSlot;
            }
        }
        return best;
    }

    private static bool IsPocketFoldCandidate(CardInstance? c)
    {
        if (c == null || c.IsDestroyed) return false;
        if (!string.Equals(c.Template.Type, "Item", StringComparison.OrdinalIgnoreCase)) return false;
        if (c.InstanceId.StartsWith("hex_phantom_", StringComparison.Ordinal)) return false;
        var baseSize = c.SizeOverride ?? c.Template.CardSize;
        if (baseSize is not (CardSize.Medium or CardSize.Large)) return false;
        bool hasNonAuraTiny = c.BaseAttributes.GetValueOrDefault("Tiny", 0) > 0
            || c.PermanentAdd.GetValueOrDefault("Tiny", 0) > 0
            || c.DayAdd.GetValueOrDefault("Tiny", 0) > 0
            || c.HourAdd.GetValueOrDefault("Tiny", 0) > 0
            || c.HasEnchantment("Tiny");
        return !hasNonAuraTiny;
    }

    /// <summary>
    /// 解析棱彩海克斯「折叠空间（hex_p_pocket_fold）」的目标物品：
    /// 选中盘面最右侧 1 件原尺寸（SizeOverride ?? Template.CardSize）为 Medium/Large 且未通过非光环层（基础/永久/当日/本小时/附魔）持有 Tiny 的物品；
    /// 严格遵守 Layer 1 红线：绝不对原版 Small 物品写入 Tiny（防客户端误开 _ISTINY_ON 拉伸卡面）。
    /// </summary>
    public static CardInstance? FindPocketFoldTarget(IReadOnlyList<CardInstance> orderedHandItems)
    {
        if (orderedHandItems == null || orderedHandItems.Count == 0)
            return null;
        for (int i = orderedHandItems.Count - 1; i >= 0; i--)
        {
            var c = orderedHandItems[i];
            if (!IsPocketFoldCandidate(c)) continue;
            return c;
        }
        return null;
    }

    internal static int GetTinySizeWidth(CardInstance c)
        => (c.SizeOverride ?? c.Template.CardSize) switch
        {
            CardSize.Large => 2,
            _ => 1,
        };

    internal static List<CardInstance> GetOrderedHandItems(PlayerState p)
        => p.Hand.Cards
            .Where(c => string.Equals(c.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.StartSlot)
            .ToList();

    private static void ScaleCardAttr(CardInstance c, string attr, double mult)
    {
        if (Math.Abs(mult - 1.0) < 1e-6) return;
        if (c.GetAttribute(attr) > 0)
            c.ModifyAttribute(attr, "Multiply", mult, DurationTarget.Combat);
    }

    private static void ScaleCardCooldown(CardInstance c, double reductionPct)
    {
        if (reductionPct <= 1e-6) return;
        if (c.GetAttribute("CooldownMax") > 0)
            c.ModifyAttribute("CooldownMax", "Multiply", Math.Clamp(1.0 - reductionPct, 0.25, 1.0), DurationTarget.Combat);
    }

    /// <summary>
    /// #77 彩·幻镜复刻（hex_p_mirror_cloner）幂等生成入口：
    /// 从盘面最左侧向右扫描，按附加「迷你（Tiny）」后的尺寸（大 2 / 中 1 / 小 1）寻找第 1 件空位放得下的物品，
    /// 完整复制品阶、永久成长、减冷却与全部附魔并附加 Tiny（属性层写入，严禁污染 ExtraTags）参战。
    /// 须在战前光环与战斗初始快照前调用，且自带 hex_phantom_ 幂等防重。
    /// </summary>
    public static CardInstance? TrySpawnMirrorClonerPhantom(PlayerState self, IReadOnlySet<string>? hexIds)
    {
        if (hexIds == null || !hexIds.Contains("hex_p_mirror_cloner"))
            return null;
        if (self.Hand.Cards.Any(c => c.InstanceId.StartsWith("hex_phantom_", StringComparison.Ordinal)))
            return null;

        var items = GetOrderedHandItems(self);
        if (items.Count == 0) return null;

        foreach (var candidate in items)
        {
            int tinyWidth = GetTinySizeWidth(candidate);
            int slot = FindEmptySlotSpan(self, tinyWidth);
            if (slot < 0) continue;

            var phantom = candidate.CloneNonCombatState($"hex_phantom_{candidate.InstanceId}");
            phantom.StartSlot = slot;
            phantom.IsCombatTemporary = true;
            // Layer 1 硬红线：Tiny 仅写入属性层，严禁写入 ExtraTags；原模板已是 Small 的物品不写 Tiny，防客户端误开 _ISTINY_ON 拉伸卡面
            if ((phantom.SizeOverride ?? phantom.Template.CardSize) != CardSize.Small)
                phantom.ModifyAttribute("Tiny", "Set", 1, DurationTarget.Combat);
            phantom.MarkAttributeDirty();
            self.Hand.Cards.Add(phantom);
            return phantom;
        }
        return null;
    }

    private static int FindEmptySlotSpan(PlayerState p, int width)
    {
        bool[] occupied = new bool[10];
        foreach (var c in p.Hand.Cards)
        {
            if (!string.Equals(c.Template.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
            int w = Math.Max(1, c.SlotWidth);
            for (int s = c.StartSlot; s < c.StartSlot + w && s < 10; s++)
                if (s >= 0) occupied[s] = true;
        }
        // 严格仅返回连续可用空位（严禁对 width=2 回退到仅 1 格空位导致与邻卡重叠及客户端 SocketedContainer.Remove 越界）
        for (int s = 0; s <= 10 - width; s++)
        {
            bool fits = true;
            for (int k = 0; k < width; k++)
            {
                if (((p.Hand.UnlockedMask >> (s + k)) & 1) == 0 || occupied[s + k])
                {
                    fits = false;
                    break;
                }
            }
            if (fits) return s;
        }
        return -1;
    }

    /// <summary>H3 战前快照光环统一入口（对 P1 / P2 对称独立执行）。</summary>
    public static void ApplyPreCombatAuras(
        PlayerState p1,
        PlayerState p2,
        CombatModifiers mod,
        GameDataRepository repo,
        Random rng)
    {
        if (mod.P1HextechIds is { Count: > 0 })
            ApplySidePreCombat(p1, p2, mod.P1HextechIds, mod.P1StashCards, repo, rng);
        if (mod.P2HextechIds is { Count: > 0 })
            ApplySidePreCombat(p2, p1, mod.P2HextechIds, stashCards: null, repo, rng);
    }

    /// <summary>
    /// H3-post：在开战首轮 <see cref="AuraEngine.RecalculateAurasWithOwnerMap"/> 收敛后补齐依赖原版光环状态的海克斯效果：
    /// 1) #51 制空权（hex_g_sky_dominance）：为通过原版光环开战即起飞的物品补发 -25% CD 与 +30% 暴击（跳过战前已加过的卡，绝不双算）；
    /// 2) #39 镜像对称（hex_g_mirror_symmetry）：在原版冷却/暴击光环收敛后再次对齐最左与最右的最高暴击与更低冷却。
    /// </summary>
    public static void ApplyPostInitialAuraHextech(
        PlayerState p1,
        PlayerState p2,
        CombatModifiers mod)
    {
        if (mod.P1HextechIds is { Count: > 0 })
            ApplySidePostInitialAura(p1, mod.P1HextechIds);
        if (mod.P2HextechIds is { Count: > 0 })
            ApplySidePostInitialAura(p2, mod.P2HextechIds);
    }

    private static void ApplySidePostInitialAura(PlayerState self, IReadOnlySet<string> hexIds)
    {
        var items = GetOrderedHandItems(self);
        if (items.Count == 0) return;

        if (hexIds.Contains("hex_g_sky_dominance"))
        {
            for (int i = 0; i < items.Count; i++)
            {
                var c = items[i];
                if (!IsCardEffectivelyFlying(c)) continue;
                if (c.CombatCustomFlags.Contains("hex_sky_dom_applied")) continue;
                c.CombatCustomFlags.Add("hex_sky_dom_applied");
                ScaleCardCooldown(c, 0.25);
                c.ModifyAttribute("CritChance", "Add", 30, DurationTarget.Combat);
            }
        }

        if (hexIds.Contains("hex_g_mirror_symmetry") && items.Count >= 2)
        {
            var left = items[0];
            var right = items[^1];
            double maxCrit = Math.Max(left.GetAttribute("CritChance"), right.GetAttribute("CritChance"));
            if (left.GetAttribute("CritChance") < maxCrit)
                left.ModifyAttribute("CritChance", "Add", maxCrit - left.GetAttribute("CritChance"), DurationTarget.Combat);
            if (right.GetAttribute("CritChance") < maxCrit)
                right.ModifyAttribute("CritChance", "Add", maxCrit - right.GetAttribute("CritChance"), DurationTarget.Combat);

            ApplyMirrorSymmetryCooldown(left, right, isAuraLayer: false);
        }
    }

    private static void ApplySidePreCombat(
        PlayerState self,
        PlayerState opp,
        IReadOnlySet<string> hexIds,
        IReadOnlyList<CardInstance>? stashCards,
        GameDataRepository repo,
        Random rng)
    {
        // #70 hex_p_pocket_fold: 折叠空间必须最先落盘（先于幻镜复刻、轻装简行、精巧工坊、巨兽领域等全部槽位/尺寸依赖海克斯），
        // 写入战斗层 CombatAdd["Tiny"]=1 避免战中 AuraEngine.ClearSide 误清空，且与局外目标解析单一真源对齐、绝不二次缩格他卡。
        if (hexIds.Contains("hex_p_pocket_fold"))
        {
            var rightmostBig = FindPocketFoldTarget(GetOrderedHandItems(self));
            if (rightmostBig != null && rightmostBig.CombatAdd.GetValueOrDefault("Tiny", 0) <= 0)
                rightmostBig.ModifyAttribute("Tiny", "Set", 1, DurationTarget.Combat);
        }

        // #77 hex_p_mirror_cloner: 必须在所有属性/词条战前光环之前生成迷你幻影，确保幻影同步吃到全部光环（并感知折叠空间腾出的空位）
        TrySpawnMirrorClonerPhantom(self, hexIds);

        var items = GetOrderedHandItems(self);
        if (items.Count == 0) return;

        // #06 hex_s_sharp_edge: 锋锐打磨（武器伤害 +20%，暴击率 +10%）
        if (hexIds.Contains("hex_s_sharp_edge"))
        {
            foreach (var c in items)
            {
                if (!IsWeapon(c)) continue;
                ScaleCardAttr(c, "DamageAmount", 1.20);
                c.ModifyAttribute("CritChance", "Add", 10, DurationTarget.Combat);
            }
        }

        // #10 hex_s_head_tail_link: 首尾呼应（最左与最右共享全部合法可见词条）
        if (hexIds.Contains("hex_s_head_tail_link") && items.Count >= 2)
        {
            var left = items[0];
            var right = items[^1];
            var unionTags = GetLegalVisibleTags(left).Concat(GetLegalVisibleTags(right))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var t in unionTags)
            {
                left.AddTag(t, DurationTarget.Combat);
                right.AddTag(t, DurationTarget.Combat);
            }
        }

        // #38 hex_g_center_hub: 中心枢纽（最靠近第 5 格中心物品继承左右相邻两件物品全部合法可见词条）
        if (hexIds.Contains("hex_g_center_hub") && items.Count >= 2)
        {
            int centerIdx = 0;
            double bestDist = double.MaxValue;
            for (int i = 0; i < items.Count; i++)
            {
                double mid = items[i].StartSlot + GetCardSizeWidth(items[i]) * 0.5;
                double dist = Math.Abs(mid - 5.0);
                if (dist < bestDist) { bestDist = dist; centerIdx = i; }
            }
            var center = items[centerIdx];
            if (centerIdx > 0)
                foreach (var t in GetLegalVisibleTags(items[centerIdx - 1])) center.AddTag(t, DurationTarget.Combat);
            if (centerIdx + 1 < items.Count)
                foreach (var t in GetLegalVisibleTags(items[centerIdx + 1])) center.AddTag(t, DurationTarget.Combat);
        }

        // #64 hex_p_all_tags_unified: 万物同源（手牌+背包合法可见词条共享 + 每种不同词条 +4% 全效能，上限 +40%）
        if (hexIds.Contains("hex_p_all_tags_unified"))
        {
            var allTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in items)
                foreach (var t in GetLegalVisibleTags(c)) allTags.Add(t);
            if (stashCards != null)
            {
                foreach (var sc in stashCards)
                    foreach (var t in GetLegalVisibleTags(sc)) allTags.Add(t);
            }
            foreach (var c in items)
                foreach (var t in allTags) c.AddTag(t, DurationTarget.Combat);
            double mult = 1.0 + Math.Min(0.40, allTags.Count * 0.04);
            foreach (var c in items)
            {
                ScaleCardAttr(c, "DamageAmount", mult);
                ScaleCardAttr(c, "ShieldApplyAmount", mult);
                ScaleCardAttr(c, "HealAmount", mult);
                ScaleCardAttr(c, "BurnApplyAmount", mult);
                ScaleCardAttr(c, "PoisonApplyAmount", mult);
                ScaleCardAttr(c, "RegenApplyAmount", mult);
            }
        }

        // #24 hex_s_slow_burn_shield: 缓步蓄势（CD >= 6s 物品伤害/护盾/灼烧/治疗 +30%）
        // 必须在全部海克斯减 CD 之前判定基础/永久冷却阈值，避免被轻装简行等先减到 5.1s 而漏触发
        if (hexIds.Contains("hex_s_slow_burn_shield"))
        {
            foreach (var c in items)
            {
                if (c.GetAttribute("CooldownMax") >= 6000)
                {
                    ScaleCardAttr(c, "DamageAmount", 1.30);
                    ScaleCardAttr(c, "ShieldApplyAmount", 1.30);
                    ScaleCardAttr(c, "BurnApplyAmount", 1.30);
                    ScaleCardAttr(c, "HealAmount", 1.30);
                }
            }
        }

        // #11 hex_s_light_pack: 轻装简行（每空 1 格 CD -5%，最多计 3 格）
        if (hexIds.Contains("hex_s_light_pack"))
        {
            int unlockedSlots = Math.Clamp(System.Numerics.BitOperations.PopCount((uint)self.Hand.UnlockedMask), 1, 10);
            int usedSlots = items.Sum(GetCardSizeWidth);
            int emptySlots = Math.Clamp(unlockedSlots - usedSlots, 0, 3);
            if (emptySlots > 0)
            {
                double cdr = emptySlots * 0.05;
                foreach (var c in items) ScaleCardCooldown(c, cdr);
            }
        }

        // #12 hex_s_small_swarm: 精巧工坊（每件小型物品使所有小型物品伤害/护盾/回复 +10%，上限 +50%）
        if (hexIds.Contains("hex_s_small_swarm"))
        {
            var smalls = items.Where(c => GetCardSizeWidth(c) == 1).ToList();
            if (smalls.Count > 0)
            {
                double mult = 1.0 + Math.Min(0.50, smalls.Count * 0.10);
                foreach (var c in smalls)
                {
                    ScaleCardAttr(c, "DamageAmount", mult);
                    ScaleCardAttr(c, "ShieldApplyAmount", mult);
                    ScaleCardAttr(c, "HealAmount", mult);
                }
            }
        }

        // #15 hex_s_ember_keeper: 余烬不熄（己方灼烧施加 +15%）
        if (hexIds.Contains("hex_s_ember_keeper"))
        {
            foreach (var c in items) ScaleCardAttr(c, "BurnApplyAmount", 1.15);
        }

        // #18 hex_s_extended_mag: 扩容弹匣（弹药物品 AmmoMax +2, Ammo +2, ReloadAmount +1）
        if (hexIds.Contains("hex_s_extended_mag"))
        {
            foreach (var c in items)
            {
                if (IsAmmoItem(c))
                {
                    c.ModifyAttribute("AmmoMax", "Add", 2, DurationTarget.Combat);
                    c.ModifyAttribute("Ammo", "Add", 2, DurationTarget.Combat);
                }
                if (c.GetAttribute("ReloadAmount") > 0)
                    c.ModifyAttribute("ReloadAmount", "Add", 1, DurationTarget.Combat);
            }
        }

        // #19 hex_s_potion_belt: 炼金腰带（消耗品/药水效果 +35%）
        if (hexIds.Contains("hex_s_potion_belt"))
        {
            foreach (var c in items)
            {
                if (!IsPotionOrConsumable(c)) continue;
                ScaleCardAttr(c, "DamageAmount", 1.35);
                ScaleCardAttr(c, "ShieldApplyAmount", 1.35);
                ScaleCardAttr(c, "HealAmount", 1.35);
                ScaleCardAttr(c, "BurnApplyAmount", 1.35);
                ScaleCardAttr(c, "PoisonApplyAmount", 1.35);
                ScaleCardAttr(c, "RegenApplyAmount", 1.35);
            }
        }

        // #21 hex_s_value_anchor: 价值锚定（每 10 点总价值全物品伤害/护盾/治疗 +1%，上限 +35%）
        if (hexIds.Contains("hex_s_value_anchor"))
        {
            double totalVal = items.Sum(c => Math.Max(0, c.GetAttribute("SellPrice")));
            double bonus = Math.Min(0.35, Math.Floor(totalVal / 10.0) * 0.01);
            if (bonus > 0)
            {
                double mult = 1.0 + bonus;
                foreach (var c in items)
                {
                    ScaleCardAttr(c, "DamageAmount", mult);
                    ScaleCardAttr(c, "ShieldApplyAmount", mult);
                    ScaleCardAttr(c, "HealAmount", mult);
                }
            }
        }

        // #24 hex_s_slow_burn_shield 已前置至海克斯减 CD 之前判定（防被轻装简行降到 <6s 漏吃加成）。

        // #25 hex_s_left_vanguard: 左侧先锋（最左物品 CD -20%, 暴击 +25%）
        if (hexIds.Contains("hex_s_left_vanguard"))
        {
            var left = items[0];
            ScaleCardCooldown(left, 0.20);
            left.ModifyAttribute("CritChance", "Add", 25, DurationTarget.Combat);
        }

        // #26 hex_s_right_anchor: 右侧压阵（最右物品护盾/治疗/再生 +45%）
        if (hexIds.Contains("hex_s_right_anchor"))
        {
            var right = items[^1];
            ScaleCardAttr(right, "ShieldApplyAmount", 1.45);
            ScaleCardAttr(right, "HealAmount", 1.45);
            ScaleCardAttr(right, "RegenApplyAmount", 1.45);
        }

        // 新增白银 hex_s_lone_blade: 孤刃寂声（盘面仅装备 1 件武器时，该武器伤害 +40%、冷却 -15%）
        if (hexIds.Contains("hex_s_lone_blade"))
        {
            var weapons = items.Where(IsWeapon).ToList();
            if (weapons.Count == 1)
            {
                ScaleCardAttr(weapons[0], "DamageAmount", 1.40);
                ScaleCardCooldown(weapons[0], 0.15);
            }
        }

        // 新增黄金 hex_g_crows_watch: 独眼桅杆（盘面仅装备 1 件武器时，该武器暴击率 +40% 且获得吸血）
        if (hexIds.Contains("hex_g_crows_watch"))
        {
            var weapons = items.Where(IsWeapon).ToList();
            if (weapons.Count == 1)
            {
                weapons[0].ModifyAttribute("CritChance", "Add", 40, DurationTarget.Combat);
                weapons[0].ModifyAttribute("Lifesteal", "Add", 100, DurationTarget.Combat);
            }
        }

        // 新增黄金 hex_g_vinyl_cadence: 黑胶余韵（盘面最右侧 1 件物品冷却缩短 25%）
        if (hexIds.Contains("hex_g_vinyl_cadence"))
        {
            ScaleCardCooldown(items[^1], 0.25);
        }

        // 新增黄金 hex_g_gilded_terrace: 金顶观台（盘面最左侧物品战斗内价值翻倍）
        if (hexIds.Contains("hex_g_gilded_terrace"))
        {
            var left = items[0];
            if (left.GetAttribute("SellPrice") > 0)
                left.ModifyAttribute("SellPrice", "Multiply", 2.0, DurationTarget.Combat);
        }

        // #39 hex_g_mirror_symmetry 已移至全部其他冷却/暴击海克斯之后统一结算（并在初始光环收敛后复核对齐）。

        // #46 hex_g_giant_domain: 巨兽领域（盘面无小型物品时全物品伤害/护盾/治疗 +35%，CD -10%）
        if (hexIds.Contains("hex_g_giant_domain") && !items.Any(c => GetCardSizeWidth(c) == 1))
        {
            foreach (var c in items)
            {
                ScaleCardAttr(c, "DamageAmount", 1.35);
                ScaleCardAttr(c, "ShieldApplyAmount", 1.35);
                ScaleCardAttr(c, "HealAmount", 1.35);
                ScaleCardCooldown(c, 0.10);
            }
        }

        // #50 hex_g_vampiric_surge: 嗜血狂潮（全部武器获得吸血 Lifesteal）
        if (hexIds.Contains("hex_g_vampiric_surge"))
        {
            foreach (var c in items)
            {
                if (!IsWeapon(c)) continue;
                c.ModifyAttribute("Lifesteal", "Add", 100, DurationTarget.Combat);
            }
        }

        // #51 hex_g_sky_dominance: 制空权（处于 Flying 状态的物品 CD -25% 且暴击 +30%，标记防战前光环后重复叠加）
        if (hexIds.Contains("hex_g_sky_dominance"))
        {
            foreach (var c in items)
            {
                if (!IsCardEffectivelyFlying(c)) continue;
                if (!c.CombatCustomFlags.Add("hex_sky_dom_applied")) continue;
                ScaleCardCooldown(c, 0.25);
                c.ModifyAttribute("CritChance", "Add", 30, DurationTarget.Combat);
            }
        }

        // #52 hex_g_stash_dividend: 仓库红利（背包每件黄金/钻石/传奇物品 +5% 最大生命与 +5% 伤害/护盾/灼烧/剧毒/治疗，最多 5 件即 +25%）
        if (hexIds.Contains("hex_g_stash_dividend") && stashCards is { Count: > 0 })
        {
            int qualifying = Math.Min(5, stashCards.Count(sc => sc.Tier >= CardTier.Gold));
            if (qualifying > 0)
            {
                self.ModifyAttribute("HealthMax", "Multiply", 1.0 + qualifying * 0.05, DurationTarget.Combat);
                self.CurrentHealth = self.HealthMax;
                double outMult = 1.0 + qualifying * 0.05;
                foreach (var c in items)
                {
                    ScaleCardAttr(c, "DamageAmount", outMult);
                    ScaleCardAttr(c, "BurnApplyAmount", outMult);
                    ScaleCardAttr(c, "PoisonApplyAmount", outMult);
                    ScaleCardAttr(c, "ShieldApplyAmount", outMult);
                    ScaleCardAttr(c, "HealAmount", outMult);
                }
            }
        }

        // #54 hex_g_enchant_catalyst: 附魔催化（附魔物品 CD -15%，伤害/护盾/灼烧/剧毒 +25%）
        if (hexIds.Contains("hex_g_enchant_catalyst"))
        {
            foreach (var c in items)
            {
                if (c.NonTinyEnchantmentCount == 0) continue;
                ScaleCardCooldown(c, 0.15);
                ScaleCardAttr(c, "DamageAmount", 1.25);
                ScaleCardAttr(c, "ShieldApplyAmount", 1.25);
                ScaleCardAttr(c, "BurnApplyAmount", 1.25);
                ScaleCardAttr(c, "PoisonApplyAmount", 1.25);
            }
        }

        // #60 hex_p_crit_singularity: 暴击奇点（溢出 100% 的暴击率 1:1 转化为额外暴击伤害倍率）
        if (hexIds.Contains("hex_p_crit_singularity"))
        {
            foreach (var c in items)
            {
                double effCrit = c.GetAttribute("CritChance") + 45.0;
                if (effCrit > 100.0)
                {
                    double overflow = effCrit - 100.0;
                    c.ModifyAttribute("CritDamage", "Add", overflow, DurationTarget.Combat);
                }
            }
        }

        // #66 hex_p_time_dilation: 时滞力场（敌方全物品基础冷却 +15%）
        if (hexIds.Contains("hex_p_time_dilation"))
        {
            foreach (var ec in GetOrderedHandItems(opp))
            {
                if (ec.GetAttribute("CooldownMax") > 0)
                    ec.ModifyAttribute("CooldownMax", "Multiply", 1.15, DurationTarget.Combat);
            }
        }

        // #70 hex_p_pocket_fold 已前置至 ApplySidePreCombat 顶部（先于幻镜复刻与全部尺寸/空位海克斯），此处不再重复执行。

        // #72 hex_p_enchant_symphony: 附魔交响（盘面每种不同附魔使全物品伤害/护盾/灼烧/剧毒/治疗 +15%，上限 +75%）
        if (hexIds.Contains("hex_p_enchant_symphony"))
        {
            var enchTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in items)
                foreach (var e in c.GetAllEnchantments())
                    if (!string.IsNullOrWhiteSpace(e) && !string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)) enchTypes.Add(e);
            if (enchTypes.Count > 0)
            {
                double mult = 1.0 + Math.Min(0.75, enchTypes.Count * 0.15);
                foreach (var c in items)
                {
                    ScaleCardAttr(c, "DamageAmount", mult);
                    ScaleCardAttr(c, "ShieldApplyAmount", mult);
                    ScaleCardAttr(c, "BurnApplyAmount", mult);
                    ScaleCardAttr(c, "PoisonApplyAmount", mult);
                    ScaleCardAttr(c, "HealAmount", mult);
                }
            }
        }

        // 新增棱彩 hex_p_phantom_flagship: 幽灵旗舰（工具/水生/科技物品冷却 -15%）
        if (hexIds.Contains("hex_p_phantom_flagship"))
        {
            foreach (var c in items)
            {
                if (IsFlagshipTagged(c))
                    ScaleCardCooldown(c, 0.15);
            }
        }

        // 新增棱彩 hex_p_sky_forge: 天穹锻炉（战前每件钻石/传奇物品全输出 +10%，上限 +50%）
        if (hexIds.Contains("hex_p_sky_forge"))
        {
            int highTierCount = items.Count(c => c.Tier >= CardTier.Diamond);
            if (highTierCount > 0)
            {
                double mult = 1.0 + Math.Min(0.50, highTierCount * 0.10);
                foreach (var c in items)
                {
                    ScaleCardAttr(c, "DamageAmount", mult);
                    ScaleCardAttr(c, "ShieldApplyAmount", mult);
                    ScaleCardAttr(c, "BurnApplyAmount", mult);
                    ScaleCardAttr(c, "PoisonApplyAmount", mult);
                    ScaleCardAttr(c, "HealAmount", mult);
                }
            }
        }
        // #39 hex_g_mirror_symmetry: 镜像对称（在全部冷却/暴击海克斯之后统一取最左与最右最高暴击率与更低冷却，且不提前 1000ms 截断）
        if (hexIds.Contains("hex_g_mirror_symmetry") && items.Count >= 2)
        {
            var left = items[0];
            var right = items[^1];
            double maxCrit = Math.Max(left.GetAttribute("CritChance"), right.GetAttribute("CritChance"));
            if (left.GetAttribute("CritChance") < maxCrit)
                left.ModifyAttribute("CritChance", "Add", maxCrit - left.GetAttribute("CritChance"), DurationTarget.Combat);
            if (right.GetAttribute("CritChance") < maxCrit)
                right.ModifyAttribute("CritChance", "Add", maxCrit - right.GetAttribute("CritChance"), DurationTarget.Combat);

            ApplyMirrorSymmetryCooldown(left, right, isAuraLayer: false);
        }
    }
}

/// <summary>
/// H4 战中海克斯事件运行时（单场战斗实例化一次，全库统一阵营级全局 int[2] 冷却 0.25s/0.5s/1s 与单场上限，杜绝单卡独立 ICD 与 0 帧递归）。
/// </summary>
public sealed class HextechCombatRuntime
{
    private readonly PlayerState _p1;
    private readonly PlayerState _p2;
    private readonly IReadOnlySet<string> _p1Hex;
    private readonly IReadOnlySet<string> _p2Hex;

    // ── 统一阵营级全局冷却与计数状态（0 = P1, 1 = P2；零单卡 ICD 字典）──
    private readonly int[] _venomCoatNextMs = new int[2];
    private readonly int[] _precisionStrikeNextMs = new int[2];
    private readonly int[] _overflowChargeNextMs = new int[2];
    private readonly int[] _thornPlateCount = new int[2];
    private readonly int[] _thornPlateNextMs = new int[2];
    private readonly int[] _frostBiteNextMs = new int[2];
    private readonly int[] _slowDrainNextMs = new int[2];
    private readonly int[] _chainResonanceCount = new int[2];
    private readonly int[] _chainResonanceNextMs = new int[2];
    private readonly int[] _eternalFlaskNextMs = new int[2];
    private readonly bool[] _secondWindUsed = new bool[2];
    private readonly bool[] _firstStrikeEchoUsed = new bool[2];
    private readonly bool[] _phoenixRepairUsed = new bool[2];
    private readonly bool[] _cleanseBreathDone = new bool[2];
    private readonly bool[] _zeroGSquadDone = new bool[2];
    private readonly int[] _plagueSpreadNextMs = [3000, 3000];
    private readonly HashSet<string> _timeDilationInverted = new(StringComparer.Ordinal);
    private readonly List<(int Side, CardInstance Card, int ReviveAtMs)> _pendingPhoenix = new();

    // #17 荆棘甲胄：按本帧累计护盾吸收量结算
    private readonly int[] _tickShieldAbsorbed = new int[2];
    private readonly bool[] _tickShieldBroke = new bool[2];

    // #45 末发必暴：下一次装填量 +1 标记（按物品实例追踪待消费的一次性装填加成）
    private readonly HashSet<string> _finalBulletNextReloadBonus = new(StringComparer.Ordinal);

    // #69 炼金永续（重做）：每件弹药/药水/消耗品本场加算叠加记录（上限 10 次，全局 0.5s 冷却）
    private readonly Dictionary<string, (int Stacks, double BaseDmg, double BaseBurn, double BasePoison)> _eternalFlaskStacks = new(StringComparer.Ordinal);

    // ── 新增 17 枚战斗型海克斯运行时状态 ──
    // 潮汐节拍：最左触发与最右触发各自独立 0.5 秒冷却
    private readonly int[] _tidalTempoLeftNextMs = new int[2];
    private readonly int[] _tidalTempoRightNextMs = new int[2];
    private readonly int[] _horizonWatchOppTriggers = new int[2];
    private readonly int[] _horizonWatchNextMs = new int[2];
    private readonly int[] _kindlingCritNextMs = new int[2];
    private readonly int[] _kindlingBurnTicks = new int[2];
    private readonly int[] _fieldBandageLostHp = new int[2];
    private readonly int[] _fieldBandageCount = new int[2];
    private readonly int[] _fieldBandageNextMs = new int[2];
    private readonly int[] _astralCompassNextMs = new int[2];
    private readonly int[] _gildedTerraceStacks = new int[2];
    private readonly int[] _gildedTerraceNextMs = new int[2];
    private readonly int[] _blackpowderTriggers = new int[2];
    private readonly bool[] _blackpowderTriggered = new bool[2];
    private readonly int[] _permafrostOppTriggers = new int[2];
    private readonly int[] _permafrostNextMs = new int[2];
    private readonly int[] _districtShieldAccum = new int[2];
    private readonly int[] _districtNextMs = new int[2];
    private readonly int[] _phantomFlagshipNextMs = new int[2];
    private readonly bool[] _reapersEdgeExecuted = new bool[2];
    // 棱镜折射：伤害折射（灼烧/剧毒）与控制折射（冰冻/减速）双独立 1 秒冷却
    private readonly int[] _prismRefractionDotNextMs = new int[2];
    private readonly int[] _prismRefractionControlNextMs = new int[2];
    private readonly int[] _reverseHourglassNextMs = new int[2];
    private readonly int[] _skyForgeTriggers = new int[2];
    private readonly int[] _skyForgeUpgrades = new int[2];
    private readonly int[] _skyForgeNextMs = new int[2];

    // 防二次折射可重入保护标记
    private bool _inPrismRefraction;

    /// <summary>战中海克斯临时升阶回调（天穹锻炉：交由 CombatSimulator 发射 CardUpgraded 事件、刷新光环/触发器索引并派发 TTriggerOnCardUpgraded）。</summary>
    public Action<PlayerState, CardInstance, CardTier, int>? OnCardTemporarilyUpgraded { get; set; }

    private HextechCombatRuntime(PlayerState p1, PlayerState p2, IReadOnlySet<string> p1Hex, IReadOnlySet<string> p2Hex)
    {
        _p1 = p1;
        _p2 = p2;
        _p1Hex = p1Hex;
        _p2Hex = p2Hex;
    }

    /// <summary>战中海克斯修改卡牌属性时的精准脏追踪回调，消除对 AuraEngine HasExternalCardWriters 全量缓存击穿的依赖。</summary>
    public Action<CardInstance, string>? OnCardAttributeModified { get; set; }

    /// <summary>战中海克斯修改卡牌状态（加速/减速/冰冻/飞行/摧毁复活）时的精准脏追踪回调。</summary>
    public Action? OnCardStatusModified { get; set; }

    private void ModifyCardAttr(CardInstance card, string attr, string op, double val)
    {
        card.ModifyAttribute(attr, op, val, DurationTarget.Combat);
        OnCardAttributeModified?.Invoke(card, attr);
    }

    public static HextechCombatRuntime? Create(PlayerState p1, PlayerState p2, CombatModifiers mod)
    {
        var h1 = mod.P1HextechIds;
        var h2 = mod.P2HextechIds;
        if ((h1 == null || h1.Count == 0) && (h2 == null || h2.Count == 0))
            return null;
        return new HextechCombatRuntime(
            p1, p2,
            h1 ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            h2 ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private int SideOf(PlayerState p) => ReferenceEquals(p, _p1) ? 0 : 1;
    private IReadOnlySet<string> HexOf(PlayerState p) => ReferenceEquals(p, _p1) ? _p1Hex : _p2Hex;
    private IReadOnlySet<string> OppHexOf(PlayerState p) => ReferenceEquals(p, _p1) ? _p2Hex : _p1Hex;
    private PlayerState OppOf(PlayerState p) => ReferenceEquals(p, _p1) ? _p2 : _p1;

    /// <summary>t = 0 开战触发（抢跑发令 / 远洋观测 / 城心共鸣 / 逆流沙漏）。</summary>
    public void OnCombatStart(int timeMs)
    {
        ApplyOpenerForSide(_p1, _p2, _p1Hex);
        ApplyOpenerForSide(_p2, _p1, _p2Hex);
    }

    private void ApplyOpenerForSide(PlayerState self, PlayerState opp, IReadOnlySet<string> hex)
    {
        // #13 hex_s_sprint_start: 开战前 3 秒全物品加速
        if (hex.Contains("hex_s_sprint_start"))
        {
            bool any = false;
            foreach (var c in self.Hand.Cards)
                if (c.GetAttribute("CooldownMax") > 0)
                {
                    c.HasteMs = Math.Max(c.HasteMs, 3000);
                    any = true;
                }
            if (any) OnCardStatusModified?.Invoke();
        }

        // hex_s_horizon_watch: 远洋观测（开战使敌方当前冷却最短的 1 件物品减速 3 秒）
        if (hex.Contains("hex_s_horizon_watch"))
        {
            var fastest = opp.Hand.Cards
                .Where(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0)
                .OrderBy(c => c.GetAttribute("CooldownMax"))
                .FirstOrDefault();
            if (fastest != null)
            {
                fastest.SlowMs += 3000;
                OnCardStatusModified?.Invoke();
            }
        }

        // hex_p_district_resonance: 城心共鸣（开战获得等同于自身最大生命 20% 的护盾）
        if (hex.Contains("hex_p_district_resonance"))
        {
            int initShield = Math.Max(1, (int)Math.Floor(self.HealthMax * 0.20));
            self.Shield = SafeMath.SaturatingAddInt(self.Shield, initShield);
        }

        // hex_p_reverse_hourglass: 逆流沙漏（开战时己方全部物品立刻获得 30% 初始冷却进度）
        if (hex.Contains("hex_p_reverse_hourglass"))
        {
            foreach (var c in self.Hand.Cards)
            {
                double cd = c.GetAttribute("CooldownMax");
                if (cd > 0)
                {
                    int boost = Math.Max(1, (int)Math.Round(cd * 0.30));
                    c.CooldownProgressMs = Math.Min((int)Math.Round(cd), c.CooldownProgressMs + boost);
                }
            }
        }
    }

    /// <summary>每 50ms 仿真步开始时清空本帧护盾吸收累计器。</summary>
    public void BeginTick()
    {
        _tickShieldAbsorbed[0] = 0;
        _tickShieldAbsorbed[1] = 0;
        _tickShieldBroke[0] = false;
        _tickShieldBroke[1] = false;
    }

    /// <summary>每 50ms 仿真步回调：清心吐纳 / 失重编队 / 瘟疫蔓延 / 绝境回春 / 涅槃修复 / 黑火药引 / 帧末荆棘甲胄。</summary>
    public void OnTick(int timeMs, Random rng, Action<PlayerState, CardInstance>? onCardRevived = null)
    {
        FlushFrameThornPlate(timeMs);
        TickSide(_p1, _p2, 0, _p1Hex, timeMs, rng);
        TickSide(_p2, _p1, 1, _p2Hex, timeMs, rng);

        // 涅槃修复到期复活（同步清除 IsDestroyed 与 TActionCardDisable 写入的 IsDisabled，并满充能）
        for (int i = _pendingPhoenix.Count - 1; i >= 0; i--)
        {
            var (side, card, reviveAt) = _pendingPhoenix[i];
            if (timeMs >= reviveAt)
            {
                _pendingPhoenix.RemoveAt(i);
                var owner = side == 0 ? _p1 : _p2;
                card.IsDestroyed = false;
                card.IsDisabled = false;
                if (!owner.Hand.Cards.Contains(card))
                    owner.Hand.Cards.Add(card);
                double cd = card.GetAttribute("CooldownMax");
                if (cd > 0) card.CooldownProgressMs = (int)Math.Round(cd);
                onCardRevived?.Invoke(owner, card);
            }
        }
    }

    private void FlushFrameThornPlate(int timeMs)
    {
        for (int side = 0; side < 2; side++)
        {
            if (!_tickShieldBroke[side] || _tickShieldAbsorbed[side] <= 0) continue;
            var shieldOwner = side == 0 ? _p1 : _p2;
            OnShieldBroken(shieldOwner, _tickShieldAbsorbed[side], timeMs);
            _tickShieldAbsorbed[side] = 0;
            _tickShieldBroke[side] = false;
        }
    }

    private void TickSide(PlayerState self, PlayerState opp, int side, IReadOnlySet<string> hex, int timeMs, Random rng)
    {
        if (hex.Count == 0) return;

        // #27 hex_s_cleanse_breath: 第 6 秒净化一半灼烧/剧毒并回复 10% 最大生命
        if (hex.Contains("hex_s_cleanse_breath") && !_cleanseBreathDone[side] && timeMs >= 6000)
        {
            _cleanseBreathDone[side] = true;
            if (self.Burn > 0) self.Burn /= 2;
            if (self.Poison > 0) self.Poison /= 2;
            int heal = SafeMath.ToSafeInt(Math.Floor(self.HealthMax * 0.10), 1, SafeMath.DefaultCombatMax);
            self.CurrentHealth = SafeMath.SaturatingAddInt(self.CurrentHealth, heal, 0, self.HealthMax);
        }

        // #71 hex_p_zero_g_squad: 第 2 秒最左与最右进入飞行状态（CD -25%, 伤害/护盾 +30%）
        if (hex.Contains("hex_p_zero_g_squad") && !_zeroGSquadDone[side] && timeMs >= 2000)
        {
            _zeroGSquadDone[side] = true;
            var items = HextechCombatEngine.GetOrderedHandItems(self);
            if (items.Count > 0)
            {
                ApplyZeroGFlight(items[0]);
                if (items.Count > 1) ApplyZeroGFlight(items[^1]);
            }
        }

        // #44 hex_g_second_wind: 生命首次跌破 40% 时净化 50% 灼烧/剧毒、全物品充能 1.5s、获 15% 最大生命护盾
        if (hex.Contains("hex_g_second_wind") && !_secondWindUsed[side] && self.CurrentHealth > 0 && self.CurrentHealth < self.HealthMax * 0.40)
        {
            _secondWindUsed[side] = true;
            if (self.Burn > 0) self.Burn /= 2;
            if (self.Poison > 0) self.Poison /= 2;
            self.Shield = SafeMath.SaturatingAddInt(self.Shield, Math.Max(1, (int)Math.Floor(self.HealthMax * 0.15)));
            foreach (var c in self.Hand.Cards)
                if (c.GetAttribute("CooldownMax") > 0)
                    c.CooldownProgressMs += 1500;
        }

        // hex_g_blackpowder_fuse: 黑火药引（敌方灼烧首次达到 40 层时引爆，每场限 1 次）
        if (hex.Contains("hex_g_blackpowder_fuse") && !_blackpowderTriggered[side] && opp.Burn >= 40)
        {
            TriggerBlackpowderDetonation(side, opp);
        }

        // #67 hex_p_plague_spread: 每 3 秒复制敌方最高层数的灼烧或剧毒 15%（单次新增上限 500 层）
        if (hex.Contains("hex_p_plague_spread") && timeMs >= _plagueSpreadNextMs[side])
        {
            _plagueSpreadNextMs[side] = timeMs + 3000;
            if (opp.Burn > 0 || opp.Poison > 0)
            {
                if (opp.Burn >= opp.Poison)
                {
                    int add = Math.Clamp((int)Math.Ceiling(opp.Burn * 0.15), 1, 500);
                    opp.Burn = SafeMath.SaturatingAddInt(opp.Burn, add);
                }
                else
                {
                    int add = Math.Clamp((int)Math.Ceiling(opp.Poison * 0.15), 1, 500);
                    opp.Poison = SafeMath.SaturatingAddInt(opp.Poison, add);
                }
            }
        }
    }

    private void TriggerBlackpowderDetonation(int side, PlayerState opp)
    {
        if (_blackpowderTriggered[side]) return;
        _blackpowderTriggered[side] = true;
        int rawDmg = Math.Max(1, (int)Math.Floor(opp.HealthMax * 0.25));
        ApplyUnblockableOrShieldedDamage(opp, rawDmg, bypassShield: false);
    }

    private static void ApplyUnblockableOrShieldedDamage(PlayerState target, int dmg, bool bypassShield)
    {
        if (dmg <= 0) return;
        int remaining = dmg;
        if (!bypassShield && target.Shield > 0)
        {
            int absorbed = Math.Min(target.Shield, remaining);
            target.Shield -= absorbed;
            remaining -= absorbed;
        }
        if (remaining > 0)
            target.CurrentHealth = Math.Max(0, target.CurrentHealth - remaining);
    }

    private void ApplyZeroGFlight(CardInstance card)
    {
        card.IsFlying = true;
        OnCardStatusModified?.Invoke();
        if (card.GetAttribute("CooldownMax") > 0)
            ModifyCardAttr(card, "CooldownMax", "Multiply", 0.75);
        if (card.GetAttribute("DamageAmount") > 0)
            ModifyCardAttr(card, "DamageAmount", "Multiply", 1.30);
        if (card.GetAttribute("ShieldApplyAmount") > 0)
            ModifyCardAttr(card, "ShieldApplyAmount", "Multiply", 1.30);
    }

    /// <summary>冰冻前拦截（#14 防冻涂层前 5 秒免疫冰冻；#26 右侧压阵最右物品前 4 秒免疫冰冻）。</summary>
    public bool ShouldBlockFreeze(PlayerState targetOwner, CardInstance targetCard, int timeMs)
    {
        var hex = HexOf(targetOwner);
        if (hex.Contains("hex_s_antifreeze") && timeMs < 5000)
            return true;
        if (hex.Contains("hex_s_right_anchor") && timeMs < 4000)
        {
            var rightmost = HextechCombatEngine.GetOrderedHandItems(targetOwner).LastOrDefault();
            if (ReferenceEquals(rightmost, targetCard)) return true;
        }
        return false;
    }

    /// <summary>冰冻后回调（#41 寒霜反噬：2% 最大生命穿透伤上限 5,000，全局 0.5s；棱镜折射：等时长折射给敌方随机 1 件物品，全局 1s，防二次折射）。</summary>
    public void OnAfterFreeze(PlayerState targetOwner, int durationMs, int timeMs, Random rng)
    {
        if (durationMs <= 0) return;
        var attacker = OppOf(targetOwner);
        int atkSide = SideOf(attacker);
        if (HexOf(attacker).Contains("hex_g_frost_bite") && timeMs >= _frostBiteNextMs[atkSide])
        {
            _frostBiteNextMs[atkSide] = timeMs + 500;
            int dmg = Math.Clamp((int)Math.Floor(targetOwner.HealthMax * 0.02 * (durationMs / 1000.0)), 1, 5000);
            targetOwner.CurrentHealth = Math.Max(0, targetOwner.CurrentHealth - dmg);
        }

        // hex_p_prism_refraction: 棱镜折射（敌方施加冰冻时折射等时长冰冻给敌方随机 1 件物品，每 1 秒最多 1 次，防二次折射）
        TryRefractControl(targetOwner, attacker, isFreeze: true, durationMs, timeMs, rng);
    }

    /// <summary>减速后回调（hex_p_prism_refraction 棱镜折射：等时长减速折射给敌方随机 1 件物品，每 1 秒最多 1 次，防二次折射）。</summary>
    public void OnAfterSlow(PlayerState targetOwner, int durationMs, int timeMs, Random rng)
    {
        if (durationMs <= 0) return;
        var attacker = OppOf(targetOwner);
        TryRefractControl(targetOwner, attacker, isFreeze: false, durationMs, timeMs, rng);
    }

    private void TryRefractControl(PlayerState victim, PlayerState attacker, bool isFreeze, int durationMs, int timeMs, Random rng)
    {
        if (_inPrismRefraction || durationMs <= 0) return;
        int victimSide = SideOf(victim);
        if (!HexOf(victim).Contains("hex_p_prism_refraction") || timeMs < _prismRefractionControlNextMs[victimSide]) return;

        var candidates = attacker.Hand.Cards
            .Where(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0)
            .ToList();
        if (candidates.Count == 0) return;

        _prismRefractionControlNextMs[victimSide] = timeMs + 1000;
        _inPrismRefraction = true;
        try
        {
            var pick = candidates[rng.Next(candidates.Count)];
            if (isFreeze)
                pick.FreezeMs = SafeMath.SaturatingAddInt(pick.FreezeMs, durationMs);
            else
                pick.SlowMs = SafeMath.SaturatingAddInt(pick.SlowMs, durationMs);
            OnCardStatusModified?.Invoke();
        }
        finally
        {
            _inPrismRefraction = false;
        }
    }

    /// <summary>灼烧/剧毒施加后回调（hex_p_prism_refraction 棱镜折射：伤害折射独立每 1 秒最多 1 次，向下取整最低 1 层，防二次折射）。</summary>
    public void OnAfterDotApplied(PlayerState targetOwner, bool isBurn, int appliedAmount, int timeMs)
    {
        if (_inPrismRefraction || appliedAmount <= 0) return;
        int victimSide = SideOf(targetOwner);
        if (!HexOf(targetOwner).Contains("hex_p_prism_refraction") || timeMs < _prismRefractionDotNextMs[victimSide]) return;

        int reflected = Math.Max(1, (int)Math.Floor(appliedAmount * 0.50));
        _prismRefractionDotNextMs[victimSide] = timeMs + 1000;
        _inPrismRefraction = true;
        try
        {
            var attacker = OppOf(targetOwner);
            if (isBurn)
                attacker.Burn = SafeMath.SaturatingAddInt(attacker.Burn, reflected);
            else
                attacker.Poison = SafeMath.SaturatingAddInt(attacker.Poison, reflected);
        }
        finally
        {
            _inPrismRefraction = false;
        }
    }

    /// <summary>减速前拦截（#26 右侧压阵最右物品前 4 秒免疫减速）。</summary>
    public bool ShouldBlockSlow(PlayerState targetOwner, CardInstance targetCard, int timeMs)
    {
        var hex = HexOf(targetOwner);
        if (hex.Contains("hex_s_right_anchor") && timeMs < 4000)
        {
            var rightmost = HextechCombatEngine.GetOrderedHandItems(targetOwner).LastOrDefault();
            if (ReferenceEquals(rightmost, targetCard)) return true;
        }
        return false;
    }

    /// <summary>加速前拦截（#66 时滞力场：敌方每件物品首次获得加速反转成等时长减速）。</summary>
    public bool TryInvertHasteToSlow(PlayerState targetOwner, CardInstance targetCard, int durationMs)
    {
        if (!OppHexOf(targetOwner).Contains("hex_p_time_dilation")) return false;
        if (durationMs <= 0 || !_timeDilationInverted.Add(targetCard.InstanceId)) return false;
        targetCard.SlowMs += durationMs;
        OnCardStatusModified?.Invoke();
        return true;
    }

    /// <summary>灼烧/剧毒施加量修正（#43 毒火攻心：敌方同时身负灼烧与剧毒时 +35%）。</summary>
    public int AdjustDotApplyAmount(PlayerState targetOwner, int rawAmount)
    {
        if (rawAmount <= 0) return rawAmount;
        var attackerHex = OppHexOf(targetOwner);
        if (attackerHex.Contains("hex_g_toxic_inferno") && targetOwner.Burn > 0 && targetOwner.Poison > 0)
            return SafeMath.ToSafeInt(Math.Max((double)rawAmount + 1.0, Math.Round(rawAmount * 1.35)), 0, SafeMath.DefaultCombatMax);
        return rawAmount;
    }

    /// <summary>灼烧衰减修正（#15 余烬不熄：敌方灼烧衰减量降低 30%，最低仍衰减 1）。</summary>
    public int AdjustBurnDecay(PlayerState burnOwner, int rawDecay)
    {
        if (rawDecay <= 1) return rawDecay;
        if (OppHexOf(burnOwner).Contains("hex_s_ember_keeper"))
            return Math.Max(1, (int)Math.Floor(rawDecay * 0.70));
        return rawDecay;
    }

    /// <summary>灼烧结算后回调（hex_s_kindling_flint 引火燧石：敌方灼烧每结算满 2 次，为己方最左侧物品充能 0.5 秒）。</summary>
    public void OnBurnTicked(PlayerState burnOwner, int timeMs)
    {
        var attacker = OppOf(burnOwner);
        int atkSide = SideOf(attacker);
        if (!HexOf(attacker).Contains("hex_s_kindling_flint")) return;
        _kindlingBurnTicks[atkSide]++;
        if (_kindlingBurnTicks[atkSide] % 2 == 0)
        {
            var left = HextechCombatEngine.GetOrderedHandItems(attacker)
                .FirstOrDefault(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0);
            if (left != null)
                left.CooldownProgressMs += 500;
        }
    }

    /// <summary>直接伤害修正（#73 沙暴主宰 +40%、终焉镰影对低于 50% 生命敌方 +35%）。</summary>
    public double GetDirectDamageMultiplier(PlayerState attacker, PlayerState target, bool sandstormActive)
    {
        double mult = 1.0;
        if (HasSandstormBoost(attacker, sandstormActive))
            mult *= 1.40;
        if (HexOf(attacker).Contains("hex_p_reapers_edge") && target.HealthMax > 0 && target.CurrentHealth < target.HealthMax * 0.50)
            mult *= 1.35;
        return mult;
    }

    /// <summary>伤害结算后回调：累计本帧护盾吸收量（#17 荆棘甲胄）、血量损失计数（战地包扎）、残血斩杀（终焉镰影）。</summary>
    public void OnDamageResolved(PlayerState target, int shieldAbsorbed, int hpDamage, int prevShield, int timeMs)
    {
        int tgtSide = SideOf(target);
        if (shieldAbsorbed > 0)
        {
            _tickShieldAbsorbed[tgtSide] = SafeMath.SaturatingAddInt(_tickShieldAbsorbed[tgtSide], shieldAbsorbed);
            if (prevShield > 0 && target.Shield <= 0)
                _tickShieldBroke[tgtSide] = true;
        }

        // hex_s_field_bandage: 战地包扎（每累计损失最大生命 20% 血量，回复 10% 最大生命并净化 25% 火/毒，上限 4 次，每 0.5 秒最多 1 次）
        if (hpDamage > 0 && target.CurrentHealth > 0 && HexOf(target).Contains("hex_s_field_bandage"))
        {
            _fieldBandageLostHp[tgtSide] = SafeMath.SaturatingAddInt(_fieldBandageLostHp[tgtSide], hpDamage);
            int threshold = Math.Max(1, (int)Math.Floor(target.HealthMax * 0.20));
            if (_fieldBandageCount[tgtSide] < 4 && _fieldBandageLostHp[tgtSide] >= threshold && timeMs >= _fieldBandageNextMs[tgtSide])
            {
                _fieldBandageLostHp[tgtSide] -= threshold;
                _fieldBandageCount[tgtSide]++;
                _fieldBandageNextMs[tgtSide] = timeMs + 500;
                int heal = SafeMath.ToSafeInt(Math.Floor(target.HealthMax * 0.10), 1, SafeMath.DefaultCombatMax);
                target.CurrentHealth = SafeMath.SaturatingAddInt(target.CurrentHealth, heal, 0, target.HealthMax);
                if (target.Burn > 0) target.Burn = Math.Max(0, target.Burn - Math.Max(1, (int)Math.Floor(target.Burn * 0.25)));
                if (target.Poison > 0) target.Poison = Math.Max(0, target.Poison - Math.Max(1, (int)Math.Floor(target.Poison * 0.25)));
            }
        }

        // hex_p_reapers_edge: 终焉镰影（敌方护盾为 0 且生命值跌破 20% 时立刻斩杀，每场限 1 次）
        var attacker = OppOf(target);
        int atkSide = SideOf(attacker);
        if (!_reapersEdgeExecuted[atkSide]
            && HexOf(attacker).Contains("hex_p_reapers_edge")
            && target.Shield <= 0
            && target.CurrentHealth > 0
            && target.HealthMax > 0
            && target.CurrentHealth < target.HealthMax * 0.20)
        {
            _reapersEdgeExecuted[atkSide] = true;
            target.CurrentHealth = 0;
        }
    }

    /// <summary>护盾获得后回调（hex_p_district_resonance 城心共鸣：每累计新获得最大生命 25% 护盾，对敌方造成当前护盾 20% 伤害，每 1 秒最多 1 次）。</summary>
    public void OnShieldGained(PlayerState target, int gainedAmount, int timeMs)
    {
        if (gainedAmount <= 0) return;
        int side = SideOf(target);
        if (!HexOf(target).Contains("hex_p_district_resonance")) return;

        _districtShieldAccum[side] = SafeMath.SaturatingAddInt(_districtShieldAccum[side], gainedAmount);
        int threshold = Math.Max(1, (int)Math.Floor(target.HealthMax * 0.25));
        if (_districtShieldAccum[side] >= threshold && timeMs >= _districtNextMs[side] && target.Shield > 0)
        {
            _districtShieldAccum[side] -= threshold;
            _districtNextMs[side] = timeMs + 1000;
            int dmg = Math.Max(1, (int)Math.Floor(target.Shield * 0.20));
            ApplyUnblockableOrShieldedDamage(OppOf(target), dmg, bypassShield: false);
        }
    }

    /// <summary>暴击回调（#16 淬毒刃口 / #30 精准打击 / 引火燧石 / 逆流沙漏，全部采用阵营级全局 int[2] 0.5 秒冷却）。</summary>
    public void OnCardCritted(PlayerState owner, CardInstance card, int timeMs)
    {
        int side = SideOf(owner);
        var hex = HexOf(owner);
        var opp = OppOf(owner);

        // #16 hex_s_venom_coat: 武器暴击附加 10% 基础伤害剧毒（全局 0.5s）
        if (hex.Contains("hex_s_venom_coat") && HextechCombatEngine.IsWeapon(card) && timeMs >= _venomCoatNextMs[side])
        {
            _venomCoatNextMs[side] = timeMs + 500;
            int poisonAdd = Math.Max(1, (int)Math.Floor(card.GetAttribute("DamageAmount") * 0.10));
            opp.Poison = SafeMath.SaturatingAddInt(opp.Poison, poisonAdd);
        }

        // #30 hex_g_precision_strike: 暴击为相邻 1 件物品充能 0.5 秒（全局 0.5s）
        if (hex.Contains("hex_g_precision_strike") && timeMs >= _precisionStrikeNextMs[side])
        {
            _precisionStrikeNextMs[side] = timeMs + 500;
            var ordered = HextechCombatEngine.GetOrderedHandItems(owner);
            int idx = ordered.IndexOf(card);
            if (idx >= 0)
            {
                CardInstance? adj = idx + 1 < ordered.Count ? ordered[idx + 1] : (idx > 0 ? ordered[idx - 1] : null);
                if (adj != null && adj.GetAttribute("CooldownMax") > 0)
                    adj.CooldownProgressMs += 500;
            }
        }

        // hex_s_kindling_flint: 引火燧石（己方物品暴击对敌方施加 5 层灼烧，每 0.5 秒最多 1 次）
        if (hex.Contains("hex_s_kindling_flint") && timeMs >= _kindlingCritNextMs[side])
        {
            _kindlingCritNextMs[side] = timeMs + 500;
            opp.Burn = SafeMath.SaturatingAddInt(opp.Burn, 5);
        }

        // hex_p_reverse_hourglass: 逆流沙漏（暴击使敌方剩余冷却最短的 1 件物品冷却进度倒退 0.5 秒，每 0.5 秒最多 1 次）
        if (hex.Contains("hex_p_reverse_hourglass") && timeMs >= _reverseHourglassNextMs[side])
        {
            CardInstance? shortestRem = null;
            double minRem = double.MaxValue;
            foreach (var ec in opp.Hand.Cards)
            {
                if (ec.IsDestroyed || ec.IsDisabled) continue;
                double cd = ec.GetAttribute("CooldownMax");
                if (cd <= 0) continue;
                double rem = Math.Max(0, cd - ec.CooldownProgressMs);
                if (rem < minRem) { minRem = rem; shortestRem = ec; }
            }
            if (shortestRem != null)
            {
                _reverseHourglassNextMs[side] = timeMs + 500;
                shortestRem.CooldownProgressMs = Math.Max(0, shortestRem.CooldownProgressMs - 500);
            }
        }
    }

    /// <summary>物品触发回调（#42 泥沼汲取 / #65 链式共振 / #69 炼金永续及全部新增触发型海克斯）。</summary>
    public void OnCardTriggered(PlayerState owner, CardInstance card, int timeMs, Random rng)
    {
        if (!string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            return;

        int side = SideOf(owner);
        var selfHex = HexOf(owner);
        var opp = OppOf(owner);
        int oppSide = 1 - side;
        var oppHex = HexOf(opp);

        // #65 hex_p_chain_resonance: 己方物品每累计触发 5 次，为剩余冷却最长物品充能 1.5 秒（全局 0.5s；蓄能计数防冷却窗吞触发）
        if (selfHex.Contains("hex_p_chain_resonance"))
        {
            _chainResonanceCount[side]++;
            if (_chainResonanceCount[side] >= 5 && timeMs >= _chainResonanceNextMs[side])
            {
                CardInstance? longest = null;
                double maxRem = -1;
                foreach (var c in owner.Hand.Cards)
                {
                    if (c.IsDestroyed || c.IsDisabled) continue;
                    double cd = c.GetAttribute("CooldownMax");
                    if (cd <= 0) continue;
                    double rem = Math.Max(0, cd - c.CooldownProgressMs);
                    if (rem > maxRem) { maxRem = rem; longest = c; }
                }
                if (longest != null)
                {
                    _chainResonanceCount[side] -= 5;
                    _chainResonanceNextMs[side] = timeMs + 500;
                    longest.CooldownProgressMs += 1500;
                }
            }
        }

        // #42 hex_g_slow_drain: 敌方处于减速状态下触发时，己方随机 1 件未满充能物品充能 0.5 秒（全局 0.5s）
        if (oppHex.Contains("hex_g_slow_drain") && card.SlowMs > 0 && timeMs >= _slowDrainNextMs[oppSide])
        {
            _slowDrainNextMs[oppSide] = timeMs + 500;
            var candidates = opp.Hand.Cards
                .Where(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0 && c.CooldownProgressMs < c.GetAttribute("CooldownMax"))
                .ToList();
            if (candidates.Count > 0)
            {
                var pick = candidates[rng.Next(candidates.Count)];
                pick.CooldownProgressMs += 500;
            }
        }

        // #69 hex_p_eternal_flask（重做）: 弹药/药水/消耗品每次触发自身本场伤害/灼烧/剧毒 +50%（加算上限 10 次，全局 0.5s）
        if (selfHex.Contains("hex_p_eternal_flask")
            && (HextechCombatEngine.IsAmmoItem(card) || HextechCombatEngine.IsPotionOrConsumable(card))
            && timeMs >= _eternalFlaskNextMs[side])
        {
            if (!_eternalFlaskStacks.TryGetValue(card.InstanceId, out var rec))
            {
                rec = (0, card.GetAttribute("DamageAmount"), card.GetAttribute("BurnApplyAmount"), card.GetAttribute("PoisonApplyAmount"));
            }
            if (rec.Stacks < 10)
            {
                _eternalFlaskNextMs[side] = timeMs + 500;
                rec.Stacks++;
                _eternalFlaskStacks[card.InstanceId] = rec;
                if (rec.BaseDmg > 0) ModifyCardAttr(card, "DamageAmount", "Add", rec.BaseDmg * 0.50);
                if (rec.BaseBurn > 0) ModifyCardAttr(card, "BurnApplyAmount", "Add", rec.BaseBurn * 0.50);
                if (rec.BasePoison > 0) ModifyCardAttr(card, "PoisonApplyAmount", "Add", rec.BasePoison * 0.50);
            }
        }

        // hex_s_tidal_tempo: 潮汐节拍（最左触发加速右侧相邻 1.5s，最右触发加速左侧相邻 1.5s；左右两项各自每 0.5 秒最多 1 次）
        if (selfHex.Contains("hex_s_tidal_tempo"))
        {
            var ordered = HextechCombatEngine.GetOrderedHandItems(owner);
            if (ordered.Count >= 2)
            {
                if (ReferenceEquals(ordered[0], card) && timeMs >= _tidalTempoLeftNextMs[side])
                {
                    var rightAdj = ordered[1];
                    if (!rightAdj.IsDestroyed && !rightAdj.IsDisabled && rightAdj.GetAttribute("CooldownMax") > 0)
                    {
                        _tidalTempoLeftNextMs[side] = timeMs + 500;
                        rightAdj.HasteMs = SafeMath.SaturatingAddInt(rightAdj.HasteMs, 1500);
                        OnCardStatusModified?.Invoke();
                    }
                }
                else if (ReferenceEquals(ordered[^1], card) && timeMs >= _tidalTempoRightNextMs[side])
                {
                    var leftAdj = ordered[^2];
                    if (!leftAdj.IsDestroyed && !leftAdj.IsDisabled && leftAdj.GetAttribute("CooldownMax") > 0)
                    {
                        _tidalTempoRightNextMs[side] = timeMs + 500;
                        leftAdj.HasteMs = SafeMath.SaturatingAddInt(leftAdj.HasteMs, 1500);
                        OnCardStatusModified?.Invoke();
                    }
                }
            }
        }

        // hex_s_horizon_watch: 远洋观测（敌方每累计触发 4 次物品，随机使敌方 1 件未减速物品减速 1.5 秒，全局 0.5s；蓄能计数防冷却窗吞触发）
        if (oppHex.Contains("hex_s_horizon_watch"))
        {
            _horizonWatchOppTriggers[oppSide]++;
            if (_horizonWatchOppTriggers[oppSide] >= 4 && timeMs >= _horizonWatchNextMs[oppSide])
            {
                var unslowed = owner.Hand.Cards
                    .Where(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0 && c.SlowMs <= 0)
                    .ToList();
                if (unslowed.Count > 0)
                {
                    _horizonWatchOppTriggers[oppSide] -= 4;
                    _horizonWatchNextMs[oppSide] = timeMs + 500;
                    var pick = unslowed[rng.Next(unslowed.Count)];
                    pick.SlowMs = SafeMath.SaturatingAddInt(pick.SlowMs, 1500);
                    OnCardStatusModified?.Invoke();
                }
            }
        }

        // hex_g_astral_compass: 星轨罗盘（非武器物品触发时，为己方随机 1 件有冷却物品加速 1 秒，全局 0.5s）
        if (selfHex.Contains("hex_g_astral_compass") && !HextechCombatEngine.IsWeapon(card) && timeMs >= _astralCompassNextMs[side])
        {
            var candidates = owner.Hand.Cards
                .Where(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0)
                .ToList();
            if (candidates.Count > 0)
            {
                _astralCompassNextMs[side] = timeMs + 500;
                var pick = candidates[rng.Next(candidates.Count)];
                pick.HasteMs = SafeMath.SaturatingAddInt(pick.HasteMs, 1000);
                OnCardStatusModified?.Invoke();
            }
        }

        // hex_g_gilded_terrace: 金顶观台（最左侧物品触发时全场物品本场基础伤/盾/火/毒 +10%，上限 5 次，全局 0.5s）
        if (selfHex.Contains("hex_g_gilded_terrace") && _gildedTerraceStacks[side] < 5 && timeMs >= _gildedTerraceNextMs[side])
        {
            var ordered = HextechCombatEngine.GetOrderedHandItems(owner);
            if (ordered.Count > 0 && ReferenceEquals(ordered[0], card))
            {
                _gildedTerraceStacks[side]++;
                _gildedTerraceNextMs[side] = timeMs + 500;
                foreach (var c in ordered)
                {
                    if (c.GetAttribute("DamageAmount") > 0) ModifyCardAttr(c, "DamageAmount", "Multiply", 1.10);
                    if (c.GetAttribute("ShieldApplyAmount") > 0) ModifyCardAttr(c, "ShieldApplyAmount", "Multiply", 1.10);
                    if (c.GetAttribute("BurnApplyAmount") > 0) ModifyCardAttr(c, "BurnApplyAmount", "Multiply", 1.10);
                    if (c.GetAttribute("PoisonApplyAmount") > 0) ModifyCardAttr(c, "PoisonApplyAmount", "Multiply", 1.10);
                }
            }
        }

        // hex_g_blackpowder_fuse: 黑火药引（己方累计触发 10 次物品时引爆，每场限 1 次）
        if (selfHex.Contains("hex_g_blackpowder_fuse") && !_blackpowderTriggered[side])
        {
            _blackpowderTriggers[side]++;
            if (_blackpowderTriggers[side] >= 10)
                TriggerBlackpowderDetonation(side, opp);
        }

        // hex_p_permafrost_echo: 永冻回响（敌方每累计触发 3 次物品，随机冻结敌方 1 件未冰冻物品 1 秒并造成敌方最大生命 5% 伤害，每 1 秒最多 1 次；蓄能计数防冷却窗吞触发）
        if (oppHex.Contains("hex_p_permafrost_echo"))
        {
            _permafrostOppTriggers[oppSide]++;
            if (_permafrostOppTriggers[oppSide] >= 3 && timeMs >= _permafrostNextMs[oppSide])
            {
                _permafrostOppTriggers[oppSide] -= 3;
                _permafrostNextMs[oppSide] = timeMs + 1000;
                var unfrozen = owner.Hand.Cards
                    .Where(c => !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0 && c.FreezeMs <= 0)
                    .ToList();
                if (unfrozen.Count > 0)
                {
                    var pick = unfrozen[rng.Next(unfrozen.Count)];
                    pick.FreezeMs = SafeMath.SaturatingAddInt(pick.FreezeMs, 1000);
                    OnCardStatusModified?.Invoke();
                }
                int dmg = Math.Max(1, (int)Math.Floor(owner.HealthMax * 0.05));
                ApplyUnblockableOrShieldedDamage(owner, dmg, bypassShield: false);
            }
        }

        // hex_p_phantom_flagship: 幽灵旗舰（工具/水生/科技物品触发时，为盘面随机 1 件其他物品充能 0.5 秒，全局 0.5s）
        if (selfHex.Contains("hex_p_phantom_flagship") && HextechCombatEngine.IsFlagshipTagged(card) && timeMs >= _phantomFlagshipNextMs[side])
        {
            var others = owner.Hand.Cards
                .Where(c => !ReferenceEquals(c, card) && !c.IsDestroyed && !c.IsDisabled && c.GetAttribute("CooldownMax") > 0)
                .ToList();
            if (others.Count > 0)
            {
                _phantomFlagshipNextMs[side] = timeMs + 500;
                var pick = others[rng.Next(others.Count)];
                pick.CooldownProgressMs += 500;
            }
        }

        // hex_p_sky_forge: 天穹锻炉（己方每累计触发 5 次物品，随机 1 件未达钻石阶物品本场临时升 1 阶，上限 3 次，全局 0.5s；蓄能计数防冷却窗吞触发并回传升阶事件）
        if (selfHex.Contains("hex_p_sky_forge") && _skyForgeUpgrades[side] < 3)
        {
            _skyForgeTriggers[side]++;
            if (_skyForgeTriggers[side] >= 5 && timeMs >= _skyForgeNextMs[side])
            {
                var upgradable = HextechCombatEngine.GetOrderedHandItems(owner)
                    .Where(c => !c.IsDestroyed && !c.IsDisabled && c.Tier < CardTier.Diamond && c.CanUpgrade())
                    .ToList();
                if (upgradable.Count > 0)
                {
                    var pick = upgradable[rng.Next(upgradable.Count)];
                    var prevTier = pick.Tier;
                    if (pick.TryUpgrade(isTemporary: true) && pick.Tier != prevTier)
                    {
                        _skyForgeTriggers[side] -= 5;
                        _skyForgeUpgrades[side]++;
                        _skyForgeNextMs[side] = timeMs + 500;
                        OnCardTemporarilyUpgraded?.Invoke(owner, pick, pick.Tier, timeMs);
                    }
                }
            }
        }
    }

    /// <summary>#53 先手回响：己方本场第一个触发的主动物品获得 +1 额外触发。</summary>
    public bool TryConsumeFirstStrikeEcho(PlayerState owner)
    {
        int side = SideOf(owner);
        if (_firstStrikeEchoUsed[side] || !HexOf(owner).Contains("hex_g_first_strike_echo"))
            return false;
        _firstStrikeEchoUsed[side] = true;
        return true;
    }

    /// <summary>#45 末发必暴：消耗最后 1 发弹药时必暴 + 伤害/效果 +50%，并登记下次装填 +1。</summary>
    public bool IsFinalBulletActive(PlayerState owner, CardInstance card)
        => HexOf(owner).Contains("hex_g_final_bullet")
        && card.EffectiveAmmoMax > 0
        && card.CurrentAmmo == 1;

    /// <summary>#45 末发必暴：记录该卡已触发末发，下一次装填量 +1。</summary>
    public void MarkFinalBulletReloadBonus(CardInstance card)
    {
        _finalBulletNextReloadBonus.Add(card.InstanceId);
    }

    /// <summary>#45 末发必暴：消耗并返回该卡本次装填额外 +1 加成。</summary>
    public int ConsumeFinalBulletReloadBonus(CardInstance card)
        => _finalBulletNextReloadBonus.Remove(card.InstanceId) ? 1 : 0;

    /// <summary>物品被摧毁回调（#20 残骸回收获价值×25护盾；#47 涅槃修复 2s 后无损复活并满充能 1/场）。</summary>
    public void OnCardDestroyed(PlayerState owner, CardInstance card, int timeMs)
    {
        int side = SideOf(owner);
        var hex = HexOf(owner);
        if (hex.Contains("hex_s_scrap_salvage"))
        {
            int val = SafeMath.ToSafeInt(Math.Round(card.GetAttribute("SellPrice")), 1, SafeMath.DefaultCombatMax);
            int shieldGain = SafeMath.ToSafeInt((double)val * 25.0, 0, SafeMath.DefaultCombatMax);
            owner.Shield = SafeMath.SaturatingAddInt(owner.Shield, shieldGain);
        }
        if (hex.Contains("hex_g_phoenix_repair") && !_phoenixRepairUsed[side])
        {
            _phoenixRepairUsed[side] = true;
            _pendingPhoenix.Add((side, card, timeMs + 2000));
        }
    }

    /// <summary>#68 血盾转化：溢出治疗/再生 100% 转化为护盾。</summary>
    public void OnOverheal(PlayerState target, int overflowAmount)
    {
        if (overflowAmount > 0 && HexOf(target).Contains("hex_p_blood_to_aegis"))
            target.Shield = SafeMath.SaturatingAddInt(target.Shield, overflowAmount);
    }

    /// <summary>#17 荆棘甲胄：护盾被击破归零时，按本帧累计护盾吸收量的 25% 反弹伤害（每场上限 4 次，全局 1 秒冷却）。</summary>
    public void OnShieldBroken(PlayerState shieldOwner, int absorbedDamage, int timeMs)
    {
        int side = SideOf(shieldOwner);
        if (!HexOf(shieldOwner).Contains("hex_s_thorn_plate")) return;
        if (_thornPlateCount[side] >= 4 || timeMs < _thornPlateNextMs[side] || absorbedDamage <= 0) return;
        _thornPlateCount[side]++;
        _thornPlateNextMs[side] = timeMs + 1000;
        int reflect = Math.Max(1, (int)Math.Floor(absorbedDamage * 0.25));
        var opp = OppOf(shieldOwner);
        opp.CurrentHealth = Math.Max(0, opp.CurrentHealth - reflect);
    }

    /// <summary>#40 余电回收：每溢出 0.1 秒转化为 15 点护盾（全局 0.5 秒冷却）。</summary>
    public void OnChargeOverflow(PlayerState owner, CardInstance card, double overflowMs, int timeMs)
    {
        int side = SideOf(owner);
        if (overflowMs <= 0 || !HexOf(owner).Contains("hex_g_overflow_charge")) return;
        if (timeMs < _overflowChargeNextMs[side]) return;
        _overflowChargeNextMs[side] = timeMs + 500;
        int shieldAdd = Math.Max(1, (int)Math.Floor(overflowMs * 0.15));
        owner.Shield = SafeMath.SaturatingAddInt(owner.Shield, shieldAdd);
    }

    /// <summary>#73 沙暴主宰：己方受到的沙暴伤害减半；沙暴降临后伤害/护盾 +40%。</summary>
    public int AdjustSandstormDamage(PlayerState target, int rawDamage)
        => rawDamage <= 0 ? 0 : (HexOf(target).Contains("hex_p_sandstorm_lord") ? Math.Max(1, rawDamage / 2) : rawDamage);

    public bool HasSandstormBoost(PlayerState owner, bool sandstormActive)
        => sandstormActive && HexOf(owner).Contains("hex_p_sandstorm_lord");
}
