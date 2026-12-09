using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// #104 / #105 统一 Custom_* 计数器调度与重置次序回归测试：
/// 1. Pygmalien Bootstraps（9c97827a）金/钻阶跨 50 金币升级手牌/背包低阶物品并精准保留余数；
/// 2. Shield Bash / Flurry of Blows / Alacrity 等 28 个战斗技能精确每第 N 次触发（消除退化为 N+1 次）；
/// 3. 全库 28 战斗技能 + Bootstraps + 164 限次器 + Reset-Before-Roll 分类器全量精确核验；
/// 4. Assembly Line / Lucky Clover（Reset-Before-Roll）、Hard Shell / Rigged / Healthy Jolt（限次器）、
///    Business Card / Spider Fern / Bubble Gum（非零 Equal 与局外计数）反回归测试。
/// </summary>
public sealed class CounterAndBootstrapsRegressionTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private const string BootstrapsId = "9c97827a-f6c3-4abd-b7c1-bc1b37cc82f0";
    private const string ShieldBashId = "6e95c90d-e4b4-42c3-b5e9-3c390d762c92";
    private const string FlurryOfBlowsId = "304d505a-d914-4264-9142-b6efb7aca1ff";
    private const string AlacrityId = "a9e56561-95d9-46c4-83e3-499e6b159013";
    private const string AssemblyLineId = "85a8c6f1-b74e-49f3-817b-680112b69ac0";
    private const string LuckyCloverId = "bf232612-7129-43ec-9a1d-bcd83509a9fb";
    private const string HardShellId = "050ff26a-59ec-4666-89b0-b0630a75149a";
    private const string RiggedId = "51cec489-1988-48ff-95af-0235b374803e";
    private const string HealthyJoltId = "721fa7ca-3451-4bbd-ac17-ffcff4a31ac6";
    private const string BusinessCardId = "b553bdf2-bde8-408b-9e78-336eab394546";
    private const string SpiderFernId = "a11bf085-c976-4721-a438-76a0fb36f4a8";
    private const string BubbleGumId = "6b1a6c54-74dc-45b2-bc99-2f15395c1204";
    private const string DandelionCarriageId = "5aaed776-0eb9-4aa6-846e-1340d87c5903";
    private const string MementoMoriId = "34618f7b-f262-4d49-b395-de92bef0508c";
    private const string SalvageYardId = "a79a4688-5241-4932-8941-2765b41251c4";

    private static readonly string[] All28CombatSkillPrefixes =
    [
        "1252064a", "1df8d85a", "1e63e9bd", "241d554b", "304d505a", "3728b5fe", "3b4c3700",
        "4fda14aa", "549263e2", "571b3909", "5ead4ca0", "688b7f67", "6e95c90d", "76ae19fd",
        "8c16e6c8", "9462e4ab", "a3373cea", "a9e56561", "b5160cb5", "cd6ac6ef", "cec071e8",
        "d52f6759", "d56a6e90", "d57908b0", "d6251362", "dbd50f7c", "dec273b3", "e41f6a66"
    ];

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static PlayerState CreatePlayer(string id, string name, string hero, int hp, int gold = 0, int income = 0)
        => new(id, name, hero, hp, gold, income, 10);

    private static CardTemplate CreateSyntheticItem(
        string id,
        string name,
        Dictionary<string, double> attrs,
        Dictionary<string, AbilityDefinition> abilities,
        List<string>? tags = null)
    {
        return new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = tags ?? new List<string>(),
            Attributes = attrs,
            Abilities = abilities,
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(attrs),
                    AbilityIds = abilities.Keys.ToList()
                }
            }
        };
    }

    private static CardTemplate FindUpgradableItem(GameDataRepository repo, CardTier startTier)
    {
        string startName = startTier.ToString();
        string nextName = (startTier + 1).ToString();
        return repo.AlwaysSpawnableItems.First(c =>
            c.Id != BootstrapsId
            && c.CardSize == CardSize.Small
            && c.Tiers != null
            && c.Tiers.ContainsKey(startName)
            && c.Tiers.ContainsKey(nextName));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 1. Bootstraps Gold：跨 50 金币升级手牌低阶物品 + 精准余 5 + 二次满 50 再升
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Bootstraps_Gold_Crosses50Gold_UpgradesHandItem_PreservesRemainder_AndRepeats()
    {
        var repo = Repo.Value;
        var bootsTpl = repo.GetCard(BootstrapsId)!;
        var targetTpl = FindUpgradableItem(repo, CardTier.Bronze);

        var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 100, income: 5);
        var boots = new CardInstance(bootsTpl, CardTier.Gold, instanceId: "boots_gold");
        var target = new CardInstance(targetTpl, CardTier.Bronze, instanceId: "target_item");
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(boots));
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(target));

        // 第 1 次花 45 金币（未满 50）：只累计数不升级
        p.Gold = 55;
        var r1 = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 100, 55, repo, new Random(7));
        Assert.Empty(r1.UpgradedCards);
        Assert.Equal(CardTier.Bronze, target.Tier);
        Assert.Equal(45, boots.GetAttribute("Custom_1"));

        // 第 2 次花 10 金币（累计 55 >= 50）：升级 Bronze->Silver 且 Custom_1 精准余 5
        p.Gold = 45;
        var r2 = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 55, 45, repo, new Random(7));
        Assert.Contains(target, r2.UpgradedCards);
        Assert.Equal(CardTier.Silver, target.Tier);
        Assert.Equal(5, boots.GetAttribute("Custom_1"));
        Assert.Equal(CardTier.Gold, boots.Tier);

        // 第 3 次花 10 金币（累计 15 < 50）：不升级
        p.Gold = 35;
        var r3 = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 45, 35, repo, new Random(7));
        Assert.Empty(r3.UpgradedCards);
        Assert.Equal(CardTier.Silver, target.Tier);
        Assert.Equal(15, boots.GetAttribute("Custom_1"));

        // 第 4 次花 35 金币（累计 50 >= 50）：再升 Silver->Gold 且 Custom_1 归 0
        p.Gold = 0;
        var r4 = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 35, 0, repo, new Random(7));
        Assert.Contains(target, r4.UpgradedCards);
        Assert.Equal(CardTier.Gold, target.Tier);
        Assert.Equal(0, boots.GetAttribute("Custom_1"));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 2. Bootstraps Diamond 在背包（Stash）：跨 50 金币升级 Stash 金阶卡至钻石阶
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Bootstraps_Diamond_InStash_Crosses50Gold_UpgradesGoldItemInStashToDiamond()
    {
        var repo = Repo.Value;
        var bootsTpl = repo.GetCard(BootstrapsId)!;
        var targetTpl = FindUpgradableItem(repo, CardTier.Gold);

        var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 100, income: 5);
        var boots = new CardInstance(bootsTpl, CardTier.Diamond, instanceId: "boots_diamond");
        var stashGoldItem = new CardInstance(targetTpl, CardTier.Gold, instanceId: "stash_gold");
        Assert.True(p.Stash.TryPlaceAtFirstContiguousEmptySlot(boots));
        Assert.True(p.Stash.TryPlaceAtFirstContiguousEmptySlot(stashGoldItem));

        p.Gold = 48;
        var res = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 100, 48, repo, new Random(11));

        Assert.Contains(stashGoldItem, res.UpgradedCards);
        Assert.Equal(CardTier.Diamond, stashGoldItem.Tier);
        Assert.Equal(CardTier.Diamond, boots.Tier);
        Assert.Equal(2, boots.GetAttribute("Custom_1"));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 2b. Bootstraps Bug 2：单次消费跨越多个 50 金阈值（45+60=105 / 单次 120）同帧连升 2 件并精准留余
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Bootstraps_Gold_SingleSpendCrossingMultipleThresholds_45Plus60_UpgradesTwiceAndLeavesRemainder5()
    {
        var repo = Repo.Value;
        var bootsTpl = repo.GetCard(BootstrapsId)!;
        var silverItems = repo.AlwaysSpawnableItems
            .Where(c => c.Id != BootstrapsId
                && c.CardSize == CardSize.Small
                && c.Tiers != null
                && c.Tiers.ContainsKey("Silver")
                && c.Tiers.ContainsKey("Gold"))
            .Take(2)
            .ToList();
        Assert.Equal(2, silverItems.Count);

        var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 200, income: 5);
        var boots = new CardInstance(bootsTpl, CardTier.Gold, instanceId: "boots_carry_105");
        var itemA = new CardInstance(silverItems[0], CardTier.Silver, instanceId: "silver_a");
        var itemB = new CardInstance(silverItems[1], CardTier.Silver, instanceId: "silver_b");
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(boots));
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(itemA));
        Assert.True(p.Stash.TryPlaceAtFirstContiguousEmptySlot(itemB));

        // 第 1 次花 45 金：Custom_1 = 45，未满 50 不升阶
        p.Gold = 155;
        var r1 = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 200, 155, repo, new Random(19));
        Assert.Empty(r1.UpgradedCards);
        Assert.Equal(45, boots.GetAttribute("Custom_1"));

        // 第 2 次单次花 60 金（累计 45 + 60 = 105，跨越 2 个 50 金阈值）：同帧连升 2 件银卡为金卡，余数精准为 5！
        p.Gold = 95;
        var r2 = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 155, 95, repo, new Random(19));
        Assert.Equal(CardTier.Gold, itemA.Tier);
        Assert.Equal(CardTier.Gold, itemB.Tier);
        Assert.Contains(itemA, r2.UpgradedCards);
        Assert.Contains(itemB, r2.UpgradedCards);
        Assert.Equal(5, boots.GetAttribute("Custom_1"));
    }

    [Fact]
    public void Bootstraps_Gold_SingleSpend120_UpgradesTwoItemsInSingleEventAndLeavesRemainder20()
    {
        var repo = Repo.Value;
        var bootsTpl = repo.GetCard(BootstrapsId)!;
        var silverItems = repo.AlwaysSpawnableItems
            .Where(c => c.Id != BootstrapsId
                && c.CardSize == CardSize.Small
                && c.Tiers != null
                && c.Tiers.ContainsKey("Silver")
                && c.Tiers.ContainsKey("Gold"))
            .Take(2)
            .ToList();
        Assert.Equal(2, silverItems.Count);

        var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 200, income: 5);
        var boots = new CardInstance(bootsTpl, CardTier.Gold, instanceId: "boots_carry_120");
        var itemA = new CardInstance(silverItems[0], CardTier.Silver, instanceId: "silver_120_a");
        var itemB = new CardInstance(silverItems[1], CardTier.Silver, instanceId: "silver_120_b");
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(boots));
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(itemA));
        Assert.True(p.Stash.TryPlaceAtFirstContiguousEmptySlot(itemB));

        // 单次消费 120 金：跨 2 档 50 金，同帧升 2 件银卡至金卡且精准余 20
        p.Gold = 80;
        var res = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 200, 80, repo, new Random(23));
        Assert.Equal(CardTier.Gold, itemA.Tier);
        Assert.Equal(CardTier.Gold, itemB.Tier);
        Assert.Contains(itemA, res.UpgradedCards);
        Assert.Contains(itemB, res.UpgradedCards);
        Assert.Equal(20, boots.GetAttribute("Custom_1"));
    }

    [Fact]
    public void Bootstraps_Gold_SingleSpend120_NoEligibleLowerTierTargets_ConvergesSafelyWithoutInfiniteLoop()
    {
        var repo = Repo.Value;
        var bootsTpl = repo.GetCard(BootstrapsId)!;
        var goldOnlyTarget = repo.AlwaysSpawnableItems.First(c =>
            c.Id != BootstrapsId
            && c.CardSize == CardSize.Small
            && c.Tiers != null
            && c.Tiers.ContainsKey("Gold")
            && c.Tiers.ContainsKey("Diamond"));

        var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 400, income: 5);
        var boots = new CardInstance(bootsTpl, CardTier.Gold, instanceId: "boots_no_target");
        // 仅放一件同为 Gold 阶的物品（对 Gold 阶 Bootstraps 无可升低阶目标）
        var alreadyGold = new CardInstance(goldOnlyTarget, CardTier.Gold, instanceId: "already_gold");
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(boots));
        Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(alreadyGold));

        p.Gold = 280;
        var res = OutOfCombatController.OnPlayerAttributeChanged(p, "Gold", 400, 280, repo, new Random(29));
        Assert.Empty(res.UpgradedCards);
        Assert.Equal(CardTier.Gold, alreadyGold.Tier);
        Assert.Equal(20, boots.GetAttribute("Custom_1"));
    }

    [Fact]
    public void AntiRegression_TourSchedule_And_TreasureMap_ResetToZeroInSinglePass()
    {
        var repo = Repo.Value;
        const string tourScheduleId = "b4e92058-e5e7-4490-8fd8-2a7a18976359";
        const string treasureMapId = "d54ad2ca-0c6b-4ea6-b38d-1f4cc6c12d84";

        foreach (var candidateId in new[] { tourScheduleId, treasureMapId })
        {
            var tpl = repo.CardsById.Values.FirstOrDefault(c =>
                c.Id.StartsWith(candidateId[..8], StringComparison.OrdinalIgnoreCase));
            if (tpl == null) continue;

            var tier = Enum.Parse<CardTier>(tpl.StartingTier ?? "Silver", ignoreCase: true);
            var card = new CardInstance(tpl, tier, instanceId: "ctrl_" + candidateId[..8]);
            var resetAb = card.ActiveAbilities.FirstOrDefault(a =>
                SelfCounterAbilityClassifier.Classify(card, a, "TTriggerOnFightEnded", isCombat: false)
                == SelfCounterAbilityKind.ConditionalPostReset);
            Assert.NotNull(resetAb);

            var p = CreatePlayer("p1", "P1", HeroNames.Vanessa, 500, gold: 20, income: 5);
            Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(card));
            // 预置超出阈值的计数，确认单次战斗结束清零归 0 且只触发 1 次重置
            card.PermanentAdd["Custom_2"] = 10;
            var batch = OutOfCombatController.OnFightEnded(p, "PVP", "Win", repo, new Random(31));
            Assert.Equal(0, card.GetAttribute("Custom_2"));
            int resetCount = batch.TriggeredAbilityLogs.Count(l => l.Contains($":{resetAb!.Id}:TTriggerOnFightEnded", StringComparison.Ordinal));
            Assert.Equal(1, resetCount);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 3. Shield Bash（Gold，每 5 次护盾充能）：精确第 5 次与第 10 次触发（非第 6/12 次）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ShieldBash_Gold_TriggersOnExact5thAnd10thShield_Not6th()
    {
        var repo = Repo.Value;
        var shieldBashTpl = repo.GetCard(ShieldBashId)!;

        var p1 = CreatePlayer("p1", "P1", HeroNames.Pygmalien, 50000);
        var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 50000);

        var shieldBash = new CardInstance(shieldBashTpl, CardTier.Gold, instanceId: "skill_shield_bash");
        int threshold = (int)Math.Round(shieldBash.GetAttribute("Custom_1"));
        Assert.Equal(5, threshold);
        p1.Skills.Add(shieldBash);

        // 己方 2000ms 护盾道具：只施盾不打伤害，确保能稳定累计 12+ 次护盾
        var shieldGen = new CardInstance(CreateSyntheticItem(
            "syn_shield_gen", "Synthetic Shield",
            new() { ["CooldownMax"] = 2000, ["ShieldApplyAmount"] = 10 },
            new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                }
            }), CardTier.Bronze, instanceId: "p1_shield_gen");
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(shieldGen));

        // Shield Bash 的充能目标筛选要求 SelfHand 中的 Weapon（CooldownMax > 0）
        var dummyWeapon = new CardInstance(CreateSyntheticItem(
            "syn_sb_weapon", "Target Weapon",
            new() { ["CooldownMax"] = 20000, ["DamageAmount"] = 1 },
            new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            },
            tags: new List<string> { "Weapon" }), CardTier.Bronze, instanceId: "p1_target_weapon");
        Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(dummyWeapon));

        // 敌方 26000ms 一击必杀，确保在完成 10+ 次护盾后于沙暴前干净结束
        var finisher = new CardInstance(CreateSyntheticItem(
            "syn_finisher", "Finisher",
            new() { ["CooldownMax"] = 26000, ["DamageAmount"] = 200000 },
            new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Priority = "Medium",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            }), CardTier.Bronze, instanceId: "p2_finisher");
        Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(finisher));

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 101, recordTimeline: false, recordEvents: true);

        var charges = result.Events
            .Select((ev, idx) => (ev, idx))
            .Where(x => x.ev.Type == CombatEventType.ChargeApplied && x.ev.SourceCardInstanceId == "skill_shield_bash")
            .ToList();

        Assert.True(charges.Count >= 2, $"Shield Bash 应在 26s 内至少触发 2 次（第 5/10 次护盾），实际触发 {charges.Count} 次");

        int shieldsBefore1stCharge = result.Events
            .Take(charges[0].idx)
            .Count(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "p1_shield_gen");
        int shieldsBefore2ndCharge = result.Events
            .Take(charges[1].idx)
            .Count(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "p1_shield_gen");

        // 修复前为 6 与 12，修复后必须精确为 5 与 10！
        Assert.Equal(threshold, shieldsBefore1stCharge);
        Assert.Equal(threshold * 2, shieldsBefore2ndCharge);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 4. Flurry of Blows 与 Alacrity：精确第 N 次与第 2N 次触发（非 N+1）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void FlurryOfBlows_And_Alacrity_TriggerOnExactNth_NotNPlus1()
    {
        var repo = Repo.Value;

        // (A) Flurry of Blows：己方使用武器每 N 次充能 1 把武器
        {
            var flurryTpl = repo.GetCard(FlurryOfBlowsId)!;
            var p1 = CreatePlayer("p1", "P1", HeroNames.Vanessa, 50000);
            var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 50000);

            var flurry = new CardInstance(flurryTpl, CardTier.Gold, instanceId: "skill_flurry");
            int threshold = (int)Math.Round(flurry.GetAttribute("Custom_1"));
            Assert.True(threshold >= 2);
            p1.Skills.Add(flurry);

            var weapon = new CardInstance(CreateSyntheticItem(
                "syn_weapon", "Synthetic Weapon",
                new() { ["CooldownMax"] = 2000, ["DamageAmount"] = 1 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                },
                tags: new List<string> { "Weapon" }), CardTier.Bronze, instanceId: "p1_weapon");
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(weapon));

            var finisher = new CardInstance(CreateSyntheticItem(
                "syn_finisher_f", "Finisher",
                new() { ["CooldownMax"] = 26000, ["DamageAmount"] = 200000 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p2_finisher");
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(finisher));

            var result = CombatSimulator.Simulate(repo, p1, p2, seed: 202, recordTimeline: false, recordEvents: true);
            var charges = result.Events
                .Select((ev, idx) => (ev, idx))
                .Where(x => x.ev.Type == CombatEventType.ChargeApplied && x.ev.SourceCardInstanceId == "skill_flurry")
                .ToList();

            Assert.True(charges.Count >= 2, $"Flurry of Blows 应至少触发 2 次，实际 {charges.Count} 次");
            int firesBefore1st = result.Events.Take(charges[0].idx).Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "p1_weapon");
            int firesBefore2nd = result.Events.Take(charges[1].idx).Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "p1_weapon");
            Assert.Equal(threshold, firesBefore1st);
            Assert.Equal(threshold * 2, firesBefore2nd);
        }

        // (B) Alacrity：己方暴击每 N 次充能 1 件物品
        {
            var alacrityTpl = repo.GetCard(AlacrityId)!;
            var p1 = CreatePlayer("p1", "P1", HeroNames.Vanessa, 50000);
            var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 50000);

            var alacrity = new CardInstance(alacrityTpl, CardTier.Gold, instanceId: "skill_alacrity");
            int threshold = (int)Math.Round(alacrity.GetAttribute("Custom_1"));
            Assert.True(threshold >= 2);
            p1.Skills.Add(alacrity);

            var critWeapon = new CardInstance(CreateSyntheticItem(
                "syn_crit_weapon", "Synthetic Crit Weapon",
                new() { ["CooldownMax"] = 2000, ["DamageAmount"] = 1, ["CritChance"] = 100 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                },
                tags: new List<string> { "Weapon" }), CardTier.Bronze, instanceId: "p1_crit_weapon");
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(critWeapon));

            var finisher = new CardInstance(CreateSyntheticItem(
                "syn_finisher_a", "Finisher",
                new() { ["CooldownMax"] = 26000, ["DamageAmount"] = 200000 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p2_finisher");
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(finisher));

            var result = CombatSimulator.Simulate(repo, p1, p2, seed: 303, recordTimeline: false, recordEvents: true);
            var charges = result.Events
                .Select((ev, idx) => (ev, idx))
                .Where(x => x.ev.Type == CombatEventType.ChargeApplied && x.ev.SourceCardInstanceId == "skill_alacrity")
                .ToList();

            Assert.True(charges.Count >= 2, $"Alacrity 应至少触发 2 次，实际 {charges.Count} 次");
            int critsBefore1st = result.Events.Take(charges[0].idx).Count(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "p1_crit_weapon" && e.IsCrit);
            int critsBefore2nd = result.Events.Take(charges[1].idx).Count(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "p1_crit_weapon" && e.IsCrit);
            Assert.Equal(threshold, critsBefore1st);
            Assert.Equal(threshold * 2, critsBefore2nd);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 5. 全库静态分类器精确度审计：28 战斗技能 + Bootstraps + 限次器 + Reset-Before-Roll
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void SelfCounterClassifier_ExactClassificationAcrossAll28CombatSkillsAndControlGroups()
    {
        var repo = Repo.Value;

        // (1) 全部 28 个受影响战斗技能：Ab[1]=ThresholdIncrement，Ab[2]=ConditionalPostReset，Ab[0]=None
        int verifiedSkills = 0;
        foreach (string prefix in All28CombatSkillPrefixes)
        {
            var tpl = repo.AllSkills.FirstOrDefault(c => c.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(tpl);
            var tier = Enum.Parse<CardTier>(tpl!.StartingTier ?? "Gold", ignoreCase: true);
            var inst = new CardInstance(tpl, tier);

            var ab0 = inst.ActiveAbilities.First(a => a.Id == "0");
            var ab1 = inst.ActiveAbilities.First(a => a.Id == "1");
            var ab2 = inst.ActiveAbilities.First(a => a.Id == "2");
            string evType = ab1.Trigger!.Type!;

            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(inst, ab0, evType, isCombat: true));
            Assert.Equal(SelfCounterAbilityKind.ThresholdIncrement, SelfCounterAbilityClassifier.Classify(inst, ab1, evType, isCombat: true));
            Assert.Equal(SelfCounterAbilityKind.ConditionalPostReset, SelfCounterAbilityClassifier.Classify(inst, ab2, evType, isCombat: true));
            verifiedSkills++;
        }
        Assert.Equal(28, verifiedSkills);

        // (2) Bootstraps：Ab[0]=ThresholdIncrement，Ab[4]=ConditionalPostReset，Ab[2]=None
        {
            var boots = new CardInstance(repo.GetCard(BootstrapsId)!, CardTier.Gold);
            var ab0 = boots.ActiveAbilities.First(a => a.Id == "0");
            var ab2 = boots.ActiveAbilities.First(a => a.Id == "2");
            var ab4 = boots.ActiveAbilities.First(a => a.Id == "4");
            Assert.Equal(SelfCounterAbilityKind.ThresholdIncrement, SelfCounterAbilityClassifier.Classify(boots, ab0, "TTriggerOnPlayerAttributeChanged", isCombat: false));
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(boots, ab2, "TTriggerOnPlayerAttributeChanged", isCombat: false));
            Assert.Equal(SelfCounterAbilityKind.ConditionalPostReset, SelfCounterAbilityClassifier.Classify(boots, ab4, "TTriggerOnPlayerAttributeChanged", isCombat: false));
        }

        // (3) Reset-Before-Roll 与随机骰点控制组（绝不可被延迟或判为限次器）
        {
            var asm = new CardInstance(repo.GetCard(AssemblyLineId)!, CardTier.Silver);
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(asm, asm.ActiveAbilities.First(a => a.Id == "7"), "TTriggerOnFightEnded", isCombat: false));
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(asm, asm.ActiveAbilities.First(a => a.Id == "8"), "TTriggerOnFightEnded", isCombat: false));

            var clover = new CardInstance(repo.GetCard(LuckyCloverId)!, CardTier.Bronze);
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(clover, clover.ActiveAbilities.First(a => a.Id == "0"), "TTriggerOnEncounterCardsDealt", isCombat: false));
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(clover, clover.ActiveAbilities.First(a => a.Id == "1"), "TTriggerOnEncounterCardsDealt", isCombat: false));

            var salvage = repo.GetCard(SalvageYardId);
            if (salvage != null)
            {
                var sy = new CardInstance(salvage, CardTier.Bronze);
                var resetAb = sy.ActiveAbilities.FirstOrDefault(a => a.Id == "0");
                if (resetAb != null)
                    Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(sy, resetAb, "TTriggerOnCardSold", isCombat: false));
            }
        }

        // (4) 非零 Equal 控制组（绝不可被误判为限次器）：Bubble Gum / Dandelion Carriage / Business Card
        {
            var gum = new CardInstance(repo.GetCard(BubbleGumId)!, CardTier.Bronze);
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(gum, gum.ActiveAbilities.First(a => a.Id == "2"), "TTriggerOnCardFired", isCombat: true));

            var dand = new CardInstance(repo.GetCard(DandelionCarriageId)!, CardTier.Diamond);
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(dand, dand.ActiveAbilities.First(a => a.Id == "2"), "TTriggerOnCardFired", isCombat: true));

            var biz = new CardInstance(repo.GetCard(BusinessCardId)!, CardTier.Silver);
            Assert.Equal(SelfCounterAbilityKind.None, SelfCounterAbilityClassifier.Classify(biz, biz.ActiveAbilities.First(a => a.Id == "1"), "TTriggerOnEncounterSelected", isCombat: false));
        }

        // (5) 限次器控制组（必须全部归类为 LimiterIncrement）：Hard Shell / Memento Mori / Rigged / Healthy Jolt
        {
            var hardShell = new CardInstance(repo.GetCard(HardShellId)!, CardTier.Gold);
            Assert.Equal(SelfCounterAbilityKind.LimiterIncrement, SelfCounterAbilityClassifier.Classify(hardShell, hardShell.ActiveAbilities.First(a => a.Id == "1"), "TTriggerOnPlayerAttributeChanged", isCombat: true));

            var mem = new CardInstance(repo.GetCard(MementoMoriId)!, CardTier.Gold);
            Assert.Equal(SelfCounterAbilityKind.LimiterIncrement, SelfCounterAbilityClassifier.Classify(mem, mem.ActiveAbilities.First(a => a.Id == "5"), "TTriggerOnPlayerDied", isCombat: true));

            var rigged = new CardInstance(repo.GetCard(RiggedId)!, CardTier.Gold);
            Assert.Equal(SelfCounterAbilityKind.LimiterIncrement, SelfCounterAbilityClassifier.Classify(rigged, rigged.ActiveAbilities.First(a => a.Id == "1"), "TTriggerOnItemUsed", isCombat: true));

            var jolt = new CardInstance(repo.GetCard(HealthyJoltId)!, CardTier.Gold);
            Assert.Equal(SelfCounterAbilityKind.LimiterIncrement, SelfCounterAbilityClassifier.Classify(jolt, jolt.ActiveAbilities.First(a => a.Id == "1"), "TTriggerOnCardPerformedOverHeal", isCombat: true));
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 6. 反回归 Reset-Before-Roll：Assembly Line 与 Lucky Clover 仍先清零再骰点
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AntiRegression_ResetBeforeRoll_AssemblyLine_And_LuckyClover_ResetBeforeRolling()
    {
        var repo = Repo.Value;

        // (A) Assembly Line：预置 Custom_0 = 999，战后应先清零再骰 1..6（绝不可变成 1000..1005）
        {
            var asmTpl = repo.GetCard(AssemblyLineId)!;
            var p = CreatePlayer("p1", "Dooley", HeroNames.Dooley, 500, gold: 20, income: 5);
            var leftMediumTpl = repo.AlwaysSpawnableItems.First(c => c.CardSize == CardSize.Medium && c.StartingTier != "Legendary");
            var leftCard = new CardInstance(leftMediumTpl, CardTier.Silver, instanceId: "left_med");
            var asm = new CardInstance(asmTpl, CardTier.Silver, instanceId: "asm_line");
            asm.PermanentAdd["Custom_0"] = 999; // 模拟上一轮遗留脏值

            Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(leftCard));
            Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(asm));

            OutOfCombatController.OnFightEnded(p, "PVP", "Win", repo, new Random(42));
            double rolled = asm.GetAttribute("Custom_0");
            Assert.InRange(rolled, 1, 6);
        }

        // (B) Lucky Clover：预置 Custom_0 = 999，商店发牌时应先乘 0 清零再骰 1..100（绝不可变成 1000..1099）
        {
            var cloverTpl = repo.GetCard(LuckyCloverId)!;
            var excludedMerchants = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1f72700a-fe11-4792-8a47-9e52b9387f29",
                "892de564-d894-4e07-ab21-959e16e8cdf8",
                "c6cffe25-8e94-4a7b-a821-3e3c7093333b",
                "ec81a27c-590c-43a1-a353-804a23b5e5d9"
            };
            var merchantTpl = repo.AllEncounters.First(c => c.Tags.Contains("Merchant") && !excludedMerchants.Contains(c.Id));
            var merchantCard = new CardInstance(merchantTpl, CardTier.Bronze, instanceId: "merchant_enc");

            var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 20, income: 5);
            var clover = new CardInstance(cloverTpl, CardTier.Gold, instanceId: "lucky_clover");
            clover.PermanentAdd["Custom_0"] = 999;
            Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(clover));

            var dealtItem = new CardInstance(FindUpgradableItem(repo, CardTier.Bronze), CardTier.Bronze, instanceId: "shop_card");
            OutOfCombatController.OnEncounterCardsDealt(p, merchantCard, new[] { dealtItem }, repo, new Random(42));

            double rolled = clover.GetAttribute("Custom_0");
            Assert.InRange(rolled, 1, 100);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 7. 反回归限次器控制组：Rigged / Hard Shell / Healthy Jolt 均首次触发、二次拦截
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AntiRegression_CounterLimiters_Rigged_HardShell_HealthyJolt_TriggerOnceOnly()
    {
        var repo = Repo.Value;

        // (A) Rigged：己方物品首次使用施加 Haste，第 2/3 次使用不再触发
        {
            var riggedTpl = repo.GetCard(RiggedId)!;
            var p1 = CreatePlayer("p1", "P1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 5000);
            var rigged = new CardInstance(riggedTpl, CardTier.Gold, instanceId: "skill_rigged");
            p1.Skills.Add(rigged);

            var fastItem = new CardInstance(CreateSyntheticItem(
                "syn_fast", "Fast Item",
                new() { ["CooldownMax"] = 2000, ["ShieldApplyAmount"] = 5 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p1_fast");
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(fastItem));

            var killer = new CardInstance(CreateSyntheticItem(
                "syn_kill", "Kill",
                new() { ["CooldownMax"] = 9000, ["DamageAmount"] = 50000 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p2_kill");
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(killer));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 501, recordTimeline: false, recordEvents: true);
            int fires = res.Events.Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "p1_fast");
            int riggedHastes = res.Events.Count(e => e.Type == CombatEventType.HasteApplied && e.SourceCardInstanceId == "skill_rigged");
            Assert.True(fires >= 3, $"Fast Item 应至少施放 3 次，实际 {fires} 次");
            Assert.Equal(1, riggedHastes);
        }

        // (B) Hard Shell：首次跌破半血获得护盾，后续持续掉血不再触发
        {
            var hardShellTpl = repo.GetCard(HardShellId)!;
            var p1 = CreatePlayer("p1", "P1", HeroNames.Pygmalien, 1000);
            var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 5000);
            var hardShell = new CardInstance(hardShellTpl, CardTier.Gold, instanceId: "skill_hard_shell");
            p1.Skills.Add(hardShell);

            // 每 1000ms 打 300 伤害：第 2 次跌破 500 触发 1 次 Hard Shell，后续第 3/4/5 次不应再触发
            var hitter = new CardInstance(CreateSyntheticItem(
                "syn_hit", "Hitter",
                new() { ["CooldownMax"] = 1000, ["DamageAmount"] = 300 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p2_hitter");
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(hitter));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 502, recordTimeline: false, recordEvents: true);
            int hardShellShields = res.Events.Count(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "skill_hard_shell");
            Assert.Equal(1, hardShellShields);
        }

        // (C) Healthy Jolt：满血首次过量治疗触发 1 次 Haste，后续多次过量治疗不再重入
        {
            var joltTpl = repo.GetCard(HealthyJoltId)!;
            var p1 = CreatePlayer("p1", "P1", HeroNames.Pygmalien, 1000);
            var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 5000);
            var jolt = new CardInstance(joltTpl, CardTier.Gold, instanceId: "skill_jolt");
            p1.Skills.Add(jolt);

            var healer = new CardInstance(CreateSyntheticItem(
                "syn_heal", "Healer",
                new() { ["CooldownMax"] = 1500, ["HealAmount"] = 50 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerHeal","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p1_healer");
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(healer));

            var killer = new CardInstance(CreateSyntheticItem(
                "syn_kill_j", "Kill",
                new() { ["CooldownMax"] = 8000, ["DamageAmount"] = 50000 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p2_kill");
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(killer));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 503, recordTimeline: false, recordEvents: true);
            int healFires = res.Events.Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "p1_healer");
            int joltHastes = res.Events.Count(e => e.Type == CombatEventType.HasteApplied && e.SourceCardInstanceId == "skill_jolt");
            Assert.True(healFires >= 3, $"Healer 应至少满血治疗 3 次，实际 {healFires} 次");
            Assert.Equal(1, joltHastes);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 8. 反回归非零 Equal 与其他局外计数：Business Card / Spider Fern / Bubble Gum
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AntiRegression_BusinessCard_SpiderFern_BubbleGum_RemainIntact()
    {
        var repo = Repo.Value;

        // (A) Business Card（Silver）：访问第 5 次商人时精确升级至 Gold
        {
            var bizTpl = repo.GetCard(BusinessCardId)!;
            var merchantTpl = repo.AllEncounters.First(c => c.Tags.Contains("Merchant"));
            var p = CreatePlayer("p1", "Pyg", HeroNames.Pygmalien, 500, gold: 20, income: 5);
            var biz = new CardInstance(bizTpl, CardTier.Silver, instanceId: "biz_card");
            Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(biz));

            for (int i = 1; i <= 4; i++)
            {
                OutOfCombatController.OnEncounterSelected(p, new CardInstance(merchantTpl), repo, new Random(i));
                Assert.Equal(i, biz.GetAttribute("Custom_1"));
                Assert.Equal(CardTier.Silver, biz.Tier);
            }
            OutOfCombatController.OnEncounterSelected(p, new CardInstance(merchantTpl), repo, new Random(5));
            Assert.Equal(5, biz.GetAttribute("Custom_1"));
            Assert.Equal(CardTier.Gold, biz.Tier);
        }

        // (B) Spider Fern（Silver，Custom_0=2, Custom_2=2）：第 1 胜 Custom_3=2 不重置；第 2 胜 4 > 2 重置归 0
        {
            var fernTpl = repo.GetCard(SpiderFernId)!;
            var p = CreatePlayer("p1", "Mak", HeroNames.Mak, 500, gold: 20, income: 5);
            var fern = new CardInstance(fernTpl, CardTier.Silver, instanceId: "spider_fern");
            Assert.True(p.Hand.TryPlaceAtFirstContiguousEmptySlot(fern));

            OutOfCombatController.OnFightEnded(p, "PVP", "Win", repo, new Random(1));
            Assert.Equal(2, fern.GetAttribute("Custom_3"));

            OutOfCombatController.OnFightEnded(p, "PVP", "Win", repo, new Random(2));
            Assert.Equal(0, fern.GetAttribute("Custom_3"));
        }

        // (C) Bubble Gum：每第 3 次施放触发 Tempo（Custom_0 == 2 时生效并 -3 归零，不因 Equal 2.0 被误判为限次器）
        {
            var gumTpl = repo.GetCard(BubbleGumId)!;
            var p1 = CreatePlayer("p1", "P1", HeroNames.Jules, 50000);
            var p2 = CreatePlayer("p2", "P2", HeroNames.Vanessa, 50000);
            var gum = new CardInstance(gumTpl, CardTier.Bronze, instanceId: "p1_bubble_gum");
            Assert.True(p1.Hand.TryPlaceAtFirstContiguousEmptySlot(gum));

            var killer = new CardInstance(CreateSyntheticItem(
                "syn_kill_g", "Kill",
                new() { ["CooldownMax"] = 25000, ["DamageAmount"] = 200000 },
                new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Medium",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                }), CardTier.Bronze, instanceId: "p2_kill");
            Assert.True(p2.Hand.TryPlaceAtFirstContiguousEmptySlot(killer));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 601, recordTimeline: false, recordEvents: true);
            var tempoEvs = res.Events
                .Select((ev, idx) => (ev, idx))
                .Where(x => x.ev.Type == CombatEventType.PlayerTempoApplied && x.ev.SourceCardInstanceId == "p1_bubble_gum")
                .ToList();

            Assert.True(tempoEvs.Count >= 1, "Bubble Gum 应在 25s 内至少触发 1 次 Tempo");
            int firesAt1stTempo = res.Events.Take(tempoEvs[0].idx).Count(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == "p1_bubble_gum");
            Assert.Equal(3, firesAt1stTempo);
        }
    }
}
