using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// v16.7 群友反馈服务端机制与遭遇池专项回归测试：
///   1. 背包物品串入糖果机/事件选项（WireProtocolReconciler W5/W5b/W5c + 快照溢出防护 + 糖果机全链路）；
///   2. 马克技能导师 Zosima 与全英雄 8 位升级技能导师刷新必出 3 槽（TSpawnFilterUpgrade 避重与回退）；
///   3. 无尽 Day 25 野怪三选一跨品阶不重复 + B082 八臂达维 + B079 无尽后期扩池 + Day 15 不刷 B1&amp;B2 + 基座持有资格过滤；
///   4. B109 拆卸场（旧版卖物掉战利品 + 新版 Extract Loot 转化背包 + v16.5 RandomTags 缺失 Loot 标签旧档自愈）；
///   5. #2651-A 海克斯末次免费刷新下发 RerollsRemaining=0u（防原版 RerollButton 误把 null 当无限次）与视觉版本递增；
///   6. #2649 活跃对局摘要 Victories/Defeats 权威同步。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class GroupFeedbackV167ServerTests
{
    private const string BinocularsId = "c6433adf-cebc-4b6a-9172-3d7b36f6b428";
    private const string GumballMachineEventId = "af395a8a-f327-4ebf-96a3-58f6016976b7";
    private const string ZosimaLevelUpId = "054e937d-553e-41a5-951b-62550f870f93";
    private const string GrandmasterId = "12fb92f0-b76c-4493-85eb-47a6d18bdf5f";
    private const string EightArmDavvyId = "96349563-bfb5-46ef-8dff-dbf1ff0d4196";
    private const string SalvageYardEncounterId = "a79a4688-752d-4b4f-90b3-c92b3a4d1a92";
    private const string ExtractLootStepId = "ee9e54e4-dc74-46df-95a6-a2e9b83e7116";
    private const string CindersLootId = "d45bb1dd-5342-4c69-b7fe-f56d3fac7d1f";
    private const string PopSnappersId = "13f852ba-1d3d-4c1a-b6db-79072e0b19d0";

    private static readonly (EHero Hero, string EncounterId, string Name)[] HeroLevelUpTrainers =
    [
        (EHero.Mak, ZosimaLevelUpId, "Zosima (Level Up)"),
        (EHero.Pygmalien, "35e74c18-1bd6-4c91-ab21-2fd64adf6cc6", "Mr. Tuskari (Level Up)"),
        (EHero.Vanessa, "845d2051-cca0-4533-947a-aa290f364e0a", "Old Zane (Level Up)"),
        (EHero.Dooley, "77cd5ccd-be81-49fb-a697-58da76571c0a", "Cymon (Level Up)"),
        (EHero.Stelle, "3e0f0266-e92b-4a9a-b0b8-dba816e51647", "Uncle Odi (Level Up)"),
        (EHero.Jules, "c4e01347-bcbc-e164-c848-544774f80599", "Nonna (Level Up)"),
        (EHero.Karnok, "de175e34-df34-4581-a13a-46767e1c7c6b", "Kelsa (Level Up)"),
        (EHero.Hero8, "386dd351-d08e-49a5-9a38-52c4e73d45b2", "Mama Bear (Level Up)"),
    ];

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero = EHero.Pygmalien,
        uint day = 8,
        uint hour = 2,
        int gold = 200,
        int seed = 20261213,
        CustomRunRuleSet? customRules = null)
    {
        var run = new RunState
        {
            RunId = "gf167_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
            MasterSeed = seed,
        };
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 800);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 800);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, (int)Math.Max(1, day));

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        int slot)
    {
        var coreTpl = Repo.Value.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var poolTpl = Pool.Value.Get(templateId);
        var coreTier = tier switch
        {
            ETier.Bronze => CardTier.Bronze,
            ETier.Silver => CardTier.Silver,
            ETier.Gold => CardTier.Gold,
            ETier.Diamond => CardTier.Diamond,
            _ => CardTier.Legendary,
        };
        string instId = $"itm_gf_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, coreTier, enchantment: null, instanceId: instId);
        run.MetadataOverrides?.ApplyToCard(ci);
        var size = ci.EffectiveSize switch
        {
            CardSize.Small => ECardSize.Small,
            CardSize.Medium => ECardSize.Medium,
            _ => ECardSize.Large,
        };
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(ci, slot), $"无法在 {section}[{slot}] 放置 {templateId} ({size})");

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = size,
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)ci.StartSlot,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry AddOwnedSkill(RunState run, string templateId, ETier tier)
    {
        var coreTpl = Repo.Value.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var poolTpl = Pool.Value.Get(templateId);
        var coreTier = tier switch
        {
            ETier.Bronze => CardTier.Bronze,
            ETier.Silver => CardTier.Silver,
            ETier.Gold => CardTier.Gold,
            ETier.Diamond => CardTier.Diamond,
            _ => CardTier.Legendary,
        };
        string instId = $"skl_gf_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, coreTier, enchantment: null, instanceId: instId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = null,
            Socket = null,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    private static void EnterEncounter(RunState run, RunEngine engine, string encounterId)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_gf_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(encounterId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, Pool.Value.Get(encounterId), Repo.Value.GetCard(encounterId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(res.Error);
        Assert.Equal(ERunState.Encounter, run.State);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 1：背包物品变成糖果机/事件选项（Layer 2 W5/W5b/W5c + 反序列化防漏）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task1_WireReconciler_W5_AlwaysEmitsDisposedForRemovedUnownedCards_EvenWithStateTransition()
    {
        var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 22);
        run.State = ERunState.Choice;
        string oldShopItemId = "itm_old_unowned_1";
        run.Cards[oldShopItemId] = new RunState.CardEntry
        {
            InstanceId = oldShopItemId,
            TemplateId = Guid.Parse(BinocularsId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = null,
        };
        run.SelectionSet.Add(oldShopItemId);

        var before = WireProtocolReconciler.WireFrameSnapshot.Capture(run);

        // 模拟切入糖果机遭遇时旧无主卡从 run.Cards 移除、但业务侧漏发该卡的 CardDisposed，同时带有 StateTransitioned
        run.Cards.Remove(oldShopItemId);
        run.SelectionSet.Clear();
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = GumballMachineEventId;
        var outcome = new RunEngine.Outcome();
        outcome.Events.Add(new GameSimEventStateTransitioned(ERunState.Encounter, GumballMachineEventId));

        WireProtocolReconciler.ReconcileCommandExit(
            run,
            outcome,
            in before,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);

        Assert.Contains(
            outcome.Events.OfType<GameSimEventCardDisposed>(),
            e => e.InstanceId == oldShopItemId && e.Reason == ECardDisposalReason.Cleared);
    }

    [Fact]
    public void Task1_WireReconciler_W5b_W5c_PurgesOwnedFromSelectionSet_RepairsNullSocketItem_AndTriggersTailSync()
    {
        var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 22);
        var binoc = AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Stash, slot: 2);

        // 构造极端失步：归属玩家的望远镜被错误塞入 SelectionSet 且 Socket/Section 被清空，同时场上还滞留 1 张孤儿无主卡
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = GumballMachineEventId;
        binoc.Socket = null;
        binoc.Section = null;
        run.SelectionSet.Add(binoc.InstanceId);

        string orphanId = "itm_orphan_ghost_1";
        run.Cards[orphanId] = new RunState.CardEntry
        {
            InstanceId = orphanId,
            TemplateId = Guid.Parse(PopSnappersId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = null,
        };

        var before = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        var outcome = new RunEngine.Outcome();

        WireProtocolReconciler.ReconcileCommandExit(
            run,
            outcome,
            in before,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);

        // W5b：SelectionSet 绝不能包含归属玩家的望远镜；孤儿无主卡被驱逐并补发 CardDisposed
        Assert.DoesNotContain(binoc.InstanceId, run.SelectionSet);
        Assert.False(run.Cards.ContainsKey(orphanId));
        Assert.Contains(outcome.Events.OfType<GameSimEventCardDisposed>(), e => e.InstanceId == orphanId);

        // W5c：望远镜按 StashGrid 真值自动修复回 Stash[2]，且强制尾部 GameStateSync 强对齐客户端
        Assert.Equal(ECombatantId.Player, binoc.Owner);
        Assert.Equal(EInventorySection.Stash, binoc.Section);
        Assert.Equal(EContainerSocketId.Socket_2, binoc.Socket);
        Assert.True(outcome.AppendStateSyncAtTail);
    }

    [Fact]
    public void Task1_SnapshotDeserialize_OverflowOwnedItem_EvictedInsteadOfNullSocketGhost()
    {
        var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 22);
        // 填满手牌 10 格与背包 10 格（各 10 件 1 格小件）
        for (int s = 0; s < 10; s++)
        {
            AddOwnedItem(run, PopSnappersId, ETier.Bronze, EInventorySection.Hand, s);
            AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Stash, s);
        }

        // 注入第 21 件无槽位溢出物品进入快照，模拟脏历史档
        string overflowId = "itm_overflow_ghost";
        var overflowTpl = Repo.Value.GetCard(BinocularsId)!;
        var overflowEntry = new RunState.CardEntry
        {
            InstanceId = overflowId,
            TemplateId = Guid.Parse(BinocularsId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            Section = null,
            Socket = null,
            CoreCard = new CardInstance(overflowTpl, CardTier.Diamond, null, overflowId),
        };
        run.Cards[overflowId] = overflowEntry;

        string json = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var restored = RunSnapshotSerializer.Deserialize(json, Repo.Value);

        // 溢出无法落格的物品必须被驱逐折现，绝不以 Socket==null / Section==null 的幽灵态留存在 Cards 中
        var restoredOwnedItems = restored.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            .ToList();
        Assert.False(restored.Cards.ContainsKey(overflowId));
        Assert.Equal(20, restoredOwnedItems.Count);
        foreach (var card in restoredOwnedItems)
        {
            Assert.NotNull(card.Section);
            Assert.NotNull(card.Socket);
        }
    }

    [Fact]
    public void Task1_GumballMachine_WithStashItems_KeepsSelectionPureAndStashOwned()
    {
        var (run, engine) = CreateRun(hero: EHero.Pygmalien, day: 22, gold: 100);
        var binoc = AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Stash, slot: 0);

        EnterEncounter(run, engine, GumballMachineEventId);

        Assert.NotEmpty(run.SelectionSet);
        Assert.DoesNotContain(binoc.InstanceId, run.SelectionSet);
        foreach (string selId in run.SelectionSet)
        {
            var cand = run.Cards[selId];
            Assert.Null(cand.Owner);
            Assert.Equal(ECardType.EncounterStep, cand.Type);
        }
        Assert.Equal(ECombatantId.Player, binoc.Owner);
        Assert.Equal(EInventorySection.Stash, binoc.Section);
        Assert.Equal(EContainerSocketId.Socket_0, binoc.Socket);

        // 选择第一个糖果机步骤（买 1 颗或 5 颗糖果）后，背包望远镜依然完好且上方货架纯净无归属物品
        string firstStepId = run.SelectionSet[0];
        var pickRes = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(firstStepId) });
        Assert.Null(pickRes.Error);
        Assert.Equal(ECombatantId.Player, run.Cards[binoc.InstanceId].Owner);
        Assert.Equal(EInventorySection.Stash, run.Cards[binoc.InstanceId].Section);
        Assert.Equal(EContainerSocketId.Socket_0, run.Cards[binoc.InstanceId].Socket);
        Assert.DoesNotContain(binoc.InstanceId, run.SelectionSet);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 2：马克技能导师 Zosima 与全英雄 8 位升级技能导师刷新必出 3 槽
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task2_ZosimaLevelUp_RerollAlwaysDealsThreeDistinctSkills_EvenWithOwnedSkills()
    {
        var makSkills = Repo.Value.CardsById.Values
            .Where(c =>
                string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase) &&
                c.Heroes.Contains("Mak", StringComparer.OrdinalIgnoreCase) &&
                Pool.Value.IsAssetValid(c.Id))
            .Take(6)
            .ToList();
        Assert.True(makSkills.Count >= 4);

        for (int seed = 100; seed < 110; seed++)
        {
            var (run, engine) = CreateRun(hero: EHero.Mak, day: 8, gold: 100, seed: seed);
            // 预先拥有 4 枚低/中阶可升级的马克技能，稳定命中 Zosima 的 TSpawnFilterUpgrade 概率分支
            AddOwnedSkill(run, makSkills[0].Id, ETier.Bronze);
            AddOwnedSkill(run, makSkills[1].Id, ETier.Silver);
            AddOwnedSkill(run, makSkills[2].Id, ETier.Bronze);
            AddOwnedSkill(run, makSkills[3].Id, ETier.Silver);

            EnterEncounter(run, engine, ZosimaLevelUpId);
            Assert.Equal(3, run.SelectionSet.Count);
            var round1Ids = run.SelectionSet.Select(id => run.Cards[id].TemplateId).ToList();
            Assert.Equal(3, round1Ids.Distinct().Count());
            Assert.All(run.SelectionSet, id => Assert.Equal(ECardType.Skill, run.Cards[id].Type));

            // 若导师允许刷新，点击刷新后必须依然补满 3 个不重复技能（修复只刷出 1 个金技能的 Bug）
            if (run.RerollsRemaining == 0)
            {
                run.ConfigureRerollWindow(cost: 0, remaining: 1, canSelectMultiple: false, selectionIsFree: true, canExit: false);
            }
            var rerollRes = engine.Handle(new RerollCommand());
            Assert.Null(rerollRes.Error);
            Assert.Equal(3, run.SelectionSet.Count);
            var round2Ids = run.SelectionSet.Select(id => run.Cards[id].TemplateId).ToList();
            Assert.Equal(3, round2Ids.Distinct().Count());
            Assert.All(run.SelectionSet, id => Assert.Equal(ECardType.Skill, run.Cards[id].Type));
        }
    }

    [Fact]
    public void Task2_AllHeroLevelUpSkillTrainers_InitialAndRerollDealThreeDistinctSkills()
    {
        foreach (var (hero, encounterId, name) in HeroLevelUpTrainers)
        {
            string heroName = hero.ToString();
            var heroSkills = Repo.Value.CardsById.Values
                .Where(c =>
                    string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase) &&
                    c.Heroes.Contains(heroName, StringComparer.OrdinalIgnoreCase) &&
                    Pool.Value.IsAssetValid(c.Id))
                .Take(3)
                .ToList();

            var (run, engine) = CreateRun(hero: hero, day: 8, gold: 100, seed: 20261213 + (int)hero);
            foreach (var sk in heroSkills)
            {
                AddOwnedSkill(run, sk.Id, ETier.Bronze);
            }

            EnterEncounter(run, engine, encounterId);
            Assert.True(run.SelectionSet.Count == 3, $"{name} ({hero}) 首次发牌期望 3 枚技能，实际 {run.SelectionSet.Count}");
            Assert.Equal(3, run.SelectionSet.Select(id => run.Cards[id].TemplateId).Distinct().Count());

            if (run.RerollsRemaining == 0)
            {
                run.ConfigureRerollWindow(cost: 0, remaining: 1, canSelectMultiple: false, selectionIsFree: true, canExit: false);
            }
            var rerollRes = engine.Handle(new RerollCommand());
            Assert.Null(rerollRes.Error);
            Assert.True(run.SelectionSet.Count == 3, $"{name} ({hero}) 刷新后期望 3 枚技能，实际 {run.SelectionSet.Count}");
            Assert.Equal(3, run.SelectionSet.Select(id => run.Cards[id].TemplateId).Distinct().Count());
            Assert.All(run.SelectionSet, id => Assert.Equal(ECardType.Skill, run.Cards[id].Type));
        }
    }

    [Fact]
    public void Task2_Grandmaster_UpgradeOnlyEncounter_PreservesZeroOfferWhenNoUpgradableSkillsOwned()
    {
        // V13.1 #5 回归守护：Grandmaster 属于纯 UpgradeChance=1.0 升级技能导师，玩家无任何可升级技能时不得凭空发新技能
        var grandTpl = Repo.Value.GetCard(GrandmasterId);
        Assert.NotNull(grandTpl);
        Assert.NotNull(grandTpl!.SelectionContext?.SpawnContext);

        var player = new PlayerState("p1", "MakTest", "Mak") { Day = 8 };
        player.Attributes["Level"] = 8;
        var ctx = new RuleExecutionContext(Repo.Value, RuleScope.OutOfCombat, player, player, new Random(42))
        {
            CurrentDay = 8,
            CurrentHour = 2,
            CurrentEncounterId = GrandmasterId,
        };
        var spawned = SpawnQueryEngine.SpawnCards(grandTpl.SelectionContext!.SpawnContext!, ctx, defaultCountOverride: 3);
        // Grandmaster 无可升级技能时仅可回退原版保底步骤（Chit chat），严禁凭空发新 Skill
        Assert.DoesNotContain(spawned, c => string.Equals(c.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 3：无尽 Day 25 野怪不重复 + B082 八臂达维 + B079 扩池 + Day 15 不刷 B1&B2
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task3_EndlessDay20To35_NeverDealsDuplicateCanonicalMonsters()
    {
        for (int day = 20; day <= 35; day++)
        {
            for (int seed = 0; seed < 40; seed++)
            {
                var picks = OfficialDaySchedule.SelectDayMonsters(
                    day: day,
                    count: 3,
                    pool: Pool.Value,
                    repo: Repo.Value,
                    rng: new Random(day * 1000 + seed),
                    isEndlessMode: true);

                Assert.Equal(3, picks.Count);
                var dedupKeys = picks.Select(MonsterPool.GetMonsterDedupKey).ToList();
                Assert.True(
                    dedupKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3,
                    $"无尽 Day {day} seed={seed} 出现重复规范野怪：{string.Join(", ", picks.Select(p => $"{p.InternalName}[{MonsterPool.GetMonsterDedupKey(p)}]"))}");
            }
        }
    }

    [Fact]
    public void Task3_LateGameAndEndlessDay12To19_IncludesEightArmDavvyAndExpandedBosses()
    {
        // B082：八臂达维必须回归 Day 12+ 官方右槽传奇首领名册
        Assert.Contains(EightArmDavvyId, OfficialDaySchedule.LateGameRoster.RightIds, StringComparer.OrdinalIgnoreCase);

        bool sawDavvy = false;
        bool sawExpandedBoss = false;
        var expandedRightSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "d0202706-46dc-4c65-bf87-5e4ab63632ec", // Dragon
            "be75b034-f986-4cdd-b871-5e8258865c29", // Void Knight
            "608eb88e-c6d8-41c3-ac88-c20aeb185664", // Radiant Corsair
            "b3c0c6f2-4f33-48cd-933f-53a54751d92b", // Byg
        };

        for (int seed = 1; seed <= 120; seed++)
        {
            var picks = OfficialDaySchedule.SelectDayMonsters(
                day: 15,
                count: 3,
                pool: Pool.Value,
                repo: Repo.Value,
                rng: new Random(seed),
                isEndlessMode: true);

            Assert.Equal(3, picks.Count);
            Assert.Equal(3, picks.Select(MonsterPool.GetMonsterDedupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            if (picks.Any(p => p.Id.Equals(EightArmDavvyId, StringComparison.OrdinalIgnoreCase)))
                sawDavvy = true;
            if (picks.Any(p => expandedRightSet.Contains(p.Id)))
                sawExpandedBoss = true;
        }

        Assert.True(sawDavvy, "无尽 Day 15 右槽 120 次抽样应包含 Eight Arm Davvy（B082）");
        Assert.True(sawExpandedBoss, "无尽 Day 12..19 应包含扩充传奇 Boss（B079）");
    }

    [Fact]
    public void Task3_EndlessDay15Milestone_NeverOffersB1B2OrSterling_AndFiltersPedestalByOwnedItems()
    {
        var endlessRules = new CustomRunRuleSet
        {
            IsEndless = true,
            EndlessMaxDay = 100,
        }.CloneNormalized();

        foreach (uint milestoneDay in new[] { 15u, 20u, 25u })
        {
            for (int seed = 1; seed <= 30; seed++)
            {
                var (run, _) = CreateRun(hero: EHero.Pygmalien, day: milestoneDay, hour: 2, seed: seed, customRules: endlessRules);
                // 玩家全身仅银/金/钻物品（零青铜）
                AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Hand, 0);
                AddOwnedItem(run, PopSnappersId, ETier.Silver, EInventorySection.Hand, 1);

                var shop = new ShopEngine(run, Pool.Value, Repo.Value);
                shop.DealHourEncounters();

                var dealtIds = run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString("D")).ToList();
                Assert.DoesNotContain(CardPool.PedestalB1B2Id, dealtIds, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(CardPool.PedestalSterlingId, dealtIds, StringComparer.OrdinalIgnoreCase);
            }
        }

        // Day 3 Hour 2 常规白昼：玩家拥有非青铜物品（0 青铜）时，B1&B2 的 SelectionCriteria 资格过滤必须生效
        for (int seed = 1; seed <= 25; seed++)
        {
            var (runDay3, _) = CreateRun(hero: EHero.Pygmalien, day: 3, hour: 2, seed: seed);
            AddOwnedItem(runDay3, BinocularsId, ETier.Diamond, EInventorySection.Hand, 0);
            var shopDay3 = new ShopEngine(runDay3, Pool.Value, Repo.Value);
            shopDay3.DealHourEncounters();

            var dealtDay3 = runDay3.SelectionSet.Select(id => runDay3.Cards[id].TemplateId.ToString("D")).ToList();
            Assert.DoesNotContain(CardPool.PedestalB1B2Id, dealtDay3, StringComparer.OrdinalIgnoreCase);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 4 & #24：B109 拆卸场（旧版卖物 + 新版 Extract Loot + v16.5 旧档自愈）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task4_SalvageYard_RandomTags_NormalSellSpawnsOneLoot_LootSellSpawnsZero()
    {
        var randomTagsRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.RandomTags,
        }.CloneNormalized();
        var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 5, hour: 2, gold: 50, seed: 20261213, customRules: randomTagsRules);
        engine.EnsureMetadataOverridesInitialized();

        // 放 1 件常规非战利品物品（Pop Snappers）进手牌
        var normalItem = AddOwnedItem(run, PopSnappersId, ETier.Bronze, EInventorySection.Hand, 0);
        Assert.False(normalItem.CoreCard!.HasTag("Loot"));

        EnterEncounter(run, engine, SalvageYardEncounterId);

        // 卖掉常规物品：应精确产 1 件带 "Loot" 标签的战利品
        var beforeIds = run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item).Select(c => c.InstanceId).ToHashSet();
        var sellNormalRes = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(normalItem.InstanceId) });
        Assert.Null(sellNormalRes.Error);

        var spawnedLootItems = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && !beforeIds.Contains(c.InstanceId))
            .ToList();
        Assert.Single(spawnedLootItems);
        var lootItem = spawnedLootItems[0];
        Assert.True(lootItem.CoreCard!.HasTag("Loot"), "RandomTags 模式下拆卸场产出的战利品必须保留 Loot 原生标签");

        // 再卖掉刚才产出的战利品：必须产 0 件新战利品（彻底根治无限循环刷战利品）
        var beforeLootSellIds = run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item).Select(c => c.InstanceId).ToHashSet();
        var sellLootRes = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(lootItem.InstanceId) });
        Assert.Null(sellLootRes.Error);

        var newlySpawnedAfterLootSell = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && !beforeLootSellIds.Contains(c.InstanceId))
            .ToList();
        Assert.Empty(newlySpawnedAfterLootSell);
    }

    [Fact]
    public void Task4_SalvageYard_LegacyV165SnapshotMissingLootTag_SelfHealsOnDeserialize()
    {
        var randomTagsRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.RandomTags,
        }.CloneNormalized();
        var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 5, hour: 2, gold: 50, seed: 20261213, customRules: randomTagsRules);
        engine.EnsureMetadataOverridesInitialized();

        // 构造一件 v16.5 遗留脏档战利品（Cinders），刻意篡改其 BaseTagsOverride 剥离 "Loot" 标签
        var cinders = AddOwnedItem(run, CindersLootId, ETier.Bronze, EInventorySection.Hand, 0);
        cinders.CoreCard!.BaseTagsOverride = new List<string> { "Weapon", "Tech" };
        Assert.False(cinders.CoreCard.HasTag("Loot"));

        string dirtyJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var healedRun = RunSnapshotSerializer.Deserialize(dirtyJson, Repo.Value);

        // 反序列化自动把模板自带的 "Loot" 合法可见标签并回 BaseTagsOverride
        var healedCinders = healedRun.Cards[cinders.InstanceId];
        Assert.True(healedCinders.CoreCard!.HasTag("Loot"), "旧档反序列化必须自愈补回 Cinders 缺失的 Loot 标签");

        // 切入拆卸场卖掉自愈后的 Cinders：绝不产出新战利品
        var healedEngine = new RunEngine(
            healedRun,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());
        EnterEncounter(healedRun, healedEngine, SalvageYardEncounterId);

        var beforeIds = healedRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item).Select(c => c.InstanceId).ToHashSet();
        var sellRes = healedEngine.Handle(new SellCardCommand { InstanceId = new InstanceId(cinders.InstanceId) });
        Assert.Null(sellRes.Error);

        var spawnedAfterSell = healedRun.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && !beforeIds.Contains(c.InstanceId))
            .ToList();
        Assert.Empty(spawnedAfterSell);
    }

    [Fact]
    public void Task4_ExtractLootStep_TransformsNonLootStashItemIntoLoot_AndSkipsExistingLoot_UnderRandomTags()
    {
        // #24：S21 已删除原 Extract Loot (ee9e54e4)，构建等效合成 TActionCardTransform（SelfStash 非 Loot -> Loot）步骤模板，
        // 验证 RandomTags 模式下非战利品 Small 灼烧武器（Pop Snappers）被转化为带 Loot 标签的战利品，已有战利品（Cinders）不被重复转化。
        var extractTpl = new CardTemplate
        {
            Id = ExtractLootStepId,
            InternalName = "Extract Loot (Synthetic S21)",
            Type = "EncounterStep",
            Size = "Medium",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData { AbilityIds = ["0"] }
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Trigger = JsonSerializer.Deserialize<RuleNode>("""{"$type":"TTriggerOnCardSelected"}""", GameDatabaseLoader.JsonOptions),
                    Action = JsonSerializer.Deserialize<RuleNode>("""
                        {
                          "$type":"TActionCardTransform",
                          "Target":{
                            "$type":"TTargetCardSection",
                            "TargetSection":"SelfStash",
                            "ExcludeSelf":true,
                            "Conditions":{
                              "$type":"TCardConditionalTag",
                              "Tags":["Loot"],
                              "Operator":"None"
                            }
                          },
                          "SpawnContext":{
                            "$type":"TSpawnContextQuery",
                            "Groups":[
                              {
                                "$type":"TSpawnGroup",
                                "Filters":[
                                  {
                                    "$type":"TSpawnFilterQuery",
                                    "Constraints":{
                                      "$type":"ConstraintAnd",
                                      "Constraints":[
                                        {"$type":"ConstraintCardType","Types":["Item"],"IsNot":false},
                                        {"$type":"ConstraintTag","Tags":["Loot"],"IsNot":false},
                                        {"$type":"ConstraintTier","Tiers":["Legendary"],"IsNot":true}
                                      ]
                                    }
                                  }
                                ],
                                "SelectionMethod":"Random",
                                "Limit":{"$type":"TFixedValue","Value":1.0},
                                "RandomWeight":100
                              }
                            ],
                            "SelectionMethod":"Random",
                            "Limit":{"$type":"TFixedValue","Value":1.0},
                            "Behaviors":[
                              {"$type":"TSpawnBehaviorIgnoreHero","IgnoreHero":true}
                            ]
                          }
                        }
                        """, GameDatabaseLoader.JsonOptions)
                }
            }
        };
        var popTpl = Repo.Value.GetCard(PopSnappersId)!;
        var cindersTpl = Repo.Value.GetCard(CindersLootId)!;

        var overrides = RunMetadataOverrides.CreateIfApplicable(
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.RandomTags }.CloneNormalized(),
            runSeed: 20261213,
            allTemplates: Repo.Value.CardsById.Values,
            hero: "Vanessa");
        Assert.NotNull(overrides);

        var player = new PlayerState("p1", "VanessaTest", "Vanessa")
        {
            Day = 5,
            MetadataOverrides = overrides,
        };
        player.Attributes["Level"] = 5;
        var popInst = new CardInstance(popTpl, CardTier.Bronze, null, "stash_nonloot_1");
        overrides!.ApplyToCard(popInst);
        var existingLoot = new CardInstance(cindersTpl, CardTier.Bronze, null, "stash_loot_keep");
        overrides.ApplyToCard(existingLoot);
        Assert.True(existingLoot.HasTag("Loot"));

        Assert.True(player.Stash.TryPlaceOrShift(popInst, 0));
        Assert.True(player.Stash.TryPlaceOrShift(existingLoot, 1));

        var stepCard = new CardInstance(extractTpl!, CardTier.Bronze, null, "step_extract_loot");
        var batch = OutOfCombatController.OnCardSelected(
            player,
            stepCard,
            Repo.Value,
            new Random(42),
            currentEncounterId: SalvageYardEncounterId,
            activeEncounterCard: null);

        // 原本的 Cinders 必须仍在背包原位且未被变形销毁；Pop Snappers 应被转化为带 Loot 标签的新卡
        Assert.False(existingLoot.IsTransformed);
        Assert.False(existingLoot.IsDestroyed);
        Assert.Contains(existingLoot, player.Stash.Cards);

        Assert.True(popInst.IsTransformed, "Extract Loot 应将背包中符合条件的非战利品转化为战利品");
        var transformedItems = player.Stash.Cards.Where(c => !ReferenceEquals(c, existingLoot)).ToList();
        Assert.NotEmpty(transformedItems);
        Assert.All(transformedItems, c => Assert.True(c.HasTag("Loot"), "Extract Loot 转化产物在 RandomTags 下必须保留 Loot 标签"));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 5（#2651-A）：海克斯末次免费刷新协议不变量与视觉版本递增
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task5_HextechFinalReroll_EmitsZeroRerollsRemaining_AndIncrementsVisualBindingsRev()
    {
        var hexRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
        }.CloneNormalized();
        var (run, engine) = CreateRun(hero: EHero.Pygmalien, day: 1, hour: 1, seed: 20261213, customRules: hexRules);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = CardPool.PedestalB1B2Id;
        run.PendingHextechStage = 1;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        var enterRes = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(enterRes.Error);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.Equal((0u, 1u), run.ResolveWireRerollFields());
        int revBeforeReroll = run.VisualBindingsRevision;
        var firstOfferIds = new List<string>(run.SelectionSet);

        // 消耗唯一 1 次海克斯免费刷新：VisualBindingsRevision 必递增，且下发 (0u, 0u) 而非 (null, null) 防止原版 RerollButton 把 null 误判为无限刷新
        var rerollRes = engine.Handle(new RerollCommand());
        Assert.Null(rerollRes.Error);
        Assert.True(run.VisualBindingsRevision > revBeforeReroll, "海克斯刷新必须递增 VisualBindingsRevision 驱动客户端拉取新 UUIDv5 绑定");
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.Equal((0u, 0u), run.ResolveWireRerollFields());

        var sim = run.BuildFullGameSim(rerollRes.Events, updateWireTracking: false);
        Assert.NotNull(sim.CurrentState);
        Assert.Equal(0u, sim.CurrentState!.RerollCost);
        Assert.Equal(0u, sim.CurrentState.RerollsRemaining);
        foreach (string oldId in firstOfferIds)
        {
            Assert.Contains(rerollRes.Events.OfType<GameSimEventCardDisposed>(), e => e.InstanceId == oldId);
        }
        Assert.Equal(3, rerollRes.Events.OfType<GameSimEventCardDealt>().Count());

        // 选完海克斯离开选择态后，刷新规则必须清零为 (null, null)
        string chosenId = run.SelectionSet[0];
        var pickRes = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(chosenId) });
        Assert.Null(pickRes.Error);
        Assert.False(run.IsInHextechSelection);
        Assert.Equal((null, null), run.ResolveWireRerollFields());
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 6（#2649）：活跃对局摘要 Victories / Defeats 权威同步
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task6_ActiveRunPublicSummaryAndSnapshot_ReportExactVictoriesAndDefeats()
    {
        var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 7, hour: 4);
        run.Victories = 4;
        run.Defeats = 2;
        run.PublishPublicSummary();

        var summary = run.PublicSummary;
        Assert.Equal(4u, summary.Victories);
        Assert.Equal(2u, summary.Defeats);
        Assert.False(summary.IsTerminal);

        var snap = run.BuildSnapshot(updateWireTracking: false);
        Assert.Equal(4u, snap.Run.Victories);
        Assert.Equal(2u, snap.Run.Defeats);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 任务 7（#2689）：棱彩海克斯「折叠空间（hex_p_pocket_fold）」局外常驻缩格全链路
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Task7_HextechPocketFold_ShrinksRightmostBigItemOutOfCombat_TransfersOnReorder_RestoresInStash_AndSurvivesResume()
    {
        var largeTpl = Repo.Value.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.CardSize == CardSize.Large &&
            !c.Tags.Contains("Tiny", StringComparer.OrdinalIgnoreCase) &&
            Pool.Value.IsAssetValid(c.Id));
        var mediumTpl = Repo.Value.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.CardSize == CardSize.Medium &&
            !c.Tags.Contains("Tiny", StringComparer.OrdinalIgnoreCase) &&
            Pool.Value.IsAssetValid(c.Id));

        var hexRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
        }.CloneNormalized();
        var (run, engine) = CreateRun(hero: EHero.Pygmalien, day: 10, hour: 2, gold: 100, seed: 20261213, customRules: hexRules);

        // 1. 局外手牌放置 3 件 Large 物品（占 9/10 格，剩余 1 格空位）
        var largeA = AddOwnedItem(run, largeTpl.Id, ETier.Gold, EInventorySection.Hand, 0);
        var largeB = AddOwnedItem(run, largeTpl.Id, ETier.Gold, EInventorySection.Hand, 3);
        var largeC = AddOwnedItem(run, largeTpl.Id, ETier.Gold, EInventorySection.Hand, 6);
        Assert.Equal(9, run.HandGrid.Cards.Sum(c => c.SlotWidth));

        // 2. 获得棱彩海克斯「折叠空间（hex_p_pocket_fold）」后立即在局外将最右侧 largeC 从 Large(3) 压缩为 Medium(2)，腾出 2 格空位
        run.ActiveHextechIds.Add("hex_p_pocket_fold");
        engine.ReconcileAndVerifyBoardInvariants("TestPocketFoldAcquire");

        Assert.Equal(ECardSize.Large, largeA.Size);
        Assert.Equal(ECardSize.Large, largeB.Size);
        Assert.Equal(ECardSize.Medium, largeC.Size);
        Assert.True(largeC.CoreCard!.IsTiny);
        Assert.Equal(1, largeC.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
        Assert.Null(largeC.Enchantment);
        Assert.DoesNotContain("Tiny", largeC.CoreCard.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(8, run.HandGrid.Cards.Sum(c => c.SlotWidth));

        // 3. 在腾出的右侧空位放入 1 件原版 Small 物品：严禁对原版 Small 写 Tiny，largeC 仍是唯一折叠目标
        var smallRight = AddOwnedItem(run, PopSnappersId, ETier.Bronze, EInventorySection.Hand, 8);
        engine.ReconcileAndVerifyBoardInvariants("TestPocketFoldWithSmallRight");
        Assert.False(smallRight.CoreCard!.IsTiny);
        Assert.Equal(0, smallRight.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
        Assert.True(largeC.CoreCard.IsTiny);
        Assert.Equal(ECardSize.Medium, largeC.Size);

        // 4. 在背包放入 1 件 Medium 物品，并将 largeC 拖入背包：largeC 在背包中恢复 3 格原尺寸，手牌新最右 largeB 接棒获得折叠缩格
        var stashMed = AddOwnedItem(run, mediumTpl.Id, ETier.Silver, EInventorySection.Stash, 0);
        var moveToStashRes = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(largeC.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_2, EContainerSocketId.Socket_3, EContainerSocketId.Socket_4 },
        });
        Assert.Null(moveToStashRes.Error);
        Assert.Equal(EInventorySection.Stash, largeC.Section);
        Assert.Equal(ECardSize.Large, largeC.Size);
        Assert.False(largeC.CoreCard.IsTiny);
        Assert.Equal(0, largeC.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
        Assert.True(largeB.CoreCard!.IsTiny);
        Assert.Equal(ECardSize.Medium, largeB.Size);

        // 5. 将背包的 Medium 物品移到手牌最右侧（原 3+2+1+2 = 8 -> 3+3+1+1 = 8）：largeB 恢复 3 格，新最右 stashMed 缩成 1 格 Small
        var moveMedToHandRes = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(stashMed.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_8, EContainerSocketId.Socket_9 },
        });
        Assert.Null(moveMedToHandRes.Error);
        Assert.Equal(EInventorySection.Hand, stashMed.Section);
        Assert.Equal(ECardSize.Small, stashMed.Size);
        Assert.True(stashMed.CoreCard!.IsTiny);
        Assert.Equal(ECardSize.Large, largeB.Size);
        Assert.False(largeB.CoreCard.IsTiny);

        // 6. 塞满 10/10 满盘（当前 3+3+1+1=8，补 2 件小件至 10/10）后序列化续局：绝不溢出驱逐，且折叠目标无损恢复
        AddOwnedItem(run, PopSnappersId, ETier.Bronze, EInventorySection.Hand, 8);
        AddOwnedItem(run, PopSnappersId, ETier.Bronze, EInventorySection.Hand, 9);
        engine.ReconcileAndVerifyBoardInvariants("TestPocketFoldFull10");
        Assert.Equal(10, run.HandGrid.Cards.Sum(c => c.SlotWidth));
        int handCountBeforeResume = run.HandGrid.Cards.Count;

        string snapJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var resumedRun = RunSnapshotSerializer.Deserialize(snapJson, Repo.Value);
        Assert.Equal(handCountBeforeResume, resumedRun.HandGrid.Cards.Count);
        Assert.Equal(10, resumedRun.HandGrid.Cards.Sum(c => c.SlotWidth));
        Assert.True(resumedRun.Cards[stashMed.InstanceId].CoreCard!.IsTiny);
        Assert.Equal(ECardSize.Small, resumedRun.Cards[stashMed.InstanceId].Size);

        // 7. 战前光环 HextechCombatEngine.ApplyPreCombatAugments 与局外保持同一目标，绝不误把已被折叠的 Medium 当成 Small 而二次缩格 largeB
        var combatSelf = new PlayerState("p1", "Self", "Pygmalien", unlockedHandSlots: 10);
        var combatOpp = new PlayerState("p2", "Opp", "Vanessa", unlockedHandSlots: 10);
        var cLarge = new CardInstance(largeTpl, CardTier.Gold, null, "cb_L");
        var cMed = new CardInstance(mediumTpl, CardTier.Silver, null, "cb_M");
        cMed.AuraAdd["Tiny"] = 1; // 模拟局外已被折叠空间缩至 1 格
        Assert.True(combatSelf.Hand.TryPlaceOrShift(cLarge, 0));
        Assert.True(combatSelf.Hand.TryPlaceOrShift(cMed, 3));
        var combatMod = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hex_p_pocket_fold" },
        };
        HextechCombatEngine.ApplyPreCombatAuras(combatSelf, combatOpp, combatMod, Repo.Value, new Random(42));
        Assert.True(cMed.IsTiny);
        Assert.False(cLarge.IsTiny, "战前折叠空间必须识别最右原尺寸 Medium 卡并保持单一目标，绝不二次缩格左侧 Large 卡");
    }
}
