using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 阶段二全栈五路审计修复专项回归测试：
/// 覆盖 Engine、Planner、Server、Data、Launcher（反射加载 Release BazaarLauncher.dll）全部关键 P0/P1 修复点。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class SwarmFullAuditRegressionTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private readonly Wave2CLauncherAssemblyFixture _launcherFx;

    public SwarmFullAuditRegressionTests(Wave2CLauncherAssemblyFixture launcherFx)
    {
        _launcherFx = launcherFx;
    }

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    // 真实 GameData.db 卡牌 GUID 常量
    private const string DartsId = "29f00f8e-e98b-4b7b-a233-4520e7680b84";
    private const string PaperClipBowId = "5b205ebf-dc4a-46de-abb4-494cb73b5f02";
    private const string UpgradeHammerId = "19379b88-4fe5-474c-a254-d266c0435bf4";
    private const string AtmId = "c926fac8-f9ba-4430-a01a-a71a32c501c7";
    private const string BeehiveId = "6676145e-d1e2-469a-b111-d5c4edfc0a30";
    private const string GrabinatorId = "bd46ceff-a181-49f2-ac60-a769a062cb6d";
    private const string BassId = "04312f35-0ac9-4fd0-9118-6367be0d4690";
    private const string ChunkOfLeadId = "ef20ec33-7990-41b8-8d8e-47514b503612";
    private const string ChunkOfGoldId = "0c8298ad-3001-4631-9bed-df11a7425ced";
    private const string MerchantClubId = "359f5a82-92cb-49ae-9dcd-94df99646f34";
    private const string FlyingPotionId = "61ddd1bd-9b9c-4a31-93bc-4fbcd148fc64";
    private const string TethersId = "4bb19ca8-9729-423d-8e15-6053314b51df";
    private const string OctopusId = "82d41afc-d1a9-41ee-a03d-fd9305bef8b5";
    private const string BlazehowlWardenId = "d09ea5e5-484f-491f-8c78-167a9a13c801";
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string SoulstoneId = "2e3f4a5b-6c7d-8e9f-0a1b-2c3d4e5f6a7b";
    private const string CrookId = "d903dda8-9c30-4325-a727-c885ad972025";
    private const string LionCaneId = "9a7d5711-0f04-465b-b5d1-6217126e45e6";
    private const string ScalpelId = "1d8436a7-1b60-4b4e-bed0-4881aebf6590";
    private const string VialOfBloodId = "08bb5055-bd8d-4f86-bff6-24f8cb47f509";
    private const string GramophoneId = "b6afda86-9dec-4580-b1e3-4d1cc59c3029";
    private const string ArmsDealerId = "560a532c-73f4-4edd-b197-0127e2ca4cc9";
    private const string DeleteSkillId = "2d9ee50a-e31b-4b43-b667-ca93ed1e248f";
    private const string NeverSkillId = "07fbd5ab-c52a-42d8-801d-8992c44714de";

    // =========================================================================
    // 1. Engine 回归验证（@audit-engine）
    // =========================================================================

    [Fact]
    public void Engine_DartsAndPaperClipBow_ThirdShotCustom0Equals3_TriggersDamageMultiplierAura()
    {
        var repo = Fx.Repo;

        // 1) Darts：Bronze 基础伤害 4，第 3 发 Custom_0==3 触发 1.5x 光环（伤害 6 > 4）
        var dartsTpl = repo.GetCard(DartsId)!;
        var p1 = new PlayerState("p1", "Stelle", HeroNames.Stelle, initialHealthMax: 5000);
        var p2 = new PlayerState("p2", "Dummy", HeroNames.Vanessa, initialHealthMax: 5000);
        var darts = new CardInstance(dartsTpl, CardTier.Bronze, instanceId: "darts_1");
        Assert.True(p1.Hand.TryPlaceOrShift(darts, 0));

        var dartsRes = CombatSimulator.Simulate(repo, p1, p2, seed: 4201);
        var dartsHits = dartsRes.Events
            .Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == darts.InstanceId)
            .ToList();
        Assert.True(dartsHits.Count >= 3, $"Darts 至少应攻击 3 次，实际 {dartsHits.Count}");
        Assert.Equal(4, dartsHits[0].Value);
        Assert.Equal(4, dartsHits[1].Value);
        Assert.True(dartsHits[2].Value > dartsHits[0].Value,
            $"Darts 第 3 发（Custom_0==3）应触发增伤光环，预期 > {dartsHits[0].Value}，实际 {dartsHits[2].Value}");

        // 2) Paper Clip Bow：Diamond 基础伤害 250，第 3 发 Custom_0==3 触发 3x 光环（伤害 750 > 250）
        var bowTpl = repo.GetCard(PaperClipBowId)!;
        var bp1 = new PlayerState("bp1", "Common", HeroNames.Vanessa, initialHealthMax: 5000);
        var bp2 = new PlayerState("bp2", "Dummy", HeroNames.Vanessa, initialHealthMax: 5000);
        var bow = new CardInstance(bowTpl, CardTier.Diamond, instanceId: "bow_1");
        Assert.True(bp1.Hand.TryPlaceOrShift(bow, 0));

        var bowRes = CombatSimulator.Simulate(repo, bp1, bp2, seed: 4202);
        var bowHits = bowRes.Events
            .Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == bow.InstanceId)
            .ToList();
        Assert.True(bowHits.Count >= 3, $"Paper Clip Bow 至少应攻击 3 次，实际 {bowHits.Count}");
        Assert.Equal(250, bowHits[0].Value);
        Assert.Equal(250, bowHits[1].Value);
        Assert.Equal(750, bowHits[2].Value);
    }

    [Fact]
    public void Engine_UpgradeHammer_UpgradingAtmAndBeehive_TriggersOnCardUpgraded()
    {
        var repo = Fx.Repo;
        var hammerTpl = repo.GetCard(UpgradeHammerId)!;
        var atmTpl = repo.GetCard(AtmId)!;
        var beehiveTpl = repo.GetCard(BeehiveId)!;

        // 1) Upgrade Hammer (Gold) 升级最左侧 Bronze ATM -> Silver，必须触发 ATM 的 TTriggerOnCardUpgraded（增加 Income）
        var pAtm = new PlayerState("p_atm", "Pyg", HeroNames.Pygmalien, 500, 20, 10, 5) { Day = 4, Hour = 2 };
        int incomeBefore = pAtm.Income;
        var atm = new CardInstance(atmTpl, CardTier.Bronze, instanceId: "atm_1");
        var hammer1 = new CardInstance(hammerTpl, CardTier.Gold, instanceId: "hammer_1");
        Assert.True(pAtm.Hand.TryPlaceOrShift(atm, 0));
        Assert.True(pAtm.Stash.TryAddAuto(hammer1));

        var batchAtm = OutOfCombatController.OnCardSoldOrConsumed(pAtm, hammer1, repo, new Random(4301));
        Assert.Equal(CardTier.Silver, atm.Tier);
        Assert.True(pAtm.Income > incomeBefore, $"ATM 被 Upgrade Hammer 升阶后应增加 Income（原 {incomeBefore}，现 {pAtm.Income}）");
        Assert.Contains(batchAtm.TriggeredAbilityLogs, log => log.Contains("ATM:", StringComparison.OrdinalIgnoreCase) && log.Contains("TTriggerOnCardUpgraded", StringComparison.Ordinal));

        // 2) Upgrade Hammer (Diamond) 升级最左侧 Gold Beehive -> Diamond，必须触发 Beehive 的 TTriggerOnCardUpgraded（产出 Busy Bee）
        var pBee = new PlayerState("p_bee", "Pyg", HeroNames.Pygmalien, 500, 20, 10, 5) { Day = 6, Hour = 2 };
        var beehive = new CardInstance(beehiveTpl, CardTier.Gold, instanceId: "beehive_1");
        var hammer2 = new CardInstance(hammerTpl, CardTier.Diamond, instanceId: "hammer_2");
        Assert.True(pBee.Hand.TryPlaceOrShift(beehive, 0));
        Assert.True(pBee.Stash.TryAddAuto(hammer2));

        var batchBee = OutOfCombatController.OnCardSoldOrConsumed(pBee, hammer2, repo, new Random(4302));
        Assert.Equal(CardTier.Diamond, beehive.Tier);
        Assert.NotEmpty(batchBee.SpawnedCards);
        Assert.Contains(batchBee.TriggeredAbilityLogs, log => log.Contains("Beehive:", StringComparison.OrdinalIgnoreCase) && log.Contains("TTriggerOnCardUpgraded", StringComparison.Ordinal));
    }

    [Fact]
    public void Engine_Grabinator_InCombatTransform_CopiesDestroyedEnemyTemplate()
    {
        var repo = Fx.Repo;
        var grabTpl = repo.GetCard(GrabinatorId)!;
        var bassTpl = repo.GetCard(BassId)!;

        // 基于真实 Grabinator 附加战初销毁敌方 Medium 物品驱动，验证 P0-3 修复后 Grabinator 变形目标为被毁敌卡 Bass，而非原地自变形回 Grabinator
        var mergedAttrs = new Dictionary<string, double>(grabTpl.Attributes ?? new Dictionary<string, double>());
        if (grabTpl.Tiers != null)
        {
            foreach (CardTier t in Enum.GetValues<CardTier>())
            {
                if (t > CardTier.Gold) break;
                if (grabTpl.Tiers.TryGetValue(t.ToString(), out var td))
                {
                    foreach (var (k, v) in td.Attributes)
                        mergedAttrs[k] = v;
                }
            }
        }
        mergedAttrs["Custom_0"] = 0;

        var mergedAbilities = new Dictionary<string, AbilityDefinition>(grabTpl.Abilities)
        {
            ["destroy_enemy_med"] = new()
            {
                Id = "destroy_enemy_med",
                Trigger = new RuleNode { Type = "TTriggerOnFightStarted" },
                Action = new RuleNode
                {
                    Type = "TActionCardDestroy",
                    Target = new RuleNode
                    {
                        Type = "TTargetCardSection",
                        TargetSection = "OpponentHand",
                        RawConditionsElement = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                        {
                            ["$type"] = "TCardConditionalSize",
                            ["Sizes"] = new[] { "Medium" }
                        })
                    }
                }
            }
        };

        var driverTpl = new CardTemplate
        {
            Id = grabTpl.Id,
            InternalName = grabTpl.InternalName,
            Type = grabTpl.Type,
            Size = grabTpl.Size,
            StartingTier = grabTpl.StartingTier,
            Heroes = grabTpl.Heroes,
            Tags = grabTpl.Tags,
            HiddenTags = grabTpl.HiddenTags,
            Tiers = null,
            Enchantments = grabTpl.Enchantments,
            Auras = grabTpl.Auras,
            Attributes = mergedAttrs,
            Abilities = mergedAbilities,
        };

        var p1 = new PlayerState("p1", "Stelle", HeroNames.Stelle, initialHealthMax: 2500);
        var p2 = new PlayerState("p2", "Opp", HeroNames.Vanessa, initialHealthMax: 2500);
        var grab = new CardInstance(driverTpl, CardTier.Gold, instanceId: "grab_inst");
        Assert.True(p1.Hand.TryPlaceOrShift(grab, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(new CardInstance(bassTpl, CardTier.Gold, instanceId: "enemy_bass"), 0));

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 4401);
        var transformEv = res.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.CardTransformed && e.SourceCardInstanceId == grab.InstanceId);
        Assert.NotNull(transformEv);
        Assert.Contains(BassId, transformEv!.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(GrabinatorId, transformEv.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Engine_ChunkOfLead_TemporaryCombatTransform_DoesNotSpawnPermanentChunkOfGold()
    {
        var repo = Fx.Repo;
        var leadTpl = repo.GetCard(ChunkOfLeadId)!;

        // 构造一张战内临时将左侧手牌变形为 Cutlass 的测试卡，触发 Chunk of Lead 战内临时变形
        var transformerTpl = new CardTemplate
        {
            Id = "test-combat-temp-transformer",
            InternalName = "CombatTempTransformer",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Heroes = ["Common"],
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["tr"] = new()
                {
                    Id = "tr",
                    Trigger = new RuleNode { Type = "TTriggerOnFightStarted" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardTransform",
                        Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
                        Target = new RuleNode { Type = "TTargetCardPositional", TargetMode = "Neighbor", IncludeOrigin = false },
                        SpawnContext = new RuleNode
                        {
                            Type = "TSpawnContextQuery",
                            Groups =
                            [
                                new RuleNode
                                {
                                    Type = "TSpawnGroup",
                                    Filters = [new RuleNode { Type = "TSpawnFilterIdList", Ids = [CutlassId] }]
                                }
                            ]
                        }
                    }
                }
            }
        };

        var p1 = new PlayerState("p1", "Mak", HeroNames.Mak, initialHealthMax: 1000);
        var p2 = new PlayerState("p2", "Opp", HeroNames.Vanessa, initialHealthMax: 1000);
        var lead = new CardInstance(leadTpl, CardTier.Bronze, instanceId: "lead_1");
        var driver = new CardInstance(transformerTpl, CardTier.Bronze, instanceId: "tr_driver");
        Assert.True(p1.Hand.TryPlaceOrShift(lead, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(driver, 1));

        var simRes = CombatSimulator.Simulate(repo, p1, p2, seed: 4501);
        Assert.Contains(simRes.Events, e =>
            e.Type == CombatEventType.CardTransformed
            && (e.Detail?.StartsWith(lead.InstanceId + "->", StringComparison.Ordinal) == true));

        // 战内临时变形严禁执行 Chunk of Lead 的 OutOfCombatOnly 变形回调（不得产永久 Chunk of Gold）
        bool spawnedGoldInCombat = simRes.Events.Any(e =>
            e.Detail?.Contains(ChunkOfGoldId, StringComparison.OrdinalIgnoreCase) == true);
        Assert.False(spawnedGoldInCombat, "Chunk of Lead 战内临时变形不得产出 Chunk of Gold");
        Assert.DoesNotContain(p1.EnumerateAllOwnedCards(), c => string.Equals(c.Template.Id, ChunkOfGoldId, StringComparison.OrdinalIgnoreCase));
        if (simRes.PostCombatPermanentSync != null)
        {
            Assert.DoesNotContain(simRes.PostCombatPermanentSync.SpawnedCards,
                c => string.Equals(c.Template.Id, ChunkOfGoldId, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Engine_MerchantClub_DiscountsBuyPriceBackedByStandardPrices_AndSupportsZeroPrice()
    {
        var repo = Fx.Repo;
        var prices = repo.GameMode.StandardPrices;
        var clubTpl = repo.GetCard(MerchantClubId)!;
        var cutlassTpl = repo.GetCard(CutlassId)!;

        // 1) Cutlass 无显式 BaseAttributes["BuyPrice"]，依赖 StandardPrices；Diamond Merchant Club（Custom_0=8）应将其降价至 0（保留免费价格而非回弹标价）
        var player = new PlayerState("p_mc", "Vanessa", HeroNames.Vanessa, 500, 20, 50, 5) { Day = 5, Hour = 2 };
        var club = new CardInstance(clubTpl, CardTier.Diamond, instanceId: "mc_skill");
        player.Skills.Add(club);

        var merchantEncTpl = new CardTemplate
        {
            Id = "test-merchant-enc",
            InternalName = "TestMerchant",
            Type = "EventEncounter",
            Tags = ["Merchant"],
        };
        var merchantEnc = new CardInstance(merchantEncTpl, CardTier.Bronze, instanceId: "enc_m");
        var shopItem = new CardInstance(cutlassTpl, CardTier.Silver, instanceId: "shop_cutlass");
        int originalBuyPrice = shopItem.GetBuyPrice(prices);
        Assert.True(originalBuyPrice > 0, $"Silver Cutlass 标价应 > 0，实际 {originalBuyPrice}");

        var batch = OutOfCombatController.OnEncounterCardsDealt(
            player,
            merchantEnc,
            new[] { shopItem },
            repo,
            new Random(4601));
        Assert.Contains(batch.TriggeredAbilityLogs, log => log.Contains("Merchant Club", StringComparison.OrdinalIgnoreCase));
        int discountedPrice = shopItem.GetBuyPrice(prices);
        int expectedPrice = Math.Max(0, originalBuyPrice - (int)club.GetAttribute("Custom_0"));
        Assert.Equal(expectedPrice, discountedPrice);
        Assert.True(discountedPrice < originalBuyPrice, $"Merchant Club 应正常降低 BuyPrice（原 {originalBuyPrice}，现 {discountedPrice}）");
    }

    [Fact]
    public void Engine_TooltipFormatter_FlyingActionTargets_ResolveFlyingTargetsWithoutQuestionMark()
    {
        var repo = Fx.Repo;
        var p = new PlayerState("p_fly", "Stelle", HeroNames.Stelle, 500);
        var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, p);

        foreach (string cid in new[] { FlyingPotionId, TethersId })
        {
            var tpl = repo.GetCard(cid);
            Assert.NotNull(tpl);
            var card = new CardInstance(tpl!, tpl!.DefaultTier, instanceId: "fly_" + cid[..6]);
            var lines = TooltipFormatter.FormatTooltips(card, ctx, localization: null);
            Assert.NotEmpty(lines);
            Assert.All(lines, line =>
            {
                Assert.DoesNotContain("{ability.", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("?", line, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public void Engine_PlayerState_PermanentResourceSubtract_ClampsAtZero()
    {
        var p = new PlayerState("p_clamp", "Vanessa", HeroNames.Vanessa, 300, 10, 5, 5);
        p.Experience = 2;

        p.ModifyAttribute("Gold", "Subtract", 50, DurationTarget.Permanent);
        p.ModifyAttribute("Prestige", "Subtract", 99, DurationTarget.Permanent);
        p.ModifyAttribute("Experience", "Subtract", 20, DurationTarget.Permanent);

        Assert.Equal(0, p.Gold);
        Assert.Equal(0, p.Prestige);
        Assert.Equal(0, p.Experience);
    }

    // =========================================================================
    // 2. Planner 回归验证（@audit-planner）
    // =========================================================================

    [Fact]
    public void Planner_GetSupportedTiers_PureLegendaryCards_ExcludeDiamond()
    {
        var octopus = Fx.Repo.GetCard(OctopusId)!;
        var blazehowl = Fx.Repo.GetCard(BlazehowlWardenId)!;

        var octTiers = GhostBoardValidator.GetSupportedTiers(octopus);
        var blazeTiers = GhostBoardValidator.GetSupportedTiers(blazehowl);

        Assert.Equal(new[] { "Legendary" }, octTiers);
        Assert.DoesNotContain("Diamond", octTiers, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { "Legendary" }, blazeTiers);
        Assert.DoesNotContain("Diamond", blazeTiers, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Planner_SwitchEnchantmentOrQuestBranch_DoesNotRetainStaleFlatPermanentAttributes()
    {
        // 动态定位一张原生不含 BurnApplyAmount/PoisonApplyAmount/ShieldApplyAmount/HealAmount 之一、
        // 但某附魔能为该属性赋予正基线的真实物品，模拟卸掉附魔后仍残留旧平铺 PermanentAttributes 快照
        CardTemplate? enchItemTpl = null;
        string? enchName = null;
        string? enchAttrKey = null;
        int enchBaseVal = 0;
        string[] candidateEnchAttrs = ["BurnApplyAmount", "PoisonApplyAmount", "ShieldApplyAmount", "HealAmount"];
        foreach (var cand in Fx.Repo.CardsById.Values)
        {
            if (cand.Type != "Item" || cand.Enchantments == null || cand.Enchantments.Count == 0 || !Fx.Pool.IsAssetValid(cand.Id))
                continue;
            var baseCard = new CardInstance(cand, cand.DefaultTier, enchantment: null, instanceId: "probe_plain");
            foreach (string eKey in cand.Enchantments.Keys)
            {
                var enchCard = new CardInstance(cand, cand.DefaultTier, enchantment: eKey, instanceId: "probe_ench");
                foreach (string attr in candidateEnchAttrs)
                {
                    if (!baseCard.BaseAttributes.ContainsKey(attr)
                        && enchCard.BaseAttributes.TryGetValue(attr, out double ev)
                        && ev >= 1.0)
                    {
                        enchItemTpl = cand;
                        enchName = eKey;
                        enchAttrKey = attr;
                        enchBaseVal = (int)Math.Round(ev);
                        break;
                    }
                }
                if (enchItemTpl != null) break;
            }
            if (enchItemTpl != null) break;
        }
        Assert.NotNull(enchItemTpl);
        Assert.NotNull(enchName);
        Assert.NotNull(enchAttrKey);

        // 1) 附魔从 enchName 切为空但仍残留旧平铺 PermanentAttributes[enchAttrKey] 时，校验器必须清理过期残留
        var enchSwitchInput = new PlannerBoardInput
        {
            Day = 5,
            Hero = "Vanessa",
            Level = 5,
            HealthMax = 1000,
            Items =
            [
                new PlannerItemInput
                {
                    Slot = 0,
                    Width = (int)enchItemTpl!.CardSize,
                    TemplateId = enchItemTpl.Id,
                    Tier = GhostBoardValidator.GetSupportedTiers(enchItemTpl)[0],
                    Enchantment = null,
                    PermanentAttributes = new Dictionary<string, int> { [enchAttrKey!] = enchBaseVal }
                }
            ]
        };
        var enchVal = GhostBoardValidator.ValidateAndNormalize(5, enchSwitchInput, Fx.Repo, Fx.Pool);
        Assert.True(enchVal.Ok, string.Join("; ", enchVal.Errors));
        var cleanItem = Assert.Single(enchVal.Board.Items);
        Assert.True(
            cleanItem.PermanentAdd == null || !cleanItem.PermanentAdd.ContainsKey(enchAttrKey!),
            $"卸掉 {enchName} 附魔后不得残留叠加旧平铺 {enchAttrKey}");

        // 2) 任务卡 Soulstone 从已完成 Quest_1 切回未完成（CompletedQuests=[]）但仍残留旧平铺 PoisonApplyAmount 基线时，校验器必须清理
        var soulTpl = Fx.Repo.GetCard(SoulstoneId)!;
        var q1Probe = new CardInstance(soulTpl, CardTier.Silver, enchantment: null, instanceId: "probe_q1");
        q1Probe.CompletedQuests.Add("Quest_1");
        q1Probe.RebuildTierAndEnchantmentData();
        int q1PoisonBase = (int)Math.Round(q1Probe.BaseAttributes.GetValueOrDefault("PoisonApplyAmount", 0));
        Assert.True(q1PoisonBase > 0, "Soulstone 完成 Quest_1 后应具备正值 PoisonApplyAmount");

        var questSwitchInput = new PlannerBoardInput
        {
            Day = 6,
            Hero = "Mak",
            Level = 6,
            HealthMax = 1200,
            Items =
            [
                new PlannerItemInput
                {
                    Slot = 0,
                    Width = 1,
                    TemplateId = SoulstoneId,
                    Tier = "Silver",
                    CompletedQuests = new List<string>(),
                    PermanentAttributes = new Dictionary<string, int> { ["PoisonApplyAmount"] = q1PoisonBase }
                }
            ]
        };
        var questVal = GhostBoardValidator.ValidateAndNormalize(6, questSwitchInput, Fx.Repo, Fx.Pool);
        Assert.True(questVal.Ok, string.Join("; ", questVal.Errors));
        var cleanSoul = Assert.Single(questVal.Board.Items);
        Assert.True(
            cleanSoul.PermanentAdd == null || !cleanSoul.PermanentAdd.ContainsKey("PoisonApplyAmount"),
            "切换/取消任务分支后不得残留叠加未完成分支的平铺 PoisonApplyAmount");
    }

    [Fact]
    public void Planner_CatalogSearchAliases_Hero8DoubleDragonAndCrookRanking()
    {
        var scoreMethod = typeof(PlannerEndpoints).GetMethod(
            "ScoreCatalogSearchQuery",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(scoreMethod);

        int Score(string q, string zh, string en, string internalName, string id, IReadOnlyList<string>? heroes)
            => (int)scoreMethod!.Invoke(null, [q, zh, en, internalName, id, heroes])!;

        // 1) "双龙" 必须命中 Hero8 本家卡，且不误伤其他英雄无关卡
        var hero8Card = Fx.Repo.CardsById.Values.First(c =>
            c.Type == "Item" && c.Heroes.Contains("Hero8", StringComparer.OrdinalIgnoreCase));
        int scoreHero8 = Score("双龙", hero8Card.InternalName, hero8Card.InternalName, hero8Card.InternalName, hero8Card.Id, hero8Card.Heroes);
        int scoreVanessa = Score("双龙", "弯刀", "Cutlass", "Cutlass", CutlassId, new[] { "Vanessa" });
        Assert.True(scoreHero8 > 0, "\"双龙\" 应命中 Hero8 本家卡");
        Assert.Equal(0, scoreVanessa);

        // 2) "五中拐杖" 首选曲柄杖（Crook），且不被短别名 "拐杖" 污染至狮首手杖（Lion Cane）
        int scoreCrook = Score("五中拐杖", "曲柄杖", "Crook", "Crook", CrookId, new[] { "Pygmalien" });
        int scoreLionCane = Score("五中拐杖", "狮首手杖", "Lion Cane", "Lion Cane", LionCaneId, new[] { "Pygmalien" });
        Assert.True(scoreCrook > 0, "\"五中拐杖\" 必须命中曲柄杖");
        Assert.True(scoreCrook > scoreLionCane, $"\"五中拐杖\" 曲柄杖得分({scoreCrook})必须严格高于狮首手杖({scoreLionCane})");
        Assert.Equal(0, scoreLionCane);
    }

    [Fact]
    public void Planner_RealCompassAnchor_NormalizedToCustom_ByValidatorLineupStoreAndRunEngine()
    {
        // 1) GhostBoardValidator 将 real_compass_anchor 归一化为 custom
        var rawBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "anchor_test_1",
            Day = 3,
            Hero = "Vanessa",
            Level = 3,
            HealthMax = 600,
            Source = "real_compass_anchor",
            Items =
            [
                new PvpGhostPool.GhostItem { Slot = 0, Width = 2, TemplateId = CutlassId, Tier = "Silver" }
            ]
        };
        var val = GhostBoardValidator.ValidateAndNormalize(3, rawBoard, Fx.Repo, Fx.Pool);
        Assert.True(val.Ok, string.Join("; ", val.Errors));
        Assert.Equal("custom", val.Board.Source);

        // 2) GhostLineupStore.SaveLineup 持久化后 Source == "custom"
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_swarm_anchor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Persistence? db = null;
        try
        {
            db = new Persistence(Path.Combine(tempDir, "state.db"));
            var ruleStore = new PlayerRuleStore(db);
            var store = new GhostLineupStore(db, ruleStore, Fx.Repo, Fx.Pool, Fx.CreateMonstersCopy(), Fx.ArchetypeIndex);
            string acc = Guid.NewGuid().ToString("D");

            var webOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var daysMap = new Dictionary<string, JsonElement>
            {
                ["3"] = JsonSerializer.SerializeToElement(rawBoard, webOpts)
            };
            var saveRes = store.SaveLineup(acc, null, "锚点方案", "", null, daysMap);
            Assert.True(saveRes.Ok, saveRes.ErrorMessage);
            Assert.Equal("custom", saveRes.Data!.Days[3].Source);

            // 3) RunEngine.NormalizePinnedBoard 也将 real_compass_anchor 转为 "custom"
            var normMethod = typeof(RunEngine).GetMethod("NormalizePinnedBoard", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(normMethod);
            var normalized = (PvpGhostPool.GhostBoard)normMethod!.Invoke(null, [rawBoard, 3, "lineup_1", PvpGhostPool.StandardPartition])!;
            Assert.Equal("custom", normalized.Source);
        }
        finally
        {
            db?.Dispose();
            TryDeleteDir(tempDir);
        }
    }

    // =========================================================================
    // 3. Server 回归验证（@audit-server）
    // =========================================================================

    [Fact]
    public void Server_PlayerRuleStoreAndPersistenceMigration8_MigratesLegacyXp3To2_PreservesExplicitV2Xp3()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_swarm_mig8_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "state.db");
        try
        {
            string legacyAccId = Guid.NewGuid().ToString("D");
            string explicitV2AccId = Guid.NewGuid().ToString("D");
            string legacyJson = """{"presetId":"PureOfficial","specialModeId":"Standard","startingGold":15,"startingIncome":5,"startingExperience":3,"startingPrestige":20,"startingHealth":300,"monsterLootChooseOne":true}""";
            string explicitV2Json = """{"schemaVersion":2,"presetId":"PureOfficial","specialModeId":"Standard","startingGold":15,"startingIncome":5,"startingExperience":3,"startingPrestige":20,"startingHealth":300,"monsterLootChooseOne":true}""";

            // 阶段 A：建表后模拟旧版 v7 数据库（删除 migration #8 记录并在 accounts + account_custom_rules 写入旧 3 XP 与显式 v2 3 XP）
            using (var initDb = new Persistence(dbPath))
            {
                // 仅用于建表
            }
            using (var rawConn = new SqliteConnection($"Data Source={dbPath}"))
            {
                rawConn.Open();
                using (var del = rawConn.CreateCommand())
                {
                    del.CommandText = "DELETE FROM schema_migrations WHERE version = 8;";
                    del.ExecuteNonQuery();
                }
                string now = DateTime.UtcNow.ToString("O");
                using (var insAcc = rawConn.CreateCommand())
                {
                    insAcc.CommandText = """
                        INSERT INTO accounts (account_id, username, identity_key, created_at, last_seen, custom_rules_json)
                        VALUES ($id1, 'LegacyUser', 'name:legacyuser', $now, $now, $j1),
                               ($id2, 'ExplicitV2User', 'name:explicitv2user', $now, $now, $j2);
                        """;
                    insAcc.Parameters.AddWithValue("$id1", legacyAccId);
                    insAcc.Parameters.AddWithValue("$id2", explicitV2AccId);
                    insAcc.Parameters.AddWithValue("$now", now);
                    insAcc.Parameters.AddWithValue("$j1", legacyJson);
                    insAcc.Parameters.AddWithValue("$j2", explicitV2Json);
                    insAcc.ExecuteNonQuery();
                }
                using (var insStage = rawConn.CreateCommand())
                {
                    insStage.CommandText = """
                        INSERT INTO account_custom_rules (account_id, custom_rules_json, updated_at)
                        VALUES ($id1, $j1, $now), ($id2, $j2, $now);
                        """;
                    insStage.Parameters.AddWithValue("$id1", legacyAccId);
                    insStage.Parameters.AddWithValue("$id2", explicitV2AccId);
                    insStage.Parameters.AddWithValue("$now", now);
                    insStage.Parameters.AddWithValue("$j1", legacyJson);
                    insStage.Parameters.AddWithValue("$j2", explicitV2Json);
                    insStage.ExecuteNonQuery();
                }
            }

            // 阶段 B：重开 Persistence 触发 Migration #8，校验历史 3→2 平滑迁移且显式 v2 3 XP 原样保留
            using var migratedDb = new Persistence(dbPath);
            var ruleStore = new PlayerRuleStore(migratedDb);

            var legacyLoaded = ruleStore.Get(legacyAccId);
            Assert.Equal(2, legacyLoaded.StartingExperience);
            Assert.Equal(CustomRunRuleSet.CurrentSchemaVersion, legacyLoaded.SchemaVersion);
            Assert.False(legacyLoaded.IsCustomPowerModified());

            var explicitLoaded = ruleStore.Get(explicitV2AccId);
            Assert.Equal(3, explicitLoaded.StartingExperience);
            Assert.Equal(CustomRunRuleSet.CurrentSchemaVersion, explicitLoaded.SchemaVersion);
            Assert.True(explicitLoaded.IsCustomPowerModified());

            // 阶段 C：验证 PlayerRuleStore 运行期加载未迁移的遗留 JSON 同样平滑归正为 2 且不误改显式 v2
            string directLegacyId = Guid.NewGuid().ToString("D");
            migratedDb.SaveAccountCustomRules(directLegacyId, legacyJson);
            var directLoaded = ruleStore.Get(directLegacyId);
            Assert.Equal(2, directLoaded.StartingExperience);
            Assert.False(directLoaded.IsCustomPowerModified());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Server_EmailAndSha256Registration_PersistsNonEmptyAuthSecretHash()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_swarm_auth_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "state.db");
        try
        {
            string sha256Secret = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("SuperSecretPass!2026"))).ToLowerInvariant();
            string wrongSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("WrongPass!2026"))).ToLowerInvariant();

            string createdAccountId;
            using (var db = new Persistence(dbPath))
            {
                var accounts = new AccountStore(db);
                // 显式传 allowAutoBindSecret: false 模拟邮箱/移动端严格注册路径，新账号仍必须落盘非空 AuthSecretHash
                var reg = accounts.LoginByNameWithSecret(
                    "swarm_reg@example.com",
                    sha256Secret,
                    clientKind: "mobile",
                    deviceId: "dev_1",
                    allowAutoBindSecret: false,
                    boundEmail: "swarm_reg@example.com");
                Assert.True(reg.Ok, reg.ErrorZh);
                Assert.NotNull(reg.Account);
                Assert.True(reg.Account!.HasSecretProtection);
                Assert.False(string.IsNullOrWhiteSpace(reg.Account.AuthSecretHash));
                createdAccountId = reg.Account.AccountId.ToString("D");
            }

            // 重载 SQLite 验证口令哈希真正落盘且后续错密被拒、对密通过
            using (var db2 = new Persistence(dbPath))
            {
                var accounts2 = new AccountStore(db2);
                var accReloaded = accounts2.FindByAccountId(createdAccountId);
                Assert.NotNull(accReloaded);
                Assert.False(string.IsNullOrWhiteSpace(accReloaded!.AuthSecretHash));

                var badLogin = accounts2.LoginByNameWithSecret("swarm_reg@example.com", wrongSha256, allowAutoBindSecret: false);
                Assert.False(badLogin.Ok);

                var goodLogin = accounts2.LoginByNameWithSecret("swarm_reg@example.com", sha256Secret, allowAutoBindSecret: false);
                Assert.True(goodLogin.Ok, goodLogin.ErrorZh);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Server_Hour6ChoiceSellXpCard_DefersLevelUpUntilAfterPvpNextDay()
    {
        var run = new RunState
        {
            RunId = "swarm_h6_sell_" + Guid.NewGuid().ToString("N")[..8],
            AccountId = "acc_h6_sell",
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            GameModeId = Fx.Pool.DefaultGameModeId,
            RngSeed = 7701,
        };
        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts, Fx.ArchetypeIndex);
        engine.StartRun();
        // 完成开局选择进入正常 Choice 桌面
        if (run.State != ERunState.Choice && run.SelectionSet.Count > 0)
        {
            string pickId = run.SelectionSet[0];
            var pickEntry = run.Cards[pickId];
            INetCommand pickCmd = pickEntry.Type is ECardType.EventEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter
                ? new SelectEncounterCommand { InstanceId = new(pickId) }
                : new SelectItemCommand { InstanceId = new(pickId) };
            _ = engine.Handle(pickCmd);
            if (run.State != ERunState.Choice)
                _ = engine.Handle(new ExitCurrentStateCommand());
        }

        run.Day = 1;
        run.Hour = 6;
        run.State = ERunState.Choice;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 1;
        run.PlayerAttributes[EPlayerAttributeType.Experience] = 7;
        new ShopEngine(run, Fx.Pool, Fx.Repo).DealHourEncounters();
        string pvpCardId = Assert.Single(run.SelectionSet);
        Assert.Equal(ECardType.PvpEncounter, run.Cards[pvpCardId].Type);

        var vialTpl = Fx.Repo.GetCard(VialOfBloodId)!;
        var vialCore = new CardInstance(vialTpl, CardTier.Bronze, instanceId: "h6_vial");
        if (vialCore.GetAttribute("Custom_0") <= 0)
            vialCore.PermanentAdd["Custom_0"] = 2;
        Assert.True(run.StashGrid.TryPlaceOrShift(vialCore, 0));
        var vialEntry = new RunState.CardEntry
        {
            InstanceId = "h6_vial",
            TemplateId = Guid.Parse(VialOfBloodId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Stash,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = vialCore,
        };
        vialEntry.Attributes[ECardAttributeType.Custom_0] = (int)Math.Max(2, vialCore.GetAttribute("Custom_0"));
        run.Cards[vialEntry.InstanceId] = vialEntry;

        // Hour 6 桌面卖经验卡：严禁当场在 Hour 6 切入 LevelUp，必须保持 Choice 并延后至 PvP 跨天后消费
        var sell = engine.Handle(new SellCardCommand { InstanceId = new(vialEntry.InstanceId) });
        Assert.Null(sell.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(6u, run.Hour);
        Assert.True(run.PendingLevelUp);
        Assert.Single(run.SelectionSet);

        // 打完 Hour 6 PvP 跨天至 Day 2 Hour 1 后立即进入 LevelUp
        var pvp = engine.Handle(new SelectEncounterCommand { InstanceId = new(pvpCardId) });
        Assert.Null(pvp.Error);
        Assert.Equal(2u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.LevelUp, run.State);
    }

    [Fact]
    public void Server_RunSnapshotSerializer_RoundTripsHourStartEffectsDispatchedFor_AndEmitsEmptyTagSetsWhenCleared()
    {
        // 1) HourStartEffectsDispatchedFor 往返保留
        var run = new RunState
        {
            RunId = "swarm_snap_1",
            AccountId = "acc_snap",
            Hero = EHero.Vanessa,
            Day = 3,
            Hour = 4,
            State = ERunState.Choice,
            HourStartEffectsDispatchedFor = (3u, 4u),
            FreeFirstShopRerollPending = true,
        };
        string json = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        Assert.True(RunSnapshotSerializer.TryDeserialize(json, Fx.Repo, out var restored, out _));
        Assert.NotNull(restored);
        Assert.Equal((3u, 4u), restored!.HourStartEffectsDispatchedFor);
        Assert.True(restored.FreeFirstShopRerollPending);

        // 2) 全量 ToSimCard 在标签清空后必须显式下发非 null 空集合（杜绝幽灵标签残留）
        var cutlassTpl = Fx.Repo.GetCard(CutlassId)!;
        var core = new CardInstance(cutlassTpl, CardTier.Bronze, instanceId: "sim_tag_card");
        var entry = new RunState.CardEntry
        {
            InstanceId = "sim_tag_card",
            TemplateId = Guid.Parse(CutlassId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = core,
        };
        entry.Tags.Add(ECardTag.Weapon);
        entry.HiddenTags.Add(EHiddenTag.Damage);
        entry.Heroes.Add(EHero.Vanessa);

        // 模拟上次下发已记录非空标签/英雄
        var prevWire = new RunState.EmittedWireCardState
        {
            TemplateId = entry.TemplateId,
            Size = entry.Size,
            Tier = entry.Tier,
            State = entry.State,
            Owner = entry.Owner,
            Section = entry.Section,
            Socket = entry.Socket,
        };
        prevWire.Tags.Add(ECardTag.Weapon);
        prevWire.HiddenTags.Add(EHiddenTag.Damage);
        prevWire.Heroes.Add(EHero.Vanessa);
        entry.LastEmittedWireState = prevWire;

        // 清空标签后执行全量 ToSimCard（incrementalDiff: false）
        entry.Tags.Clear();
        entry.Heroes.Clear();
        var simCard = RunSnapshotSerializer.ToSimCard(entry, incrementalDiff: false);
        Assert.NotNull(simCard.Tags);
        Assert.Empty(simCard.Tags!);
        Assert.NotNull(simCard.Heroes);
        Assert.Empty(simCard.Heroes!);
    }

    // =========================================================================
    // 4. Data 回归验证（@audit-data）
    // =========================================================================

    [Fact]
    public void Data_PvpGhostPool_ClampsLegendaryTier_SkipsDeleteAndNeverSkills_AndRefreshesEnglishZhNames()
    {
        var board = new PvpGhostPool.GhostBoard
        {
            BoardId = "swarm_ghost_clean_1",
            Day = 10,
            SourceDay = 10,
            TargetDay = 10,
            Hero = "Vanessa",
            Level = 10,
            HealthMax = 2500,
            Prestige = 20,
            UnlockedSlotsMask = 1023,
            EstimatedWinRate = 0.6,
            Source = "real_compass_anchor",
            PowerBucket = "Normal",
            PoolPartition = PvpGhostPool.StandardPartition,
            Items =
            [
                new PvpGhostPool.GhostItem
                {
                    Slot = 0,
                    Width = 3,
                    TemplateId = BlazehowlWardenId,
                    InternalName = "Blazehowl Warden",
                    ZhName = "Blazehowl Warden",
                    Tier = "Diamond"
                },
                new PvpGhostPool.GhostItem
                {
                    Slot = 3,
                    Width = 2,
                    TemplateId = GramophoneId,
                    InternalName = "Gramophone",
                    ZhName = "Gramophone",
                    Tier = "Gold"
                },
                new PvpGhostPool.GhostItem
                {
                    Slot = 5,
                    Width = 2,
                    TemplateId = CutlassId,
                    InternalName = "Cutlass",
                    ZhName = "弯刀",
                    Tier = "Gold"
                },
                new PvpGhostPool.GhostItem
                {
                    Slot = 7,
                    Width = 2,
                    TemplateId = BassId,
                    InternalName = "Bass",
                    ZhName = "Bass",
                    Tier = "Gold"
                },
                new PvpGhostPool.GhostItem
                {
                    Slot = 9,
                    Width = 1,
                    TemplateId = ScalpelId,
                    InternalName = "Scalpel",
                    ZhName = "手术刀",
                    Tier = "Gold"
                }
            ],
            Skills =
            [
                new PvpGhostPool.GhostSkill { TemplateId = DeleteSkillId, InternalName = "DELETE", Tier = "Bronze" },
                new PvpGhostPool.GhostSkill { TemplateId = NeverSkillId, InternalName = "Standardized Toxins", Tier = "Gold" },
                new PvpGhostPool.GhostSkill { TemplateId = ArmsDealerId, InternalName = "Arms Dealer", ZhName = "Arms Dealer", Tier = "Gold" }
            ]
        };

        // 1) ToPlayerState：钻石阶纯传奇装钳制为 Legendary；DELETE 与 Never 技能全部剔除，仅保留合法技能
        var ps = PvpGhostPool.ToPlayerState(board, Fx.Repo);
        var warden = ps.Hand.Cards.FirstOrDefault(c => string.Equals(c.Template.Id, BlazehowlWardenId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(warden);
        Assert.Equal(CardTier.Legendary, warden!.Tier);
        Assert.DoesNotContain(ps.Skills, s => string.Equals(s.Template.Id, DeleteSkillId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ps.Skills, s => string.Equals(s.Template.Id, NeverSkillId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ps.Skills, s => string.Equals(s.Template.Id, ArmsDealerId, StringComparison.OrdinalIgnoreCase));

        // 2) 通过真实临时 JSONL 加载 PvpGhostPool，验证 GetGhostById -> EnrichBoardNamesIfNeeded 刷新英文名、钳制品阶并过滤废技能
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_swarm_ghost_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string jsonlPath = Path.Combine(tempDir, "ghost_pool_balanced.jsonl");
            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            File.WriteAllText(jsonlPath, JsonSerializer.Serialize(board, opts) + "\n", new UTF8Encoding(false));

            var isolatedPool = PvpGhostPool.Load(tempDir);
            var enriched = isolatedPool.GetGhostById("swarm_ghost_clean_1", Fx.Repo);
            Assert.NotNull(enriched);

            var enrichedWarden = enriched!.Items.First(i => string.Equals(i.TemplateId, BlazehowlWardenId, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Legendary", enrichedWarden.Tier);

            var enrichedGram = enriched.Items.First(i => string.Equals(i.TemplateId, GramophoneId, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("留声机", enrichedGram.ZhName);

            Assert.DoesNotContain(enriched.Skills, s => string.Equals(s.TemplateId, DeleteSkillId, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(enriched.Skills, s => string.Equals(s.TemplateId, NeverSkillId, StringComparison.OrdinalIgnoreCase));
            Assert.Single(enriched.Skills);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Data_CardPool_HasZhTranslation_IgnoresDirtyTranslationKeyWhenTitleKeyPresent()
    {
        var scalpelCore = Fx.Repo.GetCard(ScalpelId)!;
        Assert.False(string.IsNullOrWhiteSpace(scalpelCore.Localization?.Title?.Key));
        Assert.False(string.IsNullOrWhiteSpace(scalpelCore.TranslationKey));

        // 构造仅含脏 TranslationKey（不含 Title.Key 也不含 MD5("Scalpel")）的孤立词库
        var dirtyOnlyLoc = new LocalizationLoader("dirty-only", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [scalpelCore.TranslationKey!] = "食人鱼"
        });
        var dirtyRepo = Fx.Repo.CreateWithOverlay(localizationOverride: dirtyOnlyLoc);
        var dirtyPool = CardPool.FromRepository(dirtyRepo);

        Assert.True(dirtyPool.ZhTranslationLoaded);
        Assert.False(dirtyPool.HasZhTranslation(ScalpelId),
            "存在 Title.Key 时，CardPool.HasZhTranslation 不得被脏 TranslationKey 误判为已翻译");

        // 补入正确 Title.Key 后即判定为已翻译
        var cleanLoc = new LocalizationLoader("clean-title", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [scalpelCore.Localization!.Title!.Key!] = "手术刀"
        });
        var cleanRepo = Fx.Repo.CreateWithOverlay(localizationOverride: cleanLoc);
        var cleanPool = CardPool.FromRepository(cleanRepo);
        Assert.True(cleanPool.HasZhTranslation(ScalpelId));
    }

    [Fact]
    public async Task Data_ClientUpdateEndpoints_AllowsBazaarPerfPreloaderDllInManifestAndDownload()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_swarm_upd_{Guid.NewGuid():N}");
        string payloadDir = Path.Combine(tempDir, "payload");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);
        Wave1D_ClientUpdateEndpointsTests.SeedRealisticPayloadTree(payloadDir);

        string patchersDir = Path.Combine(payloadDir, "BepInEx", "patchers");
        Directory.CreateDirectory(patchersDir);
        byte[] preloaderBytes = Encoding.UTF8.GetBytes("FAKE_PERF_PRELOADER_RELEASE_BYTES");
        File.WriteAllBytes(Path.Combine(patchersDir, "BazaarPerfPreloader.dll"), preloaderBytes);

        Microsoft.AspNetCore.Builder.WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await Wave1D_ClientUpdateEndpointsTests.StartClientUpdateServerAsync(dataDir, payloadDir);

            using (var resp = await http.GetAsync("/api/client-update/manifest"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var files = doc.RootElement.GetProperty("files").EnumerateArray().ToList();
                var preloaderEntry = files.FirstOrDefault(f =>
                    string.Equals(f.GetProperty("targetPath").GetString(), "BepInEx/patchers/BazaarPerfPreloader.dll", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(JsonValueKind.Object, preloaderEntry.ValueKind);
                Assert.Equal("patcher", preloaderEntry.GetProperty("category").GetString());
                Assert.Equal("always", preloaderEntry.GetProperty("updatePolicy").GetString());
                Assert.Equal("bepinex-loader", preloaderEntry.GetProperty("atomicGroup").GetString());
                Assert.False(preloaderEntry.GetProperty("required").GetBoolean());
            }

            using (var dlResp = await http.GetAsync("/api/client-update/files/BepInEx/patchers/BazaarPerfPreloader.dll"))
            {
                Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
                byte[] downloaded = await dlResp.Content.ReadAsByteArrayAsync();
                Assert.Equal(preloaderBytes, downloaded);
            }
        }
        finally
        {
            await Wave1D_ClientUpdateEndpointsTests.StopServerAsync(app, http, tempDir);
        }
    }

    // =========================================================================
    // 5. Launcher 回归验证（反射加载 Release BazaarLauncher.dll，@audit-launcher）
    // =========================================================================

    [Fact]
    public void Launcher_TournamentPresetStore_MigratesLegacyStartingExperience3To2()
    {
        var asm = _launcherFx.LauncherAssembly;
        Type storeType = asm.GetType("BazaarLauncher.TournamentPresetStore", throwOnError: true)!;
        Type storeDataType = storeType.GetNestedType("StoreData", BindingFlags.NonPublic | BindingFlags.Public)!;
        Type presetSlotType = storeType.GetNestedType("PresetSlot", BindingFlags.NonPublic | BindingFlags.Public)!;
        Type rulesType = asm.GetType("BazaarLauncher.CustomRunRuleSet", throwOnError: true)!;

        // 校验 CurrentSchemaVersion == 2
        FieldInfo? schemaConst = storeType.GetField("CurrentSchemaVersion", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(schemaConst);
        Assert.Equal(2, (int)schemaConst!.GetRawConstantValue()!);

        // 构造旧版 StoreData（SchemaVersion=0）：LastTournamentRules=PureOfficial+3XP、槽位0=ExtremeRoguelike+3XP、槽位1=EnhancedFun+6XP
        object data = Activator.CreateInstance(storeDataType)!;
        Assert.Equal(0, storeDataType.GetProperty("SchemaVersion")!.GetValue(data));

        object lastRules = Activator.CreateInstance(rulesType)!;
        rulesType.GetProperty("PresetId")!.SetValue(lastRules, "PureOfficial");
        rulesType.GetProperty("StartingExperience")!.SetValue(lastRules, 3);
        storeDataType.GetProperty("LastTournamentRules")!.SetValue(data, lastRules);

        object slot0Rules = Activator.CreateInstance(rulesType)!;
        rulesType.GetProperty("PresetId")!.SetValue(slot0Rules, "ExtremeRoguelike");
        rulesType.GetProperty("StartingExperience")!.SetValue(slot0Rules, 3);

        object slot1Rules = Activator.CreateInstance(rulesType)!;
        rulesType.GetProperty("PresetId")!.SetValue(slot1Rules, "EnhancedFun");
        rulesType.GetProperty("StartingExperience")!.SetValue(slot1Rules, 6);

        object slot0 = Activator.CreateInstance(presetSlotType)!;
        presetSlotType.GetProperty("SlotIndex")!.SetValue(slot0, 0);
        presetSlotType.GetProperty("Rules")!.SetValue(slot0, slot0Rules);

        object slot1 = Activator.CreateInstance(presetSlotType)!;
        presetSlotType.GetProperty("SlotIndex")!.SetValue(slot1, 1);
        presetSlotType.GetProperty("Rules")!.SetValue(slot1, slot1Rules);

        var presetsProp = storeDataType.GetProperty("Presets")!;
        object presetsList = presetsProp.GetValue(data)!;
        MethodInfo addMethod = presetsList.GetType().GetMethod("Add")!;
        addMethod.Invoke(presetsList, [slot0]);
        addMethod.Invoke(presetsList, [slot1]);

        MethodInfo? migrateMethod = storeType.GetMethod("MigrateStoreToCurrentSchemaLocked", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(migrateMethod);
        bool changed = (bool)migrateMethod!.Invoke(null, [data])!;
        Assert.True(changed);

        Assert.Equal(2, rulesType.GetProperty("StartingExperience")!.GetValue(lastRules));
        Assert.Equal(false, rulesType.GetProperty("IsCustomPowerModified")!.GetValue(lastRules));
        Assert.Equal(2, rulesType.GetProperty("StartingExperience")!.GetValue(slot0Rules));
        Assert.Equal(6, rulesType.GetProperty("StartingExperience")!.GetValue(slot1Rules));
    }

    [Fact]
    public void Launcher_ApplyLocalPresetDefaults_ClearsAndWritesEncounterCategoryMultipliers()
    {
        Type rulesType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.CustomRunRuleSet", throwOnError: true)!;
        object rules = Activator.CreateInstance(rulesType)!;
        PropertyInfo multProp = rulesType.GetProperty("EncounterCategoryMultipliers")!;
        MethodInfo applyMethod = rulesType.GetMethod("ApplyLocalPresetDefaults", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

        // 预设前先写入残留倍率 Monsters=2.0
        var mults = (Dictionary<string, double>)multProp.GetValue(rules)!;
        mults["Monsters"] = 2.0;
        mults["MerchantItems"] = 1.9;

        // 1) EnhancedFun：必须先清空残留（不含 Monsters），并写入 7 类 1.4 倍率
        applyMethod.Invoke(rules, ["EnhancedFun", "Standard"]);
        mults = (Dictionary<string, double>)multProp.GetValue(rules)!;
        Assert.False(mults.ContainsKey("Monsters"));
        Assert.False(mults.ContainsKey("MerchantItems"));
        string[] enhancedKeys =
        [
            "PedestalEnchant", "PedestalEnchantRandom", "PedestalUpgrade",
            "EventCultAndMystery", "EventExpeditionAgent", "EventEconomyStats", "EventFreeDealTransform"
        ];
        Assert.Equal(7, mults.Count);
        foreach (string k in enhancedKeys)
            Assert.Equal(1.4, mults[k], 3);

        // 2) ExtremeRoguelike：写入 7 类 1.6 + Monsters=1.25
        applyMethod.Invoke(rules, ["ExtremeRoguelike", "Standard"]);
        mults = (Dictionary<string, double>)multProp.GetValue(rules)!;
        Assert.Equal(8, mults.Count);
        foreach (string k in enhancedKeys)
            Assert.Equal(1.6, mults[k], 3);
        Assert.Equal(1.25, mults["Monsters"], 3);

        // 3) 切回 PureOfficial：全部倍率必须清空
        applyMethod.Invoke(rules, ["PureOfficial", "Standard"]);
        mults = (Dictionary<string, double>)multProp.GetValue(rules)!;
        Assert.Empty(mults);
    }

    [Fact]
    public void Launcher_ComputeCustomPowerModified_DetectsArchetypeWeightAndCapChanges()
    {
        Type rulesType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.CustomRunRuleSet", throwOnError: true)!;
        object rules = Activator.CreateInstance(rulesType)!;
        MethodInfo computeMethod = rulesType.GetMethod("ComputeCustomPowerModified", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

        Assert.False((bool)computeMethod.Invoke(rules, null)!);

        rulesType.GetProperty("ArchetypeWeightMultiplier")!.SetValue(rules, 2.5);
        Assert.True((bool)computeMethod.Invoke(rules, null)!);

        rulesType.GetProperty("ArchetypeWeightMultiplier")!.SetValue(rules, 2.0);
        Assert.False((bool)computeMethod.Invoke(rules, null)!);

        rulesType.GetProperty("ArchetypeMultiMatchCap")!.SetValue(rules, 4.0);
        Assert.True((bool)computeMethod.Invoke(rules, null)!);
    }

    [Fact]
    public void Launcher_RuleEditorBuffer_DefaultExperienceTextIs2()
    {
        Type uiType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.CustomGameplayUI", throwOnError: true)!;
        Type bufType = uiType.GetNestedType("RuleEditorBuffer", BindingFlags.NonPublic | BindingFlags.Public)!;
        Assert.NotNull(bufType);
        object buf = Activator.CreateInstance(bufType)!;
        FieldInfo? expField = bufType.GetField("ExperienceText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(expField);
        Assert.Equal("2", (string)expField!.GetValue(buf)!);
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
