using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// v16.7 工单 2 双向回归测试：
/// 1. 许愿池（Wishing Fountain）全部 Make a Wish 步骤的 G1 组既无 TSpawnBehaviorIgnoreHero，
///    也无 ConstraintHero:["Common"] / TSpawnBehaviorIncludeCommonAndHero / TSpawnBehaviorExcludePlayerHero，
///    严格对齐官服英雄过滤语义后，8 位可玩英雄各抽 100 次必须 0 次刷出任何 Loot 战利品；
/// 2. 全库官服合法战利品来源（升级战利品、Trophy Hunt、Monster Ranch、Grab the Loot、Scare It、
///    Haddy - Mystery Bundle、Temple Vault、Crash Site Destroy It、全部 8 件 Loot 产出物品及 2 个技能）
///    必须继续 100% 正常产出 Loot 物品；
/// 3. 机制层契约：裸 ConstraintTag:["Loot"] 绝不绕过英雄过滤放行 Common，仅显式 IgnoreHero /
///    ConstraintHero:["Common"] / IncludeCommonAndHero / ExcludePlayerHero 放行 Common 战利品。
/// </summary>
public sealed class WishingFountainLootFilterTests
{
    private const string WishingFountainEncounterId = "3212ade4-8e23-49cd-b9b5-f729280ba0b5";

