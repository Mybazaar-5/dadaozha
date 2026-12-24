using System.Diagnostics;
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
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 18.4 群反馈与触类旁通红→绿行为单测：
/// 1. B294 / BUG-3TMB：镜中对决大技能池（290×2）+ 海克斯卡死爆档根治（拓扑分层去伪环 + 海克斯精准脏追踪 + 二级属性触发索引）；
/// 2. AuraEngine 多跳无环链与真成环与冷启动基线 100% 数值等价；
/// 3. #6828 旅行代理人（The Travel Agent）及同类非 Merchant 付费物品事件接入全部商店物价修正（沙盒 0 元 / 五折 / 物价倍率 / 大宗批发）并支持连续多购。
/// </summary>
public sealed class Wave184_GroupFeedbackAndMirrorPerfTests
{
    private static readonly Lazy<(GameDataRepository Repo, CardPool Pool, List<BazaarServer.Data.MonsterTemplate> Monsters, LevelUpTable LevelUps, GameModeConfig Mode, CardArchetypeIndex ArchIdx)> SharedData = new(() =>
    {
        string dbPath = ResolveDataFile("GameData.db");
        string zhPath = ResolveDataFile(Path.Combine("translations", "zh-CN.bytes"));
        var repo = GameDatabaseLoader.Load(dbPath, zhPath);
        var pool = CardPool.Load(dbPath);
        var monsters = MonsterPool.FromRepository(repo);
        var levelUps = LevelUpTable.FromRepository(repo);
        var mode = GameModeConfig.FromRepository(repo);
        var archIdx = CardArchetypeIndex.Build(pool, repo);
        return (repo, pool, monsters, levelUps, mode, archIdx);
    });

