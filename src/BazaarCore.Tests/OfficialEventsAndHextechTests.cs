using System.Reflection;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Accounts;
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
/// 需求 2（官方活动开局与多搭档杂交）、需求 3（海克斯强化独立模式）、需求 4（肉鸽词条解除 4 条上限）、T4 战后清理及审计全量修复专项回归测试。
/// </summary>
[Xunit.Collection("GlobalStaticState")]
public sealed class OfficialEventsAndHextechTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateFreshRun(
        CustomRunRuleSet rules,
        EHero hero = EHero.Vanessa,
        int seed = 902026)
    {
        var run = new RunState
        {
            RunId = "hex_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules.CloneNormalized(),
            RngSeed = seed,
        };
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

    // ── 需求 4：肉鸽词条上限解除至 16 条，同时保留同冲突组互斥与锦标赛 Mod 词条保活 ──

    [Fact]
    public void Demand4_MutatorLimitRaisedTo16_AllowsSelectingMoreThanFourNonConflictingMutators()
    {
        Assert.Equal(16, MutatorCatalog.MaxSelectedMutators);

        // 10 条互不冲突的内置词条（原 4 条硬截断会丢弃后 6 条）
        string[] tenNonConflicting =
        [
            MutatorCatalog.TurboFrenzy,
            MutatorCatalog.AllEnchanted,
            MutatorCatalog.DoubleEconomy,
            MutatorCatalog.GlassCannon,
            MutatorCatalog.GoldenStart,
            MutatorCatalog.DoubleTrigger,
            MutatorCatalog.CritOverload,
            MutatorCatalog.FrozenWasteland,
            MutatorCatalog.EventCarnival,
            MutatorCatalog.CrossHeroChaos,
        ];

        var kept = MutatorCatalog.NormalizeAndResolveConflicts(tenNonConflicting);
        Assert.Equal(10, kept.Count);
        foreach (string id in tenNonConflicting)
            Assert.Contains(id, kept);

        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            MutatorIds = new List<string>(tenNonConflicting)
        };
        var normalized = rules.CloneNormalized();
        Assert.Equal(10, normalized.MutatorIds.Count);

        // 同冲突组（glass_cannon vs titan_vitality, double_economy vs shop_half_off）依然严格互斥并给出中文过滤原因
        var withConflicts = new List<string>(tenNonConflicting)
        {
            MutatorCatalog.TitanVitality,
            MutatorCatalog.ShopHalfOff,
            MutatorCatalog.BloodMarket
        };
        var report = MutatorCatalog.NormalizeAndResolveConflictsWithReport(withConflicts);
        Assert.Equal(10, report.KeptIds.Count);
        Assert.Equal(3, report.Filtered.Count);
        Assert.All(report.Filtered, f => Assert.Equal("CONFLICT_GROUP", f.ReasonCode));
    }

    [Fact]
    public void Demand4_TournamentCloneNormalized_PreservesUnregisteredModMutators()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            MutatorIds = new List<string> { MutatorCatalog.TurboFrenzy, "mod_custom_overload_test" }
        };

        var preserved = rules.CloneNormalized(extraMutators: null, preserveUnregisteredMutators: true);
        Assert.Contains(MutatorCatalog.TurboFrenzy, preserved.MutatorIds);
        Assert.Contains("mod_custom_overload_test", preserved.MutatorIds);
        Assert.Equal(ESpecialModeId.HextechAugments, LobbyStore.ParseSpecialModeId("hextech"));
        Assert.True(LobbyStore.IsTournamentAllowedMode(ESpecialModeId.HextechAugments));
    }

    // ── 需求 2：官方活动作为开局串联（0 小时消耗）与跨模式/多搭档杂交 ──

    [Fact]
    public void Demand2_All14OfficialStartingEventsCatalogIntegrity_AndDailyChallengeClearsThem()
    {
        Assert.Equal(14, OfficialStartingEventCatalog.All.Count);
        foreach (var ev in OfficialStartingEventCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(ev.Id));
            Assert.False(string.IsNullOrWhiteSpace(ev.NameZh));
            if (!string.IsNullOrWhiteSpace(ev.CardId))
            {
                Assert.NotNull(Repo.Value.GetCard(ev.CardId));
            }
        }

        // 每日挑战强制清空开局官方活动与多搭档开关，维护公平种子
        var dailyRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.DailyChallenge,
            StartingOfficialEventIds = new List<string> { OfficialStartingEventCatalog.PartnerPortalId, OfficialStartingEventCatalog.BjornGiftExchangeId },
            AllowMultiplePartnerPortals = true
        }.CloneNormalized();
        Assert.Empty(dailyRules.StartingOfficialEventIds);
        Assert.False(dailyRules.AllowMultiplePartnerPortals);
    }

    [Fact]
    public void Demand2_MultiOfficialOpeningEvents_ChainAtZeroHourCost_AndUndergroundResistanceGrantsStarterPackage()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.EndlessTower, // 验证官方活动可与无尽爬塔等特殊模式自由杂交
            StartingOfficialEventIds = new List<string>
            {
                OfficialStartingEventCatalog.UndergroundResistanceId,
                OfficialStartingEventCatalog.PartnerPortalId,
                OfficialStartingEventCatalog.StarterSkillChoiceId
            },
            AllowMultiplePartnerPortals = true
        };

        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260401);
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);

        // 1. 地下反抗军技能已自动装备，且首日立即收到当前英雄（Vanessa）可交付的反抗军商人包裹（不再误发 Stelle 专属 Aero's Package）
        Assert.Contains(run.Cards.Values, c =>
            c.Owner == ECombatantId.Player
            && c.Type == ECardType.Skill
            && string.Equals(RunState.ResolveCoreTemplateId(c), OfficialStartingEventCatalog.UndergroundResistanceSkillCardId, StringComparison.OrdinalIgnoreCase));
        var pkgEntry = run.Cards.Values.FirstOrDefault(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
        Assert.NotNull(pkgEntry);
        var pkgTpl = Repo.Value.GetCard(RunState.ResolveCoreTemplateId(pkgEntry!));
        Assert.NotNull(pkgTpl);
        Assert.Contains("Package", pkgTpl!.HiddenTags, StringComparer.OrdinalIgnoreCase);
        Assert.True(
            pkgTpl.Heroes == null || pkgTpl.Heroes.Count == 0
            || pkgTpl.Heroes.Any(h => string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase))
            || pkgTpl.Heroes.Any(h => string.Equals(h, EHero.Vanessa.ToString(), StringComparison.OrdinalIgnoreCase)),
            $"Vanessa 获得的包裹 {pkgTpl.InternalName} 必须为当前英雄或通用可交付包裹");

        // 2. 第一个交互式官方活动：搭档传送门（Day 1 Hour 1，0 小时消耗）
        Assert.Equal(1u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(OfficialStartingEventCatalog.PartnerPortalId, run.ActiveOpeningEventId);
        Assert.NotEmpty(run.SelectionSet);

        // 选中一位搭档技能（如 Pygmalien / Dooley / Mak）
        var firstPartnerSkill = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => c.Type == ECardType.Skill);
        var pickPartnerOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(firstPartnerSkill.InstanceId) });
        Assert.Null(pickPartnerOut.Error);

        // 开启 AllowMultiplePartnerPortals 时，选完搭档绝不把 Partner Portal 锁入 ExclusionSet
        Assert.DoesNotContain(OfficialStartingEventCatalog.PartnerPortalCardId, run.ExclusionSet);

        // 3. 自动 0 小时衔接第二个交互式开局活动：经典开局技能三选一
        Assert.Equal(1u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.Equal(OfficialStartingEventCatalog.StarterSkillChoiceId, run.ActiveOpeningEventId);
        Assert.Equal(3, run.SelectionSet.Count);

        var starterSkill = run.Cards[run.SelectionSet[0]];
        var pickStarterOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(starterSkill.InstanceId) });
        Assert.Null(pickStarterOut.Error);

        // 4. 所有开局官方活动完成后，依然处于 Day 1 Hour 1 的原生 Choice 三选一！
        Assert.Equal(1u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Null(run.ActiveOpeningEventId);
        Assert.Empty(run.PendingOpeningEventIds);
        Assert.NotEmpty(run.SelectionSet);
    }

    [Fact]
    public void Demand2_PartnerPortalSkills_MixPartnerHeroItemsIntoRegularMerchantShops_IncludingMultiPartnerHybrid()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.Standard,
            AllowMultiplePartnerPortals = true
        };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260402);
        engine.StartRun();

        // 装备两位跨英雄搭档技能：Pygmalien's Client + Dooley's Pal
        string pygSkillId = "645e8d63-24be-4ce8-a633-7df736826d95";
        string dooleySkillId = "2f43270c-1f5b-456c-aa86-5c186e6d3fea";
        foreach (string sid in new[] { pygSkillId, dooleySkillId })
        {
            var tpl = Repo.Value.GetCard(sid);
            Assert.NotNull(tpl);
            var ci = new CardInstance(tpl!, CardTier.Diamond, null, "skl_partner_" + sid[..6]);
            run.Cards[ci.InstanceId] = new RunState.CardEntry
            {
                InstanceId = ci.InstanceId,
                TemplateId = Guid.Parse(sid),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                CoreCard = ci
            };
        }

        // 在常规商人（Jay Jay: 85db60ee-3619-4e39-bfb2-2f4ac56f172b，无单一英雄限制）多次抽货架，验证能刷出 Pygmalien 与 Dooley 专属物品
        string jayJayId = "85db60ee-3619-4e39-bfb2-2f4ac56f172b";
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);
        var playerState = new PlayerState("p1", "Player", "Vanessa", 1000);
        foreach (var sk in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill))
            playerState.Skills.Add(sk.CoreCard!);

        bool sawPyg = false;
        bool sawDooley = false;
        bool sawVanessa = false;
        for (int i = 0; i < 40 && !(sawPyg && sawDooley && sawVanessa); i++)
        {
            run.DailyRerollSequence = i;
            shop.DealEncounterShelf(jayJayId, isReroll: i > 0, playerState: playerState);
            foreach (string instId in run.SelectionSet)
            {
                if (!run.Cards.TryGetValue(instId, out var ce) || ce.Type != ECardType.Item) continue;
                var tpl = Repo.Value.GetCard(ce.TemplateId.ToString());
                if (tpl == null) continue;
                bool isVan = tpl.Heroes.Contains(HeroNames.Vanessa, StringComparer.OrdinalIgnoreCase);
                bool isPyg = tpl.Heroes.Contains(HeroNames.Pygmalien, StringComparer.OrdinalIgnoreCase);
                bool isDoo = tpl.Heroes.Contains(HeroNames.Dooley, StringComparer.OrdinalIgnoreCase);
                if (isVan) sawVanessa = true;
                if (isPyg && !isVan) sawPyg = true;
                if (isDoo && !isVan) sawDooley = true;
            }
        }

        Assert.True(sawVanessa, "常规商店仍应保留本英雄 Vanessa 物品");
        Assert.True(sawPyg, "装备 Pygmalien 搭档技能后常规商店应混入 Pygmalien 物品");
        Assert.True(sawDooley, "多搭档杂交装备 Dooley 搭档技能后常规商店应同时混入 Dooley 物品");
    }

    // ── 需求 3：海克斯强化模式全链路（开局杂交、三选一免费刷新、技能栏常驻、Day 4/7 触发、视觉绑定与断线快照）──

    [Fact]
    public void Demand3_HextechCatalog_27Augments_VirtualTemplatesAndVisualBindingsValid()
    {
        Assert.Equal(93, HextechAugmentCatalog.All.Count);
        Assert.Equal(32, HextechAugmentCatalog.All.Count(x => x.Tier == HextechTier.Silver));
        Assert.Equal(31, HextechAugmentCatalog.All.Count(x => x.Tier == HextechTier.Gold));
        Assert.Equal(30, HextechAugmentCatalog.All.Count(x => x.Tier == HextechTier.Prismatic));

        foreach (var aug in HextechAugmentCatalog.All)
        {
            // 纯虚拟 UUIDv5 模板 GUID，与原版 GameData.db 零碰撞
            Assert.Equal(HextechAugmentCatalog.ComputeVirtualGuidString(aug.Id), aug.BaseVisualTemplateId);
            Assert.Null(Repo.Value.GetCard(aug.BaseVisualTemplateId));

            // 零副作用虚拟技能模板（空 Abilities/Auras）
            var vTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(aug.Id);
            Assert.NotNull(vTpl);
            Assert.Empty(vTpl!.Abilities);
            Assert.Empty(vTpl.Auras);

            // 视觉绑定包含中文名与说明且归属 sys_hextech
            Assert.True(HextechAugmentCatalog.TryResolveVisualBinding(aug.VisualBindingId, out var vb, "skl_test_1"));
            Assert.NotNull(vb);
            Assert.Equal("skl_test_1", vb!.InstanceId);
            Assert.Equal(HextechAugmentCatalog.VisualModId, vb.ModId);
            Assert.Contains(aug.NameZh, vb.TitleZh);
            Assert.Equal(aug.DescZh, vb.DescZh);
        }
    }

    [Fact]
    public void Demand3_HextechMode_OpeningOffer_FreeReroll_EquipSkill_VisualBindings_AndSnapshotRoundTrip()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            StartingOfficialEventIds = new List<string> { OfficialStartingEventCatalog.StarterSkillChoiceId }, // 杂交开局活动 + 海克斯
            MutatorIds = new List<string> { MutatorCatalog.EventCarnival } // 同时杂交肉鸽词条
        };

        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260707);
        Assert.Equal("hextech", run.CustomRules.ResolveGhostPoolPartition());
        Assert.Equal("hextech", Persistence.ResolveModeKey(ESpecialModeId.HextechAugments));

        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);

        // 先完成杂交的经典开局技能三选一
        Assert.Equal(OfficialStartingEventCatalog.StarterSkillChoiceId, run.ActiveOpeningEventId);
        Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);

        // 0 小时消耗自动弹出海克斯阶段 1 原生三选一
        Assert.Equal(1u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Encounter, run.State);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(1, run.PendingHextechStage);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.Equal(3, run.HextechOfferIds.Count);
        Assert.Equal(1, run.HextechRerollsLeft);
        Assert.Equal(0u, run.RerollCost);

        // 验证零外部 Mod 即可通过 ServerModHost 导出全部 3 张海克斯候选卡的中文视觉绑定
        string tempModRoot = Path.Combine(Path.GetTempPath(), "bazaar_test_empty_mods_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempModRoot);
        try
        {
            var emptyModHost = new ServerModHost(Repo.Value, tempModRoot, tempModRoot);
            var offerBindings = emptyModHost.CollectActiveVisualBindings(run);
            foreach (string instId in run.SelectionSet)
            {
                Assert.True(offerBindings.ContainsKey(instId), $"候选海克斯实例 {instId} 必须存在视觉绑定");
                Assert.Equal(HextechAugmentCatalog.VisualModId, offerBindings[instId].ModId);
                Assert.Contains("海克斯", offerBindings[instId].TitleZh);
            }

            // 调用原生 RerollCommand 免费刷新（绝不被 !StartSelectionDone 误拦）
            var firstOfferIds = new List<string>(run.HextechOfferIds);
            var rerollOut = engine.Handle(new RerollCommand());
            Assert.Null(rerollOut.Error);
            Assert.Equal(0, run.HextechRerollsLeft);
            Assert.Equal(3, run.SelectionSet.Count);
            Assert.NotEqual(firstOfferIds, run.HextechOfferIds);

            // 第二次刷新应明确拒绝（次数用尽）
            var secondReroll = engine.Handle(new RerollCommand());
            Assert.NotNull(secondReroll.Error);

            // 断线重连快照往返：处于海克斯三选一界面时序列化再反序列化，状态与虚拟 CoreCard 100% 无损恢复
            string snapJson = RunSnapshotSerializer.Serialize(run);
            var restored = RunSnapshotSerializer.Deserialize(snapJson, Repo.Value);
            Assert.True(restored.IsInHextechSelection);
            Assert.Equal(1, restored.PendingHextechStage);
            Assert.Equal(run.HextechOfferIds, restored.HextechOfferIds);
            foreach (string instId in restored.SelectionSet)
            {
                var ce = restored.Cards[instId];
                Assert.StartsWith(HextechAugmentCatalog.VisualBindingPrefix, ce.CustomCardId);
                Assert.NotNull(ce.CoreCard);
                Assert.Empty(ce.CoreCard!.Template.Abilities);
                Assert.Empty(ce.CoreCard.Template.Auras);
            }

            // 在原引擎中选中第 1 张海克斯
            string chosenInstId = run.SelectionSet[0];
            string chosenHexId = run.HextechOfferIds[0];
            var selectOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(chosenInstId) });
            Assert.Null(selectOut.Error);

            // 选中后常驻玩家技能栏、记录进 ActiveHextechIds、阶段完成、弹栈回归 Day 1 Hour 1 Choice（若触发即时升级则先消耗升级）
            Assert.Contains(chosenHexId, run.ActiveHextechIds);
            Assert.Equal(1, run.HextechStageIndex);
            Assert.False(run.IsInHextechSelection);
            Assert.Equal(ECombatantId.Player, run.Cards[chosenInstId].Owner);

            // 确认已装备的海克斯在技能栏依然拥有视觉绑定
            var equippedBindings = emptyModHost.CollectActiveVisualBindings(run);
            Assert.True(equippedBindings.ContainsKey(chosenInstId));

            // 消化可能因即时升级产生的 LevelUp 窗口后，仍处于 Day 1 Hour 1 Choice
            for (int g = 0; g < 6 && run.State != ERunState.Choice; g++)
            {
                if (run.State == ERunState.LevelUp && run.SelectionSet.Count > 0)
                    Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
                else if (run.State == ERunState.Encounter && run.SelectionSet.Count > 0)
                    Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
                else
                    break;
            }
            Assert.Equal(1u, run.Day);
            Assert.Equal(1u, run.Hour);
            Assert.Equal(ERunState.Choice, run.State);
        }
        finally
        {
            try { if (Directory.Exists(tempModRoot)) Directory.Delete(tempModRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Demand3_HextechCombatAndShopModifiers_ApplyAccuratelyWithoutModifyingCombatSimulator()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var activeHex = new[]
        {
            "hex_p_double_cast",
            "hex_p_hyper_accel",
            "hex_p_crit_singularity",
            "hex_p_frost_cataclysm"
        };

        var mods = CombatModifiers.FromRulesAndDay(
            rules,
            day: 7,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: null,
            customMutators: null,
            activeHextechIds: activeHex);

        Assert.Equal(1, mods.BonusMulticastP1);
        Assert.Equal(0, mods.BonusMulticastP2);
        Assert.Equal(0, mods.BonusMulticastAll);
        Assert.Equal(1, mods.GetEffectiveBonusMulticast(isP2: false));
        Assert.Equal(0, mods.GetEffectiveBonusMulticast(isP2: true));

        Assert.Equal(0.30, mods.GetEffectiveCooldownReductionPct(isP2: false), precision: 3);
        Assert.Equal(0.0, mods.GetEffectiveCooldownReductionPct(isP2: true), precision: 3);
        Assert.Equal(550, mods.GetEffectiveMinCooldownFloorMs(isP2: false));
        Assert.Equal(1000, mods.GetEffectiveMinCooldownFloorMs(isP2: true));

        Assert.Equal(45, mods.GetEffectiveBonusCritChance(isP2: false));
        Assert.Equal(0, mods.GetEffectiveBonusCritChance(isP2: true));
        Assert.Equal(260, mods.GetEffectiveCritPercentMultiplierOverride(isP2: false));
        Assert.Null(mods.GetEffectiveCritPercentMultiplierOverride(isP2: true));

        Assert.Equal(1.45, mods.GetEffectiveDamageAndDotMultiplier(isP2: false), precision: 3);
        Assert.Equal(1.0, mods.GetEffectiveDamageAndDotMultiplier(isP2: true), precision: 3);

        // 明文声明双方/全场的环境条款（凛冬灾变周期冰冻双方、时空加速周期充能双方）保持对称生效
        Assert.Equal(4000, mods.PeriodicFreezeIntervalMs);
        Assert.Equal(1000, mods.PeriodicFreezeDurationMs);
        Assert.Contains(mods.PeriodicEffects, pe => pe.AllItemsChargeMsPerTick == 200 && pe.IntervalMs == 2000 && pe.TargetSide == 0);

        // 验证商店价格与 100% 附魔海克斯（hex_p_infinite_wealth + hex_p_prismatic_armory + hex_g_golden_ticket）
        var (run, _) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260708);
        run.ActiveHextechIds.Add("hex_p_infinite_wealth");
        run.ActiveHextechIds.Add("hex_p_prismatic_armory");
        run.ActiveHextechIds.Add("hex_g_golden_ticket");

        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);
        shop.DealEncounterShelf("85db60ee-3619-4e39-bfb2-2f4ac56f172b"); // Jay Jay
        Assert.True(run.FreeFirstShopRerollPending, "黄金门票应激活每家商店首次免费刷新");
        Assert.Equal(0u, run.RerollCost);
        var items = run.SelectionSet
            .Select(id => run.Cards[id])
            .Where(c => c.Type == ECardType.Item)
            .ToList();
        Assert.NotEmpty(items);
        Assert.All(items, it => Assert.True(it.Enchantment.HasValue, "棱彩军械库应使商店生成物品 100% 附带合法随机附魔"));
    }

    [Fact]
    public void Demand3_HextechMode_TriggersStage2OnDay4_AndStage3OnDay7()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260709);
        engine.StartRun();

        // 选完阶段 1
        Assert.True(run.IsInHextechSelection);
        Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
        Assert.Equal(1, run.HextechStageIndex);

        var advanceMethod = typeof(RunEngine).GetMethod("AdvanceHourOrDay", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 推进跨天到 Day 4 Hour 1 → 自动弹出阶段 2 海克斯三选一
        run.Day = 3;
        run.Hour = (uint)Mode.Value.HoursInADay;
        run.LastCompletedPvpDay = 3;
        run.State = ERunState.Choice;
        run.SuspendedStates.Clear();
        run.PendingLevelUps = 0;
        var evDay4 = new List<IGameSimEvent>();
        advanceMethod.Invoke(engine, new object[] { evDay4, true });

        Assert.Equal(4u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(2, run.PendingHextechStage);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(run.SelectionSet[0]) }).Error);
        Assert.Equal(2, run.HextechStageIndex);

        // 推进跨天到 Day 7 Hour 1 → 自动弹出阶段 3 海克斯三选一
        run.Day = 6;
        run.Hour = (uint)Mode.Value.HoursInADay;
        run.LastCompletedPvpDay = 6;
        run.State = ERunState.Choice;
        run.SuspendedStates.Clear();
        run.PendingLevelUps = 0;
        var evDay7 = new List<IGameSimEvent>();
        advanceMethod.Invoke(engine, new object[] { evDay7, true });

        Assert.Equal(7u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.True(run.IsInHextechSelection);
        Assert.Equal(3, run.PendingHextechStage);
        Assert.Equal(3, run.SelectionSet.Count);
    }

    // ── T4：战后瞬态属性清理（CombatAdditiveMult / CombatRemovedTags / EffectiveCombatWidthCap）──

    [Fact]
    public void T4_ClearPostCombatTransientStatusAndSync_ClearsAdditiveMultRemovedTagsAndWidthCap()
    {
        var rules = new CustomRunRuleSet();
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260710);
        engine.StartRun();

        var itemTpl = Pool.Value.AllItems.First(c => Pool.Value.IsPlayerSpawnable(c) && string.Equals(c.Size, "Medium", StringComparison.OrdinalIgnoreCase));
        var coreTpl = Repo.Value.GetCard(itemTpl.Id)!;
        var ci = new CardInstance(coreTpl, CardTier.Silver, null, "itm_t4_test");
        ci.PermanentAdd["DamageAmount"] = 10;
        ci.CombatAdditiveMult["DamageAmount"] = 0.75;
        ci.CombatRemovedTags.Add("Weapon");
        ci.EffectiveCombatWidthCap = 1;

        Assert.Equal(1, ci.SlotWidth);
        run.Cards[ci.InstanceId] = new RunState.CardEntry
        {
            InstanceId = ci.InstanceId,
            TemplateId = Guid.Parse(itemTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = ci
        };

        var clearMethod = typeof(RunEngine).GetMethod("ClearPostCombatTransientStatusAndSync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var events = new List<IGameSimEvent>();
        clearMethod.Invoke(engine, new object?[] { events, null });

        Assert.Empty(ci.CombatAdditiveMult);
        Assert.Empty(ci.CombatRemovedTags);
        Assert.Null(ci.EffectiveCombatWidthCap);
        Assert.Equal(2, ci.SlotWidth);
        Assert.Equal(10, ci.PermanentAdd["DamageAmount"]);
    }

    // ── Verifier P0/P1/P2 补充回归：海克斯 PvP 幽灵分区/加载/安全线缆 GUID + 全 14 项官方活动逐一验真 ──

    [Fact]
    public void P0_HextechGhostPartition_PreparePlayerGhost_ToPlayerState_AndSafeWireTemplateId()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments
        };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260801);
        Assert.Null(engine.StartRun().Error);

        // 选中第 1 枚海克斯并装入玩家技能栏
        Assert.True(run.IsInHextechSelection);
        string chosenInstId = run.SelectionSet[0];
        string chosenHexId = run.HextechOfferIds[0];
        var chosenMeta = HextechAugmentCatalog.TryGet(chosenHexId);
        Assert.NotNull(chosenMeta);
        Assert.Null(engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(chosenInstId) }).Error);

        // 放 1 件普通原版物品满足录制幽灵最低手牌条件
        var itemTpl = Pool.Value.AllItems.First(c => Pool.Value.IsPlayerSpawnable(c) && string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase));
        var itemCore = new CardInstance(Repo.Value.GetCard(itemTpl.Id)!, CardTier.Bronze, null, "itm_ghost_hex_1");
        run.Cards[itemCore.InstanceId] = new RunState.CardEntry
        {
            InstanceId = itemCore.InstanceId,
            TemplateId = Guid.Parse(itemTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = itemCore
        };

        // 1. 无外部玩法 Mod 的海克斯局，HasTrueCustomCard 必须豁免 sys_hextech:，分区必须精确为 "hextech" 而非 "none"
        Assert.False(PvpGhostPool.HasTrueCustomCard(run));
        string partition = PvpGhostPool.ResolveGhostPoolPartitionLocal(run.CustomRules, PvpGhostPool.HasTrueCustomCard(run), modHost: null);
        Assert.Equal("hextech", partition);

        // 2. PreparePlayerGhost 必须成功录制出 "hextech" 分区幽灵且保留 sys_hextech:<id> 技能
        using var ghostPool = new PvpGhostPool();
        var prepared = ghostPool.PreparePlayerGhost(run, isCustomRule: true, poolPartition: partition);
        Assert.NotNull(prepared);
        var boardProp = typeof(PvpGhostPool.PreparedPlayerGhost).GetProperty("Board", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var ghostBoard = (PvpGhostPool.GhostBoard)boardProp.GetValue(prepared)!;
        Assert.Equal("hextech", ghostBoard.PoolPartition);
        Assert.Contains(ghostBoard.Skills, s => string.Equals(s.TemplateId, chosenMeta!.VisualBindingId, StringComparison.OrdinalIgnoreCase));

        // 3. ToPlayerState 必须通过虚拟模板回落完整还原对手的 sys_hextech: 技能（绝不丢弃）
        var oppState = PvpGhostPool.ToPlayerState(ghostBoard, Repo.Value);
        var restoredHexSkill = oppState.Skills.FirstOrDefault(s =>
            string.Equals(s.Template.Id, chosenMeta!.VisualBindingId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(restoredHexSkill);
        Assert.Empty(restoredHexSkill!.Template.Abilities);
        Assert.Empty(restoredHexSkill.Template.Auras);

        // 4. CardPool.ResolveSafeWireTemplateId 与 RunEngine.ResolveSafeWireGuid 必须返回对应 BaseVisualTemplateId
        string resolvedWire = Pool.Value.ResolveSafeWireTemplateId(chosenMeta!.VisualBindingId);
        Assert.Equal(chosenMeta.BaseVisualTemplateId, resolvedWire, ignoreCase: true);

        var resolveGuidMethod = typeof(RunEngine).GetMethod("ResolveSafeWireGuid", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var resolvedGuid = (Guid)resolveGuidMethod.Invoke(engine, new object?[] { chosenMeta.VisualBindingId, ECardType.Skill })!;
        Assert.Equal(Guid.Parse(chosenMeta.BaseVisualTemplateId), resolvedGuid);
    }

    [Fact]
    public void P1_All14OfficialStartingEvents_EachProducesRealEffect_IncludingTrophyHuntAndPartnerPortalCustom13Isolation()
    {
        Assert.Equal(14, OfficialStartingEventCatalog.All.Count);

        foreach (var ev in OfficialStartingEventCatalog.All)
        {
            var rules = new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.Standard,
                StartingOfficialEventIds = new List<string> { ev.Id }
            };
            var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20260802);
            var startOut = engine.StartRun();
            Assert.Null(startOut.Error);

            if (string.Equals(ev.GrantType, "skill", StringComparison.OrdinalIgnoreCase))
            {
                // 技能型官方活动（underground_resistance / annexian_sabotage）：必装入玩家技能栏
                Assert.Contains(run.Cards.Values, c =>
                    c.Owner == ECombatantId.Player
                    && c.Type == ECardType.Skill
                    && string.Equals(RunState.ResolveCoreTemplateId(c), ev.CardId, StringComparison.OrdinalIgnoreCase));
                if (string.Equals(ev.Id, OfficialStartingEventCatalog.UndergroundResistanceId, StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Contains(run.Cards.Values, c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
                }
            }
            else if (string.Equals(ev.Id, OfficialStartingEventCatalog.TrophyHuntId, StringComparison.OrdinalIgnoreCase))
            {
                // 直效型官方活动 trophy_hunt（无 SelectionContext，OnCardSelected 直接发 3 件青铜野怪战利品）：绝不可被静默跳过！
                int lootItems = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
                Assert.True(lootItems >= 1, $"官方活动 trophy_hunt 开局必须直接发放野怪战利品（实际获得 {lootItems} 件）");
                Assert.Equal(1u, run.Day);
                Assert.Equal(1u, run.Hour);
                Assert.Equal(ERunState.Choice, run.State);
            }
            else if (ev.TriggerDay > 1)
            {
                // 中后期官方奇遇（旅行社 D2 / 盛大开业 D3 / 街头庆典 D5 / 神秘教派·传送门·漫展 D6 / 神秘盲盒 D8）：
                // Day 1 不再强塞，正常进入 Day 1 Hour 1 Choice；待跨入第 ev.TriggerDay 天开日 Hour 1 时 0 耗时保底弹出且货架非空！
                Assert.Equal(1u, run.Day);
                Assert.Equal(1u, run.Hour);
                Assert.Equal(ERunState.Choice, run.State);
                Assert.Null(run.ActiveOpeningEventId);

                run.Day = (uint)(ev.TriggerDay - 1);
                run.Hour = (uint)Mode.Value.HoursInADay;
                var advMethod = typeof(RunEngine).GetMethod("AdvanceHourOrDayCore", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(advMethod);
                advMethod!.Invoke(engine, [new List<IGameSimEvent>(), true, null]);

                Assert.Equal((uint)ev.TriggerDay, run.Day);
                Assert.Equal(1u, run.Hour);
                Assert.Equal(ERunState.Encounter, run.State);
                Assert.Equal(ev.Id, run.ActiveOpeningEventId);
                Assert.True(run.SelectionSet.Count > 0, $"保底官方活动 {ev.Id} ({ev.NameZh}) 在第 {ev.TriggerDay} 天触发时货架不可为空");
            }
            else
            {
                // Day 1 交互型官方活动：开局必切入 0 耗时 Encounter 且 SelectionSet 非空
                Assert.Equal(1u, run.Day);
                Assert.Equal(1u, run.Hour);
                Assert.Equal(ERunState.Encounter, run.State);
                Assert.Equal(ev.Id, run.ActiveOpeningEventId);
                Assert.True(run.SelectionSet.Count > 0, $"官方活动 {ev.Id} ({ev.NameZh}) 开局货架不可为空");

                // P2 隔离验证：Partner Portal 开局不污染微缩世界专属 Custom_13
                if (string.Equals(ev.Id, OfficialStartingEventCatalog.PartnerPortalId, StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Equal(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_13, 0));
                }
            }
        }
    }

    // ── 修复包 A 专项回归测试（P0-1 / P1-1 / P1-2 / P1-4 / P1-6 / P1-7 / P2-1 / P2-3）──

    private sealed class RecordingLeaderboardSink : ISocialAndReplaySink
    {
        public List<RunLeaderboardSubmission> Submissions { get; } = new();
        public string SaveCombatReplay(CombatReplayRecord record) => record.ReplayId;
        public void RecordRunLeaderboard(RunLeaderboardSubmission submission) => Submissions.Add(submission);
        public void PublishSystemBroadcast(string? lobbyId, string msgType, string contentZh, object? meta = null) { }
    }

    private static string BuildSimpleCombatItemJson(string id, string name, int cooldownMs, int damage, int shield = 0, int critChance = 0)
    {
        var abilities = new Dictionary<string, object>
        {
            ["0"] = new
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Trigger = new Dictionary<string, object> { ["$type"] = "TTriggerOnCardFired" },
                Action = new Dictionary<string, object>
                {
                    ["$type"] = "TActionPlayerDamage",
                    ["Target"] = new Dictionary<string, object> { ["$type"] = "TTargetPlayerRelative", ["TargetMode"] = "Opponent" }
                }
            }
        };
        var attrs = new Dictionary<string, double>
        {
            ["BuyPrice"] = 2,
            ["SellPrice"] = 1,
            ["CooldownMax"] = cooldownMs,
            ["DamageAmount"] = damage
        };
        if (critChance > 0) attrs["CritChance"] = critChance;
        if (shield > 0)
        {
            attrs["ShieldApplyAmount"] = shield;
            abilities["1"] = new
            {
                Id = "1",
                ActiveIn = "HandOnly",
                Trigger = new Dictionary<string, object> { ["$type"] = "TTriggerOnCardFired" },
                Action = new Dictionary<string, object>
                {
                    ["$type"] = "TActionPlayerShieldApply",
                    ["Target"] = new Dictionary<string, object> { ["$type"] = "TTargetPlayerRelative", ["TargetMode"] = "Self" }
                }
            };
        }
        return JsonSerializer.Serialize(new
        {
            Id = id,
            Type = "Item",
            InternalName = name,
            StartingTier = "Bronze",
            Size = "Small",
            Heroes = new[] { "Common" },
            Tags = new[] { "Weapon" },
            HiddenTags = Array.Empty<string>(),
            Tiers = new Dictionary<string, object>
            {
                ["Bronze"] = new
                {
                    AbilityIds = abilities.Keys.ToArray(),
                    AuraIds = Array.Empty<string>(),
                    Attributes = attrs
                }
            },
            Abilities = abilities,
            Auras = new Dictionary<string, object>()
        });
    }

    [Fact]
    public void P0_1_P1_2_SinglePlayerHextech_OnlyBuffsPlayerAndNeverBuffsMonsterOrOpponent()
    {
        var shared = SharedGameDataFixture.Shared;
        string itemId = Guid.NewGuid().ToString("D");
        string itemJson = BuildSimpleCombatItemJson(itemId, "HexTest_BalancedBlade", cooldownMs: 2000, damage: 100, shield: 100, critChance: 0);
        using var overlay = shared.CreateMemoryOverlay(customCards: [(itemId, itemJson)]);

        var tpl = overlay.Repo.GetCard(itemId)!;
        var p1Base = new PlayerState("player", "Player", "Vanessa", 5000);
        p1Base.Hand.TryAddAuto(new CardInstance(tpl, CardTier.Bronze, null, "p1_blade"));
        var p2Base = new PlayerState("opponent", "Monster", "Common", 5000);
        p2Base.Hand.TryAddAuto(new CardInstance(tpl, CardTier.Bronze, null, "p2_blade"));

        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var p1HexMods = CombatModifiers.FromRulesAndDay(
            rules,
            day: 5,
            isBossRush: false,
            isPve: true,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: null,
            customMutators: null,
            activeHextechIds: ["hex_p_crit_singularity", "hex_s_sharp_edge", "hex_s_iron_shell", "hex_p_double_cast"]);

        var simHex = CombatSimulator.Simulate(
            overlay.Repo,
            p1Base,
            p2Base,
            seed: 20261209,
            combatType: "PVE",
            recordTimeline: false,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: p1HexMods,
            sandstormEnabled: false);

        // 1. P2（野怪/无海克斯对手）每次造成伤害必须严格为原值 100（绝不可享受锋锐打磨 1.2x 或暴击奇点 285% 暴击），护盾必须严格为原值 100（绝不享受钢铁护壳 1.25x）
        var p2DmgEvents = simHex.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.SourcePlayerId == "opponent").ToList();
        var p2ShieldEvents = simHex.Events.Where(e => e.Type == CombatEventType.ShieldApplied && e.SourcePlayerId == "opponent").ToList();
        var p1DmgEvents = simHex.Events.Where(e => e.Type == CombatEventType.DamageApplied && e.SourcePlayerId == "player").ToList();
        var p1ShieldEvents = simHex.Events.Where(e => e.Type == CombatEventType.ShieldApplied && e.SourcePlayerId == "player").ToList();

        Assert.NotEmpty(p2DmgEvents);
        Assert.NotEmpty(p2ShieldEvents);
        Assert.All(p2DmgEvents, e =>
        {
            Assert.False(e.IsCrit, "玩家选择暴击奇点+锋锐打磨后，0 暴击野怪绝不可触发暴击");
            Assert.Equal(100, e.Value);
        });
        Assert.All(p2ShieldEvents, e => Assert.Equal(100, e.Value));

        // 2. P1（玩家）必须实际享受到己方海克斯：非暴击护盾 100*1.25=125、暴击护盾 100*1.25*2.85=356；直伤暴击达到 342；连发导致出伤次数明显高于 P2
        Assert.NotEmpty(p1ShieldEvents);
        Assert.All(p1ShieldEvents, e => Assert.Equal(e.IsCrit ? 312 : 120, e.Value));
        Assert.True(p1DmgEvents.Any(e => e.IsCrit && e.Value >= 300), "玩家选择暴击奇点+锋锐打磨后应能打出 260% 暴击倍率增伤");
        Assert.True(p1DmgEvents.Count > p2DmgEvents.Count, "玩家选择双生回响后主动物品应触发额外 Multicast，而野怪绝不获得");
    }

    [Fact]
    public void P0_1_TournamentSymmetricHumanPvp_WithDistinctHextechs_Is100PercentMirrorSymmetricAcrossOrderAndCacheRestart()
    {
        var shared = SharedGameDataFixture.Shared;
        string itemId = Guid.NewGuid().ToString("D");
        string itemJson = BuildSimpleCombatItemJson(itemId, "HexSym_DuelBlade", cooldownMs: 1800, damage: 110, shield: 80, critChance: 10);
        using var overlay = shared.CreateMemoryOverlay(customCards: [(itemId, itemJson)]);

        static (RunState Run, RunEngine Engine, string PvpCardId) CreateTourneyHexRun(
            SharedGameDataFixture.SharedGameDataSnapshot sharedSnap,
            SharedTestOverlay ov,
            PvpGhostPool ghosts,
            LobbyStore lobbies,
            TournamentPvpCoordinator pvpCoord,
            Persistence db,
            Guid tsid,
            string accountId,
            string username,
            CustomRunRuleSet rules,
            string cardTplId,
            string cardInstId,
            IReadOnlyList<string> hextechIds)
        {
            var run = new RunState
            {
                RunId = $"hex_sym_{accountId}_{Guid.NewGuid():N}",
                AccountId = accountId,
                Username = username,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Tournament,
                TournamentSessionId = tsid,
                Day = 4,
                Hour = 6,
                State = ERunState.Choice,
                StartSelectionDone = true,
                CustomRules = rules.CloneNormalized(),
                RngSeed = 20261209
            };
            run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 1800;
            run.PlayerAttributes[EPlayerAttributeType.Health] = 1800;
            run.PlayerAttributes[EPlayerAttributeType.Gold] = 20;
            run.PlayerAttributes[EPlayerAttributeType.Income] = 8;
            run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
            run.PlayerAttributes[EPlayerAttributeType.Level] = 5;
            foreach (string hx in hextechIds)
                run.ActiveHextechIds.Add(hx);

            var tpl = ov.Repo.GetCard(cardTplId)!;
            var ci = new CardInstance(tpl, CardTier.Bronze, null, cardInstId);
            var entry = new RunState.CardEntry
            {
                InstanceId = cardInstId,
                TemplateId = Guid.Parse(cardTplId),
                Type = ECardType.Item,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_0,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                CoreCard = ci
            };
            run.Cards[cardInstId] = entry;
            run.SyncEntryFromCoreCardAndDiff(entry);

            string pvpInstId = $"pvp_hex_{accountId}";
            run.Cards[pvpInstId] = new RunState.CardEntry
            {
                InstanceId = pvpInstId,
                TemplateId = Guid.Parse(ShopEngine.Hour6PvpCardId),
                Type = ECardType.PvpEncounter,
                Section = null,
                Socket = EContainerSocketId.Socket_0,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze
            };
            run.SelectionSet.Add(pvpInstId);
            run.SelectionRules = new TSelectionContextRules { CanExit = false, SelectionIsFree = true };

            var engine = new RunEngine(
                run, ov.Pool, ov.Monsters, ov.LevelUps, ov.Mode, ov.Repo, ghosts,
                sharedSnap.ArchetypeIndex, playerRules: null, lobbies: lobbies, sessions: null, pvpCoordinator: pvpCoord, db: db);
            return (run, engine, pvpInstId);
        }

        // 共享同一个 LobbyStore 与同一场锦标赛（确保三组测试使用完全相同的 BattleSeed 与规范账号对），
        // 分别在独立 SQLite 持久化实例下验证：① P1 先手 + P2 命中缓存；② P2 先手 + P1 命中缓存；③ P1 先手后服务重启清空内存缓存、P2 无缓存重跑。
        string sharedRoot = Path.Combine(Path.GetTempPath(), $"bazaar_hex_sym_root_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sharedRoot);
        Persistence? lobbyDb = null;
        try
        {
            lobbyDb = new Persistence(Path.Combine(sharedRoot, "lobby.db"));
            var accounts = new AccountStore(lobbyDb);
            var lobbies = new LobbyStore(lobbyDb);
            var ghosts = new PvpGhostPool();

            var accA = accounts.GetOrCreateByName("HexSymA", "game", "da");
            var accB = accounts.GetOrCreateByName("HexSymB", "game", "db");
            string aidA = accA.AccountId.ToString("N");
            string aidB = accB.AccountId.ToString("N");
            string canonP1Id = string.Compare(aidA, aidB, StringComparison.OrdinalIgnoreCase) <= 0 ? aidA : aidB;
            string canonP2Id = canonP1Id == aidA ? aidB : aidA;
            var accP1 = canonP1Id == aidA ? accA : accB;
            var accP2 = canonP2Id == aidA ? accA : accB;

            var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
            var lobby = lobbies.Create(accP1, "海克斯锦标赛对称测试房", "Tournament", playerCap: 2, isPublic: true);
            lobby.Rules = rules.CloneNormalized();
            Assert.True(lobbies.JoinWithResult(lobby.Code, accP2).Ok);
            Guid tsid = Guid.NewGuid();
            lobbies.StartCountdown(lobby.LobbyId, tsid);
            lobbies.EnsureAndGetAssignment(lobby, 4u, canonP1Id, null);

            // P1 携高爆发攻速海克斯，P2 携护盾+连发海克斯（故意高度不对称）
            string[] hexP1 = ["hex_p_crit_singularity", "hex_s_sharp_edge", "hex_g_overclock_core"];
            string[] hexP2 = ["hex_s_iron_shell", "hex_g_titan_blessing", "hex_p_double_cast"];

            (string Winner, CombatSim SimP1, CombatSim SimP2) ExecutePair(string caseTag, bool orderP1First, bool simulateRestartBeforeSecond)
            {
                Persistence? caseDb = null;
                try
                {
                    caseDb = new Persistence(Path.Combine(sharedRoot, $"case_{caseTag}.db"));
                    var pvpCoord = new TournamentPvpCoordinator(caseDb, lobbies);

                    var (runP1, engP1, pvpCardP1) = CreateTourneyHexRun(shared, overlay, ghosts, lobbies, pvpCoord, caseDb, tsid, canonP1Id, "HexP1", rules, itemId, "hex_p1_wep", hexP1);
                    var (runP2, engP2, pvpCardP2) = CreateTourneyHexRun(shared, overlay, ghosts, lobbies, pvpCoord, caseDb, tsid, canonP2Id, "HexP2", rules, itemId, "hex_p2_wep", hexP2);

                    lobbies.RecordRunProgress(lobby, canonP1Id, runP1);
                    lobbies.RecordRunProgress(lobby, canonP2Id, runP2);

                    var buildLockMethod = typeof(RunEngine).GetMethod("BuildLockedPvpBoardSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var lockP1 = (LockedPvpBoard)buildLockMethod.Invoke(engP1, null)!;
                    var lockP2 = (LockedPvpBoard)buildLockMethod.Invoke(engP2, null)!;
                    Assert.NotNull(lockP1.ActiveHextechIds);
                    Assert.NotNull(lockP2.ActiveHextechIds);
                    Assert.Equal(hexP1, lockP1.ActiveHextechIds);
                    Assert.Equal(hexP2, lockP2.ActiveHextechIds);

                    pvpCoord.LockPlayerBoardForDay(tsid, 4u, lockP1);
                    pvpCoord.LockPlayerBoardForDay(tsid, 4u, lockP2);

                    RunEngine.Outcome outP1, outP2;
                    if (orderP1First)
                    {
                        outP1 = engP1.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCardP1) });
                        if (simulateRestartBeforeSecond)
                        {
                            var restartedCoord = new TournamentPvpCoordinator(caseDb, lobbies);
                            var engP2Restarted = new RunEngine(runP2, overlay.Pool, overlay.Monsters, overlay.LevelUps, overlay.Mode, overlay.Repo, ghosts,
                                shared.ArchetypeIndex, playerRules: null, lobbies: lobbies, sessions: null, pvpCoordinator: restartedCoord, db: caseDb);
                            outP2 = engP2Restarted.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCardP2) });
                        }
                        else
                        {
                            outP2 = engP2.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCardP2) });
                        }
                    }
                    else
                    {
                        outP2 = engP2.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCardP2) });
                        outP1 = engP1.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCardP1) });
                    }

                    Assert.NotNull(outP1.Combat);
                    Assert.NotNull(outP2.Combat);
                    var resolved = pvpCoord.TryGetResolvedMatch(tsid, 4u, canonP1Id, canonP2Id);
                    Assert.NotNull(resolved);
                    return (resolved!.WinnerAccountId, outP1.Combat!, outP2.Combat!);
                }
                finally
                {
                    caseDb?.Dispose();
                    SqliteConnection.ClearAllPools();
                }
            }

            var (winOrderA, simA1, simA2) = ExecutePair("p1_first", orderP1First: true, simulateRestartBeforeSecond: false);
            var (winOrderB, simB1, simB2) = ExecutePair("p2_first", orderP1First: false, simulateRestartBeforeSecond: false);
            var (winRestart, simR1, simR2) = ExecutePair("restart", orderP1First: true, simulateRestartBeforeSecond: true);

            // 1. 无论先手/后手缓存命中/重启无缓存重跑，权威胜者与镜像胜负 100% 一致
            Assert.Equal(winOrderA, winOrderB);
            Assert.Equal(winOrderA, winRestart);
            Assert.NotEqual(simA1.Winner, simA2.Winner);
            Assert.Equal(simA1.Winner, simB1.Winner);
            Assert.Equal(simA2.Winner, simB2.Winner);
            Assert.Equal(simA1.Winner, simR1.Winner);
            Assert.Equal(simA2.Winner, simR2.Winner);

            // 2. 同一场对局下，三种执行路径的帧数 100% 精确相等，彻底守住 P0-40 绝对镜像对称
            Assert.Equal(simA1.Frames.Count, simA2.Frames.Count);
            Assert.Equal(simA1.Frames.Count, simB1.Frames.Count);
            Assert.Equal(simA1.Frames.Count, simB2.Frames.Count);
            Assert.Equal(simA1.Frames.Count, simR1.Frames.Count);
            Assert.Equal(simA1.Frames.Count, simR2.Frames.Count);
        }
        finally
        {
            lobbyDb?.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(sharedRoot)) Directory.Delete(sharedRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P1_1_HextechBonusGrant_UsesLegalEnchantmentsAndAutoSellsWhenBoardAndStashFull()
    {
        // 1. 校验 PickRandomLegalEnchantment：无附魔模板返回 null，绝不返回废附魔 Mystical/Ethereal，保留合法 Tiny
        var noEnchantTpl = new CardTemplate { Id = "test_no_ench", Type = "Item", Size = "Small" };
        Assert.Null(ShopEngine.PickRandomLegalEnchantment(noEnchantTpl, new Random(1)));
        Assert.False(ShopEngine.HasLegalEnchantment(noEnchantTpl));

        var deprecatedOnlyTpl = new CardTemplate
        {
            Id = "test_deprecated_only",
            Type = "Item",
            Size = "Small",
            Enchantments = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Mystical"] = new EnchantmentData(),
                ["Ethereal"] = new EnchantmentData()
            }
        };
        Assert.False(ShopEngine.HasLegalEnchantment(deprecatedOnlyTpl));
        Assert.Null(ShopEngine.PickRandomLegalEnchantment(deprecatedOnlyTpl, new Random(1)));

        var tinyOnlyTpl = new CardTemplate
        {
            Id = "test_tiny_only",
            Type = "Item",
            Size = "Medium",
            Enchantments = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tiny"] = new EnchantmentData(),
                ["Mystical"] = new EnchantmentData()
            }
        };
        Assert.True(ShopEngine.HasLegalEnchantment(tinyOnlyTpl));
        for (int i = 0; i < 10; i++)
            Assert.Equal("Tiny", ShopEngine.PickRandomLegalEnchantment(tinyOnlyTpl, new Random(100 + i)));

        // 2. 手牌 10 格 + 仓库 10 格全满时，触发棱彩军械库赠卡必须自动折卖入账，绝不静默吞卡且不产生无槽幽灵卡
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261210);
        engine.StartRun();
        run.UnlockedSlots = 0b11_1111_1111;
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.StashGrid.UnlockedMask = 0b11_1111_1111;

        var smallItem = Pool.Value.AllItems.First(c => Pool.Value.IsPlayerSpawnable(c) && string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase));
        var smallCoreTpl = Repo.Value.GetCard(smallItem.Id)!;
        var registerMethod = typeof(RunEngine).GetMethod("RegisterSpawnedCoreCard", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var fillEvents = new List<IGameSimEvent>();
        for (int s = 0; s < 10; s++)
        {
            var handCi = new CardInstance(smallCoreTpl, CardTier.Bronze, null, $"itm_fill_h_{s}");
            Assert.NotNull(registerMethod.Invoke(engine, new object?[] { handCi, EInventorySection.Hand, s, false, fillEvents }));
            var stashCi = new CardInstance(smallCoreTpl, CardTier.Bronze, null, $"itm_fill_s_{s}");
            Assert.NotNull(registerMethod.Invoke(engine, new object?[] { stashCi, EInventorySection.Stash, s, false, fillEvents }));
        }

        int goldBefore = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int ownedCountBefore = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);

        var grantMethod = typeof(RunEngine).GetMethod("GrantRandomBonusItemsForHextech", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var grantEvents = new List<IGameSimEvent>();
        grantMethod.Invoke(engine, new object?[] { 2, false, true, "hex_p_prismatic_armory", grantEvents });

        int goldAfter = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int ownedCountAfter = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);

        Assert.Equal(ownedCountBefore, ownedCountAfter);
        Assert.True(goldAfter > goldBefore, $"手牌与仓库全满时赠卡应自动折卖补偿金币（before={goldBefore}, after={goldAfter}）");
        Assert.DoesNotContain(run.Cards.Values, c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && !c.Socket.HasValue);
    }

    [Fact]
    public void P1_4_HextechEmptyShelfExit_ClearsPendingStateAndDoesNotReenterInfiniteLoop()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261211);
        Assert.Null(engine.StartRun().Error);

        Assert.True(run.IsInHextechSelection);
        Assert.Equal(1, run.PendingHextechStage);

        // 模拟极端异常边界导致海克斯货架为空
        run.SelectionSet.Clear();
        var exitOut = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);

        Assert.False(run.IsInHextechSelection);
        Assert.Equal(0, run.PendingHextechStage);
        Assert.Equal(1, run.HextechStageIndex);
        Assert.Empty(run.HextechOfferIds);
        Assert.Equal(0, run.HextechRerollsLeft);
        Assert.Equal(ERunState.Choice, run.State);
    }

    [Fact]
    public void P1_7_DailyChallengeClearsFixedLineup_AndLeaderboardIsolatesUnfairSoloConfigs()
    {
        // 1. 每日挑战 CloneNormalized 与 StartRun 均强清 FixedLineup 与 SelectedGhostLineupId
        var dirtyDaily = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.DailyChallenge,
            GhostOpponentMode = EGhostOpponentMode.FixedLineup,
            SelectedGhostLineupId = "weak_farm_lineup_01",
            StartingOfficialEventIds = [OfficialStartingEventCatalog.PartnerPortalId],
            AllowMultiplePartnerPortals = true
        };
        var normalizedDaily = dirtyDaily.CloneNormalized();
        Assert.Equal(EGhostOpponentMode.Random, normalizedDaily.GhostOpponentMode);
        Assert.Null(normalizedDaily.SelectedGhostLineupId);
        Assert.Empty(normalizedDaily.StartingOfficialEventIds);
        Assert.False(normalizedDaily.AllowMultiplePartnerPortals);

        // 2. 排行榜公平隔离：非锦标赛单人局携带 FixedLineup / StartingOfficialEventIds / AllowMultiplePartnerPortals 禁止入正式榜
        var publishMethod = typeof(RunEngine).GetMethod("PublishEndRunRecords", BindingFlags.Instance | BindingFlags.NonPublic)!;

        int RunPublishAndCount(CustomRunRuleSet r)
        {
            var sink = new RecordingLeaderboardSink();
            var run = new RunState
            {
                RunId = "lb_" + Guid.NewGuid().ToString("N")[..10],
                AccountId = "acc_lb_test",
                Username = "LbTester",
                GameModeId = Pool.Value.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                CustomRules = r.CloneNormalized(),
                Day = 10,
                Victories = 10,
                RngSeed = 20261212
            };
            var eng = new RunEngine(run, Pool.Value, Monsters.Value, LevelUps.Value, Mode.Value, Repo.Value, new PvpGhostPool(), socialSink: sink);
            publishMethod.Invoke(eng, new object[] { true, false });
            return sink.Submissions.Count;
        }

        Assert.Equal(0, RunPublishAndCount(new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.EndlessTower,
            GhostOpponentMode = EGhostOpponentMode.FixedLineup,
            SelectedGhostLineupId = "weak_lineup"
        }));
        Assert.Equal(0, RunPublishAndCount(new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            StartingOfficialEventIds = [OfficialStartingEventCatalog.UndergroundResistanceId]
        }));
        Assert.Equal(0, RunPublishAndCount(new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            AllowMultiplePartnerPortals = true
        }));

        // 3. 正常公平单人局（海克斯模式 / 经典标准 / 每日挑战）必须正常写入排行榜，零误伤
        Assert.Equal(1, RunPublishAndCount(new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments }));
        Assert.Equal(1, RunPublishAndCount(new CustomRunRuleSet { SpecialModeId = ESpecialModeId.Standard }));
        Assert.Equal(1, RunPublishAndCount(new CustomRunRuleSet { SpecialModeId = ESpecialModeId.DailyChallenge }));
    }

    [Fact]
    public void P2_3_ApplyRoomRulesToAiMirror_SyncsSkillTypeOfficialStartingEvents()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.Standard,
            StartingOfficialEventIds =
            [
                OfficialStartingEventCatalog.UndergroundResistanceId,
                OfficialStartingEventCatalog.AnnexianSabotageId,
                OfficialStartingEventCatalog.PartnerPortalId // 非技能直授型活动，应安全跳过
            ]
        };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261213);
        engine.StartRun();

        var aiMirror = new PlayerState("ai_opp", "Bot", "Vanessa", 500);
        var applyMethod = typeof(RunEngine).GetMethod("ApplyTournamentRulesToAiBot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        applyMethod.Invoke(engine, new object[] { aiMirror, run.CustomRules });

        Assert.Contains(aiMirror.Skills, s => string.Equals(s.Template.Id, OfficialStartingEventCatalog.UndergroundResistanceSkillCardId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(aiMirror.Skills, s => string.Equals(s.Template.Id, OfficialStartingEventCatalog.AnnexianSabotageSkillCardId, StringComparison.OrdinalIgnoreCase));
    }

    // ── #29 独立验收补充回归（木桩海克斯透传 / 零拷贝 ICaseInsensitiveReadOnlySet / 全池耗尽 CanExit==true）──

    [Fact]
    public void AuditFix1_CombatAnalyticsEngine_AnalyzeBoard_PreservesAllP1HextechModifiers_AndKeepsDummyNeutral()
    {
        var shared = SharedGameDataFixture.Shared;
        string itemId = Guid.NewGuid().ToString("D");
        string itemJson = BuildSimpleCombatItemJson(itemId, "HexDummy_TestBlade", cooldownMs: 2000, damage: 100, shield: 100, critChance: 0);
        using var overlay = shared.CreateMemoryOverlay(customCards: [(itemId, itemJson)]);

        var tpl = overlay.Repo.GetCard(itemId)!;
        var playerBoard = new PlayerState("player", "Player", "Vanessa", 2000) { Day = 7, Hour = 4 };
        playerBoard.Hand.TryAddAuto(new CardInstance(tpl, CardTier.Bronze, null, "dummy_test_blade"));

        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var hexMods = CombatModifiers.FromRulesAndDay(
            rules,
            day: 7,
            isBossRush: false,
            isPve: true,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: null,
            customMutators: null,
            activeHextechIds: ["hex_p_crit_singularity", "hex_s_sharp_edge", "hex_s_iron_shell", "hex_p_double_cast", "hex_s_quick_hands"],
            p2HextechIds: ["hex_p_crit_singularity", "hex_s_sharp_edge", "hex_s_iron_shell", "hex_p_double_cast", "hex_s_quick_hands"]);

        // 1. 核验 BuildBoardDummyModifiers 透传全部 7 个 P1 海克斯字段且全部 P2 侧字段严格中性
        var buildDummyMethod = typeof(CombatAnalyticsEngine).GetMethod("BuildBoardDummyModifiers", BindingFlags.Static | BindingFlags.NonPublic)!;
        var dummyMods = Assert.IsType<CombatModifiers>(buildDummyMethod.Invoke(null, new object?[] { hexMods, 20_000, false }));
        Assert.Equal(hexMods.CooldownReductionP1Pct, dummyMods.CooldownReductionP1Pct, precision: 6);
        Assert.Equal(hexMods.MinCooldownFloorP1Ms, dummyMods.MinCooldownFloorP1Ms);
        Assert.Equal(hexMods.DamageAndDotMultiplierP1, dummyMods.DamageAndDotMultiplierP1, precision: 6);
        Assert.Equal(hexMods.BonusMulticastP1, dummyMods.BonusMulticastP1);
        Assert.Equal(hexMods.BonusCritChanceP1, dummyMods.BonusCritChanceP1);
        Assert.Equal(hexMods.CritPercentMultiplierOverrideP1, dummyMods.CritPercentMultiplierOverrideP1);
        Assert.Equal(hexMods.ShieldAndRegenMultiplierP1, dummyMods.ShieldAndRegenMultiplierP1, precision: 6);

        Assert.Equal(1.0, dummyMods.HealthMultiplierP2, precision: 6);
        Assert.Equal(1.0, dummyMods.OffenseMultiplierP2, precision: 6);
        Assert.Equal(0.0, dummyMods.CooldownReductionP2Pct, precision: 6);
        Assert.Null(dummyMods.MinCooldownFloorP2Ms);
        Assert.Equal(1.0, dummyMods.DamageAndDotMultiplierP2, precision: 6);
        Assert.Equal(0, dummyMods.BonusMulticastP2);
        Assert.Equal(0, dummyMods.BonusCritChanceP2);
        Assert.Null(dummyMods.CritPercentMultiplierOverrideP2);
        Assert.Equal(1.0, dummyMods.ShieldAndRegenMultiplierP2, precision: 6);

        // 2. 端到端 AnalyzeBoard 对比：带海克斯木桩输出与护盾必须显著高于无海克斯基线
        var baseline = CombatAnalyticsEngine.AnalyzeBoard(overlay.Repo, playerBoard, new BoardAnalysisOptions
        {
            SampleCount = 4,
            BaseSeed = 20261209,
            TargetHealth = 50_000,
            HorizonMs = 10_000,
            SandstormEnabled = false,
            Modifiers = CombatModifiers.None
        });
        var withHex = CombatAnalyticsEngine.AnalyzeBoard(overlay.Repo, playerBoard, new BoardAnalysisOptions
        {
            SampleCount = 4,
            BaseSeed = 20261209,
            TargetHealth = 50_000,
            HorizonMs = 10_000,
            SandstormEnabled = false,
            Modifiers = hexMods
        });

        Assert.True(withHex.AvgTotalDamage > baseline.AvgTotalDamage * 2.0,
            $"军师木桩分析必须继承 P1 海克斯增益（baseline={baseline.AvgTotalDamage}, withHex={withHex.AvgTotalDamage}）");
        Assert.True(withHex.AvgTotalDefense > baseline.AvgTotalDefense * 2.0,
            $"军师木桩防御分析必须继承 P1 护盾/连发/冷却海克斯增益（baseline={baseline.AvgTotalDefense}, withHex={withHex.AvgTotalDefense}）");
    }

    private sealed class CountingZeroCopyAssetSet : ICaseInsensitiveReadOnlySet
    {
        private readonly HashSet<string> _baseSet;
        private readonly HashSet<string> _excluded;
        public int EnumerationCount { get; private set; }

        public CountingZeroCopyAssetSet(IEnumerable<string> baseIds, IEnumerable<string> excludedIds)
        {
            _baseSet = new HashSet<string>(baseIds, StringComparer.OrdinalIgnoreCase);
            _excluded = new HashSet<string>(excludedIds, StringComparer.OrdinalIgnoreCase);
        }

        public int Count => _baseSet.Count - _excluded.Count(id => _baseSet.Contains(id));
        public bool Contains(string item) => item != null && !_excluded.Contains(item) && _baseSet.Contains(item);
        public IEnumerator<string> GetEnumerator()
        {
            EnumerationCount++;
            foreach (string id in _baseSet)
                if (!_excluded.Contains(id)) yield return id;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public bool IsSubsetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool IsSupersetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool IsProperSubsetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool IsProperSupersetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool Overlaps(IEnumerable<string> other) => throw new NotSupportedException();
        public bool SetEquals(IEnumerable<string> other) => throw new NotSupportedException();
    }

    [Fact]
    public void AuditFix2_SpawnQueryEngine_ReusesICaseInsensitiveReadOnlySet_ZeroCopyWithoutEnumeration()
    {
        var sampleItems = Pool.Value.AllItems
            .Where(c => Pool.Value.IsPlayerSpawnable(c) && Guid.TryParse(c.Id, out _))
            .Take(6)
            .ToList();
        Assert.True(sampleItems.Count >= 4);

        string excludedId = sampleItems[0].Id;
        var zeroCopySet = new CountingZeroCopyAssetSet(sampleItems.Select(c => c.Id), [excludedId]);

        var idListJson = JsonSerializer.Serialize(new
        {
            Type = "TSpawnContext",
            SelectionMethod = "Random",
            Limit = new Dictionary<string, object> { ["$type"] = "TFixedValue", ["Value"] = 3 },
            Groups = new object[]
            {
                new
                {
                    Filters = new object[]
                    {
                        new
                        {
                            Type = "TSpawnFilterIdList",
                            Ids = sampleItems.Select(c => c.Id).ToArray()
                        }
                    }
                }
            }
        });
        var spawnCtx = JsonSerializer.Deserialize<RuleNode>(idListJson)!;
        var player = new PlayerState("p1", "Player", "Vanessa", 300);
        var ctx = new RuleExecutionContext(Repo.Value, RuleScope.OutOfCombat, player, player, new Random(20261209))
        {
            CurrentDay = 3,
            CurrentHour = 1
        };

        var spawned = SpawnQueryEngine.SpawnCards(spawnCtx, ctx, defaultCountOverride: 3, ownedMaxTiers: null, validAssetIds: zeroCopySet);

        Assert.Equal(0, zeroCopySet.EnumerationCount);
        Assert.NotEmpty(spawned);
        Assert.DoesNotContain(spawned, c => string.Equals(c.Template.Id, excludedId, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AuditFix3_DealHextechAugmentOffer_WhenPoolExhausted_SetsCanExitTrueAndExitsCleanlyWithoutLoop()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261214);
        Assert.Null(engine.StartRun().Error);

        // 先耗尽全部 27 枚海克斯（模拟极端长无尽全池耗尽边界）
        run.ActiveHextechIds.Clear();
        foreach (var aug in HextechAugmentCatalog.All)
            run.ActiveHextechIds.Add(aug.Id);

        run.PendingHextechStage = 4;
        run.HextechRerollsLeft = 1;
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);
        shop.DealHextechAugmentOffer(stage: 4, isReroll: false);

        Assert.Empty(run.SelectionSet);
        Assert.Empty(run.HextechOfferIds);
        Assert.True(run.SelectionRules.CanExit, "全池耗尽空货架时必须放开 CanExit=true，避免客户端隐藏退出按钮造成 UI 软锁");
        Assert.Null(run.SelectionRules.RerollRules);
        Assert.Equal(0u, run.RerollsRemaining);

        var exitOut = engine.Handle(new ExitCurrentStateCommand());
        Assert.Null(exitOut.Error);
        Assert.False(run.IsInHextechSelection);
        Assert.Equal(0, run.PendingHextechStage);
        Assert.Equal(4, run.HextechStageIndex);
        Assert.Equal(ERunState.Choice, run.State);
    }

    [Theory]
    [InlineData(1, 980375606)]
    [InlineData(5, 20261222)]
    public void BUG_JBMR_PotionBelt_GrantsSilverPotionForHeroWithoutPotions(uint day, int seed)
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Pygmalien, seed: seed);
        Assert.Null(engine.StartRun().Error);
        run.Day = day;

        // 清理开局自带手牌，确保只检查炼金腰带发放的新物品
        var handBefore = run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand).Select(c => c.InstanceId).ToHashSet();
        var aug = HextechAugmentCatalog.All.FirstOrDefault(a => string.Equals(a.Id, "hex_s_potion_belt", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(aug);

        var applyMethod = typeof(RunEngine).GetMethod(
            "ApplyHextechInstantEffects",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(applyMethod);

        var events = new List<IGameSimEvent>();
        var dirty = new HashSet<string>();
        applyMethod!.Invoke(engine, new object[] { aug!, events, dirty });

        var grantedIds = run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand).Select(c => c.InstanceId).Except(handBefore).ToList();
        Assert.Single(grantedIds);

        var granted = run.Cards[grantedIds[0]];
        var coreTpl = Repo.Value.GetCard(granted.TemplateId.ToString());
        Assert.NotNull(coreTpl);

        bool isPotion = (coreTpl!.Tags?.Contains("Potion", StringComparer.OrdinalIgnoreCase) ?? false)
            || (coreTpl.HiddenTags?.Contains("Potion", StringComparer.OrdinalIgnoreCase) ?? false);
        Assert.True(isPotion, $"炼金腰带必须发放 Potion 标签物品，实际发放: {coreTpl.InternalName} ({granted.TemplateId})");
        Assert.NotEqual("18e2e46f-6419-44b3-80fa-11b13bc7b831", coreTpl.Id);
        Assert.Equal(ETier.Silver, granted.Tier);
    }

    [Theory]
    [InlineData(1, ETier.Silver)]
    [InlineData(4, ETier.Gold)]
    [InlineData(7, ETier.Diamond)]
    public void HextechBloodPact_GrantsItemsOneTierAboveCurrentDay(uint day, ETier expectedTier)
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261223 + (int)day);
        Assert.Null(engine.StartRun().Error);
        run.Day = day;

        var ownedBefore = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && (c.Section == EInventorySection.Hand || c.Section == EInventorySection.Stash))
            .Select(c => c.InstanceId)
            .ToHashSet();
        var aug = HextechAugmentCatalog.All.FirstOrDefault(a => string.Equals(a.Id, "hex_p_blood_pact", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(aug);

        var applyMethod = typeof(RunEngine).GetMethod(
            "ApplyHextechInstantEffects",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(applyMethod);

        var events = new List<IGameSimEvent>();
        var dirty = new HashSet<string>();
        applyMethod!.Invoke(engine, new object[] { aug!, events, dirty });

        var granted = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && (c.Section == EInventorySection.Hand || c.Section == EInventorySection.Stash) && !ownedBefore.Contains(c.InstanceId))
            .ToList();
        Assert.NotEmpty(granted);
        foreach (var item in granted)
        {
            var coreTpl = Repo.Value.GetCard(item.TemplateId.ToString());
            Assert.NotNull(coreTpl);
            var expectedClamped = SpawnQueryEngine.ClampToSupportedTier(coreTpl!, expectedTier switch
            {
                ETier.Silver => CardTier.Silver,
                ETier.Gold => CardTier.Gold,
                ETier.Diamond => CardTier.Diamond,
                _ => CardTier.Gold,
            });
            Assert.Equal(expectedClamped.ToString(), item.Tier.ToString());
        }
    }

    [Fact]
    public void B288_EnsurePendingHour6PvpOpponentLocked_SyncsOpponentHeroWithPreview()
    {
        var rules = new CustomRunRuleSet();
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261224);
        Assert.Null(engine.StartRun().Error);

        run.State = ERunState.Choice;
        run.Day = 3;
        run.Hour = 6;
        run.OpponentHero = EHero.Pygmalien; // 模拟残留的旧英雄字段
        run.PendingPvpGhost = new PvpGhostPool.GhostBoard
        {
            BoardId = "b288_jules_d3",
            Hero = "Jules",
            DisplayName = "ChefPreview",
            Day = 3,
            Wins = 2,
            Prestige = 15,
            Level = 4,
            HealthMax = 650,
            Gold = 10,
            Income = 5,
            PoolPartition = PvpGhostPool.StandardPartition,
            IsCustomRule = false,
            Items = new List<PvpGhostPool.GhostItem>(),
        };

        var lockMethod = typeof(RunEngine).GetMethod(
            "EnsurePendingHour6PvpOpponentLocked",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(lockMethod);

        var events = new List<IGameSimEvent>();
        lockMethod!.Invoke(engine, new object?[] { events });

        Assert.NotNull(run.PendingPvpGhost);
        Assert.NotNull(run.CurrentPvpOpponent);
        var expectedHero = PvpGhostPool.ParseHero(run.PendingPvpGhost!.Hero);
        Assert.Equal(expectedHero, run.CurrentPvpOpponent!.Hero);
        Assert.Equal(expectedHero, run.OpponentHero);
    }
}
