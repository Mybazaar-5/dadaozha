using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

[Collection("GlobalStaticState")]
public sealed class EndlessOpeningGuardTests
{
    private const string DamageItemId = "00ab28d4-c3d2-420e-ba71-b88bc29f4834"; // Aila Chibi
    private const string HealItemId = "01f6e150-ba23-429c-a43b-2508f63fc798";   // Myrrh
    private const string HasteItemId = "11c2fbfe-ce9f-4007-99ac-5e37a9ba7dca";  // Micro Mach (TTargetCardSelf)
    private const string ShieldItemId = "02d7a406-a6eb-4b46-8975-1f69b0fde428"; // Security Blanket

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private static PlayerState MakePlayer(string id, int maxHp = 50000)
        => new(id, id, "Vanessa", initialHealthMax: maxHp, unlockedHandSlots: 10);

    private static CardInstance MakeCard(string tplId, string instId, int cooldownMs = 1000, string? attrOverride = null, double attrVal = 0)
    {
        var tpl = Repo.GetCard(tplId);
        Assert.NotNull(tpl);
        var ci = new CardInstance(tpl!, CardTier.Bronze, null, instId);
        ci.ModifyAttribute("CooldownMax", "Set", cooldownMs, DurationTarget.Permanent);
        if (attrOverride != null)
            ci.ModifyAttribute(attrOverride, "Set", attrVal, DurationTarget.Permanent);
        return ci;
    }

    [Theory]
    [InlineData(-100, 0.01)]
    [InlineData(0, 0.01)]
    [InlineData(2000, 0.505)]
    [InlineData(3999, 1.0 - 0.99 / 4000.0)]
    [InlineData(4000, 1.0)]
    [InlineData(6000, 1.0)]
    public void CurveMath_LinearDecayFrom99PctToZero(int timeMs, double expected)
    {
        double actual = EndlessOpeningGuard.GetEffectiveMultiplier(isEndless: true, day: 15, timeMs: timeMs);
        Assert.InRange(actual, expected - 1e-9, expected + 1e-9);
    }

    [Theory]
    [InlineData(false, 15, 0)]
    [InlineData(false, 25, 1000)]
    [InlineData(true, 1, 0)]
    [InlineData(true, 14, 0)]
    [InlineData(true, 14, 2000)]
    public void InactiveScope_IsStrictNoOp(bool isEndless, int day, int timeMs)
    {
        Assert.False(EndlessOpeningGuard.IsActive(isEndless, day));
        Assert.Equal(1.0, EndlessOpeningGuard.GetEffectiveMultiplier(isEndless, day, timeMs));
        Assert.Equal(2000, EndlessOpeningGuard.ScaleDurationMs(2000, isEndless, day, timeMs));
        Assert.Equal(500.0, EndlessOpeningGuard.ScaleValue(500.0, isEndless, day, timeMs));
    }

    [Fact]
    public void FromRulesAndDay_PropagatesEndlessFlagOnlyForEndlessMode()
    {
        var nonEndless = new CustomRunRuleSet { IsEndless = false };
        var mNon = CombatModifiers.FromRulesAndDay(nonEndless, day: 16, isBossRush: false, isPve: false);
        Assert.False(mNon.IsEndlessMode);
        Assert.False(EndlessOpeningGuard.IsActive(mNon.IsEndlessMode, mNon.EndlessOpeningGuardDay));

        var endless = new CustomRunRuleSet { IsEndless = true };
        var m14 = CombatModifiers.FromRulesAndDay(endless, day: 14, isBossRush: false, isPve: false);
        Assert.True(m14.IsEndlessMode);
        Assert.False(EndlessOpeningGuard.IsActive(m14.IsEndlessMode, m14.EndlessOpeningGuardDay));

        var m15 = CombatModifiers.FromRulesAndDay(endless, day: 15, isBossRush: false, isPve: false);
        Assert.True(m15.IsEndlessMode);
        Assert.True(EndlessOpeningGuard.IsActive(m15.IsEndlessMode, m15.EndlessOpeningGuardDay));
        Assert.True(m15.HasAnyCombatOverride);
    }

