using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Planner;

namespace BazaarCore.Tests;

/// <summary>
/// 镜像英雄级自定义参数（秒回/护盾/金币/收入/全局暴击%/减伤%/开局灼烧/开局剧毒/胜败场）全链路回归测试：
/// 覆盖旧 JSON 向后兼容、校验器范围与显式 0 保留、ToPlayerState + CombatSimulator 真实战斗结算、
/// CombatSimConverter 首帧基线透传，以及实盘快照录制/往返无损性。
/// </summary>
public sealed class GhostHeroParamsTests : IClassFixture<SharedGameDataFixture>
{
    private readonly SharedGameDataFixture _fx;

    public GhostHeroParamsTests(SharedGameDataFixture fx)
    {
        _fx = fx;
    }

    private static CardInstance? FindPureDamageWeapon(BazaarCore.Data.GameDataRepository repo, bool requireZeroCrit)
    {
        foreach (var tpl in repo.CardsById.Values)
        {
            if (tpl.Type != "Item") continue;
            var inst = new CardInstance(tpl, tpl.DefaultTier, null, "probe_" + tpl.Id);
            double cd = inst.GetAttribute("CooldownMax");
            double dmg = inst.GetAttribute("DamageAmount");
            double burn = inst.GetAttribute("BurnApplyAmount");
            double poison = inst.GetAttribute("PoisonApplyAmount");
            double crit = inst.GetAttribute("CritChance");
            if (cd > 0 && cd <= 5000 && dmg >= 10 && burn <= 0 && poison <= 0 && (!requireZeroCrit || crit <= 0))
                return inst;
        }
        return null;
    }

    [Fact]
    public void LegacyBoardJsonWithoutNewHeroFields_IsBackwardCompatible()
    {
        var repo = _fx.Repo;
        var pool = _fx.CreateIsolatedCardPool();
        const string legacyJson = """
        {
          "day": 3,
          "hero": "Vanessa",
          "level": 4,
          "healthMax": 520,
          "prestige": 18,
          "wins": 2,
          "losses": 1,
          "items": [],
          "skills": []
        }
        """;

        using var doc = JsonDocument.Parse(legacyJson);
        var val = GhostBoardValidator.ValidateAndNormalize(3, doc.RootElement, repo, pool);

        Assert.True(val.Ok, string.Join("; ", val.Errors));
        Assert.NotNull(val.Board);
        var b = val.Board!;
        Assert.Equal(520, b.HealthMax);
        Assert.Equal(0, b.HealthRegen);
        Assert.Equal(0, b.Shield);
        Assert.Equal(0, b.Gold);
        Assert.Null(b.Income);
        Assert.Equal(GameDefaults.StartingIncome, b.EffectiveIncome);
        Assert.Equal(0, b.CritChance);
        Assert.Equal(0, b.PercentDamageReduction);
        Assert.Equal(0, b.Burn);
        Assert.Equal(0, b.Poison);

        var ps = PvpGhostPool.ToPlayerState(b, repo);
        Assert.Equal(520, ps.HealthMax);
        Assert.Equal(GameDefaults.StartingIncome, ps.Income);
        Assert.Equal(0, ps.Gold);
        Assert.Equal(0, ps.Shield);
        Assert.Equal(0, ps.Burn);
        Assert.Equal(0, ps.Poison);
        Assert.Equal(0.0, ps.GetAttribute("HealthRegen"));
        Assert.Equal(0.0, ps.GetAttribute("CritChance"));
        Assert.Equal(0.0, ps.GetAttribute("PercentDamageReduction"));
    }

