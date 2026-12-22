using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Data;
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
/// 群友反馈工单服务端回归测试：
///   - B005：商店全折（shop_half_off）刷新涨价倒挂与 RerollRules 同步、1 金伪绿标拦截、子步词条覆盖、
///     奇遇狂欢（event_carnival）及全部 14 条内置肉鸽词条遭遇/野怪流程防卡死扫查；
///   - B002（服务端侧）：神秘传送门 + 海克斯开局串联入场事件顺序、PreSplitGameSim 脏重随清理、
///     ActiveOpeningEventId 防残留、打完野 -> 战利品 -> 升级选奖（InterruptStateExited/SocketsUnlocked 时序）-> 首店与重连闭环。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class GroupFeedbackServerEventsTests
{
    private const string QuixelMerchantId = "323e2c05-f077-4774-84a5-9e89d8d1c9b9"; // Silver Always Merchant, StartingCost=3, CostIncrease=0
    private const string PipLevelUpId = "e2fc8bd4-b97d-485b-8bb6-5c966d336c4a";     // Pip (Level Up), EventEncounter
    private const string PipEnchantedItemRewardId = "8f0ee98c-3d74-4879-ae38-ae6498cd6f0d"; // S21 Lv2 Pip - Enchanted Item Reward, EncounterStep

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static RunEngine CreateEngine(RunState run)
        => new(
            run,
            Fx.Pool,
            Fx.CreateMonstersCopy(),
            Fx.LevelUps,
            Fx.Mode,
            Fx.Repo,
            new PvpGhostPool());

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null,
        int seed = 20261210)
    {
        var run = new RunState
        {
            RunId = "gf_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            CustomRules = (rules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
        };
        var engine = CreateEngine(run);
        var startOutcome = engine.StartRun();
        Assert.Null(startOutcome.Error);
        return (run, engine);
    }

    private static void AssertNoInvalidEmptyLock(RunState run, string context)
    {
        if (run.State is ERunState.Encounter or ERunState.Loot && run.SelectionSet.Count == 0)
        {
            Assert.True(run.SelectionRules.CanExit, $"{context}: 空货架状态下 CanExit 必须为 true 以防死锁");
        }
        if (run.State is ERunState.Choice or ERunState.LevelUp)
        {
            Assert.Null(run.CurrentEncounterId);
            Assert.Null(run.ActiveEncounterCardInstanceId);
            Assert.NotEmpty(run.SelectionSet);
        }
    }

    private static void AssertDealtCardsMatchFramePayload(INetMessage reply, string context)
    {
        var agg = Assert.IsType<NetMessageAggregate>(reply);
        var sims = agg.Messages.OfType<NetMessageGameSim>().ToList();
        Assert.NotEmpty(sims);

        for (int i = 0; i < sims.Count; i++)
        {
            var sim = sims[i].Data;
            bool hasSpawn = sim.Events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
            bool hasDeal = sim.Events.Any(e => e is GameSimEventCardDealt);
            if (sim.CurrentState?.StateName is not (ERunState.Combat or ERunState.PVPCombat))
            {
                Assert.False(hasSpawn && hasDeal,
                    $"{context}: 第 {i} 帧严禁同包混发 CardSpawned/PlayerSkillEquipped 与 CardDealt");
            }

            foreach (var ev in sim.Events)
            {
                if (ev is GameSimEventCardDealt dealt)
                {
                    Assert.True(sim.Cards.ContainsKey(dealt.InstanceId),
                        $"{context}: 第 {i} 帧 CardDealt({dealt.InstanceId}) 缺少同帧 SimUpdateCard");
                }
            }
        }
    }

    [Fact(DisplayName = "B005_ShopHalfOff_OfficialMerchantCostIncreaseZero_DoesNotInflateAndSyncsRerollRules")]
    public void B005_ShopHalfOff_OfficialMerchantCostIncreaseZero_DoesNotInflateAndSyncsRerollRules()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            MutatorIds = [MutatorCatalog.ShopHalfOff, MutatorCatalog.EventCarnival],
        };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261221);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 100);
        run.Day = 2;
        run.Hour = 1;

        // 1. 构造官方 0 涨价商人 Quixel（StartingCost=3, CostIncrease=0）并进入
        var quixelTpl = Fx.Pool.Get(QuixelMerchantId);
        Assert.NotNull(quixelTpl);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules);
        var cand = shop.CreateEncounterCandidate(quixelTpl!, ECardType.EventEncounter, "enc");
        run.StartSelectionDone = true;
        run.State = ERunState.Choice;
        run.CurrentEncounterId = null;
        run.ParentEncounterTemplateId = null;
        run.ActiveEncounterCardInstanceId = null;
        run.SelectionSet.Clear();
        run.Cards[cand.InstanceId] = cand;
        run.SelectionSet.Add(cand.InstanceId);

        var enterOutcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(cand.InstanceId) });
        Assert.Null(enterOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.NotEmpty(run.SelectionSet);
        Assert.NotNull(run.SelectionRules.RerollRules);
        Assert.Equal(0, run.SelectionRules.RerollRules!.CostIncrease);

        // 3 * 0.5 四舍五入为 2，且线缆 StartingCost 同步为 2
        Assert.Equal(2u, run.RerollCost);
        Assert.Equal(2, run.SelectionRules.RerollRules.StartingCost);

        // 允许连刷 2 次：CostIncrease==0 在 shop_half_off 下绝不能被 Math.Max(1, 0) 抬升为 3 / 4！
        run.RerollsRemaining = 3;
        var reroll1 = engine.Handle(new RerollCommand());
        Assert.Null(reroll1.Error);
        Assert.NotEmpty(run.SelectionSet);
        Assert.Equal(2u, run.RerollCost);

        var reroll2 = engine.Handle(new RerollCommand());
        Assert.Null(reroll2.Error);
        Assert.NotEmpty(run.SelectionSet);
        Assert.Equal(2u, run.RerollCost);

        // 2. 验证正数 CostIncrease 与 CostMax 在 shop_half_off 下按半价递增且不双重折半
        run.SelectionRules = RunState.CloneRules(run.SelectionRules) with
        {
            RerollRules = new RerollRules
            {
                TotalAllowedRerolls = 5,
                StartingCost = 2,
                CostIncrease = 2,
                CostMax = 6,
            },
        };
        run.BaseRerollCost = 2;
        run.RerollCost = 2;
        run.RerollsRemaining = 5;

        var rPos1 = engine.Handle(new RerollCommand());
        Assert.Null(rPos1.Error);
        Assert.Equal(3u, run.RerollCost); // +Floor(2 * 0.5) = +1 -> 3

        var rPos2 = engine.Handle(new RerollCommand());
        Assert.Null(rPos2.Error);
        Assert.Equal(3u, run.RerollCost); // CostMax 6 * 0.5 = 3 封顶
    }

    [Fact(DisplayName = "B005_ShopHalfOff_OneGoldItem_DoesNotRegisterFakeSamePriceDiscount")]
    public void B005_ShopHalfOff_OneGoldItem_DoesNotRegisterFakeSamePriceDiscount()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            MutatorIds = [MutatorCatalog.ShopHalfOff],
        };
        var (run, _) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261222);
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules);

        // 找一件原价 2 金的青铜小型物品
        var smallBronze = Fx.Pool.AllItems.FirstOrDefault(t =>
            Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false) &&
            string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase) &&
            !shop.IsZeroBuyPriceOrFreePackage(t, Fx.Repo.GetCard(t.Id), "Bronze"));
        Assert.NotNull(smallBronze);

        var coreTpl = Fx.Repo.GetCard(smallBronze!.Id);
        Assert.NotNull(coreTpl);
        string instId = shop.NewId("itm");
        var core = new CardInstance(coreTpl!, CardTier.Bronze, null, instId);
        var entry = shop.CreateEntryFromCoreInstance(core, isFree: false, explicitInstanceId: instId);
        shop.ApplyModeAndMutatorModifiersToEntry(entry, isFree: false, isMerchant: true, new Random(1));

        // 2 金五折后为 1 金；再试叠加 25% 折扣时因下限 1 导致原现同价，必须放弃注册伪折扣
        Assert.Equal(1, entry.Attributes[ECardAttributeType.BuyPrice]);
        var discount = shop.ApplyMerchantItemDiscount(entry, ShopEngine.MerchantItemDiscountPercent);
        Assert.Null(discount);
        Assert.Equal(1, entry.Attributes[ECardAttributeType.BuyPrice]);
        Assert.False(run.ActiveShelfDiscounts.ContainsKey(entry.InstanceId));
        Assert.False(entry.CoreCard!.HourMult.ContainsKey("BuyPrice"));
    }

    [Fact(DisplayName = "B005_EncounterStepRerollRules_AppliesShopHalfOffAndBloodMarketOverrides")]
    public void B005_EncounterStepRerollRules_AppliesShopHalfOffAndBloodMarketOverrides()
    {
        var stepRules = new SelectionRulesData
        {
            CanSelectMultiple = true,
            SelectionIsFree = false,
            CanExit = true,
            RerollRules = new RerollRulesData
            {
                TotalAllowedRerolls = 2,
                StartingCost = 4,
                CostIncrease = 0,
            },
        };

        // 1. shop_half_off
        var (halfRun, _) = CreateStartedRun(
            EHero.Vanessa,
            new CustomRunRuleSet { MutatorIds = [MutatorCatalog.ShopHalfOff] },
            seed: 20261223);
        var halfShop = new ShopEngine(halfRun, Fx.Pool, Fx.Repo, halfRun.CustomRules);
        EncounterStepEngine.ApplySelectionRulesData(halfRun, halfShop, stepRules);
        Assert.Equal(2u, halfRun.RerollCost);
        Assert.Equal(2u, halfRun.BaseRerollCost);
        Assert.Equal(2, halfRun.SelectionRules.RerollRules!.StartingCost);

        // 2. blood_market
        var (bloodRun, _) = CreateStartedRun(
            EHero.Vanessa,
            new CustomRunRuleSet { MutatorIds = [MutatorCatalog.BloodMarket] },
            seed: 20261224);
        var bloodShop = new ShopEngine(bloodRun, Fx.Pool, Fx.Repo, bloodRun.CustomRules);
        EncounterStepEngine.ApplySelectionRulesData(bloodRun, bloodShop, stepRules);
        Assert.Equal(0u, bloodRun.RerollCost);
        Assert.Equal(0, bloodRun.SelectionRules.RerollRules!.StartingCost);
        Assert.Equal(0, bloodRun.SelectionRules.RerollRules.CostIncrease);
    }

    [Fact(DisplayName = "B005_ShopHalfOffAndEventCarnival_MultiDayEncountersAndMonsters_NeverStalls")]
    public void B005_ShopHalfOffAndEventCarnival_MultiDayEncountersAndMonsters_NeverStalls()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            MutatorIds = [MutatorCatalog.ShopHalfOff, MutatorCatalog.EventCarnival],
        };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261225);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 80);

        int encountersEntered = 0;
        int monstersFought = 0;
        int rerollsSucceeded = 0;

        for (int step = 0; step < 90 && run.Day <= 3 && run.State is not (ERunState.EndRunVictory or ERunState.EndRunDefeat); step++)
        {
            AssertNoInvalidEmptyLock(run, $"Step {step} Day {run.Day} Hour {run.Hour} State {run.State}");

            if (run.State == ERunState.Choice)
            {
                Assert.NotEmpty(run.SelectionSet);
                string pickId = run.SelectionSet[step % run.SelectionSet.Count];
                var picked = run.Cards[pickId];
                var stateBefore = run.State;
                var cmd = new SelectEncounterCommand { InstanceId = new InstanceId(pickId) };
                var outcome = engine.Handle(cmd);
                Assert.Null(outcome.Error);

                if (picked.Type == ECardType.CombatEncounter)
                {
                    monstersFought++;
                    Assert.NotNull(outcome.CombatSpawnSim);
                    Assert.NotNull(outcome.Combat);
                    Assert.NotNull(outcome.CombatDespawnSim);
                }
                else
                {
                    encountersEntered++;
                    var reply = GameServerEndpoints.BuildCommandReply(
                        cmd, run, outcome, stateBefore, false, false, out _, out _);
                    AssertDealtCardsMatchFramePayload(reply, $"Choice->Enc step={step}");
                }
            }
            else if (run.State == ERunState.Encounter)
            {
                if (run.RerollsRemaining > 0 && run.SelectionRules.RerollRules != null && rerollsSucceeded < 3)
                {
                    var rerollStateBefore = run.State;
                    var rerollCmd = new RerollCommand();
                    var rerollOut = engine.Handle(rerollCmd);
                    if (rerollOut.Error == null)
                    {
                        rerollsSucceeded++;
                        Assert.NotEmpty(run.SelectionSet);
                        var reply = GameServerEndpoints.BuildCommandReply(
                            rerollCmd, run, rerollOut, rerollStateBefore, false, false, out _, out _);
                        AssertDealtCardsMatchFramePayload(reply, $"Reroll step={step}");
                    }
                }

                if (run.SelectionRules.CanExit)
                {
                    var exitOut = engine.Handle(new ExitCurrentStateCommand());
                    Assert.Null(exitOut.Error);
                }
                else if (run.SelectionSet.Count > 0)
                {
                    string optId = run.SelectionSet[0];
                    var opt = run.Cards[optId];
                    INetCommand pickCmd = opt.Type switch
                    {
                        ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(optId) },
                        ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(optId) },
                        _ => new SelectEncounterCommand { InstanceId = new InstanceId(optId) },
                    };
                    var pickOut = engine.Handle(pickCmd);
                    if (pickOut.Error != null)
                        Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
                }
            }
            else if (run.State == ERunState.LevelUp)
            {
                Assert.NotEmpty(run.SelectionSet);
                string lvlId = run.SelectionSet[0];
                var lvlCard = run.Cards[lvlId];
                INetCommand lvlCmd = lvlCard.Type switch
                {
                    ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(lvlId) },
                    ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(lvlId) },
                    _ => new SelectEncounterCommand { InstanceId = new InstanceId(lvlId) },
                };
                var lvlOut = engine.Handle(lvlCmd);
                if (lvlOut.Error != null)
                    Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            }
            else if (run.State is ERunState.Loot or ERunState.Pedestal)
            {
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            }
        }

        Assert.True(encountersEntered >= 4, $"预期至少进入 4 次遭遇，实际 {encountersEntered}");
        Assert.True(monstersFought >= 2, $"预期至少进行 2 场野怪战，实际 {monstersFought}");
    }

    [Fact(DisplayName = "B005_All14BuiltInMutators_EncounterAndMonsterSafetySweep_NeverDeadlocks")]
    public void B005_All14BuiltInMutators_EncounterAndMonsterSafetySweep_NeverDeadlocks()
    {
        foreach (var mut in MutatorCatalog.All)
        {
            var rules = new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.MutatorChallenge,
                MutatorIds = [mut.Id],
            };
            var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261300 + mut.Id.Length);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 80);

            bool foughtMonster = false;
            bool enteredEncounter = false;
            for (int step = 0; step < 30 && !foughtMonster && run.State is not (ERunState.EndRunVictory or ERunState.EndRunDefeat); step++)
            {
                AssertNoInvalidEmptyLock(run, $"Mutator={mut.Id} step={step}");
                if (run.State == ERunState.Choice)
                {
                    string pickId = run.SelectionSet[0];
                    var picked = run.Cards[pickId];
                    var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pickId) });
                    Assert.Null(res.Error);
                    if (picked.Type == ECardType.CombatEncounter)
                        foughtMonster = true;
                    else
                        enteredEncounter = true;
                }
                else
                {
                    var exit = engine.Handle(new ExitCurrentStateCommand());
                    if (exit.Error != null && run.SelectionSet.Count > 0)
                    {
                        string optId = run.SelectionSet[0];
                        var opt = run.Cards[optId];
                        INetCommand pickCmd = opt.Type switch
                        {
                            ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(optId) },
                            ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(optId) },
                            _ => new SelectEncounterCommand { InstanceId = new InstanceId(optId) },
                        };
                        Assert.Null(engine.Handle(pickCmd).Error);
                    }
                }
            }

            Assert.True(enteredEncounter, $"词条 {mut.Id} 未能成功进入常规遭遇");
            Assert.True(foughtMonster, $"词条 {mut.Id} 未能顺利进入 Hour 3 野怪战");
        }

        // 触类旁通验证 GoldenStart + AllEnchanted 不产出废弃附魔 Mystical / Ethereal
        var comboRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            MutatorIds = [MutatorCatalog.GoldenStart, MutatorCatalog.AllEnchanted],
        };
        var (comboRun, _) = CreateStartedRun(EHero.Pygmalien, comboRules, seed: 20261399);
        foreach (var item in comboRun.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item))
        {
            string? enchName = item.Enchantment?.ToString() ?? item.CoreCard?.Enchantment;
            if (!string.IsNullOrEmpty(enchName))
            {
                Assert.False(
                    enchName.Equals("Mystical", StringComparison.OrdinalIgnoreCase) ||
                    enchName.Equals("Ethereal", StringComparison.OrdinalIgnoreCase),
                    $"GoldenStart+AllEnchanted 不得赋予废弃附魔 {enchName}");
            }
        }
    }

    [Fact(DisplayName = "B002_MysteriousPortalAndHextech_OpeningToHextechToShopReroll_StrictProtocolOrder")]
    public void B002_MysteriousPortalAndHextech_OpeningToHextechToShopReroll_StrictProtocolOrder()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            // 注：MysteriousPortal 已按官方起始天改为 Day 6 0 耗时保底，Day 1 开局串联海克斯采用原生 Day 1 且可退出的 WishingFountain 验证相同协议契约
            StartingOfficialEventIds = [OfficialStartingEventCatalog.WishingFountainId],
        };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261230);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 60);

        // 1. 开局进入许愿池（Day 1 交互奇遇）
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(OfficialStartingEventCatalog.WishingFountainCardId, run.CurrentEncounterId, ignoreCase: true);
        Assert.Equal(OfficialStartingEventCatalog.WishingFountainId, run.ActiveOpeningEventId);
        Assert.NotEmpty(run.SelectionSet);
        Assert.False(string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId));

        // 2. 退出神秘传送门 -> 自动 0 小时切入海克斯三选一；
        //    旧神秘传送门顶栏卡 CardDisposed 必须严格排在新海克斯 CardDealt 与 StateTransitioned 之前！
        var exitPortalBefore = run.State;
        var exitPortalCmd = new ExitCurrentStateCommand();
        var enterHexOutcome = engine.Handle(exitPortalCmd);
        Assert.Null(enterHexOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.IsInHextechSelection);
        Assert.Null(run.ActiveOpeningEventId);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.False(string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId));

        var hexEnterEvents = enterHexOutcome.SecondaryGameSimEvents ?? enterHexOutcome.Events;
        int firstHexStateIdx = hexEnterEvents.FindIndex(e => e is GameSimEventStateTransitioned);
        Assert.True(firstHexStateIdx >= 0, "进入海克斯必须发射 StateTransitioned");
        int lastHexDisposeIdx = hexEnterEvents.FindLastIndex(e => e is GameSimEventCardDisposed);
        Assert.True(lastHexDisposeIdx < firstHexStateIdx,
            $"旧顶栏/货架卡 CardDisposed({lastHexDisposeIdx}) 必须严格早于 StateTransitioned({firstHexStateIdx})");

        var enterHexReply = GameServerEndpoints.BuildCommandReply(
            exitPortalCmd, run, enterHexOutcome, exitPortalBefore, false, false, out _, out _);
        AssertDealtCardsMatchFramePayload(enterHexReply, "Portal->Hextech");

        // 3. 选择一张海克斯强化 -> 必然拆包；校验包 1 PreSplitGameSim 不带脏重随规则，包 2 切入干净状态
        string chosenHexId = run.SelectionSet[0];
        var pickHexBefore = run.State;
        var pickHexCmd = new SelectSkillCommand { InstanceId = new InstanceId(chosenHexId) };
        var pickHexOutcome = engine.Handle(pickHexCmd);
        Assert.Null(pickHexOutcome.Error);
        Assert.False(run.IsInHextechSelection);
        Assert.Null(run.ActiveOpeningEventId);
        Assert.NotNull(pickHexOutcome.PreSplitGameSim);
        Assert.Null(pickHexOutcome.PreSplitGameSim!.CurrentState?.SelectionContextRules?.RerollRules);
        Assert.Null(pickHexOutcome.PreSplitGameSim.CurrentState?.RerollCost);
        Assert.Null(pickHexOutcome.PreSplitGameSim.CurrentState?.RerollsRemaining);

        var pickHexReply = GameServerEndpoints.BuildCommandReply(
            pickHexCmd, run, pickHexOutcome, pickHexBefore, false, false, out _, out _);
        AssertDealtCardsMatchFramePayload(pickHexReply, "Hextech->Next");

        // 若所选海克斯附带搭档传送门或直接升级，先安全完成再进入 Day 1 Hour 1 Choice
        for (int g = 0; g < 6 && run.State != ERunState.Choice; g++)
        {
            var stepExit = engine.Handle(new ExitCurrentStateCommand());
            if (stepExit.Error != null && run.SelectionSet.Count > 0)
            {
                string sid = run.SelectionSet[0];
                var sc = run.Cards[sid];
                INetCommand c = sc.Type == ECardType.Skill
                    ? new SelectSkillCommand { InstanceId = new InstanceId(sid) }
                    : new SelectEncounterCommand { InstanceId = new InstanceId(sid) };
                Assert.Null(engine.Handle(c).Error);
            }
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(1u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.NotEmpty(run.SelectionSet);

        // 4. 进入 Day 1 Hour 1 左槽商人并执行刷新：货架非空、刷新无多余 StateTransitioned、每张新卡随帧下发
        string shopChoiceId = run.SelectionSet[0];
        var enterShopBefore = run.State;
        var enterShopCmd = new SelectEncounterCommand { InstanceId = new InstanceId(shopChoiceId) };
        var enterShopOutcome = engine.Handle(enterShopCmd);
        Assert.Null(enterShopOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.NotEmpty(run.SelectionSet);
        var enterShopReply = GameServerEndpoints.BuildCommandReply(
            enterShopCmd, run, enterShopOutcome, enterShopBefore, false, false, out _, out _);
        AssertDealtCardsMatchFramePayload(enterShopReply, "PostHextech->Shop");

        if (run.RerollsRemaining > 0 && run.SelectionRules.RerollRules != null)
        {
            var rerollBefore = run.State;
            var rerollCmd = new RerollCommand();
            var rerollOutcome = engine.Handle(rerollCmd);
            Assert.Null(rerollOutcome.Error);
            Assert.NotEmpty(run.SelectionSet);
            Assert.Empty(rerollOutcome.Events.OfType<GameSimEventStateTransitioned>());
            var rerollReply = GameServerEndpoints.BuildCommandReply(
                rerollCmd, run, rerollOutcome, rerollBefore, false, false, out _, out _);
            AssertDealtCardsMatchFramePayload(rerollReply, "PostHextech->ShopReroll");
        }
    }

    [Fact(DisplayName = "B002_PostPveCombat_LootToLevelUp_InterruptAndSocketsOrder_ThenFirstShopNonEmpty")]
    public void B002_PostPveCombat_LootToLevelUp_InterruptAndSocketsOrder_ThenFirstShopNonEmpty()
    {
        var (run, engine) = CreateStartedRun(EHero.Vanessa, new CustomRunRuleSet(), seed: 20261240);

        // 推进至 Day 1 Hour 3 野怪选择，并预置经验确保打赢野怪恰好升级 Lv1 -> Lv2 并解锁手牌槽位
        for (int guard = 0; guard < 18 && !(run.State == ERunState.Choice && run.Hour == 3); guard++)
        {
            if (run.State == ERunState.Choice)
            {
                Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
            }
            else if (run.SelectionRules.CanExit)
            {
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            }
            else if (run.SelectionSet.Count > 0)
            {
                string sid = run.SelectionSet[0];
                var sc = run.Cards[sid];
                INetCommand stepCmd = sc.Type switch
                {
                    ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(sid) },
                    ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(sid) },
                    _ => new SelectEncounterCommand { InstanceId = new InstanceId(sid) },
                };
                var stepOut = engine.Handle(stepCmd);
                if (stepOut.Error != null)
                    Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            }
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3u, run.Hour);

        // 给足血量与一件高伤武器确保稳赢 Day 1 任意野怪，同时设置 Experience=7（>=1 XP 即达 8 升级至 Lv2，且单次不连升 Lv3）
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 1);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, 7);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 50);

        foreach (var existing in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section == EInventorySection.Hand).ToList())
        {
            if (existing.CoreCard != null) run.HandGrid.Remove(existing.CoreCard);
            run.Cards.Remove(existing.InstanceId);
        }

        var weapon = Fx.Pool.AllItems.First(t =>
            Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false) &&
            t.Tags.Contains("Weapon", StringComparer.OrdinalIgnoreCase) &&
            string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase));
        var weaponCore = new CardInstance(Fx.Repo.GetCard(weapon.Id)!, CardTier.Gold, null, "itm_test_win");
        weaponCore.PermanentAdd["DamageAmount"] = 500;
        var weaponEntry = new RunState.CardEntry
        {
            InstanceId = weaponCore.InstanceId,
            TemplateId = Guid.Parse(weapon.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = weaponCore,
        };
        Assert.True(run.HandGrid.TryPlaceOrShift(weaponCore, 3));
        run.Cards[weaponEntry.InstanceId] = weaponEntry;

        // 1. 选野怪打赢
        string monsterId = run.SelectionSet[0];
        var combatOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(monsterId) });
        Assert.Null(combatOut.Error);
        Assert.NotNull(combatOut.CombatSpawnSim);
        Assert.NotNull(combatOut.Combat);
        Assert.NotNull(combatOut.CombatDespawnSim);
        Assert.Equal(2, run.PlayerAttributes[EPlayerAttributeType.Level]);

        // 2. 若进入 Loot 则退出战利品进入 LevelUp
        if (run.State == ERunState.Loot)
        {
            var exitLoot = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitLoot.Error);
        }

        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.Null(run.CurrentEncounterId);
        Assert.Null(run.ActiveEncounterCardInstanceId);
        Assert.NotEmpty(run.SelectionSet);

        // 3. S21 Lv2 下发 3 个含 TActionGameDealCards 的 EncounterStep（如 Pip - Enchanted Item Reward / Package），
        //    先点选步骤展开子货架，再从子货架选卡或退出 LevelUp，验证离开 LevelUp 帧中 InterruptStateExited 与 SocketsUnlocked 均严格早于 StateTransitioned
        string? pipInstId = run.SelectionSet.FirstOrDefault(id =>
            string.Equals(RunState.ResolveCoreTemplateId(run.Cards[id]), PipEnchantedItemRewardId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(RunState.ResolveCoreTemplateId(run.Cards[id]), PipLevelUpId, StringComparison.OrdinalIgnoreCase));
        string pickLvlId = pipInstId ?? run.SelectionSet[0];
        var pickLvlEntry = run.Cards[pickLvlId];
        var lvlStateBefore = run.State;
        INetCommand pickLvlCmd = pickLvlEntry.Type switch
        {
            ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(pickLvlId), Section = EInventorySection.Hand },
            ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(pickLvlId) },
            _ => new SelectEncounterCommand { InstanceId = new InstanceId(pickLvlId) },
        };

        var pickLvlOut = engine.Handle(pickLvlCmd);
        Assert.Null(pickLvlOut.Error);

        // 若选中的 S21 Lv2 步骤（含 TActionGameDealCards）在 LevelUp 原地展开子货架，继续选取子货架卡或退出以触发真正的 LevelUp 退出帧
        if (run.State == ERunState.LevelUp)
        {
            lvlStateBefore = run.State;
            if (run.SelectionSet.Count > 0)
            {
                string subId = run.SelectionSet[0];
                var subEntry = run.Cards[subId];
                pickLvlCmd = subEntry.Type switch
                {
                    ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(subId), Section = EInventorySection.Hand },
                    ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(subId) },
                    _ => new SelectEncounterCommand { InstanceId = new InstanceId(subId) },
                };
            }
            else
            {
                pickLvlCmd = new ExitCurrentStateCommand();
            }
            pickLvlOut = engine.Handle(pickLvlCmd);
            Assert.Null(pickLvlOut.Error);

            if (run.State == ERunState.LevelUp)
            {
                lvlStateBefore = run.State;
                pickLvlCmd = new ExitCurrentStateCommand();
                pickLvlOut = engine.Handle(pickLvlCmd);
                Assert.Null(pickLvlOut.Error);
            }
        }

        var lvlExitEvents = pickLvlOut.SecondaryGameSimEvents ?? pickLvlOut.Events;
        int stateIdx = lvlExitEvents.FindIndex(e => e is GameSimEventStateTransitioned);
        int exitIntIdx = lvlExitEvents.FindIndex(e => e is GameSimEventInterruptStateExited ixe && ixe.ExitedState == ERunState.LevelUp);
        Assert.True(stateIdx >= 0, "离开 LevelUp 必须发出 StateTransitioned");
        Assert.True(exitIntIdx >= 0 && exitIntIdx < stateIdx,
            $"GameSimEventInterruptStateExited({exitIntIdx}) 必须严格早于 StateTransitioned({stateIdx})");

        int socketsIdx = lvlExitEvents.FindIndex(e => e is GameSimEventSocketsUnlocked);
        if (socketsIdx >= 0)
        {
            Assert.True(socketsIdx < stateIdx,
                $"GameSimEventSocketsUnlocked({socketsIdx}) 必须严格早于 StateTransitioned({stateIdx})");
        }

        var pickLvlReply = GameServerEndpoints.BuildCommandReply(
            pickLvlCmd, run, pickLvlOut, lvlStateBefore, false, false, out _, out _);
        AssertDealtCardsMatchFramePayload(pickLvlReply, "LevelUp->Next");

        // 若 Pip 进入子遭遇，先退出回到 Hour 4 Choice
        if (run.State == ERunState.Encounter)
        {
            Assert.NotEmpty(run.SelectionSet);
            var exitPip = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitPip.Error);
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(4u, run.Hour);
        Assert.NotEmpty(run.SelectionSet);

        // 4. 打完野进入 Hour 4 第一个商店：货架必须非空且同帧携带全部卡数据；重连快照排除 ActiveEncounterCard 且货架完整
        string firstShopId = run.SelectionSet[0];
        var shopBefore = run.State;
        var enterShopCmd = new SelectEncounterCommand { InstanceId = new InstanceId(firstShopId) };
        var enterShopOut = engine.Handle(enterShopCmd);
        Assert.Null(enterShopOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.NotEmpty(run.SelectionSet);
        Assert.False(string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId));

        var firstShopReply = GameServerEndpoints.BuildCommandReply(
            enterShopCmd, run, enterShopOut, shopBefore, false, false, out _, out _);
        AssertDealtCardsMatchFramePayload(firstShopReply, "PostPve->Hour4FirstShop");

        var resumeSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run, updateWireTracking: false);
        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(run, stateSyncAlreadyCarriesBoard: true);
        Assert.DoesNotContain(resumeSnap.Cards, c => string.Equals(c.InstanceId, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal));
        Assert.Equal(run.SelectionSet.Count, resumeEvents.OfType<GameSimEventCardDealt>().Count());
        Assert.Contains(resumeEvents.OfType<GameSimEventStateTransitioned>(), st => st.ToState == ERunState.Encounter && !string.IsNullOrEmpty(st.CurrentEncounterId));
    }
}
