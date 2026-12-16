using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Diagnostics;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// #154 服务端机制收口专项行为回归测试：
/// 1. BUG-2VQG：多附魔模式下 The Artist（艺术家）随机 12 附魔池耗尽时平滑落入第 13 项 Golden（不软锁），
///    13/13 满附魔明确拒单且绝不误抽正交属性 Tiny，同时单附魔模式维持严格 12 项随机池；
/// 2. BUG-Y45B：全路径衍生赐技（EncounterStepEngine + RunEngine）强制按模板去重/原地升阶且清零 Section/Socket，
///    旧多副本脏存档读档自动折叠自愈；
/// 3. BUG-Y45B：升级弹栈恢复挂起商店（SelectEncounterCommand -> Encounter）与局外批处理规则变更主动发射
///    GameSimEventRunRerollCostChanged，实现 WIRE_W3_REROLL_EVENT_FILL == 0；
/// 4. B237：无尽模式 Day 20+ 右槽 100% 保底精选传说首领池，阿肯领主（Lord Arken）高频稳定登场。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class ArtistAndEndlessAuditFixesTests
{
    private const string TheArtistPedestalId = "49717d0f-71de-4291-8af6-d9c41ad3f438";
    private const string LordArkenId = "8f73d2d6-6071-4464-bb19-8e0783de4df0";
    private const string MirrorResonanceId = "mirror-world:skill_mirror_resonance";
    private const string MirrorResonanceWireGuid = "e6453ccf-090f-549a-b3d3-0ed23ba429d0";

    private static readonly string[] EndlessRightExtraBossIds =
    [
        "d0202706-46dc-4c65-bf87-5e4ab63632ec", // Dragon
        "be75b034-f986-4cdd-b871-5e8258865c29", // Void Knight
        "608eb88e-c6d8-41c3-ac88-c20aeb185664", // Radiant Corsair
        "b3c0c6f2-4f33-48cd-933f-53a54751d92b", // Byg
    ];

    private static SharedGameDataFixture.SharedGameDataSnapshot Shared => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero = EHero.Vanessa,
        CustomRunRuleSet? customRules = null,
        uint day = 8,
        uint hour = 2,
        int gold = 300,
        int seed = 20261216)
    {
        var run = new RunState
        {
            RunId = "audit154_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
            MasterSeed = seed,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, (int)Math.Max(1, day));

        var engine = new RunEngine(
            run,
            Shared.Pool,
            Shared.CreateMonstersCopy(),
            Shared.LevelUps,
            Shared.Mode,
            Shared.Repo,
            new PvpGhostPool());
        return (run, engine);
    }

    private static PlayerState BuildCorePlayer(RunEngine engine)
    {
        var method = typeof(RunEngine).GetMethod("BuildCorePlayerFromRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (PlayerState)method.Invoke(engine, null)!;
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        CardTemplate tpl,
        ETier tier,
        EInventorySection section,
        int slot,
        params string[] enchantments)
    {
        string instId = $"itm_a154_{run.NextInstanceSeq++}";
        var ci = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), null, instId);
        int cap = Math.Max(run.GetMaxEnchantmentSlots(), Math.Max(1, enchantments.Length));
        foreach (string ench in enchantments)
        {
            var mut = ci.TryApplyEnchantmentUnified(ench, DurationTarget.Permanent, cap, preventOverride: false);
            Assert.True(mut.Applied, $"初始化附魔 {ench} 到 {tpl.InternalName} 失败: {mut.RejectedReason}");
        }

        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(ci, slot), $"向 {section} 槽位 {slot} 放置 {tpl.InternalName} 失败");

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(ci.EffectiveSize.ToString()),
            Tier = tier,
            Enchantment = EnchantmentConvergenceHub.ParseEnchantmentOrNull(ci.Enchantment),
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)ci.StartSlot,
        };
        RunState.PopulateMetaFromTemplate(entry, Shared.Pool.Get(tpl.Id), tpl);
        entry.BindAlignedCoreCard(ci);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry, bumpRevisionIfMultiEnchant: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunEngine.Outcome EnterEncounter(
        RunState run,
        RunEngine engine,
        string encounterId,
        ECardType cardType)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_a154_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(encounterId),
            Type = cardType,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = null,
            State = ECardState.Alive,
        };
        RunState.PopulateMetaFromTemplate(encEntry, Shared.Pool.Get(encounterId), Shared.Repo.GetCard(encounterId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);
        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(outcome.Error);
        return outcome;
    }

    private static string FindActiveRerollMerchantId()
    {
        var merchant = Shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && Shared.Pool.IsAssetValid(c.Id)
            && c.SelectionContext?.Rules?.RerollRules != null
            && (c.SelectionContext.Rules.RerollRules.GetEffectiveAllowedRerolls() ?? 3) > 0
            && c.SelectionContext.SpawnContext != null);
        return merchant.Id;
    }

    private static CardTemplate FindDirectNonSubEncounterStep()
    {
        return Shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && (c.ExperienceAwardUponSelection ?? 0) == 0
            && (c.NextEncounterOnSelection == null || c.NextEncounterOnSelection.Count == 0)
            && (c.SelectionRequirements == null)
            && c.Abilities.Values.Any(a =>
                string.Equals(a.Trigger?.Type, "TTriggerOnCardSelected", StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Action?.Type, "TActionPlayerModifyAttribute", StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Action?.AttributeType, "Gold", StringComparison.OrdinalIgnoreCase))
            && !c.Abilities.Values.Any(a =>
                string.Equals(a.Action?.Type, "TActionGameDealCards", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.Action?.Type, "TActionGameReroll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.Action?.Type, "TActionGameSpawnCards", StringComparison.OrdinalIgnoreCase)));
    }

    // =========================================================================
    // 1. P0 BUG-2VQG：艺术家（The Artist）12 附魔软锁 -> 平滑落入第 13 项 Golden
    // =========================================================================

    [Fact]
    public void Bug2Vqg_ArtistPedestal_MultiEnchant_12WeightedFull_FallsBackTo13thGolden_AndRejectsAt13Of13()
    {
        var artistCore = Shared.Repo.GetCard(TheArtistPedestalId)!;
        var artistPool = Shared.Pool.Get(TheArtistPedestalId);
        var weightedList = artistCore.Behavior!.GetWeightedEnchantments()
            .Select(w => w.Enchantment)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.Equal(12, weightedList.Count);
        Assert.DoesNotContain("Golden", weightedList, StringComparer.OrdinalIgnoreCase);

        // 选取支持全部 12 项随机附魔 + Golden（共 13 项）的真实原版物品
        var itemTpl = Shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && Shared.Pool.IsAssetValid(c.Id)
            && c.Tiers != null && c.Tiers.ContainsKey("Gold")
            && c.Enchantments != null
            && c.Enchantments.Keys.Any(k => string.Equals(k, "Golden", StringComparison.OrdinalIgnoreCase))
            && weightedList.All(w => c.Enchantments.Keys.Any(k => string.Equals(k, w, StringComparison.OrdinalIgnoreCase))));

        var (run, engine) = CreateRun(
            EHero.Vanessa,
            new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant },
            seed: 20261216);
        var item = AddOwnedItem(run, itemTpl, ETier.Gold, EInventorySection.Hand, slot: 0, weightedList.ToArray());
        Assert.Equal(12, item.CoreCard!.GetAllEnchantments().Count);
        Assert.False(item.CoreCard.HasEnchantment("Golden"));

        // 1A) ShopEngine.HasEligibleOwnedItemForPedestal 在多附魔模式下必须放行 12/13 物品（第 13 项 Golden 可附）
        var shop = new ShopEngine(run, Shared.Pool, Shared.Repo, run.CustomRules);
        var ps12 = BuildCorePlayer(engine);
        Assert.True(
            shop.HasEligibleOwnedItemForPedestal(artistPool, artistCore, ps12, day: 10, hour: 2, new Random(17)),
            "多附魔模式下持有全部 12 项随机池附魔但尚缺 Golden 的物品应仍可被 The Artist 附魔");

        // 1B) 真实进入 The Artist 并提交该 12 附魔物品 -> 必须成功附魔 Golden，绝不返回 NotAllowed 导致卡死
        EnterEncounter(run, engine, TheArtistPedestalId, ECardType.PedestalEncounter);
        Assert.Equal(ERunState.Pedestal, run.State);

        var commitOut = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(item.InstanceId) });
        Assert.Null(commitOut.Error);
        Assert.Equal(13, item.CoreCard.GetAllEnchantments().Count);
        Assert.True(item.CoreCard.HasEnchantment("Golden"), "12 附魔物品提交艺术家祭坛应平滑补齐第 13 项 Golden");
        Assert.Equal(EEnchantmentType.Golden, item.Enchantment);
        Assert.Contains(commitOut.Events, e => e is GameSimEventPedestalActivated);
        Assert.Contains(
            commitOut.Events.OfType<GameSimEventCardEnchanted>(),
            e => string.Equals(e.InstanceId.ToString(), item.InstanceId, StringComparison.Ordinal)
                 && e.EnchantmentType == EEnchantmentType.Golden);

        // 1C) 集齐全部 13/13 附魔后：HasEligibleOwnedItemForPedestal 拦截刷新，且强行提交必须清晰拒单（绝不误抽 Tiny）
        var ps13 = BuildCorePlayer(engine);
        Assert.False(
            shop.HasEligibleOwnedItemForPedestal(artistPool, artistCore, ps13, day: 10, hour: 2, new Random(19)),
            "13/13 满附魔物品不应再触发 The Artist 刷新");

        EnterEncounter(run, engine, TheArtistPedestalId, ECardType.PedestalEncounter);
        var rejectOut = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(item.InstanceId) });
        Assert.NotNull(rejectOut.Error);
        Assert.Equal(EResponseErrorType.NotAllowed, rejectOut.Error!.ErrorType);
        Assert.Equal(13, item.CoreCard.GetAllEnchantments().Count);
        Assert.False(item.CoreCard.HasEnchantment("Tiny"), "艺术家祭坛绝不可向 13/13 满附魔物品误发正交属性 Tiny");
    }

    [Fact]
    public void Bug2Vqg_ArtistPedestal_SingleEnchant_RespectsStrict12WeightedPool_AndNeverLeaksTiny()
    {
        var artistCore = Shared.Repo.GetCard(TheArtistPedestalId)!;
        var artistPool = Shared.Pool.Get(TheArtistPedestalId);
        var weightedList = artistCore.Behavior!.GetWeightedEnchantments()
            .Select(w => w.Enchantment)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 构造仅支持 Golden（不在艺术家 12 项随机池内）的合成测试模板
        var goldenOnlyTpl = new CardTemplate
        {
            Id = "test_artist_golden_only",
            Type = "Item",
            InternalName = "GoldenOnlyTestItem",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData(),
            },
            Enchantments = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Golden"] = new EnchantmentData(),
            },
        };

        var (singleRun, singleEngine) = CreateRun(EHero.Vanessa, new CustomRunRuleSet(), seed: 20261217);
        Assert.Equal(1, singleRun.GetMaxEnchantmentSlots());

        var tryPickMethod = typeof(RunEngine).GetMethod("TryPickPedestalEnchantment", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var argsSingle = new object?[] { artistCore.Behavior, goldenOnlyTpl, null, default(EEnchantmentType), null, Array.Empty<string>(), 1 };
        bool okSingle = (bool)tryPickMethod.Invoke(singleEngine, argsSingle)!;
        Assert.False(okSingle, "单附魔模式下（MaxEnchantmentSlots<=1）艺术家必须严守 12 项随机加权池，不得越池给出 Golden");

        // ShopEngine 同步保持单附魔模式严格 12 项校验
        var shopSingle = new ShopEngine(singleRun, Shared.Pool, Shared.Repo, singleRun.CustomRules);
        var psSingle = BuildCorePlayer(singleEngine);
        psSingle.Hand.Cards.Add(new CardInstance(goldenOnlyTpl, CardTier.Bronze, null, "itm_golden_only_1"));
        Assert.False(
            shopSingle.HasEligibleOwnedItemForPedestal(artistPool, artistCore, psSingle, day: 10, hour: 2, new Random(23)),
            "单附魔模式下仅支持 Golden 的物品不应满足 The Artist 刷新门槛");

        // 多附魔模式下若模板显式带 Tiny 且已集齐全部 13 项标准附魔 -> 仍必须拒单，绝不泄露 Tiny
        var fullPlusTinyTpl = new CardTemplate
        {
            Id = "test_artist_13_plus_tiny",
            Type = "Item",
            InternalName = "FullPlusTinyTestItem",
            Size = "Medium",
            StartingTier = "Gold",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Gold"] = new TierData(),
            },
            Enchantments = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase),
        };
        foreach (string w in weightedList)
            fullPlusTinyTpl.Enchantments[w] = new EnchantmentData();
        fullPlusTinyTpl.Enchantments["Golden"] = new EnchantmentData();
        fullPlusTinyTpl.Enchantments["Tiny"] = new EnchantmentData();

        var all13 = weightedList.Concat(new[] { "Golden" }).ToArray();
        var argsTinyGuard = new object?[]
        {
            artistCore.Behavior,
            fullPlusTinyTpl,
            EEnchantmentType.Golden,
            default(EEnchantmentType),
            null,
            all13,
            CardInstance.UnlimitedEnchantmentSlots,
        };
        bool okTinyGuard = (bool)tryPickMethod.Invoke(singleEngine, argsTinyGuard)!;
        Assert.False(okTinyGuard, "多附魔模式下已满 13 项标准附魔后，随机回退必须排除 Tiny 并拒单");
    }

    // =========================================================================
    // 2. BUG-Y45B：全路径技能去重 / 原地升阶 / Section=null / 旧脏存档读档自愈
    // =========================================================================

    [Fact]
    public void BugY45b_SpawnedSkill_ViaEncounterStepAndRunEngine_NeverDuplicates_UpgradesInPlace_AndClearsSection()
    {
        // 验证 UUIDv5 解码完全命中现场故障 ID
        Assert.Equal(
            Guid.Parse(MirrorResonanceWireGuid),
            StandaloneCardIdentity.ResolveWireGuid(MirrorResonanceId));

        var (run, engine) = CreateRun(EHero.Vanessa, new CustomRunRuleSet(), day: 12, hour: 3, seed: 20261218);
        var shop = new ShopEngine(run, Shared.Pool, Shared.Repo, run.CustomRules);
        var stepEngine = new EncounterStepEngine(run, Shared.Pool, Shared.Repo, shop, new RunRandom(run));

        var stepRegisterMethod = typeof(EncounterStepEngine).GetMethod("RegisterNewOwnedCoreCard", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var runRegisterMethod = typeof(RunEngine).GetMethod("RegisterSpawnedCoreCard", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 2A) 复现 BUG-Y45B：无尽镜中世界 Boss 胜后每 15 天通过 TActionGameSpawnCards 反复赐予 Legendary 技能 4 次
        var mirrorSkillTpl = new CardTemplate
        {
            Id = MirrorResonanceId,
            Type = "Skill",
            InternalName = "Mirror Resonance",
            Size = "Medium",
            StartingTier = "Legendary",
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Legendary"] = new TierData(),
            },
        };

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            var ci = new CardInstance(mirrorSkillTpl, CardTier.Legendary, null, $"skl_mirror_{attempt}");
            var stepRes = new EncounterStepResult { Success = true };
            // 故意传入非空 Section=Hand，验证注册入口强制将技能 Section/Socket 归零
            var registered = (RunState.CardEntry?)stepRegisterMethod.Invoke(
                stepEngine,
                new object?[] { ci, EInventorySection.Hand, stepRes, false });

            if (attempt == 1)
            {
                Assert.NotNull(registered);
                Assert.Null(registered!.Section);
                Assert.Null(registered.Socket);
                Assert.Contains(stepRes.Events, e => e is GameSimEventCardSpawned);
                Assert.Contains(stepRes.Events, e => e is GameSimEventPlayerSkillEquipped);
            }
            else
            {
                Assert.Null(registered);
                Assert.DoesNotContain(stepRes.Events, e => e is GameSimEventCardSpawned);
                Assert.DoesNotContain(stepRes.Events, e => e is GameSimEventPlayerSkillEquipped);
                Assert.DoesNotContain(stepRes.Events, e => e is GameSimEventCardUpgraded);
            }
        }

        var ownedMirrorSkills = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && c.Type == ECardType.Skill
                        && string.Equals(RunState.ResolveCoreTemplateId(c), MirrorResonanceId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(ownedMirrorSkills);
        Assert.Null(ownedMirrorSkills[0].Section);
        Assert.Null(ownedMirrorSkills[0].Socket);

        // 2B) 非满阶同名技能跨 EncounterStepEngine 与 RunEngine 反复衍生：严格单份 + 原地升阶（Bronze->Silver->Gold->Diamond，满阶跳过）
        var bronzeSkillTpl = Shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && Shared.Pool.IsAssetValid(c.Id)
            && string.Equals(c.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase)
            && c.Tiers != null
            && c.Tiers.ContainsKey("Bronze")
            && c.Tiers.ContainsKey("Silver")
            && c.Tiers.ContainsKey("Gold")
            && c.Tiers.ContainsKey("Diamond"));

        // 第 1 次：Bronze 首次注册
        var res1 = new EncounterStepResult { Success = true };
        var sk1 = (RunState.CardEntry?)stepRegisterMethod.Invoke(
            stepEngine,
            new object?[] { new CardInstance(bronzeSkillTpl, CardTier.Bronze, null, "skl_upg_1"), EInventorySection.Hand, res1, false });
        Assert.NotNull(sk1);
        Assert.Equal(ETier.Bronze, sk1!.Tier);
        Assert.Null(sk1.Section);
        Assert.Null(sk1.Socket);

        // 第 2 次：同阶 Bronze 经 EncounterStepEngine 再次赐予 -> 原地升至 Silver，不新增副本
        var res2 = new EncounterStepResult { Success = true };
        var sk2 = (RunState.CardEntry?)stepRegisterMethod.Invoke(
            stepEngine,
            new object?[] { new CardInstance(bronzeSkillTpl, CardTier.Bronze, null, "skl_upg_2"), null, res2, false });
        Assert.Null(sk2);
        Assert.Equal(ETier.Silver, sk1.Tier);
        Assert.Contains(res2.Events.OfType<GameSimEventCardUpgraded>(), e => e.InstanceId.ToString() == sk1.InstanceId && e.NewTier == ETier.Silver);
        Assert.DoesNotContain(res2.Events, e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);

        // 第 3 次：更高阶 Gold 经 RunEngine.RegisterSpawnedCoreCard 赐予 -> 原地升至 Gold，不新增副本
        var evs3 = new List<IGameSimEvent>();
        var sk3 = (RunState.CardEntry?)runRegisterMethod.Invoke(
            engine,
            new object?[] { new CardInstance(bronzeSkillTpl, CardTier.Gold, null, "skl_upg_3"), EInventorySection.Hand, -1, true, evs3 });
        Assert.Null(sk3);
        Assert.Equal(ETier.Gold, sk1.Tier);
        Assert.Contains(evs3.OfType<GameSimEventCardUpgraded>(), e => e.InstanceId.ToString() == sk1.InstanceId && e.NewTier == ETier.Gold);
        Assert.DoesNotContain(evs3, e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);

        // 第 4 次：Diamond 经 RunEngine.RegisterSpawnedCoreCard 赐予 -> 原地升至 Diamond
        var evs4 = new List<IGameSimEvent>();
        var sk4 = (RunState.CardEntry?)runRegisterMethod.Invoke(
            engine,
            new object?[] { new CardInstance(bronzeSkillTpl, CardTier.Diamond, null, "skl_upg_4"), null, -1, true, evs4 });
        Assert.Null(sk4);
        Assert.Equal(ETier.Diamond, sk1.Tier);
        Assert.Contains(evs4.OfType<GameSimEventCardUpgraded>(), e => e.InstanceId.ToString() == sk1.InstanceId && e.NewTier == ETier.Diamond);

        // 第 5 次：已满 Diamond 再次赐予 Diamond -> 静默跳过，0 事件、0 重复
        var evs5 = new List<IGameSimEvent>();
        var sk5 = (RunState.CardEntry?)runRegisterMethod.Invoke(
            engine,
            new object?[] { new CardInstance(bronzeSkillTpl, CardTier.Diamond, null, "skl_upg_5"), null, -1, true, evs5 });
        Assert.Null(sk5);
        Assert.Equal(ETier.Diamond, sk1.Tier);
        Assert.Empty(evs5);

        var ownedVanillaSkills = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && c.Type == ECardType.Skill
                        && string.Equals(RunState.ResolveCoreTemplateId(c), bronzeSkillTpl.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(ownedVanillaSkills);
        Assert.Null(ownedVanillaSkills[0].Section);
        Assert.Null(ownedVanillaSkills[0].Socket);
    }

    [Fact]
    public void BugY45b_CorruptedLegacySave_DuplicateOwnedSkills_AutoHealedOnRunEngineResume()
    {
        var wireGuid = Guid.Parse(MirrorResonanceWireGuid);
        var run = new RunState
        {
            RunId = "legacy_dup_skills_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            Day = 80,
            Hour = 2,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            RngSeed = 20261219,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 100);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 5000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 5000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 10);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 20);

        // 模拟历史脏存档：4 份相同模板 ID 技能（混杂不同品阶、有无 CustomCardId 与非法 Section/Socket）
        var dirtyCopies = new (string Id, ETier Tier, string? CustomId, EInventorySection? Sec, EContainerSocketId? Sock)[]
        {
            ("skl_legacy_1", ETier.Bronze, null, EInventorySection.Hand, EContainerSocketId.Socket_1),
            ("skl_legacy_2", ETier.Gold, MirrorResonanceId, EInventorySection.Stash, EContainerSocketId.Socket_2),
            ("skl_legacy_3", ETier.Legendary, MirrorResonanceId, EInventorySection.Hand, null),
            ("skl_legacy_4", ETier.Silver, null, null, null),
        };
        foreach (var (id, tier, customId, sec, sock) in dirtyCopies)
        {
            run.Cards[id] = new RunState.CardEntry
            {
                InstanceId = id,
                TemplateId = wireGuid,
                CustomCardId = customId,
                Type = ECardType.Skill,
                Size = ECardSize.Medium,
                Tier = tier,
                Owner = ECombatantId.Player,
                Section = sec,
                Socket = sock,
                State = ECardState.Alive,
            };
        }

        // 读档构造 RunEngine 必须自动折叠为单份最高品阶且 Section/Socket == null
        _ = new RunEngine(
            run,
            Shared.Pool,
            Shared.CreateMonstersCopy(),
            Shared.LevelUps,
            Shared.Mode,
            Shared.Repo,
            new PvpGhostPool());

        var survivors = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill && c.TemplateId == wireGuid)
            .ToList();
        Assert.Single(survivors);
        Assert.Equal("skl_legacy_3", survivors[0].InstanceId);
        Assert.Equal(ETier.Legendary, survivors[0].Tier);
        Assert.Null(survivors[0].Section);
        Assert.Null(survivors[0].Socket);
    }

    // =========================================================================
    // 3. BUG-Y45B：WIRE_W3_REROLL_EVENT_FILL 上游清零回归（升级弹栈恢复商店 + 局外批处理）
    // =========================================================================

    [Fact]
    public void BugY45b_SuspendedShopRestoreFromLevelUp_ViaSelectEncounterCommand_ZeroWireW3Fixup()
    {
        string merchantId = FindActiveRerollMerchantId();
        var directStepTpl = FindDirectNonSubEncounterStep();
        var (run, engine) = CreateRun(EHero.Vanessa, new CustomRunRuleSet(), day: 4, hour: 2, gold: 80, seed: 20261220);

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_a154_w3_" + Guid.NewGuid().ToString("N"));
        var prevRecorder = FlightRecorderService.Current;
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            FlightRecorderService.Current = recorder;

            // 1) 正常进入带刷新能力的商人商店
            EnterEncounter(run, engine, merchantId, ECardType.EventEncounter);
            Assert.Equal(ERunState.Encounter, run.State);
            Assert.True(run.HasActiveWireRerollCapability());
            uint shopRerollCost = run.RerollCost;

            // 2) 在门店内触发升级压栈进入 LevelUp
            run.PendingLevelUps = 1;
            var tryEnterLvl = typeof(RunEngine).GetMethod("TryEnterSuspendedLevelUp", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var enterLvlEvents = new List<IGameSimEvent>();
            bool enteredLvl = (bool)tryEnterLvl.Invoke(engine, new object[] { enterLvlEvents })!;
            Assert.True(enteredLvl);
            Assert.Equal(ERunState.LevelUp, run.State);
            Assert.Single(run.SuspendedStates);

            // 3) 在 LevelUp 货架放置一张无子遭遇的直接收益步骤卡并通过真实 SelectEncounterCommand 选择，触发弹栈恢复原商店
            string lvlStepInstId = $"stp_a154_{run.NextInstanceSeq++}";
            var lvlStepEntry = new RunState.CardEntry
            {
                InstanceId = lvlStepInstId,
                TemplateId = Guid.Parse(directStepTpl.Id),
                Type = ECardType.EncounterStep,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                IsFreeCandidate = true,
                State = ECardState.Alive,
            };
            RunState.PopulateMetaFromTemplate(lvlStepEntry, Shared.Pool.Get(directStepTpl.Id), directStepTpl);
            run.Cards[lvlStepInstId] = lvlStepEntry;
            run.SelectionSet.Clear();
            run.SelectionSet.Add(lvlStepInstId);

            var selectOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(lvlStepInstId) });
            Assert.Null(selectOut.Error);
            Assert.Equal(ERunState.Encounter, run.State);
            Assert.True(run.HasActiveWireRerollCapability());

            // 断言业务流主动发射 GameSimEventRunRerollCostChanged 且未触发 WIRE_W3_REROLL_EVENT_FILL
            var allRerollEvents = selectOut.Events.OfType<GameSimEventRunRerollCostChanged>()
                .Concat(selectOut.SecondaryGameSimEvents?.OfType<GameSimEventRunRerollCostChanged>() ?? Enumerable.Empty<GameSimEventRunRerollCostChanged>())
                .Concat(selectOut.PreSplitGameSim?.Events.OfType<GameSimEventRunRerollCostChanged>() ?? Enumerable.Empty<GameSimEventRunRerollCostChanged>())
                .ToList();
            Assert.Contains(allRerollEvents, e => e.NewCost == shopRerollCost);

            var snap = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: Shared.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: new DiagnosticsRingBuffer(),
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0);
            Assert.DoesNotContain(
                snap.FlightEvents,
                e => string.Equals(e.Code, "WIRE_W3_REROLL_EVENT_FILL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            FlightRecorderService.Current = prevRecorder;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugY45b_ConsumeOutOfCombatBatchRequests_SelectionRulesRerollChange_EmitsRerollCostChanged()
    {
        var (run, engine) = CreateRun(EHero.Vanessa, new CustomRunRuleSet(), day: 5, hour: 2, gold: 80, seed: 20261221);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = FindActiveRerollMerchantId();
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
            RerollRules = null,
        };
        run.BaseRerollCost = null;
        run.RerollCost = 0;
        run.RerollsRemaining = 0;

        var sampleItemTpl = Shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && Shared.Pool.IsAssetValid(c.Id));

        var consumeMethod = typeof(RunEngine).GetMethod("ConsumeOutOfCombatBatchRequests", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1) 从无刷新切到开启有效刷新窗口 -> 必须主动发射 GameSimEventRunRerollCostChanged(3)
        var batchEnable = new OutOfCombatBatchResult();
        batchEnable.DealtSelectionPayloads.Add(new DealtCardsPayload(
            new List<CardInstance> { new CardInstance(sampleItemTpl, CardTier.Bronze, null, "itm_ooc_deal_1") },
            "Replace",
            new SelectionRulesData
            {
                CanSelectMultiple = true,
                SelectionIsFree = false,
                CanExit = true,
                RerollRules = new RerollRulesData
                {
                    StartingCost = 3,
                    TotalAllowedRerolls = 2,
                    CostIncrease = 0,
                },
            }));
        var eventsEnable = new List<IGameSimEvent>();
        consumeMethod.Invoke(engine, new object[] { batchEnable, eventsEnable });
        Assert.True(run.HasActiveWireRerollCapability());
        Assert.Contains(eventsEnable.OfType<GameSimEventRunRerollCostChanged>(), e => e.NewCost == 3u);

        // 2) 从有效刷新切回无刷新窗口 -> 同样必须主动发射 GameSimEventRunRerollCostChanged(0) 通知前端隐藏刷新按钮
        var batchDisable = new OutOfCombatBatchResult();
        batchDisable.DealtSelectionPayloads.Add(new DealtCardsPayload(
            new List<CardInstance> { new CardInstance(sampleItemTpl, CardTier.Bronze, null, "itm_ooc_deal_2") },
            "Replace",
            new SelectionRulesData
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = true,
                RerollRules = null,
            }));
        var eventsDisable = new List<IGameSimEvent>();
        consumeMethod.Invoke(engine, new object[] { batchDisable, eventsDisable });
        Assert.False(run.HasActiveWireRerollCapability());
        Assert.Contains(eventsDisable.OfType<GameSimEventRunRerollCostChanged>(), e => e.NewCost == 0u);
    }

    // =========================================================================
    // 4. B237：无尽模式 Day 20+ 右槽传说 Boss 池保底 & 阿肯领主高频稳定出现
    // =========================================================================

    [Fact]
    public void B237_EndlessDay20Plus_RightSlotGuaranteesLegendaryBossPool_LordArkenAppearsReliably()
    {
        var curatedBossIds = new HashSet<string>(OfficialDaySchedule.LateGameRoster.RightIds, StringComparer.OrdinalIgnoreCase);
        foreach (string extraId in EndlessRightExtraBossIds)
            curatedBossIds.Add(extraId);
        Assert.Contains(LordArkenId, curatedBossIds);

        var classicIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int d = 1; d <= 9; d++)
        {
            var r = OfficialDaySchedule.GetRosterForDay(d);
            foreach (string id in r.AllIds())
                classicIds.Add(id);
        }

        var rng = new Random(20261216);
        int lordArkenHits = 0;
        int leftClassicHits = 0;
        int totalDays = 100;

        for (int day = 20; day < 20 + totalDays; day++)
        {
            var picks = OfficialDaySchedule.SelectDayMonsters(
                day: day,
                count: 3,
                pool: Shared.Pool,
                repo: Shared.Repo,
                rng: rng,
                isEndlessMode: true);

            Assert.Equal(3, picks.Count);
            Assert.Equal(
                3,
                picks.Select(MonsterPool.GetMonsterDedupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // 右槽（最高难度首领位）必须 100% 落入精选传说 Boss 池
            Assert.True(
                curatedBossIds.Contains(picks[2].Id),
                $"无尽 Day {day} 右槽应为精选传说 Boss，实际抽到 {picks[2].InternalName} ({picks[2].Id})");

            if (picks.Any(p => string.Equals(p.Id, LordArkenId, StringComparison.OrdinalIgnoreCase)))
                lordArkenHits++;

            if (classicIds.Contains(picks[0].Id))
                leftClassicHits++;
        }

        // 9 只精选传说 Boss 均分右槽 -> 100 天理论期望 ~11.1 次（旧版混入百怪池仅 ~1.5 次），断言 >= 4 次确保彻底消除阿肯领主荒
        Assert.True(
            lordArkenHits >= 4,
            $"无尽 Day 20..119 连续 100 天阿肯领主（Lord Arken）仅出现 {lordArkenHits} 次，未达到右槽传说池保底预期");
        // 左槽仍保持 Day 1~9 经典回顾多样性
        Assert.True(
            leftClassicHits >= 50,
            $"无尽 Day 20..119 左槽经典野怪回归次数过低（{leftClassicHits}/{totalDays}）");
    }
}