    private static string ResolveDataFile(string relativeUnderData)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            string cand = Path.Combine(dir.FullName, "dist", "data", relativeUnderData);
            if (File.Exists(cand)) return cand;
            string cand2 = Path.Combine(dir.FullName, "data", relativeUnderData);
            if (File.Exists(cand2)) return cand2;
        }
        throw new FileNotFoundException($"无法定位数据文件 dist/data/{relativeUnderData}");
    }

    private static (PlayerState P1, PlayerState P2, List<string> HexIds) BuildMirror290Board(bool withHextech)
    {
        var (repo, pool, _, _, _, _) = SharedData.Value;
        var allPlayableSkills = repo.CardsById.Values
            .Where(c => c.Type == "Skill" && c.SpawningEligibility == "Always" && pool.IsPlayerSpawnableId(c.Id, allowGuidOnly: false))
            .OrderBy(c => c.Id, StringComparer.Ordinal)
            .ToList();
        var yoyo = repo.CardsById.Values.FirstOrDefault(c => c.Type == "Item" && c.InternalName.Equals("Yo-Yo", StringComparison.OrdinalIgnoreCase));
        var windmill = repo.CardsById.Values.FirstOrDefault(c => c.Type == "Item" && c.InternalName.Contains("Pinwheel", StringComparison.OrdinalIgnoreCase));
        var blackHole = repo.CardsById.Values.FirstOrDefault(c => c.Type == "Item" && c.InternalName.Contains("Black Hole", StringComparison.OrdinalIgnoreCase));
        var stelleSmalls = repo.CardsById.Values
            .Where(c => c.Type == "Item" && c.SpawningEligibility == "Always" && c.CardSize == CardSize.Small && c.Abilities.Count > 0 && c.Heroes.Contains("Stelle", StringComparer.OrdinalIgnoreCase))
            .OrderBy(c => c.Id, StringComparer.Ordinal)
            .ToList();

        var board = new List<CardTemplate>();
        if (yoyo != null) { board.Add(yoyo); board.Add(yoyo); }
        if (windmill != null) board.Add(windmill);
        if (blackHole != null) board.Add(blackHole);
        foreach (var st in stelleSmalls)
        {
            if (board.Count >= 10) break;
            board.Add(st);
        }

        var p1 = new PlayerState("player", "Stelle", "Stelle", 76000, 20, 4200, 10, 50)
        {
            Day = 42,
            Hour = 5,
            Level = 50,
        };
        var hexIds = withHextech
            ? HextechAugmentCatalog.All.Take(10).Select(h => h.Id).ToList()
            : new List<string>();
        foreach (string hid in hexIds)
            p1.ActiveHextechIds.Add(hid);

        int idx = 0;
        foreach (var it in board)
        {
            var tier = SpawnQueryEngine.ClampToSupportedTier(it, CardTier.Diamond);
            p1.Hand.TryAddAuto(new CardInstance(it, tier, "Turbo", $"p1_itm_{idx++}"));
        }
        idx = 0;
        foreach (var sk in allPlayableSkills.Take(290))
        {
            var tier = SpawnQueryEngine.ClampToSupportedTier(sk, CardTier.Diamond);
            p1.Skills.Add(new CardInstance(sk, tier, null, $"p1_sk_{idx++}"));
        }
        p1.PrepareForCombat();

        var p2 = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(p1, "mirror_boss", "终局镜像·镜中之我", 1.0, "mir_");
        return (p1, p2, hexIds);
    }

    [Fact]
    public void B294_MirrorWorld_290x2Skills_AcyclicAurasNotDumpedIntoCyclicBucket()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        var (p1, p2, _) = BuildMirror290Board(withHextech: false);

        var planCache = new AuraEngine.CombatAuraPlanCache();
        var inputVersions = new AuraEngine.CombatAuraInputVersions();
        AuraEngine.RecalculateAurasWithOwnerMap(
            p1, p2, RuleScope.InCombat, day: 42, hour: 5, repo: repo,
            selectionCards: null, onFlyingTransition: null, onAuraSnapshot: null, prebuiltCardOwnerMap: null,
            planCache: planCache, inputVersions: inputVersions);

        // 290×2 标准全技能镜像中，32 个深度 >=2 的无环光环（Piping Hot / Flash Freeze / Gunner / Master Sniper / Fairy Haze 等）
        // 必须由拓扑分层拆离至逐槽记忆化层，严禁被当作伪反馈环塞入 CyclicAuras 引发两轮全量雪崩。
        Assert.Empty(planCache.CyclicAuras);
        Assert.True(planCache.HasFullIncrementalBaseline);
    }

    [Fact]
    public void B294_MirrorWorld_290x2Skills_Hextech_IncrementalAuraBudgetAndParity()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        var (p1, p2, hexIds) = BuildMirror290Board(withHextech: true);
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.OutOfCombat, 42, 5, repo);

        var mods = PlayerStateFactory.BuildMirrorBossCombatModifiers(
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments, IsEndless = true },
            42, null, hexIds, hexIds);

        var perf = new AuraEngine.AuraPerfCounter();
        AuraEngine.ActivePerfCounter = perf;
        CombatResult res;
        var sw = Stopwatch.StartNew();
        try
        {
            res = CombatSimulator.Simulate(
                repo, p1, p2, seed: 424242, combatType: "PVE",
                recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
                modifiers: mods, sandstormEnabled: true,
                timelineSampleIntervalMs: CombatSimConverter.FrameStepMs);
        }
        finally
        {
            sw.Stop();
            AuraEngine.ActivePerfCounter = null;
        }

        double auraMs = perf.ElapsedStopwatchTicks * 1000.0 / Stopwatch.Frequency;
        Assert.NotNull(res.WinnerPlayerId);
        // 修前：HasExternalCardWriters=true + 32 伪环导致 applied=757,089、passes=14,443、Aura=5,525ms、Total=7,163ms；
        // 修后：光环求值量与总 Pass 必须压降一个数量级，避免移动 ARM64 端在长镜像局触碰 115s HTTP 超时炸档。
        Assert.True(
            perf.AppliedAurasEvaluated < 120_000,
            $"290x2 技能 + 海克斯镜像战斗光环求值量过高：{perf.AppliedAurasEvaluated}（passes={perf.TotalPasses}, recalcs={perf.RecalcCalls}, auraMs={auraMs:F1}, totalMs={sw.ElapsedMilliseconds}）");
        Assert.True(
            perf.TotalPasses < 3_000,
            $"290x2 技能 + 海克斯镜像战斗光环 Pass 数过高：{perf.TotalPasses}（recalcs={perf.RecalcCalls}, applied={perf.AppliedAurasEvaluated}, auraMs={auraMs:F1}）");
    }

    [Fact]
    public void B294_HextechRuntimeAttrMutation_UpdatesDependentAurasWithoutGlobalCacheBust()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        // 构造：最左武器（触发 hex_g_gilded_terrace 给全场物品 DamageAmount * 1.10）+ 依赖 DamageAmount 的光环卡，
        // 验证移除 HasExternalCardWriters=true 后，海克斯战中改写卡牌属性仍精准驱动依赖光环重算！
        var weaponTpl = new CardTemplate
        {
            Id = "test_hex_weapon",
            InternalName = "Test Hex Weapon",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Weapon" },
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CooldownMax"] = 1000,
                        ["DamageAmount"] = 100,
                    },
                },
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerDamage",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" },
                    },
                },
            },
        };
        // 光环：自身 ShieldApplyAmount += 左侧物品 DamageAmount（监听 DamageAmount 全局属性）
        var auraReaderTpl = new CardTemplate
        {
            Id = "test_hex_aura_reader",
            InternalName = "Test Hex Aura Reader",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Shield" },
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CooldownMax"] = 2500,
                        ["ShieldApplyAmount"] = 10,
                    },
                },
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "ShieldApplyAmount",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" },
                        RawValueNode = JsonDocument.Parse(
                            """{"$type":"TReferenceValueCardAttribute","AttributeType":"DamageAmount","Target":{"$type":"TTargetCardPositional","Origin":"Self","TargetMode":"Neighbor","IncludeOrigin":false}}""")
                            .RootElement.Clone(),
                    },
                },
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerShieldApply",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Self" },
                    },
                },
            },
        };

        var p1 = new PlayerState("p1", "Vanessa", "Vanessa", 5000, 20, 0, 10, 1);
        p1.ActiveHextechIds.Add("hex_g_gilded_terrace");
        p1.Hand.TryAddAuto(new CardInstance(weaponTpl, CardTier.Bronze, null, "w1"));
        p1.Hand.TryAddAuto(new CardInstance(auraReaderTpl, CardTier.Bronze, null, "s1"));
        p1.PrepareForCombat();

        var p2 = new PlayerState("p2", "Dummy", "Vanessa", 5000, 20, 0, 10, 1);
        p2.PrepareForCombat();

        var mods = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hex_g_gilded_terrace" },
            MaxDurationMsOverride = 3000,
        };
        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 101, combatType: "PVE", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: mods);

        // t=1000ms w1 开火触发金顶观台（DamageAmount 100 -> 110，ShieldApplyAmount 10 -> 11）；
        // t=2000ms w1 再次开火触发金顶观台（DamageAmount 110 -> 121，ShieldApplyAmount 11 -> 12.1）；
        // t=2500ms s1 开火：若海克斯精准标脏生效，s1 护盾光环必须读到最新 121（总盾 = 12 + 121 = 133），绝不能卡在旧基线 100（总盾 112）！
        var shieldEv = res.Events.FirstOrDefault(e => e.Type == CombatEventType.ShieldApplied && e.SourceCardInstanceId == "s1");
        Assert.NotNull(shieldEv);
        Assert.True(
            shieldEv!.Value >= 130,
            $"金顶观台战中改写 DamageAmount 后，依赖 DamageAmount 的相邻光环护盾应同步更新（期望 >=130，实际 {shieldEv.Value}）");
    }

    [Fact]
    public void B294_AuraEngine_MultiHopAcyclicChain_MatchesColdStartFixedPoint()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        // 3 跳无环链：CardA(Custom_0=10) -> CardB(Damage += A.Custom_0) -> CardC(Shield += B.Damage) -> CardD(Heal += C.Shield)
        CardTemplate MakeNode(string id, string baseAttr, double baseVal, string? writeAttr, string? readAttr)
        {
            var tpl = new CardTemplate
            {
                Id = id,
                InternalName = id,
                Type = "Item",
                Size = "Small",
                StartingTier = "Bronze",
                Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Bronze"] = new TierData
                    {
                        Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                        {
                            [baseAttr] = baseVal,
                        },
                    },
                },
            };
            if (writeAttr != null && readAttr != null)
            {
                tpl.Auras["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = writeAttr,
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" },
                        RawValueNode = JsonDocument.Parse(
                            $"{{\"$type\":\"TReferenceValueCardAttribute\",\"AttributeType\":\"{readAttr}\",\"Target\":{{\"$type\":\"TTargetCardPositional\",\"Origin\":\"Self\",\"TargetMode\":\"LeftCard\",\"IncludeOrigin\":false}}}}")
                            .RootElement.Clone(),
                    },
                };
            }
            return tpl;
        }

        var tA = MakeNode("chain_a", "Custom_0", 10, null, null);
        var tB = MakeNode("chain_b", "DamageAmount", 5, "DamageAmount", "Custom_0");
        var tC = MakeNode("chain_c", "ShieldApplyAmount", 2, "ShieldApplyAmount", "DamageAmount");
        var tD = MakeNode("chain_d", "HealAmount", 1, "HealAmount", "ShieldApplyAmount");

        PlayerState MakeSide()
        {
            var ps = new PlayerState("p1", "Vanessa", "Vanessa", 1000, 20, 0, 10, 1);
            ps.Hand.TryAddAuto(new CardInstance(tA, CardTier.Bronze, null, "a"));
            ps.Hand.TryAddAuto(new CardInstance(tB, CardTier.Bronze, null, "b"));
            ps.Hand.TryAddAuto(new CardInstance(tC, CardTier.Bronze, null, "c"));
            ps.Hand.TryAddAuto(new CardInstance(tD, CardTier.Bronze, null, "d"));
            ps.PrepareForCombat();
            return ps;
        }

        var incP1 = MakeSide();
        var refP1 = MakeSide();
        var p2 = new PlayerState("p2", "Dummy", "Vanessa", 1000, 20, 0, 10, 1);
        p2.PrepareForCombat();

        var pc = new AuraEngine.CombatAuraPlanCache();
        var iv = new AuraEngine.CombatAuraInputVersions();

        // 第 1 次：冷启动建基线
        AuraEngine.RecalculateAurasWithOwnerMap(incP1, p2, RuleScope.InCombat, 1, 1, repo, selectionCards: null, onFlyingTransition: null, onAuraSnapshot: null, prebuiltCardOwnerMap: null, planCache: pc, inputVersions: iv);
        AuraEngine.RecalculateAuras(refP1, p2, RuleScope.InCombat, 1, 1, repo);

        Assert.Empty(pc.CyclicAuras);
        Assert.Equal(refP1.Hand.Cards[3].GetAttribute("HealAmount"), incP1.Hand.Cards[3].GetAttribute("HealAmount"), 6);
        Assert.Equal(18.0, incP1.Hand.Cards[3].GetAttribute("HealAmount"), 6); // 1 + (2 + (5 + 10)) = 18

        // 第 2 次：修改源头 CardA.Custom_0 (+20 -> 30)，走增量路径验证整条 3 跳链精准传播（1 + 2 + 5 + 30 = 38）
        incP1.Hand.Cards[0].ModifyAttribute("Custom_0", "Add", 20, DurationTarget.Combat);
        iv.BumpCardAttr("Custom_0");
        refP1.Hand.Cards[0].ModifyAttribute("Custom_0", "Add", 20, DurationTarget.Combat);

        AuraEngine.RecalculateAurasWithOwnerMap(incP1, p2, RuleScope.InCombat, 1, 1, repo, selectionCards: null, onFlyingTransition: null, onAuraSnapshot: null, prebuiltCardOwnerMap: null, planCache: pc, inputVersions: iv);
        AuraEngine.RecalculateAuras(refP1, p2, RuleScope.InCombat, 1, 1, repo);

        Assert.Equal(38.0, refP1.Hand.Cards[3].GetAttribute("HealAmount"), 6);
        Assert.Equal(refP1.Hand.Cards[3].GetAttribute("HealAmount"), incP1.Hand.Cards[3].GetAttribute("HealAmount"), 6);
    }

    [Fact]
    public void TravelAgent_PaidEventEncounter_HonorsShopPriceMutators_AndAllowsMultipleTicketPurchases()
    {
        var (repo, pool, monsters, levelUps, mode, archIdx) = SharedData.Value;
        string taId = CardPool.TravelAgentEncounterId;

        RunState EnterTravelAgent(CustomRunRuleSet rules, uint day, string? addHextechId = null, bool buyTwoTickets = false)
        {
            var run = new RunState
            {
                RunId = "ta_test_" + Guid.NewGuid().ToString("N")[..8],
                GameModeId = pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Ranked,
                Day = day,
                Hour = 2,
                State = ERunState.Choice,
                UnlockedSlots = 0b11_1111_1111,
                StartSelectionDone = true,
                RngSeed = 54321 + (int)day,
                MasterSeed = 54321 + (int)day,
                CustomRules = rules.CloneNormalized(),
            };
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 200);
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
            if (!string.IsNullOrEmpty(addHextechId))
                run.ActiveHextechIds.Add(addHextechId);

            var eng = new RunEngine(run, pool, new List<BazaarServer.Data.MonsterTemplate>(monsters), levelUps, mode, repo, new PvpGhostPool(), archIdx);
            var taEntry = new RunState.CardEntry
            {
                InstanceId = "enc_ta_1",
                TemplateId = Guid.Parse(taId),
                Type = ECardType.EventEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Diamond,
            };
            run.Cards[taEntry.InstanceId] = taEntry;
            run.SelectionSet.Add(taEntry.InstanceId);

            var enterOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(taEntry.InstanceId) });
            Assert.Null(enterOut.Error);
            Assert.Equal(ERunState.Encounter, run.State);
            Assert.Equal(3, run.SelectionSet.Count);

            if (buyTwoTickets)
            {
                string firstTicket = run.SelectionSet[0];
                string secondTicket = run.SelectionSet[1];
                int goldBefore = run.PlayerAttributes[EPlayerAttributeType.Gold];
                int p1 = run.Cards[firstTicket].Attributes[ECardAttributeType.BuyPrice];
                int p2 = run.Cards[secondTicket].Attributes[ECardAttributeType.BuyPrice];

                var buy1 = eng.Handle(new SelectItemCommand
                {
                    InstanceId = new InstanceId(firstTicket),
                    Section = EInventorySection.Hand,
                    TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_0 },
                });
                Assert.Null(buy1.Error);
                Assert.Equal(ERunState.Encounter, run.State);
                Assert.Equal(2, run.SelectionSet.Count);

                var buy2 = eng.Handle(new SelectItemCommand
                {
                    InstanceId = new InstanceId(secondTicket),
                    Section = EInventorySection.Stash,
                    TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_0 },
                });
                Assert.Null(buy2.Error);
                Assert.Equal(ERunState.Encounter, run.State);
                Assert.Single(run.SelectionSet);
                Assert.Equal(goldBefore - p1 - p2, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            }
            return run;
        }

        // 1. 标准规则：3 张门票全出（1 张涨价 13–16、1 张原价 12、1 张折价 8–11），且支持连续购买多张
        var stdRun = EnterTravelAgent(new CustomRunRuleSet(), day: 4);
        var stdPrices = stdRun.SelectionSet.Select(id => stdRun.Cards[id].Attributes[ECardAttributeType.BuyPrice]).OrderBy(x => x).ToList();
        Assert.InRange(stdPrices[0], 8, 11);
        Assert.Equal(12, stdPrices[1]);
        Assert.InRange(stdPrices[2], 13, 16);
        Assert.True(stdRun.SelectionRules.CanSelectMultiple);
        _ = EnterTravelAgent(new CustomRunRuleSet(), day: 4, buyTwoTickets: true);

        // 2. 沙盒 0 元商店：旅行代理人 3 张门票全部 0 金
        var sandboxRun = EnterTravelAgent(new CustomRunRuleSet { SpecialModeId = ESpecialModeId.SandboxLab, SandboxZeroShopPrice = true }, day: 4);
        Assert.All(sandboxRun.SelectionSet, id =>
            Assert.Equal(0, sandboxRun.Cards[id].Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1)));

        // 3. 商店五折（ShopHalfOff）：旅行代理人 3 张门票全部享受五折（<= 8 金）
        var halfOffRun = EnterTravelAgent(new CustomRunRuleSet { MutatorIds = new List<string> { MutatorCatalog.ShopHalfOff } }, day: 4);
        Assert.All(halfOffRun.SelectionSet, id =>
            Assert.InRange(halfOffRun.Cards[id].Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1), 1, 8));

        // 4. 海克斯砍价达人（hex_s_bargain_hunter, 0.85x）：旅行代理人 3 张门票同步享受海克斯折扣
        var hexRun = EnterTravelAgent(new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments }, day: 4, addHextechId: "hex_s_bargain_hunter");
        var hexPrices = hexRun.SelectionSet.Select(id => hexRun.Cards[id].Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1)).ToList();
        Assert.True(hexPrices.Sum() < stdPrices.Sum(), $"砍价达人海克斯下旅行代理人三张票总价应低于标准价（标准={stdPrices.Sum()}，实际={hexPrices.Sum()} [{string.Join(",", hexPrices)}]）");

        // 5. 自定义物价倍率（ShopPriceMultiplier = 0.5）：旅行代理人 3 张门票同步按 0.5x 计价
        var multRun = EnterTravelAgent(new CustomRunRuleSet { ShopPriceMultiplier = 0.5 }, day: 4);
        Assert.All(multRun.SelectionSet, id =>
            Assert.InRange(multRun.Cards[id].Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, -1), 1, 8));
    }

    [Fact]
    public void B294_IceCubesAndGunner_TwoLayerAmmoPresenceChain_MatchesColdStart()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        var iceCubes = repo.CardsById.Values.First(c => c.Type == "Item" && c.InternalName.Equals("Ice Cubes", StringComparison.OrdinalIgnoreCase));
        var gunner = repo.CardsById.Values.First(c => c.Type == "Skill" && c.InternalName.Equals("Gunner", StringComparison.OrdinalIgnoreCase));

        PlayerState MakeSide()
        {
            var ps = new PlayerState("p1", "Jules", "Jules", 2000, 20, 0, 10, 1);
            ps.Hand.TryAddAuto(new CardInstance(iceCubes, SpawnQueryEngine.ClampToSupportedTier(iceCubes, CardTier.Gold), null, "ice_1"));
            ps.Skills.Add(new CardInstance(gunner, SpawnQueryEngine.ClampToSupportedTier(gunner, CardTier.Diamond), null, "gun_1"));
            ps.PrepareForCombat();
            return ps;
        }

        var incP1 = MakeSide();
        var refP1 = MakeSide();
        var p2 = new PlayerState("p2", "Dummy", "Vanessa", 2000, 20, 0, 10, 1);
        p2.PrepareForCombat();

        var pc = new AuraEngine.CombatAuraPlanCache();
        var iv = new AuraEngine.CombatAuraInputVersions();
        AuraEngine.RecalculateAurasWithOwnerMap(incP1, p2, RuleScope.InCombat, 5, 1, repo, null, null, null, null, planCache: pc, inputVersions: iv);
        AuraEngine.RecalculateAuras(refP1, p2, RuleScope.InCombat, 5, 1, repo);

        // Ice Cubes 自身无条件 +3 AmmoMax（写 __HasAmmo）应先于 Gunner（读 __HasAmmo，仅对 AmmoMax>0 加弹药）生效，
        // 且整个两层链完全无环（CyclicAuras 为空）并与冷启动 100% 数值一致！
        Assert.Empty(pc.CyclicAuras);
        Assert.Equal(refP1.Hand.Cards[0].GetAttribute("AmmoMax"), incP1.Hand.Cards[0].GetAttribute("AmmoMax"), 6);
        Assert.True(incP1.Hand.Cards[0].GetAttribute("AmmoMax") >= 4.0, $"Ice Cubes + Gunner 应叠加至 >=4 弹药上限，实际 {incP1.Hand.Cards[0].GetAttribute("AmmoMax")}");
    }

    [Fact]
    public void SoulGraft_ScimitarOfTheDeep_And_RoboticFactory_IsolatesDonorCustomAttr_EvenAfterUpgradeToDiamond()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        var scimitarTpl = repo.GetCard("620ec0e8-81c1-4881-8f26-e9f96e9742f5")!;
        var factoryTpl = repo.GetCard("11a5306d-f114-4f8d-abcc-442c3a979317")!;
        var friendTpl = repo.CardsById.Values.First(c =>
            c.Type == "Item"
            && c.Tags.Contains("Friend", StringComparer.OrdinalIgnoreCase)
            && !c.Id.Equals(factoryTpl.Id, StringComparison.OrdinalIgnoreCase)
            && c.Tiers.ContainsKey("Bronze")
            && !c.Tiers["Bronze"].Attributes.ContainsKey("Multicast"));

        // 1. 金阶深海弯刀（Custom_0=6）缝合机器人工厂（Custom_0=1）：己方伙伴多重释放必须为 1+1=2，绝不能串读宿主 Custom_0 变 7！
        var host = new CardInstance(scimitarTpl, CardTier.Gold, null, "graft_scimitar_1");
        var friend = new CardInstance(friendTpl, CardTier.Bronze, null, "friend_1");
        var graftData = host.ApplyGraftedSoul(factoryTpl, GraftedCardData.RecipeCompactCarrier, maxEnchantSlots: 2, donorTier: CardTier.Diamond);

        var p1 = new PlayerState("p1", "Vanessa", "Vanessa", 3000, 20, 0, 10, 1);
        p1.Hand.TryAddAuto(host);
        p1.Hand.TryAddAuto(friend);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 8, 1, repo);

        Assert.Equal(6.0, host.GetAttribute("Custom_0"), 6);
        Assert.Equal(2.0, friend.GetAttribute("Multicast"), 6);

        // 2. 宿主由金升钻（宿主 Custom_0 6->9）：己方伙伴多重释放仍为 2，绝不能暴涨到 10！
        Assert.True(host.TryUpgrade());
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 8, 1, repo);
        Assert.Equal(CardTier.Diamond, host.Tier);
        Assert.Equal(9.0, host.GetAttribute("Custom_0"), 6);
        Assert.Equal(2.0, friend.GetAttribute("Multicast"), 6);

        // 3. 兼容老存档读档（无 Graft_Custom_0 键）：RestoreGraftedStateOnCoreCard 自动回填供体隔离键并重映射，读档后依然精准 +1 多重
        var legacyData = graftData.Clone();
        foreach (string key in legacyData.GraftedAttrBonuses.Keys.Where(k => k.StartsWith("Graft_Custom_", StringComparison.OrdinalIgnoreCase)).ToList())
            legacyData.GraftedAttrBonuses.Remove(key);

        var restoredHost = new CardInstance(scimitarTpl, CardTier.Diamond, null, "graft_scimitar_restored");
        RunState.RestoreGraftedStateOnCoreCard(restoredHost, legacyData, repo);
        var restoredFriend = new CardInstance(friendTpl, CardTier.Bronze, null, "friend_restored");
        var pRestored = new PlayerState("p2", "Vanessa", "Vanessa", 3000, 20, 0, 10, 1);
        pRestored.Hand.TryAddAuto(restoredHost);
        pRestored.Hand.TryAddAuto(restoredFriend);
        AuraEngine.RecalculateAuras(pRestored, null, RuleScope.OutOfCombat, 8, 1, repo);

        Assert.Equal(9.0, restoredHost.GetAttribute("Custom_0"), 6);
        Assert.Equal(2.0, restoredFriend.GetAttribute("Multicast"), 6);
        Assert.Equal(1.0, restoredHost.GetAttribute("Graft_Custom_0"), 6);
        Assert.False(Enum.TryParse<ECardAttributeType>("Graft_Custom_0", ignoreCase: true, out _));
    }

    [Fact]
    public void SoulGraft_DonorWithSelfCustomCounter_DoesNotCorruptHostCustomAttr()
    {
        var (repo, _, _, _, _, _) = SharedData.Value;
        // 构造宿主（自身 Custom_0 = 50，且光环让自身 DamageAmount += Self.Custom_0）
        // 与供体（自身 Custom_0 = 3，每次开火自增自身 Custom_0 +1，且光环让自身 ShieldApplyAmount += Self.Custom_0）
        var hostTpl = new CardTemplate
        {
            Id = "test_graft_host_custom",
            InternalName = "Test Graft Host Custom",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Weapon" },
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CooldownMax"] = 1000,
                        ["DamageAmount"] = 10,
                        ["Custom_0"] = 50,
                    },
                },
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "DamageAmount",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" },
                        RawValueNode = JsonDocument.Parse(
                            """{"$type":"TReferenceValueCardAttribute","AttributeType":"Custom_0","Target":{"$type":"TTargetCardSelf"}}""")
                            .RootElement.Clone(),
                    },
                },
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionPlayerDamage",
                        Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" },
                    },
                },
            },
        };
        var donorTpl = new CardTemplate
        {
            Id = "test_graft_donor_custom",
            InternalName = "Test Graft Donor Custom",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = new List<string> { "Shield" },
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CooldownMax"] = 2000,
                        ["ShieldApplyAmount"] = 5,
                        ["Custom_0"] = 3,
                    },
                },
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "ShieldApplyAmount",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" },
                        RawValueNode = JsonDocument.Parse(
                            """{"$type":"TReferenceValueCardAttribute","AttributeType":"Custom_0","Target":{"$type":"TTargetCardSelf"}}""")
                            .RootElement.Clone(),
                    },
                },
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = "TActionCardModifyAttribute",
                        AttributeType = "Custom_0",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" },
                        RawValueNode = JsonDocument.Parse("""{"$type":"TFixedValue","Value":1.0}""").RootElement.Clone(),
                    },
                },
            },
        };

        var card = new CardInstance(hostTpl, CardTier.Bronze, null, "dual_custom_1");
        card.ApplyGraftedSoul(donorTpl, GraftedCardData.RecipeDualCore, maxEnchantSlots: 2, donorTier: CardTier.Bronze);

        var p1 = new PlayerState("p1", "Vanessa", "Vanessa", 5000, 20, 0, 10, 1);
        p1.Hand.TryAddAuto(card);
        p1.PrepareForCombat();
        var p2 = new PlayerState("p2", "Dummy", "Vanessa", 5000, 20, 0, 10, 1);
        p2.PrepareForCombat();

        // 开战前光环：宿主 Damage = 10 + 50 = 60；供体 Shield = 5 + 3 = 8（绝不能串读宿主 50 变成 55！）
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1, repo);
        Assert.Equal(50.0, card.GetAttribute("Custom_0"), 6);
        Assert.Equal(60.0, card.GetAttribute("DamageAmount"), 6);
        Assert.Equal(8.0, card.GetAttribute("ShieldApplyAmount"), 6);

        // 战斗 2.5s（开火 2 次）：供体自增自身隔离槽 3 -> 5（Shield 8 -> 10），宿主 Custom_0 恒为 50（Damage 恒为 60）！
        var mods = new CombatModifiers { MaxDurationMsOverride = 2500 };
        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 77, combatType: "PVE", recordTimeline: false, recordEvents: true, syncPermanentChanges: false, modifiers: mods);
        var dmgEvents = res.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "dual_custom_1").ToList();
        Assert.True(dmgEvents.Count >= 2, $"期望至少开火 2 次，实际 {dmgEvents.Count}");
        Assert.All(dmgEvents, ev => Assert.Equal(60, ev.Value));
    }
}
