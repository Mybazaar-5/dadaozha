using System.Reflection;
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
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// #92 全库动态附魔（Spirit Diffuser / Experimental Garage / Green Screen / Mystery Flavor）
/// 与战后同步/跨日清理/末帧静音守卫 7 项服务端全链路回归测试。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class DynamicEnchantmentServerRegressionTests
{
    private const string SpiritDiffuserId = "1b79b3e5-5870-48f7-a877-add0721f9ab6";
    private const string ExperimentalGarageId = "d7cf3ee9-c62f-4832-a1cf-463a65043631";
    private const string GreenScreenId = "62c10400-15b2-4e82-9a14-e75077f4d1ef";

    private readonly ITestOutputHelper _output;

    public DynamicEnchantmentServerRegressionTests(ITestOutputHelper output) => _output = output;

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;
    private static CardPool Pool => SharedGameDataFixture.Shared.Pool;
    private static LevelUpTable LevelUps => SharedGameDataFixture.Shared.LevelUps;
    private static GameModeConfig Mode => SharedGameDataFixture.Shared.Mode;

    private static ETier ToWireTier(CardTier tier) => tier switch
    {
        CardTier.Bronze => ETier.Bronze,
        CardTier.Silver => ETier.Silver,
        CardTier.Gold => ETier.Gold,
        CardTier.Diamond => ETier.Diamond,
        CardTier.Legendary => ETier.Legendary,
        _ => ETier.Bronze,
    };

    private static CardTemplate FindEnchantableWeapon(int skip = 0)
    {
        return Repo.AlwaysSpawnableItems
            .Where(c => c.CardSize == CardSize.Small
                && Guid.TryParse(c.Id, out _)
                && c.Enchantments is { Count: >= 6 }
                && c.Enchantments.ContainsKey("Heavy")
                && c.Enchantments.ContainsKey("Fiery")
                && c.Tiers != null
                && c.Tiers.Values.Any(t => t.Attributes.ContainsKey("CooldownMax"))
                && c.Auras.Count == 0)
            .Skip(skip)
            .First();
    }

    private static (RunState Run, RunEngine Engine, PvpGhostPool GhostPool) CreatePvpReadyRun(
        EHero hero = EHero.Vanessa,
        uint day = 6,
        int healthMax = 3000,
        int rngSeed = 20261208)
    {
        var ghostPool = new PvpGhostPool();
        var run = new RunState
        {
            RunId = "dyn_ench_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = 6,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            CustomRules = new CustomRunRuleSet().CloneNormalized(),
            RngSeed = rngSeed,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 50);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, healthMax);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, healthMax);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 6);

        var engine = new RunEngine(
            run,
            Pool,
            SharedGameDataFixture.Shared.CreateMonstersCopy(),
            LevelUps,
            Mode,
            Repo,
            ghostPool);

        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(engine, true);

        return (run, engine, ghostPool);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        CardTemplate tpl,
        string instanceId,
        CardTier tier,
        int slot,
        string? permanentEnchantment = null)
    {
        var core = new CardInstance(tpl, tier, permanentEnchantment, instanceId);
        Assert.True(run.HandGrid.TryPlaceOrShift(core, slot), $"无法放置 {tpl.InternalName} 到槽位 {slot}");

        EEnchantmentType? wireEnch = null;
        if (!string.IsNullOrEmpty(permanentEnchantment) &&
            Enum.TryParse<EEnchantmentType>(permanentEnchantment, true, out var parsed))
        {
            wireEnch = parsed;
        }

        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = ToWireTier(tier),
            Enchantment = wireEnch,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = (EContainerSocketId)core.StartSlot,
            State = ECardState.Alive,
            CoreCard = core,
        };
        run.SyncEntryFromCoreCardAndDiff(entry, Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instanceId] = entry;
        return entry;
    }

    private static void SetupPvpEncounterOnShelf(RunState run, PvpGhostPool.GhostBoard ghost)
    {
        run.PendingPvpGhost = ghost;
        run.State = ERunState.Choice;
        run.Hour = 6;
        run.SelectionSet.Clear();
        foreach (var oldId in run.Cards.Values.Where(c => c.Owner == null).Select(c => c.InstanceId).ToList())
            run.Cards.Remove(oldId);

        Guid pvpGuid = Guid.Parse(ShopEngine.Hour6PvpCardId);
        run.Cards["enc_pvp_test"] = new RunState.CardEntry
        {
            InstanceId = "enc_pvp_test",
            TemplateId = pvpGuid,
            Type = ECardType.PvpEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        run.SelectionSet.Add("enc_pvp_test");
    }

    // =========================================================================
    // 1. 灵能扩散器（Spirit Diffuser, 1b79b3e5）全链路 E2E
    // =========================================================================

    [Fact]
    public void Test1_SpiritDiffuser_E2E_EnchantsInCombat_AndRevertsInDespawnMessage_NoNextCombatLeak()
    {
        var spiritDiffuserTpl = Repo.GetCard(SpiritDiffuserId);
        Assert.NotNull(spiritDiffuserTpl);
        var weaponTpl = FindEnchantableWeapon(0);
        var oppWeaponTpl = FindEnchantableWeapon(1);

        var (run, engine, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 6, healthMax: 3000, rngSeed: 1001);
        var diffuserEntry = AddOwnedItem(run, spiritDiffuserTpl!, "itm_diffuser", CardTier.Gold, slot: 0);
        int nextSlot = diffuserEntry.CoreCard!.StartSlot + diffuserEntry.CoreCard.SlotWidth;
        var weaponEntry = AddOwnedItem(run, weaponTpl, "itm_weapon", CardTier.Silver, slot: nextSlot);

        var oppGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "ghost_diffuser_opp",
            Day = 6,
            Hero = "Vanessa",
            HealthMax = 1500,
            Level = 6,
            Items =
            [
                new PvpGhostPool.GhostItem { TemplateId = oppWeaponTpl.Id, Tier = "Silver", Slot = 0, Width = (int)oppWeaponTpl.CardSize }
            ],
            Skills = [],
        };
        SetupPvpEncounterOnShelf(run, oppGhost);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId("enc_pvp_test") });
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Combat);
        Assert.NotNull(outcome.CombatDespawnSim);

        // 战中确认 Spirit Diffuser 对己方未附魔武器施加了临时附魔
        var combatEnchantEvents = outcome.Combat!.Frames
            .SelectMany(f => f.Events)
            .OfType<CombatSimEventCardEnchanted>()
            .ToList();
        var playerCombatEnch = combatEnchantEvents.FirstOrDefault(e =>
            e.InstanceId == weaponEntry.InstanceId || e.InstanceId == diffuserEntry.InstanceId);
        Assert.NotNull(playerCombatEnch);
        string enchantedPlayerCardId = playerCombatEnch!.InstanceId;
        _output.WriteLine($"[SpiritDiffuser] Combat enchanted={enchantedPlayerCardId} -> {playerCombatEnch.EnchantmentType}");

        // 战后 CombatDespawnSim.Events 必须发射官方原生 GameSimEventCardEnchanted(null, IsReverted=true) 清理客户端残影
        var revertEv = outcome.CombatDespawnSim!.Events
            .OfType<GameSimEventCardEnchanted>()
            .FirstOrDefault(e => e.InstanceId == enchantedPlayerCardId && e.IsReverted);
        Assert.NotNull(revertEv);
        Assert.Null(revertEv!.EnchantmentType);

        // 服务端权威状态保持无附魔，下场战斗绝无残留
        Assert.Null(run.Cards[enchantedPlayerCardId].Enchantment);
        Assert.Null(run.Cards[enchantedPlayerCardId].CoreCard!.Enchantment);

        // 验证移除灵能扩散器后，下一场独立模拟武器全程无附魔残留
        var nextP1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10) { Day = 6, Hour = 6 };
        Assert.True(nextP1.Hand.TryPlaceAtFirstContiguousEmptySlot(run.Cards[weaponEntry.InstanceId].CoreCard!));
        var nextP2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10) { Day = 6, Hour = 6 };
        Assert.True(nextP2.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(oppWeaponTpl, CardTier.Silver, null, "opp_k2")));
        var nextRes = CombatSimulator.Simulate(Repo, nextP1, nextP2, seed: 2002, recordEvents: true);
        Assert.Empty(nextRes.TemporaryEnchantments);
        Assert.Null(run.Cards[weaponEntry.InstanceId].CoreCard!.Enchantment);
    }

    // =========================================================================
    // 2. 实验车库（Experimental Garage, d7cf3ee9）双向全体 + 永久附魔覆写 E2E
    // =========================================================================

    [Fact]
    public void Test2_ExperimentalGarage_BidirectionalAndPermanentOverwrite_RevertsNullAndPreservesHeavy()
    {
        var garageTpl = Repo.GetCard(ExperimentalGarageId);
        Assert.NotNull(garageTpl);

        var w0 = FindEnchantableWeapon(0);
        var w1 = FindEnchantableWeapon(1);
        var w2 = FindEnchantableWeapon(2);
        var w3 = FindEnchantableWeapon(3);
        var oppW = FindEnchantableWeapon(4);

        var (run, engine, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 8, healthMax: 4000, rngSeed: 4242);
        var myGarage = AddOwnedItem(run, garageTpl!, "itm_my_garage", CardTier.Gold, slot: 0);
        int nextSlot = myGarage.CoreCard!.StartSlot + myGarage.CoreCard.SlotWidth;
        var unench1 = AddOwnedItem(run, w0, "itm_unench_1", CardTier.Silver, slot: nextSlot++);
        var unench2 = AddOwnedItem(run, w1, "itm_unench_2", CardTier.Silver, slot: nextSlot++);
        var unench3 = AddOwnedItem(run, w2, "itm_unench_3", CardTier.Silver, slot: nextSlot++);
        var permHeavy = AddOwnedItem(run, w3, "itm_perm_heavy", CardTier.Silver, slot: nextSlot++, permanentEnchantment: "Heavy");

        // 敌方也带实验车库，其 Ab[0] 将我方永久 Heavy 武器临时覆写为其他附魔
        var oppGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "ghost_garage_opp",
            Day = 8,
            Hero = "Vanessa",
            HealthMax = 2000,
            Level = 8,
            Items =
            [
                new PvpGhostPool.GhostItem { TemplateId = garageTpl!.Id, Tier = "Gold", Slot = 0, Width = (int)garageTpl.CardSize },
                new PvpGhostPool.GhostItem { TemplateId = oppW.Id, Tier = "Silver", Slot = 4, Width = (int)oppW.CardSize },
            ],
            Skills = [],
        };
        SetupPvpEncounterOnShelf(run, oppGhost);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId("enc_pvp_test") });
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.CombatDespawnSim);

        var reverts = outcome.CombatDespawnSim!.Events.OfType<GameSimEventCardEnchanted>().Where(e => e.IsReverted).ToList();
        _output.WriteLine($"[ExperimentalGarage] Revert events count={reverts.Count}: " +
            string.Join(", ", reverts.Select(r => $"{r.InstanceId}->{r.EnchantmentType?.ToString() ?? "null"}")));

        // 3 张未附魔卡必须全部收到 (null, IsReverted=true) 且服务端保持 null
        foreach (var entry in new[] { unench1, unench2, unench3 })
        {
            var r = reverts.FirstOrDefault(e => e.InstanceId == entry.InstanceId);
            Assert.NotNull(r);
            Assert.Null(r!.EnchantmentType);
            Assert.Null(run.Cards[entry.InstanceId].Enchantment);
            Assert.Null(run.Cards[entry.InstanceId].CoreCard!.Enchantment);
        }

        // 永久 Heavy 武器被敌方实验车库临时覆写后，必须收到 (Heavy, IsReverted=true) 且服务端完整保留 Heavy
        var heavyRevert = reverts.FirstOrDefault(e => e.InstanceId == permHeavy.InstanceId);
        Assert.NotNull(heavyRevert);
        Assert.Equal(EEnchantmentType.Heavy, heavyRevert!.EnchantmentType);
        Assert.Equal(EEnchantmentType.Heavy, run.Cards[permHeavy.InstanceId].Enchantment);
        Assert.Equal("Heavy", run.Cards[permHeavy.InstanceId].CoreCard!.PermanentEnchantment);
        Assert.Equal("Heavy", run.Cards[permHeavy.InstanceId].CoreCard!.Enchantment);
    }

    // =========================================================================
    // 3. 同步 PvP 后手缓存路径（recordEvents: false + "opp_" 前缀剥离 + 仅还原己方）
    // =========================================================================

    [Fact]
    public void Test3_SyncPvpCanonicalP2_RecordEventsFalse_ProducesTemporaryEnchantmentsAndStripsOppPrefix()
    {
        var spiritDiffuserTpl = Repo.GetCard(SpiritDiffuserId)!;
        var w0 = FindEnchantableWeapon(0);
        var w1 = FindEnchantableWeapon(1);

        // canonicalP1 = "player"，canonicalP2 = "opponent"（带 "opp_" 前缀，模拟同步 PvP 规范模拟缓存命中路径）
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10) { Day = 6, Hour = 6 };
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(w0, CardTier.Silver, null, "p1_weapon")));

        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10) { Day = 6, Hour = 6 };
        Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(spiritDiffuserTpl, CardTier.Gold, null, "opp_p2_diffuser")));
        Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(w1, CardTier.Silver, null, "opp_p2_weapon")));

        // 关键：recordEvents = false 时仍必须完整产出 TemporaryEnchantments
        var simRes = CombatSimulator.Simulate(Repo, p1, p2, seed: 3003, recordTimeline: false, recordEvents: false, syncPermanentChanges: false);
        Assert.NotEmpty(simRes.TemporaryEnchantments);
        Assert.Contains(simRes.TemporaryEnchantments, r =>
            r.OwnerPlayerId == "opponent" &&
            (r.CardInstanceId == "opp_p2_weapon" || r.CardInstanceId == "opp_p2_diffuser"));

        // 为 P2 本地 RunState 构造无 "opp_" 前缀的真实卡，验证仅还原己方且正确剥离前缀
        var (p2Run, p2Engine, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 6);
        var p2Diff = AddOwnedItem(p2Run, spiritDiffuserTpl, "p2_diffuser", CardTier.Gold, slot: 0);
        AddOwnedItem(p2Run, w1, "p2_weapon", CardTier.Silver, slot: p2Diff.CoreCard!.StartSlot + p2Diff.CoreCard.SlotWidth);

        var despawnEvents = new List<IGameSimEvent>();
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        p2Engine.EmitPostCombatTemporaryEnchantmentRevertsWithOwner(
            simRes.TemporaryEnchantments,
            despawnEvents,
            dirty,
            selfSimPlayerId: "opponent",
            stripSimIdPrefix: "opp_");

        var reverts = despawnEvents.OfType<GameSimEventCardEnchanted>().ToList();
        Assert.NotEmpty(reverts);
        Assert.All(reverts, r =>
        {
            Assert.True(r.IsReverted);
            Assert.False(r.InstanceId.StartsWith("opp_", StringComparison.Ordinal));
            Assert.NotEqual("p1_weapon", r.InstanceId);
            Assert.True(p2Run.Cards.ContainsKey(r.InstanceId));
            Assert.Contains(r.InstanceId, dirty);
        });
    }

    // =========================================================================
    // 4. 战中永久附魔/升阶不被 ApplyPostCombatPermanentSync 吞掉且不误发 IsReverted=true
    // =========================================================================

    [Fact]
    public void Test4_PermanentCombatEnchantmentAndUpgrade_NotSwallowed_AndNotClobberedByRevert()
    {
        var w0 = FindEnchantableWeapon(0);
        var (run, engine, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 5);
        var weaponEntry = AddOwnedItem(run, w0, "itm_perm_sync_k", CardTier.Bronze, slot: 0, permanentEnchantment: null);

        // 模拟 SyncPermanentChangesBack 已将永久升阶（Bronze->Silver）与永久附魔（null->Fiery）写回 CoreCard
        weaponEntry.CoreCard!.SetTier(CardTier.Silver, isTemporary: false);
        weaponEntry.CoreCard.ApplyEnchantment("Fiery", DurationTarget.Permanent, preventOverride: false);

        var p1Core = new PlayerState("player", "Tester", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        Assert.True(p1Core.Hand.TryPlaceAtFirstContiguousEmptySlot(weaponEntry.CoreCard));

        var permSync = new PostCombatPermanentSyncResult { Applied = true };
        permSync.UpdatedCards.Add(new CardPermanentSyncDelta
        {
            InstanceId = weaponEntry.InstanceId,
            SourceCard = weaponEntry.CoreCard,
            TierChanged = true,
            NewTier = CardTier.Silver,
            EnchantmentChanged = true,
            NewEnchantment = "Fiery",
        });

        var despawnEvents = new List<IGameSimEvent>();
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        engine.ApplyPostCombatPermanentSync(p1Core, permSync, despawnEvents);

        // 即使同场战斗临时附魔列表也记录了该卡，也不能发射 IsReverted=true 覆盖刚同步的永久附魔
        var tempRecords = new List<CombatTemporaryEnchantmentRecord>
        {
            new()
            {
                OwnerPlayerId = "player",
                CardInstanceId = weaponEntry.InstanceId,
                PreCombatEnchantment = "Fiery",
                LastCombatEnchantment = "Heavy",
            }
        };
        engine.EmitPostCombatTemporaryEnchantmentRevertsWithOwner(tempRecords, despawnEvents, dirty, "player", null);

        var upgradeEv = despawnEvents.OfType<GameSimEventCardUpgraded>().SingleOrDefault(e => e.InstanceId == weaponEntry.InstanceId);
        Assert.NotNull(upgradeEv);
        Assert.Equal(ETier.Silver, upgradeEv!.NewTier);

        var enchEvents = despawnEvents.OfType<GameSimEventCardEnchanted>().Where(e => e.InstanceId == weaponEntry.InstanceId).ToList();
        var singleEnch = Assert.Single(enchEvents);
        Assert.Equal(EEnchantmentType.Fiery, singleEnch.EnchantmentType);
        Assert.False(singleEnch.IsReverted);
        Assert.Equal(EEnchantmentType.Fiery, weaponEntry.Enchantment);
        Assert.Equal(ETier.Silver, weaponEntry.Tier);
    }

    // =========================================================================
    // 5. 绿幕（Green Screen, 62c10400）先临时附魔再临时变形协同还原
    // =========================================================================

    [Fact]
    public void Test5_GreenScreen_TemporaryEnchantAndTemporaryTransform_BothRevertedInDespawnMessage()
    {
        var greenScreenTpl = Repo.GetCard(GreenScreenId);
        var spiritDiffuserTpl = Repo.GetCard(SpiritDiffuserId)!;
        var w0 = FindEnchantableWeapon(0);

        var (run, engine, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 7, healthMax: 3000, rngSeed: 5050);
        var targetEntry = AddOwnedItem(run, w0, "itm_gs_target", CardTier.Silver, slot: 0);

        // 验证当战中源卡同时发生临时变形与临时附魔时，RunEngine 按「先还原临时变形 → 再还原临时附魔」顺序发射完整还原事件
        var tempTransforms = new List<CombatTemporaryTransformRecord>
        {
            new()
            {
                OwnerPlayerId = "player",
                OriginalCardInstanceId = targetEntry.InstanceId,
                OriginalTemplateId = targetEntry.CoreCard!.Template.Id,
                OriginalCardType = "Item",
                OriginalSection = "Hand",
                OriginalSlot = 0,
                TransformedInstanceIds = ["tr_prod_1"],
            }
        };
        var tempEnchants = new List<CombatTemporaryEnchantmentRecord>
        {
            new()
            {
                OwnerPlayerId = "player",
                CardInstanceId = targetEntry.InstanceId,
                PreCombatEnchantment = null,
                LastCombatEnchantment = "Shiny",
            }
        };

        var despawnEvents = new List<IGameSimEvent>();
        var dirty = new HashSet<string>(StringComparer.Ordinal);

        var emitTransformMethod = typeof(RunEngine).GetMethod(
            "EmitPostCombatTemporaryTransformRevertsWithOwner",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(emitTransformMethod);
        emitTransformMethod!.Invoke(engine, [tempTransforms, despawnEvents, dirty, "player", null]);
        engine.EmitPostCombatTemporaryEnchantmentRevertsWithOwner(tempEnchants, despawnEvents, dirty, "player", null);

        int transformRevertIdx = despawnEvents.FindIndex(e => e is GameSimEventCardTransformReverted);
        int enchantRevertIdx = despawnEvents.FindIndex(e =>
            e is GameSimEventCardEnchanted ce && ce.InstanceId == targetEntry.InstanceId && ce.IsReverted);

        Assert.True(transformRevertIdx >= 0, "必须发射 GameSimEventCardTransformReverted");
        Assert.True(enchantRevertIdx > transformRevertIdx, "临时附魔还原必须排在临时变形还原之后");
        var enchEv = (GameSimEventCardEnchanted)despawnEvents[enchantRevertIdx];
        Assert.Null(enchEv.EnchantmentType);
        Assert.Contains(targetEntry.InstanceId, dirty);

        // 同步验证真实 Green Screen + Spirit Diffuser 在核心模拟器内战中附魔追踪正常记录
        if (greenScreenTpl != null)
        {
            var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 2500, unlockedHandSlots: 10) { Day = 7, Hour = 6 };
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(spiritDiffuserTpl, CardTier.Gold, null, "gs_diff")));
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(greenScreenTpl, CardTier.Gold, null, "gs_card")));
            var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 2500, unlockedHandSlots: 10) { Day = 7, Hour = 6 };
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(new CardInstance(w0, CardTier.Silver, null, "gs_opp")));
            var simRes = CombatSimulator.Simulate(Repo, p1, p2, seed: 5051, recordTimeline: false, recordEvents: false, syncPermanentChanges: true);
            Assert.NotEmpty(simRes.TemporaryEnchantments);
        }
    }

    // =========================================================================
    // 6. 神秘口味（Mystery Flavor）跨日清理 + 局外光环重算 + B -> 原永久 A IsReverted=true
    // =========================================================================

    [Fact]
    public void Test6_ClearDayModifiers_RevertsDayEnchantNullAndOverwriteWithIsRevertedTrue_AndRecalculatesAuras()
    {
        // 选取真实含 Fiery 静态 BurnApplyAmount 属性且支持 Heavy 的物品，确保可验证附魔属性与跨日回退
        var fieryAttrItem = Repo.AlwaysSpawnableItems.First(c =>
            c.CardSize == CardSize.Small &&
            Guid.TryParse(c.Id, out _) &&
            c.Enchantments != null &&
            c.Enchantments.ContainsKey("Heavy") &&
            c.Enchantments.TryGetValue("Fiery", out var fData) &&
            fData.Attributes != null &&
            fData.Attributes.TryGetValue("BurnApplyAmount", out double burnVal) && burnVal > 0);

        var (run, engine, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 5);

        // 卡 1：原无附魔，被施加 Day 临时附魔 Fiery（跨日应清回 null, IsReverted=true）
        var cardNullToDay = AddOwnedItem(run, fieryAttrItem, "itm_day_from_null", CardTier.Silver, slot: 0, permanentEnchantment: null);
        // 卡 2：原永久附魔 Heavy，被施加 Day 临时附魔 Fiery 覆写（跨日应回退 Heavy 且 IsReverted=true！）
        var cardPermToDay = AddOwnedItem(run, fieryAttrItem, "itm_day_override_heavy", CardTier.Silver, slot: 1, permanentEnchantment: "Heavy");

        // 施加 Day 临时附魔 + DayTag + DayAdditiveMult，并同步局外状态
        cardNullToDay.CoreCard!.ApplyEnchantment("Fiery", DurationTarget.Day, preventOverride: false);
        cardPermToDay.CoreCard!.ApplyEnchantment("Fiery", DurationTarget.Day, preventOverride: false);
        cardNullToDay.CoreCard.DayTags.Add("Burn");
        cardNullToDay.CoreCard.DayAdditiveMult["BurnApplyAmount"] = 0.5;

        run.SyncAllEntriesFromCoreCardsAndDiff(Repo.GameMode.StandardPrices);
        Assert.Equal(EEnchantmentType.Fiery, cardNullToDay.Enchantment);
        Assert.Equal(EEnchantmentType.Fiery, cardPermToDay.Enchantment);
        int burnWithDayEnch = cardNullToDay.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount, 0);
        Assert.True(burnWithDayEnch > 0, $"Fiery 临时附魔应使 {fieryAttrItem.InternalName} 获得 BurnApplyAmount > 0");

        // 触发跨日清理：必须重算局外光环、清空 DayAdditiveMult/DayTags、并给两张卡都发射 IsReverted=true
        var dayEvents = new List<IGameSimEvent>();
        var clearDayMethod = typeof(RunEngine).GetMethod("ClearDayModifiersOnRun", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(clearDayMethod);
        clearDayMethod!.Invoke(engine, [dayEvents]);

        var enchEv1 = dayEvents.OfType<GameSimEventCardEnchanted>().FirstOrDefault(e => e.InstanceId == cardNullToDay.InstanceId);
        Assert.NotNull(enchEv1);
        Assert.Null(enchEv1!.EnchantmentType);
        Assert.True(enchEv1.IsReverted, "无原附魔的 Day 临时附魔到期必须置 IsReverted=true");
        Assert.Null(cardNullToDay.Enchantment);
        Assert.Empty(cardNullToDay.CoreCard.DayTags);
        Assert.Empty(cardNullToDay.CoreCard.DayAdditiveMult);
        Assert.Equal(0, cardNullToDay.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount, 0));

        var enchEv2 = dayEvents.OfType<GameSimEventCardEnchanted>().FirstOrDefault(e => e.InstanceId == cardPermToDay.InstanceId);
        Assert.NotNull(enchEv2);
        Assert.Equal(EEnchantmentType.Heavy, enchEv2!.EnchantmentType);
        Assert.True(enchEv2.IsReverted, "原永久附魔 Heavy 被 Day 临时附魔覆写后到期回退 Heavy 也必须置 IsReverted=true，避免重播 3 秒附魔动画");
        Assert.Equal(EEnchantmentType.Heavy, cardPermToDay.Enchantment);
        Assert.Equal("Heavy", cardPermToDay.CoreCard.Enchantment);
    }

    // =========================================================================
    // 7. 末帧静音守卫 + 末帧临时 Tags / HiddenTags 清理
    // =========================================================================

    [Fact]
    public void Test7_CombatSimConverter_FinalFrame_NeverEmitsCombatCardEnchanted_AndRestoresTempTags()
    {
        var spiritDiffuserTpl = Repo.GetCard(SpiritDiffuserId)!;
        var w0 = FindEnchantableWeapon(0);
        var w1 = FindEnchantableWeapon(1);

        var (run, _, _) = CreatePvpReadyRun(hero: EHero.Vanessa, day: 6, healthMax: 3000, rngSeed: 7070);
        var diffEntry = AddOwnedItem(run, spiritDiffuserTpl, "itm_ff_diff", CardTier.Gold, slot: 0);
        var weaponEntry = AddOwnedItem(run, w0, "itm_ff_weapon", CardTier.Silver, slot: diffEntry.CoreCard!.StartSlot + diffEntry.CoreCard.SlotWidth);

        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 2500, unlockedHandSlots: 10) { Day = 6, Hour = 6 };
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(diffEntry.CoreCard!));
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(weaponEntry.CoreCard!));

        var oppWeaponCore = new CardInstance(w1, CardTier.Silver, null, "opp_ff_w");
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 2500, unlockedHandSlots: 10) { Day = 6, Hour = 6 };
        Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(oppWeaponCore));

        var oppEntry = new RunState.CardEntry
        {
            InstanceId = "opp_ff_w",
            TemplateId = Guid.Parse(w1.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(w1.Size),
            Tier = ETier.Silver,
            Owner = ECombatantId.Opponent,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            State = ECardState.Alive,
            CoreCard = oppWeaponCore,
        };

        var simRes = CombatSimulator.Simulate(Repo, p1, p2, seed: 7070, recordTimeline: true, recordEvents: true, syncPermanentChanges: true);
        Assert.NotEmpty(simRes.TemporaryEnchantments);

        var p1Map = new Dictionary<string, CardInstance>(StringComparer.Ordinal)
        {
            [diffEntry.InstanceId] = diffEntry.CoreCard!,
            [weaponEntry.InstanceId] = weaponEntry.CoreCard!,
        };
        var p2Map = new Dictionary<string, CardInstance>(StringComparer.Ordinal)
        {
            [oppEntry.InstanceId] = oppWeaponCore,
        };

        var combatSim = CombatSimConverter.ToCombatSim(
            simRes,
            Repo,
            p1Map,
            p2Map,
            [diffEntry, weaponEntry],
            [oppEntry]);

        Assert.NotEmpty(combatSim.Frames);
        var lastFrame = combatSim.Frames[^1];

        // 铁律：末帧清理严禁发射任何 CombatSimEventCardEnchanted（尤其 IsReverted=true），避免 SoundEventListener 误播附魔音效
        Assert.DoesNotContain(lastFrame.Events, e => e is CombatSimEventCardEnchanted);

        // 若战中临时附魔为未永久变更的武器引入了额外 HiddenTags（如 Burn/Poison/Shield），末帧必须复原为战前基线
        var baselineHidden = new HashSet<EHiddenTag>();
        foreach (string rawHt in weaponEntry.CoreCard!.GetAllHiddenTags())
        {
            if (Enum.TryParse<EHiddenTag>(rawHt, true, out var parsed))
                baselineHidden.Add(parsed);
        }
        var weaponId = new InstanceId(weaponEntry.InstanceId);
        HashSet<EHiddenTag> finalObservedHidden = new(baselineHidden);
        foreach (var frame in combatSim.Frames)
        {
            if (frame.CardUpdates.TryGetValue(weaponId, out var cu) && cu.HiddenTags != null)
                finalObservedHidden = new HashSet<EHiddenTag>(cu.HiddenTags);
        }
        Assert.True(
            finalObservedHidden.SetEquals(baselineHidden),
            $"末帧结束后武器 HiddenTags 应还原至战前基线 [{string.Join(",", baselineHidden)}]，实际=[{string.Join(",", finalObservedHidden)}]");
    }
}
