using System.Reflection;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 18.1 群友反馈 Bug 行为回归与官方 Patch 21.0/21.1 对齐专项测试（严格先红后绿）：
/// 1. #6327：金色海克斯「涅槃修复」（hex_g_phoenix_repair）与银色「残骸回收」（hex_s_scrap_salvage）
///    在物品经 TActionCardDisable（如火药桶自毁）或 TActionCardDestroy 被摧毁时均正确触发，且 2s 后清除 IsDisabled/IsDestroyed 并满充能复活；
/// 2. #6391：卡诺克技能「怪物追踪者」（Monster Tracker）在击败黄金+阶 PvE 野怪后正确通过 TTargetCardTriggerSource.Tier 判定并产出战利品，青铜/白银野怪不误触；
/// 3. #6417：缝合冰柜 × 私人温泉（Freezer × Private Hot Springs）保留宿主 FreezeTargets=1，绝不叠加供体全场哨兵值（FreezeTargets=20）；
/// 4. Patch 21.x 服务端数据对齐：OfficialDaySchedule 全量精选野怪存活、MonsterPool 过滤全部 24 张空 ArtKey Never 占位技能与 Perf Stress 压测怪、8 英雄开局房间 100% 在白名单；
/// 5. #6305 / #6437 / B274：PC 端字体迁移防销毁空悬、军师 CJK 字体兜底与 L1 无感刷新恢复顶栏头像源码契约。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave181_GroupFixesAndS21ParityTests
{
    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;
    private static CardPool Pool => SharedGameDataFixture.Shared.Pool;

    private const string PowderKegTemplateId = "5b4ff0c0-ca13-4606-9db3-4219d33ab2a0";
    private const string KatanaTemplateId = "54f957f2-9522-486b-a7c6-bb234f74846c";
    private const string MonsterTrackerSkillId = "38b71a62-71d4-40df-83b8-f4a1f92df539";
    private const string FreezerItemId = "6254a491-e424-4573-bb8d-a7d51a26144d";
    private const string PrivateHotSpringsItemId = "2e0be4f0-0472-444a-a541-09f1ba464c64";

    [Fact]
    public void Issue6327_PhoenixRepairAndScrapSalvage_TriggerOnCombatSelfDisableAndReviveCleanly()
    {
        var kegTpl = Repo.GetCard(PowderKegTemplateId);
        var katanaTpl = Repo.GetCard(KatanaTemplateId);
        Assert.NotNull(kegTpl);
        Assert.NotNull(katanaTpl);

        var p1 = new PlayerState("p1", "Vanessa", "Vanessa", initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Pygmalien", "Pygmalien", initialHealthMax: 20000, unlockedHandSlots: 10);

        var keg = new CardInstance(kegTpl!, CardTier.Gold);
        keg.BaseAttributes["SellPrice"] = 8;
        keg.BaseAttributes["CooldownMax"] = 3000;
        Assert.True(p1.Hand.TryPlaceOrShift(keg, 0));

        // 对手放一把低伤武器维持战斗到 10 秒以上，给涅槃修复 2s 复活+二次开火留足窗口
        var oppKatana = new CardInstance(katanaTpl!, CardTier.Bronze);
        Assert.True(p2.Hand.TryPlaceOrShift(oppKatana, 0));

        var mods = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hex_g_phoenix_repair", "hex_s_scrap_salvage" }
        };
        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 20260418, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: mods, sandstormEnabled: false);

        var kegDestroys = res.Events
            .Where(e => e.Type == CombatEventType.CardDestroyed
                        && string.Equals(e.TargetCardInstanceId, keg.InstanceId, StringComparison.Ordinal))
            .ToList();
        var kegFires = res.Events
            .Where(e => e.Type == CombatEventType.CardFired
                        && string.Equals(e.SourceCardInstanceId, keg.InstanceId, StringComparison.Ordinal))
            .ToList();

        Assert.True(kegDestroys.Count >= 1, "火药桶首次开火后应触发自毁事件");
        Assert.True(kegFires.Count >= 2,
            $"持有金色海克斯「涅槃修复」时火药桶自毁后 2s 必须无损复活并满充能再次开火（预期 >=2 次，实际 {kegFires.Count} 次）");
        Assert.True(res.Timeline.Any(f => f.P1Shield >= 100)
            || res.Events.Any(e => e.Type == CombatEventType.ShieldApplied && e.TargetPlayerId == "p1"),
            "银色海克斯「残骸回收」应在自毁时提供护盾（SellPrice=8 × 25 = 200 护盾）");
    }

    [Fact]
    public void Issue6391_KarnokMonsterTracker_GrantsLootOnlyOnGoldOrHigherPveVictory()
    {
        var trackerTpl = Repo.GetCard(MonsterTrackerSkillId);
        Assert.NotNull(trackerTpl);

        var goldMonsterTpl = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.StartingTier, "Gold", StringComparison.OrdinalIgnoreCase));
        var bronzeMonsterTpl = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase));

        // 1. 击败黄金阶 PvE 野怪 -> 必须产出 1 件 Loot 物品
        var playerGold = new PlayerState("p1", "Karnok", "Karnok", initialHealthMax: 500, unlockedHandSlots: 10);
        playerGold.Skills.Add(new CardInstance(trackerTpl!, CardTier.Bronze));
        var goldEncounterCard = new CardInstance(goldMonsterTpl, CardTier.Gold);
        var goldRes = OutOfCombatController.OnFightEnded(
            playerGold, "PVE", "Win", Repo, new Random(20260418), encounterCard: goldEncounterCard);
        Assert.True(goldRes.SpawnedCards.Count >= 1,
            "击败黄金阶 PvE 野怪时，卡诺克「怪物追踪者」必须识别 encounterCard.Tier=Gold 并生成战利品");
        Assert.Contains(goldRes.SpawnedCards, s => s.Card.HasTag("Loot"));

        // 2. 击败青铜阶 PvE 野怪 -> 不得触发怪物追踪者
        var playerBronze = new PlayerState("p2", "Karnok", "Karnok", initialHealthMax: 500, unlockedHandSlots: 10);
        playerBronze.Skills.Add(new CardInstance(trackerTpl!, CardTier.Bronze));
        var bronzeEncounterCard = new CardInstance(bronzeMonsterTpl, CardTier.Bronze);
        var bronzeRes = OutOfCombatController.OnFightEnded(
            playerBronze, "PVE", "Win", Repo, new Random(20260418), encounterCard: bronzeEncounterCard);
        Assert.Empty(bronzeRes.SpawnedCards);
    }

    [Fact]
    public void Issue6417_GraftedFreezerWithPrivateHotSprings_DoesNotInheritAllBoardFreezeTargetsSentinel()
    {
        var freezerTpl = Repo.GetCard(FreezerItemId);
        var springsTpl = Repo.GetCard(PrivateHotSpringsItemId);
        Assert.NotNull(freezerTpl);
        Assert.NotNull(springsTpl);

        var freezer = new CardInstance(freezerTpl!, CardTier.Gold);
        double hostFreezeTargetsBefore = freezer.GetAttribute("FreezeTargets");
        Assert.True(hostFreezeTargetsBefore > 0 && hostFreezeTargetsBefore < 5,
            $"预期冰柜原始 FreezeTargets 在 1..4 之间，实际={hostFreezeTargetsBefore}");

        var graftData = freezer.ApplyGraftedSoul(
            springsTpl!,
            recipeId: GraftedCardData.RecipeDualCore,
            maxEnchantSlots: 2,
            donorTier: CardTier.Silver);
        Assert.NotNull(graftData);

        double mergedFreezeTargets = freezer.GetAttribute("FreezeTargets");
        Assert.Equal(hostFreezeTargetsBefore, mergedFreezeTargets);
    }

    [Fact]
    public void Issue6412_GraftedDonorDurationTooltip_ConvertsMillisecondsToSeconds()
    {
        var katanaTpl = Repo.GetCard(KatanaTemplateId);
        Assert.NotNull(katanaTpl);
        var host = new CardInstance(katanaTpl!, CardTier.Gold);
        var donor = new CardInstance(katanaTpl!, CardTier.Gold);
        donor.BaseAttributes["Custom_0"] = 7000;

        var lines = new List<string>
        {
            "冷却时间缩短{attr.Custom_0}秒",
            "Reduces Cooldown by {attr.Custom_0} seconds",
            "伤害提高{attr.Custom_0}点"
        };
        var tierAttrMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var method = typeof(ServerModHost).GetMethod(
            "ResolveDonorGraftedTooltipLines",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        method!.Invoke(null, new object?[] { host, donor, 1.0, tierAttrMap, lines });

        Assert.Equal("冷却时间缩短7秒", lines[0]);
        Assert.Equal("Reduces Cooldown by 7 seconds", lines[1]);
        Assert.Equal("伤害提高7000点", lines[2]);
    }

    [Fact]
    public void Patch21_ServerScheduleAndPools_ZeroDeadGuidsAndZeroDebugPolluters()
    {
        // 1. OfficialDaySchedule 全部精选野怪均存在于 S21 GameData.db 且为可实战野怪
        foreach (var daySpec in OfficialDaySchedule.CuratedDayRosters.Values)
        {
            foreach (string id in daySpec.LeftIds.Concat(daySpec.MidIds).Concat(daySpec.RightIds))
            {
                var tpl = Pool.Get(id);
                Assert.True(tpl != null, $"OfficialDaySchedule Day {daySpec.Day} 含 S21 已删野怪 ID: {id}");
                Assert.True(MonsterPool.IsPlayableCombatEncounter(tpl, Pool, Repo, requireAlwaysSpawning: true),
                    $"OfficialDaySchedule Day {daySpec.Day} 野怪未通过实战合法性校验: {id} ({tpl!.InternalName})");
            }
        }

        // 2. Perf Stress 压测怪全部被 MonsterPool 拦截
        var perfStressMonsters = Repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
                        && (c.InternalName ?? "").Contains("Perf Stress", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.All(perfStressMonsters, m => Assert.True(MonsterPool.IsExcludedDevOrTestMonsterName(m.InternalName)));

        // 3. 全 8 位英雄开局房间均在 S21 有效资产白名单中
        var run = new RunState { Hero = EHero.Vanessa };
        var shop = new ShopEngine(run, Pool, Repo);
        foreach (var hero in new[] { EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Mak, EHero.Stelle, EHero.Jules, EHero.Karnok, EHero.Hero8 })
        {
            string encId = shop.ResolveValidStarterEncounterId(hero);
            Assert.True(Pool.Get(encId) != null && Pool.IsAssetValid(encId),
                $"英雄 {hero} 开局房间 {encId} 不在 S21 有效资产白名单中");
        }
    }

    [Fact]
    public void Issues6305_6437_B274_PcLauncherUiAndPortraitGuards_SourceContractsIntact()
    {
        string repoRoot = LocateRepoRoot();
        string uguiFactory = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarLauncher", "NativeUguiFactory.cs"));
        Assert.Contains("FindObjectsOfTypeAll<TMP_Text>", uguiFactory, StringComparison.Ordinal);

        string desktopSkin = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarLauncher", "Modules", "DesktopR16", "Desktop.Skin.cs"));
        Assert.Contains("ResolveCjkSafeFont8", desktopSkin, StringComparison.Ordinal);
        Assert.Contains("HasCharacter('军'", desktopSkin, StringComparison.Ordinal);

        string r14 = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarLauncher", "Modules", "R14.cs"));
        Assert.Contains("ResolveCjkSafeFont8", r14, StringComparison.Ordinal);

        string visualReset = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarLauncher", "Modules", "VisualQuickResetModule.cs"));
        Assert.Contains("AssignNewEncounterToPortrait", visualReset, StringComparison.Ordinal);
        Assert.Contains("ToggleOpponentPortrait(true)", visualReset, StringComparison.Ordinal);
    }

    [Fact]
    public void Issue6288_FieryPygsGym_BuffsGraftedYoYoWithDragonWhelp_AndOldSaveRestoreBackfillsZeroOutputKey()
    {
        var yoYoTpl = Repo.GetCard("84b74f1e-0960-4c71-bb4f-d35e114250c2");
        var whelpTpl = Repo.GetCard("1ff59248-bf6c-49e1-9c45-59989df19693");
        var gymTpl = Repo.GetCard("3d185981-0b60-47ce-9ed3-58be5d7b2737");
        Assert.NotNull(yoYoTpl);
        Assert.NotNull(whelpTpl);
        Assert.NotNull(gymTpl);

        // 1. 新建缝合卡：Silver Yo-Yo 融合 Silver Dragon Whelp（自带 BurnApplyAmount=0）
        var p1 = new PlayerState("p1", "Pygmalien", "Pygmalien", initialHealthMax: 2000, unlockedHandSlots: 10);
        p1.Attributes["Custom_4"] = 10; // Pyg's Gym 购买武器计数，保证 Fiery Gym 产出正灼烧光环
        var yoYo = new CardInstance(yoYoTpl!, CardTier.Silver);
        var graft = yoYo.ApplyGraftedSoul(whelpTpl!, GraftedCardData.RecipeDualCore, maxEnchantSlots: 2, donorTier: CardTier.Silver);
        Assert.NotNull(graft);
        Assert.True(yoYo.HasNonAuraAttribute("BurnApplyAmount"),
            "融合含 0 值输出属性（BurnApplyAmount=0）的小火龙后，宿主必须保留 BurnApplyAmount 键以便接收全盘火光环");

        var gym = new CardInstance(gymTpl!, CardTier.Gold, enchantment: "Fiery");
        Assert.True(p1.Hand.TryPlaceOrShift(yoYo, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(gym, 2));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.InCombat, day: 8, hour: 1, repo: Repo);

        double yoYoDamage = yoYo.GetAttribute("DamageAmount");
        double yoYoBurn = yoYo.GetAttribute("BurnApplyAmount");
        Assert.True(yoYoBurn > yoYoDamage,
            $"火附魔健身房必须对融合小火龙的悠悠球生效：期望 Burn({yoYoBurn}) > 自身 Damage({yoYoDamage})");

        // 2. 兼容老存档读档：旧 GraftedAttrBonuses 缺失 BurnApplyAmount=0 时，RestoreGraftedStateOnCoreCard 自动回填
        var legacyData = new GraftedCardData
        {
            DonorTemplateId = whelpTpl!.Id,
            RecipeId = GraftedCardData.RecipeDualCore,
            GraftedAttrBonuses = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["DamageAmount"] = 5.0
            },
            GraftedActiveAbilityIds = new List<string>(graft!.GraftedActiveAbilityIds),
            GraftedPassiveAbilityIds = new List<string>(graft.GraftedPassiveAbilityIds),
            GraftedAuraIds = new List<string>(graft.GraftedAuraIds)
        };
        var restoredYoYo = new CardInstance(yoYoTpl!, CardTier.Silver);
        RunState.RestoreGraftedStateOnCoreCard(restoredYoYo, legacyData, Repo);
        Assert.True(restoredYoYo.HasNonAuraAttribute("BurnApplyAmount"),
            "旧存档读档恢复缝合卡后必须自动回填供体 0 值输出属性键 BurnApplyAmount");
    }

    [Fact]
    public void Issue6416_JulesMossyFireClaw_IncrementalCombatRecalcDoesNotDoubleApply_AndLongAcyclicChainConverges()
    {
        var fireClawTpl = Repo.GetCard("e3070870-881c-497d-879f-2d91e962e0e2");
        var ovenTpl = Repo.CardsById.Values.FirstOrDefault(c => c.Id.StartsWith("16667da1-", StringComparison.OrdinalIgnoreCase));
        var flyTrapTpl = Repo.CardsById.Values.FirstOrDefault(c => c.Id.StartsWith("ff228499-", StringComparison.OrdinalIgnoreCase));
        var yoYoTpl = Repo.GetCard("84b74f1e-0960-4c71-bb4f-d35e114250c2");
        Assert.NotNull(fireClawTpl);
        Assert.NotNull(ovenTpl);
        Assert.NotNull(flyTrapTpl);
        Assert.NotNull(yoYoTpl);

        // 2A. 战中增量重算：新挂 Heated 目标不得被 Tier 0+1 二次提交导致 Oven +Multicast 双倍叠乘
        var p1 = new PlayerState("p1", "Jules", "Jules", initialHealthMax: 3000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Vanessa", "Vanessa", initialHealthMax: 3000, unlockedHandSlots: 10);
        var claw = new CardInstance(fireClawTpl!, CardTier.Diamond, enchantment: "Mossy");
        var oven = new CardInstance(ovenTpl!, CardTier.Diamond);
        var flyTrap = new CardInstance(flyTrapTpl!, CardTier.Diamond);
        var yoYo = new CardInstance(yoYoTpl!, CardTier.Silver);
        Assert.True(p1.Hand.TryPlaceOrShift(claw, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(oven, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(flyTrap, 5));
        Assert.True(p1.Hand.TryPlaceOrShift(yoYo, 8));

        var planCache = new AuraEngine.CombatAuraPlanCache();
        var inputVersions = new AuraEngine.CombatAuraInputVersions();
        var ownerMap = new Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>();
        foreach (var c in p1.Hand.Cards)
            ownerMap[c] = new RuleExecutionContext.CardOwnerLocation(p1, 0);

        AuraEngine.RecalculateAurasWithOwnerMap(
            p1, p2, RuleScope.InCombat, day: 10, hour: 1, repo: Repo,
            selectionCards: null, onFlyingTransition: null, onAuraSnapshot: null,
            prebuiltCardOwnerMap: ownerMap, timeMs: 0,
            planCache: planCache, inputVersions: inputVersions);

        // 模拟战中给 Yo-Yo 挂上 Heated，触发增量重算
        yoYo.ModifyAttribute("Heated", "Add", 1, DurationTarget.Combat);
        inputVersions.BumpCardAttr("Heated");
        AuraEngine.RecalculateAurasWithOwnerMap(
            p1, p2, RuleScope.InCombat, day: 10, hour: 1, repo: Repo,
            selectionCards: null, onFlyingTransition: null, onAuraSnapshot: null,
            prebuiltCardOwnerMap: ownerMap, timeMs: 1000,
            planCache: planCache, inputVersions: inputVersions);

        double incMulticast = yoYo.GetAttribute("Multicast");
        double incClawBurn = claw.GetAttribute("BurnApplyAmount");
        double incClawRegen = claw.GetAttribute("RegenApplyAmount");

        // 与全新冷启动重算精确对比：增量结果必须 100% 一致，绝不双倍叠乘
        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, day: 10, hour: 1, repo: Repo, selectionCards: null, timeMs: 1000);
        Assert.Equal(yoYo.GetAttribute("Multicast"), incMulticast);
        Assert.Equal(claw.GetAttribute("BurnApplyAmount"), incClawBurn);
        Assert.Equal(claw.GetAttribute("RegenApplyAmount"), incClawRegen);

        // 2B. 合法 5 跳无环厨子链（Chrono Bloom -> Food -> Giant Sub -> Fire Claw -> Mossy Fire Claw）必须完整收敛不误判成环
        var giantSubTpl = Repo.CardsById.Values.FirstOrDefault(c => c.Id.StartsWith("a00759a2-", StringComparison.OrdinalIgnoreCase));
        var chronoBloomTpl = Repo.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.InternalName, "Chrono Bloom", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Localization?.Title?.Text, "Chrono Bloom", StringComparison.OrdinalIgnoreCase));
        if (giantSubTpl != null && chronoBloomTpl != null)
        {
            var pLong = new PlayerState("pLong", "Jules", "Jules", initialHealthMax: 3000, unlockedHandSlots: 10);
            var bloom = new CardInstance(chronoBloomTpl, CardTier.Diamond);
            bloom.ModifyAttribute("Haste", "Add", 2000, DurationTarget.Combat);
            var sub = new CardInstance(giantSubTpl, CardTier.Diamond);
            var longClaw = new CardInstance(fireClawTpl!, CardTier.Diamond, enchantment: "Mossy");
            Assert.True(pLong.Hand.TryPlaceOrShift(bloom, 0));
            Assert.True(pLong.Hand.TryPlaceOrShift(sub, 1));
            Assert.True(pLong.Hand.TryPlaceOrShift(longClaw, 4));

            var cyclicState = new AuraEngine.CyclicAuraState();
            AuraEngine.RecalculateAuras(pLong, null, RuleScope.InCombat, day: 10, hour: 1, repo: Repo, selectionCards: null, cyclicAuraState: cyclicState);
            Assert.False(cyclicState.HasActiveCycle,
                "厨子 5 跳合法无环链不得因 MaxAuraPasses 过小被误判为真环截断");
            Assert.True(longClaw.GetAttribute("BurnApplyAmount") >= 10,
                "火爪必须完整结算自身及相邻灼烧光环");
            Assert.True(longClaw.GetAttribute("RegenApplyAmount") >= longClaw.GetAttribute("BurnApplyAmount"),
                "长青火爪的再生应完整继承灼烧转化值（含同场其他再生光环加成）");
        }
    }

    [Fact]
    public void IssueB289_ShrunkMirror_UsesTinyAndCopiesLeftSmallItem_WithoutDoubleShrinkingLarge()
    {
        var mirrorTpl = Repo.GetCard("3172cda6-0ebd-4663-a6d6-f72a3d7c4b2c");
        var katanaTpl = Repo.GetCard(KatanaTemplateId);
        Assert.NotNull(mirrorTpl);
        Assert.NotNull(katanaTpl);

        // 模拟单阶缩小事件对镜子走官方 Tiny 属性（1 格）后，满场左侧放置 1 格小型武器开战必须成功变形
        var p1 = new PlayerState("p1", "Vanessa", "Vanessa", initialHealthMax: 2000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Pygmalien", "Pygmalien", initialHealthMax: 2000, unlockedHandSlots: 10);

        var leftSmall = new CardInstance(katanaTpl!, CardTier.Silver);
        leftSmall.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent); // 2格中型 -> 1格小型
        var shrunkMirror = new CardInstance(mirrorTpl!, CardTier.Gold);
        shrunkMirror.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent); // 2格中型 -> 1格小型

        Assert.Equal(CardSize.Small, leftSmall.EffectiveSize);
        Assert.Equal(CardSize.Small, shrunkMirror.EffectiveSize);
        Assert.True(p1.Hand.TryPlaceOrShift(leftSmall, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(shrunkMirror, 1));

        // 填满其余 8 格验证满场不爆格
        var smallFillerTpl = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == CardSize.Small
            && c.Tiers != null && c.Tiers.ContainsKey("Bronze"));
        for (int slot = 2; slot < 10; slot++)
            Assert.True(p1.Hand.TryPlaceOrShift(new CardInstance(smallFillerTpl, CardTier.Bronze), slot));

        var res = CombatSimulator.Simulate(
            Repo, p1, p2, seed: 20260418, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        // 镜子开战触发 Ability 2 变形为左侧卡（产生 Transform/CardSpawned 或 2 把 Katana 开火）
        int katanaFireSources = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourcePlayerId == "p1")
            .Select(e => e.SourceCardInstanceId)
            .Distinct(StringComparer.Ordinal)
            .Count(id => id != null && (id == leftSmall.InstanceId || !p1.Hand.Cards.Any(c => c.InstanceId == id && c.Template.Id == smallFillerTpl.Id)));
        Assert.True(katanaFireSources >= 2 || res.Events.Any(e => e.Type == CombatEventType.CardTransformed),
            "缩为 1 格 Tiny 的镜子放在满场小型卡右侧时，必须触发 Ability 2 成功变形为左侧物品");
    }

    [Fact]
    public void Issue6394_EndlessDay27MirrorBoss_PreservesSoloOneCardBuild_AndClearsStaleDay12Snapshot()
    {
        var gymTpl = Repo.GetCard("3d185981-0b60-47ce-9ed3-58be5d7b2737");
        Assert.NotNull(gymTpl);
        var encTpl = new CardTemplate
        {
            Id = "mirror-world:enc_mirror_boss",
            Type = "CombatEncounter",
            ModBossHpMultiplier = 1.25
        };

        // 1. 单核 1 卡构筑（如无尽 Day 27 单大件健身房）必须真实镜像玩家自身，绝不静默替换成随机 T1 幽灵
        var soloPlayer = new PlayerState("p1", "Pygmalien", "Pygmalien", initialHealthMax: 10000, unlockedHandSlots: 10);
        var soloGym = new CardInstance(gymTpl!, CardTier.Diamond);
        Assert.True(soloPlayer.Hand.TryPlaceOrShift(soloGym, 0));

        bool fallbackInvoked = false;
        var boss = PlayerStateFactory.BuildDayStartMirrorBossPlayer(
            encTpl: encTpl,
            frozenDayStartSnapshot: null,
            currentPlayer: soloPlayer,
            repo: Repo,
            t1FallbackBuilder: () =>
            {
                fallbackInvoked = true;
                return new PlayerState("t1_fb", "Vanessa", "Vanessa", initialHealthMax: 5000, unlockedHandSlots: 10);
            });

        Assert.False(fallbackInvoked, "合法单核 1 卡构筑不得被替换为随机 T1 幽灵");
        Assert.Single(boss.Hand.Cards);
        Assert.Equal(gymTpl!.Id, boss.Hand.Cards[0].Template.Id);

        // 2. 真正空盘（0 卡）才允许触发 T1 幽灵防逃课兜底
        var emptyPlayer = new PlayerState("pEmpty", "Pygmalien", "Pygmalien", initialHealthMax: 10000, unlockedHandSlots: 10);
        bool emptyFallbackInvoked = false;
        PlayerStateFactory.BuildDayStartMirrorBossPlayer(
            encTpl: encTpl,
            frozenDayStartSnapshot: null,
            currentPlayer: emptyPlayer,
            repo: Repo,
            t1FallbackBuilder: () =>
            {
                emptyFallbackInvoked = true;
                return new PlayerState("t1_fb", "Vanessa", "Vanessa", initialHealthMax: 5000, unlockedHandSlots: 10);
            });
        Assert.True(emptyFallbackInvoked, "空盘（0 卡）仍应触发 T1 幽灵防逃课兜底");

        // 3. 跨天记账必须清空 DayStartMirrorSnapshot / DayStartMirrorSnapshotDay，防止 Day 12 旧快照泄漏到 Day 27
        var run = new RunState
        {
            Day = 12,
            DayStartMirrorSnapshot = soloPlayer,
            DayStartMirrorSnapshotDay = 12
        };
        run.ApplyNewDayEncounterBookkeeping();
        Assert.Null(run.DayStartMirrorSnapshot);
        Assert.Equal(0, run.DayStartMirrorSnapshotDay);
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