    [Fact]
    public void Validator_AcceptsAllHeroParams_PreservesExplicitZeroIncome_AndRejectsOutOfRange()
    {
        var repo = _fx.Repo;
        var pool = _fx.CreateIsolatedCardPool();
        const string validJson = """
        {
          "day": 5,
          "hero": "Pygmalien",
          "level": 8,
          "healthMax": 2400,
          "healthRegen": 75,
          "shield": 450,
          "gold": 180,
          "income": 0,
          "critChance": 35,
          "percentDamageReduction": 25,
          "burn": 12,
          "poison": 8,
          "prestige": 15,
          "wins": 4,
          "losses": 1,
          "items": [],
          "skills": []
        }
        """;

        using var doc = JsonDocument.Parse(validJson);
        var val = GhostBoardValidator.ValidateAndNormalize(5, doc.RootElement, repo, pool);
        Assert.True(val.Ok, string.Join("; ", val.Errors));
        var b = val.Board!;
        Assert.Equal(2400, b.HealthMax);
        Assert.Equal(75, b.HealthRegen);
        Assert.Equal(450, b.Shield);
        Assert.Equal(180, b.Gold);
        Assert.Equal(0, b.Income);
        Assert.Equal(0, b.EffectiveIncome);
        Assert.Equal(35, b.CritChance);
        Assert.Equal(25, b.PercentDamageReduction);
        Assert.Equal(12, b.Burn);
        Assert.Equal(8, b.Poison);
        Assert.Equal(4, b.Wins);
        Assert.Equal(1, b.Losses);

        // 二次强类型校验幂等
        var val2 = GhostBoardValidator.ValidateAndNormalize(5, b, repo, pool);
        Assert.True(val2.Ok, string.Join("; ", val2.Errors));
        Assert.Equal(75, val2.Board!.HealthRegen);
        Assert.Equal(0, val2.Board!.Income);

        // 越界校验必须报中文错并钳位
        const string invalidJson = """
        {
          "day": 5,
          "hero": "Vanessa",
          "level": 5,
          "healthMax": 500,
          "healthRegen": -10,
          "shield": 2000000,
          "gold": -5,
          "income": 999999,
          "critChance": 150,
          "percentDamageReduction": 120,
          "burn": -1,
          "poison": 2000000,
          "prestige": 20,
          "items": [],
          "skills": []
        }
        """;
        using var badDoc = JsonDocument.Parse(invalidJson);
        var badVal = GhostBoardValidator.ValidateAndNormalize(5, badDoc.RootElement, repo, pool);
        Assert.False(badVal.Ok);
        Assert.Contains(badVal.Errors, e => e.Contains("秒回"));
        Assert.Contains(badVal.Errors, e => e.Contains("开局护盾"));
        Assert.Contains(badVal.Errors, e => e.Contains("金币"));
        Assert.Contains(badVal.Errors, e => e.Contains("收入"));
        Assert.Contains(badVal.Errors, e => e.Contains("全局暴击率"));
        Assert.Contains(badVal.Errors, e => e.Contains("减伤"));
        Assert.Contains(badVal.Errors, e => e.Contains("开局灼烧"));
        Assert.Contains(badVal.Errors, e => e.Contains("开局剧毒"));
    }

    [Fact]
    public void GhostCombat_ShieldRegenAndDamageReduction_WorkInSimulatorAndInitialBaseline()
    {
        var repo = _fx.Repo;
        var weaponProbe = FindPureDamageWeapon(repo, requireZeroCrit: false);
        Assert.NotNull(weaponProbe);

        var p1 = new PlayerState("p1", "Tester", "Vanessa", 3000, 20, 10, 10);
        p1.Hand.TryAddAuto(new CardInstance(weaponProbe!.Template, weaponProbe.Tier, null, "p1_wpn"));
        p1.PrepareForCombat();

        var ghost = new PvpGhostPool.GhostBoard
        {
            BoardId = "test_hero_params_survive",
            Day = 5,
            Hero = "Pygmalien",
            Level = 6,
            HealthMax = 1000,
            HealthRegen = 60,
            Shield = 300,
            Gold = 123,
            Income = 45,
            PercentDamageReduction = 50,
            Prestige = 20,
            Wins = 4,
            Losses = 1,
            UnlockedSlotsMask = 1023,
        };

        var p2 = PvpGhostPool.ToPlayerState(ghost, repo);
        Assert.Equal(123, p2.Gold);
        Assert.Equal(45, p2.Income);
        Assert.Equal(60.0, p2.GetAttribute("HealthRegen"));
        Assert.Equal(50.0, p2.GetAttribute("PercentDamageReduction"));
        Assert.Equal(300, p2.Shield);

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 42, combatType: "pvp", recordTimeline: true, recordEvents: true, syncPermanentChanges: false);
        Assert.NotEmpty(result.Timeline);

        var firstSnap = result.Timeline[0];
        Assert.Equal(300, firstSnap.P2Shield);
        Assert.Equal(60, firstSnap.P2Regen);
        Assert.Equal(50, firstSnap.P2PercentDamageReduction);

        // CombatSimConverter 首帧基线（RunEngine 写入 _run.OpponentAttributes 的权威来源）必须 100% 透传
        var baseline = CombatSimConverter.CreateInitialPlayerBaseline(firstSnap, result.Events);
        Assert.Equal(300, baseline.P2Shield);
        Assert.Equal(60, baseline.P2Regen);
        Assert.Equal(50, baseline.P2PercentDamageReduction);

