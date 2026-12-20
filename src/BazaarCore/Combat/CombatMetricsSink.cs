using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using BazaarCore.Runtime;

namespace BazaarCore.Combat;

/// <summary>
/// 伤害构成类型（区分直接伤害、灼烧、剧毒与环境沙暴）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CombatDamageKind
{
    Direct = 0,
    Burn = 1,
    Poison = 2,
    Sandstorm = 3
}

/// <summary>
/// 防御构成类型（五维防御：护盾、最大生命增加、有效治疗、有效再生、有效吸血）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CombatDefenseKind
{
    Shield = 0,
    HealthMaxGain = 1,
    EffectiveHeal = 2,
    EffectiveRegen = 3,
    EffectiveLifesteal = 4
}

/// <summary>
/// 控制与节奏交互类型（减速、冰冻、飞行状态变化、摧毁、加速、充能）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CombatControlKind
{
    Slow = 0,
    Freeze = 1,
    FlyingChanged = 2,
    Destroy = 3,
    Haste = 4,
    Charge = 5
}

/// <summary>
/// 因果触发聚合边效果类型（供 Tooltip 联动行与复盘/竞技场拓扑图消费）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CombatCausalEffectType
{
    Damage = 0,
    Burn = 1,
    Poison = 2,
    Shield = 3,
    Heal = 4,
    Regen = 5,
    Lifesteal = 6,
    HealthMaxGain = 7,
    Haste = 8,
    Slow = 9,
    Freeze = 10,
    Charge = 11,
    FlyingChanged = 12,
    Destroy = 13,
    ForceUse = 14,
    PassiveTrigger = 15
}

/// <summary>
/// 战斗仿真可选零分配流式指标回调接口；传入 null 时普通战斗仅有极轻 null 分支、零额外堆分配。
/// </summary>
public interface ICombatMetricsSink
{
    void OnFightStart(
        string player1Id,
        string player2Id,
        string player1Hero,
        string player2Hero,
        int player1InitialMaxHp,
        int player2InitialMaxHp);

    void OnCardCast(
        int timeMs,
        int sideIndex,
        string cardInstanceId,
        string? templateId,
        bool isSkill,
        int castNumber,
        string? triggerSourceCardId);

    void OnDamage(
        int timeMs,
        int attackerSide,
        int defenderSide,
        CombatDamageKind kind,
        int totalDamage,
        int shieldAbsorbed,
        int hpDamage,
        bool isCrit,
        string? sourceCardId,
        string? triggerSourceCardId);

    void OnDefense(
        int timeMs,
        int sideIndex,
        CombatDefenseKind kind,
        int rawAmount,
        int effectiveAmount,
        bool isCrit,
        string? sourceCardId,
        string? triggerSourceCardId);

    void OnStatusStacksApplied(
        int timeMs,
        int actorSide,
        int targetSide,
        CombatCausalEffectType effectType,
        int stacks,
        bool isCrit,
        string? sourceCardId,
        string? triggerSourceCardId);

    void OnControl(
        int timeMs,
        int actorSide,
        int targetSide,
        CombatControlKind kind,
        int valueOrDurationMs,
        string? sourceCardId,
        string? targetCardId,
        string? triggerSourceCardId);

    void OnFightEnd(
        int durationMs,
        int winnerSide,
        bool isDraw,
        bool isSimultaneousDeath,
        bool isTimeout,
        int player1RemainingHp,
        int player2RemainingHp);
}

/// <summary>
/// 固定 500ms × 120 桶（0–60s）的零分配可复用战斗指标累加器。
/// 单线程复用调用 <see cref="Reset"/> 时，内部桶数组、单卡槽位与因果边字典均原地复用，稳态 0 堆分配。
/// </summary>
public sealed class CombatMetricsSink : ICombatMetricsSink
{
    public const int BucketSizeMs = 500;
    public const int BucketCount = 120;
    public const int HorizonMs = BucketSizeMs * BucketCount; // 60,000ms

    private readonly record struct CausalEdgeKey(
        string SourceCardId,
        string TargetCardId,
        CombatCausalEffectType EffectType);

    internal sealed class SideBuffer
    {
        public readonly double[] DirectDamage = new double[BucketCount];
        public readonly double[] BurnDamage = new double[BucketCount];
        public readonly double[] PoisonDamage = new double[BucketCount];
        public readonly double[] ShieldAbsorbedDamage = new double[BucketCount];
        public readonly double[] HpDamage = new double[BucketCount];
        public readonly double[] SandstormDamageTaken = new double[BucketCount];

        public readonly double[] Shield = new double[BucketCount];
        public readonly double[] HealthMaxGain = new double[BucketCount];
        public readonly double[] EffectiveHeal = new double[BucketCount];
        public readonly double[] EffectiveRegen = new double[BucketCount];
        public readonly double[] EffectiveLifesteal = new double[BucketCount];

        public double TotalDirectDamage;
        public double TotalBurnDamage;
        public double TotalPoisonDamage;
        public double TotalShieldAbsorbedDamage;
        public double TotalHpDamage;
        public double TotalSandstormDamageTaken;

        public double TotalShield;
        public double TotalHealthMaxGain;
        public double TotalEffectiveHeal;
        public double TotalEffectiveRegen;
        public double TotalEffectiveLifesteal;
        public double TotalRawHeal;
        public double TotalRawRegen;
        public double TotalRawLifesteal;

        public double BurnStacksApplied;
        public double PoisonStacksApplied;
        public double RegenStacksApplied;

        public int SlowCount;
        public long SlowMs;
        public int FreezeCount;
        public long FreezeMs;
        public int HasteCount;
        public long HasteMs;
        public int ChargeCount;
        public long ChargeMs;
        public int FlyingChangeCount;
        public int DestroyCount;
        public long ReceivedSlowMs;
        public long ReceivedFreezeMs;
        public int CardsDestroyedReceived;

        public double TotalDamage => TotalDirectDamage + TotalBurnDamage + TotalPoisonDamage;
        public double TotalDefense => TotalShield + TotalHealthMaxGain + TotalEffectiveHeal + TotalEffectiveRegen + TotalEffectiveLifesteal;

        public void Reset()
        {
            Array.Clear(DirectDamage);
            Array.Clear(BurnDamage);
            Array.Clear(PoisonDamage);
            Array.Clear(ShieldAbsorbedDamage);
            Array.Clear(HpDamage);
            Array.Clear(SandstormDamageTaken);

            Array.Clear(Shield);
            Array.Clear(HealthMaxGain);
            Array.Clear(EffectiveHeal);
            Array.Clear(EffectiveRegen);
            Array.Clear(EffectiveLifesteal);

            TotalDirectDamage = 0;
            TotalBurnDamage = 0;
            TotalPoisonDamage = 0;
            TotalShieldAbsorbedDamage = 0;
            TotalHpDamage = 0;
            TotalSandstormDamageTaken = 0;

            TotalShield = 0;
            TotalHealthMaxGain = 0;
            TotalEffectiveHeal = 0;
            TotalEffectiveRegen = 0;
            TotalEffectiveLifesteal = 0;
            TotalRawHeal = 0;
            TotalRawRegen = 0;
            TotalRawLifesteal = 0;

            BurnStacksApplied = 0;
            PoisonStacksApplied = 0;
            RegenStacksApplied = 0;

            SlowCount = 0;
            SlowMs = 0;
            FreezeCount = 0;
            FreezeMs = 0;
            HasteCount = 0;
            HasteMs = 0;
            ChargeCount = 0;
            ChargeMs = 0;
            FlyingChangeCount = 0;
            DestroyCount = 0;
            ReceivedSlowMs = 0;
            ReceivedFreezeMs = 0;
            CardsDestroyedReceived = 0;
        }
    }

    internal struct CardSlot
    {
        public string InstanceId;
        public string? TemplateId;
        public int SideIndex;
        public bool IsSkill;
        public int FirstCastMs;
        public int CastCount;
        public ushort[] CastBuckets;

        public double DirectDamage;
        public double Damage15;
        public double Damage30;
        public double Damage45;
        public double ShieldAbsorbedDamage;
        public double HpDamage;
        public double ShieldGained;
        public double HealthMaxGain;
        public double EffectiveHeal;
        public double EffectiveLifesteal;
        public double Defense15;
        public double Defense30;
        public double Defense45;
        public double RawHeal;
        public double RawLifesteal;
        public double BurnApplied;
        public double PoisonApplied;
        public double RegenApplied;

