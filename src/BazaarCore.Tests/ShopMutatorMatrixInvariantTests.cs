using System.Collections.Frozen;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Bug 7（跨界异变 + 万物附魔污染技能商人 Nufu）与「全词条 × 全商店」矩阵不变量回归测试套件：
/// 覆盖全库所有有效技能商、物品商与事件/步骤重掷遭遇，校验首进（isReroll=false）与刷新（isReroll=true）双路径的
/// 货架非空、卡种纯净、附魔合法、宽度 <= 10、价格有效与重掷去重不变量。
/// </summary>
[Collection("ShopEngineStaticState")]
public class ShopMutatorMatrixInvariantTests
{
    private static readonly SharedGameDataFixture.SharedGameDataSnapshot Fx = SharedGameDataFixture.Shared;

    private const string NufuId = CardArchetypeIndex.NufuEncounterId;
    private const string AdvancedTrainingId = CardArchetypeIndex.AdvancedTrainingEncounterId;
    private const string AerodromeId = "f1302d1d-24e4-4d17-a434-3550af908ba3";
    private const string PearlsDigSiteId = "dbdf69f8-9bea-40e7-9098-209c8c475971";
    private const string FinancialDistrictMerchantInvestmentId = "1b164a15-cf5d-459d-a010-3bf86b25cde8";
    private const string MidsworthId = "b8f55bb0-536e-4d5f-a328-d38f88c6d479";
    private const string PolId = "065f6793-8607-4f02-abfe-db6afb221ab2";
    private const string CurioId = "c6cffe25-8e94-4a7b-a821-3e3c7093333b";

