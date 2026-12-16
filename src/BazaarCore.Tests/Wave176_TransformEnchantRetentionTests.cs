using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;

namespace BazaarCore.Tests;

/// <summary>
/// BUG-N08（Wave 17.6）红→绿行为单测：
/// 验证 TSpawnBehaviorInheritEnchantment(Inherits=false) 在 TActionCardTransform / TActionCardTransformDestroyed 中的精确边界：
/// 1. 他卡转化（!ReferenceEquals(card, sourceCard)，如 Assembly Line / Recycling Bin / Blender / Hacksaw）：
///    仅禁止从转化器 sourceCard 自身外泄附魔，而被转化目标 card 自身合法主/副附魔必须完整保留；
/// 2. 反向防泄露：无附魔目标在附魔转化器（如 Heavy Assembly Line / Fiery Recycling Bin）旁转化时，绝不继承转化器自身附魔；
/// 3. 自身变形（ReferenceEquals(card, sourceCard)，如 Abducted Cow / Box of Fireworks）：
///    继续严格遵守 Inherits=false，不继承自身附魔。
/// </summary>
public sealed class Wave176_TransformEnchantRetentionTests : IClassFixture<SharedGameDataFixture>
{
    private const string AssemblyLineId = "85a8c6f1-b74e-49f3-817b-680112b69ac0";
    private const string TankyAnkyId = "2aaf673d-b44d-4e50-95c2-939bedb07184";
    private const string RecyclingBinId = "8f6eebd6-db14-48f8-9407-5962772e7dec";
    private const string BlenderId = "0b13735f-7382-460d-a054-710e1a2a3799";
    private const string HacksawId = "d50bb808-14f8-4554-950d-d0630899ba85";
    private const string AbductedCowId = "03f90f0b-088f-453d-bbf7-ebb5e777afe2";
    private const string BoxOfFireworksId = "6f65b541-ec4e-4475-8ca1-fa8546aa2477";

    private readonly SharedGameDataFixture _fx;

    public Wave176_TransformEnchantRetentionTests(SharedGameDataFixture fx)
    {
        _fx = fx;
    }

    private static bool SupportsEnchantment(CardTemplate tpl, string enchantment)
        => tpl.Enchantments != null
           && tpl.Enchantments.Keys.Any(k => string.Equals(k, enchantment, StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData(CardSize.Small)]  // Small -> 1 Small (Ab 0)
    [InlineData(CardSize.Medium)] // Medium -> 1 Medium (Ab 1) 或 2 Small (Ab 9)
    [InlineData(CardSize.Large)]  // Large Tanky Anky -> 1 Large (Ab 2) / 1M+1S (Ab 10) / 3 Small (Ab 11)
    public void AssemblyLine_TransformsDeadlyLeftItem_RetainsTargetDeadlyEnchantment(CardSize targetSize)
    {
        var repo = _fx.Repo;
        var assemblyTpl = repo.GetCard(AssemblyLineId)!;
        CardTemplate targetTpl = targetSize == CardSize.Large
            ? repo.GetCard(TankyAnkyId)!
            : repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == targetSize
                && c.DefaultTier != CardTier.Legendary
                && SupportsEnchantment(c, "Deadly"));
        Assert.NotNull(assemblyTpl);
        Assert.NotNull(targetTpl);

        int targetWidth = targetSize switch { CardSize.Large => 3, CardSize.Medium => 2, _ => 1 };
        var seenSpawnCounts = new HashSet<int>();

        // Assembly Line 战后由 Ab 7/8 掷 1..6 骰子决定拆格方案（总宽恒等于 targetWidth），多 seed 覆盖全部拆格分支
        for (int seed = 1; seed <= 24; seed++)
        {
            var player = new PlayerState("p1", "P1", HeroNames.Dooley, 2000, 10, 10, 10);
            var targetItem = new CardInstance(targetTpl, CardTier.Diamond, enchantment: "Deadly");
            var assemblyLine = new CardInstance(assemblyTpl, CardTier.Diamond, enchantment: null);

            Assert.True(player.Stash.TryPlaceOrShift(targetItem, 0));
            Assert.True(player.Stash.TryPlaceOrShift(assemblyLine, targetWidth));

            OutOfCombatController.OnFightEnded(player, "PvP", "Victory", repo, new Random(20261200 + seed));

            Assert.True(targetItem.IsTransformed, $"左侧 {targetTpl.InternalName} 应在战后被 Assembly Line 转化");
            Assert.DoesNotContain(targetItem, player.Stash.Cards);

            var spawned = player.Stash.Cards
                .Where(c => !ReferenceEquals(c, assemblyLine))
                .ToList();
            Assert.NotEmpty(spawned);
            Assert.Equal(targetWidth, spawned.Sum(c => c.SlotWidth));
            seenSpawnCounts.Add(spawned.Count);

            foreach (var card in spawned)
            {
                if (SupportsEnchantment(card.Template, "Deadly"))
                {
                    Assert.True(
                        card.HasEnchantment("Deadly"),
                        $"Assembly Line 转化 Deadly {targetTpl.InternalName} 产出的兼容新卡 {card.Template.InternalName} 必须保留 Deadly 附魔，实际={card.Enchantment ?? "<null>"}");
                }
            }
        }

        // 确保 Large 完整覆盖 1 变 1、1 变 2、1 变 3 全部三种拆格分支，Medium 覆盖 1 变 1 与 1 变 2
        if (targetSize == CardSize.Large)
        {
            Assert.Contains(1, seenSpawnCounts);
            Assert.Contains(2, seenSpawnCounts);
            Assert.Contains(3, seenSpawnCounts);
        }
        else if (targetSize == CardSize.Medium)
        {
            Assert.Contains(1, seenSpawnCounts);
            Assert.Contains(2, seenSpawnCounts);
        }
    }

