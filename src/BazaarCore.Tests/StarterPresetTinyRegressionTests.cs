using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 回归测试：开局预设物品选择微型（Tiny）后，核心引擎、服务端放槽、对局快照尺寸与属性均应严格缩格生效，
/// 且保持附魔槽干净（不产生「微型 · 微型」重复标题，后续附魔可叠加且尺寸不反弹）。
/// </summary>
public sealed class StarterPresetTinyRegressionTests : IClassFixture<SharedGameDataFixture>
{
    private readonly SharedGameDataFixture _fx;

    public StarterPresetTinyRegressionTests(SharedGameDataFixture fx)
    {
        _fx = fx;
    }

    [Fact]
    public void CardInstance_WithTinyEnchantment_ShrinksLargeAndMediumImmediately()
    {
        var largeTpl = _fx.Repo.CardsById.Values.First(c => c.Type == "Item" && c.CardSize == CardSize.Large);
        var mediumTpl = _fx.Repo.CardsById.Values.First(c => c.Type == "Item" && c.CardSize == CardSize.Medium);
        var smallTpl = _fx.Repo.CardsById.Values.First(c => c.Type == "Item" && c.CardSize == CardSize.Small);

        var largeTiny = new CardInstance(largeTpl, CardTier.Diamond, enchantment: "Tiny", instanceId: "ci_large_tiny");
        Assert.True(largeTiny.IsTiny);
        Assert.Equal(CardSize.Medium, largeTiny.EffectiveSize);
        Assert.Equal(2, largeTiny.BaseSlotWidth);
        Assert.Equal(2, largeTiny.SlotWidth);
        Assert.Equal(1, largeTiny.GetAttribute("Tiny"));

        var medTiny = new CardInstance(mediumTpl, CardTier.Diamond, enchantment: "Tiny", instanceId: "ci_med_tiny");
        Assert.True(medTiny.IsTiny);
        Assert.Equal(CardSize.Small, medTiny.EffectiveSize);
        Assert.Equal(1, medTiny.BaseSlotWidth);
        Assert.Equal(1, medTiny.SlotWidth);
        Assert.Equal(1, medTiny.GetAttribute("Tiny"));

        var smallTiny = new CardInstance(smallTpl, CardTier.Diamond, enchantment: "Tiny", instanceId: "ci_small_tiny");
        Assert.True(smallTiny.IsTiny);
        Assert.Equal(CardSize.Small, smallTiny.EffectiveSize);
        Assert.Equal(1, smallTiny.SlotWidth);
    }

