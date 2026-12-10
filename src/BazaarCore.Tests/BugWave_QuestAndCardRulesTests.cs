using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// BugWave 卡牌机制、目标解析、附魔全库规则与购卡任务专项回归测试套件：
/// - B010：闪亮阿肯的戒指（Arken's Ring）上游 Multiply AmmoMax 误写修补（卡面 Custom_0 = 10、售出恢复 10 声望、正常弹药卡零误伤 + 全库 3,442 卡审计）
/// - B009：木槌（Gavel）官方原版 ExcludeSelf=true 实证 + Stopwatch(ExcludeSelf=false) 正反向对照验证
/// - B014 &amp; #9：马克毒/再生等全库 10 张购卡 Quest 与「从上往下拖即购买」全链路（商店/打野 Loot/升级奖励/藏宝箱账本给松露/融合防双触 + Spawn/Transform/Dealt 负向隔离）
/// </summary>
[Collection("GlobalStaticState")]
public sealed class BugWave_QuestAndCardRulesTests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    // B010 卡牌 ID
    private const string ArkensRingId = "c9a88c39-28e0-4618-907d-aec77f44d817";
    private const string CausticSolventId = "b77984de-50e8-4fe6-a8c8-65939fba140e";

    // B009 卡牌 ID
    private const string GavelId = "8ae203cd-a429-4ade-b5e3-a612a906d71a";
    private const string StopwatchId = "428de0f0-bf0d-4da6-9abe-dde8f2174aa9";
    private const string FangId = "7cbc8056-482b-4ccf-887a-ddb2702c856c";
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string BandagesId = "09132149-783d-4d5a-900c-31135bffab44";

    // B014 卡牌与遭遇 ID
    private const string IdolOfDecayId = "8a9b0c1d-2e3f-4a5b-6c7d-8e9f0a1b2c3d";
    private const string LifeConduitId = "7f8e9d2c-1a3b-4c5d-6e7f-8a9b0c1d2e3f";
    private const string EternalTorchId = "9b0c1d2e-3f4a-5b6c-7d8e-9f0a1b2c3d4e";
    private const string SoulstoneId = "2e3f4a5b-6c7d-8e9f-0a1b-2c3d4e5f6a7b";
    private const string SandsOfTimeId = "0c1d2e3f-4a5b-6c7d-8e9f-0a1b2c3d4e5f";
    private const string FrostTotemId = "1d2e3f4a-5b6c-7d8e-9f0a-1b2c3d4e5f6a";
    private const string RegalBladeId = "6ada601b-88a5-4eaf-8813-805bd51c7f9b";
    private const string ScrapMetalId = "a167bf66-e29e-43d2-b30e-a480600c992d";
    private const string LumiId = "bd5f3c8e-7703-4db7-a505-aee2ce043798";
    private const string HammerId = "f8dd1239-f4a3-4bca-b975-2125906e7fcb";

    private const string NightshadeId = "0bf49a3b-e610-4f2b-8420-1a8a7d48e70a";      // Poison + Reagent
    private const string MossId = "61409fe4-62da-4259-b43a-3b06a0155a4a";            // Regen + Reagent
    private const string EmeraldId = "c553a41a-1e8a-48c5-8b04-df60451b7795";         // Poison + Relic
    private const string PhilosophersStoneId = "85605c06-1990-4803-8ec5-ac49cefa5adc"; // Regen + Relic
    private const string OuroborosStatueId = "f08af933-8712-44fe-9542-338e0fec0a45"; // Poison + Regen + Relic
    private const string LighterId = "3d212e22-12eb-427e-ab96-e7baf1229a7b";         // Burn + Tool
    private const string ClameraId = "46b1261c-a04c-4a35-8a9e-6763a5d85c43";         // Slow + Aquatic
    private const string IcicleId = "e21985a8-fe05-4142-ab65-93c110545ec3";          // Freeze
    private const string BatteryId = "b769eef3-b324-4704-91fd-3a971c6f47b4";         // Tech
    private const string LedgerId = "5a4c4c98-d41e-43f8-aa39-a74847e2ff3c";
    private const string TrufflesId = "2aab9e1b-8c8d-49d0-be45-5884731ebb08";
    private const string SatchelId = "3ce7312c-aa95-4711-9a2b-827609a380b4";
    private const string AilaMerchantId = "dc12f4bd-6c33-41f0-b7ad-d62a0be09a47";
    private const string TreasureChestSilverId = "246ba7e6-f593-4a3c-a57a-c23c77b9532b";
    private const string GetBronzeItemEncounterId = "1453be13-1d81-45ea-82a5-7d1ef35ec78b";

    private static JsonElement JsonFixed(double val)
        => JsonDocument.Parse($"{{\"$type\":\"TFixedValue\",\"Value\":{val.ToString(CultureInfo.InvariantCulture)}}}").RootElement.Clone();

    private static JsonElement JsonRefSelfAttr(string attr)
        => JsonDocument.Parse($"{{\"$type\":\"TReferenceValueCardAttribute\",\"AttributeType\":\"{attr}\",\"Target\":{{\"$type\":\"TTargetCardSelf\",\"Conditions\":null}}}}").RootElement.Clone();

    private static (RunState Run, RunEngine Engine) CreateStartedEngine(
        EHero hero = EHero.Mak,
        int seed = 9501,
        int startingGold = 100)
    {
        var run = new RunState
        {
            RunId = $"bugwave_rules_{seed}",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            RngSeed = seed,
            CustomRules = new CustomRunRuleSet { StartingGold = startingGold },
        };
        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts);
        engine.StartRun();
        if (run.State == ERunState.Encounter && run.SelectionSet.Count > 0)
        {
            var starterId = run.SelectionSet.First();
            Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(starterId) }).Error);
        }
        Assert.Null(engine.Handle(new CheatCommand { Args = ["slots"] }).Error);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        EInventorySection section,
        int slot,
        ETier tier,
        string? enchantment = null)
    {
        var coreTpl = Fx.Repo.GetCard(templateId)!;
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), enchantment, instanceId: $"bw_{run.NextInstanceSeq++:X4}");
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = section == EInventorySection.Stash ? 1023 : run.UnlockedSlots;
        Assert.True(grid.TryPlaceOrShift(core, slot), $"无法放置 {coreTpl.InternalName} 到 {section}:{slot}");
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Enchantment = string.IsNullOrEmpty(enchantment) ? null : Enum.Parse<EEnchantmentType>(enchantment, ignoreCase: true),
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)core.StartSlot,
        };
        entry.BindAlignedCoreCard(core);
        run.Cards[entry.InstanceId] = entry;
        return entry;
    }

    private static RunState.CardEntry PutCustomShelfCard(
        RunState run,
        string cardTemplateId,
        ETier tier,
        bool isFree,
        string? enchantment = null)
    {
        foreach (var sid in run.SelectionSet.ToList())
            run.Cards.Remove(sid);
        run.SelectionSet.Clear();

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
        var coreTpl = Fx.Repo.GetCard(cardTemplateId)!;
        var shelfCore = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), enchantment);
        var shelfEntry = shop.CreateEntryFromCoreInstance(shelfCore, isFree: isFree);
        run.Cards[shelfEntry.InstanceId] = shelfEntry;
        run.SelectionSet.Add(shelfEntry.InstanceId);
        return shelfEntry;
    }

    private static RunState.CardEntry EnterEncounterWithShelfCard(
        RunState run,
        RunEngine engine,
        string encounterTemplateId,
        string shelfCardTemplateId,
        ETier shelfTier,
        bool expectedFree,
        string? enchantment = null)
    {
        run.State = ERunState.Choice;
        foreach (var oldId in run.SelectionSet.ToList())
            run.Cards.Remove(oldId);
        run.SelectionSet.Clear();

        var encTpl = Fx.Repo.GetCard(encounterTemplateId)!;
        var encEntry = new RunState.CardEntry
        {
            InstanceId = $"enc_{run.NextInstanceSeq++:X4}",
            TemplateId = Guid.Parse(encounterTemplateId),
            Type = ShopEngine.ParseCardType(encTpl.Type),
            Size = ShopEngine.ParseSize(encTpl.Size),
            Tier = ShopEngine.ParseTier(encTpl.StartingTier),
            Owner = null,
        };
        run.Cards[encEntry.InstanceId] = encEntry;
        run.SelectionSet.Add(encEntry.InstanceId);

        var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encEntry.InstanceId) });
        Assert.Null(enterOut.Error);
        Assert.Equal(expectedFree, run.SelectionRules.SelectionIsFree);

        return PutCustomShelfCard(run, shelfCardTemplateId, shelfTier, isFree: expectedFree, enchantment: enchantment);
    }

    // =========================================================================
    // B010：闪亮阿肯的戒指声望翻倍 & 全库 3,442 卡附魔防错位审计
    // =========================================================================

    [Fact]
    public void B010_ShinyArkensRing_ShouldDoubleCustom0AndPrestigeOnSell_InHandStashAndRunEngine()
    {
        var repo = Fx.Repo;
        var ringTpl = repo.GetCard(ArkensRingId)!;

        // 1. 无附魔基准：Custom_0 = 5，售出恢复 +5 声望
        var pPlain = new PlayerState("p_plain", "Plain", HeroNames.Vanessa, 500, initialPrestige: 5, initialGold: 20, unlockedHandSlots: 10);
        var plainRing = new CardInstance(ringTpl, CardTier.Diamond, instanceId: "ring_plain");
        Assert.True(pPlain.Hand.TryPlaceOrShift(plainRing, 0));
        OutOfCombatController.RecalculateOutOfCombatAuras(pPlain, repo);
        Assert.Equal(5.0, plainRing.GetAttribute("Custom_0"));
        Assert.Equal(0, plainRing.EffectiveAmmoMax);
        Assert.Contains(TooltipFormatter.FormatTooltips(plainRing), t => t.Contains("5"));

        OutOfCombatController.OnCardSoldOrConsumed(pPlain, plainRing, repo, new Random(1001));
        Assert.Equal(10, pPlain.Prestige);

        // 2. 闪亮阿肯的戒指在手牌：Custom_0 翻倍为 10，无幽灵弹药，Tooltip 显示 10，售出恢复 +10 声望
        var pHand = new PlayerState("p_shiny_hand", "ShinyHand", HeroNames.Vanessa, 500, initialPrestige: 5, initialGold: 20, unlockedHandSlots: 10);
        var shinyRingHand = new CardInstance(ringTpl, CardTier.Diamond, enchantment: "Shiny", instanceId: "ring_shiny_hand");
        Assert.True(pHand.Hand.TryPlaceOrShift(shinyRingHand, 0));
        OutOfCombatController.RecalculateOutOfCombatAuras(pHand, repo);

        Assert.Equal(10.0, shinyRingHand.GetAttribute("Custom_0"));
        Assert.Equal(0, shinyRingHand.EffectiveAmmoMax);
        Assert.False(shinyRingHand.HasAttribute("AmmoMax"));
        Assert.Contains(TooltipFormatter.FormatTooltips(shinyRingHand), t => t.Contains("10"));

        OutOfCombatController.OnCardSoldOrConsumed(pHand, shinyRingHand, repo, new Random(1002));
        Assert.Equal(15, pHand.Prestige);

        // 3. 闪亮阿肯的戒指在储藏箱（ActiveIn=HandAndStash）：Custom_0 同样为 10，售出同样恢复 +10 声望
        var pStash = new PlayerState("p_shiny_stash", "ShinyStash", HeroNames.Vanessa, 500, initialPrestige: 4, initialGold: 20, unlockedHandSlots: 10);
        var shinyRingStash = new CardInstance(ringTpl, CardTier.Diamond, enchantment: "Shiny", instanceId: "ring_shiny_stash");
        Assert.True(pStash.Stash.TryPlaceOrShift(shinyRingStash, 0));
        OutOfCombatController.RecalculateOutOfCombatAuras(pStash, repo);
        Assert.Equal(10.0, shinyRingStash.GetAttribute("Custom_0"));
        Assert.Equal(0, shinyRingStash.EffectiveAmmoMax);

        OutOfCombatController.OnCardSoldOrConsumed(pStash, shinyRingStash, repo, new Random(1003));
        Assert.Equal(14, pStash.Prestige);

        // 4. 端到端 RunEngine + ShopEngine：货架上闪亮戒指即同步 Custom_0=10，拖入手牌后售出真实恢复 +10 声望
        var (run, engine) = CreateStartedEngine(EHero.Vanessa, seed: 9510, startingGold: 50);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 5);
        run.State = ERunState.Loot;
        run.SelectionsMadeInCurrentContext = 0;
        run.SelectionRules = new TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = true, CanExit = true };
        var shelfShinyRing = PutCustomShelfCard(run, ArkensRingId, ETier.Diamond, isFree: true, enchantment: "Shiny");
        Assert.Equal(10, shelfShinyRing.Attributes.GetValueOrDefault(ECardAttributeType.Custom_0, 0));

        var pickOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfShinyRing.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(pickOut.Error);
        Assert.Equal(10, shelfShinyRing.Attributes.GetValueOrDefault(ECardAttributeType.Custom_0, 0));

        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(shelfShinyRing.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(15, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 0));
    }

    [Fact]
    public void B010_FullDbShinyAmmoAudit_NormalAmmoCardsUnaffected_AndGenericRedirectBoundaries()
    {
        var repo = Fx.Repo;

        // 1. 全库扫描：确认全库 3,400+ 非调试卡中仅 Arken's Ring 为无弹药卡挂 Shiny Multiply AmmoMax，且自动解析为 Custom_0
        var redirectedCards = new List<(string Id, string Name, string EffectiveAttr)>();
        foreach (var tpl in repo.CardsById.Values)
        {
            if (tpl.InternalName.StartsWith("[DEBUG]", StringComparison.OrdinalIgnoreCase))
                continue;
            if (tpl.Enchantments == null || !tpl.Enchantments.TryGetValue("Shiny", out var shiny) || shiny.Auras.Count == 0)
                continue;

            var inst = new CardInstance(tpl, tpl.DefaultTier, enchantment: "Shiny", instanceId: $"audit_{tpl.Id}");
            foreach (var aura in inst.ActiveAuras)
            {
                if (!inst.IsEnchantmentAura(aura)) continue;
                var meta = AuraEngine.GetCompiledMeta(aura);
                if (meta.ActionKind != AuraEngine.AuraActionKind.CardModifyAttribute) continue;
                string eff = AuraEngine.ResolveEffectiveCardModifyAttribute(inst, meta, isEnchAura: true);
                if (!string.Equals(eff, meta.AttrName, StringComparison.OrdinalIgnoreCase))
                    redirectedCards.Add((tpl.Id, tpl.InternalName, eff));
            }
        }
        var onlyHit = Assert.Single(redirectedCards);
        Assert.Equal(ArkensRingId, onlyHit.Id);
        Assert.Equal("Custom_0", onlyHit.EffectiveAttr);

        // 2. 反向回归：真实弹药卡 Caustic Solvent (Shiny: Add AmmoMax) 与合成弹药卡 (Shiny: Multiply AmmoMax by 2) 绝不被误重定向
        var pAmmo = new PlayerState("p_ammo", "Ammo", HeroNames.Mak, 500, 10, 20, 10);
        var causticTpl = repo.GetCard(CausticSolventId)!;
        var causticPlain = new CardInstance(causticTpl, CardTier.Silver, instanceId: "caustic_plain");
        var causticShiny = new CardInstance(causticTpl, CardTier.Silver, enchantment: "Shiny", instanceId: "caustic_shiny");
        Assert.True(pAmmo.Hand.TryPlaceOrShift(causticPlain, 0));
        Assert.True(pAmmo.Hand.TryPlaceOrShift(causticShiny, 1));
        OutOfCombatController.RecalculateOutOfCombatAuras(pAmmo, repo);
        Assert.True(causticShiny.EffectiveAmmoMax > causticPlain.EffectiveAmmoMax, "正常弹药卡 Shiny 增弹药绝不能受影响");

        var realAmmoMultTpl = new CardTemplate
        {
            Id = "test_real_ammo_mult",
            InternalName = "TestRealAmmoMult",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["AmmoMax"] = 3, ["Custom_0"] = 5 },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Trigger = new RuleNode { Type = "TTriggerOnCardSold", Subject = new RuleNode { Type = "TTargetCardSelf" } },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerModifyAttribute",
                        AttributeType = "Prestige",
                        Operation = "Add",
                        RawValueNode = JsonRefSelfAttr("Custom_0"),
                        Target = new RuleNode { Type = "TTargetPlayerAbsolute", TargetMode = "Player" }
                    }
                }
            },
            Enchantments = new Dictionary<string, EnchantmentData>
            {
                ["Shiny"] = new()
                {
                    Auras = new Dictionary<string, AuraDefinition>
                    {
                        ["e1"] = new()
                        {
                            Id = "e1",
                            ActiveIn = "HandAndStash",
                            Action = new RuleNode
                            {
                                Type = "TAuraActionCardModifyAttribute",
                                AttributeType = "AmmoMax",
                                Operation = "Multiply",
                                RawValueNode = JsonFixed(2.0),
                                Target = new RuleNode { Type = "TTargetCardSelf" }
                            }
                        }
                    }
                }
            }
        };
        var pRealAmmo = new PlayerState("p_real_ammo", "RealAmmo", HeroNames.Common, 500, 10, 20, 10);
        var realAmmoCard = new CardInstance(realAmmoMultTpl, CardTier.Bronze, enchantment: "Shiny", instanceId: "real_ammo_card");
        Assert.True(pRealAmmo.Hand.TryPlaceOrShift(realAmmoCard, 0));
        OutOfCombatController.RecalculateOutOfCombatAuras(pRealAmmo, repo);
        Assert.Equal(6, realAmmoCard.EffectiveAmmoMax);
        Assert.Equal(5.0, realAmmoCard.GetAttribute("Custom_0"));

        // 3. 通用正向：任意无弹药卡仅有唯一能力引用 Custom_1 = 7，挂误写 Multiply AmmoMax by 2 的 Shiny 光环 -> 自动重定向到 Custom_1 = 14
        var syntheticBrokenTpl = new CardTemplate
        {
            Id = "test_broken_shiny_custom1",
            InternalName = "TestBrokenShinyCustom1",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["Custom_1"] = 7 },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Trigger = new RuleNode { Type = "TTriggerOnCardSold", Subject = new RuleNode { Type = "TTargetCardSelf" } },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerModifyAttribute",
                        AttributeType = "Prestige",
                        Operation = "Add",
                        RawValueNode = JsonRefSelfAttr("Custom_1"),
                        Target = new RuleNode { Type = "TTargetPlayerAbsolute", TargetMode = "Player" }
                    }
                }
            },
            Enchantments = realAmmoMultTpl.Enchantments
        };
        var pSynth = new PlayerState("p_synth", "Synth", HeroNames.Common, 500, 10, 20, 10);
        var synthCard = new CardInstance(syntheticBrokenTpl, CardTier.Bronze, enchantment: "Shiny", instanceId: "synth_broken");
        Assert.True(pSynth.Hand.TryPlaceOrShift(synthCard, 0));
        OutOfCombatController.RecalculateOutOfCombatAuras(pSynth, repo);
        Assert.Equal(14.0, synthCard.GetAttribute("Custom_1"));
        Assert.Equal(0, synthCard.EffectiveAmmoMax);

        // 4. 负向边界：若卡牌同时引用 Custom_0 和 Custom_1（存在歧义），保守不擅自重定向，避免误改错误属性
        var ambiguousTpl = new CardTemplate
        {
            Id = "test_ambiguous_custom",
            InternalName = "TestAmbiguousCustom",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["Custom_0"] = 3, ["Custom_1"] = 7 },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Trigger = new RuleNode { Type = "TTriggerOnCardSold", Subject = new RuleNode { Type = "TTargetCardSelf" } },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerModifyAttribute",
                        AttributeType = "Prestige",
                        Operation = "Add",
                        RawValueNode = JsonRefSelfAttr("Custom_0"),
                        Target = new RuleNode { Type = "TTargetPlayerAbsolute", TargetMode = "Player" }
                    }
                },
                ["1"] = new()
                {
                    Id = "1",
                    ActiveIn = "HandAndStash",
                    Trigger = new RuleNode { Type = "TTriggerOnCardSold", Subject = new RuleNode { Type = "TTargetCardSelf" } },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerModifyAttribute",
                        AttributeType = "Gold",
                        Operation = "Add",
                        RawValueNode = JsonRefSelfAttr("Custom_1"),
                        Target = new RuleNode { Type = "TTargetPlayerAbsolute", TargetMode = "Player" }
                    }
                }
            },
            Enchantments = realAmmoMultTpl.Enchantments
        };
        var pAmb = new PlayerState("p_amb", "Amb", HeroNames.Common, 500, 10, 20, 10);
        var ambCard = new CardInstance(ambiguousTpl, CardTier.Bronze, enchantment: "Shiny", instanceId: "amb_card");
        Assert.True(pAmb.Hand.TryPlaceOrShift(ambCard, 0));
        OutOfCombatController.RecalculateOutOfCombatAuras(pAmb, repo);
        Assert.Equal(3.0, ambCard.GetAttribute("Custom_0"));
        Assert.Equal(7.0, ambCard.GetAttribute("Custom_1"));
    }

    // =========================================================================
    // B009：木槌（Gavel）官方原版 ExcludeSelf=true 实证 + 对照测试
    // =========================================================================

    [Fact]
    public void B009_GavelOfficialDataAndEngineParity_ExcludesSelfWhileFreezingAllOtherWeapons()
    {
        var repo = Fx.Repo;
        var gavelTpl = repo.GetCard(GavelId)!;

        // 1. 核验 GameData.db 原版配置：Ability 1 为 SelfHand + ExcludeSelf=true，Ability 2 为 OpponentHand + ExcludeSelf=false
        var ab1Target = gavelTpl.Abilities["1"].Action!.Target!;
        var ab2Target = gavelTpl.Abilities["2"].Action!.Target!;
        Assert.Equal("TTargetCardSection", ab1Target.Type);
        Assert.Equal("SelfHand", ab1Target.TargetSection);
        Assert.True(ab1Target.ExcludeSelf);
        Assert.Equal("TTargetCardSection", ab2Target.Type);
        Assert.Equal("OpponentHand", ab2Target.TargetSection);
        Assert.False(ab2Target.ExcludeSelf ?? false);

        // 2. 真实战斗模拟：P1 持有 [Fang(武器), Gavel(木槌), Bandages(非武器)]，P2 持有 [Cutlass(武器), Bandages(非武器)]
        var p1 = new PlayerState("p1", "P1", HeroNames.Pygmalien, 2000, 10, 0, 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, 2000, 10, 0, 10);
        var fang = new CardInstance(repo.GetCard(FangId)!, CardTier.Bronze, instanceId: "p1_fang");
        var gavel = new CardInstance(gavelTpl, CardTier.Silver, instanceId: "p1_gavel");
        var p1Band = new CardInstance(repo.GetCard(BandagesId)!, CardTier.Bronze, instanceId: "p1_band");
        var cutlass = new CardInstance(repo.GetCard(CutlassId)!, CardTier.Bronze, instanceId: "p2_cutlass");
        var p2Band = new CardInstance(repo.GetCard(BandagesId)!, CardTier.Bronze, instanceId: "p2_band");

        Assert.True(p1.Hand.TryPlaceOrShift(fang, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(gavel, 1));
        Assert.True(p1.Hand.TryPlaceOrShift(p1Band, 2));
        Assert.True(p2.Hand.TryPlaceOrShift(cutlass, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(p2Band, 2));

        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 9009, recordTimeline: false, recordEvents: true);
        var gavelFreezes = sim.Events
            .Where(e => e.Type == CombatEventType.FreezeApplied && e.SourceCardInstanceId == "p1_gavel")
            .ToList();

        Assert.NotEmpty(gavelFreezes);
        Assert.Contains(gavelFreezes, e => e.TargetCardInstanceId == "p1_fang");
        Assert.Contains(gavelFreezes, e => e.TargetCardInstanceId == "p2_cutlass");
        Assert.DoesNotContain(gavelFreezes, e => e.TargetCardInstanceId == "p1_gavel");
        Assert.DoesNotContain(gavelFreezes, e => e.TargetCardInstanceId == "p1_band");
        Assert.DoesNotContain(gavelFreezes, e => e.TargetCardInstanceId == "p2_band");

        // 3. 反向对照 Stopwatch（428de0f0，官方 SelfHand + ExcludeSelf=false）：证明引擎严格遵循模板 ExcludeSelf，不会误排除自身
        var swTpl = repo.GetCard(StopwatchId)!;
        var swAb0Target = swTpl.Abilities["0"].Action!.Target!;
        Assert.Equal("SelfHand", swAb0Target.TargetSection);
        Assert.False(swAb0Target.ExcludeSelf ?? false);

        var pSw = new PlayerState("p_sw", "SW", HeroNames.Vanessa, 1000, 10, 0, 10);
        var swCard = new CardInstance(swTpl, CardTier.Gold, instanceId: "self_stopwatch");
        var otherCard = new CardInstance(repo.GetCard(FangId)!, CardTier.Bronze, instanceId: "other_fang");
        Assert.True(pSw.Hand.TryPlaceOrShift(swCard, 0));
        Assert.True(pSw.Hand.TryPlaceOrShift(otherCard, 1));
        var ctxSw = new RuleExecutionContext(repo, RuleScope.InCombat, pSw, null, new Random(1)).WithCards(swCard, swCard);
        var resolvedSw = TargetResolver.ResolveCards(swAb0Target, ctxSw);
        Assert.Contains(swCard, resolvedSw);
        Assert.Contains(otherCard, resolvedSw);
    }

    // =========================================================================
    // B014 & #9：马克毒/再生任务与全库「从上往下拖即购买」全链路回归测试
    // =========================================================================

    [Fact]
    public void B014_MakQuests_PoisonAndRegen_ShouldAdvanceOnShopLootLevelUpAndChest_NotOnSpawnOrTransform()
    {
        var (run, engine) = CreateStartedEngine(EHero.Mak, seed: 9514, startingGold: 100);
        var idol = AddOwnedItem(run, IdolOfDecayId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        var conduit = AddOwnedItem(run, LifeConduitId, EInventorySection.Stash, slot: 0, tier: ETier.Bronze);

        Assert.Equal(0, idol.CoreCard!.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(0, conduit.CoreCard!.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 1. 商店付费购买（SelectionIsFree=false）：Nightshade(毒) + Moss(再生)
        var shopPoison = EnterEncounterWithShelfCard(run, engine, AilaMerchantId, NightshadeId, ETier.Bronze, expectedFree: false);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(shopPoison.InstanceId), Section = EInventorySection.Hand }).Error);
        Assert.Equal(1, idol.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(0, conduit.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));

        var shopRegen = PutCustomShelfCard(run, MossId, ETier.Bronze, isFree: false);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(shopRegen.InstanceId), Section = EInventorySection.Stash }).Error);
        Assert.Equal(1, idol.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(1, conduit.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 2. 打野拾取（ERunState.Loot, SelectionIsFree=true）：Emerald(毒) + Philosopher's Stone(再生)
        run.State = ERunState.Loot;
        run.SelectionsMadeInCurrentContext = 0;
        run.SelectionRules = new TSelectionContextRules { CanSelectMultiple = true, SelectionIsFree = true, CanExit = true };
        var lootPoison = PutCustomShelfCard(run, EmeraldId, ETier.Bronze, isFree: true);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(lootPoison.InstanceId), Section = EInventorySection.Hand }).Error);
        Assert.Equal(2, idol.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));

        run.State = ERunState.Loot;
        run.SelectionsMadeInCurrentContext = 0;
        run.SelectionRules = new TSelectionContextRules { CanSelectMultiple = true, SelectionIsFree = true, CanExit = true };
        var lootRegen = PutCustomShelfCard(run, PhilosophersStoneId, ETier.Bronze, isFree: true);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(lootRegen.InstanceId), Section = EInventorySection.Stash }).Error);
        Assert.Equal(2, conduit.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 3. 升级奖励选卡（Get Bronze item, SelectionIsFree=true）：Ouroboros Statue(同时带 Poison + Regen 隐藏标签)
        var lvReward = EnterEncounterWithShelfCard(run, engine, GetBronzeItemEncounterId, OuroborosStatueId, ETier.Silver, expectedFree: true);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(lvReward.InstanceId), Section = EInventorySection.Hand }).Error);
        Assert.Equal(3, idol.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(3, conduit.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 4. 藏宝箱（Treasure Chest, SelectionIsFree=true）：拖入 Ledger 必须给松露（#9），且拖入毒卡同样推进马克毒任务
        var chestLedger = EnterEncounterWithShelfCard(run, engine, TreasureChestSilverId, LedgerId, ETier.Silver, expectedFree: true);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(chestLedger.InstanceId), Section = EInventorySection.Stash }).Error);
        Assert.Single(run.Cards.Values.Where(c =>
            c.Owner == ECombatantId.Player
            && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase)));

        var chestPoison = EnterEncounterWithShelfCard(run, engine, TreasureChestSilverId, EmeraldId, ETier.Silver, expectedFree: true);
        Assert.Null(engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(chestPoison.InstanceId), Section = EInventorySection.Stash }).Error);
        Assert.Equal(4, idol.CoreCard.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 5. 负向隔离：直接发牌到货架(OnEncounterCardsDealt)、被动生成(TActionGameSpawnCards)与变形(TActionCardTransform)不得误推进购卡 Quest
        var repo = Fx.Repo;
        var pIso = new PlayerState("p_b014_iso", "Iso", HeroNames.Mak, 500, 10, 50, 10);
        var isoIdol = new CardInstance(repo.GetCard(IdolOfDecayId)!, CardTier.Bronze, instanceId: "iso_idol");
        var isoConduit = new CardInstance(repo.GetCard(LifeConduitId)!, CardTier.Bronze, instanceId: "iso_conduit");
        Assert.True(pIso.Hand.TryPlaceOrShift(isoIdol, 0));
        Assert.True(pIso.Stash.TryPlaceOrShift(isoConduit, 0));

        // 5a. 仅发牌到货架不计购卡
        var dealtOnly = new CardInstance(repo.GetCard(OuroborosStatueId)!, CardTier.Silver, instanceId: "dealt_only");
        OutOfCombatController.OnEncounterCardsDealt(pIso, null, [dealtOnly], repo, new Random(1));
        Assert.Equal(0, isoIdol.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(0, isoConduit.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 5b. TActionGameSpawnCards 被动塞入一张带 Poison+Regen 的卡不计购卡
        var spawnerTpl = new CardTemplate
        {
            Id = "test_passive_spawner",
            InternalName = "TestPassiveSpawner",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    ActiveIn = "HandAndStash",
                    Trigger = new RuleNode { Type = "TTriggerOnDayStarted" },
                    Action = new RuleNode
                    {
                        Type = "TActionGameSpawnCards",
                        TargetPlayer = new RuleNode { Type = "TTargetPlayerAbsolute", TargetMode = "Player" },
                        SpawnContext = new RuleNode
                        {
                            Type = "TSpawnContextQuery",
                            Groups =
                            [
                                new RuleNode
                                {
                                    Type = "TSpawnGroup",
                                    Behaviors =
                                    [
                                        new RuleNode { Type = "TSpawnBehaviorIgnoreHero", IgnoreHero = true },
                                        new RuleNode { Type = "TSpawnBehaviorIgnoreTierTable", IgnoreTierTable = true },
                                        new RuleNode { Type = "TSpawnBehaviorAllowDuplicates", AllowDuplicates = true }
                                    ],
                                    Filters = [new RuleNode { Type = "TSpawnFilterIdList", Ids = [OuroborosStatueId] }]
                                }
                            ]
                        }
                    }
                }
            }
        };
        var spawner = new CardInstance(spawnerTpl, CardTier.Bronze, instanceId: "passive_spawner");
        Assert.True(pIso.Hand.TryPlaceOrShift(spawner, 2));
        var dayBatch = OutOfCombatController.OnDayStarted(pIso, repo, new Random(2));
        Assert.NotEmpty(dayBatch.SpawnedCards);
        Assert.Equal(0, isoIdol.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(0, isoConduit.QuestProgress.GetValueOrDefault("Quest_1", 0));

        // 5c. TActionCardTransform 变形为毒/再生卡不计购卡
        var reagent = new CardInstance(repo.GetCard(NightshadeId)!, CardTier.Bronze, instanceId: "reagent_to_tf");
        Assert.True(pIso.Stash.TryPlaceOrShift(reagent, 2));
        var tfCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, pIso, null, new Random(3)).WithCards(reagent, reagent);
        var tfAction = new RuleNode
        {
            Type = "TActionCardTransform",
            Target = new RuleNode { Type = "TTargetCardSelf" },
            SpawnContext = spawnerTpl.Abilities["0"].Action!.SpawnContext
        };
        Assert.True(AbilityExecutor.ExecuteAction(tfAction, reagent, tfCtx));
        Assert.Equal(0, isoIdol.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(0, isoConduit.QuestProgress.GetValueOrDefault("Quest_1", 0));
    }

    [Fact]
    public void B014_AllDb10PurchaseQuestCards_FreeDragAdvancesAll18Entries_AndFreeFusionNeverDoubleTriggers()
    {
        var repo = Fx.Repo;

        // 1. 全库盘点所有使用 TTriggerOnCardPurchased 的 Quest 卡，确认 10 张卡 / 18 条任务均在免费拖取(isFree=true)时推进
        var dbPurchaseQuests = repo.CardsById.Values
            .Where(t => t.Quests != null && t.Quests.Any(q => q.Entries.Any(e => e.Trigger?.Type == "TTriggerOnCardPurchased")))
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.Equal(10, dbPurchaseQuests.Count);

        var probeByQuestCardId = new Dictionary<string, (string QuestAttr, string ProbeCardId)[]>(StringComparer.OrdinalIgnoreCase)
        {
            [IdolOfDecayId] = [("Quest_1", NightshadeId)],
            [LifeConduitId] = [("Quest_1", MossId)],
            [EternalTorchId] = [("Quest_1", LighterId)],
            [SoulstoneId] = [("Quest_1", NightshadeId), ("Quest_2", LighterId), ("Quest_3", ClameraId), ("Quest_4", IcicleId)],
            [SandsOfTimeId] = [("Quest_1", ClameraId), ("Quest_2", EmeraldId)],
            [FrostTotemId] = [("Quest_1", IcicleId), ("Quest_2", EmeraldId)],
            [RegalBladeId] = [("Quest_1", FangId), ("Quest_2", ArkensRingId), ("Quest_3", "1ce6ea48-4049-4e66-b792-d360ae9ffedf")],
            [ScrapMetalId] = [("Quest_2", BatteryId)],
            [LumiId] = [("Quest_1", LighterId), ("Quest_2", BatteryId)],
            [HammerId] = [("Quest_2", LighterId)],
        };

        int verifiedEntries = 0;
        foreach (var qTpl in dbPurchaseQuests)
        {
            Assert.True(probeByQuestCardId.TryGetValue(qTpl.Id, out var probes), $"遗漏全库购卡 Quest 卡测试覆盖: {qTpl.InternalName} ({qTpl.Id})");
            foreach (var (questAttr, probeId) in probes)
            {
                var p = new PlayerState($"p_q_{verifiedEntries}", "Q", HeroNames.Mak, 500, 10, 50, 10);
                var qCard = new CardInstance(qTpl, qTpl.DefaultTier, instanceId: $"q_{verifiedEntries}");
                var probeTpl = repo.GetCard(probeId)!;
                var probeCard = new CardInstance(probeTpl, probeTpl.DefaultTier, instanceId: $"probe_{verifiedEntries}");
                Assert.True(p.Stash.TryPlaceOrShift(qCard, 0));
                Assert.True(p.Hand.TryPlaceOrShift(probeCard, 0));

                OutOfCombatController.OnItemPurchased(p, probeCard, repo, new Random(2000 + verifiedEntries), isFree: true);
                Assert.Equal(1.0, qCard.QuestProgress.GetValueOrDefault(questAttr, 0));
                verifiedEntries++;
            }
        }
        Assert.Equal(18, verifiedEntries);

        // 2. 免费融合防双触回归：
        //    2a. 藏宝箱免费二合一融合账本（Silver + Silver -> Gold）必须恰好产出 1 颗黄金松露
        var (runLedger, engLedger) = CreateStartedEngine(EHero.Pygmalien, seed: 9521);
        var ownedLedger = AddOwnedItem(runLedger, LedgerId, EInventorySection.Stash, slot: 0, tier: ETier.Silver);
        var shelfLedger = EnterEncounterWithShelfCard(runLedger, engLedger, TreasureChestSilverId, LedgerId, ETier.Silver, expectedFree: true);
        Assert.Null(engLedger.Handle(new SelectItemCommand { InstanceId = new InstanceId(shelfLedger.InstanceId) }).Error);
        Assert.Equal(ETier.Gold, ownedLedger.Tier);
        var truffles = runLedger.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(truffles);

        //    2b. 免费打野战利品融合药水（触发 Satchel 的 TTriggerOr(Purchased, Upgraded(ExcludeFusion=true))）必须与付费融合增量完全一致（严禁双触）
        var potionTpl = repo.CardsById.Values.First(t =>
            t.Type == "Item"
            && t.Tags.Contains("Potion", StringComparer.OrdinalIgnoreCase)
            && t.DefaultTier == CardTier.Bronze
            && t.Tiers != null
            && t.Tiers.ContainsKey("Silver"));

        var (runPaidSat, engPaidSat) = CreateStartedEngine(EHero.Mak, seed: 9522, startingGold: 100);
        var paidSatchel = AddOwnedItem(runPaidSat, SatchelId, EInventorySection.Stash, slot: 0, tier: ETier.Silver);
        AddOwnedItem(runPaidSat, potionTpl.Id, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        int paidBefore = paidSatchel.Attributes.GetValueOrDefault(ECardAttributeType.RegenApplyAmount, 0);
        var paidShelfPot = EnterEncounterWithShelfCard(runPaidSat, engPaidSat, AilaMerchantId, potionTpl.Id, ETier.Bronze, expectedFree: false);
        Assert.Null(engPaidSat.Handle(new SelectItemCommand { InstanceId = new InstanceId(paidShelfPot.InstanceId) }).Error);
        int paidDelta = paidSatchel.Attributes.GetValueOrDefault(ECardAttributeType.RegenApplyAmount, 0) - paidBefore;
        Assert.True(paidDelta > 0);

        var (runFreeSat, engFreeSat) = CreateStartedEngine(EHero.Mak, seed: 9523, startingGold: 50);
        var freeSatchel = AddOwnedItem(runFreeSat, SatchelId, EInventorySection.Stash, slot: 0, tier: ETier.Silver);
        AddOwnedItem(runFreeSat, potionTpl.Id, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        int freeBefore = freeSatchel.Attributes.GetValueOrDefault(ECardAttributeType.RegenApplyAmount, 0);
        runFreeSat.State = ERunState.Loot;
        runFreeSat.SelectionsMadeInCurrentContext = 0;
        runFreeSat.SelectionRules = new TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = true, CanExit = true };
        var freeShelfPot = PutCustomShelfCard(runFreeSat, potionTpl.Id, ETier.Bronze, isFree: true);
        Assert.Null(engFreeSat.Handle(new SelectItemCommand { InstanceId = new InstanceId(freeShelfPot.InstanceId) }).Error);
        int freeDelta = freeSatchel.Attributes.GetValueOrDefault(ECardAttributeType.RegenApplyAmount, 0) - freeBefore;
        Assert.Equal(paidDelta, freeDelta);
    }
}
