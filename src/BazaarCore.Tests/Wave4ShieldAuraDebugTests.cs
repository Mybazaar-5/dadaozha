using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 4 P0 护盾光环 / 双附魔副槽 / 折叠空间（hex_p_pocket_fold）与战中 Tiny 缩格双端根治专项回归测试：
///   1. 1:1 复现玩家 Day 43 无尽皮格盘面（Atmospheric Sampler + 双附魔 Closed Sign[Shielded+Fiery 双向序] + Moon Orb +
///      2×Sitting Duck + Coolant + 双 Abacus + 背包 Loupe + Prosperity + Master Salesman + hex_p_pocket_fold）：
///      验证局外即稳定吃上 Tiny 与 Loupe(+2) 与 Prosperity、战斗模拟及 CombatSimConverter 帧中 Closed Sign 护盾双双飙至 999,999，
///      且帧 0 与战终均零尺寸跳变；
///   2. 端到端 RunEngine 战前光环重算（RunEngine.cs:5118）完整保留 hex_p_pocket_fold 缩格至 CombatSpawnSim，杜绝战中第 0 帧误触 Tiny 重建；
///   3. HextechCombatEngine 折叠空间前置执行（先于幻镜复刻 / 轻装简行 / 精巧工坊 / 巨兽领域），且严守 Layer 1 禁写 *Tags 与禁缩原版 Small；
///   4. 多附魔副槽（ExtraEnchantments）全链路：PruneLostNativeOutputAttributesAfterRebuild 防误删 PermanentAdd、
///      CloneForCombat/CloneNonCombatState/DeepClonePermanent、CombatSimulator.SyncPermanentChangesBack、
///      RunSnapshotSerializer.ResolveWireHiddenTagsCached、RunState.SyncEntryFromCoreCardAndDiff、
///      TooltipFormatter / MechanicSafeAttributeWriter / SpawnQueryEngine；
///   5. PC（CombatPatch.cs）与 Android（bazaar_compat_patches.hpp）B008 CompleteTinyCardTransition / RevealTinyTransition 宝石强刷双端契约守护。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Wave4ShieldAuraDebugTests
{
    private const string AtmosphericSamplerId = "ddbb956b-7c31-461f-ace1-c9ab0e314e18";
    private const string ClosedSignId = "a21b1e80-c633-487b-9292-7552519198c8";
    private const string MoonOrbId = "d0b0c34c-f616-4a51-a0f4-fe63216cf8af";
    private const string SittingDuckId = "b18ca39c-8aa4-40c1-a687-524380b64370";
    private const string CoolantId = "d576f5e8-abfb-44cb-a777-be7cf714e02d";
    private const string AbacusId = "a05d23cb-af36-42fa-aab1-568aba7f30c6";
    private const string LoupeId = "234ae6aa-b94b-456d-a2fb-f0cbcaa9c655";
    private const string ProsperitySkillId = "3c42764f-2a89-4fa2-b901-ca2ec127c411";
    private const string MasterSalesmanSkillId = "b3c7f45e-23f3-44c8-adca-3ca99376e848";
    private const string PopSnappersId = "13f852ba-1d3d-4c1a-b6db-79072e0b19d0";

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
        uint day = 43,
        uint hour = 3,
        int gold = 200,
        int seed = 20261213,
        CustomRunRuleSet? customRules = null,
        params string[] activeHextechIds)
    {
        var run = new RunState
        {
            RunId = "w4shd_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet { IsEndless = true, EndlessMaxDay = 50 }).CloneNormalized(),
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
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 42_000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 42_000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 43);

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
        string? primaryEnchant = null,
        string? secondaryEnchant = null)
    {
        var coreTpl = Repo.Value.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var poolTpl = Pool.Value.Get(templateId);
        var coreTier = ShopEngine.ToCoreTier(tier);
        string instId = $"itm_w4_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, coreTier, null, instId);
        if (!string.IsNullOrWhiteSpace(secondaryEnchant))
            ci.ApplyEnchantmentWithSlotLimit(secondaryEnchant, DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        if (!string.IsNullOrWhiteSpace(primaryEnchant))
            ci.ApplyEnchantmentWithSlotLimit(primaryEnchant, DurationTarget.Permanent, preventOverride: false, maxSlots: 3);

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
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry AddOwnedSkill(RunState run, string templateId, ETier tier = ETier.Diamond)
    {
        var coreTpl = Repo.Value.GetCard(templateId);
        Assert.NotNull(coreTpl);
        var poolTpl = Pool.Value.Get(templateId);
        string instId = $"sk_w4_{run.NextInstanceSeq++}";
        var ci = new CardInstance(coreTpl!, ShopEngine.ToCoreTier(tier), null, instId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = tier,
            Owner = ECombatantId.Player,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry AddHextechVirtualSkill(RunState run, string hextechId)
    {
        var tpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(hextechId);
        Assert.NotNull(tpl);
        var meta = HextechAugmentCatalog.TryGet(hextechId);
        Assert.NotNull(meta);
        string instId = $"hex_w4_{run.NextInstanceSeq++}";
        var ci = new CardInstance(tpl!, CardTier.Diamond, null, instId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(meta!.BaseVisualTemplateId),
            CustomCardId = meta.VisualBindingId,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
        };
        entry.BindAlignedCoreCard(ci);
        run.Cards[instId] = entry;
        return entry;
    }

    [Theory]
    [InlineData("Shielded", "Fiery")]
    [InlineData("Fiery", "Shielded")]
    public void ExactPlayerBoard_DualEnchantClosedSign_PocketFold_Prosperity_Reaches999999Shield_AndZeroFrame0SizeJump(
        string primaryEnchant,
        string secondaryEnchant)
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "PygmalienPlayer", "Pygmalien", 42_000, 20, 200, 10)
        {
            Day = 43,
            Hour = 3,
            MaxEnchantmentSlots = 2,
        };

        var sampler = new CardInstance(repo.GetCard(AtmosphericSamplerId)!, CardTier.Diamond, null, "card_sampler");
        var closedSign = new CardInstance(repo.GetCard(ClosedSignId)!, CardTier.Diamond, null, "card_closed_sign");
        closedSign.ApplyEnchantmentWithSlotLimit(secondaryEnchant, DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        closedSign.ApplyEnchantmentWithSlotLimit(primaryEnchant, DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        closedSign.ModifyAttribute("ShieldApplyAmount", "Add", 555, DurationTarget.Permanent);
        closedSign.ModifyAttribute("SellPrice", "Add", 12, DurationTarget.Permanent);

        var moonOrb = new CardInstance(repo.GetCard(MoonOrbId)!, CardTier.Diamond, "Shielded", "card_moon_orb");
        moonOrb.ModifyAttribute("ShieldApplyAmount", "Add", 415, DurationTarget.Permanent);
        var duck1 = new CardInstance(repo.GetCard(SittingDuckId)!, CardTier.Legendary, null, "card_duck_1");
        var duck2 = new CardInstance(repo.GetCard(SittingDuckId)!, CardTier.Legendary, null, "card_duck_2");
        var coolant = new CardInstance(repo.GetCard(CoolantId)!, CardTier.Diamond, "Shielded", "card_coolant");
        coolant.ModifyAttribute("ShieldApplyAmount", "Add", 435, DurationTarget.Permanent);
        var abacus1 = new CardInstance(repo.GetCard(AbacusId)!, CardTier.Diamond, null, "card_abacus_1");
        var abacus2 = new CardInstance(repo.GetCard(AbacusId)!, CardTier.Diamond, "Restorative", "card_abacus_2");
        abacus2.ModifyAttribute("SellPrice", "Add", 227, DurationTarget.Permanent);
        abacus2.ModifyAttribute("HealAmount", "Add", 415, DurationTarget.Permanent);

        // 1) 放置全盘 8 卡 + 背包 Loupe + Prosperity + Master Salesman + hex_p_pocket_fold 虚拟技能
        Assert.True(p1.Hand.TryPlaceOrShift(sampler, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(closedSign, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(moonOrb, 4));
        Assert.True(p1.Hand.TryPlaceOrShift(duck1, 5));
        Assert.True(p1.Hand.TryPlaceOrShift(duck2, 6));
        Assert.True(p1.Hand.TryPlaceOrShift(coolant, 7));
        Assert.True(p1.Hand.TryPlaceOrShift(abacus1, 8));
        Assert.True(p1.Hand.TryPlaceOrShift(abacus2, 9));

        var loupe = new CardInstance(repo.GetCard(LoupeId)!, CardTier.Diamond, null, "card_loupe");
        Assert.True(p1.Stash.TryPlaceOrShift(loupe, 0));

        p1.Skills.Add(new CardInstance(repo.GetCard(ProsperitySkillId)!, CardTier.Diamond, null, "sk_prosperity"));
        p1.Skills.Add(new CardInstance(repo.GetCard(MasterSalesmanSkillId)!, CardTier.Diamond, null, "sk_salesman"));
        p1.Skills.Add(new CardInstance(HextechAugmentCatalog.TryGetVirtualSkillTemplate("hex_p_pocket_fold")!, CardTier.Diamond, null, "sk_pocket_fold"));

        // 2) 局外光环求值：hex_p_pocket_fold 必须直接在 AuraEngine 内生效，使 Closed Sign 缩为 Small，
        //    立刻吃到 Loupe (+2 价值) 与 Prosperity 护盾，且严守 Layer 1 禁写 ExtraTags/AuraTags
        double baseSellBeforeOoc = closedSign.GetPermanentAttributeBase("SellPrice", repo.GameMode.StandardPrices);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 43, hour: 3, repo);

        Assert.True(closedSign.IsTiny, "hex_p_pocket_fold 局外重算后 Closed Sign 必须维持 Tiny 缩格");
        Assert.Equal(CardSize.Small, closedSign.EffectiveSize);
        Assert.DoesNotContain("Tiny", closedSign.ExtraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", closedSign.AuraTags, StringComparer.OrdinalIgnoreCase);
        Assert.True(closedSign.HasHiddenTag("Shield"), "无论 Shielded 在主槽还是副槽，HasHiddenTag(\"Shield\") 必须恒为 true");
        Assert.True(closedSign.HasHiddenTag("Burn"), "无论 Fiery 在主槽还是副槽，HasHiddenTag(\"Burn\") 必须恒为 true");
        Assert.True(
            closedSign.GetAttribute("SellPrice", repo.GameMode.StandardPrices) > baseSellBeforeOoc,
            "局外缩格后 Closed Sign 必须立即吃到背包 Loupe 的 Small 物品 +价值光环");
        Assert.True(closedSign.AuraAdd.GetValueOrDefault("ShieldApplyAmount", 0) >= 250, "局外 Closed Sign 必须吃到繁荣昌盛护盾光环");

        // 3) 构造高血木桩对手运行真实战斗模拟，验证双算盘叠价值后 Closed Sign 与 Moon Orb / Coolant 同步飙至 999,999 盾
        var p2 = new PlayerState("opponent", "ThugDummy", "Common", 500_000, 20, 0, 10) { Day = 43, Hour = 3 };
        var dummyWeapon = new CardInstance(repo.GetCard(PopSnappersId)!, CardTier.Diamond, null, "opp_dummy_1");
        p2.Hand.TryPlaceOrShift(dummyWeapon, 0);

        var mod = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hex_p_pocket_fold", "hex_p_prismatic_armory" },
            MaxDurationMsOverride = 75_000,
        };
        var result = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 4301,
            combatType: "PVE",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: mod,
            timelineSampleIntervalMs: CombatSimConverter.FrameStepMs);

        Assert.True(result.Timeline.Count > 10);
        int maxClosedSignShield = 0;
        int maxMoonOrbShield = 0;
        int maxCoolantShield = 0;
        foreach (var snap in result.Timeline)
        {
            foreach (var cf in snap.Cards)
            {
                if (cf.InstanceId == "card_closed_sign") maxClosedSignShield = Math.Max(maxClosedSignShield, cf.ShieldApplyAmount);
                else if (cf.InstanceId == "card_moon_orb") maxMoonOrbShield = Math.Max(maxMoonOrbShield, cf.ShieldApplyAmount);
                else if (cf.InstanceId == "card_coolant") maxCoolantShield = Math.Max(maxCoolantShield, cf.ShieldApplyAmount);
            }
        }
        Assert.Equal(SafeMath.CardAttributeCap, maxMoonOrbShield);
        Assert.Equal(SafeMath.CardAttributeCap, maxCoolantShield);
        Assert.Equal(
            SafeMath.CardAttributeCap,
            maxClosedSignShield);

        // 4) 验证 CombatSimConverter 转换：开战前已带 Tiny(Small) 的 Closed Sign 帧 0 严禁发生 Medium->Small 尺寸跳变，
        //    且线缆帧中的 ShieldApplyAmount 同样推至 999,999（绝不卡死在 1,425）
        static RunState.CardEntry ToEntry(CardInstance ci, ECombatantId owner, ECardType type, EInventorySection? sec)
        {
            var e = new RunState.CardEntry
            {
                InstanceId = ci.InstanceId,
                TemplateId = Guid.TryParse(ci.Template.Id, out var g) ? g : Guid.NewGuid(),
                Type = type,
                Size = ci.EffectiveSize switch { CardSize.Large => ECardSize.Large, CardSize.Medium => ECardSize.Medium, _ => ECardSize.Small },
                Tier = ETier.Diamond,
                Enchantment = !string.IsNullOrEmpty(ci.Enchantment) && Enum.TryParse<EEnchantmentType>(ci.Enchantment, true, out var en) ? en : null,
                Owner = owner,
                Section = sec,
                Socket = sec.HasValue ? (EContainerSocketId)Math.Clamp(ci.StartSlot, 0, 9) : null,
            };
            e.Attributes[ECardAttributeType.ShieldApplyAmount] = (int)Math.Round(ci.GetAttribute("ShieldApplyAmount"));
            e.Attributes[ECardAttributeType.SellPrice] = (int)Math.Round(ci.GetAttribute("SellPrice", Repo.Value.GameMode.StandardPrices));
            if (ci.IsTiny)
                e.Attributes[ECardAttributeType.Tiny] = 1;
            e.BindAlignedCoreCard(ci);
            return e;
        }

        var p1Entries = p1.Hand.Cards.Select(c => ToEntry(c, ECombatantId.Player, ECardType.Item, EInventorySection.Hand))
            .Concat(p1.Skills.Select(s => ToEntry(s, ECombatantId.Player, ECardType.Skill, null)))
            .ToList();
        var p2Entries = p2.Hand.Cards.Select(c => ToEntry(c, ECombatantId.Opponent, ECardType.Item, EInventorySection.Hand)).ToList();
        var p1Map = p1Entries.ToDictionary(e => e.InstanceId, e => e.CoreCard, StringComparer.Ordinal);
        var p2Map = p2Entries.ToDictionary(e => e.InstanceId, e => e.CoreCard, StringComparer.Ordinal);

        var sim = CombatSimConverter.ToCombatSim(result, repo, p1Map, p2Map, p1Entries, p2Entries);
        var closedId = new InstanceId("card_closed_sign");
        if (sim.Frames.Count > 0 && sim.Frames[0].CardUpdates.TryGetValue(closedId, out var f0Update))
        {
            Assert.Null(f0Update.Size);
        }

        int wirePeakShield = 0;
        for (int i = 0; i < sim.Frames.Count; i++)
        {
            if (sim.Frames[i].CardUpdates.TryGetValue(closedId, out var cu)
                && cu.Attributes.TryGetValue(ECardAttributeType.ShieldApplyAmount, out var shdUpd))
            {
                wirePeakShield = Math.Max(wirePeakShield, shdUpd.CurrentValue);
            }
        }
        Assert.Equal(SafeMath.CardAttributeCap, wirePeakShield);
    }

    [Fact]
    public void RunEngine_PreCombatAuraRecalc_PreservesPocketFoldTinyInCombatSpawnSim_WithZeroFrame0SizeJump()
    {
        var hexRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.HextechAugments,
            IsEndless = true,
            EndlessMaxDay = 50,
        }.CloneNormalized();
        var (run, engine) = CreateRun(
            hero: EHero.Pygmalien,
            day: 12,
            hour: 3,
            gold: 200,
            seed: 20261213,
            customRules: hexRules,
            "hex_p_pocket_fold",
            "hex_p_prismatic_armory");

        AddHextechVirtualSkill(run, "hex_p_pocket_fold");
        AddHextechVirtualSkill(run, "hex_p_prismatic_armory");
        var sampler = AddOwnedItem(run, AtmosphericSamplerId, ETier.Diamond, EInventorySection.Hand, 0);
        var closedSign = AddOwnedItem(run, ClosedSignId, ETier.Diamond, EInventorySection.Hand, 2, primaryEnchant: "Shielded", secondaryEnchant: "Fiery");
        AddOwnedItem(run, MoonOrbId, ETier.Diamond, EInventorySection.Hand, 4, primaryEnchant: "Shielded");
        AddOwnedItem(run, LoupeId, ETier.Diamond, EInventorySection.Stash, 0);
        AddOwnedSkill(run, ProsperitySkillId);

        engine.ReconcileAndVerifyBoardInvariants("TestSetupPocketFoldCombat");
        Assert.Equal(ECardSize.Small, closedSign.Size);
        Assert.True(closedSign.CoreCard!.IsTiny);
        Assert.Equal(ECardSize.Medium, sampler.Size);

        // 注入合法 PvE 野怪遭遇并真正发起战斗（覆盖 RunEngine.cs:5118 战前光环重算全路径）
        var monsterEnc = Repo.Value.CardsById.Values
            .First(c => string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
                        && Guid.TryParse(c.Id, out _)
                        && Pool.Value.Get(c.Id) != null);
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_w4_pve_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(monsterEnc.Id),
            Type = ECardType.CombatEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Opponent,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var res = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(res.Error);
        Assert.NotNull(res.CombatSpawnSim);
        Assert.NotNull(res.Combat);

        // 1) CombatSpawnSim 下发的 Closed Sign 必须保持 Small + Tiny=1，并携带 Shield + Burn 双隐藏标签
        Assert.True(res.CombatSpawnSim!.Cards.TryGetValue(closedSign.InstanceId, out var spawnClosed));
        Assert.NotNull(spawnClosed);
        Assert.Equal(ECardSize.Small, spawnClosed!.Size);
        Assert.True(spawnClosed.Attributes.TryGetValue(ECardAttributeType.Tiny, out var tinyDelta));
        Assert.Equal(1, tinyDelta.Value);
        Assert.NotNull(spawnClosed.HiddenTags);
        Assert.Contains(EHiddenTag.Shield, spawnClosed.HiddenTags!);
        Assert.Contains(EHiddenTag.Burn, spawnClosed.HiddenTags!);

        // 2) CombatSim 第 0 帧严禁下发 Medium->Small 尺寸跃变（彻底阻断战中第 0 帧误触 Tiny 动画重建）
        var closedWireId = new InstanceId(closedSign.InstanceId);
        if (res.Combat!.Frames.Count > 0 && res.Combat.Frames[0].CardUpdates.TryGetValue(closedWireId, out var f0Cu))
        {
            Assert.Null(f0Cu.Size);
        }
    }

    [Fact]
    public void HextechPocketFold_ExecutesBeforeSizeAndSlotHextechs_AndSkipsPhantomAndSmall()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("p1", "FoldOrder", "Pygmalien", 2000, 20, 50, 10);
        var p2 = new PlayerState("p2", "Opp", "Vanessa", 2000, 20, 50, 10);

        // 满盘 10/10：2(Sampler) + 2(Closed Sign Shielded) + 6×Small(PopSnappers) = 10 格
        var sampler = new CardInstance(repo.GetCard(AtmosphericSamplerId)!, CardTier.Gold, null, "fo_sampler");
        var closedSign = new CardInstance(repo.GetCard(ClosedSignId)!, CardTier.Diamond, "Shielded", "fo_closed");
        closedSign.ModifyAttribute("ShieldApplyAmount", "Add", 100, DurationTarget.Permanent);
        Assert.True(p1.Hand.TryPlaceOrShift(sampler, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(closedSign, 2));
        for (int s = 4; s < 10; s++)
        {
            var small = new CardInstance(repo.GetCard(PopSnappersId)!, CardTier.Bronze, null, $"fo_small_{s}");
            Assert.True(p1.Hand.TryPlaceOrShift(small, s));
        }
        Assert.Equal(10, p1.Hand.Cards.Sum(c => c.SlotWidth));

        double shieldBefore = closedSign.GetAttribute("ShieldApplyAmount");
        var mod = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "hex_p_pocket_fold",
                "hex_s_small_swarm",
                "hex_p_mirror_cloner",
            },
        };

        HextechCombatEngine.ApplyPreCombatAuras(p1, p2, mod, repo, new Random(77));

        // 1) Closed Sign 必须先被折叠为 1 格（CombatAdd["Tiny"]=1），且严守 Layer 1 禁写 ExtraTags
        Assert.True(closedSign.IsTiny);
        Assert.Equal(1, closedSign.SlotWidth);
        Assert.True(closedSign.CombatAdd.GetValueOrDefault("Tiny", 0) >= 1);
        Assert.DoesNotContain("Tiny", closedSign.ExtraTags, StringComparer.OrdinalIgnoreCase);

        // 2) 因为折叠空间前置执行：
        //    - hex_s_small_swarm（小型群像）必须给缩为 1 格的 Closed Sign 吃到 1.5x 护盾倍率；
        //    - hex_p_mirror_cloner（幻镜复刻）必须感知折叠腾出的 1 格空位并成功生成 1 个迷你幻影！
        Assert.True(
            closedSign.GetAttribute("ShieldApplyAmount") >= shieldBefore * 1.45,
            $"折叠后的 Closed Sign 应吃到 hex_s_small_swarm 加成（前={shieldBefore}，后={closedSign.GetAttribute("ShieldApplyAmount")}）");
        Assert.Contains(p1.Hand.Cards, c => c.InstanceId.StartsWith("hex_phantom_", StringComparison.Ordinal));

        // 3) FindPocketFoldTarget 必须永远跳过 hex_phantom_* 与原版 Small 物品
        var targetAgain = HextechCombatEngine.FindPocketFoldTarget(p1);
        Assert.Same(closedSign, targetAgain);
        foreach (var small in p1.Hand.Cards.Where(c => c.InstanceId.StartsWith("fo_small_", StringComparison.Ordinal)))
        {
            Assert.False(small.IsTiny);
        }
    }

    [Fact]
    public void MultiEnchant_SecondarySlot_PruneGuard_FourLayerClone_SyncBack_WireHiddenTags_AndHelpers()
    {
        var repo = Repo.Value;
        var closedTpl = repo.GetCard(ClosedSignId)!;

        // 1) PruneLostNativeOutputAttributesAfterRebuild：副槽永久 Shielded 被战中临时附魔短时挤出时，严禁误删 PermanentAdd["ShieldApplyAmount"]！
        var card = new CardInstance(closedTpl, CardTier.Diamond, null, "me_prune_1");
        card.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 2);
        card.ModifyAttribute("ShieldApplyAmount", "Add", 500, DurationTarget.Permanent);
        Assert.Equal("Fiery", card.Enchantment);
        Assert.Contains("Shielded", card.PermanentExtraEnchantments, StringComparer.OrdinalIgnoreCase);

        // 施加战中临时 Turbo（maxSlots=2 将副槽 Shielded 短时挤出表层视图），随后结束战斗清除 Combat 附魔
        card.ApplyEnchantmentWithSlotLimit("Turbo", DurationTarget.Combat, preventOverride: false, maxSlots: 2, replaceCombatSlot: true);
        Assert.Equal(500.0, card.PermanentAdd.GetValueOrDefault("ShieldApplyAmount", 0), precision: 6);
        card.RemoveEnchantment(DurationTarget.Combat);
        Assert.True(card.HasEnchantment("Shielded"));
        Assert.Equal(520.0, card.GetAttribute("ShieldApplyAmount"), precision: 6);

        // 2) 四层附魔克隆（CloneForCombat / CloneNonCombatState 保留 Day/Hour 副槽，DeepClonePermanent 仅保留 Permanent 层）
        var layered = new CardInstance(closedTpl, CardTier.Diamond, null, "me_layer_1");
        layered.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        layered.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        layered.ApplyEnchantmentWithSlotLimit("Restorative", DurationTarget.Day, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        layered.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Day, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        layered.ApplyEnchantmentWithSlotLimit("Heavy", DurationTarget.Hour, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        layered.ApplyEnchantmentWithSlotLimit("Icy", DurationTarget.Hour, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        Assert.Equal(6, layered.GetAllEnchantments().Count);

        var combatCopy = layered.CloneForCombat();
        Assert.Equal(6, combatCopy.GetAllEnchantments().Count);
        Assert.Contains("Shielded", combatCopy.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Restorative", combatCopy.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Heavy", combatCopy.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);

        var nonCombatCopy = layered.CloneNonCombatState("me_layer_nc");
        Assert.Equal(6, nonCombatCopy.GetAllEnchantments().Count);

        var permOnlyCopy = layered.DeepClonePermanent("me_layer_perm");
        Assert.Equal(2, permOnlyCopy.GetAllEnchantments().Count);
        Assert.Contains("Shielded", permOnlyCopy.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Fiery", permOnlyCopy.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Empty(permOnlyCopy.DayExtraEnchantments);
        Assert.Empty(permOnlyCopy.HourExtraEnchantments);

        // 3) SyncNonCombatEnchantments 同步副槽永久附魔变更
        var origForSync = new CardInstance(closedTpl, CardTier.Diamond, "Fiery", "me_sync_1");
        origForSync.SyncNonCombatEnchantments(
            perm: "Fiery",
            day: null,
            hour: null,
            permExtras: new[] { "Shielded" },
            maxSlotsHint: 2);
        Assert.True(origForSync.HasEnchantment("Shielded"));
        Assert.True(origForSync.HasHiddenTag("Shield"));

        // 4) RunSnapshotSerializer.ResolveWireHiddenTagsCached 必须感知副槽附魔变更（无脏缓存）
        var wireCard = new CardInstance(closedTpl, CardTier.Diamond, "Fiery", "me_wire_1");
        var wireEntry = new RunState.CardEntry
        {
            InstanceId = "me_wire_1",
            TemplateId = Guid.Parse(ClosedSignId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Enchantment = EEnchantmentType.Fiery,
            Owner = ECombatantId.Player,
        };
        wireEntry.BindAlignedCoreCard(wireCard);
        var beforeHt = RunSnapshotSerializer.ResolveWireHiddenTagsCached(wireEntry);
        Assert.NotNull(beforeHt);
        Assert.Contains(EHiddenTag.Burn, beforeHt!);
        Assert.DoesNotContain(EHiddenTag.Shield, beforeHt!);

        wireCard.SyncPermanentExtraEnchantments(new[] { "Shielded" });
        var afterHt = RunSnapshotSerializer.ResolveWireHiddenTagsCached(wireEntry);
        Assert.NotNull(afterHt);
        Assert.Contains(EHiddenTag.Burn, afterHt!);
        Assert.Contains(EHiddenTag.Shield, afterHt!);

        // 5) TooltipFormatter & MechanicSafeAttributeWriter 必须识别副槽附魔
        var tooltips = TooltipFormatter.FormatTooltips(wireCard, localization: repo.Localization);
        Assert.True(tooltips.Count >= 2);
        Assert.Contains(tooltips, line => line.Contains(EnchantmentNames.GetChineseName("Fiery"), StringComparison.Ordinal));
        Assert.Contains(tooltips, line => line.Contains(EnchantmentNames.GetChineseName("Shielded"), StringComparison.Ordinal));
        Assert.True(MechanicSafeAttributeWriter.HasInherentProtectedAttribute(wireCard, "ShieldApplyAmount"));
    }

    [Fact]
    public void ClientTinyTransitionResync_PcAndAndroid_SourceContractGuard()
    {
        string repoRoot = FindRepoRoot();
        string pcCombatPatchPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "CombatPatch.cs");
        Assert.True(File.Exists(pcCombatPatchPath), $"未找到 {pcCombatPatchPath}");
        string pcSrc = File.ReadAllText(pcCombatPatchPath);

        Assert.Contains("CompleteTinyCardTransition", pcSrc, StringComparison.Ordinal);
        Assert.Contains("RevealTinyTransition", pcSrc, StringComparison.Ordinal);
        Assert.Contains("RefreshTinyTransitionCardVisuals", pcSrc, StringComparison.Ordinal);
        Assert.Contains("InitializeGems", pcSrc, StringComparison.Ordinal);

        string androidCompatPath = @".-android\native-hook\bazaar_compat_patches.hpp";
        if (File.Exists(androidCompatPath))
        {
            string andSrc = File.ReadAllText(androidCompatPath);
            Assert.Contains("Hook_BoardManager_CompleteTinyCardTransition", andSrc, StringComparison.Ordinal);
            Assert.Contains("Hook_ItemController_RevealTinyTransition", andSrc, StringComparison.Ordinal);
            Assert.Contains("RefreshTinyTransitionCardVisualsAndroid", andSrc, StringComparison.Ordinal);
            Assert.Contains("B008.BoardManager.CompleteTinyCardTransition(3)", andSrc, StringComparison.Ordinal);
            Assert.Contains("B008.ItemController.RevealTinyTransition(0)", andSrc, StringComparison.Ordinal);
        }
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "AGENTS.md")) && Directory.Exists(Path.Combine(dir, "src")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return @".";
    }
}
