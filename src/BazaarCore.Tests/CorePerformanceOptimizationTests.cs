using System.Reflection;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// BazaarCore 核心引擎性能优化专项验证：
/// 覆盖紧凑 RuleNode 全属性往返、零残留 JsonDocument、单遍 vs 诊断模式 $type 审计一致性、
/// CardPatchDefinition 深拷贝、TargetResolver 优先级与 AuraEngine 上下文复用并发/跨调用无串扰。
/// </summary>
public sealed class CorePerformanceOptimizationTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    [Fact]
    public void CompactRuleNode_AllPropertiesAndPolymorphicFields_RoundTripLosslessly()
    {
        var original = new RuleNode
        {
            Type = "TActionCardModifyAttribute",
            Id = "id-1",
            Ids = ["id-a", "id-b"],
            MinValue = 1.5,
            MaxValue = 9.5,
            DefaultValue = 3.25,
            Amount = 4.5,
            ComparisonAmount = 6.75,
            UpgradeChance = 0.35,
            RandomWeight = 12,
            CurrentDay = 5,
            CurrentHour = 3,
            DurationInMs = 2500,
            Level = 7,
            NewLevel = 8,
            SpawnCount = 2,
            AttributeType = "DamageAmount",
            CardAttributeType = "AmmoMax",
            AttributeChanged = "ShieldApplyAmount",
            Attribute = "BurnApplyAmount",
            AttributeOther = "PoisonApplyAmount",
            PlayerAttributeType = "HealthMax",
            Operation = "Add",
            ComparisonOperator = "GreaterThanOrEqual",
            Comparison = "LessThan",
            Operator = "Any",
            TargetSection = "SelfHand",
            TargetMode = "LeftMostCard",
            Origin = "TriggerSource",
            DurationType = "UntilEndOfCombat",
            ChangeType = "Gain",
            CombatOutcome = "Victory",
            CombatType = "PVP",
            SelectionMethod = "Random",
            RerollType = "Free",
            SpawnMode = "Replace",
            CardType = "Item",
            Enchantment = "Fiery",
            UpgradeToTier = "Diamond",
            TargetTier = "Gold",
            MonsterTemplateId = "monster-1",
            OwnerComparison = "Same",
            TriggerEffectOwner = "Self",
            EncounterId = "enc-1",
            GameMode = "Standard",
            Outcome = "Win",
            // 16 tri-state bool?: 混合 true / false / null
            IsNot = true,
            ExcludeSelf = false,
            IncludeOrigin = true,
            IncludeCommon = false,
            IsActive = true,
            Distinct = false,
            IsSameAsPlayerHero = true,
            ExcludeFusion = null,
            PreventOverride = false,
            InheritEnchantment = true,
            AllowDuplicates = false,
            AllowPlayerDuplicates = true,
            ForceNative = false,
            IgnoreHero = true,
            IgnoreTierTable = false,
            Inherits = true,
            Tags = ["Weapon", "Tool"],
            FilterTags = ["Food"],
            HiddenTags = ["Damage"],
            Heroes = ["Vanessa"],
            Sizes = ["Small", "Medium"],
            Tiers = ["Bronze", "Silver"],
            Types = ["Item"],
            States = ["Alive"],
            PlayModes = ["Ranked"],
            GameModeIds = ["gm-1"],
            EncounterIds = ["enc-a", "enc-b"],
            MusicNote = JsonDocument.Parse("\"D\"").RootElement.Clone(),
            RawValueNode = JsonSerializer.SerializeToElement(new RuleNode
            {
                Type = "TFixedValue",
                RawValueNode = JsonSerializer.SerializeToElement(42.5)
            }),
            RawComparisonValueElement = JsonSerializer.SerializeToElement(15.0),
            CurrentValue = 10.0,
            RawPreviousValueElement = JsonSerializer.SerializeToElement(new RuleNode
            {
                Type = "TFixedValue",
                RawValueNode = JsonSerializer.SerializeToElement(7.0)
            }),
            RawConditionsElement = JsonSerializer.SerializeToElement(new List<RuleNode>
            {
                new() { Type = "TCardConditionalTag", Tags = ["Weapon"], IsNot = false }
            }),
            RawConstraintsElement = JsonSerializer.SerializeToElement(new RuleNode
            {
                Type = "ConstraintCardType",
                Types = ["Item", "Skill"]
            }),
            RawEnchantmentsElement = JsonDocument.Parse("""["Fiery",{"Enchantment":"Heavy","Weight":2.5}]""").RootElement.Clone(),
            ReferenceValue = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(2.0) },
            Target = new RuleNode { Type = "TTargetCardSelf" },
            TargetPlayer = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" },
            TargetCount = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(3.0) },
            Source = new RuleNode { Type = "TTargetCardTriggerSource" },
            Subject = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand" },
            SubjectOther = new RuleNode { Type = "TTargetCardSelf" },
            Duration = new RuleNode { Type = "TCombatDuration" },
            Cost = new RuleNode { Type = "TActionCostCardAttribute", CardAttributeType = "Ammo" },
            Limit = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(1.0) },
            SpawnContext = new RuleNode { Type = "TSpawnContextQuery" },
            SelectionContextRules = RuleNode.FromSelectionRulesData(new SelectionRulesData
            {
                CanSelectMultiple = true,
                SelectionIsFree = false,
                CanExit = true,
                WillAutoSellOnExit = false,
                MaxSelections = 3
            }),
            Modifier = new ValueModifierNode
            {
                ModifyMode = "Multiply",
                ShouldRound = false,
                Value = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(2.0) }
            },
            Actions = [new RuleNode { Type = "TActionPlayerDamage" }],
            Triggers = [new RuleNode { Type = "TTriggerOnItemUsed" }],
            Groups = [new RuleNode { Type = "TSpawnGroup", RandomWeight = 5 }],
            Filters = [new RuleNode { Type = "TSpawnFilterQuery" }],
            Behaviors = [new RuleNode { Type = "TSpawnBehaviorAllowDuplicates", AllowDuplicates = true }],
            Prerequisites = [new RuleNode { Type = "TPrerequisiteRun" }],
            Attributes = new Dictionary<string, RuleNode?>
            {
                ["Tiny"] = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(1.0) }
            },
            ExtensionData = new Dictionary<string, JsonElement>
            {
                ["CustomExtra"] = JsonSerializer.SerializeToElement("hello")
            }
        };

        string json = JsonSerializer.Serialize(original, GameDatabaseLoader.JsonOptions);
        var roundTripped = JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions);

        Assert.NotNull(roundTripped);
        Assert.Equal("TActionCardModifyAttribute", roundTripped!.Type);
        Assert.Equal("id-1", roundTripped.Id);
        Assert.Equal(["id-a", "id-b"], roundTripped.Ids);
        Assert.Equal(1.5, roundTripped.MinValue);
        Assert.Equal(9.5, roundTripped.MaxValue);
        Assert.Equal(3.25, roundTripped.DefaultValue);
        Assert.Equal(4.5, roundTripped.Amount);
        Assert.Equal(6.75, roundTripped.ComparisonAmount);
        Assert.Equal(0.35, roundTripped.UpgradeChance);
        Assert.Equal(12, roundTripped.RandomWeight);
        Assert.Equal(5, roundTripped.CurrentDay);
        Assert.Equal(3, roundTripped.CurrentHour);
        Assert.Equal(2500, roundTripped.DurationInMs);
        Assert.Equal(7, roundTripped.Level);
        Assert.Equal(8, roundTripped.NewLevel);
        Assert.Equal(2, roundTripped.SpawnCount);
        Assert.Equal("DamageAmount", roundTripped.AttributeType);
        Assert.Equal("AmmoMax", roundTripped.CardAttributeType);
        Assert.Equal("ShieldApplyAmount", roundTripped.AttributeChanged);
        Assert.Equal("BurnApplyAmount", roundTripped.Attribute);
        Assert.Equal("PoisonApplyAmount", roundTripped.AttributeOther);
        Assert.Equal("HealthMax", roundTripped.PlayerAttributeType);
        Assert.Equal("Add", roundTripped.Operation);
        Assert.Equal("GreaterThanOrEqual", roundTripped.ComparisonOperator);
        Assert.Equal("LessThan", roundTripped.Comparison);
        Assert.Equal("Any", roundTripped.Operator);
        Assert.Equal("SelfHand", roundTripped.TargetSection);
        Assert.Equal("LeftMostCard", roundTripped.TargetMode);
        Assert.Equal("TriggerSource", roundTripped.Origin);
        Assert.Equal("UntilEndOfCombat", roundTripped.DurationType);
        Assert.Equal("Gain", roundTripped.ChangeType);
        Assert.Equal("Victory", roundTripped.CombatOutcome);
        Assert.Equal("PVP", roundTripped.CombatType);
        Assert.Equal("Random", roundTripped.SelectionMethod);
        Assert.Equal("Free", roundTripped.RerollType);
        Assert.Equal("Replace", roundTripped.SpawnMode);
        Assert.Equal("Item", roundTripped.CardType);
        Assert.Equal("Fiery", roundTripped.Enchantment);
        Assert.Equal("Diamond", roundTripped.UpgradeToTier);
        Assert.Equal("Gold", roundTripped.TargetTier);
        Assert.Equal("monster-1", roundTripped.MonsterTemplateId);
        Assert.Equal("Same", roundTripped.OwnerComparison);
        Assert.Equal("Self", roundTripped.TriggerEffectOwner);
        Assert.Equal("enc-1", roundTripped.EncounterId);
        Assert.Equal("Standard", roundTripped.GameMode);
        Assert.Equal("Win", roundTripped.Outcome);

        // 验证全部 16 个 tri-state bool? 位域无错位
        Assert.True(roundTripped.IsNot);
        Assert.False(roundTripped.ExcludeSelf);
        Assert.True(roundTripped.IncludeOrigin);
        Assert.False(roundTripped.IncludeCommon);
        Assert.True(roundTripped.IsActive);
        Assert.False(roundTripped.Distinct);
        Assert.True(roundTripped.IsSameAsPlayerHero);
        Assert.Null(roundTripped.ExcludeFusion);
        Assert.False(roundTripped.PreventOverride);
        Assert.True(roundTripped.InheritEnchantment);
        Assert.False(roundTripped.AllowDuplicates);
        Assert.True(roundTripped.AllowPlayerDuplicates);
        Assert.False(roundTripped.ForceNative);
        Assert.True(roundTripped.IgnoreHero);
        Assert.False(roundTripped.IgnoreTierTable);
        Assert.True(roundTripped.Inherits);

        // 验证多态字段 & Raw* 按需物化
        Assert.Equal(42.5, roundTripped.GetValueNode(GameDatabaseLoader.JsonOptions)?.GetFixedNumericValue());
        Assert.Equal(15.0, roundTripped.GetFixedComparisonValue());
        Assert.Equal(10.0, roundTripped.GetFixedCurrentValue());
        Assert.Equal(7.0, roundTripped.GetFixedPreviousValue());
        Assert.Equal("TFixedValue", roundTripped.GetPreviousValueNode(GameDatabaseLoader.JsonOptions)?.Type);
        Assert.Single(roundTripped.GetConditionList(GameDatabaseLoader.JsonOptions));
        Assert.Null(roundTripped.GetSingleCondition(GameDatabaseLoader.JsonOptions));
        Assert.Equal("ConstraintCardType", roundTripped.GetSingleConstraint(GameDatabaseLoader.JsonOptions)?.Type);
        Assert.True(roundTripped.RawConditionsElement.HasValue);
        Assert.Equal(JsonValueKind.Array, roundTripped.RawConditionsElement!.Value.ValueKind);
        Assert.True(roundTripped.RawConstraintsElement.HasValue);
        Assert.Equal(JsonValueKind.Object, roundTripped.RawConstraintsElement!.Value.ValueKind);

        var enchs = roundTripped.GetWeightedEnchantments();
        Assert.Equal(2, enchs.Count);
        Assert.Equal(("Fiery", 1.0), enchs[0]);
        Assert.Equal(("Heavy", 2.5), enchs[1]);

        Assert.True(SocketPlacementHelper.TryParseMusicNote(roundTripped.MusicNote, out int noteIdx));
        Assert.Equal(3, noteIdx);

        var selRules = roundTripped.GetSelectionContextRulesData();
        Assert.NotNull(selRules);
        Assert.True(selRules!.CanSelectMultiple);
        Assert.False(selRules.SelectionIsFree);
        Assert.Equal(3, selRules.MaxSelections);

        Assert.Equal("Multiply", roundTripped.Modifier?.ModifyMode);
        Assert.False(roundTripped.Modifier?.ShouldRound);
        Assert.Equal(2.0, roundTripped.Modifier?.Value?.GetFixedNumericValue());
        Assert.Equal(1.0, roundTripped.Attributes?["Tiny"]?.GetFixedNumericValue());
        Assert.Equal("hello", roundTripped.ExtensionData?["CustomExtra"].GetString());
    }

    [Fact]
    public void GameDatabaseLoader_SinglePassMatchesDiagnosticAudit_AndRetainsZeroRawJsonElements()
    {
        string dbPath = TestDataLocator.ResolveGameDataDbPath();
        string zhPath = TestDataLocator.ResolveZhCnPath();

        var fastRepo = GameDatabaseLoader.Load(dbPath, zhPath, auditJsonTypes: false);
        var auditRepo = GameDatabaseLoader.Load(dbPath, zhPath, auditJsonTypes: true);

        Assert.Empty(fastRepo.UnknownRuleTypes);
        Assert.Empty(auditRepo.UnknownRuleTypes);
        Assert.True(
            fastRepo.ObservedRuleTypes.SetEquals(auditRepo.ObservedRuleTypes),
            $"单遍 ObservedRuleTypes({fastRepo.ObservedRuleTypes.Count}) 与诊断模式({auditRepo.ObservedRuleTypes.Count}) 必须完全一致。");

        // 反射验证 21.9 万 RuleNode 内部槽位中，除 225 个 SelectionContextRules.ExtensionData 字典外，无任何 Raw* JsonElement 残留
        var slot0F = typeof(RuleNode).GetField("_slot0", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var slot1F = typeof(RuleNode).GetField("_slot1", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var slot2F = typeof(RuleNode).GetField("_slot2", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var overflowF = typeof(RuleNode).GetField("_overflow", BindingFlags.NonPublic | BindingFlags.Instance)!;

        int leakedJsonElements = 0;
        var visited = new HashSet<RuleNode>(ReferenceEqualityComparer.Instance);
        void Inspect(RuleNode? n)
        {
            if (n == null || !visited.Add(n)) return;
            if (slot0F.GetValue(n) is JsonElement) leakedJsonElements++;
            if (slot1F.GetValue(n) is JsonElement) leakedJsonElements++;
            if (slot2F.GetValue(n) is JsonElement) leakedJsonElements++;
            if (overflowF.GetValue(n) is Array arr)
            {
                foreach (var entry in arr)
                {
                    var valField = entry.GetType().GetField("Value");
                    if (valField?.GetValue(entry) is JsonElement) leakedJsonElements++;
                }
            }
            Inspect(n.GetValueNode(GameDatabaseLoader.JsonOptions));
            Inspect(n.GetComparisonValueNode(GameDatabaseLoader.JsonOptions));
            Inspect(n.GetSingleCondition(GameDatabaseLoader.JsonOptions));
            foreach (var c in n.GetConditionList(GameDatabaseLoader.JsonOptions)) Inspect(c);
            Inspect(n.GetSingleConstraint(GameDatabaseLoader.JsonOptions));
            foreach (var c in n.GetConstraintList(GameDatabaseLoader.JsonOptions)) Inspect(c);
            Inspect(n.Target);
            Inspect(n.Subject);
            Inspect(n.SpawnContext);
            if (n.Groups != null) foreach (var g in n.Groups) Inspect(g);
            if (n.Filters != null) foreach (var f in n.Filters) Inspect(f);
        }

        foreach (var card in fastRepo.CardsById.Values)
        {
            foreach (var ab in card.Abilities.Values) { Inspect(ab.Trigger); Inspect(ab.Action); }
            foreach (var au in card.Auras.Values) Inspect(au.Action);
            if (card.Enchantments != null)
            {
                foreach (var e in card.Enchantments.Values)
                {
                    foreach (var ab in e.Abilities.Values) { Inspect(ab.Trigger); Inspect(ab.Action); }
                    foreach (var au in e.Auras.Values) Inspect(au.Action);
                }
            }
            Inspect(card.SelectionContext?.SpawnContext);
        }

        Assert.True(visited.Count > 100_000, $"应遍历超 10 万规则节点，实际 {visited.Count}");
        Assert.Equal(0, leakedJsonElements);
    }

    [Fact]
    public void CardPatchDefinition_CloneRoundTrip_PreservesCompiledRuleNodes()
    {
        var repo = Repo.Value;
        // 选取同时具备复杂光环/技能条件的原版物品进行深拷贝打补丁
        var src = repo.AlwaysSpawnableItems.First(c => c.Abilities.Count > 0 && c.Auras.Count > 0);
        var patch = new CardPatchDefinition
        {
            TargetTemplateId = src.Id,
            AttributeOverrides = new Dictionary<string, double> { ["DamageAmount"] = 777 }
        };

        var patched = patch.ApplyToTemplate(src, "test-mod");
        Assert.Equal(src.Abilities.Count, patched.Abilities.Count);
        Assert.Equal(src.Auras.Count, patched.Auras.Count);
        foreach (var (k, origAb) in src.Abilities)
        {
            Assert.True(patched.Abilities.TryGetValue(k, out var clonedAb));
            Assert.Equal(origAb.Action?.Type, clonedAb!.Action?.Type);
            Assert.Equal(
                origAb.Action?.GetValueNode(GameDatabaseLoader.JsonOptions)?.Type,
                clonedAb.Action?.GetValueNode(GameDatabaseLoader.JsonOptions)?.Type);
            Assert.Equal(
                origAb.Action?.GetValueNode(GameDatabaseLoader.JsonOptions)?.GetFixedNumericValue(),
                clonedAb.Action?.GetValueNode(GameDatabaseLoader.JsonOptions)?.GetFixedNumericValue());
        }
    }

    [Fact]
    public void AuraEngineAndTargetResolver_ParallelCombatsAreBitDeterministic_AndSandstormOverrideDoesNotLeak()
    {
        var repo = Repo.Value;

        // 1. 验证 AuraEngine 复用 RuleExecutionContext 时 sandstormActive 覆盖态不跨调用串扰
        var sandstormAuraCard = new CardTemplate
        {
            Id = "test_sandstorm_aura",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["DamageAmount"] = 10 },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["a1"] = new()
                {
                    Id = "a1",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Prerequisites =
                    [
                        new RuleNode
                        {
                            Type = "TPrerequisiteRun",
                            RawConditionsElement = JsonSerializer.SerializeToElement(new RuleNode
                            {
                                Type = "TRunConditionalSandstorm",
                                IsActive = true
                            })
                        }
                    ],
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "DamageAmount",
                        Operation = "Add",
                        RawValueNode = JsonSerializer.SerializeToElement(new RuleNode
                        {
                            Type = "TFixedValue",
                            RawValueNode = JsonSerializer.SerializeToElement(50.0)
                        }),
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    }
                }
            }
        };

        var p = new PlayerState("p1", "P1", HeroNames.Vanessa);
        var cardInst = new CardInstance(sandstormAuraCard, CardTier.Bronze);
        p.Hand.TryPlaceAtFirstContiguousEmptySlot(cardInst);

        // Call 1: sandstormActive = true -> 10 + 50 = 60
        AuraEngine.RecalculateAuras(p, null, RuleScope.InCombat, 1, 1, repo, null, timeMs: 0, sandstormActive: true);
        Assert.Equal(60.0, cardInst.GetAttribute("DamageAmount"), precision: 3);

        // Call 2: sandstormActive = null 且 timeMs = 0（未到沙暴） -> 必须回落为 10，绝不可串扰残留 true
        AuraEngine.RecalculateAuras(p, null, RuleScope.InCombat, 1, 1, repo, null, timeMs: 0, sandstormActive: null);
        Assert.Equal(10.0, cardInst.GetAttribute("DamageAmount"), precision: 3);

        // Call 3: sandstormActive = false 且 timeMs = 50000（已过沙暴点但显式关沙暴） -> 仍为 10
        AuraEngine.RecalculateAuras(p, null, RuleScope.InCombat, 1, 1, repo, null, timeMs: 50000, sandstormActive: false);
        Assert.Equal(10.0, cardInst.GetAttribute("DamageAmount"), precision: 3);

        // 2. 32 场并行模拟 vs 串行基线逐场完全一致（验证 ThreadStatic 栈池 + 共享只读 RuleNode 零竞态）
        var auraItems = repo.AlwaysSpawnableItems.Where(c => c.Auras.Count > 0).Take(40).ToList();
        var activeItems = repo.AlwaysSpawnableItems.Where(c => c.Abilities.Count > 0).Take(80).ToList();
        var skills = repo.AlwaysSpawnableSkills.Where(c => c.Auras.Count > 0 || c.Abilities.Count > 0).Take(40).ToList();

        PlayerState MakeBoard(string id, string hero, int seed)
        {
            var r = new Random(seed);
            var pl = new PlayerState(id, id, hero) { Day = 9, Hour = 5 };
            pl.Attributes["HealthMax"] = 2000;
            pl.CurrentHealth = 2000;
            for (int k = 0; k < 20; k++)
            {
                var pool = (k % 2 == 0) ? auraItems : activeItems;
                var inst = new CardInstance(pool[r.Next(pool.Count)], CardTier.Gold);
                pl.Hand.TryPlaceAtFirstContiguousEmptySlot(inst);
            }
            for (int s = 0; s < 4; s++)
                pl.Skills.Add(new CardInstance(skills[r.Next(skills.Count)], CardTier.Gold));
            return pl;
        }

        const int FightCount = 32;
        var seqResults = new (string Winner, int Hp1, int Hp2, int Dur)[FightCount];
        for (int i = 0; i < FightCount; i++)
        {
            var res = CombatSimulator.Simulate(
                repo,
                MakeBoard("p1", HeroNames.Vanessa, 500 + i),
                MakeBoard("p2", HeroNames.Dooley, 800 + i),
                seed: 1200 + i,
                recordTimeline: false,
                recordEvents: false);
            seqResults[i] = (res.WinnerPlayerId, res.Player1RemainingHp, res.Player2RemainingHp, res.DurationMs);
        }

        var parResults = new (string Winner, int Hp1, int Hp2, int Dur)[FightCount];
        Parallel.For(0, FightCount, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var res = CombatSimulator.Simulate(
                repo,
                MakeBoard("p1", HeroNames.Vanessa, 500 + i),
                MakeBoard("p2", HeroNames.Dooley, 800 + i),
                seed: 1200 + i,
                recordTimeline: false,
                recordEvents: false);
            parResults[i] = (res.WinnerPlayerId, res.Player1RemainingHp, res.Player2RemainingHp, res.DurationMs);
        });

        for (int i = 0; i < FightCount; i++)
            Assert.Equal(seqResults[i], parResults[i]);
    }

    [Fact]
    public void TargetResolver_TargetingPriorities_SingleMultiAndChargeExclusion_WorkWithoutCrosstalk()
    {
        var repo = Repo.Value;
        var p = new PlayerState("p1", "P1", HeroNames.Vanessa);

        var cdWithAmmo = new CardInstance(new CardTemplate
        {
            Id = "cd_ammo", Type = "Item", Size = "Small", StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["CooldownMax"] = 4000, ["AmmoMax"] = 2 }
        });
        var cdNoAmmo = new CardInstance(new CardTemplate
        {
            Id = "cd_empty", Type = "Item", Size = "Small", StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["CooldownMax"] = 4000, ["AmmoMax"] = 2 }
        });
        cdNoAmmo.CurrentAmmo = 0;
        var passiveNoCd = new CardInstance(new CardTemplate
        {
            Id = "passive", Type = "Item", Size = "Small", StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["DamageAmount"] = 10 }
        });

        p.Hand.TryPlaceAtFirstContiguousEmptySlot(passiveNoCd);
        p.Hand.TryPlaceAtFirstContiguousEmptySlot(cdNoAmmo);
        p.Hand.TryPlaceAtFirstContiguousEmptySlot(cdWithAmmo);

        var ctx = new RuleExecutionContext(repo, RuleScope.InCombat, p, null, new Random(7))
        {
            SelfCard = passiveNoCd
        };
        ctx.ActiveExecution.ActionType = "TActionCardCharge";

        var randTarget = new RuleNode { Type = "TTargetCardRandom", TargetSection = "SelfHand" };

        // effectiveTake == 1: 必选 tier0 (cdWithAmmo)
        var pick1 = TargetResolver.ResolveCards(randTarget, ctx, maxCount: 1);
        Assert.Single(pick1);
        Assert.Same(cdWithAmmo, pick1[0]);

        // effectiveTake == 3: 先选 tier0 (cdWithAmmo) 再选 tier1 (cdNoAmmo)，绝不回落至 tier2 (passiveNoCd)
        var pick3 = TargetResolver.ResolveCards(randTarget, ctx, maxCount: 3);
        Assert.Equal(2, pick3.Count);
        Assert.Same(cdWithAmmo, pick3[0]);
        Assert.Same(cdNoAmmo, pick3[1]);

        // XMost + Haste: 优先有冷却的卡，LeftMost 应选中槽位更靠左的 cdNoAmmo（而非槽 0 无冷却的 passiveNoCd）
        ctx.ActiveExecution.ActionType = "TActionCardHaste";
        var xmostTarget = new RuleNode { Type = "TTargetCardXMost", TargetSection = "SelfHand", TargetMode = "LeftMostCard" };
        var leftPicked = TargetResolver.ResolveCards(xmostTarget, ctx);
        Assert.Single(leftPicked);
        Assert.Same(cdNoAmmo, leftPicked[0]);
    }
}
