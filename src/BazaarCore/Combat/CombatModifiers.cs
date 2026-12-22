using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Combat;

/// <summary>
/// P0-22：通用数据驱动的周期性战斗突变词条效果（由 Mod 自定义突变词条 Rules 解析生成，零单词条 ID 硬编码）。
/// </summary>
public sealed class PeriodicCombatMutatorEffect
{
    public string SourceMutatorId { get; init; } = string.Empty;
    public int TriggerAfterMs { get; init; }
    public int IntervalMs { get; init; } = 1000;
    public int BothApplyBurn { get; init; }
    public int BothApplyPoison { get; init; }
    public int BothApplyShield { get; init; }
    public int BothApplyHeal { get; init; }
    public int BothApplyDamage { get; init; }
    public int AllItemsChargeMsPerTick { get; init; }
    /// <summary>周期性效果作用方：0 = 双方对称，1 = 仅 P1，2 = 仅 P2（默认 0 保持旧自定义突变词条 100% 兼容）。</summary>
    public int TargetSide { get; init; } = 0;
}

/// <summary>
/// 战斗期规则修正器：统一承载 14 条肉鸽突变词条、自定义 Mod 突变词条、P1/P2 独立海克斯强化修正、预设档位敌方强化、无尽爬塔高层缩放与 Boss 车轮战缩放，
/// 并支持按需控制沙暴启停与时间轴快照采样间隔。
/// </summary>
public sealed class CombatModifiers
{
    /// <summary>双方统一冷却缩减百分比（0.0..0.8，如 turbo_frenzy = 0.35）。</summary>
    public double CooldownReductionPct { get; init; }

    /// <summary>玩家 1 额外冷却缩减百分比（如 P1 持有的冷却类海克斯强化）。</summary>
    public double CooldownReductionP1Pct { get; init; }

    /// <summary>主动物品冷却下限（默认 1000ms；极速狂潮词条启用时下探至 500ms）。</summary>
    public int MinCooldownFloorMs { get; init; } = GameDefaults.OfficialMinCooldownFloorMs;

    /// <summary>玩家 1 独立冷却下限覆盖毫秒（null 时沿用全局 <see cref="MinCooldownFloorMs"/>）。</summary>
    public int? MinCooldownFloorP1Ms { get; init; }

    /// <summary>玩家 2 独立冷却下限覆盖毫秒（null 时沿用全局 <see cref="MinCooldownFloorMs"/>）。</summary>
    public int? MinCooldownFloorP2Ms { get; init; }

    /// <summary>双方伤害/灼烧/剧毒施加量统一倍率（如 glass_cannon = 1.80）。</summary>
    public double DamageAndDotMultiplier { get; init; } = 1.0;

    /// <summary>玩家 1 独立伤害/灼烧/剧毒施加量倍率（如 P1 持有的攻击类海克斯）。</summary>
    public double DamageAndDotMultiplierP1 { get; init; } = 1.0;

    /// <summary>玩家 2 独立伤害/灼烧/剧毒施加量倍率（如 P2 持有的攻击类海克斯）。</summary>
    public double DamageAndDotMultiplierP2 { get; init; } = 1.0;

    /// <summary>玩家 1（本地玩家）生命上限倍率。</summary>
    public double HealthMultiplierP1 { get; init; } = 1.0;

    /// <summary>玩家 2（对手/野怪/Boss）生命上限倍率。</summary>
    public double HealthMultiplierP2 { get; init; } = 1.0;

    /// <summary>玩家 2（对手/野怪/Boss）最大血量安全封顶（防 Int32 溢出）。</summary>
    public int EnemyHealthCap { get; init; } = EndlessTowerScaler.MaxEnemyHealthCap;

    /// <summary>玩家 2（对手/野怪/Boss）攻防数值缩放倍率。</summary>
    public double OffenseMultiplierP2 { get; init; } = 1.0;

    /// <summary>玩家 2 额外冷却缩减百分比（如无尽高层敌方急速或 P2 持有的冷却类海克斯）。</summary>
    public double CooldownReductionP2Pct { get; init; }

    /// <summary>全员所有主动物品默认额外 Multicast 层数（如 double_trigger = +1，单卡加成封顶 +2）。</summary>
    public int BonusMulticastAll { get; init; }

    /// <summary>玩家 1 独立额外 Multicast 层数（如 P1 持有双生回响）。</summary>
    public int BonusMulticastP1 { get; init; }

    /// <summary>玩家 2 独立额外 Multicast 层数（如 P2 持有双生回响）。</summary>
    public int BonusMulticastP2 { get; init; }

    /// <summary>单卡额外 Multicast 加成封顶（默认 2）。</summary>
    public int MaxBonusMulticastCap { get; init; } = 2;

    /// <summary>全员基础暴击率加成（如 crit_overload = +50）。</summary>
    public int BonusCritChance { get; init; }

    /// <summary>玩家 1 独立基础暴击率加成（如 P1 持有暴击奇点/精准打击/锋锐打磨）。</summary>
    public int BonusCritChanceP1 { get; init; }

    /// <summary>玩家 2 独立基础暴击率加成（如 P2 持有暴击类海克斯）。</summary>
    public int BonusCritChanceP2 { get; init; }

    /// <summary>暴击倍率覆盖百分比（如 crit_overload = 275，null 时使用 GameMode 默认 200%）。</summary>
    public int? CritPercentMultiplierOverride { get; init; }

    /// <summary>玩家 1 独立暴击倍率覆盖百分比（null 时回落至全局 <see cref="CritPercentMultiplierOverride"/>）。</summary>
    public int? CritPercentMultiplierOverrideP1 { get; init; }

    /// <summary>玩家 2 独立暴击倍率覆盖百分比（null 时回落至全局 <see cref="CritPercentMultiplierOverride"/>）。</summary>
    public int? CritPercentMultiplierOverrideP2 { get; init; }

    /// <summary>护盾与再生效能倍率（如 titan_vitality = 1.50）。</summary>
    public double ShieldAndRegenMultiplier { get; init; } = 1.0;

