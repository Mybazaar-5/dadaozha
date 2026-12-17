using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Advisor;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

public sealed class V177ServerFeaturesTests
{
    private readonly ITestOutputHelper _out;
    private static readonly Lazy<TestInfrastructure.SharedGameDataFixture.SharedGameDataSnapshot> Shared =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared);

    public V177ServerFeaturesTests(ITestOutputHelper output) => _out = output;

    private static (RunState Run, RunEngine Engine) CreateStartedServerEngine(
        int seed = 17701,
        CustomRunRuleSet? customRules = null)
    {
        var fx = Shared.Value;
        var run = new RunState
        {
            RunId = "v177_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = fx.Pool.DefaultGameModeId != Guid.Empty ? fx.Pool.DefaultGameModeId : Guid.NewGuid(),
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Ranked,
            RngSeed = seed,
            CustomRules = customRules ?? new CustomRunRuleSet(),
        };
        var engine = new RunEngine(run, fx.Pool, fx.CreateMonstersCopy(), fx.LevelUps, fx.Mode, fx.Repo, new PvpGhostPool());
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedServerItem(RunState run, string templateId, int slot, ETier tier = ETier.Silver)
    {
        var fx = Shared.Value;
        var coreTpl = fx.Repo.GetCard(templateId)!;
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, $"v177_owned_{Guid.NewGuid():N}") { StartSlot = slot };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        Assert.True(run.HandGrid.TryPlaceOrShift(core, slot));
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = (EContainerSocketId)core.StartSlot,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, fx.Pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[entry.InstanceId] = entry;
        return entry;
    }

    private static RunState.CardEntry MakeBoardItemEntry(string instanceId, string coreId, Guid tplId, ECombatantId owner, EContainerSocketId socket)
    {
        var repo = Shared.Value.Repo;
        var coreTpl = repo.GetCard(tplId.ToString()) ?? repo.AlwaysSpawnableItems.First();
        var core = new CardInstance(coreTpl, CardTier.Bronze, null, coreId) { StartSlot = (int)socket };
        return new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(coreTpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = ETier.Bronze,
            Owner = owner,
            Section = EInventorySection.Hand,
            Socket = socket,
            CoreCard = core,
        };
    }

    // ── 1. 野怪血条满额 (N+1) 分段节点 + 缩放血量战败精确部分奖励 ─────────────────

    [Fact]
    public void T1_MonsterRewardThresholds_AlwaysFullPoolAndScaledHpDefeatGrantsExactRewards()
    {
        // (a) 验证 ShopEngine.CalculateMonsterDefeatRewards 对齐原版 BazaarCardDealer (N+1) 分母公式
        // 4 金 / 3 经验：金节点落在 20%/40%/60%/80% 掉血；经验节点落在 25%/50%/75% 掉血
        var r15 = ShopEngine.CalculateMonsterDefeatRewards(1000, 850, rewardCombatGold: 4, rewardCombatXp: 3);
        Assert.Equal(0, r15.GoldAwarded);
        Assert.Equal(0, r15.XpAwarded);

        var r20 = ShopEngine.CalculateMonsterDefeatRewards(1000, 800, rewardCombatGold: 4, rewardCombatXp: 3);
        Assert.Equal(1, r20.GoldAwarded);
        Assert.Equal(0, r20.XpAwarded);

        var r25 = ShopEngine.CalculateMonsterDefeatRewards(1000, 750, rewardCombatGold: 4, rewardCombatXp: 3);
        Assert.Equal(1, r25.GoldAwarded);
        Assert.Equal(1, r25.XpAwarded);

        var r50 = ShopEngine.CalculateMonsterDefeatRewards(1000, 500, rewardCombatGold: 4, rewardCombatXp: 3);
        Assert.Equal(2, r50.GoldAwarded);
        Assert.Equal(2, r50.XpAwarded);

        var r80 = ShopEngine.CalculateMonsterDefeatRewards(1000, 200, rewardCombatGold: 4, rewardCombatXp: 3);
        Assert.Equal(4, r80.GoldAwarded);
        Assert.Equal(3, r80.XpAwarded);

        // (b) 0 伤战败：血条阈值仍按满额奖池 (4 金 / 3 经验) 完整下发，不剧透胜负且 0 事件超发
        var repo = Shared.Value.Repo;
        var itemTpl = repo.AlwaysSpawnableItems.First();
        var p1Item = MakeBoardItemEntry("p1_0", "c_p1_0", Guid.Parse(itemTpl.Id), ECombatantId.Player, EContainerSocketId.Socket_4);
        var p2Item = MakeBoardItemEntry("p2_0", "c_p2_0", Guid.Parse(itemTpl.Id), ECombatantId.Opponent, EContainerSocketId.Socket_4);

        var zeroDmgDefeat = new CombatResult
        {
            WinnerPlayerId = "opponent",
            LoserPlayerId = "player",
            DurationMs = 300,
            Player1RemainingHp = 0,
            Player2RemainingHp = 2900,
            Timeline =
            [
                new CombatTickState { TimeMs = 0, P1Hp = 200, P1MaxHp = 200, P2Hp = 3000, P2MaxHp = 3000 },
                new CombatTickState { TimeMs = 150, P1Hp = 0, P1MaxHp = 200, P2Hp = 2900, P2MaxHp = 3000 },
            ],
            Events = [],
        };

        var simZero = CombatSimConverter.ToCombatSim(
            zeroDmgDefeat,
            repo,
            new Dictionary<string, CardInstance> { [p1Item.InstanceId] = p1Item.CoreCard! },
            new Dictionary<string, CardInstance> { [p2Item.InstanceId] = p2Item.CoreCard! },
            [p1Item],
            [p2Item],
            pveGoldReceived: 0,
            pveXpReceived: 0,
            pveGoldPool: 4,
            pveXpPool: 3);

        Assert.Equal(4, simZero.OpponentHealthThresholdsForGold.Count);
        Assert.Equal(0.8f, simZero.OpponentHealthThresholdsForGold[0], precision: 3);
        Assert.Equal(0.6f, simZero.OpponentHealthThresholdsForGold[1], precision: 3);
        Assert.Equal(0.4f, simZero.OpponentHealthThresholdsForGold[2], precision: 3);
        Assert.Equal(0.2f, simZero.OpponentHealthThresholdsForGold[3], precision: 3);
        Assert.Equal(3, simZero.OpponentHealthThresholdsForXp.Count);
        Assert.Equal(0.75f, simZero.OpponentHealthThresholdsForXp[0], precision: 3);
        Assert.Equal(0.50f, simZero.OpponentHealthThresholdsForXp[1], precision: 3);
        Assert.Equal(0.25f, simZero.OpponentHealthThresholdsForXp[2], precision: 3);

        var zeroEvents = simZero.Frames.SelectMany(f => f.Events).ToList();
        Assert.DoesNotContain(zeroEvents, e => e is CombatSimEventMonsterGoldReceived);
        Assert.DoesNotContain(zeroEvents, e => e is CombatSimEventMonsterXpReceived);

        // (c) 3x 血量放大野怪（3000 -> 1500，掉血 50%）：满额血条节点仍为 4/3，精确发射 2 金 + 2 经验
        var halfDmgDefeat = new CombatResult
        {
            WinnerPlayerId = "opponent",
            LoserPlayerId = "player",
            DurationMs = 400,
            Player1RemainingHp = 0,
            Player2RemainingHp = 1500,
            Timeline =
            [
                new CombatTickState { TimeMs = 0, P1Hp = 200, P1MaxHp = 200, P2Hp = 3000, P2MaxHp = 3000 },
                new CombatTickState { TimeMs = 150, P1Hp = 100, P1MaxHp = 200, P2Hp = 2200, P2MaxHp = 3000 },
                new CombatTickState { TimeMs = 300, P1Hp = 0, P1MaxHp = 200, P2Hp = 1500, P2MaxHp = 3000 },
            ],
            Events = [],
        };

        var defeatCalc = ShopEngine.CalculateMonsterDefeatRewards(3000, 1500, rewardCombatGold: 4, rewardCombatXp: 3);
        Assert.Equal(2, defeatCalc.GoldAwarded);
        Assert.Equal(2, defeatCalc.XpAwarded);

        var simHalf = CombatSimConverter.ToCombatSim(
            halfDmgDefeat,
            repo,
            new Dictionary<string, CardInstance> { [p1Item.InstanceId] = p1Item.CoreCard! },
            new Dictionary<string, CardInstance> { [p2Item.InstanceId] = p2Item.CoreCard! },
            [p1Item],
            [p2Item],
            pveGoldReceived: defeatCalc.GoldAwarded,
            pveXpReceived: defeatCalc.XpAwarded,
            pveGoldPool: 4,
            pveXpPool: 3);

        Assert.Equal(4, simHalf.OpponentHealthThresholdsForGold.Count);
        Assert.Equal(3, simHalf.OpponentHealthThresholdsForXp.Count);
        var halfEvents = simHalf.Frames.SelectMany(f => f.Events).ToList();
        var goldEvents = halfEvents.OfType<CombatSimEventMonsterGoldReceived>().ToList();
        var xpEvents = halfEvents.OfType<CombatSimEventMonsterXpReceived>().ToList();
        Assert.Equal(2, goldEvents.Count);
        Assert.Equal(2, xpEvents.Count);
        Assert.Equal(MathF.Ceiling(simHalf.OpponentHealthThresholdsForGold[0] * 3000f), goldEvents[0].HealthAmount);
        Assert.Equal(MathF.Ceiling(simHalf.OpponentHealthThresholdsForGold[1] * 3000f), goldEvents[1].HealthAmount);
        Assert.Equal(MathF.Ceiling(simHalf.OpponentHealthThresholdsForXp[0] * 3000f), xpEvents[0].HealthAmount);
        Assert.Equal(MathF.Ceiling(simHalf.OpponentHealthThresholdsForXp[1] * 3000f), xpEvents[1].HealthAmount);
    }

    // ── 2. 全员迷你野怪补强：随机不同物品填满全部空槽、零重复克隆 ──────────────────

    [Theory]
    [InlineData(EAllMiniSizePolicy.StepDown)]
    [InlineData(EAllMiniSizePolicy.ForceSmall)]
    public void T2_AllMiniPveMonsterReinforcements_FillsAllFreeSlotsWithDistinctItems(EAllMiniSizePolicy policy)
    {
        var fx = Shared.Value;
        var (_, engine) = CreateStartedServerEngine(17702);

        // 挑选一只带中/大型装备且全 10 槽解锁的野怪模板
        var largeItem = fx.Repo.AlwaysSpawnableItems.First(c => c.CardSize == CardSize.Large);
        var medItem = fx.Repo.AlwaysSpawnableItems.First(c => c.CardSize == CardSize.Medium && c.Id != largeItem.Id);
        var monsterPlayer = new PlayerState("monster", "Test Monster", "Common", 1200) { Day = 5, Hour = 3 };
        monsterPlayer.Hand.UnlockedMask = 1023; // 全 10 槽
        Assert.True(monsterPlayer.Hand.TryAddAuto(new CardInstance(largeItem, CardTier.Silver, null, "orig_large")));
        Assert.True(monsterPlayer.Hand.TryAddAuto(new CardInstance(medItem, CardTier.Silver, null, "orig_med")));
        var originalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { largeItem.Id, medItem.Id };

        engine.ApplyAllMiniPveMonsterReinforcements(monsterPlayer, day: 5, seed: 17702, policy: policy);

        // 1. 零空槽残留
        Assert.Equal(0, monsterPlayer.Hand.CountFreeUnlockedSlots());
        // 2. 原始野怪装备仍保留
        Assert.Contains(monsterPlayer.Hand.Cards, c => c.InstanceId == "orig_large");
        Assert.Contains(monsterPlayer.Hand.Cards, c => c.InstanceId == "orig_med");
        // 3. 补强卡均带 allmini_reinf_ 前缀、彼此模板 ID 零重复，且绝不克隆原始野怪装备
        var addedCards = monsterPlayer.Hand.Cards
            .Where(c => c.InstanceId.StartsWith("allmini_reinf_", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(addedCards);
        var seenAdded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in addedCards)
        {
            Assert.DoesNotContain(card.Template.Id, originalIds);
            Assert.True(seenAdded.Add(card.Template.Id), $"补强出现重复物品模板：{card.Template.Id}");
        }
        _out.WriteLine($"[AllMini {policy}] totalCards={monsterPlayer.Hand.Cards.Count}, addedDistinct={addedCards.Count}, freeSlots={monsterPlayer.Hand.CountFreeUnlockedSlots()}");
    }

    // ── 3. 重掷代币：Choice 原位不发冗余 StateTransitioned；非 Choice 挂起且 Hour 3 排重 ──

    [Fact]
    public void T3_RerollToken_InChoiceOmitsRedundantTransition_AndNonChoiceQueuesNextChoiceReroll()
    {
        const string tokenId = "4889700a-9a3b-4edc-bccb-b2c5b849d917";

        // (a) Choice 态卖出重掷代币：成功重抽 3 个遭遇，且不发射冗余 StateTransitioned(Choice->Choice)
        var (run, engine) = CreateStartedServerEngine(17703);
        Assert.Equal(ERunState.Choice, run.State);
        var beforeEncIds = run.SelectionSet.ToList();
        var token1 = AddOwnedServerItem(run, tokenId, slot: 2, tier: ETier.Silver);
        var sellInChoice = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(token1.InstanceId) });
        Assert.Null(sellInChoice.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.DoesNotContain(beforeEncIds[0], run.SelectionSet);
        Assert.Contains(sellInChoice.Events, e => e is GameSimEventCardDealt);
        Assert.DoesNotContain(sellInChoice.Events, e => e is GameSimEventStateTransitioned);
        Assert.False(run.PendingRerollNextChoiceEncounters);

        // (b) Hour 3 野怪 Choice 在 MasterSeed == 0 + FixedRunSeed 下重掷：同样省略冗余切态且不再原地抽回同 3 只怪
        var fixedRules = new CustomRunRuleSet { FixedRunSeed = 17703 };
        var (runH3, engineH3) = CreateStartedServerEngine(17703, fixedRules);
        runH3.MasterSeed = 0;
        runH3.Day = 3;
        runH3.Hour = 3;
        var shopH3 = new ShopEngine(runH3, Shared.Value.Pool, Shared.Value.Repo, fixedRules);
        shopH3.DealHourEncounters();
        Assert.Equal(ERunState.Choice, runH3.State);
        var h3BeforeTplIds = runH3.SelectionSet
            .Select(id => runH3.Cards[id].TemplateId.ToString())
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tokenH3 = AddOwnedServerItem(runH3, tokenId, slot: 2, tier: ETier.Silver);
        var sellH3 = engineH3.Handle(new SellCardCommand { InstanceId = new InstanceId(tokenH3.InstanceId) });
        Assert.Null(sellH3.Error);
        Assert.Equal(ERunState.Choice, runH3.State);
        Assert.Equal(3, runH3.SelectionSet.Count);
        Assert.DoesNotContain(sellH3.Events, e => e is GameSimEventStateTransitioned);
        var h3AfterTplIds = runH3.SelectionSet
            .Select(id => runH3.Cards[id].TemplateId.ToString())
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.False(
            h3BeforeTplIds.SequenceEqual(h3AfterTplIds, StringComparer.OrdinalIgnoreCase),
            $"Hour 3 重掷不应抽回完全相同的 3 只怪：{string.Join(",", h3AfterTplIds)}");

        // (c) 非 Choice 态（进入某遭遇/商店）卖出重掷代币：不吞掉，标记 PendingRerollNextChoiceEncounters，离开进入下一次 Choice 时自动消费清零
        var (runNonChoice, engineNonChoice) = CreateStartedServerEngine(17704);
        string firstEncInst = runNonChoice.SelectionSet.FirstOrDefault(id =>
            runNonChoice.Cards.TryGetValue(id, out var ce) &&
            ce.Type == ECardType.EventEncounter &&
            Shared.Value.Repo.GetCard(ce.TemplateId.ToString())?.SelectionContext != null)
            ?? runNonChoice.SelectionSet.First(id =>
                runNonChoice.Cards.TryGetValue(id, out var ce) &&
                ce.Type is ECardType.EventEncounter or ECardType.PedestalEncounter);
        var enterOut = engineNonChoice.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(firstEncInst) });
        Assert.Null(enterOut.Error);
        Assert.NotEqual(ERunState.Choice, runNonChoice.State);

        var tokenInShop = AddOwnedServerItem(runNonChoice, tokenId, slot: 2, tier: ETier.Silver);
        var sellInShop = engineNonChoice.Handle(new SellCardCommand { InstanceId = new InstanceId(tokenInShop.InstanceId) });
        Assert.Null(sellInShop.Error);
        Assert.True(runNonChoice.PendingRerollNextChoiceEncounters);

        // 验证快照持久化往返保留 PendingRerollNextChoiceEncounters
        string snapJson = RunSnapshotSerializer.Serialize(runNonChoice);
        var restoredRun = RunSnapshotSerializer.Deserialize(snapJson, Shared.Value.Repo);
        Assert.True(restoredRun.PendingRerollNextChoiceEncounters);

        // 强制允许退出并离开当前遭遇 → 自动进入下小时 Choice 并消费 PendingRerollNextChoiceEncounters
        var rulesAllowExit = RunState.CloneRules(runNonChoice.SelectionRules);
        rulesAllowExit.CanExit = true;
        runNonChoice.SelectionRules = rulesAllowExit;
        var exitOut = engineNonChoice.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);
        Assert.Equal(ERunState.Choice, runNonChoice.State);
        Assert.False(runNonChoice.PendingRerollNextChoiceEncounters);
        Assert.Equal(3, runNonChoice.SelectionSet.Count);
    }

    // ── 4. 夺舍镜像（MirrorLootEnabled）：PvP 胜后进 Loot 货架并正常推进天次 ─────────

    [Fact]
    public void T4_MirrorLootEnabled_PvpVictoryEntersLootShelfAndAdvancesDayOnExit()
    {
        var fx = Shared.Value;
        var rules = new CustomRunRuleSet
        {
            MirrorLootEnabled = true,
            MonsterLootChooseOne = true,
        };
        var (run, engine) = CreateStartedServerEngine(17705, rules);

        // 为玩家装备高伤无弹药武器（弯刀 Cutlass）并拉高血量，确保 Day 1 Hour 6 PvP 100% 获胜
        const string cutlassId = "7d270d9f-9201-4e1a-9d66-467e11d4b5c1";
        var playerWeaponTpl = fx.Repo.GetCard(cutlassId) ?? fx.Repo.AlwaysSpawnableItems.First(c =>
            c.CardSize == CardSize.Small &&
            c.Tiers != null &&
            c.Tiers.TryGetValue(c.StartingTier, out var td) &&
            td.Attributes.TryGetValue("DamageAmount", out double dmg) && dmg > 0 &&
            td.Attributes.TryGetValue("CooldownMax", out double cd) && cd > 0);
        var playerWeapon = AddOwnedServerItem(run, playerWeaponTpl.Id, slot: 3, tier: ETier.Diamond);
        playerWeapon.CoreCard!.ModifyAttribute("DamageAmount", "Add", 500, BazaarCore.Engine.DurationTarget.Permanent);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);

        // 构造确定的 PvP 对手镜像（含合法物品、合法技能 + 1 个虚拟海克斯技能验证被自动过滤）
        var oppItemTpl = fx.Repo.AlwaysSpawnableItems.First(c => c.Id != playerWeaponTpl.Id && c.CardSize == CardSize.Small);
        var oppSkillTpl = fx.Repo.AlwaysSpawnableSkills.First();
        var ghostBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "v177_mirror_ghost",
            Day = 1,
            Hero = "Pygmalien",
            Level = 1,
            HealthMax = 100,
            PoolPartition = PvpGhostPool.StandardPartition,
            Items =
            [
                new PvpGhostPool.GhostItem
                {
                    Slot = 4,
                    Width = 1,
                    TemplateId = oppItemTpl.Id,
                    Tier = "Silver",
                }
            ],
            Skills =
            [
                new PvpGhostPool.GhostSkill
                {
                    TemplateId = oppSkillTpl.Id,
                    Tier = "Bronze",
                },
                new PvpGhostPool.GhostSkill
                {
                    TemplateId = "sys_hextech:hex_s_war_forged",
                    Tier = "Silver",
                }
            ],
        };

        // 切到 Day 1 Hour 6 并锁定该对手镜像
        run.Day = 1;
        run.Hour = 6;
        run.PendingPvpGhost = ghostBoard;
        var shop = new ShopEngine(run, fx.Pool, fx.Repo, rules);
        shop.DealHourEncounters();
        string pvpInstId = run.SelectionSet.Single();
        Assert.Equal(ECardType.PvpEncounter, run.Cards[pvpInstId].Type);

        var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpInstId) });
        Assert.Null(pvpOut.Error);
        Assert.Equal(1u, run.Victories);
        Assert.Equal(ERunState.Loot, run.State);
        Assert.True(run.PendingAdvanceDayAfterMirrorLoot);
        Assert.True(run.SelectionRules.CanExit);
        Assert.NotEmpty(run.SelectionSet);

        // 验证货架仅含对手合法物品/技能，绝不混入虚拟海克斯系统卡
        var allowedLootIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { oppItemTpl.Id, oppSkillTpl.Id };
        foreach (string selId in run.SelectionSet)
        {
            var card = run.Cards[selId];
            string coreId = RunState.ResolveCoreTemplateId(card);
            Assert.Contains(coreId, allowedLootIds);
            Assert.False(HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(coreId, out _));
        }

        // 退出夺舍战利品 → 必须正确跨天至 Day 2 Hour 1 并清零 PendingAdvanceDayAfterMirrorLoot
        var exitOut = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);
        Assert.False(run.PendingAdvanceDayAfterMirrorLoot);
        Assert.Equal(2u, run.Day);
        Assert.Equal(1u, run.Hour);
    }

    // ── 5. 双端共享只读接口 GET /api/advisor/encounter-preview ─────────────────────

    [Fact]
    public void T5_AdvisorEncounterPreview_CoversEventPedestalExcludesCombatAndPreservesDynamicText()
    {
        var repo = Shared.Value.Repo;
        var advisor = new AdvisorService(new SessionStore());

        // (a) 带真实存活静态 TSpawnFilterIdList 引用的 EventEncounter（跳过已废弃无目标的 Start Run 占位事件）
        var staticEvent = repo.CardsById.Values.First(c =>
            c.Type == "EventEncounter" &&
            c.SelectionContext?.SpawnContext?.Groups is { Count: > 0 } groups &&
            groups.Any(g => g.Filters?.Any(f =>
                f.Type == "TSpawnFilterIdList" &&
                f.Ids is { Count: > 0 } &&
                f.Ids.Any(id => repo.GetCard(id) != null)) == true));
        var (stEvent, respEvent) = advisor.GetEncounterPreview(null, staticEvent.Id, repo);
        Assert.Equal(200, stEvent);
        Assert.True(respEvent.Ok);
        Assert.True(respEvent.Supported);
        Assert.False(string.IsNullOrWhiteSpace(respEvent.Title));
        Assert.NotEmpty(respEvent.Choices);
        Assert.True(respEvent.Choices.Count <= 24);
        Assert.True(respEvent.TotalChoices >= respEvent.Choices.Count);

        // (b) 动态查询池 EventEncounter -> hasDynamicPool = true
        var dynamicEvent = repo.CardsById.Values.First(c =>
            c.Type == "EventEncounter" &&
            c.SelectionContext?.SpawnContext?.Groups is { Count: > 0 } groups &&
            groups.Any(g => g.Filters?.Any(f => f.Type == "TSpawnFilterQuery") == true));
        var (stDyn, respDyn) = advisor.GetEncounterPreview(null, dynamicEvent.Id, repo);
        Assert.Equal(200, stDyn);
        Assert.True(respDyn.Ok);
        Assert.True(respDyn.Supported);
        Assert.True(respDyn.HasDynamicPool);

        // (c) PedestalEncounter 祭坛支持
        var pedestal = repo.CardsById.Values.First(c => c.Type == "PedestalEncounter");
        var (stPed, respPed) = advisor.GetEncounterPreview(null, pedestal.Id, repo);
        Assert.Equal(200, stPed);
        Assert.True(respPed.Ok);
        Assert.True(respPed.Supported);
        Assert.False(string.IsNullOrWhiteSpace(respPed.Title));
        Assert.False(string.IsNullOrWhiteSpace(respPed.Description));

        // (d) CombatEncounter 自动排除（保留原有野怪胜率预览）
        var combatEnc = repo.CardsById.Values.First(c => c.Type == "CombatEncounter");
        var (stCombat, respCombat) = advisor.GetEncounterPreview(null, combatEnc.Id, repo);
        Assert.Equal(200, stCombat);
        Assert.True(respCombat.Ok);
        Assert.False(respCombat.Supported);

        // (e) 占位符静态解析 + 动态文本友好降级绝不丢句
        var fixedAction = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TActionCardModifyAttribute","Value":{"$type":"TFixedValue","Value":25.0},"AttributeType":"CritChance"}""",
            GameDatabaseLoader.JsonOptions)!;
        var dynamicAction = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TActionPlayerModifyAttribute","Value":{"$type":"TReferenceValuePlayerAttribute","AttributeType":"Gold"},"AttributeType":"HealthMax"}""",
            GameDatabaseLoader.JsonOptions)!;
        var syntheticTpl = new CardTemplate
        {
            Id = "test_enc_placeholder",
            Type = "EncounterStep",
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition { Id = "0", Action = fixedAction },
                ["1"] = new AbilityDefinition { Id = "1", Action = dynamicAction },
            },
        };
        string rendered = AdvisorService.RenderEncounterPreviewText(
            "提高暴击率 {ability.0}%，并获得 {ability.1} 点最大生命值",
            syntheticTpl);
        Assert.Contains("提高暴击率 25%", rendered);
        Assert.Contains("并获得 按当前属性 点最大生命值", rendered);
        Assert.DoesNotContain("{ability.", rendered);
        Assert.DoesNotContain("[?]", rendered);
    }

    // ── 6. BUG-2ZDN：超密 50ms 帧纯视觉动作合流（常规帧不动、结构事件 100% 零丢失） ──

    [Fact]
    public void T6_Bug2Zdn_CoalesceDenseFrameVisualEvents_PreservesNormalFramesAndStructuralEvents()
    {
        // (a) 常规帧（<= 24 条）原样放行
        var normalFrame = new List<ICombatSimEvent>();
        for (int i = 0; i < 24; i++)
        {
            normalFrame.Add(new CombatSimEventEffectExecuted
            {
                ExecutionContextId = $"norm_{i}",
                ActionType = EActionCommandType.CardCharge,
                Source = new InstanceId("card_a"),
            });
        }
        CombatSimConverter.CoalesceDenseFrameVisualEvents(normalFrame);
        Assert.Equal(24, normalFrame.Count);

        // (b) 超密帧（200 条高频视觉动作 + 死亡/沙暴/变形及关联执行/摧毁/奖币结构事件）
        var denseFrame = new List<ICombatSimEvent>();
        for (int i = 0; i < 160; i++)
        {
            denseFrame.Add(new CombatSimEventEffectExecuted
            {
                ExecutionContextId = $"spam_same_{i}",
                ActionType = EActionCommandType.CardCharge,
                Source = new InstanceId("fly_core"),
            });
        }
        for (int i = 0; i < 40; i++)
        {
            denseFrame.Add(new CombatSimEventEffectExecuted
            {
                ExecutionContextId = $"spam_many_{i}",
                ActionType = EActionCommandType.CardHaste,
                Source = new InstanceId($"src_{i}"),
            });
        }

        // 注入全部关键结构事件
        denseFrame.Add(new CombatSimEventSandstormStarted());
        denseFrame.Add(new CombatSimEventMonsterGoldReceived { HealthAmount = 800f });
        denseFrame.Add(new CombatSimEventEffectExecuted
        {
            ExecutionContextId = "tx_ctx_1",
            ActionType = EActionCommandType.CardModifyAttribute,
            Source = new InstanceId("fly_core"),
        });
        denseFrame.Add(new CombatSimEventCardTransformed(
            "tx_ctx_1",
            "orig_card",
            new List<SimEventCardTransformation>
            {
                new SimEventCardTransformation("new_card", Guid.NewGuid().ToString(), ECardType.Item, ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_1),
            }));
        denseFrame.Add(new CombatSimEventEffectExecuted
        {
            ExecutionContextId = "destroy_ctx_1",
            ActionType = EActionCommandType.CardDestroy,
            Source = new InstanceId("fly_core"),
        });
        denseFrame.Add(new CombatSimEventCombatantDied { CombatantId = ECombatantId.Opponent });

        CombatSimConverter.CoalesceDenseFrameVisualEvents(denseFrame);

        // 结构事件 100% 零丢失
        Assert.Contains(denseFrame, e => e is CombatSimEventSandstormStarted);
        Assert.Contains(denseFrame, e => e is CombatSimEventMonsterGoldReceived mg && mg.HealthAmount == 800f);
        Assert.Contains(denseFrame, e => e is CombatSimEventCardTransformed ct && ct.ExecutionContextId == "tx_ctx_1");
        Assert.Contains(denseFrame, e => e is CombatSimEventEffectExecuted ee && ee.ExecutionContextId == "tx_ctx_1");
        Assert.Contains(denseFrame, e => e is CombatSimEventEffectExecuted ee && ee.ActionType == EActionCommandType.CardDestroy);
        Assert.Contains(denseFrame, e => e is CombatSimEventCombatantDied d && d.CombatantId == ECombatantId.Opponent);

        // 高频同源视觉动作严格受每 (Source, ActionType) <= 2 与总视觉上限 <= 32 约束
        int sameSourceCharge = denseFrame.OfType<CombatSimEventEffectExecuted>()
            .Count(e => e.Source == new InstanceId("fly_core") && e.ActionType == EActionCommandType.CardCharge);
        Assert.Equal(2, sameSourceCharge);

        int visualKept = denseFrame.OfType<CombatSimEventEffectExecuted>()
            .Count(e => e.ExecutionContextId != "tx_ctx_1" && e.ActionType != EActionCommandType.CardDestroy);
        Assert.True(visualKept <= CombatSimConverter.DenseFrameMaxTotalVisualEvents);
    }
}
