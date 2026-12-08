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
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// Day 10 微缩世界（Tiny World Expedition）与蕉霸（食蕉首领 / Bananniboss）及全部嵌套子事件战斗回归套件：
///   1. 蕉霸 2 页战利品翻页（OnReroll）与多选自动续页严禁销毁顶栏 Boss 头像卡（ActiveEncounterCardInstanceId 保活）；
///   2. 击败蕉霸（+4 XP 触发升级）后在战利品拿取技能 `Eat You!`（7a4ecd53）切入 LevelUp 必须拆包隔离 PlayerSkillEquipped 与 CardDealt；
///   3. 蕉霸战中狂暴触发 `Eat You!` 禁用玩家卡牌后，CombatSim 末帧清理必须显式复位 ECardState.Disabled -> ECardState.Alive；
///   4. 败北退场 `You Awaken Later`（含部分伤害 XP 触发升级及拆包）必须销毁 Depleted Device、清 Custom_13、退出替换集且将 BoardOverridden(null,null) 与 StateTransitioned 同包送达；
///   5. 从 LevelUp 直接选入 EventEncounter / PedestalEncounter 时对称补发 InterruptStateExited(LevelUp, true)；
///   6. 触类旁通：Where am I? -> Barnacle Bigwig、Bounty Hunters -> Bounty Hunter Fight、Jungle Temple 陷阱怪胜/负退场、以及战后 Loot 断点续玩全闭环无死锁。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class SubEncounterTinyWorldBanannibossTests
{
    private readonly ITestOutputHelper _out;
    public SubEncounterTinyWorldBanannibossTests(ITestOutputHelper output) => _out = output;

    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => SharedGameDataFixture.Shared.Mode);

    private const string TinyWorldTicketId = "24dc340b-bb3d-4c9b-8715-a807c0c06a8c";
    private const string TinyWorldRoomId = "42db3205-58d5-4cfe-b537-14091b518ff6";
    private const string ShrunkStepId = "dd328ec0-7452-43d8-9d85-559b70947a91";
    private const string DepletedDeviceId = "021639c0-4a9c-49d8-8254-6376994823e2";
    private const string SizeinatorId = "7b30db1a-80c8-4889-ae2f-12b0ad047796";
    private const string WhereAmIId = "875caea4-93c5-440b-a9fd-2886eeaa0fc5";
    private const string BarnacleBigwigId = "9f8fa7f6-c322-4ff6-b81f-c379305b97f4";
    private const string SproutId = "5e1ac00b-1abc-44cb-8f9c-6755327580c5";
    private const string BanannibossExpId = "1a3f7d6a-3f24-42dc-ba27-9d4bf199d0b8";
    private const string EatYouSkillId = "7a4ecd53-fcde-4115-b448-4b71b838ae21";
    private const string EthergyNexusId = "f418a73c-d442-4ee1-aa7f-ec43f0418d9f";
    private const string ChargeStepId = "6a365885-9bc4-438b-bbff-30e12aa7818d";
    private const string YouAwakenLaterId = "1e454a6c-7d4e-43cb-840c-3a6768a07716";
    private const string TinyWorldBoardId = "3b249f86c639545b784d8c699cc6edd1";

    private const string BountyHuntersId = "0a46b7df-e0a2-4211-8529-0bfe91974a71";
    private const string BountyHunterFightId = "0f0b2074-06d7-4aea-a5aa-9e603602215a";
    private const string JungleBlowgunsFieryId = "14854ca0-bd1f-4f63-951b-97c1afb3af3b";
    private const string JungleExitTrapRoomId = "3580fc86-3a8c-48b6-8f24-f732908077bd";
    private const string JungleBlowgunsExitId = "d1983019-4cc5-46b8-a58a-7ad288257c65";
    private const string JungleBoardId = "90aba12db9903584fa42a1f9837ca8c3";
    private const string JungleTempleVaultFieryId = "a1d43a69-6798-41a2-b356-211a726eee9d";

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        uint day = 10,
        uint hour = 1,
        int gold = 80,
        int healthMax = 4500,
        int level = 14,
        int xp = 0,
        int seed = 77001,
        bool chooseOne = true,
        int lootBonusChoices = 0)
    {
        var rules = new CustomRunRuleSet
        {
            MonsterLootChooseOne = chooseOne,
            MonsterLootBonusChoices = lootBonusChoices,
        }.CloneNormalized();

        var run = new RunState
        {
            RunId = "twb_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            CustomRules = rules,
            RngSeed = seed,
        };
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.PlayerAttributes[EPlayerAttributeType.Gold] = gold;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Health] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
        run.PlayerAttributes[EPlayerAttributeType.Level] = level;
        run.PlayerAttributes[EPlayerAttributeType.Experience] = xp;

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());

        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(engine, true);

        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        EContainerSocketId socket,
        Dictionary<ECardAttributeType, int>? attrOverrides = null)
    {
        var coreTpl = Repo.Value.GetCard(templateId)!;
        var poolTpl = Pool.Value.Get(templateId);
        string instId = "itm_" + Guid.NewGuid().ToString("N")[..8];
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, instId)
        {
            StartSlot = (int)socket,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = socket,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        if (attrOverrides != null)
        {
            foreach (var (k, v) in attrOverrides)
                core.PermanentAdd[k.ToString()] = v;
        }
        run.SyncEntryFromCoreCardAndDiff(entry, Repo.Value.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[entry.InstanceId] = entry;
        var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
        grid.UnlockedMask = 1023;
        Assert.True(grid.TryPlaceOrShift(core, (int)socket));
        entry.Socket = (EContainerSocketId)core.StartSlot;
        return entry;
    }

    private static List<CardTemplate> FindMediumWeapons(int count = 3) =>
        Repo.Value.CardsById.Values
            .Where(c => c.Type == "Item"
                        && c.Size == "Medium"
                        && c.Tags.Contains("Weapon")
                        && c.Tiers != null
                        && c.Tiers.Values.Any(t => t.Attributes != null
                                                   && t.Attributes.ContainsKey("DamageAmount")
                                                   && t.Attributes.ContainsKey("CooldownMax"))
                        && Pool.Value.IsAssetValid(c.Id))
            .Take(count)
            .ToList();

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string templateId, ECardType cardType)
    {
        var poolTpl = Pool.Value.Get(templateId)!;
        var coreTpl = Repo.Value.GetCard(templateId);
        string prefix = cardType == ECardType.CombatEncounter ? "cbt" : "enc";
        var entry = new RunState.CardEntry
        {
            InstanceId = $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}",
            TemplateId = Guid.Parse(templateId),
            Type = cardType,
            Size = ShopEngine.ParseSize(poolTpl.Size),
            Tier = ShopEngine.ParseTier(poolTpl.StartingTier),
            Owner = null,
            Section = null,
            Socket = null,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        entry.Attributes[ECardAttributeType.BuyPrice] = 0;
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Add(entry.InstanceId);
        return entry;
    }

    [Fact]
    public void Bananniboss_LootReroll_PreservesActiveBossPortrait_And_EatYouSkillToLevelUp_SplitsPackets()
    {
        var weapons = FindMediumWeapons(2);
        Assert.NotEmpty(weapons);

        // Day 10 Hour 4 微缩世界蕉霸，XP=13 -> 击败蕉霸 +4 XP 必然触发 PendingLevelUp
        var (run, engine) = CreateStartedRun(healthMax: 25000, level: 14, xp: 13, seed: 77101);
        run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
        run.ActiveExpeditionId = TinyWorldRoomId;
        run.CurrentBoardId = TinyWorldBoardId;
        run.PlayerAttributes[EPlayerAttributeType.Custom_13] = 1;
        run.Hour = 4;

        AddOwnedItem(run, DepletedDeviceId, ETier.Legendary, EInventorySection.Stash, EContainerSocketId.Socket_0);
        AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 15000, [ECardAttributeType.FlatCooldownReduction] = 3000 });

        var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
        shop.DealHourEncounters(playerState: null);
        Assert.Single(run.SelectionSet);
        var bossCard = run.Cards[run.SelectionSet[0]];
        Assert.Equal(Guid.Parse(BanannibossExpId), bossCard.TemplateId);

        var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(bossCard.InstanceId) });
        Assert.Null(fightOut.Error);
        Assert.Equal(ECombatantId.Player, fightOut.Combat!.Winner);
        Assert.Equal(ERunState.Loot, run.State);
        Assert.True(run.PendingLevelUp);
        Assert.Equal(BanannibossExpId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);

        string activeBossPortraitId = run.ActiveEncounterCardInstanceId!;
        Assert.False(string.IsNullOrWhiteSpace(activeBossPortraitId));
        Assert.True(run.Cards.ContainsKey(activeBossPortraitId));
        Assert.Equal(5, run.SelectionSet.Count); // Page 0：5 件装备占满 10 格

        // 1. 翻页至 Page 1（Eat You!）：绝不可销毁顶栏蕉霸头像卡！
        var rerollOut = engine.Handle(new RerollCommand());
        Assert.Null(rerollOut.Error);
        Assert.DoesNotContain(rerollOut.Events, e =>
            e is GameSimEventCardDisposed dp && dp.InstanceId == activeBossPortraitId);
        Assert.Equal(activeBossPortraitId, run.ActiveEncounterCardInstanceId);
        Assert.True(run.Cards.ContainsKey(activeBossPortraitId));
        Assert.Single(run.SelectionSet);

        var eatYouCard = run.Cards[run.SelectionSet[0]];
        Assert.Equal(ECardType.Skill, eatYouCard.Type);
        Assert.Equal(Guid.Parse(EatYouSkillId), eatYouCard.TemplateId);

        // 2. 拾取技能 Eat You! 并进入 LevelUp：必须拆包隔离 PlayerSkillEquipped 与 LevelUp CardDealt！
        var selectSkillCmd = new SelectSkillCommand { InstanceId = new InstanceId(eatYouCard.InstanceId) };
        var pickSkillOut = engine.Handle(selectSkillCmd);
        Assert.Null(pickSkillOut.Error);
        Assert.Equal(ERunState.LevelUp, run.State);
        Assert.Equal(4u, run.Hour);
        Assert.NotNull(pickSkillOut.PreSplitGameSim);
        Assert.NotNull(pickSkillOut.SecondaryGameSimEvents);

        Assert.Contains(pickSkillOut.PreSplitGameSim!.Events, e => e is GameSimEventPlayerSkillEquipped sk && sk.InstanceId == eatYouCard.InstanceId);
        Assert.DoesNotContain(pickSkillOut.PreSplitGameSim.Events, e => e is GameSimEventCardDealt);
        Assert.Contains(pickSkillOut.SecondaryGameSimEvents!, e => e is GameSimEventInterruptStateEntered ie && ie.EnteredState == ERunState.LevelUp);
        Assert.Contains(pickSkillOut.SecondaryGameSimEvents!, e => e is GameSimEventCardDealt);
        Assert.Contains(pickSkillOut.SecondaryGameSimEvents!, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.LevelUp);
        Assert.DoesNotContain(pickSkillOut.SecondaryGameSimEvents!, e => e is GameSimEventPlayerSkillEquipped);

        // 校验 GameServerEndpoints 线缆封装为 2 条独立 NetMessageGameSim
        var reply = GameServerEndpoints.BuildCommandReply(
            selectSkillCmd, run, pickSkillOut, ERunState.Loot,
            isOwnedSelectMove: false, isFirstAfterReestablish: false,
            out _, out bool isCombatSeq);
        Assert.False(isCombatSeq);
        var agg = Assert.IsType<NetMessageAggregate>(reply);
        var gameSims = agg.Messages.OfType<NetMessageGameSim>().ToList();
        Assert.Equal(2, gameSims.Count);
        Assert.DoesNotContain(gameSims[0].Data.Events, e => e is GameSimEventCardDealt);
        Assert.DoesNotContain(gameSims[1].Data.Events, e => e is GameSimEventPlayerSkillEquipped);

        // 3. 在 LevelUp 中选入一个 EventEncounter 或 PedestalEncounter（验证 InterruptStateExited 对称补发）
        var levelUpEnc = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => c.Type is ECardType.EventEncounter or ECardType.PedestalEncounter);
        if (levelUpEnc != null)
        {
            var luEncOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(levelUpEnc.InstanceId) });
            Assert.Null(luEncOut.Error);
            Assert.NotEqual(ERunState.LevelUp, run.State);
            var allLuEvents = (luEncOut.PreSplitGameSim?.Events ?? Enumerable.Empty<IGameSimEvent>())
                .Concat(luEncOut.SecondaryGameSimEvents ?? luEncOut.Events)
                .ToList();
            Assert.Contains(allLuEvents, e => e is GameSimEventInterruptStateExited ixe && ixe.ExitedState == ERunState.LevelUp && ixe.IsInterrupt);
            Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
        }

        // 排空剩余 LevelUp 推进至 Hour 5 Ethergy Nexus
        for (int guard = 0; guard < 8 && run.State != ERunState.Choice; guard++)
        {
            if (run.State == ERunState.LevelUp && run.SelectionSet.Count > 0)
                Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
            else if (run.State is ERunState.Encounter or ERunState.Pedestal)
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(5u, run.Hour);
        Assert.Equal(CardPool.ReplacementSetTinyWorldId, run.ActiveReplacementSetId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(TinyWorldBoardId, run.CurrentBoardId);
        Assert.Single(run.SelectionSet);
        Assert.Equal(Guid.Parse(EthergyNexusId), run.Cards[run.SelectionSet[0]].TemplateId);

        // 4. Hour 5 Ethergy Nexus -> 充能 Depleted Device 变形 Sizeinator -> 自然退出微缩世界进入 Hour 6 PvP
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
        var chargeCard = run.SelectionSet.Select(id => run.Cards[id]).Single(c => c.TemplateId == Guid.Parse(ChargeStepId));
        var chargeOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(chargeCard.InstanceId) });
        Assert.Null(chargeOut.Error);
        Assert.Contains(run.Cards.Values, c => c.Owner == ECombatantId.Player && c.TemplateId == Guid.Parse(SizeinatorId));
        Assert.DoesNotContain(run.Cards.Values, c => c.TemplateId == Guid.Parse(DepletedDeviceId));

        for (int guard = 0; guard < 6 && run.State != ERunState.Choice; guard++)
        {
            if (run.State == ERunState.LevelUp && run.SelectionSet.Count > 0)
                Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
            else if (run.State is ERunState.Encounter or ERunState.Pedestal)
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
        }

        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(6u, run.Hour);
        Assert.Null(run.ActiveReplacementSetId);
        Assert.Null(run.CurrentBoardId);
    }

    [Fact]
    public void Bananniboss_MultiSelectLoot_AutoNextPage_PreservesPortrait_And_SplitsSkillEquip()
    {
        var weapons = FindMediumWeapons(1);
        Assert.NotEmpty(weapons);

        // 开启多选战利品（BonusChoices=5 -> 最多选 6 件），确保从 Page 1 选完 Eat You! 后自动续发 Page 0 时不删 Boss 头像且正确拆包
        var (run, engine) = CreateStartedRun(healthMax: 25000, level: 14, xp: 0, seed: 77102, lootBonusChoices: 5);
        run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
        run.ActiveExpeditionId = TinyWorldRoomId;
        run.CurrentBoardId = TinyWorldBoardId;
        run.Hour = 4;

        AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 20000, [ECardAttributeType.FlatCooldownReduction] = 3000 });

        var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
        shop.DealHourEncounters(playerState: null);
        var bossCard = run.Cards[run.SelectionSet[0]];

        var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(bossCard.InstanceId) });
        Assert.Null(fightOut.Error);
        Assert.Equal(ERunState.Loot, run.State);
        Assert.True(run.SelectionRules.CanSelectMultiple);

        string activeBossPortraitId = run.ActiveEncounterCardInstanceId!;
        Assert.True(run.Cards.ContainsKey(activeBossPortraitId));

        // 翻页到 Page 1（只有 1 张 Eat You!），选择后自动续发 Page 0 的 5 件装备
        var rerollOut = engine.Handle(new RerollCommand());
        Assert.Null(rerollOut.Error);
        Assert.True(run.Cards.ContainsKey(activeBossPortraitId));

        var skillCard = run.Cards[run.SelectionSet[0]];
        Assert.Equal(ECardType.Skill, skillCard.Type);

        var pickSkillOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(skillCard.InstanceId) });
        Assert.Null(pickSkillOut.Error);
        Assert.Equal(ERunState.Loot, run.State);
        Assert.Equal(activeBossPortraitId, run.ActiveEncounterCardInstanceId);
        Assert.True(run.Cards.ContainsKey(activeBossPortraitId));
        Assert.NotEmpty(run.SelectionSet);
        Assert.NotNull(pickSkillOut.PreSplitGameSim);
        Assert.NotNull(pickSkillOut.SecondaryGameSimEvents);
        Assert.Contains(pickSkillOut.PreSplitGameSim!.Events, e => e is GameSimEventPlayerSkillEquipped);
        Assert.DoesNotContain(pickSkillOut.PreSplitGameSim.Events, e => e is GameSimEventCardDealt);
        Assert.DoesNotContain(pickSkillOut.SecondaryGameSimEvents!, e => e is GameSimEventCardDisposed dp && dp.InstanceId == activeBossPortraitId);
        Assert.Contains(pickSkillOut.SecondaryGameSimEvents!, e => e is GameSimEventCardDealt);
    }

    [Fact]
    public void Bananniboss_SustainedCombat_EatYouDisablesPlayerCard_PostCombatCleanupRevertsToAlive()
    {
        var weapons = FindMediumWeapons(2);
        Assert.True(weapons.Count >= 2);

        // 让战斗持续 10~18 秒：蕉霸狂暴触发 Eat You! 禁用玩家武器，且 Depleted Device 在 Hand 受 DestroyImmunity 保护
        var (run, engine) = CreateStartedRun(healthMax: 80000, level: 14, xp: 0, seed: 77103);
        run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
        run.ActiveExpeditionId = TinyWorldRoomId;
        run.CurrentBoardId = TinyWorldBoardId;
        run.PlayerAttributes[EPlayerAttributeType.Custom_13] = 1;
        run.Hour = 4;

        var dev = AddOwnedItem(run, DepletedDeviceId, ETier.Legendary, EInventorySection.Hand, EContainerSocketId.Socket_0);
        AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_2,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 2200, [ECardAttributeType.FlatCooldownReduction] = 1500 });
        AddOwnedItem(run, weapons[1].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_4,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 2200, [ECardAttributeType.FlatCooldownReduction] = 1500 });
        AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_6,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 2200, [ECardAttributeType.FlatCooldownReduction] = 1500 });
        AddOwnedItem(run, weapons[1].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_8,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 2200, [ECardAttributeType.FlatCooldownReduction] = 1500 });

        var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
        shop.DealHourEncounters(playerState: null);
        var bossCard = run.Cards[run.SelectionSet[0]];

        var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(bossCard.InstanceId) });
        Assert.Null(fightOut.Error);
        Assert.Equal(ECombatantId.Player, fightOut.Combat!.Winner);

        int playerDisabledDuringFight = 0;
        var finalStateByCard = new Dictionary<string, ECardState>(StringComparer.Ordinal);
        foreach (var f in fightOut.Combat.Frames)
        {
            if (f.CardUpdates == null) continue;
            foreach (var (cid, cu) in f.CardUpdates)
            {
                if (cu.State == null) continue;
                finalStateByCard[cid.Value] = cu.State.CurrentValue;
                if (cu.State.CurrentValue == ECardState.Disabled &&
                    run.Cards.TryGetValue(cid.Value, out var ce) &&
                    ce.Owner == ECombatantId.Player)
                {
                    playerDisabledDuringFight++;
                }
            }
        }

        _out.WriteLine($"Sustained Bananniboss combat: frames={fightOut.Combat.Frames.Count}, playerDisabledDuringFight={playerDisabledDuringFight}");
        Assert.True(playerDisabledDuringFight > 0, "持久战应实际触发蕉霸 Eat You! 禁用至少一件玩家物品");

        // 核心验收：CombatSim 末帧清理后，所有玩家卡牌状态必须复位为 Alive，零残留 Disabled！
        var stillDisabledPlayerCards = finalStateByCard
            .Where(kv => kv.Value == ECardState.Disabled
                         && run.Cards.TryGetValue(kv.Key, out var ce)
                         && ce.Owner == ECombatantId.Player)
            .ToList();
        Assert.Empty(stillDisabledPlayerCards);

        // Depleted Device 在手牌内受 DestroyImmunity 保护且战后仍存活
        Assert.True(run.Cards.TryGetValue(dev.InstanceId, out var devAfter));
        Assert.Equal(ECardState.Alive, devAfter!.State);
    }

    [Fact]
    public void Bananniboss_Defeat_YouAwakenLater_WithPartialDamageLevelUp_And_BoardOverrideSplitPreservation()
    {
        var weapons = FindMediumWeapons(1);
        Assert.NotEmpty(weapons);

        // 场景 A：对蕉霸造成 >= 25% 血量伤害后战败，触发部分伤害 XP 升级 + RewardDefeat(You Awaken Later)
        {
            var (run, engine) = CreateStartedRun(healthMax: 3200, level: 14, xp: 13, seed: 77201);
            run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
            run.ActiveExpeditionId = TinyWorldRoomId;
            run.CurrentBoardId = TinyWorldBoardId;
            run.PlayerAttributes[EPlayerAttributeType.Custom_13] = 1;
            run.Hour = 4;

            AddOwnedItem(run, DepletedDeviceId, ETier.Legendary, EInventorySection.Hand, EContainerSocketId.Socket_0);
            AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_2,
                new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 2000, [ECardAttributeType.FlatCooldownReduction] = 2000 });

            var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
            shop.DealHourEncounters(playerState: null);
            var bossCard = run.Cards[run.SelectionSet[0]];

            var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(bossCard.InstanceId) });
            Assert.Null(fightOut.Error);
            Assert.Equal(ECombatantId.Opponent, fightOut.Combat!.Winner);
            Assert.Equal(ERunState.Loot, run.State);
            Assert.False(run.SelectionRules.CanExit);
            Assert.True(run.PendingClearExpeditionAfterLoot);
            Assert.Single(run.SelectionSet);
            var awaken = run.Cards[run.SelectionSet[0]];
            Assert.Equal(Guid.Parse(YouAwakenLaterId), awaken.TemplateId);

            // CanExit == false 时直接退出必须被拒
            Assert.NotNull(engine.Handle(new ExitCurrentStateCommand()).Error);

            // 点击 You Awaken Later：清 Custom_13、销毁 Depleted Device、退出替换集与切板、并顺利推进
            var awakenOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(awaken.InstanceId) });
            Assert.Null(awakenOut.Error);
            Assert.Null(run.ActiveReplacementSetId);
            Assert.Null(run.CurrentBoardId);
            Assert.Equal(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_13, 0));
            Assert.DoesNotContain(run.Cards.Values, c => c.TemplateId == Guid.Parse(DepletedDeviceId));

            // 校验 BoardOverridden(null, null) 与 StateTransitioned 必须处于同一包（绝不被拆入无 StateTransitioned 的首包）
            var transitionPacket = awakenOut.SecondaryGameSimEvents ?? awakenOut.Events;
            Assert.Contains(transitionPacket, e => e is GameSimEventBoardOverridden bo && bo.Board == null);
            Assert.Contains(transitionPacket, e => e is GameSimEventStateTransitioned);
            if (awakenOut.PreSplitGameSim != null)
                Assert.DoesNotContain(awakenOut.PreSplitGameSim.Events, e => e is GameSimEventBoardOverridden);

            // 排空可能的 LevelUp，确认回归常规 Hour 5 Choice（3 个常规遭遇，绝不卡在微缩世界）
            for (int guard = 0; guard < 6 && run.State != ERunState.Choice; guard++)
            {
                if (run.State == ERunState.LevelUp && run.SelectionSet.Count > 0)
                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
                else if (run.State is ERunState.Encounter or ERunState.Pedestal)
                    Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            }
            Assert.Equal(ERunState.Choice, run.State);
            Assert.Equal(5u, run.Hour);
            Assert.True(run.SelectionSet.Count >= 3);
            Assert.DoesNotContain(run.SelectionSet, id => run.Cards[id].TemplateId == Guid.Parse(EthergyNexusId));
        }

        // 场景 B：PendingClearExpeditionAfterLoot + 拿取技能触发拆包时，BoardOverridden(null,null) 必须移入带 StateTransitioned 的尾包
        {
            var (run, engine) = CreateStartedRun(day: 10, hour: 4, level: 14, xp: 0, seed: 77202);
            run.State = ERunState.Loot;
            run.CurrentEncounterId = BanannibossExpId;
            run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
            run.ActiveExpeditionId = TinyWorldRoomId;
            run.CurrentBoardId = TinyWorldBoardId;
            run.PendingClearExpeditionAfterLoot = true;
            run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = true,
            };

            var skillTpl = Pool.Value.Get(EatYouSkillId)!;
            var skillCore = Repo.Value.GetCard(EatYouSkillId)!;
            var lootSkill = new RunState.CardEntry
            {
                InstanceId = "skl_test_split",
                TemplateId = Guid.Parse(EatYouSkillId),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = ETier.Legendary,
                Owner = null,
            };
            RunState.PopulateMetaFromTemplate(lootSkill, skillTpl, skillCore);
            lootSkill.Attributes[ECardAttributeType.BuyPrice] = 0;
            run.Cards[lootSkill.InstanceId] = lootSkill;
            run.SelectionSet.Add(lootSkill.InstanceId);

            var pickOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(lootSkill.InstanceId) });
            Assert.Null(pickOut.Error);
            Assert.NotNull(pickOut.PreSplitGameSim);
            Assert.NotNull(pickOut.SecondaryGameSimEvents);
            Assert.DoesNotContain(pickOut.PreSplitGameSim!.Events, e => e is GameSimEventBoardOverridden);
            Assert.Contains(pickOut.SecondaryGameSimEvents!, e => e is GameSimEventBoardOverridden bo && bo.Board == null);
            Assert.Contains(pickOut.SecondaryGameSimEvents!, e => e is GameSimEventStateTransitioned);
            Assert.Null(run.CurrentBoardId);
            Assert.Null(run.ActiveReplacementSetId);
            Assert.Equal(5u, run.Hour);
        }
    }

    [Fact]
    public void NestedSubEncounterCombats_WhereAmI_BountyHunters_JungleTraps_And_SaveResume_NoDeadlock()
    {
        var weapons = FindMediumWeapons(1);
        Assert.NotEmpty(weapons);

        // 1. 微缩世界 H2 `Where am I?` -> 嵌套野怪 `Barnacle Bigwig`（胜 -> H3 Sprout；负 -> You Awaken Later 退出微缩世界 -> H3 常规 Choice）
        foreach (bool shouldWin in new[] { true, false })
        {
            var (run, engine) = CreateStartedRun(healthMax: shouldWin ? 20000 : 100, level: 14, xp: 0, seed: shouldWin ? 77301 : 77302);
            run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
            run.ActiveExpeditionId = TinyWorldRoomId;
            run.CurrentBoardId = TinyWorldBoardId;
            run.PlayerAttributes[EPlayerAttributeType.Custom_13] = 1;
            run.Hour = 2;

            AddOwnedItem(run, DepletedDeviceId, ETier.Legendary, EInventorySection.Stash, EContainerSocketId.Socket_0);
            if (shouldWin)
            {
                AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
                    new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 15000, [ECardAttributeType.FlatCooldownReduction] = 3000 });
            }

            var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
            shop.DealHourEncounters(playerState: null);
            Assert.Equal(Guid.Parse(WhereAmIId), run.Cards[run.SelectionSet[0]].TemplateId);

            // 进入 Where am I?（EventEncounter）-> 货架出现嵌套 CombatEncounter Barnacle Bigwig
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
            Assert.Equal(ERunState.Encounter, run.State);
            var bigwig = run.SelectionSet.Select(id => run.Cards[id]).First(c => c.TemplateId == Guid.Parse(BarnacleBigwigId));

            var combatOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(bigwig.InstanceId) });
            Assert.Null(combatOut.Error);
            Assert.Equal(shouldWin ? ECombatantId.Player : ECombatantId.Opponent, combatOut.Combat!.Winner);
            Assert.Equal(ERunState.Loot, run.State);

            if (shouldWin)
            {
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
                Assert.Equal(ERunState.Choice, run.State);
                Assert.Equal(3u, run.Hour);
                Assert.Equal(CardPool.ReplacementSetTinyWorldId, run.ActiveReplacementSetId, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(Guid.Parse(SproutId), run.Cards[run.SelectionSet[0]].TemplateId);
            }
            else
            {
                var awaken = run.Cards[run.SelectionSet[0]];
                Assert.Equal(Guid.Parse(YouAwakenLaterId), awaken.TemplateId);
                Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(awaken.InstanceId) }).Error);
                Assert.Equal(ERunState.Choice, run.State);
                Assert.Equal(3u, run.Hour);
                Assert.Null(run.ActiveReplacementSetId);
                Assert.Null(run.CurrentBoardId);
                Assert.DoesNotContain(run.Cards.Values, c => c.TemplateId == Guid.Parse(DepletedDeviceId));
            }
        }

        // 2. 嵌套奇遇 `Bounty Hunters` -> `Bounty Hunter Fight`
        {
            var (run, engine) = CreateStartedRun(day: 6, hour: 2, healthMax: 15000, level: 10, xp: 0, seed: 77303);
            AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
                new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 15000, [ECardAttributeType.FlatCooldownReduction] = 3000 });
            var bh = InjectChoiceEncounter(run, BountyHuntersId, ECardType.EventEncounter);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(bh.InstanceId) }).Error);
            Assert.Equal(ERunState.Encounter, run.State);

            var fightCard = run.SelectionSet.Select(id => run.Cards[id]).First(c => c.TemplateId == Guid.Parse(BountyHunterFightId));
            var bhCombat = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(fightCard.InstanceId) });
            Assert.Null(bhCombat.Error);
            Assert.Equal(ECombatantId.Player, bhCombat.Combat!.Winner);
            Assert.Equal(ERunState.Loot, run.State);
            Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            Assert.Equal(ERunState.Choice, run.State);
            Assert.Equal(3u, run.Hour);
        }

        // 3. 丛林神庙陷阱房 `Blowguns Monster (Fiery)`：胜 -> Exit Trap Room（留远征进 H3 Temple Vault）；负 -> Blowguns Exit（退远征复原棋盘）
        foreach (bool shouldWin in new[] { true, false })
        {
            var (run, engine) = CreateStartedRun(day: 9, hour: 2, healthMax: shouldWin ? 20000 : 100, level: 12, xp: 0, seed: shouldWin ? 77304 : 77305);
            run.ActiveReplacementSetId = CardPool.ReplacementSetJungleFieryId;
            run.ActiveExpeditionId = CardPool.JungleExpeditionRoomId;
            run.ActiveExpeditionVariant = "Fiery";
            run.CurrentBoardId = JungleBoardId;
            if (shouldWin)
            {
                AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
                    new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 15000, [ECardAttributeType.FlatCooldownReduction] = 3000 });
            }

            var trap = InjectChoiceEncounter(run, JungleBlowgunsFieryId, ECardType.CombatEncounter);
            var trapOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(trap.InstanceId) });
            Assert.Null(trapOut.Error);
            Assert.Equal(ERunState.Loot, run.State);
            Assert.False(run.SelectionRules.CanExit);
            Assert.Single(run.SelectionSet);
            var stepCard = run.Cards[run.SelectionSet[0]];
            Assert.Equal(Guid.Parse(shouldWin ? JungleExitTrapRoomId : JungleBlowgunsExitId), stepCard.TemplateId);

            var stepOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepCard.InstanceId) });
            Assert.Null(stepOut.Error);
            Assert.Equal(ERunState.Choice, run.State);
            Assert.Equal(3u, run.Hour);
            if (shouldWin)
            {
                Assert.Equal(CardPool.ReplacementSetJungleFieryId, run.ActiveReplacementSetId, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(JungleBoardId, run.CurrentBoardId);
                Assert.Equal(Guid.Parse(JungleTempleVaultFieryId), run.Cards[run.SelectionSet[0]].TemplateId);
            }
            else
            {
                Assert.Null(run.ActiveReplacementSetId);
                Assert.Null(run.CurrentBoardId);
                var pkt = stepOut.SecondaryGameSimEvents ?? stepOut.Events;
                Assert.Contains(pkt, e => e is GameSimEventBoardOverridden bo && bo.Board == null);
            }
        }

        // 4. 蕉霸战利品翻页后的 Save / Resume 断点续玩无死锁
        {
            var (run, engine) = CreateStartedRun(healthMax: 25000, level: 14, xp: 0, seed: 77306);
            run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
            run.ActiveExpeditionId = TinyWorldRoomId;
            run.CurrentBoardId = TinyWorldBoardId;
            run.PlayerAttributes[EPlayerAttributeType.Custom_13] = 1;
            run.Hour = 4;

            AddOwnedItem(run, DepletedDeviceId, ETier.Legendary, EInventorySection.Stash, EContainerSocketId.Socket_0);
            AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
                new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 20000, [ECardAttributeType.FlatCooldownReduction] = 3000 });

            var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
            shop.DealHourEncounters(playerState: null);
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
            Assert.Null(engine.Handle(new RerollCommand()).Error); // 翻到 Page 1（Eat You!）

            string json = RunSnapshotSerializer.Serialize(run);
            var restoredRun = RunSnapshotSerializer.Deserialize(json, Repo.Value);
            Assert.NotNull(restoredRun);
            var restoredEngine = new RunEngine(
                restoredRun!,
                Pool.Value,
                Monsters.Value,
                LevelUps.Value,
                Mode.Value,
                Repo.Value,
                new PvpGhostPool());

            Assert.Equal(ERunState.Loot, restoredRun!.State);
            Assert.Equal(TinyWorldBoardId, restoredRun.CurrentBoardId);
            Assert.Equal(CardPool.ReplacementSetTinyWorldId, restoredRun.ActiveReplacementSetId, StringComparer.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(restoredRun.ActiveEncounterCardInstanceId));
            Assert.True(restoredRun.Cards.ContainsKey(restoredRun.ActiveEncounterCardInstanceId!));

            // 续玩后再次翻页回 Page 0、选走任意掉落，平滑抵达 Hour 5 Ethergy Nexus
            var reReroll = restoredEngine.Handle(new RerollCommand());
            Assert.Null(reReroll.Error);
            Assert.True(restoredRun.Cards.ContainsKey(restoredRun.ActiveEncounterCardInstanceId!));
            Assert.Null(restoredEngine.Handle(new ExitCurrentStateCommand()).Error);
            Assert.Equal(ERunState.Choice, restoredRun.State);
            Assert.Equal(5u, restoredRun.Hour);
            Assert.Equal(Guid.Parse(EthergyNexusId), restoredRun.Cards[restoredRun.SelectionSet[0]].TemplateId);
        }
    }

    [Fact]
    public void ExecutePostActionTransitionWithSplit_PreCombatEventsMergedIntoCombatSpawnSim()
    {
        var weapons = FindMediumWeapons(1);
        Assert.NotEmpty(weapons);

        var (run, engine) = CreateStartedRun(healthMax: 25000, level: 14, xp: 0, seed: 77401);
        run.ActiveReplacementSetId = CardPool.ReplacementSetTinyWorldId;
        run.ActiveExpeditionId = TinyWorldRoomId;
        run.CurrentBoardId = TinyWorldBoardId;
        run.Hour = 4;

        var spawnedItem = AddOwnedItem(run, weapons[0].Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 20000, [ECardAttributeType.FlatCooldownReduction] = 3000 });

        var outcome = new RunEngine.Outcome();
        var preSpawnEv = new GameSimEventCardSpawned(
            spawnedItem.InstanceId,
            spawnedItem.TemplateId.ToString(),
            spawnedItem.Type,
            ECombatantId.Player,
            spawnedItem.Section,
            spawnedItem.Socket);
        outcome.Events.Add(preSpawnEv);

        var splitMethod = typeof(RunEngine).GetMethod(
            "ExecutePostActionTransitionWithSplit",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var transitionMethod = typeof(RunEngine).GetMethod(
            "TransitionToEncounterById",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        Action<RunEngine.Outcome> toBananniboss = next =>
            transitionMethod.Invoke(engine, new object?[] { BanannibossExpId, next, null });

        splitMethod.Invoke(engine, new object[] { outcome, toBananniboss });

        Assert.NotNull(outcome.CombatSpawnSim);
        Assert.NotNull(outcome.Combat);
        Assert.NotNull(outcome.CombatDespawnSim);
        Assert.Null(outcome.PreSplitGameSim);

        // 核心验收：嵌套步骤产卡/赐技后直接链式跳入野怪战斗时，前置 CardSpawned 必须前置合并入 CombatSpawnSim.Events，绝不丢弃！
        int preIdx = outcome.CombatSpawnSim!.Events.FindIndex(e =>
            e is GameSimEventCardSpawned cs && cs.InstanceId == spawnedItem.InstanceId);
        int combatStateIdx = outcome.CombatSpawnSim.Events.FindIndex(e =>
            e is GameSimEventStateTransitioned st && st.ToState == ERunState.Combat);
        Assert.True(preIdx >= 0, "前置 CardSpawned 事件应被合并保留在 CombatSpawnSim.Events 中");
        Assert.True(combatStateIdx > preIdx, "前置事件应位于 StateTransitioned(Combat) 之前");
        Assert.Equal(ERunState.Loot, run.State);
    }
}
