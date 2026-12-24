using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;

namespace BazaarCore.Runtime;

/// <summary>
/// Layer 1A 附魔写入 / 融合合并 / 清除统一结构化变更结果（供 Core 引擎与 Server EnchantmentConvergenceHub 唯一消费）。
/// </summary>
public readonly record struct EnchantmentMutationResult(
    bool Applied,
    string? EffectivePrimaryEnchantment,
    string? PreviousPrimaryEnchantment,
    bool TinyApplied,
    bool PrimaryChanged,
    bool ExtraEnchantmentsChanged,
    string? RejectedReason = null);

/// <summary>
/// 运行时卡牌实例（物品 / 技能 / 效果卡），支持品质合并、四层 Duration 属性栈 + 光环层、13种附魔与Quest解锁。
/// </summary>
public sealed class CardInstance
{
    public string InstanceId { get; private set; }
    public CardTemplate Template { get; }
    public CardTier Tier { get; private set; }
    public string? Enchantment { get; private set; }

    /// <summary>
    /// 原地重绑定卡牌实例 ID（供 ShopEngine / RunState 对齐前缀 InstanceId 时保持同一对象引用且不丢失外部覆写的 BaseAttributes，P0-03）。
    /// </summary>
    public void ReassignInstanceId(string newInstanceId)
    {
        if (string.IsNullOrWhiteSpace(newInstanceId))
            throw new ArgumentException("newInstanceId 不能为空。", nameof(newInstanceId));
        InstanceId = newInstanceId;
    }

    /// <summary>非战斗临时状态下的永久品质（用于区分战斗内临时升阶与永久升阶）。</summary>
    public CardTier PermanentTier { get; private set; }

    /// <summary>非战斗临时状态下的永久附魔（用于区分战斗内临时附魔与永久附魔）。</summary>
    public string? PermanentEnchantment { get; private set; }

    /// <summary>当日临时附魔（UntilEndOfDay，当日内进入战斗时保留，过天清理）。</summary>
    public string? DayEnchantment { get; private set; }

    /// <summary>本小时临时附魔（UntilEndOfHour，本小时内进入战斗时保留，过小时清理）。</summary>
    public string? HourEnchantment { get; private set; }

    /// <summary>常规模式多附魔硬上限（万物附魔最高 5 槽 + 海克斯额外附魔槽最高 +2，合计封顶 7；默认万物附魔 2 槽 + 棱彩军械库 +1 = 3）。</summary>
    public const int HardMaxEnchantmentSlots = 7;

    /// <summary>Phase 2 完全体多重附魔模式无上限 Set 槽位上界（覆盖全部官方 13 种及自定义 Mod 附魔）。</summary>
    public const int UnlimitedEnchantmentSlots = 64;

    /// <summary>当前生效的额外附魔槽（槽位 1..N-1，按新→旧排序；不含主附魔 Enchantment 也不含 Tiny）。</summary>
    public List<string> ExtraEnchantments { get; } = new();

    /// <summary>持久层的额外附魔槽（战后回退与跨天/跨小时保留）。</summary>
    public List<string> PermanentExtraEnchantments { get; } = new();

    /// <summary>当日临时层的额外附魔槽（过天独立清空）。</summary>
    public List<string> DayExtraEnchantments { get; } = new();

    /// <summary>本小时临时层的额外附魔槽（过小时独立清空）。</summary>
    public List<string> HourExtraEnchantments { get; } = new();

    /// <summary>战斗临时附魔桶（仅存在于战斗克隆体，战后整桶清空，绝不回写 PermanentEnchantments）。</summary>
    public List<string> CombatEnchantments { get; } = new();

    /// <summary>Phase 1A/1B 局级确定性尺寸覆写（RandomSize / AllMini-ForceSmall 使用，不改原模板价格）。</summary>
    public CardSize? SizeOverride { get; set; }

    /// <summary>Phase 1A 局级确定性基础标签覆写（RandomTags 在 Step 0 替代 Template.Tags，100% 保留附魔/Quest/动态标签）。</summary>
    public List<string>? BaseTagsOverride { get; set; }

    /// <summary>返回当前全部生效附魔（槽位 0 主附魔在前，后接额外附魔，按新→旧有序去重）。</summary>
    public List<string> GetAllEnchantments()
    {
        var list = new List<string>(1 + ExtraEnchantments.Count);
        if (!string.IsNullOrEmpty(Enchantment))
            list.Add(Enchantment);
        for (int i = 0; i < ExtraEnchantments.Count; i++)
        {
            var e = ExtraEnchantments[i];
            if (!string.IsNullOrEmpty(e) && !ListContainsIgnoreCase(list, e))
                list.Add(e);
        }
        return list;
    }

