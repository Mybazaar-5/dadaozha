using System;
using BazaarCore.Engine;
using BazaarCore.Models;
using Xunit;

namespace BazaarCore.Tests;

public class BossRush50WavesRegressionTests
{
    [Fact]
    public void BossRushCatalog_Supports10_30_50WaveTiers_AndSmoothScalingUpTo50()
    {
        Assert.Equal(10, BossRushCatalog.StandardTotalWaves);
        Assert.Equal(30, BossRushCatalog.AdvancedTotalWaves);
        Assert.Equal(50, BossRushCatalog.MaxTotalWaves);

        double prevHp = 0;
        for (int w = 1; w <= 50; w++)
        {
            var cfg = BossRushCatalog.GetWave(w);
            Assert.Equal(w, cfg.Wave);
            Assert.True(cfg.HealthMultiplier >= prevHp, $"Wave {w} HP multiplier regressed");
            Assert.True(cfg.HealthMultiplier <= EndlessTowerScaler.MaxHealthMultiplier);
            Assert.True(cfg.OffenseMultiplier <= EndlessTowerScaler.MaxOffenseMultiplier);
            Assert.Equal(w % 5 == 0, cfg.IsMilestonePvpWave);
            if (w >= 11)
            {
                Assert.Equal(CardTier.Legendary, cfg.MinimumEquipmentTier);
            }
            prevHp = cfg.HealthMultiplier;
        }
    }

    [Fact]
    public void BossRushCatalog_SkillCapHardCappedAt20_AndEvery5thWaveMountsWhitelistHextech()
    {
        for (int w = 1; w <= 60; w++)
        {
            int cap = BossRushCatalog.GetBossTotalSkillCapForWave(w);
            Assert.InRange(cap, 0, 20);
            if (w < 6) Assert.Equal(0, cap);
            else if (w <= 10) Assert.Equal(8, cap);
            else if (w <= 20) Assert.Equal(12, cap);
            else if (w <= 30) Assert.Equal(16, cap);
            else Assert.Equal(20, cap);

            int hexCount = BossRushCatalog.GetBossCombatHextechCountForWave(w);
            if (w < 10 || w % 5 != 0)
            {
                Assert.Equal(0, hexCount);
            }
            else if (w < 30)
            {
                Assert.Equal(1, hexCount);
            }
            else
            {
                Assert.Equal(2, hexCount);
            }
        }
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(30, 30)]
    [InlineData(50, 50)]
    [InlineData(99, 50)]
    public void CustomRunRuleSet_SanitizesBossRushTotalWaves_AndSupportsEndlessCompat(int requested, int expected)
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.BossRush,
            BossRushTotalWaves = requested,
            IsEndless = true
        }.CloneNormalized();

        Assert.Equal(expected, rules.BossRushTotalWaves);
        Assert.True(rules.IsEndlessEnabled);
    }
}