    [Fact]
    public void DirectDamage_SymmetricallyMitigatedDuringOpening4s_AndFullAfter4s()
    {
        var p1 = MakePlayer("player");
        var p2 = MakePlayer("opponent");
        p1.Hand.TryAddAuto(MakeCard(DamageItemId, "p1_w", cooldownMs: 1000, "DamageAmount", 1000));
        p2.Hand.TryAddAuto(MakeCard(DamageItemId, "p2_w", cooldownMs: 1000, "DamageAmount", 1000));

        var modOff = new CombatModifiers { IsEndlessMode = false, EndlessOpeningGuardDay = 15, SandstormEnabled = false, MaxDurationMsOverride = 6000 };
        var modOn = new CombatModifiers { IsEndlessMode = true, EndlessOpeningGuardDay = 15, SandstormEnabled = false, MaxDurationMsOverride = 6000 };

        var resOff = CombatSimulator.Simulate(Repo, p1, p2, seed: 1, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOff, sandstormEnabled: false);
        var resOn = CombatSimulator.Simulate(Repo, p1, p2, seed: 1, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOn, sandstormEnabled: false);

        var p1EarlyOffEvents = resOff.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs < 4000 && e.TargetPlayerId == "opponent").ToList();
        var p2EarlyOffEvents = resOff.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs < 4000 && e.TargetPlayerId == "player").ToList();
        Assert.NotEmpty(p1EarlyOffEvents);
        Assert.Equal(p1EarlyOffEvents.Count, p2EarlyOffEvents.Count);

        foreach (var t in p1EarlyOffEvents.Select(e => e.TimeMs).Distinct())
        {
            var off1 = p1EarlyOffEvents.Where(e => e.TimeMs == t).Sum(e => e.Value);
            var off2 = p2EarlyOffEvents.Where(e => e.TimeMs == t).Sum(e => e.Value);
            var on1 = resOn.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs == t && e.TargetPlayerId == "opponent").Sum(e => e.Value);
            var on2 = resOn.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs == t && e.TargetPlayerId == "player").Sum(e => e.Value);
            Assert.Equal(off1, off2);
            double mult = EndlessOpeningGuard.GetEffectiveMultiplier(true, 15, t);
            int expected = (int)Math.Round(off1 * mult);
            Assert.InRange(on1, expected - 2, expected + 2);
            Assert.Equal(on1, on2); // 严格对称
        }

        // t>=4000ms 恢复全额伤害
        var p1PostOff = resOff.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs >= 4000 && e.TargetPlayerId == "opponent").Sum(e => e.Value);
        var p1PostOn = resOn.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs >= 4000 && e.TargetPlayerId == "opponent").Sum(e => e.Value);
        var p2PostOn = resOn.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs >= 4000 && e.TargetPlayerId == "player").Sum(e => e.Value);
        Assert.True(p1PostOff > 0);
        Assert.Equal(p1PostOff, p1PostOn);
        Assert.Equal(p1PostOn, p2PostOn);
    }

    [Fact]
    public void BurnAndPoison_StacksUntouched_TickDamageMitigatedOnlyDuringOpening4s_NoDoubleDip()
    {
        var p1 = MakePlayer("player");
        var p2 = MakePlayer("opponent");
        var dotEffect = new PeriodicCombatMutatorEffect
        {
            SourceMutatorId = "test_dot",
            TriggerAfterMs = 0,
            IntervalMs = 60000,
            BothApplyBurn = 1000,
            BothApplyPoison = 1000,
        };

        var modOn = new CombatModifiers
        {
            IsEndlessMode = true,
            EndlessOpeningGuardDay = 15,
            SandstormEnabled = false,
            MaxDurationMsOverride = 4500,
            PeriodicEffects = new[] { dotEffect },
        };
        var resOn = CombatSimulator.Simulate(Repo, p1, p2, seed: 2, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOn, sandstormEnabled: false);

        // t=500ms Burn tick: mult = 1 - 0.99 * (3500/4000) = 0.13375 -> ~134 (vs unmitigated 1000)
        var b1Early = resOn.Events.First(e => e.Type == CombatEventType.BurnTick && e.TimeMs == 500 && e.TargetPlayerId == "player").Value;
        var b2Early = resOn.Events.First(e => e.Type == CombatEventType.BurnTick && e.TimeMs == 500 && e.TargetPlayerId == "opponent").Value;
        Assert.InRange(b1Early, 130, 140);
        Assert.Equal(b1Early, b2Early);

        // t=1000ms Poison tick: mult = 0.2575 -> ~258 (层数保持 1000，无二次削减)
        var psn1Early = resOn.Events.First(e => e.Type == CombatEventType.PoisonTick && e.TimeMs == 1000 && e.TargetPlayerId == "player").Value;
        var psn2Early = resOn.Events.First(e => e.Type == CombatEventType.PoisonTick && e.TimeMs == 1000 && e.TargetPlayerId == "opponent").Value;
        Assert.InRange(psn1Early, 255, 260);
        Assert.Equal(psn1Early, psn2Early);

        // t=4000ms Poison tick: 完整恢复到 1000 点
        var psn1Post = resOn.Events.First(e => e.Type == CombatEventType.PoisonTick && e.TimeMs == 4000 && e.TargetPlayerId == "player").Value;
        var psn2Post = resOn.Events.First(e => e.Type == CombatEventType.PoisonTick && e.TimeMs == 4000 && e.TargetPlayerId == "opponent").Value;
        Assert.Equal(1000, psn1Post);
        Assert.Equal(1000, psn2Post);
    }

    [Fact]
    public void PeriodicFreeze_SymmetricallyMitigatedDuringOpening4s_AndFullAfter4s_NoZeroMsCrash()
    {
        var p1 = MakePlayer("player");
        var p2 = MakePlayer("opponent");
        p1.Hand.TryAddAuto(MakeCard(DamageItemId, "p1_w", cooldownMs: 1000));
        p2.Hand.TryAddAuto(MakeCard(DamageItemId, "p2_w", cooldownMs: 1000));

        var modOff = new CombatModifiers
        {
            IsEndlessMode = false,
            EndlessOpeningGuardDay = 15,
            SandstormEnabled = false,
            PeriodicFreezeIntervalMs = 2000,
            PeriodicFreezeDurationMs = 2000,
            MaxDurationMsOverride = 5000,
        };
        var modOn = new CombatModifiers
        {
            IsEndlessMode = true,
            EndlessOpeningGuardDay = 15,
            SandstormEnabled = false,
            PeriodicFreezeIntervalMs = 2000,
            PeriodicFreezeDurationMs = 2000,
            MaxDurationMsOverride = 5000,
        };

        var resOff = CombatSimulator.Simulate(Repo, p1, p2, seed: 3, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOff, sandstormEnabled: false);
        var resOn = CombatSimulator.Simulate(Repo, p1, p2, seed: 3, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOn, sandstormEnabled: false);

        var frzOff2s = resOff.Events.First(e => e.Type == CombatEventType.FreezeApplied && e.TimeMs == 2000).Value;
        var frzOn2s = resOn.Events.First(e => e.Type == CombatEventType.FreezeApplied && e.TimeMs == 2000).Value;
        Assert.Equal(2000, frzOff2s);
        // t=2000ms: mult = 0.505 -> 1010ms
        Assert.InRange(frzOn2s, 1008, 1012);

        // t=4000ms 恢复全额冰冻时间
        var frzOn4s = resOn.Events.First(e => e.Type == CombatEventType.FreezeApplied && e.TimeMs == 4000).Value;
        Assert.Equal(2000, frzOn4s);
        Assert.All(resOn.Events.Where(e => e.Type == CombatEventType.FreezeApplied), e => Assert.True(e.Value >= 0));
    }

    [Fact]
    public void Shield_Heal_Regen_Haste_Are100PctUntouchedDuringOpening4s()
    {
        var p1 = MakePlayer("player", maxHp: 50000);
        p1.CurrentHealth = 40000;
        p1.Attributes["HealthRegen"] = 300;
        var p2 = MakePlayer("opponent", maxHp: 50000);

        p1.Hand.TryAddAuto(MakeCard(ShieldItemId, "p1_s", cooldownMs: 1000));
        p1.Hand.TryAddAuto(MakeCard(HealItemId, "p1_h", cooldownMs: 1000));
        p1.Hand.TryAddAuto(MakeCard(HasteItemId, "p1_hs", cooldownMs: 1000));

        var modOff = new CombatModifiers { IsEndlessMode = false, EndlessOpeningGuardDay = 15, SandstormEnabled = false, MaxDurationMsOverride = 2500 };
        var modOn = new CombatModifiers { IsEndlessMode = true, EndlessOpeningGuardDay = 15, SandstormEnabled = false, MaxDurationMsOverride = 2500 };

        var resOff = CombatSimulator.Simulate(Repo, p1, p2, seed: 4, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOff, sandstormEnabled: false);
        var resOn = CombatSimulator.Simulate(Repo, p1, p2, seed: 4, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: modOn, sandstormEnabled: false);

        foreach (var evType in new[] { CombatEventType.ShieldApplied, CombatEventType.HealApplied, CombatEventType.HasteApplied, CombatEventType.RegenTick })
        {
            var offSum = resOff.Events.Where(e => e.Type == evType && e.TimeMs < 4000).Sum(e => e.Value);
            var onSum = resOn.Events.Where(e => e.Type == evType && e.TimeMs < 4000).Sum(e => e.Value);
            Assert.True(offSum > 0, $"Expected {evType} events in opening 4s");
            Assert.Equal(offSum, onSum);
        }
    }

    [Fact]
    public void ZeroAndNegativeInputs_NeverCrashOrProduceNegativeValues()
    {
        Assert.Equal(0, EndlessOpeningGuard.ScaleDurationMs(0, true, 15, 0));
        Assert.Equal(0, EndlessOpeningGuard.ScaleDurationMs(-500, true, 15, 0));
        Assert.Equal(0.0, EndlessOpeningGuard.ScaleValue(double.NaN, true, 15, 0));
        Assert.Equal(0.0, EndlessOpeningGuard.ScaleValue(double.PositiveInfinity, true, 15, 0));
        Assert.Equal(0.0, EndlessOpeningGuard.ScaleValue(-100.0, true, 15, 0));
    }
}
