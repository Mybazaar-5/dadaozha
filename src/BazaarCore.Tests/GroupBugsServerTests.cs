using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Diagnostics;
using BazaarServer.Game;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 群友反馈服务端 9 大问题红→绿真行为回归套件（G-01 服务端侧 / G-02 / G-05 / G-06b / G-07 / G-09 / G-11a / G-11b / G-12）：
/// - G-01（#28 服务端侧）：EnsureCoreCard / EncounterStepEngine / ShopEngine 重建 Shiny/Golden 等自光环卡不把自光环或隐含 Multicast=1 烘烤进 PermanentAdd；
/// - G-02（#5979-#5980）：盗贼行会徽章卖出后次日开局独立 0 耗时触发、恶意收购打 Mr. Moo 战后 0 耗时返回、以及 B1&amp;B2 等 ShouldProgressHour=false 奇遇 0 耗时退出；
/// - G-05（MF99367B85F70）：英雄交锋记录（Dabora）自动对齐历史缺失 Custom_8 计数，且极限肉鸽 12 声望不封顶恢复；
/// - G-06b（#5565）：厨师 Jules 8 级 Chef Brolin 选 Add Stove / Add Cooler 均发放 2 个互不相邻冰火槽位（Lv3 仍为 1 个）；
/// - G-07（M1B2BD7DD5427 / M1B7D51AE07E5）：双倍经济 + 极限肉鸽下商店打折绝不反向涨价、叠乘折扣不覆写、AdditiveMult 买价生效；
/// - G-09（M04A078B25DF2 / BUG-THK5）：小芽 Sprout 即使玩家仓库已持有同池掉落物仍稳定产出 5 件不同物品且总槽宽 <= 10；
/// - G-11a（BUG-F2GJ）：镜中世界满手牌领奖落入仓库 + 退出替换集切板时，自动置位 AppendStateSyncAtTail=true 确保客户端立即可见；
/// - G-11b（BUG-QZST &amp; WIRE_W3）：商店/奇遇切换上游完整发射 RerollCostChanged 达成 0 WIRE_W3_REROLL_EVENT_FILL；10 胜/0 声望终局清空残留遭遇且 RunCompleted 先于 StateTransitioned；
/// - G-12（#5568-#5579 &amp; #5754）：万物附魔刷店快速且价格/光环完整同步；完赛奖励同步计入 UnopenedChestCount 且开宝箱正确解析 IncludedChestIDs 与扣减余量。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class GroupBugsServerTests
{
    private const string RepairDroneItemId = "04fc1f55-0618-4766-b40e-fa85f8036b5b";
    private const string FlyingSquirrelItemId = "826bc5e7-6342-4e8b-9143-9090d91453da";
    private const string CutlassItemId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string KatanaItemId = "54f957f2-9522-486b-a7c6-bb234f74846c";

    private const string ThievesGuildMedallionId = "1e48bd28-cd41-49e9-9e22-b44da30ef6be";
    private const string ThievesGuildEventId = "e792b6a6-2f85-4190-8e3c-002d2736d03d";
    private const string ThievesGuildGatherIntelStepId = "ba7b1001-9cd4-4f3d-9117-c757c6195e5e";
    private const string ThievesGuildHostileTakeoverStepId = "dc160547-b18d-4ad5-8e04-f92fddc68a45";
    private const string MrMooCombatId = "72411b58-e99a-44a9-a43f-9767896c7508";

    private const string DaboraEventId = "5ea96339-6c5e-42b4-bc5f-028b780348e0";
    private const string DaboraHeroicEncountersStepId = "a7c9181b-6fa5-48b8-a870-90a9c054dc1d";

    private const string ChefBrolinLevelUpId = "7a4f9be7-9132-45a2-9885-6f2ce40a59be";
    private const string ChefBrolinLevelUp2Id = "9c832828-fbc9-4b89-841b-2c2247bdc3a6";
    private const string AddStoveStepId = "b8252f75-a642-4db9-9c8a-2870bf77ae47";
    private const string AddCoolerStepId = "90f42a83-a3db-47dc-a8b0-6f62bffa62d5";
    private const string Add2StovesStepId = "03a51934-8da0-4c3c-adad-13d5e9827026";
    private const string Add2CoolersStepId = "7d1e8b19-c7f6-4fcd-aebd-b8ffe9c15e12";

    private const string AilaMerchantId = "dc12f4bd-6c33-41f0-b7ad-d62a0be09a47";
    private const string SproutEventId = "5e1ac00b-1abc-44cb-8f9c-6755327580c5";
    private const string SproutBrowseNormallyStepId = "45d2497a-bac1-4319-acb0-94d2cace98b1";
    private const string ClamShellBracerItemId = "4e8c7da4-c9e8-4e04-98a8-ac67a2d493fe";
    private const string SuncrestOfTheDeepItemId = "570f5622-89f3-4ef8-8b00-cb88a5aeb5cb";

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null,
        int seed = 20261220,
        EPlayMode playMode = EPlayMode.Unranked,
        AccountStore? accounts = null,
        Persistence? db = null,
        CardPool? poolOverride = null,
        GameDataRepository? repoOverride = null)
    {
        var pool = poolOverride ?? Fx.Pool;
        var repo = repoOverride ?? Fx.Repo;
        var run = new RunState
        {
            RunId = "gbs_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = playMode,
            CustomRules = (rules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
        };
        var engine = new RunEngine(
            run,
            pool,
            Fx.CreateMonstersCopy(),
            Fx.LevelUps,
            Fx.Mode,
            repo,
            Fx.Ghosts,
            archetypeIndex: Fx.ArchetypeIndex,
            accounts: accounts,
            db: db);
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        int startSlot,
        string? enchantment = null,
        GameDataRepository? repoOverride = null,
        CardPool? poolOverride = null)
    {
        var repo = repoOverride ?? Fx.Repo;
        var pool = poolOverride ?? Fx.Pool;
        var coreTpl = repo.GetCard(templateId);
        Assert.NotNull(coreTpl);
        string instId = "itm_" + Guid.NewGuid().ToString("N")[..10];
        var core = new CardInstance(coreTpl!, ShopEngine.ToCoreTier(tier), enchantment, instId);
        PlayerLayerModifierBridge.SetAttachedStandardPrices(core, repo.GameMode.StandardPrices);

        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = section == EInventorySection.Stash ? (ushort)1023 : run.UnlockedSlots;
        Assert.True(grid.TryPlaceOrShift(core, startSlot), $"测试摆放 {coreTpl!.InternalName} @ {section}:{startSlot} 失败");

        EEnchantmentType? enchEnum = !string.IsNullOrWhiteSpace(enchantment)
            && Enum.TryParse<EEnchantmentType>(enchantment, true, out var parsed)
            ? parsed
            : null;
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(coreTpl.Id),
            Type = ECardType.Item,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)Math.Clamp(core.StartSlot, 0, 9),
            Tier = tier,
            Size = ShopEngine.ParseSize(core.EffectiveSize.ToString()),
            Enchantment = enchEnum,
            State = ECardState.Alive,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounter(
        RunState run,
        string encounterId,
        uint day,
        uint hour,
        CardPool? poolOverride = null,
        GameDataRepository? repoOverride = null)
    {
        var pool = poolOverride ?? Fx.Pool;
        var repo = repoOverride ?? Fx.Repo;
        var tpl = pool.Get(encounterId);
        Assert.NotNull(tpl);

        run.StartSelectionDone = true;
        run.Day = day;
        run.Hour = hour;
        run.State = ERunState.Choice;
        run.CurrentEncounterId = null;
        run.ParentEncounterTemplateId = null;
        run.ActiveEncounterCardInstanceId = null;
        run.CurrentEncounterCoreCard = null;
        run.SelectionSet.Clear();

        var shop = new ShopEngine(run, pool, repo, run.CustomRules, Fx.ArchetypeIndex);
        var cardType = ShopEngine.ParseCardType(tpl!.Type);
        var cand = shop.CreateEncounterCandidate(tpl, cardType, "enc");
        run.Cards[cand.InstanceId] = cand;
        run.SelectionSet.Add(cand.InstanceId);
        return cand;
    }

    private static void AdvanceToNextDayViaPlay(RunState run, RunEngine engine, uint targetDay)
    {
        int guard = 0;
        while (run.Day < targetDay && guard++ < 40)
        {
            if (run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat)
                break;

            if (run.State == ERunState.Choice)
            {
                Assert.NotEmpty(run.SelectionSet);
                string pick = run.SelectionSet.First();
                var sel = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pick) });
                Assert.Null(sel.Error);
                continue;
            }

            if (run.State == ERunState.LevelUp)
            {
                var ex = engine.Handle(new ExitCurrentStateCommand());
                if (ex.Error != null && run.SelectionSet.Count > 0)
                {
                    var pick = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) });
                    Assert.Null(pick.Error);
                }
                continue;
            }

            if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
            {
                var ex = engine.Handle(new ExitCurrentStateCommand());
                if (ex.Error != null && run.SelectionSet.Count > 0)
                {
                    var pick = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) });
                    Assert.Null(pick.Error);
                }
                continue;
            }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-01（#28 服务端侧）：Shiny/Golden 自光环卡重建绝不烘烤进 PermanentAdd
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G01_ServerCoreCardRebuild_ShinyAndGolden_DoesNotBakeSelfAuraIntoPermanentAdd()
    {
        var rules = new CustomRunRuleSet();
        rules.MutatorIds.Add(MutatorCatalog.DoubleEconomy);
        var (run, engine) = CreateStartedRun(EHero.Dooley, rules, seed: 20260101);
        run.StartSelectionDone = true;
        run.Day = 4;
        run.Hour = 2;
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandGrid.UnlockedMask = 0b11_1111_1111;

        // Repair Drone 无显式 Multicast 基础键，仅靠隐含主动 Multicast=1 + Shiny 自身附魔光环 +1 => Multicast=2
        var shinyDrone = AddOwnedItem(run, RepairDroneItemId, ETier.Gold, EInventorySection.Hand, startSlot: 0, enchantment: "Shiny");
        // Flying Squirrel + Golden 附魔 + DoubleEconomy：验证 SellPrice 重建不会二次翻倍
        var goldenSquirrel = AddOwnedItem(run, FlyingSquirrelItemId, ETier.Silver, EInventorySection.Hand, startSlot: 4, enchantment: "Golden");

        // 触发一次常规同步，让 Entry.Attributes 填满含自光环后的终值（Multicast=2, Golden SellPrice）
        var syncMove = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(shinyDrone.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_1],
        });
        Assert.Null(syncMove.Error);

        Assert.Equal(2, shinyDrone.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 0));
        int baselineGoldenSell = goldenSquirrel.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0);
        Assert.True(baselineGoldenSell > 0);

        // 反复模拟读档/重连清空 CoreCard 后，交替走 RunEngine.EnsureCoreCard（移卡）与 EncounterStepEngine.EnsureSyncedCoreCard（步骤）
        for (int round = 0; round < 3; round++)
        {
            shinyDrone.CoreCard = null;
            goldenSquirrel.CoreCard = null;

            var targetSocket = round % 2 == 0 ? EContainerSocketId.Socket_0 : EContainerSocketId.Socket_1;
            var mv = engine.Handle(new MoveItemCommand
            {
                InstanceId = new InstanceId(shinyDrone.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = [targetSocket],
            });
            Assert.Null(mv.Error);

            Assert.NotNull(shinyDrone.CoreCard);
            Assert.Equal(0.0, shinyDrone.CoreCard!.PermanentAdd.GetValueOrDefault("Multicast", 0.0), 6);
            Assert.Equal(2, shinyDrone.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 0));

            Assert.NotNull(goldenSquirrel.CoreCard);
            Assert.Equal(0.0, goldenSquirrel.CoreCard!.PermanentAdd.GetValueOrDefault("SellPrice", 0.0), 6);
            Assert.Equal(baselineGoldenSell, goldenSquirrel.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0));

            // 同样验证 EncounterStepEngine.EnsureSyncedCoreCard 路径
            shinyDrone.CoreCard = null;
            var stepEngine = new EncounterStepEngine(run, Fx.Pool, Fx.Repo, new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex), new Random(100 + round));
            var ensureMethod = typeof(EncounterStepEngine).GetMethod("EnsureSyncedCoreCard", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(ensureMethod);
            var rebuilt = (CardInstance?)ensureMethod!.Invoke(stepEngine, [shinyDrone]);
            Assert.NotNull(rebuilt);
            Assert.Equal(0.0, rebuilt!.PermanentAdd.GetValueOrDefault("Multicast", 0.0), 6);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-02（#5979-#5980）：盗贼行会卖徽章次日 0 耗时独立触发 + 恶意收购打 Mr. Moo 0 耗时
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G02_ThievesGuild_SoldMedallion_TriggersIndependentZeroHourEventNextDay()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20260201);
        run.StartSelectionDone = true;
        // 给玩家高血量与武器确保顺利推进到 Day 2
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 5000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 5000);
        AddOwnedItem(run, KatanaItemId, ETier.Diamond, EInventorySection.Hand, startSlot: 2);

        // Day 1 持有并卖出盗贼行会徽章
        Assert.Contains(ThievesGuildEventId, run.ExclusionSet);
        var medallion = AddOwnedItem(run, ThievesGuildMedallionId, ETier.Legendary, EInventorySection.Stash, startSlot: 0);
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(medallion.InstanceId) });
        Assert.Null(sellOut.Error);

        Assert.True(run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_12, 0) > 0,
            "卖出盗贼行会徽章后 Custom_12 应递增");
        Assert.DoesNotContain(ThievesGuildEventId, run.ExclusionSet);

        // 真实走完 Day 1 推进到 Day 2
        AdvanceToNextDayViaPlay(run, engine, targetDay: 2);
        Assert.Equal(2u, run.Day);
        Assert.Equal(1u, run.Hour);

        // Day 2 开局 Hour 1 必须自动进入独立的 Thieves Guild 遭遇（0 耗时，未跳到 Hour 2）
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(ThievesGuildEventId, run.CurrentEncounterId, ignoreCase: true);
        Assert.Equal(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_12, 0));
        Assert.Contains(ThievesGuildEventId, run.ExclusionSet);

        // 在盗贼行会中任选 Gather Intel 子步后退出，必须回到 Day 2 Hour 1 的正常 Choice（0 小时消耗）
        var gatherStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), ThievesGuildGatherIntelStepId, StringComparison.OrdinalIgnoreCase))
            ?? run.Cards[run.SelectionSet.First()];
        var stepOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(gatherStep.InstanceId) });
        Assert.Null(stepOut.Error);

        if (run.State is ERunState.Encounter or ERunState.Loot or ERunState.Pedestal)
        {
            var exitOut = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitOut.Error);
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(2u, run.Day);
        Assert.Equal(1u, run.Hour);
    }

    [Fact]
    public void G02_ThievesGuild_HostileTakeover_MrMooCombat_ConsumesZeroHours()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20260202);
        run.StartSelectionDone = true;
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 50000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 50000);
        AddOwnedItem(run, KatanaItemId, ETier.Diamond, EInventorySection.Hand, startSlot: 0);
        AddOwnedItem(run, CutlassItemId, ETier.Diamond, EInventorySection.Hand, startSlot: 2);

        // 注入 Day 5 Hour 2 的 Thieves Guild 遭遇并进入
        run.ExclusionSet.Remove(ThievesGuildEventId);
        var tgCand = InjectChoiceEncounter(run, ThievesGuildEventId, day: 5, hour: 2);
        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(tgCand.InstanceId) });
        Assert.Null(enterOut.Error);
        Assert.Equal(ThievesGuildEventId, run.CurrentEncounterId, ignoreCase: true);

        // 选择 Hostile Takeover（通过 TActionGameDealCards 将 Mr. Moo 战斗卡发至当前货架）
        var hostileStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), ThievesGuildHostileTakeoverStepId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(hostileStep);

        var dealMooOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(hostileStep!.InstanceId) });
        Assert.Null(dealMooOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);

        // 点击货架上刷出的 Mr. Moo 战斗卡开打
        var mrMooCard = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), MrMooCombatId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(mrMooCard);

        var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(mrMooCard!.InstanceId) });
        Assert.Null(fightOut.Error);

        // 若打完 Mr. Moo 进入 Loot 货架，退出 Loot 返回 Choice
        if (run.State == ERunState.Loot)
        {
            var exitLoot = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitLoot.Error);
        }
        // 处理可能产生的升级弹窗
        int guard = 0;
        while (run.State == ERunState.LevelUp && guard++ < 5)
        {
            var ex = engine.Handle(new ExitCurrentStateCommand());
            if (ex.Error != null && run.SelectionSet.Count > 0)
                Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) }).Error);
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(5u, run.Day);
        Assert.Equal(2u, run.Hour);
        Assert.False(run.ZeroHourReturnAfterCombat);
    }

    [Fact]
    public void G02_ZeroHourRootEncounter_B1B2_ExitsWithoutConsumingHour()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20260203);
        // S21 已删除 B1B2ZeroHourEventId (1b164a15)，改用现存 ShouldProgressHour=false 根遭遇 Thieves Guild (e792b6a6)
        var zeroHourCand = InjectChoiceEncounter(run, ThievesGuildEventId, day: 3, hour: 3);

        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(zeroHourCand.InstanceId) });
        Assert.Null(enterOut.Error);

        if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
        {
            var exitOut = engine.Handle(new ExitCurrentStateCommand());
            if (exitOut.Error != null && run.SelectionSet.Count > 0)
            {
                Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) }).Error);
                if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
                    Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            }
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3u, run.Day);
        Assert.Equal(3u, run.Hour);
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-05（MF99367B85F70）：英雄交锋记录 Custom_8 缺失自愈 + 极限肉鸽 12 声望不封顶
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G05_DaboraHeroicEncounters_SyncsCustom8FromDefeats_AndNeverCapsExtremeRoguelikeAt12()
    {
        // A. 常规局：Defeats=2 但历史存档缺失 Custom_8（或误置 0）
        {
            var (run, _) = CreateStartedRun(EHero.Vanessa, seed: 20260501);
            run.Defeats = 2;
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 8);
            run.BasePlayerAttributes.Remove("Custom_8");
            run.PlayerAttributes.Remove(EPlayerAttributeType.Custom_8);

            // 模拟序列化读档恢复（纯反序列化不破坏快照幂等；进入快照出口/RunEngine 接管时立即自愈对齐 Custom_8）
            string json = RunSnapshotSerializer.Serialize(run);
            var restored = RunSnapshotSerializer.Deserialize(json, Fx.Repo);

            var snap = restored.BuildSnapshot(updateWireTracking: false);
            Assert.Equal(2, snap.Player.Attributes.GetValueOrDefault(EPlayerAttributeType.Custom_8, 0));
            Assert.Equal(2, restored.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_8, 0));

            var restoredEngine = new RunEngine(restored, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts);
            var dabora = InjectChoiceEncounter(restored, DaboraEventId, day: 5, hour: 2);
            Assert.Null(restoredEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(dabora.InstanceId) }).Error);

            var heroicStep = restored.SelectionSet
                .Select(id => restored.Cards[id])
                .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), DaboraHeroicEncountersStepId, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(heroicStep);

            int prestigeBefore = restored.PlayerAttributes[EPlayerAttributeType.Prestige];
            Assert.Null(restoredEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(heroicStep!.InstanceId) }).Error);
            int prestigeAfter = restored.PlayerAttributes[EPlayerAttributeType.Prestige];
            Assert.Equal(prestigeBefore + 4, prestigeAfter);
        }

        // B. 极限肉鸽（StartingPrestige=12）：输 2 场 PvP 后掉到 10 声望，选英雄交锋记录应恢复 +4 至 14（绝不封顶在 12）
        {
            var extremeRules = CustomRunRuleSet.CreatePreset(EGameModePreset.ExtremeRoguelike);
            Assert.Equal(12, extremeRules.StartingPrestige);

            var (run, engine) = CreateStartedRun(EHero.Vanessa, rules: extremeRules, seed: 20260502);
            run.Defeats = 2;
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 10);
            run.EnsurePvpDefeatCounterSynced();

            var dabora = InjectChoiceEncounter(run, DaboraEventId, day: 6, hour: 2);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(dabora.InstanceId) }).Error);

            var heroicStep = run.SelectionSet
                .Select(id => run.Cards[id])
                .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), DaboraHeroicEncountersStepId, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(heroicStep);

            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(heroicStep!.InstanceId) }).Error);
            Assert.Equal(14, run.PlayerAttributes[EPlayerAttributeType.Prestige]);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-06b（#5565）：厨师 Jules 8 级 Chef Brolin 选高温炉 / 冷藏箱均实际发放 2 个
    // ════════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData(AddStoveStepId, Add2StovesStepId, 20260601)]
    [InlineData(AddCoolerStepId, Add2CoolersStepId, 20260602)]
    public void G06b_JulesLv8ChefBrolin_GrantsTwoIsolatedSockets(string lv3StepTemplateId, string lv8StepTemplateId, int seed)
    {
        var (run, engine) = CreateStartedRun(EHero.Jules, seed: seed);
        int initialSockets = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect);
        Assert.Equal(1, initialSockets);

        int xpToLv8 = Fx.Mode.ExperiencePerLevel * 7;
        Assert.Null(engine.Handle(new CheatCommand { Args = ["exp", xpToLv8.ToString()] }).Error);
        Assert.Equal(8, run.PlayerAttributes[EPlayerAttributeType.Level]);

        int lv3Delta = 0;
        int lv8Delta = 0;
        int lv8SpawnedSocketEvents = 0;
        int guard = 0;
        while (guard++ < 35)
        {
            if (run.State == ERunState.Choice)
            {
                var sel = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) });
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
                        string.Equals(c.TemplateId.ToString(), ChefBrolinLevelUpId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(c.TemplateId.ToString(), ChefBrolinLevelUp2Id, StringComparison.OrdinalIgnoreCase));

                if (brolin != null)
                {
                    int beforeCount = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect);
                    bool isLv8 = beforeCount >= 2;
                    string expectedBrolinEncId = isLv8 ? ChefBrolinLevelUp2Id : ChefBrolinLevelUpId;
                    string expectedStepId = isLv8 ? lv8StepTemplateId : lv3StepTemplateId;
                    Assert.Equal(expectedBrolinEncId, brolin.TemplateId.ToString(), ignoreCase: true);

                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(brolin.InstanceId) }).Error);
                    var stepCard = run.SelectionSet
                        .Select(id => run.Cards[id])
                        .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), expectedStepId, StringComparison.OrdinalIgnoreCase));
                    Assert.NotNull(stepCard);

                    var pickOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepCard!.InstanceId) });
                    Assert.Null(pickOut.Error);

                    int afterCount = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect);
                    int delta = afterCount - beforeCount;
                    if (!isLv8)
                    {
                        lv3Delta = delta;
                    }
                    else
                    {
                        lv8Delta = delta;
                        var allEvs = new List<IGameSimEvent>();
                        if (pickOut.PreSplitGameSim?.Events != null) allEvs.AddRange(pickOut.PreSplitGameSim.Events);
                        allEvs.AddRange(pickOut.Events);
                        if (pickOut.SecondaryGameSimEvents != null) allEvs.AddRange(pickOut.SecondaryGameSimEvents);
                        lv8SpawnedSocketEvents = allEvs.OfType<GameSimEventCardSpawned>()
                            .Count(sp => run.Cards.TryGetValue(sp.InstanceId, out var ce) && ce.Type == ECardType.SocketEffect);
                        break;
                    }
                    continue;
                }

                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
                continue;
            }

            if (run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
            {
                var ex = engine.Handle(new ExitCurrentStateCommand());
                if (ex.Error != null && run.SelectionSet.Count > 0)
                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) }).Error);
            }
        }

        Assert.Equal(1, lv3Delta);
        Assert.Equal(2, lv8Delta);
        Assert.True(lv8SpawnedSocketEvents >= 2, $"Lv8 Chef Brolin 应发射 >=2 个 SocketEffect 的 CardSpawned，实际={lv8SpawnedSocketEvents}");

        var slots = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect && c.Socket.HasValue)
            .Select(c => (int)c.Socket!.Value)
            .OrderBy(s => s)
            .ToList();
        Assert.Equal(4, slots.Count);
        Assert.Equal(4, slots.Distinct().Count());
        for (int i = 1; i < slots.Count; i++)
            Assert.True(slots[i] - slots[i - 1] >= 2, $"4 个冰火槽位必须互不相邻，实际=[{string.Join(",", slots)}]");
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-07（M1B2BD7DD5427 / M1B7D51AE07E5）：双倍经济 + 极限肉鸽打折必更便宜
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G07_DoubleEconomyAndExtremeRoguelike_DiscountNeverIncreasesPrice_AndAdditiveMultWorks()
    {
        var rules = CustomRunRuleSet.CreatePreset(EGameModePreset.ExtremeRoguelike);
        rules.MutatorIds.Add(MutatorCatalog.DoubleEconomy);
        Assert.True(rules.ShopPriceMultiplier > 1.0);

        var (run, _) = CreateStartedRun(EHero.Vanessa, rules: rules, seed: 20260701);
        run.Day = 5;
        run.Hour = 2;
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);

        int checkedItems = 0;
        for (int seed = 1; seed <= 10; seed++)
        {
            shop.DealEncounterShelf(AilaMerchantId, isReroll: false, playerState: null, ownedMaxTiers: null, customRules: run.CustomRules, archetypeIndex: Fx.ArchetypeIndex, applySyntheticDiscounts: false);
            foreach (string id in run.SelectionSet)
            {
                var entry = run.Cards[id];
                if (entry.Type != ECardType.Item || entry.CoreCard == null) continue;
                int priceBefore = entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
                if (priceBefore < 3) continue;
                checkedItems++;

                // 第一次 25% 折扣：必须严格降价，绝不能出现 8 -> 9 反向涨价
                var info1 = shop.ApplyMerchantItemDiscount(entry, discountPercent: 25);
                Assert.NotNull(info1);
                int priceAfter1 = entry.Attributes[ECardAttributeType.BuyPrice];
                Assert.True(priceAfter1 < priceBefore,
                    $"打 75 折后价格必须严格低于原价：before={priceBefore}, after={priceAfter1} ({entry.TemplateId})");
                Assert.Equal(priceAfter1, RunState.ComputeCardBuyPrice(entry, entry.CoreCard, Fx.Repo.GameMode.StandardPrices));

                // 第二次叠加 25% 折扣：应叠乘 HourMult["BuyPrice"] 而非覆写，折后价绝不回弹涨价
                double multAfter1 = entry.CoreCard.HourMult.GetValueOrDefault("BuyPrice", 1.0);
                var info2 = shop.ApplyMerchantItemDiscount(entry, discountPercent: 25);
                if (info2 != null)
                {
                    int priceAfter2 = entry.Attributes[ECardAttributeType.BuyPrice];
                    Assert.True(priceAfter2 < priceAfter1,
                        $"二次叠加折扣后必须更便宜：after1={priceAfter1}, after2={priceAfter2}");
                    Assert.True(entry.CoreCard.HourMult.GetValueOrDefault("BuyPrice", 1.0) < multAfter1);
                }
            }
        }
        Assert.True(checkedItems >= 10, "应至少校验 10 件价格 >= 3 的商店物品");

        // 校验 ComputeCardBuyPrice 完整纳入 HourAdditiveMult["BuyPrice"]（如 -0.25 光环/海克斯减价）
        var katanaTpl = Fx.Repo.GetCard(KatanaItemId)!;
        var coreCard = new CardInstance(katanaTpl, CardTier.Gold, null, "g07_addmult");
        PlayerLayerModifierBridge.SetAttachedStandardPrices(coreCard, Fx.Repo.GameMode.StandardPrices);
        var entryCheck = new RunState.CardEntry
        {
            InstanceId = coreCard.InstanceId,
            TemplateId = Guid.Parse(KatanaItemId),
            Type = ECardType.Item,
            Tier = ETier.Gold,
            Size = ECardSize.Medium,
            CoreCard = coreCard,
        };
        int normalBuy = RunState.ComputeCardBuyPrice(entryCheck, coreCard, Fx.Repo.GameMode.StandardPrices);
        coreCard.HourAdditiveMult["BuyPrice"] = -0.25;
        int reducedBuy = RunState.ComputeCardBuyPrice(entryCheck, coreCard, Fx.Repo.GameMode.StandardPrices);
        Assert.True(reducedBuy < normalBuy, $"HourAdditiveMult=-0.25 必须真实降价：normal={normalBuy}, reduced={reducedBuy}");
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-09（M04A078B25DF2 / BUG-THK5）：小芽 Sprout 必给 5 件物品且不被仓库已有掉落物过滤
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G09_SproutEncounter_AlwaysDealsFiveDistinctItems_EvenWhenStashOwnsLoot()
    {
        for (int i = 0; i < 30; i++)
        {
            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20260900 + i);
            run.StartSelectionDone = true;
            run.Day = 7;
            run.Hour = 3;

            // 模拟群友实况：玩家仓库已提前持有 Diamond 级小芽同池掉落物（Clam Shell Bracer + Suncrest of the Deep）
            AddOwnedItem(run, ClamShellBracerItemId, ETier.Diamond, EInventorySection.Stash, startSlot: 0);
            AddOwnedItem(run, SuncrestOfTheDeepItemId, ETier.Diamond, EInventorySection.Stash, startSlot: 2);

            var sproutCand = InjectChoiceEncounter(run, SproutEventId, day: 7, hour: 3);
            var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(sproutCand.InstanceId) });
            Assert.Null(enterOut.Error);

            // 若进入 Sprout 先出分支步骤（Browse Normally），点选 Browse Normally 展开货架
            var browseStep = run.SelectionSet
                .Select(id => run.Cards[id])
                .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), SproutBrowseNormallyStepId, StringComparison.OrdinalIgnoreCase));
            if (browseStep != null)
            {
                var browseOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(browseStep.InstanceId) });
                Assert.Null(browseOut.Error);
            }

            var dealtItems = run.SelectionSet
                .Select(id => run.Cards[id])
                .Where(c => c.Type == ECardType.Item)
                .ToList();

            Assert.Equal(5, dealtItems.Count);
            Assert.Equal(5, dealtItems.Select(c => c.TemplateId).Distinct().Count());

            int totalWidth = dealtItems.Sum(c => c.Size switch
            {
                ECardSize.Small => 1,
                ECardSize.Large => 3,
                _ => 2,
            });
            Assert.True(totalWidth <= 10, $"seed={20260900 + i} 小芽 5 件物品总槽宽超限：{totalWidth}");
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-11a（BUG-F2GJ）：镜中世界满手牌领奖进 Stash + 切板退出替换集必须尾挂 GameStateSync
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G11a_MirrorWorldClaimReplicator_FullHandSpawnsToStash_AppendsStateSyncAtTail()
    {
        string modsRoot = Path.Combine(Fx.MainRepoRoot, "mods");
        string modDir = Path.Combine(modsRoot, "mirror-world");
        Assert.True(Directory.Exists(modDir), $"找不到内置 mirror-world Mod：{modDir}");

        var scanIssues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(modDir, "mirror-world", scanIssues);
        Assert.NotNull(pkg);

        var registry = ModRegistry.CreateIsolated(Fx.Repo, Fx.CreateValidCardIdsCopy());
        var loadReport = registry.LoadPackages([pkg!], modsRoot, Fx.Repo, Fx.CreateValidCardIdsCopy(), keepPreviousOnError: false);
        Assert.True(loadReport.Succeeded, string.Join(" | ", loadReport.Issues.Select(i => $"{i.Code}:{i.Message}")));

        var mergedRepo = registry.ActiveRepository;
        var mergedPool = Fx.Pool.CreateIsolatedOverlay(mergedRepo, registry.VisualBindingsByCustomId);

        var (run, engine) = CreateStartedRun(
            EHero.Vanessa,
            seed: 20261101,
            poolOverride: mergedPool,
            repoOverride: mergedRepo);
        run.StartSelectionDone = true;
        run.Day = 5;
        run.Hour = 2;
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandGrid.UnlockedMask = 0b11_1111_1111;

        // 将手牌 10/10 填满（5 把 2 格 Katana），迫使领奖物品 mirror-world:item_mirror_replicator 落入 Stash
        for (int slot = 0; slot < 10; slot += 2)
            AddOwnedItem(run, KatanaItemId, ETier.Bronze, EInventorySection.Hand, startSlot: slot, repoOverride: mergedRepo, poolOverride: mergedPool);

        // 模拟镜中对决战后宝库领奖上下文（带 CurrentBoardId + ActiveReplacementSetId + step_claim_replicator）
        const string claimStepId = "mirror-world:step_claim_replicator";
        const string replicatorId = "mirror-world:item_mirror_replicator";
        var stepTpl = mergedPool.Get(claimStepId);
        Assert.NotNull(stepTpl);

        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "mirror-world:enc_mirror_vault";
        run.CurrentBoardId = "mirror-world:board_mirror_realm";
        run.ActiveReplacementSetId = "mirror-world:repset_mirror_realm";
        run.SelectionRules = new TSelectionContextRules { CanExit = true, CanSelectMultiple = false, SelectionIsFree = true };
        run.SelectionSet.Clear();

        var shop = new ShopEngine(run, mergedPool, mergedRepo, run.CustomRules, Fx.ArchetypeIndex);
        var claimEntry = shop.CreateEncounterCandidate(stepTpl!, ECardType.EncounterStep, "step");
        run.Cards[claimEntry.InstanceId] = claimEntry;
        run.SelectionSet.Add(claimEntry.InstanceId);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(claimEntry.InstanceId) });
        Assert.Null(outcome.Error);

        // 1. 物品必须已真实入账到玩家仓库 Stash
        var spawnedReplicator = run.Cards.Values.FirstOrDefault(c =>
            c.Owner == ECombatantId.Player
            && string.Equals(RunState.ResolveCoreTemplateId(c), replicatorId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(spawnedReplicator);
        Assert.Equal(EInventorySection.Stash, spawnedReplicator!.Section);

        // 2. 协议事件流必须携带对应 CardSpawned
        var allEvents = new List<IGameSimEvent>();
        if (outcome.PreSplitGameSim?.Events != null) allEvents.AddRange(outcome.PreSplitGameSim.Events);
        allEvents.AddRange(outcome.Events);
        if (outcome.SecondaryGameSimEvents != null) allEvents.AddRange(outcome.SecondaryGameSimEvents);
        Assert.Contains(allEvents.OfType<GameSimEventCardSpawned>(), sp => sp.InstanceId == spawnedReplicator.InstanceId);

        // 3. 核心防丢卡契约：拆包/切板伴随仓库自定义卡生成时必须置位 AppendStateSyncAtTail=true
        Assert.True(outcome.AppendStateSyncAtTail,
            "镜中对决领奖落入仓库并切板退出替换集时必须 AppendStateSyncAtTail=true，防止客户端点了没给、重进才有");
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-11b（BUG-QZST & WIRE_W3）：0 WIRE_W3_REROLL_EVENT_FILL + 终局顺序与脏状态清零
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G11b_MerchantAndEncounterTransitions_EmitUpstreamRerollCostChanged_WithZeroWireW3Fill()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_gbs_w3_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var prevRecorder = FlightRecorderService.Current;
        var recorder = new FlightRecorderService(tempDir);
        FlightRecorderService.Current = recorder;
        try
        {
            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261110);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 100);

            // 1. Choice -> 可刷新商店（Aila）：上游应直接发 RerollCostChanged
            var aila = InjectChoiceEncounter(run, AilaMerchantId, day: 4, hour: 1);
            var enterShop = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(aila.InstanceId) });
            Assert.Null(enterShop.Error);

            // 2. 商店内刷新（Encounter -> Encounter，可能耗尽刷新次数）
            var rerollOut = engine.Handle(new RerollCommand());
            Assert.Null(rerollOut.Error);

            // 3. 退回 Choice -> 再进入不可刷新奇遇（Dabora）
            var exitShop = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitShop.Error);

            var dabora = InjectChoiceEncounter(run, DaboraEventId, day: 4, hour: 2);
            var enterEvent = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(dabora.InstanceId) });
            Assert.Null(enterEvent.Error);

            // 4. 在真实带有有效刷新能力的商店上下文中直接切入不可刷新遭遇（同态 Encounter -> Encounter 刷新失能）
            run.State = ERunState.Encounter;
            var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
            var enterMerchantEvents = shop.DealEncounterShelf(AilaMerchantId, isReroll: false);
            Assert.True(run.HasActiveWireRerollCapability(), "进入 Aila 商店后应具备有效刷新能力");
            Assert.Contains(enterMerchantEvents, e => e is GameSimEventRunRerollCostChanged);

            var sameStateEvents = shop.DealEncounterShelf(DaboraEventId, isReroll: false);
            Assert.False(run.HasActiveWireRerollCapability(), "切入无刷新遭遇 Dabora 后刷新能力应清零");
            Assert.Contains(sameStateEvents, e => e is GameSimEventRunRerollCostChanged);

            // 断言黑匣子录得的 WIRE_W3_REROLL_EVENT_FILL 严格为 0
            var anomalies = recorder.GetRecentAnomalies(run.RunId);
            Assert.DoesNotContain(anomalies, a =>
                string.Equals(a.Code, "WIRE_W3_REROLL_EVENT_FILL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            FlightRecorderService.Current = prevRecorder;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void G11b_EndRunVictoryAndDefeat_ClearsStaleEncounter_AndEmitsRunCompletedBeforeStateTransition(bool isVictory)
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: isVictory ? 20261120 : 20261121);
        run.Day = 10;
        run.Hour = 6;
        run.CurrentEncounterId = "stale-pvp-encounter-id";
        run.ParentEncounterTemplateId = "stale-parent-encounter-id";
        run.ActiveReplacementSetId = "stale-repset";
        run.RerollCost = 4;
        run.RerollsRemaining = 2;
        run.ZeroHourReturnAfterCombat = true;
        run.SelectionSet.Add("stale-card-1");

        if (isVictory)
        {
            run.Victories = (uint)Fx.Mode.VictoriesToWin;
        }
        else
        {
            run.FatesUsed = true;
            run.HasVisitedFates = true;
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 0);
        }

        var tryEndMethod = typeof(RunEngine).GetMethod("TryEndRunToEventsCore", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(tryEndMethod);
        var events = new List<IGameSimEvent>();
        bool ended = (bool)tryEndMethod!.Invoke(engine, [events, true, false, isVictory])!;

        Assert.True(ended);
        var expectedState = isVictory ? ERunState.EndRunVictory : ERunState.EndRunDefeat;
        Assert.Equal(expectedState, run.State);

        // 残留遭遇与刷新态必须全部归零，杜绝客户端切入结算时因脏 CurrentEncounterId 卡死
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ParentEncounterTemplateId);
        Assert.Null(run.CurrentEncounterCoreCard);
        Assert.Null(run.ActiveReplacementSetId);
        Assert.Empty(run.SelectionSet);
        Assert.Equal(0u, run.RerollCost);
        Assert.Equal(0u, run.RerollsRemaining);
        Assert.False(run.ZeroHourReturnAfterCombat);

        // 事件顺序硬契约：先 GameSimEventRunCompleted 填好 CompleteRunResult，再 GameSimEventStateTransitioned(EndRun*, null)
        int idxCompleted = events.FindIndex(e => e is GameSimEventRunCompleted);
        int idxTransition = events.FindIndex(e => e is GameSimEventStateTransitioned st && st.ToState == expectedState);
        Assert.True(idxCompleted >= 0, "终局必须发射 GameSimEventRunCompleted");
        Assert.True(idxTransition >= 0, $"终局必须发射 GameSimEventStateTransitioned({expectedState})");
        Assert.True(idxCompleted < idxTransition,
            $"GameSimEventRunCompleted({idxCompleted}) 必须先于 GameSimEventStateTransitioned({idxTransition})");
    }

    // ════════════════════════════════════════════════════════════════════════
    // G-12（#5568-#5579 & #5754）：万物附魔刷店性能优化 + 宝箱计数同步
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void G12_AllEnchantedShopDeal_EnchantsAndSyncsAllShelfItemsQuickly()
    {
        var rules = new CustomRunRuleSet();
        rules.MutatorIds.Add(MutatorCatalog.AllEnchanted);
        var (run, _) = CreateStartedRun(EHero.Vanessa, rules: rules, seed: 20261201);
        run.Day = 6;
        run.Hour = 2;
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);

        // 预热 1 次消除 JIT 影响
        shop.DealEncounterShelf(AilaMerchantId);

        var sw = Stopwatch.StartNew();
        int totalItems = 0;
        for (int i = 0; i < 20; i++)
        {
            shop.DealEncounterShelf(AilaMerchantId);
            Assert.NotEmpty(run.SelectionSet);
            foreach (string id in run.SelectionSet)
            {
                var entry = run.Cards[id];
                if (entry.Type != ECardType.Item) continue;
                totalItems++;
                Assert.True(entry.Enchantment.HasValue, $"万物附魔模式货架物品必须带附魔：{entry.TemplateId}");
                Assert.NotNull(entry.CoreCard);
                Assert.True(entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) > 0,
                    $"万物附魔模式货架物品买价必须已同步 > 0：{entry.TemplateId}");
            }
        }
        sw.Stop();

        Assert.True(totalItems >= 40);
        // 20 次全附魔刷店在去重优化后应远快于 5 秒（避免进店明显卡顿）
        Assert.True(sw.ElapsedMilliseconds < 5000, $"20 次万物附魔刷店耗时过长：{sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void G12_ChestCountSync_RecordRunCompletionIncrementsUnopenedChests_AndOpenExtractsIdsAndDecrements()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_gbs_chest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "bazaar.db");
        try
        {
            using var db = new Persistence(dbPath);
            using var accounts = new AccountStore(db);
            var acc = accounts.GetOrCreateByName("ChestSyncTester");

            int beforeChests = acc.UnopenedChestCount;
            int expectedReward = RunEngine.ComputeRunChestCount(EPlayMode.Ranked, victories: 10, isConceded: false);
            Assert.True(expectedReward > 0);

            bool recorded = accounts.RecordRunCompleted(
                acc,
                runId: "chest_sync_run_1",
                hero: EHero.Vanessa,
                playMode: EPlayMode.Ranked,
                day: 10,
                victories: 10,
                defeats: 0,
                prestige: 20,
                endState: ERunState.EndRunVictory);
            Assert.True(recorded);
            Assert.Equal(beforeChests + expectedReward, acc.UnopenedChestCount);

            // 开启 1 个宝箱后余量应精确减 1
            var drawId = Guid.NewGuid();
            var (ok, draws, remainingChests, _) = accounts.TryOpenChests(acc, 1, _ =>
                new AccountStore.ChestOpenDraw(drawId, drawId.ToString("N"), IsCardSkin: false, IsDuplicate: false, GemsAwarded: 0));
            Assert.True(ok);
            Assert.Single(draws);
            Assert.Equal(beforeChests + expectedReward - 1, remainingChests);
            Assert.Equal(remainingChests, acc.UnopenedChestCount);

            // 验证旧版请求体 IncludedChestIDs 提取，确保回包 State.ChestsRemoved 与前端对齐
            var g1 = Guid.NewGuid();
            var g2 = Guid.NewGuid();
            string payload = $"{{\"IncludedChestIDs\":[\"{g1:D}\",\"{g2:D}\"]}}";
            var parsed = TempoNetEndpoints.ExtractRequestedChestIds(payload);
            Assert.Equal([g1, g2], parsed);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
