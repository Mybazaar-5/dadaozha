using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;

namespace BazaarCore.Combat;

/// <summary>
/// D2-P1-05 / D3-P1-06：零越权扩展快照属性附表（基于 ConditionalWeakTable 稀疏挂载在 CardCooldownFrame 上，随帧 GC 自动回收，不修改 CombatEventLog.cs）。
/// </summary>
public static class CombatSnapshotExtras
{
    private static readonly ConditionalWeakTable<CardCooldownFrame, IReadOnlyDictionary<string, int>> Table = new();
    private static readonly ConditionalWeakTable<CardCooldownFrame, object> TransformedFrames = new();
    private static readonly object TransformedSentinel = new();

    public static void Attach(CardCooldownFrame frame, IReadOnlyDictionary<string, int>? attrs)
    {
        if (frame == null || attrs == null || attrs.Count == 0) return;
        Table.AddOrUpdate(frame, attrs);
    }

    public static bool TryGet(CardCooldownFrame? frame, out IReadOnlyDictionary<string, int>? attrs)
    {
        if (frame != null && Table.TryGetValue(frame, out var found))
        {
            attrs = found;
            return true;
        }
        attrs = null;
        return false;
    }

    /// <summary>标记该快照帧中的卡牌处于变形离场态（与真实禁用/摧毁区分，不修改 CombatEventLog.cs 契约）。</summary>
    public static void MarkTransformed(CardCooldownFrame? frame)
    {
        if (frame == null) return;
        TransformedFrames.AddOrUpdate(frame, TransformedSentinel);
    }

    /// <summary>查询该快照帧中的卡牌是否处于变形离场态。</summary>
    public static bool IsTransformed(CardCooldownFrame? frame)
        => frame != null && TransformedFrames.TryGetValue(frame, out _);
}

/// <summary>待追踪的未完成战斗推进型任务规格（全样本只读共享；无任务卡时不分配）。</summary>
public sealed class CombatTrackedQuestSpec
{
    public string CardInstanceId { get; init; } = string.Empty;
    public string CardTemplateId { get; init; } = string.Empty;
    public string CardName { get; init; } = string.Empty;
    public string QuestKey { get; init; } = string.Empty;
    public string QuestLabel { get; init; } = string.Empty;
    public bool IsAttributeThreshold { get; init; }
    public string? ThresholdAttribute { get; init; }
    public bool IsPveWinFightEnded { get; init; }
    public double CurrentValue { get; init; }
    public double TargetValue { get; init; }
}

/// <summary>
/// 单场战斗模拟的轻量只读任务探针（仅当玩家存在未完成战斗任务卡时传入，默认 null 零分配零分支开销）。
/// 在战中实时采样阈值属性峰值（如永恒火炬 BurnApplyAmount / 生命导管 RegenApplyAmount / 腐朽神像 PoisonApplyAmount）
/// 并在战终汇总本场任务完成态与最终进度，严禁改动任何战斗逻辑或事件预算护栏。
/// </summary>
public sealed class CombatQuestSampleProbe
{
    public IReadOnlyList<CombatTrackedQuestSpec> Specs { get; }
    public bool[] Completed { get; }
    public double[] EndValue { get; }
    public double[] PeakAttributeValue { get; }

    public CombatQuestSampleProbe(IReadOnlyList<CombatTrackedQuestSpec> specs)
    {
        Specs = specs ?? throw new ArgumentNullException(nameof(specs));
        int count = specs.Count;
        Completed = new bool[count];
        EndValue = new double[count];
        PeakAttributeValue = new double[count];
    }

    public void Reset()
    {
        Array.Clear(Completed);
        Array.Clear(EndValue);
        Array.Clear(PeakAttributeValue);
    }
}

/// <summary>
/// 确定性战斗引擎：50ms 固定步长（1:1 对齐官方模拟与前端帧率）、250ms 单能力 ICD 触发队列、Burn/Poison/Regen/Sandstorm 完整结算，
/// 既可给 Bot 毫秒级 Headless 演算，也可输出完整帧时间轴给客户端播放 1:1 战斗演出。
/// </summary>
public static class CombatSimulator
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _healthMaxPercentDamageCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 判断卡牌是否通过 TReferenceValuePlayerAttribute(HealthMax) 计算自身 DamageAmount 或直伤参考值
    /// （如伏击 Ambush、巨石 The Boulder、火药桶 Powder Keg、双重重击 Double Whammy 等百分比最大生命直伤源）。
    /// 此类伤害本身已随目标/自身最大生命等比缩放，在无尽/BossRush 模式下严禁再叠乘 OffenseMultiplierP2，
    /// 否则伏击 30% 最大生命会被乘至 200%~536% 导致开局 0 帧必秒。
    /// </summary>
    internal static bool IsHealthMaxPercentDamageCard(CardInstance? card)
    {
        var tpl = card?.Template;
        if (tpl == null || string.IsNullOrEmpty(tpl.Id))
            return false;

        return _healthMaxPercentDamageCache.GetOrAdd(tpl.Id, static (_, t) =>
        {
            if (t.Auras != null)
            {
                foreach (var aura in t.Auras.Values)
                {
                    var act = aura?.Action;
                    if (act == null) continue;
                    if (string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal)
                        && string.Equals(act.AttributeType, "DamageAmount", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(act.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal)
                        && NodeReferencesPlayerHealthMax(act.GetValueNode(GameDatabaseLoader.JsonOptions)))
                    {
                        return true;
                    }
                }
            }
            if (t.Abilities != null)
            {
                foreach (var ab in t.Abilities.Values)
                {
                    var act = ab?.Action;
                    if (act == null) continue;
                    if (string.Equals(act.Type, "TActionPlayerDamage", StringComparison.Ordinal)
                        && NodeReferencesPlayerHealthMax(act.ReferenceValue))
                    {
                        return true;
                    }
                }
            }
            return false;
        }, tpl);
    }

    private static bool NodeReferencesPlayerHealthMax(RuleNode? node)
    {
        if (node == null) return false;
        if ((string.Equals(node.Type, "TReferenceValuePlayerAttribute", StringComparison.Ordinal)
             || string.Equals(node.Type, "TReferenceValuePlayerAttributeUnscaled", StringComparison.Ordinal))
            && string.Equals(node.AttributeType, "HealthMax", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (node.Modifier != null && NodeReferencesPlayerHealthMax(node.Modifier.Value))
            return true;
        var valNode = node.GetValueNode(GameDatabaseLoader.JsonOptions);
        if (valNode != null && NodeReferencesPlayerHealthMax(valNode))
            return true;
        if (node.ReferenceValue != null && NodeReferencesPlayerHealthMax(node.ReferenceValue))
            return true;
        return false;
    }

    public const int TickMs = 50;
    /// <summary>D1-P2-08 / B121：对齐官方 BazaarConstants.skCombatSimMaxTime（120s / 2:00.00），默认战斗上限统一收口至此常量。</summary>
    public const int OfficialCombatSimMaxTimeMs = 120_000;
    public const int MaxDurationMs = OfficialCombatSimMaxTimeMs;
    /// <summary>D1-P1-18：连发安全上限由 10 提至 50，不截断合法 Shuriken + DoubleTrigger 构筑。</summary>
    public const int MaxMulticastCasts = 50;
    public const int MaxForceUseDepth = 16;
    public const int MaxTickCascadeFires = 32;
    public const int MaxSameTickCardFires = 2;
    public const int MaxDispatchDepth = 24;
    public const int MaxTickImmediateExecs = 64;
    /// <summary>方案 2-B / S-01：单帧非 Immediate 纯数值成长（BypassIcd）队列出队安全预算，防止多附魔高频连锁引发 S-01 扇出死循环。</summary>
    public const int MaxTickStatGainExecs = 64;
    /// <summary>S-01：单帧总触发动作执行预算上限。</summary>
    public const int MaxTickTotalActions = 256;
    /// <summary>S-01 / S-08：单场战斗确定性总动作熔断上限（不依赖非确定性 Stopwatch，保障种子 100% 可复现）。</summary>
    public const int MaxCombatTotalActions = 50_000;
    /// <summary>S-02 / #2793：单场战斗事件流噪音软上限（60k）；超限后先裁高频属性/光环噪音，保留全部可视动作与生命周期事件。</summary>
    public const int MaxCombatEvents = 60_000;
    /// <summary>S-02 / #2793：单场战斗可视动作事件硬上限（90k，覆盖 120s 无尽高频流派，仍远低于 16MB 协议帧上限）。</summary>
    public const int HardMaxCombatEvents = 90_000;
    /// <summary>S-02 / #2793：结构生命周期事件保底额外配额，避免客户端状态机断链（变形/附魔/摧毁/沙暴/战终）。</summary>
    public const int StructuralLifecycleEventReserve = 4_096;
    /// <summary>S-03：沙暴反永动拖时阶梯加速起始时间（150s，严格高于官方 120s 默认上限，常规对局 0..120s 保持 100% 纯净原版沙暴曲线，仅在显式超长覆写模式生效）。</summary>
    public const int AntiStallSandstormStartMs = 150_000;

    // D3-P2-03：官方 VFX 白名单（对齐 ModRuleCatalog.OfficialVfxPresets + GameData.db 原生非 Mod 卡全部 VFXOverrideKey）
    private static readonly HashSet<string> OfficialVfxPresetResolvedSet = BuildOfficialVfxPresetResolvedSet();
    private static readonly ConditionalWeakTable<GameDataRepository, HashSet<string>> RepoVfxKeyWhitelistCache = new();
    // 热点分析优化：缓存每仓库系统级 PlayerEffect 原型（零语义变化、随对象自动回收）
    private static readonly ConditionalWeakTable<GameDataRepository, BasePlayerEffectPrototypes> RepoBasePlayerEffectsCache = new();

    private sealed class BasePlayerEffectPrototypes
    {
        public CardInstance? BaseRage;
        public CardInstance? EnragePortrait;
        public CardInstance? BaseTempo;
        public CardInstance? ReagentsTransformed;
        public CardInstance? GoldGained;
    }

    private static HashSet<string> BuildOfficialVfxPresetResolvedSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ModRuleCatalog.OfficialVfxPresets.Count; i++)
        {
            var resolved = ModRuleCatalog.ResolveOfficialVfxKey(ModRuleCatalog.OfficialVfxPresets[i].Id);
            if (!string.IsNullOrWhiteSpace(resolved))
                set.Add(resolved);
        }
        return set;
    }

    private static HashSet<string> BuildRepoVfxKeyWhitelist(GameDataRepository repo)
    {
        var set = new HashSet<string>(OfficialVfxPresetResolvedSet, StringComparer.OrdinalIgnoreCase);
        static void CollectVfx(VfxConfigData? cfg, HashSet<string> sink)
        {
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.VFXOverrideKey)) return;
            var key = cfg.VFXOverrideKey.Trim();
            if (key.Length <= 160)
                sink.Add(key);
        }

        foreach (var tpl in repo.CardsById.Values)
        {
            if (tpl.IsCustomModCard) continue;
            if (tpl.Abilities != null)
            {
                foreach (var ab in tpl.Abilities.Values)
                    CollectVfx(ab.VFXConfig, set);
            }
            if (tpl.Auras != null)
            {
                foreach (var au in tpl.Auras.Values)
                    CollectVfx(au.VFXConfig, set);
            }
            if (tpl.Enchantments != null)
            {
                foreach (var ench in tpl.Enchantments.Values)
                {
                    if (ench.Abilities != null)
                    {
                        foreach (var ab in ench.Abilities.Values)
                            CollectVfx(ab.VFXConfig, set);
                    }
                    if (ench.Auras != null)
                    {
                        foreach (var au in ench.Auras.Values)
                            CollectVfx(au.VFXConfig, set);
                    }
                }
            }
        }
        return set;
    }

    /// <summary>
    /// D3-P2-03：校验特效键是否属于官方 Addressable 真实 VFX 白名单（预设别名解析后命中官方预设库，或命中 GameData.db 原生非 Mod 卡已登记 VFXOverrideKey）。
    /// </summary>
    public static bool IsValidVfxKey(string? key, GameDataRepository? repo = null)
    {
        var resolved = ModRuleCatalog.ResolveOfficialVfxKey(key);
        if (string.IsNullOrWhiteSpace(resolved) || resolved.Length > 160)
            return false;
        if (repo != null)
        {
            var whitelist = RepoVfxKeyWhitelistCache.GetValue(repo, BuildRepoVfxKeyWhitelist);
            return whitelist.Contains(resolved);
        }
        return OfficialVfxPresetResolvedSet.Contains(resolved);
    }

    private static readonly string[] CustomAttrNames =
    [
        "Custom_0", "Custom_1", "Custom_2", "Custom_3", "Custom_4",
        "Custom_5", "Custom_6", "Custom_7", "Custom_8"
    ];

    /// <summary>D2-P1-05 &amp; 问题 #1：CardCooldownFrame 既有字段之外的全量动态扩展快照属性名清单（完整覆盖 *Crit 爆伤、移除量、抗性与节拍消耗减免）。</summary>
    private static readonly string[] ExtraSnapshotAttrNames =
    [
        "TempoCost", "FlatTempoCostReduction", "PercentTempoCostReduction",
        "JoyApplyAmount", "JoyRemoveAmount", "RageApplyAmount", "RageRemoveAmount",
        "TempoApplyAmount", "TempoRemoveAmount",
        "HasteAmount", "SlowAmount", "FreezeAmount", "ChargeAmount", "ReloadAmount",
        "BurnRemoveAmount", "PoisonRemoveAmount", "ShieldRemoveAmount", "RegenRemoveAmount",
        "DamageCrit", "ShieldCrit", "HealCrit", "BurnCrit", "PoisonCrit", "RegenCrit", "JoyCrit",
        "PercentCooldownReduction", "FlatCooldownReduction", "CooldownDisabled",
        "PercentChargeReduction", "PercentHasteReduction", "PercentSlowReduction", "PercentFreezeReduction",
        "DestroyImmunity", "Tiny"
    ];

    /// <summary>卡牌 *Crit 爆伤属性与其对应输出量级属性的映射表（与 AbilityExecutor.ScaleWithCrit 口径 1:1 对齐）。</summary>
    private static readonly (string CritAttr, string OutputAttr)[] CardCritOutputPairs =
    [
        ("DamageCrit", "DamageAmount"),
        ("ShieldCrit", "ShieldApplyAmount"),
        ("HealCrit", "HealAmount"),
        ("BurnCrit", "BurnApplyAmount"),
        ("PoisonCrit", "PoisonApplyAmount"),
        ("RegenCrit", "RegenApplyAmount"),
        ("JoyCrit", "JoyApplyAmount")
    ];

    /// <summary>同优先级下稳定分区排序键（对齐官方 v1 区域序与局外 CollectTriggerCandidates，彻底消除 Skill(-1) 抢先及 Hand/Stash 槽位混排）。</summary>
    private enum TriggerZoneRank : byte
    {
        PlayerEffect = 0,
        Hand = 1,
        Skill = 2,
        SocketEffect = 3,
        Stash = 4
    }

    /// <summary>D1-P1-09：ICD 队列键携带 IsEnchantmentAbility，隔离附魔技能与基础技能同名 ID。</summary>
    private readonly record struct TriggerQueueKey(string PlayerId, string CardId, string AbilityId, string EnchantmentOwner);
    private readonly record struct IndexedAbility(CardInstance Card, AbilityDefinition Ability, byte ZoneRank, int ZoneOrder, int ActiveOrder);

    /// <summary>
    /// 战斗精准光环依赖追踪器：基于 <see cref="AuraEngine.AuraCompiledMeta"/> 精确区分「全局卡牌属性读」、「仅自身属性读（如 86 个技能的 Self.Custom_0 常量）」、
    /// 「玩家属性读」、「状态/弹药/标签/沙暴依赖」与「RequireExistingOutputAttr 零交叉门控」，消除 120~150 技能局下的大量假阳性全量光环重算。
    /// </summary>
    private sealed class CombatAuraDependencyTracker
    {
        public readonly HashSet<string> GlobalCardAttrs = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<CardInstance, HashSet<string>> SelfOnlyCardAttrs = new(ReferenceEqualityComparer.Instance);
        public readonly HashSet<string> RequireExistingOutputAttrs = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> PlayerAttrs = new(StringComparer.OrdinalIgnoreCase);
        public bool DependsOnCardStatus;
        public bool DependsOnCardAmmo;
        public bool DependsOnCardTags;
        public bool DependsOnSandstorm;
        public bool HasUnknownAura;
        public bool HasTimeAura;
        public bool HasAnyCombatAura;

        public void Rebuild(PlayerState p1, PlayerState p2)
        {
            GlobalCardAttrs.Clear();
            SelfOnlyCardAttrs.Clear();
            RequireExistingOutputAttrs.Clear();
            PlayerAttrs.Clear();
            DependsOnCardStatus = false;
            DependsOnCardAmmo = false;
            DependsOnCardTags = false;
            DependsOnSandstorm = false;
            HasUnknownAura = false;
            HasTimeAura = false;
            HasAnyCombatAura = false;

            ScanSide(p1);
            ScanSide(p2);
        }

        private void ScanSide(PlayerState side)
        {
            ScanList(side.Hand.Cards, inHand: true);
            ScanList(side.Skills, inHand: true);
            ScanList(side.SocketEffects, inHand: true);
            ScanList(side.PlayerEffects, inHand: true);
            ScanList(side.Stash.Cards, inHand: false);
        }

        private void ScanList(List<CardInstance> cards, bool inHand)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                if (card.IsDestroyed || card.IsDisabled || card.ActiveAuras.Count == 0) continue;
                var auras = card.ActiveAuras;
                for (int j = 0; j < auras.Count; j++)
                {
                    var meta = AuraEngine.GetCompiledMeta(auras[j]);
                    if (!meta.WorksInCombat) continue;
                    bool activeInOk = inHand ? meta.ActiveInHand : meta.ActiveInStashCombat;
                    if (!activeInOk || meta.IsSelectionSetTarget) continue;

                    HasAnyCombatAura = true;
                    if (meta.ReadsCardStatus) DependsOnCardStatus = true;
                    if (meta.ReadsCardAmmo) DependsOnCardAmmo = true;
                    if (meta.ReadsCardTags) DependsOnCardTags = true;
                    if (meta.ReadsSandstorm) DependsOnSandstorm = true;
                    if (meta.ReadsUnknown) HasUnknownAura = true;
                    if (meta.ReadsTimeOrRandom) HasTimeAura = true;

                    if (meta.RequireExistingOutputAttr && !string.IsNullOrEmpty(meta.WritesCardAttr))
                        RequireExistingOutputAttrs.Add(meta.WritesCardAttr);

                    var pReads = meta.ReadPlayerAttrs;
                    for (int k = 0; k < pReads.Length; k++)
                    {
                        var pa = PlayerState.NormalizeAttributeName(pReads[k]);
                        if (string.IsNullOrEmpty(pa)) continue;
                        PlayerAttrs.Add(pa);
                        if (pa.Equals("Health", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("MissingHealth", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("HealthPercent", StringComparison.OrdinalIgnoreCase))
                        {
                            // 单向依赖：读 Health/MissingHealth/HealthPercent 受 Health 与 HealthMax 影响；但仅读 HealthMax 的光环绝不受普通扣血 Health 影响
                            PlayerAttrs.Add("Health");
                            PlayerAttrs.Add("HealthMax");
                            PlayerAttrs.Add("MissingHealth");
                            PlayerAttrs.Add("HealthPercent");
                        }
                        else if (pa.Equals("Enraged", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("EnragedDuration", StringComparison.OrdinalIgnoreCase))
                        {
                            PlayerAttrs.Add("Rage");
                            PlayerAttrs.Add("RageMax");
                            PlayerAttrs.Add("Enraged");
                            PlayerAttrs.Add("EnragedDuration");
                            PlayerAttrs.Add("EnragedDurationMax");
                        }
                        else if (pa.Equals("Rage", StringComparison.OrdinalIgnoreCase))
                        {
                            PlayerAttrs.Add("Rage");
                            PlayerAttrs.Add("RageMax");
                        }
                        else if (pa.Equals("TempoGainCooldownMax", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("FlatTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("PercentTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase))
                        {
                            PlayerAttrs.Add("TempoGainCooldownMax");
                            PlayerAttrs.Add("FlatTempoGainCooldownReduction");
                            PlayerAttrs.Add("PercentTempoGainCooldownReduction");
                        }
                    }

                    var gReads = meta.ReadGlobalCardAttrs;
                    for (int k = 0; k < gReads.Length; k++)
                        AddCardAttrWithAliases(GlobalCardAttrs, gReads[k]);

                    var sReads = meta.ReadSelfOnlyCardAttrs;
                    if (sReads.Length > 0)
                    {
                        if (!SelfOnlyCardAttrs.TryGetValue(card, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            SelfOnlyCardAttrs[card] = set;
                        }
                        for (int k = 0; k < sReads.Length; k++)
                            AddCardAttrWithAliases(set, sReads[k]);
                    }
                }
            }
        }

        private static void AddCardAttrWithAliases(HashSet<string> set, string attr)
        {
            set.Add(attr);
            if (attr.Equals("Value", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("SellPrice", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("Value");
                set.Add("SellPrice");
                set.Add("BuyPrice");
            }
            else if (attr.Equals("__HasCooldown", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("__HasCooldown");
                set.Add("CooldownMax");
                set.Add("CooldownDisabled");
            }
            else if (attr.Equals("__HasAmmo", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("__HasAmmo");
                set.Add("AmmoMax");
            }
            else if (attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("PercentCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("CooldownMax");
                set.Add("Cooldown");
                set.Add("FlatCooldownReduction");
                set.Add("PercentCooldownReduction");
                set.Add("CooldownDisabled");
            }
            else if (attr.Equals("TempoCost", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("FlatTempoCostReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("PercentTempoCostReduction", StringComparison.OrdinalIgnoreCase))
            {
                set.Add("TempoCost");
                set.Add("FlatTempoCostReduction");
                set.Add("PercentTempoCostReduction");
            }
        }

        public bool MatchesPlayerAttr(string? attr)
        {
            if (HasUnknownAura) return true;
            if (string.IsNullOrEmpty(attr)) return false;
            string norm = PlayerState.NormalizeAttributeName(attr);
            return !string.IsNullOrEmpty(norm) && PlayerAttrs.Contains(norm);
        }

        public bool MatchesCardAttr(CardInstance? card, string? attr, bool nonNativeOutputAttrTransitioned = true)
        {
            if (HasUnknownAura) return true;
            if (string.IsNullOrEmpty(attr)) return false;
            if (GlobalCardAttrs.Contains(attr)) return true;
            if (card != null && SelfOnlyCardAttrs.TryGetValue(card, out var selfSet) && selfSet.Contains(attr))
                return true;
            if (RequireExistingOutputAttrs.Contains(attr) && nonNativeOutputAttrTransitioned)
            {
                // 若卡牌原生 Base/Enchantment 已具备该属性，则 HasNonAuraAttribute 恒为 true 无需重算；仅非原生属性真实发生有无键跃迁时才标脏
                if (card == null || (!card.BaseAttributes.ContainsKey(attr) && !card.EnchantmentBaseAttributes.ContainsKey(attr)))
                    return true;
            }
            if (DependsOnCardStatus && (attr.Equals("Haste", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Slow", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Flying", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Heated", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase)))
                return true;
            if (DependsOnCardAmmo && attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
                return true;
            if (DependsOnCardTags && (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Flying", StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }
    }

    private sealed class PendingMulticastBatch
    {
        public PlayerState Owner { get; init; } = null!;
        public PlayerState Opponent { get; init; } = null!;
        public CardInstance Card { get; init; } = null!;
        public AbilityDefinition? PrimaryAbility { get; init; }
        public int NextCastNumber { get; set; }
        public int TotalCasts { get; set; }
        public int DelayRemainingMs { get; set; }
        public int LastProcessedTimeMs { get; set; }
        /// <summary>B124：若后续波次串行并入时携带末发必暴（#45），记录对应施放序号（0 表示无）。</summary>
        public int FinalBulletCastNumber { get; set; }
        /// <summary>B124：在 Destroy / Disable / Transform 瞬间标记取消，避免遍历中移位或同帧摧毁+修复导致旧批次复活。</summary>
        public bool IsCancelled { get; set; }
    }

    private sealed class QueuedTrigger
    {
        public PlayerState Owner { get; init; } = null!;
        public PlayerState Opponent { get; init; } = null!;
        public CardInstance OwnerCard { get; init; } = null!;
        public AbilityDefinition Ability { get; init; } = null!;
        public CardInstance? SourceCard { get; init; }
        public CardInstance? TargetCard { get; init; }
        public double AttributeDelta { get; init; }
        public bool AllowWhenDestroyed { get; init; }
        /// <summary>次帧门控：普通非 Immediate 被动最早仅允许在入队下一帧（timeMs + TickMs）出队，杜绝同帧人造立即优先级。</summary>
        public int EligibleTimeMs { get; init; }
        /// <summary>方案 2-B：非 Immediate 纯数值成长（非 Custom_*）次帧出队时免 250ms ICD 节流，受 MaxTickStatGainExecs 预算保护。</summary>
        public bool BypassIcd { get; init; }
        public byte ZoneRank { get; init; }
        public int ZoneOrder { get; init; }
        public int ActiveOrder { get; init; }
        /// <summary>全局单调入队序号，保证同槽多条 BypassIcd 项在 List.Sort 下仍严格维持 FIFO 顺序。</summary>
        public long EnqueueSeq { get; init; }
    }

    private sealed class TimedAttributeExpiry
    {
        public int ExpireTimeMs { get; init; }
        public CardInstance? Card { get; init; }
        public PlayerState? Player { get; init; }
        public string Attribute { get; init; } = string.Empty;
        public string Operation { get; init; } = "Add";
        public double Value { get; init; }
        /// <summary>D1-P1-07：非 0 时走分槽活性列表按 TokenId 无损摘除（0 次逆除法）。</summary>
        public int TokenId { get; init; }
    }

    private sealed class TemporaryTransformFrame
    {
        public PlayerState Owner { get; init; } = null!;
        public CardInstance OriginalCard { get; init; } = null!;
        public List<CardInstance> Replacements { get; init; } = new();
        public string OriginalSection { get; init; } = "Hand";
        public int OriginalSlot { get; init; }
        public bool OriginalWasDestroyed { get; init; }
        public bool OriginalWasDisabled { get; init; }
        public bool Reverted { get; set; }
    }

    private sealed class TimedTransformExpiry
    {
        public int ExpireTimeMs { get; init; }
        public PlayerState Owner { get; init; } = null!;
        public CardInstance OriginalCard { get; init; } = null!;
        public List<CardInstance> Replacements { get; init; } = new();
        public string OriginalSection { get; init; } = "Hand";
        public int OriginalSlot { get; init; }
        public bool OriginalWasDestroyed { get; init; }
        public bool OriginalWasDisabled { get; init; }
        public TemporaryTransformFrame? StackFrame { get; init; }
    }

    private sealed class CardAttrKeyComparer : IEqualityComparer<(CardInstance Card, string Attr)>
    {
        public static readonly CardAttrKeyComparer Instance = new();

        public bool Equals((CardInstance Card, string Attr) x, (CardInstance Card, string Attr) y)
            => ReferenceEquals(x.Card, y.Card) && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((CardInstance Card, string Attr) obj)
            => HashCode.Combine(
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Card),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Attr));
    }

    private sealed class CachedCardSnapshotAttrs
    {
        public int Version = -1;
        public int OwnerCritStamp;
        public int AmmoMax;
        public int CooldownMaxMs;
        public int DamageAmount;
        public int ShieldApplyAmount;
        public int BurnApplyAmount;
        public int PoisonApplyAmount;
        public int HealAmount;
        public int RegenApplyAmount;
        public int CritChance;
        public int Multicast;
        public int Lifesteal;
        public int SellPrice;
        public bool AuraHeated;
        public bool AuraChilled;
        public bool AuraFlying;
        public bool HasActiveCooldown;
        public bool CanCrit;
        public bool DependsOnOwnerCrit;
        public int RawCritChance;
        public IReadOnlyList<string>? Tags;
        public IReadOnlyList<string>? HiddenTags;
        public IReadOnlyList<string>? Heroes;
        public int[]? CustomAttrs;
        public IReadOnlyDictionary<string, int>? ExtraAttrs;
    }

    /// <summary>
    /// 模拟双方完整战斗；设置 <paramref name="recordTimeline"/> 或 <paramref name="recordEvents"/> 为 false 可显著降低无头批量压测开销。
    /// 将 <paramref name="syncPermanentChanges"/> 设为 true 可在战后自动把永久成长/附魔/升阶/任务/变形/衍生卡及永久玩家属性无损回写至 <paramref name="originalP1"/>。
    /// </summary>
    public static CombatResult Simulate(
        GameDataRepository repo,
        PlayerState originalP1,
        PlayerState originalP2,
        int seed = 42,
        string combatType = "PVP",
        bool recordTimeline = true,
        bool recordEvents = true,
        bool syncPermanentChanges = false)
        => Simulate(
            repo,
            originalP1,
            originalP2,
            seed,
            combatType,
            recordTimeline,
            recordEvents,
            syncPermanentChanges,
            modifiers: null,
            sandstormEnabled: true,
            timelineSampleIntervalMs: TickMs);

    /// <summary>
    /// 扩展战斗模拟重载：支持注入突变词条/无尽/Boss 车轮战 <see cref="CombatModifiers"/>、显式沙暴开关、自定义时间轴快照采样间隔
    /// 以及可选零分配流式指标回调 <paramref name="metricsSink"/>（默认 null，普通战斗零额外分配）。
    /// </summary>
    public static CombatResult Simulate(
        GameDataRepository repo,
        PlayerState originalP1,
        PlayerState originalP2,
        int seed,
        string combatType,
        bool recordTimeline,
        bool recordEvents,
        bool syncPermanentChanges,
        CombatModifiers? modifiers,
        bool sandstormEnabled = true,
        int timelineSampleIntervalMs = TickMs,
        IReadOnlyDictionary<string, MechanicDefinition>? mechanicDefinitionsOverride = null,
        IReadOnlyList<ICombatPipelineInterceptor>? pipelineInterceptorsOverride = null,
        ICombatMetricsSink? metricsSink = null,
        bool computePostCombatSyncSummary = true,
        CombatAnomalyCollector? anomalyCollector = null,
        ICombatForensicSink? forensicSink = null,
        CombatQuestSampleProbe? questProbe = null)
    {
        var anomalies = anomalyCollector ?? new CombatAnomalyCollector();
        int tickTotalActions = 0;
        int combatTotalActions = 0;
        var rng = new Random(seed);
        var p1 = originalP1.CloneForCombat();
        var p2 = originalP2.CloneForCombat();
        var gm = repo.GameMode;
        CombatMechanicRuntime? mechanicRuntime = null;
        p1.EnsureExclusionSetInitialized(gm);
        p2.EnsureExclusionSetInitialized(gm);
        EnsureCombatBasePlayerEffect(repo, p1);
        EnsureCombatBasePlayerEffect(repo, p2);

        var mod = modifiers ?? CombatModifiers.None;
        if (mod.P1HextechIds is { Count: > 0 })
        {
            foreach (var hxId in mod.P1HextechIds)
                if (!string.IsNullOrWhiteSpace(hxId)) p1.ActiveHextechIds.Add(hxId.Trim());
        }
        if (mod.P2HextechIds is { Count: > 0 })
        {
            foreach (var hxId in mod.P2HextechIds)
                if (!string.IsNullOrWhiteSpace(hxId)) p2.ActiveHextechIds.Add(hxId.Trim());
        }
        if (mod.P1CircularBoard) p1.Hand.IsCircular = true;
        if (mod.P2CircularBoard) p2.Hand.IsCircular = true;
        bool effectiveSandstormEnabled = sandstormEnabled && mod.SandstormEnabled;
        int effectiveSampleInterval = Math.Max(TickMs, mod.TimelineSampleIntervalMs ?? timelineSampleIntervalMs);

        // P0-03：开战前双方生命上限修正一律在 double 域单次写入 DurationTarget.Combat 临时层，绝不覆写永久 Attributes["HealthMax"]
        if (Math.Abs(mod.HealthMultiplierP1 - 1.0) > 1e-6)
        {
            double baseEff1 = p1.GetAttribute("HealthMax");
            double mult1 = SafeMath.ClampFinite(mod.HealthMultiplierP1, 0.01, 1000.0, 1.0);
            double targetEff1 = SafeMath.ClampFinite(baseEff1 * mult1, 1.0, EndlessTowerScaler.MaxEnemyHealthCap, Math.Max(1.0, baseEff1));
            double effectiveMult1 = baseEff1 > 1e-9 ? (targetEff1 / baseEff1) : 1.0;
            p1.ModifyAttribute("HealthMax", "Multiply", effectiveMult1, DurationTarget.Combat);
            p1.CurrentHealth = p1.HealthMax;
        }
        if (Math.Abs(mod.HealthMultiplierP2 - 1.0) > 1e-6)
        {
            int cap = Math.Max(1, mod.EnemyHealthCap);
            double baseEff2 = p2.GetAttribute("HealthMax");
            double mult2 = SafeMath.ClampFinite(mod.HealthMultiplierP2, 0.01, 1000.0, 1.0);
            double targetEff2 = SafeMath.ClampFinite(baseEff2 * mult2, 1.0, cap, Math.Max(1.0, baseEff2));
            double effectiveMult2 = baseEff2 > 1e-9 ? (targetEff2 / baseEff2) : 1.0;
            p2.ModifyAttribute("HealthMax", "Multiply", effectiveMult2, DurationTarget.Combat);
            p2.CurrentHealth = p2.HealthMax;
        }

        // H3 战前海克斯统一快照光环 & H4 战中海克斯事件运行时（全部内置 ICD >= 250ms / 单场上限）
        HextechCombatEngine.ApplyPreCombatAuras(p1, p2, mod, repo, rng);
        var hexRuntime = HextechCombatRuntime.Create(p1, p2, mod);
        hexRuntime?.OnCombatStart(0);
        bool currentCastIsFinalBullet = false;

        int icdMs = Math.Max(100, gm.CombatSimEffectDelay);
        int effectDelayMs = Math.Max(TickMs, gm.CombatSimEffectDelay > 0 ? gm.CombatSimEffectDelay : 250);

        var events = recordEvents ? new List<CombatEvent>() : new List<CombatEvent>(0);
        var timeline = recordTimeline ? new List<CombatTickState>() : new List<CombatTickState>(0);
        int execChainSeq = 0;
        var frameReadyCards = new List<(PlayerState Owner, PlayerState Opp, CardInstance Card, int PriorityRank, int SideIndex, PendingMulticastBatch? MulticastBatch)>(16);
        bool deferAuraFlushDuringStatGainBatch = false;
        var snapshotAttrCache = recordTimeline ? new Dictionary<CardInstance, CachedCardSnapshotAttrs>(ReferenceEqualityComparer.Instance) : null;
        double p1DmgTotal = 0, p2DmgTotal = 0;
        double p1ShieldTotal = 0, p2ShieldTotal = 0;

        var icdReadyTime = new Dictionary<TriggerQueueKey, int>();
        var triggerQueues = new Dictionary<TriggerQueueKey, Queue<QueuedTrigger>>();
        var abilityLimitUsage = new Dictionary<(string CardId, AbilityDefinition Ability), int>();
        int queuedTriggerTotal = 0;

        bool TryReserveAbilityLimit(CardInstance limitCard, AbilityDefinition limitAb)
        {
            int? maxTriggers = AbilityExecutor.ResolveEffectiveAbilityLimit(limitCard, limitAb);
            if (!maxTriggers.HasValue) return true;
            var lKey = (limitCard.InstanceId, limitAb);
            int used = abilityLimitUsage.GetValueOrDefault(lKey, 0);
            if (used >= maxTriggers.Value) return false;
            abilityLimitUsage[lKey] = used + 1;
            return true;
        }

        void ReleaseAbilityLimit(CardInstance limitCard, AbilityDefinition limitAb)
        {
            if (limitAb.Limit is not > 0) return;
            var lKey = (limitCard.InstanceId, limitAb);
            if (abilityLimitUsage.TryGetValue(lKey, out int used) && used > 0)
                abilityLimitUsage[lKey] = used - 1;
        }
        long triggerEnqueueSeq = 0;
        bool readyBatchP1First = true;
        var readyBatch = new List<(TriggerQueueKey Key, QueuedTrigger Item, int PrevReadyAt)>();
        // 全局跨阵营优先级与分区稳定排序：PriorityRank -> Side(IsP1FirstForTick) -> ZoneRank -> ZoneOrder -> InstanceId -> ActiveOrder -> Ability.Id -> IsEnchantmentAbility -> EnqueueSeq
        Comparison<(TriggerQueueKey Key, QueuedTrigger Item, int PrevReadyAt)> readyBatchComparison = (a, b) =>
        {
            int prioCmp = GetAbilityPriorityRank(a.Item.Ability.Priority).CompareTo(GetAbilityPriorityRank(b.Item.Ability.Priority));
            if (prioCmp != 0) return prioCmp;
            int aSide = ReferenceEquals(a.Item.Owner, p1) ? 0 : 1;
            int bSide = ReferenceEquals(b.Item.Owner, p1) ? 0 : 1;
            if (aSide != bSide)
                return readyBatchP1First ? aSide.CompareTo(bSide) : bSide.CompareTo(aSide);
            int zoneCmp = a.Item.ZoneRank.CompareTo(b.Item.ZoneRank);
            if (zoneCmp != 0) return zoneCmp;
            int orderCmp = a.Item.ZoneOrder.CompareTo(b.Item.ZoneOrder);
            if (orderCmp != 0) return orderCmp;
            int instCmp = string.CompareOrdinal(a.Item.OwnerCard.InstanceId, b.Item.OwnerCard.InstanceId);
            if (instCmp != 0) return instCmp;
            int activeCmp = a.Item.ActiveOrder.CompareTo(b.Item.ActiveOrder);
            if (activeCmp != 0) return activeCmp;
            int idCmp = string.CompareOrdinal(a.Item.Ability.Id, b.Item.Ability.Id);
            if (idCmp != 0) return idCmp;
            int enchCmp = string.CompareOrdinal(a.Key.EnchantmentOwner, b.Key.EnchantmentOwner);
            if (enchCmp != 0) return enchCmp;
            return a.Item.EnqueueSeq.CompareTo(b.Item.EnqueueSeq);
        };
        var pendingMulticasts = new List<PendingMulticastBatch>();
        var handSnapshot = new List<CardInstance>(16);
        var timedExpiries = new List<TimedAttributeExpiry>();
        var timedTransformExpiries = new List<TimedTransformExpiry>();
        var temporaryTransformStack = new List<TemporaryTransformFrame>();
        var temporaryTransforms = new List<CombatTemporaryTransformRecord>();
        // 懒分配追踪战中发生附魔变更的战前活卡（不依赖 recordEvents，原生兼容同步 PvP 缓存命中且无附魔战局零分配）
        Dictionary<(string OwnerPlayerId, string CardInstanceId), (CardInstance SimCard, string? LastCombatEnchantment)>? combatEnchantChanges = null;
        var prevAuraTargets = recordEvents
            ? new Dictionary<(string SourceCardId, string AuraId), (HashSet<string> CardIds, HashSet<string> PlayerIds)>()
            : null;
        var activeExec = new ActiveExecutionState();

        var p1TriggerIndex = new Dictionary<string, List<IndexedAbility>>(StringComparer.Ordinal);
        var p2TriggerIndex = new Dictionary<string, List<IndexedAbility>>(StringComparer.Ordinal);
        Dictionary<string, List<IndexedAbility>>? p1CardAttrIndex = null;
        Dictionary<string, List<IndexedAbility>>? p2CardAttrIndex = null;
        Dictionary<string, List<IndexedAbility>>? p1PlayerAttrIndex = null;
        Dictionary<string, List<IndexedAbility>>? p2PlayerAttrIndex = null;
        bool hasAnyCooldownMaxWatcher = false;
        bool triggerIndexDirty = true;
        int indexedCardTotal = -1;
        bool p1HasQuests = false;
        bool p2HasQuests = false;
        int questDispatchDepth = 0;
        int forceUseDepth = 0;
        int dispatchDepth = 0;
        int tickCascadeFires = 0;
        int tickImmediateExecs = 0;
        int tickStatGainExecs = 0;
        int auraRecalcDepth = 0;
        var auraTracker = new CombatAuraDependencyTracker();
        var combatAuraPlanCache = new AuraEngine.CombatAuraPlanCache();
        var combatAuraInputVersions = new AuraEngine.CombatAuraInputVersions();
        var knownNonNativeOutputAttrKeys = new HashSet<(CardInstance Card, string Attr)>(CardAttrKeyComparer.Instance);
        bool auraDirty = false;

        // 轻量打野任务探针绑定（questProbe == null 时零分配、零采样开销）
        CardInstance?[]? probeSimCards = null;
        bool probeHasThresholdSpecs = false;
        if (questProbe != null && questProbe.Specs.Count > 0)
        {
            int qn = questProbe.Specs.Count;
            probeSimCards = new CardInstance?[qn];
            static CardInstance? FindSimCardByOrigId(PlayerState side, string origInstanceId)
            {
                for (int i = 0; i < side.Hand.Cards.Count; i++)
                {
                    var c = side.Hand.Cards[i];
                    if (string.Equals(c.InstanceId, origInstanceId, StringComparison.Ordinal)
                        || string.Equals(c.CombatSourceCard?.InstanceId, origInstanceId, StringComparison.Ordinal))
                        return c;
                }
                for (int i = 0; i < side.Stash.Cards.Count; i++)
                {
                    var c = side.Stash.Cards[i];
                    if (string.Equals(c.InstanceId, origInstanceId, StringComparison.Ordinal)
                        || string.Equals(c.CombatSourceCard?.InstanceId, origInstanceId, StringComparison.Ordinal))
                        return c;
                }
                for (int i = 0; i < side.Skills.Count; i++)
                {
                    var c = side.Skills[i];
                    if (string.Equals(c.InstanceId, origInstanceId, StringComparison.Ordinal)
                        || string.Equals(c.CombatSourceCard?.InstanceId, origInstanceId, StringComparison.Ordinal))
                        return c;
                }
                return null;
            }
            for (int qi = 0; qi < qn; qi++)
            {
                var spec = questProbe.Specs[qi];
                probeSimCards[qi] = FindSimCardByOrigId(p1, spec.CardInstanceId);
                if (spec.IsAttributeThreshold)
                {
                    probeHasThresholdSpecs = true;
                    questProbe.PeakAttributeValue[qi] = spec.CurrentValue;
                }
            }
        }

        void SampleQuestProbePeaks()
        {
            if (probeSimCards == null || !probeHasThresholdSpecs || questProbe == null) return;
            for (int qi = 0; qi < probeSimCards.Length; qi++)
            {
                var spec = questProbe.Specs[qi];
                if (!spec.IsAttributeThreshold || string.IsNullOrEmpty(spec.ThresholdAttribute)) continue;
                var sc = probeSimCards[qi];
                if (sc == null || sc.IsDestroyed) continue;
                double curVal = sc.GetAttribute(spec.ThresholdAttribute, gm.StandardPrices);
                if (curVal > questProbe.PeakAttributeValue[qi])
                    questProbe.PeakAttributeValue[qi] = curVal;
            }
        }
        int combatAuraSeed = AuraEngine.DeriveDeterministicAuraSeed(seed);
        var combatAuraRandomLocks = new AuraEngine.AuraRandomLockState();
        var combatCyclicAuraState = new AuraEngine.CyclicAuraState();
        var cardOwnerMap = new Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>(ReferenceEqualityComparer.Instance);
        var skillInstanceIds = new HashSet<string>(StringComparer.Ordinal);
        bool ownerMapDirty = true;
        var currentAuraSnapMap = recordEvents
            ? new Dictionary<(string SourceCardId, string AuraId), (HashSet<string> CardIds, HashSet<string> PlayerIds)>()
            : null;
        var auraSnapBagPool = recordEvents
            ? new Stack<(HashSet<string> CardIds, HashSet<string> PlayerIds)>()
            : null;
        var activeFiringCards = new HashSet<CardInstance>(ReferenceEqualityComparer.Instance);
        var tickCardFireCounts = new Dictionary<CardInstance, int>(ReferenceEqualityComparer.Instance);
        var lastCooldownFireMs = new Dictionary<CardInstance, int>(ReferenceEqualityComparer.Instance);
        var lastCardCastMs = new Dictionary<CardInstance, int>(ReferenceEqualityComparer.Instance);
        // 高频主循环缓存：按 CardInstance.AttributeVersion 缓存有效冷却上限与弹药上限（零行为变化，省去每 50ms 帧重复 6 层字典查询）
        var cardTickCache = new Dictionary<CardInstance, (int Version, int AmmoMax, int CooldownMaxMs)>(ReferenceEqualityComparer.Instance);
        bool tempoIntervalDirty = true;
        int cachedP1TempoIntervalMs = int.MaxValue;
        int cachedP2TempoIntervalMs = int.MaxValue;
        RuleExecutionContext p1BaseCtx = null!;
        RuleExecutionContext p2BaseCtx = null!;

        bool sandstormWarned = false;
        bool sandstormActive = false;
        bool sandstormForceStarted = false;
        bool sandstormPendingImmediateTick = false;
        int sandstormWarnMs = Math.Max(0, gm.Sandstorm.CountdownStartTime + mod.SandstormStartOffsetMs);
        int sandstormStartMs = Math.Max(0, gm.Sandstorm.CountdownStartTime + gm.Sandstorm.CountdownDuration + mod.SandstormStartOffsetMs); // 默认 30,000ms
        int sandstormElapsedMs = 0;
        int sandstormCurrentRate = gm.Sandstorm.BaseTickRate; // 250ms
        int sandstormNextDmg = gm.Sandstorm.BaseDamage;       // 1
        int effectiveMinCooldownFloorP1Ms = mod.GetEffectiveMinCooldownFloorMs(isP2: false);
        int effectiveMinCooldownFloorP2Ms = mod.GetEffectiveMinCooldownFloorMs(isP2: true);
        double effectiveModCdrP1 = mod.GetEffectiveCooldownReductionPct(isP2: false);
        double effectiveModCdrP2 = mod.GetEffectiveCooldownReductionPct(isP2: true);

        int nextBurnTickMs = 500;
        int nextPoisonTickMs = 1000;
        bool endlessOpeningGuardActive = EndlessOpeningGuard.IsActive(mod.IsEndlessMode, mod.EndlessOpeningGuardDay);
        int nextRegenTickMs = 1000;
        int nextPeriodicFreezeMs = (mod.PeriodicFreezeIntervalMs > 0 && mod.PeriodicFreezeDurationMs > 0)
            ? mod.PeriodicFreezeIntervalMs
            : int.MaxValue;
        // P0-22：通用数据驱动周期性自定义突变词条计时器（无周期词条时 null 零分配）
        int[]? nextPeriodicMutatorMs = null;
        if (mod.PeriodicEffects.Count > 0)
        {
            nextPeriodicMutatorMs = new int[mod.PeriodicEffects.Count];
            for (int pi = 0; pi < mod.PeriodicEffects.Count; pi++)
                nextPeriodicMutatorMs[pi] = Math.Max(0, mod.PeriodicEffects[pi].TriggerAfterMs);
        }

        // V4 奇境探险核心机制运行态（环形棋盘首尾充能、开局/周期延迟齐爆、3s 冷却过半×2、Boss 换位充能、四维背包隔空代打）
        int p1CircularAdjacentChargeMs = Math.Clamp(mod.P1CircularAdjacentChargeMs, 0, 3000);
        int p2CircularAdjacentChargeMs = Math.Clamp(mod.P2CircularAdjacentChargeMs, 0, 3000);
        int p1CircularChargeNextAllowedMs = 0;
        int p2CircularChargeNextAllowedMs = 0;
        int p1CircularChargeTriggers = 0;
        int p2CircularChargeTriggers = 0;
        const int MaxCircularChargeTriggersPerSide = 30;

        int p1LagBurstMs = Math.Clamp(mod.P1OpeningLagBurstMs, 0, 3000);
        double p1LagBoostPct = double.IsFinite(mod.P1OpeningLagBoostPct) ? Math.Clamp(mod.P1OpeningLagBoostPct, 0.0, 200.0) : 0.0;
        int p1LagPeriodicMs = mod.P1PeriodicLagBurstIntervalMs > 0 ? Math.Clamp(mod.P1PeriodicLagBurstIntervalMs, 1000, 30000) : 0;

        int p2LagBurstMs = Math.Clamp(mod.P2OpeningLagBurstMs, 0, 3000);
        double p2LagBoostPct = double.IsFinite(mod.P2OpeningLagBoostPct) ? Math.Clamp(mod.P2OpeningLagBoostPct, 0.0, 200.0) : 0.0;
        int p2LagPeriodicMs = mod.P2PeriodicLagBurstIntervalMs > 0 ? Math.Clamp(mod.P2PeriodicLagBurstIntervalMs, 1000, 30000) : 0;

        int p1HalfChargedIntervalMs = mod.P1HalfChargedMulticastIntervalMs > 0 ? Math.Clamp(mod.P1HalfChargedMulticastIntervalMs, 1000, 15000) : 0;
        int p2HalfChargedIntervalMs = mod.P2HalfChargedMulticastIntervalMs > 0 ? Math.Clamp(mod.P2HalfChargedMulticastIntervalMs, 1000, 15000) : 0;
        int nextP1HalfChargedMs = p1HalfChargedIntervalMs > 0 ? p1HalfChargedIntervalMs : int.MaxValue;
        int nextP2HalfChargedMs = p2HalfChargedIntervalMs > 0 ? p2HalfChargedIntervalMs : int.MaxValue;
        int p1HalfChargedTriggers = 0;
        int p2HalfChargedTriggers = 0;
        const int MaxHalfChargedTriggersPerSide = 25;

        int bossSwapIntervalMs = mod.BossSwapPlayerIntervalMs > 0 ? Math.Clamp(mod.BossSwapPlayerIntervalMs, 500, 15000) : 0;
        int bossSwapChargeMs = Math.Clamp(mod.BossSwapChargeMs, 0, 5000);
        int nextBossSwapMs = bossSwapIntervalMs > 0 ? bossSwapIntervalMs : int.MaxValue;
        int bossSwapTriggerCount = 0;
        const int MaxBossSwapTriggersPerCombat = 60;

        int p1ProxyStashIntervalMs = 0;
        int p2ProxyStashIntervalMs = 0;
        int nextP1ProxyStashMs = int.MaxValue;
        int nextP2ProxyStashMs = int.MaxValue;
        CardInstance? p1ProxyStashSourceCard = null;
        CardInstance? p2ProxyStashSourceCard = null;
        int p1ProxyStashTriggers = 0;
        int p2ProxyStashTriggers = 0;
        const int MaxProxyStashTriggersPerSide = 25;
        IReadOnlyList<CardInstance>? cachedClonedModP1Stash = null;

        int nextSnapshotWindowEndMs = effectiveSampleInterval;
        int p1TempoElapsedMs = 0;
        int p2TempoElapsedMs = 0;
        int timeMs = 0;

        const int MaxDeathTriggersPerPlayerPerFight = 20;
        const int MaxDeathTriggersPerPlayerPerTick = 4;
        int p1DeathTriggerCount = 0;
        int p2DeathTriggerCount = 0;
        int p1Overkill = 0;
        int p2Overkill = 0;
        bool fightStarted = false;

        void EnsureCardOwnerMap()
        {
            if (!ownerMapDirty) return;
            cardOwnerMap.Clear();
            skillInstanceIds.Clear();
            static void IndexSide(
                PlayerState side,
                Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> map,
                HashSet<string> skills)
            {
                var hand = side.Hand.Cards;
                for (int i = 0; i < hand.Count; i++)
                {
                    var c = hand[i];
                    map[c] = new RuleExecutionContext.CardOwnerLocation(side, 0);
                    if (c.Template.Type == "Skill") skills.Add(c.InstanceId);
                }
                var stash = side.Stash.Cards;
                for (int i = 0; i < stash.Count; i++)
                    map[stash[i]] = new RuleExecutionContext.CardOwnerLocation(side, 1);
                var sk = side.Skills;
                for (int i = 0; i < sk.Count; i++)
                {
                    var c = sk[i];
                    map[c] = new RuleExecutionContext.CardOwnerLocation(side, 2);
                    skills.Add(c.InstanceId);
                }
                var se = side.SocketEffects;
                for (int i = 0; i < se.Count; i++)
                    map[se[i]] = new RuleExecutionContext.CardOwnerLocation(side, 3);
                var pe = side.PlayerEffects;
                for (int i = 0; i < pe.Count; i++)
                    map[pe[i]] = new RuleExecutionContext.CardOwnerLocation(side, 4);
                var snap = side.CombatStashSnapshot;
                if (snap != null)
                {
                    for (int i = 0; i < snap.Count; i++)
                    {
                        var sc = snap[i];
                        if (sc != null)
                            map[sc] = new RuleExecutionContext.CardOwnerLocation(side, 1);
                    }
                }
            }
            IndexSide(p1, cardOwnerMap, skillInstanceIds);
            IndexSide(p2, cardOwnerMap, skillInstanceIds);
            ownerMapDirty = false;
            if (p1BaseCtx != null) p1BaseCtx.CardOwnerMap = cardOwnerMap;
            if (p2BaseCtx != null) p2BaseCtx.CardOwnerMap = cardOwnerMap;
        }

        void InvalidateCardOwnerMap()
        {
            // 原地立即重建 cardOwnerMap（同一 Dictionary 实例），确保正在执行的子 RuleExecutionContext（如 TActionAnd 后续步骤）零窗口期即刻可见最新归属与新生成卡
            ownerMapDirty = true;
            EnsureCardOwnerMap();
        }

        PlayerState? FindCardOwnerFast(CardInstance? card, bool activeBoardOnly = false)
        {
            if (card == null) return null;
            EnsureCardOwnerMap();
            if (cardOwnerMap.TryGetValue(card, out var loc))
            {
                if (!activeBoardOnly || loc.Section == 0 || loc.Section == 2)
                    return loc.Owner;
                return null;
            }
            if (p1.Hand.Cards.Contains(card) || p1.Skills.Contains(card)
                || (!activeBoardOnly && (p1.Stash.Cards.Contains(card) || p1.SocketEffects.Contains(card) || p1.PlayerEffects.Contains(card))))
                return p1;
            if (p2.Hand.Cards.Contains(card) || p2.Skills.Contains(card)
                || (!activeBoardOnly && (p2.Stash.Cards.Contains(card) || p2.SocketEffects.Contains(card) || p2.PlayerEffects.Contains(card))))
                return p2;
            return null;
        }

        int GetPlayerSide(PlayerState? side) => ReferenceEquals(side, p1) ? 0 : 1;

        int GetCardSide(CardInstance? card, int fallbackSide)
        {
            var owner = FindCardOwnerFast(card);
            if (owner != null) return ReferenceEquals(owner, p1) ? 0 : 1;
            return fallbackSide;
        }

        static void ClampSideAmmo(PlayerState side)
        {
            for (int i = 0; i < side.Hand.Cards.Count; i++)
            {
                var c = side.Hand.Cards[i];
                int maxAmmo = c.EffectiveAmmoMax;
                c.CurrentAmmo = Math.Clamp(c.CurrentAmmo, 0, maxAmmo);
            }
            for (int i = 0; i < side.Stash.Cards.Count; i++)
            {
                var c = side.Stash.Cards[i];
                int maxAmmo = c.EffectiveAmmoMax;
                c.CurrentAmmo = Math.Clamp(c.CurrentAmmo, 0, maxAmmo);
            }
        }

        // 开战首轮光环结算专用：将双侧 Hand/Stash 弹药补满至光环后有效上限（仅开战收敛期调用，战中常规重算保持 ClampSideAmmo 不误回满已耗弹药）
        static bool RefillSideAmmoToMax(PlayerState side)
        {
            bool anyChanged = false;
            for (int i = 0; i < side.Hand.Cards.Count; i++)
            {
                var c = side.Hand.Cards[i];
                int prev = c.CurrentAmmo;
                c.RefillAmmoToMax();
                if (c.CurrentAmmo != prev)
                    anyChanged = true;
            }
            for (int i = 0; i < side.Stash.Cards.Count; i++)
            {
                var c = side.Stash.Cards[i];
                int prev = c.CurrentAmmo;
                c.RefillAmmoToMax();
                if (c.CurrentAmmo != prev)
                    anyChanged = true;
            }
            return anyChanged;
        }

        static void SyncEnragedState(PlayerState side)
        {
            // 修复 P0-03：狂暴态仅写入战斗临时层 CombatAdd（PlayerState.GetAttribute 同时直接派生 EnragedRemainingMs），绝不污染永久 Attributes
            if (side.EnragedRemainingMs > 0)
            {
                side.CombatAdd["Enraged"] = 1.0;
                side.CombatAdd["EnragedDuration"] = side.EnragedRemainingMs;
            }
            else
            {
                side.CombatAdd.Remove("Enraged");
                side.CombatAdd.Remove("EnragedDuration");
            }
        }

        void RefreshCombatAuraDependencyMask()
        {
            auraTracker.Rebuild(p1, p2);
            combatAuraPlanCache.InvalidateAll();
            knownNonNativeOutputAttrKeys.Clear();
            if (auraTracker.RequireExistingOutputAttrs.Count > 0)
            {
                void SeedKnownOutputKeys(List<CardInstance> list)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var c = list[i];
                        foreach (var reqAttr in auraTracker.RequireExistingOutputAttrs)
                        {
                            if (!c.BaseAttributes.ContainsKey(reqAttr)
                                && !c.EnchantmentBaseAttributes.ContainsKey(reqAttr)
                                && c.HasNonAuraAttribute(reqAttr))
                            {
                                knownNonNativeOutputAttrKeys.Add((c, reqAttr));
                            }
                        }
                    }
                }
                SeedKnownOutputKeys(p1.Hand.Cards);
                SeedKnownOutputKeys(p2.Hand.Cards);
                if (p1.Stash.Cards.Count > 0) SeedKnownOutputKeys(p1.Stash.Cards);
                if (p2.Stash.Cards.Count > 0) SeedKnownOutputKeys(p2.Stash.Cards);
            }
        }

        void RecalculateCombatAurasIfDynamic()
        {
            // 声明式自定义机制的所有属性/状态/计数器改写均已通过 host 回调精准标脏或显式重算；
            // HasTimeAura（读时间/随机）仅在每 50ms 帧推进时标脏一次，严禁在同一 timeMs 内对 200+ 技能局空转重算；
            // 仅存在真正不可静态分析的 Unknown 光环或 C# 管线拦截器时才保守全量标脏。
            if (auraTracker.HasUnknownAura || (mechanicRuntime != null && mechanicRuntime.HasCustomInterceptors))
                auraDirty = true;
            FlushDirtyAurasIfNeeded();
        }

        void MarkPlayerAttrDirty(string? attr)
        {
            if (auraTracker.MatchesPlayerAttr(attr))
                auraDirty = true;
        }

        void MarkCardAttrDirty(CardInstance? card, string? attr)
        {
            if (string.IsNullOrEmpty(attr)) return;
            combatAuraInputVersions.BumpCardAttr(attr);
            if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            {
                combatAuraInputVersions.BumpTiny();
                combatAuraPlanCache.InvalidateStaticStaging();
            }
            bool nonNativeOutputTransitioned = false;
            if (auraTracker.RequireExistingOutputAttrs.Contains(attr))
            {
                if (card == null)
                {
                    nonNativeOutputTransitioned = true;
                }
                else if (!card.BaseAttributes.ContainsKey(attr) && !card.EnchantmentBaseAttributes.ContainsKey(attr))
                {
                    bool hasNow = card.HasNonAuraAttribute(attr);
                    nonNativeOutputTransitioned = hasNow
                        ? knownNonNativeOutputAttrKeys.Add((card, attr))
                        : knownNonNativeOutputAttrKeys.Remove((card, attr));
                }
                if (nonNativeOutputTransitioned)
                {
                    combatAuraInputVersions.BumpOutputAttrSchema();
                    combatAuraPlanCache.InvalidateStaticStaging();
                }
            }
            if (auraTracker.MatchesCardAttr(card, attr, nonNativeOutputTransitioned))
                auraDirty = true;
        }

        void MarkCardStatusDirty()
        {
            if (auraTracker.DependsOnCardStatus || auraTracker.HasUnknownAura)
                auraDirty = true;
        }

        void MarkCardAmmoDirty()
        {
            combatAuraInputVersions.BumpAmmo();
            if (auraTracker.DependsOnCardAmmo || auraTracker.HasUnknownAura)
                auraDirty = true;
        }

        void FlushDirtyAurasIfNeeded(bool emitFlyingTriggers = true)
        {
            if (!auraDirty) return;
            auraDirty = false;
            RecalculateCombatAuras(emitFlyingTriggers, allowCyclicStep: true, fromDirtyFlush: true);
            ClampSideAmmo(p1);
            ClampSideAmmo(p2);
        }

        (int AmmoMax, int CooldownMaxMs) GetCachedCardTickStats(CardInstance card, PlayerState owner)
        {
            int ver = card.AttributeVersion;
            if (cardTickCache.TryGetValue(card, out var cached) && cached.Version == ver)
                return (cached.AmmoMax, cached.CooldownMaxMs);

            int ammoMax = card.EffectiveAmmoMax;
            int cdMax = GetEffectiveCardCooldownMaxMs(card, owner);
            cardTickCache[card] = (ver, ammoMax, cdMax);
            return (ammoMax, cdMax);
        }

        int GetEffectiveCardCooldownMaxMs(CardInstance card, PlayerState owner)
        {
            bool isP2 = ReferenceEquals(owner, p2);
            double totalModCdr = isP2 ? effectiveModCdrP2 : effectiveModCdrP1;
            int sideMinFloor = isP2 ? effectiveMinCooldownFloorP2Ms : effectiveMinCooldownFloorP1Ms;
            int cd = ComputeEffectiveCardCooldownMaxMs(card, totalModCdr, sideMinFloor);
            return cd > 0 ? cd : sideMinFloor;
        }

        void HandleAuraFlyingTransition(AuraEngine.AuraFlyingTransition tr)
        {
            if (metricsSink != null)
            {
                int ownerSide = GetPlayerSide(tr.Owner);
                metricsSink.OnControl(
                    timeMs,
                    ownerSide,
                    ownerSide,
                    CombatControlKind.FlyingChanged,
                    tr.StartedFlying ? 1 : 0,
                    tr.SourceCard?.InstanceId,
                    tr.TargetCard.InstanceId,
                    activeExec.TriggerSourceCardInstanceId);
            }
            if (recordEvents)
            {
                Emit(new CombatEvent
                {
                    TimeMs = timeMs,
                    Type = CombatEventType.FlyingChanged,
                    SourcePlayerId = tr.Owner.PlayerId,
                    TargetPlayerId = tr.Owner.PlayerId,
                    SourceCardInstanceId = tr.SourceCard?.InstanceId,
                    TargetCardInstanceId = tr.TargetCard.InstanceId,
                    Value = tr.StartedFlying ? 1 : 0,
                    ActionType = "TAuraActionCardModifyAttribute"
                });
            }
            if (tr.StartedFlying)
            {
                DispatchEvent("TTriggerOnCardStartedFlying", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner);
                DispatchEvent("TTriggerOnCardStartsFlying", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner);
                DispatchEvent("TTriggerOnCardAttributeChanged", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner, "Flying", 0, 1);
            }
            else
            {
                DispatchEvent("TTriggerOnCardStoppedFlying", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner);
                DispatchEvent("TTriggerOnCardAttributeChanged", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner, "Flying", 1, 0);
            }
        }

        void HandleAuraSnapshot(IReadOnlyList<AuraEngine.AuraEffectTargetsSnapshot> snapshots)
        {
            if (prevAuraTargets == null || currentAuraSnapMap == null || auraSnapBagPool == null) return;
            foreach (var bag in currentAuraSnapMap.Values)
            {
                bag.CardIds.Clear();
                bag.PlayerIds.Clear();
                auraSnapBagPool.Push(bag);
            }
            currentAuraSnapMap.Clear();

            for (int i = 0; i < snapshots.Count; i++)
            {
                var snap = snapshots[i];
                var key = (snap.SourceCardInstanceId, snap.AuraId);
                if (!currentAuraSnapMap.TryGetValue(key, out var bag))
                {
                    bag = auraSnapBagPool.Count > 0
                        ? auraSnapBagPool.Pop()
                        : (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                    currentAuraSnapMap[key] = bag;
                }
                for (int c = 0; c < snap.TargetCardInstanceIds.Count; c++)
                    bag.CardIds.Add(snap.TargetCardInstanceIds[c]);
                for (int p = 0; p < snap.TargetPlayerIds.Count; p++)
                    bag.PlayerIds.Add(snap.TargetPlayerIds[p]);
            }

            // 1. 检测消失或目标减少的光环
            List<(string SourceCardId, string AuraId)>? keysToRemove = null;
            foreach (var (key, prevBag) in prevAuraTargets)
            {
                if (!currentAuraSnapMap.TryGetValue(key, out var curBag))
                {
                    if (prevBag.CardIds.Count > 0 || prevBag.PlayerIds.Count > 0)
                    {
                        Emit(new CombatEvent
                        {
                            TimeMs = timeMs,
                            Type = CombatEventType.AuraExecuted,
                            SourceCardInstanceId = key.SourceCardId,
                            TriggerSourceCardInstanceId = activeExec.TriggerSourceCardInstanceId ?? key.SourceCardId,
                            AbilityId = key.AuraId,
                            AuraRemovedCardIds = prevBag.CardIds.Count > 0 ? new List<string>(prevBag.CardIds) : null,
                            AuraRemovedPlayerIds = prevBag.PlayerIds.Count > 0 ? new List<string>(prevBag.PlayerIds) : null
                        });
                    }
                    keysToRemove ??= new List<(string, string)>();
                    keysToRemove.Add(key);
                }
                else
                {
                    List<string>? addedCards = null;
                    List<string>? removedCards = null;
                    List<string>? addedPlayers = null;
                    List<string>? removedPlayers = null;

                    foreach (var cid in curBag.CardIds)
                        if (!prevBag.CardIds.Contains(cid)) (addedCards ??= new List<string>()).Add(cid);
                    foreach (var cid in prevBag.CardIds)
                        if (!curBag.CardIds.Contains(cid)) (removedCards ??= new List<string>()).Add(cid);
                    foreach (var pid in curBag.PlayerIds)
                        if (!prevBag.PlayerIds.Contains(pid)) (addedPlayers ??= new List<string>()).Add(pid);
                    foreach (var pid in prevBag.PlayerIds)
                        if (!curBag.PlayerIds.Contains(pid)) (removedPlayers ??= new List<string>()).Add(pid);

                    if (addedCards != null || removedCards != null || addedPlayers != null || removedPlayers != null)
                    {
                        Emit(new CombatEvent
                        {
                            TimeMs = timeMs,
                            Type = CombatEventType.AuraExecuted,
                            SourceCardInstanceId = key.SourceCardId,
                            TriggerSourceCardInstanceId = activeExec.TriggerSourceCardInstanceId ?? key.SourceCardId,
                            AbilityId = key.AuraId,
                            AuraAppliedCardIds = addedCards,
                            AuraRemovedCardIds = removedCards,
                            AuraAppliedPlayerIds = addedPlayers,
                            AuraRemovedPlayerIds = removedPlayers
                        });
                        prevBag.CardIds.Clear();
                        foreach (var cid in curBag.CardIds) prevBag.CardIds.Add(cid);
                        prevBag.PlayerIds.Clear();
                        foreach (var pid in curBag.PlayerIds) prevBag.PlayerIds.Add(pid);
                    }
                }
            }

            if (keysToRemove != null)
            {
                for (int i = 0; i < keysToRemove.Count; i++)
                    prevAuraTargets.Remove(keysToRemove[i]);
            }

            // 2. 检测全新激活的光环
            foreach (var (key, curBag) in currentAuraSnapMap)
            {
                if (prevAuraTargets.ContainsKey(key)) continue;
                prevAuraTargets[key] = (new HashSet<string>(curBag.CardIds, StringComparer.Ordinal), new HashSet<string>(curBag.PlayerIds, StringComparer.Ordinal));
                if (curBag.CardIds.Count > 0 || curBag.PlayerIds.Count > 0)
                {
                    Emit(new CombatEvent
                    {
                        TimeMs = timeMs,
                        Type = CombatEventType.AuraExecuted,
                        SourceCardInstanceId = key.SourceCardId,
                        TriggerSourceCardInstanceId = activeExec.TriggerSourceCardInstanceId ?? key.SourceCardId,
                        AbilityId = key.AuraId,
                        AuraAppliedCardIds = curBag.CardIds.Count > 0 ? new List<string>(curBag.CardIds) : null,
                        AuraAppliedPlayerIds = curBag.PlayerIds.Count > 0 ? new List<string>(curBag.PlayerIds) : null
                    });
                }
            }
        }

        List<(PlayerState Owner, CardInstance Card, string AttrName, double PrevValue, double CurValue)>? pendingInitAuraQuestChanges = null;

        void CollectWatchedCooldownMaxCards(
            PlayerState side,
            Dictionary<string, List<IndexedAbility>>? cardAttrIdx,
            ref List<(PlayerState Owner, CardInstance Card, double PrevCd)>? watched,
            ref bool watchAllBoardCards)
        {
            if (watchAllBoardCards || cardAttrIdx == null) return;
            var abList = LookupAttrSubIndex(cardAttrIdx, "CooldownMax");
            if (abList == null || abList.Count == 0)
                return;
            for (int i = 0; i < abList.Count; i++)
            {
                var entry = abList[i];
                if (entry.Card.IsDestroyed || entry.Card.IsDisabled) continue;
                var attrFilter = entry.Ability.Trigger?.ResolveAttributeChangedFilter(isPlayer: false);
                if (!string.IsNullOrEmpty(attrFilter)
                    && !string.Equals(attrFilter, "CooldownMax", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(entry.Ability.Trigger?.Type, "TTriggerOr", StringComparison.Ordinal))
                    continue;
                var subj = entry.Ability.Trigger?.Subject;
                if (subj == null || string.Equals(subj.Type, "TTargetCardSelf", StringComparison.Ordinal))
                {
                    watched ??= new List<(PlayerState, CardInstance, double)>(2);
                    bool exists = false;
                    for (int j = 0; j < watched.Count; j++)
                    {
                        if (ReferenceEquals(watched[j].Card, entry.Card)) { exists = true; break; }
                    }
                    if (!exists)
                        watched.Add((side, entry.Card, entry.Card.GetAttribute("CooldownMax")));
                }
                else
                {
                    watchAllBoardCards = true;
                    return;
                }
            }
        }

        void RecalculateCombatAuras(bool emitFlyingTriggers = true, bool allowCyclicStep = true, bool fromDirtyFlush = false)
        {
            auraDirty = false;
            if (!fromDirtyFlush)
                combatAuraInputVersions.BumpForceFullReeval();
            combatAuraInputVersions.HasExternalCardWriters = mechanicRuntime != null && mechanicRuntime.HasCustomInterceptors;
            if (auraRecalcDepth >= 4) return;
            bool hasPrevTrackedAuras = prevAuraTargets != null && prevAuraTargets.Count > 0;
            if (!auraTracker.HasAnyCombatAura && !AuraEngine.HasAnyAuraSource(p1, p2) && !AuraEngine.HasAnyAppliedAuraModifiers(p1, p2) && !hasPrevTrackedAuras)
                return;
            List<(PlayerState Owner, CardInstance Card, double PrevCd)>? watchedCooldownMaxCards = null;
            if (emitFlyingTriggers && fightStarted && p1BaseCtx != null && p2BaseCtx != null)
            {
                if (triggerIndexDirty) EnsureTriggerIndex();
                if (hasAnyCooldownMaxWatcher)
                {
                    bool watchAllBoard = false;
                    CollectWatchedCooldownMaxCards(p1, p1CardAttrIndex, ref watchedCooldownMaxCards, ref watchAllBoard);
                    CollectWatchedCooldownMaxCards(p2, p2CardAttrIndex, ref watchedCooldownMaxCards, ref watchAllBoard);
                    if (watchAllBoard)
                    {
                        watchedCooldownMaxCards = new List<(PlayerState, CardInstance, double)>(p1.Hand.Cards.Count + p2.Hand.Cards.Count);
                        for (int i = 0; i < p1.Hand.Cards.Count; i++)
                        {
                            var c = p1.Hand.Cards[i];
                            if (!c.IsDestroyed && !c.IsDisabled)
                                watchedCooldownMaxCards.Add((p1, c, c.GetAttribute("CooldownMax")));
                        }
                        for (int i = 0; i < p2.Hand.Cards.Count; i++)
                        {
                            var c = p2.Hand.Cards[i];
                            if (!c.IsDestroyed && !c.IsDisabled)
                                watchedCooldownMaxCards.Add((p2, c, c.GetAttribute("CooldownMax")));
                        }
                    }
                }
            }
            List<(PlayerState Owner, CardInstance Card, string AttrName, double PrevValue)>? watchedQuestAttrs = null;
            if (questDispatchDepth < 4 && (p1HasQuests || p2HasQuests))
            {
                if (p1HasQuests)
                    watchedQuestAttrs = AbilityExecutor.CollectWatchedAttributeQuestSnapshots(p1, repo.GameMode.StandardPrices);
                if (p2HasQuests)
                {
                    var p2Watched = AbilityExecutor.CollectWatchedAttributeQuestSnapshots(p2, repo.GameMode.StandardPrices);
                    if (p2Watched != null)
                    {
                        if (watchedQuestAttrs == null) watchedQuestAttrs = p2Watched;
                        else watchedQuestAttrs.AddRange(p2Watched);
                    }
                }
            }
            auraRecalcDepth++;
            try
            {
                EnsureCardOwnerMap();
                int p1MaxBefore = (fightStarted && metricsSink != null) ? p1.HealthMax : 0;
                int p2MaxBefore = (fightStarted && metricsSink != null) ? p2.HealthMax : 0;
                // 接入独立确定性光环种子、随机锁定表与成环步进态，彻底切断对战斗主 rng 游标的污染
                AuraEngine.RecalculateAurasWithOwnerMap(
                    p1,
                    p2,
                    RuleScope.InCombat,
                    p1.Day,
                    p1.Hour,
                    repo,
                    selectionCards: null,
                    onFlyingTransition: emitFlyingTriggers ? HandleAuraFlyingTransition : null,
                    onAuraSnapshot: recordEvents ? HandleAuraSnapshot : null,
                    prebuiltCardOwnerMap: cardOwnerMap,
                    timeMs: timeMs,
                    sandstormActive: sandstormActive,
                    rng: null,
                    auraRandomSeed: combatAuraSeed,
                    randomLockState: combatAuraRandomLocks,
                    cyclicAuraState: combatCyclicAuraState,
                    allowCyclicStep: allowCyclicStep,
                    planCache: combatAuraPlanCache,
                    inputVersions: combatAuraInputVersions);
                if (fightStarted && metricsSink != null)
                {
                    int p1MaxDelta = p1.HealthMax - p1MaxBefore;
                    if (p1MaxDelta > 0)
                        metricsSink.OnDefense(timeMs, 0, CombatDefenseKind.HealthMaxGain, p1MaxDelta, p1MaxDelta, isCrit: false, sourceCardId: null, triggerSourceCardId: activeExec.TriggerSourceCardInstanceId);
                    int p2MaxDelta = p2.HealthMax - p2MaxBefore;
                    if (p2MaxDelta > 0)
                        metricsSink.OnDefense(timeMs, 1, CombatDefenseKind.HealthMaxGain, p2MaxDelta, p2MaxDelta, isCrit: false, sourceCardId: null, triggerSourceCardId: activeExec.TriggerSourceCardInstanceId);
                }
                if (probeHasThresholdSpecs)
                    SampleQuestProbePeaks();
                tempoIntervalDirty = true;
            }
            finally
            {
                auraRecalcDepth--;
            }

            if (watchedCooldownMaxCards != null)
            {
                for (int ci = 0; ci < watchedCooldownMaxCards.Count; ci++)
                {
                    var (cOwner, cCard, prevCd) = watchedCooldownMaxCards[ci];
                    if (cCard.IsDestroyed || cCard.IsDisabled) continue;
                    double curCd = cCard.GetAttribute("CooldownMax");
                    if (Math.Abs(curCd - prevCd) > 1e-6)
                        DispatchEvent("TTriggerOnCardAttributeChanged", cOwner, cCard, cCard, cOwner, "CooldownMax", prevCd, curCd);
                }
            }

            if (watchedQuestAttrs != null && questDispatchDepth < 4)
            {
                for (int wi = 0; wi < watchedQuestAttrs.Count; wi++)
                {
                    var (wOwner, wCard, wAttr, wPrev) = watchedQuestAttrs[wi];
                    if (wCard.IsDestroyed) continue;
                    double wCur = wCard.GetAttribute(wAttr, repo.GameMode.StandardPrices);
                    if (Math.Abs(wCur - wPrev) <= 1e-6) continue;
                    var wCtx = ReferenceEquals(wOwner, p1) ? p1BaseCtx : p2BaseCtx;
                    if (wCtx == null)
                    {
                        pendingInitAuraQuestChanges ??= new List<(PlayerState, CardInstance, string, double, double)>(2);
                        pendingInitAuraQuestChanges.Add((wOwner, wCard, wAttr, wPrev, wCur));
                        continue;
                    }
                    questDispatchDepth++;
                    try
                    {
                        wCtx.TimeMs = timeMs;
                        wCtx.LastAttributeChangeDelta = Math.Abs(wCur - wPrev);
                        AbilityExecutor.TryAdvanceQuests(
                            "TTriggerOnCardAttributeChanged",
                            wOwner,
                            wCard,
                            wCard,
                            wOwner,
                            wAttr,
                            wPrev,
                            wCur,
                            combatType,
                            "",
                            wCtx);
                    }
                    finally
                    {
                        questDispatchDepth--;
                    }
                }
            }
        }

        p1HasQuests = HasAnyQuests(p1);
        p2HasQuests = HasAnyQuests(p2);
        RefreshCombatAuraDependencyMask();
        int preAuraHp1 = p1.CurrentHealth;
        int preAuraHp2 = p2.CurrentHealth;
        RecalculateCombatAuras(emitFlyingTriggers: false);
        if (probeHasThresholdSpecs)
            SampleQuestProbePeaks();
        // 修复 P0-04 与弹药上限光环全库开战空槽问题：首次光环结算后立即同步满血并补满双侧 Hand/Stash 弹药
        // （避免 Belt/Pawn Shop 等 HealthMax 光环半血开局，以及 Gunner/Cannonball/Ammo Stash 等 AmmoMax 光环 0 帧空弹槽）
        p1.CurrentHealth = p1.HealthMax;
        p2.CurrentHealth = p2.HealthMax;
        bool ammoChanged = RefillSideAmmoToMax(p1) | RefillSideAmmoToMax(p2);
        if (p1.CurrentHealth != preAuraHp1 || p2.CurrentHealth != preAuraHp2 || ammoChanged)
        {
            // 若生命或任意卡牌 CurrentAmmo 发生变化，执行二轮光环收敛并再次同步满血满弹（传 allowCyclicStep: false 防 t=0 重复步进成环光环）
            // （确保 Shuriken/Dive Weights/Nesting Doll/Loaded Fury/Tommoo Gun 等读取 CurrentAmmo/Health 的联动光环按满弹满血生效）
            RecalculateCombatAuras(emitFlyingTriggers: false, allowCyclicStep: false);
            p1.CurrentHealth = p1.HealthMax;
            p2.CurrentHealth = p2.HealthMax;
            RefillSideAmmoToMax(p1);
            RefillSideAmmoToMax(p2);
        }
        // H3-post：在开战首轮原版光环收敛后，补齐依赖光环起飞态/冷却态的海克斯（#51 制空权 / #39 镜像对称）
        HextechCombatEngine.ApplyPostInitialAuraHextech(p1, p2, mod);
        // P0-03：光环收敛后再次校验 p2 血量上限，若超 cap 且 postAura2 > 1e-9 则在 double 域单次写入 Combat 临时层
        if (Math.Abs(mod.HealthMultiplierP2 - 1.0) > 1e-6)
        {
            int cap2 = Math.Max(1, mod.EnemyHealthCap);
            double postAura2 = p2.GetAttribute("HealthMax");
            if (postAura2 > cap2 && postAura2 > 1e-9)
            {
                p2.ModifyAttribute("HealthMax", "Multiply", cap2 / postAura2, DurationTarget.Combat);
                p2.CurrentHealth = p2.HealthMax;
            }
        }
        ClampSideAmmo(p1);
        ClampSideAmmo(p2);
        SyncEnragedState(p1);
        SyncEnragedState(p2);

        bool IsSkillCardId(string? cardInstanceId)
        {
            if (string.IsNullOrEmpty(cardInstanceId)) return false;
            EnsureCardOwnerMap();
            return skillInstanceIds.Contains(cardInstanceId);
        }

        void Emit(CombatEvent ev)
        {
            if (!recordEvents) return;
            // S-02 / #2793：三层分级事件预算，彻底根治无尽高频流派在 ~1:07 撞穿 20k 导致全场卡面动画停摆：
            // 1) < MaxCombatEvents (60k)：全量收录；
            // 2) [60k, 90k)：优先裁撤纯背景噪音（AuraExecuted/CardAttributeModified/BurnRemoved/PoisonRemoved/ActionCostSpent/QuestUpdated），
            //    完整保留全部可视战斗动作（CardFired/Damage/Shield/Heal/Burn/Poison/Regen/Freeze/Haste/Slow/Charge/Reload 等）；
            // 3) >= HardMaxCombatEvents (90k)：仍为结构生命周期事件（FightStarted/FightEnded/CardDestroyed/CardTransformed/
            //    CardTransformReverted/CardEnchanted/CardUpgraded/QuestCompleted/SandstormWarning/SandstormTick）保留保底配额，防状态机断链。
            if (events.Count >= MaxCombatEvents)
            {
                bool isStructuralLifecycle = ev.Type is CombatEventType.FightStarted
                    or CombatEventType.FightEnded
                    or CombatEventType.SandstormWarning
                    or CombatEventType.SandstormTick
                    or CombatEventType.CardDestroyed
                    or CombatEventType.CardTransformed
                    or CombatEventType.CardTransformReverted
                    or CombatEventType.CardEnchanted
                    or CombatEventType.CardUpgraded
                    or CombatEventType.QuestCompleted;
                bool isVisualCombatAction = isStructuralLifecycle
                    || ev.Type is CombatEventType.CardFired
                        or CombatEventType.DamageApplied
                        or CombatEventType.ShieldApplied
                        or CombatEventType.HealApplied
                        or CombatEventType.BurnApplied
                        or CombatEventType.PoisonApplied
                        or CombatEventType.RegenApplied
                        or CombatEventType.FreezeApplied
                        or CombatEventType.HasteApplied
                        or CombatEventType.SlowApplied
                        or CombatEventType.ChargeApplied
                        or CombatEventType.CardReloaded
                        or CombatEventType.FlyingChanged
                        or CombatEventType.PlayerEnraged
                        or CombatEventType.PlayerEnrageEnded;
                bool allow = events.Count < HardMaxCombatEvents
                    ? isVisualCombatAction
                    : (isStructuralLifecycle && events.Count < HardMaxCombatEvents + StructuralLifecycleEventReserve);
                if (!allow)
                {
                    anomalies.EventTruncatedCount++;
                    if (anomalies.EventTruncatedCount == 1)
                        CoreAnomalyCounters.RecordCombatEventTruncated();
                    return;
                }
            }
            events.Add(new CombatEvent
            {
                TimeMs = ev.TimeMs,
                Type = ev.Type,
                SourcePlayerId = ev.SourcePlayerId,
                TargetPlayerId = ev.TargetPlayerId,
                SourceCardInstanceId = ev.SourceCardInstanceId,
                TriggerSourceCardInstanceId = ev.TriggerSourceCardInstanceId ?? activeExec.TriggerSourceCardInstanceId,
                TargetCardInstanceId = ev.TargetCardInstanceId,
                Value = ev.Value,
                ShieldAbsorbed = ev.ShieldAbsorbed,
                HpDamage = ev.HpDamage,
                EffectiveHpRestored = ev.EffectiveHpRestored,
                IsCrit = ev.IsCrit,
                Detail = ev.Detail,
                AbilityId = ev.AbilityId ?? activeExec.AbilityId,
                ActionType = ev.ActionType ?? activeExec.ActionType,
                ExecutionContextId = ev.ExecutionContextId ?? activeExec.ExecutionContextId,
                IsReverted = ev.IsReverted,
                IsSkillSource = ev.IsSkillSource || IsSkillCardId(ev.SourceCardInstanceId),
                VfxKeyOverride = ev.VfxKeyOverride,
                AuraAppliedCardIds = ev.AuraAppliedCardIds,
                AuraRemovedCardIds = ev.AuraRemovedCardIds,
                AuraAppliedPlayerIds = ev.AuraAppliedPlayerIds,
                AuraRemovedPlayerIds = ev.AuraRemovedPlayerIds,
                RevertedTransformedInstanceIds = ev.RevertedTransformedInstanceIds,
                P1SandstormDamage = ev.P1SandstormDamage,
                P1SandstormShieldAbsorbed = ev.P1SandstormShieldAbsorbed,
                P1SandstormHpDamage = ev.P1SandstormHpDamage,
                P2SandstormDamage = ev.P2SandstormDamage,
                P2SandstormShieldAbsorbed = ev.P2SandstormShieldAbsorbed,
                P2SandstormHpDamage = ev.P2SandstormHpDamage,
                Player1Health = p1.CurrentHealth,
                Player1Shield = p1.Shield,
                Player1Burn = p1.Burn,
                Player1Poison = p1.Poison,
                Player2Health = p2.CurrentHealth,
                Player2Shield = p2.Shield,
                Player2Burn = p2.Burn,
                Player2Poison = p2.Poison
            });
        }

        (int ShieldAbsorbed, int HpDamage) ApplyDirectDamage(PlayerState target, int amount, bool bypassShield)
        {
            if (amount <= 0) return (0, 0);
            int prevShield = target.Shield;
            int prevHp = target.CurrentHealth;
            int remaining = amount;
            int absorbed = 0;
            if (!bypassShield && target.Shield > 0)
            {
                absorbed = Math.Min(target.Shield, remaining);
                target.Shield -= absorbed;
                remaining -= absorbed;
            }
            int hpDamage = remaining;
            if (remaining > 0)
            {
                if (remaining > target.CurrentHealth)
                {
                    // 记录同 Tick 内溢出扣血（对齐官方 Health 暂允许负值、帧末 OnDeath 前再归零），确保同帧 Poison+Regen 或伤害+回血按净值结算
                    int excess = remaining - target.CurrentHealth;
                    if (target == p1) p1Overkill = SafeMath.SaturatingAddInt(p1Overkill, excess);
                    else p2Overkill = SafeMath.SaturatingAddInt(p2Overkill, excess);
                    target.CurrentHealth = 0;
                }
                else
                {
                    target.CurrentHealth -= remaining;
                }
            }
            if (target.Shield < prevShield) MarkPlayerAttrDirty("Shield");
            if (target.CurrentHealth < prevHp) MarkPlayerAttrDirty("Health");
            FlushDirtyAurasIfNeeded();
            if (target.Shield < prevShield)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", target, null, null, target, "Shield", prevShield, target.Shield);
            if (target.CurrentHealth < prevHp)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", target, null, null, target, "Health", prevHp, target.CurrentHealth);
            hexRuntime?.OnDamageResolved(target, absorbed, hpDamage, prevShield, timeMs);
            return (absorbed, hpDamage);
        }

        // D1-P2-08 / #2793：拆分返回 EffectiveRestored（含抵消 overkill）与 VisibleHpRestored，并用 long 饱和运算根治 10 亿血量 + 大治疗的 int32 溢负反杀
        (int EffectiveRestored, int VisibleHpRestored) ApplyHealthGain(PlayerState target, int amount)
        {
            if (amount <= 0) return (0, 0);
            ref int overkill = ref (target == p1 ? ref p1Overkill : ref p2Overkill);
            int prevHp = target.CurrentHealth;
            long prevSignedHp = (long)prevHp - overkill;
            if (overkill > 0)
            {
                if (amount <= overkill)
                {
                    overkill -= amount;
                    long curSigned = (long)target.CurrentHealth - overkill;
                    return ((int)Math.Clamp(curSigned - prevSignedHp, 0L, SafeMath.DefaultCombatMax), 0);
                }
                amount -= overkill;
                overkill = 0;
            }
            long sumHp = (long)target.CurrentHealth + amount;
            int overflowHeal = sumHp > target.HealthMax
                ? (int)Math.Min(SafeMath.DefaultCombatMax, sumHp - target.HealthMax)
                : 0;
            target.CurrentHealth = (int)Math.Min(target.HealthMax, sumHp);
            if (overflowHeal > 0)
                hexRuntime?.OnOverheal(target, overflowHeal);
            long afterSignedHp = (long)target.CurrentHealth - overkill;
            int effectiveRestored = (int)Math.Clamp(afterSignedHp - prevSignedHp, 0L, SafeMath.DefaultCombatMax);
            int visibleRestored = Math.Max(0, target.CurrentHealth - prevHp);
            return (effectiveRestored, visibleRestored);
        }

        /// <summary>返回 true 表示允许继续执行；仅当自定义机制显式调用 CancelHook 时返回 false（自然减免至 0 仍放行原版免疫回调）。</summary>
        bool RunBeforeDamageHook(PlayerState attacker, PlayerState target, CardInstance? srcCard, string damageType, ref int amount)
        {
            if (mechanicRuntime == null || amount <= 0) return true;
            var pipeEv = new CombatPipelineEvent
            {
                HookName = "BeforeDamage",
                TimeMs = timeMs,
                SourcePlayer = attacker,
                TargetPlayer = target,
                SourceCard = srcCard,
                DamageType = damageType,
                Amount = amount
            };
            mechanicRuntime.DispatchPipeline(pipeEv);
            if (pipeEv.Cancelled)
            {
                amount = 0;
                return false;
            }
            if (pipeEv.AmountModified)
                amount = SafeMath.ToSafeInt(pipeEv.Amount, 0, SafeMath.DefaultCombatMax);
            return true;
        }

        /// <summary>返回 true 表示允许继续执行；仅当自定义机制显式调用 CancelHook 时返回 false（Radiant 等自然减免至 0 仍放行 PerformedSlow/Freeze）。</summary>
        bool RunBeforeStatusHook(PlayerState actor, PlayerState? targetPlayer, CardInstance? srcCard, CardInstance? targetCard, string statusType, ref int amount)
        {
            if (mechanicRuntime == null || amount <= 0) return true;
            var pipeEv = new CombatPipelineEvent
            {
                HookName = "BeforeStatusApply",
                TimeMs = timeMs,
                SourcePlayer = actor,
                TargetPlayer = targetPlayer,
                SourceCard = srcCard,
                TargetCard = targetCard,
                StatusType = statusType,
                Amount = amount
            };
            mechanicRuntime.DispatchPipeline(pipeEv);
            if (pipeEv.Cancelled)
            {
                amount = 0;
                return false;
            }
            if (pipeEv.AmountModified)
                amount = SafeMath.ToSafeInt(pipeEv.Amount, 0, SafeMath.DefaultCombatMax);
            return true;
        }

        void ApplyCardStatusDuration(
            PlayerState actor,
            CardInstance targetCard,
            int ms,
            CardInstance? srcCard,
            string reductionAttr,
            bool checkRadiantAndFlying,
            CombatEventType evType,
            string performTrigger,
            string attrName,
            Func<CardInstance, int> getMs,
            Action<CardInstance, int> setMs)
        {
            if (ms <= 0) return;
            bool isRadiant = checkRadiantAndFlying && AbilityExecutor.IsLegacySyntheticRadiantImmunity(targetCard);
            double pctRed = isRadiant ? 100.0 : SafeMath.ClampFinite(targetCard.GetAttribute(reductionAttr), 0.0, 100.0, 0.0);
            double flyingMult = (checkRadiantAndFlying && IsCardFlying(targetCard)) ? 0.5 : 1.0;
            int actual = SafeMath.ToSafeInt(ms * (1.0 - pctRed / 100.0) * flyingMult, 0, SafeMath.DefaultCombatMax);
            if (endlessOpeningGuardActive && (evType == CombatEventType.FreezeApplied || evType == CombatEventType.SlowApplied))
            {
                actual = EndlessOpeningGuard.ScaleDurationMs(actual, true, mod.EndlessOpeningGuardDay, timeMs);
            }
            var targetCardOwner = FindCardOwnerFast(targetCard, activeBoardOnly: true);
            if (hexRuntime != null && targetCardOwner != null)
            {
                if (evType == CombatEventType.FreezeApplied && hexRuntime.ShouldBlockFreeze(targetCardOwner, targetCard, timeMs))
                    actual = 0;
                else if (evType == CombatEventType.SlowApplied && hexRuntime.ShouldBlockSlow(targetCardOwner, targetCard, timeMs))
                    actual = 0;
                else if (evType == CombatEventType.HasteApplied && actual > 0 && hexRuntime.TryInvertHasteToSlow(targetCardOwner, targetCard, actual))
                    return;
            }
            if (!RunBeforeStatusHook(actor, targetCardOwner, srcCard, targetCard, attrName, ref actual))
                return;
            if (actual > 0)
            {
                int prev = getMs(targetCard);
                int next = SafeMath.SaturatingAddInt(prev, actual);
                setMs(targetCard, next);
                if (hexRuntime != null && targetCardOwner != null)
                {
                    if (evType == CombatEventType.FreezeApplied)
                        hexRuntime.OnAfterFreeze(targetCardOwner, actual, timeMs, rng);
                    else if (evType == CombatEventType.SlowApplied)
                        hexRuntime.OnAfterSlow(targetCardOwner, actual, timeMs, rng);
                }
                MarkCardStatusDirty();
                FlushDirtyAurasIfNeeded();
                if (metricsSink != null)
                {
                    var ctrlKind = evType switch
                    {
                        CombatEventType.SlowApplied => CombatControlKind.Slow,
                        CombatEventType.FreezeApplied => CombatControlKind.Freeze,
                        _ => CombatControlKind.Haste
                    };
                    int actorSide = GetPlayerSide(actor);
                    int tgtSide = targetCardOwner != null ? GetPlayerSide(targetCardOwner) : actorSide;
                    metricsSink.OnControl(timeMs, actorSide, tgtSide, ctrlKind, actual, srcCard?.InstanceId, targetCard.InstanceId, activeExec.TriggerSourceCardInstanceId);
                }
                if (recordEvents)
                    Emit(new CombatEvent { TimeMs = timeMs, Type = evType, SourceCardInstanceId = srcCard?.InstanceId, TargetCardInstanceId = targetCard.InstanceId, Value = actual });
                // 先派发属性变化触发器，确保 Photo Booth / Beast Call 等自锁存（Custom_8）能在 PerformedHaste 清零前捕获归属
                DispatchEvent("TTriggerOnCardAttributeChanged", actor, srcCard, targetCard, actor, attrName, prev, next);
                DispatchEvent(performTrigger, actor, srcCard, targetCard, actor);
            }
            else
            {
                // 9.1：非零 Haste/Slow/Freeze 被修正降至 0ms 时仍触发对应的 TTriggerOnCardPerformed*
                DispatchEvent(performTrigger, actor, srcCard, targetCard, actor);
            }
        }

        void CompleteReadyCooldowns(PlayerState cardOwner, PlayerState cardOpp, CardInstance targetCard, bool countFirstAsDepth, bool allowIfFrozenThisTick = false)
        {
            if (targetCard.IsDestroyed || targetCard.IsDisabled
                || !targetCard.HasActiveCooldown
                || (!allowIfFrozenThisTick && targetCard.FreezeMs > 0))
            {
                return;
            }
            if (activeFiringCards.Contains(targetCard)) return;
            // D1-P1-19：自然冷却开火与 ForceUse 统一计入同帧单卡开火预算，防止自然火 + ForceUse 叠加突破上限
            if (tickCardFireCounts.GetValueOrDefault(targetCard, 0) >= MaxSameTickCardFires) return;
            if (countFirstAsDepth)
            {
                if (forceUseDepth >= MaxForceUseDepth || tickCascadeFires >= MaxTickCascadeFires) return;
            }
            if (lastCooldownFireMs.TryGetValue(targetCard, out int prevCdFireMs) && timeMs - prevCdFireMs < icdMs)
                return;

            int ammoMax = targetCard.EffectiveAmmoMax;
            if (ammoMax > 0 && targetCard.CurrentAmmo <= 0) return;
            int cdMax = GetEffectiveCardCooldownMaxMs(targetCard, cardOwner);
            if (targetCard.CooldownProgressMs < cdMax) return;

            // 修复 P1-54：对齐官方 BazaarCardDealer.cs:4156-4172，满冷却触发后进度直接归零，不向下一轮结转溢出进度
            targetCard.CooldownProgressMs = 0;

            lastCooldownFireMs[targetCard] = timeMs;
            tickCardFireCounts[targetCard] = tickCardFireCounts.GetValueOrDefault(targetCard, 0) + 1;
            if (countFirstAsDepth)
            {
                tickCascadeFires++;
                forceUseDepth++;
            }
            try
            {
                FireCard(cardOwner, cardOpp, targetCard, isForced: false);
            }
            finally
            {
                if (countFirstAsDepth) forceUseDepth--;
            }
        }

        int ApplyPlayerDamageReduction(PlayerState target, double rawDmg)
        {
            if (!double.IsFinite(rawDmg) || rawDmg <= 0) return 0;
            // D1-P2-07：先扣玩家级固定减伤 FlatDamageReduction（非负钳制），再应用 PercentDamageReduction
            double flat = SafeMath.ClampFinite(target.GetAttribute("FlatDamageReduction"), 0.0, SafeMath.DefaultCombatMax, 0.0);
            double afterFlat = Math.Max(0.0, rawDmg - flat);
            if (afterFlat <= 0) return 0;
            double red = SafeMath.ClampFinite(target.GetAttribute("PercentDamageReduction"), 0.0, 100.0, 0.0);
            if (red >= 100.0 - 1e-9) return 0;
            double openingGuardMult = endlessOpeningGuardActive
                ? EndlessOpeningGuard.GetEffectiveMultiplier(true, mod.EndlessOpeningGuardDay, timeMs)
                : 1.0;
            return SafeMath.ToSafeInt(afterFlat * (1.0 - red / 100.0) * openingGuardMult, 0, SafeMath.DefaultCombatMax);
        }

        double GetLagBurstMultiplier(PlayerState actor)
        {
            bool isP2Actor = ReferenceEquals(actor, p2);
            int burstMs = isP2Actor ? p2LagBurstMs : p1LagBurstMs;
            double boostPct = isP2Actor ? p2LagBoostPct : p1LagBoostPct;
            if (burstMs <= 0 || boostPct <= 0.0) return 1.0;
            if (timeMs <= burstMs)
                return 1.0 + boostPct / 100.0;
            int periodicMs = isP2Actor ? p2LagPeriodicMs : p1LagPeriodicMs;
            if (periodicMs > 0 && timeMs >= periodicMs && (timeMs % periodicMs) <= burstMs)
                return 1.0 + boostPct / 100.0;
            return 1.0;
        }

        void HandleShieldApplied(PlayerState targetPlayer, int amt, bool isCrit, CardInstance? srcCard)
        {
            if (amt <= 0) return;
            double mult = mod.GetEffectiveShieldAndRegenMultiplier(targetPlayer == p2);
            mult *= GetLagBurstMultiplier(targetPlayer);
            if (hexRuntime != null && hexRuntime.HasSandstormBoost(targetPlayer, sandstormActive))
                mult *= 1.40;
            if (currentCastIsFinalBullet && srcCard != null && ReferenceEquals(srcCard, activeExec.CurrentCastCard))
                mult *= 1.50;
            int finalAmt = SafeMath.ToSafeInt(amt * mult, 0, SafeMath.DefaultCombatMax);
            if (!RunBeforeStatusHook(targetPlayer, targetPlayer, srcCard, null, "Shield", ref finalAmt)) return;
            if (finalAmt <= 0) return;
            int prevShield = targetPlayer.Shield;
            targetPlayer.Shield = SafeMath.SaturatingAddInt(targetPlayer.Shield, finalAmt);
            MarkPlayerAttrDirty("Shield");
            FlushDirtyAurasIfNeeded();
            if (targetPlayer == p1) p1ShieldTotal += finalAmt; else p2ShieldTotal += finalAmt;
            if (metricsSink != null)
                metricsSink.OnDefense(timeMs, GetPlayerSide(targetPlayer), CombatDefenseKind.Shield, finalAmt, finalAmt, isCrit, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
            if (recordEvents)
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.ShieldApplied, SourcePlayerId = targetPlayer.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = finalAmt, IsCrit = isCrit });
            DispatchEvent("TTriggerOnCardPerformedShield", targetPlayer, srcCard, srcCard, targetPlayer);
            DispatchEvent("TTriggerOnPlayerShielded", targetPlayer, srcCard, srcCard, targetPlayer, "Shield", prevShield, finalAmt);
            if (targetPlayer.Shield != prevShield)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", targetPlayer, srcCard, srcCard, targetPlayer, "Shield", prevShield, targetPlayer.Shield);
            hexRuntime?.OnShieldGained(targetPlayer, finalAmt, timeMs);
        }

        void HandleBurnApplied(PlayerState targetPlayer, int amt, bool isCrit, CardInstance? srcCard)
        {
            if (amt <= 0) return;
            var actor = targetPlayer == p1 ? p2 : p1;
            double mult = mod.GetEffectiveDamageAndDotMultiplier(actor == p2);
            mult *= GetLagBurstMultiplier(actor);
            if (currentCastIsFinalBullet && srcCard != null && ReferenceEquals(srcCard, activeExec.CurrentCastCard))
                mult *= 1.50;
            int finalAmt = SafeMath.ToSafeInt(amt * mult, 0, SafeMath.DefaultCombatMax);
            if (hexRuntime != null) finalAmt = hexRuntime.AdjustDotApplyAmount(targetPlayer, finalAmt);
            if (!RunBeforeStatusHook(actor, targetPlayer, srcCard, null, "Burn", ref finalAmt)) return;
            if (finalAmt <= 0) return;
            int prevBurn = targetPlayer.Burn;
            targetPlayer.Burn = SafeMath.SaturatingAddInt(targetPlayer.Burn, finalAmt);
            MarkPlayerAttrDirty("Burn");
            FlushDirtyAurasIfNeeded();
            if (metricsSink != null)
                metricsSink.OnStatusStacksApplied(timeMs, GetPlayerSide(actor), GetPlayerSide(targetPlayer), CombatCausalEffectType.Burn, finalAmt, isCrit, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
            if (recordEvents)
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.BurnApplied, SourcePlayerId = actor.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = finalAmt, IsCrit = isCrit });
            DispatchEvent("TTriggerOnCardPerformedBurn", actor, srcCard, srcCard, targetPlayer);
            if (targetPlayer.Burn != prevBurn)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", actor, srcCard, srcCard, targetPlayer, "Burn", prevBurn, targetPlayer.Burn);
            hexRuntime?.OnAfterDotApplied(targetPlayer, isBurn: true, finalAmt, timeMs);
        }

        void HandlePoisonApplied(PlayerState targetPlayer, int amt, bool isCrit, CardInstance? srcCard)
        {
            if (amt <= 0) return;
            var actor = targetPlayer == p1 ? p2 : p1;
            double mult = mod.GetEffectiveDamageAndDotMultiplier(actor == p2);
            mult *= GetLagBurstMultiplier(actor);
            if (currentCastIsFinalBullet && srcCard != null && ReferenceEquals(srcCard, activeExec.CurrentCastCard))
                mult *= 1.50;
            int finalAmt = SafeMath.ToSafeInt(amt * mult, 0, SafeMath.DefaultCombatMax);
            if (hexRuntime != null) finalAmt = hexRuntime.AdjustDotApplyAmount(targetPlayer, finalAmt);
            if (!RunBeforeStatusHook(actor, targetPlayer, srcCard, null, "Poison", ref finalAmt)) return;
            if (finalAmt <= 0) return;
            int prevPoison = targetPlayer.Poison;
            targetPlayer.Poison = SafeMath.SaturatingAddInt(targetPlayer.Poison, finalAmt);
            MarkPlayerAttrDirty("Poison");
            FlushDirtyAurasIfNeeded();
            if (metricsSink != null)
                metricsSink.OnStatusStacksApplied(timeMs, GetPlayerSide(actor), GetPlayerSide(targetPlayer), CombatCausalEffectType.Poison, finalAmt, isCrit, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
            if (recordEvents)
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.PoisonApplied, SourcePlayerId = actor.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = finalAmt, IsCrit = isCrit });
            DispatchEvent("TTriggerOnCardPerformedPoison", actor, srcCard, srcCard, targetPlayer);
            if (targetPlayer.Poison != prevPoison)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", actor, srcCard, srcCard, targetPlayer, "Poison", prevPoison, targetPlayer.Poison);
            hexRuntime?.OnAfterDotApplied(targetPlayer, isBurn: false, finalAmt, timeMs);
        }

        void HandleRegenApplied(PlayerState targetPlayer, int amt, bool isCrit, CardInstance? srcCard, DurationTarget durationTarget)
        {
            if (amt <= 0) return;
            double mult = mod.GetEffectiveShieldAndRegenMultiplier(targetPlayer == p2);
            int finalAmt = SafeMath.ToSafeInt(amt * mult, 0, SafeMath.DefaultCombatMax);
            if (!RunBeforeStatusHook(targetPlayer, targetPlayer, srcCard, null, "Regen", ref finalAmt)) return;
            if (finalAmt <= 0) return;
            double prevRegen = targetPlayer.GetAttribute("HealthRegen");
            // 修复 P0-03：严格按 ResolveDurationTarget 写入对应持久域（UntilEndOfCombat -> CombatAdd，仅 Duration==null 写 Permanent）
            targetPlayer.ModifyAttribute("HealthRegen", "Add", finalAmt, durationTarget);
            double curRegen = targetPlayer.GetAttribute("HealthRegen");
            MarkPlayerAttrDirty("HealthRegen");
            FlushDirtyAurasIfNeeded();
            if (metricsSink != null)
                metricsSink.OnStatusStacksApplied(timeMs, GetPlayerSide(targetPlayer), GetPlayerSide(targetPlayer), CombatCausalEffectType.Regen, finalAmt, isCrit, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
            // 修复 P0-09：切发独立 CombatEventType.RegenApplied，与 HealApplied 彻底解耦
            if (recordEvents)
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.RegenApplied, SourcePlayerId = targetPlayer.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = finalAmt, IsCrit = isCrit, Detail = "RegenGain" });
            DispatchEvent("TTriggerOnCardPerformedRegen", targetPlayer, srcCard, srcCard, targetPlayer);
            if (Math.Abs(curRegen - prevRegen) > 1e-6)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", targetPlayer, srcCard, srcCard, targetPlayer, "HealthRegen", prevRegen, curRegen);
        }

        void HandleReviveHealApplied(PlayerState targetPlayer, int amt, bool isCrit, CardInstance? srcCard)
        {
            // D1-P1-15：先清零目标残余 overkill，再经统一治疗管线保底 >= 1 HP，使 EffectiveHpRestored 与最终血量 100% 一致
            if (targetPlayer == p1) p1Overkill = 0;
            else p2Overkill = 0;
            int safeAmt = Math.Max(1, amt);
            HandleHealApplied(targetPlayer, safeAmt, isCrit, srcCard, ensureMinOneWhenNotCancelled: true);
        }

        void HandleHealApplied(PlayerState targetPlayer, int amt, bool isCrit, CardInstance? srcCard, bool ensureMinOneWhenNotCancelled = false)
        {
            if (amt <= 0) return;
            int minHeal = ensureMinOneWhenNotCancelled ? 1 : 0;
            int finalAmt = targetPlayer == p2 && Math.Abs(mod.OffenseMultiplierP2 - 1.0) > 1e-6
                ? SafeMath.ToSafeInt(amt * mod.OffenseMultiplierP2, minHeal, SafeMath.DefaultCombatMax)
                : Math.Clamp(amt, minHeal, SafeMath.DefaultCombatMax);
            if (!RunBeforeStatusHook(targetPlayer, targetPlayer, srcCard, null, "Heal", ref finalAmt)) return;
            if (ensureMinOneWhenNotCancelled) finalAmt = Math.Max(1, finalAmt);
            if (finalAmt <= 0) return;
            int prevHp = targetPlayer.CurrentHealth;
            int prevBurn = targetPlayer.Burn;
            int prevPoison = targetPlayer.Poison;
            int overkill = targetPlayer == p1 ? p1Overkill : p2Overkill;
            long missing = (long)Math.Max(0, targetPlayer.HealthMax - targetPlayer.CurrentHealth) + overkill;
            // 对齐官方 OverHeal：在满血状态下治疗或本次治疗恰好达到/溢出 HealthMax 均触发 OverHeal
            bool overheal = finalAmt >= missing;
            var (_, visibleRestored) = ApplyHealthGain(targetPlayer, finalAmt);
            // 8.4 官方规则：普通/小额治疗按治疗量的 5%（向下取整，至少 1 点）各自净化 Burn 与 Poison
            int cleanse = Math.Max(1, (int)Math.Floor(finalAmt * 0.05));
            if (targetPlayer.Burn > 0)
                targetPlayer.Burn = Math.Max(0, targetPlayer.Burn - cleanse);
            if (targetPlayer.Poison > 0)
                targetPlayer.Poison = Math.Max(0, targetPlayer.Poison - cleanse);

            if (targetPlayer.CurrentHealth != prevHp) MarkPlayerAttrDirty("Health");
            if (targetPlayer.Burn != prevBurn) MarkPlayerAttrDirty("Burn");
            if (targetPlayer.Poison != prevPoison) MarkPlayerAttrDirty("Poison");
            FlushDirtyAurasIfNeeded();

            if (metricsSink != null)
                metricsSink.OnDefense(timeMs, GetPlayerSide(targetPlayer), CombatDefenseKind.EffectiveHeal, finalAmt, visibleRestored, isCrit, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
            if (recordEvents)
            {
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.HealApplied, SourcePlayerId = targetPlayer.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = finalAmt, EffectiveHpRestored = visibleRestored, IsCrit = isCrit });
                // P2-20：治疗净化扣减灼烧/剧毒时补发战报清理明细
                int burnCleaned = prevBurn - targetPlayer.Burn;
                if (burnCleaned > 0)
                    Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.BurnRemoved, SourcePlayerId = targetPlayer.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = burnCleaned, Detail = "HealCleanse" });
                int poisonCleaned = prevPoison - targetPlayer.Poison;
                if (poisonCleaned > 0)
                    Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.PoisonRemoved, SourcePlayerId = targetPlayer.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = poisonCleaned, Detail = "HealCleanse" });
            }
            DispatchEvent("TTriggerOnCardPerformedHeal", targetPlayer, srcCard, srcCard, targetPlayer);
            if (overheal)
                DispatchEvent("TTriggerOnCardPerformedOverHeal", targetPlayer, srcCard, srcCard, targetPlayer);
            if (targetPlayer.CurrentHealth != prevHp)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", targetPlayer, srcCard, srcCard, targetPlayer, "Health", prevHp, targetPlayer.CurrentHealth);
            if (targetPlayer.Burn != prevBurn)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", targetPlayer, srcCard, srcCard, targetPlayer, "Burn", prevBurn, targetPlayer.Burn);
            if (targetPlayer.Poison != prevPoison)
                DispatchEvent("TTriggerOnPlayerAttributeChanged", targetPlayer, srcCard, srcCard, targetPlayer, "Poison", prevPoison, targetPlayer.Poison);
        }

        // V14 / P0-33：先捕获机制表与拦截器供 CreateBaseContext 的 OnCardSpawned/OnCardTransformed 懒初始化使用
        var activeMechDefs = mechanicDefinitionsOverride ?? ModRuntimeHooks.GetRegisteredMechanics();
        var activeInterceptors = pipelineInterceptorsOverride ?? ModRuntimeHooks.GetPipelineInterceptors();
        var frozenDefs = activeMechDefs is FrozenDictionary<string, MechanicDefinition> fd
            ? fd
            : (activeMechDefs != null ? activeMechDefs.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase) : FrozenDictionary<string, MechanicDefinition>.Empty);

        RuleExecutionContext CreateBaseContext(PlayerState self, PlayerState opp)
        {
            bool isSelfP2 = ReferenceEquals(self, p2);
            return new RuleExecutionContext(repo, RuleScope.InCombat, self, opp, rng)
            {
                LocalPlayerId = p1.PlayerId,
                CurrentDay = self.Day,
                CurrentHour = self.Hour,
                CombatType = combatType,
                CombatBonusCritChance = mod.GetEffectiveBonusCritChance(isSelfP2),
                CombatCritPercentMultiplierOverride = mod.GetEffectiveCritPercentMultiplierOverride(isSelfP2),
                ActiveExecution = activeExec,
                EmitCombatEvent = recordEvents ? Emit : null,
                OnConsumeExtraReloadAmount = card => hexRuntime?.ConsumeFinalBulletReloadBonus(card) ?? 0,
                OnTimedCardAttributeModifierApplied = (targetCard, attr, op, val, durationMs) =>
                {
                    // 修复 P0-08：不再跳过 Multiply 0.0（由 CombatZeroMultCount 引用计数承载），到期正常无损恢复
                    timedExpiries.Add(new TimedAttributeExpiry
                    {
                        ExpireTimeMs = timeMs + durationMs,
                        Card = targetCard,
                        Attribute = attr,
                        Operation = op,
                        Value = val
                    });
                },
                OnTimedCardAttributeModifierWithTokenApplied = (targetCard, attr, op, val, durationMs, tokenId) =>
                {
                    timedExpiries.Add(new TimedAttributeExpiry
                    {
                        ExpireTimeMs = timeMs + durationMs,
                        Card = targetCard,
                        Attribute = attr,
                        Operation = op,
                        Value = val,
                        TokenId = tokenId
                    });
                },
                OnTimedPlayerAttributeModifierApplied = (targetPlayer, attr, op, val, durationMs) =>
                {
                    timedExpiries.Add(new TimedAttributeExpiry
                    {
                        ExpireTimeMs = timeMs + durationMs,
                        Player = targetPlayer,
                        Attribute = attr,
                        Operation = op,
                        Value = val
                    });
                },
                OnTimedPlayerAttributeModifierWithTokenApplied = (targetPlayer, attr, op, val, durationMs, tokenId) =>
                {
                    timedExpiries.Add(new TimedAttributeExpiry
                    {
                        ExpireTimeMs = timeMs + durationMs,
                        Player = targetPlayer,
                        Attribute = attr,
                        Operation = op,
                        Value = val,
                        TokenId = tokenId
                    });
                },
                OnCardTransformBatch = (owner, origCard, replacements, isTemporary, timedDurationMs, origSection, origSlot) =>
                {
                    if (!isTemporary || replacements.Count == 0) return;
                    var frame = new TemporaryTransformFrame
                    {
                        Owner = owner,
                        OriginalCard = origCard,
                        Replacements = new List<CardInstance>(replacements),
                        OriginalSection = origSection,
                        OriginalSlot = origSlot,
                        OriginalWasDestroyed = origCard.PreTransformWasDestroyed,
                        OriginalWasDisabled = origCard.PreTransformWasDisabled
                    };
                    temporaryTransformStack.Add(frame);
                    if (timedDurationMs is > 0)
                    {
                        timedTransformExpiries.Add(new TimedTransformExpiry
                        {
                            ExpireTimeMs = timeMs + timedDurationMs.Value,
                            Owner = owner,
                            OriginalCard = origCard,
                            Replacements = new List<CardInstance>(replacements),
                            OriginalSection = origSection,
                            OriginalSlot = origSlot,
                            OriginalWasDestroyed = origCard.PreTransformWasDestroyed,
                            OriginalWasDisabled = origCard.PreTransformWasDisabled,
                            StackFrame = frame
                        });
                    }
                    else
                    {
                        var ids = new List<string>(replacements.Count);
                        for (int r = 0; r < replacements.Count; r++)
                            ids.Add(replacements[r].InstanceId);
                        temporaryTransforms.Add(new CombatTemporaryTransformRecord
                        {
                            OwnerPlayerId = owner.PlayerId,
                            OriginalCardInstanceId = origCard.InstanceId,
                            OriginalTemplateId = origCard.Template.Id,
                            OriginalCardType = origCard.Template.Type,
                            OriginalSection = origSection,
                            OriginalSlot = origSlot,
                            TransformedInstanceIds = ids
                        });
                    }
                },
                OnDamageApplied = (targetPlayer, dmg, isCrit, srcCard) =>
                {
                    if (dmg <= 0) return;
                    var attacker = targetPlayer == p1 ? p2 : p1;
                    bool excludeEnemyOffenseScaling = attacker == p2 && IsHealthMaxPercentDamageCard(srcCard);
                    double scaledDmg = dmg * mod.GetEffectiveDamageAndDotMultiplier(attacker == p2, excludeEnemyScaling: excludeEnemyOffenseScaling);
                    scaledDmg *= GetLagBurstMultiplier(attacker);
                    if (hexRuntime != null)
                        scaledDmg *= hexRuntime.GetDirectDamageMultiplier(attacker, targetPlayer, sandstormActive);
                    if (currentCastIsFinalBullet && srcCard != null && ReferenceEquals(srcCard, activeExec.CurrentCastCard))
                        scaledDmg *= 1.50;
                    int actual = ApplyPlayerDamageReduction(targetPlayer, scaledDmg);
                    if (!RunBeforeDamageHook(attacker, targetPlayer, srcCard, "Direct", ref actual))
                        return;
                    var dmgSplit = ApplyDirectDamage(targetPlayer, actual, bypassShield: false);

                    if (actual > 0 && srcCard != null && srcCard.GetAttribute("Lifesteal") > 0)
                    {
                        int prevAttackerHp = attacker.CurrentHealth;
                        var (_, visibleRestored) = ApplyHealthGain(attacker, actual);
                        int healed = attacker.CurrentHealth - prevAttackerHp;
                        if (healed > 0)
                        {
                            MarkPlayerAttrDirty("Health");
                            FlushDirtyAurasIfNeeded();
                        }
                        if (metricsSink != null)
                            metricsSink.OnDefense(timeMs, GetPlayerSide(attacker), CombatDefenseKind.EffectiveLifesteal, actual, visibleRestored, isCrit: false, srcCard.InstanceId, activeExec.TriggerSourceCardInstanceId);
                        if (recordEvents)
                            Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.HealApplied, SourcePlayerId = attacker.PlayerId, TargetPlayerId = attacker.PlayerId, SourceCardInstanceId = srcCard.InstanceId, Value = actual, EffectiveHpRestored = visibleRestored, Detail = "Lifesteal" });
                        if (healed > 0)
                        {
                            DispatchEvent("TTriggerOnPlayerAttributeChanged", attacker, srcCard, srcCard, attacker, "Health", prevAttackerHp, attacker.CurrentHealth);
                            DispatchEvent("TTriggerOnPlayerLifeStealed", attacker, srcCard, srcCard, attacker, "Health", prevAttackerHp, healed);
                        }
                    }

                    if (targetPlayer == p2) p1DmgTotal += actual; else p2DmgTotal += actual;
                    if (metricsSink != null && actual > 0)
                        metricsSink.OnDamage(timeMs, GetPlayerSide(attacker), GetPlayerSide(targetPlayer), CombatDamageKind.Direct, actual, dmgSplit.ShieldAbsorbed, dmgSplit.HpDamage, isCrit, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
                    if (recordEvents)
                        Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.DamageApplied, SourcePlayerId = attacker.PlayerId, TargetPlayerId = targetPlayer.PlayerId, SourceCardInstanceId = srcCard?.InstanceId, Value = actual, ShieldAbsorbed = dmgSplit.ShieldAbsorbed, HpDamage = dmgSplit.HpDamage, IsCrit = isCrit });
                    FlushDirtyAurasIfNeeded();
                    DispatchEvent("TTriggerOnCardPerformedDamage", attacker, srcCard, srcCard, targetPlayer);
                    if (actual > 0)
                        DispatchEvent("TTriggerOnPlayerDamaged", attacker, srcCard, srcCard, targetPlayer, null, 0, actual);
                },
                OnShieldApplied = (targetPlayer, amt, srcCard) => HandleShieldApplied(targetPlayer, amt, isCrit: false, srcCard),
                OnShieldAppliedWithCrit = HandleShieldApplied,
                OnBurnApplied = (targetPlayer, amt, srcCard) => HandleBurnApplied(targetPlayer, amt, isCrit: false, srcCard),
                OnBurnAppliedWithCrit = HandleBurnApplied,
                OnPoisonApplied = (targetPlayer, amt, srcCard) => HandlePoisonApplied(targetPlayer, amt, isCrit: false, srcCard),
                OnPoisonAppliedWithCrit = HandlePoisonApplied,
                OnHealApplied = (targetPlayer, amt, srcCard) => HandleHealApplied(targetPlayer, amt, isCrit: false, srcCard),
                OnHealAppliedWithCrit = (targetPlayer, amt, isCrit, srcCard) => HandleHealApplied(targetPlayer, amt, isCrit, srcCard),
                OnReviveHealApplied = HandleReviveHealApplied,
                OnRegenApplied = (targetPlayer, amt, srcCard, durationTarget) => HandleRegenApplied(targetPlayer, amt, isCrit: false, srcCard, durationTarget),
                OnRegenAppliedWithCrit = HandleRegenApplied,
                OnHasteApplied = (targetCard, ms, srcCard) =>
                    ApplyCardStatusDuration(self, targetCard, ms, srcCard, "PercentHasteReduction", checkRadiantAndFlying: false, CombatEventType.HasteApplied, "TTriggerOnCardPerformedHaste", "Haste", static c => c.HasteMs, static (c, v) => c.HasteMs = v),
                OnSlowApplied = (targetCard, ms, srcCard) =>
                    ApplyCardStatusDuration(self, targetCard, ms, srcCard, "PercentSlowReduction", checkRadiantAndFlying: true, CombatEventType.SlowApplied, "TTriggerOnCardPerformedSlow", "Slow", static c => c.SlowMs, static (c, v) => c.SlowMs = v),
                OnFreezeApplied = (targetCard, ms, srcCard) =>
                    ApplyCardStatusDuration(self, targetCard, ms, srcCard, "PercentFreezeReduction", checkRadiantAndFlying: true, CombatEventType.FreezeApplied, "TTriggerOnCardPerformedFreeze", "Freeze", static c => c.FreezeMs, static (c, v) => c.FreezeMs = v),
                OnChargeApplied = (targetCard, ms, srcCard) =>
                {
                    // Bug-06 对齐官方 Conditionals.ChargePriorities：允许对空弹药（Ammo == 0）有冷却物品充能（推进进度并派发 Charged / PerformedCharge，保留充能进度但缺弹期间不触发开火，装填后立刻衔接）
                    if (targetCard == null || targetCard.IsDestroyed || targetCard.IsDisabled || !targetCard.HasActiveCooldown || ms <= 0) return;
                    var pctRed = Math.Clamp(targetCard.GetAttribute("PercentChargeReduction"), 0, 100);
                    int actual = Math.Max(0, (int)Math.Round(ms * (1.0 - pctRed / 100.0)));
                    var cardOwner = FindCardOwnerFast(targetCard, activeBoardOnly: true);
                    if (!RunBeforeStatusHook(self, cardOwner, srcCard, targetCard, "Charge", ref actual)) return;
                    if (actual <= 0) return;
                    int cdMax = cardOwner != null ? GetEffectiveCardCooldownMaxMs(targetCard, cardOwner) : GetCardCooldownMaxMs(targetCard);
                    // 修复 P1-54：单次充能严格钳制至 cdMax（对齐官方 Value = Min(ValueMax, Value + amount)），超额充能不溢出至下一周期
                    double rawCharged = targetCard.CooldownProgressMs + actual;
                    if (hexRuntime != null && cardOwner != null && rawCharged > cdMax)
                        hexRuntime.OnChargeOverflow(cardOwner, targetCard, rawCharged - cdMax, timeMs);
                    targetCard.CooldownProgressMs = Math.Min(cdMax, targetCard.CooldownProgressMs + actual);
                    if (metricsSink != null)
                    {
                        int actorSide = GetPlayerSide(self);
                        int tgtSide = cardOwner != null ? GetPlayerSide(cardOwner) : actorSide;
                        metricsSink.OnControl(timeMs, actorSide, tgtSide, CombatControlKind.Charge, actual, srcCard?.InstanceId, targetCard.InstanceId, activeExec.TriggerSourceCardInstanceId);
                    }
                    if (recordEvents)
                        Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.ChargeApplied, SourceCardInstanceId = srcCard?.InstanceId, TargetCardInstanceId = targetCard.InstanceId, Value = actual });
                    DispatchEvent("TTriggerOnCardCharged", self, srcCard, targetCard, self);
                    DispatchEvent("TTriggerOnCardPerformedCharge", self, srcCard, targetCard, self);

                    // 7.5：Charge 推满冷却时在当前 50ms tick 立即触发（受单卡内置冷却与防死循环帧预算约束）
                    if (cardOwner == null) return;
                    CompleteReadyCooldowns(cardOwner, cardOwner == p1 ? p2 : p1, targetCard, countFirstAsDepth: true);
                },
                OnActionCostSpent = (srcCard, attr, amt) =>
                {
                    if (auraTracker.MatchesPlayerAttr(attr) || auraTracker.MatchesCardAttr(srcCard, attr))
                    {
                        auraDirty = true;
                        FlushDirtyAurasIfNeeded();
                    }
                    if (recordEvents && srcCard != null)
                        Emit(new CombatEvent
                        {
                            TimeMs = timeMs,
                            Type = CombatEventType.ActionCostSpent,
                            SourcePlayerId = self.PlayerId,
                            SourceCardInstanceId = srcCard.InstanceId,
                            Detail = attr,
                            Value = amt
                        });
                },
                OnForceUseRequested = (targetCard, srcCard) =>
                {
                    if (forceUseDepth >= MaxForceUseDepth || tickCascadeFires >= MaxTickCascadeFires || targetCard == null || targetCard.IsDestroyed || targetCard.IsDisabled)
                        return;
                    if (activeFiringCards.Contains(targetCard))
                        return;
                    if (tickCardFireCounts.GetValueOrDefault(targetCard, 0) >= MaxSameTickCardFires)
                        return;
                    // 对齐 BazaarCardDealer.cs:1099：被冻结、无有效冷却或空弹药时禁止强制触发
                    if (targetCard.FreezeMs > 0 || !targetCard.HasActiveCooldown)
                        return;
                    int targetAmmoMax = targetCard.EffectiveAmmoMax;
                    if (targetAmmoMax > 0 && targetCard.CurrentAmmo <= 0)
                        return;
                    var owner = FindCardOwnerFast(targetCard, activeBoardOnly: true);
                    if (owner == null) return;
                    var oppP = owner == p1 ? p2 : p1;
                    tickCascadeFires++;
                    tickCardFireCounts[targetCard] = tickCardFireCounts.GetValueOrDefault(targetCard, 0) + 1;
                    forceUseDepth++;
                    try
                    {
                        FireCard(owner, oppP, targetCard, isForced: true);
                    }
                    finally
                    {
                        forceUseDepth--;
                    }
                },
                OnForceTriggerRequested = (targetPlayer, trigNode, srcCard) =>
                {
                    if (trigNode == null || string.IsNullOrEmpty(trigNode.Type))
                        return;
                    if (dispatchDepth >= MaxDispatchDepth || tickTotalActions >= MaxTickTotalActions || combatTotalActions >= MaxCombatTotalActions)
                        return;
                    dispatchDepth++;
                    try
                    {
                        EnsureTriggerIndex();
                        string evType = trigNode.Type;
                        string? attrName = trigNode.AttributeType ?? trigNode.AttributeChanged;
                        if (ReferenceEquals(targetPlayer, p1))
                        {
                            p1TriggerIndex.TryGetValue(evType, out var targetList);
                            if (targetList != null && targetList.Count > 0)
                                DispatchMerged(targetList, null, evType, srcCard, null, targetPlayer, attrName, 0, 0);
                        }
                        else if (ReferenceEquals(targetPlayer, p2))
                        {
                            p2TriggerIndex.TryGetValue(evType, out var targetList);
                            if (targetList != null && targetList.Count > 0)
                                DispatchMerged(null, targetList, evType, srcCard, null, targetPlayer, attrName, 0, 0);
                        }
                    }
                    finally
                    {
                        dispatchDepth--;
                    }
                },
                OnBeginSandstormRequested = () =>
                {
                    if (!sandstormActive)
                    {
                        sandstormForceStarted = true;
                        sandstormActive = true;
                        sandstormPendingImmediateTick = true;
                        sandstormElapsedMs = 0;
                        ValueAndConditionEvaluator.SetSandstormActive(p1BaseCtx, true);
                        ValueAndConditionEvaluator.SetSandstormActive(p2BaseCtx, true);
                        RecalculateCombatAuras();
                        if (!sandstormWarned)
                        {
                            sandstormWarned = true;
                            if (recordEvents)
                                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.SandstormWarning, Detail = "ForcedSandstorm" });
                        }
                        // P2-44：沙暴为全局环境事件，subjectPlayer 规范化为 null 避免对 P2 侧误传 p1
                        DispatchEvent("TTriggerOnSandstorm", p1, null, null, null);
                    }
                },
                OnCardEnchanted = (cardOwner, enchantedCard) =>
                {
                    triggerIndexDirty = true;
                    tempoIntervalDirty = true;
                    RefreshCombatAuraDependencyMask();
                    auraDirty = true;
                    FlushDirtyAurasIfNeeded();

                    // 仅追踪战前已存在的卡牌（CombatSourceCard != null），供战后精准还原临时附魔并跳过战中纯临时生成卡
                    if (cardOwner != null && enchantedCard != null && enchantedCard.CombatSourceCard != null)
                    {
                        combatEnchantChanges ??= new Dictionary<(string OwnerPlayerId, string CardInstanceId), (CardInstance SimCard, string? LastCombatEnchantment)>();
                        var key = (cardOwner.PlayerId, enchantedCard.InstanceId);
                        combatEnchantChanges[key] = (enchantedCard, enchantedCard.Enchantment);
                    }
                },
                OnBoardTopologyChanged = (_, _) =>
                {
                    // D1-P1-11：附魔摘除/变形/标签变更/任务完成等导致能力或棋盘拓扑变更时，先刷新归属快表与光环依赖追踪器再强制重算全量光环
                    InvalidateCardOwnerMap();
                    triggerIndexDirty = true;
                    tempoIntervalDirty = true;
                    RefreshCombatAuraDependencyMask();
                    auraDirty = true;
                    FlushDirtyAurasIfNeeded();
                },
                OnCardTriggeredEvent = (evName, subjOwner, subjOpp, srcCard) =>
                {
                    if (evName is "TTriggerOnCardTransformed" or "TTriggerOnCardAfterTransform" or "TTriggerOnCardEnchanted" or "TTriggerOnCardUpgraded")
                    {
                        InvalidateCardOwnerMap();
                        triggerIndexDirty = true;
                        RefreshCombatAuraDependencyMask();
                        auraDirty = true;
                        FlushDirtyAurasIfNeeded();
                    }
                    if (evName == "TTriggerOnPlayerEnraged")
                    {
                        SyncEnragedState(p1);
                        SyncEnragedState(p2);
                        RecalculateCombatAuras();
                    }
                    DispatchEvent(evName, subjOwner, srcCard, srcCard, subjOwner);
                },
                OnDetailedTriggeredEvent = (evName, actor, src, tgt, subj, attr, prev, cur) =>
                {
                    if (metricsSink != null)
                    {
                        if (evName == "TTriggerOnPlayerAttributeChanged"
                            && string.Equals(attr, "HealthMax", StringComparison.OrdinalIgnoreCase)
                            && cur > prev)
                        {
                            int hpMaxGain = SafeMath.ToSafeInt(cur - prev, 0, SafeMath.DefaultCombatMax);
                            if (hpMaxGain > 0)
                            {
                                int subjSide = GetPlayerSide(subj ?? actor);
                                metricsSink.OnDefense(timeMs, subjSide, CombatDefenseKind.HealthMaxGain, hpMaxGain, hpMaxGain, isCrit: false, src?.InstanceId, activeExec.TriggerSourceCardInstanceId);
                            }
                        }
                        else if (evName is "TTriggerOnCardStartedFlying" or "TTriggerOnCardStoppedFlying")
                        {
                            int tgtSide = GetPlayerSide(subj ?? actor);
                            int srcSide = GetCardSide(src, tgtSide);
                            metricsSink.OnControl(timeMs, srcSide, tgtSide, CombatControlKind.FlyingChanged, evName == "TTriggerOnCardStartedFlying" ? 1 : 0, src?.InstanceId, tgt?.InstanceId, activeExec.TriggerSourceCardInstanceId);
                        }
                        else if (evName == "TTriggerOnCardPerformedDestruction")
                        {
                            int actorSide = GetPlayerSide(actor);
                            int tgtSide = GetPlayerSide(subj ?? actor);
                            metricsSink.OnControl(timeMs, actorSide, tgtSide, CombatControlKind.Destroy, 1, src?.InstanceId, tgt?.InstanceId, activeExec.TriggerSourceCardInstanceId);
                        }
                    }
                    if (evName is "TTriggerOnCardStartedFlying" or "TTriggerOnCardStoppedFlying")
                    {
                        // 飞行跃迁事件常先于 CardAttributeChanged("Flying") 派发，前置刷新状态光环确保监听回调立刻读取最新飞行态光环
                        MarkCardStatusDirty();
                        FlushDirtyAurasIfNeeded();
                    }
                    if (evName is "TTriggerOnCardPerformedDestruction" or "TTriggerOnCardDisabled")
                    {
                        CancelPendingMulticasts(tgt ?? src);
                        if (evName == "TTriggerOnCardDisabled")
                            combatAuraPlanCache.InvalidateAll();
                    }
                    if (evName is "TTriggerOnCardPerformedDestruction" or "TTriggerOnCardRepaired")
                    {
                        triggerIndexDirty = true;
                        RefreshCombatAuraDependencyMask();
                        auraDirty = true;
                        FlushDirtyAurasIfNeeded();
                    }
                    if (evName is "TTriggerOnCardTransformed" or "TTriggerOnCardAfterTransform" or "TTriggerOnCardEnchanted" or "TTriggerOnCardUpgraded")
                    {
                        if (evName == "TTriggerOnCardTransformed")
                            CancelPendingMulticasts(tgt ?? src);
                        InvalidateCardOwnerMap();
                        triggerIndexDirty = true;
                        RefreshCombatAuraDependencyMask();
                        auraDirty = true;
                        FlushDirtyAurasIfNeeded();
                    }
                    if (evName == "TTriggerOnPlayerEnraged")
                    {
                        SyncEnragedState(p1);
                        SyncEnragedState(p2);
                        RecalculateCombatAuras();
                    }
                    else if (!string.IsNullOrEmpty(attr))
                    {
                        if (evName == "TTriggerOnPlayerAttributeChanged")
                        {
                            if (attr.Contains("Tempo", StringComparison.OrdinalIgnoreCase))
                                tempoIntervalDirty = true;
                            MarkPlayerAttrDirty(attr);
                            FlushDirtyAurasIfNeeded();
                        }
                        else if (evName == "TTriggerOnCardAttributeChanged")
                        {
                            MarkCardAttrDirty(tgt ?? src, attr);
                            if (!deferAuraFlushDuringStatGainBatch)
                                FlushDirtyAurasIfNeeded();
                            if (probeHasThresholdSpecs)
                                SampleQuestProbePeaks();
                        }
                    }
                    DispatchEvent(evName, actor, src, tgt, subj, attr, prev, cur);
                },
                OnQuestCompleted = completedCard =>
                {
                    if (probeSimCards != null && questProbe != null)
                    {
                        for (int qi = 0; qi < probeSimCards.Length; qi++)
                        {
                            if (ReferenceEquals(probeSimCards[qi], completedCard))
                            {
                                var spec = questProbe.Specs[qi];
                                if (completedCard.IsQuestCompleted(spec.QuestKey) || completedCard.Template.Quests?.Any(q => q.EffectiveRepeatable && q.Entries.Any(e => string.Equals(e.AttributeType, spec.QuestKey, StringComparison.OrdinalIgnoreCase))) == true)
                                    questProbe.Completed[qi] = true;
                            }
                        }
                    }
                    triggerIndexDirty = true;
                    // #29：任务完成可能解锁纯光环奖励（如 Life Conduit / Idol of Decay / Eternal Torch 的 q2 +1 Multicast），
                    // 即使 OnBoardTopologyChanged 未被外部重算兜底，也即时刷新依赖掩码并重算光环（已有 auraRecalcDepth 防环）
                    RefreshCombatAuraDependencyMask();
                    RecalculateCombatAuras();
                    if (questDispatchDepth < 4)
                    {
                        questDispatchDepth++;
                        try
                        {
                            var owner = FindCardOwnerFast(completedCard) ?? p2;
                            DispatchEvent("TTriggerOnCardQuestCompleted", owner, completedCard, completedCard, owner);
                        }
                        finally
                        {
                            questDispatchDepth--;
                        }
                    }
                },
                OnBeforeCardStateChange = (targetCard, srcCard, changeKind, reason) =>
                {
                    if (mechanicRuntime == null) return true;
                    var targetOwner = FindCardOwnerFast(targetCard) ?? p2;
                    var pipeEv = new CombatPipelineEvent
                    {
                        HookName = "BeforeCardStateChange",
                        TimeMs = timeMs,
                        SourcePlayer = self,
                        TargetPlayer = targetOwner,
                        SourceCard = srcCard,
                        TargetCard = targetCard,
                        ChangeKind = changeKind,
                        Reason = reason
                    };
                    mechanicRuntime.DispatchPipeline(pipeEv);
                    return !pipeEv.Cancelled;
                },
                // P0-33：战中 Spawn / Transform 动态懒初始化与增删自定义机制绑定（同步原地重建归属快表并即时刷新光环）
                OnCardSpawned = (owner, spawnedCard) =>
                {
                    InvalidateCardOwnerMap();
                    triggerIndexDirty = true;
                    RefreshCombatAuraDependencyMask();
                    auraDirty = true;
                    if (spawnedCard != null)
                    {
                        if (mechanicRuntime == null && CombatMechanicRuntime.CardNeedsMechanicRuntime(spawnedCard, activeMechDefs))
                            EnsureMechanicRuntime();
                        mechanicRuntime?.RegisterCard(owner, spawnedCard);
                    }
                    FlushDirtyAurasIfNeeded();
                },
                OnCardTransformed = (owner, oldCard, newCard) =>
                {
                    CancelPendingMulticasts(oldCard);
                    InvalidateCardOwnerMap();
                    triggerIndexDirty = true;
                    RefreshCombatAuraDependencyMask();
                    auraDirty = true;
                    if (mechanicRuntime == null && CombatMechanicRuntime.CardNeedsMechanicRuntime(newCard, activeMechDefs))
                        EnsureMechanicRuntime();
                    if (mechanicRuntime != null)
                        mechanicRuntime.ReplaceCard(owner, oldCard, newCard);
                    FlushDirtyAurasIfNeeded();
                },
                // #6327 根治：将 TActionCardDestroy / TActionCardDisable 战内摧毁（含自毁）统一路由至海克斯运行时（涅槃修复/残骸回收）
                OnCardDestroyed = (cardOwner, destroyedCard) =>
                {
                    CancelPendingMulticasts(destroyedCard);
                    hexRuntime?.OnCardDestroyed(cardOwner, destroyedCard, timeMs);
                    auraDirty = true;
                }
            };
        }

        // ── V4 奇境探险五大战斗原语实现 ──────────────────────────────────────────
        IReadOnlyList<CardInstance> GetCombatStashSource(PlayerState owner)
        {
            if (owner.CombatStashSnapshot is { Count: > 0 })
                return owner.CombatStashSnapshot;
            if (ReferenceEquals(owner, p1) && mod.P1StashCards is { Count: > 0 })
            {
                if (cachedClonedModP1Stash == null)
                {
                    var clonedList = new List<CardInstance>(mod.P1StashCards.Count);
                    for (int i = 0; i < mod.P1StashCards.Count; i++)
                    {
                        var raw = mod.P1StashCards[i];
                        if (raw != null)
                            clonedList.Add(raw.CloneForCombatInternal(resetImmediately: true));
                    }
                    cachedClonedModP1Stash = clonedList;
                    p1.CombatStashSnapshot = clonedList;
                    InvalidateCardOwnerMap();
                }
                return cachedClonedModP1Stash;
            }
            return owner.Stash.Cards;
        }

        void ExecuteProjectStashToHand(PlayerState owner, CardInstance selfCard, IReadOnlyList<CardInstance>? explicitTargets, double ratio)
        {
            var stashItems = GetCombatStashSource(owner);
            if (stashItems == null || stashItems.Count == 0) return;

            var legalTagUnion = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            double maxDamage = 0, maxShield = 0, maxBurn = 0, maxPoison = 0;
            for (int i = 0; i < stashItems.Count; i++)
            {
                var sc = stashItems[i];
                if (sc == null || sc.IsDestroyed || sc.IsDisabled) continue;
                foreach (var tag in sc.GetOfficialVisibleTags())
                {
                    if (CardTagContract.IsOfficialVisibleCardTag(tag))
                        legalTagUnion.Add(tag.Trim());
                }
                maxDamage = Math.Max(maxDamage, Math.Max(0, sc.GetAttribute("DamageAmount")));
                maxShield = Math.Max(maxShield, Math.Max(0, sc.GetAttribute("ShieldApplyAmount")));
                maxBurn = Math.Max(maxBurn, Math.Max(0, sc.GetAttribute("BurnApplyAmount")));
                maxPoison = Math.Max(maxPoison, Math.Max(0, sc.GetAttribute("PoisonApplyAmount")));
            }

            var recipients = new List<CardInstance>(4);
            if (explicitTargets != null && explicitTargets.Count > 0)
            {
                for (int i = 0; i < explicitTargets.Count; i++)
                {
                    var t = explicitTargets[i];
                    if (t != null && !recipients.Contains(t))
                        recipients.Add(t);
                }
            }
            else
            {
                if (selfCard != null) recipients.Add(selfCard);
                if (selfCard != null && owner.Hand.Cards.Contains(selfCard))
                {
                    foreach (var nb in owner.Hand.GetNeighbors(selfCard, includeDestroyed: false))
                    {
                        if (!recipients.Contains(nb))
                            recipients.Add(nb);
                    }
                }
            }

            double bonusDmg = Math.Round(maxDamage * ratio);
            double bonusShield = Math.Round(maxShield * ratio);
            double bonusBurn = Math.Round(maxBurn * ratio);
            double bonusPoison = Math.Round(maxPoison * ratio);

            for (int i = 0; i < recipients.Count; i++)
            {
                var target = recipients[i];
                if (target.IsDestroyed || target.IsDisabled) continue;
                foreach (var tag in legalTagUnion)
                {
                    if (!target.HasTag(tag))
                        target.AddTag(tag, DurationTarget.Combat);
                }
                if (bonusDmg > 0) { target.ModifyAttribute("DamageAmount", "Add", bonusDmg, DurationTarget.Combat); MarkCardAttrDirty(target, "DamageAmount"); }
                if (bonusShield > 0) { target.ModifyAttribute("ShieldApplyAmount", "Add", bonusShield, DurationTarget.Combat); MarkCardAttrDirty(target, "ShieldApplyAmount"); }
                if (bonusBurn > 0) { target.ModifyAttribute("BurnApplyAmount", "Add", bonusBurn, DurationTarget.Combat); MarkCardAttrDirty(target, "BurnApplyAmount"); }
                if (bonusPoison > 0) { target.ModifyAttribute("PoisonApplyAmount", "Add", bonusPoison, DurationTarget.Combat); MarkCardAttrDirty(target, "PoisonApplyAmount"); }
            }

            RefreshCombatAuraDependencyMask();
            RecalculateCombatAuras();
        }

        bool ExecuteProxyFireStashCard(PlayerState owner, CardInstance? sourceCard)
        {
            bool isP2Owner = ReferenceEquals(owner, p2);
            if (isP2Owner)
            {
                if (p2ProxyStashTriggers >= MaxProxyStashTriggersPerSide) return false;
            }
            else
            {
                if (p1ProxyStashTriggers >= MaxProxyStashTriggersPerSide) return false;
            }

            var stashItems = GetCombatStashSource(owner);
            if (stashItems == null || stashItems.Count == 0) return false;

            var candidates = new List<CardInstance>(stashItems.Count);
            for (int i = 0; i < stashItems.Count; i++)
            {
                var sc = stashItems[i];
                if (sc == null || sc.IsDestroyed || sc.IsDisabled) continue;
                bool hasFiredAb = false;
                for (int ai = 0; ai < sc.ActiveAbilities.Count; ai++)
                {
                    if (string.Equals(sc.ActiveAbilities[ai].Trigger?.Type, "TTriggerOnCardFired", StringComparison.OrdinalIgnoreCase))
                    {
                        hasFiredAb = true;
                        break;
                    }
                }
                if (hasFiredAb)
                    candidates.Add(sc);
            }
            if (candidates.Count == 0) return false;

            var picked = candidates[rng.Next(candidates.Count)];
            if (isP2Owner) p2ProxyStashTriggers++; else p1ProxyStashTriggers++;

            EnsureCardOwnerMap();
            cardOwnerMap[picked] = new RuleExecutionContext.CardOwnerLocation(owner, 1);

            var opp = isP2Owner ? p1 : p2;
            var baseCtx = isP2Owner ? p2BaseCtx : p1BaseCtx;
            var abCtx = baseCtx.WithCards(picked, picked, picked);
            ValueAndConditionEvaluator.SetSandstormActive(abCtx, sandstormActive);
            abCtx.TimeMs = timeMs;

            if (recordEvents)
            {
                Emit(new CombatEvent
                {
                    TimeMs = timeMs,
                    Type = CombatEventType.CardFired,
                    SourcePlayerId = owner.PlayerId,
                    TargetPlayerId = opp.PlayerId,
                    SourceCardInstanceId = picked.InstanceId,
                    Value = 1,
                    Detail = "ProxyFireStash"
                });
            }

            var prevCastCard = activeExec.CurrentCastCard;
            var prevInCardFired = activeExec.InCardFiredExecution;
            var prevAb = activeExec.AbilityId;
            var prevAbObj = activeExec.Ability;
            var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
            activeExec.CurrentCastCard = picked;
            activeExec.InCardFiredExecution = true;
            activeExec.TriggerSourceCardInstanceId = sourceCard?.InstanceId ?? picked.InstanceId;
            try
            {
                for (int ai = 0; ai < picked.ActiveAbilities.Count; ai++)
                {
                    var ab = picked.ActiveAbilities[ai];
                    if (!string.Equals(ab.Trigger?.Type, "TTriggerOnCardFired", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, abCtx))
                        continue;
                    if (!TryReserveAbilityLimit(picked, ab))
                        continue;
                    activeExec.AbilityId = ab.Id;
                    activeExec.Ability = ab;
                    AbilityExecutor.ExecuteAction(ab.Action, picked, abCtx);
                }
            }
            finally
            {
                activeExec.CurrentCastCard = prevCastCard;
                activeExec.InCardFiredExecution = prevInCardFired;
                activeExec.AbilityId = prevAb;
                activeExec.Ability = prevAbObj;
                activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
            }

            SyncEnragedState(p1);
            SyncEnragedState(p2);
            RecalculateCombatAurasIfDynamic();
            return true;
        }

        bool ExecuteHalfChargedMulticast(PlayerState owner, CardInstance? sourceCard)
        {
            bool isP2Owner = ReferenceEquals(owner, p2);
            if (isP2Owner)
            {
                if (p2HalfChargedTriggers >= MaxHalfChargedTriggersPerSide) return false;
            }
            else
            {
                if (p1HalfChargedTriggers >= MaxHalfChargedTriggersPerSide) return false;
            }

            var candidates = new List<CardInstance>(owner.Hand.Cards.Count);
            for (int i = 0; i < owner.Hand.Cards.Count; i++)
            {
                var c = owner.Hand.Cards[i];
                if (c.IsDestroyed || c.IsDisabled || c.IsTransformed || c.FreezeMs > 0 || !c.HasActiveCooldown)
                    continue;
                int ammoMax = c.EffectiveAmmoMax;
                if (ammoMax > 0 && c.CurrentAmmo <= 0)
                    continue;
                int cdMax = GetEffectiveCardCooldownMaxMs(c, owner);
                if (cdMax > 0 && c.CooldownProgressMs * 2 >= cdMax)
                    candidates.Add(c);
            }
            if (candidates.Count == 0) return false;

            var picked = candidates[rng.Next(candidates.Count)];
            if (isP2Owner) p2HalfChargedTriggers++; else p1HalfChargedTriggers++;

            var opp = isP2Owner ? p1 : p2;
            var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
            if (sourceCard != null)
                activeExec.TriggerSourceCardInstanceId = sourceCard.InstanceId;
            try
            {
                FireCard(owner, opp, picked, isForced: true, minMulticastOverride: 2);
            }
            finally
            {
                activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
            }
            return true;
        }

        void TryTriggerCircularAdjacentCharge(PlayerState owner, CardInstance firedCard)
        {
            if (!owner.Hand.IsCircular || firedCard == null || !owner.Hand.Cards.Contains(firedCard))
                return;
            bool isP2Owner = ReferenceEquals(owner, p2);
            int chargeMs = isP2Owner ? p2CircularAdjacentChargeMs : p1CircularAdjacentChargeMs;
            if (chargeMs <= 0) return;

            if (isP2Owner)
            {
                if (p2CircularChargeTriggers >= MaxCircularChargeTriggersPerSide || timeMs < p2CircularChargeNextAllowedMs)
                    return;
            }
            else
            {
                if (p1CircularChargeTriggers >= MaxCircularChargeTriggersPerSide || timeMs < p1CircularChargeNextAllowedMs)
                    return;
            }

            var (leftmost, rightmost) = owner.Hand.GetActiveEndpoints();
            if (leftmost == null || rightmost == null) return;

            // 先记账再充能，严格阻断同帧链式重入死循环
            if (isP2Owner)
            {
                p2CircularChargeTriggers++;
                p2CircularChargeNextAllowedMs = timeMs + 250;
            }
            else
            {
                p1CircularChargeTriggers++;
                p1CircularChargeNextAllowedMs = timeMs + 250;
            }

            var ownerCtx = isP2Owner ? p2BaseCtx : p1BaseCtx;
            if (!leftmost.IsDestroyed && !leftmost.IsDisabled && leftmost.HasActiveCooldown)
                ownerCtx.OnChargeApplied?.Invoke(leftmost, chargeMs, firedCard);
            if (!rightmost.IsDestroyed && !rightmost.IsDisabled && rightmost.HasActiveCooldown)
                ownerCtx.OnChargeApplied?.Invoke(rightmost, chargeMs, firedCard);
        }

        void ExecuteBossSwapAndCharge()
        {
            if (bossSwapTriggerCount >= MaxBossSwapTriggersPerCombat) return;
            bossSwapTriggerCount++;

            // 1. 仅在战中克隆态 p1.Hand 随机交换 2 件激活物品槽位（绝不改 originalP1 局外存档）
            var activeP1 = new List<CardInstance>(p1.Hand.Cards.Count);
            for (int i = 0; i < p1.Hand.Cards.Count; i++)
            {
                var c = p1.Hand.Cards[i];
                if (!c.IsDestroyed && !c.IsDisabled && !c.IsTransformed && c.StartSlot >= 0)
                    activeP1.Add(c);
            }

            if (activeP1.Count >= 2)
            {
                int idxA = rng.Next(activeP1.Count);
                int idxB = rng.Next(activeP1.Count - 1);
                if (idxB >= idxA) idxB++;
                var cardA = activeP1[idxA];
                var cardB = activeP1[idxB];

                var snapshot = new List<(CardInstance Card, int Slot)>(p1.Hand.Cards.Count);
                for (int i = 0; i < p1.Hand.Cards.Count; i++)
                    snapshot.Add((p1.Hand.Cards[i], p1.Hand.Cards[i].StartSlot));

                bool swapped = false;
                if (cardA.SlotWidth == cardB.SlotWidth)
                {
                    (cardA.StartSlot, cardB.StartSlot) = (cardB.StartSlot, cardA.StartSlot);
                    swapped = p1.Hand.ValidateInvariants(out _);
                }
                else
                {
                    var ordered = p1.Hand.Cards.Where(c => c.StartSlot >= 0).OrderBy(c => c.StartSlot).ToList();
                    int posA = ordered.IndexOf(cardA);
                    int posB = ordered.IndexOf(cardB);
                    if (posA >= 0 && posB >= 0)
                    {
                        (ordered[posA], ordered[posB]) = (ordered[posB], ordered[posA]);
                        int cursor = 0;
                        bool packedOk = true;
                        for (int oi = 0; oi < ordered.Count; oi++)
                        {
                            var oc = ordered[oi];
                            int w = oc.SlotWidth;
                            bool placed = false;
                            while (cursor + w <= BoardGrid.Capacity)
                            {
                                bool fit = true;
                                for (int s = cursor; s < cursor + w; s++)
                                {
                                    if (!p1.Hand.IsSlotUnlocked(s)) { fit = false; cursor = s + 1; break; }
                                }
                                if (fit)
                                {
                                    oc.StartSlot = cursor;
                                    cursor += w;
                                    placed = true;
                                    break;
                                }
                            }
                            if (!placed) { packedOk = false; break; }
                        }
                        swapped = packedOk && p1.Hand.ValidateInvariants(out _);
                    }
                }

                if (!swapped)
                {
                    for (int i = 0; i < snapshot.Count; i++)
                        snapshot[i].Card.StartSlot = snapshot[i].Slot;
                }
                else
                {
                    p1.Hand.Cards.Sort((x, y) => x.StartSlot.CompareTo(y.StartSlot));
                    InvalidateCardOwnerMap();
                    triggerIndexDirty = true;
                    RefreshCombatAuraDependencyMask();
                    RecalculateCombatAuras();
                    if (recordEvents)
                    {
                        Emit(new CombatEvent
                        {
                            TimeMs = timeMs,
                            Type = CombatEventType.CardAttributeModified,
                            SourcePlayerId = p2.PlayerId,
                            TargetPlayerId = p1.PlayerId,
                            SourceCardInstanceId = cardA.InstanceId,
                            TargetCardInstanceId = cardB.InstanceId,
                            Detail = "BossSwapPlayerItems"
                        });
                    }
                }
            }

            // 2. 给 Boss（P2）随机 1 件冷却中激活物品充能 BossSwapChargeMs
            if (bossSwapChargeMs > 0)
            {
                var p2Candidates = new List<CardInstance>(p2.Hand.Cards.Count);
                for (int i = 0; i < p2.Hand.Cards.Count; i++)
                {
                    var c = p2.Hand.Cards[i];
                    if (!c.IsDestroyed && !c.IsDisabled && !c.IsTransformed && c.HasActiveCooldown)
                        p2Candidates.Add(c);
                }
                if (p2Candidates.Count > 0)
                {
                    var pickedBoss = p2Candidates[rng.Next(p2Candidates.Count)];
                    p2BaseCtx.OnChargeApplied?.Invoke(pickedBoss, bossSwapChargeMs, null);
                }
            }
        }

        void EnsureMechanicRuntime()
        {
            if (mechanicRuntime != null) return;
            if (frozenDefs.Count == 0 && (activeInterceptors == null || activeInterceptors.Count == 0)) return;

            mechanicRuntime = new CombatMechanicRuntime(
                p1,
                p2,
                rng,
                new CombatMechanicHostCallbacks
                {
                    GetTimeMs = () => timeMs,
                    DealDamage = (targetPlayer, srcCard, dmg, bypassShield, vfxKey) =>
                    {
                        if (dmg <= 0) return;
                        var attacker = targetPlayer == p1 ? p2 : p1;
                        double boostedDmg = dmg * GetLagBurstMultiplier(attacker);
                        int actual = ApplyPlayerDamageReduction(targetPlayer, boostedDmg);
                        if (!RunBeforeDamageHook(attacker, targetPlayer, srcCard, "Direct", ref actual)) return;
                        var dmgSplit = ApplyDirectDamage(targetPlayer, actual, bypassShield);
                        if (targetPlayer == p2) p1DmgTotal += actual; else p2DmgTotal += actual;
                        if (metricsSink != null && actual > 0)
                            metricsSink.OnDamage(timeMs, GetPlayerSide(attacker), GetPlayerSide(targetPlayer), CombatDamageKind.Direct, actual, dmgSplit.ShieldAbsorbed, dmgSplit.HpDamage, isCrit: false, srcCard?.InstanceId, activeExec.TriggerSourceCardInstanceId);
                        if (recordEvents)
                            Emit(new CombatEvent
                            {
                                TimeMs = timeMs,
                                Type = CombatEventType.DamageApplied,
                                SourcePlayerId = attacker.PlayerId,
                                TargetPlayerId = targetPlayer.PlayerId,
                                SourceCardInstanceId = srcCard?.InstanceId,
                                Value = actual,
                                ShieldAbsorbed = dmgSplit.ShieldAbsorbed,
                                HpDamage = dmgSplit.HpDamage,
                                VfxKeyOverride = vfxKey
                            });
                        DispatchEvent("TTriggerOnCardPerformedDamage", attacker, srcCard, srcCard, targetPlayer);
                        if (actual > 0)
                            DispatchEvent("TTriggerOnPlayerDamaged", attacker, srcCard, srcCard, targetPlayer, null, 0, actual);
                    },
                    ApplyStatus = (status, actorPlayer, srcCard, targetCard, targetPlayer, amt) =>
                    {
                        var ctx = actorPlayer == p1 ? p1BaseCtx : p2BaseCtx;
                        switch (status.ToLowerInvariant())
                        {
                            case "shield": if (targetPlayer != null) ctx.OnShieldApplied?.Invoke(targetPlayer, amt, srcCard); break;
                            case "burn": if (targetPlayer != null) ctx.OnBurnApplied?.Invoke(targetPlayer, amt, srcCard); break;
                            case "poison": if (targetPlayer != null) ctx.OnPoisonApplied?.Invoke(targetPlayer, amt, srcCard); break;
                            case "heal": if (targetPlayer != null) ctx.OnHealApplied?.Invoke(targetPlayer, amt, srcCard); break;
                            case "regen": if (targetPlayer != null) ctx.OnRegenApplied?.Invoke(targetPlayer, amt, srcCard, DurationTarget.Combat); break;
                            case "haste": if (targetCard != null) ctx.OnHasteApplied?.Invoke(targetCard, amt, srcCard); break;
                            case "slow": if (targetCard != null) ctx.OnSlowApplied?.Invoke(targetCard, amt, srcCard); break;
                            case "freeze": if (targetCard != null) ctx.OnFreezeApplied?.Invoke(targetCard, amt, srcCard); break;
                            case "charge": if (targetCard != null) ctx.OnChargeApplied?.Invoke(targetCard, amt, srcCard); break;
                        }
                    },
                    ChangeCardState = (targetCard, srcCard, changeKind, reason, suppressNormalDestroyTriggers, vfxKey) =>
                    {
                        var targetOwner = FindCardOwnerFast(targetCard) ?? p2;
                        var srcOwner = srcCard != null ? (FindCardOwnerFast(srcCard) ?? p2) : p2;
                        var pipeEv = new CombatPipelineEvent
                        {
                            HookName = "BeforeCardStateChange",
                            TimeMs = timeMs,
                            SourcePlayer = srcOwner,
                            TargetPlayer = targetOwner,
                            SourceCard = srcCard,
                            TargetCard = targetCard,
                            ChangeKind = changeKind,
                            Reason = reason
                        };
                        mechanicRuntime?.DispatchPipeline(pipeEv);
                        if (pipeEv.Cancelled) return;

                        if (changeKind.Equals("Repair", StringComparison.OrdinalIgnoreCase))
                        {
                            if (targetCard.IsTransformed || (!targetCard.IsDisabled && !targetCard.IsDestroyed)) return;
                            targetCard.IsDisabled = false;
                            targetCard.IsDestroyed = false;
                            triggerIndexDirty = true;
                            DispatchEvent("TTriggerOnCardRepaired", targetOwner, srcCard, targetCard, targetOwner);
                        }
                        else if (changeKind.Equals("Disable", StringComparison.OrdinalIgnoreCase)
                                 || changeKind.Equals("Destroy", StringComparison.OrdinalIgnoreCase))
                        {
                            if (targetCard.IsDisabled || targetCard.IsDestroyed) return;
                            if (!suppressNormalDestroyTriggers)
                                DispatchEvent("TTriggerOnBeforeCardDestroyed", targetOwner, srcCard, targetCard, targetOwner);
                            if (changeKind.Equals("Destroy", StringComparison.OrdinalIgnoreCase))
                                targetCard.IsDestroyed = true;
                            else
                                targetCard.IsDisabled = true;
                            CancelPendingMulticasts(targetCard);
                            triggerIndexDirty = true;
                            if (metricsSink != null)
                                metricsSink.OnControl(timeMs, GetPlayerSide(srcOwner), GetPlayerSide(targetOwner), CombatControlKind.Destroy, 1, srcCard?.InstanceId, targetCard.InstanceId, activeExec.TriggerSourceCardInstanceId);
                            if (recordEvents)
                            {
                                Emit(new CombatEvent
                                {
                                    TimeMs = timeMs,
                                    Type = CombatEventType.CardDestroyed,
                                    SourcePlayerId = srcOwner.PlayerId,
                                    TargetPlayerId = targetOwner.PlayerId,
                                    SourceCardInstanceId = srcCard?.InstanceId,
                                    TargetCardInstanceId = targetCard.InstanceId,
                                    Detail = reason ?? (targetCard.Template.Localization?.Title?.Text ?? targetCard.Template.Id),
                                    VfxKeyOverride = vfxKey
                                });
                            }
                            if (!suppressNormalDestroyTriggers)
                            {
                                hexRuntime?.OnCardDestroyed(targetOwner, targetCard, timeMs);
                                if (changeKind.Equals("Disable", StringComparison.OrdinalIgnoreCase))
                                {
                                    DispatchEvent("TTriggerOnCardDisabled", targetOwner, srcCard, targetCard, targetOwner);
                                }
                                else
                                {
                                    DispatchEvent("TTriggerOnCardDestroyed", targetOwner, srcCard, targetCard, targetOwner);
                                }
                                DispatchEvent("TTriggerOnCardPerformedDestruction", srcOwner, srcCard, targetCard, targetOwner);
                            }
                        }
                        RecalculateCombatAuras();
                    },
                    ForceUseCard = (targetCard, srcCard) =>
                    {
                        var owner = FindCardOwnerFast(targetCard, activeBoardOnly: true);
                        var ctx = ReferenceEquals(owner, p1) ? p1BaseCtx : p2BaseCtx;
                        ctx.OnForceUseRequested?.Invoke(targetCard, srcCard);
                    },
                    RecalculateAuras = () => RecalculateCombatAuras(),
                    IsValidVfxKey = key => IsValidVfxKey(key, repo),
                    OnCardCounterSynced = (card, syncAttr, newVal) =>
                    {
                        MarkCardAttrDirty(card, syncAttr);
                        if (!recordEvents) return;
                        var owner = FindCardOwnerFast(card) ?? p2;
                        Emit(new CombatEvent
                        {
                            TimeMs = timeMs,
                            Type = CombatEventType.CardAttributeModified,
                            SourcePlayerId = owner.PlayerId,
                            TargetPlayerId = owner.PlayerId,
                            SourceCardInstanceId = card.InstanceId,
                            TargetCardInstanceId = card.InstanceId,
                            AbilityId = string.Empty,
                            ActionType = "TActionCardModifyAttribute",
                            Detail = syncAttr,
                            Value = newVal
                        });
                    },
                    ProjectStashToHand = (owner, selfCard, explicitTargets, ratio) =>
                    {
                        ExecuteProjectStashToHand(owner, selfCard, explicitTargets, ratio);
                    },
                    ProxyFireStashCard = (owner, selfCard, intervalMs) =>
                    {
                        if (intervalMs is > 0)
                        {
                            int safeInterval = Math.Clamp(intervalMs.Value, 1000, 30000);
                            if (ReferenceEquals(owner, p2))
                            {
                                p2ProxyStashIntervalMs = p2ProxyStashIntervalMs > 0 ? Math.Min(p2ProxyStashIntervalMs, safeInterval) : safeInterval;
                                p2ProxyStashSourceCard = selfCard;
                                nextP2ProxyStashMs = Math.Min(nextP2ProxyStashMs, timeMs + p2ProxyStashIntervalMs);
                            }
                            else
                            {
                                p1ProxyStashIntervalMs = p1ProxyStashIntervalMs > 0 ? Math.Min(p1ProxyStashIntervalMs, safeInterval) : safeInterval;
                                p1ProxyStashSourceCard = selfCard;
                                nextP1ProxyStashMs = Math.Min(nextP1ProxyStashMs, timeMs + p1ProxyStashIntervalMs);
                            }
                        }
                        else
                        {
                            ExecuteProxyFireStashCard(owner, selfCard);
                        }
                    },
                    TriggerHalfChargedMulticast = (owner, selfCard, intervalMs) =>
                    {
                        if (intervalMs is > 0)
                        {
                            int safeInterval = Math.Clamp(intervalMs.Value, 1000, 15000);
                            if (ReferenceEquals(owner, p2))
                            {
                                p2HalfChargedIntervalMs = p2HalfChargedIntervalMs > 0 ? Math.Min(p2HalfChargedIntervalMs, safeInterval) : safeInterval;
                                nextP2HalfChargedMs = Math.Min(nextP2HalfChargedMs, timeMs + p2HalfChargedIntervalMs);
                            }
                            else
                            {
                                p1HalfChargedIntervalMs = p1HalfChargedIntervalMs > 0 ? Math.Min(p1HalfChargedIntervalMs, safeInterval) : safeInterval;
                                nextP1HalfChargedMs = Math.Min(nextP1HalfChargedMs, timeMs + p1HalfChargedIntervalMs);
                            }
                        }
                        else
                        {
                            ExecuteHalfChargedMulticast(owner, selfCard);
                        }
                    },
                    EnableCircularBoard = (owner, chargeMs) =>
                    {
                        owner.Hand.IsCircular = true;
                        int safeCharge = Math.Clamp(chargeMs, 0, 3000);
                        if (ReferenceEquals(owner, p2))
                            p2CircularAdjacentChargeMs = Math.Max(p2CircularAdjacentChargeMs, safeCharge);
                        else
                            p1CircularAdjacentChargeMs = Math.Max(p1CircularAdjacentChargeMs, safeCharge);
                        triggerIndexDirty = true;
                        RefreshCombatAuraDependencyMask();
                        RecalculateCombatAuras();
                    },
                    EnableLagBurst = (owner, burstMs, boostPct, periodicMs) =>
                    {
                        int safeBurst = Math.Clamp(burstMs, 100, 3000);
                        double safeBoost = double.IsFinite(boostPct) ? Math.Clamp(boostPct, 0.0, 200.0) : 45.0;
                        int safePeriodic = periodicMs > 0 ? Math.Clamp(periodicMs, 1000, 30000) : 0;
                        if (ReferenceEquals(owner, p2))
                        {
                            p2LagBurstMs = Math.Max(p2LagBurstMs, safeBurst);
                            p2LagBoostPct = Math.Max(p2LagBoostPct, safeBoost);
                            if (safePeriodic > 0)
                                p2LagPeriodicMs = p2LagPeriodicMs > 0 ? Math.Min(p2LagPeriodicMs, safePeriodic) : safePeriodic;
                        }
                        else
                        {
                            p1LagBurstMs = Math.Max(p1LagBurstMs, safeBurst);
                            p1LagBoostPct = Math.Max(p1LagBoostPct, safeBoost);
                            if (safePeriodic > 0)
                                p1LagPeriodicMs = p1LagPeriodicMs > 0 ? Math.Min(p1LagPeriodicMs, safePeriodic) : safePeriodic;
                        }
                    }
                },
                frozenDefs,
                activeInterceptors);
        }

        p1BaseCtx = CreateBaseContext(p1, p2);
        p2BaseCtx = CreateBaseContext(p2, p1);
        EnsureCardOwnerMap();
        // D1-P2-06：初始化真实沙暴开关态，使 TRunConditionalSandstorm 严格服从沙暴偏移与 sandstormEnabled 开关
        ValueAndConditionEvaluator.SetSandstormActive(p1BaseCtx, sandstormActive);
        ValueAndConditionEvaluator.SetSandstormActive(p2BaseCtx, sandstormActive);

        // #29：补派 t=0 初始光环收敛阶段（p1BaseCtx/p2BaseCtx 构造前）缓存的属性阈值 Quest 变动（如开战即达 75+ 的 Life Conduit / Idol of Decay / Eternal Torch）
        if (pendingInitAuraQuestChanges != null)
        {
            var pendingList = pendingInitAuraQuestChanges;
            pendingInitAuraQuestChanges = null;
            for (int wi = 0; wi < pendingList.Count; wi++)
            {
                var (wOwner, wCard, wAttr, wPrev, wCur) = pendingList[wi];
                if (wCard.IsDestroyed) continue;
                var wCtx = ReferenceEquals(wOwner, p1) ? p1BaseCtx : p2BaseCtx;
                if (wCtx == null || questDispatchDepth >= 4) continue;
                questDispatchDepth++;
                try
                {
                    wCtx.TimeMs = timeMs;
                    wCtx.LastAttributeChangeDelta = Math.Abs(wCur - wPrev);
                    AbilityExecutor.TryAdvanceQuests(
                        "TTriggerOnCardAttributeChanged",
                        wOwner,
                        wCard,
                        wCard,
                        wOwner,
                        wAttr,
                        wPrev,
                        wCur,
                        combatType,
                        "",
                        wCtx);
                }
                finally
                {
                    questDispatchDepth--;
                }
            }
        }

        if (CombatMechanicRuntime.ShouldActivate(p1, p2, activeMechDefs, activeInterceptors is { Count: > 0 }))
        {
            EnsureMechanicRuntime();
        }

        void EnsureTriggerIndex()
        {
            int curTotal = p1.Hand.Cards.Count + p1.Skills.Count + p1.SocketEffects.Count + p1.PlayerEffects.Count + p1.Stash.Cards.Count
                         + p2.Hand.Cards.Count + p2.Skills.Count + p2.SocketEffects.Count + p2.PlayerEffects.Count + p2.Stash.Cards.Count;
            if (!triggerIndexDirty && curTotal == indexedCardTotal)
            {
                if (ownerMapDirty) EnsureCardOwnerMap();
                return;
            }

            InvalidateCardOwnerMap();
            EnsureCardOwnerMap();
            p1TriggerIndex = BuildSideTriggerIndex(p1);
            p2TriggerIndex = BuildSideTriggerIndex(p2);
            p1CardAttrIndex = BuildAttrSubIndex(p1TriggerIndex, "TTriggerOnCardAttributeChanged", isPlayer: false);
            p2CardAttrIndex = BuildAttrSubIndex(p2TriggerIndex, "TTriggerOnCardAttributeChanged", isPlayer: false);
            p1PlayerAttrIndex = BuildAttrSubIndex(p1TriggerIndex, "TTriggerOnPlayerAttributeChanged", isPlayer: true);
            p2PlayerAttrIndex = BuildAttrSubIndex(p2TriggerIndex, "TTriggerOnPlayerAttributeChanged", isPlayer: true);
            hasAnyCooldownMaxWatcher = (LookupAttrSubIndex(p1CardAttrIndex, "CooldownMax")?.Count ?? 0) > 0
                || (LookupAttrSubIndex(p2CardAttrIndex, "CooldownMax")?.Count ?? 0) > 0;
            p1HasQuests = HasAnyQuests(p1);
            p2HasQuests = HasAnyQuests(p2);
            RefreshCombatAuraDependencyMask();
            indexedCardTotal = curTotal;
            triggerIndexDirty = false;
        }

        void DispatchMerged(
            List<IndexedAbility>? p1List,
            List<IndexedAbility>? p2List,
            string eventType,
            CardInstance? sourceCard,
            CardInstance? targetCard,
            PlayerState? subjectPlayer,
            string? attrChanged,
            double prev,
            double cur)
        {
            bool hasP1 = p1List is { Count: > 0 };
            bool hasP2 = p2List is { Count: > 0 };
            if (!hasP1 && !hasP2) return;

            double attrDelta = Math.Abs(cur - prev);
            p1BaseCtx.TimeMs = timeMs;
            p1BaseCtx.LastAttributeChangeDelta = attrDelta;
            p2BaseCtx.TimeMs = timeMs;
            p2BaseCtx.LastAttributeChangeDelta = attrDelta;

            // TTriggerOnPlayerDied（对齐 BazaarCardDealer.cs:2749,2824 OnDeath 即时结算）与 TTriggerOnBeforeCardDestroyed 不进延迟队列：
            // 1. 跨阵营按全局 PriorityRank 桶归并，同级按 IsP1FirstForTick(seed, timeMs) 确定性破平；
            // 2. TTriggerOnPlayerDied 的 savingCard 严格限缩在 ReferenceEquals(owner, subjectPlayer) 单侧，绝不拦截对手监听卡（如 Artificial Heart）；
            // 3. TTriggerOnBeforeCardDestroyed 将双方变形动作与延迟计数统一合并到全局末尾，避免一侧提前变形离场截断跨阵营亡语。
            bool executeAllImmediate = eventType is "TTriggerOnPlayerDied" or "TTriggerOnBeforeCardDestroyed";
            // 第一层开战初始化（t=0）与沙暴启动（3 张卡）保持同步执行（跨阵营按全局 PriorityRank 排定），其诱发的二级非 Immediate 被动正常进入次帧队列；
            // 同时支持动态重索引（#28：如全息投影仪 Hologram Projector 开战变形为冰片 Icicle、实验车库/核心涌流开战附魔出带 TTriggerOnFightStarted 的附魔、
            // 或开战衍生带开战触发的新卡时，按严格优先级 + 从左到右顺序动态补触新增的开战能力）。
            bool isSyncRootEvent = eventType is "TTriggerOnFightStarted" or "TTriggerOnSandstorm";
            if (isSyncRootEvent)
            {
                const int MaxSyncRootExecs = 128;
                bool p1FirstSync = IsP1FirstForTick(seed, timeMs);
                var executedSyncAbilities = new HashSet<(CardInstance Card, AbilityDefinition Ability)>(16);
                List<(PlayerState Owner, CardInstance Card, AbilityDefinition Ability, RuleExecutionContext Ctx, bool ReevaluatePrerequisites)>? syncDeferredCounters = null;
                bool ranAnySync = false;

                bool HasExecutedSync(CardInstance c, AbilityDefinition a)
                    => executedSyncAbilities.Contains((c, a));

                bool TryPickNextSyncEntry(
                    List<IndexedAbility>? curP1,
                    List<IndexedAbility>? curP2,
                    out PlayerState pickedOwner,
                    out CardInstance pickedCard,
                    out AbilityDefinition pickedAb,
                    out RuleExecutionContext pickedCtx,
                    out SelfCounterAbilityKind pickedCounterKind)
                {
                    pickedOwner = null!;
                    pickedCard = null!;
                    pickedAb = null!;
                    pickedCtx = null!;
                    pickedCounterKind = SelfCounterAbilityKind.None;

                    bool TryCandidate(IndexedAbility entry, PlayerState owner, RuleExecutionContext baseCtx,
                        out PlayerState o, out CardInstance c, out AbilityDefinition a, out RuleExecutionContext ctx, out SelfCounterAbilityKind ck)
                    {
                        o = owner;
                        c = entry.Card;
                        a = entry.Ability;
                        ctx = null!;
                        ck = SelfCounterAbilityKind.None;
                        if (c.IsDestroyed || c.IsDisabled) return false;
                        if (HasExecutedSync(c, a)) return false;

                        var abCtx = baseCtx.WithCards(c, sourceCard, targetCard);
                        ValueAndConditionEvaluator.SetSandstormActive(abCtx, sandstormActive);
                        var kind = SelfCounterAbilityClassifier.Classify(c, a, eventType, isCombat: true);
                        if (kind == SelfCounterAbilityKind.ConditionalPostReset)
                        {
                            if (!AbilityExecutor.MatchesTrigger(a.Trigger, eventType, c, owner, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", abCtx))
                                return false;
                            ctx = abCtx;
                            ck = kind;
                            return true;
                        }
                        if (!ValueAndConditionEvaluator.EvaluatePrerequisites(a.Prerequisites, abCtx))
                            return false;
                        if (!AbilityExecutor.MatchesTrigger(a.Trigger, eventType, c, owner, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", abCtx))
                            return false;
                        ctx = abCtx;
                        ck = kind;
                        return true;
                    }

                    int i1 = 0, n1 = curP1?.Count ?? 0;
                    int i2 = 0, n2 = curP2?.Count ?? 0;
                    while (i1 < n1 || i2 < n2)
                    {
                        int r1 = i1 < n1 ? GetAbilityPriorityRank(curP1![i1].Ability.Priority) : int.MaxValue;
                        int r2 = i2 < n2 ? GetAbilityPriorityRank(curP2![i2].Ability.Priority) : int.MaxValue;
                        int curRank = r1 < r2 ? r1 : r2;
                        if (p1FirstSync)
                        {
                            while (i1 < n1 && GetAbilityPriorityRank(curP1![i1].Ability.Priority) == curRank)
                            {
                                if (TryCandidate(curP1[i1++], p1, p1BaseCtx, out pickedOwner, out pickedCard, out pickedAb, out pickedCtx, out pickedCounterKind))
                                    return true;
                            }
                            while (i2 < n2 && GetAbilityPriorityRank(curP2![i2].Ability.Priority) == curRank)
                            {
                                if (TryCandidate(curP2[i2++], p2, p2BaseCtx, out pickedOwner, out pickedCard, out pickedAb, out pickedCtx, out pickedCounterKind))
                                    return true;
                            }
                        }
                        else
                        {
                            while (i2 < n2 && GetAbilityPriorityRank(curP2![i2].Ability.Priority) == curRank)
                            {
                                if (TryCandidate(curP2[i2++], p2, p2BaseCtx, out pickedOwner, out pickedCard, out pickedAb, out pickedCtx, out pickedCounterKind))
                                    return true;
                            }
                            while (i1 < n1 && GetAbilityPriorityRank(curP1![i1].Ability.Priority) == curRank)
                            {
                                if (TryCandidate(curP1[i1++], p1, p1BaseCtx, out pickedOwner, out pickedCard, out pickedAb, out pickedCtx, out pickedCounterKind))
                                    return true;
                            }
                        }
                    }
                    return false;
                }

                for (int syncStep = 0; syncStep < MaxSyncRootExecs; syncStep++)
                {
                    FlushDirtyAurasIfNeeded();
                    EnsureTriggerIndex();
                    List<IndexedAbility>? curP1List = null;
                    List<IndexedAbility>? curP2List = null;
                    if (hasP1) p1TriggerIndex.TryGetValue(eventType, out curP1List);
                    if (hasP2) p2TriggerIndex.TryGetValue(eventType, out curP2List);
                    if (!TryPickNextSyncEntry(curP1List, curP2List, out var syncOwner, out var syncCard, out var syncAb, out var syncCtx, out var syncCounterKind))
                        break;

                    executedSyncAbilities.Add((syncCard, syncAb));

                    if (syncCounterKind == SelfCounterAbilityKind.ConditionalPostReset)
                    {
                        syncDeferredCounters ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext, bool)>(2);
                        syncDeferredCounters.Add((syncOwner, syncCard, syncAb, syncCtx, true));
                        continue;
                    }
                    if (syncCounterKind == SelfCounterAbilityKind.LimiterIncrement)
                    {
                        syncDeferredCounters ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext, bool)>(2);
                        syncDeferredCounters.Add((syncOwner, syncCard, syncAb, syncCtx, false));
                        continue;
                    }
                    if (!TryReserveAbilityLimit(syncCard, syncAb))
                        continue;

                    var prevAb = activeExec.AbilityId;
                    var prevAbObj = activeExec.Ability;
                    var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                    bool prevInCardFired = activeExec.InCardFiredExecution;
                    activeExec.AbilityId = syncAb.Id;
                    activeExec.Ability = syncAb;
                    activeExec.TriggerSourceCardInstanceId = (sourceCard ?? targetCard)?.InstanceId;
                    activeExec.InCardFiredExecution = false;
                    try
                    {
                        AbilityExecutor.ExecuteAction(syncAb.Action, syncCard, syncCtx);
                        ranAnySync = true;
                    }
                    finally
                    {
                        activeExec.AbilityId = prevAb;
                        activeExec.Ability = prevAbObj;
                        activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                        activeExec.InCardFiredExecution = prevInCardFired;
                    }
                    SyncEnragedState(p1);
                    SyncEnragedState(p2);
                    RecalculateCombatAurasIfDynamic();
                    ClampSideAmmo(p1);
                    ClampSideAmmo(p2);
                }

                if (syncDeferredCounters != null)
                {
                    for (int i = 0; i < syncDeferredCounters.Count; i++)
                    {
                        var (_, card, ab, abCtx, reevaluatePrereqs) = syncDeferredCounters[i];
                        if (card.IsDestroyed || card.IsDisabled) continue;
                        if (reevaluatePrereqs && !ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, abCtx))
                            continue;
                        var prevAb = activeExec.AbilityId;
                        var prevAbObj = activeExec.Ability;
                        var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                        activeExec.AbilityId = ab.Id;
                        activeExec.Ability = ab;
                        activeExec.TriggerSourceCardInstanceId = (sourceCard ?? targetCard)?.InstanceId;
                        try
                        {
                            AbilityExecutor.ExecuteAction(ab.Action, card, abCtx);
                        }
                        finally
                        {
                            activeExec.AbilityId = prevAb;
                            activeExec.Ability = prevAbObj;
                            activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                        }
                    }
                }

                if (ranAnySync)
                {
                    RecalculateCombatAurasIfDynamic();
                    ClampSideAmmo(p1);
                    ClampSideAmmo(p2);
                }
                return;
            }
            bool enforceSingleSaveStop = eventType == "TTriggerOnPlayerDied"
                && subjectPlayer != null
                && !subjectPlayer.IsAlive;
            CardInstance? savingCard = null;
            List<(PlayerState Owner, CardInstance Card, AbilityDefinition Ability, RuleExecutionContext Ctx)>? localImmediate = null;
            List<(PlayerState Owner, CardInstance Card, AbilityDefinition Ability, RuleExecutionContext Ctx)>? localImmediateTransforms = null;
            List<(PlayerState Owner, CardInstance Card, AbilityDefinition Ability, RuleExecutionContext Ctx, bool ReevaluatePrerequisites)>? localDeferredCounters = null;
            bool ranInPlaceCounterMutation = false;

            void ProcessEntry(IndexedAbility entry, PlayerState owner, PlayerState opp, RuleExecutionContext baseCtx)
            {
                var card = entry.Card;
                if (card.IsDestroyed || card.IsDisabled) return;
                if (eventType == "TTriggerOnCardFired" && sourceCard != card) return;
                bool isSubjectSide = enforceSingleSaveStop && ReferenceEquals(owner, subjectPlayer);
                // P0-11：同侧首张救活卡触发后完成该卡全部兄弟能力，并跳过同侧其余 TTriggerOnPlayerDied 卡牌（不拦截对手侧）
                if (isSubjectSide && savingCard != null && !ReferenceEquals(card, savingCard)) return;

                var ab = entry.Ability;
                // 零分配前置过滤：绝大多数候选技能不匹配触发器或前置条件，复用 baseCtx 现场保存/还原卡片引用，仅真正入队或执行时才克隆独立 abCtx
                var prevSelfCard = baseCtx.SelfCard;
                var prevTrigSrcCard = baseCtx.TriggerSourceCard;
                var prevTrigTgtCard = baseCtx.TriggerTargetCard;
                baseCtx.SelfCard = card;
                baseCtx.TriggerSourceCard = sourceCard;
                baseCtx.TriggerTargetCard = targetCard;
                ValueAndConditionEvaluator.SetSandstormActive(baseCtx, sandstormActive);

                RuleExecutionContext CloneBoundCtx()
                {
                    var cloned = baseCtx.WithCards(card, sourceCard, targetCard);
                    ValueAndConditionEvaluator.SetSandstormActive(cloned, sandstormActive);
                    return cloned;
                }

                try
                {
                if (executeAllImmediate)
                {
                    if (!AbilityExecutor.MatchesTrigger(ab.Trigger, eventType, card, owner, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", baseCtx))
                        return;

                    var immCounterKind = SelfCounterAbilityClassifier.Classify(card, ab, eventType, isCombat: true);
                    if (immCounterKind == SelfCounterAbilityKind.ConditionalPostReset)
                    {
                        localDeferredCounters ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext, bool)>(2);
                        localDeferredCounters.Add((owner, card, ab, CloneBoundCtx(), true));
                    }
                    else if (immCounterKind == SelfCounterAbilityKind.LimiterIncrement)
                    {
                        if (!ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, baseCtx))
                            return;
                        localDeferredCounters ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext, bool)>(2);
                        localDeferredCounters.Add((owner, card, ab, CloneBoundCtx(), false));
                    }
                    else if (ab.Action?.Type is "TActionCardTransform" or "TActionCardTransformDestroyed" or "TActionCardMirrorTransform")
                    {
                        if (!TryReserveAbilityLimit(card, ab))
                            return;
                        localImmediateTransforms ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext)>(2);
                        localImmediateTransforms.Add((owner, card, ab, CloneBoundCtx()));
                    }
                    else
                    {
                        if (!ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, baseCtx))
                            return;
                        if (!TryReserveAbilityLimit(card, ab))
                            return;
                        var abCtx = CloneBoundCtx();
                        // 先序 Immediate 状态修改（如 Grabinator 0/1/6）立即执行，供后续联动能力（2）实时读取最新 Custom_*
                        FlushDirtyAurasIfNeeded();
                        var prevAb = activeExec.AbilityId;
                        var prevAbObj = activeExec.Ability;
                        var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                        activeExec.AbilityId = ab.Id;
                        activeExec.Ability = ab;
                        activeExec.TriggerSourceCardInstanceId = (sourceCard ?? targetCard)?.InstanceId;
                        try
                        {
                            AbilityExecutor.ExecuteAction(ab.Action, card, abCtx);
                        }
                        finally
                        {
                            activeExec.AbilityId = prevAb;
                            activeExec.Ability = prevAbObj;
                            activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                        }
                        SyncEnragedState(p1);
                        SyncEnragedState(p2);
                        if (isSubjectSide && savingCard == null && subjectPlayer!.IsAlive)
                            savingCard = card;
                        localImmediate ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext)>(4);
                        localImmediate.Add((owner, card, ab, abCtx));
                    }
                    return;
                }

                bool isSelfCardFired = eventType == "TTriggerOnCardFired" && sourceCard == card;
                var counterKind = isSelfCardFired
                    ? SelfCounterAbilityKind.None
                    : SelfCounterAbilityClassifier.Classify(card, ab, eventType, isCombat: true);

                if (counterKind == SelfCounterAbilityKind.ConditionalPostReset)
                {
                    if (eventType == "TTriggerOnCardAttributeChanged"
                        && IsSelfArmedHasteLatchReaction(card, ab)
                        && sourceCard != null
                        && !ReferenceEquals(sourceCard, card))
                        return;

                    if (!AbilityExecutor.MatchesTrigger(ab.Trigger, eventType, card, owner, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", baseCtx))
                        return;

                    // 条件触发后的计数重置（如 28 个战斗技能 Ab[2] Counter Reset）：
                    // 延迟至同轮末尾并实时重估 Prerequisites，确保先序 ThresholdIncrement 已完成递增且主效果 Ab[0] 已消费阈值。
                    localDeferredCounters ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext, bool)>(2);
                    localDeferredCounters.Add((owner, card, ab, CloneBoundCtx(), true));
                    return;
                }

                if (!ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, baseCtx))
                    return;

                if (eventType == "TTriggerOnCardAttributeChanged"
                    && IsSelfArmedHasteLatchReaction(card, ab)
                    && sourceCard != null
                    && !ReferenceEquals(sourceCard, card))
                    return;

                if (!AbilityExecutor.MatchesTrigger(ab.Trigger, eventType, card, owner, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", baseCtx))
                    return;

                if (isSelfCardFired)
                {
                    if (!TryReserveAbilityLimit(card, ab))
                        return;
                    localImmediate ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext)>(4);
                    localImmediate.Add((owner, card, ab, CloneBoundCtx()));
                }
                else if (counterKind == SelfCounterAbilityKind.ThresholdIncrement)
                {
                    var abCtx = CloneBoundCtx();
                    // 阈值触发型自增计数（如 Shield Bash / Flurry of Blows / Alacrity 等 28 个战斗技能 Ab[1]）：
                    // 在同轮匹配循环内就地立即递增，确保紧随其后的主效果 Ab[0] 在第 N 次事件当刻立即满足阈值（消除每 N 次退化为 N+1 次缺陷）。
                    FlushDirtyAurasIfNeeded();
                    var prevAb = activeExec.AbilityId;
                    var prevAbObj = activeExec.Ability;
                    var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                    activeExec.AbilityId = ab.Id;
                    activeExec.Ability = ab;
                    activeExec.TriggerSourceCardInstanceId = (sourceCard ?? targetCard)?.InstanceId;
                    try
                    {
                        AbilityExecutor.ExecuteAction(ab.Action, card, abCtx);
                    }
                    finally
                    {
                        activeExec.AbilityId = prevAb;
                        activeExec.Ability = prevAbObj;
                        activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                    }
                    ranInPlaceCounterMutation = true;
                }
                else if (counterKind == SelfCounterAbilityKind.LimiterIncrement)
                {
                    // 限次型自增计数（Equal 0 / LessThan 上界保护，如 Hard Shell / Rigged / Healthy Jolt / Jack of All Trades）：
                    // 在同轮匹配完成后即时更新，确保首次/前 N 次主效果顺利通过门控，且不占用 250ms ICD 槽位。
                    localDeferredCounters ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext, bool)>(2);
                    localDeferredCounters.Add((owner, card, ab, CloneBoundCtx(), false));
                }
                else if (isSyncRootEvent
                    || string.Equals(card.Template.Type, "PlayerEffect", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(ab.Priority, "Immediate", StringComparison.OrdinalIgnoreCase) && tickImmediateExecs < MaxTickImmediateExecs))
                {
                    if (!TryReserveAbilityLimit(card, ab))
                        return;
                    // 同帧同步与免 250ms ICD 仅授予：Immediate 优先级（带单帧熔断上限）、系统级 PlayerEffect、以及首层开战/沙暴启动事件
                    if (!isSyncRootEvent
                        && string.Equals(ab.Priority, "Immediate", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(card.Template.Type, "PlayerEffect", StringComparison.OrdinalIgnoreCase))
                    {
                        tickImmediateExecs++;
                    }
                    localImmediate ??= new List<(PlayerState, CardInstance, AbilityDefinition, RuleExecutionContext)>(4);
                    localImmediate.Add((owner, card, ab, CloneBoundCtx()));
                }
                else
                {
                    // 非 Immediate 被动统一入次帧队列（EligibleTimeMs = timeMs + TickMs）：
                    // 其中纯数值成长类（IsPureStatGainAbility，排除 Custom_*）按方案 2-B 标记 BypassIcd=true（次帧按优先级出队且免 250ms ICD）
                    var key = new TriggerQueueKey(owner.PlayerId, card.InstanceId, ab.Id ?? string.Empty, card.GetEnchantmentOwner(ab) ?? (card.IsEnchantmentAbility(ab) ? "__ench__" : string.Empty));
                    if (!triggerQueues.TryGetValue(key, out var q))
                    {
                        q = new Queue<QueuedTrigger>();
                        triggerQueues[key] = q;
                    }
                    bool bypassIcd = IsPureStatGainAbility(ab);
                    int maxQueueCap = bypassIcd ? MaxTickStatGainExecs : 32;
                    if (q.Count < maxQueueCap)
                    {
                        if (!TryReserveAbilityLimit(card, ab))
                            return;
                        var queuedSource = eventType == "TTriggerOnCardAttributeChanged"
                            ? (targetCard ?? sourceCard)
                            : sourceCard;
                        var queuedTarget = eventType == "TTriggerOnCardAttributeChanged"
                            ? (targetCard ?? sourceCard)
                            : targetCard;
                        q.Enqueue(new QueuedTrigger
                        {
                            Owner = owner,
                            Opponent = opp,
                            OwnerCard = card,
                            Ability = ab,
                            SourceCard = queuedSource,
                            TargetCard = queuedTarget,
                            AttributeDelta = attrDelta,
                            AllowWhenDestroyed = eventType == "TTriggerOnBeforeCardDestroyed",
                            EligibleTimeMs = timeMs + TickMs,
                            BypassIcd = bypassIcd,
                            ZoneRank = entry.ZoneRank,
                            ZoneOrder = entry.ZoneOrder,
                            ActiveOrder = entry.ActiveOrder,
                            EnqueueSeq = ++triggerEnqueueSeq
                        });
                        queuedTriggerTotal++;
                    }
                }
                }
                finally
                {
                    baseCtx.SelfCard = prevSelfCard;
                    baseCtx.TriggerSourceCard = prevTrigSrcCard;
                    baseCtx.TriggerTargetCard = prevTrigTgtCard;
                }
            }

            // 零分配双指针按全局 PriorityRank 桶跨阵营归并；单侧为空或 TTriggerOnCardFired 自动走单侧零开销快路径
            if (!hasP2)
            {
                for (int i = 0; i < p1List!.Count; i++)
                    ProcessEntry(p1List[i], p1, p2, p1BaseCtx);
            }
            else if (!hasP1)
            {
                for (int i = 0; i < p2List!.Count; i++)
                    ProcessEntry(p2List[i], p2, p1, p2BaseCtx);
            }
            else
            {
                bool p1FirstThisTick = IsP1FirstForTick(seed, timeMs);
                int i1 = 0, n1 = p1List!.Count;
                int i2 = 0, n2 = p2List!.Count;
                while (i1 < n1 || i2 < n2)
                {
                    int r1 = i1 < n1 ? GetAbilityPriorityRank(p1List[i1].Ability.Priority) : int.MaxValue;
                    int r2 = i2 < n2 ? GetAbilityPriorityRank(p2List[i2].Ability.Priority) : int.MaxValue;
                    int curRank = r1 < r2 ? r1 : r2;
                    if (p1FirstThisTick)
                    {
                        while (i1 < n1 && GetAbilityPriorityRank(p1List[i1].Ability.Priority) == curRank)
                            ProcessEntry(p1List[i1++], p1, p2, p1BaseCtx);
                        while (i2 < n2 && GetAbilityPriorityRank(p2List[i2].Ability.Priority) == curRank)
                            ProcessEntry(p2List[i2++], p2, p1, p2BaseCtx);
                    }
                    else
                    {
                        while (i2 < n2 && GetAbilityPriorityRank(p2List[i2].Ability.Priority) == curRank)
                            ProcessEntry(p2List[i2++], p2, p1, p2BaseCtx);
                        while (i1 < n1 && GetAbilityPriorityRank(p1List[i1].Ability.Priority) == curRank)
                            ProcessEntry(p1List[i1++], p1, p2, p1BaseCtx);
                    }
                }
            }

            if (!executeAllImmediate && localImmediate != null)
            {
                bool ranNonCardFiredImmediate = false;
                for (int i = 0; i < localImmediate.Count; i++)
                {
                    FlushDirtyAurasIfNeeded();
                    var (_, card, ab, abCtx) = localImmediate[i];
                    if (card.IsDestroyed || card.IsDisabled)
                    {
                        ReleaseAbilityLimit(card, ab);
                        continue;
                    }
                    if (i > 0 && eventType != "TTriggerOnCardFired"
                        && !ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, abCtx))
                    {
                        ReleaseAbilityLimit(card, ab);
                        continue;
                    }
                    var prevAb = activeExec.AbilityId;
                    var prevAbObj = activeExec.Ability;
                    var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                    bool prevInCardFired = activeExec.InCardFiredExecution;
                    activeExec.AbilityId = ab.Id;
                    activeExec.Ability = ab;
                    activeExec.TriggerSourceCardInstanceId = eventType == "TTriggerOnCardFired"
                        ? card.InstanceId
                        : (sourceCard ?? targetCard)?.InstanceId;
                    activeExec.InCardFiredExecution = eventType == "TTriggerOnCardFired"
                        && ReferenceEquals(card, activeExec.CurrentCastCard);
                    try
                    {
                        AbilityExecutor.ExecuteAction(ab.Action, card, abCtx);
                        if (eventType != "TTriggerOnCardFired"
                            && (isSyncRootEvent
                                || string.Equals(ab.Priority, "Immediate", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(card.Template.Type, "PlayerEffect", StringComparison.OrdinalIgnoreCase)))
                        {
                            ranNonCardFiredImmediate = true;
                        }
                    }
                    finally
                    {
                        activeExec.AbilityId = prevAb;
                        activeExec.Ability = prevAbObj;
                        activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                        activeExec.InCardFiredExecution = prevInCardFired;
                    }
                    SyncEnragedState(p1);
                    SyncEnragedState(p2);
                    // 修复 P0-07：同卡多条 TTriggerOnCardFired 兄弟能力之间若产生状态/属性变动，在下一条能力前即时重算动态光环
                    if (eventType == "TTriggerOnCardFired" && i + 1 < localImmediate.Count)
                        FlushDirtyAurasIfNeeded();
                }
                if (ranNonCardFiredImmediate)
                {
                    RecalculateCombatAurasIfDynamic();
                    ClampSideAmmo(p1);
                    ClampSideAmmo(p2);
                }
            }
            else if (!executeAllImmediate && ranInPlaceCounterMutation)
            {
                RecalculateCombatAurasIfDynamic();
                ClampSideAmmo(p1);
                ClampSideAmmo(p2);
            }

            if (localImmediateTransforms != null)
            {
                for (int i = 0; i < localImmediateTransforms.Count; i++)
                {
                    var (owner, card, ab, abCtx) = localImmediateTransforms[i];
                    bool isSubjectSide = enforceSingleSaveStop && ReferenceEquals(owner, subjectPlayer);
                    if (isSubjectSide && savingCard != null && !ReferenceEquals(card, savingCard))
                    {
                        ReleaseAbilityLimit(card, ab);
                        continue;
                    }
                    if (card.IsDestroyed || card.IsDisabled)
                    {
                        ReleaseAbilityLimit(card, ab);
                        continue;
                    }
                    if (!ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, abCtx))
                    {
                        ReleaseAbilityLimit(card, ab);
                        continue;
                    }
                    var prevAb = activeExec.AbilityId;
                    var prevAbObj = activeExec.Ability;
                    var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                    activeExec.AbilityId = ab.Id;
                    activeExec.Ability = ab;
                    activeExec.TriggerSourceCardInstanceId = (sourceCard ?? targetCard)?.InstanceId;
                    try
                    {
                        AbilityExecutor.ExecuteAction(ab.Action, card, abCtx);
                    }
                    finally
                    {
                        activeExec.AbilityId = prevAb;
                        activeExec.Ability = prevAbObj;
                        activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                    }
                    SyncEnragedState(p1);
                    SyncEnragedState(p2);
                    if (isSubjectSide && savingCard == null && subjectPlayer!.IsAlive)
                        savingCard = card;
                }
            }

            if (executeAllImmediate && (localImmediate != null || localImmediateTransforms != null))
            {
                RecalculateCombatAuras();
                ClampSideAmmo(p1);
                ClampSideAmmo(p2);
            }

            if (localDeferredCounters != null)
            {
                for (int i = 0; i < localDeferredCounters.Count; i++)
                {
                    var (owner, card, ab, abCtx, reevaluatePrereqs) = localDeferredCounters[i];
                    bool isSubjectSide = enforceSingleSaveStop && ReferenceEquals(owner, subjectPlayer);
                    if (isSubjectSide && savingCard != null && !ReferenceEquals(card, savingCard)) continue;
                    if (!executeAllImmediate && (card.IsDestroyed || card.IsDisabled)) continue;
                    if (reevaluatePrereqs && !ValueAndConditionEvaluator.EvaluatePrerequisites(ab.Prerequisites, abCtx))
                        continue;
                    var prevAb = activeExec.AbilityId;
                    var prevAbObj = activeExec.Ability;
                    var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                    activeExec.AbilityId = ab.Id;
                    activeExec.Ability = ab;
                    activeExec.TriggerSourceCardInstanceId = (sourceCard ?? targetCard)?.InstanceId;
                    try
                    {
                        AbilityExecutor.ExecuteAction(ab.Action, card, abCtx);
                    }
                    finally
                    {
                        activeExec.AbilityId = prevAb;
                        activeExec.Ability = prevAbObj;
                        activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                    }
                }
            }
        }

        void DispatchEvent(string eventType, PlayerState actorPlayer, CardInstance? sourceCard, CardInstance? targetCard, PlayerState? subjectPlayer, string? attrChanged = null, double prev = 0, double cur = 0)
        {
            if (dispatchDepth >= MaxDispatchDepth)
            {
                anomalies.DispatchDepthHits++;
                if (anomalies.DispatchDepthHits == 1) CoreAnomalyCounters.RecordCombatBudgetHit();
                forensicSink?.Record(new ForensicTraceEntry(timeMs, ReferenceEquals(actorPlayer, p1) ? "P1" : "P2", sourceCard?.InstanceId ?? "", sourceCard?.Template?.Id ?? "", "", eventType, "SKIPPED", "DISPATCH_DEPTH_CAP"));
                return;
            }
            if (tickTotalActions >= MaxTickTotalActions || combatTotalActions >= MaxCombatTotalActions)
            {
                anomalies.TickActionBudgetHits++;
                if (anomalies.TickActionBudgetHits == 1) CoreAnomalyCounters.RecordCombatBudgetHit();
                forensicSink?.Record(new ForensicTraceEntry(timeMs, ReferenceEquals(actorPlayer, p1) ? "P1" : "P2", sourceCard?.InstanceId ?? "", sourceCard?.Template?.Id ?? "", "", eventType, "SKIPPED", combatTotalActions >= MaxCombatTotalActions ? "COMBAT_ACTION_CIRCUIT_BREAKER" : "TICK_ACTION_BUDGET"));
                return;
            }
            bool startedChain = dispatchDepth == 0 && string.IsNullOrEmpty(activeExec.ExecutionContextId);
            string? prevChainId = activeExec.ExecutionContextId;
            if (startedChain)
                activeExec.ExecutionContextId = $"chain_{timeMs}_{++execChainSeq}";
            dispatchDepth++;
            try
            {
            EnsureTriggerIndex();
            List<IndexedAbility>? p1List;
            List<IndexedAbility>? p2List;
            if (eventType == "TTriggerOnCardAttributeChanged" && !string.IsNullOrEmpty(attrChanged))
            {
                p1List = LookupAttrSubIndex(p1CardAttrIndex, attrChanged);
                p2List = LookupAttrSubIndex(p2CardAttrIndex, attrChanged);
            }
            else if (eventType == "TTriggerOnPlayerAttributeChanged" && !string.IsNullOrEmpty(attrChanged))
            {
                p1List = LookupAttrSubIndex(p1PlayerAttrIndex, attrChanged);
                p2List = LookupAttrSubIndex(p2PlayerAttrIndex, attrChanged);
            }
            else
            {
                p1TriggerIndex.TryGetValue(eventType, out p1List);
                p2TriggerIndex.TryGetValue(eventType, out p2List);
            }
            if ((p1List != null && p1List.Count > 0) || (p2List != null && p2List.Count > 0) || p1HasQuests || p2HasQuests)
            {
                if (eventType == "TTriggerOnCardFired")
                {
                    // 单卡主动开火严格仅匹配 actorPlayer 侧自身，走零归并开销单侧快路径
                    if (ReferenceEquals(actorPlayer, p1))
                        DispatchMerged(p1List, null, eventType, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur);
                    else
                        DispatchMerged(null, p2List, eventType, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur);
                }
                else
                {
                    DispatchMerged(p1List, p2List, eventType, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur);
                }
            }

            if (mechanicRuntime != null && mechanicRuntime.HasSubscribersForHook("OnTriggerEvent"))
            {
                mechanicRuntime.DispatchPipeline(new CombatPipelineEvent
                {
                    HookName = "OnTriggerEvent",
                    TimeMs = timeMs,
                    SourcePlayer = actorPlayer,
                    TargetPlayer = subjectPlayer,
                    SourceCard = sourceCard,
                    TargetCard = targetCard,
                    TriggerEventType = eventType,
                    Amount = Math.Abs(cur - prev),
                    PayloadValue = cur
                });
            }

            if (!p1HasQuests && !p2HasQuests)
                return;

            if ((p1HasQuests || p2HasQuests) && questDispatchDepth < 4)
            {
                double attrDelta = Math.Abs(cur - prev);
                if (p1HasQuests)
                {
                    questDispatchDepth++;
                    try
                    {
                        p1BaseCtx.TimeMs = timeMs;
                        p1BaseCtx.LastAttributeChangeDelta = attrDelta;
                        AbilityExecutor.TryAdvanceQuests(eventType, p1, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", p1BaseCtx);
                    }
                    finally
                    {
                        questDispatchDepth--;
                    }
                }
                if (p2HasQuests)
                {
                    questDispatchDepth++;
                    try
                    {
                        p2BaseCtx.TimeMs = timeMs;
                        p2BaseCtx.LastAttributeChangeDelta = attrDelta;
                        AbilityExecutor.TryAdvanceQuests(eventType, p2, sourceCard, targetCard, subjectPlayer, attrChanged, prev, cur, combatType, "", p2BaseCtx);
                    }
                    finally
                    {
                        questDispatchDepth--;
                    }
                }
            }
            }
            finally
            {
                dispatchDepth--;
                if (startedChain)
                    activeExec.ExecutionContextId = prevChainId;
            }
        }

        // BUG-4WL6（天穹锻炉）& B294（海克斯精准脏追踪）：
        // 1) 战中海克斯改写卡牌属性/状态通过回调精准标脏，彻底消除 HasExternalCardWriters=true 导致的 290+ 技能光环全量缓存击穿；
        // 2) 天穹锻炉临时升阶回调接通至 CombatEventType.CardUpgraded + 拓扑/光环重算 + TTriggerOnCardUpgraded。
        if (hexRuntime != null)
        {
            hexRuntime.OnCardAttributeModified = (mutCard, mutAttr) =>
            {
                MarkCardAttrDirty(mutCard, mutAttr);
                if (mutAttr.Equals("Ammo", StringComparison.OrdinalIgnoreCase)
                    || mutAttr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase))
                {
                    MarkCardAmmoDirty();
                }
            };
            hexRuntime.OnCardStatusModified = () => MarkCardStatusDirty();
            hexRuntime.OnCardTemporarilyUpgraded = (upgOwner, upgCard, newTier, upgTimeMs) =>
            {
                CardInstance? hexSkillCard = null;
                for (int si = 0; si < upgOwner.Skills.Count; si++)
                {
                    var sk = upgOwner.Skills[si];
                    if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(sk.Template.Id, out var hid)
                        && string.Equals(hid, "hex_p_sky_forge", StringComparison.OrdinalIgnoreCase))
                    {
                        hexSkillCard = sk;
                        break;
                    }
                }

                if (recordEvents)
                {
                    Emit(new CombatEvent
                    {
                        TimeMs = upgTimeMs,
                        Type = CombatEventType.CardUpgraded,
                        SourcePlayerId = upgOwner.PlayerId,
                        TargetPlayerId = upgOwner.PlayerId,
                        SourceCardInstanceId = hexSkillCard?.InstanceId,
                        TriggerSourceCardInstanceId = hexSkillCard?.InstanceId ?? upgCard.InstanceId,
                        TargetCardInstanceId = upgCard.InstanceId,
                        Value = (int)newTier,
                        Detail = newTier.ToString(),
                        ActionType = "TActionCardUpgrade",
                        IsSkillSource = hexSkillCard != null
                    });
                }

                InvalidateCardOwnerMap();
                triggerIndexDirty = true;
                tempoIntervalDirty = true;
                RefreshCombatAuraDependencyMask();
                auraDirty = true;
                FlushDirtyAurasIfNeeded();

                DispatchEvent("TTriggerOnCardUpgraded", upgOwner, upgCard, upgCard, upgOwner);
            };
        }

        void ProcessIcdQueues()
        {
            if (queuedTriggerTotal <= 0) return;

            // 单帧仅执行 1 次快照出队（对齐官方 EffectsAndActionsToAddNextFrame 次帧模型，严禁同帧 pass 循环造成人造立即优先级）：
            // 本轮执行期间产生的新非 Immediate 被动写入 EligibleTimeMs = timeMs + TickMs，严格留待下一帧出队；
            // 本轮执行期间产生的 Immediate 被动则在 DispatchMerged 内当帧同步执行并无视 250ms ICD。
            readyBatch.Clear();
            foreach (var (key, q) in triggerQueues)
            {
                while (q.Count > 0 && ((q.Peek().OwnerCard.IsDestroyed || q.Peek().OwnerCard.IsDisabled) && !q.Peek().AllowWhenDestroyed))
                {
                    var dropped = q.Dequeue();
                    ReleaseAbilityLimit(dropped.OwnerCard, dropped.Ability);
                    queuedTriggerTotal--;
                }
                if (q.Count == 0) continue;

                var head = q.Peek();
                if (head.BypassIcd)
                {
                    // 方案 2-B：非 Immediate 纯数值成长被动次帧出队且免 250ms ICD，一次出队该槽内所有已到 EligibleTimeMs 的积压项（受单帧预算保护）
                    while (q.Count > 0)
                    {
                        var peek = q.Peek();
                        if ((peek.OwnerCard.IsDestroyed || peek.OwnerCard.IsDisabled) && !peek.AllowWhenDestroyed)
                        {
                            var dropped = q.Dequeue();
                            ReleaseAbilityLimit(dropped.OwnerCard, dropped.Ability);
                            queuedTriggerTotal--;
                            continue;
                        }
                        if (timeMs < peek.EligibleTimeMs) break;
                        if (tickStatGainExecs >= MaxTickStatGainExecs)
                        {
                            anomalies.StatGainBudgetHits++;
                            if (anomalies.StatGainBudgetHits == 1) CoreAnomalyCounters.RecordCombatBudgetHit();
                            forensicSink?.Record(new ForensicTraceEntry(timeMs, ReferenceEquals(peek.Owner, p1) ? "P1" : "P2", peek.OwnerCard.InstanceId, peek.OwnerCard.Template?.Id ?? "", peek.Ability.Id ?? "", "ProcessIcdQueues", "SKIPPED", "STAT_GAIN_BUDGET"));
                            break;
                        }
                        readyBatch.Add((key, q.Dequeue(), 0));
                        queuedTriggerTotal--;
                        tickStatGainExecs++;
                    }
                    continue;
                }

                if (timeMs < head.EligibleTimeMs) continue;
                int readyAt = icdReadyTime.GetValueOrDefault(key, 0);
                if (timeMs < readyAt) continue;

                readyBatch.Add((key, q.Dequeue(), readyAt));
                queuedTriggerTotal--;
                icdReadyTime[key] = timeMs + icdMs;
            }

            if (readyBatch.Count == 0) return;

            if (readyBatch.Count > 1)
            {
                readyBatchP1First = IsP1FirstForTick(seed, timeMs);
                readyBatch.Sort(readyBatchComparison);
            }

            static bool IsTrivialDeferredStatGainItem(QueuedTrigger qItem)
            {
                if (!qItem.BypassIcd) return false;
                var ab = qItem.Ability;
                if (ab.Prerequisites is { Count: > 0 }) return false;
                var act = ab.Action;
                if (act == null || !string.Equals(act.Type, "TActionCardModifyAttribute", StringComparison.Ordinal)) return false;
                var valNode = act.GetValueNode(GameDatabaseLoader.JsonOptions);
                return valNode != null && string.Equals(valNode.Type, "TFixedValue", StringComparison.Ordinal);
            }

            for (int i = 0; i < readyBatch.Count; i++)
            {
                var batchEntry = readyBatch[i];
                var item = batchEntry.Item;
                if ((item.OwnerCard.IsDestroyed || item.OwnerCard.IsDisabled) && !item.AllowWhenDestroyed)
                {
                    ReleaseAbilityLimit(item.OwnerCard, item.Ability);
                    if (!item.BypassIcd)
                        icdReadyTime[batchEntry.Key] = batchEntry.PrevReadyAt;
                    continue;
                }

                bool isTrivialStatGain = IsTrivialDeferredStatGainItem(item);
                bool nextIsTrivialStatGain = isTrivialStatGain
                    && (i + 1 < readyBatch.Count)
                    && IsTrivialDeferredStatGainItem(readyBatch[i + 1].Item);

                var baseCtx = ReferenceEquals(item.Owner, p1) ? p1BaseCtx : p2BaseCtx;
                baseCtx.TimeMs = timeMs;
                baseCtx.LastAttributeChangeDelta = item.AttributeDelta;
                if (tickTotalActions >= MaxTickTotalActions || combatTotalActions >= MaxCombatTotalActions)
                {
                    anomalies.TickActionBudgetHits++;
                    if (anomalies.TickActionBudgetHits == 1) CoreAnomalyCounters.RecordCombatBudgetHit();
                    forensicSink?.Record(new ForensicTraceEntry(timeMs, ReferenceEquals(item.Owner, p1) ? "P1" : "P2", item.OwnerCard.InstanceId, item.OwnerCard.Template?.Id ?? "", item.Ability.Id ?? "", "ProcessIcdQueues", "SKIPPED", "TICK_ACTION_BUDGET"));
                    break;
                }
                tickTotalActions++;
                combatTotalActions++;
                anomalies.TotalActionsExecuted = combatTotalActions;
                forensicSink?.Record(new ForensicTraceEntry(timeMs, ReferenceEquals(item.Owner, p1) ? "P1" : "P2", item.OwnerCard.InstanceId, item.OwnerCard.Template?.Id ?? "", item.Ability.Id ?? "", "ProcessIcdQueues", "EXECUTED", item.BypassIcd ? "BYPASS_ICD_STAT_GAIN" : "ICD_READY"));
                var abCtx = baseCtx.WithCards(item.OwnerCard, item.SourceCard, item.TargetCard);
                ValueAndConditionEvaluator.SetSandstormActive(abCtx, sandstormActive);
                if (!isTrivialStatGain)
                    FlushDirtyAurasIfNeeded();
                // 修复 P1-21：出队执行前实时重检 Prerequisites，过滤等待期内已失效的触发项并退还 ICD
                // （同时放行已在入队门控消费并被同卡 Immediate 兄弟能力推进/清零的自控 Self.Custom_* 限次计数器与 Haste 锁存条件）
                if (!EvaluateQueuedPrerequisites(item.OwnerCard, item.Ability.Prerequisites, abCtx))
                {
                    ReleaseAbilityLimit(item.OwnerCard, item.Ability);
                    if (!item.BypassIcd)
                        icdReadyTime[batchEntry.Key] = batchEntry.PrevReadyAt;
                    continue;
                }
                var prevAb = activeExec.AbilityId;
                var prevAbObj = activeExec.Ability;
                var prevTrigSrc = activeExec.TriggerSourceCardInstanceId;
                var prevExecCtxId = activeExec.ExecutionContextId;
                bool prevDeferAura = deferAuraFlushDuringStatGainBatch;
                activeExec.AbilityId = item.Ability.Id;
                activeExec.Ability = item.Ability;
                activeExec.TriggerSourceCardInstanceId = (item.SourceCard ?? item.TargetCard)?.InstanceId;
                if (string.IsNullOrEmpty(activeExec.ExecutionContextId))
                    activeExec.ExecutionContextId = $"chain_{timeMs}_{++execChainSeq}";
                // BUG-VYWC/RTGB：连续纯固定值成长技能批量执行期间延迟合并光环重算，杜绝 200+ 技能局单帧 128 次全盘光环重算导致的分钟级卡死
                if (isTrivialStatGain && nextIsTrivialStatGain)
                    deferAuraFlushDuringStatGainBatch = true;
                try
                {
                    AbilityExecutor.ExecuteAction(item.Ability.Action, item.OwnerCard, abCtx);
                }
                finally
                {
                    deferAuraFlushDuringStatGainBatch = prevDeferAura;
                    activeExec.AbilityId = prevAb;
                    activeExec.Ability = prevAbObj;
                    activeExec.TriggerSourceCardInstanceId = prevTrigSrc;
                    activeExec.ExecutionContextId = prevExecCtxId;
                }
                SyncEnragedState(p1);
                SyncEnragedState(p2);
                if (!nextIsTrivialStatGain)
                {
                    RecalculateCombatAurasIfDynamic();
                    ClampSideAmmo(p1);
                    ClampSideAmmo(p2);
                }
            }
            if (auraDirty)
            {
                FlushDirtyAurasIfNeeded();
                ClampSideAmmo(p1);
                ClampSideAmmo(p2);
            }
        }

        void ProcessTimedExpiries()
        {
            if (timedExpiries.Count == 0 && timedTransformExpiries.Count == 0) return;
            bool anyExpired = false;
            for (int i = timedExpiries.Count - 1; i >= 0; i--)
            {
                var exp = timedExpiries[i];
                if (timeMs < exp.ExpireTimeMs) continue;
                timedExpiries.RemoveAt(i);
                anyExpired = true;

                if (exp.Card != null)
                {
                    bool hadKeyBefore = exp.Card.HasAnyAttributeKey(exp.Attribute);
                    bool trackDerivedCooldownMax = AbilityExecutor.IsDerivedCooldownMaxAttribute(exp.Attribute);
                    double prev = exp.Card.GetAttribute(exp.Attribute);
                    double prevEffectiveCd = trackDerivedCooldownMax ? exp.Card.GetAttribute("CooldownMax") : 0.0;
                    if (exp.TokenId > 0)
                        exp.Card.RevertTimedCombatModifier(exp.TokenId);
                    else
                        exp.Card.RevertCombatAttributeModifier(exp.Attribute, exp.Operation, exp.Value);
                    double cur = exp.Card.GetAttribute(exp.Attribute);
                    double curEffectiveCd = trackDerivedCooldownMax ? exp.Card.GetAttribute("CooldownMax") : 0.0;
                    bool derivedCdChanged = trackDerivedCooldownMax
                        && !exp.Card.IsDestroyed
                        && !exp.Card.IsDisabled
                        && Math.Abs(curEffectiveCd - prevEffectiveCd) > 1e-6;
                    bool keyDeleted = hadKeyBefore && !exp.Card.HasAnyAttributeKey(exp.Attribute);
                    if (Math.Abs(cur - prev) > 1e-6 || keyDeleted || derivedCdChanged)
                    {
                        combatAuraInputVersions.BumpCardAttr(exp.Attribute);
                        if (derivedCdChanged)
                            combatAuraInputVersions.BumpCardAttr("CooldownMax");
                        if (exp.Attribute.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
                        {
                            combatAuraInputVersions.BumpTiny();
                            combatAuraPlanCache.InvalidateStaticStaging();
                        }
                        if (keyDeleted)
                        {
                            knownNonNativeOutputAttrKeys.Remove((exp.Card, exp.Attribute));
                            combatAuraInputVersions.BumpOutputAttrSchema();
                            combatAuraPlanCache.InvalidateStaticStaging();
                        }
                        var owner = FindCardOwnerFast(exp.Card) ?? p2;
                        if (exp.Attribute.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
                        {
                            // D1-P1-13：战中限时 Tiny 到期恢复宽度，原地重排协调不越界重叠
                            if (owner.Hand.Cards.Contains(exp.Card))
                                owner.Hand.ReconcileWidthChange(exp.Card, overflowGrid: null);
                            else if (owner.Stash.Cards.Contains(exp.Card))
                                owner.Stash.ReconcileWidthChange(exp.Card, overflowGrid: null);
                        }
                        if (recordEvents && Math.Abs(cur - prev) > 1e-6)
                        {
                            Emit(new CombatEvent
                            {
                                TimeMs = timeMs,
                                Type = CombatEventType.CardAttributeModified,
                                SourcePlayerId = owner.PlayerId,
                                TargetPlayerId = owner.PlayerId,
                                TargetCardInstanceId = exp.Card.InstanceId,
                                Value = cur - prev,
                                Detail = exp.Attribute,
                                ActionType = "TCombatDurationExpired"
                            });
                        }
                        if (recordEvents && keyDeleted)
                        {
                            Emit(new CombatEvent
                            {
                                TimeMs = timeMs,
                                Type = CombatEventType.CardAttributeDeleted,
                                SourcePlayerId = owner.PlayerId,
                                TargetPlayerId = owner.PlayerId,
                                TargetCardInstanceId = exp.Card.InstanceId,
                                Detail = exp.Attribute,
                                ActionType = "TCombatDurationExpired"
                            });
                        }
                        if (Math.Abs(cur - prev) > 1e-6)
                            DispatchEvent("TTriggerOnCardAttributeChanged", owner, exp.Card, exp.Card, owner, exp.Attribute, prev, cur);
                        if (derivedCdChanged)
                            DispatchEvent("TTriggerOnCardAttributeChanged", owner, exp.Card, exp.Card, owner, "CooldownMax", prevEffectiveCd, curEffectiveCd);
                    }
                }
                else if (exp.Player != null)
                {
                    tempoIntervalDirty = true;
                    double prev = exp.Player.GetAttribute(exp.Attribute);
                    if (exp.TokenId > 0)
                        exp.Player.RevertTimedCombatModifier(exp.TokenId);
                    else
                        exp.Player.RevertCombatAttributeModifier(exp.Attribute, exp.Operation, exp.Value);
                    if (exp.Attribute.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
                        exp.Player.CurrentHealth = Math.Min(exp.Player.CurrentHealth, exp.Player.HealthMax);
                    double cur = exp.Player.GetAttribute(exp.Attribute);
                    if (recordEvents && Math.Abs(cur - prev) > 1e-6)
                    {
                        // 补发玩家限时修饰到期回落事件（如无敌药水 PercentDamageReduction 100 -> 0），
                        // 确保客户端 StatusEffectManager 在精确到期毫秒关闭无敌特效与状态，绝不永久残留。
                        Emit(new CombatEvent
                        {
                            TimeMs = timeMs,
                            Type = CombatEventType.PlayerAttributeModified,
                            SourcePlayerId = exp.Player.PlayerId,
                            TargetPlayerId = exp.Player.PlayerId,
                            Value = cur - prev,
                            Detail = CombatEvent.FormatPlayerAttributeModifiedDetail(exp.Attribute, prev, cur),
                            ActionType = "TCombatDurationExpired"
                        });
                    }
                    if (Math.Abs(cur - prev) > 1e-6)
                        DispatchEvent("TTriggerOnPlayerAttributeChanged", exp.Player, null, null, exp.Player, exp.Attribute, prev, cur);
                }
            }

            // P1-10 / P0-05 / P0-06：战内限时变形到期还原（移除临时产物及派生临时卡、恢复原卡快照态并播报 CardTransformReverted）
            bool anyTransformReverted = false;
            for (int i = timedTransformExpiries.Count - 1; i >= 0; i--)
            {
                var texp = timedTransformExpiries[i];
                if (timeMs < texp.ExpireTimeMs) continue;
                timedTransformExpiries.RemoveAt(i);
                if (texp.StackFrame is { Reverted: true }) continue;
                anyExpired = true;
                anyTransformReverted = true;
                triggerIndexDirty = true;

                if (texp.StackFrame != null)
                    texp.StackFrame.Reverted = true;

                var owner = texp.Owner;
                var orig = texp.OriginalCard;
                var toRemove = new List<CardInstance>(texp.Replacements);
                // 若临时产物中途被二次临时变形，顺链一并移除派生临时卡并标记对应栈帧已还原
                for (int si = 0; si < temporaryTransformStack.Count; si++)
                {
                    var sf = temporaryTransformStack[si];
                    if (sf.Reverted || !ReferenceEquals(sf.Owner, owner)) continue;
                    if (toRemove.Contains(sf.OriginalCard))
                    {
                        sf.Reverted = true;
                        for (int dr = 0; dr < sf.Replacements.Count; dr++)
                        {
                            if (!toRemove.Contains(sf.Replacements[dr]))
                                toRemove.Add(sf.Replacements[dr]);
                        }
                    }
                }

                var revertedIds = new List<string>(toRemove.Count);
                for (int r = 0; r < toRemove.Count; r++)
                {
                    var rep = toRemove[r];
                    revertedIds.Add(rep.InstanceId);
                    // 临时变形产物到期被还原离场：标记 IsTransformed 以与真实摧毁/禁用区分
                    rep.IsTransformed = true;
                    rep.IsDestroyed = true;
                    CancelPendingMulticasts(rep);
                    owner.Hand.Remove(rep);
                    owner.Stash.Remove(rep);
                    owner.Skills.Remove(rep);
                    owner.SocketEffects.Remove(rep);
                    // P0-33（#89-6）：战中定时变形到期移除临时产物时注销其自定义机制绑定，杜绝僵尸监听
                    mechanicRuntime?.UnregisterCard(rep);
                }

                // P0-06：如实恢复原卡变形前销毁/禁用态并清除变形离场标记，杜绝 TransformDestroyed 到期免费复活
                orig.IsDestroyed = texp.OriginalWasDestroyed;
                orig.IsDisabled = texp.OriginalWasDisabled;
                orig.IsTransformed = false;
                bool placedBack;
                switch (texp.OriginalSection)
                {
                    case "Stash":
                        placedBack = (texp.OriginalSlot >= 0 && owner.Stash.TryPlaceWithDisplaceOrSwap(orig, texp.OriginalSlot))
                                     || owner.Stash.TryAddAuto(orig);
                        break;
                    case "Skill":
                        if (!owner.Skills.Contains(orig)) owner.Skills.Add(orig);
                        placedBack = true;
                        break;
                    case "SocketEffect":
                        orig.StartSlot = texp.OriginalSlot;
                        if (!owner.SocketEffects.Contains(orig)) owner.SocketEffects.Add(orig);
                        placedBack = true;
                        break;
                    default:
                        placedBack = (texp.OriginalSlot >= 0 && owner.Hand.TryPlaceWithDisplaceOrSwap(orig, texp.OriginalSlot))
                                     || owner.Hand.TryAddAuto(orig);
                        break;
                }

                // P0-33（#89-6）：存活原卡放回棋盘后重新激活其自定义机制绑定
                if (!orig.IsDestroyed && placedBack)
                {
                    if (mechanicRuntime == null && CombatMechanicRuntime.CardNeedsMechanicRuntime(orig, activeMechDefs))
                        EnsureMechanicRuntime();
                    mechanicRuntime?.RegisterCard(owner, orig);
                }

                if (!placedBack && ReferenceEquals(owner, p1))
                {
                    // 极端满盘兜底：绝不丢弃原卡引用，保留至战后同步视图
                    var restoredList = p1.RestoredTemporaryOriginals ??= new List<RestoredTemporaryCardEntry>();
                    restoredList.Add(new RestoredTemporaryCardEntry(
                        orig,
                        string.Equals(texp.OriginalSection, "Stash", StringComparison.OrdinalIgnoreCase),
                        string.Equals(texp.OriginalSection, "Skill", StringComparison.OrdinalIgnoreCase),
                        string.Equals(texp.OriginalSection, "SocketEffect", StringComparison.OrdinalIgnoreCase)));
                }

                if (recordEvents)
                {
                    Emit(new CombatEvent
                    {
                        TimeMs = timeMs,
                        Type = CombatEventType.CardTransformReverted,
                        SourcePlayerId = owner.PlayerId,
                        TargetPlayerId = owner.PlayerId,
                        TargetCardInstanceId = orig.InstanceId,
                        Detail = orig.Template.Id,
                        RevertedTransformedInstanceIds = revertedIds,
                        ActionType = "TCombatDurationExpired"
                    });
                }
            }

            if (anyTransformReverted)
            {
                // 必须在所有临时产物移除、原卡放回棋盘后原地重建 cardOwnerMap 并刷新光环依赖追踪器
                InvalidateCardOwnerMap();
                RefreshCombatAuraDependencyMask();
            }

            if (anyExpired)
            {
                RecalculateCombatAuras();
                ClampSideAmmo(p1);
                ClampSideAmmo(p2);
            }
        }

        void ExecuteCardCast(PlayerState owner, PlayerState opp, CardInstance card, int castNumber, AbilityDefinition? primaryFiredAb, bool isFinalBullet = false)
        {
            if (card.IsDestroyed || card.IsDisabled || card.IsTransformed) return;
            lastCardCastMs[card] = timeMs;

            // P2-10：同一单次施放及其同步派发出的所有动作/联动事件共享同一个 ExecutionContextId
            string? prevCastExecCtxId = activeExec.ExecutionContextId;
            bool prevIsCasting = card.IsCasting;
            card.IsCasting = true;
            if (string.IsNullOrEmpty(activeExec.ExecutionContextId))
                activeExec.ExecutionContextId = $"chain_{timeMs}_{++execChainSeq}";
            try
            {
            FlushDirtyAurasIfNeeded();
            card.TimesFiredThisFight++;
            MarkCardAttrDirty(card, "Counter");
            FlushDirtyAurasIfNeeded();
            if (metricsSink != null)
            {
                metricsSink.OnCardCast(
                    timeMs,
                    GetPlayerSide(owner),
                    card.InstanceId,
                    card.Template.Id,
                    card.Template.Type == "Skill",
                    castNumber,
                    activeExec.TriggerSourceCardInstanceId);
            }
            if (recordEvents)
            {
                Emit(new CombatEvent
                {
                    TimeMs = timeMs,
                    Type = CombatEventType.CardFired,
                    SourcePlayerId = owner.PlayerId,
                    TargetPlayerId = opp.PlayerId,
                    SourceCardInstanceId = card.InstanceId,
                    Value = castNumber,
                    AbilityId = primaryFiredAb?.Id,
                    ActionType = primaryFiredAb?.Action?.Type,
                    IsSkillSource = card.Template.Type == "Skill"
                });
            }

            // 修复 P0-05：对齐官方 BazaarCardDealer.cs:1183-1235，同次 TTriggerOnCardFired 内全部可暴击动作共享 1 次暴击 Roll，
            // 且在整次施放循环结束后仅派发 1 次 TTriggerOnCardCritted（嵌套 ForceUse 独立保存/恢复栈帧）。
            var prevCastCard = activeExec.CurrentCastCard;
            var prevInCardFired = activeExec.InCardFiredExecution;
            var prevCastCritRoll = activeExec.CurrentCastCritRoll;
            var prevCastDidCrit = activeExec.CurrentCastDidCrit;
            bool prevFinalBullet = currentCastIsFinalBullet;
            activeExec.CurrentCastCard = card;
            activeExec.InCardFiredExecution = false;
            activeExec.CurrentCastCritRoll = isFinalBullet ? true : null;
            activeExec.CurrentCastDidCrit = isFinalBullet;
            currentCastIsFinalBullet = isFinalBullet;
            bool thisCastDidCrit = false;
            try
            {
                DispatchEvent("TTriggerOnCardFired", owner, card, card, owner);
                thisCastDidCrit = activeExec.CurrentCastDidCrit || isFinalBullet;
            }
            finally
            {
                activeExec.CurrentCastCard = prevCastCard;
                activeExec.InCardFiredExecution = prevInCardFired;
                activeExec.CurrentCastCritRoll = prevCastCritRoll;
                activeExec.CurrentCastDidCrit = prevCastDidCrit;
                currentCastIsFinalBullet = prevFinalBullet;
            }
            if (thisCastDidCrit)
            {
                hexRuntime?.OnCardCritted(owner, card, timeMs);
                DispatchEvent("TTriggerOnCardCritted", owner, card, card, owner);
            }
            DispatchEvent("TTriggerOnItemUsed", owner, card, card, owner);
            TryTriggerCircularAdjacentCharge(owner, card);
            hexRuntime?.OnCardTriggered(owner, card, timeMs, rng);
            if (mechanicRuntime != null)
            {
                if (mechanicRuntime.HasSubscribersForHook("OnCardFired"))
                {
                    mechanicRuntime.DispatchPipeline(new CombatPipelineEvent
                    {
                        HookName = "OnCardFired",
                        TimeMs = timeMs,
                        SourcePlayer = owner,
                        TargetPlayer = opp,
                        SourceCard = card,
                        TargetCard = card,
                        PayloadValue = castNumber
                    });
                }
                if (mechanicRuntime.HasSubscribersForHook("AfterCardFire"))
                {
                    mechanicRuntime.DispatchPipeline(new CombatPipelineEvent
                    {
                        HookName = "AfterCardFire",
                        TimeMs = timeMs,
                        SourcePlayer = owner,
                        TargetPlayer = opp,
                        SourceCard = card,
                        TargetCard = card,
                        PayloadValue = castNumber
                    });
                }
            }
            // 若该卡具备 Haste 锁存清理能力但本轮无合法加速目标导致 PerformedHaste 未触发，主动清零 Custom_8 防止后续他源加速串台
            if (HasHasteLatchClearAbility(card) && card.GetAttribute("Custom_8") > 0)
            {
                card.CombatMult.Remove("Custom_8");
                card.CombatAdd.Remove("Custom_8");
                double baseC8 = card.BaseAttributes.GetValueOrDefault("Custom_8", 0)
                              + card.PermanentAdd.GetValueOrDefault("Custom_8", 0)
                              + card.HourAdd.GetValueOrDefault("Custom_8", 0)
                              + card.DayAdd.GetValueOrDefault("Custom_8", 0)
                              + card.AuraAdd.GetValueOrDefault("Custom_8", 0);
                if (Math.Abs(baseC8) > 1e-9)
                    card.CombatAdd["Custom_8"] = -baseC8;
                card.MarkAttributeDirty();
                card.MarkNonAuraDirty();
                MarkCardAttrDirty(card, "Custom_8");
            }
            RecalculateCombatAurasIfDynamic();
            ClampSideAmmo(p1);
            ClampSideAmmo(p2);
            }
            finally
            {
                card.IsCasting = prevIsCasting;
                activeExec.ExecutionContextId = prevCastExecCtxId;
            }
        }

        void CancelPendingMulticasts(CardInstance? targetCard)
        {
            if (targetCard == null || pendingMulticasts.Count == 0) return;
            for (int i = 0; i < pendingMulticasts.Count; i++)
            {
                if (ReferenceEquals(pendingMulticasts[i].Card, targetCard))
                    pendingMulticasts[i].IsCancelled = true;
            }
        }

        void CollectDuePendingMulticasts(
            List<(PlayerState Owner, PlayerState Opp, CardInstance Card, int PriorityRank, int SideIndex, PendingMulticastBatch? MulticastBatch)> readySink)
        {
            if (pendingMulticasts.Count == 0) return;

            for (int i = 0; i < pendingMulticasts.Count; i++)
            {
                var batch = pendingMulticasts[i];
                var card = batch.Card;
                if (batch.IsCancelled || card.IsDestroyed || card.IsDisabled || card.IsTransformed)
                {
                    pendingMulticasts.RemoveAt(i--);
                    continue;
                }
                if (batch.LastProcessedTimeMs >= timeMs) continue;
                batch.LastProcessedTimeMs = timeMs;

                // B124 对齐官服规则：已入队排队的 Multicast 连发不受 Freeze/Slow/Haste/冷却变更影响，
                // 即使物品在连发途中被冻结仍按固定 CombatSimEffectDelay (250ms) 持续结算完毕；
                // Freeze 仅暂停冷却条推进并阻止发起新一轮激活，Destroy/Disable/Transform/战斗结束则立刻终止剩余队列。
                batch.DelayRemainingMs -= TickMs;
                if (batch.DelayRemainingMs > 0) continue;

                var primaryAb = batch.PrimaryAbility ?? ResolvePrimaryFiredAbility(card);
                int prioRank = GetAbilityPriorityRank(primaryAb?.Priority);
                int sideIdx = ReferenceEquals(batch.Owner, p1) ? 0 : 1;
                readySink.Add((batch.Owner, batch.Opponent, card, prioRank, sideIdx, batch));
            }
        }

        void ExecuteDueMulticastBatch(PendingMulticastBatch batch)
        {
            var card = batch.Card;
            if (batch.IsCancelled || card.IsDestroyed || card.IsDisabled || card.IsTransformed)
            {
                pendingMulticasts.Remove(batch);
                return;
            }

            // D1-P1-18：单卡重入守卫，避免后续连发与同帧 ForceUse / 触发链递归重入
            if (!activeFiringCards.Add(card)) return;
            bool castIsFinalBullet = batch.FinalBulletCastNumber > 0 && batch.NextCastNumber == batch.FinalBulletCastNumber;
            try
            {
                var primaryAb = batch.PrimaryAbility ?? ResolvePrimaryFiredAbility(card);
                ExecuteCardCast(batch.Owner, batch.Opponent, card, batch.NextCastNumber, primaryAb, castIsFinalBullet);
            }
            finally
            {
                activeFiringCards.Remove(card);
            }

            if (castIsFinalBullet)
                batch.FinalBulletCastNumber = 0;

            if (batch.IsCancelled || batch.NextCastNumber >= batch.TotalCasts || card.IsDestroyed || card.IsDisabled || card.IsTransformed)
            {
                pendingMulticasts.Remove(batch);
            }
            else
            {
                batch.NextCastNumber++;
                batch.DelayRemainingMs = effectDelayMs;
            }
        }

        void FireCard(PlayerState owner, PlayerState opp, CardInstance card, bool isForced, int minMulticastOverride = 1)
        {
            if (card.IsDestroyed || card.IsDisabled || card.IsTransformed) return;
            if (!activeFiringCards.Add(card)) return;
            try
            {
                // 修复 P1-9 & P1-11：先验基础可用性与弹药余量，再派发 TTriggerOnBeforeItemUsed，确认未被前置回调销毁/禁用后再扣弹药
                int preAmmoMax = card.EffectiveAmmoMax;
                if (preAmmoMax > 0 && card.CurrentAmmo <= 0) return;

                DispatchEvent("TTriggerOnBeforeItemUsed", owner, card, card, owner);
                if (card.IsDestroyed || card.IsDisabled || card.IsTransformed) return;

                if (mechanicRuntime != null)
                {
                    var beforeFireEv = new CombatPipelineEvent
                    {
                        HookName = "BeforeCardFire",
                        TimeMs = timeMs,
                        SourcePlayer = owner,
                        TargetPlayer = opp,
                        SourceCard = card,
                        TargetCard = card
                    };
                    mechanicRuntime.DispatchPipeline(beforeFireEv);
                    if (beforeFireEv.Cancelled || card.IsDestroyed || card.IsDisabled || card.IsTransformed) return;
                }

                // 先按激活瞬间（扣弹前）的当前状态采样本轮 Multicast（保障 Shuriken 等 Multicast=CurrentAmmo 卡完整连发），
                // 随后扣弹并立即刷新 CardAmmo 动态光环，使 ExecuteCardCast 内依赖空弹药/当前弹药的增伤光环读取扣弹后最新值。
                FlushDirtyAurasIfNeeded();
                // D1-P1-18：连发上限提升至 MaxMulticastCasts (50)，不再在 10 发处截断合法构筑
                int baseMulticast = SafeMath.ToSafeInt(card.GetAttribute("Multicast"), 1, MaxMulticastCasts);
                int sideBonusMulticast = mod.GetEffectiveBonusMulticast(ReferenceEquals(owner, p2));
                int bonusMulticast = (sideBonusMulticast > 0 && card.HasActiveCooldown)
                    ? sideBonusMulticast
                    : 0;
                int multicast = Math.Clamp(baseMulticast + bonusMulticast, 1, MaxMulticastCasts);
                // #53 金·先手回响：己方本场第一个触发的主动物品获得 +1 额外触发
                if (card.HasActiveCooldown && hexRuntime != null && hexRuntime.TryConsumeFirstStrikeEcho(owner))
                    multicast = Math.Min(MaxMulticastCasts, multicast + 1);
                if (minMulticastOverride > multicast)
                    multicast = Math.Clamp(minMulticastOverride, 1, MaxMulticastCasts);

                bool isFinalBullet = false;
                int ammoMax = card.EffectiveAmmoMax;
                if (ammoMax > 0)
                {
                    if (card.CurrentAmmo <= 0) return;
                    // #45 金·末发必暴：消耗最后 1 发弹药时必暴 + 效果 +50% + 下次装填 +1
                    isFinalBullet = hexRuntime != null && hexRuntime.IsFinalBulletActive(owner, card);
                    if (isFinalBullet)
                        hexRuntime!.MarkFinalBulletReloadBonus(card);
                    int prevAmmo = card.CurrentAmmo;
                    card.CurrentAmmo = Math.Clamp(card.CurrentAmmo - 1, 0, Math.Max(0, ammoMax));
                    // 修复 P0-07：扣弹后立即刷新依赖弹药/空弹药的动态光环，确保当次 ExecuteCardCast 读到最新值
                    MarkCardAmmoDirty();
                    FlushDirtyAurasIfNeeded();
                    DispatchEvent("TTriggerOnCardAttributeChanged", owner, card, card, owner, "Ammo", prevAmmo, card.CurrentAmmo);
                }
                FlushDirtyAurasIfNeeded();

                var primaryFiredAb = ResolvePrimaryFiredAbility(card);

                // B124 / D1-P1-18：若同卡尚有在途 Multicast 批次（或非 ForceUse 激活与刚结束的上一波连发间距不足 effectDelayMs），
                // 将本轮全部 multicast 次数按 250ms 节拍串行并入队尾，杜绝同帧双发或间距坍缩；否则立即施放第 1 发并将第 2..multicast 发入队。
                PendingMulticastBatch? existingBatch = null;
                for (int bi = 0; bi < pendingMulticasts.Count; bi++)
                {
                    if (!pendingMulticasts[bi].IsCancelled && ReferenceEquals(pendingMulticasts[bi].Card, card))
                    {
                        existingBatch = pendingMulticasts[bi];
                        break;
                    }
                }
                if (existingBatch != null)
                {
                    int remainingQueued = Math.Max(0, existingBatch.TotalCasts - existingBatch.NextCastNumber + 1);
                    int allowedAdd = Math.Max(0, MaxMulticastCasts - remainingQueued);
                    int added = Math.Min(multicast, allowedAdd);
                    if (added > 0)
                    {
                        if (isFinalBullet && existingBatch.FinalBulletCastNumber == 0)
                            existingBatch.FinalBulletCastNumber = existingBatch.TotalCasts + 1;
                        existingBatch.TotalCasts += added;
                    }
                }
                else if (lastCardCastMs.TryGetValue(card, out int prevCastMs)
                         && timeMs - prevCastMs < effectDelayMs)
                {
                    // Bug-07 对齐官方 BazaarCardDealer.cs:1116 -> 1211：ForceUse 与自然激活共用同一 CombatSimEffectDelay (250ms) 队列节拍，
                    // 杜绝 ForceUse 跳过 250ms 间隔在同帧或 50ms 内反复触发突破 4 动/秒上限
                    int initialDelay = Math.Max(TickMs, effectDelayMs - (timeMs - prevCastMs));
                    pendingMulticasts.Add(new PendingMulticastBatch
                    {
                        Owner = owner,
                        Opponent = opp,
                        Card = card,
                        PrimaryAbility = primaryFiredAb,
                        NextCastNumber = 1,
                        TotalCasts = multicast,
                        DelayRemainingMs = initialDelay,
                        LastProcessedTimeMs = timeMs,
                        FinalBulletCastNumber = isFinalBullet ? 1 : 0
                    });
                }
                else
                {
                    // 8.9：第 1 发立即施放，第 2..multicast 发按 CombatSimEffectDelay (250ms) 间隔调度
                    ExecuteCardCast(owner, opp, card, 1, primaryFiredAb, isFinalBullet);

                    if (multicast > 1 && !card.IsDestroyed && !card.IsDisabled && !card.IsTransformed)
                    {
                        pendingMulticasts.Add(new PendingMulticastBatch
                        {
                            Owner = owner,
                            Opponent = opp,
                            Card = card,
                            PrimaryAbility = primaryFiredAb,
                            NextCastNumber = 2,
                            TotalCasts = multicast,
                            DelayRemainingMs = effectDelayMs,
                            LastProcessedTimeMs = timeMs
                        });
                    }
                }
            }
            finally
            {
                activeFiringCards.Remove(card);
            }
        }

        // P0-11：帧末死亡/复活检查（去全局单次锁改预算、严格对齐 BazaarCardDealer.cs:4318-4328 先查 p2 且 p2 仍死立即早停不触发 p1 OnPlayerDied）
        bool CheckEndOfTickDeath()
        {
            int savedP1Overkill = p1Overkill;
            int savedP2Overkill = p2Overkill;
            int tickP1Triggers = 0;
            int tickP2Triggers = 0;
            for (int pass = 0; pass < MaxDeathTriggersPerPlayerPerTick; pass++)
            {
                bool triggeredAny = false;
                if (!p2.IsAlive)
                {
                    if (p2DeathTriggerCount < MaxDeathTriggersPerPlayerPerFight && tickP2Triggers < MaxDeathTriggersPerPlayerPerTick)
                    {
                        p2DeathTriggerCount++;
                        tickP2Triggers++;
                        p2Overkill = 0; // 对齐官方 HealthSetToZeroFromOnDeath：先归零再执行 OnDeath（确保复活按 0 血起算）
                        DispatchEvent("TTriggerOnPlayerDied", p2, null, null, p2);
                        triggeredAny = true;
                    }
                    if (!p2.IsAlive)
                        break;
                }
                if (!p1.IsAlive)
                {
                    if (p1DeathTriggerCount < MaxDeathTriggersPerPlayerPerFight && tickP1Triggers < MaxDeathTriggersPerPlayerPerTick)
                    {
                        p1DeathTriggerCount++;
                        tickP1Triggers++;
                        p1Overkill = 0; // 对齐官方 HealthSetToZeroFromOnDeath：先归零再执行 OnDeath
                        DispatchEvent("TTriggerOnPlayerDied", p1, null, null, p1);
                        triggeredAny = true;
                    }
                    if (!p1.IsAlive)
                        break;
                }
                if (!triggeredAny) break;
            }
            if (p1.IsAlive) p1Overkill = 0;
            else p1Overkill = Math.Max(p1Overkill, savedP1Overkill); // 未复活则保留真实致命溢出负血供血条呈现（如 -420）
            if (p2.IsAlive) p2Overkill = 0;
            else p2Overkill = Math.Max(p2Overkill, savedP2Overkill);
            return !p1.IsAlive || !p2.IsAlive;
        }

        fightStarted = true;
        metricsSink?.OnFightStart(p1.PlayerId, p2.PlayerId, p1.Hero, p2.Hero, p1.HealthMax, p2.HealthMax);
        if (recordEvents)
            Emit(new CombatEvent { TimeMs = 0, Type = CombatEventType.FightStarted, SourcePlayerId = p1.PlayerId, TargetPlayerId = p2.PlayerId });
        DispatchEvent("TTriggerOnFightStarted", p1, null, null, p1);
        mechanicRuntime?.DispatchPipeline(new CombatPipelineEvent
        {
            HookName = "OnFightStart",
            TimeMs = 0,
            SourcePlayer = p1,
            TargetPlayer = p2
        });
        bool deadAtFightStart = CheckEndOfTickDeath();

        void ExecuteSandstormTick()
        {
            // P2-44 语义留档：严格对齐官方 BazaarCardDealer.TakeSandstormDamage（bazaarEffectEventContext = null），
            // 沙暴伤害通过 ApplyDirectDamage 仅触发 Shield/Health 属性变更（OnPlayerAttributeLost），不派发 TTriggerOnPlayerDamaged（如 Flamberge）。
            int sandDmg1 = ApplyPlayerDamageReduction(p1, sandstormNextDmg);
            int sandDmg2 = ApplyPlayerDamageReduction(p2, sandstormNextDmg);
            var sandSplit1 = (ShieldAbsorbed: 0, HpDamage: 0);
            var sandSplit2 = (ShieldAbsorbed: 0, HpDamage: 0);
            if (hexRuntime != null) { sandDmg1 = hexRuntime.AdjustSandstormDamage(p1, sandDmg1); sandDmg2 = hexRuntime.AdjustSandstormDamage(p2, sandDmg2); }
            if (RunBeforeDamageHook(p2, p1, null, "Sandstorm", ref sandDmg1) && sandDmg1 > 0)
                sandSplit1 = ApplyDirectDamage(p1, sandDmg1, bypassShield: false);
            if (RunBeforeDamageHook(p1, p2, null, "Sandstorm", ref sandDmg2) && sandDmg2 > 0)
                sandSplit2 = ApplyDirectDamage(p2, sandDmg2, bypassShield: false);
            FlushDirtyAurasIfNeeded();
            if (metricsSink != null)
            {
                int s1 = sandSplit1.ShieldAbsorbed + sandSplit1.HpDamage;
                if (s1 > 0)
                    metricsSink.OnDamage(timeMs, 1, 0, CombatDamageKind.Sandstorm, s1, sandSplit1.ShieldAbsorbed, sandSplit1.HpDamage, isCrit: false, sourceCardId: null, triggerSourceCardId: null);
                int s2 = sandSplit2.ShieldAbsorbed + sandSplit2.HpDamage;
                if (s2 > 0)
                    metricsSink.OnDamage(timeMs, 0, 1, CombatDamageKind.Sandstorm, s2, sandSplit2.ShieldAbsorbed, sandSplit2.HpDamage, isCrit: false, sourceCardId: null, triggerSourceCardId: null);
            }
            if (recordEvents)
                Emit(new CombatEvent
                {
                    TimeMs = timeMs,
                    Type = CombatEventType.SandstormTick,
                    Value = sandstormNextDmg,
                    ShieldAbsorbed = sandSplit1.ShieldAbsorbed + sandSplit2.ShieldAbsorbed,
                    HpDamage = sandSplit1.HpDamage + sandSplit2.HpDamage,
                    P1SandstormDamage = sandSplit1.ShieldAbsorbed + sandSplit1.HpDamage,
                    P1SandstormShieldAbsorbed = sandSplit1.ShieldAbsorbed,
                    P1SandstormHpDamage = sandSplit1.HpDamage,
                    P2SandstormDamage = sandSplit2.ShieldAbsorbed + sandSplit2.HpDamage,
                    P2SandstormShieldAbsorbed = sandSplit2.ShieldAbsorbed,
                    P2SandstormHpDamage = sandSplit2.HpDamage
                });

            // 修复 P1-50（严格对齐官方 BazaarCardDealer.cs:4243-4274 顺序双 if，严禁改为 else）：
            // 先减间隔至 TickRateFloor(150ms)，触底同跳立即按 AdditiveScalar(+2) 递增伤害，确保 t <= 35,000ms 精确 30 跳 / 累计 450 伤。
            if (sandstormCurrentRate > gm.Sandstorm.TickRateFloor)
                sandstormCurrentRate = Math.Max(gm.Sandstorm.TickRateFloor, sandstormCurrentRate - gm.Sandstorm.TickRateDecrement);
            if (sandstormCurrentRate <= gm.Sandstorm.TickRateFloor)
            {
                sandstormNextDmg = SafeMath.SaturatingAddInt(sandstormNextDmg, gm.Sandstorm.AdditiveScalar, 1, SafeMath.DefaultCombatMax);
                // S-03：沙暴阶段防永动拖时（仅在显式超长战斗覆写 >= 150s 且高频循环永动局 combatTotalActions>=5000 时触发，0..120s 官方默认上限内严格保持原版线性沙暴曲线）
                if (timeMs >= AntiStallSandstormStartMs && combatTotalActions >= 5_000)
                {
                    int maxHp = Math.Max(1, Math.Max(p1.HealthMax, p2.HealthMax));
                    int pctEscalation = SafeMath.ToSafeInt(maxHp * 0.025, gm.Sandstorm.AdditiveScalar * 2, SafeMath.DefaultCombatMax);
                    int expEscalation = Math.Max(1, sandstormNextDmg / 10);
                    sandstormNextDmg = SafeMath.SaturatingAddInt(sandstormNextDmg, Math.Max(pctEscalation, expEscalation), 1, SafeMath.DefaultCombatMax);
                    anomalies.SandstormAntiStallTicks++;
                    if (anomalies.SandstormAntiStallTicks == 1)
                        CoreAnomalyCounters.RecordSandstormAntiStall();
                }
            }
        }

        // 主循环：50ms 固定步进（1:1 对齐官方 BazaarCardDealer.cs:4061；D1-P2-08 支持可选 MaxDurationMsOverride）
        int effectiveMaxDurationMs = mod.MaxDurationMsOverride is > 0 ? mod.MaxDurationMsOverride.Value : MaxDurationMs;
        bool exitedFromEndOfTickDeath = deadAtFightStart;
        while (p1.IsAlive && p2.IsAlive && timeMs < effectiveMaxDurationMs)
        {
            if (combatTotalActions >= MaxCombatTotalActions)
            {
                anomalies.TotalActionCircuitBroken = true;
                CoreAnomalyCounters.RecordCombatActionCircuitBroken();
                break;
            }
            tickCascadeFires = 0;
            tickImmediateExecs = 0;
            tickStatGainExecs = 0;
            tickTotalActions = 0;
            mechanicRuntime?.ResetTickBudget();
            if (tickCardFireCounts.Count > 0) tickCardFireCounts.Clear();
            p1Overkill = 0;
            p2Overkill = 0;
            bool p1AliveAtTickStart = p1.IsAlive;
            bool p2AliveAtTickStart = p2.IsAlive;

            // 0. 撤销到期的 TCombatDuration 限时修饰 & 推进开放自定义机制到期延迟回调
            if (auraTracker.HasTimeAura && timeMs > 0)
                auraDirty = true;
            ProcessTimedExpiries();
            mechanicRuntime?.TickDelayedCallbacks(timeMs);

            hexRuntime?.BeginTick();

            // 0c. 推进狂暴持续时间并实时同步 Enraged 状态与光环（在推进物品冷却前结算，确保满额持续时间）
            TickEnraged(p1);
            TickEnraged(p2);

            // 0d. 成环光环（左脚踩右脚）20 FPS 逐帧步进（无环/已撞顶 999999 时单次布尔判空 O(1) 短路，零开销）
            if (combatCyclicAuraState.HasActiveCycle && combatCyclicAuraState.IsActivelyGrowing)
            {
                EnsureCardOwnerMap();
                AuraEngine.StepCombatCyclicAurasIfGrowingWithOwnerMap(
                    p1,
                    p2,
                    p1.Day,
                    p1.Hour,
                    repo,
                    timeMs: timeMs,
                    sandstormActive: sandstormActive,
                    onFlyingTransition: HandleAuraFlyingTransition,
                    onAuraSnapshot: recordEvents ? HandleAuraSnapshot : null,
                    prebuiltCardOwnerMap: cardOwnerMap,
                    auraRandomSeed: combatAuraSeed,
                    randomLockState: combatAuraRandomLocks,
                    cyclicAuraState: combatCyclicAuraState,
                    planCache: combatAuraPlanCache,
                    inputVersions: combatAuraInputVersions);
                ClampSideAmmo(p1);
                ClampSideAmmo(p2);
                tempoIntervalDirty = true;
            }

            // 1. 推进双方物品冷却与状态计时，并将同帧双方就绪物品与到期 Multicast 连发汇总至统一优先级队列排序结算
            //    （Bug-07 & P2-47 对齐官方 EffectPriorityListOfDelayObjects：按 PriorityRank -> Side(IsP1FirstForTick) -> StartSlot -> 已排队连发优先 -> InstanceId）
            frameReadyCards.Clear();
            CollectDuePendingMulticasts(frameReadyCards);
            AdvanceSideCards(p1, p2, sideIndex: 0, frameReadyCards);
            AdvanceSideCards(p2, p1, sideIndex: 1, frameReadyCards);
            if (frameReadyCards.Count > 1)
            {
                bool p1FirstThisTick = IsP1FirstForTick(seed, timeMs);
                frameReadyCards.Sort((a, b) =>
                {
                    int prioCmp = a.PriorityRank.CompareTo(b.PriorityRank);
                    if (prioCmp != 0) return prioCmp;
                    if (a.SideIndex != b.SideIndex)
                        return p1FirstThisTick ? a.SideIndex.CompareTo(b.SideIndex) : b.SideIndex.CompareTo(a.SideIndex);
                    int slotCmp = a.Card.StartSlot.CompareTo(b.Card.StartSlot);
                    if (slotCmp != 0) return slotCmp;
                    int mcCmp = (a.MulticastBatch != null ? 0 : 1).CompareTo(b.MulticastBatch != null ? 0 : 1);
                    if (mcCmp != 0) return mcCmp;
                    return string.CompareOrdinal(a.Card.InstanceId, b.Card.InstanceId);
                });
            }
            for (int rIdx = 0; rIdx < frameReadyCards.Count; rIdx++)
            {
                var ready = frameReadyCards[rIdx];
                if (ready.MulticastBatch != null)
                {
                    ExecuteDueMulticastBatch(ready.MulticastBatch);
                    continue;
                }
                if (ready.Card.IsDestroyed || ready.Card.IsDisabled) continue;
                int readyAmmoMax = ready.Card.EffectiveAmmoMax;
                if (readyAmmoMax > 0 && ready.Card.CurrentAmmo <= 0)
                {
                    // Bug-06：空弹药禁止触发，但保留已有充能进度（不得清零）
                    continue;
                }
                // P2-47 / B124：同帧已读条完毕进入统一队列的卡不因同帧先手冻结被截断激活（冻结仍会暂停下一轮冷却条）
                CompleteReadyCooldowns(ready.Owner, ready.Opp, ready.Card, countFirstAsDepth: false, allowIfFrozenThisTick: true);
            }

            // 2. 处理被动 Tempo 节奏获能周期
            TickPassiveTempo(p1, p1AliveAtTickStart, ref p1TempoElapsedMs);
            TickPassiveTempo(p2, p2AliveAtTickStart, ref p2TempoElapsedMs);

            // 3. DoT 周期结算（修复 P1-52：严格对齐官方 BazaarCardDealer.cs:4202-4234 顺序 Poison -> Regen -> Burn）
            if (timeMs >= nextPoisonTickMs)
            {
                nextPoisonTickMs += 1000;
                TickPoison(p1);
                TickPoison(p2);
            }
            if (timeMs >= nextRegenTickMs)
            {
                nextRegenTickMs += 1000;
                TickRegen(p1, p1AliveAtTickStart);
                TickRegen(p2, p2AliveAtTickStart);
            }
            if (timeMs >= nextBurnTickMs)
            {
                nextBurnTickMs += 500;
                TickBurn(p1);
                TickBurn(p2);
            }

            // 5a-hex. H4 战中海克斯周期结算（清心吐纳 / 失重编队 / 瘟疫蔓延 / 绝境回春 / 涅槃修复 / 炼金永续）
            hexRuntime?.OnTick(timeMs, rng, (revOwner, revCard) =>
            {
                triggerIndexDirty = true;
                DispatchEvent("TTriggerOnCardRepaired", revOwner, null, revCard, revOwner);
            });

            // 5b. 突变词条：冰霜荒原（每 PeriodicFreezeIntervalMs 随机冻结双方各 1 件未冻结物品）
            if (timeMs >= nextPeriodicFreezeMs && nextPeriodicFreezeMs != int.MaxValue)
            {
                nextPeriodicFreezeMs += mod.PeriodicFreezeIntervalMs;
                ApplyPeriodicEnvironmentalFreeze(p1);
                ApplyPeriodicEnvironmentalFreeze(p2);
            }

            // 5c. P0-22：通用数据驱动周期性自定义突变词条结算（零硬编码单词条 ID）
            if (nextPeriodicMutatorMs != null)
            {
                for (int pi = 0; pi < mod.PeriodicEffects.Count; pi++)
                {
                    if (timeMs < nextPeriodicMutatorMs[pi]) continue;
                    var pe = mod.PeriodicEffects[pi];
                    nextPeriodicMutatorMs[pi] += Math.Max(250, pe.IntervalMs);

                    if (pe.BothApplyBurn > 0)
                    {
                        p1BaseCtx.OnBurnApplied?.Invoke(p1, pe.BothApplyBurn, null);
                        p2BaseCtx.OnBurnApplied?.Invoke(p2, pe.BothApplyBurn, null);
                    }
                    if (pe.BothApplyPoison > 0)
                    {
                        p1BaseCtx.OnPoisonApplied?.Invoke(p1, pe.BothApplyPoison, null);
                        p2BaseCtx.OnPoisonApplied?.Invoke(p2, pe.BothApplyPoison, null);
                    }
                    if (pe.BothApplyShield > 0)
                    {
                        p1BaseCtx.OnShieldApplied?.Invoke(p1, pe.BothApplyShield, null);
                        p2BaseCtx.OnShieldApplied?.Invoke(p2, pe.BothApplyShield, null);
                    }
                    if (pe.BothApplyHeal > 0)
                    {
                        p1BaseCtx.OnHealApplied?.Invoke(p1, pe.BothApplyHeal, null);
                        p2BaseCtx.OnHealApplied?.Invoke(p2, pe.BothApplyHeal, null);
                    }
                    if (pe.BothApplyDamage > 0)
                    {
                        int d1 = ApplyPlayerDamageReduction(p1, pe.BothApplyDamage);
                        if (RunBeforeDamageHook(p2, p1, null, "Direct", ref d1) && d1 > 0)
                        {
                            var sp1 = ApplyDirectDamage(p1, d1, bypassShield: false);
                            if (metricsSink != null)
                                metricsSink.OnDamage(timeMs, 1, 0, CombatDamageKind.Direct, d1, sp1.ShieldAbsorbed, sp1.HpDamage, isCrit: false, sourceCardId: null, triggerSourceCardId: null);
                            if (recordEvents)
                                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.DamageApplied, SourcePlayerId = p2.PlayerId, TargetPlayerId = p1.PlayerId, Value = d1, ShieldAbsorbed = sp1.ShieldAbsorbed, HpDamage = sp1.HpDamage, Detail = pe.SourceMutatorId });
                        }
                        int d2 = ApplyPlayerDamageReduction(p2, pe.BothApplyDamage);
                        if (RunBeforeDamageHook(p1, p2, null, "Direct", ref d2) && d2 > 0)
                        {
                            var sp2 = ApplyDirectDamage(p2, d2, bypassShield: false);
                            if (metricsSink != null)
                                metricsSink.OnDamage(timeMs, 0, 1, CombatDamageKind.Direct, d2, sp2.ShieldAbsorbed, sp2.HpDamage, isCrit: false, sourceCardId: null, triggerSourceCardId: null);
                            if (recordEvents)
                                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.DamageApplied, SourcePlayerId = p1.PlayerId, TargetPlayerId = p2.PlayerId, Value = d2, ShieldAbsorbed = sp2.ShieldAbsorbed, HpDamage = sp2.HpDamage, Detail = pe.SourceMutatorId });
                        }
                    }
                    if (pe.AllItemsChargeMsPerTick > 0)
                    {
                        bool isHextechCharge = !string.IsNullOrEmpty(pe.SourceMutatorId)
                            && pe.SourceMutatorId.StartsWith("sys_hextech_charge", StringComparison.OrdinalIgnoreCase);
                        if (pe.TargetSide != 2)
                        {
                            // #3188：己方技能区存在对应周期充能海克斯虚拟技能卡（如 hex_p_hyper_accel）时优先绑定其为施法源，否则安全传 null 由 CombatSimConverter 硬守卫兜底
                            var p1ChargeSrc = isHextechCharge ? FindOwnPeriodicHextechSkillCard(p1, forFreeze: false) : null;
                            for (int ci = 0; ci < p1.Hand.Cards.Count; ci++)
                            {
                                var hc = p1.Hand.Cards[ci];
                                if (!hc.IsDestroyed && !hc.IsDisabled && hc.HasActiveCooldown)
                                    p1BaseCtx.OnChargeApplied?.Invoke(hc, pe.AllItemsChargeMsPerTick, p1ChargeSrc);
                            }
                        }
                        if (pe.TargetSide != 1)
                        {
                            var p2ChargeSrc = isHextechCharge ? FindOwnPeriodicHextechSkillCard(p2, forFreeze: false) : null;
                            for (int ci = 0; ci < p2.Hand.Cards.Count; ci++)
                            {
                                var hc = p2.Hand.Cards[ci];
                                if (!hc.IsDestroyed && !hc.IsDisabled && hc.HasActiveCooldown)
                                    p2BaseCtx.OnChargeApplied?.Invoke(hc, pe.AllItemsChargeMsPerTick, p2ChargeSrc);
                            }
                        }
                    }
                }
            }

            // 5d. V4 奇境探险周期机制（冷却过半×2多重触发、Boss 战中每 2s 换位+自充、四维背包隔空代打）
            if (timeMs >= nextP1HalfChargedMs && nextP1HalfChargedMs != int.MaxValue && p1HalfChargedIntervalMs > 0)
            {
                nextP1HalfChargedMs += p1HalfChargedIntervalMs;
                ExecuteHalfChargedMulticast(p1, sourceCard: null);
            }
            if (timeMs >= nextP2HalfChargedMs && nextP2HalfChargedMs != int.MaxValue && p2HalfChargedIntervalMs > 0)
            {
                nextP2HalfChargedMs += p2HalfChargedIntervalMs;
                ExecuteHalfChargedMulticast(p2, sourceCard: null);
            }
            if (timeMs >= nextBossSwapMs && nextBossSwapMs != int.MaxValue && bossSwapIntervalMs > 0)
            {
                nextBossSwapMs += bossSwapIntervalMs;
                ExecuteBossSwapAndCharge();
            }
            if (timeMs >= nextP1ProxyStashMs && nextP1ProxyStashMs != int.MaxValue && p1ProxyStashIntervalMs > 0)
            {
                nextP1ProxyStashMs += p1ProxyStashIntervalMs;
                ExecuteProxyFireStashCard(p1, p1ProxyStashSourceCard);
            }
            if (timeMs >= nextP2ProxyStashMs && nextP2ProxyStashMs != int.MaxValue && p2ProxyStashIntervalMs > 0)
            {
                nextP2ProxyStashMs += p2ProxyStashIntervalMs;
                ExecuteProxyFireStashCard(p2, p2ProxyStashSourceCard);
            }

            // 6. Sandstorm（修复 P1-50：严格对齐官方 BazaarCardDealer.cs:4235-4274 sandstormElapsedMs += 50 累加器，启动帧首跳后同帧累加 50ms）
            if (effectiveSandstormEnabled || sandstormForceStarted)
            {
                if (!sandstormWarned && !sandstormForceStarted && timeMs >= sandstormWarnMs)
                {
                    sandstormWarned = true;
                    if (recordEvents)
                        Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.SandstormWarning });
                }
                if (!sandstormActive && timeMs >= sandstormStartMs)
                {
                    sandstormActive = true;
                    sandstormElapsedMs = 0;
                    // D1-P2-06：沙暴启动瞬间立即刷新双方上下文沙暴标志与动态光环
                    ValueAndConditionEvaluator.SetSandstormActive(p1BaseCtx, true);
                    ValueAndConditionEvaluator.SetSandstormActive(p2BaseCtx, true);
                    RecalculateCombatAuras();
                    // P2-44：自然启动瞬间仅派发一次 TTriggerOnSandstorm（首层同步结算 Windmill/Hunker Down/Leather Jacket，二级非 Immediate 进次帧队列）
                    DispatchEvent("TTriggerOnSandstorm", p1, null, null, null);
                    ExecuteSandstormTick();
                    sandstormElapsedMs += TickMs;
                }
                else if (sandstormPendingImmediateTick)
                {
                    sandstormPendingImmediateTick = false;
                    sandstormElapsedMs = 0;
                    ExecuteSandstormTick();
                    sandstormElapsedMs += TickMs;
                }
                else if (sandstormActive)
                {
                    sandstormElapsedMs += TickMs;
                    if (sandstormElapsedMs >= sandstormCurrentRate)
                    {
                        ExecuteSandstormTick();
                        sandstormElapsedMs = 0;
                    }
                }
            }
            // P0-10：对齐官方 BazaarCardDealer.cs:4277 ProcessEffectsInOrder() -> L4301 isPlayerDead 帧序
            ProcessIcdQueues();

            // 7. 帧末完整死亡与复活/遗言检查
            bool anyDeadAfterOnDeath = CheckEndOfTickDeath();

            if (recordTimeline)
            {
                bool shouldCapture = effectiveSampleInterval <= TickMs
                    || timeMs == 0
                    || anyDeadAfterOnDeath
                    || (timeMs + TickMs) > nextSnapshotWindowEndMs;
                if (shouldCapture)
                {
                    timeline.Add(CaptureSnapshot(timeMs, p1, p2, sandstormActive, sandstormNextDmg, gm.StandardPrices, snapshotAttrCache, p1Overkill, p2Overkill, effectiveMinCooldownFloorP1Ms, effectiveModCdrP1, effectiveModCdrP2, effectiveMinCooldownFloorP2Ms, mod, gm.CritPercentMultiplier));
                    while (nextSnapshotWindowEndMs <= timeMs + TickMs)
                        nextSnapshotWindowEndMs += effectiveSampleInterval;
                }
            }

            timeMs += TickMs;
            if (anyDeadAfterOnDeath)
            {
                exitedFromEndOfTickDeath = true;
                break;
            }
        }

        // 兜底：仅在非正常帧末判死退出且仍有倒地玩家时补查一次，避免终局后重复重入 p1 OnPlayerDied
        if (!exitedFromEndOfTickDeath && (!p1.IsAlive || !p2.IsAlive))
        {
            CheckEndOfTickDeath();
        }

        // 决定胜负（P1-55：精准记录同帧双杀 IsSimultaneousDeath 与超时双存 IsTimeout，保持官方异步规则双赢语义）
        bool isSimultaneousDeath = !p1.IsAlive && !p2.IsAlive;
        bool isTimeout = p1.IsAlive && p2.IsAlive;
        bool p1Won;
        bool isDraw = false;
        if (!p2.IsAlive)
        {
            // 官方《The Bazaar》异步对战核心规则：只要敌方倒地（无论玩家同帧是否也同时倒地 / 沙尘暴同归于尽），一律判玩家胜（双赢）！
            p1Won = true;
        }
        else if (!p1.IsAlive)
        {
            p1Won = false;
        }
        else
        {
            // 上限超时兜底：超过 MaxDurationMs 后若双方均扛住沙尘暴存活，判定玩家方胜利（异步对战与锦标赛各自作为 player 均判胜即两边同时胜利），保持 IsDraw=false
            p1Won = true;
        }

        if (recordTimeline)
            timeline.Add(CaptureSnapshot(timeMs, p1, p2, sandstormActive, sandstormNextDmg, gm.StandardPrices, snapshotAttrCache, p1Overkill, p2Overkill, effectiveMinCooldownFloorP1Ms, effectiveModCdrP1, effectiveModCdrP2, effectiveMinCooldownFloorP2Ms, mod, gm.CritPercentMultiplier));

        if (recordEvents)
        {
            Emit(new CombatEvent
            {
                TimeMs = timeMs,
                Type = CombatEventType.FightEnded,
                SourcePlayerId = p1Won ? p1.PlayerId : p2.PlayerId,
                TargetPlayerId = p1Won ? p2.PlayerId : p1.PlayerId
            });
        }

        metricsSink?.OnFightEnd(timeMs, p1Won ? 0 : 1, isDraw, isSimultaneousDeath, isTimeout, p1.CurrentHealth, p2.CurrentHealth);

        mechanicRuntime?.RunPostCombatCommit(p1Won);

        // P0-05 / P0-40：战后逆序弹栈对称还原 p1 与 p2 所有未到期的临时变形，按原属容器登记至各自 RestoredTemporaryOriginals 供幂等同步视图扫描
        if (temporaryTransformStack.Count > 0)
        {
            for (int i = temporaryTransformStack.Count - 1; i >= 0; i--)
            {
                var frame = temporaryTransformStack[i];
                if (frame.Reverted) continue;
                PlayerState? ownerSide = ReferenceEquals(frame.Owner, p1) ? p1
                    : ReferenceEquals(frame.Owner, p2) ? p2
                    : null;
                if (ownerSide == null) continue;
                frame.Reverted = true;

                for (int r = 0; r < frame.Replacements.Count; r++)
                {
                    var rep = frame.Replacements[r];
                    ownerSide.Hand.Remove(rep);
                    ownerSide.Stash.Remove(rep);
                    ownerSide.Skills.Remove(rep);
                    ownerSide.SocketEffects.Remove(rep);
                }

                var orig = frame.OriginalCard;
                orig.IsDestroyed = frame.OriginalWasDestroyed;
                orig.IsDisabled = frame.OriginalWasDisabled;
                orig.IsTransformed = false;
                bool isStash = string.Equals(frame.OriginalSection, "Stash", StringComparison.OrdinalIgnoreCase);
                bool isSkill = string.Equals(frame.OriginalSection, "Skill", StringComparison.OrdinalIgnoreCase);
                bool isSocketEffect = string.Equals(frame.OriginalSection, "SocketEffect", StringComparison.OrdinalIgnoreCase);
                var restoredList = ownerSide.RestoredTemporaryOriginals ??= new List<RestoredTemporaryCardEntry>();
                restoredList.Add(new RestoredTemporaryCardEntry(orig, isStash, isSkill, isSocketEffect));
            }
        }

        // 汇总本场战斗中所有战前卡牌的临时附魔变更（不含纯永久/当日/本小时且表层未被临时覆写的变更），
        // 在 SyncPermanentChangesBack 回写原卡前完成基线比对，保证同步 PvP（recordEvents=false）与 Green Screen 先附魔后变形均无遗漏。
        var temporaryEnchantments = combatEnchantChanges != null && combatEnchantChanges.Count > 0
            ? new List<CombatTemporaryEnchantmentRecord>(combatEnchantChanges.Count)
            : new List<CombatTemporaryEnchantmentRecord>(0);
        if (combatEnchantChanges != null && combatEnchantChanges.Count > 0)
        {
            foreach (var (key, entry) in combatEnchantChanges)
            {
                var simCard = entry.SimCard;
                var origCard = simCard.CombatSourceCard;
                if (origCard == null) continue;

                static bool EnchListEquals(List<string> a, List<string> b)
                {
                    if (a.Count != b.Count) return false;
                    for (int i = 0; i < a.Count; i++)
                    {
                        if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    return true;
                }

                bool nonCombatEnchChanged =
                    !string.Equals(simCard.PermanentEnchantment, origCard.PermanentEnchantment, StringComparison.Ordinal)
                    || !string.Equals(simCard.DayEnchantment, origCard.DayEnchantment, StringComparison.Ordinal)
                    || !string.Equals(simCard.HourEnchantment, origCard.HourEnchantment, StringComparison.Ordinal)
                    || !EnchListEquals(simCard.PermanentExtraEnchantments, origCard.PermanentExtraEnchantments)
                    || !EnchListEquals(simCard.DayExtraEnchantments, origCard.DayExtraEnchantments)
                    || !EnchListEquals(simCard.HourExtraEnchantments, origCard.HourExtraEnchantments);
                string? authoritativePostCombatEnch =
                    simCard.HourEnchantment ?? simCard.DayEnchantment ?? simCard.PermanentEnchantment;

                if (!nonCombatEnchChanged
                    || !string.Equals(simCard.Enchantment, authoritativePostCombatEnch, StringComparison.Ordinal))
                {
                    temporaryEnchantments.Add(new CombatTemporaryEnchantmentRecord
                    {
                        OwnerPlayerId = key.OwnerPlayerId,
                        CardInstanceId = key.CardInstanceId,
                        PreCombatEnchantment = authoritativePostCombatEnch,
                        LastCombatEnchantment = entry.LastCombatEnchantment
                    });
                }
            }
        }

        int p1CombatBonusCrit = mod.GetEffectiveBonusCritChance(isP2: false);
        int p2CombatBonusCrit = mod.GetEffectiveBonusCritChance(isP2: true);
        int? p1CritPctOverride = mod.GetEffectiveCritPercentMultiplierOverride(isP2: false);
        int? p2CritPctOverride = mod.GetEffectiveCritPercentMultiplierOverride(isP2: true);
        int p1CombatCritPctDelta = p1CritPctOverride.HasValue ? (p1CritPctOverride.Value - gm.CritPercentMultiplier) : 0;
        int p2CombatCritPctDelta = p2CritPctOverride.HasValue ? (p2CritPctOverride.Value - gm.CritPercentMultiplier) : 0;

        var result = new CombatResult
        {
            WinnerPlayerId = p1Won ? p1.PlayerId : p2.PlayerId,
            LoserPlayerId = p1Won ? p2.PlayerId : p1.PlayerId,
            Player1Hero = p1.Hero,
            Player2Hero = p2.Hero,
            IsDraw = isDraw,
            IsSimultaneousDeath = isSimultaneousDeath,
            IsTimeout = isTimeout,
            DurationMs = timeMs,
            Player1RemainingHp = p1.CurrentHealth,
            Player2RemainingHp = p2.CurrentHealth,
            Player1TotalDamageDealt = p1DmgTotal,
            Player2TotalDamageDealt = p2DmgTotal,
            Player1TotalShieldGained = p1ShieldTotal,
            Player2TotalShieldGained = p2ShieldTotal,
            Events = events,
            Timeline = timeline,
            TemporaryTransforms = temporaryTransforms,
            TemporaryEnchantments = temporaryEnchantments,
            PostCombatOps = mechanicRuntime != null ? mechanicRuntime.PostCombatOps : new List<PostCombatMutationOp>(),
            MechanicDiagnostics = mechanicRuntime != null ? mechanicRuntime.Diagnostics : new List<MechanicDiagnostic>(),
            MechanicCircuitBreakerTrips = mechanicRuntime?.TrippedCircuitBreakersCount ?? 0,
            MechanicBudgetViolations = mechanicRuntime?.BudgetViolationsCount ?? 0,
            P1CombatBonusCritChance = p1CombatBonusCrit,
            P2CombatBonusCritChance = p2CombatBonusCrit,
            P1CombatCritPercentDelta = p1CombatCritPctDelta,
            P2CombatCritPercentDelta = p2CombatCritPctDelta,
            SimPlayer1 = p1,
            SimPlayer2 = p2,
            Anomalies = (anomalies.HasAnyAnomaly || anomalies.SandstormAntiStallTicks > 0) ? anomalies.ToSummary() : null
        };

        if (probeSimCards != null && questProbe != null)
        {
            if (probeHasThresholdSpecs)
                SampleQuestProbePeaks();
            for (int qi = 0; qi < probeSimCards.Length; qi++)
            {
                var spec = questProbe.Specs[qi];
                var sc = probeSimCards[qi];
                if (spec.IsPveWinFightEnded)
                {
                    bool wonPve = string.Equals(combatType, "PVE", StringComparison.OrdinalIgnoreCase) && p1Won && !isDraw;
                    double finalProg = spec.CurrentValue + (wonPve ? 1.0 : 0.0);
                    questProbe.EndValue[qi] = finalProg;
                    if (finalProg >= spec.TargetValue)
                        questProbe.Completed[qi] = true;
                }
                else if (spec.IsAttributeThreshold)
                {
                    double peak = questProbe.PeakAttributeValue[qi];
                    if (sc != null && !sc.IsDestroyed && !string.IsNullOrEmpty(spec.ThresholdAttribute))
                    {
                        double cur = sc.GetAttribute(spec.ThresholdAttribute, gm.StandardPrices);
                        if (cur > peak) peak = cur;
                    }
                    if (spec.CurrentValue > peak) peak = spec.CurrentValue;
                    questProbe.PeakAttributeValue[qi] = peak;
                    questProbe.EndValue[qi] = peak;
                    if (questProbe.Completed[qi]
                        || (sc != null && sc.IsQuestCompleted(spec.QuestKey))
                        || peak >= spec.TargetValue)
                    {
                        questProbe.Completed[qi] = true;
                    }
                }
                else
                {
                    double finalProg = sc != null ? sc.GetQuestProgress(spec.QuestKey) : spec.CurrentValue;
                    bool completed = questProbe.Completed[qi]
                        || (sc != null && sc.IsQuestCompleted(spec.QuestKey))
                        || finalProg >= spec.TargetValue;
                    if (completed && finalProg < spec.TargetValue)
                        finalProg = spec.TargetValue;
                    questProbe.Completed[qi] = completed;
                    questProbe.EndValue[qi] = finalProg;
                }
            }
        }

        if (syncPermanentChanges)
        {
            SyncPermanentChangesBack(p1, originalP1, result);
            AuraEngine.RecalculateAuras(originalP1, null, RuleScope.OutOfCombat, originalP1.Day, originalP1.Hour, repo);
        }
        else if (computePostCombatSyncSummary)
        {
            result.PostCombatPermanentSync = BuildPermanentSyncSummary(p1, originalP1, applyToOriginal: false);
        }

        return result;

        void AdvanceSideCards(
            PlayerState owner,
            PlayerState opp,
            int sideIndex,
            List<(PlayerState Owner, PlayerState Opp, CardInstance Card, int PriorityRank, int SideIndex, PendingMulticastBatch? MulticastBatch)> readySink)
        {
            if (owner.Hand.Cards.Count == 0) return;

            // 快照并按 StartSlot/InstanceId 稳定排序，避免变形修改 Hand.Cards 抛异常并保证同帧多卡就绪的左至右确定性顺序
            handSnapshot.Clear();
            handSnapshot.AddRange(owner.Hand.Cards);
            if (handSnapshot.Count > 1)
            {
                bool alreadySorted = true;
                for (int si = 1; si < handSnapshot.Count; si++)
                {
                    var prevC = handSnapshot[si - 1];
                    var curC = handSnapshot[si];
                    int slotCmp = prevC.StartSlot.CompareTo(curC.StartSlot);
                    if (slotCmp > 0 || (slotCmp == 0 && string.CompareOrdinal(prevC.InstanceId, curC.InstanceId) > 0))
                    {
                        alreadySorted = false;
                        break;
                    }
                }
                if (!alreadySorted)
                {
                    handSnapshot.Sort(static (a, b) =>
                    {
                        int slotCmp = a.StartSlot.CompareTo(b.StartSlot);
                        return slotCmp != 0 ? slotCmp : string.CompareOrdinal(a.InstanceId, b.InstanceId);
                    });
                }
            }

            for (int i = 0; i < handSnapshot.Count; i++)
            {
                var card = handSnapshot[i];
                if (card.IsDestroyed || card.IsDisabled) continue;

                // 修复 P1-53 & D1-P1-19（Plan A 统一前快照语义）：
                // FreezeMs/HasteMs/SlowMs 统一按帧初（递减前）快照判定本帧冻结/加速/减速状态，随后再独立递减三计时器，
                // 避免 50ms 边界冻结解冻与 Haste/Slow 存在半帧错位。
                bool hasted = card.HasteMs > 0;
                bool slowed = card.SlowMs > 0;
                bool frozen = card.FreezeMs > 0;

                bool statusExpired = false;
                if (card.HasteMs > 0)
                {
                    card.HasteMs = Math.Max(0, card.HasteMs - TickMs);
                    if (card.HasteMs == 0) statusExpired = true;
                }
                if (card.SlowMs > 0)
                {
                    card.SlowMs = Math.Max(0, card.SlowMs - TickMs);
                    if (card.SlowMs == 0) statusExpired = true;
                }
                if (card.FreezeMs > 0)
                {
                    card.FreezeMs = Math.Max(0, card.FreezeMs - TickMs);
                    if (card.FreezeMs == 0) statusExpired = true;
                }
                if (statusExpired)
                {
                    MarkCardStatusDirty();
                    FlushDirtyAurasIfNeeded();
                }

                if (!card.HasActiveCooldown) continue;

                var (ammoMax, cdMax) = GetCachedCardTickStats(card, owner);
                bool outOfAmmo = ammoMax > 0 && card.CurrentAmmo <= 0;

                if (frozen)
                {
                    // Bug-06：冻结与空弹药期间仅暂停自然冷却读条，严禁清零充能累计进度
                    continue;
                }

                double speed = 1.0;
                if (hasted && !slowed) speed = 2.0;
                else if (slowed && !hasted) speed = 0.5;

                if (outOfAmmo)
                {
                    // Bug-06：空弹药暂停自然冷却读条但保留已充能进度，装填弹药后立即延续进度触发
                    continue;
                }

                double rawStep = TickMs * speed;
                // 修复 P1-56：单帧推进上限与各侧有效 MinCooldownFloorMs（200..1000ms）动态对齐，避免 TurboFrenzy/海克斯(500ms) 被硬编码 1000ms 腰斩且双方互不干扰
                int sideMinFloorMs = ReferenceEquals(owner, p2) ? effectiveMinCooldownFloorP2Ms : effectiveMinCooldownFloorP1Ms;
                double minCycleCapStep = TickMs * (cdMax / (double)sideMinFloorMs);
                card.CooldownProgressMs += Math.Max(1, (int)Math.Round(Math.Min(rawStep, minCycleCapStep)));
                if (lastCooldownFireMs.TryGetValue(card, out int prevCdMs) && timeMs - prevCdMs < icdMs)
                {
                    if (card.CooldownProgressMs > cdMax) card.CooldownProgressMs = cdMax;
                    continue;
                }
                if (card.CooldownProgressMs < cdMax) continue;
                int prioRank = GetAbilityPriorityRank(ResolvePrimaryFiredAbility(card)?.Priority);
                readySink.Add((owner, opp, card, prioRank, sideIndex, null));
            }
        }

        CardInstance? FindOwnPeriodicHextechSkillCard(PlayerState side, bool forFreeze)
        {
            for (int i = 0; i < side.Skills.Count; i++)
            {
                var sk = side.Skills[i];
                if (sk == null || sk.IsDestroyed || sk.IsDisabled)
                    continue;
                if (!HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(sk.Template?.Id, out string hexId))
                    continue;
                var meta = HextechAugmentCatalog.TryGet(hexId);
                if (meta == null)
                    continue;
                if (forFreeze)
                {
                    if (meta.PeriodicFreezeIntervalMs > 0 && meta.PeriodicFreezeDurationMs > 0)
                        return sk;
                }
                else
                {
                    if (meta.PeriodicAllItemsChargeMs > 0 && meta.PeriodicChargeIntervalMs > 0)
                        return sk;
                }
            }
            return null;
        }

        void ApplyPeriodicEnvironmentalFreeze(PlayerState side)
        {
            if (side.Hand.Cards.Count == 0) return;
            var eligible = new List<CardInstance>(side.Hand.Cards.Count);
            for (int i = 0; i < side.Hand.Cards.Count; i++)
            {
                var c = side.Hand.Cards[i];
                if (!c.IsDestroyed && !c.IsDisabled && c.FreezeMs <= 0 && c.HasActiveCooldown)
                    eligible.Add(c);
            }
            if (eligible.Count == 0) return;
            var picked = eligible[rng.Next(eligible.Count)];
            var freezeSrc = FindOwnPeriodicHextechSkillCard(side, forFreeze: true);
            ApplyCardStatusDuration(side, picked, mod.PeriodicFreezeDurationMs, freezeSrc, "PercentFreezeReduction", checkRadiantAndFlying: true, CombatEventType.FreezeApplied, "TTriggerOnCardPerformedFreeze", "Freeze", static c => c.FreezeMs, static (c, v) => c.FreezeMs = v);
        }

        void TickEnraged(PlayerState p)
        {
            if (p.EnragedRemainingMs <= 0)
            {
                if (p.CombatAdd.Count > 0 && (p.CombatAdd.ContainsKey("Enraged") || p.CombatAdd.ContainsKey("EnragedDuration")))
                    SyncEnragedState(p);
                return;
            }
            p.EnragedRemainingMs = Math.Max(0, p.EnragedRemainingMs - TickMs);
            SyncEnragedState(p);
            if (p.EnragedRemainingMs == 0)
            {
                RecalculateCombatAuras();
                if (recordEvents)
                    Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.PlayerEnrageEnded, TargetPlayerId = p.PlayerId });
                DispatchEvent("TTriggerOnPlayerEnrageEnded", p, null, null, p);
            }
        }

        void TickBurn(PlayerState target)
        {
            if (target.Burn <= 0) return;
            var attacker = target == p1 ? p2 : p1;
            // P0-09：统一应用 PercentDamageReduction（含 100% 无敌 0 伤不掉盾不触发保底 1 伤）
            int reducedBurn = ApplyPlayerDamageReduction(target, target.Burn);
            int dmg = 0;
            if (reducedBurn > 0)
            {
                // 8.5：护盾对 Burn 的减免上限受 target.Shield 约束（向上取半确保满盾时与 floor(Burn/2) 一致，同时防止 1 点护盾将 100 点 Burn 减半）
                int mitigation = target.Shield > 0 ? Math.Min(target.Shield, (reducedBurn + 1) / 2) : 0;
                dmg = Math.Max(1, reducedBurn - mitigation);
            }
            if (dmg > 0 && RunBeforeDamageHook(attacker, target, null, "Burn", ref dmg) && dmg > 0)
            {
                var burnSplit = ApplyDirectDamage(target, dmg, bypassShield: false);
                if (target == p2) p1DmgTotal += dmg; else p2DmgTotal += dmg;
                if (metricsSink != null)
                    metricsSink.OnDamage(timeMs, GetPlayerSide(attacker), GetPlayerSide(target), CombatDamageKind.Burn, dmg, burnSplit.ShieldAbsorbed, burnSplit.HpDamage, isCrit: false, sourceCardId: null, triggerSourceCardId: null);

                if (recordEvents)
                    Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.BurnTick, TargetPlayerId = target.PlayerId, Value = dmg, ShieldAbsorbed = burnSplit.ShieldAbsorbed, HpDamage = burnSplit.HpDamage });
            }

            int prevBurn = target.Burn;
            int decay = Math.Max(1, (int)Math.Floor(target.Burn * (gm.BurnDecrementByAsPercentage / 100.0)));
            if (hexRuntime != null) decay = hexRuntime.AdjustBurnDecay(target, decay);
            target.Burn = Math.Max(0, target.Burn - decay);
            hexRuntime?.OnBurnTicked(target, timeMs);
            if (target.Burn != prevBurn)
            {
                MarkPlayerAttrDirty("Burn");
                FlushDirtyAurasIfNeeded();
                DispatchEvent("TTriggerOnPlayerAttributeChanged", target, null, null, target, "Burn", prevBurn, target.Burn);
            }
        }

        void TickPoison(PlayerState target)
        {
            if (target.Poison <= 0) return;
            var attacker = target == p1 ? p2 : p1;
            // P0-09：统一应用 PercentDamageReduction（100% 无敌 0 伤，减伤按比例生效）
            int dmg = ApplyPlayerDamageReduction(target, target.Poison);
            if (dmg <= 0) return;
            if (!RunBeforeDamageHook(attacker, target, null, "Poison", ref dmg) || dmg <= 0) return;
            var poisonSplit = ApplyDirectDamage(target, dmg, bypassShield: true);
            if (target == p2) p1DmgTotal += dmg; else p2DmgTotal += dmg;
            if (metricsSink != null)
                metricsSink.OnDamage(timeMs, GetPlayerSide(attacker), GetPlayerSide(target), CombatDamageKind.Poison, dmg, poisonSplit.ShieldAbsorbed, poisonSplit.HpDamage, isCrit: false, sourceCardId: null, triggerSourceCardId: null);
            if (recordEvents)
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.PoisonTick, TargetPlayerId = target.PlayerId, Value = dmg, ShieldAbsorbed = poisonSplit.ShieldAbsorbed, HpDamage = poisonSplit.HpDamage });
            FlushDirtyAurasIfNeeded();
        }

        void TickRegen(PlayerState target, bool wasAliveAtTickStart)
        {
            int regen = SafeMath.ToSafeInt(target.GetAttribute("HealthRegen"), 0, SafeMath.DefaultCombatMax);
            if (regen <= 0 || !wasAliveAtTickStart) return;
            int prevHp = target.CurrentHealth;
            var (_, visibleRestored) = ApplyHealthGain(target, regen);
            if (target.CurrentHealth != prevHp)
            {
                MarkPlayerAttrDirty("Health");
                FlushDirtyAurasIfNeeded();
                DispatchEvent("TTriggerOnPlayerAttributeChanged", target, null, null, target, "Health", prevHp, target.CurrentHealth);
            }
            if (metricsSink != null)
                metricsSink.OnDefense(timeMs, GetPlayerSide(target), CombatDefenseKind.EffectiveRegen, regen, visibleRestored, isCrit: false, sourceCardId: null, triggerSourceCardId: null);
            if (recordEvents)
                Emit(new CombatEvent { TimeMs = timeMs, Type = CombatEventType.RegenTick, TargetPlayerId = target.PlayerId, Value = regen, EffectiveHpRestored = visibleRestored });
        }

        static int GetEffectiveTempoGainIntervalMs(PlayerState side)
        {
            // 对齐官方 Base Tempo Gain Cooldown Effect：默认 2000ms，应用平摊与百分比缩减；若被 1E15 级负缩减抑制则禁用
            double baseMax = side.GetAttribute("TempoGainCooldownMax");
            if (baseMax <= 0) baseMax = 2000.0;
            double flatRed = side.GetAttribute("FlatTempoGainCooldownReduction");
            if (!double.IsFinite(flatRed) || flatRed <= -1_000_000.0)
                return int.MaxValue;
            double pctRed = Math.Clamp(side.GetAttribute("PercentTempoGainCooldownReduction"), -200.0, 100.0);
            double afterFlat = Math.Max(0.0, baseMax - flatRed);
            double effective = afterFlat * (100.0 - pctRed) / 100.0;
            if (double.IsNaN(effective) || double.IsInfinity(effective) || effective >= 1_000_000.0)
                return int.MaxValue;
            return Math.Max(100, (int)Math.Round(effective, MidpointRounding.AwayFromZero));
        }

        void TickPassiveTempo(PlayerState side, bool wasAliveAtTickStart, ref int elapsedMs)
        {
            if (!wasAliveAtTickStart || !side.IsAlive)
            {
                elapsedMs = 0;
                return;
            }
            if (tempoIntervalDirty)
            {
                cachedP1TempoIntervalMs = (!HasBaseTempoPlayerEffect(p1) && !HasTempoSystemCards(p1))
                    ? int.MaxValue
                    : GetEffectiveTempoGainIntervalMs(p1);
                cachedP2TempoIntervalMs = (!HasBaseTempoPlayerEffect(p2) && !HasTempoSystemCards(p2))
                    ? int.MaxValue
                    : GetEffectiveTempoGainIntervalMs(p2);
                tempoIntervalDirty = false;
            }
            int intervalMs = ReferenceEquals(side, p1) ? cachedP1TempoIntervalMs : cachedP2TempoIntervalMs;
            if (intervalMs == int.MaxValue)
            {
                elapsedMs = 0;
                return;
            }
            elapsedMs += TickMs;
            if (elapsedMs < intervalMs) return;
            elapsedMs -= intervalMs;
            int prevTempo = side.Tempo;
            side.ModifyAttribute("Tempo", "Add", 1);
            if (side.Tempo != prevTempo)
            {
                MarkPlayerAttrDirty("Tempo");
                FlushDirtyAurasIfNeeded();
                DispatchEvent("TTriggerOnPlayerAttributeChanged", side, null, null, side, "Tempo", prevTempo, side.Tempo);
            }
        }
    }

    /// <summary>
    /// 使用 CombatResult 中保存的模拟态 P1 将战斗期间获得的永久变更无损回写至 <paramref name="originalP1"/>。
    /// </summary>
    public static PostCombatPermanentSyncResult SyncPermanentChangesBack(CombatResult result, PlayerState originalP1)
        => SyncPermanentChangesBack(result, originalP1, syncPlayer2: false, stripSimIdPrefix: null);

    /// <summary>
    /// P0-40：使用 CombatResult 中保存的模拟态 P1 或 P2 将战斗期间获得的永久/当日/本小时变更无损回写至 <paramref name="originalPlayer"/>。
    /// 当 <paramref name="syncPlayer2"/> 为 true 时严格使用独立结果槽 <see cref="CombatResult.PostCombatPermanentSyncP2"/>（绝不触碰 P1 专槽），
    /// 且按 <paramref name="stripSimIdPrefix"/> 剥离卡牌 InstanceId、TransformedFromInstanceId 与 CombatSourceCardMap 键前缀。
    /// </summary>
    public static PostCombatPermanentSyncResult SyncPermanentChangesBack(
        CombatResult result,
        PlayerState originalPlayer,
        bool syncPlayer2,
        string? stripSimIdPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(originalPlayer);

        if (syncPlayer2)
        {
            if (result.PostCombatPermanentSyncP2?.Applied == true)
                return result.PostCombatPermanentSyncP2;

            if (result.SimPlayer2 != null)
            {
                var syncP2 = BuildPermanentSyncSummary(result.SimPlayer2, originalPlayer, applyToOriginal: true, stripSimIdPrefix);
                result.PostCombatPermanentSyncP2 = syncP2;
                return syncP2;
            }

            if (result.PostCombatPermanentSyncP2 != null)
                return result.PostCombatPermanentSyncP2;

            var emptyP2 = new PostCombatPermanentSyncResult { Applied = true };
            result.PostCombatPermanentSyncP2 = emptyP2;
            return emptyP2;
        }

        if (result.SimPlayer1 != null)
            return SyncPermanentChangesBack(result.SimPlayer1, originalPlayer, result, stripSimIdPrefix);

        if (result.PostCombatPermanentSync != null)
            return result.PostCombatPermanentSync;

        var empty = new PostCombatPermanentSyncResult { Applied = true };
        result.PostCombatPermanentSync = empty;
        return empty;
    }

    /// <summary>
    /// 将战斗中产生的永久状态变化无损回写至 <paramref name="originalP1"/>：
    /// 含未销毁源卡的 PermanentAdd/PermanentMult/Enchantment/Tier/ExtraTags/QuestProgress/CompletedQuests/TransformReplacementTemplateId、
    /// 为 P1 永久生成的非临时道具/技能，以及 P1 永久玩家属性增量（Gold/Income/HealthMax/Experience 等）。
    /// </summary>
    public static PostCombatPermanentSyncResult SyncPermanentChangesBack(
        PlayerState simP1,
        PlayerState originalP1,
        CombatResult? result = null)
        => SyncPermanentChangesBack(simP1, originalP1, result, stripSimIdPrefix: null);

    private static PostCombatPermanentSyncResult SyncPermanentChangesBack(
        PlayerState simP1,
        PlayerState originalP1,
        CombatResult? result,
        string? stripSimIdPrefix)
    {
        if (result?.PostCombatPermanentSync?.Applied == true)
            return result.PostCombatPermanentSync;

        var sync = BuildPermanentSyncSummary(simP1, originalP1, applyToOriginal: true, stripSimIdPrefix);
        if (result != null)
            result.PostCombatPermanentSync = sync;
        return sync;
    }

    private static PostCombatPermanentSyncResult BuildPermanentSyncSummary(
        PlayerState simP1,
        PlayerState originalP1,
        bool applyToOriginal,
        string? stripSimIdPrefix = null)
    {
        var sync = new PostCombatPermanentSyncResult { Applied = applyToOriginal };

        string NormalizeSimId(string? id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;
            if (!string.IsNullOrEmpty(stripSimIdPrefix)
                && id.StartsWith(stripSimIdPrefix, StringComparison.Ordinal))
            {
                return id[stripSimIdPrefix.Length..];
            }
            return id;
        }

        var origCardsById = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        foreach (var oc in originalP1.EnumerateAllOwnedCards())
        {
            if (oc.IsCombatTemporary || HextechCombatEngine.IsMirrorClonerPhantom(oc))
                continue;
            origCardsById[oc.InstanceId] = oc;
        }

        var simCardsById = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        // 修复 P1-3：支持单卡战斗内永久变形出多产物（1:N 列表），避免后产物覆写吞卡
        var simReplacementsByOrigId = new Dictionary<string, List<(CardInstance Card, bool IsStash, bool IsSkill, bool IsSocketEffect)>>(StringComparer.Ordinal);
        var simNewNonTempCards = new List<(CardInstance Card, bool IsStash, bool IsSkill, bool IsSocketEffect)>();
        // P0-05：严格按规范化后 InstanceId 去重，杜绝“永久变形 + 临时变形”组合链重复扫描出双份替换卡
        var seenSimIds = new HashSet<string>(StringComparer.Ordinal);

        void ScanSimCard(CardInstance sc, bool isStash, bool isSkill, bool isSocketEffect)
        {
            string normId = NormalizeSimId(sc.InstanceId);
            if (!seenSimIds.Add(normId)) return;
            if (sc.IsCombatTemporary || HextechCombatEngine.IsMirrorClonerPhantom(sc)) return;
            simCardsById[normId] = sc;

            if (!string.IsNullOrEmpty(sc.TransformedFromInstanceId))
            {
                string normFromId = NormalizeSimId(sc.TransformedFromInstanceId);
                if (!simReplacementsByOrigId.TryGetValue(normFromId, out var repList))
                {
                    repList = new List<(CardInstance, bool, bool, bool)>(2);
                    simReplacementsByOrigId[normFromId] = repList;
                }
                repList.Add((sc, isStash, isSkill, isSocketEffect));
                return;
            }

            bool existedInOriginal = origCardsById.ContainsKey(normId)
                || (simP1.CombatSourceCardMap != null
                    && (simP1.CombatSourceCardMap.ContainsKey(sc.InstanceId) || simP1.CombatSourceCardMap.ContainsKey(normId)));
            if (!existedInOriginal)
                simNewNonTempCards.Add((sc, isStash, isSkill, isSocketEffect));
        }

        void ScanSimList(List<CardInstance> cards, bool isStash, bool isSkill, bool isSocketEffect)
        {
            for (int i = 0; i < cards.Count; i++)
                ScanSimCard(cards[i], isStash, isSkill, isSocketEffect);
        }

        ScanSimList(simP1.Hand.Cards, isStash: false, isSkill: false, isSocketEffect: false);
        ScanSimList(simP1.Stash.Cards, isStash: true, isSkill: false, isSocketEffect: false);
        ScanSimList(simP1.Skills, isStash: false, isSkill: true, isSocketEffect: false);
        ScanSimList(simP1.SocketEffects, isStash: false, isSkill: false, isSocketEffect: true);
        if (simP1.RestoredTemporaryOriginals != null)
        {
            for (int i = 0; i < simP1.RestoredTemporaryOriginals.Count; i++)
            {
                var entry = simP1.RestoredTemporaryOriginals[i];
                ScanSimCard(entry.Card, entry.IsStash, entry.IsSkill, entry.IsSocketEffect);
            }
        }

        // 1. 回写所有源卡牌的非战斗三层变化（Permanent + Day + Hour，含单/多产物永久变形）
        foreach (var (origId, origCard) in origCardsById.ToList())
        {
            if (simReplacementsByOrigId.TryGetValue(origId, out var simReps) && simReps.Count > 0)
            {
                var firstRep = simReps[0].Card;
                var cleanFirst = ClonePermanentCardSnapshot(firstRep, NormalizeSimId(firstRep.InstanceId));
                cleanFirst.StartSlot = origCard.StartSlot;
                cleanFirst.TransformedFromInstanceId = origId;

                var allCleanReps = new List<CardInstance>(simReps.Count) { cleanFirst };
                var additionalReps = new List<CardInstance>(Math.Max(0, simReps.Count - 1));
                for (int r = 1; r < simReps.Count; r++)
                {
                    var extraRaw = simReps[r].Card;
                    var extraClean = ClonePermanentCardSnapshot(extraRaw, NormalizeSimId(extraRaw.InstanceId));
                    extraClean.TransformedFromInstanceId = origId;
                    allCleanReps.Add(extraClean);
                    additionalReps.Add(extraClean);
                }

                sync.PermanentReplacements[origId] = allCleanReps;

                var delta = new CardPermanentSyncDelta
                {
                    InstanceId = origId,
                    SourceCard = origCard,
                    TransformReplacementTemplateId = firstRep.Template.Id,
                    TransformedReplacementCard = cleanFirst,
                    AdditionalTransformedReplacements = additionalReps
                };
                sync.UpdatedCards.Add(delta);

                if (applyToOriginal)
                {
                    bool origWasInStash = originalP1.Stash.Cards.Contains(origCard);
                    origCard.TransformReplacementTemplateId = firstRep.Template.Id;
                    ReplaceCardInOriginalOwner(originalP1, origCard, cleanFirst);

                    for (int r = 1; r < simReps.Count; r++)
                    {
                        var extraClean = allCleanReps[r];
                        var (_, repStash, repSkill, repSocket) = simReps[r];
                        if (repSkill || extraClean.Template.Type == "Skill")
                        {
                            originalP1.Skills.Add(extraClean);
                        }
                        else if (repSocket)
                        {
                            originalP1.SocketEffects.Add(extraClean);
                        }
                        else if (repStash || origWasInStash)
                        {
                            if (!originalP1.Stash.TryAddAuto(extraClean))
                                originalP1.Hand.TryAddAuto(extraClean);
                        }
                        else
                        {
                            if (!originalP1.Hand.TryAddAuto(extraClean))
                                originalP1.Stash.TryAddAuto(extraClean);
                        }
                    }
                }
                continue;
            }

            if (!simCardsById.TryGetValue(origId, out var simCard))
                continue;

            var permAddChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var permMultChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var dayAddChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var dayMultChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var hourAddChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var hourMultChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var addedExtraTags = new List<string>();
            var updatedQuestProgress = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var newlyCompletedQuests = new List<string>();
            bool anyCardChange = false;
            bool attrDictMutated = false;

            static bool SyncAddLayer(
                Dictionary<string, double> simDict,
                Dictionary<string, double> origDict,
                Dictionary<string, double> deltaOut,
                bool apply)
            {
                bool changed = false;
                var keys = new HashSet<string>(origDict.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in simDict.Keys) keys.Add(k);
                foreach (var k in keys)
                {
                    double sv = simDict.GetValueOrDefault(k, 0);
                    double ov = origDict.GetValueOrDefault(k, 0);
                    if (Math.Abs(sv - ov) > 1e-9)
                    {
                        deltaOut[k] = sv - ov;
                        changed = true;
                        if (apply)
                        {
                            if (Math.Abs(sv) < 1e-9) origDict.Remove(k);
                            else origDict[k] = sv;
                        }
                    }
                }
                return changed;
            }

            static bool SyncMultLayer(
                Dictionary<string, double> simDict,
                Dictionary<string, double> origDict,
                Dictionary<string, double> deltaOut,
                bool apply)
            {
                bool changed = false;
                var keys = new HashSet<string>(origDict.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in simDict.Keys) keys.Add(k);
                foreach (var k in keys)
                {
                    double sv = simDict.GetValueOrDefault(k, 1.0);
                    double ov = origDict.GetValueOrDefault(k, 1.0);
                    if (Math.Abs(sv - ov) > 1e-9)
                    {
                        deltaOut[k] = sv;
                        changed = true;
                        if (apply)
                        {
                            if (Math.Abs(sv - 1.0) < 1e-9) origDict.Remove(k);
                            else origDict[k] = sv;
                        }
                    }
                }
                return changed;
            }

            // 1a/1b. Permanent + Day + Hour 属性字典三层同步（P0-04 + D1-P1-07 AdditiveMult，并保留 AdditiveMult 变更键供差分同步消费）
            var permAddMultChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var dayAddMultChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var hourAddMultChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            static void MergeAdditiveMultKeysIntoMultChanges(
                Dictionary<string, double> addMultChanges,
                Dictionary<string, double> simPureMult,
                Dictionary<string, double> simAddMult,
                Dictionary<string, double> multChangesOut)
            {
                if (addMultChanges.Count == 0) return;
                foreach (var k in addMultChanges.Keys)
                {
                    double effMult = simPureMult.GetValueOrDefault(k, 1.0)
                        * Math.Max(0.0, 1.0 + simAddMult.GetValueOrDefault(k, 0.0));
                    multChangesOut[k] = effMult;
                }
            }

            if (SyncAddLayer(simCard.PermanentAdd, origCard.PermanentAdd, permAddChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            if (SyncMultLayer(simCard.PermanentMult, origCard.PermanentMult, permMultChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            if (SyncAddLayer(simCard.PermanentAdditiveMult, origCard.PermanentAdditiveMult, permAddMultChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            MergeAdditiveMultKeysIntoMultChanges(permAddMultChanges, simCard.PermanentMult, simCard.PermanentAdditiveMult, permMultChanges);

            if (SyncAddLayer(simCard.DayAdd, origCard.DayAdd, dayAddChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            if (SyncMultLayer(simCard.DayMult, origCard.DayMult, dayMultChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            if (SyncAddLayer(simCard.DayAdditiveMult, origCard.DayAdditiveMult, dayAddMultChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            MergeAdditiveMultKeysIntoMultChanges(dayAddMultChanges, simCard.DayMult, simCard.DayAdditiveMult, dayMultChanges);

            if (SyncAddLayer(simCard.HourAdd, origCard.HourAdd, hourAddChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            if (SyncMultLayer(simCard.HourMult, origCard.HourMult, hourMultChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            if (SyncAddLayer(simCard.HourAdditiveMult, origCard.HourAdditiveMult, hourAddMultChanges, applyToOriginal)) { anyCardChange = true; attrDictMutated = true; }
            MergeAdditiveMultKeysIntoMultChanges(hourAddMultChanges, simCard.HourMult, simCard.HourAdditiveMult, hourMultChanges);
            if (applyToOriginal && attrDictMutated)
                origCard.MarkAttributeDirty();

            // 1c. 三层非战斗附魔（Permanent / Day / Hour，含全部 ExtraEnchantments 副槽）无损同步（P0-04 / P0-07）
            static bool EnchLayerListEquals(List<string> a, List<string> b)
            {
                if (a.Count != b.Count) return false;
                for (int i = 0; i < a.Count; i++)
                {
                    if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            bool permEnchChanged = !string.Equals(simCard.PermanentEnchantment, origCard.PermanentEnchantment, StringComparison.Ordinal)
                || !EnchLayerListEquals(simCard.PermanentExtraEnchantments, origCard.PermanentExtraEnchantments);
            bool dayEnchChanged = !string.Equals(simCard.DayEnchantment, origCard.DayEnchantment, StringComparison.Ordinal)
                || !EnchLayerListEquals(simCard.DayExtraEnchantments, origCard.DayExtraEnchantments);
            bool hourEnchChanged = !string.Equals(simCard.HourEnchantment, origCard.HourEnchantment, StringComparison.Ordinal)
                || !EnchLayerListEquals(simCard.HourExtraEnchantments, origCard.HourExtraEnchantments);
            if (permEnchChanged || dayEnchChanged || hourEnchChanged)
            {
                anyCardChange = true;
                if (applyToOriginal)
                {
                    origCard.SyncNonCombatEnchantments(
                        simCard.PermanentEnchantment,
                        simCard.DayEnchantment,
                        simCard.HourEnchantment,
                        simCard.PermanentExtraEnchantments,
                        simCard.DayExtraEnchantments,
                        simCard.HourExtraEnchantments,
                        maxSlotsHint: Math.Max(originalP1.MaxEnchantmentSlots, simP1.MaxEnchantmentSlots));
                }
            }
            else if (applyToOriginal)
            {
                // 战后回写原卡时清理战前已挂载的 UntilEndOfCombat 临时附魔，同时完整保留 HourEnchantment 与 DayEnchantment（含全部副槽）
                var expectedNonCombatEnch = origCard.HourEnchantment ?? origCard.DayEnchantment ?? origCard.PermanentEnchantment;
                if (origCard.CombatEnchantments.Count > 0
                    || !string.Equals(origCard.Enchantment, expectedNonCombatEnch, StringComparison.Ordinal))
                    origCard.RemoveEnchantment(DurationTarget.Combat);
            }

            // 1d. 永久升阶（仅比对与同步 PermanentTier）
            bool tierChanged = simCard.PermanentTier != origCard.PermanentTier;
            if (tierChanged)
            {
                anyCardChange = true;
                if (applyToOriginal)
                    origCard.SetTier(simCard.PermanentTier, isTemporary: false);
            }

            // 1e. D1-P1-02：非战斗三层正/负标签集（Permanent / Day / Hour）双向同步，避免战中永久/当日/本小时删标签丢失
            static bool SyncTagSet(HashSet<string> simSet, HashSet<string> origSet, List<string>? addedOut, bool apply)
            {
                bool changed = false;
                foreach (var tag in simSet)
                {
                    if (!origSet.Contains(tag))
                    {
                        addedOut?.Add(tag);
                        changed = true;
                    }
                }
                if (!changed)
                {
                    foreach (var tag in origSet)
                    {
                        if (!simSet.Contains(tag))
                        {
                            changed = true;
                            break;
                        }
                    }
                }
                if (changed && apply)
                {
                    origSet.Clear();
                    foreach (var tag in simSet)
                        origSet.Add(tag);
                }
                return changed;
            }

            bool tagsMutated = false;
            if (SyncTagSet(simCard.ExtraTags, origCard.ExtraTags, addedExtraTags, applyToOriginal)) { anyCardChange = true; tagsMutated = true; }
            if (SyncTagSet(simCard.PermanentRemovedTags, origCard.PermanentRemovedTags, null, applyToOriginal)) { anyCardChange = true; tagsMutated = true; }
            if (SyncTagSet(simCard.DayTags, origCard.DayTags, null, applyToOriginal)) { anyCardChange = true; tagsMutated = true; }
            if (SyncTagSet(simCard.DayRemovedTags, origCard.DayRemovedTags, null, applyToOriginal)) { anyCardChange = true; tagsMutated = true; }
            if (SyncTagSet(simCard.HourTags, origCard.HourTags, null, applyToOriginal)) { anyCardChange = true; tagsMutated = true; }
            if (SyncTagSet(simCard.HourRemovedTags, origCard.HourRemovedTags, null, applyToOriginal)) { anyCardChange = true; tagsMutated = true; }
            if (applyToOriginal && tagsMutated)
                origCard.MarkAttributeDirty();

            // 1f. QuestProgress & CompletedQuests
            foreach (var (qk, qv) in simCard.QuestProgress)
            {
                double ov = origCard.QuestProgress.GetValueOrDefault(qk, 0);
                if (Math.Abs(qv - ov) > 1e-9)
                {
                    updatedQuestProgress[qk] = qv;
                    anyCardChange = true;
                    if (applyToOriginal)
                        origCard.QuestProgress[qk] = qv;
                }
            }
            bool questCompletedChanged = false;
            foreach (var cq in simCard.CompletedQuests)
            {
                if (!origCard.CompletedQuests.Contains(cq))
                {
                    newlyCompletedQuests.Add(cq);
                    anyCardChange = true;
                    questCompletedChanged = true;
                    if (applyToOriginal)
                        origCard.CompletedQuests.Add(cq);
                }
            }
            if (applyToOriginal && questCompletedChanged)
                origCard.RebuildTierAndEnchantmentData();

            if (applyToOriginal && anyCardChange)
                origCard.RefillAmmoToMax();

            // 1g. TransformReplacementTemplateId
            string? newTransformTemplateId = null;
            if (!string.IsNullOrEmpty(simCard.TransformReplacementTemplateId) &&
                !string.Equals(simCard.TransformReplacementTemplateId, origCard.TransformReplacementTemplateId, StringComparison.Ordinal))
            {
                anyCardChange = true;
                newTransformTemplateId = simCard.TransformReplacementTemplateId;
                if (applyToOriginal)
                    origCard.TransformReplacementTemplateId = simCard.TransformReplacementTemplateId;
            }

            if (anyCardChange)
            {
                sync.UpdatedCards.Add(new CardPermanentSyncDelta
                {
                    InstanceId = origId,
                    SourceCard = origCard,
                    PermanentAddChanges = permAddChanges,
                    PermanentMultChanges = permMultChanges,
                    DayAddChanges = dayAddChanges,
                    DayMultChanges = dayMultChanges,
                    HourAddChanges = hourAddChanges,
                    HourMultChanges = hourMultChanges,
                    EnchantmentChanged = permEnchChanged,
                    NewEnchantment = permEnchChanged ? simCard.PermanentEnchantment : null,
                    DayEnchantmentChanged = dayEnchChanged,
                    NewDayEnchantment = dayEnchChanged ? simCard.DayEnchantment : null,
                    HourEnchantmentChanged = hourEnchChanged,
                    NewHourEnchantment = hourEnchChanged ? simCard.HourEnchantment : null,
                    TierChanged = tierChanged,
                    NewTier = tierChanged ? simCard.PermanentTier : null,
                    AddedExtraTags = addedExtraTags,
                    UpdatedQuestProgress = updatedQuestProgress,
                    NewlyCompletedQuests = newlyCompletedQuests,
                    TransformReplacementTemplateId = newTransformTemplateId
                });
            }
        }

        // 2. 同步为当前玩家侧永久生成的非临时道具/技能
        foreach (var (sc, isStash, isSkill, isSocketEffect) in simNewNonTempCards)
        {
            var cleanCard = ClonePermanentCardSnapshot(sc, NormalizeSimId(sc.InstanceId));
            sync.SpawnedCards.Add(cleanCard);
            if (!applyToOriginal) continue;

            if (isSkill || cleanCard.Template.Type == "Skill")
            {
                originalP1.Skills.Add(cleanCard);
            }
            else if (isSocketEffect)
            {
                originalP1.SocketEffects.Add(cleanCard);
            }
            else if (!isStash)
            {
                if (!originalP1.Hand.TryAddAuto(cleanCard))
                    originalP1.Stash.TryAddAuto(cleanCard);
            }
            else
            {
                // 修复 P1-3：在 Stash 产生的非临时衍生卡优先回写至 Stash，再兜底 Hand
                if (!originalP1.Stash.TryAddAuto(cleanCard))
                    originalP1.Hand.TryAddAuto(cleanCard);
            }
        }

        // 3. 同步 P1 永久玩家属性增量（修复 P0-03：改为显式跨战持久化属性白名单，防止临时 Regen 与战末 Enraged/EnragedDuration 泄漏）
        int prevOrigHealthMax = originalP1.HealthMax;
        bool origHealthMaxTouched = false;

        var baselineAttrs = simP1.CombatSourcePlayerAttributes ?? originalP1.Attributes;
        var playerAttrKeys = new HashSet<string>(simP1.Attributes.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in baselineAttrs.Keys) playerAttrKeys.Add(k);

        foreach (var k in playerAttrKeys)
        {
            if (!IsCrossCombatPersistentPlayerAttribute(k)) continue;
            double simVal = simP1.Attributes.GetValueOrDefault(k, 0);
            double baseVal = baselineAttrs.GetValueOrDefault(k, 0);
            double diff = simVal - baseVal;
            if (Math.Abs(diff) <= 1e-9) continue;

            sync.PlayerAttributeDeltas[k] = diff;
            if (!applyToOriginal) continue;

            double prevOrig = originalP1.Attributes.GetValueOrDefault(k, 0);
            double nextOrig = prevOrig + diff;
            if (k.Equals("Gold", StringComparison.OrdinalIgnoreCase)
                || k.Equals("Experience", StringComparison.OrdinalIgnoreCase)
                || k.Equals("Prestige", StringComparison.OrdinalIgnoreCase))
            {
                nextOrig = Math.Max(0, nextOrig);
            }
            else if (k.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
            {
                nextOrig = Math.Max(1, nextOrig);
                origHealthMaxTouched = true;
            }

            originalP1.Attributes[k] = nextOrig;
        }

        // 3b. P0-04：同步 P1 玩家层 Day / Hour 非瞬态属性（Add / AdditiveMult / PureMult）
        void SyncPlayerTimedLayer(
            Dictionary<string, double> simAdd,
            Dictionary<string, double> baseAdd,
            Dictionary<string, double> origAdd,
            Dictionary<string, double> outAddDeltas,
            Dictionary<string, double> simAddMult,
            Dictionary<string, double> baseAddMult,
            Dictionary<string, double> origAddMult,
            Dictionary<string, double> outAddMultDeltas,
            Action<string, double> setOrigAddMult,
            HashSet<string> simPureKeys,
            Func<string, double> getSimPure,
            Dictionary<string, double> basePure,
            Func<string, double> getOrigPure,
            Dictionary<string, double> outPureChanges,
            Action<string, double> setOrigPure)
        {
            var addKeys = new HashSet<string>(simAdd.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in baseAdd.Keys) addKeys.Add(k);
            foreach (var k in addKeys)
            {
                if (IsTransientCombatPlayerPool(k)) continue;
                double diff = simAdd.GetValueOrDefault(k, 0) - baseAdd.GetValueOrDefault(k, 0);
                if (Math.Abs(diff) <= 1e-9) continue;
                outAddDeltas[k] = diff;
                if (applyToOriginal)
                {
                    double next = origAdd.GetValueOrDefault(k, 0) + diff;
                    if (Math.Abs(next) < 1e-9) origAdd.Remove(k);
                    else origAdd[k] = next;
                    if (k.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
                        origHealthMaxTouched = true;
                }
            }

            var addMultKeys = new HashSet<string>(simAddMult.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in baseAddMult.Keys) addMultKeys.Add(k);
            foreach (var k in addMultKeys)
            {
                if (IsTransientCombatPlayerPool(k)) continue;
                double diff = simAddMult.GetValueOrDefault(k, 0) - baseAddMult.GetValueOrDefault(k, 0);
                if (Math.Abs(diff) <= 1e-9) continue;
                outAddMultDeltas[k] = diff;
                if (applyToOriginal)
                {
                    setOrigAddMult(k, origAddMult.GetValueOrDefault(k, 0) + diff);
                    if (k.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
                        origHealthMaxTouched = true;
                }
            }

            var pureKeys = new HashSet<string>(simPureKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in basePure.Keys) pureKeys.Add(k);
            foreach (var k in pureKeys)
            {
                if (IsTransientCombatPlayerPool(k)) continue;
                double sv = getSimPure(k);
                double bv = basePure.GetValueOrDefault(k, 1.0);
                if (Math.Abs(sv - bv) <= 1e-9) continue;
                double ratio = Math.Abs(bv) > 1e-9 ? sv / bv : sv;
                outPureChanges[k] = sv;
                if (applyToOriginal)
                {
                    setOrigPure(k, getOrigPure(k) * ratio);
                    if (k.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
                        origHealthMaxTouched = true;
                }
            }
        }

        SyncPlayerTimedLayer(
            simP1.DayAdd,
            simP1.CombatSourceDayAdd ?? originalP1.DayAdd,
            originalP1.DayAdd,
            sync.PlayerDayAddDeltas,
            simP1.DayAdditiveMult,
            simP1.CombatSourceDayAdditiveMult ?? originalP1.DayAdditiveMult,
            originalP1.DayAdditiveMult,
            sync.PlayerDayAdditiveMultDeltas,
            originalP1.SetDayAdditiveMult,
            simP1.GetAllDayPureMultKeys(),
            simP1.GetDayPureMult,
            simP1.CombatSourceDayPureMult ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            originalP1.GetDayPureMult,
            sync.PlayerDayPureMultChanges,
            originalP1.SetDayPureMult);

        SyncPlayerTimedLayer(
            simP1.HourAdd,
            simP1.CombatSourceHourAdd ?? originalP1.HourAdd,
            originalP1.HourAdd,
            sync.PlayerHourAddDeltas,
            simP1.HourAdditiveMult,
            simP1.CombatSourceHourAdditiveMult ?? originalP1.HourAdditiveMult,
            originalP1.HourAdditiveMult,
            sync.PlayerHourAdditiveMultDeltas,
            originalP1.SetHourAdditiveMult,
            simP1.GetAllHourPureMultKeys(),
            simP1.GetHourPureMult,
            simP1.CombatSourceHourPureMult ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            originalP1.GetHourPureMult,
            sync.PlayerHourPureMultChanges,
            originalP1.SetHourPureMult);

        if (applyToOriginal && origHealthMaxTouched)
        {
            int nextOrigHealthMax = originalP1.HealthMax;
            int maxDiff = nextOrigHealthMax - prevOrigHealthMax;
            if (maxDiff > 0)
                originalP1.CurrentHealth = Math.Min(nextOrigHealthMax, SafeMath.SaturatingAddInt(originalP1.CurrentHealth, maxDiff, 0, nextOrigHealthMax));
            else
                originalP1.CurrentHealth = Math.Min(originalP1.CurrentHealth, nextOrigHealthMax);
        }

        // D1-P2-05：同步战中变动的 ExclusionSet（排除池）回原玩家状态
        if (applyToOriginal && simP1.ExclusionSet.Count != originalP1.ExclusionSet.Count || (applyToOriginal && !simP1.ExclusionSet.SetEquals(originalP1.ExclusionSet)))
        {
            originalP1.ExclusionSet.Clear();
            foreach (var exId in simP1.ExclusionSet)
                originalP1.ExclusionSet.Add(exId);
        }

        return sync;
    }

    private static CardInstance ClonePermanentCardSnapshot(CardInstance src, string? instanceIdOverride = null)
        => src.CloneNonCombatState(string.IsNullOrEmpty(instanceIdOverride) ? src.InstanceId : instanceIdOverride);

    private static void ReplaceCardInOriginalOwner(PlayerState owner, CardInstance oldCard, CardInstance replacement)
    {
        if (owner.Hand.Cards.Contains(oldCard))
        {
            owner.Hand.TryReplaceCards(oldCard, [replacement], owner.Stash, out _, out _);
        }
        else if (owner.Stash.Cards.Contains(oldCard))
        {
            owner.Stash.TryReplaceCards(oldCard, [replacement], owner.Hand, out _, out _);
        }
        else
        {
            int sIdx = owner.Skills.IndexOf(oldCard);
            if (sIdx >= 0) { owner.Skills[sIdx] = replacement; return; }
            int seIdx = owner.SocketEffects.IndexOf(oldCard);
            if (seIdx >= 0) owner.SocketEffects[seIdx] = replacement;
        }
    }

    private static bool IsTransientCombatPlayerPool(string key)
        => key.Equals("Health", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Shield", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Burn", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Poison", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Rage", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Tempo", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Enraged", StringComparison.OrdinalIgnoreCase)
        || key.Equals("EnragedDuration", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 跨战允许回写至局外 PlayerState.Attributes 的显式持久属性白名单（修复 P0-03）：
    /// 临时 HealthRegen 已隔离于 CombatAdd，此处仅在明确 Duration==null 写入 simP1.Attributes 时才产生 HealthRegen 永久差量；
    /// Enraged / EnragedDuration 等战内瞬态属性被彻底拒之门外。
    /// </summary>
    private static bool IsCrossCombatPersistentPlayerAttribute(string key)
        => key.Equals("Gold", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Income", StringComparison.OrdinalIgnoreCase)
        || key.Equals("HealthMax", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Experience", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Prestige", StringComparison.OrdinalIgnoreCase)
        || key.Equals("HealthRegen", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase);

    private static bool IsCardFlying(CardInstance card)
        => card.IsFlying || card.GetAttribute("Flying") > 0 || card.HasTag("Flying");

    private static int GetCardCooldownMaxMs(CardInstance card)
    {
        double effCd = card.EffectiveCooldownMs;
        return (double.IsNaN(effCd) || double.IsInfinity(effCd))
            ? 1000
            : Math.Max(1000, (int)Math.Round(effCd));
    }

    private static AbilityDefinition? ResolvePrimaryFiredAbility(CardInstance card)
    {
        // 在所有 TTriggerOnCardFired 能力中选取最高优先级（PriorityRank 最小），同优先级保留首个声明（修复全库 69 张首条非最高优先级开火卡）
        AbilityDefinition? best = null;
        int bestRank = int.MaxValue;
        for (int a = 0; a < card.ActiveAbilities.Count; a++)
        {
            var candAb = card.ActiveAbilities[a];
            if (candAb.Trigger != null && AbilityHasTriggerType(candAb.Trigger, "TTriggerOnCardFired"))
            {
                int rank = GetAbilityPriorityRank(candAb.Priority);
                if (rank < bestRank)
                {
                    bestRank = rank;
                    best = candAb;
                    if (bestRank == 0) break;
                }
            }
        }
        return best ?? card.ActiveAbilities.FirstOrDefault();
    }

    private static bool AbilityHasTriggerType(RuleNode trigger, string targetType)
    {
        if (string.Equals(trigger.Type, targetType, StringComparison.Ordinal))
            return true;
        if (trigger.Type == "TTriggerOr" && trigger.Triggers != null)
        {
            for (int i = 0; i < trigger.Triggers.Count; i++)
            {
                if (AbilityHasTriggerType(trigger.Triggers[i], targetType))
                    return true;
            }
        }
        return false;
    }

    private static Dictionary<string, List<IndexedAbility>> BuildSideTriggerIndex(PlayerState owner)
    {
        var index = new Dictionary<string, List<IndexedAbility>>(StringComparer.Ordinal);
        HashSet<string>? seenTypes = null;

        void AddTriggerIndexEntry(string triggerType, CardInstance card, AbilityDefinition ab, TriggerZoneRank zoneRank, int zoneOrder, int activeOrder)
        {
            if (RuleExecutionContext.HasUnknownRuleTypeObserver && !AbilityExecutor.IsKnownTriggerType(triggerType))
                RuleExecutionContext.NotifyUnknownRuleType(null, "TTrigger", triggerType);
            if (!index.TryGetValue(triggerType, out var list))
            {
                list = new List<IndexedAbility>(4);
                index[triggerType] = list;
            }
            list.Add(new IndexedAbility(card, ab, (byte)zoneRank, zoneOrder, activeOrder));
        }

        void IndexList(List<CardInstance> cards, TriggerZoneRank zoneRank, bool useListIndexOrder)
        {
            for (int c = 0; c < cards.Count; c++)
            {
                var card = cards[c];
                int zoneOrder = useListIndexOrder
                    ? c
                    : (card.StartSlot >= 0 ? card.StartSlot : int.MaxValue);
                for (int a = 0; a < card.ActiveAbilities.Count; a++)
                {
                    var ab = card.ActiveAbilities[a];
                    if (ab.Trigger == null || ab.ActiveIn == "StashOnly") continue;
                    if (string.Equals(ab.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase)) continue;

                    if (ab.Trigger.Type != "TTriggerOr")
                    {
                        if (!string.IsNullOrEmpty(ab.Trigger.Type))
                            AddTriggerIndexEntry(ab.Trigger.Type, card, ab, zoneRank, zoneOrder, a);
                        continue;
                    }

                    seenTypes ??= new HashSet<string>(StringComparer.Ordinal);
                    seenTypes.Clear();
                    CollectTriggerTypes(ab.Trigger, seenTypes);
                    foreach (var triggerType in seenTypes)
                        AddTriggerIndexEntry(triggerType, card, ab, zoneRank, zoneOrder, a);
                }
            }
        }

        void IndexStashList(List<CardInstance> stashCards)
        {
            // 修复 P1-20：为 Stash 中带有 HandAndStash / StashOnly 且非 OutOfCombatOnly 的被动触发建立独立战斗索引
            // （严格排除 TTriggerOnCardFired，且绝不动 AuraEngine 战中跳过背包位置光环的隔离边界）
            for (int c = 0; c < stashCards.Count; c++)
            {
                var card = stashCards[c];
                int zoneOrder = card.StartSlot >= 0 ? card.StartSlot : int.MaxValue;
                for (int a = 0; a < card.ActiveAbilities.Count; a++)
                {
                    var ab = card.ActiveAbilities[a];
                    if (ab.Trigger == null) continue;
                    if (string.Equals(ab.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(ab.ActiveIn, "HandAndStash", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(ab.ActiveIn, "StashOnly", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ab.Trigger.Type != "TTriggerOr")
                    {
                        if (!string.IsNullOrEmpty(ab.Trigger.Type)
                            && !string.Equals(ab.Trigger.Type, "TTriggerOnCardFired", StringComparison.Ordinal))
                        {
                            AddTriggerIndexEntry(ab.Trigger.Type, card, ab, TriggerZoneRank.Stash, zoneOrder, a);
                        }
                        continue;
                    }

                    seenTypes ??= new HashSet<string>(StringComparer.Ordinal);
                    seenTypes.Clear();
                    CollectTriggerTypes(ab.Trigger, seenTypes);
                    foreach (var triggerType in seenTypes)
                    {
                        if (string.Equals(triggerType, "TTriggerOnCardFired", StringComparison.Ordinal))
                            continue;
                        AddTriggerIndexEntry(triggerType, card, ab, TriggerZoneRank.Stash, zoneOrder, a);
                    }
                }
            }
        }

        IndexList(owner.PlayerEffects, TriggerZoneRank.PlayerEffect, useListIndexOrder: true);
        IndexList(owner.Hand.Cards, TriggerZoneRank.Hand, useListIndexOrder: false);
        IndexList(owner.Skills, TriggerZoneRank.Skill, useListIndexOrder: true);
        IndexList(owner.SocketEffects, TriggerZoneRank.SocketEffect, useListIndexOrder: false);
        IndexStashList(owner.Stash.Cards);

        foreach (var list in index.Values)
        {
            if (list.Count > 1)
            {
                // 侧内稳定排序：PriorityRank -> ZoneRank -> ZoneOrder -> InstanceId -> ActiveOrder
                list.Sort(static (a, b) =>
                {
                    int prioCmp = GetAbilityPriorityRank(a.Ability.Priority).CompareTo(GetAbilityPriorityRank(b.Ability.Priority));
                    if (prioCmp != 0) return prioCmp;
                    int zoneCmp = a.ZoneRank.CompareTo(b.ZoneRank);
                    if (zoneCmp != 0) return zoneCmp;
                    int orderCmp = a.ZoneOrder.CompareTo(b.ZoneOrder);
                    if (orderCmp != 0) return orderCmp;
                    int instCmp = string.CompareOrdinal(a.Card.InstanceId, b.Card.InstanceId);
                    if (instCmp != 0) return instCmp;
                    return a.ActiveOrder.CompareTo(b.ActiveOrder);
                });
            }
        }
        return index;
    }

    private static List<IndexedAbility>? LookupAttrSubIndex(Dictionary<string, List<IndexedAbility>>? subIndex, string attrChanged)
    {
        if (subIndex == null) return null;
        if (subIndex.TryGetValue(attrChanged, out var exact)) return exact;
        return subIndex.TryGetValue(string.Empty, out var wildcard) ? wildcard : null;
    }

    private static Dictionary<string, List<IndexedAbility>>? BuildAttrSubIndex(
        Dictionary<string, List<IndexedAbility>> trigIndex,
        string triggerType,
        bool isPlayer)
    {
        if (!trigIndex.TryGetValue(triggerType, out var allList) || allList.Count == 0)
            return null;

        var subIndex = new Dictionary<string, List<IndexedAbility>>(StringComparer.OrdinalIgnoreCase);
        List<IndexedAbility>? wildcards = null;
        HashSet<string>? attrNames = null;

        void CollectAttrFilters(RuleNode? node, ref bool isWildcard, ref HashSet<string>? names)
        {
            if (node == null || isWildcard) return;
            if (node.Type == "TTriggerOr")
            {
                if (node.Triggers != null)
                {
                    for (int k = 0; k < node.Triggers.Count; k++)
                        CollectAttrFilters(node.Triggers[k], ref isWildcard, ref names);
                }
                return;
            }
            if (!string.Equals(node.Type, triggerType, StringComparison.Ordinal))
                return;
            var filter = node.ResolveAttributeChangedFilter(isPlayer);
            if (string.IsNullOrEmpty(filter))
            {
                isWildcard = true;
                return;
            }
            names ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            names.Add(filter);
        }

        // 先按源列表顺序（已稳定排序）分桶
        for (int i = 0; i < allList.Count; i++)
        {
            var entry = allList[i];
            bool isWild = false;
            attrNames?.Clear();
            CollectAttrFilters(entry.Ability.Trigger, ref isWild, ref attrNames);
            if (isWild || attrNames == null || attrNames.Count == 0)
            {
                wildcards ??= new List<IndexedAbility>(2);
                wildcards.Add(entry);
            }
            else
            {
                foreach (var attr in attrNames)
                {
                    if (!subIndex.TryGetValue(attr, out var bucket))
                    {
                        bucket = new List<IndexedAbility>(4);
                        subIndex[attr] = bucket;
                    }
                    bucket.Add(entry);
                }
            }
        }

        if (wildcards is { Count: > 0 })
        {
            // 将通配符监听并入每个具名桶并保持与原列表完全一致的侧内稳定排序
            foreach (var bucket in subIndex.Values)
            {
                bucket.AddRange(wildcards);
                bucket.Sort(static (a, b) =>
                {
                    int prioCmp = GetAbilityPriorityRank(a.Ability.Priority).CompareTo(GetAbilityPriorityRank(b.Ability.Priority));
                    if (prioCmp != 0) return prioCmp;
                    int zoneCmp = a.ZoneRank.CompareTo(b.ZoneRank);
                    if (zoneCmp != 0) return zoneCmp;
                    int orderCmp = a.ZoneOrder.CompareTo(b.ZoneOrder);
                    if (orderCmp != 0) return orderCmp;
                    int instCmp = string.CompareOrdinal(a.Card.InstanceId, b.Card.InstanceId);
                    if (instCmp != 0) return instCmp;
                    return a.ActiveOrder.CompareTo(b.ActiveOrder);
                });
            }
            subIndex[string.Empty] = wildcards;
        }

        return subIndex;
    }

    private static int GetAbilityPriorityRank(string? priority) => priority switch
    {
        "Immediate" => 0,
        "Highest" => 1,
        "High" => 2,
        "Medium" => 3,
        "Low" => 4,
        "Lowest" => 5,
        _ => 3
    };

    private const string BaseTempoGainCooldownEffectId = "e8478722-1851-4b05-9749-1480352ff710";

    /// <summary>
    /// P2-47：基于本局随机种子与当前帧号生成确定性破平位，消除同步 PvP 同帧就绪时固定 P1 先手的系统偏置。
    /// </summary>
    internal static bool IsP1FirstForTick(int combatSeed, int tickTimeMs)
    {
        uint h = unchecked((uint)combatSeed * 2654435761u ^ (uint)(tickTimeMs / TickMs) * 2246822519u);
        h ^= h >> 16;
        h = unchecked(h * 0x7feb352du);
        h ^= h >> 15;
        h = unchecked(h * 0x846ca68bu);
        h ^= h >> 16;
        return (h & 1u) == 0u;
    }

    private static bool HasBaseTempoPlayerEffect(PlayerState side)
    {
        for (int i = 0; i < side.PlayerEffects.Count; i++)
        {
            if (string.Equals(side.PlayerEffects[i].Template.Id, BaseTempoGainCooldownEffectId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureCombatBasePlayerEffect(GameDataRepository repo, PlayerState side)
    {
        const string BaseRageEffectId = "4472da8a-26a3-4e10-bd9a-e93c2e22f19c";
        const string EnragePortraitUpdateId = "d2ba43c2-0ba9-4299-b737-7594caa507ea";
        const string ReagentsTransformedEffectId = "142058d9-40fc-4666-b066-b3ab38c68e8a";
        const string GoldGainedEffectId = "f74011cc-0f8b-462e-bc96-3a314afaa2af";

        var protos = RepoBasePlayerEffectsCache.GetValue(repo, static r =>
        {
            static CardInstance? BuildProto(GameDataRepository repoArg, string id)
            {
                var tpl = repoArg.GetCard(id);
                return tpl != null ? new CardInstance(tpl, instanceId: id) : null;
            }
            return new BasePlayerEffectPrototypes
            {
                BaseRage = BuildProto(r, BaseRageEffectId),
                EnragePortrait = BuildProto(r, EnragePortraitUpdateId),
                BaseTempo = BuildProto(r, BaseTempoGainCooldownEffectId),
                ReagentsTransformed = BuildProto(r, ReagentsTransformedEffectId),
                GoldGained = BuildProto(r, GoldGainedEffectId)
            };
        });

        static void EnsurePlayerEffect(PlayerState s, CardInstance? proto, string effectId)
        {
            if (proto == null) return;
            for (int i = 0; i < s.Skills.Count; i++)
            {
                if (string.Equals(s.Skills[i].Template.Id, effectId, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            for (int i = 0; i < s.PlayerEffects.Count; i++)
            {
                if (string.Equals(s.PlayerEffects[i].Template.Id, effectId, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            var clone = proto.CloneForCombatInternal(resetImmediately: true);
            clone.CombatSourceCard = null;
            clone.ReassignInstanceId($"sys_pe_{s.PlayerId}_{effectId}");
            s.PlayerEffects.Add(clone);
        }

        EnsurePlayerEffect(side, protos.BaseRage, BaseRageEffectId);
        // P0-11：自动挂载官方 Enrage portrait update（TTriggerOnPlayerEnraged -> PortraitNext / EnrageEnded -> PortraitReset）
        EnsurePlayerEffect(side, protos.EnragePortrait, EnragePortraitUpdateId);
        // P2-46：自动挂载官方 Base Tempo Gain Cooldown Effect，由 AuraEngine 数据驱动无 Tempo 卡时的被动获能抑制
        EnsurePlayerEffect(side, protos.BaseTempo, BaseTempoGainCooldownEffectId);
        // Wave183：自动去重挂载官方 WorksIn=Anywhere [PlayerAttributes] 战中持久追踪器（Reagents Transformed -> Custom_9；Gold Gained -> Custom_3），
        // 保证战中病毒变形己方原料或战中获金时当场触发光环重算并通过 SyncPermanentChangesBack 干净回传增量，且与局外注入严格去重零双计。
        EnsurePlayerEffect(side, protos.ReagentsTransformed, ReagentsTransformedEffectId);
        EnsurePlayerEffect(side, protos.GoldGained, GoldGainedEffectId);
    }

    private static bool HasHasteLatchClearAbility(CardInstance card)
    {
        for (int i = 0; i < card.ActiveAbilities.Count; i++)
        {
            var ab = card.ActiveAbilities[i];
            if (ab.Trigger?.Type == "TTriggerOnCardPerformedHaste"
                && ab.Action?.Type == "TActionCardModifyAttribute"
                && string.Equals(ab.Action.AttributeType, "Custom_8", StringComparison.OrdinalIgnoreCase)
                && string.Equals(ab.Action.Operation, "Multiply", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSelfArmedHasteLatchReaction(CardInstance card, AbilityDefinition ab)
    {
        if (ab.Trigger?.Type != "TTriggerOnCardAttributeChanged"
            || !string.Equals(ab.Trigger.AttributeChanged, "Haste", StringComparison.OrdinalIgnoreCase)
            || ab.Prerequisites == null
            || !HasHasteLatchClearAbility(card))
        {
            return false;
        }
        for (int i = 0; i < ab.Prerequisites.Count; i++)
        {
            if (NodeReferencesSelfCustom8(ab.Prerequisites[i]))
                return true;
        }
        return false;
    }

    private static bool NodeReferencesSelfCustom8(RuleNode? node)
    {
        if (node == null) return false;
        if (string.Equals(node.Attribute, "Custom_8", StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.AttributeType, "Custom_8", StringComparison.OrdinalIgnoreCase))
            return true;
        if (NodeReferencesSelfCustom8(node.Subject)) return true;
        var singleCond = node.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        if (NodeReferencesSelfCustom8(singleCond)) return true;
        foreach (var sub in node.GetConditionList(GameDatabaseLoader.JsonOptions))
        {
            if (NodeReferencesSelfCustom8(sub)) return true;
        }
        return false;
    }

    /// <summary>
    /// 方案 2-B：识别纯数值成长动作（显式排除内部状态机 Custom_* 属性）。
    /// 非 Immediate 纯数值成长被动入次帧队列（+50ms），出队时免 250ms ICD 节流并受 MaxTickStatGainExecs 预算上限保护。
    /// </summary>
    private static bool IsPureStatGainAbility(AbilityDefinition ab)
        => IsPureStatGainAction(ab.Action, depth: 0);

    private static bool IsPureStatGainAction(RuleNode? action, int depth)
    {
        if (action == null || depth > 2) return false;
        if (string.Equals(action.Type, "TActionAnd", StringComparison.Ordinal))
        {
            var subs = action.Actions;
            if (subs == null || subs.Count == 0) return false;
            for (int i = 0; i < subs.Count; i++)
            {
                if (!IsPureStatGainAction(subs[i], depth + 1)) return false;
            }
            return true;
        }
        if (string.Equals(action.Type, "TActionPlayerModifyAttribute", StringComparison.Ordinal))
        {
            return string.Equals(action.AttributeType, "HealthMax", StringComparison.OrdinalIgnoreCase)
                && string.Equals(action.Operation, "Add", StringComparison.OrdinalIgnoreCase);
        }
        if (!string.Equals(action.Type, "TActionCardModifyAttribute", StringComparison.Ordinal))
            return false;
        string? attr = action.AttributeType;
        if (string.IsNullOrEmpty(attr)) return false;
        // 排除扣减敌方冷却/清零减速冻结等非成长性属性修改（如 Atomic Clock / Base Rage Effect）
        if (string.Equals(action.Target?.TargetSection, "OpponentHand", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(action.Operation, "Multiply", StringComparison.OrdinalIgnoreCase) && attr is "Slow" or "Freeze")
            return false;

        return attr is "DamageAmount" or "ShieldApplyAmount" or "BurnApplyAmount" or "PoisonApplyAmount"
            or "HealAmount" or "RegenApplyAmount" or "CritChance" or "DamageCrit" or "HealCrit"
            or "ShieldCrit" or "BurnCrit" or "PoisonCrit" or "RegenCrit" or "Multicast"
            or "FlatCooldownReduction" or "PercentCooldownReduction" or "SellPrice" or "BuyPrice"
            or "Lifesteal" or "AmmoMax";
    }

    private static bool EvaluateQueuedPrerequisites(CardInstance card, List<RuleNode>? prerequisites, RuleExecutionContext ctx)
    {
        if (prerequisites == null || prerequisites.Count == 0) return true;
        for (int i = 0; i < prerequisites.Count; i++)
        {
            var prereq = prerequisites[i];
            if (ShouldSkipQueuedSelfCustomPrereq(card, prereq))
                continue;
            if (!ValueAndConditionEvaluator.EvaluatePrerequisite(prereq, ctx))
                return false;
        }
        return true;
    }

    private static bool ShouldSkipQueuedSelfCustomPrereq(CardInstance card, RuleNode prereq)
    {
        if (!TryExtractSingleSelfCustomAttr(prereq, out var customAttr))
            return false;
        return CardHasImmediateSelfCustomModifier(card, customAttr);
    }

    private static bool TryExtractSingleSelfCustomAttr(RuleNode node, out string customAttr)
    {
        customAttr = string.Empty;
        if (!string.Equals(node.Type, "TPrerequisiteCardCount", StringComparison.Ordinal))
            return false;
        if (node.Subject == null || !string.Equals(node.Subject.Type, "TTargetCardSelf", StringComparison.Ordinal))
            return false;
        var cond = node.Subject.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        if (cond == null || !string.Equals(cond.Type, "TCardConditionalAttribute", StringComparison.Ordinal))
            return false;
        if (string.IsNullOrEmpty(cond.Attribute) || !CardInstance.IsCustomParamAttribute(cond.Attribute))
            return false;
        customAttr = cond.Attribute;
        return true;
    }

    private static bool CardHasImmediateSelfCustomModifier(CardInstance card, string customAttr)
    {
        for (int i = 0; i < card.ActiveAbilities.Count; i++)
        {
            var ab = card.ActiveAbilities[i];
            var act = ab.Action;
            if (act == null) continue;
            if (!string.Equals(act.Type, "TActionCardModifyAttribute", StringComparison.Ordinal)) continue;
            if (!string.Equals(act.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal)) continue;
            if (!string.Equals(act.AttributeType, customAttr, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(ab.Priority, "Immediate", StringComparison.OrdinalIgnoreCase)
                || (ab.InternalName != null && ab.InternalName.Contains("Counter", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    // 注：旧版 IsSelfCounterIncrementAbility / IsEndOfEventCounterLimiter / NodeChecksUpperBoundOnAttr
    // 已统一收口至 BazaarCore.Engine.SelfCounterAbilityClassifier，消除局外/战斗两套规则分叉。

    private static void CollectTriggerTypes(RuleNode trigger, HashSet<string> types)
    {
        if (trigger.Type == "TTriggerOr")
        {
            if (trigger.Triggers != null)
            {
                for (int i = 0; i < trigger.Triggers.Count; i++)
                    CollectTriggerTypes(trigger.Triggers[i], types);
            }
            return;
        }
        if (!string.IsNullOrEmpty(trigger.Type))
            types.Add(trigger.Type);
    }

    private static bool HasTempoSystemCards(PlayerState side)
    {
        foreach (var c in side.Hand.Cards)
        {
            if (c.IsDestroyed || c.IsDisabled) continue;
            if (c.Template.HiddenTags.Contains("Tempo") ||
                c.Template.HiddenTags.Contains("TempoReference") ||
                c.GetAttribute("TempoCost") > 0 ||
                (c.Template.Attributes != null && c.Template.Attributes.GetValueOrDefault("TempoCost", 0) > 0))
                return true;
        }
        foreach (var s in side.Skills)
        {
            if (s.IsDestroyed || s.IsDisabled) continue;
            if (s.Template.HiddenTags.Contains("Tempo") ||
                s.Template.HiddenTags.Contains("TempoReference") ||
                s.GetAttribute("TempoCost") > 0 ||
                (s.Template.Attributes != null && s.Template.Attributes.GetValueOrDefault("TempoCost", 0) > 0))
                return true;
        }
        return false;
    }

    private static bool HasAnyQuests(PlayerState owner)
    {
        foreach (var c in owner.Hand.Cards)
            if (c.Template.Quests is { Count: > 0 }) return true;
        foreach (var s in owner.Skills)
            if (s.Template.Quests is { Count: > 0 }) return true;
        foreach (var se in owner.SocketEffects)
            if (se.Template.Quests is { Count: > 0 }) return true;
        foreach (var c in owner.Stash.Cards)
            if (c.Template.Quests is { Count: > 0 }) return true;
        return false;
    }

    /// <summary>
    /// 统一计算卡牌在战斗期（含模式/突变词条级冷却缩减 <paramref name="totalModCdr"/> 与动态下限 <paramref name="floorMs"/>）的有效冷却上限（毫秒）。
    /// 被动卡（无正值基础冷却）恒返回 0；主动卡即使被 100% 缩减或超额平减也不会被误抬回 1000ms，而是精确单调落底至 <paramref name="floorMs"/>。
    /// 供主循环开火判定与 CaptureSnapshot 快照展示共用，杜绝战中显示 CD / 进度条与实际开火脱节。
    /// </summary>
    private static int ComputeEffectiveCardCooldownMaxMs(CardInstance card, double totalModCdr, int floorMs)
    {
        int clampedFloor = Math.Clamp(floorMs, 200, 1000);
        if (totalModCdr <= 1e-6)
        {
            double directCd = card.GetAttributeWithCooldownFloor("CooldownMax", clampedFloor);
            if (!double.IsFinite(directCd) || directCd <= 0.0) return 0;
            return SafeMath.ToSafeInt(Math.Round(directCd, MidpointRounding.AwayFromZero), clampedFloor, SafeMath.DefaultCombatMax);
        }

        // 先探测是否为具备正值基础冷却的主动卡（被动卡在任何 floorMs 下都返回 0；主动卡即便被 100% 减 CD 在 floorMs=1 时也返回 >=1）
        if (card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 1.0) <= 0.0)
            return 0;

        double effCd = card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 0.0);
        if (!double.IsFinite(effCd) || effCd < 0.0)
            effCd = 0.0;
        effCd *= Math.Clamp(1.0 - totalModCdr, 0.0, 1.0);
        return SafeMath.ToSafeInt(Math.Round(effCd, MidpointRounding.AwayFromZero), clampedFloor, SafeMath.DefaultCombatMax);
    }

    private static CombatTickState CaptureSnapshot(
        int timeMs,
        PlayerState p1,
        PlayerState p2,
        bool sandstormActive,
        int nextSandstormDmg,
        StandardPricesSettings prices,
        Dictionary<CardInstance, CachedCardSnapshotAttrs>? attrCache = null,
        int p1Overkill = 0,
        int p2Overkill = 0,
        int minCooldownFloorMs = 1000,
        double p1ModCdr = 0.0,
        double p2ModCdr = 0.0,
        int p2MinCooldownFloorMs = -1,
        CombatModifiers? modifiers = null,
        int defaultCritPercentMultiplier = 200)
    {
        var effMod = modifiers ?? CombatModifiers.None;
        int effectiveP1FloorMs = Math.Clamp(minCooldownFloorMs, 200, 1000);
        int effectiveP2FloorMs = p2MinCooldownFloorMs > 0 ? Math.Clamp(p2MinCooldownFloorMs, 200, 1000) : effectiveP1FloorMs;
        double p1DmgDotMult = effMod.GetEffectiveDamageAndDotMultiplier(isP2: false);
        double p2DmgDotMult = effMod.GetEffectiveDamageAndDotMultiplier(isP2: true);
        double p1ShieldRegenMult = effMod.GetEffectiveShieldAndRegenMultiplier(isP2: false);
        double p2ShieldRegenMult = effMod.GetEffectiveShieldAndRegenMultiplier(isP2: true);
        double p1HealMult = 1.0;
        double p2HealMult = Math.Abs(effMod.OffenseMultiplierP2 - 1.0) > 1e-6 ? effMod.OffenseMultiplierP2 : 1.0;
        int p1BonusCrit = effMod.GetEffectiveBonusCritChance(isP2: false);
        int p2BonusCrit = effMod.GetEffectiveBonusCritChance(isP2: true);
        int? p1CritOverride = effMod.GetEffectiveCritPercentMultiplierOverride(isP2: false);
        int? p2CritOverride = effMod.GetEffectiveCritPercentMultiplierOverride(isP2: true);
        int p1CritPctDelta = p1CritOverride.HasValue ? (p1CritOverride.Value - defaultCritPercentMultiplier) : 0;
        int p2CritPctDelta = p2CritOverride.HasValue ? (p2CritOverride.Value - defaultCritPercentMultiplier) : 0;
        int p1BonusMulticast = effMod.GetEffectiveBonusMulticast(isP2: false);
        int p2BonusMulticast = effMod.GetEffectiveBonusMulticast(isP2: true);

        static int ReadIntAttr(CardInstance c, string attr)
        {
            double v = c.GetAttribute(attr);
            if (!double.IsFinite(v)) return 0;
            int cap = (int)c.GetCardAttributeCap(attr);
            return SafeMath.ToSafeInt(v, -cap, cap);
        }

        static int ReadPlayerIntAttr(PlayerState p, string attr, int fallback = 0)
        {
            double v = p.GetAttribute(attr);
            if (!double.IsFinite(v)) return fallback;
            return SafeMath.ToSafeInt(v, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax);
        }

        static int ScalePositiveDisplayInt(int raw, double mult)
        {
            if (raw <= 0) return raw;
            if (Math.Abs(mult - 1.0) <= 1e-6) return Math.Min(raw, SafeMath.CardAttributeCap);
            return SafeMath.ToSafeInt(raw * mult, 0, SafeMath.CardAttributeCap);
        }

        static int ReadCooldownMaxMs(CardInstance c, double sideModCdr, int sideMinFloorMs)
            => ComputeEffectiveCardCooldownMaxMs(c, sideModCdr, sideMinFloorMs);

        static int[]? ReadCustomAttrsSparse(CardInstance c)
        {
            int[]? arr = null;
            for (int ci = 0; ci < CustomAttrNames.Length; ci++)
            {
                string key = CustomAttrNames[ci];
                if (!c.HasAnyAttributeKey(key)) continue;
                int v = ReadIntAttr(c, key);
                if (v != 0)
                {
                    arr ??= new int[CustomAttrNames.Length];
                    arr[ci] = v;
                }
            }
            return arr;
        }

        static Dictionary<string, int>? ReadExtraAttrsSparse(
            CardInstance c,
            PlayerState owner,
            bool canCrit,
            int sideCritPctDelta)
        {
            Dictionary<string, int>? dict = null;
            for (int ei = 0; ei < ExtraSnapshotAttrNames.Length; ei++)
            {
                string key = ExtraSnapshotAttrNames[ei];
                if (key.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
                {
                    if (c.IsTiny)
                    {
                        int tinyVal = Math.Max(1, ReadIntAttr(c, key));
                        dict ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        dict[key] = tinyVal;
                    }
                    continue;
                }
                if (!c.HasAnyAttributeKey(key)) continue;
                int v = ReadIntAttr(c, key);
                if (v != 0)
                {
                    dict ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    dict[key] = v;
                }
            }

            // 问题 #1：统一把玩家级 *Crit 与 CombatModifiers 暴击倍率增量投影到具备对应输出能力且可暴击的卡牌扩展快照属性，
            // 与 AbilityExecutor.ScaleWithCrit 的真实结算公式 1:1 对齐。
            for (int ci = 0; ci < CardCritOutputPairs.Length; ci++)
            {
                var (critAttr, outputAttr) = CardCritOutputPairs[ci];
                bool cardHasCritKey = c.HasAnyAttributeKey(critAttr);
                bool cardHasOutputCap = canCrit && c.HasAnyAttributeKey(outputAttr);
                if (!cardHasCritKey && !cardHasOutputCap) continue;

                int cardCrit = cardHasCritKey ? ReadIntAttr(c, critAttr) : 0;
                int ownerCrit = ReadPlayerIntAttr(owner, critAttr);
                int modDelta = canCrit ? sideCritPctDelta : 0;
                int totalCritBonus = SafeMath.ToSafeInt((double)cardCrit + ownerCrit + modDelta, -SafeMath.CardAttributeCap, SafeMath.CardAttributeCap);
                if (totalCritBonus != 0)
                {
                    dict ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    dict[critAttr] = totalCritBonus;
                }
                else if (dict != null && dict.ContainsKey(critAttr))
                {
                    dict.Remove(critAttr);
                }
            }

            return dict;
        }

        int p1PlayerCritChance = ReadPlayerIntAttr(p1, "CritChance");
        int p2PlayerCritChance = ReadPlayerIntAttr(p2, "CritChance");
        int p1PlayerDmgCrit = ReadPlayerIntAttr(p1, "DamageCrit");
        int p2PlayerDmgCrit = ReadPlayerIntAttr(p2, "DamageCrit");
        int p1PlayerShdCrit = ReadPlayerIntAttr(p1, "ShieldCrit");
        int p2PlayerShdCrit = ReadPlayerIntAttr(p2, "ShieldCrit");
        int p1PlayerHealCrit = ReadPlayerIntAttr(p1, "HealCrit");
        int p2PlayerHealCrit = ReadPlayerIntAttr(p2, "HealCrit");
        int p1PlayerJoyCrit = ReadPlayerIntAttr(p1, "JoyCrit");
        int p2PlayerJoyCrit = ReadPlayerIntAttr(p2, "JoyCrit");

        int p1OwnerCritStamp = HashCode.Combine(
            p1PlayerCritChance,
            p1PlayerDmgCrit,
            p1PlayerShdCrit,
            p1PlayerHealCrit,
            p1PlayerJoyCrit,
            ReadPlayerIntAttr(p1, "BurnCrit"),
            ReadPlayerIntAttr(p1, "PoisonCrit"),
            ReadPlayerIntAttr(p1, "RegenCrit"));
        int p2OwnerCritStamp = HashCode.Combine(
            p2PlayerCritChance,
            p2PlayerDmgCrit,
            p2PlayerShdCrit,
            p2PlayerHealCrit,
            p2PlayerJoyCrit,
            ReadPlayerIntAttr(p2, "BurnCrit"),
            ReadPlayerIntAttr(p2, "PoisonCrit"),
            ReadPlayerIntAttr(p2, "RegenCrit"));

        var cards = new List<CardCooldownFrame>(p1.Hand.Cards.Count + p2.Hand.Cards.Count + p1.Skills.Count + p2.Skills.Count);

        void AppendHandFrames(
            List<CardInstance> handCards,
            PlayerState owner,
            int ownerCritChance,
            int ownerCritStamp,
            double sideModCdr,
            int sideMinFloorMs,
            double sideDmgDotMult,
            double sideShieldRegenMult,
            double sideHealMult,
            int sideBonusCrit,
            int sideCritPctDelta,
            int sideBonusMulticast)
        {
            for (int i = 0; i < handCards.Count; i++)
            {
                var c = handCards[i];
                CachedCardSnapshotAttrs cached;
                if (attrCache != null)
                {
                    if (!attrCache.TryGetValue(c, out cached!))
                    {
                        cached = new CachedCardSnapshotAttrs();
                        attrCache[c] = cached;
                    }
                    if (cached.Version != c.AttributeVersion)
                    {
                        bool hasActiveCd = c.HasActiveCooldown;
                        bool canCrit = c.HasHiddenTag("CanCrit")
                            || (string.Equals(c.Template.Type, "Item", StringComparison.OrdinalIgnoreCase) && hasActiveCd);
                        int rawCrit = ReadIntAttr(c, "CritChance");
                        int rawMulticast = Math.Max(0, ReadIntAttr(c, "Multicast"));
                        bool dependsOwnerCrit = canCrit;
                        if (!dependsOwnerCrit)
                        {
                            for (int ci = 0; ci < CardCritOutputPairs.Length; ci++)
                            {
                                if (c.HasAnyAttributeKey(CardCritOutputPairs[ci].CritAttr))
                                {
                                    dependsOwnerCrit = true;
                                    break;
                                }
                            }
                        }

                        cached.Version = c.AttributeVersion;
                        cached.OwnerCritStamp = ownerCritStamp;
                        cached.HasActiveCooldown = hasActiveCd;
                        cached.CanCrit = canCrit;
                        cached.DependsOnOwnerCrit = dependsOwnerCrit;
                        cached.RawCritChance = rawCrit;
                        cached.AmmoMax = c.EffectiveAmmoMax;
                        cached.CooldownMaxMs = ReadCooldownMaxMs(c, sideModCdr, sideMinFloorMs);
                        cached.DamageAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "DamageAmount"), sideDmgDotMult);
                        cached.ShieldApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "ShieldApplyAmount"), sideShieldRegenMult);
                        cached.BurnApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "BurnApplyAmount"), sideDmgDotMult);
                        cached.PoisonApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "PoisonApplyAmount"), sideDmgDotMult);
                        cached.HealAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "HealAmount"), sideHealMult);
                        cached.RegenApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "RegenApplyAmount"), sideShieldRegenMult);
                        cached.CritChance = canCrit
                            ? SafeMath.ToSafeInt((double)rawCrit + ownerCritChance + sideBonusCrit, 0, SafeMath.CardAttributeCap)
                            : Math.Clamp(rawCrit, 0, SafeMath.CardAttributeCap);
                        cached.Multicast = (sideBonusMulticast > 0 && hasActiveCd)
                            ? Math.Clamp(Math.Max(1, rawMulticast) + sideBonusMulticast, 1, MaxMulticastCasts)
                            : rawMulticast;
                        cached.Lifesteal = ReadIntAttr(c, "Lifesteal");
                        cached.SellPrice = c.GetSellPrice(prices);
                        cached.AuraHeated = c.GetAttribute("Heated") > 0;
                        cached.AuraChilled = c.GetAttribute("Chilled") > 0;
                        cached.AuraFlying = c.GetAttribute("Flying") > 0 || c.HasTag("Flying");
                        cached.Tags = c.GetAllTags().ToArray();
                        cached.HiddenTags = c.GetAllHiddenTags().ToArray();
                        cached.Heroes = c.GetAllHeroes().ToArray();
                        cached.CustomAttrs = ReadCustomAttrsSparse(c);
                        cached.ExtraAttrs = ReadExtraAttrsSparse(c, owner, canCrit, sideCritPctDelta);
                    }
                    else if (cached.DependsOnOwnerCrit && cached.OwnerCritStamp != ownerCritStamp)
                    {
                        cached.OwnerCritStamp = ownerCritStamp;
                        cached.CritChance = cached.CanCrit
                            ? SafeMath.ToSafeInt((double)cached.RawCritChance + ownerCritChance + sideBonusCrit, 0, SafeMath.CardAttributeCap)
                            : Math.Clamp(cached.RawCritChance, 0, SafeMath.CardAttributeCap);
                        cached.ExtraAttrs = ReadExtraAttrsSparse(c, owner, cached.CanCrit, sideCritPctDelta);
                    }
                }
                else
                {
                    bool hasActiveCd = c.HasActiveCooldown;
                    bool canCrit = c.HasHiddenTag("CanCrit")
                        || (string.Equals(c.Template.Type, "Item", StringComparison.OrdinalIgnoreCase) && hasActiveCd);
                    int rawCrit = ReadIntAttr(c, "CritChance");
                    int rawMulticast = Math.Max(0, ReadIntAttr(c, "Multicast"));
                    cached = new CachedCardSnapshotAttrs
                    {
                        OwnerCritStamp = ownerCritStamp,
                        HasActiveCooldown = hasActiveCd,
                        CanCrit = canCrit,
                        RawCritChance = rawCrit,
                        AmmoMax = c.EffectiveAmmoMax,
                        CooldownMaxMs = ReadCooldownMaxMs(c, sideModCdr, sideMinFloorMs),
                        DamageAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "DamageAmount"), sideDmgDotMult),
                        ShieldApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "ShieldApplyAmount"), sideShieldRegenMult),
                        BurnApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "BurnApplyAmount"), sideDmgDotMult),
                        PoisonApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "PoisonApplyAmount"), sideDmgDotMult),
                        HealAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "HealAmount"), sideHealMult),
                        RegenApplyAmount = ScalePositiveDisplayInt(ReadIntAttr(c, "RegenApplyAmount"), sideShieldRegenMult),
                        CritChance = canCrit
                            ? SafeMath.ToSafeInt((double)rawCrit + ownerCritChance + sideBonusCrit, 0, SafeMath.CardAttributeCap)
                            : Math.Clamp(rawCrit, 0, SafeMath.CardAttributeCap),
                        Multicast = (sideBonusMulticast > 0 && hasActiveCd)
                            ? Math.Clamp(Math.Max(1, rawMulticast) + sideBonusMulticast, 1, MaxMulticastCasts)
                            : rawMulticast,
                        Lifesteal = ReadIntAttr(c, "Lifesteal"),
                        SellPrice = c.GetSellPrice(prices),
                        AuraHeated = c.GetAttribute("Heated") > 0,
                        AuraChilled = c.GetAttribute("Chilled") > 0,
                        AuraFlying = c.GetAttribute("Flying") > 0 || c.HasTag("Flying"),
                        Tags = c.GetAllTags().ToArray(),
                        HiddenTags = c.GetAllHiddenTags().ToArray(),
                        Heroes = c.GetAllHeroes().ToArray(),
                        CustomAttrs = ReadCustomAttrsSparse(c),
                        ExtraAttrs = ReadExtraAttrsSparse(c, owner, canCrit, sideCritPctDelta)
                    };
                }

                float progress01 = 0f;
                if (cached.HasActiveCooldown)
                {
                    double cd = Math.Max(sideMinFloorMs, cached.CooldownMaxMs > 0 ? cached.CooldownMaxMs : ReadCooldownMaxMs(c, sideModCdr, sideMinFloorMs));
                    progress01 = (float)Math.Clamp(c.CooldownProgressMs / cd, 0, 1);
                }
                var frame = new CardCooldownFrame
                {
                    InstanceId = c.InstanceId,
                    Progress01 = progress01,
                    IsHasted = c.HasteMs > 0,
                    IsSlowed = c.SlowMs > 0,
                    IsFrozen = c.FreezeMs > 0,
                    // 修复 P1-6：使用 cached.AuraFlying 覆盖光环赋予的飞行态；严格区分 IsTransformed 与真实摧毁/禁用
                    IsFlying = c.IsFlying || cached.AuraFlying,
                    IsDestroyed = !c.IsTransformed && (c.IsDestroyed || c.IsDisabled),
                    Ammo = c.CurrentAmmo,
                    HasteMs = c.HasteMs,
                    SlowMs = c.SlowMs,
                    FreezeMs = c.FreezeMs,
                    Heated = c.Heated || cached.AuraHeated,
                    Chilled = c.Chilled || cached.AuraChilled,
                    AmmoMax = cached.AmmoMax,
                    CooldownMaxMs = cached.CooldownMaxMs,
                    DamageAmount = cached.DamageAmount,
                    ShieldApplyAmount = cached.ShieldApplyAmount,
                    BurnApplyAmount = cached.BurnApplyAmount,
                    PoisonApplyAmount = cached.PoisonApplyAmount,
                    HealAmount = cached.HealAmount,
                    RegenApplyAmount = cached.RegenApplyAmount,
                    CritChance = cached.CritChance,
                    Multicast = cached.Multicast,
                    Lifesteal = cached.Lifesteal,
                    SellPrice = cached.SellPrice,
                    Counter = c.TimesFiredThisFight,
                    Tags = cached.Tags,
                    HiddenTags = cached.HiddenTags,
                    Heroes = cached.Heroes,
                    CustomAttrs = cached.CustomAttrs
                };
                if (cached.ExtraAttrs != null)
                    CombatSnapshotExtras.Attach(frame, cached.ExtraAttrs);
                if (c.IsTransformed)
                    CombatSnapshotExtras.MarkTransformed(frame);
                cards.Add(frame);
            }
        }

        AppendHandFrames(p1.Hand.Cards, p1, p1PlayerCritChance, p1OwnerCritStamp, p1ModCdr, effectiveP1FloorMs, p1DmgDotMult, p1ShieldRegenMult, p1HealMult, p1BonusCrit, p1CritPctDelta, p1BonusMulticast);
        AppendHandFrames(p2.Hand.Cards, p2, p2PlayerCritChance, p2OwnerCritStamp, p2ModCdr, effectiveP2FloorMs, p2DmgDotMult, p2ShieldRegenMult, p2HealMult, p2BonusCrit, p2CritPctDelta, p2BonusMulticast);
        // D2-P1-05 / D3-P1-06：纳入双方 Skills 战中实时快照（支持技能计数器与动态属性同步）
        AppendHandFrames(p1.Skills, p1, p1PlayerCritChance, p1OwnerCritStamp, p1ModCdr, effectiveP1FloorMs, p1DmgDotMult, p1ShieldRegenMult, p1HealMult, p1BonusCrit, p1CritPctDelta, p1BonusMulticast);
        AppendHandFrames(p2.Skills, p2, p2PlayerCritChance, p2OwnerCritStamp, p2ModCdr, effectiveP2FloorMs, p2DmgDotMult, p2ShieldRegenMult, p2HealMult, p2BonusCrit, p2CritPctDelta, p2BonusMulticast);

        int p1TempoCdMax = ReadPlayerIntAttr(p1, "TempoGainCooldownMax");
        int p2TempoCdMax = ReadPlayerIntAttr(p2, "TempoGainCooldownMax");
        bool p1TempoActive = HasBaseTempoPlayerEffect(p1)
            ? p1.GetAttribute("FlatTempoGainCooldownReduction") > -1_000_000.0
            : HasTempoSystemCards(p1);
        bool p2TempoActive = HasBaseTempoPlayerEffect(p2)
            ? p2.GetAttribute("FlatTempoGainCooldownReduction") > -1_000_000.0
            : HasTempoSystemCards(p2);

        return new CombatTickState
        {
            TimeMs = timeMs,
            P1Hp = p1.CurrentHealth > 0 ? p1.CurrentHealth : -Math.Max(0, p1Overkill),
            P1MaxHp = p1.HealthMax,
            P1Shield = p1.Shield,
            P1Burn = p1.Burn,
            P1Poison = p1.Poison,
            P1Regen = ReadPlayerIntAttr(p1, "HealthRegen"),
            P1Rage = p1.Rage,
            P1RageMax = Math.Max(0, ReadPlayerIntAttr(p1, "RageMax", 100)),
            P1Enraged = p1.IsEnraged,
            P1EnragedDuration = p1.EnragedRemainingMs,
            P1EnragedDurationMax = Math.Max(0, ReadPlayerIntAttr(p1, "EnragedDurationMax", 5000)),
            P1Tempo = p1.Tempo,
            P1TempoGainCooldownMax = p1TempoActive ? (p1TempoCdMax > 0 ? p1TempoCdMax : 2000) : 0,
            P1Joy = Math.Max(0, ReadPlayerIntAttr(p1, "Joy")),
            P1PercentDamageReduction = Math.Clamp(ReadPlayerIntAttr(p1, "PercentDamageReduction"), 0, 100),
            P1FlatDamageReduction = Math.Max(0, ReadPlayerIntAttr(p1, "FlatDamageReduction")),
            P1CritChance = Math.Max(0, p1PlayerCritChance + p1BonusCrit),
            P1DamageCrit = p1PlayerDmgCrit + p1CritPctDelta,
            P1ShieldCrit = p1PlayerShdCrit + p1CritPctDelta,
            P1HealCrit = p1PlayerHealCrit + p1CritPctDelta,
            P1JoyCrit = p1PlayerJoyCrit + p1CritPctDelta,
            P1PortraitIndex = p1.PortraitIndex,
            P2Hp = p2.CurrentHealth > 0 ? p2.CurrentHealth : -Math.Max(0, p2Overkill),
            P2MaxHp = p2.HealthMax,
            P2Shield = p2.Shield,
            P2Burn = p2.Burn,
            P2Poison = p2.Poison,
            P2Regen = ReadPlayerIntAttr(p2, "HealthRegen"),
            P2Rage = p2.Rage,
            P2RageMax = Math.Max(0, ReadPlayerIntAttr(p2, "RageMax", 100)),
            P2Enraged = p2.IsEnraged,
            P2EnragedDuration = p2.EnragedRemainingMs,
            P2EnragedDurationMax = Math.Max(0, ReadPlayerIntAttr(p2, "EnragedDurationMax", 5000)),
            P2Tempo = p2.Tempo,
            P2TempoGainCooldownMax = p2TempoActive ? (p2TempoCdMax > 0 ? p2TempoCdMax : 2000) : 0,
            P2Joy = Math.Max(0, ReadPlayerIntAttr(p2, "Joy")),
            P2PercentDamageReduction = Math.Clamp(ReadPlayerIntAttr(p2, "PercentDamageReduction"), 0, 100),
            P2FlatDamageReduction = Math.Max(0, ReadPlayerIntAttr(p2, "FlatDamageReduction")),
            P2CritChance = Math.Max(0, p2PlayerCritChance + p2BonusCrit),
            P2DamageCrit = p2PlayerDmgCrit + p2CritPctDelta,
            P2ShieldCrit = p2PlayerShdCrit + p2CritPctDelta,
            P2HealCrit = p2PlayerHealCrit + p2CritPctDelta,
            P2JoyCrit = p2PlayerJoyCrit + p2CritPctDelta,
            P2PortraitIndex = p2.PortraitIndex,
            SandstormActive = sandstormActive,
            SandstormNextDamage = nextSandstormDmg,
            Cards = cards
        };
    }

    /// <summary>
    /// 依据 GameData.db 中的 MonsterTemplate 构建野怪战斗状态（精准还原 0-based 槽位掩码、Hand/Stash 站位、品质与附魔）。
    /// </summary>
    public static PlayerState BuildMonsterPlayerState(GameDataRepository repo, MonsterTemplate monster)
    {
        int hp = (int)Math.Round(monster.Player.Attributes.GetValueOrDefault("HealthMax", 250));
        int level = (int)Math.Round(monster.Player.Attributes.GetValueOrDefault("Level", 1));
        var state = new PlayerState("monster_" + monster.Id, monster.InternalName, HeroNames.Common, Math.Max(10, hp), 20, 0, 10)
        {
            IsMonster = true,
            Level = level
        };
        foreach (var (k, v) in monster.Player.Attributes)
            state.Attributes[k] = v;
        state.Hand.UnlockedMask = monster.Player.Hand.UnlockedSlots > 0 ? monster.Player.Hand.UnlockedSlots : 1023;

        foreach (var itemEntry in monster.Player.Hand.Items)
        {
            var tpl = repo.GetCard(itemEntry.TemplateId);
            if (tpl == null) continue;
            var card = new CardInstance(tpl, TierHelper.ParseTier(itemEntry.Tier), itemEntry.EnchantmentType, itemEntry.InstanceId);
            if (itemEntry.Attributes != null)
            {
                foreach (var (ak, av) in itemEntry.Attributes)
                    card.PermanentAdd[ak] = av - card.BaseAttributes.GetValueOrDefault(ak, 0);
            }
            int desiredSlot = ParseSocketIndex(itemEntry.SocketId);
            if (desiredSlot >= 0 && state.Hand.TryPlaceOrShift(card, desiredSlot))
                continue;
            state.Hand.TryAddAuto(card);
        }

        // 修复 P1-11：解析野怪 Stash 物品（如 PVE_Karnok_D6_001 等带 Stash 装备的野怪，保障依赖 Stash 的技能/光环准确生效）
        if (monster.Player.Stash != null && monster.Player.Stash.Items.Count > 0)
        {
            state.Stash.UnlockedMask = monster.Player.Stash.UnlockedSlots > 0 ? monster.Player.Stash.UnlockedSlots : 1023;
            foreach (var stashEntry in monster.Player.Stash.Items)
            {
                var tpl = repo.GetCard(stashEntry.TemplateId);
                if (tpl == null) continue;
                var card = new CardInstance(tpl, TierHelper.ParseTier(stashEntry.Tier), stashEntry.EnchantmentType, stashEntry.InstanceId);
                if (stashEntry.Attributes != null)
                {
                    foreach (var (ak, av) in stashEntry.Attributes)
                        card.PermanentAdd[ak] = av - card.BaseAttributes.GetValueOrDefault(ak, 0);
                }
                int desiredSlot = ParseSocketIndex(stashEntry.SocketId);
                if (desiredSlot >= 0 && state.Stash.TryPlaceOrShift(card, desiredSlot))
                    continue;
                state.Stash.TryAddAuto(card);
            }
        }

        foreach (var skillEntry in monster.Player.Skills)
        {
            var tpl = repo.GetCard(skillEntry.TemplateId);
            if (tpl == null) continue;
            state.Skills.Add(new CardInstance(tpl, TierHelper.ParseTier(skillEntry.Tier), null, skillEntry.InstanceId));
        }
        foreach (var seEntry in monster.Player.GetEffectiveSocketEffects())
        {
            var tpl = repo.GetCard(seEntry.TemplateId);
            if (tpl == null) continue;
            var seCard = new CardInstance(tpl, TierHelper.ParseTier(seEntry.Tier), seEntry.EnchantmentType, seEntry.InstanceId)
            {
                StartSlot = ParseSocketIndex(seEntry.SocketId)
            };
            state.SocketEffects.Add(seCard);
        }
        state.PrepareForCombat();
        return state;
    }

    private static int ParseSocketIndex(string? socketId)
    {
        if (string.IsNullOrEmpty(socketId)) return -1;
        var parts = socketId.Split('_');
        // 修复 P0-2：GameData.db monsters 表 SocketId 为 0-based（Socket_0..Socket_9），直接返回 idx 而非 idx - 1，根治全 179 只野怪左移撞车
        if (parts.Length >= 2 && int.TryParse(parts[^1], out int idx))
            return Math.Clamp(idx, 0, 9);
        return -1;
    }
}
