using System.Diagnostics;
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
/// V4 奇境探险 / 版本乱战 / 禁忌卡牌灵魂缝合 BazaarCore 核心原语行为单测：
/// 1. 大厅独立突变词条「版本乱战 (version_chaos)」目录注册、冲突/积分与 Layer 1 零干扰；
/// 2. 多探险轮换池 dayPool 禁撞官方远征日 6/9/10、stageEffects/specialAction/bossType/customSellEffect/combatRules/shopRules 白名单与范围校验；
/// 3. 环形棋盘首尾相邻、2 卡去重与莫比乌斯环 400ms 首尾充能（CombatModifiers + EnableCircularBoard）；
/// 4. 1.0s 开局延迟发包齐爆 +45% 增幅（伤/盾/灼/毒全覆盖、窗外还原、每 8s 再蓄压爆发与 EnableLagBurst）；
/// 5. 3s CD 冷却过半 (>=50%) 多重触发 ×2（<50% 不触发、带熔断保护与 TriggerHalfChargedMulticast）；
/// 6. Boss 战中每 2s 临时换玩家 2 卡（同宽/混合宽度零重叠且严守局外 originalP1 零改动）+ Boss 自充 1000ms；
/// 7. 四维背包穿透共享（合法 Tags 并集严禁 Tiny + 核心四属性 50% 投影）与隔空代打（每 4s 随机代打背包主动卡）；
/// 8. 禁忌卡牌灵魂缝合（CompactCarrier / DualCore / MutantCatalyst 三配方、标签/附魔合规收口、战斗主动/被动/光环结算、克隆保真与 A↔B 自充能防死循环熔断）。
/// </summary>
public sealed class WonderlandExpeditionsCoreTests
{
    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)
           ?? throw new InvalidOperationException($"无法解析 RuleNode: {json}");

    private static CardTemplate MakeItemTemplate(
        string id,
        string title,
        string size = "Small",
        double cooldownMs = 4000,
        double damage = 0,
        double shield = 0,
        double burn = 0,
        double poison = 0,
        List<string>? tags = null,
        Dictionary<string, AbilityDefinition>? abilities = null,
        Dictionary<string, AuraDefinition>? auras = null,
        List<CardMechanicAttachment>? customMechanics = null,
        Dictionary<string, EnchantmentData>? enchantments = null)
    {
        var attrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (cooldownMs > 0) attrs["CooldownMax"] = cooldownMs;
        if (damage > 0) attrs["DamageAmount"] = damage;
        if (shield > 0) attrs["ShieldApplyAmount"] = shield;
        if (burn > 0) attrs["BurnApplyAmount"] = burn;
        if (poison > 0) attrs["PoisonApplyAmount"] = poison;

        var abMap = abilities ?? new Dictionary<string, AbilityDefinition>();
        if (abilities == null)
        {
            int abIdx = 0;
            if (damage > 0)
            {
                abMap[abIdx.ToString()] = new AbilityDefinition
                {
                    Id = $"{id}_dmg",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                };
                abIdx++;
            }
            if (shield > 0)
            {
                abMap[abIdx.ToString()] = new AbilityDefinition
                {
                    Id = $"{id}_shd",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                };
                abIdx++;
            }
            if (burn > 0)
            {
                abMap[abIdx.ToString()] = new AbilityDefinition
                {
                    Id = $"{id}_brn",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = ParseNode("""{"$type":"TActionPlayerBurnApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                };
                abIdx++;
            }
            if (poison > 0)
            {
                abMap[abIdx.ToString()] = new AbilityDefinition
                {
                    Id = $"{id}_psn",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = ParseNode("""{"$type":"TActionPlayerPoisonApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                };
            }
        }

        return new CardTemplate
        {
            Id = id,
            Version = "mod:v4-test",
            Type = "Item",
            InternalName = title,
            StartingTier = "Bronze",
            Size = size,
            Heroes = ["Vanessa"],
            Tags = tags ?? ["Weapon"],
            Attributes = attrs,
            Abilities = abMap,
            Auras = auras ?? new Dictionary<string, AuraDefinition>(),
            CustomMechanics = customMechanics,
            Enchantments = enchantments,
            Localization = new LocalizationBlock { Title = new LocalizedText { Text = title } }
        };
    }

    private static PlayerState MakePlayer(string id, int hp = 2000, int unlockedSlots = 10)
        => new(id, id, "Vanessa", initialHealthMax: hp, unlockedHandSlots: unlockedSlots);

    private static ModPackage BuildBaseValidMod(string modId = "v4-test-mod")
    {
        var pkg = new ModPackage
        {
            RootDirectory = string.Empty,
            Manifest = new ModManifest
            {
                Id = modId,
                Name = "V4 探险校验包",
                Version = "1.0.0",
                Author = "v4-core",
                Scope = "singleplayer-only"
            }
        };
        pkg.Cards.Add(new CustomCardDefinition
        {
            CustomId = $"{modId}:anchor-item",
            Type = "Item",
            TitleZh = "版本定格锚",
            DescZh = "保护最右侧物品免疫版本切换。",
            Size = "Small",
            StartingTier = "Bronze",
            Heroes = ["Vanessa"],
            Tags = ["Relic"],
            Attributes = new Dictionary<string, double> { ["CooldownMax"] = 5000, ["ShieldApplyAmount"] = 10 },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                }
            }
        });
        return pkg;
    }

    [Fact]
    public void MutatorCatalog_VersionChaos_RegisteredWithMetadataAndZeroLayer1Collision()
    {
        Assert.Equal("version_chaos", MutatorCatalog.VersionChaos);
        Assert.True(MutatorCatalog.ById.TryGetValue(MutatorCatalog.VersionChaos, out var meta));
        Assert.NotNull(meta);
        Assert.Equal("版本乱战", meta!.NameZh);
        Assert.Contains("版本定格锚", meta.DescZh);
        Assert.Contains("黄金怀旧日", meta.DescZh);
        Assert.Null(meta.ConflictGroup);
        Assert.True(meta.ScoreMultiplierDelta > 0);
        Assert.True(meta.Parameters.TryGetValue("goldenNostalgiaChance", out double chance));
        Assert.Equal(0.20, chance, 6);

        // 确认可与其他常见突变词条自由共存且完全不触碰 Layer 1 特殊模式枚举
        var normalized = MutatorCatalog.NormalizeAndResolveConflicts([MutatorCatalog.VersionChaos, MutatorCatalog.TurboFrenzy]);
        Assert.Contains(MutatorCatalog.VersionChaos, normalized);
        Assert.Contains(MutatorCatalog.TurboFrenzy, normalized);
        Assert.True(MutatorCatalog.All.Count <= MutatorCatalog.MaxSelectedMutators);
    }

    [Fact]
    public void ModValidator_DayPool_StageEffects_BossTypes_SellEffects_AndRulesBounds()
    {
        // 1. 合法多探险配置：forcedDay=0 + 合法 dayPool（不含 6/9/10）+ PoolGhostBoss 免填静态怪 + ShrinkAllHandItems + 全部 5 个 V15 新操作
        var validPkg = BuildBaseValidMod("v4-valid");
        validPkg.Cards[0].CustomSellEffect = "ShrinkAllHandItems";
        validPkg.Events.Add(new CustomEventDefinition
        {
            EventId = "v4-valid:ev-ghost-boss",
            EventType = "CombatEncounter",
            TitleZh = "幽灵试炼首领",
            DescZh = "与经过历史版本扰动的池中幽灵交锋。",
            BossType = "PoolGhostBoss",
            BossHpMultiplier = 1.25,
            StageEffects = ["UpperYellowFog", "OpeningLagOverlay"],
            SpecialAction = "LockHandUntilPvp",
            CombatRules = new EncounterCombatRules
            {
                OpeningLagBurstMs = 1000,
                OpeningLagPlayerBoostPct = 45,
                BossSwapPlayerIntervalMs = 2000,
                BossSwapChargeMs = 1000,
                PoolGhostDayOffset = 1,
                PoolGhostRandomizeHistorical = true,
                CircularBoardTrial = true,
                HalfChargedMulticastIntervalMs = 3000
            },
            ShopRules = new EncounterShopRules
            {
                FilterTagChoicePool = ["Weapon", "Tech"],
                BlindBoxCards = true,
                FreeRerolls = 2,
                DiscountPct = 25,
                PurchaseDirectToStash = true,
                PreRollHistoricalRevisions = true,
                CrossHeroRatio = 0.5
            }
        });
        validPkg.ReplacementSets.Add(new CustomReplacementSetDefinition
        {
            SetId = "v4-valid:set-wonderland",
            EntranceEncounterId = "v4-valid:ev-ghost-boss",
            ForcedDay = 0,
            DayPool = [4, 7, 8, 11, 12],
            ScheduleMode = "RotatingExpeditionPool",
            Weight = 1.5,
            OncePerRun = true,
            StageEffects = ["RetroSepiaFilter", "BlindBoxCards"],
            ForcedHour = 3,
            Slot = 1,
            Hours = new Dictionary<int, List<CustomReplacementSetEntry>>
            {
                [3] = [new CustomReplacementSetEntry { TemplateId = "v4-valid:ev-ghost-boss", ExpectedType = "CombatEncounter" }]
            }
        });

        var (_, validIssues, validRejected) = ModValidator.ValidateAndSort([validPkg], Repo);
        var validErrors = validIssues.Where(i => i.Severity == ModValidationSeverity.Error).ToList();
        Assert.Empty(validErrors);
        Assert.Empty(validRejected);

        // 2. 非法 dayPool 含 Day 6 / 9 / 10 + 非法 stageEffects / specialAction / combatRules / shopRules 越界必须全部报 Error 拦停
        var badPkg = BuildBaseValidMod("v4-bad");
        badPkg.Cards[0].CustomSellEffect = "UnknownSellPrimitive";
        badPkg.Events.Add(new CustomEventDefinition
        {
            EventId = "v4-bad:ev-bad",
            EventType = "CombatEncounter",
            TitleZh = "越界事件",
            DescZh = "用于验证非法参数拦截。",
            BossType = "InvalidBossType",
            StageEffects = ["NotARealStageEffect"],
            SpecialAction = "NotARealSpecialAction",
            CombatRules = new EncounterCombatRules
            {
                OpeningLagBurstMs = 5000,         // 超出 0..3000
                OpeningLagPlayerBoostPct = 350,   // 超出 0..200
                BossSwapPlayerIntervalMs = 20000, // 超出 0..15000
                BossSwapChargeMs = 9000,          // 超出 0..5000
                PoolGhostDayOffset = 5,           // 超出 -2..3
                HalfChargedMulticastIntervalMs = 25000
            },
            ShopRules = new EncounterShopRules
            {
                DiscountPct = 95,                 // 超出 0..80
                CrossHeroRatio = 1.5              // 超出 0..1
            }
        });
        badPkg.ReplacementSets.Add(new CustomReplacementSetDefinition
        {
            SetId = "v4-bad:set-conflict",
            ForcedDay = 0,
            DayPool = [4, 6, 9, 10],
            ScheduleMode = "BogusSchedule",
            Weight = 0,
            StageEffects = ["BogusFx"],
            ForcedHour = 3,
            Slot = 1,
            Hours = new Dictionary<int, List<CustomReplacementSetEntry>>
            {
                [3] = [new CustomReplacementSetEntry { TemplateId = "v4-bad:ev-bad", ExpectedType = "CombatEncounter" }]
            }
        });

        var (_, badIssues, badRejected) = ModValidator.ValidateAndSort([badPkg], Repo);
        Assert.Contains("v4-bad", badRejected);
        Assert.Contains(badIssues, i => i.Code == "REPLACEMENT_SET_DAY_POOL_CONFLICT");
        Assert.Contains(badIssues, i => i.Code == "REPLACEMENT_SET_INVALID_SCHEDULE_MODE");
        Assert.Contains(badIssues, i => i.Code == "REPLACEMENT_SET_INVALID_WEIGHT");
        Assert.Contains(badIssues, i => i.Code == "INVALID_STAGE_EFFECT");
        Assert.Contains(badIssues, i => i.Code == "INVALID_SPECIAL_ACTION");
        Assert.Contains(badIssues, i => i.Code == "INVALID_COMBAT_RULE_RANGE");
        Assert.Contains(badIssues, i => i.Code == "INVALID_SHOP_RULE_RANGE");
        Assert.Contains(badIssues, i => i.Code == "UNKNOWN_BOSS_TYPE");
        Assert.Contains(badIssues, i => i.Code == "UNKNOWN_CUSTOM_SELL_EFFECT");

        // 3. 验证 5 个新增 V15 沙盒机制操作在静态审计中全部合法通过
        var mech = new MechanicDefinition
        {
            Id = "v4-valid:all-five-ops",
            NameZh = "奇境五原语合集",
            Hooks =
            [
                new MechanicHookDefinition
                {
                    Hook = "OnFightStart",
                    Steps =
                    [
                        new MechanicStep { Op = "ProjectStashToHand", Value = new MechanicValueExpr { Const = 0.5 } },
                        new MechanicStep { Op = "ProxyFireStashCard", IntervalMs = new MechanicValueExpr { Const = 4000 } },
                        new MechanicStep { Op = "TriggerHalfChargedMulticast", IntervalMs = new MechanicValueExpr { Const = 3000 } },
                        new MechanicStep { Op = "EnableCircularBoard", Amount = new MechanicValueExpr { Const = 400 } },
                        new MechanicStep { Op = "EnableLagBurst", DelayMs = new MechanicValueExpr { Const = 1000 }, Amount = new MechanicValueExpr { Const = 45 }, IntervalMs = new MechanicValueExpr { Const = 8000 } }
                    ]
                }
            ]
        };
        var mechIssues = new List<ModValidationIssue>();
        MechanicSandboxInterpreter.ValidateStatic(mech, "v4-valid", mechIssues);
        Assert.DoesNotContain(mechIssues, i => i.Severity == ModValidationSeverity.Error);
    }

    [Fact]
    public void CircularBoard_HeadTailAdjacency_TwoCardDedup_AndMobiusRing400msCharge()
    {
        // 1. BoardGrid 层纯几何验证：3 卡环形首尾相邻 + 2 卡去重
        var grid = new BoardGrid(1023);
        var cardA = new CardInstance(MakeItemTemplate("circ_a", "首卡A", cooldownMs: 2000, damage: 10), CardTier.Bronze) { StartSlot = 0 };
        var cardB = new CardInstance(MakeItemTemplate("circ_b", "中卡B", cooldownMs: 5000, shield: 5), CardTier.Bronze) { StartSlot = 1 };
        var cardC = new CardInstance(MakeItemTemplate("circ_c", "尾卡C", cooldownMs: 6000, shield: 15), CardTier.Bronze) { StartSlot = 2 };
        grid.Cards.AddRange([cardA, cardB, cardC]);

        Assert.Null(grid.GetLeftNeighbor(cardA));
        Assert.Null(grid.GetRightNeighbor(cardC));

        grid.IsCircular = true;
        Assert.Same(cardC, grid.GetLeftNeighbor(cardA));
        Assert.Same(cardA, grid.GetRightNeighbor(cardC));
        Assert.Same(cardA, grid.GetLeftNeighbor(cardB));
        Assert.Same(cardC, grid.GetRightNeighbor(cardB));

        // 2 卡环形棋盘 GetNeighbors 严格去重，不把 B 返回两次
        var twoGrid = new BoardGrid(1023) { IsCircular = true };
        var tA = new CardInstance(MakeItemTemplate("two_a", "甲", cooldownMs: 3000), CardTier.Bronze) { StartSlot = 0 };
        var tB = new CardInstance(MakeItemTemplate("two_b", "乙", cooldownMs: 3000), CardTier.Bronze) { StartSlot = 1 };
        twoGrid.Cards.AddRange([tA, tB]);
        var neighborsOfA = twoGrid.GetNeighbors(tA).ToList();
        Assert.Single(neighborsOfA);
        Assert.Same(tB, neighborsOfA[0]);

        // 2. 真实 CombatSimulator 行为验证：尾卡 C 仅在相邻物品触发时加 50 盾；仅首卡 A 具备主动冷却
        var adjWatcherAbilities = new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new()
            {
                Id = "adj_shield",
                Trigger = ParseNode("""{"$type":"TTriggerOnItemUsed","Subject":{"$type":"TTargetCardPositional","Origin":"Self","TargetMode":"Neighbor","IncludeOrigin":false}}"""),
                Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
            }
        };
        var tplA = MakeItemTemplate("sim_circ_a", "首卡脉冲", cooldownMs: 2000, damage: 10);
        var tplB = MakeItemTemplate("sim_circ_b", "中卡隔板", cooldownMs: 0);
        var tplC = MakeItemTemplate("sim_circ_c", "尾卡监听", cooldownMs: 6000, shield: 50, abilities: adjWatcherAbilities);

        PlayerState BuildSide()
        {
            var p = MakePlayer("p1", hp: 2000);
            var a = new CardInstance(tplA, CardTier.Bronze) { StartSlot = 0 };
            var b = new CardInstance(tplB, CardTier.Bronze) { StartSlot = 1 };
            var c = new CardInstance(tplC, CardTier.Bronze) { StartSlot = 2 };
            p.Hand.Cards.AddRange([a, b, c]);
            return p;
        }

        var dummyOpp1 = MakePlayer("p2", hp: 2000);
        var linearRes = CombatSimulator.Simulate(
            Repo, BuildSide(), dummyOpp1, seed: 42, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { P1CircularBoard = false, MaxDurationMsOverride = 3500 },
            sandstormEnabled: false);

        var dummyOpp2 = MakePlayer("p2", hp: 2000);
        var circularRes = CombatSimulator.Simulate(
            Repo, BuildSide(), dummyOpp2, seed: 42, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { P1CircularBoard = true, P1CircularAdjacentChargeMs = 400, MaxDurationMsOverride = 3500 },
            sandstormEnabled: false);

        // 非环形：A 在 2000ms 开火时与 C 不相邻，C 零触发（0 护盾）
        Assert.Equal(0, linearRes.Events.Count(e => e.Type == CombatEventType.ShieldApplied && e.SourcePlayerId == "p1"));
        // 环形 + 莫比乌斯环 400ms：A 开火时跨首尾触发 C 的相邻加盾，并给首尾各充能 400ms
        Assert.True(circularRes.Events.Any(e => e.Type == CombatEventType.ShieldApplied && e.SourcePlayerId == "p1" && e.Value >= 50),
            "开启环形棋盘后，最左卡 A 开火必须触发最右卡 C 的相邻技能并获得护盾。");
        var chargeEvents = circularRes.Events.Where(e => e.Type == CombatEventType.ChargeApplied && e.Value == 400).ToList();
        Assert.True(chargeEvents.Count >= 2, $"莫比乌斯环应至少给首尾 2 件物品各充能 400ms，实际 ChargeApplied(400ms) 数={chargeEvents.Count}");
    }

    [Fact]
    public void OpeningLagBurst_BoostsAllFourOutputsInWindow_NormalOutside_AndPeriodic8sReburst()
    {
        // 1000ms 冷却全能卡（50ms 步进下分别在 t=950, 1950, ..., 8950ms 开火）：
        // t=950ms 命中开局 1s 窗口(+45%)，t=1950ms 在窗外(原值)，t=8950ms 命中每 8s 再蓄压窗口 [8000,9000](+45%)
        var omniTpl = MakeItemTemplate("lag_omni", "延迟齐爆测试仪", cooldownMs: 1000, damage: 100, shield: 100, burn: 20, poison: 20);
        var p1 = MakePlayer("p1", hp: 5000);
        p1.Hand.Cards.Add(new CardInstance(omniTpl, CardTier.Bronze) { StartSlot = 0 });
        var p2 = MakePlayer("p2", hp: 5000);

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 7, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers
            {
                P1OpeningLagBurstMs = 1000,
                P1OpeningLagBoostPct = 45.0,
                P1PeriodicLagBurstIntervalMs = 8000,
                MaxDurationMsOverride = 9500
            },
            sandstormEnabled: false);

        // 首轮开火（t <= 1000ms）：全部享受 +45% 增幅（100->145, 20->29）
        var dmg1 = res.Events.First(e => e.Type == CombatEventType.DamageApplied && e.TimeMs <= 1000 && e.SourcePlayerId == "p1");
        var shd1 = res.Events.First(e => e.Type == CombatEventType.ShieldApplied && e.TimeMs <= 1000 && e.SourcePlayerId == "p1");
        var brn1 = res.Events.First(e => e.Type == CombatEventType.BurnApplied && e.TimeMs <= 1000 && e.SourcePlayerId == "p1");
        var psn1 = res.Events.First(e => e.Type == CombatEventType.PoisonApplied && e.TimeMs <= 1000 && e.SourcePlayerId == "p1");
        Assert.Equal(145, dmg1.Value);
        Assert.Equal(145, shd1.Value);
        Assert.Equal(29, brn1.Value);
        Assert.Equal(29, psn1.Value);

        // 第二轮开火（t 在 1500..2500ms 窗外）：精确回归无增幅原值（100 / 20）
        var dmg2 = res.Events.First(e => e.Type == CombatEventType.DamageApplied && e.TimeMs > 1000 && e.TimeMs <= 2500 && e.SourcePlayerId == "p1");
        var shd2 = res.Events.First(e => e.Type == CombatEventType.ShieldApplied && e.TimeMs > 1000 && e.TimeMs <= 2500 && e.SourcePlayerId == "p1");
        var brn2 = res.Events.First(e => e.Type == CombatEventType.BurnApplied && e.TimeMs > 1000 && e.TimeMs <= 2500 && e.SourcePlayerId == "p1");
        var psn2 = res.Events.First(e => e.Type == CombatEventType.PoisonApplied && e.TimeMs > 1000 && e.TimeMs <= 2500 && e.SourcePlayerId == "p1");
        Assert.Equal(100, dmg2.Value);
        Assert.Equal(100, shd2.Value);
        Assert.Equal(20, brn2.Value);
        Assert.Equal(20, psn2.Value);

        // 每 8s 周期再蓄压 1s 窗口（[8000, 9000]）：再次获得 +45% 增幅
        var dmgReburst = res.Events.First(e => e.Type == CombatEventType.DamageApplied && e.TimeMs >= 8000 && e.TimeMs <= 9000 && e.SourcePlayerId == "p1");
        Assert.Equal(145, dmgReburst.Value);

        // 验证通过 V15 EnableLagBurst 机制原语也能在 OnFightStart 动态激活同等增幅
        var lagMech = new MechanicDefinition
        {
            Id = "v4-test:lag-box",
            NameZh = "延迟发包盒",
            Hooks =
            [
                new MechanicHookDefinition
                {
                    Hook = "OnFightStart",
                    Steps = [new MechanicStep { Op = "EnableLagBurst", DelayMs = new MechanicValueExpr { Const = 1000 }, Amount = new MechanicValueExpr { Const = 45 }, IntervalMs = new MechanicValueExpr { Const = 8000 } }]
                }
            ]
        };
        var mechTpl = MakeItemTemplate("lag_box_card", "延迟发包盒", cooldownMs: 1000, damage: 100,
            customMechanics: [new CardMechanicAttachment { MechanicId = lagMech.Id }]);
        var mp1 = MakePlayer("p1", hp: 5000);
        mp1.Hand.Cards.Add(new CardInstance(mechTpl, CardTier.Bronze) { StartSlot = 0 });
        var mp2 = MakePlayer("p2", hp: 5000);
        var mechRes = CombatSimulator.Simulate(
            Repo, mp1, mp2, seed: 7, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 2500 },
            sandstormEnabled: false,
            mechanicDefinitionsOverride: new Dictionary<string, MechanicDefinition> { [lagMech.Id] = lagMech });
        Assert.Equal(145, mechRes.Events.First(e => e.Type == CombatEventType.DamageApplied && e.TimeMs <= 1000).Value);
        Assert.Equal(100, mechRes.Events.First(e => e.Type == CombatEventType.DamageApplied && e.TimeMs > 1000 && e.TimeMs <= 2500).Value);
    }

    [Fact]
    public void HalfChargedMulticast_FiresDoubleOnlyWhenAtLeastHalfCooldown()
    {
        // Case A：6000ms 物品在 t=3000ms 恰好达到 50% 冷却进度 -> 立即触发额外 ×2 多重释放（t=3000 & t=3250）
        var cd6Tpl = MakeItemTemplate("hc_6s", "六秒重炮", cooldownMs: 6000, damage: 30);
        var p1a = MakePlayer("p1", hp: 2000);
        p1a.Hand.Cards.Add(new CardInstance(cd6Tpl, CardTier.Bronze) { StartSlot = 0 });
        var resA = CombatSimulator.Simulate(
            Repo, p1a, MakePlayer("p2", hp: 2000), seed: 11, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { P1HalfChargedMulticastIntervalMs = 3000, MaxDurationMsOverride = 4000 },
            sandstormEnabled: false);

        var dmgEventsA = resA.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.SourcePlayerId == "p1").ToList();
        Assert.Equal(2, dmgEventsA.Count);
        Assert.Equal(3000, dmgEventsA[0].TimeMs);
        Assert.Equal(3250, dmgEventsA[1].TimeMs);
        Assert.Equal(60, dmgEventsA.Sum(e => e.Value));

        // Case B：8000ms 物品在 t=3000ms 进度仅 37.5% (<50%) -> 4000ms 前零触发；t=6000ms 时达 75% -> 触发 ×2
        var cd8Tpl = MakeItemTemplate("hc_8s", "八秒巨炮", cooldownMs: 8000, damage: 30);
        var p1b = MakePlayer("p1", hp: 2000);
        p1b.Hand.Cards.Add(new CardInstance(cd8Tpl, CardTier.Bronze) { StartSlot = 0 });
        var resB = CombatSimulator.Simulate(
            Repo, p1b, MakePlayer("p2", hp: 2000), seed: 11, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { P1HalfChargedMulticastIntervalMs = 3000, MaxDurationMsOverride = 6500 },
            sandstormEnabled: false);

        var dmgBefore5000 = resB.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs < 5000).ToList();
        Assert.Empty(dmgBefore5000);
        var dmgAt6000 = resB.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.TimeMs >= 6000 && e.TimeMs <= 6300).ToList();
        Assert.Equal(2, dmgAt6000.Count);
    }

    [Fact]
    public void BossSwapPlayerItems_SwapsInCombatWithoutMutatingOriginal_AndChargesBoss1000ms()
    {
        var p1 = MakePlayer("p1", hp: 3000);
        var c0 = new CardInstance(MakeItemTemplate("sw_0", "小刃0", size: "Small", cooldownMs: 5000, damage: 10), CardTier.Bronze) { StartSlot = 0 };
        var c1 = new CardInstance(MakeItemTemplate("sw_1", "中盾1", size: "Medium", cooldownMs: 5000, shield: 10), CardTier.Bronze) { StartSlot = 1 };
        var c2 = new CardInstance(MakeItemTemplate("sw_2", "小镖2", size: "Small", cooldownMs: 5000, damage: 10), CardTier.Bronze) { StartSlot = 3 };
        p1.Hand.Cards.AddRange([c0, c1, c2]);

        var boss = MakePlayer("boss", hp: 3000);
        var b0 = new CardInstance(MakeItemTemplate("boss_0", "乱序魔方", size: "Medium", cooldownMs: 5000, damage: 15), CardTier.Bronze) { StartSlot = 0 };
        boss.Hand.Cards.Add(b0);

        var res = CombatSimulator.Simulate(
            Repo, p1, boss, seed: 123, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: true,
            modifiers: new CombatModifiers
            {
                BossSwapPlayerIntervalMs = 2000,
                BossSwapChargeMs = 1000,
                MaxDurationMsOverride = 4500
            },
            sandstormEnabled: false);

        // 1. 战中 t=2000ms 与 t=4000ms 产生换位事件
        var swapEvents = res.Events.Where(e => e.Detail == "BossSwapPlayerItems").ToList();
        Assert.True(swapEvents.Count >= 2, $"应至少触发 2 次 Boss 战中换位，实际={swapEvents.Count}");
        Assert.Equal(2000, swapEvents[0].TimeMs);

        // 2. Boss 在 t=2000ms 获得 1000ms 自充能
        var bossCharge = res.Events.FirstOrDefault(e => e.Type == CombatEventType.ChargeApplied && e.TimeMs == 2000 && e.Value == 1000);
        Assert.NotNull(bossCharge);

        // 3. 战中克隆棋盘保持合法无重叠不变量
        Assert.True(res.SimPlayer1.Hand.ValidateInvariants(out string invErr), $"换位后战中棋盘不变量损坏：{invErr}");

        // 4. 铁律校验：局外原玩家 originalP1 槽位 100% 零篡改！
        Assert.Equal(0, c0.StartSlot);
        Assert.Equal(1, c1.StartSlot);
        Assert.Equal(3, c2.StartSlot);
    }

    [Fact]
    public void FourDimensionalStash_ProjectsLegalTagsAndHalfMaxStats_AndProxyFiresStashCard()
    {
        var projMech = new MechanicDefinition
        {
            Id = "v4-test:stash-4d",
            NameZh = "四维背包穿透与隔空代打",
            Hooks =
            [
                new MechanicHookDefinition
                {
                    Hook = "OnFightStart",
                    Steps =
                    [
                        new MechanicStep { Op = "ProjectStashToHand", Value = new MechanicValueExpr { Const = 0.5 } },
                        new MechanicStep { Op = "ProxyFireStashCard", IntervalMs = new MechanicValueExpr { Const = 4000 } }
                    ]
                }
            ]
        };

        // 手牌：左卡(普通) + 中卡(挂四维背包机制) + 远端不相邻卡(槽位 5)
        var leftTpl = MakeItemTemplate("hand_l", "左邻剑", cooldownMs: 2000, damage: 10, shield: 10, burn: 2, poison: 2, tags: ["Tool"]);
        var midTpl = MakeItemTemplate("hand_m", "四维投影核心", cooldownMs: 2000, damage: 10, tags: ["Relic"],
            customMechanics: [new CardMechanicAttachment { MechanicId = projMech.Id }]);
        var farTpl = MakeItemTemplate("hand_far", "远端卡", cooldownMs: 5000, damage: 10, tags: ["Food"]);

        var p1 = MakePlayer("p1", hp: 3000);
        var leftCard = new CardInstance(leftTpl, CardTier.Bronze) { StartSlot = 0 };
        var midCard = new CardInstance(midTpl, CardTier.Bronze) { StartSlot = 1 };
        var farCard = new CardInstance(farTpl, CardTier.Bronze) { StartSlot = 5 };
        p1.Hand.Cards.AddRange([leftCard, midCard, farCard]);

        // 只读背包快照：含合法标签 Aquatic/Tech 与非法伪标签 Tiny，以及 40 伤 / 30 盾 / 20 灼 / 10 毒 + 主动开火伤害能力
        var stashItem = new CardInstance(
            MakeItemTemplate("stash_cannon", "仓库重炮", cooldownMs: 5000, damage: 40, shield: 30, burn: 20, poison: 10,
                tags: ["Aquatic", "Tech", "Tiny"]),
            CardTier.Bronze);
        p1.CombatStashSnapshot = [stashItem];

        var res = CombatSimulator.Simulate(
            Repo, p1, MakePlayer("p2", hp: 3000), seed: 99, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: true,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 4500 },
            sandstormEnabled: false,
            mechanicDefinitionsOverride: new Dictionary<string, MechanicDefinition> { [projMech.Id] = projMech });

        var simLeft = res.SimPlayer1.Hand.Cards.First(c => c.Template.Id == "hand_l");
        var simMid = res.SimPlayer1.Hand.Cards.First(c => c.Template.Id == "hand_m");
        var simFar = res.SimPlayer1.Hand.Cards.First(c => c.Template.Id == "hand_far");

        // 1. 自身与相邻左卡获得合法 Tags 并集（含 Aquatic/Tech，严禁写入 Tiny 伪标签）
        Assert.True(simMid.HasTag("Aquatic"));
        Assert.True(simMid.HasTag("Tech"));
        Assert.DoesNotContain("Tiny", simMid.CombatTags, StringComparer.OrdinalIgnoreCase);
        Assert.True(simLeft.HasTag("Aquatic"));
        Assert.True(simLeft.HasTag("Tech"));
        Assert.False(simFar.HasTag("Aquatic")); // 远端非相邻卡不受影响

        // 2. 核心四属性获得 50% 最大值投影（+20 伤 / +15 盾 / +10 灼 / +5 毒）
        Assert.Equal(30, simLeft.GetAttribute("DamageAmount"), 3);     // 10 + 20
        Assert.Equal(25, simLeft.GetAttribute("ShieldApplyAmount"), 3); // 10 + 15
        Assert.Equal(12, simLeft.GetAttribute("BurnApplyAmount"), 3);   // 2 + 10
        Assert.Equal(7, simLeft.GetAttribute("PoisonApplyAmount"), 3);  // 2 + 5

        // 3. 战后原手牌零污染（仅作用于 Combat 临时层）
        Assert.False(leftCard.HasTag("Aquatic"));
        Assert.Equal(10, leftCard.GetAttribute("DamageAmount"), 3);

        // 4. t=4000ms 触发隔空代打，背包重炮真正发射造成伤害与护盾
        var proxyEvent = res.Events.FirstOrDefault(e => e.Type == CombatEventType.CardFired && e.Detail == "ProxyFireStash");
        Assert.NotNull(proxyEvent);
        Assert.Equal(4000, proxyEvent!.TimeMs);
        Assert.True(res.Events.Any(e => e.Type == CombatEventType.DamageApplied && e.TimeMs == 4000 && e.Value == 40),
            "隔空代打必须在 t=4000ms 实际结算背包重炮的 40 点伤害。");
    }

    [Fact]
    public void ForbiddenSoulGraft_AllThreeRecipes_TagsEnchantmentsCombatClonesAndAntiLoopBreaker()
    {
        var fieryEnch = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
        {
            ["Fiery"] = new EnchantmentData
            {
                Attributes = new Dictionary<string, double> { ["BurnApplyAmount"] = 4 }
            }
        };

        var donorAura = new Dictionary<string, AuraDefinition>
        {
            ["0"] = new()
            {
                Id = "donor_aura_dmg",
                Action = ParseNode("""{"$type":"TAuraActionCardModifyAttribute","AttributeType":"DamageAmount","Operation":"Add","Target":{"$type":"TTargetCardSelf"},"Value":{"$type":"TFixedValue","Value":10}}""")
            }
        };

        var donorTpl = MakeItemTemplate(
            "graft_donor", "供体火炮", size: "Small", cooldownMs: 4000,
            damage: 20, burn: 8,
            tags: ["Aquatic", "Tech", "Tiny"],
            auras: donorAura,
            enchantments: fieryEnch);

        // 1. 配方 A：CompactCarrier（取较小尺寸 Small + 冷却 max(1000, round(min(6000,4000)*1.15)) = 4600）
        var hostCompact = new CardInstance(
            MakeItemTemplate("graft_host_c", "重型巨舰", size: "Large", cooldownMs: 6000, damage: 30, tags: ["Vehicle"], enchantments: fieryEnch),
            CardTier.Bronze);
        var dataCompact = hostCompact.ApplyGraftedSoul(
            donorTpl, GraftedCardData.RecipeCompactCarrier, maxEnchantSlots: 2,
            donorTier: CardTier.Bronze, donorEnchantments: ["Fiery"]);

        Assert.Equal(GraftedCardData.RecipeCompactCarrier, dataCompact.RecipeId);
        Assert.Equal(CardSize.Small, hostCompact.EffectiveSize);
        Assert.Equal(4600, hostCompact.GetAttribute("CooldownMax"), 3);
        Assert.True(hostCompact.HasTag("Aquatic"));
        Assert.True(hostCompact.HasTag("Tech"));
        Assert.DoesNotContain("Tiny", hostCompact.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", dataCompact.GraftedTags, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Fiery", hostCompact.Enchantment);

        // 2. 配方 B：DualCore（全属性 100% 叠加：30 + 20 = 50 基础伤害，+8 灼烧）
        var hostDual = new CardInstance(
            MakeItemTemplate("graft_host_d", "双核宿主", size: "Medium", cooldownMs: 3000, damage: 30, tags: ["Weapon"], enchantments: fieryEnch),
            CardTier.Bronze);
        hostDual.ApplyGraftedSoul(donorTpl, GraftedCardData.RecipeDualCore, maxEnchantSlots: 2, donorTier: CardTier.Bronze);
        Assert.Equal(50, hostDual.BaseAttributes["DamageAmount"], 3);
        Assert.Equal(8, hostDual.BaseAttributes["BurnApplyAmount"], 3);
        Assert.NotEmpty(hostDual.GraftedAbilities);
        Assert.NotEmpty(hostDual.GraftedAuras);

        // 验证各类克隆完整保留灵魂缝合数据、能力与光环
        var cloneNonCombat = hostDual.CloneNonCombatState();
        var clonePerm = hostDual.DeepClonePermanent("perm_clone_1");
        var cloneCombat = hostDual.CloneForCombat();
        var cloneMirror = CardInstance.CreateMirrorCopy(hostDual, DurationTarget.Permanent);
        Assert.Equal(hostDual.GraftedData!.DonorTemplateId, cloneNonCombat.GraftedData?.DonorTemplateId);
        Assert.Equal(hostDual.GraftedAbilities.Count, clonePerm.GraftedAbilities.Count);
        Assert.Equal(hostDual.GraftedAuras.Count, cloneCombat.GraftedAuras.Count);
        Assert.Equal(hostDual.GraftedData.RecipeId, cloneMirror.GraftedData?.RecipeId);

        // 3. 配方 C：MutantCatalyst（Multicast +1 -> 2）
        var hostMutant = new CardInstance(
            MakeItemTemplate("graft_host_m", "催化宿主", size: "Small", cooldownMs: 3000, damage: 20),
            CardTier.Bronze);
        hostMutant.ApplyGraftedSoul(donorTpl, GraftedCardData.RecipeMutantCatalyst, maxEnchantSlots: 2, donorTier: CardTier.Bronze);
        Assert.Equal(2, hostMutant.GetAttribute("Multicast"), 3);

        // 4. 真实战斗验证：DualCore 缝合卡同时结算宿主伤害 + 供体灼烧 + 供体 +10 伤光环（50 + 10 = 60 伤，8 灼烧）
        var p1 = MakePlayer("p1", hp: 2000);
        hostDual.StartSlot = 0;
        p1.Hand.Cards.Add(hostDual);
        var combatRes = CombatSimulator.Simulate(
            Repo, p1, MakePlayer("p2", hp: 2000), seed: 5, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 3500 },
            sandstormEnabled: false);

        Assert.True(combatRes.Events.Any(e => e.Type == CombatEventType.DamageApplied && e.TimeMs <= 3000 && e.Value == 60),
            $"DualCore 灵魂缝合卡在战斗中应完整结算叠加伤害(50)+缝合光环(+10)=60，实际事件={string.Join(",", combatRes.Events.Where(e => e.Type == CombatEventType.DamageApplied).Select(e => $"{e.TimeMs}ms:{e.Value}"))}");
        Assert.True(combatRes.Events.Any(e => e.Type == CombatEventType.BurnApplied && e.TimeMs <= 3000 && e.Value == 8),
            "DualCore 灵魂缝合卡应同时执行供体主动灼烧能力(8)。");

        // 5. 防 A↔B 自充能无限死循环熔断验收：A 与 B 均缝合了“自身开火 -> 给相邻物品充能 5000ms”的供体
        var loopDonorAbilities = new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new()
            {
                Id = "loop_charge",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                Action = ParseNode("""{"$type":"TActionCardCharge","Target":{"$type":"TTargetCardPositional","Origin":"Self","TargetMode":"Neighbor","IncludeOrigin":false},"Value":{"$type":"TFixedValue","Value":5000}}""")
            }
        };
        var loopDonorTpl = MakeItemTemplate("loop_donor", "永动供体", cooldownMs: 2000, abilities: loopDonorAbilities);
        var cardLoopA = new CardInstance(MakeItemTemplate("loop_a", "缝合甲", cooldownMs: 2000, shield: 5), CardTier.Bronze) { StartSlot = 0 };
        var cardLoopB = new CardInstance(MakeItemTemplate("loop_b", "缝合乙", cooldownMs: 2000, shield: 5), CardTier.Bronze) { StartSlot = 1 };
        cardLoopA.ApplyGraftedSoul(loopDonorTpl, GraftedCardData.RecipeDualCore, maxEnchantSlots: 1);
        cardLoopB.ApplyGraftedSoul(loopDonorTpl, GraftedCardData.RecipeDualCore, maxEnchantSlots: 1);

        Assert.All(cardLoopA.GraftedAbilities, ab => Assert.True(ab.Limit is > 0 and <= 6));

        var loopP1 = MakePlayer("p1", hp: 5000);
        loopP1.Hand.Cards.AddRange([cardLoopA, cardLoopB]);
        var sw = Stopwatch.StartNew();
        var loopRes = CombatSimulator.Simulate(
            Repo, loopP1, MakePlayer("p2", hp: 5000), seed: 1, combatType: "PvE",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 10000 },
            sandstormEnabled: false);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 2000, $"A↔B 自充能熔断未生效或耗时过长：{sw.ElapsedMilliseconds}ms");
        int totalCharges = loopRes.Events.Count(e => e.Type == CombatEventType.ChargeApplied);
        Assert.True(totalCharges <= 12, $"单场 A↔B 缝合充能应被 Limit=6 严格熔断（<=12），实际={totalCharges}");
    }

    [Fact]
    public void CombatModifiers_WithEncounterCombatRules_MapsAllFieldsAndSetsOverrideFlag()
    {
        var rules = new EncounterCombatRules
        {
            OpeningLagBurstMs = 1000,
            OpeningLagPlayerBoostPct = 45,
            BossSwapPlayerIntervalMs = 2000,
            BossSwapChargeMs = 1000,
            CircularBoardTrial = true,
            HalfChargedMulticastIntervalMs = 3000
        };

        var mod = CombatModifiers.None.WithEncounterCombatRules(rules);
        Assert.True(mod.HasAnyCombatOverride);
        Assert.True(mod.P1CircularBoard);
        Assert.Equal(1000, mod.P1OpeningLagBurstMs);
        Assert.Equal(45, mod.P1OpeningLagBoostPct);
        Assert.Equal(2000, mod.BossSwapPlayerIntervalMs);
        Assert.Equal(1000, mod.BossSwapChargeMs);
        Assert.Equal(3000, mod.P1HalfChargedMulticastIntervalMs);
    }
}
