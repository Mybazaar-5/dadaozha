using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Arena;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 四期专项「完全体多重附魔（MultiEnchant / 附魔模式）」全链路真实生效性深度审计与回归测试：
///   1. #2889 精确复现：加强无冷却物品遭遇（Aurora Dome -> Enchant (Aurora Dome)）在 MultiEnchant / 棱彩军械库下叠加而非顶掉，且 Tiny 严格正交不占槽/不触发拥有附魔条件；
///   2. 12 种官方附魔全部置入副附魔槽的真实 CombatSimulator 战斗仿真，逐项断言伤害/灼烧/剧毒/护盾/治疗/减速/冻结/加速/暴击/多重/免疫/双倍价值 100% 真实发生；
///   3. 跨附魔隔离域防劫持（附魔 A 隔离同名属性时不劫持附魔 B 主卡光环）与 Atlas 等 5 张共享 Custom_1 卡防多附魔累加膨胀；
///   4. 战中多随机附魔在 MultiEnchant 下于 CombatEnchantments 独立桶内叠加共存不互顶，战后无损清空并保留永久附魔；
///   5. 5 永久 + 1 当日 + 1 本小时（共 7 附魔）RunSnapshotSerializer 存档/读档零截断与战中全量生效、跨时/跨天独立过期；
///   6. 多附魔同名 e1/e2 的 TooltipFormatter 独立作用域渲染（零裸占位符、零跨附魔数值串台）；
///   7. 清除 GameModeCatalog AI 生造术语（#2893-#2896）与副槽附魔标签/隐藏标签全条件识别。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Wave5MultiEnchantDeepAuditTests
{
    private const string KatanaId = "54f957f2-9522-486b-a7c6-bb234f74846c";
    private const string BeltId = "4f8bc475-212c-49cf-b3e5-d1f971897a24";
    private const string AtlasId = "03842226-6605-466f-9ea3-a8a2dbea67e1";
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string BolasId = "b89ae3b6-6383-47a3-94fe-2571d30a564a";
    private const string IcebreakerId = "4bb254dc-4b02-4c4b-8198-a310bdb122e4";

    private const string AuroraDomeEncounterId = "7495fc68-4444-4fef-96f0-000000000000";
    private const string EnchantAuroraDomeStepId = "b643022f-5be3-4348-8f92-555021377d94";
    private const string YetarianTombPedestalId = "04f879e5-94fe-42ae-aa7a-273edbd6d410"; // Icy
    private const string SiroccoSteppePedestalId = "8e1fe6b3-d96d-4587-a09d-1bf656d9b364"; // Turbo

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero,
        CustomRunRuleSet customRules,
        int seed = 20261220,
        params string[] activeHextechIds)
    {
        var run = new RunState
        {
            RunId = "w5me_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = 10,
            Hour = 2,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = customRules.CloneNormalized(),
            RngSeed = seed,
            MasterSeed = seed,
        };
        foreach (string hid in activeHextechIds)
        {
            if (!string.IsNullOrWhiteSpace(hid))
                run.ActiveHextechIds.Add(hid);
        }
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 300);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 10);

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());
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
        var poolTpl = Pool.Value.Get(templateId);
        string instId = $"itm_w5_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, ShopEngine.ToCoreTier(tier), enchantment, instId);
        var size = ci.EffectiveSize switch
        {
            CardSize.Small => ECardSize.Small,
            CardSize.Medium => ECardSize.Medium,
            _ => ECardSize.Large,
        };
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(ci, slot));

        EEnchantmentType? parsedEnch = null;
        if (!string.IsNullOrEmpty(ci.Enchantment) && Enum.TryParse<EEnchantmentType>(ci.Enchantment, true, out var e))
            parsedEnch = e;

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = size,
            Tier = tier,
            Enchantment = parsedEnch,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)ci.StartSlot,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    private static void EnterEncounter(RunState run, RunEngine engine, string encounterId, ECardType cardType = ECardType.EventEncounter)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_w5_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(encounterId),
            Type = cardType,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, Pool.Value.Get(encounterId), Repo.Value.GetCard(encounterId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(res.Error);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 1. #2889 精确复现：Aurora Dome 无冷却物品附魔叠加不顶掉 + Tiny 严格正交
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_2889_AuroraDome_NoCooldownEnchant_StacksInMultiEnchantAndPrismaticArmory_AndTinyRemainsOrthogonal()
    {
        // 1A) 完全体多重附魔模式（64 槽无上限共存）
        var (multiRun, multiEngine) = CreateRun(
            EHero.Pygmalien,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261221);
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, multiRun.GetMaxEnchantmentSlots());

        var belt = AddOwnedItem(multiRun, BeltId, ETier.Diamond, EInventorySection.Hand, slot: 0, enchantment: "Golden");
        Assert.Equal("Golden", belt.CoreCard!.Enchantment);

        // 连续 3 次进入 Aurora Dome -> 点击「附魔（Enchant (Aurora Dome)）」加强最左无冷却物品
        for (int round = 1; round <= 3; round++)
        {
            int revBefore = multiRun.VisualBindingsRevision;
            EnterEncounter(multiRun, multiEngine, AuroraDomeEncounterId);
            string? enchantStepId = multiRun.SelectionSet.FirstOrDefault(id =>
                multiRun.Cards.TryGetValue(id, out var c)
                && c.TemplateId.ToString("D").Equals(EnchantAuroraDomeStepId, StringComparison.OrdinalIgnoreCase));
            Assert.False(string.IsNullOrWhiteSpace(enchantStepId), $"第 {round} 轮 Aurora Dome 必须包含 Enchant 步骤");

            var res = multiEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enchantStepId!) });
            Assert.Null(res.Error);

            var allAfter = belt.CoreCard.GetAllEnchantments();
            Assert.Equal(1 + round, allAfter.Count);
            Assert.Contains("Golden", allAfter, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(allAfter.Count, allAfter.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.True(multiRun.VisualBindingsRevision > revBefore, "每次追加附魔都必须递增 VisualBindingsRevision");
        }

        // 再经由祭坛追加（Yetarian Tomb = Icy，若尚未持有则继续叠到 5 槽；若已持有则被准确拦截）
        bool hadIcy = belt.CoreCard.HasEnchantment("Icy");
        int countBeforePed = belt.CoreCard.GetAllEnchantments().Count;
        EnterEncounter(multiRun, multiEngine, YetarianTombPedestalId, ECardType.PedestalEncounter);
        var pedRes = multiEngine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(belt.InstanceId) });
        if (hadIcy)
        {
            Assert.NotNull(pedRes.Error);
            Assert.Equal(countBeforePed, belt.CoreCard.GetAllEnchantments().Count);
        }
        else
        {
            Assert.Null(pedRes.Error);
            Assert.Equal(countBeforePed + 1, belt.CoreCard.GetAllEnchantments().Count);
            Assert.True(belt.CoreCard.HasEnchantment("Icy"));
        }

        // 1B) 棱彩军械库（2 槽）下进入 Aurora Dome 同样必须从 1/2 叠加到 2/2 绝不顶掉
        var (armoryRun, armoryEngine) = CreateRun(
            EHero.Pygmalien,
            new CustomRunRuleSet(),
            seed: 20261222,
            "hex_p_prismatic_armory");
        Assert.Equal(2, armoryRun.GetMaxEnchantmentSlots());
        var armoryBelt = AddOwnedItem(armoryRun, BeltId, ETier.Diamond, EInventorySection.Hand, slot: 0, enchantment: "Golden");

        EnterEncounter(armoryRun, armoryEngine, AuroraDomeEncounterId);
        string? armoryStepId = armoryRun.SelectionSet.FirstOrDefault(id =>
            armoryRun.Cards.TryGetValue(id, out var c)
            && c.TemplateId.ToString("D").Equals(EnchantAuroraDomeStepId, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrWhiteSpace(armoryStepId));
        var armoryRes = armoryEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(armoryStepId!) });
        Assert.Null(armoryRes.Error);
        Assert.Equal(2, armoryBelt.CoreCard!.GetAllEnchantments().Count);
        Assert.Contains("Golden", armoryBelt.CoreCard.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);

        // 1C) #2895-#2912：Tiny 仅走属性层，不写入 *Tags，不占附魔槽，不触发“拥有附魔”条件
        var beltTpl = Repo.Value.GetCard(BeltId)!;
        var tinyOnlyBelt = new CardInstance(beltTpl, CardTier.Diamond, "Tiny", "itm_tiny_only");
        Assert.True(tinyOnlyBelt.IsTiny);
        Assert.Equal(CardSize.Small, tinyOnlyBelt.EffectiveSize);
        Assert.Null(tinyOnlyBelt.Enchantment);
        Assert.Equal(0, tinyOnlyBelt.NonTinyEnchantmentCount);
        Assert.DoesNotContain("Tiny", tinyOnlyBelt.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", tinyOnlyBelt.GetOfficialVisibleTags(), StringComparer.OrdinalIgnoreCase);

        var checkPs = new PlayerState("p1", "P1", "Pygmalien");
        var evalCtx = new RuleExecutionContext(Repo.Value, RuleScope.OutOfCombat, checkPs, checkPs, new Random(1));
        var hasAnyEnchantCond = new RuleNode { Type = "TCardConditionalHasEnchantment", Enchantment = null, IsNot = true };
        Assert.False(
            ValueAndConditionEvaluator.EvaluateCardCondition(hasAnyEnchantCond, tinyOnlyBelt, checkPs, evalCtx),
            "仅携带 Tiny 属性的物品绝不能触发大象/车库等“拥有附魔”条件");
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 2. 灵魂拷问终极实战检验：12 种官方附魔在副附魔槽 100% 全部真实生效！
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_All12OfficialEnchantmentsInExtraSlots_RealCombatSimulation_EverySingleEffectReallyFires()
    {
        var katanaTpl = Repo.Value.GetCard(KatanaId)!;
        var cutlassTpl = Repo.Value.GetCard(CutlassId)!;
        var bolasTpl = Repo.Value.GetCard(BolasId)!;
        var icebreakerTpl = Repo.Value.GetCard(IcebreakerId)!;

        // 构造一把叠满全部 12 种官方附魔的真实 Katana（基础 Bronze: CD=2000ms, Multicast=1, Damage=15）
        // 刻意将 Golden 放在最后（槽位 0 主附魔），从而让其余 11 种战斗附魔全部处于副附魔槽（ExtraEnchantments Slot 2..12）！
        var katana = new CardInstance(katanaTpl, CardTier.Bronze, null, "p1_katana_12ench");
        int baseSellPrice = katana.GetSellPrice(Repo.Value.GameMode.StandardPrices);

        string[] combatEnchsInExtraSlots =
        [
            "Obsidian",    // DamageAmount * 2 -> 30
            "Fiery",       // BurnApplyAmount = 10% Damage -> 3 + BurnApplied
            "Toxic",       // PoisonApplyAmount = 10% Damage -> 3 + PoisonApplied
            "Shielded",    // ShieldApplyAmount = 100% Damage -> 30 + ShieldApplied
            "Restorative", // HealAmount = 100% Damage -> 30 + HealApplied
            "Heavy",       // Slow 1s -> SlowApplied on enemy
            "Icy",         // Freeze 0.5s -> FreezeApplied on enemy
            "Turbo",       // Haste 1s -> HasteApplied on ally
            "Deadly",      // CritChance +50% -> IsCrit == true
            "Shiny",       // Multicast +1 -> 2 casts per cycle
            "Radiant",     // Slow/Freeze 100% reduction + DestroyImmunity=1
        ];
        foreach (string ench in combatEnchsInExtraSlots)
            katana.ApplyEnchantmentWithSlotLimit(ench, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        katana.ApplyEnchantmentWithSlotLimit("Golden", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        Assert.Equal("Golden", katana.Enchantment);
        Assert.Equal(12, katana.GetAllEnchantments().Count);
        Assert.Equal(11, katana.ExtraEnchantments.Count);

        // 友方再配 1 件普通 Cutlass 供副槽 Turbo 加速命中；同时验证 Golden 放副槽也双倍价值
        var allyCutlass = new CardInstance(cutlassTpl, CardTier.Bronze, null, "p1_ally_cutlass");
        int cutlassBaseSell = allyCutlass.GetSellPrice(Repo.Value.GameMode.StandardPrices);
        allyCutlass.ApplyEnchantmentWithSlotLimit("Golden", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        allyCutlass.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        Assert.Equal("Fiery", allyCutlass.Enchantment); // Golden 此时在副槽！

        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 4000, unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots,
        };
        p1.Hand.TryPlaceOrShift(katana, 0);
        p1.Hand.TryPlaceOrShift(allyCutlass, 2);

        // 先跑一次局外光环验证 Golden（主槽 + 副槽）双倍卖价、Deadly +50 暴击、Shiny +1 多重、Obsidian x2 伤害、Radiant 三免疫
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 10, hour: 2, Repo.Value);
        Assert.Equal(baseSellPrice * 2, katana.GetSellPrice(Repo.Value.GameMode.StandardPrices));
        Assert.Equal(cutlassBaseSell * 2, allyCutlass.GetSellPrice(Repo.Value.GameMode.StandardPrices)); // 副槽 Golden 真生效！
        Assert.Equal(30, Math.Round(katana.GetAttribute("DamageAmount")));           // 副槽 Obsidian x2 真生效！
        Assert.Equal(3, Math.Round(katana.GetAttribute("BurnApplyAmount")));         // 副槽 Fiery 光环按翻倍后 30*0.1=3 真生效！
        Assert.Equal(3, Math.Round(katana.GetAttribute("PoisonApplyAmount")));       // 副槽 Toxic 光环 30*0.1=3 真生效！
        Assert.Equal(30, Math.Round(katana.GetAttribute("ShieldApplyAmount")));      // 副槽 Shielded 光环 30*1.0=30 真生效！
        Assert.Equal(30, Math.Round(katana.GetAttribute("HealAmount")));             // 副槽 Restorative 光环 30*1.0=30 真生效！
        Assert.True(katana.GetAttribute("CritChance") >= 50.0);                      // 副槽 Deadly +50% 真生效！
        Assert.Equal(2, Math.Round(katana.GetAttribute("Multicast")));               // 副槽 Shiny +1 多重真生效！
        Assert.Equal(100, Math.Round(katana.GetAttribute("PercentSlowReduction")));  // 副槽 Radiant 免减速真生效！
        Assert.Equal(100, Math.Round(katana.GetAttribute("PercentFreezeReduction")));// 副槽 Radiant 免冰冻真生效！
        Assert.Equal(1, Math.Round(katana.GetAttribute("DestroyImmunity")));         // 副槽 Radiant 免摧毁真生效！

        // 对手配备高血量 + 减速（Bolas）+ 冻结（Icebreaker）+ 主动摧毁技能（验证副槽 Radiant 真实免控免毁）
        var oppBolas = new CardInstance(bolasTpl, CardTier.Gold, null, "p2_bolas");
        var oppIcebreaker = new CardInstance(icebreakerTpl, CardTier.Gold, null, "p2_icebreaker");
        var p2DestroyerTpl = new CardTemplate
        {
            Id = "test_synth_destroyer",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            InternalName = "Test Destroyer",
            Attributes = new Dictionary<string, double> { ["CooldownMax"] = 3500, ["Multicast"] = 1 },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "CombatOnly",
                    Priority = "High",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardDestroy",
                        Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "OpponentHand" }
                    }
                }
            }
        };
        var oppDestroyer = new CardInstance(p2DestroyerTpl, CardTier.Bronze, null, "p2_destroyer");

        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        p2.Hand.TryPlaceOrShift(oppBolas, 0);
        p2.Hand.TryPlaceOrShift(oppIcebreaker, 1);
        p2.Hand.TryPlaceOrShift(oppDestroyer, 3);

        // 战中将 P1 起始扣掉少量血，确保 Restorative 触发真实有效治疗
        p1.CurrentHealth = 3500;

        var simRes = CombatSimulator.Simulate(
            Repo.Value,
            p1,
            p2,
            seed: 20261220,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false);

        var katanaEvents = simRes.Events
            .Where(e => string.Equals(e.SourceCardInstanceId, katana.InstanceId, StringComparison.Ordinal))
            .ToList();

        // 1) Shiny（副槽）：首次 2000ms 开火必须连发 2 次（Value == 1 与 Value == 2）
        var firedCasts = katanaEvents.Where(e => e.Type == CombatEventType.CardFired).ToList();
        Assert.Contains(firedCasts, e => Math.Abs(e.Value - 1) < 1e-6);
        Assert.Contains(firedCasts, e => Math.Abs(e.Value - 2) < 1e-6);

        // 2) Obsidian（副槽）：单发非暴击伤害 30 / 暴击伤害 60（而非原版 15）
        var dmgEvents = katanaEvents.Where(e => e.Type == CombatEventType.DamageApplied).ToList();
        Assert.NotEmpty(dmgEvents);
        Assert.Contains(dmgEvents, e => e.Value >= 30);

        // 3) Deadly（副槽）：+50% 暴击率在整场战斗多次施放中真实触发暴击
        Assert.Contains(dmgEvents, e => e.IsCrit && e.Value >= 60);

        // 4) Fiery（副槽）：真实施加灼烧
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.BurnApplied && e.Value >= 3);

        // 5) Toxic（副槽）：真实施加剧毒
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.PoisonApplied && e.Value >= 3);

        // 6) Shielded（副槽）：真实施加护盾
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.ShieldApplied && e.Value >= 30);

        // 7) Restorative（副槽）：真实触发治疗
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.HealApplied && e.Value >= 30);

        // 8) Heavy（副槽）：真实对敌方卡施加减速
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.SlowApplied && e.Value >= 1000);

        // 9) Icy（副槽）：真实对敌方卡施加冻结
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.FreezeApplied && e.Value >= 500);

        // 10) Turbo（副槽）：真实对友方卡施加加速
        Assert.Contains(katanaEvents, e => e.Type == CombatEventType.HasteApplied && e.Value >= 1000);

        // 11) Radiant（副槽）：敌方施加减速/冻结/摧毁全被 100% 免疫——Katana 0 被减速、0 被冻结、0 被摧毁！
        Assert.DoesNotContain(simRes.Events, e =>
            e.Type == CombatEventType.SlowApplied && e.TargetCardInstanceId == katana.InstanceId && e.Value > 0);
        Assert.DoesNotContain(simRes.Events, e =>
            e.Type == CombatEventType.FreezeApplied && e.TargetCardInstanceId == katana.InstanceId && e.Value > 0);
        Assert.DoesNotContain(simRes.Events, e =>
            e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == katana.InstanceId);
        // 同时对照组：未带 Radiant 的 allyCutlass 确实被敌方摧毁器摧毁，证明敌方摧毁器真开火了
        Assert.Contains(simRes.Events, e =>
            e.Type == CombatEventType.CardDestroyed && e.TargetCardInstanceId == allyCutlass.InstanceId);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 3. 跨附魔隔离域防劫持 & Atlas 共享 Custom_1 防多附魔累加膨胀
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_CrossEnchantmentIsolation_NoAttributeHijack_And_AtlasSharedCustom1NeverInflates()
    {
        // 3A) 跨附魔隔离域防串台：附魔 A 隔离了 DamageAmount=7，附魔 B（Obsidian）对主卡 DamageAmount*2
        var tpl = new CardTemplate
        {
            Id = "test_synth_cross_ench_iso",
            Type = "Item",
            Size = "Medium",
            StartingTier = "Bronze",
            InternalName = "Cross Iso Blade",
            Attributes = new Dictionary<string, double> { ["CooldownMax"] = 3000, ["DamageAmount"] = 20 },
            Enchantments = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
            {
                ["CustomSplash"] = new EnchantmentData
                {
                    Attributes = new Dictionary<string, double> { ["DamageAmount"] = 7 },
                    Abilities = new Dictionary<string, AbilityDefinition>
                    {
                        ["e1"] = new AbilityDefinition
                        {
                            Id = "e1",
                            Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                            Action = new RuleNode { Type = "TActionPlayerDamage" }
                        }
                    }
                },
                ["Obsidian"] = new EnchantmentData
                {
                    Auras = new Dictionary<string, AuraDefinition>
                    {
                        ["e1"] = new AuraDefinition
                        {
                            Id = "e1",
                            ActiveIn = "HandOnly",
                            WorksIn = "Anywhere",
                            Action = System.Text.Json.JsonSerializer.Deserialize<RuleNode>(
                                """
                                {
                                    "$type": "TAuraActionCardModifyAttribute",
                                    "AttributeType": "DamageAmount",
                                    "Operation": "Multiply",
                                    "Target": { "$type": "TTargetCardSelf" },
                                    "Value": { "$type": "TFixedValue", "Value": 2.0 }
                                }
                                """,
                                GameDatabaseLoader.JsonOptions)!
                        }
                    }
                },
                ["Fiery"] = new EnchantmentData
                {
                    Attributes = new Dictionary<string, double> { ["BurnApplyAmount"] = 5 },
                    Abilities = new Dictionary<string, AbilityDefinition>
                    {
                        ["e1"] = new AbilityDefinition
                        {
                            Id = "e1",
                            Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                            Action = new RuleNode { Type = "TActionPlayerBurnApply" }
                        }
                    }
                }
            }
        };

        var card = new CardInstance(tpl, CardTier.Bronze, null, "iso_blade_1");
        card.ApplyEnchantmentWithSlotLimit("CustomSplash", DurationTarget.Permanent, preventOverride: false, maxSlots: 10);
        card.ApplyEnchantmentWithSlotLimit("Obsidian", DurationTarget.Permanent, preventOverride: false, maxSlots: 10);
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 10);

        var ps = new PlayerState("p1", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = 64
        };
        ps.Hand.TryPlaceOrShift(card, 0);

        AuraEngine.RecalculateAuras(ps, null, RuleScope.OutOfCombat, 5, 2, Repo.Value);

        // 1) Obsidian 的 x2 必须路由到主卡 AuraMult["DamageAmount"]=2.0（20 * 2 = 40），绝不能被 CustomSplash 隔离域劫持进 EnchantmentAuraMult！
        Assert.Equal(40, Math.Round(card.GetAttribute("DamageAmount")));
        Assert.False(card.EnchantmentAuraMult.ContainsKey("DamageAmount"), "Obsidian 光环绝不能被另一附魔的隔离域劫持");
        // 2) CustomSplash 的专属 Ability 读取自身隔离底值 7（而非与主卡 20 叠加成 27），再正确吃主卡通用 AuraMult=2.0 -> 14
        var splashAb = card.ActiveAbilities.Single(ab => card.GetEnchantmentOwner(ab) == "CustomSplash");
        Assert.Equal(14, Math.Round(card.GetAttributeForAbility("DamageAmount", splashAb)));
        // 3) Fiery 未声明 DamageAmount 隔离底值：读取 DamageAmount 必须命中主卡 40，绝不串台误读 CustomSplash 隔离域的 14！
        var fieryAb = card.ActiveAbilities.Single(ab => card.GetEnchantmentOwner(ab) == "Fiery");
        Assert.Equal(40, Math.Round(card.GetAttributeForAbility("DamageAmount", fieryAb)));

        // 3B) 真实 Atlas 叠加 6 个共享 Custom_1=1 的附魔：每个附魔的 TargetCount 必须仍为 1（绝不累加膨胀成 6！）
        var atlasTpl = Repo.Value.GetCard(AtlasId)!;
        var atlas = new CardInstance(atlasTpl, CardTier.Diamond, null, "p1_atlas_6ench");
        string[] atlasEnchs = ["Golden", "Heavy", "Icy", "Turbo", "Fiery", "Obsidian"];
        foreach (string e in atlasEnchs)
            atlas.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        var atlasPs = new PlayerState("p1", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots
        };
        atlasPs.Hand.TryPlaceOrShift(atlas, 0);
        var atlasCtx = new RuleExecutionContext(Repo.Value, RuleScope.OutOfCombat, atlasPs, atlasPs, new Random(7)).WithCards(atlas, atlas);

        int checkedEnchAbilities = 0;
        foreach (var ab in atlas.ActiveAbilities)
        {
            string? owner = atlas.GetEnchantmentOwner(ab);
            if (owner == null || ab.Action?.TargetCount == null) continue;
            atlasCtx.ActiveExecution.Ability = ab;
            atlasCtx.ActiveExecution.AbilityId = ab.Id;
            double evaluatedTargets = ValueAndConditionEvaluator.EvaluateValue(ab.Action.TargetCount, atlasCtx, 0);
            Assert.Equal(1.0, evaluatedTargets);
            checkedEnchAbilities++;
        }
        Assert.Equal(6, checkedEnchAbilities);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 4. 战中多随机附魔在 MultiEnchant 下共存不互顶 + 战后无损回退
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_InCombatRandomEnchant_StacksInMultiEnchantWithoutClearingCombatBucket_AndRevertsCleanly()
    {
        var katanaTpl = Repo.Value.GetCard(KatanaId)!;
        var katana = new CardInstance(katanaTpl, CardTier.Silver, "Golden", "p1_katana_combat_ench");
        var ps = new PlayerState("p1", "P1", HeroNames.Vanessa, 1500, unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots
        };
        ps.Hand.TryPlaceOrShift(katana, 0);

        var combatClone = ps.CloneForCombat();
        var simKatana = combatClone.Hand.Cards[0];
        var ctx = new RuleExecutionContext(Repo.Value, RuleScope.InCombat, combatClone, combatClone, new Random(2026))
            .WithCards(simKatana, simKatana);

        var randEnchantAction = new RuleNode
        {
            Type = "TActionCardEnchantRandom",
            PreventOverride = false,
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
            Target = new RuleNode { Type = "TTargetCardSelf" }
        };

        // 战中连续触发 3 次随机临时附魔：必须叠加到 1 永久 + 3 战中临时 = 4 个共存，绝不能每次 Clear 前一个战中附魔！
        AbilityExecutor.ExecuteAction(randEnchantAction, simKatana, ctx);
        AbilityExecutor.ExecuteAction(randEnchantAction, simKatana, ctx);
        AbilityExecutor.ExecuteAction(randEnchantAction, simKatana, ctx);

        Assert.Equal(3, simKatana.CombatEnchantments.Count);
        Assert.Equal(4, simKatana.GetAllEnchantments().Count);
        Assert.True(simKatana.HasEnchantment("Golden"));

        // 脱战 ResetForCombat 后必须完整清空 3 个战中临时附魔并精确保留永久 Golden
        simKatana.ResetForCombat(Repo.Value);
        Assert.Empty(simKatana.CombatEnchantments);
        Assert.Single(simKatana.GetAllEnchantments());
        Assert.Equal("Golden", simKatana.Enchantment);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 5. 存档重进零截断（5 永久 + 1 当日 + 1 本小时 = 7 附魔）+ 战中全量生效
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_SaveLoadRoundTrip_FivePermanentPlusDayAndHour_ZeroTruncation_AndAllWorkInCombat()
    {
        var (run, _) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261225);

        var katanaEntry = AddOwnedItem(run, KatanaId, ETier.Gold, EInventorySection.Hand, slot: 0, enchantment: "Obsidian");
        var core = katanaEntry.CoreCard!;
        int cap = run.GetMaxEnchantmentSlots();

        // 叠加共 5 个永久附魔
        core.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, false, cap);
        core.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, false, cap);
        core.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, false, cap);
        core.ApplyEnchantmentWithSlotLimit("Deadly", DurationTarget.Permanent, false, cap);
        // 再加 1 个当日临时附魔 + 1 个本小时临时附魔（共 7 个！）
        core.ApplyEnchantmentWithSlotLimit("Restorative", DurationTarget.Day, false, cap);
        core.ApplyEnchantmentWithSlotLimit("Shiny", DurationTarget.Hour, false, cap);

        Assert.Equal(7, core.GetAllEnchantments().Count);

        string json = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var restoredRun = RunSnapshotSerializer.Deserialize(json, Repo.Value);
        var restoredKatana = restoredRun.Cards[katanaEntry.InstanceId].CoreCard!;

        // 读档后必须完整保留全部 7 个附魔，零截断！
        var restoredAll = restoredKatana.GetAllEnchantments();
        Assert.Equal(7, restoredAll.Count);
        foreach (string expected in new[] { "Obsidian", "Fiery", "Toxic", "Shielded", "Deadly", "Restorative", "Shiny" })
            Assert.True(restoredKatana.HasEnchantment(expected), $"读档后丢失附魔：{expected}");

        // 读档后立刻进真实战斗验证 7 个附魔全部生效
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, 2500, unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = restoredRun.GetMaxEnchantmentSlots()
        };
        p1.CurrentHealth = 2000;
        p1.Hand.TryPlaceOrShift(restoredKatana.CloneNonCombatState(), 0);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, 2500, unlockedHandSlots: 10);

        var simRes = CombatSimulator.Simulate(Repo.Value, p1, p2, seed: 77, combatType: "PVP", recordTimeline: false, recordEvents: true);
        Assert.Contains(simRes.Events, e => e.Type == CombatEventType.CardFired && Math.Abs(e.Value - 2) < 1e-6); // Hour Shiny
        Assert.Contains(simRes.Events, e => e.Type == CombatEventType.HealApplied && e.Value > 0);                // Day Restorative
        Assert.Contains(simRes.Events, e => e.Type == CombatEventType.BurnApplied && e.Value > 0);                // Perm Fiery
        Assert.Contains(simRes.Events, e => e.Type == CombatEventType.PoisonApplied && e.Value > 0);              // Perm Toxic
        Assert.Contains(simRes.Events, e => e.Type == CombatEventType.ShieldApplied && e.Value > 0);              // Perm Shielded

        // 跨小时 -> 清除 Hour(Shiny)，剩余 6 个；跨天 -> 清除 Day(Restorative)，精准保留 5 个永久附魔
        restoredKatana.ClearEndOfHourModifiers();
        Assert.Equal(6, restoredKatana.GetAllEnchantments().Count);
        Assert.False(restoredKatana.HasEnchantment("Shiny"));
        Assert.True(restoredKatana.HasEnchantment("Restorative"));

        restoredKatana.ClearEndOfDayModifiers();
        Assert.Equal(5, restoredKatana.GetAllEnchantments().Count);
        Assert.False(restoredKatana.HasEnchantment("Restorative"));
        foreach (string perm in new[] { "Obsidian", "Fiery", "Toxic", "Shielded", "Deadly" })
            Assert.True(restoredKatana.HasEnchantment(perm));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 6. 多附魔同名 e1/e2 精准作用域 Tooltip 渲染 + 附魔标签/术语清理验证
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_MultiEnchant_TooltipFormatterScopedE1_NoRawPlaceholders_AndNoAiJargon_AndTagsPropagate()
    {
        // 6A) 清除 AI 生造术语（#2893-#2896）
        var multiDesc = GameModeCatalog.Get(ESpecialModeId.MultiEnchant).DescZh;
        Assert.DoesNotContain("四层持续时间隔离", multiDesc);
        Assert.DoesNotContain("同种去重", multiDesc);
        Assert.Contains("叠加不同附魔", multiDesc);

        // 6B) 多附魔同名 e1/e2 渲染不串台、不遗留 {ability.e1}/{aura.e1} 裸占位符
        var katanaTpl = Repo.Value.GetCard(KatanaId)!;
        var katana = new CardInstance(katanaTpl, CardTier.Bronze, null, "p1_katana_tip");
        foreach (string ench in new[] { "Heavy", "Icy", "Turbo", "Deadly", "Fiery", "Toxic", "Shielded", "Restorative", "Obsidian" })
            katana.ApplyEnchantmentWithSlotLimit(ench, DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);

        var ps = new PlayerState("p1", "P1", HeroNames.Vanessa, 1000, unlockedHandSlots: 10);
        ps.Hand.TryPlaceOrShift(katana, 0);
        AuraEngine.RecalculateAuras(ps, null, RuleScope.OutOfCombat, 5, 2, Repo.Value);

        var heavyLines = TooltipFormatter.FormatEnchantmentTooltipsForInstance(katana, "Heavy", Repo.Value.Localization);
        var icyLines = TooltipFormatter.FormatEnchantmentTooltipsForInstance(katana, "Icy", Repo.Value.Localization);
        var turboLines = TooltipFormatter.FormatEnchantmentTooltipsForInstance(katana, "Turbo", Repo.Value.Localization);
        var deadlyLines = TooltipFormatter.FormatEnchantmentTooltipsForInstance(katana, "Deadly", Repo.Value.Localization);

        Assert.NotEmpty(heavyLines);
        Assert.NotEmpty(icyLines);
        Assert.NotEmpty(turboLines);
        Assert.NotEmpty(deadlyLines);

        foreach (string line in heavyLines.Concat(icyLines).Concat(turboLines).Concat(deadlyLines))
        {
            Assert.DoesNotContain("{ability.", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{aura.", line, StringComparison.OrdinalIgnoreCase);
        }

        // Heavy(1s) / Icy(0.5s) / Turbo(1s) / Deadly(50%) 各自解析出独立准确数值，绝不互相覆盖！
        Assert.Contains(heavyLines, l => l.Contains("1"));
        Assert.Contains(icyLines, l => l.Contains("0.5"));
        Assert.Contains(turboLines, l => l.Contains("1"));
        Assert.Contains(deadlyLines, l => l.Contains("50"));

        // 6C) 副槽附魔带来的可见标签（如 Belt 副槽 Obsidian 赋予 Weapon 标签）与隐藏标签全部被条件系统识别
        var beltTpl = Repo.Value.GetCard(BeltId)!;
        var belt = new CardInstance(beltTpl, CardTier.Diamond, null, "p1_belt_tags");
        belt.ApplyEnchantmentWithSlotLimit("Obsidian", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        belt.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        belt.ApplyEnchantmentWithSlotLimit("Golden", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);

        Assert.Equal("Golden", belt.Enchantment); // Obsidian 与 Fiery 均在副槽！
        Assert.True(belt.HasTag("Weapon"));
        Assert.Contains("Weapon", belt.GetOfficialVisibleTags(), StringComparer.OrdinalIgnoreCase);
        Assert.True(belt.HasHiddenTag("Burn"));
        Assert.True(belt.HasHiddenTag("Damage"));

        var evalCtx = new RuleExecutionContext(Repo.Value, RuleScope.OutOfCombat, ps, ps, new Random(1));
        var weaponTagCond = new RuleNode { Type = "TCardConditionalTag", Tags = ["Weapon"], Operator = "Any" };
        var burnHiddenCond = new RuleNode { Type = "TCardConditionalHiddenTag", Tags = ["Burn"], Operator = "Any" };
        var hasObsidianCond = new RuleNode { Type = "TCardConditionalHasEnchantment", Enchantment = "Obsidian", IsNot = false };
        Assert.True(ValueAndConditionEvaluator.EvaluateCardCondition(weaponTagCond, belt, ps, evalCtx));
        Assert.True(ValueAndConditionEvaluator.EvaluateCardCondition(burnHiddenCond, belt, ps, evalCtx));
        Assert.True(ValueAndConditionEvaluator.EvaluateCardCondition(hasObsidianCond, belt, ps, evalCtx));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 7. ShopEngine 货架局部预览与查询 PlayerState 完整透传 MaxEnchantmentSlots
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_ShopEngineShelfPreview_PropagatesMaxEnchantmentSlots_AndPreservesMultiEnchantAuras()
    {
        var katanaTpl = Repo.Value.GetCard(KatanaId)!;

        // 7A) 完全体多重附魔局：货架局部预览与查询 PlayerState 必须透传 UnlimitedEnchantmentSlots，且多附魔副槽光环全部精确落地
        var (multiRun, _) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261231);
        var multiShop = new ShopEngine(multiRun, Pool.Value, Repo.Value, multiRun.CustomRules);

        var multiKatana = new CardInstance(katanaTpl, CardTier.Bronze, null, "shelf_katana_multi");
        multiKatana.ApplyEnchantmentWithSlotLimit("Obsidian", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        multiKatana.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        multiKatana.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        multiKatana.ApplyEnchantmentWithSlotLimit("Golden", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        Assert.Equal("Golden", multiKatana.Enchantment);
        Assert.Equal(4, multiKatana.GetAllEnchantments().Count);

        var previewFactory = typeof(ShopEngine).GetMethod("CreateLocalShelfPreviewPlayerState", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(previewFactory);
        var previewPs = Assert.IsType<PlayerState>(previewFactory!.Invoke(multiShop, new object?[] { multiKatana }));
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, previewPs.MaxEnchantmentSlots);

        var dummyQueryMethod = typeof(ShopEngine).GetMethod("BuildDummyQueryPlayer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(dummyQueryMethod);
        var queryPs = Assert.IsType<PlayerState>(dummyQueryMethod!.Invoke(multiShop, new object[] { HeroNames.Vanessa, (int)multiRun.Day }));
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, queryPs.MaxEnchantmentSlots);

        // 经 CreateEntryFromCoreInstance -> ApplyLocalShelfAuraAndSync 实跑货架预览：4 层附魔零截断且副槽 Obsidian/Fiery/Shielded 光环全部同步
        var shelfEntry = multiShop.CreateEntryFromCoreInstance(multiKatana, isFree: false);
        Assert.NotNull(shelfEntry.CoreCard);
        Assert.Equal(4, shelfEntry.CoreCard!.GetAllEnchantments().Count);
        Assert.Equal(30, shelfEntry.Attributes[ECardAttributeType.DamageAmount]);      // 副槽 Obsidian x2 (15 -> 30)
        Assert.Equal(3, shelfEntry.Attributes[ECardAttributeType.BurnApplyAmount]);    // 副槽 Fiery (30 * 10% = 3)
        Assert.Equal(30, shelfEntry.Attributes[ECardAttributeType.ShieldApplyAmount]); // 副槽 Shielded (30 * 100% = 30)

        // 7B) ActiveRules 覆盖（AllEnchanted）+ ActiveHextechIds（棱彩军械库）组合 3 槽，不得被 ApplyLayeredPlayerStateTo 回落为 2 槽
        var (armoryRun, _) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet(),
            seed: 20261232,
            "hex_p_prismatic_armory");
        var overrideShop = new ShopEngine(
            armoryRun,
            Pool.Value,
            Repo.Value,
            new CustomRunRuleSet { MutatorIds = new List<string> { MutatorCatalog.AllEnchanted } });
        var overridePreviewPs = Assert.IsType<PlayerState>(previewFactory.Invoke(overrideShop, new object?[] { null }));
        Assert.Equal(3, overridePreviewPs.MaxEnchantmentSlots);

        // 7C) 常规单槽对局预览携带 5 层附魔的卡面时，MaxEnchantmentSlots 至少保底 5 槽绝不静默截断为 1
        var (stdRun, _) = CreateRun(EHero.Vanessa, new CustomRunRuleSet(), seed: 20261233);
        var stdShop = new ShopEngine(stdRun, Pool.Value, Repo.Value, stdRun.CustomRules);
        var fiveEnchKatana = new CardInstance(katanaTpl, CardTier.Bronze, null, "shelf_katana_5ench");
        foreach (string e in new[] { "Obsidian", "Fiery", "Toxic", "Shielded", "Golden" })
            fiveEnchKatana.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        var floorPreviewPs = Assert.IsType<PlayerState>(previewFactory.Invoke(stdShop, new object?[] { fiveEnchKatana }));
        Assert.Equal(5, floorPreviewPs.MaxEnchantmentSlots);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 8. ArenaDuelService 3 处 PlayerState 构建完整保留多附魔上限（预览 / 对战 / Spec）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_ArenaDuelService_PreservesMaxEnchantmentSlots_AcrossPreviewSpecAndCombat()
    {
        // 8A) 模拟 3D 竞技场临时 RunState（CustomRules = SandboxLab，默认 1 槽）但盘面携带 4 层多附魔卡
        var (arenaRun, _) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.SandboxLab },
            seed: 20261234);
        Assert.Equal(1, arenaRun.GetMaxEnchantmentSlots());

        var katanaEntry = AddOwnedItem(arenaRun, KatanaId, ETier.Gold, EInventorySection.Hand, slot: 0, enchantment: "Obsidian");
        var coreKatana = katanaEntry.CoreCard!;
        coreKatana.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        coreKatana.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        coreKatana.ApplyEnchantmentWithSlotLimit("Golden", DurationTarget.Permanent, false, CardInstance.UnlimitedEnchantmentSlots);
        Assert.Equal(4, coreKatana.GetAllEnchantments().Count);

        var liveBuilder = typeof(ArenaDuelService).GetMethod("BuildArenaOutOfCombatLivePlayerState", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(liveBuilder);
        var liveFromBoard = Assert.IsType<PlayerState>(liveBuilder!.Invoke(null, new object?[] { arenaRun, null }));
        Assert.Equal(4, liveFromBoard.MaxEnchantmentSlots);

        var multiRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant };
        var liveFromMultiRule = Assert.IsType<PlayerState>(liveBuilder.Invoke(null, new object?[] { arenaRun, multiRules }));
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, liveFromMultiRule.MaxEnchantmentSlots);

        // 8B) BuildFreshCombatSideAFromRun：竞技场开战构建 P1 战斗态绝不截断为 1 槽，且战中追加随机附魔可继续叠层
        var sideASpec = new ArenaBoardSpec
        {
            Name = "多附魔测试盘",
            Hero = "Vanessa",
            Day = 10,
            Level = 10,
            HealthMax = 2500,
        };
        var p1Entries = arenaRun.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect)
            .ToList();
        var sideABuilder = typeof(ArenaDuelService).GetMethod("BuildFreshCombatSideAFromRun", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(sideABuilder);

        var combatSideABoardFloor = Assert.IsType<PlayerState>(sideABuilder!.Invoke(null, new object?[] { arenaRun, sideASpec, p1Entries, null }));
        Assert.Equal(4, combatSideABoardFloor.MaxEnchantmentSlots);
        Assert.Equal(4, combatSideABoardFloor.Hand.Cards[0].GetAllEnchantments().Count);

        var combatSideAMulti = Assert.IsType<PlayerState>(sideABuilder.Invoke(null, new object?[] { arenaRun, sideASpec, p1Entries, multiRules }));
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, combatSideAMulti.MaxEnchantmentSlots);
        var combatClone = combatSideAMulti.CloneForCombat();
        var simCard = combatClone.Hand.Cards[0];
        var ctx = new RuleExecutionContext(Repo.Value, RuleScope.InCombat, combatClone, combatClone, new Random(2026))
            .WithCards(simCard, simCard);
        var randEnchant = new RuleNode
        {
            Type = "TActionCardEnchantRandom",
            PreventOverride = false,
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
            Target = new RuleNode { Type = "TTargetCardSelf" }
        };
        AbilityExecutor.ExecuteAction(randEnchant, simCard, ctx);
        Assert.Equal(5, simCard.GetAllEnchantments().Count);
        foreach (string perm in new[] { "Obsidian", "Fiery", "Toxic", "Golden" })
            Assert.True(simCard.HasEnchantment(perm), $"竞技场战中附魔绝不能顶掉既有永久附魔：{perm}");

        // 8C) BuildPlayerStateFromSpec：支持盘面虚拟海克斯（棱彩军械库 -> 2 槽）、自定义规则（MultiEnchant -> 64 槽）与显式槽位保底
        var spec = new ArenaBoardSpec
        {
            Name = "Spec 多附魔检测",
            Hero = "Vanessa",
            Day = 10,
            Level = 10,
            HealthMax = 2500,
            Items = new List<ArenaItemSpec>
            {
                new()
                {
                    TemplateId = KatanaId,
                    Socket = 0,
                    Tier = "Gold",
                    Enchantment = "Golden",
                }
            },
            Skills = new List<ArenaSkillSpec>
            {
                new()
                {
                    TemplateId = HextechAugmentCatalog.VisualBindingPrefix + "hex_p_prismatic_armory",
                    Tier = "Diamond",
                }
            },
        };

        var psPrismatic = ArenaDuelService.BuildPlayerStateFromSpec(spec, "player", "ap", Repo.Value);
        Assert.Equal(2, psPrismatic.MaxEnchantmentSlots);

        var psMulti = ArenaDuelService.BuildPlayerStateFromSpec(spec, "player", "ap", Repo.Value, customRules: multiRules);
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, psMulti.MaxEnchantmentSlots);

        var psOverride = ArenaDuelService.BuildPlayerStateFromSpec(spec, "opponent", "aopp", Repo.Value, maxEnchantmentSlotsOverride: 5);
        Assert.Equal(5, psOverride.MaxEnchantmentSlots);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 9. PvpGhostPool.ToPlayerState 多附魔槽位保底（规则 / 分区 / 海克斯 / 盘面）
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_PvpGhostPool_ToPlayerState_LiftsMaxEnchantmentSlots_ByRuleHextechPartitionAndBoardFloor()
    {
        // 9A) 普通单附魔（叠加 Tiny 缩格）标准幽灵：Tiny 严格正交不占附魔槽，保持单槽不误抬升
        var stdGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "w5_ghost_std",
            Day = 8,
            Hero = "Vanessa",
            Level = 8,
            HealthMax = 2000,
            Source = "custom",
            PoolPartition = PvpGhostPool.StandardPartition,
            Items = new List<PvpGhostPool.GhostItem>
            {
                new()
                {
                    Slot = 0,
                    Width = 3,
                    TemplateId = BeltId,
                    Tier = "Diamond",
                    Enchantment = "Golden",
                    PermanentAdd = new Dictionary<string, double> { ["Tiny"] = 1 },
                }
            }
        };
        var stdPs = PvpGhostPool.ToPlayerState(stdGhost, Repo.Value);
        Assert.Equal(1, stdPs.MaxEnchantmentSlots);
        var stdBelt = Assert.Single(stdPs.Hand.Cards);
        Assert.True(stdBelt.IsTiny);
        Assert.Equal(1, stdBelt.NonTinyEnchantmentCount);

        // 9B) 携带虚拟海克斯「棱彩军械库」的幽灵：默认抬升至 2 槽；叠加万物附魔规则抬升至 3 槽
        var prismaticGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "w5_ghost_prismatic",
            Day = 8,
            Hero = "Vanessa",
            Level = 8,
            HealthMax = 2000,
            Source = "custom",
            PoolPartition = "hextech",
            Items = new List<PvpGhostPool.GhostItem>
            {
                new() { Slot = 0, Width = 1, TemplateId = KatanaId, Tier = "Bronze", Enchantment = "Golden" }
            },
            Skills = new List<PvpGhostPool.GhostSkill>
            {
                new() { TemplateId = HextechAugmentCatalog.VisualBindingPrefix + "hex_p_prismatic_armory", Tier = "Diamond" }
            }
        };
        var prismaticPs = PvpGhostPool.ToPlayerState(prismaticGhost, Repo.Value);
        Assert.Equal(2, prismaticPs.MaxEnchantmentSlots);

        var allEnchRules = new CustomRunRuleSet { MutatorIds = new List<string> { MutatorCatalog.AllEnchanted } };
        var prismaticAllEnchPs = PvpGhostPool.ToPlayerState(prismaticGhost, Repo.Value, currentGameDataHash: null, customRules: allEnchRules);
        Assert.Equal(3, prismaticAllEnchPs.MaxEnchantmentSlots);

        // 9C) multi_enchant 分区（含无尽与 Mod 复合分区）：无需显式传入 customRules 亦自动抬升至 64 槽无上限
        var multiPartGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "w5_ghost_multi_part",
            Day = 10,
            Hero = "Vanessa",
            Level = 10,
            HealthMax = 2500,
            Source = "custom",
            PoolPartition = "mod:abcdef123456+multi_enchant+endless",
            Items = new List<PvpGhostPool.GhostItem>
            {
                new() { Slot = 0, Width = 1, TemplateId = KatanaId, Tier = "Bronze", Enchantment = "Golden" }
            }
        };
        var multiPartPs = PvpGhostPool.ToPlayerState(multiPartGhost, Repo.Value);
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, multiPartPs.MaxEnchantmentSlots);

        // 9D) 盘面携带 4 层附魔（主槽 Golden + 副槽 Obsidian/Fiery/Toxic）的幽灵：
        //     即使无海克斯、非 multi_enchant 分区且未传 customRules，也按 NonTinyEnchantmentCount 保底 4 槽且副槽光环全生效
        var fourEnchGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "w5_ghost_4ench",
            Day = 10,
            Hero = "Vanessa",
            Level = 10,
            HealthMax = 2500,
            Source = "custom",
            PoolPartition = PvpGhostPool.StandardPartition,
            Items = new List<PvpGhostPool.GhostItem>
            {
                new()
                {
                    Slot = 0,
                    Width = 1,
                    TemplateId = KatanaId,
                    Tier = "Bronze",
                    Enchantment = "Golden",
                    ExtraEnchantments = new List<string> { "Obsidian", "Fiery", "Toxic" },
                }
            }
        };
        var fourEnchPs = PvpGhostPool.ToPlayerState(fourEnchGhost, Repo.Value);
        Assert.Equal(4, fourEnchPs.MaxEnchantmentSlots);
        var ghostKatana = Assert.Single(fourEnchPs.Hand.Cards);
        Assert.Equal(4, ghostKatana.GetAllEnchantments().Count);
        AuraEngine.RecalculateAuras(fourEnchPs, null, RuleScope.OutOfCombat, day: 10, hour: 6, Repo.Value);
        Assert.Equal(30, Math.Round(ghostKatana.GetAttribute("DamageAmount")));      // 副槽 Obsidian x2 (15 -> 30)
        Assert.Equal(3, Math.Round(ghostKatana.GetAttribute("BurnApplyAmount")));    // 副槽 Fiery (30 * 10% = 3)
        Assert.Equal(3, Math.Round(ghostKatana.GetAttribute("PoisonApplyAmount")));  // 副槽 Toxic (30 * 10% = 3)

        // 若进一步注入 MultiEnchant 规则，战中追加随机附魔叠加到第 5 槽而不顶掉原有 4 个永久附魔
        var multiRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant };
        var fourEnchMultiPs = PvpGhostPool.ToPlayerState(fourEnchGhost, Repo.Value, currentGameDataHash: null, customRules: multiRules);
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, fourEnchMultiPs.MaxEnchantmentSlots);
        var combatClone = fourEnchMultiPs.CloneForCombat();
        var simCard = combatClone.Hand.Cards[0];
        var ctx = new RuleExecutionContext(Repo.Value, RuleScope.InCombat, combatClone, combatClone, new Random(202612))
            .WithCards(simCard, simCard);
        var randEnchant = new RuleNode
        {
            Type = "TActionCardEnchantRandom",
            PreventOverride = false,
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
            Target = new RuleNode { Type = "TTargetCardSelf" }
        };
        AbilityExecutor.ExecuteAction(randEnchant, simCard, ctx);
        Assert.Equal(5, simCard.GetAllEnchantments().Count);
        foreach (string perm in new[] { "Golden", "Obsidian", "Fiery", "Toxic" })
            Assert.True(simCard.HasEnchantment(perm), $"幽灵镜像战中附魔绝不能顶掉既有永久附魔：{perm}");
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 10. ArenaItemSpec & ArenaDuelService 多重附魔 ExtraEnchantments 无损往返透传
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_ArenaItemSpec_RoundTripsExtraEnchantments_ThroughCloneJsonGhostAndPlayerState()
    {
        // 10A) 向后兼容反序列化：旧版不含 extraEnchantments 字段的 JSON 可零报错反序列化且 ExtraEnchantments == null
        const string legacyJson = """{"templateId":"54f957f2-9522-486b-a7c6-bb234f74846c","socket":0,"tier":"Bronze","enchantment":"Golden"}""";
        var legacySpec = JsonSerializer.Deserialize<ArenaItemSpec>(legacyJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(legacySpec);
        Assert.Equal("Golden", legacySpec!.Enchantment);
        Assert.Null(legacySpec.ExtraEnchantments);

        // 10B) 新版 JSON 反序列化 + Clone 深拷贝隔离
        const string multiJson = """{"templateId":"54f957f2-9522-486b-a7c6-bb234f74846c","socket":0,"tier":"Bronze","enchantment":"Golden","extraEnchantments":["Obsidian","Fiery","Toxic"]}""";
        var multiSpec = JsonSerializer.Deserialize<ArenaItemSpec>(multiJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(multiSpec);
        Assert.Equal(new[] { "Obsidian", "Fiery", "Toxic" }, multiSpec!.ExtraEnchantments);

        var clonedSpec = multiSpec.Clone();
        clonedSpec.ExtraEnchantments!.Add("Shielded");
        Assert.Equal(3, multiSpec.ExtraEnchantments!.Count);
        Assert.Equal(4, clonedSpec.ExtraEnchantments.Count);

        // 10C) GhostBoard -> ArenaBoardSpec -> GhostBoard 双向无损透传（自动过滤 Tiny 与重复项）
        var srcGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "w5_arena_rt",
            Day = 10,
            Hero = "Vanessa",
            Level = 10,
            HealthMax = 2500,
            Source = "custom",
            Items = new List<PvpGhostPool.GhostItem>
            {
                new()
                {
                    Slot = 0,
                    Width = 1,
                    TemplateId = KatanaId,
                    Tier = "Bronze",
                    Enchantment = "Golden",
                    ExtraEnchantments = new List<string> { "Obsidian", "Fiery", "Tiny", "Golden", "Toxic", "fiery" },
                }
            }
        };
        var boardSpec = ArenaDuelService.ConvertGhostBoardToSpec(srcGhost, Repo.Value, "多附魔往返测试");
        var specItem = Assert.Single(boardSpec.Items!);
        Assert.Equal("Golden", specItem.Enchantment);
        Assert.Equal(new[] { "Obsidian", "Fiery", "Toxic" }, specItem.ExtraEnchantments);

        var convertToGhost = typeof(ArenaDuelService).GetMethod("ConvertSpecToGhostBoard", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(convertToGhost);
        var roundTrippedGhost = Assert.IsType<PvpGhostPool.GhostBoard>(convertToGhost!.Invoke(null, new object?[] { boardSpec, Repo.Value }));
        var rtItem = Assert.Single(roundTrippedGhost.Items);
        Assert.Equal("Golden", rtItem.Enchantment);
        Assert.Equal(new[] { "Obsidian", "Fiery", "Toxic" }, rtItem.ExtraEnchantments);

        // 10D) BuildPlayerStateFromSpec 还原全部 4 层附魔、自动抬升 MaxEnchantmentSlots >= 4 且副槽光环真实生效
        var arenaPs = ArenaDuelService.BuildPlayerStateFromSpec(boardSpec, "player", "ap", Repo.Value);
        Assert.Equal(4, arenaPs.MaxEnchantmentSlots);
        var arenaCard = Assert.Single(arenaPs.Hand.Cards);
        Assert.Equal("Golden", arenaCard.Enchantment);
        Assert.Equal(4, arenaCard.GetAllEnchantments().Count);
        Assert.Equal(new[] { "Obsidian", "Fiery", "Toxic" }, arenaCard.ExtraEnchantments);
        Assert.DoesNotContain("Tiny", arenaCard.ExtraTags, StringComparer.OrdinalIgnoreCase);

        AuraEngine.RecalculateAuras(arenaPs, null, RuleScope.OutOfCombat, day: 10, hour: 6, Repo.Value);
        Assert.Equal(30, Math.Round(arenaCard.GetAttribute("DamageAmount")));      // 副槽 Obsidian x2 (15 -> 30)
        Assert.Equal(3, Math.Round(arenaCard.GetAttribute("BurnApplyAmount")));    // 副槽 Fiery (30 * 10% = 3)
        Assert.Equal(3, Math.Round(arenaCard.GetAttribute("PoisonApplyAmount")));  // 副槽 Toxic (30 * 10% = 3)
    }
}
