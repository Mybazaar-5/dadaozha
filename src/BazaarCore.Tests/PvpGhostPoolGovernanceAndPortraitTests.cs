using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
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
}
