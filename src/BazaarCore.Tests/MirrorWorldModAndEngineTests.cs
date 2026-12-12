using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using Xunit;

namespace BazaarCore.Tests;

public class MirrorWorldModAndEngineTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void MirrorWorldPresetMod_LoadsWithDay12ReplacementSets_AndZeroErrors()
    {
        string modDir = Path.Combine(RepoRoot, "mods", "mirror-world");
        Assert.True(Directory.Exists(modDir), $"Missing preset mod directory: {modDir}");

        var issues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(modDir, "mirror-world", issues);
        Assert.NotNull(pkg);
        Assert.DoesNotContain(issues, i => i.Severity == ModValidationSeverity.Error);

        Assert.Equal("mirror-world", pkg!.Manifest.Id);
        Assert.True(pkg.Manifest.EnabledByDefault);
        Assert.Equal(2, pkg.ReplacementSets.Count);

        foreach (var rs in pkg.ReplacementSets)
        {
            Assert.Equal(12, rs.ForcedDay);
            Assert.Equal(1, rs.ForcedHour);
            Assert.Equal(4, rs.Slot);
            Assert.Equal(15, rs.EndlessRepeatIntervalDays);
            Assert.True(rs.FreeEntrance);
            Assert.Equal("mirror-world:enc_mirror_entrance", rs.EntranceEncounterId);
            Assert.True(rs.Hours.ContainsKey(2));
            Assert.True(rs.Hours.ContainsKey(3));
            Assert.True(rs.Hours.ContainsKey(4));
            Assert.True(rs.Hours.ContainsKey(5));
        }
    }

    [Theory]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(10)]
    public void ModValidator_RejectsReplacementSetForcedDayCollidingWithOfficialExpeditions(int forbiddenDay)
    {
        var pkg = new ModPackage
        {
            RootDirectory = Path.Combine(RepoRoot, "mods", "mirror-world"),
            Manifest = new ModManifest
            {
                Id = "test-collision-mod",
                Name = "Test Collision Mod",
                Version = "1.0.0"
            }
        };
        pkg.ReplacementSets.Add(new CustomReplacementSetDefinition
        {
            SetId = "test-collision-mod:set_bad",
            EntranceEncounterId = "test-collision-mod:enc_entry",
            ForcedDay = forbiddenDay,
            ForcedHour = 1,
            Slot = 4
        });

        var repo = new GameDataRepository(
            "",
            new GameModeData(),
            new Dictionary<string, CardTemplate>(),
            new Dictionary<string, MonsterTemplate>(),
            new Dictionary<int, LevelUpTemplate>(),
            new Dictionary<string, string>(),
            new HashSet<string>(),
            new HashSet<string>());
        var (_, issues, _) = ModValidator.ValidateAndSort([pkg], repo);
        Assert.Contains(issues, i =>
            i.Severity == ModValidationSeverity.Error &&
            i.Code.Contains("FORCED_DAY", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DeepClonePermanent_PreservesTierMultiEnchantsPermanentGrowthTagsQuestAndMirrorReverse()
    {
        var tmpl = new CardTemplate
        {
            Id = "test-item-1",
            Type = "Item",
            Size = "Medium",
            StartingTier = "Silver",
            Tags = ["Weapon"],
            Tiers = new Dictionary<string, TierData>
            {
                ["Silver"] = new TierData { Attributes = new Dictionary<string, double> { ["DamageAmount"] = 10, ["CooldownMax"] = 4000 } },
                ["Diamond"] = new TierData { Attributes = new Dictionary<string, double> { ["DamageAmount"] = 40, ["CooldownMax"] = 4000 } }
            }
        };

        var orig = new CardInstance(tmpl, CardTier.Diamond)
        {
            IsDirectionReversed = true
        };
        orig.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        orig.ApplyEnchantmentWithSlotLimit("Icy", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        orig.PermanentAdd["DamageAmount"] = 25;
        orig.RebuildTierAndEnchantmentData();
        orig.AddTag("Relic", DurationTarget.Permanent);
        orig.QuestProgress["q_mirror_1"] = 7;

        var clone = orig.DeepClonePermanent("clone-instance-id");

        Assert.NotSame(orig, clone);
        Assert.Equal("clone-instance-id", clone.InstanceId);
        Assert.Equal(CardTier.Diamond, clone.Tier);
        Assert.True(clone.IsDirectionReversed);
        Assert.Contains("Fiery", clone.GetAllEnchantments());
        Assert.Contains("Icy", clone.GetAllEnchantments());
        Assert.Equal(orig.GetAttribute("DamageAmount"), clone.GetAttribute("DamageAmount"));
        Assert.True(clone.HasTag("Relic"));
        Assert.Equal(7, clone.QuestProgress["q_mirror_1"]);

        // Mutating original does not bleed into clone
        orig.PermanentAdd["DamageAmount"] = 125;
        orig.RebuildTierAndEnchantmentData();
        orig.IsDirectionReversed = false;
        Assert.True(clone.IsDirectionReversed);
        Assert.NotEqual(orig.GetAttribute("DamageAmount"), clone.GetAttribute("DamageAmount"));
    }

    [Fact]
    public void CardDirectionTextReverser_PerformsTwoPhaseAtomicSwap_AndPrefixesOnce()
    {
        string zh = "使你左侧物品与最右侧物品获得加速，且你最左侧物品向右邻传递灼烧。";
        string swappedZh = CardDirectionTextReverser.SwapDirectionalText(zh);
        Assert.Equal("使你右侧物品与最左侧物品获得加速，且你最右侧物品向左邻传递灼烧。", swappedZh);

        string en = "Haste the leftmost item and the item to the right of this.";
        string swappedEn = CardDirectionTextReverser.SwapDirectionalText(en);
        Assert.Equal("Haste the rightmost item and the item to the left of this.", swappedEn);

        string titled1 = CardDirectionTextReverser.FormatReversedTitle("镜光长剑");
        Assert.Equal("<color=#7DD3FC>[镜反]</color>镜光长剑", titled1);
        Assert.Equal(titled1, CardDirectionTextReverser.FormatReversedTitle(titled1));
    }

    [Theory]
    [InlineData("LeftCard", "RightCard")]
    [InlineData("RightCard", "LeftCard")]
    [InlineData("AllLeft", "AllRight")]
    [InlineData("AllRight", "AllLeft")]
    [InlineData("LeftMost", "RightMost")]
    [InlineData("RightMost", "LeftMost")]
    public void TargetResolver_NormalizeDirectionalMode_SwapsOnlyWhenInstanceIsDirectionReversed(string input, string expectedReversed)
    {
        var tmpl = new CardTemplate { Id = "c_dir", Type = "Item", Size = "Small", StartingTier = "Bronze" };
        var card = new CardInstance(tmpl, CardTier.Bronze);

        Assert.Equal(input, TargetResolver.NormalizeDirectionalMode(input, card));

        card.IsDirectionReversed = true;
        Assert.Equal(expectedReversed, TargetResolver.NormalizeDirectionalMode(input, card));
    }
}
