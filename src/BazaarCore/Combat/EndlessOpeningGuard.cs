using BazaarCore.Runtime;

namespace BazaarCore.Combat;

/// <summary>
/// 无尽模式 Day 15+ 开局 4 秒对称保护期（无状态纯函数）：
/// 仅对无尽模式且 day >= 15 生效，双方对称。
/// t=0ms 减伤/减控 99%（倍率 0.01），线性衰减至 t=4000ms 为 0%（倍率 1.0）。
/// 仅作用于直接伤害、灼烧/中毒跳伤（不重复削减叠层）、冰冻与减速持续时间；
/// 护盾、充能、再生、加速、治疗与经济/纯增益完全不受影响。
/// </summary>
public static class EndlessOpeningGuard
{
    public const int StartDay = 15;
    public const int DurationMs = 4000;
    public const double MaxReduction = 0.99;

    public static bool IsActive(bool isEndless, int day)
        => isEndless && day >= StartDay;

    public static double GetEffectiveMultiplier(bool isEndless, int day, int timeMs)
    {
        if (!IsActive(isEndless, day) || timeMs >= DurationMs)
            return 1.0;

        double clampedMs = Math.Clamp(timeMs, 0.0, DurationMs);
        double reduction = MaxReduction * Math.Clamp(1.0 - clampedMs / DurationMs, 0.0, 1.0);
        return Math.Clamp(1.0 - reduction, 0.0, 1.0);
    }

    public static double ScaleValue(double value, bool isEndless, int day, int timeMs)
    {
        if (!double.IsFinite(value) || value <= 0.0)
            return 0.0;
        return value * GetEffectiveMultiplier(isEndless, day, timeMs);
    }

    public static int ScaleDurationMs(int durationMs, bool isEndless, int day, int timeMs)
    {
        if (durationMs <= 0)
            return 0;
        return SafeMath.ToSafeInt(
            durationMs * GetEffectiveMultiplier(isEndless, day, timeMs),
            0,
            SafeMath.DefaultCombatMax);
    }
}
