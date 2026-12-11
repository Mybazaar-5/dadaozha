using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Phase 2 回归测试：
///   - B35：摇钱树（Money Tree）全品阶升级/升阶触发、零钱产出与售卖加值、战斗/步进/直接升级防新解锁槽位乱序吞卡，以及全库升阶/升级触发器扫库；
///   - B36：丛林神庙（Jungle Temple Expedition）全 12 场战斗战败退场、战败触发 Fates 时对称退出神庙与棋盘、以及退场同时跨小时升级/产卡拆包不丢 BoardOverridden(null, null)。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Phase2_B35MoneyTreeAndB36TempleTests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private const string MoneyTreeId = "49895243-8b5d-407f-9c8c-efdd05b3a34a";
    private const string SpareChangeId = "f212afe2-08d1-40e3-978b-762d345bc7e5";
    private const string UpgradeHammerId = "2d67c6a0-0102-40a2-9c35-2c3f0542c8f7";
    private const string ScalpelId = "1d8436a7-1b60-4b4e-bed0-4881aebf6590";
    private const string JungleBoardId = "90aba12db9903584fa42a1f9837ca8c3";
    private const string FatesEncounterId = "aef5e7d8-ea0b-4e7e-8f3d-6e7ba492fa10";

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Pygmalien,
        uint day = 3,
        uint hour = 1,
        int gold = 50,
        int healthMax = 1000,
        int level = 1,
        int xp = 0,
        ushort unlockedSlots = 0b00_0111_1000, // Socket 3,4,5,6 (Level 1 初始 4 格)
        int seed = 95201)
    {
        var run = new RunState
        {
            RunId = "p2_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = unlockedSlots,
            CustomRules = new CustomRunRuleSet(),
            RngSeed = seed,
        };
        run.HandGrid.UnlockedMask = unlockedSlots;
        run.HandSocketUnlockMask = unlockedSlots;
        run.PlayerAttributes[EPlayerAttributeType.Gold] = gold;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Health] = healthMax;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
        run.PlayerAttributes[EPlayerAttributeType.Level] = level;
        run.PlayerAttributes[EPlayerAttributeType.Experience] = xp;

        var engine = new RunEngine(
            run,
            Fx.Pool,
            Fx.CreateMonstersCopy(),
            Fx.LevelUps,
            Fx.Mode,
            Fx.Repo,
            Fx.Ghosts);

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
        Dictionary<ECardAttributeType, int>? extraAttrs = null)
    {
        var coreTpl = Fx.Repo.GetCard(templateId)!;
        var poolTpl = Fx.Pool.Get(templateId);
        var ci = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), instanceId: "itm_" + Guid.NewGuid().ToString("N")[..8]);
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(ci, (int)socket), $"无法将 {coreTpl.InternalName} 放入 {section}:{socket}");

        var entry = new RunState.CardEntry
        {
            InstanceId = ci.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = socket,
        };
        if (extraAttrs != null)
        {
            foreach (var (k, v) in extraAttrs)
            {
                entry.Attributes[k] = v;
                ci.ModifyAttribute(k.ToString(), "Add", v, DurationTarget.Permanent);
            }
        }
        entry.BindAlignedCoreCard(ci);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[entry.InstanceId] = entry;
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string templateId, ECardType cardType)
    {
        var tpl = Fx.Pool.Get(templateId);
        var coreTpl = Fx.Repo.GetCard(templateId);
        string prefix = cardType == ECardType.CombatEncounter ? "cbt_" : "exp_";
        var entry = new RunState.CardEntry
        {
            InstanceId = prefix + Guid.NewGuid().ToString("N")[..8],
            TemplateId = Guid.Parse(templateId),
            Type = cardType,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(entry, tpl, coreTpl);
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Add(entry.InstanceId);
        return entry;
    }

    // ── B35：摇钱树全阶升级后触发、零钱卖价、防新解锁槽位乱序吞卡、全库触发器扫库 ──

    [Theory]
    [InlineData(ETier.Bronze, EInventorySection.Hand, 1, 2)]
    [InlineData(ETier.Silver, EInventorySection.Hand, 2, 4)]
    [InlineData(ETier.Gold, EInventorySection.Stash, 3, 6)]
    [InlineData(ETier.Diamond, EInventorySection.Stash, 4, 8)]
    public void B35_MoneyTree_AllTiersAndSections_LevelUpSpawnsTierInheritedSpareChange_AndSellGrantsGoldAndValue(
        ETier tier,
        EInventorySection section,
        int expectedSpareChangeSellPrice,
        int expectedMoneyTreeCustom0)
    {
        var (run, engine) = CreateStartedRun(
            hero: EHero.Pygmalien,
            day: 3,
            hour: 2,
            gold: 20,
            level: 1,
            xp: Math.Max(0, Fx.Mode.ExperiencePerLevel - 1),
            unlockedSlots: 0b00_0111_1000, // 3,4,5,6
            seed: 95202);

        // 先放青铜摇钱树，再通过 UpgradeCardEntryToTier 升阶到目标品阶（模拟商店融合/祭坛升阶后的真实状态）
        var tree = AddOwnedItem(run, MoneyTreeId, ETier.Bronze, section, section == EInventorySection.Stash ? EContainerSocketId.Socket_0 : EContainerSocketId.Socket_3);
        if (tier > ETier.Bronze)
        {
            var upgradeMethod = typeof(RunEngine).GetMethod(
                "UpgradeCardEntryToTier",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            upgradeMethod.Invoke(engine, new object?[] { tree, tier, null, null });
        }

        Assert.Equal(tier, tree.Tier);
        Assert.Equal(expectedMoneyTreeCustom0, tree.CoreCard!.GetAttribute("Custom_0"));

        // 通过经验升级（cheat exp +1）触发 Level 1 -> Level 2
        var lvlOut = engine.Handle(new CheatCommand { Args = ["exp", "1"] });
        Assert.Null(lvlOut.Error);
        Assert.Equal(2, run.PlayerAttributes[EPlayerAttributeType.Level]);

        var spareChange = run.Cards.Values.SingleOrDefault(c =>
            c.Owner == ECombatantId.Player && c.TemplateId == Guid.Parse(SpareChangeId));
        Assert.NotNull(spareChange);
        Assert.Equal(tier, spareChange!.Tier);

        int sellPrice = run.ResolveAuthoritativeSellPrice(spareChange, Fx.Repo.GameMode.StandardPrices);
        Assert.Equal(expectedSpareChangeSellPrice, sellPrice);

        // 卖掉零钱：必须增加金币，并永久增加摇钱树 Custom_0 (+2/4/6/8) 的 SellPrice（且 HealAmount 光环同步翻三倍）
        int goldBeforeSell = run.PlayerAttributes[EPlayerAttributeType.Gold];
        int treeSellBefore = run.ResolveAuthoritativeSellPrice(tree, Fx.Repo.GameMode.StandardPrices);

        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(spareChange.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(goldBeforeSell + expectedSpareChangeSellPrice, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        int treeSellAfter = run.ResolveAuthoritativeSellPrice(tree, Fx.Repo.GameMode.StandardPrices);
        Assert.Equal(treeSellBefore + expectedMoneyTreeCustom0, treeSellAfter);
        Assert.Equal(treeSellAfter * 3, (int)Math.Round(tree.CoreCard.GetAttribute("HealAmount")));
    }

    [Fact]
    public void B35_MoneyTree_PostCombatLevelUp_PrefersPreUnlockedHandSlotBeforeNewlyUnlockedSlot()
    {
        // Level 2 初始 6 格 (2,3,4,5,6,7)：放入 Money Tree(Large, 占 3-5) + 1 张小型武器(占 7)，保留已解锁的 Socket_2 与 Socket_6 空闲！
        // 赢下战斗后升到 Level 3（新解锁左端 Socket_1 与右端 Socket_8）：
        // 若未做旧掩码优先，TryAddAuto 从左到右会优先占入刚解锁的 Socket_1（在无尾同步的 CombatDespawnSim 中易被旧掩码拒放）；
        // 修复后必须优先落入原本已解锁的空闲槽位 Socket_2！
        var (run, engine) = CreateStartedRun(
            hero: EHero.Pygmalien,
            day: 3,
            hour: 3,
            gold: 20,
            healthMax: 5000,
            level: 2,
            xp: Math.Max(0, Fx.Mode.ExperiencePerLevel - 1),
            unlockedSlots: 0b00_1111_1100, // 2,3,4,5,6,7
            seed: 95203);

        AddOwnedItem(run, MoneyTreeId, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_3);
        var weaponTpl = Fx.Repo.CardsById.Values.First(c =>
            c.Type == "Item" && c.Size == "Small" &&
            (c.Attributes?.ContainsKey("DamageAmount") == true ||
             (c.Tiers != null && c.Tiers.Values.Any(t => t.Attributes.ContainsKey("DamageAmount")))) &&
            Fx.Pool.IsAssetValid(c.Id));
        AddOwnedItem(run, weaponTpl.Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_7,
            new Dictionary<ECardAttributeType, int> { [ECardAttributeType.DamageAmount] = 9999 });

        // 找一只第 1~3 天的简单 PvE 野怪保证必胜且发放 >= 1 XP
        var combatTpl = Fx.Pool.OfType("CombatEncounter").First(c =>
            !string.IsNullOrEmpty(c.MonsterTemplateId) && c.RewardCombatXp >= 1 && Fx.Pool.IsAssetValid(c.Id));
        var cbtCard = InjectChoiceEncounter(run, combatTpl.Id, ECardType.CombatEncounter);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(cbtCard.InstanceId) });
        Assert.Null(res.Error);
        Assert.NotNull(res.Combat);
        Assert.Equal(ECombatantId.Player, res.Combat!.Winner);
        Assert.NotNull(res.CombatDespawnSim);
        Assert.Equal(3, run.PlayerAttributes[EPlayerAttributeType.Level]);

        var spareChange = run.Cards.Values.SingleOrDefault(c =>
            c.Owner == ECombatantId.Player && c.TemplateId == Guid.Parse(SpareChangeId));
        Assert.NotNull(spareChange);
        Assert.Equal(EInventorySection.Hand, spareChange!.Section);
        Assert.Equal(EContainerSocketId.Socket_2, spareChange.Socket);

        Assert.Contains(res.CombatDespawnSim!.Events, e =>
            e is GameSimEventCardSpawned sp && sp.InstanceId == spareChange.InstanceId && sp.Socket == EContainerSocketId.Socket_2);
    }

    private static bool TriggerContainsMatch(RuleNode? trig, Func<RuleNode, bool> predicate)
    {
        if (trig == null) return false;
        if (predicate(trig)) return true;
        if (trig.Triggers != null)
        {
            for (int i = 0; i < trig.Triggers.Count; i++)
            {
                if (TriggerContainsMatch(trig.Triggers[i], predicate))
                    return true;
            }
        }
        return false;
    }

    [Fact]
    public void B35_FullDbSweep_AllCardUpgradedAndLevelChangedCardsTriggerCleanly()
    {
        var repo = Fx.Repo;
        var smallItemTpl = repo.CardsById.Values.First(c =>
            c.Type == "Item" && c.Size == "Small" && c.Tiers != null && c.Tiers.ContainsKey("Bronze") && c.Tiers.ContainsKey("Silver"));

        int upgradedCardCount = 0;
        int levelAttrCardCount = 0;

        foreach (var tpl in repo.CardsById.Values)
        {
            if (tpl.Type is not ("Item" or "Skill")) continue;
            if (tpl.InternalName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase)) continue;

            bool hasCardUpgraded = tpl.Abilities.Values.Any(ab =>
                ab?.Trigger != null && TriggerContainsMatch(ab.Trigger, n => n.Type == "TTriggerOnCardUpgraded"));
            bool hasLevelChanged = tpl.Abilities.Values.Any(ab =>
                ab?.Trigger != null && TriggerContainsMatch(ab.Trigger, n =>
                    n.Type == "TTriggerOnPlayerLeveledUp" ||
                    (n.Type == "TTriggerOnPlayerAttributeChanged" &&
                     string.Equals(n.AttributeType, "Level", StringComparison.OrdinalIgnoreCase))));

            if (hasCardUpgraded)
            {
                string hero = tpl.Heroes.FirstOrDefault(h => !string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase)) ?? HeroNames.Pygmalien;
                var p = new PlayerState("p_upg", "Upg", hero, 500, 20, 30, 6) { Day = 4, Hour = 2 };
                var card = new CardInstance(tpl, tpl.DefaultTier, instanceId: "upg_self");
                if (tpl.Type == "Skill")
                    p.Skills.Add(card);
                else
                    Assert.True(p.Hand.TryAddAuto(card));

                // 放 1 张可升级伴随小卡供目标指向自身或他卡升阶使用
                var helper = new CardInstance(smallItemTpl, CardTier.Bronze, instanceId: "upg_helper");
                p.Hand.TryAddAuto(helper);
                if (card.CanUpgrade())
                    card.TryUpgrade(isTemporary: false);

                var batch = OutOfCombatController.OnCardUpgraded(p, card, repo, new Random(101), isFusion: false);
                Assert.NotNull(batch);
                upgradedCardCount++;
            }

            if (hasLevelChanged)
            {
                string hero = tpl.Heroes.FirstOrDefault(h => !string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase)) ?? HeroNames.Pygmalien;
                var p = new PlayerState("p_lvl", "Lvl", hero, 500, 20, 30, 6) { Day = 4, Hour = 2, Level = 2 };
                var card = new CardInstance(tpl, tpl.DefaultTier, instanceId: "lvl_self");
                if (tpl.Type == "Skill")
                    p.Skills.Add(card);
                else
                    Assert.True(p.Hand.TryAddAuto(card));

                var helper = new CardInstance(smallItemTpl, CardTier.Bronze, instanceId: "lvl_helper");
                p.Hand.TryAddAuto(helper);

                var batch = OutOfCombatController.OnPlayerLeveledUp(p, repo, new Random(102), newLevel: 2);
                Assert.Contains(batch.TriggeredAbilityLogs, log =>
                    log.StartsWith(tpl.InternalName + ":", StringComparison.OrdinalIgnoreCase));
                levelAttrCardCount++;
            }
        }

        Assert.True(upgradedCardCount >= 19, $"全库应至少校验 19 张 TTriggerOnCardUpgraded 卡，实际 {upgradedCardCount}");
        Assert.True(levelAttrCardCount >= 5, $"全库应至少校验 5 张 Level 升级监听卡，实际 {levelAttrCardCount}");
    }

    // ── B36：丛林神庙（Jungle Temple Expedition）战败退场、拆包 BoardOverridden 与 Fates 联动回归 ──

    [Fact]
    public void B36_JungleTemple_All12CombatEncounters_DefeatDealsExitStep_AndCleanlyExitsTemple()
    {
        var templeCombats = new (string CombatId, uint Hour, string Variant, string RepSetId, string ExpectedExitStepId)[]
        {
            // Hour 2 Traps (9)
            ("14854ca0-bd1f-4f63-951b-97c1afb3af3b", 2, "Fiery",    CardPool.ReplacementSetJungleFieryId,    "d1983019-4cc5-46b8-a58a-7ad288257c65"), // Blowguns (Fiery)
            ("7570c77c-7d47-4ab2-ab33-a140bcdf4b70", 2, "Toxic",    CardPool.ReplacementSetJungleToxicId,    "d1983019-4cc5-46b8-a58a-7ad288257c65"), // Blowguns (Toxic)
            ("9283b658-2d0b-4c0a-8e62-b185a8ac6ad0", 2, "Obsidian", CardPool.ReplacementSetJungleObsidianId, "d1983019-4cc5-46b8-a58a-7ad288257c65"), // Blowguns (Obsidian)
            ("16a97acb-0b8c-4d04-b30a-c861a52a82e2", 2, "Fiery",    CardPool.ReplacementSetJungleFieryId,    "0b9d5868-5ea5-4507-8faf-1654dda11c08"), // Caltrops (Fiery)
            ("e915e6f0-93c1-46cc-a546-3867f192bb17", 2, "Toxic",    CardPool.ReplacementSetJungleToxicId,    "0b9d5868-5ea5-4507-8faf-1654dda11c08"), // Caltrops (Toxic)
            ("967508d9-5c1b-4084-a445-23e53a3839bc", 2, "Obsidian", CardPool.ReplacementSetJungleObsidianId, "0b9d5868-5ea5-4507-8faf-1654dda11c08"), // Caltrops (Obsidian)
            ("3b0b8b93-75bd-4a2d-8001-1cb8171e71bb", 2, "Fiery",    CardPool.ReplacementSetJungleFieryId,    "5cf18aa5-668c-45df-83f6-25021fc3ae93"), // Boulder (Fiery)
            ("374416cd-89ed-451d-a131-e3839400432e", 2, "Toxic",    CardPool.ReplacementSetJungleToxicId,    "5cf18aa5-668c-45df-83f6-25021fc3ae93"), // Boulder (Toxic)
            ("b654d08b-cd50-44af-b92c-ebf189d81547", 2, "Obsidian", CardPool.ReplacementSetJungleObsidianId, "5cf18aa5-668c-45df-83f6-25021fc3ae93"), // Boulder (Obsidian)
            // Hour 4 Bosses (3)
            ("d1dc075f-f5d4-4bb7-9655-55591e123941", 4, "Fiery",    CardPool.ReplacementSetJungleFieryId,    "85a40ccc-9683-4794-8641-65940237da3a"), // Greenheart Guardian
            ("4ce6d441-4aed-455b-b83f-0b057b462515", 4, "Toxic",    CardPool.ReplacementSetJungleToxicId,    "e6b1e201-aaec-438a-93b1-91cef88773a4"), // Mythkeeper
            ("a5103989-fb08-4ac6-a5e8-6a610e0b1d46", 4, "Obsidian", CardPool.ReplacementSetJungleObsidianId, "6b07ed86-6ecd-4044-80cd-7623927355d7"), // Qomatz
        };

        foreach (var (combatId, hour, variant, repSetId, expectedExitId) in templeCombats)
        {
            Assert.True(Fx.Pool.IsAssetValid(combatId), $"神庙战斗 {combatId} 必须通过资产白名单校验");
            Assert.True(Fx.Pool.IsAssetValid(expectedExitId), $"神庙战败退场步骤 {expectedExitId} 必须通过资产白名单校验");

            var (run, engine) = CreateStartedRun(day: 9, hour: hour, healthMax: 50, level: 8, unlockedSlots: 0b11_1111_1111, seed: 95300);
            run.ActiveReplacementSetId = repSetId;
            run.ActiveExpeditionId = CardPool.JungleExpeditionRoomId;
            run.ActiveExpeditionVariant = variant;
            run.CurrentBoardId = JungleBoardId;

            var cbtCard = InjectChoiceEncounter(run, combatId, ECardType.CombatEncounter);
            var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(cbtCard.InstanceId) });
            Assert.Null(fightOut.Error);
            Assert.NotNull(fightOut.Combat);
            Assert.Equal(ECombatantId.Opponent, fightOut.Combat!.Winner);
            Assert.Equal(ERunState.Loot, run.State);
            Assert.True(run.PendingClearExpeditionAfterLoot);
            Assert.Single(run.SelectionSet);

            var exitStep = run.Cards[run.SelectionSet[0]];
            Assert.Equal(Guid.Parse(expectedExitId), exitStep.TemplateId);

            var exitOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(exitStep.InstanceId) });
            Assert.Null(exitOut.Error);
            Assert.Equal(ERunState.Choice, run.State);
            Assert.Equal(hour + 1, run.Hour);
            Assert.Null(run.ActiveReplacementSetId);
            Assert.Null(run.ActiveExpeditionId);
            Assert.Null(run.CurrentBoardId);
            Assert.False(run.PendingClearExpeditionAfterLoot);

            var pkt = exitOut.SecondaryGameSimEvents ?? exitOut.Events;
            Assert.Contains(pkt, e => e is GameSimEventBoardOverridden bo && bo.Board == null && bo.Presentation == null);
            Assert.Contains(pkt, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Choice);
        }
    }

    [Fact]
    public void B36_JungleTemple_DefeatExit_WithHourSpawnSplitAndPendingLevelUp_KeepsBoardOverriddenInStateTransitionPacket()
    {
        // 复现并发拆包吞 BoardOverridden 根因：
        // 场景 A：玩家持有无前置条件的 TTriggerOnHourStarted 产卡物品（如 Fishing Rod/Shovel 等），在神庙 Hour 2 Blowguns 战败后点击 Blowguns Exit：
        //   1) Exit 步骤清掉神庙替换集并在 o.Events 发射 BoardOverridden(null, null)；
        //   2) 随后的 AdvanceHourOrDayCore 推进至 Hour 3 时 OnHourStarted 产卡触发 SplitPendingSpawnedBeforeDeal；
        // 修复后：PreSplitGameSim 严禁夹带 BoardOverridden，BoardOverridden(null, null) 必须被延迟到与 StateTransitioned 同包的 SecondaryGameSimEvents！
        var hourSpawnerTpl = Fx.Repo.CardsById.Values.First(c =>
            c.Type == "Item" &&
            !c.InternalName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase) &&
            Fx.Pool.IsAssetValid(c.Id) &&
            c.Abilities.Values.Any(ab =>
                ab?.Trigger?.Type == "TTriggerOnHourStarted" &&
                ab.Action?.Type == "TActionGameSpawnCards" &&
                (ab.Prerequisites == null || ab.Prerequisites.Count == 0)));

        var (runA, engineA) = CreateStartedRun(
            hero: EHero.Vanessa,
            day: 9,
            hour: 2,
            healthMax: 50,
            level: 8,
            xp: 0,
            unlockedSlots: 0b11_1111_1111,
            seed: 95301);

        runA.ActiveReplacementSetId = CardPool.ReplacementSetJungleFieryId;
        runA.ActiveExpeditionId = CardPool.JungleExpeditionRoomId;
        runA.ActiveExpeditionVariant = "Fiery";
        runA.CurrentBoardId = JungleBoardId;
        AddOwnedItem(runA, hourSpawnerTpl.Id, ShopEngine.ParseTier(hourSpawnerTpl.DefaultTier.ToString()), EInventorySection.Hand, EContainerSocketId.Socket_0);

        var trapA = InjectChoiceEncounter(runA, "14854ca0-bd1f-4f63-951b-97c1afb3af3b", ECardType.CombatEncounter);
        var fightOutA = engineA.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(trapA.InstanceId) });
        Assert.Null(fightOutA.Error);
        Assert.Equal(ERunState.Loot, runA.State);

        var exitStepA = runA.Cards[runA.SelectionSet[0]];
        var exitOutA = engineA.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(exitStepA.InstanceId) });
        Assert.Null(exitOutA.Error);

        Assert.Null(runA.ActiveReplacementSetId);
        Assert.Null(runA.CurrentBoardId);
        Assert.Equal(ERunState.Choice, runA.State);
        Assert.Equal(3u, runA.Hour);

        // B052-2 (A3)：退回 Hour 3 Choice 时不提前触发 OnHourStarted，BoardOverridden(null, null) 与 StateTransitioned(Choice) 同包送达
        var exitTransitionEventsA = exitOutA.SecondaryGameSimEvents ?? exitOutA.Events;
        if (exitOutA.PreSplitGameSim != null)
            Assert.DoesNotContain(exitOutA.PreSplitGameSim.Events, e => e is GameSimEventBoardOverridden);
        Assert.DoesNotContain(exitOutA.Events, e => e is GameSimEventCardSpawned);
        Assert.Contains(exitTransitionEventsA, e => e is GameSimEventBoardOverridden bo && bo.Board == null && bo.Presentation == null);
        Assert.Contains(exitTransitionEventsA, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Choice);
        Assert.DoesNotContain(runA.SelectionSet, id =>
            runA.Cards[id].TemplateId == Guid.Parse("a1d43a69-6798-41a2-b356-211a726eee9d")); // 不得误入 Temple Vault

        // 在 Hour 3 Choice 点选具体遭遇时才触发 OnHourStarted 产卡并拆包
        var pickH3 = runA.SelectionSet.Select(id => runA.Cards[id]).FirstOrDefault(c => c.Type != ECardType.CombatEncounter)
                  ?? runA.SelectionSet.Select(id => runA.Cards[id]).First();
        var enterH3Out = engineA.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pickH3.InstanceId) });
        Assert.Null(enterH3Out.Error);
        bool spawnedOnChoicePick = (enterH3Out.PreSplitGameSim?.Events.Any(e => e is GameSimEventCardSpawned) ?? false)
                                || (enterH3Out.CombatSpawnSim?.Events.Any(e => e is GameSimEventCardSpawned) ?? false)
                                || enterH3Out.Events.Any(e => e is GameSimEventCardSpawned);
        Assert.True(spawnedOnChoicePick, "在 Choice 点选 Hour 3 遭遇时应触发 TTriggerOnHourStarted 产卡");

        // 场景 B：神庙战败因对野怪造成部分伤害获得 XP 升级（Money Tree 产 Spare Change 且 PendingLevelUp == true），
        // 点击 Blowguns Exit 后顺畅进入 LevelUp 并同包携带 BoardOverridden(null, null)，选完升级进入 Hour 3 常规 Choice
        var (runB, engineB) = CreateStartedRun(
            hero: EHero.Pygmalien,
            day: 9,
            hour: 2,
            healthMax: 100,
            level: 8,
            xp: Math.Max(0, Fx.Mode.ExperiencePerLevel - 1),
            unlockedSlots: 0b11_1111_1111,
            seed: 95304);
        runB.ActiveReplacementSetId = CardPool.ReplacementSetJungleFieryId;
        runB.ActiveExpeditionId = CardPool.JungleExpeditionRoomId;
        runB.ActiveExpeditionVariant = "Fiery";
        runB.CurrentBoardId = JungleBoardId;
        AddOwnedItem(runB, MoneyTreeId, ETier.Gold, EInventorySection.Stash, EContainerSocketId.Socket_0);
        // 选用纯伤害 1 弹药小型武器 Grenade（3.5s 打出 1050/1925 >50% 伤害后耗尽弹药，且 6s 怪物齐射必秒 100 HP 玩家），保证稳拿 >=1 XP 升级且必败
        var wpnEntryB = AddOwnedItem(runB, "2fcdf96f-e1c4-45cd-8efd-0b8352267483", ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_3);
        wpnEntryB.CoreCard!.ModifyAttribute("DamageAmount", "Set", 1050, DurationTarget.Permanent);
        wpnEntryB.CoreCard.ModifyAttribute("CooldownMax", "Set", 3500, DurationTarget.Permanent);
        wpnEntryB.CoreCard.ModifyAttribute("CritChance", "Set", 0, DurationTarget.Permanent);
        wpnEntryB.CoreCard.ModifyAttribute("AmmoMax", "Set", 1, DurationTarget.Permanent);
        wpnEntryB.CoreCard.ModifyAttribute("Ammo", "Set", 1, DurationTarget.Permanent);
        runB.SyncEntryFromCoreCardAndDiff(wpnEntryB, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);

        var trapB = InjectChoiceEncounter(runB, "14854ca0-bd1f-4f63-951b-97c1afb3af3b", ECardType.CombatEncounter);
        var fightOutB = engineB.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(trapB.InstanceId) });
        Assert.Null(fightOutB.Error);
        Assert.Equal(ECombatantId.Opponent, fightOutB.Combat!.Winner);
        Assert.Equal(9, runB.PlayerAttributes[EPlayerAttributeType.Level]);
        Assert.True(runB.PendingLevelUp);
        Assert.Equal(ERunState.Loot, runB.State);

        var exitStepB = runB.Cards[runB.SelectionSet[0]];
        var exitOutB = engineB.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(exitStepB.InstanceId) });
        Assert.Null(exitOutB.Error);
        Assert.Null(runB.ActiveReplacementSetId);
        Assert.Null(runB.CurrentBoardId);
        Assert.Equal(ERunState.LevelUp, runB.State);
        var pktB = exitOutB.SecondaryGameSimEvents ?? exitOutB.Events;
        Assert.Contains(pktB, e => e is GameSimEventBoardOverridden bo && bo.Board == null && bo.Presentation == null);
        Assert.Contains(pktB, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.LevelUp);

        var lvlChoice = runB.Cards[runB.SelectionSet[0]];
        var lvlPick = engineB.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(lvlChoice.InstanceId) });
        Assert.Null(lvlPick.Error);
        for (int guard = 0; guard < 4 && runB.State == ERunState.Encounter; guard++)
        {
            var exitSubOut = engineB.Handle(new ExitCurrentStateCommand());
            if (exitSubOut.Error != null && runB.SelectionSet.Count > 0)
            {
                var subOut = engineB.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(runB.Cards[runB.SelectionSet[0]].InstanceId) });
                Assert.Null(subOut.Error);
            }
            else
            {
                Assert.Null(exitSubOut.Error);
            }
        }
        Assert.Equal(ERunState.Choice, runB.State);
        Assert.Equal(3u, runB.Hour);
        Assert.DoesNotContain(runB.SelectionSet, id =>
            runB.Cards[id].TemplateId == Guid.Parse("a1d43a69-6798-41a2-b356-211a726eee9d"));
    }

    [Fact]
    public void B36_JungleTemple_DefeatTriggeringFates_ExitsTempleAndResetsBoardOverrideCleanly()
    {
        // 玩家在神庙 Hour 2 战败且当前声望 <= FatesSpawnAtOrBelowPrestige（例如自定义/PvE扣声望场景），触发 Fates 濒死救援：
        // 必须同步退出神庙替换集与棋盘覆盖，离开 Fates 后平滑回到正常 Hour 3 Choice，绝不锁回神庙或卡死棋盘！
        var customMode = new GameModeConfig
        {
            Id = Fx.Mode.Id,
            StartingHealth = Fx.Mode.StartingHealth,
            StartingGold = Fx.Mode.StartingGold,
            StartingIncome = Fx.Mode.StartingIncome,
            ExperiencePerHour = Fx.Mode.ExperiencePerHour,
            ExperiencePerLevel = Fx.Mode.ExperiencePerLevel,
            HoursInADay = Fx.Mode.HoursInADay,
            PrestigeInitial = Fx.Mode.PrestigeInitial,
            PrestigeMax = Fx.Mode.PrestigeMax,
            PrestigeLossFromMonsters = 5,
            FatesTemplateId = FatesEncounterId,
            FatesSpawnAtOrBelowPrestige = 0,
            FatesAfterPrestige = 1,
            NumCarpetSocketsUnlockPerLevel = Fx.Mode.NumCarpetSocketsUnlockPerLevel,
        };

        var run = new RunState
        {
            RunId = "p2_fates_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            Day = 9,
            Hour = 2,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            ActiveReplacementSetId = CardPool.ReplacementSetJungleObsidianId,
            ActiveExpeditionId = CardPool.JungleExpeditionRoomId,
            ActiveExpeditionVariant = "Obsidian",
            CurrentBoardId = JungleBoardId,
            CustomRules = new CustomRunRuleSet(),
            RngSeed = 95302,
        };
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 30;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 50;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 50;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 2; // 扣 5 点跌到 0 -> 触发 Fates
        run.PlayerAttributes[EPlayerAttributeType.Level] = 8;

        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, customMode, Fx.Repo, Fx.Ghosts);
        typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone))!.SetValue(engine, true);

        var trap = InjectChoiceEncounter(run, "9283b658-2d0b-4c0a-8e62-b185a8ac6ad0", ECardType.CombatEncounter); // Blowguns (Obsidian)
        var fightOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(trap.InstanceId) });
        Assert.Null(fightOut.Error);
        Assert.NotNull(fightOut.Combat);
        Assert.Equal(ECombatantId.Opponent, fightOut.Combat!.Winner);
        Assert.True(run.FatesUsed);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(FatesEncounterId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);

        // 关键验收 1：进入 Fates 时已对称清理神庙替换集与棋盘覆盖，并在 CombatDespawnSim 同包发 BoardOverridden(null, null) + StateTransitioned
        Assert.Null(run.ActiveReplacementSetId);
        Assert.Null(run.ActiveExpeditionId);
        Assert.Null(run.CurrentBoardId);
        Assert.Contains(fightOut.CombatDespawnSim!.Events, e => e is GameSimEventBoardOverridden bo && bo.Board == null && bo.Presentation == null);
        Assert.Contains(fightOut.CombatDespawnSim.Events, e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Encounter);

        // 关键验收 2：从 Fates 选一项退出后，正常进入常规 Hour 3 Choice，而非被锁回 Temple Vault
        var fatesChoice = run.Cards[run.SelectionSet[0]];
        var fatesOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(fatesChoice.InstanceId) });
        Assert.Null(fatesOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3u, run.Hour);
        Assert.Null(run.CurrentBoardId);
        Assert.DoesNotContain(run.SelectionSet, id =>
            run.Cards[id].TemplateId == Guid.Parse("7a6ce8eb-3098-403f-96d4-faa47048272b")); // 不得误入 Temple Vault (Obsidian)
    }
}