    [Fact]
    public void StarterPreset_TinyItems_ShrinkSlotsAndSnapshotSize_AndStackWithLaterEnchantment()
    {
        var largeItems = _fx.Pool.AllItems
            .Where(i => _fx.Pool.IsPlayerSpawnable(i) && string.Equals(i.Size, "Large", StringComparison.OrdinalIgnoreCase))
            .Select(i => _fx.Repo.GetCard(i.Id))
            .Where(t => t != null && t.Enchantments != null && t.Enchantments.ContainsKey("Fiery"))
            .Take(3)
            .ToList();
        var mediumItems = _fx.Pool.AllItems
            .Where(i => _fx.Pool.IsPlayerSpawnable(i) && string.Equals(i.Size, "Medium", StringComparison.OrdinalIgnoreCase))
            .Select(i => _fx.Repo.GetCard(i.Id))
            .Where(t => t != null)
            .Take(2)
            .ToList();

        Assert.Equal(3, largeItems.Count);
        Assert.Equal(2, mediumItems.Count);

        var rules = new CustomRunRuleSet
        {
            StartingItems = new List<PresetCardSpec>
            {
                new() { TemplateId = largeItems[0]!.Id, Tier = "Diamond", Enchantment = "Tiny" },
                new() { TemplateId = largeItems[1]!.Id, Tier = "Diamond", Enchantment = "Tiny" },
                new() { TemplateId = largeItems[2]!.Id, Tier = "Diamond", Enchantment = "Tiny" },
                new() { TemplateId = mediumItems[0]!.Id, Tier = "Gold", Enchantment = "Tiny" },
                new() { TemplateId = mediumItems[1]!.Id, Tier = "Gold", Enchantment = "Tiny" },
            },
        };

        var run = new RunState
        {
            RunId = "test-starter-tiny-" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = _fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules,
        };

        var engine = new RunEngine(
            run, _fx.Pool, _fx.CreateMonstersCopy(), _fx.LevelUps, _fx.Mode, _fx.Repo, _fx.Ghosts);

        engine.StartRun();

        var playerItems = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            .ToList();
        Assert.Equal(5, playerItems.Count);

        // 1. 常规模式 Day 1 开局手牌解锁 4 格：2 件原 Large（3格）物品缩成 2×2=4 格，刚好全部装进 4 格手牌（若未缩格只能塞 1 件！）
        var handItems = playerItems.Where(c => c.Section == EInventorySection.Hand).OrderBy(c => c.Socket).ToList();
        Assert.Equal(2, handItems.Count);
        foreach (var h in handItems)
        {
            Assert.Equal(ECardSize.Medium, h.Size);
            Assert.Equal(1, h.Attributes.GetValueOrDefault(ECardAttributeType.Tiny));
            Assert.Null(h.Enchantment);
            Assert.NotNull(h.CoreCard);
            Assert.True(h.CoreCard!.IsTiny);
            Assert.Equal(2, h.CoreCard.SlotWidth);
        }

        // 2. 第 3 件 Large-Tiny（2格）与 2 件 Medium-Tiny（各1格）溢出进背包，共占 4 格且全部保持缩格
        var stashItems = playerItems.Where(c => c.Section == EInventorySection.Stash).OrderBy(c => c.Socket).ToList();
        Assert.Equal(3, stashItems.Count);
        Assert.Equal(ECardSize.Medium, stashItems[0].Size);
        Assert.Equal(2, stashItems[0].CoreCard!.SlotWidth);
        Assert.Equal(ECardSize.Small, stashItems[1].Size);
        Assert.Equal(1, stashItems[1].CoreCard!.SlotWidth);
        Assert.Equal(ECardSize.Small, stashItems[2].Size);
        Assert.Equal(1, stashItems[2].CoreCard!.SlotWidth);
        foreach (var st in stashItems)
        {
            Assert.Equal(1, st.Attributes.GetValueOrDefault(ECardAttributeType.Tiny));
            Assert.Null(st.Enchantment);
            Assert.True(st.CoreCard!.IsTiny);
        }

        // 3. 下发给客户端的 NetMessageGameStateSync 快照必须携带缩小后的 Size 与 Tiny=1 属性
        var snap = run.BuildSnapshot();
        foreach (var item in playerItems)
        {
            var dto = snap.Cards.Single(c => c.InstanceId == item.InstanceId);
            Assert.Equal(item.Size, dto.Size);
            Assert.Equal(1, dto.Attributes.GetValueOrDefault(ECardAttributeType.Tiny));
            Assert.Null(dto.Enchantment);
        }

        // 4. 后续叠加真实附魔（例如炽焰 Fiery）时，微型尺寸与 Tiny=1 永久保留，不反弹回原尺寸
        var firstHand = handItems[0];
        firstHand.CoreCard!.ApplyEnchantment("Fiery", DurationTarget.Permanent, preventOverride: false);
        run.SyncEntryFromCoreCardAndDiff(firstHand, _fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        Assert.Equal(EEnchantmentType.Fiery, firstHand.Enchantment);
        Assert.True(firstHand.CoreCard.IsTiny);
        Assert.Equal(ECardSize.Medium, firstHand.Size);
        Assert.Equal(1, firstHand.Attributes.GetValueOrDefault(ECardAttributeType.Tiny));
    }
}