    /// <summary>玩家 1 独立护盾与再生效能倍率（如 P1 持有钢铁护壳/泰坦祝福）。</summary>
    public double ShieldAndRegenMultiplierP1 { get; init; } = 1.0;

    /// <summary>玩家 2 独立护盾与再生效能倍率（如 P2 持有防御类海克斯）。</summary>
    public double ShieldAndRegenMultiplierP2 { get; init; } = 1.0;

    /// <summary>沙暴启动时间偏移毫秒（负值提前，如 turbo_frenzy = -5000；正值延后，如 titan_vitality = +10000）。</summary>
    public int SandstormStartOffsetMs { get; init; }

    /// <summary>是否启用沙暴（默认 true；可被具体野怪/模式覆盖）。</summary>
    public bool SandstormEnabled { get; init; } = true;

    /// <summary>是否为无尽模式战斗（默认 false，保持普通模式与旧单测 100% 无副作用）。</summary>
    public bool IsEndlessMode { get; init; }

    /// <summary>无尽开局 4 秒保护期判定的战斗天数（仅在 IsEndlessMode=true 且 >= 15 时生效）。</summary>
    public int EndlessOpeningGuardDay { get; init; }

    /// <summary>周期性环境冰冻间隔毫秒（0 表示不启用；frozen_wasteland = 4000）。</summary>
    public int PeriodicFreezeIntervalMs { get; init; }

    /// <summary>周期性环境冰冻持续毫秒（frozen_wasteland = 1000）。</summary>
    public int PeriodicFreezeDurationMs { get; init; }

    /// <summary>可选时间轴帧快照采样步长（毫秒）；null 时沿用 Simulate 参数默认步长。</summary>
    public int? TimelineSampleIntervalMs { get; init; }

    /// <summary>D1-P2-08 / B121：可选战斗最大时长上限覆盖（毫秒；null 时默认对齐官方 CombatSimulator.MaxDurationMs = OfficialCombatSimMaxTimeMs = 120_000ms）。</summary>
    public int? MaxDurationMsOverride { get; init; }

    /// <summary>P0-22：通用数据驱动的周期性自定义战斗突变词条列表。</summary>
    public IReadOnlyList<PeriodicCombatMutatorEffect> PeriodicEffects { get; init; } = Array.Empty<PeriodicCombatMutatorEffect>();

    /// <summary>空修正（零额外倍率，对齐纯净官方战斗）。</summary>
    public static CombatModifiers None { get; } = new();

    /// <summary>计算指定一方（P1 或 P2）的最终有效冷却缩减百分比。</summary>
    public double GetEffectiveCooldownReductionPct(bool isP2)
        => Math.Clamp(CooldownReductionPct + (isP2 ? CooldownReductionP2Pct : CooldownReductionP1Pct), 0.0, 0.80);

    private static int NormalizeFloorMs(int rawFloor)
        => rawFloor <= 0
            ? GameDefaults.OfficialMinCooldownFloorMs
            : Math.Clamp(rawFloor, GameDefaults.AbsoluteMinCooldownFloorMs, GameDefaults.OfficialMinCooldownFloorMs);

    /// <summary>计算指定一方（P1 或 P2）的最终有效主动物品冷却下限（毫秒；<=0 视为未覆盖并安全回退官方 1000ms，严防静默塌缩至 200ms）。</summary>
    /// <summary>P1 激活海克斯 ID 集合（供 H3/H4 统一海克斯战斗引擎使用）。</summary>
    public IReadOnlySet<string>? P1HextechIds { get; init; }

    /// <summary>P2 激活海克斯 ID 集合（供 H3/H4 统一海克斯战斗引擎使用）。</summary>
    public IReadOnlySet<string>? P2HextechIds { get; init; }

    /// <summary>P1 战前背包物品快照（供仓库红利/万物同源等 H3 海克斯只读采样）。</summary>
    public IReadOnlyList<CardInstance>? P1StashCards { get; init; }

    // ── V4 奇境探险与禁忌机制战斗修正 ──

    /// <summary>P1 启用环形棋盘相邻（场上最左激活物品与最右激活物品互相视为相邻）。</summary>
    public bool P1CircularBoard { get; init; }

    /// <summary>P2 启用环形棋盘相邻（场上最左激活物品与最右激活物品互相视为相邻）。</summary>
    public bool P2CircularBoard { get; init; }

    /// <summary>P1 环形棋盘相邻触发时给首尾物品各充能毫秒数（莫比乌斯环默认为 400ms，0 表示仅首尾相邻不额外充能）。</summary>
    public int P1CircularAdjacentChargeMs { get; init; }

    /// <summary>P2 环形棋盘相邻触发时给首尾物品各充能毫秒数。</summary>
    public int P2CircularAdjacentChargeMs { get; init; }

    /// <summary>P1 开局延迟发包齐爆窗口毫秒数（0..3000，如 1000 表示 t <= 1000ms 内生效）。</summary>
    public int P1OpeningLagBurstMs { get; init; }

    /// <summary>P1 开局/周期延迟齐爆增幅百分比（0..200，如 45 表示伤害/护盾/灼烧/剧毒 +45%）。</summary>
    public double P1OpeningLagBoostPct { get; init; }

    /// <summary>P1 周期性再蓄压爆发间隔毫秒数（0 表示仅开局生效；如 8000 表示每 8000ms 再开启一次时长为 P1OpeningLagBurstMs 的爆发窗口）。</summary>
    public int P1PeriodicLagBurstIntervalMs { get; init; }

    /// <summary>P2 开局延迟发包齐爆窗口毫秒数（0..3000）。</summary>
    public int P2OpeningLagBurstMs { get; init; }

    /// <summary>P2 开局/周期延迟齐爆增幅百分比（0..200）。</summary>
    public double P2OpeningLagBoostPct { get; init; }

    /// <summary>P2 周期性再蓄压爆发间隔毫秒数。</summary>
    public int P2PeriodicLagBurstIntervalMs { get; init; }

