using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// Patch 20.2（2026-11-20）全量官方事件天数窗、小时禁令、三槽位归属与 BazaarDB 21.3 万局实测权重综合验收测试。
/// 对应落盘档案：docs/recon/OFFICIAL_EVENTS_SPAWN_ATLAS.md &amp; official_events_spawn_registry.json。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class OfficialPatch20_2EncounterParityTests
{
    private readonly ITestOutputHelper _output;

    public OfficialPatch20_2EncounterParityTests(ITestOutputHelper output) => _output = output;

    private sealed class RealFx
    {
        public CardPool Pool { get; init; } = null!;
        public GameDataRepository Repo { get; init; } = null!;
        public CardArchetypeIndex ArchetypeIndex { get; init; } = null!;
    }

    private static readonly Lazy<RealFx> Fx = new(() =>
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        return new RealFx { Pool = shared.Pool, Repo = shared.Repo, ArchetypeIndex = shared.ArchetypeIndex };
    });

    private static CardPool.CardTemplate FindByName(CardPool pool, string internalName, string? type = null)
    {
        var list = type != null
            ? pool.OfType(type)
            : pool.OfType("EventEncounter").Concat(pool.OfType("PedestalEncounter"));
        var exact = list.FirstOrDefault(c =>
            !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.InternalName, internalName, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var normKey = OfficialEncounterSchedule.NormalizeKey(internalName);
        var byNorm = list.FirstOrDefault(c =>
            !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase) &&
            OfficialEncounterSchedule.NormalizeKey(c.InternalName) == normKey);
        Assert.True(byNorm != null, $"未在 GameData.db 中找到遭遇: {internalName}");
        return byNorm!;
    }

    [Fact]
    public void ClosedDayWindows_HourBans_HeroOverrides_And_Pedestals_MatchPatch20_2()
    {
        var pool = Fx.Value.Pool;

        // 1. 全部 17 个核心封闭天数窗（既有最早天、又有截止天）
        (string Name, int[] AllowedSampleDays, int[] ForbiddenSampleDays)[] closedWindows =
        [
            ("Borrow (Day 1-2)",          [1, 2],       [3, 4, 6]),
            ("A Strange Mushroom",        [1, 2, 3],    [4, 5, 8]),
            ("Jungle Ruins",              [1, 2, 3],    [4, 6, 10]),
            ("Tiny Furry Creature",       [1, 2, 3],    [4, 5, 9]),
            ("The Lost Crate",            [1, 3, 5],    [6, 7, 10]),
            ("Partner Portal",            [2, 3, 5],    [1, 6, 8, 10]),
            ("Curio",                     [2, 3, 5],    [1, 6, 8]),
            ("Bex",                       [2, 3, 5],    [1, 6, 9]),
            ("Likit",                     [2, 3, 5],    [1, 6, 8]),
            ("The Travel Agent",          [2, 4, 5],    [1, 6, 9]),
            ("Silvia",                    [3, 4, 5],    [1, 2, 6, 9]),
            ("Economic Seminar",          [3, 4, 5],    [1, 2, 6, 8]),
            ("B1&B2",                     [3, 5],       [1, 2, 4, 6, 8]),
            ("The Docks",                 [4, 5, 7],    [1, 3, 8, 10]),
            ("Mountain Pass",             [4, 6, 7],    [1, 3, 8, 10]),
            ("Sterling",                  [6, 7, 8],    [1, 3, 5, 9, 10]),
            ("Grand Opening",             [3, 6, 9],    [1, 2, 10]),
        ];

        foreach (var (name, allowed, forbidden) in closedWindows)
        {
            string? type = name is "B1&B2" or "Sterling" ? "PedestalEncounter" : "EventEncounter";
            var tpl = FindByName(pool, name, type);
            foreach (int d in allowed)
            {
                int safeHour = name == "Tiny Furry Creature" && d == 1 ? 4 : 1;
                Assert.True(ShopEngine.IsWithinOfficialDayWindow(tpl, d, safeHour), $"{name} 应在 Day {d} Hour {safeHour} 允许出现");
            }
            foreach (int d in forbidden)
            {
                Assert.False(ShopEngine.IsWithinOfficialDayWindow(tpl, d, 4), $"{name} 不应在 Day {d} 出现");
            }
        }

        // 2. 其余 2 座常规地图基座（Forja Day 9+ / The Artist Day 8+）
        var forja = pool.Get(CardPool.PedestalForjaId)!;
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(forja, 4, 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(forja, 8, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(forja, 9, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(forja, 12, 1));

        var artist = pool.Get(CardPool.PedestalTheArtistId)!;
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(artist, 6, 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(artist, 7, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(artist, 8, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(artist, 10, 1));

        // 3. 官方小时禁令：Bex & Wink 禁用 Hour 4–5；Tiny Furry Creature 禁用 Day 1 Hour 1–2
        var bex = FindByName(pool, "Bex", "EventEncounter");
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(bex, 3, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(bex, 3, 2));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(bex, 3, 4));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(bex, 3, 5));

        var wink = FindByName(pool, "Wink", "EventEncounter");
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(wink, 4, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(wink, 5, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(wink, 5, 2));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(wink, 5, 4));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(wink, 5, 5));

        var tiny = FindByName(pool, "Tiny Furry Creature", "EventEncounter");
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(tiny, 1, 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(tiny, 1, 2));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(tiny, 1, 4));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(tiny, 2, 1));

        // 4. 英雄差异解锁：Pol 对 Pygmalien 自 Day 4+ 解锁，其余英雄 Day 6+
        var pol = FindByName(pool, "Pol", "EventEncounter");
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(pol, 3, 1, HeroNames.Pygmalien));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(pol, 4, 1, HeroNames.Pygmalien));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(pol, 4, 1, HeroNames.Vanessa));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(pol, 5, 1, HeroNames.Vanessa));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(pol, 6, 1, HeroNames.Vanessa));

        // 5. Patch 20.2 Day 1 银商放行核验（10 名 Day 1 银商放行，Curio/Midsworth/Quixel/Barkun/Silvia/Orion 禁 Day 1）
        foreach (string allowedName in new[] { "Valpak", "Herma", "Shelter Shelby (Merchant)", "The Tester", "Tinker", "Eli", "Colt", "Nautica", "Aero", "Laurel" })
        {
            var m = FindByName(pool, allowedName, "EventEncounter");
            Assert.True(ShopEngine.IsWithinOfficialDayWindow(m, 1, 1), $"{allowedName} 应在 Day 1 放行");
        }
        foreach (string blockedName in new[] { "Curio", "Midsworth", "Quixel", "Barkun", "Silvia", "Orion" })
        {
            var m = FindByName(pool, blockedName, "EventEncounter");
            Assert.False(ShopEngine.IsWithinOfficialDayWindow(m, 1, 1), $"{blockedName} 不应在 Day 1 出现");
        }

        // 6. Patch 15.0/16.0/20.0 延迟解锁核验
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Farai", "EventEncounter"), 2, 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Farai", "EventEncounter"), 1, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Uitar Center", "EventEncounter"), 3, 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Uitar Center", "EventEncounter"), 2, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Wishing Fountain", "EventEncounter"), 1, 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Study (Default Option)", "EventEncounter"), 3, 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(FindByName(pool, "Study (Default Option)", "EventEncounter"), 4, 1));
    }

    [Fact]
    public void ThreeSlotPartitioning_And_ZeroWindowLeaks_AcrossAll8Heroes_Days1To10()
    {
        var fx = Fx.Value;
        var heroes = new[]
        {
            EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Mak,
            EHero.Stelle, EHero.Jules, EHero.Karnok, EHero.Hero8
        };

        foreach (var hero in heroes)
        {
            var run = new RunState
            {
                RunId = $"p202_8h_{hero}",
                GameModeId = fx.Pool.DefaultGameModeId,
                Hero = hero,
                PlayMode = EPlayMode.Unranked,
                RngSeed = 202611 + (int)hero * 97,
                CustomRules = new CustomRunRuleSet(),
            };
            var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);

            for (uint d = 1; d <= 10; d++)
            {
                run.Day = d;
                run.VisitedDayEncounterIds.Clear();
                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);

                    Assert.Equal(3, run.SelectionSet.Count);
                    var dealt = run.SelectionSet.Select(id => run.Cards[id]).ToList();
                    var tpls = dealt.Select(c => fx.Pool.Get(c.TemplateId.ToString())!).ToList();

                    // 所有 3 个槽位均 100% 满足官方天数/小时窗：Day 1–9 严禁 12 座野外附魔祭坛，全天严禁 (Level Up) / Languid Dunes / Tranquil Spring / Partner Portal 子基座
                    foreach (var tpl in tpls)
                    {
                        if (d <= 9)
                            Assert.DoesNotContain(tpl.Id, CardPool.WildDay10EnchantPedestalIds);
                        Assert.False(tpl.InternalName.Contains("(Level Up)", StringComparison.OrdinalIgnoreCase),
                            $"Hero={hero} Day {d} Hour {h} 违规刷出 (Level Up) 祭坛: {tpl.InternalName}");
                        Assert.False(tpl.InternalName.StartsWith("Languid Dunes", StringComparison.OrdinalIgnoreCase));
                        Assert.False(tpl.InternalName.StartsWith("Tranquil Spring", StringComparison.OrdinalIgnoreCase));
                        Assert.False(tpl.InternalName.StartsWith("Partner Portal - Forja", StringComparison.OrdinalIgnoreCase));
                        Assert.True(
                            ShopEngine.IsWithinOfficialDayWindow(tpl, (int)d, (int)h, hero.ToString()),
                            $"Hero={hero} Day {d} Hour {h} 越窗泄露: {tpl.InternalName} ({tpl.Id})");
                    }

                    // 严格三槽分区核验：Slot 0 = LeftMerchant, Slot 1 = MiddleEvent/MiddlePedestal, Slot 2 = RightFreeItem/RightUtility
                    var s0 = OfficialEncounterSchedule.ClassifySlot(tpls[0], CardArchetypeIndex.IsMerchantEncounterTemplate(tpls[0].Id, tpls[0].InternalName, tpls[0], fx.Repo.GetCard(tpls[0].Id)));
                    var s1 = OfficialEncounterSchedule.ClassifySlot(tpls[1], CardArchetypeIndex.IsMerchantEncounterTemplate(tpls[1].Id, tpls[1].InternalName, tpls[1], fx.Repo.GetCard(tpls[1].Id)));
                    var s2 = OfficialEncounterSchedule.ClassifySlot(tpls[2], CardArchetypeIndex.IsMerchantEncounterTemplate(tpls[2].Id, tpls[2].InternalName, tpls[2], fx.Repo.GetCard(tpls[2].Id)));

                    Assert.Equal(EOfficialEncounterSlot.LeftMerchant, s0);
                    Assert.True(s1 is EOfficialEncounterSlot.MiddleEvent or EOfficialEncounterSlot.MiddlePedestal,
                        $"Hero={hero} Day {d} Hour {h} 中槽类型异常: {tpls[1].InternalName} -> {s1}");
                    Assert.True(s2 is EOfficialEncounterSlot.RightFreeItem or EOfficialEncounterSlot.RightUtility,
                        $"Hero={hero} Day {d} Hour {h} 右槽类型异常: {tpls[2].InternalName} -> {s2}");

                    // 模拟记录当日全部出现过的模板防重复（近似测试单局演进）
                    if (ShopEngine.IsEffectiveSingleSpawnEncounter(tpls[1]))
                        run.VisitedSingleSpawnEncounterIds.Add(tpls[1].Id);
                    run.VisitedDayEncounterIds.Add(tpls[0].Id);
                    run.VisitedDayEncounterIds.Add(tpls[1].Id);
                    run.VisitedDayEncounterIds.Add(tpls[2].Id);
                }
            }
        }
    }

    [Fact]
    public void MonteCarlo_600Runs_EmpiricalDistribution_MatchesBazaarDB_Patch20_2()
    {
        var fx = Fx.Value;
        const int totalRuns = 600;
        var heroes = new[]
        {
            EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Mak,
            EHero.Stelle, EHero.Jules, EHero.Karnok, EHero.Hero8
        };

        // day (1..10) -> normalizedKey -> count of runs where seen on that day
        var seenByDay = new Dictionary<int, Dictionary<string, int>>();
        var slotSumsByDay = new Dictionary<int, int[]>(); // [0]=left, [1]=midEv, [2]=midPed, [3]=right
        for (int d = 1; d <= 10; d++)
        {
            seenByDay[d] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            slotSumsByDay[d] = new int[4];
        }

        for (int r = 0; r < totalRuns; r++)
        {
            var hero = heroes[r % heroes.Length];
            var run = new RunState
            {
                RunId = $"mc_{r}",
                GameModeId = fx.Pool.DefaultGameModeId,
                Hero = hero,
                PlayMode = EPlayMode.Unranked,
                RngSeed = 900001 + r * 131,
                CustomRules = new CustomRunRuleSet(),
            };
            var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);

            for (int d = 1; d <= 10; d++)
            {
                run.Day = (uint)d;
                run.VisitedDayEncounterIds.Clear();
                var seenTodayKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);

                    foreach (string instId in run.SelectionSet)
                    {
                        var ce = run.Cards[instId];
                        var tpl = fx.Pool.Get(ce.TemplateId.ToString())!;
                        string nk = OfficialEncounterSchedule.NormalizeKey(tpl.InternalName);
                        var slot = OfficialEncounterSchedule.ClassifySlot(tpl, CardArchetypeIndex.IsMerchantEncounterTemplate(tpl.Id, tpl.InternalName, tpl, fx.Repo.GetCard(tpl.Id)));

                        if (slot == EOfficialEncounterSlot.LeftMerchant) slotSumsByDay[d][0]++;
                        else if (slot == EOfficialEncounterSlot.MiddlePedestal) slotSumsByDay[d][2]++;
                        else if (slot is EOfficialEncounterSlot.RightFreeItem or EOfficialEncounterSlot.RightUtility) slotSumsByDay[d][3]++;
                        else slotSumsByDay[d][1]++;

                        if (seenTodayKeys.Add(nk))
                        {
                            seenByDay[d][nk] = seenByDay[d].GetValueOrDefault(nk) + 1;
                        }
                        // 同日去重模拟（避免同小时未选事件次小时反复狂刷）
                        run.VisitedDayEncounterIds.Add(tpl.Id);
                    }
                }
            }
        }

        double Pct(int day, string key) => 100.0 * seenByDay[day].GetValueOrDefault(key) / totalRuns;

        _output.WriteLine("=== 600-Run Monte Carlo Parity Check vs BazaarDB Patch 20.2 ===");
        for (int d = 1; d <= 10; d++)
        {
            double l = 100.0 * slotSumsByDay[d][0] / totalRuns;
            double me = 100.0 * slotSumsByDay[d][1] / totalRuns;
            double mp = 100.0 * slotSumsByDay[d][2] / totalRuns;
            double rt = 100.0 * slotSumsByDay[d][3] / totalRuns;
            _output.WriteLine($"Day {d,2}: Left={l:F1}% | Mid={me + mp:F1}% (Ev={me:F1}% Ped={mp:F1}%) | Right={rt:F1}%");
        }
        _output.WriteLine($"D1 Aila={Pct(1, "aila"):F1}% (BDB 59.7%) | Valpak={Pct(1, "valpak"):F1}% (BDB 33.8%) | Mushroom={Pct(1, "astrangemushroom"):F1}% (BDB 89.7%) | Wishing={Pct(1, "wishingfountain"):F1}% (BDB 31.9%)");
        _output.WriteLine($"D3 B1&B2={Pct(3, "b1b2"):F1}% (BDB 27.7%) | Curio={Pct(3, "curio"):F1}% (BDB 19.0%) | Silvia={Pct(3, "silvia"):F1}% (BDB 18.7%)");
        _output.WriteLine($"D4 Docks={Pct(4, "thedocks"):F1}% (BDB 59.4%) | MtnPass={Pct(4, "mountainpass"):F1}% (BDB 59.3%) | B1&B2={Pct(4, "b1b2"):F1}% (BDB 0%)");
        _output.WriteLine($"D6 Sterling={Pct(6, "sterling"):F1}% (BDB 44.6%) | Mandala={Pct(6, "mandala"):F1}% (BDB 44.5%) | Curio={Pct(6, "curio"):F1}% (BDB 0%)");
        _output.WriteLine($"D8 Sterling={Pct(8, "sterling"):F1}% (BDB 66.2%) | Artist={Pct(8, "theartist"):F1}% (BDB 1.8%) | RegTinc={Pct(8, "regenerativetincture"):F1}% (BDB 65.9%) | Study={Pct(8, "study"):F1}% (BDB 65.9%)");
        _output.WriteLine($"D9 Forja={Pct(9, "forja"):F1}% (BDB 1.6%) | Sterling={Pct(9, "sterling"):F1}% (BDB 0%)");

        // 核心分布断言（精确验证三槽平衡、封闭窗清零与关键曲线趋势）
        Assert.InRange(100.0 * slotSumsByDay[1][0] / totalRuns, 395.0, 405.0);
        Assert.InRange(100.0 * (slotSumsByDay[3][1] + slotSumsByDay[3][2]) / totalRuns, 395.0, 405.0);
        Assert.InRange(100.0 * slotSumsByDay[8][3] / totalRuns, 395.0, 405.0);

        // Day 1 锚点：无基座、无 Curio/Midsworth、高频青铜商 & 青铜奇遇 & Wishing Fountain 正常出现
        Assert.Equal(0, seenByDay[1].GetValueOrDefault("curio"));
        Assert.Equal(0, seenByDay[1].GetValueOrDefault("midsworth"));
        Assert.Equal(0, slotSumsByDay[1][2]);
        Assert.InRange(Pct(1, "aila"), 45.0, 75.0);
        Assert.InRange(Pct(1, "astrangemushroom"), 65.0, 98.0);
        Assert.InRange(Pct(1, "wishingfountain"), 15.0, 50.0);

        // Day 3–4 锚点：B1&B2 仅 Day 3/5 出现、Day 4 清零且 Docks/Mountain Pass 强势上线
        Assert.InRange(Pct(3, "b1b2"), 15.0, 40.0);
        Assert.Equal(0, seenByDay[4].GetValueOrDefault("b1b2"));
        Assert.Equal(0, seenByDay[4].GetValueOrDefault("astrangemushroom"));
        Assert.InRange(Pct(4, "thedocks"), 35.0, 80.0);
        Assert.InRange(Pct(4, "mountainpass"), 35.0, 80.0);

        // Day 6–9 锚点：Sterling D6–8 强势上线并在 D9 归零，Forja D9 解锁；右槽 D8 四大保底柱石飙升
        Assert.InRange(Pct(6, "sterling"), 30.0, 60.0);
        Assert.InRange(Pct(8, "sterling"), 48.0, 80.0);
        Assert.Equal(0, seenByDay[9].GetValueOrDefault("sterling"));
        Assert.Equal(0, seenByDay[8].GetValueOrDefault("forja"));
        Assert.True(seenByDay[9].GetValueOrDefault("forja") + seenByDay[10].GetValueOrDefault("forja") > 0, "Forja 应在 Day 9–10 合法出现");
        Assert.Equal(0, seenByDay[6].GetValueOrDefault("curio"));
        Assert.Equal(0, seenByDay[6].GetValueOrDefault("thelostcrate"));
        Assert.Equal(0, seenByDay[7].GetValueOrDefault("investinyourself"));
        Assert.InRange(Pct(8, "regenerativetincture"), 45.0, 85.0);
        Assert.InRange(Pct(8, "study"), 45.0, 85.0);
    }

    [Fact]
    public void ShopTierOdds_Days1To16_MatchBazaarDB_Patch20_2_And_AllowCustomModeOverride()
    {
        var repo = Fx.Value.Repo;
        var pool = Fx.Value.Pool;
        var chances = pool.CreateTierChances();

        // 1. Patch 20.2 Day 1–16 官方品阶曲线：Day 1–9 递增 + Day 10–16 稳态 (0 / 0.20 / 0.70 / 0.10)
        (int Day, double B, double S, double G, double D)[] expected =
        [
            (1,  1.00, 0.00, 0.00, 0.00),
            (2,  0.90, 0.10, 0.00, 0.00),
            (3,  0.70, 0.30, 0.00, 0.00),
            (4,  0.50, 0.50, 0.00, 0.00),
            (5,  0.25, 0.75, 0.00, 0.00),
            (6,  0.00, 0.95, 0.05, 0.00),
            (7,  0.00, 0.80, 0.20, 0.00),
            (8,  0.00, 0.60, 0.40, 0.00),
            (9,  0.00, 0.35, 0.60, 0.05),
            (10, 0.00, 0.20, 0.70, 0.10),
            (11, 0.00, 0.20, 0.70, 0.10),
            (12, 0.00, 0.20, 0.70, 0.10),
            (13, 0.00, 0.20, 0.70, 0.10),
            (14, 0.00, 0.20, 0.70, 0.10),
            (15, 0.00, 0.20, 0.70, 0.10),
            (16, 0.00, 0.20, 0.70, 0.10),
        ];

        foreach (var (day, b, s, g, d) in expected)
        {
            var tc = chances.GetWeightsForDay(day);
            Assert.Equal(b, tc.Bronze, 6);
            Assert.Equal(s, tc.Silver, 6);
            Assert.Equal(g, tc.Gold, 6);
            Assert.Equal(d, tc.Diamond, 6);

            var sq = SpawnQueryEngine.GetDayTierWeights(repo.GameMode, day);
            Assert.Equal(b, sq.Bronze, 6);
            Assert.Equal(s, sq.Silver, 6);
            Assert.Equal(g, sq.Gold, 6);
            Assert.Equal(d, sq.Diamond, 6);
        }

        // 2. 自定义 Mode 显式扩天（NumberOfDays=15）并自定义 Day 11–15 品阶表时不被 Day 10 强行覆盖
        var customMode = new GameModeData
        {
            Id = "custom-mode-15d",
            NumberOfDays = 15,
            ItemSkillSpawnTierPercantagesByDay = new Dictionary<string, Dictionary<string, double>>
            {
                ["10"] = new() { ["Bronze"] = 0.0, ["Silver"] = 0.20, ["Gold"] = 0.70, ["Diamond"] = 0.10 },
                ["15"] = new() { ["Bronze"] = 0.0, ["Silver"] = 0.00, ["Gold"] = 0.40, ["Diamond"] = 0.60 },
            },
        };
        var customSq15 = SpawnQueryEngine.GetDayTierWeights(customMode, 15);
        Assert.Equal(0.40, customSq15.Gold, 6);
        Assert.Equal(0.60, customSq15.Diamond, 6);

        var customTc = new TierChances(TierChances.FromGameModeMap(customMode.ItemSkillSpawnTierPercantagesByDay, customMode.NumberOfDays));
        var customTc15 = customTc.GetWeightsForDay(15);
        Assert.Equal(0.40, customTc15.Gold, 6);
        Assert.Equal(0.60, customTc15.Diamond, 6);

        // 3. Mod 显式 ModMinDay/ModMaxDay 优先于官方静态天数窗（可收窄亦可放宽）
        var modCurioExpanded = new CardPool.CardTemplate
        {
            Id = "mod-test:curio_all_days",
            InternalName = "Curio",
            Type = "EventEncounter",
            StartingTier = "Silver",
            Tags = ["Merchant"],
            ModMinDay = 1,
            ModMaxDay = 10,
        };
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(modCurioExpanded, day: 1, hour: 1));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(modCurioExpanded, day: 8, hour: 1));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(modCurioExpanded, day: 11, hour: 1));
    }

    // ════════════════════════════════════════════════════════════════════════
    // P0-1：7 英雄专属 Takeover 回归 1.3%~1.8%/天（彻底消除 ~40% 暴涨）+ Hidden Lake 47.5%→14.6% 衰减曲线
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_1_HeroTakeoverRates_MatchOfficialDailyPct_AndHiddenLakeDecayCurve()
    {
        var fx = Fx.Value;

        var sevenHeroTakeovers = new (EHero Hero, string Id, int Day, double ExpectedDailyPct)[]
        {
            (EHero.Vanessa,   "0a46b7df-e0a2-4211-8529-0bfe91974a71", 6, 1.79), // Bounty Hunters
            (EHero.Dooley,    "2e0acd01-e0b2-4c0d-a7aa-84914c0cbb94", 6, 1.56), // Dooley's Crib
            (EHero.Pygmalien, "8375c937-5542-4d89-9a87-37c01673c611", 6, 1.58), // Investment Pitch
            (EHero.Mak,       "778c3493-54c3-45bd-8c1b-f410c5ceb937", 6, 1.56), // Reflecting Pool
            (EHero.Jules,     "2d23952b-f0e4-4a7a-ac65-11c7def01679", 6, 1.70), // Laurel's Night Terrors
            (EHero.Hero8,     "d33129a9-5df2-47e5-9b6a-7469743fe5a8", 6, 1.70), // The Dragons' Hideout
            (EHero.Stelle,    "d0697c4c-2b63-4505-a946-d396493ac8a6", 8, 1.70), // Family Reunion
        };

        const int runsPerHero = 1000;
        double sumPct = 0.0;

        foreach (var (hero, id, day, expectedDailyPct) in sevenHeroTakeovers)
        {
            var tpl = fx.Pool.Get(id);
            Assert.NotNull(tpl);

            // 1) 公式校验：p_hour = 1 - (1 - p_day)^0.25，彻底告别 0.12 硬编码
            double expectedHourChance = 1.0 - Math.Pow(1.0 - expectedDailyPct / 100.0, 0.25);
            double actualHourChance = OfficialEncounterSchedule.ComputeTakeoverHourChance(tpl, day);
            Assert.Equal(expectedHourChance, actualHourChance, 9);
            Assert.InRange(actualHourChance, 0.002, 0.006);

            // 2) 真实 ShopEngine.DealHourEncounters 批量采样验证日出现率回归 ~1.3%~1.8%
            var expectedGuid = Guid.Parse(id);
            int hitDays = 0;
            for (int r = 0; r < runsPerHero; r++)
            {
                var run = new RunState
                {
                    RunId = $"p01_{hero}_{r}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = hero,
                    PlayMode = EPlayMode.Unranked,
                    Day = (uint)day,
                    RngSeed = 310001 + (int)hero * 10007 + r * 37,
                    CustomRules = new CustomRunRuleSet(),
                };
                var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
                bool seenToday = false;

                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                    foreach (string instId in run.SelectionSet)
                    {
                        var card = run.Cards[instId];
                        if (card.TemplateId == expectedGuid)
                            seenToday = true;
                        string tid = card.TemplateId.ToString();
                        run.VisitedDayEncounterIds.Add(tid);
                        if (card.TemplateId == expectedGuid)
                            run.VisitedSingleSpawnEncounterIds.Add(tid);
                    }
                }
                if (seenToday) hitDays++;
            }

            double actualPct = 100.0 * hitDays / runsPerHero;
            sumPct += actualPct;
            _output.WriteLine($"[P0-1] {hero} Day {day} ({tpl!.InternalName}): {actualPct:F2}% ({hitDays}/{runsPerHero}, target={expectedDailyPct:F2}%)");
            Assert.InRange(actualPct, 0.4, 3.8);
        }

        double avg7HeroPct = sumPct / sevenHeroTakeovers.Length;
        _output.WriteLine($"[P0-1] 7 英雄专属 Takeover 均值: {avg7HeroPct:F2}%");
        Assert.InRange(avg7HeroPct, 1.0, 2.4);

        // 3) Karnok Hidden Lake：按官服 47.50% -> 44.73% -> 31.16% -> 14.55% 曲线衰减
        const string hiddenLakeId = "0f34d701-1529-4dac-aa46-35d97d5a57a1";
        var hlTpl = fx.Pool.Get(hiddenLakeId)!;
        Assert.Equal(1.0 - Math.Pow(1.0 - 0.4750, 0.25), OfficialEncounterSchedule.ComputeTakeoverHourChance(hlTpl, 7), 9);
        Assert.Equal(1.0 - Math.Pow(1.0 - 0.4473, 0.25), OfficialEncounterSchedule.ComputeTakeoverHourChance(hlTpl, 8), 9);
        Assert.Equal(1.0 - Math.Pow(1.0 - 0.3116, 0.25), OfficialEncounterSchedule.ComputeTakeoverHourChance(hlTpl, 9), 9);
        Assert.Equal(1.0 - Math.Pow(1.0 - 0.1455, 0.25), OfficialEncounterSchedule.ComputeTakeoverHourChance(hlTpl, 10), 9);

        var hlGuid = Guid.Parse(hiddenLakeId);
        double SampleHiddenLakePct(int day, int sampleRuns)
        {
            int hits = 0;
            for (int r = 0; r < sampleRuns; r++)
            {
                var run = new RunState
                {
                    RunId = $"p01_hl_d{day}_{r}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = EHero.Karnok,
                    PlayMode = EPlayMode.Unranked,
                    Day = (uint)day,
                    RngSeed = 410001 + day * 10007 + r * 41,
                    CustomRules = new CustomRunRuleSet(),
                };
                var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
                bool seen = false;
                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                    foreach (string instId in run.SelectionSet)
                    {
                        var card = run.Cards[instId];
                        if (card.TemplateId == hlGuid)
                        {
                            seen = true;
                            run.VisitedSingleSpawnEncounterIds.Add(hiddenLakeId);
                        }
                        run.VisitedDayEncounterIds.Add(card.TemplateId.ToString());
                    }
                }
                if (seen) hits++;
            }
            return 100.0 * hits / sampleRuns;
        }

        double hlDay7Pct = SampleHiddenLakePct(7, 600);
        double hlDay10Pct = SampleHiddenLakePct(10, 600);
        _output.WriteLine($"[P0-1] Karnok Hidden Lake: Day 7={hlDay7Pct:F2}% (target 47.5%), Day 10={hlDay10Pct:F2}% (target 14.55%)");
        Assert.InRange(hlDay7Pct, 38.0, 57.0);
        Assert.InRange(hlDay10Pct, 9.0, 21.0);
        Assert.True(hlDay7Pct - hlDay10Pct >= 20.0, $"Hidden Lake 应由 Day 7 ({hlDay7Pct:F1}%) 显著衰减至 Day 10 ({hlDay10Pct:F1}%)");
    }

    // ════════════════════════════════════════════════════════════════════════
    // P0-2：5 组事件槽位归正（Nufu/Zurphin/Mystery Box 归中槽永不入左/右槽；Gunpowder/Moonlit 归右槽永不入中槽）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_2_FiveEncounterGroups_StrictOfficialSlotPlacement_NeverMisrouted()
    {
        var fx = Fx.Value;

        // 1) ClassifySlot 静态分类核验（无论 isMerchantFallback 传 true/false 均须严格归位）
        var nufu = fx.Pool.Get(ShopEngine.NufuEncounterId)!;
        var zurphin = fx.Pool.Get(CardArchetypeIndex.ZurphinsSafariEncounterId)!;
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, OfficialEncounterSchedule.ClassifySlot(nufu, isMerchantFallback: true));
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, OfficialEncounterSchedule.ClassifySlot(nufu, isMerchantFallback: false));
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, OfficialEncounterSchedule.ClassifySlot(zurphin, isMerchantFallback: true));
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, OfficialEncounterSchedule.ClassifySlot(zurphin, isMerchantFallback: false));

        var mysteryBoxTpl = fx.Pool.OfType("EventEncounter")
            .First(c => !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(OfficialEncounterSchedule.NormalizeKey(c.InternalName), "mysterybox", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, OfficialEncounterSchedule.ClassifySlot(mysteryBoxTpl, isMerchantFallback: false));
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, OfficialEncounterSchedule.ClassifySlot(mysteryBoxTpl, isMerchantFallback: true));

        var rightGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gunpowdercache", "moonlitmeadow" };
        var rightTemplates = fx.Pool.OfType("EventEncounter")
            .Where(c => !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)
                     && rightGroupKeys.Contains(OfficialEncounterSchedule.NormalizeKey(c.InternalName)))
            .ToList();
        Assert.True(rightTemplates.Count >= 7, $"应覆盖 Gunpowder Cache(3)+Moonlit Meadow(4)，实际={rightTemplates.Count}");
        foreach (var tpl in rightTemplates)
        {
            Assert.Equal(EOfficialEncounterSlot.RightFreeItem, OfficialEncounterSchedule.ClassifySlot(tpl, isMerchantFallback: false));
            Assert.Equal(EOfficialEncounterSlot.RightFreeItem, OfficialEncounterSchedule.ClassifySlot(tpl, isMerchantFallback: true));
        }

        // 2) 真实 DealHourEncounters 抽样校验槽位索引（0=左槽，1=中槽，2=右槽）
        var slotCounts = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["nufu"] = new int[3],
            ["zurphinssafari"] = new int[3],
            ["gunpowdercache"] = new int[3],
            ["moonlitmeadow"] = new int[3],
            ["mysterybox"] = new int[3],
        };

        void SampleSlots(EHero hero, int[] days, int runs, int seedBase)
        {
            for (int r = 0; r < runs; r++)
            {
                var run = new RunState
                {
                    RunId = $"p02_{hero}_{r}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = hero,
                    PlayMode = EPlayMode.Unranked,
                    RngSeed = seedBase + r * 53,
                    CustomRules = new CustomRunRuleSet(),
                };
                var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
                foreach (int d in days)
                {
                    run.Day = (uint)d;
                    run.VisitedDayEncounterIds.Clear();
                    foreach (uint h in new uint[] { 1, 2, 4, 5 })
                    {
                        run.Hour = h;
                        shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                        Assert.Equal(3, run.SelectionSet.Count);
                        for (int s = 0; s < 3; s++)
                        {
                            var ce = run.Cards[run.SelectionSet[s]];
                            var tpl = fx.Pool.Get(ce.TemplateId.ToString())!;
                            string nk = OfficialEncounterSchedule.NormalizeKey(tpl.InternalName);
                            if (slotCounts.TryGetValue(nk, out var arr))
                                arr[s]++;
                            run.VisitedDayEncounterIds.Add(tpl.Id);
                        }
                    }
                }
            }
        }

        SampleSlots(EHero.Vanessa, [3, 5, 8], runs: 350, seedBase: 510001);
        SampleSlots(EHero.Mak, [1, 5, 8], runs: 350, seedBase: 520001);
        SampleSlots(EHero.Vanessa, [8], runs: 700, seedBase: 530001); // 保证低概率 Mystery Box 充分命中

        foreach (var (key, arr) in slotCounts)
        {
            _output.WriteLine($"[P0-2] {key}: Left={arr[0]}, Mid={arr[1]}, Right={arr[2]}");
        }

        // Nufu / Zurphin's Safari / Mystery Box 仅入中槽（Slot 1），永不入左槽（Slot 0）与右槽（Slot 2）
        Assert.Equal(0, slotCounts["nufu"][0]);
        Assert.True(slotCounts["nufu"][1] > 0, "Nufu 应在 Day 3+ 中槽正常出场");
        Assert.Equal(0, slotCounts["nufu"][2]);

        Assert.Equal(0, slotCounts["zurphinssafari"][0]);
        Assert.True(slotCounts["zurphinssafari"][1] > 0, "Zurphin's Safari 应在 Day 5+ 中槽正常出场");
        Assert.Equal(0, slotCounts["zurphinssafari"][2]);

        Assert.Equal(0, slotCounts["mysterybox"][0]);
        Assert.True(slotCounts["mysterybox"][1] > 0, "Mystery Box 应在 Day 8+ 中槽正常出场");
        Assert.Equal(0, slotCounts["mysterybox"][2]);

        // Gunpowder Cache / Moonlit Meadow 仅入右槽（Slot 2），永不入左槽与中槽
        foreach (string rightKey in new[] { "gunpowdercache", "moonlitmeadow" })
        {
            Assert.Equal(0, slotCounts[rightKey][0]);
            Assert.Equal(0, slotCounts[rightKey][1]);
            Assert.True(slotCounts[rightKey][2] > 0, $"{rightKey} 应在右槽正常出场");
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // P0-3：Moonlit Meadow (Bronze) Day 3+ 绝迹 + 火药箱/月光草甸多阶重叠天零权重膨胀
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_3_GunpowderCacheAndMoonlitMeadow_NoBronzeLeakAfterDay2_AndZeroMultiTierWeightInflation()
    {
        var fx = Fx.Value;

        CardPool.CardTemplate FindExact(string name)
            => fx.Pool.OfType("EventEncounter").First(c =>
                !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.InternalName, name, StringComparison.OrdinalIgnoreCase));

        var mmBronze = FindExact("Moonlit Meadow (Bronze)");
        var mmSilver = FindExact("Moonlit Meadow (Silver)");
        var mmGold = FindExact("Moonlit Meadow (Gold)");
        var mmDiamond = FindExact("Moonlit Meadow (Diamond)");

        var gcSilver = FindExact("Gunpowder Cache (Silver)");
        var gcGold = FindExact("Gunpowder Cache (Gold)");
        var gcDiamond = FindExact("Gunpowder Cache (Diamond)");

        // 1) 严格分阶天数窗断言
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmBronze, 1, 1, HeroNames.Mak));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmBronze, 2, 1, HeroNames.Mak));
        foreach (int d in new[] { 3, 4, 5, 6, 8, 10 })
            Assert.False(ShopEngine.IsWithinOfficialDayWindow(mmBronze, d, 1, HeroNames.Mak), $"Moonlit Meadow (Bronze) 在 Day {d} 绝不允许入窗");

        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmSilver, 1, 1, HeroNames.Mak));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmSilver, 5, 1, HeroNames.Mak));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(mmSilver, 6, 1, HeroNames.Mak));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(mmGold, 4, 1, HeroNames.Mak));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmGold, 5, 1, HeroNames.Mak));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmGold, 10, 1, HeroNames.Mak));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(mmDiamond, 7, 1, HeroNames.Mak));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(mmDiamond, 8, 1, HeroNames.Mak));

        Assert.True(ShopEngine.IsWithinOfficialDayWindow(gcSilver, 1, 1, HeroNames.Vanessa));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(gcSilver, 5, 1, HeroNames.Vanessa));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(gcSilver, 6, 1, HeroNames.Vanessa));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(gcGold, 4, 1, HeroNames.Vanessa));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(gcGold, 5, 1, HeroNames.Vanessa));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(gcDiamond, 7, 1, HeroNames.Vanessa));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(gcDiamond, 8, 1, HeroNames.Vanessa));

        // 2) 实测采样：Day 3/5/8/10 绝不出现 Moonlit Meadow (Bronze)，且重叠天 Day 5 / Day 8 权重零膨胀
        (double DailyPct, Dictionary<string, int> TierHits) SampleKeyOnDay(EHero hero, int day, string targetKey, int runs, int seedBase)
        {
            int daysHit = 0;
            var tierHits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int r = 0; r < runs; r++)
            {
                var run = new RunState
                {
                    RunId = $"p03_{targetKey}_d{day}_{r}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = hero,
                    PlayMode = EPlayMode.Unranked,
                    Day = (uint)day,
                    RngSeed = seedBase + r * 67,
                    CustomRules = new CustomRunRuleSet(),
                };
                var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
                bool seenToday = false;

                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                    foreach (string instId in run.SelectionSet)
                    {
                        var tpl = fx.Pool.Get(run.Cards[instId].TemplateId.ToString())!;
                        if (OfficialEncounterSchedule.NormalizeKey(tpl.InternalName) == targetKey)
                        {
                            seenToday = true;
                            string tier = OfficialEncounterSchedule.TryExtractTierSuffix(tpl.InternalName, out var sfx) ? sfx : tpl.StartingTier;
                            tierHits[tier] = tierHits.GetValueOrDefault(tier) + 1;
                        }
                        run.VisitedDayEncounterIds.Add(tpl.Id);
                    }
                }
                if (seenToday) daysHit++;
            }

            return (100.0 * daysHit / runs, tierHits);
        }

        // Mak Day 3 / Day 5 / Day 8 / Day 10：Bronze 必须全程为 0；Day 5 目标 16.13%（非旧 44%）；Day 8 目标 6.53%（非旧 14.5%）
        var (_, mmD3Tiers) = SampleKeyOnDay(EHero.Mak, 3, "moonlitmeadow", runs: 300, seedBase: 610001);
        Assert.Equal(0, mmD3Tiers.GetValueOrDefault("Bronze"));

        var (mmD5Pct, mmD5Tiers) = SampleKeyOnDay(EHero.Mak, 5, "moonlitmeadow", runs: 600, seedBase: 620001);
        _output.WriteLine($"[P0-3] Mak Moonlit Meadow D5={mmD5Pct:F2}% (target 16.13%) tiers={string.Join(",", mmD5Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        Assert.Equal(0, mmD5Tiers.GetValueOrDefault("Bronze"));
        Assert.InRange(mmD5Pct, 9.0, 24.0);
        Assert.True(mmD5Tiers.GetValueOrDefault("Silver") > 0 && mmD5Tiers.GetValueOrDefault("Gold") > 0, "Day 5 月光草甸应合法混出 Silver 与 Gold");

        var (mmD8Pct, mmD8Tiers) = SampleKeyOnDay(EHero.Mak, 8, "moonlitmeadow", runs: 800, seedBase: 630001);
        _output.WriteLine($"[P0-3] Mak Moonlit Meadow D8={mmD8Pct:F2}% (target 6.53%) tiers={string.Join(",", mmD8Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        Assert.Equal(0, mmD8Tiers.GetValueOrDefault("Bronze"));
        Assert.Equal(0, mmD8Tiers.GetValueOrDefault("Silver"));
        Assert.InRange(mmD8Pct, 2.5, 11.5);
        Assert.True(mmD8Tiers.GetValueOrDefault("Gold") > 0 && mmD8Tiers.GetValueOrDefault("Diamond") > 0, "Day 8 月光草甸应合法混出 Gold 与 Diamond");

        var (_, mmD10Tiers) = SampleKeyOnDay(EHero.Mak, 10, "moonlitmeadow", runs: 300, seedBase: 635001);
        Assert.Equal(0, mmD10Tiers.GetValueOrDefault("Bronze"));

        // Vanessa Gunpowder Cache：Day 5 目标 15.00%（非旧 37%）；Day 8 目标 6.55%（非旧 10.3%+）
        var (gcD5Pct, gcD5Tiers) = SampleKeyOnDay(EHero.Vanessa, 5, "gunpowdercache", runs: 600, seedBase: 640001);
        _output.WriteLine($"[P0-3] Vanessa Gunpowder Cache D5={gcD5Pct:F2}% (target 15.00%) tiers={string.Join(",", gcD5Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        Assert.InRange(gcD5Pct, 8.0, 23.0);
        Assert.True(gcD5Tiers.GetValueOrDefault("Silver") > 0 && gcD5Tiers.GetValueOrDefault("Gold") > 0, "Day 5 火药箱应合法混出 Silver 与 Gold");

        var (gcD8Pct, gcD8Tiers) = SampleKeyOnDay(EHero.Vanessa, 8, "gunpowdercache", runs: 800, seedBase: 650001);
        _output.WriteLine($"[P0-3] Vanessa Gunpowder Cache D8={gcD8Pct:F2}% (target 6.55%) tiers={string.Join(",", gcD8Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        Assert.Equal(0, gcD8Tiers.GetValueOrDefault("Silver"));
        Assert.InRange(gcD8Pct, 2.5, 11.5);
        Assert.True(gcD8Tiers.GetValueOrDefault("Gold") > 0 && gcD8Tiers.GetValueOrDefault("Diamond") > 0, "Day 8 火药箱应合法混出 Gold 与 Diamond");
    }

    // ════════════════════════════════════════════════════════════════════════
    // P1-1：12 座 Always 野外定向附魔祭坛（D1–9 严禁 + 动态传送门隔离 + D10+ 低概率入中槽且单局唯一；Level Up / Languid / Tranquil 永禁）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P1_1_WildDay10EnchantPedestals_BlockedDays1To9AndPortals_AllowedDay10PlusSingleSpawn_LevelUpForeverBlocked()
    {
        var fx = Fx.Value;

        // 1) 12 座 Always 野外附魔祭坛静态规则、单局唯一与动态传送门隔离核验
        Assert.Equal(12, CardPool.WildDay10EnchantPedestalIds.Count);
        foreach (string id in CardPool.WildDay10EnchantPedestalIds)
        {
            var tpl = fx.Pool.Get(id);
            Assert.NotNull(tpl);
            Assert.Equal("PedestalEncounter", tpl!.Type);
            Assert.Equal("Always", tpl.SpawningEligibility, ignoreCase: true);
            Assert.DoesNotContain("(Level Up)", tpl.InternalName, StringComparison.OrdinalIgnoreCase);

            Assert.True(OfficialEncounterSchedule.TryGetRule(tpl, out var rule) && rule != null, $"野外祭坛 {tpl.InternalName} 应登记官服规则");
            Assert.Equal(EOfficialEncounterSlot.MiddlePedestal, rule!.Slot);
            Assert.Equal(10, rule.MinDay);
            Assert.True(rule.ExemptFromMaxDayTier);

            for (int d = 1; d <= 9; d++)
                Assert.False(ShopEngine.IsWithinOfficialDayWindow(tpl, d, 1), $"{tpl.InternalName} Day {d} 严禁入窗");
            Assert.True(ShopEngine.IsWithinOfficialDayWindow(tpl, 10, 1), $"{tpl.InternalName} Day 10 应允许入窗");
            Assert.True(ShopEngine.IsWithinOfficialDayWindow(tpl, 12, 1), $"{tpl.InternalName} Day 12 应允许入窗");

            Assert.True(CardPool.IsExcludedFromDynamicEncounterPool(tpl.Id, tpl.InternalName, tpl),
                $"{tpl.InternalName} 必须继续受动态传送门池隔离，严禁经 Aerodrome / Mysterious Portal 偷跑");
            Assert.True(ShopEngine.IsEffectiveSingleSpawnEncounter(tpl), $"{tpl.InternalName} 必须遵守 IsSingleSpawn 单局唯一");
        }

        // 2) 全部 (Level Up) 祭坛 + Languid Dunes / Tranquil Spring 严禁进入常规中槽规则与白昼基座池
        var forbiddenPedestals = fx.Pool.OfType("PedestalEncounter")
            .Where(c => c.InternalName.Contains("(Level Up)", StringComparison.OrdinalIgnoreCase)
                     || c.InternalName.StartsWith("Languid Dunes", StringComparison.OrdinalIgnoreCase)
                     || c.InternalName.StartsWith("Tranquil Spring", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(forbiddenPedestals);
        var hourlyVanessaPeds = fx.Pool.HourlyEncounters(HeroNames.Vanessa, "PedestalEncounter")
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var fp in forbiddenPedestals)
        {
            Assert.False(OfficialEncounterSchedule.TryGetRule(fp, out _), $"升级专用祭坛 {fp.InternalName} ({fp.Id}) 绝不能命中常规中槽规则");
            Assert.DoesNotContain(fp.Id, hourlyVanessaPeds);
            Assert.True(CardPool.IsExcludedFromDynamicEncounterPool(fp.Id, fp.InternalName, fp));
        }

        // 3) Day 1–9 抽样：0 次出现 12 座野外附魔祭坛
        for (int r = 0; r < 120; r++)
        {
            var run = new RunState
            {
                RunId = $"p11_d1to9_{r}",
                GameModeId = fx.Pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                RngSeed = 710001 + r * 31,
                CustomRules = new CustomRunRuleSet(),
            };
            var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
            for (uint d = 1; d <= 9; d++)
            {
                run.Day = d;
                run.VisitedDayEncounterIds.Clear();
                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                    foreach (string instId in run.SelectionSet)
                    {
                        string tid = run.Cards[instId].TemplateId.ToString();
                        Assert.DoesNotContain(tid, CardPool.WildDay10EnchantPedestalIds);
                        run.VisitedDayEncounterIds.Add(tid);
                    }
                }
            }
        }

        // 4) Day 10 抽样（800 局）：12 座野外附魔祭坛正常低概率进入中槽（Slot 1），且 0 次出现 (Level Up) / Languid / Tranquil
        int day10WildHitDays = 0;
        var distinctWildSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int day10Runs = 800;
        for (int r = 0; r < day10Runs; r++)
        {
            var run = new RunState
            {
                RunId = $"p11_d10_{r}",
                GameModeId = fx.Pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                Day = 10,
                RngSeed = 720001 + r * 43,
                CustomRules = new CustomRunRuleSet(),
            };
            var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
            bool hitToday = false;
            foreach (uint h in new uint[] { 1, 2, 4, 5 })
            {
                run.Hour = h;
                shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                Assert.Equal(3, run.SelectionSet.Count);
                for (int s = 0; s < 3; s++)
                {
                    string tid = run.Cards[run.SelectionSet[s]].TemplateId.ToString();
                    var tpl = fx.Pool.Get(tid)!;
                    Assert.DoesNotContain("(Level Up)", tpl.InternalName, StringComparison.OrdinalIgnoreCase);
                    Assert.False(tpl.InternalName.StartsWith("Languid Dunes", StringComparison.OrdinalIgnoreCase));
                    Assert.False(tpl.InternalName.StartsWith("Tranquil Spring", StringComparison.OrdinalIgnoreCase));

                    if (CardPool.WildDay10EnchantPedestalIds.Contains(tid))
                    {
                        Assert.Equal(1, s); // 仅允许出现在中槽
                        hitToday = true;
                        distinctWildSeen.Add(tid);
                        run.VisitedSingleSpawnEncounterIds.Add(tid);
                    }
                    run.VisitedDayEncounterIds.Add(tid);
                }
            }
            if (hitToday) day10WildHitDays++;
        }

        double day10WildPct = 100.0 * day10WildHitDays / day10Runs;
        _output.WriteLine($"[P1-1] Day 10 野外附魔祭坛合计日出现率={day10WildPct:F2}% ({day10WildHitDays}/{day10Runs}, 命中种类={distinctWildSeen.Count}/12)");
        Assert.InRange(day10WildPct, 6.0, 22.0);
        Assert.True(distinctWildSeen.Count >= 6, $"800 局 Day 10 应覆盖多种野外附魔祭坛，实际仅 {distinctWildSeen.Count} 种");

        // 5) 单局唯一（IsSingleSpawn）校验：一旦某座野外祭坛记录进 VisitedSingleSpawnEncounterIds，跨 Day 10–13 绝不重复刷出
        var singleSpawnRun = new RunState
        {
            RunId = "p11_single_spawn",
            GameModeId = fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            Day = 10,
            RngSeed = 730001,
            CustomRules = new CustomRunRuleSet(),
        };
        foreach (string id in CardPool.WildDay10EnchantPedestalIds)
            singleSpawnRun.VisitedSingleSpawnEncounterIds.Add(id);
        var ssShop = new ShopEngine(singleSpawnRun, fx.Pool, fx.Repo, singleSpawnRun.CustomRules, fx.ArchetypeIndex);
        for (int i = 0; i < 300; i++)
        {
            singleSpawnRun.Day = (uint)(10 + (i % 3));
            singleSpawnRun.Hour = new uint[] { 1, 2, 4, 5 }[i % 4];
            singleSpawnRun.VisitedDayEncounterIds.Clear();
            ssShop.DealHourEncounters(playerState: null, visitedTodayIds: singleSpawnRun.VisitedDayEncounterIds);
            foreach (string instId in singleSpawnRun.SelectionSet)
            {
                string tid = singleSpawnRun.Cards[instId].TemplateId.ToString();
                Assert.DoesNotContain(tid, CardPool.WildDay10EnchantPedestalIds);
            }
        }

        // 6) 动态传送门（Aerodrome & Mysterious Portal）在 Day 5 与 Day 10 均严禁偷跑 12 座野外附魔祭坛或 (Level Up) 祭坛
        const string aerodromeId = "f1302d1d-24e4-4d17-a434-3550af908ba3";
        foreach (uint portalDay in new uint[] { 5, 10 })
        {
            foreach (string portalId in new[] { aerodromeId, CardArchetypeIndex.MysteriousPortalEncounterId })
            {
                var pRun = new RunState
                {
                    RunId = $"p11_portal_d{portalDay}_{portalId[..8]}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = EHero.Vanessa,
                    Day = portalDay,
                    Hour = 2,
                    RngSeed = 740001 + (int)portalDay,
                    CustomRules = new CustomRunRuleSet(),
                };
                var pShop = new ShopEngine(pRun, fx.Pool, fx.Repo, pRun.CustomRules, fx.ArchetypeIndex);
                for (int i = 0; i < 80; i++)
                {
                    pShop.DealEncounterShelf(portalId, isReroll: i > 0);
                    foreach (string instId in pRun.SelectionSet)
                    {
                        var card = pRun.Cards[instId];
                        if (card.Type is not (ECardType.EventEncounter or ECardType.PedestalEncounter))
                            continue;
                        string tid = card.TemplateId.ToString();
                        var tpl = fx.Pool.Get(tid);
                        Assert.DoesNotContain(tid, CardPool.WildDay10EnchantPedestalIds);
                        if (tpl != null)
                        {
                            Assert.DoesNotContain("(Level Up)", tpl.InternalName, StringComparison.OrdinalIgnoreCase);
                            Assert.False(tpl.InternalName.StartsWith("Languid Dunes", StringComparison.OrdinalIgnoreCase));
                            Assert.False(tpl.InternalName.StartsWith("Tranquil Spring", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                }
            }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // P1-2：Kev's Armory 英雄天数门控 + Pol Pyg D4-5 归一化 + Bex/Wink/Day1 TFM 小时禁令权重补偿
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P1_2_HeroMinDayKevsArmory_PolPygNormalizedWeight_AndHourBanWeightCompensation()
    {
        var fx = Fx.Value;

        // 1) Kev's Armory：Vanessa Day 1–5 严禁、Day 6+ 允许；非 Vanessa Day 1 严禁、Day 2+ 允许
        var kevsTemplates = fx.Pool.OfType("EventEncounter")
            .Where(c => !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)
                     && OfficialEncounterSchedule.NormalizeKey(c.InternalName) == "kevsarmory")
            .ToList();
        Assert.True(kevsTemplates.Count >= 2, "DB 中应同时存在通用 Kev's Armory 与 Kev's Armory (Vanessa)");
        var kevsGeneric = kevsTemplates.First(c => !c.InternalName.Contains("Vanessa", StringComparison.OrdinalIgnoreCase));
        var kevsVanessa = kevsTemplates.First(c => c.InternalName.Contains("Vanessa", StringComparison.OrdinalIgnoreCase));

        for (int d = 1; d <= 5; d++)
        {
            Assert.False(ShopEngine.IsWithinOfficialDayWindow(kevsVanessa, d, 1, HeroNames.Vanessa), $"Vanessa Day {d} 严禁 Kev's Armory");
            Assert.False(ShopEngine.IsWithinOfficialDayWindow(kevsVanessa, d, 1), $"未传 hero 时单英雄模板 Kev's Armory (Vanessa) Day {d} 亦须禁止");
        }
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(kevsVanessa, 6, 1, HeroNames.Vanessa));
        Assert.False(ShopEngine.IsWithinOfficialDayWindow(kevsGeneric, 1, 1, HeroNames.Pygmalien));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(kevsGeneric, 2, 1, HeroNames.Pygmalien));
        Assert.True(ShopEngine.IsWithinOfficialDayWindow(kevsGeneric, 2, 1, HeroNames.Dooley));

        // 真实采样：Vanessa Day 2–5 零出现；Vanessa Day 6 与 Pygmalien Day 2 正常出现
        int SampleKeyHits(EHero hero, int[] days, string targetKey, int runs, int seedBase, out int bannedHourHits, int[]? bannedHours = null)
        {
            int hitDays = 0;
            bannedHourHits = 0;
            for (int r = 0; r < runs; r++)
            {
                var run = new RunState
                {
                    RunId = $"p12_{hero}_{targetKey}_{r}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = hero,
                    PlayMode = EPlayMode.Unranked,
                    RngSeed = seedBase + r * 59,
                    CustomRules = new CustomRunRuleSet(),
                };
                var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
                foreach (int d in days)
                {
                    run.Day = (uint)d;
                    run.VisitedDayEncounterIds.Clear();
                    bool seenToday = false;
                    foreach (uint h in new uint[] { 1, 2, 4, 5 })
                    {
                        run.Hour = h;
                        shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                        foreach (string instId in run.SelectionSet)
                        {
                            var tpl = fx.Pool.Get(run.Cards[instId].TemplateId.ToString())!;
                            if (OfficialEncounterSchedule.NormalizeKey(tpl.InternalName) == targetKey)
                            {
                                seenToday = true;
                                if (bannedHours != null && Array.Exists(bannedHours, bh => bh == (int)h))
                                    bannedHourHits++;
                            }
                            run.VisitedDayEncounterIds.Add(tpl.Id);
                        }
                    }
                    if (seenToday) hitDays++;
                }
            }
            return hitDays;
        }

        int vanessaEarlyKev = SampleKeyHits(EHero.Vanessa, [2, 3, 4, 5], "kevsarmory", runs: 150, seedBase: 810001, out _);
        Assert.Equal(0, vanessaEarlyKev);
        int vanessaD6Kev = SampleKeyHits(EHero.Vanessa, [6], "kevsarmory", runs: 300, seedBase: 815001, out _);
        Assert.True(vanessaD6Kev > 0, "Vanessa Day 6 应正常刷出 Kev's Armory");
        int pygD2Kev = SampleKeyHits(EHero.Pygmalien, [2], "kevsarmory", runs: 300, seedBase: 820001, out _);
        Assert.True(pygD2Kev > 0, "Pygmalien Day 2 应正常刷出 Kev's Armory");

        // 2) Pol 对 Pygmalien Day 4–5 英雄归一化权重（~15%~16%，不再被稀释 8 倍至 ~2%）
        var polRule = OfficialEncounterSchedule.RulesByKey["pol"];
        Assert.InRange(polRule.DailyOfferedPct[3], 14.0, 18.0);
        Assert.InRange(polRule.DailyOfferedPct[4], 14.0, 18.0);

        int pygPolD4Hits = SampleKeyHits(EHero.Pygmalien, [4], "pol", runs: 600, seedBase: 825001, out _);
        int pygPolD5Hits = SampleKeyHits(EHero.Pygmalien, [5], "pol", runs: 600, seedBase: 830001, out _);
        int vanPolD45Hits = SampleKeyHits(EHero.Vanessa, [4, 5], "pol", runs: 150, seedBase: 835001, out _);
        double pygPolD4Pct = 100.0 * pygPolD4Hits / 600.0;
        double pygPolD5Pct = 100.0 * pygPolD5Hits / 600.0;
        _output.WriteLine($"[P1-2] Pyg Pol: D4={pygPolD4Pct:F2}% (target 16.0%), D5={pygPolD5Pct:F2}% (target 15.5%), Vanessa D4-5={vanPolD45Hits}");
        Assert.Equal(0, vanPolD45Hits);
        Assert.InRange(pygPolD4Pct, 9.5, 24.0);
        Assert.InRange(pygPolD5Pct, 9.5, 24.0);

        // 3) 小时禁令有效小时数补偿（Bex / Wink / Day 1 Tiny Furry Monster）
        var bexRule = OfficialEncounterSchedule.RulesByKey["bex"];
        var winkRule = OfficialEncounterSchedule.RulesByKey["wink"];
        var tfmRule = OfficialEncounterSchedule.RulesByKey["tinyfurrymonster"];
        Assert.Equal(2, OfficialEncounterSchedule.GetAvailableDaytimeHours(bexRule, day: 2));
        Assert.Equal(2, OfficialEncounterSchedule.GetAvailableDaytimeHours(winkRule, day: 5));
        Assert.Equal(2, OfficialEncounterSchedule.GetAvailableDaytimeHours(tfmRule, day: 1));
        Assert.Equal(4, OfficialEncounterSchedule.GetAvailableDaytimeHours(tfmRule, day: 2));

        var bexTpl = FindByName(fx.Pool, "Bex", "EventEncounter");
        var winkTpl = FindByName(fx.Pool, "Wink", "EventEncounter");
        var tfmTpl = FindByName(fx.Pool, "Tiny Furry Creature", "EventEncounter");
        Assert.Equal(-Math.Log(1.0 - 0.1694) * 2.0, OfficialEncounterSchedule.GetEmpiricalDrawWeight(bexTpl, 2), 6);
        Assert.Equal(-Math.Log(1.0 - 0.0257) * 2.0, OfficialEncounterSchedule.GetEmpiricalDrawWeight(winkTpl, 5), 6);
        Assert.Equal(-Math.Log(1.0 - 0.7789) * 2.0, OfficialEncounterSchedule.GetEmpiricalDrawWeight(tfmTpl, 1), 6);

        int bexHits = SampleKeyHits(EHero.Vanessa, [2], "bex", runs: 800, seedBase: 840001, out int bexBanHits, bannedHours: [4, 5]);
        int winkHits = SampleKeyHits(EHero.Vanessa, [5], "wink", runs: 1000, seedBase: 850001, out int winkBanHits, bannedHours: [4, 5]);
        int tfmHits = SampleKeyHits(EHero.Vanessa, [1], "tinyfurrymonster", runs: 800, seedBase: 860001, out int tfmBanHits, bannedHours: [1, 2]);
        double bexPct = 100.0 * bexHits / 800.0;
        double winkPct = 100.0 * winkHits / 1000.0;
        double tfmPct = 100.0 * tfmHits / 800.0;
        _output.WriteLine($"[P1-2] Hour-ban compensated: Bex D2={bexPct:F2}% (target 16.94%), Wink D5={winkPct:F2}% (target 2.57%), TFM D1={tfmPct:F2}% (target 77.89%)");
        Assert.Equal(0, bexBanHits);
        Assert.Equal(0, winkBanHits);
        Assert.Equal(0, tfmBanHits);
        Assert.InRange(bexPct, 10.5, 25.0);
        Assert.InRange(winkPct, 1.0, 5.5);
        Assert.InRange(tfmPct, 69.0, 87.5);
    }

    // ════════════════════════════════════════════════════════════════════════
    // P2：右槽四阶免费物品重叠天（Day 2 / Day 6 / Day 10）合法混出相邻品阶，且单套总权重零膨胀
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P2_RightFreeTieredSuites_MixAdjacentTiersOnOverlapDays_WithoutWeightInflation()
    {
        var fx = Fx.Value;
        var catalog = fx.Pool.GetGuidOnlyHourlyCatalog();

        // 1) 目录层校验：带 RNG 重载在重叠天每套仍严格只产 1 张（零堆叠），且多次抽样可混出相邻品阶
        void VerifyCatalogOverlapMixing(int day, string lowerTier, string upperTier)
        {
            var observedArmoryTiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int seed = 1; seed <= 200; seed++)
            {
                var rng = new Random(9000 + day * 1000 + seed);
                var resolved = catalog.ResolveForHeroAndDay(HeroNames.Vanessa, day, rng, fx.Pool.TierChancesByDay);
                var ids = resolved.Select(x => x.Card.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // 每套 TieredSuite 严格至多投射 1 张，绝不堆叠权重
                foreach (var suite in catalog.TieredSuites)
                {
                    int hits = suite.VariantsByTier.Values.Count(v => ids.Contains(v.Id));
                    Assert.InRange(hits, 0, 1);
                }

                var armoryHits = resolved
                    .Where(x => OfficialEncounterSchedule.NormalizeKey(x.Card.InternalName) == "armory")
                    .ToList();
                Assert.Single(armoryHits);
                Assert.True(OfficialEncounterSchedule.TryExtractTierSuffix(armoryHits[0].Card.InternalName, out string t));
                observedArmoryTiers.Add(t);
            }

            Assert.Contains(lowerTier, observedArmoryTiers);
            Assert.Contains(upperTier, observedArmoryTiers);
            Assert.Equal(2, observedArmoryTiers.Count);
        }

        VerifyCatalogOverlapMixing(day: 2, lowerTier: "Bronze", upperTier: "Silver");
        VerifyCatalogOverlapMixing(day: 6, lowerTier: "Silver", upperTier: "Gold");
        VerifyCatalogOverlapMixing(day: 10, lowerTier: "Gold", upperTier: "Diamond");

        // 2) 真实 ShopEngine.DealHourEncounters 采样校验：标准四阶套组重叠天混出相邻品阶、无越阶泄露、单套总概率不膨胀
        var standardRightKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "armory", "workshop", "hospital", "pyre", "excavation",
            "blockparty", "deepseafishing", "obstaclecourse", "recyclingcenter", "securitycenter"
        };

        (Dictionary<string, int> StdTiers, double ArmoryPct) SampleOverlapDay(int day, int runs, int seedBase)
        {
            var stdTiers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int armoryDays = 0;

            for (int r = 0; r < runs; r++)
            {
                var run = new RunState
                {
                    RunId = $"p2_d{day}_{r}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = EHero.Vanessa,
                    PlayMode = EPlayMode.Unranked,
                    Day = (uint)day,
                    RngSeed = seedBase + r * 71,
                    CustomRules = new CustomRunRuleSet(),
                };
                var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules, fx.ArchetypeIndex);
                bool sawArmoryToday = false;

                foreach (uint h in new uint[] { 1, 2, 4, 5 })
                {
                    run.Hour = h;
                    shop.DealHourEncounters(playerState: null, visitedTodayIds: run.VisitedDayEncounterIds);
                    foreach (string instId in run.SelectionSet)
                    {
                        var tpl = fx.Pool.Get(run.Cards[instId].TemplateId.ToString())!;
                        string nk = OfficialEncounterSchedule.NormalizeKey(tpl.InternalName);
                        if (standardRightKeys.Contains(nk) && OfficialEncounterSchedule.TryExtractTierSuffix(tpl.InternalName, out string tier))
                        {
                            stdTiers[tier] = stdTiers.GetValueOrDefault(tier) + 1;
                        }
                        if (nk == "armory")
                            sawArmoryToday = true;
                        run.VisitedDayEncounterIds.Add(tpl.Id);
                    }
                }
                if (sawArmoryToday) armoryDays++;
            }

            return (stdTiers, 100.0 * armoryDays / runs);
        }

        var (d2Tiers, armoryD2Pct) = SampleOverlapDay(2, runs: 600, seedBase: 910001);
        var (d6Tiers, armoryD6Pct) = SampleOverlapDay(6, runs: 600, seedBase: 920001);
        var (d10Tiers, armoryD10Pct) = SampleOverlapDay(10, runs: 600, seedBase: 930001);

        _output.WriteLine($"[P2] Day 2 std right tiers={string.Join(",", d2Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}, Armory={armoryD2Pct:F2}% (target 25.43%)");
        _output.WriteLine($"[P2] Day 6 std right tiers={string.Join(",", d6Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}, Armory={armoryD6Pct:F2}% (target 20.20%)");
        _output.WriteLine($"[P2] Day 10 std right tiers={string.Join(",", d10Tiers.Select(kv => $"{kv.Key}:{kv.Value}"))}, Armory={armoryD10Pct:F2}% (target 5.67%)");

        // Day 2：Bronze + Silver 合法混出，0 Gold / 0 Diamond，Armory 不膨胀
        Assert.True(d2Tiers.GetValueOrDefault("Bronze") > 0 && d2Tiers.GetValueOrDefault("Silver") > 0, "Day 2 标准右槽套组应合法混出 Bronze 与 Silver");
        Assert.Equal(0, d2Tiers.GetValueOrDefault("Gold"));
        Assert.Equal(0, d2Tiers.GetValueOrDefault("Diamond"));
        Assert.InRange(armoryD2Pct, 17.0, 35.0);

        // Day 6：Silver + Gold 合法混出，0 Bronze / 0 Diamond，Armory 不膨胀
        Assert.True(d6Tiers.GetValueOrDefault("Silver") > 0 && d6Tiers.GetValueOrDefault("Gold") > 0, "Day 6 标准右槽套组应合法混出 Silver 与 Gold");
        Assert.Equal(0, d6Tiers.GetValueOrDefault("Bronze"));
        Assert.Equal(0, d6Tiers.GetValueOrDefault("Diamond"));
        Assert.InRange(armoryD6Pct, 12.0, 29.0);

        // Day 10：Gold + Diamond 合法混出，0 Bronze / 0 Silver，Armory 不膨胀
        Assert.True(d10Tiers.GetValueOrDefault("Gold") > 0 && d10Tiers.GetValueOrDefault("Diamond") > 0, "Day 10 标准右槽套组应合法混出 Gold 与 Diamond");
        Assert.Equal(0, d10Tiers.GetValueOrDefault("Bronze"));
        Assert.Equal(0, d10Tiers.GetValueOrDefault("Silver"));
        Assert.InRange(armoryD10Pct, 2.0, 11.0);
    }
}
