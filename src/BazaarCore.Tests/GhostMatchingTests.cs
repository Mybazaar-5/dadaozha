using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Microsoft.Data.Sqlite;

namespace BazaarCore.Tests;

/// <summary>
/// 问题 #11（镜像池权重与防撞上一局自己）全链路专项回归测试：
/// 1. SQLite Migration #11（pvp_ghosts.account_id / run_id 增量列、历史行回填、幂等性、board_json 零污染）；
/// 2. 血量带上限封顶（Upper-Bound Cap）消除稀少高/低血镜像 75x~300x 权重放大，同时保持异常样本超标时的 3%/2% 封顶；
/// 3. 战绩分档 tier1 稀疏防垄断（Day 11+ 连败 wins=0 / 高目标胜场 wins>=11 绝不退化为 100% 撞单条镜像）；
/// 4. 防撞自身与本局去重（Standard / Custom / Day 16+ 同局 / EndlessTower Day 11+ 自录>=5 条，零撞自己且保留好友互通）；
/// 5. 单机无底库/极小池五级优雅降级（冷却外旧局 → 避开上一局最新自身 → 非当前局 → 兜底合成，绝不返回 null 或空指针）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class GhostMatchingTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private static string CreateTempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bazaar_ghost_match_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static CardTemplate PickSmallItem(GameDataRepository repo, int skip = 0)
        => repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                     && c.CardSize == CardSize.Small
                     && Guid.TryParse(c.Id, out _)
                     && !c.InternalName.Contains("TEST", StringComparison.OrdinalIgnoreCase))
            .Skip(skip)
            .First();

    private static CardTemplate PickMediumItem(GameDataRepository repo, int skip = 0)
        => repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                     && c.CardSize == CardSize.Medium
                     && Guid.TryParse(c.Id, out _)
                     && !c.InternalName.Contains("TEST", StringComparison.OrdinalIgnoreCase))
            .Skip(skip)
            .First();

    private static object[] BuildStaticItemsForDay(GameDataRepository repo, int day)
    {
        var m0 = PickMediumItem(repo, 0);
        var m1 = PickMediumItem(repo, 1);
        var m2 = PickMediumItem(repo, 2);
        var m3 = PickMediumItem(repo, 3);
        var s0 = PickSmallItem(repo, 0);
        var s1 = PickSmallItem(repo, 1);

        if (day <= 2)
        {
            return
            [
                new { slot = 2, width = 2, templateId = m0.Id, internalName = m0.InternalName, tier = "Bronze" },
                new { slot = 4, width = 2, templateId = m1.Id, internalName = m1.InternalName, tier = "Bronze" },
            ];
        }

        // Day 4+ 满 10 格，确保进入 RealCommunityPreferred
        return
        [
            new { slot = 0, width = 2, templateId = m0.Id, internalName = m0.InternalName, tier = "Gold" },
            new { slot = 2, width = 2, templateId = m1.Id, internalName = m1.InternalName, tier = "Gold" },
            new { slot = 4, width = 2, templateId = m2.Id, internalName = m2.InternalName, tier = "Gold" },
            new { slot = 6, width = 2, templateId = m3.Id, internalName = m3.InternalName, tier = "Gold" },
            new { slot = 8, width = 1, templateId = s0.Id, internalName = s0.InternalName, tier = "Gold" },
            new { slot = 9, width = 1, templateId = s1.Id, internalName = s1.InternalName, tier = "Gold" },
        ];
    }

    private static RunState BuildPlayerRun(
        GameDataRepository repo,
        string accountId,
        string runId,
        int day,
        int healthMax,
        int wins,
        int losses,
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null)
    {
        var s0 = PickSmallItem(repo, 0);
        var s1 = PickSmallItem(repo, 1);
        var run = new RunState
        {
            AccountId = accountId,
            RunId = runId,
            Hero = hero,
            Day = (uint)day,
            Hour = 6,
            Victories = (uint)wins,
            Defeats = (uint)losses,
            UnlockedSlots = day >= 4 ? (ushort)1023 : (ushort)510,
            CustomRules = rules ?? new CustomRunRuleSet(),
        };
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Health] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Level] = Math.Max(1, day);
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;

        run.Cards[$"i1_{runId}"] = new RunState.CardEntry
        {
            InstanceId = $"i1_{runId}",
            TemplateId = Guid.Parse(s0.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
        };
        run.Cards[$"i2_{runId}"] = new RunState.CardEntry
        {
            InstanceId = $"i2_{runId}",
            TemplateId = Guid.Parse(s1.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_4,
        };
        return run;
    }

    private static void InsertDatedPlayerGhost(
        Persistence db,
        GameDataRepository repo,
        string accountId,
        string runId,
        int day,
        int healthMax,
        DateTime createdAtUtc,
        int wins = 1,
        int losses = 1,
        EHero hero = EHero.Vanessa,
        bool isCustomRule = false,
        string poolPartition = PvpGhostPool.StandardPartition)
    {
        var s0 = PickSmallItem(repo, 0);
        string boardId = $"player_{runId}_d{day}";
        string boardJson = JsonSerializer.Serialize(new
        {
            BoardId = boardId,
            PowerBucket = wins >= Math.Max(1, day - 1) ? "Strong" : (losses >= wins + 2 ? "Weak" : "Normal"),
            EstimatedWinRate = 0.5,
            IsCustomRule = isCustomRule,
            PoolPartition = poolPartition,
            Items = new[]
            {
                new { Slot = 3, Width = 1, TemplateId = s0.Id, InternalName = s0.InternalName, Tier = "Bronze", PermanentAttributes = new Dictionary<string, int>() }
            },
            Skills = Array.Empty<object>(),
        });
        db.InsertPvpGhost(new Persistence.PvpGhostRow(
            Id: 0,
            Day: day,
            Hero: hero.ToString(),
            Wins: wins,
            Losses: losses,
            HealthMax: healthMax,
            Prestige: 20,
            Level: Math.Max(1, day),
            UnlockedSlots: day >= 4 ? 1023 : 510,
            BoardJson: boardJson,
            CreatedAt: createdAtUtc,
            IsCustomRule: isCustomRule,
            ModeId: poolPartition,
            PoolPartition: poolPartition,
            GameDataHash: "",
            AccountId: accountId,
            SourceRunId: runId));
    }

    [Fact]
    public void Persistence_Migration11_BackfillsLegacyOwnerColumns_And_LoadFromDbPreservesProvenance()
    {
        var repo = Repo.Value;
        string dir = CreateTempDir("mig11");
        string dbPath = Path.Combine(dir, "legacy_v10.db");
        try
        {
            var rawAccGuid = Guid.Parse("11112222-3333-4444-5555-666677778888");
            string noDashUpperAcc = rawAccGuid.ToString("N").ToUpperInvariant();

            // 1. 构造 v10 老库（pvp_ghosts 尚无 account_id / run_id 列，含一条有 runs 记录的老镜像 + 一条孤儿老镜像）
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $$"""
                    CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at TEXT NOT NULL);
                    INSERT INTO schema_migrations (version, name, applied_at) VALUES
                        (1, 'legacy_core_columns_and_terminal_backfill', '2026-01-01T00:00:00Z'),
                        (2, 'wave3a_incremental_columns_for_legacy_tables', '2026-01-01T00:00:00Z'),
                        (3, 'wave3a_multiplayer_social_replay_leaderboard_tables', '2026-01-01T00:00:00Z'),
                        (4, 'wave4a_account_challenges_and_season_progress', '2026-01-01T00:00:00Z'),
                        (5, 'wave2b_replay_visual_bindings_json', '2026-01-01T00:00:00Z'),
                        (6, 'v6_seed_lineup_blueprint', '2026-01-01T00:00:00Z'),
                        (7, 'v7_pvp_ghosts_gamedata_hash', '2026-01-01T00:00:00Z'),
                        (8, 'v8_xp_migration_and_tourney_last_pvp_day', '2026-01-01T00:00:00Z'),
                        (9, 'v9_run_daily_reports', '2026-01-01T00:00:00Z'),
                        (10, 'v10_leaderboard_account_norm_and_indexes', '2026-01-01T00:00:00Z');

                    CREATE TABLE runs (
                        run_id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL,
                        hero INTEGER NOT NULL DEFAULT 1,
                        play_mode INTEGER NOT NULL DEFAULT 0,
                        game_mode_id TEXT NOT NULL DEFAULT '',
                        day INTEGER NOT NULL DEFAULT 1,
                        hour INTEGER NOT NULL DEFAULT 1,
                        victories INTEGER NOT NULL DEFAULT 0,
                        defeats INTEGER NOT NULL DEFAULT 0,
                        prestige INTEGER NOT NULL DEFAULT 20,
                        gold INTEGER NOT NULL DEFAULT 0,
                        income INTEGER NOT NULL DEFAULT 5,
                        state INTEGER NOT NULL DEFAULT 0,
                        saved_at TEXT NOT NULL DEFAULT '2026-01-01T00:00:00Z'
                    );
                    INSERT INTO runs (run_id, account_id) VALUES ('run_legacy_abc', '{{noDashUpperAcc}}');

                    CREATE TABLE pvp_ghosts (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        day INTEGER NOT NULL,
                        hero TEXT NOT NULL,
                        wins INTEGER NOT NULL,
                        losses INTEGER NOT NULL,
                        health_max INTEGER NOT NULL,
                        prestige INTEGER NOT NULL,
                        level INTEGER NOT NULL,
                        unlocked_slots INTEGER NOT NULL,
                        board_json TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        is_custom_rule INTEGER NOT NULL DEFAULT 0,
                        mode_id TEXT NOT NULL DEFAULT 'standard',
                        pool_partition TEXT NOT NULL DEFAULT 'standard',
                        game_data_hash TEXT NOT NULL DEFAULT ''
                    );
                    INSERT INTO pvp_ghosts (day, hero, wins, losses, health_max, prestige, level, unlocked_slots, board_json, created_at)
                    VALUES
                        (3, 'Vanessa', 1, 1, 750, 20, 3, 510, '{"BoardId":"player_run_legacy_abc_d3","Items":[],"Skills":[]}', '2026-01-01T00:00:00Z'),
                        (4, 'Dooley', 2, 1, 1000, 20, 4, 1023, '{"BoardId":"player_run_orphan_xyz_d4","Items":[],"Skills":[]}', '2026-01-01T00:00:00Z');
                    """;
                cmd.ExecuteNonQuery();
            }

            // 2. 首次打开 Persistence 自动触发 Migration #11 并完成回填
            using (var db1 = new Persistence(dbPath))
            {
                var migrations = db1.GetAppliedMigrations();
                Assert.Contains(migrations, m => m.Version == 11 && m.Name == "v11_pvp_ghosts_owner_account_and_run");

                var rows = db1.LoadPvpGhosts(20, includeCustomRule: true);
                Assert.Equal(2, rows.Count);
                var legacyLinked = Assert.Single(rows, r => r.Day == 3);
                Assert.Equal(rawAccGuid.ToString("D"), legacyLinked.AccountId);
                Assert.Equal("run_legacy_abc", legacyLinked.SourceRunId);

                var legacyOrphan = Assert.Single(rows, r => r.Day == 4);
                Assert.Equal("", legacyOrphan.AccountId);
                Assert.Equal("run_orphan_xyz", legacyOrphan.SourceRunId);
            }

            // 3. 再次打开幂等且通过 RecordPlayerGhost 写入新行时，归属信息仅落列不污染 board_json，且 LoadFromDb 完整还原
            using (var db2 = new Persistence(dbPath))
            {
                var pool = new PvpGhostPool();
                var run = BuildPlayerRun(repo, rawAccGuid.ToString("N").ToUpperInvariant(), "run_new_999", day: 2, healthMax: 550, wins: 1, losses: 0);
                var recorded = pool.RecordPlayerGhost(run, db2);
                Assert.NotNull(recorded);
                Assert.Equal(rawAccGuid.ToString("D"), recorded!.AccountId);
                Assert.Equal("run_new_999", recorded.SourceRunId);

                var reloadedRows = db2.LoadPvpGhosts(20, includeCustomRule: true);
                var newRow = Assert.Single(reloadedRows, r => r.SourceRunId == "run_new_999");
                Assert.Equal(rawAccGuid.ToString("D"), newRow.AccountId);
                Assert.DoesNotContain("AccountId", newRow.BoardJson, StringComparison.OrdinalIgnoreCase);

                var freshPool = new PvpGhostPool();
                Assert.True(freshPool.LoadFromDb(db2) >= 1);
                var loadedBoard = freshPool.GetGhostById("player_run_new_999_d2");
                Assert.NotNull(loadedBoard);
                Assert.Equal(rawAccGuid.ToString("D"), loadedBoard!.AccountId);
                Assert.Equal("run_new_999", loadedBoard.SourceRunId);
                Assert.True(loadedBoard.RecordedAtUtc > DateTime.MinValue);
            }
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public void PickByMedianBandDistribution_UpperBoundCap_EliminatesRareOutlierInflation_AndCapsAbundantOutliers()
    {
        var repo = Repo.Value;
        string dir = CreateTempDir("band_cap");
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);

            // 场景 A：1000 条正常血量静态盘 + 1 条低血 mid 玩家盘（Day 2 中位数 550，正常带 [385, 990]，350 落入 mid）
            //        + Day 4：1000 条正常静态盘 + 1 条超高血 ultraTail 玩家盘（Day 4 中位数 1000，2400 > 2200 落入 ultraTail）
            var d2Items = BuildStaticItemsForDay(repo, 2);
            var d4Items = BuildStaticItemsForDay(repo, 4);
            var lines = new List<string>(2400);
            for (int i = 0; i < 1000; i++)
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"st_d2_norm_{i:D4}",
                    day = 2,
                    hero = "Vanessa",
                    level = 2,
                    healthMax = 550,
                    prestige = 20,
                    wins = 1,
                    losses = 0,
                    unlockedSlotsMask = 510,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d2Items,
                    skills = Array.Empty<object>(),
                }));
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"st_d4_norm_{i:D4}",
                    day = 4,
                    hero = "Vanessa",
                    level = 4,
                    healthMax = 1000,
                    prestige = 20,
                    wins = 2,
                    losses = 1,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d4Items,
                    skills = Array.Empty<object>(),
                }));
            }

            // 场景 B（Day 6）：偏态大池 100 正常 + 100 mid + 100 ultraTail，验证上限仍严格封顶 <= 3% / <= 2%
            for (int i = 0; i < 100; i++)
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"skew_d6_norm_{i:D3}",
                    day = 6,
                    hero = "Vanessa",
                    level = 6,
                    healthMax = 1750,
                    prestige = 20,
                    wins = 3,
                    losses = 2,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d4Items,
                    skills = Array.Empty<object>(),
                }));
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"skew_d6_mid_{i:D3}",
                    day = 6,
                    hero = "Vanessa",
                    level = 6,
                    healthMax = 3500, // 2.0x median(1750) -> mid
                    prestige = 20,
                    wins = 3,
                    losses = 2,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d4Items,
                    skills = Array.Empty<object>(),
                }));
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"skew_d6_tail_{i:D3}",
                    day = 6,
                    hero = "Vanessa",
                    level = 6,
                    healthMax = 4200, // 2.4x median(1750) -> ultraTail
                    prestige = 20,
                    wins = 3,
                    losses = 2,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d4Items,
                    skills = Array.Empty<object>(),
                }));
            }

            File.WriteAllLines(Path.Combine(dir, "ghost_pool_balanced.jsonl"), lines);
            var pool = PvpGhostPool.Load(dir);

            using var db = new Persistence(Path.Combine(dir, "cap.db"));
            // 仅写入 1 条 Day 2 低血 mid 镜像与 1 条 Day 4 高血 ultraTail 镜像（不传 ExcludeAccountId 模拟陌生人/旧调用方）
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRun(repo, "acc_a", "run_mid_d2", day: 2, healthMax: 350, wins: 1, losses: 0), db));
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRun(repo, "acc_a", "run_tail_d4", day: 4, healthMax: 2400, wins: 2, losses: 1), db));

            const int trials = 4000;
            var rngA = new Random(20261209);
            int d2MidHits = 0;
            int d4TailHits = 0;
            for (int t = 0; t < trials; t++)
            {
                if (pool.PickOpponent(2, 1, 0, rngA, repo).BoardId == "player_run_mid_d2_d2")
                    d2MidHits++;
                if (pool.PickOpponent(4, 2, 1, rngA, repo).BoardId == "player_run_tail_d4_d4")
                    d4TailHits++;
            }

            // 修复前旧代码会打出 d2MidHits ≈ 200 (5.0%)、d4TailHits ≈ 120 (3.0%)；
            // 修复后理论期望 = 4000 / 1001 ≈ 4.0 次，绝不应高于 20 次（0.5%）！
            Assert.InRange(d2MidHits, 0, 20);
            Assert.InRange(d4TailHits, 0, 20);

            // 场景 B：偏态池（1/3 ultraTail + 1/3 mid + 1/3 normal）仍必须严格封顶在 ~3% 与 ~2%
            var rngB = new Random(20261210);
            int skewTailHits = 0;
            int skewMidHits = 0;
            int skewNormHits = 0;
            for (int t = 0; t < trials; t++)
            {
                string id = pool.PickOpponent(6, 3, 2, rngB, repo).BoardId;
                if (id.StartsWith("skew_d6_tail_", StringComparison.Ordinal)) skewTailHits++;
                else if (id.StartsWith("skew_d6_mid_", StringComparison.Ordinal)) skewMidHits++;
                else skewNormHits++;
            }

            Assert.InRange(skewTailHits, 60, 190); // 期望 120 (3%)
            Assert.InRange(skewMidHits, 35, 140);  // 期望 80 (2%)
            Assert.True(skewNormHits >= 3650, $"正常血量带占比应维持在 ~95%，实际 {skewNormHits}/{trials}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            CleanupDir(dir);
        }
    }

    [Fact]
    public void Tier1SparseGuard_Prevents100PercentMonopoly_OnLosingStreakAndHighWins()
    {
        var repo = Repo.Value;
        string dir = CreateTempDir("tier1_sparse");
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);
            var d11Items = BuildStaticItemsForDay(repo, 11);
            var lines = new List<string>(120);
            // 模拟真实 ghost_pool_balanced.jsonl Day 11 特征：100 条静态盘全在 wins=3..9（无 wins=0/1，无 wins>=10）
            for (int i = 0; i < 100; i++)
            {
                int w = 3 + (i % 7); // 3..9
                string pb = w <= 4 ? "Weak" : (w >= 8 ? "Strong" : "Normal");
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"st_d11_{i:D3}",
                    day = 11,
                    hero = "Vanessa",
                    level = 11,
                    healthMax = 5400,
                    prestige = 10,
                    wins = w,
                    losses = 10 - w,
                    unlockedSlotsMask = 1023,
                    powerBucket = pb,
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d11Items,
                    skills = Array.Empty<object>(),
                }));
            }
            File.WriteAllLines(Path.Combine(dir, "ghost_pool_balanced.jsonl"), lines);
            var pool = PvpGhostPool.Load(dir);

            using var db = new Persistence(Path.Combine(dir, "sparse.db"));
            // 录入 1 条连败 wins=0 玩家镜像与 1 条高胜 wins=12 玩家镜像
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRun(repo, "acc_edge", "run_zero_win", day: 11, healthMax: 5400, wins: 0, losses: 10), db));
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRun(repo, "acc_edge", "run_high_win", day: 11, healthMax: 5400, wins: 12, losses: 0), db));

            // 即使不传 ExcludeAccountId（比如其他玩家来匹配），也不允许退化为 100% 必撞那 1 条边缘镜像！
            var rng = new Random(20261211);
            int zeroWinSelfHits = 0;
            int highWinSelfHits = 0;
            for (int t = 0; t < 300; t++)
            {
                if (pool.PickOpponent(11, playerWins: 0, playerLosses: 10, rng, repo).BoardId == "player_run_zero_win_d11")
                    zeroWinSelfHits++;
                if (pool.PickOpponent(11, playerWins: 12, playerLosses: 0, rng, repo).BoardId == "player_run_high_win_d11")
                    highWinSelfHits++;
            }

            Assert.True(zeroWinSelfHits < 25, $"Day 11 连败 tier1 稀疏保护未生效，命中过高: {zeroWinSelfHits}/300");
            Assert.True(highWinSelfHits < 25, $"Day 11 高胜 tier1 稀疏保护未生效，命中过高: {highWinSelfHits}/300");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            CleanupDir(dir);
        }
    }

    [Fact]
    public void PickOpponent_StrictSelfExclusion_ProtectsStandardCustomDay16AndEndless_WhileAllowingOtherPlayers()
    {
        var repo = Repo.Value;
        string dir = CreateTempDir("strict_self");
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);
            var d2Items = BuildStaticItemsForDay(repo, 2);
            var d14Items = BuildStaticItemsForDay(repo, 14);
            var lines = new List<string>();
            var heroes = HeroNames.PlayableHeroes;
            for (int i = 0; i < 40; i++)
            {
                string h = heroes[i % heroes.Length];
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"comm_d2_{i:D2}",
                    day = 2,
                    hero = h,
                    level = 2,
                    healthMax = 550,
                    prestige = 20,
                    wins = 1,
                    losses = 0,
                    unlockedSlotsMask = 510,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d2Items,
                    skills = Array.Empty<object>(),
                }));
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"comm_d14_{i:D2}",
                    day = 14,
                    hero = h,
                    level = 14,
                    healthMax = 8400,
                    prestige = 10,
                    wins = 8,
                    losses = 5,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Strong",
                    estimatedWinRate = 0.7,
                    source = "real_firebazaar",
                    items = d14Items,
                    skills = Array.Empty<object>(),
                }));
            }
            File.WriteAllLines(Path.Combine(dir, "ghost_pool_balanced.jsonl"), lines);
            var pool = PvpGhostPool.Load(dir);

            using var db = new Persistence(Path.Combine(dir, "strict.db"));
            string selfAcc = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
            string otherAcc = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

            // 1. 玩家 A 在标准 Day 2、Day 14（含本局 run_cur 刚录下的 Day 14）、Custom Day 2、EndlessTower Day 15（灌满 6 条 >=5！）均留下自身镜像
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRun(repo, selfAcc, "run_prev_std", day: 2, healthMax: 550, wins: 1, losses: 0), db));
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRun(repo, selfAcc, "run_cur_std", day: 14, healthMax: 8400, wins: 8, losses: 5), db));
            for (int k = 0; k < 6; k++)
            {
                Assert.NotNull(pool.RecordPlayerGhost(
                    BuildPlayerRun(repo, selfAcc, $"run_self_cst_{k}", day: 2, healthMax: 550, wins: 1, losses: 0),
                    db, isCustomRule: true, poolPartition: "custom"));
                Assert.NotNull(pool.RecordPlayerGhost(
                    BuildPlayerRun(repo, selfAcc, $"run_self_end_{k}", day: 15, healthMax: 9400, wins: 10, losses: 2),
                    db, isCustomRule: true, poolPartition: "endless_tower"));
            }

            var selfFilter = new PvpGhostPool.GhostMatchFilter(
                ExcludeAccountId: selfAcc.Replace("-", "").ToUpperInvariant(), // 故意传无横杠大写测试规范化匹配
                ExcludeRunId: "run_cur_std");

            var rng = new Random(20261212);
            for (int i = 0; i < 80; i++)
            {
                // Standard Day 2：绝不撞自己上一局
                var oppStd2 = pool.PickOpponent(2, 1, 0, rng, repo, includeCustomRuleGhosts: false, poolPartition: "standard", recentOpponentHeroes: null, filter: selfFilter);
                Assert.NotEqual(selfAcc, oppStd2.AccountId);

                // Standard Day 16+（合并 Day>=13）：绝不撞本局刚录的 Day 14 自己
                var oppStd16 = pool.PickOpponent(16, 8, 5, rng, repo, includeCustomRuleGhosts: false, poolPartition: "standard", recentOpponentHeroes: null, filter: selfFilter);
                Assert.NotEqual(selfAcc, oppStd16.AccountId);
                Assert.NotEqual("run_cur_std", oppStd16.SourceRunId);

                // Custom Day 2：自己 6 条自定义镜像全部排除，自动落回标准实盘，绝不自撞
                var oppCst = pool.PickOpponent(2, 1, 0, rng, repo, includeCustomRuleGhosts: true, poolPartition: "custom", recentOpponentHeroes: null, filter: selfFilter);
                Assert.NotEqual(selfAcc, oppCst.AccountId);

                // EndlessTower Day 15：自己 6 条无尽镜像全部排除（不再触发 >=5 垄断），自动取非自身强盘缩放，绝不自撞
                var oppEnd = pool.PickOpponent(15, 10, 2, rng, repo, includeCustomRuleGhosts: true, poolPartition: "endless_tower", recentOpponentHeroes: null, filter: selfFilter);
                Assert.NotEqual(selfAcc, oppEnd.AccountId);
            }

            // 2. 另一位好友玩家 B（otherAcc）在同服仍可正常匹配到玩家 A 的 EndlessTower Day 15 真人池（>=5 条非 B 镜像）
            var otherFilter = new PvpGhostPool.GhostMatchFilter(ExcludeAccountId: otherAcc, ExcludeRunId: "run_other_1");
            var oppForOther = pool.PickOpponent(15, 10, 2, new Random(77), repo, includeCustomRuleGhosts: true, poolPartition: "endless_tower", recentOpponentHeroes: null, filter: otherFilter);
            Assert.Equal(selfAcc, oppForOther.AccountId);
            Assert.Equal(15, oppForOther.EffectiveSourceDay);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            CleanupDir(dir);
        }
    }

    [Fact]
    public void PickOpponent_SoloWithoutStaticPool_DegradesGracefully_RespectsCooldownAndAvoidsLatestRun()
    {
        var repo = Repo.Value;
        string dir = CreateTempDir("solo_degrade");
        try
        {
            string selfAcc = "cccccccc-cccc-cccc-cccc-cccccccccccc";
            var nowUtc = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

            // 场景 1：纯单机无静态底库，包含冷却外旧局（2 小时前）、冷却内次新局（10 分钟前）、冷却内上一局（1 分钟前）与当前局
            using (var db1 = new Persistence(Path.Combine(dir, "s1.db")))
            {
                InsertDatedPlayerGhost(db1, repo, selfAcc, "run_old", day: 3, healthMax: 750, createdAtUtc: nowUtc.AddHours(-2));
                InsertDatedPlayerGhost(db1, repo, selfAcc, "run_mid", day: 3, healthMax: 750, createdAtUtc: nowUtc.AddMinutes(-10));
                InsertDatedPlayerGhost(db1, repo, selfAcc, "run_latest", day: 3, healthMax: 750, createdAtUtc: nowUtc.AddMinutes(-1));
                InsertDatedPlayerGhost(db1, repo, selfAcc, "run_cur", day: 3, healthMax: 750, createdAtUtc: nowUtc);

                var pool1 = new PvpGhostPool();
                Assert.Equal(4, pool1.LoadFromDb(db1));

                var filter1 = new PvpGhostPool.GhostMatchFilter(
                    ExcludeAccountId: selfAcc,
                    ExcludeRunId: "run_cur",
                    SelfRecentCooldown: TimeSpan.FromMinutes(30),
                    UtcNow: nowUtc);

                // Level 1（冷却外旧局）：30 次抽样 100% 命中冷却外的 run_old，避开所有近期自身与当前局
                for (int i = 0; i < 30; i++)
                {
                    var picked = pool1.PickOpponent(3, 1, 1, new Random(100 + i), repo, false, "standard", null, filter1);
                    Assert.NotNull(picked);
                    Assert.Equal("player_run_old_d3", picked.BoardId);
                }
            }

            // 场景 2：全部历史局均在 30 分钟冷却窗内（刚连打 2 局）→ Level 2 避开最近刚打完的上一局 run_latest，优先抽更早的 run_mid
            using (var db2 = new Persistence(Path.Combine(dir, "s2.db")))
            {
                InsertDatedPlayerGhost(db2, repo, selfAcc, "run_mid", day: 3, healthMax: 750, createdAtUtc: nowUtc.AddMinutes(-10));
                InsertDatedPlayerGhost(db2, repo, selfAcc, "run_latest", day: 3, healthMax: 750, createdAtUtc: nowUtc.AddMinutes(-1));
                InsertDatedPlayerGhost(db2, repo, selfAcc, "run_cur", day: 3, healthMax: 750, createdAtUtc: nowUtc);

                var pool2 = new PvpGhostPool();
                Assert.Equal(3, pool2.LoadFromDb(db2));

                var filter2 = new PvpGhostPool.GhostMatchFilter(
                    ExcludeAccountId: selfAcc,
                    ExcludeRunId: "run_cur",
                    SelfRecentCooldown: TimeSpan.FromMinutes(30),
                    UtcNow: nowUtc);

                for (int i = 0; i < 30; i++)
                {
                    var picked = pool2.PickOpponent(3, 1, 1, new Random(200 + i), repo, false, "standard", null, filter2);
                    Assert.NotNull(picked);
                    Assert.Equal("player_run_mid_d3", picked.BoardId);
                }
            }

            // 场景 3：全库仅剩上一局 1 条镜像（先允许 Level 3 降级返回它；即使标记已遇也由 Level 4 兜底返回，绝不空指针或崩）
            using (var db3 = new Persistence(Path.Combine(dir, "s3.db")))
            {
                InsertDatedPlayerGhost(db3, repo, selfAcc, "run_latest", day: 1, healthMax: 300, createdAtUtc: nowUtc.AddMinutes(-1));
                var pool3 = new PvpGhostPool();
                Assert.Equal(1, pool3.LoadFromDb(db3));

                var filter3 = new PvpGhostPool.GhostMatchFilter(
                    ExcludeAccountId: selfAcc,
                    ExcludeRunId: "run_cur",
                    ExcludeBoardIds: ["player_run_latest_d1"],
                    SelfRecentCooldown: TimeSpan.FromMinutes(30),
                    UtcNow: nowUtc);

                var picked = pool3.PickOpponent(1, 0, 0, new Random(300), repo, false, "standard", null, filter3);
                Assert.NotNull(picked);
                Assert.Equal("player_run_latest_d1", picked.BoardId);
            }

            // 场景 4：全空池 + 过滤上下文 → 安全返回应急合成兜底，绝不空指针
            var emptyPool = new PvpGhostPool();
            var fallback = emptyPool.PickOpponent(
                5, 2, 2, new Random(400), repo, false, "standard", null,
                new PvpGhostPool.GhostMatchFilter(ExcludeAccountId: selfAcc, ExcludeRunId: "run_cur", ExcludeBoardIds: ["any"]));
            Assert.NotNull(fallback);
            Assert.NotEmpty(fallback.Items);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public void PickOpponent_ExcludeBoardIds_PreventsDuplicateBoardsWithinSingleRun_AndDegradesWhenExhausted()
    {
        var repo = Repo.Value;
        string dir = CreateTempDir("dedupe_run");
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);
            var d14Items = BuildStaticItemsForDay(repo, 14);
            var lines = new List<string>();
            for (int i = 0; i < 5; i++)
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"late_board_{i}",
                    day = 14,
                    hero = HeroNames.PlayableHeroes[i],
                    level = 14,
                    healthMax = 8400,
                    prestige = 10,
                    wins = 8,
                    losses = 5,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.6,
                    source = "real_firebazaar",
                    items = d14Items,
                    skills = Array.Empty<object>(),
                }));
            }
            File.WriteAllLines(Path.Combine(dir, "ghost_pool_balanced.jsonl"), lines);
            var pool = PvpGhostPool.Load(dir);

            var faced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rng = new Random(20261215);
            for (int step = 0; step < 5; step++)
            {
                var opp = pool.PickOpponent(
                    day: 16 + step,
                    playerWins: 8,
                    playerLosses: 5,
                    rng,
                    repo,
                    includeCustomRuleGhosts: false,
                    poolPartition: "standard",
                    recentOpponentHeroes: null,
                    filter: new PvpGhostPool.GhostMatchFilter(ExcludeBoardIds: faced));
                Assert.NotNull(opp);
                Assert.True(faced.Add(opp.BoardId), $"第 {step + 1} 次抽到重复盘面: {opp.BoardId}");
            }
            Assert.Equal(5, faced.Count);

            // 第 6 次所有 5 份盘面都已遇过 → 自动降级放行已有合法盘面，绝不返回 null
            var sixth = pool.PickOpponent(
                day: 21,
                playerWins: 8,
                playerLosses: 5,
                rng,
                repo,
                includeCustomRuleGhosts: false,
                poolPartition: "standard",
                recentOpponentHeroes: null,
                filter: new PvpGhostPool.GhostMatchFilter(ExcludeBoardIds: faced));
            Assert.NotNull(sixth);
            Assert.Contains(sixth.BoardId, faced);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            CleanupDir(dir);
        }
    }

    [Fact]
    public void TempoNetEndpoints_BlocksKarnokCreatureSkin_InCatalogAndLoadoutSlotValidation()
    {
        var repo = Repo.Value;
        const string beastIdDashed = "a416f947-7a14-7134-cb12-74f1c402bcd6";
        const string beastIdNoDash = "a416f9477a147134cb1274f1c402bcd6";

        Assert.True(TempoNetEndpoints.IsBlockedNonEquippableHeroSkinId(beastIdDashed));
        Assert.True(TempoNetEndpoints.IsBlockedNonEquippableHeroSkinId(beastIdNoDash.ToUpperInvariant()));
        Assert.True(TempoNetEndpoints.IsNonEquippableHeroSkin("00000000-0000-0000-0000-000000000001", "hero_skin", "Skin_KAR_01_Creature"));
        Assert.True(TempoNetEndpoints.IsNonEquippableHeroSkin("00000000-0000-0000-0000-000000000002", "hero_skin", "Skin_NEW_02_Creature_Alt"));
        Assert.False(TempoNetEndpoints.IsNonEquippableHeroSkin("1514b3af-a697-91c4-4be4-635962d6cf5f", "hero_skin", "Skin_VAN_03a"));

        // 即使伪造 InClientWhitelist=true，IsCollectibleValidForLoadoutSlot 也必须拒绝装备
        var fakeBeastEntry = new TempoNetEndpoints.ValidCollectibleEntry
        {
            Id = beastIdDashed,
            Type = "hero_skin",
            InternalName = "Skin_KAR_01_Creature",
            Name = "Karnok Beast Form",
            HeroId = "Karnok",
            InClientWhitelist = true,
        };
        Assert.False(TempoNetEndpoints.IsCollectibleValidForLoadoutSlot(fakeBeastEntry, "hero_skin", "Karnok"));

        // 从真实 GameData.db 构建的目录也绝不可把 Karnok Beast Form 放进白名单/非皮肤全解锁/宝箱奖池
        var catalogMethod = typeof(TempoNetEndpoints).GetMethod(
            "BuildCollectibleCatalog",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var catalog = catalogMethod.Invoke(null, new object?[] { repo })!;
        var nonCardNorms = (HashSet<string>)catalog.GetType().GetProperty("NonCardSkinNormIds")!.GetValue(catalog)!;
        Assert.DoesNotContain(beastIdNoDash, nonCardNorms);
        var byNorm = (Dictionary<string, TempoNetEndpoints.ValidCollectibleEntry>)catalog.GetType().GetProperty("ByNormalizedId")!.GetValue(catalog)!;
        if (byNorm.TryGetValue(beastIdNoDash, out var realEntry))
            Assert.False(realEntry.InClientWhitelist);
    }

    [Fact]
    public void RunEngine_EndToEnd_NextRunNeverMatchesPreviousRunSelf_AndPersistsRecentBoardIds()
    {
        var fx = SharedGameDataFixture.Shared;
        var repo = fx.Repo;
        string dir = CreateTempDir("runengine_e2e");
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);
            var d2Items = BuildStaticItemsForDay(repo, 2);
            var lines = new List<string>();
            for (int i = 0; i < 30; i++)
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"e2e_comm_d2_{i:D2}",
                    day = 2,
                    hero = HeroNames.PlayableHeroes[i % HeroNames.PlayableHeroes.Length],
                    level = 2,
                    healthMax = 550,
                    prestige = 20,
                    wins = 1,
                    losses = 0,
                    unlockedSlotsMask = 510,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = d2Items,
                    skills = Array.Empty<object>(),
                }));
            }
            File.WriteAllLines(Path.Combine(dir, "ghost_pool_balanced.jsonl"), lines);
            var ghosts = PvpGhostPool.Load(dir);

            using var db = new Persistence(Path.Combine(dir, "e2e.db"));
            string playerAcc = "dddddddd-dddd-dddd-dddd-dddddddddddd";

            // 上一局记录 1 条低血 mid 自身镜像（修复前在 Day 2 静态 mid=0 时会独吞 5% 概率！）
            var prevRun = BuildPlayerRun(repo, playerAcc, "run_prev_e2e", day: 2, healthMax: 350, wins: 1, losses: 0, hero: EHero.Pygmalien);
            var recorded = ghosts.RecordPlayerGhost(prevRun, db);
            Assert.NotNull(recorded);

            // 下一局通过 RunEngine 真实触发 Hour 6 PvP 预览与匹配 40 次：100% 不撞上一局自己
            for (int attempt = 0; attempt < 40; attempt++)
            {
                var nextRun = new RunState
                {
                    AccountId = playerAcc,
                    RunId = $"run_next_e2e_{attempt}",
                    GameModeId = fx.Pool.DefaultGameModeId,
                    Hero = EHero.Vanessa,
                    PlayMode = EPlayMode.Unranked,
                    RngSeed = 5000 + attempt,
                };
                var engine = new RunEngine(nextRun, fx.Pool, fx.CreateMonstersCopy(), fx.LevelUps, fx.Mode, repo, ghosts);
                engine.StartRun();
                Assert.Empty(nextRun.RecentPvpOpponentBoardIds);

                nextRun.Day = 2;
                nextRun.Victories = 1;
                nextRun.Defeats = 0;
                Assert.Null(engine.Handle(new BazaarGameShared.Infra.Commands.CheatCommand { Args = ["hour", "6"] }).Error);
                Assert.Null(engine.Handle(new BazaarGameShared.Infra.Commands.CheatCommand { Args = ["deal"] }).Error);

                Assert.NotNull(nextRun.PendingPvpGhost);
                Assert.NotEqual(recorded!.BoardId, nextRun.PendingPvpGhost!.BoardId);
                Assert.NotEqual(playerAcc, nextRun.PendingPvpGhost.AccountId);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            CleanupDir(dir);
        }
    }
}