    /// <summary>P1 冷却过半自动多重触发周期毫秒（0 表示关闭；如 3000 表示每 3s 随机挑 1 件冷却进度 >= 50% 的可用物品立即额外 ×2 释放）。</summary>
    public int P1HalfChargedMulticastIntervalMs { get; init; }

    /// <summary>P2 冷却过半自动多重触发周期毫秒。</summary>
    public int P2HalfChargedMulticastIntervalMs { get; init; }

    /// <summary>Boss 战中每隔 N 毫秒随机交换 P1 场上 2 件激活物品槽位（0 表示关闭；如 2000，仅改战中克隆态绝不改局外存档）。</summary>
    public int BossSwapPlayerIntervalMs { get; init; }

    /// <summary>Boss 战中换位时给 P2 随机 1 件冷却中物品充能的毫秒数（如 1000）。</summary>
    public int BossSwapChargeMs { get; init; }

        public int GetEffectiveMinCooldownFloorMs(bool isP2)
    {
        int globalFloor = NormalizeFloorMs(MinCooldownFloorMs);
        int? sideFloor = isP2 ? MinCooldownFloorP2Ms : MinCooldownFloorP1Ms;
        if (sideFloor.HasValue && sideFloor.Value > 0)
            return Math.Min(globalFloor, NormalizeFloorMs(sideFloor.Value));
        return globalFloor;
    }

    /// <summary>计算指定一方（P1 或 P2）的最终有效伤害/灼烧/剧毒倍率。</summary>
    public double GetEffectiveDamageAndDotMultiplier(bool isP2, bool excludeEnemyScaling = false)
        => DamageAndDotMultiplier * (isP2
            ? DamageAndDotMultiplierP2 * (excludeEnemyScaling ? 1.0 : OffenseMultiplierP2)
            : DamageAndDotMultiplierP1);

    /// <summary>计算指定一方（P1 或 P2）的最终有效护盾/再生效能倍率。</summary>
    public double GetEffectiveShieldAndRegenMultiplier(bool isP2)
        => ShieldAndRegenMultiplier * (isP2 ? ShieldAndRegenMultiplierP2 * OffenseMultiplierP2 : ShieldAndRegenMultiplierP1);

    /// <summary>计算指定一方（P1 或 P2）的最终有效基础暴击率加成。</summary>
    public int GetEffectiveBonusCritChance(bool isP2)
        => Math.Clamp(BonusCritChance + (isP2 ? BonusCritChanceP2 : BonusCritChanceP1), -100, 200);

    /// <summary>计算指定一方（P1 或 P2）的最终有效暴击倍率覆盖百分比。</summary>
    public int? GetEffectiveCritPercentMultiplierOverride(bool isP2)
    {
        int? sideOverride = isP2 ? CritPercentMultiplierOverrideP2 : CritPercentMultiplierOverrideP1;
        if (CritPercentMultiplierOverride.HasValue && sideOverride.HasValue)
            return Math.Max(CritPercentMultiplierOverride.Value, sideOverride.Value);
        return sideOverride ?? CritPercentMultiplierOverride;
    }

    /// <summary>计算指定一方（P1 或 P2）的最终有效额外 Multicast 层数（受 <see cref="MaxBonusMulticastCap"/> 封顶）。</summary>
    public int GetEffectiveBonusMulticast(bool isP2)
    {
        int raw = BonusMulticastAll + (isP2 ? BonusMulticastP2 : BonusMulticastP1);
        return Math.Clamp(raw, 0, Math.Max(0, MaxBonusMulticastCap));
    }

    /// <summary>判断当前是否包含任何非默认战斗修正。</summary>
    public bool HasAnyCombatOverride =>
        Math.Abs(CooldownReductionPct) > 1e-6
        || Math.Abs(CooldownReductionP1Pct) > 1e-6
        || GetEffectiveMinCooldownFloorMs(isP2: false) != GameDefaults.OfficialMinCooldownFloorMs
        || GetEffectiveMinCooldownFloorMs(isP2: true) != GameDefaults.OfficialMinCooldownFloorMs
        || Math.Abs(DamageAndDotMultiplier - 1.0) > 1e-6
        || Math.Abs(DamageAndDotMultiplierP1 - 1.0) > 1e-6
        || Math.Abs(DamageAndDotMultiplierP2 - 1.0) > 1e-6
        || Math.Abs(HealthMultiplierP1 - 1.0) > 1e-6
        || Math.Abs(HealthMultiplierP2 - 1.0) > 1e-6
        || Math.Abs(OffenseMultiplierP2 - 1.0) > 1e-6
        || Math.Abs(CooldownReductionP2Pct) > 1e-6
        || BonusMulticastAll > 0
        || BonusMulticastP1 > 0
        || BonusMulticastP2 > 0
        || BonusCritChance != 0
        || BonusCritChanceP1 != 0
        || BonusCritChanceP2 != 0
        || CritPercentMultiplierOverride.HasValue
        || CritPercentMultiplierOverrideP1.HasValue
        || CritPercentMultiplierOverrideP2.HasValue
        || Math.Abs(ShieldAndRegenMultiplier - 1.0) > 1e-6
        || Math.Abs(ShieldAndRegenMultiplierP1 - 1.0) > 1e-6
        || Math.Abs(ShieldAndRegenMultiplierP2 - 1.0) > 1e-6
        || SandstormStartOffsetMs != 0
        || !SandstormEnabled
        || (PeriodicFreezeIntervalMs > 0 && PeriodicFreezeDurationMs > 0)
        || PeriodicEffects.Count > 0
        || P1CircularBoard
        || P2CircularBoard
        || EndlessOpeningGuard.IsActive(IsEndlessMode, EndlessOpeningGuardDay)
        || P1CircularAdjacentChargeMs > 0
        || P2CircularAdjacentChargeMs > 0
        || (P1OpeningLagBurstMs > 0 && P1OpeningLagBoostPct > 0)
        || (P2OpeningLagBurstMs > 0 && P2OpeningLagBoostPct > 0)
        || P1HalfChargedMulticastIntervalMs > 0
        || P2HalfChargedMulticastIntervalMs > 0
        || BossSwapPlayerIntervalMs > 0;

