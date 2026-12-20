using System.Reflection;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Advisor;
using BazaarServer.Data;
using Xunit;
using CoreMonsterTemplate = BazaarCore.Models.MonsterTemplate;

namespace BazaarCore.Tests;

/// <summary>
/// 军师分时段单卡伤防统计（15s / 30s / 45s）与第 9 天神庙野怪（patchboss52）精确配对识别行为单测。
/// </summary>
public sealed class AdvisorMetricsAndBoss52Tests
{
    private const string TempleGuardianEncounterId = "d1dc075f-f5d4-4bb7-9655-55591e123941";
    private const string TempleGuardianMonsterId = "5c185768-3f09-4b9a-87c8-9b8e95d43b5b";

    [Fact]
    public void CaptureAndAggregate_TwoSamples_MatchesMetrics5SelfTestValues()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        var capMethod = typeof(CombatAnalyticsEngine).GetMethod("CaptureBoardSample", flags);
        var aggMethod = typeof(CombatAnalyticsEngine).GetMethod("AggregateSideSamples", flags);
        Assert.NotNull(capMethod);
        Assert.NotNull(aggMethod);

        var samples = Array.CreateInstance(capMethod!.ReturnType, 2);
        int[] timestamps = [14999, 15000, 30000, 45000, 60000];
        for (int idx = 0; idx < 2; idx++)
        {
            var sink = new CombatMetricsSink(trackCardAndEdgeDetails: true, initialCardCapacity: 24, initialEdgeCapacity: 64);
            foreach (int ms in timestamps)
            {
                sink.OnDamage(ms, 0, 1, CombatDamageKind.Direct, 10 + idx * 2, 0, 10, false, "p", null);
                sink.OnDefense(ms, 0, CombatDefenseKind.Shield, 20, 20, false, "p", null);
            }

            object sample = capMethod.Invoke(null, [sink, new CombatResult(), 0])!;
            samples.SetValue(sample, idx);
        }

        object emptyMeta = Activator.CreateInstance(aggMethod!.GetParameters()[1].ParameterType)!;
        object sideAgg = aggMethod.Invoke(null, [samples, emptyMeta, 0])!;
        var cards = Assert.IsType<List<CardAnalyticsSummary>>(sideAgg.GetType().GetField("Cards")!.GetValue(sideAgg));
        var card = Assert.Single(cards);

