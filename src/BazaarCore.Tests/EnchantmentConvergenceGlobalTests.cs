using System.Security.Cryptography;
using System.Text.Json;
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
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using BazaarServer.Tournament;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 全仓附魔统一收口（Layer 1 CardInstance + EnchantmentConvergenceHub / Layer 2 W8b 兜底屏障）
/// 与海盗皮肤单局资产解析（#354 P0 #1）全矩阵真实行为回归测试套件：
/// 1. 全部 15 张「20 金附魔」事件步骤卡（MultiEnchant + 2 槽棱彩军械库）保留原附魔、叠加新附魔并递增 VisualBindingsRevision；
/// 2. 祭坛附魔（TPedestalBehaviorEnchant 固定 + TPedestalBehaviorEnchantRandom 随机）保留旧附魔、事件与表层一致、满附魔池不刷空转祭坛；
/// 3. 二合一融合（真实 SelectItemCommand 合并副附魔 + 满槽同计数内容置换仍递增 VisualBindingsRevision）；
/// 4. TActionCardTransform 变形多附魔卡（AllEnchanted + MultiEnchant 同开绝不被 string.IsNullOrEmpty(replacement.Enchantment) 吞副槽）；
/// 5. 镜像商店复制（Magic Mirror / DealMirrorPass）完整保留玩家多附魔物品全部副附魔；
/// 6. 沙盒 Tiny：对多附魔 Medium 物品挂 Tiny 绝不清空原附魔，对原版 Small 物品挂 Tiny 精准拦截；
/// 7. CoreCard == null 重建兜底（直调 RestoreCoreEnchantmentsFromEntry + RunEngine 祭坛重建 + ShopEngine 镜像重建均 100% 无损恢复副附魔）；
/// 8. 纯原版 0-Mod 多附魔新卡登记 + WireProtocolReconciler W8b 多附魔指纹修订号兜底屏障；
/// 9. 海盗二次元皮肤包（mods/vanessa-anime-skin，enabledByDefault:false）未全局启用时 TryResolveAssetBySha256 命中全部 9 张 PNG 真实字节。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class EnchantmentConvergenceGlobalTests
{
    private const string MagicMirrorEncounterId = "3e07a32a-c304-4086-825b-8465436e9246";
    private const string YetarianTombPedestalId = "04f879e5-94fe-42ae-aa7a-273edbd6d410"; // Icy
    private const string SiroccoSteppePedestalId = "8e1fe6b3-d96d-4587-a09d-1bf656d9b364"; // Turbo
    private const string TheArtistPedestalId = "49717d0f-71de-4291-8af6-d9c41ad3f438"; // Random

    /// <summary>#355 枚举的全库 15 张「20 金附魔」强化事件步骤卡完整清单。</summary>
    private static readonly (string TemplateId, string Name)[] All15TwentyGoldEnchantSteps =
    [
        ("6dd18408-93e7-46d3-9835-6b93d3294c0a", "Enchant (Form)"),
        ("5c32f19b-114c-44fe-a4a5-cb96b99f0917", "Engrave (Form)"),
        ("0e7ff8fa-5464-4f45-a281-18b7f3e02f41", "Enchant (Botul)"),
        ("2284359e-ee5e-4098-a127-e9a159d7f1e6", "Enchant (Flambe)"),
        ("f9181faa-7948-4c17-a635-dca6cf5f2e41", "Enchant (Aldric)"),
        ("d811b730-f816-4148-b390-439a05a0ddd1", "Enchant (D'flek)"),
        ("b643022f-5be3-4348-8f92-555021377d94", "Enchant (Aurora Dome)"),
        ("5cf769d2-7595-4701-a91a-b02b1a10671f", "Enchant (Concert Hall)"),
        ("701ae479-3ccc-4519-bd91-4a455020a218", "Enchant (Farmer's Market)"),
        ("a4f7443b-8fbe-4d53-a784-6637bb127e7a", "Enchant (Frog Hollow)"),
        ("472d42cc-6d6b-4302-a3f7-a516d8ea447f", "Enchant (Launch Tower)"),
        ("c5d2b18e-6563-4acf-82f0-6edb7076a41a", "Enchant (Ledger)"),
        ("fb10c10e-a2bb-4470-838f-0732c4f5181d", "Enchant (Mad Maddie)"),
        ("68d636dc-41ce-4b27-a78b-2d8a48832b17", "Enchant (Robotics Factory)"),
        ("d1ecfe55-0a61-4dc8-a38f-a3d3f76dba29", "Enchant (Tomb of the Ancients)"),
    ];

    private static SharedGameDataFixture.SharedGameDataSnapshot Shared => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero,
        CustomRunRuleSet customRules,
        int seed = 20261214,
        params string[] activeHextechIds)
    {
        var run = new RunState
        {
            RunId = "ecgt_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = 8,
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
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 300);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 8);

        var engine = new RunEngine(
            run,
            Shared.Pool,
            Shared.CreateMonstersCopy(),
            Shared.LevelUps,
            Shared.Mode,
            Shared.Repo,
            new PvpGhostPool());
        return (run, engine);
    }

    private static CardTemplate FindItemSupportingEnchantments(
        CardSize? requiredSize = null,
        string? excludeTemplateId = null,
        params string[] requiredEnchants)
    {
        return Shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && Shared.Pool.IsAssetValid(c.Id)
            && (excludeTemplateId == null || !string.Equals(c.Id, excludeTemplateId, StringComparison.OrdinalIgnoreCase))
            && (!requiredSize.HasValue || c.CardSize == requiredSize.Value)
            && c.Tiers != null
            && c.Tiers.ContainsKey("Silver")
            && c.Tiers.ContainsKey("Gold")
            && c.Enchantments != null
            && requiredEnchants.All(e => c.Enchantments.Keys.Any(k => string.Equals(k, e, StringComparison.OrdinalIgnoreCase))));
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        CardTemplate tpl,
        ETier tier,
        EInventorySection section,
        int slot,
        params string[] enchantments)
    {
        string instId = $"itm_ec_{run.NextInstanceSeq++}";
        var ci = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), null, instId);
        int cap = Math.Max(run.GetMaxEnchantmentSlots(), Math.Max(1, enchantments.Length));
        foreach (var ench in enchantments)
        {
            var mut = ci.TryApplyEnchantmentUnified(ench, DurationTarget.Permanent, cap, preventOverride: false);
            Assert.True(mut.Applied, $"初始化附魔 {ench} 到 {tpl.InternalName} 失败: {mut.RejectedReason}");
        }

        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(ci, slot), $"向 {section} 槽位 {slot} 放置 {tpl.InternalName} 失败");

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(ci.EffectiveSize.ToString()),
            Tier = tier,
            Enchantment = EnchantmentConvergenceHub.ParseEnchantmentOrNull(ci.Enchantment),
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)ci.StartSlot,
        };
        RunState.PopulateMetaFromTemplate(entry, Shared.Pool.Get(tpl.Id), tpl);
        entry.BindAlignedCoreCard(ci);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry, bumpRevisionIfMultiEnchant: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunEngine.Outcome EnterEncounter(
        RunState run,
        RunEngine engine,
        string encounterId,
        ECardType cardType)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_ec_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(encounterId),
            Type = cardType,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, Shared.Pool.Get(encounterId), Shared.Repo.GetCard(encounterId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(res.Error);
        return res;
    }

    // =========================================================================
    // 1. 全部 15 张「20 金附魔」事件步骤卡（MultiEnchant + 2 槽棱彩军械库）
    // =========================================================================

    [Fact]
    public void T1_All15_TwentyGoldEnchantStepCards_PreserveExistingEnchantmentAndBumpRevision()
    {
        var repo = Shared.Repo;
        int verifiedCount = 0;

        foreach (var (stepId, stepName) in All15TwentyGoldEnchantSteps)
        {
            var stepTpl = repo.GetCard(stepId);
            Assert.NotNull(stepTpl);
            Assert.Equal("EncounterStep", stepTpl!.Type);
            Assert.True(stepTpl.Abilities.TryGetValue("0", out var ability0), $"{stepName} 缺少 Ability 0");
            Assert.NotNull(ability0.Action);
            Assert.Equal("TActionCardEnchantRandom", ability0.Action!.Type);

            var weightedPool = ability0.Action.GetWeightedEnchantments();
            Assert.True(weightedPool.Count >= 4, $"{stepName} 附魔候选池异常偏小");
            var poolNames = weightedPool
                .Select(w => w.Enchantment)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var targetCond = ability0.Action.Target?.GetSingleCondition(GameDatabaseLoader.JsonOptions);
            Assert.NotNull(targetCond);

            // 从真实 GameData.db 中匹配一张满足该步骤目标条件且至少有 3 种池内合法附魔的物品
            CardTemplate? matchingTpl = null;
            string? initialEnch = null;
            var probePs = new PlayerState("probe", "Probe", "Vanessa", unlockedHandSlots: 10);
            var probeCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, probePs, probePs, new Random(1));

            foreach (var cand in repo.CardsById.Values)
            {
                if (!string.Equals(cand.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Guid.TryParse(cand.Id, out _)) continue;
                if (cand.Enchantments == null || cand.Enchantments.Count < 3) continue;

                var overlap = cand.Enchantments.Keys
                    .Where(k => poolNames.Contains(k) && !string.Equals(k, "Tiny", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (overlap.Count < 3) continue;

                var probeCard = new CardInstance(cand, cand.DefaultTier, null, "probe_item");
                string candidateInitial = overlap[0];
                var probeMut = probeCard.TryApplyEnchantmentUnified(candidateInitial, DurationTarget.Permanent, maxSlots: 2);
                if (!probeMut.Applied) continue;
                if (ValueAndConditionEvaluator.EvaluateCardCondition(targetCond, probeCard, probePs, probeCtx))
                {
                    matchingTpl = cand;
                    initialEnch = candidateInitial;
                    break;
                }
            }

            Assert.True(matchingTpl != null && !string.IsNullOrWhiteSpace(initialEnch),
                $"未能在 GameData.db 中为 {stepName} ({stepId}) 找到满足条件的目标物品");

            // 分别在 MultiEnchant（无限槽）与 棱彩军械库（2 槽）两种多附魔模式下验证
            var modes = new (string Label, CustomRunRuleSet Rules, string[] Hextech)[]
            {
                ("MultiEnchant", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant }, Array.Empty<string>()),
                ("PrismaticArmory_2Slots", new CustomRunRuleSet(), ["hex_p_prismatic_armory"]),
            };

            foreach (var (modeLabel, rules, hextech) in modes)
            {
                var (run, engine) = CreateRun(EHero.Vanessa, rules, seed: 20261214 + verifiedCount, hextech);
                Assert.True(run.GetMaxEnchantmentSlots() >= 2, $"{modeLabel} 附魔上限必须 >= 2");

                var targetTier = ShopEngine.ParseTier(matchingTpl!.DefaultTier.ToString());
                var item = AddOwnedItem(run, matchingTpl, targetTier, EInventorySection.Hand, slot: 0, initialEnch!);

                // 将步骤卡直接放入当前 Encounter 货架并通过 RunEngine 真实消费
                run.State = ERunState.Encounter;
                run.SelectionSet.Clear();
                run.SelectionRules = new TSelectionContextRules
                {
                    CanExit = true,
                    CanSelectMultiple = false,
                    SelectionIsFree = false,
                };
                string stepInstId = $"stp_ec_{run.NextInstanceSeq++}";
                var stepEntry = new RunState.CardEntry
                {
                    InstanceId = stepInstId,
                    TemplateId = Guid.Parse(stepId),
                    Type = ECardType.EncounterStep,
                    Size = ECardSize.Medium,
                    Tier = ETier.Gold,
                    Owner = null,
                };
                RunState.PopulateMetaFromTemplate(stepEntry, Shared.Pool.Get(stepId), stepTpl);
                run.Cards[stepInstId] = stepEntry;
                run.SelectionSet.Add(stepInstId);

                int revBefore = run.VisualBindingsRevision;
                var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepInstId) });
                Assert.Null(outcome.Error);

                var allAfter = item.CoreCard!.GetAllEnchantments();
                Assert.True(
                    allAfter.Count == 2,
                    $"[{modeLabel}] {stepName} ({stepId}) 执行后附魔数应从 1 叠至 2，实际={allAfter.Count} [{string.Join(",", allAfter)}]");
                Assert.Contains(initialEnch!, allAfter, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(2, allAfter.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                Assert.Equal(
                    EnchantmentConvergenceHub.ParseEnchantmentOrNull(item.CoreCard.Enchantment),
                    item.Enchantment);
                Assert.NotNull(item.CachedExtraEnchantments);
                Assert.Contains(initialEnch!, item.CachedExtraEnchantments!, StringComparer.OrdinalIgnoreCase);
                Assert.True(
                    run.VisualBindingsRevision > revBefore,
                    $"[{modeLabel}] {stepName} ({stepId}) 叠附魔后必须递增 VisualBindingsRevision");
            }

            verifiedCount++;
        }

        Assert.Equal(15, verifiedCount);
    }

    // =========================================================================
    // 2. 祭坛附魔（固定 + 随机）保留旧附魔、事件表层一致、满池不刷空转祭坛
    // =========================================================================

    [Fact]
    public void T2_PedestalEnchant_FixedAndRandom_PreservesOldEnchantmentsEmitsAccurateEvent_And_SkipsSaturatedPool()
    {
        var itemTpl = FindItemSupportingEnchantments(requiredSize: null, excludeTemplateId: null, "Fiery", "Icy", "Turbo", "Shielded");

        // 2A) 固定附魔祭坛（Yetarian Tomb = Icy）：保留原 Fiery、叠加 Icy、事件与 card.Enchantment 一致
        var (runFixed, engineFixed) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261230);
        var itemFixed = AddOwnedItem(runFixed, itemTpl, ETier.Gold, EInventorySection.Hand, slot: 0, "Fiery");

        EnterEncounter(runFixed, engineFixed, YetarianTombPedestalId, ECardType.PedestalEncounter);
        int revFixedBefore = runFixed.VisualBindingsRevision;
        var fixedOut = engineFixed.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(itemFixed.InstanceId) });
        Assert.Null(fixedOut.Error);

        Assert.Equal(EEnchantmentType.Icy, itemFixed.Enchantment);
        Assert.Equal(new[] { "Icy", "Fiery" }, itemFixed.CoreCard!.GetAllEnchantments());
        Assert.Equal(new[] { "Fiery" }, itemFixed.CachedExtraEnchantments);
        Assert.True(runFixed.VisualBindingsRevision > revFixedBefore);
        var fixedEnchEv = fixedOut.Events.OfType<GameSimEventCardEnchanted>()
            .LastOrDefault(e => string.Equals(e.InstanceId.ToString(), itemFixed.InstanceId, StringComparison.Ordinal));
        Assert.NotNull(fixedEnchEv);
        Assert.Equal(itemFixed.Enchantment, fixedEnchEv!.EnchantmentType);

        // 2B) 随机附魔祭坛（The Artist）：保留原 Fiery、新增不重复附魔、事件与 card.Enchantment 一致
        var (runRand, engineRand) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261231);
        var itemRand = AddOwnedItem(runRand, itemTpl, ETier.Gold, EInventorySection.Hand, slot: 0, "Fiery");

        EnterEncounter(runRand, engineRand, TheArtistPedestalId, ECardType.PedestalEncounter);
        int revRandBefore = runRand.VisualBindingsRevision;
        var randOut = engineRand.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(itemRand.InstanceId) });
        Assert.Null(randOut.Error);

        var randAll = itemRand.CoreCard!.GetAllEnchantments();
        Assert.Equal(2, randAll.Count);
        Assert.Contains("Fiery", randAll, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(EnchantmentConvergenceHub.ParseEnchantmentOrNull(itemRand.CoreCard.Enchantment), itemRand.Enchantment);
        Assert.True(runRand.VisualBindingsRevision > revRandBefore);
        var randEnchEv = randOut.Events.OfType<GameSimEventCardEnchanted>()
            .LastOrDefault(e => string.Equals(e.InstanceId.ToString(), itemRand.InstanceId, StringComparison.Ordinal));
        Assert.NotNull(randEnchEv);
        Assert.Equal(itemRand.Enchantment, randEnchEv!.EnchantmentType);

        // 2C) HasEligibleOwnedItemForPedestal：副槽已含目标固定附魔 / 已集齐全部合法附魔时不再刷空转祭坛
        var shop = new ShopEngine(runFixed, Shared.Pool, Shared.Repo, runFixed.CustomRules);
        var yetarianPool = Shared.Pool.Get(YetarianTombPedestalId);
        var yetarianCore = Shared.Repo.GetCard(YetarianTombPedestalId)!;
        var artistPool = Shared.Pool.Get(TheArtistPedestalId);
        var artistCore = Shared.Repo.GetCard(TheArtistPedestalId)!;
        var rng = new Random(99);

        // 场景 i：主附魔为 Turbo、副槽含 Icy -> Yetarian Tomb (Icy) 必须返回 false
        var psExtraHasIcy = new PlayerState("p_ped_1", "P1", "Vanessa", unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots,
        };
        var itemWithExtraIcy = new CardInstance(itemTpl, CardTier.Gold, null, "ped_extra_icy");
        itemWithExtraIcy.TryApplyEnchantmentUnified("Icy", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        itemWithExtraIcy.TryApplyEnchantmentUnified("Turbo", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        Assert.Equal("Turbo", itemWithExtraIcy.Enchantment);
        Assert.Contains("Icy", itemWithExtraIcy.ExtraEnchantments, StringComparer.OrdinalIgnoreCase);
        psExtraHasIcy.Hand.Cards.Add(itemWithExtraIcy);

        Assert.False(
            shop.HasEligibleOwnedItemForPedestal(yetarianPool, yetarianCore, psExtraHasIcy, day: 8, hour: 2, rng),
            "物品副槽已持有 Icy 时，Yetarian Tomb 不应再视其为合法附魔目标");
        Assert.True(
            shop.HasEligibleOwnedItemForPedestal(artistPool, artistCore, psExtraHasIcy, day: 8, hour: 2, rng),
            "物品仍有未获得的合法附魔时，The Artist 应允许刷新");

        // 场景 ii：物品已集齐自身全部合法非 Tiny 附魔 -> The Artist 随机祭坛必须返回 false（绝不刷空转祭坛）
        var psFull = new PlayerState("p_ped_full", "P1", "Vanessa", unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots,
        };
        var saturatedItem = new CardInstance(itemTpl, CardTier.Gold, null, "ped_saturated");
        foreach (string legalEnch in itemTpl.Enchantments!.Keys)
        {
            if (string.Equals(legalEnch, "Tiny", StringComparison.OrdinalIgnoreCase)) continue;
            saturatedItem.TryApplyEnchantmentUnified(legalEnch, DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        }
        psFull.Hand.Cards.Add(saturatedItem);

        Assert.False(
            shop.HasEligibleOwnedItemForPedestal(artistPool, artistCore, psFull, day: 8, hour: 2, rng),
            "玩家唯一物品已集齐全部合法附魔池时，The Artist 必须被拦截避免空转祭坛");
    }

    // =========================================================================
    // 3. 二合一融合保留全部副附魔 + 满槽同计数内容置换仍递增 VisualBindingsRevision
    // =========================================================================

    [Fact]
    public void T3_TwoIntoOneFusion_PreservesExtraEnchantments_And_FullSlotReplacementStillBumpsRevision()
    {
        var tpl = FindItemSupportingEnchantments(requiredSize: null, excludeTemplateId: null, "Fiery", "Toxic", "Shielded", "Restorative");

        // 3A) 真实 SelectItemCommand 二合一融合：目标带 [Toxic, Fiery]、货架供体带 [Restorative, Shielded] -> 融合升金后 4 附魔全留
        var (run, engine) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261232);

        var owned = AddOwnedItem(run, tpl, ETier.Silver, EInventorySection.Hand, slot: 0, "Fiery", "Toxic");

        // 构造货架同名同阶多附魔供体卡
        run.State = ERunState.Encounter;
        run.SelectionSet.Clear();
        run.SelectionRules = new TSelectionContextRules { CanExit = true, CanSelectMultiple = true, SelectionIsFree = false };
        string shelfInstId = $"itm_shelf_{run.NextInstanceSeq++}";
        var shelfCore = new CardInstance(tpl, CardTier.Silver, null, shelfInstId);
        shelfCore.TryApplyEnchantmentUnified("Shielded", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        shelfCore.TryApplyEnchantmentUnified("Restorative", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        var shelfEntry = new RunState.CardEntry
        {
            InstanceId = shelfInstId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(shelfCore.EffectiveSize.ToString()),
            Tier = ETier.Silver,
            Enchantment = EnchantmentConvergenceHub.ParseEnchantmentOrNull(shelfCore.Enchantment),
            Owner = null,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        RunState.PopulateMetaFromTemplate(shelfEntry, Shared.Pool.Get(tpl.Id), tpl);
        shelfEntry.BindAlignedCoreCard(shelfCore);
        shelfEntry.Attributes[ECardAttributeType.BuyPrice] = 4;
        run.Cards[shelfInstId] = shelfEntry;
        run.SelectionSet.Add(shelfInstId);

        int revBeforeFuse = run.VisualBindingsRevision;
        var fuseOut = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(shelfInstId) });
        Assert.Null(fuseOut.Error);
        Assert.Equal(ETier.Gold, owned.Tier);
        Assert.Contains(fuseOut.Events, e => e is GameSimEventCardFused);

        var fusedEnchs = owned.CoreCard!.GetAllPermanentEnchantments();
        Assert.Equal(4, fusedEnchs.Count);
        Assert.Contains("Fiery", fusedEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", fusedEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", fusedEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Restorative", fusedEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(owned.CachedExtraEnchantments);
        Assert.Equal(3, owned.CachedExtraEnchantments!.Count);
        Assert.True(run.VisualBindingsRevision > revBeforeFuse);

        // 3B) 满槽置换场景（maxSlots = 2）：操作前后 ExtraEnchantments.Count 均为 1，但副槽内容被置换，VisualBindingsRevision 仍必须递增
        var (runCap2, _) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet(),
            seed: 20261233,
            "hex_p_prismatic_armory");
        Assert.Equal(2, runCap2.GetMaxEnchantmentSlots());

        var capItem = AddOwnedItem(runCap2, tpl, ETier.Gold, EInventorySection.Hand, slot: 0, "Fiery", "Toxic");
        Assert.Equal(1, capItem.CoreCard!.ExtraEnchantments.Count);
        Assert.Equal(new[] { "Toxic", "Fiery" }, capItem.CoreCard.GetAllEnchantments());

        int revBeforeReplace = runCap2.VisualBindingsRevision;
        var replaceMut = EnchantmentConvergenceHub.ApplyToEntry(runCap2, capItem, "Shielded");
        Assert.True(replaceMut.Applied);
        Assert.Equal(1, capItem.CoreCard.ExtraEnchantments.Count); // 计数仍为 1，但内容由 [Toxic, Fiery] 变为 [Shielded, Toxic]
        Assert.Equal(new[] { "Shielded", "Toxic" }, capItem.CoreCard.GetAllEnchantments());
        Assert.Equal(new[] { "Toxic" }, capItem.CachedExtraEnchantments);
        Assert.True(
            runCap2.VisualBindingsRevision > revBeforeReplace,
            "满槽置换附魔时即使前后 ExtraEnchantments.Count 相同，仍必须按内容键变化递增 VisualBindingsRevision");

        // 3C) MergeOnFusion 场景：目标已有 1 永久 + 1 当时临时附魔（ExtraCount==1），与带永久附魔供体融合后内容键变化必增 VisualBindingsRevision
        var capItem2 = AddOwnedItem(runCap2, tpl, ETier.Silver, EInventorySection.Hand, slot: 3, "Fiery");
        EnchantmentConvergenceHub.ApplyToEntry(runCap2, capItem2, "Shielded", DurationTarget.Hour);
        Assert.Equal(1, capItem2.CoreCard!.ExtraEnchantments.Count);

        var donorCore = new CardInstance(tpl, CardTier.Silver, null, "donor_cap2");
        donorCore.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, maxSlots: 2);
        var donorEntry = new RunState.CardEntry
        {
            InstanceId = donorCore.InstanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = capItem2.Size,
            Tier = ETier.Silver,
            Enchantment = EEnchantmentType.Toxic,
        };
        donorEntry.BindAlignedCoreCard(donorCore);

        int revBeforeMerge = runCap2.VisualBindingsRevision;
        var mergeMut = EnchantmentConvergenceHub.MergeOnFusion(runCap2, capItem2, donorEntry);
        Assert.True(mergeMut.Applied);
        Assert.Contains("Fiery", capItem2.CoreCard.GetAllPermanentEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", capItem2.CoreCard.GetAllPermanentEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.True(
            runCap2.VisualBindingsRevision > revBeforeMerge,
            "MergeOnFusion 在原活跃副槽计数非零且永久副槽内容变更时必须递增 VisualBindingsRevision");
    }

    // =========================================================================
    // 4. TActionCardTransform 变形多附魔卡（AllEnchanted + MultiEnchant 不吞副槽）
    // =========================================================================

    [Fact]
    public void T4_TransformAction_AllEnchantedAndMultiEnchant_PreservesExtraEnchantments()
    {
        var repo = Shared.Repo;
        var srcTpl = FindItemSupportingEnchantments(CardSize.Medium, null, "Fiery", "Toxic", "Shielded", "Restorative");
        var dstTpl = FindItemSupportingEnchantments(CardSize.Medium, srcTpl.Id, "Fiery", "Toxic", "Shielded", "Restorative");

        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MultiEnchant,
            MutatorIds = new List<string> { MutatorCatalog.AllEnchanted },
        }.CloneNormalized();

        var p1 = new PlayerState("p1_tr", "P1", "Vanessa", unlockedHandSlots: 10)
        {
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots,
        };
        var original = new CardInstance(srcTpl, CardTier.Gold, null, "tr_orig_1");
        original.TryApplyEnchantmentUnified("Fiery", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        original.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        original.TryApplyEnchantmentUnified("Shielded", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        Assert.Equal(3, original.GetAllPermanentEnchantments().Count);
        Assert.True(p1.Hand.TryPlaceOrShift(original, 0));

        // 构造真实 GameData.db 格式的 TActionCardTransform 规则节点（含 TSpawnBehaviorEnchantment 预附魔 + AllEnchanted）
        string actionJson = $$"""
        {
          "$type": "TActionCardTransform",
          "SpawnContext": {
            "$type": "TSpawnContextQuery",
            "Groups": [
              {
                "$type": "TSpawnGroup",
                "Filters": [
                  { "$type": "TSpawnFilterIdList", "Ids": ["{{dstTpl.Id}}"] }
                ],
                "SelectionMethod": "Random"
              }
            ],
            "Limit": { "$type": "TFixedValue", "Value": 1 }
          },
          "Target": { "$type": "TTargetCardSelf" }
        }
        """;
        var transformAction = JsonSerializer.Deserialize<RuleNode>(actionJson, GameDatabaseLoader.JsonOptions);
        Assert.NotNull(transformAction);

        var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, p1, p1, new Random(20261234))
        {
            CurrentDay = 6,
            CurrentHour = 2,
            SelfCard = original,
            CustomRules = rules,
        };

        bool executed = AbilityExecutor.ExecuteAction(transformAction, original, ctx);
        Assert.True(executed, "TActionCardTransform 必须执行成功");

        var replacement = Assert.Single(p1.Hand.Cards);
        Assert.Equal(dstTpl.Id, replacement.Template.Id, ignoreCase: true);

        var repEnchs = replacement.GetAllPermanentEnchantments();
        Assert.True(
            repEnchs.Count >= 3,
            $"AllEnchanted + MultiEnchant 下变形多附魔卡绝不可吞掉副附魔，实际保留={repEnchs.Count} [{string.Join(",", repEnchs)}]");
        Assert.Contains("Fiery", repEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", repEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", repEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.True(replacement.ExtraEnchantments.Count >= 2);
    }

    // =========================================================================
    // 5. 镜像商店复制（Magic Mirror / DealMirrorPass）完整保留副附魔
    // =========================================================================

    [Fact]
    public void T5_MirrorShop_DealMirrorPass_ClonesMultiEnchantedPlayerItemWithAllExtraEnchantments()
    {
        var itemTpl = FindItemSupportingEnchantments(CardSize.Medium, null, "Fiery", "Toxic", "Shielded");
        var (run, engine) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261235);

        AddOwnedItem(run, itemTpl, ETier.Gold, EInventorySection.Hand, slot: 0, "Fiery", "Toxic", "Shielded");

        int revBefore = run.VisualBindingsRevision;
        EnterEncounter(run, engine, MagicMirrorEncounterId, ECardType.EventEncounter);

        var mirrorCandidates = run.SelectionSet
            .Select(id => run.Cards[id])
            .Where(c => c.TemplateId.ToString("D").Equals(itemTpl.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var mirrorCopy = Assert.Single(mirrorCandidates);

        Assert.NotNull(mirrorCopy.CoreCard);
        var copyEnchs = mirrorCopy.CoreCard!.GetAllPermanentEnchantments();
        Assert.Equal(3, copyEnchs.Count);
        Assert.Contains("Fiery", copyEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", copyEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", copyEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(mirrorCopy.CachedExtraEnchantments);
        Assert.Equal(2, mirrorCopy.CachedExtraEnchantments!.Count);
        Assert.True(run.VisualBindingsRevision > revBefore, "镜像商店克隆多附魔卡后必须递增 VisualBindingsRevision");
    }

    // =========================================================================
    // 6. 沙盒 Tiny：多附魔 Medium 挂 Tiny 不清原附魔 + 原版 Small 挂 Tiny 被精准拦截
    // =========================================================================

    [Fact]
    public async Task T6_SandboxTiny_PreservesMultiEnchantmentsOnMediumItem_And_RejectsVanillaSmallItem()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_ecgt_sbx_{Guid.NewGuid():N}");
        string modsDir = Path.Combine(tempRoot, "mods");
        string stateDir = Path.Combine(tempRoot, "state");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stateDir);

        string? attachedSid = null;
        Persistence? db = null;
        try
        {
            var host = new ServerModHost(Shared.Repo, Shared.DataDir, stateDir, Shared.CreateValidCardIdsCopy(), modsRootOverride: modsDir);
            db = new Persistence(Path.Combine(stateDir, "state.db"));
            var sessions = new SessionStore();
            var sseHub = new SseEventHub();
            var socialSink = new SocialAndReplayService(db, sseHub);
            var ghosts = new PvpGhostPool();
            var cardPool = Shared.CreateIsolatedCardPool();
            var monsters = Shared.CreateMonstersCopy();

            string accountId = "acc_ecgt_" + Guid.NewGuid().ToString("N")[..10];
            var sbRules = PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.SandboxLab);
            sbRules.MutatorIds.Add(MutatorCatalog.AllEnchanted);
            var run = new RunState
            {
                RunId = $"run_ecgt_{Guid.NewGuid():N}"[..24],
                GameModeId = cardPool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                AccountId = accountId,
                Username = "EnchantSandboxTester",
                CustomRules = sbRules.CloneNormalized(),
            };
            run.ActiveHextechIds.Add("hex_p_prismatic_armory");
            Assert.True(run.GetMaxEnchantmentSlots() >= 2);

            var engine = new RunEngine(
                run,
                cardPool,
                monsters,
                Shared.LevelUps,
                Shared.Mode,
                Shared.Repo,
                ghosts,
                Shared.ArchetypeIndex);
            engine.StartRun();

            var session = sessions.Create(
                accountId,
                "EnchantSandboxTester",
                new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Vanessa });
            attachedSid = session.Sid;
            SessionRegistry.Attach(session.Sid, run, engine);

            var sandbox = new SandboxEngineService(sessions, cardPool, ghosts, db, socialSink, host);

            // 找一张无光环干扰的纯净 Medium 与 Small 物品
            var medTpl = Shared.Repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Medium
                && c.Auras.Count == 0
                && Guid.TryParse(c.Id, out _)
                && c.Enchantments != null
                && c.Enchantments.ContainsKey("Fiery")
                && c.Enchantments.ContainsKey("Toxic"));
            var smallTpl = Shared.Repo.CardsById.Values.First(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase)
                && c.CardSize == CardSize.Small
                && c.Auras.Count == 0
                && Guid.TryParse(c.Id, out _)
                && c.Enchantments != null
                && c.Enchantments.ContainsKey("Fiery"));

            static string ReadHighlightId(SandboxOpResult res)
            {
                Assert.True(res.Ok, res.MessageZh);
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(res.Data));
                return doc.RootElement.GetProperty("highlightInstanceId").GetString()!;
            }

            // 1) Medium 物品叠 Fiery + Toxic 后施加 Tiny -> 必须保留全部双附魔并缩为 Small
            string medId = ReadHighlightId(await sandbox.GrantCardAsync(
                accountId,
                new SandboxGrantCardRequest(medTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: "Fiery", PreferredSlot: 0),
                CancellationToken.None));
            var addToxic = await sandbox.ModifyCardAsync(
                accountId,
                new SandboxModifyCardRequest(medId, Enchantment: "Toxic"),
                CancellationToken.None);
            Assert.True(addToxic.Ok, addToxic.MessageZh);
            Assert.Equal(new[] { "Toxic", "Fiery" }, run.Cards[medId].CoreCard!.GetAllEnchantments());

            var addTiny = await sandbox.ModifyCardAsync(
                accountId,
                new SandboxModifyCardRequest(medId, Enchantment: "Tiny"),
                CancellationToken.None);
            Assert.True(addTiny.Ok, addTiny.MessageZh);

            var medEntry = run.Cards[medId];
            Assert.True(medEntry.CoreCard!.IsTiny);
            Assert.Equal(ECardSize.Small, medEntry.Size);
            Assert.Equal(EEnchantmentType.Toxic, medEntry.Enchantment);
            Assert.Equal(new[] { "Toxic", "Fiery" }, medEntry.CoreCard.GetAllEnchantments());
            Assert.Equal(new[] { "Fiery" }, medEntry.CachedExtraEnchantments);

            // 2) 原版 Small 物品挂 Tiny 必须精准拦截且不破坏原附魔
            string smallId = ReadHighlightId(await sandbox.GrantCardAsync(
                accountId,
                new SandboxGrantCardRequest(smallTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: "Fiery", PreferredSlot: 4),
                CancellationToken.None));
            var smallTinyRes = await sandbox.ModifyCardAsync(
                accountId,
                new SandboxModifyCardRequest(smallId, Enchantment: "Tiny"),
                CancellationToken.None);
            Assert.False(smallTinyRes.Ok);
            var smallEntry = run.Cards[smallId];
            Assert.False(smallEntry.CoreCard!.IsTiny);
            Assert.Equal(EEnchantmentType.Fiery, smallEntry.Enchantment);
        }
        finally
        {
            if (attachedSid != null) SessionRegistry.Detach(attachedSid);
            db?.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    // =========================================================================
    // 7. CoreCard == null 重建兜底：副附魔从 CachedExtraEnchantments 100% 无损恢复
    // =========================================================================

    [Fact]
    public void T7_CoreCardNullRebuild_RestoresExtraEnchantmentsLosslesslyFromCachedExtraEnchantments()
    {
        var itemTpl = FindItemSupportingEnchantments(CardSize.Medium, null, "Fiery", "Toxic", "Shielded", "Turbo");
        var (run, engine) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261236);

        var entry = AddOwnedItem(run, itemTpl, ETier.Gold, EInventorySection.Hand, slot: 0, "Fiery", "Toxic", "Shielded");
        Assert.Equal(EEnchantmentType.Shielded, entry.Enchantment);
        Assert.Equal(new[] { "Toxic", "Fiery" }, entry.CachedExtraEnchantments);

        // 7A) 主动清空 CoreCard，直接走 RestoreCoreEnchantmentsFromEntry 100% 恢复
        entry.CoreCard = null!;
        var freshCore = new CardInstance(itemTpl, CardTier.Gold, entry.Enchantment?.ToString(), entry.InstanceId);
        EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(freshCore, entry);
        Assert.Equal(new[] { "Shielded", "Toxic", "Fiery" }, freshCore.GetAllPermanentEnchantments());

        // 7B) 清空 entry.CoreCard 后，通过真实 RunEngine 祭坛附魔（Sirocco Steppe = Turbo）触发 EnsureCoreCard 自动重建并叠加第 4 个附魔
        entry.CoreCard = null!;
        EnterEncounter(run, engine, SiroccoSteppePedestalId, ECardType.PedestalEncounter);
        var pedOut = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(entry.InstanceId) });
        Assert.Null(pedOut.Error);

        Assert.NotNull(entry.CoreCard);
        var rebuiltEnchs = entry.CoreCard!.GetAllPermanentEnchantments();
        Assert.Equal(4, rebuiltEnchs.Count);
        Assert.Contains("Turbo", rebuiltEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", rebuiltEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", rebuiltEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Fiery", rebuiltEnchs, StringComparer.OrdinalIgnoreCase);

        // 7C) 再次清空 entry.CoreCard，通过真实 Magic Mirror 触发 ShopEngine.DealMirrorPass 无 CoreCard 路径重建并克隆全部 4 附魔
        entry.CoreCard = null!;
        EnterEncounter(run, engine, MagicMirrorEncounterId, ECardType.EventEncounter);
        var mirrorCopy = Assert.Single(run.SelectionSet
            .Select(id => run.Cards[id])
            .Where(c => c.TemplateId.ToString("D").Equals(itemTpl.Id, StringComparison.OrdinalIgnoreCase)));
        var mirrorEnchs = mirrorCopy.CoreCard!.GetAllPermanentEnchantments();
        Assert.Equal(4, mirrorEnchs.Count);
        Assert.Contains("Turbo", mirrorEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", mirrorEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", mirrorEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Fiery", mirrorEnchs, StringComparer.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 8. 纯原版 0-Mod 多附魔新卡登记 + WireProtocolReconciler W8b 出口兜底屏障
    // =========================================================================

    [Fact]
    public void T8_VanillaMultiEnchantNewCard_And_W8bReconcilerBarrier_AlwaysBumpsVisualBindingsRevision()
    {
        var itemTpl = FindItemSupportingEnchantments(CardSize.Medium, null, "Fiery", "Toxic", "Shielded");
        var (run, _) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261237);

        // 8A) 纯原版（CustomCardId == null）多附魔新卡经 RegisterEntryEnchantmentState 登记必增 VisualBindingsRevision
        var vanillaCore = new CardInstance(itemTpl, CardTier.Gold, null, "vanilla_multi_1");
        vanillaCore.TryApplyEnchantmentUnified("Fiery", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        vanillaCore.TryApplyEnchantmentUnified("Toxic", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        var vanillaEntry = new RunState.CardEntry
        {
            InstanceId = vanillaCore.InstanceId,
            TemplateId = Guid.Parse(itemTpl.Id),
            CustomCardId = null,
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        vanillaEntry.BindAlignedCoreCard(vanillaCore);
        run.Cards[vanillaEntry.InstanceId] = vanillaEntry;

        int revBeforeReg = run.VisualBindingsRevision;
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, vanillaEntry, bumpRevisionIfMultiEnchant: true);
        Assert.True(run.VisualBindingsRevision > revBeforeReg, "纯原版多附魔新卡登记必须递增 VisualBindingsRevision");

        // 8B) 绕过中枢直接修改 CoreCard 附魔（模拟未来某新路径漏增修订号），WireProtocolReconciler W8b 必须自动捕获并兜底递增
        var beforeSnap = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        int revBeforeBypass = run.VisualBindingsRevision;
        var directMut = vanillaCore.TryApplyEnchantmentUnified("Shielded", DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots);
        Assert.True(directMut.Applied);
        Assert.Equal(revBeforeBypass, run.VisualBindingsRevision);

        var outcome = new RunEngine.Outcome();
        WireProtocolReconciler.ReconcileCommandExit(
            run,
            outcome,
            in beforeSnap,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);
        Assert.True(
            run.VisualBindingsRevision > revBeforeBypass,
            "WireProtocolReconciler W8b 兜底屏障必须在检测到持有物品多附魔指纹漂移时自动递增 VisualBindingsRevision");

        // 8C) 幂等性：指纹无变化时 W8b 不得误增 VisualBindingsRevision
        var stableSnap = WireProtocolReconciler.WireFrameSnapshot.Capture(run);
        int revStable = run.VisualBindingsRevision;
        var stableOutcome = new RunEngine.Outcome();
        WireProtocolReconciler.ReconcileCommandExit(
            run,
            stableOutcome,
            in stableSnap,
            runEnded: false,
            synthesizedEncounterCardThisCommand: false,
            needsTailStateSyncThisCommand: false,
            hasRemainingLootCandidates: () => false);
        Assert.Equal(revStable, run.VisualBindingsRevision);
    }

    // =========================================================================
    // 9. 海盗二次元皮肤单局选用资产解析（#354 P0 #1：未全局启用仍 100% 命中 PNG 字节）
    // =========================================================================

    [Fact]
    public void T9_VanessaAnimeSkin_DisabledByDefault_TryResolveAssetBySha256_ReturnsRealPngBytes()
    {
        string sourceSkinDir = Path.Combine(Shared.MainRepoRoot, "mods", "vanessa-anime-skin");
        Assert.True(Directory.Exists(sourceSkinDir), $"未找到本地皮肤 Mod 目录：{sourceSkinDir}");
        string sourceAssetsDir = Path.Combine(sourceSkinDir, "assets");
        var pngFiles = Directory.GetFiles(sourceAssetsDir, "*.png", SearchOption.TopDirectoryOnly)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.Equal(9, pngFiles.Length);

        // 仅拷贝 vanessa-anime-skin 到隔离临时目录（避免触发其他默认启用 Mod 的全局 Hook 副作用）
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_ecgt_skin_{Guid.NewGuid():N}");
        string tempModsDir = Path.Combine(tempRoot, "mods");
        string tempSkinDir = Path.Combine(tempModsDir, "vanessa-anime-skin");
        string tempStateDir = Path.Combine(tempRoot, "state");
        Directory.CreateDirectory(tempStateDir);
        CopyDirectoryRecursive(sourceSkinDir, tempSkinDir);

        try
        {
            var host = new ServerModHost(
                Shared.Repo,
                Shared.DataDir,
                tempStateDir,
                Shared.CreateValidCardIdsCopy(),
                modsRootOverride: tempModsDir);

            // 确认 vanessa-anime-skin 确实保持 enabledByDefault:false（未全局启用）
            var skinStatus = Assert.Single(
                host.GetAllModStatuses(),
                m => string.Equals(m.Id, "vanessa-anime-skin", StringComparison.OrdinalIgnoreCase));
            Assert.False(skinStatus.Enabled, "vanessa-anime-skin 应默认保持未全局启用状态");
            Assert.False(skinStatus.Loaded, "未全局启用时不应进入全局已加载列表");

            // 逐一验证全部 9 张 PNG（hero_vanessa.png + 8 张海盗卡图）均可通过 SHA256 解析并返回真实字节
            foreach (string pngPath in pngFiles)
            {
                byte[] expectedBytes = File.ReadAllBytes(pngPath);
                Assert.True(expectedBytes.Length > 1024, $"皮肤资产文件异常过小: {pngPath}");
                string sha256 = Convert.ToHexString(SHA256.HashData(expectedBytes)).ToLowerInvariant();

                bool resolved = host.TryResolveAssetBySha256(sha256, out var asset);
                Assert.True(resolved, $"未全局启用时 TryResolveAssetBySha256 必须命中 {Path.GetFileName(pngPath)} ({sha256})");
                Assert.NotNull(asset);
                Assert.Equal(expectedBytes.Length, asset!.Bytes);
                Assert.True(File.Exists(asset.FullFilePath), $"解析出的资产文件路径不存在: {asset.FullFilePath}");
                byte[] actualBytes = File.ReadAllBytes(asset.FullFilePath);
                Assert.Equal(expectedBytes, actualBytes);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
        }
    }
}
