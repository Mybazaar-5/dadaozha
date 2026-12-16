using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 17.3 战斗内核、海克斯与汉化专项行为回归测试：
/// 1. Bug-05 (BUG-TXZ5)：海克斯减 CD 战外/战内 1:1 逐毫秒对齐、无双算、自定义冷却下限、战前条件排序与初始光环后补齐；
/// 2. Bug-06：空弹药（Ammo == 0）物品合法接受 Charge 充能、触发 TTriggerOnCardCharged、空弹期间保留冷却进度并在装填后立即开火；
/// 3. Bug-07：冻结不打断已排队多重释放、多重释放与同帧就绪物品统一按 PriorityRank 排定顺序、以及 ForceUse 遵守 250ms 节拍；
/// 4. Bug-03：幻镜复刻（hex_p_mirror_cloner）标记 IsCombatTemporary、CloneForCombat 保留标记、战后零泄漏回写、非连续空槽绝不重叠邻卡；
/// 5. Bug-14：统一汉化真源 Crit Dmg 正则替换 + 服务端 ModEndpoints / RunReportBuilder 附魔译名统一为「辉耀 / 长青」；
/// 6. BUG-VYWC / BUG-RTGB：240+ 真实技能长局镜像战高速收敛且种子 100% 确定性复现。
/// </summary>
public sealed class Wave173_CombatAndHextechFixesTests
{
    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private const string OfficialAtlasStoneTemplateId = "c39eed44-0e6a-4720-9d70-817b737449ec";

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static PlayerState MakePlayer(string id, int hp = 20_000, string hero = HeroNames.Vanessa)
        => new(id, id, hero, hp, 20, 10, 10);