        Assert.Equal("p", card.InstanceId);
        Assert.Equal(11.0, card.Damage15);
        Assert.Equal(22.0, card.Damage30);
        Assert.Equal(33.0, card.Damage45);
        Assert.Equal(20.0, card.Defense15);
        Assert.Equal(40.0, card.Defense30);
        Assert.Equal(60.0, card.Defense45);
        Assert.Equal(55.0, card.AvgDirectDamage);
        Assert.Equal(100.0, card.AvgShieldGained);
    }

    [Fact]
    public void MetricsSink_WindowedAccumulation_HandlesBoundsAllDefenseKindsAndReset()
    {
        var sink = new CombatMetricsSink(trackCardAndEdgeDetails: true);

        // 负时间会被无符号边界 (uint)timeMs < sec*1000u 排除，不应计入 15/30/45s 窗口
        sink.OnDamage(-1, 0, 1, CombatDamageKind.Direct, 99, 0, 99, false, "card_a", null);
        sink.OnDefense(-1, 0, CombatDefenseKind.Shield, 99, 99, false, "card_a", null);

        // 非直伤（Burn / Poison）不计入单卡 Damage15/30/45
        sink.OnDamage(1000, 0, 1, CombatDamageKind.Burn, 50, 0, 50, false, "card_a", null);
        sink.OnDamage(1000, 0, 1, CombatDamageKind.Poison, 50, 0, 50, false, "card_a", null);

        // 四种单卡有效防御均应按窗口累加；EffectiveRegen 不计入单卡窗口防御
        sink.OnDefense(1000, 0, CombatDefenseKind.Shield, 10, 10, false, "card_a", null);
        sink.OnDefense(14999, 0, CombatDefenseKind.HealthMaxGain, 15, 15, false, "card_a", null);
        sink.OnDefense(15000, 0, CombatDefenseKind.EffectiveHeal, 40, 25, false, "card_a", null);
        sink.OnDefense(30000, 0, CombatDefenseKind.EffectiveLifesteal, 50, 35, false, "card_a", null);
        sink.OnDefense(2000, 0, CombatDefenseKind.EffectiveRegen, 30, 30, false, "card_a", null);
        sink.OnDefense(45000, 0, CombatDefenseKind.Shield, 70, 70, false, "card_a", null);

        // 直伤精确边界验证
        sink.OnDamage(0, 0, 1, CombatDamageKind.Direct, 5, 0, 5, false, "card_a", null);
        sink.OnDamage(29999, 0, 1, CombatDamageKind.Direct, 7, 0, 7, false, "card_a", null);
        sink.OnDamage(44999, 0, 1, CombatDamageKind.Direct, 9, 0, 9, false, "card_a", null);
        sink.OnDamage(45000, 0, 1, CombatDamageKind.Direct, 100, 0, 100, false, "card_a", null);

        Assert.Equal(1, sink.CardCount);
        var slot = sink.CardsSpan[0];
        Assert.Equal(5.0, slot.Damage15);
        Assert.Equal(12.0, slot.Damage30);
        Assert.Equal(21.0, slot.Damage45);
        Assert.Equal(25.0, slot.Defense15);
        Assert.Equal(50.0, slot.Defense30);
        Assert.Equal(85.0, slot.Defense45);

        // Reset 后复用槽位必须彻底清零，无历史残留
        sink.Reset();
        sink.OnDamage(1000, 0, 1, CombatDamageKind.Direct, 7, 0, 7, false, "card_a", null);
        sink.OnDefense(1000, 0, CombatDefenseKind.Shield, 8, 8, false, "card_a", null);

        Assert.Equal(1, sink.CardCount);
        var reused = sink.CardsSpan[0];
        Assert.Equal(7.0, reused.Damage15);
        Assert.Equal(7.0, reused.Damage30);
        Assert.Equal(7.0, reused.Damage45);
        Assert.Equal(8.0, reused.Defense15);
        Assert.Equal(8.0, reused.Defense30);
        Assert.Equal(8.0, reused.Defense45);
    }

    [Fact]
    public void BuildBoardDto_AssignsWindowedMetricsAndSerializesCamelCaseJson()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var boardResult = new BoardAnalysisResult
        {
            PlayerId = "p1",
            Hero = HeroNames.Vanessa,
            PlayerInitialMaxHp = 1000,
            TargetHealth = 2500,
            SampleCount = 2,
            HorizonMs = 60_000,
            AvgDurationMs = 60_000,
            Cards =
            [
                new CardAnalyticsSummary
                {
                    InstanceId = "inst_1",
                    TemplateId = "tpl_custom",
                    CardName = "Test Blade",
                    SideIndex = 0,
                    IsSkill = false,
                    AvgFirstCastMs = 2000,
                    AvgCastCount = 12,
                    AvgDirectDamage = 55.5,
                    Damage15 = 11.25,
                    Damage30 = 22.5,
                    Damage45 = 33.75,
                    AvgShieldGained = 100.4,
                    Defense15 = 20.1,
                    Defense30 = 40.2,
                    Defense45 = 60.3,
                }
            ],
        };

        var dto = AdvisorService.BuildBoardDto(boardResult, repo, 30_000);
        var cardDto = Assert.Single(dto.Cards);
        Assert.Equal(11.25, cardDto.Damage15);
        Assert.Equal(22.5, cardDto.Damage30);
        Assert.Equal(33.75, cardDto.Damage45);
        Assert.Equal(20.1, cardDto.Defense15);
        Assert.Equal(40.2, cardDto.Defense30);
        Assert.Equal(60.3, cardDto.Defense45);

        string json = JsonSerializer.Serialize(dto, AdvisorEndpoints.AdvisorJsonOpts);
        using var doc = JsonDocument.Parse(json);
        var cardJson = doc.RootElement.GetProperty("cards")[0];

        Assert.Equal(11.25, cardJson.GetProperty("damage15").GetDouble());
        Assert.Equal(22.5, cardJson.GetProperty("damage30").GetDouble());
        Assert.Equal(33.75, cardJson.GetProperty("damage45").GetDouble());
        Assert.Equal(20.1, cardJson.GetProperty("defense15").GetDouble());
        Assert.Equal(40.2, cardJson.GetProperty("defense30").GetDouble());
        Assert.Equal(60.3, cardJson.GetProperty("defense45").GetDouble());
    }

    [Fact]
    public void AnalyzeBoard_EndToEnd_ProducesMonotonicWindowedMetricsAndMatchesBoardDto()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var player = new PlayerState(
            "p_window_e2e",
            "p_window_e2e",
            HeroNames.Vanessa,
            initialHealthMax: 800,
            initialPrestige: 20,
            initialGold: 10,
            unlockedHandSlots: 10);

        player.Hand.TryAddAuto(CreateActiveItem("e2e_sword", 5000, new RuleNode
        {
            Type = "TActionPlayerDamage",
            Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" },
            ReferenceValue = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(30.0) }
        }));
        player.Hand.TryAddAuto(CreateActiveItem("e2e_shield", 5000, new RuleNode
        {
            Type = "TActionPlayerShieldApply",
            Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Self" },
            ReferenceValue = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(40.0) }
        }));

        var analysis = CombatAnalyticsEngine.AnalyzeBoard(
            repo,
            player,
            new BoardAnalysisOptions
            {
                SampleCount = 2,
                BaseSeed = 177,
                TargetHealth = 5000,
                HorizonMs = 60_000,
                SandstormEnabled = false,
            });

        var sword = Assert.Single(analysis.Cards, c => c.InstanceId == "e2e_sword");
        var shield = Assert.Single(analysis.Cards, c => c.InstanceId == "e2e_shield");

        Assert.True(sword.Damage15 > 0, $"期望 15s 伤害大于 0，实际={sword.Damage15}");
        Assert.True(sword.Damage15 <= sword.Damage30 && sword.Damage30 <= sword.Damage45 && sword.Damage45 <= sword.AvgDirectDamage + 0.01);
        Assert.True(shield.Defense15 > 0, $"期望 15s 防御大于 0，实际={shield.Defense15}");
        Assert.True(shield.Defense15 <= shield.Defense30 && shield.Defense30 <= shield.Defense45 && shield.Defense45 <= shield.AvgDefenseTotal + 0.01);

        var dto = AdvisorService.BuildBoardDto(analysis, repo, 30_000);
        var swordDto = Assert.Single(dto.Cards, c => c.InstanceId == "e2e_sword");
        var shieldDto = Assert.Single(dto.Cards, c => c.InstanceId == "e2e_shield");
        Assert.Equal(sword.Damage15, swordDto.Damage15);
        Assert.Equal(sword.Damage30, swordDto.Damage30);
        Assert.Equal(sword.Damage45, swordDto.Damage45);
        Assert.Equal(shield.Defense15, shieldDto.Defense15);
        Assert.Equal(shield.Defense30, shieldDto.Defense30);
        Assert.Equal(shield.Defense45, shieldDto.Defense45);
    }

    [Fact]
    public void TryResolvePlayableMonster_ExemptsVerifiedTempleGuardianPair_AndRejectsWrongCombinations()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var templeEncTpl = repo.GetCard(TempleGuardianEncounterId);
        Assert.NotNull(templeEncTpl);
        Assert.True(repo.MonstersById.TryGetValue(TempleGuardianMonsterId, out var templeMonster));
        Assert.NotNull(templeMonster);

        // 先验证该怪物确实落入 MonsterPool 的排除名单（确保本次放行是精确例外，而非原本就能通过）
        Assert.True(MonsterPool.IsExcludedDevOrTestMonsterName(templeMonster!.InternalName));

        // 1. 精确配对（小写 / 大写）放行
        Assert.True(AdvisorService.TryResolvePlayableMonster(
            TempleGuardianEncounterId,
            templeEncTpl,
            repo,
            out string resolvedIdLower,
            out CoreMonsterTemplate? resolvedMonsterLower));
        Assert.Equal(TempleGuardianMonsterId, resolvedIdLower, ignoreCase: true);
        Assert.Same(templeMonster, resolvedMonsterLower);

        Assert.True(AdvisorService.TryResolvePlayableMonster(
            TempleGuardianEncounterId.ToUpperInvariant(),
            templeEncTpl,
            repo,
            out string resolvedIdUpper,
            out CoreMonsterTemplate? resolvedMonsterUpper));
        Assert.Equal(TempleGuardianMonsterId, resolvedIdUpper, ignoreCase: true);
        Assert.Same(templeMonster, resolvedMonsterUpper);

        // 2. 仅匹配事件 ID、怪物 ID 不同（另一只被排除的 dev/test 怪物）必须拒绝
        var otherExcludedMonster = repo.MonstersById.Values.First(m =>
            !string.Equals(m.Id, TempleGuardianMonsterId, StringComparison.OrdinalIgnoreCase) &&
            MonsterPool.IsExcludedDevOrTestMonsterName(m.InternalName));
        var wrongMonsterEncTpl = new CardTemplate
        {
            Id = TempleGuardianEncounterId,
            Type = "CombatEncounter",
            CombatantType = new RuleNode { MonsterTemplateId = otherExcludedMonster.Id },
        };
        Assert.False(AdvisorService.TryResolvePlayableMonster(
            TempleGuardianEncounterId,
            wrongMonsterEncTpl,
            repo,
            out string badMonsterId,
            out CoreMonsterTemplate? badMonster));
        Assert.Equal(string.Empty, badMonsterId);
        Assert.Null(badMonster);

        // 3. 仅匹配怪物 ID、事件 ID 不同必须拒绝
        Assert.False(AdvisorService.TryResolvePlayableMonster(
            "00000000-0000-0000-0000-000000000001",
            templeEncTpl,
            repo,
            out string wrongEncMonsterId,
            out CoreMonsterTemplate? wrongEncMonster));
        Assert.Equal(string.Empty, wrongEncMonsterId);
        Assert.Null(wrongEncMonster);

        // 4. 非 CombatEncounter 即使 ID 配对也必须拒绝
        var nonCombatTpl = new CardTemplate
        {
            Id = TempleGuardianEncounterId,
            Type = "EventEncounter",
            CombatantType = new RuleNode { MonsterTemplateId = TempleGuardianMonsterId },
        };
        Assert.False(AdvisorService.TryResolvePlayableMonster(
            TempleGuardianEncounterId,
            nonCombatTpl,
            repo,
            out _,
            out _));

        // 5. 怪物 ID 在仓库中不存在时必须拒绝（须先通过正常仓库校验）
        var missingMonsterTpl = new CardTemplate
        {
            Id = TempleGuardianEncounterId,
            Type = "CombatEncounter",
            CombatantType = new RuleNode { MonsterTemplateId = "99999999-9999-9999-9999-999999999999" },
        };
        Assert.False(AdvisorService.TryResolvePlayableMonster(
            TempleGuardianEncounterId,
            missingMonsterTpl,
            repo,
            out _,
            out _));

        // 6. 正常未排除的常规战斗野怪继续正常放行
        var normalEncTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(c.CombatantType?.MonsterTemplateId) &&
            repo.MonstersById.TryGetValue(c.CombatantType!.MonsterTemplateId!, out var m) &&
            !MonsterPool.IsExcludedDevOrTestMonsterName(m.InternalName));
        Assert.True(AdvisorService.TryResolvePlayableMonster(
            normalEncTpl.Id,
            normalEncTpl,
            repo,
            out string normalMonsterId,
            out CoreMonsterTemplate? normalMonster));
        Assert.Equal(normalEncTpl.CombatantType!.MonsterTemplateId, normalMonsterId, ignoreCase: true);
        Assert.NotNull(normalMonster);
    }

    private static CardInstance CreateActiveItem(string id, int cooldownMs, RuleNode action)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["CooldownMax"] = cooldownMs },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = action,
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }
}
