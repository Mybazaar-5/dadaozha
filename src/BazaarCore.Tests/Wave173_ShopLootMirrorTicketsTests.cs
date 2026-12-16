using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Advisor;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 17.3 服务端商店、战利品、无尽权重、镜像倍率、超深长局军师保护与 W8b 零补救回归行为测试：
///   1. Bug-01：八臂达维（Eight Arm Davvy）弯刀分页/随机掉落完整保留永久 Tiny、缩格 SlotCost、存档往返，且严禁对原版 Small 写 Tiny；
///   2. Bug-04：白银海克斯「全额退货（hex_s_full_refund）」权威卖价、卡面与实收一致，覆盖 Value 加成 / 0 价衍生物 / 折扣 / DoubleEconomy 防刷钱；
///   3. Bug-09 + 无尽权重：无尽 Day 13+ 放宽附魔祭坛与高价值特殊事件单局唯一限制，显著抬升词条店/附魔祭坛/特殊事件占比、压低普通青铜店与水事件；
///   4. Bug-02（BUG-MVH8）：镜中之我快照克隆不重复烘焙光环血量、战斗修正器剔除无尽/AllMini/BossRush 单边倍率；
///   5. Bug-13（BUG-VYWC / BUG-RTGB）：160–200+ 技能超深长局军师自适应降载、分块时间预算与软超时优雅降级不抛异常不锁会话；
///   6. W8b 体系调优：全路径经 EnchantmentConvergenceHub 变更附魔均内在递增 VisualBindingsRevision，出口 WireW8bFallbackCount 恒为 0。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Wave173_ShopLootMirrorTicketsTests
{
    private const string EightArmDavvyMonsterId = "50a31ea0-ed74-484a-b04b-30f6fe273958";
    private const string EightArmDavvyEncounterId = "96349563-bfb5-46ef-8dff-dbf1ff0d4196";
    private const string CutlassItemId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string ThugMonsterId = "67f30669-0e12-4d59-82fc-6b033fa064c3";
    private const string PawnShopItemId = "31b35938-9402-4990-b4d9-473ce5887af9";
    private const string ToksClocksEncounterId = "3e871bbb-fb25-417f-8643-cb43456c3fc7";

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero = EHero.Vanessa,
        uint day = 10,
        uint hour = 1,
        int gold = 100,
        int seed = 173001,
        CustomRunRuleSet? customRules = null,
        params string[] activeHextechIds)
    {
        var run = new RunState
        {
            RunId = "w173_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
            MasterSeed = seed,
        };
        foreach (string hid in activeHextechIds)
        {
            if (!string.IsNullOrWhiteSpace(hid))
                run.ActiveHextechIds.Add(hid);
        }
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, (int)Math.Max(1, day));

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool(),
            TestInfrastructure.SharedGameDataFixture.Shared.ArchetypeIndex);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        int slot,
        string? enchantment = null)
    {
        var coreTpl = Repo.Value.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var coreTier = ShopEngine.ToCoreTier(tier);
        string instId = $"itm_w173_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, coreTier, enchantment, instId) { StartSlot = slot };

        var size = ci.EffectiveSize switch
        {
            CardSize.Small => ECardSize.Small,
            CardSize.Medium => ECardSize.Medium,
            _ => ECardSize.Large,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Tier = tier,
            Size = size,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)slot,
            State = ECardState.Alive,
            CoreCard = ci,
        };
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry, bumpRevisionIfMultiEnchant: false);
        run.SyncEntryFromCoreCardAndDiff(entry, Repo.Value.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        if (section == EInventorySection.Hand)
            run.HandGrid.TryPlaceOrShift(ci, slot);
        else
            run.StashGrid.TryPlaceOrShift(ci, slot);
        return entry;
    }

    // =========================================================================
    // 1. Bug-01：八臂达维弯刀战利品 Tiny 全链路 + 全库属性巡检 + CardTagContract
    // =========================================================================

    [Fact]
    public void Bug01_EightArmDavvy_PaginatedLoot_PreservesPermanentTinySlotCostAndSnapshotRoundTrip()
    {
        var davvy = Monsters.Value.FirstOrDefault(m =>
            string.Equals(m.Id, EightArmDavvyMonsterId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(davvy);

        var (run, _) = CreateRun(day: 13, hour: 3, seed: 173101);
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
        var encTpl = Pool.Value.Get(EightArmDavvyEncounterId);

        shop.PreparePaginatedMonsterLoot(davvy, encTpl);

        // 1) 分页元数据与 SlotCost：弯刀（原生 Medium=2 格）缩格后应为 IsTiny=true、SlotCost=1
        var cutlassCand = shop.MonsterLootPages.SelectMany(p => p)
            .FirstOrDefault(c => string.Equals(c.Template.Id, CutlassItemId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(cutlassCand);
        Assert.True(cutlassCand!.IsTiny, "八臂达维战利品弯刀候选必须保留 IsTiny=true");
        Assert.Equal(1, cutlassCand.SlotCost);

        var persistedItem = run.MonsterLootPages.SelectMany(p => p)
            .FirstOrDefault(c => string.Equals(c.TemplateId, CutlassItemId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(persistedItem);
        Assert.True(persistedItem!.IsTiny);
        Assert.Equal(1, persistedItem.SlotCost);

        // 2) 发到货架上的弯刀实体：永久属性层 Tiny=1、尺寸缩为 Small、HiddenTags 含 Tiny、严守 CardTagContract（禁向 Tags/ExtraTags 写 Tiny）
        var dealtCutlass = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(c => string.Equals(RunState.ResolveCoreTemplateId(c), CutlassItemId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(dealtCutlass);
        Assert.Equal(ECardSize.Small, dealtCutlass!.Size);
        Assert.Equal(1, dealtCutlass.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
        Assert.NotNull(dealtCutlass.CoreCard);
        Assert.True(dealtCutlass.CoreCard!.IsTiny);
        Assert.Contains("Tiny", dealtCutlass.CoreCard.GetAllHiddenTags(), StringComparer.OrdinalIgnoreCase);
        Assert.True(dealtCutlass.CoreCard.PermanentAdd.GetValueOrDefault("Tiny", 0) >= 1.0);
        Assert.DoesNotContain("Tiny", dealtCutlass.CoreCard.ExtraTags, StringComparer.OrdinalIgnoreCase);

        // 3) 存档序列化 / 反序列化往返仍完整保留 IsTiny=true 与 SlotCost=1
        string json = RunSnapshotSerializer.Serialize(run);
        Assert.True(RunSnapshotSerializer.TryDeserialize(json, Repo.Value, out var restored, out _));
        Assert.NotNull(restored);
        var restoredShop = new ShopEngine(restored!, Pool.Value, Repo.Value, restored!.CustomRules);
        var restoredCand = restoredShop.MonsterLootPages.SelectMany(p => p)
            .FirstOrDefault(c => string.Equals(c.Template.Id, CutlassItemId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(restoredCand);
        Assert.True(restoredCand!.IsTiny, "存档往返后分页战利品必须继续保留 IsTiny=true");
        Assert.Equal(1, restoredCand.SlotCost);

        // 4) 启用 AllEnchanted 词条时：普通附魔与 Tiny 正交共存，互不覆盖
        var allEnchRules = new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted] }.CloneNormalized();
        var (runEnch, _) = CreateRun(day: 13, hour: 3, seed: 173102, customRules: allEnchRules);
        var shopEnch = new ShopEngine(runEnch, Pool.Value, Repo.Value, allEnchRules);
        shopEnch.PreparePaginatedMonsterLoot(davvy, encTpl);
        var dealtEnchCutlass = runEnch.SelectionSet
            .Select(id => runEnch.Cards[id])
            .FirstOrDefault(c => string.Equals(RunState.ResolveCoreTemplateId(c), CutlassItemId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(dealtEnchCutlass);
        Assert.True(dealtEnchCutlass!.Enchantment.HasValue && dealtEnchCutlass.Enchantment.Value != EEnchantmentType.Tiny);
        Assert.Equal(ECardSize.Small, dealtEnchCutlass.Size);
        Assert.Equal(1, dealtEnchCutlass.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
    }

    [Fact]
    public void Bug01_EightArmDavvy_RandomLoot_PreservesTiny_AndSmallItemsOrCombatStatOverridesStayClean()
    {
        var davvy = Monsters.Value.First(m =>
            string.Equals(m.Id, EightArmDavvyMonsterId, StringComparison.OrdinalIgnoreCase));
        var encTpl = Pool.Value.Get(EightArmDavvyEncounterId);

        // 1) 随机掉落路径（chooseOne: false）：八臂达维 8/9 装备为 Tiny Cutlass，多轮抽取必命中并保留永久 Tiny
        RunState.CardEntry? randomTinyCutlass = null;
        for (int seed = 1; seed <= 20 && randomTinyCutlass == null; seed++)
        {
            var rules = new CustomRunRuleSet { MonsterLootChooseOne = false }.CloneNormalized();
            var (run, _) = CreateRun(day: 13, hour: 3, seed: 173200 + seed, customRules: rules);
            var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);
            shop.DealMonsterVictoryLoot(encTpl, davvy);
            randomTinyCutlass = run.SelectionSet
                .Select(id => run.Cards[id])
                .FirstOrDefault(c => string.Equals(RunState.ResolveCoreTemplateId(c), CutlassItemId, StringComparison.OrdinalIgnoreCase));
        }
        Assert.NotNull(randomTinyCutlass);
        Assert.Equal(ECardSize.Small, randomTinyCutlass!.Size);
        Assert.Equal(1, randomTinyCutlass.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0));
        Assert.True(randomTinyCutlass.CoreCard!.IsTiny);

        // 2) CardTagContract 硬红线：原版 Small 物品即使野怪数据误标 Tiny=1，也严禁继承 Tiny
        var smallTpl = Pool.Value.OfType("Item").First(t =>
            string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(t.Id, out _));
        var fakeSmallMonsterItem = new BazaarServer.Data.MonsterTemplate.MonsterItem
        {
            TemplateId = smallTpl.Id,
            Tier = "Gold",
            Attributes = new Dictionary<string, int> { ["Tiny"] = 1 },
        };
        Assert.False(ShopEngine.IsMonsterLootCandidateTiny(fakeSmallMonsterItem, smallTpl));

        // 3) 其余 12 只野怪的战中数值覆盖（如 Thug 典当行 SellPrice=138）不污染玩家掉落卖价
        var thug = Monsters.Value.FirstOrDefault(m =>
            string.Equals(m.Id, ThugMonsterId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(thug);
        var (thugRun, _) = CreateRun(day: 8, hour: 3, seed: 173299);
        var thugShop = new ShopEngine(thugRun, Pool.Value, Repo.Value, thugRun.CustomRules);
        thugShop.PreparePaginatedMonsterLoot(thug);
        var pawnLoot = thugRun.SelectionSet
            .Select(id => thugRun.Cards[id])
            .FirstOrDefault(c => string.Equals(RunState.ResolveCoreTemplateId(c), PawnShopItemId, StringComparison.OrdinalIgnoreCase));
        if (pawnLoot != null)
        {
            Assert.True(pawnLoot.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0) < 100,
                "Thug 战中预成长 SellPrice=138 不应泄漏为玩家战利品默认卖价");
        }
    }

    // =========================================================================
    // 2. Bug-04：全额退货（hex_s_full_refund）权威卖价与防刷钱全覆盖
    // =========================================================================

    [Fact]
    public void Bug04_FullRefundHextech_Returns100PctBuyValue_AndBlocksAllInfiniteGoldExploits()
    {
        var prices = Repo.Value.GameMode.StandardPrices;

        // 找一件干净的常规中型物品（Cutlass: Bronze Buy=4 / Sell=2, Gold Buy=16 / Sell=8）
        var (runBase, _) = CreateRun(gold: 50, seed: 173301);
        var baseCutlass = AddOwnedItem(runBase, CutlassItemId, ETier.Bronze, EInventorySection.Hand, 0);
        int stdBuy = ShopEngine.PriceFor(ECardSize.Medium, ETier.Bronze, prices).Buy;
        int stdSell = ShopEngine.PriceFor(ECardSize.Medium, ETier.Bronze, prices).Sell;
        Assert.True(stdBuy > stdSell);
        Assert.Equal(stdSell, runBase.ResolveAuthoritativeSellPrice(baseCutlass, prices));

        // 1) 激活 hex_s_full_refund：卡面显示、ResolveAuthoritativeSellPrice 与 OnSell 实际入账三端均为 100% 购买价值
        var (runRefund, engineRefund) = CreateRun(gold: 50, seed: 173302, activeHextechIds: ["hex_s_full_refund"]);
        var ownedCutlass = AddOwnedItem(runRefund, CutlassItemId, ETier.Bronze, EInventorySection.Hand, 0);
        Assert.Equal(stdBuy, runRefund.ResolveAuthoritativeSellPrice(ownedCutlass, prices));
        Assert.Equal(stdBuy, ownedCutlass.Attributes[ECardAttributeType.SellPrice]);

        int goldBefore = runRefund.PlayerAttributes[EPlayerAttributeType.Gold];
        var sellOut = engineRefund.Handle(new SellCardCommand { InstanceId = new InstanceId(ownedCutlass.InstanceId) });
        Assert.Null(sellOut.Error);
        var soldEv = Assert.Single(sellOut.Events.OfType<GameSimEventCardSold>());
        Assert.Equal((uint)stdBuy, soldEv.SellPrice);
        Assert.Equal(goldBefore + stdBuy, runRefund.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 2) 经济 Value 成长加成：卖价 = 100% 购买价值 + Value（绝不因全额退货吞掉 Value）
        var valuedCutlass = AddOwnedItem(runRefund, CutlassItemId, ETier.Bronze, EInventorySection.Hand, 0);
        valuedCutlass.CoreCard!.PermanentAdd["Value"] = 10;
        runRefund.SyncEntryFromCoreCardAndDiff(valuedCutlass, prices, emitAuraRefreshEvent: false);
        Assert.Equal(stdBuy + 10, runRefund.ResolveAuthoritativeSellPrice(valuedCutlass, prices));
        Assert.Equal(stdBuy + 10, valuedCutlass.Attributes[ECardAttributeType.SellPrice]);

        // 3) DoubleEconomy + hex_s_full_refund 防无限刷钱：新买中型物品严禁翻倍成 200%（买 4 卖 8 漏洞彻底封死！）
        var doubleEcoRules = new CustomRunRuleSet { MutatorIds = [MutatorCatalog.DoubleEconomy] }.CloneNormalized();
        var (runDoubleEco, _) = CreateRun(customRules: doubleEcoRules, activeHextechIds: ["hex_s_full_refund"]);
        var ecoCutlass = AddOwnedItem(runDoubleEco, CutlassItemId, ETier.Bronze, EInventorySection.Hand, 0);
        int ecoSell = runDoubleEco.ResolveAuthoritativeSellPrice(ecoCutlass, prices);
        Assert.True(ecoSell <= stdBuy, $"DoubleEconomy + 全额退货卖价 {ecoSell} 不得超过买价 {stdBuy}（防无限刷钱）");
        Assert.Equal(stdBuy, ecoSell);
        // 带 Value=+10 时取 DoubleEconomy((2+10)*2=24) 与 全额(4+10=14) 较大值 24
        ecoCutlass.CoreCard!.PermanentAdd["Value"] = 10;
        Assert.Equal((stdSell + 10) * 2, runDoubleEco.ResolveAuthoritativeSellPrice(ecoCutlass, prices));

        // 4) 折扣防刷钱：ShopHalfOff 5 折 / 商人 25% 绿标折扣 / 沙盒 0 元购均按实际折后买价返还
        var goldCutlass = AddOwnedItem(runRefund, CutlassItemId, ETier.Gold, EInventorySection.Hand, 2);
        int goldStdBuy = ShopEngine.PriceFor(ECardSize.Medium, ETier.Gold, prices).Buy;
        int goldStdSell = ShopEngine.PriceFor(ECardSize.Medium, ETier.Gold, prices).Sell;
        goldCutlass.CoreCard!.PermanentMult["BuyPrice"] = 0.5; // 五折买价
        int halfOffBuy = RunState.ComputeCardBuyPrice(goldCutlass, goldCutlass.CoreCard, prices);
        Assert.Equal(halfOffBuy, runRefund.ResolveAuthoritativeSellPrice(goldCutlass, prices));
        Assert.True(runRefund.ResolveAuthoritativeSellPrice(goldCutlass, prices) <= halfOffBuy ||
                    runRefund.ResolveAuthoritativeSellPrice(goldCutlass, prices) == goldStdSell);

        goldCutlass.CoreCard.PermanentMult.Remove("BuyPrice");
        goldCutlass.CoreCard.HourMult["BuyPrice"] = 0.75; // 25% 限时折扣
        int discBuy = RunState.ComputeCardBuyPrice(goldCutlass, goldCutlass.CoreCard, prices);
        Assert.Equal(discBuy, runRefund.ResolveAuthoritativeSellPrice(goldCutlass, prices));
        Assert.True(discBuy < goldStdBuy);

        goldCutlass.CoreCard.HourMult.Remove("BuyPrice");
        goldCutlass.CoreCard.PermanentMult["BuyPrice"] = 0.0; // 沙盒 0 元购
        Assert.Equal(goldStdSell, runRefund.ResolveAuthoritativeSellPrice(goldCutlass, prices));

        // 5) 原生 0 买价 / 0 卖价衍生物（Cookies / Piggles / Mysterious Gift）绝不被拉成正卖价
        var zeroTokenTpl = Repo.Value.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            c.Tiers != null &&
            c.Tiers.TryGetValue("Bronze", out var bt) &&
            bt.Attributes != null &&
            bt.Attributes.TryGetValue("BuyPrice", out double zbp) && zbp <= 0 &&
            bt.Attributes.TryGetValue("SellPrice", out double zsp) && zsp <= 0);
        var zeroToken = AddOwnedItem(runRefund, zeroTokenTpl.Id, ETier.Bronze, EInventorySection.Stash, 0);
        Assert.Equal(0, runRefund.ResolveAuthoritativeSellPrice(zeroToken, prices));

        // 6) Skill 技能不受「全额退货（出售任意物品）」影响
        var skillTpl = Repo.Value.CardsById.Values.First(c =>
            string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            c.StartingTier == "Bronze");
        var skillCore = new CardInstance(skillTpl, CardTier.Bronze, null, "sk_w173_1");
        var skillEntry = new RunState.CardEntry
        {
            InstanceId = "sk_w173_1",
            TemplateId = Guid.Parse(skillTpl.Id),
            Type = ECardType.Skill,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            CoreCard = skillCore,
        };
        int skillSellNoHex = RunState.ResolveAuthoritativeSellPrice(skillEntry, skillCore, prices, runRefund.CustomRules, activeHextechIds: null);
        int skillSellWithHex = runRefund.ResolveAuthoritativeSellPrice(skillEntry, prices);
        Assert.Equal(skillSellNoHex, skillSellWithHex);
    }

    // =========================================================================
    // 3. Bug-09 + 需求：无尽高天数词条店/附魔祭坛不绝迹 & 后期特殊事件权重显著抬升
    // =========================================================================

    [Fact]
    public void Bug09_EndlessDay35_ExhaustedSingleSpawnPedestalsAndSpecials_StillSpawnOnRegularDays()
    {
        var endlessRules = new CustomRunRuleSet
        {
            IsEndless = true,
            EndlessMaxDay = 99,
        }.CloneNormalized();

        int enchantPedestalHits = 0;
        int toksOrCultHits = 0;
        // 抽样 Day 31..34（均非 5 的倍数里程碑日！）的常规白昼小时
        for (int trial = 0; trial < 120; trial++)
        {
            uint day = (uint)(31 + (trial % 4));
            uint hour = new uint[] { 1, 2, 4, 5 }[trial % 4];
            var (run, _) = CreateRun(hero: EHero.Vanessa, day: day, hour: hour, seed: 173400 + trial, customRules: endlessRules);

            // 模拟玩家前 30 天已访问完 The Artist + 全部 12 座野外附魔祭坛 + Tok's Clocks + The Cult
            run.VisitedSingleSpawnEncounterIds.Add(CardPool.PedestalTheArtistId);
            foreach (string wildId in CardPool.WildDay10EnchantPedestalIds)
                run.VisitedSingleSpawnEncounterIds.Add(wildId);
            run.VisitedSingleSpawnEncounterIds.Add(ToksClocksEncounterId);
            run.VisitedSingleSpawnEncounterIds.Add(CardArchetypeIndex.TheCultEncounterId);

            // 玩家身上放一件可附魔钻石物品
            AddOwnedItem(run, CutlassItemId, ETier.Diamond, EInventorySection.Hand, 0);

            var shop = new ShopEngine(run, Pool.Value, Repo.Value, endlessRules, TestInfrastructure.SharedGameDataFixture.Shared.ArchetypeIndex);
            shop.DealHourEncounters();

            foreach (string id in run.SelectionSet)
            {
                var card = run.Cards[id];
                string tid = card.TemplateId.ToString("D");
                var tpl = Pool.Value.Get(tid);

                // 绝不泄露任何已过期早期遭遇（B1&B2 / Sterling / Curio / Silvia / Travel Agent）
                Assert.False(ShopEngine.IsExpiredByOfficialMaxDay(tpl, (int)day),
                    $"无尽 Day {day} 不应刷出已过期遭遇：{tpl?.InternalName ?? tid}");

                if (tid.Equals(CardPool.PedestalTheArtistId, StringComparison.OrdinalIgnoreCase)
                    || CardPool.WildDay10EnchantPedestalIds.Contains(tid))
                {
                    enchantPedestalHits++;
                }
                if (tid.Equals(ToksClocksEncounterId, StringComparison.OrdinalIgnoreCase)
                    || tid.Equals(CardArchetypeIndex.TheCultEncounterId, StringComparison.OrdinalIgnoreCase))
                {
                    toksOrCultHits++;
                }
            }
        }

        Assert.True(enchantPedestalHits >= 8,
            $"无尽 Day 31–34 非里程碑日即使全部单局唯一祭坛已进过，120 轮也应稳定刷出附魔祭坛，实际命中={enchantPedestalHits}");
        Assert.True(toksOrCultHits >= 1,
            $"无尽 Day 31–34 应允许 Tok's Clocks / The Cult 复刷，实际命中={toksOrCultHits}");

        // 对照标准模式（非无尽）：Day 10 绝不放宽单局唯一且权重倍率恒为 1.0
        var stdRules = new CustomRunRuleSet { IsEndless = false }.CloneNormalized();
        var artistTpl = Pool.Value.Get(CardPool.PedestalTheArtistId);
        Assert.False(ShopEngine.IsEndlessRepeatableLateEncounter(artistTpl, 10, stdRules));
        Assert.False(ShopEngine.IsEndlessRepeatableLateEncounter(artistTpl, 25, stdRules));
        Assert.Equal(1.0, ShopEngine.ComputeEndlessLateEncounterWeightMultiplier(artistTpl, EEncounterWeightCategory.PedestalEnchantRandom, 10, stdRules));
        Assert.Equal(1.0, ShopEngine.ComputeEndlessLateEncounterWeightMultiplier(artistTpl, EEncounterWeightCategory.PedestalEnchantRandom, 12, endlessRules));
    }

    [Fact]
    public void Bug09_EndlessDay25_SignificantlyBoostsKeywordShopsAndSpecialEvents_OverBasicShops()
    {
        var archIdx = TestInfrastructure.SharedGameDataFixture.Shared.ArchetypeIndex;
        var stdRules = new CustomRunRuleSet { IsEndless = false }.CloneNormalized();
        var endlessRules = new CustomRunRuleSet { IsEndless = true, EndlessMaxDay = 99 }.CloneNormalized();

        var bronzeGenericKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "aila", "ande", "jayjay", "kina", "mittel"
        };
        var lowFillerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "gumballmachine", "julescafe", "mandala", "finnsbigbite", "eatingcontest"
        };

        (int HighTierShops, int BronzeShops, int HighValueSpecialOrEnchant, int LowFillers) SampleDraws(CustomRunRuleSet rules, uint day)
        {
            int highShops = 0, bronzeShops = 0, highSpecials = 0, fillers = 0;
            for (int trial = 0; trial < 240; trial++)
            {
                uint hour = new uint[] { 1, 2, 4, 5 }[trial % 4];
                var (run, _) = CreateRun(hero: EHero.Vanessa, day: day, hour: hour, seed: 173500 + trial, customRules: rules);
                AddOwnedItem(run, CutlassItemId, ETier.Diamond, EInventorySection.Hand, 0);
                var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules, archIdx);
                shop.DealHourEncounters();

                foreach (string id in run.SelectionSet)
                {
                    var card = run.Cards[id];
                    string tid = card.TemplateId.ToString("D");
                    var tpl = Pool.Value.Get(tid);
                    if (tpl == null) continue;
                    string key = OfficialEncounterSchedule.NormalizeKey(tpl.InternalName);
                    var cat = archIdx.TryGetEncounterCategory(tid, out var c)
                        ? c
                        : CardArchetypeIndex.ClassifyEncounter(tpl, Repo.Value.GetCard(tid));
                    var tier = ShopEngine.ParseTier(tpl.StartingTier);

                    if (cat is EEncounterWeightCategory.MerchantItems or EEncounterWeightCategory.MerchantSkillsRare)
                    {
                        if (tier >= ETier.Gold || cat == EEncounterWeightCategory.MerchantSkillsRare || key == "toksclocks")
                            highShops++;
                        else if (bronzeGenericKeys.Contains(key))
                            bronzeShops++;
                    }
                    else if (cat is EEncounterWeightCategory.PedestalEnchant or EEncounterWeightCategory.PedestalEnchantRandom
                             or EEncounterWeightCategory.EventCultAndMystery)
                    {
                        highSpecials++;
                    }
                    else if (lowFillerKeys.Contains(key))
                    {
                        fillers++;
                    }
                }
            }
            return (highShops, bronzeShops, highSpecials, fillers);
        }

        // Day 24（非 5 里程碑日）对比 Day 10 标准分布
        var stdStats = SampleDraws(stdRules, day: 10);
        var endlessStats = SampleDraws(endlessRules, day: 24);

        Assert.True(endlessStats.HighTierShops > stdStats.HighTierShops * 1.8,
            $"无尽 Day 24 高阶词条/附魔/稀有店出现次数应远高于标准 Day 10：Endless={endlessStats.HighTierShops}, Std={stdStats.HighTierShops}");
        Assert.True(endlessStats.BronzeShops < stdStats.BronzeShops * 0.65,
            $"无尽 Day 24 普通青铜杂货店占比应明显压低：Endless={endlessStats.BronzeShops}, Std={stdStats.BronzeShops}");
        Assert.True(endlessStats.HighValueSpecialOrEnchant > stdStats.HighValueSpecialOrEnchant * 1.6,
            $"无尽 Day 24 特殊神秘事件与附魔祭坛占比应显著抬升：Endless={endlessStats.HighValueSpecialOrEnchant}, Std={stdStats.HighValueSpecialOrEnchant}");
        Assert.True(endlessStats.LowFillers < stdStats.LowFillers * 0.65,
            $"无尽 Day 24 中槽重复水事件（糖果机/咖啡馆/曼陀罗）占比应明显压低：Endless={endlessStats.LowFillers}, Std={stdStats.LowFillers}");
    }

    // =========================================================================
    // 4. Bug-02（BUG-MVH8）：镜像 Boss 零光环重复烘焙 & 零无尽倍率叠乘
    // =========================================================================

    [Fact]
    public void Bug02_MirrorBoss_CloneIsAuraIdempotent_AndCombatModifiersExcludeEndlessScaling()
    {
        // 1) 构造携带腰带（Belt: +100% Max HP 光环）的 Pygmalien 盘面，验证冻结克隆与镜像 Boss 构造绝不二次烘焙光环
        var beltTpl = Repo.Value.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.InternalName, "Belt", StringComparison.OrdinalIgnoreCase));
        var cutlassTpl = Repo.Value.GetCard(CutlassItemId)!;

        var endlessRules = new CustomRunRuleSet
        {
            IsEndless = true,
            EndlessMaxDay = 99,
            EnemyStatMultiplier = 1.25,
            MutatorIds = [MutatorCatalog.TitanVitality],
        }.CloneNormalized();

        var player = PlayerStateFactory.Create(
            playerId: "p1_pyg",
            displayName: "Pyg",
            hero: "Pygmalien",
            initialHealthMax: 10_000,
            initialPrestige: 20,
            initialGold: 100,
            customRules: endlessRules);
        player.Day = 42;
        player.Hour = 5;
        player.Hand.TryAddAuto(new CardInstance(beltTpl, CardTier.Diamond, null, "p1_belt"));
        player.Hand.TryAddAuto(new CardInstance(cutlassTpl, CardTier.Diamond, null, "p1_cutlass"));
        AuraEngine.RecalculateAuras(player, null, RuleScope.OutOfCombat, 42, 5, Repo.Value);

        int playerEffectiveHp = player.HealthMax;
        Assert.True(playerEffectiveHp >= 18_000, $"携带钻石腰带后有效生命应显著高于基础 10000，实际={playerEffectiveHp}");

        // 模拟 FreezeDayStartMirrorSnapshot (hpMult=1.0) -> BuildDayStartMirrorBossPlayer (hpMult=1.25) -> 战前 AuraEngine
        var frozen = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(player, hpMultiplier: 1.0, cardIdPrefix: "mir_");
        var mirrorEncTpl = new CardTemplate
        {
            Id = "mirror-world:enc_mirror_boss",
            Type = "CombatEncounter",
            InternalName = "Mirror Self",
            ModBossType = "DayStartPlayerMirror",
            ModBossHpMultiplier = 1.25,
            Localization = new LocalizationBlock { Title = new LocalizedText { Text = "镜中之我" } },
        };
        var boss = PlayerStateFactory.BuildDayStartMirrorBossPlayer(mirrorEncTpl, frozen, player, Repo.Value);
        AuraEngine.RecalculateAuras(player, boss, RuleScope.OutOfCombat, 42, 5, Repo.Value);

        double ratio = (double)boss.HealthMax / playerEffectiveHp;
        Assert.InRange(ratio, 1.15, 1.35);

        // 再次克隆（如军师克隆 DayStartMirrorSnapshotClone）仍严格幂等，不叠乘
        var reCloned = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(frozen, hpMultiplier: 1.0, cardIdPrefix: "adv_mir_");
        var boss2 = PlayerStateFactory.BuildDayStartMirrorBossPlayer(mirrorEncTpl, reCloned, player, Repo.Value);
        AuraEngine.RecalculateAuras(player, boss2, RuleScope.OutOfCombat, 42, 5, Repo.Value);
        Assert.Equal(boss.HealthMax, boss2.HealthMax);

        // 2) 镜像 Boss 战斗修正器：Day 42 无尽模式下彻底剔除 33x 血 / 13x 攻 / 28% CDR 与单边 EnemyStatMultiplier，保留对称词条（TitanVitality 2.5x）
        var pveEndlessMod = CombatModifiers.FromRulesAndDay(endlessRules, day: 42, isBossRush: false, isPve: true);
        Assert.True(pveEndlessMod.HealthMultiplierP2 > 20.0, "普通无尽 Day 42 PvE 野怪仍正常享受无尽缩放");
        Assert.True(pveEndlessMod.OffenseMultiplierP2 > 5.0);

        var mirrorMod = PlayerStateFactory.BuildMirrorBossCombatModifiers(endlessRules, day: 42);
        Assert.Equal(2.5, mirrorMod.HealthMultiplierP1, precision: 4);
        Assert.Equal(2.5, mirrorMod.HealthMultiplierP2, precision: 4); // 仅保留对称 TitanVitality，绝无 33x 无尽倍率与 1.25x EnemyStatMultiplier
        Assert.Equal(1.0, mirrorMod.OffenseMultiplierP2, precision: 4);
        Assert.Equal(0.0, mirrorMod.CooldownReductionP2Pct, precision: 4);
    }

    // =========================================================================
    // 5. Bug-13（BUG-VYWC / BUG-RTGB）：200+ 技能超深长局军师降载与优雅降级
    // =========================================================================

    [Fact]
    public async Task Bug13_AdvisorService_DeepRunAdaptiveBudget_AndGracefulDegradationWithoutBlocking()
    {
        // 1) 自适应阶梯降载校验（<40 技能零变化，120/160/200+ 技能单线程小样本短时域）
        Assert.Equal(20, AdvisorService.ResolveAdaptiveBoardSamples(10));
        Assert.Equal(10, AdvisorService.ResolveAdaptiveBoardSamples(50));
        Assert.Equal(6, AdvisorService.ResolveAdaptiveBoardSamples(90));
        Assert.Equal(3, AdvisorService.ResolveAdaptiveBoardSamples(130));
        Assert.Equal(2, AdvisorService.ResolveAdaptiveBoardSamples(180));

        Assert.Equal(50, AdvisorService.ResolveAdaptiveMonsterSamples(10));
        Assert.Equal(8, AdvisorService.ResolveAdaptiveMonsterSamples(90));
        Assert.Equal(4, AdvisorService.ResolveAdaptiveMonsterSamples(130));
        Assert.Equal(2, AdvisorService.ResolveAdaptiveMonsterSamples(200));

        Assert.Equal(CombatMetricsSink.HorizonMs, AdvisorService.ResolveAdaptiveHorizonMs(80));
        Assert.Equal(30_000, AdvisorService.ResolveAdaptiveHorizonMs(130));
        Assert.Equal(20_000, AdvisorService.ResolveAdaptiveHorizonMs(200));

        var sessions = new SessionStore();
        var advisorTight = new AdvisorService(
            sessions,
            softComputeTimeout: TimeSpan.FromMilliseconds(1),
            gateAcquireTimeout: TimeSpan.FromMilliseconds(120));
        Assert.Equal(1, advisorTight.ResolveAdaptiveParallelism(120));
        Assert.Equal(1, advisorTight.ResolveAdaptiveParallelism(200));

        // 2) 挂载真实活跃局（无尽 Day 42 + 165 枚技能），验证软超时优雅降级绝不抛 OperationCanceledException
        var endlessRules = new CustomRunRuleSet { IsEndless = true, EndlessMaxDay = 99 }.CloneNormalized();
        var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 42, hour: 5, seed: 173601, customRules: endlessRules);
        AddOwnedItem(run, CutlassItemId, ETier.Diamond, EInventorySection.Hand, 0);

        var validSkills = Repo.Value.CardsById.Values
            .Where(c => string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase)
                        && Guid.TryParse(c.Id, out _)
                        && !MonsterPool.IsBlockedDebugOrBlankArtSkill(c))
            .Take(165)
            .ToList();
        foreach (var skTpl in validSkills)
        {
            string skId = $"sk_deep_{run.NextInstanceSeq++}";
            var skCore = new CardInstance(skTpl, CardTier.Diamond, null, skId);
            run.Cards[skId] = new RunState.CardEntry
            {
                InstanceId = skId,
                TemplateId = Guid.Parse(skTpl.Id),
                Type = ECardType.Skill,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                State = ECardState.Alive,
                CoreCard = skCore,
            };
        }

        string accId = Guid.NewGuid().ToString("N");
        var session = sessions.Create(accId, "DeepEndlessTester", new InitializeRunCommand
        {
            PlayMode = EPlayMode.Unranked,
            SelectedHero = EHero.Vanessa,
        });
        SessionRegistry.Attach(session.Sid, run, engine);
        try
        {
            // 2a) 极短软超时（1ms）：GetStateAsync 必须优雅降级返回有效 DTO，绝不抛异常
            var degradedState = await advisorTight.GetStateAsync(accId);
            Assert.True(degradedState.HasActiveRun);
            Assert.NotNull(degradedState.Board);

            // 2b) 主对局持锁（模拟 /commands 正在执行战斗）时，军师在 gateAcquireTimeout 内快速退让，绝不堆积阻塞
            await session.Gate.WaitAsync();
            try
            {
                var sw = Stopwatch.StartNew();
                var yieldedState = await advisorTight.GetStateAsync(accId);
                sw.Stop();
                Assert.False(yieldedState.HasActiveRun);
                Assert.True(sw.ElapsedMilliseconds < 2000, $"持锁退让应迅速返回，实际耗时={sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                session.Gate.Release();
            }
        }
        finally
        {
            SessionRegistry.Detach(session.Sid);
        }
    }

    // =========================================================================
    // 6. 体系调优 · W8b 升级：附魔中枢内在递增版本号 → 出口 W8b 补救计数恒为 0
    // =========================================================================

    [Fact]
    public void ArchTuning_W8b_EnchantmentHubIntrinsicBump_ProducesZeroW8bFallbacks_AndDetectsDirectBypass()
    {
        var multiRules = new CustomRunRuleSet
        {
            MutatorIds = [MutatorCatalog.AllEnchanted],
        }.CloneNormalized();
        var (run, _) = CreateRun(day: 12, hour: 2, seed: 173701, customRules: multiRules, activeHextechIds: ["hex_p_prismatic_armory"]);
        Assert.Equal(3, run.GetMaxEnchantmentSlots());
        var item = AddOwnedItem(run, CutlassItemId, ETier.Gold, EInventorySection.Hand, 0);

        void AssertZeroW8bOnHubOp(string opName, Action mutation)
        {
            var before = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
            int revBefore = run.VisualBindingsRevision;
            mutation();
            Assert.True(run.VisualBindingsRevision > revBefore, $"{opName} 必须在 EnchantmentConvergenceHub 内在递增 VisualBindingsRevision");
            bool w8bFired = WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(
                run,
                before.MultiEnchantFingerprint,
                before.VisualBindingsRevisionBefore,
                opName);
            Assert.False(w8bFired, $"{opName} 不应依赖 W8b 出口兜底擦屁股");
            Assert.Equal(0, run.WireW8bFallbackCount);
        }

        // 1) 连续施加 1→2→3→4 层附魔（含满槽置换）
        AssertZeroW8bOnHubOp("Apply_1_Fiery", () =>
            EnchantmentConvergenceHub.ApplyToEntry(run, item, "Fiery", DurationTarget.Permanent));
        AssertZeroW8bOnHubOp("Apply_2_Toxic", () =>
            EnchantmentConvergenceHub.ApplyToEntry(run, item, "Toxic", DurationTarget.Permanent));
        AssertZeroW8bOnHubOp("Apply_3_Obsidian", () =>
            EnchantmentConvergenceHub.ApplyToEntry(run, item, "Obsidian", DurationTarget.Permanent));
        AssertZeroW8bOnHubOp("Apply_4_Heavy_Evict", () =>
            EnchantmentConvergenceHub.ApplyToEntry(run, item, "Heavy", DurationTarget.Permanent));

        // 2) 清附魔
        AssertZeroW8bOnHubOp("ClearOnEntry", () =>
            EnchantmentConvergenceHub.ClearOnEntry(run, item, DurationTarget.Permanent));

        // 3) 多附魔局新登记单附魔持有物品（RegisterEntryEnchantmentState）与买卖所有权变化通知
        AssertZeroW8bOnHubOp("RegisterSingleEnchantInMultiMode", () =>
        {
            var newItem = AddOwnedItem(run, CutlassItemId, ETier.Silver, EInventorySection.Hand, 2, enchantment: "Turbo");
            EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, newItem, bumpRevisionIfMultiEnchant: true);
        });

        // 4) 合并融合（MergeOnFusion）
        var donor = AddOwnedItem(run, CutlassItemId, ETier.Gold, EInventorySection.Stash, 0, enchantment: "Radiant");
        AssertZeroW8bOnHubOp("MergeOnFusion", () =>
            EnchantmentConvergenceHub.MergeOnFusion(run, item, donor));

        // 5) 反向验证安全网：若某路径非法绕过中枢直接偷改附魔且未增 VisualBindingsRevision，W8b 必能抓到并大声计入 WireW8bFallbackCount
        var bypassBefore = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        item.CoreCard!.TryApplyEnchantmentUnified("Icy", DurationTarget.Permanent, maxSlots: 3, preventOverride: false);
        bool caughtBypass = WireProtocolReconciler.EnsureMultiEnchantRevisionBumped(
            run,
            bypassBefore.MultiEnchantFingerprint,
            bypassBefore.VisualBindingsRevisionBefore,
            "SimulatedBypass");
        Assert.True(caughtBypass, "绕过附魔中枢漏增修订号时，W8b 安全网必须兜底捕获并计数");
        Assert.Equal(1, run.WireW8bFallbackCount);
    }

    // =========================================================================
    // 7. 协同修复：W3 识别 CombatDespawnSim 刷新事件（BUG-D5MK）& Hour 1 探险入口对齐
    // =========================================================================

    [Fact]
    public void WireProtocol_W3_RecognizesCombatDespawnSimRerollAndDisposal_NoFalsePositive()
    {
        var (run, _) = CreateRun(day: 6, hour: 6, seed: 173801);
        var shop = new ShopEngine(run, Pool.Value, Repo.Value);

        // 1) 模拟战前 Choice 态进入 PvP 战斗，跨天至 Day 7 Hour 1 在 CombatDespawnSim 中发放海克斯强化三选一
        run.State = ERunState.Choice;
        run.SelectionRules = new TSelectionContextRules { CanExit = false, RerollRules = null };
        run.RerollsRemaining = 0;
        var before = WireProtocolReconciler.WireFrameSnapshot.Capture(run);

        run.Day = 7;
        run.Hour = 1;
        var despawnEvents = shop.DealHextechAugmentOffer(stage: 2, isReroll: false);
        Assert.Contains(despawnEvents, e => e is GameSimEventRunRerollCostChanged);

        var outcome = new RunEngine.Outcome
        {
            CombatSpawnSim = run.BuildFullGameSim(new List<IGameSimEvent>()),
            CombatDespawnSim = run.BuildFullGameSim(despawnEvents),
        };
        int rerollCountBefore = outcome.CombatDespawnSim.Events.Count(e => e is GameSimEventRunRerollCostChanged);

        WireProtocolReconciler.ReconcileCommandExit(
            run,
            outcome,
            before,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false,
            commandName: "SelectEncounter");

        // 战后 CombatDespawnSim 已含 RerollCostChanged：严禁误报 W3 并往被丢弃的 outcome.Events 塞重复事件
        Assert.Empty(outcome.Events);
        Assert.Equal(rerollCountBefore, outcome.CombatDespawnSim.Events.Count(e => e is GameSimEventRunRerollCostChanged));

        // 2) 若 CombatDespawnSim 确实漏发 RerollCostChanged，W3 补发必须写入客户端实际收到的 CombatDespawnSim.Events，而非被忽略的 outcome.Events
        var despawnWithoutReroll = despawnEvents.Where(e => e is not GameSimEventRunRerollCostChanged).ToList();
        var missingOutcome = new RunEngine.Outcome
        {
            CombatSpawnSim = run.BuildFullGameSim(new List<IGameSimEvent>()),
            CombatDespawnSim = run.BuildFullGameSim(despawnWithoutReroll),
        };
        WireProtocolReconciler.ReconcileCommandExit(
            run,
            missingOutcome,
            before,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false,
            commandName: "SelectEncounter");

        Assert.Empty(missingOutcome.Events);
        Assert.Single(missingOutcome.CombatDespawnSim.Events.OfType<GameSimEventRunRerollCostChanged>());
    }

    [Fact]
    public void ShopEngine_Hour1ExpeditionEntrance_AlignsWithBuildDayStartPlan()
    {
        var (run, _) = CreateRun(day: 6, hour: 1, seed: 173901);
        var ticketTpl = Repo.Value.GetCard(CardPool.CrashSiteExpeditionTicketId)!;
        AddOwnedItem(
            run,
            CardPool.CrashSiteExpeditionTicketId,
            ShopEngine.ParseTier(ticketTpl.StartingTier),
            EInventorySection.Stash,
            0);

        var plan = EncounterStepEngine.BuildDayStartExpeditionPlan(run, Pool.Value, Repo.Value);
        Assert.True(plan.ShouldTrigger);
        Assert.Contains(CardPool.CrashSiteExpeditionRoomId, plan.CandidateRoomEncounterIds);

        var shop = new ShopEngine(run, Pool.Value, Repo.Value);
        shop.DealHourEncounters();

        var dealtIds = run.SelectionSet
            .Select(id => run.Cards[id].TemplateId.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string roomId in plan.CandidateRoomEncounterIds)
        {
            Assert.Contains(roomId, dealtIds);
            var roomEntry = run.SelectionSet
                .Select(id => run.Cards[id])
                .First(c => string.Equals(c.TemplateId.ToString(), roomId, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(0, roomEntry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1));
        }

        // 同日去重仍生效：当日已进过该探险房后，同日不再重复下发同一入口卡
        run.VisitedDayEncounterIds.Add(CardPool.CrashSiteExpeditionRoomId);
        shop.DealHourEncounters();
        Assert.DoesNotContain(
            run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString()),
            tid => string.Equals(tid, CardPool.CrashSiteExpeditionRoomId, StringComparison.OrdinalIgnoreCase));
    }
}