    /// <summary>将事件定义的 <see cref="EncounterCombatRules"/> 叠加到当前战斗修正（不破坏既有海克斯/突变词条修正）。</summary>
    public CombatModifiers WithEncounterCombatRules(EncounterCombatRules? combatRules)
    {
        if (combatRules == null) return this;
        int lagBurst = combatRules.OpeningLagBurstMs > 0
            ? Math.Clamp(combatRules.OpeningLagBurstMs, 0, 3000)
            : P1OpeningLagBurstMs;
        double lagBoost = combatRules.OpeningLagPlayerBoostPct > 0
            ? Math.Clamp(combatRules.OpeningLagPlayerBoostPct, 0.0, 200.0)
            : P1OpeningLagBoostPct;
        int swapInterval = combatRules.BossSwapPlayerIntervalMs > 0
            ? Math.Clamp(combatRules.BossSwapPlayerIntervalMs, 0, 15000)
            : BossSwapPlayerIntervalMs;
        int swapCharge = combatRules.BossSwapChargeMs > 0
            ? Math.Clamp(combatRules.BossSwapChargeMs, 0, 5000)
            : BossSwapChargeMs;
        int halfChargedInterval = combatRules.HalfChargedMulticastIntervalMs > 0
            ? Math.Clamp(combatRules.HalfChargedMulticastIntervalMs, 0, 15000)
            : P1HalfChargedMulticastIntervalMs;

        return new CombatModifiers
        {
            CooldownReductionPct = CooldownReductionPct,
            CooldownReductionP1Pct = CooldownReductionP1Pct,
            MinCooldownFloorMs = MinCooldownFloorMs,
            MinCooldownFloorP1Ms = MinCooldownFloorP1Ms,
            MinCooldownFloorP2Ms = MinCooldownFloorP2Ms,
            DamageAndDotMultiplier = DamageAndDotMultiplier,
            DamageAndDotMultiplierP1 = DamageAndDotMultiplierP1,
            DamageAndDotMultiplierP2 = DamageAndDotMultiplierP2,
            HealthMultiplierP1 = HealthMultiplierP1,
            HealthMultiplierP2 = HealthMultiplierP2,
            EnemyHealthCap = EnemyHealthCap,
            OffenseMultiplierP2 = OffenseMultiplierP2,
            CooldownReductionP2Pct = CooldownReductionP2Pct,
            BonusMulticastAll = BonusMulticastAll,
            BonusMulticastP1 = BonusMulticastP1,
            BonusMulticastP2 = BonusMulticastP2,
            MaxBonusMulticastCap = MaxBonusMulticastCap,
            BonusCritChance = BonusCritChance,
            BonusCritChanceP1 = BonusCritChanceP1,
            BonusCritChanceP2 = BonusCritChanceP2,
            CritPercentMultiplierOverride = CritPercentMultiplierOverride,
            CritPercentMultiplierOverrideP1 = CritPercentMultiplierOverrideP1,
            CritPercentMultiplierOverrideP2 = CritPercentMultiplierOverrideP2,
            ShieldAndRegenMultiplier = ShieldAndRegenMultiplier,
            ShieldAndRegenMultiplierP1 = ShieldAndRegenMultiplierP1,
            ShieldAndRegenMultiplierP2 = ShieldAndRegenMultiplierP2,
            SandstormStartOffsetMs = SandstormStartOffsetMs,
            SandstormEnabled = SandstormEnabled,
            PeriodicFreezeIntervalMs = PeriodicFreezeIntervalMs,
            PeriodicFreezeDurationMs = PeriodicFreezeDurationMs,
            TimelineSampleIntervalMs = TimelineSampleIntervalMs,
            MaxDurationMsOverride = MaxDurationMsOverride,
            PeriodicEffects = PeriodicEffects,
            P1HextechIds = P1HextechIds,
            P2HextechIds = P2HextechIds,
            P1StashCards = P1StashCards,
            P1CircularBoard = P1CircularBoard || combatRules.CircularBoardTrial,
            P2CircularBoard = P2CircularBoard,
            P1CircularAdjacentChargeMs = P1CircularAdjacentChargeMs,
            P2CircularAdjacentChargeMs = P2CircularAdjacentChargeMs,
            P1OpeningLagBurstMs = lagBurst,
            P1OpeningLagBoostPct = lagBoost,
            P1PeriodicLagBurstIntervalMs = P1PeriodicLagBurstIntervalMs,
            P2OpeningLagBurstMs = P2OpeningLagBurstMs,
            P2OpeningLagBoostPct = P2OpeningLagBoostPct,
            P2PeriodicLagBurstIntervalMs = P2PeriodicLagBurstIntervalMs,
            P1HalfChargedMulticastIntervalMs = halfChargedInterval,
            P2HalfChargedMulticastIntervalMs = P2HalfChargedMulticastIntervalMs,
            BossSwapPlayerIntervalMs = swapInterval,
            BossSwapChargeMs = swapCharge
        };
    }

    /// <summary>
    /// 依据自定义规则集（含预设档位与突变词条）、当前天数、是否 Boss 车轮战及是否 PvE 构造完整战斗修正对象。
    /// </summary>
    public static CombatModifiers FromRulesAndDay(
        CustomRunRuleSet? rules,
        int day,
        bool isBossRush,
        bool isPve)
        => FromRulesAndDay(rules, day, isBossRush, isPve, bossRushWave: isBossRush ? Math.Max(1, day) : 0, isSymmetricHumanPvp: false, endlessGhostSourceDay: null);

    /// <summary>
    /// 依据自定义规则集、当前天数与精确 Boss 车轮战波次构造完整战斗修正对象（兼容历史 5 参签名）。
    /// </summary>
    public static CombatModifiers FromRulesAndDay(
        CustomRunRuleSet? rules,
        int day,
        bool isBossRush,
        bool isPve,
        int bossRushWave)
        => FromRulesAndDay(rules, day, isBossRush, isPve, bossRushWave, isSymmetricHumanPvp: false, endlessGhostSourceDay: null);