    [Fact]
    public void AssemblyLine_TransformsMultiEnchantedTankyAnky_RetainsAllCompatibleEnchantments()
    {
        var repo = _fx.Repo;
        var assemblyTpl = repo.GetCard(AssemblyLineId)!;
        var ankyTpl = repo.GetCard(TankyAnkyId)!;

        var player = new PlayerState("p1", "P1", HeroNames.Dooley, 2000, 10, 10, 10)
        {
            MaxEnchantmentSlots = 2,
        };
        var anky = new CardInstance(ankyTpl, CardTier.Diamond, enchantment: "Fiery");
        anky.TryApplyEnchantmentUnified("Deadly", DurationTarget.Permanent, maxSlots: 2, preventOverride: false);
        Assert.True(anky.HasEnchantment("Fiery") && anky.HasEnchantment("Deadly"));

        var assemblyLine = new CardInstance(assemblyTpl, CardTier.Diamond, enchantment: null);
        assemblyLine.ModifyAttribute("Custom_0", "Set", 6, DurationTarget.Permanent);

        Assert.True(player.Stash.TryPlaceOrShift(anky, 0));
        Assert.True(player.Stash.TryPlaceOrShift(assemblyLine, 3));

        OutOfCombatController.OnFightEnded(player, "PvP", "Victory", repo, new Random(88));

        var spawned = player.Stash.Cards.Where(c => !ReferenceEquals(c, assemblyLine)).ToList();
        Assert.NotEmpty(spawned);
        Assert.Equal(3, spawned.Sum(c => c.SlotWidth));
        foreach (var card in spawned)
        {
            if (SupportsEnchantment(card.Template, "Deadly"))
                Assert.True(card.HasEnchantment("Deadly"), $"{card.Template.InternalName} 应保留 Deadly");
            if (SupportsEnchantment(card.Template, "Fiery"))
                Assert.True(card.HasEnchantment("Fiery"), $"{card.Template.InternalName} 应保留 Fiery");
        }
    }

