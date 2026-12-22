using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BazaarCore.Combat;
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
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Services;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave v17.3 RunEngine、门票一票进一次、战中变形零泄漏、强化多附魔、云存档服务端兼容与下架皮肤全链路行为回归测试：
///   1. Bug-03（hex_p_mirror_cloner 幻镜复刻）：战后 DespawnMessage 必发 CardDisposed 且绝不永久残留在 _run.Cards；
///   2. Bug-02（BUG-MVH8 无尽镜中之我倍率暴走）：无尽 Day 27 叠加 3 闪亮腰带打镜中之我，血量保持 ~1.25x 绝不 11x~33x 撞顶；
///   3. Bug-04（hex_s_full_refund 全额退货）：拾取后立即刷新已持有物品卖价且卖卡全额入账；
///   4. Bug-08（强化事件 20g 多附魔零覆盖）：Enchant (Form) / Enchant (Botul) / Enchant (Flambe) / Form - Enchant Shiny 在多附魔模式下 100% 保留既有附魔且 W8b 零补救；
///   5. Bug-12（BUG-D5MK 战中链式变形与敌方变形清场零泄漏）：回收桶多跳链式变形与敌方变形产物在 DespawnMessage 100% 覆盖回收；
///   6. Bug-07（回复口器同帧多附魔被动去重）：无主动冷却被动物品同帧触发基础+附魔双能力仅计 1 次 UseCount；
///   7. BUG-783J（全员迷你 AllMini 产卡/奇遇步缩格）：RegisterSpawnedCoreCard 与 EncounterStepEngine 生成的冠军腰带正确缩为 1 格 Tiny；
///   8. 任务 7（全部 3 张门票一票进一次）：CrashSite / Temple / TinyWorld 次日 Hour 1 均开放，双票进房仅扣 1 张，无票拒进，持新票/余票次日可再进（含无尽高天）；
///   9. Bug-10（云存档 upload-commit）：主字段 uploadToken + 旧客户端别名 uploadId/draftId 均通过归属校验提交并返回 savedAtUtc，跨账号/空值硬拒；
///   10. 任务 9（删除二次元皮肤 vanessa-anime-skin）：仓库目录与 deploy_remote.py 白名单均已彻底清除。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave173_RunEngineAndTicketsTests
{
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1"; // Weapon (Medium)
    private const string BeltId = "4f8bc475-212c-49cf-b3e5-d1f971897a24"; // Belt (Medium, HP aura)
    private const string ChampionshipBeltId = "fd701d0e-11d8-4bd3-bfc9-f8071c810fc2"; // Medium Legendary
    private const string RecyclingBinId = "8f6eebd6-db14-48f8-9407-5962772e7dec"; // Mak Medium
    private const string RainbowPotionId = "2974e199-fa53-4d40-87a6-0ec6722a4aef"; // Potion (Burn+Poison)
    private const string BottledLightningId = "df87dc00-f0fe-4e47-b864-ad6b4bfea81a"; // Potion, Weapon
    private const string RegenPotionId = "16b0d645-3a47-45a1-be2a-1e3ee311f33e"; // Regeneration Potion
    private const string BrokenBottleId = "f5ab9d64-2ba8-4210-9cf7-4564413b8d00"; // Potion, Weapon
    private const string ProboscisId = "ffcc9b4e-24f2-479b-ab80-7bfbaec664f2"; // Proboscis (0-CD Passive)
    private const string EnchantFormStepId = "6dd18408-93e7-46d3-9835-6b93d3294c0a"; // 20g Weapon enchant
    private const string EnchantBotulStepId = "0e7ff8fa-5464-4f45-a281-18b7f3e02f41"; // 20g Poison enchant
    private const string EnchantFlambeStepId = "2284359e-ee5e-4098-a127-e9a159d7f1e6"; // 20g Burn enchant
    private const string EnchantLaunchTowerStepId = "472d42cc-6d6b-4302-a3f7-a516d8ea447f"; // 20g Flying item enchant (Launch Tower)
    private const string AirplaneGlueId = "004cb876-1ed2-4a4b-88d4-475cea76a03d"; // Flying item (Bronze+, all 12 enchantments)

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Vanessa,
        uint day = 3,
        uint hour = 3,
        int gold = 100,
        int seed = 173001,
        CustomRunRuleSet? customRules = null)
    {
        var run = new RunState
        {
            RunId = $"wave173_{seed}_{Guid.NewGuid():N}"[..24],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = hero,
            Day = day,
            Hour = hour,
            RngSeed = seed,
            MasterSeed = seed,
            UnlockedSlots = 0x3FF, // 全 10 格解锁
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
        };
        run.HandGrid.UnlockedMask = 0x3FF;
        run.StashGrid.UnlockedMask = 0x3FF;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 1500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 1500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, Math.Max(1, (int)day));
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 5);

        var engine = new RunEngine(run, Fx.Pool, Fx.Monsters, Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts, Fx.ArchetypeIndex);
        run.StartSelectionDone = true;
        run.State = ERunState.Choice;
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        CardTier tier,
        EInventorySection section,
        int slot,
        string? enchantment = null,
        string? extraEnchantment = null)
    {
        var coreTpl = Fx.Repo.GetCard(templateId);
        Assert.NotNull(coreTpl);
        string instId = $"itm_{Guid.NewGuid():N}"[..16];
        var core = new CardInstance(coreTpl!, tier, enchantment, instId);
        if (!string.IsNullOrWhiteSpace(extraEnchantment))
        {
            core.TryApplyEnchantmentUnified(extraEnchantment, DurationTarget.Permanent, CardInstance.UnlimitedEnchantmentSlots, preventOverride: false);
        }
        run.MetadataOverrides?.ApplyToCard(core);

        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = 0x3FF;
        Assert.True(grid.TryPlaceOrShift(core, slot) || grid.TryAddAuto(core), $"无法放置物品 {templateId} 到 {section}:{slot}");

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(coreTpl!.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(core.EffectiveSize.ToString()),
            Tier = ShopEngine.ParseTier(core.Tier.ToString()),
            Enchantment = Enum.TryParse<EEnchantmentType>(core.Enchantment, true, out var pe) ? pe : null,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)Math.Clamp(core.StartSlot, 0, 9),
        };
        entry.BindAlignedCoreCard(core);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry);
        RunState.PopulateMetaFromTemplate(entry, Fx.Pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string encounterTemplateId, ECardType type, string prefix = "enc")
    {
        var tpl = Fx.Pool.Get(encounterTemplateId);
        var coreTpl = Fx.Repo.GetCard(encounterTemplateId);
        string instId = $"{prefix}_{Guid.NewGuid():N}"[..16];
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(encounterTemplateId),
            Type = type,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = null,
            IsFreeCandidate = true,
        };
        RunState.PopulateMetaFromTemplate(entry, tpl, coreTpl);
        run.Cards[instId] = entry;
        run.SelectionSet.Add(instId);
        return entry;
    }

    private static string FindAnySmallVanillaItemId()
    {
        var item = Fx.Repo.AlwaysSpawnableItems.First(c =>
            c.CardSize == CardSize.Small
            && c.Tiers is { Count: > 0 }
            && c.Tiers.Values.Any(t => t.Attributes != null && t.Attributes.GetValueOrDefault("CooldownMax", 0) > 0));
        return item.Id;
    }

    private static string FindAnyPveCombatEncounterId()
    {
        var enc = Fx.Pool.OfType("CombatEncounter")
            .First(t => !string.IsNullOrWhiteSpace(t.MonsterTemplateId)
                && Fx.Repo.MonstersById.ContainsKey(t.MonsterTemplateId!));
        return enc.Id;
    }

    private static int GetStatValue(CombatSim sim, string instanceId, ECardStats stat)
    {
        if (sim.CardStats != null
            && sim.CardStats.TryGetValue(instanceId, out var dict)
            && dict.TryGetValue(stat, out int val))
        {
            return val;
        }
        return 0;
    }

    // =========================================================================
    // 1. Bug-03（hex_p_mirror_cloner 幻镜复刻）：战后必发 CardDisposed 且绝不残留盘面
    // =========================================================================

    [Fact]
    public void Bug03_MirrorClonerPhantom_DisposedInCombatDespawnSim_AndNeverPersistsOnBoard()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, day: 3, hour: 3, seed: 17301, customRules: rules);
        run.ActiveHextechIds.Add("hex_p_mirror_cloner");

        string smallItemId = FindAnySmallVanillaItemId();
        var realItem = AddOwnedItem(run, smallItemId, CardTier.Silver, EInventorySection.Hand, slot: 0);
        int ownedCountBefore = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
        Assert.Equal(1, ownedCountBefore);

        string pveEncId = FindAnyPveCombatEncounterId();
        var pveCard = InjectChoiceEncounter(run, pveEncId, ECardType.CombatEncounter);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pveCard.InstanceId) });
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.CombatSpawnSim);
        Assert.NotNull(outcome.CombatDespawnSim);

        // CombatSpawnSim 应为玩家在战时生成 1 张 hex_phantom_* 幻影卡
        var phantomSpawn = outcome.CombatSpawnSim!.Events
            .OfType<GameSimEventCardSpawned>()
            .FirstOrDefault(e => e.CombatantId == ECombatantId.Player
                && e.InstanceId.StartsWith("hex_phantom_", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(phantomSpawn);

        // CombatDespawnSim 必须显式销毁该幻影卡
        Assert.Contains(
            outcome.CombatDespawnSim!.Events.OfType<GameSimEventCardDisposed>(),
            d => string.Equals(d.InstanceId, phantomSpawn!.InstanceId, StringComparison.Ordinal));

        // 战后 _run.Cards 与 HandGrid/StashGrid 中绝不允许残留任何 hex_phantom_* 或 IsCombatTemporary 卡
        Assert.DoesNotContain(run.Cards.Values, c =>
            c.InstanceId.StartsWith("hex_phantom_", StringComparison.OrdinalIgnoreCase)
            || c.CoreCard?.IsCombatTemporary == true);
        Assert.DoesNotContain(run.HandGrid.Cards, c =>
            c.IsCombatTemporary || c.InstanceId.StartsWith("hex_phantom_", StringComparison.OrdinalIgnoreCase));
        Assert.True(run.Cards.ContainsKey(realItem.InstanceId));
    }

    // =========================================================================
    // 2. Bug-02（BUG-MVH8 无尽镜中之我倍率暴走）：无尽高天 + 3 腰带绝不叠乘暴走
    // =========================================================================

    [Fact]
    public void Bug02_EndlessMirrorBoss_WithBelts_NeverStacksEndlessPveOrBeltAuraMultiplier()
    {
        // 加载含 DayStartPlayerMirror 终局镜像 Boss 的隔离内存叠加模板
        const string mirrorEncId = "a1730002-0001-4000-8000-000000000001";
        string mirrorEncJson = $$"""
        {
          "Id": "{{mirrorEncId}}",
          "InternalName": "Wave173MirrorBoss",
          "Type": "CombatEncounter",
          "Size": "Medium",
          "StartingTier": "Legendary",
          "Heroes": ["Common"],
          "SpawningEligibility": "GuidOnly",
          "ModBossType": "DayStartPlayerMirror",
          "ModBossHpMultiplier": 1.25,
          "Localization": { "Title": { "Text": "终局镜像·镜中之我" } }
        }
        """;
        var overlay = Fx.CreateMemoryOverlay(customCards: new[] { (mirrorEncId, mirrorEncJson) });
        var mirrorTpl = overlay.Repo.GetCard(mirrorEncId)!;
        // ModBossType / ModBossHpMultiplier 在 CardTemplate 上标注 [JsonIgnore]，真实局内由 ModRegistry 赋值；测试隔离副本显式对齐
        mirrorTpl.ModBossType = "DayStartPlayerMirror";
        mirrorTpl.ModBossHpMultiplier = 1.25;
        Assert.True(PlayerStateFactory.IsDayStartPlayerMirrorEncounter(mirrorTpl));

        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MultiEnchant,
            IsEndless = true,
            EndlessMaxDay = 50,
        };
        var run = new RunState
        {
            RunId = "wave173_mirror_d27",
            GameModeId = overlay.Pool.DefaultGameModeId,
            Hero = EHero.Pygmalien,
            Day = 27,
            Hour = 5,
            RngSeed = 17302,
            MasterSeed = 17302,
            UnlockedSlots = 0x3FF,
            CustomRules = rules.CloneNormalized(),
        };
        run.HandGrid.UnlockedMask = 0x3FF;
        run.StashGrid.UnlockedMask = 0x3FF;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 8000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 8000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 100);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 20);

        var engine = new RunEngine(run, overlay.Pool, overlay.Monsters, overlay.LevelUps, overlay.Mode, overlay.Repo, Fx.Ghosts, Fx.ArchetypeIndex);
        run.StartSelectionDone = true;
        run.State = ERunState.Choice;

        // 放 3 件闪亮腰带（Belt 提供高额最大生命光环）+ 1 把武器，真实还原 BUG-MVH8，验证镜像克隆与战斗修正绝不叠乘无尽 PvE 倍率与腰带光环
        AddOwnedItemWithRepo(run, overlay.Repo, overlay.Pool, BeltId, CardTier.Diamond, EInventorySection.Hand, slot: 0, enchantment: "Shiny");
        AddOwnedItemWithRepo(run, overlay.Repo, overlay.Pool, BeltId, CardTier.Diamond, EInventorySection.Hand, slot: 2, enchantment: "Shiny");
        AddOwnedItemWithRepo(run, overlay.Repo, overlay.Pool, BeltId, CardTier.Diamond, EInventorySection.Hand, slot: 4, enchantment: "Shiny");
        AddOwnedItemWithRepo(run, overlay.Repo, overlay.Pool, CutlassId, CardTier.Diamond, EInventorySection.Hand, slot: 6);

        // 触发局外光环求值，让玩家拥有真实腰带增幅后的血量
        var p1Check = PlayerStateFactory.CreateFromRun(run, applyLayeredPlayerState: true);
        foreach (var entry in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.CoreCard != null))
            p1Check.Hand.TryPlaceOrShift(entry.CoreCard!, entry.CoreCard!.StartSlot);
        AuraEngine.RecalculateAuras(p1Check, null, RuleScope.OutOfCombat, 27, 5, overlay.Repo);
        int playerEffectiveHp = p1Check.HealthMax;
        Assert.True(playerEffectiveHp >= 8000);

        var mirCard = InjectChoiceEncounterWithPool(run, overlay.Pool, overlay.Repo, mirrorEncId, ECardType.CombatEncounter);
        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(mirCard.InstanceId) });
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.CombatSpawnSim);

        int bossHp = outcome.CombatSpawnSim!.Opponent!.Attributes[EPlayerAttributeType.HealthMax];
        double ratio = (double)bossHp / Math.Max(1, playerEffectiveHp);
        // 期望精准贴近 1.25x（容差 1.15x~1.35x）；若叠加无尽 Day 27 PvE 倍率或腰带二次烘焙会飙至 10x~33x 甚至 999,999
        Assert.InRange(ratio, 1.15, 1.35);
        Assert.True(bossHp < 500_000, $"无尽 Day 27 镜中之我血量异常暴走：{bossHp} (playerEffectiveHp={playerEffectiveHp}, ratio={ratio:F2}x)");
    }

    private static RunState.CardEntry AddOwnedItemWithRepo(
        RunState run,
        GameDataRepository repo,
        CardPool pool,
        string templateId,
        CardTier tier,
        EInventorySection section,
        int slot,
        string? enchantment = null)
    {
        var coreTpl = repo.GetCard(templateId)!;
        string instId = $"itm_{Guid.NewGuid():N}"[..16];
        var core = new CardInstance(coreTpl, tier, enchantment, instId);
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        grid.UnlockedMask = 0x3FF;
        Assert.True(grid.TryPlaceOrShift(core, slot) || grid.TryAddAuto(core));
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(coreTpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(core.EffectiveSize.ToString()),
            Tier = ShopEngine.ParseTier(core.Tier.ToString()),
            Enchantment = Enum.TryParse<EEnchantmentType>(core.Enchantment, true, out var pe) ? pe : null,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)Math.Clamp(core.StartSlot, 0, 9),
        };
        entry.BindAlignedCoreCard(core);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry);
        RunState.PopulateMetaFromTemplate(entry, pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounterWithPool(
        RunState run,
        CardPool pool,
        GameDataRepository repo,
        string encId,
        ECardType type)
    {
        string instId = $"enc_{Guid.NewGuid():N}"[..16];
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(encId),
            Type = type,
            Size = ECardSize.Medium,
            Tier = ETier.Legendary,
            Owner = null,
            IsFreeCandidate = true,
        };
        RunState.PopulateMetaFromTemplate(entry, pool.Get(encId), repo.GetCard(encId));
        run.Cards[instId] = entry;
        run.SelectionSet.Add(instId);
        return entry;
    }

    // =========================================================================
    // 3. Bug-04（hex_s_full_refund 全额退货）：选后立刻刷新卡面卖价 + 卖出 100% 退金
    // =========================================================================

    [Fact]
    public void Bug04_FullRefundHextech_UpdatesOwnedItemSellPriceImmediately_AndPaysFullBuyPriceOnSell()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, day: 1, hour: 1, gold: 20, seed: 17304, customRules: rules);

        var cutlass = AddOwnedItem(run, CutlassId, CardTier.Silver, EInventorySection.Hand, slot: 0);
        int buyPrice = RunState.ComputeCardBuyPrice(cutlass, cutlass.CoreCard, Fx.Repo.GameMode.StandardPrices);
        int normalSell = cutlass.Attributes[ECardAttributeType.SellPrice];
        Assert.True(buyPrice > normalSell, $"预期买价({buyPrice}) > 普通卖价({normalSell})");

        // 构造原生海克斯候选卡 hex_s_full_refund 并通过真实 SelectSkillCommand 拾取
        var aug = HextechAugmentCatalog.All.Single(a => string.Equals(a.Id, "hex_s_full_refund", StringComparison.OrdinalIgnoreCase));
        var virtualTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(aug.Id)!;
        string hexInstId = "skl_hex_full_refund_test";
        var hexCore = new CardInstance(virtualTpl, CardTier.Silver, null, hexInstId);
        var hexEntry = new RunState.CardEntry
        {
            InstanceId = hexInstId,
            TemplateId = StandaloneCardIdentity.ResolveWireGuid(aug.VisualBindingId),
            CustomCardId = aug.VisualBindingId,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
            Owner = null,
            IsFreeCandidate = true,
            CoreCard = hexCore,
        };
        run.State = ERunState.Encounter;
        run.IsInHextechSelection = true;
        run.HextechOfferIds.Clear();
        run.HextechOfferIds.Add(aug.Id);
        run.SelectionRules = new BazaarGameShared.Domain.Runs.TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = true };
        run.Cards[hexInstId] = hexEntry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(hexInstId);

        var pickOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(hexInstId) });
        Assert.Null(pickOut.Error);
        Assert.Contains("hex_s_full_refund", run.ActiveHextechIds, StringComparer.OrdinalIgnoreCase);

        // 拾取后已有物品卡面 SellPrice 应立刻同步为全额买价
        Assert.Equal(buyPrice, cutlass.Attributes[ECardAttributeType.SellPrice]);

        // 真正卖出该物品，金币精确入账 100% 买价
        int goldBeforeSell = run.PlayerAttributes[EPlayerAttributeType.Gold];
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(cutlass.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(goldBeforeSell + buyPrice, run.PlayerAttributes[EPlayerAttributeType.Gold]);
    }

    // =========================================================================
    // 4. Bug-08（强化物品 20g 附魔事件多附魔零覆盖端到端回归 + W8b 零补救）
    // =========================================================================

    [Theory]
    [InlineData(EnchantFormStepId, CutlassId, "Fiery")]             // 20g 提升武器附魔（Form）
    [InlineData(EnchantBotulStepId, RainbowPotionId, "Heavy")]      // 20g 提升剧毒物品附魔（Botul）
    [InlineData(EnchantFlambeStepId, RainbowPotionId, "Heavy")]     // 20g 提升火焰物品附魔（Flambe）
    [InlineData(EnchantLaunchTowerStepId, AirplaneGlueId, "Fiery")] // 20g 提升飞行物品附魔（Launch Tower）
    public void Bug08_EnhanceEnchantSteps_InMultiEnchantMode_PreserveExistingEnchantments_AndZeroW8bFallback(
        string stepTemplateId,
        string itemTemplateId,
        string initialEnchant)
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant };
        var (run, engine) = CreateStartedRun(EHero.Mak, day: 6, hour: 2, gold: 100, seed: 17308, customRules: rules);

        var targetItem = AddOwnedItem(run, itemTemplateId, CardTier.Gold, EInventorySection.Hand, slot: 0, enchantment: initialEnchant);
        Assert.Equal(initialEnchant, targetItem.CoreCard!.Enchantment);
        Assert.Single(targetItem.CoreCard.GetAllEnchantments());

        // 将目标强化附魔步骤注入当前 Encounter 货架并通过 RunEngine.Handle 完整执行
        var stepTpl = Fx.Repo.GetCard(stepTemplateId);
        Assert.NotNull(stepTpl);
        string stepInstId = $"stp_{Guid.NewGuid():N}"[..16];
        var stepEntry = new RunState.CardEntry
        {
            InstanceId = stepInstId,
            TemplateId = Guid.Parse(stepTemplateId),
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = null,
            IsFreeCandidate = false,
        };
        RunState.PopulateMetaFromTemplate(stepEntry, Fx.Pool.Get(stepTemplateId), stepTpl);
        int stepPrice = (int)Math.Round(stepTpl!.Attributes?.GetValueOrDefault("BuyPrice", 20) ?? 20);
        stepEntry.Attributes[ECardAttributeType.BuyPrice] = stepPrice;

        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "a72c9135-0869-4243-a689-cde06ad97dd0";
        run.SelectionRules = new BazaarGameShared.Domain.Runs.TSelectionContextRules { CanSelectMultiple = false, SelectionIsFree = false, CanExit = true };
        run.Cards[stepInstId] = stepEntry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(stepInstId);

        int revBefore = run.VisualBindingsRevision;
        int w8bBefore = run.WireW8bFallbackCount;

        var outcome = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(stepInstId) });
        Assert.Null(outcome.Error);

        var allEnchs = targetItem.CoreCard!.GetAllEnchantments();
        Assert.True(allEnchs.Count >= 2, $"多附魔模式下 {stepTpl.InternalName} 不应覆盖原有 {initialEnchant}，实际附魔：[{string.Join(",", allEnchs)}]");
        Assert.Contains(initialEnchant, allEnchs, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(targetItem.CachedExtraEnchantments);
        Assert.Contains(initialEnchant, targetItem.CachedExtraEnchantments!, StringComparer.OrdinalIgnoreCase);
        Assert.True(run.VisualBindingsRevision > revBefore, "新增副附魔后 VisualBindingsRevision 必须内在递增");
        Assert.Equal(w8bBefore, run.WireW8bFallbackCount);
    }

    // =========================================================================
    // 5. Bug-12（BUG-D5MK）：回收桶多跳链式变形 + 敌方变形战后零泄漏
    // =========================================================================

    [Fact]
    public void Bug12_CombatChainedTransforms_FoldToRootAndLeaveZeroUnreclaimedRuntimeCards()
    {
        var (run, engine) = CreateStartedRun(EHero.Mak, day: 6, hour: 3, seed: 17312);
        AddOwnedItem(run, RecyclingBinId, CardTier.Gold, EInventorySection.Hand, slot: 8);
        var p0 = AddOwnedItem(run, RainbowPotionId, CardTier.Bronze, EInventorySection.Hand, slot: 3);
        AddOwnedItem(run, BottledLightningId, CardTier.Bronze, EInventorySection.Hand, slot: 4);
        AddOwnedItem(run, RegenPotionId, CardTier.Bronze, EInventorySection.Hand, slot: 5);
        AddOwnedItem(run, BrokenBottleId, CardTier.Bronze, EInventorySection.Hand, slot: 6);

        // A. 直接验证多跳链式 TemporaryTransforms (p0 -> p1 -> p2 -> p3) + 敌方变形 (opp0 -> o1 -> o2) 全链折叠与清场
        var despawnEvents = new List<IGameSimEvent>();
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        var records = new List<CombatTemporaryTransformRecord>
        {
            new()
            {
                OwnerPlayerId = "player",
                OriginalCardInstanceId = p0.InstanceId,
                OriginalTemplateId = RainbowPotionId,
                OriginalCardType = "Item",
                OriginalSection = "Hand",
                OriginalSlot = 3,
                TransformedInstanceIds = new List<string> { "tr_hop1_p1" },
            },
            new()
            {
                OwnerPlayerId = "player",
                OriginalCardInstanceId = "tr_hop1_p1",
                OriginalTemplateId = BottledLightningId,
                OriginalCardType = "Item",
                OriginalSection = "Hand",
                OriginalSlot = 3,
                TransformedInstanceIds = new List<string> { "tr_hop2_p2" },
            },
            new()
            {
                OwnerPlayerId = "player",
                OriginalCardInstanceId = "tr_hop2_p2",
                OriginalTemplateId = RegenPotionId,
                OriginalCardType = "Item",
                OriginalSection = "Hand",
                OriginalSlot = 3,
                TransformedInstanceIds = new List<string> { "tr_hop3_p3" },
            },
            new()
            {
                OwnerPlayerId = "opponent",
                OriginalCardInstanceId = "opp_0_0_aaa",
                OriginalTemplateId = RainbowPotionId,
                OriginalCardType = "Item",
                OriginalSection = "Hand",
                OriginalSlot = 0,
                TransformedInstanceIds = new List<string> { "opp_tr_o1", "opp_tr_o2" },
            },
        };

        engine.ApplyPostCombatTemporaryTransformReverts(records, despawnEvents, dirty);

        var revertEv = Assert.Single(despawnEvents.OfType<GameSimEventCardTransformReverted>());
        Assert.Equal(p0.InstanceId, revertEv.OriginalCard.InstanceId);
        Assert.Contains("tr_hop1_p1", revertEv.TransformedCardInstanceIds);
        Assert.Contains("tr_hop2_p2", revertEv.TransformedCardInstanceIds);
        Assert.Contains("tr_hop3_p3", revertEv.TransformedCardInstanceIds);

        var disposedIds = despawnEvents.OfType<GameSimEventCardDisposed>().Select(d => d.InstanceId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("opp_tr_o1", disposedIds);
        Assert.Contains("opp_tr_o2", disposedIds);

        // B. 端到端真实 PvE 战斗（含回收桶）：验证 CombatSim 中所有 CombatSimEventCardTransformed 产物 100% 在 CombatDespawnSim 中被回收
        string pveEncId = FindAnyPveCombatEncounterId();
        var pveCard = InjectChoiceEncounter(run, pveEncId, ECardType.CombatEncounter);
        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pveCard.InstanceId) });
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Combat);
        Assert.NotNull(outcome.CombatDespawnSim);

        var reclaimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ev in outcome.CombatDespawnSim!.Events)
        {
            if (ev is GameSimEventCardDisposed d) reclaimed.Add(d.InstanceId);
            else if (ev is GameSimEventCardTransformReverted r && r.TransformedCardInstanceIds != null)
            {
                foreach (var tid in r.TransformedCardInstanceIds)
                    reclaimed.Add(tid);
            }
        }

        foreach (var frame in outcome.Combat!.Frames)
        {
            foreach (var tf in frame.Events.OfType<CombatSimEventCardTransformed>())
            {
                foreach (var prod in tf.TransformedCards)
                {
                    Assert.True(
                        run.Cards.ContainsKey(prod.InstanceId) || reclaimed.Contains(prod.InstanceId),
                        $"战中变形产物 {prod.InstanceId} 未在 CombatDespawnSim 被回收，将泄漏进客户端 Data.Entities 引发货架叠卡！");
                }
            }
        }
    }

    // =========================================================================
    // 6. Bug-07（回复口器同帧多附魔被动去重）：4 轮减速计 UseCount == 4 而非 8
    // =========================================================================

    [Fact]
    public void Bug07_PassiveNoCooldownItem_MultiEnchantSameFrame_CountsSingleUsePerWave()
    {
        // 使用原版 Proboscis（无冷却纯被动物品 + Restorative 附魔）
        var tpl = Fx.Repo.GetCard(ProboscisId)!;
        var core = new CardInstance(tpl, CardTier.Gold, "Restorative", "itm_proboscis_test");
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = ETier.Gold,
            Enchantment = EEnchantmentType.Restorative,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = core,
        };

        var result = new CombatResult
        {
            WinnerPlayerId = "player",
            Player1RemainingHp = 500,
            Player2RemainingHp = 0,
            DurationMs = 4100,
            Timeline =
            {
                new CombatTickState { TimeMs = 0, P1Hp = 500, P1MaxHp = 500, P2Hp = 500, P2MaxHp = 500 },
                new CombatTickState { TimeMs = 4100, P1Hp = 500, P1MaxHp = 500, P2Hp = 0, P2MaxHp = 500 },
            },
        };

        // 模拟 4 波减速（1000/2000/3000/4000ms），每波基础能力 "0"（伤）与恢复附魔 "e1"（奶）带不同 ExecutionContextId 并发执行
        for (int wave = 1; wave <= 4; wave++)
        {
            int t = wave * 1000;
            result.Events.Add(new CombatEvent
            {
                TimeMs = t,
                Type = CombatEventType.DamageApplied,
                SourcePlayerId = "player",
                TargetPlayerId = "opponent",
                SourceCardInstanceId = core.InstanceId,
                Value = 50,
                AbilityId = "0",
                ExecutionContextId = $"ctx_base_{wave}",
            });
            result.Events.Add(new CombatEvent
            {
                TimeMs = t,
                Type = CombatEventType.HealApplied,
                SourcePlayerId = "player",
                TargetPlayerId = "player",
                SourceCardInstanceId = core.InstanceId,
                Value = 50,
                AbilityId = "e1",
                ExecutionContextId = $"ctx_ench_{wave}",
            });
        }

        var sim = CombatSimConverter.ToCombatSim(
            result,
            Fx.Repo,
            new Dictionary<string, CardInstance> { [core.InstanceId] = core },
            new Dictionary<string, CardInstance>(),
            new List<RunState.CardEntry> { entry },
            new List<RunState.CardEntry>());

        Assert.Equal(4, GetStatValue(sim, core.InstanceId, ECardStats.UseCount));
    }

    // =========================================================================
    // 7. BUG-783J（全员迷你 ForceSmall）：EncounterStepEngine / RegisterSpawnedCoreCard 补齐缩格
    // =========================================================================

    [Fact]
    public void Bug783J_AllMiniForceSmall_SpawnedMediumChampionshipBelt_ShrunkToSmallTiny()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.AllMini,
            AllMiniSizePolicy = EAllMiniSizePolicy.ForceSmall,
        };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, day: 6, hour: 2, seed: 17383, customRules: rules);
        engine.EnsureMetadataOverridesInitialized();
        Assert.NotNull(run.MetadataOverrides);

        // 模拟 EncounterStepEngine 重建 CoreCard（EnsureSyncedCoreCard）与新生成物品路径
        var beltTpl = Fx.Repo.GetCard(ChampionshipBeltId);
        Assert.NotNull(beltTpl);
        var unshrunkCore = new CardInstance(beltTpl!, CardTier.Legendary, "Obsidian", "itm_belt_raw");
        Assert.Equal(CardSize.Medium, unshrunkCore.EffectiveSize);

        // 通过 RunMetadataOverrides / EncounterStepEngine 同步入局：应强制缩为 1 格 Small + Tiny=1
        run.MetadataOverrides!.ApplyToCard(unshrunkCore);
        Assert.Equal(CardSize.Small, unshrunkCore.EffectiveSize);
        Assert.True(unshrunkCore.IsTiny);
        Assert.Equal(1, unshrunkCore.SlotWidth);

        // 同时验证 EncounterStepEngine.BuildSyncedPlayerState 重建无 CoreCard 实体时也强制应用 MetadataOverrides
        var beltEntryNoCore = new RunState.CardEntry
        {
            InstanceId = "itm_belt_nocore",
            TemplateId = Guid.Parse(ChampionshipBeltId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Legendary,
            Enchantment = EEnchantmentType.Obsidian,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_1,
            CoreCard = null,
        };
        run.Cards[beltEntryNoCore.InstanceId] = beltEntryNoCore;
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, rules, Fx.ArchetypeIndex);
        var stepEngine = new EncounterStepEngine(run, Fx.Pool, Fx.Repo, shop);

        // 用一个不改变盘面的只读查询/步骤验证重建后已自动缩格
        string stepId = "749fcc70-6a37-4fb9-a7de-312764ade5ea"; // Expand (Aurora Dome) 合法步触发 BuildSyncedPlayerState
        var stepTpl = Fx.Repo.GetCard(stepId);
        Assert.NotNull(stepTpl);
        var stepEntry = new RunState.CardEntry
        {
            InstanceId = "stp_allmini_check",
            TemplateId = Guid.Parse(stepId),
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
        };
        run.Cards[stepEntry.InstanceId] = stepEntry;
        run.SelectionSet.Add(stepEntry.InstanceId);
        stepEngine.ExecuteStep(stepEntry);

        Assert.NotNull(beltEntryNoCore.CoreCard);
        Assert.Equal(ECardSize.Small, beltEntryNoCore.Size);
        Assert.True(beltEntryNoCore.CoreCard!.IsTiny);
        Assert.Equal(1, beltEntryNoCore.CoreCard.SlotWidth);
    }

    // =========================================================================
    // 8. 任务 7（10 天后 Day 11+ 全部 3 张门票事件一票进一次，次日可进、双票仅扣 1、新票可再进含无尽高天）
    // =========================================================================

    [Theory]
    [InlineData(CardPool.CrashSiteExpeditionTicketId, CardPool.CrashSiteExpeditionRoomId, 11u)]
    [InlineData(CardPool.JungleExpeditionTicketId, CardPool.JungleExpeditionRoomId, 13u)]
    [InlineData(CardPool.TinyWorldExpeditionTicketId, CardPool.TinyWorldExpeditionRoomId, 15u)]
    public void Task7_AllThreeExpeditionTickets_NextDayOffer_StrictlyConsumeOne_AndReenterWithNewTicket(
        string ticketId,
        string roomId,
        uint firstDay)
    {
        var rules = new CustomRunRuleSet { IsEndless = firstDay >= 11, EndlessMaxDay = 30 };
        var (run, engine) = CreateStartedRun(EHero.Vanessa, day: firstDay, hour: 1, seed: 17370 + (int)firstDay, customRules: rules);

        // 放入 2 张同种门票（验证：进入 1 次严格只扣 1 张，绝不同时毁 2 张，也绝不 0 扣！）
        var t1 = AddOwnedItem(run, ticketId, CardTier.Bronze, EInventorySection.Hand, slot: 0);
        var t2 = AddOwnedItem(run, ticketId, CardTier.Bronze, EInventorySection.Stash, slot: 0);

        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo, rules, Fx.ArchetypeIndex);
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);

        var expChoice = run.SelectionSet
            .Select(id => run.Cards[id])
            .Single(c => string.Equals(c.TemplateId.ToString(), roomId, StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("exp_", expChoice.InstanceId, StringComparison.Ordinal);

        // 1. 第 1 次进房：成功，且严格仅消耗 1 张门票（剩余 1 张！）
        var enter1 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(expChoice.InstanceId) });
        Assert.Null(enter1.Error);
        Assert.Equal(roomId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);

        int remainingAfterFirst = EncounterStepEngine.FindHeldExpeditionTickets(run)
            .Count(t => string.Equals(t.TicketTemplateId, ticketId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, remainingAfterFirst);
        // 绝不永久锁死 VisitedSingleSpawnEncounterIds
        Assert.DoesNotContain(roomId, run.VisitedSingleSpawnEncounterIds);
        Assert.Contains(roomId, run.VisitedDayEncounterIds);

        // 2. 同日不可再刷出该远征房入口
        run.State = ERunState.Choice;
        run.ActiveExpeditionId = null;
        run.ActiveReplacementSetId = null;
        run.CurrentEncounterId = null;
        run.SelectionSet.Clear();
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.DoesNotContain(run.SelectionSet, id => string.Equals(run.Cards[id].TemplateId.ToString(), roomId, StringComparison.OrdinalIgnoreCase));

        // 3. 进入下一天 Hour 1（仍持有第 2 张门票）：必须再次开放该远征房入口，点击后消耗第 2 张门票（剩余 0 张）
        run.Day = firstDay + 1;
        run.Hour = 1;
        run.VisitedDayEncounterIds.Clear();
        run.ClearOfferedDayEncounters();
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);

        var expChoiceDay2 = run.SelectionSet
            .Select(id => run.Cards[id])
            .Single(c => string.Equals(c.TemplateId.ToString(), roomId, StringComparison.OrdinalIgnoreCase));
        var enter2 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(expChoiceDay2.InstanceId) });
        Assert.Null(enter2.Error);
        Assert.Equal(roomId, run.CurrentEncounterId, StringComparer.OrdinalIgnoreCase);

        int remainingAfterSecond = EncounterStepEngine.FindHeldExpeditionTickets(run)
            .Count(t => string.Equals(t.TicketTemplateId, ticketId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, remainingAfterSecond);

        // 4. 再过一天（0 张门票）：绝不开放入口，且直接尝试带 exp_ 入口进入必被拒绝
        run.Day = firstDay + 2;
        run.Hour = 1;
        run.State = ERunState.Choice;
        run.ActiveExpeditionId = null;
        run.ActiveReplacementSetId = null;
        run.CurrentEncounterId = null;
        run.VisitedDayEncounterIds.Clear();
        run.ClearOfferedDayEncounters();
        shop.DealHourEncounters(null, run.VisitedDayEncounterIds);
        Assert.DoesNotContain(run.SelectionSet, id => string.Equals(run.Cards[id].TemplateId.ToString(), roomId, StringComparison.OrdinalIgnoreCase));

        var forgedExp = InjectChoiceEncounter(run, roomId, ECardType.EventEncounter, prefix: "exp");
        var forgedOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(forgedExp.InstanceId) });
        Assert.NotNull(forgedOut.Error);
    }

    // =========================================================================
    // 9. Bug-10（云存档 upload-commit 服务端字段兼容与归属防线）
    // =========================================================================

    [Fact]
    public async Task Bug10_CloudSaveUploadCommit_AcceptsPrimaryAndLegacyTokenAliases_WithStrictOwnershipCheck()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wave173_cloudsave_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        var cfg = OssConfig.CreateNormalized(
            bucket: "wave173-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_WAVE173",
            accessKeySecret: "WAVE173_SECRET_KEY",
            transferMaxBytes: 16L * 1024 * 1024);

        WebApplication? app = null;
        HttpClient? http = null;
        Persistence? db = null;
        try
        {
            db = new Persistence(Path.Combine(tempDir, "accounts.db"));
            var accounts = new AccountStore(db);

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(accounts);
            app = builder.Build();
            OssDistributionEndpoints.Map(app, tempDir, cfg);
            await app.StartAsync();

            string baseUrl = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };

            var loginA = accounts.LoginByNameWithSecret("Wave173UserA", "PassA_123456", clientKind: "launcher");
            var loginB = accounts.LoginByNameWithSecret("Wave173UserB", "PassB_123456", clientKind: "launcher");
            Assert.True(loginA.Ok && loginB.Ok);
            string tokenA = loginA.Tokens!.AccessToken;
            string tokenB = loginB.Tokens!.AccessToken;

            async Task<string> InitUploadAsync(string bearer, int expectedRev)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/oss/cloud-save/upload-init");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
                req.Content = JsonContent.Create(new
                {
                    sizeBytes = 4096L,
                    sha256Hex = sha,
                    expectedBaseRevision = expectedRev,
                    forceOverwrite = false,
                    deviceLabel = "PC-Test",
                    sourcePlatform = "pc",
                });
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                return doc.RootElement.GetProperty("uploadToken").GetString()!;
            }

            async Task<HttpResponseMessage> CommitAsync(string bearer, object body)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/oss/cloud-save/upload-commit");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
                req.Content = JsonContent.Create(body);
                return await http.SendAsync(req);
            }

            // 1. 标准主字段 uploadToken 成功提交且返回非空 ISO UTC savedAtUtc
            string t1 = await InitUploadAsync(tokenA, 0);
            using (var r1 = await CommitAsync(tokenA, new { uploadToken = t1 }))
            {
                Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
                using var doc = JsonDocument.Parse(await r1.Content.ReadAsStringAsync());
                Assert.Equal(1, doc.RootElement.GetProperty("latest").GetProperty("revision").GetInt32());
                string savedAt = doc.RootElement.GetProperty("latest").GetProperty("savedAtUtc").GetString()!;
                Assert.True(DateTimeOffset.TryParse(savedAt, out var parsed) && parsed.Year >= 2025);
            }

            // 2. 兼容旧版 PC 端 uploadId / draftId 别名，且严格禁止跨账号盗用
            string t2 = await InitUploadAsync(tokenA, 1);
            using (var hijack = await CommitAsync(tokenB, new { uploadId = t2 }))
            {
                Assert.Equal(HttpStatusCode.NotFound, hijack.StatusCode);
            }
            using (var r2 = await CommitAsync(tokenA, new { uploadId = t2 }))
            {
                Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.Equal(2, doc.RootElement.GetProperty("latest").GetProperty("revision").GetInt32());
            }

            string t3 = await InitUploadAsync(tokenA, 2);
            using (var r3 = await CommitAsync(tokenA, new { draftId = t3 }))
            {
                Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
                using var doc = JsonDocument.Parse(await r3.Content.ReadAsStringAsync());
                Assert.Equal(3, doc.RootElement.GetProperty("latest").GetProperty("revision").GetInt32());
            }

            // 3. 空凭证仍严格返回 400 INVALID_UPLOAD_TOKEN
            using (var bad = await CommitAsync(tokenA, new { }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                using var doc = JsonDocument.Parse(await bad.Content.ReadAsStringAsync());
                Assert.Equal("INVALID_UPLOAD_TOKEN", doc.RootElement.GetProperty("code").GetString());
            }
        }
        finally
        {
            http?.Dispose();
            if (app != null)
            {
                try { await app.StopAsync(); } catch { }
                try { await app.DisposeAsync(); } catch { }
            }
            db?.Dispose();
            SqliteConnection.ClearAllPools();
            OssDistributionEndpoints.ClearStateForTesting();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 10. 任务 9（彻底删除二次元皮肤 vanessa-anime-skin）
    // =========================================================================

    [Fact]
    public void Task9_VanessaAnimeSkin_CompletelyRemovedFromMainRepoAndDeployWhitelist()
    {
        Assert.False(Directory.Exists(Path.Combine(Fx.MainRepoRoot, "mods", "vanessa-anime-skin")));
        string deployPy = File.ReadAllText(Path.Combine(
            Fx.MainRepoRoot, ".agents", "skills", "bazaar-release-pipeline", "scripts", "deploy_remote.py"));
        Assert.DoesNotContain("vanessa-anime-skin", deployPy, StringComparison.OrdinalIgnoreCase);
    }
}
