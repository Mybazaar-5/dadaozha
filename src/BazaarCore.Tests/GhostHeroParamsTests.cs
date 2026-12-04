using System.Reflection;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.Storage;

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

    [Fact]
    public void GhostLineupStore_SaveLineupCaptureAndRunEngineCombat_PreserveAllEightHeroParams()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bazaar_hero_params_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var db = new Persistence(Path.Combine(tempRoot, "state.db"));
            var ruleStore = new PlayerRuleStore(db);
            var repo = _fx.Repo;
            var pool = _fx.CreateIsolatedCardPool();
            var monsters = _fx.CreateMonstersCopy();
            var lineupStore = new GhostLineupStore(db, ruleStore, repo, pool, monsters, _fx.ArchetypeIndex);

            var weaponProbe = FindPureDamageWeapon(repo, requireZeroCrit: false);
            Assert.NotNull(weaponProbe);
            int wWidth = weaponProbe!.Template.CardSize switch { CardSize.Large => 3, CardSize.Medium => 2, _ => 1 };

            string accountId = Guid.NewGuid().ToString("D");
            string day1Json = JsonSerializer.Serialize(new
            {
                day = 1,
                hero = "Vanessa",
                displayName = "百万再生木桩",
                level = 5,
                healthMax = 1_000_000,
                healthRegen = 250,
                shield = 800,
                gold = 500,
                income = 0,
                critChance = 45,
                percentDamageReduction = 30,
                burn = 18,
                poison = 12,
                prestige = 19,
                wins = 7,
                losses = 2,
                items = new[]
                {
                    new
                    {
                        slot = 0,
                        width = wWidth,
                        templateId = weaponProbe.Template.Id,
                        internalName = weaponProbe.Template.InternalName,
                        tier = weaponProbe.Tier.ToString(),
                    }
                },
                skills = Array.Empty<object>(),
            });
            string day2Json = JsonSerializer.Serialize(new
            {
                day = 2,
                hero = "Pygmalien",
                level = 6,
                healthMax = 2500,
                healthRegen = 90,
                shield = 300,
                gold = 120,
                income = 66,
                critChance = 20,
                percentDamageReduction = 15,
                burn = 5,
                poison = 4,
                prestige = 20,
                wins = 1,
                losses = 0,
                items = Array.Empty<object>(),
                skills = Array.Empty<object>(),
            });

            using var d1Doc = JsonDocument.Parse(day1Json);
            using var d2Doc = JsonDocument.Parse(day2Json);
            var saveRes = lineupStore.SaveLineup(
                accountId,
                lineupId: null,
                name: "全英雄参数回归",
                description: "验证 NormalizeLineupBoard 不再丢弃 8 项英雄参数",
                selectedModIds: null,
                days: new Dictionary<string, JsonElement>
                {
                    ["1"] = d1Doc.RootElement.Clone(),
                    ["2"] = d2Doc.RootElement.Clone(),
                });
            Assert.True(saveRes.Ok, saveRes.ErrorMessage ?? string.Join(";", saveRes.Details?.Select(x => x.MessageZh) ?? Array.Empty<string>()));
            Assert.NotNull(saveRes.Data);

            // 1) 重新从 SQLite 读回，8 项英雄参数必须 100% 留存
            var reloaded = lineupStore.GetLineup(accountId, saveRes.Data!.LineupId);
            Assert.NotNull(reloaded);
            var savedD1 = reloaded!.Days[1];
            Assert.Equal(1_000_000, savedD1.HealthMax);
            Assert.Equal(250, savedD1.HealthRegen);
            Assert.Equal(800, savedD1.Shield);
            Assert.Equal(500, savedD1.Gold);
            Assert.Equal(0, savedD1.Income);
            Assert.Equal(45, savedD1.CritChance);
            Assert.Equal(30, savedD1.PercentDamageReduction);
            Assert.Equal(18, savedD1.Burn);
            Assert.Equal(12, savedD1.Poison);

            var savedD2 = reloaded.Days[2];
            Assert.Equal(90, savedD2.HealthRegen);
            Assert.Equal(66, savedD2.Income);

            // 2) CaptureDayBoard 同样必须保留全部 8 项英雄参数
            var capRes = lineupStore.CaptureDayBoard(
                accountId,
                lineupId: saveRes.Data.LineupId,
                newLineupName: null,
                targetDay: 3,
                rawBoard: savedD1,
                sourceType: "faced",
                selectedModIds: null);
            Assert.True(capRes.Ok, capRes.ErrorMessage);
            var reloadedAfterCap = lineupStore.GetLineup(accountId, saveRes.Data.LineupId);
            var capturedD3 = reloadedAfterCap!.Days[3];
            Assert.Equal(250, capturedD3.HealthRegen);
            Assert.Equal(800, capturedD3.Shield);
            Assert.Equal(500, capturedD3.Gold);
            Assert.Equal(0, capturedD3.Income);
            Assert.Equal(45, capturedD3.CritChance);
            Assert.Equal(30, capturedD3.PercentDamageReduction);
            Assert.Equal(18, capturedD3.Burn);
            Assert.Equal(12, capturedD3.Poison);

            // 3) 端到端进入 RunEngine：锁定剧本 → Hour 6 预览 → 真实 PvP 开战 CombatSpawnSim 全部透传
            var run = new RunState
            {
                RunId = "run_hero_e2e_" + Guid.NewGuid().ToString("N")[..8],
                AccountId = accountId,
                Username = "HeroParamTester",
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                GameModeId = pool.DefaultGameModeId,
                CustomRules = new CustomRunRuleSet
                {
                    GhostOpponentMode = EGhostOpponentMode.FixedLineup,
                    SelectedGhostLineupId = saveRes.Data.LineupId,
                },
            };
            var engine = new RunEngine(
                run, pool, monsters, _fx.LevelUps, _fx.Mode, repo, _fx.Ghosts,
                archetypeIndex: _fx.ArchetypeIndex, db: db);
            engine.StartRun();

            run.Day = 1;
            run.Hour = 6;
            run.State = ERunState.Choice;
            run.PendingPvpGhost = null;

            var previewMi = typeof(RunEngine).GetMethod("EnsurePendingHour6PvpOpponentLocked", BindingFlags.Instance | BindingFlags.NonPublic)!;
            previewMi.Invoke(engine, new object?[] { null });
            Assert.Equal(1_000_000, run.OpponentAttributes[EPlayerAttributeType.HealthMax]);
            Assert.Equal(250, run.OpponentAttributes[EPlayerAttributeType.HealthRegen]);
            Assert.Equal(800, run.OpponentAttributes[EPlayerAttributeType.Shield]);
            Assert.Equal(500, run.OpponentAttributes[EPlayerAttributeType.Gold]);
            Assert.Equal(0, run.OpponentAttributes[EPlayerAttributeType.Income]);
            Assert.Equal(18, run.OpponentAttributes[EPlayerAttributeType.Burn]);
            Assert.Equal(12, run.OpponentAttributes[EPlayerAttributeType.Poison]);
            Assert.Equal(30, run.OpponentAttributes[EPlayerAttributeType.PercentDamageReduction]);

            var pvpTpl = pool.Get(ShopEngine.Hour6PvpCardId);
            var combatOutcome = new RunEngine.Outcome();
            var combatMi = typeof(RunEngine).GetMethod("RunRealCombatSequence", BindingFlags.Instance | BindingFlags.NonPublic)!;
            combatMi.Invoke(engine, new object?[] { combatOutcome, pvpTpl, true });

            Assert.NotNull(combatOutcome.CombatSpawnSim?.Opponent?.Attributes);
            var oppAttrs = combatOutcome.CombatSpawnSim!.Opponent!.Attributes;
            Assert.Equal(1_000_000, oppAttrs[EPlayerAttributeType.HealthMax]);
            Assert.Equal(250, oppAttrs[EPlayerAttributeType.HealthRegen]);
            Assert.Equal(800, oppAttrs[EPlayerAttributeType.Shield]);
            Assert.Equal(500, oppAttrs[EPlayerAttributeType.Gold]);
            Assert.Equal(0, oppAttrs[EPlayerAttributeType.Income]);
            Assert.Equal(18, oppAttrs[EPlayerAttributeType.Burn]);
            Assert.Equal(12, oppAttrs[EPlayerAttributeType.Poison]);
            Assert.Equal(30, oppAttrs[EPlayerAttributeType.PercentDamageReduction]);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CustomStartingStatCaps_AllowMillionHpAndGold_EndToEnd()
    {
        var high = new CustomRunRuleSet
        {
            StartingHealth = 1_000_000,
            StartingGold = 1_000_000,
            StartingIncome = 100_000,
            StartingExperience = 2_000,
            StartingPrestige = 999,
        }.CloneNormalized();

        Assert.Equal(1_000_000, high.StartingHealth);
        Assert.Equal(1_000_000, high.StartingGold);
        Assert.Equal(100_000, high.StartingIncome);
        Assert.Equal(2_000, high.StartingExperience);
        Assert.Equal(999, high.StartingPrestige);

        var overflow = new CustomRunRuleSet
        {
            StartingHealth = 9_999_999,
            StartingGold = 9_999_999,
            StartingIncome = 999_999,
            StartingExperience = 99_999,
            StartingPrestige = 9_999,
        }.CloneNormalized();

        Assert.Equal(1_000_000, overflow.StartingHealth);
        Assert.Equal(1_000_000, overflow.StartingGold);
        Assert.Equal(100_000, overflow.StartingIncome);
        Assert.Equal(2_000, overflow.StartingExperience);
        Assert.Equal(999, overflow.StartingPrestige);

        // 真实进局开局（即使叠加 DoubleEconomy 词条也不应被旧 10000 / 9999 / 999 截断或溢出）
        var pool = _fx.CreateIsolatedCardPool();
        var run = new RunState
        {
            RunId = "run_million_caps",
            AccountId = "acc_million_caps",
            Username = "MillionTester",
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            GameModeId = pool.DefaultGameModeId,
            CustomRules = new CustomRunRuleSet
            {
                StartingHealth = 1_000_000,
                StartingGold = 750_000,
                StartingIncome = 80_000,
                StartingExperience = 2,
                StartingPrestige = 500,
                MutatorIds = new List<string> { MutatorCatalog.DoubleEconomy },
            },
        };
        var engine = new RunEngine(run, pool, _fx.CreateMonstersCopy(), _fx.LevelUps, _fx.Mode, _fx.Repo, _fx.Ghosts, archetypeIndex: _fx.ArchetypeIndex);
        engine.StartRun();

        Assert.Equal(1_000_000, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
        Assert.Equal(1_000_000, run.PlayerAttributes[EPlayerAttributeType.Health]);
        Assert.Equal(1_000_000, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(100_000, run.PlayerAttributes[EPlayerAttributeType.Income]);
        Assert.Equal(500, run.PlayerAttributes[EPlayerAttributeType.Prestige]);
    }
}
