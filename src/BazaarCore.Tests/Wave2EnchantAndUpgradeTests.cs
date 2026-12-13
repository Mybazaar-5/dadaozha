using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 2 服务端附魔统一收口（P0 #2696-#2697）与后期/无尽模式青铜白银升级遭遇封堵（P1 #2704）专项回归测试：
///   1. 棱彩军械库（hex_p_prismatic_armory）+ 强化地产（Ledger -> Enchant (Ledger)）追加第 2 层附魔而非覆盖原附魔，并递增 VisualBindingsRevision；
///   2. 全路径附魔写入统一收口：EncounterStep（TActionCardEnchant / TActionCardEnchantRandom）、祭坛（Yetarian Tomb / Sirocco Steppe）、
///      局外同步（RunState.SyncEntryFromCoreCardAndDiff）、战斗克隆（PlayerState.CloneForCombat）、条件求值（EvaluateHasEnchantment）、存档往返（RunSnapshotSerializer）；
///   3. 满槽 2/2（及 3/3）队列替换规则与 Tiny 正交不占槽；
///   4. Day 10 / 15 / 20 / 25（普通 + 无尽 + 里程碑基座）全路径彻底屏蔽 B1&amp;B2、Sterling 及过期前期事件；
///   5. 无尽后期单局唯一附魔祭坛耗尽 + 全身满阶钻石时，里程碑小时仍正确放出合法高阶附魔祭坛（绝不退回 B1&amp;B2 / Sterling）；
///   6. 动态遭遇池（Aerodrome / Mysterious Portal / Scan for Anomalies / Street Festival）严守官方 MaxDay 与基座持有资格预检。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Wave2EnchantAndUpgradeTests
{
    private const string AtmosphericSamplerId = "ddbb956b-7c31-461f-ace1-c9ab0e314e18";
    private const string PawnShopId = "31b35938-9402-4990-b4d9-473ce5887af9";
    private const string BinocularsId = "c6433adf-cebc-4b6a-9172-3d7b36f6b428";
    private const string PopSnappersId = "13f852ba-1d3d-4c1a-b6db-79072e0b19d0";
    private const string WeakpointDetectorId = "fc2f0122-129b-41e8-942e-a6a10a1c5962";

    private const string LedgerEncounterId = "adcc1a7a-c372-4563-b916-3735cacac82b";
    private const string EnchantLedgerStepId = "c5d2b18e-6563-4acf-82f0-6edb7076a41a";
    private const string InvestmentPackageStepId = "caec155d-b94e-49a0-88ec-e7c8b7d964fe";

    private const string YetarianTombPedestalId = "04f879e5-94fe-42ae-aa7a-273edbd6d410"; // Icy
    private const string SiroccoSteppePedestalId = "8e1fe6b3-d96d-4587-a09d-1bf656d9b364"; // Turbo

    private const string AerodromeId = "f1302d1d-24e4-4d17-a434-3550af908ba3";
    private const string MysteriousPortalId = "b7acf32d-79f8-4040-810f-4fb44e16682b";
    private const string ScanForAnomaliesStepId = "377293bf-dbae-46c5-afd3-10e0949d3b51";
    private const string StreetFestivalId = "2ee65e2b-c679-41b6-812d-5dd59a5cb27a";

    private const string B1B2LevelUpPedestalId = "0c410bf1-d560-4bc3-80db-ee06e882a447";
    private const string B1B2LegacyEventId = "1b164a15-cf5d-459d-a010-3bf86b25cde8";
    private const string SterlingLevelUpPedestalId = "aae21c92-ae49-439a-812b-2c45c84e6b64";
    private const string UpgradeBronzeStepId = "20113962-340b-4daa-a0f1-2b0430f20e26";
    private const string UpgradeAllBronzeStepId = "8bea25c8-7197-4bcf-b848-a3fea6c65125";
    private const string UpgradeSilverStepId = "704b8964-6c1e-4dd4-89e0-dd4fe6511e32";

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateRun(
        EHero hero = EHero.Pygmalien,
        uint day = 15,
        uint hour = 2,
        int gold = 200,
        int seed = 20261213,
        CustomRunRuleSet? customRules = null,
        params string[] activeHextechIds)
    {
        var run = new RunState
        {
            RunId = "w2_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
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
        foreach (string hid in activeHextechIds)
        {
            if (!string.IsNullOrWhiteSpace(hid))
                run.ActiveHextechIds.Add(hid);
        }
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, (int)Math.Max(1, day));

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

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        int slot,
        string? enchantment = null,
        string? extraTag = null)
    {
        var coreTpl = Repo.Value.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var poolTpl = Pool.Value.Get(templateId);
        var coreTier = ShopEngine.ToCoreTier(tier);
        string instId = $"itm_w2_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, coreTier, enchantment, instId);
        if (!string.IsNullOrWhiteSpace(extraTag))
            ci.AddTag(extraTag, DurationTarget.Permanent);

        var size = ci.EffectiveSize switch
        {
            CardSize.Small => ECardSize.Small,
            CardSize.Medium => ECardSize.Medium,
            _ => ECardSize.Large,
        };
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(ci, slot), $"无法在 {section}[{slot}] 放置 {templateId} ({size})");

        EEnchantmentType? parsedEnch = null;
        if (!string.IsNullOrEmpty(ci.Enchantment) && Enum.TryParse<EEnchantmentType>(ci.Enchantment, true, out var e))
            parsedEnch = e;

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = size,
            Tier = tier,
            Enchantment = parsedEnch,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)ci.StartSlot,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        if (!string.IsNullOrWhiteSpace(extraTag) && Enum.TryParse<ECardTag>(extraTag, true, out var parsedTag))
            entry.Tags.Add(parsedTag);
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    private static void EnterEncounter(RunState run, RunEngine engine, string encounterId, ECardType cardType = ECardType.EventEncounter)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_w2_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(encounterId),
            Type = cardType,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, Pool.Value.Get(encounterId), Repo.Value.GetCard(encounterId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(res.Error);
    }

    private static EncounterStepResult ExecuteStepByTemplate(
        RunState run,
        EncounterStepEngine stepEngine,
        string stepTemplateId,
        string stepInstanceId)
    {
        var stepEntry = new RunState.CardEntry
        {
            InstanceId = stepInstanceId,
            TemplateId = Guid.Parse(stepTemplateId),
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            IsFreeCandidate = true,
        };
        RunState.PopulateMetaFromTemplate(stepEntry, Pool.Value.Get(stepTemplateId), Repo.Value.GetCard(stepTemplateId));
        run.Cards[stepInstanceId] = stepEntry;
        run.SelectionSet.Add(stepInstanceId);
        return stepEngine.ExecuteStep(stepEntry);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // P0（#2696-#2697）：棱彩军械库 + 强化地产 & 全路径多附魔槽统一收口
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P0_PrismaticArmory_LedgerEnchantProperty_AppendsSecondEnchantInsteadOfOverwriting()
    {
        // 精确复现现场截图：Pygmalien 持有棱彩军械库（附魔槽 2），手牌最左侧带 Property 标签的大气采样仪已有「Turbo（极速）」附魔
        var (run, engine) = CreateRun(
            hero: EHero.Pygmalien,
            day: 20,
            hour: 2,
            gold: 200,
            seed: 20261213,
            customRules: new CustomRunRuleSet { IsEndless = true, EndlessMaxDay = 50 },
            "hex_p_prismatic_armory");

        Assert.Equal(2, run.GetMaxEnchantmentSlots());
        Assert.Equal(2, engine.GetMaxEnchantmentSlots());

        var sampler = AddOwnedItem(
            run,
            AtmosphericSamplerId,
            ETier.Diamond,
            EInventorySection.Hand,
            slot: 0,
            enchantment: "Turbo",
            extraTag: "Property");
        Assert.Single(sampler.CoreCard!.GetAllEnchantments());
        Assert.Equal("Turbo", sampler.CoreCard.Enchantment);

        // 进入「账本 / 强化你的地产（Ledger）」遭遇，找到「附魔（Enchant (Ledger)）」步骤
        EnterEncounter(run, engine, LedgerEncounterId);
        Assert.Equal(ERunState.Encounter, run.State);

        string? enchantStepInstId = run.SelectionSet.FirstOrDefault(
            id => run.Cards.TryGetValue(id, out var c) &&
                  c.TemplateId.ToString("D").Equals(EnchantLedgerStepId, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrWhiteSpace(enchantStepInstId), "Ledger 遭遇必须包含 Enchant (Ledger) 步骤");

        int revBefore = run.VisualBindingsRevision;
        var stepRes = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(enchantStepInstId!) });
        Assert.Null(stepRes.Error);

        // 必须保留原「Turbo」并追加第 2 层不重复附魔（2/2），绝不能覆写成 1/2！
        var allAfter = sampler.CoreCard.GetAllEnchantments();
        Assert.Equal(2, allAfter.Count);
        Assert.Contains("Turbo", allAfter, StringComparer.OrdinalIgnoreCase);
        Assert.Single(sampler.CoreCard.PermanentExtraEnchantments);
        Assert.Equal("Turbo", sampler.CoreCard.PermanentExtraEnchantments[0], ignoreCase: true);
        Assert.NotEqual("Turbo", sampler.CoreCard.Enchantment, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(sampler.CoreCard.Enchantment, sampler.Enchantment?.ToString(), ignoreCase: true);
        Assert.True(
            run.VisualBindingsRevision > revBefore,
            "EncounterStep 追加至 2/2 多附魔后必须递增 VisualBindingsRevision 通知客户端刷新双附魔角标与 Tooltip");
    }

    [Fact]
    public void P0_PrismaticArmory_FullSlots2Of2_ReplacesOldestAndPreservesSlotCap_AndTinyRemainsOrthogonal()
    {
        var (run, engine) = CreateRun(
            hero: EHero.Pygmalien,
            day: 12,
            hour: 2,
            gold: 200,
            seed: 20261214,
            customRules: null,
            "hex_p_prismatic_armory");

        var pawnShop = AddOwnedItem(run, PawnShopId, ETier.Diamond, EInventorySection.Hand, slot: 0, enchantment: "Turbo");

        // 第 1 次追加：Investment Package（固定 TActionCardEnchant = Golden）-> [Golden, Turbo] (2/2)
        var shop = new ShopEngine(run, Pool.Value, Repo.Value);
        var stepEngine = new EncounterStepEngine(run, Pool.Value, Repo.Value, shop, new Random(101));
        int revBefore1 = run.VisualBindingsRevision;
        var res1 = ExecuteStepByTemplate(run, stepEngine, InvestmentPackageStepId, "step_inv_1");
        Assert.True(res1.Success, res1.ErrorMessage);
        Assert.Equal(2, pawnShop.CoreCard!.GetAllEnchantments().Count);
        Assert.Equal("Golden", pawnShop.CoreCard.Enchantment);
        Assert.Contains("Turbo", pawnShop.CoreCard.PermanentExtraEnchantments, StringComparer.OrdinalIgnoreCase);
        Assert.True(run.VisualBindingsRevision > revBefore1);
        Assert.Contains(res1.Events.OfType<GameSimEventCardEnchanted>(), e => e.InstanceId == pawnShop.InstanceId && e.EnchantmentType == EEnchantmentType.Golden);

        // 第 2 次满槽 2/2 再追加：通过 Enchant (Ledger)（随机附魔，自动避开已有的 Golden/Turbo）-> 满槽淘汰最旧的 Turbo，维持 2/2 且保留 Golden！
        int revBefore2 = run.VisualBindingsRevision;
        var res2 = ExecuteStepByTemplate(run, stepEngine, EnchantLedgerStepId, "step_ledger_2");
        Assert.True(res2.Success, res2.ErrorMessage);
        var afterFull = pawnShop.CoreCard.GetAllEnchantments();
        Assert.Equal(2, afterFull.Count);
        Assert.Contains("Golden", afterFull, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Turbo", afterFull, StringComparer.OrdinalIgnoreCase);
        Assert.True(run.VisualBindingsRevision > revBefore2);

        // Tiny 缩格正交不占附魔槽：附加 Tiny 后仍完整保留 2 层附魔
        string primaryBeforeTiny = pawnShop.CoreCard.Enchantment!;
        string extraBeforeTiny = pawnShop.CoreCard.PermanentExtraEnchantments[0];
        pawnShop.CoreCard.ApplyEnchantmentWithSlotLimit("Tiny", DurationTarget.Permanent, preventOverride: false, maxSlots: run.GetMaxEnchantmentSlots());
        Assert.True(pawnShop.CoreCard.IsTiny);
        Assert.Equal(2, pawnShop.CoreCard.NonTinyEnchantmentCount);
        Assert.Equal(primaryBeforeTiny, pawnShop.CoreCard.Enchantment);
        Assert.Equal(extraBeforeTiny, pawnShop.CoreCard.PermanentExtraEnchantments[0]);
    }

    [Fact]
    public void P0_UnifiedMultiEnchant_Pedestal_HasEnchantmentCondition_CloneForCombat_SyncAndSnapshot()
    {
        var (run, engine) = CreateRun(
            hero: EHero.Pygmalien,
            day: 12,
            hour: 2,
            gold: 200,
            seed: 20261215,
            customRules: new CustomRunRuleSet(),
            "hex_p_prismatic_armory");

        var pawnShop = AddOwnedItem(run, PawnShopId, ETier.Diamond, EInventorySection.Hand, slot: 0, enchantment: "Turbo");

        // 1) 附魔祭坛（Yetarian Tomb = Icy）：在已有 Turbo 的 1/2 物品上提交 -> 追加成 [Icy, Turbo] (2/2)
        EnterEncounter(run, engine, YetarianTombPedestalId, ECardType.PedestalEncounter);
        Assert.Equal(ERunState.Pedestal, run.State);
        int revBeforePed = run.VisualBindingsRevision;
        var commitIcy = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(pawnShop.InstanceId) });
        Assert.Null(commitIcy.Error);
        Assert.Equal(2, pawnShop.CoreCard!.GetAllEnchantments().Count);
        Assert.Equal("Icy", pawnShop.CoreCard.Enchantment);
        Assert.Contains("Turbo", pawnShop.CoreCard.PermanentExtraEnchantments, StringComparer.OrdinalIgnoreCase);
        Assert.True(run.VisualBindingsRevision > revBeforePed);

        // 2) ValueAndConditionEvaluator.EvaluateHasEnchantment 必须识别副槽中的 Turbo（以及主槽中的 Icy）
        var checkPs = new PlayerState("p1", "P1", "Pygmalien");
        run.ApplyLayeredPlayerStateTo(checkPs);
        Assert.Equal(2, checkPs.MaxEnchantmentSlots); // RunState.ApplyLayeredPlayerStateTo 统一源头同步
        var evalCtx = new RuleExecutionContext(Repo.Value, RuleScope.OutOfCombat, checkPs, checkPs, new Random(1));

        var hasTurboCond = new RuleNode { Type = "TCardConditionalHasEnchantment", Enchantment = "Turbo", IsNot = false };
        var notHasTurboCond = new RuleNode { Type = "TCardConditionalHasEnchantment", Enchantment = "Turbo", IsNot = true };
        var hasIcyCond = new RuleNode { Type = "TCardConditionalHasEnchantment", Enchantment = "Icy", IsNot = false };
        var hasAnyCond = new RuleNode { Type = "TCardConditionalHasEnchantment", Enchantment = null, IsNot = true };
        Assert.True(ValueAndConditionEvaluator.EvaluateCardCondition(hasTurboCond, pawnShop.CoreCard, checkPs, evalCtx));
        Assert.False(ValueAndConditionEvaluator.EvaluateCardCondition(notHasTurboCond, pawnShop.CoreCard, checkPs, evalCtx));
        Assert.True(ValueAndConditionEvaluator.EvaluateCardCondition(hasIcyCond, pawnShop.CoreCard, checkPs, evalCtx));
        Assert.True(ValueAndConditionEvaluator.EvaluateCardCondition(hasAnyCond, pawnShop.CoreCard, checkPs, evalCtx));

        // 3) 再次进入 Sirocco Steppe（Turbo 祭坛）提交已有 [Icy, Turbo] 的物品：必须被祭坛条件/防重复校验拦截
        EnterEncounter(run, engine, SiroccoSteppePedestalId, ECardType.PedestalEncounter);
        var commitDupTurbo = engine.Handle(new CommitToPedestalCommand { InstanceId = new InstanceId(pawnShop.InstanceId) });
        Assert.NotNull(commitDupTurbo.Error);

        // 4) PlayerState.CloneForCombat 必须保留 MaxEnchantmentSlots，确保战中临时附魔同样不覆盖既有附魔
        var combatClone = checkPs.CloneForCombat();
        Assert.Equal(2, combatClone.MaxEnchantmentSlots);

        // 5) RunState.SyncEntryFromCoreCardAndDiff 检测局外 ExtraEnchantments 变化并递增 VisualBindingsRevision
        var secondItem = AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Hand, slot: 3, enchantment: "Heavy");
        int revBeforeSync = run.VisualBindingsRevision;
        secondItem.CoreCard!.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: run.GetMaxEnchantmentSlots());
        var syncEvents = run.SyncEntryFromCoreCardAndDiff(secondItem, Repo.Value.GameMode.StandardPrices);
        Assert.Contains(syncEvents.OfType<GameSimEventCardEnchanted>(), e => e.InstanceId == secondItem.InstanceId && e.EnchantmentType == EEnchantmentType.Fiery);
        Assert.True(run.VisualBindingsRevision > revBeforeSync);
        Assert.Equal(2, secondItem.CoreCard.GetAllEnchantments().Count);

        // 6) RunSnapshotSerializer 无损往返保存与恢复 PermanentExtraEnchantments + DayExtraEnchantments
        secondItem.CoreCard.ApplyEnchantmentWithSlotLimit("Turbo", DurationTarget.Day, preventOverride: false, maxSlots: 2);
        secondItem.CoreCard.ApplyEnchantmentWithSlotLimit("Icy", DurationTarget.Day, preventOverride: false, maxSlots: 2);
        string snapshotJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
        var restored = RunSnapshotSerializer.Deserialize(snapshotJson, Repo.Value);
        var restoredPawn = restored.Cards[pawnShop.InstanceId].CoreCard!;
        Assert.Equal(2, restoredPawn.GetAllPermanentEnchantments().Count);
        Assert.Contains("Icy", restoredPawn.GetAllPermanentEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Turbo", restoredPawn.GetAllPermanentEnchantments(), StringComparer.OrdinalIgnoreCase);

        var restoredSecond = restored.Cards[secondItem.InstanceId].CoreCard!;
        Assert.Equal("Icy", restoredSecond.DayEnchantment);
        Assert.Contains("Turbo", restoredSecond.DayExtraEnchantments, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Heavy", restoredSecond.PermanentExtraEnchantments, StringComparer.OrdinalIgnoreCase);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // P1（#2704）：后期 / 无尽模式彻底屏蔽青铜与白银升级事件及过期前期遭遇
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void P1_Day10_15_20_25_StandardAndEndless_NeverDealsBronzeOrSilverUpgradeEncounters()
    {
        var forbiddenUpgradeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CardPool.PedestalB1B2Id,
            B1B2LevelUpPedestalId,
            B1B2LegacyEventId,
            CardPool.PedestalSterlingId,
            SterlingLevelUpPedestalId,
            UpgradeBronzeStepId,
            UpgradeAllBronzeStepId,
            UpgradeSilverStepId,
            CardArchetypeIndex.FuturaEncounterId,
        };

        uint[] testDays = [10u, 15u, 20u, 25u];
        uint[] daytimeHours = [1u, 2u, 4u, 5u];
        EHero[] heroes = [EHero.Pygmalien, EHero.Vanessa, EHero.Mak, EHero.Dooley];

        foreach (bool isEndless in new[] { false, true })
        {
            var rules = isEndless
                ? new CustomRunRuleSet { IsEndless = true, EndlessMaxDay = 100 }.CloneNormalized()
                : new CustomRunRuleSet().CloneNormalized();

            foreach (uint day in testDays)
            {
                foreach (uint hour in daytimeHours)
                {
                    foreach (var hero in heroes)
                    {
                        for (int seed = 1; seed <= 12; seed++)
                        {
                            var (run, _) = CreateRun(hero: hero, day: day, hour: hour, seed: (int)(day * 1000 + hour * 100 + seed), customRules: rules);
                            // 刻意携带 1 件青铜 + 1 件白银 + 1 件钻石，验证哪怕背包存在低阶物品，Day 10+ 也绝不越过 MaxDay 刷出 B1&B2 / Sterling！
                            AddOwnedItem(run, PopSnappersId, ETier.Bronze, EInventorySection.Hand, 0);
                            AddOwnedItem(run, PawnShopId, ETier.Silver, EInventorySection.Stash, 0);
                            AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Hand, 1);

                            var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);
                            shop.DealHourEncounters();

                            Assert.NotEmpty(run.SelectionSet);
                            foreach (string selId in run.SelectionSet)
                            {
                                string tid = run.Cards[selId].TemplateId.ToString("D");
                                var tpl = Pool.Value.Get(tid);
                                Assert.False(
                                    forbiddenUpgradeIds.Contains(tid),
                                    $"{(isEndless ? "无尽" : "常规")} Day {day} Hour {hour} ({hero}, seed={seed}) 违规刷出青铜/白银升级遭遇：{tpl?.InternalName ?? tid}");
                                Assert.False(
                                    ShopEngine.IsExpiredByOfficialMaxDay(tpl, (int)day),
                                    $"{(isEndless ? "无尽" : "常规")} Day {day} Hour {hour} ({hero}, seed={seed}) 违规刷出已过期前期遭遇：{tpl?.InternalName ?? tid}");
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void P1_EndlessDay25Milestone_ExhaustedSingleSpawnPedestalsAndFullDiamondBoard_StillDealsValidHighTierEnchantPedestal()
    {
        var endlessRules = new CustomRunRuleSet
        {
            IsEndless = true,
            EndlessMaxDay = 100,
        }.CloneNormalized();

        for (int seed = 1; seed <= 25; seed++)
        {
            var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 25, hour: 2, seed: 9000 + seed, customRules: endlessRules);

            // 模拟长无尽局：已访问 The Artist + 全部 12 座单局唯一野外附魔祭坛，且玩家全身满阶钻石（未附魔，Forja 无可升阶目标）
            run.VisitedSingleSpawnEncounterIds.Add(CardPool.PedestalTheArtistId);
            foreach (string wildPedId in CardPool.NonHourlyMilestoneEnchantPedestalIds)
                run.VisitedSingleSpawnEncounterIds.Add(wildPedId);

            AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Hand, 0);
            AddOwnedItem(run, AtmosphericSamplerId, ETier.Diamond, EInventorySection.Hand, 1);

            var shop = new ShopEngine(run, Pool.Value, Repo.Value, endlessRules);
            shop.DealHourEncounters();

            var dealtCards = run.SelectionSet.Select(id => run.Cards[id]).ToList();
            var dealtPedestals = dealtCards.Where(c => c.Type == ECardType.PedestalEncounter).ToList();
            Assert.Single(dealtPedestals);

            string pedId = dealtPedestals[0].TemplateId.ToString("D");
            Assert.NotEqual(CardPool.PedestalB1B2Id, pedId, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual(CardPool.PedestalSterlingId, pedId, StringComparer.OrdinalIgnoreCase);
            // 全身满阶钻石且可附魔：里程碑日应通过单局唯一放宽给出有效附魔祭坛（The Artist 或 12 座野外附魔祭坛），而非死卡无用 Forja
            bool isValidHighTierEnchantPedestal =
                pedId.Equals(CardPool.PedestalTheArtistId, StringComparison.OrdinalIgnoreCase)
                || CardPool.NonHourlyMilestoneEnchantPedestalIds.Contains(pedId);
            Assert.True(
                isValidHighTierEnchantPedestal,
                $"无尽 Day 25 里程碑日全身满阶钻石板应放出合法高阶附魔祭坛，实际={Pool.Value.Get(pedId)?.InternalName ?? pedId}");
        }
    }

    [Fact]
    public void P1_DynamicEncounterSpawners_Day10To25_NeverLeakExpiredEarlyEncountersOrUpgradePedestals()
    {
        uint[] testDays = [10u, 15u, 20u, 25u];
        string[] dynamicEncounters = [AerodromeId, MysteriousPortalId, StreetFestivalId];

        foreach (uint day in testDays)
        {
            var endlessRules = new CustomRunRuleSet { IsEndless = true, EndlessMaxDay = 100 }.CloneNormalized();

            foreach (string encId in dynamicEncounters)
            {
                for (int seed = 1; seed <= 20; seed++)
                {
                    var (run, _) = CreateRun(hero: EHero.Pygmalien, day: day, hour: 2, seed: (int)(day * 500 + seed), customRules: endlessRules);
                    AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Hand, 0);
                    if (encId == MysteriousPortalId)
                        AddOwnedItem(run, WeakpointDetectorId, ETier.Diamond, EInventorySection.Stash, 0);

                    var shop = new ShopEngine(run, Pool.Value, Repo.Value, endlessRules);
                    shop.DealEncounterShelf(encId, isReroll: false);

                    Assert.NotEmpty(run.SelectionSet);
                    foreach (string selId in run.SelectionSet)
                    {
                        var entry = run.Cards[selId];
                        if (entry.Type is not (ECardType.EventEncounter or ECardType.PedestalEncounter))
                            continue;
                        string tid = entry.TemplateId.ToString("D");
                        var tpl = Pool.Value.Get(tid);
                        Assert.NotEqual(CardPool.PedestalB1B2Id, tid, StringComparer.OrdinalIgnoreCase);
                        Assert.NotEqual(CardPool.PedestalSterlingId, tid, StringComparer.OrdinalIgnoreCase);
                        Assert.False(
                            ShopEngine.IsExpiredByOfficialMaxDay(tpl, (int)day),
                            $"动态遭遇 {Pool.Value.Get(encId)?.InternalName} 在 Day {day} (seed={seed}) 漏出已过期前期遭遇：{tpl?.InternalName ?? tid}");
                    }
                }
            }

            // 同步校验 [Mysterious Portal] Scan for Anomalies 经 EncounterStepEngine 走 TActionGameDealCards 路径
            {
                var (run, _) = CreateRun(hero: EHero.Pygmalien, day: day, hour: 2, seed: (int)(day * 777), customRules: endlessRules);
                AddOwnedItem(run, WeakpointDetectorId, ETier.Diamond, EInventorySection.Hand, 0);
                var shop = new ShopEngine(run, Pool.Value, Repo.Value, endlessRules);
                var stepEngine = new EncounterStepEngine(run, Pool.Value, Repo.Value, shop, new Random((int)(day * 777)));
                var scanRes = ExecuteStepByTemplate(run, stepEngine, ScanForAnomaliesStepId, "step_scan_" + day);
                Assert.True(scanRes.Success, scanRes.ErrorMessage);

                Assert.NotEmpty(run.SelectionSet);
                foreach (string selId in run.SelectionSet)
                {
                    var entry = run.Cards[selId];
                    if (entry.Type is not (ECardType.EventEncounter or ECardType.PedestalEncounter))
                        continue;
                    string tid = entry.TemplateId.ToString("D");
                    var tpl = Pool.Value.Get(tid);
                    Assert.False(
                        ShopEngine.IsExpiredByOfficialMaxDay(tpl, (int)day),
                        $"Scan for Anomalies 在 Day {day} 漏出已过期前期遭遇：{tpl?.InternalName ?? tid}");
                }
            }

            // 直接单元测试统一门控 IsAllowedInDynamicEncounterSpawn：硬拦截 B1&B2 / Sterling 及无匹配持有物的 Forja
            {
                var (run, _) = CreateRun(hero: EHero.Pygmalien, day: day, hour: 2, seed: 42, customRules: endlessRules);
                AddOwnedItem(run, BinocularsId, ETier.Diamond, EInventorySection.Hand, 0);
                var shop = new ShopEngine(run, Pool.Value, Repo.Value, endlessRules);

                var b1b2Core = Repo.Value.GetCard(CardPool.PedestalB1B2Id)!;
                var sterlingCore = Repo.Value.GetCard(CardPool.PedestalSterlingId)!;
                var forjaCore = Repo.Value.GetCard(CardPool.PedestalForjaId)!;

                Assert.False(shop.IsAllowedInDynamicEncounterSpawn(Pool.Value.Get(CardPool.PedestalB1B2Id), b1b2Core, null, (int)day, 2, null, new Random(1)));
                Assert.False(shop.IsAllowedInDynamicEncounterSpawn(Pool.Value.Get(CardPool.PedestalSterlingId), sterlingCore, null, (int)day, 2, null, new Random(1)));
                Assert.False(shop.IsAllowedInDynamicEncounterSpawn(Pool.Value.Get(CardPool.PedestalForjaId), forjaCore, null, (int)day, 2, null, new Random(1)));
            }
        }
    }

    [Fact]
    public void P1_UpgradePedestals_Day3To9_EnforceOwnedItemEligibility()
    {
        var b1b2Pool = Pool.Value.Get(CardPool.PedestalB1B2Id);
        var b1b2Core = Repo.Value.GetCard(CardPool.PedestalB1B2Id);
        var sterlingPool = Pool.Value.Get(CardPool.PedestalSterlingId);
        var sterlingCore = Repo.Value.GetCard(CardPool.PedestalSterlingId);
        var forjaPool = Pool.Value.Get(CardPool.PedestalForjaId);
        var forjaCore = Repo.Value.GetCard(CardPool.PedestalForjaId);

        var (run, _) = CreateRun(hero: EHero.Pygmalien, day: 6, hour: 2);
        var shop = new ShopEngine(run, Pool.Value, Repo.Value);

        // 仅持有青铜：B1&B2 / Sterling / Forja 均合法
        var psBronze = new PlayerState("p", "P", "Pygmalien") { Day = 3 };
        psBronze.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(PopSnappersId)!, CardTier.Bronze, null, "b1"));
        Assert.True(shop.HasEligibleOwnedItemForPedestal(b1b2Pool, b1b2Core, psBronze, 3, 2, new Random(1)));
        Assert.True(shop.HasEligibleOwnedItemForPedestal(sterlingPool, sterlingCore, psBronze, 6, 2, new Random(1)));
        Assert.True(shop.HasEligibleOwnedItemForPedestal(forjaPool, forjaCore, psBronze, 9, 2, new Random(1)));

        // 仅持有白银：B1&B2 拦截，Sterling / Forja 放行
        var psSilver = new PlayerState("p", "P", "Pygmalien") { Day = 6 };
        psSilver.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(PawnShopId)!, CardTier.Silver, null, "s1"));
        Assert.False(shop.HasEligibleOwnedItemForPedestal(b1b2Pool, b1b2Core, psSilver, 3, 2, new Random(1)));
        Assert.True(shop.HasEligibleOwnedItemForPedestal(sterlingPool, sterlingCore, psSilver, 6, 2, new Random(1)));
        Assert.True(shop.HasEligibleOwnedItemForPedestal(forjaPool, forjaCore, psSilver, 9, 2, new Random(1)));

        // 仅持有黄金：B1&B2 / Sterling 均拦截，Forja 放行
        var psGold = new PlayerState("p", "P", "Pygmalien") { Day = 8 };
        psGold.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(PawnShopId)!, CardTier.Gold, null, "g1"));
        Assert.False(shop.HasEligibleOwnedItemForPedestal(b1b2Pool, b1b2Core, psGold, 5, 2, new Random(1)));
        Assert.False(shop.HasEligibleOwnedItemForPedestal(sterlingPool, sterlingCore, psGold, 8, 2, new Random(1)));
        Assert.True(shop.HasEligibleOwnedItemForPedestal(forjaPool, forjaCore, psGold, 9, 2, new Random(1)));

        // 仅持有钻石：全部 3 座升阶基座均拦截
        var psDiamond = new PlayerState("p", "P", "Pygmalien") { Day = 10 };
        psDiamond.Hand.TryAddAuto(new CardInstance(Repo.Value.GetCard(BinocularsId)!, CardTier.Diamond, null, "d1"));
        Assert.False(shop.HasEligibleOwnedItemForPedestal(b1b2Pool, b1b2Core, psDiamond, 5, 2, new Random(1)));
        Assert.False(shop.HasEligibleOwnedItemForPedestal(sterlingPool, sterlingCore, psDiamond, 8, 2, new Random(1)));
        Assert.False(shop.HasEligibleOwnedItemForPedestal(forjaPool, forjaCore, psDiamond, 10, 2, new Random(1)));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 协同项（#78/#79）：PvP 对手卡背/Loadout 透传与旧存档自愈
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void CardBackHandoff_RunEngineAndSnapshot_SanitizeGhostPseudoIds_MatchCollectionIdToItemId_AndPreventCrossHeroSkinLeak()
    {
        string tempDb = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"w2_cb_{Guid.NewGuid():N}.sqlite");
        try
        {
            using var db = new BazaarServer.Storage.Persistence(tempDb);
            using var accounts = new BazaarServer.Accounts.AccountStore(db);
            var acc = accounts.GetOrCreateByName("CardBackTester");
            string boardGuid = Guid.NewGuid().ToString("D");
            string carpetGuid = Guid.NewGuid().ToString("D");
            string cardBackGuid = "34ee85f3-50c8-40f9-9079-8b6884e019c4";
            string vanessaSkinGuid = Guid.NewGuid().ToString("D");

            acc.HeroLoadouts["Vanessa"] = new BazaarServer.Accounts.AccountStore.HeroLoadoutState
            {
                HeroId = "Vanessa",
                BoardId = boardGuid,
                CarpetId = carpetGuid,
                CardBackId = cardBackGuid,
                HeroSkinId = vanessaSkinGuid,
            };

            var run = new RunState
            {
                RunId = "w2_cb_run",
                GameModeId = Pool.Value.DefaultGameModeId,
                Hero = EHero.Pygmalien,
                PlayMode = EPlayMode.Unranked,
                Day = 5,
                Hour = 6,
                State = ERunState.Choice,
            };
            var engine = new RunEngine(run, Pool.Value, Monsters.Value, LevelUps.Value, Mode.Value, Repo.Value, new PvpGhostPool(), accounts: accounts);
            var buildMethod = typeof(RunEngine).GetMethod("BuildRichSimPvpOpponent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            // 1) 跨英雄（对手英雄为 Pygmalien，账户仅存 Vanessa Loadout）：只继承通用槽，绝不跨英雄继承 Vanessa 的 HeroSkinId，且收藏条目 Id == ItemId
            var oppCrossHero = (SimPvpOpponent)buildMethod.Invoke(engine, [acc.Username, acc.AccountId.ToString("N"), EHero.Pygmalien, 3u, 15, 5, 1200])!;
            Assert.Equal(boardGuid, oppCrossHero.PlayerLoadout.boardId);
            Assert.Equal(carpetGuid, oppCrossHero.PlayerLoadout.carpetId);
            Assert.Equal(cardBackGuid, oppCrossHero.PlayerLoadout.cardBackId);
            Assert.Null(oppCrossHero.PlayerLoadout.heroSkinIds);
            Assert.NotNull(oppCrossHero.PlayerCollection);
            Assert.Equal(3, oppCrossHero.PlayerCollection!.Count);
            Assert.All(oppCrossHero.PlayerCollection!, ci => Assert.Equal(ci.ItemId, ci.Id));
            Assert.Contains(oppCrossHero.PlayerCollection!, ci => ci.Id == Guid.Parse(cardBackGuid));

            // 2) 无账号幽灵（acc == null）：严禁写入 default_cardback_bazaar / default_board_* 伪串，收藏表为空
            var oppGhost = (SimPvpOpponent)buildMethod.Invoke(engine, ["GhostNpc", "ghost_missing_acc", EHero.Vanessa, 2u, 15, 4, 1000])!;
            Assert.Equal(string.Empty, oppGhost.PlayerLoadout.boardId);
            Assert.Equal(string.Empty, oppGhost.PlayerLoadout.carpetId);
            Assert.Equal(string.Empty, oppGhost.PlayerLoadout.cardBackId);
            Assert.Empty(oppGhost.PlayerCollection);

            // 3) 历史脏档反序列化自愈：清洗 default_* 伪串为空串 ""，并将哈希错配的 ci.Id != ci.ItemId 归一为 Id = ItemId
            Guid realCbGuid = Guid.Parse(cardBackGuid);
            Guid mismatchedHashId = Guid.NewGuid();
            run.CurrentPvpOpponent = new SimPvpOpponent(
                name: "LegacyGhost",
                titlePrefix: "Silver",
                titleSuffix: "Trader",
                rank: BazaarGameShared.TempoNet.Enums.ERank.Silver,
                rating: 1100,
                division: 4,
                victories: 2,
                prestige: 15,
                level: 4,
                hero: EHero.Vanessa,
                playerLoadoutResponse: new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout
                {
                    accountId = "legacy_acc",
                    boardId = "default_board_vanessa",
                    carpetId = "default_carpet_vanessa",
                    cardBackId = "default_cardback_bazaar",
                    stashId = boardGuid,
                },
                playerCollection: new List<BazaarGameShared.TempoNet.Responses.CollectionItemInstanceResponse>
                {
                    new() { Id = mismatchedHashId, ItemId = realCbGuid, MintNumber = 1 },
                });

            string snapJson = RunSnapshotSerializer.Serialize(run, startSelectionDone: true);
            var restored = RunSnapshotSerializer.Deserialize(snapJson, Repo.Value);
            Assert.NotNull(restored.CurrentPvpOpponent);
            Assert.Equal(string.Empty, restored.CurrentPvpOpponent!.PlayerLoadout.boardId);
            Assert.Equal(string.Empty, restored.CurrentPvpOpponent.PlayerLoadout.carpetId);
            Assert.Equal(string.Empty, restored.CurrentPvpOpponent.PlayerLoadout.cardBackId);
            Assert.Equal(boardGuid, restored.CurrentPvpOpponent.PlayerLoadout.stashId);
            Assert.Single(restored.CurrentPvpOpponent.PlayerCollection);
            Assert.Equal(realCbGuid, restored.CurrentPvpOpponent.PlayerCollection[0].Id);
            Assert.Equal(realCbGuid, restored.CurrentPvpOpponent.PlayerCollection[0].ItemId);
        }
        finally
        {
            try { if (System.IO.File.Exists(tempDb)) System.IO.File.Delete(tempDb); } catch { }
        }
    }
}