        public int HasteCount;
        public long HasteMs;
        public int SlowCount;
        public long SlowMs;
        public int FreezeCount;
        public long FreezeMs;
        public int ChargeCount;
        public long ChargeMs;
        public int FlyingChangeCount;
        public int DestroyCount;
    }

    internal struct CausalEdgeSlot
    {
        public string SourceCardId;
        public string TargetCardId;
        public int SourceSide;
        public int TargetSide;
        public CombatCausalEffectType EffectType;
        public int Count;
        public double TotalValue;
        public long TotalDurationMs;
        public int FirstTimeMs;
    }

    private readonly SideBuffer[] _sides = [new SideBuffer(), new SideBuffer()];
    private readonly Dictionary<string, int> _cardIndexById;
    private CardSlot[] _cards;
    private int _cardCount;

    private readonly Dictionary<CausalEdgeKey, int> _edgeIndexByKey;
    private CausalEdgeSlot[] _edges;
    private int _edgeCount;

    /// <summary>是否采集单卡统计与因果触发聚合边（默认 true；纯曲线批量采样可设为 false 进一步省去字典查表）。</summary>
    public bool TrackCardAndEdgeDetails { get; set; }

    public string Player1Id { get; private set; } = string.Empty;
    public string Player2Id { get; private set; } = string.Empty;
    public string Player1Hero { get; private set; } = string.Empty;
    public string Player2Hero { get; private set; } = string.Empty;
    public int Player1InitialMaxHp { get; private set; }
    public int Player2InitialMaxHp { get; private set; }

    public int DurationMs { get; private set; }
    public int WinnerSide { get; private set; }
    public bool IsDraw { get; private set; }
    public bool IsSimultaneousDeath { get; private set; }
    public bool IsTimeout { get; private set; }
    public int Player1RemainingHp { get; private set; }
    public int Player2RemainingHp { get; private set; }

    internal SideBuffer Side1 => _sides[0];
    internal SideBuffer Side2 => _sides[1];
    internal SideBuffer GetSide(int sideIndex) => _sides[sideIndex == 0 ? 0 : 1];
    internal int CardCount => _cardCount;
    internal ReadOnlySpan<CardSlot> CardsSpan => _cards.AsSpan(0, _cardCount);
    internal int EdgeCount => _edgeCount;
    internal ReadOnlySpan<CausalEdgeSlot> EdgesSpan => _edges.AsSpan(0, _edgeCount);

    public CombatMetricsSink(bool trackCardAndEdgeDetails = true, int initialCardCapacity = 24, int initialEdgeCapacity = 64)
    {
        TrackCardAndEdgeDetails = trackCardAndEdgeDetails;
        int cardCap = Math.Max(8, initialCardCapacity);
        int edgeCap = Math.Max(16, initialEdgeCapacity);
        _cardIndexById = new Dictionary<string, int>(cardCap, StringComparer.Ordinal);
        _cards = new CardSlot[cardCap];
        _edgeIndexByKey = new Dictionary<CausalEdgeKey, int>(edgeCap);
        _edges = new CausalEdgeSlot[edgeCap];
    }