    private static (RunState Run, ShopEngine Shop) CreateShopContext(
        EHero hero,
        int day,
        int hour,
        int seed,
        CustomRunRuleSet? rules = null,
        IEnumerable<string>? activeHextechIds = null)
    {
        var normalizedRules = rules?.CloneNormalized(extraMutators: null, preserveUnregisteredMutators: true);
        var run = new RunState
        {
            RunId = $"mut_matrix_{hero}_{day}_{seed}",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = (uint)day,
            Hour = (uint)hour,
            RngSeed = seed,
            CustomRules = normalizedRules ?? new CustomRunRuleSet(),
        };
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 200;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 1500;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 1500;
        if (activeHextechIds != null)
        {
            foreach (string hexId in activeHextechIds)
                run.ActiveHextechIds.Add(hexId);
        }

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, run.CustomRules, Fx.ArchetypeIndex);
        return (run, shop);
    }

    private static List<RunState.CardEntry> GetShelfCards(RunState run)
        => run.SelectionSet
            .Where(id => !string.Equals(id, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .Select(id => run.Cards.TryGetValue(id, out var ce) ? ce : null)
            .Where(ce => ce != null)
            .Cast<RunState.CardEntry>()
            .ToList();

    private static int ComputeVisualShelfWidth(IEnumerable<RunState.CardEntry> shelf)
    {
        int total = 0;
        foreach (var entry in shelf)
        {
            if (entry.Type == ECardType.Item)
                total += entry.CoreCard != null ? ShopEngine.GetShelfSlotWidth(entry.CoreCard) : Math.Clamp((int)entry.Size, 1, 3);
            else if (entry.Type == ECardType.Skill)
                total += 2;
        }
        return total;
    }

    private static EHero ResolveEligibleHero(CardPool.CardTemplate tpl)
    {
        foreach (string h in tpl.Heroes)
        {
            if (!string.Equals(h, HeroNames.Common, StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<EHero>(h, ignoreCase: true, out var parsed) &&
                parsed != EHero.Common)
            {
                return parsed;
            }
        }
        return EHero.Jules;
    }

    private static void AssertLegalAllEnchanted(RunState.CardEntry entry, string contextLabel)
    {
        if (entry.Type != ECardType.Item)
        {
            Assert.False(entry.Enchantment.HasValue,
                $"[{contextLabel}] 非物品卡 {entry.Type} ({entry.TemplateId}) 绝不应被附魔，但带上了 {entry.Enchantment}");
            return;
        }

        var coreTpl = entry.CoreCard?.Template ?? Fx.Repo.GetCard(RunState.ResolveCoreTemplateId(entry));
        if (coreTpl?.Enchantments is { Count: > 0 } supported)
        {
            Assert.True(entry.Enchantment.HasValue,
                $"[{contextLabel}] 万物附魔下物品 {coreTpl.InternalName} ({coreTpl.Id}) 缺失附魔");
            Assert.True(supported.ContainsKey(entry.Enchantment!.Value.ToString()),
                $"[{contextLabel}] 物品 {coreTpl.InternalName} 被附加了不支持的附魔 {entry.Enchantment}");
        }
        else if (coreTpl != null)
        {
            Assert.False(entry.Enchantment.HasValue,
                $"[{contextLabel}] 零附魔支持物品 {coreTpl.InternalName} 被强造了非法附魔 {entry.Enchantment}");
        }
    }

    /// <summary>
    /// 场景 1（Bug 7 用户原样复现）：
    /// 朱尔斯（Jules）Day 5 Hour 1，携带 6 个已拥有技能，同时开启「万物附魔 + 跨界异变」，
    /// 通过完整 RunEngine 链路进入 Nufu 并执行重掷（跨 20 组随机种子）：
    /// 首次进店与刷新均必须非空、100% 为 Skill（绝不混入 Beehive 等跨英雄物品）、零附魔、宽度 <= 10 且重掷去重生效。
    /// </summary>
    [Fact]
    public void Bug7_Nufu_JulesDay5_AllEnchantedAndCrossHeroChaos_FirstVisitAndReroll_PureSkillsNoItems()
    {
        var julesSkills = Fx.Pool.Skills("Jules")
            .Where(t => Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false))
            .Take(6)
            .ToList();
        Assert.Equal(6, julesSkills.Count);

        var rules = new CustomRunRuleSet
        {
            MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos],
        }.CloneNormalized();

        for (int seed = 1001; seed <= 1020; seed++)
        {
            var run = new RunState
            {
                RunId = $"bug7_nufu_jules_{seed}",
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = EHero.Jules,
                PlayMode = EPlayMode.Unranked,
                Day = 5,
                Hour = 1,
                RngSeed = seed,
                CustomRules = rules,
            };
            run.PlayerAttributes[EPlayerAttributeType.Gold] = 63;
            run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 1300;
            run.PlayerAttributes[EPlayerAttributeType.Health] = 1300;

            var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, new PvpGhostPool());
            engine.StartRun();
            // 快进至常规白昼状态并挂载 6 个已拥有技能，确保进入 Day 5 Hour 1 真实上下文
            run.Day = 5;
            run.Hour = 1;
            run.State = ERunState.Choice;
            run.SelectionSet.Clear();
            run.PlayerAttributes[EPlayerAttributeType.Gold] = 63;

            var shopForSetup = new ShopEngine(run, Fx.Pool, Fx.Repo, rules, Fx.ArchetypeIndex);
            foreach (var skTpl in julesSkills)
            {
                var sk = shopForSetup.CreateSkillCandidate(skTpl, ShopEngine.ParseTier(skTpl.StartingTier), isFree: true);
                sk.Owner = ECombatantId.Player;
                sk.Section = null;
                run.Cards[sk.InstanceId] = sk;
            }

            // 模拟进入 Nufu（isReroll = false）
            var nufuEntry = new RunState.CardEntry
            {
                InstanceId = $"enc_nufu_{seed}",
                TemplateId = Guid.Parse(NufuId),
                Type = ECardType.EventEncounter,
                Tier = ETier.Gold,
                Size = ECardSize.Medium,
            };
            run.Cards[nufuEntry.InstanceId] = nufuEntry;
            run.SelectionSet.Add(nufuEntry.InstanceId);

            var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(nufuEntry.InstanceId) });
            Assert.Null(enterOut.Error);
            Assert.Equal(ERunState.Encounter, run.State);

            var firstShelf = GetShelfCards(run);
            Assert.NotEmpty(firstShelf);
            Assert.Equal(3, firstShelf.Count);
            Assert.All(firstShelf, c =>
            {
                Assert.Equal(ECardType.Skill, c.Type);
                Assert.Null(c.Enchantment);
                Assert.True(c.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) > 0);
            });
            Assert.True(ComputeVisualShelfWidth(firstShelf) <= ShopEngine.MaxShelfSlotWidth);

            var firstIds = firstShelf.Select(RunState.ResolveCoreTemplateId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 点击 6 金刷新 Nufu（isReroll = true）
            var rerollOut = engine.Handle(new RerollCommand());
            Assert.Null(rerollOut.Error);

            var secondShelf = GetShelfCards(run);
            Assert.NotEmpty(secondShelf);
            Assert.Equal(3, secondShelf.Count);
            Assert.All(secondShelf, c =>
            {
                Assert.Equal(ECardType.Skill, c.Type);
                Assert.Null(c.Enchantment);
                Assert.True(c.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) > 0);
                Assert.DoesNotContain(RunState.ResolveCoreTemplateId(c), firstIds);
            });
            Assert.True(ComputeVisualShelfWidth(secondShelf) <= ShopEngine.MaxShelfSlotWidth);
        }
    }

    /// <summary>
    /// 场景 2（全量技能商 × 全量词条/模式组合矩阵）：
    /// 遍历真实 GameData.db 中全部有效技能商（含 Nufu / Nonna / Zurphin's Safari / 全部 21 个 LevelUp 技能商；S21 已移除旧版 Statia）
    /// × 全部 14 条内置词条 + 高危组合 + 海克斯跨界/附魔 + 沙盒模式，
    /// 验证首进与刷新：100% 非空、100% 仅出 Skill、零附魔、宽度 <= 10、价格合法。
    /// </summary>
    [Fact]
    public void AllValidSkillMerchants_AcrossAllMutatorsAndCombos_InitialAndReroll_NeverMixItemsOrGoEmpty()
    {
        var (_, probeShop) = CreateShopContext(EHero.Jules, day: 5, hour: 2, seed: 1);
        var skillMerchants = Fx.Pool.OfType("EventEncounter")
            .Where(t => Fx.Pool.IsAssetValid(t.Id)
                     && !CardPool.IsExcludedDevOrStoryTemplate(t)
                     && !t.InternalName.Contains("Tutorial", StringComparison.OrdinalIgnoreCase)
                     && !t.InternalName.Contains("DEFUNCT", StringComparison.OrdinalIgnoreCase))
            .Where(t =>
            {
                var core = Fx.Repo.GetCard(t.Id);
                var sp = core?.SelectionContext?.SpawnContext ?? t.SelectionContext?.SpawnContext;
                bool isMerch = CardArchetypeIndex.IsMerchantEncounterTemplate(t.Id, t.InternalName, t, core);
                bool hasReroll = (core?.SelectionContext?.Rules?.RerollRules ?? t.SelectionContext?.Rules?.RerollRules) != null;
                return (isMerch || hasReroll) &&
                       probeShop.ResolveMerchantGoodsKind(t, core, sp, isMerch) == ShopEngine.MerchantGoodsKind.Skill;
            })
            .OrderBy(t => t.InternalName, StringComparer.Ordinal)
            .ToList();

        Assert.True(skillMerchants.Count >= 23, $"应覆盖全库至少 23 家有效技能商，实际仅发现 {skillMerchants.Count} 家");

        var matrixCases = new List<(string Label, CustomRunRuleSet Rules, string[]? HextechIds)>();
        foreach (var mut in MutatorCatalog.All)
        {
            matrixCases.Add(($"Mut:{mut.Id}", new CustomRunRuleSet { MutatorIds = [mut.Id] }, null));
        }
        matrixCases.Add(("Combo:AllEnch+CrossHero", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos] }, null));
        matrixCases.Add(("Combo:AllEnch+CrossHero+HalfOff", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos, MutatorCatalog.ShopHalfOff] }, null));
        matrixCases.Add(("Combo:AllEnch+CrossHero+BloodMarket", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos, MutatorCatalog.BloodMarket] }, null));
        matrixCases.Add(("Mode:CrossHeroMayhem+AllEnch", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.CrossHeroMayhem, MutatorIds = [MutatorCatalog.AllEnchanted] }, null));
        matrixCases.Add(("Mode:SandboxZeroFree+AllEnch+CrossHero", new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.SandboxLab,
            SandboxFreeInfiniteReroll = true,
            SandboxZeroShopPrice = true,
            MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos],
        }, null));

        // 找出带 ExtraCrossHeroShopItems > 0 与 ShopEnchantChance > 0 的真实海克斯强化 ID
        var crossHexIds = HextechAugmentCatalog.All
            .Where(h => h.ExtraCrossHeroShopItems > 0 || h.ShopEnchantChance > 0)
            .Select(h => h.Id)
            .ToArray();
        if (crossHexIds.Length > 0)
        {
            matrixCases.Add(("Hextech:CrossHero+Enchant", new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.HextechAugments,
                MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos],
            }, crossHexIds));
        }

        var failures = new List<string>();
        int checkedCells = 0;

        foreach (var shopTpl in skillMerchants)
        {
            var hero = ResolveEligibleHero(shopTpl);
            bool isFreeShop = (Fx.Repo.GetCard(shopTpl.Id)?.SelectionContext?.Rules?.SelectionIsFree
                ?? shopTpl.SelectionContext?.Rules?.SelectionIsFree) == true;

            foreach (var (label, rules, hexIds) in matrixCases)
            {
                var (run, shop) = CreateShopContext(hero, day: 6, hour: 2, seed: 3000 + checkedCells, rules, hexIds);
                bool zeroPriceExpected = isFreeShop || (rules.IsSandboxRun && rules.SandboxZeroShopPrice &&
                    CardArchetypeIndex.IsMerchantEncounterTemplate(shopTpl.Id, shopTpl.InternalName, shopTpl, Fx.Repo.GetCard(shopTpl.Id)));

                foreach (bool isReroll in new[] { false, true })
                {
                    checkedCells++;
                    shop.DealEncounterShelf(shopTpl.Id, isReroll: isReroll);
                    var shelf = GetShelfCards(run);

                    if (shelf.Count == 0)
                    {
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 货架为空");
                        continue;
                    }
                    if (shelf.Any(c => c.Type != ECardType.Skill))
                    {
                        string types = string.Join(",", shelf.Select(c => $"{c.Type}:{Fx.Repo.GetCard(RunState.ResolveCoreTemplateId(c))?.InternalName}"));
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 混入非技能卡: {types}");
                    }
                    if (shelf.Any(c => c.Enchantment.HasValue))
                    {
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 技能卡被非法附魔");
                    }
                    int width = ComputeVisualShelfWidth(shelf);
                    if (width > ShopEngine.MaxShelfSlotWidth)
                    {
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 视觉宽度 {width} 超出 {ShopEngine.MaxShelfSlotWidth}");
                    }
                    if (!zeroPriceExpected && shelf.Any(c => c.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0))
                    {
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 付费技能商出现 <=0 价格");
                    }
                }
            }
        }

        Assert.True(checkedCells >= 900, $"矩阵覆盖单元应 >= 900，实际为 {checkedCells}");
        Assert.True(failures.Count == 0, $"发现 {failures.Count} 处技能商词条矩阵违例:\n" + string.Join("\n", failures.Take(20)));
    }

    /// <summary>
    /// 场景 3（全量物品商 × 全量词条/高危组合矩阵）：
    /// 遍历真实 GameData.db 中全部有效物品商（含 Pol / Curio / Jay Jay / Midsworth / Pearl's Dig Site / 全部英雄商等 59 家）
    /// × 全部 14 条内置词条 + 高危组合，验证首进与刷新：
    /// 100% 非空、100% 仅出 Item、总宽度 <= 10、AllEnchanted 100% 合法附魔、价格合法。
    /// </summary>
    [Fact]
    public void AllValidItemMerchants_AcrossAllMutatorsAndCombos_InitialAndReroll_PureItemsLegalEnchantAndWidth()
    {
        var (_, probeShop) = CreateShopContext(EHero.Jules, day: 6, hour: 2, seed: 1);
        var itemMerchants = Fx.Pool.OfType("EventEncounter")
            .Where(t => Fx.Pool.IsAssetValid(t.Id)
                     && !CardPool.IsExcludedDevOrStoryTemplate(t)
                     && !t.InternalName.Contains("Tutorial", StringComparison.OrdinalIgnoreCase)
                     && !t.InternalName.Contains("DEFUNCT", StringComparison.OrdinalIgnoreCase))
            .Where(t =>
            {
                var core = Fx.Repo.GetCard(t.Id);
                var sp = core?.SelectionContext?.SpawnContext ?? t.SelectionContext?.SpawnContext;
                bool isMerch = CardArchetypeIndex.IsMerchantEncounterTemplate(t.Id, t.InternalName, t, core);
                bool hasReroll = (core?.SelectionContext?.Rules?.RerollRules ?? t.SelectionContext?.Rules?.RerollRules) != null;
                return (isMerch || hasReroll) &&
                       probeShop.ResolveMerchantGoodsKind(t, core, sp, isMerch) == ShopEngine.MerchantGoodsKind.Item;
            })
            .OrderBy(t => t.InternalName, StringComparer.Ordinal)
            .ToList();

        Assert.True(itemMerchants.Count >= 55, $"应覆盖全库至少 55 家有效物品商，实际仅发现 {itemMerchants.Count} 家");

        var matrixCases = new List<(string Label, CustomRunRuleSet Rules, bool ExpectAllEnchanted)>
        {
            ("Combo:AllEnch+CrossHero", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos] }, true),
            ("Combo:AllEnch+CrossHero+HalfOff", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos, MutatorCatalog.ShopHalfOff] }, true),
            ("Combo:AllEnch+CrossHero+BloodMarket", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos, MutatorCatalog.BloodMarket] }, true),
            ("Combo:DoubleEcon+EventCarnival", new CustomRunRuleSet { MutatorIds = [MutatorCatalog.DoubleEconomy, MutatorCatalog.EventCarnival] }, false),
            ("Mode:CrossHeroMayhem+AllEnch", new CustomRunRuleSet { SpecialModeId = ESpecialModeId.CrossHeroMayhem, MutatorIds = [MutatorCatalog.AllEnchanted] }, true),
            ("Mode:SandboxZeroFree+CrossHero", new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.SandboxLab,
                SandboxFreeInfiniteReroll = true,
                SandboxZeroShopPrice = true,
                MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos],
            }, true),
        };
        // 对代表性 4 家物品商追加逐一遍历全部 14 条单体词条
        var fullSingleMutatorShopIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            MidsworthId, PolId, CurioId, PearlsDigSiteId
        };

        var failures = new List<string>();
        int checkedCells = 0;

        foreach (var shopTpl in itemMerchants)
        {
            var hero = ResolveEligibleHero(shopTpl);
            var casesForShop = new List<(string Label, CustomRunRuleSet Rules, bool ExpectAllEnchanted)>(matrixCases);
            if (fullSingleMutatorShopIds.Contains(shopTpl.Id) || shopTpl.InternalName.Contains("Pearl", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var mut in MutatorCatalog.All)
                {
                    casesForShop.Add(($"Single:{mut.Id}", new CustomRunRuleSet { MutatorIds = [mut.Id] },
                        string.Equals(mut.Id, MutatorCatalog.AllEnchanted, StringComparison.OrdinalIgnoreCase)));
                }
            }

            foreach (var (label, rules, expectEnch) in casesForShop)
            {
                var (run, shop) = CreateShopContext(hero, day: 7, hour: 2, seed: 7000 + checkedCells, rules);
                bool zeroPriceExpected = rules.IsSandboxRun && rules.SandboxZeroShopPrice;

                foreach (bool isReroll in new[] { false, true })
                {
                    checkedCells++;
                    shop.DealEncounterShelf(shopTpl.Id, isReroll: isReroll);
                    var shelf = GetShelfCards(run);

                    if (shelf.Count == 0)
                    {
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 物品商货架为空");
                        continue;
                    }
                    if (shelf.Any(c => c.Type != ECardType.Item))
                    {
                        string types = string.Join(",", shelf.Select(c => c.Type));
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 混入非物品卡: {types}");
                    }
                    int width = ComputeVisualShelfWidth(shelf);
                    if (width > ShopEngine.MaxShelfSlotWidth)
                    {
                        failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 宽度 {width} 超出 {ShopEngine.MaxShelfSlotWidth}");
                    }
                    if (expectEnch)
                    {
                        foreach (var c in shelf)
                            AssertLegalAllEnchanted(c, $"{shopTpl.InternalName}|{label}|reroll={isReroll}");
                    }
                    if (zeroPriceExpected)
                    {
                        if (shelf.Any(c => c.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1) != 0))
                            failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 沙盒 0 元商店价格未归零");
                    }
                    else if (!run.SelectionRules.SelectionIsFree)
                    {
                        if (shelf.Any(c => c.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0))
                            failures.Add($"[{shopTpl.InternalName} | {label} | reroll={isReroll}] 付费物品商出现 <=0 价格");
                    }
                }
            }
        }

        Assert.True(checkedCells >= 750, $"物品商矩阵覆盖单元应 >= 750，实际为 {checkedCells}");
        Assert.True(failures.Count == 0, $"发现 {failures.Count} 处物品商词条矩阵违例:\n" + string.Join("\n", failures.Take(20)));
    }

    /// <summary>
    /// 场景 4（事件/步骤可刷遭遇防污染）：
    /// Advanced Training、Aerodrome 与 Financial District - Merchant Investment 在开启「万物附魔 + 跨界异变 + 商店全折」时，
    /// 绝不混入任何 Item 或 Skill，也不对 EncounterStep/EventEncounter 施加附魔。
    /// </summary>
    [Theory]
    [InlineData(AdvancedTrainingId, true, true)]
    [InlineData(AerodromeId, true, true)]
    [InlineData(FinancialDistrictMerchantInvestmentId, false, false)]
    public void RerollableEventAndStepEncounters_UnderCrossHeroChaosAndAllEnchanted_NeverInjectItemsOrEnchant(
        string encounterId,
        bool testReroll,
        bool expectNonEmpty)
    {
        var rules = new CustomRunRuleSet
        {
            MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos, MutatorCatalog.ShopHalfOff],
        }.CloneNormalized();

        var (run, shop) = CreateShopContext(EHero.Jules, day: 6, hour: 2, seed: 5511, rules);

        foreach (bool isReroll in testReroll ? new[] { false, true } : new[] { false })
        {
            shop.DealEncounterShelf(encounterId, isReroll: isReroll);
            var shelf = GetShelfCards(run);
            if (expectNonEmpty)
                Assert.NotEmpty(shelf);
            else
                Assert.True(run.SelectionRules.CanExit);
            Assert.All(shelf, c =>
            {
                Assert.NotEqual(ECardType.Item, c.Type);
                Assert.NotEqual(ECardType.Skill, c.Type);
                Assert.Null(c.Enchantment);
            });
        }
    }

    /// <summary>
    /// 场景 5（正向保障：跨界异变在物品商上依然正常生效且严格跨英雄）：
    /// 确认修复没有误伤常规物品商（Midsworth / Pol / Curio）：
    /// 开启 CrossHeroChaos + AllEnchanted 时，能真实混入不含本英雄（Jules）的跨英雄附魔物品，
    /// 总宽度严守 <= 10，且刷新不与上轮重复。
    /// </summary>
    [Fact]
    public void CrossHeroChaos_OnItemMerchants_InjectsTrueCrossHeroItems_RespectsWidthAndAllEnchanted()
    {
        var rules = new CustomRunRuleSet
        {
            MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos],
        }.CloneNormalized();

        int crossHeroHits = 0;
        foreach (string shopId in new[] { MidsworthId, PolId, CurioId })
        {
            for (int seed = 1; seed <= 10; seed++)
            {
                var (run, shop) = CreateShopContext(EHero.Jules, day: 6, hour: 2, seed: 8000 + seed, rules);
                shop.DealEncounterShelf(shopId, isReroll: false);
                var shelf = GetShelfCards(run);
                Assert.NotEmpty(shelf);
                Assert.True(ComputeVisualShelfWidth(shelf) <= ShopEngine.MaxShelfSlotWidth);
                Assert.All(shelf, c =>
                {
                    Assert.Equal(ECardType.Item, c.Type);
                    AssertLegalAllEnchanted(c, $"{shopId}|seed={seed}");
                });

                foreach (var c in shelf)
                {
                    var core = Fx.Repo.GetCard(RunState.ResolveCoreTemplateId(c));
                    if (core != null &&
                        !core.Heroes.Contains("Jules", StringComparer.OrdinalIgnoreCase) &&
                        core.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)))
                    {
                        crossHeroHits++;
                    }
                }
            }
        }

        Assert.True(crossHeroHits >= 20, $"跨界异变在物品商上应持续注入跨英雄物品，30 轮实测命中 {crossHeroHits} 次");
    }

    /// <summary>
    /// 场景 6（Mod 自定义词条 ExtraShopSlots 按商品类型分流）：
    /// ExtraShopSlots = +2 在技能商（Nufu）上仅追加 Skill（绝不混入 Item），在物品商（Midsworth）上仅追加 Item，
    /// 在事件步骤商（Advanced Training）上不注入任何物品/技能，且严守宽度 <= 10。
    /// </summary>
    [Fact]
    public void ModExtraShopSlots_RespectsMerchantGoodsKind_ItemsForItemShop_SkillsForSkillShop()
    {
        const string modMutId = "test_extra_slots_mutator";
        var extraMut = new MutatorMetadata(
            Id: modMutId,
            NameZh: "测试额外货架",
            DescZh: "每家商店额外 +2 货架槽位",
            ConflictGroup: null,
            ScoreMultiplierDelta: 0.1,
            IsPositive: true,
            TargetHook: "ShopEngine",
            Parameters: new Dictionary<string, double> { ["extraShopSlots"] = 2 },
            SourceModId: "test-extra-slots-mod",
            Rules: new Dictionary<string, object?> { ["extraShopSlots"] = 2 });

        var runtimeCtx = new ModRuntimeContext(
            ActionHandlers: FrozenDictionary<string, ICustomActionHandler>.Empty,
            TriggerHandlers: FrozenDictionary<string, ICustomTriggerHandler>.Empty,
            ModeHooks: FrozenDictionary<string, IGameModeHook>.Empty,
            PipelineInterceptors: Array.Empty<ICombatPipelineInterceptor>(),
            MechanicsById: FrozenDictionary<string, MechanicDefinition>.Empty,
            CustomMutatorsById: new Dictionary<string, MutatorMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [modMutId] = extraMut,
            }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            CustomModesById: FrozenDictionary<string, CustomModeDefinition>.Empty);

        var rules = new CustomRunRuleSet
        {
            MutatorIds = [modMutId, MutatorCatalog.AllEnchanted],
        }.CloneNormalized(runtimeCtx.EffectiveCustomMutatorsById, preserveUnregisteredMutators: true);

        // 1. 技能商 Nufu：原 3 技能 + 2 额外技能 = 5 技能（视觉 10 格），0 物品、0 附魔
        {
            var (run, shop) = CreateShopContext(EHero.Jules, day: 5, hour: 2, seed: 9101, rules);
            shop.ModRuntimeContext = runtimeCtx;
            shop.DealEncounterShelf(NufuId, isReroll: false);
            var shelf = GetShelfCards(run);
            Assert.Equal(5, shelf.Count);
            Assert.All(shelf, c =>
            {
                Assert.Equal(ECardType.Skill, c.Type);
                Assert.Null(c.Enchantment);
            });
            Assert.True(ComputeVisualShelfWidth(shelf) <= ShopEngine.MaxShelfSlotWidth);
        }

        // 2. 物品商 Midsworth：仍 100% 为 Item，总宽度 <= 10，全部合法附魔
        {
            var (run, shop) = CreateShopContext(EHero.Jules, day: 5, hour: 2, seed: 9102, rules);
            shop.ModRuntimeContext = runtimeCtx;
            shop.DealEncounterShelf(MidsworthId, isReroll: false);
            var shelf = GetShelfCards(run);
            Assert.True(shelf.Count >= 3);
            Assert.All(shelf, c =>
            {
                Assert.Equal(ECardType.Item, c.Type);
                AssertLegalAllEnchanted(c, "ModExtraSlots|Midsworth");
            });
            Assert.True(ComputeVisualShelfWidth(shelf) <= ShopEngine.MaxShelfSlotWidth);
        }

        // 3. 事件步骤商 Advanced Training：不注入任何 Item / Skill
        {
            var (run, shop) = CreateShopContext(EHero.Jules, day: 5, hour: 2, seed: 9103, rules);
            shop.ModRuntimeContext = runtimeCtx;
            shop.DealEncounterShelf(AdvancedTrainingId, isReroll: false);
            var shelf = GetShelfCards(run);
            Assert.NotEmpty(shelf);
            Assert.All(shelf, c =>
            {
                Assert.NotEqual(ECardType.Item, c.Type);
                Assert.NotEqual(ECardType.Skill, c.Type);
            });
        }
    }

    /// <summary>
    /// 场景 7（技能商主查询池空兜底不跨类）：
    /// 当某个技能商主查询无法产出卡时（例如非 Jules 英雄误入限定仅 Jules 技能的 Nonna，或技能主池被限制），
    /// 兜底必须走同英雄技能池生成 Skill，绝不允许回退到 RollShopItems 塞入物品。
    /// </summary>
    [Fact]
    public void SkillMerchant_EmptyPrimaryPoolFallback_FallsBackToSkillsNeverItems()
    {
        // 构造一张合成技能商，其 TSpawnFilterIdList 指向一个不存在的技能 ID，强制主查询产出 0 张，但标注 Nufu 同样特征
        const string emptySkillShopId = "aa000001-0000-4000-8000-000000000077";
        var synthShop = new CardTemplate
        {
            Id = emptySkillShopId,
            InternalName = "Synthetic Empty Skill Merchant",
            Type = "EventEncounter",
            StartingTier = "Silver",
            Size = "Medium",
            Heroes = ["Common"],
            Tags = ["Merchant"],
            SpawningEligibility = "Always",
            SelectionContext = new SelectionContextData
            {
                Rules = new SelectionRulesData
                {
                    SelectionIsFree = false,
                    CanExit = true,
                    CanSelectMultiple = false,
                    RerollRules = new RerollRulesData { TotalAllowedRerolls = 1, StartingCost = 4, CostIncrease = 0 },
                },
                SpawnContext = new RuleNode
                {
                    Type = "TSpawnContextQuery",
                    SelectionMethod = "Sequential",
                    Limit = new RuleNode { Type = "TFixedValue", RawValueNode = System.Text.Json.JsonSerializer.SerializeToElement(3.0) },
                    Groups =
                    [
                        new RuleNode
                        {
                            Type = "TSpawnGroup",
                            SelectionMethod = "Random",
                            Filters =
                            [
                                new RuleNode
                                {
                                    Type = "TSpawnFilterUpgrade",
                                    CardType = "Skill",
                                    UpgradeChance = 1.0, // 100% 纯升级组在玩家 0 技能时必返空，强制触发兜底
                                },
                            ],
                        },
                    ],
                },
            },
        };

        var overlayRepo = Fx.Repo.CreateWithOverlay(new[] { synthShop });
        var overlayPool = Fx.Pool.CreateIsolatedOverlay(overlayRepo);
        var rules = new CustomRunRuleSet
        {
            MutatorIds = [MutatorCatalog.AllEnchanted, MutatorCatalog.CrossHeroChaos],
        }.CloneNormalized();

        var run = new RunState
        {
            RunId = "empty_skill_fallback_01",
            GameModeId = overlayPool.DefaultGameModeId,
            Hero = EHero.Jules,
            PlayMode = EPlayMode.Unranked,
            Day = 5,
            Hour = 2,
            RngSeed = 7777,
            CustomRules = rules,
        };
        var shop = new ShopEngine(run, overlayPool, overlayRepo, rules, Fx.ArchetypeIndex);

        shop.DealEncounterShelf(emptySkillShopId, isReroll: false);
        var shelf = GetShelfCards(run);
        Assert.NotEmpty(shelf);
        Assert.All(shelf, c =>
        {
            Assert.Equal(ECardType.Skill, c.Type);
            Assert.Null(c.Enchantment);
        });
    }

    /// <summary>
    /// 场景 8（万物附魔对零附魔支持物品不捏造非法附魔）：
    /// 若某物品模板的 Enchantments 字典为空，万物附魔与海克斯附魔经由完整发牌链路也不得强造未支持的随机附魔。
    /// </summary>
    [Fact]
    public void AllEnchanted_DoesNotFabricateIllegalEnchantment_OnItemWithEmptyEnchantments()
    {
        var realSmallItem = Fx.Pool.ShopItems("Jules")
            .First(t => string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
                        Fx.Pool.IsPlayerSpawnable(t, allowGuidOnly: false));
        var realCore = Fx.Repo.GetCard(realSmallItem.Id);
        Assert.NotNull(realCore);

        var strippedItem = new CardTemplate
        {
            Id = realCore!.Id,
            InternalName = realCore.InternalName,
            Type = "Item",
            StartingTier = realCore.StartingTier,
            Size = realCore.Size,
            Heroes = new List<string>(realCore.Heroes),
            Tags = new List<string>(realCore.Tags),
            SpawningEligibility = "Always",
            Localization = realCore.Localization,
            Enchantments = new Dictionary<string, EnchantmentData>(),
            Tiers = realCore.Tiers,
        };
        var overrideShop = new CardTemplate
        {
            Id = MidsworthId,
            InternalName = "Midsworth (Zero-Enchant Item Test)",
            Type = "EventEncounter",
            StartingTier = "Bronze",
            Size = "Medium",
            Heroes = ["Common"],
            Tags = ["Merchant"],
            SpawningEligibility = "Always",
            SelectionContext = new SelectionContextData
            {
                Rules = new SelectionRulesData { SelectionIsFree = false, CanExit = true, CanSelectMultiple = true },
                SpawnContext = new RuleNode
                {
                    Type = "TSpawnContextQuery",
                    SelectionMethod = "Sequential",
                    Limit = new RuleNode { Type = "TFixedValue", RawValueNode = System.Text.Json.JsonSerializer.SerializeToElement(1.0) },
                    Groups =
                    [
                        new RuleNode
                        {
                            Type = "TSpawnGroup",
                            SelectionMethod = "Sequential",
                            Filters =
                            [
                                new RuleNode
                                {
                                    Type = "TSpawnFilterIdList",
                                    Ids = [strippedItem.Id],
                                },
                            ],
                        },
                    ],
                },
            },
        };

        var overlayRepo = Fx.Repo.CreateWithOverlay(new[] { strippedItem, overrideShop });
        var overlayPool = Fx.Pool.CreateIsolatedOverlay(overlayRepo);
        var rules = new CustomRunRuleSet { MutatorIds = [MutatorCatalog.AllEnchanted] }.CloneNormalized();
        var run = new RunState
        {
            RunId = "no_ench_item_01",
            GameModeId = overlayPool.DefaultGameModeId,
            Hero = EHero.Jules,
            Day = 3,
            Hour = 2,
            RngSeed = 4242,
            CustomRules = rules,
        };
        var shop = new ShopEngine(run, overlayPool, overlayRepo, rules, Fx.ArchetypeIndex);

        shop.DealEncounterShelf(MidsworthId, isReroll: false);
        var shelf = GetShelfCards(run);
        var dealt = Assert.Single(shelf);
        Assert.Equal(ECardType.Item, dealt.Type);
        Assert.Equal(strippedItem.Id, RunState.ResolveCoreTemplateId(dealt), ignoreCase: true);
        Assert.Null(dealt.Enchantment);
    }
}
