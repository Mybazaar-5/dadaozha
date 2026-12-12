using System;

namespace BazaarCore.Runtime;

/// <summary>
/// 战斗与属性计算的零分配数值安全工具类：提供整型饱和加减、有限双精度转整型与 NaN/Infinity 防护。
/// </summary>
public static class SafeMath
{
    /// <summary>
    /// 战斗状态池与玩家级属性（如无尽高塔血量、护盾/灼烧/剧毒累计池、单次暴击实际伤害、时间毫秒与结构类属性）默认饱和上限（10 亿），
    /// 确保多次累加与乘法缩放绝不触发 int32 符号翻转或下溢。
    /// </summary>
    public const int DefaultCombatMax = 1_000_000_000;

    /// <summary>
    /// 官方《The Bazaar》卡面数值面板硬封顶上限（999,999）：
    /// 适用于卡牌输出量级（伤害/护盾/治疗/灼烧/剧毒/再生/愉悦等）、经济价值（SellPrice / 普通物品与技能 BuyPrice）、
    /// 暴击率/暴伤加成、计数与 Custom_* 属性；严禁用于玩家生命/状态池或冷却/毫秒控制/弹药/连发等结构属性。
    /// </summary>
    public const int CardAttributeCap = 999_999;

    /// <summary>官方卡面数值上限的双精度常量视图（999,999.0），与 <see cref="CardAttributeCap"/> 保持单一真相源。</summary>
    public const double CardAttributeCapDouble = CardAttributeCap;

    /// <summary>
    /// 在 64 位整型域执行求和并饱和钳制到 [min, max]，彻底杜绝 int32 溢出回绕。
    /// </summary>
    public static int SaturatingAddInt(int a, int b, int min = 0, int max = DefaultCombatMax)
    {
        if (max < min) max = min;
        long sum = (long)a + b;
        if (sum < min) return min;
        if (sum > max) return max;
        return (int)sum;
    }

    /// <summary>
    /// 将有限或非有限双精度数安全转换为 [min, max] 范围内的 int：
    /// NaN 回退为 min，+Infinity 饱和到 max，-Infinity 饱和到 min，避免 (int)double.NaN 产生 int.MinValue。
    /// </summary>
    public static int ToSafeInt(
        double value,
        int min = 0,
        int max = DefaultCombatMax,
        MidpointRounding rounding = MidpointRounding.ToEven)
    {
        if (max < min) max = min;
        if (double.IsNaN(value)) return min;
        if (double.IsPositiveInfinity(value)) return max;
        if (double.IsNegativeInfinity(value)) return min;
        double rounded = Math.Round(value, rounding);
        if (rounded <= min) return min;
        if (rounded >= max) return max;
        return (int)rounded;
    }

    /// <summary>
    /// 将双精度数安全钳制至有限区间 [min, max]：NaN 返回 fallback，+Inf 返回 max，-Inf 返回 min。
    /// </summary>
    public static double ClampFinite(double value, double min, double max, double fallback)
    {
        if (max < min) max = min;
        if (double.IsNaN(value))
            return Math.Clamp(fallback, min, max);
        if (double.IsPositiveInfinity(value)) return max;
        if (double.IsNegativeInfinity(value)) return min;
        return Math.Clamp(value, min, max);
    }

    /// <summary>S-05：卡牌/战斗双精度标量属性安全上限（[-1e9, 1e9]），彻底杜绝 NaN/Infinity 清洗后反归零。</summary>
    public const double MaxFiniteAttributeScalar = 1_000_000_000.0;
    public const double MinFiniteAttributeScalar = -1_000_000_000.0;
    public const double MinFiniteMultiplier = 0.001;
    public const double MaxFiniteMultiplier = 1_000.0;

    /// <summary>S-05：钳制双精度属性写入值，遇 NaN/Infinity 或越界自动钳制并上报 Layer 1 异常计数。</summary>
    public static double ClampAttributeDouble(double value, double fallback = 0.0)
    {
        if (!double.IsFinite(value))
        {
            BazaarCore.Combat.CoreAnomalyCounters.RecordNumericSanitized();
            if (double.IsPositiveInfinity(value)) return MaxFiniteAttributeScalar;
            if (double.IsNegativeInfinity(value)) return MinFiniteAttributeScalar;
            return Math.Clamp(fallback, MinFiniteAttributeScalar, MaxFiniteAttributeScalar);
        }
        if (value > MaxFiniteAttributeScalar)
        {
            BazaarCore.Combat.CoreAnomalyCounters.RecordNumericSanitized();
            return MaxFiniteAttributeScalar;
        }
        if (value < MinFiniteAttributeScalar)
        {
            BazaarCore.Combat.CoreAnomalyCounters.RecordNumericSanitized();
            return MinFiniteAttributeScalar;
        }
        return value;
    }

    /// <summary>S-05：钳制双精度乘区写入值（[0.001, 1000]），杜绝连乘 2.0 冲破 Infinity 反归零。</summary>
    public static double ClampMultiplierDouble(double value, double fallback = 1.0)
    {
        if (!double.IsFinite(value))
        {
            BazaarCore.Combat.CoreAnomalyCounters.RecordNumericSanitized();
            if (double.IsPositiveInfinity(value)) return MaxFiniteMultiplier;
            if (double.IsNegativeInfinity(value)) return MinFiniteMultiplier;
            return Math.Clamp(fallback, MinFiniteMultiplier, MaxFiniteMultiplier);
        }
        if (value > MaxFiniteMultiplier)
        {
            BazaarCore.Combat.CoreAnomalyCounters.RecordNumericSanitized();
            return MaxFiniteMultiplier;
        }
        if (value < MinFiniteMultiplier)
        {
            BazaarCore.Combat.CoreAnomalyCounters.RecordNumericSanitized();
            return MinFiniteMultiplier;
        }
        return value;
    }
}
