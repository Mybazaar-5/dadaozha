using System;
using System.IO;
using System.Linq;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

public class V164GroupFeedbackRegressionTests
{
    private readonly ITestOutputHelper _out;
    private static readonly Lazy<GameDataRepository> SharedRepo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    public V164GroupFeedbackRegressionTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Diag_Prosperity_And_SoulOfTheDistrict()
    {
        var repo = SharedRepo.Value;
        var p1 = new PlayerState("p1", "P1", "Pygmalien", 8000) { Day = 12, Hour = 1 };

        var soulTpl = repo.GetCard("d154b0ed-4fe3-4abe-a08c-fbc622a64500")!; // Soul of the District
        var amuletTpl = repo.GetCard("5d637b81-2f68-4b5b-b946-2bd66696f562")!; // Rimestone Amulet
        var prosperityTpl = repo.GetCard("3c42764f-2a89-4fa2-b901-ca2ec127c411")!; // Prosperity

        var soul = new CardInstance(soulTpl, CardTier.Legendary, "Toxic", "soul_1");
        soul.PermanentAdd["SellPrice"] = 100;
        var amulet = new CardInstance(amuletTpl, CardTier.Diamond, "Shielded", "amulet_1");
        amulet.PermanentAdd["SellPrice"] = 50;

        Assert.True(p1.Hand.TryAddAuto(amulet));
        Assert.True(p1.Hand.TryAddAuto(soul));
        p1.Skills.Add(new CardInstance(prosperityTpl, CardTier.Diamond, null, "sk_prosperity"));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 12, 1, repo);

        _out.WriteLine($"Soul HasHiddenTag(Shield)={soul.HasHiddenTag("Shield")}, HasNonAuraAttribute(ShieldApplyAmount)={soul.HasNonAuraAttribute("ShieldApplyAmount")}");
        _out.WriteLine($"Soul BaseShield={soul.BaseAttributes.GetValueOrDefault("ShieldApplyAmount", -999)}, AuraAddShield={soul.AuraAdd.GetValueOrDefault("ShieldApplyAmount", -999)}, TotalShield={soul.GetAttribute("ShieldApplyAmount")}, Poison={soul.GetAttribute("PoisonApplyAmount")}");
        _out.WriteLine($"Amulet BaseShield={amulet.BaseAttributes.GetValueOrDefault("ShieldApplyAmount", -999)}, AuraAddShield={amulet.AuraAdd.GetValueOrDefault("ShieldApplyAmount", -999)}, TotalShield={amulet.GetAttribute("ShieldApplyAmount")}");
        _out.WriteLine($"Total SellPrice: soul={soul.GetAttribute("SellPrice")}, amulet={amulet.GetAttribute("SellPrice")}");

