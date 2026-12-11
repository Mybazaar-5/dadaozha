using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// B033 专项回归测试：
/// 场上/背包存在带 Tiny（缩小）效果的物品时，Hunter's Pack（猎人背包）及所有
/// TAuraActionCardAddTagsBySource / TActionCardAddTagsBySource 仅继承官方 ECardTag 可见类型标签，
/// 绝不将 Tiny 等内部状态衍生标签复制到目标卡。
/// </summary>
public sealed class HuntersPackTinyTagRegressionTests
{
    private static PlayerState CreatePlayer(string id = "p1")
        => new(id, id, "Vanessa", initialHealthMax: 1000, initialPrestige: 20, initialGold: 10, unlockedHandSlots: 10);

    [Fact]
    public void HuntersPack_AuraAddTagsBySource_DoesNotInheritTinyFromStashItem()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var huntersPackTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.InternalName, "Hunter's Pack", StringComparison.OrdinalIgnoreCase));
        var weaponTpl = repo.CardsById.Values.First(c =>
            c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small");

        var pack = new CardInstance(huntersPackTpl, CardTier.Gold, instanceId: "pack_1");
        var tinyWeapon = new CardInstance(weaponTpl, CardTier.Gold, instanceId: "tiny_weapon_1");
        tinyWeapon.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);

        Assert.True(tinyWeapon.IsTiny);
        Assert.Contains("Tiny", tinyWeapon.GetAllTags());

        var player = CreatePlayer("p1");
        Assert.True(player.Hand.TryPlaceOrShift(pack, 0));
        Assert.True(player.Stash.TryPlaceOrShift(tinyWeapon, 0));

        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 5, 1, repo, null);

        Assert.True(pack.HasTag("Weapon"), "Hunter's Pack 应正常继承背包物品的可见类型标签 Weapon");
        Assert.False(pack.HasTag("Tiny"), "Hunter's Pack 绝不能继承状态衍生标签 Tiny");
        Assert.False(pack.IsTiny, "Hunter's Pack 不应变为缩小状态");
        Assert.Equal(huntersPackTpl.Size, pack.EffectiveSize.ToString());
    }

    [Fact]
    public void ActionAddTagsBySource_FiltersOutTinyAndCopiesVisibleTags()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var weaponTpl = repo.CardsById.Values.First(c =>
            c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small");
        var targetTpl = repo.CardsById.Values.First(c =>
            c.Type == "Item" && !c.Tags.Contains("Weapon") && c.Size == "Medium");

        var tinySource = new CardInstance(weaponTpl, CardTier.Bronze, instanceId: "tiny_src");
        tinySource.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        var target = new CardInstance(targetTpl, CardTier.Bronze, instanceId: "target_item");

        var player = CreatePlayer("p1");
        Assert.True(player.Hand.TryPlaceOrShift(tinySource, 0));
        Assert.True(player.Stash.TryPlaceOrShift(target, 0));

        var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, player, null);
        var action = new RuleNode
        {
            Type = "TActionCardAddTagsBySource",
            Target = new RuleNode
            {
                Type = "TTargetCardSection",
                TargetSection = "SelfStash",
            }
        };

        AbilityExecutor.ExecuteAction(action, tinySource, ctx);

        Assert.True(target.HasTag("Weapon"), "TActionCardAddTagsBySource 应复制源卡可见标签 Weapon");
        Assert.False(target.HasTag("Tiny"), "TActionCardAddTagsBySource 绝不能复制 Tiny 标签");
        Assert.False(target.IsTiny, "目标卡不应变为缩小状态");
    }
}
