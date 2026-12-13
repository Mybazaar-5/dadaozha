using BazaarCore.Tests.TestInfrastructure;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

public sealed class Milestone2And3_EndlessAndHextech77Tests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot _fx => SharedGameDataFixture.Shared;

    [Fact]
    public void Hextech77Catalog_Integrity_77UniqueVirtualGuids_TierCounts_AndOpponentWhitelist()
    {
        var all = HextechAugmentCatalog.All;
        Assert.Equal(93, all.Count);
        Assert.Equal(32, all.Count(a => a.Tier == HextechTier.Silver));
        Assert.Equal(31, all.Count(a => a.Tier == HextechTier.Gold));
        Assert.Equal(30, all.Count(a => a.Tier == HextechTier.Prismatic));
        Assert.Equal(61, all.Count(a => a.IsOpponentCombatEligible));

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var aug in all)
        {
            Assert.True(ids.Add(aug.Id), $"Duplicate augment ID: {aug.Id}");
            Assert.True(Guid.TryParse(aug.BaseVisualTemplateId, out var parsedGuid), $"Invalid GUID for {aug.Id}");
            Assert.True(guids.Add(aug.BaseVisualTemplateId), $"Duplicate virtual GUID for {aug.Id}");
            Assert.Equal(HextechAugmentCatalog.ComputeVirtualGuidString(aug.Id), aug.BaseVisualTemplateId);
            // 严禁回退使用历史上废弃的 Donor 壳 GUID（含 Small Gains），必须为独立 RFC 4122 UUIDv5 且不撞原版库
            Assert.NotEqual("756024f8-ad19-4f9b-a3c1-3a93c285b5d1", aug.BaseVisualTemplateId, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual("870ed8e7-9c1f-4be0-b84c-00ebcf475a74", aug.BaseVisualTemplateId, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual("11a262fe-e1e7-4656-a07c-f6a3a1249352", aug.BaseVisualTemplateId, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual("8c9cdd4e-d494-42d9-918a-bf994fdecf3e", aug.BaseVisualTemplateId, StringComparer.OrdinalIgnoreCase);
            Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(parsedGuid));
            Assert.Null(_fx.Repo.GetCard(aug.BaseVisualTemplateId));
        }
    }

    [Fact]
    public void HextechProbability_SilverNeverRetires_AndEndlessMilestonesEvery10Days()
    {
        Assert.Equal(1, HextechAugmentCatalog.ResolveStageForDay(1, allowEndlessExtraStages: true));
        Assert.Equal(2, HextechAugmentCatalog.ResolveStageForDay(4, allowEndlessExtraStages: true));
        Assert.Equal(3, HextechAugmentCatalog.ResolveStageForDay(7, allowEndlessExtraStages: true));
        Assert.Equal(4, HextechAugmentCatalog.ResolveStageForDay(15, allowEndlessExtraStages: true));
        Assert.Equal(5, HextechAugmentCatalog.ResolveStageForDay(20, allowEndlessExtraStages: true));
        Assert.Equal(6, HextechAugmentCatalog.ResolveStageForDay(25, allowEndlessExtraStages: true));

        var rng = new Random(20261212);
        int silverCountDay20 = 0;
        int silverCountDay15 = 0;
        for (int i = 0; i < 1000; i++)
        {
            if (HextechAugmentCatalog.RollTierForStage(5, rng) == HextechTier.Silver) silverCountDay20++;
            if (HextechAugmentCatalog.RollTierForStage(4, rng) == HextechTier.Silver) silverCountDay15++;
        }
        Assert.InRange(silverCountDay20, 80, 230);  // ~15%
        Assert.InRange(silverCountDay15, 220, 380); // ~30%
    }

    [Fact]
    public void EndlessMode_TierIndex_Fingerprint_SkillSchedule_PrestigeAndMonsters()
    {
        // 1. 声望不再自动恢复
        Assert.Equal(0, EndlessTowerScaler.Compute(15).MilestonePrestigeRestore);
        Assert.Equal(0, EndlessTowerScaler.Compute(20).MilestonePrestigeRestore);
        Assert.Equal(0, EndlessTowerScaler.Compute(50).MilestonePrestigeRestore);

        // 2. 技能店方案 A 陡峭涨价
        Assert.Equal((6u, 18u, 45u), ShopEngine.GetEndlessSkillShopRerollSchedule(15));
        Assert.Equal((10u, 30u, 75u), ShopEngine.GetEndlessSkillShopRerollSchedule(30));

        // 3. 离线梯队索引与 ghostPoolSha256 指纹校验
        string dataDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "dist", "data");
        if (Directory.Exists(dataDir) && File.Exists(Path.Combine(dataDir, "endless_ghost_tiers.json")))
        {
            var tierIdx = EndlessTierIndex.LoadFromDataDirectory(dataDir);
            Assert.True(tierIdx.IsLoaded);
            Assert.True(tierIdx.TieredBoardCount >= 10000);
            Assert.True(tierIdx.CombatSkillCount >= 100);
            Assert.True(tierIdx.GhostPoolFingerprintMatched, "ghostPoolSha256 fingerprint should match ghost_pool_balanced.jsonl");
        }

        // 4. Day 50+/70+/90+ 对手战斗海克斯严格仅从白名单抽取
        var rng = new Random(42);
        var hex50 = EndlessTierIndex.PickOpponentCombatHextech(50, rng);
        var hex70 = EndlessTierIndex.PickOpponentCombatHextech(70, rng);
        var hex90 = EndlessTierIndex.PickOpponentCombatHextech(90, rng);
        Assert.Single(hex50);
        Assert.Equal(2, hex70.Count);
        Assert.Equal(3, hex90.Count);
        Assert.All(hex50.Concat(hex70).Concat(hex90), a => Assert.True(a.IsOpponentCombatEligible));

        // 5. Day 20+ 全野怪池回归
        var picks = OfficialDaySchedule.SelectDayMonsters(25, 3, _fx.Pool, _fx.Repo, new Random(77), isEndlessMode: true);
        Assert.Equal(3, picks.Count);
        Assert.Equal(3, picks.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Hextech77_StressSimulation_50EndlessCombats_ZeroInfiniteLoopsOrOverflows()
    {
        var allIds = HextechAugmentCatalog.All.Select(a => a.Id).ToList();
        var eligibleIds = HextechAugmentCatalog.All.Where(a => a.IsOpponentCombatEligible).Select(a => a.Id).ToList();
        var items = _fx.Repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase))
            .Take(60)
            .ToList();
        Assert.True(items.Count >= 20);

        var rng = new Random(7777);
        var endlessRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.EndlessTower, EndlessMaxDay = 99 };

        for (int match = 0; match < 50; match++)
        {
            int day = 15 + (match % 75);
            var p1 = new PlayerState($"p1_{match}", "P1", HeroNames.Vanessa, 2500 + day * 80, 20, 10, 10);
            var p2 = new PlayerState($"p2_{match}", "P2", HeroNames.Pygmalien, 2500 + day * 80, 20, 10, 10);
            p1.Hand.UnlockedMask = 1023;
            p2.Hand.UnlockedMask = 1023;

            int slot1 = 0, slot2 = 0;
            for (int k = 0; k < 5 && slot1 < 9; k++)
            {
                var tpl = items[rng.Next(items.Count)];
                var ci = new CardInstance(tpl, CardTier.Diamond, null, $"p1_c_{match}_{k}") { StartSlot = slot1 };
                p1.Hand.Cards.Add(ci);
                slot1 += Math.Max(1, tpl.Size?.ToLowerInvariant() == "large" ? 3 : tpl.Size?.ToLowerInvariant() == "medium" ? 2 : 1);
            }
            for (int k = 0; k < 5 && slot2 < 9; k++)
            {
                var tpl = items[rng.Next(items.Count)];
                var ci = new CardInstance(tpl, CardTier.Diamond, null, $"p2_c_{match}_{k}") { StartSlot = slot2 };
                p2.Hand.Cards.Add(ci);
                slot2 += Math.Max(1, tpl.Size?.ToLowerInvariant() == "large" ? 3 : tpl.Size?.ToLowerInvariant() == "medium" ? 2 : 1);
            }
            p1.PrepareForCombat();
            p2.PrepareForCombat();

            // 轮流覆盖全部 77 枚海克斯
            var p1Hex = new List<string>
            {
                allIds[(match * 3) % allIds.Count],
                allIds[(match * 3 + 1) % allIds.Count],
                allIds[(match * 3 + 2) % allIds.Count],
            };
            var p2Hex = new List<string>
            {
                eligibleIds[match % eligibleIds.Count],
                eligibleIds[(match + 7) % eligibleIds.Count],
            };

            var mod = CombatModifiers.FromRulesAndDay(
                endlessRules, day, isBossRush: false, isPve: false, bossRushWave: day, isSymmetricHumanPvp: false,
                activeHextechIds: p1Hex,
                p2HextechIds: p2Hex);

            var result = CombatSimulator.Simulate(
                _fx.Repo, p1, p2, seed: 10000 + match, combatType: "PvP",
                sandstormEnabled: true,
                recordEvents: false,
                syncPermanentChanges: false, recordTimeline: false,
                modifiers: mod);

            Assert.True(result.DurationMs >= 0 && result.DurationMs <= 300_000, $"Match {match} abnormal duration: {result.DurationMs}");
            Assert.NotNull(result);
        }
    }
}
