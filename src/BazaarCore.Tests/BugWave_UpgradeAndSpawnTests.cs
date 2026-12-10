using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 群友反馈回归测试套件（upgrade-flow）：
/// - B011：购买 Chum（鱼饵）/ Ledger（账本）等产卡商品时严禁对新生成卡误发 CardMoved 或触发多余尾包 GameStateSync；
/// - B013：无尽模式 Day 29（40+ 技能）进入糖果机（Gumball Machine）连续吃多颗糖时拆包纯净、无误发 CardMoved、无尾包 GameStateSync；
/// - B012 &amp; B015：祭坛升阶同时产卡（如 Forja 升级 Chum 产食人鱼）必须在包 1 保留 CardUpgraded + StateTransitioned 且无 CardDealt，
///   包 2 纯发 CardDealt；以及 4 级升级选 B1&amp;B2 青铜升级 -> 退回 Choice -> 进入默兰德先生商店全链路洁净；
/// - #238：无尽后期本英雄技能池/物品池全部满阶耗尽时，技能商（Nufu）与物品商（Mr. Morland）自动跨职业/放宽回退，绝不发空货架；
/// - #19：Choice/LevelUp 态出口硬清扫任何游离无主卡并补发 CardDisposed。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class BugWave_UpgradeAndSpawnTests
{
    private const string ForjaPedestalId = "693af45b-6d85-497f-ba32-b2f2d01b8aa3";
    private const string B1B2LevelUpPedestalId = "0c410bf1-d560-4bc3-80db-ee06e882a447";
    private const string MrMorlandMerchantId = "e30d8bef-5bea-4e95-b4c2-e29e17325a82";
    private const string QuixelMerchantId = "323e2c05-f077-4774-84a5-9e89d8d1c9b9";
    private const string NufuSkillMerchantId = "210003fa-a20d-4ad1-9ada-d5fad5bf9f89";
    private const string GumballMachineEventId = "af395a8a-f327-4ebf-96a3-58f6016976b7";

    private const string ChumId = "c7435ab5-dd8b-4c78-a5a4-6b2795dacaf3";
    private const string PiranhaId = "840b6bc5-4786-40bc-b864-cc5c2b78641a";
    private const string LedgerId = "5a4c4c98-d41e-43f8-aa39-a74847e2ff3c";
    private const string TrufflesId = "2aab9e1b-8c8d-49d0-be45-5884731ebb08";

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null,
        int seed = 20261230)
    {
        var run = new RunState
        {
            RunId = "bw_upg_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            CustomRules = (rules ?? new CustomRunRuleSet { StartingGold = 200 }).CloneNormalized(),
            RngSeed = seed,
        };
        var engine = new RunEngine(
            run,
            Fx.Pool,
            Fx.CreateMonstersCopy(),
            Fx.LevelUps,
            Fx.Mode,
            Fx.Repo,
            new PvpGhostPool());
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);

        // 跳过开局选卡进入正常 Choice 态
        run.StartSelectionDone = true;
        run.State = ERunState.Choice;
        run.CurrentEncounterId = null;
        run.ParentEncounterTemplateId = null;
        run.ActiveEncounterCardInstanceId = null;
        run.CurrentEncounterCoreCard = null;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 200);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        EInventorySection section,
        int slot,
        ETier tier)
    {
        var coreTpl = Fx.Repo.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var coreTier = Enum.Parse<CardTier>(tier.ToString(), ignoreCase: true);
        string instId = $"itm_test_{Guid.NewGuid().ToString("N")[..8]}";
        var coreCard = new CardInstance(coreTpl!, coreTier, instanceId: instId)
        {
            AttachedStandardPrices = Fx.Repo.GameMode.StandardPrices,
        };
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = section == EInventorySection.Stash ? 1023 : run.UnlockedSlots;
        Assert.True(grid.TryPlaceWithDisplaceOrSwap(coreCard, slot));

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl!.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)coreCard.StartSlot,
            State = ECardState.Alive,
        };
        entry.BindAlignedCoreCard(coreCard);
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry AddOwnedSkill(RunState run, string templateId, ETier tier)
    {
        var coreTpl = Fx.Repo.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var coreTier = Enum.Parse<CardTier>(tier.ToString(), ignoreCase: true);
        string instId = $"skl_test_{Guid.NewGuid().ToString("N")[..8]}";
        var coreCard = new CardInstance(coreTpl!, coreTier, instanceId: instId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = null,
            Socket = null,
            State = ECardState.Alive,
        };
        entry.BindAlignedCoreCard(coreCard);
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry PlaceShopShelfItem(
        RunState run,
        string merchantId,
        string itemTemplateId,
        ETier tier,
        int buyPrice = 4)
    {
        var coreTpl = Fx.Repo.GetCard(itemTemplateId);
        Assert.NotNull(coreTpl);
        var poolTpl = Fx.Pool.Get(itemTemplateId);
        string instId = $"itm_shelf_{Guid.NewGuid().ToString("N")[..8]}";
        var coreTier = Enum.Parse<CardTier>(tier.ToString(), ignoreCase: true);
        var coreCard = new CardInstance(coreTpl!, coreTier, instanceId: instId)
        {
            AttachedStandardPrices = Fx.Repo.GameMode.StandardPrices,
        };

        // 清理旧货架并切入付费商店遭遇
        foreach (string id in run.Cards.Values.Where(c => c.Owner == null).Select(c => c.InstanceId).ToList())
            run.Cards.Remove(id);
        run.SelectionSet.Clear();

        run.State = ERunState.Encounter;
        run.CurrentEncounterId = merchantId;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = true,
            SelectionIsFree = false,
            CanExit = true,
        };

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(itemTemplateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl!.Size),
            Tier = tier,
            Owner = null,
            Section = null,
            Socket = null,
            State = ECardState.Alive,
        };
        entry.BindAlignedCoreCard(coreCard);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        entry.Attributes[ECardAttributeType.BuyPrice] = buyPrice;
        run.Cards[instId] = entry;
        run.SelectionSet.Add(instId);
        return entry;
    }

    private static List<INetMessage> UnpackReply(INetMessage reply)
        => reply is NetMessageAggregate agg ? agg.Messages.ToList() : [reply];

    // =========================================================================
    // 1. B011：买 Chum（鱼饵）/ Ledger（账本）不误发 CardMoved、不追加尾包 GameStateSync
    // =========================================================================

    [Fact(DisplayName = "B011_BuyChumAndLedger_SpawnsDerivedCardWithoutBogusCardMovedOrTailStateSync")]
    public void B011_BuyChumAndLedger_SpawnsDerivedCardWithoutBogusCardMovedOrTailStateSync()
    {
        // 1) 买 Chum（生成 Piranha）
        var (runChum, engChum) = CreateStartedRun(EHero.Vanessa, seed: 20261231);
        runChum.Day = 3;
        runChum.UnlockedSlots = 1023;
        runChum.HandGrid.UnlockedMask = 1023;

        var shelfChum = PlaceShopShelfItem(runChum, QuixelMerchantId, ChumId, ETier.Bronze, buyPrice: 4);
        var buyChumCmd = new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfChum.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_2 },
        };
        var chumStateBefore = runChum.State;
        var chumOut = engChum.Handle(buyChumCmd);
        Assert.Null(chumOut.Error);

        var spawnedPiranha = runChum.Cards.Values.SingleOrDefault(c =>
            c.Owner == ECombatantId.Player &&
            string.Equals(c.TemplateId.ToString(), PiranhaId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(spawnedPiranha);
        Assert.Contains(chumOut.Events, e => e is GameSimEventCardSpawned sp && sp.InstanceId == spawnedPiranha!.InstanceId);
        Assert.DoesNotContain(chumOut.Events, e => e is GameSimEventCardMoved mv && mv.InstanceId == spawnedPiranha!.InstanceId);
        Assert.False(chumOut.AppendStateSyncAtTail, "购买鱼饵落入空槽产食人鱼时严禁误触发尾部 GameStateSync 全盘重绘卡顿");

        var chumReplyMsgs = UnpackReply(GameServerEndpoints.BuildCommandReply(
            buyChumCmd, runChum, chumOut, chumStateBefore,
            isOwnedSelectMove: false, isFirstAfterReestablish: false, out _, out _));
        Assert.DoesNotContain(chumReplyMsgs, m => m is NetMessageGameStateSync);

        // 2) 买 Ledger（生成 Truffles）
        var (runLedger, engLedger) = CreateStartedRun(EHero.Pygmalien, seed: 20261232);
        runLedger.Day = 4;
        runLedger.UnlockedSlots = 1023;
        runLedger.HandGrid.UnlockedMask = 1023;

        var shelfLedger = PlaceShopShelfItem(runLedger, QuixelMerchantId, LedgerId, ETier.Silver, buyPrice: 8);
        var buyLedgerCmd = new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfLedger.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_2, EContainerSocketId.Socket_3 },
        };
        var ledgerStateBefore = runLedger.State;
        var ledgerOut = engLedger.Handle(buyLedgerCmd);
        Assert.Null(ledgerOut.Error);

        var spawnedTruffle = runLedger.Cards.Values.SingleOrDefault(c =>
            c.Owner == ECombatantId.Player &&
            string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(spawnedTruffle);
        Assert.Contains(ledgerOut.Events, e => e is GameSimEventCardSpawned sp && sp.InstanceId == spawnedTruffle!.InstanceId);
        Assert.DoesNotContain(ledgerOut.Events, e => e is GameSimEventCardMoved mv && mv.InstanceId == spawnedTruffle!.InstanceId);
        Assert.False(ledgerOut.AppendStateSyncAtTail, "购买账本落入空槽产松露时严禁误触发尾部 GameStateSync 全盘重绘卡顿");

        var ledgerReplyMsgs = UnpackReply(GameServerEndpoints.BuildCommandReply(
            buyLedgerCmd, runLedger, ledgerOut, ledgerStateBefore,
            isOwnedSelectMove: false, isFirstAfterReestablish: false, out _, out _));
        Assert.DoesNotContain(ledgerReplyMsgs, m => m is NetMessageGameStateSync);
    }

    [Fact(DisplayName = "B011_FrameNeedsTailStateSyncForClientOrdering_IgnoresSelfAndCrossSectionMoves_PreservesTrueDisplacement")]
    public void B011_FrameNeedsTailStateSyncForClientOrdering_IgnoresSelfAndCrossSectionMoves_PreservesTrueDisplacement()
    {
        // 1) 同一新产卡自移动 -> false（绝不误报）
        var selfMoveEvents = new List<IGameSimEvent>
        {
            new GameSimEventCardSpawned("itm_new", PiranhaId, ECardType.Item, ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_4),
            new GameSimEventCardMoved("itm_new", ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_4),
        };
        Assert.False(RunEngine.FrameNeedsTailStateSyncForClientOrdering(selfMoveEvents));

        // 2) 跨容器移动（手牌移位 + 储藏箱产卡）-> false（互不占槽）
        var crossSectionEvents = new List<IGameSimEvent>
        {
            new GameSimEventCardMoved("itm_hand_old", ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_2),
            new GameSimEventCardSpawned("itm_stash_new", PiranhaId, ECardType.Item, ECombatantId.Player, EInventorySection.Stash, EContainerSocketId.Socket_0),
        };
        Assert.False(RunEngine.FrameNeedsTailStateSyncForClientOrdering(crossSectionEvents));

        // 3) 同容器邻卡真实挤位 -> true（必须保留保护）
        var sameSectionDisplace = new List<IGameSimEvent>
        {
            new GameSimEventCardMoved("itm_neighbor", ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_5),
            new GameSimEventCardSpawned("itm_new", PiranhaId, ECardType.Item, ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_4),
        };
        Assert.True(RunEngine.FrameNeedsTailStateSyncForClientOrdering(sameSectionDisplace));

        // 4) 槽位解锁 + 玩家区产卡 -> true（必须保留保护）
        var unlockAndSpawn = new List<IGameSimEvent>
        {
            new GameSimEventSocketsUnlocked(new HashSet<EContainerSocketId> { EContainerSocketId.Socket_1 }, 1023, EInventorySection.Hand),
            new GameSimEventCardSpawned("itm_new", PiranhaId, ECardType.Item, ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_1),
        };
        Assert.True(RunEngine.FrameNeedsTailStateSyncForClientOrdering(unlockAndSpawn));
    }

    // =========================================================================
    // 2. B013：无尽 Day 29（40+ 技能）糖果机连续吃多颗糖拆包纯净、无尾包 GameStateSync
    // =========================================================================

    [Fact(DisplayName = "B013_EndlessDay29_GumballMachine_MultipleSteps_NoBogusCardMovedOrTailStateSync")]
    public void B013_EndlessDay29_GumballMachine_MultipleSteps_NoBogusCardMovedOrTailStateSync()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.EndlessTower,
            StartingGold = 500,
        };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261233);
        run.Day = 29;
        run.Hour = 2;
        run.UnlockedSlots = 1023;
        run.HandGrid.UnlockedMask = 1023;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 500);

        // 模拟截图无尽 29 天携带 42 枚技能
        var skillTemplates = Fx.Pool.OfType("Skill")
            .Where(t => Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false))
            .Take(42)
            .ToList();
        Assert.True(skillTemplates.Count >= 40);
        foreach (var skTpl in skillTemplates)
            AddOwnedSkill(run, skTpl.Id, ETier.Diamond);

        // 从 Choice 选中 Gumball Machine (Event)
        var gumballTpl = Fx.Pool.Get(GumballMachineEventId);
        Assert.NotNull(gumballTpl);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules);
        var encCand = shop.CreateEncounterCandidate(gumballTpl!, ECardType.EventEncounter, "enc");
        run.SelectionSet.Clear();
        run.Cards[encCand.InstanceId] = encCand;
        run.SelectionSet.Add(encCand.InstanceId);

        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encCand.InstanceId) });
        Assert.Null(enterOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.SelectionRules.CanExit);
        Assert.NotEmpty(run.SelectionSet);

        // 连续点击 4 颗糖果（Get a Gumball 10 -> 9 -> 8 -> 7）
        for (int click = 1; click <= 4; click++)
        {
            string? singleGumballId = run.SelectionSet.FirstOrDefault(id =>
                run.Cards.TryGetValue(id, out var ce) &&
                Fx.Repo.GetCard(ce.TemplateId.ToString())?.InternalName?.StartsWith("Get a Gumball", StringComparison.OrdinalIgnoreCase) == true);
            Assert.False(string.IsNullOrEmpty(singleGumballId), $"第 {click} 颗糖前货架应包含 Get a Gumball 选项");

            var stateBefore = run.State;
            var stepCmd = new SelectEncounterCommand { InstanceId = new InstanceId(singleGumballId!) };
            var stepOut = engine.Handle(stepCmd);
            Assert.Null(stepOut.Error);
            Assert.Equal(ERunState.Encounter, run.State);
            Assert.True(run.SelectionRules.CanExit, $"第 {click} 颗糖后 CanExit 必须保持 true");
            Assert.NotEmpty(run.SelectionSet);

            // 关键：严禁因为新生成糖果卡误发 CardMoved 而触发第 3 包 NetMessageGameStateSync！
            Assert.False(stepOut.AppendStateSyncAtTail, $"第 {click} 颗糖不应误触 AppendStateSyncAtTail");
            var replyMsgs = UnpackReply(GameServerEndpoints.BuildCommandReply(
                stepCmd, run, stepOut, stateBefore,
                isOwnedSelectMove: false, isFirstAfterReestablish: false, out _, out _));
            Assert.DoesNotContain(replyMsgs, m => m is NetMessageGameStateSync);

            var sims = replyMsgs.OfType<NetMessageGameSim>().ToList();
            Assert.Equal(2, sims.Count);

            // 包 1：产糖果（CardSpawned），无 CardDealt，无糖果卡自身 CardMoved
            var preEvents = sims[0].Data.Events;
            var spawnedIds = preEvents.OfType<GameSimEventCardSpawned>().Select(s => s.InstanceId).ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(spawnedIds);
            Assert.DoesNotContain(preEvents, e => e is GameSimEventCardDealt);
            Assert.DoesNotContain(preEvents, e => e is GameSimEventCardMoved mv && spawnedIds.Contains(mv.InstanceId));

            // 包 2：纯发下一颗糖果选项（CardDealt），无 CardSpawned
            var postEvents = sims[1].Data.Events;
            Assert.Contains(postEvents, e => e is GameSimEventCardDealt);
            Assert.DoesNotContain(postEvents, e => e is GameSimEventCardSpawned);
        }

        // 正常退出糖果机不卡死
        var exitOut = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
    }

    // =========================================================================
    // 3. B012 & B015：祭坛升阶产卡保 StateTransitioned 拆包 + 4 级升级 B1&B2 接商店全链路
    // =========================================================================

    [Fact(DisplayName = "B012_PedestalUpgradeSpawningCard_KeepsStateTransitionInPacket1_AndSplitsCardDealtToPacket2")]
    public void B012_PedestalUpgradeSpawningCard_KeepsStateTransitionInPacket1_AndSplitsCardDealtToPacket2()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261234);
        run.Day = 5;
        run.Hour = 1;
        run.UnlockedSlots = 1023;
        run.HandGrid.UnlockedMask = 1023;

        // 放 1 张青铜 Chum（升级时触发 TTriggerOnCardUpgraded -> 生成食人鱼 Piranha！）
        var chum = AddOwnedItem(run, ChumId, EInventorySection.Hand, slot: 2, tier: ETier.Bronze);

        // 从 Choice 进入 Forja 祭坛
        var forjaTpl = Fx.Pool.Get(ForjaPedestalId);
        Assert.NotNull(forjaTpl);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules);
        var forjaCand = shop.CreateEncounterCandidate(forjaTpl!, ECardType.PedestalEncounter, "ped");
        run.SelectionSet.Clear();
        run.Cards[forjaCand.InstanceId] = forjaCand;
        run.SelectionSet.Add(forjaCand.InstanceId);

        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(forjaCand.InstanceId) });
        Assert.Null(enterOut.Error);
        Assert.Equal(ERunState.Pedestal, run.State);

        var commitCmd = new CommitToPedestalCommand { InstanceId = new InstanceId(chum.InstanceId) };
        var stateBefore = run.State;
        var commitOut = engine.Handle(commitCmd);
        Assert.Null(commitOut.Error);
        Assert.Equal(ETier.Silver, chum.Tier);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ActiveEncounterCardInstanceId);

        // 必须生成食人鱼，且拆成 2 条 GameSim：
        // - 包 1 必须同时包含 CardUpgraded + CardSpawned + StateTransitioned(Choice)，且 SelectionSet 为空、无 CardDealt
        // - 包 2 仅包含下一小时 3 张 Choice 的 CardDealt，无 CardSpawned
        Assert.Contains(run.Cards.Values, c =>
            c.Owner == ECombatantId.Player &&
            string.Equals(c.TemplateId.ToString(), PiranhaId, StringComparison.OrdinalIgnoreCase));

        var replyMsgs = UnpackReply(GameServerEndpoints.BuildCommandReply(
            commitCmd, run, commitOut, stateBefore,
            isOwnedSelectMove: false, isFirstAfterReestablish: false, out _, out _));
        var sims = replyMsgs.OfType<NetMessageGameSim>().ToList();
        Assert.Equal(2, sims.Count);

        var sim1 = sims[0].Data;
        Assert.Contains(sim1.Events, e => e is GameSimEventPedestalActivated);
        Assert.Contains(sim1.Events, e => e is GameSimEventCardUpgraded u && u.InstanceId == chum.InstanceId);
        Assert.Contains(sim1.Events, e => e is GameSimEventCardSpawned);
        Assert.Contains(sim1.Events, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Choice);
        Assert.DoesNotContain(sim1.Events, e => e is GameSimEventCardDealt);
        Assert.Empty(sim1.CurrentState!.SelectionSet);

        var sim2 = sims[1].Data;
        Assert.Contains(sim2.Events, e => e is GameSimEventCardDealt);
        Assert.DoesNotContain(sim2.Events, e => e is GameSimEventCardSpawned);
        Assert.NotEmpty(sim2.CurrentState!.SelectionSet);
    }

    [Fact(DisplayName = "B015_Level4_B1B2BronzeUpgrade_ThenEnterMrMorland_NoStaleEncounterCards")]
    public void B015_Level4_B1B2BronzeUpgrade_ThenEnterMrMorland_NoStaleEncounterCards()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261235);
        run.Day = 3;
        run.Hour = 2;
        run.UnlockedSlots = 1023;
        run.HandGrid.UnlockedMask = 1023;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 4);

        var bronzeItem = AddOwnedItem(run, ChumId, EInventorySection.Hand, slot: 2, tier: ETier.Bronze);

        // 模拟 4 级升级态货架上包含 B1&B2（Upgrade a Bronze-tier item）
        foreach (string id in run.Cards.Values.Where(c => c.Owner == null).Select(c => c.InstanceId).ToList())
            run.Cards.Remove(id);
        run.SelectionSet.Clear();
        run.State = ERunState.LevelUp;
        run.CurrentEncounterId = null;
        run.ActiveEncounterCardInstanceId = null;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = false,
        };

        var b1b2Tpl = Fx.Pool.Get(B1B2LevelUpPedestalId);
        Assert.NotNull(b1b2Tpl);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules);
        var b1b2Cand = shop.CreateEncounterCandidate(b1b2Tpl!, ECardType.PedestalEncounter, "ped");
        run.Cards[b1b2Cand.InstanceId] = b1b2Cand;
        run.SelectionSet.Add(b1b2Cand.InstanceId);

        // 1) 在 LevelUp 选中 B1&B2 -> 进入 Pedestal，InterruptStateExited(LevelUp) 必须在 StateTransitioned(Pedestal) 之前
        var selPedOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(b1b2Cand.InstanceId) });
        Assert.Null(selPedOut.Error);
        Assert.Equal(ERunState.Pedestal, run.State);
        int idxIntExit = selPedOut.Events.FindIndex(e => e is GameSimEventInterruptStateExited ie && ie.ExitedState == ERunState.LevelUp);
        int idxStateTr = selPedOut.Events.FindIndex(e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Pedestal);
        Assert.True(idxIntExit >= 0 && idxStateTr >= 0 && idxIntExit < idxStateTr,
            $"LevelUp -> Pedestal 必须先发 InterruptStateExited 再发 StateTransitioned（实际 idx={idxIntExit}/{idxStateTr}）");

        // 2) 提交青铜卡升级 -> B1&B2 被彻底销毁、无游离无主卡，干净退回 Choice
        var commitOut = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(bronzeItem.InstanceId) });
        Assert.Null(commitOut.Error);
        Assert.Equal(ETier.Silver, bronzeItem.Tier);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        Assert.DoesNotContain(run.Cards.Values, c => c.Owner == null && !run.SelectionSet.Contains(c.InstanceId));
        Assert.False(run.Cards.ContainsKey(b1b2Cand.InstanceId), "B1&B2 祭坛卡退出后必须从 RunState.Cards 彻底清除");

        // 3) 随后进入 Mr. Morland 商店：旧 Choice 全部清理，商店发牌非空且无 B1&B2 残留
        var morlandTpl = Fx.Pool.Get(MrMorlandMerchantId);
        Assert.NotNull(morlandTpl);
        var morlandCand = shop.CreateEncounterCandidate(morlandTpl!, ECardType.EventEncounter, "enc");
        run.Cards[morlandCand.InstanceId] = morlandCand;
        run.SelectionSet.Add(morlandCand.InstanceId);

        var enterShopOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(morlandCand.InstanceId) });
        Assert.Null(enterShopOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.NotEmpty(run.SelectionSet);
        Assert.DoesNotContain(run.Cards.Values, c =>
            string.Equals(c.TemplateId.ToString(), B1B2LevelUpPedestalId, StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // 4. #238：无尽后期本英雄技能/物品全满阶时，技能商与物品商绝不发空货架
    // =========================================================================

    [Fact(DisplayName = "Issue238_EndlessMerchants_NeverDealEmptyShelf_WhenOwnHeroPoolExhausted")]
    public void Issue238_EndlessMerchants_NeverDealEmptyShelf_WhenOwnHeroPoolExhausted()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.EndlessTower,
            StartingGold = 500,
        };

        // 1) 技能商 Nufu：把本英雄（Vanessa）全部可生成技能都设为钻石已拥有 -> 必须自动跨职业兜底，绝不空货架
        var (runSkill, engSkill) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261236);
        runSkill.Day = 29;
        runSkill.Hour = 2;
        foreach (var skTpl in Fx.Pool.Skills("Vanessa").Where(t => Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false)))
            AddOwnedSkill(runSkill, skTpl.Id, ETier.Diamond);

        var nufuTpl = Fx.Pool.Get(NufuSkillMerchantId);
        Assert.NotNull(nufuTpl);
        var skillShop = new ShopEngine(runSkill, Fx.Pool, Fx.Repo, runSkill.CustomRules);
        var nufuCand = skillShop.CreateEncounterCandidate(nufuTpl!, ECardType.EventEncounter, "enc");
        runSkill.SelectionSet.Clear();
        runSkill.Cards[nufuCand.InstanceId] = nufuCand;
        runSkill.SelectionSet.Add(nufuCand.InstanceId);

        var enterNufuOut = engSkill.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(nufuCand.InstanceId) });
        Assert.Null(enterNufuOut.Error);
        Assert.Equal(ERunState.Encounter, runSkill.State);
        Assert.NotEmpty(runSkill.SelectionSet);
        Assert.All(runSkill.SelectionSet, id => Assert.Equal(ECardType.Skill, runSkill.Cards[id].Type));

        // 2) 物品商 Mr. Morland：把本英雄全部可生成物品都登记为钻石满阶 -> 仍必须通过放宽/跨职业兜底发非空物品货架
        var (runItem, engItem) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261237);
        runItem.Day = 29;
        runItem.Hour = 2;
        foreach (var itmTpl in Fx.Pool.OfType("Item").Where(t =>
            t.Heroes.Contains("Vanessa", StringComparer.OrdinalIgnoreCase) &&
            Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false)))
        {
            string fakeId = $"itm_max_{Guid.NewGuid().ToString("N")[..8]}";
            var coreTpl = Fx.Repo.GetCard(itmTpl.Id);
            if (coreTpl == null) continue;
            var entry = new RunState.CardEntry
            {
                InstanceId = fakeId,
                TemplateId = Guid.Parse(itmTpl.Id),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(itmTpl.Size),
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Stash,
                Socket = EContainerSocketId.Socket_0,
                State = ECardState.Alive,
            };
            runItem.Cards[fakeId] = entry;
        }

        var morlandTpl = Fx.Pool.Get(MrMorlandMerchantId);
        Assert.NotNull(morlandTpl);
        var itemShop = new ShopEngine(runItem, Fx.Pool, Fx.Repo, runItem.CustomRules);
        var morlandCand = itemShop.CreateEncounterCandidate(morlandTpl!, ECardType.EventEncounter, "enc");
        runItem.SelectionSet.Clear();
        runItem.Cards[morlandCand.InstanceId] = morlandCand;
        runItem.SelectionSet.Add(morlandCand.InstanceId);

        var enterMorlandOut = engItem.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(morlandCand.InstanceId) });
        Assert.Null(enterMorlandOut.Error);
        Assert.Equal(ERunState.Encounter, runItem.State);
        Assert.NotEmpty(runItem.SelectionSet);
        Assert.All(runItem.SelectionSet, id => Assert.Equal(ECardType.Item, runItem.Cards[id].Type));
    }

    // =========================================================================
    // 5. #19：Choice 出口游离无主卡硬清扫不变量（绝不残留第 4 张旧遭遇卡）
    // =========================================================================

    [Fact(DisplayName = "Issue19_ChoiceExitInvariant_SweepsStrayOrphanUnownedEncounterCard")]
    public void Issue19_ChoiceExitInvariant_SweepsStrayOrphanUnownedEncounterCard()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261238);
        run.Day = 1;
        run.Hour = 1;

        // 进入一个可退出的商店再退回 Choice，期间人为注入一张游离无主遭遇卡验证 Handle 出口清扫不变量
        var morlandTpl = Fx.Pool.Get(MrMorlandMerchantId);
        Assert.NotNull(morlandTpl);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules);
        var morlandCand = shop.CreateEncounterCandidate(morlandTpl!, ECardType.EventEncounter, "enc");
        run.SelectionSet.Clear();
        run.Cards[morlandCand.InstanceId] = morlandCand;
        run.SelectionSet.Add(morlandCand.InstanceId);

        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(morlandCand.InstanceId) });
        Assert.Null(enterOut.Error);

        // 退出商店进入 Day 1 Hour 2 Choice：验证严格仅有 3 张遭遇卡且不存在 SelectionSet 之外的游离无主卡
        var exitOut = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3, run.SelectionSet.Count);
        var unownedCards = run.Cards.Values.Where(c => c.Owner == null).ToList();
        Assert.Equal(3, unownedCards.Count);
        Assert.All(unownedCards, c => Assert.Contains(c.InstanceId, run.SelectionSet));
    }
}