    [Fact]
    public void OtherCardTransformers_RecyclingBin_Blender_Hacksaw_RetainTargetEnchantment()
    {
        var repo = _fx.Repo;

        // 1) Recycling Bin（Ab 0：TTargetCardTriggerSource，转化带 Fiery 附魔的 Small Potion）
        {
            var binTpl = repo.GetCard(RecyclingBinId)!;
            var potionTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && c.DefaultTier != CardTier.Legendary
                && c.Tags.Contains("Potion", StringComparer.OrdinalIgnoreCase)
                && SupportsEnchantment(c, "Fiery"));

            var player = new PlayerState("p1", "P1", HeroNames.Mak, 2000, 10, 10, 10);
            var bin = new CardInstance(binTpl, CardTier.Diamond, enchantment: null);
            var potion = new CardInstance(potionTpl, CardTier.Gold, enchantment: "Fiery");
            Assert.True(player.Hand.TryPlaceOrShift(bin, 0));
            Assert.True(player.Hand.TryPlaceOrShift(potion, 2));

            var transformed = new List<CardInstance>();
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, player, null, new Random(17))
            {
                SelfCard = bin,
                TriggerSourceCard = potion,
                OnCardTransformed = (_, _, rep) => transformed.Add(rep),
            };
            Assert.True(AbilityExecutor.ExecuteAction(binTpl.Abilities["0"].Action, bin, ctx));
            Assert.NotEmpty(transformed);
            foreach (var rep in transformed)
            {
                if (SupportsEnchantment(rep.Template, "Fiery"))
                    Assert.True(rep.HasEnchantment("Fiery"), $"Recycling Bin 转化 Fiery 药水产出 {rep.Template.InternalName} 必须保留 Fiery，实际={rep.Enchantment ?? "<null>"}");
            }
        }

        // 2) Blender（Ab 0：TTargetCardRandom SelfNeighbors，转化相邻带 Turbo 附魔的 Small 物品）
        {
            var blenderTpl = repo.GetCard(BlenderId)!;
            var smallTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && c.DefaultTier != CardTier.Legendary
                && !string.Equals(c.Id, "8307efa3-97b6-4645-a3cb-de4930880ef4", StringComparison.OrdinalIgnoreCase)
                && SupportsEnchantment(c, "Turbo"));

            var player = new PlayerState("p1", "P1", HeroNames.Jules, 2000, 10, 10, 10);
            var sideSmall = new CardInstance(smallTpl, CardTier.Gold, enchantment: "Turbo");
            var target = new CardInstance(smallTpl, CardTier.Gold, enchantment: "Turbo");
            var blender = new CardInstance(blenderTpl, CardTier.Diamond, enchantment: null);
            Assert.True(player.Hand.TryPlaceOrShift(sideSmall, 0));
            Assert.True(player.Hand.TryPlaceOrShift(target, 1));
            Assert.True(player.Hand.TryPlaceOrShift(blender, 2));

            var transformed = new List<CardInstance>();
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, player, null, new Random(19))
            {
                SelfCard = blender,
                OnCardTransformed = (_, _, rep) => transformed.Add(rep),
            };
            Assert.True(AbilityExecutor.ExecuteAction(blenderTpl.Abilities["0"].Action, blender, ctx));
            Assert.NotEmpty(transformed);
            foreach (var rep in transformed)
            {
                if (SupportsEnchantment(rep.Template, "Turbo"))
                    Assert.True(rep.HasEnchantment("Turbo"), $"Blender 转化 Turbo 相邻小物品产出 {rep.Template.InternalName} 必须保留 Turbo，实际={rep.Enchantment ?? "<null>"}");
            }
        }

        // 3) Hacksaw（Ab 1：TTargetCardRandom OpponentHand Medium，转化敌方带 Heavy 附魔的中型物品）
        {
            var hacksawTpl = repo.GetCard(HacksawId)!;
            var medTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Medium
                && c.DefaultTier != CardTier.Legendary
                && SupportsEnchantment(c, "Heavy"));

            var self = new PlayerState("p1", "P1", HeroNames.Stelle, 2000, 10, 10, 10);
            var opp = new PlayerState("p2", "P2", HeroNames.Vanessa, 2000, 10, 10, 10);
            var hacksaw = new CardInstance(hacksawTpl, CardTier.Diamond, enchantment: null);
            var enemyMed = new CardInstance(medTpl, CardTier.Gold, enchantment: "Heavy");
            Assert.True(self.Hand.TryPlaceOrShift(hacksaw, 0));
            Assert.True(opp.Hand.TryPlaceOrShift(enemyMed, 0));

            var transformed = new List<CardInstance>();
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, self, opp, new Random(23))
            {
                SelfCard = hacksaw,
                OnCardTransformed = (_, _, rep) => transformed.Add(rep),
            };
            Assert.True(AbilityExecutor.ExecuteAction(hacksawTpl.Abilities["1"].Action, hacksaw, ctx));
            Assert.NotEmpty(transformed);
            foreach (var rep in transformed)
            {
                if (SupportsEnchantment(rep.Template, "Heavy"))
                    Assert.True(rep.HasEnchantment("Heavy"), $"Hacksaw 转化敌方 Heavy 中型卡产出 {rep.Template.InternalName} 必须保留 Heavy，实际={rep.Enchantment ?? "<null>"}");
            }
        }
    }

    [Fact]
    public void EnchantedTransformers_DoNotLeakOwnEnchantment_ToUnenchantedTargets()
    {
        var repo = _fx.Repo;

        // 1) Heavy Assembly Line 转化无附魔 Tanky Anky -> 新伙伴绝不继承 Heavy
        {
            var assemblyTpl = repo.GetCard(AssemblyLineId)!;
            var ankyTpl = repo.GetCard(TankyAnkyId)!;
            var player = new PlayerState("p1", "P1", HeroNames.Dooley, 2000, 10, 10, 10);
            var anky = new CardInstance(ankyTpl, CardTier.Diamond, enchantment: null);
            var heavyAssemblyLine = new CardInstance(assemblyTpl, CardTier.Diamond, enchantment: "Heavy");
            heavyAssemblyLine.ModifyAttribute("Custom_0", "Set", 6, DurationTarget.Permanent);

            Assert.True(player.Stash.TryPlaceOrShift(anky, 0));
            Assert.True(player.Stash.TryPlaceOrShift(heavyAssemblyLine, 3));

            OutOfCombatController.OnFightEnded(player, "PvP", "Victory", repo, new Random(31));

            var spawned = player.Stash.Cards.Where(c => !ReferenceEquals(c, heavyAssemblyLine)).ToList();
            Assert.NotEmpty(spawned);
            Assert.Equal(3, spawned.Sum(c => c.SlotWidth));
            foreach (var card in spawned)
            {
                Assert.Null(card.Enchantment);
                Assert.False(card.HasEnchantment("Heavy"), "无附魔目标绝不应继承 Heavy Assembly Line 自身的 Heavy 附魔");
            }
        }

        // 2) Fiery Recycling Bin 转化无附魔 Small Potion -> 新药水绝不继承 Fiery
        {
            var binTpl = repo.GetCard(RecyclingBinId)!;
            var potionTpl = repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && c.DefaultTier != CardTier.Legendary
                && c.Tags.Contains("Potion", StringComparer.OrdinalIgnoreCase));

            var player = new PlayerState("p1", "P1", HeroNames.Mak, 2000, 10, 10, 10);
            var fieryBin = new CardInstance(binTpl, CardTier.Diamond, enchantment: "Fiery");
            var plainPotion = new CardInstance(potionTpl, CardTier.Gold, enchantment: null);
            Assert.True(player.Hand.TryPlaceOrShift(fieryBin, 0));
            Assert.True(player.Hand.TryPlaceOrShift(plainPotion, 2));

            var transformed = new List<CardInstance>();
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, player, null, new Random(37))
            {
                SelfCard = fieryBin,
                TriggerSourceCard = plainPotion,
                OnCardTransformed = (_, _, rep) => transformed.Add(rep),
            };
            Assert.True(AbilityExecutor.ExecuteAction(binTpl.Abilities["0"].Action, fieryBin, ctx));
            Assert.NotEmpty(transformed);
            foreach (var rep in transformed)
            {
                Assert.Null(rep.Enchantment);
            }
        }
    }

    [Fact]
    public void SelfTransformers_AbductedCowAndBoxOfFireworks_StillRespectInheritsFalse()
    {
        var repo = _fx.Repo;

        // 1) Abducted Cow（Ab 3：TTargetCardSelf + TSpawnBehaviorInheritEnchantment(Inherits=false)）
        {
            var cowTpl = repo.GetCard(AbductedCowId)!;
            var player = new PlayerState("p1", "P1", HeroNames.Pygmalien, 2000, 10, 10, 10);
            var cow = new CardInstance(cowTpl, CardTier.Gold, enchantment: "Fiery");
            cow.ModifyAttribute("Custom_0", "Set", 2, DurationTarget.Permanent);
            Assert.True(player.Hand.TryPlaceOrShift(cow, 0));

            var transformed = new List<CardInstance>();
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, player, null, new Random(41))
            {
                SelfCard = cow,
                OnCardTransformed = (_, _, rep) => transformed.Add(rep),
            };
            Assert.True(AbilityExecutor.ExecuteAction(cowTpl.Abilities["3"].Action, cow, ctx));
            Assert.NotEmpty(transformed);
            foreach (var rep in transformed)
            {
                Assert.Null(rep.Enchantment);
            }
        }

        // 2) Box of Fireworks（Ab 2：TTargetCardSelf + TSpawnBehaviorInheritEnchantment(Inherits=false)）
        {
            var boxTpl = repo.GetCard(BoxOfFireworksId)!;
            var player = new PlayerState("p1", "P1", HeroNames.Vanessa, 2000, 10, 10, 10);
            var box = new CardInstance(boxTpl, CardTier.Gold, enchantment: "Deadly");
            Assert.True(player.Hand.TryPlaceOrShift(box, 0));

            var transformed = new List<CardInstance>();
            var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, player, null, new Random(43))
            {
                SelfCard = box,
                OnCardTransformed = (_, _, rep) => transformed.Add(rep),
            };
            Assert.True(AbilityExecutor.ExecuteAction(boxTpl.Abilities["2"].Action, box, ctx));
            Assert.NotEmpty(transformed);
            foreach (var rep in transformed)
            {
                Assert.Null(rep.Enchantment);
            }
        }
    }
}