    /// <summary>返回持久层全部附魔（主永久附魔在前，后接永久额外附魔）。</summary>
    public List<string> GetAllPermanentEnchantments()
    {
        var list = new List<string>(1 + PermanentExtraEnchantments.Count);
        if (!string.IsNullOrEmpty(PermanentEnchantment))
            list.Add(PermanentEnchantment);
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++)
        {
            var e = PermanentExtraEnchantments[i];
            if (!string.IsNullOrEmpty(e) && !ListContainsIgnoreCase(list, e))
                list.Add(e);
        }
        return list;
    }

    /// <summary>判断是否已持有指定附魔（不区分大小写，覆盖主附魔与全部额外附魔槽）。</summary>
    public bool HasEnchantment(string? enchantment)
    {
        if (string.IsNullOrEmpty(enchantment)) return false;
        if (string.Equals(Enchantment, enchantment, StringComparison.OrdinalIgnoreCase)) return true;
        for (int i = 0; i < ExtraEnchantments.Count; i++)
        {
            if (string.Equals(ExtraEnchantments[i], enchantment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>当前占用的非 Tiny 附魔槽数量（迷你 Tiny 不占附魔槽）。</summary>
    public int NonTinyEnchantmentCount
    {
        get
        {
            int count = 0;
            if (!string.IsNullOrEmpty(Enchantment) && !string.Equals(Enchantment, "Tiny", StringComparison.OrdinalIgnoreCase))
                count++;
            for (int i = 0; i < ExtraEnchantments.Count; i++)
            {
                var e = ExtraEnchantments[i];
                if (!string.IsNullOrEmpty(e)
                    && !string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(e, Enchantment, StringComparison.OrdinalIgnoreCase))
                    count++;
            }
            return count;
        }
    }

    /// <summary>若在战斗中触发永久变形，记录替换后模板 Id。</summary>
    public string? TransformReplacementTemplateId { get; set; }

    /// <summary>若为战斗中永久变形生成的新卡，记录被替换的原始卡牌 InstanceId。</summary>
    public string? TransformedFromInstanceId { get; set; }

    /// <summary>标记是否为战斗内临时生成/临时变形卡牌（战后不回写原玩家状态）。</summary>
    public bool IsCombatTemporary { get; set; }

    /// <summary>镜渊倒转仪（Polarity Inverter）实例级永久方向反转标记（互换左右/最左/最右语义、文本与插画水平镜像）。</summary>
    public bool IsDirectionReversed { get; set; }

    /// <summary>禁忌卡牌灵魂缝合持久化数据（记录供体、配方、标签、附魔、属性增量与缝合能力/光环摘要）。</summary>
    public GraftedCardData? GraftedData { get; set; }

    /// <summary>灵魂缝合附加的运行态能力列表（随 RebuildTierAndEnchantmentData 并入 ActiveAbilities，完整参与 CombatSimulator 结算）。</summary>
    public List<AbilityDefinition> GraftedAbilities { get; } = new();

    /// <summary>灵魂缝合附加的运行态光环列表（随 RebuildTierAndEnchantmentData 并入 ActiveAuras，完整参与 AuraEngine 结算）。</summary>
    public List<AuraDefinition> GraftedAuras { get; } = new();

    /// <summary>公开收口方法：重建品阶、附魔、任务与灵魂缝合后的有效属性/能力/光环视图。</summary>
    public void RebuildEffectiveAbilities() => RebuildTierAndEnchantmentData();

    /// <summary>P0-06：变形前原卡销毁/禁用态快照，供 TimedTransformExpiry 到期还原时严守原始状态（防 TransformDestroyed 免费复活）。</summary>
    internal bool PreTransformWasDestroyed { get; set; }
    internal bool PreTransformWasDisabled { get; set; }

    /// <summary>由 PlayerState.CloneForCombat() 记录的同 InstanceId 源卡引用。</summary>
    public CardInstance? CombatSourceCard { get; internal set; }

    /// <summary>所在区域槽位起始下标（0..9）；未上阵则为 -1。</summary>
    public int StartSlot { get; set; } = -1;
    /// <summary>最左槽位编号（SocketEffects/Item 与官方 LeftSocketId 口径对齐）。</summary>
    public int LeftSocketId => StartSlot;
    /// <summary>当前卡牌是否处于 Tiny 缩小状态（Tiny 属性 &gt; 0 或携带有效 Tiny 标签）。</summary>
    public bool IsTiny
        => GetRawScalar("Tiny") > 0 || HasExplicitTag("Tiny");
    /// <summary>
    /// 当前有效物理尺寸（受 Tiny 状态影响：Large → Medium，Medium → Small，Small → Small）。
    /// </summary>
    public CardSize EffectiveSize
    {
        get
        {
            var baseSize = SizeOverride ?? Template.CardSize;
            if (!IsTiny) return baseSize;
            return baseSize switch
            {
                CardSize.Large => CardSize.Medium,
                CardSize.Medium => CardSize.Small,
                _ => CardSize.Small
            };
        }
    }
    /// <summary>D1-P1-13 (#118-4)：战中容量溢出时的临时无重叠宽度上限（非空时钳制 SlotWidth 而不驱逐在场卡，脱战自动清空）。</summary>
    internal int? EffectiveCombatWidthCap { get; set; }
    /// <summary>未经战中溢出钳制的真实目标槽位宽度（受 SizeOverride 与 Tiny 共同决定）。</summary>
    public int BaseSlotWidth => EffectiveSize.SlotCount();
    /// <summary>卡牌当前占据的棋盘物理槽位数（受 Tiny 与战中零重叠溢出保底钳制）。</summary>
    public int SlotWidth => EffectiveCombatWidthCap.HasValue
        ? Math.Clamp(EffectiveCombatWidthCap.Value, 1, BaseSlotWidth)
        : BaseSlotWidth;
    internal StandardPricesSettings? AttachedStandardPrices { get; set; }
    private static readonly StandardPricesSettings DefaultStandardPrices = new();

    /// <summary>基础属性（来自当前 Tier 合并 + 全局修饰型/无冲突附魔属性）。</summary>
    public Dictionary<string, double> BaseAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 附魔独立动作参数隔离域（P1-51）：当基础 Tiers 已含同名非零动作参数（*Amount/*Targets）且附魔自带专属 Abilities/Auras 时，
    /// 附魔同名动作参数存于此隔离域而不累加污染 BaseAttributes（消除 Icebreaker/Tantius Carrier/Magnifying Glass 等全部 15 张可达卡污染）。
    /// </summary>
    public Dictionary<string, double> EnchantmentBaseAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> EnchantmentAuraAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> EnchantmentAuraMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> EnchantmentAuraAdditiveMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enchantmentAbilityIds = new(StringComparer.Ordinal);
    private readonly HashSet<AbilityDefinition> _enchantmentAbilities = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<AuraDefinition> _enchantmentAuras = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AbilityDefinition, string> _abilityEnchantmentOwners = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AuraDefinition, string> _auraEnchantmentOwners = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Dictionary<string, double>> _perEnchantmentBaseAttributes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, double>> _perEnchantmentAuraAdd = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, double>> _perEnchantmentAuraMult = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, double>> _perEnchantmentAuraAdditiveMult = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EnchantmentActionParamAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DamageAmount", "ShieldApplyAmount", "BurnApplyAmount", "PoisonApplyAmount",
        "HealAmount", "RegenApplyAmount", "RageApplyAmount", "TempoApplyAmount", "JoyApplyAmount",
        "HasteAmount", "HasteTargets", "SlowAmount", "SlowTargets",
        "FreezeAmount", "FreezeTargets", "ChargeAmount", "ChargeTargets",
        "ReloadAmount", "ReloadTargets", "FlyingTargets", "ForceUseTargets",
        "UpgradeTargets", "DestroyTargets", "DisableTargets", "EnchantTargets", "TransformTargets"
    };

    /// <summary>
    /// 输出/效果量级属性集合（P1-05 / P1-06）：
    /// 仅当目标卡牌本身已拥有该输出能力（非光环层存在该属性键）时，才允许被无条件（Conditions == null）、非自身定向（非 TTargetCardSelf）且非 Set 的光环或行动修改；
    /// 通用状态/效用属性（如 Heated/Chilled/Flying/Tiny/SellPrice/BuyPrice/PercentCooldownReduction/FlatCooldownReduction/CritChance/Ammo/AmmoMax/Multicast/Lifesteal/DestroyImmunity 等）明确排除在外，始终放行。
    /// </summary>
    public static readonly IReadOnlySet<string> OutputMagnitudeAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DamageAmount",
        "ShieldApplyAmount",
        "BurnApplyAmount",
        "PoisonApplyAmount",
        "HealAmount",
        "RegenApplyAmount",
        "RageApplyAmount",
        "JoyApplyAmount",
        "HasteAmount",
        "SlowAmount",
        "FreezeAmount",
        "ChargeAmount",
        "BurnRemoveAmount",
        "PoisonRemoveAmount",
        "TempoApplyAmount",
        "TempoRemoveAmount",
        "ReloadAmount"
    };

    /// <summary>判断指定属性名是否属于要求目标卡已具备对应基础属性的输出量级属性（P1-05 / P1-06）。</summary>
    public static bool IsOutputMagnitudeAttribute(string? attr)
        => !string.IsNullOrEmpty(attr) && OutputMagnitudeAttributes.Contains(attr);

    /// <summary>
    /// 判断一次卡牌属性修改（光环或行动）是否必须受「目标卡原本已拥有该非光环属性」存在性守卫约束（P1-05 / P1-06 / 问题 #6）。
    /// 仅豁免：
    /// 1) 非输出量级属性（如 Heated/Chilled/SellPrice/PercentCooldownReduction/CritChance/Ammo/Multicast/Lifesteal 等通用状态或效用属性）；
    /// 2) 显式赋值操作（Set）；
    /// 3) 显式自身定向加减修饰（TTargetCardSelf 且非 Multiply/AdditiveMultiply，包含全部附魔自光环与自身公式光环）；
    ///    注意：Multiply / AdditiveMultiply 对不存在的输出属性恒为 0，即使目标为 TTargetCardSelf（如 Waystones/Blank Slate/Soulstone 等未解锁任务卡附魔倍增光环）
    ///    也必须受存在性守卫约束，杜绝写入幽灵 AuraMult/PermanentMult/CombatMult 键污染暴击投影与零键清理。
    /// 不再因为目标节点带有任意筛选条件（如 Crook 仅筛 Medium、Boar Market 筛 Weapon|Shield|Heal、Favorite Toy 仅筛 Toy、Well-Oiled Machine 仅筛 Core、Diana-Saur 仅筛 Dinosaur|Relic）就豁免，
    /// 彻底根除向非武器/非对应能力卡牌凭空写入假伤害/假护盾/假治疗面板标的问题。
    /// </summary>
    public static bool RequiresExistingOutputAttribute(RuleNode? target, string? attr, string? operation)
    {
        if (!IsOutputMagnitudeAttribute(attr))
            return false;
        if (string.Equals(operation, "Set", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(operation, "Multiply", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "AdditiveMultiply", StringComparison.OrdinalIgnoreCase))
            return true;
        if (target == null || string.Equals(target.Type, "TTargetCardSelf", StringComparison.Ordinal))
            return false;
        return true;
    }

    /// <summary>局内永久属性修正（商店/事件/卖牌/永久成长）。</summary>
    public Dictionary<string, double> PermanentAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> PermanentMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> PermanentAdditiveMult { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// S-05 安全防线：清洗永久属性修饰层中的 NaN / ±Infinity 或越界脏值，防止污染整局存档与战中归零灵异 Bug。
    /// </summary>
    public int SanitizePermanentModifiers()
    {
        int sanitized = 0;
        if (PermanentAdd.Count > 0)
        {
            foreach (var key in PermanentAdd.Keys.ToArray())
            {
                double raw = PermanentAdd[key];
                double clamped = SafeMath.ClampAttributeDouble(raw, 0.0);
                if (!double.IsFinite(raw) || Math.Abs(clamped - raw) > 1e-9)
                {
                    PermanentAdd[key] = clamped;
                    sanitized++;
                }
            }
        }
        if (PermanentMult.Count > 0)
        {
            foreach (var key in PermanentMult.Keys.ToArray())
            {
                double raw = PermanentMult[key];
                double clamped = SafeMath.ClampMultiplierDouble(raw, 1.0);
                if (!double.IsFinite(raw) || Math.Abs(clamped - raw) > 1e-9)
                {
                    PermanentMult[key] = clamped;
                    sanitized++;
                }
            }
        }
        if (PermanentAdditiveMult.Count > 0)
        {
            foreach (var key in PermanentAdditiveMult.Keys.ToArray())
            {
                double raw = PermanentAdditiveMult[key];
                double clamped = SafeMath.ClampAttributeDouble(raw, 0.0);
                if (!double.IsFinite(raw) || Math.Abs(clamped - raw) > 1e-9)
                {
                    PermanentAdditiveMult[key] = clamped;
                    sanitized++;
                }
            }
        }
        return sanitized;
    }

    /// <summary>本小时临时属性修正（UntilEndOfHour）。</summary>
    public Dictionary<string, double> HourAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> HourMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> HourAdditiveMult { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当日临时属性修正（UntilEndOfDay）。</summary>
    public Dictionary<string, double> DayAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> DayMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> DayAdditiveMult { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>单场战斗临时属性修正（UntilEndOfCombat / TCombatDuration 聚合投影）。</summary>
    public Dictionary<string, double> CombatAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> CombatMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> CombatAdditiveMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>单场战斗零乘数（Multiply 0.0）引用计数，避免覆写破坏 CombatMult 非零连乘值，到期减 1 无损恢复（修复 P0-08 Trail Markers）。</summary>
    public Dictionary<string, int> CombatZeroMultCount { get; } = new(StringComparer.OrdinalIgnoreCase);

    // D1-P1-07 (#126/#128 备忘)：非限时战中基线与限时 TCombatDuration 活性修饰列表严格分槽，单向重算聚合（0 逆除法，ResetForCombat 同步清空）
    internal readonly record struct TimedAttributeModifier(int TokenId, string Attr, string EffectiveOp, double Value);
    private readonly Dictionary<string, double> _combatBaseAdd = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _combatBaseMult = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _combatBaseAdditiveMult = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _combatBaseZeroMultCount = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TimedAttributeModifier> _activeTimedCombatModifiers = new();
    private int _nextTimedModifierToken = 1;

    /// <summary>光环动态加成（由 AuraEngine 刷新重写）。</summary>
    public Dictionary<string, double> AuraAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> AuraMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> AuraAdditiveMult { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>局外海克斯全局冷却缩减乘数（由 AuraEngine OutOfCombat 投影，严禁落盘/带入战内，避免与 CombatModifiers 双算）。</summary>
    internal double AuraPostScaleCooldownMultiplier { get; set; } = 1.0;
    /// <summary>局外海克斯最低冷却下限覆盖毫秒（由 AuraEngine OutOfCombat 投影，如 850/650/550ms，清光环与开战时归 null）。</summary>
    internal int? AuraMinCooldownFloorMs { get; set; }

    /// <summary>D1-P1-02：五层对称正/负标签集（按 Base -> Permanent -> Day -> Hour -> Combat -> Aura 逐层叠算）。</summary>
    public HashSet<string> ExtraTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DayTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> HourTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CombatTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AuraTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PermanentRemovedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DayRemovedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> HourRemovedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CombatRemovedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AuraRemovedTags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Quest 进度（Quest_1..Quest_7）与已解锁能力集合。</summary>
    public Dictionary<string, double> QuestProgress { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CompletedQuests { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>D1-P2-01：战中限时（UntilEndOfCombat / TCombatDuration）任务进度与完成分槽，战后由 ResetForCombat 清零且不污染永久状态。</summary>
    public Dictionary<string, double> CombatQuestProgress { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CombatCompletedQuests { get; } = new(StringComparer.OrdinalIgnoreCase);

    public double GetQuestProgress(string questAttr)
        => QuestProgress.GetValueOrDefault(questAttr, 0) + CombatQuestProgress.GetValueOrDefault(questAttr, 0);

    public bool IsQuestCompleted(string questAttr)
        => CompletedQuests.Contains(questAttr) || CombatCompletedQuests.Contains(questAttr);

    public bool HasQuestProgress(string questAttr)
        => QuestProgress.ContainsKey(questAttr) || CombatQuestProgress.ContainsKey(questAttr);

    /// <summary>当前生效的 Ability / Aura 集合（含基础品质、附魔与已解锁 Quest 奖励）。</summary>
    public List<AbilityDefinition> ActiveAbilities { get; } = new();
    public List<AuraDefinition> ActiveAuras { get; } = new();
    private readonly HashSet<string> _questRewardTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _questRewardHiddenTags = new(StringComparer.OrdinalIgnoreCase);

    // 战斗实时状态
    public int CooldownProgressMs { get; set; }
    public int HasteMs { get; set; }
    public int SlowMs { get; set; }
    public int FreezeMs { get; set; }
    public int CurrentAmmo { get; set; }
    public bool IsFlying { get; set; }
    public bool IsDisabled { get; set; }
    public bool IsDestroyed { get; set; }
    /// <summary>标记卡牌是否已因变形替换离场（与真实禁用/摧毁区分，避免协议层误发 ECardState.Disabled 触发客户端摧毁特效）。</summary>
    public bool IsTransformed { get; set; }
    public bool Heated { get; set; }
    public bool Chilled { get; set; }
    /// <summary>D1-P2-01：卡牌是否正在执行施放链路（供 TCardConditionalCardState "Casting" 判定）。</summary>
    public bool IsCasting { get; set; }
    /// <summary>D1-P2-01：卡牌是否由变形产生（供 TCardConditionalCardState "Transformed" 判定）。</summary>
    public bool WasTransformed { get; set; }
    public int TimesFiredThisFight { get; set; }
    public bool HasFiredOnce => TimesFiredThisFight > 0;

    /// <summary>V14 开放沙盒机制单场战斗隔离黑板（战后自动清空，零原版副作用）。</summary>
    public HashSet<string> CombatCustomFlags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> CombatCustomCounters { get; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly CardTier[] AllCardTiers = Enum.GetValues<CardTier>();

    /// <summary>单调递增的属性与光环变更版本号，供战斗快照复用无变动属性以消除热路径重复查表。</summary>
    public int AttributeVersion { get; private set; }

    /// <summary>单调递增的非光环层变更版本号（仅在基础/永久/日/时/战中非光环改写时递增，绝不被 ClearAuraModifiers/ApplyAuraAttribute 推进），供 AuraEngine 静态光环缓存零成本核验。</summary>
    internal int NonAuraVersion { get; private set; }

    public void MarkAttributeDirty() => AttributeVersion++;

    internal void MarkNonAuraDirty() => NonAuraVersion++;

    public CardInstance(CardTemplate template, CardTier? tierOverride = null, string? enchantment = null, string? instanceId = null)
        : this(template, tierOverride, enchantment, instanceId, skipInitialRebuild: false)
    {
    }

    private CardInstance(CardTemplate template, CardTier? tierOverride, string? enchantment, string? instanceId, bool skipInitialRebuild)
    {
        Template = template;
        Tier = SpawnQueryEngine.ClampToSupportedTier(template, tierOverride ?? template.DefaultTier);
        PermanentTier = Tier;
        if (string.Equals(enchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
            && string.Equals(template.Type, "Item", StringComparison.OrdinalIgnoreCase))
        {
            PermanentAdd["Tiny"] = 1;
            Enchantment = null;
            PermanentEnchantment = null;
        }
        else
        {
            Enchantment = enchantment;
            PermanentEnchantment = Enchantment;
        }
        InstanceId = instanceId ?? Guid.NewGuid().ToString("N");
        if (!skipInitialRebuild)
        {
            RebuildTierAndEnchantmentData();
            ResetForCombat(null);
        }
    }

    private static readonly string[] TrackedDynamicEffectTags =
        ["Burn", "Poison", "Shield", "Heal", "Regen", "Freeze", "Slow", "Haste"];

    private int _cachedDynamicEffectMask = -1;
    private string? _cachedDynamicEnch;
    private string[]? _cachedDynamicExtras;
    private int _cachedDynamicAbCount = -1;
    private AbilityDefinition? _cachedDynamicLastAb;

    private sbyte _cachedCanCrit = -1;
    private string? _cachedCanCritEnch;
    private string[]? _cachedCanCritExtras;
    private int _cachedCanCritAbCount = -1;
    private AbilityDefinition? _cachedCanCritLastAb;
    private int _cachedCanCritQuestHiddenCount = -1;
    private int _cachedCanCritNonAuraVer = -1;

    private bool MatchesCachedEnchantments(string? cachedMain, string[]? cachedExtras)
    {
        if (!string.Equals(cachedMain, Enchantment, StringComparison.Ordinal))
            return false;
        int extraCount = ExtraEnchantments.Count;
        int cachedCount = cachedExtras?.Length ?? 0;
        if (extraCount != cachedCount)
            return false;
        for (int i = 0; i < extraCount; i++)
        {
            if (!string.Equals(cachedExtras![i], ExtraEnchantments[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private string[]? SnapshotExtraEnchantments()
    {
        int extraCount = ExtraEnchantments.Count;
        if (extraCount == 0) return null;
        var arr = new string[extraCount];
        for (int i = 0; i < extraCount; i++)
            arr[i] = ExtraEnchantments[i];
        return arr;
    }

    /// <summary>缓存 EvaluateCanCrit 判定结果（O(1) 无分配快路径），任何能力/附魔/任务隐藏标签或合成卡基础属性变更自动失效。</summary>
    internal bool GetCachedCanCrit(Func<CardInstance, bool> compute)
    {
        int abCount = ActiveAbilities.Count;
        var lastAb = abCount > 0 ? ActiveAbilities[abCount - 1] : null;
        int qhCount = _questRewardHiddenTags.Count;
        int nonAuraCheck = abCount == 0 ? NonAuraVersion : 0;
        if (_cachedCanCrit >= 0
            && _cachedCanCritAbCount == abCount
            && ReferenceEquals(_cachedCanCritLastAb, lastAb)
            && _cachedCanCritQuestHiddenCount == qhCount
            && _cachedCanCritNonAuraVer == nonAuraCheck
            && MatchesCachedEnchantments(_cachedCanCritEnch, _cachedCanCritExtras))
        {
            return _cachedCanCrit == 1;
        }

        bool val = compute(this);
        _cachedCanCrit = val ? (sbyte)1 : (sbyte)0;
        _cachedCanCritAbCount = abCount;
        _cachedCanCritLastAb = lastAb;
        _cachedCanCritQuestHiddenCount = qhCount;
        _cachedCanCritNonAuraVer = nonAuraCheck;
        _cachedCanCritEnch = Enchantment;
        _cachedCanCritExtras = SnapshotExtraEnchantments();
        return val;
    }

    private static int GetDynamicEffectTagBit(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return 0;
        if (tag.Equals("Burn", StringComparison.OrdinalIgnoreCase)) return 1 << 0;
        if (tag.Equals("Poison", StringComparison.OrdinalIgnoreCase)) return 1 << 1;
        if (tag.Equals("Shield", StringComparison.OrdinalIgnoreCase)) return 1 << 2;
        if (tag.Equals("Heal", StringComparison.OrdinalIgnoreCase)) return 1 << 3;
        if (tag.Equals("Regen", StringComparison.OrdinalIgnoreCase)) return 1 << 4;
        if (tag.Equals("Freeze", StringComparison.OrdinalIgnoreCase)) return 1 << 5;
        if (tag.Equals("Slow", StringComparison.OrdinalIgnoreCase)) return 1 << 6;
        if (tag.Equals("Haste", StringComparison.OrdinalIgnoreCase)) return 1 << 7;
        return 0;
    }

    private static int MapActionToEffectBit(string? actionType) => actionType switch
    {
        "TActionPlayerBurnApply" => 1 << 0,
        "TActionPlayerPoisonApply" => 1 << 1,
        "TActionPlayerShieldApply" => 1 << 2,
        "TActionPlayerHeal" or "TActionPlayerReviveHeal" => 1 << 3,
        "TActionPlayerRegenApply" => 1 << 4,
        "TActionCardFreeze" => 1 << 5,
        "TActionCardSlow" => 1 << 6,
        "TActionCardHaste" => 1 << 7,
        _ => 0
    };

    private static int MapEnchantmentToEffectBit(string? enchantment) => enchantment switch
    {
        "Fiery" => 1 << 0,
        "Toxic" => 1 << 1,
        "Shielded" => 1 << 2,
        "Restorative" => 1 << 3,
        "Mossy" => 1 << 4,
        "Icy" => 1 << 5,
        "Heavy" => 1 << 6,
        "Turbo" => 1 << 7,
        _ => 0
    };

    private static int CollectEffectMaskFromNode(RuleNode? node, int depth = 0)
    {
        if (node == null || depth > 16) return 0;
        int mask = MapActionToEffectBit(node.Type);
        if (node.Actions != null)
        {
            for (int i = 0; i < node.Actions.Count; i++)
                mask |= CollectEffectMaskFromNode(node.Actions[i], depth + 1);
        }
        return mask;
    }

    private int GetDynamicEffectMask()
    {
        int abCount = ActiveAbilities.Count;
        var lastAb = abCount > 0 ? ActiveAbilities[abCount - 1] : null;
        if (_cachedDynamicEffectMask >= 0
            && _cachedDynamicAbCount == abCount
            && ReferenceEquals(_cachedDynamicLastAb, lastAb)
            && MatchesCachedEnchantments(_cachedDynamicEnch, _cachedDynamicExtras))
        {
            return _cachedDynamicEffectMask;
        }

        int mask = 0;
        for (int i = 0; i < abCount; i++)
            mask |= CollectEffectMaskFromNode(ActiveAbilities[i].Action);

        var allEnchs = GetAllEnchantments();
        for (int ei = 0; ei < allEnchs.Count; ei++)
        {
            var en = allEnchs[ei];
            if (Template.Enchantments != null && Template.Enchantments.TryGetValue(en, out var ench))
            {
                for (int i = 0; i < ench.HiddenTags.Count; i++)
                    mask |= GetDynamicEffectTagBit(ench.HiddenTags[i]);
                foreach (var ab in ench.Abilities.Values)
                    mask |= CollectEffectMaskFromNode(ab.Action);
                foreach (var au in ench.Auras.Values)
                    mask |= CollectEffectMaskFromNode(au.Action);
            }
            else
            {
                // 仅当模板未定义该附魔键时，回退采用附魔名称到效果位的默认映射
                mask |= MapEnchantmentToEffectBit(en);
            }
        }

        _cachedDynamicEffectMask = mask;
        _cachedDynamicAbCount = abCount;
        _cachedDynamicLastAb = lastAb;
        _cachedDynamicEnch = Enchantment;
        _cachedDynamicExtras = SnapshotExtraEnchantments();
        return mask;
    }

    private static bool ListContainsIgnoreCase(List<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Equals(value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>D1-P1-02 + CardTagContract：按生命周期层受控追加标签（拦截 Tiny 等属性状态伪标签转入属性层，严禁污染 *Tags）。</summary>
    public void AddTag(string tag, DurationTarget duration)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        string clean = tag.Trim();
        if (CardTagContract.IsAttributeBackedStatePseudoTag(clean))
        {
            ModifyAttribute("Tiny", "Set", 1, duration);
            return;
        }
        var (addSet, remSet) = duration switch
        {
            DurationTarget.Permanent => (ExtraTags, PermanentRemovedTags),
            DurationTarget.Day => (DayTags, DayRemovedTags),
            DurationTarget.Hour => (HourTags, HourRemovedTags),
            _ => (CombatTags, CombatRemovedTags)
        };
        remSet.Remove(clean);
        addSet.Add(clean);
        AttributeVersion++;
        NonAuraVersion++;
    }

    /// <summary>D1-P1-02 + CardTagContract：按生命周期层受控剥离标签（拦截 Tiny 转入同层属性清零）。</summary>
    public void RemoveTag(string tag, DurationTarget duration)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        string clean = tag.Trim();
        if (CardTagContract.IsAttributeBackedStatePseudoTag(clean))
        {
            ResetAttributeToZero("Tiny", duration);
            if (duration == DurationTarget.Permanent) ExtraTags.Remove("Tiny");
            return;
        }
        var (addSet, remSet) = duration switch
        {
            DurationTarget.Permanent => (ExtraTags, PermanentRemovedTags),
            DurationTarget.Day => (DayTags, DayRemovedTags),
            DurationTarget.Hour => (HourTags, HourRemovedTags),
            _ => (CombatTags, CombatRemovedTags)
        };
        addSet.Remove(clean);
        remSet.Add(clean);
        AttributeVersion++;
        NonAuraVersion++;
    }

    /// <summary>D1-P1-02 + CardTagContract：光环层追加标签（拦截 Tiny 转入光环属性层，严禁污染 AuraTags）。</summary>
    public void ApplyAuraAddTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        string clean = tag.Trim();
        if (CardTagContract.IsAttributeBackedStatePseudoTag(clean))
        {
            if (AuraAdd.GetValueOrDefault("Tiny", 0) < 1)
                ApplyAuraAttribute("Tiny", "Add", 1);
            return;
        }
        AuraRemovedTags.Remove(clean);
        AuraTags.Add(clean);
        AttributeVersion++;
    }

    /// <summary>D1-P1-02 + CardTagContract：光环层剥离标签。</summary>
    public void ApplyAuraRemoveTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        string clean = tag.Trim();
        if (CardTagContract.IsAttributeBackedStatePseudoTag(clean))
        {
            AuraAdd.Remove("Tiny");
            AuraTags.Remove("Tiny");
            AttributeVersion++;
            return;
        }
        AuraTags.Remove(clean);
        AuraRemovedTags.Add(clean);
        AttributeVersion++;
    }

    /// <summary>D1-P1-02 (#124-5)：按 Base -> Permanent -> Day -> Hour -> Combat -> Aura 逐层判定显式标签存在性（不含 Tiny 标量投影）。</summary>
    private bool HasExplicitTag(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return false;

        // Step 0: Base ((BaseTagsOverride ?? Template.Tags) ∪ AllEnchantments ∪ QuestReward)
        var baseTags = BaseTagsOverride ?? Template.Tags;
        bool present = ListContainsIgnoreCase(baseTags, tag)
            || (_questRewardTags.Count > 0 && _questRewardTags.Contains(tag));
        if (!present && Template.Enchantments != null)
        {
            if (!string.IsNullOrEmpty(Enchantment)
                && Template.Enchantments.TryGetValue(Enchantment, out var ench0)
                && ListContainsIgnoreCase(ench0.Tags, tag))
            {
                present = true;
            }
            else if (ExtraEnchantments.Count > 0)
            {
                for (int i = 0; i < ExtraEnchantments.Count; i++)
                {
                    if (Template.Enchantments.TryGetValue(ExtraEnchantments[i], out var exEnch)
                        && ListContainsIgnoreCase(exEnch.Tags, tag))
                    {
                        present = true;
                        break;
                    }
                }
            }
        }

        // Step 1: Permanent
        if (ExtraTags.Count > 0 && ExtraTags.Contains(tag)) present = true;
        if (PermanentRemovedTags.Count > 0 && PermanentRemovedTags.Contains(tag)) present = false;

        // Step 2: Day
        if (DayTags.Count > 0 && DayTags.Contains(tag)) present = true;
        if (DayRemovedTags.Count > 0 && DayRemovedTags.Contains(tag)) present = false;

        // Step 3: Hour
        if (HourTags.Count > 0 && HourTags.Contains(tag)) present = true;
        if (HourRemovedTags.Count > 0 && HourRemovedTags.Contains(tag)) present = false;

        // Step 4: Combat
        if (CombatTags.Count > 0 && CombatTags.Contains(tag)) present = true;
        if (CombatRemovedTags.Count > 0 && CombatRemovedTags.Contains(tag)) present = false;

        // Step 5: Aura
        if (AuraTags.Count > 0 && AuraTags.Contains(tag)) present = true;
        if (AuraRemovedTags.Count > 0 && AuraRemovedTags.Contains(tag)) present = false;

        return present;
    }

    public bool HasTag(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return false;
        if (HasExplicitTag(tag)) return true;
        if (tag.Equals("Tiny", StringComparison.OrdinalIgnoreCase) && GetRawScalar("Tiny") > 0)
            return true;
        return false;
    }

    public bool HasHiddenTag(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return false;
        if (ListContainsIgnoreCase(Template.HiddenTags, tag)) return true;
        if (_questRewardHiddenTags.Count > 0 && _questRewardHiddenTags.Contains(tag)) return true;
        if (Template.Enchantments != null)
        {
            if (!string.IsNullOrEmpty(Enchantment) &&
                Template.Enchantments.TryGetValue(Enchantment, out var ench0) &&
                ListContainsIgnoreCase(ench0.HiddenTags, tag))
                return true;
            for (int i = 0; i < ExtraEnchantments.Count; i++)
            {
                if (Template.Enchantments.TryGetValue(ExtraEnchantments[i], out var exEnch) &&
                    ListContainsIgnoreCase(exEnch.HiddenTags, tag))
                    return true;
            }
        }
        if (tag.Equals("Tiny", StringComparison.OrdinalIgnoreCase) && IsTiny)
            return true;
        int bit = GetDynamicEffectTagBit(tag);
        if (bit != 0 && (GetDynamicEffectMask() & bit) != 0)
            return true;
        return false;
    }

    /// <summary>D1-P1-02 (#124-5)：按 Base -> Permanent -> Day -> Hour -> Combat -> Aura 逐层叠算返回当前全部有效标签。</summary>
    public IEnumerable<string> GetAllTags()
    {
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Step 0: Base
        var baseTags = BaseTagsOverride ?? Template.Tags;
        for (int i = 0; i < baseTags.Count; i++)
            resolved.Add(baseTags[i]);
        if (_questRewardTags.Count > 0)
        {
            foreach (var t in _questRewardTags) resolved.Add(t);
        }
        if (Template.Enchantments != null)
        {
            if (!string.IsNullOrEmpty(Enchantment)
                && Template.Enchantments.TryGetValue(Enchantment, out var ench0))
            {
                for (int i = 0; i < ench0.Tags.Count; i++) resolved.Add(ench0.Tags[i]);
            }
            for (int ei = 0; ei < ExtraEnchantments.Count; ei++)
            {
                if (Template.Enchantments.TryGetValue(ExtraEnchantments[ei], out var exEnch))
                {
                    for (int i = 0; i < exEnch.Tags.Count; i++) resolved.Add(exEnch.Tags[i]);
                }
            }
        }

        // Step 1: Permanent
        if (ExtraTags.Count > 0) foreach (var t in ExtraTags) resolved.Add(t);
        if (PermanentRemovedTags.Count > 0) foreach (var t in PermanentRemovedTags) resolved.Remove(t);

        // Step 2: Day
        if (DayTags.Count > 0) foreach (var t in DayTags) resolved.Add(t);
        if (DayRemovedTags.Count > 0) foreach (var t in DayRemovedTags) resolved.Remove(t);

        // Step 3: Hour
        if (HourTags.Count > 0) foreach (var t in HourTags) resolved.Add(t);
        if (HourRemovedTags.Count > 0) foreach (var t in HourRemovedTags) resolved.Remove(t);

        // Step 4: Combat
        if (CombatTags.Count > 0) foreach (var t in CombatTags) resolved.Add(t);
        if (CombatRemovedTags.Count > 0) foreach (var t in CombatRemovedTags) resolved.Remove(t);

        // Step 5: Aura
        if (AuraTags.Count > 0) foreach (var t in AuraTags) resolved.Add(t);
        if (AuraRemovedTags.Count > 0) foreach (var t in AuraRemovedTags) resolved.Remove(t);

        if (GetRawScalar("Tiny") > 0)
            resolved.Add("Tiny");

        return resolved;
    }

    /// <summary>
    /// 统一标签边界中枢：仅返回属于官方可见类型枚举（ECardTag）的有效标签，
    /// 自动剔除 Tiny 等内部状态衍生标签，供跨卡继承/复制/剥离标签（如 Hunter's Pack / AddTagsBySource）统一调用。
    /// </summary>
    public IEnumerable<string> GetOfficialVisibleTags()
    {
        foreach (var tag in GetAllTags())
        {
            if (CardTagContract.IsOfficialVisibleCardTag(tag))
                yield return tag;
        }
    }

    /// <summary>返回包含模板、附魔与动态生效能力衍生的全部隐藏标签。</summary>
    public IEnumerable<string> GetAllHiddenTags()
    {
        for (int i = 0; i < Template.HiddenTags.Count; i++) yield return Template.HiddenTags[i];
        if (_questRewardHiddenTags.Count > 0)
        {
            foreach (var t in _questRewardHiddenTags)
                if (!ListContainsIgnoreCase(Template.HiddenTags, t)) yield return t;
        }

        HashSet<string>? emittedEnchHidden = null;
        if (Template.Enchantments != null)
        {
            var allEnchs = GetAllEnchantments();
            for (int ei = 0; ei < allEnchs.Count; ei++)
            {
                if (!Template.Enchantments.TryGetValue(allEnchs[ei], out var ench)) continue;
                for (int i = 0; i < ench.HiddenTags.Count; i++)
                {
                    var t = ench.HiddenTags[i];
                    if (ListContainsIgnoreCase(Template.HiddenTags, t) || _questRewardHiddenTags.Contains(t)) continue;
                    emittedEnchHidden ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (emittedEnchHidden.Add(t)) yield return t;
                }
            }
        }
        if (IsTiny
            && !ListContainsIgnoreCase(Template.HiddenTags, "Tiny")
            && !_questRewardHiddenTags.Contains("Tiny")
            && (emittedEnchHidden == null || !emittedEnchHidden.Contains("Tiny")))
            yield return "Tiny";

        int mask = GetDynamicEffectMask();
        if (mask != 0)
        {
            for (int i = 0; i < TrackedDynamicEffectTags.Length; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                var dt = TrackedDynamicEffectTags[i];
                if (!ListContainsIgnoreCase(Template.HiddenTags, dt)
                    && !_questRewardHiddenTags.Contains(dt)
                    && (emittedEnchHidden == null || !emittedEnchHidden.Contains(dt)))
                    yield return dt;
            }
        }
    }

    /// <summary>返回卡牌所属的全部英雄标签（P1-12，供战斗帧差分回写 CombatSimCardUpdate.Heroes）。</summary>
    public IEnumerable<string> GetAllHeroes()
    {
        if (Template.Heroes == null) yield break;
        for (int i = 0; i < Template.Heroes.Count; i++)
            yield return Template.Heroes[i];
    }

    /// <summary>
    /// 零迭代器分配地将当前卡牌所有非空属性层中的属性键汇总写入 <paramref name="target"/>，
    /// 供局外光环快照差分与 RunState 同步热路径直接复用缓冲。
    /// </summary>
    public void CollectPresentAttributeKeys(HashSet<string> target)
    {
        if (target == null) return;

        static void AddKeys(Dictionary<string, double> dict, HashSet<string> sink)
        {
            if (dict.Count == 0) return;
            foreach (var k in dict.Keys)
                sink.Add(k);
        }

        AddKeys(BaseAttributes, target);
        AddKeys(PermanentAdd, target);
        AddKeys(PermanentMult, target);
        AddKeys(PermanentAdditiveMult, target);
        AddKeys(HourAdd, target);
        AddKeys(HourMult, target);
        AddKeys(HourAdditiveMult, target);
        AddKeys(DayAdd, target);
        AddKeys(DayMult, target);
        AddKeys(DayAdditiveMult, target);
        AddKeys(CombatAdd, target);
        AddKeys(CombatMult, target);
        AddKeys(CombatAdditiveMult, target);
        if (CombatZeroMultCount.Count > 0)
        {
            foreach (var k in CombatZeroMultCount.Keys)
                target.Add(k);
        }
        AddKeys(AuraAdd, target);
        AddKeys(AuraMult, target);
        AddKeys(AuraAdditiveMult, target);
        AddKeys(EnchantmentBaseAttributes, target);
        AddKeys(EnchantmentAuraAdd, target);
        AddKeys(EnchantmentAuraMult, target);
        AddKeys(EnchantmentAuraAdditiveMult, target);
    }

    /// <summary>
    /// 单一权威属性键枚举（Wave 4A #6）：完整覆盖基础层、永久/小时/日/战斗/光环各加乘层以及附魔独立隔离层
    /// （BaseAttributes、Permanent*/Hour*/Day*/Combat*/Aura*、EnchantmentBaseAttributes、EnchantmentAura*），
    /// 供商店货架预览、局外状态同步、RunState/RunSnapshotSerializer 与战斗转换器统一复用，彻底消除属性层漏扫导致的显示分裂。
    /// </summary>
    public IEnumerable<string> EnumeratePresentAttributeKeys()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPresentAttributeKeys(seen);
        return seen;
    }

    /// <summary>
    /// 收集当前在该卡牌任一属性层中存在的全部属性键集合（P1-11，复用权威枚举 <see cref="CollectPresentAttributeKeys"/>）。
    /// </summary>
    public HashSet<string> GetActiveAttributeKeys()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPresentAttributeKeys(seen);
        return seen;
    }

    /// <summary>判断指定属性键当前是否仍存在于该卡牌任一属性层中（P1-11）。</summary>
    public bool HasAnyAttributeKey(string attr)
        => BaseAttributes.ContainsKey(attr)
        || PermanentAdd.ContainsKey(attr)
        || PermanentMult.ContainsKey(attr)
        || PermanentAdditiveMult.ContainsKey(attr)
        || HourAdd.ContainsKey(attr)
        || HourMult.ContainsKey(attr)
        || HourAdditiveMult.ContainsKey(attr)
        || DayAdd.ContainsKey(attr)
        || DayMult.ContainsKey(attr)
        || DayAdditiveMult.ContainsKey(attr)
        || CombatAdd.ContainsKey(attr)
        || CombatMult.ContainsKey(attr)
        || CombatAdditiveMult.ContainsKey(attr)
        || CombatZeroMultCount.ContainsKey(attr)
        || AuraAdd.ContainsKey(attr)
        || AuraMult.ContainsKey(attr)
        || AuraAdditiveMult.ContainsKey(attr)
        || EnchantmentBaseAttributes.ContainsKey(attr)
        || EnchantmentAuraAdd.ContainsKey(attr)
        || EnchantmentAuraMult.ContainsKey(attr)
        || EnchantmentAuraAdditiveMult.ContainsKey(attr);

    /// <summary>
    /// 判断卡牌当前原生基模/当前附魔/已完成任务层是否已声明该属性键（不含 Permanent/Day/Hour/Combat/Aura 外部叠层）。
    /// 用于变形、融合、换/卸附魔与存档恢复时精准识别并清理孤立输出量级属性。
    /// </summary>
    public bool HasNativeOutputAttribute(string attr)
        => !string.IsNullOrEmpty(attr)
        && (BaseAttributes.ContainsKey(attr) || EnchantmentBaseAttributes.ContainsKey(attr));

    /// <summary>
    /// 判断指定属性键是否存在于该卡牌任一非光环属性层（BaseAttributes、EnchantmentBaseAttributes 及 Permanent/Hour/Day/Combat 各层）。
    /// 刻意排除 AuraAdd/AuraMult/AuraAdditiveMult 及 EnchantmentAura*，避免无条件光环或行动为不具备该能力的卡牌凭空新建输出量级属性（P1-05 / P1-06）。
    /// </summary>
    public bool HasNonAuraAttribute(string attr)
        => !string.IsNullOrEmpty(attr)
        && (BaseAttributes.ContainsKey(attr)
            || EnchantmentBaseAttributes.ContainsKey(attr)
            || PermanentAdd.ContainsKey(attr)
            || PermanentMult.ContainsKey(attr)
            || PermanentAdditiveMult.ContainsKey(attr)
            || HourAdd.ContainsKey(attr)
            || HourMult.ContainsKey(attr)
            || HourAdditiveMult.ContainsKey(attr)
            || DayAdd.ContainsKey(attr)
            || DayMult.ContainsKey(attr)
            || DayAdditiveMult.ContainsKey(attr)
            || CombatAdd.ContainsKey(attr)
            || CombatMult.ContainsKey(attr)
            || CombatAdditiveMult.ContainsKey(attr)
            || CombatZeroMultCount.ContainsKey(attr));

    public void SetTier(CardTier newTier) => SetTier(newTier, isTemporary: false);

    public void SetTier(CardTier newTier, bool isTemporary)
    {
        newTier = SpawnQueryEngine.ClampToSupportedTier(Template, newTier);
        if (!isTemporary) PermanentTier = newTier;
        if (newTier == Tier)
        {
            if (!isTemporary && CombatSourceCard == null)
                RefillAmmoToMax();
            return;
        }
        Tier = newTier;
        RebuildTierAndEnchantmentData();
        if (!isTemporary && CombatSourceCard == null)
            RefillAmmoToMax();
    }

    /// <summary>
    /// 返回卡牌下一可升品质（P1-19：放行 Diamond → Legendary 以支持全库唯一 5 阶特例卡 Maker's Mark；
    /// 普通 4 阶卡因 Template.Tiers 不含 Legendary 键，在 CanUpgrade() 中自然拦截）。
    /// </summary>
    public static CardTier GetNextUpgradeTier(CardTier tier) => tier switch
    {
        CardTier.Bronze => CardTier.Silver,
        CardTier.Silver => CardTier.Gold,
        CardTier.Gold => CardTier.Diamond,
        CardTier.Diamond => CardTier.Legendary,
        _ => tier
    };

    public bool CanUpgrade()
    {
        var next = GetNextUpgradeTier(Tier);
        return next != Tier && Template.Tiers != null && Template.Tiers.ContainsKey(next.ToString());
    }

    public bool TryUpgrade() => TryUpgrade(isTemporary: false);

    public bool TryUpgrade(bool isTemporary)
    {
        if (!CanUpgrade()) return false;
        Tier = GetNextUpgradeTier(Tier);
        if (!isTemporary) PermanentTier = Tier;
        RebuildTierAndEnchantmentData();
        if (!isTemporary && CombatSourceCard == null)
            RefillAmmoToMax();
        return true;
    }

    /// <summary>旧 1 参便捷入口（已弃用，生产代码一律改走 <see cref="TryApplyEnchantmentUnified"/> 并显式传入 maxSlots）。</summary>
    [Obsolete("Use TryApplyEnchantmentUnified with explicit maxSlots")]
    public void ApplyEnchantment(string? enchantment)
        => TryApplyEnchantmentUnified(enchantment, DurationTarget.Permanent, maxSlots: 1, preventOverride: false);

    /// <summary>
    /// 旧 3 参入口（已弃用，生产代码一律改走 <see cref="TryApplyEnchantmentUnified"/> 并显式传入 maxSlots）。
    /// </summary>
    [Obsolete("Use TryApplyEnchantmentUnified with explicit maxSlots")]
    public void ApplyEnchantment(string? enchantment, DurationTarget duration, bool preventOverride = false)
        => TryApplyEnchantmentUnified(enchantment, duration, maxSlots: 1, preventOverride: preventOverride);

    /// <summary>
    /// 多附魔兼容入口（委托唯一权威原语 <see cref="TryApplyEnchantmentUnified"/>）。
    /// </summary>
    public void ApplyEnchantmentWithSlotLimit(string? enchantment, DurationTarget duration, bool preventOverride, int maxSlots, bool replaceCombatSlot = false)
        => TryApplyEnchantmentUnified(enchantment, duration, maxSlots, preventOverride, replaceCombatSlot);

    private string BuildActiveExtraEnchantmentsKey()
        => ExtraEnchantments.Count == 0 ? string.Empty : string.Join("|", ExtraEnchantments);

    /// <summary>校验并归一化附魔名称（大小写无关；原版物品严审 Template.Enchantments；自定义 Mod 卡与合成测试模板放行）。</summary>
    private bool TryNormalizeEnchantmentName(string raw, out string normalized, out string? rejectedReason)
    {
        string trimmed = raw.Trim();
        normalized = trimmed;
        rejectedReason = null;

        if (Template.Type is "Skill" or "SocketEffect" or "PlayerEffect")
        {
            rejectedReason = "unsupported_card_type";
            return false;
        }

        if (Template.Enchantments is { Count: > 0 } supported)
        {
            if (supported.ContainsKey(trimmed))
                return true;
            foreach (var k in supported.Keys)
            {
                if (string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    normalized = k;
                    return true;
                }
            }
            if (!Data.GameDataRepository.IsSyntheticTestTemplate(Template)
                && !Template.IsCustomModCard
                && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                rejectedReason = "unsupported_enchantment";
                return false;
            }
        }
        else if (!Data.GameDataRepository.IsSyntheticTestTemplate(Template)
            && !Template.IsCustomModCard
            && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
        {
            rejectedReason = "unsupported_enchantment";
            return false;
        }

        // 自定义 Mod 卡或合成测试卡：若命中标准附魔名则归一为标准 PascalCase
        for (int i = 0; i < EnchantmentNames.All.Length; i++)
        {
            if (string.Equals(EnchantmentNames.All[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                normalized = EnchantmentNames.All[i];
                break;
            }
        }
        return true;
    }

    /// <summary>
    /// Layer 1A Core 唯一权威附魔写入原语：
    /// - Tiny 走正交属性层（严禁占用附魔槽、严禁清空原有附魔、严格遵守 CardTagContract 拦截原版 Small 物品写 Tiny）；
    /// - 合法性大小写无关归一化（自动放行 IsCustomModCard 与合成测试模板，严拒原版不支持的非法附魔）；
    /// - maxSlots &lt;= 1 时保持原版单附魔覆盖/防覆盖语义；maxSlots &gt; 1 时新附魔置顶，旧附魔迁入对应 *ExtraEnchantments 去重并按槽位淘汰最旧；
    /// - 自动联动刷新 Tags/HiddenTags/Attributes/Size 与副槽缓存，精确返回结构化变更结果。
    /// </summary>
    public EnchantmentMutationResult TryApplyEnchantmentUnified(
        string? enchantment,
        DurationTarget duration,
        int maxSlots,
        bool preventOverride = false,
        bool replaceCombatSlot = false)
    {
        string? prevPrimary = Enchantment;
        string prevExtraKey = BuildActiveExtraEnchantmentsKey();
        if (string.IsNullOrWhiteSpace(enchantment))
        {
            return new EnchantmentMutationResult(
                Applied: false,
                EffectivePrimaryEnchantment: prevPrimary,
                PreviousPrimaryEnchantment: prevPrimary,
                TinyApplied: false,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: "empty_enchantment");
        }

        string trimmed = enchantment.Trim();
        int effectiveMaxSlots = Math.Clamp(maxSlots, 1, UnlimitedEnchantmentSlots);

        // 官方 Tiny 为正交缩格状态属性：严禁占普通附魔槽、严禁清空既有附魔、严禁对 Small 物品写 Tiny
        if (string.Equals(trimmed, "Tiny", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                return new EnchantmentMutationResult(
                    Applied: false,
                    EffectivePrimaryEnchantment: prevPrimary,
                    PreviousPrimaryEnchantment: prevPrimary,
                    TinyApplied: false,
                    PrimaryChanged: false,
                    ExtraEnchantmentsChanged: false,
                    RejectedReason: "tiny_non_item");
            }
            var baseSize = SizeOverride ?? Template.CardSize;
            if (baseSize == CardSize.Small)
            {
                return new EnchantmentMutationResult(
                    Applied: false,
                    EffectivePrimaryEnchantment: prevPrimary,
                    PreviousPrimaryEnchantment: prevPrimary,
                    TinyApplied: false,
                    PrimaryChanged: false,
                    ExtraEnchantmentsChanged: false,
                    RejectedReason: "tiny_rejected_small_item");
            }

            if (GetRawScalar("Tiny") < 1)
            {
                ModifyAttribute("Tiny", "Add", 1, duration);
            }
            else if (duration == DurationTarget.Permanent && PermanentAdd.GetValueOrDefault("Tiny", 0) < 1)
            {
                // 将非永久层 Tiny 无损升级落盘为永久 Tiny，同时清理临时层防止叠成 Tiny=2
                CombatAdd.Remove("Tiny");
                HourAdd.Remove("Tiny");
                DayAdd.Remove("Tiny");
                ModifyAttribute("Tiny", "Set", 1, DurationTarget.Permanent);
            }

            return new EnchantmentMutationResult(
                Applied: true,
                EffectivePrimaryEnchantment: Enchantment,
                PreviousPrimaryEnchantment: prevPrimary,
                TinyApplied: true,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: null);
        }

        if (preventOverride && NonTinyEnchantmentCount >= effectiveMaxSlots)
        {
            return new EnchantmentMutationResult(
                Applied: false,
                EffectivePrimaryEnchantment: prevPrimary,
                PreviousPrimaryEnchantment: prevPrimary,
                TinyApplied: false,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: "prevent_override");
        }

        // 若此前以旧版 Enchantment="Tiny" 构造/写入过缩格态，在叠加普通附魔前将其无损迁移至对应属性层
        if (string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(Enchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                || string.Equals(PermanentEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                || string.Equals(DayEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                || string.Equals(HourEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)))
        {
            DurationTarget tinyLayer = string.Equals(PermanentEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                ? DurationTarget.Permanent
                : (string.Equals(DayEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                    ? DurationTarget.Day
                    : (string.Equals(HourEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                        ? DurationTarget.Hour
                        : DurationTarget.Combat));
            if ((SizeOverride ?? Template.CardSize) != CardSize.Small
                && PermanentAdd.GetValueOrDefault("Tiny", 0) <= 0
                && DayAdd.GetValueOrDefault("Tiny", 0) <= 0
                && HourAdd.GetValueOrDefault("Tiny", 0) <= 0
                && CombatAdd.GetValueOrDefault("Tiny", 0) <= 0)
            {
                ModifyAttribute("Tiny", "Add", 1, tinyLayer);
            }
            if (string.Equals(PermanentEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)) PermanentEnchantment = null;
            if (string.Equals(DayEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)) DayEnchantment = null;
            if (string.Equals(HourEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)) HourEnchantment = null;
            if (string.Equals(Enchantment, "Tiny", StringComparison.OrdinalIgnoreCase)) Enchantment = null;
        }

        if (!TryNormalizeEnchantmentName(trimmed, out string normalized, out string? rejectReason))
        {
            return new EnchantmentMutationResult(
                Applied: false,
                EffectivePrimaryEnchantment: prevPrimary,
                PreviousPrimaryEnchantment: prevPrimary,
                TinyApplied: false,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: rejectReason);
        }

        var prevNativeOutputs = CaptureNativeOutputAttributes();
        int maxExtras = effectiveMaxSlots - 1;
        switch (duration)
        {
            case DurationTarget.Permanent:
                if (maxExtras > 0)
                {
                    string? oldPerm = PermanentEnchantment;
                    PermanentExtraEnchantments.RemoveAll(e => string.Equals(e, normalized, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(oldPerm)
                        && !string.Equals(oldPerm, "Tiny", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(oldPerm, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        PermanentExtraEnchantments.Insert(0, oldPerm);
                    }
                    while (PermanentExtraEnchantments.Count > maxExtras)
                        PermanentExtraEnchantments.RemoveAt(PermanentExtraEnchantments.Count - 1);
                }
                else
                {
                    PermanentExtraEnchantments.Clear();
                }
                PermanentEnchantment = normalized;
                RecomputeActiveEnchantmentView(effectiveMaxSlots);
                break;
            case DurationTarget.Day:
                if (maxExtras > 0)
                {
                    string? oldDay = DayEnchantment;
                    DayExtraEnchantments.RemoveAll(e => string.Equals(e, normalized, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(oldDay)
                        && !string.Equals(oldDay, "Tiny", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(oldDay, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        DayExtraEnchantments.Insert(0, oldDay);
                    }
                    while (DayExtraEnchantments.Count > maxExtras)
                        DayExtraEnchantments.RemoveAt(DayExtraEnchantments.Count - 1);
                }
                else
                {
                    DayExtraEnchantments.Clear();
                }
                DayEnchantment = normalized;
                RecomputeActiveEnchantmentView(Math.Max(effectiveMaxSlots, CountNonCombatLayeredEnchantments()));
                break;
            case DurationTarget.Hour:
                if (maxExtras > 0)
                {
                    string? oldHour = HourEnchantment;
                    HourExtraEnchantments.RemoveAll(e => string.Equals(e, normalized, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(oldHour)
                        && !string.Equals(oldHour, "Tiny", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(oldHour, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        HourExtraEnchantments.Insert(0, oldHour);
                    }
                    while (HourExtraEnchantments.Count > maxExtras)
                        HourExtraEnchantments.RemoveAt(HourExtraEnchantments.Count - 1);
                }
                else
                {
                    HourExtraEnchantments.Clear();
                }
                HourEnchantment = normalized;
                RecomputeActiveEnchantmentView(Math.Max(effectiveMaxSlots, CountNonCombatLayeredEnchantments()));
                break;
            default:
                // 战斗临时附魔严格写入 CombatEnchantments 独立桶，绝不触碰 Permanent/Day/Hour 层
                if (replaceCombatSlot || maxExtras == 0)
                {
                    CombatEnchantments.Clear();
                    CombatEnchantments.Add(normalized);
                }
                else
                {
                    CombatEnchantments.RemoveAll(e => string.Equals(e, normalized, StringComparison.OrdinalIgnoreCase));
                    CombatEnchantments.Insert(0, normalized);
                    while (CombatEnchantments.Count > effectiveMaxSlots)
                        CombatEnchantments.RemoveAt(CombatEnchantments.Count - 1);
                }
                RecomputeActiveEnchantmentView(effectiveMaxSlots);
                break;
        }
        RebuildTierAndEnchantmentData();
        PruneLostNativeOutputAttributesAfterRebuild(prevNativeOutputs);
        if (CombatSourceCard == null)
            RefillAmmoToMax();

        string? nextPrimary = Enchantment;
        string nextExtraKey = BuildActiveExtraEnchantmentsKey();
        bool primaryChanged = !string.Equals(prevPrimary, nextPrimary, StringComparison.OrdinalIgnoreCase);
        bool extraChanged = !string.Equals(prevExtraKey, nextExtraKey, StringComparison.OrdinalIgnoreCase);

        return new EnchantmentMutationResult(
            Applied: true,
            EffectivePrimaryEnchantment: nextPrimary,
            PreviousPrimaryEnchantment: prevPrimary,
            TinyApplied: false,
            PrimaryChanged: primaryChanged,
            ExtraEnchantmentsChanged: extraChanged,
            RejectedReason: null);
    }

    /// <summary>
    /// Layer 1A 统一二合一融合永久附魔合并原语：
    /// 保留本卡原有永久主/副附魔并按 <paramref name="maxSlots"/> 上限依次吸收 <paramref name="donor"/> 的主附魔与全部永久副附魔
    /// （或当 donor 为空时回退吸收 <paramref name="donorFallbackEnchantment"/>），单槽优先保本卡原附魔，多槽有序去重合并，绝不触碰 Tiny。
    /// </summary>
    public EnchantmentMutationResult TryMergePermanentEnchantmentsUnified(
        CardInstance? donor,
        string? donorFallbackEnchantment,
        int maxSlots)
    {
        string? prevPrimary = Enchantment;
        string prevExtraKey = BuildActiveExtraEnchantmentsKey();
        string? prevPermPrimary = PermanentEnchantment;
        string prevPermExtraKey = PermanentExtraEnchantments.Count == 0
            ? string.Empty
            : string.Join("|", PermanentExtraEnchantments);

        int effectiveMaxSlots = Math.Clamp(maxSlots, 1, UnlimitedEnchantmentSlots);
        var merged = new List<string>(effectiveMaxSlots);

        void TryAppendCandidate(string? raw)
        {
            if (merged.Count >= effectiveMaxSlots) return;
            if (string.IsNullOrWhiteSpace(raw)) return;
            string clean = raw.Trim();
            if (string.Equals(clean, "Tiny", StringComparison.OrdinalIgnoreCase)) return;
            if (!TryNormalizeEnchantmentName(clean, out string normalized, out _)) return;
            if (ListContainsIgnoreCase(merged, normalized)) return;
            merged.Add(normalized);
        }

        // 1. 本卡自身原有永久附魔（主附魔优先置顶）
        foreach (var e in GetAllPermanentEnchantments())
            TryAppendCandidate(e);

        // 2. 合并供体卡的全部永久附魔（主 + 全部副槽；供体无 CoreCard 时回退单附魔名）
        if (donor != null)
        {
            foreach (var e in donor.GetAllPermanentEnchantments())
                TryAppendCandidate(e);
        }
        else if (!string.IsNullOrWhiteSpace(donorFallbackEnchantment))
        {
            TryAppendCandidate(donorFallbackEnchantment);
        }

        if (merged.Count == 0)
        {
            return new EnchantmentMutationResult(
                Applied: false,
                EffectivePrimaryEnchantment: prevPrimary,
                PreviousPrimaryEnchantment: prevPrimary,
                TinyApplied: false,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: "no_enchantment_to_merge");
        }

        string nextPermPrimary = merged[0];
        var nextPermExtras = merged.Count > 1 ? merged.GetRange(1, merged.Count - 1) : new List<string>();
        string nextPermExtraKey = nextPermExtras.Count == 0 ? string.Empty : string.Join("|", nextPermExtras);

        bool permChanged = !string.Equals(prevPermPrimary, nextPermPrimary, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prevPermExtraKey, nextPermExtraKey, StringComparison.OrdinalIgnoreCase);

        if (permChanged)
        {
            var prevNativeOutputs = CaptureNativeOutputAttributes();
            PermanentEnchantment = nextPermPrimary;
            PermanentExtraEnchantments.Clear();
            for (int i = 0; i < nextPermExtras.Count; i++)
                PermanentExtraEnchantments.Add(nextPermExtras[i]);
            RecomputeActiveEnchantmentView(Math.Max(effectiveMaxSlots, CountNonCombatLayeredEnchantments()));
            RebuildTierAndEnchantmentData();
            PruneLostNativeOutputAttributesAfterRebuild(prevNativeOutputs);
            if (CombatSourceCard == null)
                RefillAmmoToMax();
        }

        string? nextPrimary = Enchantment;
        string nextExtraKey = BuildActiveExtraEnchantmentsKey();
        bool primaryChanged = !string.Equals(prevPrimary, nextPrimary, StringComparison.OrdinalIgnoreCase);
        bool extraChanged = !string.Equals(prevExtraKey, nextExtraKey, StringComparison.OrdinalIgnoreCase);

        return new EnchantmentMutationResult(
            Applied: permChanged || primaryChanged || extraChanged,
            EffectivePrimaryEnchantment: nextPrimary,
            PreviousPrimaryEnchantment: prevPrimary,
            TinyApplied: false,
            PrimaryChanged: primaryChanged,
            ExtraEnchantmentsChanged: extraChanged,
            RejectedReason: (permChanged || primaryChanged || extraChanged) ? null : "no_change");
    }

    /// <summary>P0-07：识别当前生效表层附魔及其真实来源持久层（Combat / Hour / Day / Permanent）。</summary>
    public (string? Enchantment, DurationTarget Layer) GetEffectiveEnchantmentLayer()
    {
        if (string.IsNullOrEmpty(Enchantment))
            return (null, DurationTarget.Permanent);
        var expectedNonCombat = HourEnchantment ?? DayEnchantment ?? PermanentEnchantment;
        if (!string.Equals(Enchantment, expectedNonCombat, StringComparison.Ordinal))
            return (Enchantment, DurationTarget.Combat);
        if (!string.IsNullOrEmpty(HourEnchantment) && string.Equals(Enchantment, HourEnchantment, StringComparison.Ordinal))
            return (HourEnchantment, DurationTarget.Hour);
        if (!string.IsNullOrEmpty(DayEnchantment) && string.Equals(Enchantment, DayEnchantment, StringComparison.Ordinal))
            return (DayEnchantment, DurationTarget.Day);
        return (PermanentEnchantment, DurationTarget.Permanent);
    }

    /// <summary>P0-07：按生命周期从短到长（Combat &lt; Hour &lt; Day &lt; Permanent）返回较短持久层。</summary>
    public static DurationTarget ShorterDuration(DurationTarget a, DurationTarget b)
    {
        static int Rank(DurationTarget d) => d switch
        {
            DurationTarget.Combat => 0,
            DurationTarget.Hour => 1,
            DurationTarget.Day => 2,
            _ => 3
        };
        return Rank(a) <= Rank(b) ? a : b;
    }

    /// <summary>返回当前全部生效附魔及其真实来源持久层（供 Bootstraps/Green Screen 等集合级继承使用）。</summary>
    public List<(string Enchantment, DurationTarget Layer)> GetEffectiveEnchantmentLayers()
    {
        var result = new List<(string, DurationTarget)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? e, DurationTarget layer)
        {
            if (string.IsNullOrEmpty(e) || string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)) return;
            if (seen.Add(e)) result.Add((e, layer));
        }

        for (int i = 0; i < CombatEnchantments.Count; i++) TryAdd(CombatEnchantments[i], DurationTarget.Combat);
        TryAdd(HourEnchantment, DurationTarget.Hour);
        for (int i = 0; i < HourExtraEnchantments.Count; i++) TryAdd(HourExtraEnchantments[i], DurationTarget.Hour);
        TryAdd(DayEnchantment, DurationTarget.Day);
        for (int i = 0; i < DayExtraEnchantments.Count; i++) TryAdd(DayExtraEnchantments[i], DurationTarget.Day);
        TryAdd(PermanentEnchantment, DurationTarget.Permanent);
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++) TryAdd(PermanentExtraEnchantments[i], DurationTarget.Permanent);

        // 兜底兼容历史直接写入 Enchantment/ExtraEnchantments 的路径
        TryAdd(Enchantment, DurationTarget.Combat);
        for (int i = 0; i < ExtraEnchantments.Count; i++) TryAdd(ExtraEnchantments[i], DurationTarget.Permanent);
        return result;
    }

    /// <summary>按四层优先级（Combat -> Hour -> Day -> Permanent）无损合成表层 Enchantment 与 ExtraEnchantments。</summary>
    private void RecomputeActiveEnchantmentView(int maxTotalSlots)
    {
        int cap = Math.Clamp(maxTotalSlots, 1, UnlimitedEnchantmentSlots);
        var ordered = new List<string>(cap);

        void TryAdd(string? e)
        {
            if (ordered.Count >= cap) return;
            if (string.IsNullOrEmpty(e) || string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)) return;
            if (!ListContainsIgnoreCase(ordered, e)) ordered.Add(e);
        }

        for (int i = 0; i < CombatEnchantments.Count; i++) TryAdd(CombatEnchantments[i]);
        TryAdd(HourEnchantment);
        for (int i = 0; i < HourExtraEnchantments.Count; i++) TryAdd(HourExtraEnchantments[i]);
        TryAdd(DayEnchantment);
        for (int i = 0; i < DayExtraEnchantments.Count; i++) TryAdd(DayExtraEnchantments[i]);
        TryAdd(PermanentEnchantment);
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++) TryAdd(PermanentExtraEnchantments[i]);

        Enchantment = ordered.Count > 0 ? ordered[0] : null;
        ExtraEnchantments.Clear();
        for (int i = 1; i < ordered.Count; i++)
            ExtraEnchantments.Add(ordered[i]);
    }

    /// <summary>统计 Permanent / Day / Hour 三层非战斗附魔（主槽 + 副槽）去重后的非 Tiny 总数，防止多层共存/读档/克隆时活跃视图被误截断。</summary>
    private int CountNonCombatLayeredEnchantments()
    {
        int count = 0;
        HashSet<string>? seen = null;
        void CountOne(string? e)
        {
            if (string.IsNullOrEmpty(e) || string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)) return;
            seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (seen.Add(e)) count++;
        }
        CountOne(HourEnchantment);
        for (int i = 0; i < HourExtraEnchantments.Count; i++) CountOne(HourExtraEnchantments[i]);
        CountOne(DayEnchantment);
        for (int i = 0; i < DayExtraEnchantments.Count; i++) CountOne(DayExtraEnchantments[i]);
        CountOne(PermanentEnchantment);
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++) CountOne(PermanentExtraEnchantments[i]);
        return Math.Max(1, count);
    }

    private void SyncActiveExtraEnchantmentsFromPermanent(int maxExtras)
    {
        int cap = Math.Clamp(Math.Max(1 + maxExtras, CountNonCombatLayeredEnchantments()), 1, UnlimitedEnchantmentSlots);
        RecomputeActiveEnchantmentView(cap);
    }

    /// <summary>同步持久层额外附魔槽（供存档还原、镜像还原与二合一融合复用）。</summary>
    public void SyncPermanentExtraEnchantments(IEnumerable<string>? extras)
    {
        var prevNativeOutputs = CaptureNativeOutputAttributes();
        PermanentExtraEnchantments.Clear();
        if (extras != null)
        {
            foreach (var raw in extras)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var trimmed = raw.Trim();
                if (string.Equals(trimmed, "Tiny", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(trimmed, PermanentEnchantment, StringComparison.OrdinalIgnoreCase)) continue;
                if (ListContainsIgnoreCase(PermanentExtraEnchantments, trimmed)) continue;
                if (!Data.GameDataRepository.IsSyntheticTestTemplate(Template)
                    && !Template.IsCustomModCard
                    && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                {
                    if (Template.Enchantments == null || Template.Enchantments.Count == 0) continue;
                    string? canonical = Template.Enchantments.Keys.FirstOrDefault(
                        k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase));
                    if (canonical == null) continue;
                    trimmed = canonical;
                }
                PermanentExtraEnchantments.Add(trimmed);
                if (PermanentExtraEnchantments.Count >= UnlimitedEnchantmentSlots - 1) break;
            }
        }
        SyncActiveExtraEnchantmentsFromPermanent(PermanentExtraEnchantments.Count);
        RebuildTierAndEnchantmentData();
        PruneLostNativeOutputAttributesAfterRebuild(prevNativeOutputs);
    }

    /// <summary>P0-04/P0-07：一次性无损同步三层非战斗附魔（含全部 ExtraEnchantments 副槽）并按槽位上限收敛表层视图。</summary>
    internal void SyncNonCombatEnchantments(
        string? perm,
        string? day,
        string? hour,
        IReadOnlyList<string>? permExtras = null,
        IReadOnlyList<string>? dayExtras = null,
        IReadOnlyList<string>? hourExtras = null,
        int? maxSlotsHint = null)
    {
        static void CopyExtraLayer(List<string> target, IReadOnlyList<string> source, string? primary)
        {
            target.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                var e = source[i];
                if (string.IsNullOrWhiteSpace(e)
                    || string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e, primary, StringComparison.OrdinalIgnoreCase)
                    || ListContainsIgnoreCase(target, e))
                    continue;
                target.Add(e);
                if (target.Count >= UnlimitedEnchantmentSlots - 1) break;
            }
        }

        var prevNativeOutputs = CaptureNativeOutputAttributes();
        PermanentEnchantment = string.IsNullOrEmpty(perm) ? null : perm;
        DayEnchantment = string.IsNullOrEmpty(day) ? null : day;
        HourEnchantment = string.IsNullOrEmpty(hour) ? null : hour;
        if (permExtras != null) CopyExtraLayer(PermanentExtraEnchantments, permExtras, PermanentEnchantment);
        if (dayExtras != null) CopyExtraLayer(DayExtraEnchantments, dayExtras, DayEnchantment);
        if (hourExtras != null) CopyExtraLayer(HourExtraEnchantments, hourExtras, HourEnchantment);

        int layerFloor = CountNonCombatLayeredEnchantments();
        int cap = maxSlotsHint.HasValue
            ? Math.Max(Math.Clamp(maxSlotsHint.Value, 1, UnlimitedEnchantmentSlots), layerFloor)
            : Math.Max(layerFloor, 1 + ExtraEnchantments.Count);
        RecomputeActiveEnchantmentView(cap);
        RebuildTierAndEnchantmentData();
        PruneLostNativeOutputAttributesAfterRebuild(prevNativeOutputs);
    }

    public void RemoveEnchantment() => TryRemoveEnchantmentUnified(DurationTarget.Permanent);

    public void RemoveEnchantment(bool isTemporary)
        => TryRemoveEnchantmentUnified(isTemporary ? DurationTarget.Combat : DurationTarget.Permanent);

    /// <summary>按持续时间层级移除附魔并自动回退至外层持久附魔（委托 <see cref="TryRemoveEnchantmentUnified"/>）。</summary>
    public void RemoveEnchantment(DurationTarget duration)
        => TryRemoveEnchantmentUnified(duration);

    /// <summary>
    /// Layer 1A 统一清附魔原语：按 Permanent / Day / Hour / Combat 清空对应主槽与全部 *ExtraEnchantments，与 Tiny 彻底解耦。
    /// </summary>
    public EnchantmentMutationResult TryRemoveEnchantmentUnified(DurationTarget duration)
    {
        string? prevPrimary = Enchantment;
        string prevExtraKey = BuildActiveExtraEnchantmentsKey();
        bool hadAnyTargetLayer = duration switch
        {
            DurationTarget.Permanent => !string.IsNullOrEmpty(PermanentEnchantment)
                || !string.IsNullOrEmpty(DayEnchantment)
                || !string.IsNullOrEmpty(HourEnchantment)
                || !string.IsNullOrEmpty(Enchantment)
                || PermanentExtraEnchantments.Count > 0
                || DayExtraEnchantments.Count > 0
                || HourExtraEnchantments.Count > 0
                || CombatEnchantments.Count > 0
                || ExtraEnchantments.Count > 0,
            DurationTarget.Day => !string.IsNullOrEmpty(DayEnchantment) || DayExtraEnchantments.Count > 0,
            DurationTarget.Hour => !string.IsNullOrEmpty(HourEnchantment) || HourExtraEnchantments.Count > 0,
            _ => CombatEnchantments.Count > 0,
        };

        if (!hadAnyTargetLayer)
        {
            return new EnchantmentMutationResult(
                Applied: false,
                EffectivePrimaryEnchantment: prevPrimary,
                PreviousPrimaryEnchantment: prevPrimary,
                TinyApplied: false,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: "nothing_to_remove");
        }

        var prevNativeOutputs = CaptureNativeOutputAttributes();
        switch (duration)
        {
            case DurationTarget.Permanent:
                PermanentEnchantment = null;
                DayEnchantment = null;
                HourEnchantment = null;
                Enchantment = null;
                PermanentExtraEnchantments.Clear();
                DayExtraEnchantments.Clear();
                HourExtraEnchantments.Clear();
                CombatEnchantments.Clear();
                ExtraEnchantments.Clear();
                break;
            case DurationTarget.Day:
                DayEnchantment = null;
                DayExtraEnchantments.Clear();
                RecomputeActiveEnchantmentView(UnlimitedEnchantmentSlots);
                break;
            case DurationTarget.Hour:
                HourEnchantment = null;
                HourExtraEnchantments.Clear();
                RecomputeActiveEnchantmentView(UnlimitedEnchantmentSlots);
                break;
            default:
                CombatEnchantments.Clear();
                RecomputeActiveEnchantmentView(UnlimitedEnchantmentSlots);
                break;
        }
        RebuildTierAndEnchantmentData();
        PruneLostNativeOutputAttributesAfterRebuild(prevNativeOutputs);
        if (CombatSourceCard == null)
            RefillAmmoToMax();

        string? nextPrimary = Enchantment;
        string nextExtraKey = BuildActiveExtraEnchantmentsKey();
        bool primaryChanged = !string.Equals(prevPrimary, nextPrimary, StringComparison.OrdinalIgnoreCase);
        bool extraChanged = !string.Equals(prevExtraKey, nextExtraKey, StringComparison.OrdinalIgnoreCase);

        return new EnchantmentMutationResult(
            Applied: true,
            EffectivePrimaryEnchantment: nextPrimary,
            PreviousPrimaryEnchantment: prevPrimary,
            TinyApplied: false,
            PrimaryChanged: primaryChanged,
            ExtraEnchantmentsChanged: extraChanged,
            RejectedReason: null);
    }

    public void RebuildTierAndEnchantmentData()
    {
        AttributeVersion++;
        NonAuraVersion++;
        _cachedDynamicEffectMask = -1;
        _cachedCanCrit = -1;
        BaseAttributes.Clear();
        EnchantmentBaseAttributes.Clear();
        EnchantmentAuraAdd.Clear();
        EnchantmentAuraMult.Clear();
        EnchantmentAuraAdditiveMult.Clear();
        _perEnchantmentAuraAdd.Clear();
        _perEnchantmentAuraMult.Clear();
        _perEnchantmentAuraAdditiveMult.Clear();
        _enchantmentAbilityIds.Clear();
        _enchantmentAbilities.Clear();
        _enchantmentAuras.Clear();
        _abilityEnchantmentOwners.Clear();
        _auraEnchantmentOwners.Clear();
        _perEnchantmentBaseAttributes.Clear();
        _perEnchantmentAuraAdd.Clear();
        _perEnchantmentAuraMult.Clear();
        _perEnchantmentAuraAdditiveMult.Clear();
        ActiveAbilities.Clear();
        ActiveAuras.Clear();
        _questRewardTags.Clear();
        _questRewardHiddenTags.Clear();

        if (Template.Attributes != null)
        {
            foreach (var (k, v) in Template.Attributes)
                BaseAttributes[k] = v;
        }

        // 从 Bronze 依次向上合并到当前 Tier（高阶增量覆盖低阶）
        List<string>? activeAbilityIds = null;
        List<string>? activeAuraIds = null;

        if (Template.Tiers != null && Template.Tiers.Count > 0)
        {
            for (int i = 0; i < AllCardTiers.Length; i++)
            {
                var t = AllCardTiers[i];
                if (t > Tier) break;
                if (!Template.Tiers.TryGetValue(t.ToString(), out var td)) continue;
                foreach (var (k, v) in td.Attributes)
                    BaseAttributes[k] = v;
                if (td.AbilityIds.Count > 0) activeAbilityIds = td.AbilityIds;
                if (td.AuraIds.Count > 0) activeAuraIds = td.AuraIds;
            }
        }
        else
        {
            foreach (var ab in Template.Abilities.Values)
                ActiveAbilities.Add(ab);
            foreach (var au in Template.Auras.Values)
                ActiveAuras.Add(au);
        }

        // 仅对自定义/Mod 卡牌（Version 以 "mod:" 开头或非原版 GUID ID）启用全空 tiers 回退，
        // 严禁对官方 GameData.db 原版卡启用——官方库中 114 张卡（如 Clamera / Bombs Away! / Lucky Clover / A-G Minor）
        // 在 Template.Auras 中保留了未启用的 "Tooltip Handling"（Aura "9"），其 Tiers.*.AuraIds 故意置空。
        bool allowUnlistedTierFallback =
            (Template.Version?.StartsWith("mod:", StringComparison.OrdinalIgnoreCase) == true)
            || (!string.IsNullOrEmpty(Template.Id) && !Guid.TryParse(Template.Id, out _));

        if (activeAbilityIds != null)
        {
            for (int i = 0; i < activeAbilityIds.Count; i++)
            {
                if (Template.Abilities.TryGetValue(activeAbilityIds[i], out var ab))
                    ActiveAbilities.Add(ab);
            }
        }
        else if (allowUnlistedTierFallback && Template.Tiers != null && Template.Tiers.Count > 0 && Template.Abilities.Count > 0)
        {
            // 兜底修复（V13.1）：若自定义 Mod 卡声明了 tiers 与 abilities，但所有阶均未显式配置 abilityIds，
            // 自动回退激活卡牌声明的全部 Abilities，避免战斗中静默 0 触发；同时绝不影响“低阶未解锁、高阶才配 abilityIds”语义。
            bool anyTierDeclaresAbilities = false;
            foreach (var td in Template.Tiers.Values)
            {
                if (td.AbilityIds.Count > 0) { anyTierDeclaresAbilities = true; break; }
            }
            if (!anyTierDeclaresAbilities)
            {
                foreach (var ab in Template.Abilities.Values)
                    ActiveAbilities.Add(ab);
            }
        }

        if (activeAuraIds != null)
        {
            for (int i = 0; i < activeAuraIds.Count; i++)
            {
                if (Template.Auras.TryGetValue(activeAuraIds[i], out var au))
                    ActiveAuras.Add(au);
            }
        }
        else if (allowUnlistedTierFallback && Template.Tiers != null && Template.Tiers.Count > 0 && Template.Auras.Count > 0)
        {
            // 兜底修复（V13.1）：同理，仅对自定义 Mod 卡在全部阶均未显式配置 auraIds 时自动回退激活全部 Auras。
            bool anyTierDeclaresAuras = false;
            foreach (var td in Template.Tiers.Values)
            {
                if (td.AuraIds.Count > 0) { anyTierDeclaresAuras = true; break; }
            }
            if (!anyTierDeclaresAuras)
            {
                foreach (var au in Template.Auras.Values)
                    ActiveAuras.Add(au);
            }
        }

        // 叠加全部生效附魔（支持多附魔按序叠加 + 每条附魔独立动作参数隔离域，防止多附魔或主卡同名动作参数互相污染）
        var activeEnchantments = GetAllEnchantments();
        // 统计同卡多附魔共享属性键（覆盖 Belt/Pawn Shop/Atlas 等 12 张共享 Custom_* 槽位卡 + Mecha Dragon/Light-Up Sneakers）
        Dictionary<string, int>? sharedEnchAttrCounts = null;
        if (activeEnchantments.Count > 1 && Template.Enchantments != null)
        {
            sharedEnchAttrCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int ei = 0; ei < activeEnchantments.Count; ei++)
            {
                if (Template.Enchantments.TryGetValue(activeEnchantments[ei], out var eDef) && eDef.Attributes.Count > 0)
                {
                    foreach (var attrK in eDef.Attributes.Keys)
                        sharedEnchAttrCounts[attrK] = sharedEnchAttrCounts.GetValueOrDefault(attrK, 0) + 1;
                }
            }
        }
        for (int ei = 0; ei < activeEnchantments.Count; ei++)
        {
            var enchName = activeEnchantments[ei];
            if (Template.Enchantments != null && Template.Enchantments.TryGetValue(enchName, out var ench))
            {
                bool enchHasOwnEffects = ench.Abilities.Count > 0 || ench.Auras.Count > 0;
                Dictionary<string, double>? perEnchIso = null;
                foreach (var (k, v) in ench.Attributes)
                {
                    bool hasExisting = BaseAttributes.TryGetValue(k, out double existingBase);
                    bool isCustomParam = k.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase);
                    bool sharedAcrossEnchantments = sharedEnchAttrCounts != null
                        && sharedEnchAttrCounts.GetValueOrDefault(k, 0) > 1
                        && (EnchantmentActionParamAttributes.Contains(k) || (isCustomParam && Math.Abs(v) > 1e-9));
                    bool isolateToEnchantDomain = enchHasOwnEffects
                        && ((EnchantmentActionParamAttributes.Contains(k) && ((hasExisting && Math.Abs(existingBase) > 1e-9) || sharedAcrossEnchantments))
                            || (isCustomParam && sharedAcrossEnchantments));
                    if (isolateToEnchantDomain)
                    {
                        perEnchIso ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        perEnchIso[k] = v;
                        if (!EnchantmentBaseAttributes.ContainsKey(k))
                            EnchantmentBaseAttributes[k] = v;
                    }
                    else
                    {
                        // 物品若未在 Tiers 显式写 "Multicast": 1（如自定义卡或原版 Combat Core），其隐含基础施放次数为 1 而非 0，
                        // 否则 Shiny 附魔写入 attributes.Multicast=+1 会变成 0+1=1 彻底失效；
                        // 但若同一附魔自身同时带有 TTargetCardSelf 的 Multicast 修改光环（如官方 Combat Core Shiny 的
                        // Attributes:{Multicast:1} + Aura:Add Multicast 1，或历史包快照残留），则 Attributes.Multicast 仅为基底占位，
                        // 严禁把 v 再次叠加到隐含基底 1 上（否则出现 1+1+1=3x 或 1+2+1=4x 异常多重）。
                        bool isMulticastSelfAuraOverlap = k.Equals("Multicast", StringComparison.OrdinalIgnoreCase)
                            && HasSelfAttributeModifyAura(ench.Auras, "Multicast");
                        if (isMulticastSelfAuraOverlap)
                        {
                            if (!hasExisting && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                                BaseAttributes[k] = 1.0;
                        }
                        else
                        {
                            double curBase = hasExisting
                                ? existingBase
                                : (k.Equals("Multicast", StringComparison.OrdinalIgnoreCase)
                                   && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase)
                                   && v > 0
                                    ? 1.0
                                    : 0.0);
                            BaseAttributes[k] = curBase + v;
                        }
                    }
                }
                if (perEnchIso != null)
                    _perEnchantmentBaseAttributes[enchName] = perEnchIso;
                foreach (var ab in ench.Abilities.Values)
                {
                    ActiveAbilities.Add(ab);
                    _enchantmentAbilities.Add(ab);
                    _abilityEnchantmentOwners[ab] = enchName;
                    if (!string.IsNullOrEmpty(ab.Id))
                        _enchantmentAbilityIds.Add(ab.Id);
                }
                foreach (var au in ench.Auras.Values)
                {
                    ActiveAuras.Add(au);
                    _enchantmentAuras.Add(au);
                    _auraEnchantmentOwners[au] = enchName;
                }
            }
            else if (string.Equals(enchName, "Tiny", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                // 官方 GameData.db 的 Template.Enchantments 字典不含 "Tiny" 键；
                // 若调用方以 Enchantment="Tiny" 构造/附魔物品，兜底写入 BaseAttributes["Tiny"]=1，确保 IsTiny/EffectiveSize/SlotWidth 一致缩格生效。
                if (!BaseAttributes.TryGetValue("Tiny", out double existingTiny) || existingTiny < 1)
                    BaseAttributes["Tiny"] = 1;
            }
        }

        // 叠加已完成 Quest 奖励（兼容永久完成与战中限时完成，兼容直接 Attributes 与按 Tier 缩放的 Reward.Tiers）
        if (Template.Quests != null && (CompletedQuests.Count > 0 || CombatCompletedQuests.Count > 0))
        {
            for (int qi = 0; qi < Template.Quests.Count; qi++)
            {
                var q = Template.Quests[qi];
                for (int ei = 0; ei < q.Entries.Count; ei++)
                {
                    var entry = q.Entries[ei];
                    if (!IsQuestCompleted(entry.AttributeType) || entry.Reward == null) continue;
                    if (entry.Reward.Tiers != null && entry.Reward.Tiers.Count > 0)
                    {
                        Dictionary<string, double>? mergedTierAttrs = null;
                        for (int ti = 0; ti < AllCardTiers.Length; ti++)
                        {
                            var t = AllCardTiers[ti];
                            if (t > Tier) break;
                            if (!entry.Reward.Tiers.TryGetValue(t.ToString(), out var rtd)) continue;
                            mergedTierAttrs ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            foreach (var (k, v) in rtd.Attributes)
                                mergedTierAttrs[k] = v;
                        }
                        if (mergedTierAttrs != null)
                        {
                            foreach (var (k, v) in mergedTierAttrs)
                                BaseAttributes[k] = BaseAttributes.GetValueOrDefault(k, 0) + v;
                        }
                    }
                    if (entry.Reward.Attributes != null)
                    {
                        foreach (var (k, v) in entry.Reward.Attributes)
                            BaseAttributes[k] = BaseAttributes.GetValueOrDefault(k, 0) + v;
                    }
                    if (entry.Reward.Abilities != null)
                    {
                        foreach (var ab in entry.Reward.Abilities.Values)
                            ActiveAbilities.Add(ab);
                    }
                    if (entry.Reward.Auras != null)
                    {
                        foreach (var au in entry.Reward.Auras.Values)
                            ActiveAuras.Add(au);
                    }
                    if (entry.Reward.Tags != null)
                    {
                        for (int k = 0; k < entry.Reward.Tags.Count; k++)
                        {
                            var rt = entry.Reward.Tags[k];
                            if (!string.IsNullOrWhiteSpace(rt)) _questRewardTags.Add(rt);
                        }
                    }
                    if (entry.Reward.HiddenTags != null)
                    {
                        for (int k = 0; k < entry.Reward.HiddenTags.Count; k++)
                        {
                            var rht = entry.Reward.HiddenTags[k];
                            if (!string.IsNullOrWhiteSpace(rht)) _questRewardHiddenTags.Add(rht);
                        }
                    }
                    AttributeVersion++;
                    NonAuraVersion++;
                }
            }
        }

        // 叠加禁忌卡牌灵魂缝合（GraftedData）的属性增量、主被动能力与光环
        if (GraftedData?.GraftedAttrBonuses is { Count: > 0 } graftBonuses)
        {
            foreach (var (gk, gv) in graftBonuses)
            {
                if (string.IsNullOrWhiteSpace(gk) || !double.IsFinite(gv))
                    continue;
                bool isZero = Math.Abs(gv) < 1e-9;
                bool hasExisting = BaseAttributes.TryGetValue(gk, out double existingBase);
                // #6288 根治：供体自带 0 值输出属性键（如小火龙 BurnApplyAmount=0）必须保留在 BaseAttributes，
                // 否则 HasNonAuraAttribute 返回 false，导致火附魔健身房等全盘增益光环静默跳过该缝合卡。
                if (isZero)
                {
                    if ((IsOutputMagnitudeAttribute(gk) || gk.StartsWith(GraftCustomAttrPrefix, StringComparison.OrdinalIgnoreCase)) && !hasExisting)
                        BaseAttributes[gk] = 0.0;
                    continue;
                }
                if (gk.Equals("Multicast", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase)
                    && !hasExisting
                    && gv > 0)
                {
                    BaseAttributes[gk] = 1.0 + gv;
                }
                else if (gk.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase))
                {
                    double nextCd = (hasExisting ? existingBase : 0.0) + gv;
                    BaseAttributes[gk] = Math.Max(1000.0, nextCd);
                }
                else
                {
                    BaseAttributes[gk] = (hasExisting ? existingBase : 0.0) + gv;
                }
            }
            AttributeVersion++;
            NonAuraVersion++;
        }
        if (GraftedAbilities.Count > 0)
        {
            for (int gi = 0; gi < GraftedAbilities.Count; gi++)
                ActiveAbilities.Add(GraftedAbilities[gi]);
        }
        if (GraftedAuras.Count > 0)
        {
            for (int gi = 0; gi < GraftedAuras.Count; gi++)
                ActiveAuras.Add(GraftedAuras[gi]);
        }
    }

    public const string GraftCustomAttrPrefix = "Graft_";

    /// <summary>判断是否为卡牌私有自定义参数/计数器槽位（含原生 Custom_* 与灵魂缝合供体隔离槽位 Graft_Custom_*）。</summary>
    public static bool IsCustomParamAttribute(string? attr)
        => !string.IsNullOrEmpty(attr)
        && (attr.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase)
            || attr.StartsWith("Graft_Custom_", StringComparison.OrdinalIgnoreCase));

    /// <summary>将供体自身的 Custom_* 槽位重命名为独立命名空间 Graft_Custom_*，彻底杜绝缝合后串读/串写宿主 Custom_*。</summary>
    public static string RemapDonorSelfCustomAttrName(string attrName)
    {
        if (string.IsNullOrWhiteSpace(attrName)) return attrName;
        if (attrName.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
            return GraftCustomAttrPrefix + attrName;
        return attrName;
    }

    private static bool IsSelfTargetJsonNode(JsonNode? targetNode)
    {
        if (targetNode == null) return true;
        if (targetNode is JsonObject obj && obj["$type"] is JsonValue tv && tv.TryGetValue<string>(out var tStr))
            return string.Equals(tStr, "TTargetCardSelf", StringComparison.Ordinal);
        return false;
    }

    private static void RemapCustomAttrField(JsonObject obj, string propName)
    {
        if (obj[propName] is JsonValue jv && jv.TryGetValue<string>(out var val)
            && !string.IsNullOrEmpty(val)
            && val.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
        {
            obj[propName] = GraftCustomAttrPrefix + val;
        }
    }

    /// <summary>
    /// AST 级重写供体能力/光环 JSON 中作用于自身（TTargetCardSelf 或缺省 Self）的 Custom_* 属性引用与写入，
    /// 映射到独立命名空间 Graft_Custom_*（不误伤指向对手/他卡的节点），一次根治全库 295+ 光环与 489+ 能力缝合串槽。
    /// </summary>
    private static void RemapDonorSelfCustomAttrsInJsonNode(JsonNode? node, bool inSelfTarget)
    {
        if (node == null) return;
        if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
                RemapDonorSelfCustomAttrsInJsonNode(arr[i], inSelfTarget);
            return;
        }
        if (node is not JsonObject obj) return;

        string? type = (obj["$type"] is JsonValue tv && tv.TryGetValue<string>(out var ts)) ? ts : null;
        bool nextInSelf = inSelfTarget;

        switch (type)
        {
            case "TTargetCardSelf":
                nextInSelf = true;
                break;

            case "TTargetCardSection":
            case "TTargetCardPositional":
            case "TTargetCardXMost":
            case "TTargetCardRandom":
            case "TTargetCardTriggerSource":
            case "TTargetCardTriggerTarget":
            case "TTargetCardOccupying":
                nextInSelf = false;
                break;

            case "TReferenceValueCardAttribute":
            case "TReferenceValueCardAttributeUnscaled":
            case "TReferenceValueCardAttributeAggregate":
            case "TActionCardModifyAttribute":
            case "TAuraActionCardModifyAttribute":
                if (IsSelfTargetJsonNode(obj["Target"]))
                {
                    RemapCustomAttrField(obj, "AttributeType");
                    RemapCustomAttrField(obj, "Attribute");
                    RemapCustomAttrField(obj, "CardAttributeType");
                }
                break;

            case "TPrerequisiteCardAttributeComparator":
                if (IsSelfTargetJsonNode(obj["Subject"]))
                {
                    RemapCustomAttrField(obj, "Attribute");
                    RemapCustomAttrField(obj, "AttributeType");
                    RemapCustomAttrField(obj, "CardAttributeType");
                }
                if (IsSelfTargetJsonNode(obj["SubjectOther"]))
                {
                    RemapCustomAttrField(obj, "AttributeOther");
                }
                break;

            case "TTriggerOnCardAttributeChanged":
                if (IsSelfTargetJsonNode(obj["Subject"]))
                {
                    RemapCustomAttrField(obj, "AttributeChanged");
                    RemapCustomAttrField(obj, "AttributeType");
                    RemapCustomAttrField(obj, "CardAttributeType");
                    RemapCustomAttrField(obj, "Attribute");
                }
                break;

            case "TCardConditionalAttribute":
            case "TCardConditionalHasAttribute":
                if (inSelfTarget)
                {
                    RemapCustomAttrField(obj, "Attribute");
                    RemapCustomAttrField(obj, "AttributeType");
                    RemapCustomAttrField(obj, "CardAttributeType");
                }
                break;
        }

        foreach (var kv in obj)
        {
            if (kv.Value == null) continue;
            bool childSelf = kv.Key switch
            {
                "Target" or "Source" or "Subject" or "SubjectOther" or "TargetPlayer" => false,
                _ => nextInSelf,
            };
            RemapDonorSelfCustomAttrsInJsonNode(kv.Value, childSelf);
        }
    }

    /// <summary>灵魂缝合单一权威供体能力克隆入口（含 Custom_* 命名空间隔离与防自充能死循环熔断）。</summary>
    public static AbilityDefinition? CloneDonorAbilityIsolated(AbilityDefinition srcAb, string graftedId)
    {
        var jsonOpts = GameDatabaseLoader.JsonOptions;
        string rawJson = JsonSerializer.Serialize(srcAb, jsonOpts);
        if (rawJson.Contains("\"Custom_", StringComparison.OrdinalIgnoreCase))
        {
            var root = JsonNode.Parse(rawJson);
            RemapDonorSelfCustomAttrsInJsonNode(root, inSelfTarget: false);
            if (root != null)
                rawJson = root.ToJsonString();
        }
        var clonedAb = JsonSerializer.Deserialize<AbilityDefinition>(rawJson, jsonOpts);
        if (clonedAb == null) return null;

        clonedAb.Id = graftedId;
        if (string.Equals(clonedAb.Trigger?.Type, "TTriggerOnCardFired", StringComparison.OrdinalIgnoreCase))
            clonedAb.Trigger = new RuleNode { Type = "TTriggerOnCardFired" };

        // 防 A↔B 自充能/强触发无限死循环熔断：充能/强用类上限 6 次，普通缝合能力上限 25 次
        bool hasLoopRiskAction = rawJson.Contains("TActionCardCharge", StringComparison.OrdinalIgnoreCase)
            || rawJson.Contains("TActionCardForceUse", StringComparison.OrdinalIgnoreCase)
            || rawJson.Contains("TActionCardReload", StringComparison.OrdinalIgnoreCase);
        int safeLimit = hasLoopRiskAction ? 6 : 25;
        if (!clonedAb.Limit.HasValue || clonedAb.Limit.Value <= 0 || clonedAb.Limit.Value > safeLimit)
            clonedAb.Limit = safeLimit;

        return clonedAb;
    }

    /// <summary>灵魂缝合单一权威供体光环克隆入口（含 Custom_* 命名空间隔离）。</summary>
    public static AuraDefinition? CloneDonorAuraIsolated(AuraDefinition srcAu, string graftedAuraId)
    {
        var jsonOpts = GameDatabaseLoader.JsonOptions;
        string rawJson = JsonSerializer.Serialize(srcAu, jsonOpts);
        if (rawJson.Contains("\"Custom_", StringComparison.OrdinalIgnoreCase))
        {
            var root = JsonNode.Parse(rawJson);
            RemapDonorSelfCustomAttrsInJsonNode(root, inSelfTarget: false);
            if (root != null)
                rawJson = root.ToJsonString();
        }
        var clonedAu = JsonSerializer.Deserialize<AuraDefinition>(rawJson, jsonOpts);
        if (clonedAu == null) return null;
        clonedAu.Id = graftedAuraId;
        return clonedAu;
    }

    private static readonly HashSet<string> GraftExcludedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BuyPrice", "SellPrice", "CooldownMax", "AmmoMax", "Ammo",
        "Multicast", "Tiny", "Disabled", "Destroyed", "Freeze", "Slow", "Haste"
    };

    /// <summary>
    /// 禁忌卡牌灵魂缝合唯一权威收口原语：
    /// 1. 合法标签统一经 <see cref="CardTagContract.TryAcceptVisibleTag"/> 过滤合并（严禁写入 "Tiny" 伪标签）；
    /// 2. 供体附魔统一经 <see cref="TryApplyEnchantmentUnified"/>（Rule I）按槽位上限合入；
    /// 3. 供体主动能力重映射为宿主自身 <c>TTriggerOnCardFired</c>（附带单场熔断上限防 A↔B 自充能死循环），被动与光环一并克隆注入 <see cref="GraftedAbilities"/>/<see cref="GraftedAuras"/>；
    /// 4. 按配方计算冷却与尺寸覆盖：<c>CompactCarrier</c> 取较小尺寸与 <c>max(1000, round(minCd * 1.15))</c>；<c>DualCore</c> 全属性 100% 叠加；<c>MutantCatalyst</c> <c>Multicast +1</c>。
    /// </summary>
    public GraftedCardData ApplyGraftedSoul(
        CardTemplate donorTemplate,
        string recipeId,
        int maxEnchantSlots = 2,
        CardTier donorTier = CardTier.Bronze,
        IReadOnlyList<string>? donorEnchantments = null,
        IReadOnlyDictionary<string, double>? donorAttrSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(donorTemplate);

        string normalizedRecipe = recipeId?.Trim() switch
        {
            var r when string.Equals(r, GraftedCardData.RecipeCompactCarrier, StringComparison.OrdinalIgnoreCase) => GraftedCardData.RecipeCompactCarrier,
            var r when string.Equals(r, GraftedCardData.RecipeMutantCatalyst, StringComparison.OrdinalIgnoreCase) => GraftedCardData.RecipeMutantCatalyst,
            _ => GraftedCardData.RecipeDualCore
        };

        // 先清除旧缝合态并重建干净底表，确保多次重缝幂等不叠错
        GraftedData = null;
        GraftedAbilities.Clear();
        GraftedAuras.Clear();
        RebuildTierAndEnchantmentData();

        var clampedDonorTier = SpawnQueryEngine.ClampToSupportedTier(donorTemplate, donorTier);
        var donorProbe = new CardInstance(donorTemplate, clampedDonorTier);
        var donorAttrs = new Dictionary<string, double>(donorProbe.BaseAttributes, StringComparer.OrdinalIgnoreCase);
        if (donorAttrSnapshot != null)
        {
            foreach (var (k, v) in donorAttrSnapshot)
            {
                if (!string.IsNullOrWhiteSpace(k) && double.IsFinite(v))
                    donorAttrs[k] = v;
            }
        }

        double hostBaseCd = BaseAttributes.GetValueOrDefault("CooldownMax", 0.0);
        double donorCd = donorAttrs.GetValueOrDefault("CooldownMax", 0.0);

        var data = new GraftedCardData
        {
            DonorTemplateId = donorTemplate.Id,
            DonorTitleZh = !string.IsNullOrWhiteSpace(donorTemplate.Localization?.Title?.Text)
                ? donorTemplate.Localization!.Title!.Text!
                : donorTemplate.InternalName,
            DonorTitleEn = donorTemplate.InternalName,
            RecipeId = normalizedRecipe
        };

        // 1. 合法标签经 CardTagContract 唯一闸门合入（绝不将 "Tiny" 等伪标签写入 *Tags）
        var existingTags = new HashSet<string>(GetOfficialVisibleTags(), StringComparer.OrdinalIgnoreCase);
        if (donorTemplate.Tags != null)
        {
            for (int i = 0; i < donorTemplate.Tags.Count; i++)
            {
                string rawTag = donorTemplate.Tags[i];
                if (!CardTagContract.TryAcceptVisibleTag(rawTag))
                    continue;
                string cleanTag = rawTag.Trim();
                if (!existingTags.Contains(cleanTag))
                {
                    AddTag(cleanTag, DurationTarget.Permanent);
                    existingTags.Add(cleanTag);
                }
                if (!data.GraftedTags.Contains(cleanTag, StringComparer.OrdinalIgnoreCase))
                    data.GraftedTags.Add(cleanTag);
            }
        }

        // 2. 供体附魔严格走 TryApplyEnchantmentUnified（Rule I）
        int safeMaxEnchantSlots = Math.Clamp(maxEnchantSlots, 1, UnlimitedEnchantmentSlots);
        if (donorEnchantments != null)
        {
            for (int i = 0; i < donorEnchantments.Count; i++)
            {
                string rawEnch = donorEnchantments[i];
                if (string.IsNullOrWhiteSpace(rawEnch)) continue;
                string cleanEnch = rawEnch.Trim();
                var res = TryApplyEnchantmentUnified(cleanEnch, DurationTarget.Permanent, safeMaxEnchantSlots, preventOverride: false);
                if (res.Applied
                    && !string.Equals(cleanEnch, "Tiny", StringComparison.OrdinalIgnoreCase)
                    && !data.GraftedEnchantments.Contains(cleanEnch, StringComparer.OrdinalIgnoreCase))
                {
                    data.GraftedEnchantments.Add(cleanEnch);
                }
            }
        }

        // 3. 配方专属尺寸、冷却、多重施放与数值倍率结算
        double attrScale = normalizedRecipe == GraftedCardData.RecipeDualCore ? 1.0 : 0.75;
        if (normalizedRecipe == GraftedCardData.RecipeCompactCarrier)
        {
            CardSize smaller = EffectiveSize.SlotCount() <= donorTemplate.CardSize.SlotCount()
                ? EffectiveSize
                : donorTemplate.CardSize;
            SizeOverride = smaller;

            double minCd = (hostBaseCd > 0 && donorCd > 0)
                ? Math.Min(hostBaseCd, donorCd)
                : Math.Max(hostBaseCd, donorCd);
            if (minCd > 0)
            {
                double targetCd = Math.Max(1000.0, Math.Round(minCd * 1.15));
                double cdDelta = targetCd - hostBaseCd;
                if (Math.Abs(cdDelta) >= 1e-6)
                    data.GraftedAttrBonuses["CooldownMax"] = cdDelta;
            }
        }
        else
        {
            if (hostBaseCd <= 0 && donorCd > 0)
                data.GraftedAttrBonuses["CooldownMax"] = Math.Max(1000.0, donorCd);

            if (normalizedRecipe == GraftedCardData.RecipeMutantCatalyst)
                data.GraftedAttrBonuses["Multicast"] = 1.0;
        }

        foreach (var (attrKey, attrVal) in donorAttrs)
        {
            if (string.IsNullOrWhiteSpace(attrKey)
                || GraftExcludedAttributes.Contains(attrKey)
                || !double.IsFinite(attrVal))
                continue;

            // #6843 根治：供体 Custom_* 属性（如机器人工厂 Custom_0=1）完整写入独立隔离命名空间 Graft_Custom_*
            // （保持供体真实数值不做 0.75 缩放，与 ServerModHost 缝合文案 100% 一致，彻底隔离宿主 Custom_* 防串读/串写）。
            if (attrKey.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
            {
                data.GraftedAttrBonuses[RemapDonorSelfCustomAttrName(attrKey)] = attrVal;
                continue;
            }

            bool isOutputAttr = IsOutputMagnitudeAttribute(attrKey);
            if (Math.Abs(attrVal) < 1e-9)
            {
                // #6288 根治：保留供体声明的 0 值输出属性键（影响全库 169 张含 0 值输出属性的供体卡，如 Dragon Whelp 的 BurnApplyAmount=0）
                if (isOutputAttr)
                    data.GraftedAttrBonuses.TryAdd(attrKey, 0.0);
                continue;
            }

            // #6417 根治：部分供体（如 Private Hot Springs 半血全场冻结被动）带有 FreezeTargets=20 等“全场哨兵值”，
            // 若直接累加到宿主的单次触发目标数（如 Freezer 的 FreezeTargets=1~2）会导致每次普攻冻结 22 件物品失真；
            // 对 *Targets 属性，若供体值为 >=10 的全场哨兵且宿主自身已有正目标数，跳过叠加（不污染宿主常规目标数）。
            if (attrKey.EndsWith("Targets", StringComparison.OrdinalIgnoreCase)
                && attrVal >= 10.0
                && GetAttribute(attrKey) > 0.0)
                continue;

            double scaled = Math.Abs(attrScale - 1.0) < 1e-9
                ? attrVal
                : (Math.Abs(attrVal) >= 1.0 ? Math.Round(attrVal * attrScale) : Math.Round(attrVal * attrScale, 3));
            if (Math.Abs(scaled) >= 1e-9)
                data.GraftedAttrBonuses[attrKey] = data.GraftedAttrBonuses.GetValueOrDefault(attrKey, 0.0) + scaled;
            else if (isOutputAttr)
                data.GraftedAttrBonuses.TryAdd(attrKey, 0.0);
        }

        // 4. 克隆并重映射供体主/被动能力与光环（统一走隔离命名空间克隆入口 + 单场熔断上限防 A↔B 自充能死循环）
        for (int ai = 0; ai < donorProbe.ActiveAbilities.Count; ai++)
        {
            var srcAb = donorProbe.ActiveAbilities[ai];
            string graftedId = $"graft_{donorTemplate.Id}_{srcAb.Id}_{ai}";
            var clonedAb = CloneDonorAbilityIsolated(srcAb, graftedId);
            if (clonedAb == null) continue;

            if (string.Equals(clonedAb.Trigger?.Type, "TTriggerOnCardFired", StringComparison.OrdinalIgnoreCase))
                data.GraftedActiveAbilityIds.Add(graftedId);
            else
                data.GraftedPassiveAbilityIds.Add(graftedId);

            GraftedAbilities.Add(clonedAb);
        }

        for (int aui = 0; aui < donorProbe.ActiveAuras.Count; aui++)
        {
            var srcAu = donorProbe.ActiveAuras[aui];
            string graftedAuraId = $"graft_aura_{donorTemplate.Id}_{srcAu.Id}_{aui}";
            var clonedAu = CloneDonorAuraIsolated(srcAu, graftedAuraId);
            if (clonedAu == null) continue;
            GraftedAuras.Add(clonedAu);
            data.GraftedAuraIds.Add(graftedAuraId);
        }

        string recipeLabelZh = normalizedRecipe switch
        {
            GraftedCardData.RecipeCompactCarrier => "压缩载体",
            GraftedCardData.RecipeMutantCatalyst => "异变催化",
            _ => "双核共鸣"
        };
        data.GraftedSummaryZh = $"灵魂缝合〔{recipeLabelZh}〕← {data.DonorTitleZh}";

        GraftedData = data;
        RebuildTierAndEnchantmentData();
        RefillAmmoToMax();
        MarkAttributeDirty();
        return data;
    }

    private void CopyGraftedStateTo(CardInstance target)
    {
        target.GraftedData = GraftedData?.Clone();
        target.GraftedAbilities.Clear();
        for (int i = 0; i < GraftedAbilities.Count; i++)
            target.GraftedAbilities.Add(GraftedAbilities[i]);
        target.GraftedAuras.Clear();
        for (int i = 0; i < GraftedAuras.Count; i++)
            target.GraftedAuras.Add(GraftedAuras[i]);
    }

    public double GetPermanentAttributeBase(string attr) => GetPermanentAttributeBase(attr, AttachedStandardPrices);

    /// <summary>
    /// 仅返回模板基础值（含标准买卖价回退）与永久加法层之和，不含 Hour/Day/Combat/Aura 临时与光环层。
    /// 供局外盘面快照（BoardSnapshotMapper 等）与永久冷却护栏使用，确保与 BoardValidator 往返 100% 无损。
    /// </summary>
    public double GetPermanentAttributeBase(string attr, StandardPricesSettings? prices)
    {
        if (string.IsNullOrEmpty(attr)) return 0;
        double attrCap = GetCardAttributeCap(attr);
        if ((attr.Equals("SellPrice", StringComparison.OrdinalIgnoreCase)
             || attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase))
            && !BaseAttributes.ContainsKey(attr)
            && Template.Type is "Item" or "Skill")
        {
            var effectivePrices = prices ?? AttachedStandardPrices ?? DefaultStandardPrices;
            bool isBuy = attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase);
            double basePrice = Template.Type == "Skill"
                ? (isBuy ? effectivePrices.GetSkillBuyPrice(Tier) : effectivePrices.GetSkillSellPrice(Tier))
                : (isBuy ? effectivePrices.GetItemBuyPrice(Template.CardSize, Tier) : effectivePrices.GetItemSellPrice(Template.CardSize, Tier));
            return SafeMath.ClampFinite(basePrice + PermanentAdd.GetValueOrDefault(attr, 0), -attrCap, attrCap, 0.0);
        }
        var baseVal = BaseAttributes.GetValueOrDefault(attr, 0);
        return SafeMath.ClampFinite(baseVal + PermanentAdd.GetValueOrDefault(attr, 0), -attrCap, attrCap, 0.0);
    }

    public double GetAttributeUnscaled(string attr) => GetAttributeUnscaled(attr, AttachedStandardPrices);

    /// <summary>
    /// 对齐官方 ICard.GetUnscaledAttributeValue 语义：返回卡牌当前未乘以倍率缩放层（AdditiveMult / PureMult 与冷却/节奏百分比缩减）的加法净值
    /// （Base + PermanentAdd + HourAdd + DayAdd + CombatAdd + AuraAdd）。
    /// 供 TReferenceValueCardAttributeUnscaled 翻倍/百分比增减规则使用，使 (sum + k * unscaled) * M == (1 + k) * (sum * M) 严格成立：
    /// 既正确计入战中累加、临时层与平加光环（如 Cheese Wheel / Atlas Stone / Bottled Explosion / Runic Blade / Fruit Press / Torch / Momma-Saur / Spotlight / Drag Racer / Amp / Double Down / Caustic Solvent / Billboard / Sunderer），
    /// 又绝不重复放大光环或战中乘区（如 Shielded ×2 / Big Guns ×2 / Golden ×2 / Dragon Heart ×2）。
    /// </summary>
    public double GetAttributeUnscaled(string attr, StandardPricesSettings? prices)
    {
        if (string.IsNullOrEmpty(attr)) return 0;

        char c0 = attr[0];
        if (c0 is 'A' or 'a')
        {
            if (attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
                return CurrentAmmo;
        }
        else if (c0 is 'C' or 'c')
        {
            if (attr.Equals("Counter", StringComparison.OrdinalIgnoreCase))
                return Math.Clamp(TimesFiredThisFight, 0, SafeMath.CardAttributeCap);
            if (attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase))
            {
                double cdMax = GetAttributeUnscaled("CooldownMax", prices);
                if (cdMax <= 0) return 0;
                return (CombatSourceCard != null || CooldownProgressMs > 0)
                    ? Math.Max(0.0, cdMax - CooldownProgressMs)
                    : cdMax;
            }
        }
        else if (c0 is 'Q' or 'q')
        {
            if (attr.StartsWith("Quest_", StringComparison.OrdinalIgnoreCase))
            {
                bool hasExplicitAttr = BaseAttributes.ContainsKey(attr)
                    || PermanentAdd.ContainsKey(attr)
                    || HourAdd.ContainsKey(attr)
                    || DayAdd.ContainsKey(attr)
                    || CombatAdd.ContainsKey(attr)
                    || AuraAdd.ContainsKey(attr);
                if (!hasExplicitAttr && HasQuestProgress(attr))
                    return SafeMath.ClampFinite(GetQuestProgress(attr), 0.0, SafeMath.CardAttributeCapDouble, 0.0);
            }
        }
        else if (c0 is 'T' or 't')
        {
            if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            {
                double rawTiny = Math.Max(0.0, GetAdditiveSumAllLayers("Tiny", prices));
                if (rawTiny > 0) return rawTiny;
                return HasExplicitTag("Tiny") ? 1.0 : 0.0;
            }
        }
        else if (c0 is 'F' or 'f')
        {
            if (attr.Equals("Flying", StringComparison.OrdinalIgnoreCase))
            {
                double rawFly = GetAdditiveSumAllLayers("Flying", prices);
                if (IsFlying)
                    return Math.Max(1.0, 1.0 + rawFly);
                return Math.Max(0.0, rawFly);
            }
            if (attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase))
                return FreezeMs > 0 ? FreezeMs : Math.Max(0.0, GetAdditiveSumAllLayers("Freeze", prices));
        }
        else if (c0 is 'H' or 'h')
        {
            if (attr.Equals("Haste", StringComparison.OrdinalIgnoreCase))
                return HasteMs > 0 ? HasteMs : Math.Max(0.0, GetAdditiveSumAllLayers("Haste", prices));
        }
        else if (c0 is 'S' or 's')
        {
            if (attr.Equals("Slow", StringComparison.OrdinalIgnoreCase))
                return SlowMs > 0 ? SlowMs : Math.Max(0.0, GetAdditiveSumAllLayers("Slow", prices));
        }

        double sum = GetAdditiveSumAllLayers(attr, prices);
        bool allowNegative = AllowsNegativeCardAttribute(attr);
        double attrCap = GetCardAttributeCap(attr);
        double attrMin = allowNegative ? -attrCap : 0.0;
        if (!double.IsFinite(sum))
            sum = SafeMath.ClampFinite(sum, attrMin, attrCap, 0.0);

        if (c0 is 'H' or 'h' && Heated && sum <= 0 && attr.Equals("Heated", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (c0 is 'C' or 'c' && Chilled && sum <= 0 && attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase))
            return 1;

        if (!allowNegative && sum < 0)
            return 0;

        return SafeMath.ClampFinite(sum, attrMin, attrCap, 0.0);
    }

    private double GetAdditiveSumAllLayers(string attr, StandardPricesSettings? prices = null)
    {
        double sum = GetEffectiveBaseAttribute(attr, prices);
        if (PermanentAdd.Count > 0 && PermanentAdd.TryGetValue(attr, out var pa)) sum += pa;
        if (HourAdd.Count > 0 && HourAdd.TryGetValue(attr, out var ha)) sum += ha;
        if (DayAdd.Count > 0 && DayAdd.TryGetValue(attr, out var da)) sum += da;
        if (CombatAdd.Count > 0 && CombatAdd.TryGetValue(attr, out var ca)) sum += ca;
        if (AuraAdd.Count > 0 && AuraAdd.TryGetValue(attr, out var aa)) sum += aa;
        return sum;
    }

    /// <summary>P0-02：判断卡牌是否在基础/附魔/任意修饰层中显式声明了该属性键。</summary>
    public bool HasDeclaredAttributeKey(string attr)
    {
        if (string.IsNullOrEmpty(attr)) return false;
        return (BaseAttributes.Count > 0 && BaseAttributes.ContainsKey(attr))
            || (EnchantmentBaseAttributes.Count > 0 && EnchantmentBaseAttributes.ContainsKey(attr))
            || (PermanentAdd.Count > 0 && PermanentAdd.ContainsKey(attr))
            || (PermanentMult.Count > 0 && PermanentMult.ContainsKey(attr))
            || (PermanentAdditiveMult.Count > 0 && PermanentAdditiveMult.ContainsKey(attr))
            || (HourAdd.Count > 0 && HourAdd.ContainsKey(attr))
            || (HourMult.Count > 0 && HourMult.ContainsKey(attr))
            || (HourAdditiveMult.Count > 0 && HourAdditiveMult.ContainsKey(attr))
            || (DayAdd.Count > 0 && DayAdd.ContainsKey(attr))
            || (DayMult.Count > 0 && DayMult.ContainsKey(attr))
            || (DayAdditiveMult.Count > 0 && DayAdditiveMult.ContainsKey(attr))
            || (CombatAdd.Count > 0 && CombatAdd.ContainsKey(attr))
            || (CombatMult.Count > 0 && CombatMult.ContainsKey(attr))
            || (CombatAdditiveMult.Count > 0 && CombatAdditiveMult.ContainsKey(attr))
            || (CombatZeroMultCount.Count > 0 && CombatZeroMultCount.ContainsKey(attr))
            || (AuraAdd.Count > 0 && AuraAdd.ContainsKey(attr))
            || (AuraMult.Count > 0 && AuraMult.ContainsKey(attr))
            || (AuraAdditiveMult.Count > 0 && AuraAdditiveMult.ContainsKey(attr));
    }

    /// <summary>P0-02：对齐官方 ICard.GetAttributeValue(ECardAttributeType).HasValue 的通用存在性判定。</summary>
    public bool HasAttribute(string attr)
    {
        if (string.IsNullOrEmpty(attr)) return false;

        if (attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase))
            return HasDeclaredAttributeKey("CooldownMax") && GetAttribute("CooldownMax") > 0;
        if (attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
            return BaseAttributes.ContainsKey("Ammo")
                || BaseAttributes.ContainsKey("AmmoMax")
                || EffectiveAmmoMax > 0
                || CurrentAmmo > 0;
        if (attr.Equals("SellPrice", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase))
            return Template.Type is "Item" or "Skill" || HasDeclaredAttributeKey(attr);
        if (attr.Equals("Multicast", StringComparison.OrdinalIgnoreCase))
            return HasDeclaredAttributeKey("Multicast")
                || (string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase)
                    && BaseAttributes.GetValueOrDefault("CooldownMax", 0) > 0);
        // Flying / Heated / Chilled / Tiny / Lifesteal 为全卡默认 0 的状态位属性（全库 133+ 处 == 0 规则直查未声明的普通卡）
        if (attr.Equals("Flying", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Heated", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Lifesteal", StringComparison.OrdinalIgnoreCase))
            return true;
        if (attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase))
            return FreezeMs > 0 || HasDeclaredAttributeKey("Freeze");
        if (attr.Equals("Slow", StringComparison.OrdinalIgnoreCase))
            return SlowMs > 0 || HasDeclaredAttributeKey("Slow");
        if (attr.Equals("Haste", StringComparison.OrdinalIgnoreCase))
            return HasteMs > 0 || HasDeclaredAttributeKey("Haste");
        if (attr.StartsWith("Quest_", StringComparison.OrdinalIgnoreCase))
            return HasQuestProgress(attr) || HasDeclaredAttributeKey(attr);
        if (attr.Equals("Counter", StringComparison.OrdinalIgnoreCase))
            return TimesFiredThisFight > 0 || HasDeclaredAttributeKey("Counter");

        return HasDeclaredAttributeKey(attr);
    }

    /// <summary>D1-P1-17：判断指定卡牌属性是否合法允许负值（Custom_* / Graft_Custom_*、*Reduction、*Modifier、*Offset、*Crit）。</summary>
    public static bool AllowsNegativeCardAttribute(string attr)
    {
        if (string.IsNullOrEmpty(attr)) return false;
        if (IsCustomParamAttribute(attr)) return true;
        if (attr.EndsWith("Reduction", StringComparison.OrdinalIgnoreCase)) return true;
        if (attr.EndsWith("Modifier", StringComparison.OrdinalIgnoreCase)) return true;
        if (attr.EndsWith("Offset", StringComparison.OrdinalIgnoreCase)) return true;
        if (attr.Equals("DamageCrit", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("ShieldCrit", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("HealCrit", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("BurnCrit", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PoisonCrit", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("RegenCrit", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("JoyCrit", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// 判断指定卡牌属性是否豁免官方 999,999 卡面数值上限（冷却/毫秒时长状态/百分比抗性/弹药/连发/飞行等结构与状态属性沿用 DefaultCombatMax 防溢出）。
    /// </summary>
    public static bool IsExemptFromCardAttributeCap(string? attr)
    {
        if (string.IsNullOrEmpty(attr)) return false;
        return attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PercentCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Flying", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Heated", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("DestroyImmunity", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Multicast", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Haste", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("FreezeAmount", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("HasteAmount", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("SlowAmount", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("ChargeAmount", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PercentChargeReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PercentHasteReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PercentSlowReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PercentFreezeReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("TempoCost", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("FlatTempoCostReduction", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("PercentTempoCostReduction", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 返回指定卡牌属性的面板数值封顶上限：
    /// 常规卡面数值属性统一对齐官方上限 <see cref="SafeMath.CardAttributeCap"/>（999,999）；
    /// 结构/时间/毫秒状态类属性，以及非物品/非技能（或原生配置超 999,999 占位高价，如 EventEncounter 9,999,999 探险门票）的 BuyPrice 沿用 <see cref="SafeMath.DefaultCombatMax"/>。
    /// </summary>
    public double GetCardAttributeCap(string? attr)
    {
        if (IsExemptFromCardAttributeCap(attr))
            return SafeMath.DefaultCombatMax;

        if (!string.IsNullOrEmpty(attr) && attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase))
        {
            if (Template.Type is not ("Item" or "Skill"))
                return SafeMath.DefaultCombatMax;
            if (BaseAttributes.TryGetValue("BuyPrice", out double baseBuy) && baseBuy > SafeMath.CardAttributeCapDouble)
                return SafeMath.DefaultCombatMax;
        }

        return SafeMath.CardAttributeCapDouble;
    }

    private double ResolveDefaultCooldownFloorMs(string attr)
    {
        if (AuraMinCooldownFloorMs.HasValue
            && (attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)))
        {
            return Math.Clamp(AuraMinCooldownFloorMs.Value, GameDefaults.AbsoluteMinCooldownFloorMs, GameDefaults.OfficialMinCooldownFloorMs);
        }
        return GameDefaults.OfficialMinCooldownFloorMs;
    }

    public double GetAttribute(string attr) => GetAttributeWithCooldownFloor(attr, ResolveDefaultCooldownFloorMs(attr), AttachedStandardPrices);

    public double GetAttribute(string attr, StandardPricesSettings? prices)
        => GetAttributeWithCooldownFloor(attr, ResolveDefaultCooldownFloorMs(attr), prices);

    /// <summary>
    /// D1-P1-16：允许调用方传入自定义冷却下限（默认 1000ms，战斗模拟支持 200..1000ms 词条动态下限而不被提前硬钳）。
    /// </summary>
    public double GetAttributeWithCooldownFloor(string attr, double minCooldownFloorMs = GameDefaults.OfficialMinCooldownFloorMs, StandardPricesSettings? prices = null)
    {
        if (string.IsNullOrEmpty(attr)) return 0;

        // 按首字符快速分派高频实时属性，跳过常规属性（Damage/Shield/Burn/Poison 等）的多余字符串比较
        char c0 = attr[0];
        if (c0 is 'A' or 'a')
        {
            if (attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
                return CurrentAmmo;
        }
        else if (c0 is 'C' or 'c')
        {
            if (attr.Equals("Counter", StringComparison.OrdinalIgnoreCase))
                return Math.Clamp(TimesFiredThisFight, 0, SafeMath.CardAttributeCap);
            // D1-P2-07：支持 "Cooldown" 别名返回剩余冷却毫秒（战中实时剩余，战外未计时回退 CooldownMax）
            if (attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase))
            {
                double cdMax = GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs, prices);
                if (cdMax <= 0) return 0;
                return (CombatSourceCard != null || CooldownProgressMs > 0)
                    ? Math.Max(0.0, cdMax - CooldownProgressMs)
                    : cdMax;
            }
        }
        else if (c0 is 'Q' or 'q')
        {
            // 修复 P2-19：规则公式直接查询 Quest_X 属性时，若各属性层无显式声明值则回退读取 QuestProgress 实时进度
            if (attr.StartsWith("Quest_", StringComparison.OrdinalIgnoreCase))
            {
                bool hasExplicitAttr = BaseAttributes.ContainsKey(attr)
                    || PermanentAdd.ContainsKey(attr)
                    || HourAdd.ContainsKey(attr)
                    || DayAdd.ContainsKey(attr)
                    || CombatAdd.ContainsKey(attr)
                    || AuraAdd.ContainsKey(attr);
                if (!hasExplicitAttr && HasQuestProgress(attr))
                    return SafeMath.ClampFinite(GetQuestProgress(attr), 0.0, SafeMath.CardAttributeCapDouble, 0.0);
            }
        }
        else if (c0 is 'T' or 't')
        {
            if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            {
                var scalar = Math.Max(0, GetRawScalar("Tiny"));
                if (scalar > 0) return scalar;
                return HasExplicitTag("Tiny") ? 1.0 : 0.0;
            }
        }
        else if (c0 is 'F' or 'f')
        {
            if (attr.Equals("Flying", StringComparison.OrdinalIgnoreCase))
            {
                double rawFly = GetRawScalar("Flying");
                if (IsFlying)
                    return Math.Max(1.0, 1.0 + rawFly);
                return Math.Max(0, rawFly);
            }
            if (attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase))
                return FreezeMs > 0 ? FreezeMs : Math.Max(0, GetRawScalar("Freeze"));
        }
        else if (c0 is 'H' or 'h')
        {
            if (attr.Equals("Haste", StringComparison.OrdinalIgnoreCase))
                return HasteMs > 0 ? HasteMs : Math.Max(0, GetRawScalar("Haste"));
        }
        else if (c0 is 'S' or 's')
        {
            if (attr.Equals("Slow", StringComparison.OrdinalIgnoreCase))
                return SlowMs > 0 ? SlowMs : Math.Max(0, GetRawScalar("Slow"));
        }

        double baseVal = GetEffectiveBaseAttribute(attr, prices);

        var sum = baseVal;
        if (PermanentAdd.Count > 0 && PermanentAdd.TryGetValue(attr, out var pa)) sum += pa;
        if (HourAdd.Count > 0 && HourAdd.TryGetValue(attr, out var ha)) sum += ha;
        if (DayAdd.Count > 0 && DayAdd.TryGetValue(attr, out var da)) sum += da;
        if (CombatAdd.Count > 0 && CombatAdd.TryGetValue(attr, out var ca)) sum += ca;
        if (AuraAdd.Count > 0 && AuraAdd.TryGetValue(attr, out var aa)) sum += aa;

        // D1-P1-07：严格分离加法乘区 (*AdditiveMult) 与纯乘区 (*Mult)，叠加顺序为 sum * Math.Max(0, 1 + sumAddMult) * prodPureMult
        double totalAdditiveMult = 0.0;
        if (PermanentAdditiveMult.Count > 0 && PermanentAdditiveMult.TryGetValue(attr, out var pam)) totalAdditiveMult += pam;
        if (HourAdditiveMult.Count > 0 && HourAdditiveMult.TryGetValue(attr, out var ham)) totalAdditiveMult += ham;
        if (DayAdditiveMult.Count > 0 && DayAdditiveMult.TryGetValue(attr, out var dam)) totalAdditiveMult += dam;
        if (CombatAdditiveMult.Count > 0 && CombatAdditiveMult.TryGetValue(attr, out var cam)) totalAdditiveMult += cam;
        if (AuraAdditiveMult.Count > 0 && AuraAdditiveMult.TryGetValue(attr, out var aam)) totalAdditiveMult += aam;
        double additiveFactor = Math.Max(0.0, 1.0 + totalAdditiveMult);

        double totalPureMult = 1.0;
        if (CombatZeroMultCount.Count > 0 && CombatZeroMultCount.GetValueOrDefault(attr, 0) > 0)
        {
            totalPureMult = 0.0;
        }
        else
        {
            if (PermanentMult.Count > 0 && PermanentMult.TryGetValue(attr, out var pm)) totalPureMult *= pm;
            if (HourMult.Count > 0 && HourMult.TryGetValue(attr, out var hm)) totalPureMult *= hm;
            if (DayMult.Count > 0 && DayMult.TryGetValue(attr, out var dm)) totalPureMult *= dm;
            if (CombatMult.Count > 0 && CombatMult.TryGetValue(attr, out var cm)) totalPureMult *= cm;
            if (AuraMult.Count > 0 && AuraMult.TryGetValue(attr, out var am)) totalPureMult *= am;
        }

        bool allowNegative = AllowsNegativeCardAttribute(attr);
        double attrCap = GetCardAttributeCap(attr);
        double attrMin = allowNegative ? -attrCap : 0.0;
        var value = sum * additiveFactor * totalPureMult;
        if (!double.IsFinite(value))
            value = SafeMath.ClampFinite(value, attrMin, attrCap, 0.0);

        if (c0 is 'H' or 'h' && Heated && value <= 0 && attr.Equals("Heated", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (c0 is 'C' or 'c')
        {
            if (Chilled && value <= 0 && attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (value > 0 && attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase))
            {
                var flatRed = SafeMath.ClampFinite(GetAttributeRaw("FlatCooldownReduction"), -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                // 对齐官方冷却下限：取消旧版 90%（最多降到原物品 10%）人为截断，允许百分比减免达到 100% 并统一由 floorMs（默认 1000ms）钳底；
                // 同时先对 (value - flatRed) 钳非负，防止超额平减与高百分比减免产生双负反转（且不截断底层原始属性层，保留超额减 CD 抵消敌方减益能力）。
                var pctRed = SafeMath.ClampFinite(GetAttributeRaw("PercentCooldownReduction"), -200.0, 100.0, 0.0);
                // 显式 0.0 仅用于内部无下限预探测（供 CombatSimulator.ComputeEffectiveCardCooldownMaxMs 叠加模式 CDR 后统一钳底）；
                // 负数哨兵（如 -1）与非有限数（NaN/Infinity）一律安全回退官方 1000ms，杜绝静默取消冷却下限。
                double floorMs = (!double.IsFinite(minCooldownFloorMs) || minCooldownFloorMs < 0.0)
                    ? GameDefaults.OfficialMinCooldownFloorMs
                    : SafeMath.ClampFinite(minCooldownFloorMs, 0.0, SafeMath.DefaultCombatMax, GameDefaults.OfficialMinCooldownFloorMs);
                double afterFlat = Math.Max(0.0, value - flatRed);
                // P1-04：使用整数百分比缩放并 Math.Round 舍入至整数毫秒，根除 5001ms / 4001ms 1ms 浮点精度毛刺
                double scaledCooldownMs = Math.Round(afterFlat * (100.0 - pctRed) / 100.0, MidpointRounding.AwayFromZero);
                if (AuraPostScaleCooldownMultiplier > 0.0 && AuraPostScaleCooldownMultiplier < 1.0 - 1e-9)
                    scaledCooldownMs = Math.Round(scaledCooldownMs * AuraPostScaleCooldownMultiplier, MidpointRounding.AwayFromZero);
                value = SafeMath.ClampFinite(scaledCooldownMs, floorMs, SafeMath.DefaultCombatMax, floorMs);
            }
        }
        else if (c0 is 'T' or 't' && value > 0 && attr.Equals("TempoCost", StringComparison.OrdinalIgnoreCase))
        {
            // 对齐 CooldownMax 减免公式，应用平摊与百分比节奏消耗减免（如 Death Metal Drum Kit 的闪亮附魔）
            var flatRed = SafeMath.ClampFinite(GetAttributeRaw("FlatTempoCostReduction"), -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
            var pctRed = SafeMath.ClampFinite(GetAttributeRaw("PercentTempoCostReduction"), -200.0, 100.0, 0.0);
            value = SafeMath.ClampFinite(Math.Round((value - flatRed) * (1.0 - pctRed / 100.0)), 0.0, SafeMath.DefaultCombatMax, 0.0);
        }

        if (!allowNegative && (!double.IsFinite(value) || value < 0))
            return 0;

        return SafeMath.ClampFinite(value, attrMin, attrCap, 0.0);
    }

    /// <summary>
    /// 计算属性的纯基线值（由 GetAttribute 与 GetAttributeRaw / ModifyAttribute("Set") 共享，严格不依赖修改层，确保 Add/Set/Multiply 幂等）。
    /// </summary>
    private double GetEffectiveBaseAttribute(string attr, StandardPricesSettings? prices = null)
    {
        if (BaseAttributes.Count > 0 && BaseAttributes.TryGetValue(attr, out var bv))
            return bv;

        char c0 = attr[0];
        if (c0 is 'S' or 's'
            && attr.Equals("SellPrice", StringComparison.OrdinalIgnoreCase)
            && Template.Type is "Item" or "Skill")
        {
            var effectivePrices = prices ?? AttachedStandardPrices ?? DefaultStandardPrices;
            return Template.Type == "Skill"
                ? effectivePrices.GetSkillSellPrice(Tier)
                : effectivePrices.GetItemSellPrice(Template.CardSize, Tier);
        }

        if (c0 is 'B' or 'b'
            && attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase)
            && Template.Type is "Item" or "Skill")
        {
            var effectivePrices = prices ?? AttachedStandardPrices ?? DefaultStandardPrices;
            return Template.Type == "Skill"
                ? effectivePrices.GetSkillBuyPrice(Tier)
                : effectivePrices.GetItemBuyPrice(Template.CardSize, Tier);
        }

        if (c0 is 'M' or 'm'
            && attr.Equals("Multicast", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && BaseAttributes.GetValueOrDefault("CooldownMax", 0) > 0)
        {
            // 主动冷却物品（含未显式写 Multicast:1 的 53+ 张原版卡与自定义卡）隐含基础施放次数恒为 1
            return 1.0;
        }

        return 0;
    }

    private double GetRawScalar(string attr) => GetAttributeRaw(attr);

    /// <summary>
    /// 返回各属性层（Base/Permanent/Hour/Day/Combat/Aura 含乘区）对 "Flying" 的原始叠加值（不含运行时 IsFlying 布尔位），
    /// 供同程序集 AbilityExecutor 在停飞时计算战斗层抵消偏移。
    /// </summary>
    internal double GetFlyingLayerSum() => GetAttributeRaw("Flying");

    private double GetAttributeRaw(string attr)
    {
        double sum = GetEffectiveBaseAttribute(attr);
        if (PermanentAdd.Count > 0 && PermanentAdd.TryGetValue(attr, out var pa)) sum += pa;
        if (HourAdd.Count > 0 && HourAdd.TryGetValue(attr, out var ha)) sum += ha;
        if (DayAdd.Count > 0 && DayAdd.TryGetValue(attr, out var da)) sum += da;
        if (CombatAdd.Count > 0 && CombatAdd.TryGetValue(attr, out var ca)) sum += ca;
        if (AuraAdd.Count > 0 && AuraAdd.TryGetValue(attr, out var aa)) sum += aa;

        double totalAdditiveMult = 0.0;
        if (PermanentAdditiveMult.Count > 0 && PermanentAdditiveMult.TryGetValue(attr, out var pam)) totalAdditiveMult += pam;
        if (HourAdditiveMult.Count > 0 && HourAdditiveMult.TryGetValue(attr, out var ham)) totalAdditiveMult += ham;
        if (DayAdditiveMult.Count > 0 && DayAdditiveMult.TryGetValue(attr, out var dam)) totalAdditiveMult += dam;
        if (CombatAdditiveMult.Count > 0 && CombatAdditiveMult.TryGetValue(attr, out var cam)) totalAdditiveMult += cam;
        if (AuraAdditiveMult.Count > 0 && AuraAdditiveMult.TryGetValue(attr, out var aam)) totalAdditiveMult += aam;
        double additiveFactor = Math.Max(0.0, 1.0 + totalAdditiveMult);

        double totalPureMult = 1.0;
        if (CombatZeroMultCount.Count > 0 && CombatZeroMultCount.GetValueOrDefault(attr, 0) > 0)
        {
            totalPureMult = 0.0;
        }
        else
        {
            if (PermanentMult.Count > 0 && PermanentMult.TryGetValue(attr, out var pm)) totalPureMult *= pm;
            if (HourMult.Count > 0 && HourMult.TryGetValue(attr, out var hm)) totalPureMult *= hm;
            if (DayMult.Count > 0 && DayMult.TryGetValue(attr, out var dm)) totalPureMult *= dm;
            if (CombatMult.Count > 0 && CombatMult.TryGetValue(attr, out var cm)) totalPureMult *= cm;
            if (AuraMult.Count > 0 && AuraMult.TryGetValue(attr, out var am)) totalPureMult *= am;
        }

        double attrCap = GetCardAttributeCap(attr);
        return SafeMath.ClampFinite(sum * additiveFactor * totalPureMult, -attrCap, attrCap, 0.0);
    }

    /// <summary>
    /// D1-P1-17 / D1-P1-08：严格按持久层边界汇总不高于 <paramref name="maxLayer"/> 的加法净值，
    /// 绝对排除瞬态 AuraAdd/AuraMult 与比目标持久层更短生命周期的临时层，杜绝光环反向烘焙。
    /// </summary>
    private double GetAdditiveSumUpToLayerWithoutAura(string attr, DurationTarget maxLayer)
    {
        double sum = GetEffectiveBaseAttribute(attr, AttachedStandardPrices);
        if (PermanentAdd.Count > 0 && PermanentAdd.TryGetValue(attr, out var pa)) sum += pa;
        if (maxLayer == DurationTarget.Permanent) return sum;
        if (DayAdd.Count > 0 && DayAdd.TryGetValue(attr, out var da)) sum += da;
        if (maxLayer == DurationTarget.Day) return sum;
        if (HourAdd.Count > 0 && HourAdd.TryGetValue(attr, out var ha)) sum += ha;
        if (maxLayer == DurationTarget.Hour) return sum;
        if (CombatAdd.Count > 0 && CombatAdd.TryGetValue(attr, out var ca)) sum += ca;
        return sum;
    }

    public void ModifyAttribute(string attr, string operation, double value, bool permanent)
        => ModifyAttribute(attr, operation, value, permanent ? DurationTarget.Permanent : DurationTarget.Combat, clampNonNegativeSubtract: true);

    public void ModifyAttribute(string attr, string operation, double value, DurationTarget target)
        => ModifyAttribute(attr, operation, value, target, clampNonNegativeSubtract: true);

    public void ModifyAttribute(string attr, string operation, double value, DurationTarget target, bool clampNonNegativeSubtract)
    {
        AttributeVersion++;
        NonAuraVersion++;
        if (attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
        {
            var ammoMax = EffectiveAmmoMax;
            CurrentAmmo = Math.Clamp(SafeMath.ToSafeInt(ApplyScalar(CurrentAmmo, operation, value), 0, Math.Max(0, ammoMax)), 0, ammoMax);
            return;
        }

        // Freeze / Slow / Haste 直接作用于实时毫秒字段（并清除残留层防止解控失效或负值干扰）
        if (attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Haste", StringComparison.OrdinalIgnoreCase))
        {
            int curMs = attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase) ? FreezeMs
                      : attr.Equals("Slow", StringComparison.OrdinalIgnoreCase) ? SlowMs
                      : HasteMs;
            int nextMs = SafeMath.ToSafeInt(ApplyScalar(curMs, operation, value), 0, SafeMath.DefaultCombatMax);
            if (attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase)) FreezeMs = nextMs;
            else if (attr.Equals("Slow", StringComparison.OrdinalIgnoreCase)) SlowMs = nextMs;
            else HasteMs = nextMs;

            CombatAdd.Remove(attr);
            CombatMult.Remove(attr);
            CombatAdditiveMult.Remove(attr);
            CombatZeroMultCount.Remove(attr);
            _combatBaseAdd.Remove(attr);
            _combatBaseMult.Remove(attr);
            _combatBaseAdditiveMult.Remove(attr);
            _combatBaseZeroMultCount.Remove(attr);
            if (nextMs <= 0)
            {
                PermanentAdd.Remove(attr);
                PermanentMult.Remove(attr);
                PermanentAdditiveMult.Remove(attr);
                HourAdd.Remove(attr);
                HourMult.Remove(attr);
                HourAdditiveMult.Remove(attr);
                DayAdd.Remove(attr);
                DayMult.Remove(attr);
                DayAdditiveMult.Remove(attr);
            }
            return;
        }

        if (attr.Equals("Flying", StringComparison.OrdinalIgnoreCase))
        {
            double curFly = GetAttribute("Flying");
            double nextFly = ApplyScalar(curFly, operation, value);
            IsFlying = nextFly > 0;
            if (!IsFlying)
            {
                PermanentAdd.Remove(attr); PermanentMult.Remove(attr); PermanentAdditiveMult.Remove(attr);
                CombatAdd.Remove(attr); CombatMult.Remove(attr); CombatAdditiveMult.Remove(attr); CombatZeroMultCount.Remove(attr);
                _combatBaseAdd.Remove(attr); _combatBaseMult.Remove(attr); _combatBaseAdditiveMult.Remove(attr); _combatBaseZeroMultCount.Remove(attr);
                HourAdd.Remove(attr); HourMult.Remove(attr); HourAdditiveMult.Remove(attr);
                DayAdd.Remove(attr); DayMult.Remove(attr); DayAdditiveMult.Remove(attr);
                // 若存在光环赋予的 Flying，则通过 CombatAdd 压制抵消，确保 FlyingStop/Set 0 立即落地生效
                double auraFly = AuraAdd.GetValueOrDefault(attr, 0);
                if (auraFly > 0)
                    CombatAdd[attr] = -auraFly;
            }
            else if (CombatAdd.TryGetValue(attr, out var negSuppress) && negSuppress < 0)
            {
                CombatAdd.Remove(attr);
            }
            return;
        }

        // D1-P1-13：移除旧版 "Tiny" 提前 return 特判，统一按真实 DurationTarget 写入对应持久层并由 SyncTinyTag 投影标签
        bool hasActiveTimedForAttr = target == DurationTarget.Combat && HasActiveTimedModifierForAttr(attr);
        var (addDict, multDict, addMultDict) = target switch
        {
            DurationTarget.Permanent => (PermanentAdd, PermanentMult, PermanentAdditiveMult),
            DurationTarget.Hour => (HourAdd, HourMult, HourAdditiveMult),
            DurationTarget.Day => (DayAdd, DayMult, DayAdditiveMult),
            _ => hasActiveTimedForAttr
                ? (_combatBaseAdd, _combatBaseMult, _combatBaseAdditiveMult)
                : (CombatAdd, CombatMult, CombatAdditiveMult)
        };
        var zeroDict = hasActiveTimedForAttr ? _combatBaseZeroMultCount : CombatZeroMultCount;

        double attrCap = GetCardAttributeCap(attr);
        bool allowNeg = AllowsNegativeCardAttribute(attr);
        double attrMin = allowNeg ? -attrCap : 0.0;

        switch (operation)
        {
            case "Subtract":
                if (!allowNeg && value > 0 && clampNonNegativeSubtract)
                {
                    // 持久层（Permanent/Day/Hour）严格排除瞬态 AuraAdd 防光环烘焙；战中临时 Subtract 允许抵减当前 AuraAdd（如 Sunderer 削减 Billboard/Spacescraper 光环盾），
                    // 且目标原本既无非光环值又无光环值时仍严格早退不写入 0 幽灵键（守住 P0-02 × D1-P1-08 × D1-P1-17）。
                    double layerPositiveSum = GetAdditiveSumUpToLayerWithoutAura(attr, target);
                    if (target == DurationTarget.Combat && AuraAdd.Count > 0 && AuraAdd.TryGetValue(attr, out var combatAuraAdd))
                        layerPositiveSum += combatAuraAdd;
                    layerPositiveSum = Math.Max(0.0, layerPositiveSum);
                    double clamped = Math.Min(value, layerPositiveSum);
                    if (clamped <= 1e-9)
                        return;
                    addDict[attr] = SafeMath.ClampFinite(addDict.GetValueOrDefault(attr, 0) - clamped, -attrCap, attrCap, 0.0);
                }
                else
                {
                    addDict[attr] = SafeMath.ClampFinite(addDict.GetValueOrDefault(attr, 0) - value, -attrCap, attrCap, 0.0);
                }
                break;
            case "Multiply":
                if (target == DurationTarget.Combat && Math.Abs(value) < 1e-9)
                {
                    zeroDict[attr] = zeroDict.GetValueOrDefault(attr, 0) + 1;
                }
                else
                {
                    double nextMult = multDict.GetValueOrDefault(attr, 1.0) * value;
                    multDict[attr] = SafeMath.ClampFinite(nextMult, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 1.0);
                }
                break;
            case "AdditiveMultiply":
            {
                double nextAddMult = SafeMath.ClampFinite(addMultDict.GetValueOrDefault(attr, 0.0) + value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                if (Math.Abs(nextAddMult) < 1e-9) addMultDict.Remove(attr);
                else addMultDict[attr] = nextAddMult;
                break;
            }
            case "Set":
            {
                multDict.Remove(attr);
                addMultDict.Remove(attr);
                if (target == DurationTarget.Combat)
                    zeroDict.Remove(attr);

                // D1-P1-08 & D1-P1-07：仅基于不高于目标持久层的非光环乘区与加法层反算 Set 目标，绝不把瞬态 AuraAdd/AuraMult 反向烘入持久层
                double otherPureMult = 1.0;
                double otherAddMult = 0.0;
                if (target != DurationTarget.Permanent)
                {
                    if (PermanentMult.TryGetValue(attr, out var pm)) otherPureMult *= pm;
                    if (PermanentAdditiveMult.TryGetValue(attr, out var pam)) otherAddMult += pam;
                }
                if (target is DurationTarget.Hour or DurationTarget.Combat)
                {
                    if (DayMult.TryGetValue(attr, out var dm)) otherPureMult *= dm;
                    if (DayAdditiveMult.TryGetValue(attr, out var dam)) otherAddMult += dam;
                }
                if (target == DurationTarget.Combat)
                {
                    if (HourMult.TryGetValue(attr, out var hm)) otherPureMult *= hm;
                    if (HourAdditiveMult.TryGetValue(attr, out var ham)) otherAddMult += ham;
                }
                double otherMult = Math.Max(0.0, 1.0 + otherAddMult) * otherPureMult;

                if (Math.Abs(otherMult) < 1e-9)
                {
                    if (target != DurationTarget.Permanent)
                    {
                        if (PermanentMult.TryGetValue(attr, out var pm0) && Math.Abs(pm0) < 1e-9) PermanentMult.Remove(attr);
                        if (PermanentAdditiveMult.ContainsKey(attr)) PermanentAdditiveMult.Remove(attr);
                    }
                    if (target is DurationTarget.Hour or DurationTarget.Combat)
                    {
                        if (DayMult.TryGetValue(attr, out var dm0) && Math.Abs(dm0) < 1e-9) DayMult.Remove(attr);
                        if (DayAdditiveMult.ContainsKey(attr)) DayAdditiveMult.Remove(attr);
                    }
                    if (target == DurationTarget.Combat)
                    {
                        if (HourMult.TryGetValue(attr, out var hm0) && Math.Abs(hm0) < 1e-9) HourMult.Remove(attr);
                        if (HourAdditiveMult.ContainsKey(attr)) HourAdditiveMult.Remove(attr);
                    }
                    otherMult = 1.0;
                }

                double otherLayers = GetAdditiveSumUpToLayerWithoutAura(attr, target) - CombatOrLayerAddValue(attr, target, addDict);
                double safeTarget = SafeMath.ClampFinite(value, attrMin, attrCap, 0.0);
                addDict[attr] = SafeMath.ClampFinite((safeTarget / otherMult) - otherLayers, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                break;
            }
            default: // Add
            {
                double curAdd = addDict.GetValueOrDefault(attr, 0.0);
                double rawNext = curAdd + value;
                if (attrCap < SafeMath.DefaultCombatMax && value > 0)
                {
                    // 杜绝翻倍/触发累加在写层囤积超过 999,999 的“隐形溢出蓄水池”，保证满额后遭受 Subtract 立即真实扣减面板
                    double otherLayers = GetAdditiveSumUpToLayerWithoutAura(attr, target) - CombatOrLayerAddValue(attr, target, addDict);
                    double ceiling = Math.Max(curAdd, Math.Min(attrCap, attrCap - otherLayers));
                    if (rawNext > ceiling)
                        rawNext = ceiling;
                }
                addDict[attr] = SafeMath.ClampFinite(rawNext, -attrCap, attrCap, 0.0);
                break;
            }
        }

        if (hasActiveTimedForAttr)
            RecomputeCombatAttributeFromBaseline(attr);

        if ((attr.Equals("Heated", StringComparison.OrdinalIgnoreCase) || attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase))
            && ((string.Equals(operation, "Multiply", StringComparison.OrdinalIgnoreCase) && Math.Abs(value) < 1e-9)
                || (string.Equals(operation, "Set", StringComparison.OrdinalIgnoreCase) && value <= 0)))
        {
            if (attr.Equals("Heated", StringComparison.OrdinalIgnoreCase)) Heated = false;
            else Chilled = false;
        }

        if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            PruneLegacyTinyPseudoTagIfNonPositive(target, target == DurationTarget.Combat ? CombatAdd : addDict);

        if (attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase))
        {
            if (target == DurationTarget.Permanent && CombatSourceCard == null)
            {
                // 非战斗状态下永久调整弹药上限后，立即补满当前弹药以同步界面与 Multicast 光环
                RefillAmmoToMax();
            }
            else
            {
                CurrentAmmo = Math.Clamp(CurrentAmmo, 0, EffectiveAmmoMax);
            }
        }
    }

    private double CombatOrLayerAddValue(string attr, DurationTarget target, Dictionary<string, double> addDict)
        => target == DurationTarget.Combat ? CombatAdd.GetValueOrDefault(attr, 0) : addDict.GetValueOrDefault(attr, 0);

    private bool HasActiveTimedModifierForAttr(string attr)
    {
        for (int i = 0; i < _activeTimedCombatModifiers.Count; i++)
        {
            if (_activeTimedCombatModifiers[i].Attr.Equals(attr, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// D1-P1-07 (#126/#128 备忘)：向限时活性列表登记 TCombatDuration 战斗修饰并在非限时基线上单向重算聚合（0 逆除法）。
    /// 返回唯一 tokenId 供到期撤销使用。
    /// </summary>
    public int ApplyTimedCombatModifier(string attr, string effectiveOp, double value)
    {
        AttributeVersion++;
        NonAuraVersion++;
        if (string.IsNullOrEmpty(attr)) return 0;

        // 首次为该 attr 施加限时修饰时，将当前 Combat* 快照锁定为非限时整场战中基线
        if (!HasActiveTimedModifierForAttr(attr))
        {
            if (CombatAdd.TryGetValue(attr, out var ca)) _combatBaseAdd[attr] = ca; else _combatBaseAdd.Remove(attr);
            if (CombatMult.TryGetValue(attr, out var cm)) _combatBaseMult[attr] = cm; else _combatBaseMult.Remove(attr);
            if (CombatAdditiveMult.TryGetValue(attr, out var cam)) _combatBaseAdditiveMult[attr] = cam; else _combatBaseAdditiveMult.Remove(attr);
            if (CombatZeroMultCount.TryGetValue(attr, out var cz) && cz > 0) _combatBaseZeroMultCount[attr] = cz; else _combatBaseZeroMultCount.Remove(attr);
        }

        int tokenId = _nextTimedModifierToken++;
        _activeTimedCombatModifiers.Add(new TimedAttributeModifier(tokenId, attr, effectiveOp, value));
        RecomputeCombatAttributeFromBaseline(attr);
        if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            PruneLegacyTinyPseudoTagIfNonPositive(DurationTarget.Combat, CombatAdd);

        if (attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase))
            CurrentAmmo = Math.Clamp(CurrentAmmo, 0, EffectiveAmmoMax);
        return tokenId;
    }

    /// <summary>D1-P1-07 (#126/#128 备忘)：按 tokenId 摘除到期限时修饰并单向重算（0 逆除法、绝不丢失非限时战斗增益）。</summary>
    public bool RevertTimedCombatModifier(int tokenId)
    {
        if (tokenId <= 0) return false;
        int idx = -1;
        for (int i = 0; i < _activeTimedCombatModifiers.Count; i++)
        {
            if (_activeTimedCombatModifiers[i].TokenId == tokenId) { idx = i; break; }
        }
        if (idx < 0) return false;

        string attr = _activeTimedCombatModifiers[idx].Attr;
        _activeTimedCombatModifiers.RemoveAt(idx);
        AttributeVersion++;
        NonAuraVersion++;
        RecomputeCombatAttributeFromBaseline(attr);
        if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            PruneLegacyTinyPseudoTagIfNonPositive(DurationTarget.Combat, CombatAdd);

        if (attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase))
            CurrentAmmo = Math.Clamp(CurrentAmmo, 0, EffectiveAmmoMax);
        return true;
    }

    private void RecomputeCombatAttributeFromBaseline(string attr)
    {
        double add = _combatBaseAdd.GetValueOrDefault(attr, 0.0);
        double mult = _combatBaseMult.GetValueOrDefault(attr, 1.0);
        double addMult = _combatBaseAdditiveMult.GetValueOrDefault(attr, 0.0);
        int zeroCnt = _combatBaseZeroMultCount.GetValueOrDefault(attr, 0);

        for (int i = 0; i < _activeTimedCombatModifiers.Count; i++)
        {
            var m = _activeTimedCombatModifiers[i];
            if (!m.Attr.Equals(attr, StringComparison.OrdinalIgnoreCase)) continue;
            switch (m.EffectiveOp)
            {
                case "Subtract":
                    add -= m.Value;
                    break;
                case "Multiply":
                    if (Math.Abs(m.Value) < 1e-9) zeroCnt++;
                    else mult *= m.Value;
                    break;
                case "AdditiveMultiply":
                    addMult += m.Value;
                    break;
                default: // Add
                    add += m.Value;
                    break;
            }
        }

        double attrCap = GetCardAttributeCap(attr);
        add = SafeMath.ClampFinite(add, -attrCap, attrCap, 0.0);
        mult = SafeMath.ClampFinite(mult, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 1.0);
        addMult = SafeMath.ClampFinite(addMult, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
        if (Math.Abs(add) < 1e-9) CombatAdd.Remove(attr); else CombatAdd[attr] = add;
        if (Math.Abs(mult - 1.0) < 1e-9) CombatMult.Remove(attr); else CombatMult[attr] = mult;
        if (Math.Abs(addMult) < 1e-9) CombatAdditiveMult.Remove(attr); else CombatAdditiveMult[attr] = addMult;
        if (zeroCnt <= 0) CombatZeroMultCount.Remove(attr); else CombatZeroMultCount[attr] = zeroCnt;
    }

    /// <summary>
    /// D1-P1-08：受控归零复位（用于非限时 Multiply 0）。
    /// 1) 强制递增 AttributeVersion 避免快照脏读；
    /// 2) 仅抵消不高于 target 的持久层累加值，严禁烘焙瞬态 AuraAdd；
    /// 3) 严守 P0-02 零幽灵键不变量：卡牌原本无该属性或待写抵消量 <= 1e-9 时绝不向 *Add 写入 0 键值对。
    /// </summary>
    public void ResetAttributeToZero(string attr, DurationTarget target)
    {
        AttributeVersion++;
        NonAuraVersion++;
        if (string.IsNullOrEmpty(attr)) return;

        if (attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
        {
            CurrentAmmo = 0;
            return;
        }
        if (attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Haste", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Flying", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
        {
            ModifyAttribute(attr, "Set", 0, target, clampNonNegativeSubtract: true);
            return;
        }

        if (attr.Equals("Heated", StringComparison.OrdinalIgnoreCase)) Heated = false;
        else if (attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase)) Chilled = false;

        double effBase = GetEffectiveBaseAttribute(attr, AttachedStandardPrices);
        bool hadDeclaredKey = HasDeclaredAttributeKey(attr);
        if (!hadDeclaredKey && Math.Abs(effBase) <= 1e-9)
            return;

        switch (target)
        {
            case DurationTarget.Permanent:
                PermanentMult.Remove(attr);
                PermanentAdditiveMult.Remove(attr);
                if (Math.Abs(effBase) > 1e-9)
                    PermanentAdd[attr] = -effBase;
                else
                    PermanentAdd.Remove(attr);
                break;
            case DurationTarget.Day:
            {
                DayMult.Remove(attr);
                DayAdditiveMult.Remove(attr);
                DayAdd.Remove(attr);
                double under = effBase + PermanentAdd.GetValueOrDefault(attr, 0);
                if (Math.Abs(under) > 1e-9)
                    DayAdd[attr] = -under;
                break;
            }
            case DurationTarget.Hour:
            {
                HourMult.Remove(attr);
                HourAdditiveMult.Remove(attr);
                HourAdd.Remove(attr);
                double under = effBase + PermanentAdd.GetValueOrDefault(attr, 0) + DayAdd.GetValueOrDefault(attr, 0);
                if (Math.Abs(under) > 1e-9)
                    HourAdd[attr] = -under;
                break;
            }
            default:
            {
                CombatMult.Remove(attr);
                CombatAdditiveMult.Remove(attr);
                CombatAdd.Remove(attr);
                CombatZeroMultCount.Remove(attr);
                _combatBaseMult.Remove(attr);
                _combatBaseAdditiveMult.Remove(attr);
                _combatBaseAdd.Remove(attr);
                _combatBaseZeroMultCount.Remove(attr);
                // D1-P1-07：归零时同步清除该属性的活性限时修饰，避免 under == 0 或后续定时事件令旧限时修饰残影复活
                if (_activeTimedCombatModifiers.Count > 0)
                    _activeTimedCombatModifiers.RemoveAll(m => m.Attr.Equals(attr, StringComparison.OrdinalIgnoreCase));
                double under = effBase
                    + PermanentAdd.GetValueOrDefault(attr, 0)
                    + DayAdd.GetValueOrDefault(attr, 0)
                    + HourAdd.GetValueOrDefault(attr, 0);
                if (Math.Abs(under) > 1e-9)
                {
                    _combatBaseAdd[attr] = -under;
                    CombatAdd[attr] = -under;
                }
                break;
            }
        }

        if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
        {
            var addDict = target switch
            {
                DurationTarget.Permanent => PermanentAdd,
                DurationTarget.Day => DayAdd,
                DurationTarget.Hour => HourAdd,
                _ => CombatAdd
            };
            PruneLegacyTinyPseudoTagIfNonPositive(target, addDict);
        }

        if (attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase))
        {
            if (target == DurationTarget.Permanent && CombatSourceCard == null)
                RefillAmmoToMax();
            else
                CurrentAmmo = Math.Clamp(CurrentAmmo, 0, EffectiveAmmoMax);
        }
    }

    /// <summary>
    /// CardTagContract：Tiny 由属性层单一承载，绝不向 ExtraTags/DayTags/HourTags/CombatTags 反向写入 "Tiny"；
    /// 仅当同层属性值归零/非正时清理可能由历史旧快照遗留的显式 "Tiny" 伪标签。
    /// </summary>
    private void PruneLegacyTinyPseudoTagIfNonPositive(DurationTarget target, Dictionary<string, double> addDict)
    {
        if (addDict.GetValueOrDefault("Tiny", 0) > 0) return;
        var legacyPosSet = target switch
        {
            DurationTarget.Permanent => ExtraTags,
            DurationTarget.Day => DayTags,
            DurationTarget.Hour => HourTags,
            _ => CombatTags
        };
        legacyPosSet.Remove("Tiny");
    }

    public void ApplyAuraAttribute(string attr, string operation, double value)
    {
        AttributeVersion++;
        switch (operation)
        {
            case "Subtract":
                AuraAdd[attr] = SafeMath.ClampFinite(AuraAdd.GetValueOrDefault(attr, 0) - value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                break;
            case "Multiply":
                AuraMult[attr] = SafeMath.ClampFinite(AuraMult.GetValueOrDefault(attr, 1.0) * value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 1.0);
                break;
            case "AdditiveMultiply":
            {
                double next = SafeMath.ClampFinite(AuraAdditiveMult.GetValueOrDefault(attr, 0.0) + value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                if (Math.Abs(next) < 1e-9) AuraAdditiveMult.Remove(attr);
                else AuraAdditiveMult[attr] = next;
                break;
            }
            default:
                AuraAdd[attr] = SafeMath.ClampFinite(AuraAdd.GetValueOrDefault(attr, 0) + value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                break;
        }

        if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase) && AuraAdd.GetValueOrDefault("Tiny", 0) <= 0)
        {
            AuraTags.Remove("Tiny");
        }
    }

    public bool IsEnchantmentAbility(string? abilityId)
        => !string.IsNullOrEmpty(abilityId) && _enchantmentAbilityIds.Contains(abilityId);

    /// <summary>D1-P1-09：按对象引用精准判定附魔技能（防 Mod 附魔技能与基础技能 ID 同名撞车）。</summary>
    public bool IsEnchantmentAbility(AbilityDefinition? ability)
        => ability != null && _enchantmentAbilities.Contains(ability);

    public bool IsEnchantmentAura(AuraDefinition? aura)
        => aura != null && _enchantmentAuras.Contains(aura);

    public string? GetEnchantmentOwner(AbilityDefinition? ability)
        => ability != null && _abilityEnchantmentOwners.TryGetValue(ability, out var owner) ? owner : null;

    public string? GetEnchantmentOwner(AuraDefinition? aura)
        => aura != null && _auraEnchantmentOwners.TryGetValue(aura, out var owner) ? owner : null;

    public bool HasIsolatedEnchantmentAttribute(string attr)
        => EnchantmentBaseAttributes.ContainsKey(attr);

    public bool HasIsolatedEnchantmentAttributeFor(string? enchantmentName, string attr)
        => !string.IsNullOrEmpty(enchantmentName)
           && _perEnchantmentBaseAttributes.TryGetValue(enchantmentName, out var dict)
           && dict.ContainsKey(attr);

    /// <summary>判断当前卡牌是否存在任意附魔隔离域光环修饰（含按附魔名隔离的 _perEnchantmentAura* 字典）。</summary>
    public bool HasAnyEnchantmentAuraModifiers
        => EnchantmentAuraAdd.Count > 0
           || EnchantmentAuraMult.Count > 0
           || EnchantmentAuraAdditiveMult.Count > 0
           || _perEnchantmentAuraAdd.Count > 0
           || _perEnchantmentAuraMult.Count > 0
           || _perEnchantmentAuraAdditiveMult.Count > 0;

    /// <summary>判断指定属性键是否存在于任意附魔隔离域底值或附魔光环修饰层（含 _perEnchantment*）。</summary>
    public bool HasAnyEnchantmentAttributeModifier(string attr)
    {
        if (string.IsNullOrEmpty(attr)) return false;
        if (EnchantmentBaseAttributes.ContainsKey(attr)
            || EnchantmentAuraAdd.ContainsKey(attr)
            || EnchantmentAuraMult.ContainsKey(attr)
            || EnchantmentAuraAdditiveMult.ContainsKey(attr))
            return true;
        foreach (var d in _perEnchantmentBaseAttributes.Values)
            if (d.ContainsKey(attr)) return true;
        foreach (var d in _perEnchantmentAuraAdd.Values)
            if (d.ContainsKey(attr)) return true;
        foreach (var d in _perEnchantmentAuraMult.Values)
            if (d.ContainsKey(attr)) return true;
        foreach (var d in _perEnchantmentAuraAdditiveMult.Values)
            if (d.ContainsKey(attr)) return true;
        return false;
    }

    internal (double Add, double AddMult, double Mult) GetEnchantmentAuraLayerValues(string attr, string? enchantmentOwner)
    {
        if (!string.IsNullOrEmpty(enchantmentOwner) && HasIsolatedEnchantmentAttributeFor(enchantmentOwner, attr))
        {
            double add = _perEnchantmentAuraAdd.TryGetValue(enchantmentOwner, out var addDict)
                ? addDict.GetValueOrDefault(attr, 0.0)
                : 0.0;
            double addMult = _perEnchantmentAuraAdditiveMult.TryGetValue(enchantmentOwner, out var amDict)
                ? amDict.GetValueOrDefault(attr, 0.0)
                : 0.0;
            double mult = _perEnchantmentAuraMult.TryGetValue(enchantmentOwner, out var mDict)
                ? mDict.GetValueOrDefault(attr, 1.0)
                : 1.0;
            return (add, addMult, mult);
        }
        return (
            EnchantmentAuraAdd.GetValueOrDefault(attr, 0.0),
            EnchantmentAuraAdditiveMult.GetValueOrDefault(attr, 0.0),
            EnchantmentAuraMult.GetValueOrDefault(attr, 1.0));
    }

    /// <summary>
    /// D1-P1-09 (#118-4)：读取附魔隔离域最终动作参数值（多附魔时可按所属附魔名精准读取各自独立底值）。
    /// </summary>
    public double GetEnchantmentAttribute(string attr, string? enchantmentName = null)
    {
        double enchBase = (!string.IsNullOrEmpty(enchantmentName)
                           && _perEnchantmentBaseAttributes.TryGetValue(enchantmentName, out var perDict)
                           && perDict.TryGetValue(attr, out var perVal))
            ? perVal
            : EnchantmentBaseAttributes.GetValueOrDefault(attr, 0);
        double perEnchAdd = (!string.IsNullOrEmpty(enchantmentName)
                             && _perEnchantmentAuraAdd.TryGetValue(enchantmentName, out var perAddDict))
            ? perAddDict.GetValueOrDefault(attr, 0)
            : 0.0;
        double sum = enchBase
                   + perEnchAdd
                   + EnchantmentAuraAdd.GetValueOrDefault(attr, 0);
        if (PermanentAdd.Count > 0 && PermanentAdd.TryGetValue(attr, out var pa)) sum += pa;
        if (HourAdd.Count > 0 && HourAdd.TryGetValue(attr, out var ha)) sum += ha;
        if (DayAdd.Count > 0 && DayAdd.TryGetValue(attr, out var da)) sum += da;
        if (CombatAdd.Count > 0 && CombatAdd.TryGetValue(attr, out var ca)) sum += ca;
        if (AuraAdd.Count > 0 && AuraAdd.TryGetValue(attr, out var aa)) sum += aa;

        double perEnchAddMult = (!string.IsNullOrEmpty(enchantmentName)
                                 && _perEnchantmentAuraAdditiveMult.TryGetValue(enchantmentName, out var perAmDict))
            ? perAmDict.GetValueOrDefault(attr, 0.0)
            : 0.0;
        double totalAddMult = perEnchAddMult + EnchantmentAuraAdditiveMult.GetValueOrDefault(attr, 0.0);
        if (PermanentAdditiveMult.Count > 0 && PermanentAdditiveMult.TryGetValue(attr, out var pam)) totalAddMult += pam;
        if (HourAdditiveMult.Count > 0 && HourAdditiveMult.TryGetValue(attr, out var ham)) totalAddMult += ham;
        if (DayAdditiveMult.Count > 0 && DayAdditiveMult.TryGetValue(attr, out var dam)) totalAddMult += dam;
        if (CombatAdditiveMult.Count > 0 && CombatAdditiveMult.TryGetValue(attr, out var cam)) totalAddMult += cam;
        if (AuraAdditiveMult.Count > 0 && AuraAdditiveMult.TryGetValue(attr, out var aam)) totalAddMult += aam;
        double additiveFactor = Math.Max(0.0, 1.0 + totalAddMult);

        double pureMult;
        if (CombatZeroMultCount.Count > 0 && CombatZeroMultCount.GetValueOrDefault(attr, 0) > 0)
        {
            pureMult = 0.0;
        }
        else
        {
            double perEnchMult = (!string.IsNullOrEmpty(enchantmentName)
                                  && _perEnchantmentAuraMult.TryGetValue(enchantmentName, out var perMDict))
                ? perMDict.GetValueOrDefault(attr, 1.0)
                : 1.0;
            pureMult = perEnchMult * EnchantmentAuraMult.GetValueOrDefault(attr, 1.0);
            if (PermanentMult.Count > 0 && PermanentMult.TryGetValue(attr, out var pm)) pureMult *= pm;
            if (HourMult.Count > 0 && HourMult.TryGetValue(attr, out var hm)) pureMult *= hm;
            if (DayMult.Count > 0 && DayMult.TryGetValue(attr, out var dm)) pureMult *= dm;
            if (CombatMult.Count > 0 && CombatMult.TryGetValue(attr, out var cm)) pureMult *= cm;
            if (AuraMult.Count > 0 && AuraMult.TryGetValue(attr, out var am)) pureMult *= am;
        }

        bool allowNegative = AllowsNegativeCardAttribute(attr);
        double attrCap = GetCardAttributeCap(attr);
        double attrMin = allowNegative ? -attrCap : 0.0;
        double res = sum * additiveFactor * pureMult;
        return SafeMath.ClampFinite(res, attrMin, attrCap, 0.0);
    }

    private string? GetEnchantmentOwnerByAbilityId(string? abilityId)
    {
        if (string.IsNullOrEmpty(abilityId)) return null;
        foreach (var ab in _enchantmentAbilities)
        {
            if (string.Equals(ab.Id, abilityId, StringComparison.Ordinal)
                && _abilityEnchantmentOwners.TryGetValue(ab, out var owner))
                return owner;
        }
        return Enchantment;
    }

    /// <summary>按当前执行能力归属读取对应域的属性值（兼容字符串重载，供存量单测无缝复用）。</summary>
    public double GetAttributeForAbility(string attr, string? abilityId)
    {
        if (IsEnchantmentAbility(abilityId))
        {
            var ownerEnch = GetEnchantmentOwnerByAbilityId(abilityId);
            if (ownerEnch != null && HasIsolatedEnchantmentAttributeFor(ownerEnch, attr))
                return GetEnchantmentAttribute(attr, ownerEnch);
            if (HasIsolatedEnchantmentAttribute(attr))
                return GetEnchantmentAttribute(attr, ownerEnch);
        }
        return GetAttribute(attr);
    }

    /// <summary>D1-P1-09：按对象引用读取能力归属域属性值（引擎热路径优先调用，多附魔按所属附魔精确隔离，严禁跨附魔串台）。</summary>
    public double GetAttributeForAbility(string attr, AbilityDefinition? ability)
    {
        var ownerEnch = GetEnchantmentOwner(ability);
        if (ownerEnch != null)
        {
            return HasIsolatedEnchantmentAttributeFor(ownerEnch, attr)
                ? GetEnchantmentAttribute(attr, ownerEnch)
                : GetAttribute(attr);
        }
        return (IsEnchantmentAbility(ability) && HasIsolatedEnchantmentAttribute(attr))
            ? GetEnchantmentAttribute(attr)
            : GetAttribute(attr);
    }

    /// <summary>P0-08：带存在性判定的能力属性读取（兼容字符串重载）。</summary>
    public bool TryGetAttributeForAbility(string attr, string? abilityId, out double value)
    {
        if (string.IsNullOrEmpty(attr))
        {
            value = 0;
            return false;
        }
        if (IsEnchantmentAbility(abilityId))
        {
            var ownerEnch = GetEnchantmentOwnerByAbilityId(abilityId);
            if (ownerEnch != null && HasIsolatedEnchantmentAttributeFor(ownerEnch, attr))
            {
                value = GetEnchantmentAttribute(attr, ownerEnch);
                return true;
            }
            if (HasIsolatedEnchantmentAttribute(attr))
            {
                value = GetEnchantmentAttribute(attr, ownerEnch);
                return true;
            }
        }
        if (HasAttribute(attr))
        {
            value = GetAttribute(attr);
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>D1-P1-09：带存在性判定的对象引用能力属性读取（按所属附魔精确隔离，严禁跨附魔串台）。</summary>
    public bool TryGetAttributeForAbility(string attr, AbilityDefinition? ability, out double value)
    {
        if (string.IsNullOrEmpty(attr))
        {
            value = 0;
            return false;
        }
        var ownerEnch = GetEnchantmentOwner(ability);
        if (ownerEnch != null)
        {
            if (HasIsolatedEnchantmentAttributeFor(ownerEnch, attr))
            {
                value = GetEnchantmentAttribute(attr, ownerEnch);
                return true;
            }
            if (HasAttribute(attr))
            {
                value = GetAttribute(attr);
                return true;
            }
            value = 0;
            return false;
        }
        if (IsEnchantmentAbility(ability) && HasIsolatedEnchantmentAttribute(attr))
        {
            value = GetEnchantmentAttribute(attr);
            return true;
        }
        if (HasAttribute(attr))
        {
            value = GetAttribute(attr);
            return true;
        }
        value = 0;
        return false;
    }

    public void ApplyEnchantmentAuraAttribute(string attr, string operation, double value, string? enchantmentOwner = null)
    {
        AttributeVersion++;
        Dictionary<string, double> addDict = EnchantmentAuraAdd;
        Dictionary<string, double> multDict = EnchantmentAuraMult;
        Dictionary<string, double> addMultDict = EnchantmentAuraAdditiveMult;
        if (!string.IsNullOrEmpty(enchantmentOwner) && HasIsolatedEnchantmentAttributeFor(enchantmentOwner, attr))
        {
            if (!_perEnchantmentAuraAdd.TryGetValue(enchantmentOwner, out addDict!))
                _perEnchantmentAuraAdd[enchantmentOwner] = addDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (!_perEnchantmentAuraMult.TryGetValue(enchantmentOwner, out multDict!))
                _perEnchantmentAuraMult[enchantmentOwner] = multDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (!_perEnchantmentAuraAdditiveMult.TryGetValue(enchantmentOwner, out addMultDict!))
                _perEnchantmentAuraAdditiveMult[enchantmentOwner] = addMultDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }
        switch (operation)
        {
            case "Subtract":
                addDict[attr] = SafeMath.ClampFinite(addDict.GetValueOrDefault(attr, 0) - value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                break;
            case "Multiply":
                multDict[attr] = SafeMath.ClampFinite(multDict.GetValueOrDefault(attr, 1.0) * value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 1.0);
                break;
            case "AdditiveMultiply":
            {
                double next = SafeMath.ClampFinite(addMultDict.GetValueOrDefault(attr, 0.0) + value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                if (Math.Abs(next) < 1e-9) addMultDict.Remove(attr);
                else addMultDict[attr] = next;
                break;
            }
            default:
                addDict[attr] = SafeMath.ClampFinite(addDict.GetValueOrDefault(attr, 0) + value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                break;
        }
    }

    /// <summary>
    /// 仅供成环光环裁剪（<see cref="ClampAuraContributionToCap"/>）使用的未封顶当前数值计算：
    /// 严格与 GetAttribute / GetEnchantmentAttribute 相同公式，但跳过 999,999 读端封顶，
    /// 确保成环光环超限时能够精确反推并裁剪 AuraAdd / AuraMult，使 AuraEngine 撞顶后准确停机短路。
    /// </summary>
    private double GetUncappedAttributeForAuraClamp(string attr, bool isEnchantmentIsolated, string? enchantmentOwner = null)
    {
        bool usePerEnch = isEnchantmentIsolated
            && !string.IsNullOrEmpty(enchantmentOwner)
            && HasIsolatedEnchantmentAttributeFor(enchantmentOwner, attr);
        double enchBase = usePerEnch && _perEnchantmentBaseAttributes.TryGetValue(enchantmentOwner!, out var pb) && pb.TryGetValue(attr, out var pbv)
            ? pbv
            : EnchantmentBaseAttributes.GetValueOrDefault(attr, 0);
        double perAdd = usePerEnch && _perEnchantmentAuraAdd.TryGetValue(enchantmentOwner!, out var paDict)
            ? paDict.GetValueOrDefault(attr, 0)
            : 0.0;
        double sum = isEnchantmentIsolated
            ? enchBase + perAdd + EnchantmentAuraAdd.GetValueOrDefault(attr, 0)
            : GetEffectiveBaseAttribute(attr, AttachedStandardPrices);
        if (PermanentAdd.Count > 0 && PermanentAdd.TryGetValue(attr, out var pa)) sum += pa;
        if (HourAdd.Count > 0 && HourAdd.TryGetValue(attr, out var ha)) sum += ha;
        if (DayAdd.Count > 0 && DayAdd.TryGetValue(attr, out var da)) sum += da;
        if (CombatAdd.Count > 0 && CombatAdd.TryGetValue(attr, out var ca)) sum += ca;
        if (AuraAdd.Count > 0 && AuraAdd.TryGetValue(attr, out var aa)) sum += aa;

        double perAddMult = usePerEnch && _perEnchantmentAuraAdditiveMult.TryGetValue(enchantmentOwner!, out var pamDict)
            ? pamDict.GetValueOrDefault(attr, 0.0)
            : 0.0;
        double totalAddMult = isEnchantmentIsolated
            ? perAddMult + EnchantmentAuraAdditiveMult.GetValueOrDefault(attr, 0.0)
            : 0.0;
        if (PermanentAdditiveMult.Count > 0 && PermanentAdditiveMult.TryGetValue(attr, out var pam)) totalAddMult += pam;
        if (HourAdditiveMult.Count > 0 && HourAdditiveMult.TryGetValue(attr, out var ham)) totalAddMult += ham;
        if (DayAdditiveMult.Count > 0 && DayAdditiveMult.TryGetValue(attr, out var dam)) totalAddMult += dam;
        if (CombatAdditiveMult.Count > 0 && CombatAdditiveMult.TryGetValue(attr, out var cam)) totalAddMult += cam;
        if (AuraAdditiveMult.Count > 0 && AuraAdditiveMult.TryGetValue(attr, out var aam)) totalAddMult += aam;
        double additiveFactor = Math.Max(0.0, 1.0 + totalAddMult);

        double perMult = usePerEnch && _perEnchantmentAuraMult.TryGetValue(enchantmentOwner!, out var pmDict)
            ? pmDict.GetValueOrDefault(attr, 1.0)
            : 1.0;
        double totalPureMult = isEnchantmentIsolated
            ? perMult * EnchantmentAuraMult.GetValueOrDefault(attr, 1.0)
            : 1.0;
        if (CombatZeroMultCount.Count > 0 && CombatZeroMultCount.GetValueOrDefault(attr, 0) > 0)
        {
            totalPureMult = 0.0;
        }
        else
        {
            if (PermanentMult.Count > 0 && PermanentMult.TryGetValue(attr, out var pm)) totalPureMult *= pm;
            if (HourMult.Count > 0 && HourMult.TryGetValue(attr, out var hm)) totalPureMult *= hm;
            if (DayMult.Count > 0 && DayMult.TryGetValue(attr, out var dm)) totalPureMult *= dm;
            if (CombatMult.Count > 0 && CombatMult.TryGetValue(attr, out var cm)) totalPureMult *= cm;
            if (AuraMult.Count > 0 && AuraMult.TryGetValue(attr, out var am)) totalPureMult *= am;
        }

        double raw = sum * additiveFactor * totalPureMult;
        if (!double.IsFinite(raw))
            return SafeMath.ClampFinite(raw, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
        return (!AllowsNegativeCardAttribute(attr) && raw < 0) ? 0.0 : raw;
    }

    /// <summary>
    /// 成环光环（左脚踩右脚）专用面板上限钳制：仅限制成环光环叠加后的数值不超过 <c>Math.Max(cap, nonCyclicValue)</c>，
    /// 绝不倒扣原本非环基线已高于 cap 的合法数值，也不触碰冷却/飞行/弹药/连发等结构性属性。
    /// 返回是否发生了实际钳制调整。
    /// </summary>
    internal bool ClampAuraContributionToCap(string attr, double nonCyclicValue, double cap, bool isEnchantmentIsolated = false, string? enchantmentOwner = null)
    {
        if (string.IsNullOrEmpty(attr) || !double.IsFinite(cap) || cap <= 0)
            return false;

        // 结构/时间/状态类属性不参与 999999 数值面板封顶
        if (IsExemptFromCardAttributeCap(attr))
            return false;

        double safeNonCyclic = double.IsFinite(nonCyclicValue) ? nonCyclicValue : 0.0;
        double effectiveCap = Math.Max(cap, safeNonCyclic);
        double cur = GetUncappedAttributeForAuraClamp(attr, isEnchantmentIsolated, enchantmentOwner);
        if (!double.IsFinite(cur) || cur <= effectiveCap + 1e-9)
            return false;

        bool usePerEnch = isEnchantmentIsolated
            && !string.IsNullOrEmpty(enchantmentOwner)
            && HasIsolatedEnchantmentAttributeFor(enchantmentOwner, attr);
        Dictionary<string, double> addDict;
        Dictionary<string, double> addMultDict;
        Dictionary<string, double> multDict;
        if (usePerEnch)
        {
            if (!_perEnchantmentAuraAdd.TryGetValue(enchantmentOwner!, out addDict!))
                _perEnchantmentAuraAdd[enchantmentOwner!] = addDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (!_perEnchantmentAuraAdditiveMult.TryGetValue(enchantmentOwner!, out addMultDict!))
                _perEnchantmentAuraAdditiveMult[enchantmentOwner!] = addMultDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (!_perEnchantmentAuraMult.TryGetValue(enchantmentOwner!, out multDict!))
                _perEnchantmentAuraMult[enchantmentOwner!] = multDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            addDict = isEnchantmentIsolated ? EnchantmentAuraAdd : AuraAdd;
            addMultDict = isEnchantmentIsolated ? EnchantmentAuraAdditiveMult : AuraAdditiveMult;
            multDict = isEnchantmentIsolated ? EnchantmentAuraMult : AuraMult;
        }

        // 算出当前生效总乘区（与 GetAttribute / GetEnchantmentAttribute 严格同口径）
        double perAddMult = usePerEnch ? addMultDict.GetValueOrDefault(attr, 0.0) : 0.0;
        double totalAddMult = isEnchantmentIsolated
            ? perAddMult + EnchantmentAuraAdditiveMult.GetValueOrDefault(attr, 0.0)
            : 0.0;
        if (PermanentAdditiveMult.Count > 0 && PermanentAdditiveMult.TryGetValue(attr, out var pam)) totalAddMult += pam;
        if (HourAdditiveMult.Count > 0 && HourAdditiveMult.TryGetValue(attr, out var ham)) totalAddMult += ham;
        if (DayAdditiveMult.Count > 0 && DayAdditiveMult.TryGetValue(attr, out var dam)) totalAddMult += dam;
        if (CombatAdditiveMult.Count > 0 && CombatAdditiveMult.TryGetValue(attr, out var cam)) totalAddMult += cam;
        if (AuraAdditiveMult.Count > 0 && AuraAdditiveMult.TryGetValue(attr, out var aam)) totalAddMult += aam;
        double additiveFactor = Math.Max(0.0, 1.0 + totalAddMult);

        double perMult = usePerEnch ? multDict.GetValueOrDefault(attr, 1.0) : 1.0;
        double totalPureMult = isEnchantmentIsolated
            ? perMult * EnchantmentAuraMult.GetValueOrDefault(attr, 1.0)
            : 1.0;
        if (CombatZeroMultCount.Count > 0 && CombatZeroMultCount.GetValueOrDefault(attr, 0) > 0)
        {
            totalPureMult = 0.0;
        }
        else
        {
            if (PermanentMult.Count > 0 && PermanentMult.TryGetValue(attr, out var pm)) totalPureMult *= pm;
            if (HourMult.Count > 0 && HourMult.TryGetValue(attr, out var hm)) totalPureMult *= hm;
            if (DayMult.Count > 0 && DayMult.TryGetValue(attr, out var dm)) totalPureMult *= dm;
            if (CombatMult.Count > 0 && CombatMult.TryGetValue(attr, out var cm)) totalPureMult *= cm;
            if (!isEnchantmentIsolated && AuraMult.Count > 0 && AuraMult.TryGetValue(attr, out var am)) totalPureMult *= am;
            else if (isEnchantmentIsolated && AuraMult.Count > 0 && AuraMult.TryGetValue(attr, out var am2)) totalPureMult *= am2;
        }

        double combinedMult = additiveFactor * totalPureMult;
        if (combinedMult <= 1e-9 || !double.IsFinite(combinedMult))
            return false;

        double excess = cur - effectiveCap;
        if (addDict.TryGetValue(attr, out double curAuraAdd) && curAuraAdd > 0)
        {
            double reduceAdd = Math.Min(curAuraAdd, excess / combinedMult);
            double nextAdd = curAuraAdd - reduceAdd;
            if (Math.Abs(nextAdd) < 1e-9) addDict.Remove(attr);
            else addDict[attr] = nextAdd;
            AttributeVersion++;
            cur = GetUncappedAttributeForAuraClamp(attr, isEnchantmentIsolated, enchantmentOwner);
        }

        // 若经由成环乘法光环导致仍超过上限，则等比收敛光环纯乘区
        if (cur > effectiveCap + 1e-9 && cur > 0)
        {
            double scale = effectiveCap / cur;
            double curMult = multDict.GetValueOrDefault(attr, 1.0);
            if (curMult > 1.0 + 1e-9 || addMultDict.GetValueOrDefault(attr, 0.0) > 1e-9)
            {
                multDict[attr] = Math.Max(0.0, curMult * scale);
                AttributeVersion++;
            }
        }

        return true;
    }

    public void ClearAuraModifiers()
    {
        if (AuraAdd.Count > 0 || AuraMult.Count > 0 || AuraAdditiveMult.Count > 0
            || AuraTags.Count > 0 || AuraRemovedTags.Count > 0
            || EnchantmentAuraAdd.Count > 0 || EnchantmentAuraMult.Count > 0 || EnchantmentAuraAdditiveMult.Count > 0
            || _perEnchantmentAuraAdd.Count > 0 || _perEnchantmentAuraMult.Count > 0 || _perEnchantmentAuraAdditiveMult.Count > 0
            || AuraMinCooldownFloorMs.HasValue
            || Math.Abs(AuraPostScaleCooldownMultiplier - 1.0) > 1e-9)
            AttributeVersion++;
        AuraAdd.Clear();
        AuraMult.Clear();
        AuraAdditiveMult.Clear();
        AuraTags.Clear();
        AuraRemovedTags.Clear();
        EnchantmentAuraAdd.Clear();
        EnchantmentAuraMult.Clear();
        EnchantmentAuraAdditiveMult.Clear();
        _perEnchantmentAuraAdd.Clear();
        _perEnchantmentAuraMult.Clear();
        _perEnchantmentAuraAdditiveMult.Clear();
        AuraPostScaleCooldownMultiplier = 1.0;
        AuraMinCooldownFloorMs = null;
    }

    public void ClearEndOfHourModifiers()
    {
        if (HourAdd.Count > 0 || HourMult.Count > 0 || HourAdditiveMult.Count > 0
            || HourTags.Count > 0 || HourRemovedTags.Count > 0)
        {
            AttributeVersion++;
            NonAuraVersion++;
        }
        HourAdd.Clear();
        HourMult.Clear();
        HourAdditiveMult.Clear();
        HourTags.Clear();
        HourRemovedTags.Clear();
        if (HourEnchantment != null || HourExtraEnchantments.Count > 0)
        {
            HourEnchantment = null;
            HourExtraEnchantments.Clear();
            RecomputeActiveEnchantmentView(UnlimitedEnchantmentSlots);
            RebuildTierAndEnchantmentData();
        }
        if (CombatSourceCard == null)
            RefillAmmoToMax();
    }

    public void ClearEndOfDayModifiers()
    {
        if (DayAdd.Count > 0 || DayMult.Count > 0 || DayAdditiveMult.Count > 0
            || DayTags.Count > 0 || DayRemovedTags.Count > 0
            || HourAdd.Count > 0 || HourMult.Count > 0 || HourAdditiveMult.Count > 0
            || HourTags.Count > 0 || HourRemovedTags.Count > 0)
        {
            AttributeVersion++;
            NonAuraVersion++;
        }
        DayAdd.Clear();
        DayMult.Clear();
        DayAdditiveMult.Clear();
        DayTags.Clear();
        DayRemovedTags.Clear();
        // D1-P2-05：换日时同步清空全部 Hour 层修饰与标签，防止 Hour 层跨日泄漏
        HourAdd.Clear();
        HourMult.Clear();
        HourAdditiveMult.Clear();
        HourTags.Clear();
        HourRemovedTags.Clear();
        if (DayEnchantment != null || HourEnchantment != null || DayExtraEnchantments.Count > 0 || HourExtraEnchantments.Count > 0)
        {
            DayEnchantment = null;
            HourEnchantment = null;
            DayExtraEnchantments.Clear();
            HourExtraEnchantments.Clear();
            RecomputeActiveEnchantmentView(UnlimitedEnchantmentSlots);
            RebuildTierAndEnchantmentData();
        }
        if (CombatSourceCard == null)
            RefillAmmoToMax();
    }

    /// <summary>当前卡牌有效弹药上限（综合基础属性、各级修正与光环倍率）。</summary>
    public int EffectiveAmmoMax
    {
        get
        {
            int max = SafeMath.ToSafeInt(GetAttribute("AmmoMax"), 0, SafeMath.DefaultCombatMax);
            if (max == 0 && BaseAttributes.TryGetValue("Ammo", out var ammo))
                max = SafeMath.ToSafeInt(ammo, 0, SafeMath.DefaultCombatMax);
            return max;
        }
    }

    /// <summary>将当前弹药补满为最新有效弹药上限（供非战斗升阶及脱战复位调用）。</summary>
    public void RefillAmmoToMax() => CurrentAmmo = EffectiveAmmoMax;

    public void RevertCombatAttributeModifier(string attr, string operation, double value)
    {
        AttributeVersion++;
        NonAuraVersion++;
        double attrCap = GetCardAttributeCap(attr);
        switch (operation)
        {
            case "Subtract":
            {
                double next = SafeMath.ClampFinite(CombatAdd.GetValueOrDefault(attr, 0) + value, -attrCap, attrCap, 0.0);
                if (Math.Abs(next) < 1e-9) CombatAdd.Remove(attr);
                else CombatAdd[attr] = next;
                break;
            }
            case "Multiply":
            {
                if (Math.Abs(value) < 1e-9)
                {
                    if (CombatZeroMultCount.TryGetValue(attr, out int cnt))
                    {
                        if (cnt <= 1) CombatZeroMultCount.Remove(attr);
                        else CombatZeroMultCount[attr] = cnt - 1;
                    }
                }
                else
                {
                    double next = SafeMath.ClampFinite(CombatMult.GetValueOrDefault(attr, 1.0) / value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 1.0);
                    if (Math.Abs(next - 1.0) < 1e-9) CombatMult.Remove(attr);
                    else CombatMult[attr] = next;
                }
                break;
            }
            case "AdditiveMultiply":
            {
                double next = SafeMath.ClampFinite(CombatAdditiveMult.GetValueOrDefault(attr, 0.0) - value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 0.0);
                if (Math.Abs(next) < 1e-9) CombatAdditiveMult.Remove(attr);
                else CombatAdditiveMult[attr] = next;
                break;
            }
            default: // Add
            {
                double next = SafeMath.ClampFinite(CombatAdd.GetValueOrDefault(attr, 0) - value, -attrCap, attrCap, 0.0);
                if (Math.Abs(next) < 1e-9) CombatAdd.Remove(attr);
                else CombatAdd[attr] = next;
                break;
            }
        }
    }

    public void ResetForCombat(GameDataRepository? repo)
    {
        bool needRebuild = false;
        string? prevPrimary = Enchantment;
        var prevExtras = ExtraEnchantments.Count > 0 ? ExtraEnchantments.ToArray() : Array.Empty<string>();
        bool hadCombatEnch = CombatEnchantments.Count > 0;
        CombatEnchantments.Clear();
        // Phase 2 四层持续时间严格隔离：战后仅清理 CombatEnchantments，完整保留 Permanent / Day / Hour 三层附魔
        RecomputeActiveEnchantmentView(UnlimitedEnchantmentSlots);
        if (hadCombatEnch
            || !string.Equals(Enchantment, prevPrimary, StringComparison.Ordinal)
            || ExtraEnchantments.Count != prevExtras.Length
            || !ExtraEnchantments.SequenceEqual(prevExtras, StringComparer.OrdinalIgnoreCase))
        {
            needRebuild = true;
        }
        if (Tier != PermanentTier)
        {
            Tier = PermanentTier;
            needRebuild = true;
        }
        if (CombatCompletedQuests.Count > 0)
        {
            CombatCompletedQuests.Clear();
            needRebuild = true;
        }
        CombatQuestProgress.Clear();
        if (needRebuild)
        {
            var prevNativeOutputs = CaptureNativeOutputAttributes();
            RebuildTierAndEnchantmentData();
            PruneLostNativeOutputAttributesAfterRebuild(prevNativeOutputs);
        }

        CombatAdd.Clear();
        CombatMult.Clear();
        CombatAdditiveMult.Clear();
        CombatZeroMultCount.Clear();
        _combatBaseAdd.Clear();
        _combatBaseMult.Clear();
        _combatBaseAdditiveMult.Clear();
        _combatBaseZeroMultCount.Clear();
        _activeTimedCombatModifiers.Clear();
        CombatTags.Clear();
        CombatRemovedTags.Clear();
        EffectiveCombatWidthCap = null;
        AuraPostScaleCooldownMultiplier = 1.0;
        AuraMinCooldownFloorMs = null;
        CooldownProgressMs = 0;
        HasteMs = 0;
        SlowMs = 0;
        FreezeMs = 0;
        IsFlying = false;
        Heated = false;
        Chilled = false;
        IsCasting = false;
        IsDisabled = false;
        IsDestroyed = false;
        IsTransformed = false;
        TimesFiredThisFight = 0;
        CombatCustomFlags.Clear();
        CombatCustomCounters.Clear();
        AttributeVersion++;
        NonAuraVersion++;
        RefillAmmoToMax();
    }

    /// <summary>
    /// D1-P1-12：唯一权威变形保留状态迁移入口（统一供 AbilityExecutor.CopyTransformRetentionState 与 RunEngine 祭坛变形调用）。
    /// 按 maxDuration 完整迁移永久及覆盖范围内的 Day/Hour/Combat 属性与正负标签层、按 ShorterDuration 迁移分层附魔，
    /// 末尾统一 RebuildTierAndEnchantmentData() + RefillAmmoToMax() + MarkAttributeDirty()。
    /// </summary>
    public void CopyTransformRetentionFrom(
        CardInstance original,
        DurationTarget maxDuration,
        bool inheritEnchantment,
        Func<CardTemplate, string, bool>? isEnchantmentCompatible = null,
        int? maxEnchantmentSlots = null)
    {
        if (original == null) return;

        // 记录产物在构造/TSpawnFilterTarget 复制阶段已继承的 Tiny 缩格态（防止被 original 的 0 值键覆盖丢失）
        bool isItemTemplate = string.Equals(Template.Type, "Item", StringComparison.OrdinalIgnoreCase);
        bool spawnedAsTiny = isItemTemplate && IsTiny;
        bool spawnedPermTiny = spawnedAsTiny
            && (PermanentAdd.GetValueOrDefault("Tiny", 0) > 0
                || BaseAttributes.GetValueOrDefault("Tiny", 0) > 0
                || ExtraTags.Contains("Tiny"));

        bool copyDay = maxDuration != DurationTarget.Permanent || original.DayAdd.Count > 0 || original.DayMult.Count > 0 || original.DayAdditiveMult.Count > 0 || original.DayTags.Count > 0 || original.DayRemovedTags.Count > 0;
        bool copyHour = maxDuration != DurationTarget.Permanent || original.HourAdd.Count > 0 || original.HourMult.Count > 0 || original.HourAdditiveMult.Count > 0 || original.HourTags.Count > 0 || original.HourRemovedTags.Count > 0;
        bool copyCombat = maxDuration == DurationTarget.Combat;

        foreach (var (k, v) in original.PermanentAdd) PermanentAdd[k] = v;
        foreach (var (k, v) in original.PermanentMult) PermanentMult[k] = v;
        foreach (var (k, v) in original.PermanentAdditiveMult) PermanentAdditiveMult[k] = v;
        foreach (var t in original.ExtraTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) ExtraTags.Add(t); }
        foreach (var t in original.PermanentRemovedTags) PermanentRemovedTags.Add(t);

        if (copyDay)
        {
            foreach (var (k, v) in original.DayAdd) DayAdd[k] = v;
            foreach (var (k, v) in original.DayMult) DayMult[k] = v;
            foreach (var (k, v) in original.DayAdditiveMult) DayAdditiveMult[k] = v;
            foreach (var t in original.DayTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) DayTags.Add(t); }
            foreach (var t in original.DayRemovedTags) DayRemovedTags.Add(t);
        }
        if (copyHour)
        {
            foreach (var (k, v) in original.HourAdd) HourAdd[k] = v;
            foreach (var (k, v) in original.HourMult) HourMult[k] = v;
            foreach (var (k, v) in original.HourAdditiveMult) HourAdditiveMult[k] = v;
            foreach (var t in original.HourTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) HourTags.Add(t); }
            foreach (var t in original.HourRemovedTags) HourRemovedTags.Add(t);
        }
        if (copyCombat)
        {
            foreach (var (k, v) in original.CombatAdd) CombatAdd[k] = v;
            foreach (var (k, v) in original.CombatMult) CombatMult[k] = v;
            foreach (var (k, v) in original.CombatAdditiveMult) CombatAdditiveMult[k] = v;
            foreach (var (k, v) in original.CombatZeroMultCount) CombatZeroMultCount[k] = v;
            foreach (var t in original.CombatTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) CombatTags.Add(t); }
            foreach (var t in original.CombatRemovedTags) CombatRemovedTags.Add(t);
        }

        // B008 触类旁通：兜底迁移源自 BaseAttributes["Tiny"] / Enchantment="Tiny" 或 TSpawnFilterTarget 目标实例的 Tiny 缩格态，
        // 避免任意变形链路（Hologram Projector / Quicksilver / 3D Printer / Mirror / Green Screen / Grabinator / Catalyst / Echo Crystal）丢失 Tiny 导致尺寸暴涨
        if (isItemTemplate && (original.IsTiny || spawnedAsTiny) && !IsTiny)
        {
            DurationTarget tinyLayer;
            if (spawnedPermTiny
                || original.BaseAttributes.GetValueOrDefault("Tiny", 0) > 0
                || original.PermanentAdd.GetValueOrDefault("Tiny", 0) > 0
                || string.Equals(original.PermanentEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                || original.ExtraTags.Contains("Tiny"))
            {
                tinyLayer = ShorterDuration(DurationTarget.Permanent, maxDuration);
            }
            else if (original.DayAdd.GetValueOrDefault("Tiny", 0) > 0
                || string.Equals(original.DayEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                || original.DayTags.Contains("Tiny"))
            {
                tinyLayer = ShorterDuration(DurationTarget.Day, maxDuration);
            }
            else if (original.HourAdd.GetValueOrDefault("Tiny", 0) > 0
                || string.Equals(original.HourEnchantment, "Tiny", StringComparison.OrdinalIgnoreCase)
                || original.HourTags.Contains("Tiny"))
            {
                tinyLayer = ShorterDuration(DurationTarget.Hour, maxDuration);
            }
            else
            {
                tinyLayer = DurationTarget.Combat;
            }
            ModifyAttribute("Tiny", "Set", 1, tinyLayer);
        }
        // 避免战中复制源卡与变形原卡各自携带 Tiny 而在 PermanentAdd + CombatAdd 双层叠加出 Tiny=2
        if (isItemTemplate
            && PermanentAdd.GetValueOrDefault("Tiny", 0) > 0
            && CombatAdd.TryGetValue("Tiny", out double dupCombatTiny) && dupCombatTiny > 0)
        {
            CombatAdd.Remove("Tiny");
            CombatTags.Remove("Tiny");
        }

        if (inheritEnchantment)
        {
            bool CanInherit(string? e)
            {
                if (string.IsNullOrEmpty(e) || string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (isEnchantmentCompatible != null)
                    return isEnchantmentCompatible(Template, e);
                if (Data.GameDataRepository.IsSyntheticTestTemplate(Template) || Template.IsCustomModCard)
                    return true;
                if (Template.Enchantments == null || Template.Enchantments.Count == 0)
                    return false;
                return Template.Enchantments.Keys.Any(k => string.Equals(k, e, StringComparison.OrdinalIgnoreCase));
            }

            // 按 Math.Max(maxEnchantmentSlots ?? 1, original.NonTinyEnchantmentCount) 计算融合上限，
            // 无论 replacement 是否已携带新主附魔（如 AllEnchanted / TSpawnBehaviorEnchantment / 变形祭坛），
            // 均把原卡全部合法附魔与 replacement 已有附魔无损融合保留，绝不丢弃任何副附魔。
            int inheritCap = Math.Clamp(
                Math.Max(maxEnchantmentSlots ?? 1, original.NonTinyEnchantmentCount),
                1,
                UnlimitedEnchantmentSlots);

            if (original.PermanentExtraEnchantments.Count > 0)
            {
                // 从旧到新依次施加，确保最终顺序与原卡完全一致（主附魔最后施加置顶）
                for (int i = original.PermanentExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    var ex = original.PermanentExtraEnchantments[i];
                    if (CanInherit(ex))
                        TryApplyEnchantmentUnified(ex, ShorterDuration(DurationTarget.Permanent, maxDuration), inheritCap, preventOverride: false);
                }
            }
            if (CanInherit(original.PermanentEnchantment))
                TryApplyEnchantmentUnified(original.PermanentEnchantment, ShorterDuration(DurationTarget.Permanent, maxDuration), inheritCap, preventOverride: false);
            if (original.DayExtraEnchantments.Count > 0)
            {
                for (int i = original.DayExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    var ex = original.DayExtraEnchantments[i];
                    if (CanInherit(ex))
                        TryApplyEnchantmentUnified(ex, ShorterDuration(DurationTarget.Day, maxDuration), inheritCap, preventOverride: false);
                }
            }
            if (CanInherit(original.DayEnchantment))
                TryApplyEnchantmentUnified(original.DayEnchantment, ShorterDuration(DurationTarget.Day, maxDuration), inheritCap, preventOverride: false);
            if (original.HourExtraEnchantments.Count > 0)
            {
                for (int i = original.HourExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    var ex = original.HourExtraEnchantments[i];
                    if (CanInherit(ex))
                        TryApplyEnchantmentUnified(ex, ShorterDuration(DurationTarget.Hour, maxDuration), inheritCap, preventOverride: false);
                }
            }
            if (CanInherit(original.HourEnchantment))
                TryApplyEnchantmentUnified(original.HourEnchantment, ShorterDuration(DurationTarget.Hour, maxDuration), inheritCap, preventOverride: false);
            if (original.CombatEnchantments.Count > 0)
            {
                for (int i = original.CombatEnchantments.Count - 1; i >= 0; i--)
                {
                    if (CanInherit(original.CombatEnchantments[i]))
                        TryApplyEnchantmentUnified(original.CombatEnchantments[i], DurationTarget.Combat, inheritCap, preventOverride: false);
                }
            }
            else
            {
                var (effEnch, effLayer) = original.GetEffectiveEnchantmentLayer();
                if (effLayer == DurationTarget.Combat && CanInherit(effEnch))
                    TryApplyEnchantmentUnified(effEnch, DurationTarget.Combat, inheritCap, preventOverride: false);
            }
        }

        WasTransformed = true;
        TransformedFromInstanceId = original.InstanceId;
        RebuildTierAndEnchantmentData();
        // 清理目标新模板（含继承附魔后）不再原生具备的输出量级属性（如加攻武器变形成无直伤护盾/治疗/工具卡时，绝不把原卡 DamageAmount 残留到新卡上显示假红标）
        PruneOrphanedOutputAttributes(prunePermanent: true, pruneDay: true, pruneHour: true, pruneCombat: true);
        RefillAmmoToMax();
        MarkAttributeDirty();
    }

    private static bool HasSelfAttributeModifyAura(Dictionary<string, AuraDefinition>? auras, string attributeName)
    {
        if (auras == null || auras.Count == 0) return false;
        foreach (var au in auras.Values)
        {
            var act = au?.Action;
            if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                continue;
            if (!string.Equals(act.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
                continue;
            string attr = act.ResolveCardAttributeName(string.Empty);
            if (string.Equals(attr, attributeName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// S21 TActionCardMirrorTransform 唯一权威镜像克隆原语：
    /// 完整克隆源卡实例（mirrorSource）的模板、当前品阶、尺寸/方向/底表覆写、各级属性修正层（含战中 Buff/Tiny）、
    /// 合法非伪标签、分层附魔（严格经 TryApplyEnchantmentUnified 路由）、任务完成/进度与飞行态，返回全新 InstanceId 镜像副本。
    /// </summary>
    public static CardInstance CreateMirrorCopy(
        CardInstance mirrorSource,
        DurationTarget maxDuration,
        int? maxEnchantmentSlots = null,
        bool copyCombatRuntimeState = true)
    {
        ArgumentNullException.ThrowIfNull(mirrorSource);

        var copy = new CardInstance(mirrorSource.Template, mirrorSource.Tier, enchantment: null, instanceId: null, skipInitialRebuild: true)
        {
            StartSlot = -1,
            SizeOverride = mirrorSource.SizeOverride,
            BaseTagsOverride = mirrorSource.BaseTagsOverride != null ? new List<string>(mirrorSource.BaseTagsOverride) : null,
            IsDirectionReversed = mirrorSource.IsDirectionReversed,
            AttachedStandardPrices = mirrorSource.AttachedStandardPrices,
            IsFlying = copyCombatRuntimeState && mirrorSource.IsFlying
        };

        bool copyDay = maxDuration != DurationTarget.Permanent
            || mirrorSource.DayAdd.Count > 0 || mirrorSource.DayMult.Count > 0 || mirrorSource.DayAdditiveMult.Count > 0
            || mirrorSource.DayTags.Count > 0 || mirrorSource.DayRemovedTags.Count > 0;
        bool copyHour = maxDuration != DurationTarget.Permanent
            || mirrorSource.HourAdd.Count > 0 || mirrorSource.HourMult.Count > 0 || mirrorSource.HourAdditiveMult.Count > 0
            || mirrorSource.HourTags.Count > 0 || mirrorSource.HourRemovedTags.Count > 0;
        bool copyCombat = copyCombatRuntimeState || maxDuration == DurationTarget.Combat;

        foreach (var (k, v) in mirrorSource.PermanentAdd) copy.PermanentAdd[k] = v;
        foreach (var (k, v) in mirrorSource.PermanentMult) copy.PermanentMult[k] = v;
        foreach (var (k, v) in mirrorSource.PermanentAdditiveMult) copy.PermanentAdditiveMult[k] = v;
        foreach (var t in mirrorSource.ExtraTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) copy.ExtraTags.Add(t); }
        foreach (var t in mirrorSource.PermanentRemovedTags) copy.PermanentRemovedTags.Add(t);

        if (copyDay)
        {
            foreach (var (k, v) in mirrorSource.DayAdd) copy.DayAdd[k] = v;
            foreach (var (k, v) in mirrorSource.DayMult) copy.DayMult[k] = v;
            foreach (var (k, v) in mirrorSource.DayAdditiveMult) copy.DayAdditiveMult[k] = v;
            foreach (var t in mirrorSource.DayTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) copy.DayTags.Add(t); }
            foreach (var t in mirrorSource.DayRemovedTags) copy.DayRemovedTags.Add(t);
        }
        if (copyHour)
        {
            foreach (var (k, v) in mirrorSource.HourAdd) copy.HourAdd[k] = v;
            foreach (var (k, v) in mirrorSource.HourMult) copy.HourMult[k] = v;
            foreach (var (k, v) in mirrorSource.HourAdditiveMult) copy.HourAdditiveMult[k] = v;
            foreach (var t in mirrorSource.HourTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) copy.HourTags.Add(t); }
            foreach (var t in mirrorSource.HourRemovedTags) copy.HourRemovedTags.Add(t);
        }
        if (copyCombat)
        {
            foreach (var (k, v) in mirrorSource.CombatAdd) copy.CombatAdd[k] = v;
            foreach (var (k, v) in mirrorSource.CombatMult) copy.CombatMult[k] = v;
            foreach (var (k, v) in mirrorSource.CombatAdditiveMult) copy.CombatAdditiveMult[k] = v;
            foreach (var (k, v) in mirrorSource.CombatZeroMultCount) copy.CombatZeroMultCount[k] = v;
            foreach (var t in mirrorSource.CombatTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) copy.CombatTags.Add(t); }
            foreach (var t in mirrorSource.CombatRemovedTags) copy.CombatRemovedTags.Add(t);
        }

        // 任务进度与已完成任务镜像
        foreach (var (k, v) in mirrorSource.QuestProgress) copy.QuestProgress[k] = v;
        foreach (var c in mirrorSource.CompletedQuests) copy.CompletedQuests.Add(c);
        if (copyCombat)
        {
            foreach (var (k, v) in mirrorSource.CombatQuestProgress) copy.CombatQuestProgress[k] = v;
            foreach (var c in mirrorSource.CombatCompletedQuests) copy.CombatCompletedQuests.Add(c);
        }

        // 分层附魔严格走唯一权威入口 TryApplyEnchantmentUnified，由旧到新施加保持主/副顺位一致
        int slotCap = Math.Clamp(
            Math.Max(maxEnchantmentSlots ?? 1, mirrorSource.NonTinyEnchantmentCount),
            1,
            UnlimitedEnchantmentSlots);
        var srcLayers = mirrorSource.GetEffectiveEnchantmentLayers();
        for (int li = srcLayers.Count - 1; li >= 0; li--)
        {
            var (eName, eLayer) = srcLayers[li];
            if (string.IsNullOrEmpty(eName) || string.Equals(eName, "Tiny", StringComparison.OrdinalIgnoreCase))
                continue;
            var targetDur = ShorterDuration(eLayer, maxDuration);
            copy.TryApplyEnchantmentUnified(eName, targetDur, slotCap, preventOverride: false);
        }

        // 若源卡处于 Tiny 态（包含仅由 BaseAttributes["Tiny"] 驱动的情形），通过属性层补齐（绝不写 *Tags）
        if (string.Equals(copy.Template.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && mirrorSource.IsTiny
            && !copy.IsTiny)
        {
            DurationTarget tinyDur = maxDuration == DurationTarget.Combat ? DurationTarget.Combat : DurationTarget.Permanent;
            copy.ModifyAttribute("Tiny", "Set", 1, tinyDur);
        }

        mirrorSource.CopyGraftedStateTo(copy);
        copy.RebuildTierAndEnchantmentData();
        int effAmmo = copy.EffectiveAmmoMax;
        if (effAmmo > 0)
            copy.CurrentAmmo = copyCombatRuntimeState ? Math.Clamp(mirrorSource.CurrentAmmo, 0, effAmmo) : effAmmo;
        else
            copy.CurrentAmmo = 0;
        copy.MarkAttributeDirty();
        return copy;
    }

    private List<string>? CaptureNativeOutputAttributes()
    {
        List<string>? list = null;
        void AddIfOutput(string k)
        {
            if (IsOutputMagnitudeAttribute(k) && (list == null || !list.Contains(k, StringComparer.OrdinalIgnoreCase)))
            {
                list ??= new List<string>(4);
                list.Add(k);
            }
        }
        void ScanEnch(string? enchName)
        {
            if (string.IsNullOrEmpty(enchName) || Template.Enchantments == null) return;
            if (Template.Enchantments.TryGetValue(enchName, out var ench))
            {
                foreach (var k in ench.Attributes.Keys)
                    AddIfOutput(k);
            }
        }
        foreach (var k in BaseAttributes.Keys) AddIfOutput(k);
        foreach (var k in EnchantmentBaseAttributes.Keys) AddIfOutput(k);
        ScanEnch(Enchantment);
        ScanEnch(HourEnchantment);
        ScanEnch(DayEnchantment);
        ScanEnch(PermanentEnchantment);
        for (int i = 0; i < ExtraEnchantments.Count; i++) ScanEnch(ExtraEnchantments[i]);
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++) ScanEnch(PermanentExtraEnchantments[i]);
        for (int i = 0; i < DayExtraEnchantments.Count; i++) ScanEnch(DayExtraEnchantments[i]);
        for (int i = 0; i < HourExtraEnchantments.Count; i++) ScanEnch(HourExtraEnchantments[i]);
        for (int i = 0; i < CombatEnchantments.Count; i++) ScanEnch(CombatEnchantments[i]);
        return list;
    }

    private bool EnchantmentDeclaresAttribute(string? enchName, string attr)
        => !string.IsNullOrEmpty(enchName)
        && Template.Enchantments != null
        && Template.Enchantments.TryGetValue(enchName, out var ench)
        && ench.Attributes.ContainsKey(attr);

    private bool AnyEnchantmentInListDeclaresAttribute(List<string> enchNames, string attr)
    {
        for (int i = 0; i < enchNames.Count; i++)
        {
            if (EnchantmentDeclaresAttribute(enchNames[i], attr))
                return true;
        }
        return false;
    }

    private void PruneLostNativeOutputAttributesAfterRebuild(List<string>? prevNativeOutputs)
    {
        if (prevNativeOutputs == null || prevNativeOutputs.Count == 0) return;
        for (int i = 0; i < prevNativeOutputs.Count; i++)
        {
            string attr = prevNativeOutputs[i];
            if (HasNativeOutputAttribute(attr)) continue;

            // 附魔变更/撤销或战中临时任务失效后，按外层附魔（含全部 ExtraEnchantments 副槽）仍否声明该输出属性做精准分层清理：
            // 避免永久主/副槽附魔被战中临时附魔短时覆盖时误伤 PermanentAdd，同时彻底消除永久换附魔/临时附魔过期遗留的孤立输出属性。
            bool permProvides = EnchantmentDeclaresAttribute(PermanentEnchantment, attr)
                || AnyEnchantmentInListDeclaresAttribute(PermanentExtraEnchantments, attr);
            bool dayProvides = EnchantmentDeclaresAttribute(DayEnchantment, attr)
                || AnyEnchantmentInListDeclaresAttribute(DayExtraEnchantments, attr);
            bool hourProvides = EnchantmentDeclaresAttribute(HourEnchantment, attr)
                || AnyEnchantmentInListDeclaresAttribute(HourExtraEnchantments, attr);
            RemoveOutputAttributeFromLayers(
                attr,
                prunePermanent: !permProvides,
                pruneDay: !permProvides && !dayProvides,
                pruneHour: !permProvides && !dayProvides && !hourProvides,
                pruneCombat: true);
        }
    }

    /// <summary>清理指定层中所有当前卡牌不再原生具备的输出量级属性，防止变形/融合/换附魔后挂出假伤害/假护盾/假治疗宝石。</summary>
    public void PruneOrphanedOutputAttributes(bool prunePermanent, bool pruneDay, bool pruneHour, bool pruneCombat)
    {
        HashSet<string>? toRemove = null;
        void Scan(Dictionary<string, double> dict)
        {
            foreach (var k in dict.Keys)
            {
                if (IsOutputMagnitudeAttribute(k) && !HasNativeOutputAttribute(k))
                {
                    toRemove ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    toRemove.Add(k);
                }
            }
        }

        if (prunePermanent) { Scan(PermanentAdd); Scan(PermanentMult); Scan(PermanentAdditiveMult); }
        if (pruneDay) { Scan(DayAdd); Scan(DayMult); Scan(DayAdditiveMult); }
        if (pruneHour) { Scan(HourAdd); Scan(HourMult); Scan(HourAdditiveMult); }
        if (pruneCombat)
        {
            Scan(CombatAdd); Scan(CombatMult); Scan(CombatAdditiveMult);
            Scan(_combatBaseAdd); Scan(_combatBaseMult); Scan(_combatBaseAdditiveMult);
            foreach (var k in CombatZeroMultCount.Keys)
            {
                if (IsOutputMagnitudeAttribute(k) && !HasNativeOutputAttribute(k))
                {
                    toRemove ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    toRemove.Add(k);
                }
            }
            for (int i = 0; i < _activeTimedCombatModifiers.Count; i++)
            {
                string k = _activeTimedCombatModifiers[i].Attr;
                if (IsOutputMagnitudeAttribute(k) && !HasNativeOutputAttribute(k))
                {
                    toRemove ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    toRemove.Add(k);
                }
            }
        }

        if (toRemove == null) return;
        foreach (var attr in toRemove)
            RemoveOutputAttributeFromLayers(attr, prunePermanent, pruneDay, pruneHour, pruneCombat);
    }

    private void RemoveOutputAttributeFromLayers(string attr, bool prunePermanent, bool pruneDay, bool pruneHour, bool pruneCombat)
    {
        bool removed = false;
        if (prunePermanent)
        {
            removed |= PermanentAdd.Remove(attr);
            removed |= PermanentMult.Remove(attr);
            removed |= PermanentAdditiveMult.Remove(attr);
        }
        if (pruneDay)
        {
            removed |= DayAdd.Remove(attr);
            removed |= DayMult.Remove(attr);
            removed |= DayAdditiveMult.Remove(attr);
        }
        if (pruneHour)
        {
            removed |= HourAdd.Remove(attr);
            removed |= HourMult.Remove(attr);
            removed |= HourAdditiveMult.Remove(attr);
        }
        if (pruneCombat)
        {
            removed |= CombatAdd.Remove(attr);
            removed |= CombatMult.Remove(attr);
            removed |= CombatAdditiveMult.Remove(attr);
            removed |= CombatZeroMultCount.Remove(attr);
            removed |= _combatBaseAdd.Remove(attr);
            removed |= _combatBaseMult.Remove(attr);
            removed |= _combatBaseAdditiveMult.Remove(attr);
            removed |= _combatBaseZeroMultCount.Remove(attr);
            if (_activeTimedCombatModifiers.Count > 0)
            {
                int n = _activeTimedCombatModifiers.RemoveAll(m => m.Attr.Equals(attr, StringComparison.OrdinalIgnoreCase));
                if (n > 0) removed = true;
            }
        }
        if (removed)
        {
            AttributeVersion++;
            NonAuraVersion++;
        }
    }

    /// <summary>
    /// D1-P2-04：二合一融合时将消耗卡的非价格持久/限时属性层与正负标签无损合并至保留主卡并标脏重建。
    /// </summary>
    public void MergeFromFusedCard(CardInstance consumed, bool skipPriceAttributes = true)
    {
        if (consumed == null || ReferenceEquals(this, consumed)) return;

        static bool IsPriceAttr(string k)
            => k.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase)
               || k.Equals("SellPrice", StringComparison.OrdinalIgnoreCase);

        void MergeAdd(Dictionary<string, double> dst, Dictionary<string, double> src)
        {
            foreach (var (k, v) in src)
            {
                if (skipPriceAttributes && IsPriceAttr(k)) continue;
                double cap = GetCardAttributeCap(k);
                double next = SafeMath.ClampFinite(dst.GetValueOrDefault(k, 0.0) + v, -cap, cap, 0.0);
                if (Math.Abs(next) < 1e-9) dst.Remove(k);
                else dst[k] = next;
            }
        }
        void MergeMult(Dictionary<string, double> dst, Dictionary<string, double> src)
        {
            foreach (var (k, v) in src)
            {
                if (skipPriceAttributes && IsPriceAttr(k)) continue;
                double next = SafeMath.ClampFinite(dst.GetValueOrDefault(k, 1.0) * v, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, 1.0);
                if (Math.Abs(next - 1.0) < 1e-9) dst.Remove(k);
                else dst[k] = next;
            }
        }

        MergeAdd(PermanentAdd, consumed.PermanentAdd);
        MergeMult(PermanentMult, consumed.PermanentMult);
        MergeAdd(PermanentAdditiveMult, consumed.PermanentAdditiveMult);
        MergeAdd(DayAdd, consumed.DayAdd);
        MergeMult(DayMult, consumed.DayMult);
        MergeAdd(DayAdditiveMult, consumed.DayAdditiveMult);
        MergeAdd(HourAdd, consumed.HourAdd);
        MergeMult(HourMult, consumed.HourMult);
        MergeAdd(HourAdditiveMult, consumed.HourAdditiveMult);

        if (consumed.ExtraTags.Contains("Tiny") && consumed.PermanentAdd.GetValueOrDefault("Tiny", 0) <= 0)
            PermanentAdd["Tiny"] = Math.Max(PermanentAdd.GetValueOrDefault("Tiny", 0), 1.0);
        foreach (var t in consumed.ExtraTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) { PermanentRemovedTags.Remove(t); ExtraTags.Add(t); } }
        foreach (var t in consumed.DayTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) { DayRemovedTags.Remove(t); DayTags.Add(t); } }
        foreach (var t in consumed.HourTags) { if (!CardTagContract.IsAttributeBackedStatePseudoTag(t)) { HourRemovedTags.Remove(t); HourTags.Add(t); } }

        if (consumed.IsDirectionReversed)
            IsDirectionReversed = true;

        RebuildTierAndEnchantmentData();
        PruneOrphanedOutputAttributes(prunePermanent: true, pruneDay: true, pruneHour: true, pruneCombat: false);
        if (CombatSourceCard == null)
            RefillAmmoToMax();
        MarkAttributeDirty();
    }

    public double EffectiveCooldownMs => GetAttribute("CooldownMax");

    public bool HasActiveCooldown
        => Template.Type == "Item"
        && EffectiveCooldownMs > 0
        && GetAttribute("CooldownDisabled") <= 0
        && !IsDisabled
        && !IsDestroyed
        && !IsTransformed;

    public int GetBuyPrice(StandardPricesSettings prices)
    {
        int cap = (int)GetCardAttributeCap("BuyPrice");
        return SafeMath.ToSafeInt(GetAttribute("BuyPrice", prices), 0, cap);
    }

    public int GetSellPrice(StandardPricesSettings prices)
        => SafeMath.ToSafeInt(GetAttribute("SellPrice", prices), 0, SafeMath.CardAttributeCap);

    private static double ApplyScalar(double cur, string op, double val) => op switch
    {
        "Subtract" => cur - val,
        "Multiply" => cur * val,
        "AdditiveMultiply" => cur * (1.0 + val),
        "Set" => val,
        _ => cur + val
    };

    /// <summary>
    /// P0-04：唯一权威非战斗状态深拷贝，完整保留 Permanent/Day/Hour 三层属性与附魔、槽位、价格上下文、标签与任务进度，
    /// 不携带单场战斗临时状态，并仅执行一次 RebuildTierAndEnchantmentData 与 RefillAmmoToMax。
    /// </summary>
    public CardInstance CloneNonCombatState(string? instanceIdOverride = null)
    {
        var effectiveEnch = HourEnchantment ?? DayEnchantment ?? PermanentEnchantment;
        var copy = new CardInstance(Template, PermanentTier, effectiveEnch, instanceIdOverride ?? InstanceId, skipInitialRebuild: true)
        {
            StartSlot = StartSlot,
            PermanentEnchantment = PermanentEnchantment,
            DayEnchantment = DayEnchantment,
            HourEnchantment = HourEnchantment,
            TransformReplacementTemplateId = TransformReplacementTemplateId,
            TransformedFromInstanceId = TransformedFromInstanceId,
            AttachedStandardPrices = AttachedStandardPrices,
            SizeOverride = SizeOverride,
            BaseTagsOverride = BaseTagsOverride != null ? new List<string>(BaseTagsOverride) : null
        };
        if (PermanentAdd.Count > 0)
            foreach (var (k, v) in PermanentAdd) copy.PermanentAdd[k] = v;
        if (PermanentMult.Count > 0)
            foreach (var (k, v) in PermanentMult) copy.PermanentMult[k] = v;
        if (PermanentAdditiveMult.Count > 0)
            foreach (var (k, v) in PermanentAdditiveMult) copy.PermanentAdditiveMult[k] = v;
        if (HourAdd.Count > 0)
            foreach (var (k, v) in HourAdd) copy.HourAdd[k] = v;
        if (HourMult.Count > 0)
            foreach (var (k, v) in HourMult) copy.HourMult[k] = v;
        if (HourAdditiveMult.Count > 0)
            foreach (var (k, v) in HourAdditiveMult) copy.HourAdditiveMult[k] = v;
        if (DayAdd.Count > 0)
            foreach (var (k, v) in DayAdd) copy.DayAdd[k] = v;
        if (DayMult.Count > 0)
            foreach (var (k, v) in DayMult) copy.DayMult[k] = v;
        if (DayAdditiveMult.Count > 0)
            foreach (var (k, v) in DayAdditiveMult) copy.DayAdditiveMult[k] = v;
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++)
            copy.PermanentExtraEnchantments.Add(PermanentExtraEnchantments[i]);
        for (int i = 0; i < DayExtraEnchantments.Count; i++)
            copy.DayExtraEnchantments.Add(DayExtraEnchantments[i]);
        for (int i = 0; i < HourExtraEnchantments.Count; i++)
            copy.HourExtraEnchantments.Add(HourExtraEnchantments[i]);
        int preservedNonCombatSlots = Math.Max(
            1 + ExtraEnchantments.Count,
            CountNonCombatLayeredEnchantments());
        if (preservedNonCombatSlots > 1)
            copy.RecomputeActiveEnchantmentView(preservedNonCombatSlots);
        if (ExtraTags.Count > 0)
            foreach (var t in ExtraTags) copy.ExtraTags.Add(t);
        if (PermanentRemovedTags.Count > 0)
            foreach (var t in PermanentRemovedTags) copy.PermanentRemovedTags.Add(t);
        if (DayTags.Count > 0)
            foreach (var t in DayTags) copy.DayTags.Add(t);
        if (DayRemovedTags.Count > 0)
            foreach (var t in DayRemovedTags) copy.DayRemovedTags.Add(t);
        if (HourTags.Count > 0)
            foreach (var t in HourTags) copy.HourTags.Add(t);
        if (HourRemovedTags.Count > 0)
            foreach (var t in HourRemovedTags) copy.HourRemovedTags.Add(t);
        if (QuestProgress.Count > 0)
            foreach (var (k, v) in QuestProgress) copy.QuestProgress[k] = v;
        if (CompletedQuests.Count > 0)
            foreach (var c in CompletedQuests) copy.CompletedQuests.Add(c);
        copy.WasTransformed = WasTransformed;
        copy.IsDirectionReversed = IsDirectionReversed;
        CopyGraftedStateTo(copy);

        bool hadRuntimeTiny = BaseAttributes.TryGetValue("Tiny", out var runtimeTinyVal) && runtimeTinyVal > 0;
        copy.RebuildTierAndEnchantmentData();
        if (hadRuntimeTiny && (!copy.BaseAttributes.TryGetValue("Tiny", out var rebuiltTiny) || rebuiltTiny <= 0))
            copy.BaseAttributes["Tiny"] = runtimeTinyVal;
        copy.RefillAmmoToMax();
        return copy;
    }

    /// <summary>
    /// 卖出完全复制原语（镜影拓印仪）：权威无损深拷贝永久状态——完整继承品阶、主/多永久附魔、
    /// 全部永久属性成长（PermanentAdd/PermanentMult/PermanentAdditiveMult）、官方可见永久额外标签、
    /// 任务进度与镜反状态（IsDirectionReversed），不携带战斗/单日/单小时临时增益。
    /// </summary>
    public CardInstance DeepClonePermanent(string newInstanceId)
    {
        if (string.IsNullOrWhiteSpace(newInstanceId))
            throw new ArgumentException("newInstanceId 不能为空。", nameof(newInstanceId));

        var copy = new CardInstance(Template, PermanentTier, PermanentEnchantment, newInstanceId, skipInitialRebuild: true)
        {
            StartSlot = -1,
            PermanentEnchantment = PermanentEnchantment,
            DayEnchantment = null,
            HourEnchantment = null,
            TransformReplacementTemplateId = null,
            TransformedFromInstanceId = null,
            WasTransformed = WasTransformed,
            IsDirectionReversed = IsDirectionReversed,
            SizeOverride = SizeOverride,
            AttachedStandardPrices = AttachedStandardPrices
        };

        if (PermanentAdd.Count > 0)
            foreach (var (k, v) in PermanentAdd) copy.PermanentAdd[k] = v;
        if (PermanentMult.Count > 0)
            foreach (var (k, v) in PermanentMult) copy.PermanentMult[k] = v;
        if (PermanentAdditiveMult.Count > 0)
            foreach (var (k, v) in PermanentAdditiveMult) copy.PermanentAdditiveMult[k] = v;

        if (PermanentExtraEnchantments.Count > 0)
        {
            for (int i = 0; i < PermanentExtraEnchantments.Count; i++)
                copy.PermanentExtraEnchantments.Add(PermanentExtraEnchantments[i]);
            copy.SyncActiveExtraEnchantmentsFromPermanent(PermanentExtraEnchantments.Count);
        }

        if (ExtraTags.Count > 0)
        {
            foreach (var t in ExtraTags)
            {
                if (CardTagContract.IsOfficialVisibleCardTag(t))
                    copy.ExtraTags.Add(t);
            }
        }
        if (PermanentRemovedTags.Count > 0)
        {
            foreach (var t in PermanentRemovedTags)
                copy.PermanentRemovedTags.Add(t);
        }

        if (QuestProgress.Count > 0)
            foreach (var (k, v) in QuestProgress) copy.QuestProgress[k] = v;
        if (CompletedQuests.Count > 0)
            foreach (var c in CompletedQuests) copy.CompletedQuests.Add(c);
        CopyGraftedStateTo(copy);

        bool hadRuntimeTiny = BaseAttributes.TryGetValue("Tiny", out var runtimeTinyVal) && runtimeTinyVal > 0;
        copy.RebuildTierAndEnchantmentData();
        if (hadRuntimeTiny && (!copy.BaseAttributes.TryGetValue("Tiny", out var rebuiltTiny) || rebuiltTiny <= 0))
            copy.BaseAttributes["Tiny"] = runtimeTinyVal;
        copy.RefillAmmoToMax();
        return copy;
    }

    public CardInstance CloneForCombat() => CloneForCombatInternal(resetImmediately: true);

    internal CardInstance CloneForCombatInternal(bool resetImmediately)
    {
        var effectiveEnch = HourEnchantment ?? DayEnchantment ?? PermanentEnchantment;
        var copy = new CardInstance(Template, PermanentTier, effectiveEnch, InstanceId, skipInitialRebuild: true)
        {
            StartSlot = StartSlot,
            PermanentEnchantment = PermanentEnchantment,
            DayEnchantment = DayEnchantment,
            HourEnchantment = HourEnchantment,
            // 战斗内变形替换映射仅追踪本场战斗新产生的永久变形，避免将局外历史 TransformedFromInstanceId 带入战后同步导致二次永久变形吞卡
            TransformReplacementTemplateId = null,
            TransformedFromInstanceId = null,
            WasTransformed = WasTransformed,
            IsDirectionReversed = IsDirectionReversed,
            IsCombatTemporary = IsCombatTemporary,
            CombatSourceCard = this,
            AttachedStandardPrices = AttachedStandardPrices,
            SizeOverride = SizeOverride,
            BaseTagsOverride = BaseTagsOverride != null ? new List<string>(BaseTagsOverride) : null
        };
        if (PermanentAdd.Count > 0)
            foreach (var (k, v) in PermanentAdd) copy.PermanentAdd[k] = v;
        if (PermanentMult.Count > 0)
            foreach (var (k, v) in PermanentMult) copy.PermanentMult[k] = v;
        if (PermanentAdditiveMult.Count > 0)
            foreach (var (k, v) in PermanentAdditiveMult) copy.PermanentAdditiveMult[k] = v;
        if (HourAdd.Count > 0)
            foreach (var (k, v) in HourAdd) copy.HourAdd[k] = v;
        if (HourMult.Count > 0)
            foreach (var (k, v) in HourMult) copy.HourMult[k] = v;
        if (HourAdditiveMult.Count > 0)
            foreach (var (k, v) in HourAdditiveMult) copy.HourAdditiveMult[k] = v;
        if (DayAdd.Count > 0)
            foreach (var (k, v) in DayAdd) copy.DayAdd[k] = v;
        if (DayMult.Count > 0)
            foreach (var (k, v) in DayMult) copy.DayMult[k] = v;
        if (DayAdditiveMult.Count > 0)
            foreach (var (k, v) in DayAdditiveMult) copy.DayAdditiveMult[k] = v;
        for (int i = 0; i < PermanentExtraEnchantments.Count; i++)
            copy.PermanentExtraEnchantments.Add(PermanentExtraEnchantments[i]);
        for (int i = 0; i < DayExtraEnchantments.Count; i++)
            copy.DayExtraEnchantments.Add(DayExtraEnchantments[i]);
        for (int i = 0; i < HourExtraEnchantments.Count; i++)
            copy.HourExtraEnchantments.Add(HourExtraEnchantments[i]);
        int preservedNonCombatSlots = Math.Max(
            1 + ExtraEnchantments.Count,
            CountNonCombatLayeredEnchantments());
        if (preservedNonCombatSlots > 1)
            copy.RecomputeActiveEnchantmentView(preservedNonCombatSlots);
        if (ExtraTags.Count > 0)
            foreach (var t in ExtraTags) copy.ExtraTags.Add(t);
        if (PermanentRemovedTags.Count > 0)
            foreach (var t in PermanentRemovedTags) copy.PermanentRemovedTags.Add(t);
        if (DayTags.Count > 0)
            foreach (var t in DayTags) copy.DayTags.Add(t);
        if (DayRemovedTags.Count > 0)
            foreach (var t in DayRemovedTags) copy.DayRemovedTags.Add(t);
        if (HourTags.Count > 0)
            foreach (var t in HourTags) copy.HourTags.Add(t);
        if (HourRemovedTags.Count > 0)
            foreach (var t in HourRemovedTags) copy.HourRemovedTags.Add(t);
        if (QuestProgress.Count > 0)
            foreach (var (k, v) in QuestProgress) copy.QuestProgress[k] = v;
        if (CompletedQuests.Count > 0)
            foreach (var c in CompletedQuests) copy.CompletedQuests.Add(c);
        CopyGraftedStateTo(copy);

        // 跳过构造期重复重建，仅在此处一次性 Rebuild（并按需执行 ResetForCombat）
        copy.RebuildTierAndEnchantmentData();
        if (resetImmediately)
            copy.ResetForCombat(null);
        return copy;
    }
}
