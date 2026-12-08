using System.Diagnostics;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Storage;
using Microsoft.Data.Sqlite;

namespace BazaarCore.Tests;

/// <summary>
/// PvP 镜像池治理、运行期护栏、厨师冰火槽位、防连碰同英雄与 PvP 对手头像生命周期专项回归测试。
/// </summary>
public sealed class PvpGhostPoolGovernanceAndPortraitTests : IClassFixture<SharedGameDataFixture>
{
    private readonly SharedGameDataFixture _fx;

    public PvpGhostPoolGovernanceAndPortraitTests(SharedGameDataFixture fx)
    {
        _fx = fx;
    }

    private static string LocateDistDataDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string cand = Path.Combine(dir.FullName, "dist", "data");
            if (File.Exists(Path.Combine(cand, "ghost_pool_balanced.jsonl")))
                return cand;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能定位 dist/data/ghost_pool_balanced.jsonl");
    }

    [Fact]
    public void CleanedGhostPoolJsonl_MeetsSkillTierMonsterPurityAndJulesSocketInvariants()
    {
        var repo = _fx.Repo;
        string dataDir = LocateDistDataDir();
        string jsonlPath = Path.Combine(dataDir, "ghost_pool_balanced.jsonl");

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        int total = 0;
        int fireBazaarTotal = 0;
        int julesTotal = 0;
        int julesWithSockets = 0;
        int hero8FireBazaarTotal = 0;
        int hero8FireBazaarWithSockets = 0;
        int socketOob = 0;
        int socketDup = 0;
        int socketUnknownTpl = 0;
        int earlyNonKarnokDiamondBoards = 0;
        int earlyGoldDay1To4Boards = 0;
        int allMonsterSkill2PlusBoards = 0;
        int overMonsterCapBoards = 0;
        int day1To5Boards = 0;
        int day1To5EnchantedBoards = 0;
        int calibratedPermanentAddBoards = 0;
        int unknownTemplates = 0;
        int leakedObservedAttrs = 0;

        foreach (string line in File.ReadLines(jsonlPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Contains("_observedAttrs", StringComparison.Ordinal))
                leakedObservedAttrs++;
            var board = JsonSerializer.Deserialize<PvpGhostPool.GhostBoard>(line, jsonOpts);
            Assert.NotNull(board);
            total++;

            Assert.True(board!.Source.StartsWith("real_", StringComparison.OrdinalIgnoreCase),
                $"发现非纯真人镜像来源: {board.BoardId} source={board.Source}");
            bool isFireBazaar = string.Equals(board.Source, "real_firebazaar", StringComparison.OrdinalIgnoreCase);
            if (isFireBazaar) fireBazaarTotal++;

            // 1. 技能品阶与野怪技能堆叠审计（豁免 Karnok 自带天生被动 Karnok's Rage）
            int commonOnlyCount = 0;
            bool boardHasEarlyNonKarnokDia = false;
            bool boardHasEarlyGold = false;
            foreach (var sk in board.Skills)
            {
                var tpl = repo.GetCard(sk.TemplateId);
                if (tpl == null)
                {
                    unknownTemplates++;
                    continue;
                }
                bool isKarnokInherent = string.Equals(board.Hero, HeroNames.Karnok, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(sk.TemplateId, RunEngine.KarnokInherentStartingSkillId, StringComparison.OrdinalIgnoreCase);

                var tier = TierHelper.ParseTier(sk.Tier);
                if (!isKarnokInherent)
                {
                    if (board.Day <= 8 && tier >= CardTier.Diamond)
                        boardHasEarlyNonKarnokDia = true;
                    if (board.Day <= 4 && tier >= CardTier.Gold)
                        boardHasEarlyGold = true;
                }

                if (tpl.Heroes is { Count: 1 } && string.Equals(tpl.Heroes[0], "Common", StringComparison.OrdinalIgnoreCase))
                    commonOnlyCount++;
            }
            if (boardHasEarlyNonKarnokDia) earlyNonKarnokDiamondBoards++;
            if (boardHasEarlyGold) earlyGoldDay1To4Boards++;
            if (board.Skills.Count >= 2 && commonOnlyCount == board.Skills.Count)
                allMonsterSkill2PlusBoards++;
            int maxCommonCap = board.Day <= 3 ? 1 : (board.Day <= 6 ? 2 : 3);
            if (commonOnlyCount > maxCommonCap)
                overMonsterCapBoards++;

            // 2. 物品模板、早期附魔与零双计永久成长覆检
            bool anyEnch = false;
            bool anyPerm = false;
            foreach (var it in board.Items)
            {
                if (repo.GetCard(it.TemplateId) == null)
                    unknownTemplates++;
                if (!string.IsNullOrWhiteSpace(it.Enchantment))
                    anyEnch = true;
                if (it.PermanentAdd is { Count: > 0 })
                    anyPerm = true;
            }
            if (board.Day <= 5)
            {
                day1To5Boards++;
                if (anyEnch) day1To5EnchantedBoards++;
            }
            if (anyPerm) calibratedPermanentAddBoards++;

            // 3. Jules 厨师冰火槽位 & Hero8 双龙音符槽位 100% 覆盖且零越界/零重复
            if (board.SocketEffects is { Count: > 0 })
            {
                int mask = board.UnlockedSlotsMask > 0 ? board.UnlockedSlotsMask : PvpGhostPool.DefaultUnlockedMaskForDay(board.Day);
                var seen = new HashSet<int>();
                foreach (var se in board.SocketEffects)
                {
                    if (se.Slot < 0 || se.Slot >= 10 || (mask & (1 << se.Slot)) == 0)
                        socketOob++;
                    if (!seen.Add(se.Slot))
                        socketDup++;
                    if (repo.GetCard(se.TemplateId) == null)
                        socketUnknownTpl++;
                }
            }

            if (string.Equals(board.Hero, HeroNames.Jules, StringComparison.OrdinalIgnoreCase))
            {
                julesTotal++;
                if (board.SocketEffects is { Count: > 0 })
                    julesWithSockets++;
            }
            if (isFireBazaar && string.Equals(board.Hero, HeroNames.Hero8, StringComparison.OrdinalIgnoreCase))
            {
                hero8FireBazaarTotal++;
                if (board.SocketEffects is { Count: > 0 })
                    hero8FireBazaarWithSockets++;
            }
        }

        Assert.True(total >= 25000, $"清洗后镜像库总量过低: {total}");
        Assert.True(fireBazaarTotal >= 25000, $"FireBazaar 官服实测镜像总量过低: {fireBazaarTotal}");
        Assert.Equal(0, leakedObservedAttrs);
        Assert.Equal(0, unknownTemplates);
        Assert.Equal(0, earlyNonKarnokDiamondBoards);
        Assert.Equal(0, earlyGoldDay1To4Boards);
        Assert.Equal(0, allMonsterSkill2PlusBoards);
        Assert.Equal(0, overMonsterCapBoards);

        Assert.True(day1To5Boards > 0 && (double)day1To5EnchantedBoards / day1To5Boards >= 0.45,
            $"Day 1-5 真实附魔率偏低: {day1To5EnchantedBoards}/{day1To5Boards}");
        Assert.True(calibratedPermanentAddBoards >= 15000,
            $"经 AuraEngine 校准保留真实永久成长的盘面数过低: {calibratedPermanentAddBoards}");

        Assert.True(julesTotal > 3000, $"Jules 镜像数量异常: {julesTotal}");
        Assert.Equal(julesTotal, julesWithSockets);
        Assert.True(hero8FireBazaarTotal > 3000, $"Hero8 实测镜像数量异常: {hero8FireBazaarTotal}");
        Assert.Equal(hero8FireBazaarTotal, hero8FireBazaarWithSockets);
        Assert.Equal(0, socketOob);
        Assert.Equal(0, socketDup);
        Assert.Equal(0, socketUnknownTpl);
    }

    [Fact]
    public void RuntimeSkillGuardrail_BlocksEarlyDiamondAndMonsterStacking_WhileExemptingCustomAndKarnokInherent()
    {
        var repo = _fx.Repo;

        var bronzeHeroSkill = repo.CardsById.Values.First(c =>
            c.Type == "Skill" &&
            string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase) &&
            c.DefaultTier == CardTier.Bronze &&
            c.Heroes.Contains("Vanessa", StringComparer.OrdinalIgnoreCase));

        var diamondHeroSkill = repo.CardsById.Values.First(c =>
            c.Type == "Skill" &&
            string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase) &&
            c.DefaultTier == CardTier.Diamond &&
            c.Heroes.Contains("Vanessa", StringComparer.OrdinalIgnoreCase));

        var commonMonsterSkills = repo.CardsById.Values.Where(c =>
            c.Type == "Skill" &&
            string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase) &&
            c.DefaultTier <= CardTier.Silver &&
            c.Heroes is { Count: 1 } &&
            string.Equals(c.Heroes[0], "Common", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        Assert.Equal(2, commonMonsterSkills.Count);

        var someItem = repo.GetSpawnableItemsForHero("Vanessa").First();

        // 1. Day 1 脏静态镜像：铜起手被抬至钻、钻起手技能、2 个野怪技能
        var dirtyDay1 = new PvpGhostPool.GhostBoard
        {
            BoardId = "dirty_day1_test",
            Day = 1,
            Hero = "Vanessa",
            Level = 1,
            HealthMax = 300,
            Source = "real_bazaarhub",
            Items = [new PvpGhostPool.GhostItem { Slot = 3, Width = 1, TemplateId = someItem.Id, Tier = "Bronze" }],
            Skills =
            [
                new PvpGhostPool.GhostSkill { TemplateId = bronzeHeroSkill.Id, Tier = "Diamond" },
                new PvpGhostPool.GhostSkill { TemplateId = diamondHeroSkill.Id, Tier = "Diamond" },
                new PvpGhostPool.GhostSkill { TemplateId = commonMonsterSkills[0].Id, Tier = "Bronze" },
                new PvpGhostPool.GhostSkill { TemplateId = commonMonsterSkills[1].Id, Tier = "Silver" },
            ],
        };

        var ps1 = PvpGhostPool.ToPlayerState(dirtyDay1, repo);
        var kept1 = Assert.Single(ps1.Skills);
        Assert.Equal(bronzeHeroSkill.Id, kept1.Template.Id);
        Assert.Equal(CardTier.Bronze, kept1.Tier);

        // 2. Day 5 全怪物技能脏盘：全部是 Common-only 怪物技能 → 拦截清零不放行全怪物技能
        var allMonDay5 = new PvpGhostPool.GhostBoard
        {
            BoardId = "dirty_day5_allmon",
            Day = 5,
            Hero = "Vanessa",
            Level = 5,
            HealthMax = 1350,
            Source = "real_bazaarhub",
            Items = [new PvpGhostPool.GhostItem { Slot = 0, Width = 1, TemplateId = someItem.Id, Tier = "Silver" }],
            Skills =
            [
                new PvpGhostPool.GhostSkill { TemplateId = commonMonsterSkills[0].Id, Tier = "Silver" },
                new PvpGhostPool.GhostSkill { TemplateId = commonMonsterSkills[1].Id, Tier = "Gold" },
            ],
        };
        var ps5AllMon = PvpGhostPool.ToPlayerState(allMonDay5, repo);
        Assert.Empty(ps5AllMon.Skills);

        // 3. Day 5 正常 1 本英雄 + 2 怪物技能 → 至多保留 1 个怪物技能
        var mixedDay5 = new PvpGhostPool.GhostBoard
        {
            BoardId = "dirty_day5_mixed",
            Day = 5,
            Hero = "Vanessa",
            Level = 5,
            HealthMax = 1350,
            Source = "real_bazaarhub",
            Items = [new PvpGhostPool.GhostItem { Slot = 0, Width = 1, TemplateId = someItem.Id, Tier = "Silver" }],
            Skills =
            [
                new PvpGhostPool.GhostSkill { TemplateId = bronzeHeroSkill.Id, Tier = "Diamond" },
                new PvpGhostPool.GhostSkill { TemplateId = commonMonsterSkills[0].Id, Tier = "Silver" },
                new PvpGhostPool.GhostSkill { TemplateId = commonMonsterSkills[1].Id, Tier = "Silver" },
            ],
        };
        var ps5Mixed = PvpGhostPool.ToPlayerState(mixedDay5, repo);
        Assert.Equal(2, ps5Mixed.Skills.Count);
        Assert.Contains(ps5Mixed.Skills, s => s.Template.Id == bronzeHeroSkill.Id && s.Tier == CardTier.Gold);

        // 4. 编排台 custom 与 sandbox 盘面严格豁免，原样保留钻技能
        var customDay1 = new PvpGhostPool.GhostBoard
        {
            BoardId = "custom_day1_exempt",
            Day = 1,
            Hero = "Vanessa",
            Level = 1,
            HealthMax = 300,
            Source = "custom",
            Items = [new PvpGhostPool.GhostItem { Slot = 3, Width = 1, TemplateId = someItem.Id, Tier = "Bronze" }],
            Skills = [new PvpGhostPool.GhostSkill { TemplateId = diamondHeroSkill.Id, Tier = "Diamond" }],
        };
        var psCustom = PvpGhostPool.ToPlayerState(customDay1, repo);
        var customSk = Assert.Single(psCustom.Skills);
        Assert.Equal(diamondHeroSkill.Id, customSk.Template.Id);
        Assert.Equal(CardTier.Diamond, customSk.Tier);

        // 5. Karnok 开局固有钻石技能「卡诺克之怒」在 Day 1 也受保护
        var karnokItem = repo.GetSpawnableItemsForHero("Karnok").First();
        var karnokDay1 = new PvpGhostPool.GhostBoard
        {
            BoardId = "karnok_inherent_d1",
            Day = 1,
            Hero = "Karnok",
            Level = 1,
            HealthMax = 300,
            Source = "real_bazaarhub",
            Items = [new PvpGhostPool.GhostItem { Slot = 3, Width = 1, TemplateId = karnokItem.Id, Tier = "Bronze" }],
            Skills = [new PvpGhostPool.GhostSkill { TemplateId = RunEngine.KarnokInherentStartingSkillId, Tier = "Diamond" }],
        };
        var psKarnok = PvpGhostPool.ToPlayerState(karnokDay1, repo);
        var krSk = Assert.Single(psKarnok.Skills);
        Assert.Equal(RunEngine.KarnokInherentStartingSkillId, krSk.Template.Id);
        Assert.Equal(CardTier.Diamond, krSk.Tier);
    }

    [Fact]
    public void RuntimeJulesSocketEffectsGuardrail_AutoAlignsStoveAndCoolerToBoardItems_AndExemptsCustom()
    {
        var repo = _fx.Repo;
        var heatedItem = repo.CardsById.Values.First(c =>
            c.Type == "Item" &&
            c.Heroes.Contains("Jules", StringComparer.OrdinalIgnoreCase) &&
            c.Localization?.Tooltips?.Any(t => t.Content?.Text?.Contains("Heated:", StringComparison.OrdinalIgnoreCase) == true) == true &&
            c.Localization?.Tooltips?.Any(t => t.Content?.Text?.Contains("Chilled:", StringComparison.OrdinalIgnoreCase) == true) != true);

        var chilledItem = repo.CardsById.Values.First(c =>
            c.Type == "Item" &&
            c.Heroes.Contains("Jules", StringComparer.OrdinalIgnoreCase) &&
            c.Localization?.Tooltips?.Any(t => t.Content?.Text?.Contains("Chilled:", StringComparison.OrdinalIgnoreCase) == true) == true &&
            c.Localization?.Tooltips?.Any(t => t.Content?.Text?.Contains("Heated:", StringComparison.OrdinalIgnoreCase) == true) != true);

        int hw = Math.Clamp(heatedItem.CardSize.SlotCount(), 1, 3);
        int cw = Math.Clamp(chilledItem.CardSize.SlotCount(), 1, 3);
        int heatedStart = 1;
        int chilledStart = heatedStart + hw + 1;

        var legacyJulesBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "legacy_jules_no_sockets_d4",
            Day = 4,
            Hero = "Jules",
            Level = 4,
            HealthMax = 1000,
            UnlockedSlotsMask = 1023,
            Source = "real_bazaarhub",
            Items =
            [
                new PvpGhostPool.GhostItem { Slot = heatedStart, Width = hw, TemplateId = heatedItem.Id, Tier = "Silver" },
                new PvpGhostPool.GhostItem { Slot = chilledStart, Width = cw, TemplateId = chilledItem.Id, Tier = "Silver" },
            ],
            SocketEffects = null,
        };

        var ps = PvpGhostPool.ToPlayerState(legacyJulesBoard, repo);
        Assert.True(ps.SocketEffects.Count is >= 2 and <= 3, $"Day 4 厨师应补齐 2~3 个冰火位，实际={ps.SocketEffects.Count}");

        Assert.Contains(ps.SocketEffects, se =>
            string.Equals(se.Template.Id, PvpGhostPool.JulesStoveSocketEffectId, StringComparison.OrdinalIgnoreCase) &&
            se.StartSlot >= heatedStart && se.StartSlot < heatedStart + hw);
        Assert.Contains(ps.SocketEffects, se =>
            string.Equals(se.Template.Id, PvpGhostPool.JulesCoolerSocketEffectId, StringComparison.OrdinalIgnoreCase) &&
            se.StartSlot >= chilledStart && se.StartSlot < chilledStart + cw);

        // 确认补齐冰火位后的厨师镜像可无异常进入完整战斗模拟
        var dummyOpp = new PlayerState("p1", "Tester", "Vanessa", 1000, 20, 0, 10);
        dummyOpp.PrepareForCombat();
        var simRes = CombatSimulator.Simulate(repo, dummyOpp, ps, seed: 42);
        Assert.NotNull(simRes);

        // 编排台 custom 盘面若刻意不配冰火位，必须豁免不被篡改
        var customJules = new PvpGhostPool.GhostBoard
        {
            BoardId = "custom_jules_empty_se",
            Day = 4,
            Hero = "Jules",
            Level = 4,
            HealthMax = 1000,
            UnlockedSlotsMask = 1023,
            Source = "custom",
            Items = legacyJulesBoard.Items,
            SocketEffects = null,
        };
        var psCustom = PvpGhostPool.ToPlayerState(customJules, repo);
        Assert.Empty(psCustom.SocketEffects);
    }

    [Fact]
    public void PickOpponent_WithHeroHistory_PreventsConsecutiveRepeatsAndSmoothsDistribution()
    {
        string dataDir = LocateDistDataDir();
        var pool = PvpGhostPool.Load(dataDir);
        var repo = _fx.Repo;

        for (int runIdx = 0; runIdx < 40; runIdx++)
        {
            var rng = new Random(1000 + runIdx * 37);
            var history = new List<string>();
            for (int day = 1; day <= 10; day++)
            {
                var opp = pool.PickOpponent(
                    day,
                    playerWins: day / 2,
                    playerLosses: (day - 1) / 2,
                    rng,
                    repo,
                    includeCustomRuleGhosts: false,
                    poolPartition: PvpGhostPool.StandardPartition,
                    recentOpponentHeroes: history);

                string hero = PvpGhostPool.ParseHero(opp.Hero).ToString();
                if (history.Count > 0)
                {
                    Assert.NotEqual(history[^1], hero);
                }
                history.Add(hero);

                if (day == 5)
                {
                    int maxFreqDay5 = history.GroupBy(h => h, StringComparer.OrdinalIgnoreCase).Max(g => g.Count());
                    Assert.Equal(1, maxFreqDay5);
                }
            }

            int maxFreqDay10 = history.GroupBy(h => h, StringComparer.OrdinalIgnoreCase).Max(g => g.Count());
            Assert.True(maxFreqDay10 <= 2, $"10 天内单英雄最多出现 2 次，实际={maxFreqDay10} ({string.Join(",", history)})");
        }
    }

    [Fact]
    public void RunEngine_PvpEncounterLifecycleAndHeroDiversityPersistence_WorkEndToEnd()
    {
        var repo = _fx.Repo;
        var pool = _fx.Pool;
        var monsters = _fx.CreateMonstersCopy();
        var levelUps = _fx.LevelUps;
        var mode = _fx.Mode;
        var ghosts = PvpGhostPool.Load(LocateDistDataDir());

        var run = new RunState
        {
            RunId = "pvp_gov_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            RngSeed = 202607,
        };
        var engine = new RunEngine(run, pool, monsters, levelUps, mode, repo, ghosts);
        engine.StartRun();

        var encounteredHeroes = new List<string>();
        for (int day = 1; day <= 5; day++)
        {
            // 拉满生命确保不中途暴毙并推进至 Hour 6 PvP
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 5000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 5000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
            Assert.Null(engine.Handle(new CheatCommand { Args = ["hour", "6"] }).Error);
            Assert.Null(engine.Handle(new CheatCommand { Args = ["deal"] }).Error);

            var pvpCard = run.SelectionSet
                .Select(id => run.Cards[id])
                .First(c => c.Type == ECardType.PvpEncounter);

            Assert.NotNull(run.CurrentPvpOpponent);
            EHero previewHero = run.CurrentPvpOpponent!.Hero;
            string? previewAccId = run.CurrentPvpOpponent.PlayerLoadout?.accountId;
            Assert.False(string.IsNullOrWhiteSpace(previewAccId));

            var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCard.InstanceId) });
            Assert.Null(pvpOut.Error);
            Assert.NotNull(pvpOut.CombatSpawnSim);
            Assert.NotNull(pvpOut.CombatDespawnSim);

            var spawnSim = pvpOut.CombatSpawnSim!;
            var despawnSim = pvpOut.CombatDespawnSim!;

            // 1. 头像协议不变量：进战 CombatSpawnSim 发 CardPurchased(Socket=null) 且保留 PvpEncounter
            //    且下发 Placement(Owner=null, Section=null, Socket=null) 显式清零旧货架 LeftSocketId，避免落到 Socket_5，且不提前 Dispose
            Assert.Equal(ERunState.PVPCombat, spawnSim.CurrentState!.StateName);
            Assert.NotNull(spawnSim.CurrentState.PvpOpponent);
            Assert.Equal(previewHero, spawnSim.CurrentState.PvpOpponent!.Hero);
            Assert.Equal(previewAccId, spawnSim.CurrentState.PvpOpponent.PlayerLoadout?.accountId);
            Assert.Contains(spawnSim.Events.OfType<GameSimEventCardPurchased>(),
                p => p.InstanceId == pvpCard.InstanceId && p.LeftSocketId == null);
            Assert.DoesNotContain(spawnSim.Events.OfType<GameSimEventCardDisposed>(),
                d => d.InstanceId == pvpCard.InstanceId);
            Assert.True(spawnSim.Cards.ContainsKey(pvpCard.InstanceId));
            var pvpPlacement = spawnSim.Cards[pvpCard.InstanceId].Placement;
            Assert.NotNull(pvpPlacement);
            Assert.Null(pvpPlacement!.Owner);
            Assert.Null(pvpPlacement.Section);
            Assert.Null(pvpPlacement.Socket);

            // 2. 战后 CombatDespawnSim 统一清理 PvpEncounter，绝不残留至次日
            Assert.Contains(despawnSim.Events.OfType<GameSimEventCardDisposed>(),
                d => d.InstanceId == pvpCard.InstanceId);
            Assert.False(despawnSim.Cards.ContainsKey(pvpCard.InstanceId));
            Assert.False(run.Cards.ContainsKey(pvpCard.InstanceId));

            encounteredHeroes.Add(previewHero.ToString());
        }

        // 3. 连续 5 天 PvP 无连碰且 5 个不同英雄，快照往返无损保留 RecentPvpOpponentHeroes
        Assert.Equal(5, run.RecentPvpOpponentHeroes.Count);
        Assert.Equal(5, encounteredHeroes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        for (int i = 1; i < encounteredHeroes.Count; i++)
            Assert.NotEqual(encounteredHeroes[i - 1], encounteredHeroes[i]);

        string snapJson = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(snapJson, repo);
        Assert.Equal(run.RecentPvpOpponentHeroes, restored.RecentPvpOpponentHeroes);
    }

    /// <summary>从当前仓库挑选若干不重复合法物品模板，拼装满足 TryIndexUtf8Line 卫生规则的测试盘面物品列表。</summary>
    private static object[] BuildValidTestGhostItems(GameDataRepository repo, bool full10Slots)
    {
        var mediumTpls = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                     && c.CardSize == CardSize.Medium
                     && Guid.TryParse(c.Id, out _))
            .Take(4)
            .ToList();
        var smallTpls = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                     && c.CardSize == CardSize.Small
                     && Guid.TryParse(c.Id, out _))
            .Take(2)
            .ToList();
        Assert.True(mediumTpls.Count >= 4 && smallTpls.Count >= 2, "仓库缺少足够的 Medium/Small 合法测试物品模板");

        if (!full10Slots)
        {
            // Day 3 最低总宽度 5（槽位 2..6）
            return
            [
                new { slot = 2, width = 2, templateId = mediumTpls[0].Id, internalName = mediumTpls[0].InternalName, zhName = mediumTpls[0].InternalName, tier = "Bronze" },
                new { slot = 4, width = 2, templateId = mediumTpls[1].Id, internalName = mediumTpls[1].InternalName, zhName = mediumTpls[1].InternalName, tier = "Bronze" },
                new { slot = 6, width = 1, templateId = smallTpls[0].Id, internalName = smallTpls[0].InternalName, zhName = smallTpls[0].InternalName, tier = "Bronze" },
            ];
        }

        // Day 5+ 满 10 格且零重复模板（4×Medium + 2×Small = 10 格）
        return
        [
            new { slot = 0, width = 2, templateId = mediumTpls[0].Id, internalName = mediumTpls[0].InternalName, zhName = mediumTpls[0].InternalName, tier = "Gold" },
            new { slot = 2, width = 2, templateId = mediumTpls[1].Id, internalName = mediumTpls[1].InternalName, zhName = mediumTpls[1].InternalName, tier = "Gold" },
            new { slot = 4, width = 2, templateId = mediumTpls[2].Id, internalName = mediumTpls[2].InternalName, zhName = mediumTpls[2].InternalName, tier = "Gold" },
            new { slot = 6, width = 2, templateId = mediumTpls[3].Id, internalName = mediumTpls[3].InternalName, zhName = mediumTpls[3].InternalName, tier = "Gold" },
            new { slot = 8, width = 1, templateId = smallTpls[0].Id, internalName = smallTpls[0].InternalName, zhName = smallTpls[0].InternalName, tier = "Gold" },
            new { slot = 9, width = 1, templateId = smallTpls[1].Id, internalName = smallTpls[1].InternalName, zhName = smallTpls[1].InternalName, tier = "Gold" },
        ];
    }

    private static RunState BuildPlayerRunForGhostRecord(
        CardTemplate smallTpl,
        string runId,
        EHero hero,
        uint day,
        int healthMax,
        int level,
        uint victories = 1,
        uint defeats = 1)
    {
        var run = new RunState
        {
            RunId = runId,
            Hero = hero,
            Day = day,
            Hour = 6,
            Victories = victories,
            Defeats = defeats,
            UnlockedSlots = day >= 4 ? (ushort)1023 : (ushort)510,
        };
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Health] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
        run.PlayerAttributes[EPlayerAttributeType.Level] = level;

        var inst = new CardInstance(smallTpl, CardTier.Bronze, null, "itm_" + runId)
        {
            StartSlot = 3,
        };
        run.Cards[inst.InstanceId] = new RunState.CardEntry
        {
            InstanceId = inst.InstanceId,
            TemplateId = Guid.Parse(smallTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = inst,
        };
        return run;
    }

    /// <summary>
    /// 验收项 1（指南 3.3）：单日加载 &gt; 3,000 条静态磁盘盘面后，动态真人镜像（含 Day 16/17 真人盘）
    /// 绝不被 TrimDayBucketUnlocked 秒杀；动态真人超出单桶动态上限后按 FIFO 稳定淘汰且不动静态底库。
    /// </summary>
    [Fact]
    public void DynamicPlayerGhosts_AreNotEvictedWhenStaticBucketExceeds2500_AndEvictFifoAboveCap()
    {
        var repo = _fx.Repo;
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_ghost_decouple_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Persistence? db = null;
        try
        {
            const int staticCount = 3050;
            var day3Items = BuildValidTestGhostItems(repo, full10Slots: false);
            var heroes = HeroNames.PlayableHeroes;
            var lines = new List<string>(staticCount);
            for (int i = 0; i < staticCount; i++)
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    boardId = $"static_unpruned_d3_{i:D4}",
                    day = 3,
                    hero = heroes[i % heroes.Length],
                    level = 3,
                    healthMax = 750,
                    prestige = 20,
                    wins = 1,
                    losses = 1,
                    unlockedSlotsMask = 510,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = day3Items,
                    skills = Array.Empty<object>(),
                }));
            }
            File.WriteAllLines(Path.Combine(tempDir, "ghost_pool_balanced.jsonl"), lines);

            var pool = PvpGhostPool.Load(tempDir);
            Assert.Equal(staticCount, pool.Count);
            Assert.Equal(staticCount, pool.DiskIndexedCount);
            Assert.Equal(0, pool.PlayerGhostCount);

            db = new Persistence(Path.Combine(tempDir, "ghosts.db"));
            var smallTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && Guid.TryParse(c.Id, out _));

            // 1. 静态单日已超过 2500（3050 条），新录同日 Day 3 与高天 Day 16/17 真人盘必须 100% 存活、绝不被秒杀
            for (int i = 0; i < 10; i++)
            {
                var rec = pool.RecordPlayerGhost(BuildPlayerRunForGhostRecord(smallTpl, $"dyn_d3_{i:D4}", EHero.Vanessa, 3, 750, 3), db);
                Assert.NotNull(rec);
            }
            var recD16 = pool.RecordPlayerGhost(BuildPlayerRunForGhostRecord(smallTpl, "dyn_d16_0000", EHero.Mak, 16, 10400, 16, victories: 8, defeats: 7), db);
            var recD17 = pool.RecordPlayerGhost(BuildPlayerRunForGhostRecord(smallTpl, "dyn_d17_0000", EHero.Pygmalien, 17, 11400, 17, victories: 9, defeats: 7), db);
            Assert.NotNull(recD16);
            Assert.NotNull(recD17);

            Assert.Equal(12, pool.PlayerGhostCount);
            Assert.Equal(staticCount + 12, pool.Count);
            Assert.NotNull(pool.GetGhostById("player_dyn_d3_0000_d3"));
            Assert.NotNull(pool.GetGhostById("player_dyn_d16_0000_d16"));
            Assert.NotNull(pool.GetGhostById("player_dyn_d17_0000_d17"));

            // 2. 继续灌入 Day 3 动态真人至 MaxBoardsPerDayBucket + 25：静态 3050 条纹丝不动，动态按 FIFO 严守 2500 上限
            int totalDynamicDay3 = PvpGhostPool.MaxBoardsPerDayBucket + 25;
            for (int i = 10; i < totalDynamicDay3; i++)
            {
                var rec = pool.RecordPlayerGhost(BuildPlayerRunForGhostRecord(smallTpl, $"dyn_d3_{i:D4}", EHero.Vanessa, 3, 750, 3), db);
                Assert.NotNull(rec);
            }

            Assert.Equal(PvpGhostPool.MaxBoardsPerDayBucket + 2, pool.PlayerGhostCount);
            Assert.Equal(staticCount + PvpGhostPool.MaxBoardsPerDayBucket + 2, pool.Count);
            Assert.NotNull(pool.GetGhostById("static_unpruned_d3_0000"));
            Assert.NotNull(pool.GetGhostById($"static_unpruned_d3_{staticCount - 1:D4}"));
            Assert.NotNull(pool.GetGhostById("player_dyn_d16_0000_d16"));
            Assert.NotNull(pool.GetGhostById("player_dyn_d17_0000_d17"));

            // 最老动态盘已被 FIFO 淘汰且可再次录入；最新动态盘仍在池内且去重拒绝
            Assert.Null(pool.GetGhostById("player_dyn_d3_0000_d3"));
            Assert.NotNull(pool.GetGhostById($"player_dyn_d3_{totalDynamicDay3 - 1:D4}_d3"));
            Assert.NotNull(pool.RecordPlayerGhost(BuildPlayerRunForGhostRecord(smallTpl, "dyn_d3_0000", EHero.Vanessa, 3, 750, 3), db));
            Assert.Equal(PvpGhostPool.MaxBoardsPerDayBucket + 2, pool.PlayerGhostCount);
            Assert.Equal(staticCount + PvpGhostPool.MaxBoardsPerDayBucket + 2, pool.Count);
            Assert.Null(pool.RecordPlayerGhost(BuildPlayerRunForGhostRecord(smallTpl, $"dyn_d3_{totalDynamicDay3 - 1:D4}", EHero.Vanessa, 3, 750, 3), db));
        }
        finally
        {
            db?.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 验收项 2（指南 3.3）：标准局 Day 16+（16/17/20/25）持续从全部 Day &gt;= 13 混抽（含静态 Day 13/14/15/16/18 与本服 Day 17 真人盘，
    /// 不限 15 天上限、绝不抽到 Day &lt;= 12），且防连续同英雄、英雄轮转平滑与自定义分区混池一致生效。
    /// </summary>
    [Fact]
    public void StandardPool_Day16Plus_DrawsFromAllDay13PlusBuckets_Without15Cap_AndRespectsHeroDiversity()
    {
        var repo = _fx.Repo;
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_ghost_d16plus_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Persistence? db = null;
        try
        {
            var items10 = BuildValidTestGhostItems(repo, full10Slots: true);
            var heroes = HeroNames.PlayableHeroes;
            int[] staticDays = [10, 11, 12, 13, 14, 15, 16, 18];
            var lines = new List<string>();
            foreach (int day in staticDays)
            {
                for (int hIdx = 0; hIdx < heroes.Length; hIdx++)
                {
                    for (int rep = 0; rep < 2; rep++)
                    {
                        lines.Add(JsonSerializer.Serialize(new
                        {
                            boardId = $"std_d{day:D2}_{heroes[hIdx].ToLowerInvariant()}_{rep}",
                            day,
                            hero = heroes[hIdx],
                            level = day,
                            healthMax = PvpGhostPool.GetExpectedMedianHealthForDay(day),
                            prestige = 10,
                            wins = 8,
                            losses = 4,
                            unlockedSlotsMask = 1023,
                            powerBucket = rep == 0 ? "Normal" : "Strong",
                            estimatedWinRate = 0.65,
                            source = "real_firebazaar",
                            items = items10,
                            skills = Array.Empty<object>(),
                        }));
                    }
                }
            }
            File.WriteAllLines(Path.Combine(tempDir, "ghost_pool_balanced.jsonl"), lines);

            var pool = PvpGhostPool.Load(tempDir);
            db = new Persistence(Path.Combine(tempDir, "ghosts.db"));
            var smallTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && Guid.TryParse(c.Id, out _));

            // 额外写入 8 位英雄的本服 Day 17 真人盘，验证实时沉淀的 Day 16+ 真人盘自动汇入终局混抽池
            foreach (string heroName in heroes)
            {
                var hEnum = PvpGhostPool.ParseHero(heroName);
                var rec = pool.RecordPlayerGhost(
                    BuildPlayerRunForGhostRecord(smallTpl, $"live_d17_{heroName}", hEnum, 17, PvpGhostPool.GetExpectedMedianHealthForDay(17), 17, victories: 8, defeats: 4),
                    db);
                Assert.NotNull(rec);
            }

            // 1. 对 day = 16, 17, 20, 25 各抽样 300 次：100% 落在 Day >= 13，且 13/14/15/16/17/18 全覆盖
            int[] queryDays = [16, 17, 20, 25];
            foreach (int qDay in queryDays)
            {
                var rng = new Random(202600 + qDay * 97);
                var dayHits = new Dictionary<int, int>();
                for (int i = 0; i < 300; i++)
                {
                    var picked = pool.PickOpponent(
                        qDay,
                        playerWins: 8,
                        playerLosses: 4,
                        rng,
                        repo,
                        includeCustomRuleGhosts: false,
                        poolPartition: PvpGhostPool.StandardPartition);

                    Assert.True(picked.Day >= 13, $"Day {qDay} 匹配误抽到 Day <= 12 盘面: {picked.BoardId} (Day={picked.Day})");
                    dayHits[picked.Day] = dayHits.GetValueOrDefault(picked.Day, 0) + 1;
                }

                Assert.False(dayHits.Keys.Any(d => d <= 12), $"Day {qDay} 抽样泄漏低天数桶");
                foreach (int expectedDay in new[] { 13, 14, 15, 16, 18 })
                {
                    Assert.True(dayHits.GetValueOrDefault(expectedDay, 0) >= 10,
                        $"Day {qDay} 抽样未充分覆盖 Day {expectedDay}（实际命中={dayHits.GetValueOrDefault(expectedDay, 0)}）");
                }
                Assert.True(dayHits.GetValueOrDefault(17, 0) >= 5,
                    $"Day {qDay} 抽样未充分覆盖本服 Day 17 真人盘（实际命中={dayHits.GetValueOrDefault(17, 0)}）");
            }

            // 2. Day 16..23 连续 8 天带英雄历史抽样：防连续同英雄且 8 位英雄平滑轮转
            for (int runIdx = 0; runIdx < 20; runIdx++)
            {
                var rng = new Random(8800 + runIdx * 31);
                var history = new List<string>();
                for (int d = 16; d <= 23; d++)
                {
                    var picked = pool.PickOpponent(
                        d,
                        playerWins: 8,
                        playerLosses: 4,
                        rng,
                        repo,
                        includeCustomRuleGhosts: false,
                        poolPartition: PvpGhostPool.StandardPartition,
                        recentOpponentHeroes: history);

                    Assert.True(picked.Day >= 13);
                    string hero = PvpGhostPool.ParseHero(picked.Hero).ToString();
                    if (history.Count > 0)
                        Assert.NotEqual(history[^1], hero);
                    history.Add(hero);
                }
                Assert.Equal(8, history.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            }

            // 3. 非标准分区（custom）在 Day 16+ 仅有少量自录盘面时，按真实样本量与标准 Day >= 13 池混合，不被少量自录盘垄断
            for (int i = 0; i < 2; i++)
            {
                var customRec = pool.RecordPlayerGhost(
                    BuildPlayerRunForGhostRecord(smallTpl, $"custom_d16_{i}", EHero.Jules, 16, 10400, 16, victories: 8, defeats: 4),
                    db,
                    isCustomRule: true,
                    poolPartition: "custom");
                Assert.NotNull(customRec);
            }
            var customRng = new Random(4242);
            int stdFromCustom = 0;
            for (int i = 0; i < 100; i++)
            {
                var picked = pool.PickOpponent(
                    20,
                    playerWins: 8,
                    playerLosses: 4,
                    customRng,
                    repo,
                    includeCustomRuleGhosts: true,
                    poolPartition: "custom");
                Assert.True(picked.Day >= 13);
                if (string.Equals(picked.PoolPartition, PvpGhostPool.StandardPartition, StringComparison.OrdinalIgnoreCase))
                    stdFromCustom++;
            }
            Assert.True(stdFromCustom >= 80, $"少量 custom Day 16 盘不应垄断终局抽池（标准盘命中={stdFromCustom}/100）");
        }
        finally
        {
            db?.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 验收项 3（指南 3.3）：标准局 Day 16 在 Hour 6 预览分别锁定 Day 13 (HP=3100) 与 Day 18 (HP=90000) 镜像后，
    /// 进入 PvP 战斗保持完全同一 BoardId 与英雄、绝不因 15 天钳制或错误血量上限校验被丢弃重抽。
    /// </summary>
    [Fact]
    public void Day16Plus_PreviewLockedGhost_Day13LowHpAndDay18HighHp_MatchesCombatWithoutReroll()
    {
        var repo = _fx.Repo;
        var cardPool = _fx.Pool;
        var levelUps = _fx.LevelUps;
        var mode = _fx.Mode;

        // 先断言血量边界契约：Day 13 HP=3100 合法（但低于 Day 15 下界 3500）；Day 18 HP=90000 合法（但高于 Day 15 上界 80000）
        Assert.True(Persistence.IsSaneGhostForDay(13, 3100));
        Assert.True(Persistence.IsSaneGhostForDay(18, 90000));
        Assert.False(Persistence.IsSaneGhostForDay(15, 90000));

        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_ghost_preview_lock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 构造纯 Dooley Day 15 干扰池：若预览或开战发生重抽换人，英雄会立即变成 Dooley 从而被断言捕获
            var items10 = BuildValidTestGhostItems(repo, full10Slots: true);
            File.WriteAllLines(Path.Combine(tempDir, "ghost_pool_balanced.jsonl"),
            [
                JsonSerializer.Serialize(new
                {
                    boardId = "distractor_dooley_d15_01",
                    day = 15,
                    hero = "Dooley",
                    level = 15,
                    healthMax = 9400,
                    prestige = 10,
                    wins = 8,
                    losses = 6,
                    unlockedSlotsMask = 1023,
                    powerBucket = "Normal",
                    estimatedWinRate = 0.5,
                    source = "real_firebazaar",
                    items = items10,
                    skills = Array.Empty<object>(),
                }),
            ]);
            var ghosts = PvpGhostPool.Load(tempDir);

            var smallTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && Guid.TryParse(c.Id, out _));

            void AssertLockedGhostPersistsIntoCombat(PvpGhostPool.GhostBoard lockedGhost, EHero expectedHero)
            {
                Assert.True(PvpGhostPool.IsSaneGhostForDay(lockedGhost, lockedGhost.Day));

                var run = new RunState
                {
                    RunId = "d16_lock_" + Guid.NewGuid().ToString("N")[..8],
                    GameModeId = cardPool.DefaultGameModeId,
                    Hero = EHero.Vanessa,
                    PlayMode = EPlayMode.Unranked,
                    RngSeed = 202616,
                };
                var engine = new RunEngine(run, cardPool, _fx.CreateMonstersCopy(), levelUps, mode, repo, ghosts);
                engine.StartRun();

                run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 50000);
                run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 50000);
                run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 50);

                Assert.Null(engine.Handle(new CheatCommand { Args = ["day", "16"] }).Error);
                Assert.Null(engine.Handle(new CheatCommand { Args = ["hour", "6"] }).Error);

                // 锁定待检验的 Day 13 低血 / Day 18 高血镜像，再发 Hour 6 预览与进战指令
                run.PendingPvpGhost = lockedGhost;
                Assert.Null(engine.Handle(new CheatCommand { Args = ["deal"] }).Error);

                Assert.NotNull(run.PendingPvpGhost);
                Assert.Equal(lockedGhost.BoardId, run.PendingPvpGhost!.BoardId);
                Assert.NotNull(run.CurrentPvpOpponent);
                Assert.Equal(expectedHero, run.CurrentPvpOpponent!.Hero);
                string previewAccId = run.CurrentPvpOpponent.PlayerLoadout?.accountId ?? "";
                Assert.Contains(lockedGhost.BoardId, previewAccId, StringComparison.Ordinal);

                var pvpCard = run.SelectionSet
                    .Select(id => run.Cards[id])
                    .First(c => c.Type == ECardType.PvpEncounter);
                var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCard.InstanceId) });
                Assert.Null(pvpOut.Error);
                Assert.NotNull(pvpOut.CombatSpawnSim);

                var combatOpp = pvpOut.CombatSpawnSim!.CurrentState!.PvpOpponent;
                Assert.NotNull(combatOpp);
                Assert.Equal(expectedHero, combatOpp!.Hero);
                Assert.Equal(previewAccId, combatOpp.PlayerLoadout?.accountId);
                Assert.Contains(lockedGhost.BoardId, combatOpp.PlayerLoadout?.accountId ?? "", StringComparison.Ordinal);
            }

            var ghostDay13LowHp = new PvpGhostPool.GhostBoard
            {
                BoardId = "locked_d13_hp3100_mak",
                Day = 13,
                Hero = HeroNames.Mak,
                Level = 13,
                HealthMax = 3100,
                Prestige = 10,
                Wins = 7,
                Losses = 5,
                UnlockedSlotsMask = 1023,
                PowerBucket = "Normal",
                Source = "real_firebazaar",
                IsCustomRule = false,
                PoolPartition = PvpGhostPool.StandardPartition,
                Items = [new PvpGhostPool.GhostItem { Slot = 0, Width = 1, TemplateId = smallTpl.Id, InternalName = smallTpl.InternalName, Tier = "Gold" }],
                Skills = [],
            };
            var ghostDay18HighHp = new PvpGhostPool.GhostBoard
            {
                BoardId = "locked_d18_hp90000_pyg",
                Day = 18,
                Hero = HeroNames.Pygmalien,
                Level = 18,
                HealthMax = 90000,
                Prestige = 10,
                Wins = 9,
                Losses = 8,
                UnlockedSlotsMask = 1023,
                PowerBucket = "Strong",
                Source = "real_firebazaar",
                IsCustomRule = false,
                PoolPartition = PvpGhostPool.StandardPartition,
                Items = [new PvpGhostPool.GhostItem { Slot = 0, Width = 1, TemplateId = smallTpl.Id, InternalName = smallTpl.InternalName, Tier = "Diamond" }],
                Skills = [],
            };

            AssertLockedGhostPersistsIntoCombat(ghostDay13LowHp, EHero.Mak);
            AssertLockedGhostPersistsIntoCombat(ghostDay18HighHp, EHero.Pygmalien);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 验收项 4（指南 3.3）：无尽爬塔 Day 16/20/30 同层真人不足 5 条时，底板全部来自 Day &gt;= 13 强盘（含 Day 16+ 强盘、
    /// 不截断在 &lt;= 15），TargetDay == day，且 SourceDay &gt;= TargetDay 时相对倍率恒为 1.0x 绝无双重放大。
    /// </summary>
    [Fact]
    public void EndlessTower_Day16Plus_DrawsFromLateDay13PlusStrongOrMeta_AndNoDoubleScalingWhenSourceGeTarget()
    {
        var repo = _fx.Repo;
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_ghost_endless_d16_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var items10 = BuildValidTestGhostItems(repo, full10Slots: true);
            var heroes = HeroNames.PlayableHeroes;
            int[] seedDays = [10, 11, 12, 13, 14, 15, 16, 18, 20];
            var lines = new List<string>();
            foreach (int day in seedDays)
            {
                for (int i = 0; i < 6; i++)
                {
                    lines.Add(JsonSerializer.Serialize(new
                    {
                        boardId = $"endless_src_d{day:D2}_{i}",
                        day,
                        hero = heroes[(day + i) % heroes.Length],
                        level = day,
                        healthMax = PvpGhostPool.GetExpectedMedianHealthForDay(day),
                        prestige = 12,
                        wins = 9,
                        losses = 3,
                        unlockedSlotsMask = 1023,
                        powerBucket = i % 2 == 0 ? "Strong" : "MetaBoss",
                        estimatedWinRate = 0.80,
                        source = "real_firebazaar",
                        items = items10,
                        skills = Array.Empty<object>(),
                    }));
                }
            }
            File.WriteAllLines(Path.Combine(tempDir, "ghost_pool_balanced.jsonl"), lines);

            var pool = PvpGhostPool.Load(tempDir);
            var endlessRules = CustomRunRuleSet.CreatePreset(EGameModePreset.PureOfficial, ESpecialModeId.EndlessTower);

            foreach (int targetDay in new[] { 16, 20, 30 })
            {
                var rng = new Random(7700 + targetDay * 53);
                var sourceDayHits = new Dictionary<int, int>();
                int sourceGeTargetCount = 0;

                for (int i = 0; i < 150; i++)
                {
                    var picked = pool.PickOpponent(
                        targetDay,
                        playerWins: 10,
                        playerLosses: 0,
                        rng,
                        repo,
                        includeCustomRuleGhosts: true,
                        poolPartition: "endless_tower");

                    Assert.Equal(targetDay, picked.Day);
                    Assert.Equal(targetDay, picked.EffectiveTargetDay);
                    Assert.True(picked.EffectiveSourceDay >= 13,
                        $"无尽爬塔 Day {targetDay} 底板必须来自 Day >= 13，实际 SourceDay={picked.EffectiveSourceDay} ({picked.BoardId})");

                    sourceDayHits[picked.EffectiveSourceDay] = sourceDayHits.GetValueOrDefault(picked.EffectiveSourceDay, 0) + 1;

                    var rel = EndlessTowerScaler.ComputeRelativeScaling(
                        picked.EffectiveSourceDay, picked.EffectiveTargetDay, endlessRules.EndlessMaxDay);
                    var mods = CombatModifiers.FromRulesAndDay(
                        endlessRules,
                        day: targetDay,
                        isBossRush: false,
                        isPve: false,
                        bossRushWave: 0,
                        isSymmetricHumanPvp: false,
                        endlessGhostSourceDay: picked.EffectiveSourceDay);

                    if (picked.EffectiveSourceDay >= picked.EffectiveTargetDay)
                    {
                        sourceGeTargetCount++;
                        Assert.Equal(1.0, rel.HealthMultiplier, 6);
                        Assert.Equal(1.0, rel.OffenseMultiplier, 6);
                        Assert.Equal(0.0, rel.CooldownReductionPct, 6);
                        Assert.Equal(1.0, mods.HealthMultiplierP2, 6);
                        Assert.Equal(1.0, mods.OffenseMultiplierP2, 6);
                        Assert.Equal(0.0, mods.CooldownReductionP2Pct, 6);
                    }
                    else
                    {
                        var fullTarget = EndlessTowerScaler.Compute(targetDay, endlessRules.EndlessMaxDay);
                        Assert.True(rel.HealthMultiplier > 1.0 && rel.HealthMultiplier < fullTarget.EnemyHealthMultiplier);
                        Assert.Equal(rel.HealthMultiplier, mods.HealthMultiplierP2, 4);
                    }
                }

                Assert.True(sourceDayHits.Keys.Any(d => d is >= 13 and <= 15),
                    $"无尽爬塔 Day {targetDay} 应包含 Day 13~15 底板");
                Assert.True(sourceDayHits.Keys.Any(d => d >= 16),
                    $"无尽爬塔 Day {targetDay} 不应截断在 <= 15，应命中 Day 16+ 强盘");
                if (targetDay == 16)
                {
                    Assert.True(sourceGeTargetCount > 0, "无尽爬塔 Day 16 应至少命中一次 SourceDay >= 16 的 1.0x 底板");
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 验收项 5（指南 3.3）：全量池冷启加载 &lt; 2s、纯磁盘偏移索引 + 有界 LRU、Day 16+ 平均 PickOpponent 耗时 &lt; 1ms，
    /// 且在现库 dist/data/ghost_pool_balanced.jsonl 上充分覆盖 Day 13/14/15 终局大池而非卡死 Day 15 单桶。
    /// </summary>
    [Fact]
    public void FullGhostPool_ColdLoadAndDay16PlusPickOpponent_MeetsPerformanceAndDay13PlusCoverage()
    {
        var repo = _fx.Repo;
        string dataDir = LocateDistDataDir();

        var swLoad = Stopwatch.StartNew();
        var pool = PvpGhostPool.Load(dataDir);
        swLoad.Stop();

        Assert.True(pool.Count >= 25000, $"全量池加载数量异常: {pool.Count}");
        Assert.Equal(pool.Count, pool.DiskIndexedCount);
        Assert.True(swLoad.ElapsedMilliseconds < 2000, $"全量池冷启加载超预算: {swLoad.ElapsedMilliseconds}ms >= 2000ms");

        var rng = new Random(20261208);
        int[] queryDays = [16, 17, 20, 25];

        // 预热 JIT 与文件句柄
        for (int w = 0; w < 5; w++)
        {
            _ = pool.PickOpponent(16, playerWins: 8, playerLosses: 4, rng, repo, includeCustomRuleGhosts: false, poolPartition: PvpGhostPool.StandardPartition);
        }

        const int sampleCount = 200;
        var dayHits = new Dictionary<int, int>();
        var swPickCold = Stopwatch.StartNew();
        for (int i = 0; i < sampleCount; i++)
        {
            int qDay = queryDays[i % queryDays.Length];
            var picked = pool.PickOpponent(
                qDay,
                playerWins: 8,
                playerLosses: 4,
                rng,
                repo,
                includeCustomRuleGhosts: false,
                poolPartition: PvpGhostPool.StandardPartition);

            Assert.True(picked.Day >= 13, $"真实全量库 Day {qDay} 误抽到 Day <= 12: {picked.BoardId} (Day={picked.Day})");
            dayHits[picked.Day] = dayHits.GetValueOrDefault(picked.Day, 0) + 1;
        }
        swPickCold.Stop();

        double coldAvgPickMs = swPickCold.Elapsed.TotalMilliseconds / sampleCount;
        Assert.True(coldAvgPickMs < 5.0, $"Day 16+ PickOpponent 含冷盘反序列化平均耗时超预算: {coldAvgPickMs:F3}ms >= 5.0ms");
        Assert.True(pool.CachedMaterializedCount <= pool.LruCapacity);
        Assert.True(dayHits.GetValueOrDefault(13, 0) > 0, "真实全量库 Day 16+ 应覆盖 Day 13 盘面");
        Assert.True(dayHits.GetValueOrDefault(14, 0) > 0, "真实全量库 Day 16+ 应覆盖 Day 14 盘面");
        Assert.True(dayHits.GetValueOrDefault(15, 0) > 0, "真实全量库 Day 16+ 应覆盖 Day 15 盘面");

        // 同种子热缓存复抽：验证 LRU 命中且常规 Day 16+ PickOpponent 耗时稳定 < 1ms
        long hitsBeforeWarm = pool.LruHitCount;
        var warmRng = new Random(20261208);
        for (int w = 0; w < 5; w++)
        {
            _ = pool.PickOpponent(16, playerWins: 8, playerLosses: 4, warmRng, repo, includeCustomRuleGhosts: false, poolPartition: PvpGhostPool.StandardPartition);
        }
        var swPickWarm = Stopwatch.StartNew();
        for (int i = 0; i < sampleCount; i++)
        {
            int qDay = queryDays[i % queryDays.Length];
            var picked = pool.PickOpponent(
                qDay,
                playerWins: 8,
                playerLosses: 4,
                warmRng,
                repo,
                includeCustomRuleGhosts: false,
                poolPartition: PvpGhostPool.StandardPartition);
            Assert.True(picked.Day >= 13);
        }
        swPickWarm.Stop();

        double warmAvgPickMs = swPickWarm.Elapsed.TotalMilliseconds / sampleCount;
        Assert.True(pool.LruHitCount > hitsBeforeWarm, "复抽应命中热点 LRU 缓存");
        Assert.True(warmAvgPickMs < 1.0, $"Day 16+ PickOpponent 热路径平均耗时超预算: {warmAvgPickMs:F3}ms >= 1.0ms");
    }
}