    private static bool IsPureCommon(CardTemplate tpl)
        => tpl.Heroes.Count > 0
        && tpl.Heroes.All(h => string.Equals(h, HeroNames.Common, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void WishingFountain_AllMakeAWishSteps_AcrossAll8Heroes_100DrawsEach_NeverSpawnLoot()
    {
        var fx = SharedGameDataFixture.Shared;
        var repo = fx.Repo;
        var validAssets = fx.ValidCardIds;

        // 1. 收集 GameData.db 中全部 Wishing Fountain 的 Make a Wish 遭遇步骤（含事件直引 21 个与无 Day 后缀 2 个，共 23 个）
        var wishingFountain = repo.GetCard(WishingFountainEncounterId);
        Assert.NotNull(wishingFountain);

        var referencedStepIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in wishingFountain!.SelectionContext?.SpawnContext?.Groups ?? [])
        {
            foreach (var f in grp.Filters ?? [])
            {
                if (string.Equals(f.Type, "TSpawnFilterIdList", StringComparison.Ordinal) && f.Ids != null)
                {
                    foreach (string id in f.Ids)
                        referencedStepIds.Add(id);
                }
            }
        }
        Assert.True(referencedStepIds.Count >= 21,
            $"Wishing Fountain 应引用全部 Make a Wish 步骤，实际={referencedStepIds.Count}");

        var makeAWishSteps = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase)
                     && c.InternalName.Contains("Make a Wish", StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.InternalName, StringComparer.Ordinal)
            .ToList();
        Assert.True(makeAWishSteps.Count >= 22,
            $"GameData.db 中应包含全部 Make a Wish 步骤，实际={makeAWishSteps.Count}");
        foreach (string refId in referencedStepIds)
        {
            Assert.Contains(makeAWishSteps, s => string.Equals(s.Id, refId, StringComparison.OrdinalIgnoreCase));
        }

        // 2. 遍历全部 Make a Wish 步骤 × 全部 8 位可玩英雄 × 每组合 100 次抽取
        int totalSpawnedCards = 0;
        for (int sIdx = 0; sIdx < makeAWishSteps.Count; sIdx++)
        {
            var step = makeAWishSteps[sIdx];
            var spawnContext = step.Abilities["0"].Action?.SpawnContext;
            Assert.NotNull(spawnContext);

            for (int hIdx = 0; hIdx < HeroNames.PlayableHeroes.Length; hIdx++)
            {
                string hero = HeroNames.PlayableHeroes[hIdx];
                bool isMak = string.Equals(hero, HeroNames.Mak, StringComparison.OrdinalIgnoreCase);
                int smallCount = 0;

                for (int draw = 0; draw < 100; draw++)
                {
                    int day = 1 + (draw % 10);
                    var player = new PlayerState($"p_wf_{sIdx}_{hIdx}_{draw}", hero, hero, 500, 20, 20, 10)
                    {
                        Day = day,
                        Hour = 1,
                        Level = day,
                    };
                    var ctx = new RuleExecutionContext(
                        repo,
                        RuleScope.OutOfCombat,
                        player,
                        null,
                        new Random(167000 + sIdx * 10000 + hIdx * 1000 + draw))
                    {
                        CurrentDay = day,
                        CurrentHour = 1,
                        CurrentEncounterId = step.Id,
                        SelfCard = new CardInstance(step),
                    };

                    int expectedCount = (int)Math.Round(ValueAndConditionEvaluator.EvaluateValue(spawnContext!.Limit, ctx, 1));
                    var spawned = SpawnQueryEngine.SpawnCards(spawnContext, ctx, validAssetIds: validAssets);

                    Assert.Equal(expectedCount, spawned.Count);
                    foreach (var card in spawned)
                    {
                        totalSpawnedCards++;
                        Assert.Equal("Item", card.Template.Type);
                        Assert.DoesNotContain("Loot", card.Template.Tags, StringComparer.OrdinalIgnoreCase);
                        Assert.False(
                            IsPureCommon(card.Template),
                            $"Wishing Fountain 步骤 {step.InternalName}（英雄 {hero}）不应刷出纯 Common 物品: {card.Template.InternalName}");
                        Assert.True(
                            card.Template.CardSize is CardSize.Small or CardSize.Medium,
                            $"Wishing Fountain 步骤 {step.InternalName} 应仅刷出小型/中型合法物品，实际={card.Template.InternalName} ({card.Template.Size})");
                        if (!isMak)
                        {
                            Assert.DoesNotContain("Reagent", card.Template.Tags, StringComparer.OrdinalIgnoreCase);
                        }
                        if (card.Template.CardSize == CardSize.Small)
                            smallCount++;
                    }
                }

                Assert.True(
                    smallCount > 0,
                    $"Wishing Fountain 步骤 {step.InternalName}（英雄 {hero}）100 次抽取应稳定刷出合法小型物品，实际 smallCount={smallCount}");
            }
        }

        Assert.True(totalSpawnedCards >= 22 * 8 * 100, $"总抽样卡牌数不足: {totalSpawnedCards}");

        // 3. 跨英雄混池（CrossHeroMayhem）下同样 0 概率泄露 Common Loot 战利品
        var mayhemRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.CrossHeroMayhem };
        var baseWishStep = makeAWishSteps[0];
        var baseWishSpawn = baseWishStep.Abilities["0"].Action!.SpawnContext!;
        for (int i = 0; i < 64; i++)
        {
            string hero = HeroNames.PlayableHeroes[i % HeroNames.PlayableHeroes.Length];
            var player = new PlayerState($"p_wf_mayhem_{i}", hero, hero, 500, 20, 20, 10) { Day = 5, Hour = 1, Level = 5 };
            var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, player, null, new Random(99100 + i))
            {
                CurrentDay = 5,
                CurrentHour = 1,
                CurrentEncounterId = baseWishStep.Id,
                SelfCard = new CardInstance(baseWishStep),
                CustomRules = mayhemRules,
            };
            var spawned = SpawnQueryEngine.SpawnCards(baseWishSpawn, ctx, validAssetIds: validAssets);
            Assert.NotEmpty(spawned);
            Assert.All(spawned, c => Assert.DoesNotContain("Loot", c.Template.Tags, StringComparer.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void OfficialLootSources_AllAuthorizedEventsStepsItemsAndSkills_StillSpawnLoot()
    {
        var fx = SharedGameDataFixture.Shared;
        var repo = fx.Repo;
        var validAssets = fx.ValidCardIds;

        // 1. 纯 Loot 产出的官服事件、步骤、物品与技能（全库审计 A 类：均携带 IgnoreHero=true）
        var pureLootCases = new (string Label, string CardId, Func<CardTemplate, RuleNode> ResolveSpawn, CardTier SelfTier, int? CountOverride)[]
        {
            // 升级战利品事件（Level Up）
            ("Bronze Loot (Level Up)", "146907bc-135e-4d54-bf13-f530605ee673", c => c.SelectionContext!.SpawnContext!, CardTier.Bronze, null),
            ("Silver Loot (Level Up)", "fb57d860-8bf4-4a46-bb77-af7ccd4474dc", c => c.SelectionContext!.SpawnContext!, CardTier.Silver, null),
            ("Gold Loot (Level Up)", "dc665019-00a8-4ae5-b192-9068ecfc3996", c => c.SelectionContext!.SpawnContext!, CardTier.Gold, null),
            ("Diamond Loot (Level Up)", "e7491a78-b378-479e-bb27-f1c07d75e14b", c => c.SelectionContext!.SpawnContext!, CardTier.Diamond, null),
            ("Gold or Diamond Loot (Level Up)", "270c3ff7-507a-40e0-95bb-5c742ce9aa7a", c => c.SelectionContext!.SpawnContext!, CardTier.Gold, null),
            // 常规/主题战利品事件
            ("Trophy Hunt (Day 1-3)", "9ddb3457-d4a5-45ec-913e-ae52fce9cb22", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Bronze, null),
            ("Trophy Hunt (Day 4-6)", "58e800bd-a2ae-4135-a8c3-2eca839c17d2", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Silver, null),
            ("Trophy Hunt (Day 7-9)", "754ff658-3032-46ab-91f3-a2ce3a1cb1da", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Gold, null),
            ("Monster Ranch", "617a3f2c-e964-4bc0-8929-d0524e269bc1", c => c.SelectionContext!.SpawnContext!, CardTier.Gold, null),
            // 奇遇步骤
            ("Scare It (Tiny Furry Creature)", "f66494a8-c9e4-439d-b762-149d903c23aa", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Silver, null),
            ("Haddy - Mystery Bundle", "ed15d9f2-b77e-4038-a540-84f381e0cb08", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Bronze, null),
            // 合法产出 Loot 的物品
            ("Atlas (Quest Reward)", "03842226-6605-466f-9ea3-a8a2dbea67e1", c => c.Quests![0].Entries[0].Reward!.Abilities!["q1"].Action!.SpawnContext!, CardTier.Silver, null),
            ("Boomerang", "af43730d-efaa-4a1d-adeb-bf31d536acf0", c => c.Abilities["2"].Action!.SpawnContext!, CardTier.Bronze, 1),
            ("Delivery Drone", "1543f7d4-b984-420d-a747-23dfe38f6933", c => c.Abilities["1"].Action!.SpawnContext!, CardTier.Bronze, null),
            ("Junkyard Club", "bede53aa-8d47-4d6c-b302-2e684e8c3fcf", c => c.Abilities["1"].Action!.SpawnContext!, CardTier.Bronze, null),
            ("Junkyard Repairbot", "51696368-e409-4771-8baf-22c6da533cd8", c => c.Abilities["1"].Action!.SpawnContext!, CardTier.Bronze, null),
            ("Safe (Quest Reward)", "15a2cf7d-4e08-4358-8bd1-730919719023", c => c.Quests![0].Entries[0].Reward!.Abilities!["q1"].Action!.SpawnContext!, CardTier.Bronze, null),
            ("Waystones (Quest Reward)", "de82424c-91e7-41c1-8ed5-edb7408cfad3", c => c.Quests![4].Entries[0].Reward!.Abilities!["q6"].Action!.SpawnContext!, CardTier.Bronze, null),
            // 合法产出 Loot 的技能
            ("Monster Tracker", "38b71a62-71d4-40df-83b8-f4a1f92df539", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Bronze, 1),
            ("Supply Cache", "546166b0-03bf-42e9-8370-9ad05d1f00c8", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Bronze, null),
        };

        for (int idx = 0; idx < pureLootCases.Length; idx++)
        {
            var (label, cardId, resolveSpawn, selfTier, countOverride) = pureLootCases[idx];
            var tpl = repo.GetCard(cardId);
            Assert.NotNull(tpl);
            var spawnCtx = resolveSpawn(tpl!);
            Assert.NotNull(spawnCtx);

            // 验证不同可玩英雄（不限卡自身所属英雄）均能稳定产出 Loot 战利品
            foreach (string hero in new[] { HeroNames.Vanessa, HeroNames.Mak, HeroNames.Stelle, HeroNames.Karnok })
            {
                var player = new PlayerState($"p_loot_{idx}_{hero}", hero, hero, 500, 20, 20, 10) { Day = 5, Hour = 1, Level = 5 };
                var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, player, null, new Random(26700 + idx * 31 + hero.Length))
                {
                    CurrentDay = 5,
                    CurrentHour = 1,
                    CurrentEncounterId = tpl!.Id,
                    SelfCard = new CardInstance(tpl, selfTier),
                };

                var spawned = SpawnQueryEngine.SpawnCards(spawnCtx, ctx, defaultCountOverride: countOverride, validAssetIds: validAssets);
                Assert.True(spawned.Count >= 1, $"{label}（英雄 {hero}）应正常产出至少 1 张 Loot 战利品");
                Assert.All(spawned, card =>
                    Assert.True(
                        card.Template.Tags.Contains("Loot", StringComparer.OrdinalIgnoreCase),
                        $"{label}（英雄 {hero}）产出的卡牌应带有 Loot 标签，实际={card.Template.InternalName}"));
            }
        }

        // 2. 混合分组战利品来源（Grab the Loot / [Jungle Ruins] Grab the Loot / Temple Vault / Fishing Net）
        var mixedLootCases = new (string Label, string CardId, Func<CardTemplate, RuleNode> ResolveSpawn, CardTier SelfTier, int Draws)[]
        {
            ("Grab the Loot (Mountain Pass)", "87d3d519-00e8-4208-ba8d-c79f424b9e7a", c => c.Abilities["1"].Action!.SpawnContext!, CardTier.Bronze, 10),
            ("[Jungle Ruins] Grab the Loot", "e73e7956-1875-4f40-b5f2-d3c4ed975751", c => c.Abilities["0"].Action!.SpawnContext!, CardTier.Bronze, 10),
            ("[Jungle Expedition] Temple Vault (Fiery)", "a1d43a69-6798-41a2-b356-211a726eee9d", c => c.SelectionContext!.SpawnContext!, CardTier.Diamond, 10),
            // Fishing Net 是全库唯一仅带 IgnoreHero=true、未写 ConstraintHero:["Common"] 的合法 Loot 物品（50% Small Aquatic / 50% Small Loot）
            ("Fishing Net (IgnoreHero without ConstraintHero)", "63e5a09e-ad7c-44ee-ba7d-d1b515ae8e9e", c => c.Abilities["1"].Action!.SpawnContext!, CardTier.Bronze, 40),
        };

        for (int idx = 0; idx < mixedLootCases.Length; idx++)
        {
            var (label, cardId, resolveSpawn, selfTier, draws) = mixedLootCases[idx];
            var tpl = repo.GetCard(cardId);
            Assert.NotNull(tpl);
            var spawnCtx = resolveSpawn(tpl!);

            int lootSeen = 0;
            for (int d = 0; d < draws; d++)
            {
                var player = new PlayerState($"p_mix_{idx}_{d}", HeroNames.Vanessa, HeroNames.Vanessa, 500, 20, 20, 10) { Day = 5, Hour = 1, Level = 5 };
                var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, player, null, new Random(36700 + idx * 100 + d))
                {
                    CurrentDay = 5,
                    CurrentHour = 1,
                    CurrentEncounterId = tpl!.Id,
                    SelfCard = new CardInstance(tpl, selfTier),
                };
                var spawned = SpawnQueryEngine.SpawnCards(spawnCtx, ctx, validAssetIds: validAssets);
                Assert.NotEmpty(spawned);
                lootSeen += spawned.Count(c => c.Template.Tags.Contains("Loot", StringComparer.OrdinalIgnoreCase));
            }
            Assert.True(lootSeen > 0, $"{label} 在 {draws} 次抽取中应正常产出 Loot 战利品");
        }

        // 3. TSpawnBehaviorExcludePlayerHero 合法战利品特例：[Crash Site Expedition] Destroy It
        //    全库唯一依靠 ExcludePlayerHero（无 IgnoreHero、无 ConstraintHero）产出 1 件他英雄 Tech + 5 件 Loot 的步骤
        const string crashSiteDestroyId = "d89ef0c8-5992-4f04-89dc-96b2a50073c4";
        var destroyTpl = repo.GetCard(crashSiteDestroyId);
        Assert.NotNull(destroyTpl);
        var destroySpawn = destroyTpl!.Abilities["0"].Action!.SpawnContext!;

        for (int hIdx = 0; hIdx < HeroNames.PlayableHeroes.Length; hIdx++)
        {
            string hero = HeroNames.PlayableHeroes[hIdx];
            var player = new PlayerState($"p_destroy_{hIdx}", hero, hero, 500, 20, 20, 10) { Day = 6, Hour = 4, Level = 6 };
            var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, player, null, new Random(46700 + hIdx))
            {
                CurrentDay = 6,
                CurrentHour = 4,
                CurrentEncounterId = destroyTpl.Id,
                SelfCard = new CardInstance(destroyTpl),
            };
            var spawned = SpawnQueryEngine.SpawnCards(destroySpawn, ctx, validAssetIds: validAssets);
            Assert.Equal(6, spawned.Count);
            Assert.Contains("Tech", spawned[0].Template.Tags, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(hero, spawned[0].Template.Heroes, StringComparer.OrdinalIgnoreCase);
            Assert.False(IsPureCommon(spawned[0].Template),
                $"Destroy It 第 1 张 Tech 必须来自其他可玩英雄而非纯 Common: {spawned[0].Template.InternalName}");
            for (int k = 1; k < 6; k++)
            {
                Assert.Contains("Loot", spawned[k].Template.Tags, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void LootTagQuery_MechanismContract_RequiresExplicitHeroAuthorizationForCommonLoot()
    {
        var fx = SharedGameDataFixture.Shared;
        var repo = fx.Repo;
        var validAssets = fx.ValidCardIds;

        static RuleNode ParseQuery(string json)
            => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

        var player = new PlayerState("p_contract", HeroNames.Vanessa, HeroNames.Vanessa, 500, 20, 20, 10) { Day = 5, Hour = 1 };
        RuleExecutionContext MakeCtx(int seed) => new(repo, RuleScope.OutOfCombat, player, null, new Random(seed)) { CurrentDay = 5, CurrentHour = 1 };

        // 1. 裸 ConstraintTag:["Loot"]（无 IgnoreHero / ConstraintHero / IncludeCommonAndHero / ExcludePlayerHero）-> 严禁放行 Common 战利品
        var bareLootQuery = ParseQuery("""
        {
          "$type": "TSpawnContextQuery",
          "SelectionMethod": "Random",
          "Limit": { "$type": "TFixedValue", "Value": 1.0 },
          "Groups": [{
            "$type": "TSpawnGroup",
            "SelectionMethod": "Random",
            "Filters": [{
              "$type": "TSpawnFilterQuery",
              "Constraints": {
                "$type": "ConstraintAnd",
                "Constraints": [
                  { "$type": "ConstraintCardType", "Types": ["Item"], "IsNot": false },
                  { "$type": "ConstraintTag", "Tags": ["Loot"], "IsNot": false }
                ]
              }
            }]
          }]
        }
        """);
        Assert.Empty(SpawnQueryEngine.SpawnCards(bareLootQuery, MakeCtx(101), validAssetIds: validAssets));

        // 2. 携带 TSpawnBehaviorIgnoreHero=true -> 放行 Common 战利品
        var ignoreHeroLootQuery = ParseQuery("""
        {
          "$type": "TSpawnContextQuery",
          "SelectionMethod": "Random",
          "Limit": { "$type": "TFixedValue", "Value": 1.0 },
          "Groups": [{
            "$type": "TSpawnGroup",
            "SelectionMethod": "Random",
            "Behaviors": [{ "$type": "TSpawnBehaviorIgnoreHero", "IgnoreHero": true }],
            "Filters": [{
              "$type": "TSpawnFilterQuery",
              "Constraints": {
                "$type": "ConstraintAnd",
                "Constraints": [
                  { "$type": "ConstraintCardType", "Types": ["Item"], "IsNot": false },
                  { "$type": "ConstraintTag", "Tags": ["Loot"], "IsNot": false }
                ]
              }
            }]
          }]
        }
        """);
        var ignoreHeroResult = SpawnQueryEngine.SpawnCards(ignoreHeroLootQuery, MakeCtx(102), validAssetIds: validAssets);
        Assert.Single(ignoreHeroResult);
        Assert.Contains("Loot", ignoreHeroResult[0].Template.Tags, StringComparer.OrdinalIgnoreCase);

        // 3. 携带显式 ConstraintHero:["Common"]（即使无 IgnoreHero）-> 放行 Common 战利品
        var explicitCommonLootQuery = ParseQuery("""
        {
          "$type": "TSpawnContextQuery",
          "SelectionMethod": "Random",
          "Limit": { "$type": "TFixedValue", "Value": 1.0 },
          "Groups": [{
            "$type": "TSpawnGroup",
            "SelectionMethod": "Random",
            "Filters": [{
              "$type": "TSpawnFilterQuery",
              "Constraints": {
                "$type": "ConstraintAnd",
                "Constraints": [
                  { "$type": "ConstraintCardType", "Types": ["Item"], "IsNot": false },
                  { "$type": "ConstraintTag", "Tags": ["Loot"], "IsNot": false },
                  { "$type": "ConstraintHero", "Heroes": ["Common"], "IsNot": false }
                ]
              }
            }]
          }]
        }
        """);
        var explicitCommonResult = SpawnQueryEngine.SpawnCards(explicitCommonLootQuery, MakeCtx(103), validAssetIds: validAssets);
        Assert.Single(explicitCommonResult);
        Assert.Contains("Loot", explicitCommonResult[0].Template.Tags, StringComparer.OrdinalIgnoreCase);

        // 4. 携带 TSpawnBehaviorIncludeCommonAndHero -> 放行 Common 战利品
        var includeCommonLootQuery = ParseQuery("""
        {
          "$type": "TSpawnContextQuery",
          "SelectionMethod": "Random",
          "Limit": { "$type": "TFixedValue", "Value": 1.0 },
          "Groups": [{
            "$type": "TSpawnGroup",
            "SelectionMethod": "Random",
            "Behaviors": [{ "$type": "TSpawnBehaviorIncludeCommonAndHero" }],
            "Filters": [{
              "$type": "TSpawnFilterQuery",
              "Constraints": {
                "$type": "ConstraintAnd",
                "Constraints": [
                  { "$type": "ConstraintCardType", "Types": ["Item"], "IsNot": false },
                  { "$type": "ConstraintTag", "Tags": ["Loot"], "IsNot": false }
                ]
              }
            }]
          }]
        }
        """);
        var includeCommonResult = SpawnQueryEngine.SpawnCards(includeCommonLootQuery, MakeCtx(104), validAssetIds: validAssets);
        Assert.Single(includeCommonResult);
        Assert.Contains("Loot", includeCommonResult[0].Template.Tags, StringComparer.OrdinalIgnoreCase);

        // 5. 携带 TSpawnBehaviorExcludePlayerHero + Tag:["Loot"] -> 放行 Common 战利品
        var excludeHeroLootQuery = ParseQuery("""
        {
          "$type": "TSpawnContextQuery",
          "SelectionMethod": "Random",
          "Limit": { "$type": "TFixedValue", "Value": 1.0 },
          "Groups": [{
            "$type": "TSpawnGroup",
            "SelectionMethod": "Random",
            "Behaviors": [{ "$type": "TSpawnBehaviorExcludePlayerHero" }],
            "Filters": [{
              "$type": "TSpawnFilterQuery",
              "Constraints": {
                "$type": "ConstraintAnd",
                "Constraints": [
                  { "$type": "ConstraintCardType", "Types": ["Item"], "IsNot": false },
                  { "$type": "ConstraintTag", "Tags": ["Loot"], "IsNot": false }
                ]
              }
            }]
          }]
        }
        """);
        var excludeHeroResult = SpawnQueryEngine.SpawnCards(excludeHeroLootQuery, MakeCtx(105), validAssetIds: validAssets);
        Assert.Single(excludeHeroResult);
        Assert.Contains("Loot", excludeHeroResult[0].Template.Tags, StringComparer.OrdinalIgnoreCase);
    }
}
