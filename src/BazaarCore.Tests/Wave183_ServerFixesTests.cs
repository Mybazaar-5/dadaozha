using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BazaarCore.Combat;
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
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 18.3 服务端核心专项回归行为测试（全部基于真实 GameData.db 与真实 RunEngine / ModEndpoints）：
/// 1. BUG-32AF：四维背包 H2（PurchaseDirectToStash）储藏箱满时优雅回退手牌区（含手牌焊死/双满拒买与 W 协议落位一致性）；
/// 2. BUG-D8ME：盗贼行会徽章卖出后当日全小时（含 H5）0 提前刷出，次日开局 0 耗时独立必触发；
/// 3. BUG-4TA5：GET /api/mods/active-bindings 并发高压下 0 InvalidOperationException / 0 HTTP 500；
/// 4. 棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」：35% 概率、同阶无附魔背包副本、每日 2 次上限、满包不触发不扣次、免费/战利品/升级不触发、跨日清零与快照持久化；
/// 5. 黄金海克斯「速成宗师（hex_g_quest_master）」即时结算存量 5/8 腐朽圣像 + 局外持续生效，以及马克「病毒」战中转化铅块永久回写 Custom_9 驱动曲颈瓶/燃烧釜永久上涨。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave183_ServerFixesTests
{
    private const string ThievesGuildMedallionId = "1e48bd28-cd41-49e9-9e22-b44da30ef6be";
    private const string ThievesGuildEventId = "e792b6a6-2f85-4190-8e3c-002d2736d03d";
    private const string ThievesGuildGatherIntelStepId = "ba7b1001-9cd4-4f3d-9117-c757c6195e5e";
    private const string BurningLibraryEventId = "bea25390-0ec6-45fd-be00-d07649d7586a";
    private const string KatanaItemId = "54f957f2-9522-486b-a7c6-bb234f74846c";

    private const string IdolOfDecayItemId = "8a9b0c1d-2e3f-4a5b-6c7d-8e9f0a1b2c3d";
    private const string VirusItemId = "020a0ec0-21e6-41af-899f-063573ba9ca5";
    private const string ChunkOfLeadItemId = "ef20ec33-7990-41b8-8d8e-47514b503612";
    private const string RetortItemId = "c2cc691a-8f35-43be-8951-c65911b08865";
    private const string CalcinatorItemId = "3e3bda1d-81ba-4719-8772-417d8b834e99";

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    // ════════════════════════════════════════════════════════════════════════
    // 1. BUG-32AF：四维背包 H2 商店满背包买普通物品优雅回退手牌
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "Wave183_01_FourDStashShop_FullStashFallsBackToHand_RespectsHandLockAndFullBoth")]
    public void FourDStashShop_FullStashFallsBackToHand_RespectsHandLockAndFullBoth()
    {
        using var h = new WonderlandMiniHarness();
        var (run, engine) = h.CreateEngine(day: 11, hour: 2, gold: 200);

        // 进入四维背包 H2 商店（PurchaseDirectToStash = true）
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_4d_wholesale");
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.SelectionSet.Count >= 3, "H2 商店货架应至少有 3 件候选商品");

        var shelfItems = run.SelectionSet
            .Select(id => run.Cards[id])
            .Where(c => c.Type == ECardType.Item)
            .ToList();
        Assert.True(shelfItems.Count >= 3);
        var shelfTemplateIds = new HashSet<string>(
            shelfItems.Select(c => RunState.ResolveCoreTemplateId(c)),
            StringComparer.OrdinalIgnoreCase);

        // 选 1 张与货架全不重名的小物品填满 Stash 10/10（严防触发 Fuse 升阶分支）
        var fillerSmallTpl = h.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            !shelfTemplateIds.Contains(c.Id) &&
            Guid.TryParse(c.Id, out _));
        for (int s = 0; s < 10; s++)
        {
            h.AddOwnedItem(run, fillerSmallTpl.Id, ETier.Bronze, EInventorySection.Stash, (EContainerSocketId)s, instanceId: $"stash_fill_{s}");
        }
        Assert.Equal(0, run.StashGrid.CountFreeUnlockedSlots());

        // 1) 储藏箱 10/10 满、手牌空且未焊死，玩家拖向手牌 Socket_2 -> 优雅回退落手牌 Socket_2，W 协议一致
        var buyItem1 = shelfItems[0];
        var out1 = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(buyItem1.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_2],
        });
        Assert.Null(out1.Error);
        var owned1 = run.Cards[buyItem1.InstanceId];
        Assert.Equal(ECombatantId.Player, owned1.Owner);
        Assert.Equal(EInventorySection.Hand, owned1.Section);
        Assert.Equal(EContainerSocketId.Socket_2, owned1.Socket);
        Assert.Contains(owned1.CoreCard!, run.HandGrid.Cards);
        var purchasedEv1 = out1.Events.OfType<GameSimEventCardPurchased>().FirstOrDefault(e => e.InstanceId == buyItem1.InstanceId);
        Assert.NotNull(purchasedEv1);
        Assert.Equal(EInventorySection.Hand, purchasedEv1!.Section);
        Assert.Equal(owned1.Socket, purchasedEv1.LeftSocketId);

        // 2) 储藏箱 10/10 满、玩家请求 Section = Stash 但手牌仍有空位 -> 同样优雅回退自动落入手牌
        var buyItem2 = shelfItems[1];
        var out2 = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(buyItem2.InstanceId),
            Section = EInventorySection.Stash,
        });
        Assert.Null(out2.Error);
        var owned2 = run.Cards[buyItem2.InstanceId];
        Assert.Equal(ECombatantId.Player, owned2.Owner);
        Assert.Equal(EInventorySection.Hand, owned2.Section);
        Assert.NotNull(owned2.Socket);
        var purchasedEv2 = out2.Events.OfType<GameSimEventCardPurchased>().FirstOrDefault(e => e.InstanceId == buyItem2.InstanceId);
        Assert.NotNull(purchasedEv2);
        Assert.Equal(EInventorySection.Hand, purchasedEv2!.Section);
        Assert.Equal(owned2.Socket, purchasedEv2.LeftSocketId);

        // 3) 手牌焊死态且储藏箱满 -> 严禁回退手牌，必须拒绝并提示储藏箱空间不足
        var buyItem3 = shelfItems[2];
        int goldBeforeLocked = run.PlayerAttributes[EPlayerAttributeType.Gold];
        run.HandLockedUntilPvpDay = run.Day;
        var outLocked = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(buyItem3.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.NotNull(outLocked.Error);
        Assert.Contains("储藏箱", outLocked.Error!.Message);
        Assert.Equal(goldBeforeLocked, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Contains(buyItem3.InstanceId, run.SelectionSet);
        run.HandLockedUntilPvpDay = null;

        // 4) 储藏箱满 + 手牌区也填满（剩余空槽全部填满） -> 必须拒买、不扣金币、商品留在货架
        while (run.HandGrid.CountFreeUnlockedSlots() > 0)
        {
            int freeSlot = Enumerable.Range(0, 10).First(slot => !run.HandGrid.Cards.Any(c => slot >= c.StartSlot && slot < c.StartSlot + c.SlotWidth));
            h.AddOwnedItem(run, fillerSmallTpl.Id, ETier.Bronze, EInventorySection.Hand, (EContainerSocketId)freeSlot, instanceId: $"hand_fill_{freeSlot}");
        }
        Assert.Equal(0, run.HandGrid.CountFreeUnlockedSlots());
        int goldBeforeBothFull = run.PlayerAttributes[EPlayerAttributeType.Gold];
        var outBothFull = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(buyItem3.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.NotNull(outBothFull.Error);
        Assert.Equal(goldBeforeBothFull, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Contains(buyItem3.InstanceId, run.SelectionSet);

        // 5) 回归护栏：只要储藏箱有空位，PurchaseDirectToStash 仍优先直入 Stash
        var (runWithSpace, engineWithSpace) = h.CreateEngine(day: 11, hour: 2, gold: 200);
        h.EnterCustomEncounter(runWithSpace, engineWithSpace, "wonderland-expeditions:enc_4d_wholesale");
        var freshItem = runWithSpace.SelectionSet.Select(id => runWithSpace.Cards[id]).First(c => c.Type == ECardType.Item);
        var outNormal = engineWithSpace.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(freshItem.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(outNormal.Error);
        Assert.Equal(EInventorySection.Stash, runWithSpace.Cards[freshItem.InstanceId].Section);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 2. BUG-D8ME：盗贼行会徽章卖出后当天全小时 0 提前刷出、次日开局必触发
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "Wave183_02_ThievesGuild_SoldMedallion_ZeroSameDaySpawns_TriggersNextDayOpening")]
    public void ThievesGuild_SoldMedallion_ZeroSameDaySpawns_TriggersNextDayOpening()
    {
        // 非次日托管的 ExclusionSet 解锁事件（如 Burning Library）不得被误伤
        Assert.True(ShopEngine.IsNextDayOpeningManagedEncounter(ThievesGuildEventId));
        Assert.False(ShopEngine.IsNextDayOpeningManagedEncounter(BurningLibraryEventId));

        var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261831);
        run.StartSelectionDone = true;
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 8000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 8000);
        AddOwnedItem(run, KatanaItemId, ETier.Diamond, EInventorySection.Hand, startSlot: 2);

        // 推进至 Day 2 Hour 1 Choice
        AdvanceToDayViaPlay(run, engine, targetDay: 2);
        DrainToChoice(run, engine);
        Assert.Equal(2u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Contains(ThievesGuildEventId, run.ExclusionSet);

        // Day 2 Hour 1 卖出盗贼行会徽章
        var medallion = AddOwnedItem(run, ThievesGuildMedallionId, ETier.Legendary, EInventorySection.Stash, startSlot: 0);
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(medallion.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_12, 0));
        Assert.DoesNotContain(ThievesGuildEventId, run.ExclusionSet);

        // 走完 Day 2 全部剩余常规小时（H1..H5，并额外在每小时多次 deal 压测），验证当天（尤其 H5 最后一小时）0 次刷出 Thieves Guild
        int guard = 0;
        while (run.Day == 2 && guard++ < 60)
        {
            if (run.State == ERunState.Choice)
            {
                Assert.DoesNotContain(
                    run.SelectionSet,
                    id => string.Equals(run.Cards[id].TemplateId.ToString(), ThievesGuildEventId, StringComparison.OrdinalIgnoreCase));

                // 在 Day 2 常规小时（H1/H2/H4/H5）额外发 15 次 deal 压测，严防提前入池
                if (run.Hour is 1 or 2 or 4 or 5)
                {
                    for (int probe = 0; probe < 15; probe++)
                    {
                        var dealOut = engine.Handle(new CheatCommand { Args = ["deal"] });
                        Assert.Null(dealOut.Error);
                        Assert.DoesNotContain(
                            run.SelectionSet,
                            id => string.Equals(run.Cards[id].TemplateId.ToString(), ThievesGuildEventId, StringComparison.OrdinalIgnoreCase));
                    }
                }

                string pick = run.SelectionSet.First();
                var sel = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pick) });
                Assert.Null(sel.Error);
                continue;
            }

            StepOutOfSubState(run, engine);
        }

        // 跨入 Day 3 Hour 1 瞬间：必须自动进入独立 0 耗时 Thieves Guild 遭遇！
        Assert.Equal(3u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(ThievesGuildEventId, run.CurrentEncounterId, ignoreCase: true);
        Assert.Equal(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_12, 0));
        Assert.Contains(ThievesGuildEventId, run.ExclusionSet);

        // 选 Gather Intel 后退出，必须无损停在 Day 3 Hour 1 Choice（0 小时消耗）
        var gatherStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => string.Equals(c.TemplateId.ToString(), ThievesGuildGatherIntelStepId, StringComparison.OrdinalIgnoreCase))
            ?? run.Cards[run.SelectionSet.First()];
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(gatherStep.InstanceId) }).Error);
        DrainToChoice(run, engine);

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3u, run.Day);
        Assert.Equal(1u, run.Hour);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 3. BUG-4TA5：GET /api/mods/active-bindings 并发压测 0 异常 / 0 HTTP 500
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "Wave183_03_ActiveBindingsEndpoint_HighConcurrencyStress_ZeroCollectionModifiedExceptions")]
    public async Task ActiveBindingsEndpoint_HighConcurrencyStress_ZeroCollectionModifiedExceptions()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_w183_conc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string stateDir = Path.Combine(tempRoot, "state");
        string modsDir = Path.Combine(tempRoot, "mods");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(modsDir);

        try
        {
            var modHost = new ServerModHost(
                Fx.Repo,
                Fx.DataDir,
                stateDir,
                Fx.CreateValidCardIdsCopy(),
                modsRootOverride: modsDir);

            using var db = new Persistence(Path.Combine(tempRoot, "acc.sqlite"));
            var accounts = new AccountStore(db);
            var sessions = new SessionStore();

            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261832);
            run.StartSelectionDone = true;
            run.UnlockedSlots = 0b11_1111_1111;
            run.HandGrid.UnlockedMask = 0b11_1111_1111;
            var itemA = AddOwnedItem(run, KatanaItemId, ETier.Gold, EInventorySection.Hand, startSlot: 0, enchantment: "Fiery");
            var itemB = AddOwnedItem(run, RetortItemId, ETier.Silver, EInventorySection.Stash, startSlot: 0);

            var session = sessions.Create(
                accountId: "acc_w183_conc",
                username: "conc_tester",
                init: new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Vanessa },
                existingRunId: run.RunId);
            SessionRegistry.Attach(session.Sid, run, engine);

            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            var sp = services.BuildServiceProvider();

            var buildAsyncMethod = typeof(ModEndpoints).GetMethod(
                "BuildActiveBindingsResponseAsync",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(buildAsyncMethod);

            var errors = new ConcurrentBag<Exception>();
            int successfulReads = 0;

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

                // 并发写线程 1：模拟 GameServerEndpoints 持 session.Gate 高频执行 RunEngine 命令并增删 Cards / DynamicStepTextOverrides / StageEffects / BlindBox
                var writerWithGate = Task.Run(async () =>
                {
                    for (int i = 0; i < 120 && !cts.IsCancellationRequested; i++)
                    {
                        await session.Gate.WaitAsync(cts.Token);
                        try
                        {
                            // 驱动真实 RunEngine 刷新货架与移牌，高频改动 run.Cards 与 SelectionSet
                            var dealOut = engine.Handle(new CheatCommand { Args = ["deal"] });
                            if (dealOut.Error != null)
                                errors.Add(new InvalidOperationException("deal failed: " + dealOut.Error.Message));

                            int targetSlot = (i % 2 == 0) ? 0 : 4;
                            engine.Handle(new MoveItemCommand
                            {
                                InstanceId = new InstanceId(itemA.InstanceId),
                                Section = EInventorySection.Hand,
                                TargetSockets = [(EContainerSocketId)targetSlot],
                            });

                            lock (run.SyncRoot)
                            {
                                string dynKey = $"dyn_step_{i % 5}";
                                if (i % 2 == 0)
                                {
                                    run.DynamicStepTextOverrides[itemB.InstanceId] = new RunState.DynamicStepBindingOverride
                                    {
                                        TitleZh = $"动态预览#{i}",
                                        DescZh = $"测试覆写 {i}",
                                        PassiveTooltipsZh = [$"预览词条 {i}"],
                                    };
                                    run.AddStageEffect($"StageFx_{i % 3}");
                                    run.BlindBoxInstanceIds.Add(itemB.InstanceId);
                                    run.ActiveCombatOpponentCustomCardIds[$"opp_inst_{i % 4}"] = "sys_hextech:hex_g_quest_master";
                                }
                                else
                                {
                                    run.DynamicStepTextOverrides.Remove(itemB.InstanceId);
                                    run.RemoveStageEffect($"StageFx_{(i - 1) % 3}");
                                    run.BlindBoxInstanceIds.Remove(itemB.InstanceId);
                                    run.ActiveCombatOpponentCustomCardIds.Clear();
                                }
                                run.VisualBindingsRevision++;
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(ex);
                        }
                        finally
                        {
                            session.Gate.Release();
                        }
                    }
                }, cts.Token);

                // 并发读线程组（4 路并发 HTTP active-bindings + 直接 CollectActiveVisualBindings）
                var readerTasks = Enumerable.Range(0, 4).Select(readerIdx => Task.Run(async () =>
                {
                    for (int r = 0; r < 80 && !cts.IsCancellationRequested; r++)
                    {
                        try
                        {
                            var httpCtx = new DefaultHttpContext
                            {
                                RequestServices = sp,
                            };
                            var bodyMs = new MemoryStream();
                            httpCtx.Response.Body = bodyMs;

                            var task = (Task<IResult>)buildAsyncMethod!.Invoke(
                                null,
                                [httpCtx, null, run.RunId, null, accounts, sessions, null, modHost])!;
                            var result = await task;
                            await result.ExecuteAsync(httpCtx);

                            if (httpCtx.Response.StatusCode != StatusCodes.Status200OK)
                            {
                                errors.Add(new InvalidOperationException($"Unexpected HTTP status {httpCtx.Response.StatusCode} on reader {readerIdx} iter {r}"));
                                continue;
                            }

                            bodyMs.Position = 0;
                            using var doc = await JsonDocument.ParseAsync(bodyMs, cancellationToken: cts.Token);
                            if (!doc.RootElement.GetProperty("ok").GetBoolean())
                                errors.Add(new InvalidOperationException("active-bindings returned ok=false"));

                            // 同步压测直接调用 modHost.CollectActiveVisualBindings(run)
                            _ = modHost.CollectActiveVisualBindings(run);
                            Interlocked.Increment(ref successfulReads);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(ex);
                        }
                    }
                }, cts.Token)).ToArray();

                await Task.WhenAll(readerTasks.Append(writerWithGate));
                Assert.Empty(errors);
                Assert.Equal(320, successfulReads);

                // 阶段 2：撤掉 SessionStore 记录，仅保留 SessionRegistry.Attach，验证无 Session.Gate 时 RunState.SyncRoot 依然 0 竞态异常
                sessions.Remove(session.Sid);
                int ungatedReads = 0;
                var directWriter = Task.Run(() =>
                {
                    for (int i = 0; i < 80; i++)
                    {
                        try
                        {
                            engine.Handle(new CheatCommand { Args = ["deal"] });
                        }
                        catch (Exception ex)
                        {
                            errors.Add(ex);
                        }
                    }
                });
                var directReaders = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
                {
                    for (int r = 0; r < 60; r++)
                    {
                        try
                        {
                            var httpCtx = new DefaultHttpContext { RequestServices = sp };
                            var bodyMs = new MemoryStream();
                            httpCtx.Response.Body = bodyMs;
                            var task = (Task<IResult>)buildAsyncMethod!.Invoke(
                                null,
                                [httpCtx, null, run.RunId, null, accounts, sessions, null, modHost])!;
                            var result = await task;
                            await result.ExecuteAsync(httpCtx);
                            Assert.Equal(StatusCodes.Status200OK, httpCtx.Response.StatusCode);
                            Interlocked.Increment(ref ungatedReads);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(ex);
                        }
                    }
                })).ToArray();

                await Task.WhenAll(directReaders.Append(directWriter));
                Assert.Empty(errors);
                Assert.Equal(120, ungatedReads);
            }
            finally
            {
                SessionRegistry.Detach(session.Sid);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 4. 棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」全规则测试
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "Wave183_04_BulkWholesale_35Pct_UnenchantedStashCopy_Cap2_FullStashNoConsume_CrossDayReset")]
    public void BulkWholesale_35Pct_UnenchantedStashCopy_Cap2_FullStashNoConsume_CrossDayReset()
    {
        // 挑选一批不重复的 Small 物品模板（确保每件均可带合法附魔）
        var smallItems = Fx.Repo.CardsById.Values
            .Where(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(c.Id, out _) &&
                c.Enchantments != null && c.Enchantments.ContainsKey("Fiery"))
            .Take(20)
            .ToList();
        Assert.True(smallItems.Count >= 10, "应至少找到 10 件支持 Fiery 附魔的 Small 物品");

        // 4A. 120 组独立种子统计 35% 触发率 + 命中时同品阶无附魔背包副本与 CardSpawned 事件校验
        int procsAcrossSeeds = 0;
        bool verifiedProcDetails = false;
        const int totalTrials = 120;
        for (int seed = 1001; seed < 1001 + totalTrials; seed++)
        {
            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: seed);
            run.StartSelectionDone = true;
            run.UnlockedSlots = 0b11_1111_1111;
            run.HandGrid.UnlockedMask = 0b11_1111_1111;
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 500);
            run.ActiveHextechIds.Add(HextechAugmentCatalog.BulkWholesaleId);

            var shelfItem = SetupPaidShopWithSingleItem(run, smallItems[0].Id, ETier.Gold, enchantment: EEnchantmentType.Fiery, buyPrice: 8);
            var buyOut = engine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(shelfItem.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = [EContainerSocketId.Socket_0],
            });
            Assert.Null(buyOut.Error);

            var stashCopies = run.Cards.Values
                .Where(c => c.Owner == ECombatantId.Player &&
                            c.Section == EInventorySection.Stash &&
                            c.TemplateId == shelfItem.TemplateId &&
                            c.InstanceId != shelfItem.InstanceId)
                .ToList();

            if (stashCopies.Count > 0)
            {
                procsAcrossSeeds++;
                Assert.Single(stashCopies);
                Assert.Equal(1, run.HextechWholesaleDailyProcs);

                var copy = stashCopies[0];
                Assert.Equal(ETier.Gold, copy.Tier);
                Assert.Null(copy.Enchantment);
                Assert.NotNull(copy.CoreCard);
                Assert.Null(copy.CoreCard!.Enchantment);
                Assert.Empty(copy.CoreCard.ExtraEnchantments);
                Assert.Contains(copy.CoreCard, run.StashGrid.Cards);

                var spawnEv = buyOut.Events.OfType<GameSimEventCardSpawned>().FirstOrDefault(e => e.InstanceId == copy.InstanceId);
                Assert.NotNull(spawnEv);
                Assert.Equal(EInventorySection.Stash, spawnEv!.Section);
                Assert.Equal(copy.Socket, spawnEv.Socket);
                verifiedProcDetails = true;
            }
            else
            {
                Assert.Equal(0, run.HextechWholesaleDailyProcs);
            }
        }

        Assert.True(verifiedProcDetails, "120 次独立购买中应至少触发一次大宗批发以验证副本属性");
        double empiricalRate = (double)procsAcrossSeeds / totalTrials;
        Assert.InRange(empiricalRate, 0.20, 0.50);

        // 4B. 每日上限 2 次 + 快照序列化保留 + 满背包不触发且不扣次 + 免费/战利品/升级不触发 + 跨日清零
        var (capRun, capEngine) = CreateStartedRun(EHero.Vanessa, seed: 20261834);
        capRun.StartSelectionDone = true;
        capRun.UnlockedSlots = 0b11_1111_1111;
        capRun.HandGrid.UnlockedMask = 0b11_1111_1111;
        capRun.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 999);
        capRun.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 8000);
        capRun.SetBasePlayerAttribute(EPlayerAttributeType.Health, 8000);
        capRun.ActiveHextechIds.Add(HextechAugmentCatalog.BulkWholesaleId);

        // 连续购买不同物品直至打满当日 2 次上限，之后继续购买 25 次绝不产生第 3 次触发
        int totalSpawnedCopies = 0;
        for (int i = 0; i < 40; i++)
        {
            // 清掉前一次手牌避免满手牌且避免同模板 Fuse
            foreach (var oldHand in capRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand).ToList())
            {
                if (oldHand.CoreCard != null) capRun.HandGrid.Remove(oldHand.CoreCard);
                capRun.Cards.Remove(oldHand.InstanceId);
            }
            string tplId = smallItems[i % smallItems.Count].Id;
            // 同时避开与 Stash 现有物品同模板同阶发生 Fuse
            var chosenTier = (i % 2 == 0) ? ETier.Silver : ETier.Bronze;
            if (capRun.Cards.Values.Any(c => c.Owner == ECombatantId.Player && string.Equals(RunState.ResolveCoreTemplateId(c), tplId, StringComparison.OrdinalIgnoreCase) && c.Tier == chosenTier))
                chosenTier = ETier.Gold;

            int stashBefore = capRun.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash);
            var item = SetupPaidShopWithSingleItem(capRun, tplId, chosenTier, enchantment: EEnchantmentType.Fiery, buyPrice: 4);
            var res = capEngine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(item.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = [EContainerSocketId.Socket_0],
            });
            Assert.Null(res.Error);
            int stashAfter = capRun.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash);
            if (stashAfter > stashBefore)
                totalSpawnedCopies += (stashAfter - stashBefore);
        }
        Assert.Equal(HextechAugmentCatalog.BulkWholesaleDailyLimit, totalSpawnedCopies);
        Assert.Equal(HextechAugmentCatalog.BulkWholesaleDailyLimit, capRun.HextechWholesaleDailyProcs);

        // 验证快照序列化无损保留 HextechWholesaleDailyProcs
        string snapJson = RunSnapshotSerializer.Serialize(capRun);
        Assert.True(RunSnapshotSerializer.TryDeserialize(snapJson, Fx.Repo, out var restoredRun, out _));
        Assert.Equal(2, restoredRun!.HextechWholesaleDailyProcs);

        // 满背包（10/10）且当日次数归零：连续购买 25 次，严禁触发落手牌或背包，且 HextechWholesaleDailyProcs 保持 0
        capRun.HextechWholesaleDailyProcs = 0;
        foreach (var old in capRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player).ToList())
        {
            if (old.CoreCard != null)
            {
                capRun.HandGrid.Remove(old.CoreCard);
                capRun.StashGrid.Remove(old.CoreCard);
            }
            capRun.Cards.Remove(old.InstanceId);
        }
        string stashFillerId = smallItems[^1].Id;
        for (int s = 0; s < 10; s++)
            AddOwnedItem(capRun, stashFillerId, ETier.Bronze, EInventorySection.Stash, startSlot: s);
        Assert.Equal(0, capRun.StashGrid.CountFreeUnlockedSlots());

        for (int i = 0; i < 25; i++)
        {
            foreach (var oldHand in capRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand).ToList())
            {
                if (oldHand.CoreCard != null) capRun.HandGrid.Remove(oldHand.CoreCard);
                capRun.Cards.Remove(oldHand.InstanceId);
            }
            var item = SetupPaidShopWithSingleItem(capRun, smallItems[0].Id, ETier.Gold, enchantment: null, buyPrice: 4);
            var res = capEngine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(item.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = [EContainerSocketId.Socket_0],
            });
            Assert.Null(res.Error);
            Assert.Equal(1, capRun.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand));
            Assert.Equal(0, capRun.HextechWholesaleDailyProcs);
        }

        // 免费选择 / 战利品（Loot） / 升级奖励（LevelUp）均严禁触发大宗批发
        foreach (var old in capRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player).ToList())
        {
            if (old.CoreCard != null)
            {
                capRun.HandGrid.Remove(old.CoreCard);
                capRun.StashGrid.Remove(old.CoreCard);
            }
            capRun.Cards.Remove(old.InstanceId);
        }
        foreach (var (state, isFree) in new[] { (ERunState.Encounter, true), (ERunState.Loot, false), (ERunState.LevelUp, false) })
        {
            for (int i = 0; i < 15; i++)
            {
                foreach (var old in capRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player).ToList())
                {
                    if (old.CoreCard != null)
                    {
                        capRun.HandGrid.Remove(old.CoreCard);
                        capRun.StashGrid.Remove(old.CoreCard);
                    }
                    capRun.Cards.Remove(old.InstanceId);
                }
                var cand = SetupShopCandidateWithState(capRun, smallItems[1].Id, ETier.Silver, state, isFree, buyPrice: isFree ? 0 : 4);
                var res = capEngine.Handle(new SelectItemCommand
                {
                    InstanceId = new InstanceId(cand.InstanceId),
                    Section = EInventorySection.Hand,
                    TargetSockets = [EContainerSocketId.Socket_0],
                });
                Assert.Null(res.Error);
                Assert.Equal(0, capRun.HextechWholesaleDailyProcs);
                Assert.Equal(0, capRun.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash));
            }
        }

        // 跨日后 HextechWholesaleDailyProcs 自动清零
        capRun.HextechWholesaleDailyProcs = 2;
        capRun.State = ERunState.Choice;
        capRun.SelectionSet.Clear();
        Assert.Null(capEngine.Handle(new CheatCommand { Args = ["deal"] }).Error);
        AddOwnedItem(capRun, KatanaItemId, ETier.Diamond, EInventorySection.Hand, startSlot: 2);
        AdvanceToDayViaPlay(capRun, capEngine, targetDay: capRun.Day + 1);
        Assert.Equal(0, capRun.HextechWholesaleDailyProcs);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 5A. 黄金海克斯「速成宗师（hex_g_quest_master）」即时结算 5/8 腐朽圣像 + 后续局外生效
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "Wave183_05A_QuestMaster_InstantReconcilesExisting5Of8IdolOfDecay_AndHalvesSubsequentQuests")]
    public void QuestMaster_InstantReconcilesExisting5Of8IdolOfDecay_AndHalvesSubsequentQuests()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
        };
        var (run, engine) = CreateStartedRun(EHero.Mak, rules: rules, seed: 20261835);
        run.StartSelectionDone = true;
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 200);

        // 1) 在选海克斯前，玩家手上已有一枚 5/8 进度的「腐朽圣像（Idol of Decay，Quest_1 原始目标=8）」
        var idol = AddOwnedItem(run, IdolOfDecayItemId, ETier.Silver, EInventorySection.Hand, startSlot: 0);
        idol.CoreCard!.QuestProgress["Quest_1"] = 5;
        idol.Attributes[ECardAttributeType.Quest_1] = 5;
        Assert.DoesNotContain("Quest_1", idol.CoreCard.CompletedQuests);

        // 2) 模拟海克斯三选一界面，玩家选择「速成宗师（hex_g_quest_master）」
        var qmMeta = HextechAugmentCatalog.TryGet(HextechAugmentCatalog.QuestMasterId);
        Assert.NotNull(qmMeta);
        var qmVirtualTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(qmMeta!.Id);
        Assert.NotNull(qmVirtualTpl);

        run.State = ERunState.Encounter;
        run.IsInHextechSelection = true;
        run.PendingHextechStage = 1;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = false,
        };
        run.SelectionSet.Clear();

        var hexCand = new RunState.CardEntry
        {
            InstanceId = "hex_cand_qm_1",
            TemplateId = HextechAugmentCatalog.ComputeVirtualGuid(qmMeta.Id),
            CustomCardId = qmMeta.VisualBindingId,
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = null,
            CoreCard = new CardInstance(qmVirtualTpl!, CardTier.Gold, null, "hex_cand_qm_1"),
        };
        run.Cards[hexCand.InstanceId] = hexCand;
        run.SelectionSet.Add(hexCand.InstanceId);

        var pickOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(hexCand.InstanceId) });
        Assert.Null(pickOut.Error);

        // 选到瞬间：速成宗师进入 ActiveHextechIds，5/8 腐朽圣像达到减半目标 4 -> 立刻完成并将进度拉齐至 8 供原版 UI 打勾！
        Assert.Contains(HextechAugmentCatalog.QuestMasterId, run.ActiveHextechIds, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Quest_1", idol.CoreCard.CompletedQuests);
        Assert.Equal(8.0, idol.CoreCard.QuestProgress["Quest_1"]);
        Assert.Equal(8, idol.Attributes.GetValueOrDefault(ECardAttributeType.Quest_1, 0));
        Assert.True(idol.Attributes.GetValueOrDefault(ECardAttributeType.QuestCompletedCount, 0) >= 1);

        // 3) 验证后续局外购买毒物：PlayerStateFactory 自动传入 ActiveHextechIds，使新腐朽圣像 3/8 -> 买 1 件 Poison 物品达到 4/8 立刻完成！
        var idol2 = AddOwnedItem(run, IdolOfDecayItemId, ETier.Bronze, EInventorySection.Stash, startSlot: 0);
        idol2.CoreCard!.QuestProgress["Quest_1"] = 3;
        idol2.Attributes[ECardAttributeType.Quest_1] = 3;
        Assert.DoesNotContain("Quest_1", idol2.CoreCard.CompletedQuests);

        var poisonItemTpl = Fx.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            (c.Tags.Contains("Poison", StringComparer.OrdinalIgnoreCase) || c.HiddenTags.Contains("Poison", StringComparer.OrdinalIgnoreCase)) &&
            !string.Equals(c.Id, IdolOfDecayItemId, StringComparison.OrdinalIgnoreCase));

        var poisonShopItem = SetupPaidShopWithSingleItem(run, poisonItemTpl.Id, ETier.Bronze, enchantment: null, buyPrice: 2);
        var buyPoisonOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(poisonShopItem.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_5],
        });
        Assert.Null(buyPoisonOut.Error);

        Assert.Contains("Quest_1", idol2.CoreCard.CompletedQuests);
        Assert.Equal(8.0, idol2.CoreCard.QuestProgress["Quest_1"]);
        Assert.Equal(8, idol2.Attributes.GetValueOrDefault(ECardAttributeType.Quest_1, 0));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 5B. 马克「病毒」战中转化己方铅块：战后 Custom_9 持久化且曲颈瓶/燃烧釜面板永久上涨
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "Wave183_05B_VirusCombatReagentTransform_PersistsCustom9AndPermanentlyBuffsRetortAndCalcinator")]
    public void VirusCombatReagentTransform_PersistsCustom9AndPermanentlyBuffsRetortAndCalcinator()
    {
        var (run, engine) = CreateStartedRun(EHero.Mak, seed: 20261836);
        run.StartSelectionDone = true;
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.Day = 5;
        run.Hour = 3;
        // 给玩家极高血量确保病毒必能至少开火一次（同时选高血量野怪避免 6s 前秒杀）
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 25000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 25000);

        // 场上放置：病毒（中）+ 铅块（唯一小件 Reagent）+ 曲颈瓶（手牌，吃 Custom_9 加毒）+ 燃烧釜（背包，吃 Custom_9 加火）
        AddOwnedItem(run, VirusItemId, ETier.Gold, EInventorySection.Hand, startSlot: 0);
        var lead = AddOwnedItem(run, ChunkOfLeadItemId, ETier.Bronze, EInventorySection.Hand, startSlot: 2);
        var retort = AddOwnedItem(run, RetortItemId, ETier.Bronze, EInventorySection.Hand, startSlot: 4);
        var calcinator = AddOwnedItem(run, CalcinatorItemId, ETier.Bronze, EInventorySection.Stash, startSlot: 0);

        // 战前先执行一次常规移牌以触发局外光环对齐基线
        Assert.Null(engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(retort.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_4],
        }).Error);

        int custom9Before = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0);
        int retortPoisonBefore = retort.Attributes.GetValueOrDefault(ECardAttributeType.PoisonApplyAmount, 0);
        int calcinatorBurnBefore = calcinator.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount, 0);
        Assert.Equal(0, custom9Before);

        // 从真实库挑一个血量 >= 1200 的有效 CombatEncounter（避免在 Virus 开火前被击杀）
        var monstersById = Fx.CreateMonstersCopy().ToDictionary(m => m.Id, m => m, StringComparer.OrdinalIgnoreCase);
        var combatEncTpl = Fx.Pool.Encounters("Common", "CombatEncounter")
            .FirstOrDefault(c =>
                !string.IsNullOrWhiteSpace(c.MonsterTemplateId) &&
                monstersById.TryGetValue(c.MonsterTemplateId!, out var m) &&
                m.HealthMax >= 1200 &&
                !CardPool.IsExcludedDevOrStoryTemplate(c));
        Assert.NotNull(combatEncTpl);

        var combatCand = InjectChoiceEncounter(run, combatEncTpl!.Id, day: 5, hour: 3);
        var combatOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(combatCand.InstanceId) });
        Assert.Null(combatOut.Error);
        Assert.NotNull(combatOut.Combat);

        // 战后断言：
        // 1) 战中病毒转化己方铅块（Reagent）产生的 Custom_9 增量已永久落盘至 BasePlayerAttributes 与 PlayerAttributes（不被旧值覆写）
        int custom9After = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0);
        double baseCustom9After = run.BasePlayerAttributes.GetValueOrDefault("Custom_9", 0);
        Assert.True(custom9After >= 1, $"战后 Custom_9 应永久上涨 >= 1，实际={custom9After}");
        Assert.Equal(custom9After, (int)Math.Round(baseCustom9After));

        // 2) 铅块为临时变形，战后已无损还原回玩家手牌
        Assert.True(run.Cards.ContainsKey(lead.InstanceId), "铅块在临时变病毒战后应完好还原");

        // 3) 曲颈瓶（Hand）与燃烧釜（Stash）面板数值在战后即刻永久上涨
        int retortPoisonAfter = retort.Attributes.GetValueOrDefault(ECardAttributeType.PoisonApplyAmount, 0);
        int calcinatorBurnAfter = calcinator.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount, 0);
        Assert.True(retortPoisonAfter > retortPoisonBefore,
            $"曲颈瓶毒属性应在战后永久上涨：before={retortPoisonBefore}, after={retortPoisonAfter}, Custom_9={custom9After}");
        Assert.True(calcinatorBurnAfter > calcinatorBurnBefore,
            $"燃烧釜火属性应在战后永久上涨：before={calcinatorBurnBefore}, after={calcinatorBurnAfter}, Custom_9={custom9After}");

        // 4) 后续局外操作（退出战利品 + 移动卡牌重算光环）后 Custom_9 与双卡数值依然保持永久上涨
        DrainToChoice(run, engine);
        Assert.Null(engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(retort.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_5],
        }).Error);
        Assert.Equal(custom9After, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0));
        Assert.Equal(retortPoisonAfter, retort.Attributes.GetValueOrDefault(ECardAttributeType.PoisonApplyAmount, 0));
        Assert.Equal(calcinatorBurnAfter, calcinator.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount, 0));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 测试辅助方法
    // ════════════════════════════════════════════════════════════════════════

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null,
        int seed = 20261830)
    {
        var run = new RunState
        {
            RunId = "w183_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            CustomRules = (rules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
        };
        var engine = new RunEngine(
            run,
            Fx.Pool,
            Fx.CreateMonstersCopy(),
            Fx.LevelUps,
            Fx.Mode,
            Fx.Repo,
            new PvpGhostPool(),
            archetypeIndex: Fx.ArchetypeIndex);
        Assert.Null(engine.StartRun().Error);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        int startSlot,
        string? enchantment = null)
    {
        var coreTpl = Fx.Repo.GetCard(templateId);
        Assert.NotNull(coreTpl);
        string instId = "itm_" + Guid.NewGuid().ToString("N")[..8];
        var core = new CardInstance(coreTpl!, ShopEngine.ToCoreTier(tier), enchantment, instId)
        {
            StartSlot = startSlot,
        };
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(core, startSlot) || grid.TryAddAuto(core),
            $"无法放置测试卡牌 {templateId} 到 {section}:{startSlot}");

        EEnchantmentType? enchEnum = !string.IsNullOrEmpty(enchantment) && Enum.TryParse<EEnchantmentType>(enchantment, true, out var pe)
            ? pe
            : null;

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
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
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry SetupPaidShopWithSingleItem(
        RunState run,
        string templateId,
        ETier tier,
        EEnchantmentType? enchantment,
        int buyPrice)
        => SetupShopCandidateWithState(run, templateId, tier, ERunState.Encounter, selectionIsFree: false, buyPrice: buyPrice, enchantment: enchantment);

    private static RunState.CardEntry SetupShopCandidateWithState(
        RunState run,
        string templateId,
        ETier tier,
        ERunState state,
        bool selectionIsFree,
        int buyPrice,
        EEnchantmentType? enchantment = null)
    {
        var coreTpl = Fx.Repo.GetCard(templateId);
        Assert.NotNull(coreTpl);
        run.State = state;
        run.CurrentEncounterId = null;
        run.CurrentEncounterCoreCard = null;
        run.SelectionsMadeInCurrentContext = 0;
        run.CurrentMaxSelections = null;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = true,
            SelectionIsFree = selectionIsFree,
            CanExit = true,
        };
        run.SelectionSet.Clear();

        string instId = "shf_" + Guid.NewGuid().ToString("N")[..8];
        var core = new CardInstance(coreTpl!, ShopEngine.ToCoreTier(tier), enchantment?.ToString(), instId);
        core.BaseAttributes["BuyPrice"] = buyPrice;

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(core.EffectiveSize.ToString()),
            Tier = tier,
            Enchantment = enchantment,
            Owner = null,
            IsFreeCandidate = selectionIsFree,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        entry.Attributes[ECardAttributeType.BuyPrice] = buyPrice;
        run.Cards[instId] = entry;
        run.SelectionSet.Add(instId);
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string encounterId, uint day, uint hour)
    {
        var tpl = Fx.Pool.Get(encounterId);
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

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
        var cand = shop.CreateEncounterCandidate(tpl!, ShopEngine.ParseCardType(tpl!.Type), "enc");
        run.Cards[cand.InstanceId] = cand;
        run.SelectionSet.Add(cand.InstanceId);
        return cand;
    }

    private static void AdvanceToDayViaPlay(RunState run, RunEngine engine, uint targetDay)
    {
        int guard = 0;
        while (run.Day < targetDay && guard++ < 60)
        {
            if (run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
                break;

            if (run.State == ERunState.Choice)
            {
                Assert.NotEmpty(run.SelectionSet);
                var sel = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet.First()) });
                Assert.Null(sel.Error);
                continue;
            }
            StepOutOfSubState(run, engine);
        }
    }

    private static void DrainToChoice(RunState run, RunEngine engine)
    {
        int guard = 0;
        while (run.State != ERunState.Choice && guard++ < 30)
        {
            if (run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
                break;
            StepOutOfSubState(run, engine);
        }
    }

    private static void StepOutOfSubState(RunState run, RunEngine engine)
    {
        var ex = engine.Handle(new ExitCurrentStateCommand());
        if (ex.Error == null) return;
        if (run.SelectionSet.Count == 0) return;

        var first = run.Cards[run.SelectionSet.First()];
        INetCommand cmd = first.Type switch
        {
            ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(first.InstanceId) },
            ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.EncounterStep or ECardType.CombatEncounter or ECardType.PvpEncounter
                => new SelectEncounterCommand { InstanceId = new InstanceId(first.InstanceId) },
            _ => new SelectItemCommand { InstanceId = new InstanceId(first.InstanceId) },
        };
        var res = engine.Handle(cmd);
        Assert.Null(res.Error);
    }

    private sealed class WonderlandMiniHarness : IDisposable
    {
        public string TempRoot { get; }
        public ServerModHost ModHost { get; }
        public ServerModHost.RunModContext ModContext { get; }
        public GameDataRepository Repo => ModContext.Repository;
        public CardPool Pool => ModContext.Pool;
        public List<BazaarServer.Data.MonsterTemplate> Monsters => ModContext.Monsters;

        public WonderlandMiniHarness()
        {
            TempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_w183_wl_{Guid.NewGuid():N}");
            string tempState = Path.Combine(TempRoot, "state");
            string tempMods = Path.Combine(TempRoot, "mods");
            Directory.CreateDirectory(tempState);
            Directory.CreateDirectory(tempMods);

            CopyDirectory(
                Path.Combine(RepoRoot, "mods", "wonderland-expeditions"),
                Path.Combine(tempMods, "wonderland-expeditions"));

            ModHost = new ServerModHost(
                Fx.Repo,
                Fx.DataDir,
                tempState,
                Fx.CreateValidCardIdsCopy(),
                modsRootOverride: tempMods);

            var isolatedPool = Fx.Pool.CreateIsolatedOverlay(ModHost.ActiveRepository, ModHost.VisualBindingsByCustomId);
            var monstersCopy = MonsterPool.FromRepository(ModHost.ActiveRepository);
            ModHost.BindPools(isolatedPool, monstersCopy);
            var archIdx = CardArchetypeIndex.Build(isolatedPool, ModHost.ActiveRepository);
            ModContext = ModHost.ResolveRunModContext(RunContentSelection.Empty, isolatedPool, monstersCopy, archIdx);
        }

        public (RunState Run, RunEngine Engine) CreateEngine(uint day, uint hour, int gold)
        {
            var run = new RunState
            {
                RunId = $"w183_wl_{Guid.NewGuid():N}",
                Hero = EHero.Vanessa,
                Day = day,
                Hour = hour,
                State = ERunState.Choice,
                UnlockedSlots = 0b11_1111_1111,
                CustomRules = new CustomRunRuleSet().CloneNormalized(),
                RngSeed = 20261839,
            };
            run.HandGrid.UnlockedMask = 0b11_1111_1111;
            run.PlayerAttributes[EPlayerAttributeType.Gold] = gold;
            run.BasePlayerAttributes["Gold"] = gold;
            run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 1500;
            run.PlayerAttributes[EPlayerAttributeType.Health] = 1500;
            run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
            run.PlayerAttributes[EPlayerAttributeType.Level] = Math.Max(1, (int)day);

            var engine = new RunEngine(
                run,
                Pool,
                Monsters,
                Fx.LevelUps,
                Fx.Mode,
                Repo,
                Fx.Ghosts,
                archetypeIndex: ModContext.ArchetypeIndex,
                modHost: ModHost,
                runModContext: ModContext);
            typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone))!.SetValue(engine, true);
            return (run, engine);
        }

        public RunState.CardEntry AddOwnedItem(
            RunState run,
            string templateId,
            ETier tier,
            EInventorySection section,
            EContainerSocketId socket,
            string? instanceId = null)
        {
            var coreTpl = Repo.GetCard(templateId)!;
            var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, instanceId ?? ("itm_" + Guid.NewGuid().ToString("N")[..8]))
            {
                StartSlot = (int)socket,
            };
            var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
            Assert.True(grid.TryPlaceOrShift(core, (int)socket) || grid.TryAddAuto(core));

            var entry = new RunState.CardEntry
            {
                InstanceId = core.InstanceId,
                TemplateId = Guid.Parse(templateId),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(coreTpl.Size),
                Tier = tier,
                Owner = ECombatantId.Player,
                Section = section,
                Socket = (EContainerSocketId)core.StartSlot,
                CoreCard = core,
            };
            RunState.PopulateMetaFromTemplate(entry, Pool.Get(templateId), coreTpl);
            run.SyncEntryFromCoreCardAndDiff(entry, Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
            run.Cards[entry.InstanceId] = entry;
            return entry;
        }

        public void EnterCustomEncounter(RunState run, RunEngine engine, string encounterId)
        {
            var tpl = Repo.GetCard(encounterId);
            Assert.NotNull(tpl);
            string instId = "enc_" + Guid.NewGuid().ToString("N")[..8];
            var cand = new RunState.CardEntry
            {
                InstanceId = instId,
                TemplateId = StandaloneCardIdentity.ResolveWireGuid(encounterId),
                CustomCardId = encounterId,
                Type = ECardType.EventEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Gold,
            };
            run.State = ERunState.Choice;
            run.CurrentEncounterId = null;
            run.SelectionSet.Clear();
            run.Cards[instId] = cand;
            run.SelectionSet.Add(instId);

            var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(instId) });
            Assert.Null(enterOut.Error);
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
            foreach (string dir in Directory.GetDirectories(src))
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }

        public void Dispose()
        {
            try { Directory.Delete(TempRoot, recursive: true); } catch { }
        }
    }
}
