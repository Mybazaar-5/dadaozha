using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

public class MultiEnchantmentRegressionTests
{
    private readonly ITestOutputHelper _out;
    private static readonly Lazy<GameDataRepository> SharedRepo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    public MultiEnchantmentRegressionTests(ITestOutputHelper output) => _out = output;

    private static CardTemplate FindItemWithEnchantments(GameDataRepository repo, params string[] requiredEnchants)
    {
        return repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.Tiers != null
            && c.Tiers.TryGetValue("Gold", out var goldTier)
            && goldTier.Attributes != null
            && goldTier.Attributes.TryGetValue("CooldownMax", out var cd) && cd > 0
            && c.Enchantments != null
            && requiredEnchants.All(e => c.Enchantments.ContainsKey(e)));
    }

    [Fact]
    public void T1_MaxEnchantmentSlots_Calculation_And_PrismaticArmorySummary()
    {
        // Vanilla default: 1
        Assert.Equal(1, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(null, null));
        Assert.Equal(1, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(new CustomRunRuleSet(), Array.Empty<string>()));

        // AllEnchanted mutator only: 2
        var allEnchRules = new CustomRunRuleSet { MutatorIds = new List<string> { MutatorCatalog.AllEnchanted } };
        Assert.Equal(2, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(allEnchRules, Array.Empty<string>()));

        // Prismatic Armory Hextech only: 2 + OpponentRandomBonusEnchantment
        var armoryIds = new[] { "hex_p_prismatic_armory" };
        Assert.Equal(2, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(null, armoryIds));
        var summary = HextechAugmentCatalog.ResolveSummary(armoryIds);
        Assert.Equal(1, summary.ExtraEnchantmentSlots);
        Assert.True(summary.OpponentRandomBonusEnchantment);

        // Both AllEnchanted + Prismatic Armory: 3 (hard cap)
        Assert.Equal(3, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(allEnchRules, armoryIds));
    }

    [Fact]
    public void T2_ApplyEnchantment_FIFO_NewestAtSlot0_OldestDropped_And_TinyExemption()
    {
        var repo = SharedRepo.Value;
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Toxic", "Shielded", "Restorative");

        // 1) Vanilla maxSlots = 1: single slot replacement
        var c1 = new CardInstance(tpl, CardTier.Silver, null, "c1");
        c1.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 1);
        Assert.Equal(new[] { "Fiery" }, c1.GetAllEnchantments());
        c1.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: 1);
        Assert.Equal("Toxic", c1.Enchantment);
        Assert.Empty(c1.ExtraEnchantments);
        Assert.Equal(new[] { "Toxic" }, c1.GetAllEnchantments());

        // 2) maxSlots = 2: newest at Slot 0, previous shifts to Extra[0], oldest drops when full
        var c2 = new CardInstance(tpl, CardTier.Silver, null, "c2");
        c2.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        Assert.Equal(new[] { "Fiery" }, c2.GetAllEnchantments());

        c2.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        Assert.Equal("Toxic", c2.Enchantment);
        Assert.Equal(new[] { "Toxic", "Fiery" }, c2.GetAllEnchantments());
        Assert.Equal(new[] { "Toxic", "Fiery" }, c2.GetAllPermanentEnchantments());

        // Duplicate enchantment should not corrupt slots
        Assert.True(c2.HasEnchantment("Fiery"));
        Assert.True(c2.HasEnchantment("Toxic"));

        // 3rd enchantment drops oldest ("Fiery"), keeps ["Shielded", "Toxic"]
        c2.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        Assert.Equal("Shielded", c2.Enchantment);
        Assert.Equal(new[] { "Shielded", "Toxic" }, c2.GetAllEnchantments());
        Assert.False(c2.HasEnchantment("Fiery"));

        // 3) maxSlots = 3: up to 3, 4th drops oldest
        var c3 = new CardInstance(tpl, CardTier.Gold, null, "c3");
        c3.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        c3.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        c3.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        Assert.Equal(new[] { "Shielded", "Toxic", "Fiery" }, c3.GetAllEnchantments());
        Assert.Equal(3, c3.NonTinyEnchantmentCount);

        c3.ApplyEnchantmentWithSlotLimit("Restorative", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        Assert.Equal(new[] { "Restorative", "Shielded", "Toxic" }, c3.GetAllEnchantments());
        Assert.False(c3.HasEnchantment("Fiery"));

        // 4) Tiny exemption: Tiny NEVER consumes enchantment slots or evicts existing enchantments (on Medium/Large items);
        //    vanilla Small items MUST reject Tiny per Layer 1 CardTagContract.
        var nonSmallTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize != CardSize.Small
            && c.Enchantments != null
            && c.Enchantments.ContainsKey("Fiery")
            && c.Enchantments.ContainsKey("Toxic"));
        var cTiny = new CardInstance(nonSmallTpl, CardTier.Gold, null, "cTiny");
        cTiny.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        cTiny.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        cTiny.ApplyEnchantmentWithSlotLimit("Tiny", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        Assert.True(cTiny.IsTiny);
        Assert.Equal(2, cTiny.NonTinyEnchantmentCount);
        Assert.Equal(new[] { "Toxic", "Fiery" }, cTiny.GetAllEnchantments());

        var smallTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Small
            && c.Enchantments != null
            && c.Enchantments.ContainsKey("Fiery"));
        var cSmallTiny = new CardInstance(smallTpl, CardTier.Gold, null, "cSmallTiny");
        cSmallTiny.TryApplyEnchantmentUnified("Fiery", DurationTarget.Permanent, maxSlots: 2);
        var smallTinyRes = cSmallTiny.TryApplyEnchantmentUnified("Tiny", DurationTarget.Permanent, maxSlots: 2);
        Assert.False(smallTinyRes.Applied);
        Assert.Equal("tiny_rejected_small_item", smallTinyRes.RejectedReason);
        Assert.False(cSmallTiny.IsTiny);
        Assert.Equal(new[] { "Fiery" }, cSmallTiny.GetAllEnchantments());
    }

    [Fact]
    public void T3_Combat_DualEnchantments_FireIndependently_NoIcdOrParamCollision()
    {
        var repo = SharedRepo.Value;
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Toxic");
        var p1 = new PlayerState("p1", "P1", "Vanessa", 5000) { Day = 5, Hour = 1, MaxEnchantmentSlots = 2 };
        var p2 = new PlayerState("p2", "P2", "Dooley", 5000) { Day = 5, Hour = 1, MaxEnchantmentSlots = 1 };

        var card = new CardInstance(tpl, CardTier.Gold, null, "dual_item_1");
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        card.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        Assert.Equal(new[] { "Toxic", "Fiery" }, card.GetAllEnchantments());
        Assert.True(p1.Hand.TryAddAuto(card));

        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 42, recordEvents: true);
        var burnEvents = sim.Events.Where(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "dual_item_1").ToList();
        var poisonEvents = sim.Events.Where(e => e.Type == CombatEventType.PoisonApplied && e.SourceCardInstanceId == "dual_item_1").ToList();

        _out.WriteLine($"Card={tpl.Id} ({tpl.Id}): burnEvents={burnEvents.Count}, poisonEvents={poisonEvents.Count}");
        Assert.True(burnEvents.Count >= 1, $"Expected Fiery enchantment to apply Burn, got 0 events for {tpl.Id}");
        Assert.True(poisonEvents.Count >= 1, $"Expected Toxic enchantment to apply Poison, got 0 events for {tpl.Id}");

        // Verify CloneForCombat / ResetForCombat kept permanent extra enchantments intact
        Assert.Equal(new[] { "Toxic", "Fiery" }, card.GetAllEnchantments());
        Assert.Equal(new[] { "Toxic", "Fiery" }, card.GetAllPermanentEnchantments());
    }

    [Fact]
    public void T4_Combat_TripleEnchantments_ShieldedRestorativeFiery_AllFire()
    {
        var repo = SharedRepo.Value;
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Shielded", "Restorative");
        var p1 = new PlayerState("p1", "P1", "Vanessa", 5000) { Day = 6, Hour = 1, MaxEnchantmentSlots = 3 };
        var p2 = new PlayerState("p2", "P2", "Dooley", 5000) { Day = 6, Hour = 1, MaxEnchantmentSlots = 1 };

        var card = new CardInstance(tpl, CardTier.Diamond, null, "tri_item_1");
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        card.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        card.ApplyEnchantmentWithSlotLimit("Restorative", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        Assert.Equal(new[] { "Restorative", "Shielded", "Fiery" }, card.GetAllEnchantments());
        Assert.True(p1.Hand.TryAddAuto(card));

        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 77, recordEvents: true);
        var burnCount = sim.Events.Count(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "tri_item_1");
        var shieldCount = sim.Events.Count(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "tri_item_1");
        var healCount = sim.Events.Count(e => e.Type == CombatEventType.HealApplied && e.SourceCardInstanceId == "tri_item_1");

        _out.WriteLine($"Card={tpl.Id}: burn={burnCount}, shield={shieldCount}, heal={healCount}");
        Assert.True(burnCount >= 1, "Expected Fiery Burn in triple-enchanted item");
        Assert.True(shieldCount >= 1, "Expected Shielded Shield in triple-enchanted item");
        Assert.True(healCount >= 1, "Expected Restorative Heal in triple-enchanted item");
    }

    [Fact]
    public void T5_SnapshotSerializer_Roundtrip_PreservesPermanentExtraEnchantments()
    {
        var repo = SharedRepo.Value;
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Toxic", "Shielded");

        var run = new RunState
        {
            RunId = "run_multi_ench_test",
            Hero = EHero.Vanessa,
            Day = 4,
            Hour = 2,
            State = ERunState.Choice,
            CustomRules = new CustomRunRuleSet { MutatorIds = new List<string> { MutatorCatalog.AllEnchanted } },
        };
        run.ActiveHextechIds.Add("hex_p_prismatic_armory");

        var card = new CardInstance(tpl, CardTier.Gold, null, "snap_card_1");
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        card.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        card.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);

        var entry = new RunState.CardEntry
        {
            InstanceId = card.InstanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        entry.BindAlignedCoreCard(card);
        run.Cards[card.InstanceId] = entry;

        string json = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(json, repo);
        Assert.NotNull(restored);

        var restoredCard = restored!.Cards["snap_card_1"].CoreCard;
        Assert.NotNull(restoredCard);
        Assert.Equal("Shielded", restoredCard!.Enchantment);
        Assert.Equal(new[] { "Shielded", "Toxic", "Fiery" }, restoredCard.GetAllEnchantments());
        Assert.Equal(new[] { "Shielded", "Toxic", "Fiery" }, restoredCard.GetAllPermanentEnchantments());
    }

    [Fact]
    public void T6_ShopEngine_PickRandomLegalEnchantment_ExcludesAllExistingEnchantments()
    {
        var repo = SharedRepo.Value;
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Toxic", "Shielded");
        var rng = new Random(12345);
        var excluded = new[] { "Fiery", "Toxic" };

        for (int i = 0; i < 40; i++)
        {
            var picked = ShopEngine.PickRandomLegalEnchantment(tpl, rng, excluded);
            Assert.NotNull(picked);
            Assert.DoesNotContain(picked!, excluded, StringComparer.OrdinalIgnoreCase);
        }
    }
}