    /// <summary>
    /// 零堆分配复位所有桶数组、单卡槽位与因果边索引，供同线程下一次模拟直接复用。
    /// </summary>
    public void Reset()
    {
        _sides[0].Reset();
        _sides[1].Reset();

        for (int i = 0; i < _cardCount; i++)
        {
            if (_cards[i].CastBuckets != null)
                Array.Clear(_cards[i].CastBuckets);
            _cards[i].InstanceId = string.Empty;
            _cards[i].TemplateId = null;
        }
        _cardCount = 0;
        _cardIndexById.Clear();

        for (int i = 0; i < _edgeCount; i++)
        {
            _edges[i].SourceCardId = string.Empty;
            _edges[i].TargetCardId = string.Empty;
        }
        _edgeCount = 0;
        _edgeIndexByKey.Clear();

        Player1Id = string.Empty;
        Player2Id = string.Empty;
        Player1Hero = string.Empty;
        Player2Hero = string.Empty;
        Player1InitialMaxHp = 0;
        Player2InitialMaxHp = 0;
        DurationMs = 0;
        WinnerSide = 0;
        IsDraw = false;
        IsSimultaneousDeath = false;
        IsTimeout = false;
        Player1RemainingHp = 0;
        Player2RemainingHp = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetBucketIndex(int timeMs, out int bucket)
    {
        if ((uint)timeMs < (uint)HorizonMs)
        {
            bucket = timeMs / BucketSizeMs;
            return true;
        }
        if (timeMs == HorizonMs)
        {
            bucket = BucketCount - 1;
            return true;
        }
        bucket = -1;
        return false;
    }

    /// <summary>将指定毫秒时点（0..60000）换算为对应的最大桶下标（闭区间），供 0–Xs 切片查询使用。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HorizonMsToMaxBucketInclusive(int horizonMs)
    {
        if (horizonMs <= 0) return -1;
        if (horizonMs >= HorizonMs) return BucketCount - 1;
        return Math.Clamp((horizonMs - 1) / BucketSizeMs, 0, BucketCount - 1);
    }

    public void OnFightStart(
        string player1Id,
        string player2Id,
        string player1Hero,
        string player2Hero,
        int player1InitialMaxHp,
        int player2InitialMaxHp)
    {
        Player1Id = player1Id;
        Player2Id = player2Id;
        Player1Hero = player1Hero;
        Player2Hero = player2Hero;
        Player1InitialMaxHp = player1InitialMaxHp;
        Player2InitialMaxHp = player2InitialMaxHp;
    }

    public void OnCardCast(
        int timeMs,
        int sideIndex,
        string cardInstanceId,
        string? templateId,
        bool isSkill,
        int castNumber,
        string? triggerSourceCardId)
    {
        if (!TrackCardAndEdgeDetails || string.IsNullOrEmpty(cardInstanceId))
            return;

        int safeSide = sideIndex == 0 ? 0 : 1;
        int idx = GetOrAddCardSlot(cardInstanceId, safeSide, templateId, isSkill);
        ref var slot = ref _cards[idx];
        if (slot.FirstCastMs < 0 || timeMs < slot.FirstCastMs)
            slot.FirstCastMs = timeMs;
        slot.CastCount++;
        if (TryGetBucketIndex(timeMs, out int bucket))
        {
            if (slot.CastBuckets[bucket] < ushort.MaxValue)
                slot.CastBuckets[bucket]++;
        }

        if (!string.IsNullOrEmpty(triggerSourceCardId)
            && !string.Equals(triggerSourceCardId, cardInstanceId, StringComparison.Ordinal))
        {
            int srcSide = ResolveSideForCard(triggerSourceCardId, safeSide);
            RecordEdge(triggerSourceCardId, cardInstanceId, srcSide, safeSide, CombatCausalEffectType.ForceUse, 1.0, 0, timeMs);
        }
    }

    public void OnDamage(
        int timeMs,
        int attackerSide,
        int defenderSide,
        CombatDamageKind kind,
        int totalDamage,
        int shieldAbsorbed,
        int hpDamage,
        bool isCrit,
        string? sourceCardId,
        string? triggerSourceCardId)
    {
        if (totalDamage <= 0) return;

        int safeAttacker = attackerSide == 0 ? 0 : 1;
        int safeDefender = defenderSide == 0 ? 0 : 1;
        bool inHorizon = TryGetBucketIndex(timeMs, out int bucket);

        if (kind == CombatDamageKind.Sandstorm)
        {
            var defBuf = _sides[safeDefender];
            defBuf.TotalSandstormDamageTaken += totalDamage;
            if (inHorizon)
                defBuf.SandstormDamageTaken[bucket] += totalDamage;
            return;
        }

        var atkBuf = _sides[safeAttacker];
        atkBuf.TotalShieldAbsorbedDamage += shieldAbsorbed;
        atkBuf.TotalHpDamage += hpDamage;
        if (inHorizon)
        {
            atkBuf.ShieldAbsorbedDamage[bucket] += shieldAbsorbed;
            atkBuf.HpDamage[bucket] += hpDamage;
        }

        switch (kind)
        {
            case CombatDamageKind.Direct:
                atkBuf.TotalDirectDamage += totalDamage;
                if (inHorizon) atkBuf.DirectDamage[bucket] += totalDamage;
                break;
            case CombatDamageKind.Burn:
                atkBuf.TotalBurnDamage += totalDamage;
                if (inHorizon) atkBuf.BurnDamage[bucket] += totalDamage;
                break;
            case CombatDamageKind.Poison:
                atkBuf.TotalPoisonDamage += totalDamage;
                if (inHorizon) atkBuf.PoisonDamage[bucket] += totalDamage;
                break;
        }

        if (!TrackCardAndEdgeDetails || string.IsNullOrEmpty(sourceCardId))
            return;

        int cardIdx = GetOrAddCardSlot(sourceCardId, safeAttacker);
        ref var card = ref _cards[cardIdx];
        if (kind == CombatDamageKind.Direct)
        {
            card.DirectDamage += totalDamage;
            if ((uint)timeMs < 45_000u)
            {
                card.Damage45 += totalDamage;
                if ((uint)timeMs < 30_000u)
                {
                    card.Damage30 += totalDamage;
                    if ((uint)timeMs < 15_000u)
                        card.Damage15 += totalDamage;
                }
            }
        }
        card.ShieldAbsorbedDamage += shieldAbsorbed;
        card.HpDamage += hpDamage;

        if (!string.IsNullOrEmpty(triggerSourceCardId)
            && !string.Equals(triggerSourceCardId, sourceCardId, StringComparison.Ordinal))
        {
            int trigSide = ResolveSideForCard(triggerSourceCardId, safeAttacker);
            RecordEdge(triggerSourceCardId, sourceCardId, trigSide, safeAttacker, CombatCausalEffectType.Damage, totalDamage, 0, timeMs);
        }
    }

    public void OnDefense(
        int timeMs,
        int sideIndex,
        CombatDefenseKind kind,
        int rawAmount,
        int effectiveAmount,
        bool isCrit,
        string? sourceCardId,
        string? triggerSourceCardId)
    {
        if (rawAmount <= 0 && effectiveAmount <= 0)
            return;

        int safeSide = sideIndex == 0 ? 0 : 1;
        var buf = _sides[safeSide];
        int safeRaw = Math.Max(0, rawAmount);
        int safeEff = Math.Max(0, effectiveAmount);
        bool inHorizon = TryGetBucketIndex(timeMs, out int bucket);

        switch (kind)
        {
            case CombatDefenseKind.Shield:
                buf.TotalShield += safeEff;
                if (inHorizon) buf.Shield[bucket] += safeEff;
                break;
            case CombatDefenseKind.HealthMaxGain:
                buf.TotalHealthMaxGain += safeEff;
                if (inHorizon) buf.HealthMaxGain[bucket] += safeEff;
                break;
            case CombatDefenseKind.EffectiveHeal:
                buf.TotalRawHeal += safeRaw;
                buf.TotalEffectiveHeal += safeEff;
                if (inHorizon && safeEff > 0) buf.EffectiveHeal[bucket] += safeEff;
                break;
            case CombatDefenseKind.EffectiveRegen:
                buf.TotalRawRegen += safeRaw;
                buf.TotalEffectiveRegen += safeEff;
                if (inHorizon && safeEff > 0) buf.EffectiveRegen[bucket] += safeEff;
                break;
            case CombatDefenseKind.EffectiveLifesteal:
                buf.TotalRawLifesteal += safeRaw;
                buf.TotalEffectiveLifesteal += safeEff;
                if (inHorizon && safeEff > 0) buf.EffectiveLifesteal[bucket] += safeEff;
                break;
        }

        if (!TrackCardAndEdgeDetails || string.IsNullOrEmpty(sourceCardId))
            return;

        int cardIdx = GetOrAddCardSlot(sourceCardId, safeSide);
        ref var card = ref _cards[cardIdx];
        int defenseEff = 0;
        switch (kind)
        {
            case CombatDefenseKind.Shield:
                card.ShieldGained += safeEff;
                defenseEff = safeEff;
                break;
            case CombatDefenseKind.HealthMaxGain:
                card.HealthMaxGain += safeEff;
                defenseEff = safeEff;
                break;
            case CombatDefenseKind.EffectiveHeal:
                card.RawHeal += safeRaw;
                card.EffectiveHeal += safeEff;
                defenseEff = safeEff;
                break;
            case CombatDefenseKind.EffectiveLifesteal:
                card.RawLifesteal += safeRaw;
                card.EffectiveLifesteal += safeEff;
                defenseEff = safeEff;
                break;
        }
        if (defenseEff > 0 && (uint)timeMs < 45_000u)
        {
            card.Defense45 += defenseEff;
            if ((uint)timeMs < 30_000u)
            {
                card.Defense30 += defenseEff;
                if ((uint)timeMs < 15_000u)
                    card.Defense15 += defenseEff;
            }
        }

        if (!string.IsNullOrEmpty(triggerSourceCardId)
            && !string.Equals(triggerSourceCardId, sourceCardId, StringComparison.Ordinal))
        {
            var causalType = kind switch
            {
                CombatDefenseKind.Shield => CombatCausalEffectType.Shield,
                CombatDefenseKind.HealthMaxGain => CombatCausalEffectType.HealthMaxGain,
                CombatDefenseKind.EffectiveHeal => CombatCausalEffectType.Heal,
                CombatDefenseKind.EffectiveRegen => CombatCausalEffectType.Regen,
                CombatDefenseKind.EffectiveLifesteal => CombatCausalEffectType.Lifesteal,
                _ => CombatCausalEffectType.PassiveTrigger
            };
            int trigSide = ResolveSideForCard(triggerSourceCardId, safeSide);
            RecordEdge(triggerSourceCardId, sourceCardId, trigSide, safeSide, causalType, safeEff > 0 ? safeEff : safeRaw, 0, timeMs);
        }
    }

    public void OnStatusStacksApplied(
        int timeMs,
        int actorSide,
        int targetSide,
        CombatCausalEffectType effectType,
        int stacks,
        bool isCrit,
        string? sourceCardId,
        string? triggerSourceCardId)
    {
        if (stacks <= 0) return;

        int safeActor = actorSide == 0 ? 0 : 1;
        var buf = _sides[safeActor];
        switch (effectType)
        {
            case CombatCausalEffectType.Burn:
                buf.BurnStacksApplied += stacks;
                break;
            case CombatCausalEffectType.Poison:
                buf.PoisonStacksApplied += stacks;
                break;
            case CombatCausalEffectType.Regen:
                buf.RegenStacksApplied += stacks;
                break;
        }

        if (!TrackCardAndEdgeDetails || string.IsNullOrEmpty(sourceCardId))
            return;

        int cardIdx = GetOrAddCardSlot(sourceCardId, safeActor);
        ref var card = ref _cards[cardIdx];
        switch (effectType)
        {
            case CombatCausalEffectType.Burn:
                card.BurnApplied += stacks;
                break;
            case CombatCausalEffectType.Poison:
                card.PoisonApplied += stacks;
                break;
            case CombatCausalEffectType.Regen:
                card.RegenApplied += stacks;
                break;
        }

        if (!string.IsNullOrEmpty(triggerSourceCardId)
            && !string.Equals(triggerSourceCardId, sourceCardId, StringComparison.Ordinal))
        {
            int trigSide = ResolveSideForCard(triggerSourceCardId, safeActor);
            RecordEdge(triggerSourceCardId, sourceCardId, trigSide, safeActor, effectType, stacks, 0, timeMs);
        }
    }

    public void OnControl(
        int timeMs,
        int actorSide,
        int targetSide,
        CombatControlKind kind,
        int valueOrDurationMs,
        string? sourceCardId,
        string? targetCardId,
        string? triggerSourceCardId)
    {
        int safeActor = actorSide == 0 ? 0 : 1;
        int safeTarget = targetSide == 0 ? 0 : 1;
        var actorBuf = _sides[safeActor];
        var targetBuf = _sides[safeTarget];
        bool isEnvironmentalSelfControl = string.IsNullOrEmpty(sourceCardId) && safeActor == safeTarget;

        switch (kind)
        {
            case CombatControlKind.Slow:
                if (valueOrDurationMs <= 0) return;
                if (!isEnvironmentalSelfControl)
                {
                    actorBuf.SlowCount++;
                    actorBuf.SlowMs += valueOrDurationMs;
                }
                targetBuf.ReceivedSlowMs += valueOrDurationMs;
                break;
            case CombatControlKind.Freeze:
                if (valueOrDurationMs <= 0) return;
                if (!isEnvironmentalSelfControl)
                {
                    actorBuf.FreezeCount++;
                    actorBuf.FreezeMs += valueOrDurationMs;
                }
                targetBuf.ReceivedFreezeMs += valueOrDurationMs;
                break;
            case CombatControlKind.Haste:
                if (valueOrDurationMs <= 0) return;
                actorBuf.HasteCount++;
                actorBuf.HasteMs += valueOrDurationMs;
                break;
            case CombatControlKind.Charge:
                if (valueOrDurationMs <= 0) return;
                actorBuf.ChargeCount++;
                actorBuf.ChargeMs += valueOrDurationMs;
                break;
            case CombatControlKind.FlyingChanged:
                actorBuf.FlyingChangeCount++;
                break;
            case CombatControlKind.Destroy:
                actorBuf.DestroyCount++;
                targetBuf.CardsDestroyedReceived++;
                break;
        }

        if (!TrackCardAndEdgeDetails)
            return;

        if (!string.IsNullOrEmpty(sourceCardId))
        {
            int cardIdx = GetOrAddCardSlot(sourceCardId, safeActor);
            ref var card = ref _cards[cardIdx];
            switch (kind)
            {
                case CombatControlKind.Slow:
                    card.SlowCount++;
                    card.SlowMs += valueOrDurationMs;
                    break;
                case CombatControlKind.Freeze:
                    card.FreezeCount++;
                    card.FreezeMs += valueOrDurationMs;
                    break;
                case CombatControlKind.Haste:
                    card.HasteCount++;
                    card.HasteMs += valueOrDurationMs;
                    break;
                case CombatControlKind.Charge:
                    card.ChargeCount++;
                    card.ChargeMs += valueOrDurationMs;
                    break;
                case CombatControlKind.FlyingChanged:
                    card.FlyingChangeCount++;
                    break;
                case CombatControlKind.Destroy:
                    card.DestroyCount++;
                    break;
            }
        }

        if (!string.IsNullOrEmpty(targetCardId))
        {
            // 确保被作用的卡牌也在卡槽中注册（便于拓扑图和归属映射）
            GetOrAddCardSlot(targetCardId, safeTarget);
        }

        long durationMs = kind is CombatControlKind.Slow or CombatControlKind.Freeze or CombatControlKind.Haste or CombatControlKind.Charge
            ? Math.Max(0, valueOrDurationMs)
            : 0;

        if (!string.IsNullOrEmpty(sourceCardId) && !string.IsNullOrEmpty(targetCardId))
        {
            var mappedEffect = kind switch
            {
                CombatControlKind.Slow => CombatCausalEffectType.Slow,
                CombatControlKind.Freeze => CombatCausalEffectType.Freeze,
                CombatControlKind.Haste => CombatCausalEffectType.Haste,
                CombatControlKind.Charge => CombatCausalEffectType.Charge,
                CombatControlKind.FlyingChanged => CombatCausalEffectType.FlyingChanged,
                CombatControlKind.Destroy => CombatCausalEffectType.Destroy,
                _ => CombatCausalEffectType.PassiveTrigger
            };
            double edgeVal = kind is CombatControlKind.Destroy or CombatControlKind.FlyingChanged ? 1.0 : valueOrDurationMs;
            RecordEdge(sourceCardId, targetCardId, safeActor, safeTarget, mappedEffect, edgeVal, durationMs, timeMs);
        }

        if (!string.IsNullOrEmpty(triggerSourceCardId)
            && !string.IsNullOrEmpty(sourceCardId)
            && !string.Equals(triggerSourceCardId, sourceCardId, StringComparison.Ordinal))
        {
            int trigSide = ResolveSideForCard(triggerSourceCardId, safeActor);
            RecordEdge(triggerSourceCardId, sourceCardId, trigSide, safeActor, CombatCausalEffectType.PassiveTrigger, 1.0, durationMs, timeMs);
        }
    }

    public void OnFightEnd(
        int durationMs,
        int winnerSide,
        bool isDraw,
        bool isSimultaneousDeath,
        bool isTimeout,
        int player1RemainingHp,
        int player2RemainingHp)
    {
        DurationMs = durationMs;
        WinnerSide = winnerSide == 0 ? 0 : 1;
        IsDraw = isDraw;
        IsSimultaneousDeath = isSimultaneousDeath;
        IsTimeout = isTimeout;
        Player1RemainingHp = player1RemainingHp;
        Player2RemainingHp = player2RemainingHp;
    }

    /// <summary>
    /// 从当前累加器构建完整的战斗指标摘要（含 0–60s 累计曲线、单卡统计与因果触发边）。
    /// </summary>
    public CombatMetricsSummary BuildSummary(PlayerState? player1 = null, PlayerState? player2 = null)
    {
        var cardMeta = BuildCardMetadataLookup(player1, player2);
        string p1Id = !string.IsNullOrEmpty(Player1Id) ? Player1Id : (player1?.PlayerId ?? "p1");
        string p2Id = !string.IsNullOrEmpty(Player2Id) ? Player2Id : (player2?.PlayerId ?? "p2");
        string p1Hero = !string.IsNullOrEmpty(Player1Hero) ? Player1Hero : (player1?.Hero ?? string.Empty);
        string p2Hero = !string.IsNullOrEmpty(Player2Hero) ? Player2Hero : (player2?.Hero ?? string.Empty);
        int p1InitHp = Player1InitialMaxHp > 0 ? Player1InitialMaxHp : (player1?.HealthMax ?? 0);
        int p2InitHp = Player2InitialMaxHp > 0 ? Player2InitialMaxHp : (player2?.HealthMax ?? 0);

        bool p1Won = WinnerSide == 0;
        var edges = new List<CausalTriggerEdgeSummary>(_edgeCount);
        var outgoingByCard = new Dictionary<string, List<CausalTriggerEdgeSummary>>(StringComparer.Ordinal);
        var incomingByCard = new Dictionary<string, List<CausalTriggerEdgeSummary>>(StringComparer.Ordinal);

        for (int i = 0; i < _edgeCount; i++)
        {
            ref readonly var e = ref _edges[i];
            cardMeta.TryGetValue(e.SourceCardId, out var srcMeta);
            cardMeta.TryGetValue(e.TargetCardId, out var tgtMeta);
            var summaryEdge = new CausalTriggerEdgeSummary
            {
                SourceCardId = e.SourceCardId,
                TargetCardId = e.TargetCardId,
                SourceCardName = srcMeta.CardName,
                TargetCardName = tgtMeta.CardName,
                SourceSide = e.SourceSide,
                TargetSide = e.TargetSide,
                EffectType = e.EffectType,
                Count = e.Count,
                TotalValue = Math.Round(e.TotalValue, 2),
                TotalDurationMs = e.TotalDurationMs,
                FirstTimeMs = e.FirstTimeMs
            };
            edges.Add(summaryEdge);

            if (!outgoingByCard.TryGetValue(e.SourceCardId, out var outList))
            {
                outList = new List<CausalTriggerEdgeSummary>(4);
                outgoingByCard[e.SourceCardId] = outList;
            }
            outList.Add(summaryEdge);

            if (!incomingByCard.TryGetValue(e.TargetCardId, out var inList))
            {
                inList = new List<CausalTriggerEdgeSummary>(4);
                incomingByCard[e.TargetCardId] = inList;
            }
            inList.Add(summaryEdge);
        }

        edges.Sort(CompareEdgesDescending);

        var cards = new List<CardCombatMetricSummary>(_cardCount);
        for (int i = 0; i < _cardCount; i++)
        {
            ref readonly var c = ref _cards[i];
            cardMeta.TryGetValue(c.InstanceId, out var meta);
            var castBucketsCopy = new int[BucketCount];
            if (c.CastBuckets != null)
            {
                for (int b = 0; b < BucketCount; b++)
                    castBucketsCopy[b] = c.CastBuckets[b];
            }

            outgoingByCard.TryGetValue(c.InstanceId, out var outEdges);
            incomingByCard.TryGetValue(c.InstanceId, out var inEdges);
            outEdges?.Sort(CompareEdgesDescending);
            inEdges?.Sort(CompareEdgesDescending);

            cards.Add(new CardCombatMetricSummary
            {
                InstanceId = c.InstanceId,
                TemplateId = !string.IsNullOrEmpty(c.TemplateId) ? c.TemplateId : meta.TemplateId,
                CardName = meta.CardName ?? (!string.IsNullOrEmpty(c.TemplateId) ? c.TemplateId : c.InstanceId),
                SideIndex = meta.HasMeta ? meta.SideIndex : c.SideIndex,
                IsSkill = meta.HasMeta ? meta.IsSkill : c.IsSkill,
                StartSlot = meta.HasMeta ? meta.StartSlot : -1,
                Tier = meta.Tier,
                Enchantment = meta.Enchantment,
                FirstCastMs = c.FirstCastMs >= 0 ? c.FirstCastMs : null,
                CastCount = c.CastCount,
                CastBuckets = castBucketsCopy,
                DirectDamage = Math.Round(c.DirectDamage, 2),
                ShieldAbsorbedDamage = Math.Round(c.ShieldAbsorbedDamage, 2),
                HpDamage = Math.Round(c.HpDamage, 2),
                ShieldGained = Math.Round(c.ShieldGained, 2),
                HealthMaxGain = Math.Round(c.HealthMaxGain, 2),
                EffectiveHeal = Math.Round(c.EffectiveHeal, 2),
                EffectiveLifesteal = Math.Round(c.EffectiveLifesteal, 2),
                BurnApplied = Math.Round(c.BurnApplied, 2),
                PoisonApplied = Math.Round(c.PoisonApplied, 2),
                RegenApplied = Math.Round(c.RegenApplied, 2),
                HasteCount = c.HasteCount,
                HasteMs = c.HasteMs,
                SlowCount = c.SlowCount,
                SlowMs = c.SlowMs,
                FreezeCount = c.FreezeCount,
                FreezeMs = c.FreezeMs,
                ChargeCount = c.ChargeCount,
                ChargeMs = c.ChargeMs,
                FlyingChangeCount = c.FlyingChangeCount,
                DestroyCount = c.DestroyCount,
                OutgoingEdges = outEdges ?? new List<CausalTriggerEdgeSummary>(0),
                IncomingEdges = inEdges ?? new List<CausalTriggerEdgeSummary>(0)
            });
        }

        cards.Sort(static (a, b) =>
        {
            int sideCmp = a.SideIndex.CompareTo(b.SideIndex);
            if (sideCmp != 0) return sideCmp;
            int skillCmp = a.IsSkill.CompareTo(b.IsSkill);
            if (skillCmp != 0) return skillCmp;
            int slotCmp = a.StartSlot.CompareTo(b.StartSlot);
            if (slotCmp != 0) return slotCmp;
            return string.CompareOrdinal(a.InstanceId, b.InstanceId);
        });

        return new CombatMetricsSummary
        {
            Player1Id = p1Id,
            Player2Id = p2Id,
            WinnerPlayerId = p1Won ? p1Id : p2Id,
            LoserPlayerId = p1Won ? p2Id : p1Id,
            Player1Hero = p1Hero,
            Player2Hero = p2Hero,
            Player1Won = p1Won,
            IsDraw = IsDraw,
            IsSimultaneousDeath = IsSimultaneousDeath,
            IsTimeout = IsTimeout,
            DurationMs = DurationMs,
            Player1InitialMaxHp = p1InitHp,
            Player2InitialMaxHp = p2InitHp,
            Player1RemainingHp = Player1RemainingHp,
            Player2RemainingHp = Player2RemainingHp,
            BucketSizeMs = BucketSizeMs,
            BucketCount = BucketCount,
            Player1 = BuildSideSummary(_sides[0]),
            Player2 = BuildSideSummary(_sides[1]),
            Cards = cards,
            CausalEdges = edges
        };
    }

    /// <summary>
    /// 零二次模拟静态提取器：直接从正式战斗产生的 <see cref="CombatResult"/>（含 <see cref="CombatResult.Events"/>）
    /// 重建与实时 <see cref="CombatMetricsSink"/> 完全同构的每日复盘摘要（时间曲线、单卡统计、因果边、胜负与持续时间）。
    /// </summary>
    public static CombatMetricsSummary ExtractSummaryFromCombatResult(
        CombatResult result,
        PlayerState? player1 = null,
        PlayerState? player2 = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var p1State = player1 ?? result.SimPlayer1;
        var p2State = player2 ?? result.SimPlayer2;

        string p1Id = p1State?.PlayerId ?? string.Empty;
        string p2Id = p2State?.PlayerId ?? string.Empty;

        // 优先从 FightStarted 事件还原权威双边 ID
        for (int i = 0; i < result.Events.Count; i++)
        {
            var ev = result.Events[i];
            if (ev.Type == CombatEventType.FightStarted)
            {
                if (string.IsNullOrEmpty(p1Id) && !string.IsNullOrEmpty(ev.SourcePlayerId))
                    p1Id = ev.SourcePlayerId;
                if (string.IsNullOrEmpty(p2Id) && !string.IsNullOrEmpty(ev.TargetPlayerId))
                    p2Id = ev.TargetPlayerId;
                break;
            }
        }

        if (string.IsNullOrEmpty(p1Id))
            p1Id = !string.IsNullOrEmpty(result.WinnerPlayerId) ? result.WinnerPlayerId : "p1";
        if (string.IsNullOrEmpty(p2Id))
            p2Id = !string.IsNullOrEmpty(result.LoserPlayerId) && !string.Equals(result.LoserPlayerId, p1Id, StringComparison.Ordinal)
                ? result.LoserPlayerId
                : "p2";

        int p1InitHp = p1State?.HealthMax ?? (result.Timeline.Count > 0 ? result.Timeline[0].P1MaxHp : 0);
        int p2InitHp = p2State?.HealthMax ?? (result.Timeline.Count > 0 ? result.Timeline[0].P2MaxHp : 0);
        var cardMeta = BuildCardMetadataLookup(p1State, p2State);

        var sink = new CombatMetricsSink(trackCardAndEdgeDetails: true);
        sink.OnFightStart(
            p1Id,
            p2Id,
            !string.IsNullOrEmpty(result.Player1Hero) ? result.Player1Hero : (p1State?.Hero ?? string.Empty),
            !string.IsNullOrEmpty(result.Player2Hero) ? result.Player2Hero : (p2State?.Hero ?? string.Empty),
            p1InitHp,
            p2InitHp);

        int ResolvePlayerSide(string? playerId, int fallbackSide)
        {
            if (string.IsNullOrEmpty(playerId)) return fallbackSide;
            if (string.Equals(playerId, p1Id, StringComparison.Ordinal)) return 0;
            if (string.Equals(playerId, p2Id, StringComparison.Ordinal)) return 1;
            return fallbackSide;
        }

        int ResolveCardSide(string? cardId, int fallbackSide)
        {
            if (!string.IsNullOrEmpty(cardId) && cardMeta.TryGetValue(cardId, out var m) && m.HasMeta)
                return m.SideIndex;
            return fallbackSide;
        }

        for (int i = 0; i < result.Events.Count; i++)
        {
            var ev = result.Events[i];
            int srcPlayerSide = ResolvePlayerSide(ev.SourcePlayerId, ResolveCardSide(ev.SourceCardInstanceId, 0));
            int tgtPlayerSide = ResolvePlayerSide(ev.TargetPlayerId, ResolveCardSide(ev.TargetCardInstanceId, srcPlayerSide == 0 ? 1 : 0));

            switch (ev.Type)
            {
                case CombatEventType.CardFired:
                    if (!string.IsNullOrEmpty(ev.SourceCardInstanceId))
                    {
                        cardMeta.TryGetValue(ev.SourceCardInstanceId, out var cm);
                        sink.OnCardCast(
                            ev.TimeMs,
                            srcPlayerSide,
                            ev.SourceCardInstanceId,
                            cm.TemplateId,
                            ev.IsSkillSource || cm.IsSkill,
                            Math.Max(1, (int)Math.Round(ev.Value)),
                            ev.TriggerSourceCardInstanceId);
                    }
                    break;

                case CombatEventType.DamageApplied:
                {
                    int total = Math.Max(0, (int)Math.Round(ev.Value));
                    int absorbed = ev.ShieldAbsorbed;
                    int hpDmg = ev.HpDamage;
                    if (absorbed == 0 && hpDmg == 0 && total > 0)
                        hpDmg = total;
                    sink.OnDamage(
                        ev.TimeMs,
                        srcPlayerSide,
                        tgtPlayerSide,
                        CombatDamageKind.Direct,
                        total,
                        absorbed,
                        hpDmg,
                        ev.IsCrit,
                        ev.SourceCardInstanceId,
                        ev.TriggerSourceCardInstanceId);
                    break;
                }

                case CombatEventType.BurnTick:
                {
                    int defSide = ResolvePlayerSide(ev.TargetPlayerId, 1);
                    int atkSide = defSide == 0 ? 1 : 0;
                    int total = Math.Max(0, (int)Math.Round(ev.Value));
                    int absorbed = ev.ShieldAbsorbed;
                    int hpDmg = ev.HpDamage;
                    if (absorbed == 0 && hpDmg == 0 && total > 0)
                        hpDmg = total;
                    sink.OnDamage(ev.TimeMs, atkSide, defSide, CombatDamageKind.Burn, total, absorbed, hpDmg, false, null, null);
                    break;
                }

                case CombatEventType.PoisonTick:
                {
                    int defSide = ResolvePlayerSide(ev.TargetPlayerId, 1);
                    int atkSide = defSide == 0 ? 1 : 0;
                    int total = Math.Max(0, (int)Math.Round(ev.Value));
                    int hpDmg = ev.HpDamage > 0 ? ev.HpDamage : total;
                    sink.OnDamage(ev.TimeMs, atkSide, defSide, CombatDamageKind.Poison, total, ev.ShieldAbsorbed, hpDmg, false, null, null);
                    break;
                }

                case CombatEventType.SandstormTick:
                    if (ev.P1SandstormDamage is > 0)
                        sink.OnDamage(ev.TimeMs, 1, 0, CombatDamageKind.Sandstorm, ev.P1SandstormDamage.Value, ev.P1SandstormShieldAbsorbed, ev.P1SandstormHpDamage, false, null, null);
                    if (ev.P2SandstormDamage is > 0)
                        sink.OnDamage(ev.TimeMs, 0, 1, CombatDamageKind.Sandstorm, ev.P2SandstormDamage.Value, ev.P2SandstormShieldAbsorbed, ev.P2SandstormHpDamage, false, null, null);
                    break;

                case CombatEventType.ShieldApplied:
                {
                    int amt = Math.Max(0, (int)Math.Round(ev.Value));
                    int side = ResolvePlayerSide(ev.TargetPlayerId, srcPlayerSide);
                    sink.OnDefense(ev.TimeMs, side, CombatDefenseKind.Shield, amt, amt, ev.IsCrit, ev.SourceCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;
                }

                case CombatEventType.HealApplied:
                {
                    int raw = Math.Max(0, (int)Math.Round(ev.Value));
                    int eff = Math.Max(0, ev.EffectiveHpRestored ?? raw);
                    int side = ResolvePlayerSide(ev.TargetPlayerId, srcPlayerSide);
                    var defKind = string.Equals(ev.Detail, "Lifesteal", StringComparison.OrdinalIgnoreCase)
                        ? CombatDefenseKind.EffectiveLifesteal
                        : CombatDefenseKind.EffectiveHeal;
                    sink.OnDefense(ev.TimeMs, side, defKind, raw, eff, ev.IsCrit, ev.SourceCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;
                }

                case CombatEventType.RegenTick:
                {
                    int raw = Math.Max(0, (int)Math.Round(ev.Value));
                    int eff = Math.Max(0, ev.EffectiveHpRestored ?? raw);
                    int side = ResolvePlayerSide(ev.TargetPlayerId, 0);
                    sink.OnDefense(ev.TimeMs, side, CombatDefenseKind.EffectiveRegen, raw, eff, false, null, null);
                    break;
                }

                case CombatEventType.PlayerAttributeModified:
                {
                    if (ev.TryGetPlayerAttributeModification(out var attrName, out var prevVal, out var curVal)
                        && attrName.Equals("HealthMax", StringComparison.OrdinalIgnoreCase)
                        && curVal > prevVal)
                    {
                        int gain = (int)Math.Round(curVal - prevVal);
                        if (gain > 0)
                        {
                            int side = ResolvePlayerSide(ev.TargetPlayerId, srcPlayerSide);
                            sink.OnDefense(ev.TimeMs, side, CombatDefenseKind.HealthMaxGain, gain, gain, false, ev.SourceCardInstanceId, ev.TriggerSourceCardInstanceId);
                        }
                    }
                    break;
                }

                case CombatEventType.BurnApplied:
                    sink.OnStatusStacksApplied(ev.TimeMs, srcPlayerSide, tgtPlayerSide, CombatCausalEffectType.Burn, Math.Max(0, (int)Math.Round(ev.Value)), ev.IsCrit, ev.SourceCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.PoisonApplied:
                    sink.OnStatusStacksApplied(ev.TimeMs, srcPlayerSide, tgtPlayerSide, CombatCausalEffectType.Poison, Math.Max(0, (int)Math.Round(ev.Value)), ev.IsCrit, ev.SourceCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.RegenApplied:
                    sink.OnStatusStacksApplied(ev.TimeMs, ResolvePlayerSide(ev.TargetPlayerId, srcPlayerSide), ResolvePlayerSide(ev.TargetPlayerId, srcPlayerSide), CombatCausalEffectType.Regen, Math.Max(0, (int)Math.Round(ev.Value)), ev.IsCrit, ev.SourceCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.SlowApplied:
                    sink.OnControl(ev.TimeMs, ResolveCardSide(ev.SourceCardInstanceId, srcPlayerSide), ResolveCardSide(ev.TargetCardInstanceId, tgtPlayerSide), CombatControlKind.Slow, Math.Max(0, (int)Math.Round(ev.Value)), ev.SourceCardInstanceId, ev.TargetCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.FreezeApplied:
                    sink.OnControl(ev.TimeMs, ResolveCardSide(ev.SourceCardInstanceId, srcPlayerSide), ResolveCardSide(ev.TargetCardInstanceId, tgtPlayerSide), CombatControlKind.Freeze, Math.Max(0, (int)Math.Round(ev.Value)), ev.SourceCardInstanceId, ev.TargetCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.HasteApplied:
                    sink.OnControl(ev.TimeMs, ResolveCardSide(ev.SourceCardInstanceId, srcPlayerSide), ResolveCardSide(ev.TargetCardInstanceId, srcPlayerSide), CombatControlKind.Haste, Math.Max(0, (int)Math.Round(ev.Value)), ev.SourceCardInstanceId, ev.TargetCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.ChargeApplied:
                    sink.OnControl(ev.TimeMs, ResolveCardSide(ev.SourceCardInstanceId, srcPlayerSide), ResolveCardSide(ev.TargetCardInstanceId, srcPlayerSide), CombatControlKind.Charge, Math.Max(0, (int)Math.Round(ev.Value)), ev.SourceCardInstanceId, ev.TargetCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.FlyingChanged:
                    sink.OnControl(ev.TimeMs, ResolveCardSide(ev.SourceCardInstanceId, srcPlayerSide), ResolveCardSide(ev.TargetCardInstanceId, tgtPlayerSide), CombatControlKind.FlyingChanged, (int)Math.Round(ev.Value), ev.SourceCardInstanceId, ev.TargetCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;

                case CombatEventType.CardDestroyed:
                    sink.OnControl(ev.TimeMs, ResolveCardSide(ev.SourceCardInstanceId, srcPlayerSide), ResolveCardSide(ev.TargetCardInstanceId, tgtPlayerSide), CombatControlKind.Destroy, 1, ev.SourceCardInstanceId, ev.TargetCardInstanceId, ev.TriggerSourceCardInstanceId);
                    break;
            }
        }

        int winnerSide = string.Equals(result.WinnerPlayerId, p1Id, StringComparison.Ordinal) ? 0 : 1;
        sink.OnFightEnd(
            result.DurationMs,
            winnerSide,
            result.IsDraw,
            result.IsSimultaneousDeath,
            result.IsTimeout,
            result.Player1RemainingHp,
            result.Player2RemainingHp);

        return sink.BuildSummary(p1State, p2State);
    }

    private int GetOrAddCardSlot(string cardInstanceId, int sideIndex, string? templateId = null, bool isSkill = false)
    {
        if (_cardIndexById.TryGetValue(cardInstanceId, out int existing))
        {
            if (templateId != null && _cards[existing].TemplateId == null)
                _cards[existing].TemplateId = templateId;
            if (isSkill)
                _cards[existing].IsSkill = true;
            return existing;
        }

        int idx = _cardCount++;
        if (idx >= _cards.Length)
            Array.Resize(ref _cards, _cards.Length * 2);

        var reusedBuckets = _cards[idx].CastBuckets ?? new ushort[BucketCount];
        _cards[idx] = new CardSlot
        {
            InstanceId = cardInstanceId,
            TemplateId = templateId,
            SideIndex = sideIndex,
            IsSkill = isSkill,
            FirstCastMs = -1,
            CastBuckets = reusedBuckets
        };
        _cardIndexById[cardInstanceId] = idx;
        return idx;
    }

    private int ResolveSideForCard(string cardInstanceId, int fallbackSide)
    {
        if (_cardIndexById.TryGetValue(cardInstanceId, out int idx))
            return _cards[idx].SideIndex;
        return fallbackSide;
    }

    private void RecordEdge(
        string sourceCardId,
        string targetCardId,
        int sourceSide,
        int targetSide,
        CombatCausalEffectType effectType,
        double value,
        long durationMs,
        int timeMs)
    {
        var key = new CausalEdgeKey(sourceCardId, targetCardId, effectType);
        if (_edgeIndexByKey.TryGetValue(key, out int existing))
        {
            ref var slot = ref _edges[existing];
            slot.Count++;
            slot.TotalValue += value;
            slot.TotalDurationMs += durationMs;
            if (timeMs < slot.FirstTimeMs)
                slot.FirstTimeMs = timeMs;
            return;
        }

        int idx = _edgeCount++;
        if (idx >= _edges.Length)
            Array.Resize(ref _edges, _edges.Length * 2);

        _edges[idx] = new CausalEdgeSlot
        {
            SourceCardId = sourceCardId,
            TargetCardId = targetCardId,
            SourceSide = sourceSide,
            TargetSide = targetSide,
            EffectType = effectType,
            Count = 1,
            TotalValue = value,
            TotalDurationMs = durationMs,
            FirstTimeMs = timeMs
        };
        _edgeIndexByKey[key] = idx;
    }

    private static CombatSideMetricsSummary BuildSideSummary(SideBuffer buf)
    {
        var directCum = BuildCumulativeCurve(buf.DirectDamage);
        var burnCum = BuildCumulativeCurve(buf.BurnDamage);
        var poisonCum = BuildCumulativeCurve(buf.PoisonDamage);
        var totalDmgCum = new double[BucketCount];
        for (int i = 0; i < BucketCount; i++)
            totalDmgCum[i] = Math.Round(directCum[i] + burnCum[i] + poisonCum[i], 2);

        var shieldCum = BuildCumulativeCurve(buf.Shield);
        var hpMaxCum = BuildCumulativeCurve(buf.HealthMaxGain);
        var healCum = BuildCumulativeCurve(buf.EffectiveHeal);
        var regenCum = BuildCumulativeCurve(buf.EffectiveRegen);
        var lsCum = BuildCumulativeCurve(buf.EffectiveLifesteal);
        var totalDefCum = new double[BucketCount];
        for (int i = 0; i < BucketCount; i++)
            totalDefCum[i] = Math.Round(shieldCum[i] + hpMaxCum[i] + healCum[i] + regenCum[i] + lsCum[i], 2);

        return new CombatSideMetricsSummary
        {
            TotalDamageCurve = totalDmgCum,
            DirectDamageCurve = directCum,
            BurnDamageCurve = burnCum,
            PoisonDamageCurve = poisonCum,
            TotalDefenseCurve = totalDefCum,
            ShieldCurve = shieldCum,
            HealthMaxGainCurve = hpMaxCum,
            EffectiveHealCurve = healCum,
            EffectiveRegenCurve = regenCum,
            EffectiveLifestealCurve = lsCum,
            TotalDamage = Math.Round(buf.TotalDamage, 2),
            TotalDirectDamage = Math.Round(buf.TotalDirectDamage, 2),
            TotalBurnDamage = Math.Round(buf.TotalBurnDamage, 2),
            TotalPoisonDamage = Math.Round(buf.TotalPoisonDamage, 2),
            TotalShieldAbsorbedDamage = Math.Round(buf.TotalShieldAbsorbedDamage, 2),
            TotalHpDamage = Math.Round(buf.TotalHpDamage, 2),
            TotalSandstormDamageTaken = Math.Round(buf.TotalSandstormDamageTaken, 2),
            TotalDefense = Math.Round(buf.TotalDefense, 2),
            TotalShield = Math.Round(buf.TotalShield, 2),
            TotalHealthMaxGain = Math.Round(buf.TotalHealthMaxGain, 2),
            TotalEffectiveHeal = Math.Round(buf.TotalEffectiveHeal, 2),
            TotalEffectiveRegen = Math.Round(buf.TotalEffectiveRegen, 2),
            TotalEffectiveLifesteal = Math.Round(buf.TotalEffectiveLifesteal, 2),
            TotalRawHeal = Math.Round(buf.TotalRawHeal, 2),
            TotalRawRegen = Math.Round(buf.TotalRawRegen, 2),
            TotalRawLifesteal = Math.Round(buf.TotalRawLifesteal, 2),
            BurnStacksApplied = Math.Round(buf.BurnStacksApplied, 2),
            PoisonStacksApplied = Math.Round(buf.PoisonStacksApplied, 2),
            RegenStacksApplied = Math.Round(buf.RegenStacksApplied, 2),
            Control = new CombatControlSummary
            {
                SlowCount = buf.SlowCount,
                SlowMs = buf.SlowMs,
                FreezeCount = buf.FreezeCount,
                FreezeMs = buf.FreezeMs,
                HasteCount = buf.HasteCount,
                HasteMs = buf.HasteMs,
                ChargeCount = buf.ChargeCount,
                ChargeMs = buf.ChargeMs,
                FlyingChangeCount = buf.FlyingChangeCount,
                DestroyCount = buf.DestroyCount,
                ReceivedSlowMs = buf.ReceivedSlowMs,
                ReceivedFreezeMs = buf.ReceivedFreezeMs,
                CardsDestroyedReceived = buf.CardsDestroyedReceived
            }
        };
    }

    internal static double[] BuildCumulativeCurve(double[] perBucket)
    {
        var cumulative = new double[BucketCount];
        double running = 0;
        for (int i = 0; i < BucketCount; i++)
        {
            running += perBucket[i];
            cumulative[i] = Math.Round(running, 2);
        }
        return cumulative;
    }

    private readonly record struct CardMetaInfo(
        bool HasMeta,
        string TemplateId,
        string CardName,
        int SideIndex,
        bool IsSkill,
        int StartSlot,
        string Tier,
        string? Enchantment);

    private static Dictionary<string, CardMetaInfo> BuildCardMetadataLookup(PlayerState? p1, PlayerState? p2)
    {
        var map = new Dictionary<string, CardMetaInfo>(StringComparer.Ordinal);

        void CollectSide(PlayerState? side, int sideIndex)
        {
            if (side == null) return;

            void AddCards(List<CardInstance> list, bool isSkill)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var c = list[i];
                    string name = c.Template.Localization?.Title?.Text
                                  ?? (!string.IsNullOrWhiteSpace(c.Template.InternalName) ? c.Template.InternalName : c.Template.Id);
                    map[c.InstanceId] = new CardMetaInfo(
                        HasMeta: true,
                        TemplateId: c.Template.Id,
                        CardName: name,
                        SideIndex: sideIndex,
                        IsSkill: isSkill || string.Equals(c.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase),
                        StartSlot: c.StartSlot,
                        Tier: c.Tier.ToString(),
                        Enchantment: c.Enchantment);
                }
            }

            AddCards(side.Hand.Cards, isSkill: false);
            AddCards(side.Skills, isSkill: true);
            AddCards(side.SocketEffects, isSkill: false);
            AddCards(side.Stash.Cards, isSkill: false);
        }

        CollectSide(p1, 0);
        CollectSide(p2, 1);
        return map;
    }

    private static int CompareEdgesDescending(CausalTriggerEdgeSummary a, CausalTriggerEdgeSummary b)
    {
        int cntCmp = b.Count.CompareTo(a.Count);
        if (cntCmp != 0) return cntCmp;
        int durCmp = b.TotalDurationMs.CompareTo(a.TotalDurationMs);
        if (durCmp != 0) return durCmp;
        int valCmp = b.TotalValue.CompareTo(a.TotalValue);
        if (valCmp != 0) return valCmp;
        int srcCmp = string.CompareOrdinal(a.SourceCardId, b.SourceCardId);
        if (srcCmp != 0) return srcCmp;
        int tgtCmp = string.CompareOrdinal(a.TargetCardId, b.TargetCardId);
        if (tgtCmp != 0) return tgtCmp;
        return a.EffectType.CompareTo(b.EffectType);
    }
}

/// <summary>单侧控制与节奏统计汇总。</summary>
public sealed class CombatControlSummary
{
    public int SlowCount { get; init; }
    public long SlowMs { get; init; }
    public int FreezeCount { get; init; }
    public long FreezeMs { get; init; }
    public int HasteCount { get; init; }
    public long HasteMs { get; init; }
    public int ChargeCount { get; init; }
    public long ChargeMs { get; init; }
    public int FlyingChangeCount { get; init; }
    public int DestroyCount { get; init; }
    public long ReceivedSlowMs { get; init; }
    public long ReceivedFreezeMs { get; init; }
    public int CardsDestroyedReceived { get; init; }
}

/// <summary>单侧 0–60s 累计曲线、堆叠构成与控制统计摘要。</summary>
public sealed class CombatSideMetricsSummary
{
    public double[] TotalDamageCurve { get; init; } = Array.Empty<double>();
    public double[] DirectDamageCurve { get; init; } = Array.Empty<double>();
    public double[] BurnDamageCurve { get; init; } = Array.Empty<double>();
    public double[] PoisonDamageCurve { get; init; } = Array.Empty<double>();

    public double[] TotalDefenseCurve { get; init; } = Array.Empty<double>();
    public double[] ShieldCurve { get; init; } = Array.Empty<double>();
    public double[] HealthMaxGainCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveHealCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveRegenCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveLifestealCurve { get; init; } = Array.Empty<double>();

    public double TotalDamage { get; init; }
    public double TotalDirectDamage { get; init; }
    public double TotalBurnDamage { get; init; }
    public double TotalPoisonDamage { get; init; }
    public double TotalShieldAbsorbedDamage { get; init; }
    public double TotalHpDamage { get; init; }
    public double TotalSandstormDamageTaken { get; init; }

    public double TotalDefense { get; init; }
    public double TotalShield { get; init; }
    public double TotalHealthMaxGain { get; init; }
    public double TotalEffectiveHeal { get; init; }
    public double TotalEffectiveRegen { get; init; }
    public double TotalEffectiveLifesteal { get; init; }
    public double TotalRawHeal { get; init; }
    public double TotalRawRegen { get; init; }
    public double TotalRawLifesteal { get; init; }

    public double BurnStacksApplied { get; init; }
    public double PoisonStacksApplied { get; init; }
    public double RegenStacksApplied { get; init; }

    public CombatControlSummary Control { get; init; } = new();
}

/// <summary>单场因果触发聚合边：(SourceCardId, TargetCardId, EffectType) -> (Count, Value, DurationMs)。</summary>
public sealed class CausalTriggerEdgeSummary
{
    public string SourceCardId { get; init; } = string.Empty;
    public string TargetCardId { get; init; } = string.Empty;
    public string? SourceCardName { get; init; }
    public string? TargetCardName { get; init; }
    public int SourceSide { get; init; }
    public int TargetSide { get; init; }
    public CombatCausalEffectType EffectType { get; init; }
    public int Count { get; init; }
    public double TotalValue { get; init; }
    public long TotalDurationMs { get; init; }
    public int FirstTimeMs { get; init; }
}

/// <summary>单场内单张卡牌的发动、输出、防御、控制与因果联动摘要。</summary>
public sealed class CardCombatMetricSummary
{
    public string InstanceId { get; init; } = string.Empty;
    public string? TemplateId { get; init; }
    public string CardName { get; init; } = string.Empty;
    public int SideIndex { get; init; }
    public bool IsSkill { get; init; }
    public int StartSlot { get; init; } = -1;
    public string? Tier { get; init; }
    public string? Enchantment { get; init; }

    public int? FirstCastMs { get; init; }
    public int CastCount { get; init; }
    /// <summary>按 500ms 桶记录的 0–60s 施放次数，供零二次模拟快速查询任意 0–Xs 触发次数。</summary>
    public int[] CastBuckets { get; init; } = Array.Empty<int>();

    public double DirectDamage { get; init; }
    public double ShieldAbsorbedDamage { get; init; }
    public double HpDamage { get; init; }
    public double ShieldGained { get; init; }
    public double HealthMaxGain { get; init; }
    public double EffectiveHeal { get; init; }
    public double EffectiveLifesteal { get; init; }
    public double BurnApplied { get; init; }
    public double PoisonApplied { get; init; }
    public double RegenApplied { get; init; }

    public int HasteCount { get; init; }
    public long HasteMs { get; init; }
    public int SlowCount { get; init; }
    public long SlowMs { get; init; }
    public int FreezeCount { get; init; }
    public long FreezeMs { get; init; }
    public int ChargeCount { get; init; }
    public long ChargeMs { get; init; }
    public int FlyingChangeCount { get; init; }
    public int DestroyCount { get; init; }

    public List<CausalTriggerEdgeSummary> OutgoingEdges { get; init; } = new();
    public List<CausalTriggerEdgeSummary> IncomingEdges { get; init; } = new();

    /// <summary>返回 0 至 <paramref name="horizonMs"/> 毫秒内的累计发动次数。</summary>
    public int GetCastsUpToMs(int horizonMs)
    {
        if (CastBuckets.Length == 0 || horizonMs <= 0)
            return 0;
        if (horizonMs >= CombatMetricsSink.HorizonMs)
            return CastCount;
        int maxBucket = Math.Min(CastBuckets.Length - 1, CombatMetricsSink.HorizonMsToMaxBucketInclusive(horizonMs));
        int total = 0;
        for (int i = 0; i <= maxBucket; i++)
            total += CastBuckets[i];
        return total;
    }
}

/// <summary>
/// 单场完整战斗指标摘要（既可由实时 <see cref="CombatMetricsSink.BuildSummary"/> 生成，
/// 也可由 <see cref="CombatMetricsSink.ExtractSummaryFromCombatResult"/> 在正式战斗后零二次模拟提取）。
/// </summary>
public sealed class CombatMetricsSummary
{
    public string Player1Id { get; init; } = string.Empty;
    public string Player2Id { get; init; } = string.Empty;
    public string WinnerPlayerId { get; init; } = string.Empty;
    public string LoserPlayerId { get; init; } = string.Empty;
    public string Player1Hero { get; init; } = string.Empty;
    public string Player2Hero { get; init; } = string.Empty;
    public bool Player1Won { get; init; }
    public bool IsDraw { get; init; }
    public bool IsSimultaneousDeath { get; init; }
    public bool IsTimeout { get; init; }
    public int DurationMs { get; init; }

    public int Player1InitialMaxHp { get; init; }
    public int Player2InitialMaxHp { get; init; }
    public int Player1RemainingHp { get; init; }
    public int Player2RemainingHp { get; init; }

    public int BucketSizeMs { get; init; } = CombatMetricsSink.BucketSizeMs;
    public int BucketCount { get; init; } = CombatMetricsSink.BucketCount;

    public CombatSideMetricsSummary Player1 { get; init; } = new();
    public CombatSideMetricsSummary Player2 { get; init; } = new();
    public List<CardCombatMetricSummary> Cards { get; init; } = new();
    public List<CausalTriggerEdgeSummary> CausalEdges { get; init; } = new();
}