        // 确认对手的开局护盾确实在战斗中吸收了伤害，且触发了 RegenTick 回血
        Assert.Contains(result.Events, ev => ev.Type == CombatEventType.DamageApplied && ev.TargetPlayerId == p2.PlayerId && ev.ShieldAbsorbed > 0);
        Assert.Contains(result.Events, ev => ev.Type == CombatEventType.RegenTick && ev.TargetPlayerId == p2.PlayerId && ev.Value > 0);
    }

    [Fact]
    public void GhostCombat_InitialBurnAndPoison_TickRealDamageFromStart()
    {
        var repo = _fx.Repo;
        var p1 = new PlayerState("p1", "Tester", "Vanessa", 5000, 20, 10, 10);
        p1.PrepareForCombat();

        var ghost = new PvpGhostPool.GhostBoard
        {
            BoardId = "test_hero_params_dots",
            Day = 3,
            Hero = "Mak",
            Level = 4,
            HealthMax = 400,
            Burn = 25,
            Poison = 20,
            Prestige = 20,
            UnlockedSlotsMask = 1023,
        };

        var p2 = PvpGhostPool.ToPlayerState(ghost, repo);
        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 7, combatType: "pvp", recordTimeline: true, recordEvents: true, syncPermanentChanges: false, modifiers: null, sandstormEnabled: false);

        Assert.NotEmpty(result.Timeline);
        Assert.Equal(25, result.Timeline[0].P2Burn);
        Assert.Equal(20, result.Timeline[0].P2Poison);

        var baseline = CombatSimConverter.CreateInitialPlayerBaseline(result.Timeline[0], result.Events);
        Assert.Equal(25, baseline.P2Burn);
        Assert.Equal(20, baseline.P2Poison);

        Assert.Contains(result.Events, ev => ev.Type == CombatEventType.BurnTick && ev.TargetPlayerId == p2.PlayerId && ev.Value > 0);
        Assert.Contains(result.Events, ev => ev.Type == CombatEventType.PoisonTick && ev.TargetPlayerId == p2.PlayerId && ev.Value > 0);
        Assert.Equal(0, result.Player2RemainingHp);
    }

    [Fact]
    public void GhostCombat_GlobalCritChance100_ForcesAllOpponentWeaponHitsToCrit()
    {
        var repo = _fx.Repo;
        var zeroCritWeapon = FindPureDamageWeapon(repo, requireZeroCrit: true);
        Assert.NotNull(zeroCritWeapon);

        var p1 = new PlayerState("p1", "Tester", "Vanessa", 2000, 20, 10, 10);
        p1.PrepareForCombat();

        var ghost = new PvpGhostPool.GhostBoard
        {
            BoardId = "test_hero_params_crit",
            Day = 4,
            Hero = "Vanessa",
            Level = 5,
            HealthMax = 2000,
            CritChance = 100,
            Prestige = 20,
            UnlockedSlotsMask = 1023,
            Items = new List<PvpGhostPool.GhostItem>
            {
                new()
                {
                    Slot = 0,
                    Width = zeroCritWeapon!.Template.CardSize switch { CardSize.Large => 3, CardSize.Medium => 2, _ => 1 },
                    TemplateId = zeroCritWeapon.Template.Id,
                    InternalName = zeroCritWeapon.Template.InternalName,
                    Tier = zeroCritWeapon.Tier.ToString(),
                }
            },
        };

        var p2 = PvpGhostPool.ToPlayerState(ghost, repo);
        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 99, combatType: "pvp", recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        var oppHits = result.Events
            .Where(ev => ev.Type == CombatEventType.DamageApplied && ev.SourcePlayerId == p2.PlayerId && ev.TargetPlayerId == p1.PlayerId && ev.Value > 0)
            .ToList();
        Assert.NotEmpty(oppHits);
        Assert.All(oppHits, ev => Assert.True(ev.IsCrit, "全局暴击率 100% 时对手武器每次命中都应暴击"));
    }

    [Fact]
    public void RunSnapshotAndJsonRoundTrip_PreserveAllNewHeroParams()
    {
        var repo = _fx.Repo;
        var pool = _fx.CreateIsolatedCardPool();
        var run = new RunState
        {
            RunId = "run_hero_params_test",
            Hero = EHero.Pygmalien,
            Day = 6,
            Victories = 5,
            Defeats = 1,
            UnlockedSlots = 1023,
        };
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 1800;
        run.PlayerAttributes[EPlayerAttributeType.HealthRegen] = 42;
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 95;
        run.PlayerAttributes[EPlayerAttributeType.Income] = 28;
        run.PlayerAttributes[EPlayerAttributeType.PercentDamageReduction] = 15;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 17;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 7;

        var snap = PvpGhostPool.SnapshotBoardFromRun(run, repo, targetDay: 6);
        Assert.Equal(1800, snap.HealthMax);
        Assert.Equal(42, snap.HealthRegen);
        Assert.Equal(95, snap.Gold);
        Assert.Equal(28, snap.Income);
        Assert.Equal(15, snap.PercentDamageReduction);

        var val = GhostBoardValidator.ValidateAndNormalize(6, snap, repo, pool);
        Assert.True(val.Ok, string.Join("; ", val.Errors));
        Assert.Equal(42, val.Board!.HealthRegen);
        Assert.Equal(95, val.Board!.Gold);
        Assert.Equal(28, val.Board!.Income);
        Assert.Equal(15, val.Board!.PercentDamageReduction);

        // JSON 往返无损
        var json = JsonSerializer.Serialize(val.Board);
        var back = JsonSerializer.Deserialize<PvpGhostPool.GhostBoard>(json);
        Assert.NotNull(back);
        Assert.Equal(42, back!.HealthRegen);
        Assert.Equal(95, back.Gold);
        Assert.Equal(28, back.Income);
        Assert.Equal(15, back.PercentDamageReduction);
    }
}
