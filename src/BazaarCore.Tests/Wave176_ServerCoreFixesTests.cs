using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 17.6 服务端与核心综合红→绿回归测试：
/// - BUG-N01：开局/保底奇遇切换禁误挂尾部 tailSync、Join the Cult（Dooley/非Dooley）+ Hidden Lake + Chef Brolin + Gumball Machine 拆包去别名双计与旧步先 Dispose；
/// - BUG-N02：本地排位放行非作弊 Custom 与官方奇遇、无尽 10 胜即时幂等落库（后续放弃不清零/不重算）、PostRunBootstrap 补 playerRank 与 RankDto.RankPoints；
/// - BUG-N03：RunEngine 幽灵校验补传 isEndless、BuildEmergencyFallbackGhost 复用 PvpGhostPool 动态强兜底；
/// - BUG-N04：折叠空间（hex_p_pocket_fold）反拖互换进 Stash / 读档 / 纯 Stash 换位全盘幂等解折叠且不误清合法 Tiny 附魔；
/// - 官方奇遇审计（#31）：按原版起始天 0 耗时保底调度、地下反抗军 8 英雄可交付包裹、11 个标准 1 小时遭遇子步防白嫖（同时保住 Thieves Guild 0 耗时）及 Mystery Box/Form 规则校准。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave176_ServerCoreFixesTests
{
    private const string TheCultEncounterId = "bf1594cc-7f65-4236-b95f-ed2f521739de";
    private const string JoinTheCultNonDooleyStepId = "982b01a0-6f45-43bf-add2-4f963fc92e00";
    private const string JoinTheCultDooleyStepId = "0fc780eb-081d-46a4-a4b1-82e40d26d1a9";
    private const string WalkAwayStepId = "14a9f46a-1e5b-40ab-acbd-a149f0785712";

    private const string HiddenLakeEncounterId = "0f34d701-1529-4dac-aa46-35d97d5a57a1";
    private const string EmbraceTheBeastStepId = "b4a51feb-dbea-4300-a409-3e41001b2061";
    private const string FightTheBeastStepId = "8a452702-604e-4e26-941e-619ba6396c36";

    private const string ChefBrolinEncounterId = "4b9c8dd5-fa9c-47a1-bd26-3f043faa5e2a";
    private const string AddCoolerStepId = "90f42a83-a3db-47dc-a8b0-6f62bffa62d5";
    private const string AddStoveStepId = "b8252f75-a642-4db9-9c8a-2870bf77ae47";

    private const string GumballMachineEncounterId = "af395a8a-f327-4ebf-96a3-58f6016976b7";
    private const string GetAGumball10StepId = "2bdbc51e-2632-428e-800c-159c5a75ae79";

    private const string TinyFurryMonsterEncounterId = "54b6cf27-ab0f-4a57-bb0a-83c08de10d5a";
    private const string PetItStepId = "668a64e9-48d9-4ea2-ae9c-9526ab131ea7";
    private const string AuroraDomeEncounterId = "7495fc68-4444-4fef-96f0-000000000000";
    private const string ExpandAuroraDomeStepId = "749fcc70-6a37-4fb9-a7de-312764ade5ea";
    private const string ThievesGuildEncounterId = "e792b6a6-2f85-4190-8e3c-002d2736d03d";

    private const string TreasureMapItemId = "d54ad2ca-c2bc-496d-9c59-852a1a831ec5";
    private const string ClosedSignItemId = "a21b1e80-c633-487b-9292-7552519198c8";

    private const string AeroPackageSmallId = "419fe627-2d31-422c-848a-b944cf51e73a";
    private const string AeroPackageMediumId = "19f99c8c-0984-4024-a350-43665eff2380";

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? rules = null,
        int seed = 20261760,
        EPlayMode playMode = EPlayMode.Unranked,
        AccountStore? accounts = null,
        Persistence? db = null,
        string? accountId = null,
        string? username = null,
        PvpGhostPool? ghosts = null)
    {
        var run = new RunState
        {
            RunId = "w176_" + Guid.NewGuid().ToString("N")[..10],
            AccountId = accountId ?? string.Empty,
            Username = username ?? string.Empty,
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = playMode,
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
            ghosts ?? new PvpGhostPool(),
            archetypeIndex: Fx.ArchetypeIndex,
            accounts: accounts,
            db: db);
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        return (run, engine);
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string encTemplateId, uint day = 6, uint hour = 1)
    {
        var tpl = Fx.Pool.Get(encTemplateId);
        Assert.NotNull(tpl);
        run.StartSelectionDone = true;
        run.Day = day;
        run.Hour = hour;
        run.State = ERunState.Choice;
        run.CurrentEncounterId = null;
        run.ParentEncounterTemplateId = null;
        run.ActiveEncounterCardInstanceId = null;
        run.SelectionSet.Clear();
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
        var cand = shop.CreateEncounterCandidate(tpl!, ECardType.EventEncounter, "enc");
        run.Cards[cand.InstanceId] = cand;
        run.SelectionSet.Add(cand.InstanceId);
        return cand;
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
        string instId = "itm_" + Guid.NewGuid().ToString("N")[..10];
        var core = new CardInstance(coreTpl!, ShopEngine.ToCoreTier(tier), enchantment, instId);
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = section == EInventorySection.Stash ? (ushort)1023 : run.UnlockedSlots;
        Assert.True(grid.TryPlaceOrShift(core, startSlot), $"测试前置摆放 {coreTpl!.InternalName} @ {section}:{startSlot} 失败");

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(coreTpl.Id),
            Type = ECardType.Item,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)startSlot,
            Tier = tier,
            Size = ShopEngine.ParseSize(core.EffectiveSize.ToString()),
            Enchantment = !string.IsNullOrWhiteSpace(enchantment) && Enum.TryParse<EEnchantmentType>(enchantment, true, out var en) ? en : null,
            State = ECardState.Alive,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        if (core.IsTiny)
            entry.Attributes[ECardAttributeType.Tiny] = 1;
        run.Cards[instId] = entry;
        return entry;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 1. BUG-N01：开局串联切遭遇禁误挂破坏性 tailSync；4 类 hasStepSpawn&&hasStepDeal 孪生体去别名双计与旧步先 Dispose
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "BUG-N01a: 开局串联切入下一活动时已含 StateTransitioned+CardDealt，严禁误挂尾部 tailSync 撞毁 SpawnCards")]
    public void BugN01_ChainedOpeningEventTransition_NoSpuriousTailSync_AndStrictDisposeOrder()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.Standard,
            StartingOfficialEventIds =
            [
                OfficialStartingEventCatalog.BjornGiftExchangeId,
                OfficialStartingEventCatalog.WishingFountainId,
            ],
        };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261761);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(OfficialStartingEventCatalog.BjornGiftExchangeId, run.ActiveOpeningEventId);
        Assert.NotEmpty(run.SelectionSet);

        string firstSelId = run.SelectionSet[0];
        var firstCard = run.Cards[firstSelId];
        var stateBefore = run.State;
        INetCommand pickCmd = firstCard.Type switch
        {
            ECardType.Item => new SelectItemCommand { InstanceId = new InstanceId(firstSelId), Section = EInventorySection.Hand },
            ECardType.Skill => new SelectSkillCommand { InstanceId = new InstanceId(firstSelId) },
            _ => new SelectEncounterCommand { InstanceId = new InstanceId(firstSelId) },
        };

        var transOut = engine.Handle(pickCmd);
        Assert.Null(transOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(OfficialStartingEventCatalog.WishingFountainId, run.ActiveOpeningEventId);
        Assert.NotEmpty(run.SelectionSet);

        // 红→绿核心断言：已完整发射 StateTransitioned(Encounter, WishingFountain) + CardDealt 时，不得误挂破坏性尾部 GameStateSync
        Assert.False(transOut.AppendStateSyncAtTail,
            "开局串联奇遇切换已完整发射 StateTransitioned + CardDealt，严禁无条件挂 AppendStateSyncAtTail=true 与客户端在途 SpawnCards 撞车");

        var reply = GameServerEndpoints.BuildCommandReply(
            pickCmd, run, transOut, stateBefore, isOwnedSelectMove: false, isFirstAfterReestablish: false,
            out _, out _);
        var agg = Assert.IsType<NetMessageAggregate>(reply);
        Assert.DoesNotContain(agg.Messages, m => m is NetMessageGameStateSync);
    }

    [Theory(DisplayName = "BUG-N01b: Join the Cult(双变体) + Hidden Lake(双步) + Chef Brolin(双步) + Gumball Machine 拆包无别名双计且旧步先于 Spawn 销毁")]
    [InlineData(EHero.Vanessa, TheCultEncounterId, JoinTheCultNonDooleyStepId, 6, 30, "TheCult_Vanessa")]
    [InlineData(EHero.Dooley, TheCultEncounterId, JoinTheCultDooleyStepId, 6, 30, "TheCult_Dooley")]
    [InlineData(EHero.Karnok, HiddenLakeEncounterId, EmbraceTheBeastStepId, 7, 30, "HiddenLake_Embrace")]
    [InlineData(EHero.Karnok, HiddenLakeEncounterId, FightTheBeastStepId, 7, 30, "HiddenLake_Fight")]
    [InlineData(EHero.Jules, ChefBrolinEncounterId, AddCoolerStepId, 4, 30, "ChefBrolin_Cooler")]
    [InlineData(EHero.Jules, ChefBrolinEncounterId, AddStoveStepId, 4, 30, "ChefBrolin_Stove")]
    [InlineData(EHero.Vanessa, GumballMachineEncounterId, GetAGumball10StepId, 4, 30, "GumballMachine_Get1")]
    public void BugN01_AllStepSpawnAndDealTwins_SplitPacketsNoAliasDoubleCount_AndOldStepsDisposedBeforeSpawn(
        EHero hero,
        string encounterId,
        string targetStepTemplateId,
        int day,
        int gold,
        string label)
    {
        var (run, engine) = CreateStartedRun(hero, seed: 20261762);
        run.UnlockedSlots = 1023;
        run.HandGrid.UnlockedMask = 1023;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, Math.Max(3, day));
        // 给 The Cult 放 1 件普通小物品以便真实走完毁物换金 + 发新卡 + 赐技
        var cheapItem = Fx.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Small
            && c.DefaultTier == CardTier.Bronze
            && Guid.TryParse(c.Id, out _));
        AddOwnedItem(run, cheapItem.Id, ETier.Bronze, EInventorySection.Hand, startSlot: 0);

        var encCand = InjectChoiceEncounter(run, encounterId, day: (uint)day, hour: 1);
        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encCand.InstanceId) });
        Assert.Null(enterOut.Error);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.NotEmpty(run.SelectionSet);

        var oldShelfStepIds = run.SelectionSet.ToList();
        string? targetStepInstId = oldShelfStepIds.FirstOrDefault(id =>
            run.Cards.TryGetValue(id, out var ce)
            && string.Equals(RunState.ResolveCoreTemplateId(ce), targetStepTemplateId, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrEmpty(targetStepInstId),
            $"{label}: 进入遭遇 {encounterId} 后未刷出目标步骤 {targetStepTemplateId}");

        var stateBefore = run.State;
        var selectStepCmd = new SelectEncounterCommand { InstanceId = new InstanceId(targetStepInstId!) };
        var stepOut = engine.Handle(selectStepCmd);
        Assert.Null(stepOut.Error);

        // 1. 必须正确拆包为 PreSplitGameSim + 独立 SecondaryGameSimEvents（严禁与 o.Events 共享同一列表引用导致统计双倍）
        Assert.NotNull(stepOut.PreSplitGameSim);
        Assert.NotNull(stepOut.SecondaryGameSimEvents);
        Assert.NotEmpty(stepOut.SecondaryGameSimEvents!);
        Assert.False(ReferenceEquals(stepOut.SecondaryGameSimEvents, stepOut.Events),
            $"{label}: SecondaryGameSimEvents 不得与 Outcome.Events 共享同一列表引用（否则 WireProtocolReconciler 统计事件数翻倍）");
        Assert.Empty(stepOut.Events);

        // 2. 包 1（PreSplitGameSim）：必须销毁全部旧货架步骤卡，且旧步骤 CardDisposed 严格排在 CardSpawned/PlayerSkillEquipped 之前，且不含 CardDealt
        var preEvents = stepOut.PreSplitGameSim!.Events;
        Assert.DoesNotContain(preEvents, e => e is GameSimEventCardDealt);
        Assert.Contains(preEvents, e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);

        int firstSpawnIdx = preEvents.FindIndex(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
        Assert.True(firstSpawnIdx >= 0);
        foreach (string oldStepId in oldShelfStepIds)
        {
            int disposeIdx = preEvents.FindIndex(e =>
                e is GameSimEventCardDisposed d && string.Equals(d.InstanceId, oldStepId, StringComparison.Ordinal));
            Assert.True(disposeIdx >= 0, $"{label}: PreSplitGameSim 遗漏旧步骤 {oldStepId} 的 CardDisposed");
            Assert.True(disposeIdx < firstSpawnIdx,
                $"{label}: 旧步骤 {oldStepId} 的 CardDisposed({disposeIdx}) 必须严格早于 CardSpawned/PlayerSkillEquipped({firstSpawnIdx})");
            Assert.False(run.Cards.ContainsKey(oldStepId), $"{label}: 旧步骤 {oldStepId} 不得残留在 run.Cards");
            Assert.DoesNotContain(oldStepId, run.SelectionSet);
        }

        // 3. 包 2（SecondaryGameSimEvents）：仅含新货架 CardDealt（不含 CardSpawned/PlayerSkillEquipped）
        Assert.Contains(stepOut.SecondaryGameSimEvents!, e => e is GameSimEventCardDealt);
        Assert.DoesNotContain(stepOut.SecondaryGameSimEvents!, e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);

        // 4. BuildCommandReply 打包后不附带冲突的尾部 GameStateSync
        Assert.False(stepOut.AppendStateSyncAtTail, $"{label}: 不应误挂 AppendStateSyncAtTail");
        var reply = GameServerEndpoints.BuildCommandReply(
            selectStepCmd, run, stepOut, stateBefore, isOwnedSelectMove: false, isFirstAfterReestablish: false,
            out _, out _);
        var agg = Assert.IsType<NetMessageAggregate>(reply);
        Assert.DoesNotContain(agg.Messages, m => m is NetMessageGameStateSync);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 2. BUG-N02：排位胜利不加星（Custom 非作弊放行 + 无尽 10 胜即时幂等落库 + PostRunBootstrap playerRank / RankDto.RankPoints）
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "BUG-N02: 非作弊 Custom 排位允许加星 + 无尽 10 胜即时落库后续放弃不丢星 + PostRunBootstrap 含 playerRank.RankPoints")]
    public void BugN02_LocalRank_NonCheatCustom_EndlessTenWinIdempotent_AndPostRunBootstrapRankPoints()
    {
        // 1. 非作弊 Custom 预设（如多搭档/官方奇遇/微调无尽上限）必须通过 IsEligibleForLocalRank，作弊数值仍严拦
        var customNonCheat = new CustomRunRuleSet
        {
            PresetId = EGameModePreset.Custom,
            SpecialModeId = ESpecialModeId.Standard,
            AllowMultiplePartnerPortals = true,
        };
        Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_custom_ok", CustomRules = customNonCheat }, isConceded: false),
            "非作弊 Custom 规则不应被一刀切拒算本地段位星");

        var customOfficialEvent = new CustomRunRuleSet
        {
            PresetId = EGameModePreset.Custom,
            SpecialModeId = ESpecialModeId.Standard,
            StartingOfficialEventIds = [OfficialStartingEventCatalog.PartnerPortalId],
        };
        Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_custom_ev_ok", CustomRules = customOfficialEvent }, isConceded: false),
            "携带官方活动且数值未作弊的对局应计入本地娱乐段位星");

        var enhancedWithEndlessCap = PresetCatalog.Create(EGameModePreset.EnhancedFun, ESpecialModeId.EndlessTower);
        enhancedWithEndlessCap.EndlessMaxDay = 30;
        enhancedWithEndlessCap = enhancedWithEndlessCap.CloneNormalized();
        enhancedWithEndlessCap.PresetId = enhancedWithEndlessCap.ResolveEffectivePresetId();
        Assert.Equal(EGameModePreset.Custom, enhancedWithEndlessCap.PresetId);
        Assert.True(RunEngine.IsEligibleForLocalRank(new RunState { RunId = "r_enh_custom", CustomRules = enhancedWithEndlessCap }, isConceded: false),
            "爽玩增强微调无尽上限后自动归 Custom，数值未越界仍应计星");

        // 反作弊防线严守
        Assert.False(RunEngine.IsEligibleForLocalRank(new RunState
        {
            RunId = "r_custom_cheat_gold",
            CustomRules = new CustomRunRuleSet { PresetId = EGameModePreset.Custom, StartingGold = 999 },
        }, isConceded: false));
        Assert.False(RunEngine.IsEligibleForLocalRank(new RunState
        {
            RunId = "r_custom_cheat_enemy",
            CustomRules = new CustomRunRuleSet { PresetId = EGameModePreset.Custom, EnemyStatMultiplier = 0.5 },
        }, isConceded: false));
        Assert.False(RunEngine.IsEligibleForLocalRank(new RunState
        {
            RunId = "r_custom_cheat_shop",
            CustomRules = new CustomRunRuleSet { PresetId = EGameModePreset.Custom, ShopPriceMultiplier = 0.5 },
        }, isConceded: false));

        // 2. 无尽模式首次达成 10 胜即按 RunId 幂等结算 +3★，后续 Day 15 主动放弃不丢星也不重复加星
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_w176_n02_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "bazaar.db");
        try
        {
            using var db = new Persistence(dbPath);
            using var accounts = new AccountStore(db);
            var sessions = new SessionStore();
            var acc = accounts.GetOrCreateByName("EndlessRankTester");

            var endlessRules = new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.Standard,
                IsEndless = true,
                EndlessMaxDay = 30,
            }.CloneNormalized();

            var (run, engine) = CreateStartedRun(
                hero: EHero.Vanessa,
                rules: endlessRules,
                seed: 20261763,
                playMode: EPlayMode.Ranked,
                accounts: accounts,
                db: db,
                accountId: acc.AccountId.ToString("D"),
                username: acc.Username);

            run.Day = 10;
            run.Hour = 6;
            run.Victories = 10;

            var tryEndMethod = typeof(RunEngine).GetMethod("TryEndRunToEventsCore", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(tryEndMethod);
            var evList = new List<IGameSimEvent>();
            bool endedAt10 = (bool)tryEndMethod!.Invoke(engine, [evList, true, false, true])!;
            Assert.False(endedAt10, "无尽模式 10 胜不应强行终局");
            Assert.True(run.EndlessTenWinCelebrated);

            var snapAt10 = accounts.GetLocalRankSnapshot(acc);
            Assert.Equal(3, snapAt10.RankPoints);

            // 继续打到 Day 15 后主动放弃：此前 10 胜已落库的 +3★ 必须原样保留且不重复结算
            run.Day = 15;
            var abandonOut = engine.Handle(new AbandonRunCommand());
            Assert.Null(abandonOut.Error);
            var snapAfterAbandon = accounts.GetLocalRankSnapshot(acc);
            Assert.Equal(3, snapAfterAbandon.RankPoints);

            // 3. 验证 BuildRankDto 包含 RankPoints，且 BuildPostRunBootstrap 包含 playerRank.RankPoints
            var rankDto = TempoNetEndpoints.BuildRankDto(acc, accounts, seasonId: 2);
            using (var rankDoc = JsonDocument.Parse(JsonSerializer.Serialize(rankDto)))
            {
                Assert.True(rankDoc.RootElement.TryGetProperty("RankPoints", out var rpElem),
                    "RankDto 必须包含 RankPoints 字段");
                Assert.Equal(3, rpElem.GetInt32());
            }

            var buildPostRun = typeof(TempoNetEndpoints).GetMethod("BuildPostRunBootstrap", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.NotNull(buildPostRun);
            var postRunDto = buildPostRun!.Invoke(null, [acc, sessions, db, accounts, Fx.Repo, null, 2]);
            Assert.NotNull(postRunDto);
            using (var postDoc = JsonDocument.Parse(JsonSerializer.Serialize(postRunDto)))
            {
                Assert.True(postDoc.RootElement.TryGetProperty("playerRank", out var prElem) && prElem.ValueKind == JsonValueKind.Object,
                    "PostRunBootstrapResponseDto 必须包含 playerRank 字段以供战后回流更新星数缓存");
                Assert.True(prElem.TryGetProperty("RankPoints", out var prPoints));
                Assert.Equal(3, prPoints.GetInt32());
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 3. BUG-N03（RunEngine 段）：无尽幽灵天数校验透传 isEndless + BuildEmergencyFallbackGhost 强化
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "BUG-N03: 组合无尽 Day 16 严禁复用旧 Day 13 幽灵 + BuildEmergencyFallbackGhost 复用满编强化兜底")]
    public void BugN03_RunEngine_EndlessGhostDayValidation_AndEmergencyFallback()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            IsEndless = true,
        }.CloneNormalized();

        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261764);
        run.Day = 16;
        run.Hour = (uint)Fx.Mode.HoursInADay;
        run.State = ERunState.Choice;
        run.StartSelectionDone = true;

        // 预塞一个 Day 13 的合规旧幽灵（若漏传 isEndless: true，IsGhostDayValidForRunDay(16, 13, HextechAugments) 会误返回 true 导致复用了低层弱幽灵！）
        var validSmall = Fx.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Small
            && Fx.Pool.IsAssetValid(c.Id)
            && !PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(c, false, Fx.Pool.WhitelistEnabled ? Fx.Pool.ValidCardIds : null));

        run.PendingPvpGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "stale_d13_ghost",
            Day = 13,
            Hero = HeroNames.Vanessa,
            Level = 14,
            HealthMax = 4500,
            Prestige = 20,
            UnlockedSlotsMask = 1023,
            PoolPartition = "hextech+endless",
            IsCustomRule = true,
            Items =
            [
                new PvpGhostPool.GhostItem { Slot = 0, Width = 1, TemplateId = validSmall.Id, InternalName = validSmall.InternalName, Tier = "Diamond" },
            ],
        };

        var lockMethod = typeof(RunEngine).GetMethod("EnsurePendingHour6PvpOpponentLocked", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockMethod);
        lockMethod!.Invoke(engine, [new List<IGameSimEvent>()]);

        Assert.NotNull(run.PendingPvpGhost);
        Assert.Equal(16, run.PendingPvpGhost!.Day);
        Assert.NotEqual("stale_d13_ghost", run.PendingPvpGhost.BoardId);

        // 验证 BuildEmergencyFallbackGhost Day 13 无尽分区不再是 3 装 0 技能 4500 血
        var fallbackMethod = typeof(RunEngine).GetMethod("BuildEmergencyFallbackGhost", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(fallbackMethod);
        var emergency = (PvpGhostPool.GhostBoard)fallbackMethod!.Invoke(engine, [13, "hextech+endless", new Random(176)])!;
        Assert.Equal(13, emergency.Day);
        int totalWidth = emergency.Items.Sum(i => Math.Max(1, i.Width));
        Assert.InRange(totalWidth, 8, 10);
        Assert.True(emergency.Skills.Count >= 1, $"Day 13 无尽兜底幽灵必须具备基础战斗技能，实际={emergency.Skills.Count}");
        Assert.True(emergency.EffectiveSourceDay <= 10, $"Day 13 无尽兜底盘面 SourceDay 须为基准天(<=10)以解除 1.0x 相对缩放锁死，实际={emergency.EffectiveSourceDay}");
        var relScale = EndlessTowerScaler.ComputeRelativeScaling(emergency.EffectiveSourceDay, 13);
        Assert.True(relScale.HealthMultiplier > 1.5, $"Day 13 无尽相对血量倍率不应锁死 1.0x，实际={relScale.HealthMultiplier}");
        int effectiveHp = (int)Math.Round(emergency.HealthMax * relScale.HealthMultiplier);
        Assert.True(effectiveHp >= 6500, $"Day 13 无尽兜底战时有效血量必须显著高于旧 4500 脆皮，实际={effectiveHp}（base={emergency.HealthMax}, mult={relScale.HealthMultiplier}）");
    }

    // ════════════════════════════════════════════════════════════════════════
    // 4. BUG-N04：折叠空间（hex_p_pocket_fold）反拖挤进 Stash 立即展开 + 读档/纯背包换位幂等清理 + 不误清合法 Tiny 附魔
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "BUG-N04: 折叠空间反拖互换进 Stash 立即展开藏宝图、纯 Stash 换位/读档自愈残留、且绝不误清合法 Tiny 附魔")]
    public void BugN04_HextechPocketFold_SwapToStashUnfoldsTreasureMap_ReloadIdempotent_AndPreservesTinyEnchant()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
        }.CloneNormalized();
        var (run, engine) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261765);
        run.State = ERunState.Choice;
        run.IsInHextechSelection = false;
        run.PendingHextechStage = 0;
        run.StartSelectionDone = true;
        run.Day = 5;
        run.UnlockedSlots = 1023;
        run.HandGrid.UnlockedMask = 1023;
        run.StashGrid.UnlockedMask = 1023;
        run.ActiveHextechIds.Add("hex_p_pocket_fold");

        // 放 1 张合法 Tiny 附魔中卡（Closed Sign）在槽 0（占 1 格）、7 张小卡填满槽 1..7、中型藏宝图（Treasure Map）在最右槽 8（折叠后占 1 格，手牌 9/10，剩槽 9 共 1 空槽）
        var tinyEnchantedSign = AddOwnedItem(run, ClosedSignItemId, ETier.Gold, EInventorySection.Hand, startSlot: 0, enchantment: "Tiny");
        var smallTpl = Fx.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Small
            && Guid.TryParse(c.Id, out _));
        for (int s = 1; s <= 7; s++)
            AddOwnedItem(run, smallTpl.Id, ETier.Bronze, EInventorySection.Hand, startSlot: s);
        var treasureMap = AddOwnedItem(run, TreasureMapItemId, ETier.Gold, EInventorySection.Hand, startSlot: 8);

        // 先触发同步使藏宝图进入折叠态
        engine.SyncAfterExternalMutation();
        Assert.Equal(ECardSize.Small, treasureMap.Size);
        Assert.True(treasureMap.CoreCard.IsTiny);
        Assert.Equal(1, treasureMap.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));

        // 再在槽 9 塞 1 张小卡令手牌 10/10 满槽（但藏宝图仍为最右非 Small 中卡），背包槽 0 放 1 张小卡用于与槽 8 的藏宝图执行跨区互换
        AddOwnedItem(run, smallTpl.Id, ETier.Bronze, EInventorySection.Hand, startSlot: 9);
        var stashSmall = AddOwnedItem(run, smallTpl.Id, ETier.Bronze, EInventorySection.Stash, startSlot: 0);
        var stashSmall2 = AddOwnedItem(run, smallTpl.Id, ETier.Bronze, EInventorySection.Stash, startSlot: 5);

        // 1. 从 Stash 拖卡到 Hand 槽 8，将最右中卡「藏宝图」经 TryCrossSectionSwap 反向挤入 Stash！
        var swapOut = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(stashSmall.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_8],
        });
        Assert.Null(swapOut.Error);
        Assert.Equal(EInventorySection.Stash, treasureMap.Section);

        // 核心红→绿断言：藏宝图进入 Stash 后必须立即恢复为 Medium（非 Small）、无 Tiny 属性残留！
        Assert.Equal(ECardSize.Medium, treasureMap.Size);
        Assert.False(treasureMap.CoreCard.IsTiny, "被反向互换挤入背包的藏宝图绝不可残留折叠空间 Tiny 缩格态");
        Assert.False(treasureMap.Attributes.ContainsKey(ECardAttributeType.Tiny));
        Assert.True(run.HandGrid.ValidateInvariants(out string handErr1), $"HandGrid 不变量受损: {handErr1}");
        Assert.True(run.StashGrid.ValidateInvariants(out string stashErr1), $"StashGrid 不变量受损: {stashErr1}");

        // 合法非光环 Tiny 物品绝不被误剥离！
        Assert.Equal(ECardSize.Small, tinyEnchantedSign.Size);
        Assert.True(tinyEnchantedSign.CoreCard.IsTiny);
        Assert.True(tinyEnchantedSign.CoreCard.GetAttribute("Tiny") >= 1);
        Assert.False(tinyEnchantedSign.CoreCard.AuraAdd.ContainsKey("Tiny"));
        Assert.Equal(1, tinyEnchantedSign.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));

        // 2. 模拟读档丢失内存追踪（PocketFoldTinyTargetInstanceId == null）且 Stash 残留折叠态，执行纯 Stash 内部换位亦须幂等自愈清理！
        treasureMap.CoreCard.AuraAdd["Tiny"] = 1.0;
        treasureMap.Size = ECardSize.Small;
        treasureMap.Attributes[ECardAttributeType.Tiny] = 1;
        var pfProp = typeof(RunState).GetProperty("PocketFoldTinyTargetInstanceId", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        pfProp?.SetValue(run, null);

        var stashReorderOut = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(stashSmall2.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = [EContainerSocketId.Socket_7],
        });
        Assert.Null(stashReorderOut.Error);
        Assert.Equal(ECardSize.Medium, treasureMap.Size);
        Assert.False(treasureMap.CoreCard.IsTiny, "读档丢追踪后的纯 Stash 换位也必须全盘幂等清除背包残留折叠态");
        Assert.False(treasureMap.Attributes.ContainsKey(ECardAttributeType.Tiny));
        Assert.True(run.StashGrid.ValidateInvariants(out string stashErr2), $"StashGrid 不变量受损: {stashErr2}");
    }

    // ════════════════════════════════════════════════════════════════════════
    // 5. #31 官方奇遇审计：按天 0 耗时保底调度 + 地下反抗军 8 英雄包裹 + 11 项 1 小时遭遇防白嫖 + 规则表 2 处修正
    // ════════════════════════════════════════════════════════════════════════

    [Fact(DisplayName = "#31a: 7 项中后期官方奇遇改锁定原版起始天 0 耗时保底（Day 1 不抢跑、Day N 开日必刷且不消耗小时）")]
    public void OfficialEventsAudit_ScheduledTriggerDays_Day1CleanAndDay6CultZeroHourCost()
    {
        // 验证 7 项延期触发的官方奇遇均不在 Day 1 强塞，而是于 Day 1 正常进 Choice
        string[] delayedIds =
        [
            OfficialStartingEventCatalog.TravelAgentId,
            OfficialStartingEventCatalog.GrandOpeningId,
            OfficialStartingEventCatalog.StreetFestivalId,
            OfficialStartingEventCatalog.TheCultId,
            OfficialStartingEventCatalog.MysteriousPortalId,
            OfficialStartingEventCatalog.BazaarConId,
            OfficialStartingEventCatalog.MysteryBoxId,
        ];

        foreach (string evId in delayedIds)
        {
            var rules = new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.Standard,
                StartingOfficialEventIds = [evId],
            };
            var (run, _) = CreateStartedRun(EHero.Vanessa, rules, seed: 20261766);
            Assert.Equal(1u, run.Day);
            Assert.Equal(1u, run.Hour);
            Assert.Equal(ERunState.Choice, run.State);
            Assert.Null(run.ActiveOpeningEventId);
        }

        // 验证 The Cult（Day 6 保底）在跨入 Day 6 Hour 1 时 0 耗时弹出，且选择 Walk Away 后留在 Day 6 Hour 1 Choice！
        var cultRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.Standard,
            StartingOfficialEventIds = [OfficialStartingEventCatalog.TheCultId],
        };
        var (cultRun, cultEngine) = CreateStartedRun(EHero.Vanessa, cultRules, seed: 20261767);
        cultRun.Day = 5;
        cultRun.Hour = (uint)Fx.Mode.HoursInADay;
        var advMethod = typeof(RunEngine).GetMethod("AdvanceHourOrDayCore", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(advMethod);
        var day6Events = new List<IGameSimEvent>();
        advMethod!.Invoke(cultEngine, [day6Events, true, null]);

        Assert.Equal(6u, cultRun.Day);
        Assert.Equal(1u, cultRun.Hour);
        Assert.Equal(ERunState.Encounter, cultRun.State);
        Assert.Equal(TheCultEncounterId, cultRun.CurrentEncounterId, ignoreCase: true);
        Assert.Equal(OfficialStartingEventCatalog.TheCultId, cultRun.ActiveOpeningEventId);

        string? walkAwayId = cultRun.SelectionSet.FirstOrDefault(id =>
            cultRun.Cards.TryGetValue(id, out var ce)
            && string.Equals(RunState.ResolveCoreTemplateId(ce), WalkAwayStepId, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrEmpty(walkAwayId), "Day 6 保底神秘教派必须提供 Walk Away 离开选项");

        var leaveOut = cultEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(walkAwayId!) });
        Assert.Null(leaveOut.Error);
        Assert.Equal(6u, cultRun.Day);
        Assert.Equal(1u, cultRun.Hour);
        Assert.Equal(ERunState.Choice, cultRun.State);
        Assert.Null(cultRun.ActiveOpeningEventId);
    }

    [Fact(DisplayName = "#31b: 地下反抗军开局包裹按当前英雄可遇商人池发放（8 英雄均可交付，不再给非 Stelle 英雄发 Stelle 专属 Aero's Package）")]
    public void OfficialEventsAudit_UndergroundResistance_GrantsHeroDeliverablePackageForAll8Heroes()
    {
        EHero[] nonStelleHeroes = [EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Mak, EHero.Jules, EHero.Karnok];
        foreach (var hero in nonStelleHeroes)
        {
            var rules = new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.Standard,
                StartingOfficialEventIds = [OfficialStartingEventCatalog.UndergroundResistanceId],
            };
            var (run, _) = CreateStartedRun(hero, rules, seed: 20261768 + (int)hero);
            var pkgEntry = run.Cards.Values.FirstOrDefault(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
            Assert.NotNull(pkgEntry);
            string pkgTplId = RunState.ResolveCoreTemplateId(pkgEntry!);
            Assert.NotEqual(AeroPackageSmallId, pkgTplId, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual(AeroPackageMediumId, pkgTplId, StringComparer.OrdinalIgnoreCase);

            var pkgTpl = Fx.Repo.GetCard(pkgTplId);
            Assert.NotNull(pkgTpl);
            bool heroMatches = pkgTpl!.Heroes == null || pkgTpl.Heroes.Count == 0
                || pkgTpl.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase)
                || pkgTpl.Heroes.Contains(hero.ToString(), StringComparer.OrdinalIgnoreCase);
            Assert.True(heroMatches,
                $"英雄 {hero} 获得的地下反抗军包裹 {pkgTpl.InternalName} ({pkgTplId}) 归属 [{string.Join(",", pkgTpl.Heroes ?? [])}]，不可交付！");
        }
    }

    [Fact(DisplayName = "#31c: 标准局 11 个常规 1 小时遭遇（Tiny Furry Monster->Pet It / Aurora Dome->Expand）必须推进小时，且 Thieves Guild 保持 0 耗时")]
    public void OfficialEventsAudit_Regular1HourEncountersProgressHour_WhileThievesGuildStaysZeroHour()
    {
        // 1. Tiny Furry Monster -> Pet It（DB 子步 ProgHr=False，但根遭遇 ProgHr=True）必须从 Hour 1 推进至 Hour 2！
        {
            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261769);
            var enc = InjectChoiceEncounter(run, TinyFurryMonsterEncounterId, day: 2, hour: 1);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            string? petId = run.SelectionSet.FirstOrDefault(id =>
                run.Cards.TryGetValue(id, out var ce)
                && string.Equals(RunState.ResolveCoreTemplateId(ce), PetItStepId, StringComparison.OrdinalIgnoreCase));
            Assert.False(string.IsNullOrEmpty(petId));
            var petOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(petId!) });
            Assert.Null(petOut.Error);
            Assert.Equal(2u, run.Hour);
        }

        // 2. Aurora Dome -> Expand（DB 子步 ProgHr=False，但根遭遇 ProgHr=True）必须从 Hour 1 推进至 Hour 2！
        {
            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261770);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 30);
            var enc = InjectChoiceEncounter(run, AuroraDomeEncounterId, day: 8, hour: 1);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            string? expandId = run.SelectionSet.FirstOrDefault(id =>
                run.Cards.TryGetValue(id, out var ce)
                && string.Equals(RunState.ResolveCoreTemplateId(ce), ExpandAuroraDomeStepId, StringComparison.OrdinalIgnoreCase));
            Assert.False(string.IsNullOrEmpty(expandId));
            var expOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(expandId!) });
            Assert.Null(expOut.Error);
            Assert.Equal(2u, run.Hour);
        }

        // 3. Thieves Guild（根遭遇本身 ProgHr=False）退出必须保持 0 耗时（Hour 仍为 1）！
        {
            var (run, engine) = CreateStartedRun(EHero.Vanessa, seed: 20261771);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 30);
            var enc = InjectChoiceEncounter(run, ThievesGuildEncounterId, day: 4, hour: 1);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enc.InstanceId) }).Error);
            var exitOut = engine.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitOut.Error);
            Assert.Equal(1u, run.Hour);
        }
    }

    [Fact(DisplayName = "#31d: OfficialEncounterSchedule 校准 Mystery Box 归中槽 MiddleEvent、Form 起始天改 MinDay=8")]
    public void OfficialEventsAudit_ScheduleFixes_MysteryBoxMiddleEvent_AndFormMinDay8()
    {
        var mysteryBox = OfficialEncounterSchedule.RulesByKey["mysterybox"];
        Assert.Equal(EOfficialEncounterSlot.MiddleEvent, mysteryBox.Slot);

        var form = OfficialEncounterSchedule.RulesByKey["form"];
        Assert.Equal(8, form.MinDay);
        Assert.Equal(0.0, form.DailyOfferedPct[5], 6);
        Assert.Equal(0.0, form.DailyOfferedPct[6], 6);
    }
}
