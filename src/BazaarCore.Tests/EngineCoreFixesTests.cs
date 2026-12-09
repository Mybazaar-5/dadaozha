using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 核心战斗与属性引擎专项回归测试：
/// - 问题 #1：海克斯强化（暴击奇点/精准打击/锋锐打磨/玻璃利刃/钢铁护壳/双生回响）、突变词条（暴击过载等）以及战中动态玩家/卡牌增益属性
///   （CritChance、*Crit 爆伤、Damage/Burn/Poison/Shield/Regen/Heal 倍率、Multicast、Lifesteal 等）全链路快照与 CombatSimConverter 协议同步及战末无损复原；
/// - 问题 #6：曲柄杖（Crook, d903dda8-9c30-4325-a727-c885ad972025）及全库同类带条件输出量级光环/行动（Favorite Toy、Beehive Obsidian、Well-Oiled Machine、Diana-Saur）
///   严守既有非光环输出属性守卫，杜绝向非武器/非对应能力物品写入假面板红/黄/绿标。
/// </summary>
public sealed class EngineCoreFixesTests
{
    private const string CrookItemId = "d903dda8-9c30-4325-a727-c885ad972025";
    private const string AtlatlItemId = "b2681448-9dec-47c7-bb4f-58c51830735d";
    private const string HammockItemId = "a4b48bb6-180a-49fd-bb1c-c6beb372b6de";
    private const string RefrigeratorItemId = "d6eda7aa-d4fa-4992-88c7-87b89fe7f5ec";
    private const string FavoriteToySkillId = "fb502edf-88fa-48a4-bd99-5e368a38c9ab";
    private const string BeehiveItemId = "6676145e-d1e2-469a-b111-d5c4edfc0a30";
    private const string WellOiledMachineSkillId = "3c9eefb8-f348-486b-9ec2-a4920f71bee4";
    private const string DianaSaurItemId = "59a494e4-66b2-4412-8934-dcf7d19585bf";
    private const string CutlassItemId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string MonocleItemId = "ec5e8e2a-c35e-4098-bdae-63ea9f3d6fd3";
    private const string WildStrengthSkillId = "fb4a4bf9-581c-4e36-aed7-b77ec7e515bb";
    private const string BoarMarketSkillId = "994de267-673b-4838-9302-1b3b47ab0934";
    private const string BandagesItemId = "09132149-783d-4d5a-900c-31135bffab44";
    private const string FirstAidenItemId = "bfa02e6a-1e0d-4e88-830e-850097026a02";
    private const string PygsGymItemId = "3d185981-0b60-47ce-9ed3-58be5d7b2737";
    private const string WaystonesItemId = "de82424c-91e7-41c1-8ed5-edb7408cfad3";

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static CardInstance MakeSyntheticCard(
        string id,
        string name,
        string size = "Medium",
        string cardType = "Item",
        Dictionary<string, double>? baseAttrs = null,
        List<string>? tags = null,
        List<string>? hiddenTags = null,
        Dictionary<string, AbilityDefinition>? abilities = null,
        Dictionary<string, AuraDefinition>? auras = null,
        Dictionary<string, EnchantmentData>? enchantments = null,
        string? enchantment = null)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = cardType,
            Size = size,
            StartingTier = "Bronze",
            Tags = tags ?? new List<string>(),
            HiddenTags = hiddenTags ?? new List<string>(),
            Attributes = baseAttrs != null
                ? new Dictionary<string, double>(baseAttrs, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = baseAttrs != null
                        ? new Dictionary<string, double>(baseAttrs, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                    AbilityIds = abilities?.Keys.ToList() ?? new List<string>(),
                    AuraIds = auras?.Keys.ToList() ?? new List<string>()
                }
            },
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(StringComparer.OrdinalIgnoreCase),
            Auras = auras ?? new Dictionary<string, AuraDefinition>(StringComparer.OrdinalIgnoreCase),
            Enchantments = enchantments ?? new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase)
        };
        return new CardInstance(tpl, CardTier.Bronze, enchantment, id);
    }

    private static Dictionary<string, AbilityDefinition> MakeSimpleDamageAbility(double damage = 10) => new()
    {
        ["0"] = new AbilityDefinition
        {
            Id = "0",
            ActiveIn = "HandOnly",
            Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
            Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
        }
    };

    private static RunState.CardEntry MakeBoardEntry(CardInstance card, ECombatantId owner, EInventorySection section = EInventorySection.Hand)
    {
        var entry = new RunState.CardEntry
        {
            InstanceId = card.InstanceId,
            TemplateId = Guid.TryParse(card.Template.Id, out var g) ? g : Guid.NewGuid(),
            Type = string.Equals(card.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase) ? ECardType.Skill : ECardType.Item,
            Tier = Enum.TryParse<ETier>(card.Tier.ToString(), ignoreCase: true, out var t) ? t : ETier.Bronze,
            Owner = owner,
            Section = section,
            Socket = card.StartSlot >= 0 ? (EContainerSocketId)card.StartSlot : null,
            CoreCard = card,
        };
        foreach (var attrName in card.EnumeratePresentAttributeKeys())
        {
            if (Enum.TryParse<ECardAttributeType>(attrName, ignoreCase: true, out var attrEnum))
                entry.Attributes[attrEnum] = (int)Math.Round(card.GetAttribute(attrName));
        }
        return entry;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 问题 #6：曲柄杖（Crook）及全库同类带条件输出光环/行动存在性守卫
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Issue6_Crook_OnlyBuffsMediumCardsWithDamageAmount_SkipsNonWeaponMediums_WhileStillCountingAllMediums()
    {
        var repo = Repo;
        var p1 = new PlayerState("p1", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Opp", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);

        // Diamond Crook：Custom_0 = 20；5 件中型物品应提供 +100 DamageAmount
        var crook = new CardInstance(repo.GetCard(CrookItemId)!, CardTier.Diamond, instanceId: "itm_crook");
        var atlatl = new CardInstance(repo.GetCard(AtlatlItemId)!, CardTier.Bronze, instanceId: "itm_atlatl");
        var hammock = new CardInstance(repo.GetCard(HammockItemId)!, CardTier.Bronze, instanceId: "itm_hammock");
        var fridge = new CardInstance(repo.GetCard(RefrigeratorItemId)!, CardTier.Bronze, instanceId: "itm_fridge");
        // 非武器中型卡若通过 Obsidian 附魔获得 DamageAmount，则应合法享受曲柄杖增伤
        var obsidianMedium = MakeSyntheticCard(
            "itm_obsidian_med",
            "Obsidian Medium Tool",
            size: "Medium",
            baseAttrs: new() { ["CooldownMax"] = 4000, ["ShieldApplyAmount"] = 10 },
            enchantments: new()
            {
                ["Obsidian"] = new EnchantmentData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["DamageAmount"] = 12 }
                }
            },
            enchantment: "Obsidian");

        double crookBaseDmg = crook.BaseAttributes["DamageAmount"];
        double atlatlBaseDmg = atlatl.BaseAttributes["DamageAmount"];

        Assert.True(p1.Hand.TryPlaceOrShift(crook, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(atlatl, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(hammock, 4));
        Assert.True(p1.Hand.TryPlaceOrShift(fridge, 6));
        Assert.True(p1.Hand.TryPlaceOrShift(obsidianMedium, 8));

        foreach (var scope in new[] { RuleScope.OutOfCombat, RuleScope.InCombat })
        {
            IReadOnlyList<AuraEngine.AuraEffectTargetsSnapshot>? snaps = null;
            AuraEngine.RecalculateAuras(
                p1,
                scope == RuleScope.InCombat ? p2 : null,
                scope,
                day: 6,
                hour: 2,
                repo: repo,
                selectionCards: null,
                onFlyingTransition: null,
                onAuraSnapshot: s => snaps = s);

            // 5 件中型物品（含 Hammock / Refrigerator）均计入数量：5 * 20 = +100
            Assert.Equal(crookBaseDmg + 100.0, crook.GetAttribute("DamageAmount"), precision: 3);
            Assert.Equal(atlatlBaseDmg + 100.0, atlatl.GetAttribute("DamageAmount"), precision: 3);
            Assert.Equal(12.0 + 100.0, obsidianMedium.GetAttribute("DamageAmount"), precision: 3);

            // 非武器中型物品绝不被凭空写入 DamageAmount（无假红标伤害）
            foreach (var nonWeaponMedium in new[] { hammock, fridge })
            {
                Assert.False(nonWeaponMedium.AuraAdd.ContainsKey("DamageAmount"),
                    $"[{scope}] 非武器中型卡 {nonWeaponMedium.Template.InternalName} 不应获得曲柄杖 AuraAdd[DamageAmount]");
                Assert.False(nonWeaponMedium.HasAnyAttributeKey("DamageAmount"),
                    $"[{scope}] 非武器中型卡 {nonWeaponMedium.Template.InternalName} 不应出现 DamageAmount 键");
                Assert.Equal(0.0, nonWeaponMedium.GetAttribute("DamageAmount"), precision: 3);
            }

            // 光环快照中也不应包含非武器中型卡
            Assert.NotNull(snaps);
            var crookSnap = Assert.Single(snaps!, s => s.SourceCardInstanceId == crook.InstanceId && s.AuraId == "1");
            Assert.Contains(crook.InstanceId, crookSnap.TargetCardInstanceIds);
            Assert.Contains(atlatl.InstanceId, crookSnap.TargetCardInstanceIds);
            Assert.Contains(obsidianMedium.InstanceId, crookSnap.TargetCardInstanceIds);
            Assert.DoesNotContain(hammock.InstanceId, crookSnap.TargetCardInstanceIds);
            Assert.DoesNotContain(fridge.InstanceId, crookSnap.TargetCardInstanceIds);
        }

        // 确认 Crook 自身 Tooltip 渲染（{aura.9}=20, {aura.1}=100）完全正常不受影响
        var ttCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, p1) { SelfCard = crook };
        var passiveLines = TooltipFormatter.FormatTooltips(crook, ttCtx);
        Assert.Contains(passiveLines, line => line.Contains("20") && line.Contains("100"));
    }

    [Fact]
    public void Issue6_TouchAllConditionalOutputAurasAndActions_FavoriteToy_BeehiveObsidian_WellOiledMachine_DianaSaur()
    {
        var repo = Repo;

        // 1. Favorite Toy（fb502edf）：同时对最左 Toy 挂 DamageAmount / HealAmount / ShieldApplyAmount 三条条件光环
        var pToy = new PlayerState("p_toy", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
        var favToy = new CardInstance(repo.GetCard(FavoriteToySkillId)!, CardTier.Gold, instanceId: "skl_favtoy");
        var shieldOnlyToy = MakeSyntheticCard(
            "itm_shield_toy",
            "Shield Toy",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 4000, ["ShieldApplyAmount"] = 15 },
            tags: ["Toy"]);
        pToy.Skills.Add(favToy);
        Assert.True(pToy.Hand.TryPlaceOrShift(shieldOnlyToy, 0));

        AuraEngine.RecalculateAuras(pToy, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);

        Assert.True(shieldOnlyToy.GetAttribute("ShieldApplyAmount") > 15.0, "盾系玩具应获得 Favorite Toy 护盾光环");
        Assert.False(shieldOnlyToy.HasAnyAttributeKey("DamageAmount"), "盾系玩具不应被 Favorite Toy 凭空写入 DamageAmount");
        Assert.False(shieldOnlyToy.HasAnyAttributeKey("HealAmount"), "盾系玩具不应被 Favorite Toy 凭空写入 HealAmount");

        // 2. Beehive Obsidian（6676145e）：Obsidian.e1 为条件 Tag==Drone 的 DamageAmount Multiply
        var pBee = new PlayerState("p_bee", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
        var obsidianBeehive = new CardInstance(repo.GetCard(BeehiveItemId)!, CardTier.Gold, enchantment: "Obsidian", instanceId: "itm_beehive");
        var nonWeaponDrone = MakeSyntheticCard(
            "itm_util_drone",
            "Utility Drone",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 4000, ["ShieldApplyAmount"] = 10 },
            tags: ["Drone"]);
        var weaponDrone = MakeSyntheticCard(
            "itm_wpn_drone",
            "Weapon Drone",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 20 },
            tags: ["Weapon", "Drone"]);
        Assert.True(pBee.Hand.TryPlaceOrShift(obsidianBeehive, 0));
        Assert.True(pBee.Hand.TryPlaceOrShift(nonWeaponDrone, 2));
        Assert.True(pBee.Hand.TryPlaceOrShift(weaponDrone, 3));

        AuraEngine.RecalculateAuras(pBee, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);

        Assert.False(nonWeaponDrone.HasAnyAttributeKey("DamageAmount"), "非武器 Drone 不应被 Beehive Obsidian 写入 AuraMult[DamageAmount]");
        Assert.True(weaponDrone.GetAttribute("DamageAmount") >= 20.0);

        // 3. Well-Oiled Machine（3c9eefb8）Ability 1：条件 Tag==Core 的 TActionCardModifyAttribute(DamageAmount)
        var pCore = new PlayerState("p_core", "Dooley", HeroNames.Dooley, initialHealthMax: 1000, unlockedHandSlots: 10);
        var wellOiledTpl = repo.GetCard(WellOiledMachineSkillId)!;
        var wellOiled = new CardInstance(wellOiledTpl, CardTier.Silver, instanceId: "skl_welloiled");
        var shieldCore = MakeSyntheticCard(
            "itm_armored_core",
            "Armored Core",
            size: "Medium",
            baseAttrs: new() { ["CooldownMax"] = 5000, ["ShieldApplyAmount"] = 20 },
            tags: ["Core"]);
        var weaponCore = MakeSyntheticCard(
            "itm_weapon_core",
            "Weaponized Core",
            size: "Medium",
            baseAttrs: new() { ["CooldownMax"] = 5000, ["DamageAmount"] = 15 },
            tags: ["Core", "Weapon"]);
        Assert.True(pCore.Hand.TryPlaceOrShift(shieldCore, 0));
        Assert.True(pCore.Hand.TryPlaceOrShift(weaponCore, 2));

        var coreCtx = new RuleExecutionContext(repo, RuleScope.InCombat, pCore) { SelfCard = wellOiled };
        AbilityExecutor.ExecuteAction(wellOiledTpl.Abilities["1"].Action!, wellOiled, coreCtx);

        Assert.False(shieldCore.HasAnyAttributeKey("DamageAmount"), "非武器 Core 不应被 Well-Oiled Machine 写入 DamageAmount");
        Assert.True(weaponCore.GetAttribute("DamageAmount") > 15.0, "武器 Core 应正常获得 Well-Oiled Machine 增伤");

        // 4. Diana-Saur（59a494e4）Ability 3：条件 Tag==Dinosaur|Relic 的永久 TActionCardModifyAttribute(DamageAmount)
        var pDino = new PlayerState("p_dino", "Dooley", HeroNames.Dooley, initialHealthMax: 1000, unlockedHandSlots: 10);
        var dianaTpl = repo.GetCard(DianaSaurItemId)!;
        var diana = new CardInstance(dianaTpl, CardTier.Silver, instanceId: "itm_diana");
        var nonWeaponRelic = MakeSyntheticCard(
            "itm_shield_relic",
            "Shield Relic",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 5000, ["ShieldApplyAmount"] = 25 },
            tags: ["Relic"]);
        double dianaBaseDmg = diana.GetAttribute("DamageAmount");
        Assert.True(pDino.Hand.TryPlaceOrShift(diana, 0));
        Assert.True(pDino.Hand.TryPlaceOrShift(nonWeaponRelic, 2));

        var dinoCtx = new RuleExecutionContext(repo, RuleScope.InCombat, pDino) { SelfCard = diana };
        AbilityExecutor.ExecuteAction(dianaTpl.Abilities["3"].Action!, diana, dinoCtx);

        Assert.False(nonWeaponRelic.HasAnyAttributeKey("DamageAmount"), "非武器 Relic 不应被 Diana-Saur 写入永久 DamageAmount");
        Assert.True(diana.GetAttribute("DamageAmount") > dianaBaseDmg, "Diana-Saur 自身（武器恐龙）应正常获得永久增伤");
    }

    // ════════════════════════════════════════════════════════════════════════
    // 问题 #1：海克斯暴击/爆伤与全量战中动态增益属性同步（Snapshot + CombatSimConverter）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Issue1_HextechCritSingularity_SyncsCardAndPlayerCritChanceAndCritDamage_AndCleanlyRevertsPostCombat()
    {
        var repo = Repo;
        var p1 = new PlayerState("player", "Vanessa", HeroNames.Vanessa, initialHealthMax: 3000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "Enemy", HeroNames.Pygmalien, initialHealthMax: 3000, unlockedHandSlots: 10);

        // 主动武器：战前 50% 暴击率 + 20 伤害；预期暴击奇点（+55% 暴击、285% 爆伤即 +85）在战中显示 105% 暴击与 DamageCrit=+85
        var p1Weapon = MakeSyntheticCard(
            "itm_p1_wpn",
            "Crit Blade",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 4000, ["Multicast"] = 1, ["DamageAmount"] = 20, ["CritChance"] = 50 },
            tags: ["Weapon"],
            abilities: MakeSimpleDamageAbility(20));

        // 主动护盾卡（Monocle）：战前 0% 暴击率 + ShieldApplyAmount -> 战中显示 55% 暴击与 ShieldCrit=+85（绝不误写 DamageCrit）
        var p1Monocle = new CardInstance(repo.GetCard(MonocleItemId)!, CardTier.Diamond, instanceId: "itm_p1_monocle");

        // 纯被动无冷却无 CanCrit 道具：绝不被海克斯污染显示 55% 暴击或 *Crit
        var p1Passive = MakeSyntheticCard(
            "itm_p1_passive",
            "Passive Trinket",
            size: "Small",
            baseAttrs: new() { ["BuyPrice"] = 4 });

        // 敌方武器：无海克斯，严格隔离为 0% 暴击且无爆伤加成
        var p2Weapon = MakeSyntheticCard(
            "itm_p2_wpn",
            "Enemy Blade",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 4000, ["Multicast"] = 1, ["DamageAmount"] = 10 },
            tags: ["Weapon"],
            abilities: MakeSimpleDamageAbility(10));

        Assert.True(p1.Hand.TryPlaceOrShift(p1Weapon, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(p1Monocle, 1));
        Assert.True(p1.Hand.TryPlaceOrShift(p1Passive, 2));
        Assert.True(p2.Hand.TryPlaceOrShift(p2Weapon, 0));

        var hexMods = CombatModifiers.FromRulesAndDay(
            rules: null,
            day: 7,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            activeHextechIds: ["hex_p_crit_singularity"]);

        var simResult = CombatSimulator.Simulate(
            repo, p1, p2,
            seed: 1001,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers
            {
                BonusCritChanceP1 = hexMods.BonusCritChanceP1,
                CritPercentMultiplierOverrideP1 = hexMods.CritPercentMultiplierOverrideP1,
                MaxDurationMsOverride = 3_000,
                SandstormEnabled = false
            });

        Assert.NotEmpty(simResult.Timeline);
        var tick0 = simResult.Timeline[0];

        // 1) Snapshot 卡牌层断言
        var wpnSnap = Assert.Single(tick0.Cards, c => c.InstanceId == p1Weapon.InstanceId);
        Assert.Equal(105, wpnSnap.CritChance);
        Assert.True(CombatSnapshotExtras.TryGet(wpnSnap, out var wpnExtras) && wpnExtras != null);
        Assert.Equal(85, wpnExtras!["DamageCrit"]);
        Assert.False(wpnExtras.ContainsKey("ShieldCrit"));

        var monocleSnap = Assert.Single(tick0.Cards, c => c.InstanceId == p1Monocle.InstanceId);
        Assert.Equal(55, monocleSnap.CritChance);
        Assert.True(CombatSnapshotExtras.TryGet(monocleSnap, out var monocleExtras) && monocleExtras != null);
        Assert.Equal(85, monocleExtras!["ShieldCrit"]);
        Assert.False(monocleExtras.ContainsKey("DamageCrit"));

        var passiveSnap = Assert.Single(tick0.Cards, c => c.InstanceId == p1Passive.InstanceId);
        Assert.Equal(0, passiveSnap.CritChance);
        Assert.False(CombatSnapshotExtras.TryGet(passiveSnap, out var pasExtras) && pasExtras != null && pasExtras.ContainsKey("DamageCrit"));

        var p2WpnSnap = Assert.Single(tick0.Cards, c => c.InstanceId == p2Weapon.InstanceId);
        Assert.Equal(0, p2WpnSnap.CritChance);
        Assert.False(CombatSnapshotExtras.TryGet(p2WpnSnap, out var p2Extras) && p2Extras != null && p2Extras.ContainsKey("DamageCrit"));

        // 2) Snapshot 玩家层断言（P1 有 +55 暴击 / +85 爆伤，P2 严格隔离为 0）
        Assert.Equal(55, tick0.P1CritChance);
        Assert.Equal(85, tick0.P1DamageCrit);
        Assert.Equal(85, tick0.P1ShieldCrit);
        Assert.Equal(0, tick0.P2CritChance);
        Assert.Equal(0, tick0.P2DamageCrit);

        // 3) CombatSimConverter 协议层全链路断言（Frame 0 精准同步，末帧干净复原/删键）
        var p1Entries = new List<RunState.CardEntry>
        {
            MakeBoardEntry(p1Weapon, ECombatantId.Player),
            MakeBoardEntry(p1Monocle, ECombatantId.Player),
            MakeBoardEntry(p1Passive, ECombatantId.Player),
        };
        var p2Entries = new List<RunState.CardEntry>
        {
            MakeBoardEntry(p2Weapon, ECombatantId.Opponent),
        };

        var wireSim = CombatSimConverter.ToCombatSim(
            simResult,
            repo,
            new Dictionary<string, CardInstance>
            {
                [p1Weapon.InstanceId] = p1Weapon,
                [p1Monocle.InstanceId] = p1Monocle,
                [p1Passive.InstanceId] = p1Passive,
            },
            new Dictionary<string, CardInstance>
            {
                [p2Weapon.InstanceId] = p2Weapon,
            },
            p1Entries,
            p2Entries);
        Assert.NotEmpty(wireSim.Frames);

        var frame0 = wireSim.Frames[0];
        // Frame 0 玩家属性同步：0 -> 55 暴击率、0 -> 85 爆伤
        Assert.NotNull(frame0.PlayerUpdates);
        Assert.Equal(0, frame0.PlayerUpdates!.Attributes[EPlayerAttributeType.CritChance].PreviousValue);
        Assert.Equal(55, frame0.PlayerUpdates.Attributes[EPlayerAttributeType.CritChance].CurrentValue);
        Assert.Equal(0, frame0.PlayerUpdates.Attributes[EPlayerAttributeType.DamageCrit].PreviousValue);
        Assert.Equal(85, frame0.PlayerUpdates.Attributes[EPlayerAttributeType.DamageCrit].CurrentValue);
        Assert.True(frame0.OpponentUpdates == null || !frame0.OpponentUpdates.Attributes.ContainsKey(EPlayerAttributeType.CritChance));

        // Frame 0 卡牌属性同步：武器 50 -> 105 暴击率、0 -> 85 DamageCrit；单片眼镜 0 -> 55 暴击率、0 -> 85 ShieldCrit
        var wpnId = new InstanceId(p1Weapon.InstanceId);
        Assert.True(frame0.CardUpdates.TryGetValue(wpnId, out var wpnUpd0));
        Assert.Equal(50, wpnUpd0!.Attributes[ECardAttributeType.CritChance].PreviousValue);
        Assert.Equal(105, wpnUpd0.Attributes[ECardAttributeType.CritChance].CurrentValue);
        Assert.Equal(85, wpnUpd0.Attributes[ECardAttributeType.DamageCrit].CurrentValue);

        var monocleId = new InstanceId(p1Monocle.InstanceId);
        Assert.True(frame0.CardUpdates.TryGetValue(monocleId, out var monocleUpd0));
        Assert.Equal(0, monocleUpd0!.Attributes[ECardAttributeType.CritChance].PreviousValue);
        Assert.Equal(55, monocleUpd0.Attributes[ECardAttributeType.CritChance].CurrentValue);
        Assert.Equal(85, monocleUpd0.Attributes[ECardAttributeType.ShieldCrit].CurrentValue);

        // 末帧清理：武器暴击率复原至 50，临时 DamageCrit 发射 Deleted；玩家暴击率/爆伤归零
        var lastFrame = wireSim.Frames[^1];
        Assert.True(lastFrame.CardUpdates.TryGetValue(wpnId, out var wpnUpdLast));
        Assert.Equal(50, wpnUpdLast!.Attributes[ECardAttributeType.CritChance].CurrentValue);
        Assert.Contains(lastFrame.Events, ev => ev is CombatSimEventCardAttributeDeleted d && d.InstanceId == wpnId && d.AttributeType == ECardAttributeType.DamageCrit);
        Assert.Contains(lastFrame.Events, ev => ev is CombatSimEventCardAttributeDeleted d && d.InstanceId == monocleId && d.AttributeType == ECardAttributeType.CritChance);
        Assert.Contains(lastFrame.Events, ev => ev is CombatSimEventCardAttributeDeleted d && d.InstanceId == monocleId && d.AttributeType == ECardAttributeType.ShieldCrit);
        Assert.NotNull(lastFrame.PlayerUpdates);
        Assert.Equal(0, lastFrame.PlayerUpdates!.Attributes[EPlayerAttributeType.CritChance].CurrentValue);
        Assert.Equal(0, lastFrame.PlayerUpdates.Attributes[EPlayerAttributeType.DamageCrit].CurrentValue);

        // 4) FlipPerspective 对称性验证（锦标赛镜像视角下双方 CritChance / DamageCrit 互换无损）
        var flipped = CombatSimConverter.FlipPerspective(wireSim);
        Assert.NotNull(flipped.Frames[0].OpponentUpdates);
        Assert.Equal(55, flipped.Frames[0].OpponentUpdates!.Attributes[EPlayerAttributeType.CritChance].CurrentValue);
        Assert.Equal(85, flipped.Frames[0].OpponentUpdates!.Attributes[EPlayerAttributeType.DamageCrit].CurrentValue);
    }

    [Fact]
    public void Issue1_AllCombatModifierMultipliers_BonusMulticast_AndCutlassCritStacking_SyncAccurately()
    {
        var repo = Repo;
        var p1 = new PlayerState("player", "Vanessa", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "Enemy", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);

        // Cutlass（自带 Multicast=2 与 Aura 1 赋予 DamageCrit=+100 双倍爆伤 + DamageAmount）
        var cutlass = new CardInstance(repo.GetCard(CutlassItemId)!, CardTier.Gold, instanceId: "itm_cutlass");
        double cutlassBaseDmg = cutlass.GetAttribute("DamageAmount");
        Assert.True(cutlassBaseDmg > 0);
        Assert.Equal(2.0, cutlass.GetAttribute("Multicast"), precision: 3);

        // 综合测试卡（含 Burn / Poison / Shield / Regen）
        var comboCard = MakeSyntheticCard(
            "itm_combo",
            "Combo Relic",
            size: "Small",
            baseAttrs: new()
            {
                ["CooldownMax"] = 5000,
                ["Multicast"] = 1,
                ["BurnApplyAmount"] = 10,
                ["PoisonApplyAmount"] = 10,
                ["ShieldApplyAmount"] = 20,
                ["RegenApplyAmount"] = 8
            });

        // P2 治疗/武器卡（验证 OffenseMultiplierP2）
        var p2HealCard = MakeSyntheticCard(
            "itm_p2_heal",
            "Enemy Mend",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 5000, ["Multicast"] = 1, ["HealAmount"] = 40, ["DamageAmount"] = 20 });

        Assert.True(p1.Hand.TryPlaceOrShift(cutlass, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(comboCard, 2));
        Assert.True(p2.Hand.TryPlaceOrShift(p2HealCard, 0));

        // 组合海克斯：玻璃利刃（伤害/灼烧/剧毒 ×1.55）+ 钢铁护壳（护盾/再生 ×1.25）+ 精准打击（+35% 暴击、240% 爆伤即 +40）+ 双生回响（Multicast +1）
        var mods = new CombatModifiers
        {
            DamageAndDotMultiplierP1 = 1.55,
            ShieldAndRegenMultiplierP1 = 1.25,
            BonusCritChanceP1 = 35,
            CritPercentMultiplierOverrideP1 = 240,
            BonusMulticastP1 = 1,
            OffenseMultiplierP2 = 1.50,
            MaxDurationMsOverride = 1_500,
            SandstormEnabled = false
        };

        var res = CombatSimulator.Simulate(repo, p1, p2, seed: 1002, combatType: "PVP", recordTimeline: true, recordEvents: true, syncPermanentChanges: false, modifiers: mods);
        var snap = res.Timeline[0];

        var cutSnap = Assert.Single(snap.Cards, c => c.InstanceId == cutlass.InstanceId);
        Assert.Equal((int)Math.Round(cutlassBaseDmg * 1.55), cutSnap.DamageAmount);
        Assert.Equal(35, cutSnap.CritChance);
        // Cutlass 原生 Multicast=2 + 双生回响 +1 = 3
        Assert.Equal(3, cutSnap.Multicast);
        Assert.True(CombatSnapshotExtras.TryGet(cutSnap, out var cutExtras) && cutExtras != null);
        // Cutlass Aura 1 (+100% 爆伤) + 精准打击 (+40% 爆伤) = +140（总计 340%）
        Assert.Equal(140, cutExtras!["DamageCrit"]);

        var comboSnap = Assert.Single(snap.Cards, c => c.InstanceId == comboCard.InstanceId);
        Assert.Equal(16, comboSnap.BurnApplyAmount);      // 10 * 1.55 = 15.5 -> 16 (ToSafeInt AwayFromZero/Round)
        Assert.Equal(16, comboSnap.PoisonApplyAmount);
        Assert.Equal(25, comboSnap.ShieldApplyAmount);    // 20 * 1.25 = 25
        Assert.Equal(10, comboSnap.RegenApplyAmount);     // 8 * 1.25 = 10
        Assert.Equal(2, comboSnap.Multicast);             // 1 + 1 = 2

        var p2Snap = Assert.Single(snap.Cards, c => c.InstanceId == p2HealCard.InstanceId);
        Assert.Equal(60, p2Snap.HealAmount);              // 40 * 1.50 = 60
        Assert.Equal(30, p2Snap.DamageAmount);            // 20 * 1.50 = 30
        Assert.Equal(1, p2Snap.Multicast);                // P1 双生回响不外泄至 P2
    }

    [Fact]
    public void Issue1_DynamicMidCombatPlayerAndCardBuffs_InvalidateSnapshotCache_AndSyncImmediately()
    {
        var repo = Repo;
        var p1 = new PlayerState("player", "Vanessa", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "Enemy", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);

        // 1.5s 触发的增益道具：在战斗中途动态给玩家 +25 CritChance、+50 DamageCrit，并给武器卡 +1 Lifesteal
        var bufferItem = MakeSyntheticCard(
            "itm_mid_buffer",
            "Mid Combat Buffer",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 1500, ["Multicast"] = 1 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""
                    {
                        "$type": "TActionAnd",
                        "Actions": [
                            {
                                "$type": "TActionPlayerModifyAttribute",
                                "AttributeType": "CritChance",
                                "Operation": "Add",
                                "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
                                "Value": { "$type": "TFixedValue", "Value": 25 },
                                "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                            },
                            {
                                "$type": "TActionPlayerModifyAttribute",
                                "AttributeType": "DamageCrit",
                                "Operation": "Add",
                                "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
                                "Value": { "$type": "TFixedValue", "Value": 50 },
                                "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                            },
                            {
                                "$type": "TActionCardModifyAttribute",
                                "AttributeType": "Lifesteal",
                                "Operation": "Add",
                                "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
                                "Value": { "$type": "TFixedValue", "Value": 1 },
                                "Target": { "$type": "TTargetCardSection", "TargetSection": "SelfHand", "Conditions": { "$type": "TCardConditionalTag", "Tags": ["Weapon"], "Operator": "Any" } }
                            }
                        ]
                    }
                    """)
                }
            });

        var p1Weapon = MakeSyntheticCard(
            "itm_dyn_wpn",
            "Dynamic Blade",
            size: "Small",
            baseAttrs: new() { ["CooldownMax"] = 6000, ["Multicast"] = 1, ["DamageAmount"] = 30, ["CritChance"] = 20 },
            tags: ["Weapon"],
            abilities: MakeSimpleDamageAbility(30));

        Assert.True(p1.Hand.TryPlaceOrShift(bufferItem, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(p1Weapon, 1));

        var res = CombatSimulator.Simulate(
            repo, p1, p2,
            seed: 1003,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 2_500, SandstormEnabled = false });

        // 战初（t=0）：尚未触发 bufferItem，武器 CritChance=20, Lifesteal=0, 无 DamageCrit
        var earlySnap = res.Timeline.First(t => t.TimeMs == 0);
        var earlyWpn = Assert.Single(earlySnap.Cards, c => c.InstanceId == p1Weapon.InstanceId);
        Assert.Equal(20, earlyWpn.CritChance);
        Assert.Equal(0, earlyWpn.Lifesteal);
        Assert.Equal(0, earlySnap.P1CritChance);
        Assert.Equal(0, earlySnap.P1DamageCrit);

        // 触发后（t>=1600）：OwnerCritStamp 立即失效缓存，武器 CritChance 跃升至 45（20+25）、DamageCrit=50、Lifesteal=1
        var lateSnap = res.Timeline.First(t => t.TimeMs >= 1600);
        var lateWpn = Assert.Single(lateSnap.Cards, c => c.InstanceId == p1Weapon.InstanceId);
        Assert.Equal(45, lateWpn.CritChance);
        Assert.Equal(1, lateWpn.Lifesteal);
        Assert.True(CombatSnapshotExtras.TryGet(lateWpn, out var lateExtras) && lateExtras != null);
        Assert.Equal(50, lateExtras!["DamageCrit"]);
        Assert.Equal(25, lateSnap.P1CritChance);
        Assert.Equal(50, lateSnap.P1DamageCrit);

        // 协议层同样出现中途增量更新帧，并在末帧完整归零
        var wireSim = CombatSimConverter.ToCombatSim(
            res,
            repo,
            new Dictionary<string, CardInstance>
            {
                [bufferItem.InstanceId] = bufferItem,
                [p1Weapon.InstanceId] = p1Weapon,
            },
            new Dictionary<string, CardInstance>(),
            new List<RunState.CardEntry> { MakeBoardEntry(bufferItem, ECombatantId.Player), MakeBoardEntry(p1Weapon, ECombatantId.Player) },
            new List<RunState.CardEntry>());

        var wpnId = new InstanceId(p1Weapon.InstanceId);
        Assert.Contains(wireSim.Frames, f =>
            f.CardUpdates.TryGetValue(wpnId, out var cu)
            && cu.Attributes.TryGetValue(ECardAttributeType.CritChance, out var ca)
            && ca.CurrentValue == 45);
        Assert.Contains(wireSim.Frames, f =>
            f.CardUpdates.TryGetValue(wpnId, out var cu)
            && cu.Attributes.TryGetValue(ECardAttributeType.DamageCrit, out var dc)
            && dc.CurrentValue == 50);
        Assert.Contains(wireSim.Frames, f =>
            f.CardUpdates.TryGetValue(wpnId, out var cu)
            && cu.Attributes.TryGetValue(ECardAttributeType.Lifesteal, out var ls)
            && ls.CurrentValue == 1);
        Assert.Contains(wireSim.Frames, f =>
            f.PlayerUpdates != null
            && f.PlayerUpdates.Attributes.TryGetValue(EPlayerAttributeType.CritChance, out var pc)
            && pc.CurrentValue == 25);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 野猪交易所（Boar Market）判定 & 非直伤物品假伤害数字显示全链路根治回归
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void BoarMarket_OnlyBuffsAttributesTargetActuallyHas_PureHeal_Bandages_ObsidianBandages_PureWeapon()
    {
        var repo = Repo;
        var prices = repo.GameMode.StandardPrices;

        // 1. 纯治疗物品（First Aiden：仅 HealAmount，无 ShieldApplyAmount / DamageAmount）
        {
            var p1 = new PlayerState("p_heal", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
            var p2 = new PlayerState("p_opp", "Opp", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
            var boar = new CardInstance(repo.GetCard(BoarMarketSkillId)!, CardTier.Gold, instanceId: "skl_boar"); // Custom_0 = 2
            var aiden = new CardInstance(repo.GetCard(FirstAidenItemId)!, CardTier.Bronze, instanceId: "itm_aiden");
            aiden.AttachedStandardPrices = prices;
            double baseHeal = aiden.BaseAttributes["HealAmount"];
            double sellPrice = aiden.GetSellPrice(prices);
            Assert.True(sellPrice > 0);

            p1.Skills.Add(boar);
            Assert.True(p1.Hand.TryPlaceOrShift(aiden, 0));

            foreach (var scope in new[] { RuleScope.OutOfCombat, RuleScope.InCombat })
            {
                AuraEngine.RecalculateAuras(p1, scope == RuleScope.InCombat ? p2 : null, scope, day: 5, hour: 1, repo: repo);

                Assert.Equal(baseHeal + sellPrice * 2.0, aiden.GetAttribute("HealAmount"), precision: 3);
                Assert.False(aiden.HasAnyAttributeKey("DamageAmount"), $"[{scope}] 纯治疗物品不应被野猪交易所写入 DamageAmount");
                Assert.False(aiden.HasAnyAttributeKey("ShieldApplyAmount"), $"[{scope}] 纯治疗物品不应被野猪交易所写入 ShieldApplyAmount");
            }
        }

        // 2. 未附魔绷带（Bandages：HealAmount + ShieldApplyAmount，无 DamageAmount）→ 只加护盾和治疗，绝不加伤害
        {
            var p1 = new PlayerState("p_band", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
            var p2 = new PlayerState("p_opp", "Opp", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
            var boar = new CardInstance(repo.GetCard(BoarMarketSkillId)!, CardTier.Gold, instanceId: "skl_boar"); // Custom_0 = 2
            var bandages = new CardInstance(repo.GetCard(BandagesItemId)!, CardTier.Bronze, instanceId: "itm_bandages");
            bandages.AttachedStandardPrices = prices;
            double baseHeal = bandages.BaseAttributes["HealAmount"];
            double baseShield = bandages.BaseAttributes["ShieldApplyAmount"];
            double sellPrice = bandages.GetSellPrice(prices);

            p1.Skills.Add(boar);
            Assert.True(p1.Hand.TryPlaceOrShift(bandages, 0));

            foreach (var scope in new[] { RuleScope.OutOfCombat, RuleScope.InCombat })
            {
                AuraEngine.RecalculateAuras(p1, scope == RuleScope.InCombat ? p2 : null, scope, day: 5, hour: 1, repo: repo);

                Assert.Equal(baseHeal + sellPrice * 2.0, bandages.GetAttribute("HealAmount"), precision: 3);
                Assert.Equal(baseShield + sellPrice * 2.0, bandages.GetAttribute("ShieldApplyAmount"), precision: 3);
                Assert.False(bandages.HasAnyAttributeKey("DamageAmount"), $"[{scope}] 未附魔绷带不应被野猪交易所写入 DamageAmount");
                Assert.Equal(0.0, bandages.GetAttribute("DamageAmount"), precision: 3);
            }
        }

        // 3. 黑曜石附魔绷带（Obsidian Bandages：具备 Heal + Shield + Damage）→ 三个效果全部享受野猪交易所加成
        {
            var p1 = new PlayerState("p_obs_band", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
            var p2 = new PlayerState("p_opp", "Opp", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
            var boar = new CardInstance(repo.GetCard(BoarMarketSkillId)!, CardTier.Gold, instanceId: "skl_boar"); // Custom_0 = 2
            var obsBandages = new CardInstance(repo.GetCard(BandagesItemId)!, CardTier.Bronze, enchantment: "Obsidian", instanceId: "itm_obs_bandages");
            obsBandages.AttachedStandardPrices = prices;
            double baseHeal = obsBandages.BaseAttributes["HealAmount"];
            double baseShield = obsBandages.BaseAttributes["ShieldApplyAmount"];
            double sellPrice = obsBandages.GetSellPrice(prices);
            double bonus = sellPrice * 2.0;

            p1.Skills.Add(boar);
            Assert.True(p1.Hand.TryPlaceOrShift(obsBandages, 0));

            foreach (var scope in new[] { RuleScope.OutOfCombat, RuleScope.InCombat })
            {
                AuraEngine.RecalculateAuras(p1, scope == RuleScope.InCombat ? p2 : null, scope, day: 5, hour: 1, repo: repo);

                double expectedHeal = baseHeal + bonus;
                double expectedShield = baseShield + bonus;
                // Obsidian e2 (Damage += Heal) 与 Boar Market Aura 0 (Damage += SellPrice * Custom_0) 叠加收敛
                double expectedDamage = expectedHeal + bonus;
                Assert.Equal(expectedHeal, obsBandages.GetAttribute("HealAmount"), precision: 3);
                Assert.Equal(expectedShield, obsBandages.GetAttribute("ShieldApplyAmount"), precision: 3);
                Assert.Equal(expectedDamage, obsBandages.GetAttribute("DamageAmount"), precision: 3);
            }
        }

        // 4. 纯武器（Cutlass：仅 DamageAmount）→ 只加伤害，绝不加护盾或治疗
        {
            var p1 = new PlayerState("p_wpn", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
            var boar = new CardInstance(repo.GetCard(BoarMarketSkillId)!, CardTier.Silver, instanceId: "skl_boar"); // Custom_0 = 1
            var cutlass = new CardInstance(repo.GetCard(CutlassItemId)!, CardTier.Bronze, instanceId: "itm_cutlass");
            cutlass.AttachedStandardPrices = prices;
            double baseDmg = cutlass.BaseAttributes["DamageAmount"];
            double sellPrice = cutlass.GetSellPrice(prices);

            p1.Skills.Add(boar);
            Assert.True(p1.Hand.TryPlaceOrShift(cutlass, 0));

            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);

            Assert.Equal(baseDmg + sellPrice, cutlass.GetAttribute("DamageAmount"), precision: 3);
            Assert.False(cutlass.HasAnyAttributeKey("ShieldApplyAmount"));
            Assert.False(cutlass.HasAnyAttributeKey("HealAmount"));
        }
    }

    [Fact]
    public void PygsGym_AndQuestSelfMultiplyAuras_NeverInjectPhantomOutputDamageGem()
    {
        var repo = Repo;

        // 1. Pyg's Gym（普通与黑曜石）自带活跃 Aura "9" (Tooltip Handling -> DamageAmount)：
        //    必须绝不给 Pyg's Gym 自身写入 DamageAmount，同时正常给手牌武器加攻且 Tooltip {aura.9} 显示正确。
        foreach (var ench in new string?[] { null, "Obsidian" })
        {
            var p1 = new PlayerState("p_gym", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
            p1.ModifyAttribute("Custom_4", "Add", 3); // 本局已购买 3 把武器
            var gym = new CardInstance(repo.GetCard(PygsGymItemId)!, CardTier.Silver, enchantment: ench, instanceId: "itm_gym");
            var cutlass = new CardInstance(repo.GetCard(CutlassItemId)!, CardTier.Bronze, instanceId: "itm_cutlass");
            double cutlassBase = cutlass.BaseAttributes["DamageAmount"];

            Assert.True(p1.Hand.TryPlaceOrShift(gym, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(cutlass, 3));

            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);

            Assert.False(gym.HasAnyAttributeKey("DamageAmount"), $"Pyg's Gym ({ench ?? "Plain"}) 不应被 Aura 9 Tooltip Handling 写入假 DamageAmount");
            Assert.Equal(0.0, gym.GetAttribute("DamageAmount"), precision: 3);

            double expectedPerWeapon = ench == "Obsidian" ? 4.0 : 2.0;
            Assert.Equal(cutlassBase + 3.0 * expectedPerWeapon, cutlass.GetAttribute("DamageAmount"), precision: 3);

            var ttCtx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, p1) { SelfCard = gym };
            var lines = TooltipFormatter.FormatTooltips(gym, ttCtx);
            Assert.Contains(lines, l => l.Contains(expectedPerWeapon.ToString("0")) && l.Contains((3.0 * expectedPerWeapon).ToString("0")));
        }

        // 2. Waystones 黑曜石附魔（TTargetCardSelf Multiply 2.0 on DamageAmount）：
        //    完成 Quest_1 之前绝不写入幽灵 AuraMult["DamageAmount"]；完成 Quest_1 解锁 DamageAmount 后正常翻倍。
        {
            var p1 = new PlayerState("p_ws", "Mak", HeroNames.Mak, initialHealthMax: 1000, unlockedHandSlots: 10);
            var ws = new CardInstance(repo.GetCard(WaystonesItemId)!, CardTier.Silver, enchantment: "Obsidian", instanceId: "itm_ws");
            Assert.True(p1.Hand.TryPlaceOrShift(ws, 0));

            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);
            Assert.False(ws.AuraMult.ContainsKey("DamageAmount"), "未完成 Quest_1 的黑曜石 Waystones 不应写入幽灵 AuraMult[DamageAmount]");
            Assert.False(ws.HasAnyAttributeKey("DamageAmount"), "未完成 Quest_1 的黑曜石 Waystones 不应出现 DamageAmount 键");

            ws.CompletedQuests.Add("Quest_1");
            ws.RebuildTierAndEnchantmentData();
            double unlockedBaseDmg = ws.BaseAttributes["DamageAmount"];
            Assert.True(unlockedBaseDmg > 0);

            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);
            Assert.Equal(unlockedBaseDmg * 2.0, ws.GetAttribute("DamageAmount"), precision: 3);
        }
    }

    [Fact]
    public void TransformAndEnchantmentReplacement_PrunesOrphanedOutputAttributes_WithoutLeakingFakeDamage()
    {
        var repo = Repo;
        var prices = repo.GameMode.StandardPrices;

        // 1. 带有永久/战中加攻的武器变形成未附魔绷带：保留 SellPrice/CritChance，彻底清理孤立 DamageAmount
        var buffedWeapon = new CardInstance(repo.GetCard(CutlassItemId)!, CardTier.Silver, instanceId: "itm_src_wpn");
        buffedWeapon.ModifyAttribute("DamageAmount", "Add", 35, DurationTarget.Permanent);
        buffedWeapon.ModifyAttribute("DamageAmount", "Add", 20, DurationTarget.Combat);
        buffedWeapon.ModifyAttribute("SellPrice", "Add", 4, DurationTarget.Permanent);
        buffedWeapon.ModifyAttribute("CritChance", "Add", 15, DurationTarget.Permanent);

        var transformedBandages = new CardInstance(repo.GetCard(BandagesItemId)!, CardTier.Silver, instanceId: "itm_dst_bandages");
        transformedBandages.AttachedStandardPrices = prices;
        transformedBandages.CopyTransformRetentionFrom(buffedWeapon, DurationTarget.Combat, inheritEnchantment: true);

        Assert.False(transformedBandages.HasAnyAttributeKey("DamageAmount"), "变形后的未附魔绷带不应继承原武器的 DamageAmount");
        Assert.Equal(4.0, transformedBandages.PermanentAdd.GetValueOrDefault("SellPrice", 0), precision: 3);
        Assert.Equal(15.0, transformedBandages.PermanentAdd.GetValueOrDefault("CritChance", 0), precision: 3);

        // 配合野猪交易所也不应因孤立残留被误判为拥有伤害属性
        var p1 = new PlayerState("p_tr", "Pyg", HeroNames.Pygmalien, initialHealthMax: 1000, unlockedHandSlots: 10);
        p1.Skills.Add(new CardInstance(repo.GetCard(BoarMarketSkillId)!, CardTier.Silver, instanceId: "skl_boar"));
        Assert.True(p1.Hand.TryPlaceOrShift(transformedBandages, 0));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: repo);
        Assert.False(transformedBandages.HasAnyAttributeKey("DamageAmount"));

        // 2. 黑曜石绷带获得永久加攻后，改为 Heavy 附魔或撤销附魔：彻底剥离孤立 DamageAmount
        var obsBandages = new CardInstance(repo.GetCard(BandagesItemId)!, CardTier.Bronze, enchantment: "Obsidian", instanceId: "itm_obs");
        obsBandages.ModifyAttribute("DamageAmount", "Add", 25, DurationTarget.Permanent);
        Assert.True(obsBandages.HasNonAuraAttribute("DamageAmount"));

        // 若仅为战中临时 Heavy 覆盖（永久仍为 Obsidian）：保留 PermanentAdd["DamageAmount"]，仅清战斗层
        obsBandages.ModifyAttribute("DamageAmount", "Add", 10, DurationTarget.Combat);
        obsBandages.ApplyEnchantment("Heavy", DurationTarget.Combat, preventOverride: false);
        Assert.False(obsBandages.CombatAdd.ContainsKey("DamageAmount"));
        Assert.Equal(25.0, obsBandages.PermanentAdd.GetValueOrDefault("DamageAmount", 0), precision: 3);

        // 永久替换为 Heavy 附魔后：彻底清理 PermanentAdd["DamageAmount"]
        obsBandages.ApplyEnchantment("Heavy", DurationTarget.Permanent, preventOverride: false);
        Assert.False(obsBandages.HasAnyAttributeKey("DamageAmount"), "永久改附魔为 Heavy 后，绷带不应再残留旧黑曜石的 DamageAmount");
        Assert.False(obsBandages.HasNonAuraAttribute("DamageAmount"));
    }
}