    /// <summary>
    /// 依据自定义规则集、当前天数、精确 Boss 车轮战波次、是否真人同步对称 PvP（P0-40）、无尽幽灵源层数（P0-43）、可选单局自定义突变词条（P0-22）及双方各自激活的海克斯强化列表构造完整战斗修正对象。
    /// 历史参数 <paramref name="activeHextechIds"/> 作为 P1 侧海克斯列表保持 100% 向后兼容，<paramref name="p2HextechIds"/> 为可选 P2 侧海克斯列表。
    /// </summary>
    public static CombatModifiers FromRulesAndDay(
        CustomRunRuleSet? rules,
        int day,
        bool isBossRush,
        bool isPve,
        int bossRushWave,
        bool isSymmetricHumanPvp,
        int? endlessGhostSourceDay = null,
        IReadOnlyDictionary<string, MutatorMetadata>? customMutators = null,
        IReadOnlyCollection<string>? activeHextechIds = null,
        IReadOnlyCollection<string>? p2HextechIds = null)
    {
        bool hasP1Hex = activeHextechIds is { Count: > 0 };
        bool hasP2Hex = p2HextechIds is { Count: > 0 };
        if (rules == null && !isBossRush && !hasP1Hex && !hasP2Hex)
            return None;

        double cdrPct = 0.0;
        double cdrP1 = 0.0;
        int minCdFloor = GameDefaults.OfficialMinCooldownFloorMs;
        int? minCdFloorP1 = null;
        int? minCdFloorP2 = null;
        double dmgDotMult = 1.0;
        double dmgDotMultP1 = 1.0;
        double dmgDotMultP2 = 1.0;
        double hpP1 = 1.0;
        double hpP2 = 1.0;
        double offP2 = 1.0;
        double cdrP2 = 0.0;
        int bonusMulticast = 0;
        int bonusMulticastP1 = 0;
        int bonusMulticastP2 = 0;
        int bonusCrit = 0;
        int bonusCritP1 = 0;
        int bonusCritP2 = 0;
        int? critOverride = null;
        int? critOverrideP1 = null;
        int? critOverrideP2 = null;
        double shieldRegenMult = 1.0;
        double shieldRegenMultP1 = 1.0;
        double shieldRegenMultP2 = 1.0;
        int sandstormOffset = 0;
        int freezeInterval = 0;
        int freezeDuration = 0;
        List<PeriodicCombatMutatorEffect>? periodicEffects = null;

        if (rules != null)
        {
            // 1. 预设档位基础敌方倍率（如 ExtremeRoguelike 1.25x）；P0-40 真人同步对称 PvP 严禁单边施加敌方倍率
            if (!isSymmetricHumanPvp && Math.Abs(rules.EnemyStatMultiplier - 1.0) > 1e-6)
            {
                double em = Math.Clamp(rules.EnemyStatMultiplier, 0.25, 10.0);
                hpP2 *= em;
                offP2 *= em;
            }

            // 1b. Phase 1B 全员迷你（AllMini）PvE 野怪分天平滑数值补偿（防玩家 8-10 件迷你大核碾压原版野怪；同步真人 PvP 严禁单边叠加）
            if (!isSymmetricHumanPvp && isPve && rules.CanonicalPrimaryMode == ESpecialModeId.AllMini)
            {
                bool isForceSmall = rules.AllMiniSizePolicy == EAllMiniSizePolicy.ForceSmall;
                double dNorm = Math.Clamp((day - 1) / 9.0, 0.0, 1.0);
                double miniHp = isForceSmall ? (1.35 + dNorm * 1.15) : (1.20 + dNorm * 1.00);       // StepDown 1.2x->2.2x / ForceSmall 1.35x->2.5x
                double miniOff = isForceSmall ? (1.15 + dNorm * 0.50) : (1.10 + dNorm * 0.40);      // StepDown 1.1x->1.5x / ForceSmall 1.15x->1.65x
                double miniCdr = isForceSmall ? (dNorm * 0.18) : (dNorm * 0.15);                    // 0% -> 15% / 18%
                hpP2 *= miniHp;
                offP2 *= miniOff;
                cdrP2 = Math.Min(0.45, cdrP2 + miniCdr);
            }

            // 2. 无尽爬塔 Day 11~99 动态缩放（P0-40 同步真人 PvP 禁止单边缩放；P0-43 异步幽灵按 SourceDay -> TargetDay 相对缩放）
            if (!isSymmetricHumanPvp && rules.IsEndlessEnabled && day > 10)
            {
                if (!isPve && endlessGhostSourceDay.HasValue)
                {
                    var rel = EndlessTowerScaler.ComputeRelativeScaling(endlessGhostSourceDay.Value, day, rules.EndlessMaxDay);
                    hpP2 *= rel.HealthMultiplier;
                    offP2 *= rel.OffenseMultiplier;
                    cdrP2 = Math.Min(EndlessTowerScaler.MaxCooldownReductionPct, cdrP2 + rel.CooldownReductionPct);
                }
                else
                {
                    var scaling = EndlessTowerScaler.Compute(day, rules.EndlessMaxDay);
                    hpP2 *= scaling.EnemyHealthMultiplier;
                    offP2 *= scaling.EnemyOffenseMultiplier;
                    cdrP2 = Math.Min(EndlessTowerScaler.MaxCooldownReductionPct, cdrP2 + scaling.EnemyCooldownReductionPct);
                }
            }

            // 3. 14 条内置突变词条中的战斗钩子（均为双边对称词条，同步 PvP 中完整保留）
            if (rules.HasMutator(MutatorCatalog.TurboFrenzy))
            {
                cdrPct += 0.35;
                minCdFloor = Math.Min(minCdFloor, 500);
                sandstormOffset -= 5000;
            }
            if (rules.HasMutator(MutatorCatalog.GlassCannon))
            {
                hpP1 *= 0.60;
                hpP2 *= 0.60;
                dmgDotMult *= 1.80;
            }
            if (rules.HasMutator(MutatorCatalog.TitanVitality))
            {
                hpP1 *= 2.50;
                hpP2 *= 2.50;
                shieldRegenMult *= 1.50;
                sandstormOffset += 10000;
            }
            if (rules.HasMutator(MutatorCatalog.DoubleTrigger))
            {
                bonusMulticast = Math.Min(2, bonusMulticast + 1);
            }
            if (rules.HasMutator(MutatorCatalog.CritOverload))
            {
                bonusCrit += 50;
                critOverride = 275;
            }
            if (rules.HasMutator(MutatorCatalog.FrozenWasteland))
            {
                freezeInterval = 4000;
                freezeDuration = 1000;
            }

            // 3b. P0-22：通用数据驱动消费自定义 Mod 突变词条（完全按 Rules/Parameters 标准键驱动，零硬编码词条 ID）
            if (rules.MutatorIds is { Count: > 0 })
            {
                foreach (var mid in rules.MutatorIds)
                {
                    if (string.IsNullOrWhiteSpace(mid) || MutatorCatalog.ById.ContainsKey(mid.Trim()))
                        continue;
                    var meta = MutatorCatalog.TryGet(mid, customMutators);
                    if (meta == null) continue;

                    if (MutatorCatalog.TryReadRuleDouble(meta, "cooldownReductionPct", out double cCdr))
                        cdrPct += Math.Clamp(cCdr, -0.5, 0.75);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "minCooldownFloorMs", out double cFloor) && cFloor > 0)
                        minCdFloor = Math.Min(minCdFloor, Math.Clamp((int)Math.Round(cFloor), 500, 1000));
                    if (MutatorCatalog.TryReadRuleDouble(meta, "healthMultiplier", out double cHp) && cHp > 0)
                    {
                        double clampedHp = Math.Clamp(cHp, 0.1, 10.0);
                        hpP1 *= clampedHp;
                        hpP2 *= clampedHp;
                    }
                    if (!isSymmetricHumanPvp && isPve
                        && MutatorCatalog.TryReadRuleDouble(meta, "monsterHealthMultiplier", out double cMhp) && cMhp > 0)
                    {
                        hpP2 *= Math.Clamp(cMhp, 0.25, 5.0);
                    }
                    if (MutatorCatalog.TryReadRuleDouble(meta, "damageAndDotMultiplier", out double cDmg) && cDmg > 0)
                        dmgDotMult *= Math.Clamp(cDmg, 0.1, 10.0);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "shieldAndRegenMultiplier", out double cSh) && cSh > 0)
                        shieldRegenMult *= Math.Clamp(cSh, 0.1, 10.0);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "bonusMulticast", out double cMc))
                        bonusMulticast = Math.Clamp(bonusMulticast + (int)Math.Round(cMc), 0, 2);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "bonusCritChance", out double cCrit))
                        bonusCrit = Math.Clamp(bonusCrit + (int)Math.Round(cCrit), -100, 200);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "critPercentMultiplier", out double cCritPct) && cCritPct >= 100)
                        critOverride = Math.Clamp((int)Math.Round(cCritPct), 100, 500);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "sandstormOffsetMs", out double cSsOff))
                        sandstormOffset += Math.Clamp((int)Math.Round(cSsOff), -25000, 60000);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "sandstormCountdownDeltaMs", out double cSsDelta))
                        sandstormOffset += Math.Clamp((int)Math.Round(cSsDelta), -25000, 60000);
                    if (MutatorCatalog.TryReadRuleDouble(meta, "freezeIntervalMs", out double cFrInt) && cFrInt >= 500
                        && MutatorCatalog.TryReadRuleDouble(meta, "freezeDurationMs", out double cFrDur) && cFrDur > 0)
                    {
                        freezeInterval = freezeInterval > 0 ? Math.Min(freezeInterval, (int)Math.Round(cFrInt)) : (int)Math.Round(cFrInt);
                        freezeDuration = Math.Max(freezeDuration, Math.Clamp((int)Math.Round(cFrDur), 100, 5000));
                    }

                    // 通用周期战斗效果解析（如 combatPeriodicTriggerAfterMs + combatPeriodicIntervalMs + combatBothApplyBurn/Poison/Shield/Heal/Damage/combatAllItemsChargeMsPerTick）
                    int bothBurn = MutatorCatalog.TryReadRuleDouble(meta, "combatBothApplyBurn", out double bb) ? Math.Clamp((int)Math.Round(bb), 0, 500) : 0;
                    int bothPoison = MutatorCatalog.TryReadRuleDouble(meta, "combatBothApplyPoison", out double bp) ? Math.Clamp((int)Math.Round(bp), 0, 500) : 0;
                    int bothShield = MutatorCatalog.TryReadRuleDouble(meta, "combatBothApplyShield", out double bs) ? Math.Clamp((int)Math.Round(bs), 0, 1000) : 0;
                    int bothHeal = MutatorCatalog.TryReadRuleDouble(meta, "combatBothApplyHeal", out double bh) ? Math.Clamp((int)Math.Round(bh), 0, 1000) : 0;
                    int bothDamage = MutatorCatalog.TryReadRuleDouble(meta, "combatBothApplyDamage", out double bd) ? Math.Clamp((int)Math.Round(bd), 0, 500) : 0;
                    int chargeAllMs = MutatorCatalog.TryReadRuleDouble(meta, "combatAllItemsChargeMsPerTick", out double bc) ? Math.Clamp((int)Math.Round(bc), 0, 5000) : 0;

                    if (bothBurn > 0 || bothPoison > 0 || bothShield > 0 || bothHeal > 0 || bothDamage > 0 || chargeAllMs > 0)
                    {
                        int triggerAfter = MutatorCatalog.TryReadRuleDouble(meta, "combatPeriodicTriggerAfterMs", out double ta)
                            ? Math.Clamp((int)Math.Round(ta), 0, 120000)
                            : 0;
                        int interval = MutatorCatalog.TryReadRuleDouble(meta, "combatPeriodicIntervalMs", out double iv)
                            ? Math.Clamp((int)Math.Round(iv), 250, 60000)
                            : 1000;

                        periodicEffects ??= new List<PeriodicCombatMutatorEffect>();
                        periodicEffects.Add(new PeriodicCombatMutatorEffect
                        {
                            SourceMutatorId = meta.Id,
                            TriggerAfterMs = triggerAfter,
                            IntervalMs = interval,
                            BothApplyBurn = bothBurn,
                            BothApplyPoison = bothPoison,
                            BothApplyShield = bothShield,
                            BothApplyHeal = bothHeal,
                            BothApplyDamage = bothDamage,
                            AllItemsChargeMsPerTick = chargeAllMs
                        });
                    }
                }
            }
        }

        // 3c. 海克斯强化双侧独立战斗修正（P0-1 + P1-2）：
        // 个人强化严格隔离到对应持有方（P1 / P2），绝不送给野怪或对手；
        // 明文声明双方/全场对称的环境条款（沙暴偏移、双方生命倍率、双方环境冰冻、双方周期充能）全部采用可交换运算合并，守住锦标赛 P0-40 绝对镜像对称。
        if (hasP1Hex || hasP2Hex)
        {
            var hexP1 = hasP1Hex ? HextechAugmentCatalog.ResolveSummary(activeHextechIds) : HextechActiveSummary.Empty;
            var hexP2 = hasP2Hex ? HextechAugmentCatalog.ResolveSummary(p2HextechIds) : HextechActiveSummary.Empty;

            if (hasP1Hex)
            {
                cdrP1 += hexP1.CooldownReductionPct;
                if (hexP1.MinCooldownFloorMs is > 0 and < GameDefaults.OfficialMinCooldownFloorMs)
                    minCdFloorP1 = minCdFloorP1.HasValue ? Math.Min(minCdFloorP1.Value, hexP1.MinCooldownFloorMs) : hexP1.MinCooldownFloorMs;
                dmgDotMultP1 *= hexP1.DamageAndDotMultiplier;
                hpP1 *= hexP1.SelfHealthMultiplier;
                shieldRegenMultP1 *= hexP1.ShieldAndRegenMultiplier;
                bonusCritP1 += hexP1.BonusCritChance;
                if (hexP1.CritPercentMultiplierOverride.HasValue)
                {
                    critOverrideP1 = critOverrideP1.HasValue
                        ? Math.Max(critOverrideP1.Value, hexP1.CritPercentMultiplierOverride.Value)
                        : hexP1.CritPercentMultiplierOverride.Value;
                }
                bonusMulticastP1 = Math.Min(2, bonusMulticastP1 + hexP1.BonusMulticast);
                if (hexP1.SelfPeriodicAllItemsChargeMs > 0 && hexP1.SelfPeriodicChargeIntervalMs > 0)
                {
                    periodicEffects ??= new List<PeriodicCombatMutatorEffect>();
                    periodicEffects.Add(new PeriodicCombatMutatorEffect
                    {
                        SourceMutatorId = "sys_hextech_charge_p1",
                        TriggerAfterMs = hexP1.SelfPeriodicChargeIntervalMs,
                        IntervalMs = hexP1.SelfPeriodicChargeIntervalMs,
                        AllItemsChargeMsPerTick = hexP1.SelfPeriodicAllItemsChargeMs,
                        TargetSide = 1
                    });
                }
            }

            if (hasP2Hex)
            {
                cdrP2 += hexP2.CooldownReductionPct;
                if (hexP2.MinCooldownFloorMs is > 0 and < GameDefaults.OfficialMinCooldownFloorMs)
                    minCdFloorP2 = minCdFloorP2.HasValue ? Math.Min(minCdFloorP2.Value, hexP2.MinCooldownFloorMs) : hexP2.MinCooldownFloorMs;
                dmgDotMultP2 *= hexP2.DamageAndDotMultiplier;
                hpP2 *= hexP2.SelfHealthMultiplier;
                shieldRegenMultP2 *= hexP2.ShieldAndRegenMultiplier;
                bonusCritP2 += hexP2.BonusCritChance;
                if (hexP2.CritPercentMultiplierOverride.HasValue)
                {
                    critOverrideP2 = critOverrideP2.HasValue
                        ? Math.Max(critOverrideP2.Value, hexP2.CritPercentMultiplierOverride.Value)
                        : hexP2.CritPercentMultiplierOverride.Value;
                }
                bonusMulticastP2 = Math.Min(2, bonusMulticastP2 + hexP2.BonusMulticast);
                if (hexP2.SelfPeriodicAllItemsChargeMs > 0 && hexP2.SelfPeriodicChargeIntervalMs > 0)
                {
                    periodicEffects ??= new List<PeriodicCombatMutatorEffect>();
                    periodicEffects.Add(new PeriodicCombatMutatorEffect
                    {
                        SourceMutatorId = "sys_hextech_charge_p2",
                        TriggerAfterMs = hexP2.SelfPeriodicChargeIntervalMs,
                        IntervalMs = hexP2.SelfPeriodicChargeIntervalMs,
                        AllItemsChargeMsPerTick = hexP2.SelfPeriodicAllItemsChargeMs,
                        TargetSide = 2
                    });
                }
            }

            // 双方/全场明文对称条款（乘法/加法/Min/Max 均满足交换律，P1/P2 互换完全同构）
            double symHpMult = hexP1.SymmetricHealthMultiplier * hexP2.SymmetricHealthMultiplier;
            if (Math.Abs(symHpMult - 1.0) > 1e-6)
            {
                hpP1 *= symHpMult;
                hpP2 *= symHpMult;
            }
            sandstormOffset += hexP1.SandstormOffsetMs + hexP2.SandstormOffsetMs;
            if (hexP1.PeriodicFreezeIntervalMs > 0 && hexP1.PeriodicFreezeDurationMs > 0)
            {
                freezeInterval = freezeInterval > 0 ? Math.Min(freezeInterval, hexP1.PeriodicFreezeIntervalMs) : hexP1.PeriodicFreezeIntervalMs;
                freezeDuration = Math.Max(freezeDuration, hexP1.PeriodicFreezeDurationMs);
            }
            if (hexP2.PeriodicFreezeIntervalMs > 0 && hexP2.PeriodicFreezeDurationMs > 0)
            {
                freezeInterval = freezeInterval > 0 ? Math.Min(freezeInterval, hexP2.PeriodicFreezeIntervalMs) : hexP2.PeriodicFreezeIntervalMs;
                freezeDuration = Math.Max(freezeDuration, hexP2.PeriodicFreezeDurationMs);
            }
            int symChargeMs = Math.Clamp(hexP1.SymmetricPeriodicAllItemsChargeMs + hexP2.SymmetricPeriodicAllItemsChargeMs, 0, 2000);
            int symChargeInterval = (hexP1.SymmetricPeriodicChargeIntervalMs > 0 && hexP2.SymmetricPeriodicChargeIntervalMs > 0)
                ? Math.Min(hexP1.SymmetricPeriodicChargeIntervalMs, hexP2.SymmetricPeriodicChargeIntervalMs)
                : (hexP1.SymmetricPeriodicChargeIntervalMs > 0 ? hexP1.SymmetricPeriodicChargeIntervalMs : hexP2.SymmetricPeriodicChargeIntervalMs);
            if (symChargeMs > 0 && symChargeInterval > 0)
            {
                periodicEffects ??= new List<PeriodicCombatMutatorEffect>();
                periodicEffects.Add(new PeriodicCombatMutatorEffect
                {
                    SourceMutatorId = "sys_hextech_charge",
                    TriggerAfterMs = symChargeInterval,
                    IntervalMs = symChargeInterval,
                    AllItemsChargeMsPerTick = symChargeMs,
                    TargetSide = 0
                });
            }
        }

        // 4. Boss 车轮战 PvE 波次缩放（同步真人 PvP 双保险跳过）
        bool effectiveBossRush = isBossRush || rules?.SpecialModeId == ESpecialModeId.BossRush;
        if (!isSymmetricHumanPvp && effectiveBossRush && isPve)
        {
            int wave = bossRushWave > 0 ? bossRushWave : Math.Max(1, day);
            var cfg = BossRushCatalog.GetWave(wave);
            hpP2 *= cfg.HealthMultiplier;
            offP2 *= cfg.OffenseMultiplier;
        }

        return new CombatModifiers
        {
            CooldownReductionPct = Math.Clamp(cdrPct, 0.0, 0.80),
            CooldownReductionP1Pct = Math.Clamp(cdrP1, 0.0, 0.70),
            MinCooldownFloorMs = NormalizeFloorMs(minCdFloor),
            MinCooldownFloorP1Ms = minCdFloorP1.HasValue && minCdFloorP1.Value > 0 ? NormalizeFloorMs(minCdFloorP1.Value) : null,
            MinCooldownFloorP2Ms = minCdFloorP2.HasValue && minCdFloorP2.Value > 0 ? NormalizeFloorMs(minCdFloorP2.Value) : null,
            DamageAndDotMultiplier = Math.Clamp(dmgDotMult, 0.1, 20.0),
            DamageAndDotMultiplierP1 = Math.Clamp(dmgDotMultP1, 0.1, 20.0),
            DamageAndDotMultiplierP2 = Math.Clamp(dmgDotMultP2, 0.1, 20.0),
            HealthMultiplierP1 = Math.Clamp(hpP1, 0.1, 20.0),
            HealthMultiplierP2 = Math.Clamp(hpP2, 0.1, EndlessTowerScaler.MaxHealthMultiplier * 2.0),
            EnemyHealthCap = EndlessTowerScaler.MaxEnemyHealthCap,
            OffenseMultiplierP2 = Math.Clamp(offP2, 0.1, EndlessTowerScaler.MaxOffenseMultiplier * 2.0),
            CooldownReductionP2Pct = Math.Clamp(cdrP2, 0.0, 0.70),
            BonusMulticastAll = Math.Clamp(bonusMulticast, 0, 2),
            BonusMulticastP1 = Math.Clamp(bonusMulticastP1, 0, 2),
            BonusMulticastP2 = Math.Clamp(bonusMulticastP2, 0, 2),
            BonusCritChance = Math.Clamp(bonusCrit, -100, 200),
            BonusCritChanceP1 = Math.Clamp(bonusCritP1, -100, 200),
            BonusCritChanceP2 = Math.Clamp(bonusCritP2, -100, 200),
            CritPercentMultiplierOverride = critOverride,
            CritPercentMultiplierOverrideP1 = critOverrideP1,
            CritPercentMultiplierOverrideP2 = critOverrideP2,
            ShieldAndRegenMultiplier = Math.Clamp(shieldRegenMult, 0.1, 10.0),
            ShieldAndRegenMultiplierP1 = Math.Clamp(shieldRegenMultP1, 0.1, 10.0),
            ShieldAndRegenMultiplierP2 = Math.Clamp(shieldRegenMultP2, 0.1, 10.0),
            SandstormStartOffsetMs = sandstormOffset,
            SandstormEnabled = true,
            IsEndlessMode = rules?.IsEndlessEnabled == true,
            EndlessOpeningGuardDay = rules?.IsEndlessEnabled == true ? Math.Max(0, day) : 0,
            PeriodicFreezeIntervalMs = freezeInterval,
            PeriodicFreezeDurationMs = freezeDuration,
            PeriodicEffects = periodicEffects != null ? periodicEffects.ToArray() : Array.Empty<PeriodicCombatMutatorEffect>(),
            P1HextechIds = hasP1Hex ? new HashSet<string>(activeHextechIds!, StringComparer.OrdinalIgnoreCase) : null,
            P2HextechIds = hasP2Hex ? new HashSet<string>(p2HextechIds!, StringComparer.OrdinalIgnoreCase) : null,
            MaxDurationMsOverride = rules?.CanonicalPrimaryMode is ESpecialModeId.AllMini or ESpecialModeId.MultiEnchant
                ? CombatSimulator.OfficialCombatSimMaxTimeMs
                : null
        };
    }
}
