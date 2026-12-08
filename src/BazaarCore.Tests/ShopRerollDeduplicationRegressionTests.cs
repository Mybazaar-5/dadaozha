using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 商店同次访问重掷去重回归测试（Bug 2 方案 A1：严格对齐官方规则 + 多刷/无限刷循环防空店）：
///   1. 普通物品商 / 技能商 / Curio / 大件商 Pol / 英雄商：同次进店点击重掷不刷出刷新前未买或已买商品；
///   2. 离开商店重进新商店时清空本次访问已见集，允许跨店再次遇到；
///   3. 常规单刷商店小池耗尽时严格只展示剩余未见卡（可少于 3 张），仅 0 张时兜底防空店；
///   4. 多次/无限重掷商店（Aerodrome / Pearl's Dig Site / 沙盒无限刷 / 合成 7 卡池）在抽干后自动循环重置且不与紧邻上一轮撞车；
///   5. 断线重连快照持久化保留 CurrentEncounterSeenTemplateIds；
///   6. 固定种子模式下重掷结果 100% 确定性复现。
/// </summary>
[Xunit.Collection("ShopEngineStaticState")]
public sealed class ShopRerollDeduplicationRegressionTests
{
    private const string AerodromeId = "f1302d1d-24e4-4d17-a434-3550af908ba3";
    private const string PearlsDigSiteId = "dbdf69f8-9bea-40e7-9098-209c8c475971";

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
        uint day = 5,
        int gold = 200,
        int seed = 20261208,
        CustomRunRuleSet? customRules = null)
    {
        var run = new RunState
        {
            RunId = "shop_dedup_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            Day = day,
            Hour = 2,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
            MasterSeed = seed,
        };
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 600);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 600);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 5);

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

    private static string FindMerchantByInternalName(string internalName)
    {
        var card = Repo.Value.CardsById.Values.FirstOrDefault(c =>
            c.Type == "EventEncounter" &&
            string.Equals(c.InternalName, internalName, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(card);
        return card!.Id;
    }

    private static void EnterEncounter(RunState run, RunEngine engine, string encounterId)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_dedup_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(encounterId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, Pool.Value.Get(encounterId), Repo.Value.GetCard(encounterId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(res.Error);
        Assert.Equal(ERunState.Encounter, run.State);
    }

    private static List<string> GetShelfTemplateIds(RunState run)
        => run.SelectionSet
            .Where(id => !string.Equals(id, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .Select(id => run.Cards.GetValueOrDefault(id))
            .Where(c => c != null)
            .Select(c => RunState.ResolveCoreTemplateId(c!))
            .ToList();

    [Theory]
    [InlineData("Aila")]
    [InlineData("Jay Jay")]
    [InlineData("Barkun")]
    [InlineData("Curio")]
    [InlineData("Pol")]
    [InlineData("Nufu")]
    [InlineData("Chronos")]
    [InlineData("Vanessa (Hero Merchant)")]
    public void StandardMerchantsAndSkillShops_RerollNeverRepeatsPreRerollShelf(string merchantName)
    {
        string merchantId = FindMerchantByInternalName(merchantName);
        for (int trial = 0; trial < 5; trial++)
        {
            var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 6, gold: 200, seed: 20261200 + trial);
            EnterEncounter(run, engine, merchantId);

            var before = GetShelfTemplateIds(run);
            Assert.NotEmpty(before);
            Assert.Equal(before.Count, before.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (string id in before)
                Assert.Contains(id, run.CurrentEncounterSeenTemplateIds);

            var rerollRes = engine.Handle(new RerollCommand());
            Assert.Null(rerollRes.Error);

            var after = GetShelfTemplateIds(run);
            Assert.NotEmpty(after);
            Assert.Equal(after.Count, after.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            var overlap = before.Intersect(after, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Empty(overlap);
        }
    }

    [Fact]
    public void BuyingItemThenRerollingSameShop_StillExcludesBoughtItem_AndResetsOnNextVisit()
    {
        string ailaId = FindMerchantByInternalName("Aila");
        var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 3, gold: 200, seed: 20261299);
        EnterEncounter(run, engine, ailaId);

        var initialShelfEntries = run.SelectionSet
            .Where(id => !string.Equals(id, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .Select(id => run.Cards[id])
            .Where(c => c.Type == ECardType.Item)
            .ToList();
        Assert.NotEmpty(initialShelfEntries);
        var beforeAllIds = GetShelfTemplateIds(run);

        // 买走第 1 件非钻石物品（此时该物品从 SelectionSet 移除，但必须仍留在 CurrentEncounterSeenTemplateIds）
        var boughtEntry = initialShelfEntries[0];
        string boughtTplId = RunState.ResolveCoreTemplateId(boughtEntry);
        var buyRes = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(boughtEntry.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(buyRes.Error);
        Assert.Contains(boughtTplId, run.CurrentEncounterSeenTemplateIds);

        // 同次访问内点击重掷：既不能刷出未买旧货，也不能立刻再刷出刚买走的同卡
        var rerollRes = engine.Handle(new RerollCommand());
        Assert.Null(rerollRes.Error);
        var afterIds = GetShelfTemplateIds(run);
        Assert.NotEmpty(afterIds);
        Assert.DoesNotContain(boughtTplId, afterIds, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(beforeAllIds.Intersect(afterIds, StringComparer.OrdinalIgnoreCase));

        // 离店并进入全新商店访问时，CurrentEncounterSeenTemplateIds 重置为仅包含新店当前货架
        EnterEncounter(run, engine, ailaId);
        var newVisitIds = GetShelfTemplateIds(run);
        Assert.Equal(newVisitIds.Count, run.CurrentEncounterSeenTemplateIds.Count);
        foreach (string id in newVisitIds)
            Assert.Contains(id, run.CurrentEncounterSeenTemplateIds);
    }

    [Fact]
    public void SmallPoolSingleRerollShop_StrictOfficialA1_ShowsOnlyRemainingUnseenOrFallsBackWhenZero()
    {
        // 从真实有效白名单挑出 4 张 Vanessa 小型 Bronze 物品，构造可控 4 卡池单刷商店与 3 卡池单刷商店
        var smallItems = Pool.Value.ShopItems("Vanessa")
            .Where(t => string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(t.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase)
                     && Pool.Value.IsPlayerSpawnable(t, allowGuidOnly: false))
            .Take(4)
            .ToList();
        Assert.Equal(4, smallItems.Count);

        CardTemplate BuildSyntheticMerchant(string id, List<string> poolIds, int? totalAllowedRerolls)
        {
            string json = $$"""
            {
              "$type": "TCardEncounterEvent",
              "Id": "{{id}}",
              "Type": "EventEncounter",
              "InternalName": "Test SmallPool Merchant",
              "StartingTier": "Bronze",
              "Size": "Medium",
              "Heroes": ["Common"],
              "Tags": ["Merchant"],
              "SelectionContext": {
                "Rules": {
                  "CanSelectMultiple": true,
                  "SelectionIsFree": false,
                  "CanExit": true,
                  "RerollRules": {
                    "TotalAllowedRerolls": {{(totalAllowedRerolls.HasValue ? totalAllowedRerolls.Value.ToString() : "null")}},
                    "CostIncrease": 0,
                    "StartingCost": 1,
                    "CostMax": null
                  }
                },
                "SpawnContext": {
                  "$type": "TSpawnContextQuery",
                  "Limit": { "$type": "TFixedValue", "Value": 3.0 },
                  "SelectionMethod": "Random",
                  "Groups": [
                    {
                      "Filters": [
                        {
                          "$type": "TSpawnFilterIdList",
                          "Ids": [{{string.Join(",", poolIds.Select(x => $"\"{x}\""))}}]
                        }
                      ],
                      "SelectionMethod": "Random",
                      "Limit": { "$type": "TFixedValue", "Value": 3.0 },
                      "Weight": 1.0
                    }
                  ]
                }
              }
            }
            """;
            return JsonSerializer.Deserialize<CardTemplate>(json, GameDatabaseLoader.JsonOptions)!;
        }

        // Case A：4 卡池单刷商店 -> 首刷出 3 张，重掷仅剩 1 张未见卡，方案 A1 严格只展示这 1 张（不混入刷新前旧货）
        string shop4Id = "99999999-2222-4222-8222-222222220004";
        string shop3Id = "99999999-2222-4222-8222-222222220003";
        var localRepo = Repo.Value.CreateWithOverlay([
            BuildSyntheticMerchant(shop4Id, smallItems.Select(x => x.Id).ToList(), totalAllowedRerolls: 1),
            BuildSyntheticMerchant(shop3Id, smallItems.Take(3).Select(x => x.Id).ToList(), totalAllowedRerolls: 1),
        ]);
        var localPool = Pool.Value.CreateIsolatedOverlay(localRepo);

        var run4 = new RunState { GameModeId = localPool.DefaultGameModeId, Hero = EHero.Vanessa, Day = 1, Hour = 2, RngSeed = 777 };
        var shop4 = new ShopEngine(run4, localPool, localRepo);
        shop4.DealEncounterShelf(shop4Id, isReroll: false);
        var first4 = GetShelfTemplateIds(run4);
        Assert.Equal(3, first4.Count);

        shop4.DealEncounterShelf(shop4Id, isReroll: true);
        var second4 = GetShelfTemplateIds(run4);
        Assert.Single(second4);
        Assert.Empty(first4.Intersect(second4, StringComparer.OrdinalIgnoreCase));

        // Case B：3 卡池单刷商店 -> 首刷已展示全部 3 张，重掷未见池为 0 时触发防空店兜底（不返回 0 张死店且当页无重复）
        var run3 = new RunState { GameModeId = localPool.DefaultGameModeId, Hero = EHero.Vanessa, Day = 1, Hour = 2, RngSeed = 888 };
        var shop3 = new ShopEngine(run3, localPool, localRepo);
        shop3.DealEncounterShelf(shop3Id, isReroll: false);
        var first3 = GetShelfTemplateIds(run3);
        Assert.Equal(3, first3.Count);

        shop3.DealEncounterShelf(shop3Id, isReroll: true);
        var second3 = GetShelfTemplateIds(run3);
        Assert.Equal(3, second3.Count);
        Assert.Equal(3, second3.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void MultiRerollAndSandboxShops_CycleCleanlyWithoutEmptyShopOrImmediateCollision()
    {
        // 7 卡池 + 50 次重掷（每轮 3 张）：
        //   初始 3 张 (seen=3) -> 第 1 刷 3 张新卡 (seen=6) -> 第 2 刷拿最后 1 张新卡 + 重置循环从初始 3 张补 2 张（绝不与第 1 刷 3 张撞车！）
        var items7 = Pool.Value.ShopItems("Vanessa")
            .Where(t => string.Equals(t.Size, "Small", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(t.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase)
                     && Pool.Value.IsPlayerSpawnable(t, allowGuidOnly: false))
            .Take(7)
            .ToList();
        Assert.Equal(7, items7.Count);

        string multiShopId = "99999999-2222-4222-8222-222222220007";
        string json = $$"""
        {
          "$type": "TCardEncounterEvent",
          "Id": "{{multiShopId}}",
          "Type": "EventEncounter",
          "InternalName": "Test MultiReroll 7-Card Shop",
          "StartingTier": "Bronze",
          "Size": "Medium",
          "Heroes": ["Common"],
          "Tags": ["Merchant"],
          "SelectionContext": {
            "Rules": {
              "CanSelectMultiple": true,
              "SelectionIsFree": false,
              "CanExit": true,
              "RerollRules": {
                "TotalAllowedRerolls": 50,
                "CostIncrease": 1,
                "StartingCost": 1,
                "CostMax": null
              }
            },
            "SpawnContext": {
              "$type": "TSpawnContextQuery",
              "Limit": { "$type": "TFixedValue", "Value": 3.0 },
              "SelectionMethod": "Random",
              "Groups": [
                {
                  "Filters": [
                    {
                      "$type": "TSpawnFilterIdList",
                      "Ids": [{{string.Join(",", items7.Select(x => $"\"{x.Id}\""))}}]
                    }
                  ],
                  "SelectionMethod": "Random",
                  "Limit": { "$type": "TFixedValue", "Value": 3.0 },
                  "Weight": 1.0
                }
              ]
            }
          }
        }
        """;
        var multiTpl = JsonSerializer.Deserialize<CardTemplate>(json, GameDatabaseLoader.JsonOptions)!;
        var localRepo = Repo.Value.CreateWithOverlay([multiTpl]);
        var localPool = Pool.Value.CreateIsolatedOverlay(localRepo);

        var run = new RunState { GameModeId = localPool.DefaultGameModeId, Hero = EHero.Vanessa, Day = 1, Hour = 2, RngSeed = 1234 };
        var shop = new ShopEngine(run, localPool, localRepo);
        shop.DealEncounterShelf(multiShopId, isReroll: false);
        var prev = GetShelfTemplateIds(run);
        Assert.Equal(3, prev.Count);

        for (int r = 1; r <= 8; r++)
        {
            shop.DealEncounterShelf(multiShopId, isReroll: true);
            var cur = GetShelfTemplateIds(run);
            Assert.Equal(3, cur.Count);
            Assert.Equal(3, cur.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            // 任何相邻两轮之间零碰撞，且无限刷永不为空
            Assert.Empty(prev.Intersect(cur, StringComparer.OrdinalIgnoreCase));
            prev = cur;
        }

        // 真实官方多刷遭遇 Pearl's Dig Site & Aerodrome 以及沙盒无限刷：连续重掷均不空店且与紧邻上一轮不重复
        var sandboxRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.SandboxLab,
            SandboxFreeInfiniteReroll = true,
        };
        var (sbRun, sbEngine) = CreateRun(hero: EHero.Vanessa, day: 5, gold: 200, seed: 5555, customRules: sandboxRules);
        EnterEncounter(sbRun, sbEngine, FindMerchantByInternalName("Aila"));
        var sbPrev = GetShelfTemplateIds(sbRun);
        Assert.NotEmpty(sbPrev);
        for (int r = 0; r < 6; r++)
        {
            Assert.Null(sbEngine.Handle(new RerollCommand()).Error);
            var sbCur = GetShelfTemplateIds(sbRun);
            Assert.NotEmpty(sbCur);
            Assert.Empty(sbPrev.Intersect(sbCur, StringComparer.OrdinalIgnoreCase));
            sbPrev = sbCur;
        }

        var (digRun, digEngine) = CreateRun(hero: EHero.Vanessa, day: 6, gold: 500, seed: 6666);
        EnterEncounter(digRun, digEngine, PearlsDigSiteId);
        var digPrev = GetShelfTemplateIds(digRun);
        Assert.NotEmpty(digPrev);
        for (int r = 0; r < 5; r++)
        {
            Assert.Null(digEngine.Handle(new RerollCommand()).Error);
            var digCur = GetShelfTemplateIds(digRun);
            Assert.NotEmpty(digCur);
            Assert.Empty(digPrev.Intersect(digCur, StringComparer.OrdinalIgnoreCase));
            digPrev = digCur;
        }

        var (aeroRun, aeroEngine) = CreateRun(hero: EHero.Vanessa, day: 6, gold: 500, seed: 7777);
        EnterEncounter(aeroRun, aeroEngine, AerodromeId);
        var aeroPrev = GetShelfTemplateIds(aeroRun);
        Assert.NotEmpty(aeroPrev);
        for (int r = 0; r < 4; r++)
        {
            Assert.Null(aeroEngine.Handle(new RerollCommand()).Error);
            var aeroCur = GetShelfTemplateIds(aeroRun);
            Assert.NotEmpty(aeroCur);
            Assert.Empty(aeroPrev.Intersect(aeroCur, StringComparer.OrdinalIgnoreCase));
            aeroPrev = aeroCur;
        }
    }

    [Fact]
    public void SnapshotRoundTrip_PreservesCurrentEncounterSeenTemplateIds_AndKeepsRerollDedupAfterReconnect()
    {
        string merchantId = FindMerchantByInternalName("Jay Jay");
        var (run, engine) = CreateRun(hero: EHero.Vanessa, day: 4, gold: 200, seed: 9001);
        EnterEncounter(run, engine, merchantId);
        var before = GetShelfTemplateIds(run);
        Assert.NotEmpty(before);

        string json = RunSnapshotSerializer.Serialize(run);
        Assert.True(RunSnapshotSerializer.TryDeserialize(json, Repo.Value, out var restored, out _));
        Assert.NotNull(restored);
        Assert.Equal(before.Count, restored!.CurrentEncounterSeenTemplateIds.Count);
        foreach (string id in before)
            Assert.Contains(id, restored.CurrentEncounterSeenTemplateIds);

        var restoredEngine = new RunEngine(
            restored,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());
        var rerollRes = restoredEngine.Handle(new RerollCommand());
        Assert.Null(rerollRes.Error);
        var after = GetShelfTemplateIds(restored);
        Assert.NotEmpty(after);
        Assert.Empty(before.Intersect(after, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void FixedSeedReroll_WithVisitDeduplication_RemainsStrictlyDeterministic()
    {
        string merchantId = FindMerchantByInternalName("Aila");
        var rulesA = new CustomRunRuleSet { FixedRunSeed = 424242 };
        var rulesB = new CustomRunRuleSet { FixedRunSeed = 424242 };
        var (runA, engineA) = CreateRun(hero: EHero.Vanessa, day: 4, gold: 200, seed: 424242, customRules: rulesA);
        var (runB, engineB) = CreateRun(hero: EHero.Vanessa, day: 4, gold: 200, seed: 424242, customRules: rulesB);

        EnterEncounter(runA, engineA, merchantId);
        EnterEncounter(runB, engineB, merchantId);
        Assert.Equal(GetShelfTemplateIds(runA), GetShelfTemplateIds(runB));

        Assert.Null(engineA.Handle(new RerollCommand()).Error);
        Assert.Null(engineB.Handle(new RerollCommand()).Error);
        Assert.Equal(GetShelfTemplateIds(runA), GetShelfTemplateIds(runB));
    }
}
