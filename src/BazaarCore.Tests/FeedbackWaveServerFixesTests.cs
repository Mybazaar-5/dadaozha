using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.TempoNet.Enums;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Storage;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 玩家反馈波次服务端核心引擎回归测试（覆盖 7 大修复点）：
/// 1. Resume 首包 NetMessageGameStateSync.Cards 排除 ActiveEncounterCard（服务端不误删、StateTransitioned 正常下发）；
/// 2. 连升多级（如 9 -> 10 -> 11 / 12）触发 Resume 空货架自愈时按 currentLvl - PendingLevelUps 还原 10 级附魔祭坛不跳级；
/// 3. 每日挑战开局与终局落榜强制按今日 UTC+8 刷新日期/种子/词条，并兜底清零 StartingItems / StartingSkills；
/// 4. 预设开局物品槽位已满溢出时写入中文 PendingStartToastZh（且不被后续剧本初始化逻辑清空）；
/// 5. 血色黑市与免费首刷并存时：首次免费刷新不扣血、不扣金，第二次刷新才按血色黑市扣 5% 最大生命；
/// 6. golden_start + all_enchanted 联动合法随机附魔，且基于 _run.MasterSeed 遵循 8 位 S 种子码确定性；
/// 7. 商店/奇遇翻页（isReroll）保活 CurrentMaxSelections 与 BaseRerollCost、替换货架清计数并保活上限、单页野怪禁翻页；
/// 8. 镜像池指南 B2：IsGhostDayValidForRunDay（非无尽 Day 16+ 接受全部 Day >= 13）及按镜像自身天数校验血量。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class FeedbackWaveServerFixesTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private sealed class RecordingSocialSink : ISocialAndReplaySink
    {
        public List<RunLeaderboardSubmission> Submissions { get; } = new();
        public List<CombatReplayRecord> Replays { get; } = new();

        public string SaveCombatReplay(CombatReplayRecord record)
        {
            Replays.Add(record);
            return record.ReplayId;
        }

        public void RecordRunLeaderboard(RunLeaderboardSubmission submission)
            => Submissions.Add(submission);

        public void PublishSystemBroadcast(string? lobbyId, string msgType, string contentZh, object? meta = null)
        {
        }
    }

    private static (RunState Run, RunEngine Engine) CreateRunAndEngine(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null,
        int seed = 81001,
        ISocialAndReplaySink? socialSink = null,
        PvpGhostPool? ghosts = null)
    {
        var run = new RunState
        {
            RunId = "fw_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            AccountId = "acc_fw_" + Guid.NewGuid().ToString("N")[..8],
            Username = "FeedbackTester",
            RngSeed = seed,
            CustomRules = rules ?? new CustomRunRuleSet(),
        };
        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            ghosts ?? new PvpGhostPool(),
            socialSink: socialSink);
        return (run, engine);
    }

    private static string FindAnyMerchantEncounterId()
    {
        var merchant = Pool.Value.OfType("EventEncounter")
            .FirstOrDefault(t =>
            {
                var coreTpl = Repo.Value.GetCard(t.Id);
                return Guid.TryParse(t.Id, out _)
                    && CardArchetypeIndex.IsMerchantEncounterTemplate(t.Id, t.InternalName ?? "", t, coreTpl);
            });
        Assert.NotNull(merchant);
        return merchant!.Id;
    }

    [Fact]
    public void Fix1_ResumeStateSync_ExcludesActiveEncounterCard_PreservesServerState_AndEmitsStateTransitioned()
    {
        var pedestalTpl = Pool.Value.OfType("PedestalEncounter")
            .FirstOrDefault(t => Guid.TryParse(t.Id, out _));
        Assert.NotNull(pedestalTpl);
        Guid pedestalGuid = Guid.Parse(pedestalTpl!.Id);

        var ownedItemTpl = Pool.Value.AllItems.First(c => Pool.Value.IsPlayerSpawnable(c) && Guid.TryParse(c.Id, out _));
        var candItemTpl = Pool.Value.AllItems.Skip(1).First(c => Pool.Value.IsPlayerSpawnable(c) && Guid.TryParse(c.Id, out _));

        var run = new RunState
        {
            RunId = "fw_resume_ped_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            State = ERunState.Pedestal,
            Day = 5,
            Hour = 2,
            CurrentEncounterId = pedestalTpl.Id,
            ActiveEncounterCardInstanceId = "enc_active_ped_01",
            StartSelectionDone = true,
        };

        run.Cards["enc_active_ped_01"] = new RunState.CardEntry
        {
            InstanceId = "enc_active_ped_01",
            TemplateId = pedestalGuid,
            Type = ECardType.PedestalEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            Socket = EContainerSocketId.Socket_5,
        };
        run.Cards["itm_owned_01"] = new RunState.CardEntry
        {
            InstanceId = "itm_owned_01",
            TemplateId = Guid.Parse(ownedItemTpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(ownedItemTpl.Size),
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
        };
        run.Cards["itm_cand_01"] = new RunState.CardEntry
        {
            InstanceId = "itm_cand_01",
            TemplateId = Guid.Parse(candItemTpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(candItemTpl.Size),
            Tier = ETier.Bronze,
            Owner = null,
        };
        run.SelectionSet.Add("itm_cand_01");

        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(run, stateSyncAlreadyCarriesBoard: true);
        var stateSyncSnap = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run);

        // 1. 服务端权威状态绝不误删 ActiveEncounterCard
        Assert.Equal("enc_active_ped_01", run.ActiveEncounterCardInstanceId);
        Assert.True(run.Cards.ContainsKey("enc_active_ped_01"));

        // 2. Resume 首包 NetMessageGameStateSync.Cards 必须排除 ActiveEncounterCard，同时保留玩家物品与候选卡
        Assert.DoesNotContain(stateSyncSnap.Cards, c => c.InstanceId == "enc_active_ped_01");
        Assert.DoesNotContain(stateSyncSnap.Cards, c => c.Owner == null && c.TemplateId == pedestalGuid);
        Assert.Contains(stateSyncSnap.Cards, c => c.InstanceId == "itm_owned_01");
        Assert.Contains(stateSyncSnap.Cards, c => c.InstanceId == "itm_cand_01");

        // 3. BuildResumeEvents 正常下发 StateTransitioned(Pedestal, pedestalGuid)，驱动客户端原生触发 EncounterPlacedEvent
        Assert.Contains(resumeEvents, e =>
            e is GameSimEventStateTransitioned st &&
            st.ToState == ERunState.Pedestal &&
            string.Equals(st.CurrentEncounterId, pedestalGuid.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Fix2_MultiLevelUp_ResumeSelfHeal_RestoresLevel10EnchantPedestalInsteadOfSkipping()
    {
        // 参考基准：官方 10 级奖励（含附魔祭坛 PedestalEncounter）与 11 级奖励对比
        var refLv10Run = new RunState
        {
            RunId = "fw_lv10_ref",
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 8,
            Hour = 2,
            RngSeed = 82010,
        };
        refLv10Run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 10);
        var refLv10Shop = new ShopEngine(refLv10Run, Pool.Value, Repo.Value);
        refLv10Shop.DealLevelUpChoices(10, LevelUps.Value);
        Assert.NotEmpty(refLv10Run.SelectionSet);
        Assert.Contains(refLv10Run.SelectionSet, id => refLv10Run.Cards[id].Type == ECardType.PedestalEncounter);

        // 场景 A：从 9 级连升 2 级到 11 级；进入 10 级 LevelUp 时 ConsumeNextPendingLevelUpToEvents 已将 PendingLevelUps 从 2 减至 1
        var multiRun = new RunState
        {
            RunId = "fw_lv10_heal_2",
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            Day = 8,
            Hour = 2,
            State = ERunState.LevelUp,
            PendingLevelUps = 1,
            StartSelectionDone = true,
            RngSeed = 82010,
        };
        multiRun.SetBasePlayerAttribute(EPlayerAttributeType.Level, 11);

        _ = new RunEngine(multiRun, Pool.Value, Monsters.Value, LevelUps.Value, Mode.Value, Repo.Value, new PvpGhostPool());

        // 自愈必须按 currentLvl(11) - PendingLevelUps(1) = 10 级发牌，包含 10 级附魔祭坛（且与标准 10 级候选一致）
        Assert.NotEmpty(multiRun.SelectionSet);
        Assert.Contains(multiRun.SelectionSet, id => multiRun.Cards[id].Type == ECardType.PedestalEncounter);
        Assert.Equal(
            refLv10Run.SelectionSet.Select(id => refLv10Run.Cards[id].TemplateId).OrderBy(g => g).ToList(),
            multiRun.SelectionSet.Select(id => multiRun.Cards[id].TemplateId).OrderBy(g => g).ToList());

        // 场景 B：连升 3 级到 12 级（当前处于 10 级 LevelUp，后续仍余 2 级待消费：PendingLevelUps = 2）
        var tripleRun = new RunState
        {
            RunId = "fw_lv10_heal_3",
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            Day = 8,
            Hour = 2,
            State = ERunState.LevelUp,
            PendingLevelUps = 2,
            StartSelectionDone = true,
            RngSeed = 82010,
        };
        tripleRun.SetBasePlayerAttribute(EPlayerAttributeType.Level, 12);

        _ = new RunEngine(tripleRun, Pool.Value, Monsters.Value, LevelUps.Value, Mode.Value, Repo.Value, new PvpGhostPool());

        Assert.NotEmpty(tripleRun.SelectionSet);
        Assert.Contains(tripleRun.SelectionSet, id => tripleRun.Cards[id].Type == ECardType.PedestalEncounter);
    }

    [Fact]
    public void Fix3A_DailyChallenge_StartAndEndRun_ForceTodayUtc8_AndClearPresetStartingCards()
    {
        // 选用非 Vanessa 专属卡作为个人预设，即使当日每日挑战随机命中 golden_start 也绝不会偶然抽中撞卡
        var presetItem = Pool.Value.AllItems.First(c =>
            Pool.Value.IsPlayerSpawnable(c) &&
            c.Heroes.Length > 0 &&
            !c.Heroes.Contains("Vanessa", StringComparer.OrdinalIgnoreCase) &&
            !c.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase) &&
            Repo.Value.GetCard(c.Id) != null);
        var presetSkill = Pool.Value.AllSkills.First(c =>
            Pool.Value.IsPlayerSpawnable(c) &&
            c.Heroes.Length > 0 &&
            !c.Heroes.Contains("Vanessa", StringComparer.OrdinalIgnoreCase) &&
            !c.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase) &&
            Repo.Value.GetCard(c.Id) is { } st &&
            !MonsterPool.IsBlockedDebugOrBlankArtSkill(st));

        string todayKey = DailyChallengeSeedGenerator.GetTodayDateKeyUtc8();
        var todaySpec = DailyChallengeSeedGenerator.GenerateSpec(todayKey);

        var staleDailyRules = CustomRunRuleSet.CreatePreset(EGameModePreset.PureOfficial, ESpecialModeId.DailyChallenge);
        staleDailyRules.DailyChallengeDate = "2024-01-01"; // 模拟昨日或过期日期残留
        staleDailyRules.FixedRunSeed = 123456;
        staleDailyRules.MutatorIds = new List<string> { MutatorCatalog.DoubleEconomy };
        staleDailyRules.StartingItems = new List<PresetCardSpec>
        {
            new() { TemplateId = presetItem.Id, Tier = "Gold" }
        };
        staleDailyRules.StartingSkills = new List<PresetCardSpec>
        {
            new() { TemplateId = presetSkill.Id, Tier = "Gold" }
        };

        var sink = new RecordingSocialSink();
        var (run, engine) = CreateRunAndEngine(EHero.Vanessa, staleDailyRules, seed: 83001, socialSink: sink);
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);

        // 1. 开局强制刷新为今日 UTC+8 配方（日期、主种子与词条）
        Assert.Equal(todayKey, run.CustomRules.DailyChallengeDate);
        Assert.Equal(todaySpec.MasterSeed, run.CustomRules.FixedRunSeed);
        Assert.Equal(todaySpec.MasterSeed, run.MasterSeed);
        Assert.Equal(todaySpec.MutatorIds, run.CustomRules.MutatorIds);

        // 2. 兜底清零个人预设开局物品与技能（不得串入每日挑战）
        Assert.Empty(run.CustomRules.StartingItems);
        Assert.Empty(run.CustomRules.StartingSkills);
        Assert.DoesNotContain(run.Cards.Values, c =>
            c.Owner == ECombatantId.Player &&
            string.Equals(RunState.ResolveCoreTemplateId(c), presetItem.Id, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(run.Cards.Values, c =>
            c.Owner == ECombatantId.Player &&
            string.Equals(RunState.ResolveCoreTemplateId(c), presetSkill.Id, StringComparison.OrdinalIgnoreCase));

        // 3. 即使终局前规则上仍挂着旧日期，终局落榜也强制使用今日 UTC+8 日期键
        run.CustomRules.DailyChallengeDate = "2024-01-01";
        run.Victories = 4;
        var abandonOut = engine.Handle(new AbandonRunCommand());
        Assert.Null(abandonOut.Error);

        var sub = Assert.Single(sink.Submissions);
        Assert.Equal("daily", sub.ModeKey);
        Assert.Equal(todayKey, sub.SeasonOrDateKey);
    }

    [Fact]
    public void Fix3B_PresetStartingItemsOverflow_WritesChineseToastToPendingStartToastZh()
    {
        var largeItem = Pool.Value.AllItems.First(c =>
            Pool.Value.IsPlayerSpawnable(c) &&
            string.Equals(c.Size, "Large", StringComparison.OrdinalIgnoreCase) &&
            Repo.Value.GetCard(c.Id) != null);

        // Day 1 手牌 4 格（仅容 1 件 3 格大件）+ 背包 10 格（仅容 3 件 3 格大件）= 最多放 4 件大件；配 6 件必然溢出 2 件
        var rules = new CustomRunRuleSet
        {
            StartingItems = Enumerable.Range(0, 6)
                .Select(_ => new PresetCardSpec { TemplateId = largeItem.Id, Tier = "Bronze" })
                .ToList(),
        };

        var (run, engine) = CreateRunAndEngine(EHero.Vanessa, rules, seed: 83002);
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);

        int placedCount = run.Cards.Values.Count(c =>
            c.Owner == ECombatantId.Player &&
            c.Type == ECardType.Item &&
            string.Equals(RunState.ResolveCoreTemplateId(c), largeItem.Id, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(4, placedCount);
        Assert.All(run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item),
            c => Assert.NotNull(c.Socket));

        Assert.False(string.IsNullOrWhiteSpace(run.PendingStartToastZh));
        Assert.Contains("槽位已满", run.PendingStartToastZh!);
        Assert.Contains("2 件预设物品", run.PendingStartToastZh!);
    }

    [Fact]
    public void Fix4_BloodMarket_FreeFirstShopReroll_DoesNotDeductHp_SecondRerollDeductsHp()
    {
        var rules = CustomRunRuleSet.CreatePreset(EGameModePreset.PureOfficial, ESpecialModeId.BossRush);
        rules.MutatorIds = new List<string> { MutatorCatalog.BloodMarket };

        var (run, engine) = CreateRunAndEngine(EHero.Vanessa, rules, seed: 84001);
        Assert.Null(engine.StartRun().Error);

        run.Hour = 1;
        run.StartSelectionDone = true;
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 1000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 1000);

        string merchantId = FindAnyMerchantEncounterId();
        var shopField = typeof(RunEngine).GetField("_shop", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(shopField);
        var shop = (ShopEngine)shopField!.GetValue(engine)!;

        // 进入 BossRush Hour 1 商店（同时启用血色黑市）：应保留免费首刷标记
        shop.DealEncounterShelf(merchantId, isReroll: false);
        Assert.True(run.FreeFirstShopRerollPending);
        Assert.Equal(0u, run.RerollCost);

        // 1. 第 1 次刷新命中免费首刷：严禁扣血、严禁扣金
        var firstReroll = engine.Handle(new RerollCommand());
        Assert.Null(firstReroll.Error);
        Assert.Equal(1000, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
        Assert.False(run.FreeFirstShopRerollPending);
        Assert.Equal(0u, run.RerollCost);

        // 2. 第 2 次刷新恢复血色黑市扣血逻辑：扣除 5% 最大生命（1000 -> 950）
        var secondReroll = engine.Handle(new RerollCommand());
        Assert.Null(secondReroll.Error);
        Assert.Equal(950, run.PlayerAttributes[EPlayerAttributeType.HealthMax]);
    }

    [Fact]
    public void Fix5_GoldenStart_WithAllEnchantedAndSSeedCode_EnchantsItemsAndFollowsMasterSeedDeterministically()
    {
        const string sSeedCode = "S3KZ9QW1";
        Assert.True(DailyChallengeSeedGenerator.TryParseSeedText(sSeedCode, out int expectedMaster, out _));

        CustomRunRuleSet MakeRules() => new()
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            CustomSeedText = sSeedCode,
            FixedRunSeed = null, // 明确验证无整数 FixedRunSeed 时仍完全遵循 8 位 S 种子码派生的 _run.MasterSeed
            MutatorIds = new List<string> { MutatorCatalog.GoldenStart, MutatorCatalog.AllEnchanted },
        };

        // 两局故意传入截然不同的初始 RngSeed，验证 golden_start 不再退化读 _rng
        var (runA, engineA) = CreateRunAndEngine(EHero.Vanessa, MakeRules(), seed: 11111);
        var (runB, engineB) = CreateRunAndEngine(EHero.Vanessa, MakeRules(), seed: 99999);

        Assert.Null(engineA.StartRun().Error);
        Assert.Null(engineB.StartRun().Error);

        Assert.Equal(expectedMaster, runA.MasterSeed);
        Assert.Equal(expectedMaster, runB.MasterSeed);
        Assert.True(runA.IsCustomSeededRun);
        Assert.True(runB.IsCustomSeededRun);

        var itemsA = runA.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            .OrderBy(c => RunState.ResolveCoreTemplateId(c), StringComparer.OrdinalIgnoreCase)
            .ToList();
        var itemsB = runB.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            .OrderBy(c => RunState.ResolveCoreTemplateId(c), StringComparer.OrdinalIgnoreCase)
            .ToList();
        var skillsA = runA.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .ToList();
        var skillsB = runB.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .ToList();

        Assert.Equal(2, itemsA.Count);
        Assert.Equal(2, itemsB.Count);
        Assert.Single(skillsA);
        Assert.Single(skillsB);

        // 联动 all_enchanted：每件支持附魔的全金开局物品必须附带模板合法附魔
        foreach (var item in itemsA)
        {
            var tpl = Repo.Value.GetCard(RunState.ResolveCoreTemplateId(item));
            Assert.NotNull(tpl);
            if (tpl!.Enchantments is { Count: > 0 } supported)
            {
                Assert.True(item.Enchantment.HasValue, $"golden_start + all_enchanted 物品 {tpl.Id} 必须附带合法随机附魔");
                Assert.True(supported.ContainsKey(item.Enchantment!.Value.ToString()),
                    $"附魔 {item.Enchantment} 必须存在于模板 {tpl.Id} 合法附魔集中");
            }
        }

        // S 种子码确定性：不同 RngSeed 下产出的 2 件物品、附魔与 1 个技能 100% 一致
        Assert.Equal(
            itemsA.Select(c => (RunState.ResolveCoreTemplateId(c), c.Enchantment)).ToList(),
            itemsB.Select(c => (RunState.ResolveCoreTemplateId(c), c.Enchantment)).ToList());
        Assert.Equal(
            RunState.ResolveCoreTemplateId(skillsA[0]),
            RunState.ResolveCoreTemplateId(skillsB[0]));
    }

    [Fact]
    public void Fix6_RerollPreservesMaxSelectionsAndBaseCost_ReplaceShelfResetsCount_AndSinglePageLootBlocksReroll()
    {
        var (run, engine) = CreateRunAndEngine(EHero.Vanessa, seed: 86001);
        Assert.Null(engine.StartRun().Error);
        run.StartSelectionDone = true;

        var shopField = typeof(RunEngine).GetField("_shop", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(shopField);
        var shop = (ShopEngine)shopField!.GetValue(engine)!;

        // 6A：ShopEngine.DealEncounterShelf(isReroll: true) 必须保活非空 CurrentMaxSelections 与 BaseRerollCost
        string merchantId = FindAnyMerchantEncounterId();
        shop.DealEncounterShelf(merchantId, isReroll: false);
        run.CurrentMaxSelections = 2;
        run.BaseRerollCost = 5u;

        shop.DealEncounterShelf(merchantId, isReroll: true);
        Assert.Equal(2, shop.CurrentMaxSelections);
        Assert.Equal(2, run.CurrentMaxSelections);
        Assert.Equal(5u, run.BaseRerollCost);

        // 6B：TActionGameDealCards 替换货架必须重置 SelectionsMadeInCurrentContext = 0 且保活最大选卡上限
        var sampleItemTpl = Repo.Value.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _));
        run.State = ERunState.Encounter;
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = true,
            SelectionIsFree = true,
            CanExit = true,
        };
        run.CurrentMaxSelections = 2;
        run.SelectionsMadeInCurrentContext = 2;

        var batchReplaceNoRules = new OutOfCombatBatchResult();
        batchReplaceNoRules.DealtSelectionPayloads.Add(new DealtCardsPayload(
            Cards: new List<CardInstance> { new(sampleItemTpl, CardTier.Bronze, null, "rep_itm_1") },
            SpawnMode: "Replace",
            SelectionContextRules: null));

        var consumeMethod = typeof(RunEngine).GetMethod(
            "ConsumeOutOfCombatBatchRequests",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(consumeMethod);
        consumeMethod!.Invoke(engine, new object[] { batchReplaceNoRules, new List<IGameSimEvent>() });

        Assert.Equal(0, run.SelectionsMadeInCurrentContext);
        Assert.Equal(2, run.CurrentMaxSelections);
        Assert.Single(run.SelectionSet);

        // 携带显式单选 SelectionContextRules 替换货架时，同样重置已选计数并生效新上限 1
        run.SelectionsMadeInCurrentContext = 1;
        var batchReplaceSingleRule = new OutOfCombatBatchResult();
        batchReplaceSingleRule.DealtSelectionPayloads.Add(new DealtCardsPayload(
            Cards: new List<CardInstance> { new(sampleItemTpl, CardTier.Silver, null, "rep_itm_2") },
            SpawnMode: "Replace",
            SelectionContextRules: new SelectionRulesData
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = true,
            }));
        consumeMethod.Invoke(engine, new object[] { batchReplaceSingleRule, new List<IGameSimEvent>() });

        Assert.Equal(0, run.SelectionsMadeInCurrentContext);
        Assert.Equal(1, run.CurrentMaxSelections);

        // 6C：单页野怪战利品（Pages.Count == 1）即便 MonsterLootChooseOne = true 也禁止进入翻页分支
        run.State = ERunState.Loot;
        run.CustomRules.MonsterLootChooseOne = true;
        run.MonsterLootPages.Clear();
        run.MonsterLootPages.Add(new List<RunState.MonsterLootPageItemState>
        {
            new(sampleItemTpl.Id, "Bronze", null, 1),
        });
        run.MonsterLootPageIndex = 0;
        shop.RestoreMonsterLootPagesFromRun();

        var singlePageReroll = engine.Handle(new RerollCommand());
        Assert.NotNull(singlePageReroll.Error);
        Assert.Contains("不支持刷新商店", singlePageReroll.Error!.Message ?? "");
    }

    [Fact]
    public void Fix7_GhostPoolB2_Day16Plus_AcceptsDay13PlusUnbounded_AndValidatesHpByGhostOwnDay()
    {
        // 1. 静态天数合法性矩阵验证
        Assert.True(RunEngine.IsGhostDayValidForRunDay(10, 10, ESpecialModeId.Standard));
        Assert.False(RunEngine.IsGhostDayValidForRunDay(10, 13, ESpecialModeId.Standard));
        Assert.True(RunEngine.IsGhostDayValidForRunDay(15, 15, ESpecialModeId.Standard));
        Assert.False(RunEngine.IsGhostDayValidForRunDay(15, 14, ESpecialModeId.Standard));
        Assert.False(RunEngine.IsGhostDayValidForRunDay(15, 16, ESpecialModeId.Standard));

        // 非无尽 Day 16+ 接受全部 Day >= 13（不设 15 天上限），拒绝 Day <= 12
        foreach (int runDay in new[] { 16, 17, 22 })
        {
            Assert.False(RunEngine.IsGhostDayValidForRunDay(runDay, 12, ESpecialModeId.Standard));
            foreach (int ghostDay in new[] { 13, 14, 15, 16, 18, 25 })
            {
                Assert.True(RunEngine.IsGhostDayValidForRunDay(runDay, ghostDay, ESpecialModeId.Standard));
            }
        }

        // 无尽爬塔仍要求严格匹配当层（BuildScaledEndlessGhost 输出 Day == runDay）
        Assert.True(RunEngine.IsGhostDayValidForRunDay(16, 16, ESpecialModeId.EndlessTower));
        Assert.False(RunEngine.IsGhostDayValidForRunDay(16, 13, ESpecialModeId.EndlessTower));
        Assert.False(RunEngine.IsGhostDayValidForRunDay(16, 18, ESpecialModeId.EndlessTower));

        // 血量按镜像自身天数校验：Day 18 的 90,000 HP 合法（超 Day 15 上限 80,000 但在 Day 18 上限 95,000 内）
        Assert.False(Persistence.IsSaneGhostForDay(15, 90000));
        Assert.True(Persistence.IsSaneGhostForDay(18, 90000));
        Assert.True(Persistence.IsSaneGhostForDay(13, 3100));

        // 2. 端到端验证：标准局 Day 16 Hour 6 锁定 Day 13(HP=3100) 与 Day 18(HP=90000) 镜像，预览与进战均不重抽换人
        var weaponTpl = Pool.Value.AllItems.First(c =>
            Pool.Value.IsPlayerSpawnable(c) &&
            Guid.TryParse(c.Id, out _) &&
            Repo.Value.GetCard(c.Id) != null);
        Guid pvpGuid = Guid.Parse(ShopEngine.Hour6PvpCardId);

        foreach (var (ghostDay, ghostHp, boardId, ghostHero) in new[]
        {
            (13, 3100, "b2_locked_day13_3100", "Dooley"),
            (18, 90000, "b2_locked_day18_90000", "Pygmalien"),
        })
        {
            var lockedGhost = new PvpGhostPool.GhostBoard
            {
                BoardId = boardId,
                Day = ghostDay,
                Hero = ghostHero,
                Level = ghostDay,
                HealthMax = ghostHp,
                Prestige = 10,
                Wins = 8,
                Losses = 2,
                UnlockedSlotsMask = 0b11_1111_1111,
                IsCustomRule = false,
                PoolPartition = PvpGhostPool.StandardPartition,
                Items = new List<PvpGhostPool.GhostItem>
                {
                    new() { Slot = 0, Width = 1, TemplateId = weaponTpl.Id, Tier = "Gold" },
                },
            };

            var run = new RunState
            {
                RunId = $"fw_b2_d{ghostDay}_" + Guid.NewGuid().ToString("N")[..6],
                GameModeId = Pool.Value.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                AccountId = "acc_b2_test",
                Username = "B2Tester",
                Day = 16,
                Hour = (uint)Mode.Value.HoursInADay,
                State = ERunState.Choice,
                StartSelectionDone = true,
                UnlockedSlots = 0b11_1111_1111,
                RngSeed = 87000 + ghostDay,
                CustomRules = CustomRunRuleSet.CreatePreset(EGameModePreset.PureOfficial, ESpecialModeId.Standard),
                PendingPvpGhost = lockedGhost,
            };
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 5000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 5000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 10);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 16);

            var playerItem = new CardInstance(Repo.Value.GetCard(weaponTpl.Id)!, CardTier.Gold, null, "itm_p_01");
            run.HandGrid.TryAddAuto(playerItem);
            var playerEntry = new RunState.CardEntry
            {
                InstanceId = "itm_p_01",
                TemplateId = Guid.Parse(weaponTpl.Id),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(weaponTpl.Size),
                Tier = ETier.Gold,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = (EContainerSocketId)Math.Max(0, playerItem.StartSlot),
            };
            playerEntry.BindAlignedCoreCard(playerItem);
            run.Cards[playerEntry.InstanceId] = playerEntry;

            run.Cards["pvp_opt_d16"] = new RunState.CardEntry
            {
                InstanceId = "pvp_opt_d16",
                TemplateId = pvpGuid,
                Type = ECardType.PvpEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
            };
            run.SelectionSet.Add("pvp_opt_d16");

            // 构造 RunEngine 会执行 Hour 6 预览校验（EnsurePendingHour6PvpOpponentLocked）：必须保留原锁定镜像
            var engine = new RunEngine(run, Pool.Value, Monsters.Value, LevelUps.Value, Mode.Value, Repo.Value, new PvpGhostPool());
            Assert.NotNull(run.PendingPvpGhost);
            Assert.Equal(boardId, run.PendingPvpGhost!.BoardId);
            Assert.Equal(PvpGhostPool.ParseHero(ghostHero), run.CurrentPvpOpponent?.Hero);

            // 点击开打 PvP：战斗 Spawn 阶段必须消费完全同一锁定镜像（三段式结算后 PendingPvpGhost 按设计清场，从 CombatSpawnSim 验证实际参战对手）
            var battleOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId("pvp_opt_d16") });
            Assert.Null(battleOut.Error);
            Assert.NotNull(battleOut.Combat);
            Assert.NotNull(battleOut.CombatSpawnSim);
            var spawnPvp = battleOut.CombatSpawnSim!.CurrentState?.PvpOpponent;
            Assert.NotNull(spawnPvp);
            Assert.Equal(PvpGhostPool.ParseHero(ghostHero), spawnPvp!.Hero);
            Assert.Contains(boardId, spawnPvp.PlayerLoadout?.accountId ?? "", StringComparison.Ordinal);
            Assert.Contains(PvpGhostPool.ParseHero(ghostHero).ToString(), run.RecentPvpOpponentHeroes);
        }
    }
}
