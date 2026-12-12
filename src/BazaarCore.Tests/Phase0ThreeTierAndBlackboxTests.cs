using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BazaarCore.Combat;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Diagnostics;
using BazaarServer.Game;
using BazaarServer.Mods;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Phase 0 契约门禁测试：
/// 1. 三层模式架构 + 独立视觉 Mod 0 污染旁路 + 5 处串池/串榜漏洞根治；
/// 2. 战斗安全防线（S-01 ~ S-08）与 Forensic 离线追踪；
/// 3. 黑匣子 v2 飞行记录与确定性回放 0-Diff 门禁。
/// </summary>
public sealed class Phase0ThreeTierAndBlackboxTests
{
    [Fact]
    public void ThreeTierCatalog_LegacyAliasesAndEndlessClamping_AreCanonical()
    {
        var legacyEndless = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.EndlessTower };
        var normEndless = legacyEndless.CloneNormalized();
        Assert.Equal(ESpecialModeId.Standard, normEndless.CanonicalPrimaryMode);
        Assert.True(normEndless.IsEndlessEnabled);

        var bossEndless = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.BossRush, IsEndless = true };
        var normBossEndless = bossEndless.CloneNormalized();
        Assert.Equal(ESpecialModeId.BossRush, normBossEndless.CanonicalPrimaryMode);
        Assert.True(normBossEndless.IsEndlessEnabled);

        var dailyWithEndless = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.DailyChallenge, IsEndless = true };
        Assert.False(dailyWithEndless.CloneNormalized().IsEndlessEnabled);

        var sandboxWithEndless = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.SandboxLab, IsEndless = true };
        Assert.False(sandboxWithEndless.CloneNormalized().IsEndlessEnabled);
    }

    [Fact]
    public void ThreeTierIsolation_AllFiveHistoricalLeaksAreSealed()
    {
        // 漏洞 1/2：EnhancedFun / ExtremeRoguelike / Custom 绝不回落到 season:2:ranked（写入空集、查询拒绝）
        Assert.Empty(GameModeCatalog.ResolveLeaderboardWriteBoardKeys("EnhancedFun", "Vanessa", "2", () => "2026-12-12"));
        Assert.Empty(GameModeCatalog.ResolveLeaderboardWriteBoardKeys("ExtremeRoguelike", "Vanessa", "2", () => "2026-12-12"));
        Assert.Empty(GameModeCatalog.ResolveLeaderboardWriteBoardKeys("Custom", "Vanessa", "2", () => "2026-12-12"));
        Assert.Null(GameModeCatalog.ResolveLeaderboardQueryBoardKey("EnhancedFun", "", "2", "season", () => "2026-12-12", out _, out _));
        Assert.Null(GameModeCatalog.ResolveLeaderboardQueryBoardKey("ExtremeRoguelike", "", "2", "season", () => "2026-12-12", out _, out _));
        Assert.Null(GameModeCatalog.ResolveLeaderboardQueryBoardKey("Custom", "", "2", "season", () => "2026-12-12", out _, out _));

        // 组合榜 (Mode, IsEndless) 正常解析且独立于 ranked
        string? bossEndlessBoard = GameModeCatalog.ResolveLeaderboardQueryBoardKey("boss_rush+endless", "", "2", "season", () => "2026-12-12", out _, out _);
        Assert.NotNull(bossEndlessBoard);
        Assert.Contains("boss_rush", bossEndlessBoard!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("endless", bossEndlessBoard!, StringComparison.OrdinalIgnoreCase);

        // 漏洞 3：HextechAugments 必须拥有独立镜像池分区，不与 Standard 混池
        var hexRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        Assert.Equal("hextech", hexRules.ResolveGhostPoolPartition());
        Assert.NotEqual("standard", hexRules.ResolveGhostPoolPartition());

        // 漏洞 4：开局预设/自选种子/改数值绝不污染标准幽灵池与正式榜单
        var presetRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.Standard, StartingGold = 50 };
        Assert.True(presetRules.HasCustomPresetModifiers);
        Assert.Equal("custom", presetRules.ResolveGhostPoolPartition());
        Assert.True(presetRules.ShouldSkipOfficialLeaderboard);

        var seededRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.Standard, FixedRunSeed = 123456 };
        Assert.True(seededRules.ShouldSkipGhostPool);
        Assert.True(seededRules.ShouldSkipOfficialLeaderboard);

        // 漏洞 5：纯视觉 Mod 旁路 0 污染（Scope = "cosmetic-only" 且无玩法内容 => IsVisualOnly = true）
        var visualMod = new ModPackage
        {
            Manifest = new ModManifest { Id = "test.visual.skin", Name = "Visual Skin", Scope = "cosmetic-only" },
            RootDirectory = "dummy_visual",
        };
        Assert.True(visualMod.IsVisualOnly);

        var gameplayMod = new ModPackage
        {
            Manifest = new ModManifest { Id = "test.gameplay.cards", Name = "Gameplay Cards" },
            RootDirectory = "dummy_gameplay",
        };
        gameplayMod.Cards.Add(new CustomCardDefinition());
        Assert.False(gameplayMod.IsVisualOnly);
    }

    [Fact]
    public void CombatSafety_SafeMathAndCardInstanceSanitize_BlockNaNAndInfinity()
    {
        var before = CoreAnomalyCounters.Snapshot();

        Assert.Equal(0.0, SafeMath.ClampAttributeDouble(double.NaN));
        Assert.Equal(1e9, SafeMath.ClampAttributeDouble(double.PositiveInfinity));
        Assert.Equal(-1e9, SafeMath.ClampAttributeDouble(double.NegativeInfinity));
        Assert.Equal(1.0, SafeMath.ClampMultiplierDouble(double.NaN));
        Assert.Equal(1000.0, SafeMath.ClampMultiplierDouble(999999.0));
        Assert.Equal(0.001, SafeMath.ClampMultiplierDouble(-5.0));

        var after = CoreAnomalyCounters.Snapshot();
        Assert.True(after.NumericSanitized > before.NumericSanitized);

        var card = new CardInstance(new CardTemplate { Id = "tpl_1" }, instanceId: "test_card_1");
        card.PermanentAdd["DamageAmount"] = double.NaN;
        card.PermanentAdd["ShieldApplyAmount"] = double.PositiveInfinity;
        card.PermanentMult["DamageAmount"] = double.NaN;
        int sanitized = card.SanitizePermanentModifiers();
        Assert.True(sanitized >= 3);
        Assert.Equal(0.0, card.PermanentAdd["DamageAmount"]);
        Assert.Equal(1e9, card.PermanentAdd["ShieldApplyAmount"]);
        Assert.Equal(1.0, card.PermanentMult["DamageAmount"]);
    }

    [Fact]
    public void BlackboxV2_FlightRecorderAndResumeDiffZeroDrift_ContractHolds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_blackbox_test_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            var prevCurrent = FlightRecorderService.Current;
            FlightRecorderService.Current = recorder;
            try
            {
                var run = new RunState
                {
                    RunId = "run_bb_test_001",
                    Hero = EHero.Vanessa,
                    PlayMode = EPlayMode.Unranked,
                    Day = 2,
                    Hour = 3,
                    State = ERunState.Choice,
                    UnlockedSlots = 0b00001111,
                    CustomRules = new CustomRunRuleSet
                    {
                        SpecialModeId = ESpecialModeId.BossRush,
                        IsEndless = true,
                    }.CloneNormalized(),
                };
                run.PlayerAttributes[EPlayerAttributeType.Gold] = 15;
                run.PlayerAttributes[EPlayerAttributeType.Health] = 400;
                run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;

                recorder.RecordRunHeader(run, serverVersion: "test-v2", modSetHash: "abc123");
                recorder.RecordCommandTape(run, "PickCardCommand", new[] { "WIRE_W3_REROLL_EVENT_FILL" }, eventCount: 4, appendStateSyncAtTail: false);
                recorder.FlushRun(run.RunId, archiveToGzip: false);

                var tail = recorder.TryReadRunFlightTail(run.RunId, 20);
                Assert.True(tail.Count >= 2);
                Assert.Contains(tail, l => l.Contains("run_header", StringComparison.Ordinal));
                Assert.Contains(tail, l => l.Contains("PickCardCommand", StringComparison.Ordinal));

                var anomalies = recorder.GetRecentAnomalies(run.RunId);
                Assert.Contains(anomalies, a => a.Code == "WIRE_W3_REROLL_EVENT_FILL");

                // 确定性快照 0-Diff 门禁：SerializeToDto -> VerifyResumeDiff 应为 0 Diff
                var dto = RunSnapshotSerializer.SerializeToDto(run);
                var zeroDiffs = FlightRecorderService.VerifyResumeDiff(dto, run);
                Assert.Empty(zeroDiffs);

                // 人为篡改 Day 后必须精准检出 RESUME_STATE_DRIFT
                run.Day = 9;
                var driftDiffs = FlightRecorderService.VerifyResumeDiff(dto, run);
                Assert.NotEmpty(driftDiffs);
                Assert.Contains(driftDiffs, d => d.StartsWith("Day:", StringComparison.Ordinal));
                Assert.Contains(recorder.GetRecentAnomalies(run.RunId), a => a.Code == "RESUME_STATE_DRIFT");
            }
            finally
            {
                FlightRecorderService.Current = prevCurrent;
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