        Assert.Equal(8000 + (int)soul.GetAttribute("SellPrice") + (int)amulet.GetAttribute("SellPrice"), (int)soul.GetAttribute("ShieldApplyAmount"));
    }

    [Fact]
    public void Diag_RunEngine_Prosperity_And_SoulOfTheDistrict()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "run_prosperity_soul_diag",
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Pygmalien,
            PlayMode = EPlayMode.Unranked,
            RngSeed = 16401,
            MasterSeed = 16401,
        };
        var engine = new RunEngine(run, shared.Pool, shared.CreateMonstersCopy(), shared.LevelUps, shared.Mode, shared.Repo, ghosts: shared.Ghosts);
        Assert.Null(engine.StartRun().Error);
        Assert.Null(engine.Handle(new CheatCommand { Args = ["skipstart"] }).Error);
        Assert.Null(engine.Handle(new CheatCommand { Args = ["slots"] }).Error);

        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 8000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 8000);

        var soulTpl = shared.Repo.GetCard("d154b0ed-4fe3-4abe-a08c-fbc622a64500")!;
        var amuletTpl = shared.Repo.GetCard("5d637b81-2f68-4b5b-b946-2bd66696f562")!;
        var prosperityTpl = shared.Repo.GetCard("3c42764f-2a89-4fa2-b901-ca2ec127c411")!;

        var soulCore = new CardInstance(soulTpl, CardTier.Legendary, "Toxic", "itm_soul") { StartSlot = 0 };
        soulCore.PermanentAdd["SellPrice"] = 200;
        Assert.True(run.HandGrid.TryPlaceOrShift(soulCore, 0));
        var soulEntry = new RunState.CardEntry
        {
            InstanceId = soulCore.InstanceId,
            TemplateId = Guid.Parse(soulTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Large,
            Tier = ETier.Legendary,
            Enchantment = EEnchantmentType.Toxic,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        soulEntry.BindAlignedCoreCard(soulCore);
        run.Cards[soulEntry.InstanceId] = soulEntry;

        var amuletCore = new CardInstance(amuletTpl, CardTier.Diamond, "Shielded", "itm_amulet") { StartSlot = 3 };
        amuletCore.PermanentAdd["SellPrice"] = 100;
        Assert.True(run.HandGrid.TryPlaceOrShift(amuletCore, 3));
        var amuletEntry = new RunState.CardEntry
        {
            InstanceId = amuletCore.InstanceId,
            TemplateId = Guid.Parse(amuletTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Enchantment = EEnchantmentType.Shielded,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
        };
        amuletEntry.BindAlignedCoreCard(amuletCore);
        run.Cards[amuletEntry.InstanceId] = amuletEntry;

        var prospCore = new CardInstance(prosperityTpl, CardTier.Diamond, null, "skl_prosperity");
        var prospEntry = new RunState.CardEntry
        {
            InstanceId = prospCore.InstanceId,
            TemplateId = Guid.Parse(prosperityTpl.Id),
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
        };
        prospEntry.BindAlignedCoreCard(prospCore);
        run.Cards[prospEntry.InstanceId] = prospEntry;

        // 触发一次真实局外动作（移动物品）以驱动 RecalculateAurasAndSyncBoard
        var moveOut = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(amuletEntry.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_4],
        });
        Assert.Null(moveOut.Error);

        int soulShield = soulEntry.Attributes.GetValueOrDefault(ECardAttributeType.ShieldApplyAmount, -1);
        int soulPoison = soulEntry.Attributes.GetValueOrDefault(ECardAttributeType.PoisonApplyAmount, -1);
        int amuletShield = amuletEntry.Attributes.GetValueOrDefault(ECardAttributeType.ShieldApplyAmount, -1);
        int totalVal = soulEntry.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0)
            + amuletEntry.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0);

        _out.WriteLine($"RunEngine: totalVal={totalVal}, soulShield={soulShield}, soulPoison={soulPoison}, amuletShield={amuletShield}");
        Assert.Equal(8000 + totalVal, soulShield);
        Assert.Equal(20 + totalVal, amuletShield);
    }

    [Fact]
    public void Diag_RimestoneAmulet_DoubleIcicle_Vs_IcicleAndGlider()
    {
        var repo = SharedRepo.Value;

        void RunBoard(string label, string leftItemId, string? leftEnch, int expectedOpeningCharges)
        {
            var p1 = new PlayerState("p1", "P1", "Pygmalien", 8000) { Day = 12, Hour = 1 };
            var p2 = new PlayerState("p2", "P2", "Vanessa", 50000) { Day = 12, Hour = 1 };
            p1.Hand.UnlockedMask = 1023;
            p2.Hand.UnlockedMask = 1023;

            var leftTpl = repo.GetCard(leftItemId)!;
            var amuletTpl = repo.GetCard("5d637b81-2f68-4b5b-b946-2bd66696f562")!;
            var icicleTpl = repo.GetCard("e21985a8-fe05-4142-ab65-93c110545ec3")!;
            var soulTpl = repo.GetCard("d154b0ed-4fe3-4abe-a08c-fbc622a64500")!;
            var oppItemTpl = repo.CardsById.Values.First(c => c.Type == "Item" && c.Size == "Small" && c.Tiers != null && c.Tiers.Values.Any(t => t.Attributes.ContainsKey("CooldownMax")));

            var left = new CardInstance(leftTpl, CardTier.Diamond, leftEnch, "left_1");
            var amulet1 = new CardInstance(amuletTpl, CardTier.Diamond, "Shielded", "amulet_1");
            var icicle2 = new CardInstance(icicleTpl, CardTier.Diamond, null, "icicle_2");
            var soul = new CardInstance(soulTpl, CardTier.Diamond, null, "soul_1");

            Assert.True(p1.Hand.TryAddAuto(left));
            Assert.True(p1.Hand.TryAddAuto(amulet1));
            Assert.True(p1.Hand.TryAddAuto(icicle2));
            Assert.True(p1.Hand.TryAddAuto(soul));

            Assert.True(p2.Hand.TryAddAuto(new CardInstance(oppItemTpl, CardTier.Diamond, null, "opp_1")));
            Assert.True(p2.Hand.TryAddAuto(new CardInstance(oppItemTpl, CardTier.Diamond, null, "opp_2")));

            var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 777, recordEvents: true);
            var openingCharges = sim.Events
                .Where(e => e.TimeMs <= 500 && e.Type == CombatEventType.ChargeApplied && e.SourceCardInstanceId == "amulet_1")
                .ToList();
            _out.WriteLine($"=== {label} (dur={sim.DurationMs}ms, openingCharges={openingCharges.Count}) ===");
            foreach (var e in sim.Events.Where(e => e.TimeMs <= 500 && (e.Type is CombatEventType.FreezeApplied or CombatEventType.ChargeApplied or CombatEventType.CardFired)))
            {
                _out.WriteLine($"  t={e.TimeMs}ms {e.Type} src={e.SourceCardInstanceId} tgt={e.TargetCardInstanceId} val={e.Value}");
            }
            Assert.Equal(expectedOpeningCharges, openingCharges.Count);
            if (expectedOpeningCharges >= 2)
            {
                // 官方 CombatSimEffectDelay=250ms 规则：两张开局冻结同时在 t=0ms 触发，霜石护符分两拍（50ms 与 300ms）充能
                Assert.Equal(250, openingCharges[1].TimeMs - openingCharges[0].TimeMs);
            }
        }

        RunBoard("DoubleIcicle", "e21985a8-fe05-4142-ab65-93c110545ec3", null, expectedOpeningCharges: 2);
        RunBoard("IcyStealthGlider+Icicle", "6ab1ee94-ce35-46be-9e38-6e1da374de3e", "Icy", expectedOpeningCharges: 1);
    }

    [Fact]
    public void Contract_PcAndAndroid_CardTooltipGates_SelfHealSymmetric()
    {
        var pcTruthPath = Path.Combine(@"./src\BazaarLauncher\Core\ClientLifecycleTruth.cs");
        Assert.True(File.Exists(pcTruthPath), $"未找到 PC ClientLifecycleTruth.cs: {pcTruthPath}");
        string pcSrc = File.ReadAllText(pcTruthPath);

        // PC 端：TooltipParentComponent._cardTooltipsBlocked 与 SearchOpponentTransition.IsInTransition 均为静态成员
        Assert.Contains("\"IsInTransition\"", pcSrc);
        Assert.Contains("BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static", pcSrc);
        Assert.DoesNotContain("\"_cardTooltipsBlocked\",\n                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance", pcSrc);
        Assert.Contains("CardController.IsAnyCardDragging", pcSrc);
        Assert.Contains("CardController.DraggedCard", pcSrc);

        var androidPatchPath = Path.Combine(@".-android\native-hook\bazaar_compat_patches.hpp");
        if (File.Exists(androidPatchPath))
        {
            string andSrc = File.ReadAllText(androidPatchPath);
            Assert.Contains("Hook_CardController_ShowTooltips", andSrc);
            Assert.Contains("\"B032.CardController.ShowTooltips\"", andSrc);
            Assert.Contains("GetDraggedCardSafe", andSrc);
            Assert.Contains("IsTooltipControllerCanvasVisibleSafe", andSrc);
            Assert.Contains("HideStaleSearchOpponentTransitionIfNonPvpAndroid(\"TapTooltipGuard\")", andSrc);
        }
    }
}