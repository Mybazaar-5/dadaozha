using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 需求 6（全英雄升级/里程碑对齐 LU-01 ~ LU-05）专项回归测试：
/// - LU-01：厨师 Jules 第 2 次 Chef Brolin (Level Up) 从 Lv9(DB Id=8) 迁至 Lv8(DB Id=7)，且 Lv8 实跑可稳定开出新冰火位；
/// - LU-02：猎人 Karnok Lv3 补齐 Bronze item / Bronze Loot (Level Up)；
/// - LU-03：斯黛拉 Stelle 在暴击训练师 Vermir (Level Up) 补齐英雄资格（覆盖 Lv8/11/14/17/20+）；
/// - LU-04：双龙 Hero8 4 张同名 Add a Random Note (Level Up) 变体同屏互斥（Lv15 不双出）且权重归一；
/// - LU-05：非 Jules 英雄 Inspired by Jules: Stove/Cooler 满槽/相邻受限棋盘不误发，空槽正常发放且不破坏音符覆盖语义。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class HeroLevelUpParityTests
{
    private const string ChefBrolinLevelUpId = "7a4f9be7-9132-45a2-9885-6f2ce40a59be";
    private const string ChefBrolinLevelUp2Id = "9c832828-fbc9-4b89-841b-2c2247bdc3a6";
    private const string BronzeItemLevelUpId = "1453be13-1d81-45ea-82a5-7d1ef35ec78b";
    private const string BronzeLootLevelUpId = "146907bc-135e-4d54-bf13-f530605ee673";
    private const string VermirLevelUpId = "922b9031-c859-479c-95c4-18234a366c63";
    private const string InspiredByJulesStoveId = "74d5ddf6-3654-45e7-8859-483bd8c84ff7";
    private const string InspiredByJulesCoolerId = "52456039-5450-40e5-bc72-1d2591932549";
    private const string StoveSocketEffectId = "c017c0dd-af3c-47e0-b510-3661d9dcd7f2";
    private const string CoolerSocketEffectId = "d5515ae3-b98d-4272-8add-82f441969ffe";

    private static readonly HashSet<string> Hero8RandomNoteIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "89a23d96-b41c-462b-8513-0ef7a0d666a3",
        "c9a6b5ee-fb0e-42fb-9613-41ae3c75b940",
        "76f14255-0093-44b4-b8f3-e295460c8ef4",
        "6068cb90-fbbb-4000-beaa-561084a5222a",
    };

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    [Fact]
    public void LU01_JulesLv8_AlwaysOffersChefBrolin_AndLv9NoLongerDuplicatesIt_OnBothLoadPaths()
    {
        var tables = new[]
        {
            ("FromRepository", Fx.LevelUps),
            ("Load(dbPath)", LevelUpTable.Load(Fx.DbPath)),
        };

        foreach (var (label, table) in tables)
        {
            // Lv3 (DB Id=2) 保持必出 Chef Brolin
            var julesLv3 = new PlayerState("p", "Jules", HeroNames.Jules, 500, 20, 10, 8) { Level = 3, Day = 2 };
            var ctxLv3 = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, julesLv3, julesLv3, new Random(101));
            var lv3 = table.RollRewards(3, ctxLv3, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
            Assert.Contains(ChefBrolinLevelUpId, lv3, StringComparer.OrdinalIgnoreCase);

            // Lv8 (DB Id=7) 必出 S21 Chef Brolin (Level Up 2) (9c832828) 且总计 4 项（Orlin + 2 技能训练师 + Chef Brolin 2）
            for (int seed = 1; seed <= 12; seed++)
            {
                var julesLv8 = new PlayerState("p", "Jules", HeroNames.Jules, 1800, 20, 10, 10) { Level = 8, Day = 6 };
                var ctxLv8 = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, julesLv8, julesLv8, new Random(200 + seed));
                Assert.True(table.IsStandardMultiChoiceLevel(8, ctxLv8), $"{label}: Jules Lv8 应为标准多选层");
                var lv8 = table.RollRewards(8, ctxLv8, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
                Assert.Equal(4, lv8.Count);
                Assert.Contains(ChefBrolinLevelUp2Id, lv8, StringComparer.OrdinalIgnoreCase);
            }

            // Lv9 (DB Id=8) 不再重复出现 Chef Brolin (Level Up / Level Up 2)
            for (int seed = 1; seed <= 12; seed++)
            {
                var julesLv9 = new PlayerState("p", "Jules", HeroNames.Jules, 2300, 20, 10, 10) { Level = 9, Day = 7 };
                var ctxLv9 = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, julesLv9, julesLv9, new Random(300 + seed));
                var lv9 = table.RollRewards(9, ctxLv9, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
                Assert.DoesNotContain(ChefBrolinLevelUpId, lv9, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(ChefBrolinLevelUp2Id, lv9, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(3, lv9.Count);
            }

            // 其他 7 英雄 Lv8 不会刷出 Jules 专属的 Chef Brolin
            foreach (string otherHero in HeroNames.PlayableHeroes.Where(h => !string.Equals(h, HeroNames.Jules, StringComparison.OrdinalIgnoreCase)))
            {
                var p = new PlayerState("p", otherHero, otherHero, 1800, 20, 10, 10) { Level = 8, Day = 6 };
                var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, p, p, new Random(404));
                var lv8 = table.RollRewards(8, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
                Assert.DoesNotContain(ChefBrolinLevelUpId, lv8, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(ChefBrolinLevelUp2Id, lv8, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void LU01_JulesLv8_RunEngine_SelectChefBrolin_SpawnsNewIsolatedSocketEffectEvenWithExistingSockets()
    {
        var run = new RunState
        {
            RunId = "lu01_jules_lv8_run",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Jules,
            RngSeed = 7788,
        };
        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts);
        engine.StartRun();

        int initialSocketCount = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect);
        Assert.Equal(1, initialSocketCount);

        // 直接升级至 Lv8（解锁全 10 格），再消费至 Lv8 升级奖励界面
        int needLevels = 7; // Lv1 -> Lv8
        int xpToLv8 = Fx.Mode.ExperiencePerLevel * needLevels;
        Assert.Null(engine.Handle(new CheatCommand { Args = ["exp", xpToLv8.ToString()] }).Error);
        Assert.Equal(8, run.PlayerAttributes[EPlayerAttributeType.Level]);
        Assert.Equal((ushort)0b11_1111_1111, run.UnlockedSlots);

        // 先通过 Lv2..Lv7（含 Lv3 点选 Chef Brolin 开出第 2 个冰火位）推进到 Lv8 升级界面
        int lv3SocketsAfter = initialSocketCount;
        bool sawLv8Brolin = false;
        int guard = 0;
        while (guard++ < 30)
        {
            if (run.State == ERunState.Choice)
            {
                // 切商店/离开或选首个遭遇以触发 PendingLevelUp，若仍在 Choice 且有待消费升级可直接借助退出/任意步骤触发
                string firstChoice = run.SelectionSet.First();
                var sel = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(firstChoice) });
                Assert.Null(sel.Error);
                if (run.State is ERunState.Encounter or ERunState.Pedestal)
                {
                    var ex = engine.Handle(new ExitCurrentStateCommand());
                    if (ex.Error != null && run.SelectionSet.Count > 0)
                        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) }).Error);
                }
                continue;
            }

            if (run.State == ERunState.LevelUp)
            {
                var brolin = run.SelectionSet
                    .Select(id => run.Cards[id])
                    .FirstOrDefault(c =>
                        c.TemplateId == Guid.Parse(ChefBrolinLevelUpId) ||
                        c.TemplateId == Guid.Parse(ChefBrolinLevelUp2Id));

                if (brolin != null)
                {
                    int socketsBeforePick = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect);
                    bool isSecondBrolin = socketsBeforePick >= 2;
                    Assert.Equal(Guid.Parse(isSecondBrolin ? ChefBrolinLevelUp2Id : ChefBrolinLevelUpId), brolin.TemplateId);

                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(brolin.InstanceId) }).Error);
                    Assert.Equal(ERunState.Encounter, run.State);
                    Assert.NotEmpty(run.SelectionSet);

                    string stepId = run.SelectionSet.First();
                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepId) }).Error);

                    int socketsAfterPick = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect);
                    // G-06b（#5565）：官服现行与 S21 规则下，Jules Lv3 第一次 Chef Brolin 添 1 炉，Lv8 第二次添 2 炉（总计 4 个槽位）
                    int expectedDelta = isSecondBrolin ? 2 : 1;
                    Assert.Equal(socketsBeforePick + expectedDelta, socketsAfterPick);

                    if (!isSecondBrolin)
                    {
                        lv3SocketsAfter = socketsAfterPick;
                    }
                    else
                    {
                        sawLv8Brolin = true;
                        break;
                    }
                    continue;
                }

                // 其他等级跳过即可快速消费完 PendingLevelUps
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
                continue;
            }

            if (run.State is ERunState.Encounter or ERunState.Loot or ERunState.Pedestal)
            {
                var ex = engine.Handle(new ExitCurrentStateCommand());
                if (ex.Error != null && run.SelectionSet.Count > 0)
                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) }).Error);
            }
        }

        Assert.Equal(2, lv3SocketsAfter);
        Assert.True(sawLv8Brolin, "Jules 在 Lv8 应出现第 2 次 Chef Brolin (Level Up) 并成功新增 2 个冰火槽位（总计 4 槽）");

        // 校验全部 4 个冰火位位于不同已解锁槽位且互不相邻
        var slots = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect && c.Socket.HasValue)
            .Select(c => (int)c.Socket!.Value)
            .OrderBy(s => s)
            .ToList();
        Assert.Equal(4, slots.Count);
        Assert.Equal(4, slots.Distinct().Count());
        for (int i = 1; i < slots.Count; i++)
        {
            Assert.True(slots[i] - slots[i - 1] >= 2, $"冰火位应互不相邻，实际槽位: [{string.Join(",", slots)}]");
        }
    }

    [Fact]
    public void LU02_KarnokLv3_ReceivesBronzeItemAndBronzeLoot_WithIdempotentHeroTags()
    {
        var bronzeItem = Fx.Repo.GetCard(BronzeItemLevelUpId);
        var bronzeLoot = Fx.Repo.GetCard(BronzeLootLevelUpId);
        Assert.NotNull(bronzeItem);
        Assert.NotNull(bronzeLoot);
        Assert.Equal(1, bronzeItem!.Heroes.Count(h => string.Equals(h, HeroNames.Karnok, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, bronzeLoot!.Heroes.Count(h => string.Equals(h, HeroNames.Karnok, StringComparison.OrdinalIgnoreCase)));

        for (int seed = 1; seed <= 10; seed++)
        {
            var karnokLv3 = new PlayerState("p", "Karnok", HeroNames.Karnok, 500, 20, 10, 8) { Level = 3, Day = 2 };
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, karnokLv3, karnokLv3, new Random(500 + seed));
            Assert.True(Fx.LevelUps.IsStandardMultiChoiceLevel(3, ctx));
            var rewards = Fx.LevelUps.RollRewards(3, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
            Assert.Equal(4, rewards.Count);
            Assert.Contains(BronzeItemLevelUpId, rewards, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(BronzeLootLevelUpId, rewards, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void LU03_Stelle_EligibleForVermirAcrossAllTrainerLevels()
    {
        var vermir = Fx.Repo.GetCard(VermirLevelUpId);
        Assert.NotNull(vermir);
        Assert.Equal(1, vermir!.Heroes.Count(h => string.Equals(h, HeroNames.Stelle, StringComparison.OrdinalIgnoreCase)));

        int[] trainerTargetLevels = [8, 11, 14, 17, 20, 23, 26, 29];
        foreach (int targetLvl in trainerTargetLevels)
        {
            bool sawVermir = false;
            for (int seed = 0; seed < 80 && !sawVermir; seed++)
            {
                var stelle = new PlayerState("p", "Stelle", HeroNames.Stelle, 2000, 20, 10, 10) { Level = targetLvl, Day = 8 };
                var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, stelle, stelle, new Random(6000 + targetLvl * 100 + seed));
                var rewards = Fx.LevelUps.RollRewards(targetLvl, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
                if (rewards.Contains(VermirLevelUpId, StringComparer.OrdinalIgnoreCase))
                    sawVermir = true;
            }
            Assert.True(sawVermir, $"Stelle 在 TargetLv={targetLvl} 应可刷出 Vermir (Level Up)");
        }
    }

    [Fact]
    public void LU04_Hero8_RandomNoteVariants_NeverDuplicateOnSameScreen_AndWeightNormalized()
    {
        // 1. Lv15 (DB Id=14, G5 lim=2)：200 次随机抽样中，同屏绝不允许出现 2 张 Add a Random Note 变体
        for (int seed = 0; seed < 200; seed++)
        {
            var hero8Lv15 = new PlayerState("p", "Hero8", HeroNames.Hero8, 5000, 20, 10, 10) { Level = 15, Day = 10 };
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, hero8Lv15, hero8Lv15, new Random(15000 + seed));
            var rewards = Fx.LevelUps.RollRewards(15, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
            Assert.Equal(4, rewards.Count);
            int noteCount = rewards.Count(id => Hero8RandomNoteIds.Contains(id));
            Assert.True(noteCount <= 1, $"Hero8 Lv15 同屏最多出现 1 张随机音符卡，seed={seed} 实际={noteCount}");
        }

        // 2. Lv6 (DB Id=5)：G0/G1 与 7 张白银物品包共享宝箱 ArtKey，经 ArtKey 多样性筛选后剩余 5 张金币类步骤 + 1 组归一后的随机音符族 = 6 桶，
        // 理论命中率精确为 1/6 (≈16.7%)，远低于旧版 4 变体未归一时的 4/9 (≈44.4%)。
        int noteHits = 0;
        const int trials = 600;
        for (int seed = 0; seed < trials; seed++)
        {
            var hero8Lv6 = new PlayerState("p", "Hero8", HeroNames.Hero8, 1200, 20, 10, 10) { Level = 6, Day = 4 };
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, hero8Lv6, hero8Lv6, new Random(26000 + seed));
            var rewards = Fx.LevelUps.RollRewards(6, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
            if (rewards.Any(id => Hero8RandomNoteIds.Contains(id)))
                noteHits++;
        }
        double hitRate = (double)noteHits / trials;
        Assert.InRange(hitRate, 0.10, 0.24);

        // 3. Lv3 (DB Id=2, G5 仅含 4 张变体)：100% 稳定产出随机音符且 4 种起始音变体均可轮换出现
        var seenLv3Variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int seed = 0; seed < 80; seed++)
        {
            var hero8Lv3 = new PlayerState("p", "Hero8", HeroNames.Hero8, 500, 20, 10, 8) { Level = 3, Day = 2 };
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, hero8Lv3, hero8Lv3, new Random(33000 + seed));
            var rewards = Fx.LevelUps.RollRewards(3, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
            Assert.Single(rewards);
            Assert.Contains(rewards[0], Hero8RandomNoteIds);
            seenLv3Variants.Add(rewards[0]);
        }
        Assert.Equal(4, seenLv3Variants.Count);
    }

    [Fact]
    public void LU05_NonJules_InspiredByJules_BlockedWhenFullOrAdjacentConstrained_AndAllowedWhenIsolatedSlotExists()
    {
        var stoveTpl = Fx.Repo.GetCard(StoveSocketEffectId);
        var coolerTpl = Fx.Repo.GetCard(CoolerSocketEffectId);
        Assert.NotNull(stoveTpl);
        Assert.NotNull(coolerTpl);

        var heatedRefItem = Fx.Repo.AllItems.FirstOrDefault(c =>
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            c.HiddenTags.Contains("HeatedReference", StringComparer.OrdinalIgnoreCase));
        var chilledRefItem = Fx.Repo.AllItems.FirstOrDefault(c =>
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            c.HiddenTags.Contains("ChilledReference", StringComparer.OrdinalIgnoreCase));
        Assert.NotNull(heatedRefItem);
        Assert.NotNull(chilledRefItem);

        // 1. SocketPlacementHelper 直接边界验证（4 格已解锁：3,4,5,6）
        var p4 = new PlayerState("p", "Vanessa", HeroNames.Vanessa, 300, 20, 10, unlockedHandSlots: 4);
        Assert.True(SocketPlacementHelper.CanPlaceNonNoteSocketEffect(p4, 1, avoidAdjacent: true, strictIsolated: true));

        // 仅槽 3 放 Stove -> 槽 5/6 仍为孤立空槽
        p4.SocketEffects.Add(new CardInstance(stoveTpl!, CardTier.Diamond, null, "se_3") { StartSlot = 3 });
        Assert.True(SocketPlacementHelper.CanPlaceNonNoteSocketEffect(p4, 1, avoidAdjacent: true, strictIsolated: true));

        // 槽 3 放 Stove + 槽 5 放 Cooler -> 剩余空槽 4 与 6 全部相邻，无孤立空槽！
        p4.SocketEffects.Add(new CardInstance(coolerTpl!, CardTier.Diamond, null, "se_5") { StartSlot = 5 });
        Assert.False(SocketPlacementHelper.CanPlaceNonNoteSocketEffect(p4, 1, avoidAdjacent: true, strictIsolated: true));
        // 但音符仍可覆盖非音符插座，不能误伤 Hero8 音符放置逻辑
        Assert.True(SocketPlacementHelper.CanPlaceAnyMusicNote(p4));

        // 全部 4 个已解锁槽填满 Stove/Cooler -> 无空槽
        p4.SocketEffects.Add(new CardInstance(stoveTpl!, CardTier.Diamond, null, "se_4") { StartSlot = 4 });
        p4.SocketEffects.Add(new CardInstance(coolerTpl!, CardTier.Diamond, null, "se_6") { StartSlot = 6 });
        Assert.False(SocketPlacementHelper.CanPlaceNonNoteSocketEffect(p4, 1, avoidAdjacent: true, strictIsolated: true));
        Assert.False(SocketPlacementHelper.CanPlaceNonNoteSocketEffect(p4, 1, avoidAdjacent: false, strictIsolated: false));
        Assert.True(SocketPlacementHelper.CanPlaceAnyMusicNote(p4));

        // 2. LevelUpTable 端到端验证：Vanessa 携带 HeatedReference + ChilledReference 物品
        static PlayerState BuildVanessaWithTempItems(CardTemplate heated, CardTemplate chilled, int[] existingSocketSlots, CardTemplate socketTpl)
        {
            var p = new PlayerState("p", "Vanessa", HeroNames.Vanessa, 500, 20, 10, unlockedHandSlots: 4) { Level = 2, Day = 1 };
            Assert.True(p.Hand.TryAddAuto(new CardInstance(heated, heated.DefaultTier, null, "it_heat")));
            Assert.True(p.Hand.TryAddAuto(new CardInstance(chilled, chilled.DefaultTier, null, "it_chill")));
            for (int i = 0; i < existingSocketSlots.Length; i++)
            {
                p.SocketEffects.Add(new CardInstance(socketTpl, CardTier.Diamond, null, $"se_{i}") { StartSlot = existingSocketSlots[i] });
            }
            return p;
        }

        // 2a. 空槽位时，Lv2 正常出现 Inspired by Jules: Stove 与 Cooler
        var openPlayer = BuildVanessaWithTempItems(heatedRefItem!, chilledRefItem!, [], stoveTpl!);
        bool sawStoveOpen = false;
        bool sawCoolerOpen = false;
        for (int seed = 0; seed < 30; seed++)
        {
            var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, openPlayer, openPlayer, new Random(40000 + seed));
            var rewards = Fx.LevelUps.RollRewards(2, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
            if (rewards.Contains(InspiredByJulesStoveId, StringComparer.OrdinalIgnoreCase)) sawStoveOpen = true;
            if (rewards.Contains(InspiredByJulesCoolerId, StringComparer.OrdinalIgnoreCase)) sawCoolerOpen = true;
        }
        Assert.True(sawStoveOpen, "存在孤立空槽时，Vanessa 应正常刷出 Inspired by Jules: Stove");
        Assert.True(sawCoolerOpen, "存在孤立空槽时，Vanessa 应正常刷出 Inspired by Jules: Cooler");

        // 2b. 相邻受限（槽 3/5 已占）与满槽（槽 3/4/5/6 已占）时，绝不误发 Inspired by Jules: Stove/Cooler
        foreach (var blockedSlots in new[] { new[] { 3, 5 }, new[] { 3, 4, 5, 6 } })
        {
            var blockedPlayer = BuildVanessaWithTempItems(heatedRefItem!, chilledRefItem!, blockedSlots, stoveTpl!);
            for (int seed = 0; seed < 40; seed++)
            {
                var ctx = new RuleExecutionContext(Fx.Repo, RuleScope.OutOfCombat, blockedPlayer, blockedPlayer, new Random(41000 + seed));
                var rewards = Fx.LevelUps.RollRewards(2, ctx, id => Fx.Pool.IsPlayerSpawnableId(id, allowGuidOnly: true));
                Assert.DoesNotContain(InspiredByJulesStoveId, rewards, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(InspiredByJulesCoolerId, rewards, StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
