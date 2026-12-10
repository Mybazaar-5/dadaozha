using System;
using System.Collections.Generic;
using System.Linq;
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
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// Bug 1（藏宝箱里给的账本不给松露）及全库自指向购卡触发器免费获取回归测试套件：
/// 覆盖 Treasure Chest 等 SelectionIsFree=true 货架拿取、满手牌回落储藏箱、免费/付费二合一融合防双触、
/// 全库 20+ 张自指向 TTriggerOnCardPurchased(TTargetCardSelf) 物品/技能扫描，以及 Quest/PlayerEffect/他卡监听负向隔离。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class ChestAndAcquisitionFixesTests
{
    private readonly ITestOutputHelper _output;

    public ChestAndAcquisitionFixesTests(ITestOutputHelper output) => _output = output;

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private const string TreasureChestBronzeId = "71e387b6-bcb5-4c39-aa65-957ee5f6fbec";
    private const string TreasureChestSilverId = "246ba7e6-f593-4a3c-a57a-c23c77b9532b";
    private const string TreasureChestGoldId = "213c6a72-de3d-445c-8950-3c922f0fff46";
    private const string AilaMerchantId = "dc12f4bd-6c33-41f0-b7ad-d62a0be09a47";

    private const string LedgerId = "5a4c4c98-d41e-43f8-aa39-a74847e2ff3c";
    private const string TrufflesId = "2aab9e1b-8c8d-49d0-be45-5884731ebb08";
    private const string BeehiveId = "6676145e-d1e2-469a-b111-d5c4edfc0a30";
    private const string BusyBeeId = "94e28682-a012-4dd0-8ce8-7fe180aa6127";
    private const string AtmId = "c926fac8-f9ba-4430-a01a-a71a32c501c7";
    private const string CaracalId = "d5dd534c-68be-46df-9101-28be7ab3cb81";
    private const string LightbulbId = "2e4c2528-f3e8-4743-a1c9-637012d9eb76";
    private const string SprayCanId = "9324d058-b2e0-4552-9b5b-295b6e48161c";
    private const string FortuneCookieId = "1a0c645a-8a0b-424b-bff1-124263589749";
    private const string AdvancedSyntheticsId = "663ca415-c46a-46d1-8f63-c04080fb6a30";
    private const string TinyWorldTicketId = "24dc340b-bb3d-4c9b-8715-a807c0c06a8c";
    private const string GrandOpeningEncounterId = "39e4aeb6-06f8-45af-a5d1-7e0ca01bd194";

    private const string PropertyMogulId = "61ffd0e3-a0fe-43d2-8112-85fc90580d71";
    private const string ArmsDealerId = "560a532c-73f4-4edd-b197-0127e2ca4cc9";
    private const string RegalBladeId = "6ada601b-88a5-4eaf-8813-805bd51c7f9b";
    private const string SatchelId = "3ce7312c-aa95-4711-9a2b-827609a380b4";
    private const string AmbergrisId = "42f78ed2-0141-47f3-9bcd-71b433b1273b";
    private const string ScalpelId = "1d8436a7-1b60-4b4e-bed0-4881aebf6590";
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";

    private static (RunState Run, RunEngine Engine) CreateStartedEngine(
        EHero hero = EHero.Pygmalien,
        int seed = 9101,
        CustomRunRuleSet? rules = null)
    {
        var run = new RunState
        {
            RunId = $"chest_fix_{seed}",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            RngSeed = seed,
            CustomRules = rules ?? new CustomRunRuleSet { StartingGold = 50 },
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
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), enchantment, instanceId: $"own_{run.NextInstanceSeq++:X4}");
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

    private static RunState.CardEntry AddOwnedSkill(RunState run, string templateId, ETier tier)
    {
        var coreTpl = Fx.Repo.GetCard(templateId)!;
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), instanceId: $"skl_{run.NextInstanceSeq++:X4}");
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = null,
            Socket = null,
        };
        entry.BindAlignedCoreCard(core);
        run.Cards[entry.InstanceId] = entry;
        return entry;
    }

    private static RunState.CardEntry EnterEncounterWithCustomShelfCard(
        RunState run,
        RunEngine engine,
        string encounterTemplateId,
        string shelfCardTemplateId,
        ETier shelfTier,
        bool expectedFree)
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

        // 将货架替换为指定候选卡（保持该遭遇真实的 SelectionRules 与 CurrentEncounterId）
        foreach (var sid in run.SelectionSet.ToList())
            run.Cards.Remove(sid);
        run.SelectionSet.Clear();

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
        var coreTpl = Fx.Repo.GetCard(shelfCardTemplateId)!;
        var shelfCore = new CardInstance(coreTpl, ShopEngine.ToCoreTier(shelfTier));
        var shelfEntry = shop.CreateEntryFromCoreInstance(shelfCore, isFree: expectedFree);
        run.Cards[shelfEntry.InstanceId] = shelfEntry;
        run.SelectionSet.Add(shelfEntry.InstanceId);
        return shelfEntry;
    }

    [Fact]
    public void TreasureChest_Ledger_FullHandToStash_AndHandWithTierInheritance_ShouldSpawnTruffle()
    {
        // 1. 精确复现玩家 Day 3 Pygmalien 截图场景：
        //    手牌 10/10 满格，储藏箱留有空位，进入白银藏宝箱（SelectionIsFree=true）拿取白银账本放入储藏箱
        var (run, engine) = CreateStartedEngine(EHero.Pygmalien, seed: 9101);
        run.Day = 3;
        run.Hour = 2;

        // 填满手牌 10/10
        for (int s = 0; s < 10; s++)
            AddOwnedItem(run, ScalpelId, EInventorySection.Hand, slot: s, tier: ETier.Bronze);
        // 储藏箱先占 6 格（槽位 2..7），留出槽位 0..1 放 Ledger 与槽位 8..9 给松露
        for (int s = 2; s <= 7; s++)
            AddOwnedItem(run, ScalpelId, EInventorySection.Stash, slot: s, tier: ETier.Bronze);

        var shelfLedger = EnterEncounterWithCustomShelfCard(
            run, engine, TreasureChestSilverId, LedgerId, ETier.Silver, expectedFree: true);

        var pickOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfLedger.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = [EContainerSocketId.Socket_0, EContainerSocketId.Socket_1],
        });
        Assert.Null(pickOut.Error);

        Assert.Equal(ECombatantId.Player, shelfLedger.Owner);
        Assert.Equal(EInventorySection.Stash, shelfLedger.Section);

        var truffles = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var truffle = Assert.Single(truffles);
        Assert.Equal(ETier.Silver, truffle.Tier);
        Assert.Equal(EInventorySection.Stash, truffle.Section);
        Assert.NotNull(truffle.Socket);
        Assert.Contains(pickOut.Events, e =>
            e is GameSimEventCardSpawned sp
            && string.Equals(sp.TemplateId, TrufflesId, StringComparison.OrdinalIgnoreCase)
            && sp.Section == EInventorySection.Stash);

        // 2. 黄金藏宝箱拿取黄金账本放入手牌 -> 应继承黄金品阶生成 1 颗黄金松露
        var (runGold, engGold) = CreateStartedEngine(EHero.Pygmalien, seed: 9102);
        var shelfGoldLedger = EnterEncounterWithCustomShelfCard(
            runGold, engGold, TreasureChestGoldId, LedgerId, ETier.Gold, expectedFree: true);

        var pickGoldOut = engGold.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfGoldLedger.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(pickGoldOut.Error);

        var goldTruffle = Assert.Single(runGold.Cards.Values.Where(c =>
            c.Owner == ECombatantId.Player
            && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(ETier.Gold, goldTruffle.Tier);
        Assert.Equal(EInventorySection.Hand, goldTruffle.Section);
    }

    [Fact]
    public void AllDbSelfPurchaseItemsAndSkills_FreeAcquisition_ShouldTriggerOwnAbilities()
    {
        var repo = Fx.Repo;

        static bool HasSelfPurchaseTrigger(RuleNode? node)
        {
            if (node == null) return false;
            if (string.Equals(node.Type, "TTriggerOr", StringComparison.Ordinal))
                return node.Triggers != null && node.Triggers.Any(HasSelfPurchaseTrigger);
            if (string.Equals(node.Type, "TTriggerOnCardPurchased", StringComparison.Ordinal))
                return node.Subject == null || string.Equals(node.Subject.Type, "TTargetCardSelf", StringComparison.Ordinal);
            return false;
        }

        int verifiedCount = 0;
        foreach (var tpl in repo.CardsById.Values.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (tpl.Type is not ("Item" or "Skill")) continue;
            if (string.Equals(tpl.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)) continue;
            if (!tpl.Abilities.Values.Any(ab => HasSelfPurchaseTrigger(ab.Trigger))) continue;

            string hero = tpl.Heroes.FirstOrDefault(h => !string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase))
                          ?? HeroNames.Pygmalien;
            var player = new PlayerState("p_scan", "Scan", hero, 500, 10, 50, 10) { Day = 5, Hour = 2 };

            var card = new CardInstance(tpl, tpl.DefaultTier, instanceId: "scan_self");

            if (string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            {
                // 为 Advanced Synthetics 等提供可升级的低阶目标物品
                var bronzeTarget = new CardInstance(repo.GetCard(ScalpelId)!, CardTier.Bronze, instanceId: "scan_upg_tgt");
                Assert.True(player.Hand.TryPlaceOrShift(bronzeTarget, 0));
                player.Skills.Add(card);
            }
            else
            {
                Assert.True(player.Hand.TryPlaceOrShift(card, 0));
            }

            int tagsBefore = card.GetAllTags().Count();
            int exclBefore = player.ExclusionSet.Count;
            var batch = OutOfCombatController.OnItemPurchased(player, card, repo, new Random(2026), isFree: true);

            bool hadEffect = batch.TriggeredAbilityLogs.Count > 0
                && (batch.SpawnedCards.Count > 0
                    || batch.PlayerAttributeChanges.Count > 0
                    || batch.EnchantedCards.Count > 0
                    || batch.UpgradedCards.Count > 0
                    || card.GetAllTags().Count() > tagsBefore
                    || player.ExclusionSet.Count > exclBefore);

            _output.WriteLine($"[FreeSelfPurchase] {tpl.Type} {tpl.InternalName} ({tpl.Id}): logs=[{string.Join(",", batch.TriggeredAbilityLogs)}] spawned={batch.SpawnedCards.Count} ench={batch.EnchantedCards.Count} upg={batch.UpgradedCards.Count} tagsDelta={card.GetAllTags().Count() - tagsBefore}");
            Assert.True(hadEffect, $"免费获取 {tpl.InternalName} ({tpl.Id}) 时自指向 TTriggerOnCardPurchased 未生效！");
            verifiedCount++;
        }

        Assert.True(verifiedCount >= 22, $"全库应至少覆盖 22 张自指向购卡触发卡牌，实际仅扫描到 {verifiedCount} 张");
    }

    [Fact]
    public void FreeAcquisition_EndToEnd_BeehiveAtmCaracalLightbulbAdvancedSynthetics_AndIsolation()
    {
        // 1. 黄金藏宝箱拿 Beehive（带 Property 标签）：
        //    凡从上方货架/战利品/升级/宝箱拖入均视作购买：
        //    - 自指向 Ab[2] 必须触发（生成 1 只黄金 Busy Bee）
        //    - 全局监听 Ab[3]（购买地产给小蜜蜂加伤）同步触发
        //    - Property Mogul 技能（购买地产加最大生命）与 Regal Blade（购买地产任务 Quest_3）同步推进
        var (runBee, engBee) = CreateStartedEngine(EHero.Pygmalien, seed: 9201);
        var existingBee = AddOwnedItem(runBee, BusyBeeId, EInventorySection.Hand, slot: 0, tier: ETier.Silver);
        var regalBlade = AddOwnedItem(runBee, RegalBladeId, EInventorySection.Stash, slot: 0, tier: ETier.Bronze);
        AddOwnedSkill(runBee, PropertyMogulId, ETier.Silver);

        int existingBeeDmgBefore = (int)Math.Round(existingBee.CoreCard!.GetAttribute("DamageAmount"));
        Assert.Equal(5, existingBeeDmgBefore); // Silver Busy Bee 原生基础伤害为 5
        int maxHpBefore = runBee.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0);

        var shelfBeehive = EnterEncounterWithCustomShelfCard(
            runBee, engBee, TreasureChestGoldId, BeehiveId, ETier.Gold, expectedFree: true);
        var pickBeeOut = engBee.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfBeehive.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(pickBeeOut.Error);

        var busyBees = runBee.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && string.Equals(c.TemplateId.ToString(), BusyBeeId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(2, busyBees.Count); // 原 1 只 + Beehive 产出的 1 只黄金 Busy Bee
        Assert.Contains(busyBees, b => b.InstanceId != existingBee.InstanceId && b.Tier == ETier.Gold);
        Assert.True(existingBee.Attributes.GetValueOrDefault(ECardAttributeType.DamageAmount, 0) > existingBeeDmgBefore);
        Assert.True(runBee.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0) > maxHpBefore);
        Assert.Equal(1, regalBlade.CoreCard!.QuestProgress.GetValueOrDefault("Quest_3", 0));

        // 2. 藏宝箱拿 ATM -> 永久增加 Income
        var (runAtm, engAtm) = CreateStartedEngine(EHero.Pygmalien, seed: 9202);
        int incomeBefore = runAtm.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, 0);
        var shelfAtm = EnterEncounterWithCustomShelfCard(
            runAtm, engAtm, TreasureChestSilverId, AtmId, ETier.Silver, expectedFree: true);
        var pickAtmOut = engAtm.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfAtm.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(pickAtmOut.Error);
        Assert.True(runAtm.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, 0) > incomeBefore);
        Assert.Contains(pickAtmOut.Events, e => e is GameSimEventPlayerIncomeGained);

        // 3. 藏宝箱拿 Caracal -> 获得 2 个随机标签（不能成为 0 标签废卡）
        var (runCaracal, engCaracal) = CreateStartedEngine(EHero.Vanessa, seed: 9203);
        var shelfCaracal = EnterEncounterWithCustomShelfCard(
            runCaracal, engCaracal, TreasureChestBronzeId, CaracalId, ETier.Bronze, expectedFree: true);
        int caracalTagsBefore = shelfCaracal.CoreCard!.GetAllTags().Count();
        Assert.Null(engCaracal.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfCaracal.InstanceId),
            Section = EInventorySection.Hand,
        }).Error);
        Assert.Equal(caracalTagsBefore + 2, shelfCaracal.CoreCard.GetAllTags().Count());

        // 4. 藏宝箱拿 Lightbulb -> 生成 1 件小型 Tech 物品
        var (runBulb, engBulb) = CreateStartedEngine(EHero.Dooley, seed: 9204);
        var shelfBulb = EnterEncounterWithCustomShelfCard(
            runBulb, engBulb, TreasureChestBronzeId, LightbulbId, ETier.Bronze, expectedFree: true);
        Assert.Null(engBulb.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfBulb.InstanceId),
            Section = EInventorySection.Hand,
        }).Error);
        var spawnedTech = runBulb.Cards.Values.Where(c =>
            c.Owner == ECombatantId.Player
            && c.Type == ECardType.Item
            && c.InstanceId != shelfBulb.InstanceId).ToList();
        var techItem = Assert.Single(spawnedTech);
        Assert.Equal(ECardSize.Small, techItem.Size);
        Assert.Contains(ECardTag.Tech, techItem.Tags);

        // 5. 免费技能选卡拿 Advanced Synthetics -> 立即升级场上低阶物品
        var (runAdv, engAdv) = CreateStartedEngine(EHero.Dooley, seed: 9205);
        var bronzeScalpel = AddOwnedItem(runAdv, ScalpelId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        var shelfAdv = EnterEncounterWithCustomShelfCard(
            runAdv, engAdv, TreasureChestSilverId, AdvancedSyntheticsId, ETier.Silver, expectedFree: true);
        Assert.Null(engAdv.Handle(new SelectSkillCommand { InstanceId = new InstanceId(shelfAdv.InstanceId) }).Error);
        Assert.Equal(ETier.Silver, bronzeScalpel.Tier);
    }

    [Fact]
    public void FreeFusion_AndPaidFusion_ShouldTriggerExactlyOnce_AndNeverDoubleSpawn()
    {
        // 1. 免费藏宝箱二合一融合账本（Silver + Silver -> Gold）：必须恰好产出 1 颗黄金松露（绝不可 0 颗或 2 颗！）
        var (runFreeFuse, engFreeFuse) = CreateStartedEngine(EHero.Pygmalien, seed: 9301);
        var ownedLedger = AddOwnedItem(runFreeFuse, LedgerId, EInventorySection.Stash, slot: 0, tier: ETier.Silver);
        var shelfLedger = EnterEncounterWithCustomShelfCard(
            runFreeFuse, engFreeFuse, TreasureChestSilverId, LedgerId, ETier.Silver, expectedFree: true);

        var freeFuseOut = engFreeFuse.Handle(new SelectItemCommand { InstanceId = new InstanceId(shelfLedger.InstanceId) });
        Assert.Null(freeFuseOut.Error);
        Assert.Equal(ETier.Gold, ownedLedger.Tier);
        Assert.Contains(freeFuseOut.Events, e => e is GameSimEventCardFused);

        var freeFuseTruffles = runFreeFuse.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var goldTruffle = Assert.Single(freeFuseTruffles);
        Assert.Equal(ETier.Gold, goldTruffle.Tier);

        // 2. 免费藏宝箱二合一融合 Lightbulb（纯 TTriggerOnCardPurchased(Self)，不含 TTriggerOnCardUpgraded）：
        //    必须恰好产出 1 件小型 Tech 物品（不被 isFree 吞掉）
        var (runBulbFuse, engBulbFuse) = CreateStartedEngine(EHero.Dooley, seed: 9302);
        var ownedBulb = AddOwnedItem(runBulbFuse, LightbulbId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        var shelfBulb = EnterEncounterWithCustomShelfCard(
            runBulbFuse, engBulbFuse, TreasureChestBronzeId, LightbulbId, ETier.Bronze, expectedFree: true);

        var bulbFuseOut = engBulbFuse.Handle(new SelectItemCommand { InstanceId = new InstanceId(shelfBulb.InstanceId) });
        Assert.Null(bulbFuseOut.Error);
        Assert.Equal(ETier.Silver, ownedBulb.Tier);
        var spawnedFromBulbFuse = runBulbFuse.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.InstanceId != ownedBulb.InstanceId)
            .ToList();
        Assert.Single(spawnedFromBulbFuse);

        // 3. 付费商人二合一融合账本（Silver + Silver -> Gold）：必须依然恰好产出 1 颗黄金松露（防双触回归）
        var (runPaidFuse, engPaidFuse) = CreateStartedEngine(EHero.Pygmalien, seed: 9303, rules: new CustomRunRuleSet { StartingGold = 100 });
        var ownedPaidLedger = AddOwnedItem(runPaidFuse, LedgerId, EInventorySection.Hand, slot: 0, tier: ETier.Silver);
        var shelfPaidLedger = EnterEncounterWithCustomShelfCard(
            runPaidFuse, engPaidFuse, AilaMerchantId, LedgerId, ETier.Silver, expectedFree: false);

        var paidFuseOut = engPaidFuse.Handle(new SelectItemCommand { InstanceId = new InstanceId(shelfPaidLedger.InstanceId) });
        Assert.Null(paidFuseOut.Error);
        Assert.Equal(ETier.Gold, ownedPaidLedger.Tier);
        var paidFuseTruffles = runPaidFuse.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(paidFuseTruffles);
    }

    [Fact]
    public void FreeAcquisition_NegativeBoundaries_FullBoardAndStash_AndGlobalListenersIsolated()
    {
        // 1. 负向边界：手牌 10/10 全满 + 储藏箱 8/10 仅剩 2 格放 Ledger -> 放完 Ledger 后手牌与储藏箱均 0 空位，
        //    不得抛错，不得插入 Socket==null 的幽灵松露卡
        var (runFull, engFull) = CreateStartedEngine(EHero.Pygmalien, seed: 9401);
        for (int s = 0; s < 10; s++)
            AddOwnedItem(runFull, ScalpelId, EInventorySection.Hand, slot: s, tier: ETier.Bronze);
        for (int s = 2; s < 10; s++)
            AddOwnedItem(runFull, ScalpelId, EInventorySection.Stash, slot: s, tier: ETier.Bronze);

        var shelfLedger = EnterEncounterWithCustomShelfCard(
            runFull, engFull, TreasureChestSilverId, LedgerId, ETier.Silver, expectedFree: true);
        var fullOut = engFull.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfLedger.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = [EContainerSocketId.Socket_0, EContainerSocketId.Socket_1],
        });
        Assert.Null(fullOut.Error);
        Assert.DoesNotContain(runFull.Cards.Values, c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && !c.Socket.HasValue);
        Assert.DoesNotContain(runFull.Cards.Values, c =>
            c.Owner == ECombatantId.Player && string.Equals(c.TemplateId.ToString(), TrufflesId, StringComparison.OrdinalIgnoreCase));

        // 2. 免费货架拿取（isFree=true）与被动发牌/变形边界校验：
        //    - 从免费货架拖入 Caracal（Weapon+Friend）应完整触发自身自指向买卡能力 + 全局 Weapon 购卡监听（Arms Dealer / Regal Blade Quest_1 / Custom_4）
        //    - 仅翻开货架（OnEncounterCardsDealt）或被动直接产卡（TActionGameSpawnCards）仍严格隔离，不得触发购卡监听
        var repo = Fx.Repo;
        var player = new PlayerState("p_iso", "Iso", HeroNames.Vanessa, 500, 10, 50, 10) { Day = 4, Hour = 2 };
        OutOfCombatController.InjectOfficialPlayerEffects(player, repo);

        var regal = new CardInstance(repo.GetCard(RegalBladeId)!, CardTier.Bronze, instanceId: "iso_regal");
        var satchel = new CardInstance(repo.GetCard(SatchelId)!, CardTier.Silver, instanceId: "iso_satchel");
        var ambergris = new CardInstance(repo.GetCard(AmbergrisId)!, CardTier.Bronze, instanceId: "iso_amber");
        var armsDealer = new CardInstance(repo.GetCard(ArmsDealerId)!, CardTier.Bronze, instanceId: "iso_arms");
        Assert.True(player.Hand.TryPlaceOrShift(regal, 0));
        Assert.True(player.Hand.TryPlaceOrShift(satchel, 2));
        Assert.True(player.Hand.TryPlaceOrShift(ambergris, 4));
        player.Skills.Add(armsDealer);

        double hpBefore = player.HealthMax;

        var freeCaracal = new CardInstance(repo.GetCard(CaracalId)!, CardTier.Bronze, instanceId: "iso_caracal"); // Weapon + Friend + 自指向买卡获标签
        // 2a. 仅翻开货架（未拖入购买）不得触发任何购卡监听
        OutOfCombatController.OnEncounterCardsDealt(player, null, [freeCaracal], repo, new Random(9401));
        Assert.Equal(0, regal.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(0.0, player.GetAttribute("Custom_4"));
        Assert.Equal(hpBefore, player.HealthMax);

        // 2b. 从免费货架拖入 Caracal：自指向能力（+2 随机标签）与全局 Weapon 购卡监听（Regal Blade / Custom_4 / Arms Dealer）全部生效
        Assert.True(player.Stash.TryPlaceOrShift(freeCaracal, 0));
        int caracalTagsBefore = freeCaracal.GetAllTags().Count();

        OutOfCombatController.OnItemPurchased(player, freeCaracal, repo, new Random(9402), isFree: true);

        Assert.Equal(caracalTagsBefore + 2, freeCaracal.GetAllTags().Count());
        Assert.Equal(1, regal.QuestProgress.GetValueOrDefault("Quest_1", 0));
        Assert.Equal(1.0, player.GetAttribute("Custom_4"));
        Assert.True(player.HealthMax > hpBefore);

        // 3. 嵌套事件验证：免费获取 Fortune Cookie 触发自身附魔时，仍正常派发嵌套 TTriggerOnCardEnchanted
        var pNest = new PlayerState("p_nest", "Nest", HeroNames.Pygmalien, 500, 10, 50, 10) { Day = 4, Hour = 2 };
        var cookie = new CardInstance(repo.GetCard(FortuneCookieId)!, CardTier.Silver, instanceId: "iso_cookie");
        Assert.True(pNest.Hand.TryPlaceOrShift(cookie, 0));
        var cookieBatch = OutOfCombatController.OnItemPurchased(pNest, cookie, repo, new Random(9403), isFree: true);
        Assert.Contains(cookie, cookieBatch.EnchantedCards);
        Assert.False(string.IsNullOrEmpty(cookie.Enchantment));

        // 4. Tiny World Ticket 免费拿取后 ExclusionSet 正常加入 Grand Opening
        var pTicket = new PlayerState("p_tkt", "Tkt", HeroNames.Pygmalien, 500, 10, 50, 10) { Day = 5, Hour = 2 };
        var ticket = new CardInstance(repo.GetCard(TinyWorldTicketId)!, CardTier.Legendary, instanceId: "iso_ticket");
        Assert.True(pTicket.Stash.TryPlaceOrShift(ticket, 0));
        OutOfCombatController.OnItemPurchased(pTicket, ticket, repo, new Random(9404), isFree: true);
        Assert.Contains(GrandOpeningEncounterId, pTicket.ExclusionSet, StringComparer.OrdinalIgnoreCase);
    }
}