    private static CardInstance MakeCustomItem(
        string id,
        string name,
        string size = "Small",
        string[]? tags = null,
        Dictionary<string, double>? attrs = null,
        Dictionary<string, AbilityDefinition>? abilities = null,
        Dictionary<string, AuraDefinition>? auras = null,
        string? enchantment = null,
        string? instanceId = null)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = "Item",
            Size = size,
            StartingTier = "Bronze",
            Tags = (tags ?? new[] { "Weapon" }).ToList(),
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = attrs ?? new Dictionary<string, double>(StringComparer.Ordinal)
                }
            },
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(),
            Auras = auras ?? new Dictionary<string, AuraDefinition>(),
            Enchantments = new Dictionary<string, EnchantmentData>()
        };
        return new CardInstance(tpl, CardTier.Bronze, enchantment, instanceId ?? $"inst_{id}");
    }

    private static void AddHextechVirtualSkill(PlayerState player, string hexId)
    {
        var tpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(hexId);
        Assert.NotNull(tpl);
        player.Skills.Add(new CardInstance(tpl!, CardTier.Gold, null, $"skill_{hexId}_{player.Skills.Count}"));
    }

    private static CombatModifiers MakeHextechMods(
        IEnumerable<string>? p1Hex = null,
        IEnumerable<string>? p2Hex = null)
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        return CombatModifiers.FromRulesAndDay(
            rules,
            day: 10,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: null,
            customMutators: null,
            activeHextechIds: p1Hex?.ToList(),
            p2HextechIds: p2Hex?.ToList());
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "data", "custom_zh_overlay.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("无法定位仓库根目录（未找到 tools/data/custom_zh_overlay.json）");
    }

    // =========================================================================
    // 1. Bug-05 (BUG-TXZ5)：海克斯减 CD 战外/战内一致、防双算、下限与排序修复
    // =========================================================================

    [Fact]
    public void Bug05_OutOfCombatHextechCdr_MatchesInCombat_NoDoubleCount_AndRespectsFloorAndOrdering()
    {
        // A. 复现 BUG-TXZ5 Day 36 黑曜石阿特拉斯之石（基础 5000ms + 54.4% 永久减 CD = 2280ms）
        //    叠加折叠空间（全局 -10%）+ 附魔催化（附魔 -15%）+ 孤刃寂声（单武器 -15%）
        var atlasTpl = Repo.GetCard(OfficialAtlasStoneTemplateId);
        Assert.NotNull(atlasTpl);

        var p1 = MakePlayer("p1_bug05", hp: 20_000);
        var p2 = MakePlayer("p2_bug05", hp: 20_000);
        var atlas = new CardInstance(atlasTpl!, CardTier.Diamond, "Obsidian", "bug05_atlas");
        atlas.PermanentMult["CooldownMax"] = 0.456; // 5000 * 0.456 = 2280ms
        Assert.Equal(2280.0, atlas.GetAttribute("CooldownMax"), precision: 3);
        Assert.True(p1.Hand.TryAddAuto(atlas));

        string[] hexIds = { "hex_p_pocket_fold", "hex_g_enchant_catalyst", "hex_s_lone_blade" };
        foreach (var h in hexIds) AddHextechVirtualSkill(p1, h);

        // 局外光环投影：5000 * 0.456 * 0.85 * 0.85 = 1647.3 -> 1647；再乘全局 0.90 = 1482.3 -> 1482ms
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 36, 1, Repo);
        Assert.Equal(1482.0, atlas.GetAttribute("CooldownMax"), precision: 3);

        // 幂等复算校验：再次 RecalculateAuras 绝不二次叠乘
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 36, 1, Repo);
        Assert.Equal(1482.0, atlas.GetAttribute("CooldownMax"), precision: 3);

        // 进战后 Frame 0 必须与局外严格逐毫秒相等（CloneForCombat 不拷贝瞬态 AuraPostScaleCooldownMultiplier，0 双算）
        var simRes = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17305, combatType: "PVP",
            recordTimeline: true, recordEvents: false, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: hexIds));
        var frame0Atlas = simRes.Timeline[0].Cards.First(c => c.InstanceId == atlas.InstanceId);
        Assert.Equal(1482, frame0Atlas.CooldownMaxMs);

        // 移除海克斯技能并重算局外光环后，瞬态层彻底清空并干净还原至 2280ms
        p1.Skills.Clear();
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 36, 1, Repo);
        Assert.Equal(2280.0, atlas.GetAttribute("CooldownMax"), precision: 3);
        Assert.Equal(1.0, atlas.AuraPostScaleCooldownMultiplier, precision: 6);
        Assert.Null(atlas.AuraMinCooldownFloorMs);

        // B. 棱彩「时空加速（hex_p_hyper_accel）」30% 全局减 CD + 550ms 冷却下限在局外/战内均突破 1000ms
        var pFloor = MakePlayer("p_floor");
        var fastCard = MakeCustomItem(
            "w173_fast_1200", "FastCard1200",
            attrs: new() { ["CooldownMax"] = 1200, ["DamageAmount"] = 10 });
        Assert.True(pFloor.Hand.TryAddAuto(fastCard));
        AddHextechVirtualSkill(pFloor, "hex_p_hyper_accel");

        AuraEngine.RecalculateAuras(pFloor, null, RuleScope.OutOfCombat, 10, 1, Repo);
        Assert.Equal(840.0, fastCard.GetAttribute("CooldownMax"), precision: 3);

        var floorSim = CombatSimulator.Simulate(
            Repo, pFloor, MakePlayer("opp_floor"), seed: 17306, combatType: "PVP",
            recordTimeline: true, recordEvents: false, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: new[] { "hex_p_hyper_accel" }));
        Assert.Equal(840, floorSim.Timeline[0].Cards.First(c => c.InstanceId == fastCard.InstanceId).CooldownMaxMs);

        // C. 缓步蓄势（CD >= 6s 加伤 30%）在轻装简行（空 3 格减 15% CD -> 5100ms）之前判定，不得漏加伤
        var pOrder = MakePlayer("p_order");
        var heavyCard = MakeCustomItem(
            "w173_heavy_6s", "Heavy6s",
            attrs: new() { ["CooldownMax"] = 6000, ["DamageAmount"] = 100 });
        Assert.True(pOrder.Hand.TryAddAuto(heavyCard));
        var orderSim = CombatSimulator.Simulate(
            Repo, pOrder, MakePlayer("opp_order"), seed: 17307, combatType: "PVP",
            recordTimeline: true, recordEvents: false, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: new[] { "hex_s_slow_burn_shield", "hex_s_light_pack" }));
        var heavyFrame0 = orderSim.Timeline[0].Cards.First(c => c.InstanceId == heavyCard.InstanceId);
        Assert.Equal(5100, heavyFrame0.CooldownMaxMs);
        Assert.Equal(130, heavyFrame0.DamageAmount);

        // D. 镜像对称（在附魔催化之后镜像更低冷却，战外战内均 4000 -> 3400）+ 制空权（初始光环起飞补齐且不双算）
        var pMirror = MakePlayer("p_mirror");
        var leftPlain = MakeCustomItem(
            "w173_left_plain", "LeftPlain",
            attrs: new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 20 });
        var rightEnch = MakeCustomItem(
            "w173_right_ench", "RightEnch",
            attrs: new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 20 },
            enchantment: "Fiery");
        Assert.True(pMirror.Hand.TryPlaceOrShift(leftPlain, 0));
        Assert.True(pMirror.Hand.TryPlaceOrShift(rightEnch, 1));
        string[] mirrorHex = { "hex_g_enchant_catalyst", "hex_g_mirror_symmetry" };
        foreach (var h in mirrorHex) AddHextechVirtualSkill(pMirror, h);

        AuraEngine.RecalculateAuras(pMirror, null, RuleScope.OutOfCombat, 10, 1, Repo);
        Assert.Equal(3400.0, leftPlain.GetAttribute("CooldownMax"), precision: 3);
        Assert.Equal(3400.0, rightEnch.GetAttribute("CooldownMax"), precision: 3);

        var mirrorSim = CombatSimulator.Simulate(
            Repo, pMirror, MakePlayer("opp_mirror"), seed: 17308, combatType: "PVP",
            recordTimeline: true, recordEvents: false, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: mirrorHex));
        Assert.Equal(3400, mirrorSim.Timeline[0].Cards.First(c => c.InstanceId == leftPlain.InstanceId).CooldownMaxMs);
        Assert.Equal(3400, mirrorSim.Timeline[0].Cards.First(c => c.InstanceId == rightEnch.InstanceId).CooldownMaxMs);

        // 制空权（hex_g_sky_dominance）：测试开战首轮光环赋飞补齐（4000 -> 3000, Crit +30）且已起飞卡不双算
        var pSky = MakePlayer("p_sky");
        var auraFlyCard = MakeCustomItem(
            "w173_aura_fly", "AuraFlyCard",
            attrs: new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 20 },
            auras: new()
            {
                ["fly_self"] = new AuraDefinition
                {
                    Id = "fly_self",
                    ActiveIn = "HandOnly",
                    Action = ParseNode("""{"$type":"TAuraActionCardModifyAttribute","AttributeType":"Flying","Operation":"Add","Value":{"$type":"TFixedValue","Value":1},"Target":{"$type":"TTargetCardSelf"}}""")
                }
            });
        var nativeFlyCard = MakeCustomItem(
            "w173_native_fly", "NativeFlyCard",
            attrs: new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 20, ["Flying"] = 1 });
        Assert.True(pSky.Hand.TryPlaceOrShift(auraFlyCard, 0));
        Assert.True(pSky.Hand.TryPlaceOrShift(nativeFlyCard, 1));
        AddHextechVirtualSkill(pSky, "hex_g_sky_dominance");

        // 局外光环对原生 Flying=1 卡同样投影 -25% CD（4000 -> 3000），进战后绝不双算为 2250
        AuraEngine.RecalculateAuras(pSky, null, RuleScope.OutOfCombat, 10, 1, Repo);
        Assert.Equal(3000.0, nativeFlyCard.GetAttribute("CooldownMax"), precision: 3);

        var skySim = CombatSimulator.Simulate(
            Repo, pSky, MakePlayer("opp_sky"), seed: 17309, combatType: "PVP",
            recordTimeline: true, recordEvents: false, syncPermanentChanges: false,
            modifiers: MakeHextechMods(p1Hex: new[] { "hex_g_sky_dominance" }));
        var auraFlyF0 = skySim.Timeline[0].Cards.First(c => c.InstanceId == auraFlyCard.InstanceId);
        var nativeFlyF0 = skySim.Timeline[0].Cards.First(c => c.InstanceId == nativeFlyCard.InstanceId);
        Assert.Equal(3000, auraFlyF0.CooldownMaxMs);
        Assert.Equal(30, auraFlyF0.CritChance);
        Assert.Equal(3000, nativeFlyF0.CooldownMaxMs); // 若双算会变成 2250ms / 60 Crit
        Assert.Equal(30, nativeFlyF0.CritChance);
    }

    // =========================================================================
    // 2. Bug-06：空弹药（Ammo == 0）充能保留进度、触发 OnCardCharged、装填后即刻开火
    // =========================================================================

    [Fact]
    public void Bug06_EmptyAmmoItem_AcceptsCharge_PreservesProgress_TriggersOnCharged_AndFiresOnReload()
    {
        var p1 = MakePlayer("p1_bug06", hp: 5000);
        var p2 = MakePlayer("p2_bug06", hp: 5000);

        // Slot 0: 1 发弹药武器，1000ms CD（t=950ms 开第 1 枪耗空弹药）
        var ammoGun = MakeCustomItem(
            "w173_ammo_gun", "AmmoGun",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1, ["DamageAmount"] = 50 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });

        // Slot 1: 充能器，1500ms CD（t=1450ms 给左侧空弹武器充能 1000ms）
        var charger = MakeCustomItem(
            "w173_charger", "LeftCharger",
            attrs: new() { ["CooldownMax"] = 1500, ["ChargeAmount"] = 1000 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionCardCharge","Target":{"$type":"TTargetCardPositional","Origin":"Self","TargetMode":"LeftCard","IncludeOrigin":false}}""")
                }
            });

        // Slot 2: 装填器，2500ms CD（t=2450ms 给己方手牌装填 +1 弹药）
        var reloader = MakeCustomItem(
            "w173_reloader", "Reloader",
            attrs: new() { ["CooldownMax"] = 2500, ["ReloadAmount"] = 1 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionCardReload","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}""")
                }
            });

        // Slot 3: 被动监听任意己方物品被充能（TTriggerOnCardCharged）-> 叠 25 护盾
        var chargeWatcher = MakeCustomItem(
            "w173_charge_watcher", "ChargeWatcher",
            attrs: new() { ["ShieldApplyAmount"] = 25 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardCharged","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                }
            });

        Assert.True(p1.Hand.TryPlaceOrShift(ammoGun, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(charger, 1));
        Assert.True(p1.Hand.TryPlaceOrShift(reloader, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(chargeWatcher, 3));

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17310, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 3_200, SandstormEnabled = false });

        // 1. t=1450ms 空弹武器必须收到 ChargeApplied 且触发 chargeWatcher 叠盾
        var chargeEv = res.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.ChargeApplied && e.TargetCardInstanceId == ammoGun.InstanceId);
        Assert.NotNull(chargeEv);
        Assert.Equal(1450, chargeEv!.TimeMs);
        Assert.Contains(res.Events, e =>
            e.Type == CombatEventType.ShieldApplied
            && e.SourceCardInstanceId == chargeWatcher.InstanceId
            && e.TimeMs >= 1450
            && e.TimeMs <= 1600);

        // 2. 空弹期间（t=2000ms，充能后 550ms 仍无弹药）武器冷却进度必须被完整保留（Progress01 >= 0.99），绝不被 AdvanceSideCards 归零
        var snap2000 = res.Timeline.First(t => t.TimeMs == 2000);
        var gunFrame2000 = snap2000.Cards.First(c => c.InstanceId == ammoGun.InstanceId);
        Assert.Equal(0, gunFrame2000.Ammo);
        Assert.True(gunFrame2000.Progress01 >= 0.99f, $"空弹药充能后进度应保留满格，实际 Progress01={gunFrame2000.Progress01}");

        // 3. 武器开火时点：第 1 枪 t=950ms，空弹期间不开火，t=2450ms 装填后下一帧（t=2500ms）立刻打出第 2 枪（绝非重读 1000ms 到 3450ms）
        var gunFires = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == ammoGun.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        Assert.True(gunFires.Count >= 2, $"装填后应立刻开出第 2 枪，实际开火时点：{string.Join(",", gunFires)}");
        Assert.Equal(950, gunFires[0]);
        Assert.InRange(gunFires[1], 2450, 2550);

        // 4. 独立 AbilityExecutor（无 OnChargeApplied 回调）兜底路径同样放行空弹药充能并钳制至 CooldownMax
        var standaloneGun = MakeCustomItem(
            "w173_standalone_ammo", "StandaloneAmmo",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 });
        standaloneGun.CurrentAmmo = 0;
        standaloneGun.CooldownProgressMs = 0;
        var sp1 = MakePlayer("sp1_b06");
        sp1.Hand.TryAddAuto(standaloneGun);
        var ctx = new RuleExecutionContext(Repo, RuleScope.InCombat, sp1, MakePlayer("sp2_b06"), new Random(1))
        {
            SelfCard = standaloneGun
        };
        var chargeAct = ParseNode("""{"$type":"TActionCardCharge","Value":{"$type":"TFixedValue","Value":600},"Target":{"$type":"TTargetCardSelf"}}""");
        AbilityExecutor.ExecuteAction(chargeAct, standaloneGun, ctx);
        Assert.Equal(600, standaloneGun.CooldownProgressMs);
        AbilityExecutor.ExecuteAction(chargeAct, standaloneGun, ctx);
        Assert.Equal(1000, standaloneGun.CooldownProgressMs);
    }

    // =========================================================================
    // 3. Bug-07：冻结保排队多动 + 同帧多动与普通就绪按 PriorityRank 统一排序 + ForceUse 250ms 节拍
    // =========================================================================

    [Fact]
    public void Bug07_MulticastPriorityAlignsWithReadyQueue_FreezePreservesQueuedMulticast_AndForceUseObeys250msIcd()
    {
        // A. 同帧优先级对齐：P1 的 Low 优先级多动卡（CD=1000, Multicast=3）在 t=950ms 首击，第 2 发排队在 t=1200ms；
        //    P2 的 Highest 优先级摧毁卡（CD=1250）恰好在 t=1200ms 就绪。
        //    统一队列按 PriorityRank 排序后，Highest 摧毁必须先于 Low 第 2 发执行并取消第 2/3 发（遍历多种子排除先后手偶然性）。
        foreach (int testSeed in new[] { 101, 202, 303, 404 })
        {
            var p1 = MakePlayer("p1_prio");
            var p2 = MakePlayer("p2_prio");
            var lowMulti = MakeCustomItem(
                "w173_low_multi", "LowMulti",
                attrs: new() { ["CooldownMax"] = 1000, ["Multicast"] = 3, ["DamageAmount"] = 10 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Low",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                    }
                });
            var highDestroyer = MakeCustomItem(
                "w173_high_destroyer", "HighDestroyer",
                attrs: new() { ["CooldownMax"] = 1250 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Highest",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardDestroy","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                    }
                });
            Assert.True(p1.Hand.TryAddAuto(lowMulti));
            Assert.True(p2.Hand.TryAddAuto(highDestroyer));

            var prioRes = CombatSimulator.Simulate(
                Repo, p1, p2, seed: testSeed, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 2_000, SandstormEnabled = false });

            var lowCasts = prioRes.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == lowMulti.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();
            Assert.Equal(new[] { 950 }, lowCasts);
        }

        // B. 冻结不打断已排队的多重释放后续段（250ms 间隔照常结算），仅暂停下一轮冷却
        var fp1 = MakePlayer("fp1");
        var fp2 = MakePlayer("fp2");
        var multi3 = MakeCustomItem(
            "w173_multi3_frz", "Multi3Freeze",
            attrs: new() { ["CooldownMax"] = 1000, ["Multicast"] = 3, ["DamageAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });
        var freezer = MakeCustomItem(
            "w173_freezer_1ammo", "Freezer",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1, ["FreezeAmount"] = 2000 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionCardFreeze","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                }
            });
        Assert.True(fp1.Hand.TryAddAuto(multi3));
        Assert.True(fp2.Hand.TryAddAuto(freezer));

        var frzRes = CombatSimulator.Simulate(
            Repo, fp1, fp2, seed: 17320, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 4_500, SandstormEnabled = false });
        var frzCasts = frzRes.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi3.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        Assert.True(frzCasts.Count >= 4);
        Assert.Equal(new[] { 950, 1200, 1450 }, frzCasts.Take(3).ToArray());
        Assert.True(frzCasts[3] >= 3400, $"冻结 2000ms 后第 2 轮开火应 >=3400ms，实际 {frzCasts[3]}ms");

        // C. ForceUse 严格遵守 250ms 节拍：3 个触发器分别于 t=950/1000/1050ms 强制触发同一武器，
        //    武器 3 次施放必须按 >=250ms 串行结算（950 -> 1200 -> 1450ms），绝不在 100ms 内连打 3 次
        var up1 = MakePlayer("up1");
        var up2 = MakePlayer("up2");
        var targetWeapon = MakeCustomItem(
            "w173_fu_target", "ForceUseTarget",
            tags: new[] { "Weapon" },
            attrs: new() { ["CooldownMax"] = 10_000, ["DamageAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });
        Assert.True(up1.Hand.TryPlaceOrShift(targetWeapon, 0));

        int[] driverCds = { 1000, 1050, 1100 };
        for (int i = 0; i < driverCds.Length; i++)
        {
            var driver = MakeCustomItem(
                $"w173_fu_driver_{i}", $"Driver{i}",
                tags: new[] { "Tool" },
                attrs: new() { ["CooldownMax"] = driverCds[i], ["AmmoMax"] = 1 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardForceUse","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true,"Conditions":{"$type":"TCardConditionalTag","Tags":["Weapon"],"Operator":"Any"}}}""")
                    }
                });
            Assert.True(up1.Hand.TryPlaceOrShift(driver, i + 1));
        }

        var fuRes = CombatSimulator.Simulate(
            Repo, up1, up2, seed: 17321, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 2_500, SandstormEnabled = false });
        var fuCasts = fuRes.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == targetWeapon.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        Assert.Equal(3, fuCasts.Count);
        Assert.True(fuCasts[1] - fuCasts[0] >= 250, $"ForceUse 连续施放间距不得 <250ms，实际 {string.Join(",", fuCasts)}");
        Assert.True(fuCasts[2] - fuCasts[1] >= 250, $"ForceUse 连续施放间距不得 <250ms，实际 {string.Join(",", fuCasts)}");
    }

    // =========================================================================
    // 4. Bug-03：幻镜复刻临时标记、CloneForCombat 保留、战后零泄漏、连续空槽防重叠
    // =========================================================================

    [Fact]
    public void Bug03_MirrorClonerPhantom_IsCombatTemporary_NeverLeaksPostCombat_AndNeverOverlapsSlots()
    {
        var hexSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hex_p_mirror_cloner" };

        // A. 路径 1：战前显式生成（模拟 RunEngine 路径）-> IsCombatTemporary=true、CloneForCombat 保留、Tiny 仅落属性层、战后零泄漏回写
        var p1 = MakePlayer("p1_b03");
        var p2 = MakePlayer("p2_b03");
        var medItem = MakeCustomItem(
            "w173_b03_med", "MedItem", size: "Medium",
            attrs: new() { ["CooldownMax"] = 2000, ["DamageAmount"] = 30 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionCardModifyAttribute","AttributeType":"DamageAmount","Operation":"Add","Duration":{"$type":"TDeterminantDuration","DurationType":"Permanent"},"Value":{"$type":"TFixedValue","Value":5},"Target":{"$type":"TTargetCardSelf"}}""")
                }
            });
        Assert.True(p1.Hand.TryPlaceOrShift(medItem, 0));

        var phantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(p1, hexSet);
        Assert.NotNull(phantom);
        Assert.True(phantom!.IsCombatTemporary);
        Assert.True(HextechCombatEngine.IsMirrorClonerPhantom(phantom));
        Assert.True(phantom.GetAttribute("Tiny") >= 1.0);
        Assert.DoesNotContain("Tiny", phantom.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", phantom.CombatTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", phantom.AuraTags, StringComparer.OrdinalIgnoreCase);

        var clonedPhantom = phantom.CloneForCombat();
        Assert.True(clonedPhantom.IsCombatTemporary, "CloneForCombat 必须保留 IsCombatTemporary");

        var res1 = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 17330, combatType: "PVP",
            recordTimeline: false, recordEvents: false, syncPermanentChanges: true,
            modifiers: MakeHextechMods(p1Hex: hexSet));
        Assert.NotNull(res1.PostCombatPermanentSync);
        Assert.DoesNotContain(res1.PostCombatPermanentSync!.UpdatedCards, u => HextechCombatEngine.IsMirrorClonerPhantom(u.SourceCard) || u.InstanceId.StartsWith("hex_phantom_", StringComparison.Ordinal));
        Assert.DoesNotContain(res1.PostCombatPermanentSync.SpawnedCards, s => HextechCombatEngine.IsMirrorClonerPhantom(s) || s.IsCombatTemporary);

        // B. 路径 2：战内 ApplyPreCombatAuras 生成 -> 战后 syncPermanentChanges: true 绝不把幻影写回 originalP1
        var p1Clean = MakePlayer("p1_b03_clean");
        var medItem2 = MakeCustomItem(
            "w173_b03_med2", "MedItem2", size: "Medium",
            attrs: new() { ["CooldownMax"] = 2000, ["DamageAmount"] = 30 });
        Assert.True(p1Clean.Hand.TryPlaceOrShift(medItem2, 0));

        var res2 = CombatSimulator.Simulate(
            Repo, p1Clean, MakePlayer("p2_b03_clean"), seed: 17331, combatType: "PVP",
            recordTimeline: false, recordEvents: false, syncPermanentChanges: true,
            modifiers: MakeHextechMods(p1Hex: hexSet));
        Assert.Single(p1Clean.Hand.Cards);
        Assert.DoesNotContain(p1Clean.Hand.Cards, c => HextechCombatEngine.IsMirrorClonerPhantom(c));
        Assert.DoesNotContain(res2.PostCombatPermanentSync!.SpawnedCards, s => HextechCombatEngine.IsMirrorClonerPhantom(s));

        // C. 非连续空槽防重叠：0..2 大型(3格, tinyWidth=2)、3 空、4..5 中型(2格)、6..7 中型(2格)、8 小型(1格)、9 空
        //    总空位=2 但不连续 -> 必须跳过大型物品，落位中型复制体到 3 号单格，全盘零槽位重叠
        var pGap = MakePlayer("p_gap");
        var largeA = MakeCustomItem("w173_gap_large", "LargeA", size: "Large", attrs: new() { ["CooldownMax"] = 3000 });
        var medB = MakeCustomItem("w173_gap_medB", "MedB", size: "Medium", attrs: new() { ["CooldownMax"] = 3000 });
        var medC = MakeCustomItem("w173_gap_medC", "MedC", size: "Medium", attrs: new() { ["CooldownMax"] = 3000 });
        var smallD = MakeCustomItem("w173_gap_smallD", "SmallD", size: "Small", attrs: new() { ["CooldownMax"] = 3000 });
        Assert.True(pGap.Hand.TryPlaceOrShift(largeA, 0));
        Assert.True(pGap.Hand.TryPlaceOrShift(medB, 4));
        Assert.True(pGap.Hand.TryPlaceOrShift(medC, 6));
        Assert.True(pGap.Hand.TryPlaceOrShift(smallD, 8));

        var gapPhantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(pGap, hexSet);
        Assert.NotNull(gapPhantom);
        Assert.Equal($"hex_phantom_{medB.InstanceId}", gapPhantom!.InstanceId);
        Assert.Equal(3, gapPhantom.StartSlot);
        Assert.Equal(1, gapPhantom.SlotWidth);

        // 核验全盘零槽位重叠
        var occupied = new HashSet<int>();
        foreach (var card in pGap.Hand.Cards)
        {
            for (int s = card.StartSlot; s < card.StartSlot + card.SlotWidth; s++)
                Assert.True(occupied.Add(s), $"槽位 {s} 发生非法重叠（卡牌 {card.InstanceId}）");
        }
    }

    // =========================================================================
    // 5. Bug-14：附魔译名「辉耀 / 长青」与 Crit Dmg 残英统一收口校验
    // =========================================================================

    [Fact]
    public void Bug14_EnchantmentNamesAndCritDmgLocalization_UnifiedAcrossOverlayAndServer()
    {
        string root = ResolveRepoRoot();
        string trackedOverlayPath = Path.Combine(root, "tools", "data", "custom_zh_overlay.json");
        string distOverlayPath = Path.Combine(root, "dist", "data", "translations", "custom_zh_overlay.json");
        Assert.True(File.Exists(trackedOverlayPath));
        Assert.True(File.Exists(distOverlayPath));
        Assert.Equal(File.ReadAllText(trackedOverlayPath), File.ReadAllText(distOverlayPath));

        using var doc = JsonDocument.Parse(File.ReadAllText(trackedOverlayPath));
        var regexList = doc.RootElement.GetProperty("uiRegexOverrides");

        string ApplyUiRegexes(string input)
        {
            string cur = input;
            foreach (var entry in regexList.EnumerateArray())
            {
                string pat = entry.GetProperty("pattern").GetString()!;
                string rep = entry.GetProperty("replacement").GetString()!;
                cur = Regex.Replace(cur, pat, rep);
            }
            return cur;
        }

        Assert.Equal("暴击率：155%（爆伤 400%）", ApplyUiRegexes("暴击率：155% (Crit Dmg 400%)"));
        Assert.Equal("爆伤：275%", ApplyUiRegexes("Crit Dmg: 275%"));

        // 核验服务端 ModEndpoints.cs 与 RunReportBuilder.cs 已彻底统一为「辉耀 / 长青」
        string modEndpointsSrc = File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Mods", "ModEndpoints.cs"));
        Assert.Contains("[\"Radiant\"] = (\"辉耀\", \"辉\"", modEndpointsSrc);
        Assert.Contains("[\"Mossy\"] = (\"长青\", \"青\"", modEndpointsSrc);
        Assert.DoesNotContain("[\"Radiant\"] = (\"圣光\"", modEndpointsSrc);
        Assert.DoesNotContain("[\"Mossy\"] = (\"苔藓\"", modEndpointsSrc);

        string reportBuilderSrc = File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Reports", "RunReportBuilder.cs"));
        Assert.Contains("Radiant:\"辉耀\"", reportBuilderSrc);
        Assert.Contains("Shiny:\"闪耀\"", reportBuilderSrc);
        Assert.Contains("Mossy:\"长青\"", reportBuilderSrc);
        Assert.DoesNotContain("Mossy:\"苔藓\"", reportBuilderSrc);
    }

    // =========================================================================
    // 6. BUG-VYWC / BUG-RTGB：240+ 真实技能长局镜像战高速收敛且 100% 确定性
    // =========================================================================

    [Fact]
    public void BugVywc_240SkillsMirrorCombat_CompletesFastAndDeterministically()
    {
        // 选取 120 枚带光环/被动成长能力的真实官方技能（双边合计 240 技能），搭配 5 件真实主动武器/道具打 6 秒镜像战
        var richSkills = Repo.AllSkills
            .Where(s => !s.IsCustomModCard && ((s.Auras?.Count ?? 0) > 0 || (s.Abilities?.Count ?? 0) > 0))
            .OrderByDescending(s => (s.Auras?.Count ?? 0) + (s.Abilities?.Count ?? 0))
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .Take(120)
            .ToList();
        Assert.True(richSkills.Count >= 100, $"预期至少载入 100 枚官方技能，实际 {richSkills.Count}");

        var activeItems = Repo.AllItems
            .Where(it => !it.IsCustomModCard
                         && it.CardSize == CardSize.Small
                         && it.Tiers.TryGetValue(it.StartingTier, out var td)
                         && td.Attributes.TryGetValue("CooldownMax", out var cd)
                         && cd is >= 2000 and <= 5000
                         && (it.Abilities?.Count ?? 0) > 0)
            .OrderBy(it => it.Id, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        Assert.Equal(5, activeItems.Count);

        PlayerState BuildHeavySide(string pid)
        {
            var p = MakePlayer(pid, hp: 50_000);
            for (int i = 0; i < activeItems.Count; i++)
                Assert.True(p.Hand.TryPlaceOrShift(new CardInstance(activeItems[i], CardTier.Diamond, null, $"{pid}_it_{i}"), i));
            for (int i = 0; i < richSkills.Count; i++)
                p.Skills.Add(new CardInstance(richSkills[i], CardTier.Diamond, null, $"{pid}_sk_{i}"));
            return p;
        }

        var mods = new CombatModifiers { MaxDurationMsOverride = 6_000, SandstormEnabled = false };

        var r1 = CombatSimulator.Simulate(
            Repo, BuildHeavySide("heavy_p1"), BuildHeavySide("heavy_p2"),
            seed: 17399, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: mods);

        var sw = Stopwatch.StartNew();
        var r2 = CombatSimulator.Simulate(
            Repo, BuildHeavySide("heavy_p1"), BuildHeavySide("heavy_p2"),
            seed: 17399, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: mods);
        sw.Stop();

        // 性能断言：6 秒模拟 240 技能镜像战应在 5 秒内完成（优化前曾退化至 347 秒）
        Assert.True(sw.ElapsedMilliseconds < 5_000,
            $"240 技能 6 秒镜像战耗时过长：{sw.ElapsedMilliseconds}ms（应 < 5000ms）");

        // 确定性断言：两次同种子结果逐字段一致
        Assert.Equal(r1.DurationMs, r2.DurationMs);
        Assert.Equal(r1.WinnerPlayerId, r2.WinnerPlayerId);
        Assert.Equal(r1.Player1RemainingHp, r2.Player1RemainingHp);
        Assert.Equal(r1.Player2RemainingHp, r2.Player2RemainingHp);
        Assert.Equal(r1.Events.Count, r2.Events.Count);
    }
}
